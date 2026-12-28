using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace DeskHub;

// N17 瀏覽器書籤按鈕：在本機 127.0.0.1 開啟輕量 HTTP 端點，接收當前分頁標題、網址與選取文字並送入收件匣（套用 N13 防重複）。
static class BookmarkletServer
{
    public const int DefaultPort = 39871;
    static HttpListener? listener;
    static CancellationTokenSource? cts;

    public static bool IsRunning => listener?.IsListening == true;
    public static string LastError { get; private set; } = "";

    public static string EnsureToken()
    {
        if (!string.IsNullOrWhiteSpace(Settings.Current.BookmarkletToken))
            return Settings.Current.BookmarkletToken;
        Settings.Current.BookmarkletToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        Settings.Current.Save();
        return Settings.Current.BookmarkletToken;
    }

    public static string RegenerateToken()
    {
        Settings.Current.BookmarkletToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        Settings.Current.Save();
        return Settings.Current.BookmarkletToken;
    }

    public static void Start()
    {
        Stop();
        LastError = "";
        if (!Settings.Current.BookmarkletEnabled) return;
        EnsureToken();

        var port = Settings.Current.BookmarkletPort is > 1024 and < 65535 ? Settings.Current.BookmarkletPort : DefaultPort;
        var prefix = $"http://127.0.0.1:{port}/";
        try
        {
            var http = new HttpListener();
            http.Prefixes.Add(prefix);
            http.Start();
            listener = http;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            _ = Task.Run(() => LoopAsync(http, token), token);
        }
        catch (Exception e) when (e is HttpListenerException or PlatformNotSupportedException)
        {
            LastError = $"無法啟動本機接收端點（連接埠 {port}）：{e.Message}";
            Log.Write("BookmarkletServer 啟動失敗", e);
        }
    }

    public static void Stop()
    {
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); listener?.Close(); } catch { }
        cts?.Dispose();
        cts = null;
        listener = null;
    }

    public static string BuildBookmarkletJs()
    {
        var port = Settings.Current.BookmarkletPort is > 1024 and < 65535 ? Settings.Current.BookmarkletPort : DefaultPort;
        var token = Uri.EscapeDataString(EnsureToken());
        return $"javascript:(function(){{var u='http://127.0.0.1:{port}/inbox?token={token}&title='+encodeURIComponent(document.title)+'&url='+encodeURIComponent(location.href)+'&note='+encodeURIComponent(String(getSelection()).slice(0,1000).replace(/[\ud800-\udbff]$/,''));fetch(u).then(function(r){{return r.json();}}).then(function(d){{alert(!d.ok?'DeskHub：沒有收入，請到設定重新複製書籤程式碼':d.duplicate?'DeskHub：已在收件匣或任務中（略過重複）':'DeskHub：已收入收件匣');}}).catch(function(){{window.open(u,'_blank','width=420,height=160');}});}})();";
    }

    static async Task LoopAsync(HttpListener http, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && http.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { break; }
            _ = Task.Run(() => HandleAsync(ctx), ct);
        }
    }

    static async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Access-Control-Allow-Origin"] = "*";
        res.Headers["Access-Control-Allow-Methods"] = "GET, OPTIONS";
        res.Headers["Access-Control-Allow-Private-Network"] = "true"; // Chromium 從一般網站連到本機前會先問
        res.Headers["Access-Control-Allow-Headers"] = "Content-Type";

        try
        {
            if (req.HttpMethod == "OPTIONS")
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            if (!string.Equals(req.Url?.AbsolutePath, "/inbox", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, 404, new JsonObject { ["ok"] = false, ["error"] = "Not found" });
                return;
            }

            string Field(string key) => req.QueryString[key] ?? "";
            if (!ValidToken(Field("token")))
            {
                await WriteJsonAsync(res, 403, new JsonObject { ["ok"] = false, ["error"] = "Invalid token" });
                return;
            }

            var cleanUrl = Field("url").Trim();
            if (Intake.WebUrl(cleanUrl) is not { } page)
            {
                await WriteJsonAsync(res, 400, new JsonObject { ["ok"] = false, ["error"] = "Only http and https pages are accepted" });
                return;
            }

            var cleanTitle = Field("title").Trim() is { Length: > 0 } title ? title : page.Host;
            var (duplicate, id, finalTitle) = await AddToInboxOnUiAsync(cleanTitle, cleanUrl, Field("note").Trim());
            await WriteJsonAsync(res, 200, new JsonObject
            {
                ["ok"] = true,
                ["duplicate"] = duplicate,
                ["id"] = id,
                ["title"] = finalTitle,
            });
        }
        catch (Exception e)
        {
            Log.Write("BookmarkletServer 處理請求失敗", e);
            try { await WriteJsonAsync(res, 500, new JsonObject { ["ok"] = false, ["error"] = "Internal error" }); }
            catch { }
        }
    }

    static bool ValidToken(string supplied)
    {
        var expected = Settings.Current.BookmarkletToken;
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(supplied)) return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(supplied);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    // 回傳 (是否重複, 任務 ID, 任務標題)
    static Task<(bool Duplicate, string Id, string Title)> AddToInboxOnUiAsync(string title, string url, string note)
    {
        var op = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var result = AddToInboxCore(title, url, note);
            if (!result.Duplicate && Settings.Current.Notify)
                Toast.Post("已收入收件匣", result.Title, "點這裡開啟收件匣檢視。", Palette.Res("Accent"), () => WorkspaceWindow.Open("inbox"));
            return result;
        });
        return op.Task;
    }

    // 抽成純邏輯方便 SelfTest 驗證 N13 防重複與 N14 入匣。
    internal static (bool Duplicate, string Id, string Title) AddToInboxCore(string title, string url, string note)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            var existing = Hub.Tasks.FirstOrDefault(t => t.SameSource("bookmarklet", "", url));
            if (existing != null)
                return (true, existing.Id, existing.Title);
        }

        var task = new TodoTask
        {
            Title = title.Length > 200 ? title[..200] : title,
            Note = note,
            Source = "bookmarklet",
            SourceUrl = url,
            InInbox = true,
            InBacklog = false,
            Column = 0,
        };
        Hub.Tasks.Add(task);
        Hub.Commit(ChangeSource.Tasks, triggerSync: false);
        return (false, task.Id, task.Title);
    }

    static async Task WriteJsonAsync(HttpListenerResponse res, int status, JsonObject payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }
}

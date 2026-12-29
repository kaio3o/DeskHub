using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskHub;

// 從外面拖進來或貼上的檔案、網址、文字。檔案只記路徑，不複製；白板則由 AttachmentStore 匯入。
static partial class Intake
{
    static readonly HttpClient Http = MakeClient();

    static HttpClient MakeClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // 還有網站用 Big5
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; LinkPreview/1.0)");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        return client;
    }

    public static bool Accepts(IDataObject data) => data.GetDataPresent(DataFormats.FileDrop) || data.GetDataPresent(DataFormats.UnicodeText);

    // 每個檔案一則；文字整段一則。Title 空白代表沒有現成的標題。
    public static List<NoteItem> Read(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is string[] files)
            return [.. files.Select(f => new NoteItem { Title = Path.GetFileName(f.TrimEnd('\\')) is { Length: > 0 } name ? name : f, Content = f })];
        if (data.GetData(DataFormats.UnicodeText) is not string text || text.Trim() is not { Length: > 0 } body) return [];
        return [new NoteItem { Title = WebUrl(body)?.Host ?? "", Content = body }];
    }

    // 從外面拖進來或貼上的內容變成任務，回傳要顯示的結果；空字串代表沒有可加的。
    public static string AddTasks(List<NoteItem> items, bool backlog, int column)
    {
        var added = new List<TodoTask>();
        foreach (var item in items)
        {
            if (item.ToTask() is not TodoTask task) continue;
            task.InBacklog = backlog;
            task.SetColumn(column);
            added.Add(task);
            var host = task.Title;
            NameLink(item.Content, title =>
            {
                if (task.Title != host || !Hub.Tasks.Contains(task)) return;
                task.Title = title;
                Hub.Commit(ChangeSource.Tasks);
            });
        }
        if (added.Count == 0) return "";
        Hub.Tasks.AddRange(added);
        Hub.Commit(ChangeSource.Tasks);
        return added.Count == 1 ? $"已新增：{added[0].Title}" : $"已新增 {added.Count} 個任務";
    }

    public static Uri? WebUrl(string text) =>
        !text.Any(char.IsWhiteSpace) && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;

    // 內容是單一網址時，之後把網域換成網頁標題；抓不到就維持網域。
    public static async void NameLink(string text, Action<string> rename)
    {
        try
        {
            if (WebUrl(text.Trim()) is not { } url || await TitleAsync(url) is not { Length: > 0 } title) return;
            // 重畫會打斷正在進行的拖曳和打字
            while (Mouse.LeftButton == MouseButtonState.Pressed || Keyboard.FocusedElement is TextBox { Name: not "InputBox" } or ICSharpCode.AvalonEdit.Editing.TextArea) await Task.Delay(300);
            rename(title);
        }
        catch (Exception e) { Log.Write("補上網頁標題失敗", e); } // async void 沒有人接例外，漏出去整個程式會關閉
    }

    static async Task<string?> TitleAsync(Uri url)
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentType is { MediaType: not ("text/html" or "application/xhtml+xml") }) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var bytes = new byte[512 * 1024]; // 標題都在前面，不必讀完整頁
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, limit.Token);
            return ParseTitle(bytes.AsSpan(0, length), resp.Content.Headers.ContentType?.CharSet);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { return null; }
    }

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTag();
    [GeneratedRegex(@"<meta[^>]+charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CharsetTag();

    internal static string? ParseTitle(ReadOnlySpan<byte> html, string? charset)
    {
        charset ??= CharsetTag().Match(Encoding.Latin1.GetString(html)).Groups[1].Value;
        Encoding encoding;
        try { encoding = Encoding.GetEncoding(charset.Trim('"', '\'')); }
        catch (ArgumentException) { encoding = Encoding.UTF8; }
        var match = TitleTag().Match(encoding.GetString(html));
        if (!match.Success) return null;
        var title = Regex.Replace(System.Net.WebUtility.HtmlDecode(match.Groups[1].Value), @"\s+", " ").Trim();
        return title.Length > 120 ? title[..120] + "…" : title;
    }

    #region 開啟內容裡的連結或檔案

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex AnyLink();

    // 內容裡第一個網址，或單獨佔一行、確實存在的本機路徑（不碰網路路徑）。
    public static string? Target(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (AnyLink().Match(line) is { Success: true } link) return link.Value;
            if (line.Length > 3 && char.IsAsciiLetter(line[0]) && line[1] == ':' && line[2] == '\\' && Path.Exists(line)) return line;
        }
        return null;
    }

    public static void Open(string target)
    {
        if (WebUrl(target) != null) { EventActions.OpenUrl(target); return; }
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { } // 沒有能開這種檔案的程式，或使用者按了取消
    }

    // 打開選單時才看內容，剛打進去的網址也算。
    public static void AddOpenItem(ContextMenu menu, MenuItem item, Func<string> text)
    {
        string? target = null;
        item.Click += (_, _) => { if (target != null) Open(target); };
        menu.Items.Add(item);
        menu.Opened += (_, _) =>
        {
            target = Target(text());
            item.Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
            item.Header = WebUrl(target ?? "") is { } url ? $"開啟 {url.Host}" : $"開啟「{Path.GetFileName(target)}」";
        };
    }

    #endregion
}

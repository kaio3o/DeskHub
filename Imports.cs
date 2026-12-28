using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeskHub;

record ImportItem(string Id, string Title, string Note, string Url, DateTime? Due = null);

// 定期從外部服務抓進收件匣。只讀不寫，那邊的項目不會因此改變。
static class Imports
{
    const int MaxTitle = 200, MaxNote = 4000;

    // items 要是目前的完整清單。看過的不再帶入，丟進回收桶的才不會每次又跑回來。
    public static int Add(string source, List<ImportItem> items)
    {
        var seen = Settings.Current.ImportSeen.GetValueOrDefault(source) ?? [];
        var fresh = items.Where(i => !seen.Contains(i.Id) && !Hub.Tasks.Any(t => t.SameSource(source, i.Id, i.Url))).ToList();
        foreach (var i in fresh)
            Hub.Tasks.Add(new TodoTask
            {
                Title = i.Title.Length > MaxTitle ? i.Title[..MaxTitle] : i.Title,
                Note = i.Note.Length > MaxNote ? i.Note[..MaxNote] + "…" : i.Note,
                Source = source, SourceId = i.Id, SourceUrl = i.Url, DueDate = i.Due, InInbox = true,
            });
        if (fresh.Count > 0) Hub.Commit(ChangeSource.Tasks, triggerSync: false);
        var now = items.Select(i => i.Id).ToHashSet();
        if (!now.SetEquals(seen))
        {
            Settings.Current.ImportSeen[source] = now;
            Settings.Current.Save();
        }
        if (fresh.Count > 0 && Settings.Current.Notify)
            Toast.Post("收件匣", fresh.Count == 1 ? fresh[0].Title : $"新增 {fresh.Count} 筆待確認", "點這裡開啟收件匣。", Palette.Res("Accent"), () => WorkspaceWindow.Open("inbox"));
        return fresh.Count;
    }
}

// 指派給自己的 issue。透過 GitHub CLI 讀取，登入由它負責，DeskHub 不必保存 Token。
static class GitHubIssues
{
    const int PageSize = 100;
    static bool busy;
    public static string Status { get; private set; } = "";

    public static async Task ImportAsync()
    {
        if (busy) return;
        busy = true;
        try
        {
            var all = new List<ImportItem>();
            for (var page = 1; ; page++)
            {
                var (items, count) = Parse(await RunAsync($"issues?filter=assigned&state=open&per_page={PageSize}&page={page}"));
                all.AddRange(items);
                if (count < PageSize) break;
            }
            Status = $"{DateTime.Now:HH:mm} 檢查過，{all.Count} 個未關閉，新增 {Imports.Add("github", all)} 筆。";
        }
        catch (Win32Exception) { Status = "找不到 GitHub CLI，請先安裝 gh 並執行 gh auth login。"; }
        catch (OperationCanceledException) { Status = "GitHub 沒有回應，稍後會再試。"; }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException) { Status = "讀取失敗：" + e.Message; }
        finally { busy = false; }
    }

    // 這個端點也會列出 PR，略過；Count 含 PR，用來判斷還有沒有下一頁。
    internal static (List<ImportItem> Items, int Count) Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var items = new List<ImportItem>();
        foreach (var o in doc.RootElement.EnumerateArray())
        {
            if (o.TryGetProperty("pull_request", out _)) continue;
            var id = $"{o.GetProperty("repository").GetProperty("full_name").GetString()}#{o.GetProperty("number").GetInt32()}";
            items.Add(new(id, o.GetProperty("title").GetString() ?? id, $"{id}\n{o.GetProperty("body").GetString()}".Trim(), o.GetProperty("html_url").GetString() ?? ""));
        }
        return (items, doc.RootElement.GetArrayLength());
    }

    static async Task<string> RunAsync(string endpoint)
    {
        var info = new ProcessStartInfo("gh")
        {
            ArgumentList = { "api", endpoint }, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        using var gh = Process.Start(info)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (output, error) = (gh.StandardOutput.ReadToEndAsync(limit.Token), gh.StandardError.ReadToEndAsync(limit.Token));
        try { await gh.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { gh.Kill(entireProcessTree: true); throw; }
        if (gh.ExitCode == 0) return await output;
        var why = (await error).Trim();
        throw new InvalidOperationException(why.Contains("gh auth login") ? "GitHub CLI 還沒登入，請先執行 gh auth login。" : why.Split('\n')[0]);
    }
}

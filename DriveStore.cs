using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub;

// Google Drive 裡看得見的 DeskHubSync 資料夾。只有 drive.file 權限，看不到其他檔案。
// 找檔案靠 appProperties，不靠名稱和位置，所以在網頁上改名或搬動也不會漏讀。
sealed class DriveStore(HttpClient http) : IFileStore
{
    const string Api = "https://www.googleapis.com/drive/v3/files";
    const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    const string FolderType = "application/vnd.google-apps.folder";
    const string FolderName = "DeskHubSync";
    static readonly TimeSpan Quick = TimeSpan.FromSeconds(30), Transfer = TimeSpan.FromMinutes(10);

    sealed record Item(string Id, string Name, string Version, string Created);

    readonly Dictionary<string, Item>?[] known = [null, null]; // [裝置檔, 附件]
    bool settled; // 資料夾已經確定只有一個

    static string KindOf(bool attachment) => attachment ? "attachment" : "device";

    public async Task<List<StoredFile>> ListAsync(bool attachments, CancellationToken ct)
    {
        var items = new Dictionary<string, Item>();
        foreach (var item in await FindAsync($"appProperties has {{ key='deskhub' and value='{KindOf(attachments)}' }}", ct)) items.TryAdd(item.Name, item); // 同名時一律用最舊的
        known[attachments ? 1 : 0] = items;
        return [.. items.Values.Select(i => new StoredFile(i.Name, i.Version))];
    }

    public async Task ReadAsync(string name, bool attachment, Stream into, CancellationToken ct)
    {
        if (await KnownAsync(name, attachment, ct) is not { } item) throw new SyncException($"Google Drive 上找不到 {name}。");
        await SendAsync(HttpMethod.Get, $"{Api}/{item.Id}?alt=media", null, Transfer, async (resp, token) =>
        {
            await resp.Content.CopyToAsync(into, token);
            return true;
        }, ct);
    }

    public async Task<string> WriteAsync(string name, bool attachment, Stream from, CancellationToken ct)
    {
        var item = await KnownAsync(name, attachment, ct);
        var folder = item != null && settled ? null : await FolderAsync(attachment, ct);
        var about = new JsonObject();
        if (item == null)
            about = new()
            {
                ["name"] = name,
                ["parents"] = new JsonArray(folder),
                ["appProperties"] = new JsonObject { ["deskhub"] = KindOf(attachment), ["deskhubName"] = name },
            };
        // 可續傳上傳分兩步：先拿到上傳網址，再送內容。內容完整收到之前，舊檔不會變
        var session = await SendAsync(item == null ? HttpMethod.Post : HttpMethod.Patch, $"{Upload}{(item == null ? "" : "/" + item.Id)}?uploadType=resumable&fields=id,md5Checksum",
            Json(about), Quick, (resp, _) => Task.FromResult(resp.Headers.Location?.AbsoluteUri), ct) ?? throw new SyncException("Google Drive 沒有提供上傳網址。");
        var done = await SendAsync(HttpMethod.Put, session, new StreamContent(from), Transfer, ReadJson, ct);
        var saved = new Item((string)done["id"]!, name, (string?)done["md5Checksum"] ?? "", item?.Created ?? "");
        known[attachment ? 1 : 0]![name] = saved;
        return saved.Version;
    }

    async Task<Item?> KnownAsync(string name, bool attachment, CancellationToken ct)
    {
        if (known[attachment ? 1 : 0] == null) await ListAsync(attachment, ct);
        return known[attachment ? 1 : 0]!.GetValueOrDefault(name);
    }

    // 兩台可能同時建立同名資料夾：一律用最舊的，把另一個裡面的檔案搬過來。
    // 空的那個不刪：drive.file 看不到使用者自己放進去的檔案，看起來是空的不代表真的空。
    async Task<string> FolderAsync(bool attachment, CancellationToken ct)
    {
        settled = true;
        var root = await OneFolderAsync("root", FolderName, null, ct);
        return attachment ? await OneFolderAsync("attachments", "attachments", root, ct) : root;
    }

    async Task<string> OneFolderAsync(string kind, string name, string? parent, CancellationToken ct)
    {
        var found = await FindAsync($"appProperties has {{ key='deskhub' and value='{kind}' }}", ct);
        if (found.Count == 0)
        {
            settled = false; // 別台可能也正在建立，下次寫入再確認一次
            var about = new JsonObject { ["name"] = name, ["mimeType"] = FolderType, ["appProperties"] = new JsonObject { ["deskhub"] = kind, ["deskhubName"] = name } };
            if (parent != null) about["parents"] = new JsonArray(parent);
            return (string)(await SendAsync(HttpMethod.Post, $"{Api}?fields=id", Json(about), Quick, ReadJson, ct))["id"]!;
        }
        foreach (var extra in found.Skip(1))
            foreach (var child in await FindAsync($"'{extra.Id}' in parents", ct))
                await SendAsync(HttpMethod.Patch, $"{Api}/{child.Id}?addParents={found[0].Id}&removeParents={extra.Id}&fields=id", Json([]), Quick, ReadJson, ct);
        return found[0].Id;
    }

    async Task<List<Item>> FindAsync(string query, CancellationToken ct)
    {
        var all = new List<Item>();
        for (var page = ""; page != null;)
        {
            var json = await SendAsync(HttpMethod.Get, $"{Api}?q={Uri.EscapeDataString(query + " and trashed=false")}&orderBy=createdTime&pageSize=1000&fields=nextPageToken,files(id,name,md5Checksum,createdTime,appProperties)"
                + (page.Length > 0 ? $"&pageToken={Uri.EscapeDataString(page)}" : ""), null, Quick, ReadJson, ct);
            foreach (var f in json["files"] as JsonArray ?? [])
                all.Add(new((string)f!["id"]!, (string?)f["appProperties"]?["deskhubName"] ?? (string?)f["name"] ?? "", (string?)f["md5Checksum"] ?? "", (string?)f["createdTime"] ?? ""));
            page = (string?)json["nextPageToken"];
        }
        return [.. all.OrderBy(i => i.Created, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal)];
    }

    static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    static async Task<JsonNode> ReadJson(HttpResponseMessage resp, CancellationToken ct) => JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!;

    async Task<T> SendAsync<T>(HttpMethod method, string url, HttpContent? body, TimeSpan limit, Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(limit);
        using var req = new HttpRequestMessage(method, url) { Content = body };
        try
        {
            if (!GoogleCalendarService.CanUseDrive) throw new SyncException("還沒有授權 DeskHub 使用雲端硬碟。", SyncProblem.Reconnect);
            var access = await GoogleCalendarService.EnsureAccessTokenAsync(timer.Token);
            if (string.IsNullOrEmpty(access))
                throw new SyncException(GoogleCalendarService.LastError, GoogleCalendarService.NeedsReconnect ? SyncProblem.Reconnect : SyncProblem.Other);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            if (resp.IsSuccessStatusCode) return await read(resp, timer.Token);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) GoogleCalendarService.TokenRejected();
            if (resp.StatusCode == HttpStatusCode.NotFound) (known[0], known[1], settled) = (null, null, false); // 剛被刪掉或移走，下次重新找
            throw Explain(resp.StatusCode, await resp.Content.ReadAsStringAsync(timer.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SyncException("Google Drive 沒有回應。"); }
    }

    // 403 有好幾種原因，只有權限不足時重新連結才有用。
    internal static SyncException Explain(HttpStatusCode code, string json)
    {
        bool Has(params string[] reasons) => reasons.Any(json.Contains);
        if (code == HttpStatusCode.TooManyRequests || Has("rateLimitExceeded", "RateLimitExceeded")) return new("Google Drive 暫時限制了使用次數，稍後會自動再試。", SyncProblem.Limited);
        if (Has("accessNotConfigured", "SERVICE_DISABLED")) return new("Google Cloud 專案還沒啟用 Google Drive API，請先到 Google Cloud Console 啟用。", SyncProblem.ApiDisabled);
        if (Has("insufficientPermissions", "ACCESS_TOKEN_SCOPE_INSUFFICIENT")) return new("還沒有授權 DeskHub 使用雲端硬碟。", SyncProblem.Reconnect);
        if (Has("storageQuotaExceeded")) return new("Google Drive 空間不足。");
        return new($"Google Drive 回應 {(int)code}：{GoogleCalendarService.ExtractError(json)}");
    }
}

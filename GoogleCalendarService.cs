using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace DeskHub;

record GoogleCalendarInfo(string Id, string Summary, bool Primary, string ColorHex, bool CanWrite, bool Selected)
{
    public override string ToString() => Summary; // 下拉選單的樣式直接顯示物件文字
}

static class GoogleCalendarService
{
    const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    const string CalendarBase = "https://www.googleapis.com/calendar/v3";
    const string Scope = "https://www.googleapis.com/auth/calendar";
    const string TasksScope = "https://www.googleapis.com/auth/tasks.readonly";
    const string DriveScope = "https://www.googleapis.com/auth/drive.file";
    const string TasksBase = "https://tasks.googleapis.com/tasks/v1";

    static readonly string TokenPath = Path.Combine(Settings.Dir, "google_auth.dat");
    static HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    static readonly SemaphoreSlim SyncLock = new(1, 1);

    static TokenData? tokens;
    static DispatcherTimer? debounceTimer;
    static DateTime cachedFrom = DateTime.Today.AddDays(-60);
    static DateTime cachedTo = DateTime.Today.AddDays(60);

    public static bool IsConnected => tokens is { RefreshToken.Length: > 0 } || tokens is { AccessToken.Length: > 0 };
    public static string AccountName => tokens?.AccountEmail ?? "";
    public static bool IsSyncing { get; private set; }
    public static string LastError { get; private set; } = "";
    public static bool NeedsReconnect { get; private set; } // 憑證失效，重試沒有用，要重新授權
    public static bool CanReadTasks => tokens?.Scope.Contains(TasksScope) == true;
    public static bool CanUseDrive => tokens?.Scope.Contains(DriveScope) == true;
    public static string TasksStatus { get; private set; } = "";
    public static event Action? StateChanged;

    class TokenData
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTime ExpiresAtUtc { get; set; }
        public string AccountEmail { get; set; } = "";
        public string Scope { get; set; } = "";
    }

    static GoogleCalendarService()
    {
        tokens = LoadTokens();
    }

    // 自我測試用：換成假的 Google，不會連網。
    internal static void UseForTest(HttpMessageHandler google)
    {
        Http = new HttpClient(google);
        tokens = new TokenData { AccessToken = "t", RefreshToken = "r", ExpiresAtUtc = DateTime.UtcNow.AddHours(1), Scope = $"{TasksScope} {DriveScope}" };
    }

    static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct = default)
    {
        var resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized ) TokenRejected();
        return resp;
    }

    // 授權被撤銷：下次先換新憑證，換不到就會要求重新連結
    internal static void TokenRejected()
    {
        if (tokens != null) tokens.ExpiresAtUtc = default;
    }

    public static void ScheduleTaskSync()
    {
        if (!IsConnected || !Settings.Current.GoogleSyncTodo) return;
        Application.Current?.Dispatcher.Invoke(() =>
        {
            debounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            debounceTimer.Tick -= OnDebounceTick;
            debounceTimer.Tick += OnDebounceTick;
            debounceTimer.Stop();
            debounceTimer.Start();
        });
    }

    static void OnDebounceTick(object? sender, EventArgs e)
    {
        debounceTimer?.Stop();
        _ = SyncTasksOnlyAsync();
    }

    public static async Task<(bool Ok, string Message)> ConnectAsync(CancellationToken ct = default)
    {
        var clientId = Settings.Current.GoogleClientId.Trim();
        if (string.IsNullOrEmpty(clientId))
            return (false, "請先填入 Google OAuth Client ID。");

        var clientSecret = Settings.Current.GoogleClientSecret.Trim();
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var redirectUri = $"http://127.0.0.1:{port}/";

        try
        {
            var authUrl = $"{AuthEndpoint}?" +
                $"client_id={Uri.EscapeDataString(clientId)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&response_type=code" +
                $"&scope={Uri.EscapeDataString(Scope + (Settings.Current.GoogleTasksImport ? " " + TasksScope : "") + (Settings.Current.SyncMode == SyncService.Drive ? " " + DriveScope : ""))}" +
                $"&code_challenge={Uri.EscapeDataString(challenge)}" +
                $"&code_challenge_method=S256" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&access_type=offline" +
                $"&prompt=consent";

            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

            var code = await WaitForOAuthCodeAsync(listener, state, ct);
            if (string.IsNullOrEmpty(code))
                return (false, "授權未完成或已取消。");

            var form = new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = clientId,
                ["redirect_uri"] = redirectUri,
                ["grant_type"] = "authorization_code",
                ["code_verifier"] = verifier,
            };
            if (!string.IsNullOrEmpty(clientSecret))
                form["client_secret"] = clientSecret;

            using var resp = await Http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, $"交換 Token 失敗：{(int)resp.StatusCode} {ExtractError(json)}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var access = root.GetProperty("access_token").GetString() ?? "";
            var refresh = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
            var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;

            tokens = new TokenData
            {
                AccessToken = access,
                RefreshToken = refresh,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60)),
                Scope = root.TryGetProperty("scope", out var granted) ? granted.GetString() ?? "" : "", // 使用者可以在授權頁取消其中一項
            };

            var calendars = await GetCalendarsAsync(ct);
            var primary = calendars.FirstOrDefault(c => c.Primary) ?? calendars.FirstOrDefault(c => c.CanWrite) ?? calendars.FirstOrDefault();
            if (primary != null)
            {
                tokens.AccountEmail = primary.Id;
                if (!calendars.Any(c => c.CanWrite && c.Id == Settings.Current.GoogleCalendarId)) // 重新授權時保留原本選的日曆
                    Settings.Current.GoogleCalendarId = primary.Primary ? "primary" : primary.Id;
            }
            if (Settings.Current.GoogleVisibleCalendarIds.Count == 0)
            {
                foreach (var c in calendars.Where(c => c.Selected || c.Primary))
                    Settings.Current.GoogleVisibleCalendarIds.Add(c.Id);
            }
            Settings.Current.Save();

            SaveTokens(tokens);
            LastError = "";
            NeedsReconnect = false;
            NotifyStateChanged();
            await SyncAllAsync(ct);
            return (true, "已成功連結 Google 日曆。");
        }
        catch (OperationCanceledException)
        {
            return (false, "授權已逾時或取消。");
        }
        catch (Exception ex)
        {
            return (false, "連結失敗：" + ex.Message);
        }
        finally
        {
            listener.Stop();
        }
    }

    public static void Disconnect()
    {
        tokens = null;
        LastError = "";
        NeedsReconnect = false;
        try { if (File.Exists(TokenPath)) File.Delete(TokenPath); } catch { }
        Hub.GoogleEvents.Clear();
        Hub.Save();
        Hub.Refresh();
        NotifyStateChanged();
    }

    public static async Task<List<GoogleCalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
    {
        var list = new List<GoogleCalendarInfo>();
        var access = await EnsureAccessTokenAsync(ct);
        if (string.IsNullOrEmpty(access)) return list;

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{CalendarBase}/users/me/calendarList");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var resp = await SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return list;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("items", out var items)) return list;

        foreach (var item in items.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var summary = item.TryGetProperty("summary", out var sumEl) ? sumEl.GetString() ?? id : id;
            var primary = item.TryGetProperty("primary", out var priEl) && priEl.GetBoolean();
            var color = item.TryGetProperty("backgroundColor", out var colEl) ? colEl.GetString() ?? "" : "";
            var role = item.TryGetProperty("accessRole", out var roleEl) ? roleEl.GetString() ?? "" : "";
            var canWrite = role is "owner" or "writer";
            var selected = !item.TryGetProperty("selected", out var selEl) || selEl.GetBoolean();
            if (!string.IsNullOrEmpty(id))
                list.Add(new GoogleCalendarInfo(id, primary ? $"{summary}（主日曆）" : summary, primary, color, canWrite, selected));
        }
        return list;
    }

    public static async Task EnsureRangeAsync(DateTime from, DateTime to)
    {
        if (!IsConnected || !Settings.Current.GoogleShowEvents) return;
        if (from >= cachedFrom && to <= cachedTo) return;
        cachedFrom = from < cachedFrom ? from.AddDays(-30) : cachedFrom;
        cachedTo = to > cachedTo ? to.AddDays(30) : cachedTo;
        await SyncAllAsync();
    }

    public static async Task<bool> SyncTasksOnlyAsync(CancellationToken ct = default)
    {
        if (!IsConnected) return false;
        await SyncLock.WaitAsync(ct);
        try
        {
            SetSyncing(true);
            var access = await EnsureAccessTokenAsync(ct);
            if (string.IsNullOrEmpty(access)) return false;

            await FlushPendingDeletesAsync(access, ct);
            if (Settings.Current.GoogleSyncTodo)
                await PushTodoTasksAsync(access, ct);

            Settings.Current.GoogleLastSyncAt = DateTime.Now;
            Settings.Current.Save();
            LastError = "";
            Application.Current?.Dispatcher.Invoke(() => Hub.Commit(ChangeSource.Sync, triggerSync: false));
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
        finally
        {
            SetSyncing(false);
            SyncLock.Release();
        }
    }

    public static async Task<bool> SyncAllAsync(CancellationToken ct = default)
    {
        if (!IsConnected) return false;
        await SyncLock.WaitAsync(ct);
        try
        {
            SetSyncing(true);
            var access = await EnsureAccessTokenAsync(ct);
            if (string.IsNullOrEmpty(access)) return false;

            await FlushPendingDeletesAsync(access, ct);
            if (Settings.Current.GoogleSyncTodo)
                await PushTodoTasksAsync(access, ct);

            if (Settings.Current.GoogleShowEvents)
                await PullEventsAsync(access, cachedFrom, cachedTo, ct);
            else
                Application.Current?.Dispatcher.Invoke(() => Hub.GoogleEvents.Clear());
            if (Settings.Current.GoogleTasksImport) await ImportTasksAsync(access, ct);

            Settings.Current.GoogleLastSyncAt = DateTime.Now;
            Settings.Current.Save();
            LastError = "";
            Application.Current?.Dispatcher.Invoke(() => Hub.Commit(ChangeSource.Sync, triggerSync: false));
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
        finally
        {
            SetSyncing(false);
            SyncLock.Release();
        }
    }

    // The input line's @time: a plain timed event on the calendar todos sync to.
    public static async Task<(bool Ok, string Message)> CreateEventAsync(string title, DateTime start, DateTime end)
    {
        if (!IsConnected) return (false, "要先在設定連結 Google 日曆，才能新增行程。");
        await SyncLock.WaitAsync();
        try
        {
            var access = await EnsureAccessTokenAsync(default);
            if (string.IsNullOrEmpty(access)) return (false, "Google 授權失效，請到設定重新連結。");
            var calId = string.IsNullOrWhiteSpace(Settings.Current.GoogleCalendarId) ? "primary" : Settings.Current.GoogleCalendarId;
            const string Format = "yyyy-MM-dd'T'HH:mm:sszzz";
            var payload = new
            {
                summary = title,
                start = new { dateTime = start.ToString(Format, CultureInfo.InvariantCulture) },
                end = new { dateTime = end.ToString(Format, CultureInfo.InvariantCulture) },
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var resp = await SendAsync(req);
            var json = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) return (false, $"新增行程失敗：{(int)resp.StatusCode} {ExtractError(json)}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var ev = new GoogleEvent
            {
                Id = root.GetProperty("id").GetString() ?? "",
                CalendarId = calId,
                Title = title,
                Start = start,
                End = end,
                HtmlLink = root.TryGetProperty("htmlLink", out var link) ? link.GetString() ?? "" : "",
            };
            Application.Current?.Dispatcher.Invoke(() =>
            {
                Hub.GoogleEvents.Add(ev);
                Hub.Commit(ChangeSource.GoogleEvents, triggerSync: false);
            });
            return (true, "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return (false, "新增行程失敗：" + ex.Message);
        }
        finally
        {
            SyncLock.Release();
        }
    }

    // 自己處理錯誤：Tasks 沒授權或沒啟用時，日曆照常同步。
    static async Task ImportTasksAsync(string access, CancellationToken ct)
    {
        if (!CanReadTasks) { TasksStatus = "還沒授權讀取 Google Tasks，請取消勾選後再勾一次。"; return; }
        try
        {
            var items = new List<ImportItem>();
            foreach (var list in await TaskPagesAsync($"{TasksBase}/users/@me/lists?maxResults=100", access, ct))
                foreach (var o in await TaskPagesAsync($"{TasksBase}/lists/{Uri.EscapeDataString(Text(list, "id"))}/tasks?showCompleted=false&maxResults=100", access, ct))
                {
                    if (Text(o, "title").Trim() is not { Length: > 0 } title || Text(o, "status") == "completed") continue;
                    // due 只有日期有意義，時間固定是 UTC 零點；換算時區會差一天
                    DateTime? due = DateTime.TryParseExact(Text(o, "due").Split('T')[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
                    items.Add(new(Text(o, "id"), title, Text(o, "notes"), Text(o, "webViewLink"), due));
                }
            var added = 0;
            Application.Current?.Dispatcher.Invoke(() => added = Imports.Add("google-tasks", items));
            TasksStatus = $"{DateTime.Now:HH:mm} 檢查過，{items.Count} 個未完成，新增 {added} 筆。";
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { TasksStatus = "Google Tasks 讀取失敗：" + e.Message; }

        static string Text(JsonElement o, string key) => o.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
    }

    static async Task<List<JsonElement>> TaskPagesAsync(string url, string access, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        for (var page = ""; page != null;)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + (page.Length > 0 ? $"&pageToken={Uri.EscapeDataString(page)}" : ""));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var resp = await SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == HttpStatusCode.Forbidden) throw new InvalidOperationException("被拒絕，請確認 Google Cloud 專案已啟用 Google Tasks API。" + ExtractError(json));
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{(int)resp.StatusCode} {ExtractError(json)}");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("items", out var items)) all.AddRange(items.EnumerateArray().Select(x => x.Clone()));
            page = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        }
        return all;
    }

    static async Task FlushPendingDeletesAsync(string access, CancellationToken ct)
    {
        List<PendingGoogleDelete> snapshot = [];
        Application.Current?.Dispatcher.Invoke(() => snapshot = Hub.PendingGoogleDeletes.ToList());
        if (snapshot.Count == 0) return;

        var done = new List<PendingGoogleDelete>();
        foreach (var item in snapshot)
        {
            var url = $"{CalendarBase}/calendars/{Uri.EscapeDataString(item.CalendarId)}/events/{Uri.EscapeDataString(item.EventId)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var resp = await SendAsync(req, ct);
            if (resp.IsSuccessStatusCode || resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                done.Add(item);
        }
        if (done.Count > 0)
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                foreach (var d in done) Hub.PendingGoogleDeletes.Remove(d);
            });
        }
    }

    static async Task PushTodoTasksAsync(string access, CancellationToken ct)
    {
        var calId = string.IsNullOrWhiteSpace(Settings.Current.GoogleCalendarId)
            ? "primary"
            : Settings.Current.GoogleCalendarId;

        List<TodoTask> tasks = [];
        Application.Current?.Dispatcher.Invoke(() => tasks = Hub.Tasks.ToList());

        foreach (var task in tasks)
        {
            if (task.InInbox || task.DueDate is not DateTime due) // 收件匣的還沒確認，不建立行程
            {
                if (!string.IsNullOrEmpty(task.GoogleEventId))
                {
                    var oldCal = string.IsNullOrEmpty(task.GoogleCalendarId) ? calId : task.GoogleCalendarId;
                    await DeleteRemoteEventAsync(access, oldCal, task.GoogleEventId, ct);
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        task.GoogleEventId = null;
                        task.GoogleCalendarId = null;
                        task.GoogleSyncedAt = null;
                    });
                }
                continue;
            }

            if (!string.IsNullOrEmpty(task.GoogleEventId) &&
                !string.IsNullOrEmpty(task.GoogleCalendarId) &&
                task.GoogleCalendarId != calId)
            {
                await DeleteRemoteEventAsync(access, task.GoogleCalendarId, task.GoogleEventId, ct);
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    task.GoogleEventId = null;
                    task.GoogleCalendarId = null;
                });
            }

            // 裝置同步時，另一台可能已經替這個任務建立行程，只是紀錄還沒傳過來
            if (string.IsNullOrEmpty(task.GoogleEventId) && await FindTaskEventAsync(access, calId, task.Id, ct) is { } found)
                Application.Current?.Dispatcher.Invoke(() => task.GoogleEventId = found);

            var moveDate = true;
            var (remoteDate, deleted) = string.IsNullOrEmpty(task.GoogleEventId) ? (null, false) : await RemoteDateAsync(access, calId, task.GoogleEventId, ct);
            if (deleted)
            {
                // 在 Google 刪除等於刪除任務；這邊也改過日期代表還要用，就重建行程
                var trashed = Application.Current?.Dispatcher.Invoke(() =>
                {
                    if (!Hub.Tasks.Contains(task)) return true;
                    if (task.GoogleSyncedDue is DateTime s && task.DueDate?.Date != s.Date)
                    {
                        task.GoogleEventId = null;
                        return false;
                    }
                    if (Trash.Put(new TrashItem { Task = task }))
                    {
                        Hub.Tasks.Remove(task);
                        Hub.Commit(ChangeSource.Tasks, triggerSync: false);
                    }
                    return true;
                });
                if (trashed != false) continue;
            }
            if (remoteDate is DateTime remote)
            {
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    if (RemoteWins(task.GoogleSyncedDue, task.DueDate, remote)) task.DueDate = remote;
                });
                if (task.DueDate is not DateTime now) continue; // 這段時間剛好清掉了截止日，下次同步再處理
                due = now;
                moveDate = remote != due.Date; // 日期一致就不碰時間，保留在 Google 設定的時段
            }

            var payload = BuildTaskEventPayload(task, moveDate ? due : null);
            var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            if (!string.IsNullOrEmpty(task.GoogleEventId))
            {
                var patchUrl = $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events/{Uri.EscapeDataString(task.GoogleEventId)}";
                using var req = new HttpRequestMessage(HttpMethod.Patch, patchUrl) { Content = body };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                using var resp = await SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        task.GoogleCalendarId = calId;
                        task.GoogleSyncedAt = DateTime.Now;
                        task.GoogleSyncedDue = due.Date;
                    });
                    continue;
                }
                if (resp.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
                    throw new InvalidOperationException($"更新 Google 事件失敗：{(int)resp.StatusCode}");
            }

            // 建立新事件
            var postUrl = $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events";
            using var postReq = new HttpRequestMessage(HttpMethod.Post, postUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(BuildTaskEventPayload(task, due)), Encoding.UTF8, "application/json")
            };
            postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var postResp = await SendAsync(postReq, ct);
            var postJson = await postResp.Content.ReadAsStringAsync(ct);
            if (!postResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"建立 Google 事件失敗：{(int)postResp.StatusCode} {ExtractError(postJson)}");

            using var doc = JsonDocument.Parse(postJson);
            var newId = doc.RootElement.GetProperty("id").GetString();
            Application.Current?.Dispatcher.Invoke(() =>
            {
                task.GoogleEventId = newId;
                task.GoogleCalendarId = calId;
                task.GoogleSyncedAt = DateTime.Now;
                task.GoogleSyncedDue = due.Date;
            });
        }
    }

    // 只有 Google 那邊改過、這邊沒動時才採用 Google 的日期；兩邊都改就以 DeskHub 為準。
    static bool RemoteWins(DateTime? synced, DateTime? local, DateTime remote) =>
        synced is DateTime s && remote != s.Date && local?.Date == s.Date;

    static async Task<string?> FindTaskEventAsync(string access, string calId, string taskId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events?maxResults=1&privateExtendedProperty={Uri.EscapeDataString("deskhubTaskId=" + taskId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var resp = await SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"讀取 Google 事件失敗：{(int)resp.StatusCode}"); // 不知道有沒有，就不能再建一個
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("items", out var items) && items.GetArrayLength() > 0 ? items[0].GetProperty("id").GetString() : null;
    }

    // 找不到（404）可能只是換了帳號或日曆，不算刪除，交給後面重建。
    static async Task<(DateTime? Date, bool Deleted)> RemoteDateAsync(string access, string calId, string eventId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events/{Uri.EscapeDataString(eventId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var resp = await SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound) return (null, false);
        if (resp.StatusCode is HttpStatusCode.Gone) return (null, true);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"讀取 Google 事件失敗：{(int)resp.StatusCode}"); // 不知道那邊改了沒，就不能蓋過去
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("status", out var status) && status.GetString() == "cancelled") return (null, true);
        if (!root.TryGetProperty("start", out var start)) return (null, false);
        if (start.TryGetProperty("date", out var date)) return (DateTime.Parse(date.GetString()!, CultureInfo.InvariantCulture), false);
        return (start.TryGetProperty("dateTime", out var time) ? DateTimeOffset.Parse(time.GetString()!, CultureInfo.InvariantCulture).LocalDateTime.Date : null, false);
    }

    // due 是 null 時不送日期，行程原本的時間不變。
    static object BuildTaskEventPayload(TodoTask task, DateTime? due)
    {
        static object Day(DateTime day) => new { date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), dateTime = (string?)null }; // 清掉 dateTime，有時段的行程才改得回全天
        var summary = task.IsDone ? $"✓ {task.Title}" : task.Title;
        var descParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(task.Note))
            descParts.Add(task.Note.Trim());
        if (task.Steps.Count > 0)
        {
            descParts.Add("子任務：");
            foreach (var s in task.Steps)
                descParts.Add($"{(s.Done ? "[x]" : "[ ]")} {s.Name}");
        }
        descParts.Add("— 由 DeskHub 待辦同步");

        var payload = new Dictionary<string, object>
        {
            ["summary"] = summary,
            ["description"] = string.Join("\n", descParts),
            ["extendedProperties"] = new { @private = new Dictionary<string, string> { ["deskhubTaskId"] = task.Id } },
        };
        if (due is DateTime d) (payload["start"], payload["end"]) = (Day(d.Date), Day(d.Date.AddDays(1)));
        return payload;
    }

    static async Task DeleteRemoteEventAsync(string access, string calId, string eventId, CancellationToken ct)
    {
        var url = $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events/{Uri.EscapeDataString(eventId)}";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var resp = await SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode && resp.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            throw new InvalidOperationException($"刪除 Google 事件失敗：{(int)resp.StatusCode}");
    }

    static async Task PullEventsAsync(string access, DateTime from, DateTime to, CancellationToken ct)
    {
        var calendars = await GetCalendarsAsync(ct);
        var colorMap = calendars.ToDictionary(c => c.Id, c => c.ColorHex, StringComparer.Ordinal);

        if (Settings.Current.GoogleVisibleCalendarIds.Count == 0 && calendars.Count > 0)
        {
            foreach (var c in calendars.Where(c => c.Selected || c.Primary))
                Settings.Current.GoogleVisibleCalendarIds.Add(c.Id);
            Settings.Current.Save();
        }

        var targetIds = Settings.Current.GoogleVisibleCalendarIds.Count > 0
            ? Settings.Current.GoogleVisibleCalendarIds.ToList()
            : [string.IsNullOrWhiteSpace(Settings.Current.GoogleCalendarId) ? "primary" : Settings.Current.GoogleCalendarId];

        var timeMin = Uri.EscapeDataString(new DateTimeOffset(from.Date).ToString("o", CultureInfo.InvariantCulture));
        var timeMax = Uri.EscapeDataString(new DateTimeOffset(to.Date.AddDays(1)).ToString("o", CultureInfo.InvariantCulture));

        var results = await Task.WhenAll(targetIds.Select(calId =>
            PullCalendarEventsAsync(access, calId, colorMap.GetValueOrDefault(calId, ""), timeMin, timeMax, ct)));

        var parsed = results.SelectMany(x => x).OrderBy(e => e.Start).ToList();

        Application.Current?.Dispatcher.Invoke(() =>
        {
            Hub.GoogleEvents.Clear();
            Hub.GoogleEvents.AddRange(parsed);
        });
    }

    static async Task<List<GoogleEvent>> PullCalendarEventsAsync(
        string access, string calId, string colorHex, string timeMin, string timeMax, CancellationToken ct)
    {
        var list = new List<GoogleEvent>();
        for (var page = ""; page != null;)
            page = await PullPageAsync(access, calId, colorHex, timeMin, timeMax, page, list, ct);
        return list;
    }

    // 把一頁行程加進 list，回傳下一頁的代號，沒有就是 null。
    static async Task<string?> PullPageAsync(
        string access, string calId, string colorHex, string timeMin, string timeMax, string page, List<GoogleEvent> list, CancellationToken ct)
    {
        var url = $"{CalendarBase}/calendars/{Uri.EscapeDataString(calId)}/events" +
                  $"?timeMin={timeMin}&timeMax={timeMax}&singleEvents=true&orderBy=startTime&maxResults=250" + (page.Length > 0 ? $"&pageToken={Uri.EscapeDataString(page)}" : "");

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var resp = await SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            throw new InvalidOperationException($"讀取 Google 日曆 ({calId}) 失敗：{(int)resp.StatusCode} {ExtractError(json)}");
        }

        using var doc = JsonDocument.Parse(json);
        var next = doc.RootElement.TryGetProperty("nextPageToken", out var token) ? token.GetString() : null;
        if (!doc.RootElement.TryGetProperty("items", out var items)) return next;

        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("status", out var st) && st.GetString() == "cancelled")
                continue;
            if (!item.TryGetProperty("start", out var startEl) || !item.TryGetProperty("end", out var endEl))
                continue;

            var ev = new GoogleEvent
            {
                Id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
                CalendarId = calId,
                ColorHex = colorHex,
                Title = item.TryGetProperty("summary", out var sumEl) ? sumEl.GetString() ?? "(無標題)" : "(無標題)",
                Description = item.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? "" : "",
                HtmlLink = item.TryGetProperty("htmlLink", out var linkEl) ? linkEl.GetString() ?? "" : "",
                Location = item.TryGetProperty("location", out var placeEl) ? placeEl.GetString() ?? "" : "",
            };
            ev.MeetingUrl = item.TryGetProperty("hangoutLink", out var meetEl) ? meetEl.GetString() ?? "" : EventActions.FindMeeting(ev.Location + "\n" + ev.Description);

            if (item.TryGetProperty("extendedProperties", out var ext) &&
                ext.TryGetProperty("private", out var priv) &&
                priv.TryGetProperty("deskhubTaskId", out var taskIdEl))
            {
                ev.DeskHubTaskId = taskIdEl.GetString();
            }

            if (startEl.TryGetProperty("date", out var sDate) && endEl.TryGetProperty("date", out var eDate))
            {
                ev.IsAllDay = true;
                ev.Start = DateTime.Parse(sDate.GetString()!, CultureInfo.InvariantCulture);
                ev.End = DateTime.Parse(eDate.GetString()!, CultureInfo.InvariantCulture);
            }
            else if (startEl.TryGetProperty("dateTime", out var sDt) && endEl.TryGetProperty("dateTime", out var eDt))
            {
                ev.IsAllDay = false;
                ev.Start = DateTimeOffset.Parse(sDt.GetString()!, CultureInfo.InvariantCulture).LocalDateTime;
                ev.End = DateTimeOffset.Parse(eDt.GetString()!, CultureInfo.InvariantCulture).LocalDateTime;
            }
            else continue;

            list.Add(ev);
        }
        return next;
    }

    internal static async Task<string?> EnsureAccessTokenAsync(CancellationToken ct)
    {
        if (tokens == null) return null;
        if (!string.IsNullOrEmpty(tokens.AccessToken) && DateTime.UtcNow < tokens.ExpiresAtUtc)
            return tokens.AccessToken;

        if (string.IsNullOrEmpty(tokens.RefreshToken))
        {
            NeedsReconnect = true;
            LastError = "登入憑證已過期，請重新連結 Google 帳號。";
            return null;
        }

        var clientId = Settings.Current.GoogleClientId.Trim();
        var clientSecret = Settings.Current.GoogleClientSecret.Trim();
        if (string.IsNullOrEmpty(clientId))
        {
            LastError = "缺少 Google OAuth Client ID。";
            return null;
        }

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["refresh_token"] = tokens.RefreshToken,
            ["grant_type"] = "refresh_token",
        };
        if (!string.IsNullOrEmpty(clientSecret))
            form["client_secret"] = clientSecret;

        using var resp = await Http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            NeedsReconnect = json.Contains("invalid_grant");
            LastError = NeedsReconnect ? "Google 登入已失效，請重新連結。" : $"更新憑證失敗：{(int)resp.StatusCode} {ExtractError(json)}";
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        NeedsReconnect = false;
        tokens.AccessToken = root.GetProperty("access_token").GetString() ?? "";
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        tokens.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
        SaveTokens(tokens);
        return tokens.AccessToken;
    }

    static async Task<string?> WaitForOAuthCodeAsync(TcpListener listener, string expectedState, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        using var client = await listener.AcceptTcpClientAsync(timeoutCts.Token);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

        var requestLine = await reader.ReadLineAsync(timeoutCts.Token);
        if (string.IsNullOrEmpty(requestLine)) return null;

        // 消耗 HTTP 標頭
        while (true)
        {
            var line = await reader.ReadLineAsync(timeoutCts.Token);
            if (string.IsNullOrEmpty(line)) break;
        }

        var parts = requestLine.Split(' ');
        var target = parts.Length >= 2 ? parts[1] : "/";
        var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
        var parameters = ParseQuery(query);

        var ok = parameters.TryGetValue("state", out var st) && st == expectedState
                 && parameters.TryGetValue("code", out var code) && !string.IsNullOrEmpty(code);

        var html = ok
            ? "<!doctype html><html><meta charset='utf-8'><body style='font-family:sans-serif;text-align:center;padding:48px'><h2>授權成功</h2><p>DeskHub 已連結您的 Google 日曆，現在可以關閉此分頁。</p></body></html>"
            : "<!doctype html><html><meta charset='utf-8'><body style='font-family:sans-serif;text-align:center;padding:48px'><h2>授權未完成</h2><p>請關閉此分頁並回到 DeskHub 重試。</p></body></html>";

        var bodyBytes = Encoding.UTF8.GetBytes(html);
        var header = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, timeoutCts.Token);
        await stream.WriteAsync(bodyBytes, timeoutCts.Token);
        await stream.FlushAsync(timeoutCts.Token);

        return ok ? parameters["code"] : null;
    }

    static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..idx].Replace('+', ' '));
            var v = Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
            dict[k] = v;
        }
        return dict;
    }

    internal static string ExtractError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error_description", out var desc))
                return desc.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? "";
                if (err.TryGetProperty("message", out var msg)) return msg.GetString() ?? "";
            }
        }
        catch { }
        return "";
    }

    static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static void SetSyncing(bool syncing)
    {
        IsSyncing = syncing;
        NotifyStateChanged();
    }

    static void NotifyStateChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(() => StateChanged?.Invoke());
    }

    #region Windows DPAPI Token Persistence

    static void SaveTokens(TokenData data)
    {
        Directory.CreateDirectory(Settings.Dir);
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data));
        var cipher = Protect(plain);
        File.WriteAllBytes(TokenPath, cipher);
    }

    static TokenData? LoadTokens()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            var cipher = File.ReadAllBytes(TokenPath);
            var plain = Unprotect(cipher);
            return JsonSerializer.Deserialize<TokenData>(Encoding.UTF8.GetString(plain));
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob { public int cbData; public nint pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, nint pOptionalEntropy,
        nint pvReserved, nint pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref DataBlob pDataIn, nint ppszDataDescr, nint pOptionalEntropy,
        nint pvReserved, nint pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint hMem);

    static byte[] Protect(byte[] data)
    {
        var inBlob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, inBlob.pbData, data.Length);
        var outBlob = new DataBlob();
        try
        {
            if (!CryptProtectData(ref inBlob, "DeskHub.GoogleAuth", 0, 0, 0, 0, out outBlob))
                throw new InvalidOperationException("DPAPI 加密失敗");
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
        }
    }

    static byte[] Unprotect(byte[] data)
    {
        var inBlob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, inBlob.pbData, data.Length);
        var outBlob = new DataBlob();
        try
        {
            if (!CryptUnprotectData(ref inBlob, 0, 0, 0, 0, 0, out outBlob))
                throw new InvalidOperationException("DPAPI 解密失敗");
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
        }
    }

    #endregion
}

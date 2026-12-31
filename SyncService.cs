using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace DeskHub;

// 把 Hub 和白板檔案接給同步引擎。只在畫面執行緒使用。
sealed class HubSync : ISyncLocal
{
    sealed record BoardMark(string Stamp, bool Shelved, string? Hash, List<string> Media);

    readonly Dictionary<string, string?> items = []; // 任務和隨手記的雜湊
    readonly Dictionary<string, BoardMark> boards = [];
    string itemsStamp = "", indexStamp = "";
    Dictionary<string, bool> shelved = []; // 索引裡的白板 → 已收起

    public int BoardReads { get; private set; } // 自我測試用

    public bool Busy => LocalIpcServer.UserIsEditing();

    static string StampOf(string path) => new FileInfo(path) is { Exists: true } f ? $"{f.LastWriteTimeUtc.Ticks}-{f.Length}" : "";
    static string ItemsStamp() => StampOf(Path.Combine(DataDir.Dir, "todo.json")) + "|" + StampOf(Path.Combine(DataDir.Dir, "notes.json"));

    // 看檔案的修改時間和大小，不看 Hub.Commit：白板存檔不經過那裡。
    public Dictionary<string, string?> Scan(IReadOnlyCollection<string> incoming)
    {
        if (incoming.Any(k => k.StartsWith("board:"))) WorkspaceWindow.FlushBoard();
        ScanItems();
        ScanBoards();
        var all = new Dictionary<string, string?>(items);
        foreach (var (id, mark) in boards) all["board:" + id] = mark.Hash;
        return all;
    }

    void ScanItems()
    {
        if (itemsStamp.Length > 0 && itemsStamp == ItemsStamp()) return;
        Hub.Save(); // 記憶體和檔案要一致，不然重新啟動後舊內容會被當成新的修改
        if (Hub.Status.Length > 0) throw new IOException(Hub.Status);
        items.Clear();
        foreach (var value in Hub.Tasks.Cast<object>().Concat(Hub.Notes)) items[SyncContent.KeyOf(value)] = SyncContent.HashOf(value);
        itemsStamp = ItemsStamp();
    }

    void ScanBoards()
    {
        var index = StampOf(BoardFiles.IndexPath);
        if (index != indexStamp || index.Length == 0)
        {
            var entries = BoardStore.TryLoadIndex() ?? throw new IOException("暫時讀不到白板清單。");
            shelved = entries.Where(x => BoardFiles.IsSafeId(x.Id)).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Shelved);
            indexStamp = index;
        }
        var files = Directory.Exists(BoardFiles.BoardsDir)
            ? new DirectoryInfo(BoardFiles.BoardsDir).GetFiles("*.json").Where(f => f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) && BoardFiles.IsSafeId(Path.GetFileNameWithoutExtension(f.Name)))
                .ToDictionary(f => Path.GetFileNameWithoutExtension(f.Name), f => $"{f.LastWriteTimeUtc.Ticks}-{f.Length}")
            : [];
        foreach (var gone in boards.Keys.Where(id => !files.ContainsKey(id) && !shelved.ContainsKey(id)).ToList()) boards.Remove(gone);
        foreach (var id in files.Keys.Union(shelved.Keys).ToList())
        {
            var (stamp, hidden) = (files.GetValueOrDefault(id, ""), shelved.GetValueOrDefault(id));
            if (stamp.Length == 0) { boards[id] = new("", hidden, null, []); continue; } // 索引裡有、檔案不見：要補回，不是刪除
            if (boards.GetValueOrDefault(id) is { } mark && mark.Stamp == stamp && mark.Shelved == hidden) continue;
            BoardReads++;
            BoardData? board;
            try { board = BoardFiles.ReadBoard(id); }
            catch (JsonException)
            {
                BoardStore.LoadBoard(id); // 壞掉的檔案改名保留
                board = null;
            }
            boards[id] = board == null ? new("", hidden, null, [])
                : new(stamp, hidden, SyncContent.HashOf(new SyncBoard { Board = board, Shelved = hidden }), [.. board.Nodes.Select(n => n.MediaPath).OfType<string>()]);
        }
    }

    public object? Read(string key)
    {
        var id = key[(key.IndexOf(':') + 1)..];
        if (key.StartsWith("task:")) return Hub.Tasks.Find(t => t.Id == id);
        if (key.StartsWith("note:")) return Hub.Notes.Find(n => n.Id == id);
        return BoardFiles.ReadBoard(id) is { } board ? new SyncBoard { Board = board, Shelved = BoardFiles.ReadIndex().Find(x => x.Id == id)?.Shelved == true } : null;
    }

    public void Apply(List<SyncChange> changes)
    {
        foreach (var copy in changes.SelectMany(c => c.Copies)) Keep(copy);

        foreach (var (key, value, write, _) in changes)
        {
            if (!write) continue;
            var id = key[(key.IndexOf(':') + 1)..];
            if (key.StartsWith("task:")) Put(Hub.Tasks, Hub.Tasks.Find(t => t.Id == id), (TodoTask?)value);
            else if (key.StartsWith("note:")) Put(Hub.Notes, Hub.Notes.Find(n => n.Id == id), (NoteItem?)value);
            else if (value is SyncBoard board) PutBoard(board);
            else
            {
                WorkspaceWindow.LeaveBoard(id);
                BoardStore.DeleteBoard(id);
            }
        }
        Hub.Commit(ChangeSource.Unknown, triggerSync: false);
        if (Hub.Status.Length > 0) throw new IOException(Hub.Status);
        if (!changes.Any(c => c.Key.StartsWith("board:"))) return;
        WorkspaceWindow.ReopenBoard();
        WorkspaceWindow.BoardListChanged();
    }

    static void Put<T>(List<T> list, T? mine, T? value) where T : class
    {
        if (value == null) { if (mine != null) list.Remove(mine); return; }
        if (mine == null) { list.Add(value); return; }
        // 就地更新：畫面和復原紀錄都握著原本的物件
        if (mine is TodoTask old && value is TodoTask now) now.GoogleSyncedAt = old.GoogleSyncedAt;
        foreach (var p in typeof(T).GetProperties()) if (p.CanWrite) p.SetValue(mine, p.GetValue(value));
    }

    static void PutBoard(SyncBoard value)
    {
        var board = value.Board;
        if (BoardFiles.ReadBoard(board.Id) is { } old) (board.ViewportX, board.ViewportY, board.Zoom) = (old.ViewportX, old.ViewportY, old.Zoom); // 每台看到的位置各自保留
        WorkspaceWindow.SaveBoard(board);
        if (BoardStore.TryLoadIndex()?.Find(x => x.Id == board.Id)?.Shelved != value.Shelved
            && !BoardStore.EditIndex(index => { if (index.Find(x => x.Id == board.Id) is { } entry) entry.Shelved = value.Shelved; }))
            throw new IOException("暫時讀不到白板清單。");
    }

    // 沒被採用的那份：任務和隨手記進回收桶，白板另存副本。ID 由內容決定，做過就不重複。
    static void Keep(object copy)
    {
        if (copy is SyncBoard { Board: var board })
        {
            if (!File.Exists(BoardFiles.BoardPath(board.Id))) BoardStore.SaveBoard(board);
            return;
        }
        var item = new TrashItem { Task = copy as TodoTask, Note = copy as NoteItem };
        item.Id = item.Task?.Id ?? item.Note!.Id;
        if (Hub.Trash.Any(x => x.Id == item.Id)) return;
        if (Trash.TryPut(item) is { Length: > 0 } error) throw new IOException("回收桶存檔失敗：" + error);
    }

    public List<string> Media() => [.. Hub.Tasks.SelectMany(t => t.Attachments).Select(a => a.Split('|')[0])
        .Concat(boards.Values.SelectMany(b => b.Media)).Where(IsPlainName).Distinct(StringComparer.OrdinalIgnoreCase)];

    // 名稱可能來自別台，只能落在 attachments 資料夾裡。
    static bool IsPlainName(string name) => name.Trim('.', ' ').Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}

// 裝置同步的排程與狀態。
static class SyncService
{
    public const string Folder = "folder", Drive = "drive";
    internal static TimeSpan StartLimit = TimeSpan.FromSeconds(10); // 自我測試會縮短
    static readonly TimeSpan QuitLimit = TimeSpan.FromSeconds(2);

    static readonly DispatcherTimer soon = new();
    static HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan }; // 每個請求自己限時
    static (string Key, SyncEngine Engine, HubSync Local, IFileStore Store)? link;
    static HashSet<string>? uploaded; // 遠端已經有的附件
    static DateTime lastRun, lastList;
    static CancellationTokenSource? running;
    static bool failed, warned;

    public static bool Enabled => Settings.Current.SyncMode is Folder && Settings.Current.SyncFolder.Length > 0 || Settings.Current.SyncMode is Drive;
    public static bool IsSyncing => running != null;
    public static DateTime? LastSync { get; private set; }
    public static string LastError { get; private set; } = "";
    public static SyncProblem Problem { get; private set; }
    public static event Action? StateChanged;

    static SyncService() => soon.Tick += (_, _) => { soon.Stop(); _ = RunAsync(); };

    // 自我測試用：不連網。
    internal static void UseForTest(HttpMessageHandler handler) { http = new HttpClient(handler); Disconnect(); }
    internal static HubSync? LocalForTest => link?.Local;
    internal static SyncState? StateForTest => link?.Engine.State;

    // 同步資料夾不能放在資料夾自己裡面。
    public static string? FolderProblem(string folder)
    {
        var (mine, theirs) = (Path.GetFullPath(DataDir.Dir) + "\\", Path.GetFullPath(folder).TrimEnd('\\') + "\\");
        return theirs.StartsWith(mine, StringComparison.OrdinalIgnoreCase) || mine.StartsWith(theirs, StringComparison.OrdinalIgnoreCase)
            ? "同步資料夾不能和 DeskHub 的資料夾重疊，請選其他位置。" : null;
    }

    public static void Disconnect()
    {
        running?.Cancel();
        soon.Stop();
        (link?.Store as IDisposable)?.Dispose();
        (link, uploaded, LastSync, LastError, Problem, failed, warned) = (null, null, null, "", SyncProblem.Other, false, false);
        StateChanged?.Invoke();
    }

    static (string Key, SyncEngine Engine, HubSync Local, IFileStore Store) Link()
    {
        var key = Settings.Current.SyncMode + "|" + Settings.Current.SyncFolder;
        if (link is { } now && now.Key == key) return now;
        (link?.Store as IDisposable)?.Dispose();
        uploaded = null;
        IFileStore store;
        if (Settings.Current.SyncMode == Drive) store = new DriveStore(http);
        else
        {
            var folder = new FolderStore(Settings.Current.SyncFolder);
            folder.Changed += () => Application.Current?.Dispatcher.BeginInvoke(() => Soon(1));
            store = folder;
        }
        var local = new HubSync();
        var engine = new SyncEngine(local, new SnapshotTarget(store), Path.Combine(DataDir.Dir, SyncState.FileName), $"{Environment.MachineName}|{DataDir.Dir}");
        link = (key, engine, local, store);
        return link.Value;
    }

    // 啟動：畫面先用本機資料，日曆等這一輪結束再開始，最多等 10 秒。
    public static async Task StartAsync()
    {
        if (Enabled)
        {
            var first = RunAsync();
            await Task.WhenAny(first, Task.Delay(StartLimit));
            if (!first.IsCompleted) running?.Cancel();
        }
        if (GoogleCalendarService.IsConnected) await GoogleCalendarService.SyncAllAsync();
    }

    public static void Soon(double seconds = 5)
    {
        if (!Enabled || Application.Current?.Dispatcher.CheckAccess() != true) return;
        soon.Stop();
        soon.Interval = TimeSpan.FromSeconds(seconds);
        soon.Start();
    }

    // 每 15 秒呼叫一次。Drive 沒有通知，使用中每次都查；其他時候每分鐘一次。
    public static void Tick()
    {
        if (!Enabled) return;
        var active = Settings.Current.SyncMode == Drive && !failed && Application.Current.Windows.OfType<Window>().Any(w => w.IsActive);
        if (active || (DateTime.UtcNow - lastRun).TotalSeconds >= 55) _ = RunAsync();
    }

    public static void OnActivated()
    {
        if (Enabled && (DateTime.UtcNow - lastRun).TotalSeconds >= 5) _ = RunAsync();
    }

    public static async Task RunAsync()
    {
        if (!Enabled) return;
        if (running != null) { Soon(); return; }
        using var stop = running = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        lastRun = DateTime.UtcNow;
        StateChanged?.Invoke();
        try
        {
            var (_, engine, local, store) = Link();
            if (!await engine.PullAsync(stop.Token)) { Soon(); return; } // 使用者正在編輯
            await engine.PushAsync(stop.Token);
            await SyncMediaAsync(local, store, stop.Token);
            (LastSync, LastError, Problem, failed, warned) = (DateTime.Now, "", SyncProblem.Other, false, false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (stop.IsCancellationRequested) return; // 已經換了同步方式
            (LastError, Problem, failed) = (e.Message, (e as SyncException)?.Problem ?? SyncProblem.Other, true);
            if (e is not (SyncException or HttpRequestException or IOException or UnauthorizedAccessException)) Log.Write("裝置同步失敗", e);
            if (Problem == SyncProblem.Reconnect && !warned && !SettingsWindow.IsOpen) // 設定頁自己有按鈕
            {
                warned = true;
                Toast.Post("裝置同步", "需要雲端硬碟的權限", e.Message, Palette.Res("Error"), SettingsWindow.Open, null, ("重新連結 Google 帳號以授權雲端硬碟", () => _ = ReconnectAsync()));
            }
        }
        finally
        {
            running = null;
            StateChanged?.Invoke();
        }
    }

    public static async Task<string> ReconnectAsync()
    {
        var (ok, message) = await GoogleCalendarService.ConnectAsync();
        if (!ok) return message;
        if (!GoogleCalendarService.CanUseDrive) return "授權頁上沒有勾選雲端硬碟，請再連結一次並勾選。";
        await RunAsync();
        return "";
    }

    // 附件用 GUID 命名，內容不會變，只要補缺的。文字先同步，附件還沒到的下次再抓。
    static async Task SyncMediaAsync(HubSync local, IFileStore store, CancellationToken ct)
    {
        var names = local.Media();
        var here = names.Where(n => File.Exists(AttachmentStore.ResolvePath(n))).ToList();
        var missing = names.Except(here).ToList();
        if (missing.Count == 0 && here.All(n => uploaded?.Contains(n) == true)) return;
        if (uploaded == null || missing.Count > 0 && (DateTime.UtcNow - lastList).TotalSeconds >= 55)
        {
            uploaded = (await store.ListAsync(true, ct)).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            lastList = DateTime.UtcNow;
        }
        // shortcut: 遠端的附件不會自動刪除，離線的裝置可能還在用；佔太多空間時再加有寬限期的清理。
        var problem = "";
        foreach (var name in here.Where(n => !uploaded.Contains(n)))
        {
            try
            {
                using var file = new FileStream(AttachmentStore.ResolvePath(name), FileMode.Open, FileAccess.Read, FileShare.Read);
                await store.WriteAsync(name, true, file, ct);
                uploaded.Add(name);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = e.Message; } // 一個檔案有問題不擋住其他的
        }
        var added = false;
        foreach (var name in missing.Where(uploaded.Contains))
        {
            var path = AttachmentStore.ResolvePath(name);
            try
            {
                Directory.CreateDirectory(AttachmentStore.Dir);
                using (var file = File.Create(path + ".tmp")) await store.ReadAsync(name, true, file, ct);
                File.Move(path + ".tmp", path, overwrite: true);
                added = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = e.Message; }
        }
        if (added) Hub.Refresh(ChangeSource.Unknown);
        if (problem.Length > 0) throw new IOException("有附件沒有同步：" + problem);
    }

    // 結束程式前補傳，最多等 2 秒；來不及就等下次啟動。
    public static void Flush()
    {
        if (!Enabled) return;
        running?.Cancel();
        try { Link().Engine.Flush(QuitLimit); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }
}

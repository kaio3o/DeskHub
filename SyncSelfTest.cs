using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace DeskHub;

// 裝置同步的自我測試：這個程式是一台，另一台用 Peer 假裝，中間是假的 Google Drive。
static class SyncSelfTest
{
    sealed class FakeDrive : HttpMessageHandler
    {
        sealed class Entry
        {
            public JsonObject About = [];
            public byte[] Bytes = [];
        }

        readonly Dictionary<string, Entry> files = [];
        int next;
        public int Downloads, Uploads;
        public string? Refuse; // 403 的內容
        public bool Hang;

        public int Folders(string name) => files.Values.Count(f => (string?)f.About["name"] == name);
        public string? ParentOf(string name) => (string?)files.Values.First(f => (string?)f.About["name"] == name).About["parents"]?[0];
        public string AddFolder(string created)
        {
            var id = $"f{++next}";
            files[id] = new() { About = new() { ["id"] = id, ["name"] = "DeskHubSync", ["createdTime"] = created, ["appProperties"] = new JsonObject { ["deskhub"] = "root" } } };
            return id;
        }
        public void Remove(Func<string, bool> name)
        {
            foreach (var id in files.Where(f => name((string)f.Value.About["name"]!)).Select(f => f.Key).ToList()) files.Remove(id);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            HttpResponseMessage Reply(JsonNode json, int code = 200) => new((HttpStatusCode)code) { Content = new StringContent(json.ToJsonString()) };
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            if (Refuse != null) return new(HttpStatusCode.Forbidden) { Content = new StringContent(Refuse) };
            var (path, query) = (req.RequestUri!.AbsolutePath, Uri.UnescapeDataString(req.RequestUri.Query));
            var id = path.Split('/')[^1];
            if (path.StartsWith("/session/"))
            {
                files[id].Bytes = await req.Content!.ReadAsByteArrayAsync(ct);
                files[id].About["md5Checksum"] = Convert.ToHexStringLower(MD5.HashData(files[id].Bytes));
                Uploads++;
                return Reply(files[id].About.DeepClone());
            }
            if (req.Method == HttpMethod.Get && id == "files")
            {
                string Quoted(string after) => query[(query.IndexOf(after) + after.Length)..].Split('\'')[0];
                var found = query.Contains(" in parents")
                    ? files.Values.Where(f => (string?)f.About["parents"]?[0] == Quoted("q='"))
                    : files.Values.Where(f => (string?)f.About["appProperties"]?["deskhub"] == Quoted("value='"));
                return Reply(new JsonObject { ["files"] = new JsonArray([.. found.Select(f => f.About.DeepClone())]) });
            }
            if (req.Method == HttpMethod.Get)
            {
                Downloads++;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(files[id].Bytes) };
            }
            if (req.Method == HttpMethod.Post)
            {
                id = $"n{++next}";
                var about = (JsonObject)JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
                (about["id"], about["createdTime"]) = (id, $"2026-01-02T00:00:{next:00}Z");
                files[id] = new() { About = about };
            }
            else if (!files.ContainsKey(id)) return Reply(new JsonObject(), 404);
            else if (query.Contains("addParents=")) files[id].About["parents"] = new JsonArray(query[(query.IndexOf("addParents=") + 11)..].Split('&')[0]);
            var reply = Reply(files[id].About.DeepClone());
            if (query.Contains("uploadType=resumable")) reply.Headers.Location = new($"https://www.googleapis.com/session/{id}");
            return reply;
        }
    }

    // 另一台電腦：資料只放在記憶體。
    sealed class Peer : ISyncLocal
    {
        public readonly Dictionary<string, object> Data = [];
        readonly SyncEngine engine;
        public Peer(IFileStore store, string dir) => engine = new(this, new SnapshotTarget(store), Path.Combine(dir, SyncState.FileName), "peer");
        public bool Busy => false;
        public Dictionary<string, string?> Scan(IReadOnlyCollection<string> incoming) => Data.ToDictionary(x => x.Key, x => (string?)SyncContent.HashOf(x.Value));
        public object? Read(string key) => Data.GetValueOrDefault(key);
        public void Apply(List<SyncChange> changes)
        {
            foreach (var c in changes)
            {
                if (!c.Write) continue;
                if (c.Value == null) Data.Remove(c.Key); else Data[c.Key] = Copy(c.Value);
            }
        }
        public void Put(object value) => Data[SyncContent.KeyOf(value)] = value;
        public T? Get<T>(string key) where T : class => Data.GetValueOrDefault(key) as T;
        public void Sync() => Wait(Go());
        async Task<bool> Go() { await engine.PullAsync(default); await engine.PushAsync(default); return true; }
        static object Copy(object x) => SyncContent.Read(SyncContent.KeyOf(x), SyncContent.Write(x))!;
    }

    static T Wait<T>(Task<T> work)
    {
        var frame = new DispatcherFrame();
        work.ContinueWith(_ => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        return work.GetAwaiter().GetResult();
    }

    static bool Until(Func<bool> done, int ms = 4000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < ms) Wait(Task.Delay(30).ContinueWith(_ => true));
        return done();
    }

    static void Sync()
    {
        Until(() => !SyncService.IsSyncing);
        Wait(SyncService.RunAsync().ContinueWith(_ => true));
    }

    public static bool Run(string dir)
    {
        if (!DataDir.Dir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return false; // 絕不碰真實資料
        var all = true;
        void Check(bool ok, string what)
        {
            if (ok) return;
            all = false;
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "deskhub-sync-selftest.txt"), $"{DateTime.Now:s} 失敗：{what}（{SyncService.LastError}）\n");
        }
        try
        {
            var drive = new FakeDrive();
            GoogleCalendarService.UseForTest(drive);
            SyncService.UseForTest(drive);
            WorkspaceWindow.ForceClose();
            Settings.Current.SyncMode = SyncService.Drive;
            WithDrive(drive, new Peer(new DriveStore(new HttpClient(drive)), dir), Check);
            Settings.Current.SyncMode = "";
            SyncService.Disconnect();
            FolderWatch(Directory.CreateDirectory(Path.Combine(dir, "shared")).FullName, Check);
        }
        finally
        {
            Settings.Current.SyncMode = Settings.Current.SyncFolder = "";
            SyncService.Disconnect();
            GoogleCalendarService.Disconnect();
            WorkspaceWindow.ForceClose();
        }
        return all;
    }

    static void WithDrive(FakeDrive drive, Peer peer, Action<bool, string> check)
    {
        var task = new TodoTask { Title = "這台的", GoogleSyncedAt = DateTime.Now };
        Hub.Tasks.Add(task);
        Hub.Commit();
        var board = new BoardData { Id = "syncboard", Name = "同步圖", ViewportX = 7, Nodes = [new BoardNode { Id = "n", Kind = "image", Title = "甲", MediaPath = "0123.png" }] };
        BoardStore.SaveBoard(board);
        Directory.CreateDirectory(AttachmentStore.Dir);
        File.WriteAllText(AttachmentStore.ResolvePath("0123.png"), "pic");

        Sync(); peer.Sync();
        var remote = peer.Get<SyncBoard>("board:syncboard");
        check(peer.Get<TodoTask>("task:" + task.Id)?.Title == "這台的" && remote?.Board.Nodes is [{ Title: "甲" }], "任務和白板會傳到另一台");
        check(drive.Folders("DeskHubSync") == 1 && drive.Folders("0123.png") == 1, "放進看得見的資料夾，附件也上傳");

        // 沒有變更：不下載、不上傳、不讀白板；只改一塊只讀一塊，而且不靠 Hub.Commit
        Sync(); Sync();
        var (down, up, reads) = (drive.Downloads, drive.Uploads, SyncService.LocalForTest!.BoardReads);
        Sync();
        check((drive.Downloads, drive.Uploads, SyncService.LocalForTest.BoardReads) == (down, up, reads), "沒有變更時不讀也不寫");
        board.Nodes[0].Title = "乙";
        BoardStore.SaveBoard(board);
        Sync(); peer.Sync();
        check(SyncService.LocalForTest.BoardReads == reads + 1 && peer.Get<SyncBoard>("board:syncboard")!.Board.Nodes[0].Title == "乙", "只重讀改過的白板");
        up = drive.Uploads;
        board.ViewportX = 99;
        BoardStore.SaveBoard(board);
        Sync();
        check(drive.Uploads == up, "移動畫面不會上傳");

        // 另一台改：就地更新，白板的檢視位置不變；開著的白板也會換
        WorkspaceWindow.Open("board");
        Settings.Current.LastBoardId = "syncboard";
        WorkspaceWindow.ShowBoardNode("syncboard", null);
        var view = BoardStore.LoadBoard("syncboard").ViewportX;
        peer.Get<TodoTask>("task:" + task.Id)!.Title = "另一台改的";
        peer.Get<SyncBoard>("board:syncboard")!.Board.Nodes[0].Title = "丙";
        peer.Put(new NoteItem { Id = "peernote", Content = "手機記的" });
        peer.Sync(); Sync();
        check(task.Title == "另一台改的" && task.GoogleSyncedAt != null && Hub.Tasks.Contains(task), "任務就地更新");
        check(Hub.Notes.Any(n => n.Id == "peernote"), "收到新的隨手記");
        check(BoardStore.LoadBoard("syncboard") is { Nodes: [{ Title: "丙" }] } shown && shown.ViewportX == view, "開著的白板會更新，檢視位置不變");
        up = drive.Uploads;
        Sync(); peer.Sync(); Sync();
        check(drive.Uploads == up, "收到之後不會再傳回去");

        // 開著的白板被另一台刪掉：不會又被存回去
        peer.Data.Remove("board:syncboard");
        peer.Sync(); Sync();
        WorkspaceWindow.FlushBoard();
        Sync(); peer.Sync();
        check(!File.Exists(BoardFiles.BoardPath("syncboard")) && !peer.Data.ContainsKey("board:syncboard") && BoardStore.LoadIndex().All(x => x.Id != "syncboard"), "開著的白板被刪除後不會復活");
        WorkspaceWindow.ForceClose();

        // 兩邊同時改：較新的勝出，沒被採用的進回收桶
        peer.Get<TodoTask>("task:" + task.Id)!.Title = "另一台又改";
        peer.Sync();
        Thread.Sleep(5);
        task.Title = "這台又改";
        Hub.Commit();
        Sync(); peer.Sync(); Sync();
        check(task.Title == "這台又改" && peer.Get<TodoTask>("task:" + task.Id)!.Title == "這台又改" && Hub.Trash.Count(x => x.Task?.Title == "另一台又改") == 1, "衝突的內容留在回收桶，只有一份");

        // 附件：缺的會補下載
        File.Delete(AttachmentStore.ResolvePath("0123.png"));
        peer.Get<TodoTask>("task:" + task.Id)!.Attachments.Add("0123.png|照片.png");
        peer.Sync(); Sync();
        check(File.Exists(AttachmentStore.ResolvePath("0123.png")) && File.ReadAllText(AttachmentStore.ResolvePath("0123.png")) == "pic", "缺少的附件會下載");

        // 遠端檔案被刪：重傳，本機不變
        drive.Remove(name => name.StartsWith("device-") || name == "DeskHubSync");
        Sync();
        check(drive.Folders(SnapshotTarget.FileOf(SyncService.StateForTest!.DeviceId)) == 1 && Hub.Tasks.Contains(task), "遠端檔案被刪會重傳");
        peer.Sync(); Sync();

        // todo.json 損壞：重新啟動後狀態會忘掉，不會變成刪除
        var path = Path.Combine(DataDir.Dir, "todo.json");
        var old = SyncService.StateForTest!.DeviceId;
        SyncService.Disconnect();
        File.WriteAllText(path, "{ broken");
        check(new JsonStore<List<TodoTask>>(path).Warning != null && !File.Exists(Path.Combine(DataDir.Dir, SyncState.FileName)), "資料檔損壞時忘掉同步狀態");
        Hub.Tasks.Clear(); // 重新啟動後讀到的是空的
        Sync(); peer.Sync();
        check(Hub.Tasks.Any(t => t.Id == task.Id) && peer.Data.ContainsKey("task:" + task.Id) && SyncService.StateForTest!.DeviceId != old, "損壞後從另一台補回");

        // 還原舊備份：備份裡沒有的不會從另一台刪掉
        SyncService.Disconnect();
        var restore = Directory.CreateDirectory(Path.Combine(DataDir.Dir, "restore")).FullName;
        File.WriteAllText(Path.Combine(restore, "todo.json"), "[]");
        File.WriteAllText(Path.Combine(restore, "notes.json"), "[]");
        Backup.Apply(DataDir.Dir);
        Hub.Tasks.Clear(); Hub.Notes.Clear();
        Sync(); peer.Sync();
        check(peer.Data.ContainsKey("task:" + task.Id) && Hub.Tasks.Any(t => t.Id == task.Id), "還原舊備份不會刪掉另一台的資料");

        // 兩個同名資料夾：檔案都搬進最舊的
        var oldest = drive.AddFolder("2020-01-01T00:00:00Z");
        SyncService.Disconnect();
        Hub.Notes.Add(new NoteItem { Content = "搬家" });
        Hub.Commit();
        Sync();
        check(drive.ParentOf(SnapshotTarget.FileOf(SyncService.StateForTest!.DeviceId)) == oldest && drive.Folders("DeskHubSync") == 2, "同名資料夾收斂到最舊的，空的不刪");

        // 403 有三種，只有權限不足才要重新連結
        SyncProblem After(string body) { drive.Refuse = body; Sync(); return SyncService.Problem; }
        check(After("""{"error":{"errors":[{"reason":"userRateLimitExceeded"}]}}""") == SyncProblem.Limited
            && After("""{"error":{"errors":[{"reason":"accessNotConfigured"}]}}""") == SyncProblem.ApiDisabled
            && After("""{"error":{"errors":[{"reason":"insufficientPermissions"}]}}""") == SyncProblem.Reconnect, "分辨 403 的原因");
        SettingsWindow.Open();
        var window = System.Windows.Application.Current.Windows.OfType<SettingsWindow>().Single();
        check(window.FindName("SyncReconnectBtn") is System.Windows.Controls.Button { Visibility: System.Windows.Visibility.Visible }, "設定頁出現重新連結按鈕");
        window.Close();
        drive.Refuse = null;
        Sync();
        check(SyncService.LastError == "" && SyncService.Problem == SyncProblem.Other, "恢復後錯誤會清掉");

        // 卡住時：啟動不等它，關閉也不等它
        drive.Hang = true;
        SyncService.StartLimit = TimeSpan.FromMilliseconds(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        GoogleCalendarService.Disconnect();
        Wait(SyncService.StartAsync().ContinueWith(_ => true));
        check(clock.ElapsedMilliseconds < 3000, "啟動時同步卡住不會一直等");
        GoogleCalendarService.UseForTest(drive);
        Hub.Notes.Add(new NoteItem { Content = "關閉前" });
        Hub.Commit();
        clock.Restart();
        SyncService.Flush();
        check(clock.ElapsedMilliseconds < 4000 && SyncService.StateForTest!.Unpushed, "關閉時上傳卡住最多等 2 秒");
        drive.Hang = false;
        SyncService.Flush();
        peer.Sync();
        check(peer.Data.Values.OfType<NoteItem>().Any(n => n.Content == "關閉前"), "關閉前會補傳");
    }

    static void FolderWatch(string root, Action<bool, string> check)
    {
        using var store = new FolderStore(root);
        var hits = 0;
        store.Changed += () => Interlocked.Increment(ref hits);
        Wait(store.ListAsync(false, default));
        Wait(store.WriteAsync("device-me.json", false, new MemoryStream(Encoding.UTF8.GetBytes("{}")), default));
        File.WriteAllText(Path.Combine(root, "~syncthing~device-x.json.tmp"), "x");
        Until(() => hits > 0, 600);
        check(hits == 0, "自己的檔案和暫存檔不觸發");
        AtomicFile.Write(Path.Combine(root, "device-other.json"), "{}"); // 寫暫存檔再改名
        check(Until(() => hits > 0), "改名覆蓋會觸發");
        check(Wait(store.ListAsync(false, default)).Select(f => f.Name).Order().SequenceEqual(["device-me.json", "device-other.json"]), "只列出裝置檔");
        var missing = false;
        try { Wait(new FolderStore(Path.Combine(root, "沒接上")).ListAsync(false, default)); } catch (DirectoryNotFoundException) { missing = true; }
        check(missing && !Directory.Exists(Path.Combine(root, "沒接上")), "資料夾不存在時不自動建立");
        check(SyncService.FolderProblem(Path.Combine(DataDir.Dir, "x")) != null && SyncService.FolderProblem(root) == null, "不能選 DeskHub 自己的資料夾");
    }
}

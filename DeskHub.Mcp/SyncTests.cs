using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace DeskHub.Mcp;

// 裝置同步的合併與中斷測試：多台裝置共用一個記憶體裡的遠端。
static class SyncTests
{
    sealed class Cloud : IFileStore
    {
        public readonly Dictionary<string, (byte[] Bytes, int Version)> Files = [];
        public int Reads, Writes;
        int next;

        public Task<List<StoredFile>> ListAsync(bool attachments, CancellationToken ct) =>
            Task.FromResult(Files.Select(f => new StoredFile(f.Key, f.Value.Version.ToString())).ToList());
        public Task ReadAsync(string name, bool attachment, Stream into, CancellationToken ct) { Reads++; into.Write(Files[name].Bytes); return Task.CompletedTask; }
        public Task<string> WriteAsync(string name, bool attachment, Stream from, CancellationToken ct)
        {
            Writes++;
            var bytes = new MemoryStream();
            from.CopyTo(bytes);
            Files[name] = (bytes.ToArray(), ++next);
            return Task.FromResult(next.ToString());
        }
    }

    // 一台裝置。Data 相當於磁碟上的資料檔；Restart 只留下磁碟上的東西。
    sealed class Device : ISyncLocal
    {
        readonly Cloud cloud;
        readonly string statePath, name;
        public readonly Dictionary<string, object> Data = [];
        public readonly List<object> Copies = [];
        public readonly HashSet<string> Missing = [];
        public Action<int>? OnWrite; // 套用時每寫完一筆呼叫一次
        public bool Busy { get; set; }
        public SyncEngine Engine = null!;

        public Device(Cloud cloud, string dir, string name)
        {
            (this.cloud, this.name, statePath) = (cloud, name, Path.Combine(dir, name, SyncState.FileName));
            Restart();
        }

        public string StatePath => statePath;
        public void Restart() => Engine = new(this, new SnapshotTarget(cloud), statePath, name);

        public Dictionary<string, string?> Scan(IReadOnlyCollection<string> incoming)
        {
            var all = Data.ToDictionary(x => x.Key, x => (string?)SyncContent.HashOf(x.Value));
            foreach (var key in Missing) all[key] = null;
            return all;
        }
        public object? Read(string key) => Data.GetValueOrDefault(key);
        public void Apply(List<SyncChange> changes)
        {
            var done = 0;
            foreach (var c in changes)
            {
                Copies.AddRange(c.Copies.Where(x => Copies.All(y => SyncContent.KeyOf(y) != SyncContent.KeyOf(x))));
                if (c.Write)
                {
                    if (c.Value == null) Data.Remove(c.Key); else Data[c.Key] = Clone(c.Value);
                    Missing.Remove(c.Key);
                }
                OnWrite?.Invoke(++done);
            }
        }

        public void Put(object value) => Data[SyncContent.KeyOf(value)] = Clone(value);
        public void Note(string id, string text) => Put(new NoteItem { Id = id, Content = text, CreatedAt = new(2026, 1, 1) });
        public string? Text(string id) => (Data.GetValueOrDefault("note:" + id) as NoteItem)?.Content;
        public async Task Sync()
        {
            await Engine.PullAsync(default);
            await Engine.PushAsync(default);
        }
        static object Clone(object x) => SyncContent.Read(SyncContent.KeyOf(x), JsonSerializer.SerializeToNode(x, x.GetType(), DataJson.Options))!;
    }

    public static async Task RunAsync(string dir, Action<bool, string> check)
    {
        MergeRules(check);
        var n = 0;
        (Cloud, Device A, Device B) Pair()
        {
            var (cloud, home) = (new Cloud(), Path.Combine(dir, (++n).ToString()));
            return (cloud, new(cloud, home, "a"), new(cloud, home, "b"));
        }
        async Task Settle(params Device[] all) { for (var i = 0; i < 3; i++) foreach (var d in all) await d.Sync(); }

        {
            var (cloud, a, b) = Pair();
            a.Note("1", "一"); a.Note("2", "二");
            await Settle(a, b);
            check(b.Text("1") == "一" && b.Text("2") == "二", "新增會傳到另一台");
            b.Note("1", "改過"); b.Data.Remove("note:2");
            await Settle(b, a);
            check(a.Text("1") == "改過" && a.Text("2") == null, "修改和刪除會傳回來");
            var (writes, reads) = (cloud.Writes, cloud.Reads);
            await Settle(a, b);
            check(cloud.Writes == writes && cloud.Reads == reads, "沒有變更時不讀也不寫");

            a.Note("1", "甲改"); await Task.Delay(5); b.Note("1", "乙改");
            await Settle(a, b);
            check(a.Text("1") == "乙改" && b.Text("1") == "乙改", "兩邊同時改：都採用較新的");
            check(a.Copies.Concat(b.Copies).OfType<NoteItem>().Any(x => x.Content == "甲改" && x.Id != "1"), "落敗的內容另外留著");

            a.Data.Remove("note:1"); b.Note("1", "還要用");
            await Settle(a, b);
            check(a.Text("1") == "還要用" && b.Text("1") == "還要用", "一邊刪、一邊改：保留修改的");

            cloud.Files.Clear();
            await Settle(a, b);
            check(cloud.Files.Count == 2 && a.Text("1") == "還要用", "遠端檔案不見會重傳，不會刪本機資料");

            var key = SnapshotTarget.FileOf(a.Engine.State.DeviceId);
            a.Note("3", "壓縮"); await a.Sync();
            var zipped = new MemoryStream();
            using (var gzip = new GZipStream(zipped, CompressionMode.Compress, true)) gzip.Write(cloud.Files[key].Bytes);
            cloud.Files[key] = (zipped.ToArray(), 9999);
            await b.Sync();
            check(b.Text("3") == "壓縮", "讀得懂 gzip");
            cloud.Files[key] = (Encoding.UTF8.GetBytes("""{"Format":1,"Rec"""), 10000);
            await b.Sync();
            check(b.Text("3") == "壓縮", "只寫到一半的檔案先略過");
            cloud.Files[key] = (Encoding.UTF8.GetBytes("""{"Format":99}"""), 10001);
            try { await b.Sync(); check(false, "較新的格式要停止同步"); } catch (SyncException) { check(true, "較新的格式要停止同步"); }
        }
        {
            // 資料檔損壞後狀態會被忘掉：本機是空的，也不能刪掉別台的資料
            var (_, a, b) = Pair();
            a.Note("1", "一"); await Settle(a, b);
            a.Data.Clear(); SyncState.Forget(Path.GetDirectoryName(a.StatePath)!); a.Restart();
            await Settle(a, b);
            check(a.Text("1") == "一" && b.Text("1") == "一", "忘掉狀態後從遠端補回");
            b.Data.Clear(); b.Missing.Add("note:1");
            await Settle(b, a);
            check(a.Text("1") == "一" && b.Text("1") == "一", "檔案不見從遠端補回，不當成刪除");
            var id = a.Engine.State.DeviceId;
            check(SyncState.Load(a.StatePath, "別台").DeviceId != id && SyncState.Load(a.StatePath, "a").DeviceId == id, "資料夾複製到別台會換裝置 ID");
        }
        {
            // 白板：副本不連到子白板，兩台得到同一份副本
            var (_, a, b) = Pair();
            SyncBoard Board(string title, double x = 0) => new() { Board = new() { Id = "B", Name = "圖", CreatedAt = new(2026, 1, 1), ViewportX = x, Nodes = [new() { Id = "n", Title = title, ChildBoardId = "C" }] } };
            a.Put(Board("原")); await Settle(a, b);
            check(SyncContent.HashOf(Board("原", 5)) == SyncContent.HashOf(Board("原")), "只移動畫面不算修改");
            a.Put(Board("甲")); await Task.Delay(5); b.Put(Board("乙"));
            await a.Sync(); await b.Sync(); await a.Sync();
            var copies = a.Copies.Concat(b.Copies).OfType<SyncBoard>().ToList();
            check(copies.Count > 0 && copies.All(c => c.Board.Name == "圖（衝突副本）" && c.Board.Nodes[0] is { Title: "甲", ChildBoardId: null }) && copies.Select(c => c.Board.Id).Distinct().Count() == 1, "白板衝突副本");
            check(SyncContent.Read("board:index", SyncContent.Write(new SyncBoard { Board = new() { Id = "index" } })) == null
                && SyncContent.Read("board:../x", SyncContent.Write(new SyncBoard { Board = new() { Id = "../x" } })) == null, "危險的白板 ID 不收");
        }
        {
            // 還在編輯時不套用，之後補上
            var (_, a, b) = Pair();
            a.Note("1", "一"); await a.Sync();
            b.Busy = true; await b.Sync();
            check(b.Text("1") == null, "編輯中不套用");
            b.Busy = false; await b.Sync();
            check(b.Text("1") == "一", "編輯完補上");
        }

        await Interrupted(Pair, Settle, check);
    }

    // 資料檔已經寫入，sync_state.json 卻沒有轉正就中斷。
    static async Task Interrupted(Func<(Cloud, Device A, Device B)> pair, Func<Device[], Task> settle, Action<bool, string> check)
    {
        async Task Crash(Device d, int after)
        {
            FileStream? held = null;
            d.OnWrite = i =>
            {
                if (i == after) held = File.Open(d.StatePath, FileMode.Open, FileAccess.Read, FileShare.Read); // 讓後面的狀態檔寫不進去
                if (i > after) throw new IOException("中斷");
            };
            var failed = false;
            try { await d.Sync(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
            held?.Dispose();
            d.OnWrite = null;
            d.Restart();
            check(failed, "真的有中斷");
        }
        async Task<(Cloud, Device A, Device B)> Start()
        {
            var (cloud, a, b) = pair();
            a.Note("1", "舊"); await settle([a, b]);
            a.Note("1", "新"); await a.Sync();
            return (cloud, a, b);
        }

        {
            var (cloud, a, b) = await Start();
            await Crash(b, 1);
            var writes = cloud.Writes;
            await settle([b, a]);
            check(b.Text("1") == "新" && cloud.Writes == writes && a.Copies.Count + b.Copies.Count == 0 && !b.Engine.State.Entries["note:1"].Versions.ContainsKey(b.Engine.State.DeviceId), "中斷後遠端沒變：不增加版本、不再上傳");
        }
        {
            var (cloud, a, b) = await Start();
            await Crash(b, 1);
            a.Note("1", "更新"); await a.Sync();
            await settle([b, a]);
            var writes = cloud.Writes;
            await settle([b, a]);
            check(a.Text("1") == "更新" && b.Text("1") == "更新" && a.Copies.Count + b.Copies.Count == 0 && cloud.Writes == writes, "中斷後遠端又改：採用新版，沒有衝突副本");
        }
        {
            var (_, a, b) = await Start();
            a.Data.Remove("note:1"); await a.Sync();
            await Crash(b, 1);
            await settle([b, a]);
            check(a.Text("1") == null && b.Text("1") == null, "中斷的是刪除：不會復活");
        }
        {
            var (_, a, b) = await Start();
            await Crash(b, 1);
            a.Note("1", "甲又改"); await a.Sync(); await Task.Delay(5);
            b.Note("1", "乙手動改");
            await settle([b, a]);
            check(a.Text("1") == "乙手動改" && b.Text("1") == "乙手動改" && a.Copies.Concat(b.Copies).OfType<NoteItem>().Any(x => x.Content == "甲又改"), "中斷後又手動改：兩份都留得住");
        }
        {
            // 5 筆待辦和 2 塊白板，寫到第 3 筆中斷
            var (cloud, a, b) = pair();
            void Fill(string text)
            {
                for (var i = 0; i < 5; i++) a.Put(new TodoTask { Id = $"t{i}", Title = text, CreatedAt = new(2026, 1, 1) });
                for (var i = 0; i < 2; i++) a.Put(new SyncBoard { Board = new() { Id = $"b{i}", Name = text, CreatedAt = new(2026, 1, 1) } });
            }
            Fill("舊"); await settle([a, b]);
            Fill("新"); await a.Sync();
            await Crash(b, 3);
            string Titles(Device d) => string.Join(",", d.Data.Values.Select(x => x is TodoTask t ? t.Title : ((SyncBoard)x).Board.Name));
            check(Titles(b).Split(',').Count(x => x == "舊") is > 0 and < 7, "真的只寫了一部分");
            var writes = cloud.Writes;
            await settle([b, a]);
            check(Titles(b) == Titles(a) && !Titles(b).Contains('舊') && cloud.Writes == writes && a.Copies.Count + b.Copies.Count == 0, "寫到一半中斷：沒寫到的不算本機修改");
        }
        {
            // 連預定結果都寫不進去時，資料不能動
            var (_, a, b) = await Start();
            using (File.Open(b.StatePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                try { await b.Sync(); check(false, "狀態檔寫不進去要失敗"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { check(b.Text("1") == "舊", "狀態檔寫不進去就不套用"); }
            await settle([b, a]);
            check(b.Text("1") == "新", "之後會補上");
        }
        {
            // 關閉前上傳卡住也要準時回來
            var (_, a, _) = pair();
            a.Note("1", "一");
            var slow = new SyncEngine(a, new SnapshotTarget(new Stuck()), a.StatePath, "a");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            check(!slow.Flush(TimeSpan.FromMilliseconds(300)) && clock.ElapsedMilliseconds < 2000 && slow.State.Unpushed, "上傳卡住時照樣能關閉，下次補傳");
        }
    }

    sealed class Stuck : IFileStore
    {
        public Task<List<StoredFile>> ListAsync(bool attachments, CancellationToken ct) => Task.FromResult<List<StoredFile>>([]);
        public Task ReadAsync(string name, bool attachment, Stream into, CancellationToken ct) => Task.CompletedTask;
        public Task<string> WriteAsync(string name, bool attachment, Stream from, CancellationToken ct) { Thread.Sleep(3000); return Task.FromResult(""); }
    }

    static void MergeRules(Action<bool, string> check)
    {
        SyncVersion V(string hash, int time, params (string, int)[] v) => new() { Hash = hash, Modified = new DateTime(2026, 1, 1).AddMinutes(time), Versions = v.ToDictionary(x => x.Item1, x => x.Item2) };
        var all = new[] { V("x", 5, ("a", 1)), V("y", 3, ("a", 2)), V("z", 9, ("a", 1), ("b", 1)), V("", 20, ("b", 2)), V("x", 5, ("c", 1)), V("w", 5, ("c", 1)) };
        string Show(SyncVersion v) => $"{v.Hash}|{v.Modified:O}|{string.Join(",", v.Versions.OrderBy(k => k.Key))}";
        var same = true;
        foreach (var a in all) foreach (var b in all) same &= Show(SyncMerge.Merge(a, b).Result) == Show(SyncMerge.Merge(b, a).Result) && Show(SyncMerge.Merge(a, a).Result) == Show(a);
        check(same, "合併和順序無關，重複合併不變");
        check(SyncMerge.Merge(all[0], all[1]) is { Result.Hash: "y", Lost: null }, "包含對方的版本就採用，不看時鐘");
        check(SyncMerge.Merge(all[0], all[4]) is { Result: { Hash: "x", Versions.Count: 2 }, Lost: null }, "內容相同只合併版本");
        check(SyncMerge.Merge(all[0], all[3]) is { Result.Hash: "x", Lost: null }, "刪除輸給修改");
    }
}

using System.Text.Json;

namespace DeskHub;

// 一筆要套用到本機的變更。Write 為 false 時本機已經是這份內容，只需要處理 Copies（沒被採用、另外留著的那幾份）。
sealed record SyncChange(string Key, object? Value, bool Write, List<object> Copies);

// 引擎看到的本機資料。
interface ISyncLocal
{
    bool Busy { get; } // 使用者正在打字或拖曳，這時不能換掉資料
    // 每筆的雜湊。null 代表應該存在但檔案不見了，要從遠端補回，不能當成刪除。暫時讀不到就拋例外。
    Dictionary<string, string?> Scan(IReadOnlyCollection<string> incoming);
    object? Read(string key);
    void Apply(List<SyncChange> changes);
}

// 上次同步時每筆記錄的樣子，存在 sync_state.json。
sealed class SyncState
{
    public const string FileName = "sync_state.json";

    // Pending 是正要寫進資料檔的結果。中途當掉時，用它分辨磁碟上是已經寫好的，還是原本的。
    public sealed class Entry : SyncVersion
    {
        public SyncVersion? Pending { get; set; }
    }

    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string Home { get; set; } = ""; // 整個資料夾複製到另一台時會對不上，那一台就換新的裝置 ID
    public bool Unpushed { get; set; } = true;
    public Dictionary<string, Entry> Entries { get; set; } = [];

    public static SyncState Load(string path, string home)
    {
        if (File.Exists(path))
            try
            {
                if (JsonSerializer.Deserialize<SyncState>(AtomicFile.Read(path), DataJson.Options) is { } state && state.Home == home) return state;
            }
            catch (JsonException) { }
        return new SyncState { Home = home };
    }

    public void Save(string path) => AtomicFile.Write(path, JsonSerializer.Serialize(this, DataJson.Options));

    // 本機資料不是使用者自己刪掉的（檔案損壞、還原備份）就要忘掉這份狀態，否則會把其他裝置的資料也刪掉。
    public static void Forget(string dataDir)
    {
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path)) File.Delete(path);
    }

    // 回傳本機有沒有新的修改。
    public bool Scan(Dictionary<string, string?> current)
    {
        var changed = false;
        foreach (var key in Entries.Keys.Union(current.Keys).ToList())
        {
            if (!current.TryGetValue(key, out var hash)) hash = "";
            var entry = Entries.GetValueOrDefault(key);
            if (hash == null) { Entries.Remove(key); continue; }
            if (entry == null) Entries[key] = entry = new Entry();
            else if (entry.Pending is { } pending)
            {
                entry.Pending = null;
                if (hash == pending.Hash) { Accept(entry, pending); continue; }
                if (hash == entry.Hash)
                {
                    if (entry.Versions.Count == 0) Entries.Remove(key); // 還沒寫到的新記錄，之後重新合併
                    continue;
                }
            }
            if (hash == entry.Hash) continue;
            entry.Hash = hash;
            entry.Versions = new(entry.Versions) { [DeviceId] = entry.Versions.GetValueOrDefault(DeviceId) + 1 };
            entry.Modified = new[] { DateTime.UtcNow, entry.Modified.AddMilliseconds(1) }.Max(); // 時鐘慢的電腦，後來的修改也要比較新
            Unpushed = changed = true;
        }
        return changed;
    }

    public static void Accept(Entry entry, SyncVersion now)
    {
        (entry.Hash, entry.Versions, entry.Modified, entry.Pending) = (now.Hash, now.Versions, now.Modified, null);
    }
}

// 同步的流程：比對本機 → 拉回遠端 → 合併 → 套用 → 推送。除了等待網路，全部在呼叫端的執行緒上進行。
sealed class SyncEngine(ISyncLocal local, ISyncTarget target, string statePath, string home)
{
    SyncState? state;

    public SyncState State => state ??= SyncState.Load(statePath, home);

    // 回傳 false 代表使用者正在編輯，這次沒有做完，晚點再試。
    public async Task<bool> PullAsync(CancellationToken ct)
    {
        if (local.Busy) return false;
        Scan([]);
        var pulled = await target.PullAsync(State.DeviceId, ct);
        if (pulled.Count == 0) return true;
        if (local.Busy || ct.IsCancellationRequested) { target.Reset(); return false; }
        try
        {
            Scan([.. pulled.Select(r => r.Key).Distinct()]); // 等待下載時可能又改過
            Merge(pulled);
        }
        catch
        {
            target.Reset(); // 沒套用完的要重新拉回
            throw;
        }
        return true;
    }

    public void Scan(IReadOnlyCollection<string> incoming)
    {
        var current = local.Scan(incoming);
        if (current.Any(x => x.Value == null && State.Entries.ContainsKey(x.Key))) target.Reset();
        if (State.Scan(current)) State.Save(statePath);
    }

    void Merge(List<SyncRecord> pulled)
    {
        var results = new List<(SyncVersion Version, SyncChange Change)>();
        var merged = false;
        foreach (var group in pulled.GroupBy(r => r.Key))
        {
            var entry = State.Entries.GetValueOrDefault(group.Key);
            SyncVersion? now = entry;
            object? value = null;
            var taken = false;
            var lost = new List<object>();
            foreach (var remote in group)
            {
                if (now == null) { (now, value, taken) = (remote.Version, remote.Value, true); continue; }
                var (result, loser) = SyncMerge.Merge(now, remote.Version);
                if (result == now) continue;
                if (loser != null && (loser == remote.Version ? remote.Value : taken ? value : local.Read(group.Key)) is { } left) lost.Add(left);
                if (result.Hash != now.Hash) (value, taken) = (remote.Value, true);
                merged |= result != remote.Version;
                now = result;
            }
            if (now == null || now == entry) continue;
            var write = now.Hash != (entry?.Hash ?? "");
            var kept = lost.Count == 0 ? null : write ? value : local.Read(group.Key);
            results.Add((now, new(group.Key, value, write, [.. lost.Select(x => SyncContent.CopyOfLost(x, kept)).OfType<object>()])));
        }
        if (results.Count == 0) return;

        // 先記下預定結果，寫不進去就不動資料
        foreach (var (version, change) in results)
        {
            if (!State.Entries.TryGetValue(change.Key, out var entry)) State.Entries[change.Key] = entry = new();
            entry.Pending = version;
        }
        State.Unpushed |= merged;
        try { State.Save(statePath); }
        catch
        {
            foreach (var (_, change) in results)
                if (State.Entries[change.Key] is { Versions.Count: 0 }) State.Entries.Remove(change.Key);
                else State.Entries[change.Key].Pending = null;
            throw;
        }

        var changes = results.Select(r => r.Change).Where(c => c.Write || c.Copies.Count > 0).ToList();
        if (changes.Count > 0) local.Apply(changes);

        foreach (var (version, change) in results)
        {
            // 以實際存下的內容為準，才不會被當成新的修改又傳回去。該刪的還在、該有的不見就留著 Pending，下次再判斷。
            var hash = change.Write ? SyncContent.HashOf(local.Read(change.Key)) : version.Hash;
            if (hash.Length == 0 != version.Deleted) { target.Reset(); continue; }
            SyncState.Accept(State.Entries[change.Key], new() { Hash = hash, Versions = version.Versions, Modified = version.Modified });
        }
        State.Save(statePath);
    }

    public bool NeedsPush => State.Unpushed || target.NeedsPush;

    public async Task PushAsync(CancellationToken ct)
    {
        if (!NeedsPush) return;
        var records = Prepare();
        State.Unpushed = false; // 上傳期間又改到的會再設回來；檔案裡仍是 true，中途當掉會重傳
        try { await target.PushAsync(State.DeviceId, records, ct); }
        catch { State.Unpushed = true; throw; }
        State.Save(statePath);
    }

    // 關閉程式前用：畫面執行緒停在這裡等，所以上傳整段放到背景。來不及就等下次啟動。
    public bool Flush(TimeSpan limit)
    {
        Scan([]);
        if (!State.Unpushed) return true;
        var records = Prepare();
        using var stop = new CancellationTokenSource(limit);
        try { if (!Task.Run(() => target.PushAsync(State.DeviceId, records, stop.Token)).Wait(limit)) return false; }
        catch (AggregateException) { return false; }
        State.Unpushed = false;
        State.Save(statePath);
        return true;
    }

    List<SyncRecord> Prepare()
    {
        State.Save(statePath); // 版本要先存好；上傳後才當掉的話，同一個版本號不能再配上別的內容
        var records = new List<SyncRecord>();
        foreach (var (key, entry) in State.Entries)
        {
            if (entry.Pending != null || entry.Versions.Count == 0) continue;
            var value = entry.Deleted ? null : local.Read(key);
            if (value == null != entry.Deleted) continue; // 剛好又變了，下次比對會處理
            records.Add(new(key, new() { Hash = entry.Hash, Versions = entry.Versions, Modified = entry.Modified }, value));
        }
        return records;
    }
}

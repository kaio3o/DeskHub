using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub;

enum SyncProblem { Other, Reconnect, ApiDisabled, Limited }

// 可以直接顯示給使用者看的同步錯誤。
sealed class SyncException(string message, SyncProblem problem = SyncProblem.Other) : Exception(message)
{
    public SyncProblem Problem => problem;
}

// 記錄存在哪裡。以記錄為單位，日後換成一筆一檔的資料庫也接得上。
interface ISyncTarget
{
    // 只回傳上次之後有變的。
    Task<List<SyncRecord>> PullAsync(string device, CancellationToken ct);
    Task PushAsync(string device, List<SyncRecord> records, CancellationToken ct);
    bool NeedsPush { get; } // 自己的那份在遠端不見了
    void Reset(); // 忘掉看過什麼，下次全部重新拉回
}

// Version 只用來判斷和上次是否相同。
sealed record StoredFile(string Name, string Version);

// 裝置檔（device-*.json）和附件的存放處。
interface IFileStore
{
    Task<List<StoredFile>> ListAsync(bool attachments, CancellationToken ct);
    Task ReadAsync(string name, bool attachment, Stream into, CancellationToken ct);
    Task<string> WriteAsync(string name, bool attachment, Stream from, CancellationToken ct); // 回傳新的 Version
}

// 每台裝置只寫自己的 device-{id}.json，內容是完整資料；讀的時候讀所有裝置的。
sealed class SnapshotTarget(IFileStore store) : ISyncTarget
{
    public const int Format = 1; // 舊版讀不懂的改動才加一

    sealed class Item
    {
        public string Key { get; set; } = "";
        public Dictionary<string, int> Versions { get; set; } = [];
        public DateTime Modified { get; set; }
        public bool Deleted { get; set; }
        public JsonNode? Data { get; set; }
    }

    sealed class Snapshot
    {
        public int Format { get; set; }
        public string Machine { get; set; } = "";
        public List<Item> Records { get; set; } = [];
    }

    Dictionary<string, string> seen = [];

    public bool NeedsPush { get; private set; }

    public static string FileOf(string device) => $"device-{device}.json";
    public static bool IsDeviceFile(string? name) =>
        name != null && name.StartsWith("device-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    public void Reset() => seen = [];

    public async Task<List<SyncRecord>> PullAsync(string device, CancellationToken ct)
    {
        var files = await store.ListAsync(false, ct);
        NeedsPush = files.All(f => f.Name != FileOf(device));
        var records = new List<SyncRecord>();
        var read = new Dictionary<string, string>(seen);
        foreach (var file in files)
        {
            if (seen.GetValueOrDefault(file.Name) == file.Version) continue;
            using var bytes = new MemoryStream();
            await store.ReadAsync(file.Name, false, bytes, ct);
            Snapshot? snapshot = null;
            try { snapshot = Parse(bytes.ToArray()); }
            catch (Exception e) when (e is JsonException or InvalidDataException) { }
            if (snapshot == null)
            {
                if (file.Name == FileOf(device)) NeedsPush = true;
                continue; // 同步軟體可能只寫到一半，下次再讀
            }
            if (snapshot.Format > Format) throw new SyncException($"「{snapshot.Machine}」的 DeskHub 比較新，請先更新這台電腦的 DeskHub 再同步。");
            foreach (var item in snapshot.Records)
            {
                var value = item.Deleted ? null : SyncContent.Read(item.Key, item.Data);
                if (value == null != item.Deleted || item.Versions.Count == 0) continue;
                records.Add(new(item.Key, new() { Hash = SyncContent.HashOf(value), Versions = item.Versions, Modified = item.Modified }, value));
            }
            read[file.Name] = file.Version;
        }
        seen = read;
        return records;
    }

    public async Task PushAsync(string device, List<SyncRecord> records, CancellationToken ct)
    {
        var snapshot = new Snapshot
        {
            Format = Format,
            Machine = Environment.MachineName,
            Records = [.. records.Select(r => new Item { Key = r.Key, Versions = r.Version.Versions, Modified = r.Version.Modified, Deleted = r.Value == null, Data = r.Value == null ? null : SyncContent.Write(r.Value) })],
        };
        // shortcut: 每次重傳整份、不壓縮，方便直接打開來看；檔案大到幾 MB 時改寫 gzip，讀取已經支援。
        using var bytes = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(snapshot, DataJson.Options));
        var version = await store.WriteAsync(FileOf(device), false, bytes, ct).ConfigureAwait(false);
        seen = new(seen) { [FileOf(device)] = version };
        NeedsPush = false;
    }

    static Snapshot? Parse(byte[] bytes)
    {
        if (bytes is not [0x1f, 0x8b, ..]) return JsonSerializer.Deserialize<Snapshot>(bytes, DataJson.Options);
        using var zip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Snapshot>(zip, DataJson.Options);
    }
}

// 一般資料夾：NAS、Syncthing 或雲端硬碟的桌面版。
sealed class FolderStore(string root) : IFileStore, IDisposable
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(30), Transfer = TimeSpan.FromMinutes(10);

    FileSystemWatcher? watcher;
    string lastWritten = ""; // 自己的檔案不用通知

    // 在背景執行緒觸發。
    public event Action? Changed;

    string PathOf(string name, bool attachment) => attachment ? Path.Combine(root, "attachments", Path.GetFileName(name)) : Path.Combine(root, Path.GetFileName(name));

    static string VersionOf(FileInfo file) => $"{file.LastWriteTimeUtc.Ticks}-{file.Length}";

    // 網路磁碟斷線時，連檢查資料夾都可能卡很久，而且無法中斷，所以放背景並限時。
    static async Task<T> InBackground<T>(Func<T> work, TimeSpan limit, CancellationToken ct)
    {
        try { return await Task.Run(work, ct).WaitAsync(limit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw new IOException("同步資料夾沒有回應。"); }
    }

    public Task<List<StoredFile>> ListAsync(bool attachments, CancellationToken ct) => InBackground<List<StoredFile>>(() =>
    {
        // 不自動建立：可能只是磁碟還沒接上
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"找不到同步資料夾：{root}");
        Watch();
        var dir = new DirectoryInfo(attachments ? Path.Combine(root, "attachments") : root);
        if (!dir.Exists) return [];
        return [.. dir.EnumerateFiles().Where(f => attachments ? !f.Name.EndsWith(".tmp") : SnapshotTarget.IsDeviceFile(f.Name)).Select(f => new StoredFile(f.Name, VersionOf(f)))];
    }, Limit, ct);

    public Task ReadAsync(string name, bool attachment, Stream into, CancellationToken ct) => InBackground(() =>
    {
        using var file = new FileStream(PathOf(name, attachment), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.CopyTo(into);
        return true;
    }, Transfer, ct);

    public Task<string> WriteAsync(string name, bool attachment, Stream from, CancellationToken ct) => InBackground(() =>
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"找不到同步資料夾：{root}");
        var path = PathOf(name, attachment);
        if (attachment) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        else lastWritten = name;
        AtomicFile.Write(path, from);
        return VersionOf(new FileInfo(path));
    }, Transfer, ct);

    void Watch()
    {
        lock (this)
        {
            if (watcher != null) return;
            try
            {
                var w = new FileSystemWatcher(root);
                void Notify(object? s, FileSystemEventArgs e)
                {
                    if (SnapshotTarget.IsDeviceFile(e.Name) && !string.Equals(e.Name, lastWritten, StringComparison.OrdinalIgnoreCase)) Changed?.Invoke();
                }
                w.Changed += Notify;
                w.Created += Notify;
                w.Renamed += Notify; // Syncthing 和 AtomicFile 都是寫好暫存檔再改名
                w.Error += (_, _) => // 通知太多或磁碟斷線：丟掉，下次列檔時重建
                {
                    lock (this) { if (watcher == w) { watcher = null; w.Dispose(); } }
                    Changed?.Invoke();
                };
                w.EnableRaisingEvents = true;
                watcher = w;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { } // 不支援通知的磁碟仍有定時檢查
        }
    }

    public void Dispose()
    {
        lock (this) { watcher?.Dispose(); watcher = null; }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskHub;

// 資料放哪裡，以及由它衍生的 Pipe 與 Mutex 名稱。主程式和 MCP 都從這裡取，兩邊才對得上。
static class DataDir
{
    static readonly string Default = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub");

    public static readonly string Dir = Path.GetFullPath(
        Environment.GetEnvironmentVariable("DESKHUB_DATA_DIR") is { Length: > 0 } custom ? custom : Default);

    static readonly string Hash = HashOf(Dir);

    public static readonly string PipeName = $"DeskHub.Control.{Hash}";
    public static readonly string LockName = $@"Local\DeskHub.DataLock.{Hash}";
    // 預設資料夾沿用舊名稱：舊版 DeskHub 開著時，新版和 MCP 都要認得它。
    public static readonly string SingleName = Hash == HashOf(Default) ? "DeskHub.single" : $"DeskHub.single.{Hash}";

    static string HashOf(string dir) => Sha256Hex(Path.TrimEndingDirectorySeparator(dir).ToLowerInvariant(), 8);

    public static string Sha256Hex(string text, int length) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..length];

    public static bool AppRunning
    {
        get
        {
            try
            {
                if (!Mutex.TryOpenExisting(SingleName, out var single)) return false;
                single.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException) { return true; } // 存在但打不開，一樣是有人開著
        }
    }

    // 離線讀寫的鎖。主程式啟動時也要經過一次，才不會在 MCP 寫到一半時載入舊資料。
    public static T Locked<T>(Func<T> work)
    {
        using var gate = new Mutex(false, LockName);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException("Data files are locked by another process; please retry.");
        }
        catch (AbandonedMutexException) { } // 上一個持有者當掉了，鎖已經到手
        try { return work(); }
        finally { gate.ReleaseMutex(); }
    }
}

static class DataJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, // 未排位的隨手記座標是 NaN
    };
}

static class AtomicFile
{
    static readonly int[] RetryMs = [50, 150, 300];

    public static string Read(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < RetryMs.Length)
            {
                Thread.Sleep(RetryMs[attempt]);
            }
        }
    }

    // Write beside, then swap: a crash mid-write leaves the old file intact.
    public static void Write(string path, string content) => Write(path, tmp => File.WriteAllText(tmp, content));

    public static void Write(string path, Stream content) => Write(path, tmp =>
    {
        content.Position = 0; // 重試時從頭寫
        using var file = File.Create(tmp);
        content.CopyTo(file);
    });

    static void Write(string path, Action<string> fill)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                fill(path + ".tmp");
                File.Move(path + ".tmp", path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < RetryMs.Length)
            {
                Thread.Sleep(RetryMs[attempt]); // 防毒或備份程式常會短暫占住檔案
            }
        }
    }
}

// One value in one local JSON file.
class JsonStore<T> where T : new()
{
    readonly string path;
    public T Value { get; } = new();
    public string? Warning { get; }

    public JsonStore(string path)
    {
        this.path = path;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!File.Exists(path))
        {
            if (Path.GetFileName(path) is "todo.json" or "notes.json") SyncState.Forget(dir); // 檔案不見不是使用者刪了全部
            return;
        }
        // Read errors other than bad JSON propagate, so an unreadable file is never overwritten with an empty one.
        try { Value = JsonSerializer.Deserialize<T>(AtomicFile.Read(path), DataJson.Options) ?? new(); }
        catch (JsonException)
        {
            if (Path.GetFileName(path) is "todo.json" or "notes.json") SyncState.Forget(dir);
            var backup = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(path, backup);
            Warning = "資料檔損壞，原檔已改名保留：" + backup;
        }
    }

    public void Save() => AtomicFile.Write(path, JsonSerializer.Serialize(Value, DataJson.Options));
}

// 白板檔案：boards/index.json 與 boards/{boardId}.json。讀不到或壞掉時拋例外，由呼叫端決定怎麼處理。
static class BoardFiles
{
    public static string BoardsDir => Path.Combine(DataDir.Dir, "boards");
    public static string IndexPath => Path.Combine(BoardsDir, "index.json");
    public static string BoardPath(string id) => Path.Combine(BoardsDir, $"{SanitizeId(id)}.json");

    public static bool IsSafeId(string id) => id.Length > 0 && SanitizeId(id) == id && !id.Equals("index", StringComparison.OrdinalIgnoreCase);

    static string SanitizeId(string id) =>
        string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));

    public static List<BoardIndexEntry> ReadIndex() =>
        File.Exists(IndexPath) ? JsonSerializer.Deserialize<List<BoardIndexEntry>>(AtomicFile.Read(IndexPath), DataJson.Options) ?? [] : [];

    public static void SaveIndex(List<BoardIndexEntry> entries) =>
        AtomicFile.Write(IndexPath, JsonSerializer.Serialize(entries, DataJson.Options));

    // 檔案不存在時回傳 null。
    public static BoardData? ReadBoard(string id)
    {
        var path = BoardPath(id);
        if (!File.Exists(path)) return null;
        var board = JsonSerializer.Deserialize<BoardData>(AtomicFile.Read(path), DataJson.Options);
        if (board == null) return null;
        board.Id = string.IsNullOrWhiteSpace(board.Id) ? id : board.Id;
        board.Zoom = Math.Clamp(board.Zoom <= 0 || double.IsNaN(board.Zoom) ? 1.0 : board.Zoom, 0.2, 3.0);
        board.Nodes ??= [];
        board.Edges ??= [];
        return board;
    }

    public static void WriteBoard(BoardData board)
    {
        board.UpdatedAt = DateTime.Now;
        AtomicFile.Write(BoardPath(board.Id), JsonSerializer.Serialize(board, DataJson.Options));
    }

    public static void SaveBoard(BoardData board, List<BoardIndexEntry> index)
    {
        WriteBoard(board);

        var existing = index.FirstOrDefault(x => x.Id == board.Id);
        if (existing == null)
            index.Add(new BoardIndexEntry { Id = board.Id, Name = board.Name, ParentBoardId = board.ParentBoardId, UpdatedAt = board.UpdatedAt });
        else
        {
            existing.Name = board.Name;
            existing.ParentBoardId = board.ParentBoardId;
            existing.UpdatedAt = board.UpdatedAt;
        }
        SaveIndex(index);
    }

    // 子白板沒有自己的名字，一律跟著它的節點（或連動的任務）。
    public static string TitleOf(BoardNode node, List<TodoTask> tasks)
    {
        var title = tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId)?.Title ?? node.Title;
        return string.IsNullOrWhiteSpace(title) ? "子白板" : title;
    }

    // 從頂層白板沿著節點往下走得到的白板。節點移除或復原後沒有入口的子白板不算在內；檔案留著，復原時才接得回來。
    public static List<(BoardData Board, string Name, string? ParentId)> Reachable(List<BoardIndexEntry> top, List<TodoTask> tasks, Func<string, string, BoardData> load)
    {
        var found = top.Select(x => (Board: load(x.Id, x.Name), x.Name, ParentId: (string?)null)).ToList();
        var seen = found.Select(x => x.Board.Id).ToHashSet();
        for (var i = 0; i < found.Count; i++)
            foreach (var node in found[i].Board.Nodes)
                if (!string.IsNullOrEmpty(node.ChildBoardId) && seen.Add(node.ChildBoardId))
                {
                    var name = TitleOf(node, tasks);
                    found.Add((load(node.ChildBoardId, name), name, found[i].Board.Id));
                }
        return found;
    }
}

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;

namespace DeskHub;

sealed class BoardIndexEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "未命名白板";
    public string? ParentBoardId { get; set; } // null 表示頂層專案白板；有值表示某任務節點的深層子白板
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

sealed class BoardNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "task"; // task | text | image | link | file
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 248;
    public double Height { get; set; } = 128;
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string? MediaPath { get; set; }        // attachments/ 內的 GUID 檔名（相對）
    public string? OriginalFileName { get; set; } // 原始顯示檔名
    public string? Url { get; set; }
    public string ColorTag { get; set; } = "";
    public string? LinkedTaskId { get; set; }     // 對應 TodoTask.Id
    public string? ChildBoardId { get; set; }     // 任務節點專屬的深層子白板 ID
    public bool Done { get; set; }                // 非連動節點的完成狀態
    public int ZIndex { get; set; }
}

sealed class BoardEdge
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FromId { get; set; } = "";
    public string ToId { get; set; } = "";
    public string FromAnchor { get; set; } = "right"; // top | bottom | left | right
    public string ToAnchor { get; set; } = "left";
    public string Label { get; set; } = "";
}

sealed class BoardData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "我的工作站白板";
    public string? ParentBoardId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public double ViewportX { get; set; }
    public double ViewportY { get; set; }
    public double Zoom { get; set; } = 1.0;
    public List<BoardNode> Nodes { get; set; } = [];
    public List<BoardEdge> Edges { get; set; } = [];

    // Cycle-safe BFS：避免手動拉線產生環狀參照導致遞迴爆堆疊
    public HashSet<string> GetSubtreeNodeIds(string rootId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        visited.Add(rootId);
        queue.Enqueue(rootId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var edge in Edges)
            {
                if (edge.FromId == current && visited.Add(edge.ToId))
                    queue.Enqueue(edge.ToId);
            }
        }
        return visited;
    }

    public bool HasEdge(string fromId, string toId) =>
        Edges.Any(e => e.FromId == fromId && e.ToId == toId);
}

// 白板檔案與附件管理：boards/{boardId}.json 與 attachments/{guid}.{ext}
static class BoardStore
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static string BoardsDir => Path.Combine(Settings.Dir, "boards");
    static string IndexPath => Path.Combine(BoardsDir, "index.json");
    static string BoardPath(string id) => Path.Combine(BoardsDir, $"{SanitizeId(id)}.json");

    static string SanitizeId(string id) =>
        string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));

    public static List<BoardIndexEntry> LoadIndex()
    {
        Directory.CreateDirectory(BoardsDir);
        if (!File.Exists(IndexPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<BoardIndexEntry>>(File.ReadAllText(IndexPath), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            BackupCorruptFile(IndexPath);
            return [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void SaveIndex(List<BoardIndexEntry> entries)
    {
        Directory.CreateDirectory(BoardsDir);
        WriteAtomic(IndexPath, JsonSerializer.Serialize(entries, JsonOptions));
    }

    public static BoardData LoadBoard(string id, string fallbackName = "我的工作站白板")
    {
        Directory.CreateDirectory(BoardsDir);
        var path = BoardPath(id);
        if (!File.Exists(path))
            return new BoardData { Id = id, Name = fallbackName };
        try
        {
            var board = JsonSerializer.Deserialize<BoardData>(File.ReadAllText(path), JsonOptions);
            if (board == null) return new BoardData { Id = id, Name = fallbackName };
            board.Id = string.IsNullOrWhiteSpace(board.Id) ? id : board.Id;
            board.Zoom = Math.Clamp(board.Zoom <= 0 || double.IsNaN(board.Zoom) ? 1.0 : board.Zoom, 0.2, 3.0);
            board.Nodes ??= [];
            board.Edges ??= [];
            return board;
        }
        catch (JsonException)
        {
            BackupCorruptFile(path);
            return new BoardData { Id = id, Name = fallbackName };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new BoardData { Id = id, Name = fallbackName };
        }
    }

    static Dictionary<string, (string BoardId, string Name)>? taskBoards;

    // 任務 → 放著它的白板（含子白板）；同一個任務放在多塊白板時取索引中的第一塊。
    public static Dictionary<string, (string BoardId, string Name)> TaskBoards()
    {
        if (taskBoards != null) return taskBoards;
        var map = new Dictionary<string, (string, string)>();
        foreach (var entry in LoadIndex())
            foreach (var node in LoadBoard(entry.Id, entry.Name).Nodes)
                if (!string.IsNullOrEmpty(node.LinkedTaskId)) map.TryAdd(node.LinkedTaskId, (entry.Id, entry.Name));
        return taskBoards = map;
    }

    // 從頂層白板一路到這塊子白板。
    public static List<(string BoardId, string Name)> PathTo(string boardId)
    {
        var index = LoadIndex();
        var path = new List<(string, string)>();
        for (var at = index.Find(x => x.Id == boardId); at != null && path.All(p => p.Item1 != at.Id); at = index.Find(x => x.Id == at.ParentBoardId))
            path.Insert(0, (at.Id, at.Name));
        return path;
    }

    public static void SaveBoard(BoardData board)
    {
        taskBoards = null;
        Directory.CreateDirectory(BoardsDir);
        board.UpdatedAt = DateTime.Now;
        WriteAtomic(BoardPath(board.Id), JsonSerializer.Serialize(board, JsonOptions));

        var index = LoadIndex();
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

    public static List<BoardIndexEntry> LoadTopLevelIndex() =>
        LoadIndex().Where(x => string.IsNullOrEmpty(x.ParentBoardId)).ToList();

    public static BoardData OpenOrCreateChildBoard(BoardData parentBoard, BoardNode node)
    {
        if (!string.IsNullOrEmpty(node.ChildBoardId))
            return LoadBoard(node.ChildBoardId, string.IsNullOrWhiteSpace(node.Title) ? "子白板" : node.Title);

        var child = new BoardData
        {
            Name = string.IsNullOrWhiteSpace(node.Title) ? "子白板" : node.Title,
            ParentBoardId = parentBoard.Id,
        };
        node.ChildBoardId = child.Id;
        SaveBoard(child);
        SaveBoard(parentBoard);
        return child;
    }

    public static int GetChildBoardNodeCount(string? childBoardId)
    {
        if (string.IsNullOrEmpty(childBoardId)) return 0;
        var path = BoardPath(childBoardId);
        if (!File.Exists(path)) return 0;
        return LoadBoard(childBoardId).Nodes.Count;
    }

    public static void DeleteBoard(string id)
    {
        taskBoards = null;
        var path = BoardPath(id);
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
        var index = LoadIndex();
        index.RemoveAll(x => x.Id == id);
        SaveIndex(index);
    }

    public static BoardData EnsureDefaultBoard()
    {
        var top = LoadTopLevelIndex();
        if (top.Count == 0)
        {
            var def = new BoardData { Name = "專案白板" };
            SaveBoard(def);
            Settings.Current.LastBoardId = def.Id;
            Settings.Current.Save();
            return def;
        }
        var target = top.FirstOrDefault(x => x.Id == Settings.Current.LastBoardId) ?? top[0];
        return LoadBoard(target.Id, target.Name);
    }

    public static HashSet<string> CollectAllReferencedAttachments()
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 掃描所有索引中的白板（包含所有深層子白板），避免誤刪子白板附件
        foreach (var entry in LoadIndex())
        {
            var board = LoadBoard(entry.Id, entry.Name);
            foreach (var node in board.Nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.MediaPath))
                    refs.Add(node.MediaPath);
            }
        }
        foreach (var task in Hub.Tasks)
        {
            foreach (var a in task.Attachments)
            {
                if (!string.IsNullOrWhiteSpace(a))
                    refs.Add(Path.GetFileName(a));
            }
        }
        return refs;
    }

    static void WriteAtomic(string path, string content)
    {
        File.WriteAllText(path + ".tmp", content);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    static void BackupCorruptFile(string path)
    {
        try
        {
            var backup = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(path, backup);
        }
        catch { }
    }
}

static class AttachmentStore
{
    public static string Dir => Path.Combine(Settings.Dir, "attachments");

    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp"
    };

    public static bool IsImageExtension(string pathOrName) =>
        ImageExts.Contains(Path.GetExtension(pathOrName));

    public static string ResolvePath(string relativeName) =>
        Path.Combine(Dir, Path.GetFileName(relativeName));

    // 使用 GUID + 副檔名命名，避免檔名碰撞；原檔名另存 OriginalFileName
    public static (string mediaName, string originalName) SaveImage(BitmapSource source, string? originalName = null)
    {
        Directory.CreateDirectory(Dir);
        var fileName = $"{Guid.NewGuid():N}.png";
        var fullPath = Path.Combine(Dir, fileName);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var fs = File.Create(fullPath);
        encoder.Save(fs);
        return (fileName, originalName ?? "剪貼簿圖片.png");
    }

    public static (string mediaName, string originalName) ImportFile(string sourcePath)
    {
        Directory.CreateDirectory(Dir);
        var ext = Path.GetExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".bin";
        var fileName = $"{Guid.NewGuid():N}{ext.ToLowerInvariant()}";
        var destPath = Path.Combine(Dir, fileName);
        File.Copy(sourcePath, destPath, overwrite: true);
        return (fileName, Path.GetFileName(sourcePath));
    }

    // 清理未被任何白板或任務引用的附件
    public static (int removedCount, long freedBytes) CleanupOrphans()
    {
        if (!Directory.Exists(Dir)) return (0, 0);
        var refs = BoardStore.CollectAllReferencedAttachments();
        var removed = 0;
        long freed = 0;
        foreach (var file in Directory.GetFiles(Dir))
        {
            var name = Path.GetFileName(file);
            if (refs.Contains(name)) continue;
            try
            {
                var info = new FileInfo(file);
                var len = info.Length;
                info.Delete();
                removed++;
                freed += len;
            }
            catch { }
        }
        return (removed, freed);
    }
}

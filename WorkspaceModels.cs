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
    public bool Shelved { get; set; } // 收起來：不佔分頁，要看時再打開
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

sealed class BoardNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "task"; // task | text | image | link | file | group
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
    public string? GroupId { get; set; }          // 所屬群組節點 Id；null 代表未分組
    public bool Collapsed { get; set; }           // 群組是否收合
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
            // 收合的群組在畫面上是一張卡片，藏在裡面的節點跟著它走
            if (Nodes.Any(n => n.Id == current && n.Kind == "group" && n.Collapsed))
                foreach (var member in Nodes.Where(n => n.GroupId == current && visited.Add(n.Id)))
                    queue.Enqueue(member.Id);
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

    public static void ForgetTaskBoards() => taskBoards = null;

    // 子白板沒有自己的名字，一律跟著它的節點（或連動的任務）。
    static string TitleOf(BoardNode node)
    {
        var title = Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId)?.Title ?? node.Title;
        return string.IsNullOrWhiteSpace(title) ? "子白板" : title;
    }

    // 從頂層白板沿著節點往下走得到的白板。節點移除或復原後沒有入口的子白板不算在內；檔案留著，復原時才接得回來。
    static List<(BoardData Board, string Name, string? ParentId)> Reachable()
    {
        var found = LoadTopLevelIndex().Select(x => (Board: LoadBoard(x.Id, x.Name), x.Name, ParentId: (string?)null)).ToList();
        var seen = found.Select(x => x.Board.Id).ToHashSet();
        for (var i = 0; i < found.Count; i++)
            foreach (var node in found[i].Board.Nodes)
                if (!string.IsNullOrEmpty(node.ChildBoardId) && seen.Add(node.ChildBoardId))
                    found.Add((LoadBoard(node.ChildBoardId), TitleOf(node), found[i].Board.Id));
        return found;
    }

    // 任務 → 放著它的白板（含子白板）；同一個任務放在多塊白板時取最上層的那塊。
    public static Dictionary<string, (string BoardId, string Name)> TaskBoards()
    {
        if (taskBoards != null) return taskBoards;
        var map = new Dictionary<string, (string, string)>();
        foreach (var (board, name, _) in Reachable())
            foreach (var node in board.Nodes)
                if (!string.IsNullOrEmpty(node.LinkedTaskId)) map.TryAdd(node.LinkedTaskId, (board.Id, name));
        return taskBoards = map;
    }

    // 從頂層白板一路到這塊子白板。
    public static List<(string BoardId, string Name)> PathTo(string boardId)
    {
        var boards = Reachable().ToDictionary(x => x.Board.Id);
        var path = new List<(string, string)>();
        for (string? at = boardId; at != null && boards.TryGetValue(at, out var board); at = board.ParentId)
            path.Insert(0, (at, board.Name));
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
        var title = TitleOf(node);
        if (!string.IsNullOrEmpty(node.ChildBoardId))
        {
            var existing = LoadBoard(node.ChildBoardId, title);
            existing.Name = title;
            existing.ParentBoardId = parentBoard.Id;
            return existing;
        }

        var child = new BoardData
        {
            Name = title,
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
        return LoadBoard(childBoardId).Nodes.Count(n => n.Kind != "group");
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

    public static void EditIndex(Action<List<BoardIndexEntry>> edit)
    {
        var index = LoadIndex();
        edit(index);
        SaveIndex(index);
    }

    // 連子白板一起複製。節點換新 Id 並脫離任務，和複製節點的規則一致。
    public static BoardData Duplicate(string id, string name, string? parentId = null)
    {
        var copy = LoadBoard(id, name);
        copy.Id = Guid.NewGuid().ToString("N");
        (copy.Name, copy.ParentBoardId, copy.CreatedAt) = (name, parentId, DateTime.Now);
        var ids = copy.Nodes.ToDictionary(n => n.Id, _ => Guid.NewGuid().ToString("N"));
        foreach (var node in copy.Nodes)
        {
            if (Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId) is { } task) (node.Title, node.Done) = (task.Title, task.IsDone);
            node.LinkedTaskId = null;
            node.Id = ids[node.Id];
            node.GroupId = node.GroupId != null ? ids.GetValueOrDefault(node.GroupId) : null;
            if (!string.IsNullOrEmpty(node.ChildBoardId)) node.ChildBoardId = Duplicate(node.ChildBoardId, TitleOf(node), copy.Id).Id;
        }
        foreach (var edge in copy.Edges)
            (edge.Id, edge.FromId, edge.ToId) = (Guid.NewGuid().ToString("N"), ids.GetValueOrDefault(edge.FromId, ""), ids.GetValueOrDefault(edge.ToId, ""));
        SaveBoard(copy);
        return copy;
    }

    public static void DeleteWithChildren(string id)
    {
        var ids = new List<string> { id };
        for (var i = 0; i < ids.Count; i++)
            foreach (var child in LoadBoard(ids[i]).Nodes.Select(n => n.ChildBoardId))
                if (!string.IsNullOrEmpty(child) && !ids.Contains(child)) ids.Add(child);
        foreach (var each in ids) DeleteBoard(each);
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
        var target = top.FirstOrDefault(x => x.Id == Settings.Current.LastBoardId) ?? top.Find(x => !x.Shelved) ?? top[0];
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

using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace DeskHub;

// 白板檔案與附件管理：boards/{boardId}.json 與 attachments/{guid}.{ext}
static class BoardStore
{
    public static List<BoardIndexEntry> LoadIndex()
    {
        try { return BoardFiles.ReadIndex(); }
        catch (JsonException)
        {
            BackupCorruptFile(BoardFiles.IndexPath);
            return [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static BoardData LoadBoard(string id, string fallbackName = "我的工作站白板")
    {
        try { return BoardFiles.ReadBoard(id) ?? new BoardData { Id = id, Name = fallbackName }; }
        catch (JsonException)
        {
            BackupCorruptFile(BoardFiles.BoardPath(id));
            return new BoardData { Id = id, Name = fallbackName };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new BoardData { Id = id, Name = fallbackName };
        }
    }

    static Dictionary<string, (string BoardId, string Name)>? taskBoards;

    public static void ForgetTaskBoards() => taskBoards = null;

    static string TitleOf(BoardNode node) => BoardFiles.TitleOf(node, Hub.Tasks);

    static List<(BoardData Board, string Name, string? ParentId)> Reachable() =>
        BoardFiles.Reachable(LoadTopLevelIndex(), Hub.Tasks, LoadBoard);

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
        BoardFiles.SaveBoard(board, LoadIndex());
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
        var path = BoardFiles.BoardPath(childBoardId);
        if (!File.Exists(path)) return 0;
        return LoadBoard(childBoardId).Nodes.Count(n => n.Kind != "group");
    }

    public static void DeleteBoard(string id)
    {
        taskBoards = null;
        var path = BoardFiles.BoardPath(id);
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
        var index = LoadIndex();
        index.RemoveAll(x => x.Id == id);
        BoardFiles.SaveIndex(index);
    }

    public static void EditIndex(Action<List<BoardIndexEntry>> edit)
    {
        var index = LoadIndex();
        edit(index);
        BoardFiles.SaveIndex(index);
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

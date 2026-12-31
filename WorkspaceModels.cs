using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.VisualBasic.FileIO;

namespace DeskHub;

// 白板檔案與附件管理：boards/{boardId}.json 與 attachments/{guid}.{ext}
static class BoardStore
{
    // 只供顯示；要改索引的地方用 TryLoadIndex，讀不到時不能拿空清單存回去。
    public static List<BoardIndexEntry> LoadIndex() => TryLoadIndex() ?? [];

    public static List<BoardIndexEntry>? TryLoadIndex()
    {
        try
        {
            try { return BoardFiles.ReadIndex(); }
            catch (JsonException)
            {
                var rebuilt = RebuildIndex();
                BackupCorruptFile(BoardFiles.IndexPath);
                BoardFiles.SaveIndex(rebuilt);
                return rebuilt;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // 索引壞掉時從白板檔重建，白板才不會全部從畫面上消失；分頁順序和「已收起」救不回來。
    static List<BoardIndexEntry> RebuildIndex()
    {
        var index = new List<BoardIndexEntry>();
        foreach (var file in Directory.GetFiles(BoardFiles.BoardsDir, "*.json").Where(f => f != BoardFiles.IndexPath))
        {
            try
            {
                if (BoardFiles.ReadBoard(Path.GetFileNameWithoutExtension(file)) is { } b)
                    index.Add(new BoardIndexEntry { Id = b.Id, Name = b.Name, ParentBoardId = b.ParentBoardId, UpdatedAt = b.UpdatedAt });
            }
            catch (JsonException) { } // 這塊也壞了，檔案留在原地
        }
        return index;
    }

    public static BoardData LoadBoard(string id, string fallbackName = "我的工作站白板")
    {
        try
        {
            try { return BoardFiles.ReadBoard(id) ?? new BoardData { Id = id, Name = fallbackName }; }
            catch (JsonException)
            {
                BackupCorruptFile(BoardFiles.BoardPath(id));
                return new BoardData { Id = id, Name = fallbackName };
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new BoardData { Id = id, Name = fallbackName, Unread = true };
        }
    }

    static Dictionary<string, (string BoardId, string Name)>? taskBoards;

    public static void ForgetTaskBoards() => taskBoards = null;

    static string TitleOf(BoardNode node) => BoardFiles.TitleOf(node, Hub.Tasks);

    public static List<(BoardData Board, string Name, string? ParentId)> Reachable() =>
        BoardFiles.Reachable(LoadTopLevelIndex(), Hub.Tasks, LoadBoard);

    // 任務 → 放著它的白板（含子白板）；同一個任務放在多塊白板時取最上層的那塊。
    public static Dictionary<string, (string BoardId, string Name)> TaskBoards()
    {
        if (taskBoards != null) return taskBoards;
        var map = new Dictionary<string, (string, string)>();
        var boards = Reachable();
        foreach (var (board, name, _) in boards)
            foreach (var node in board.Nodes)
                if (!string.IsNullOrEmpty(node.LinkedTaskId)) map.TryAdd(node.LinkedTaskId, (board.Id, name));
        if (!boards.Any(x => x.Board.Unread)) taskBoards = map; // 有白板讀不到時不快取，下次再試
        return map;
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
        if (board.Unread) return;
        taskBoards = null;
        if (TryLoadIndex() is { } index) BoardFiles.SaveBoard(board, index);
        else BoardFiles.WriteBoard(board); // 索引暫時讀不到：先保住內容，下次存檔再補進索引
        BoardText.BoardSaved(board.Id);
        SyncService.Soon();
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
        EditIndex(index => index.RemoveAll(x => x.Id == id));
    }

    // 索引讀不到時不動它，回傳 false。
    public static bool EditIndex(Action<List<BoardIndexEntry>> edit)
    {
        if (TryLoadIndex() is not { } index) return false;
        edit(index);
        BoardFiles.SaveIndex(index);
        return true;
    }

    // 連子白板一起複製。節點換新 Id 並脫離任務，和複製節點的規則一致。
    public static BoardData Duplicate(string id, string name, string? parentId = null)
    {
        var copy = LoadBoard(id, name);
        if (copy.Unread) throw new IOException($"讀不到「{name}」。");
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

    // 連子白板一起移到回收桶。有任何一塊讀不到就不刪，回傳 false。
    public static bool TrashWithChildren(BoardIndexEntry entry)
    {
        var boards = new List<BoardData> { LoadBoard(entry.Id, entry.Name) };
        for (var i = 0; i < boards.Count; i++)
            foreach (var child in boards[i].Nodes.Select(n => n.ChildBoardId))
                if (!string.IsNullOrEmpty(child) && boards.All(b => b.Id != child)) boards.Add(LoadBoard(child));
        if (boards.Any(b => b.Unread) || !Trash.Put(new TrashItem { Boards = boards, Shelved = entry.Shelved })) return false;
        foreach (var each in boards) DeleteBoard(each.Id);
        return true;
    }

    public static bool Restore(List<BoardData> boards, bool shelved)
    {
        if (TryLoadIndex() is not { } index) return false;
        try
        {
            foreach (var board in boards)
            {
                if (!File.Exists(BoardFiles.BoardPath(board.Id))) BoardFiles.WriteBoard(board);
                if (index.All(x => x.Id != board.Id))
                    index.Add(new BoardIndexEntry { Id = board.Id, Name = board.Name, ParentBoardId = board.ParentBoardId, Shelved = shelved && board == boards[0], UpdatedAt = board.UpdatedAt });
            }
            BoardFiles.SaveIndex(index);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        WorkspaceWindow.BoardListChanged();
        return true;
    }

    public static BoardData EnsureDefaultBoard()
    {
        // 讀不到不等於沒有白板，這時不能新建一塊
        if (TryLoadIndex() is not { } index) return new BoardData { Id = Settings.Current.LastBoardId, Name = "專案白板", Unread = true };
        var top = index.Where(x => string.IsNullOrEmpty(x.ParentBoardId)).ToList();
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

    // 搬不走就拋例外：原檔還在原地，不能當成空白板繼續用。
    static void BackupCorruptFile(string path) => File.Move(path, $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}");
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

    // 沒有任何白板、任務或回收桶提到的附件。附件用 GUID 命名，直接在原始文字裡找，損壞後改名保留的檔案也算數。
    // 任何一個檔案讀不到就拋例外，不能當成沒有引用。
    public static List<FileInfo> FindOrphans()
    {
        if (!Directory.Exists(Dir)) return [];
        var sources = Directory.GetFiles(Settings.Dir, "todo.json*").Concat(Directory.GetFiles(Settings.Dir, "trash.json*")).ToList(); // 回收桶裡的白板還可能還原
        if (Directory.Exists(BoardFiles.BoardsDir)) sources.AddRange(Directory.GetFiles(BoardFiles.BoardsDir));
        var texts = sources.Select(AtomicFile.Read).Concat(Hub.Tasks.SelectMany(t => t.Attachments)).ToList();
        return new DirectoryInfo(Dir).GetFiles()
            .Where(f => !texts.Any(t => t.Contains(Path.GetFileNameWithoutExtension(f.Name), StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    // 移到資源回收筒，回傳成功的數量。
    public static int Recycle(List<FileInfo> files)
    {
        var moved = 0;
        foreach (var file in files)
        {
            try
            {
                FileSystem.DeleteFile(file.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                moved++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        }
        return moved;
    }
}

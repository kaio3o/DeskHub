using System.Text.Json;

namespace DeskHub;

// 單一實體（任務或隨手記）的復原快照。BeforeJson 為 null 代表該筆操作是新增，復原時應移除。
sealed class EntityUndoSnapshot
{
    public string Id { get; set; } = "";
    public string? BeforeJson { get; set; }
    public string? After { get; set; } // 改完當下的指紋；null 代表改完後已不存在
}

// 一筆 AI／跨模組操作的復原紀錄，保存變更前的最小必要快照。
sealed class ActionUndoEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Tool { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? BoardId { get; set; }
    public string? BoardBeforeJson { get; set; }
    public string? BoardAfter { get; set; }
    public List<EntityUndoSnapshot> Tasks { get; set; } = [];
    public List<EntityUndoSnapshot> Notes { get; set; } = [];
}

// AI 操作復原歷史管理：最多保留 50 步，存放在本機 action_undo.json。
sealed class ActionUndoStore
{
    public const int MaxSteps = 50;

    readonly string? path;
    readonly List<ActionUndoEntry> entries;

    public ActionUndoStore(string? filePath)
    {
        path = filePath;
        entries = LoadEntries(filePath);
    }

    public static ActionUndoStore Default() => new(Path.Combine(DataDir.Dir, "action_undo.json"));
    public static ActionUndoStore InMemory() => new(null);

    public int Count => entries.Count;
    public bool CanUndo => entries.Count > 0;
    public ActionUndoEntry? Peek() => entries.Count > 0 ? entries[^1] : null;
    public List<ActionUndoEntry> Recent(int limit = 20) =>
        entries.AsEnumerable().Reverse().Take(Math.Clamp(limit, 1, MaxSteps)).ToList();

    // 要在 Commit 之後呼叫：記下改完的樣子，復原時才分得出使用者後來又改過。
    public void Push(IHubData data, ActionUndoEntry entry)
    {
        if (entry.BoardBeforeJson == null && entry.Tasks.Count == 0 && entry.Notes.Count == 0)
            return;
        foreach (var t in entry.Tasks) t.After = TaskMark(data, t.Id);
        foreach (var n in entry.Notes) n.After = NoteMark(data, n.Id);
        if (entry.BoardId != null) entry.BoardAfter = BoardMark(data, entry.BoardId);

        entries.Add(entry);
        if (entries.Count > MaxSteps)
            entries.RemoveRange(0, entries.Count - MaxSteps);

        Save();
    }

    public void Clear()
    {
        if (entries.Count == 0) return;
        entries.Clear();
        Save();
    }

    static string? TaskMark(IHubData data, string id) => data.Tasks.FirstOrDefault(t => t.Id == id) is { } t ? HubTools.Revision(t) : null;
    static string? NoteMark(IHubData data, string id) => data.Notes.FirstOrDefault(n => n.Id == id) is { } n ? HubTools.Revision(n) : null;
    static string? BoardMark(IHubData data, string id) => data.ReadBoard(id) is { } b
        ? DataDir.Sha256Hex(JsonSerializer.Serialize(new { b.Nodes, b.Edges }, DataJson.Options), 12) : null;

    // 新增的東西已經不在了就沒有可蓋掉的
    static bool Changed(IHubData data, ActionUndoEntry entry) =>
        entry.Tasks.Any(t => TaskMark(data, t.Id) is var now && now != t.After && (now ?? t.BeforeJson) != null)
        || entry.Notes.Any(n => NoteMark(data, n.Id) is var now && now != n.After && (now ?? n.BeforeJson) != null)
        || (entry.BoardId != null && BoardMark(data, entry.BoardId) != entry.BoardAfter);

    // Changed 為 true 時什麼都沒動；確定要蓋掉後來的修改才傳 force。沒有紀錄時 Entry 是 null。
    public (ActionUndoEntry? Entry, bool Changed) Undo(IHubData data, string? id = null, bool force = false)
    {
        var entry = id == null ? Peek() : entries.FindLast(e => e.Id == id);
        if (entry == null) return default;
        if (!force && Changed(data, entry)) return (entry, true);
        Restore(data, entry);
        entries.Remove(entry);
        Save();
        return (entry, false);
    }

    // 協助擷取單筆任務變更前快照
    public static EntityUndoSnapshot SnapshotTask(TodoTask? before, string id) =>
        new() { Id = id, BeforeJson = before == null ? null : JsonSerializer.Serialize(before, DataJson.Options) };

    // 協助擷取單筆隨手記變更前快照
    public static EntityUndoSnapshot SnapshotNote(NoteItem? before, string id) =>
        new() { Id = id, BeforeJson = before == null ? null : JsonSerializer.Serialize(before, DataJson.Options) };

    // 協助擷取整塊白板變更前快照
    public static string SnapshotBoard(BoardData board) =>
        JsonSerializer.Serialize(board, DataJson.Options);

    static void Restore(IHubData data, ActionUndoEntry entry)
    {
        // 白板只換節點與連線，名稱和子白板維持現況；白板已經刪除就跳過，不能憑空寫回一塊
        if (entry is { BoardId: { } boardId, BoardBeforeJson: { } json }
            && data.ReadBoard(boardId) is { } board && JsonSerializer.Deserialize<BoardData>(json, DataJson.Options) is { } oldBoard)
        {
            foreach (var node in oldBoard.Nodes) node.ChildBoardId = board.Nodes.Find(n => n.Id == node.Id)?.ChildBoardId ?? node.ChildBoardId;
            (board.Nodes, board.Edges) = (oldBoard.Nodes, oldBoard.Edges);
            data.SaveBoard(board);
        }

        foreach (var snap in entry.Tasks)
        {
            var now = data.Tasks.Find(t => t.Id == snap.Id);
            if (snap.BeforeJson == null)
            {
                if (now == null) continue;
                data.PutInTrash(new TrashItem { Task = now }); // 使用者可能已經加了東西；同時會移除 Google 行程
                data.Tasks.Remove(now);
            }
            else if (JsonSerializer.Deserialize<TodoTask>(snap.BeforeJson, DataJson.Options) is { } old)
            {
                if (now != null) { now.RestoreFrom(old); continue; }
                (old.GoogleEventId, old.GoogleCalendarId, old.GoogleSyncedAt, old.GoogleSyncedDue) = (null, null, null, null); // 刪除時已排定移除舊行程
                data.Tasks.Add(old);
            }
        }
        foreach (var snap in entry.Notes)
        {
            var now = data.Notes.Find(n => n.Id == snap.Id);
            if (snap.BeforeJson == null)
            {
                if (now == null) continue;
                data.PutInTrash(new TrashItem { Note = now });
                data.Notes.Remove(now);
            }
            else if (JsonSerializer.Deserialize<NoteItem>(snap.BeforeJson, DataJson.Options) is { } old)
            {
                if (now == null) data.Notes.Add(old);
                else (now.Title, now.Content, now.ColorTag, now.Pinned) = (old.Title, old.Content, old.ColorTag, old.Pinned);
            }
        }

        data.Commit(entry.Tasks.Count > 0, entry.Notes.Count > 0);
        // 放回原處之後，回收桶裡同一筆就不用留
        var back = entry.Tasks.Concat(entry.Notes).Where(s => s.BeforeJson != null).Select(s => s.Id).ToHashSet();
        if (back.Count > 0) data.TakeFromTrash(back);
    }

    static List<ActionUndoEntry> LoadEntries(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<ActionUndoEntry>>(AtomicFile.Read(filePath), DataJson.Options) ?? [];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    void Save()
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            AtomicFile.Write(path, JsonSerializer.Serialize(entries, DataJson.Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 復原紀錄寫入失敗不應阻斷主要資料操作
        }
    }
}

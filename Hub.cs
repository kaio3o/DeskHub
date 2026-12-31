using System.IO;
using System.Windows;

namespace DeskHub;

// 變更來源標記：防止雙視窗/雙向連動時觸發重入迴圈或重灌選取狀態
enum ChangeSource
{
    Unknown,
    Tasks,
    GoogleEvents,
    Notes,
    Boards,
    Settings,
    Sync,
}

// The data every part of the window shares.
static class Hub
{
    static readonly JsonStore<List<TodoTask>> todos = new(Path.Combine(Settings.Dir, "todo.json"));
    static readonly JsonStore<List<GoogleEvent>> gcalEvents = new(Path.Combine(Settings.Dir, "gcal_cache.json"));
    static readonly JsonStore<List<PendingGoogleDelete>> pendingDeletes = new(Path.Combine(Settings.Dir, "gcal_deletes.json"));
    static readonly JsonStore<List<NoteItem>> notes = new(Path.Combine(Settings.Dir, "notes.json"));

    static readonly JsonStore<List<TrashItem>> trash = new(Path.Combine(Settings.Dir, "trash.json"));

    public static List<TodoTask> Tasks => todos.Value;
    public static IEnumerable<TodoTask> LiveTasks => Tasks.Where(t => !t.InInbox); // 收件匣的還沒確認，不進看板、時間線和提醒
    public static List<GoogleEvent> GoogleEvents => gcalEvents.Value;
    public static List<PendingGoogleDelete> PendingGoogleDeletes => pendingDeletes.Value;
    public static List<NoteItem> Notes => notes.Value;
    public static IEnumerable<NoteItem> LiveNotes => Notes.Where(n => !n.Archived);
    public static List<TrashItem> Trash => trash.Value;
    public static ActionUndoStore AiUndo { get; } = ActionUndoStore.Default();
    public static TodoTask? Dragged { get; set; }
    public static string Status { get; private set; } = todos.Warning ?? notes.Warning ?? trash.Warning ?? Settings.Warning ?? "";
    public static event Action? Changed;
    public static event Action<ChangeSource>? ChangedWithSource;

    // 確保跨執行緒（如背景同步或計時器）也能安全派發到 UI 執行緒
    static void DispatchChanged(ChangeSource source)
    {
        void Raise()
        {
            Changed?.Invoke();
            ChangedWithSource?.Invoke(source);
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            Raise();
        else
            dispatcher.BeginInvoke(Raise);
    }

    // 某一天要顯示的 Google 行程（任務同步過去的那份不算），全天在前。
    public static IEnumerable<GoogleEvent> EventsOn(DateTime day)
    {
        var s = Settings.Current;
        if (!s.GoogleShowEvents) return [];
        return GoogleEvents
            .Where(e => e.OccursOn(day) && e.ShownIn(s.GoogleVisibleCalendarIds))
            .OrderBy(e => !e.IsAllDay).ThenBy(e => e.Start.TimeOfDay);
    }

    // 從外面拖進來或貼上的內容變成隨手記；呼叫端接著 Commit。網址之後會補上網頁標題。
    public static void AddNotes(List<NoteItem> items)
    {
        foreach (var note in items)
        {
            Notes.Add(note);
            var host = note.Title;
            Intake.NameLink(note.Content, title =>
            {
                if (note.Title != host || !Notes.Contains(note)) return;
                note.Title = title;
                Commit(ChangeSource.Notes, triggerSync: false);
            });
        }
    }

    // Redraw after a preference change; nothing to write.
    public static void Refresh(ChangeSource source = ChangeSource.Settings) => DispatchChanged(source);

    public static void Commit(bool triggerSync = true) => Commit(ChangeSource.Unknown, triggerSync);

    public static void Commit(ChangeSource source, bool triggerSync = true)
    {
        Save();
        BoardStore.ForgetTaskBoards(); // 子白板以任務名稱顯示，任務改名後要重讀
        DispatchChanged(source);
        if (source != ChangeSource.Sync) SyncService.Soon();
        if (triggerSync && Settings.Current.GoogleSyncTodo && GoogleCalendarService.IsConnected)
            GoogleCalendarService.ScheduleTaskSync();
    }

    public static void QueueGoogleDelete(TodoTask task)
    {
        if (string.IsNullOrEmpty(task.GoogleEventId)) return;
        var calId = string.IsNullOrEmpty(task.GoogleCalendarId) ? Settings.Current.GoogleCalendarId : task.GoogleCalendarId;
        pendingDeletes.Value.Add(new PendingGoogleDelete(calId, task.GoogleEventId));
        Save();
    }

    // 和其他檔案分開存：刪除前要先確定這裡寫進去了。
    public static void SaveTrash() => trash.Save();

    public static void Save()
    {
        try { todos.Save(); gcalEvents.Save(); pendingDeletes.Save(); notes.Save(); Status = ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = "存檔失敗，下次修改時會再試：" + e.Message;
        }
    }

    // 復原最近一筆 AI（MCP）操作。之後又改過就先問，免得蓋掉使用者自己的修改。
    public static ActionUndoEntry? UndoLastAiAction(Window? owner)
    {
        var data = new LocalIpcServer.LiveData();
        var (entry, changed) = AiUndo.Undo(data);
        if (!changed) return entry;
        return Dialogs.Confirm(owner, "之後又改過", $"「{entry!.Summary}」的內容在那之後又改過，或已經刪除。仍要復原的話，後來的修改會一起被蓋掉。", "仍要復原")
            ? AiUndo.Undo(data, entry.Id, force: true).Entry : null;
    }
}

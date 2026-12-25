using System.IO;
using System.Windows;

namespace DeskHub;

record PendingGoogleDelete(string CalendarId, string EventId);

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
    public static List<GoogleEvent> GoogleEvents => gcalEvents.Value;
    public static List<PendingGoogleDelete> PendingGoogleDeletes => pendingDeletes.Value;
    public static List<NoteItem> Notes => notes.Value;
    public static IEnumerable<NoteItem> LiveNotes => Notes.Where(n => !n.Archived);
    public static List<TrashItem> Trash => trash.Value;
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
            .Where(e => string.IsNullOrEmpty(e.DeskHubTaskId) && e.OccursOn(day)
                && (s.GoogleVisibleCalendarIds.Count == 0 || s.GoogleVisibleCalendarIds.Contains(e.CalendarId)
                    || e.CalendarId == "primary")) // 剛新增的行程可能還記成 primary，下次同步才會換成真正的日曆 ID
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
}

using System.IO;

namespace DeskHub;

record PendingGoogleDelete(string CalendarId, string EventId);

// The data every part of the window shares.
static class Hub
{
    static readonly JsonStore<List<TodoTask>> todos = new(Path.Combine(Settings.Dir, "todo.json"));
    static readonly JsonStore<List<GoogleEvent>> gcalEvents = new(Path.Combine(Settings.Dir, "gcal_cache.json"));
    static readonly JsonStore<List<PendingGoogleDelete>> pendingDeletes = new(Path.Combine(Settings.Dir, "gcal_deletes.json"));
    static readonly JsonStore<List<NoteItem>> notes = new(Path.Combine(Settings.Dir, "notes.json"));

    public static List<TodoTask> Tasks => todos.Value;
    public static List<GoogleEvent> GoogleEvents => gcalEvents.Value;
    public static List<PendingGoogleDelete> PendingGoogleDeletes => pendingDeletes.Value;
    public static List<NoteItem> Notes => notes.Value;
    public static TodoTask? Dragged { get; set; }
    public static string Status { get; private set; } = todos.Warning ?? notes.Warning ?? "";
    public static event Action? Changed;

    // Redraw after a preference change; nothing to write.
    public static void Refresh() => Changed?.Invoke();

    public static void Commit(bool triggerSync = true)
    {
        Save();
        Changed?.Invoke();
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

    public static void Save()
    {
        try { todos.Save(); gcalEvents.Save(); pendingDeletes.Save(); notes.Save(); Status = ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = "存檔失敗，下次修改時會再試：" + e.Message;
        }
    }
}

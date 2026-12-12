using System.IO;

namespace DeskHub;

record PendingGoogleDelete(string CalendarId, string EventId);

// The data and selection every widget shares.
static class Hub
{
    static readonly JsonStore<List<TodoTask>> todos = new(Path.Combine(Settings.Dir, "todo.json"));
    static readonly JsonStore<Dictionary<string, DayLog>> days = new(Path.Combine(Settings.Dir, "daily.json"));
    static readonly JsonStore<List<GoogleEvent>> gcalEvents = new(Path.Combine(Settings.Dir, "gcal_cache.json"));
    static readonly JsonStore<List<PendingGoogleDelete>> pendingDeletes = new(Path.Combine(Settings.Dir, "gcal_deletes.json"));

    public static List<TodoTask> Tasks => todos.Value;
    public static List<GoogleEvent> GoogleEvents => gcalEvents.Value;
    public static List<PendingGoogleDelete> PendingGoogleDeletes => pendingDeletes.Value;
    public static TodoTask? Selected { get; private set; }
    public static TodoTask? Dragged { get; set; }
    public static string Status { get; private set; } = todos.Warning ?? days.Warning ?? "";
    public static event Action? Changed;

    public static DayLog Today
    {
        get
        {
            var key = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (!days.Value.TryGetValue(key, out var log)) days.Value[key] = log = new DayLog();
            return log;
        }
    }

    public static void Select(TodoTask? task)
    {
        Selected = task;
        Changed?.Invoke();
    }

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
        try { todos.Save(); days.Save(); gcalEvents.Save(); pendingDeletes.Save(); Status = ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = "存檔失敗，下次修改時會再試：" + e.Message;
        }
    }
}

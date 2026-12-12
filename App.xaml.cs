using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace DeskHub;

public partial class App : Application
{
    static Mutex? single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--selftest")) { Shutdown(SelfTest() ? 0 : 1); return; }
        single = new Mutex(true, "DeskHub.single", out var first);
        if (!first) { Shutdown(); return; }
        ShowWidgets();
    }

    Widget[] widgets = [];
    Widget detail = null!;
    TrayIcon? tray;

    void ShowWidgets()
    {
        Theme.Apply();
        tray = new TrayIcon(this);
        var calendar = new CalendarView();
        detail = new Widget("detail", "細項", new DetailView(), new Placement(670, 20, 320, 520),
            Icons.Detail, "關閉細項", () => Hub.Select(null));
        widgets =
        [
            new Widget("todo", "待辦", new TodoView(), new Placement(40, 225, 620, 370), Icons.Todo, "結束 DeskHub", Quit),
            new Widget("daily", "每日", new DailyView(), new Placement(40, 20, 320, 195), Icons.Daily),
            detail,
            new Widget("calendar", "月曆 / 週", calendar, new Placement(40, 605, 620, 260), Icons.Calendar),
        ];

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        SessionEnding += (_, _) => Hub.Save();
        foreach (var w in widgets)
            // Alt+F4 closes only the detail panel; on any other widget it quits the whole set.
            w.Closing += (_, args) =>
            {
                if (quitting) return;
                args.Cancel = true;
                Dispatcher.BeginInvoke(w == detail ? () => Hub.Select(null) : Quit);
            };
        ApplySettings();
        Hub.Changed += () =>
        {
            if (Hub.Selected == null) detail.Hide();
            else if (!detail.IsVisible) detail.Show();
        };

        // Past midnight the daily counters and "today" move on; also check periodic hydration/break reminder & Google sync.
        var day = DateTime.Today;
        var lastReminder = DateTime.Now;
        var lastGoogleSync = DateTime.Now;
        if (GoogleCalendarService.IsConnected)
            _ = GoogleCalendarService.SyncAllAsync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        timer.Tick += (_, _) =>
        {
            if (day != DateTime.Today)
            {
                day = DateTime.Today;
                calendar.GoToday();
                Hub.Commit();
            }
            if (GoogleCalendarService.IsConnected && (DateTime.Now - lastGoogleSync).TotalMinutes >= 10)
            {
                lastGoogleSync = DateTime.Now;
                _ = GoogleCalendarService.SyncAllAsync();
            }
            var mins = Settings.Current.ReminderMinutes;
            if (mins > 0 && (DateTime.Now - lastReminder).TotalMinutes >= mins)
            {
                lastReminder = DateTime.Now;
                var goal = Settings.Current.WaterGoalMl;
                var cur = Hub.Today.WaterMl;
                tray?.Notify("DeskHub 休息提醒", $"該喝水並活動一下囉！今日喝水：{cur} / {goal} ml");
            }
        };
        timer.Start();
    }

    public void TestReminder()
    {
        var goal = Settings.Current.WaterGoalMl;
        var cur = Hub.Today.WaterMl;
        tray?.Notify("DeskHub 提醒測試", $"定時提醒運作正常！目前喝水：{cur} / {goal} ml");
    }

    public void ApplySettings()
    {
        Theme.Apply();
        foreach (var w in widgets)
        {
            w.ApplyBackdrop(true);
            w.ApplyLock();
            if (w == detail) continue;
            if (Settings.Current.Hidden.Contains(w.Key)) w.Hide();
            else w.Show();
        }
        Hub.Refresh();
    }

    public void RememberPlacements()
    {
        foreach (var w in widgets) w.Remember();
    }

    public void ResetPlacements()
    {
        Settings.Current.Widgets.Clear();
        foreach (var w in widgets) w.ResetPlacement();
        Settings.Current.Save();
    }

    bool quitting;

    public void Quit()
    {
        quitting = true;
        Hub.Save();
        RememberPlacements();
        tray?.Dispose();
        Shutdown();
    }

    static bool SelfTest()
    {
        var dir = Directory.CreateTempSubdirectory("deskhub");
        try
        {
            var path = Path.Combine(dir.FullName, "todo.json");
            var store = new JsonStore<List<TodoTask>>(path);
            var task = new TodoTask { Title = "中文", Steps = [new Step { Name = "子", Done = true }] };
            task.SetColumn(2);
            store.Value.Add(task);
            store.Save();
            store.Save(); // overwrite path

            var loaded = new JsonStore<List<TodoTask>>(path).Value is
                [{ Title: "中文", Column: 2, CompletedAt: not null, Summary: "子任務 1/1" }];
            task.SetColumn(1);
            var reopened = task is { Column: 1, CompletedAt: null };

            // A file written by the previous version has no DueDate / Note.
            File.WriteAllText(path, """[{"Title":"舊","Column":1,"Steps":[]}]""");
            var old = new JsonStore<List<TodoTask>>(path).Value is [{ Title: "舊", Column: 1, DueDate: null, Note: "" }];

            File.WriteAllText(path, "{ broken");
            var broken = new JsonStore<List<TodoTask>>(path);
            var kept = broken.Warning != null && broken.Value.Count == 0 && dir.GetFiles("todo.json.bad-*").Length == 1;

            // 2026-12-07 is a Monday; December 2026 starts on a Tuesday.
            var monday = new DateTime(2026, 12, 7);
            var calendar = CalendarView.Range(monday, false, DayOfWeek.Sunday) == (new DateTime(2026, 12, 6), 7)
                && CalendarView.Range(monday, false, DayOfWeek.Monday) == (monday, 7)
                && CalendarView.Range(monday, true, DayOfWeek.Sunday) == (new DateTime(2026, 11, 29), 42);

            var settings = new Settings();
            var hiding = settings.SetVisible("todo", false) && settings.SetVisible("daily", false)
                && !settings.SetVisible("calendar", false) && settings.SetVisible("todo", true)
                && settings.SetVisible("calendar", false) && settings.Locked;

            var allDayEv = new GoogleEvent { IsAllDay = true, Start = new DateTime(2026, 12, 8), End = new DateTime(2026, 12, 10) };
            var timedEv = new GoogleEvent { IsAllDay = false, Start = new DateTime(2026, 12, 8, 14, 0, 0), End = new DateTime(2026, 12, 8, 15, 0, 0) };
            var gcal = allDayEv.OccursOn(new DateTime(2026, 12, 8)) && allDayEv.OccursOn(new DateTime(2026, 12, 9))
                && !allDayEv.OccursOn(new DateTime(2026, 12, 10))
                && timedEv.OccursOn(new DateTime(2026, 12, 8)) && !timedEv.OccursOn(new DateTime(2026, 12, 9));

            return loaded && reopened && old && kept && calendar && hiding && gcal;
        }
        finally { dir.Delete(true); }
    }
}

using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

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
        ThemeManager.ApplyCurrent();
        ShowMain();
    }

    MainWindow main = null!;
    TrayIcon? tray;
    bool quitting;

    void ShowMain()
    {
        tray = new TrayIcon(this);
        main = new MainWindow();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        SessionEnding += (_, _) => Hub.Save();
        // Alt+F4 quits DeskHub rather than leaving it running with nothing on screen.
        main.Closing += (_, args) =>
        {
            if (quitting) return;
            args.Cancel = true;
            Dispatcher.BeginInvoke(Quit);
        };
        main.Show();
        Reminders.ShowDay = main.ShowDay;

        // Past midnight "today" moves on; Google is re-read every 10 minutes.
        var day = DateTime.Today;
        var lastGoogleSync = DateTime.Now;
        var lastInput = DateTime.UtcNow;
        var lastTrim = DateTime.MinValue;
        InputManager.Current.PreProcessInput += (_, _) => lastInput = DateTime.UtcNow;

        var displayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        displayTimer.Tick += (_, _) =>
        {
            displayTimer.Stop();
            main.RestoreForCurrentTopology();
        };
        void OnDisplayChanged(object? s, EventArgs ev) => Dispatcher.BeginInvoke(() =>
        {
            displayTimer.Stop();
            displayTimer.Start();
        });
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Exit += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;

        if (GoogleCalendarService.IsConnected)
            _ = GoogleCalendarService.SyncAllAsync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) =>
        {
            if (day != DateTime.Today)
            {
                day = DateTime.Today;
                main.GoToToday();
            }
            if (GoogleCalendarService.IsConnected && (DateTime.Now - lastGoogleSync).TotalMinutes >= 10)
            {
                lastGoogleSync = DateTime.Now;
                _ = GoogleCalendarService.SyncAllAsync();
            }
            Reminders.Check();
            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - lastInput).TotalSeconds >= 30 && (nowUtc - lastTrim).TotalSeconds >= 60)
            {
                lastTrim = nowUtc;
                DesktopLayer.TrimWorkingSet();
            }
        };
        timer.Start();
    }

    public void ApplySettings() => main.ApplyLock();
    public void ApplyTheme(string themeId)
    {
        Settings.Current.Theme = themeId;
        Settings.Current.Save();
        ThemeManager.Apply(themeId);
        main.ApplyTheme();
    }
    public void RememberPlacements() => main.Remember();
    public void ResetPlacements() => main.ResetPlacement();

    // DialogWindow template: controls handle their own clicks, so only empty space and labels reach here.
    void DialogDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) Window.GetWindow((DependencyObject)sender)?.DragMove();
    }

    void DialogCloseClick(object sender, RoutedEventArgs e) => Window.GetWindow((DependencyObject)sender)?.Close();

    public void Quit()
    {
        quitting = true;
        Hub.Save();
        main.Remember();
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
            var task = new TodoTask { Title = "中文", InBacklog = true, Steps = [new Step { Name = "子", Done = true }] };
            task.SetColumn(2);
            store.Value.Add(task);
            store.Save();
            store.Save(); // overwrite path

            var loaded = new JsonStore<List<TodoTask>>(path).Value is
                [{ Title: "中文", Column: 2, InBacklog: true, CompletedAt: not null, Steps.Count: 1 }];
            task.SetColumn(1);
            var reopened = task is { Column: 1, CompletedAt: null };

            // A file written by an older version has no DueDate / Note / InBacklog.
            File.WriteAllText(path, """[{"Title":"舊","Column":1,"Steps":[]}]""");
            var old = new JsonStore<List<TodoTask>>(path).Value is [{ Title: "舊", Column: 1, DueDate: null, Note: "", InBacklog: false }];

            File.WriteAllText(path, "{ broken");
            var broken = new JsonStore<List<TodoTask>>(path);
            var kept = broken.Warning != null && broken.Value.Count == 0 && dir.GetFiles("todo.json.bad-*").Length == 1;

            var parsedOk = NaturalDateParser.TryParse("明天 繳電費", out var d1, out var t1)
                && d1.Date == DateTime.Today.AddDays(1) && t1 == "繳電費";

            var settings = new Settings();
            settings.SetWidgetPlacement("main", new Placement(10, 20, 300, 400));
            var topoOk = settings.GetWidgetPlacement("main") == new Placement(10, 20, 300, 400) && settings.Locked;

            var allDayEv = new GoogleEvent { IsAllDay = true, Start = new DateTime(2026, 12, 8), End = new DateTime(2026, 12, 10) };
            var timedEv = new GoogleEvent { IsAllDay = false, Start = new DateTime(2026, 12, 8, 14, 0, 0), End = new DateTime(2026, 12, 8, 15, 0, 0) };
            var gcal = allDayEv.OccursOn(new DateTime(2026, 12, 8)) && allDayEv.OccursOn(new DateTime(2026, 12, 9))
                && !allDayEv.OccursOn(new DateTime(2026, 12, 10))
                && timedEv.OccursOn(new DateTime(2026, 12, 8)) && !timedEv.OccursOn(new DateTime(2026, 12, 9));

            // The input line: !date, #where, @time.
            var today = DateTime.Today;
            var backlogEntry = QuickEntry.Parse("提交論文提案草稿 !明天 #backlog");
            var meeting = QuickEntry.Parse("團隊會議 @15:00-16:30");
            var dentist = QuickEntry.Parse("看牙 @明天9");
            var plain = QuickEntry.Parse("寄信給 a@b.com #進行中 !");
            var quick = backlogEntry is { Title: "提交論文提案草稿", Backlog: true, IsEvent: false } && backlogEntry.Due == today.AddDays(1)
                && meeting.Title == "團隊會議" && meeting.EventStart == today.AddHours(15) && meeting.EventEnd == today.AddHours(16.5)
                && dentist.EventStart == today.AddDays(1).AddHours(9) && dentist.EventEnd == today.AddDays(1).AddHours(10)
                && plain is { Title: "寄信給 a@b.com !", Column: 1, Backlog: false, Due: null, IsEvent: false }
                && !QuickEntry.Parse("x @25:00").IsEvent
                && QuickEntry.Parse("買牛奶 #記 @15:00") is { Title: "買牛奶", Note: true, IsEvent: false }
                && QuickEntry.Suggest("!明", DateTime.Now) is [("!明天", _, _), ("", _, _)]
                && QuickEntry.Suggest("@15", DateTime.Now)[0].Token == "@15:00"
                && QuickEntry.Suggest("@明天14", DateTime.Now)[1].Token == "@明天14:00-15:00"
                && QuickEntry.Suggest("#back", DateTime.Now) is [("#待辦池", _, _)];

            var themeOk = ThemeManager.All.Count == 9;
            var testDict = new ResourceDictionary();
            foreach (var theme in ThemeManager.All)
            {
                theme.ApplyResources(testDict);
                themeOk &= testDict.Contains("RootBackground")
                    && testDict.Contains("Text")
                    && testDict.Contains("Accent")
                    && testDict.Contains("RootCornerRadius");
            }

            return loaded && reopened && old && kept && parsedOk && topoOk && gcal && quick && themeOk;
        }
        finally { dir.Delete(true); }
    }
}

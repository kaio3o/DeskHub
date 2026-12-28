using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DeskHub;

// 番茄鐘：一次專注一個任務，結束時把分鐘數累計在任務上。
// shortcut: 進行中的這一輪只在記憶體裡，程式當掉就沒有紀錄；需要續跑時再寫進設定檔。
static class Pomodoro
{
    public const int WorkMinutes = 25, RestMinutes = 5;
    static readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    static TodoTask? task; // null 而且正在計時就是休息
    static DateTime start, end;

    public static event Action? Changed; // 每秒一次，開始與結束時也會
    public static bool Running => timer.IsEnabled;

    static Pomodoro() => timer.Tick += (_, _) => Tick(DateTime.Now);

    public static string Label
    {
        get
        {
            if (!Running) return "";
            var left = end - DateTime.Now;
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            return $"{(int)left.TotalMinutes:00}:{left.Seconds:00} {(task == null ? "休息" : task.Title)}";
        }
    }

    public static void Start(TodoTask? target) => Start(target, DateTime.Now);

    internal static void Start(TodoTask? target, DateTime now)
    {
        Stop(now); // 換任務時，前一個做到一半的也要記
        (task, start, end) = (target, now, now.AddMinutes(target == null ? RestMinutes : WorkMinutes));
        timer.Start();
        Changed?.Invoke();
    }

    public static void Stop() => Stop(DateTime.Now);

    // 電腦睡眠過久也只算到這一輪結束。
    internal static void Stop(DateTime now)
    {
        if (!Running) return;
        timer.Stop();
        var minutes = (int)((now < end ? now : end) - start).TotalMinutes;
        var done = task;
        task = null;
        if (done != null && minutes > 0)
        {
            done.FocusMinutes += minutes;
            Hub.Commit(ChangeSource.Tasks, triggerSync: false);
        }
        Changed?.Invoke();
    }

    static void Tick(DateTime now)
    {
        if (now < end) { Changed?.Invoke(); return; }
        var done = task;
        Stop(now);
        if (done == null)
        {
            Toast.Post("番茄鐘", "休息結束", "可以開始下一輪了。", Palette.Res("Accent"));
            return;
        }
        Toast.Post("番茄鐘", $"專注 {WorkMinutes} 分鐘完成", $"{done.Title} · 累計 {done.FocusMinutes} 分鐘", Palette.Res("Accent"), null, null,
            ($"休息 {RestMinutes} 分鐘", () => Start(null)), ("再一輪", () => { if (Hub.Tasks.Contains(done)) Start(done); }));
    }

    // 任務選單用的那一項。
    public static (string Text, Action Act) MenuFor(TodoTask t) => Running && task == t
        ? ("停止專注", Stop)
        : ($"開始專注 {WorkMinutes} 分鐘{(t.FocusMinutes > 0 ? $"（累計 {t.FocusMinutes} 分鐘）" : "")}", () => Start(t));
}

// 每日規劃：早上從待辦池挑最多三件，晚上決定沒做完的要延到明天還是放回去。
static class DailyPlan
{
    const int Max = 3;
    static List<TodoTask> Today => [.. Hub.Tasks.Where(t => t.PlannedFor?.Date == DateTime.Today)];
    static List<TodoTask> Backlog => [.. Hub.Tasks.Where(t => t.InBacklog && !t.IsDone).OrderBy(t => t.DueDate ?? DateTime.MaxValue)];
    static List<TodoTask> Unfinished => [.. Hub.Tasks.Where(t => t.PlannedFor?.Date <= DateTime.Today && !t.IsDone && !t.InBacklog && !t.RepeatedToday)];

    // 早上 9 點到傍晚提醒挑選，晚上 9 點後提醒整理，各一天一次。
    public static void Check(DateTime now)
    {
        var s = Settings.Current;
        if (!s.DailyPlan) return;
        if (now.Hour is >= 9 and < 18 && s.LastPlanMorning?.Date != now.Date)
        {
            s.LastPlanMorning = now.Date;
            s.Save();
            if (Backlog.Count > 0 && Today.Count < Max)
                Toast.Post("每日規劃", "今天要做哪三件事？", $"待辦池有 {Backlog.Count} 件可以挑。", Palette.Res("Accent"), null, null, ("挑選", () => Later(Pick)));
        }
        if (now.Hour >= 21 && s.LastPlanEvening?.Date != now.Date)
        {
            s.LastPlanEvening = now.Date;
            s.Save();
            if (Unfinished is { Count: > 0 } left)
                Toast.Post("每日規劃", $"今天有 {left.Count} 件沒做完", string.Join("、", left.Take(3).Select(t => t.Title)), Palette.Res("Yellow"), null, null, ("整理", () => Later(Review)));
        }
    }

    static void Later(Action act) => Application.Current.Dispatcher.BeginInvoke(act); // 先讓通知關掉

    // 系統匣的「每日規劃」：晚上而且有沒做完的就整理，其他時候挑選。
    public static void Open() { if (DateTime.Now.Hour >= 18 && Unfinished.Count > 0) Review(); else Pick(); }

    static void Pick()
    {
        var (planned, choices) = (Today, Backlog);
        var room = Math.Max(0, Max - planned.Count);
        var boxes = choices.Select(t => new CheckBox { Content = new TextBlock { Text = t.Title, TextWrapping = TextWrapping.Wrap }, Tag = t, Margin = new Thickness(0, 5, 8, 5), IsEnabled = room > 0 }).ToList();
        var list = new StackPanel();
        foreach (var box in boxes)
        {
            box.Click += (_, _) =>
            {
                var full = boxes.Count(b => b.IsChecked == true) >= room;
                foreach (var b in boxes) b.IsEnabled = b.IsChecked == true || !full;
            };
            list.Children.Add(box);
        }
        if (boxes.Count == 0) list.Children.Add(Dialogs.Text("待辦池是空的。"));
        var intro = (planned.Count > 0 ? $"今天已經有：{string.Join("、", planned.Select(t => t.Title))}。" : "") + (room > 0 ? $"從待辦池再挑最多 {room} 件，會移到待處理。" : "已經滿三件了。");
        var body = new StackPanel { Children = { Dialogs.Text(intro, 10), new ScrollViewer { Content = list, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
        if (!Dialogs.Show(null, "今天要做哪三件事？", body, "確定", width: 420)) return;
        var picked = boxes.Where(b => b.IsChecked == true).Select(b => (TodoTask)b.Tag).Where(Hub.Tasks.Contains).ToList();
        if (picked.Count == 0) return;
        foreach (var t in picked) (t.InBacklog, t.PlannedFor) = (false, DateTime.Today);
        Hub.Commit(ChangeSource.Tasks);
    }

    static readonly string[] Choices = ["延到明天", "放回待辦池", "已經完成", "先不動"];

    static void Review()
    {
        var rows = Unfinished.Select(t => (Task: t, Box: new ComboBox { ItemsSource = Choices, SelectedIndex = 0, Width = 130 })).ToList();
        var list = new StackPanel();
        foreach (var (t, box) in rows)
        {
            System.Windows.Automation.AutomationProperties.SetName(box, t.Title);
            DockPanel.SetDock(box, Dock.Right);
            list.Children.Add(new DockPanel { Margin = new Thickness(0, 4, 8, 4), Children = { box, new TextBlock { Text = t.Title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) } } });
        }
        var body = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (!Dialogs.Show(null, "沒做完的怎麼處理？", body, "確定", width: 460)) return;
        foreach (var (t, box) in rows.Where(r => Hub.Tasks.Contains(r.Task))) Decide(t, box.SelectedIndex, DateTime.Today);
        Hub.Commit(ChangeSource.Tasks);
    }

    internal static void Decide(TodoTask t, int choice, DateTime today)
    {
        switch (choice)
        {
            case 0:
                t.PlannedFor = today.AddDays(1);
                if (t.DueDate?.Date <= today) t.DueDate = today.AddDays(1);
                break;
            case 1:
                (t.PlannedFor, t.InBacklog) = (null, true);
                t.SetColumn(0);
                break;
            case 2: t.SetColumn(2); break;
        }
    }
}

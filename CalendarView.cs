using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskHub;

static class MonthGridHelp
{
    public static readonly string[] WeekNames = ["一", "二", "三", "四", "五", "六", "日"];

    public static DateTime FirstOfMonth(DateTime d) => new(d.Year, d.Month, 1);

    // 只畫這個月用得到的週數，不留整列下個月。
    public static (DateTime Start, int Rows) Range(DateTime month)
    {
        var start = TimelineView.GetMondayOfWeek(month);
        return (start, ((month.AddMonths(1) - start).Days + 6) / 7);
    }

    public static Button Cell(DateTime day, UIElement content, double radius, Action<DateTime>? picked)
    {
        var cell = new Button { Style = Ui.Style("WsCell"), Tag = new CornerRadius(radius), Content = content };
        AutomationProperties.SetName(cell, $"{day:M月d日}");
        cell.Click += (_, _) => picked?.Invoke(day);
        return cell;
    }

    public static UniformGrid7 WeekHeader(double fontSize, Thickness margin)
    {
        var row = new UniformGrid7 { Rows = 1, Margin = margin };
        foreach (var name in WeekNames)
            row.Children.Add(new TextBlock { Text = name, FontSize = fontSize, Foreground = Ui.Res("Faint"), HorizontalAlignment = HorizontalAlignment.Center });
        return row;
    }
}

sealed class UniformGrid7 : System.Windows.Controls.Primitives.UniformGrid
{
    public UniformGrid7() => Columns = 7;
}

// 側邊欄的小月曆：看哪天有事、點了就到時間線的那一天；正在看的那一週有底色。
sealed class MiniCalendar : UserControl
{
    readonly Button title;
    readonly TextBlock titleText = new() { FontSize = 15, FontWeight = FontWeights.SemiBold };
    readonly Grid weeks = new() { Background = Brushes.Transparent };
    DateTime month = MonthGridHelp.FirstOfMonth(DateTime.Today);
    DateTime week = TimelineView.GetMondayOfWeek(DateTime.Today);

    public Action<DateTime>? DayPicked { get; set; }
    public Action? MonthPicked { get; set; }

    public MiniCalendar()
    {
        title = Ui.Btn(null, null, () => MonthPicked?.Invoke(), "WsGhost", "看整個月");
        title.Content = titleText;
        title.Foreground = Ui.Res("Text");
        title.Padding = new Thickness(8, 0, 8, 0);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = false };
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        nav.Children.Add(Ui.Btn(null, "\uE76B", () => Turn(-1), "WsGhost", "上個月"));
        nav.Children.Add(Ui.Btn(null, "\uE76C", () => Turn(1), "WsGhost", "下個月"));
        DockPanel.SetDock(nav, Dock.Right);
        header.Children.Add(nav);
        header.Children.Add(title);

        weeks.MouseWheel += (_, e) => { Turn(e.Delta > 0 ? -1 : 1); e.Handled = true; };
        Content = new StackPanel { Children = { header, MonthGridHelp.WeekHeader(11.5, new Thickness(0, 0, 0, 4)), new Border { ClipToBounds = true, Height = 204, Child = weeks } } };
    }

    void Turn(int months)
    {
        month = month.AddMonths(months);
        Render();
        Motion.Slide(weeks, months * 24, 0);
    }

    public void ShowWeek(DateTime monday, DateTime? target = null)
    {
        week = monday;
        var next = MonthGridHelp.FirstOfMonth(target ?? monday.AddDays(3));
        var turn = next.CompareTo(month);
        if (turn == 0 && weeks.Children.Count > 0) { MarkWeek(); return; }
        month = next;
        Render();
        if (turn != 0) Motion.Slide(weeks, turn * 24, 0);
    }

    public void Render()
    {
        titleText.Text = $"{month:yyyy年M月}";
        weeks.Children.Clear();
        var (start, rows) = MonthGridHelp.Range(month);
        for (var r = 0; r < rows; r++)
        {
            var monday = start.AddDays(r * 7);
            var row = new UniformGrid7 { Rows = 1 };
            for (var i = 0; i < 7; i++) row.Children.Add(DayCell(monday.AddDays(i)));
            weeks.Children.Add(new Border
            {
                Height = 34,
                Margin = new Thickness(0, r * 34, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                CornerRadius = new CornerRadius(12),
                Tag = monday,
                Child = row,
            });
        }
        MarkWeek();
    }

    void MarkWeek()
    {
        foreach (Border row in weeks.Children) row.Background = (DateTime)row.Tag == week ? Ui.Res("DialogCard") : null;
    }

    Button DayCell(DateTime day)
    {
        var today = day == DateTime.Today;
        var grid = new Grid();
        if (today) grid.Children.Add(new Ellipse { Width = 25, Height = 25, Fill = Ui.Res("Accent") });
        grid.Children.Add(new TextBlock
        {
            Text = day.Day.ToString(),
            FontSize = 12.5,
            FontWeight = today ? FontWeights.Bold : FontWeights.Normal,
            Foreground = Ui.Res(today ? "AccentText" : day.Month == month.Month ? "Text" : "OutlineVariant"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
        void Dot(Brush color) => dots.Children.Add(new Ellipse { Width = 4, Height = 4, Fill = color, Margin = new Thickness(1, 0, 1, 1) });
        if (Hub.EventsOn(day).FirstOrDefault() is { } ev) Dot(Palette.Event(ev));
        var due = Hub.LiveTasks.Where(t => !t.IsDone && t.DueDate?.Date == day).ToList();
        if (due.Count > 0) Dot(Ui.Res(due.Any(t => t.IsOverdue) ? "Error" : "Accent"));
        if (!today) grid.Children.Add(dots);
        return MonthGridHelp.Cell(day, grid, 12, d => DayPicked?.Invoke(d));
    }
}

// 日曆頁：整頁月曆，格子裡直接列出行程與截止任務。
sealed class CalendarView : UserControl, IWorkspaceTabView
{
    const double LineHeight = 23;

    readonly TextBlock title = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
    readonly UniformGrid7 grid = new() { Background = Brushes.Transparent };
    DateTime month = MonthGridHelp.FirstOfMonth(DateTime.Today);
    int lines = 3;
    bool dirty = true;

    public Action<DateTime>? DayPicked { get; set; }

    public CalendarView()
    {
        var nav = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 16) };
        nav.Children.Add(title);
        nav.Children.Add(Ui.Btn(null, "\uE76B", () => Turn(-1), "WsGhost", "上個月"));
        nav.Children.Add(Ui.Btn("今天", null, () => Show(MonthGridHelp.FirstOfMonth(DateTime.Today)), "WsPill"));
        nav.Children.Add(Ui.Btn(null, "\uE76C", () => Turn(1), "WsGhost", "下個月"));

        var root = new DockPanel { Margin = new Thickness(20, 8, 20, 20) };
        var names = MonthGridHelp.WeekHeader(12.5, new Thickness(0, 0, 0, 8));
        DockPanel.SetDock(nav, Dock.Top);
        DockPanel.SetDock(names, Dock.Top);
        root.Children.Add(nav);
        root.Children.Add(names);
        root.Children.Add(new Border { ClipToBounds = true, Child = grid });
        Content = root;

        grid.MouseWheel += (_, e) => { Turn(e.Delta > 0 ? -1 : 1); e.Handled = true; };
        grid.SizeChanged += (_, _) => { if (FitLines() != lines) Render(); };
    }

    int FitLines() => grid.ActualHeight <= 0 ? lines : Math.Max(1, (int)((grid.ActualHeight / Math.Max(1, grid.Rows) - 44) / LineHeight));

    void Turn(int months) => Show(month.AddMonths(months));

    void Show(DateTime next)
    {
        var direction = next.CompareTo(month);
        if (direction == 0) return;
        month = next;
        Render();
        Motion.Slide(grid, direction * 40, 0, 240);
        _ = GoogleCalendarService.EnsureRangeAsync(month.AddDays(-7), month.AddMonths(1).AddDays(14));
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        Render();
    }

    void Render()
    {
        title.Text = $"{month:yyyy年M月}";
        grid.Children.Clear();
        var (start, rows) = MonthGridHelp.Range(month);
        grid.Rows = rows;
        lines = FitLines();
        for (var i = 0; i < rows * 7; i++) grid.Children.Add(DayCell(start.AddDays(i)));
    }

    Button DayCell(DateTime day)
    {
        var today = day == DateTime.Today;
        var inMonth = day.Month == month.Month;
        var stack = new StackPanel { Margin = new Thickness(8, 6, 8, 4), Opacity = inMonth ? 1 : 0.4 };

        var number = new Border
        {
            MinWidth = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = today ? Ui.Res("Accent") : null,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 5),
            Child = new TextBlock
            {
                Text = day.Day.ToString(),
                FontSize = 13,
                FontWeight = today ? FontWeights.Bold : FontWeights.Normal,
                Foreground = Ui.Res(today ? "AccentText" : "Text"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        stack.Children.Add(number);

        var items = Hub.EventsOn(day)
            .Select(ev => Line(Palette.Event(ev), ev.IsAllDay || ev.Start.Date != day ? "" : ev.Start.ToString("HH:mm"), ev.Title, false, false))
            .Concat(Hub.LiveTasks.Where(t => t.DueDate?.Date == day).OrderBy(t => t.IsDone).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue)
                .Select(t => Line(Ui.Res(t.IsOverdue ? "Error" : "Accent"), t.DueClock, t.Title, true, t.IsDone)))
            .ToList();
        var shown = items.Count <= lines ? items.Count : lines - 1;
        foreach (var item in items.Take(shown)) stack.Children.Add(item);
        if (items.Count > shown)
            stack.Children.Add(new TextBlock { Text = $"還有 {items.Count - shown} 項", FontSize = 11.5, Foreground = Ui.Res("Subtle"), Margin = new Thickness(2, 2, 0, 0) });

        var cell = MonthGridHelp.Cell(day, stack, 12, d => DayPicked?.Invoke(d));
        cell.Margin = new Thickness(2);
        cell.Background = Ui.Res(inMonth ? "CardBrush" : "WsRail");
        return cell;
    }

    // 行程是實心色條，任務是空心圈，不必靠顏色分辨。
    static UIElement Line(Brush color, string time, string text, bool task, bool done)
    {
        var row = new DockPanel { Height = LineHeight - 2, Margin = new Thickness(0, 0, 0, 2), Opacity = done ? 0.55 : 1 };
        Shape mark = task
            ? new Ellipse { Width = 9, Height = 9, Stroke = color, StrokeThickness = 1.6, Fill = done ? color : null }
            : new Rectangle { Width = 3.5, Height = 14, RadiusX = 1.75, RadiusY = 1.75, Fill = color, HorizontalAlignment = HorizontalAlignment.Left };
        var slot = new Grid { Width = 14, Children = { mark } };
        mark.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(slot);
        if (time.Length > 0)
            row.Children.Add(new TextBlock { Text = time, FontSize = 11.5, Foreground = Ui.Res("Subtle"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = Ui.Res("Text"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextDecorations = done ? TextDecorations.Strikethrough : null,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }
}

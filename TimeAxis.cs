using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 首頁的橫向時間軸：從今天開始，只看選定的天數；要往前翻或看更遠的到時間線頁。
sealed class TimeAxis : UserControl
{
    sealed record Item(DateTime Start, DateTime End, string Label, string Tip, Brush Color, Action Go);

    static readonly (int Days, string Name)[] Ranges = [(1, "今天"), (3, "3 天"), (7, "一週"), (14, "兩週")];
    const int MaxLanes = 6;
    const double Top = 30, LaneHeight = 38, LabelWidth = 118;

    readonly Canvas canvas = new() { ClipToBounds = true };
    readonly StackPanel picker = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock more = new() { FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };

    public Action<DateTime>? DayPicked { get; set; }

    public TimeAxis()
    {
        AutomationProperties.SetName(this, "時間軸");
        more.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        var head = HomeView.Heading("時間軸", picker);
        Content = new StackPanel { Children = { head, canvas, more } };
        canvas.SizeChanged += (_, e) => { if (e.WidthChanged) Draw(); };
    }

    public void Render()
    {
        picker.Children.Clear();
        foreach (var (days, name) in Ranges)
        {
            var picked = Settings.Current.HomeDays == days;
            var button = Ui.Btn(name, null, () =>
            {
                Settings.Current.HomeDays = days;
                Settings.Current.Save();
                Render();
            }, picked ? "WsPill" : "WsGhost", $"時間軸顯示{name}");
            if (picked) AutomationProperties.SetItemStatus(button, "已選取");
            picker.Children.Add(button);
        }
        Draw();
    }

    static int Days => Ranges.Any(r => r.Days == Settings.Current.HomeDays) ? Settings.Current.HomeDays : 1;

    List<Item> Collect(DateTime from, DateTime to)
    {
        var items = new List<Item>();
        var events = Enumerable.Range(0, (to - from.Date).Days).SelectMany(i => Hub.EventsOn(from.Date.AddDays(i))).Distinct();
        foreach (var ev in events.Where(e => e.End > from || e.Start >= from))
        {
            var title = string.IsNullOrWhiteSpace(ev.Title) ? "（無標題行程）" : ev.Title;
            items.Add(new(ev.Start, ev.End, ev.IsAllDay ? title : $"{ev.Start:HH:mm} {title}",
                ev.IsAllDay ? $"{title}\n全天" : $"{title}\n{ev.Start:M/d HH:mm}–{ev.End:HH:mm}", Palette.Event(ev),
                () => { if (ev.HtmlLink.Length > 0) EventActions.OpenUrl(ev.HtmlLink); else DayPicked?.Invoke(ev.Start.Date); }));
        }
        foreach (var task in Hub.LiveTasks.Where(t => !t.IsDone && t.DueDate?.Date >= from.Date && t.DueDate < to))
        {
            var (start, end) = task.DueAt is { } at ? (at, at) : (task.DueDate!.Value.Date, task.DueDate.Value.Date.AddDays(1));
            items.Add(new(start, end, $"{task.DueClock} {task.Title}".Trim(), $"{task.Title}\n{start:M/d} {task.DueClock} 截止", Ui.Res("Accent"), () => WorkspaceWindow.OpenTask(task)));
        }
        return items;
    }

    // 依左緣排好的方塊，各自放進第一條放得下的橫列。
    internal static int[] Pack(IReadOnlyList<(double X, double Width)> boxes)
    {
        var ends = new List<double>();
        return [.. boxes.Select(box =>
        {
            var lane = ends.FindIndex(end => end <= box.X);
            if (lane < 0) { lane = ends.Count; ends.Add(0); }
            ends[lane] = box.X + box.Width + 6;
            return lane;
        })];
    }

    void Draw()
    {
        canvas.Children.Clear();
        var width = canvas.ActualWidth;
        if (width < 50) return; // 還沒排版，SizeChanged 會再畫

        var now = DateTime.Now;
        var days = Days;
        var to = now.Date.AddDays(days);
        var from = now.Date;
        // 只看今天時，清晨沒事就從 8 點開始，比較不擠
        if (days == 1)
            from = from.AddHours(Collect(from, to).Where(i => i.End - i.Start < TimeSpan.FromDays(1)).Select(i => i.Start < from ? 0 : i.Start.Hour).Append(now.Hour).Append(8).Min());
        double At(DateTime t) => Math.Clamp((t - from) / (to - from), 0, 1) * width;

        var items = Collect(from, to).Select(i =>
        {
            var (left, right) = (At(i.Start), At(i.End));
            var w = Math.Min(width, Math.Max(right - left, LabelWidth));
            return (Item: i, X: Math.Min(left, width - w), Width: w, Left: left, Length: Math.Max(right - left, 6));
        }).OrderBy(b => b.X).ThenByDescending(b => b.Width).ToList();
        var lanes = Pack([.. items.Select(b => (b.X, b.Width))]);
        var shown = Math.Clamp(lanes.DefaultIfEmpty(0).Max() + 1, 1, MaxLanes);
        canvas.Height = Top + shown * LaneHeight;

        void Line(double x, string color, double thickness, double y, double opacity = 1)
        {
            var line = new Border { Width = thickness, Height = canvas.Height - y, Opacity = opacity, Background = Ui.Res(color), IsHitTestVisible = false };
            Canvas.SetLeft(line, x);
            Canvas.SetTop(line, y);
            canvas.Children.Add(line);
        }

        var dayWidth = width / days;
        for (var t = from; t < to; t = days == 1 ? t.AddHours(2) : t.AddDays(1))
        {
            var day = t;
            var week = "日一二三四五六"[(int)t.DayOfWeek];
            var label = new TextBlock
            {
                Text = days == 1 ? $"{t:HH:mm}" : t == now.Date ? "今天" : dayWidth < 90 ? $"{week} {t.Day}" : $"週{week} {t:M/d}",
                FontSize = 12,
                Foreground = Ui.Res(days > 1 && t == now.Date ? "Accent" : "Subtle"),
                Padding = new Thickness(5, 2, 5, 4),
                Background = Brushes.Transparent,
            };
            if (days > 1)
            {
                label.Cursor = Cursors.Hand;
                label.ToolTip = "在時間線看這一天";
                label.MouseLeftButtonUp += (_, _) => DayPicked?.Invoke(day);
            }
            Canvas.SetLeft(label, At(t));
            canvas.Children.Add(label);
            Line(At(t), "OutlineVariant", 1, 4, 0.7);
        }

        Line(At(now), "Accent", 2, Top - 6); // 先畫，才不會壓在字上

        for (var i = 0; i < items.Count; i++)
        {
            if (lanes[i] >= MaxLanes) continue;
            var (item, x, w, left, length) = items[i];
            // 短的行程也要放得下名字，所以真正的時間長度畫在底部那條色線
            var bar = new Border { Height = 3, Width = Math.Min(length, w), CornerRadius = new CornerRadius(1.5), Background = item.Color, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(Math.Max(0, Math.Min(left - x, w - 6)), 0, 0, 0) };
            var text = new TextBlock { Text = item.Label, FontSize = 12.5, Foreground = Ui.Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 9, 2) };
            var box = new Border
            {
                Width = w,
                Height = LaneHeight - 6,
                CornerRadius = new CornerRadius(7),
                Background = Ui.Res("CardHover"),
                Cursor = Cursors.Hand,
                ToolTip = item.Tip,
                Child = new Grid { Children = { text, bar } },
            };
            AutomationProperties.SetName(box, item.Tip);
            box.MouseLeftButtonUp += (_, _) => item.Go();
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, Top + lanes[i] * LaneHeight);
            canvas.Children.Add(box);
        }
        var hidden = lanes.Count(l => l >= MaxLanes);
        more.Text = items.Count == 0 ? "這段時間沒有安排。" : hidden > 0 ? $"還有 {hidden} 項放不下，到時間線看完整內容。" : "";
        more.Visibility = more.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}

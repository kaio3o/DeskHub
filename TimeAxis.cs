using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 首頁的橫向時間軸：從今天開始，只看選定的天數；要往前翻或看更遠的到時間線頁。
// 只看今天時是一條有鐘點的軸；看多天時一天一格，因為一格太窄，畫出鐘點反而看不懂。
sealed class TimeAxis : UserControl
{
    sealed record Item(DateTime Start, DateTime End, bool AllDay, string When, string Title, string Tip, Brush Color, Action Go);

    static readonly (int Days, string Name)[] Ranges = [(1, "今天"), (3, "3 天"), (7, "一週"), (14, "兩週")];
    const int MaxLanes = 6, MaxPerDay = 3;
    const double Top = 30, LaneHeight = 36, MaxLabel = 260;

    readonly Canvas canvas = new() { ClipToBounds = true };
    readonly WrapPanel allDay = new();
    readonly Grid grid = new();
    readonly StackPanel picker = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock more = new() { FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };

    public Action<DateTime>? DayPicked { get; set; }

    public TimeAxis()
    {
        AutomationProperties.SetName(this, "時間軸");
        more.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        var head = HomeView.Heading("時間軸", picker);
        Content = new StackPanel { Children = { head, allDay, canvas, grid, more } };
        canvas.SizeChanged += (_, e) => { if (e.WidthChanged && Days == 1) DrawDay(); };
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
            }, picked ? "WsActive" : "WsGhost", $"時間軸顯示{name}");
            if (picked) AutomationProperties.SetItemStatus(button, "已選取");
            picker.Children.Add(button);
        }
        var oneDay = Days == 1;
        allDay.Visibility = canvas.Visibility = oneDay ? Visibility.Visible : Visibility.Collapsed;
        grid.Visibility = oneDay ? Visibility.Collapsed : Visibility.Visible;
        if (oneDay) DrawDay(); else DrawGrid();
    }

    static int Days => Ranges.Any(r => r.Days == Settings.Current.HomeDays) ? Settings.Current.HomeDays : 1;

    // 某一天的安排：整天的在前，其餘依時間；跨日的行程每天都列。
    List<Item> On(DateTime day)
    {
        var items = new List<Item>();
        foreach (var ev in Hub.EventsOn(day))
        {
            var title = string.IsNullOrWhiteSpace(ev.Title) ? "（無標題行程）" : ev.Title;
            var whole = ev.IsAllDay || ev.Start <= day && ev.End >= day.AddDays(1);
            var when = whole ? "全天" : ev.Start < day ? $"到 {ev.End:HH:mm}" : $"{ev.Start:HH:mm}–{ev.End:HH:mm}";
            items.Add(new(ev.Start, ev.End, whole, when, title, ev.IsAllDay ? $"{title}\n全天" : $"{title}\n{ev.Start:M/d HH:mm}–{ev.End:HH:mm}", Palette.Event(ev),
                () => { if (ev.HtmlLink.Length > 0) EventActions.OpenUrl(ev.HtmlLink); else DayPicked?.Invoke(day); }));
        }
        foreach (var task in Hub.LiveTasks.Where(t => !t.IsDone && t.DueDate?.Date == day))
        {
            var at = task.DueAt ?? day;
            var when = $"{task.DueClock} 截止".Trim();
            items.Add(new(at, task.DueAt ?? day.AddDays(1), task.DueAt == null, when, task.Title, $"{task.Title}\n{day:M/d} {when}", Ui.Res("Accent"), () => WorkspaceWindow.OpenTask(task)));
        }
        return [.. items.OrderByDescending(i => i.AllDay).ThenBy(i => i.Start)];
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

    static T Clickable<T>(T box, Item item) where T : FrameworkElement
    {
        box.Cursor = Cursors.Hand;
        box.ToolTip = item.Tip;
        AutomationProperties.SetName(box, item.Tip);
        box.MouseLeftButtonUp += (_, _) => item.Go();
        return box;
    }

    // 色條＋時間＋名稱，自成一塊。
    static Border Chip(Item item)
    {
        var body = new StackPanel
        {
            Margin = new Thickness(8, 4, 8, 5),
            Children =
            {
                new TextBlock { Text = item.When, FontSize = 11, Foreground = Ui.Res("Subtle"), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = item.Title, FontSize = 12.5, Foreground = Ui.Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var bar = new Border { Width = 3, Background = item.Color, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(3, 5, 0, 5) };
        return Clickable(new Border { CornerRadius = new CornerRadius(7), Background = Ui.Res("CardHover"), Margin = new Thickness(0, 0, 0, 5), Child = new DockPanel { Children = { bar, body } } }, item);
    }

    void DrawGrid()
    {
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        var columns = Math.Min(Days, 7);
        for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        for (var i = 0; i < Days; i += columns) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var count = 0;
        for (var i = 0; i < Days; i++)
        {
            var day = DateTime.Today.AddDays(i);
            var items = On(day);
            count += items.Count;
            var week = "日一二三四五六"[(int)day.DayOfWeek];
            var date = Ui.Btn(i == 0 ? $"今天 {day:M/d}" : $"週{week} {day:M/d}", null, () => DayPicked?.Invoke(day), "WsGhost", "在時間線看這一天");
            date.HorizontalAlignment = HorizontalAlignment.Left;
            date.Foreground = Ui.Res(i == 0 ? "Accent" : items.Count > 0 ? "Text" : "Subtle");
            var cell = new StackPanel { Children = { date } };
            bool Over(Item item) => !item.AllDay && item.End < DateTime.Now;
            foreach (var item in items.OrderBy(Over).Take(MaxPerDay)) // 結束的排後面，把位置留給還沒到的
            {
                var chip = Chip(item);
                if (Over(item)) chip.Opacity = 0.5;
                cell.Children.Add(chip);
            }
            if (items.Count > MaxPerDay) cell.Children.Add(Ui.Btn($"還有 {items.Count - MaxPerDay} 項", null, () => DayPicked?.Invoke(day), "WsGhost", "在時間線看這一天"));
            var frame = new Border
            {
                MinHeight = 96,
                Margin = new Thickness(0, 0, (i + 1) % columns == 0 ? 0 : 6, 6),
                Padding = new Thickness(5, 3, 5, 2),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = Ui.Res(i == 0 ? "Accent" : "OutlineVariant"),
                Background = Ui.Res("WsRail"),
                Child = cell,
            };
            Grid.SetColumn(frame, i % columns);
            Grid.SetRow(frame, i / columns);
            grid.Children.Add(frame);
        }
        Say(count == 0 ? "這段時間沒有安排。" : "");
    }

    void DrawDay()
    {
        canvas.Children.Clear();
        allDay.Children.Clear();
        var now = DateTime.Now;
        var items = On(now.Date);
        foreach (var item in items.Where(i => i.AllDay))
        {
            var chip = Chip(item);
            chip.MaxWidth = 240;
            chip.Margin = new Thickness(0, 0, 6, 8);
            allDay.Children.Add(chip);
        }

        var width = canvas.ActualWidth;
        if (width < 50) return; // 還沒排版，SizeChanged 會再畫
        var timed = items.Where(i => !i.AllDay).ToList();
        var to = now.Date.AddDays(1);
        // 清晨沒事就從 8 點開始，比較不擠
        var from = now.Date.AddHours(timed.Select(i => i.Start < now.Date ? 0 : i.Start.Hour).Append(now.Hour).Append(8).Min());
        double At(DateTime t) => Math.Clamp((t - from) / (to - from), 0, 1) * width;

        var boxes = timed.Select(item =>
        {
            var label = new TextBlock { FontSize = 12.5, Foreground = Ui.Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = MaxLabel };
            label.Inlines.Add(new System.Windows.Documents.Run(item.When + "  ") { Foreground = Ui.Res("Subtle") });
            label.Inlines.Add(item.Title);
            label.Measure(new Size(MaxLabel, LaneHeight));
            var need = label.DesiredSize.Width;
            var left = At(item.Start);
            var length = Math.Max(At(item.End) - left, 6);
            left = Math.Min(left, width - length);
            // 色塊的長度就是真正的時間；名稱放不進去就寫在右邊，右邊沒位置才寫左邊
            var text = length >= need + 18 ? left + 10 : left + length + 6 + need <= width ? left + length + 6 : Math.Max(0, left - 6 - need);
            var x = Math.Min(left, text);
            return (Item: item, Label: label, Left: left, Length: length, Text: text, X: x, Width: Math.Max(left + length, text + need) - x);
        }).OrderBy(b => b.X).ThenByDescending(b => b.Width).ToList();
        var lanes = Pack([.. boxes.Select(b => (b.X, b.Width))]);
        canvas.Height = Top + Math.Clamp(lanes.DefaultIfEmpty(0).Max() + 1, 1, MaxLanes) * LaneHeight;

        void Put(FrameworkElement element, double x, double y)
        {
            Canvas.SetLeft(element, x);
            Canvas.SetTop(element, y);
            canvas.Children.Add(element);
        }
        Border Fill(double w, string color, double opacity) => new() { Width = w, Height = canvas.Height - Top, Background = Ui.Res(color), Opacity = opacity, IsHitTestVisible = false };

        var clock = new Border { Background = Ui.Res("Accent"), CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), Child = new TextBlock { Text = $"現在 {now:HH:mm}", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("AccentText") } };
        clock.Measure(new Size(width, Top));
        var clockAt = Math.Clamp(At(now) - clock.DesiredSize.Width / 2, 0, Math.Max(0, width - clock.DesiredSize.Width));

        Put(Fill(At(now), "OutlineVariant", 0.25), 0, Top); // 已經過去的時間
        for (var t = from; t < to; t = t.AddHours(2))
        {
            Put(Fill(1, "OutlineVariant", 1), At(t), Top);
            if (At(t) + 42 > clockAt && At(t) < clockAt + clock.DesiredSize.Width) continue; // 讓位給現在時間
            Put(new TextBlock { Text = $"{t:HH:mm}", FontSize = 12, Foreground = Ui.Res("Subtle") }, At(t), 4);
        }
        Put(Fill(2, "Accent", 1), Math.Min(At(now), width - 2), Top); // 先畫，才不會壓在字上
        Put(clock, clockAt, 3);

        for (var i = 0; i < boxes.Count; i++)
        {
            if (lanes[i] >= MaxLanes) continue;
            var box = boxes[i];
            var y = Top + lanes[i] * LaneHeight + 4;
            var opacity = box.Item.End < now ? 0.55 : 1;
            var block = new Grid { Width = box.Length, Height = LaneHeight - 8, Opacity = opacity, Background = Brushes.Transparent };
            block.Children.Add(new Border { CornerRadius = new CornerRadius(Math.Min(6, box.Length / 2)), Background = box.Item.Color, Opacity = box.Length > 12 ? 0.35 : 1 });
            if (box.Length > 12) block.Children.Add(new Border { Width = 4, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2), Background = box.Item.Color });
            Put(Clickable(block, box.Item), box.Left, y);
            box.Label.Opacity = opacity;
            Put(Clickable(box.Label, box.Item), box.Text, y + 5);
        }
        var hidden = lanes.Count(l => l >= MaxLanes);
        Say(timed.Count == 0 ? "今天沒有排定時間的安排。" : hidden > 0 ? $"還有 {hidden} 項放不下，到時間線看完整內容。" : "");
    }

    void Say(string text)
    {
        more.Text = text;
        more.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}

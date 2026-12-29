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
    sealed record Item(DateTime Start, DateTime End, bool AllDay, string When, string Title, string Tip, Brush Color, Action Go, bool IsTask = false);

    static readonly (int Days, string Name)[] Ranges = [(1, "今天"), (3, "3 天"), (7, "一週"), (14, "兩週")];
    const int MaxLanes = 6, MaxPerDay = 3;
    const double Top = 40, LaneHeight = 40, CellGap = 12, MaxLabel = 260;

    readonly Canvas canvas = new() { ClipToBounds = true };
    readonly WrapPanel allDay = new();
    readonly Grid grid = new() { Margin = new Thickness(0, 0, -CellGap, -CellGap) }; // 每格右邊和下面都留間距，最外圈的往外推掉，格子才會一樣寬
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
            items.Add(new(at, task.DueAt ?? day.AddDays(1), task.DueAt == null, when, task.Title, $"{task.Title}\n{day:M/d} {when}", Ui.Res("Accent"), () => WorkspaceWindow.OpenTask(task), IsTask: true));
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
            Margin = new Thickness(9, 1, 0, 1),
            Children =
            {
                new TextBlock { Text = item.When, FontSize = 11, Foreground = Ui.Res("Subtle"), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = item.Title, FontSize = 12.5, Foreground = Ui.Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var bar = new Border { Width = 3, Background = item.Color, CornerRadius = new CornerRadius(1.5) };
        return Clickable(new Border { Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 10), Child = new DockPanel { Children = { bar, body } } }, item);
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
            (date.HorizontalAlignment, date.Margin) = (HorizontalAlignment.Left, new Thickness(-HomeView.GhostPad, 0, 0, 4));
            date.Foreground = Ui.Res(i == 0 ? "Accent" : items.Count > 0 ? "Text" : "Subtle");
            var cell = new StackPanel { Children = { date } };
            bool Over(Item item) => !item.AllDay && item.End < DateTime.Now;
            foreach (var item in items.OrderBy(Over).Take(MaxPerDay)) // 結束的排後面，把位置留給還沒到的
            {
                var chip = Chip(item);
                if (Over(item)) chip.Opacity = 0.5;
                cell.Children.Add(chip);
            }
            if (items.Count > MaxPerDay)
            {
                var rest = Ui.Btn($"還有 {items.Count - MaxPerDay} 項", null, () => DayPicked?.Invoke(day), "WsGhost", "在時間線看這一天");
                (rest.HorizontalAlignment, rest.Margin) = (HorizontalAlignment.Left, new Thickness(-HomeView.GhostPad, -4, 0, 0));
                cell.Children.Add(rest);
            }
            var frame = new Border
            {
                MinHeight = 96,
                Margin = new Thickness(0, 0, CellGap, CellGap),
                Padding = new Thickness(12, 6, 8, 4),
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
        // 今天截止、沒寫時間的任務就在下面的「今天」清單，這裡不重複列
        var items = On(now.Date).Where(i => !i.AllDay || !i.IsTask).ToList();
        foreach (var item in items.Where(i => i.AllDay))
        {
            var chip = Chip(item);
            chip.MaxWidth = 240;
            chip.Margin = new Thickness(0, 0, HomeView.Gap, 12);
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
            var label = new TextBlock { FontSize = 12.5, FontFamily = FontFamily, Foreground = Ui.Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = MaxLabel };
            label.Inlines.Add(new System.Windows.Documents.Run(item.When + "  ") { Foreground = Ui.Res("Subtle") });
            label.Inlines.Add(item.Title);
            label.Measure(new Size(MaxLabel, LaneHeight));
            var need = label.DesiredSize.Width;
            var left = At(item.Start);
            var length = Math.Max(At(item.End) - left, 6);
            left = Math.Min(left, width - length);
            // 色塊的長度就是真正的時間；名稱放不進去就寫在右邊，右邊沒位置或會壓到現在線才寫左邊
            var (after, before) = (left + length + 6, left - 6 - need);
            bool OnNow(double x) => x < At(now) && x + need > At(now);
            var text = length >= need + 18 ? left + 10 : after + need <= width && !(OnNow(after) && before >= 0 && !OnNow(before)) ? after : Math.Max(0, before);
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
        Border Fill(double w, double h, string color) => new() { Width = w, Height = h, Background = Ui.Res(color), IsHitTestVisible = false };

        // 頁首已經有時鐘，這裡只標位置
        var clock = new TextBlock { Text = "現在", FontSize = 12, FontFamily = FontFamily, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Accent") };
        clock.Measure(new Size(width, Top));
        var clockAt = Math.Clamp(At(now) - clock.DesiredSize.Width / 2, 0, Math.Max(0, width - clock.DesiredSize.Width));

        // 像一把尺：橫線加刻度，過去的那段用強調色；刻度不往下畫，才不會穿過文字
        Put(Fill(width, 1, "OutlineVariant"), 0, Top - 8);
        for (var t = from; t < to; t = t.AddHours(1)) Put(Fill(1, t.Hour % 2 == from.Hour % 2 ? 8 : 4, "OutlineVariant"), At(t), Top - 8);
        Put(Fill(At(now), 2, "Accent"), 0, Top - 9);
        for (var t = from; t < to; t = t.AddHours(2))
        {
            if (At(t) + 42 > clockAt && At(t) < clockAt + clock.DesiredSize.Width + 6) continue; // 讓位給「現在」
            Put(new TextBlock { Text = $"{t:HH:mm}", FontSize = 12, Foreground = Ui.Res("Subtle") }, At(t), 5);
        }
        Put(Fill(2, canvas.Height - Top + 9, "Accent"), Math.Min(At(now), width - 2), Top - 9); // 先畫，才不會壓在字上
        Put(clock, clockAt, 5);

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
            var outside = box.Text < box.Left || box.Text >= box.Left + box.Length; // 寫在色塊外的墊一層底，現在線才不會穿過字
            Put(Clickable(new Border { Background = outside ? Ui.Res("WsBase") : null, Child = box.Label }, box.Item), box.Text, y + 5);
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

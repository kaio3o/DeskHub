using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskHub;

// 桌面層的月曆、當天標題與行程。
public partial class MainWindow
{
    #region 月曆

    // One mark per thing on a day; the colour says what kind of thing it is.
    record DayMark(Brush Color, string Kind, string Time, string Title, int Order);

    static List<DayMark> MarksFor(DateTime day)
    {
        var marks = new List<DayMark>();
        foreach (var ev in Hub.EventsOn(day))
            marks.Add(new DayMark(Palette.Event(ev), "行程", ev.IsAllDay ? "全天" : $"{ev.Start:HH:mm}-{ev.End:HH:mm}", ev.Title, 0));
        foreach (var t in Hub.LiveTasks.Where(t => t.DueDate?.Date == day))
        {
            var (color, kind, order) = t.IsDone ? ("Green", "已完成", 4)
                : t.IsOverdue ? ("Error", "逾期", 1)
                : !t.InBacklog && t.Column == 1 ? ("Accent", "進行中", 2)
                : ("Yellow", t.InBacklog ? "待辦池" : "截止", 3);
            marks.Add(new DayMark(Res(color), kind, t.DueClock, t.Title, order));
        }
        return marks.OrderBy(m => m.Order).ToList();
    }

    void RenderCalendar()
    {
        MonthText.Text = $"{month.Month} 月";
        YearText.Text = month.Year.ToString();
        MonthGrid.Children.Clear();
        var start = month.AddDays(-(((int)month.DayOfWeek + 6) % 7)); // Monday first
        for (var i = 0; i < 42; i++) MonthGrid.Children.Add(BuildDayCell(start.AddDays(i)));
    }

    UIElement BuildDayCell(DateTime day)
    {
        var isToday = day == DateTime.Today;
        var inMonth = day.Month == month.Month;
        var box = new Border
        {
            Width = 38,
            Height = 36,
            CornerRadius = RadiusRes("DayCornerRadius"),
            Margin = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = isToday ? Res("Accent") : Brushes.Transparent,
            BorderThickness = new Thickness(1.5),
            BorderBrush = !isToday && day == selectedDay ? Res("Accent") : Brushes.Transparent,
            Cursor = Cursors.Hand,
            AllowDrop = true,
        };
        var grid = new Grid();
        grid.Children.Add(new TextBlock
        {
            Text = day.Day.ToString(),
            FontSize = 15.5,
            FontWeight = isToday ? FontWeights.Bold : FontWeights.Medium,
            Foreground = isToday ? Res("AccentText") : inMonth ? Res("Text") : Res("Faint"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        });

        // One dot per kind: each Google calendar's own colour, then 逾期 / 進行中 / 截止 / 已完成.
        var colors = MarksFor(day).Select(m => m.Color).DistinctBy(c => c.ToString()).Take(4).ToList();
        if (colors.Count > 0)
        {
            var dots = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 3),
            };
            foreach (var c in colors)
                dots.Children.Add(new Ellipse
                {
                    Width = isToday ? 6 : 5,
                    Height = isToday ? 6 : 5,
                    Margin = new Thickness(1, 0, 1, 0),
                    Fill = c,
                    Stroke = isToday ? Res("AccentText") : null,
                    StrokeThickness = isToday ? 1 : 0,
                });
            grid.Children.Add(dots);
        }
        box.Child = grid;

        // Hover preview of the day, built only when it opens.
        box.ToolTip = "";
        ToolTipService.SetInitialShowDelay(box, 250);
        ToolTipService.SetShowDuration(box, 60000);
        ToolTipService.SetPlacement(box, PlacementMode.Right);
        box.ToolTipOpening += (_, _) => box.ToolTip = BuildPreview(day, MarksFor(day));

        box.MouseEnter += (_, _) => { if (!isToday) box.Background = Res("CardHover"); };
        box.MouseLeave += (_, _) => { if (!isToday) box.Background = Brushes.Transparent; };
        box.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            selectedDay = day;
            if (!inMonth) month = new DateTime(day.Year, day.Month, 1);
            Render();
        };
        box.DragOver += (_, e) => e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        box.Drop += (_, e) =>
        {
            if (TaskFrom(e) is not TodoTask task) return;
            task.DueDate = day;
            Hub.Commit(ChangeSource.Tasks);
            ShowHint($"「{task.Title}」截止日改為 {day:M月d日}");
        };
        return box;
    }

    static UIElement BuildPreview(DateTime day, List<DayMark> marks)
    {
        var rel = (day - DateTime.Today).Days switch { 0 => " · 今天", 1 => " · 明天", -1 => " · 昨天", _ => "" };
        var panel = new StackPanel { MinWidth = 180, MaxWidth = 300 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{day:M月d日} 週{Weekdays[(int)day.DayOfWeek]}{rel}",
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 6),
        });
        if (marks.Count == 0)
            panel.Children.Add(new TextBlock { Text = "沒有安排", Foreground = Res("Faint") });
        foreach (var m in marks.Take(8))
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var bar = new Border
            {
                Width = 3,
                Height = 14,
                CornerRadius = new CornerRadius(1.5),
                Background = m.Color,
                Margin = new Thickness(0, 2, 8, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            var meta = new TextBlock
            {
                Text = m.Time.Length > 0 ? m.Time : m.Kind,
                FontSize = 12,
                Foreground = m.Time.Length > 0 ? Res("Subtle") : m.Color,
                FontWeight = m.Time.Length > 0 ? FontWeights.Normal : FontWeights.SemiBold,
                Margin = new Thickness(0, 1, 8, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            if (m.Time.Length > 0) meta.FontFamily = (FontFamily)Application.Current.Resources["MonoFont"];
            DockPanel.SetDock(bar, Dock.Left);
            DockPanel.SetDock(meta, Dock.Left);
            row.Children.Add(bar);
            row.Children.Add(meta);
            row.Children.Add(new TextBlock
            {
                Text = m.Title,
                TextWrapping = TextWrapping.Wrap,
                Foreground = m.Kind == "已完成" ? Res("Faint") : Res("Text"),
                TextDecorations = m.Kind == "已完成" ? TextDecorations.Strikethrough : null,
            });
            panel.Children.Add(row);
        }
        if (marks.Count > 8)
            panel.Children.Add(new TextBlock { Text = $"還有 {marks.Count - 8} 項", Foreground = Res("Faint"), Margin = new Thickness(11, 2, 0, 0) });
        return panel;
    }

    void CalendarWheel(object sender, MouseWheelEventArgs e)
    {
        month = month.AddMonths(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
        Render();
        Motion.Slide(MonthGrid, 0, e.Delta > 0 ? -16 : 16);
        _ = GoogleCalendarService.EnsureRangeAsync(month.AddDays(-7), month.AddMonths(1).AddDays(14));
    }

    void MonthTitleClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        GoToToday();
    }

    #endregion

    #region 當天標題與行程

    void RenderDay()
    {
        var label = (selectedDay - DateTime.Today).Days switch
        {
            0 => "今天",
            1 => "明天",
            -1 => "昨天",
            _ => "週" + Weekdays[(int)selectedDay.DayOfWeek],
        };
        DayTitle.Text = $"{selectedDay:M月d日} · {label}";

        EventsPanel.Children.Clear();
        EventsScroll.ScrollToHorizontalOffset(0);
        var events = Hub.EventsOn(selectedDay).ToList();
        if (events.Count == 0)
        {
            EventsPanel.Children.Add(new TextBlock
            {
                Text = GoogleCalendarService.IsConnected ? "這天沒有行程" : "連結 Google 日曆後，這裡會顯示當天的行程",
                FontSize = 13,
                Foreground = Res("Faint"),
                Margin = new Thickness(2, 0, 0, 0),
            });
            return;
        }
        foreach (var ev in events) EventsPanel.Children.Add(BuildEventChip(ev));
    }

    UIElement BuildEventChip(GoogleEvent ev)
    {
        var color = Palette.Event(ev);

        var time = ev.IsAllDay ? "全天" : $"{ev.Start:HH:mm}-{ev.End:HH:mm}";
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Border { Width = 3.5, Height = 20, CornerRadius = new CornerRadius(2), Background = color, Margin = new Thickness(0, 0, 12, 0) });
        row.Children.Add(new TextBlock { Text = time, FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], FontSize = 14.5, Foreground = Res("Subtle"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        row.Children.Add(new TextBlock { Text = ev.Title, FontSize = 15, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis });
        var place = EventActions.Place(ev);
        if (place.Length > 0)
            row.Children.Add(new TextBlock { Text = place, FontSize = 13, Foreground = Res("Subtle"), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0, 0, 0) });
        if (ev.MeetingUrl.Length > 0)
        {
            var join = new Button { Content = "加入會議", FontSize = 12, Padding = new Thickness(8, 0, 8, 0), MinHeight = 22, Margin = new Thickness(12, -3, -6, -3), VerticalAlignment = VerticalAlignment.Center, ToolTip = ev.MeetingUrl };
            join.Click += (_, _) => EventActions.OpenUrl(ev.MeetingUrl);
            row.Children.Add(join);
        }

        var chip = new Border
        {
            Child = row,
            CornerRadius = RadiusRes("ControlCornerRadius"),
            Background = Res("CardBrush"),
            BorderBrush = Res("CardBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 16, 9),
            Margin = new Thickness(0, 0, 10, 0),
            ToolTip = string.Join("\n", new[] { $"{time} {ev.Title}", place, ev.Description }.Where(x => !string.IsNullOrWhiteSpace(x))),
            ContextMenu = EventActions.Menu(ev, new ContextMenu()),
        };
        if (ev.HtmlLink.Length > 0)
        {
            chip.Cursor = Cursors.Hand;
            chip.MouseLeftButtonUp += (_, _) => EventActions.OpenUrl(ev.HtmlLink);
        }
        return chip;
    }

    void EventsWheel(object sender, MouseWheelEventArgs e)
    {
        if (EventsScroll.ScrollableWidth <= 0) return;
        Motion.Wheel(EventsScroll, e.Delta, horizontal: true);
        e.Handled = true;
    }

    // 桌面層和首頁共用
    internal static (string Text, string Dot, string Tip) GoogleState()
    {
        string text, dot, tip;
        if (!GoogleCalendarService.IsConnected) (text, dot, tip) = ("連結 Google 日曆", "Faint", "開啟設定連結 Google 帳號");
        else if (GoogleCalendarService.IsSyncing) (text, dot, tip) = ("同步中…", "Accent", "正在與 Google 日曆同步");
        else if (GoogleCalendarService.NeedsReconnect) (text, dot, tip) = ("重新連結 Google", "Error", "Google 登入已失效，點一下重新授權");
        else if (GoogleCalendarService.LastError != "") (text, dot, tip) = ("同步失敗", "Error", GoogleCalendarService.LastError + "\n點一下重試");
        else (text, dot, tip) = ("已同步 Google 日曆", "Blue",
            Settings.Current.GoogleLastSyncAt is DateTime at ? $"上次同步 {at:M/d HH:mm}，點一下立即同步" : "點一下立即同步");
        return (text, dot, tip);
    }

    void RenderGooglePill()
    {
        var (text, dot, tip) = GoogleState();
        GoogleText.Text = text;
        GoogleText.Foreground = GoogleCalendarService.IsConnected ? Res("GooglePillText") : Res("Subtle");
        GoogleDot.Fill = Res(dot);
        GooglePill.ToolTip = tip;
    }

    void GooglePillClick(object sender, RoutedEventArgs e) => PressGoogle(GooglePill, (text, error) => ShowHint(text, error: error));

    internal static async void PressGoogle(Button pill, Action<string, bool> say)
    {
        if (!GoogleCalendarService.IsConnected) { SettingsWindow.Open(); return; }
        if (GoogleCalendarService.IsSyncing) return;
        if (GoogleCalendarService.NeedsReconnect)
        {
            pill.IsEnabled = false; // 等瀏覽器授權時不要再開一次
            say("已開啟瀏覽器，請完成 Google 授權…", false);
            var (ok, message) = await GoogleCalendarService.ConnectAsync();
            pill.IsEnabled = true;
            say(message, !ok);
            return;
        }
        await GoogleCalendarService.SyncAllAsync();
    }

    #endregion
}

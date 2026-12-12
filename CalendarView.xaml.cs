using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskHub;

public partial class CalendarView : UserControl
{
    const double LaneHeight = 19;
    const double ItemHeight = 21;
    const double DayHeaderHeight = 22;

    DateTime anchor = DateTime.Today;
    Popup? overflowPopup;

    public CalendarView()
    {
        InitializeComponent();
        Hub.Changed += Render;
        GoogleCalendarService.StateChanged += UpdateSyncButton;
        Render();
        UpdateSyncButton();
    }

    // First day and number of cells for a week view, or for a fixed six-week month grid.
    public static (DateTime Start, int Count) Range(DateTime anchor, bool month, DayOfWeek firstDay)
    {
        var from = month ? new DateTime(anchor.Year, anchor.Month, 1) : anchor.Date;
        var start = from.AddDays(-(((int)from.DayOfWeek - (int)firstDay + 7) % 7));
        return (start, month ? 42 : 7);
    }

    public void GoToday()
    {
        anchor = DateTime.Today;
        Render();
    }

    void OnAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout();
        Render();
    }

    void UpdateResponsiveLayout()
    {
        var month = Settings.Current.MonthView;
        var w = GridScroll.ActualWidth;
        var h = GridScroll.ActualHeight;

        RangeText.Visibility = w > 0 && w < 380 ? Visibility.Collapsed : Visibility.Visible;

        if (h <= 0) return;
        double minTotalHeight = month ? 6 * 56 : 92;
        if (h >= minTotalHeight)
        {
            WeeksGrid.Height = h;
            GridScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }
        else
        {
            WeeksGrid.Height = double.NaN;
            GridScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
    }

    void Render()
    {
        var month = Settings.Current.MonthView;
        var firstDay = Settings.Current.FirstDayMode switch
        {
            1 => DayOfWeek.Monday,
            2 => DayOfWeek.Sunday,
            _ => CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek,
        };
        var (start, count) = Range(anchor, month, firstDay);

        MonthTitle.Text = $"{anchor:yyyy年 M月}";
        if (month)
        {
            RangeText.Text = "月曆總覽";
        }
        else
        {
            var weekNum = CultureInfo.CurrentCulture.Calendar.GetWeekOfYear(
                start, CalendarWeekRule.FirstFourDayWeek, firstDay);
            RangeText.Text = $"第 {weekNum} 週 · {start:M/d}–{start.AddDays(6):M/d}";
        }

        UpdateResponsiveLayout();

        StyleModeButton(WeekBtn, !month);
        StyleModeButton(MonthBtn, month);

        Names.Children.Clear();
        for (var i = 0; i < 7; i++)
        {
            var dow = start.AddDays(i).DayOfWeek;
            var name = new TextBlock
            {
                Text = "日一二三四五六"[(int)dow].ToString(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            Names.Children.Add(name);
        }

        var taskIds = Hub.Tasks.Select(t => t.Id).ToHashSet();
        var showGoogle = Settings.Current.GoogleShowEvents;
        var gEvents = showGoogle
            ? Hub.GoogleEvents.Where(e => string.IsNullOrEmpty(e.DeskHubTaskId) || !taskIds.Contains(e.DeskHubTaskId)).ToList()
            : [];

        var multiDayEvents = gEvents.Where(IsMultiDay).ToList();
        var singleDayEvents = gEvents.Where(e => !IsMultiDay(e)).ToList();

        var weekCount = count / 7;
        var availH = GridScroll.ActualHeight > 0 ? GridScroll.ActualHeight : (month ? 360 : 120);
        var minWeekH = month ? 56.0 : 92.0;
        var weekHeight = Math.Max(minWeekH, availH / weekCount);

        WeeksGrid.Children.Clear();
        WeeksGrid.RowDefinitions.Clear();
        for (var w = 0; w < weekCount; w++)
        {
            WeeksGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var weekStart = start.AddDays(w * 7);
            var row = BuildWeekRow(weekStart, month, weekHeight, multiDayEvents, singleDayEvents);
            Grid.SetRow(row, w);
            WeeksGrid.Children.Add(row);
        }

        UpdateSyncButton();

        if (showGoogle && GoogleCalendarService.IsConnected)
            _ = GoogleCalendarService.EnsureRangeAsync(start, start.AddDays(count - 1));
    }

    static bool IsMultiDay(GoogleEvent ev)
    {
        if (ev.IsAllDay) return (ev.End.Date - ev.Start.Date).TotalDays > 1;
        var endDate = ev.End > ev.Start && ev.End.TimeOfDay == TimeSpan.Zero ? ev.End.Date.AddDays(-1) : ev.End.Date;
        return endDate > ev.Start.Date;
    }

    static (DateTime StartDate, DateTime EndDate) EventDateBounds(GoogleEvent ev)
    {
        if (ev.IsAllDay)
            return (ev.Start.Date, ev.End.Date > ev.Start.Date ? ev.End.Date.AddDays(-1) : ev.Start.Date);
        var endDate = ev.End > ev.Start && ev.End.TimeOfDay == TimeSpan.Zero ? ev.End.Date.AddDays(-1) : ev.End.Date;
        return (ev.Start.Date, endDate < ev.Start.Date ? ev.Start.Date : endDate);
    }

    record SpanPlacement(GoogleEvent Event, int ColStart, int ColSpan, int Lane, bool ContLeft, bool ContRight);

    static List<SpanPlacement> PackWeekEvents(DateTime weekStart, List<GoogleEvent> multiDayEvents, out int laneCount)
    {
        var weekEnd = weekStart.AddDays(6);
        var active = new List<(GoogleEvent Ev, int ColStart, int ColEnd, bool ContLeft, bool ContRight)>();

        foreach (var ev in multiDayEvents)
        {
            var (s, e) = EventDateBounds(ev);
            if (e < weekStart || s > weekEnd) continue;
            var cs = s <= weekStart ? 0 : (int)(s - weekStart).TotalDays;
            var ce = e >= weekEnd ? 6 : (int)(e - weekStart).TotalDays;
            active.Add((ev, cs, ce, (s < weekStart), (e > weekEnd)));
        }

        active = active.OrderBy(a => a.ColStart).ThenByDescending(a => a.ColEnd - a.ColStart).ToList();

        var laneOccupied = new List<bool[]>();
        var placements = new List<SpanPlacement>();

        foreach (var item in active)
        {
            int chosenLane = -1;
            for (int l = 0; l < laneOccupied.Count; l++)
            {
                bool free = true;
                for (int c = item.ColStart; c <= item.ColEnd; c++)
                {
                    if (laneOccupied[l][c]) { free = false; break; }
                }
                if (free) { chosenLane = l; break; }
            }
            if (chosenLane < 0)
            {
                chosenLane = laneOccupied.Count;
                laneOccupied.Add(new bool[7]);
            }
            for (int c = item.ColStart; c <= item.ColEnd; c++)
                laneOccupied[chosenLane][c] = true;

            placements.Add(new SpanPlacement(
                item.Ev, item.ColStart, item.ColEnd - item.ColStart + 1,
                chosenLane, item.ContLeft, item.ContRight));
        }

        laneCount = laneOccupied.Count;
        return placements;
    }

    Grid BuildWeekRow(
        DateTime weekStart, bool month, double weekHeight,
        List<GoogleEvent> multiDayEvents, List<GoogleEvent> singleDayEvents)
    {
        var weekGrid = new Grid { MinHeight = month ? 56 : 92 };
        for (int c = 0; c < 7; c++)
            weekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var spans = PackWeekEvents(weekStart, multiDayEvents, out var laneCount);
        var maxVisibleLanes = month ? Math.Min(laneCount, 2) : laneCount;
        var lanesReservedHeight = maxVisibleLanes * LaneHeight;

        var usableForItems = Math.Max(0, weekHeight - DayHeaderHeight - lanesReservedHeight - 10);
        var maxSingleItems = Math.Max(1, (int)Math.Floor(usableForItems / ItemHeight));

        // 1. 七天底層背景格子 + 單日項目
        for (int c = 0; c < 7; c++)
        {
            var day = weekStart.AddDays(c);
            var cell = BuildDayCell(day, month, lanesReservedHeight, maxSingleItems, multiDayEvents, singleDayEvents);
            Grid.SetColumn(cell, c);
            weekGrid.Children.Add(cell);
        }

        // 2. 跨天連貫色條軌道層
        foreach (var sp in spans.Where(s => s.Lane < maxVisibleLanes))
        {
            var bar = BuildSpanBar(sp, weekStart.AddDays(sp.ColStart));
            Grid.SetColumn(bar, sp.ColStart);
            Grid.SetColumnSpan(bar, sp.ColSpan);
            bar.VerticalAlignment = VerticalAlignment.Top;
            bar.Margin = new Thickness(
                sp.ContLeft ? 1.5 : 5,
                DayHeaderHeight + sp.Lane * LaneHeight + 2,
                sp.ContRight ? 1.5 : 5,
                0);
            weekGrid.Children.Add(bar);
        }

        return weekGrid;
    }

    Border BuildDayCell(
        DateTime day, bool month, double lanesReservedHeight, int maxSingleItems,
        List<GoogleEvent> multiDayEvents, List<GoogleEvent> singleDayEvents)
    {
        var isToday = day == DateTime.Today;
        var outOfMonth = month && day.Month != anchor.Month;

        var root = new StackPanel();

        // 日期數字徽章
        var dayText = new TextBlock
        {
            Text = day.Day.ToString(),
            FontSize = 11,
            FontWeight = isToday ? FontWeights.Bold : FontWeights.Medium,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dayText.SetResourceReference(TextBlock.ForegroundProperty, isToday ? "AccentText" : "Text");

        var dayBadge = new Border
        {
            MinWidth = 18,
            Height = 18,
            Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 2),
            Opacity = outOfMonth ? 0.38 : 1,
            Child = dayText,
        };
        dayBadge.SetResourceReference(Border.CornerRadiusProperty, "CheckCornerRadius");
        if (isToday) dayBadge.SetResourceReference(Border.BackgroundProperty, "Accent");
        root.Children.Add(dayBadge);

        // 預留跨天連貫橫幅空間
        if (lanesReservedHeight > 0)
            root.Children.Add(new Border { Height = lanesReservedHeight });

        // 收集該日單日項目（待辦 + 單日 Google 行程）
        var dayTasks = Hub.Tasks.Where(t => t.DueDate?.Date == day).ToList();
        var dayEvents = singleDayEvents.Where(e => e.OccursOn(day)).ToList();
        var totalSingle = dayTasks.Count + dayEvents.Count;

        // 建構單日項目 UI 元素清單（不超過顯示上限）
        var entries = new List<FrameworkElement>(totalSingle);
        foreach (var task in dayTasks) entries.Add(BuildTaskButton(task));
        foreach (var ev in dayEvents) entries.Add(BuildEventButton(ev, day));

        if (entries.Count <= maxSingleItems)
        {
            foreach (var el in entries) root.Children.Add(el);
        }
        else
        {
            var showCount = Math.Max(0, maxSingleItems - 1);
            for (int i = 0; i < showCount; i++)
                root.Children.Add(entries[i]);

            var hiddenCount = entries.Count - showCount;
            var moreBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = $"+{hiddenCount} 更多",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                },
                MinHeight = 0,
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(0, 1.5, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = $"檢視 {day:M/d} 全部 {totalSingle} 項安排",
            };
            moreBtn.SetResourceReference(Button.BackgroundProperty, "PillContainer");
            moreBtn.SetResourceReference(Button.ForegroundProperty, "Accent");
            moreBtn.SetResourceReference(Button.BorderBrushProperty, "OutlineVariant");
            ApplyCompactRadius(moreBtn);
            var dayMulti = multiDayEvents.Where(e => e.OccursOn(day)).ToList();
            moreBtn.Click += (_, _) => ShowDayOverflowPopup(moreBtn, day, dayMulti, dayTasks, dayEvents);
            root.Children.Add(moreBtn);
        }

        var cell = new Border
        {
            Margin = new Thickness(1.5),
            Padding = new Thickness(4, 3, 4, 3),
            ToolTip = "雙擊可新增該日待辦；拖曳待辦卡片至此可設定到期日",
            AllowDrop = true,
            Child = root,
        };
        cell.SetResourceReference(Border.CornerRadiusProperty, "ControlCornerRadius");
        cell.SetResourceReference(Border.BorderThicknessProperty, "ControlBorderThickness");
        cell.SetResourceReference(Border.BackgroundProperty, isToday ? "AccentSoft" : outOfMonth ? "ColumnBrush" : "CardBrush");
        cell.SetResourceReference(Border.BorderBrushProperty, isToday ? "Accent" : "CardBorder");
        if (outOfMonth) cell.Opacity = 0.6;

        cell.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            var dialog = new AddDialog(day);
            if (dialog.ShowDialog() != true) return;
            Hub.Tasks.Add(dialog.Result);
            Hub.Commit();
        };

        cell.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(TodoView.DragFormat))
                cell.SetResourceReference(Border.BorderBrushProperty, "Accent");
        };
        cell.DragLeave += (_, _) =>
        {
            cell.SetResourceReference(Border.BorderBrushProperty, isToday ? "Accent" : "CardBorder");
        };
        cell.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(TodoView.DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
        cell.Drop += (_, e) =>
        {
            cell.SetResourceReference(Border.BorderBrushProperty, isToday ? "Accent" : "CardBorder");
            if (!e.Data.GetDataPresent(TodoView.DragFormat) || Hub.Dragged is not TodoTask task) return;
            task.DueDate = day;
            Hub.Commit();
        };
        return cell;
    }

    Button BuildSpanBar(SpanPlacement sp, DateTime dayForCopy)
    {
        var ev = sp.Event;
        var hasColor = !string.IsNullOrEmpty(ev.ColorHex) && TryParseColor(ev.ColorHex, out var baseColor);

        var leftBar = new Border
        {
            Width = sp.ContLeft ? 0 : 3,
            CornerRadius = new CornerRadius(2, 0, 0, 2),
        };
        if (hasColor) leftBar.Background = new SolidColorBrush(baseColor);
        else leftBar.SetResourceReference(Border.BackgroundProperty, "Accent");

        var titleText = new TextBlock
        {
            Text = sp.ContLeft ? $"↳ {ev.Title}" : ev.Title,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 5, 0),
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "Text");

        var inner = new DockPanel();
        if (!sp.ContLeft)
        {
            DockPanel.SetDock(leftBar, Dock.Left);
            inner.Children.Add(leftBar);
        }
        inner.Children.Add(titleText);

        var rLeft = sp.ContLeft ? 0 : 4;
        var rRight = sp.ContRight ? 0 : 4;
        var pillRadius = new CornerRadius(rLeft, rRight, rRight, rLeft);

        var bar = new Button
        {
            Height = LaneHeight - 2,
            MinHeight = 0,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = inner,
            BorderThickness = new Thickness(sp.ContLeft ? 0 : 1, 1, sp.ContRight ? 0 : 1, 1),
            ToolTip = string.IsNullOrWhiteSpace(ev.Description)
                ? $"Google 跨天行程 · {ev.Title}"
                : $"Google 跨天行程 · {ev.Title}\n{ev.Description}",
        };
        bar.Resources[typeof(Border)] = new Style(typeof(Border))
        {
            Setters = { new Setter(Border.CornerRadiusProperty, pillRadius) }
        };

        if (hasColor)
        {
            bar.Background = new SolidColorBrush(Color.FromArgb(0x33, baseColor.R, baseColor.G, baseColor.B));
            bar.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, baseColor.R, baseColor.G, baseColor.B));
        }
        else
        {
            bar.SetResourceReference(Button.BackgroundProperty, "AccentSoft");
            bar.SetResourceReference(Button.BorderBrushProperty, "Accent");
        }

        AttachEventMenu(bar, ev, dayForCopy);
        return bar;
    }

    Button BuildTaskButton(TodoTask task)
    {
        var isSelected = task == Hub.Selected;
        var item = new Button
        {
            Content = new TextBlock
            {
                Text = task.Title,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextDecorations = task.IsDone ? TextDecorations.Strikethrough : null,
                Opacity = task.IsDone ? 0.55 : 1,
            },
            ToolTip = task.Title,
            FontSize = 10.5,
            MinHeight = 0,
            Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(0, 1.5, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        if (isSelected) item.SetResourceReference(Button.BorderBrushProperty, "Accent");
        ApplyCompactRadius(item);
        item.Click += (_, _) => Hub.Select(task);
        return item;
    }

    Button BuildEventButton(GoogleEvent ev, DateTime day)
    {
        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrEmpty(ev.ColorHex) && TryParseColor(ev.ColorHex, out var evColor))
            dot.Fill = new SolidColorBrush(evColor);
        else
            dot.SetResourceReference(Shape.FillProperty, "Accent");

        var labelText = ev.IsAllDay ? ev.Title : $"{ev.TimeLabel} {ev.Title}";
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(new TextBlock
        {
            Text = labelText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var evBtn = new Button
        {
            Content = row,
            ToolTip = string.IsNullOrWhiteSpace(ev.Description)
                ? $"Google 日曆 · {labelText}"
                : $"Google 日曆 · {labelText}\n{ev.Description}",
            FontSize = 10,
            MinHeight = 0,
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(0, 1.5, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        evBtn.SetResourceReference(Button.BackgroundProperty, "AccentSoft");
        evBtn.SetResourceReference(Button.BorderBrushProperty, "OutlineVariant");
        ApplyCompactRadius(evBtn);
        AttachEventMenu(evBtn, ev, day);
        return evBtn;
    }

    static void ApplyCompactRadius(Button btn, double maxRadius = 7)
    {
        var baseRadius = Application.Current?.Resources["ControlCornerRadius"] is CornerRadius cr ? cr.TopLeft : 6;
        var r = Math.Min(baseRadius, maxRadius);
        btn.Resources[typeof(Border)] = new Style(typeof(Border))
        {
            Setters = { new Setter(Border.CornerRadiusProperty, new CornerRadius(r)) }
        };
    }

    static void AttachEventMenu(Button btn, GoogleEvent ev, DateTime day)
    {
        var menu = new ContextMenu();
        if (!string.IsNullOrEmpty(ev.HtmlLink))
        {
            var openItem = new MenuItem { Header = "在 Google 日曆開啟" };
            openItem.Click += (_, _) => Process.Start(new ProcessStartInfo(ev.HtmlLink) { UseShellExecute = true });
            menu.Items.Add(openItem);
        }
        var toTodoItem = new MenuItem { Header = "複製為 DeskHub 待辦" };
        toTodoItem.Click += (_, _) =>
        {
            Hub.Tasks.Add(new TodoTask
            {
                Title = ev.Title,
                DueDate = day,
                Note = ev.IsAllDay ? ev.Description : $"時段：{ev.Start:HH:mm}–{ev.End:HH:mm}\n{ev.Description}".Trim(),
            });
            Hub.Commit();
        };
        menu.Items.Add(toTodoItem);
        btn.ContextMenu = menu;
        btn.Click += (_, _) => { menu.PlacementTarget = btn; menu.IsOpen = true; };
    }

    void ShowDayOverflowPopup(
        UIElement target, DateTime day,
        List<GoogleEvent> multiDay, List<TodoTask> tasks, List<GoogleEvent> singleEvents)
    {
        overflowPopup?.IsOpen = false;

        var listPanel = new StackPanel { MinWidth = 220, MaxWidth = 280 };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var addQuickBtn = new Button
        {
            Content = "+ 新增待辦",
            FontSize = 10.5,
            MinHeight = 0,
            Padding = new Thickness(7, 2, 7, 2),
        };
        addQuickBtn.Click += (_, _) =>
        {
            if (overflowPopup != null) overflowPopup.IsOpen = false;
            var dialog = new AddDialog(day);
            if (dialog.ShowDialog() != true) return;
            Hub.Tasks.Add(dialog.Result);
            Hub.Commit();
        };
        DockPanel.SetDock(addQuickBtn, Dock.Right);
        header.Children.Add(addQuickBtn);
        header.Children.Add(new TextBlock
        {
            Text = $"{day:M月d日 (ddd)}",
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        listPanel.Children.Add(header);

        foreach (var ev in multiDay)
            listPanel.Children.Add(BuildEventButton(ev, day));
        foreach (var task in tasks)
        {
            var b = BuildTaskButton(task);
            b.Click += (_, _) => { if (overflowPopup != null) overflowPopup.IsOpen = false; };
            listPanel.Children.Add(b);
        }
        foreach (var ev in singleEvents)
            listPanel.Children.Add(BuildEventButton(ev, day));

        var card = new Border
        {
            Padding = new Thickness(10, 8, 10, 10),
            Child = new ScrollViewer
            {
                MaxHeight = 260,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listPanel,
            },
        };
        card.SetResourceReference(Border.BackgroundProperty, "DialogCard");
        card.SetResourceReference(Border.BorderBrushProperty, "OutlineVariant");
        card.SetResourceReference(Border.BorderThicknessProperty, "CardBorderThickness");
        card.SetResourceReference(Border.CornerRadiusProperty, "CardCornerRadius");
        card.SetResourceReference(Border.EffectProperty, "CardShadow");

        overflowPopup = new Popup
        {
            PlacementTarget = target,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = card,
        };
        overflowPopup.IsOpen = true;
    }

    static void StyleModeButton(Button btn, bool active)
    {
        if (active)
            btn.SetResourceReference(Button.BackgroundProperty, "SurfaceLowest");
        else
            btn.Background = Brushes.Transparent;

        btn.SetResourceReference(Button.ForegroundProperty, active ? "Accent" : "Subtle");
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    void SetMonth(bool month)
    {
        if (Settings.Current.MonthView == month) return;
        Settings.Current.MonthView = month;
        Settings.Current.Save();
        Render();
    }

    void WeekClick(object sender, RoutedEventArgs e) => SetMonth(false);
    void MonthClick(object sender, RoutedEventArgs e) => SetMonth(true);

    void Shift(int direction)
    {
        anchor = Settings.Current.MonthView ? anchor.AddMonths(direction) : anchor.AddDays(7 * direction);
        Render();
    }

    void PreviousClick(object sender, RoutedEventArgs e) => Shift(-1);
    void NextClick(object sender, RoutedEventArgs e) => Shift(1);
    void TodayClick(object sender, RoutedEventArgs e) => GoToday();

    void UpdateSyncButton()
    {
        if (SyncBtn == null) return;
        SyncBtn.IsEnabled = !GoogleCalendarService.IsSyncing;
        if (!GoogleCalendarService.IsConnected)
        {
            SyncBtn.ToolTip = "尚未連結 Google 日曆（點擊前往設定）";
            SyncIcon.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "Subtle");
        }
        else if (GoogleCalendarService.IsSyncing)
        {
            SyncBtn.ToolTip = "正在同步 Google 日曆...";
            SyncIcon.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "Accent");
        }
        else if (!string.IsNullOrEmpty(GoogleCalendarService.LastError))
        {
            SyncBtn.ToolTip = $"同步失敗：{GoogleCalendarService.LastError}（點擊重試）";
            SyncIcon.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "Error");
        }
        else
        {
            var last = Settings.Current.GoogleLastSyncAt is DateTime t ? $"上次同步 {t:HH:mm}" : "點擊同步 Google 日曆";
            SyncBtn.ToolTip = $"Google 日曆已連結 · {last}";
            SyncIcon.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "Accent");
        }
    }

    static bool TryParseColor(string hex, out Color color)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c) { color = c; return true; }
        }
        catch { }
        color = default;
        return false;
    }

    async void SyncClick(object sender, RoutedEventArgs e)
    {
        if (!GoogleCalendarService.IsConnected)
        {
            SettingsWindow.Open(3);
            return;
        }
        await GoogleCalendarService.SyncAllAsync();
    }
}

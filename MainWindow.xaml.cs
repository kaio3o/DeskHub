using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskHub;

// The single DeskHub window: month calendar, 待辦池 / 隨手記 on the left; the day, its events, the board and the input line on the right.
public partial class MainWindow : Window
{
    internal const string DragFormat = "DeskHub.Task";
    const string Hint = "提示：! 截止日、# 類型（待處理／進行中／待辦池／記）、@ 時間建立日曆行程，打出符號會跳出選項，Tab 或 Enter 套用。";
    static readonly string[] Weekdays = ["日", "一", "二", "三", "四", "五", "六"];
    static readonly string[] ColumnNames = ["待處理", "進行中", "已完成"];
    static readonly Placement Fallback = new(40, 40, 1160, 590);

    DateTime month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    DateTime selectedDay = DateTime.Today;
    bool showNotes = true;
    int notePage;
    Point? pressAt;
    readonly DispatcherTimer noteSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    readonly DispatcherTimer hintTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly DispatcherTimer rememberTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly Border[] columns = new Border[3];
    readonly StackPanel[] columnLists = new StackPanel[3];
    readonly TextBlock[] columnCounts = new TextBlock[3];

    public MainWindow()
    {
        InitializeComponent();
        ((FrameworkElement)Root.Child).SizeChanged += (_, _) => ClipRootContent();
        InputBox.Loaded += (_, _) =>
        {
            if (InputBox.Template.FindName("PART_ContentHost", InputBox) is ScrollViewer host)
                host.ScrollChanged += (_, _) => InputMirrorShift.X = -host.HorizontalOffset;
        };
        foreach (var name in new[] { "一", "二", "三", "四", "五", "六", "日" })
        {
            var tb = new TextBlock { Text = name, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            WeekNames.Children.Add(tb);
        }
        BuildColumns();

        noteSaveTimer.Tick += (_, _) =>
        {
            noteSaveTimer.Stop();
            Hub.Save();
            SaveState.Text = Hub.Status == "" ? "已自動儲存" : "儲存失敗";
        };
        hintTimer.Tick += (_, _) => { hintTimer.Stop(); ShowHint(null); };
        rememberTimer.Tick += (_, _) => { rememberTimer.Stop(); Remember(); };
        SizeChanged += (_, _) => { if (IsLoaded && !Settings.Current.Locked) { rememberTimer.Stop(); rememberTimer.Start(); } };

        Place(Settings.Current.GetWidgetPlacement("main") is { } saved && OnScreen(saved) ? saved : Fallback);
        ApplyTheme();
        SourceInitialized += (_, _) =>
        {
            DesktopLayer.Attach(this);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle).AddHook(SnapHook);
        };
        Loaded += (_, _) => KeepInsideScreen();

        Hub.Changed += Render;
        GoogleCalendarService.StateChanged += RenderGooglePill;
        SplitOldNotes();
        Render();
        RenderNotes();
        ShowHint(null);
    }

    static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    static CornerRadius RadiusRes(string key) => (CornerRadius)Application.Current.Resources[key];

    #region 位置與鎖定

    static bool OnScreen(Placement p) =>
        p.Left > SystemParameters.VirtualScreenLeft - p.Width + 80
        && p.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
        && p.Top >= SystemParameters.VirtualScreenTop
        && p.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;

    void Place(Placement p)
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(p.Width, area.Width);
        Height = Math.Min(p.Height, area.Height);
        Left = p.Left;
        Top = Math.Min(p.Top, Math.Max(area.Top, area.Bottom - 60));
    }

    void KeepInsideScreen()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var center = new System.Drawing.Point(
            (int)Math.Round((Left + ActualWidth / 2) * dpi.DpiScaleX),
            (int)Math.Round((Top + ActualHeight / 2) * dpi.DpiScaleY));
        var wa = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;
        var minLeft = wa.Left / dpi.DpiScaleX;
        var minTop = wa.Top / dpi.DpiScaleY;
        Left = Math.Clamp(Left, minLeft, Math.Max(minLeft, wa.Right / dpi.DpiScaleX - ActualWidth));
        Top = Math.Clamp(Top, minTop, Math.Max(minTop, wa.Bottom / dpi.DpiScaleY - ActualHeight));
    }

    public void RestoreForCurrentTopology()
    {
        Place(Settings.Current.GetWidgetPlacement("main") is { } saved && OnScreen(saved) ? saved : Fallback);
        KeepInsideScreen();
    }

    public void ResetPlacement()
    {
        Settings.Current.ClearCurrentPlacements();
        Place(Fallback);
        Settings.Current.Save();
    }

    public void Remember()
    {
        if (ActualWidth == 0) return; // never shown: keep the saved placement
        Settings.Current.SetWidgetPlacement("main", new Placement(Left, Top, ActualWidth, ActualHeight));
        Settings.Current.Save();
    }

    public void ApplyTheme()
    {
        var spec = ThemeManager.Current;
        LeftPanelBorder.BorderThickness = spec.IsTransparentHud ? new Thickness(0) : new Thickness(0, 0, 1, 0);
        ApplyLock();
        Board.Children.Clear();
        BuildColumns();
        Render();
        RenderNotes();
        ShowHint(null);
    }

    public void ApplyLock()
    {
        var locked = Settings.Current.Locked;
        ResizeMode = locked ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
        Root.BorderBrush = Res(locked ? "PanelBorder" : "Accent");
        Root.BorderThickness = !locked
            ? new Thickness(1.5)
            : (Thickness)Application.Current.Resources["PanelBorderThickness"];
        Dispatcher.BeginInvoke(ClipRootContent, DispatcherPriority.Loaded); // after the theme's corner radius has applied
    }

    // ClipToBounds only clips square, so the left pane's background would poke out of rounded corners.
    void ClipRootContent()
    {
        if (Root.Child is not FrameworkElement content || content.ActualWidth == 0) return;
        var r = Math.Max(0, Root.CornerRadius.TopLeft - Root.BorderThickness.Left);
        content.Clip = new RectangleGeometry(new Rect(0, 0, content.ActualWidth, content.ActualHeight), r, r);
    }

    // Empty space and plain text reach here; controls and cards handle their own presses.
    void RootMouseDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.ClearFocus();
        if (Settings.Current.Locked || e.ButtonState != MouseButtonState.Pressed) return;
        DragMove();
        KeepInsideScreen();
        Remember();
    }

    void RootMenuOpened(object sender, RoutedEventArgs e) =>
        LockItem.Header = Settings.Current.Locked ? "解鎖位置（可拖曳與縮放）" : "鎖定位置";

    void LockClick(object sender, RoutedEventArgs e)
    {
        Settings.Current.Locked = !Settings.Current.Locked;
        if (Settings.Current.Locked) Remember();
        Settings.Current.Save();
        ApplyLock();
    }

    void ResetPlacementClick(object sender, RoutedEventArgs e) => ResetPlacement();

    // 對齊到：corners, edge centres and the middle of the current screen, 16 px in from the edge.
    void AlignClick(object sender, RoutedEventArgs e)
    {
        var parts = ((string)((MenuItem)sender).Tag).Split(',').Select(int.Parse).ToArray();
        var dpi = VisualTreeHelper.GetDpi(this);
        var center = new System.Drawing.Point(
            (int)Math.Round((Left + ActualWidth / 2) * dpi.DpiScaleX),
            (int)Math.Round((Top + ActualHeight / 2) * dpi.DpiScaleY));
        var wa = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;
        double l = wa.Left / dpi.DpiScaleX, t = wa.Top / dpi.DpiScaleY, r = wa.Right / dpi.DpiScaleX, b = wa.Bottom / dpi.DpiScaleY;
        const double Gap = 16;
        Left = parts[0] < 0 ? l + Gap : parts[0] > 0 ? r - ActualWidth - Gap : (l + r - ActualWidth) / 2;
        Top = parts[1] < 0 ? t + Gap : parts[1] > 0 ? b - ActualHeight - Gap : (t + b - ActualHeight) / 2;
        Remember();
    }

    const int WM_SIZING = 0x0214, WM_MOVING = 0x0216, WM_EXITSIZEMOVE = 0x0232;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    // While dragging or resizing, edges within reach snap to the screen edge, a 16 px margin, or the centre line.
    IntPtr SnapHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_EXITSIZEMOVE) { ShowHint(null); return IntPtr.Zero; }
        if (msg is not (WM_MOVING or WM_SIZING)) return IntPtr.Zero;

        var r = Marshal.PtrToStructure<RECT>(lParam);
        var wa = System.Windows.Forms.Screen.FromRectangle(System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)).WorkingArea;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int reach = (int)(14 * scale), gap = (int)(16 * scale);
        string? sx = null, sy = null;

        if (msg == WM_MOVING)
        {
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            r.Left = Snap(r.Left, [(wa.Left, "左緣"), (wa.Left + gap, "左側留白"), (wa.Right - w, "右緣"), (wa.Right - w - gap, "右側留白"), ((wa.Left + wa.Right - w) / 2, "水平置中")], reach, ref sx);
            r.Top = Snap(r.Top, [(wa.Top, "上緣"), (wa.Top + gap, "上方留白"), (wa.Bottom - h, "下緣"), (wa.Bottom - h - gap, "下方留白"), ((wa.Top + wa.Bottom - h) / 2, "垂直置中")], reach, ref sy);
            r.Right = r.Left + w;
            r.Bottom = r.Top + h;
        }
        else
        {
            var edge = wParam.ToInt32(); // 1 left, 2 right, 3 top, 4 top-left, 5 top-right, 6 bottom, 7 bottom-left, 8 bottom-right
            if (edge is 1 or 4 or 7) r.Left = Snap(r.Left, [(wa.Left, "左緣"), (wa.Left + gap, "左側留白")], reach, ref sx);
            if (edge is 2 or 5 or 8) r.Right = Snap(r.Right, [(wa.Right, "右緣"), (wa.Right - gap, "右側留白")], reach, ref sx);
            if (edge is 3 or 4 or 5) r.Top = Snap(r.Top, [(wa.Top, "上緣"), (wa.Top + gap, "上方留白")], reach, ref sy);
            if (edge is 6 or 7 or 8) r.Bottom = Snap(r.Bottom, [(wa.Bottom, "下緣"), (wa.Bottom - gap, "下方留白")], reach, ref sy);
        }
        Marshal.StructureToPtr(r, lParam, false);

        var aligned = string.Join("、", new[] { sx, sy }.Where(x => x != null));
        HintText.Text = aligned.Length > 0 ? $"已對齊：{aligned}" : "拖曳時靠近螢幕邊緣或中線會自動對齊";
        HintText.Foreground = Res(aligned.Length > 0 ? "Accent" : "Faint");
        handled = true;
        return 1;
    }

    static int Snap(int value, (int At, string Name)[] targets, int reach, ref string? name)
    {
        var best = targets.MinBy(t => Math.Abs(t.At - value));
        if (Math.Abs(best.At - value) > reach) return value;
        name = best.Name;
        return best.At;
    }
    void SettingsClick(object sender, RoutedEventArgs e) => SettingsWindow.Open();
    void OpenWorkspaceClick(object sender, RoutedEventArgs e) => WorkspaceWindow.Open();
    void QuitClick(object sender, RoutedEventArgs e) => ((App)Application.Current).Quit();

    #endregion

    public void GoToToday()
    {
        selectedDay = DateTime.Today;
        month = new DateTime(selectedDay.Year, selectedDay.Month, 1);
        Render();
    }

    public void ShowDay(DateTime day)
    {
        selectedDay = day.Date;
        month = new DateTime(day.Year, day.Month, 1);
        Render();
    }

    void Render()
    {
        RenderCalendar();
        RenderDay();
        RenderBoard();
        RenderBacklog();
        RenderGooglePill();
        if (!hintTimer.IsEnabled) ShowHint(null);
    }

    #region 月曆

    // One mark per thing on a day; the colour says what kind of thing it is.
    record DayMark(Brush Color, string Kind, string Time, string Title, int Order);

    static List<DayMark> MarksFor(DateTime day)
    {
        var marks = new List<DayMark>();
        foreach (var ev in Hub.GoogleEvents.Where(e => e.DeskHubTaskId == null && e.OccursOn(day)).OrderBy(e => !e.IsAllDay).ThenBy(e => e.Start))
            marks.Add(new DayMark(Palette.Event(ev), "行程", ev.IsAllDay ? "全天" : $"{ev.Start:HH:mm}-{ev.End:HH:mm}", ev.Title, 0));
        foreach (var t in Hub.Tasks.Where(t => t.DueDate?.Date == day))
        {
            var (color, kind, order) = t.IsDone ? ("Green", "已完成", 4)
                : t.IsOverdue ? ("Error", "逾期", 1)
                : !t.InBacklog && t.Column == 1 ? ("Accent", "進行中", 2)
                : ("Yellow", t.InBacklog ? "待辦池" : "截止", 3);
            marks.Add(new DayMark(Res(color), kind, "", t.Title, order));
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
            Hub.Commit();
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
        var events = Hub.GoogleEvents
            .Where(e => e.DeskHubTaskId == null && e.OccursOn(selectedDay))
            .OrderBy(e => !e.IsAllDay).ThenBy(e => e.Start)
            .ToList();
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

        var chip = new Border
        {
            Child = row,
            CornerRadius = RadiusRes("ControlCornerRadius"),
            Background = Res("CardBrush"),
            BorderBrush = Res("CardBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 16, 9),
            Margin = new Thickness(0, 0, 10, 0),
            ToolTip = string.IsNullOrWhiteSpace(ev.Description) ? $"{time} {ev.Title}" : $"{time} {ev.Title}\n{ev.Description}",
        };
        if (ev.HtmlLink.Length > 0)
        {
            chip.Cursor = Cursors.Hand;
            chip.MouseLeftButtonUp += (_, _) => Process.Start(new ProcessStartInfo(ev.HtmlLink) { UseShellExecute = true });
        }
        return chip;
    }

    void EventsWheel(object sender, MouseWheelEventArgs e)
    {
        if (EventsScroll.ScrollableWidth <= 0) return;
        Motion.Wheel(EventsScroll, e.Delta, horizontal: true);
        e.Handled = true;
    }

    void RenderGooglePill()
    {
        string text, dot, tip;
        if (!GoogleCalendarService.IsConnected) (text, dot, tip) = ("連結 Google 日曆", "Faint", "開啟設定連結 Google 帳號");
        else if (GoogleCalendarService.IsSyncing) (text, dot, tip) = ("同步中…", "Accent", "正在與 Google 日曆同步");
        else if (GoogleCalendarService.LastError != "") (text, dot, tip) = ("同步失敗", "Error", GoogleCalendarService.LastError + "\n點一下重試");
        else (text, dot, tip) = ("已同步 Google 日曆", "Blue",
            Settings.Current.GoogleLastSyncAt is DateTime at ? $"上次同步 {at:M/d HH:mm}，點一下立即同步" : "點一下立即同步");
        GoogleText.Text = text;
        GoogleText.Foreground = GoogleCalendarService.IsConnected ? Res("GooglePillText") : Res("Subtle");
        GoogleDot.Fill = Res(dot);
        GooglePill.ToolTip = tip;
    }

    async void GooglePillClick(object sender, RoutedEventArgs e)
    {
        if (!GoogleCalendarService.IsConnected) { SettingsWindow.Open(); return; }
        if (GoogleCalendarService.IsSyncing) return;
        await GoogleCalendarService.SyncAllAsync();
    }

    #endregion

    #region 看板

    void BuildColumns()
    {
        for (var c = 0; c < 3; c++)
        {
            var col = c;
            var name = new TextBlock
            {
                Text = ColumnNames[c],
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = c == 1 ? Res("Accent") : c == 2 ? Res("Subtle") : Res("Text"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            columnCounts[c] = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = c == 1 ? Res("Accent") : Res("Subtle"),
            };
            var badge = new Border
            {
                Child = columnCounts[c],
                CornerRadius = RadiusRes("ControlCornerRadius"),
                Padding = new Thickness(8, 1, 8, 1),
                Background = c == 1 ? Res("AccentSoft") : Res("BadgeMutedBg"),
            };
            var header = new DockPanel { Margin = new Thickness(4, 2, 2, 12) };
            DockPanel.SetDock(badge, Dock.Right);
            header.Children.Add(badge);
            header.Children.Add(name);
            DockPanel.SetDock(header, Dock.Top);

            columnLists[c] = new StackPanel();
            var panel = new DockPanel();
            panel.Children.Add(header);
            var columnScroll = new ScrollViewer { Content = columnLists[c], VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Motion.SetSmoothWheel(columnScroll, true);
            panel.Children.Add(columnScroll);

            var border = new Border
            {
                Child = panel,
                CornerRadius = RadiusRes("ColumnCornerRadius"),
                Background = Res("ColumnBrush"),
                BorderBrush = Res("ColumnBorder"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 12, 10, 4),
                Margin = new Thickness(c == 0 ? 0 : 7, 0, c == 2 ? 0 : 7, 0),
                AllowDrop = true,
            };
            border.DragOver += (_, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
                border.BorderBrush = Res("Accent");
                e.Handled = true;
            };
            border.DragLeave += (_, _) => border.BorderBrush = Res("ColumnBorder");
            border.Drop += (_, e) =>
            {
                border.BorderBrush = Res("ColumnBorder");
                if (TaskFrom(e) is not TodoTask task) return;
                task.InBacklog = false;
                task.SetColumn(col);
                Hub.Commit();
            };
            Grid.SetColumn(border, c);
            columns[c] = border;
            Board.Children.Add(border);
        }
    }

    // 已完成 shows what was finished today; older ones stay in todo.json.
    static IEnumerable<TodoTask> ColumnTasks(int c) => c switch
    {
        2 => Hub.Tasks.Where(t => !t.InBacklog && t.IsDone && t.CompletedAt?.Date == DateTime.Today).OrderByDescending(t => t.CompletedAt),
        _ => Hub.Tasks.Where(t => !t.InBacklog && t.Column == c).OrderBy(t => t.DueDate ?? DateTime.MaxValue),
    };

    void RenderBoard()
    {
        for (var c = 0; c < 3; c++)
        {
            var tasks = ColumnTasks(c).ToList();
            columnCounts[c].Text = tasks.Count.ToString();
            columnLists[c].Children.Clear();
            foreach (var t in tasks) columnLists[c].Children.Add(BuildCard(t));
            if (tasks.Count == 0)
                columnLists[c].Children.Add(new TextBlock
                {
                    Text = c == 2 ? "今天還沒完成任何項目" : "拖曳卡片到這裡",
                    Foreground = Res("Faint"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 24, 0, 0),
                });
        }
    }

    UIElement BuildCard(TodoTask task)
    {
        var card = new Border
        {
            CornerRadius = RadiusRes("CardCornerRadius"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 2, 10),
            Cursor = Cursors.Hand,
        };
        var title = new TextBlock { Text = task.Title, FontSize = 15, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };

        if (task.IsDone)
        {
            card.Background = Res("DoneCardBg");
            card.BorderBrush = Res("Divider");
            title.Foreground = Res("Faint");
            title.FontWeight = FontWeights.SemiBold;
            title.TextDecorations = TextDecorations.Strikethrough;
            var check = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0), ToolTip = "取消完成" };
            check.Click += (_, _) => { task.SetColumn(0); Hub.Commit(); };
            var row = new DockPanel();
            DockPanel.SetDock(check, Dock.Left);
            row.Children.Add(check);
            row.Children.Add(title);
            card.Child = row;
        }
        else
        {
            var doing = task.Column == 1;
            if (doing)
            {
                card.Background = Res("ProgressCardBackground");
                card.BorderBrush = Res("Accent");
                card.BorderThickness = new Thickness(1.3);
                title.Foreground = Res("ProgressCardText");
            }
            else
            {
                card.Background = Res("CardBrush");
                card.BorderBrush = Res("CardBorder");
            }
            var stack = new StackPanel();
            stack.Children.Add(title);
            if (DueChip(task, doing) is { } chip)
            {
                chip.Margin = new Thickness(0, 10, 0, 0);
                stack.Children.Add(chip);
            }
            card.Child = stack;
        }

        HookTask(card, task, title, opensBoard: true);
        card.ToolTip = "開啟對應的白板";
        return card;
    }

    // 待處理 shows the date, 進行中 shows it as a deadline (the screenshot's amber "截止" chip).
    FrameworkElement? DueChip(TodoTask task, bool deadline, double fontSize = 13)
    {
        if (task.DueDate is not DateTime due) return null;
        var d = due.Date;
        var text = task.IsOverdue ? $"逾期 {d:M/d}"
            : d == DateTime.Today ? "今天"
            : d == DateTime.Today.AddDays(1) ? "明天"
            : $"{d:M月d日}";
        if (deadline && !task.IsOverdue) text = d == DateTime.Today ? "今天截止" : $"{d:M月d日}截止";

        var (bg, fg) = task.IsOverdue ? ("ErrorSoft", "Error") : deadline ? ("Accent", "AccentText") : ("", "Subtle");
        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = RadiusRes(deadline ? "PillCornerRadius" : "ControlCornerRadius"),
            Padding = new Thickness(9, 3, 9, 3),
            Background = bg == "" ? Res("ChipMutedBg") : Res(bg),
            Child = new TextBlock { Text = text, FontSize = fontSize, FontWeight = deadline ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Res(fg) },
        };
    }

    // Drag to move, right-click for the rest. A click opens the task on its whiteboard (board cards); a double-click renames (待辦池 rows).
    void HookTask(Border element, TodoTask task, TextBlock title, bool opensBoard = false)
    {
        var normal = element.Background;
        element.MouseEnter += (_, _) => { if (!task.IsDone && task.Column != 1) element.Background = Res("CardHover"); };
        element.MouseLeave += (_, _) => element.Background = normal;
        element.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2 && !opensBoard) { pressAt = null; BeginRename(element, task, title); return; }
            pressAt = e.GetPosition(this);
        };
        element.MouseLeftButtonUp += (_, _) =>
        {
            var clicked = pressAt != null;
            pressAt = null;
            if (clicked && opensBoard) WorkspaceWindow.OpenTask(task);
        };
        element.MouseMove += (_, e) =>
        {
            if (pressAt is not Point p || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - p;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            pressAt = null;
            element.Opacity = 0.5;
            DragDrop.DoDragDrop(element, new DataObject(DragFormat, task.Id), DragDropEffects.Move);
            element.Opacity = 1;
        };
        element.ContextMenu = TaskMenu(task, element, title);
    }

    ContextMenu TaskMenu(TodoTask task, Border element, TextBlock title)
    {
        var menu = new ContextMenu();
        void Add(string header, Action act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        if (task.InBacklog) Add("移到待處理", () => { task.InBacklog = false; task.SetColumn(0); Hub.Commit(); });
        else Add("移回待辦池", () => { task.InBacklog = true; task.SetColumn(0); Hub.Commit(); });
        menu.Items.Add(new Separator());
        Add("截止日設為今天", () => { task.DueDate = DateTime.Today; Hub.Commit(); });
        Add("截止日設為明天", () => { task.DueDate = DateTime.Today.AddDays(1); Hub.Commit(); });
        if (task.DueDate.HasValue) Add("清除截止日", () => { task.DueDate = null; Hub.Commit(); });
        menu.Items.Add(new Separator());
        Add("重新命名", () => BeginRename(element, task, title));
        Add("刪除", () =>
        {
            if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(this, "刪除任務", $"「{task.Title}」會被刪除，無法復原。")) return;
            Hub.QueueGoogleDelete(task);
            Hub.Tasks.Remove(task);
            Hub.Commit();
        });
        return menu;
    }

    void BeginRename(Border element, TodoTask task, TextBlock title)
    {
        if (title.Parent is not Panel holder) return;
        var box = new TextBox
        {
            Style = (Style)Application.Current.Resources["BareTextBox"],
            Text = task.Title,
            FontSize = title.FontSize,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
        };
        var index = holder.Children.IndexOf(title);
        holder.Children.RemoveAt(index);
        holder.Children.Insert(index, box);
        if (holder is DockPanel) DockPanel.SetDock(box, DockPanel.GetDock(title));

        var done = false;
        void Finish(bool save)
        {
            if (done) return;
            done = true;
            if (save && box.Text.Trim() is { Length: > 0 } text && text != task.Title)
            {
                task.Title = text;
                Hub.Commit();
            }
            else Hub.Refresh();
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
        };
        box.LostKeyboardFocus += (_, _) => Finish(true);
        Activate();
        box.Focus();
        box.SelectAll();
    }

    internal static TodoTask? TaskFrom(DragEventArgs e) =>
        e.Data.GetData(DragFormat) is string id ? Hub.Tasks.FirstOrDefault(t => t.Id == id) : null;

    #endregion

    #region 待辦池

    void RenderBacklog()
    {
        var tasks = Hub.Tasks.Where(t => t.InBacklog).OrderBy(t => t.DueDate ?? DateTime.MaxValue).ToList();
        BacklogTabText.Text = $"待辦池 · {tasks.Count}";
        BacklogList.Children.Clear();
        for (var i = 0; i < tasks.Count; i++) BacklogList.Children.Add(BuildBacklogRow(tasks[i], i == tasks.Count - 1));
        BacklogEmpty.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyTab();
    }

    UIElement BuildBacklogRow(TodoTask task, bool last)
    {
        var title = new TextBlock { Text = task.Title, FontSize = 14.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var row = new DockPanel();
        if (DueChip(task, false, 12) is FrameworkElement chip)
        {
            chip.VerticalAlignment = VerticalAlignment.Center;
            chip.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(chip, Dock.Right);
            row.Children.Add(chip);
        }
        var bullet = new TextBlock { Text = "•", FontSize = 15, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(bullet, Dock.Left);
        row.Children.Add(bullet);
        row.Children.Add(title);

        var border = new Border
        {
            Child = row,
            Padding = new Thickness(8, 9, 6, 9),
            BorderBrush = Res("Divider"),
            BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = "拖到看板的「待處理」開始處理",
        };
        HookTask(border, task, title);
        return border;
    }

    void BacklogDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void BacklogDrop(object sender, DragEventArgs e)
    {
        if (TaskFrom(e) is not TodoTask task) return;
        e.Handled = true;
        task.InBacklog = true;
        task.SetColumn(0);
        showNotes = false;
        Hub.Commit();
    }

    void BacklogTabClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!showNotes) return;
        showNotes = false;
        ApplyTab();
        Motion.Slide(BacklogPanel, -18, 0);
    }

    void NotesTabClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (showNotes) return;
        showNotes = true;
        ApplyTab();
        Motion.Slide(NotesPanel, 18, 0);
    }

    void ApplyTab()
    {
        BacklogPanel.Visibility = showNotes ? Visibility.Collapsed : Visibility.Visible;
        NotesPanel.Visibility = showNotes ? Visibility.Visible : Visibility.Collapsed;
        BacklogTabText.Foreground = Res(showNotes ? "Subtle" : "Text");
        NotesTabText.Foreground = Res(showNotes ? "Text" : "Subtle");
        BacklogTabLine.Visibility = showNotes ? Visibility.Hidden : Visibility.Visible;
        NotesTabLine.Visibility = showNotes ? Visibility.Visible : Visibility.Hidden;
    }

    #endregion

    #region 隨手記

    // Every note is one item. Pages are as many items as fit the card, so the page count follows the content.
    List<List<NoteItem>> notePages = [];
    string? editingNoteId;
    string editingOriginal = "";
    TextBox? noteEditor;

    static IEnumerable<NoteItem> NoteOrder => Hub.Notes.OrderBy(n => n.CreatedAt);

    static string CleanLine(string line)
    {
        line = line.Trim();
        return line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("• ") ? line[2..].Trim() : line;
    }

    // Older versions kept a whole page in one note; split those into one note per line.
    static void SplitOldNotes()
    {
        var changed = false;
        foreach (var note in Hub.Notes.ToList())
        {
            if (note.HasBoardPosition) continue; // 便利貼本來就可以寫很多行，不能拆
            var lines = note.Content.Replace("\r", "").Split('\n').Select(CleanLine).Where(l => l.Length > 0).ToList();
            if (lines is [var only] && only == note.Content) continue;
            var at = Hub.Notes.IndexOf(note);
            Hub.Notes.RemoveAt(at);
            Hub.Notes.InsertRange(at, lines.Select((l, i) => new NoteItem { Content = l, CreatedAt = note.CreatedAt.AddMilliseconds(i) }));
            changed = true;
        }
        if (changed) Hub.Save();
    }

    void NotesHostSized(object sender, SizeChangedEventArgs e) => RenderNotes();

    void PaginateNotes()
    {
        notePages = [];
        var width = NotesHost.ActualWidth;
        var height = NotesHost.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var page = new List<NoteItem>();
        double used = 0;
        foreach (var note in NoteOrder)
        {
            var row = BuildNoteRow(note, measureOnly: true);
            row.Measure(new Size(width, double.PositiveInfinity));
            var h = Math.Min(row.DesiredSize.Height, height);
            if (page.Count > 0 && used + h > height)
            {
                notePages.Add(page);
                page = [];
                used = 0;
            }
            page.Add(note);
            used += h;
        }
        if (page.Count > 0) notePages.Add(page);
    }

    void RenderNotes()
    {
        PaginateNotes();
        var count = Math.Max(1, notePages.Count);
        if (editingNoteId != null && notePages.FindIndex(p => p.Any(n => n.Id == editingNoteId)) is var editing and >= 0)
            notePage = editing;
        notePage = Math.Clamp(notePage, 0, count - 1);

        NoteLines.Children.Clear();
        if (notePages.Count > 0)
            foreach (var note in notePages[notePage])
                NoteLines.Children.Add(note.Id == editingNoteId ? BuildNoteEditor(note) : BuildNoteRow(note, measureOnly: false));
        NotesEmpty.Visibility = Hub.Notes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        PageDots.Children.Clear();
        if (count <= 8)
            for (var i = 0; i < count; i++)
            {
                var index = i;
                var dot = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Margin = new Thickness(0, 0, 5, 0),
                    Fill = Res(i == notePage ? "Accent" : "Faint"),
                    Cursor = Cursors.Hand,
                    ToolTip = $"第 {i + 1} 頁",
                };
                dot.MouseLeftButtonDown += (_, e) => { e.Handled = true; GoToNotePage(index); };
                PageDots.Children.Add(dot);
            }
        PageText.Text = $"{notePage + 1} / {count}";
    }

    void GoToNotePage(int index)
    {
        CloseNoteEditor(keep: true);
        var forward = index > notePage;
        notePage = index;
        RenderNotes();
        Motion.Slide(NoteLines, 0, forward ? 16 : -16);
    }

    void NotesWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        var next = notePage + (e.Delta < 0 ? 1 : -1);
        if (next < 0 || next >= notePages.Count) return;
        GoToNotePage(next);
    }

    void NotesHostClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        AddNote(null);
    }

    void NewNoteClick(object sender, RoutedEventArgs e) => AddNote(null);

    // A new, empty note in edit mode: at the end, or right after another one (Enter while editing).
    void AddNote(NoteItem? after)
    {
        CloseNoteEditor(keep: true);
        var created = DateTime.Now;
        if (after != null)
        {
            var next = NoteOrder.FirstOrDefault(n => n.CreatedAt > after.CreatedAt);
            created = next == null ? (after.CreatedAt > created ? after.CreatedAt.AddTicks(1) : created)
                : after.CreatedAt + (next.CreatedAt - after.CreatedAt) / 2;
        }
        var note = new NoteItem { CreatedAt = created };
        Hub.Notes.Add(note);
        editingNoteId = note.Id;
        editingOriginal = "";
        showNotes = true;
        ApplyTab();
        RenderNotes();
    }

    void BeginEditNote(NoteItem note)
    {
        CloseNoteEditor(keep: true);
        if (!Hub.Notes.Contains(note)) return;
        editingNoteId = note.Id;
        editingOriginal = note.Content;
        RenderNotes();
    }

    // Ends editing without re-rendering. An empty note is removed. Returns the note if it is still there.
    NoteItem? CloseNoteEditor(bool keep)
    {
        if (editingNoteId is not string id) return null;
        editingNoteId = null;
        noteEditor = null;
        var note = Hub.Notes.FirstOrDefault(n => n.Id == id);
        if (note == null) return null;
        note.Content = keep ? note.Content.Trim() : editingOriginal;
        if (note.Content.Length + note.Title.Length == 0)
        {
            Hub.Notes.Remove(note);
            note = null;
        }
        QueueNoteSave();
        return note;
    }

    FrameworkElement BuildNoteRow(NoteItem note, bool measureOnly)
    {
        var font = (FontFamily)Application.Current.Resources["AppFontFamily"];
        var text = new TextBlock { Text = $"{note.Title}\n{note.Content}".Trim(), FontFamily = font, FontSize = 14.5, TextWrapping = TextWrapping.Wrap, Foreground = Res("Text") };
        var bullet = new TextBlock { Text = "•", FontFamily = font, FontSize = 14.5, Margin = new Thickness(0, 0, 8, 0), Foreground = Res("Subtle") };
        var dock = new DockPanel();
        DockPanel.SetDock(bullet, Dock.Left);
        dock.Children.Add(bullet);
        dock.Children.Add(text);
        var grid = new Grid();
        grid.Children.Add(dock);
        var line = new Border { Child = grid, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6), Background = Brushes.Transparent };
        if (measureOnly) return line;

        // Overlaid, so showing it on hover never re-wraps the text.
        var convert = new Button
        {
            Style = (Style)Application.Current.Resources["PrimaryButton"],
            Padding = new Thickness(10, 1, 10, 2),
            MinHeight = 22,
            FontSize = 12.5,
            Content = "→ 轉任務",
            ToolTip = "把這則加進待辦池",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        grid.Children.Add(convert);
        line.Cursor = Cursors.IBeam;
        line.MouseEnter += (_, _) => { line.Background = Res("CardHover"); convert.Visibility = Visibility.Visible; };
        line.MouseLeave += (_, _) => { line.Background = Brushes.Transparent; convert.Visibility = Visibility.Collapsed; };
        line.MouseLeftButtonDown += (_, e) => { e.Handled = true; BeginEditNote(note); };
        convert.Click += (_, _) => ConvertNote(note);

        var menu = new ContextMenu();
        void Add(string header, Action act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        Add("編輯", () => BeginEditNote(note));
        Add("轉成任務（待辦池）", () => ConvertNote(note));
        Add("在下方插入一則", () => AddNote(note));
        menu.Items.Add(new Separator());
        Add("刪除", () =>
        {
            if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(this, "刪除隨手記", $"「{note.Content}」會被刪除，無法復原。")) return;
            Hub.Notes.Remove(note);
            QueueNoteSave();
            RenderNotes();
        });
        line.ContextMenu = menu;
        return line;
    }

    FrameworkElement BuildNoteEditor(NoteItem note)
    {
        var box = new TextBox
        {
            Style = (Style)Application.Current.Resources["BareTextBox"],
            Text = note.Content,
            FontSize = 14.5,
            TextWrapping = TextWrapping.Wrap,
            Tag = "寫點什麼…（Enter 完成並新增下一則，Esc 取消）",
        };
        noteEditor = box;
        var bullet = new TextBlock { Text = "•", FontSize = 14.5, Margin = new Thickness(0, 0, 8, 0), Foreground = Res("Accent") };
        var dock = new DockPanel();
        DockPanel.SetDock(bullet, Dock.Left);
        dock.Children.Add(bullet);
        dock.Children.Add(box);
        var line = new Border
        {
            Child = dock,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 5, 7, 5),
            Background = Res("CardHover"),
            BorderBrush = Res("Accent"),
            BorderThickness = new Thickness(1),
        };
        line.MouseLeftButtonDown += (_, e) => e.Handled = true;

        box.Loaded += (_, _) =>
        {
            Activate();
            box.Focus();
            box.CaretIndex = box.Text.Length;
        };
        box.TextChanged += (_, _) =>
        {
            note.Content = box.Text;
            QueueNoteSave();
        };
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (CloseNoteEditor(keep: true) is NoteItem kept) AddNote(kept);
                else RenderNotes();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseNoteEditor(keep: false);
                RenderNotes();
            }
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (noteEditor != box) return; // closed on purpose already
            CloseNoteEditor(keep: true);
            Dispatcher.BeginInvoke(RenderNotes);
        };
        return line;
    }

    void ConvertNote(NoteItem note)
    {
        if (note.ToTask() is not TodoTask task) return;
        Hub.Tasks.Add(task);
        Hub.Notes.Remove(note);
        Hub.Commit();
        RenderNotes();
        ShowHint($"已把「{task.Title}」加進待辦池");
    }

    void QueueNoteSave()
    {
        SaveState.Text = "儲存中…";
        noteSaveTimer.Stop();
        noteSaveTimer.Start();
    }

    #endregion

    #region 輸入列

    List<(string Token, string Label, string Hint)> suggestions = [];
    int suggestIndex;
    int suggestStart, suggestEnd;
    string suggestWord = "";

    void InputChanged(object sender, TextChangedEventArgs e)
    {
        RenderMirror();
        RenderChips();
        UpdateSuggestions();
    }

    void InputCaretMoved(object sender, RoutedEventArgs e) => UpdateSuggestions();

    void InputLostFocus(object sender, KeyboardFocusChangedEventArgs e) => SuggestPopup.IsOpen = false;

    // The word at the caret starting with ! # @ opens a list of what can follow it.
    void UpdateSuggestions()
    {
        var text = InputBox.Text;
        var caret = Math.Min(InputBox.CaretIndex, text.Length);
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        var end = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var word = text[start..caret];

        suggestions = InputBox.IsKeyboardFocused && word.Length > 0 && QuickEntry.Marks.Contains(word[0])
            ? QuickEntry.Suggest(word, DateTime.Now)
            : [];
        if (suggestions.Count == 0)
        {
            SuggestPopup.IsOpen = false;
            return;
        }
        if (word != suggestWord) suggestIndex = 0;
        (suggestWord, suggestStart, suggestEnd) = (word, start, end);
        suggestIndex = Math.Clamp(suggestIndex, 0, suggestions.Count - 1);
        RenderSuggestions();
        SuggestPopup.IsOpen = true;
    }

    void RenderSuggestions()
    {
        SuggestList.Children.Clear();
        for (var i = 0; i < suggestions.Count; i++)
        {
            var index = i;
            var (_, label, hint) = suggestions[i];
            var row = new DockPanel();
            var hintText = new TextBlock { Text = hint, FontSize = 12, Foreground = Res("Faint"), Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(hintText, Dock.Right);
            row.Children.Add(hintText);
            row.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = i == suggestIndex ? Res("Accent") : Res("Text") });
            var item = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Background = i == suggestIndex ? Res("CardHover") : Brushes.Transparent,
                Cursor = Cursors.Hand,
            };
            item.MouseEnter += (_, _) => { if (suggestIndex != index) { suggestIndex = index; RenderSuggestions(); } };
            item.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; ApplySuggestion(index); };
            SuggestList.Children.Add(item);
        }
    }

    void ApplySuggestion(int index)
    {
        var token = suggestions[index].Token;
        SuggestPopup.IsOpen = false;
        if (token == "") // 選擇日期…
        {
            DuePickClick(this, new RoutedEventArgs());
            return;
        }
        var text = InputBox.Text;
        var before = text[..suggestStart] + token + " ";
        InputBox.Text = before + text[suggestEnd..].TrimStart();
        InputBox.Focus();
        InputBox.CaretIndex = before.Length;
    }

    // Same colours as the chips: recognised tokens get a background, ones still being typed only a colour.
    void RenderMirror()
    {
        InputMirror.Inlines.Clear();
        foreach (var part in System.Text.RegularExpressions.Regex.Split(InputBox.Text, @"(\s+)"))
        {
            if (part.Length == 0) continue;
            var run = new Run(part);
            if (QuickEntry.Marks.Contains(part[0]))
            {
                if (QuickEntry.Parse(part).Title.Length > 0) run.Foreground = Res("Accent");
                else
                {
                    var (bg, fg) = part[0] switch
                    {
                        '!' or '！' => ("Yellow", "YellowText"),
                        '@' or '＠' => ("Blue", "YellowText"),
                        _ => ("PurpleSoft", "PurpleText"),
                    };
                    run.Background = Res(bg);
                    run.Foreground = Res(fg);
                }
            }
            InputMirror.Inlines.Add(run);
        }
    }

    void RenderChips()
    {
        Chips.Children.Clear();
        if (InputBox.Text.Trim().Length == 0) return;
        var entry = QuickEntry.Parse(InputBox.Text);
        if (entry.Note)
        {
            Chips.Children.Add(Chip("#隨手記", "PurpleSoft", "PurpleText", "Purple"));
            return;
        }
        if (entry.IsEvent)
        {
            var day = entry.EventStart!.Value.Date == DateTime.Today ? "" : $"{entry.EventStart:M/d} ";
            Chips.Children.Add(Chip($"@ {day}{entry.EventStart:HH:mm}-{entry.EventEnd:HH:mm}", "Blue", "YellowText"));
            return;
        }
        if (entry.Due is DateTime due) Chips.Children.Add(Chip($"{due:M月d日}截止", "Yellow", "YellowText"));
        Chips.Children.Add(Chip(entry.Backlog ? "#待辦池" : "#" + ColumnNames[entry.Column], "PurpleSoft", "PurpleText", "Purple"));
    }

    Border Chip(string text, string bg, string fg, string? border = null) => new()
    {
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(9, 3, 9, 4),
        Margin = new Thickness(6, 0, 0, 0),
        Background = Res(bg),
        BorderBrush = border == null ? Brushes.Transparent : Res(border),
        BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Res(fg) },
    };

    void InputKey(object sender, KeyEventArgs e)
    {
        if (SuggestPopup.IsOpen && suggestions.Count > 0)
        {
            switch (e.Key)
            {
                case Key.Down or Key.Up:
                    suggestIndex = (suggestIndex + (e.Key == Key.Down ? 1 : -1) + suggestions.Count) % suggestions.Count;
                    RenderSuggestions();
                    e.Handled = true;
                    return;
                case Key.Tab or Key.Enter:
                    ApplySuggestion(suggestIndex);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    SuggestPopup.IsOpen = false;
                    e.Handled = true;
                    return;
            }
        }
        if (e.Key == Key.Enter) { e.Handled = true; Submit(); }
        else if (e.Key == Key.Escape) { InputBox.Clear(); e.Handled = true; }
    }

    void SendClick(object sender, RoutedEventArgs e) => Submit();

    // Swaps any earlier token of the same kind for the new one.
    void SetToken(char mark, string token)
    {
        var words = InputBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w[0] != mark).ToList();
        words.Add(token);
        InputBox.Text = string.Join(' ', words);
        Activate();
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    void TodayDueClick(object sender, RoutedEventArgs e) => SetToken('!', "!今天");

    void DuePickClick(object sender, RoutedEventArgs e)
    {
        DueCalendar.SelectedDate = null;
        DueCalendar.DisplayDate = DateTime.Today;
        DuePopup.IsOpen = true;
    }

    void DueCalendarPicked(object sender, SelectionChangedEventArgs e)
    {
        if (DueCalendar.SelectedDate is not DateTime d) return;
        DuePopup.IsOpen = false;
        SetToken('!', $"!{d:M/d}");
    }

    void EventTokenClick(object sender, RoutedEventArgs e) => SetToken('@', "@");

    async void Submit()
    {
        SuggestPopup.IsOpen = false;
        var entry = QuickEntry.Parse(InputBox.Text);
        if (entry.Title.Length == 0) { ShowHint("請先輸入內容", error: true); return; }

        if (entry.Note)
        {
            Hub.Notes.Add(new NoteItem { Content = entry.Title });
            QueueNoteSave();
            InputBox.Clear();
            showNotes = true;
            ApplyTab();
            notePage = int.MaxValue; // the newest note is on the last page
            RenderNotes();
            ShowHint($"已記下：{entry.Title}");
            return;
        }

        if (entry.IsEvent)
        {
            SendButton.IsEnabled = false;
            var (ok, message) = await GoogleCalendarService.CreateEventAsync(entry.Title, entry.EventStart!.Value, entry.EventEnd!.Value);
            SendButton.IsEnabled = true;
            if (!ok) { ShowHint(message, error: true); return; }
            InputBox.Clear();
            selectedDay = entry.EventStart!.Value.Date;
            month = new DateTime(selectedDay.Year, selectedDay.Month, 1);
            Render();
            ShowHint($"已新增行程「{entry.Title}」");
            return;
        }

        var task = new TodoTask { Title = entry.Title, DueDate = entry.Due, InBacklog = entry.Backlog };
        task.SetColumn(entry.Column);
        Hub.Tasks.Add(task);
        InputBox.Clear();
        if (entry.Backlog) showNotes = false;
        Hub.Commit();
        ShowHint(entry.Backlog ? $"已加入待辦池：{entry.Title}" : $"已新增：{entry.Title}");
    }

    // null brings back the syntax hint (or a lasting save error).
    void ShowHint(string? message, bool error = false)
    {
        hintTimer.Stop();
        if (message == null)
        {
            var status = Hub.Status;
            HintText.Text = status == "" ? Hint : status;
            HintText.Foreground = Res(status == "" ? "Faint" : "Error");
            return;
        }
        HintText.Text = message;
        HintText.Foreground = Res(error ? "Error" : "Accent");
        hintTimer.Start();
    }

    #endregion
}

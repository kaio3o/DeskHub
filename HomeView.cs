using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskHub;

// 首頁：現在該做什麼。每區只列幾筆，完整內容回到各自的頁面。
sealed class HomeView : UserControl, IWorkspaceTabView
{
    const int ShownToday = 3, MaxInbox = 3, MaxBoards = 2, MaxNotes = 2;

    // 首頁的網格：區塊間距和內距都是 Gap，所有文字都落在區塊內距的那條線上。
    // GhostPad 是無底按鈕文字到按鈕邊緣的距離，往外推這麼多，文字才會對齊。
    internal const double Gap = 24, GhostPad = 11;
    const double Edge = Gap + 1; // 加上區塊的框線
    const double Fade = 30, RingSize = 112, RingStroke = 6;

    readonly TextBlock clock = new() { FontSize = 46, FontWeight = FontWeights.Light }, date = new() { FontSize = 15, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14, 0, 0, 10) };
    readonly TextBlock syncText = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly Ellipse syncDot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button sync;
    readonly QuickInput input = new();
    readonly TextBlock hint = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0) };
    readonly TimeAxis axis = new();
    readonly StackPanel today = new();
    readonly ScrollViewer todayScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, PanningMode = PanningMode.VerticalOnly, Focusable = false };
    readonly Ellipse ringDone = new() { StrokeThickness = RingStroke, StrokeDashCap = PenLineCap.Round, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(-90) };
    readonly TextBlock ringText = new() { FontSize = 24, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center }, ringLeft = new() { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center };
    readonly Grid ring;
    readonly StackPanel inbox = new(), recent = new();
    readonly Border inboxPanel, recentPanel;
    readonly StackPanel page = new() { MaxWidth = 1160, Margin = new Thickness(40, 0, 40, 40) };
    readonly DispatcherTimer minute = new();
    bool dirty = true;

    public Action? OpenInbox { get; init; }
    public Action? OpenTimeline { get; init; }
    public Action? Search { get; init; }
    public Action<DateTime>? DayPicked { get; init; }

    public HomeView()
    {
        AutomationProperties.SetName(this, "首頁");
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        input.Message += (text, error) =>
        {
            hint.Text = text;
            hint.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Accent");
        };
        input.InputBox.TextChanged += (_, _) => { if (input.InputBox.Text.Length > 0) hint.Text = ""; };

        sync = Ui.Btn("", null, () => MainWindow.PressGoogle(sync!, (text, error) =>
        {
            hint.Text = text;
            hint.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Accent");
        }), "WsGhost");
        sync.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { syncDot, syncText } };
        (sync.VerticalAlignment, sync.Margin) = (VerticalAlignment.Bottom, new Thickness(0, 0, -GhostPad, 5));
        clock.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        date.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        DockPanel.SetDock(sync, Dock.Right);
        var top = new DockPanel { LastChildFill = false, Margin = new Thickness(Edge, 0, Edge, 12), Children = { sync, clock, date } };

        var buttons = new WrapPanel();
        void Add(string text, string glyph, Action go, string tip)
        {
            var button = Ui.Btn(text, glyph, go, "WsGhost", tip);
            button.Margin = new Thickness(0, 0, 6, 0);
            buttons.Children.Add(button);
        }
        Add("新隨手記", "\uE70B", () => { input.InputBox.Text = "#記 "; input.FocusBox(); }, "在輸入列寫一則隨手記");
        Add("搜尋", "\uE721", () => Search?.Invoke(), "搜尋任務、隨手記和白板（Ctrl+K）");
        Add("規劃今天", "\uE73E", DailyPlan.Open, "從待辦池挑今天要做的事");
        Add("截圖轉文字", "\uE8C6", ImageText.CaptureToNote, "把剪貼簿裡的截圖存成文字隨手記");

        ((Border)input.Content).Padding = new Thickness(Edge - 3.5, 10, Edge - 1.5, 10); // 加號和送出鈕也對齊；1.5 是框線，加號自己還有 2
        // 訊息和按鈕同一列，平常不會留一條空白
        DockPanel.SetDock(buttons, Dock.Left);
        var under = new DockPanel { Margin = new Thickness(Edge - GhostPad, 12, Edge, Gap), Children = { buttons, hint } };

        var track = new Ellipse { StrokeThickness = RingStroke };
        track.SetResourceReference(Shape.StrokeProperty, "OutlineVariant");
        ringDone.SetResourceReference(Shape.StrokeProperty, "Accent");
        ringText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        ringLeft.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        ring = new Grid
        {
            Width = RingSize, Height = RingSize, Margin = new Thickness(0, 0, 32, 0), VerticalAlignment = VerticalAlignment.Center,
            Children = { track, ringDone, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { ringText, ringLeft } } },
        };
        Motion.SetSmoothWheel(todayScroll, true);
        todayScroll.Content = today;
        today.SizeChanged += (_, _) => FitToday();
        todayScroll.ScrollChanged += (_, _) => FadeToday();
        var todayPanel = new StackPanel { Children = { Heading("今天", Ui.Btn("看時間線", null, () => OpenTimeline?.Invoke(), "WsGhost")), new DockPanel { Children = { ring, todayScroll } } } };

        axis.DayPicked = day => DayPicked?.Invoke(day);
        (inboxPanel, recentPanel) = (Panel(inbox), Panel(recent));
        // 左右兩邊的下緣切齊：矮的那邊拉長
        var right = new DockPanel { Children = { inboxPanel, recentPanel } };
        DockPanel.SetDock(inboxPanel, Dock.Top);
        Grid.SetColumn(right, 2);
        var columns = new Grid
        {
            ColumnDefinitions = { new() { Width = new GridLength(2, GridUnitType.Star) }, new() { Width = new GridLength(Gap) }, new() { Width = new GridLength(1, GridUnitType.Star) } },
            Children = { Panel(todayPanel), right },
        };
        foreach (var part in new UIElement[] { top, input, under, Panel(axis), columns }) page.Children.Add(part);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page };
        Motion.SetSmoothWheel(scroll, true);
        Content = scroll;

        minute.Tick += (_, _) => { MarkDirty(); EnsureSynced(); NextMinute(); }; // 現在線、逾期和已經結束的行程會隨時間變
        IsVisibleChanged += (_, _) =>
        {
            minute.IsEnabled = IsVisible;
            GoogleCalendarService.StateChanged -= RenderSync; // 靜態事件，離開畫面就要放掉
            if (!IsVisible) return;
            GoogleCalendarService.StateChanged += RenderSync;
            NextMinute();
            MarkDirty();
            EnsureSynced();
        };
    }

    // 對準整分，時鐘才不會慢
    void NextMinute() => minute.Interval = TimeSpan.FromSeconds(60.05 - DateTime.Now.TimeOfDay.TotalSeconds % 60);

    void RenderSync()
    {
        var (text, dot, tip) = MainWindow.GoogleState();
        (syncText.Text, syncDot.Fill, sync.ToolTip) = (text, Ui.Res(dot), tip);
        AutomationProperties.SetName(sync, text);
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        _ = GoogleCalendarService.EnsureRangeAsync(DateTime.Today, DateTime.Today.AddDays(14));
        (clock.Text, date.Text) = ($"{DateTime.Now:HH:mm}", $"{DateTime.Now:M月d日} 週{"日一二三四五六"[(int)DateTime.Now.DayOfWeek]}");
        RenderSync();
        axis.Render();
        RenderToday();
        RenderInbox();
        RenderRecent();
    }

    // 今天要處理的：逾期、今天到期，或每日規劃挑在今天的。
    internal static List<TodoTask> TodayTasks() =>
        [.. Hub.LiveTasks.Where(t => !t.IsDone && !t.RepeatedToday && (t.DueDate?.Date <= DateTime.Today || t.PlannedFor?.Date == DateTime.Today))
            .OrderBy(t => t.DueDate ?? DateTime.Today).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue)];

    // 今天做完的，重複任務也算。
    internal static int DoneToday() => Hub.LiveTasks.Count(t => t.RepeatedToday || (t.IsDone && t.CompletedAt?.Date == DateTime.Today));

    void RenderToday()
    {
        today.Children.Clear();
        var (tasks, done) = (TodayTasks(), DoneToday());
        foreach (var ev in Hub.EventsOn(DateTime.Today).Where(e => e.IsAllDay || e.End > DateTime.Now)) today.Children.Add(Row(TimelineView.BuildEventCard(ev, flat: true)));
        foreach (var task in tasks) today.Children.Add(Row(TimelineView.BuildTaskCard(task, flat: true)));
        if (today.Children.Count == 0) today.Children.Add(Quiet(done > 0 ? "今天的待辦都完成了。" : "今天沒有要處理的事。"));

        NoLastLine(today);
        var total = done + tasks.Count;
        ring.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (total == 0) return;
        var around = Math.PI * (RingSize - RingStroke) / RingStroke; // 虛線長度以線寬為單位
        ringDone.StrokeDashArray = [around * done / total, around * 2];
        ringDone.Visibility = done > 0 ? Visibility.Visible : Visibility.Hidden;
        (ringText.Text, ringLeft.Text) = ($"{done}/{total}", tasks.Count > 0 ? $"還有 {tasks.Count} 項" : "都完成了");
        AutomationProperties.SetName(ring, $"今天待辦完成 {done} 項，共 {total} 項");
    }

    // 剛好露出三項，再多露一點下一項，看得出還能往下捲。
    void FitToday()
    {
        var cards = today.Children.OfType<FrameworkElement>().ToList();
        todayScroll.MaxHeight = cards.Count <= ShownToday ? double.PositiveInfinity : cards.Take(ShownToday).Sum(c => c.ActualHeight + c.Margin.Top + c.Margin.Bottom) + Fade;
    }

    // 上面或下面還有項目時，那一側漸漸變透明。只有幾張卡片，遮罩不會卡。
    void FadeToday()
    {
        var (height, above, below) = (todayScroll.ActualHeight, todayScroll.VerticalOffset > 0.5, todayScroll.VerticalOffset < todayScroll.ScrollableHeight - 0.5);
        if (height <= 0 || !above && !below) { todayScroll.OpacityMask = null; return; }
        static Color Alpha(bool faded) => Color.FromArgb(faded ? (byte)0x30 : (byte)0xFF, 0, 0, 0);
        todayScroll.OpacityMask = new LinearGradientBrush(
            [new(Alpha(above), 0), new(Colors.Black, Fade / height), new(Colors.Black, 1 - Fade / height), new(Alpha(below), 1)], 90)
        {
            MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(0, height),
        };
    }

    internal (bool Above, bool Below) FadesAt(double offset) // 自我測試用
    {
        MarkDirty();
        EnsureSynced();
        UpdateLayout();
        todayScroll.ScrollToVerticalOffset(offset);
        UpdateLayout();
        return todayScroll.OpacityMask is LinearGradientBrush mask ? (mask.GradientStops[0].Color.A < 255, mask.GradientStops[^1].Color.A < 255) : default;
    }

    void RenderInbox()
    {
        inbox.Children.Clear();
        var all = InboxView.AllInbox();
        inboxPanel.Visibility = all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (all.Count == 0) return;
        inbox.Children.Add(Heading($"收件匣 {all.Count}", Ui.Btn("看全部", null, () => OpenInbox?.Invoke(), "WsGhost")));
        foreach (var task in all.OrderByDescending(t => t.CreatedAt).Take(MaxInbox))
        {
            Button Move(string name, bool backlog, string tip) => Ui.Btn(name, null, () =>
            {
                InboxView.ApplyMove(task, backlog, today: !backlog);
                Hub.Commit(ChangeSource.Tasks);
            }, "WsGhost", tip);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, -GhostPad, 0), Children = { Move("今日", false, "設為今天截止並收入看板"), Move("待辦池", true, "收入待辦池") } };
            DockPanel.SetDock(actions, Dock.Right);
            inbox.Children.Add(Row(new Border { Child = new DockPanel { Children = { actions, Two(task.Title, InboxView.SourceLabel(task.Source)) } } }));
        }
        NoLastLine(inbox);
    }

    void RenderRecent()
    {
        recent.Children.Clear();
        var boards = BoardStore.LoadIndex().Where(b => !b.Shelved).OrderByDescending(b => b.UpdatedAt).Take(MaxBoards).ToList();
        var notes = Hub.LiveNotes.Where(n => n.Pinned).OrderByDescending(n => n.CreatedAt).Take(MaxNotes).ToList();
        recentPanel.Visibility = boards.Count + notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (boards.Count + notes.Count == 0) return;
        recent.Children.Add(Heading("最近使用"));
        foreach (var board in boards) recent.Children.Add(Row(new Border { Child = Two(board.Name, $"白板，{board.UpdatedAt:M/d HH:mm} 改過") }, () => WorkspaceWindow.ShowBoardNode(board.Id, null)));
        foreach (var note in notes)
        {
            var lines = $"{note.Title}\n{note.Content}".Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            recent.Children.Add(Row(new Border { Child = Two(lines.FirstOrDefault() ?? "空白隨手記", lines.Length > 1 ? lines[1] : "釘選的隨手記") }, () => WorkspaceWindow.ShowNote(note)));
        }
        NoLastLine(recent);
    }

    internal static DockPanel Heading(string text, UIElement? right = null)
    {
        var title = new TextBlock { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var row = new DockPanel { MinHeight = 32, Margin = new Thickness(0, 0, 0, 12), LastChildFill = false };
        row.Children.Add(title);
        if (right == null) return row;
        DockPanel.SetDock(right, Dock.Right);
        ((FrameworkElement)right).Margin = new Thickness(0, 0, -GhostPad, 0); // 按鈕的文字對齊下面內容的右緣
        row.Children.Add(right);
        return row;
    }

    static TextBlock Quiet(string text) => new() { Text = text, FontSize = 13, Foreground = Ui.Res("Subtle"), Margin = new Thickness(2, 4, 0, 0) };

    static StackPanel Two(string title, string detail) => new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Text"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = title },
            new TextBlock { Text = detail, FontSize = 11.5, Foreground = Ui.Res("Subtle"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) },
        },
    };

    // 每一區自己一個框，區塊之間才分得開。
    static Border Panel(UIElement child)
    {
        var panel = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), Padding = new Thickness(Gap, 16, Gap, 16), Margin = new Thickness(0, 0, 0, Gap), Child = child };
        panel.SetResourceReference(Border.BackgroundProperty, "WsBase"); // 有些主題的 WsRail 和卡片同色，會看不出卡片
        panel.SetResourceReference(Border.BorderBrushProperty, "OutlineVariant");
        return panel;
    }

    // 區塊已經有框，裡面的項目只用細線分開，不再一張張加框。
    static Border Row(Border row, Action? go = null)
    {
        (row.CornerRadius, row.Margin, row.Padding, row.MinHeight) = (default, default, new Thickness(0, 11, 0, 11), 56);
        (row.Background, row.BorderThickness) = (Brushes.Transparent, new Thickness(0, 0, 0, 1));
        row.SetResourceReference(Border.BorderBrushProperty, "Divider");
        if (go == null) return row;
        row.Cursor = Cursors.Hand;
        row.MouseLeftButtonUp += (_, _) => go();
        return row;
    }

    static void NoLastLine(Panel list)
    {
        if (list.Children is [.., Border last]) last.BorderThickness = default;
    }
}

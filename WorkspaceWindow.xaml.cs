using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskHub;

// 獨立工作站視窗：左側可拉開的側邊欄切換延後載入的分頁
public partial class WorkspaceWindow : Window
{
    enum WorkspaceTab { Home, Timeline, Kanban, Board, Sticky, Review, Inbox, Calendar } // 前六個順序同側邊欄；收件匣從首頁、整月日曆從小月曆的標題進入

    static WorkspaceWindow? instance;
    static bool forceClosing;

    const double SideClosed = 72, SideOpen = 288;

    HomeView? homeView;
    readonly Mascot mascot;
    TimelineView? timelineView;
    KanbanView? kanbanView;
    readonly MiniCalendar calendar = new();
    bool sideOpen;
    bool calendarStale = true;
    DateTime shownDay = DateTime.Today;
    CalendarView? calendarView;
    CanvasBoardView? boardView;
    StickyBoardView? stickyView;
    InboxView? inboxView;
    WeeklyReviewView? reviewView;
    WorkspaceTab activeTab = WorkspaceTab.Home;
    readonly System.Windows.Threading.DispatcherTimer savePlacementTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };

    public static bool IsOpen => instance != null;
    internal static FrameworkElement? CaptureRoot => instance?.Frame;

    public static void Open(string? tab = null)
    {
        if (instance == null)
            instance = new WorkspaceWindow();

        if (instance.WindowState == WindowState.Minimized)
            instance.WindowState = WindowState.Normal;

        if (!instance.IsVisible)
            instance.Show();

        if (tab == "home") instance.SwitchTo(WorkspaceTab.Home);
        else if (tab == "board") instance.SwitchTo(WorkspaceTab.Board);
        else if (tab == "kanban") instance.SwitchTo(WorkspaceTab.Kanban);
        else if (tab == "calendar") instance.SwitchTo(WorkspaceTab.Calendar);
        else if (tab == "sticky") instance.SwitchTo(WorkspaceTab.Sticky);
        else if (tab == "inbox") instance.SwitchTo(WorkspaceTab.Inbox);
        else if (tab == "review") instance.SwitchTo(WorkspaceTab.Review);
        else if (tab == "timeline") instance.SwitchTo(WorkspaceTab.Timeline);

        instance.Activate();
    }

    // 開啟任務所在的白板並移到它的節點；還沒放上任何白板時，先問要放哪裡。
    internal static void OpenTask(TodoTask task)
    {
        Open("board");
        instance?.boardView?.OpenTask(task);
    }

    internal static void EditTask(TodoTask task)
    {
        Open("kanban");
        if (Hub.Tasks.Contains(task)) instance?.kanbanView?.Edit(task, "編輯任務", "儲存");
    }

    internal static void ShowNote(NoteItem note)
    {
        Open("sticky");
        if (note.Archived) NoteArchive.Open(instance, note.Title.Length > 0 ? note.Title : note.Content.Split('\n')[0].Trim());
        else instance?.stickyView?.Show(note);
    }

    internal static void ShowBoardNode(string boardId, string? nodeId)
    {
        Open("board");
        instance?.boardView?.ShowNode(boardId, nodeId);
    }

    // 白板頁把目前的白板留在記憶體裡，從外部改同一塊時要交給它，不然下次存檔會被舊內容蓋掉。
    internal static void SaveBoard(BoardData board)
    {
        if (instance?.boardView is not { } view) { BoardStore.SaveBoard(board); return; }
        if (view.TryReplace(board)) return;
        BoardStore.SaveBoard(board);
        view.MarkDirty(); // 卡片上有子白板的節點數
        if (instance.IsVisible && instance.activeTab == WorkspaceTab.Board) view.EnsureSynced();
    }

    internal static void BoardListChanged() => instance?.boardView?.RenderBoardTabs();
    internal static CanvasBoardView? BoardViewForTest => instance?.boardView;

    internal static bool MapMoves(Point to) // 自我測試用
    {
        if (instance?.boardView is not { } view) return false;
        view.CenterOn(to);
        return (view.ViewCenter - to).Length < 1;
    }

    internal static bool PageFillsWhilePulling() // 自我測試用：拉到一半時，頁面右緣仍貼齊視窗
    {
        if (instance is not { } w) return false;
        var was = w.sideOpen;
        w.PullSidebar(180);
        w.UpdateLayout();
        var ok = Math.Abs(w.PageArea.ActualWidth + 180 - w.Frame.ActualWidth) < 1 && w.PageArea.TranslatePoint(default, w.Frame).X == 180;
        w.SetSidebar(was, 0);
        return ok;
    }

    internal static void BoardTextChanged() => instance?.boardView?.RenderTextBar();

    public static void ApplyThemeIfOpen()
    {
        if (instance == null) return;
        instance.calendarStale = true;
        instance.SyncCalendar();
        foreach (IWorkspaceTabView? view in new IWorkspaceTabView?[]
        {
            instance.homeView,
            instance.timelineView,
            instance.kanbanView,
            instance.calendarView,
            instance.boardView,
            instance.stickyView,
            instance.inboxView,
            instance.reviewView,
        })
        {
            view?.ApplyTheme();
        }
    }

    public static void ForceClose()
    {
        if (instance == null) return;
        forceClosing = true;
        try { instance.Close(); }
        finally { forceClosing = false; }
    }

    WorkspaceWindow()
    {
        Resources.MergedDictionaries.Add(Ui.Theme);
        InitializeComponent();
        LoadWindowIcon();
        RestorePlacement();
        InitSidebar();
        mascot = new Mascot(Logo.Source) { GoHome = () => SwitchTo(WorkspaceTab.Home) };
        Grid.SetRowSpan(mascot, 2);
        Panel.SetZIndex(mascot, 5);
        PageArea.Children.Add(mascot);
        ShowMascot();
        RefreshBadge();

        savePlacementTimer.Tick += (_, _) =>
        {
            savePlacementTimer.Stop();
            SavePlacement();
        };
        LocationChanged += (_, _) => ScheduleSavePlacement();
        SizeChanged += (_, _) => ScheduleSavePlacement();
        StateChanged += (_, _) =>
        {
            Frame.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxRestoreBtn.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };

        PreviewKeyDown += (_, e) =>
        {
            if (System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control) return;
            var page = e.Key is >= System.Windows.Input.Key.NumPad1 and <= System.Windows.Input.Key.NumPad9 ? e.Key - System.Windows.Input.Key.NumPad1 : e.Key - System.Windows.Input.Key.D1;
            if (page >= 0 && page < Nav.Children.Count)
            {
                e.Handled = true;
                SwitchTo((WorkspaceTab)page);
                return;
            }
            if (e.Key != System.Windows.Input.Key.K) return;
            e.Handled = true;
            Search();
        };
        Hub.ChangedWithSource += OnHubChanged;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        SwitchTo(WorkspaceTab.Home);
    }

    void Search()
    {
        boardView?.FlushSave(); // 搜尋讀的是檔案
        SearchPalette.Open(this);
    }

    void ShowMascot() => mascot.Visibility = Settings.Current.ShowMascot ? Visibility.Visible : Visibility.Collapsed;

    void RefreshBadge()
    {
        var count = InboxView.AllInbox().Count;
        InboxBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InboxCount.Text = count > 99 ? "99+" : count.ToString();
    }

    internal static (bool Compact, string Face, bool FromFile)? MascotForTest => instance?.mascot.StateForTest;

    void InitSidebar()
    {
        CalendarHost.Child = calendar;
        calendar.DayPicked = ShowDay;
        calendar.MonthPicked = () => SwitchTo(WorkspaceTab.Calendar);

        double grabbed = 0;
        SideGrip.DragStarted += (_, _) =>
        {
            Sidebar.BeginAnimation(WidthProperty, null);
            grabbed = System.Windows.Input.Mouse.GetPosition(Frame).X - Sidebar.Width;
            SyncCalendar(force: true);
        };
        SideGrip.DragDelta += (_, _) => PullSidebar(System.Windows.Input.Mouse.GetPosition(Frame).X - grabbed);
        // 朝另一邊拉過三成就算數，不必拉到底
        SideGrip.DragCompleted += (_, _) => SetSidebar(SidePull > (sideOpen ? 0.7 : 0.3));
        SideGrip.KeyDown += (_, e) =>
        {
            if (e.Key is not (System.Windows.Input.Key.Left or System.Windows.Input.Key.Right)) return;
            SetSidebar(e.Key == System.Windows.Input.Key.Right);
            e.Handled = true;
        };
        SetSidebar(Settings.Current.SidebarOpen, 0);
        RefreshToday();
    }

    // 0＝收起，1＝展開
    double SidePull => (Sidebar.Width - SideClosed) / (SideOpen - SideClosed);

    // 拖拉途中：側邊欄跟著滑鼠，頁面在旁邊補滿剩下的寬度。
    void PullSidebar(double width)
    {
        Sidebar.Width = Math.Clamp(width, SideClosed, SideOpen);
        foreach (var part in new UIElement[] { SideHead, CalendarHost, TodayTile }) part.BeginAnimation(OpacityProperty, null);
        SideHead.Opacity = CalendarHost.Opacity = Math.Max(0, SidePull * 1.5 - 0.5); // 窄到會切到文字之前就淡出
        TodayTile.Opacity = Math.Max(0, 1 - SidePull * 3);
    }

    void SetSidebar(bool open, int ms = 220)
    {
        var width = open ? SideOpen : SideClosed;
        sideOpen = open;
        SideHead.IsHitTestVisible = CalendarHost.IsHitTestVisible = open;
        TodayTile.IsHitTestVisible = !open;
        Motion.To(Sidebar, WidthProperty, width, ms);
        Motion.To(SideHead, OpacityProperty, open ? 1 : 0, open ? ms : ms / 2);
        Motion.To(CalendarHost, OpacityProperty, open ? 1 : 0, open ? ms : ms / 2);
        Motion.To(TodayTile, OpacityProperty, open ? 0 : 1, ms);
        SyncCalendar();
        if (Settings.Current.SidebarOpen == open) return;
        Settings.Current.SidebarOpen = open;
        Settings.Current.Save();
    }

    void TodayClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => ShowDay(DateTime.Today);

    void RefreshToday()
    {
        TodayMonth.Text = $"{DateTime.Today:M月}";
        TodayDay.Text = DateTime.Today.Day.ToString();
    }

    // 側邊欄收著時不重畫月曆，展開才補上。
    void SyncCalendar(bool force = false)
    {
        if (!sideOpen && !force) return;
        if (calendarStale) { calendarStale = false; calendar.Render(); }
        calendar.ShowWeek(TimelineView.GetMondayOfWeek(shownDay), shownDay);
    }

    void ShowDay(DateTime day)
    {
        SwitchTo(WorkspaceTab.Timeline);
        timelineView?.ScrollToDate(day);
    }

    // 彈窗開著時把後面壓暗。
    public void Dim(bool on) => Motion.To(Scrim, OpacityProperty, on ? 0.55 : 0, 160);

    void LoadWindowIcon()
    {
        try
        {
            using var stream = typeof(WorkspaceWindow).Assembly.GetManifestResourceStream("DeskHub.app.ico");
            if (stream != null)
            {
                var frame = System.Windows.Media.Imaging.BitmapFrame.Create(stream, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                frame.Freeze();
                Icon = frame;
                Logo.Source = frame.Decoder?.Frames.MaxBy(f => f.PixelWidth) ?? frame;
            }
        }
        catch { }
    }

    void ScheduleSavePlacement()
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        savePlacementTimer.Stop();
        savePlacementTimer.Start();
    }

    void RestorePlacement()
    {
        var saved = Settings.Current.GetWidgetPlacement("workspace");
        if (saved == null || !OnScreen(saved)) return;
        WindowStartupLocation = WindowStartupLocation.Manual; // 不改的話，顯示時會被 CenterScreen 搬回正中央
        Width = Math.Max(MinWidth, saved.Width);
        Height = Math.Max(MinHeight, saved.Height);
        Left = saved.Left;
        Top = saved.Top;
    }

    void SavePlacement()
    {
        if (WindowState != WindowState.Normal) return;
        Settings.Current.SetWidgetPlacement("workspace", new Placement(Left, Top, Width, Height));
        Settings.Current.Save();
    }

    // 標題列要有一段落在某個螢幕裡才拖得回來；螢幕高低不齊時，整體範圍內也有看不到的角落。
    bool OnScreen(Placement p)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return System.Windows.Forms.Screen.AllScreens.Any(s =>
        {
            var area = new Rect(s.WorkingArea.Left / dpi.DpiScaleX, s.WorkingArea.Top / dpi.DpiScaleY, s.WorkingArea.Width / dpi.DpiScaleX, s.WorkingArea.Height / dpi.DpiScaleY);
            area.Intersect(new Rect(p.Left, p.Top, p.Width, 40));
            return !area.IsEmpty && area.Width >= 80 && area.Height >= 20;
        });
    }

    void OnHubChanged(ChangeSource source)
    {
        ShowMascot();
        RefreshBadge();
        mascot.TasksChanged();
        if (homeView != null)
        {
            homeView.MarkDirty();
            if (IsVisible && activeTab == WorkspaceTab.Home) homeView.EnsureSynced();
        }
        if (source is not (ChangeSource.Notes or ChangeSource.Boards))
        {
            calendarStale = true;
            RefreshToday();
            SyncCalendar();
        }
        if (kanbanView != null && source != ChangeSource.Notes)
        {
            kanbanView.MarkDirty();
            if (IsVisible && activeTab == WorkspaceTab.Kanban) kanbanView.EnsureSynced();
        }
        if (timelineView != null)
        {
            if (source is ChangeSource.Tasks or ChangeSource.GoogleEvents or ChangeSource.Sync or ChangeSource.Settings or ChangeSource.Boards or ChangeSource.Unknown)
            {
                timelineView.MarkDirty();
                if (IsVisible && activeTab == WorkspaceTab.Timeline) timelineView.EnsureSynced();
            }
        }
        if (calendarView != null && source is not (ChangeSource.Notes or ChangeSource.Boards))
        {
            calendarView.MarkDirty();
            if (IsVisible && activeTab == WorkspaceTab.Calendar) calendarView.EnsureSynced();
        }
        if (stickyView != null)
        {
            if (source is ChangeSource.Notes or ChangeSource.Settings or ChangeSource.Unknown)
            {
                stickyView.MarkDirty();
                if (IsVisible && activeTab == WorkspaceTab.Sticky) stickyView.EnsureSynced();
            }
        }
        if (boardView != null)
        {
            if (source != ChangeSource.Boards && source is ChangeSource.Tasks or ChangeSource.Settings or ChangeSource.Unknown)
            {
                boardView.MarkDirty();
                if (IsVisible && activeTab == WorkspaceTab.Board) boardView.EnsureSynced();
            }
        }
        if (inboxView != null && source is ChangeSource.Tasks or ChangeSource.Settings or ChangeSource.Unknown)
        {
            inboxView.MarkDirty();
            if (IsVisible && activeTab == WorkspaceTab.Inbox) inboxView.EnsureSynced();
        }
        if (reviewView != null && source is ChangeSource.Tasks or ChangeSource.Settings or ChangeSource.Unknown)
        {
            reviewView.MarkDirty();
            if (IsVisible && activeTab == WorkspaceTab.Review) reviewView.EnsureSynced();
        }
    }

    void SwitchTo(WorkspaceTab tab)
    {
        var from = activeTab;
        activeTab = tab;
        var buttons = Nav.Children.OfType<RadioButton>().ToList();
        var at = tab == WorkspaceTab.Inbox ? 0 : (int)tab; // 收件匣算在首頁底下
        var inNav = at < buttons.Count;
        if (inNav) buttons[at].IsChecked = true;
        else foreach (var b in buttons) b.IsChecked = false;
        Motion.To(NavMarkBox, OpacityProperty, inNav ? 1 : 0, 140);

        mascot.SetCompact(tab != WorkspaceTab.Home, IsLoaded);

        UserControl view = tab switch
        {
            WorkspaceTab.Home => EnsureHomeView(),
            WorkspaceTab.Calendar => EnsureCalendarView(),
            WorkspaceTab.Kanban => EnsureKanbanView(),
            WorkspaceTab.Board => EnsureBoardView(),
            WorkspaceTab.Sticky => EnsureStickyView(),
            WorkspaceTab.Inbox => EnsureInboxView(),
            WorkspaceTab.Review => EnsureReviewView(),
            _ => EnsureTimelineView(),
        };
        if (PageHost.Children.Count == 1 && PageHost.Children[0] == view) return;

        PageHost.Children.Clear();
        PageHost.Children.Add(view);
        ((IWorkspaceTabView)view).EnsureSynced();

        // 標記滑到新位置，頁面朝同一個方向進場
        if (inNav) Motion.To(NavMark, TranslateTransform.YProperty, at * 48, 240);
        if (IsLoaded) Motion.Slide(view, 0, tab > from ? 28 : -28);
    }

    HomeView EnsureHomeView() => homeView ??= new HomeView
    {
        OpenInbox = () => SwitchTo(WorkspaceTab.Inbox),
        OpenTimeline = () => SwitchTo(WorkspaceTab.Timeline),
        Search = Search,
        DayPicked = ShowDay,
    };

    TimelineView EnsureTimelineView() => timelineView ??= new TimelineView
    {
        DayShown = day =>
        {
            shownDay = day;
            SyncCalendar();
        },
    };

    KanbanView EnsureKanbanView() => kanbanView ??= new KanbanView();

    CalendarView EnsureCalendarView() => calendarView ??= new CalendarView
    {
        DayPicked = ShowDay,
    };

    CanvasBoardView EnsureBoardView() => boardView ??= new CanvasBoardView();
    StickyBoardView EnsureStickyView() => stickyView ??= new StickyBoardView();
    InboxView EnsureInboxView() => inboxView ??= new InboxView { Back = () => SwitchTo(WorkspaceTab.Home) };
    WeeklyReviewView EnsureReviewView() => reviewView ??= new WeeklyReviewView();

    void NavClick(object sender, RoutedEventArgs e) => SwitchTo((WorkspaceTab)Nav.Children.IndexOf((UIElement)sender));
    void SettingsClick(object sender, RoutedEventArgs e)
    {
        ((RadioButton)sender).IsChecked = false;
        SettingsWindow.Open();
    }
    void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void MaxRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void CloseWindowClick(object sender, RoutedEventArgs e) => Close();

    void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        SavePlacement();
        boardView?.FlushSave();
        Hub.Save();

        if (!forceClosing && Settings.Current.WorkspaceHideOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
    }

    void OnWindowClosed(object? sender, EventArgs e)
    {
        savePlacementTimer.Stop();
        Hub.ChangedWithSource -= OnHubChanged;
        mascot.Close();
        homeView = null;
        timelineView = null;
        kanbanView = null;
        calendarView = null;
        boardView = null;
        stickyView = null;
        inboxView = null;
        reviewView = null;
        instance = null;
    }
}

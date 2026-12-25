using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskHub;

// The single DeskHub window: month calendar, 待辦池 / 隨手記 on the left; the day, its events, the board and the input line on the right.
public partial class MainWindow : Window
{
    internal const string DragFormat = "DeskHub.Task";
    const string Hint = "提示：! 截止日、# 類型或隨手記、@ 日曆行程、~ 重複；打出符號會跳出選項，Tab 或 Enter 套用。";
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
        DataObject.AddPastingHandler(InputBox, InputPasting);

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
        Hub.ChangedWithSource += source =>
        {
            if (source is ChangeSource.Notes or ChangeSource.Unknown && editingNoteId == null) RenderNotes();
        };
        GoogleCalendarService.StateChanged += RenderGooglePill;
        Render();
        RenderNotes();
        ShowHint(null);
    }

    static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    static CornerRadius RadiusRes(string key) => (CornerRadius)Application.Current.Resources[key];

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
        RenderRoutines();
        RenderBoard();
        RenderBacklog();
        RenderGooglePill();
        if (!hintTimer.IsEnabled) ShowHint(null);
    }
}

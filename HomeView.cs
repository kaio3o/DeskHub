using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskHub;

// 首頁：現在該做什麼。每區只列幾筆，完整內容回到各自的頁面。上方留白給 Mascot，內容從它後面捲過去。
sealed class HomeView : UserControl, IWorkspaceTabView
{
    const int MaxToday = 5, MaxEvents = 3, MaxInbox = 3, MaxBoards = 2, MaxNotes = 2;
    const double HeadRoom = 142;

    readonly QuickInput input = new();
    readonly TextBlock hint = new() { FontSize = 12, Margin = new Thickness(6, 6, 0, 0) };
    readonly TimeAxis axis = new();
    readonly StackPanel today = new(), inbox = new(), recent = new();
    readonly StackPanel page = new() { MaxWidth = 1080 };
    readonly Border edge = new() { Height = HeadRoom, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Margin = new Thickness(0, 0, 14, 0) };
    readonly DispatcherTimer minute = new() { Interval = TimeSpan.FromMinutes(1) };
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

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 18) };
        void Add(string text, string glyph, Action go, string tip)
        {
            var button = Ui.Btn(text, glyph, go, "WsGhost", tip);
            button.Margin = new Thickness(4, 0, 4, 0);
            buttons.Children.Add(button);
        }
        Add("新隨手記", "\uE70B", () => { input.InputBox.Text = "#記 "; input.FocusBox(); }, "在輸入列寫一則隨手記");
        Add("搜尋", "\uE721", () => Search?.Invoke(), "搜尋任務、隨手記和白板（Ctrl+K）");
        Add("規劃今天", "\uE73E", DailyPlan.Open, "從待辦池挑今天要做的事");
        Add("截圖轉文字", "\uE8C6", ImageText.CaptureToNote, "把剪貼簿裡的截圖存成文字隨手記");

        axis.DayPicked = day => DayPicked?.Invoke(day);
        var right = new StackPanel { Children = { inbox, recent } };
        Grid.SetColumn(right, 2);
        var columns = new Grid
        {
            Margin = new Thickness(0, 26, 0, 0),
            ColumnDefinitions = { new() { Width = new GridLength(3, GridUnitType.Star) }, new() { Width = new GridLength(24) }, new() { Width = new GridLength(2, GridUnitType.Star) } },
            Children = { today, right },
        };
        foreach (var part in new UIElement[] { input, hint, buttons, axis, columns }) page.Children.Add(part);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page };
        Motion.SetSmoothWheel(scroll, true);
        Content = new Grid { Children = { scroll, edge } };

        minute.Tick += (_, _) => { MarkDirty(); EnsureSynced(); }; // 現在線、逾期和已經結束的行程會隨時間變
        IsVisibleChanged += (_, _) =>
        {
            minute.IsEnabled = IsVisible;
            if (IsVisible) { MarkDirty(); EnsureSynced(); }
        };
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        var solid = Ui.Res("WsBase") is SolidColorBrush b ? b.Color : Color.FromRgb(0x14, 0x12, 0x19);
        Color At(byte alpha) => Color.FromArgb(alpha, solid.R, solid.G, solid.B);
        edge.Background = new LinearGradientBrush([new(At(0xF4), 0), new(At(0xE8), 0.75), new(At(0), 1)], 90);
        edge.Visibility = Settings.Current.ShowMascot ? Visibility.Visible : Visibility.Collapsed;
        page.Margin = new Thickness(32, Settings.Current.ShowMascot ? HeadRoom : 12, 32, 40);
        _ = GoogleCalendarService.EnsureRangeAsync(DateTime.Today, DateTime.Today.AddDays(14));
        axis.Render();
        RenderToday();
        RenderInbox();
        RenderRecent();
    }

    // 今天要處理的：逾期、今天到期，或每日規劃挑在今天的。
    internal static List<TodoTask> TodayTasks() =>
        [.. Hub.LiveTasks.Where(t => !t.IsDone && !t.RepeatedToday && (t.DueDate?.Date <= DateTime.Today || t.PlannedFor?.Date == DateTime.Today))
            .OrderBy(t => t.DueDate ?? DateTime.Today).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue)];

    void RenderToday()
    {
        today.Children.Clear();
        today.Children.Add(Heading("今天", Ui.Btn("看時間線", null, () => OpenTimeline?.Invoke(), "WsGhost")));
        var events = Hub.EventsOn(DateTime.Today).Where(e => e.IsAllDay || e.End > DateTime.Now).ToList();
        var tasks = TodayTasks();
        var fewEvents = events.Take(MaxEvents).ToList();
        var fewTasks = tasks.Take(MaxToday - fewEvents.Count).ToList();
        foreach (var ev in fewEvents) today.Children.Add(TimelineView.BuildEventCard(ev));
        foreach (var task in fewTasks) today.Children.Add(TimelineView.BuildTaskCard(task));
        var left = events.Count + tasks.Count - fewEvents.Count - fewTasks.Count;
        if (events.Count + tasks.Count == 0) today.Children.Add(Quiet("今天沒有要處理的事。"));
        else if (left > 0) today.Children.Add(Quiet($"還有 {left} 項"));
    }

    void RenderInbox()
    {
        inbox.Children.Clear();
        var all = InboxView.AllInbox();
        if (all.Count == 0) return;
        inbox.Children.Add(Heading($"收件匣 {all.Count}", Ui.Btn("看全部", null, () => OpenInbox?.Invoke(), "WsGhost")));
        foreach (var task in all.OrderByDescending(t => t.CreatedAt).Take(MaxInbox))
        {
            Button Move(string name, bool backlog, string tip) => Ui.Btn(name, null, () =>
            {
                InboxView.ApplyMove(task, backlog, today: !backlog);
                Hub.Commit(ChangeSource.Tasks);
            }, "WsGhost", tip);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { Move("今日", false, "設為今天截止並收入看板"), Move("待辦池", true, "收入待辦池") } };
            DockPanel.SetDock(actions, Dock.Right);
            inbox.Children.Add(Card(new DockPanel { Children = { actions, Two(task.Title, InboxView.SourceLabel(task.Source)) } }));
        }
        inbox.Children.Add(new Border { Height = 18 });
    }

    void RenderRecent()
    {
        recent.Children.Clear();
        var boards = BoardStore.LoadIndex().Where(b => !b.Shelved).OrderByDescending(b => b.UpdatedAt).Take(MaxBoards).ToList();
        var notes = Hub.LiveNotes.Where(n => n.Pinned).OrderByDescending(n => n.CreatedAt).Take(MaxNotes).ToList();
        if (boards.Count + notes.Count == 0) return;
        recent.Children.Add(Heading("最近使用"));
        foreach (var board in boards) recent.Children.Add(Card(Two(board.Name, $"白板 · {board.UpdatedAt:M/d HH:mm} 改過"), () => WorkspaceWindow.ShowBoardNode(board.Id, null)));
        foreach (var note in notes)
        {
            var lines = $"{note.Title}\n{note.Content}".Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            recent.Children.Add(Card(Two(lines.FirstOrDefault() ?? "空白隨手記", lines.Length > 1 ? lines[1] : "釘選的隨手記"), () => WorkspaceWindow.ShowNote(note)));
        }
    }

    internal static DockPanel Heading(string text, UIElement? right = null)
    {
        var title = new TextBlock { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var row = new DockPanel { MinHeight = 34, Margin = new Thickness(0, 0, 0, 8), LastChildFill = false };
        row.Children.Add(title);
        if (right == null) return row;
        DockPanel.SetDock(right, Dock.Right);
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

    static Border Card(UIElement child, Action? go = null)
    {
        var card = new Border { CornerRadius = new CornerRadius(12), Background = Ui.Res("CardBrush"), BorderBrush = Ui.Res("CardBorder"), BorderThickness = new Thickness(1), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 8), Child = child };
        if (go == null) return card;
        card.Cursor = Cursors.Hand;
        card.MouseLeftButtonUp += (_, _) => go();
        return card;
    }
}

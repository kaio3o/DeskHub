using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 白板左側的待辦清單：挑任務放上白板，也可以直接新增或勾選完成
sealed partial class CanvasBoardView
{
    readonly StackPanel backlogDrawerList = new() { Margin = new Thickness(0, 0, 6, 0) };
    readonly TextBlock backlogCount = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0) };
    readonly TextBox backlogInput = new() { Tag = "新增待辦，可加 !日期 #進行中", ToolTip = "按 Enter 加入，語法和桌面層的輸入列相同", FontSize = 13, Margin = new Thickness(2, 0, 2, 12) };
    readonly Border backlogDrawer;
    Button backlogButton = null!;
    Button? backlogCleanupBtn;
    Point? backlogPress;

    Border BuildBacklogDrawer()
    {
        var title = new TextBlock { Text = "待辦", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        backlogCount.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        var close = Ui.Btn(null, "\uE711", ToggleBacklog, "WsGhost", "關閉待辦清單");
        DockPanel.SetDock(close, Dock.Right);
        backlogCleanupBtn = Ui.Btn(null, "\uE74D", () =>
        {
            BacklogCleanup.Open(Window.GetWindow(this));
            RenderBacklogDrawer();
        }, "WsGhost", "整理過期待辦池");
        DockPanel.SetDock(backlogCleanupBtn, Dock.Right);
        var header = new DockPanel { LastChildFill = false, Margin = new Thickness(6, 0, 0, 8), Children = { close, backlogCleanupBtn, title, backlogCount } };

        AutomationProperties.SetName(backlogInput, "新增待辦");
        backlogInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) ToggleBacklog();
            else if (e.Key == Key.Enter) AddToBacklog();
            else return;
            e.Handled = true;
        };
        var hint = new TextBlock { Text = "點一下放到畫面中央，或拖到想放的位置", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 10, 6, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = backlogDrawerList };
        Motion.SetSmoothWheel(scroll, true);

        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(backlogInput, Dock.Top);
        DockPanel.SetDock(hint, Dock.Bottom);
        var drawer = Ui.Float(new DockPanel { Children = { header, backlogInput, hint, scroll } }, 18, 12);
        drawer.SetResourceReference(Border.BackgroundProperty, "DialogPanel"); // 不透明，才不會和後面的節點混在一起
        drawer.Width = 296;
        drawer.Margin = new Thickness(20, 100, 0, 84);
        drawer.HorizontalAlignment = HorizontalAlignment.Left;
        drawer.VerticalAlignment = VerticalAlignment.Top;
        drawer.Visibility = Visibility.Collapsed;
        return drawer;
    }

    void ToggleBacklog()
    {
        var open = backlogDrawer.Visibility != Visibility.Visible;
        backlogDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        backlogButton.Style = Ui.Style(open ? "WsActive" : "WsGhost");
        if (!open) { viewport.Focus(); return; }
        RenderBacklogDrawer();
        Motion.Slide(backlogDrawer, -32, 0);
    }

    async void AddToBacklog()
    {
        if (backlogInput.Text.Trim().Length == 0) return;
        var entry = QuickEntry.Parse("#待辦池 " + backlogInput.Text); // 這裡預設進待辦池，後面打的 # 會蓋過它
        if (entry.Title.Length == 0) { SetStatus("請先輸入內容。"); return; }
        if (entry.Note)
        {
            Hub.Notes.Add(new NoteItem { Content = entry.Title });
            backlogInput.Clear();
            Hub.Commit(ChangeSource.Notes, triggerSync: false);
            SetStatus($"已記下「{entry.Title}」。");
            return;
        }
        if (entry.IsEvent)
        {
            backlogInput.IsEnabled = false;
            var (ok, message) = await GoogleCalendarService.CreateEventAsync(entry.Title, entry.EventStart!.Value, entry.EventEnd!.Value);
            backlogInput.IsEnabled = true;
            if (ok) backlogInput.Clear();
            SetStatus(ok ? $"已新增行程「{entry.Title}」。" : message);
            return;
        }
        var task = entry.ToTask();
        Hub.Tasks.Add(task);
        backlogInput.Clear();
        Hub.Commit(ChangeSource.Tasks);
        RenderBacklogDrawer();
        backlogDrawerList.Children.OfType<Border>().FirstOrDefault(r => ReferenceEquals(r.Tag, task))?.BringIntoView();
    }

    // 還沒放上來的排前面、依截止日排序；已經在這塊白板上的放最後，點了是移到那個節點。
    void RenderBacklogDrawer()
    {
        backlogDrawerList.Children.Clear();
        var here = board.Nodes.Select(n => n.LinkedTaskId).ToHashSet();
        var tasks = Hub.LiveTasks.Where(t => !t.IsDone).OrderBy(t => t.DueDate ?? DateTime.MaxValue).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue).ThenBy(t => t.InBacklog).ToList();
        var (placed, waiting) = (tasks.Where(t => here.Contains(t.Id)).ToList(), tasks.Where(t => !here.Contains(t.Id)).ToList());
        backlogCount.Text = tasks.Count.ToString();
        if (backlogCleanupBtn != null)
        {
            var staleCount = BacklogCleanup.CountStale();
            backlogCleanupBtn.Visibility = staleCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            backlogCleanupBtn.ToolTip = $"有 {staleCount} 項超過 {BacklogCleanup.DefaultDays} 天未處理，點擊整理待辦池";
            backlogCleanupBtn.Foreground = Ui.Res("Accent");
        }

        var boards = BoardStore.TaskBoards();
        if (waiting.Count == 0) backlogDrawerList.Children.Add(DrawerText(tasks.Count == 0 ? "沒有未完成的任務，在上面輸入就能新增。" : "未完成的任務都在這塊白板上了。", 13, new Thickness(6, 2, 6, 6)));
        foreach (var task in waiting) backlogDrawerList.Children.Add(BuildBacklogRow(task, false, boards.TryGetValue(task.Id, out var b) ? b.Name : null));
        if (placed.Count == 0) return;
        backlogDrawerList.Children.Add(DrawerText($"已在這塊白板上（{placed.Count}）", 12, new Thickness(6, 14, 6, 6)));
        foreach (var task in placed) backlogDrawerList.Children.Add(BuildBacklogRow(task, true, null));
    }

    static TextBlock DrawerText(string text, double size, Thickness margin) =>
        new() { Text = text, FontSize = size, Foreground = Ui.Res("Subtle"), TextWrapping = TextWrapping.Wrap, Margin = margin };

    Border BuildBacklogRow(TodoTask task, bool placed, string? otherBoard)
    {
        var check = new CheckBox { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0), ToolTip = "標示完成" };
        AutomationProperties.SetName(check, $"完成「{task.Title}」");
        check.Click += (_, _) =>
        {
            KanbanView.Move(task, 2);
            RenderBacklogDrawer();
            SetStatus($"已完成「{task.Title}」，要取消可以到看板頁。");
        };

        var text = new StackPanel { Children = { new TextBlock { Text = task.Title, FontSize = 13.5, Foreground = Ui.Res(placed ? "Subtle" : "Text"), TextWrapping = TextWrapping.Wrap } } };
        var facts = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        void Fact(string s, string color) => facts.Children.Add(new TextBlock { Text = s, FontSize = 12, Foreground = Ui.Res(color), Margin = new Thickness(0, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 });
        if (task.DueDate != null) { var (s, color) = KanbanView.DueText(task); Fact(s, color); }
        if (!task.InBacklog && task.Column == 1) Fact("進行中", "Accent");
        if (otherBoard != null) Fact($"在「{otherBoard}」", "Subtle");
        if (facts.Children.Count > 0) text.Children.Add(facts);

        var row = new Border
        {
            Tag = task,
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 8, 8, 8),
            Cursor = Cursors.Hand,
            ToolTip = placed ? "移到這個節點" : "點一下放到畫面中央，或拖到想放的位置",
            Child = new DockPanel { Children = { check, text } },
        };
        AutomationProperties.SetName(row, task.Title);
        row.MouseEnter += (_, _) => row.Background = Ui.Res("AccentSoft");
        row.MouseLeave += (_, _) => { row.Background = Brushes.Transparent; backlogPress = null; };
        row.MouseLeftButtonDown += (_, e) => { backlogPress = e.GetPosition(this); e.Handled = true; };
        row.MouseLeftButtonUp += (_, _) =>
        {
            if (backlogPress == null) return;
            backlogPress = null;
            AddOrFocusTaskNode(task);
        };
        row.MouseMove += (_, e) =>
        {
            if (placed || backlogPress is not Point p || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - p;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            backlogPress = null;
            row.Opacity = 0.45;
            DragDrop.DoDragDrop(row, new DataObject(MainWindow.DragFormat, task.Id), DragDropEffects.Copy | DragDropEffects.Move);
            row.Opacity = 1;
        };
        return row;
    }
}

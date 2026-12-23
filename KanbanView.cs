using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 看板頁：與桌面層同一份任務，多了待辦池欄、備註、步驟、所在白板與完整的已完成紀錄。
sealed class KanbanView : UserControl, IWorkspaceTabView
{
    const int Backlog = -1;
    const int DoneLimit = 60;
    static readonly (int Column, string Name, string Empty)[] Columns =
    [
        (Backlog, "待辦池", "還沒決定何時做的事放這裡"),
        (0, "待處理", "把卡片拖過來，或按右上角新增"),
        (1, "進行中", "把正在做的事拖過來"),
        (2, "已完成", "完成的任務會留在這裡"),
    ];

    readonly StackPanel[] lists = new StackPanel[4];
    readonly TextBlock[] counts = new TextBlock[4];
    bool dirty = true;
    Point? pressAt;

    public KanbanView()
    {
        var grid = new Grid { Margin = new Thickness(20, 8, 12, 20), MinWidth = 860 };
        for (var i = 0; i < Columns.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var column = BuildColumn(i);
            Grid.SetColumn(column, i);
            grid.Children.Add(column);
        }
        var host = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = grid,
        };
        host.SizeChanged += (_, e) => grid.Width = Math.Max(grid.MinWidth, e.NewSize.Width - 32); // 捲動區內 * 欄會依內容伸縮，給定寬度才會等寬
        Content = host;
    }

    Border BuildColumn(int i)
    {
        var (column, name, _) = Columns[i];
        var header = new DockPanel { Margin = new Thickness(6, 0, 0, 10), MinHeight = 30, LastChildFill = false };
        header.Children.Add(new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res(column == 1 ? "Accent" : "Text"), VerticalAlignment = VerticalAlignment.Center });
        counts[i] = new TextBlock { FontSize = 13, Foreground = Ui.Res("Faint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0) };
        header.Children.Add(counts[i]);
        if (column != 2)
        {
            var add = Ui.Btn(null, "\uE710", () => Add(column), "WsGhost", $"新增到「{name}」");
            DockPanel.SetDock(add, Dock.Right);
            header.Children.Add(add);
        }
        DockPanel.SetDock(header, Dock.Top);

        lists[i] = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = lists[i] };
        Motion.SetSmoothWheel(scroll, true);
        var border = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = Ui.Res("WsRail"),
            BorderBrush = Ui.Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 12, 4, 8),
            Margin = new Thickness(0, 0, 12, 0),
            AllowDrop = true,
            Child = new DockPanel { Children = { header, scroll } },
        };
        border.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(MainWindow.DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects != DragDropEffects.None) border.BorderBrush = Ui.Res("Accent");
            e.Handled = true;
        };
        border.DragLeave += (_, _) => border.BorderBrush = Ui.Res("Divider");
        border.Drop += (_, e) =>
        {
            border.BorderBrush = Ui.Res("Divider");
            if (MainWindow.TaskFrom(e) is TodoTask task) Move(task, column);
        };
        return border;
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        var boards = BoardStore.TaskBoards();
        for (var i = 0; i < Columns.Length; i++)
        {
            var column = Columns[i].Column;
            var tasks = Hub.Tasks.Where(t => column == Backlog ? t.InBacklog && !t.IsDone : column == 2 ? t.IsDone : !t.InBacklog && t.Column == column);
            var ordered = (column == 2 ? tasks.OrderByDescending(t => t.CompletedAt) : tasks.OrderBy(t => t.DueDate ?? DateTime.MaxValue)).ToList();
            counts[i].Text = ordered.Count.ToString();
            lists[i].Children.Clear();
            foreach (var task in ordered.Take(column == 2 ? DoneLimit : int.MaxValue))
                lists[i].Children.Add(BuildCard(task, boards.TryGetValue(task.Id, out var b) ? b.Name : null));
            if (ordered.Count == 0) lists[i].Children.Add(Note(Columns[i].Empty));
            else if (column == 2 && ordered.Count > DoneLimit) lists[i].Children.Add(Note($"只列出最近 {DoneLimit} 項"));
        }
    }

    static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 12.5, Foreground = Ui.Res("Faint"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(8, 18, 8, 18),
    };

    Border BuildCard(TodoTask task, string? boardName)
    {
        var doing = !task.InBacklog && task.Column == 1;
        var check = new CheckBox { IsChecked = task.IsDone, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0), ToolTip = task.IsDone ? "取消完成" : "標示完成" };
        check.Click += (_, _) => Move(task, check.IsChecked == true ? 2 : 0);
        var title = new TextBlock
        {
            Text = task.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Ui.Res(task.IsDone ? "Faint" : "Text"),
            TextDecorations = task.IsDone ? TextDecorations.Strikethrough : null,
        };
        var menu = BuildMenu(task);
        Border card = null!;
        var more = Ui.Btn(null, "\uE712", () => { menu.PlacementTarget = card; menu.IsOpen = true; }, "WsGhost", "任務操作");
        more.Height = more.MinWidth = 26;
        more.VerticalAlignment = VerticalAlignment.Top;
        more.Margin = new Thickness(4, -4, -6, 0);
        var head = new DockPanel();
        DockPanel.SetDock(more, Dock.Right);
        head.Children.Add(check);
        head.Children.Add(more);
        head.Children.Add(title);

        var stack = new StackPanel { Children = { head } };
        if (!string.IsNullOrWhiteSpace(task.Note))
            stack.Children.Add(new TextBlock
            {
                Text = task.Note.Trim(), FontSize = 12.5, LineHeight = 18, MaxHeight = 54, Foreground = Ui.Res("Subtle"),
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 7, 0, 0),
            });
        if (!task.IsDone)
            foreach (var step in task.Steps)
            {
                var box = new CheckBox { IsChecked = step.Done, Margin = new Thickness(0, 7, 0, 0), Content = new TextBlock { Text = step.Name, FontSize = 12.5, Foreground = Ui.Res("Subtle"), TextWrapping = TextWrapping.Wrap } };
                box.Click += (_, _) => { step.Done = box.IsChecked == true; Hub.Commit(ChangeSource.Tasks); };
                stack.Children.Add(box);
            }

        var facts = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
        void Fact(string glyph, string text, string color = "Subtle")
        {
            var g = Ui.Glyph(glyph, 12, Ui.Res(color));
            g.Margin = new Thickness(0, 0, 5, 0);
            facts.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 14, 3),
                Children = { g, new TextBlock { Text = text, FontSize = 12, Foreground = Ui.Res(color), MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis } },
            });
        }
        if (task.IsDone) { if (task.CompletedAt is DateTime at) Fact("\uE73E", $"{at:M月d日 HH:mm} 完成"); }
        else if (task.DueDate is DateTime due)
        {
            var (text, color) = DueText(due);
            Fact("\uE787", text, color);
        }
        if (task.Steps.Count > 0) Fact("\uE9D5", $"{task.Steps.Count(s => s.Done)}／{task.Steps.Count} 步");
        if (task.Attachments.Count > 0) Fact("\uE723", $"{task.Attachments.Count} 個附件");
        if (boardName != null) Fact("\uF003", boardName);
        if (facts.Children.Count > 0) stack.Children.Add(facts);

        card = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = Ui.Res(doing ? "WsDoingBg" : "CardBrush"),
            BorderBrush = Ui.Res(doing ? "PanelBorder" : "CardBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 12, 13, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Cursor = Cursors.Hand,
            ContextMenu = menu,
            Child = stack,
        };
        System.Windows.Automation.AutomationProperties.SetName(card, task.Title);
        // 點一下開白板，拖曳換欄
        card.MouseLeftButtonDown += (_, e) => pressAt = e.GetPosition(this);
        card.MouseLeftButtonUp += (_, _) =>
        {
            if (pressAt == null) return;
            pressAt = null;
            WorkspaceWindow.OpenTask(task);
        };
        card.MouseMove += (_, e) =>
        {
            if (pressAt is not Point p || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - p;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            pressAt = null;
            card.Opacity = 0.45;
            DragDrop.DoDragDrop(card, new DataObject(MainWindow.DragFormat, task.Id), DragDropEffects.Move);
            card.Opacity = 1;
        };
        card.MouseEnter += (_, _) => card.BorderBrush = Ui.Res("Accent");
        card.MouseLeave += (_, _) => { card.BorderBrush = Ui.Res(doing ? "PanelBorder" : "CardBorder"); pressAt = null; };
        return card;
    }

    internal static (string Text, string Color) DueText(DateTime due)
    {
        var days = (due.Date - DateTime.Today).Days;
        return (days switch { < 0 => $"{due:M月d日}，逾期 {-days} 天", 0 => "今天截止", 1 => "明天截止", <= 14 => $"{due:M月d日}，剩 {days} 天", _ => $"{due:M月d日}" },
            days < 0 ? "Error" : days <= 1 ? "Accent" : "Subtle");
    }

    ContextMenu BuildMenu(TodoTask task)
    {
        var menu = Ui.Menu();
        menu.Item("開啟白板", "\uF003", () => WorkspaceWindow.OpenTask(task));
        menu.Item("編輯", "\uE70F", () => Edit(task, "編輯任務", "儲存"));
        menu.Items.Add(new Separator());
        foreach (var (column, name, _) in Columns)
            if (column != (task.InBacklog && !task.IsDone ? Backlog : task.Column))
                menu.Item($"移到{name}", "\uE72A", () => Move(task, column));
        menu.Items.Add(new Separator());
        menu.Item("刪除", "\uE74D", () =>
        {
            if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(Window.GetWindow(this), "刪除任務", $"「{task.Title}」會被刪除，無法復原。")) return;
            Hub.QueueGoogleDelete(task);
            Hub.Tasks.Remove(task);
            Hub.Commit(ChangeSource.Tasks);
        }, danger: true);
        return menu;
    }

    internal static void Move(TodoTask task, int column)
    {
        task.InBacklog = column == Backlog;
        task.SetColumn(Math.Max(0, column));
        Hub.Commit(ChangeSource.Tasks);
    }

    void Add(int column)
    {
        var task = new TodoTask { InBacklog = column == Backlog, Column = Math.Max(0, column) };
        Edit(task, "新增任務", "新增");
    }

    // 新任務與編輯共用；標題空白就當作取消。
    void Edit(TodoTask task, string heading, string okText)
    {
        var title = new TextBox { Text = task.Title, Margin = new Thickness(0, 0, 0, 14) };
        var note = new TextBox { Text = task.Note, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 176, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var left = new StackPanel { Children = { Dialogs.Text("標題", 6), title, Dialogs.Text("備註", 6), note } };

        var calendar = new Calendar { SelectedDate = task.DueDate?.Date, DisplayDate = task.DueDate ?? DateTime.Today, FirstDayOfWeek = DayOfWeek.Monday };
        calendar.PreviewMouseUp += (_, _) => { if (Mouse.Captured is System.Windows.Controls.Primitives.CalendarItem) Mouse.Capture(null); }; // Calendar 會抓著滑鼠不放，下一次點擊會失效
        var clear = Ui.Btn("沒有期限", null, () => calendar.SelectedDate = null, "WsGhost");
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        clear.Margin = new Thickness(0, 6, 0, 0);
        var right = new StackPanel { Width = 240, Margin = new Thickness(20, 0, 0, 0), Children = { Dialogs.Text("截止日", 6), calendar, clear } };
        DockPanel.SetDock(right, Dock.Right);

        if (!Dialogs.Show(Window.GetWindow(this), heading, new DockPanel { Children = { right, left } }, okText, focus: title, width: 580)) return;
        if (title.Text.Trim() is not { Length: > 0 } text) return;
        task.Title = text;
        task.Note = note.Text.Trim();
        task.DueDate = calendar.SelectedDate;
        if (!Hub.Tasks.Contains(task)) Hub.Tasks.Add(task);
        Hub.Commit(ChangeSource.Tasks);
    }
}

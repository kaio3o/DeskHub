using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 看板頁：與桌面層同一份任務，多了待辦池欄、備註、步驟、所在白板與完整的已完成紀錄。
sealed class KanbanView : UserControl, IWorkspaceTabView
{
    internal const int Backlog = -1;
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
        var root = new DockPanel();
        var bar = BuildFilterBar();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(host);
        Content = root;
    }

    #region 篩選

    static readonly (string Name, Func<TodoTask, bool> Match)[] DueFilters =
    [
        ("全部", _ => true),
        ("已逾期", t => t.IsOverdue),
        ("今天", t => t.DueDate?.Date == DateTime.Today),
        ("7 天內", t => t.DueDate?.Date is DateTime d && d >= DateTime.Today && d <= DateTime.Today.AddDays(7)),
        ("沒有截止日", t => t.DueDate == null),
    ];

    readonly TextBox queryBox = new() { Width = 200, Padding = new Thickness(6, 5, 6, 5), FontSize = 12.5, MinHeight = 30, Tag = "篩選標題或備註", Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    int dueFilter;
    string? colorFilter; // null 是全部
    string? boardFilter; // 白板 ID，null 是全部，"" 是不在任何白板上
    Action paintFilters = () => { };
    Button? cleanupBtn;

    bool Matches(TodoTask task, Dictionary<string, (string BoardId, string Name)> boards)
    {
        var query = queryBox.Text.Trim();
        return (task.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || task.Note.Contains(query, StringComparison.OrdinalIgnoreCase))
            && DueFilters[dueFilter].Match(task)
            && (colorFilter == null || task.ColorTag == colorFilter)
            && (boardFilter == null || boardFilter == (boards.TryGetValue(task.Id, out var b) ? b.BoardId : ""));
    }

    UIElement BuildFilterBar()
    {
        System.Windows.Automation.AutomationProperties.SetName(queryBox, "篩選任務");
        queryBox.TextChanged += (_, _) => Refilter();
        var icon = Ui.Glyph("\uE721", 13);
        icon.Margin = new Thickness(10, 0, 2, 0);
        var search = Ui.Float(new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, queryBox } }, 17, 1);
        search.Margin = new Thickness(0, 0, 8, 6);
        var bar = new WrapPanel { Margin = new Thickness(20, 6, 20, 4), Children = { search } };

        // 選單每次打開才列出選項，顏色和白板才會是最新的
        Button Pick(Action<ContextMenu> fill)
        {
            Button button = null!;
            button = Ui.Btn("", null, () =>
            {
                var menu = Ui.Menu();
                fill(menu);
                menu.PlacementTarget = button;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                menu.IsOpen = true;
            });
            button.Margin = new Thickness(0, 0, 8, 6);
            bar.Children.Add(button);
            return button;
        }
        var due = Pick(menu =>
        {
            for (var i = 0; i < DueFilters.Length; i++)
            {
                var index = i;
                menu.Item(DueFilters[i].Name, i == dueFilter ? "\uE73E" : "", () => { dueFilter = index; Refilter(); });
            }
        });
        var color = Pick(menu =>
        {
            menu.Item("全部", colorFilter == null ? "\uE73E" : "", () => { colorFilter = null; Refilter(); });
            foreach (var key in Hub.Tasks.Select(t => t.ColorTag).Append(colorFilter ?? "").Distinct().Order())
                menu.Item(CanvasBoardView.ColorName(key), colorFilter == key ? "\uE73E" : "", () => { colorFilter = key; Refilter(); });
        });
        var board = Pick(menu =>
        {
            menu.Item("全部", boardFilter == null ? "\uE73E" : "", () => { boardFilter = null; Refilter(); });
            menu.Item("不在白板上", boardFilter == "" ? "\uE73E" : "", () => { boardFilter = ""; Refilter(); });
            foreach (var (id, name) in BoardStore.TaskBoards().Values.Distinct().OrderBy(b => b.Name))
                menu.Item(name, boardFilter == id ? "\uE73E" : "", () => { boardFilter = id; Refilter(); });
        });
        var clear = Ui.Btn("清除篩選", "\uE711", () =>
        {
            (dueFilter, colorFilter, boardFilter) = (0, null, null);
            queryBox.Clear();
            Refilter();
        }, "WsGhost");
        clear.Margin = new Thickness(0, 0, 8, 6);
        bar.Children.Add(clear);

        cleanupBtn = Ui.Btn("整理待辦池", "\uE74D", () => BacklogCleanup.Open(Window.GetWindow(this)), "WsGhost", "檢視並整理超過 14 天未處理的待辦池任務");
        cleanupBtn.Margin = new Thickness(0, 0, 0, 6);
        bar.Children.Add(cleanupBtn);

        void Label(Button button, string text, bool on)
        {
            ((TextBlock)((StackPanel)button.Content).Children[0]).Text = text;
            button.Style = Ui.Style(on ? "WsActive" : "WsPill");
            System.Windows.Automation.AutomationProperties.SetName(button, text);
        }
        paintFilters = () =>
        {
            Label(due, "截止日：" + DueFilters[dueFilter].Name, dueFilter > 0);
            Label(color, "顏色：" + (colorFilter == null ? "全部" : CanvasBoardView.ColorName(colorFilter)), colorFilter != null);
            var name = boardFilter switch { null => "全部", "" => "不在白板上", _ => BoardStore.TaskBoards().Values.FirstOrDefault(b => b.BoardId == boardFilter).Name ?? "（已不存在）" };
            Label(board, "白板：" + name, boardFilter != null);
            clear.Visibility = Filtering ? Visibility.Visible : Visibility.Collapsed;
            if (cleanupBtn != null)
            {
                var staleCount = BacklogCleanup.CountStale();
                var textBlock = ((StackPanel)cleanupBtn.Content).Children.OfType<TextBlock>().Last();
                textBlock.Text = staleCount > 0 ? $"整理待辦池（{staleCount}）" : "整理待辦池";
                cleanupBtn.Style = Ui.Style(staleCount > 0 ? "WsActive" : "WsGhost");
                System.Windows.Automation.AutomationProperties.SetName(cleanupBtn, textBlock.Text);
            }
        };
        return bar;
    }

    bool Filtering => dueFilter > 0 || colorFilter != null || boardFilter != null || queryBox.Text.Trim().Length > 0;

    void Refilter()
    {
        dirty = true;
        EnsureSynced();
    }

    #endregion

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
        paintFilters();
        for (var i = 0; i < Columns.Length; i++)
        {
            var column = Columns[i].Column;
            var tasks = Hub.LiveTasks.Where(t => Matches(t, boards)).Where(t => column == Backlog ? t.InBacklog && !t.IsDone : column == 2 ? t.IsDone : !t.InBacklog && t.Column == column);
            var ordered = (column == 2 ? tasks.OrderByDescending(t => t.CompletedAt) : tasks.OrderBy(t => t.DueDate ?? DateTime.MaxValue).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue)).ToList();
            counts[i].Text = ordered.Count.ToString();
            lists[i].Children.Clear();
            foreach (var task in ordered.Take(column == 2 ? DoneLimit : int.MaxValue))
                lists[i].Children.Add(BuildCard(task, boards.TryGetValue(task.Id, out var b) ? b.Name : null));
            if (ordered.Count == 0) lists[i].Children.Add(Note(Filtering ? "沒有符合篩選的任務" : Columns[i].Empty));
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
        var ticked = task.IsDone || task.RepeatedToday;
        var check = new CheckBox { IsChecked = ticked, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0), ToolTip = ticked ? "取消完成" : "標示完成" };
        check.Click += (_, _) =>
        {
            if (!task.RepeatedToday) { Move(task, check.IsChecked == true ? 2 : 0); return; }
            task.UndoRepeat();
            Hub.Commit(ChangeSource.Tasks);
        };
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
        else if (task.DueDate != null)
        {
            var (text, color) = DueText(task);
            Fact("\uE787", text, color);
        }
        if (task.Repeating) Fact("\uE8EE", Repeats.Name(task.Repeat) + (task.RepeatedToday ? "，今天做過了" : ""), task.RepeatedToday ? "Green" : "Subtle");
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
            AllowDrop = true,
        };
        // 檔案拖到卡片上變成附件；拖任務時交給外層的欄位處理
        card.DragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        };
        card.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            e.Handled = true;
            Dispatcher.BeginInvoke(() => TaskFiles.Add(Window.GetWindow(this), task, files)); // 先讓拖放結束，出錯時的對話框才不會卡住來源程式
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

    internal static (string Text, string Color) DueText(TodoTask task)
    {
        var due = task.DueDate!.Value;
        var days = (due.Date - DateTime.Today).Days;
        var time = task.DueTime == null ? "" : $" {task.DueClock}";
        var gap = time.Length > 0 ? " " : "";
        return (days switch { < 0 => $"{due:M月d日}{time}，逾期 {-days} 天", 0 => $"今天{time}{gap}截止", 1 => $"明天{time}{gap}截止", <= 14 => $"{due:M月d日}{time}，剩 {days} 天", _ => $"{due:M月d日}{time}" },
            days < 0 ? "Error" : days <= 1 ? "Accent" : "Subtle");
    }

    ContextMenu BuildMenu(TodoTask task)
    {
        var menu = Ui.Menu();
        Intake.AddOpenItem(menu, new MenuItem { Foreground = Ui.Res("Text"), Icon = Ui.Glyph("\uE8A7") }, () => task.SourceUrl.Length > 0 ? task.SourceUrl : task.Note);
        menu.Item("開啟白板", "\uF003", () => WorkspaceWindow.OpenTask(task));
        menu.Item("編輯", "\uE70F", () => Edit(task, "編輯任務", "儲存"));
        TaskFiles.AddMenu(menu, task, () => Window.GetWindow(this), Ui.Glyph("\uE723"));
        var focus = Pomodoro.MenuFor(task);
        if (!task.IsDone) menu.Item(focus.Text, "\uE916", focus.Act);
        menu.Items.Add(new Separator());
        foreach (var (column, name, _) in Columns)
            if (column != (task.InBacklog && !task.IsDone ? Backlog : task.Column))
                menu.Item($"移到{name}", "\uE72A", () => Move(task, column));
        menu.Items.Add(new Separator());
        menu.Item("刪除", "\uE74D", () =>
        {
            if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(Window.GetWindow(this), "刪除任務", $"「{task.Title}」{Trash.Hint}")) return;
            if (!Trash.PutTask(task)) return;
            Hub.Commit(ChangeSource.Tasks);
        }, danger: true);
        return menu;
    }

    internal static void Move(TodoTask task, int column)
    {
        (task.InBacklog, task.InInbox) = (column == Backlog, false);
        task.SetColumn(Math.Max(0, column));
        Hub.Commit(ChangeSource.Tasks);
    }

    void Add(int column)
    {
        var task = new TodoTask { InBacklog = column == Backlog, Column = Math.Max(0, column) };
        Edit(task, "新增任務", "新增");
    }

    // 新任務與編輯共用；標題空白就當作取消。
    internal void Edit(TodoTask task, string heading, string okText)
    {
        var title = new TextBox { Text = task.Title, Margin = new Thickness(0, 0, 0, 14) };
        var note = new TextBox { Text = task.Note, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 176, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        List<string> files = [.. task.Attachments]; // 按了儲存才算數
        var left = new StackPanel { Children = { Dialogs.Text("標題", 6), title, Dialogs.Text("備註", 6), note, TaskFiles.Editor(files) } };

        var calendar = new Calendar { SelectedDate = task.DueDate?.Date, DisplayDate = task.DueDate ?? DateTime.Today, FirstDayOfWeek = DayOfWeek.Monday };
        calendar.PreviewMouseUp += (_, _) => { if (Mouse.Captured is System.Windows.Controls.Primitives.CalendarItem) Mouse.Capture(null); }; // Calendar 會抓著滑鼠不放，下一次點擊會失效
        var clear = Ui.Btn("沒有期限", null, () => calendar.SelectedDate = null, "WsGhost");
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        clear.Margin = new Thickness(0, 6, 0, 0);
        var time = Dialogs.TimeBox(task.DueTime);
        var timeLabel = Dialogs.Text($"時間（前 {TodoTask.RemindMinutes} 分鐘提醒）", 6);
        timeLabel.Margin = new Thickness(0, 10, 0, 6);
        var repeat = new ComboBox { ItemsSource = Repeats.Keys.Select(Repeats.Name).ToList(), SelectedIndex = Math.Max(0, Array.IndexOf(Repeats.Keys, task.Repeat)) };
        System.Windows.Automation.AutomationProperties.SetName(repeat, "重複");
        var repeatLabel = Dialogs.Text("重複", 6);
        repeatLabel.Margin = new Thickness(0, 10, 0, 6);
        var right = new StackPanel { Width = 240, Margin = new Thickness(20, 0, 0, 0), Children = { Dialogs.Text("截止日", 6), calendar, clear, timeLabel, time, repeatLabel, repeat } };
        DockPanel.SetDock(right, Dock.Right);

        if (!Dialogs.Show(Window.GetWindow(this), heading, new DockPanel { Children = { right, left } }, okText, focus: title, width: 580)) return;
        if (title.Text.Trim() is not { Length: > 0 } text) return;
        task.Title = text;
        task.Note = note.Text.Trim();
        task.Attachments = files;
        task.DueDate = calendar.SelectedDate ?? (time.SelectedValue != null ? DateTime.Today : null); // 只選時間就是今天
        task.SetRepeat(Repeats.Keys[repeat.SelectedIndex]);
        if (task.DueDate != null) task.DueTime = (TimeSpan?)time.SelectedValue;
        if (!Hub.Tasks.Contains(task)) Hub.Tasks.Add(task);
        Hub.Commit(ChangeSource.Tasks);
    }
}

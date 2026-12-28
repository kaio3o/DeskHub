using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 桌面層的看板與待辦池。
public partial class MainWindow
{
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
                e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : Intake.Accepts(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
                if (e.Effects != DragDropEffects.None) border.BorderBrush = Res("Accent");
                e.Handled = true;
            };
            border.DragLeave += (_, _) => border.BorderBrush = Res("ColumnBorder");
            border.Drop += (_, e) =>
            {
                border.BorderBrush = Res("ColumnBorder");
                if (TaskFrom(e) is not TodoTask task)
                {
                    AddTasks(Intake.Read(e.Data), backlog: false, col);
                    return;
                }
                task.InBacklog = false;
                task.SetColumn(col);
                Hub.Commit(ChangeSource.Tasks);
            };
            Grid.SetColumn(border, c);
            columns[c] = border;
            Board.Children.Add(border);
        }
    }

    // 已完成 shows what was finished today; older ones stay in todo.json.
    // 重複任務改放在上方的「每日必做」，不佔待處理。
    static IEnumerable<TodoTask> ColumnTasks(int c) => c switch
    {
        2 => Hub.Tasks.Where(t => !t.InBacklog && t.IsDone && t.CompletedAt?.Date == DateTime.Today).OrderByDescending(t => t.CompletedAt),
        _ => Hub.LiveTasks.Where(t => !t.InBacklog && t.Column == c && (c != 0 || !t.Repeating)).OrderBy(t => t.PlannedFor?.Date != DateTime.Today).ThenBy(t => t.DueDate ?? DateTime.MaxValue).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue),
    };

    void RenderRoutines()
    {
        var tasks = Hub.Tasks.Where(t => t.IsRoutineToday).OrderBy(t => t.RepeatedToday).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue).ThenBy(t => t.DueDate).ToList();
        RoutineRow.Visibility = tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RoutineTitle.Text = $"每日必做 {tasks.Count(t => t.RepeatedToday)}/{tasks.Count}";
        RoutinePanel.Children.Clear();
        foreach (var task in tasks)
        {
            var done = task.RepeatedToday;
            var title = new TextBlock
            {
                Text = $"{task.DueClock} {task.Title}".TrimStart(), MaxWidth = 220, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Res(done ? "Faint" : "Text"), TextDecorations = done ? TextDecorations.Strikethrough : null,
            };
            var button = new Button
            {
                Padding = new Thickness(11, 4, 13, 4),
                MinHeight = 32,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = $"{task.Title}（{Repeats.Name(task.Repeat)}）\n{(done ? "今天做過了，再按一下取消" : "按一下確認已做")}",
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { new TextBlock { Text = done ? "✓" : "○", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 8, 0), Foreground = Res(done ? "Green" : "Accent") }, title },
                },
                ContextMenu = TaskMenu(task),
            };
            System.Windows.Automation.AutomationProperties.SetName(button, $"{task.Title}，{(done ? "已做" : "未做")}");
            button.Click += (_, _) =>
            {
                if (task.RepeatedToday) task.UndoRepeat();
                else task.SetColumn(2);
                Hub.Commit(ChangeSource.Tasks);
            };
            RoutinePanel.Children.Add(button);
        }
    }

    void FocusPillClick(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Confirm(this, "停止番茄鐘？", "已經專注的時間會記到任務上。", "停止")) Pomodoro.Stop();
    }

    void RoutineWheel(object sender, MouseWheelEventArgs e)
    {
        if (RoutineScroll.ScrollableWidth <= 0) return;
        Motion.Wheel(RoutineScroll, e.Delta, horizontal: true);
        e.Handled = true;
    }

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
                    Text = c == 2 ? "今天還沒完成任何項目\n過往完成請到工作站看板查看" : "拖曳卡片到這裡",
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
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
            check.Click += (_, _) => { task.SetColumn(0); Hub.Commit(ChangeSource.Tasks); };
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
            var facts = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            if (DueChip(task, doing) is { } chip)
            {
                chip.Margin = new Thickness(0, 0, 10, 0);
                facts.Children.Add(chip);
            }
            if (task.PlannedFor?.Date == DateTime.Today)
                facts.Children.Add(new TextBlock { Text = "今日重點", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Foreground = Res(doing ? "ProgressCardText" : "Accent") });
            if (task.Steps.Count > 0)
                facts.Children.Add(new TextBlock
                {
                    Text = $"{task.Steps.Count(s => s.Done)}／{task.Steps.Count} 步", FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Res(doing ? "ProgressCardText" : "Subtle"), ToolTip = CanvasBoardView.StepsText(task),
                });
            if (facts.Children.Count > 0) stack.Children.Add(facts);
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
        if (task.DueTime != null) text += " " + task.DueClock;
        if (deadline && !task.IsOverdue) text = (d == DateTime.Today ? "今天" : $"{d:M月d日}") + (task.DueTime == null ? "" : $" {task.DueClock} ") + "截止";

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
        element.ContextMenu = TaskMenu(task, () => BeginRename(element, task, title));
    }

    ContextMenu TaskMenu(TodoTask task, Action? rename = null)
    {
        var menu = new ContextMenu();
        void Add(string header, Action act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        Intake.AddOpenItem(menu, new MenuItem(), () => task.SourceUrl.Length > 0 ? task.SourceUrl : task.Note);
        TaskFiles.AddMenu(menu, task, () => this);
        var focus = Pomodoro.MenuFor(task);
        if (!task.IsDone) Add(focus.Text, focus.Act);
        if (task.InBacklog)
        {
            Add("移到待處理", () => { task.InBacklog = false; task.SetColumn(0); Hub.Commit(ChangeSource.Tasks); });
            if (BacklogCleanup.CountStale() > 0) Add("整理過期待辦池…", () => BacklogCleanup.Open(this));
        }
        else Add("移回待辦池", () => { task.InBacklog = true; task.SetColumn(0); Hub.Commit(ChangeSource.Tasks); });
        menu.Items.Add(new Separator());
        Add("截止日設為今天", () => { task.DueDate = DateTime.Today; Hub.Commit(ChangeSource.Tasks); });
        Add("截止日設為明天", () => { task.DueDate = DateTime.Today.AddDays(1); Hub.Commit(ChangeSource.Tasks); });
        if (task.DueDate.HasValue) Add("清除截止日", () => { task.DueDate = null; Hub.Commit(ChangeSource.Tasks); });
        Add("設定時間…", () =>
        {
            var time = Dialogs.TimeBox(task.DueTime);
            if (!Dialogs.Show(this, "截止時間", new StackPanel { Children = { Dialogs.Text($"到期前 {TodoTask.RemindMinutes} 分鐘會提醒。" + (task.DueDate == null ? "還沒有截止日，會設成今天。" : ""), 10), time } }, "儲存")) return;
            if (time.SelectedValue != null) task.DueDate ??= DateTime.Today;
            task.DueTime = (TimeSpan?)time.SelectedValue;
            Hub.Commit(ChangeSource.Tasks);
        });
        var repeat = new MenuItem { Header = "重複" };
        foreach (var key in Repeats.Keys)
        {
            var item = new MenuItem { Header = Repeats.Name(key), IsChecked = key == task.Repeat };
            item.Click += (_, _) => { task.SetRepeat(key); Hub.Commit(ChangeSource.Tasks); };
            repeat.Items.Add(item);
        }
        menu.Items.Add(repeat);
        menu.Items.Add(new Separator());
        if (rename != null) Add("重新命名", rename);
        else Add("開啟對應的白板", () => WorkspaceWindow.OpenTask(task));
        Add("刪除", () =>
        {
            if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(this, "刪除任務", $"「{task.Title}」{Trash.Hint}")) return;
            if (!Trash.PutTask(task)) return;
            Hub.Commit(ChangeSource.Tasks);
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
                Hub.Commit(ChangeSource.Tasks);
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
        var tasks = Hub.Tasks.Where(t => t.InBacklog).OrderBy(t => t.DueDate ?? DateTime.MaxValue).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue).ToList();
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
        e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : Intake.Accepts(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void AddTasks(List<NoteItem> items, bool backlog, int column)
    {
        if (backlog) showNotes = false;
        if (Intake.AddTasks(items, backlog, column) is { Length: > 0 } added) ShowHint(added);
    }

    void BacklogDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (TaskFrom(e) is not TodoTask task)
        {
            AddTasks(Intake.Read(e.Data), backlog: true, column: 0);
            return;
        }
        task.InBacklog = true;
        task.SetColumn(0);
        showNotes = false;
        Hub.Commit(ChangeSource.Tasks);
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
}

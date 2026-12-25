using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace DeskHub;

// 白板分頁（收起、排序、副本、刪除）與節點、連線的右鍵選單
sealed partial class CanvasBoardView
{
    #region 分頁

    // 收起的白板平時不佔分頁；正在看的那塊一定要有分頁。
    List<BoardIndexEntry> TabBoards() =>
        BoardStore.LoadTopLevelIndex().Where(x => !x.Shelved || x.Id == navStack[0].BoardId).ToList();

    internal void RenderBoardTabs()
    {
        boardTabsPanel.Children.Clear();
        var tabs = TabBoards();
        foreach (var entry in tabs)
        {
            var tab = Ui.Btn(entry.Name, entry.Shelved ? "\uE7B8" : null, () => SwitchToTopBoard(entry), entry.Id == navStack[0].BoardId ? "WsActive" : "WsPill",
                entry.Shelved ? "這塊白板收起來了，切換到別塊後就不會留在這裡" : null);
            tab.Margin = new Thickness(0, 0, 6, 6);
            tab.ContextMenu = BuildTabMenu(entry, tabs);
            boardTabsPanel.Children.Add(tab);
        }
        var add = Ui.Btn(null, "\uE710", CreateNewBoard, "WsPill", "新增白板");
        add.Margin = new Thickness(0, 0, 6, 6);
        boardTabsPanel.Children.Add(add);

        var shelved = BoardStore.LoadTopLevelIndex().Where(x => x.Shelved).ToList();
        if (shelved.Count == 0) return;
        var menu = Ui.Menu("收起來的白板");
        foreach (var entry in shelved) menu.Item(entry.Name, "\uE7B8", () => SwitchToTopBoard(entry));
        Button shelf = null!;
        shelf = Ui.Btn($"已收起 {shelved.Count}", "\uE7B8", () =>
        {
            menu.PlacementTarget = shelf;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }, "WsGhost", "打開收起來的白板");
        shelf.Margin = new Thickness(0, 0, 0, 6);
        shelf.ContextMenu = menu;
        boardTabsPanel.Children.Add(shelf);
    }

    ContextMenu BuildTabMenu(BoardIndexEntry entry, List<BoardIndexEntry> tabs)
    {
        var at = tabs.IndexOf(entry);
        var menu = Ui.Menu();
        menu.Item("重新命名", "\uE8AC", () =>
        {
            SwitchToTopBoard(entry);
            RenameCurrentBoard();
        });
        menu.Item("建立副本", "\uF413", () => DuplicateBoard(entry));
        if (at > 0) menu.Item("往左移", "\uE72B", () => SwapTabs(entry, tabs[at - 1]));
        if (at < tabs.Count - 1) menu.Item("往右移", "\uE72A", () => SwapTabs(entry, tabs[at + 1]));
        if (entry.Shelved) menu.Item("放回分頁列", "\uE7B8", () => ShelveBoard(entry, false));
        else menu.Item("收起來", "\uE7B8", () => ShelveBoard(entry, true));
        menu.Items.Add(new Separator());
        menu.Item("刪除白板…", "\uE74D", () =>
        {
            if (Dialogs.Confirm(Window.GetWindow(this), $"刪除「{entry.Name}」？", $"這塊白板和它的子白板{Trash.Hint}連動的任務會留在待辦裡。只是暫時不看的話，可以改用「收起來」。"))
                RemoveBoard(entry);
        }, danger: true);
        return menu;
    }

    void SwapTabs(BoardIndexEntry a, BoardIndexEntry b)
    {
        BoardStore.EditIndex(index =>
        {
            var (i, j) = (index.FindIndex(x => x.Id == a.Id), index.FindIndex(x => x.Id == b.Id));
            (index[i], index[j]) = (index[j], index[i]);
        });
        RenderBoardTabs();
    }

    void ShelveBoard(BoardIndexEntry entry, bool shelve)
    {
        if (shelve && entry.Id == navStack[0].BoardId)
        {
            if (TabBoards().FirstOrDefault(x => x.Id != entry.Id) is not { } next)
            {
                SetStatus("分頁列至少要留一塊白板。");
                return;
            }
            SwitchToTopBoard(next);
        }
        if (!BoardStore.EditIndex(index => index.First(x => x.Id == entry.Id).Shelved = shelve)) { SetStatus(UnreadText); return; }
        RenderBoardTabs();
        SetStatus(shelve ? $"已收起「{entry.Name}」，從分頁列右邊的「已收起」可以再打開。" : $"「{entry.Name}」已放回分頁列。");
    }

    void DuplicateBoard(BoardIndexEntry entry)
    {
        FlushSave();
        BoardData copy;
        try { copy = BoardStore.Duplicate(entry.Id, $"{entry.Name} 副本"); }
        catch (System.IO.IOException e) { SetStatus($"沒有建立副本：{e.Message}"); return; }
        SwitchToTopBoard(new BoardIndexEntry { Id = copy.Id, Name = copy.Name });
        SetStatus("已建立副本，裡面的任務和原本的待辦不連動。");
    }

    void RemoveBoard(BoardIndexEntry entry)
    {
        if (BoardStore.TryLoadIndex() == null) { SetStatus(UnreadText); return; }
        if (entry.Id == navStack[0].BoardId)
        {
            var next = TabBoards().FirstOrDefault(x => x.Id != entry.Id);
            if (next == null)
            {
                var blank = new BoardData { Name = "專案白板" };
                BoardStore.SaveBoard(blank);
                next = BoardStore.LoadTopLevelIndex().First(x => x.Id == blank.Id);
            }
            SwitchToTopBoard(next); // 先離開再刪，才不會又被存回去
            if (navStack[0].BoardId == entry.Id) return; // 下一塊讀不到，沒有離開成功
        }
        var deleted = BoardStore.TrashWithChildren(entry);
        RenderBoardTabs();
        SetStatus(deleted ? $"「{entry.Name}」已移到回收桶。" : $"沒有刪除「{entry.Name}」：有白板讀不到，或回收桶存檔失敗。");
    }

    #endregion

    #region 節點與連線

    void AddColorMenu(ContextMenu menu, BoardNode node)
    {
        var colors = menu.Item("顏色", "\uE790", () => { });
        foreach (var (key, label, _, _, _, _) in GroupColorTags)
        {
            var item = colors.Item(key == node.ColorTag ? $"{label}（目前）" : label, "", () =>
            {
                foreach (var n in SelectedNodes) n.ColorTag = key;
                SaveBoard();
                RenderBoard();
            });
            var swatch = ResolveGroupColors(key).Border.Clone();
            swatch.Opacity = 1;
            item.Icon = new Ellipse { Width = 12, Height = 12, Fill = swatch };
        }
    }

    // 移回上一層、移到其他白板；可以按 Ctrl+Z 復原。
    void AddMoveMenu(ContextMenu menu)
    {
        if (navStack.Count > 1) menu.Item("移回上一層", "\uE74A", MoveToParentBoard);
        var others = BoardStore.LoadTopLevelIndex().Where(x => x.Id != board.Id && !x.Shelved).ToList();
        if (others.Count == 0) return;
        var move = menu.Item("移到其他白板", "\uE8DE", () => { });
        foreach (var other in others)
            move.Item(other.Name, "\uF003", () => SendNodes(MovingNodes, BoardStore.LoadBoard(other.Id, other.Name)));
    }

    void MoveToParentBoard()
    {
        var parent = BoardStore.LoadBoard(navStack[^2].BoardId, navStack[^2].Name);
        // 放在入口卡片下方
        var entry = parent.Nodes.FirstOrDefault(n => n.ChildBoardId == board.Id);
        SendNodes(MovingNodes, parent, near: entry == null ? null : new Point(entry.X, entry.Y + entry.Height + 40));
    }

    void LeaveGroup()
    {
        foreach (var group in board.Nodes.Where(IsGroup).ToList())
        {
            var leaving = SelectedNodes.Where(n => n.GroupId == group.Id).ToList();
            if (leaving.Count == 0) continue;
            var by = group.X + group.Width + 32 - leaving.Min(n => n.X); // 移到框外，才不會看起來還在裡面
            foreach (var n in leaving) (n.X, n.GroupId) = (n.X + by, null);
        }
        SaveBoard();
        RenderBoard();
        SetStatus("已移出群組，按 Ctrl+Z 可以復原。");
    }

    static bool CanBeTask(BoardNode node) => node.Kind is "task" or "text" && TaskOf(node) == null;

    // 選取的任務與文字節點各建立一個連動任務；已經連動的和其他種類的節點略過。
    void MakeTasks()
    {
        var nodes = SelectedNodes.Where(CanBeTask).ToList();
        var skipped = selection.Count - nodes.Count;
        foreach (var node in nodes)
        {
            // 貼上的文字節點，標題是內容的開頭，不必再寫進備註一次
            var task = new TodoTask { Title = node.Title.Trim() is { Length: > 0 } title ? title : "未命名任務", Note = node.Content == node.Title ? "" : node.Content, InBacklog = true };
            if (node.Done) task.SetColumn(2);
            Hub.Tasks.Add(task);
            node.Kind = "task";
            node.Height = Math.Max(node.Height, 132);
            node.LinkedTaskId = task.Id;
        }
        SaveBoard();
        Hub.Commit(ChangeSource.Boards);
        RenderBoard();
        SetStatus((nodes.Count == 1 ? $"「{TaskOf(nodes[0])!.Title}」已加入待辦池" : $"已把 {nodes.Count} 個節點加入待辦池") + (skipped > 0 ? $"，略過 {skipped} 個。" : "。"));
    }

    static TodoTask? TaskOf(BoardNode node) =>
        string.IsNullOrEmpty(node.LinkedTaskId) ? null : Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId);

    void SetDone(bool done)
    {
        foreach (var node in SelectedNodes.Where(n => n.Kind == "task"))
        {
            node.Done = done;
            TaskOf(node)?.SetColumn(done ? 2 : 0);
        }
        SaveBoard();
        RenderBoard();
        Hub.Commit(ChangeSource.Tasks);
    }

    void SetDue(DateTime? due)
    {
        foreach (var task in SelectedNodes.Select(TaskOf).OfType<TodoTask>()) task.DueDate = due;
        Hub.Commit(ChangeSource.Tasks);
    }

    void AddTaskMenu(ContextMenu menu, BoardNode node, TodoTask? task)
    {
        if (node.Kind != "task") return;
        var done = task?.IsDone ?? node.Done;
        menu.Item(done ? "標記為未完成" : "標記為完成", done ? "\uE7A7" : "\uE73E", () => SetDone(!done));
        if (task == null) return;
        var due = menu.Item("截止日", "\uE787", () => { });
        due.Item("今天", "\uE8BF", () => SetDue(DateTime.Today));
        due.Item("明天", "\uE8BF", () => SetDue(DateTime.Today.AddDays(1)));
        due.Item("下週一", "\uE8BF", () => SetDue(TimelineView.GetMondayOfWeek(DateTime.Today).AddDays(7)));
        if (task.DueDate != null) due.Item("清除", "\uE711", () => SetDue(null));
    }

    // 右鍵打開時才列出還沒放上這塊白板的任務。
    void FillBacklogMenu(MenuItem list, Func<Point> at)
    {
        const int Shown = 10;
        list.Items.Clear();
        var here = board.Nodes.Select(n => n.LinkedTaskId).ToHashSet();
        var tasks = Hub.Tasks.Where(t => !t.IsDone && !here.Contains(t.Id)).OrderByDescending(t => t.InBacklog).ToList();
        foreach (var task in tasks.Take(Shown)) list.Item(task.Title, "\uE73A", () => AddOrFocusTaskNode(task, at()));
        if (tasks.Count > Shown) list.Item($"全部 {tasks.Count} 個…", "\uE8FD", () => { if (backlogDrawer.Visibility != Visibility.Visible) ToggleBacklog(); });
        list.Visibility = tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ReverseEdge(BoardEdge edge)
    {
        board.Edges.RemoveAll(e => e.FromId == edge.ToId && e.ToId == edge.FromId);
        (edge.FromId, edge.ToId, edge.FromAnchor, edge.ToAnchor) = (edge.ToId, edge.FromId, edge.ToAnchor, edge.FromAnchor);
        SaveBoard();
        RenderBoard();
        var to = board.Nodes.First(n => n.Id == edge.ToId);
        SetStatus($"已反轉方向，現在「{TaskOf(to)?.Title ?? to.Title}」是下游。");
    }

    void InsertOnEdge(BoardEdge edge, Point middle)
    {
        var node = AddNode("task", "新任務", middle);
        board.Edges.Remove(edge);
        board.Edges.Add(new BoardEdge { FromId = edge.FromId, ToId = node.Id, FromAnchor = edge.FromAnchor, ToAnchor = InferOppositeAnchor(edge.FromAnchor) });
        board.Edges.Add(new BoardEdge { FromId = node.Id, ToId = edge.ToId, FromAnchor = InferOppositeAnchor(edge.ToAnchor), ToAnchor = edge.ToAnchor });
        SaveBoard();
        RenderBoard();
        SetStatus("已在中間插入任務，雙擊可以改名。");
    }

    #endregion
}

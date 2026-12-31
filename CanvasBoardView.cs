using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Path = System.Windows.Shapes.Path;

namespace DeskHub;

// 專案白板（M3 暗色點陣畫布）：支援每個任務節點的深層子白板鑽入、MatrixTransform.Inverse 座標轉換、四邊錨點拉貝茲線與浮動快建子節點卡片
sealed partial class CanvasBoardView : UserControl, IWorkspaceTabView
{
    readonly WrapPanel boardTabsPanel = new();
    readonly StackPanel breadcrumbPanel = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
    readonly TextBox searchBox = new() { Width = 170, Padding = new Thickness(6, 5, 6, 5), FontSize = 12.5, MinHeight = 30, Tag = "搜尋節點", Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    readonly TextBlock statusText = new() { FontSize = 12.5 };
    readonly Border statusPill;
    readonly System.Windows.Threading.DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly StackPanel emptyHint = new() { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock zoomText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, MinWidth = 44, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    // 畫布分層：groupLayer (0) < edgeLayer (1) < nodeLayer (10) < previewLayer (500) < anchorLayer (1000)；overlayCanvas 在 viewport 上層顯示浮動快建卡片
    readonly Grid viewport = new() { ClipToBounds = true, Focusable = true, AllowDrop = true };
    readonly Canvas world = new() { Background = Brushes.Transparent };
    readonly MatrixTransform worldTransform = new();
    readonly Canvas groupLayer = new() { Background = Brushes.Transparent };
    readonly Canvas edgeLayer = new() { Background = Brushes.Transparent };
    readonly Canvas nodeLayer = new() { Background = Brushes.Transparent };
    readonly Canvas previewLayer = new() { IsHitTestVisible = false, Background = Brushes.Transparent };
    readonly Canvas anchorLayer = new() { Background = Brushes.Transparent };
    readonly Canvas overlayCanvas = new(); // 不設 Background：設了就會攔截所有點擊，節點全點不到

    readonly Dictionary<string, Border> nodeVisuals = [];
    readonly Dictionary<string, FrameworkElement> anchorGroups = [];

    // 階層子白板導覽堆疊（支援無限深度鑽入與麵包屑跳回）
    readonly List<(string BoardId, string Name)> navStack = [];

    BoardData board = new();
    string? hoveredNodeId;
    readonly StackPanel textBar = new() { Orientation = Orientation.Horizontal };
    string searchQuery = "";
    bool dirty = true;

    // 平移狀態
    bool spacePressed;
    bool isPanning;
    Point panStartScreen;
    Matrix panStartMatrix;

    // 錨點拖曳連線狀態機
    bool isConnecting;
    string? connectFromId;
    string connectFromAnchor = "right";
    Path? previewEdgePath;
    FrameworkElement? connectCaptureElement;
    string? connectTargetId;

    public CanvasBoardView()
    {
        // 點陣跟著平移縮放，拖動時才感覺得到是整張畫布在動
        PaintDots();
        world.RenderTransform = worldTransform;
        Panel.SetZIndex(groupLayer, 0);
        Panel.SetZIndex(edgeLayer, 1);
        Panel.SetZIndex(nodeLayer, 10);
        Panel.SetZIndex(previewLayer, 500);
        Panel.SetZIndex(anchorLayer, 1000);
        world.Children.Add(groupLayer);
        world.Children.Add(edgeLayer);
        world.Children.Add(nodeLayer);
        world.Children.Add(previewLayer);
        world.Children.Add(anchorLayer);
        viewport.Children.Add(world);
        viewport.Children.Add(overlayCanvas);

        statusPill = Ui.Float(statusText, 16, 0);
        statusPill.Padding = new Thickness(14, 7, 14, 7);
        statusPill.HorizontalAlignment = HorizontalAlignment.Center;
        statusPill.VerticalAlignment = VerticalAlignment.Bottom;
        statusPill.Margin = new Thickness(0, 0, 0, 124);
        statusPill.IsHitTestVisible = false;
        statusPill.Opacity = 0;
        statusTimer.Tick += (_, _) => { statusTimer.Stop(); Motion.To(statusPill, OpacityProperty, 0, 240); };

        backlogDrawer = BuildBacklogDrawer();

        // 畫布鋪滿整頁，工具浮在上面：左上切換白板、右上搜尋、下方中央是操作列
        emptyHint.Children.Add(new TextBlock { Text = "這塊白板還是空的", FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) });
        var emptyTip = new TextBlock { Text = "從下方新增任務或文字，也可以按 Ctrl+V 貼上圖片、連結，或直接把檔案拖進來。", FontSize = 13 };
        emptyTip.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        emptyHint.Children.Add(emptyTip);
        static Viewbox Shrink(UIElement bar) => new() { StretchDirection = StretchDirection.DownOnly, VerticalAlignment = VerticalAlignment.Bottom, Child = bar }; // 畫布變窄時縮小，不切掉按鈕
        Content = WithOutline(new Grid { Children = { viewport, emptyHint, backlogDrawer, BuildMap(), BuildTopBar(), statusPill, Shrink(BuildSelectionBar()), Shrink(BuildDock()) } });

        WireViewportEvents();
        board = BoardStore.EnsureDefaultBoard();
        navStack.Clear();
        navStack.Add((board.Id, board.Name));
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        EnsureSynced();
    }

    UIElement BuildTopBar()
    {
        var bar = new Grid { Margin = new Thickness(20, 8, 20, 0), VerticalAlignment = VerticalAlignment.Top };
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(new StackPanel { Children = { boardTabsPanel, breadcrumbPanel, textBar }, HorizontalAlignment = HorizontalAlignment.Left });

        searchBox.ToolTip = "輸入標題或內容，按 Enter 移到下一個符合的節點";
        searchBox.TextChanged += (_, _) =>
        {
            searchQuery = searchBox.Text.Trim();
            UpdateSelectionAndAnchors();
        };
        searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !string.IsNullOrEmpty(searchQuery))
            {
                var hits = board.Nodes.Where(MatchesSearch).ToList();
                if (hits.Count == 0) { SetStatus($"找不到「{searchQuery}」。"); return; }
                var at = (hits.FindIndex(n => n.Id == selectedNodeId) + 1) % hits.Count; // 從目前選取的往下找，到底繞回第一筆
                var hit = hits[at];
                Reveal(hit);
                selectedNodeId = hit.Id;
                CenterOnNode(hit);
                UpdateSelectionAndAnchors();
                SetStatus($"{at + 1} / {hits.Count}");
            }
        };
        var icon = Ui.Glyph("\uE721", 13);
        icon.Margin = new Thickness(10, 0, 2, 0);
        var search = Ui.Float(new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, searchBox } }, 17, 1);
        search.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(search, 1);
        bar.Children.Add(search);
        return bar;
    }

    // 連動任務的節點以任務的標題與備註為準，和卡片上看到的一致。
    bool MatchesSearch(BoardNode node)
    {
        var task = TaskOf(node);
        return (task?.Title ?? node.Title).Contains(searchQuery, StringComparison.OrdinalIgnoreCase)
            || (task?.Note ?? node.Content).Contains(searchQuery, StringComparison.OrdinalIgnoreCase);
    }

    UIElement BuildDock()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(backlogButton = Ui.Btn("待辦", "\uEA37", ToggleBacklog, "WsGhost", "從待辦清單挑任務放上白板"));
        row.Children.Add(outlineButton = Ui.Btn("大綱", "\uE8FD", ToggleOutline, "WsGhost", "用文字寫架構，圖會跟著更新"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn("任務", "\uE710", () => CreateNodeAtCenter("task", "新待處理任務"), "WsPrimary", "新增任務節點"));
        var text = Ui.Btn("文字", "\uE8D2", () => CreateNodeAtCenter("text", "設計備忘"), "WsGhost", "新增文字節點");
        text.Margin = new Thickness(4, 0, 0, 0);
        row.Children.Add(text);
        var groupBtn = Ui.Btn("群組", "\uE8B7", CreateGroupFromSelectionOrCenter, "WsGhost", "建立群組框，或將已選節點成組");
        groupBtn.Margin = new Thickness(4, 0, 0, 0);
        row.Children.Add(groupBtn);
        Button templateBtn = null!;
        templateBtn = Ui.Btn("模板", "\uE8A5", () => OpenTemplateMenu(templateBtn), "WsGhost", "套用白板模板");
        templateBtn.Margin = new Thickness(4, 0, 0, 0);
        row.Children.Add(templateBtn);
        row.Children.Add(Ui.Btn("貼上", "\uE77F", PasteFromClipboard, "WsGhost", "貼上圖片、連結或文字（Ctrl+V）"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn(null, "\uE738", () => ZoomByStep(1.0 / 1.25), "WsGhost", "縮小"));
        row.Children.Add(zoomText);
        row.Children.Add(Ui.Btn(null, "\uE710", () => ZoomByStep(1.25), "WsGhost", "放大"));
        row.Children.Add(Ui.Btn(null, "\uE9A6", FitView, "WsGhost", "顯示整塊白板（Ctrl+9）。按住中鍵或 Space 可拖動畫布"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn(null, "\uE765", ShowKeyHelp, "WsGhost", "快速鍵"));
        row.Children.Add(Ui.Btn(null, "\uE74D", CleanupUnusedAttachments, "WsGhost", "清理沒有任何白板或任務使用的附件"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(mapButton = Ui.Btn(null, "\uE707", ToggleMap, "WsGhost", "顯示或隱藏小地圖"));

        var dock = Ui.Float(row, 22, 6);
        dock.HorizontalAlignment = HorizontalAlignment.Center;
        dock.VerticalAlignment = VerticalAlignment.Bottom;
        dock.Margin = new Thickness(0, 0, 0, 20);
        return dock;
    }

    void RenderBreadcrumbs()
    {
        RenderTextBar();
        breadcrumbPanel.Children.Clear();
        if (navStack.Count <= 1) return;

        breadcrumbPanel.Children.Add(Ui.Btn("返回上層", "\uE72B", () => NavigateToStackIndex(navStack.Count - 2), "WsPill"));
        for (int i = 0; i < navStack.Count; i++)
        {
            var idx = i;
            var isLast = i == navStack.Count - 1;
            if (i > 0) breadcrumbPanel.Children.Add(Ui.Glyph("\uE76C", 9));
            if (isLast)
                breadcrumbPanel.Children.Add(new TextBlock { Text = navStack[i].Name, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
            else
                breadcrumbPanel.Children.Add(Ui.Btn(navStack[i].Name, null, () => NavigateToStackIndex(idx), "WsGhost"));
        }
    }

    void SwitchToTopBoard(BoardIndexEntry entry)
    {
        if (navStack.Count == 1 && entry.Id == board.Id) return;
        DismissQuickCreateCard();
        if (LoadReadable(entry.Id, entry.Name) is not { } next) return;
        FlushSave();
        var order = BoardStore.LoadTopLevelIndex().Select(b => b.Id).ToList();
        var direction = order.IndexOf(entry.Id) >= order.IndexOf(navStack[0].BoardId) ? 1 : -1;
        board = next;
        Settings.Current.LastBoardId = board.Id;
        Settings.Current.Save();
        navStack.Clear();
        navStack.Add((board.Id, board.Name));
        selectedNodeId = null;
        hoveredNodeId = null;
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        RenderBoard();
        Motion.Slide(viewport, direction * 48, 0, 240);
    }

    const string UnreadText = "暫時讀不到這塊白板，可能正被其他程式使用。原檔沒有改動，請稍後再試。";

    BoardData? LoadReadable(string id, string name)
    {
        var loaded = BoardStore.LoadBoard(id, name);
        if (!loaded.Unread) return loaded;
        SetStatus(UnreadText);
        return null;
    }

    void EnterChildBoard(BoardNode node)
    {
        DismissQuickCreateCard();
        FlushSave();
        var child = BoardStore.OpenOrCreateChildBoard(board, node);
        if (child.Unread) { SetStatus(UnreadText); return; }
        board = child;
        navStack.Add((child.Id, child.Name));
        selectedNodeId = null;
        hoveredNodeId = null;
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        RenderBoard();
        Motion.Pop(viewport, 0.92, 240, new Point(0.5, 0.5)); // 往裡走：由小放大；返回上層則相反
    }

    void NavigateToStackIndex(int idx)
    {
        if (idx < 0 || idx >= navStack.Count) return;
        DismissQuickCreateCard();
        var target = navStack[idx];
        FlushSave();
        if (LoadReadable(target.BoardId, target.Name) is not { } next) return;
        navStack.RemoveRange(idx + 1, navStack.Count - idx - 1);
        board = next;
        selectedNodeId = null;
        hoveredNodeId = null;
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        RenderBoard();
        Motion.Pop(viewport, 1.08, 240, new Point(0.5, 0.5));
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        if (board.Unread) ReloadUnread();
        RenderBoard();
    }

    // 開啟工作站時白板正好讀不到：每次重新顯示都再試一次。
    void ReloadUnread()
    {
        board = BoardStore.EnsureDefaultBoard();
        dirty = board.Unread;
        if (board.Unread) { SetStatus(UnreadText); return; }
        navStack.Clear();
        navStack.Add((board.Id, board.Name));
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
    }

    // 別台刪掉了目前（或上層）的白板：換成不會存檔的替身，刪除後再由 EnsureSynced 打開其他白板。
    public void Leave(string id)
    {
        if (navStack.All(x => x.BoardId != id)) return;
        DismissQuickCreateCard();
        board = new BoardData { Id = board.Id, Name = board.Name, Unread = true };
        dirty = true;
    }

    public void FlushSave()
    {
        ApplyOutline();
        SaveViewportIntoBoard();
        BoardStore.SaveBoard(board);
    }

    // 換成外部改好的內容；和自己的修改一樣可以復原。不是目前這塊白板時回傳 false。
    public bool TryReplace(BoardData updated)
    {
        if (updated.Id != board.Id || board.Unread) return false;
        DismissQuickCreateCard();
        (board.Nodes, board.Edges) = (updated.Nodes, updated.Edges);
        selection.IntersectWith(board.Nodes.Select(n => n.Id));
        if (navStack.Count == 1 && updated.Name != board.Name)
        {
            board.Name = updated.Name;
            navStack[0] = (board.Id, board.Name);
        }
        SaveBoard();
        RenderBoardTabs();
        updated.UpdatedAt = board.UpdatedAt;
        RenderBoard();
        return true;
    }

    void FocusNode(BoardNode node)
    {
        Reveal(node);
        selectedNodeId = node.Id;
        CenterOnNode(node);
        RenderBoard();
        if (nodeVisuals.TryGetValue(node.Id, out var visual)) Motion.Pop(visual, 1.12, 360, new Point(0.5, 0.5));
    }

    public void AddOrFocusTaskNode(TodoTask task, Point? at = null)
    {
        var existing = board.Nodes.FirstOrDefault(n => n.LinkedTaskId == task.Id);
        if (existing != null) { FocusNode(existing); return; }
        var center = at ?? ScreenToCanvas(new Point(Math.Max(260, viewport.ActualWidth / 2), Math.Max(180, viewport.ActualHeight / 2)));
        var node = new BoardNode
        {
            Kind = "task",
            X = center.X - 124,
            Y = center.Y - 64,
            Width = 248,
            Height = 132,
            Title = task.Title,
            Content = task.Note,
            LinkedTaskId = task.Id,
            Done = task.IsDone,
        };
        // 中央已經有節點就往下找空位，不要疊在一起
        while (board.Nodes.Any(n => new Rect(n.X, n.Y, n.Width, n.Height).IntersectsWith(new Rect(node.X, node.Y, node.Width, node.Height)))) node.Y += 40;
        board.Nodes.Add(node);
        selectedNodeId = node.Id;
        SaveBoard();
        RenderBoard();
        if (at == null) CenterOnNode(node);
        SetStatus($"已將「{task.Title}」加入目前白板。");
    }

    #region 狀態訊息與對話框

    void SetStatus(string msg)
    {
        statusText.Text = msg;
        Motion.To(statusPill, OpacityProperty, 1, 140);
        statusTimer.Stop();
        statusTimer.Start();
    }

    string? PromptText(string title, string initialValue, string okText)
    {
        var box = new TextBox { Text = initialValue };
        return Dialogs.Show(Window.GetWindow(this), title, box, okText, focus: box) ? box.Text : null;
    }

    (string title, string content)? PromptNodeEdit(string initialTitle, string initialContent)
    {
        var titleBox = new TextBox { Text = initialTitle, Margin = new Thickness(0, 0, 0, 12) };
        var contentBox = new TextBox { Text = initialContent, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110, Tag = "備註" };
        var body = new StackPanel { Children = { Dialogs.Text("標題", 6), titleBox, Dialogs.Text("備註", 6), contentBox } };
        return Dialogs.Show(Window.GetWindow(this), "編輯節點", body, "儲存", focus: titleBox, width: 400) ? (titleBox.Text, contentBox.Text) : null;
    }

    #endregion
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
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
    readonly StackPanel backlogDrawerList = new();
    readonly Border backlogDrawer;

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

        backlogDrawer = Ui.Float(new DockPanel(), 18, 14);
        backlogDrawer.Width = 256;
        backlogDrawer.Margin = new Thickness(20, 100, 0, 84);
        backlogDrawer.HorizontalAlignment = HorizontalAlignment.Left;
        backlogDrawer.VerticalAlignment = VerticalAlignment.Top;
        backlogDrawer.Visibility = Visibility.Collapsed;
        BuildBacklogDrawer();

        // 畫布鋪滿整頁，工具浮在上面：左上切換白板、右上搜尋、下方中央是操作列
        emptyHint.Children.Add(new TextBlock { Text = "這塊白板還是空的", FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) });
        var emptyTip = new TextBlock { Text = "從下方新增任務或文字，也可以按 Ctrl+V 貼上圖片、連結，或直接把檔案拖進來。", FontSize = 13 };
        emptyTip.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        emptyHint.Children.Add(emptyTip);
        Content = new Grid { Children = { viewport, emptyHint, backlogDrawer, BuildTopBar(), statusPill, BuildSelectionBar(), BuildDock() } };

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
        bar.Children.Add(new StackPanel { Children = { boardTabsPanel, breadcrumbPanel }, HorizontalAlignment = HorizontalAlignment.Left });

        searchBox.ToolTip = "輸入標題或內容，按 Enter 移到該節點";
        searchBox.TextChanged += (_, _) =>
        {
            searchQuery = searchBox.Text.Trim();
            UpdateSelectionAndAnchors();
        };
        searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !string.IsNullOrEmpty(searchQuery))
            {
                var hit = board.Nodes.FirstOrDefault(n =>
                    n.Title.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                    n.Content.Contains(searchQuery, StringComparison.OrdinalIgnoreCase));
                if (hit == null) { SetStatus($"找不到「{searchQuery}」。"); return; }
                Reveal(hit);
                selectedNodeId = hit.Id;
                CenterOnNode(hit);
                UpdateSelectionAndAnchors();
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

    UIElement BuildDock()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Ui.Btn("待辦", "\uEA37", ToggleBacklog, "WsGhost", "從待辦清單挑任務放上白板"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn("任務", "\uE710", () => CreateNodeAtCenter("task", "新待處理任務"), "WsPrimary", "新增任務節點"));
        var text = Ui.Btn("文字", "\uE8D2", () => CreateNodeAtCenter("text", "設計備忘"), "WsGhost", "新增文字節點");
        text.Margin = new Thickness(4, 0, 0, 0);
        row.Children.Add(text);
        var groupBtn = Ui.Btn("群組", "\uE8B7", CreateGroupFromSelectionOrCenter, "WsGhost", "建立群組框，或將已選節點成組");
        groupBtn.Margin = new Thickness(4, 0, 0, 0);
        row.Children.Add(groupBtn);
        row.Children.Add(Ui.Btn("貼上", "\uE77F", PasteFromClipboard, "WsGhost", "貼上圖片、連結或文字（Ctrl+V）"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn(null, "\uE738", () => ZoomByStep(1.0 / 1.25), "WsGhost", "縮小"));
        row.Children.Add(zoomText);
        row.Children.Add(Ui.Btn(null, "\uE710", () => ZoomByStep(1.25), "WsGhost", "放大"));
        row.Children.Add(Ui.Btn(null, "\uE9A6", ResetViewport, "WsGhost", "回到原點與 100%。按住中鍵或 Space 可拖動畫布"));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn(null, "\uE765", ShowKeyHelp, "WsGhost", "快速鍵"));
        row.Children.Add(Ui.Btn(null, "\uE74D", CleanupUnusedAttachments, "WsGhost", "清理沒有任何白板或任務使用的附件"));

        var dock = Ui.Float(row, 22, 6);
        dock.HorizontalAlignment = HorizontalAlignment.Center;
        dock.VerticalAlignment = VerticalAlignment.Bottom;
        dock.Margin = new Thickness(0, 0, 0, 20);
        return dock;
    }

    void ToggleBacklog()
    {
        if (backlogDrawer.Visibility == Visibility.Visible) { backlogDrawer.Visibility = Visibility.Collapsed; return; }
        RenderBacklogDrawer();
        backlogDrawer.Visibility = Visibility.Visible;
        Motion.Slide(backlogDrawer, -32, 0);
    }

    void BuildBacklogDrawer()
    {
        var dock = (DockPanel)backlogDrawer.Child;
        var title = new TextBlock { Text = "點一下放上白板", FontSize = 12.5, Margin = new Thickness(2, 0, 0, 10) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = backlogDrawerList };
        Motion.SetSmoothWheel(scroll, true);
        dock.Children.Add(scroll);
    }

    void RenderBreadcrumbs()
    {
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
        FlushSave();
        var order = BoardStore.LoadTopLevelIndex().Select(b => b.Id).ToList();
        var direction = order.IndexOf(entry.Id) >= order.IndexOf(navStack[0].BoardId) ? 1 : -1;
        board = BoardStore.LoadBoard(entry.Id, entry.Name);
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

    void EnterChildBoard(BoardNode node)
    {
        DismissQuickCreateCard();
        FlushSave();
        var child = BoardStore.OpenOrCreateChildBoard(board, node);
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
        FlushSave();
        var target = navStack[idx];
        navStack.RemoveRange(idx + 1, navStack.Count - idx - 1);
        board = BoardStore.LoadBoard(target.BoardId, target.Name);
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
        RenderBoard();
        if (backlogDrawer.Visibility == Visibility.Visible) RenderBacklogDrawer();
    }

    public void FlushSave()
    {
        SaveViewportIntoBoard();
        BoardStore.SaveBoard(board);
    }

    public void AddOrFocusTaskNode(TodoTask task, Point? at = null)
    {
        var existing = board.Nodes.FirstOrDefault(n => n.LinkedTaskId == task.Id);
        if (existing != null)
        {
            Reveal(existing);
            selectedNodeId = existing.Id;
            CenterOnNode(existing);
            RenderBoard();
            Motion.Pop(nodeVisuals[existing.Id], 1.12, 360, new Point(0.5, 0.5));
            return;
        }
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

    #region 嚴格座標轉換（MatrixTransform.Inverse）

    Point ScreenToCanvas(Point viewportPoint)
    {
        var m = worldTransform.Matrix;
        if (!m.HasInverse) return viewportPoint;
        m.Invert();
        return m.Transform(viewportPoint);
    }

    // 平移縮放動畫：矩陣沒有內建動畫，用 0→1 的進度值內插。
    static readonly DependencyProperty ViewProgressProperty = DependencyProperty.Register("ViewProgress", typeof(double), typeof(CanvasBoardView),
        new PropertyMetadata(1.0, (d, e) => ((CanvasBoardView)d).StepView((double)e.NewValue)));
    Matrix viewFrom;
    Matrix? viewTo;
    Matrix View => viewTo ?? worldTransform.Matrix; // 動畫中以終點為準

    void StepView(double t)
    {
        if (viewTo is not Matrix to) return;
        double Mix(double a, double b) => a + (b - a) * t;
        worldTransform.Matrix = t >= 1 ? to : new Matrix(
            Mix(viewFrom.M11, to.M11), 0, 0, Mix(viewFrom.M22, to.M22), Mix(viewFrom.OffsetX, to.OffsetX), Mix(viewFrom.OffsetY, to.OffsetY));
        if (t >= 1) viewTo = null;
    }

    void MoveView(Matrix to, int ms)
    {
        zoomText.Text = $"{Math.Round(to.M11 * 100)}%";
        viewFrom = worldTransform.Matrix;
        viewTo = to;
        SaveViewportIntoBoard();
        if (!Motion.On || !IsLoaded) { StepView(1); return; }
        Motion.To(this, ViewProgressProperty, 1, ms, 0);
    }

    void ApplyViewportFromBoard()
    {
        ResetHistory();
        viewTo = null;
        var zoom = Math.Clamp(board.Zoom <= 0 ? 1.0 : board.Zoom, 0.2, 3.0);
        worldTransform.Matrix = new Matrix(zoom, 0, 0, zoom, board.ViewportX, board.ViewportY);
        zoomText.Text = $"{Math.Round(zoom * 100)}%";
    }

    void SaveViewportIntoBoard()
    {
        var m = View;
        board.Zoom = Math.Clamp(m.M11, 0.2, 3.0);
        board.ViewportX = m.OffsetX;
        board.ViewportY = m.OffsetY;
    }

    void ZoomByStep(double factor) => ZoomAt(new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), factor, 200);

    void ZoomAt(Point at, double factor, int ms)
    {
        var m = View;
        var zoom = Math.Clamp(m.M11 * factor, 0.2, 3.0);
        var k = zoom / m.M11;
        MoveView(new Matrix(zoom, 0, 0, zoom, at.X - (at.X - m.OffsetX) * k, at.Y - (at.Y - m.OffsetY) * k), ms);
    }

    void ResetViewport()
    {
        MoveView(Matrix.Identity, 280);
        FlushSave();
    }

    void CenterOnNode(BoardNode node)
    {
        var zoom = Math.Clamp(View.M11, 0.2, 3.0);
        var vw = viewport.ActualWidth > 0 ? viewport.ActualWidth : 960;
        var vh = viewport.ActualHeight > 0 ? viewport.ActualHeight : 640;
        var ox = vw / 2 - (node.X + node.Width / 2) * zoom;
        var oy = vh / 2 - (node.Y + node.Height / 2) * zoom;
        MoveView(new Matrix(zoom, 0, 0, zoom, ox, oy), 320);
    }

    #endregion

    #region 畫布事件

    void WireViewportEvents()
    {
        InputMethod.SetIsInputMethodEnabled(viewport, false); // 中文輸入法會吃掉快速鍵
        KeyDown += OnBoardKey;
        Loaded += (_, _) => { if (InputManager.Current.MostRecentInputDevice is not KeyboardDevice) viewport.Focus(); };
        viewport.KeyUp += (_, e) =>
        {
            if (e.Key == Key.Space) { spacePressed = false; if (!isPanning) viewport.Cursor = Cursors.Arrow; }
        };

        viewport.PreviewMouseWheel += (_, e) =>
        {
            if (isPanning || Mouse.LeftButton == MouseButtonState.Pressed) { e.Handled = true; return; }
            DismissQuickCreateCard();
            ZoomAt(e.GetPosition(viewport), e.Delta > 0 ? 1.15 : 1.0 / 1.15, 140);
            e.Handled = true;
        };

        viewport.PreviewMouseDown += (_, e) =>
        {
            viewTo = null; // 按下就停在目前畫面，座標才對得上
            if (IsEmptySpot(e.OriginalSource))
            {
                DismissQuickCreateCard();
            }
            if (!overlayCanvas.IsMouseOver) viewport.Focus();
            if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && spacePressed))
            {
                DismissQuickCreateCard();
                isPanning = true;
                panStartScreen = e.GetPosition(viewport);
                panStartMatrix = worldTransform.Matrix;
                viewport.CaptureMouse();
                viewport.Cursor = Cursors.SizeAll;
                e.Handled = true;
            }
        };

        viewport.MouseLeftButtonDown += (_, e) =>
        {
            if (IsEmptySpot(e.OriginalSource))
            {
                BeginMarquee(e.GetPosition(viewport));
            }
        };
        viewport.LostMouseCapture += (_, _) => EndMarquee();

        viewport.PreviewMouseMove += (_, e) =>
        {
            MoveMarquee(e.GetPosition(viewport));
            if (isPanning)
            {
                var cur = e.GetPosition(viewport);
                var m = panStartMatrix;
                m.OffsetX += cur.X - panStartScreen.X;
                m.OffsetY += cur.Y - panStartScreen.Y;
                worldTransform.Matrix = m;
                e.Handled = true;
            }
        };

        viewport.PreviewMouseUp += (_, e) =>
        {
            EndMarquee();
            if (isPanning)
            {
                isPanning = false;
                viewport.ReleaseMouseCapture();
                viewport.Cursor = spacePressed ? Cursors.Hand : Cursors.Arrow;
                SaveViewportIntoBoard();
                SaveBoard();
                e.Handled = true;
            }
        };

        viewport.ContextMenu = BuildCanvasContextMenu();
        viewport.DragOver += (_, e) =>
        {
            e.Effects = (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) || Hub.Dragged != null)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        viewport.Drop += OnViewportDrop;
    }

    // 畫布的空白處，包含展開群組框裡沒有節點的地方
    bool IsEmptySpot(object source) =>
        source == viewport || source == world || source == edgeLayer || source == nodeLayer
        || source is Border { Tag: string id } && board.Nodes.Any(n => n.Id == id && IsGroup(n) && !n.Collapsed);

    ContextMenu BuildCanvasContextMenu()
    {
        var menu = Ui.Menu();
        Point at = new(120, 120);
        menu.Opened += (_, _) => at = ScreenToCanvas(Mouse.GetPosition(viewport));
        menu.Item("新增任務", "\uE73A", () => CreateNode("task", "新待處理任務", at));
        menu.Item("新增文字", "\uE8D2", () => CreateNode("text", "設計備忘", at));
        menu.Item("新增群組", "\uE8B7", () => CreateEmptyGroup(at));
        var backlog = menu.Item("從待辦放入", "\uE8FD", () => { });
        menu.Opened += (_, _) => FillBacklogMenu(backlog, () => at);
        menu.Items.Add(new Separator());
        menu.Item("貼上", "\uE77F", () => PasteFromClipboardAt(at), keys: "Ctrl+V");
        menu.Item("全選", "\uE8B3", SelectAll, keys: "Ctrl+A");
        return menu;
    }

    void OnViewportDrop(object sender, DragEventArgs e)
    {
        var dropPt = ScreenToCanvas(e.GetPosition(viewport));
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            double offset = 0;
            foreach (var file in files)
            {
                if (!File.Exists(file)) continue;
                var (mediaName, origName) = AttachmentStore.ImportFile(file);
                var isImg = AttachmentStore.IsImageExtension(origName);
                board.Nodes.Add(new BoardNode
                {
                    Kind = isImg ? "image" : "file",
                    X = dropPt.X + offset,
                    Y = dropPt.Y + offset,
                    Width = isImg ? 260 : 230,
                    Height = isImg ? 180 : 88,
                    Title = origName,
                    MediaPath = mediaName,
                    OriginalFileName = origName,
                });
                offset += 24;
            }
            SaveBoard();
            RenderBoard();
            SetStatus($"已匯入 {files.Length} 個檔案至 attachments/。");
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.UnicodeText) && e.Data.GetData(DataFormats.UnicodeText) is string text)
        {
            var trimmed = text.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            {
                board.Nodes.Add(new BoardNode
                {
                    Kind = "link",
                    X = dropPt.X - 120,
                    Y = dropPt.Y - 48,
                    Width = 248,
                    Height = 104,
                    Title = uri.Host,
                    Url = trimmed,
                    Content = trimmed,
                });
                SaveBoard();
                RenderBoard();
                SetStatus("已建立參考連結節點。");
            }
        }
    }

    #endregion

    #region 白板與附件操作

    void CreateNewBoard()
    {
        var name = PromptText("新增白板", $"專案白板 {BoardStore.LoadTopLevelIndex().Count + 1}", "新增");
        if (string.IsNullOrWhiteSpace(name)) return;
        FlushSave();
        board = new BoardData { Name = name.Trim() };
        BoardStore.SaveBoard(board);
        Settings.Current.LastBoardId = board.Id;
        Settings.Current.Save();
        navStack.Clear();
        navStack.Add((board.Id, board.Name));
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        RenderBoard();
    }

    void RenameCurrentBoard()
    {
        var name = PromptText("重新命名白板", board.Name, "儲存");
        if (string.IsNullOrWhiteSpace(name)) return;
        board.Name = name.Trim();
        if (navStack.Count > 0) navStack[^1] = (board.Id, board.Name);
        SaveBoard();
        RenderBoardTabs();
        RenderBreadcrumbs();
    }

    void CleanupUnusedAttachments()
    {
        var (removed, freed) = AttachmentStore.CleanupOrphans();
        var kb = Math.Round(freed / 1024.0, 1);
        SetStatus(removed == 0 ? "目前沒有未引用的附件。" : $"已清理 {removed} 個未引用附件（釋放 {kb} KB）。");
    }

    void PasteFromClipboard()
    {
        var pt = ScreenToCanvas(new Point(Math.Max(260, viewport.ActualWidth / 2), Math.Max(180, viewport.ActualHeight / 2)));
        PasteFromClipboardAt(pt);
    }

    void PasteFromClipboardAt(Point canvasPt)
    {
        try { PasteAt(canvasPt); }
        catch (System.Runtime.InteropServices.ExternalException) { SetStatus("剪貼簿正被其他程式使用，再試一次。"); }
    }

    void PasteAt(Point canvasPt)
    {
        if (PasteNodes(canvasPt)) return;
        if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource img)
        {
            var (mediaName, origName) = AttachmentStore.SaveImage(img);
            var ratio = img.PixelHeight > 0 ? (double)img.PixelWidth / img.PixelHeight : 1.5;
            var w = 264.0;
            var h = Math.Clamp(w / Math.Max(0.4, ratio), 130, 320);
            board.Nodes.Add(new BoardNode
            {
                Kind = "image",
                X = canvasPt.X - w / 2,
                Y = canvasPt.Y - h / 2,
                Width = w,
                Height = h,
                Title = origName,
                MediaPath = mediaName,
                OriginalFileName = origName,
            });
            SaveBoard();
            RenderBoard();
            SetStatus("已從剪貼簿貼上圖片。");
            return;
        }

        if (Clipboard.ContainsText())
        {
            var text = Clipboard.GetText().Trim();
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            {
                board.Nodes.Add(new BoardNode
                {
                    Kind = "link",
                    X = canvasPt.X - 124,
                    Y = canvasPt.Y - 52,
                    Width = 248,
                    Height = 104,
                    Title = uri.Host,
                    Url = text,
                    Content = text,
                });
                SaveBoard();
                RenderBoard();
                SetStatus("已從剪貼簿建立連結節點。");
                return;
            }
            if (!string.IsNullOrEmpty(text))
            {
                board.Nodes.Add(new BoardNode
                {
                    Kind = "text",
                    X = canvasPt.X - 120,
                    Y = canvasPt.Y - 54,
                    Width = 240,
                    Height = 112,
                    Title = text.Length > 24 ? text[..24] + "…" : text,
                    Content = text,
                });
                SaveBoard();
                RenderBoard();
                SetStatus("已貼上文字節點。");
            }
        }
    }

    BoardNode CreateNodeAtCenter(string kind, string title)
    {
        var center = ScreenToCanvas(new Point(Math.Max(260, viewport.ActualWidth / 2), Math.Max(180, viewport.ActualHeight / 2)));
        return CreateNode(kind, title, center);
    }

    BoardNode CreateNode(string kind, string title, Point canvasPt)
    {
        var node = AddNode(kind, title, canvasPt);
        SaveBoard();
        RenderBoard();
        return node;
    }

    BoardNode AddNode(string kind, string title, Point canvasPt)
    {
        var w = kind == "task" ? 252 : 240;
        var h = kind == "task" ? 132 : 108;
        var node = new BoardNode
        {
            Kind = kind,
            X = canvasPt.X - w / 2.0,
            Y = canvasPt.Y - h / 2.0,
            Width = w,
            Height = h,
            Title = title,
        };
        board.Nodes.Add(node);
        selectedNodeId = node.Id;
        return node;
    }

    #endregion

    #region 繪製節點（M3 質感卡片）、連線與獨立高 Z-Index 錨點層

    void RenderBoard()
    {
        groupLayer.Children.Clear();
        edgeLayer.Children.Clear();
        nodeLayer.Children.Clear();
        anchorLayer.Children.Clear();
        nodeVisuals.Clear();
        anchorGroups.Clear();

        var map = board.Nodes.ToDictionary(n => n.Id);
        foreach (var group in board.Nodes.Where(IsGroup)) AddNodeVisual(group);
        foreach (var node in board.Nodes.Where(n => !IsGroup(n) && !IsHiddenByCollapsedGroup(n, map))) AddNodeVisual(node);

        RenderEdges();
        UpdateSelectionAndAnchors();
        emptyHint.Visibility = board.Nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void AddNodeVisual(BoardNode node)
    {
        if (IsGroup(node))
        {
            var groupVisual = BuildGroupVisual(node);
            nodeVisuals[node.Id] = groupVisual;
            groupLayer.Children.Add(groupVisual);

            var groupAnchors = BuildAnchorGroup(node);
            anchorGroups[node.Id] = groupAnchors;
            anchorLayer.Children.Add(groupAnchors);
            return;
        }

        var visual = BuildNodeVisual(node);
        nodeVisuals[node.Id] = visual;
        nodeLayer.Children.Add(visual);

        var anchors = BuildAnchorGroup(node);
        anchorGroups[node.Id] = anchors;
        anchorLayer.Children.Add(anchors);
    }

    void RenderEdges()
    {
        edgeLayer.Children.Clear();
        var map = board.Nodes.ToDictionary(n => n.Id);
        foreach (var edge in board.Edges.ToList())
        {
            if (!map.TryGetValue(edge.FromId, out var from) || !map.TryGetValue(edge.ToId, out var to))
            {
                board.Edges.Remove(edge);
                continue;
            }
            var resolvedFrom = ResolveEdgeEndpoint(from, map);
            var resolvedTo = ResolveEdgeEndpoint(to, map);
            // 兩端在同一個收合群組內時，隱藏內部連線
            if (resolvedFrom.Id == resolvedTo.Id && (resolvedFrom.Id != from.Id || resolvedTo.Id != to.Id))
                continue;

            var p1 = GetAnchorPoint(resolvedFrom, edge.FromAnchor);
            var p2 = GetAnchorPoint(resolvedTo, edge.ToAnchor);
            var highlighted = selection.Contains(edge.FromId) || selection.Contains(edge.ToId)
                || selection.Contains(resolvedFrom.Id) || selection.Contains(resolvedTo.Id);
            var path = CreateBezierPath(p1, edge.FromAnchor, p2, edge.ToAnchor, isPreview: false, highlighted: highlighted);
            path.Cursor = Cursors.Hand;
            path.ToolTip = "按右鍵可以插入節點、反轉或斷開";

            var menu = Ui.Menu();
            menu.Item("在中間插入任務", "\uE710", () => InsertOnEdge(edge, p1 + (p2 - p1) / 2));
            menu.Item("反轉方向", "\uE8AB", () => ReverseEdge(edge));
            menu.Items.Add(new Separator());
            menu.Item("斷開連線", "\uE8CD", () =>
            {
                board.Edges.Remove(edge);
                SaveBoard();
                RenderEdges();
                SetStatus("已斷開連線，節點與任務都還在。");
            });
            path.ContextMenu = menu;

            edgeLayer.Children.Add(path);
        }
    }

    static Point GetAnchorPoint(BoardNode n, string anchor) => GetAnchorPointForRect(GetNodeDisplayRect(n), anchor);

    static string InferOppositeAnchor(string anchor) => anchor switch
    {
        "top" => "bottom",
        "bottom" => "top",
        "left" => "right",
        _ => "left",
    };

    Path CreateBezierPath(Point start, string fromAnchor, Point end, string toAnchor, bool isPreview, bool highlighted = false)
    {
        var dist = Math.Max(52, Math.Min(190, (end - start).Length * 0.45));
        Vector Offset(string a) => a switch
        {
            "top" => new Vector(0, -dist),
            "bottom" => new Vector(0, dist),
            "left" => new Vector(-dist, 0),
            _ => new Vector(dist, 0),
        };
        var c1 = start + Offset(fromAnchor);
        var c2 = end + Offset(toAnchor);

        var fig = new PathFigure { StartPoint = start };
        fig.Segments.Add(new BezierSegment(c1, c2, end, true));
        var geo = new PathGeometry([fig]);

        return new Path
        {
            Data = geo,
            Stroke = Ui.Res(isPreview || highlighted ? "Accent" : "OutlineVariant"),
            StrokeThickness = isPreview ? 2.4 : highlighted ? 2.2 : 1.7,
            StrokeDashArray = isPreview ? new DoubleCollection([5, 4]) : null,
            IsHitTestVisible = !isPreview,
        };
    }

    // 點點跟著畫布平移縮放
    void PaintDots()
    {
        var dots = ThemeManager.CreateDotGridBrush().Clone();
        dots.Transform = worldTransform;
        viewport.Background = dots;
    }

    public void ApplyTheme()
    {
        PaintDots();
        MarkDirty();
        EnsureSynced();
    }

    Border BuildNodeVisual(BoardNode node)
    {
        var linkedTask = !string.IsNullOrEmpty(node.LinkedTaskId)
            ? Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId)
            : null;
        var displayTitle = linkedTask != null ? linkedTask.Title : node.Title;
        var isDone = linkedTask != null ? linkedTask.IsDone : node.Done;
        var isDoing = linkedTask != null && !linkedTask.IsDone && linkedTask.Column == 1;
        var shortId = node.Id.Length >= 4 ? node.Id[..4].ToUpperInvariant() : node.Id;

        var card = new Border
        {
            Tag = node.Id,
            Width = Math.Max(180, node.Width),
            Height = Math.Max(82, node.Height),
            CornerRadius = new CornerRadius(14),
            Background = Ui.Res(node.Kind == "task" && isDoing ? "WsDoingBg" : "CardBrush"),
            BorderBrush = Ui.Res(isDoing ? "Accent" : "CardBorder"),
            BorderThickness = new Thickness(1.4),
            ClipToBounds = true,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.28,
                Color = Colors.Black,
            },
        };
        Canvas.SetLeft(card, node.X);
        Canvas.SetTop(card, node.Y);

        var root = new DockPanel { Margin = new Thickness(13, 10, 13, 10) };

        // 頂部標籤列（TASK · XXXX + 狀態膠囊）
        var topRow = new DockPanel { Margin = new Thickness(0, -3, -6, 3), LastChildFill = false };
        var more = Ui.Btn(null, "\uE712", () =>
        {
            selectedNodeId = node.Id;
            UpdateSelectionAndAnchors();
            card.ContextMenu.PlacementTarget = card;
            card.ContextMenu.IsOpen = true;
        }, "WsGhost", "節點操作");
        more.Height = more.MinWidth = 26;
        DockPanel.SetDock(more, Dock.Right);
        topRow.Children.Add(more);
        var (kindTag, kindKey) = node.Kind switch
        {
            "task" => ($"TASK · {shortId}", "Accent"),
            "link" => ("LINK · 參考連結", "Green"),
            "file" => ("FILE · 本地附件", "Purple"),
            "image" => ("IMAGE · 圖片", "Blue"),
            _ => ("TEXT · 文字節點", "Subtle"),
        };

        var tagText = new TextBlock
        {
            Text = kindTag,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ui.Res(kindKey),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(tagText, Dock.Left);
        topRow.Children.Add(tagText);

        if (node.Kind == "task")
        {
            var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var (statusLabel, sBgKey, sFgKey) = isDone
                ? ("已完成", "DoneCardBg", "Green")
                : isDoing
                    ? ("進行中", "Accent", "AccentText")
                    : ("待處理", "BadgeMutedBg", "Subtle");

            var statusPill = new Border
            {
                Background = Ui.Res(sBgKey),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                ToolTip = "點一下切換完成狀態",
                Child = new TextBlock { Text = statusLabel, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res(sFgKey) },
            };
            statusPill.MouseLeftButtonUp += (_, e) =>
            {
                var nextDone = !isDone;
                node.Done = nextDone;
                if (linkedTask != null)
                {
                    linkedTask.SetColumn(nextDone ? 2 : 0);
                    if (!nextDone) linkedTask.InBacklog = false;
                    Hub.Commit(ChangeSource.Boards);
                }
                SaveBoard();
                RenderBoard();
                e.Handled = true;
            };
            rightTools.Children.Add(statusPill);
            DockPanel.SetDock(rightTools, Dock.Right);
            topRow.Children.Add(rightTools);
        }
        DockPanel.SetDock(topRow, Dock.Top);
        root.Children.Add(topRow);

        // 任務節點底部列：截止日膠囊 + 進入深層子白板入口
        if (node.Kind == "task")
        {
            var footer = new Border
            {
                BorderBrush = Ui.Res("Divider"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 6, 0, 0),
                Margin = new Thickness(0, 6, 0, 0),
            };
            var fDock = new DockPanel();

            var childCount = BoardStore.GetChildBoardNodeCount(node.ChildBoardId);
            var subBoardBtn = new Border
            {
                Background = Ui.Res("AccentSoft"),
                BorderBrush = Ui.Res("OutlineVariant"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 2, 7, 2),
                Cursor = Cursors.Hand,
                ToolTip = "進入這個任務的深層子白板（可獨立展開更細的子項目與檔案）",
                Child = new TextBlock
                {
                    Text = childCount > 0 ? $"子白板 {childCount}" : "子白板",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Ui.Res("Accent"),
                },
            };
            subBoardBtn.MouseLeftButtonUp += (_, e) =>
            {
                EnterChildBoard(node);
                e.Handled = true;
            };
            DockPanel.SetDock(subBoardBtn, Dock.Right);
            fDock.Children.Add(subBoardBtn);

            if (linkedTask?.DueDate is DateTime due)
            {
                var dueBadge = new Border
                {
                    Background = Ui.Res(linkedTask.IsOverdue ? "ErrorSoft" : "BadgeMutedBg"),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 2, 7, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock
                    {
                        Text = $"{due:M/d} 截止",
                        FontSize = 10.5,
                        Foreground = Ui.Res(linkedTask.IsOverdue ? "Error" : "Subtle"),
                    },
                };
                DockPanel.SetDock(dueBadge, Dock.Left);
                fDock.Children.Add(dueBadge);
            }
            else
            {
                var subCountEdges = board.Edges.Count(ed => ed.FromId == node.Id);
                fDock.Children.Add(new TextBlock
                {
                    Text = subCountEdges > 0 ? $"{subCountEdges} 條下游連線" : (linkedTask != null ? "已連動待辦" : ""),
                    FontSize = 10.5,
                    Foreground = Ui.Res("Faint"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            footer.Child = fDock;
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
        }

        root.Children.Add(BuildNodeBody(node, displayTitle, isDone));

        var body = new Grid { Children = { root } };
        if (node.ColorTag.Length > 0) body.Children.Insert(0, new Border { Background = ResolveGroupColors(node.ColorTag).Bg, CornerRadius = new CornerRadius(12.5), IsHitTestVisible = false });
        Ui.Corners(body, (moveX, moveY, dw, dh) =>
        {
            var w = Math.Clamp(card.Width + dw, 180, 820);
            var h = Math.Clamp(card.Height + dh, 82, 640);
            node.X += moveX * (card.Width - w);
            node.Y += moveY * (card.Height - h);
            card.Width = node.Width = w;
            card.Height = node.Height = h;
            PlaceNodes([node]);
        }, SaveBoard);
        card.Child = body;

        card.MouseEnter += (_, _) => { hoveredNodeId = node.Id; UpdateSelectionAndAnchors(); };
        card.MouseLeave += (_, _) => { if (hoveredNodeId == node.Id) { hoveredNodeId = null; UpdateSelectionAndAnchors(); } };

        // 拖曳節點，多選時整組一起走；按著 Ctrl 拖，留下原本的、拖走副本（嚴格使用 ScreenToCanvas / Matrix.Inverse）
        Point? dragStartCanvas = null;
        var moved = false;
        var ctrl = false;
        var released = false;
        List<(BoardNode Node, double X, double Y)> dragged = [];
        List<Rect> neighbours = [];
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (spacePressed) return;
            DismissQuickCreateCard();
            e.Handled = true;
            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                ToggleSelected(node.Id);
                return;
            }
            ctrl = Keyboard.Modifiers == ModifierKeys.Control; // 點擊是加選，拖曳是複製，放開或移動時才知道
            if (!ctrl && e.ClickCount == 2)
            {
                EditNode(node);
                return;
            }
            if (!ctrl)
            {
                if (!selection.Contains(node.Id)) selectedNodeId = node.Id;
                UpdateSelectionAndAnchors();
                RenderEdges();
            }
            dragStartCanvas = ScreenToCanvas(e.GetPosition(viewport));
            moved = released = false;
            card.CaptureMouse();
        };
        card.MouseMove += (_, e) =>
        {
            if (dragStartCanvas is not Point start || !card.IsMouseCaptured) return;
            var by = ScreenToCanvas(e.GetPosition(viewport)) - start;
            var zoom = worldTransform.Matrix.M11;
            if (!moved)
            {
                if (by.Length * zoom < 4) return;
                moved = true;
                if (!selection.Contains(node.Id)) selectedNodeId = node.Id;
                if (ctrl) CloneSelectionInPlace();
                dragged = MovingNodes.Select(n => (n, n.X, n.Y)).ToList();
                neighbours = VisibleOthers();
            }
            if (ctrl || HoverSubBoard(start + by, dragged.Select(d => d.Node)) == null)
            {
                var box = dragged.Where(d => nodeVisuals.ContainsKey(d.Node.Id))
                    .Select(d => new Rect(new Point(d.X, d.Y) + by, GetNodeDisplayRect(d.Node).Size)).Aggregate(Rect.Union);
                by += SnapDrag(box, neighbours, zoom);
            }
            foreach (var (n, x, y) in dragged) (n.X, n.Y) = (x + by.X, y + by.Y);
            PlaceNodes(dragged.Select(d => d.Node));
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            if (!card.IsMouseCaptured) return;
            var clicked = !moved;
            released = true;
            card.ReleaseMouseCapture();
            if (!clicked) return;
            if (ctrl) { ToggleSelected(node.Id); return; }
            if (selection.Count < 2) return;
            selectedNodeId = node.Id; // 在多選裡點一下＝改成只選這個
            UpdateSelectionAndAnchors();
            RenderEdges();
        };
        card.LostMouseCapture += (_, e) =>
        {
            if (dragStartCanvas == null || e.OriginalSource != card) return;
            dragStartCanvas = null;
            previewLayer.Children.Clear();
            var into = EndHover();
            if (!moved) return;
            if (released && into != null) { MoveIntoSubBoard(into, dragged.Select(d => d.Node).ToList()); return; }
            var groupChanged = AssignGroupsOnDrop(dragged.Select(d => d.Node));
            SaveBoard();
            if (groupChanged) RenderBoard();
            if (ctrl) SetStatus($"已複製 {dragged.Count} 個節點。");
        };
        card.MouseRightButtonDown += (_, _) =>
        {
            if (selection.Contains(node.Id)) return;
            selectedNodeId = node.Id;
            UpdateSelectionAndAnchors();
            RenderEdges();
        };

        card.ContextMenu = BuildNodeContextMenu(node, linkedTask);
        return card;
    }

    UIElement BuildNodeBody(BoardNode node, string displayTitle, bool isDone)
    {
        if (node.Kind == "image" && !string.IsNullOrWhiteSpace(node.MediaPath))
        {
            var fullPath = AttachmentStore.ResolvePath(node.MediaPath);
            if (File.Exists(fullPath))
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(fullPath);
                    bmp.EndInit();
                    bmp.Freeze();
                    return new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        ClipToBounds = true,
                        Child = new Image { Source = bmp, Stretch = Stretch.Uniform },
                    };
                }
                catch { }
            }
        }

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(displayTitle) ? "（未命名節點）" : displayTitle,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = Ui.Res(isDone ? "Faint" : "Text"),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 44,
            TextDecorations = isDone ? TextDecorations.Strikethrough : null,
        });

        if (node.Kind == "link" && !string.IsNullOrWhiteSpace(node.Url))
        {
            var link = new TextBlock
            {
                Text = node.Url,
                FontSize = 11.5,
                Foreground = Ui.Res("Blue"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 5, 0, 0),
            };
            link.MouseLeftButtonUp += (_, e) =>
            {
                try { Process.Start(new ProcessStartInfo(node.Url) { UseShellExecute = true }); } catch { }
                e.Handled = true;
            };
            stack.Children.Add(link);
        }
        else if (node.Kind == "file" && !string.IsNullOrWhiteSpace(node.MediaPath))
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"{node.OriginalFileName ?? node.MediaPath}，雙擊開啟",
                FontSize = 11.5,
                Foreground = Ui.Res("Subtle"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 5, 0, 0),
            });
        }
        else if (!string.IsNullOrWhiteSpace(node.Content))
        {
            stack.Children.Add(new TextBlock
            {
                Text = node.Content,
                FontSize = 11.5,
                Foreground = Ui.Res("Subtle"),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 38,
                Margin = new Thickness(0, 4, 0, 0),
            });
        }
        return stack;
    }

    ContextMenu BuildNodeContextMenu(BoardNode node, TodoTask? linkedTask)
    {
        var menu = Ui.Menu("節點操作");
        if (node.Kind == "task")
            menu.Item("進入子白板", "\uE8A7", () => EnterChildBoard(node));
        menu.Item(node.Kind == "file" ? "開啟檔案" : "編輯內容", node.Kind == "file" ? "\uE8E5" : "\uE70F", () => EditNode(node), keys: node.Kind == "file" ? "" : "F2");
        AddTaskMenu(menu, node, linkedTask);
        AddColorMenu(menu, node);
        menu.Items.Add(new Separator());
        menu.Item("複製", "\uE8C8", () => CopySelection(cut: false), keys: "Ctrl+C");
        menu.Item("建立副本", "\uF413", DuplicateSelection, keys: "Ctrl+D");
        menu.Item("成組", "\uE8B7", CreateGroupFromSelectionOrCenter, keys: "Ctrl+G");
        if (node.GroupId != null) menu.Item("移出群組", "\uE8A7", LeaveGroup);
        menu.Item("收進新的子白板", "\uE8A7", PackSelectionIntoSubBoard, keys: "Ctrl+B");
        AddMoveMenu(menu);
        if (node.Kind == "task" && linkedTask == null)
            menu.Item("加入待辦池", "\uE73A", () =>
            {
                var task = new TodoTask { Title = node.Title, Note = node.Content, InBacklog = true };
                if (node.Done) task.SetColumn(2);
                Hub.Tasks.Add(task);
                node.LinkedTaskId = task.Id;
                SaveBoard();
                Hub.Commit(ChangeSource.Boards);
                RenderBoard();
                SetStatus($"「{task.Title}」已加入待辦池。");
            });
        menu.Items.Add(new Separator());
        var unlink = menu.Item("斷開連線", "\uE8CD", () =>
        {
            board.Edges.RemoveAll(e => e.FromId == node.Id || e.ToId == node.Id);
            SaveBoard();
            RenderBoard();
            SetStatus("已斷開這個節點的所有連線。");
        });
        menu.Opened += (_, _) => unlink.Visibility = board.Edges.Any(e => e.FromId == node.Id || e.ToId == node.Id) ? Visibility.Visible : Visibility.Collapsed;
        menu.Item("移除節點", "\uE738", DeleteSelection, keys: "Delete");
        var subtree = menu.Item("連同下游一起移除", "\uE74D", () =>
        {
            selection.UnionWith(board.GetSubtreeNodeIds(node.Id));
            DeleteSelection();
        });
        menu.Opened += (_, _) => subtree.Visibility = board.Edges.Any(e => e.FromId == node.Id) ? Visibility.Visible : Visibility.Collapsed;
        if (linkedTask != null)
            menu.Item("永久刪除任務…", "\uE74D", () => DeleteTaskAndNode(node, linkedTask), danger: true);
        return menu;
    }

    // 獨立高 Z-Index 錨點層：空心圓點（亮紫框 + 深色圓心），避免與卡片拖曳 Hit-Test 衝突
    FrameworkElement BuildAnchorGroup(BoardNode node)
    {
        var group = new Canvas { Tag = node.Id, IsHitTestVisible = true };
        foreach (var anchor in new[] { "top", "bottom", "left", "right" })
        {
            var dot = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = Ui.Res("WsBase"),
                Stroke = Ui.Res("Accent"),
                StrokeThickness = 2.2,
                Cursor = Cursors.Cross,
                ToolTip = "拖曳連到其他節點，放在空白處會建立子節點",
                Tag = anchor,
            };

            dot.MouseLeftButtonDown += (_, e) => StartConnecting(dot, node.Id, anchor, e);
            dot.MouseMove += (_, e) => UpdateConnecting(e);
            dot.MouseLeftButtonUp += (_, e) => FinishConnecting(e);

            group.Children.Add(dot);
        }
        PositionAnchorsInsideGroup(group, node);
        group.MouseEnter += (_, _) => { hoveredNodeId = node.Id; UpdateSelectionAndAnchors(); };
        group.MouseLeave += (_, _) => { if (hoveredNodeId == node.Id && !isConnecting) { hoveredNodeId = null; UpdateSelectionAndAnchors(); } };
        return group;
    }

    void RepositionAnchorGroup(BoardNode node)
    {
        if (anchorGroups.TryGetValue(node.Id, out var group) && group is Canvas c)
            PositionAnchorsInsideGroup(c, node);
    }

    static void PositionAnchorsInsideGroup(Canvas group, BoardNode node)
    {
        foreach (var child in group.Children.OfType<Ellipse>())
        {
            var anchor = child.Tag as string ?? "right";
            var pt = GetAnchorPoint(node, anchor);
            Canvas.SetLeft(child, pt.X - 6);
            Canvas.SetTop(child, pt.Y - 6);
        }
    }

    void UpdateSelectionAndAnchors()
    {
        var hasSearch = !string.IsNullOrEmpty(searchQuery);
        foreach (var node in board.Nodes)
        {
            if (!nodeVisuals.TryGetValue(node.Id, out var visual)) continue;
            var isSelected = selection.Contains(node.Id) || node.Id == connectTargetId;
            var matched = !hasSearch
                || node.Title.Contains(searchQuery, StringComparison.OrdinalIgnoreCase)
                || node.Content.Contains(searchQuery, StringComparison.OrdinalIgnoreCase);

            visual.Opacity = matched ? 1.0 : 0.32;
            if (IsGroup(node))
            {
                var (_, groupBorder) = ResolveGroupColors(node.ColorTag);
                visual.BorderBrush = isSelected
                    ? Ui.Res("Accent")
                    : matched && hasSearch ? Ui.Res("Green") : groupBorder;
                visual.BorderThickness = new Thickness(isSelected ? 2.4 : node.Collapsed ? 1.8 : 1.5);
            }
            else
            {
                visual.BorderBrush = isSelected ? Ui.Res("Accent")
                    : matched && hasSearch ? Ui.Res("Green")
                    : node.ColorTag.Length > 0 ? ResolveGroupColors(node.ColorTag).Border : Ui.Res("CardBorder");
                visual.BorderThickness = new Thickness(isSelected ? 2.2 : 1.4);
            }
        }
        foreach (var (id, group) in anchorGroups)
        {
            var isGroupNode = board.Nodes.FirstOrDefault(n => n.Id == id) is { } n && IsGroup(n);
            var show = !isGroupNode
                ? (id == selectedNodeId || id == hoveredNodeId || (isConnecting && id == connectFromId))
                : (board.Nodes.First(n => n.Id == id).Collapsed && (id == selectedNodeId || id == hoveredNodeId || (isConnecting && id == connectFromId)));
            group.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSelectionBar();
    }

    #endregion

    #region 錨點拖曳連線 + 空白處浮動「建立子節點」卡片

    void StartConnecting(FrameworkElement dot, string fromId, string anchor, MouseButtonEventArgs e)
    {
        DismissQuickCreateCard();
        isConnecting = true;
        connectFromId = fromId;
        connectFromAnchor = anchor;
        connectCaptureElement = dot;
        dot.CaptureMouse();

        var fromNode = board.Nodes.First(n => n.Id == fromId);
        var startPt = GetAnchorPoint(fromNode, anchor);
        previewEdgePath = CreateBezierPath(startPt, anchor, startPt, InferOppositeAnchor(anchor), isPreview: true);
        previewLayer.Children.Clear();
        previewLayer.Children.Add(previewEdgePath);
        e.Handled = true;
    }

    void UpdateConnecting(MouseEventArgs e)
    {
        if (!isConnecting || connectFromId == null || previewEdgePath == null) return;
        var fromNode = board.Nodes.FirstOrDefault(n => n.Id == connectFromId);
        if (fromNode == null) return;

        var startPt = GetAnchorPoint(fromNode, connectFromAnchor);
        var endPt = ScreenToCanvas(e.GetPosition(viewport));
        // 靠到別的節點上時吸附到它的錨點
        var target = HitTestNodeId(endPt, connectFromId);
        if (target != connectTargetId) { connectTargetId = target; UpdateSelectionAndAnchors(); }
        if (board.Nodes.FirstOrDefault(n => n.Id == target) is { } over) endPt = GetAnchorPoint(over, InferOppositeAnchor(connectFromAnchor));
        previewLayer.Children.Clear();
        previewEdgePath = CreateBezierPath(startPt, connectFromAnchor, endPt, InferOppositeAnchor(connectFromAnchor), isPreview: true);
        previewLayer.Children.Add(previewEdgePath);
        e.Handled = true;
    }

    void FinishConnecting(MouseButtonEventArgs e)
    {
        if (!isConnecting || connectFromId == null) return;
        var fromId = connectFromId;
        var fromAnchor = connectFromAnchor;
        var dropViewportPt = e.GetPosition(viewport);
        var dropCanvasPt = ScreenToCanvas(dropViewportPt);

        connectCaptureElement?.ReleaseMouseCapture();
        connectCaptureElement = null;
        isConnecting = false;
        connectFromId = connectTargetId = null;
        UpdateSelectionAndAnchors();
        previewLayer.Children.Clear();
        previewEdgePath = null;
        e.Handled = true;

        var fromNode = board.Nodes.FirstOrDefault(n => n.Id == fromId);
        if (fromNode == null) return;

        var hitTargetId = HitTestNodeId(dropCanvasPt, ignoreNodeId: fromId);
        if (hitTargetId != null)
        {
            if (!board.HasEdge(fromId, hitTargetId))
            {
                board.Edges.Add(new BoardEdge
                {
                    FromId = fromId,
                    ToId = hitTargetId,
                    FromAnchor = fromAnchor,
                    ToAnchor = InferOppositeAnchor(fromAnchor),
                });
                SaveBoard();
                RenderEdges();
                SetStatus("已建立節點連線。");
            }
            return;
        }

        // 放開在空白畫布：浮動「建立子節點」卡片
        ShowQuickCreateCard(fromNode, fromAnchor, dropViewportPt, dropCanvasPt);
    }

    void DismissQuickCreateCard() => overlayCanvas.Children.Clear();

    void ShowQuickCreateCard(BoardNode parent, string fromAnchor, Point viewportPt, Point canvasPt)
    {
        DismissQuickCreateCard();
        string selectedKind = "task";

        var card = new Border
        {
            Width = 312,
            CornerRadius = new CornerRadius(18),
            Background = Ui.Res("DialogPanel"),
            BorderBrush = Ui.Res("PanelBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 6,
                Opacity = 0.5,
                Color = Colors.Black,
            },
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "建立子節點", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });

        // 類型藥丸（任務 / 文字 / 連結 / 檔案 / 圖片）
        var kindRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        void RefreshKinds()
        {
            kindRow.Children.Clear();
            foreach (var (k, label) in new[] { ("task", "任務"), ("text", "文字"), ("link", "連結"), ("file", "檔案"), ("image", "圖片") })
                kindRow.Children.Add(Ui.Btn(label, null, () => { selectedKind = k; RefreshKinds(); }, k == selectedKind ? "WsPrimary" : "WsGhost"));
        }
        RefreshKinds();
        stack.Children.Add(kindRow);

        var input = new TextBox
        {
            Tag = "標題（檔案與圖片可留空）",
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 12),
        };
        stack.Children.Add(input);

        void ConfirmCreate()
        {
            var title = input.Text.Trim();
            if (selectedKind is "file" or "image")
            {
                var dlg = new OpenFileDialog
                {
                    Title = selectedKind == "image" ? "選擇圖片" : "選擇附件檔案",
                    Filter = selectedKind == "image" ? "圖片檔|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp|所有檔案|*.*" : "所有檔案|*.*",
                };
                if (dlg.ShowDialog() != true) return;
                var (mediaName, origName) = AttachmentStore.ImportFile(dlg.FileName);
                var child = new BoardNode
                {
                    Kind = selectedKind,
                    X = canvasPt.X - 120,
                    Y = canvasPt.Y - 60,
                    Width = selectedKind == "image" ? 260 : 230,
                    Height = selectedKind == "image" ? 180 : 88,
                    Title = string.IsNullOrEmpty(title) ? origName : title,
                    MediaPath = mediaName,
                    OriginalFileName = origName,
                };
                board.Nodes.Add(child);
                board.Edges.Add(new BoardEdge { FromId = parent.Id, ToId = child.Id, FromAnchor = fromAnchor, ToAnchor = InferOppositeAnchor(fromAnchor) });
                selectedNodeId = child.Id;
                SaveBoard();
                DismissQuickCreateCard();
                RenderBoard();
                return;
            }

            if (string.IsNullOrEmpty(title))
                title = selectedKind == "link" ? "https://" : selectedKind == "text" ? "補充說明" : "新子任務";

            var newNode = SpawnChildNode(parent, fromAnchor, canvasPt, selectedKind, title);
            if (selectedKind == "link")
            {
                newNode.Url = title.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? title : "https://" + title;
                SaveBoard();
                RenderBoard();
            }
            DismissQuickCreateCard();
        }

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { ConfirmCreate(); e.Handled = true; }
            else if (e.Key == Key.Escape) { DismissQuickCreateCard(); e.Handled = true; }
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = Ui.Btn("取消", null, DismissQuickCreateCard, "WsGhost");
        cancelBtn.Margin = new Thickness(0, 0, 6, 0);
        var okBtn = Ui.Btn("建立並連線", null, ConfirmCreate, "WsPrimary");
        actions.Children.Add(cancelBtn);
        actions.Children.Add(okBtn);
        stack.Children.Add(actions);

        card.Child = stack;

        var left = Math.Clamp(viewportPt.X - 20, 12, Math.Max(12, viewport.ActualWidth - 332));
        var topPos = Math.Clamp(viewportPt.Y - 20, 12, Math.Max(12, viewport.ActualHeight - 270));
        Canvas.SetLeft(card, left);
        Canvas.SetTop(card, topPos);
        overlayCanvas.Children.Add(card);
        Motion.Pop(card, 0.9, 170, new Point(0, 0));
        input.Loaded += (_, _) => input.Focus();
    }

    string? HitTestNodeId(Point canvasPt, string ignoreNodeId)
    {
        string? found = null;
        VisualTreeHelper.HitTest(
            nodeLayer,
            null,
            result =>
            {
                var d = result.VisualHit;
                while (d != null && d != nodeLayer)
                {
                    if (d is Border b && b.Tag is string id && id != ignoreNodeId && nodeVisuals.ContainsKey(id))
                    {
                        found = id;
                        return HitTestResultBehavior.Stop;
                    }
                    d = VisualTreeHelper.GetParent(d);
                }
                return HitTestResultBehavior.Continue;
            },
            new PointHitTestParameters(canvasPt));
        // 收合的群組畫在另一層，也可以當連線的終點
        return found ?? board.Nodes.LastOrDefault(n => IsGroup(n) && n.Collapsed && n.Id != ignoreNodeId && GetNodeDisplayRect(n).Contains(canvasPt))?.Id;
    }

    BoardNode SpawnChildNode(BoardNode parent, string fromAnchor, Point canvasPt, string kind, string defaultTitle)
    {
        var w = kind == "task" ? 252 : 240;
        var h = kind == "task" ? 132 : 108;
        var child = new BoardNode
        {
            Kind = kind,
            X = canvasPt.X - w / 2.0,
            Y = canvasPt.Y - h / 2.0,
            Width = w,
            Height = h,
            Title = defaultTitle,
        };
        board.Nodes.Add(child);
        board.Edges.Add(new BoardEdge
        {
            FromId = parent.Id,
            ToId = child.Id,
            FromAnchor = fromAnchor,
            ToAnchor = InferOppositeAnchor(fromAnchor),
        });
        selectedNodeId = child.Id;
        SaveBoard();
        RenderBoard();
        SetStatus("已建立子節點。");
        return child;
    }

    #endregion

    #region 節點編輯與刪除語意（含 Cycle-Safe BFS）

    void EditNode(BoardNode node)
    {
        if (IsGroup(node))
        {
            RenameGroup(node);
            return;
        }
        if (node.Kind == "file" && !string.IsNullOrWhiteSpace(node.MediaPath))
        {
            var path = AttachmentStore.ResolvePath(node.MediaPath);
            if (File.Exists(path))
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            }
            return;
        }
        var linkedTask = !string.IsNullOrEmpty(node.LinkedTaskId)
            ? Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId)
            : null;
        var initialTitle = linkedTask != null ? linkedTask.Title : node.Title;
        var result = PromptNodeEdit(initialTitle, node.Content);
        if (result == null) return;
        node.Title = result.Value.title.Trim();
        node.Content = result.Value.content.Trim();
        if (linkedTask != null)
        {
            linkedTask.Title = node.Title;
            linkedTask.Note = node.Content;
            Hub.Commit(ChangeSource.Boards);
        }
        SaveBoard();
        RenderBoard();
    }

    // 移除節點可以復原，所以不問；刪除任務救不回來，才需要確認。
    void DeleteTaskAndNode(BoardNode node, TodoTask task)
    {
        if (!Dialogs.Confirm(Window.GetWindow(this), $"永久刪除「{task.Title}」？", "任務和它的節點都會刪除，任務無法復原。")) return;
        Hub.QueueGoogleDelete(task);
        Hub.Tasks.Remove(task);
        selectedNodeId = node.Id;
        RemoveSelected();
        Hub.Commit(ChangeSource.Boards);
        SetStatus("已刪除任務與節點。");
    }

    #endregion

    #region 待辦池抽屜與對話框

    void RenderBacklogDrawer()
    {
        backlogDrawerList.Children.Clear();
        var pending = Hub.Tasks.Where(t => !t.IsDone).OrderByDescending(t => t.InBacklog).ToList();
        if (pending.Count == 0)
        {
            backlogDrawerList.Children.Add(new TextBlock
            {
                Text = "目前沒有未完成任務。",
                FontSize = 12,
                Foreground = Ui.Res("Faint"),
                Margin = new Thickness(4, 12, 4, 0),
            });
            return;
        }
        foreach (var task in pending)
        {
            var item = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Ui.Res("CardBrush"),
                BorderBrush = Ui.Res("OutlineVariant"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = Cursors.Hand,
                ToolTip = "點一下加入目前白板",
                Child = new TextBlock
                {
                    Text = task.Title,
                    FontSize = 12.5,
                    Foreground = Ui.Res("Text"),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            var captured = task;
            item.MouseLeftButtonUp += (_, _) => AddOrFocusTaskNode(captured);
            backlogDrawerList.Children.Add(item);
        }
    }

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

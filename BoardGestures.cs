using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 畫布的滑鼠與拖放手勢，以及座標換算、平移縮放。
sealed partial class CanvasBoardView
{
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
        if (!Motion.On || !IsLoaded || ms <= 0) { StepView(1); return; } // 0 毫秒時進度值沒有變化，不會觸發 StepView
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
            e.Effects = e.Data.GetDataPresent(MainWindow.DragFormat) ? DragDropEffects.Move : (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) || Hub.Dragged != null)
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
        menu.Item("用 VS Code 開啟", "\uE943", OpenInCode);
        menu.Items.Add(new Separator());
        menu.Item("新增任務", "\uE73A", () => CreateNode("task", "新待處理任務", at));
        menu.Item("新增文字", "\uE8D2", () => CreateNode("text", "設計備忘", at));
        menu.Item("新增群組", "\uE8B7", () => CreateEmptyGroup(at));
        var backlog = menu.Item("從待辦放入", "\uE8FD", () => { });
        menu.Opened += (_, _) => FillBacklogMenu(backlog, () => at);
        var templates = menu.Item("套用模板", "\uE8A5", () => { });
        menu.Opened += (_, _) => FillTemplateMenu(templates, () => at);
        menu.Items.Add(new Separator());
        menu.Item("貼上", "\uE77F", () => PasteFromClipboardAt(at), keys: "Ctrl+V");
        menu.Item("全選", "\uE8B3", SelectAll, keys: "Ctrl+A");
        menu.Items.Add(new Separator());
        AddExportMenu(menu);
        menu.Item("匯入白板…", "\uE8B5", ImportBoard);
        return menu;
    }

    void OnViewportDrop(object sender, DragEventArgs e)
    {
        var dropPt = ScreenToCanvas(e.GetPosition(viewport));
        if (MainWindow.TaskFrom(e) is { } dropped)
        {
            AddOrFocusTaskNode(dropped, dropPt);
            return;
        }
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            AddFileNodes(files, dropPt);
            return;
        }

        if (e.Data.GetData(DataFormats.UnicodeText) is string text) AddTextNode(text, dropPt);
    }

    #endregion
}

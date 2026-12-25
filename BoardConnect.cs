using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeskHub;

// 從錨點拖出連線，以及放開後的快建卡片。
sealed partial class CanvasBoardView
{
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
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace DeskHub;

// 白板的繪製：節點卡片、連線與錨點。
sealed partial class CanvasBoardView
{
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
        if (backlogDrawer.Visibility == Visibility.Visible) RenderBacklogDrawer();
        RefreshMap();
        RefreshOutline();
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
            var (c1, c2) = GetBezierControls(p1, edge.FromAnchor, p2, edge.ToAnchor);
            var stroke = ResolveEdgeBrush(edge.Color, isPreview: false, highlighted: highlighted);
            var thickness = highlighted ? 2.2 : 1.7;
            var path = CreateBezierPath(p1, edge.FromAnchor, p2, edge.ToAnchor, isPreview: false, highlighted: highlighted, style: edge.Style, color: edge.Color);
            path.Cursor = Cursors.Hand;
            path.ToolTip = "按右鍵可以調整樣式、插入節點、反轉或斷開";

            // 按右鍵才建選單：每次重畫都替每條線建好，線一多就會卡
            path.MouseRightButtonUp += (_, e) =>
            {
                var menu = Ui.Menu();
                menu.Item("在中間插入任務", "\uE710", () => InsertOnEdge(edge, p1 + (p2 - p1) / 2));
                menu.Item("反轉方向", "\uE8AB", () => ReverseEdge(edge));
                menu.Item("編輯標籤", "\uE8AC", () => EditEdgeLabel(edge));
                menu.Items.Add(new Separator());
                AddEdgeStyleMenu(menu, edge);
                menu.Items.Add(new Separator());
                menu.Item("斷開連線", "\uE8CD", () =>
                {
                    board.Edges.Remove(edge);
                    SaveBoard();
                    RenderEdges();
                    SetStatus("已斷開連線，節點與任務都還在。");
                });
                menu.PlacementTarget = path;
                menu.IsOpen = true;
                e.Handled = true;
            };

            edgeLayer.Children.Add(path);

            // 繪製箭頭（預設 end 單向；both 雙向；none 無箭頭）
            var arrowMode = string.IsNullOrEmpty(edge.Arrow) ? "end" : edge.Arrow;
            if (arrowMode is "end" or "both")
                edgeLayer.Children.Add(BuildArrowHead(p2, p2 - c2, stroke, thickness));
            if (arrowMode == "both")
                edgeLayer.Children.Add(BuildArrowHead(p1, p1 - c1, stroke, thickness));

            // 繪製連線標籤膠囊（位於貝茲曲線中點 t = 0.5）
            if (!string.IsNullOrWhiteSpace(edge.Label))
            {
                var mid = BezierPoint(p1, c1, c2, p2, 0.5);
                var badge = new Border
                {
                    Background = Ui.Res("WsFloatBg"),
                    BorderBrush = stroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 2, 7, 2),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = edge.Label,
                        FontSize = 10.5,
                        Foreground = Ui.Res("Text"),
                    },
                };
                badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(badge, mid.X - badge.DesiredSize.Width / 2);
                Canvas.SetTop(badge, mid.Y - badge.DesiredSize.Height / 2);
                edgeLayer.Children.Add(badge);
            }
        }
    }

    static (Point C1, Point C2) GetBezierControls(Point start, string fromAnchor, Point end, string toAnchor)
    {
        var dist = Math.Max(52, Math.Min(190, (end - start).Length * 0.45));
        Vector Offset(string a) => a switch
        {
            "top" => new Vector(0, -dist),
            "bottom" => new Vector(0, dist),
            "left" => new Vector(-dist, 0),
            _ => new Vector(dist, 0),
        };
        return (start + Offset(fromAnchor), end + Offset(toAnchor));
    }

    static Point BezierPoint(Point p0, Point p1, Point p2, Point p3, double t)
    {
        var u = 1 - t;
        var x = u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X;
        var y = u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y;
        return new Point(x, y);
    }

    static Brush ResolveEdgeBrush(string? colorTag, bool isPreview, bool highlighted)
    {
        if (isPreview) return Ui.Res("Accent");
        if (!string.IsNullOrEmpty(colorTag))
        {
            var border = ResolveGroupColors(colorTag).Border.Clone();
            border.Opacity = highlighted ? 1.0 : 0.9;
            border.Freeze();
            return border;
        }
        return Ui.Res(highlighted ? "Accent" : "OutlineVariant");
    }

    static DoubleCollection? ResolveEdgeDash(string? style, bool isPreview)
    {
        if (isPreview) return new DoubleCollection([5, 4]);
        return style switch
        {
            "dashed" => new DoubleCollection([6, 4]),
            "dotted" => new DoubleCollection([2, 3]),
            _ => null,
        };
    }

    static Polygon BuildArrowHead(Point tip, Vector dir, Brush fill, double thickness)
    {
        if (dir.Length < 0.001) dir = new Vector(1, 0);
        dir.Normalize();
        var perp = new Vector(-dir.Y, dir.X);
        var len = 9.0 + thickness;
        var halfWidth = 4.2 + thickness * 0.45;
        var back = tip - dir * len;
        return new Polygon
        {
            Points = [tip, back + perp * halfWidth, back - perp * halfWidth],
            Fill = fill,
            IsHitTestVisible = false,
        };
    }

    static Point GetAnchorPoint(BoardNode n, string anchor) => GetAnchorPointForRect(GetNodeDisplayRect(n), anchor);

    static string InferOppositeAnchor(string anchor) => anchor switch
    {
        "top" => "bottom",
        "bottom" => "top",
        "left" => "right",
        _ => "left",
    };

    Path CreateBezierPath(Point start, string fromAnchor, Point end, string toAnchor, bool isPreview, bool highlighted = false, string? style = null, string? color = null)
    {
        var (c1, c2) = GetBezierControls(start, fromAnchor, end, toAnchor);

        var fig = new PathFigure { StartPoint = start };
        fig.Segments.Add(new BezierSegment(c1, c2, end, true));
        var geo = new PathGeometry([fig]);

        return new Path
        {
            Data = geo,
            Stroke = ResolveEdgeBrush(color, isPreview, highlighted),
            StrokeThickness = isPreview ? 2.4 : highlighted ? 2.2 : 1.7,
            StrokeDashArray = ResolveEdgeDash(style, isPreview),
            StrokeDashCap = PenLineCap.Round,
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
            if (linkedTask?.Steps.Count > 0)
            {
                var steps = new TextBlock
                {
                    Text = $"{linkedTask.Steps.Count(s => s.Done)}／{linkedTask.Steps.Count} 步",
                    FontSize = 10.5, Foreground = Ui.Res("Subtle"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0),
                    ToolTip = StepsText(linkedTask),
                };
                DockPanel.SetDock(steps, Dock.Right);
                fDock.Children.Add(steps);
            }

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
                        Text = $"{due:M/d} {linkedTask.DueClock}".TrimEnd() + " 截止",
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

        root.Children.Add(BuildNodeBody(node, displayTitle, linkedTask?.Note ?? node.Content, isDone));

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
                if (!JumpToOutline(node)) EditNode(node);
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

    internal static string StepsText(TodoTask task) => string.Join("\n", task.Steps.Select(s => $"{(s.Done ? "✓" : "○")} {s.Name}"));

    UIElement BuildNodeBody(BoardNode node, string displayTitle, string content, bool isDone)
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
        else if (!string.IsNullOrWhiteSpace(content))
        {
            stack.Children.Add(new TextBlock
            {
                Text = content,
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
        var toTask = menu.Item("加入待辦池", "\uE73A", MakeTasks);
        menu.Opened += (_, _) =>
        {
            var count = SelectedNodes.Count(CanBeTask);
            toTask.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            toTask.Header = count > 1 ? $"把 {count} 個節點加入待辦池" : "加入待辦池";
        };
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
            menu.Item("刪除任務…", "\uE74D", () => DeleteTaskAndNode(node, linkedTask), danger: true);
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
            var matched = !hasSearch || MatchesSearch(node);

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
}

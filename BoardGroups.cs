using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 白板群組（Group / Frame）：支援整包拖曳、拖入拖出自動歸屬、收合摘要卡、跨界連線重定向、語意色標與一鍵轉子白板
sealed partial class CanvasBoardView
{
    const double GroupPadX = 24;
    const double GroupPadTop = 48;
    const double GroupPadBottom = 24;
    const double GroupCollapsedWidth = 260;
    const double GroupCollapsedHeight = 96;

    static readonly (string Key, string Label, string DarkBg, string DarkBorder, string LightBg, string LightBorder)[] GroupColorTags =
    [
        ("",       "預設",   "#168E84A8", "#508E84A8", "#18665E58", "#48665E58"),
        ("amber",  "琥珀",   "#28E6AF58", "#88E6AF58", "#26D97706", "#78D97706"),
        ("sage",   "鼠尾草", "#2634D399", "#8034D399", "#24059669", "#72059669"),
        ("sky",    "晴空",   "#2638BDF8", "#8038BDF8", "#222563EB", "#722563EB"),
        ("rose",   "玫瑰",   "#26FB7185", "#80FB7185", "#22E11D48", "#72E11D48"),
        ("violet", "紫羅蘭", "#28A78BFA", "#85A78BFA", "#227C3AED", "#727C3AED"),
    ];

    static (Brush Bg, Brush Border) ResolveGroupColors(string? tag)
    {
        var spec = GroupColorTags.FirstOrDefault(t => t.Key == (tag ?? ""));
        if (spec.DarkBg == null) spec = GroupColorTags[0];
        var isLight = ThemeManager.IsLightTheme();
        var bg = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isLight ? spec.LightBg : spec.DarkBg));
        bg.Freeze();
        var border = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isLight ? spec.LightBorder : spec.DarkBorder));
        border.Freeze();
        return (bg, border);
    }

    static bool IsGroup(BoardNode node) => node.Kind == "group";

    // 群組收合時回傳緊湊摘要卡尺寸，不覆蓋原本展開時的 Width / Height
    static Rect GetNodeDisplayRect(BoardNode node) =>
        IsGroup(node) && node.Collapsed
            ? new Rect(node.X, node.Y, GroupCollapsedWidth, GroupCollapsedHeight)
            : new Rect(node.X, node.Y, node.Width, node.Height);

    static Point GetAnchorPointForRect(Rect r, string anchor) => anchor switch
    {
        "top" => new Point(r.X + r.Width / 2, r.Y),
        "bottom" => new Point(r.X + r.Width / 2, r.Y + r.Height),
        "left" => new Point(r.X, r.Y + r.Height / 2),
        _ => new Point(r.X + r.Width, r.Y + r.Height / 2),
    };

    List<BoardNode> GetGroupMembers(string groupId) =>
        board.Nodes.Where(n => !IsGroup(n) && n.GroupId == groupId).ToList();

    bool IsHiddenByCollapsedGroup(BoardNode node, Dictionary<string, BoardNode> map) =>
        !IsGroup(node)
        && !string.IsNullOrEmpty(node.GroupId)
        && map.TryGetValue(node.GroupId, out var g)
        && IsGroup(g)
        && g.Collapsed;

    // 連線端點解析：若節點在已收合的群組內，重定向至該群組摘要卡
    BoardNode ResolveEdgeEndpoint(BoardNode node, Dictionary<string, BoardNode> map)
    {
        if (!IsGroup(node)
            && !string.IsNullOrEmpty(node.GroupId)
            && map.TryGetValue(node.GroupId, out var g)
            && IsGroup(g)
            && g.Collapsed)
            return g;
        return node;
    }

    // 移動、複製群組時，裡面的節點要一起走。
    List<BoardNode> MovingNodes
    {
        get
        {
            var groups = SelectedNodes.Where(IsGroup).Select(n => n.Id).ToHashSet();
            return board.Nodes.Where(n => selection.Contains(n.Id) || n.GroupId != null && groups.Contains(n.GroupId)).ToList();
        }
    }

    // 要跳到的節點如果收在群組裡，先把群組展開。
    void Reveal(BoardNode node)
    {
        if (!IsHiddenByCollapsedGroup(node, board.Nodes.ToDictionary(n => n.Id))) return;
        board.Nodes.First(n => n.Id == node.GroupId).Collapsed = false;
        SaveBoard();
        RenderBoard();
    }

    void CreateGroupFromSelectionOrCenter()
    {
        var members = SelectedNodes.Where(n => !IsGroup(n)).ToList();
        if (members.Count > 0)
        {
            var bounds = members.Select(n => new Rect(n.X, n.Y, n.Width, n.Height)).Aggregate(Rect.Union);
            var group = new BoardNode
            {
                Kind = "group",
                Title = "新群組",
                X = bounds.X - GroupPadX,
                Y = bounds.Y - GroupPadTop,
                Width = Math.Max(260, bounds.Width + GroupPadX * 2),
                Height = Math.Max(160, bounds.Height + GroupPadTop + GroupPadBottom),
            };
            board.Nodes.Add(group);
            foreach (var m in members) m.GroupId = group.Id;
            selectedNodeId = group.Id;
            SaveBoard();
            RenderBoard();
            SetStatus($"已將 {members.Count} 個節點建立為群組。");
            return;
        }

        CreateEmptyGroup(ScreenToCanvas(new Point(Math.Max(260, viewport.ActualWidth / 2), Math.Max(180, viewport.ActualHeight / 2))));
    }

    void CreateEmptyGroup(Point center)
    {
        var group = new BoardNode
        {
            Kind = "group",
            Title = "新群組",
            X = center.X - 180,
            Y = center.Y - 130,
            Width = 360,
            Height = 260,
        };
        board.Nodes.Add(group);
        selectedNodeId = group.Id;
        SaveBoard();
        RenderBoard();
        SetStatus("已建立群組框，把節點拖進框內就會自動歸組。");
    }

    void FitGroupBounds(BoardNode group, bool onlyExpand = false)
    {
        var members = GetGroupMembers(group.Id);
        if (members.Count == 0) return;

        var bounds = members.Select(n => new Rect(n.X, n.Y, n.Width, n.Height)).Aggregate(Rect.Union);
        var targetLeft = bounds.X - GroupPadX;
        var targetTop = bounds.Y - GroupPadTop;
        var targetRight = bounds.Right + GroupPadX;
        var targetBottom = bounds.Bottom + GroupPadBottom;

        if (onlyExpand)
        {
            targetLeft = Math.Min(group.X, targetLeft);
            targetTop = Math.Min(group.Y, targetTop);
            targetRight = Math.Max(group.X + group.Width, targetRight);
            targetBottom = Math.Max(group.Y + group.Height, targetBottom);
        }

        group.X = targetLeft;
        group.Y = targetTop;
        group.Width = Math.Max(260, targetRight - targetLeft);
        group.Height = Math.Max(160, targetBottom - targetTop);
    }

    // 拖曳一般節點放開後，自動偵測中心點落在哪個展開中的群組（重疊時取面積最小者）
    bool AssignGroupsOnDrop(IEnumerable<BoardNode> droppedNodes)
    {
        var openGroups = board.Nodes.Where(n => IsGroup(n) && !n.Collapsed).ToList();
        var changed = false;
        var touchedGroups = new HashSet<string>();
        var dropped = droppedNodes.ToList();
        var ids = dropped.Select(n => n.Id).ToHashSet();
        var map = board.Nodes.ToDictionary(n => n.Id);

        foreach (var node in dropped)
        {
            // 跟著自己的群組一起移動，或收在群組裡的，歸屬不變
            if (IsGroup(node) || node.GroupId != null && ids.Contains(node.GroupId) || IsHiddenByCollapsedGroup(node, map)) continue;
            var center = new Point(node.X + node.Width / 2, node.Y + node.Height / 2);
            var hit = openGroups
                .Where(g => new Rect(g.X, g.Y, g.Width, g.Height).Contains(center))
                .OrderBy(g => g.Width * g.Height)
                .FirstOrDefault();
            var nextGroupId = hit?.Id;
            if (node.GroupId != nextGroupId)
            {
                node.GroupId = nextGroupId;
                changed = true;
            }
            if (nextGroupId != null) touchedGroups.Add(nextGroupId);
        }

        foreach (var gid in touchedGroups)
        {
            var g = openGroups.FirstOrDefault(x => x.Id == gid);
            if (g == null) continue;
            var (ox, oy, ow, oh) = (g.X, g.Y, g.Width, g.Height);
            FitGroupBounds(g, onlyExpand: true);
            if (Math.Abs(ox - g.X) > 0.5 || Math.Abs(oy - g.Y) > 0.5 || Math.Abs(ow - g.Width) > 0.5 || Math.Abs(oh - g.Height) > 0.5)
                changed = true;
        }
        return changed;
    }

    void ToggleGroupCollapsed(BoardNode group)
    {
        group.Collapsed = !group.Collapsed;
        if (group.Collapsed)
        {
            var memberIds = GetGroupMembers(group.Id).Select(m => m.Id).ToHashSet();
            selection.ExceptWith(memberIds);
        }
        SaveBoard();
        RenderBoard();
    }

    void Ungroup(BoardNode group)
    {
        var members = GetGroupMembers(group.Id);
        foreach (var m in members) m.GroupId = null;
        board.Nodes.Remove(group);
        selection.Remove(group.Id);
        SaveBoard();
        RenderBoard();
        SetStatus(members.Count > 0 ? $"已解散群組，保留 {members.Count} 個節點。" : "已移除空群組。");
    }

    void DeleteGroupWithMembers(BoardNode group)
    {
        var members = GetGroupMembers(group.Id);
        if (members.Count > 0 && !Dialogs.Confirm(Window.GetWindow(this), $"刪除群組「{group.Title}」？", $"群組與內部的 {members.Count} 個節點都會從白板移除（可按 Ctrl+Z 復原）。"))
            return;
        var ids = members.Select(m => m.Id).Append(group.Id).ToHashSet();
        board.Nodes.RemoveAll(n => ids.Contains(n.Id));
        board.Edges.RemoveAll(e => ids.Contains(e.FromId) || ids.Contains(e.ToId));
        selection.ExceptWith(ids);
        SaveBoard();
        RenderBoard();
        SetStatus($"已移除群組與 {members.Count} 個成員節點。");
    }

    void ConvertGroupToSubBoard(BoardNode group)
    {
        var members = GetGroupMembers(group.Id);
        if (members.Count == 0)
        {
            SetStatus("空群組沒有節點可打包。");
            return;
        }
        foreach (var m in members) m.GroupId = null;
        var entry = AddEntryCard(string.IsNullOrWhiteSpace(group.Title) ? "子白板" : group.Title, new Point(group.X, group.Y));
        entry.ColorTag = group.ColorTag;
        RedirectEdges([group.Id], entry.Id);
        board.Nodes.Remove(group);
        MoveIntoSubBoard(entry, members);
    }

    BoardNode AddEntryCard(string title, Point at)
    {
        var entry = new BoardNode { Kind = "task", Title = title, X = at.X, Y = at.Y, Width = 252, Height = 132 };
        board.Nodes.Add(entry);
        return entry;
    }

    // 把選取的節點收進一塊新的子白板，原地留下入口卡片。
    void PackSelectionIntoSubBoard()
    {
        var nodes = MovingNodes;
        if (nodes.Count == 0) { SetStatus("先選取節點，再收進子白板。"); return; }
        if (SelectedNodes is [var only] && IsGroup(only)) { ConvertGroupToSubBoard(only); return; }
        var bounds = nodes.Select(GetNodeDisplayRect).Aggregate(Rect.Union);
        var entry = AddEntryCard("新子白板", bounds.TopLeft);
        if (nodes.Select(n => n.GroupId).Distinct().ToList() is [var shared]) entry.GroupId = shared; // 原本在同一個群組裡，入口也留在那裡
        MoveIntoSubBoard(entry, nodes);
    }

    // 搬進子白板的紀錄：復原與重做時，子白板那邊要跟著拿掉或放回。
    sealed record Transfer(string Before, string After, string ChildId, List<BoardNode> Nodes, List<BoardEdge> Edges);
    readonly List<Transfer> transfers = [];

    void MoveIntoSubBoard(BoardNode entry, List<BoardNode> nodes) => SendNodes(nodes, BoardStore.OpenOrCreateChildBoard(board, entry), entry.Id);

    // 把節點搬到另一塊白板。有入口卡片時對外的線改接到入口，沒有就斷開；沒指定位置就排在既有內容下方。
    void SendNodes(List<BoardNode> nodes, BoardData target, string? entryId = null, Point? near = null)
    {
        if (nodes.Count == 0) return;
        var before = saved;
        var ids = nodes.Select(n => n.Id).ToHashSet();
        var inner = board.Edges.Where(e => ids.Contains(e.FromId) && ids.Contains(e.ToId)).ToList();

        var bounds = nodes.Select(n => new Rect(n.X, n.Y, n.Width, n.Height)).Aggregate(Rect.Union);
        var spot = near ?? (target.Nodes.Count == 0 ? new Point(80, 80) : new Point(target.Nodes.Min(n => n.X), target.Nodes.Max(n => n.Y + n.Height) + 40));
        while (target.Nodes.Any(n => new Rect(n.X, n.Y, n.Width, n.Height).IntersectsWith(new Rect(spot, bounds.Size)))) spot.Y += 40;
        var by = spot - bounds.TopLeft;
        foreach (var n in nodes)
        {
            n.X += by.X;
            n.Y += by.Y;
            if (n.GroupId != null && !ids.Contains(n.GroupId)) n.GroupId = null;
        }
        target.Nodes.AddRange(nodes);
        target.Edges.AddRange(inner);
        BoardStore.SaveBoard(target); // 先存目的地，中途出事只會重複，不會遺失

        board.Nodes.RemoveAll(n => ids.Contains(n.Id));
        board.Edges.RemoveAll(inner.Contains);
        if (entryId != null) RedirectEdges(ids, entryId);
        var cut = board.Edges.RemoveAll(e => ids.Contains(e.FromId) || ids.Contains(e.ToId));
        selectedNodeId = entryId;
        SaveBoard();
        transfers.Add(new Transfer(before, saved, target.Id, nodes, inner));
        RenderBoard();
        SetStatus($"已把 {nodes.Count(n => !IsGroup(n))} 個節點{(entryId != null ? "收進子白板" : "移到")}「{target.Name}」{(cut > 0 ? $"，斷開 {cut} 條連線" : "")}，按 Ctrl+Z 可以復原。");
    }

    // 原本連到這些節點的線改連到入口卡片，重複的合併。
    void RedirectEdges(HashSet<string> ids, string entryId)
    {
        foreach (var e in board.Edges)
        {
            if (ids.Contains(e.FromId)) e.FromId = entryId;
            if (ids.Contains(e.ToId)) e.ToId = entryId;
        }
        board.Edges = board.Edges.Where(e => e.FromId != e.ToId).DistinctBy(e => (e.FromId, e.ToId)).ToList();
    }

    void ReplayTransfers(string from, string to)
    {
        foreach (var t in transfers)
        {
            var back = t.After == from && t.Before == to;
            if (!back && !(t.Before == from && t.After == to)) continue;
            var child = BoardStore.LoadBoard(t.ChildId);
            var ids = t.Nodes.Select(n => n.Id).ToHashSet();
            child.Nodes.RemoveAll(n => ids.Contains(n.Id));
            child.Edges.RemoveAll(e => ids.Contains(e.FromId) || ids.Contains(e.ToId));
            if (!back)
            {
                child.Nodes.AddRange(t.Nodes);
                child.Edges.AddRange(t.Edges);
            }
            BoardStore.SaveBoard(child);
        }
    }

    // 拖曳中：滑鼠停在別的任務卡片上時標示它，放開就收進它的子白板。
    BoardNode? HoverSubBoard(Point at, IEnumerable<BoardNode> dragging)
    {
        var moving = dragging.ToList();
        var target = board.Nodes.LastOrDefault(n => n.Kind == "task" && nodeVisuals.ContainsKey(n.Id) && !moving.Contains(n) && GetNodeDisplayRect(n).Contains(at));
        if (target?.Id == connectTargetId) return target;
        connectTargetId = target?.Id;
        UpdateSelectionAndAnchors();
        if (target == null) return null;
        previewLayer.Children.Clear();
        foreach (var n in moving)
            if (nodeVisuals.TryGetValue(n.Id, out var visual)) visual.Opacity = 0.45; // 讓底下的卡片看得到
        SetStatus("放開就收進這張卡片的子白板。");
        return target;
    }

    // 拖曳結束：取出停留的卡片並清掉標示。
    BoardNode? EndHover()
    {
        var target = board.Nodes.FirstOrDefault(n => n.Id == connectTargetId);
        connectTargetId = null;
        UpdateSelectionAndAnchors();
        return target;
    }

    void UngroupSelected()
    {
        var groups = SelectedNodes.Where(IsGroup).ToList();
        if (groups.Count == 0) SetStatus("先選取群組，再解散。");
        foreach (var group in groups) Ungroup(group);
    }

    Border BuildGroupVisual(BoardNode group)
    {
        var (bg, borderBrush) = ResolveGroupColors(group.ColorTag);
        var members = GetGroupMembers(group.Id);
        var taskMembers = members.Where(m => m.Kind == "task").ToList();
        var doneTasks = taskMembers.Count(m =>
        {
            var t = !string.IsNullOrEmpty(m.LinkedTaskId) ? Hub.Tasks.FirstOrDefault(x => x.Id == m.LinkedTaskId) : null;
            return t != null ? t.IsDone : m.Done;
        });

        var rect = GetNodeDisplayRect(group);
        var card = new Border
        {
            Tag = group.Id,
            Width = rect.Width,
            Height = rect.Height,
            CornerRadius = new CornerRadius(16),
            Background = group.Collapsed ? Ui.Res("WsFloatBg") : bg,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(group.Collapsed ? 1.8 : 1.5),
            ClipToBounds = true,
        };
        if (group.Collapsed)
        {
            card.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.28,
                Color = Colors.Black,
            };
        }
        Canvas.SetLeft(card, group.X);
        Canvas.SetTop(card, group.Y);

        var root = new DockPanel { LastChildFill = group.Collapsed }; // 展開時只有標題列，要貼在框的上緣

        // 標題列（雙擊改名、拖曳整包移動）
        var header = new DockPanel
        {
            Height = 38,
            Margin = new Thickness(10, 4, 8, 2),
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll,
            LastChildFill = true,
        };

        var collapseBtn = Ui.Btn(null, group.Collapsed ? "\uE76C" : "\uE70D", () => ToggleGroupCollapsed(group), "WsGhost", group.Collapsed ? "展開群組" : "收合群組");
        collapseBtn.Height = collapseBtn.MinWidth = 26;
        collapseBtn.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(collapseBtn, Dock.Left);
        header.Children.Add(collapseBtn);

        var moreBtn = Ui.Btn(null, "\uE712", () =>
        {
            selectedNodeId = group.Id;
            UpdateSelectionAndAnchors();
            card.ContextMenu.PlacementTarget = card;
            card.ContextMenu.IsOpen = true;
        }, "WsGhost", "群組操作");
        moreBtn.Height = moreBtn.MinWidth = 26;
        DockPanel.SetDock(moreBtn, Dock.Right);
        header.Children.Add(moreBtn);

        var countText = taskMembers.Count > 0 ? $"{doneTasks}/{taskMembers.Count} · {members.Count}" : $"{members.Count}";
        var badge = new Border
        {
            Background = Ui.Res("BadgeMutedBg"),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(6, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = countText,
                FontSize = 10.5,
                Foreground = Ui.Res("Subtle"),
            },
        };
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(group.Title) ? "未命名群組" : group.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ui.Res("Text"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        header.Children.Add(titleText);

        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // 收合狀態：顯示摘要與完成進度條
        if (group.Collapsed)
        {
            var summary = new StackPanel { Margin = new Thickness(14, 2, 14, 12), VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(new TextBlock
            {
                Text = members.Count == 0
                    ? "空群組（點箭頭展開）"
                    : taskMembers.Count > 0
                        ? $"已收合 · 內含 {members.Count} 個節點，任務完成 {doneTasks}/{taskMembers.Count}"
                        : $"已收合 · 內含 {members.Count} 個節點",
                FontSize = 11.5,
                Foreground = Ui.Res("Subtle"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (taskMembers.Count > 0)
            {
                var track = new Border
                {
                    Height = 5,
                    CornerRadius = new CornerRadius(3),
                    Background = Ui.Res("Divider"),
                    Margin = new Thickness(0, 8, 0, 0),
                    ClipToBounds = true,
                };
                var bar = new Grid();
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, doneTasks), GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, taskMembers.Count - doneTasks), GridUnitType.Star) });
                if (doneTasks > 0)
                {
                    var fill = new Border { Background = Ui.Res("Accent"), CornerRadius = new CornerRadius(3) };
                    Grid.SetColumn(fill, 0);
                    bar.Children.Add(fill);
                }
                track.Child = bar;
                summary.Children.Add(track);
            }
            root.Children.Add(summary);
        }

        var body = new Grid { Children = { root } };
        if (!group.Collapsed)
        {
            Ui.Corners(body, (moveX, moveY, dw, dh) =>
            {
                var w = Math.Clamp(card.Width + dw, 220, 2400);
                var h = Math.Clamp(card.Height + dh, 140, 1800);
                group.X += moveX * (card.Width - w);
                group.Y += moveY * (card.Height - h);
                card.Width = group.Width = w;
                card.Height = group.Height = h;
                PlaceNodes([group]);
            }, SaveBoard);
        }
        card.Child = body;

        card.MouseEnter += (_, _) => { hoveredNodeId = group.Id; UpdateSelectionAndAnchors(); };
        card.MouseLeave += (_, _) => { if (hoveredNodeId == group.Id) { hoveredNodeId = null; UpdateSelectionAndAnchors(); } };

        // 整包拖曳：拖曳標題列（或收合摘要卡任何地方）時，同步移動群組框與所有成員
        Point? dragStartCanvas = null;
        var moved = false;
        var ctrl = false;
        var released = false;
        List<(BoardNode Node, double X, double Y)> dragged = [];
        var dragTarget = group.Collapsed ? (UIElement)card : header;

        dragTarget.MouseLeftButtonDown += (_, e) =>
        {
            if (spacePressed) return;
            DismissQuickCreateCard();
            e.Handled = true;
            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                ToggleSelected(group.Id);
                return;
            }
            ctrl = Keyboard.Modifiers == ModifierKeys.Control; // 和節點一樣：點擊加選，拖曳複製
            if (!ctrl && e.ClickCount == 2)
            {
                RenameGroup(group);
                return;
            }
            if (!ctrl)
            {
                if (!selection.Contains(group.Id)) selectedNodeId = group.Id;
                UpdateSelectionAndAnchors();
                RenderEdges();
            }
            released = false;
            dragStartCanvas = ScreenToCanvas(e.GetPosition(viewport));
            moved = false;
            dragTarget.CaptureMouse();
        };
        dragTarget.MouseMove += (_, e) =>
        {
            if (dragStartCanvas is not Point start || !dragTarget.IsMouseCaptured) return;
            var by = ScreenToCanvas(e.GetPosition(viewport)) - start;
            var zoom = worldTransform.Matrix.M11;
            if (!moved)
            {
                if (by.Length * zoom < 4) return;
                moved = true;
                if (!selection.Contains(group.Id)) selectedNodeId = group.Id;
                if (ctrl) CloneSelectionInPlace();
                dragged = MovingNodes.Select(n => (n, n.X, n.Y)).ToList();
            }
            if (!ctrl) HoverSubBoard(start + by, dragged.Select(d => d.Node));
            foreach (var (n, x, y) in dragged) (n.X, n.Y) = (x + by.X, y + by.Y);
            PlaceNodes(dragged.Select(d => d.Node));
        };
        dragTarget.MouseLeftButtonUp += (_, _) =>
        {
            if (!dragTarget.IsMouseCaptured) return;
            released = true;
            dragTarget.ReleaseMouseCapture();
            if (ctrl && !moved) ToggleSelected(group.Id);
        };
        dragTarget.LostMouseCapture += (_, e) =>
        {
            if (dragStartCanvas == null || e.OriginalSource != dragTarget) return;
            dragStartCanvas = null;
            var into = EndHover();
            if (!moved) return;
            if (released && into != null) { MoveIntoSubBoard(into, dragged.Select(d => d.Node).ToList()); return; }
            var groupChanged = AssignGroupsOnDrop(dragged.Select(d => d.Node));
            SaveBoard();
            if (groupChanged) RenderBoard();
        };

        card.MouseRightButtonDown += (_, _) =>
        {
            if (selection.Contains(group.Id)) return;
            selectedNodeId = group.Id;
            UpdateSelectionAndAnchors();
            RenderEdges();
        };

        card.ContextMenu = BuildGroupContextMenu(group);
        return card;
    }

    void RenameGroup(BoardNode group)
    {
        var name = PromptText("重新命名群組", group.Title, "儲存");
        if (name == null) return;
        group.Title = string.IsNullOrWhiteSpace(name) ? "未命名群組" : name.Trim();
        SaveBoard();
        RenderBoard();
    }

    ContextMenu BuildGroupContextMenu(BoardNode group)
    {
        var menu = Ui.Menu("群組操作");
        menu.Item(group.Collapsed ? "展開群組" : "收合群組", group.Collapsed ? "\uE76C" : "\uE70D", () => ToggleGroupCollapsed(group));
        menu.Item("重新命名", "\uE8AC", () => RenameGroup(group), keys: "F2");
        if (!group.Collapsed)
            menu.Item("貼合內容", "\uE740", () => { FitGroupBounds(group, onlyExpand: false); SaveBoard(); RenderBoard(); });

        AddColorMenu(menu, group);

        menu.Items.Add(new Separator());
        menu.Item("轉成子白板", "\uE8A7", () => ConvertGroupToSubBoard(group), keys: "Ctrl+B");
        AddMoveMenu(menu);
        menu.Item("解散群組（保留節點）", "\uE8CD", () => Ungroup(group), keys: "Ctrl+Shift+G");
        menu.Item("刪除群組與內部節點…", "\uE74D", () => DeleteGroupWithMembers(group), danger: true);
        return menu;
    }
}

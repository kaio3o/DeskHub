using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace DeskHub;

enum AlignMode { Left, CenterX, Right, Top, CenterY, Bottom, SpreadX, SpreadY }

static class BoardLayout
{
    // 拖曳中的外框靠近別的節點的邊或中線（差距在 reach 內）時，回傳要補上的位移與該畫的對齊線。
    public static (Vector By, List<(Point From, Point To)> Lines) Snap(Rect box, IReadOnlyList<Rect> others, double reach)
    {
        static double[] Xs(Rect r) => [r.Left, r.Left + r.Width / 2, r.Right];
        static double[] Ys(Rect r) => [r.Top, r.Top + r.Height / 2, r.Bottom];
        double Nearest(Func<Rect, double[]> edges)
        {
            var gaps = from o in others from at in edges(o) from mine in edges(box) let gap = at - mine where Math.Abs(gap) <= reach orderby Math.Abs(gap) select gap;
            return gaps.FirstOrDefault();
        }
        var by = new Vector(Nearest(Xs), Nearest(Ys));
        box.Offset(by);

        // 同一條線上的節點合成一條，從最遠的一端畫到另一端
        var vertical = new Dictionary<double, Rect>();
        var horizontal = new Dictionary<double, Rect>();
        foreach (var o in others)
        {
            foreach (var x in Xs(o).Where(x => Xs(box).Any(m => Math.Abs(m - x) < 0.5))) Extend(vertical, x, o);
            foreach (var y in Ys(o).Where(y => Ys(box).Any(m => Math.Abs(m - y) < 0.5))) Extend(horizontal, y, o);
        }
        void Extend(Dictionary<double, Rect> lines, double at, Rect o)
        {
            at = Math.Round(at, 1);
            lines[at] = Rect.Union(lines.GetValueOrDefault(at, box), o);
        }
        return (by, [
            .. vertical.Select(l => (new Point(l.Key, l.Value.Top), new Point(l.Key, l.Value.Bottom))),
            .. horizontal.Select(l => (new Point(l.Value.Left, l.Key), new Point(l.Value.Right, l.Key))),
        ]);
    }

    // 對齊到選取範圍的邊或中線；Spread 讓首尾不動、中間間距相等。
    public static void Align(IReadOnlyList<BoardNode> nodes, AlignMode mode)
    {
        if (nodes.Count < (mode >= AlignMode.SpreadX ? 3 : 2)) return;
        double left = nodes.Min(n => n.X), right = nodes.Max(n => n.X + n.Width), top = nodes.Min(n => n.Y), bottom = nodes.Max(n => n.Y + n.Height);
        if (mode == AlignMode.SpreadX)
        {
            var gap = (right - left - nodes.Sum(n => n.Width)) / (nodes.Count - 1);
            foreach (var n in nodes.OrderBy(n => n.X + n.Width / 2)) { n.X = left; left += n.Width + gap; }
            return;
        }
        if (mode == AlignMode.SpreadY)
        {
            var gap = (bottom - top - nodes.Sum(n => n.Height)) / (nodes.Count - 1);
            foreach (var n in nodes.OrderBy(n => n.Y + n.Height / 2)) { n.Y = top; top += n.Height + gap; }
            return;
        }
        foreach (var n in nodes)
            switch (mode)
            {
                case AlignMode.Left: n.X = left; break;
                case AlignMode.CenterX: n.X = (left + right - n.Width) / 2; break;
                case AlignMode.Right: n.X = right - n.Width; break;
                case AlignMode.Top: n.Y = top; break;
                case AlignMode.CenterY: n.Y = (top + bottom - n.Height) / 2; break;
                case AlignMode.Bottom: n.Y = bottom - n.Height; break;
            }
    }
}

// 白板的多選、快速鍵、剪貼簿、復原與對齊
sealed partial class CanvasBoardView
{
    const string ClipFormat = "DeskHub.Nodes";
    sealed record NodeClip(string? CutId, List<BoardNode> Nodes, List<BoardEdge> Edges);
    sealed record Snapshot(List<BoardNode> Nodes, List<BoardEdge> Edges);

    static readonly (string Keys, string What)[] KeyHelp =
    [
        ("Ctrl+A", "全選"), ("Shift／Ctrl+點擊", "加選或取消選取"), ("空白處拖曳", "框選"),
        ("Ctrl+C／X／V", "複製、剪下、貼上"), ("Ctrl+D", "建立副本"), ("Ctrl+拖曳", "拖出一份副本"), ("Delete", "刪除"),
        ("Ctrl+G", "成組，加 Shift 解散群組"), ("Ctrl+B", "收進新的子白板"), ("拖到任務卡片上", "收進它的子白板"),
        ("Ctrl+Z／Ctrl+Y", "復原、重做"), ("方向鍵", "微調位置，加 Shift 移動更多"), ("F2", "編輯節點"),
        ("Alt+A／H／D", "靠左、水平置中、靠右"), ("Alt+W／V／S", "靠上、垂直置中、靠下"), ("Alt+Shift+H／V", "水平、垂直均分間距"),
        ("Ctrl+1～6", "切換工作站頁面"), ("Ctrl+9", "顯示整塊白板"), ("Ctrl+0", "回到原點與 100%"), ("Ctrl++／−", "放大、縮小"), ("Space 或中鍵拖曳", "移動畫布"),
    ];

    readonly HashSet<string> selection = [];
    readonly TextBlock selectionText = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0) };
    readonly List<Button> spreadButtons = [];
    Border selectionBar = null!;

    // 單選時的節點；多選時為 null
    string? selectedNodeId
    {
        get => selection.Count == 1 ? selection.First() : null;
        set { selection.Clear(); if (value != null) selection.Add(value); }
    }

    List<BoardNode> SelectedNodes => board.Nodes.Where(n => selection.Contains(n.Id)).ToList();

    #region 復原

    const int UndoLimit = 100; // 每一步都是整塊白板的內容，不設上限會一直吃記憶體
    readonly Stack<string> undo = [], redo = [];
    string saved = "";

    string Capture() => JsonSerializer.Serialize(new Snapshot(board.Nodes, board.Edges));

    void ResetHistory()
    {
        undo.Clear();
        redo.Clear();
        transfers.Clear();
        saved = Capture();
    }

    // 白板的每次修改都經過這裡：內容真的有變才記一步。
    // shortcut: 只還原白板上的節點與連線，連動任務的標題、狀態和已刪除的任務不會跟著還原。
    void SaveBoard()
    {
        if (board.Unread) { SetStatus(UnreadText); return; }
        var now = Capture();
        if (now != saved)
        {
            undo.Push(saved);
            DropOldest(undo, UndoLimit);
            redo.Clear();
            saved = now;
        }
        BoardStore.SaveBoard(board);
    }

    internal static void DropOldest(Stack<string> steps, int limit)
    {
        if (steps.Count <= limit) return;
        var keep = steps.Take(limit).Reverse().ToList();
        steps.Clear();
        foreach (var step in keep) steps.Push(step);
    }

    void Travel(Stack<string> back, Stack<string> forth, string nothing)
    {
        if (back.Count == 0) { SetStatus(nothing); return; }
        if (!ReplayTransfers(saved, back.Peek())) { SetStatus("另一塊白板暫時讀不到，還沒有復原或重做，請稍後再試。"); return; }
        forth.Push(saved);
        saved = back.Pop();
        var state = JsonSerializer.Deserialize<Snapshot>(saved)!;
        board.Nodes = state.Nodes;
        board.Edges = state.Edges;
        selection.IntersectWith(board.Nodes.Select(n => n.Id));
        BoardStore.SaveBoard(board);
        RenderBoard();
    }

    #endregion

    #region 快速鍵

    void OnBoardKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.Space && mods == ModifierKeys.None && viewport.IsKeyboardFocused)
        {
            spacePressed = true;
            viewport.Cursor = Cursors.Hand;
            e.Handled = true;
            return;
        }
        Action? act = (mods, key) switch
        {
            (ModifierKeys.Control, Key.A) => SelectAll,
            (ModifierKeys.Control, Key.C) => () => CopySelection(cut: false),
            (ModifierKeys.Control, Key.X) => () => CopySelection(cut: true),
            (ModifierKeys.Control, Key.V) => () => { if (viewport.IsMouseOver) PasteFromClipboardAt(ScreenToCanvas(Mouse.GetPosition(viewport))); else PasteFromClipboard(); },
            (ModifierKeys.Control, Key.D) => DuplicateSelection,
            (ModifierKeys.Control, Key.G) => CreateGroupFromSelectionOrCenter,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.G) => UngroupSelected,
            (ModifierKeys.Control, Key.B) => PackSelectionIntoSubBoard,
            (ModifierKeys.Control, Key.Z) => () => Travel(undo, redo, "沒有可以復原的動作。"),
            (ModifierKeys.Control, Key.Y) or (ModifierKeys.Control | ModifierKeys.Shift, Key.Z) => () => Travel(redo, undo, "沒有可以重做的動作。"),
            (ModifierKeys.Control, Key.D0 or Key.NumPad0) => ResetViewport,
            (ModifierKeys.Control, Key.D9 or Key.NumPad9) => FitView,
            (ModifierKeys.Control, Key.OemPlus or Key.Add) => () => ZoomByStep(1.25),
            (ModifierKeys.Control, Key.OemMinus or Key.Subtract) => () => ZoomByStep(1 / 1.25),
            (ModifierKeys.None, Key.Delete) => DeleteSelection,
            (ModifierKeys.None, Key.F2) => () => { if (SelectedNodes is [var only]) EditNode(only); },
            (ModifierKeys.None, Key.Escape) => () => { DismissQuickCreateCard(); selection.Clear(); UpdateSelectionAndAnchors(); RenderEdges(); },
            (ModifierKeys.None or ModifierKeys.Shift, Key.Left or Key.Right or Key.Up or Key.Down) when selection.Count > 0 => () =>
                Nudge(key, mods == ModifierKeys.Shift ? 40 : 8),
            (ModifierKeys.Alt, Key.A) => () => AlignSelection(AlignMode.Left),
            (ModifierKeys.Alt, Key.H) => () => AlignSelection(AlignMode.CenterX),
            (ModifierKeys.Alt, Key.D) => () => AlignSelection(AlignMode.Right),
            (ModifierKeys.Alt, Key.W) => () => AlignSelection(AlignMode.Top),
            (ModifierKeys.Alt, Key.V) => () => AlignSelection(AlignMode.CenterY),
            (ModifierKeys.Alt, Key.S) => () => AlignSelection(AlignMode.Bottom),
            (ModifierKeys.Alt | ModifierKeys.Shift, Key.H) => () => AlignSelection(AlignMode.SpreadX),
            (ModifierKeys.Alt | ModifierKeys.Shift, Key.V) => () => AlignSelection(AlignMode.SpreadY),
            _ => null,
        };
        if (act == null) return;
        e.Handled = true;
        if (Mouse.LeftButton == MouseButtonState.Pressed) return; // 拖到一半不改內容
        act();
    }

    void ShowKeyHelp()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < KeyHelp.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(27) });
            var keys = new TextBlock { Text = KeyHelp[i].Keys, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Accent") };
            var what = new TextBlock { Text = KeyHelp[i].What, Foreground = Ui.Res("Text") };
            Grid.SetRow(keys, i);
            Grid.SetRow(what, i);
            Grid.SetColumn(what, 1);
            grid.Children.Add(keys);
            grid.Children.Add(what);
        }
        Dialogs.Show(Window.GetWindow(this), "白板快速鍵", grid, "知道了", width: 380, cancel: false);
    }

    #endregion

    #region 對齊、移動、刪除

    // 節點位置改變後只搬動畫面上的卡片與連線，不整塊重畫。
    void PlaceNodes(IEnumerable<BoardNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (!nodeVisuals.TryGetValue(node.Id, out var card)) continue;
            Canvas.SetLeft(card, node.X);
            Canvas.SetTop(card, node.Y);
            RepositionAnchorGroup(node);
        }
        RenderEdges();
        RefreshMap();
    }

    void SelectAll()
    {
        selection.UnionWith(board.Nodes.Select(n => n.Id));
        UpdateSelectionAndAnchors();
        RenderEdges();
    }

    void ToggleSelected(string id)
    {
        if (!selection.Remove(id)) selection.Add(id);
        UpdateSelectionAndAnchors();
        RenderEdges();
    }

    // 只對齊看得到的節點，不會被畫面外的東西吸走。
    List<Rect> VisibleOthers()
    {
        var moving = MovingNodes.Select(n => n.Id).ToHashSet();
        var view = new Rect(ScreenToCanvas(new Point(0, 0)), ScreenToCanvas(new Point(viewport.ActualWidth, viewport.ActualHeight)));
        return board.Nodes.Where(n => !moving.Contains(n.Id) && nodeVisuals.ContainsKey(n.Id)).Select(GetNodeDisplayRect).Where(view.IntersectsWith).ToList();
    }

    static readonly Brush GuideBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xB8, 0x6B));

    Vector SnapDrag(Rect box, List<Rect> others, double zoom)
    {
        var (by, lines) = BoardLayout.Snap(box, others, 7 / zoom); // 不論縮放，吸附距離在螢幕上都是 7px
        previewLayer.Children.Clear();
        foreach (var (from, to) in lines)
            previewLayer.Children.Add(new Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y, Stroke = GuideBrush, StrokeThickness = 1.4 / zoom });
        return by;
    }

    // 群組當成一整塊來對齊，裡面的節點跟著平移。
    void AlignSelection(AlignMode mode)
    {
        var units = SelectedNodes.Where(n => n.GroupId == null || !selection.Contains(n.GroupId)).ToList();
        var need = mode >= AlignMode.SpreadX ? 3 : 2;
        if (units.Count < need) { SetStatus($"先選取至少 {need} 個節點，再對齊。"); return; }
        var boxes = units.Select(GetNodeDisplayRect).Select(r => new BoardNode { X = r.X, Y = r.Y, Width = r.Width, Height = r.Height }).ToList();
        BoardLayout.Align(boxes, mode);
        for (var i = 0; i < units.Count; i++)
        {
            var (dx, dy) = (boxes[i].X - units[i].X, boxes[i].Y - units[i].Y);
            foreach (var n in IsGroup(units[i]) ? [units[i], .. GetGroupMembers(units[i].Id)] : new List<BoardNode> { units[i] })
            {
                n.X += dx;
                n.Y += dy;
            }
        }
        PlaceNodes(MovingNodes);
        SaveBoard();
    }

    void Nudge(Key key, double step)
    {
        var nodes = MovingNodes;
        foreach (var n in nodes)
        {
            n.X += key == Key.Left ? -step : key == Key.Right ? step : 0;
            n.Y += key == Key.Up ? -step : key == Key.Down ? step : 0;
        }
        PlaceNodes(nodes);
        SaveBoard();
    }

    void DeleteSelection()
    {
        if (selection.Count == 0) return;
        var count = selection.Count;
        RemoveSelected();
        SetStatus($"已移除 {count} 個節點，按 Ctrl+Z 可以復原。");
    }

    void RemoveSelected()
    {
        var removedGroupIds = board.Nodes.Where(n => IsGroup(n) && selection.Contains(n.Id)).Select(n => n.Id).ToHashSet();
        if (removedGroupIds.Count > 0)
        {
            foreach (var n in board.Nodes.Where(n => n.GroupId != null && removedGroupIds.Contains(n.GroupId)))
                n.GroupId = null;
        }
        board.Nodes.RemoveAll(n => selection.Contains(n.Id));
        board.Edges.RemoveAll(e => selection.Contains(e.FromId) || selection.Contains(e.ToId));
        selection.Clear();
        SaveBoard();
        RenderBoard();
    }

    #endregion

    #region 複製與貼上

    static readonly HashSet<string> movedCuts = [];

    static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    NodeClip TakeClip(string? cutId)
    {
        var nodes = MovingNodes;
        var ids = nodes.Select(n => n.Id).ToHashSet();
        return Copy(new NodeClip(cutId, nodes, board.Edges.Where(e => ids.Contains(e.FromId) && ids.Contains(e.ToId)).ToList()));
    }

    void CopySelection(bool cut)
    {
        if (selection.Count == 0) { SetStatus("先選取節點。"); return; }
        var clip = TakeClip(cut ? Guid.NewGuid().ToString("N") : null);
        var data = new DataObject();
        data.SetData(ClipFormat, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(clip))); // 自訂格式只有位元組流能可靠存取
        data.SetText(string.Join(Environment.NewLine, clip.Nodes.Select(n => n.Title)));
        try { Clipboard.SetDataObject(data, true); }
        catch (ExternalException) { SetStatus("剪貼簿正被其他程式使用，再試一次。"); return; }
        if (cut)
        {
            selection.UnionWith(clip.Nodes.Select(n => n.Id)); // 剪下群組時連裡面的節點一起
            RemoveSelected();
        }
        SetStatus(cut ? $"已剪下 {clip.Nodes.Count} 個節點。" : $"已複製 {clip.Nodes.Count} 個節點。");
    }

    void DuplicateSelection()
    {
        if (selection.Count == 0) { SetStatus("先選取節點。"); return; }
        InsertClip(TakeClip(null), 28, 28);
    }

    bool PasteNodes(Point center)
    {
        if (!Clipboard.ContainsData(ClipFormat) || Clipboard.GetData(ClipFormat) is not MemoryStream bytes) return false;
        NodeClip? clip;
        try { clip = JsonSerializer.Deserialize<NodeClip>(System.Text.Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\0')); }
        catch (JsonException) { return false; }
        if (clip is not { Nodes.Count: > 0 }) return false;
        var n = clip.Nodes;
        InsertClip(clip,
            center.X - (n.Min(x => x.X) + n.Max(x => x.X + x.Width)) / 2,
            center.Y - (n.Min(x => x.Y) + n.Max(x => x.Y + x.Height)) / 2);
        return true;
    }

    void InsertClip(NodeClip clip, double dx, double dy)
    {
        AddClip(clip, dx, dy);
        SaveBoard();
        RenderBoard();
        SetStatus($"已貼上 {clip.Nodes.Count} 個節點。");
    }

    // 副本疊在原位並改選副本，接著由拖曳帶走；不整塊重畫，滑鼠正抓著的那張卡才不會消失。
    void CloneSelectionInPlace()
    {
        var clip = TakeClip(null);
        AddClip(clip, 0, 0);
        var map = board.Nodes.ToDictionary(n => n.Id);
        foreach (var node in clip.Nodes.Where(n => !IsHiddenByCollapsedGroup(n, map))) AddNodeVisual(node);
        UpdateSelectionAndAnchors();
    }

    void AddClip(NodeClip clip, double dx, double dy)
    {
        // 剪下後第一次貼上是搬移，保留任務連動與子白板；其他情況都是獨立的新節點
        var move = clip.CutId != null && clip.Nodes.All(n => board.Nodes.All(b => b.Id != n.Id)) && movedCuts.Add(clip.CutId);
        var ids = new Dictionary<string, string>();
        var groups = clip.Nodes.Where(IsGroup).Select(n => n.Id).ToHashSet();
        foreach (var node in clip.Nodes)
        {
            if (!move)
            {
                var task = Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId);
                if (task != null) (node.Title, node.Done) = (task.Title, task.IsDone);
                ids[node.Id] = node.Id = Guid.NewGuid().ToString("N");
                node.LinkedTaskId = node.ChildBoardId = null;
            }
            else if (node.ChildBoardId != null)
            {
                var child = BoardStore.LoadBoard(node.ChildBoardId, node.Title);
                child.ParentBoardId = board.Id;
                BoardStore.SaveBoard(child);
            }
            node.X += dx;
            node.Y += dy;
        }
        // 群組有一起複製的，改跟新的群組；其餘看落點在哪個群組裡
        foreach (var node in clip.Nodes.Where(n => n.GroupId != null))
            node.GroupId = groups.Contains(node.GroupId!) ? ids.GetValueOrDefault(node.GroupId!, node.GroupId!) : null;
        foreach (var edge in clip.Edges)
        {
            edge.Id = Guid.NewGuid().ToString("N");
            edge.FromId = ids.GetValueOrDefault(edge.FromId, edge.FromId);
            edge.ToId = ids.GetValueOrDefault(edge.ToId, edge.ToId);
        }
        board.Nodes.AddRange(clip.Nodes);
        board.Edges.AddRange(clip.Edges);
        AssignGroupsOnDrop(clip.Nodes);
        selection.Clear();
        selection.UnionWith(clip.Nodes.Select(n => n.Id));
    }

    #endregion

    #region 框選與選取列

    Point? marqueeStart;
    readonly Rectangle marquee = new() { StrokeThickness = 1, RadiusX = 4, RadiusY = 4, IsHitTestVisible = false };
    HashSet<string> marqueeBase = [];

    void BeginMarquee(Point at)
    {
        marqueeStart = at;
        marquee.Stroke = Ui.Res("Accent");
        marquee.Fill = Ui.Res("Accent").Clone();
        marquee.Fill.Opacity = 0.15;
        marqueeBase = (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0 ? [.. selection] : [];
        selection.Clear();
        selection.UnionWith(marqueeBase);
        UpdateSelectionAndAnchors();
        RenderEdges();
        viewport.CaptureMouse();
    }

    void MoveMarquee(Point at)
    {
        if (marqueeStart is not Point start) return;
        var box = new Rect(start, at);
        if (marquee.Parent == null) overlayCanvas.Children.Add(marquee);
        Canvas.SetLeft(marquee, box.X);
        Canvas.SetTop(marquee, box.Y);
        marquee.Width = box.Width;
        marquee.Height = box.Height;
        var area = new Rect(ScreenToCanvas(box.TopLeft), ScreenToCanvas(box.BottomRight));
        var next = board.Nodes
            .Where(n => !IsGroup(n) && !IsHiddenByCollapsedGroup(n, board.Nodes.ToDictionary(x => x.Id)))
            .Where(n => area.IntersectsWith(new Rect(n.X, n.Y, n.Width, n.Height)))
            .Select(n => n.Id)
            .Concat(marqueeBase)
            .ToHashSet();
        if (next.SetEquals(selection)) return;
        selection.Clear();
        selection.UnionWith(next);
        UpdateSelectionAndAnchors();
    }

    void EndMarquee()
    {
        if (marqueeStart == null) return;
        marqueeStart = null;
        overlayCanvas.Children.Remove(marquee);
        if (viewport.IsMouseCaptured) viewport.ReleaseMouseCapture();
        RenderEdges();
    }

    Border BuildSelectionBar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { selectionText, Ui.Separator() } };
        Button Tool(string shape, string tip, Action act)
        {
            var button = Ui.Btn(null, null, act, "WsGhost", tip);
            var icon = new Path { Data = Geometry.Parse(shape), StrokeThickness = 1.4, Width = 16, Height = 16 };
            icon.SetResourceReference(Shape.StrokeProperty, "Subtle");
            button.Content = icon;
            row.Children.Add(button);
            return button;
        }
        Tool("M2,1 V15 M5,3.5 H14 V6.5 H5 Z M5,9.5 H10 V12.5 H5 Z", "靠左對齊（Alt+A）", () => AlignSelection(AlignMode.Left));
        Tool("M8,1 V3.5 M3,3.5 H13 V6.5 H3 Z M8,6.5 V9.5 M5,9.5 H11 V12.5 H5 Z M8,12.5 V15", "水平置中（Alt+H）", () => AlignSelection(AlignMode.CenterX));
        Tool("M14,1 V15 M2,3.5 H11 V6.5 H2 Z M6,9.5 H11 V12.5 H6 Z", "靠右對齊（Alt+D）", () => AlignSelection(AlignMode.Right));
        Tool("M1,2 H15 M3.5,5 V14 H6.5 V5 Z M9.5,5 V10 H12.5 V5 Z", "靠上對齊（Alt+W）", () => AlignSelection(AlignMode.Top));
        Tool("M1,8 H3.5 M3.5,3 V13 H6.5 V3 Z M6.5,8 H9.5 M9.5,5 V11 H12.5 V5 Z M12.5,8 H15", "垂直置中（Alt+V）", () => AlignSelection(AlignMode.CenterY));
        Tool("M1,14 H15 M3.5,2 V11 H6.5 V2 Z M9.5,6 V11 H12.5 V6 Z", "靠下對齊（Alt+S）", () => AlignSelection(AlignMode.Bottom));
        spreadButtons.Add(Tool("M1.5,2 V14 M14.5,2 V14 M6,4 H10 V12 H6 Z", "水平均分（Alt+Shift+H）", () => AlignSelection(AlignMode.SpreadX)));
        spreadButtons.Add(Tool("M2,1.5 H14 M2,14.5 H14 M4,6 V10 H12 V6 Z", "垂直均分（Alt+Shift+V）", () => AlignSelection(AlignMode.SpreadY)));
        row.Children.Add(Ui.Separator());
        row.Children.Add(Ui.Btn("成組", "\uE8B7", CreateGroupFromSelectionOrCenter, "WsGhost", "把選取的節點框成群組（Ctrl+G）"));
        row.Children.Add(Ui.Btn("子白板", "\uE8A7", PackSelectionIntoSubBoard, "WsGhost", "把選取的節點收進新的子白板（Ctrl+B）"));
        row.Children.Add(Ui.Btn(null, "\uE8C8", DuplicateSelection, "WsGhost", "建立副本（Ctrl+D）"));
        row.Children.Add(Ui.Btn(null, "\uE74D", DeleteSelection, "WsGhost", "刪除（Delete）"));

        selectionBar = Ui.Float(row, 20, 4);
        selectionBar.HorizontalAlignment = HorizontalAlignment.Center;
        selectionBar.VerticalAlignment = VerticalAlignment.Bottom;
        selectionBar.Margin = new Thickness(0, 0, 0, 72);
        selectionBar.Visibility = Visibility.Collapsed;
        return selectionBar;
    }

    void UpdateSelectionBar()
    {
        var show = selection.Count > 1;
        selectionText.Text = $"已選 {selection.Count} 個";
        foreach (var button in spreadButtons) button.Visibility = selection.Count > 2 ? Visibility.Visible : Visibility.Collapsed;
        if (show == (selectionBar.Visibility == Visibility.Visible)) return;
        selectionBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) Motion.Slide(selectionBar, 0, 12, 160);
    }

    #endregion

    #region 從看板開啟任務

    public void OpenTask(TodoTask task)
    {
        if (board.Nodes.All(n => n.LinkedTaskId != task.Id))
        {
            string? target;
            if (BoardStore.TaskBoards().TryGetValue(task.Id, out var found)) target = found.BoardId;
            else if ((target = ChooseBoardFor(task)) == null) return;
            ShowBoard(target);
            if (board.Id != target) return; // 讀不到那塊白板，別把任務放錯地方
        }
        // 視窗可能才剛開，等排好版才知道畫面中央在哪
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => AddOrFocusTaskNode(task));
    }

    // 搜尋結果：打開那塊白板，有節點就移過去。
    public void ShowNode(string boardId, string? nodeId)
    {
        ShowBoard(boardId);
        if (board.Id != boardId || nodeId == null) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (board.Nodes.FirstOrDefault(n => n.Id == nodeId) is { } node) FocusNode(node);
        });
    }

    string? ChooseBoardFor(TodoTask task)
    {
        var boards = TabBoards();
        var chosen = navStack[0].BoardId;
        var choices = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        void Draw()
        {
            choices.Children.Clear();
            foreach (var (id, name) in boards.Select(b => (b.Id, b.Name)).Append(("", "開一塊新白板")))
            {
                var pill = Ui.Btn(name, null, () => { chosen = id; Draw(); }, id == chosen ? "WsActive" : "WsPill");
                pill.Margin = new Thickness(0, 0, 6, 6);
                choices.Children.Add(pill);
            }
        }
        Draw();
        var body = new StackPanel { Children = { Dialogs.Text($"「{task.Title}」要放到哪一塊？"), choices } };
        if (!Dialogs.Show(Window.GetWindow(this), "這個任務還沒有白板", body, "放上白板", width: 380)) return null;
        if (chosen.Length > 0) return chosen;
        var created = new BoardData { Name = task.Title };
        BoardStore.SaveBoard(created);
        return created.Id;
    }

    void ShowBoard(string id)
    {
        if (id == board.Id) return;
        DismissQuickCreateCard();
        FlushSave();
        var path = BoardStore.PathTo(id);
        if (path.Count == 0) return;
        if (LoadReadable(id, path[^1].Name) is not { } next) return;
        board = next;
        navStack.Clear();
        navStack.AddRange(path);
        Settings.Current.LastBoardId = path[0].BoardId;
        Settings.Current.Save();
        selection.Clear();
        hoveredNodeId = null;
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        RenderBoard();
    }

    #endregion
}

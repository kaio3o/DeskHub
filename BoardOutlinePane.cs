using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskHub;

// 大綱文字框的按鍵，只算要改哪一段，不碰畫面
static partial class OutlineKeys
{
    [GeneratedRegex(@"^(\s*)([-*]\s+)?(\[[ xX]\]\s*)?")] private static partial Regex Lead();
    [GeneratedRegex(@"^[ \t]*[-*]?[ \t]*(\[[ xX]?\])?[ \t]*(?=\r?$)", RegexOptions.Multiline)] private static partial Regex Unfinished();

    // 換行後還沒打字的「- 」不算寫錯；留著空行，錯誤訊息的行號才對得上。
    public static string Ready(string text) => Unfinished().Replace(text, "");

    // Enter：接下一個項目；項目還是空的就改成結束這一層。
    public static (int Start, int Length, string Text) Enter(string text, int start, int length)
    {
        var from = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var to = text.IndexOf('\n', start) is var end && end < 0 ? text.Length : end;
        var line = text[from..to].TrimEnd('\r');
        var lead = Lead().Match(line);
        if (start - from < lead.Length || lead.Length == 0) return (start, length, "\r\n");
        if (length == 0 && lead.Length == line.Length)
            return (from, line.Length, lead.Groups[1].Length >= 2 ? line[2..] : ""); // 往外退一層，已經在最外層就清掉
        return (start, length, "\r\n" + lead.Groups[1].Value + (lead.Groups[2].Success ? "- " : "") + (lead.Groups[3].Success ? "[ ] " : ""));
    }

    // Tab：選到的每一行一起縮排或往外退。
    public static (int Start, int Length, string Text) Indent(string text, int start, int length, bool back)
    {
        var from = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var last = length > 0 && text[start + length - 1] == '\n' ? start + length - 1 : start + length; // 只選到行尾的換行，不算下一行
        var to = text.IndexOf('\n', last) is var end && end < 0 ? text.Length : end;
        var lines = text[from..to].Split('\n').Select(l => !back ? (l.Trim().Length == 0 && length > 0 ? l : "  " + l) : l.StartsWith('\t') ? l[1..] : l[Math.Min(2, l.TakeWhile(c => c == ' ').Count())..]);
        return (from, to - from, string.Join('\n', lines));
    }

    // 文字從外面換掉後，游標留在同一個字旁邊。
    public static int Follow(string old, string now, int caret)
    {
        var (head, tail, most) = (0, 0, Math.Min(old.Length, now.Length));
        while (head < most && old[head] == now[head]) head++;
        while (tail < most - head && old[^(tail + 1)] == now[^(tail + 1)]) tail++;
        return caret <= head ? caret : caret >= old.Length - tail ? caret + now.Length - old.Length : Math.Min(caret, now.Length - tail);
    }
}

// 白板左側的大綱：邊打字邊更新右邊的圖，在圖上改也會寫回來
sealed partial class CanvasBoardView
{
    readonly TextBox outlineBox = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontSize = 13.5, FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft JhengHei UI"),
        Background = Brushes.Transparent, BorderThickness = default, Padding = new Thickness(4), VerticalContentAlignment = VerticalAlignment.Top,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    readonly TextBlock outlineProblem = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 0), Visibility = Visibility.Collapsed };
    readonly DispatcherTimer outlineTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly ColumnDefinition outlineColumn = new() { Width = new GridLength(0), MaxWidth = 640 };
    Button outlineButton = null!;
    Border outlinePane = null!;
    GridSplitter outlineSplitter = null!;
    double outlineWidth = 340;
    string outlineBoard = "", outlineState = ""; // 文字框對應的白板，和當時白板寫成文字的樣子
    List<BoardNode> outlineLost = [];
    bool outlinePending, outlineLoading, outlineComposing;
    bool outlineTyping; // 連續打字只記成白板的一步復原

    bool OutlineOpen => outlinePane.Visibility == Visibility.Visible;

    // 大綱和畫布並排
    Grid WithOutline(Grid stage)
    {
        var title = new TextBlock { Text = "大綱", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var close = Ui.Btn(null, "\uE711", ToggleOutline, "WsGhost", "關閉大綱");
        DockPanel.SetDock(close, Dock.Right);
        var header = new DockPanel { LastChildFill = false, Margin = new Thickness(4, 0, 0, 8), Children = { close, title } };
        var hint = new TextBlock { Text = "縮排是上下層，[ ] 是任務，## 是群組，甲 -> 乙 : 說明 是連線", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        outlineProblem.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        AutomationProperties.SetName(outlineBox, "白板大綱");
        AutomationProperties.SetLiveSetting(outlineProblem, AutomationLiveSetting.Polite);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(hint, Dock.Bottom);
        DockPanel.SetDock(outlineProblem, Dock.Bottom);
        outlinePane = new Border { Padding = new Thickness(14, 10, 8, 14), BorderThickness = new Thickness(0, 0, 1, 0), Visibility = Visibility.Collapsed, Child = new DockPanel { Children = { header, hint, outlineProblem, outlineBox } } };
        outlinePane.SetResourceReference(Border.BackgroundProperty, "WsRail");
        outlinePane.SetResourceReference(Border.BorderBrushProperty, "Divider");
        outlineSplitter = new GridSplitter { Width = 6, HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndCurrent, Visibility = Visibility.Collapsed, Focusable = false };

        Grid.SetColumn(stage, 1);
        Grid.SetColumn(outlineSplitter, 1);
        var root = new Grid { ColumnDefinitions = { outlineColumn, new ColumnDefinition { MinWidth = 320 } }, Children = { outlinePane, stage, outlineSplitter } };

        outlineBox.TextChanged += (_, _) => { if (!outlineLoading) { outlinePending = true; outlineTimer.Stop(); outlineTimer.Start(); } };
        outlineBox.PreviewKeyDown += OutlineKey;
        TextCompositionManager.AddPreviewTextInputStartHandler(outlineBox, (_, _) => outlineComposing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(outlineBox, (_, e) => outlineComposing = e.TextComposition.CompositionText.Length > 0);
        TextCompositionManager.AddPreviewTextInputHandler(outlineBox, (_, _) => outlineComposing = false);
        outlineTimer.Tick += (_, _) =>
        {
            if (!outlineComposing && Mouse.Captured == null && Mouse.LeftButton != MouseButtonState.Pressed && !ComponentDispatcher.IsThreadModal) ApplyOutline();
        };
        outlineBox.LostKeyboardFocus += (_, _) =>
        {
            outlineComposing = false;
            if (Mouse.LeftButton != MouseButtonState.Pressed) ApplyOutline();
            outlineTyping = false;
        };
        // 在畫布上動手之前先把打好的字套用，不然畫布的修改會被舊文字蓋掉。
        outlinePane.MouseLeave += (_, _) => { if (!outlineComposing && Mouse.LeftButton != MouseButtonState.Pressed) ApplyOutline(); };
        stage.PreviewMouseDown += (_, e) =>
        {
            if (!outlinePending) return;
            viewport.Focus();
            ApplyOutline();
            e.Handled = true; // 卡片剛重畫過，這一下點到的是已經不在的舊卡片
        };
        return root;
    }

    void ToggleOutline()
    {
        var open = !OutlineOpen;
        if (!open)
        {
            ApplyOutline();
            outlineWidth = outlineColumn.ActualWidth;
            outlineBoard = ""; // 下次打開重新讀
        }
        outlinePane.Visibility = outlineSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        outlineColumn.MinWidth = open ? 220 : 0;
        outlineColumn.Width = new GridLength(open ? outlineWidth : 0);
        outlineButton.Style = Ui.Style(open ? "WsActive" : "WsGhost");
        if (!open) { viewport.Focus(); return; }
        RefreshOutline();
        outlineBox.Focus();
    }

    string OutlineOf() => BoardOutline.Write(board, Hub.Tasks);

    // 白板改了就更新文字；文字自己造成的修改不會走到換字那一步，排版和游標都不動。
    void RefreshOutline()
    {
        if (!OutlineOpen) return;
        var state = OutlineOf();
        var same = outlineBoard == board.Id;
        if (same && state == outlineState) return;
        var text = BoardOutline.WithoutHelp(state).ReplaceLineEndings("\r\n");
        var unfinished = same && (outlinePending || outlineProblem.Visibility == Visibility.Visible);
        var caret = same ? OutlineKeys.Follow(outlineBox.Text, text, outlineBox.CaretIndex) : 0;
        outlineLoading = true;
        if (unfinished)
        {
            outlineBox.SelectAll();
            outlineBox.SelectedText = text; // 沒寫完的內容留在文字框的復原裡
            SetStatus("白板改了，大綱已跟著更新。剛才沒寫完的可以在大綱按 Ctrl+Z 找回。");
        }
        else
        {
            outlineBox.IsUndoEnabled = false; // 不讓 Ctrl+Z 退回別塊白板或舊的內容
            outlineBox.Text = text;
            outlineBox.IsUndoEnabled = true;
        }
        outlineBox.Select(caret, 0);
        outlineLoading = outlinePending = outlineTyping = false;
        outlineTimer.Stop();
        if (!same) outlineLost = [];
        (outlineBoard, outlineState) = (board.Id, state);
        ShowOutlineProblem(null);
    }

    void ApplyOutline()
    {
        outlineTimer.Stop();
        if (!outlinePending || !OutlineOpen || outlineBoard != board.Id) return;
        outlinePending = false;
        if (board.Unread) { ShowOutlineProblem(UnreadText); return; }
        var looks = Looks();
        var problem = BoardOutline.Apply(OutlineKeys.Ready(outlineBox.Text), board, Hub.Tasks, outlineLost);
        ShowOutlineProblem(problem);
        if (problem != null) return;
        var state = OutlineOf();
        if (state == outlineState) return;
        outlineState = state;
        DismissQuickCreateCard();
        selection.IntersectWith(board.Nodes.Select(n => n.Id));
        var (typing, before) = (outlineTyping, undo.Count > 0 ? undo.Peek() : null);
        SaveBoard();
        if (typing && undo.Count > 0 && !ReferenceEquals(undo.Peek(), before)) undo.Pop();
        outlineTyping = true;
        if (navStack.Count == 1 && navStack[0].Name != board.Name)
        {
            navStack[0] = (board.Id, board.Name);
            RenderBoardTabs();
        }
        RenderChanged(looks);
    }

    // 改文字會影響卡片外觀的只有這些；位置另外搬
    Dictionary<string, object> Looks()
    {
        var below = board.Edges.ToLookup(e => e.FromId);
        return board.Nodes.ToDictionary(n => n.Id, n => (object)(n.Kind, n.Title, n.Done, n.Height, n.GroupId, below[n.Id].Count()));
    }

    // 打字時只重畫有變的卡片，整塊重畫在大白板上會卡住打字。
    void RenderChanged(Dictionary<string, object> before)
    {
        var (now, map) = (Looks(), board.Nodes.ToDictionary(n => n.Id));
        bool Keep(string id) => map.TryGetValue(id, out var n) && !IsGroup(n) && !IsHiddenByCollapsedGroup(n, map) && before.TryGetValue(id, out var was) && was.Equals(now[id]);
        foreach (var id in nodeVisuals.Keys.Where(id => !Keep(id)).ToList())
        {
            var (card, anchors) = (nodeVisuals[id], anchorGroups[id]);
            groupLayer.Children.Remove(card);
            nodeLayer.Children.Remove(card);
            anchorLayer.Children.Remove(anchors);
            nodeVisuals.Remove(id);
            anchorGroups.Remove(id);
        }
        foreach (var node in board.Nodes.Where(n => !nodeVisuals.ContainsKey(n.Id) && !IsHiddenByCollapsedGroup(n, map))) AddNodeVisual(node);
        PlaceNodes(board.Nodes);
        UpdateSelectionAndAnchors();
        emptyHint.Visibility = board.Nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (backlogDrawer.Visibility == Visibility.Visible) RenderBacklogDrawer();
    }

    void ShowOutlineProblem(string? problem)
    {
        outlineProblem.Text = problem == null ? "" : problem + "（白板先保持原樣）";
        outlineProblem.Visibility = problem == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void OutlineKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.ImeProcessed) outlineComposing = false;
        var mods = Keyboard.Modifiers;
        (int Start, int Length, string Text) change;
        if (e.Key == Key.Escape && mods == ModifierKeys.None) { viewport.Focus(); e.Handled = true; return; }
        if (e.Key == Key.Enter && mods == ModifierKeys.None) change = OutlineKeys.Enter(outlineBox.Text, outlineBox.SelectionStart, outlineBox.SelectionLength);
        else if (e.Key == Key.Tab && (mods == ModifierKeys.None || mods == ModifierKeys.Shift)) change = OutlineKeys.Indent(outlineBox.Text, outlineBox.SelectionStart, outlineBox.SelectionLength, mods == ModifierKeys.Shift);
        else return;
        e.Handled = true;
        var (caret, picked, old) = (outlineBox.SelectionStart, outlineBox.SelectionLength, outlineBox.Text);
        outlineBox.Select(change.Start, change.Length);
        outlineBox.SelectedText = change.Text;
        if (e.Key == Key.Tab && picked > 0) outlineBox.Select(change.Start, change.Text.Length);
        else outlineBox.Select(e.Key == Key.Enter ? change.Start + change.Text.Length : Math.Max(change.Start, caret + outlineBox.Text.Length - old.Length), 0);
    }

    internal string TypeOutline(string? text) // 自我測試用
    {
        if (!OutlineOpen) ToggleOutline();
        if (text != null) { outlineBox.Text = text; ApplyOutline(); }
        return outlineBox.Text;
    }

    internal string? OutlineProblem => outlineProblem.Visibility == Visibility.Visible ? outlineProblem.Text : null;
    internal bool DrawnInFull() // 只重畫有變的，結果要和整塊重畫相同
    {
        static string Words(DependencyObject at) => (at is TextBlock t ? t.Text + "|" : "") + string.Concat(LogicalTreeHelper.GetChildren(at).OfType<DependencyObject>().Select(Words));
        string Drawn() => string.Join("\n", nodeVisuals.OrderBy(v => v.Key).Select(v => $"{v.Key} {Canvas.GetLeft(v.Value)} {Canvas.GetTop(v.Value)} {v.Value.Width} {v.Value.Height} {Words(v.Value)}"))
            + $" {groupLayer.Children.Count} {nodeLayer.Children.Count} {anchorLayer.Children.Count} {edgeLayer.Children.Count}";
        var part = Drawn();
        RenderBoard();
        return part == Drawn();
    }

    internal void UndoBoard() => Travel(undo, redo, "");
}

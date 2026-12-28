using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskHub;

// 工作站的 Ctrl+K：一次找任務、隨手記和所有白板（含子白板）的節點，選了就跳過去。
static class SearchPalette
{
    internal sealed record Hit(string Kind, string Title, string Body, string Where, Action Go);
    const int Shown = 40;

    public static void Open(WorkspaceWindow owner)
    {
        var all = Collect();
        var rows = new StackPanel();
        var scroll = new ScrollViewer { Content = rows, Height = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0) };
        var box = new TextBox { Tag = "搜尋任務、隨手記、白板" };
        System.Windows.Automation.AutomationProperties.SetName(box, "搜尋任務、隨手記、白板");
        List<Hit> hits = [];
        Hit? chosen = null;
        var at = 0;

        void Mark(int next)
        {
            if (hits.Count == 0) return;
            at = Math.Clamp(next, 0, hits.Count - 1);
            for (var i = 0; i < hits.Count; i++) ((Border)rows.Children[i]).Background = i == at ? Ui.Res("AccentSoft") : System.Windows.Media.Brushes.Transparent;
            ((Border)rows.Children[at]).BringIntoView();
        }
        void Render()
        {
            hits = [.. Find(all, box.Text).Take(Shown)];
            rows.Children.Clear();
            for (var i = 0; i < hits.Count; i++) rows.Children.Add(Row(i));
            if (hits.Count == 0) rows.Children.Add(Dialogs.Text(box.Text.Trim().Length > 0 ? "找不到符合的內容。" : "輸入文字開始搜尋；用空白隔開多個關鍵字。"));
            Mark(0);
        }
        Border Row(int i)
        {
            var hit = hits[i];
            var kind = Dialogs.Text(hit.Kind);
            kind.Width = 62;
            var where = Dialogs.Text(hit.Where);
            (where.TextWrapping, where.TextTrimming, where.MaxWidth, where.Margin) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis, 180, new Thickness(12, 0, 0, 0));
            DockPanel.SetDock(where, Dock.Right);
            var title = new TextBlock { Text = hit.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var row = new Border { Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 0), CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, Child = new DockPanel { Children = { kind, where, title } } };
            row.MouseLeftButtonUp += (_, _) => { chosen = hit; Window.GetWindow(row)?.Close(); };
            return row;
        }
        box.TextChanged += (_, _) => Render();
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Down or Key.Up)) return;
            Mark(at + (e.Key == Key.Down ? 1 : -1));
            e.Handled = true;
        };
        Render();
        if (Dialogs.Show(owner, "搜尋", new StackPanel { Children = { box, scroll } }, "前往", focus: box, width: 600) && hits.Count > 0) chosen = hits[at];
        chosen?.Go();
    }

    static List<Hit> Collect()
    {
        var all = new List<Hit>();
        foreach (var t in Hub.Tasks)
            all.Add(new("任務", t.Title, t.Note, t.IsDone ? "已完成" : t.InInbox ? "收件匣" : t.InBacklog ? "待辦池" : t.Column == 1 ? "進行中" : "待處理", () => WorkspaceWindow.EditTask(t)));
        foreach (var n in Hub.Notes)
        {
            var text = n.Content.ReplaceLineEndings(" ").Trim();
            all.Add(new("隨手記", n.Title.Length > 0 ? n.Title : text, n.Content, n.Archived ? "已封存" : "", () => WorkspaceWindow.ShowNote(n)));
        }
        foreach (var (board, name, _) in BoardStore.Reachable())
        {
            all.Add(new("白板", name, "", "", () => WorkspaceWindow.ShowBoardNode(board.Id, null)));
            foreach (var node in board.Nodes)
            {
                var task = Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId);
                var title = task?.Title ?? node.Title;
                var body = task?.Note ?? node.Content;
                all.Add(new(node.Kind == "group" ? "群組" : "白板卡片", title.Length > 0 ? title : body.ReplaceLineEndings(" "), $"{body}\n{node.Url}", name, () => WorkspaceWindow.ShowBoardNode(board.Id, node.Id)));
            }
        }
        return all;
    }

    // 每個關鍵字都要出現；標題符合的排前面，其餘維持原本順序。
    internal static IEnumerable<Hit> Find(List<Hit> all, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        return all.Where(h => HubTools.MatchesAll($"{h.Title}\n{h.Body}", query)).OrderBy(h => !HubTools.MatchesAll(h.Title, query));
    }
}

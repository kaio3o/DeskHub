using System.Windows;
using System.Windows.Controls;

namespace DeskHub;

// 封存的隨手記：搜尋、放回牆上或刪除。
static class NoteArchive
{
    public static void Open(Window? owner, string find = "")
    {
        var list = new StackPanel();
        var search = new TextBox { Text = find, Tag = "搜尋封存的隨手記", Margin = new Thickness(0, 0, 0, 10) };
        System.Windows.Automation.AutomationProperties.SetName(search, "搜尋封存的隨手記");
        search.TextChanged += (_, _) => Render();
        Render();
        Dialogs.Show(owner, "封存的隨手記", new StackPanel
        {
            Children = { search, new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } },
        }, "關閉", focus: search, width: 520, cancel: false);

        void Render()
        {
            list.Children.Clear();
            var query = search.Text.Trim();
            var hits = Hub.Notes.Where(n => n.Archived && $"{n.Title}\n{n.Content}".Contains(query, StringComparison.OrdinalIgnoreCase)).OrderByDescending(n => n.CreatedAt).ToList();
            foreach (var note in hits) list.Children.Add(Row(note));
            if (hits.Count == 0) list.Children.Add(Dialogs.Text(query.Length > 0 ? "找不到符合的隨手記。" : "沒有封存的隨手記。"));
        }

        UIElement Row(NoteItem note)
        {
            var text = $"{note.Title}\n{note.Content}".Trim();
            var row = new DockPanel { Margin = new Thickness(0, 5, 8, 5) };
            void Add(string label, string style, Action act)
            {
                var button = new Button { Content = label, Style = (Style)Application.Current.Resources[style], MinHeight = 28, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
                System.Windows.Automation.AutomationProperties.SetName(button, $"{label}「{text}」");
                button.Click += (_, _) => { act(); Render(); };
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
            }
            Add("刪除", "DangerButton", () =>
            {
                if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(Window.GetWindow(list), "刪除隨手記", "這則隨手記" + Trash.Hint)) return;
                if (Trash.PutNote(note)) Hub.Commit(ChangeSource.Notes, triggerSync: false);
            });
            Add("放回牆上", "PrimaryButton", () =>
            {
                note.Archived = false;
                Hub.Commit(ChangeSource.Notes, triggerSync: false);
            });
            row.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 60, ToolTip = text },
                    Dialogs.Text($"{note.CreatedAt:yyyy年M月d日}"),
                },
            });
            return row;
        }
    }
}

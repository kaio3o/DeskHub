using System.IO;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace DeskHub;

// 三種內容只會有一種；白板連同子白板一起放，第一塊是最上層。
sealed class TrashItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime DeletedAt { get; set; } = DateTime.Now;
    public TodoTask? Task { get; set; }
    public NoteItem? Note { get; set; }
    public List<BoardData>? Boards { get; set; }
    public bool Shelved { get; set; }

    [JsonIgnore]
    public string Kind => Task != null ? "任務" : Note != null ? "隨手記" : "白板";
    [JsonIgnore]
    public string Title => Task?.Title ?? (Note != null ? $"{Note.Title} {Note.Content}".ReplaceLineEndings(" ").Trim() : Boards?.FirstOrDefault()?.Name) ?? "";
}

// 回收桶：先存進 trash.json 才從原處拿掉，存不進去就不刪。
static class Trash
{
    public const int KeepDays = 30;
    public const string Hint = "會移到回收桶，30 天內可以還原。";

    public static bool Put(TrashItem item)
    {
        Hub.Trash.Add(item);
        try { Hub.SaveTrash(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Hub.Trash.Remove(item);
            Dialogs.Show(null, "沒有刪除", Dialogs.Text("回收桶存檔失敗，所以保留原本的內容：" + e.Message), "知道了", cancel: false);
            return false;
        }
    }

    // 呼叫端接著 Hub.Commit。
    public static bool PutTask(TodoTask task)
    {
        if (!Put(new TrashItem { Task = task })) return false;
        Hub.QueueGoogleDelete(task);
        Hub.Tasks.Remove(task);
        return true;
    }

    // 空白的隨手記直接丟掉。
    public static bool PutNote(NoteItem note)
    {
        if ((note.Title + note.Content).Trim().Length > 0 && !Put(new TrashItem { Note = note })) return false;
        Hub.Notes.Remove(note);
        return true;
    }

    // 回傳 false 代表沒有還原，項目還在回收桶裡。原處已經有同一筆時不覆蓋。
    public static bool Restore(TrashItem item)
    {
        if (item.Task is { } task && Hub.Tasks.All(t => t.Id != task.Id))
        {
            (task.GoogleEventId, task.GoogleCalendarId, task.GoogleSyncedAt, task.GoogleSyncedDue) = (null, null, null, null); // 刪除時已經排定移除舊行程，要重新建立
            Hub.Tasks.Add(task);
        }
        if (item.Note is { } note && Hub.Notes.All(n => n.Id != note.Id)) Hub.Notes.Add(note);
        if (item.Boards is { } boards && !BoardStore.Restore(boards, item.Shelved)) return false;
        Hub.Commit();
        if (Hub.Status.Length > 0) return false; // 還沒真的寫進檔案
        Purge([item]);
        return true;
    }

    // 回傳空字串代表已刪除；寫不進檔案就放回清單並回傳原因，畫面才不會和檔案不一致。
    public static string Purge(List<TrashItem> items)
    {
        if (items.Count == 0) return "";
        Hub.Trash.RemoveAll(items.Contains);
        try { Hub.SaveTrash(); return ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Hub.Trash.AddRange(items);
            return e.Message;
        }
    }

    public static void PurgeExpired() => Purge(Hub.Trash.Where(x => x.DeletedAt < DateTime.Now.AddDays(-KeepDays)).ToList());

    public static void Open(Window? owner)
    {
        var list = new StackPanel();
        var status = Dialogs.Text("");
        status.Margin = new Thickness(0, 10, 0, 0);
        var body = new StackPanel
        {
            Children =
            {
                Dialogs.Text($"刪除的任務、隨手記和白板會保留 {KeepDays} 天。", 10),
                new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                status,
            },
        };
        Render();
        Dialogs.Show(owner, "回收桶", body, "關閉", width: 480, cancel: false);

        void Render()
        {
            list.Children.Clear();
            foreach (var item in Hub.Trash.OrderByDescending(x => x.DeletedAt)) list.Children.Add(Row(item));
            if (Hub.Trash.Count == 0) { list.Children.Add(Dialogs.Text("回收桶是空的。")); return; }
            var empty = new Button { Content = "清空回收桶", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            empty.Click += (_, _) =>
            {
                if (!Dialogs.Confirm(Window.GetWindow(list), "清空回收桶？", $"{Hub.Trash.Count} 個項目會永久刪除，無法復原。", "永久刪除")) return;
                PurgeNow([.. Hub.Trash]);
            };
            list.Children.Add(empty);
        }

        void PurgeNow(List<TrashItem> items)
        {
            var error = Purge(items);
            status.Text = error.Length > 0 ? "沒有刪除：" + error : "";
            Render();
        }

        UIElement Row(TrashItem item)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 8, 4) };
            void Add(string text, string style, Action act)
            {
                var button = new Button { Content = text, Style = (Style)Application.Current.Resources[style], MinHeight = 28, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(6, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(button, $"{text}「{item.Title}」");
                button.Click += (_, _) => act();
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
            }
            Add("永久刪除", "DangerButton", () =>
            {
                if (!Dialogs.Confirm(Window.GetWindow(list), $"永久刪除這個{item.Kind}？", $"「{item.Title}」會永久刪除，無法復原。", "永久刪除")) return;
                PurgeNow([item]);
            });
            Add("還原", "PrimaryButton", () =>
            {
                status.Text = Restore(item) ? $"已還原「{item.Title}」。" : "沒有還原：檔案暫時無法讀寫，請稍後再試。";
                Render();
            });
            var left = Math.Max(0, KeepDays - (int)(DateTime.Now - item.DeletedAt).TotalDays);
            row.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Title },
                    Dialogs.Text($"{item.Kind} · {item.DeletedAt:M月d日 HH:mm} 刪除 · 剩 {left} 天"),
                },
            });
            return row;
        }
    }
}

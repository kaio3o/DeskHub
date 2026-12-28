using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DeskHub;

// 任務附件。檔案複製到 attachments\，TodoTask.Attachments 每筆存「GUID 檔名|原本的檔名」；| 不能用在檔名裡，不會混淆。
// 移除只拿掉這筆紀錄，檔案由白板的「清理附件」回收。
static class TaskFiles
{
    public static string NameOf(string entry) => entry.Split('|', 2) is [_, { Length: > 0 } name] ? name : entry;
    static string PathOf(string entry) => AttachmentStore.ResolvePath(entry.Split('|')[0]);

    // 回傳沒有加入的原因；空字串代表全部加入。
    public static string Import(List<string> entries, IEnumerable<string> files)
    {
        var failed = new List<string>();
        foreach (var file in files)
        {
            if (Directory.Exists(file)) { failed.Add($"{Path.GetFileName(file)} 是資料夾"); continue; }
            try
            {
                var (media, name) = AttachmentStore.ImportFile(file);
                entries.Add($"{media}|{name}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed.Add($"{Path.GetFileName(file)} 讀不到"); }
        }
        return failed.Count == 0 ? "" : "沒有加入：" + string.Join("、", failed);
    }

    static string Pick(Window? owner, List<string> entries)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "加入附件" };
        return dialog.ShowDialog(owner) == true ? Import(entries, dialog.FileNames) : "";
    }

    static void Open(Window? owner, string entry)
    {
        if (File.Exists(PathOf(entry))) Intake.Open(PathOf(entry));
        else Dialogs.Show(owner, "找不到這個附件", Dialogs.Text($"「{NameOf(entry)}」的檔案已經不在附件資料夾裡。"), "知道了", cancel: false);
    }

    public static void Add(Window? owner, TodoTask task, IEnumerable<string>? files = null)
    {
        var before = task.Attachments.Count;
        var problem = files == null ? Pick(owner, task.Attachments) : Import(task.Attachments, files);
        if (task.Attachments.Count > before) Hub.Commit(ChangeSource.Tasks, triggerSync: false);
        if (problem.Length > 0) Dialogs.Show(owner, "有附件沒有加入", Dialogs.Text(problem), "知道了", cancel: false);
    }

    // 任務右鍵選單的「附件」。
    public static void AddMenu(ContextMenu menu, TodoTask task, Func<Window?> owner, object? icon = null)
    {
        var root = new MenuItem { Header = task.Attachments.Count > 0 ? $"附件（{task.Attachments.Count}）" : "附件", Icon = icon };
        void Item(string text, Action act)
        {
            var item = new MenuItem { Header = new TextBlock { Text = text } }; // 直接給字串時，檔名裡的底線會被當成快速鍵
            item.Click += (_, _) => act();
            root.Items.Add(item);
        }
        foreach (var entry in task.Attachments) Item(NameOf(entry), () => Open(owner(), entry));
        if (root.Items.Count > 0) root.Items.Add(new Separator());
        Item("加入檔案…", () => Add(owner(), task));
        menu.Items.Add(root);
    }

    // 編輯視窗裡的附件區：直接改 entries，由呼叫端決定要不要存。
    public static UIElement Editor(List<string> entries)
    {
        var rows = new StackPanel();
        var problem = Dialogs.Text("");
        problem.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        var add = new Button { Content = "加入檔案…", MinHeight = 28, Padding = new Thickness(10, 2, 10, 2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        var root = new StackPanel { Margin = new Thickness(0, 14, 0, 0), Background = System.Windows.Media.Brushes.Transparent, AllowDrop = true, Children = { Dialogs.Text("附件（可以把檔案拖進來）", 4), new ScrollViewer { Content = rows, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, add, problem } };
        void Show(string why)
        {
            problem.Text = why;
            problem.Visibility = why.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            rows.Children.Clear();
            foreach (var entry in entries)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 8, 2) };
                Button Small(string text, string style, Action act)
                {
                    var button = new Button { Content = text, Style = (Style)Application.Current.Resources[style], MinHeight = 24, Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(6, 0, 0, 0) };
                    System.Windows.Automation.AutomationProperties.SetName(button, $"{text}「{NameOf(entry)}」");
                    button.Click += (_, _) => act();
                    DockPanel.SetDock(button, Dock.Right);
                    return button;
                }
                row.Children.Add(Small("移除", "DangerButton", () => { entries.Remove(entry); Show(""); }));
                row.Children.Add(Small("開啟", "PrimaryButton", () => Open(Window.GetWindow(root), entry)));
                row.Children.Add(new TextBlock { Text = NameOf(entry), ToolTip = NameOf(entry), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                rows.Children.Add(row);
            }
        }
        Show("");
        add.Click += (_, _) => Show(Pick(Window.GetWindow(root), entries));
        root.PreviewDragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        root.Drop += (_, e) => { e.Handled = true; if (e.Data.GetData(DataFormats.FileDrop) is string[] files) Show(Import(entries, files)); };
        return root;
    }
}

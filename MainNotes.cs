using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskHub;

// 桌面層的隨手記。
public partial class MainWindow
{
    #region 隨手記

    // Every note is one item. Pages are as many items as fit the card, so the page count follows the content.
    List<List<NoteItem>> notePages = [];
    string? editingNoteId;
    string editingOriginal = "";
    TextBox? noteEditor;

    static IEnumerable<NoteItem> NoteOrder => Hub.LiveNotes.OrderBy(n => n.CreatedAt);

    void NotesHostSized(object sender, SizeChangedEventArgs e) => RenderNotes();

    void PaginateNotes()
    {
        notePages = [];
        var width = NotesHost.ActualWidth;
        var height = NotesHost.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var page = new List<NoteItem>();
        double used = 0;
        foreach (var note in NoteOrder)
        {
            var row = BuildNoteRow(note, measureOnly: true);
            row.Measure(new Size(width, double.PositiveInfinity));
            var h = Math.Min(row.DesiredSize.Height, height);
            if (page.Count > 0 && used + h > height)
            {
                notePages.Add(page);
                page = [];
                used = 0;
            }
            page.Add(note);
            used += h;
        }
        if (page.Count > 0) notePages.Add(page);
    }

    void RenderNotes()
    {
        PaginateNotes();
        var count = Math.Max(1, notePages.Count);
        if (editingNoteId != null && notePages.FindIndex(p => p.Any(n => n.Id == editingNoteId)) is var editing and >= 0)
            notePage = editing;
        notePage = Math.Clamp(notePage, 0, count - 1);

        NoteLines.Children.Clear();
        if (notePages.Count > 0)
            foreach (var note in notePages[notePage])
                NoteLines.Children.Add(note.Id == editingNoteId ? BuildNoteEditor(note) : BuildNoteRow(note, measureOnly: false));
        NotesEmpty.Visibility = !Hub.LiveNotes.Any() ? Visibility.Visible : Visibility.Collapsed;

        PageDots.Children.Clear();
        if (count <= 8)
            for (var i = 0; i < count; i++)
            {
                var index = i;
                var dot = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Margin = new Thickness(0, 0, 5, 0),
                    Fill = Res(i == notePage ? "Accent" : "Faint"),
                    Cursor = Cursors.Hand,
                    ToolTip = $"第 {i + 1} 頁",
                };
                dot.MouseLeftButtonDown += (_, e) => { e.Handled = true; GoToNotePage(index); };
                PageDots.Children.Add(dot);
            }
        PageText.Text = $"{notePage + 1} / {count}";
    }

    void GoToNotePage(int index)
    {
        CloseNoteEditor(keep: true);
        var forward = index > notePage;
        notePage = index;
        RenderNotes();
        Motion.Slide(NoteLines, 0, forward ? 16 : -16);
    }

    void NotesWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        var next = notePage + (e.Delta < 0 ? 1 : -1);
        if (next < 0 || next >= notePages.Count) return;
        GoToNotePage(next);
    }

    void NotesHostClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        AddNote(null);
    }

    void NotesDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Intake.Accepts(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void NotesDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var notes = Intake.Read(e.Data);
        if (notes.Count == 0) return;
        CloseNoteEditor(keep: true);
        Hub.AddNotes(notes);
        notePage = int.MaxValue; // 新的在最後一頁
        Hub.Commit(ChangeSource.Notes, triggerSync: false);
        ShowHint($"已記下 {notes.Count} 則隨手記");
    }

    void NewNoteClick(object sender, RoutedEventArgs e) => AddNote(null);

    // A new, empty note in edit mode: at the end, or right after another one (Enter while editing).
    void AddNote(NoteItem? after)
    {
        CloseNoteEditor(keep: true);
        var created = DateTime.Now;
        if (after != null)
        {
            var next = NoteOrder.FirstOrDefault(n => n.CreatedAt > after.CreatedAt);
            created = next == null ? (after.CreatedAt > created ? after.CreatedAt.AddTicks(1) : created)
                : after.CreatedAt + (next.CreatedAt - after.CreatedAt) / 2;
        }
        var note = new NoteItem { CreatedAt = created };
        Hub.Notes.Add(note);
        editingNoteId = note.Id;
        editingOriginal = "";
        showNotes = true;
        ApplyTab();
        RenderNotes();
    }

    void BeginEditNote(NoteItem note)
    {
        CloseNoteEditor(keep: true);
        if (!Hub.Notes.Contains(note)) return;
        editingNoteId = note.Id;
        editingOriginal = note.Content;
        RenderNotes();
    }

    // Ends editing without re-rendering. An empty note is removed. Returns the note if it is still there.
    NoteItem? CloseNoteEditor(bool keep)
    {
        if (editingNoteId is not string id) return null;
        editingNoteId = null;
        noteEditor = null;
        var note = Hub.Notes.FirstOrDefault(n => n.Id == id);
        if (note == null) return null;
        note.Content = keep ? note.Content.Trim() : editingOriginal;
        if (note.Content.Length + note.Title.Length == 0)
        {
            Hub.Notes.Remove(note);
            note = null;
        }
        QueueNoteSave();
        return note;
    }

    FrameworkElement BuildNoteRow(NoteItem note, bool measureOnly)
    {
        var font = (FontFamily)Application.Current.Resources["AppFontFamily"];
        var text = new TextBlock { Text = $"{note.Title}\n{note.Content}".Trim(), FontFamily = font, FontSize = 14.5, TextWrapping = TextWrapping.Wrap, Foreground = Res("Text") };
        var bullet = new TextBlock { Text = "•", FontFamily = font, FontSize = 14.5, Margin = new Thickness(0, 0, 8, 0), Foreground = Res("Subtle") };
        var dock = new DockPanel();
        DockPanel.SetDock(bullet, Dock.Left);
        dock.Children.Add(bullet);
        dock.Children.Add(text);
        var grid = new Grid();
        grid.Children.Add(dock);
        var line = new Border { Child = grid, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6), Background = Brushes.Transparent };
        if (measureOnly) return line;

        // Overlaid, so showing it on hover never re-wraps the text.
        var convert = new Button
        {
            Style = (Style)Application.Current.Resources["PrimaryButton"],
            Padding = new Thickness(10, 1, 10, 2),
            MinHeight = 22,
            FontSize = 12.5,
            Content = "→ 轉任務",
            ToolTip = "把這則加進待辦池",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        grid.Children.Add(convert);
        line.Cursor = Cursors.IBeam;
        line.MouseEnter += (_, _) => { line.Background = Res("CardHover"); convert.Visibility = Visibility.Visible; };
        line.MouseLeave += (_, _) => { line.Background = Brushes.Transparent; convert.Visibility = Visibility.Collapsed; };
        line.MouseLeftButtonDown += (_, e) => { e.Handled = true; BeginEditNote(note); };
        convert.Click += (_, _) => ConvertNote(note);

        var menu = new ContextMenu();
        void Add(string header, Action act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        Intake.AddOpenItem(menu, new MenuItem(), () => note.Content);
        Add("編輯", () => BeginEditNote(note));
        Add("轉成任務（待辦池）", () => ConvertNote(note));
        Add("在下方插入一則", () => AddNote(note));
        menu.Items.Add(new Separator());
        Add("封存", () =>
        {
            note.Archived = true;
            Hub.Commit(ChangeSource.Notes, triggerSync: false);
            ShowHint("已封存，可以從工作站的隨手記頁找回來");
        });
        Add("刪除", () =>
        {
            if (Settings.Current.ConfirmDelete && !Dialogs.Confirm(this, "刪除隨手記", $"「{note.Content}」{Trash.Hint}")) return;
            if (!Trash.PutNote(note)) return;
            QueueNoteSave();
            RenderNotes();
        });
        line.ContextMenu = menu;
        return line;
    }

    FrameworkElement BuildNoteEditor(NoteItem note)
    {
        var box = new TextBox
        {
            Style = (Style)Application.Current.Resources["BareTextBox"],
            Text = note.Content,
            FontSize = 14.5,
            TextWrapping = TextWrapping.Wrap,
            Tag = "寫點什麼…（Enter 完成並新增下一則，Esc 取消）",
        };
        noteEditor = box;
        var bullet = new TextBlock { Text = "•", FontSize = 14.5, Margin = new Thickness(0, 0, 8, 0), Foreground = Res("Accent") };
        var dock = new DockPanel();
        DockPanel.SetDock(bullet, Dock.Left);
        dock.Children.Add(bullet);
        dock.Children.Add(box);
        var line = new Border
        {
            Child = dock,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 5, 7, 5),
            Background = Res("CardHover"),
            BorderBrush = Res("Accent"),
            BorderThickness = new Thickness(1),
        };
        line.MouseLeftButtonDown += (_, e) => e.Handled = true;

        box.Loaded += (_, _) =>
        {
            Activate();
            box.Focus();
            box.CaretIndex = box.Text.Length;
        };
        box.TextChanged += (_, _) =>
        {
            note.Content = box.Text;
            QueueNoteSave();
        };
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (CloseNoteEditor(keep: true) is NoteItem kept) AddNote(kept);
                else RenderNotes();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseNoteEditor(keep: false);
                RenderNotes();
            }
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (noteEditor != box) return; // closed on purpose already
            CloseNoteEditor(keep: true);
            Dispatcher.BeginInvoke(RenderNotes);
        };
        return line;
    }

    void ConvertNote(NoteItem note)
    {
        if (note.ToTask() is not TodoTask task) return;
        Hub.Tasks.Add(task);
        Hub.Notes.Remove(note);
        Hub.Commit(); // 任務和隨手記都變了，便利貼也要重畫
        RenderNotes();
        ShowHint($"已把「{task.Title}」加進待辦池");
    }

    void QueueNoteSave()
    {
        SaveState.Text = "儲存中…";
        noteSaveTimer.Stop();
        noteSaveTimer.Start();
    }

    #endregion
}

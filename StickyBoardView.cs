using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskHub;

// 隨手記紙條牆：低彩度的紙，平時只有文字，滑鼠移上去才浮現動作；與桌面層共用 notes.json
sealed class StickyBoardView : UserControl, IWorkspaceTabView
{
    const double MinW = 230, MinH = 170, MaxW = 540, MaxH = 480;
    const double MaxTilt = 1.5;
    static readonly double[] Tilts = [-1.1, 0.7, -0.4, 1.3, -0.8, 0.3];
    static readonly Color Ink = Color.FromRgb(0x2A, 0x26, 0x30);
    static readonly Color SoftInk = Color.FromRgb(0x57, 0x50, 0x60);
    static readonly (string Key, string Label, Color Paper)[] Papers =
    [
        ("lavender", "灰紫", Color.FromRgb(0xCD, 0xC6, 0xD8)),
        ("amber", "麥稈", Color.FromRgb(0xDD, 0xD3, 0xBA)),
        ("mint", "鼠尾草", Color.FromRgb(0xC3, 0xCD, 0xBF)),
        ("rose", "藕粉", Color.FromRgb(0xDC, 0xC8, 0xC4)),
        ("sky", "霧藍", Color.FromRgb(0xC0, 0xCB, 0xD4)),
    ];

    readonly Canvas wall = new() { Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    readonly Grid boardHost = new();
    readonly ScrollViewer scroll;
    readonly Button archiveBtn;
    readonly TextBlock countText = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    bool dirty = true;
    bool committing; // 自己改的不必整面重畫，否則正在編輯的紙條會被換掉
    int topZIndex = 1;
    readonly System.Windows.Threading.DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };

    public StickyBoardView()
    {
        var root = new DockPanel();
        var topBar = new DockPanel { Margin = new Thickness(20, 8, 20, 14), LastChildFill = false };
        countText.Foreground = Ui.Res("Subtle");
        topBar.Children.Add(countText);
        var addBtn = Ui.Btn("新增便利貼", "\uE710", AddSticky, "WsPrimary");
        DockPanel.SetDock(addBtn, Dock.Right);
        topBar.Children.Add(addBtn);
        var arrangeBtn = Ui.Btn("整齊排列", "\uE80A", ArrangeAll, "WsPill");
        arrangeBtn.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(arrangeBtn, Dock.Right);
        topBar.Children.Add(arrangeBtn);
        var readBtn = Ui.Btn("截圖轉文字", "\uE8D2", () => AddImageText(new Point(scroll!.HorizontalOffset + 60, scroll.VerticalOffset + 50)), "WsPill", "讀出剪貼簿圖片裡的文字；也可以直接在牆上按 Ctrl+V");
        readBtn.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(readBtn, Dock.Right);
        topBar.Children.Add(readBtn);
        archiveBtn = Ui.Btn("封存的", "\uE7B8", () => NoteArchive.Open(Window.GetWindow(this)), "WsPill", "搜尋或放回封存的隨手記");
        archiveBtn.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(archiveBtn, Dock.Right);
        topBar.Children.Add(archiveBtn);
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        boardHost.Background = CreateDotGridBrush();
        boardHost.Focusable = true;
        boardHost.FocusVisualStyle = null;
        boardHost.MouseLeftButtonDown += (_, _) => boardHost.Focus(); // 點牆面結束編輯，也才能在牆上貼上
        boardHost.KeyDown += (_, e) =>
        {
            if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control || !boardHost.IsKeyboardFocused) return;
            e.Handled = true;
            var at = new Point(scroll!.HorizontalOffset + 60, scroll.VerticalOffset + 50);
            try
            {
                if (Clipboard.GetDataObject() is not IDataObject data) return;
                if (!Intake.Accepts(data) && Clipboard.ContainsImage()) AddImageText(at);
                else AddIncoming(data, at);
            }
            catch (System.Runtime.InteropServices.ExternalException) { } // 剪貼簿正被其他程式使用
        };
        boardHost.AllowDrop = true;
        boardHost.DragOver += (_, e) =>
        {
            e.Effects = Intake.Accepts(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        boardHost.Drop += (_, e) =>
        {
            e.Handled = true;
            AddIncoming(e.Data, e.GetPosition(wall));
        };
        scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = wall,
        };
        Motion.SetSmoothWheel(scroll, true);
        boardHost.Children.Add(scroll);
        root.Children.Add(boardHost);

        Content = root;
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Hub.Save(); };
        EnsureSynced();
    }

    public static DrawingBrush CreateDotGridBrush() => ThemeManager.CreateDotGridBrush();

    public void ApplyTheme()
    {
        boardHost.Background = CreateDotGridBrush();
        countText.Foreground = Ui.Res("Subtle");
        MarkDirty();
        EnsureSynced();
    }

    public void MarkDirty() { if (!committing) dirty = true; }

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        Render();
    }

    void Commit(ChangeSource source = ChangeSource.Notes)
    {
        committing = true;
        try { Hub.Commit(source, triggerSync: source == ChangeSource.Tasks); }
        finally { committing = false; }
        ShowCount();
    }

    void ShowCount() => countText.Text = Hub.LiveNotes.Any() ? $"{Hub.LiveNotes.Count()} 張便利貼" : "還沒有便利貼，按右邊新增第一張，或把檔案、網址、文字拖進來。";

    async void AddImageText(Point at)
    {
        countText.Text = "正在讀圖片裡的文字…";
        var (note, message) = await ImageText.FromClipboardAsync();
        if (note != null) Place([note], at);
        countText.Text = message;
    }

    void AddIncoming(IDataObject data, Point at) => Place(Intake.Read(data), at);

    void Place(List<NoteItem> notes, Point at)
    {
        for (var i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            (n.X, n.Y, n.Width, n.Height) = (Math.Max(10, at.X + i * 34), Math.Max(10, at.Y + i * 28), 250, 200);
            (n.ColorTag, n.ZIndex) = (Papers[(Hub.Notes.Count + i) % Papers.Length].Key, ++topZIndex);
        }
        if (notes.Count == 0) return;
        Hub.AddNotes(notes);
        Commit();
        Render();
    }

    static double WidthOf(NoteItem n) => Math.Clamp(n.Width, MinW, MaxW);
    static double HeightOf(NoteItem n) => Math.Clamp(n.Height, MinH, MaxH);

    // 捲到這張紙條並開始編輯。
    internal void Show(NoteItem note)
    {
        var at = Hub.LiveNotes.ToList().IndexOf(note);
        if (at < 0) return;
        Render(); // 重畫後紙條的順序和 LiveNotes 一致
        UpdateLayout();
        scroll.ScrollToHorizontalOffset(note.X - 60);
        scroll.ScrollToVerticalOffset(note.Y - 60);
        ((TextBox)((Grid)wall.Children[at]).Tag).Focus();
    }

    void AddSticky()
    {
        var idx = Hub.Notes.Count;
        var note = new NoteItem
        {
            ColorTag = Papers[idx % Papers.Length].Key,
            X = scroll.HorizontalOffset + 44 + (idx % 4) * 34,
            Y = scroll.VerticalOffset + 40 + (idx % 4) * 28,
            Width = 250,
            Height = 200,
            Rotation = Tilts[idx % Tilts.Length],
            ZIndex = ++topZIndex,
        };
        Hub.Notes.Add(note);
        Commit();
        GrowWall(note);
        var card = BuildSticky(note);
        wall.Children.Add(card);
        Motion.Fade(card, 0, 1, 180);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => ((TextBox)card.Tag).Focus());
    }

    // 依序由左到右排，放不下就換列；每列高度看最高的那張。
    void ArrangeAll()
    {
        var limit = Math.Max(scroll.ActualWidth, 840) - 32;
        double x = 32, y = 30, rowHeight = 0;
        var notes = Hub.LiveNotes.ToList();
        for (var i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (x > 32 && x + WidthOf(n) > limit) { x = 32; y += rowHeight + 28; rowHeight = 0; }
            (n.X, n.Y, n.Rotation, n.ZIndex) = (x, y, 0, i + 1);
            x += WidthOf(n) + 28;
            rowHeight = Math.Max(rowHeight, HeightOf(n));
        }
        Commit();
        Render();
    }

    void Render()
    {
        wall.Children.Clear();
        wall.Width = wall.Height = 0;
        ShowCount();

        var assigned = false;
        var notes = Hub.LiveNotes.ToList();
        for (var i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.HasBoardPosition)
            {
                n.X = 32 + (i % 4) * 266;
                n.Y = 30 + (i / 4) * 204;
                n.Rotation = Tilts[i % Tilts.Length];
                if (string.IsNullOrEmpty(n.ColorTag)) n.ColorTag = Papers[i % Papers.Length].Key;
                n.ZIndex = i + 1;
                assigned = true;
            }
            topZIndex = Math.Max(topZIndex, n.ZIndex);
            GrowWall(n);
            wall.Children.Add(BuildSticky(n));
        }
        if (assigned) Hub.Save();
    }

    void GrowWall(NoteItem note)
    {
        wall.Width = Math.Max(wall.Width, note.X + WidthOf(note) + 140);
        wall.Height = Math.Max(wall.Height, note.Y + HeightOf(note) + 140);
    }

    static bool IsControl(DependencyObject? x, DependencyObject root)
    {
        for (; x != null && x != root; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is ButtonBase or Thumb or ScrollBar) return true;
        return false;
    }

    Grid BuildSticky(NoteItem note)
    {
        var ink = new SolidColorBrush(Ink);
        var paper = new SolidColorBrush();
        var tilt = new RotateTransform(Math.Clamp(note.Rotation, -MaxTilt, MaxTilt));
        var card = new Grid { Width = WidthOf(note), Height = HeightOf(note), RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = tilt, Cursor = Cursors.SizeAll };
        // 紙上的按鈕、提示字、選取色都改用墨色
        card.Resources["Accent"] = ink;
        card.Resources["Faint"] = new SolidColorBrush(SoftInk);
        Canvas.SetLeft(card, note.X);
        Canvas.SetTop(card, note.Y);

        // 陰影放在獨立一層，文字才不會跟著糊掉
        card.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = paper,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 6, Direction = 270, Opacity = 0.45, Color = Colors.Black },
        });

        TextBox Box(string text, string hint, double size) => new()
        {
            Style = (Style)Application.Current.Resources["BareTextBox"],
            Text = text,
            Tag = hint,
            FontSize = size,
            Foreground = ink,
            CaretBrush = ink,
            SelectionBrush = ink,
            SelectionOpacity = 0.25,
        };
        var stamp = note.CreatedAt.Date == DateTime.Today ? $"{note.CreatedAt:HH:mm}" : $"{note.CreatedAt:M/d HH:mm}";
        var title = Box(note.Title, $"{stamp} · 隨手記", 12.5);
        title.FontWeight = FontWeights.SemiBold;
        title.MaxLength = 40;
        title.Height = 22;
        title.ToolTip = "點一下可以加上標題";
        var editor = Box(note.Content, "寫點什麼…", 15);
        editor.AcceptsReturn = true;
        editor.TextWrapping = TextWrapping.Wrap;
        editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        editor.Margin = new Thickness(0, 8, 0, 0);
        TextBlock.SetLineHeight(editor, 23);
        card.Tag = editor;

        var pinMark = Ui.Glyph("\uE840", 13, ink);
        pinMark.ToolTip = "已置頂";
        pinMark.Margin = new Thickness(8, 0, 0, 0);
        var head = new DockPanel { Margin = new Thickness(0, 0, 2, 0) };
        DockPanel.SetDock(pinMark, Dock.Right);
        head.Children.Add(pinMark);
        head.Children.Add(title);

        // 動作列的位置一直留著，浮現時文字不會跳動
        var bar = new DockPanel { Height = 30, Margin = new Thickness(-9, 6, -9, 0), Opacity = 0, LastChildFill = false };
        Button Tool(string? text, string? glyph, string tip, Action act)
        {
            var button = Ui.Btn(text, glyph, act, "WsGhost", tip);
            button.Foreground = ink;
            button.Height = button.MinWidth = 26;
            if (text != null) button.Padding = new Thickness(8, 0, 8, 0);
            return button;
        }

        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        void Paint()
        {
            var at = Math.Max(0, Array.FindIndex(Papers, p => p.Key == note.ColorTag));
            paper.Color = Papers[at].Paper;
            dots.Children.Clear();
            for (var i = 0; i < Papers.Length; i++)
            {
                var (key, label, color) = Papers[i];
                var dot = Tool(null, null, label, () => { note.ColorTag = key; Paint(); Commit(); });
                dot.MinWidth = 17;
                dot.Content = new Ellipse
                {
                    Width = 13, Height = 13, Fill = new SolidColorBrush(color),
                    Stroke = new SolidColorBrush(i == at ? Ink : Color.FromArgb(0x70, Ink.R, Ink.G, Ink.B)), StrokeThickness = i == at ? 2 : 1,
                };
                dots.Children.Add(dot);
            }
        }
        Paint();

        void Leave()
        {
            Motion.Fade(card, 1, 0, 160, () => wall.Children.Remove(card));
            card.IsHitTestVisible = false;
        }
        void ToTask()
        {
            if (note.ToTask() is not TodoTask task) return;
            Hub.Tasks.Add(task);
            Hub.Notes.Remove(note);
            Commit(ChangeSource.Tasks);
            Leave();
        }
        void Delete()
        {
            if (Settings.Current.ConfirmDelete && note.Content.Trim().Length + note.Title.Trim().Length > 0
                && !Dialogs.Confirm(Window.GetWindow(this), "刪除便利貼", "這張便利貼" + Trash.Hint)) return;
            if (!Trash.PutNote(note)) return;
            Commit();
            Leave();
        }
        void Archive()
        {
            note.Archived = true;
            Commit();
            Leave();
        }
        // 置頂的永遠疊在其他紙條上面；同一層裡最後碰過的在上
        Button pin = null!;
        void Stack(bool raise)
        {
            if (raise) note.ZIndex = ++topZIndex;
            Panel.SetZIndex(card, note.ZIndex + (note.Pinned ? 1_000_000 : 0));
            pinMark.Visibility = note.Pinned ? Visibility.Visible : Visibility.Collapsed;
            pin.ToolTip = note.Pinned ? "取消置頂" : "置頂";
            ((TextBlock)((StackPanel)pin.Content).Children[0]).Text = note.Pinned ? "\uE77A" : "\uE718";
        }
        void TogglePin() { note.Pinned = !note.Pinned; Stack(raise: true); Commit(); }

        bar.Children.Add(Tool("轉任務", "\uE72A", "把這張紙條變成待辦池的任務", ToTask));
        bar.Children.Add(dots);
        var delete = Tool(null, "\uE74D", "刪除", Delete);
        pin = Tool(null, "\uE718", "置頂", TogglePin);
        DockPanel.SetDock(delete, Dock.Right);
        DockPanel.SetDock(pin, Dock.Right);
        bar.Children.Add(delete);
        bar.Children.Add(pin);
        Stack(raise: false);

        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        var body = new Grid
        {
            Children = { new Border { CornerRadius = new CornerRadius(3), Background = paper, Padding = new Thickness(20, 15, 20, 7), Child = new DockPanel { Children = { head, bar, editor } } } },
        };
        Ui.Corners(body, (moveX, moveY, dw, dh) =>
        {
            var w = Math.Clamp(card.Width + dw, MinW, MaxW);
            var h = Math.Clamp(card.Height + dh, MinH, MaxH);
            note.X = Math.Max(10, note.X + moveX * (card.Width - w));
            note.Y = Math.Max(10, note.Y + moveY * (card.Height - h));
            Canvas.SetLeft(card, note.X);
            Canvas.SetTop(card, note.Y);
            card.Width = note.Width = w;
            card.Height = note.Height = h;
        }, () =>
        {
            GrowWall(note);
            Hub.Save();
        });
        card.Children.Add(body);

        void ShowBar() => Motion.To(bar, OpacityProperty, card.IsMouseOver || bar.IsKeyboardFocusWithin ? 1 : 0, 140);
        card.MouseEnter += (_, _) => ShowBar();
        card.MouseLeave += (_, _) => ShowBar();
        bar.IsKeyboardFocusWithinChanged += (_, _) => ShowBar();

        // 打字途中只存檔；通知其他畫面等離開紙條時再做
        void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }
        title.TextChanged += (_, _) => { note.Title = title.Text; SaveSoon(); };
        editor.TextChanged += (_, _) => { note.Content = editor.Text; SaveSoon(); };
        title.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { editor.Focus(); e.Handled = true; } };
        card.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Keyboard.ClearFocus(); e.Handled = true; } };
        var before = (note.Title, note.Content);
        card.IsKeyboardFocusWithinChanged += (_, _) =>
        {
            var editing = card.IsKeyboardFocusWithin;
            Motion.To(tilt, RotateTransform.AngleProperty, editing ? 0 : Math.Clamp(note.Rotation, -MaxTilt, MaxTilt), 160); // 編輯時擺正
            if (editing) { before = (note.Title, note.Content); Stack(raise: true); }
            else if (before != (note.Title, note.Content)) Commit();
        };

        // 整張紙都能拖；沒有移動就是點擊，直接在點到的位置開始編輯
        Point? press = null;
        var moved = false;
        Point origin = default;
        card.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsControl(e.OriginalSource as DependencyObject, card) || title.IsKeyboardFocused && title.IsMouseOver || editor.IsKeyboardFocused && editor.IsMouseOver) return;
            Keyboard.ClearFocus();
            Stack(raise: true);
            press = e.GetPosition(wall);
            origin = new Point(note.X, note.Y);
            moved = false;
            card.CaptureMouse();
            e.Handled = true;
        };
        card.PreviewMouseMove += (_, e) =>
        {
            if (press is not Point start || !card.IsMouseCaptured) return;
            var by = e.GetPosition(wall) - start;
            if (!moved && by.Length < 4) return;
            moved = true;
            note.X = Math.Max(10, origin.X + by.X);
            note.Y = Math.Max(10, origin.Y + by.Y);
            Canvas.SetLeft(card, note.X);
            Canvas.SetTop(card, note.Y);
        };
        card.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (press == null || !card.IsMouseCaptured) return;
            var clicked = !moved;
            card.ReleaseMouseCapture();
            e.Handled = true;
            if (clicked) EditAt(e.GetPosition(title).Y < title.ActualHeight + 4 ? title : editor, e);
        };
        card.LostMouseCapture += (_, e) =>
        {
            if (press == null || e.OriginalSource != card) return;
            press = null;
            if (!moved) return;
            GrowWall(note);
            Hub.Save();
        };

        var menu = Ui.Menu();
        Intake.AddOpenItem(menu, new MenuItem { Foreground = Ui.Res("Text"), Icon = Ui.Glyph("\uE8A7") }, () => note.Content);
        menu.Item("轉成任務", "\uE72A", ToTask);
        menu.Item("置頂或取消置頂", "\uE718", TogglePin);
        menu.Item("擺正角度", "\uE7AD", () => { note.Rotation = 0; Motion.To(tilt, RotateTransform.AngleProperty, 0, 160); Hub.Save(); });
        menu.Items.Add(new Separator());
        menu.Item("封存", "\uE7B8", Archive);
        menu.Item("刪除", "\uE74D", Delete, danger: true);
        card.ContextMenu = title.ContextMenu = editor.ContextMenu = menu;
        return card;
    }

    static void EditAt(TextBox box, MouseEventArgs e)
    {
        box.Focus();
        var at = e.GetPosition(box);
        var index = box.GetCharacterIndexFromPoint(at, true);
        if (index < 0) return;
        var middle = (box.GetRectFromCharacterIndex(index).X + box.GetRectFromCharacterIndex(index, true).X) / 2;
        box.CaretIndex = at.X > middle ? index + 1 : index;
    }
}

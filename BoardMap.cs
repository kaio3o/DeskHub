using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DeskHub;

// 小地圖：整塊白板的縮圖和目前看到的範圍，點或拖曳就移動畫面。
sealed class BoardMap : FrameworkElement
{
    public Func<(List<(Rect Box, Brush Fill)> Nodes, Rect View)>? Source { get; init; }
    public Action<Point>? MoveTo { get; init; } // 白板座標，要移到畫面中央
    Vector grab; // 從方框裡面按下時，保持按住的那一點，不會先跳一下
    Rect? held; // 拖曳期間固定範圍，不然畫面一動縮圖跟著縮放，點的位置會跑掉

    public BoardMap()
    {
        (Width, Height, ClipToBounds, Cursor) = (200, 126, true, Cursors.Hand);
        MouseLeftButtonDown += (_, e) => { held = Area(); CaptureMouse(); grab = Grab(At(e)); Go(e); };
        MouseMove += (_, e) => { if (IsMouseCaptured) Go(e); };
        MouseLeftButtonUp += (_, _) => ReleaseMouseCapture();
        LostMouseCapture += (_, _) => { held = null; InvalidateVisual(); };
    }

    Rect Area()
    {
        if (held is Rect fixedArea) return fixedArea;
        var (nodes, view) = Source!();
        return nodes.Aggregate(view, (all, n) => Rect.Union(all, n.Box));
    }

    // 白板座標 → 縮圖座標，等比例置中
    Matrix Fit(Rect area)
    {
        var k = Math.Min(ActualWidth / area.Width, ActualHeight / area.Height);
        return new Matrix(k, 0, 0, k, (ActualWidth - area.Width * k) / 2 - area.X * k, (ActualHeight - area.Height * k) / 2 - area.Y * k);
    }

    void Go(MouseEventArgs e)
    {
        e.Handled = true;
        MoveTo?.Invoke(At(e) + grab);
    }

    Point At(MouseEventArgs e)
    {
        var m = Fit(Area());
        m.Invert();
        return m.Transform(e.GetPosition(this));
    }

    Vector Grab(Point at)
    {
        var view = Source!().View;
        return view.Contains(at) ? view.Location + new Vector(view.Width / 2, view.Height / 2) - at : default;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // 空白處也要點得到
        if (Source == null || ActualWidth <= 0) return;
        var (nodes, view) = Source();
        if (view.Width <= 0 || view.Height <= 0) return;
        var m = Fit(Area());
        foreach (var (box, fill) in nodes)
        {
            var r = Rect.Transform(box, m);
            dc.DrawRoundedRectangle(fill, null, new Rect(r.X, r.Y, Math.Max(2, r.Width), Math.Max(2, r.Height)), 1.5, 1.5);
        }
        dc.DrawRoundedRectangle(Ui.Res("AccentSoft"), new Pen(Ui.Res("Accent"), 1.4), Rect.Transform(view, m), 3, 3);
    }
}

// 白板的小地圖、適應畫面、匯出與匯入
sealed partial class CanvasBoardView
{
    #region 小地圖與適應畫面

    BoardMap map = null!;
    Border mapBox = null!;
    Button mapButton = null!; // 小地圖開著時亮起來

    Border BuildMap()
    {
        map = new BoardMap
        {
            Source = () =>
            {
                var hidden = board.Nodes.ToDictionary(n => n.Id);
                var nodes = board.Nodes.Where(n => !IsHiddenByCollapsedGroup(n, hidden)).OrderBy(n => !IsGroup(n))
                    .Select(n => (GetNodeDisplayRect(n), IsGroup(n) ? ResolveGroupColors(n.ColorTag).Bg : n.ColorTag.Length > 0 ? ResolveGroupColors(n.ColorTag).Border : Ui.Res("Subtle"))).ToList();
                return (nodes, new Rect(ScreenToCanvas(new Point(0, 0)), ScreenToCanvas(new Point(viewport.ActualWidth, viewport.ActualHeight))));
            },
            MoveTo = CenterOn,
        };
        worldTransform.Changed += (_, _) => map.InvalidateVisual();
        viewport.SizeChanged += (_, _) => map.InvalidateVisual();
        mapBox = Ui.Float(map, 12, 6);
        mapBox.HorizontalAlignment = HorizontalAlignment.Right;
        mapBox.VerticalAlignment = VerticalAlignment.Bottom;
        mapBox.Margin = new Thickness(0, 0, 20, 124); // 避開下方的操作列與選取列
        return mapBox;
    }

    internal void CenterOn(Point p)
    {
        DismissQuickCreateCard();
        var zoom = View.M11;
        MoveView(new Matrix(zoom, 0, 0, zoom, viewport.ActualWidth / 2 - p.X * zoom, viewport.ActualHeight / 2 - p.Y * zoom), 0);
    }

    internal Point ViewCenter => ScreenToCanvas(new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2));

    // 節點內容或位置變了
    void RefreshMap()
    {
        mapButton.Style = Ui.Style(Settings.Current.BoardMap ? "WsActive" : "WsGhost");
        mapButton.Padding = new Thickness(0);
        mapBox.Visibility = Settings.Current.BoardMap && board.Nodes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        map.InvalidateVisual();
    }

    void ToggleMap()
    {
        Settings.Current.BoardMap = !Settings.Current.BoardMap;
        Settings.Current.Save();
        RefreshMap();
        SetStatus(Settings.Current.BoardMap ? "已顯示小地圖。" : "已隱藏小地圖。");
    }

    Rect ContentBounds() => board.Nodes.Select(GetNodeDisplayRect).Aggregate(Rect.Empty, Rect.Union);

    void FitView()
    {
        if (board.Nodes.Count == 0) { ResetViewport(); return; }
        MoveView(Fit(ContentBounds(), new Size(viewport.ActualWidth, viewport.ActualHeight)), 320);
        FlushSave();
    }

    // 上下留給浮動的工具列；小白板不放大超過 100%。
    internal static Matrix Fit(Rect content, Size screen)
    {
        const double side = 48, top = 84, bottom = 96;
        var room = new Size(Math.Max(100, screen.Width - side * 2), Math.Max(100, screen.Height - top - bottom));
        var zoom = Math.Clamp(Math.Min(room.Width / content.Width, room.Height / content.Height), 0.2, 1);
        return new Matrix(zoom, 0, 0, zoom,
            side + (room.Width - content.Width * zoom) / 2 - content.X * zoom,
            top + (room.Height - content.Height * zoom) / 2 - content.Y * zoom);
    }

    #endregion

    #region 匯出與匯入

    void AddExportMenu(ContextMenu menu, Func<bool>? before = null)
    {
        var export = menu.Item("匯出", "\uEDE1", () => { });
        void Add(string text, string glyph, Action act) => export.Item(text, glyph, () => { if (before?.Invoke() != false) act(); });
        Add("圖片（PNG）…", "\uE8B9", ExportPng);
        Add("Markdown 大綱…", "\uE8A5", () => ExportText("Markdown", "md", BoardExchange.ToMarkdown(board, Hub.Tasks), "已匯出"));
        Add("Mermaid 流程圖…", "\uE8A5", () => ExportText("Mermaid", "mmd", BoardExchange.ToMermaid(board, Hub.Tasks), "已匯出"));
        Add("DeskHub JSON…", "\uE943", () =>
        {
            var (json, files, subBoards) = BoardExchange.ToJson(board, Hub.Tasks);
            var left = new List<string>();
            if (files > 0) left.Add($"略過 {files} 個圖片與檔案節點");
            if (subBoards > 0) left.Add($"{subBoards} 個子白板只留下卡片");
            ExportText("DeskHub 白板", "json", json, string.Join("，", left.Prepend("已匯出")));
        });
    }

    string? AskSavePath(string kind, string ext)
    {
        if (board.Unread) { SetStatus(UnreadText); return null; }
        if (board.Nodes.Count == 0) { SetStatus("這塊白板是空的，沒有東西可以匯出。"); return null; }
        var name = string.Concat(board.Name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dialog = new SaveFileDialog { FileName = $"{name}.{ext}", DefaultExt = ext, Filter = $"{kind}|*.{ext}" };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    void ExportText(string kind, string ext, string text, string done)
    {
        if (AskSavePath(kind, ext) is not { } path) return;
        try { File.WriteAllText(path, text); SetStatus(done + "。"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("沒有匯出：" + e.Message); }
    }

    void ExportPng()
    {
        if (AskSavePath("PNG 圖片", "png") is not { } path) return;
        try
        {
            var image = RenderImage();
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(image) } };
            using (var file = File.Create(path)) encoder.Save(file);
            SetStatus($"已匯出 {image.PixelWidth}×{image.PixelHeight} 的圖片。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("沒有匯出：" + e.Message); }
    }

    // 整塊白板畫成一張圖，不受目前的縮放和捲動影響。
    internal BitmapSource RenderImage()
    {
        List<string> picked = [.. selection];
        var query = searchQuery;
        (selectedNodeId, searchQuery) = (null, ""); // 選取框與搜尋淡化不要畫進去
        UpdateSelectionAndAnchors();
        RenderEdges();
        UpdateLayout();
        var layers = new[] { groupLayer, edgeLayer, nodeLayer };
        try
        {
            // 圖層的邊界一定包含原點，所以連線逐條看
            var area = edgeLayer.Children.OfType<System.Windows.Shapes.Path>().Where(p => p.Data != null).Select(p => p.Data.Bounds)
                .Concat(edgeLayer.Children.OfType<Border>().Select(b => new Rect(new Point(Canvas.GetLeft(b), Canvas.GetTop(b)), b.DesiredSize))).Aggregate(ContentBounds(), Rect.Union);
            area.Inflate(40, 40);
            // 大白板降低解析度，免得吃掉幾百 MB 記憶體
            var scale = Math.Min(2, Math.Min(12000 / Math.Max(area.Width, area.Height), Math.Sqrt(40e6 / (area.Width * area.Height))));
            var image = new RenderTargetBitmap(Math.Max(1, (int)(area.Width * scale)), Math.Max(1, (int)(area.Height * scale)), 96, 96, PixelFormats.Pbgra32);
            var back = new DrawingVisual();
            using (var dc = back.RenderOpen()) dc.DrawRectangle(Ui.Res("WsBase"), null, new Rect(0, 0, image.PixelWidth, image.PixelHeight));
            image.Render(back);
            var move = new MatrixTransform(scale, 0, 0, scale, -area.X * scale, -area.Y * scale);
            foreach (var layer in layers) layer.RenderTransform = move;
            UpdateLayout(); // 重新排版後轉換才會生效
            foreach (var layer in layers) image.Render(layer);
            image.Freeze();
            return image;
        }
        finally
        {
            foreach (var layer in layers) layer.RenderTransform = Transform.Identity;
            selection.UnionWith(picked);
            searchQuery = query;
            UpdateSelectionAndAnchors();
            RenderEdges();
        }
    }

    // 第一次才問資料夾；子白板跟著上層放在同一個地方。
    void OpenInCode()
    {
        if (board.Unread) { SetStatus(UnreadText); return; }
        if (BoardText.PathOf(board.Id) is { } linked && File.Exists(linked)) { BoardText.Edit(linked); return; }
        if (board.Nodes.Count > BoardOutline.MaxNodes) { SetStatus($"節點超過 {BoardOutline.MaxNodes} 個，沒辦法用文字編輯。"); return; }
        var folder = navStack.Select(b => System.IO.Path.GetDirectoryName(BoardText.PathOf(b.BoardId))).LastOrDefault(Directory.Exists);
        folder ??= ChooseFolder(BoardText.Folders(board.Name));
        if (folder == null) return;
        try
        {
            Directory.CreateDirectory(folder); // 「文件\DeskHub」第一次用時還不存在
            FlushSave();
            BoardText.Unlink(board.Id); // 原本的文字檔不見了就重新產生
            var path = BoardText.Link(board, folder);
            RenderTextBar();
            BoardText.Edit(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("沒有開啟：" + e.Message); }
    }

    // 點一個現有的資料夾就直接用；清單裡沒有才開選資料夾的視窗。
    string? ChooseFolder(List<string> folders)
    {
        string? chosen = null;
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var path in folders)
        {
            var where = Dialogs.Text(path);
            (where.TextWrapping, where.TextTrimming, where.FontSize) = (TextWrapping.NoWrap, TextTrimming.CharacterEllipsis, 11.5);
            var row = Ui.Btn(null, null, () => { }, "WsPill", path);
            System.Windows.Automation.AutomationProperties.SetName(row, path);
            row.Content = new StackPanel { Width = 384, Children = { new TextBlock { Text = System.IO.Path.GetFileName(path), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, where } };
            (row.Height, row.Margin) = (48, new Thickness(0, 0, 0, 6));
            row.Click += (_, _) => { chosen = path; Window.GetWindow(row)?.Close(); };
            list.Children.Add(row);
        }
        var body = new StackPanel { Children = { Dialogs.Text("文字檔會放進這個資料夾，之後就直接打開，不會再問。"), list } };
        if (!Dialogs.Show(Window.GetWindow(this), $"「{board.Name}」用哪個專案資料夾？", body, "其他資料夾…", width: 420)) return chosen;
        var dialog = new OpenFolderDialog { Title = $"選擇「{board.Name}」的專案資料夾" };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    internal void RenderTextBar()
    {
        textBar.Children.Clear();
        if (BoardText.PathOf(board.Id) is not { } path) return;
        textBar.Children.Add(Ui.Btn(System.IO.Path.GetFileName(path), "\uE70F", () => OpenInCode(), "WsPill", $"用 VS Code 打開 {path}\n文字檔和白板會互相更新。"));
        textBar.Children.Add(Ui.Btn("停止連動", null, () =>
        {
            BoardText.Unlink(board.Id);
            RenderTextBar();
            SetStatus("已停止連動，文字檔還在原處。");
        }, "WsGhost", "文字檔和白板都留著，之後不再互相更新"));
        if (BoardText.ProblemOf(board.Id) is not { } problem) return;
        var text = new TextBlock { Text = problem + "（白板先保持原樣）", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        textBar.Children.Add(text);
    }

    void ImportBoard()
    {
        var dialog = new OpenFileDialog { Filter = "DeskHub 白板|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            using var file = File.OpenRead(dialog.FileName);
            var bytes = new byte[Math.Min(file.Length, BoardExchange.MaxBytes + 1)]; // 超過上限的不必整個讀進來
            file.ReadExactly(bytes);
            var (imported, errors, skipped) = BoardExchange.Read(bytes);
            if (imported == null)
            {
                var list = new ScrollViewer { MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = Dialogs.Text(string.Join("\n", errors)) };
                Dialogs.Show(Window.GetWindow(this), "沒有匯入這個檔案", list, "知道了", width: 460, cancel: false);
                return;
            }
            if (BoardStore.TryLoadIndex() == null) { SetStatus(UnreadText); return; }
            FlushSave();
            BoardStore.SaveBoard(imported);
            SwitchToTopBoard(new BoardIndexEntry { Id = imported.Id, Name = imported.Name });
            if (board.Id != imported.Id) return;
            FitView();
            SetStatus($"已匯入 {imported.Nodes.Count} 個節點、{imported.Edges.Count} 條連線。{(skipped.Count > 0 ? $"略過不認得的欄位：{string.Join("、", skipped.Take(5))}{(skipped.Count > 5 ? " 等" : "")}。" : "")}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("沒有匯入：" + e.Message); }
    }

    #endregion
}

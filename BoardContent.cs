using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DeskHub;

// 白板內容的新增、貼上、編輯與刪除。
sealed partial class CanvasBoardView
{
    #region 白板與附件操作

    void CreateNewBoard()
    {
        var name = PromptText("新增白板", $"專案白板 {BoardStore.LoadTopLevelIndex().Count + 1}", "新增");
        if (string.IsNullOrWhiteSpace(name)) return;
        FlushSave();
        board = new BoardData { Name = name.Trim() };
        BoardStore.SaveBoard(board);
        Settings.Current.LastBoardId = board.Id;
        Settings.Current.Save();
        navStack.Clear();
        navStack.Add((board.Id, board.Name));
        RenderBoardTabs();
        RenderBreadcrumbs();
        ApplyViewportFromBoard();
        RenderBoard();
    }

    void RenameCurrentBoard()
    {
        var name = PromptText("重新命名白板", board.Name, "儲存");
        if (string.IsNullOrWhiteSpace(name)) return;
        board.Name = name.Trim();
        if (navStack.Count > 0) navStack[^1] = (board.Id, board.Name);
        SaveBoard();
        RenderBoardTabs();
        RenderBreadcrumbs();
    }

    void CleanupUnusedAttachments()
    {
        List<FileInfo> orphans;
        try { orphans = AttachmentStore.FindOrphans(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SetStatus("有白板或任務檔讀不到，為了避免誤刪，這次沒有清理。");
            return;
        }
        if (orphans.Count == 0) { SetStatus("目前沒有未引用的附件。"); return; }
        var kb = Math.Round(orphans.Sum(f => f.Length) / 1024.0, 1);
        if (!Dialogs.Confirm(Window.GetWindow(this), $"清理 {orphans.Count} 個附件？",
            $"這些檔案（共 {kb} KB）沒有任何白板、任務或回收桶使用，會移到 Windows 資源回收筒。剛刪除、還想用 Ctrl+Z 復原的圖片也算在內。", "移到資源回收筒")) return;
        var moved = AttachmentStore.Recycle(orphans);
        SetStatus($"已把 {moved} 個附件移到資源回收筒{(moved < orphans.Count ? $"，{orphans.Count - moved} 個無法移動" : "")}。");
    }

    void PasteFromClipboard()
    {
        var pt = ScreenToCanvas(new Point(Math.Max(260, viewport.ActualWidth / 2), Math.Max(180, viewport.ActualHeight / 2)));
        PasteFromClipboardAt(pt);
    }

    void PasteFromClipboardAt(Point canvasPt)
    {
        try { PasteAt(canvasPt); }
        catch (System.Runtime.InteropServices.ExternalException) { SetStatus("剪貼簿正被其他程式使用，再試一次。"); }
    }

    void PasteAt(Point canvasPt)
    {
        if (PasteNodes(canvasPt)) return;
        if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource img)
        {
            var (mediaName, origName) = AttachmentStore.SaveImage(img);
            var ratio = img.PixelHeight > 0 ? (double)img.PixelWidth / img.PixelHeight : 1.5;
            var w = 264.0;
            var h = Math.Clamp(w / Math.Max(0.4, ratio), 130, 320);
            board.Nodes.Add(new BoardNode
            {
                Kind = "image",
                X = canvasPt.X - w / 2,
                Y = canvasPt.Y - h / 2,
                Width = w,
                Height = h,
                Title = origName,
                MediaPath = mediaName,
                OriginalFileName = origName,
            });
            SaveBoard();
            RenderBoard();
            SetStatus("已從剪貼簿貼上圖片。");
            return;
        }

        if (Clipboard.ContainsText())
        {
            AddTextNode(Clipboard.GetText(), canvasPt);
            return;
        }
        if (Clipboard.ContainsFileDropList()) AddFileNodes([.. Clipboard.GetFileDropList().Cast<string>()], canvasPt);
    }

    // 貼上和拖進來的文字都走這裡：網址變連結節點，其他變文字節點。
    void AddTextNode(string text, Point at)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (Intake.WebUrl(text) is { } url)
        {
            var node = new BoardNode { Kind = "link", X = at.X - 124, Y = at.Y - 52, Width = 248, Height = 104, Title = url.Host, Url = text, Content = text };
            board.Nodes.Add(node);
            SaveBoard();
            RenderBoard();
            SetStatus("已建立連結節點。");
            Intake.NameLink(text, title =>
            {
                // shortcut: 抓到標題前就切到別塊白板時維持網域，常發生再改成直接寫進原白板的檔案。
                if (board.Nodes.FirstOrDefault(n => n.Id == node.Id) is not { } now || now.Title != url.Host || board.Unread) return;
                now.Title = title;
                saved = Capture(); // 不算一步，Ctrl+Z 仍是移除這個節點
                BoardStore.SaveBoard(board);
                RenderBoard();
            });
            return;
        }
        board.Nodes.Add(new BoardNode { Kind = "text", X = at.X - 120, Y = at.Y - 54, Width = 240, Height = 112, Title = text.Length > 24 ? text[..24] + "…" : text, Content = text });
        SaveBoard();
        RenderBoard();
        SetStatus("已建立文字節點。");
    }

    void AddFileNodes(string[] files, Point at)
    {
        var (added, folders, failed) = (0, 0, 0);
        foreach (var file in files)
        {
            if (Directory.Exists(file)) { folders++; continue; }
            try
            {
                var (mediaName, origName) = AttachmentStore.ImportFile(file);
                var isImg = AttachmentStore.IsImageExtension(origName);
                board.Nodes.Add(new BoardNode
                {
                    Kind = isImg ? "image" : "file",
                    X = at.X + added * 24,
                    Y = at.Y + added * 24,
                    Width = isImg ? 260 : 230,
                    Height = isImg ? 180 : 88,
                    Title = origName,
                    MediaPath = mediaName,
                    OriginalFileName = origName,
                });
                added++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; }
        }
        if (added > 0)
        {
            SaveBoard();
            RenderBoard();
        }
        var parts = new List<string>();
        if (added > 0) parts.Add($"已匯入 {added} 個檔案");
        if (folders > 0) parts.Add($"略過 {folders} 個資料夾，請改拖裡面的檔案");
        if (failed > 0) parts.Add($"{failed} 個檔案讀不到");
        SetStatus(string.Join("；", parts) + "。");
    }

    BoardNode CreateNodeAtCenter(string kind, string title)
    {
        var center = ScreenToCanvas(new Point(Math.Max(260, viewport.ActualWidth / 2), Math.Max(180, viewport.ActualHeight / 2)));
        return CreateNode(kind, title, center);
    }

    BoardNode CreateNode(string kind, string title, Point canvasPt)
    {
        var node = AddNode(kind, title, canvasPt);
        SaveBoard();
        RenderBoard();
        return node;
    }

    BoardNode AddNode(string kind, string title, Point canvasPt)
    {
        var w = kind == "task" ? 252 : 240;
        var h = kind == "task" ? 132 : 108;
        var node = new BoardNode
        {
            Kind = kind,
            X = canvasPt.X - w / 2.0,
            Y = canvasPt.Y - h / 2.0,
            Width = w,
            Height = h,
            Title = title,
        };
        board.Nodes.Add(node);
        selectedNodeId = node.Id;
        return node;
    }

    #endregion

    #region 節點編輯與刪除語意（含 Cycle-Safe BFS）

    void EditNode(BoardNode node)
    {
        if (IsGroup(node))
        {
            RenameGroup(node);
            return;
        }
        if (node.Kind == "file" && !string.IsNullOrWhiteSpace(node.MediaPath))
        {
            var path = AttachmentStore.ResolvePath(node.MediaPath);
            if (File.Exists(path))
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            }
            return;
        }
        var linkedTask = !string.IsNullOrEmpty(node.LinkedTaskId)
            ? Hub.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId)
            : null;
        var initialTitle = linkedTask != null ? linkedTask.Title : node.Title;
        var initialContent = linkedTask != null ? linkedTask.Note : node.Content;
        var result = PromptNodeEdit(initialTitle, initialContent);
        if (result == null) return;
        node.Title = result.Value.title.Trim();
        node.Content = result.Value.content.Trim();
        if (linkedTask != null)
        {
            linkedTask.Title = node.Title;
            linkedTask.Note = node.Content;
            Hub.Commit(ChangeSource.Boards);
        }
        SaveBoard();
        RenderBoard();
    }

    // 移除節點可以用 Ctrl+Z 復原，所以不問；任務要到回收桶才能還原，所以先確認。
    void DeleteTaskAndNode(BoardNode node, TodoTask task)
    {
        if (!Dialogs.Confirm(Window.GetWindow(this), $"刪除「{task.Title}」？", $"節點會移除，任務{Trash.Hint}")) return;
        if (!Trash.PutTask(task)) return;
        selectedNodeId = node.Id;
        RemoveSelected();
        Hub.Commit(ChangeSource.Boards);
        SetStatus("任務已移到回收桶，節點已移除。");
    }

    #endregion
}

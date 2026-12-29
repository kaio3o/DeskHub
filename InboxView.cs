using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// N14 收件匣：集中檢視外部自動收入的項目，確認後再移至待辦池、看板/今日或回收桶。
sealed class InboxView : UserControl, IWorkspaceTabView
{
    readonly StackPanel listPanel = new() { Margin = new Thickness(0, 0, 8, 24) };
    readonly TextBlock countText = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 2, 0, 0) };
    readonly TextBlock statusText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    readonly TextBox filterBox = new() { Width = 220, FontSize = 12.5, Tag = "搜尋標題、網址或來源…", VerticalAlignment = VerticalAlignment.Center };
    readonly ComboBox sourceBox = new() { MinWidth = 120, FontSize = 12.5, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly CheckBox selectAllBox = new() { Content = "全選", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    readonly StackPanel batchBar = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    readonly HashSet<string> selectedIds = [];

    bool dirty = true;
    bool suppressSelectAll;

    public Action? Back { get; init; }

    public InboxView()
    {
        AutomationProperties.SetName(this, "收件匣");
        AutomationProperties.SetName(filterBox, "搜尋收件匣");
        AutomationProperties.SetName(sourceBox, "篩選來源");

        var title = new TextBlock { Text = "收件匣", FontSize = 24, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        countText.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "Accent");

        var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Btn(null, "\uE72B", () => Back?.Invoke(), "WsGhost", "回首頁"), title, countText, statusText } };
        title.Margin = new Thickness(8, 0, 0, 0);

        filterBox.TextChanged += (_, _) => Render();
        sourceBox.SelectionChanged += (_, _) => Render();

        var refreshBtn = Ui.Btn("重新整理", "\uE72C", () => { dirty = true; EnsureSynced(); }, "WsGhost", "重新整理收件匣");
        refreshBtn.Margin = new Thickness(8, 0, 0, 0);

        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { filterBox, sourceBox, refreshBtn } };
        DockPanel.SetDock(headerRight, Dock.Right);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10), Children = { headerRight, headerLeft } };

        var subtitle = new TextBlock
        {
            Text = "書籤按鈕、Google Tasks、GitHub 或 AI 帶入的資料會先放在這裡，確認後再收入待辦池、看板或今日。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14),
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");

        selectAllBox.Click += (_, _) =>
        {
            if (suppressSelectAll) return;
            var visible = VisibleItems();
            if (selectAllBox.IsChecked == true)
                foreach (var t in visible) selectedIds.Add(t.Id);
            else
                foreach (var t in visible) selectedIds.Remove(t.Id);
            Render();
        };

        var batchToBacklog = Ui.Btn("收入待辦池", "\uE74E", () => BatchMove(backlog: true, today: false), "WsGhost", "將勾選項目移至待辦池");
        var batchToBoard = Ui.Btn("收入看板", "\uE762", () => BatchMove(backlog: false, today: false), "WsGhost", "將勾選項目移至看板（待處理）");
        var batchToToday = Ui.Btn("收入今日", "\uE787", () => BatchMove(backlog: false, today: true), "WsGhost", "將勾選項目設為今天截止並移至看板");
        var batchDelete = Ui.Btn("移至回收桶", "\uE74D", BatchTrash, "WsGhost", "將勾選項目移至回收桶");
        batchDelete.Margin = new Thickness(8, 0, 0, 0);

        batchBar.Children.Add(selectAllBox);
        batchBar.Children.Add(batchToBacklog);
        batchBar.Children.Add(batchToBoard);
        batchBar.Children.Add(batchToToday);
        batchBar.Children.Add(batchDelete);

        var toolbarBorder = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 12),
            BorderThickness = new Thickness(1),
            Child = batchBar,
        };
        toolbarBorder.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        toolbarBorder.SetResourceReference(Border.BorderBrushProperty, "OutlineVariant");
        toolbarBorder.SetResourceReference(Border.CornerRadiusProperty, "ControlCornerRadius");

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listPanel };
        Motion.SetSmoothWheel(scroll, true);

        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(subtitle, Dock.Top);
        DockPanel.SetDock(toolbarBorder, Dock.Top);
        Content = new DockPanel
        {
            Margin = new Thickness(28, 8, 24, 0),
            Children = { header, subtitle, toolbarBorder, scroll },
        };
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        RefreshSources();
        Render();
    }

    public void ApplyTheme()
    {
        dirty = true;
        EnsureSynced();
    }

    internal static List<TodoTask> AllInbox() => Hub.Tasks.Where(t => t.InInbox && !t.IsDone).ToList();

    List<TodoTask> VisibleItems()
    {
        var query = filterBox.Text.Trim();
        var pickedSource = sourceBox.SelectedItem as string;
        return AllInbox()
            .Where(t => (string.IsNullOrEmpty(pickedSource) || pickedSource == "全部來源" || string.Equals(SourceLabel(t.Source), pickedSource, StringComparison.Ordinal))
                && (query.Length == 0
                    || t.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || t.Note.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || t.SourceUrl.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || t.Source.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    void RefreshSources()
    {
        var prev = sourceBox.SelectedItem as string ?? "全部來源";
        var sources = AllInbox()
            .Select(t => SourceLabel(t.Source))
            .Distinct()
            .OrderBy(s => s)
            .ToList();
        sources.Insert(0, "全部來源");
        sourceBox.ItemsSource = sources;
        sourceBox.SelectedItem = sources.Contains(prev) ? prev : "全部來源";
    }

    internal static string SourceLabel(string source) => source.ToLowerInvariant() switch
    {
        "bookmarklet" => "書籤按鈕",
        "mcp" => "AI / MCP",
        "github" => "GitHub",
        "google-tasks" => "Google Tasks",
        "notion" => "Notion",
        "gmail" => "Gmail",
        "" => "未標記",
        _ => source,
    };

    void Render()
    {
        listPanel.Children.Clear();
        var all = AllInbox();
        var items = VisibleItems();
        selectedIds.IntersectWith(all.Select(t => t.Id));

        countText.Text = all.Count == 0 ? "目前清空" : $"{all.Count} 筆待確認";

        suppressSelectAll = true;
        selectAllBox.IsEnabled = items.Count > 0;
        selectAllBox.IsChecked = items.Count > 0 && items.All(t => selectedIds.Contains(t.Id));
        suppressSelectAll = false;

        var hasSelection = selectedIds.Count > 0;
        foreach (var btn in batchBar.Children.OfType<Button>()) btn.IsEnabled = hasSelection;

        if (items.Count == 0)
        {
            var emptyText = all.Count == 0
                ? "收件匣目前是空的。書籤按鈕、Google Tasks、GitHub 或 AI 帶入的資料會出現在這裡，可以在設定開啟。"
                : "沒有符合篩選條件的收件匣項目。";
            var empty = new TextBlock
            {
                Text = emptyText,
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 24, 4, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            listPanel.Children.Add(empty);
            return;
        }

        foreach (var task in items)
            listPanel.Children.Add(BuildRow(task));
    }

    Border BuildRow(TodoTask task)
    {
        var check = new CheckBox
        {
            IsChecked = selectedIds.Contains(task.Id),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 12, 0),
            ToolTip = "勾選以便批次操作",
        };
        AutomationProperties.SetName(check, $"選取「{task.Title}」");
        check.Click += (_, _) =>
        {
            if (check.IsChecked == true) selectedIds.Add(task.Id);
            else selectedIds.Remove(task.Id);
            Render();
        };

        var title = new TextBlock
        {
            Text = task.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");

        var meta = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        var badgeText = new TextBlock { Text = SourceLabel(task.Source), FontSize = 11 };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var badge = new Border
        {
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(0, 0, 8, 2),
            CornerRadius = new CornerRadius(6),
            Child = badgeText,
        };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
        meta.Children.Add(badge);

        if (Intake.WebUrl(task.SourceUrl) != null) // 只開網址：來源是外部給的，不能拿來執行檔案
        {
            var urlText = new TextBlock
            {
                Text = task.SourceUrl,
                FontSize = 11.5,
                MaxWidth = 420,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, 10, 2),
                ToolTip = "點一下開啟來源連結",
            };
            urlText.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            urlText.TextDecorations = TextDecorations.Underline;
            urlText.MouseLeftButtonUp += (_, _) => Intake.Open(task.SourceUrl);
            meta.Children.Add(urlText);
        }

        if (!string.IsNullOrWhiteSpace(task.SourceId))
        {
            var idText = new TextBlock
            {
                Text = $"ID: {task.SourceId}",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 2),
            };
            idText.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            meta.Children.Add(idText);
        }

        var info = new StackPanel { Children = { title, meta } };
        if (!string.IsNullOrWhiteSpace(task.Note))
        {
            var note = new TextBlock
            {
                Text = task.Note,
                FontSize = 12,
                MaxHeight = 40,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 5, 0, 0),
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            info.Children.Add(note);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        actions.Children.Add(ActionBtn("待辦池", () => MoveOne(task, backlog: true, today: false), "收入待辦池"));
        actions.Children.Add(ActionBtn("看板", () => MoveOne(task, backlog: false, today: false), "收入看板（待處理）"));
        actions.Children.Add(ActionBtn("今日", () => MoveOne(task, backlog: false, today: true), "設為今天截止並收入看板"));
        actions.Children.Add(Ui.Btn(null, "\uE74D", () => TrashOne(task), "WsGhost", "移至回收桶"));

        DockPanel.SetDock(check, Dock.Left);
        DockPanel.SetDock(actions, Dock.Right);
        var card = new Border
        {
            Padding = new Thickness(14, 12, 12, 12),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            Child = new DockPanel { Children = { check, actions, info } },
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "OutlineVariant");
        card.SetResourceReference(Border.CornerRadiusProperty, "ControlCornerRadius");
        return card;
    }

    static Button ActionBtn(string label, Action onClick, string tooltip)
    {
        var btn = Ui.Btn(label, null, onClick, "WsGhost", tooltip);
        btn.Margin = new Thickness(0, 0, 4, 0);
        btn.Padding = new Thickness(10, 4, 10, 4);
        return btn;
    }

    void MoveOne(TodoTask task, bool backlog, bool today)
    {
        ApplyMove(task, backlog, today);
        selectedIds.Remove(task.Id);
        Hub.Commit(ChangeSource.Tasks);
        statusText.Text = today ? $"已收入今日：「{task.Title}」" : backlog ? $"已收入待辦池：「{task.Title}」" : $"已收入看板：「{task.Title}」";
        RefreshSources();
        Render();
    }

    void TrashOne(TodoTask task)
    {
        if (!Trash.PutTask(task)) return;
        selectedIds.Remove(task.Id);
        Hub.Commit(ChangeSource.Tasks);
        statusText.Text = $"已移至回收桶：「{task.Title}」";
        RefreshSources();
        Render();
    }

    void BatchMove(bool backlog, bool today)
    {
        var targets = AllInbox().Where(t => selectedIds.Contains(t.Id)).ToList();
        if (targets.Count == 0) return;
        foreach (var task in targets) ApplyMove(task, backlog, today);
        selectedIds.Clear();
        Hub.Commit(ChangeSource.Tasks);
        statusText.Text = $"已將 {targets.Count} 筆項目移至{(today ? "今日看板" : backlog ? "待辦池" : "看板")}。";
        RefreshSources();
        Render();
    }

    void BatchTrash()
    {
        var targets = AllInbox().Where(t => selectedIds.Contains(t.Id)).ToList();
        if (targets.Count == 0) return;
        if (Settings.Current.ConfirmDelete && Window.GetWindow(this) is Window owner
            && !Dialogs.Confirm(owner, "移至回收桶", $"確定將勾選的 {targets.Count} 筆項目移至回收桶？（30 天內可還原）", "移至回收桶"))
            return;
        var count = 0;
        foreach (var task in targets)
            if (Trash.PutTask(task)) count++;
        selectedIds.Clear();
        Hub.Commit(ChangeSource.Tasks);
        statusText.Text = $"已將 {count} 筆項目移至回收桶。";
        RefreshSources();
        Render();
    }

    internal static void ApplyMove(TodoTask task, bool backlog, bool today)
    {
        task.InInbox = false;
        task.InBacklog = backlog;
        task.SetColumn(0);
        if (today) task.DueDate = DateTime.Today;
    }
}

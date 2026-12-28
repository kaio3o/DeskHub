using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// N10：每週回顧統計結果（純資料，方便閱讀與維護）。
sealed class WeeklyReviewReport
{
    public DateTime WeekStart { get; init; }
    public DateTime WeekEnd { get; init; } // 不含（下週一 00:00）
    public List<TodoTask> CompletedThisWeek { get; init; } = [];
    public int CompletedLastWeekCount { get; init; }
    public TimeSpan? AverageCycleTime { get; init; } // 本週完成任務中，有 StartedAt 者的平均耗時
    public int CycleSampleCount { get; init; }
    public TimeSpan? ActiveAverageStay { get; init; } // 目前進行中任務的平均停留時間
    public int ActiveCount { get; init; }
    public int TodoCount { get; init; }
    public int BacklogCount { get; init; }
    public int RepeatTotalCount { get; init; }
    public int RoutineTodayTotal { get; init; }
    public int RoutineTodayDone { get; init; }
    public List<(string Key, int Count)> RepeatBreakdown { get; init; } = [];
    public List<(string ColorTag, int Count)> ColorBreakdown { get; init; } = [];
    public List<TodoTask> OverdueTasks { get; init; } = [];
    public List<TodoTask> StuckTasks { get; init; } = [];
    public int StaleBacklogCount { get; init; }
    public int AttentionCount => OverdueTasks.Union(StuckTasks).Count(); // 逾期又卡住的只算一次

    public const int StuckDays = 3;

    public static WeeklyReviewReport Build(IEnumerable<TodoTask> allTasks, DateTime weekStart, DateTime? nowRef = null)
    {
        var now = nowRef ?? DateTime.Now;
        var start = weekStart.Date;
        var end = start.AddDays(7);
        var prevStart = start.AddDays(-7);
        var tasks = allTasks.ToList();

        var completed = tasks
            .Where(t => t.CompletedAt is DateTime c && c >= start && c < end)
            .OrderByDescending(t => t.CompletedAt)
            .ToList();

        var prevCompletedCount = tasks.Count(t => t.CompletedAt is DateTime c && c >= prevStart && c < start);

        var cycleSamples = completed
            .Where(t => t.StartedAt is DateTime s && t.CompletedAt is DateTime c && c >= s)
            .Select(t => (t.CompletedAt!.Value - t.StartedAt!.Value).TotalMinutes)
            .ToList();

        var activeTasks = tasks.Where(t => !t.InBacklog && !t.IsDone && t.Column == 1).ToList();
        var activeSamples = activeTasks
            .Where(t => t.StartedAt is DateTime s && now >= s)
            .Select(t => (now - t.StartedAt!.Value).TotalMinutes)
            .ToList();

        var stuck = activeTasks
            .Where(t => t.StartedAt is DateTime s && (now - s).TotalDays >= StuckDays)
            .OrderBy(t => t.StartedAt)
            .ToList();

        var overdue = tasks
            .Where(t => t.IsOverdue)
            .OrderBy(t => t.DueDate)
            .ThenBy(t => t.DueTime ?? TimeSpan.MaxValue)
            .ToList();

        var repeats = tasks.Where(t => t.Repeating).ToList();
        var repeatBreakdown = repeats
            .GroupBy(t => t.Repeat)
            .Select(g => (g.Key, g.Count()))
            .OrderByDescending(x => x.Item2)
            .ToList();

        var routinesToday = tasks.Where(t => t.IsRoutineToday).ToList();

        // 顏色分布：統計本週完成 + 目前未完成的任務
        var scopeForColor = completed.Concat(tasks.Where(t => !t.IsDone)).Distinct().ToList();
        var colorBreakdown = scopeForColor
            .GroupBy(t => t.ColorTag ?? "")
            .Select(g => (g.Key, g.Count()))
            .OrderByDescending(x => x.Item2)
            .ToList();

        var staleCutoff = now.AddDays(-BacklogCleanup.DefaultDays);
        var staleBacklogCount = tasks.Count(t => t.InBacklog && !t.IsDone && t.CreatedAt <= staleCutoff);

        return new WeeklyReviewReport
        {
            WeekStart = start,
            WeekEnd = end,
            CompletedThisWeek = completed,
            CompletedLastWeekCount = prevCompletedCount,
            AverageCycleTime = cycleSamples.Count > 0 ? TimeSpan.FromMinutes(cycleSamples.Average()) : null,
            CycleSampleCount = cycleSamples.Count,
            ActiveAverageStay = activeSamples.Count > 0 ? TimeSpan.FromMinutes(activeSamples.Average()) : null,
            ActiveCount = activeTasks.Count,
            TodoCount = tasks.Count(t => !t.InBacklog && !t.IsDone && t.Column == 0),
            BacklogCount = tasks.Count(t => t.InBacklog && !t.IsDone),
            RepeatTotalCount = repeats.Count,
            RoutineTodayTotal = routinesToday.Count,
            RoutineTodayDone = routinesToday.Count(t => t.RepeatedToday),
            RepeatBreakdown = repeatBreakdown,
            ColorBreakdown = colorBreakdown,
            OverdueTasks = overdue,
            StuckTasks = stuck,
            StaleBacklogCount = staleBacklogCount,
        };
    }

    public string ToMarkdown()
    {
        var text = new System.Text.StringBuilder($"# 每週回顧 {WeekStart:yyyy/M/d} – {WeekEnd.AddDays(-1):M/d}\n");
        void Section(string name, List<TodoTask> tasks, Func<TodoTask, string> detail)
        {
            text.Append($"\n## {name}（{tasks.Count}）\n\n");
            foreach (var t in tasks) text.Append($"- {t.Title.ReplaceLineEndings(" ")}（{detail(t)}）\n");
            if (tasks.Count == 0) text.Append("沒有。\n");
        }
        Section("完成", CompletedThisWeek, t => $"{t.CompletedAt:M/d} 完成");
        Section("逾期", OverdueTasks, t => $"{t.DueDate:M/d} 截止");
        Section($"進行中超過 {StuckDays} 天", StuckTasks, t => $"{t.StartedAt:M/d} 開始");
        return text.ToString();
    }

    public static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes < 1) return "不到 1 分鐘";
        if (span.TotalHours < 1) return $"{Math.Round(span.TotalMinutes)} 分鐘";
        if (span.TotalDays < 1)
        {
            var h = (int)span.TotalHours;
            var m = span.Minutes;
            return m > 0 ? $"{h} 小時 {m} 分" : $"{h} 小時";
        }
        return $"{span.TotalDays:0.#} 天";
    }
}

// N10：工作站「每週回顧」分頁。
sealed class WeeklyReviewView : UserControl, IWorkspaceTabView
{
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly StackPanel content = new() { Margin = new Thickness(28, 12, 28, 36), MaxWidth = 1040 };
    readonly TextBlock rangeText = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly Button currentWeekBtn;
    readonly Button lastWeekBtn;
    DateTime weekStart = TimelineView.GetMondayOfWeek(DateTime.Today);
    bool dirty = true;

    public WeeklyReviewView()
    {
        Motion.SetSmoothWheel(scroll, true);

        currentWeekBtn = Ui.Btn("本週", null, () => GoToWeek(TimelineView.GetMondayOfWeek(DateTime.Today)), "WsPill");
        lastWeekBtn = Ui.Btn("上週", null, () => GoToWeek(TimelineView.GetMondayOfWeek(DateTime.Today).AddDays(-7)), "WsPill");
        var prevBtn = Ui.Btn(null, "\uE76B", () => GoToWeek(weekStart.AddDays(-7)), "WsGhost", "上一週");
        var nextBtn = Ui.Btn(null, "\uE76C", () => GoToWeek(weekStart.AddDays(7)), "WsGhost", "下一週");
        var cleanupBtn = Ui.Btn("整理待辦池", "\uE74D", () => BacklogCleanup.Open(Window.GetWindow(this)), "WsPill", "檢視並整理久未處理的待辦池任務");

        Button copyBtn = null!;
        copyBtn = Ui.Btn("複製 Markdown", "\uE8C8", () =>
        {
            try
            {
                Clipboard.SetText(WeeklyReviewReport.Build(Hub.LiveTasks, weekStart).ToMarkdown());
                copyBtn.ToolTip = "已複製";
                Motion.Pop(copyBtn, 1.06, 240, new Point(0.5, 0.5));
            }
            catch (System.Runtime.InteropServices.ExternalException) { copyBtn.ToolTip = "剪貼簿正被其他程式使用，請再按一次。"; }
        }, "WsPill", "把這一週的完成、逾期和卡住的任務複製成 Markdown");
        copyBtn.Margin = new Thickness(0, 0, 8, 0);
        currentWeekBtn.Margin = new Thickness(8, 0, 6, 0);
        lastWeekBtn.Margin = new Thickness(0, 0, 6, 0);
        prevBtn.Margin = new Thickness(4, 0, 0, 0);
        nextBtn.Margin = new Thickness(2, 0, 12, 0);

        var navLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        navLeft.Children.Add(rangeText);
        navLeft.Children.Add(prevBtn);
        navLeft.Children.Add(nextBtn);
        navLeft.Children.Add(currentWeekBtn);
        navLeft.Children.Add(lastWeekBtn);

        var header = new DockPanel { LastChildFill = false, Margin = new Thickness(28, 18, 28, 8) };
        DockPanel.SetDock(cleanupBtn, Dock.Right);
        DockPanel.SetDock(copyBtn, Dock.Right);
        header.Children.Add(cleanupBtn);
        header.Children.Add(copyBtn);
        header.Children.Add(navLeft);

        scroll.Content = content;

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(scroll);
        Content = root;
    }

    void GoToWeek(DateTime monday)
    {
        weekStart = monday.Date;
        dirty = true;
        EnsureSynced();
        Motion.Slide(content, 0, 18);
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;

        var thisMonday = TimelineView.GetMondayOfWeek(DateTime.Today);
        var lastMonday = thisMonday.AddDays(-7);
        var endDisplay = weekStart.AddDays(6);
        var tag = weekStart == thisMonday ? "本週 · " : weekStart == lastMonday ? "上週 · " : "";
        rangeText.Text = $"{tag}{weekStart:M月d日} – {endDisplay:M月d日}";
        currentWeekBtn.Style = Ui.Style(weekStart == thisMonday ? "WsActive" : "WsPill");
        lastWeekBtn.Style = Ui.Style(weekStart == lastMonday ? "WsActive" : "WsPill");

        var report = WeeklyReviewReport.Build(Hub.LiveTasks, weekStart);
        RenderReport(report);
    }

    void RenderReport(WeeklyReviewReport r)
    {
        content.Children.Clear();

        // N21 過期待辦池提示橫幅
        if (r.StaleBacklogCount > 0)
            content.Children.Add(BuildStaleBanner(r.StaleBacklogCount));

        // 頂部 KPI 卡片列
        var kpiGrid = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        for (var i = 0; i < 4; i++) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition());

        var delta = r.CompletedThisWeek.Count - r.CompletedLastWeekCount;
        var deltaText = delta switch
        {
            > 0 => $"較前一週 +{delta}",
            < 0 => $"較前一週 {delta}",
            _ => "與前一週持平",
        };
        var kpiDone = BuildKpiCard(
            "完成任務",
            r.CompletedThisWeek.Count.ToString(),
            deltaText,
            "Green",
            "\uE73E");
        var kpiCycle = BuildKpiCard(
            "平均進行耗時",
            r.AverageCycleTime is TimeSpan avg ? WeeklyReviewReport.FormatDuration(avg) : "尚無記錄",
            r.CycleSampleCount > 0
                ? $"依據 {r.CycleSampleCount} 項完成任務"
                : r.ActiveAverageStay is TimeSpan stay
                    ? $"目前進行中平均停留 {WeeklyReviewReport.FormatDuration(stay)}"
                    : "任務移入「進行中」後開始計時",
            "Accent",
            "\uE916");
        var kpiActive = BuildKpiCard(
            "目前進行中",
            r.ActiveCount.ToString(),
            $"待處理 {r.TodoCount} · 待辦池 {r.BacklogCount}",
            "Blue",
            "\uE768");
        var attentionCount = r.AttentionCount;
        var kpiAlert = BuildKpiCard(
            "逾期 / 卡住",
            attentionCount.ToString(),
            $"逾期 {r.OverdueTasks.Count} · 進行中≥{WeeklyReviewReport.StuckDays}天 {r.StuckTasks.Count}",
            attentionCount > 0 ? "Error" : "Subtle",
            "\uE7BA");

        Place(kpiGrid, kpiDone, 0, new Thickness(0, 0, 10, 0));
        Place(kpiGrid, kpiCycle, 1, new Thickness(0, 0, 10, 0));
        Place(kpiGrid, kpiActive, 2, new Thickness(0, 0, 10, 0));
        Place(kpiGrid, kpiAlert, 3, new Thickness(0));
        content.Children.Add(kpiGrid);

        // 主體雙欄：左欄（本週完成 + 逾期/卡住），右欄（狀態分布 + 顏色摘要 + 重複任務）
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftCol = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        leftCol.Children.Add(BuildCompletedSection(r));
        leftCol.Children.Add(BuildAttentionSection(r));

        var rightCol = new StackPanel();
        rightCol.Children.Add(BuildStatusSummary(r));
        rightCol.Children.Add(BuildColorSummary(r));
        rightCol.Children.Add(BuildRepeatSummary(r));

        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(rightCol, 1);
        bodyGrid.Children.Add(leftCol);
        bodyGrid.Children.Add(rightCol);
        content.Children.Add(bodyGrid);
    }

    Border BuildStaleBanner(int staleCount)
    {
        var icon = Ui.Glyph("\uE7BA", 16, Ui.Res("Accent"));
        icon.Margin = new Thickness(0, 0, 10, 0);

        var text = new TextBlock
        {
            Text = $"待辦池有 {staleCount} 項超過 {BacklogCleanup.DefaultDays} 天未處理，建議花 1 分鐘決定保留、排入看板或移至回收桶。",
            FontSize = 13,
            Foreground = Ui.Res("Text"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var action = Ui.Btn("立即整理", "\uE72A", () => BacklogCleanup.Open(Window.GetWindow(this)), "WsActive");
        action.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(action, Dock.Right);
        DockPanel.SetDock(icon, Dock.Left);

        var row = new DockPanel { Children = { action, icon, text } };
        return new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = Ui.Res("WsDoingBg"),
            BorderBrush = Ui.Res("PanelBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 16),
            Child = row,
        };
    }

    static void Place(Grid grid, FrameworkElement el, int col, Thickness margin)
    {
        el.Margin = margin;
        Grid.SetColumn(el, col);
        grid.Children.Add(el);
    }

    static Border BuildKpiCard(string label, string value, string sub, string colorKey, string glyph)
    {
        var icon = Ui.Glyph(glyph, 16, Ui.Res(colorKey));
        var head = new DockPanel();
        DockPanel.SetDock(icon, Dock.Right);
        head.Children.Add(icon);
        head.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = Ui.Res("Subtle"), VerticalAlignment = VerticalAlignment.Center });

        var val = new TextBlock
        {
            Text = value,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Foreground = Ui.Res(colorKey == "Subtle" ? "Text" : colorKey),
            Margin = new Thickness(0, 8, 0, 4),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var subText = new TextBlock
        {
            Text = sub,
            FontSize = 12,
            Foreground = Ui.Res("Faint"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        return new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Ui.Res("CardBrush"),
            BorderBrush = Ui.Res("CardBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14),
            Child = new StackPanel { Children = { head, val, subText } },
        };
    }

    static Border BuildSection(string title, string countText, UIElement body)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (countText.Length > 0)
        {
            var badge = new TextBlock { Text = countText, FontSize = 12.5, Foreground = Ui.Res("Faint"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(badge, Dock.Right);
            header.Children.Add(badge);
        }
        header.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Text") });

        return new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Ui.Res("WsRail"),
            BorderBrush = Ui.Res("Divider"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 14),
            Child = new StackPanel { Children = { header, body } },
        };
    }

    Border BuildCompletedSection(WeeklyReviewReport r)
    {
        var list = new StackPanel();
        if (r.CompletedThisWeek.Count == 0)
        {
            list.Children.Add(EmptyNote("這一週還沒有已完成的任務。"));
        }
        else
        {
            foreach (var task in r.CompletedThisWeek)
                list.Children.Add(BuildCompletedRow(task));
        }
        return BuildSection("本週完成清單", $"{r.CompletedThisWeek.Count} 項", list);
    }

    UIElement BuildCompletedRow(TodoTask task)
    {
        var icon = Ui.Glyph("\uE73E", 14, Ui.Res("Green"));
        icon.Margin = new Thickness(0, 2, 10, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;

        var meta = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        if (task.CompletedAt is DateTime doneAt)
            meta.Children.Add(MetaText($"{doneAt:M月d日 HH:mm} 完成", "Subtle"));
        if (task.StartedAt is DateTime startedAt && task.CompletedAt is DateTime endAt && endAt >= startedAt)
            meta.Children.Add(MetaText($"耗時 {WeeklyReviewReport.FormatDuration(endAt - startedAt)}", "Accent"));
        if (!string.IsNullOrEmpty(task.ColorTag))
            meta.Children.Add(MetaText(CanvasBoardView.ColorName(task.ColorTag), "Faint"));

        var text = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = task.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Text"), TextWrapping = TextWrapping.Wrap },
                meta,
            },
        };

        var row = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("CardBrush"),
            BorderBrush = Ui.Res("CardBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = Cursors.Hand,
            ToolTip = "點擊開啟對應白板",
            Child = new DockPanel { Children = { icon, text } },
        };
        AutomationProperties.SetName(row, task.Title);
        row.MouseEnter += (_, _) => row.BorderBrush = Ui.Res("Accent");
        row.MouseLeave += (_, _) => row.BorderBrush = Ui.Res("CardBorder");
        row.MouseLeftButtonUp += (_, _) => WorkspaceWindow.OpenTask(task);
        return row;
    }

    Border BuildAttentionSection(WeeklyReviewReport r)
    {
        var list = new StackPanel();
        if (r.OverdueTasks.Count == 0 && r.StuckTasks.Count == 0)
        {
            list.Children.Add(EmptyNote("目前沒有逾期或卡住過久的任務。"));
        }
        else
        {
            var shown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var task in r.OverdueTasks)
            {
                shown.Add(task.Id);
                list.Children.Add(BuildAttentionRow(task, isStuck: false));
            }
            foreach (var task in r.StuckTasks)
            {
                if (shown.Contains(task.Id)) continue;
                list.Children.Add(BuildAttentionRow(task, isStuck: true));
            }
        }
        return BuildSection("逾期 / 卡住任務", $"{r.AttentionCount} 項", list);
    }

    UIElement BuildAttentionRow(TodoTask task, bool isStuck)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var openBtn = Ui.Btn(null, "\uF003", () => WorkspaceWindow.OpenTask(task), "WsGhost", "開啟白板");
        var doneBtn = Ui.Btn(null, "\uE73E", () => KanbanView.Move(task, 2), "WsGhost", "標示完成");
        buttons.Children.Add(openBtn);
        if (isStuck)
        {
            var backBtn = Ui.Btn(null, "\uE72B", () => KanbanView.Move(task, 0), "WsGhost", "移回待處理");
            buttons.Children.Add(backBtn);
        }
        else
        {
            var todayBtn = Ui.Btn(null, "\uE787", () =>
            {
                task.DueDate = DateTime.Today;
                Hub.Commit(ChangeSource.Tasks);
            }, "WsGhost", "截止日改為今天");
            buttons.Children.Add(todayBtn);
        }
        buttons.Children.Add(doneBtn);
        DockPanel.SetDock(buttons, Dock.Right);

        var meta = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        if (task.IsOverdue)
        {
            var (dueStr, _) = KanbanView.DueText(task);
            meta.Children.Add(MetaText(dueStr, "Error"));
        }
        if (task.Column == 1 && !task.InBacklog && task.StartedAt is DateTime s)
        {
            var stay = DateTime.Now - s;
            meta.Children.Add(MetaText($"已進行 {WeeklyReviewReport.FormatDuration(stay)}", "Accent"));
        }

        var info = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = task.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Text"), TextWrapping = TextWrapping.Wrap },
                meta,
            },
        };

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("CardBrush"),
            BorderBrush = Ui.Res(isStuck ? "PanelBorder" : "ErrorSoft"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 8, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = new DockPanel { Children = { buttons, info } },
        };
    }

    static Border BuildStatusSummary(WeeklyReviewReport r)
    {
        var total = Math.Max(1, r.BacklogCount + r.TodoCount + r.ActiveCount + r.CompletedThisWeek.Count);
        var panel = new StackPanel();
        panel.Children.Add(BuildBarRow("本週已完成", r.CompletedThisWeek.Count, total, "Green"));
        panel.Children.Add(BuildBarRow("進行中", r.ActiveCount, total, "Accent"));
        panel.Children.Add(BuildBarRow("待處理", r.TodoCount, total, "Blue"));
        panel.Children.Add(BuildBarRow("待辦池", r.BacklogCount, total, "Subtle"));
        return BuildSection("狀態分布", "", panel);
    }

    static Border BuildColorSummary(WeeklyReviewReport r)
    {
        var panel = new StackPanel();
        if (r.ColorBreakdown.Count == 0)
        {
            panel.Children.Add(EmptyNote("目前沒有任務。"));
        }
        else
        {
            var total = Math.Max(1, r.ColorBreakdown.Sum(x => x.Count));
            foreach (var (tag, count) in r.ColorBreakdown)
                panel.Children.Add(BuildBarRow(CanvasBoardView.ColorName(tag), count, total, tag.Length == 0 ? "Subtle" : "Accent"));
        }
        return BuildSection("顏色標籤摘要", "", panel);
    }

    static Border BuildRepeatSummary(WeeklyReviewReport r)
    {
        var panel = new StackPanel();
        if (r.RepeatTotalCount == 0)
        {
            panel.Children.Add(EmptyNote("尚未設定重複任務。"));
        }
        else
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"今日必做：{r.RoutineTodayDone} / {r.RoutineTodayTotal}（總計 {r.RepeatTotalCount} 項重複任務）",
                FontSize = 12.5,
                Foreground = Ui.Res("Subtle"),
                Margin = new Thickness(0, 0, 0, 10),
                TextWrapping = TextWrapping.Wrap,
            });
            var total = Math.Max(1, r.RepeatTotalCount);
            foreach (var (key, count) in r.RepeatBreakdown)
                panel.Children.Add(BuildBarRow(Repeats.Name(key), count, total, "Accent"));
        }
        return BuildSection("重複任務摘要", $"{r.RepeatTotalCount} 項", panel);
    }

    static UIElement BuildBarRow(string label, int count, int total, string colorKey)
    {
        var ratio = Math.Clamp((double)count / total, 0, 1);
        var labelRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var countText = new TextBlock { Text = count.ToString(), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Text") };
        DockPanel.SetDock(countText, Dock.Right);
        labelRow.Children.Add(countText);
        labelRow.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = Ui.Res("Subtle") });

        var track = new Grid { Height = 6 };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = Ui.Res("BadgeMutedBg") });
        var fill = new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = Ui.Res(colorKey),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        track.SizeChanged += (_, e) => fill.Width = e.NewSize.Width * ratio;
        track.Children.Add(fill);

        return new StackPanel { Margin = new Thickness(0, 0, 0, 10), Children = { labelRow, track } };
    }

    static TextBlock MetaText(string text, string colorKey) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Ui.Res(colorKey),
        Margin = new Thickness(0, 0, 12, 0),
    };

    static TextBlock EmptyNote(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = Ui.Res("Faint"),
        Margin = new Thickness(2, 8, 2, 8),
        TextWrapping = TextWrapping.Wrap,
    };
}

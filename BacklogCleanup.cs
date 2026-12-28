using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskHub;

// N21：待辦池過期篩選與確認整理對話框。
// 依據建立時間（CreatedAt）找出久未處理且尚未完成的待辦池任務，支援保留重設、排入看板、移至回收桶。
static class BacklogCleanup
{
    public static readonly int[] ThresholdDays = [14, 30, 60];
    public const int DefaultDays = 14;

    public static List<TodoTask> GetStaleTasks(int days = DefaultDays, DateTime? now = null)
    {
        var cutoff = (now ?? DateTime.Now).AddDays(-days);
        return Hub.Tasks
            .Where(t => t.InBacklog && !t.IsDone && t.CreatedAt <= cutoff)
            .OrderBy(t => t.CreatedAt)
            .ToList();
    }

    public static int CountStale(int days = DefaultDays) => GetStaleTasks(days).Count;

    public static string AgeText(DateTime createdAt, DateTime? now = null)
    {
        var span = (now ?? DateTime.Now) - createdAt;
        var days = Math.Max(0, (int)Math.Floor(span.TotalDays));
        return days switch
        {
            0 => "今天建立",
            1 => "1 天前建立",
            < 30 => $"{days} 天前建立",
            < 365 => $"約 {days / 30} 個月前建立（{days} 天）",
            _ => $"超過 1 年（{days} 天）",
        };
    }

    public static void Open(Window? owner, int initialDays = DefaultDays)
    {
        var selectedDays = ThresholdDays.Contains(initialDays) ? initialDays : DefaultDays;
        var checkedIds = new HashSet<string>(StringComparer.Ordinal);
        var listPanel = new StackPanel();
        var summary = new TextBlock { FontSize = 12.5, Foreground = Ui.Res("Subtle"), Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { FontSize = 12.5, Foreground = Ui.Res("Accent"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        var thresholdBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };

        var selectAll = new CheckBox
        {
            Content = "全選目前項目",
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = Ui.Res("Subtle"),
        };

        Button actKeep = null!, actTodo = null!, actDoing = null!, actTrash = null!;
        actKeep = Ui.Btn("保留並重設時間", "\uE72C", () => ApplyBatch("keep"), "WsPill", "保留在待辦池，並將建立時間重設為現在");
        actTodo = Ui.Btn("排入待處理", "\uE72A", () => ApplyBatch("todo"), "WsActive", "移出待辦池，排入看板「待處理」");
        actDoing = Ui.Btn("排入進行中", "\uE768", () => ApplyBatch("doing"), "WsPill", "移出待辦池，直接開始處理");
        actTrash = Ui.Btn("移至回收桶", "\uE74D", () => ApplyBatch("trash"), "WsGhost", "將選取任務移到回收桶（30 天內可還原）");
        actTrash.Foreground = Ui.Res("Error");
        actKeep.Margin = new Thickness(0, 0, 8, 6);
        actTodo.Margin = new Thickness(0, 0, 8, 6);
        actDoing.Margin = new Thickness(0, 0, 8, 6);
        actTrash.Margin = new Thickness(0, 0, 0, 6);

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), Children = { actKeep, actTodo, actDoing, actTrash } };

        bool syncCheckAll = false;
        selectAll.Click += (_, _) =>
        {
            if (syncCheckAll) return;
            var stale = GetStaleTasks(selectedDays);
            checkedIds.Clear();
            if (selectAll.IsChecked == true)
                foreach (var t in stale) checkedIds.Add(t.Id);
            Render();
        };

        void BuildThresholdButtons()
        {
            thresholdBar.Children.Clear();
            thresholdBar.Children.Add(new TextBlock
            {
                Text = "超過多久未動：",
                FontSize = 12.5,
                Foreground = Ui.Res("Subtle"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 4),
            });
            foreach (var d in ThresholdDays)
            {
                var days = d;
                var btn = Ui.Btn($"{days} 天", null, () =>
                {
                    selectedDays = days;
                    checkedIds.Clear();
                    status.Text = "";
                    BuildThresholdButtons();
                    Render();
                }, selectedDays == days ? "WsActive" : "WsPill");
                btn.Margin = new Thickness(0, 0, 6, 4);
                thresholdBar.Children.Add(btn);
            }
        }

        void Render()
        {
            var stale = GetStaleTasks(selectedDays);
            var validIds = stale.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            checkedIds.IntersectWith(validIds);

            listPanel.Children.Clear();
            summary.Text = stale.Count == 0
                ? $"待辦池中沒有超過 {selectedDays} 天未處理的項目。"
                : $"找到 {stale.Count} 項超過 {selectedDays} 天仍在待辦池的任務（已選 {checkedIds.Count} 項）。";

            syncCheckAll = true;
            selectAll.IsChecked = stale.Count > 0 && checkedIds.Count == stale.Count;
            selectAll.IsEnabled = stale.Count > 0;
            syncCheckAll = false;

            var hasSelection = checkedIds.Count > 0;
            actKeep.IsEnabled = hasSelection;
            actTodo.IsEnabled = hasSelection;
            actDoing.IsEnabled = hasSelection;
            actTrash.IsEnabled = hasSelection;

            if (stale.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "目前很清爽，沒有需要整理的過期任務。",
                    FontSize = 13,
                    Foreground = Ui.Res("Faint"),
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(8, 24, 8, 24),
                });
                return;
            }

            foreach (var task in stale)
                listPanel.Children.Add(BuildRow(task));
        }

        UIElement BuildRow(TodoTask task)
        {
            var box = new CheckBox
            {
                IsChecked = checkedIds.Contains(task.Id),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 10, 0),
            };
            AutomationProperties.SetName(box, $"選取「{task.Title}」");
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true) checkedIds.Add(task.Id);
                else checkedIds.Remove(task.Id);
                Render();
            };

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = task.Title,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Ui.Res("Text"),
                TextWrapping = TextWrapping.Wrap,
            });

            var meta = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            meta.Children.Add(new TextBlock
            {
                Text = AgeText(task.CreatedAt),
                FontSize = 12,
                Foreground = Ui.Res("Accent"),
                Margin = new Thickness(0, 0, 12, 0),
            });
            if (task.DueDate != null)
            {
                var (dueStr, color) = KanbanView.DueText(task);
                meta.Children.Add(new TextBlock
                {
                    Text = dueStr,
                    FontSize = 12,
                    Foreground = Ui.Res(color),
                    Margin = new Thickness(0, 0, 12, 0),
                });
            }
            if (!string.IsNullOrEmpty(task.ColorTag))
            {
                meta.Children.Add(new TextBlock
                {
                    Text = $"顏色：{CanvasBoardView.ColorName(task.ColorTag)}",
                    FontSize = 12,
                    Foreground = Ui.Res("Subtle"),
                });
            }
            info.Children.Add(meta);

            var quick = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var keepOne = Ui.Btn(null, "\uE72C", () => ApplySingle(task, "keep"), "WsGhost", "保留並重設時間");
            var moveOne = Ui.Btn(null, "\uE72A", () => ApplySingle(task, "todo"), "WsGhost", "排入待處理");
            var delOne = Ui.Btn(null, "\uE74D", () => ApplySingle(task, "trash"), "WsGhost", "移至回收桶");
            delOne.Foreground = Ui.Res("Error");
            quick.Children.Add(keepOne);
            quick.Children.Add(moveOne);
            quick.Children.Add(delOne);
            DockPanel.SetDock(quick, Dock.Right);

            var rowPanel = new DockPanel();
            rowPanel.Children.Add(quick);
            rowPanel.Children.Add(box);
            rowPanel.Children.Add(info);

            return new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = Ui.Res("CardBrush"),
                BorderBrush = Ui.Res("CardBorder"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 10, 10),
                Margin = new Thickness(0, 0, 4, 8),
                Child = rowPanel,
            };
        }

        void ApplySingle(TodoTask task, string mode) => Apply([task], mode);

        void ApplyBatch(string mode)
        {
            var targets = Hub.Tasks.Where(t => checkedIds.Contains(t.Id)).ToList();
            if (targets.Count == 0) return;
            Apply(targets, mode);
        }

        void Apply(List<TodoTask> targets, string mode)
        {
            if (mode == "trash")
            {
                var prompt = targets.Count == 1
                    ? $"「{targets[0].Title}」{Trash.Hint}"
                    : $"將選取的 {targets.Count} 個待辦池任務移到回收桶？30 天內可以還原。";
                if (!Dialogs.Confirm(owner, "移至回收桶", prompt, "移至回收桶")) return;
            }

            var moved = 0;
            foreach (var task in targets)
            {
                switch (mode)
                {
                    case "keep":
                        task.CreatedAt = DateTime.Now;
                        moved++;
                        break;
                    case "todo":
                        task.InBacklog = false;
                        task.SetColumn(0);
                        moved++;
                        break;
                    case "doing":
                        task.InBacklog = false;
                        task.SetColumn(1);
                        moved++;
                        break;
                    case "trash":
                        if (Trash.PutTask(task)) moved++;
                        break;
                }
                checkedIds.Remove(task.Id);
            }

            if (moved > 0)
            {
                Hub.Commit(ChangeSource.Tasks);
                status.Text = mode switch
                {
                    "keep" => $"已保留 {moved} 項並重設建立時間。",
                    "todo" => $"已將 {moved} 項排入看板「待處理」。",
                    "doing" => $"已將 {moved} 項排入看板「進行中」。",
                    "trash" => $"已將 {moved} 項移至回收桶。",
                    _ => "",
                };
            }
            Render();
        }

        BuildThresholdButtons();
        Render();

        var body = new StackPanel
        {
            Children =
            {
                Dialogs.Text("篩選在待辦池裡停留過久、還沒決定何時處理的任務，可以批次保留、排進看板或移至回收桶。", 10),
                thresholdBar,
                summary,
                selectAll,
                new ScrollViewer { Content = listPanel, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                actions,
                status,
            },
        };

        Dialogs.Show(owner, "整理過期待辦池", body, "關閉", width: 580, cancel: false);
    }
}

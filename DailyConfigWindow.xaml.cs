using System.Windows;
using System.Windows.Controls;

namespace DeskHub;

public partial class DailyConfigWindow : Window
{
    sealed class Row
    {
        public required string Id { get; init; }
        public required Border Container { get; init; }
        public required TextBox NameBox { get; init; }
        public required TextBox UnitBox { get; init; }
        public required TextBox StepBox { get; init; }
        public required TextBox GoalBox { get; init; }
        public required ComboBox IconBox { get; init; }
    }

    static readonly (string Key, string Label)[] IconOptions =
    [
        ("water", "水滴"),
        ("drink", "飲品"),
        ("bolt", "活力"),
        ("heart", "健康"),
        ("check", "打卡"),
        ("star", "星星"),
    ];

    readonly List<Row> rows = [];

    public DailyConfigWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeBackdrop.ApplyTitleBarTheme(this);
        foreach (var m in Settings.Current.DailyMetrics)
            AddRow(m.Id, m.Name, m.Unit, m.Step, m.Goal, m.Icon);
    }

    void AddRow(string id, string name, string unit, int step, int goal, string icon)
    {
        var nameBox = new TextBox { Text = name, Tag = "名稱", Padding = new Thickness(7, 4, 7, 4) };
        var unitBox = new TextBox { Text = unit, Tag = "單位", Width = 54, Padding = new Thickness(7, 4, 7, 4) };
        var stepBox = new TextBox { Text = step.ToString(), Tag = "步進", Width = 56, Padding = new Thickness(7, 4, 7, 4) };
        var goalBox = new TextBox { Text = goal.ToString(), Tag = "目標(0無)", Width = 62, Padding = new Thickness(7, 4, 7, 4) };

        var iconBox = new ComboBox { Width = 72, MinHeight = 26, Padding = new Thickness(6, 3, 6, 3) };
        foreach (var (_, label) in IconOptions) iconBox.Items.Add(label);
        var iconIdx = Array.FindIndex(IconOptions, o => o.Key == icon);
        iconBox.SelectedIndex = iconIdx >= 0 ? iconIdx : 5;

        var delBtn = new Button
        {
            Style = (Style)Application.Current.Resources["IconButton"],
            Content = Icons.Create(Icons.Trash, 13, "Error"),
            ToolTip = "刪除此項目",
            MinWidth = 26,
            MinHeight = 26,
            Padding = new Thickness(4),
            Margin = new Thickness(4, 0, 0, 0),
        };

        var topLine = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(delBtn, Dock.Right);
        DockPanel.SetDock(iconBox, Dock.Left);
        iconBox.Margin = new Thickness(0, 0, 6, 0);
        topLine.Children.Add(delBtn);
        topLine.Children.Add(iconBox);
        topLine.Children.Add(nameBox);

        var bottomLine = new StackPanel { Orientation = Orientation.Horizontal };
        bottomLine.Children.Add(LabelText("每次 +"));
        bottomLine.Children.Add(stepBox);
        bottomLine.Children.Add(LabelText("單位", 8));
        bottomLine.Children.Add(unitBox);
        bottomLine.Children.Add(LabelText("目標 (0=不限)", 8));
        bottomLine.Children.Add(goalBox);

        var stack = new StackPanel();
        stack.Children.Add(topLine);
        stack.Children.Add(bottomLine);

        var card = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack,
        };
        card.SetResourceReference(Border.BackgroundProperty, "DialogCard");
        card.SetResourceReference(Border.BorderBrushProperty, "OutlineVariant");
        card.SetResourceReference(Border.BorderThicknessProperty, "ControlBorderThickness");
        card.SetResourceReference(Border.CornerRadiusProperty, "ControlCornerRadius");

        var row = new Row
        {
            Id = id,
            Container = card,
            NameBox = nameBox,
            UnitBox = unitBox,
            StepBox = stepBox,
            GoalBox = goalBox,
            IconBox = iconBox,
        };
        delBtn.Click += (_, _) =>
        {
            if (rows.Count <= 1)
            {
                ErrorText.Text = "至少需保留一個每日項目。";
                return;
            }
            ErrorText.Text = "";
            rows.Remove(row);
            RowsPanel.Children.Remove(card);
        };

        rows.Add(row);
        RowsPanel.Children.Add(card);
    }

    static TextBlock LabelText(string text, double leftMargin = 0)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(leftMargin, 0, 4, 0),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        return tb;
    }

    void AddEmptyClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        AddRow($"m_{Guid.NewGuid():N}"[..10], "新項目", "次", 1, 0, "star");
    }

    void PresetClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        var tag = (string)((FrameworkElement)sender).Tag;
        switch (tag)
        {
            case "toilet":
                AddRow($"m_{Guid.NewGuid():N}"[..10], "上廁所", "次", 1, 0, "bolt");
                break;
            case "stretch":
                AddRow($"m_{Guid.NewGuid():N}"[..10], "伸展操", "次", 1, 3, "heart");
                break;
            case "vitamin":
                AddRow($"m_{Guid.NewGuid():N}"[..10], "維他命", "顆", 1, 1, "check");
                break;
        }
    }

    void SaveClick(object sender, RoutedEventArgs e)
    {
        var list = new List<DailyMetric>();
        foreach (var r in rows)
        {
            var name = r.NameBox.Text.Trim();
            if (name == "")
            {
                ErrorText.Text = "項目名稱不能為空。";
                return;
            }
            if (!int.TryParse(r.StepBox.Text.Trim(), out var step) || step <= 0)
            {
                ErrorText.Text = $"「{name}」的每次增減必須為大於 0 的整數。";
                return;
            }
            if (!int.TryParse(r.GoalBox.Text.Trim(), out var goal) || goal < 0)
            {
                ErrorText.Text = $"「{name}」的目標必須為 0 或正整數。";
                return;
            }
            var iconKey = r.IconBox.SelectedIndex >= 0 ? IconOptions[r.IconBox.SelectedIndex].Key : "star";
            list.Add(new DailyMetric
            {
                Id = r.Id,
                Name = name,
                Unit = r.UnitBox.Text.Trim(),
                Step = step,
                Goal = goal,
                Icon = iconKey,
            });
        }

        Settings.Current.DailyMetrics = list;
        if (list.FirstOrDefault(m => m.Id == "water") is { Goal: > 0 } water)
            Settings.Current.WaterGoalMl = water.Goal;

        Settings.Current.Save();
        Hub.Refresh();
        DialogResult = true;
    }
}

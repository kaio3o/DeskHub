using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskHub;

public partial class DailyView : UserControl
{
    public DailyView()
    {
        InitializeComponent();
        Hub.Changed += Render;
        Render();
    }

    void OnAreaSizeChanged(object sender, SizeChangedEventArgs e) => UpdateResponsiveLayout();

    void UpdateResponsiveLayout()
    {
        var count = CardsGrid.Children.Count;
        if (count == 0) return;

        var w = CardsScroll.ActualWidth;
        var h = CardsScroll.ActualHeight;
        if (w <= 0) return;

        int idealCols = w < 260 ? 1 : w >= 560 ? 4 : w >= 410 ? 3 : 2;
        int cols = Math.Min(count, idealCols);
        CardsGrid.Columns = Math.Max(1, cols);

        int rows = (int)Math.Ceiling(count / (double)CardsGrid.Columns);
        const double minRowHeight = 76;
        double minTotalHeight = rows * minRowHeight;

        if (h > 0 && h >= minTotalHeight)
        {
            CardsGrid.Height = h;
            CardsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }
        else
        {
            CardsGrid.Height = double.NaN;
            CardsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
    }

    void Render()
    {
        Settings.Current.EnsureDailyDefaults();
        var today = Hub.Today;
        CardsGrid.Children.Clear();

        var summaryParts = new List<string>();
        foreach (var metric in Settings.Current.DailyMetrics)
        {
            var value = today.GetValue(metric.Id);
            var hasGoal = metric.Goal > 0;
            var pct = hasGoal ? (int)Math.Round(value * 100.0 / metric.Goal) : 0;
            var reached = hasGoal && value >= metric.Goal;

            var accentKey = metric.Icon is "water" or "check" ? "Tertiary" : "Accent";
            if (reached) accentKey = "Success";

            var badge = new TextBlock
            {
                Text = hasGoal ? (reached ? "達標" : $"{pct}%") : $"{value} {metric.Unit}".Trim(),
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.SetResourceReference(TextBlock.ForegroundProperty, accentKey);
            DockPanel.SetDock(badge, Dock.Right);

            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var icon = Icons.Create(Icons.ForDailyIcon(metric.Icon), 13, accentKey);
            icon.Margin = new Thickness(0, 0, 5, 0);
            titleStack.Children.Add(icon);
            titleStack.Children.Add(new TextBlock
            {
                Text = metric.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var topRow = new DockPanel();
            topRow.Children.Add(badge);
            topRow.Children.Add(titleStack);

            var minusBtn = new Button
            {
                Content = "−",
                ToolTip = $"減少 {metric.Step} {metric.Unit}",
                MinWidth = 22,
                MinHeight = 20,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
            };
            minusBtn.SetResourceReference(Button.BackgroundProperty, "SurfaceLowest");
            minusBtn.SetResourceReference(Button.BorderBrushProperty, "OutlineVariant");
            minusBtn.Click += (_, e) =>
            {
                e.Handled = true;
                Hub.Today.AddValue(metric.Id, -metric.Step);
                Hub.Commit();
            };
            DockPanel.SetDock(minusBtn, Dock.Right);

            var lastTime = today.LastTimes.GetValueOrDefault(metric.Id);
            var detailTxt = new TextBlock
            {
                Text = hasGoal
                    ? $"{value} / {metric.Goal} {metric.Unit}".Trim()
                    : !string.IsNullOrEmpty(lastTime) ? $"上次 {lastTime}" : $"+{metric.Step} {metric.Unit}".Trim(),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            detailTxt.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");

            var midRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            midRow.Children.Add(minusBtn);
            midRow.Children.Add(detailTxt);

            var content = new DockPanel { LastChildFill = false };
            DockPanel.SetDock(topRow, Dock.Top);
            content.Children.Add(topRow);
            DockPanel.SetDock(midRow, Dock.Top);
            content.Children.Add(midRow);

            if (hasGoal)
            {
                var bar = new ProgressBar
                {
                    Height = 4,
                    Maximum = metric.Goal,
                    Value = value,
                    Margin = new Thickness(0, 7, 0, 0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                };
                bar.SetResourceReference(ProgressBar.ForegroundProperty, accentKey);
                DockPanel.SetDock(bar, Dock.Bottom);
                content.Children.Add(bar);
            }

            var card = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(3, 2, 4, 6),
                MinHeight = 64,
                Cursor = Cursors.Hand,
                ToolTip = $"左鍵點擊 +{metric.Step} {metric.Unit}｜右鍵或點 − 減少",
                Child = content,
            };
            card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
            card.SetResourceReference(Border.BorderThicknessProperty, "CardBorderThickness");
            card.SetResourceReference(Border.CornerRadiusProperty, "CardCornerRadius");
            card.SetResourceReference(UIElement.EffectProperty, "CardShadow");

            card.MouseEnter += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "CardHover");
            card.MouseLeave += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
            card.MouseLeftButtonUp += (_, _) =>
            {
                Hub.Today.AddValue(metric.Id, metric.Step, metric.Name, metric.Unit);
                Hub.Commit();
            };
            card.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                Hub.Today.AddValue(metric.Id, -metric.Step);
                Hub.Commit();
            };

            CardsGrid.Children.Add(card);
            summaryParts.Add(hasGoal ? $"{metric.Name} {pct}%" : $"{metric.Name} {value}{metric.Unit}");
        }

        SummaryText.Text = !string.IsNullOrEmpty(today.LastLog)
            ? $"最近：{today.LastLog} · {string.Join(" · ", summaryParts)}"
            : $"點卡片計數 · {string.Join(" · ", summaryParts)}";
        UpdateResponsiveLayout();
    }

    void ConfigClick(object sender, RoutedEventArgs e)
    {
        new DailyConfigWindow { Owner = Window.GetWindow(this) }.ShowDialog();
    }
}

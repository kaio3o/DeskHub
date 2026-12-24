using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskHub;

static class Palette
{
    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    // A Google event's own calendar colour; blue when it has none.
    public static Brush Event(GoogleEvent ev)
    {
        try
        {
            if (ev.ColorHex.Length > 0 && new BrushConverter().ConvertFromString(ev.ColorHex) is Brush b) return b;
        }
        catch (FormatException) { }
        return Res("Blue");
    }
}

// 全 app 共用的彈窗外殼：標題、內容、右下角兩顆按鈕。從工作站開出來的會換上工作站配色並壓暗背景。
static class Dialogs
{
    public static bool Confirm(Window? owner, string title, string message, string okText = "刪除") =>
        Show(owner, title, Text(message), okText, danger: true);

    public static TextBlock Text(string text, double bottom = 0)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 0, 0, bottom) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        return block;
    }

    public static bool Show(Window? owner, string title, UIElement body, string okText, bool danger = false, TextBox? focus = null, double width = 340, bool cancel = true)
    {
        var workspace = owner as WorkspaceWindow;
        var win = new Window
        {
            Style = (Style)Application.Current.Resources["DialogWindow"],
            Title = title,
            ShowInTaskbar = false,
            Topmost = workspace == null,
            WindowStartupLocation = owner?.IsVisible == true ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        if (workspace != null) win.Resources.MergedDictionaries.Add(Ui.Theme);
        if (owner?.IsVisible == true) win.Owner = owner;

        var ok = false;
        var panel = new StackPanel { Margin = new Thickness(24, 22, 24, 22), Width = width };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 32, 10) });
        panel.Children.Add(body);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        var cancelBtn = new Button { Content = "取消", IsCancel = true, MinWidth = 80, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0) };
        var confirm = new Button { Content = okText, IsDefault = true, MinWidth = 80, MinHeight = 34, Style = (Style)Application.Current.Resources[danger ? "DangerButton" : "PrimaryButton"] };
        confirm.Click += (_, _) => { ok = true; win.Close(); };
        if (cancel) buttons.Children.Add(cancelBtn);
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        win.Content = panel;
        win.Loaded += (_, _) =>
        {
            if (focus == null) { (cancel ? cancelBtn : confirm).Focus(); return; }
            focus.Focus();
            focus.SelectAll();
        };
        workspace?.Dim(true);
        try { win.ShowDialog(); }
        finally { workspace?.Dim(false); }
        return ok;
    }
}

// Notification card in the bottom-right corner, in the same look as the main window.
sealed class Toast : Window
{
    static readonly List<Toast> open = [];
    readonly DispatcherTimer life = new() { Interval = TimeSpan.FromSeconds(12) };

    public static void Post(string kind, string title, string detail, Brush color, Action? onClick = null)
    {
        while (open.Count >= 4) open[0].Close();
        var toast = new Toast(kind, title, detail, color, onClick);
        open.Add(toast);
        toast.Show();
    }

    Toast(string kind, string title, string detail, Brush color, Action? onClick)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        FontFamily = (FontFamily)Application.Current.Resources["AppFontFamily"];
        Foreground = Palette.Res("Text");
        Opacity = 0;

        var text = new StackPanel { Margin = new Thickness(12, 12, 36, 14) };
        text.Children.Add(new TextBlock { Text = kind, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = color });
        text.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        if (detail.Length > 0)
            text.Children.Add(new TextBlock { Text = detail, FontSize = 13, Foreground = Palette.Res("Subtle"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });

        var bar = new Border { Width = 4, CornerRadius = new CornerRadius(2), Background = color, Margin = new Thickness(14, 14, 0, 14) };
        var row = new DockPanel();
        DockPanel.SetDock(bar, Dock.Left);
        row.Children.Add(bar);
        row.Children.Add(text);

        var close = new Button
        {
            Style = (Style)Application.Current.Resources["IconButton"],
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            ToolTip = "關閉",
            Content = new Path
            {
                Width = 9,
                Height = 9,
                Stretch = Stretch.Uniform,
                Fill = Palette.Res("Subtle"),
                Data = Geometry.Parse("M19,6.41L17.59,5L12,10.59L6.41,5L5,6.41L10.59,12L5,17.59L6.41,19L12,13.41L17.59,19L19,17.59L13.41,12Z"),
            },
        };
        close.Click += (_, _) => Close();
        var grid = new Grid();
        grid.Children.Add(row);
        grid.Children.Add(close);

        var card = new Border
        {
            Child = grid,
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = Palette.Res("PanelBorder"),
            Background = Palette.Res("DialogPanel"),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black },
            Cursor = onClick != null ? System.Windows.Input.Cursors.Hand : null,
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInside(d, close)) return;
            onClick?.Invoke();
            Close();
        };
        Content = card;

        life.Tick += (_, _) => { if (!IsMouseOver) Close(); };
        Loaded += (_, _) =>
        {
            Reflow();
            Opacity = 1;
            Motion.Slide(card, 48, 0, 260);
            life.Start();
        };
        Closed += (_, _) =>
        {
            life.Stop();
            open.Remove(this);
            Reflow();
        };
    }

    static bool IsInside(DependencyObject d, DependencyObject parent)
    {
        for (var x = d; x != null; x = VisualTreeHelper.GetParent(x))
            if (x == parent) return true;
        return false;
    }

    // Newest at the bottom; older ones move up.
    static void Reflow()
    {
        var area = SystemParameters.WorkArea;
        var bottom = area.Bottom;
        for (var i = open.Count - 1; i >= 0; i--)
        {
            var t = open[i];
            t.Left = area.Right - t.ActualWidth;
            t.Top = bottom - t.ActualHeight;
            bottom = t.Top + 6;
        }
    }
}

// Events about to start, and once a day the tasks that are due.
static class Reminders
{
    static readonly HashSet<string> sent = [];
    public static Action<DateTime>? ShowDay;

    public static void Check()
    {
        if (!Settings.Current.Notify) return;
        var now = DateTime.Now;

        // 接近午夜時，十分鐘內開始的行程可能在明天
        var upcoming = Hub.EventsOn(now.Date).Concat(Hub.EventsOn(now.AddMinutes(10).Date));
        foreach (var ev in upcoming.Where(e => !e.IsAllDay && e.Start > now && e.Start <= now.AddMinutes(10)).ToList())
        {
            if (!sent.Add($"{ev.Id}@{ev.Start.Ticks}")) continue;
            var minutes = Math.Max(1, (int)Math.Ceiling((ev.Start - now).TotalMinutes));
            Toast.Post("行程提醒", ev.Title, $"{ev.Start:HH:mm}-{ev.End:HH:mm} · {minutes} 分鐘後開始", Palette.Event(ev), () => ShowDay?.Invoke(ev.Start.Date));
        }

        if (now.Hour >= 9 && Settings.Current.LastDueNotice?.Date != now.Date)
        {
            Settings.Current.LastDueNotice = now.Date;
            Settings.Current.Save();
            var due = Hub.Tasks.Where(t => !t.IsDone && t.DueDate?.Date <= now.Date).OrderBy(t => t.DueDate).ToList();
            if (due.Count == 0) return;
            var overdue = due.Count(t => t.IsOverdue);
            var title = overdue > 0 ? $"{due.Count} 項任務到期，其中 {overdue} 項已逾期" : $"今天有 {due.Count} 項任務截止";
            var names = string.Join("、", due.Take(3).Select(t => t.Title)) + (due.Count > 3 ? $" 等 {due.Count} 項" : "");
            Toast.Post("截止提醒", title, names, Palette.Res(overdue > 0 ? "Error" : "Yellow"), () => ShowDay?.Invoke(now.Date));
        }
    }

    public static void Test() =>
        Toast.Post("測試通知", "通知會像這樣出現在右下角", "行程開始前 10 分鐘，以及每天早上 9 點後的截止提醒。", Palette.Res("Accent"));
}

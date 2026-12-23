using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace DeskHub;

// 工作站各頁共用的小零件；樣式都在 WorkspaceTheme.xaml。
static class Ui
{
    public static ResourceDictionary Theme { get; } = new() { Source = new Uri("/DeskHub;component/WorkspaceTheme.xaml", UriKind.Relative) };

    static readonly string[] SyncedKeys =
    [
        "Text", "Subtle", "Faint", "PanelBorder", "Divider",
        "CardBrush", "CardBorder", "CardHover", "InputBg", "OutlineVariant",
        "DialogPanel", "DialogCard", "Accent", "AccentText", "AccentSoft",
        "Blue", "BlueSoft", "Green", "Purple", "PurpleSoft", "PurpleText",
        "Yellow", "YellowText", "Error", "ErrorSoft", "DoneCardBg",
        "BadgeMutedBg", "ChipMutedBg", "WellBg", "ProgressCardText",
        "AppFontFamily", "CardCornerRadius", "ControlCornerRadius", "PillCornerRadius",
    ];

    static Ui() => SyncFromAppTheme();

    // 將桌面主題資源同步到工作站彈窗與其選單／對話框，讓 9 款主題完全一致
    public static void SyncFromAppTheme()
    {
        var appRes = Application.Current?.Resources;
        if (appRes == null) return;

        foreach (var key in SyncedKeys)
        {
            if (appRes.Contains(key))
                Theme[key] = appRes[key];
        }

        // 工作站底色與側欄使用 DialogPanel / DialogCard（即使在全透明 HUD 主題下也保有清晰的深色不透明底）
        if (appRes["DialogPanel"] is Brush baseBrush) Theme["WsBase"] = baseBrush;
        if (appRes["DialogCard"] is Brush railBrush) Theme["WsRail"] = railBrush;

        if (appRes["DialogCard"] is SolidColorBrush cardScb)
        {
            var c = cardScb.Color;
            var floatBg = new SolidColorBrush(Color.FromArgb(0xF2, c.R, c.G, c.B));
            floatBg.Freeze();
            Theme["WsFloatBg"] = floatBg;
        }
        else if (appRes["DialogPanel"] is Brush fallbackFloat)
        {
            Theme["WsFloatBg"] = fallbackFloat;
        }

        // 進行中卡片底色：在 DialogCard 上疊一層淡淡的 Accent，淺色深色都自然協調
        if (appRes["DialogCard"] is SolidColorBrush baseCard && appRes["Accent"] is SolidColorBrush accentScb)
        {
            var b = baseCard.Color;
            var a = accentScb.Color;
            const double t = 0.16;
            var mixed = new SolidColorBrush(Color.FromRgb(
                (byte)Math.Round(b.R + (a.R - b.R) * t),
                (byte)Math.Round(b.G + (a.G - b.G) * t),
                (byte)Math.Round(b.B + (a.B - b.B) * t)));
            mixed.Freeze();
            Theme["WsDoingBg"] = mixed;
        }
        else if (appRes["AccentSoft"] is Brush accentSoft)
        {
            Theme["WsDoingBg"] = accentSoft;
        }
    }

    public static Brush Res(string key) => (Brush)Theme[key];
    public static Style Style(string key) => (Style)Theme[key];

    public static TextBlock Glyph(string glyph, double size = 14, Brush? color = null) => new()
    {
        Text = glyph,
        FontFamily = (FontFamily)Theme["GlyphFont"],
        FontSize = size,
        Foreground = color ?? Res("Subtle"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static Button Btn(string? text, string? glyph, Action onClick, string style = "WsPill", string? tip = null)
    {
        var button = new Button { Style = Style(style), ToolTip = tip };
        if (text == null) button.Padding = new Thickness(0);
        AutomationProperties.SetName(button, text ?? tip ?? "");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        void Add(TextBlock t)
        {
            t.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Button.Foreground)) { Source = button });
            row.Children.Add(t);
        }
        if (glyph != null)
        {
            var g = Glyph(glyph, 13);
            if (text != null) g.Margin = new Thickness(0, 0, 7, 0);
            Add(g);
        }
        if (text != null) Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        button.Content = row;
        button.Click += (_, _) => onClick();
        return button;
    }

    // 浮在內容上的工具列／面板底板
    public static Border Float(UIElement child, double radius = 21, double pad = 5)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = new Thickness(pad),
            Child = child,
        };
        border.SetResourceReference(Border.BackgroundProperty, "WsFloatBg");
        border.SetResourceReference(Border.BorderBrushProperty, "OutlineVariant");
        return border;
    }

    public static Border Separator()
    {
        var line = new Border { Width = 1, Height = 18, Margin = new Thickness(6, 0, 6, 0) };
        line.SetResourceReference(Border.BackgroundProperty, "OutlineVariant");
        return line;
    }

    // 四個角落的隱形縮放區：滑鼠移過去變成縮放游標，拖曳就改大小。resize 收到（左緣是否跟著動、上緣是否跟著動、寬變化、高變化）。
    public static void Corners(Grid host, Action<double, double, double, double> resize, Action done)
    {
        foreach (var (x, y) in new[] { (-1, -1), (1, -1), (-1, 1), (1, 1) })
        {
            var corner = new System.Windows.Controls.Primitives.Thumb
            {
                Style = Style("WsCorner"),
                Cursor = x == y ? System.Windows.Input.Cursors.SizeNWSE : System.Windows.Input.Cursors.SizeNESW,
                HorizontalAlignment = x < 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = y < 0 ? VerticalAlignment.Top : VerticalAlignment.Bottom,
            };
            corner.DragDelta += (_, e) => resize(x < 0 ? 1 : 0, y < 0 ? 1 : 0, x * e.HorizontalChange, y * e.VerticalChange);
            corner.DragCompleted += (_, _) => done();
            host.Children.Add(corner);
        }
    }

    public static ContextMenu Menu(string? title = null)
    {
        var menu = new ContextMenu();
        menu.Resources.MergedDictionaries.Add(Theme);
        if (title != null)
            menu.Items.Add(new MenuItem { Header = title, IsEnabled = false, FontSize = 11.5, Foreground = Res("Faint") });
        return menu;
    }

    public static MenuItem Item(this ItemsControl menu, string text, string glyph, Action onClick, bool danger = false, string keys = "")
    {
        var color = Res(danger ? "Error" : "Text");
        var item = new MenuItem { Header = text, Foreground = color, Icon = Glyph(glyph, 14, danger ? color : null), InputGestureText = keys };
        item.Click += (_, _) => onClick();
        menu.Items.Add(item);
        return item;
    }
}

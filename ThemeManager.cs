using System.Windows;
using System.Windows.Media;

namespace DeskHub;

// 主題內容在 DeskHub.Core\themes.json 與資料夾 themes\；這裡負責變成 WPF 資源。
static class ThemeManager
{
    static List<Theme>? all;

    public static IReadOnlyList<Theme> All => all ??= [.. ThemeFiles.BuiltIn, .. ThemeFiles.ReadCustom().Themes];

    // 主題檔有變動時呼叫，下次用到再重讀。
    public static void Reload() => all = null;

    public static Theme Current => All.FirstOrDefault(t => t.Id == Settings.Current.Theme) ?? All[0];

    public static void ApplyCurrent() => Apply(Current);

    public static void Apply(string themeId)
    {
        var theme = All.FirstOrDefault(t => t.Id == themeId) ?? All[0];
        Apply(theme);
    }

    public static void Apply(Theme theme)
    {
        var d = Application.Current.Resources;
        theme.ApplyResources(d);

        ApplyAccent(d, Settings.Current.AccentOverride);

        Ui.SyncFromAppTheme();
    }

    public static bool TryParseColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color c)
            {
                color = c;
                return true;
            }
        }
        catch { }
        return false;
    }

    static Rgba Rgba(Color c) => new(c.A, c.R, c.G, c.B);
    public static double Contrast(Color a, Color b) => Rgba(a).Contrast(Rgba(b));

    static Color Mix(Color from, Color to, double t) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * t),
        (byte)Math.Round(from.G + (to.G - from.G) * t),
        (byte)Math.Round(from.B + (to.B - from.B) * t));

    // 強調色也用來當文字和按鈕底色。跟底色太接近時往同色相的深色（淺色主題）或白（深色主題）調到對比 4.5。
    public static void ApplyAccent(ResourceDictionary d, string? custom)
    {
        if (d["Accent"] is not SolidColorBrush own || d["DialogPanel"] is not SolidColorBrush panel) return;
        var isCustom = TryParseColor(custom, out var wanted);
        if (!isCustom) wanted = own.Color;
        wanted.A = 255; // 透明的強調色等於看不見
        var page = panel.Color;
        Color Over(Color top) => Mix(page, top, top.A / 255.0);
        var grounds = new[] { "DialogPanel", "DialogCard", "CardBrush" }.Select(k => d[k]).OfType<SolidColorBrush>().Select(b => Over(b.Color)).ToList();
        var isLight = Rgba(page).Luminance() > 0.18;
        var softAlpha = isLight ? 0x22 : 0x2E;

        var (low, high) = (Math.Min(wanted.R, Math.Min(wanted.G, wanted.B)), Math.Max(wanted.R, Math.Max(wanted.G, wanted.B)));
        byte Deep(byte v) => high == low ? (byte)0 : (byte)((v - low) * 0x60 / (high - low)); // 去掉灰的成分，加深後才不會混濁
        var target = isLight ? Color.FromRgb(Deep(wanted.R), Deep(wanted.G), Deep(wanted.B)) : Colors.White;

        var accent = wanted;
        for (var step = 1; step <= 50; step++)
        {
            var ok = grounds.All(g => Contrast(accent, g) >= 4.5) && (!isCustom || Contrast(accent, Mix(page, accent, softAlpha / 255.0)) >= 4.5);
            if (ok) break;
            accent = Mix(wanted, target, step / 50.0);
        }
        if (!isCustom && accent == own.Color) return;

        var ink = Color.FromRgb(0x18, 0x18, 0x1B);
        d["Accent"] = Solid(accent);
        d["AccentText"] = Solid(Contrast(Colors.White, accent) >= 4.5 ? Colors.White : ink);
        if (!isCustom) return;
        d["AccentSoft"] = Solid(Color.FromArgb((byte)softAlpha, accent.R, accent.G, accent.B));
        d["InputBorderBrush"] = Solid(accent);
    }

    static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static Brush Brush(string key) =>
        Application.Current.Resources[key] as Brush ?? Brushes.Transparent;

    public static CornerRadius Radius(string key) =>
        Application.Current.Resources[key] is CornerRadius r ? r : new CornerRadius(10);

    // 依 DialogPanel 亮度判斷目前主題為淺色或深色（用於便利貼配色與點陣透明度微調）
    public static bool IsLightTheme()
    {
        if (Application.Current.Resources["DialogPanel"] is SolidColorBrush scb)
        {
            var c = scb.Color;
            var lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            return lum > 145;
        }
        return false;
    }

    // 依目前主題動態產生點陣網格畫布背景（深色／淺色／像素／粉彩皆自動貼合）
    public static DrawingBrush CreateDotGridBrush()
    {
        var bg = Brush("DialogPanel");
        Color dotColor = Color.FromArgb(0x38, 0x88, 0x88, 0xA0);
        if (Application.Current.Resources["Faint"] is SolidColorBrush faintBrush)
        {
            var fc = faintBrush.Color;
            dotColor = Color.FromArgb(IsLightTheme() ? (byte)0x55 : (byte)0x42, fc.R, fc.G, fc.B);
        }
        var dotBrush = new SolidColorBrush(dotColor);
        dotBrush.Freeze();

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(bg, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
        group.Children.Add(new GeometryDrawing(dotBrush, null, new EllipseGeometry(new Point(12, 12), 1.15, 1.15)));

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 24, 24),
            ViewportUnits = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }

    static Color ToColor(Rgba c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    static Brush ToBrush(string value)
    {
        if (DeskHub.Rgba.Parse(value) is { } solid) return Solid(ToColor(solid));
        var (from, to, angle) = DeskHub.Rgba.ParseGradient(value)!.Value; // 讀檔時已經驗證過
        var brush = new LinearGradientBrush(ToColor(from), ToColor(to), angle);
        brush.Freeze();
        return brush;
    }

    public static void ApplyResources(this Theme theme, ResourceDictionary d)
    {
        foreach (var (key, value) in theme.Colors) d[key] = ToBrush(value);
        foreach (var (key, value) in theme.Radius) d[char.ToUpperInvariant(key[0]) + key[1..] + "CornerRadius"] = new CornerRadius(value);
        d["PanelBorderThickness"] = new Thickness(theme.BorderWidth);
        d["AppFontFamily"] = new FontFamily(theme.Font);
    }
}

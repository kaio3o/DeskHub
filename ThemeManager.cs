using System.Windows;
using System.Windows.Media;

namespace DeskHub;

sealed record ThemeSwatch(string Hex);

sealed record ThemeSpec(
    string Id,
    string Name,
    string Subtitle,
    string Category,
    string[] Swatches,
    Action<ResourceDictionary> ApplyResources,
    bool IsTransparentHud = false,
    bool IsPixel = false);

static class ThemeManager
{
    public const string DefaultThemeId = "plum";

    public static readonly IReadOnlyList<ThemeSpec> All =
    [
        // === 四大風格樣式 (4-Style Showcase) ===
        new ThemeSpec(
            Id: "plum",
            Name: "皇家紫金毛玻璃",
            Subtitle: "預設深色玻璃 · 16px 圓角",
            Category: "風格樣式",
            Swatches: ["#2B0B36", "#E6AF58", "#9333EA"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#F7F1FA",
                    subtle: "#CCB8D6",
                    faint: "#8A7196",
                    panelBorder: "#44E6AF58",
                    divider: "#28E6AF58",
                    columnBrush: "#40000000",
                    columnBorder: "#14FFFFFF",
                    cardBrush: "#A62D0E38",
                    cardBorder: "#24E6AF58",
                    cardHover: "#CC3B154A",
                    inputBg: "#BF0F0414",
                    outlineVariant: "#58405F",
                    dialogPanel: "#26122E",
                    dialogCard: "#33193D",
                    accent: "#E6AF58",
                    accentText: "#1B0722",
                    accentSoft: "#2EE6AF58",
                    blue: "#64B5F6",
                    blueSoft: "#2264B5F6",
                    green: "#34D399",
                    purple: "#9333EA",
                    purpleSoft: "#43306A",
                    purpleText: "#D9C6FF",
                    yellow: "#FFF200",
                    yellowText: "#1B0722",
                    error: "#FF7A85",
                    errorSoft: "#4A2632",
                    googlePillText: "#90CAF9",
                    googlePillBorder: "#4564B5F6",
                    dueBtnBg: "#3A2C26",
                    doneCardBg: "#18FFFFFF",
                    badgeMutedBg: "#1AFFFFFF",
                    chipMutedBg: "#26FFFFFF",
                    leftPanelBg: "#2E0F0414",
                    wellBg: "#850F0414",
                    progressCardText: "#F7F1FA");

                d["RootBackground"] = Linear("#E82B0B36", "#EB1B0722", 145);
                d["ProgressCardBackground"] = Linear("#32E6AF58", "#B83A1048", 145);
                d["InputBorderBrush"] = Linear("#E6AF58", "#C9965A", 0);
                SetGeometry(d, root: 16, card: 10, col: 12, ctrl: 8, day: 7, pill: 14, border: 1,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            }),

        new ThemeSpec(
            Id: "kawaii",
            Name: "溫柔粉彩手帳風",
            Subtitle: "淺色觸感紙張 · 22px 圓角",
            Category: "風格樣式",
            Swatches: ["#FFFBF7", "#FF8FA3", "#FFD166"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#4A3539",
                    subtle: "#8C6B72",
                    faint: "#B8989E",
                    panelBorder: "#F4CBD3",
                    divider: "#F4CBD3",
                    columnBrush: "#99FFF0F3",
                    columnBorder: "#F6D8DE",
                    cardBrush: "#FFFFFFFF",
                    cardBorder: "#F4CBD3",
                    cardHover: "#FFF5F7",
                    inputBg: "#FFFFFFFF",
                    outlineVariant: "#F4CBD3",
                    dialogPanel: "#FFFBF7",
                    dialogCard: "#FFF2F4",
                    accent: "#FF8FA3",
                    accentText: "#FFFFFF",
                    accentSoft: "#FFF0F3",
                    blue: "#56B4E9",
                    blueSoft: "#E8F6FD",
                    green: "#3BB273",
                    purple: "#FF8FA3",
                    purpleSoft: "#FFE5EA",
                    purpleText: "#4A3539",
                    yellow: "#FFD166",
                    yellowText: "#5C4310",
                    error: "#E6536C",
                    errorSoft: "#FFE8EC",
                    googlePillText: "#2B8CBE",
                    googlePillBorder: "#BDE4F8",
                    dueBtnBg: "#FFF4D6",
                    doneCardBg: "#99FFFFFF",
                    badgeMutedBg: "#FFFFFFFF",
                    chipMutedBg: "#FFF0F3",
                    leftPanelBg: "#B8FFF2F4",
                    wellBg: "#FFFFFFFF",
                    progressCardText: "#4A3539");

                d["RootBackground"] = Solid("#EBFFFBF7");
                d["ProgressCardBackground"] = Solid("#FFF5F7");
                d["InputBorderBrush"] = Solid("#FF8FA3");
                SetGeometry(d, root: 22, card: 14, col: 16, ctrl: 12, day: 12, pill: 14, border: 2,
                    font: "Nunito, Microsoft JhengHei UI, Segoe UI");
            }),

        new ThemeSpec(
            Id: "pixel",
            Name: "復古 16 位元像素 RPG",
            Subtitle: "銳利像素邊框 · 0px 直角",
            Category: "風格樣式",
            Swatches: ["#1A1C2C", "#FFCD75", "#EF7D57"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#F4F4F4",
                    subtle: "#94B0C2",
                    faint: "#566C86",
                    panelBorder: "#566C86",
                    divider: "#3B4861",
                    columnBrush: "#F2141624",
                    columnBorder: "#3B4861",
                    cardBrush: "#FF262B44",
                    cardBorder: "#3B4861",
                    cardHover: "#FF2F3654",
                    inputBg: "#FF141624",
                    outlineVariant: "#566C86",
                    dialogPanel: "#1A1C2C",
                    dialogCard: "#262B44",
                    accent: "#FFCD75",
                    accentText: "#1A1C2C",
                    accentSoft: "#33FFCD75",
                    blue: "#41A6F6",
                    blueSoft: "#262B44",
                    green: "#38B764",
                    purple: "#38B764",
                    purpleSoft: "#262B44",
                    purpleText: "#73EFF7",
                    yellow: "#EF7D57",
                    yellowText: "#1A1C2C",
                    error: "#EF7D57",
                    errorSoft: "#3A1F28",
                    googlePillText: "#73EFF7",
                    googlePillBorder: "#41A6F6",
                    dueBtnBg: "#262B44",
                    doneCardBg: "#80262B44",
                    badgeMutedBg: "#FF262B44",
                    chipMutedBg: "#FF1A1C2C",
                    leftPanelBg: "#F2141624",
                    wellBg: "#FF262B44",
                    progressCardText: "#F4F4F4");

                d["RootBackground"] = Solid("#F51A1C2C");
                d["ProgressCardBackground"] = Solid("#FF292238");
                d["InputBorderBrush"] = Solid("#FFCD75");
                SetGeometry(d, root: 0, card: 0, col: 0, ctrl: 0, day: 0, pill: 0, border: 2,
                    font: "Cascadia Mono, Consolas, Microsoft JhengHei UI");
            },
            IsPixel: true),

        new ThemeSpec(
            Id: "m3",
            Name: "Google Material You (M3)",
            Subtitle: "色調表面層次 · 28px 圓角",
            Category: "風格樣式",
            Swatches: ["#141218", "#D0BCFF", "#FFB77C"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#E6E0E9",
                    subtle: "#CAC4D0",
                    faint: "#938F99",
                    panelBorder: "#383540",
                    divider: "#49454F",
                    columnBrush: "#FF211F26",
                    columnBorder: "#00000000",
                    cardBrush: "#FF2B2930",
                    cardBorder: "#00000000",
                    cardHover: "#FF36343B",
                    inputBg: "#FF2B2930",
                    outlineVariant: "#49454F",
                    dialogPanel: "#1D1B20",
                    dialogCard: "#2B2930",
                    accent: "#D0BCFF",
                    accentText: "#381E72",
                    accentSoft: "#FF4F378B",
                    blue: "#A8C7FA",
                    blueSoft: "#FF2B2930",
                    green: "#81C995",
                    purple: "#D0BCFF",
                    purpleSoft: "#4F378B",
                    purpleText: "#EADDFF",
                    yellow: "#FFB77C",
                    yellowText: "#4A2800",
                    error: "#F2B8B5",
                    errorSoft: "#601410",
                    googlePillText: "#A8C7FA",
                    googlePillBorder: "#00000000",
                    dueBtnBg: "#36343B",
                    doneCardBg: "#802B2930",
                    badgeMutedBg: "#FF2B2930",
                    chipMutedBg: "#FF36343B",
                    leftPanelBg: "#FF211F26",
                    wellBg: "#FF2B2930",
                    progressCardText: "#EADDFF");

                d["RootBackground"] = Solid("#F2141218");
                d["ProgressCardBackground"] = Solid("#FF4F378B");
                d["InputBorderBrush"] = Solid("#D0BCFF");
                SetGeometry(d, root: 28, card: 14, col: 16, ctrl: 14, day: 14, pill: 14, border: 1,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            }),

        // === 四大精選主題 (4-Theme Showcase) ===
        new ThemeSpec(
            Id: "ocean",
            Name: "午夜深海",
            Subtitle: "冷調深色毛玻璃",
            Category: "精選主題",
            Swatches: ["#0D1520", "#38BDF8", "#FB923C"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#F1F5F9",
                    subtle: "#CBD5E1",
                    faint: "#78889E",
                    panelBorder: "#3838BDF8",
                    divider: "#2294A3B8",
                    columnBrush: "#40000000",
                    columnBorder: "#1E94A3B8",
                    cardBrush: "#AD142234",
                    cardBorder: "#1E94A3B8",
                    cardHover: "#D11A2C44",
                    inputBg: "#C7070C14",
                    outlineVariant: "#334155",
                    dialogPanel: "#0F1826",
                    dialogCard: "#162336",
                    accent: "#38BDF8",
                    accentText: "#082F49",
                    accentSoft: "#2638BDF8",
                    blue: "#38BDF8",
                    blueSoft: "#2638BDF8",
                    green: "#2DD4BF",
                    purple: "#0284C7",
                    purpleSoft: "#1E3A5F",
                    purpleText: "#BAE6FD",
                    yellow: "#FB923C",
                    yellowText: "#1C0F06",
                    error: "#FB7185",
                    errorSoft: "#4C1D24",
                    googlePillText: "#38BDF8",
                    googlePillBorder: "#2694A3B8",
                    dueBtnBg: "#1E293B",
                    doneCardBg: "#42000000",
                    badgeMutedBg: "#1F94A3B8",
                    chipMutedBg: "#1F94A3B8",
                    leftPanelBg: "#3D070C14",
                    wellBg: "#40000000",
                    progressCardText: "#F1F5F9");

                d["RootBackground"] = Solid("#E50D1520");
                d["ProgressCardBackground"] = Linear("#2638BDF8", "#AD142234", 145);
                d["InputBorderBrush"] = Solid("#38BDF8");
                SetGeometry(d, root: 16, card: 10, col: 12, ctrl: 8, day: 7, pill: 14, border: 1,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            }),

        new ThemeSpec(
            Id: "paper",
            Name: "溫潤手札紙",
            Subtitle: "淺色半透明紙質玻璃",
            Category: "精選主題",
            Swatches: ["#F7F4EE", "#C85A32", "#D9381E"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#2B2623",
                    subtle: "#665E58",
                    faint: "#998F88",
                    panelBorder: "#242B2623",
                    divider: "#1A2B2623",
                    columnBrush: "#122B2623",
                    columnBorder: "#1A2B2623",
                    cardBrush: "#C4FFFFFF",
                    cardBorder: "#1A2B2623",
                    cardHover: "#F0FFFFFF",
                    inputBg: "#D4FFFFFF",
                    outlineVariant: "#D6CFC4",
                    dialogPanel: "#F7F4EE",
                    dialogCard: "#EFEAE0",
                    accent: "#C85A32",
                    accentText: "#FFFFFF",
                    accentSoft: "#22C85A32",
                    blue: "#2563EB",
                    blueSoft: "#1A2563EB",
                    green: "#059669",
                    purple: "#78716C",
                    purpleSoft: "#E7E2D8",
                    purpleText: "#2B2623",
                    yellow: "#D9381E",
                    yellowText: "#FFFFFF",
                    error: "#D9381E",
                    errorSoft: "#FBEAE6",
                    googlePillText: "#2563EB",
                    googlePillBorder: "#262563EB",
                    dueBtnBg: "#EFE8DC",
                    doneCardBg: "#A6FFFFFF",
                    badgeMutedBg: "#142B2623",
                    chipMutedBg: "#142B2623",
                    leftPanelBg: "#73EBE5DA",
                    wellBg: "#122B2623",
                    progressCardText: "#2B2623");

                d["RootBackground"] = Solid("#E8F7F4EE");
                d["ProgressCardBackground"] = Linear("#22C85A32", "#D4FFFFFF", 145);
                d["InputBorderBrush"] = Solid("#C85A32");
                SetGeometry(d, root: 16, card: 10, col: 12, ctrl: 8, day: 7, pill: 14, border: 1,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            }),

        new ThemeSpec(
            Id: "forest",
            Name: "森林苔蘚與鼠尾草",
            Subtitle: "有機深色毛玻璃",
            Category: "精選主題",
            Swatches: ["#111C18", "#84CC16", "#FACC15"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#F0FDF4",
                    subtle: "#BBE3CA",
                    faint: "#6E9982",
                    panelBorder: "#3884CC16",
                    divider: "#1CA7F3D0",
                    columnBrush: "#40000000",
                    columnBorder: "#1CA7F3D0",
                    cardBrush: "#AD1A2B24",
                    cardBorder: "#1CA7F3D0",
                    cardHover: "#D122382F",
                    inputBg: "#C70A120F",
                    outlineVariant: "#2D473C",
                    dialogPanel: "#13211B",
                    dialogCard: "#1B2E26",
                    accent: "#84CC16",
                    accentText: "#0F1F0A",
                    accentSoft: "#2684CC16",
                    blue: "#38BDF8",
                    blueSoft: "#2238BDF8",
                    green: "#34D399",
                    purple: "#15803D",
                    purpleSoft: "#1E3F2B",
                    purpleText: "#BBF7D0",
                    yellow: "#FACC15",
                    yellowText: "#1A1804",
                    error: "#FB7185",
                    errorSoft: "#422026",
                    googlePillText: "#38BDF8",
                    googlePillBorder: "#26A7F3D0",
                    dueBtnBg: "#1F332A",
                    doneCardBg: "#3D000000",
                    badgeMutedBg: "#1AA7F3D0",
                    chipMutedBg: "#1AA7F3D0",
                    leftPanelBg: "#400A120F",
                    wellBg: "#40000000",
                    progressCardText: "#F0FDF4");

                d["RootBackground"] = Solid("#E5111C18");
                d["ProgressCardBackground"] = Linear("#2484CC16", "#AD1A2B24", 145);
                d["InputBorderBrush"] = Solid("#84CC16");
                SetGeometry(d, root: 16, card: 10, col: 12, ctrl: 8, day: 7, pill: 14, border: 1,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            }),

        new ThemeSpec(
            Id: "obsidian",
            Name: "極簡黑曜石",
            Subtitle: "高對比單色系",
            Category: "精選主題",
            Swatches: ["#121214", "#F4F4F5", "#F43F5E"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#F4F4F5",
                    subtle: "#C4C4CC",
                    faint: "#71717A",
                    panelBorder: "#2EF4F4F5",
                    divider: "#1AF4F4F5",
                    columnBrush: "#47000000",
                    columnBorder: "#1AF4F4F5",
                    cardBrush: "#B8202024",
                    cardBorder: "#1AF4F4F5",
                    cardHover: "#DB2A2A30",
                    inputBg: "#CC0A0A0C",
                    outlineVariant: "#3F3F46",
                    dialogPanel: "#161618",
                    dialogCard: "#222226",
                    accent: "#F4F4F5",
                    accentText: "#121214",
                    accentSoft: "#1AF4F4F5",
                    blue: "#60A5FA",
                    blueSoft: "#1A60A5FA",
                    green: "#34D399",
                    purple: "#52525B",
                    purpleSoft: "#27272A",
                    purpleText: "#E4E4E7",
                    yellow: "#F43F5E",
                    yellowText: "#FFFFFF",
                    error: "#F43F5E",
                    errorSoft: "#4C1D24",
                    googlePillText: "#60A5FA",
                    googlePillBorder: "#26F4F4F5",
                    dueBtnBg: "#27272A",
                    doneCardBg: "#0AFFFFFF",
                    badgeMutedBg: "#14FFFFFF",
                    chipMutedBg: "#14FFFFFF",
                    leftPanelBg: "#470A0A0C",
                    wellBg: "#47000000",
                    progressCardText: "#F4F4F5");

                d["RootBackground"] = Solid("#E8121214");
                d["ProgressCardBackground"] = Linear("#1AF4F4F5", "#B8202024", 145);
                d["InputBorderBrush"] = Solid("#F4F4F5");
                SetGeometry(d, root: 16, card: 10, col: 12, ctrl: 8, day: 7, pill: 14, border: 1,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            }),

        // === Rainmeter 全透明桌面 HUD ===
        new ThemeSpec(
            Id: "rainmeter",
            Name: "Rainmeter 全透明 HUD",
            Subtitle: "無框透明懸浮 · 煙燻卡片",
            Category: "透明 HUD",
            Swatches: ["#0C0E12", "#E6AF58", "#38BDF8"],
            ApplyResources: d =>
            {
                SetColors(d,
                    text: "#FFFFFF",
                    subtle: "#DCE2EA",
                    faint: "#9AA5B4",
                    panelBorder: "#00000000",
                    divider: "#28FFFFFF",
                    columnBrush: "#00000000",
                    columnBorder: "#00000000",
                    cardBrush: "#780C0E12",
                    cardBorder: "#1CFFFFFF",
                    cardHover: "#990C0E12",
                    inputBg: "#940C0E12",
                    outlineVariant: "#38FFFFFF",
                    dialogPanel: "#181B22",
                    dialogCard: "#222630",
                    accent: "#E6AF58",
                    accentText: "#1B0722",
                    accentSoft: "#38E6AF58",
                    blue: "#38BDF8",
                    blueSoft: "#6B0C0E12",
                    green: "#34D399",
                    purple: "#E6AF58",
                    purpleSoft: "#38E6AF58",
                    purpleText: "#FFFFFF",
                    yellow: "#FFF200",
                    yellowText: "#1B0722",
                    error: "#FF7A85",
                    errorSoft: "#594A1E26",
                    googlePillText: "#FFFFFF",
                    googlePillBorder: "#6B38BDF8",
                    dueBtnBg: "#590C0E12",
                    doneCardBg: "#590C0E12",
                    badgeMutedBg: "#660C0E12",
                    chipMutedBg: "#22FFFFFF",
                    leftPanelBg: "#00000000",
                    wellBg: "#7A0C0E12",
                    progressCardText: "#FFFFFF");

                // 微弱透明底讓解鎖移動或空白處點擊仍可命中，不影響全透明視覺
                d["RootBackground"] = Solid("#05000000");
                d["ProgressCardBackground"] = Solid("#850C0E12");
                d["InputBorderBrush"] = Solid("#E6AF58");
                SetGeometry(d, root: 16, card: 10, col: 10, ctrl: 8, day: 12, pill: 14, border: 0,
                    font: "Segoe UI Variable, Segoe UI, Microsoft JhengHei UI");
            },
            IsTransparentHud: true),
    ];

    public static ThemeSpec Current =>
        All.FirstOrDefault(t => t.Id == Settings.Current.Theme) ?? All[0];

    public static void ApplyCurrent() => Apply(Current);

    public static void Apply(string themeId)
    {
        var spec = All.FirstOrDefault(t => t.Id == themeId) ?? All[0];
        Apply(spec);
    }

    public static void Apply(ThemeSpec spec)
    {
        var d = Application.Current.Resources;
        spec.ApplyResources(d);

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

    static double Luminance(Color c)
    {
        static double Linear(byte v) => v / 255.0 is var x && x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    public static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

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
        var isLight = Luminance(page) > 0.18;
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

    static SolidColorBrush Solid(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    static LinearGradientBrush Linear(string hex1, string hex2, double angle)
    {
        var b = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(hex1),
            (Color)ColorConverter.ConvertFromString(hex2),
            angle);
        b.Freeze();
        return b;
    }

    static void SetColors(
        ResourceDictionary d,
        string text, string subtle, string faint,
        string panelBorder, string divider,
        string columnBrush, string columnBorder,
        string cardBrush, string cardBorder, string cardHover,
        string inputBg, string outlineVariant,
        string dialogPanel, string dialogCard,
        string accent, string accentText, string accentSoft,
        string blue, string blueSoft, string green,
        string purple, string purpleSoft, string purpleText,
        string yellow, string yellowText,
        string error, string errorSoft,
        string googlePillText, string googlePillBorder,
        string dueBtnBg, string doneCardBg,
        string badgeMutedBg, string chipMutedBg,
        string leftPanelBg, string wellBg,
        string progressCardText)
    {
        d["Text"] = Solid(text);
        d["Subtle"] = Solid(subtle);
        d["Faint"] = Solid(faint);
        d["PanelBorder"] = Solid(panelBorder);
        d["Divider"] = Solid(divider);
        d["ColumnBrush"] = Solid(columnBrush);
        d["ColumnBorder"] = Solid(columnBorder);
        d["CardBrush"] = Solid(cardBrush);
        d["CardBorder"] = Solid(cardBorder);
        d["CardHover"] = Solid(cardHover);
        d["InputBg"] = Solid(inputBg);
        d["OutlineVariant"] = Solid(outlineVariant);
        d["DialogPanel"] = Solid(dialogPanel);
        d["DialogCard"] = Solid(dialogCard);
        d["Accent"] = Solid(accent);
        d["AccentText"] = Solid(accentText);
        d["AccentSoft"] = Solid(accentSoft);
        d["Blue"] = Solid(blue);
        d["BlueSoft"] = Solid(blueSoft);
        d["Green"] = Solid(green);
        d["Purple"] = Solid(purple);
        d["PurpleSoft"] = Solid(purpleSoft);
        d["PurpleText"] = Solid(purpleText);
        d["Yellow"] = Solid(yellow);
        d["YellowText"] = Solid(yellowText);
        d["Error"] = Solid(error);
        d["ErrorSoft"] = Solid(errorSoft);
        d["GooglePillText"] = Solid(googlePillText);
        d["GooglePillBorder"] = Solid(googlePillBorder);
        d["DueBtnBg"] = Solid(dueBtnBg);
        d["DoneCardBg"] = Solid(doneCardBg);
        d["BadgeMutedBg"] = Solid(badgeMutedBg);
        d["ChipMutedBg"] = Solid(chipMutedBg);
        d["LeftPanelBg"] = Solid(leftPanelBg);
        d["WellBg"] = Solid(wellBg);
        d["ProgressCardText"] = Solid(progressCardText);
    }

    static void SetGeometry(
        ResourceDictionary d,
        double root, double card, double col, double ctrl, double day, double pill, double border,
        string font)
    {
        d["RootCornerRadius"] = new CornerRadius(root);
        d["CardCornerRadius"] = new CornerRadius(card);
        d["ColumnCornerRadius"] = new CornerRadius(col);
        d["ControlCornerRadius"] = new CornerRadius(ctrl);
        d["DayCornerRadius"] = new CornerRadius(day);
        d["PillCornerRadius"] = new CornerRadius(pill);
        d["PanelBorderThickness"] = new Thickness(border);
        d["AppFontFamily"] = new FontFamily(font);
    }
}

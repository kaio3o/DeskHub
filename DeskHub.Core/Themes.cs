using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskHub;

// 一款主題。Colors 與 Radius 的鍵名見 ThemeKeys。
sealed class Theme
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Category { get; set; } = "";
    public string? BasedOn { get; set; } // 自訂主題以哪一款內建主題為底；檔案裡沒寫的值都從它來
    public bool IsTransparentHud { get; set; }
    public string[] Swatches { get; set; } = []; // 設定視窗卡片上的三個色點
    public Dictionary<string, string> Colors { get; set; } = [];
    public Dictionary<string, double> Radius { get; set; } = [];
    public double BorderWidth { get; set; }
    public string Font { get; set; } = "";
}

static class ThemeKeys
{
    // 鍵名就是 XAML 資源名稱。
    public static readonly (string Key, string About)[] Colors =
    [
        ("Text", "主要文字"), ("Subtle", "次要文字"), ("Faint", "最淡的文字與點陣"),
        ("PanelBorder", "視窗與面板外框"), ("Divider", "分隔線"),
        ("ColumnBrush", "桌面看板欄底色"), ("ColumnBorder", "桌面看板欄外框"),
        ("CardBrush", "卡片底色"), ("CardBorder", "卡片外框"), ("CardHover", "卡片滑過底色"),
        ("InputBg", "輸入框底色"), ("OutlineVariant", "次要外框與白板連線"),
        ("DialogPanel", "工作站與對話框底色，必須不透明；它的明暗決定是淺色或深色主題"), ("DialogCard", "工作站側欄與浮動工具列底色，必須不透明"),
        ("Accent", "強調色；和底色對比不足時程式會自動調整。更換時通常要一起改 AccentText、AccentSoft、PanelBorder、ProgressCardBackground、InputBorderBrush"), ("AccentText", "強調色上的文字"), ("AccentSoft", "淡強調底色"),
        ("Blue", "行程與資訊"), ("BlueSoft", "Google 按鈕底色"), ("Green", "已完成"),
        ("Purple", "標籤圖示"), ("PurpleSoft", "標籤底色"), ("PurpleText", "標籤文字"),
        ("Yellow", "截止日與待辦池標記"), ("YellowText", "Yellow 與 Blue 標籤上的文字"),
        ("Error", "逾期與錯誤"), ("ErrorSoft", "逾期標籤底色"),
        ("GooglePillText", "Google 按鈕文字"), ("GooglePillBorder", "Google 按鈕外框"),
        ("DueBtnBg", "截止日按鈕底色"), ("DoneCardBg", "已完成卡片底色"),
        ("BadgeMutedBg", "一般徽章底色"), ("ChipMutedBg", "一般標籤底色"),
        ("LeftPanelBg", "桌面視窗左側面板底色"), ("WellBg", "左側月曆等內嵌區塊底色"),
        ("ProgressCardText", "進行中卡片的文字"),
        ("RootBackground", "桌面視窗底色（可漸層）"), ("ProgressCardBackground", "進行中卡片底色（可漸層）"), ("InputBorderBrush", "輸入列外框（可漸層）"),
    ];

    public static readonly string[] Gradients = ["RootBackground", "ProgressCardBackground", "InputBorderBrush"];
    public static readonly string[] Opaque = ["DialogPanel", "DialogCard"];
    public static readonly string[] Radius = ["root", "card", "column", "control", "day", "pill"];
    public const int RadiusMax = 40, BorderMax = 4;
}

// "#RRGGBB" 或 "#AARRGGBB"（透明度在前，和 WPF 一致）；漸層寫成 "#色1 #色2 角度"。
readonly partial record struct Rgba(byte A, byte R, byte G, byte B)
{
    [GeneratedRegex("^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex Hex();

    public static Rgba? Parse(string text)
    {
        if (!Hex().IsMatch(text)) return null;
        var v = uint.Parse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new(text.Length == 7 ? (byte)255 : (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public static (Rgba From, Rgba To, double Angle)? ParseGradient(string text) =>
        text.Split(' ') is [var a, var b, var angle] && Parse(a) is { } from && Parse(b) is { } to
        && int.TryParse(angle, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var degrees) && degrees is >= -360 and <= 360
            ? (from, to, degrees) : null;

    public double Luminance()
    {
        static double Linear(byte v) => v / 255.0 is var x && x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);
    }

    public double Contrast(Rgba other)
    {
        var (x, y) = (Luminance(), other.Luminance());
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    // 半透明的顏色疊在底色上實際看到的樣子。
    public Rgba Over(Rgba page)
    {
        var t = A / 255.0;
        byte Mix(byte top, byte under) => (byte)Math.Round(under + (top - under) * t);
        return new(255, Mix(R, page.R), Mix(G, page.G), Mix(B, page.B));
    }
}

// 內建主題在內嵌的 themes.json；自訂主題是資料夾 themes\ 裡一檔一款，檔名就是 ID。
static partial class ThemeFiles
{
    public const string DefaultId = "plum";
    public const string CustomCategory = "自訂主題";

    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static string Dir => Path.Combine(DataDir.Dir, "themes");

    public static readonly IReadOnlyList<Theme> BuiltIn = ReadBuiltIn();

    static List<Theme> ReadBuiltIn()
    {
        using var stream = typeof(ThemeFiles).Assembly.GetManifestResourceStream("themes.json")!;
        return JsonSerializer.Deserialize<List<Theme>>(stream, Options)!;
    }

    // 壞掉的檔案略過並回報，不影響其他主題。
    public static (List<Theme> Themes, List<string> Problems) ReadCustom()
    {
        var (themes, problems) = (new List<Theme>(), new List<string>());
        if (!Directory.Exists(Dir)) return (themes, problems);
        foreach (var path in Directory.GetFiles(Dir, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            var (theme, problem) = ReadFile(path);
            if (theme != null) themes.Add(theme);
            else problems.Add($"{Path.GetFileName(path)}: {problem}");
        }
        return (themes, problems);
    }

    // 讀不出可用的主題時 Theme 是 null，Problem 是原因。
    public static (Theme? Theme, string Problem) ReadFile(string path)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is not JsonObject patch) throw new JsonException("The file must contain a JSON object.");
            var id = Path.GetFileNameWithoutExtension(path);
            if (BuiltIn.Any(t => t.Id == id)) throw new JsonException("The file name is the ID of a built-in theme.");
            var basedOn = patch["basedOn"]?.GetValue<string>() ?? DefaultId;
            var theme = Merge(BuiltIn.FirstOrDefault(t => t.Id == basedOn) ?? throw new JsonException($"Unknown basedOn: {basedOn}"), patch);
            (theme.Id, theme.BasedOn, theme.Category) = (id, basedOn, CustomCategory);
            Check(theme);
            return (theme, "");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or ToolException or IOException or UnauthorizedAccessException)
        {
            return (null, e.Message);
        }
    }

    public static void Save(Theme theme) => AtomicFile.Write(Path.Combine(Dir, theme.Id + ".json"), JsonSerializer.Serialize(theme, Options));

    // 以 basis 為底蓋上 patch 有寫的值，回傳新的一份。
    public static Theme Merge(Theme basis, JsonObject patch)
    {
        static void Apply(JsonObject target, JsonObject changes)
        {
            foreach (var (key, value) in changes)
                if (value is JsonObject inner && target[key] is JsonObject old) Apply(old, inner);
                else target[key] = value?.DeepClone();
        }
        var merged = (JsonObject)JsonSerializer.SerializeToNode(basis, Options)!;
        Apply(merged, patch);
        var theme = merged.Deserialize<Theme>(Options)!;
        theme.Swatches = [.. new[] { "DialogPanel", "Accent", "Yellow" }.Select(k => theme.Colors.GetValueOrDefault(k, ""))];
        return theme;
    }

    [GeneratedRegex(@"^[\p{L}\p{N} ,_-]{1,200}$")]
    private static partial Regex FontList(); // 只收字型名稱，不收路徑

    // 程式會直接拿這些值去畫，有一個不合法就整份不收。
    public static void Check(Theme theme)
    {
        if (string.IsNullOrWhiteSpace(theme.Name)) throw HubTools.Invalid("name cannot be blank.");
        var keys = ThemeKeys.Colors.Select(c => c.Key).ToHashSet();
        if (theme.Colors.Keys.FirstOrDefault(k => !keys.Contains(k)) is { } unknown) throw HubTools.Invalid($"Unknown color: {unknown}");
        foreach (var key in keys)
        {
            var value = theme.Colors.GetValueOrDefault(key) ?? "";
            var gradient = ThemeKeys.Gradients.Contains(key);
            if (Rgba.Parse(value) is not { } color)
            {
                if (gradient && Rgba.ParseGradient(value) != null) continue;
                throw HubTools.Invalid($"{key} must be #RRGGBB or #AARRGGBB{(gradient ? ", or a gradient like \"#112233 #445566 145\"" : "")}: \"{value}\"");
            }
            if (color.A != 255 && ThemeKeys.Opaque.Contains(key)) throw HubTools.Invalid($"{key} must be opaque.");
        }
        if (theme.Radius.Count != ThemeKeys.Radius.Length || ThemeKeys.Radius.Any(k => !theme.Radius.TryGetValue(k, out var r) || r is not (>= 0 and <= ThemeKeys.RadiusMax)))
            throw HubTools.Invalid($"radius must have {string.Join(", ", ThemeKeys.Radius)}, each between 0 and {ThemeKeys.RadiusMax}.");
        if (theme.BorderWidth is not (>= 0 and <= ThemeKeys.BorderMax)) throw HubTools.Invalid($"borderWidth must be between 0 and {ThemeKeys.BorderMax}.");
        if (!FontList().IsMatch(theme.Font)) throw HubTools.Invalid("font must be a comma-separated list of font names.");
    }

    // 看不清楚的文字組合。Accent 不列，套用時會自動校正。
    public static List<string> ContrastProblems(Theme theme)
    {
        var page = Rgba.Parse(theme.Colors["DialogPanel"])!.Value;
        IEnumerable<Rgba> Seen(string key)
        {
            var value = theme.Colors[key];
            if (Rgba.Parse(value) is { } solid) return [solid.Over(page)];
            var (from, to, _) = Rgba.ParseGradient(value)!.Value;
            return [from.Over(page), to.Over(page)];
        }
        var problems = new List<string>();
        void Need(double least, string text, params string[] grounds)
        {
            foreach (var ground in grounds)
            {
                var ratio = Seen(ground).Min(g => Rgba.Parse(theme.Colors[text])!.Value.Over(g).Contrast(g));
                if (ratio < least) problems.Add(string.Create(CultureInfo.InvariantCulture, $"{text} on {ground}: {ratio:0.0}, should be at least {least}"));
            }
        }
        Need(4.5, "Text", "DialogPanel", "DialogCard", "CardBrush", "CardHover", "InputBg", "RootBackground");
        Need(3, "Subtle", "DialogPanel", "DialogCard", "CardBrush", "RootBackground");
        Need(4.5, "ProgressCardText", "ProgressCardBackground");
        Need(4.5, "PurpleText", "PurpleSoft");
        Need(3, "YellowText", "Yellow", "Blue");
        Need(3, "Error", "DialogPanel", "ErrorSoft");
        return problems;
    }
}

using System.IO;
using System.Text.Json;

namespace DeskHub;

record Placement(double Left, double Top, double Width, double Height);

class DailyMetric
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "次";
    public int Step { get; set; } = 1;
    public int Goal { get; set; }
    public string Icon { get; set; } = "star";
}

class Settings
{
    // The widgets that can be switched off. 細項 appears on demand, so it is not listed.
    public static readonly (string Key, string Name)[] Optional = [("todo", "待辦"), ("daily", "每日"), ("calendar", "月曆 / 週")];

    public Dictionary<string, Placement> Widgets { get; set; } = [];
    public HashSet<string> Hidden { get; set; } = [];
    public bool Locked { get; set; } = true;
    public bool LightTheme { get; set; }
    public string ThemeName { get; set; } = "";
    public double Opacity { get; set; } = 0.9;
    public string CornerOverride { get; set; } = "跟隨主題";
    public double FontScale { get; set; } = 1.0;
    public int WaterGoalMl { get; set; } = 2000;
    public int ReminderMinutes { get; set; }
    public bool MonthView { get; set; }
    public int FirstDayMode { get; set; } = 1; // 0: 依系統, 1: 週一, 2: 週日
    public int DoneLimit { get; set; } = 20;  // 0 表示不限
    public bool ConfirmDelete { get; set; } = true;
    public List<DailyMetric> DailyMetrics { get; set; } = [];
    public string GoogleClientId { get; set; } = "";
    public string GoogleClientSecret { get; set; } = "";
    public string GoogleCalendarId { get; set; } = "primary";
    public HashSet<string> GoogleVisibleCalendarIds { get; set; } = [];
    public bool GoogleSyncTodo { get; set; } = true;
    public bool GoogleShowEvents { get; set; } = true;
    public DateTime? GoogleLastSyncAt { get; set; }

    public Settings()
    {
        EnsureDailyDefaults();
    }

    public void EnsureDailyDefaults()
    {
        if (DailyMetrics.Count > 0) return;
        DailyMetrics =
        [
            new DailyMetric { Id = "water", Name = "喝水", Unit = "ml", Step = 250, Goal = WaterGoalMl, Icon = "water" },
            new DailyMetric { Id = "drinks", Name = "飲料", Unit = "杯", Step = 1, Goal = 0, Icon = "drink" },
        ];
    }

    // Refuses to hide the last widget: nothing would be left to open the settings from.
    public bool SetVisible(string key, bool visible)
    {
        if (visible) { Hidden.Remove(key); return true; }
        if (Optional.All(w => w.Key == key || Hidden.Contains(w.Key))) return false;
        Hidden.Add(key);
        return true;
    }

    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");
    public static readonly Settings Current = Load();

    static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
            if (string.IsNullOrWhiteSpace(settings.ThemeName))
                settings.ThemeName = Theme.Light;
            if (string.IsNullOrWhiteSpace(settings.CornerOverride))
                settings.CornerOverride = "跟隨主題";
            if (settings.FontScale is < 0.8 or > 1.5)
                settings.FontScale = 1.0;
            settings.EnsureDailyDefaults();
            return settings;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        // Losing a preference is not worth crashing over.
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

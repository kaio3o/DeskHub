using System.IO;
using System.Text.Json;

namespace DeskHub;

record Placement(double Left, double Top, double Width, double Height);

class Settings
{
    public Dictionary<string, Placement> Widgets { get; set; } = [];
    public Dictionary<string, Dictionary<string, Placement>> MonitorLayouts { get; set; } = [];
    public bool Locked { get; set; } = true;
    public bool ConfirmDelete { get; set; } = true;
    public bool Notify { get; set; } = true;
    public bool WorkspaceHideOnClose { get; set; } = false; // 預設關閉直接 Close() 釋放；開啟則隱藏至背景保留快取
    public string LastBoardId { get; set; } = "";
    public bool SidebarOpen { get; set; } // 工作站側邊欄上次拉開還是收起
    public string Theme { get; set; } = ThemeManager.DefaultThemeId;
    public string? AccentOverride { get; set; } // null 或空字串代表使用該主題預設強調色
    public DateTime? LastDueNotice { get; set; }
    public string GoogleClientId { get; set; } = "";
    public string GoogleClientSecret { get; set; } = "";
    public string GoogleCalendarId { get; set; } = "primary";
    public HashSet<string> GoogleVisibleCalendarIds { get; set; } = [];
    public bool GoogleSyncTodo { get; set; } = true;
    public bool GoogleShowEvents { get; set; } = true;
    public DateTime? GoogleLastSyncAt { get; set; }

    public static string GetTopologyKey()
    {
        try
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0) return "default";
            return string.Join("|", screens
                .OrderBy(s => s.Bounds.Left)
                .ThenBy(s => s.Bounds.Top)
                .Select(s => $"{s.DeviceName}:{s.Bounds.Left},{s.Bounds.Top},{s.Bounds.Width}x{s.Bounds.Height}"));
        }
        catch { return "default"; }
    }

    public Placement? GetWidgetPlacement(string key)
    {
        var topo = GetTopologyKey();
        if (MonitorLayouts.TryGetValue(topo, out var layout) && layout.TryGetValue(key, out var p))
            return p;
        return Widgets.GetValueOrDefault(key);
    }

    public void SetWidgetPlacement(string key, Placement p)
    {
        var topo = GetTopologyKey();
        if (!MonitorLayouts.TryGetValue(topo, out var layout))
            MonitorLayouts[topo] = layout = [];
        layout[key] = p;
        Widgets[key] = p;
    }

    public void ClearCurrentPlacements()
    {
        MonitorLayouts.Remove(GetTopologyKey());
        Widgets.Clear();
    }

    public static readonly string Dir =
        Environment.GetEnvironmentVariable("DESKHUB_DATA_DIR") is { Length: > 0 } customDir
            ? customDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");
    public static readonly Settings Current = Load();

    static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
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

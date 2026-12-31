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
    public bool DailyPlan { get; set; } = true;
    public DateTime? LastPlanMorning { get; set; }
    public DateTime? LastPlanEvening { get; set; }
    public string CaptureHotkey { get; set; } = QuickCapture.Hotkeys[0]; // 空字串代表不使用
    public bool WorkspaceHideOnClose { get; set; } = false; // 預設關閉直接 Close() 釋放；開啟則隱藏至背景保留快取
    public string LastBoardId { get; set; } = "";
    public bool BoardMap { get; set; } = true; // 白板右下角的小地圖
    public bool SidebarOpen { get; set; } // 工作站側邊欄上次拉開還是收起
    public int HomeDays { get; set; } = 1; // 首頁時間軸顯示幾天
    public string Theme { get; set; } = ThemeFiles.DefaultId;
    public string? AccentOverride { get; set; } // null 或空字串代表使用該主題預設強調色
    public DateTime? LastDueNotice { get; set; }
    public string GoogleClientId { get; set; } = "";
    public string GoogleClientSecret { get; set; } = "";
    public string GoogleCalendarId { get; set; } = "primary";
    public HashSet<string> GoogleVisibleCalendarIds { get; set; } = [];
    public bool GoogleSyncTodo { get; set; } = true;
    public bool GoogleShowEvents { get; set; } = true;
    public DateTime? GoogleLastSyncAt { get; set; }
    public bool BookmarkletEnabled { get; set; } // 複製書籤程式碼時才啟用，沒用到的人不必開著連接埠
    public int BookmarkletPort { get; set; } = BookmarkletServer.DefaultPort;
    public string BookmarkletToken { get; set; } = "";
    public string SyncMode { get; set; } = ""; // 空字串代表只存本機，其他見 SyncService
    public string SyncFolder { get; set; } = "";
    public bool GoogleTasksImport { get; set; } // 需要多一項授權，勾選後才要求
    public bool GitHubImport { get; set; }
    public Dictionary<string, HashSet<string>> ImportSeen { get; set; } = []; // 來源 → 看過而且還沒關閉的項目
    public Dictionary<string, string> BoardTexts { get; set; } = []; // 白板 → 文字檔路徑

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

    public static readonly string Dir = DataDir.Dir;
    static readonly string FilePath = Path.Combine(Dir, "settings.json");
    public static readonly Settings Current = Load();

    public static string? Warning { get; private set; }
    bool unread; // 原檔還在但讀不到：這次執行只用預設值，不存檔，免得蓋掉原檔

    static Settings Load() => Load(FilePath);

    internal static Settings Load(string path)
    {
        if (!File.Exists(path)) return new();
        try
        {
            try { return JsonSerializer.Deserialize<Settings>(AtomicFile.Read(path)) ?? new(); }
            catch (JsonException)
            {
                var backup = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Move(path, backup);
                Warning = "設定檔損壞，已改用預設值，原檔保留為：" + backup;
                return new();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warning = "讀不到設定檔，這次先用預設值，修改不會儲存。請重新啟動 DeskHub：" + e.Message;
            return new() { unread = true };
        }
    }

    public void Save() => Save(FilePath);

    internal void Save(string path)
    {
        if (unread) return;
        // Losing a preference is not worth crashing over.
        try
        {
            AtomicFile.Write(path, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

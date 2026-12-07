using System.IO;
using System.Text.Json;

namespace DeskHub;

class Settings
{
    public string ClientId { get; set; } = "";
    public string ListId { get; set; } = "";
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 760;
    public double Height { get; set; } = 520;

    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

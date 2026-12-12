using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskHub;

class Step
{
    public string Name { get; set; } = "";
    public bool Done { get; set; }
}

class TodoTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public int Column { get; set; } // 0 待處理, 1 進行中, 2 已完成
    public DateTime? CompletedAt { get; set; }
    public DateTime? DueDate { get; set; }
    public string Note { get; set; } = "";
    public List<Step> Steps { get; set; } = [];
    public string? GoogleEventId { get; set; }
    public string? GoogleCalendarId { get; set; }
    public DateTime? GoogleSyncedAt { get; set; }

    [JsonIgnore]
    public bool IsDone => Column == 2;
    [JsonIgnore]
    public string Summary => string.Join("　", new[]
    {
        DueDate is DateTime d ? d.ToString("M/d") : null,
        Steps.Count > 0 ? $"子任務 {Steps.Count(s => s.Done)}/{Steps.Count}" : null,
    }.OfType<string>());

    [JsonIgnore]
    public bool IsGoogleSynced => !string.IsNullOrEmpty(GoogleEventId);

    [JsonIgnore]
    public string DueLabel => DueDate is not DateTime d ? "" :
        d.Date == DateTime.Today ? "今天" :
        d.Date == DateTime.Today.AddDays(1) ? "明天" :
        !IsDone && d.Date < DateTime.Today ? $"逾期 {d:M/d}" : d.ToString("M/d");

    [JsonIgnore]
    public bool HasDue => DueDate.HasValue;

    [JsonIgnore]
    public bool IsOverdue => !IsDone && DueDate is DateTime d && d.Date < DateTime.Today;

    [JsonIgnore]
    public bool IsDueToday => !IsDone && DueDate is DateTime d && d.Date == DateTime.Today;

    [JsonIgnore]
    public string StepsLabel => Steps.Count > 0 ? $"{Steps.Count(s => s.Done)}/{Steps.Count}" : "";

    [JsonIgnore]
    public bool HasSteps => Steps.Count > 0;

    public void SetColumn(int column)
    {
        if (column == Column) return;
        Column = column;
        CompletedAt = column == 2 ? DateTime.Now : null;
    }
}

class DayLog
{
    public int WaterMl { get; set; }
    public int Drinks { get; set; }
    public Dictionary<string, int> Custom { get; set; } = [];
    public Dictionary<string, string> LastTimes { get; set; } = [];
    public string LastLog { get; set; } = "";

    public int GetValue(string id) => id switch
    {
        "water" => WaterMl,
        "drinks" => Drinks,
        _ => Custom.GetValueOrDefault(id),
    };

    public void AddValue(string id, int delta, string name = "", string unit = "")
    {
        switch (id)
        {
            case "water":
                WaterMl = Math.Max(0, WaterMl + delta);
                break;
            case "drinks":
                Drinks = Math.Max(0, Drinks + delta);
                break;
            default:
                Custom[id] = Math.Max(0, Custom.GetValueOrDefault(id) + delta);
                break;
        }
        if (delta > 0)
        {
            var now = DateTime.Now.ToString("HH:mm");
            LastTimes[id] = now;
            if (!string.IsNullOrEmpty(name))
                LastLog = $"{now} {name} +{delta}{unit}";
        }
    }
}

// One value in one local JSON file.
class JsonStore<T> where T : new()
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    readonly string path;
    public T Value { get; } = new();
    public string? Warning { get; }

    public JsonStore(string path)
    {
        this.path = path;
        if (!File.Exists(path)) return;
        // Read errors other than bad JSON propagate, so an unreadable file is never overwritten with an empty one.
        try { Value = JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new(); }
        catch (JsonException)
        {
            var backup = $"{path}.bad-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(path, backup);
            Warning = "資料檔損壞，原檔已改名保留：" + backup;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Write beside, then swap: a crash mid-write leaves the old file intact.
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(Value, Options));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

class GoogleEvent
{
    public string Id { get; set; } = "";
    public string CalendarId { get; set; } = "primary";
    public string ColorHex { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public bool IsAllDay { get; set; }
    public string HtmlLink { get; set; } = "";
    public string? DeskHubTaskId { get; set; }

    [JsonIgnore]
    public string TimeLabel => IsAllDay ? "全天" : Start.ToString("HH:mm");

    public bool OccursOn(DateTime day)
    {
        var d = day.Date;
        if (IsAllDay)
            return d >= Start.Date && d < End.Date;
        var endDate = End > Start && End.TimeOfDay == TimeSpan.Zero ? End.Date.AddDays(-1) : End.Date;
        return d >= Start.Date && d <= endDate;
    }
}

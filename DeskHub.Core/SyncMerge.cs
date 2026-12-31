using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DeskHub;

// 一筆記錄的版本。Versions 記每台裝置改過幾次，用來分辨「比較新」和「兩邊同時改」；Hash 空白代表已刪除。
class SyncVersion
{
    public string Hash { get; set; } = "";
    public Dictionary<string, int> Versions { get; set; } = [];
    public DateTime Modified { get; set; }

    [JsonIgnore]
    public bool Deleted => Hash.Length == 0;

    public bool Covers(SyncVersion other) => other.Versions.All(v => Versions.GetValueOrDefault(v.Key) >= v.Value);
}

// 遠端來的一筆：Value 是 TodoTask、NoteItem 或 SyncBoard，刪除時是 null。
sealed record SyncRecord(string Key, SyncVersion Version, object? Value);

// 白板連同索引裡的「已收起」一起同步。
sealed class SyncBoard
{
    public BoardData Board { get; set; } = new();
    public bool Shelved { get; set; }
}

static class SyncMerge
{
    // 不管誰先誰後結果都一樣，各台裝置才會得到相同內容。Lost 是同時修改時沒被採用、內容又不同的那份。
    public static (SyncVersion Result, SyncVersion? Lost) Merge(SyncVersion mine, SyncVersion theirs)
    {
        var (newer, older) = (mine.Covers(theirs), theirs.Covers(mine));
        if (newer && (!older || mine.Hash == theirs.Hash)) return (mine, null);
        if (older && !newer) return (theirs, null);

        var win = Beats(mine, theirs) ? mine : theirs;
        var lose = win == mine ? theirs : mine;
        var versions = mine.Versions.Keys.Union(theirs.Versions.Keys)
            .ToDictionary(k => k, k => Math.Max(mine.Versions.GetValueOrDefault(k), theirs.Versions.GetValueOrDefault(k)));
        return (new SyncVersion { Hash = win.Hash, Versions = versions, Modified = win.Modified }, lose.Deleted || lose.Hash == win.Hash ? null : lose);
    }

    static bool Beats(SyncVersion a, SyncVersion b) =>
        a.Deleted != b.Deleted ? b.Deleted // 一邊刪、一邊改：保留修改的
        : a.Modified != b.Modified ? a.Modified > b.Modified
        : string.CompareOrdinal(a.Hash, b.Hash) >= 0;
}

// 記錄內容和 JSON 之間的轉換，以及用來比對的雜湊。
static class SyncContent
{
    static readonly JsonSerializerOptions Plain = new(DataJson.Options) { WriteIndented = false };
    static readonly JsonSerializerOptions Stable = new(Plain) { Converters = { new UtcConverter() } };

    public static string KeyOf(object value) => value switch
    {
        TodoTask t => "task:" + t.Id,
        NoteItem n => "note:" + n.Id,
        SyncBoard b => "board:" + b.Board.Id,
        _ => throw new ArgumentException(value.GetType().Name),
    };

    public static string HashOf(object? value) => value == null ? "" : DataDir.Sha256Hex(ToJson(value, Stable).ToJsonString(Plain), 32);

    public static JsonNode Write(object value) => ToJson(value, Plain);

    // 只拿掉每台電腦各自的欄位
    static JsonObject ToJson(object value, JsonSerializerOptions options)
    {
        var json = (JsonObject)JsonSerializer.SerializeToNode(value, value.GetType(), options)!;
        if (value is TodoTask) json.Remove(nameof(TodoTask.GoogleSyncedAt));
        if (json[nameof(SyncBoard.Board)] is JsonObject board)
            foreach (var name in new[] { nameof(BoardData.ViewportX), nameof(BoardData.ViewportY), nameof(BoardData.Zoom), nameof(BoardData.UpdatedAt) }) board.Remove(name);
        return json;
    }

    // 不認得或對不上的回傳 null。白板 ID 會變成檔名，只收安全的字元，也不能蓋到 boards\index.json。
    public static object? Read(string key, JsonNode? data)
    {
        try
        {
            object? value = key.Split(':')[0] switch
            {
                "task" => data.Deserialize<TodoTask>(Plain),
                "note" => data.Deserialize<NoteItem>(Plain),
                "board" => data.Deserialize<SyncBoard>(Plain),
                _ => null,
            };
            if (value == null || KeyOf(value) != key) return null;
            if (value is SyncBoard { Board: var b } && (!BoardFiles.IsSafeId(b.Id) || b.Nodes == null || b.Edges == null)) return null;
            return value is TodoTask { Steps: null } or TodoTask { Attachments: null } ? null : value;
        }
        catch (JsonException) { return null; }
    }

    // 沒被採用的那份要不要另外留著：只有位置、顏色不同時不留。
    public static object? CopyOfLost(object lost, object? kept)
    {
        var id = HashOf(lost); // 由內容決定，重做一次或兩台各做一次都只會有一份
        switch (lost)
        {
            case TodoTask t:
                if (kept is TodoTask k && Text(t) == Text(k)) return null;
                var task = JsonSerializer.Deserialize<TodoTask>(JsonSerializer.Serialize(t, Plain), Plain)!;
                (task.Id, task.GoogleEventId, task.GoogleCalendarId, task.GoogleSyncedAt, task.GoogleSyncedDue) = (id, null, null, null, null);
                return task;
            case NoteItem n:
                if (kept is NoteItem m && (n.Title, n.Content) == (m.Title, m.Content)) return null;
                var note = JsonSerializer.Deserialize<NoteItem>(JsonSerializer.Serialize(n, Plain), Plain)!;
                note.Id = id;
                return note;
            case SyncBoard b:
                static string Drawing(BoardData x) => JsonSerializer.Serialize(new { x.Nodes, x.Edges }, Plain);
                if (kept is SyncBoard s && Drawing(b.Board) == Drawing(s.Board)) return null;
                var board = JsonSerializer.Deserialize<BoardData>(JsonSerializer.Serialize(b.Board, Plain), Plain)!;
                (board.Id, board.Name, board.ParentBoardId) = (id, $"{board.Name}（衝突副本）", null);
                foreach (var node in board.Nodes) node.ChildBoardId = null; // 子白板仍屬於原本那塊，刪除副本時不能一起刪掉
                return new SyncBoard { Board = board };
        }
        return null;

        static string Text(TodoTask x) => $"{x.Title}\0{x.Note}\0{x.DueDate:O}\0{x.DueTime}\0{string.Join('\0', x.Steps.Select(s => s.Name))}";
    }

    // 雜湊用 UTC，帶著筆電換時區時才不會全部被當成改過。
    sealed class UtcConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDateTime();
        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue((value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value).ToString("O", CultureInfo.InvariantCulture));
    }
}

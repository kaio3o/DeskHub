using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub.Mcp;

// DeskHub 開著就走 Named Pipe，確定沒開才直接讀寫資料檔。
static class Router
{
    const int ConnectMs = 200;
    static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10); // 比主程式等 UI 的 5 秒長

    public static async Task<JsonObject> CallAsync(string name, JsonObject args)
    {
        ToolSchemas.Validate(name, args);
        var request = Wire.Line(new JsonObject
        {
            ["protocolVersion"] = Wire.Version,
            ["requestId"] = Guid.NewGuid().ToString("N"),
            ["cmd"] = name,
            ["args"] = args.DeepClone(),
        });

        await using var pipe = new NamedPipeClientStream(".", DataDir.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        // 只有「連不上」才能改走離線；送出之後的任何錯誤都可能已經套用，不能再寫一次。
        try { await pipe.ConnectAsync(ConnectMs); }
        catch (Exception e) when (e is TimeoutException or IOException) { return Offline(name, args); }
        return WithMode("live-ipc", await LiveAsync(pipe, request));
    }

    static async Task<JsonObject> LiveAsync(NamedPipeClientStream pipe, byte[] request)
    {
        const string Unsure = "The change may or may not have been applied; read the data again before retrying.";
        string? line;
        try
        {
            using var limit = new CancellationTokenSource(ReplyTimeout);
            await pipe.WriteAsync(request, limit.Token);
            line = await new LineReader(pipe).ReadAsync(limit.Token);
        }
        catch (OperationCanceledException) { throw new ToolException(ToolException.UiBusy, $"DeskHub did not reply in time. {Unsure}"); }
        catch (IOException) { line = null; }
        if (line == null) throw new ToolException(ToolException.InternalError, $"DeskHub closed the connection. {Unsure}");

        var reply = Wire.Parse(line) as JsonObject;
        if (reply?["ok"]?.GetValue<bool>() == true && reply["data"] is JsonObject data) return (JsonObject)data.DeepClone();
        throw new ToolException((string?)reply?["error"]?["code"] ?? ToolException.InternalError, (string?)reply?["error"]?["message"] ?? "Invalid reply from DeskHub.");
    }

    static JsonObject Offline(string name, JsonObject args) => DataDir.Locked(() =>
    {
        // 拿到鎖之後才檢查：DeskHub 啟動時先建立 single 再等這把鎖，所以不會漏看。
        if (DataDir.AppRunning) throw new ToolException(ToolException.UiBusy, "DeskHub is running but IPC is busy; please retry.");
        var data = new OfflineData();
        var result = WithMode("offline-file", HubTools.Run(data, name, args));
        if (data.Warning is { } warning) result["warning"] = warning;
        return result;
    });

    static JsonObject WithMode(string mode, JsonObject result)
    {
        // 最外層的欄位都留著（空的 errors、events 有意義），裡面每一筆的空值才省略。
        foreach (var (_, value) in result) DropEmpty(value);
        result.Insert(0, "mode", mode);
        return result;
    }

    // 省 token：null、""、false、[] 不寫出來。revision 早就用完整內容算好了，不受影響。
    static void DropEmpty(JsonNode? node)
    {
        if (node is JsonArray list) foreach (var item in list) DropEmpty(item);
        if (node is not JsonObject obj) return;
        foreach (var key in obj.Where(p => IsEmpty(p.Value)).Select(p => p.Key).ToList()) obj.Remove(key);
        foreach (var (_, value) in obj) DropEmpty(value);
    }

    static bool IsEmpty(JsonNode? value) => value switch
    {
        null or JsonArray { Count: 0 } => true,
        JsonValue v => v.GetValueKind() == JsonValueKind.False || v.GetValueKind() == JsonValueKind.String && (string?)v == "",
        _ => false,
    };

    sealed class OfflineData : IHubData
    {
        readonly Lazy<JsonStore<List<TodoTask>>> tasks = new(() => new(Path.Combine(DataDir.Dir, "todo.json")));
        readonly Lazy<JsonStore<List<NoteItem>>> notes = new(() => new(Path.Combine(DataDir.Dir, "notes.json")));
        readonly Lazy<ActionUndoStore> undoStore = new(ActionUndoStore.Default);

        public List<TodoTask> Tasks => tasks.Value.Value;
        public List<NoteItem> Notes => notes.Value.Value;
        public ActionUndoStore UndoStore => undoStore.Value;
        public string? Warning => (tasks.IsValueCreated ? tasks.Value.Warning : null) ?? (notes.IsValueCreated ? notes.Value.Warning : null);
        public List<BoardIndexEntry> BoardIndex() => BoardFiles.ReadIndex();
        public BoardData? ReadBoard(string id) => BoardFiles.ReadBoard(id);
        public void SaveBoard(BoardData board) => BoardFiles.SaveBoard(board, BoardFiles.ReadIndex());

        public IEnumerable<GoogleEvent> EventsOn(DateTime day)
        {
            var settings = ReadSettings();
            if ((bool?)settings["GoogleShowEvents"] == false) return [];
            var visible = (settings["GoogleVisibleCalendarIds"] as JsonArray ?? []).Select(x => (string)x!).ToHashSet();
            return Store<GoogleEvent>("gcal_cache.json").Value.Where(e => e.OccursOn(day) && e.ShownIn(visible)).OrderBy(e => !e.IsAllDay).ThenBy(e => e.Start.TimeOfDay);
        }

        static JsonStore<List<T>> Store<T>(string file) => new(Path.Combine(DataDir.Dir, file));

        public void PutInTrash(TrashItem item)
        {
            var trash = Store<TrashItem>("trash.json");
            trash.Value.Add(item);
            trash.Save();
            if (item.Task is not { GoogleEventId.Length: > 0 } task) return;
            // DeskHub 下次開啟時會移除對應的 Google 行程，和在程式裡刪除一樣
            var calendar = string.IsNullOrEmpty(task.GoogleCalendarId) ? (string?)ReadSettings()["GoogleCalendarId"] ?? "primary" : task.GoogleCalendarId;
            var deletes = Store<PendingGoogleDelete>("gcal_deletes.json");
            deletes.Value.Add(new(calendar, task.GoogleEventId));
            deletes.Save();
        }

        public void TakeFromTrash(HashSet<string> ids)
        {
            var trash = Store<TrashItem>("trash.json");
            if (trash.Value.RemoveAll(x => ids.Contains(x.Task?.Id ?? x.Note?.Id ?? "")) > 0) trash.Save();
        }

        // 任務先存：隨手記轉任務中途出事時只會重複，不會遺失。
        public void Commit(bool tasks, bool notes)
        {
            if (tasks) this.tasks.Value.Save();
            if (notes) this.notes.Value.Save();
        }

        public (List<Theme> Themes, List<string> Problems) CustomThemes() => ThemeFiles.ReadCustom();
        public void SaveTheme(Theme theme) => ThemeFiles.Save(theme);

        // settings.json 只碰得到 Theme 這一項，其他內容原樣留著。
        static readonly string SettingsPath = Path.Combine(DataDir.Dir, "settings.json");
        static JsonObject ReadSettings() => File.Exists(SettingsPath) ? (JsonObject)JsonNode.Parse(File.ReadAllText(SettingsPath))! : [];
        public string? AccentOverride => (string?)ReadSettings()["AccentOverride"];

        public string CurrentTheme
        {
            get => (string?)ReadSettings()["Theme"] ?? ThemeFiles.DefaultId;
            set
            {
                var settings = ReadSettings();
                settings["Theme"] = value;
                AtomicFile.Write(SettingsPath, settings.ToJsonString());
            }
        }
    }
}

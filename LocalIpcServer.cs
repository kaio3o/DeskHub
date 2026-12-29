using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DeskHub;

// 給 DeskHub.Mcp 連進來的 Named Pipe。在背景收發與驗證，讀寫資料一律回到 UI 執行緒。協議見 docs/MCP_SPEC.md。
static class LocalIpcServer
{
    public static DateTime? LastCallAt { get; private set; } // 這次啟動後，AI 工具最近一次成功的呼叫
    static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(5);

    public static void Start() => _ = Task.Run(ListenAsync);

    static async Task ListenAsync()
    {
        while (true)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new(DataDir.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                _ = ServeAsync(pipe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                await Task.Delay(1000);
            }
        }
    }

    static async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using var _ = pipe;
        var reader = new LineReader(pipe);
        try
        {
            while (true)
            {
                string? line;
                try { line = await reader.ReadAsync(); }
                catch (ToolException e)
                {
                    await pipe.WriteAsync(Wire.Line(Failure(null, e))); // 太長的訊息沒有讀完，這條連線不能再用
                    return;
                }
                if (line == null) return;
                await pipe.WriteAsync(await HandleAsync(line));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { } // 對方先斷線
    }

    static async Task<byte[]> HandleAsync(string line)
    {
        JsonNode? id = null;
        var writing = false;
        try
        {
            if (Wire.Parse(line) is not JsonObject request) throw HubTools.Invalid("Request must be a JSON object.");
            id = request["requestId"]?.DeepClone();
            if (request["protocolVersion"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != Wire.Version)
                throw new ToolException(ToolException.ProtocolMismatch, $"This DeskHub speaks protocol version {Wire.Version}; update DeskHub and DeskHub.Mcp to the same version.");
            if (request["cmd"] is not JsonValue cmd || !cmd.TryGetValue<string>(out var name)) throw HubTools.Invalid("cmd is required.");
            var args = request["args"] switch { null => [], JsonObject o => o, _ => throw HubTools.Invalid("args must be an object.") };
            ToolSchemas.Validate(name, args);
            writing = !ToolSchemas.IsReadOnly(name);
            var data = await OnUiAsync(name, args);
            LastCallAt = DateTime.Now;
            Mascot.React(writing ? MascotEvent.AiWrite : MascotEvent.AiRead, writing ? "AI 改好了" : "AI 正在看資料");
            return Wire.Line(new JsonObject { ["protocolVersion"] = Wire.Version, ["requestId"] = id?.DeepClone(), ["ok"] = true, ["data"] = data });
        }
        catch (Exception e)
        {
            if (writing) Mascot.React(MascotEvent.AiFailed, "AI 沒有改成功");
            return Wire.Line(Failure(id, e));
        }
    }

    static JsonObject Failure(JsonNode? id, Exception e) => new()
    {
        ["protocolVersion"] = Wire.Version,
        ["requestId"] = id,
        ["ok"] = false,
        ["error"] = new JsonObject
        {
            ["code"] = e is ToolException t ? t.Code : e is JsonException ? ToolException.InvalidArgs : ToolException.InternalError,
            ["message"] = e.Message,
        },
    };

    static async Task<JsonObject> OnUiAsync(string name, JsonObject args)
    {
        var deadline = DateTime.UtcNow + UiTimeout;
        while (true)
        {
            var work = Application.Current.Dispatcher.InvokeAsync(
                () => !ToolSchemas.IsReadOnly(name) && UserIsEditing() ? null : Run(name, args), DispatcherPriority.Background);
            var left = deadline - DateTime.UtcNow;
            JsonObject? result;
            try { result = await work.Task.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero); }
            catch (TimeoutException)
            {
                // 還沒開始就取消，免得回報逾時之後才偷偷套用；已經在跑就等它的結果。
                if (work.Abort()) throw new ToolException(ToolException.UiBusy, "UI thread busy; timed out after 5s.");
                result = await work.Task;
            }
            if (result != null) return result;
            if (DateTime.UtcNow >= deadline) throw new ToolException(ToolException.UiBusy, "UI thread busy; timed out after 5s. The user is typing, dragging or has a dialog open.");
            await Task.Delay(100);
        }
    }

    // 對話框、選單、拖曳和編輯框都握著正在處理的物件，這時改資料會互相蓋掉。
    internal static bool UserIsEditing() =>
        ComponentDispatcher.IsThreadModal
        || Mouse.Captured != null
        || Mouse.LeftButton == MouseButtonState.Pressed
        || Keyboard.FocusedElement is TextBox { Name: not "InputBox" };

    static JsonObject Run(string name, JsonObject args)
    {
        var result = HubTools.Run(new LiveData(), name, args);
        if (Hub.Status.Length > 0) result["warning"] = Hub.Status;
        return result;
    }

    internal sealed class LiveData : IHubData
    {
        public List<TodoTask> Tasks => Hub.Tasks;
        public List<NoteItem> Notes => Hub.Notes;
        public ActionUndoStore UndoStore => Hub.AiUndo;
        public List<BoardIndexEntry> BoardIndex() => BoardFiles.ReadIndex();
        public BoardData? ReadBoard(string id) => BoardFiles.ReadBoard(id);
        public void SaveBoard(BoardData board) => WorkspaceWindow.SaveBoard(board);

        public IEnumerable<GoogleEvent> EventsOn(DateTime day) => Hub.EventsOn(day);

        public void PutInTrash(TrashItem item)
        {
            if (Trash.TryPut(item) is { Length: > 0 } error) throw new IOException("Nothing was deleted; the trash could not be saved: " + error);
            if (item.Task != null) Hub.QueueGoogleDelete(item.Task);
        }

        public void TakeFromTrash(HashSet<string> ids) =>
            Trash.Purge(Hub.Trash.Where(x => ids.Contains(x.Task?.Id ?? x.Note?.Id ?? "")).ToList());

        public void Commit(bool tasks, bool notes)
        {
            var source = (tasks, notes) switch
            {
                (true, true) => ChangeSource.Unknown,
                (true, false) => ChangeSource.Tasks,
                (false, true) => ChangeSource.Notes,
                _ => ChangeSource.Boards,
            };
            Hub.Commit(source, triggerSync: tasks);
        }

        public (List<Theme> Themes, List<string> Problems) CustomThemes() => ThemeFiles.ReadCustom();
        public string? AccentOverride => Settings.Current.AccentOverride;

        public string CurrentTheme
        {
            get => Settings.Current.Theme;
            set
            {
                ThemeManager.Reload();
                ((App)Application.Current).ApplyTheme(value);
            }
        }

        public void SaveTheme(Theme theme)
        {
            ThemeFiles.Save(theme);
            if (theme.Id == CurrentTheme) CurrentTheme = theme.Id; // 使用中的主題立刻重新套用
            else
            {
                ThemeManager.Reload();
                SettingsWindow.RefreshThemes();
            }
        }
    }
}

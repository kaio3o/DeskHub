using System.Globalization;
using System.Text.Json.Nodes;

namespace DeskHub;

// 工具操作的資料來源：主程式裡是 Hub 與開著的白板，離線時是 JSON 檔。
interface IHubData
{
    List<TodoTask> Tasks { get; }
    List<NoteItem> Notes { get; }
    List<BoardIndexEntry> BoardIndex();
    BoardData? ReadBoard(string id); // 每次都是新的物件，改了不存就等於沒改
    void SaveBoard(BoardData board);
    void Commit(bool tasks, bool notes);
    void PutInTrash(TrashItem item); // 存不進去就拋例外；原處由呼叫端移除
    IEnumerable<GoogleEvent> EventsOn(DateTime day);
    (List<Theme> Themes, List<string> Problems) CustomThemes();
    void SaveTheme(Theme theme);
    string CurrentTheme { get; set; }
    string? AccentOverride { get; }
    ActionUndoStore UndoStore { get; }
    void TakeFromTrash(HashSet<string> ids); // 任務或隨手記的 ID
}

// 所有工具的實作，live-ipc 與 offline-file 共用。參數要先通過 ToolSchemas.Validate。
static class HubTools
{
    public static JsonObject Run(IHubData data, string name, JsonObject args) => name switch
    {
        "list_notes" => ListNotes(data, args),
        "create_note" => CreateNote(data, args),
        "update_note" => UpdateNote(data, args),
        "promote_note_to_task" => PromoteNote(data, args),
        "list_tasks" => ListTasks(data, args),
        "upsert_task" => UpsertTask(data, args),
        "list_boards" => ListBoards(data, args),
        "get_board" => GetBoard(data, args),
        "apply_board_ops" => ApplyBoardOps(data, args),
        "auto_layout_board" => AutoLayout(data, args),
        "create_child_board" => CreateChildBoard(data, args),
        "search_all" => SearchAll(data, args),
        "delete_item" => DeleteItem(data, args),
        "list_events" => ListEvents(data, args),
        "list_themes" => ListThemes(data),
        "get_theme" => GetTheme(data, args),
        "save_theme" => SaveTheme(data, args),
        "apply_theme" => ApplyTheme(data, args),
        "list_undo" => ListUndo(data, args),
        "undo_last_action" => UndoLastAction(data, args),
        _ => throw Invalid($"Unknown command: {name}"),
    };

    public static ToolException Invalid(string message) => new(ToolException.InvalidArgs, message);
    public static ToolException NotFound(string message) => new(ToolException.NotFound, message);

    static DateTime? Date(JsonObject args, string key)
    {
        if ((string?)args[key] is not { } text) return null;
        return DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw Invalid($"{key} must be a valid date in YYYY-MM-DD format.");
    }

    static TimeSpan? Time(JsonObject args, string key)
    {
        if ((string?)args[key] is not { } text) return null;
        return TimeSpan.TryParseExact(text, @"hh\:mm", CultureInfo.InvariantCulture, out var time)
            ? time : throw Invalid($"{key} must be a valid time in HH:mm format.");
    }

    static string? Iso(DateTime? time) => time?.ToString("O", CultureInfo.InvariantCulture);
    static bool Has(string text, string? query) => query == null || text.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal static string Revision(TodoTask task) => (string)TaskView(task)["revision"]!;
    internal static string Revision(NoteItem note) => (string)NoteView(note)["revision"]!;
    static string RevisionOf(JsonObject view) => DataDir.Sha256Hex(Wire.Text(view), 12);

    static void CheckRevision(JsonObject args, string current)
    {
        if ((string?)args["expectedRevision"] is { } expected && expected != current)
            throw new ToolException(ToolException.RevisionConflict, $"Revision conflict: expected {expected}, current revision is {current}. Read it again before changing it.");
    }

    static JsonObject Page<T>(string key, List<T> hits, JsonObject args, Func<T, JsonObject> view) => new()
    {
        ["count"] = hits.Count,
        [key] = new JsonArray([.. hits.Take((int?)args["limit"] ?? 100).Select(view)]),
    };

    #region 隨手記

    static JsonObject NoteView(NoteItem note)
    {
        var view = new JsonObject
        {
            ["id"] = note.Id,
            ["title"] = note.Title,
            ["content"] = note.Content,
            ["pinned"] = note.Pinned,
            ["archived"] = note.Archived,
            ["colorTag"] = note.ColorTag,
            ["createdAt"] = Iso(note.CreatedAt),
        };
        var revision = RevisionOf(view);
        view["hasBoardPosition"] = note.HasBoardPosition; // 介面自己會排位，不算內容變更
        view["revision"] = revision;
        return view;
    }

    static NoteItem NoteOf(IHubData data, string id) =>
        data.Notes.FirstOrDefault(n => n.Id == id) ?? throw NotFound($"Note not found: {id}");

    static JsonObject ListNotes(IHubData data, JsonObject args)
    {
        var (query, pinned, color) = ((string?)args["query"], (bool?)args["pinned"], (string?)args["colorTag"]);
        var archived = (bool?)args["includeArchived"] == true;
        return Page("notes", data.Notes.Where(n => (archived || !n.Archived) && (Has(n.Title, query) || Has(n.Content, query))
            && (pinned == null || n.Pinned == pinned) && (color == null || n.ColorTag == color)).ToList(), args, NoteView);
    }

    static JsonObject CreateNote(IHubData data, JsonObject args)
    {
        var note = new NoteItem();
        Fill(note, args);
        data.Notes.Add(note);
        data.Commit(tasks: false, notes: true);
        data.UndoStore.Push(data, new ActionUndoEntry
        {
            Tool = "create_note",
            Summary = $"新增隨手記：{Brief(note.Title, note.Content)}",
            Notes = [ActionUndoStore.SnapshotNote(null, note.Id)],
        });
        return new() { ["note"] = NoteView(note) };
    }

    static JsonObject UpdateNote(IHubData data, JsonObject args)
    {
        var note = NoteOf(data, (string)args["id"]!);
        CheckRevision(args, (string)NoteView(note)["revision"]!);
        var before = ActionUndoStore.SnapshotNote(note, note.Id);
        Fill(note, args);
        data.Commit(tasks: false, notes: true);
        data.UndoStore.Push(data, new ActionUndoEntry
        {
            Tool = "update_note",
            Summary = $"更新隨手記：{Brief(note.Title, note.Content)}",
            Notes = [before],
        });
        return new() { ["note"] = NoteView(note) };
    }

    static void Fill(NoteItem note, JsonObject args)
    {
        note.Title = (string?)args["title"] ?? note.Title;
        note.Content = (string?)args["content"] ?? note.Content;
        note.ColorTag = (string?)args["colorTag"] ?? note.ColorTag;
        note.Pinned = (bool?)args["pinned"] ?? note.Pinned;
    }

    static JsonObject PromoteNote(IHubData data, JsonObject args)
    {
        var note = NoteOf(data, (string)args["noteId"]!);
        CheckRevision(args, (string)NoteView(note)["revision"]!);
        var task = note.ToTask() ?? throw Invalid("A blank note cannot become a task.");
        task.DueDate = Date(args, "dueDate");
        task.ColorTag = (string?)args["colorTag"] ?? "";
        task.InBacklog = (bool?)args["inBacklog"] ?? true;
        var delete = (string?)args["afterAction"] == "delete";
        var undo = new ActionUndoEntry
        {
            Tool = "promote_note_to_task",
            Summary = $"隨手記轉任務：{Brief(task.Title)}",
            Tasks = [ActionUndoStore.SnapshotTask(null, task.Id)],
        };
        if (delete) undo.Notes.Add(ActionUndoStore.SnapshotNote(note, note.Id));
        data.Tasks.Add(task);
        if (delete) data.Notes.Remove(note);
        data.Commit(tasks: true, notes: delete);
        data.UndoStore.Push(data, undo);
        return new() { ["task"] = TaskView(task), ["noteAction"] = delete ? "deleted" : "kept", ["noteId"] = note.Id };
    }

    #endregion

    #region 任務

    static JsonObject TaskView(TodoTask task)
    {
        var view = new JsonObject
        {
            ["id"] = task.Id,
            ["title"] = task.Title,
            ["column"] = task.Column,
            ["inBacklog"] = task.InBacklog,
            ["inInbox"] = task.InInbox,
            ["source"] = task.Source,
            ["sourceId"] = task.SourceId,
            ["sourceUrl"] = task.SourceUrl,
            ["dueDate"] = task.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["dueTime"] = task.DueTime == null ? null : task.DueClock,
            ["completedAt"] = Iso(task.CompletedAt),
            ["note"] = task.Note,
            ["steps"] = new JsonArray([.. task.Steps.Select(s => new JsonObject { ["name"] = s.Name, ["done"] = s.Done })]),
            ["colorTag"] = task.ColorTag,
            ["repeat"] = task.Repeat,
        };
        view["revision"] = RevisionOf(view);
        return view;
    }

    static JsonObject ListTasks(IHubData data, JsonObject args)
    {
        var (column, backlog, inbox, source, color, query) = ((int?)args["column"], (bool?)args["inBacklog"], (bool?)args["inInbox"], (string?)args["source"], (string?)args["colorTag"], (string?)args["query"]);
        var (from, to) = (Date(args, "dueFrom"), Date(args, "dueTo"));
        return Page("tasks", data.Tasks.Where(t => (Has(t.Title, query) || Has(t.Note, query))
            && (column == null || t.Column == column) && (backlog == null || t.InBacklog == backlog)
            && (inbox == null || t.InInbox == inbox)
            && (source == null || string.Equals(t.Source, source, StringComparison.OrdinalIgnoreCase))
            && (color == null || t.ColorTag == color)
            && (from == null || t.DueDate?.Date >= from) && (to == null || t.DueDate?.Date <= to)).ToList(), args, TaskView);
    }

    static JsonObject UpsertTask(IHubData data, JsonObject args)
    {
        var id = (string?)args["id"];
        var title = (string?)args["title"];
        if (title != null ? string.IsNullOrWhiteSpace(title) : id == null) throw Invalid("title is required and cannot be blank.");
        var (due, time) = (Date(args, "dueDate"), Time(args, "dueTime"));
        var (source, sourceId, sourceUrl) = (((string?)args["source"])?.Trim() ?? "", ((string?)args["sourceId"])?.Trim() ?? "", ((string?)args["sourceUrl"])?.Trim() ?? "");

        if (sourceUrl.Length > 0 && !(Uri.TryCreate(sourceUrl, UriKind.Absolute, out var link) && link.Scheme is "http" or "https")) throw Invalid("sourceUrl must be an http or https URL.");

        // N13 防重複：新增任務時若已存在同來源且同 sourceId 或同 sourceUrl 的項目，直接回傳既有任務
        if (id == null && (sourceId.Length > 0 || sourceUrl.Length > 0))
        {
            if (source.Length == 0) source = "mcp";
            var existing = data.Tasks.FirstOrDefault(t => t.SameSource(source, sourceId, sourceUrl));
            if (existing != null)
                return new() { ["created"] = false, ["duplicate"] = true, ["task"] = TaskView(existing) };
        }

        var task = id == null ? new TodoTask() : data.Tasks.FirstOrDefault(t => t.Id == id) ?? throw NotFound($"Task not found: {id}");
        if (id != null) CheckRevision(args, (string)TaskView(task)["revision"]!);
        if (time != null && (args.ContainsKey("dueDate") ? due : task.DueDate) == null && string.IsNullOrEmpty((string?)args["repeat"])) throw Invalid("dueTime needs a dueDate.");
        var before = id == null ? ActionUndoStore.SnapshotTask(null, task.Id) : ActionUndoStore.SnapshotTask(task, task.Id);

        task.Title = title ?? task.Title;
        task.Note = (string?)args["note"] ?? task.Note;
        task.ColorTag = (string?)args["colorTag"] ?? task.ColorTag;
        if (source.Length > 0 || args.ContainsKey("source")) task.Source = source; // 沒寫來源時存 mcp，下次才比對得到
        if (args.ContainsKey("sourceId")) task.SourceId = sourceId;
        if (args.ContainsKey("sourceUrl")) task.SourceUrl = sourceUrl;
        if (args.ContainsKey("dueDate")) task.DueDate = due;
        if (args["steps"] is JsonArray steps) task.Steps = [.. steps.Select(s => new Step { Name = (string)s!["name"]!, Done = (bool?)s["done"] == true })];
        if ((string?)args["repeat"] is { } repeat) task.SetRepeat(repeat);
        if (args.ContainsKey("dueTime")) task.DueTime = time;
        // 和看板的移動一致：進欄位就離開待辦池與收件匣，回待辦池/收件匣就回到待處理
        var (column, backlog, inbox) = ((int?)args["column"], (bool?)args["inBacklog"], (bool?)args["inInbox"]);
        if (inbox != null)
        {
            task.InInbox = inbox.Value;
            if (inbox.Value) { task.InBacklog = false; task.SetColumn(0); }
        }
        if (inbox != true && (column != null || backlog != null))
        {
            task.SetColumn(column ?? (backlog == true ? 0 : task.Column));
            task.InBacklog = backlog ?? false;
            if (inbox == null && (column != null || backlog == true)) task.InInbox = false;
        }
        if (id == null) data.Tasks.Add(task);
        data.Commit(tasks: true, notes: false);
        data.UndoStore.Push(data, new ActionUndoEntry
        {
            Tool = "upsert_task",
            Summary = $"{(id == null ? "新增任務" : "更新任務")}：{Brief(task.Title)}",
            Tasks = [before],
        });
        return new() { ["created"] = id == null, ["duplicate"] = false, ["task"] = TaskView(task) };
    }

    #endregion

    #region 白板

    static List<(BoardData Board, string Name, string? ParentId)> Boards(IHubData data, IEnumerable<BoardIndexEntry> index) =>
        BoardFiles.Reachable(index.Where(x => string.IsNullOrEmpty(x.ParentBoardId)).ToList(), data.Tasks,
            (id, name) => data.ReadBoard(id) ?? new BoardData { Id = id, Name = name });

    static (BoardData Board, string Name, string? ParentId) BoardOf(IHubData data, JsonObject args)
    {
        var id = (string)args["boardId"]!;
        var found = Boards(data, data.BoardIndex()).FirstOrDefault(x => x.Board.Id == id);
        if (found.Board == null) throw NotFound($"Board not found: {id}");
        CheckRevision(args, RevisionOf(ContentView(data, found.Board, geometry: true)));
        return found;
    }

    static JsonObject ListBoards(IHubData data, JsonObject args)
    {
        var index = data.BoardIndex();
        var shelved = index.Where(x => x.Shelved).Select(x => x.Id).ToHashSet();
        var all = (bool?)args["includeShelved"] == true;
        return new()
        {
            ["boards"] = new JsonArray([.. Boards(data, index.Where(x => all || !x.Shelved)).Select(x => new JsonObject
            {
                ["id"] = x.Board.Id,
                ["name"] = x.Name,
                ["parentBoardId"] = x.ParentId,
                ["shelved"] = shelved.Contains(x.Board.Id),
                ["updatedAt"] = Iso(x.Board.UpdatedAt),
                ["nodeCount"] = x.Board.Nodes.Count,
                ["edgeCount"] = x.Board.Edges.Count,
            })]),
        };
    }

    static JsonObject ContentView(IHubData data, BoardData board, bool geometry)
    {
        static double Finite(double v) => double.IsFinite(v) ? v : 0;
        return new()
        {
            ["nodes"] = new JsonArray([.. board.Nodes.Select(n =>
            {
                var task = data.Tasks.FirstOrDefault(t => t.Id == n.LinkedTaskId);
                var view = new JsonObject
                {
                    ["id"] = n.Id,
                    ["kind"] = n.Kind,
                    ["title"] = task?.Title ?? n.Title,
                    ["content"] = task?.Note ?? n.Content,
                    ["colorTag"] = n.ColorTag,
                    ["groupId"] = n.GroupId,
                    ["collapsed"] = n.Collapsed,
                    ["done"] = task?.IsDone ?? n.Done,
                    ["linkedTaskId"] = n.LinkedTaskId,
                    ["childBoardId"] = n.ChildBoardId,
                    ["url"] = n.Url,
                };
                if (geometry)
                    (view["x"], view["y"], view["width"], view["height"]) = (Finite(n.X), Finite(n.Y), Finite(n.Width), Finite(n.Height));
                return view;
            })]),
            ["edges"] = new JsonArray([.. board.Edges.Select(e => new JsonObject
            {
                ["id"] = e.Id,
                ["fromId"] = e.FromId,
                ["toId"] = e.ToId,
                ["fromAnchor"] = e.FromAnchor,
                ["toAnchor"] = e.ToAnchor,
                ["label"] = e.Label,
            })]),
        };
    }

    // 只給人看內容用：ID 換成編號，省掉大部分 token。
    static JsonObject CompactView(IHubData data, BoardData board)
    {
        var view = ContentView(data, board, geometry: false);
        var numbers = new Dictionary<string, int>();
        foreach (var n in board.Nodes) numbers.TryAdd(n.Id, numbers.Count + 1);
        foreach (var node in view["nodes"]!.AsArray().Cast<JsonObject>())
        {
            node.Insert(0, "n", numbers[(string)node["id"]!]);
            if ((string?)node["groupId"] is { } group && numbers.TryGetValue(group, out var number)) node["group"] = number;
            foreach (var key in new[] { "id", "groupId", "colorTag", "collapsed", "linkedTaskId" }) node.Remove(key);
        }
        view["edges"] = new JsonArray([.. board.Edges.Where(e => numbers.ContainsKey(e.FromId) && numbers.ContainsKey(e.ToId))
            .Select(e => JsonValue.Create($"{numbers[e.FromId]}->{numbers[e.ToId]}{(string.IsNullOrEmpty(e.Label) ? "" : $": {e.Label}")}"))]);
        return view;
    }

    static JsonObject GetBoard(IHubData data, JsonObject args)
    {
        var (board, name, parentId) = BoardOf(data, args);
        var view = (bool?)args["compact"] == true ? CompactView(data, board) : ContentView(data, board, (bool?)args["includeGeometry"] == true);
        view.Insert(0, "id", board.Id);
        view.Insert(1, "name", name);
        view.Insert(2, "parentBoardId", parentId);
        view.Insert(3, "updatedAt", Iso(board.UpdatedAt));
        view.Insert(4, "revision", RevisionOf(ContentView(data, board, geometry: true)));
        return new() { ["board"] = view };
    }

    static JsonObject ApplyBoardOps(IHubData data, JsonObject args)
    {
        var (board, boardName, _) = BoardOf(data, args);
        var boardBefore = ActionUndoStore.SnapshotBoard(board);
        var edit = new BoardEditor(board, data.Tasks);
        var (applied, errors) = (new JsonArray(), new JsonArray());
        var ops = (JsonArray)args["ops"]!;
        for (var i = 0; i < ops.Count; i++)
        {
            var entry = new JsonObject { ["index"] = i };
            try
            {
                ToolSchemas.ValidateOp(ops[i]);
                var op = (JsonObject)ops[i]!;
                if ((string?)op["opId"] is { } opId) entry["opId"] = opId;
                entry["type"] = (string)op["type"]!;
                if (edit.Apply(op) is { } created) entry["createdId"] = created;
                applied.Add(entry);
            }
            catch (ToolException e)
            {
                entry.Remove("type");
                (entry["code"], entry["message"]) = (e.Code, e.Message);
                errors.Add(entry);
            }
        }

        if (errors.Count > 0 && (bool?)args["atomic"] != false)
        {
            applied.Clear();
            board = data.ReadBoard(board.Id)!; // 丟掉改到一半的那份
        }
        else if (applied.Count > 0)
        {
            var taskSnapshots = edit.TouchedTasks.Select(t => ActionUndoStore.SnapshotTask(t, t.Id)).ToList();
            foreach (var change in edit.TaskEdits) change();
            data.SaveBoard(board);
            data.Commit(tasks: edit.TaskEdits.Count > 0, notes: false);
            data.UndoStore.Push(data, new ActionUndoEntry
            {
                Tool = "apply_board_ops",
                Summary = $"修改白板「{boardName}」（{applied.Count} 筆）",
                BoardId = board.Id,
                BoardBeforeJson = boardBefore,
                Tasks = taskSnapshots,
            });
        }

        var result = new JsonObject();
        if ((string?)args["clientRequestId"] is { } request) result["clientRequestId"] = request;
        result["boardId"] = board.Id;
        result["updatedAt"] = Iso(board.UpdatedAt);
        result["revision"] = RevisionOf(ContentView(data, board, geometry: true));
        result["applied"] = applied;
        result["errors"] = errors;
        return result;
    }

    static JsonObject AutoLayout(IHubData data, JsonObject args)
    {
        var (board, boardName, _) = BoardOf(data, args);
        var boardBefore = ActionUndoStore.SnapshotBoard(board);
        string? groupId = null;
        if ((string?)args["scope"] == "group")
        {
            groupId = (string?)args["groupId"] ?? throw Invalid("groupId is required when scope is \"group\".");
            if (!board.Nodes.Any(n => n.Id == groupId && n.Kind == "group")) throw NotFound($"Group not found: {groupId}");
        }
        var pinned = (args["fixedNodeIds"] as JsonArray ?? []).Select(x => (string)x!).ToHashSet();
        if (pinned.FirstOrDefault(id => board.Nodes.All(n => n.Id != id)) is { } missing) throw NotFound($"Node not found: {missing}");

        var before = board.Nodes.ToDictionary(n => n.Id, n => (n.X, n.Y));
        BoardAutoLayout.Run(board, groupId, topDown: (string?)args["direction"] == "tb", pinned);
        var moved = board.Nodes.Count(n => before[n.Id] != (n.X, n.Y));
        data.SaveBoard(board);
        data.Commit(tasks: false, notes: false);
        if (moved > 0)
            data.UndoStore.Push(data, new ActionUndoEntry
            {
                Tool = "auto_layout_board",
                Summary = $"自動排版白板「{boardName}」（{moved} 個節點）",
                BoardId = board.Id,
                BoardBeforeJson = boardBefore,
            });
        return new()
        {
            ["boardId"] = board.Id,
            ["movedCount"] = moved,
            ["updatedAt"] = Iso(board.UpdatedAt),
            ["revision"] = RevisionOf(ContentView(data, board, geometry: true)),
        };
    }

    #endregion

    #region 跨元件

    static JsonObject CreateChildBoard(IHubData data, JsonObject args)
    {
        var board = BoardOf(data, args).Board;
        var nodeId = (string)args["nodeId"]!;
        var node = board.Nodes.FirstOrDefault(n => n.Id == nodeId) ?? throw NotFound($"Node not found: {nodeId}");
        if (node.Kind == "group") throw Invalid("A group cannot hold a child board; use a node inside it.");
        var created = string.IsNullOrEmpty(node.ChildBoardId);
        var name = BoardFiles.TitleOf(node, data.Tasks);
        if (created)
        {
            var child = new BoardData { Name = name, ParentBoardId = board.Id };
            data.SaveBoard(child); // 先存子白板，中途出事時節點不會指到不存在的檔案
            node.ChildBoardId = child.Id;
            data.SaveBoard(board);
            data.Commit(tasks: false, notes: false);
        }
        return new()
        {
            ["created"] = created,
            ["boardId"] = node.ChildBoardId,
            ["name"] = name,
            ["parentBoardId"] = board.Id,
            ["parentRevision"] = RevisionOf(ContentView(data, board, geometry: true)),
        };
    }

    // 每個關鍵字都要出現，用空白隔開。
    public static bool MatchesAll(string text, string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    static JsonObject SearchAll(IHubData data, JsonObject args)
    {
        var query = (string)args["query"]!;
        if (string.IsNullOrWhiteSpace(query)) throw Invalid("query cannot be blank.");
        var hits = new List<JsonObject>();
        void Add(string type, string id, string title, string body, Action<JsonObject>? more = null)
        {
            if (!MatchesAll($"{title}\n{body}", query)) return;
            var hit = new JsonObject { ["type"] = type, ["id"] = id, ["title"] = title, ["excerpt"] = body.Length > 200 ? body[..200] + "…" : body };
            more?.Invoke(hit);
            hits.Add(hit);
        }
        foreach (var t in data.Tasks) Add("task", t.Id, t.Title, t.Note);
        foreach (var n in data.Notes) Add("note", n.Id, n.Title, n.Content, h => h["archived"] = n.Archived);
        foreach (var (board, name, _) in Boards(data, data.BoardIndex()))
        {
            Add("board", board.Id, name, "");
            foreach (var node in board.Nodes)
            {
                var task = data.Tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId);
                Add("node", node.Id, task?.Title ?? node.Title, $"{task?.Note ?? node.Content}\n{node.Url}".Trim(), h => (h["boardId"], h["boardName"]) = (board.Id, name));
            }
        }
        return Page("results", hits, args, h => h);
    }

    static JsonObject DeleteItem(IHubData data, JsonObject args)
    {
        var (type, id) = ((string)args["type"]!, (string)args["id"]!);
        var undo = new ActionUndoEntry { Tool = "delete_item" };
        if (type == "task")
        {
            var task = data.Tasks.FirstOrDefault(t => t.Id == id) ?? throw NotFound($"Task not found: {id}");
            CheckRevision(args, (string)TaskView(task)["revision"]!);
            undo.Summary = $"刪除任務：{Brief(task.Title)}";
            undo.Tasks.Add(ActionUndoStore.SnapshotTask(task, id));
            data.PutInTrash(new TrashItem { Task = task });
            data.Tasks.Remove(task);
        }
        else
        {
            var note = NoteOf(data, id);
            CheckRevision(args, (string)NoteView(note)["revision"]!);
            undo.Summary = $"刪除隨手記：{Brief(note.Title, note.Content)}";
            undo.Notes.Add(ActionUndoStore.SnapshotNote(note, id));
            data.PutInTrash(new TrashItem { Note = note });
            data.Notes.Remove(note);
        }
        data.Commit(tasks: type == "task", notes: type == "note");
        data.UndoStore.Push(data, undo);
        return new() { ["type"] = type, ["id"] = id, ["movedToTrash"] = true };
    }

    static JsonObject ListEvents(IHubData data, JsonObject args)
    {
        var from = Date(args, "from") ?? DateTime.Today;
        var to = Date(args, "to") ?? from;
        if (to < from || (to - from).TotalDays > 62) throw Invalid("to must be on or after from, at most 62 days later.");
        var events = Enumerable.Range(0, (to - from).Days + 1).SelectMany(d => data.EventsOn(from.AddDays(d))).DistinctBy(e => (e.CalendarId, e.Id, e.Start)).ToList();
        return Page("events", events, args, e => new()
        {
            ["id"] = e.Id,
            ["title"] = e.Title,
            ["start"] = e.IsAllDay ? e.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Iso(e.Start),
            ["end"] = e.IsAllDay ? e.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Iso(e.End),
            ["isAllDay"] = e.IsAllDay,
            ["location"] = e.Location,
        });
    }

    #endregion

    #region 外觀主題

    static List<Theme> AllThemes(IHubData data) => [.. ThemeFiles.BuiltIn, .. data.CustomThemes().Themes];

    static Theme ThemeOf(List<Theme> all, string id) => all.Find(t => t.Id == id) ?? throw NotFound($"Theme not found: {id}");

    // 設定裡的主題不見時，主程式也是退回第一款。
    static Theme CurrentThemeOf(IHubData data, List<Theme> all) => all.Find(t => t.Id == data.CurrentTheme) ?? all[0];

    static JsonObject ThemeView(Theme theme)
    {
        var view = new JsonObject
        {
            ["id"] = theme.Id,
            ["name"] = theme.Name,
            ["subtitle"] = theme.Subtitle,
            ["builtIn"] = theme.BasedOn == null,
            ["colors"] = new JsonObject([.. ThemeKeys.Colors.Select(c => KeyValuePair.Create<string, JsonNode?>(c.Key, theme.Colors[c.Key]))]),
            ["radius"] = new JsonObject([.. ThemeKeys.Radius.Select(k => KeyValuePair.Create<string, JsonNode?>(k, theme.Radius[k]))]),
            ["borderWidth"] = theme.BorderWidth,
            ["font"] = theme.Font,
        };
        view["revision"] = RevisionOf(view);
        return view;
    }

    static JsonObject ThemeResult(IHubData data, Theme theme)
    {
        var result = new JsonObject
        {
            ["theme"] = ThemeView(theme),
            ["contrastProblems"] = new JsonArray([.. ThemeFiles.ContrastProblems(theme).Select(p => JsonValue.Create(p))]),
        };
        if (!string.IsNullOrWhiteSpace(data.AccentOverride))
            result["warning"] = $"The user set a custom accent {data.AccentOverride} in Settings, which replaces this theme's Accent. Only the user can reset it.";
        return result;
    }

    static JsonObject ListThemes(IHubData data)
    {
        var (custom, problems) = data.CustomThemes();
        List<Theme> all = [.. ThemeFiles.BuiltIn, .. custom];
        var current = CurrentThemeOf(data, all).Id;
        var result = new JsonObject
        {
            ["currentThemeId"] = current,
            ["themes"] = new JsonArray([.. all.Select(t => new JsonObject
            {
                ["id"] = t.Id,
                ["name"] = t.Name,
                ["subtitle"] = t.Subtitle,
                ["builtIn"] = t.BasedOn == null,
                ["swatches"] = new JsonArray([.. t.Swatches.Select(s => JsonValue.Create(s))]),
            })]),
        };
        if (problems.Count > 0) result["warning"] = "Skipped invalid theme files: " + string.Join("; ", problems);
        return result;
    }

    static JsonObject GetTheme(IHubData data, JsonObject args)
    {
        var all = AllThemes(data);
        var result = ThemeResult(data, (string?)args["themeId"] is { } id ? ThemeOf(all, id) : CurrentThemeOf(data, all));
        result["colorGuide"] = new JsonObject([.. ThemeKeys.Colors.Select(c => KeyValuePair.Create<string, JsonNode?>(c.Key, c.About))]);
        return result;
    }

    static JsonObject SaveTheme(IHubData data, JsonObject args)
    {
        var all = AllThemes(data);
        var id = (string?)args["themeId"];
        Theme basis;
        if (id != null)
        {
            if (args.ContainsKey("basedOn")) throw Invalid("basedOn is only for new themes.");
            basis = ThemeOf(all, id);
            if (basis.BasedOn == null) throw Invalid("Built-in themes are read-only; omit themeId and pass basedOn to create a copy.");
            CheckRevision(args, (string)ThemeView(basis)["revision"]!);
        }
        else
        {
            if (!args.ContainsKey("name")) throw Invalid("name is required for a new theme.");
            basis = (string?)args["basedOn"] is { } from ? ThemeOf(all, from) : CurrentThemeOf(data, all);
        }

        var patch = new JsonObject();
        foreach (var key in new[] { "name", "subtitle", "colors", "radius", "borderWidth", "font" })
            if (args[key] is { } value) patch[key] = value.DeepClone();
        var theme = ThemeFiles.Merge(basis, patch);
        if (id == null)
        {
            theme.Id = "custom-" + Guid.NewGuid().ToString("N")[..8];
            theme.BasedOn = basis.BasedOn ?? basis.Id;
            theme.Category = ThemeFiles.CustomCategory;
            if (!args.ContainsKey("subtitle")) theme.Subtitle = $"以{basis.Name}為底";
        }
        ThemeFiles.Check(theme);
        data.SaveTheme(theme);
        var result = ThemeResult(data, theme);
        result.Insert(0, "created", id == null);
        return result;
    }

    static JsonObject ApplyTheme(IHubData data, JsonObject args)
    {
        var theme = ThemeOf(AllThemes(data), (string)args["themeId"]!);
        data.CurrentTheme = theme.Id;
        var result = ThemeResult(data, theme);
        result.Remove("theme");
        result.Insert(0, "currentThemeId", theme.Id);
        return result;
    }

    #endregion

    #region 復原

    static string Brief(params string[] candidates)
    {
        var text = candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
        var first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return first.Length > 24 ? first[..24] + "…" : first;
    }

    static JsonObject UndoEntryView(ActionUndoEntry e) => new()
    {
        ["id"] = e.Id,
        ["timestamp"] = Iso(e.Timestamp),
        ["tool"] = e.Tool,
        ["summary"] = e.Summary,
        ["boardId"] = e.BoardId,
        ["taskCount"] = e.Tasks.Count,
        ["noteCount"] = e.Notes.Count,
    };

    static JsonObject ListUndo(IHubData data, JsonObject args)
    {
        var items = data.UndoStore.Recent((int?)args["limit"] ?? 20);
        return new()
        {
            ["count"] = data.UndoStore.Count,
            ["entries"] = new JsonArray([.. items.Select(UndoEntryView)]),
        };
    }

    static JsonObject UndoLastAction(IHubData data, JsonObject args)
    {
        var id = (string?)args["id"];
        var (undone, changed) = data.UndoStore.Undo(data, id);
        if (changed) throw new ToolException(ToolException.RevisionConflict, $"Not undone: the content of \"{undone!.Summary}\" was changed or removed after that action. The user can still force it from the DeskHub tray menu or settings.");
        if (undone == null)
            throw id == null ? NotFound("No AI actions to undo.") : NotFound($"Undo entry not found: {id}");
        return new()
        {
            ["undone"] = UndoEntryView(undone),
            ["remainingCount"] = data.UndoStore.Count,
        };
    }

    #endregion
}

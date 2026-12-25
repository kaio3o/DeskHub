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
    (List<Theme> Themes, List<string> Problems) CustomThemes();
    void SaveTheme(Theme theme);
    string CurrentTheme { get; set; }
    string? AccentOverride { get; }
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
        "list_themes" => ListThemes(data),
        "get_theme" => GetTheme(data, args),
        "save_theme" => SaveTheme(data, args),
        "apply_theme" => ApplyTheme(data, args),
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
        return new() { ["note"] = NoteView(note) };
    }

    static JsonObject UpdateNote(IHubData data, JsonObject args)
    {
        var note = NoteOf(data, (string)args["id"]!);
        CheckRevision(args, (string)NoteView(note)["revision"]!);
        Fill(note, args);
        data.Commit(tasks: false, notes: true);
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
        data.Tasks.Add(task);
        if (delete) data.Notes.Remove(note);
        data.Commit(tasks: true, notes: delete);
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
        var (column, backlog, color, query) = ((int?)args["column"], (bool?)args["inBacklog"], (string?)args["colorTag"], (string?)args["query"]);
        var (from, to) = (Date(args, "dueFrom"), Date(args, "dueTo"));
        return Page("tasks", data.Tasks.Where(t => (Has(t.Title, query) || Has(t.Note, query))
            && (column == null || t.Column == column) && (backlog == null || t.InBacklog == backlog) && (color == null || t.ColorTag == color)
            && (from == null || t.DueDate?.Date >= from) && (to == null || t.DueDate?.Date <= to)).ToList(), args, TaskView);
    }

    static JsonObject UpsertTask(IHubData data, JsonObject args)
    {
        var id = (string?)args["id"];
        var title = (string?)args["title"];
        if (title != null ? string.IsNullOrWhiteSpace(title) : id == null) throw Invalid("title is required and cannot be blank.");
        var (due, time) = (Date(args, "dueDate"), Time(args, "dueTime"));
        var task = id == null ? new TodoTask() : data.Tasks.FirstOrDefault(t => t.Id == id) ?? throw NotFound($"Task not found: {id}");
        if (id != null) CheckRevision(args, (string)TaskView(task)["revision"]!);
        if (time != null && (args.ContainsKey("dueDate") ? due : task.DueDate) == null && string.IsNullOrEmpty((string?)args["repeat"])) throw Invalid("dueTime needs a dueDate.");

        task.Title = title ?? task.Title;
        task.Note = (string?)args["note"] ?? task.Note;
        task.ColorTag = (string?)args["colorTag"] ?? task.ColorTag;
        if (args.ContainsKey("dueDate")) task.DueDate = due;
        if (args["steps"] is JsonArray steps) task.Steps = [.. steps.Select(s => new Step { Name = (string)s!["name"]!, Done = (bool)s["done"]! })];
        if ((string?)args["repeat"] is { } repeat) task.SetRepeat(repeat);
        if (args.ContainsKey("dueTime")) task.DueTime = time;
        // 和看板的移動一致：進欄位就離開待辦池，回待辦池就回到待處理
        var (column, backlog) = ((int?)args["column"], (bool?)args["inBacklog"]);
        if (column != null || backlog != null)
        {
            task.SetColumn(column ?? (backlog == true ? 0 : task.Column));
            task.InBacklog = backlog ?? false;
        }
        if (id == null) data.Tasks.Add(task);
        data.Commit(tasks: true, notes: false);
        return new() { ["created"] = id == null, ["task"] = TaskView(task) };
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

    static JsonObject GetBoard(IHubData data, JsonObject args)
    {
        var (board, name, parentId) = BoardOf(data, args);
        var view = ContentView(data, board, (bool?)args["includeGeometry"] == true);
        view.Insert(0, "id", board.Id);
        view.Insert(1, "name", name);
        view.Insert(2, "parentBoardId", parentId);
        view.Insert(3, "updatedAt", Iso(board.UpdatedAt));
        view.Insert(4, "revision", RevisionOf(ContentView(data, board, geometry: true)));
        return new() { ["board"] = view };
    }

    static JsonObject ApplyBoardOps(IHubData data, JsonObject args)
    {
        var board = BoardOf(data, args).Board;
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
            foreach (var change in edit.TaskEdits) change();
            data.SaveBoard(board);
            data.Commit(tasks: edit.TaskEdits.Count > 0, notes: false);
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
        var board = BoardOf(data, args).Board;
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
        return new()
        {
            ["boardId"] = board.Id,
            ["movedCount"] = moved,
            ["updatedAt"] = Iso(board.UpdatedAt),
            ["revision"] = RevisionOf(ContentView(data, board, geometry: true)),
        };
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
        return ThemeResult(data, (string?)args["themeId"] is { } id ? ThemeOf(all, id) : CurrentThemeOf(data, all));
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
}

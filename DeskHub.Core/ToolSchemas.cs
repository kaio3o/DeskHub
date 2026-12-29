using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub;

// 工具定義：tools/list 回傳的 schema，同時也是參數驗證的唯一依據。
static class ToolSchemas
{
    public static readonly string[] NoteColors = ["", "lavender", "amber", "mint", "rose", "sky"];     // StickyBoardView.Papers
    public static readonly string[] BoardColors = ["", "amber", "sage", "sky", "rose", "violet"];      // CanvasBoardView.GroupColorTags
    static readonly string[] Anchors = ["top", "bottom", "left", "right"];

    const int TitleMax = 200, TextMax = 20_000, IdMax = 200, OpsMax = 100;
    const string ColorRule = "勿跨元件混用色票鍵名：隨手記用 lavender/amber/mint/rose/sky，任務與白板用 amber/sage/sky/rose/violet，空字串表示未指定。";

    static JsonObject Type(string type, string? about)
    {
        var schema = new JsonObject { ["type"] = type };
        if (about != null) schema["description"] = about;
        return schema;
    }

    static JsonObject Str(int max, string? about = null)
    {
        var schema = Type("string", about);
        schema["maxLength"] = max;
        return schema;
    }

    static JsonObject Id(string? about = null) => Str(IdMax, about);
    static JsonObject Title(string? about = null) => Str(TitleMax, about);
    static JsonObject LongText(string? about = null) => Str(TextMax, about);
    static JsonObject Bool(string? about = null) => Type("boolean", about);
    static JsonObject Revision() => Id("選填。先前讀到的 revision；資料已被改過時會回 REVISION_CONFLICT，請重讀後再改。");

    static JsonObject OneOf(string[] values, string? about = null)
    {
        var schema = Type("string", about);
        schema["enum"] = new JsonArray([.. values.Select(v => JsonValue.Create(v))]);
        return schema;
    }

    static JsonObject Int(int min, int max, string? about = null)
    {
        var schema = Type("integer", about);
        (schema["minimum"], schema["maximum"]) = (min, max);
        return schema;
    }

    static JsonObject Coordinate()
    {
        var schema = Type("number", "選填。省略時自動排在既有內容下方。");
        (schema["minimum"], schema["maximum"]) = (-1_000_000, 1_000_000);
        return schema;
    }

    static JsonObject List(JsonObject items, int max, string? about = null)
    {
        var schema = Type("array", about);
        (schema["items"], schema["maxItems"]) = (items, max);
        return schema;
    }

    static JsonObject Obj(JsonObject properties, params string[] required)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Length > 0) schema["required"] = new JsonArray([.. required.Select(r => JsonValue.Create(r))]);
        schema["additionalProperties"] = false;
        return schema;
    }

    static JsonObject NullableTime()
    {
        var schema = Id("HH:mm，24 小時制，要有截止日；到期前 10 分鐘會提醒。null 清除時間。");
        schema["type"] = new JsonArray("string", "null");
        return schema;
    }

    static JsonObject NullableDate()
    {
        var schema = Id("YYYY-MM-DD；null 清除截止日。");
        schema["type"] = new JsonArray("string", "null");
        return schema;
    }

    static JsonObject Limit() => Int(1, 200, "最多回傳幾筆，預設 100。");
    static JsonObject Column(string about) => Int(0, 2, about);

    static readonly JsonObject Op = Obj(new()
    {
        ["type"] = OneOf(["add_node", "update_node", "delete_node", "connect", "disconnect", "group_nodes"]),
        ["opId"] = Id("選填，原樣回傳以便對照。"),
        ["kind"] = OneOf(["task", "text", "link", "group"], "add_node 必填。"),
        ["tempId"] = Id("add_node：暫時代號，同一批後面的 op 可以拿它當節點 ID。"),
        ["nodeId"] = Id("update_node、delete_node 必填。"),
        ["title"] = Title("add_node 必填。"),
        ["content"] = LongText(),
        ["url"] = Str(2000, "只用於 link 節點，限 http/https。"),
        ["colorTag"] = OneOf(BoardColors, ColorRule),
        ["groupId"] = Id("所屬群組節點 ID；update_node 傳空字串表示移出群組。group_nodes 必填。"),
        ["linkedTaskId"] = Id("add_node：連動既有任務，標題與內容以該任務為準。"),
        ["x"] = Coordinate(),
        ["y"] = Coordinate(),
        ["collapsed"] = Bool("update_node：只用於 group 節點。"),
        ["done"] = Bool("update_node：只用於 task 節點。"),
        ["cascadeEdges"] = Bool("delete_node：一併刪除連線，預設 true；false 時若仍有連線則拒絕。"),
        ["fromId"] = Id("connect 必填；disconnect 可與 toId 一起用來指定連線。"),
        ["toId"] = Id(),
        ["fromAnchor"] = OneOf(Anchors, "connect：預設 right。"),
        ["toAnchor"] = OneOf(Anchors, "connect：預設 left。"),
        ["label"] = Title("connect：連線文字。"),
        ["edgeId"] = Id("disconnect：連線 ID。"),
        ["nodeIds"] = List(Id(), 1000, "group_nodes 必填。"),
    }, "type");

    static JsonObject Num(int min, int max, string? about = null)
    {
        var schema = Type("number", about);
        (schema["minimum"], schema["maximum"]) = (min, max);
        return schema;
    }

    static JsonObject Map(IEnumerable<(string Key, JsonObject Value)> properties) =>
        Obj(new([.. properties.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Key, p.Value))]));

    // 鍵名不逐一列出（39 個很佔 token），由 ThemeFiles.Check 擋下不認得的。
    static JsonObject ColorMap()
    {
        var schema = Type("object", "鍵名見 get_theme 的 colorGuide。值是 #RRGGBB 或 #AARRGGBB。");
        (schema["properties"], schema["additionalProperties"]) = (new JsonObject(), Str(40));
        return schema;
    }

    static readonly (string Name, string About, JsonObject Input)[] Tools =
    [
        ("list_notes", "列出 DeskHub 隨手記。count 是符合條件的總數，可能大於回傳筆數。" + ColorRule, Obj(new()
        {
            ["query"] = Title("搜尋標題與內容，不分大小寫。"),
            ["pinned"] = Bool(),
            ["colorTag"] = OneOf(NoteColors, ColorRule),
            ["includeArchived"] = Bool("包含封存的隨手記，預設 false。"),
            ["limit"] = Limit(),
        })),
        ("create_note", "新增一則隨手記。" + ColorRule, Obj(new()
        {
            ["title"] = Title(),
            ["content"] = LongText(),
            ["colorTag"] = OneOf(NoteColors, ColorRule),
            ["pinned"] = Bool(),
        }, "content")),
        ("update_note", "修改一則隨手記，只覆寫有傳入的欄位。" + ColorRule, Obj(new()
        {
            ["id"] = Id(),
            ["title"] = Title(),
            ["content"] = LongText(),
            ["colorTag"] = OneOf(NoteColors, ColorRule),
            ["pinned"] = Bool(),
            ["expectedRevision"] = Revision(),
        }, "id")),
        ("promote_note_to_task", "把隨手記轉成任務，預設保留原隨手記並放進待辦池。colorTag 是任務的色票。" + ColorRule, Obj(new()
        {
            ["noteId"] = Id(),
            ["afterAction"] = OneOf(["keep", "delete"], "預設 keep；delete 會刪除原隨手記，可透過 undo_last_action 復原。"),
            ["dueDate"] = Id("YYYY-MM-DD"),
            ["colorTag"] = OneOf(BoardColors, ColorRule),
            ["inBacklog"] = Bool("預設 true。"),
            ["expectedRevision"] = Revision(),
        }, "noteId")),
        ("list_tasks", "列出任務。count 是符合條件的總數，可能大於回傳筆數。" + ColorRule, Obj(new()
        {
            ["column"] = Column("0 待處理、1 進行中、2 已完成。待辦池的任務也算 0，可搭配 inBacklog 區分。"),
            ["inBacklog"] = Bool("true 只列待辦池。"),
            ["inInbox"] = Bool("true 只列收件匣（待確認項目）。"),
            ["source"] = Str(60, "依來源類型篩選（例如 bookmarklet、mcp、github、notion、gmail）。"),
            ["colorTag"] = OneOf(BoardColors, ColorRule),
            ["dueFrom"] = Id("截止日下限（含），YYYY-MM-DD。"),
            ["dueTo"] = Id("截止日上限（含），YYYY-MM-DD。"),
            ["query"] = Title("搜尋標題與備註，不分大小寫。"),
            ["limit"] = Limit(),
        })),
        ("upsert_task", "有 id 就更新任務，沒有就新增（title 必填）。只覆寫有傳入的欄位；steps 會整份取代。新增時若帶 sourceId 或 sourceUrl，會自動防重複並回傳既有項目（duplicate: true）。" + ColorRule, Obj(new()
        {
            ["id"] = Id(),
            ["title"] = Title(),
            ["note"] = LongText(),
            ["column"] = Column("0 待處理、1 進行中、2 已完成。只傳 column 會把任務移出待辦池與收件匣。"),
            ["inBacklog"] = Bool("只傳 true 會把任務移回待辦池並回到 0。"),
            ["inInbox"] = Bool("true 放入收件匣（待確認）；設為 false 代表已確認。"),
            ["source"] = Str(60, "來源類型（例如 manual、bookmarklet、mcp、notion、gmail、github）。"),
            ["sourceId"] = Id("來源端唯一識別碼，用於防重複。"),
            ["sourceUrl"] = Str(2000, "來源網址，只收 http/https；無 sourceId 時也會用於防重複。"),
            ["dueDate"] = NullableDate(),
            ["dueTime"] = NullableTime(),
            ["colorTag"] = OneOf(BoardColors, ColorRule),
            ["repeat"] = OneOf(Repeats.Keys, "重複頻率，review 是遺忘曲線，空字串取消重複。重複任務設成 column 2 時會記為完成，並回到 0、把截止日推到下一次。"),
            ["steps"] = List(Obj(new() { ["name"] = Title(), ["done"] = Bool("預設 false。") }, "name"), 100),
            ["expectedRevision"] = Revision(),
        })),
        ("list_boards", "列出專案白板與子白板。", Obj(new() { ["includeShelved"] = Bool("包含收起來的白板，預設 false。") })),
        ("get_board", "讀取一塊白板的節點與連線。連動任務的節點以任務的標題、備註與完成狀態為準。" + ColorRule, Obj(new()
        {
            ["boardId"] = Id(),
            ["includeGeometry"] = Bool("附上 x/y/width/height，預設 false。"),
            ["compact"] = Bool("只想看內容時設 true，省很多 token：節點用編號 n 代替 ID，連線寫成「1->2: 文字」，不附色票、連動任務和座標。編號不能拿來修改白板。預設 false。"),
        }, "boardId")),
        ("apply_board_ops", "批次修改一塊白板，最多 100 筆。連動任務的節點改標題、內容或完成狀態時，任務本身也會跟著改。沒給座標時，改完可以再呼叫 auto_layout_board。" + ColorRule, Obj(new()
        {
            ["boardId"] = Id(),
            ["clientRequestId"] = Id("選填，原樣回傳。"),
            ["atomic"] = Bool("預設 true：任一筆有錯就整批不套用。false 則逐筆套用，略過有錯的。"),
            ["expectedRevision"] = Revision(),
            ["ops"] = List(Op, OpsMax),
        }, "boardId", "ops")),
        ("auto_layout_board", "依連線自動排列白板節點，並讓群組框包住成員。只改位置與群組框大小。", Obj(new()
        {
            ["boardId"] = Id(),
            ["scope"] = OneOf(["all", "group"], "預設 all。"),
            ["groupId"] = Id("scope 為 group 時必填。"),
            ["direction"] = OneOf(["lr", "tb"], "lr 由左到右（預設），tb 由上到下。"),
            ["fixedNodeIds"] = List(Id(), 1000, "不移動的節點。"),
            ["expectedRevision"] = Revision(),
        }, "boardId")),
        ("create_child_board", "替白板上的節點建立子白板並回傳它的 boardId，之後用 apply_board_ops 填內容。節點已經有子白板時回傳原本那塊（created 為 false）。", Obj(new()
        {
            ["boardId"] = Id(),
            ["nodeId"] = Id("要放子白板的節點，不能是群組。"),
            ["expectedRevision"] = Revision(),
        }, "boardId", "nodeId")),
        ("search_all", "一次搜尋任務、隨手記（含封存）、所有白板與子白板的節點，不分大小寫。用空白隔開的關鍵字要全部出現。count 是總數，可能大於回傳筆數。", Obj(new()
        {
            ["query"] = Title(),
            ["limit"] = Limit(),
        }, "query")),
        ("delete_item", "把一個任務或一則隨手記移到 DeskHub 的回收桶，使用者 30 天內可以還原。已同步到 Google 的任務，對應的行程也會移除。", Obj(new()
        {
            ["type"] = OneOf(["task", "note"]),
            ["id"] = Id(),
            ["expectedRevision"] = Revision(),
        }, "type", "id")),
        ("list_events", "唯讀列出 DeskHub 顯示的 Google 日曆行程，內容是上次同步的結果。全天行程的 end 是結束的隔天。", Obj(new()
        {
            ["from"] = Id("YYYY-MM-DD，預設今天。"),
            ["to"] = Id("YYYY-MM-DD（含），預設和 from 同一天，最多 62 天。"),
            ["limit"] = Limit(),
        })),
        ("list_themes", "列出內建與自訂的外觀主題，以及目前使用中的是哪一款。", Obj([])),
        ("get_theme", "讀取一款主題的所有顏色、圓角、邊框與字型；colorGuide 說明每個顏色鍵名的用途。", Obj(new() { ["themeId"] = Id("省略時讀取目前使用中的主題。") })),
        ("save_theme", "新增或修改自訂主題，只要傳想改的值。改顏色前先用 get_theme 看 colorGuide。沒有 themeId 就新增一款（name 必填）；內建主題不能改，請用 basedOn 複製。存檔不會切換主題，但修改使用中的主題會立即生效。回傳的 contrastProblems 列出看不清楚的文字組合，請修正到清空為止。", Obj(new()
        {
            ["themeId"] = Id("要修改的自訂主題 ID。"),
            ["basedOn"] = Id("新增時以哪一款主題為底，預設是使用中的主題。"),
            ["name"] = Str(40),
            ["subtitle"] = Str(40, "一句話說明風格。"),
            ["colors"] = ColorMap(),
            ["radius"] = Map(ThemeKeys.Radius.Select(k => (k, Num(0, ThemeKeys.RadiusMax)))),
            ["borderWidth"] = Num(0, ThemeKeys.BorderMax, "外框粗細"),
            ["font"] = Title("字型名稱，用逗號分隔，前面的優先。中文字型請放 Microsoft JhengHei UI。"),
            ["expectedRevision"] = Revision(),
        })),
        ("apply_theme", "切換使用中的主題，DeskHub 開著時立即生效。", Obj(new() { ["themeId"] = Id() }, "themeId")),
        ("list_undo", "列出最近的 AI 操作復原紀錄（最多保留 50 步），可查看任務、隨手記與白板的變更歷史。", Obj(new() { ["limit"] = Int(1, 50, "最多回傳幾筆，預設 20。") })),
        ("undo_last_action", "復原最近一筆（或指定 id 的）AI 操作，包含任務、隨手記與白板的修改和刪除。AI 新增的項目會移到回收桶。內容在那之後又改過時不會動，回傳 REVISION_CONFLICT。", Obj(new() { ["id"] = Id("選填。指定要復原的紀錄 ID；省略時復原最新一筆。") })),
    ];

    public static JsonArray ListAll() => new([.. Tools.Select(t => new JsonObject
    {
        ["name"] = t.Name,
        ["description"] = IsReadOnly(t.Name) ? t.About + "沒列出的欄位代表空值或 false。" : t.About,
        ["inputSchema"] = t.Input.DeepClone(),
        ["annotations"] = new JsonObject { ["readOnlyHint"] = IsReadOnly(t.Name) },
    })]);

    public static IEnumerable<string> ReadOnlyNames => Tools.Select(t => t.Name).Where(IsReadOnly);

    // 命令列的 key=value 轉成工具參數；型別錯誤留給 Validate 回報。
    public static JsonObject ParseArgs(string name, IEnumerable<string> pairs)
    {
        var properties = Tools.FirstOrDefault(t => t.Name == name).Input?["properties"];
        var args = new JsonObject();
        foreach (var pair in pairs)
        {
            if (pair.Split('=', 2) is not [var key, var text]) throw Invalid($"Expected key=value: {pair}");
            args[key] = (string?)properties?[key]?["type"] switch
            {
                "boolean" when bool.TryParse(text, out var flag) => flag,
                "integer" when int.TryParse(text, out var number) => JsonNode.Parse($"{number}"), // Check 要能轉成 double，直接放 int 不行
                _ => text,
            };
        }
        return args;
    }

    public static bool Exists(string name) => Tools.Any(t => t.Name == name);
    public static bool IsReadOnly(string name) => name.StartsWith("list_") || name.StartsWith("get_") || name.StartsWith("search_");

    public static void Validate(string name, JsonObject args)
    {
        var tool = Tools.FirstOrDefault(t => t.Name == name);
        if (tool.Name == null) throw new ToolException(ToolException.InvalidArgs, $"Unknown command: {name}");
        Check(args, tool.Input, "args");
    }

    public static void ValidateOp(JsonNode? op) => Check(op, Op, "op");

    // 只支援上面用到的 JSON Schema 關鍵字。
    static void Check(JsonNode? value, JsonObject schema, string at)
    {
        string[] types = schema["type"] is JsonArray many ? [.. many.Select(t => (string)t!)] : [(string)schema["type"]!];
        if (!types.Any(t => Is(value, t))) throw Invalid($"{at} must be {string.Join(" or ", types)}.");

        if (schema["enum"] is JsonArray allowed && !allowed.Any(v => (string)v! == (string)value!))
            throw Invalid($"{at} must be one of: {string.Join(", ", allowed.Select(v => $"\"{v}\""))}.");
        if (schema["maxLength"] is { } maxLength && value is JsonValue && ((string)value!).Length > (int)maxLength)
            throw new ToolException(ToolException.LimitExceeded, $"{at} exceeds {maxLength} characters.");
        if (schema["minimum"] is { } min && ((double)value! < (int)min || (double)value! > (int)schema["maximum"]!))
            throw Invalid($"{at} must be between {min} and {schema["maximum"]}.");

        if (value is JsonArray list)
        {
            if (list.Count > (int)schema["maxItems"]!) throw new ToolException(ToolException.LimitExceeded, $"{at} exceeds {schema["maxItems"]} items.");
            if (schema["items"] == Op) return; // 逐筆驗證，才能回報是哪一筆有錯
            for (var i = 0; i < list.Count; i++) Check(list[i], (JsonObject)schema["items"]!, $"{at}[{i}]");
        }
        if (value is not JsonObject obj) return;
        var properties = (JsonObject)schema["properties"]!;
        foreach (var name in schema["required"] as JsonArray ?? [])
            if (!obj.ContainsKey((string)name!)) throw Invalid($"{at}.{name} is required.");
        foreach (var (key, child) in obj)
            Check(child, properties[key] as JsonObject ?? schema["additionalProperties"] as JsonObject ?? throw Invalid($"{at}.{key} is not supported."), $"{at}.{key}");
    }

    static bool Is(JsonNode? value, string type) => (type, value?.GetValueKind() ?? JsonValueKind.Null) switch
    {
        ("null", JsonValueKind.Null) => true,
        ("string", JsonValueKind.String) => true,
        ("boolean", JsonValueKind.True or JsonValueKind.False) => true,
        ("number", JsonValueKind.Number) => true,
        ("integer", JsonValueKind.Number) => value!.AsValue().TryGetValue<int>(out _),
        ("array", JsonValueKind.Array) => true,
        ("object", JsonValueKind.Object) => true,
        _ => false,
    };

    static ToolException Invalid(string message) => new(ToolException.InvalidArgs, message);
}

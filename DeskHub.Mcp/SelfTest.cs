using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub.Mcp;

// --selftest [DeskHub.exe]：核心契約、離線模式與併發；給了主程式路徑就連即時模式一起測。
// 全部在暫存資料夾進行，不碰使用者的資料。
static class SelfTest
{
    static int failures;

    static void Check(bool ok, string what)
    {
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    }

    static void Throws(string code, string what, Action act)
    {
        try { act(); Check(false, $"{what}（沒有拋錯）"); }
        catch (ToolException e) { Check(e.Code == code, $"{what} → {e.Code}"); }
    }

    static JsonObject Args(string json) => (JsonObject)Wire.Parse(json)!;

    public static async Task<int> RunAsync(string? appPath)
    {
        var dir = Directory.CreateTempSubdirectory("deskhub-mcp").FullName;
        try
        {
            Contracts();
            Layout();
            Themes();
            await SyncTests.RunAsync(Path.Combine(dir, "sync"), Check);
            await OfflineAsync(Path.Combine(dir, "offline"));
            if (appPath != null) await LiveAsync(Path.Combine(dir, "live"), Path.GetFullPath(appPath));
        }
        finally { Directory.Delete(dir, true); }
        Console.WriteLine(failures == 0 ? "全部通過" : $"{failures} 項失敗");
        return failures == 0 ? 0 : 1;
    }

    #region 核心契約

    sealed class MemoryData : IHubData
    {
        public readonly Dictionary<string, string> Boards = [];
        public List<TodoTask> Tasks { get; } = [];
        public List<NoteItem> Notes { get; } = [];
        public ActionUndoStore UndoStore { get; } = ActionUndoStore.InMemory();
        public List<BoardIndexEntry> BoardIndex() => [.. Boards.Keys.Select(id => new BoardIndexEntry { Id = id, Name = id })];
        public BoardData? ReadBoard(string id) => Boards.TryGetValue(id, out var json) ? JsonSerializer.Deserialize<BoardData>(json, DataJson.Options) : null;
        public void SaveBoard(BoardData board) => Boards[board.Id] = JsonSerializer.Serialize(board, DataJson.Options);
        public void Commit(bool tasks, bool notes) { }
        public readonly List<TrashItem> Trashed = [];
        public void PutInTrash(TrashItem item) => Trashed.Add(item);
        public void TakeFromTrash(HashSet<string> ids) => Trashed.RemoveAll(x => ids.Contains(x.Task?.Id ?? x.Note?.Id ?? ""));
        public readonly List<GoogleEvent> Events = [];
        public IEnumerable<GoogleEvent> EventsOn(DateTime day) => Events.Where(e => e.OccursOn(day) && e.ShownIn([]));
        readonly List<Theme> themes = [];
        public (List<Theme> Themes, List<string> Problems) CustomThemes() => ([.. themes], []);
        public void SaveTheme(Theme theme) { themes.RemoveAll(t => t.Id == theme.Id); themes.Add(theme); }
        public string CurrentTheme { get; set; } = ThemeFiles.DefaultId;
        public string? AccentOverride => null;
    }

    static JsonObject Run(IHubData data, string name, string json)
    {
        var args = Args(json);
        ToolSchemas.Validate(name, args);
        return HubTools.Run(data, name, args);
    }

    static void Contracts()
    {
        var data = new MemoryData();

        // 色票分流
        Run(data, "create_note", """{"content":"a","colorTag":"mint"}""");
        Throws("INVALID_ARGS", "隨手記不收白板色票", () => Run(data, "create_note", """{"content":"a","colorTag":"sage"}"""));
        Run(data, "upsert_task", """{"title":"t","colorTag":"sage"}""");
        Throws("INVALID_ARGS", "任務不收隨手記色票", () => Run(data, "upsert_task", """{"title":"t","colorTag":"mint"}"""));
        Throws("LIMIT_EXCEEDED", "內容長度上限", () => Run(data, "create_note", $$"""{"content":"{{new string('x', 20001)}}"}"""));
        Throws("INVALID_ARGS", "不認得的參數", () => Run(data, "create_note", """{"content":"a","path":"C:/x"}"""));

        // NaN 座標
        var json = JsonSerializer.Serialize(data.Notes, DataJson.Options);
        Check(JsonSerializer.Deserialize<List<NoteItem>>(json, DataJson.Options) is [{ HasBoardPosition: false, ColorTag: "mint" }], "NaN 座標可以來回序列化");

        // revision
        static string Rev(JsonObject result, string key) => (string)result[key]!["revision"]!;
        var note = data.Notes[0];
        var first = Rev(Run(data, "update_note", $$"""{"id":"{{note.Id}}"}"""), "note");
        (note.X, note.Y) = (5, 5);
        Check(first == Rev(Run(data, "update_note", $$"""{"id":"{{note.Id}}","expectedRevision":"{{first}}"}"""), "note"), "revision 穩定，不受排位影響");
        var second = Rev(Run(data, "update_note", $$"""{"id":"{{note.Id}}","title":"新","expectedRevision":"{{first}}"}"""), "note");
        Check(second != first && note.Content == "a", "內容改變時 revision 跟著變，沒傳的欄位不動");
        Throws("REVISION_CONFLICT", "過期的 revision", () => Run(data, "update_note", $$"""{"id":"{{note.Id}}","title":"舊","expectedRevision":"{{first}}"}"""));

        // 任務
        var id = (string)Run(data, "upsert_task", """{"title":"買票","column":2,"dueDate":"2026-12-31"}""")["task"]!["id"]!;
        var task = data.Tasks.First(t => t.Id == id);
        Check(task is { IsDone: true, CompletedAt: not null }, "新增完成的任務會記完成時間");
        Run(data, "upsert_task", $$"""{"id":"{{id}}","column":1,"dueDate":null}""");
        Check(task is { Column: 1, CompletedAt: null, DueDate: null, Title: "買票" }, "重開任務清掉完成時間，null 清掉截止日");
        Run(data, "upsert_task", $$"""{"id":"{{id}}","repeat":"daily"}""");
        Run(data, "upsert_task", $$"""{"id":"{{id}}","column":2}""");
        Check(task is { Column: 0, Repeat: "daily", RepeatCount: 1 } && task.DueDate == DateTime.Today.AddDays(1), "完成重複任務會排到下一次");
        Run(data, "upsert_task", $$"""{"id":"{{id}}","repeat":"","column":1,"dueDate":null}""");
        Run(data, "upsert_task", $$"""{"id":"{{id}}","dueDate":"2026-12-31","dueTime":"15:00"}""");
        Check(task.DueAt == new DateTime(2026, 12, 31, 15, 0, 0), "截止時間寫得進去");
        Run(data, "upsert_task", $$"""{"id":"{{id}}","dueDate":"2027-01-02"}""");
        Check((string?)Run(data, "list_tasks", """{"query":"買票"}""")["tasks"]![0]!["dueTime"] == "15:00", "只改日期時保留時間");
        Throws("INVALID_ARGS", "不存在的時間", () => Run(data, "upsert_task", $$"""{"id":"{{id}}","dueTime":"24:00"}"""));
        Run(data, "upsert_task", $$"""{"id":"{{id}}","dueDate":null}""");
        Check(task.DueTime == null, "清掉截止日會一起清掉時間");
        Throws("INVALID_ARGS", "沒有截止日不能只給時間", () => Run(data, "upsert_task", $$"""{"id":"{{id}}","dueTime":"15:00"}"""));
        note.Archived = true;
        Check((int)Run(data, "list_notes", "{}")["count"]! == data.Notes.Count - 1 && (int)Run(data, "list_notes", """{"includeArchived":true}""")["count"]! == data.Notes.Count, "封存的隨手記預設不列出");
        note.Archived = false;
        Throws("INVALID_ARGS", "不存在的日期", () => Run(data, "upsert_task", """{"title":"x","dueDate":"2026-02-30"}"""));
        Throws("INVALID_ARGS", "新增任務要有標題", () => Run(data, "upsert_task", """{"note":"x"}"""));
        var count = data.Notes.Count;
        Run(data, "promote_note_to_task", $$"""{"noteId":"{{note.Id}}"}""");
        Check(data.Notes.Count == count && data.Tasks[^1] is { Title: "新", Note: "a", InBacklog: true }, "轉任務預設保留隨手記");
        Run(data, "promote_note_to_task", $$"""{"noteId":"{{note.Id}}","afterAction":"delete"}""");
        Check(data.Notes.Count == count - 1, "afterAction=delete 才刪除");

        // 白板批次
        data.SaveBoard(new BoardData { Id = "b" });
        var before = data.Boards["b"];
        var failed = Run(data, "apply_board_ops", """
            {"boardId":"b","ops":[{"type":"add_node","kind":"text","title":"A","tempId":"a"},{"type":"connect","fromId":"a","toId":"nope","opId":"bad"}]}
            """);
        Check(data.Boards["b"] == before && failed["applied"]!.AsArray().Count == 0 && (string)failed["errors"]![0]!["opId"]! == "bad", "atomic 失敗不留半成品");

        var done = Run(data, "apply_board_ops", $$"""
            {"boardId":"b","ops":[
              {"type":"add_node","kind":"group","title":"G","tempId":"g"},
              {"type":"add_node","kind":"text","title":"A","tempId":"a","groupId":"g"},
              {"type":"add_node","kind":"task","title":"忽略","tempId":"t","linkedTaskId":"{{id}}"},
              {"type":"connect","fromId":"a","toId":"t"},
              {"type":"update_node","nodeId":"t","title":"改名","done":true}]}
            """);
        var board = data.ReadBoard("b")!;
        Check(done["errors"]!.AsArray().Count == 0 && board.Edges is [var edge] && edge.FromId == board.Nodes[1].Id && edge.ToId == board.Nodes[2].Id, "tempId 連線解析正確");
        Check(task is { Title: "改名", IsDone: true }, "改連動節點會改到任務");

        var partial = Run(data, "apply_board_ops", """
            {"boardId":"b","atomic":false,"ops":[
              {"type":"add_node","kind":"link","title":"壞","url":"file:///C:/Windows/notepad.exe"},
              {"type":"add_node","kind":"image","title":"壞"},
              {"type":"add_node","kind":"text","title":"壞","mediaPath":"x.png"},
              {"type":"add_node","kind":"link","title":"好","url":"https://example.com"}]}
            """);
        Check(partial["errors"]!.AsArray().Count == 3 && partial["applied"]!.AsArray().Count == 1, "atomic=false 只略過有錯的；擋下本機路徑、圖片節點與 mediaPath");
        var groupId = board.Nodes[0].Id;
        Run(data, "apply_board_ops", $$"""{"boardId":"b","ops":[{"type":"delete_node","nodeId":"{{groupId}}"}]}""");
        Check(data.ReadBoard("b")!.Nodes is { Count: 3 } rest && rest.All(n => n.GroupId == null), "刪群組保留成員");
        var many = string.Join(",", Enumerable.Repeat("""{"type":"disconnect","edgeId":"x"}""", 101));
        Throws("LIMIT_EXCEEDED", "一批最多 100 筆", () => Run(data, "apply_board_ops", $$"""{"boardId":"b","ops":[{{many}}]}"""));
        var compact = Run(data, "get_board", """{"boardId":"b","compact":true}""")["board"]!;
        Check((string?)compact["edges"]![0] == "1->2" && (int)compact["nodes"]![1]!["n"]! == 2 && compact["nodes"]![0]!["id"] == null
            && (string?)compact["revision"] == (string?)Run(data, "get_board", """{"boardId":"b"}""")["board"]!["revision"], "精簡模式用編號代替 ID，revision 不變");
        // 子白板、跨元件搜尋、軟刪除、行程
        var nodeId = data.ReadBoard("b")!.Nodes.First(n => n.Title == "A").Id;
        var childArgs = $$"""{"boardId":"b","nodeId":"{{nodeId}}"}""";
        var child = Run(data, "create_child_board", childArgs);
        var childId = (string)child["boardId"]!;
        Check((bool)child["created"]! && data.ReadBoard(childId) is { Name: "A", ParentBoardId: "b" } && (string)Run(data, "create_child_board", childArgs)["boardId"]! == childId, "建立子白板，重複呼叫拿到同一塊");
        Run(data, "apply_board_ops", $$"""{"boardId":"{{childId}}","ops":[{"type":"add_node","kind":"text","title":"深處的節點","content":"Alpha beta"}]}""");
        var found = Run(data, "search_all", """{"query":"ALPHA 節點"}""");
        Check((int)found["count"]! == 1 && (string?)found["results"]![0]!["boardId"] == childId, "搜尋得到子白板裡的節點");
        Throws("INVALID_ARGS", "空白的搜尋", () => Run(data, "search_all", """{"query":"  "}"""));
        Throws("REVISION_CONFLICT", "過期的 revision 不刪除", () => Run(data, "delete_item", $$"""{"type":"task","id":"{{id}}","expectedRevision":"000000000000"}"""));
        Check(data.Tasks.Contains(task) && data.Trashed.Count == 0, "沒刪成時原處不動");
        Run(data, "delete_item", $$"""{"type":"task","id":"{{id}}"}""");
        Check(!data.Tasks.Contains(task) && data.Trashed is [{ Task: { } gone }] && gone == task, "刪除的任務進回收桶");
        Throws("INVALID_ARGS", "不能刪白板", () => Run(data, "delete_item", """{"type":"board","id":"b"}"""));
        data.Events.Add(new GoogleEvent { Id = "e", Title = "出差", IsAllDay = true, Start = new(2026, 12, 30), End = new(2027, 1, 2) });
        data.Events.Add(new GoogleEvent { Id = "t", Title = "任務那份", IsAllDay = true, DeskHubTaskId = "x", Start = new(2026, 12, 30), End = new(2026, 12, 31) });
        Check((int)Run(data, "list_events", """{"from":"2026-12-29","to":"2027-01-05"}""")["count"]! == 1 && (int)Run(data, "list_events", """{"from":"2027-01-02"}""")["count"]! == 0, "跨日行程只列一次，任務同步的不列");
        Throws("INVALID_ARGS", "行程範圍上限", () => Run(data, "list_events", """{"from":"2026-01-01","to":"2026-12-31"}"""));
        Throws("NOT_FOUND", "找不到白板", () => Run(data, "get_board", """{"boardId":"../todo"}"""));

        // AI 操作復原（N12）
        var undoData = new MemoryData();
        undoData.SaveBoard(new BoardData { Id = "ub" });
        var createdTaskId = (string)Run(undoData, "upsert_task", """{"title":"AI 新增任務","note":"初版"}""")["task"]!["id"]!;
        Check(undoData.Tasks.Count == 1, "AI 新增任務已建立");
        Run(undoData, "upsert_task", $$"""{"id":"{{createdTaskId}}","title":"AI 改名","column":1}""");
        Run(undoData, "apply_board_ops", $$"""
            {"boardId":"ub","ops":[
              {"type":"add_node","kind":"task","title":"-","tempId":"tn","linkedTaskId":"{{createdTaskId}}"},
              {"type":"add_node","kind":"text","title":"說明","tempId":"tx"},
              {"type":"connect","fromId":"tn","toId":"tx"},
              {"type":"update_node","nodeId":"tn","title":"從白板改名","done":true}]}
            """);
        var uTask = undoData.Tasks.First(t => t.Id == createdTaskId);
        Check(uTask is { Title: "從白板改名", IsDone: true } && undoData.ReadBoard("ub")!.Nodes.Count == 2 && undoData.ReadBoard("ub")!.Edges.Count == 1, "白板批次修改與連動任務已生效");
        Run(undoData, "undo_last_action", "{}");
        var uTaskAfterBoardUndo = undoData.Tasks.First(t => t.Id == createdTaskId);
        Check(undoData.ReadBoard("ub")!.Nodes.Count == 0 && undoData.ReadBoard("ub")!.Edges.Count == 0 && uTaskAfterBoardUndo is { Title: "AI 改名", Column: 1, IsDone: false }, "復原白板修改時同步還原連動任務");
        Run(undoData, "undo_last_action", "{}");
        Check(undoData.Tasks.First(t => t.Id == createdTaskId) is { Title: "AI 新增任務", Column: 0 }, "復原任務編輯/移動");
        Run(undoData, "undo_last_action", "{}");
        Check(undoData.Tasks.Count == 0, "復原新增任務會移除該任務");
        Throws("NOT_FOUND", "沒有可復原紀錄時回 NOT_FOUND", () => Run(undoData, "undo_last_action", "{}"));

        // 隨手記轉任務（含刪除原稿）復原
        var uNoteId = (string)Run(undoData, "create_note", """{"title":"原稿","content":"內容"}""")["note"]!["id"]!;
        Run(undoData, "promote_note_to_task", $$"""{"noteId":"{{uNoteId}}","afterAction":"delete"}""");
        Check(undoData.Notes.Count == 0 && undoData.Tasks.Count == 1, "轉任務刪除原稿已生效");
        Run(undoData, "undo_last_action", "{}");
        Check(undoData.Notes.Count == 1 && undoData.Notes[0].Id == uNoteId && undoData.Tasks.Count == 0, "復原轉任務會移除新任務並還原原稿");

        // 使用者後來又改過就不動；刪除也能復原；後來加的附件和專注時間要留著
        var guard = new MemoryData();
        guard.SaveBoard(new BoardData { Id = "gb" });
        var gid = (string)Run(guard, "upsert_task", """{"title":"原本","dueDate":"2030-01-02","dueTime":"15:00"}""")["task"]!["id"]!;
        Run(guard, "upsert_task", $$"""{"id":"{{gid}}","title":"AI 改的","dueDate":null}""");
        guard.Tasks[0].Title = "我改的";
        Throws("REVISION_CONFLICT", "使用者改過的任務不會被復原蓋掉", () => Run(guard, "undo_last_action", "{}"));
        Check(guard.Tasks[0].Title == "我改的" && guard.UndoStore.Count == 2, "拒絕復原時什麼都沒動");
        guard.Tasks[0].Title = "AI 改的";
        (guard.Tasks[0].FocusMinutes, guard.Tasks[0].Attachments) = (25, ["a.png|a.png"]);
        var same = guard.Tasks[0];
        Run(guard, "undo_last_action", "{}");
        Check(guard.Tasks[0] == same && same is { Title: "原本", DueClock: "15:00", FocusMinutes: 25, Attachments.Count: 1 }, "復原只動 AI 改得到的欄位");
        Run(guard, "delete_item", $$"""{"type":"task","id":"{{gid}}"}""");
        Run(guard, "undo_last_action", "{}");
        Check(guard.Tasks.Count == 1 && guard.Trashed.Count == 0, "復原刪除會放回來，回收桶不留重複的");
        Run(guard, "apply_board_ops", """{"boardId":"gb","ops":[{"type":"add_node","kind":"text","title":"AI"}]}""");
        var drawn = guard.ReadBoard("gb")!;
        drawn.Nodes.Add(new BoardNode { Title = "我畫的" });
        guard.SaveBoard(drawn);
        Throws("REVISION_CONFLICT", "使用者改過的白板不會被復原蓋掉", () => Run(guard, "undo_last_action", "{}"));
        Check(guard.ReadBoard("gb")!.Nodes.Count == 2, "白板維持使用者的版本");
        guard.UndoStore.Undo(guard, force: true);
        Check(guard.ReadBoard("gb")!.Nodes.Count == 0, "確認後可以強制復原");

        // 來源防重複：沒寫 source 也要比對得到，網址只收 http/https
        Run(guard, "upsert_task", """{"title":"信","sourceId":"m1","inInbox":true,"column":1}""");
        Check((bool?)Run(guard, "upsert_task", """{"title":"信","sourceId":"m1"}""")["duplicate"] == true && guard.Tasks[^1] is { InInbox: true, Column: 0 }, "沒寫來源時同樣的 sourceId 不重複新增");
        Throws("INVALID_ARGS", "來源網址不能是檔案", () => Run(guard, "upsert_task", """{"title":"x","sourceUrl":"file:///C:/x.exe"}"""));

        // 復原上限 50 步
        for (var i = 0; i < 60; i++)
            Run(undoData, "create_note", $$"""{"content":"n{{i}}"}""");
        Check(undoData.UndoStore.Count == ActionUndoStore.MaxSteps, "復原紀錄上限為 50 步");
        Check((int)Run(undoData, "list_undo", """{"limit":5}""")["entries"]!.AsArray().Count == 5, "list_undo limit 生效");
    }

    static void Layout()
    {
        static BoardNode Node(string id, string? group = null, string kind = "text") => new() { Id = id, Kind = kind, GroupId = group, Title = id, Width = 240, Height = 108 };
        static BoardEdge Edge(string from, string to) => new() { FromId = from, ToId = to };
        var data = new MemoryData();
        var pin = Node("pin");
        (pin.X, pin.Y) = (330, 0);
        data.SaveBoard(new BoardData
        {
            Id = "b",
            Nodes = [Node("a"), Node("b"), Node("c"), pin, Node("g", kind: "group"), Node("m1", "g"), Node("m2", "g"), Node("x"), Node("y"), Node("z")],
            Edges = [Edge("a", "b"), Edge("b", "c"), Edge("c", "a"), Edge("a", "m1"), Edge("m1", "m2"), Edge("gone", "a")],
        });
        foreach (var direction in new[] { "lr", "tb" })
        {
            Run(data, "auto_layout_board", $$"""{"boardId":"b","direction":"{{direction}}","fixedNodeIds":["pin"]}""");
            var nodes = data.ReadBoard("b")!.Nodes.ToDictionary(n => n.Id);
            bool Apart(BoardNode p, BoardNode q) => p.X + p.Width <= q.X || q.X + q.Width <= p.X || p.Y + p.Height <= q.Y || q.Y + q.Height <= p.Y;
            bool Inside(BoardNode n, BoardNode g) => n.X >= g.X && n.Y >= g.Y && n.X + n.Width <= g.X + g.Width && n.Y + n.Height <= g.Y + g.Height;
            var top = nodes.Values.Where(n => n.GroupId == null).ToList();
            Check(top.All(p => top.All(q => p == q || Apart(p, q))) && Apart(nodes["m1"], nodes["m2"]), $"{direction} 排版不重疊（含環與懸空連線）");
            Check(Inside(nodes["m1"], nodes["g"]) && Inside(nodes["m2"], nodes["g"]), $"{direction} 群組框包住成員");
            Check(nodes["pin"] is { X: 330, Y: 0 }, $"{direction} 固定節點不動");
            Check(direction == "lr" ? nodes["a"].X < nodes["b"].X && nodes["b"].X < nodes["c"].X : nodes["a"].Y < nodes["b"].Y && nodes["b"].Y < nodes["c"].Y, $"{direction} 依連線方向前進");
        }
        string Others() => string.Join(";", data.ReadBoard("b")!.Nodes.Where(n => n.Id is not ("g" or "m1" or "m2")).Select(n => $"{n.X},{n.Y}"));
        var others = Others();
        var again = Run(data, "auto_layout_board", """{"boardId":"b","scope":"group","groupId":"g"}""");
        Check((int)again["movedCount"]! > 0 && Others() == others, "scope=group 只動群組成員");
    }

    static void Themes()
    {
        var problems = ThemeFiles.BuiltIn.SelectMany(t => ThemeFiles.ContrastProblems(t).Select(p => $"{t.Id} {p}")).ToList();
        foreach (var theme in ThemeFiles.BuiltIn) ThemeFiles.Check(theme);
        Check(ThemeFiles.BuiltIn.Count == 9, "9 款內建主題都合法");
        Console.WriteLine($"     內建主題的對比提醒：{(problems.Count == 0 ? "無" : string.Join("；", problems))}");

        var data = new MemoryData();
        Throws("INVALID_ARGS", "內建主題不能改", () => Run(data, "save_theme", """{"themeId":"plum","name":"x"}"""));
        var made = Run(data, "save_theme", """{"name":"薄荷","basedOn":"ocean","colors":{"Accent":"#2DD4BF"},"radius":{"card":4}}""")["theme"]!;
        var ocean = ThemeFiles.BuiltIn.First(t => t.Id == "ocean");
        var saved = data.CustomThemes().Themes[0];
        Check(saved.Colors.Count(c => ocean.Colors[c.Key] != c.Value) == 1 && saved.Radius["card"] == 4 && saved.Radius["root"] == ocean.Radius["root"] && saved.BasedOn == "ocean", "只改有傳的值，其餘沿用原主題");
        Check(ocean.Colors["Accent"] == "#38BDF8", "複製不會動到內建主題");
        foreach (var bad in new[] { "red", "#12345", "#112233 #445566 145" })
            Throws("INVALID_ARGS", $"擋下不合法的顏色 {bad}", () => Run(data, "save_theme", $$"""{"name":"x","colors":{"Text":"{{bad}}"} }"""));
        Throws("INVALID_ARGS", "不認得的顏色鍵名", () => Run(data, "save_theme", """{"name":"x","colors":{"Nope":"#112233"}}"""));
        Throws("INVALID_ARGS", "顏色要是文字", () => Run(data, "save_theme", """{"name":"x","colors":{"Text":1}}"""));
        Check(Run(data, "get_theme", "{}")["colorGuide"] is JsonObject guide && guide.Count == ThemeKeys.Colors.Length, "get_theme 說明每個顏色的用途");
        Throws("INVALID_ARGS", "底色必須不透明", () => Run(data, "save_theme", """{"name":"x","colors":{"DialogPanel":"#80112233"}}"""));
        Throws("INVALID_ARGS", "字型不收路徑", () => Run(data, "save_theme", """{"name":"x","font":"file:///C:/x/#Font"}"""));
        var dim = Run(data, "save_theme", $$"""{"themeId":"{{made["id"]}}","colors":{"Text":"#0F1826","RootBackground":"#112233 #445566 145"},"expectedRevision":"{{made["revision"]}}"}""");
        Check(((JsonArray)dim["contrastProblems"]!).Any(p => ((string)p!).StartsWith("Text on DialogPanel")), "看不清楚的文字會提醒");
        Throws("REVISION_CONFLICT", "主題的 revision 衝突", () => Run(data, "save_theme", $$"""{"themeId":"{{made["id"]}}","name":"y","expectedRevision":"{{made["revision"]}}"}"""));
        Check((string)Run(data, "get_theme", "{}")["theme"]!["id"]! == "plum" && (string)Run(data, "apply_theme", $$"""{"themeId":"{{made["id"]}}"}""")["currentThemeId"]! == data.CurrentTheme, "讀取與切換目前主題");
    }

    #endregion

    #region 透過 stdio

    // 另外啟動一個 DeskHub.Mcp，和真正的 AI 工具一樣從 stdio 對話。
    sealed class Client : IDisposable
    {
        readonly Process process;
        int nextId;

        public Client(string dataDir)
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            info.Environment["DESKHUB_DATA_DIR"] = dataDir;
            process = Process.Start(info)!;
        }

        public Task SendAsync(string line) => process.StandardInput.WriteLineAsync(line);
        public async Task<JsonObject> ReadAsync() => (JsonObject)Wire.Parse(await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) ?? "null")!;

        public async Task<JsonObject> RequestAsync(string method, string parameters = "{}")
        {
            var id = ++nextId;
            await SendAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""");
            var reply = await ReadAsync();
            return (int?)reply["id"] == id ? reply : throw new InvalidDataException($"id 對不上：{Wire.Text(reply)}");
        }

        // 成功時回傳工具的 JSON；isError 時回傳 {"error": 文字}。
        public async Task<JsonObject> CallAsync(string tool, string arguments = "{}")
        {
            var result = (await RequestAsync("tools/call", $$"""{"name":"{{tool}}","arguments":{{arguments}}}"""))["result"]!;
            var text = (string)result["content"]![0]!["text"]!;
            return (bool?)result["isError"] == true ? new() { ["error"] = text } : Args(text);
        }

        public void Dispose()
        {
            process.StandardInput.Close(); // 用戶端關掉 stdin，伺服器就該自己結束
            Check(process.WaitForExit(5000) && process.ExitCode == 0, "stdin 關閉後正常結束");
            process.Dispose();
        }
    }

    static async Task<(int Code, string Output)> CliAsync(string dataDir, params string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, ["call", .. args]) { RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false) };
        info.Environment["DESKHUB_DATA_DIR"] = dataDir;
        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }

    static async Task ToolsAsync(Client client, string mode, string boardId)
    {
        var note = await client.CallAsync("create_note", """{"content":"買牛奶\n兩瓶 🥛","colorTag":"amber"}""");
        Check((string?)note["mode"] == mode && (string?)note["note"]?["content"] == "買牛奶\n兩瓶 🥛", $"{mode} 新增隨手記");
        var noteId = (string)note["note"]!["id"]!;
        var updated = await client.CallAsync("update_note", $$"""{"id":"{{noteId}}","pinned":true,"expectedRevision":"{{note["note"]!["revision"]}}"}""");
        Check((bool?)updated["note"]?["pinned"] == true, $"{mode} 修改隨手記");
        Check(((string?)(await client.CallAsync("update_note", $$"""{"id":"{{noteId}}","title":"x","expectedRevision":"000000000000"}"""))["error"])?.StartsWith("REVISION_CONFLICT") == true, $"{mode} revision 衝突");
        Check(((string?)(await client.CallAsync("update_note", """{"id":"nope"}"""))["error"])?.StartsWith("NOT_FOUND") == true, $"{mode} 找不到 ID");
        var task = await client.CallAsync("promote_note_to_task", $$"""{"noteId":"{{noteId}}","dueDate":"2026-12-31"}""");
        var taskId = (string?)task["task"]?["id"];
        Check((string?)task["task"]?["title"] == "買牛奶", $"{mode} 隨手記轉任務");
        Check((int?)(await client.CallAsync("upsert_task", $$"""{"id":"{{taskId}}","column":1,"steps":[{"name":"出門","done":true},{"name":"回家"}]}"""))["task"]?["column"] == 1, $"{mode} 更新任務");
        var listed = (JsonObject)(await client.CallAsync("list_tasks", """{"query":"買牛奶"}"""))["tasks"]![0]!;
        Check(!listed.ContainsKey("inBacklog") && !listed.ContainsKey("completedAt") && !listed.ContainsKey("repeat") && (int?)listed["column"] == 1
            && (bool?)listed["steps"]![0]!["done"] == true && listed["steps"]![1] is JsonObject { Count: 1 }, $"{mode} 省略空值，保留 0 和 true");
        Check((string?)(await client.CallAsync("upsert_task", $$"""{"id":"{{taskId}}","expectedRevision":"{{listed["revision"]}}"}"""))["task"]?["revision"] == (string?)listed["revision"], $"{mode} 省略空值後 revision 仍可用");
        Check((int?)(await client.CallAsync("list_tasks", """{"dueFrom":"2026-12-31","dueTo":"2026-12-31"}"""))["count"] == 1, $"{mode} 依截止日列任務");

        Check(((JsonArray)(await client.CallAsync("list_boards"))["boards"]!).Any(b => (string)b!["id"]! == boardId), $"{mode} 列出白板");
        var ops = await client.CallAsync("apply_board_ops", $$"""
            {"boardId":"{{boardId}}","ops":[{"type":"add_node","kind":"task","title":"-","tempId":"a","linkedTaskId":"{{taskId}}"},{"type":"add_node","kind":"text","title":"備忘","tempId":"b"},{"type":"connect","fromId":"a","toId":"b"}]}
            """.ReplaceLineEndings(" "));
        Check((ops["applied"] as JsonArray)?.Count == 3, $"{mode} 批次修改白板");
        var layout = await client.CallAsync("auto_layout_board", $$"""{"boardId":"{{boardId}}","expectedRevision":"{{ops["revision"]}}"}""");
        Check((string?)layout["mode"] == mode && layout["movedCount"] != null, $"{mode} 自動排版");
        var board = await client.CallAsync("get_board", $$"""{"boardId":"{{boardId}}","includeGeometry":true}""");
        Check((string?)board["board"]?["revision"] == (string?)layout["revision"] && (string?)board["board"]?["nodes"]?[0]?["title"] == "買牛奶", $"{mode} 讀回白板");
    }

    static async Task TrashAndEventsAsync(Client client, string mode, string dir)
    {
        var made = await client.CallAsync("create_note", """{"content":"要丟掉的"}""");
        var id = (string)made["note"]!["id"]!;
        Check((bool?)(await client.CallAsync("delete_item", $$"""{"type":"note","id":"{{id}}"}"""))["movedToTrash"] == true
            && File.ReadAllText(Path.Combine(dir, "trash.json")).Contains(id) && !File.ReadAllText(Path.Combine(dir, "notes.json")).Contains(id), $"{mode} 移到回收桶");
        Check((int?)(await client.CallAsync("list_events", """{"from":"2026-12-30"}"""))["count"] == 1, $"{mode} 讀取行程快取");
        Check((int?)(await client.CallAsync("search_all", """{"query":"兩瓶"}"""))["count"] >= 1, $"{mode} 跨元件搜尋");
    }

    const string EventCache = """[{"Id":"e","Title":"開會","Start":"2026-12-30T10:00:00","End":"2026-12-30T11:00:00"}]""";

    static async Task ThemeToolsAsync(Client client, string mode, string dir)
    {
        var made = await client.CallAsync("save_theme", """{"name":"測試主題","basedOn":"m3","colors":{"Accent":"#7DD3FC"}}""");
        var id = (string?)made["theme"]?["id"];
        Check((string?)made["mode"] == mode && File.Exists(Path.Combine(dir, "themes", id + ".json")), $"{mode} 新增自訂主題");
        Check((string?)(await client.CallAsync("apply_theme", $$"""{"themeId":"{{id}}"}"""))["currentThemeId"] == id, $"{mode} 套用主題");
        var settings = Args(File.ReadAllText(Path.Combine(dir, "settings.json")));
        Check((string?)settings["Theme"] == id && (string?)settings["LastBoardId"] == "keep", $"{mode} 只改 settings.json 的 Theme");
        Check((bool?)(await client.CallAsync("save_theme", $$"""{"themeId":"{{id}}","colors":{"Text":"#FFFFFF"} }"""))["created"] == false, $"{mode} 修改使用中的主題");
        File.WriteAllText(Path.Combine(dir, "themes", "hand.json"), """{"name":"手寫","basedOn":"paper","colors":{"Accent":"#7C3AED"}}""");
        File.WriteAllText(Path.Combine(dir, "themes", "bad.json"), """{"name":"壞","colors":{"Text":"nope"}}""");
        var list = await client.CallAsync("list_themes");
        Check(((JsonArray)list["themes"]!).Count == 11 && ((string?)list["warning"])?.Contains("bad.json") == true, $"{mode} 讀得到手寫主題，壞檔略過並提醒");
    }

    static async Task OfflineAsync(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "boards"));
        File.WriteAllText(Path.Combine(dir, "boards", "index.json"), """[{"Id":"b1","Name":"測試"}]""");
        File.WriteAllText(Path.Combine(dir, "boards", "b1.json"), """{"Id":"b1","Name":"測試"}""");
        File.WriteAllText(Path.Combine(dir, "gcal_cache.json"), EventCache);

        using (var client = new Client(dir))
        {
            var init = await client.RequestAsync("initialize", """{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"t","version":"1"}}""");
            Check((string?)init["result"]?["protocolVersion"] == "2024-11-05" && (string?)init["result"]?["serverInfo"]?["name"] == "deskhub-mcp", "initialize 相容舊版協議");
            Check((string?)(await client.RequestAsync("initialize", """{"protocolVersion":"2099-01-01"}"""))["result"]?["protocolVersion"] == "2025-03-26", "initialize 協商版本");
            await client.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            Check((await client.RequestAsync("ping"))["result"] is JsonObject { Count: 0 }, "notification 不回應，ping 回空物件");
            Check((await client.RequestAsync("tools/list"))["result"]?["tools"] is JsonArray { Count: 20 }, "tools/list 列出 20 個工具");
            Check((int?)(await client.RequestAsync("nope"))["error"]?["code"] == -32601, "未知 method");
            Check((int?)(await client.RequestAsync("tools/call"))["error"]?["code"] == -32602, "缺少 params.name");
            await client.SendAsync("{ broken");
            Check((int?)(await client.ReadAsync())["error"]?["code"] == -32700, "JSON 解析失敗");
            await ToolsAsync(client, "offline-file", "b1");
            await TrashAndEventsAsync(client, "offline-file", dir);
            File.WriteAllText(Path.Combine(dir, "settings.json"), """{"LastBoardId":"keep"}""");
            await ThemeToolsAsync(client, "offline-file", dir);
        }

        // 命令列：中文參數、型別轉換、只能讀
        var (code, text) = await CliAsync(dir, "list_tasks", "query=牛奶", "column=1", "limit=1");
        Check(code == 0 && (string?)Args(text)["tasks"]?[0]?["title"] == "買牛奶", "命令列讀取任務");
        Check(await CliAsync(dir, "create_note", "content=x") is (1, ""), "命令列不能寫入");
        Check(await CliAsync(dir, "list_tasks", "column=abc") is (1, "") && await CliAsync(dir, "list_tasks", "oops") is (1, ""), "命令列參數錯誤時回傳 1，stdout 不輸出");

        // 兩個實例同時寫
        async Task Write(string who)
        {
            using var client = new Client(dir);
            for (var i = 0; i < 25; i++) await client.CallAsync("create_note", $$"""{"content":"{{who}}{{i}}"}""");
        }
        await Task.WhenAll(Write("甲"), Write("乙"));
        var notes = JsonSerializer.Deserialize<List<NoteItem>>(File.ReadAllText(Path.Combine(dir, "notes.json")), DataJson.Options)!;
        Check(notes.Count(n => n.Content.StartsWith('甲')) == 25 && notes.Count(n => n.Content.StartsWith('乙')) == 25, "兩個實例併發寫入，50 則都在");

        // 主程式開著但 Pipe 不通：不准改走離線
        var hash = DataDir.Sha256Hex(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)).ToLowerInvariant(), 8);
        using (new Mutex(true, $"DeskHub.single.{hash}"))
        using (var client = new Client(dir))
        {
            var before = File.ReadAllText(Path.Combine(dir, "notes.json"));
            var reply = await client.CallAsync("create_note", """{"content":"不該寫入"}""");
            Check(((string?)reply["error"])?.Contains("IPC is busy") == true && File.ReadAllText(Path.Combine(dir, "notes.json")) == before, "DeskHub 開著但 Pipe 不通時回錯誤，不寫檔");
        }

        File.WriteAllText(Path.Combine(dir, "notes.json"), "{ broken");
        using (var client = new Client(dir))
            Check((await client.CallAsync("list_notes"))["warning"] != null && Directory.GetFiles(dir, "notes.json.bak-*").Length == 1, "損壞的資料檔會備份並附上 warning");
    }

    static async Task LiveAsync(string dir, string appPath)
    {
        Directory.CreateDirectory(Path.Combine(dir, "boards"));
        File.WriteAllText(Path.Combine(dir, "boards", "index.json"), """[{"Id":"b1","Name":"測試"}]""");
        File.WriteAllText(Path.Combine(dir, "boards", "b1.json"), """{"Id":"b1","Name":"測試"}""");
        File.WriteAllText(Path.Combine(dir, "settings.json"), """{"LastBoardId":"keep"}""");
        File.WriteAllText(Path.Combine(dir, "gcal_cache.json"), EventCache);
        var info = new ProcessStartInfo(appPath);
        info.Environment["DESKHUB_DATA_DIR"] = dir;
        using var app = Process.Start(info)!;
        try
        {
            using var client = new Client(dir);
            var mode = "";
            for (var i = 0; i < 60 && mode != "live-ipc"; i++)
            {
                mode = (string?)(await client.CallAsync("list_notes"))["mode"] ?? "";
                await Task.Delay(250);
            }
            Check(mode == "live-ipc", "連上執行中的 DeskHub");
            if (mode == "live-ipc")
            {
                await ToolsAsync(client, "live-ipc", "b1");
                await TrashAndEventsAsync(client, "live-ipc", dir);
                await ThemeToolsAsync(client, "live-ipc", dir);
            }
            Check(File.ReadAllText(Path.Combine(dir, "notes.json")).Contains("amber"), "即時模式由主程式存檔");
        }
        finally
        {
            app.Kill();
            app.WaitForExit();
        }
    }

    #endregion
}

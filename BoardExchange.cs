using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;

namespace DeskHub;

// 白板的交換格式，規格見 docs/BOARD_JSON.md；另外能匯出成 Markdown 與 Mermaid。只轉換資料，不碰檔案與畫面。
static class BoardExchange
{
    public const int MaxBytes = 5 * 1024 * 1024;
    const int Version = 1, MaxNodes = 5000, MaxEdges = 10000, MaxErrors = 20;
    const double MaxPosition = 1_000_000;
    const string Format = "deskhub-board";
    static readonly string[] Kinds = ["task", "text", "link", "group"];
    static readonly string[] Anchors = ["top", "bottom", "left", "right"];
    static readonly string[] Styles = ["solid", "dashed", "dotted"], Arrows = ["end", "both", "none"];

    #region 匯入

    // 有任何錯誤時 Board 是 null。Skipped 是略過的不認得欄位。
    public sealed record Imported(BoardData? Board, List<string> Errors, List<string> Skipped);

    public static Imported Read(byte[] bytes)
    {
        static Imported Fail(string why) => new(null, [why], []);
        if (bytes.Length > MaxBytes) return Fail("檔案超過 5 MB。");
        try
        {
            using var doc = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
            var reader = new Reader();
            var board = reader.Board(doc.RootElement);
            return new(reader.Errors.Count == 0 ? board : null, reader.Errors, reader.Skipped);
        }
        catch (JsonException e) { return Fail($"第 {e.LineNumber + 1} 行不是有效的 JSON。"); }
        catch (Exception e) when (e is DecoderFallbackException or InvalidOperationException) { return Fail("檔案裡有不是 UTF-8 的文字。"); } // 後者是 \uD800 這種不成對的跳脫字元
    }

    sealed class Reader
    {
        public readonly List<string> Errors = [], Skipped = [];

        void Error(string at, string why) { if (Errors.Count < MaxErrors) Errors.Add(at.Length > 0 ? $"{at}：{why}" : why); }
        static string Join(string at, string key) => at.Length > 0 ? $"{at}.{key}" : key;

        // 選填欄位寫 null 等於沒寫
        static bool Has(JsonElement o, string key, out JsonElement value) => o.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null;

        bool IsObject(JsonElement o, string at, params string[] known)
        {
            if (o.ValueKind != JsonValueKind.Object) { Error(at, "必須是物件。"); return false; }
            foreach (var p in o.EnumerateObject())
                if (!known.Contains(p.Name) && !Skipped.Contains(p.Name)) Skipped.Add(p.Name);
            return true;
        }

        string Text(JsonElement o, string at, string key, bool required = false, string fallback = "")
        {
            if (!Has(o, key, out var v)) { if (required) Error(at, $"缺少 {key}。"); return fallback; }
            if (v.ValueKind != JsonValueKind.String) { Error(Join(at, key), "必須是文字。"); return fallback; }
            var text = v.GetString()!;
            if (required && string.IsNullOrWhiteSpace(text)) Error(Join(at, key), "不能空白。");
            return text;
        }

        string Choice(JsonElement o, string at, string key, string[] allowed, string fallback, bool required = false)
        {
            var before = Errors.Count;
            var text = Text(o, at, key, required, fallback);
            if (Errors.Count == before && !allowed.Contains(text)) Error(Join(at, key), $"「{text}」不能用，可以用 {string.Join("、", allowed.Where(a => a.Length > 0))}。");
            return text;
        }

        bool Flag(JsonElement o, string at, string key)
        {
            if (!Has(o, key, out var v)) return false;
            if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Error(Join(at, key), "必須是 true 或 false。");
            return v.ValueKind == JsonValueKind.True;
        }

        double? Number(JsonElement o, string at, string key)
        {
            if (!Has(o, key, out var v)) return null;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var n) || !double.IsFinite(n)) { Error(Join(at, key), "必須是數字。"); return null; }
            return n;
        }

        double? Position(JsonElement o, string at, string key)
        {
            var n = Number(o, at, key);
            if (n is < -MaxPosition or > MaxPosition) Error(Join(at, key), "超出 ±1000000。");
            return n;
        }

        double Size(JsonElement o, string at, string key, double fallback, double min, double max)
        {
            var n = Number(o, at, key);
            if (n <= 0) Error(Join(at, key), "必須大於 0。");
            return Math.Clamp(n ?? fallback, min, max);
        }

        List<JsonElement> List(JsonElement o, string key, int max, bool required)
        {
            if (!Has(o, key, out var v)) { if (required) Error("", $"缺少 {key}。"); return []; }
            if (v.ValueKind != JsonValueKind.Array) { Error(key, "必須是陣列。"); return []; }
            if (v.GetArrayLength() > max) { Error(key, $"最多 {max} 個。"); return []; }
            return [.. v.EnumerateArray()];
        }

        public BoardData? Board(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object || !Has(root, "format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != Format)
            {
                Error("", "這不是 DeskHub 白板檔。");
                return null;
            }
            if (!Has(root, "version", out var v)) { Error("", "缺少 version。"); return null; }
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version < 1) { Error("version", "必須是 1 以上的整數。"); return null; }
            if (version > Version) { Error("", $"這個檔案的格式是第 {version} 版，請先更新 DeskHub。"); return null; }

            IsObject(root, "", "format", "version", "name", "nodes", "edges");
            var board = new BoardData { Name = Text(root, "", "name", required: true).Trim() };
            var ids = new Dictionary<string, BoardNode>();
            var groupOf = new List<(BoardNode Node, string At, string GroupId)>();
            var arrange = false;

            var nodes = List(root, "nodes", MaxNodes, required: true);
            for (var i = 0; i < nodes.Count; i++)
            {
                var (o, at) = (nodes[i], $"nodes[{i}]");
                if (!IsObject(o, at, "id", "kind", "title", "content", "colorTag", "url", "done", "groupId", "collapsed", "x", "y", "width", "height")) continue;
                var id = Text(o, at, "id", required: true);
                var kind = Choice(o, at, "kind", Kinds, "", required: true);
                var (x, y) = (Position(o, at, "x"), Position(o, at, "y"));
                arrange |= x == null || y == null;
                var group = kind == "group";
                var node = new BoardNode
                {
                    Kind = kind,
                    Title = Text(o, at, "title"),
                    Content = Text(o, at, "content"),
                    ColorTag = Choice(o, at, "colorTag", ToolSchemas.BoardColors, ""),
                    X = x ?? 0,
                    Y = y ?? 0,
                    Width = group ? Size(o, at, "width", 360, 220, MaxPosition) : Size(o, at, "width", kind == "task" ? 252 : 240, 180, 820),
                    Height = group ? Size(o, at, "height", 260, 140, MaxPosition) : Size(o, at, "height", kind == "task" ? 132 : 108, 82, 640),
                    Done = Flag(o, at, "done"),
                    Collapsed = Flag(o, at, "collapsed"),
                };
                if (node.Done && kind != "task") Error(at + ".done", "只能用在 task。");
                if (node.Collapsed && !group) Error(at + ".collapsed", "只能用在 group。");

                var url = Text(o, at, "url", required: kind == "link");
                if (kind == "link") { if (url.Trim().Length > 0 && Intake.WebUrl(url) == null) Error(at + ".url", "只接受 http 或 https 網址。"); node.Url = url; }
                else if (url.Length > 0) Error(at + ".url", "只能用在 link。");

                if (Text(o, at, "groupId") is { Length: > 0 } groupId)
                {
                    if (group) Error(at + ".groupId", "群組不能放進另一個群組。");
                    else groupOf.Add((node, at, groupId));
                }
                if (id.Trim().Length > 0 && !ids.TryAdd(id, node)) Error(at + ".id", $"「{id}」重複了。");
                board.Nodes.Add(node);
            }
            foreach (var (node, at, groupId) in groupOf)
            {
                if (!ids.TryGetValue(groupId, out var group)) Error(at + ".groupId", $"找不到節點「{groupId}」。");
                else if (group.Kind != "group") Error(at + ".groupId", $"「{groupId}」不是群組。");
                else node.GroupId = group.Id;
            }

            var seen = new HashSet<(string, string)>();
            var edges = List(root, "edges", MaxEdges, required: false);
            for (var i = 0; i < edges.Count; i++)
            {
                var (o, at) = (edges[i], $"edges[{i}]");
                if (!IsObject(o, at, "from", "to", "fromAnchor", "toAnchor", "label", "style", "arrow", "color")) continue;
                BoardNode? End(string key)
                {
                    var id = Text(o, at, key, required: true);
                    if (ids.TryGetValue(id, out var node)) return node;
                    if (id.Trim().Length > 0) Error($"{at}.{key}", $"找不到節點「{id}」。");
                    return null;
                }
                var (from, to) = (End("from"), End("to"));
                var edge = new BoardEdge
                {
                    FromId = from?.Id ?? "", ToId = to?.Id ?? "", Label = Text(o, at, "label"),
                    FromAnchor = Choice(o, at, "fromAnchor", Anchors, "right"), ToAnchor = Choice(o, at, "toAnchor", Anchors, "left"),
                    Style = Choice(o, at, "style", Styles, "solid"), Arrow = Choice(o, at, "arrow", Arrows, "end"), Color = Choice(o, at, "color", ToolSchemas.BoardColors, ""),
                };
                if (from == null || to == null) continue;
                if (from == to) Error(at, "節點不能連到自己。");
                else if (!seen.Add((from.Id, to.Id))) Error(at, "和前面的連線重複了。");
                board.Edges.Add(edge);
            }
            if (Errors.Count > 0) return null;

            if (arrange) BoardAutoLayout.Run(board, null, topDown: false, []);
            else foreach (var group in board.Nodes.Where(n => n.Kind == "group"))
            {
                // 已經包得住就照檔案的大小，匯出再匯入才會一樣
                var box = new Rect(group.X, group.Y, group.Width, group.Height);
                if (board.Nodes.Any(n => n.GroupId == group.Id && !box.Contains(new Rect(n.X, n.Y, n.Width, n.Height)))) board.FitGroup(group, onlyExpand: true);
            }
            return board;
        }
    }

    #endregion

    #region 匯出

    static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // 圖片與檔案節點不在格式裡，連同接到它們的連線略過；子白板只留下卡片。
    public static (string Json, int Files, int SubBoards) ToJson(BoardData board, List<TodoTask> tasks)
    {
        static double At(double v) => double.IsFinite(v) ? Math.Clamp(v, -MaxPosition, MaxPosition) : 0;
        var kept = board.Nodes.Where(n => Kinds.Contains(n.Kind)).ToList();
        var ids = kept.Select((n, i) => (n.Id, Name: $"n{i + 1}")).ToDictionary(x => x.Id, x => x.Name);
        var groups = kept.Where(n => n.Kind == "group").Select(n => n.Id).ToHashSet();
        var nodes = new JsonArray();
        foreach (var n in kept)
        {
            var (title, content, done) = Shown(n, tasks);
            var link = n.Kind == "link" && Intake.WebUrl(n.Url ?? "") != null;
            var o = new JsonObject { ["id"] = ids[n.Id], ["kind"] = n.Kind == "link" && !link ? "text" : n.Kind, ["title"] = title };
            if (content.Length > 0) o["content"] = content;
            if (n.ColorTag.Length > 0 && ToolSchemas.BoardColors.Contains(n.ColorTag)) o["colorTag"] = n.ColorTag;
            if (link) o["url"] = n.Url;
            if (done && n.Kind == "task") o["done"] = true;
            if (n.Kind != "group" && n.GroupId != null && groups.Contains(n.GroupId)) o["groupId"] = ids[n.GroupId];
            if (n.Kind == "group" && n.Collapsed) o["collapsed"] = true;
            (o["x"], o["y"], o["width"], o["height"]) = (At(n.X), At(n.Y), Math.Max(1, At(n.Width)), Math.Max(1, At(n.Height)));
            nodes.Add(o);
        }
        var edges = new JsonArray();
        foreach (var e in Links(board, ids.Keys))
        {
            var o = new JsonObject { ["from"] = ids[e.FromId], ["to"] = ids[e.ToId], ["fromAnchor"] = e.FromAnchor, ["toAnchor"] = e.ToAnchor };
            if (e.Label.Length > 0) o["label"] = e.Label;
            if (e.Style != "solid" && Styles.Contains(e.Style)) o["style"] = e.Style;
            if (e.Arrow != "end" && Arrows.Contains(e.Arrow)) o["arrow"] = e.Arrow;
            if (e.Color.Length > 0 && ToolSchemas.BoardColors.Contains(e.Color)) o["color"] = e.Color;
            edges.Add(o);
        }
        var name = string.IsNullOrWhiteSpace(board.Name) ? "未命名白板" : board.Name;
        var root = new JsonObject { ["format"] = Format, ["version"] = Version, ["name"] = name, ["nodes"] = nodes, ["edges"] = edges };
        return (root.ToJsonString(Readable), board.Nodes.Count - kept.Count, kept.Count(n => !string.IsNullOrEmpty(n.ChildBoardId)));
    }

    // 連動任務的節點以任務目前的內容為準，和卡片上看到的一致。
    static (string Title, string Content, bool Done) Shown(BoardNode node, List<TodoTask> tasks) =>
        tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId) is { } task ? (task.Title, task.Note, task.IsDone) : (node.Title, node.Content, node.Done);

    static IEnumerable<BoardEdge> Links(BoardData board, IEnumerable<string> ids)
    {
        var known = ids.ToHashSet();
        return board.Edges.Where(e => e.FromId != e.ToId && known.Contains(e.FromId) && known.Contains(e.ToId)).DistinctBy(e => (e.FromId, e.ToId));
    }

    static string OneLine(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    // 群組是標題，連線的下游縮排在上游底下；縮排表達不了的連線列在最後。
    public static string ToMarkdown(BoardData board, List<TodoTask> tasks)
    {
        var text = new StringBuilder($"# {OneLine(board.Name)}\n");
        var groups = board.Nodes.Where(n => n.Kind == "group").OrderBy(n => n.X).ThenBy(n => n.Y).ToList();
        var cards = board.Nodes.Where(n => n.Kind != "group").OrderBy(n => n.Y).ThenBy(n => n.X).ToList();
        var map = board.Nodes.ToDictionary(n => n.Id);
        string Name(BoardNode n) => OneLine(Shown(n, tasks).Title) is { Length: > 0 } title ? title : "未命名";
        string? Section(BoardNode n) => n.GroupId != null && map.TryGetValue(n.GroupId, out var g) && g.Kind == "group" ? g.Id : null;

        var links = Links(board, map.Keys).ToList();
        var next = links.ToLookup(e => e.FromId);
        var hasParent = links.Where(e => Section(map[e.FromId]) == Section(map[e.ToId]) && map[e.FromId].Kind != "group").Select(e => e.ToId).ToHashSet();
        var (written, nested) = (new HashSet<string>(), new HashSet<BoardEdge>());

        void Write(BoardNode root)
        {
            var stack = new Stack<(BoardNode Node, int Depth, BoardEdge? Via)>([(root, 0, null)]); // 連線可以長達數千層，不用遞迴
            while (stack.TryPop(out var at))
            {
                var (n, depth, via) = at;
                if (!written.Add(n.Id)) continue;
                if (via != null) nested.Add(via);
                var (_, content, done) = Shown(n, tasks);
                var pad = new string(' ', depth * 2);
                var title = n.Kind == "link" && n.Url != null ? $"[{Name(n)}](<{n.Url}>)" : Name(n);
                text.Append(pad).Append("- ").Append(n.Kind == "task" ? done ? "[x] " : "[ ] " : "").Append(via is { Label.Length: > 0 } ? $"（{OneLine(via.Label)}）" : "").Append(title).Append('\n');
                if (content.Trim() is { Length: > 0 } body && body != n.Url && body != n.Title)
                    foreach (var line in body.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                        text.Append(pad).Append("  ").Append(line).Append("  \n");
                foreach (var e in next[n.Id].Reverse())
                    if (map[e.ToId] is var to && to.Kind != "group" && Section(to) == Section(n)) stack.Push((to, depth + 1, e));
            }
        }
        void WriteSection(string? group)
        {
            var mine = cards.Where(n => Section(n) == group).ToList();
            text.Append('\n');
            foreach (var n in mine.Where(n => !hasParent.Contains(n.Id))) Write(n);
            foreach (var n in mine) if (!written.Contains(n.Id)) Write(n); // 環狀的沒有起點
        }

        if (cards.Any(n => Section(n) == null)) WriteSection(null);
        foreach (var g in groups)
        {
            text.Append($"\n## {Name(g)}\n");
            WriteSection(g.Id);
        }
        var rest = links.Where(e => !nested.Contains(e)).ToList();
        if (rest.Count > 0) text.Append("\n## 其他連線\n\n");
        foreach (var e in rest) text.Append($"- {Name(map[e.FromId])} → {Name(map[e.ToId])}{(e.Label.Length > 0 ? "：" + OneLine(e.Label) : "")}\n");
        return text.ToString();
    }

    public static string ToMermaid(BoardData board, List<TodoTask> tasks)
    {
        // # 開頭是 Mermaid 的跳脫字元，要先換掉
        static string Quote(string s) => '"' + OneLine(s).Replace("#", "#35;").Replace("\"", "#quot;").Replace("<", "#lt;").Replace(">", "#gt;") + '"';
        var ids = board.Nodes.Select((n, i) => (n.Id, Name: $"n{i + 1}")).ToDictionary(x => x.Id, x => x.Name);
        var members = board.Nodes.Where(n => n.Kind != "group" && n.GroupId != null).ToLookup(n => n.GroupId!);
        var groups = board.Nodes.Where(n => n.Kind == "group" && members[n.Id].Any()).ToList(); // 空的 subgraph 有些版本會出錯，當成一般節點
        var inside = groups.SelectMany(g => members[g.Id]).ToHashSet();
        string Line(BoardNode n)
        {
            var (title, _, done) = Shown(n, tasks);
            return $"{ids[n.Id]}[{Quote((done ? "✓ " : "") + (OneLine(title).Length > 0 ? title : "未命名"))}]\n";
        }
        var text = new StringBuilder("flowchart LR\n");
        foreach (var g in groups)
        {
            text.Append($"  subgraph {ids[g.Id]}[{Quote(OneLine(g.Title).Length > 0 ? g.Title : "未命名")}]\n");
            foreach (var n in members[g.Id]) text.Append("    ").Append(Line(n));
            text.Append("  end\n");
        }
        foreach (var n in board.Nodes.Where(n => !inside.Contains(n) && !groups.Contains(n))) text.Append("  ").Append(Line(n));
        foreach (var e in Links(board, ids.Keys)) text.Append($"  {ids[e.FromId]} {(e.Arrow == "both" ? "<" : "")}{(e.Style is "dashed" or "dotted" ? "-.-" : e.Arrow == "none" ? "---" : "--")}{(e.Arrow == "none" ? "" : ">")}{(OneLine(e.Label).Length > 0 ? $"|{Quote(e.Label)}|" : "")} {ids[e.ToId]}\n");
        return text.ToString();
    }

    #endregion
}

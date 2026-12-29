using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskHub;

// 白板 ↔ 大綱文字。文字只管文字與任務節點、群組和它們的連線；圖片、連結、檔案和寫不出來的內容原封不動。只轉換資料，不碰檔案。
static partial class BoardOutline
{
    public const int MaxNodes = 1000;
    const double Gap = 40, LayerGap = 90;
    const string Help = "<!-- 縮排是上下層，[ ] 待辦，[x] 完成，## 群組，連線寫成「甲 -> 乙 : 說明」。存檔後白板會更新 -->";

    sealed record Row(string Title, bool? Done, int Parent, int Group, int SourceLineNumber);
    sealed record Doc(string Name, List<(string Title, int SourceLineNumber)> Groups, List<Row> Rows, List<(int From, int To, string Label)> Links);

    [GeneratedRegex(@"^[-*](\s+|$)")] private static partial Regex Bullet();
    [GeneratedRegex(@"^\[([ xX])\]\s*(.*)$")] private static partial Regex Check();
    [GeneratedRegex(@"^(#+)(\s+|$)")] private static partial Regex Heading();
    [GeneratedRegex(@"\s*[:：]\s*")] private static partial Regex Colon();

    #region 白板 → 文字

    public static string WithoutHelp(string text) => text.Replace(Help + "\n", "");

    static string TitleOf(BoardNode n, List<TodoTask> tasks) => tasks.Find(t => t.Id == n.LinkedTaskId)?.Title ?? n.Title;

    static bool Writable(string s) => s.Length > 0 && s == s.Trim() && s.IndexOfAny(['\r', '\n']) < 0 && !s.Contains("->") && !s.StartsWith("<!--")
        && !Bullet().IsMatch(s) && !Check().IsMatch(s) && !Heading().IsMatch(s);

    // 一塊白板裡哪些寫得成文字，以及縮排時誰在誰底下
    sealed class View
    {
        public readonly Dictionary<BoardNode, string> Titles = [];
        public readonly List<BoardNode> Groups;
        public readonly Dictionary<string, BoardNode> Parent = []; // 節點 Id → 上層
        readonly HashSet<string> repeated;
        readonly Dictionary<string, BoardNode> byId = [];

        public View(BoardData board, List<TodoTask> tasks)
        {
            foreach (var n in board.Nodes.Where(n => n.Kind is "text" or "task"))
                if (TitleOf(n, tasks) is var title && Writable(title) && byId.TryAdd(n.Id, n)) Titles[n] = title;
            Groups = board.Nodes.Where(n => n.Kind == "group" && Writable(n.Title)).ToList();
            repeated = Titles.Values.GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (var e in board.Edges)
            {
                if (e.FromId == e.ToId || Parent.ContainsKey(e.ToId) || !byId.TryGetValue(e.FromId, out var from) || !byId.TryGetValue(e.ToId, out var to) || GroupOf(from) != GroupOf(to)) continue;
                BoardNode? up = from;
                while (up != null && up != to) up = Parent.GetValueOrDefault(up.Id);
                if (up == null) Parent[to.Id] = from; // 繞回自己的不能縮排
            }
        }

        public BoardNode? GroupOf(BoardNode n) => n.GroupId == null ? null : Groups.Find(g => g.Id == n.GroupId);
        public bool Has(string id) => byId.ContainsKey(id);
        public string Title(string id) => Titles[byId[id]];
        public bool IsTree(BoardEdge e) => Parent.GetValueOrDefault(e.ToId)?.Id == e.FromId;

        // 用名稱指得出是哪一條線；同名的節點分不出來
        public bool CanLink(BoardEdge e) => Has(e.FromId) && Has(e.ToId) && e.FromId != e.ToId && !repeated.Contains(Title(e.FromId)) && !repeated.Contains(Title(e.ToId))
            && e.Label == e.Label.Trim() && !e.Label.Contains("->") && e.Label.IndexOfAny(['\r', '\n']) < 0;
    }

    public static string Write(BoardData board, List<TodoTask> tasks)
    {
        var view = new View(board, tasks);
        var name = Regex.Replace(board.Name, @"\s+", " ").Trim();
        var text = new StringBuilder($"# {(name.Length > 0 ? name : "未命名白板")}\n{Help}\n");
        var children = view.Titles.Keys.ToLookup(n => view.Parent.GetValueOrDefault(n.Id));
        var order = new Dictionary<string, int>(); // 連線照節點出現的順序列，同一塊白板寫出來才會每次都一樣
        void Section(BoardNode? group)
        {
            var open = new Stack<(BoardNode Node, int Depth)>(children[null].Where(n => view.GroupOf(n) == group).Reverse().Select(n => (n, 0)));
            while (open.TryPop(out var at))
            {
                var check = at.Node.Kind != "task" ? "" : (tasks.Find(t => t.Id == at.Node.LinkedTaskId)?.IsDone ?? at.Node.Done) ? "[x] " : "[ ] ";
                order[at.Node.Id] = order.Count;
                text.Append(' ', at.Depth * 2).Append("- ").Append(check).Append(view.Titles[at.Node]).Append('\n');
                foreach (var child in children[at.Node].Reverse()) open.Push((child, at.Depth + 1));
            }
        }
        text.Append('\n');
        Section(null);
        foreach (var group in view.Groups)
        {
            text.Append($"\n## {group.Title}\n");
            Section(group);
        }
        var links = board.Edges.Where(e => view.CanLink(e) && !(view.IsTree(e) && e.Label.Length == 0)).DistinctBy(e => (e.FromId, e.ToId)).OrderBy(e => order[e.FromId]).ThenBy(e => order[e.ToId]).ToList();
        if (links.Count > 0) text.Append('\n');
        foreach (var e in links) text.Append($"{view.Title(e.FromId)} -> {view.Title(e.ToId)}{(e.Label.Length > 0 ? " : " + e.Label : "")}\n");
        return text.ToString();
    }

    #endregion

    #region 文字 → 白板

    static (Doc? Doc, string? Problem) Parse(string text)
    {
        var (name, groups, rows) = ("", new List<(string, int)>(), new List<Row>());
        var links = new List<(int No, string[] Ends)>();
        var open = new Stack<(int Indent, int Row)>();
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var body = lines[i].Trim();
            if (body.Length == 0 || body.StartsWith("<!--") && body.EndsWith("-->")) continue;
            (Doc?, string?) Bad(string why) => (null, $"第 {i + 1} 行：{why}");
            if (Heading().Match(body) is { Success: true } head)
            {
                var title = body[head.Length..].Trim();
                if (title.Length == 0) return Bad("# 後面要有名稱。");
                if (head.Groups[1].Length > 1) { groups.Add((title, i + 1)); open.Clear(); }
                else if (name.Length > 0 || rows.Count + links.Count + groups.Count > 0) return Bad("一個 # 是白板名稱，只能寫在最前面；群組用兩個 ##。");
                else name = title;
                continue;
            }
            body = Bullet().Replace(body, "");
            if (body.Contains("->"))
            {
                var ends = body.Split("->", StringSplitOptions.TrimEntries);
                if (ends.Any(e => e.Length == 0)) return Bad("箭頭兩邊都要有名稱。");
                links.Add((i + 1, ends));
                continue;
            }
            bool? done = null;
            if (Check().Match(body) is { Success: true } check) (done, body) = (check.Groups[1].Value != " ", check.Groups[2].Value);
            if (body.Length == 0) return Bad("缺少名稱。");
            if (rows.Count == MaxNodes) return Bad($"最多 {MaxNodes} 個節點。");

            var indent = 0;
            foreach (var c in lines[i].TakeWhile(char.IsWhiteSpace)) indent = c == '\t' ? indent / 4 * 4 + 4 : indent + 1;
            var back = false;
            while (open.TryPeek(out var top) && top.Indent > indent) { open.Pop(); back = true; }
            if (open.TryPeek(out var same) && same.Indent == indent) open.Pop();
            else if (back) return Bad("縮排對不上前面任何一層。");
            rows.Add(new(body, done, open.TryPeek(out var parent) ? parent.Row : -1, groups.Count - 1, i + 1));
            open.Push((indent, rows.Count - 1));
        }

        var byTitle = rows.Select((r, i) => (r.Title, i)).ToLookup(x => x.Title, x => x.i);
        var pairs = new List<(int, int, string)>();
        foreach (var (no, ends) in links)
        {
            var (label, last) = ("", ends[^1]);
            // 名稱裡也可能有冒號，切在名稱對得上的那個
            if (!byTitle.Contains(last) && Colon().Matches(last) is { Count: > 0 } colons)
            {
                var cut = colons.FirstOrDefault(c => byTitle.Contains(last[..c.Index])) ?? colons[0];
                (ends[^1], label) = (last[..cut.Index], last[(cut.Index + cut.Length)..]);
            }
            var at = new List<int>();
            foreach (var end in ends)
            {
                var found = byTitle[end].ToList();
                if (found.Count != 1) return (null, $"第 {no} 行：{(found.Count == 0 ? $"找不到「{end}」。" : $"有 {found.Count} 個「{end}」，請先改成不同的名稱。")}");
                at.Add(found[0]);
            }
            for (var i = 1; i < at.Count; i++)
            {
                if (at[i - 1] == at[i]) return (null, $"第 {no} 行：不能連到自己。");
                pairs.Add((at[i - 1], at[i], i == at.Count - 1 ? label : ""));
            }
        }
        return (new(name, groups, rows, pairs), null);
    }

    // 有錯就回傳原因，白板完全不動。lost 是之前從文字刪掉的節點：剪下再貼上時，顏色、備註和子白板才接得回來。
    public static string? Apply(string text, BoardData board, List<TodoTask> tasks, List<BoardNode>? lost = null)
    {
        var (doc, problem) = Parse(text);
        if (doc == null) return problem;
        var was = new View(board, tasks);
        if (doc.Rows.Count == 0 && was.Titles.Count > 0) return "內容是空的。"; // 編輯器存檔時可能先清空再寫入
        var auto = IsAuto(board, tasks, was);
        var home = board.Nodes.ToDictionary(n => n, n => n.GroupId);

        var groups = MatchGroups([.. doc.Groups.Select(g => g.Title)], was.Groups);
        var kept = board.Nodes.Where(n => n.Kind == "group" && !was.Groups.Contains(n)).Concat(groups).Select(g => g.Id).ToHashSet();
        var nodes = MatchNodes(doc.Rows, groups, was, lost);
        lost?.AddRange(was.Titles.Keys.Except(nodes));
        for (var i = 0; i < nodes.Length; i++)
        {
            var (node, row) = (nodes[i], doc.Rows[i]);
            node.Title = row.Title;
            node.GroupId = row.Group >= 0 ? groups[row.Group].Id : was.GroupOf(node) == null && node.GroupId != null && kept.Contains(node.GroupId) ? node.GroupId : null;
            if (!string.IsNullOrEmpty(node.LinkedTaskId)) continue; // 已連到待辦的以待辦為準
            (node.Kind, node.Done) = (row.Done == null ? "text" : "task", row.Done == true);
            if (node.Kind == "task") node.Height = Math.Max(node.Height, 112); // 再矮標題會被狀態列擠掉
        }

        var before = board.Edges.DistinctBy(e => (e.FromId, e.ToId)).ToDictionary(e => (e.FromId, e.ToId));
        var edges = new Dictionary<(string, string), BoardEdge>();
        void Connect(int from, int to, string? label, string arrow)
        {
            var key = (nodes[from].Id, nodes[to].Id);
            if (!edges.TryGetValue(key, out var edge))
                edges[key] = edge = before.GetValueOrDefault(key) ?? new BoardEdge { FromId = key.Item1, ToId = key.Item2, Arrow = arrow };
            if (label != null || was.CanLink(edge)) edge.Label = label ?? "";
        }
        for (var i = 0; i < nodes.Length; i++) if (doc.Rows[i].Parent >= 0) Connect(doc.Rows[i].Parent, i, null, "none");
        foreach (var (from, to, label) in doc.Links) Connect(from, to, label, "end");

        var managed = nodes.Select(n => n.Id).ToHashSet();
        var others = board.Nodes.Where(n => !was.Titles.ContainsKey(n) && !was.Groups.Contains(n)).ToList();
        foreach (var n in others) if (n.GroupId != null && !kept.Contains(n.GroupId)) n.GroupId = null;
        var alive = managed.Concat(others.Select(n => n.Id)).Concat(groups.Select(g => g.Id)).ToHashSet();
        foreach (var (key, edge) in before.Select(x => ((x.Key.FromId, x.Key.ToId), x.Value))) // 文字裡寫不出來的線留著，不能當成被刪掉
            if (alive.Contains(key.FromId) && alive.Contains(key.ToId) && !was.CanLink(edge) && !was.IsTree(edge)) edges.TryAdd(key, edge);
        (board.Nodes, board.Edges) = ([.. groups, .. nodes, .. others], [.. edges.Values]);
        if (doc.Name.Length > 0 && string.IsNullOrEmpty(board.ParentBoardId)) board.Name = doc.Name; // 子白板的名稱跟著它的節點

        if (auto) Layout(board, tasks);
        else Place(board, doc.Rows, nodes, groups, home);
        return null;
    }

    // 節點或群組寫在第幾行（從 1 開始）；文字裡沒有，或文字有錯，就是 null。
    public static int? LineOf(string text, BoardData board, List<TodoTask> tasks, string id)
    {
        if (Parse(text).Doc is not { } doc) return null;
        var was = new View(Copy(board), tasks); // 對群組時會改名稱，不能動到真的白板
        var groups = MatchGroups([.. doc.Groups.Select(g => g.Title)], was.Groups);
        if (Array.FindIndex(groups, g => g.Id == id) is >= 0 and var group) return doc.Groups[group].SourceLineNumber;
        return Array.FindIndex(MatchNodes(doc.Rows, groups, was, null), n => n.Id == id) is >= 0 and var row ? doc.Rows[row].SourceLineNumber : null;
    }

    // 連線指得到的名稱。直接看文字，寫到一半、還沒套用到白板的也算；重複的分不出來，不列。
    public static List<string> Names(string text) => text.Split('\n').Select(l => l.Trim())
        .Where(l => !l.StartsWith("<!--") && !l.Contains("->") && !Heading().IsMatch(l)).Select(l => Bullet().Replace(l, ""))
        .Select(l => Check().Match(l) is { Success: true } check ? check.Groups[2].Value : l)
        .Where(l => l.Length > 0).GroupBy(l => l).Where(g => g.Count() == 1).Select(g => g.Key).ToList();

    static BoardNode[] MatchGroups(List<string> titles, List<BoardNode> old)
    {
        var left = old.ToList();
        var found = new BoardNode?[titles.Count];
        for (var i = 0; i < titles.Count; i++)
            if ((found[i] = left.Find(g => g.Title == titles[i])) is { } hit) left.Remove(hit);
        if (left.Count == 1 && found.Count(g => g == null) == 1) found[Array.IndexOf(found, null)] = left[0]; // 改名
        var groups = found.Select(g => g ?? new BoardNode { Kind = "group", Width = 360, Height = 260 }).ToArray();
        for (var i = 0; i < groups.Length; i++) groups[i].Title = titles[i];
        return groups;
    }

    // 依序找：名稱、上層和群組都相同、名稱和上層的名稱相同、只有名稱相同（搬了位置）、剛才刪掉的；最後同一層裡兩邊都只剩一個，就是改名。
    static BoardNode[] MatchNodes(List<Row> rows, BoardNode[] groups, View was, List<BoardNode>? lost)
    {
        string? Above(BoardNode n) => was.Parent.GetValueOrDefault(n.Id) is { } p ? was.Titles[p] : null;
        string? AboveRow(Row r) => r.Parent < 0 ? null : rows[r.Parent].Title;
        // 待辦在別處改名後，文字裡還是舊名稱，兩個都要認得
        var old = was.Titles.SelectMany(x => new[] { x.Value, x.Key.Title }.Distinct().Select(t => (Title: t, Node: x.Key))).ToLookup(x => x.Title, x => x.Node);
        var (used, nodes) = (new HashSet<BoardNode>(), new BoardNode?[rows.Count]);
        // 上層在文字裡一定比較前面，已經對好了；同名的節點靠這個分辨
        bool Same(BoardNode n, Row r) => was.Parent.GetValueOrDefault(n.Id) == (r.Parent < 0 ? null : nodes[r.Parent]) && was.GroupOf(n) == (r.Group < 0 ? null : groups[r.Group]);
        for (var pass = 0; pass < 3; pass++)
            for (var i = 0; i < rows.Count; i++)
                if (nodes[i] == null && old[rows[i].Title].FirstOrDefault(n => !used.Contains(n) && (pass == 2 || (pass == 1 ? Above(n) == AboveRow(rows[i]) : Same(n, rows[i])))) is { } hit)
                    used.Add(nodes[i] = hit);
        for (var i = 0; i < rows.Count; i++)
            if (nodes[i] == null && lost?.FindLast(n => n.Title == rows[i].Title && !was.Has(n.Id)) is { } back) { nodes[i] = back; lost.Remove(back); }
        var left = was.Titles.Keys.Where(n => !used.Contains(n)).ToList();
        if (left.Count == 1 && nodes.Count(n => n == null) == 1 && Array.IndexOf(nodes, null) is var at && Above(left[0]) == AboveRow(rows[at])) nodes[at] = left[0];
        return [.. nodes.Select(n => n ?? new BoardNode { Kind = "text", Width = 240, Height = 82 })];
    }

    #endregion

    #region 位置

    // 只照上下層排，額外的連線不影響位置
    static void Layout(BoardData board, List<TodoTask> tasks)
    {
        var (view, edges) = (new View(board, tasks), board.Edges);
        foreach (var n in board.Nodes) (n.X, n.Y) = (80, 120);
        board.Edges = edges.Where(view.IsTree).ToList();
        BoardAutoLayout.Run(board, null, topDown: false, []);
        board.Edges = edges;
    }

    // 位置和自動排出來的一模一樣，代表沒有人動手排過，可以繼續自動排
    static bool IsAuto(BoardData board, List<TodoTask> tasks, View view)
    {
        if (board.Nodes.Any(n => n.Collapsed || !view.Titles.ContainsKey(n) && !view.Groups.Contains(n))) return false;
        var copy = Copy(board);
        Layout(copy, tasks);
        return board.Nodes.Zip(copy.Nodes).All(x => x.First.X == x.Second.X && x.First.Y == x.Second.Y);
    }

    public static BoardData Copy(BoardData board) => JsonSerializer.Deserialize<BoardData>(JsonSerializer.Serialize(board))!;

    // 手動排過的白板：原有的不動，新的放在上層右邊或那一區的最下面，撞到就往下讓。
    static void Place(BoardData board, List<Row> rows, BoardNode[] nodes, BoardNode[] groups, Dictionary<BoardNode, string?> home)
    {
        bool Stays(BoardNode n) => home.TryGetValue(n, out var group) && group == n.GroupId;
        static Rect Box(BoardNode n) => new(n.X, n.Y, Math.Max(180, n.Width), Math.Max(82, n.Height));
        var done = board.Nodes.Where(n => n.Kind == "group" ? home.ContainsKey(n) : !nodes.Contains(n) || Stays(n)).ToHashSet();
        for (var g = -1; g < groups.Length; g++)
        {
            var group = g < 0 ? null : groups[g];
            var fresh = group != null && !home.ContainsKey(group);
            if (fresh)
            {
                var all = done.Select(Box).Aggregate(Rect.Empty, Rect.Union);
                (group!.X, group.Y) = all.IsEmpty ? (80, 120) : (all.Left, all.Bottom + Gap);
                done.Add(group);
            }
            var added = false;
            for (var i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                if (rows[i].Group != g || done.Contains(node)) continue;
                var peers = done.Where(n => n.Kind != "group" && n.GroupId == node.GroupId).Select(Box).ToList();
                if (node.GroupId == null) peers.AddRange(done.Where(n => n.Kind == "group").Select(Box));
                var beside = Enumerable.Range(0, nodes.Length).Where(j => rows[j].Parent == rows[i].Parent && rows[j].Group == g && done.Contains(nodes[j])).Select(j => Box(nodes[j])).ToList();
                if (rows[i].Parent >= 0)
                {
                    var parent = Box(nodes[rows[i].Parent]);
                    (node.X, node.Y) = (parent.Right + LayerGap, beside.Count > 0 ? beside.Max(b => b.Bottom) + Gap : parent.Y);
                }
                else if (beside.Count > 0) (node.X, node.Y) = (beside.Min(b => b.X), beside.Max(b => b.Bottom) + Gap);
                else if (group != null) (node.X, node.Y) = (group.X + BoardData.GroupPadX, group.Y + BoardData.GroupPadTop);
                else (node.X, node.Y) = peers.Count > 0 ? (peers.Min(b => b.X), peers.Max(b => b.Bottom) + Gap) : (80, 120);
                while (peers.FirstOrDefault(b => { var box = Box(node); return box.X < b.Right && b.X < box.Right && box.Y < b.Bottom && b.Y < box.Bottom; }) is { Width: > 0 } hit) node.Y = hit.Bottom + Gap;
                done.Add(node);
                added = true;
            }
            if (added && group != null) board.FitGroup(group, onlyExpand: !fresh);
        }
    }

    #endregion
}

// 白板和它的文字檔互相同步，對應關係記在設定裡。兩邊同時改時以文字檔為準。
static class BoardText
{
    const int MaxBytes = 1024 * 1024, Retries = 10;

    static readonly Dictionary<string, FileSystemWatcher> watchers = [];
    static readonly Dictionary<string, int> reading = []; // 要讀文字檔的白板 → 已經重試幾次
    static readonly HashSet<string> writing = [];         // 要寫回文字檔的白板
    static readonly Dictionary<string, string> last = []; // 上次讀到或寫出的內容，用來分辨文字檔有沒有被改過
    static readonly Dictionary<string, string> problems = [];
    static readonly Dictionary<string, List<BoardNode>> lost = [];
    static readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    static BoardText() => timer.Tick += (_, _) =>
    {
        timer.Stop();
        if (LocalIpcServer.UserIsEditing()) { timer.Start(); return; } // 拖曳或打字中換掉節點會互相蓋掉
        foreach (var id in reading.Keys.ToList()) Sync(id);
        foreach (var id in writing.ToList()) WriteBack(id);
        if (reading.Count > 0) timer.Start();
    };

    public static string? PathOf(string boardId) => Settings.Current.BoardTexts.GetValueOrDefault(boardId);
    public static string? ProblemOf(string boardId) => problems.GetValueOrDefault(boardId);

    public static void Start()
    {
        foreach (var (id, path) in Settings.Current.BoardTexts.ToList())
        {
            if (!Watch(id)) continue;
            try
            {
                // 沒開著的時候 AI 也可能改過白板：比較晚改的那邊為準
                if (File.Exists(path) && BoardStore.LoadBoard(id) is { Unread: false } board && board.UpdatedAt > File.GetLastWriteTime(path))
                {
                    last[id] = Read(path);
                    writing.Add(id);
                    timer.Start();
                    continue;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Queue(id);
        }
    }

    // 在資料夾裡放一份這塊白板的文字檔，已經有同名的檔案就換個檔名。
    public static string Link(BoardData board, string folder)
    {
        var name = string.Concat(board.Name.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        if (name.Length == 0) name = "白板";
        var path = Path.Combine(folder, name + ".md");
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{name} ({i}).md");
        File.WriteAllText(path, last[board.Id] = BoardOutline.Write(board, Hub.Tasks));
        Settings.Current.BoardTexts[board.Id] = path;
        Settings.Current.Save();
        Watch(board.Id);
        return path;
    }

    // 可以直接挑的資料夾：和白板同名的排最前面，再來是其他白板用過的、VS Code 最近開過的，最後是文件裡的 DeskHub。
    public static List<string> Folders(string boardName, string? codeStorage = null)
    {
        codeStorage ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Code\User\workspaceStorage");
        var own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeskHub");
        return Settings.Current.BoardTexts.Values.Select(p => Path.GetDirectoryName(p)!).Concat(CodeFolders(codeStorage))
            .Where(p => Path.GetFileName(p).Length > 0 && Directory.Exists(p)) // 整個磁碟不算專案
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !p.Equals(own, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => Path.GetFileName(p).Equals(boardName.Trim(), StringComparison.OrdinalIgnoreCase))
            .Take(5).Append(own).ToList();
    }

    // VS Code 每開一個資料夾就留一份 workspace.json：{"folder":"file:///e%3A/專案"}
    static List<string> CodeFolders(string storage)
    {
        var found = new List<string>();
        try
        {
            if (!Directory.Exists(storage)) return found;
            // 狀態檔在使用時才會更新，拿來排先後
            foreach (var dir in new DirectoryInfo(storage).GetDirectories().OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d.FullName, "state.vscdb"))))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "workspace.json")));
                    if (json.RootElement.TryGetProperty("folder", out var folder) && folder.GetString() is { } uri && uri.StartsWith("file:///"))
                        found.Add(Path.GetFullPath(Uri.UnescapeDataString(uri["file:///".Length..])));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return found;
    }

    public static void Unlink(string boardId)
    {
        Settings.Current.BoardTexts.Remove(boardId);
        Settings.Current.Save();
        if (watchers.Remove(boardId, out var watcher)) watcher.Dispose();
        reading.Remove(boardId);
        writing.Remove(boardId);
        last.Remove(boardId);
        lost.Remove(boardId);
        problems.Remove(boardId);
    }

    // 白板每次存檔都會經過這裡，內容沒差的不會寫檔。
    public static void BoardSaved(string id)
    {
        if (PathOf(id) == null || Application.Current?.Dispatcher.CheckAccess() != true) return;
        writing.Add(id);
        timer.Stop();
        timer.Start();
    }

    static bool Watch(string id)
    {
        if (PathOf(id) is not { } path || !File.Exists(BoardFiles.BoardPath(id))) return false;
        try
        {
            var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            void Changed(object? s, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(() => Queue(id));
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed; // Vim 這類編輯器是寫新檔再改名
            watcher.EnableRaisingEvents = true;
            watchers[id] = watcher;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { Report(id, "找不到文字檔所在的資料夾。"); return false; }
    }

    static void Queue(string id)
    {
        if (PathOf(id) == null) return;
        reading[id] = 0;
        timer.Stop();
        timer.Start();
    }

    static string Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > MaxBytes) throw new InvalidDataException("文字檔超過 1 MB。");
        return new StreamReader(file).ReadToEnd();
    }

    static void Sync(string id)
    {
        reading.Remove(id, out var tries);
        if (PathOf(id) is not { } path || !File.Exists(BoardFiles.BoardPath(id))) return;
        try
        {
            var text = Read(path);
            if (last.GetValueOrDefault(id) == text && !problems.ContainsKey(id)) return; // 自己剛寫出去的
            var board = BoardStore.LoadBoard(id);
            if (board.Unread) throw new IOException("暫時讀不到白板");
            last[id] = text;
            var before = BoardOutline.Write(board, Hub.Tasks);
            var problem = BoardOutline.Apply(text, board, Hub.Tasks, lost.TryGetValue(id, out var gone) ? gone : lost[id] = []);
            if (problem == null && BoardOutline.Write(board, Hub.Tasks) != before) WorkspaceWindow.SaveBoard(board);
            Report(id, problem);
        }
        catch (InvalidDataException e) { Report(id, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (tries < Retries) reading[id] = tries + 1; // 編輯器正在換檔
            else Report(id, e is FileNotFoundException ? "找不到文字檔。" : "讀不到文字檔。");
        }
    }

    static void WriteBack(string id)
    {
        writing.Remove(id);
        if (PathOf(id) is not { } path || problems.ContainsKey(id)) return; // 文字寫到一半，不能蓋掉
        try
        {
            var text = Read(path);
            if (last.GetValueOrDefault(id) != text) { Queue(id); return; }
            var board = BoardStore.LoadBoard(id);
            if (board.Unread) return;
            var (now, copy) = (BoardOutline.Write(board, Hub.Tasks), BoardOutline.Copy(board));
            // 意思一樣就不寫，使用者自己的排版才會留著
            if (BoardOutline.Apply(text, copy, Hub.Tasks) == null && BoardOutline.Write(copy, Hub.Tasks) == now) return;
            File.WriteAllText(path, now);
            last[id] = now;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Report(id, "白板的修改寫不進文字檔。"); }
    }

    static void Report(string id, string? problem)
    {
        if (problem == null) problems.Remove(id);
        else problems[id] = problem;
        WorkspaceWindow.BoardTextChanged();
    }

    // 打開檔案所在的資料夾和檔案本身；沒裝 VS Code 就用預設程式只開檔案。
    public static void Edit(string path)
    {
        try
        {
            if (Code() is { } code)
            {
                using var _ = Process.Start(new ProcessStartInfo(code) { UseShellExecute = false, ArgumentList = { Path.GetDirectoryName(path)!, path } });
                return;
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        Intake.Open(path);
    }

    // 安裝時登記的 "…\Code.exe" --open-url -- "%1"
    static string? Code()
    {
        using var key = Registry.ClassesRoot.OpenSubKey(@"vscode\shell\open\command");
        return (key?.GetValue(null) as string)?.Split('"') is [_, var exe, ..] && File.Exists(exe) ? exe : null;
    }
}

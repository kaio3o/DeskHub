using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

namespace DeskHub;

// 縮排文字 → 白板：縮排是上下層，[ ]／[x] 是任務，「A -> B : 說明」是額外的連線。只轉換資料，不碰檔案。
static partial class BoardOutline
{
    const int MaxNodes = 1000;

    sealed record Row(string Title, bool? Done, int Parent);

    [GeneratedRegex(@"^[-*](\s+|$)")] private static partial Regex Bullet();
    [GeneratedRegex(@"^\[([ xX])\]\s*(.*)$")] private static partial Regex Check();
    [GeneratedRegex(@"^#+\s")] private static partial Regex Heading();
    [GeneratedRegex(@"\s+:\s*|:\s+|\s*：\s*")] private static partial Regex Colon();

    // 有錯就回傳原因，白板完全不動。同名的節點沿用原本那個，顏色、備註和子白板才不會每次存檔就不見。
    public static string? Apply(string text, BoardData board)
    {
        var rows = new List<Row>();
        var links = new List<(int No, string[] Ends)>();
        var open = new Stack<(int Indent, int Row)>();
        string? name = null;
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var body = lines[i].Trim();
            if (body.Length == 0) continue;
            string Bad(string why) => $"第 {i + 1} 行：{why}";
            if (Heading().IsMatch(body))
            {
                if (name != null || rows.Count + links.Count > 0) return Bad("# 只能寫在最前面，當白板名稱。");
                name = body.TrimStart('#').Trim();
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
            rows.Add(new(body, done, open.TryPeek(out var parent) ? parent.Row : -1));
            open.Push((indent, rows.Count - 1));
        }
        if (rows.Count == 0) return "還沒有內容。";

        // 連線全部找得到才開始改白板
        var byTitle = rows.Select((r, i) => (r.Title, i)).ToLookup(x => x.Title, x => x.i);
        var extra = new List<(int From, int To, string Label)>();
        foreach (var (no, ends) in links)
        {
            var label = "";
            if (!byTitle.Contains(ends[^1]) && Colon().Match(ends[^1]) is { Success: true } colon)
                (label, ends[^1]) = (ends[^1][(colon.Index + colon.Length)..], ends[^1][..colon.Index]);
            var at = new List<int>();
            foreach (var end in ends)
            {
                var found = byTitle[end].ToList();
                if (found.Count != 1) return $"第 {no} 行：{(found.Count == 0 ? $"找不到「{end}」。" : $"有 {found.Count} 個「{end}」，請先改成不同的名稱。")}";
                at.Add(found[0]);
            }
            for (var i = 1; i < at.Count; i++)
            {
                if (at[i - 1] == at[i]) return $"第 {no} 行：不能連到自己。";
                extra.Add((at[i - 1], at[i], i == at.Count - 1 ? label : ""));
            }
        }

        var nodes = Match(rows, board);
        for (var i = 0; i < rows.Count; i++)
        {
            var node = nodes[i];
            node.Title = rows[i].Title;
            (node.X, node.Y, node.GroupId) = (80, 120, null);
            if (!string.IsNullOrEmpty(node.LinkedTaskId)) continue; // 已轉成待辦的以待辦為準，存檔不能把做完的又改回來
            (node.Kind, node.Done) = (rows[i].Done == null ? "text" : "task", rows[i].Done == true);
            if (node.Kind == "task") node.Height = Math.Max(node.Height, 112); // 再矮標題會被狀態列擠掉
        }

        var before = board.Edges.DistinctBy(e => (e.FromId, e.ToId)).ToDictionary(e => (e.FromId, e.ToId));
        var edges = new Dictionary<(string, string), BoardEdge>();
        void Connect(int from, int to, string label, string arrow)
        {
            var key = (nodes[from].Id, nodes[to].Id);
            var edge = edges[key] = before.GetValueOrDefault(key) ?? new BoardEdge { FromId = key.Item1, ToId = key.Item2, FromAnchor = "right", ToAnchor = "left" };
            (edge.Label, edge.Arrow) = (label, arrow);
        }
        for (var i = 0; i < rows.Count; i++) if (rows[i].Parent >= 0) Connect(rows[i].Parent, i, "", "none");
        (board.Nodes, board.Edges) = ([.. nodes], [.. edges.Values]);
        BoardAutoLayout.Run(board, null, topDown: false, []); // 只照上下層排，額外的連線不影響位置
        foreach (var (from, to, label) in extra) Connect(from, to, label, "end");
        board.Edges = [.. edges.Values];
        if (name is { Length: > 0 }) board.Name = name;
        return null;
    }

    // 先找名稱和上層都相同的，再找只有名稱相同的（搬了位置）；最後兩邊都只剩一個，就是改名。
    static BoardNode[] Match(List<Row> rows, BoardData board)
    {
        var titles = board.Nodes.DistinctBy(n => n.Id).ToDictionary(n => n.Id, n => n.Title);
        var parents = board.Edges.ToLookup(e => e.ToId, e => titles.GetValueOrDefault(e.FromId));
        var old = board.Nodes.Where(n => n.Kind is "text" or "task").ToLookup(n => n.Title);
        var (used, nodes) = (new HashSet<BoardNode>(), new BoardNode?[rows.Count]);
        for (var pass = 0; pass < 2; pass++)
            for (var i = 0; i < rows.Count; i++)
            {
                var above = rows[i].Parent < 0 ? null : rows[rows[i].Parent].Title;
                nodes[i] ??= old[rows[i].Title].FirstOrDefault(n => !used.Contains(n) && (pass == 1 || (above == null ? !parents[n.Id].Any() : parents[n.Id].Contains(above))));
                if (nodes[i] is { } hit) used.Add(hit);
            }
        var left = old.SelectMany(g => g).Where(n => !used.Contains(n)).ToList();
        if (left.Count == 1 && nodes.Count(n => n == null) == 1) nodes[Array.IndexOf(nodes, null)] = left[0];
        return [.. nodes.Select(n => n ?? new BoardNode { Kind = "text", Width = 240, Height = 82 })];
    }
}

// 文字檔存檔後更新對應的白板。以文字檔為準，對應關係記在設定裡。
static class BoardText
{
    const int MaxBytes = 1024 * 1024, Retries = 10;
    const string Sample = """
        # {0}
        功能
          第一項
          第二項
        待辦
          [ ] 還沒做
          [x] 做完了
        第一項 -> 還沒做 : 需要先完成

        """;

    static readonly Dictionary<string, FileSystemWatcher> watchers = [];
    static readonly Dictionary<string, int> waiting = []; // 白板 → 已經重試幾次
    static readonly Dictionary<string, string> problems = [];
    static readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    static BoardText() => timer.Tick += (_, _) =>
    {
        timer.Stop();
        if (LocalIpcServer.UserIsEditing()) { timer.Start(); return; } // 拖曳或打字中換掉節點會互相蓋掉
        foreach (var id in waiting.Keys.ToList()) Sync(id);
        if (waiting.Count > 0) timer.Start();
    };

    public static string? PathOf(string boardId) => Settings.Current.BoardTexts.GetValueOrDefault(boardId);
    public static string? ProblemOf(string boardId) => problems.GetValueOrDefault(boardId);

    public static void Start()
    {
        foreach (var id in Settings.Current.BoardTexts.Keys.ToList()) Watch(id);
    }

    // 檔案不存在就放一份範例；已經有的檔案不會改動。
    public static BoardData Create(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (!File.Exists(path)) File.WriteAllText(path, Sample.Replace("{0}", name));
        var board = new BoardData { Name = name };
        BoardStore.SaveBoard(board);
        Settings.Current.BoardTexts[board.Id] = path;
        Settings.Current.Save();
        Watch(board.Id);
        Sync(board.Id);
        return board;
    }

    public static void Unlink(string boardId)
    {
        Settings.Current.BoardTexts.Remove(boardId);
        Settings.Current.Save();
        if (watchers.Remove(boardId, out var watcher)) watcher.Dispose();
        waiting.Remove(boardId);
        problems.Remove(boardId);
    }

    static void Watch(string id)
    {
        if (PathOf(id) is not { } path || !File.Exists(BoardFiles.BoardPath(id))) return;
        try
        {
            var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            void Changed(object? s, EventArgs e) => Application.Current?.Dispatcher.BeginInvoke(() => Queue(id));
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed; // Vim 這類編輯器是寫新檔再改名
            watcher.EnableRaisingEvents = true;
            watchers[id] = watcher;
            Queue(id);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { Report(id, "找不到文字檔所在的資料夾。"); }
    }

    static void Queue(string id)
    {
        if (PathOf(id) == null) return;
        waiting[id] = 0;
        timer.Stop();
        timer.Start();
    }

    internal static void Sync(string id)
    {
        var tries = waiting.GetValueOrDefault(id);
        waiting.Remove(id);
        if (PathOf(id) is not { } path || !File.Exists(BoardFiles.BoardPath(id))) return;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > MaxBytes) { Report(id, "文字檔超過 1 MB。"); return; }
            var text = new StreamReader(file).ReadToEnd();
            var board = BoardStore.LoadBoard(id);
            if (board.Unread) throw new IOException("暫時讀不到白板");
            static string State(BoardData b) => JsonSerializer.Serialize(new { b.Name, b.Nodes, b.Edges });
            var before = State(board);
            var problem = BoardOutline.Apply(text, board);
            if (problem == null && State(board) != before) WorkspaceWindow.SaveBoard(board);
            Report(id, problem);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (tries < Retries) waiting[id] = tries + 1; // 編輯器正在換檔
            else Report(id, e is FileNotFoundException ? "找不到文字檔。" : "讀不到文字檔。");
        }
    }

    static void Report(string id, string? problem)
    {
        if (problem == null) problems.Remove(id);
        else problems[id] = problem;
        WorkspaceWindow.BoardTextChanged();
    }

    // 有裝 VS Code 就用它開，沒有就用預設程式。
    public static void Edit(string path)
    {
        try { Process.Start(new ProcessStartInfo("vscode://file" + new Uri(path).AbsolutePath) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Intake.Open(path); }
    }
}

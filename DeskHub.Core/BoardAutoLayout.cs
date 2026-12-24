namespace DeskHub;

// 依連線方向分層排列；沒有連線的排成網格。先排好群組內部，再把每個群組當成一塊來排。
static class BoardAutoLayout
{
    const double LayerGap = 90, ItemGap = 40;

    public static void Run(BoardData board, string? groupId, bool topDown, HashSet<string> pinned)
    {
        var groups = board.Nodes.Where(n => n.Kind == "group").ToDictionary(n => n.Id);
        BoardNode? GroupOf(BoardNode n) => n.Kind != "group" && n.GroupId != null ? groups.GetValueOrDefault(n.GroupId) : null;
        var members = board.Nodes.ToLookup(n => GroupOf(n)?.Id);

        foreach (var group in groups.Values.Where(g => (groupId == null || g.Id == groupId) && !pinned.Contains(g.Id) && members[g.Id].Any()))
        {
            Arrange(members[group.Id].ToList(), pinned, board.Edges.Select(e => (e.FromId, e.ToId)), topDown,
                (group.X + BoardData.GroupPadX, group.Y + BoardData.GroupPadTop));
            board.FitGroup(group);
        }
        if (groupId != null) return;

        // 連到群組成員的線，在外層看來就是連到那個群組
        var top = members[null].ToList();
        if (top.Count == 0) return;
        var owner = board.Nodes.ToDictionary(n => n.Id, n => GroupOf(n)?.Id ?? n.Id);
        var stay = top.Where(n => pinned.Contains(n.Id) || n.Kind == "group" && members[n.Id].Any(m => pinned.Contains(m.Id))).Select(n => n.Id).ToHashSet();
        var before = top.ToDictionary(n => n.Id, n => (n.X, n.Y));
        Arrange(top, stay, board.Edges.Select(e => (owner.GetValueOrDefault(e.FromId, ""), owner.GetValueOrDefault(e.ToId, ""))), topDown,
            (top.Min(n => n.X), top.Min(n => n.Y)));
        foreach (var group in top.Where(n => n.Kind == "group"))
            foreach (var member in members[group.Id])
            {
                member.X += group.X - before[group.Id].X;
                member.Y += group.Y - before[group.Id].Y;
            }
    }

    // 卡片實際畫出來有最小尺寸
    static double W(BoardNode n) => Math.Max(180, n.Width);
    static double H(BoardNode n) => Math.Max(82, n.Height);

    static void Arrange(List<BoardNode> nodes, HashSet<string> pinned, IEnumerable<(string From, string To)> allEdges, bool topDown, (double X, double Y) origin)
    {
        var ids = nodes.Select(n => n.Id).ToHashSet();
        var edges = allEdges.Where(e => e.From != e.To && ids.Contains(e.From) && ids.Contains(e.To)).Distinct().ToList();
        var linkedIds = edges.SelectMany(e => new[] { e.From, e.To }).ToHashSet();
        var linked = nodes.Where(n => linkedIds.Contains(n.Id)).ToList();
        var layer = Layers(linked, edges);
        var parents = edges.ToLookup(e => e.To, e => e.From);

        // main 是分層前進的方向，cross 是同一層裡排開的方向
        double Main(BoardNode n) => topDown ? H(n) : W(n);
        double Cross(BoardNode n) => topDown ? W(n) : H(n);
        var (main, cross) = topDown ? (origin.Y, origin.X) : (origin.X, origin.Y);
        var placed = nodes.Where(n => pinned.Contains(n.Id)).ToList();
        var center = placed.ToDictionary(n => n.Id, n => topDown ? n.X + W(n) / 2 : n.Y + H(n) / 2);

        // 撞到已經放好的節點就沿 cross 方向讓開
        void Place(BoardNode n, double atMain, double atCross)
        {
            while (true)
            {
                (n.X, n.Y) = topDown ? (atCross, atMain) : (atMain, atCross);
                var hit = placed.Find(p => n.X < p.X + W(p) && p.X < n.X + W(n) && n.Y < p.Y + H(p) && p.Y < n.Y + H(n));
                if (hit == null) break;
                atCross = (topDown ? hit.X + W(hit) : hit.Y + H(hit)) + ItemGap;
            }
            placed.Add(n);
            center[n.Id] = atCross + Cross(n) / 2;
        }

        var layers = linked.Where(n => !pinned.Contains(n.Id)).GroupBy(n => layer[n.Id]).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        double Total(List<BoardNode> row) => row.Sum(Cross) + ItemGap * (row.Count - 1);
        var widest = layers.Count == 0 ? 0 : layers.Max(Total);
        var bottom = cross;
        foreach (var row in layers)
        {
            var at = cross + (widest - Total(row)) / 2;
            // 依上游節點的平均位置排序，減少交叉
            foreach (var n in row.OrderBy(n => parents[n.Id].Where(center.ContainsKey).Select(p => center[p]).DefaultIfEmpty(at).Average()).ToList())
            {
                Place(n, main, at);
                at = center[n.Id] + Cross(n) / 2 + ItemGap;
            }
            bottom = Math.Max(bottom, at);
            main += row.Max(Main) + LayerGap;
        }

        // 沒有連線的排成網格，放在分層結果旁邊
        var loose = nodes.Where(n => !linkedIds.Contains(n.Id) && !pinned.Contains(n.Id)).ToList();
        main = topDown ? origin.Y : origin.X;
        foreach (var line in loose.Chunk(Math.Max(1, (int)Math.Ceiling(Math.Sqrt(loose.Count)))))
        {
            var at = main;
            foreach (var n in line)
            {
                Place(n, at, bottom);
                at += Main(n) + ItemGap;
            }
            bottom = line.Max(n => center[n.Id] + Cross(n) / 2) + ItemGap;
        }
    }

    // 最長路徑分層；遇到環就從清單中最前面、還沒處理的節點切開。
    static Dictionary<string, int> Layers(List<BoardNode> nodes, List<(string From, string To)> edges)
    {
        var layer = nodes.ToDictionary(n => n.Id, _ => 0);
        var waiting = nodes.ToDictionary(n => n.Id, _ => 0);
        foreach (var e in edges) waiting[e.To]++;
        var next = edges.ToLookup(e => e.From, e => e.To);
        var ready = new Queue<string>(nodes.Where(n => waiting[n.Id] == 0).Select(n => n.Id));
        var done = new HashSet<string>();
        while (done.Count < nodes.Count)
        {
            if (ready.Count == 0) ready.Enqueue(nodes.First(n => !done.Contains(n.Id)).Id);
            var id = ready.Dequeue();
            if (!done.Add(id)) continue;
            foreach (var to in next[id].Where(to => !done.Contains(to)))
            {
                layer[to] = Math.Max(layer[to], layer[id] + 1);
                if (--waiting[to] == 0) ready.Enqueue(to);
            }
        }
        return layer;
    }
}

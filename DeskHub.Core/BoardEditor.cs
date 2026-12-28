using System.Text.Json.Nodes;

namespace DeskHub;

// 逐筆套用 apply_board_ops。每一筆都先檢查完才動手，失敗的那筆不會留下半成品。
sealed class BoardEditor(BoardData board, List<TodoTask> tasks)
{
    readonly Dictionary<string, string> tempIds = [];

    // 連動任務的修改要等整批確定套用才執行。
    public List<Action> TaskEdits { get; } = [];

    // 被連動修改的任務，供復原紀錄在套用前擷取快照。
    public HashSet<TodoTask> TouchedTasks { get; } = [];

    // 有新增節點或連線時回傳它的 ID。
    public string? Apply(JsonObject op)
    {
        switch ((string)op["type"]!)
        {
            case "add_node": return AddNode(op);
            case "update_node": UpdateNode(op); return null;
            case "delete_node": DeleteNode(op); return null;
            case "connect": return Connect(op);
            case "disconnect": Disconnect(op); return null;
            default: GroupNodes(op); return null;
        }
    }

    static string Need(JsonObject op, string key) =>
        (string?)op[key] is { Length: > 0 } value ? value : throw HubTools.Invalid($"{key} is required for {op["type"]}.");

    BoardNode Node(string id)
    {
        id = tempIds.GetValueOrDefault(id, id);
        return board.Nodes.FirstOrDefault(n => n.Id == id) ?? throw HubTools.NotFound($"Node not found: {id}");
    }

    BoardNode Group(string id) => Node(id) is { Kind: "group" } group ? group : throw HubTools.Invalid($"Node {id} is not a group.");

    // 節點被點擊時會直接交給系統開啟，只能放行網址。
    static string WebUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? url : throw HubTools.Invalid("url must be an absolute http or https address.");

    string AddNode(JsonObject op)
    {
        var kind = Need(op, "kind");
        var title = Need(op, "title");
        var url = (string?)op["url"];
        if (url != null ? kind != "link" : kind == "link") throw HubTools.Invalid("url is required for link nodes and not allowed on other kinds.");
        var tempId = (string?)op["tempId"];
        if (tempId != null && (tempIds.ContainsKey(tempId) || board.Nodes.Any(n => n.Id == tempId))) throw HubTools.Invalid($"tempId is already used: {tempId}");
        var group = (string?)op["groupId"] is { Length: > 0 } groupId ? Group(groupId) : null;
        if (group != null && kind == "group") throw HubTools.Invalid("Groups cannot be nested.");
        TodoTask? task = null;
        if ((string?)op["linkedTaskId"] is { } taskId)
        {
            if (kind != "task") throw HubTools.Invalid("linkedTaskId is only allowed on task nodes.");
            task = tasks.FirstOrDefault(t => t.Id == taskId) ?? throw HubTools.NotFound($"Task not found: {taskId}");
        }

        var (width, height) = kind switch { "group" => (360, 260), "task" => (252, 132), _ => (240, 108) }; // 和介面新增的大小一致
        var node = new BoardNode
        {
            Kind = kind,
            Title = task?.Title ?? title,
            Content = task?.Note ?? (string?)op["content"] ?? "",
            Url = url == null ? null : WebUrl(url),
            ColorTag = (string?)op["colorTag"] ?? "",
            GroupId = group?.Id,
            LinkedTaskId = task?.Id,
            Done = task?.IsDone ?? false,
            Width = width,
            Height = height,
        };
        var (x, y) = FreeSpot(group);
        (node.X, node.Y) = ((double?)op["x"] ?? x, (double?)op["y"] ?? y);
        board.Nodes.Add(node);
        if (group != null) board.FitGroup(group, onlyExpand: true);
        if (tempId != null) tempIds[tempId] = node.Id;
        return node.Id;
    }

    // 排在群組成員（或整塊白板）的最下面。
    (double X, double Y) FreeSpot(BoardNode? group)
    {
        var near = group == null ? board.Nodes : board.Nodes.Where(n => n.GroupId == group.Id).ToList();
        if (near.Count > 0) return (near.Min(n => n.X), near.Max(n => n.Y + n.Height) + 40);
        return group == null ? (80, 80) : (group.X + BoardData.GroupPadX, group.Y + BoardData.GroupPadTop);
    }

    void UpdateNode(JsonObject op)
    {
        var node = Node(Need(op, "nodeId"));
        var task = tasks.FirstOrDefault(t => t.Id == node.LinkedTaskId);
        var (title, content, done, collapsed) = ((string?)op["title"], (string?)op["content"], (bool?)op["done"], (bool?)op["collapsed"]);
        if (title != null && string.IsNullOrWhiteSpace(title)) throw HubTools.Invalid("title cannot be blank.");
        if (collapsed != null && node.Kind != "group") throw HubTools.Invalid("collapsed is only allowed on group nodes.");
        if (done != null && node.Kind != "task") throw HubTools.Invalid("done is only allowed on task nodes.");
        var url = (string?)op["url"];
        if (url != null && node.Kind != "link") throw HubTools.Invalid("url is only allowed on link nodes.");
        if (url != null) WebUrl(url);
        var groupId = (string?)op["groupId"];
        var group = string.IsNullOrEmpty(groupId) ? null : Group(groupId);
        if (group != null && node.Kind == "group") throw HubTools.Invalid("Groups cannot be nested.");

        node.Title = title ?? node.Title;
        node.Content = content ?? node.Content;
        node.Url = url ?? node.Url;
        node.ColorTag = (string?)op["colorTag"] ?? node.ColorTag;
        node.Collapsed = collapsed ?? node.Collapsed;
        node.Done = done ?? node.Done;
        if (groupId != null) node.GroupId = group?.Id;
        if (group != null) board.FitGroup(group, onlyExpand: true);
        if (task != null && (title ?? content ?? (object?)done) != null)
        {
            TouchedTasks.Add(task);
            TaskEdits.Add(() =>
            {
                task.Title = title ?? task.Title;
                task.Note = content ?? task.Note;
                if (done == null || done == task.IsDone) return;
                task.SetColumn(done == true ? 2 : 0);
                if (done == false) task.InBacklog = false;
            });
        }
    }

    // 刪群組只拿掉外框，成員留著；連動的任務也不會刪。
    void DeleteNode(JsonObject op)
    {
        var node = Node(Need(op, "nodeId"));
        bool Touches(BoardEdge e) => e.FromId == node.Id || e.ToId == node.Id;
        if ((bool?)op["cascadeEdges"] == false && board.Edges.Any(Touches)) throw HubTools.Invalid($"Node {node.Id} still has connections.");
        board.Edges.RemoveAll(Touches);
        board.Nodes.Remove(node);
        foreach (var member in board.Nodes.Where(n => n.GroupId == node.Id)) member.GroupId = null;
    }

    string Connect(JsonObject op)
    {
        var (from, to) = (Node(Need(op, "fromId")), Node(Need(op, "toId")));
        if (from == to) throw HubTools.Invalid("A node cannot connect to itself.");
        if (board.HasEdge(from.Id, to.Id)) throw HubTools.Invalid($"Already connected: {from.Id} -> {to.Id}");
        var edge = new BoardEdge
        {
            FromId = from.Id,
            ToId = to.Id,
            FromAnchor = (string?)op["fromAnchor"] ?? "right",
            ToAnchor = (string?)op["toAnchor"] ?? "left",
            Label = (string?)op["label"] ?? "",
        };
        board.Edges.Add(edge);
        return edge.Id;
    }

    void Disconnect(JsonObject op)
    {
        int removed;
        if ((string?)op["edgeId"] is { Length: > 0 } edgeId) removed = board.Edges.RemoveAll(e => e.Id == edgeId);
        else
        {
            var (from, to) = (Node(Need(op, "fromId")), Node(Need(op, "toId")));
            removed = board.Edges.RemoveAll(e => e.FromId == from.Id && e.ToId == to.Id);
        }
        if (removed == 0) throw HubTools.NotFound("Connection not found.");
    }

    void GroupNodes(JsonObject op)
    {
        var group = Group(Need(op, "groupId"));
        if (op["nodeIds"] is not JsonArray { Count: > 0 } ids) throw HubTools.Invalid("nodeIds is required for group_nodes.");
        var members = ids.Select(id => Node((string)id!)).ToList();
        if (members.Any(n => n.Kind == "group")) throw HubTools.Invalid("Groups cannot be nested.");
        foreach (var node in members) node.GroupId = group.Id;
        board.FitGroup(group, onlyExpand: true);
    }
}

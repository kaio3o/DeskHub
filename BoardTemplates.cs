using System.Windows;

namespace DeskHub;

// 白板模板定義與純資料生成邏輯：產出的節點與連線皆使用新 ID，並以 origin 為左上/中心基準定位。
sealed record BoardTemplate(
    string Id,
    string Name,
    string Glyph,
    string Description,
    Func<Point, (List<BoardNode> Nodes, List<BoardEdge> Edges)> Build);

static class BoardTemplates
{
    public static readonly IReadOnlyList<BoardTemplate> All =
    [
        new("flowchart", "流程圖", "\uE8A5", "從開始到結束的標準五階段流程，含判斷分支", BuildFlowchart),
        new("mindmap", "心智圖", "\uE9D9", "中心主題搭配四個主要分支與延伸節點", BuildMindMap),
        new("kanban", "三欄規劃", "\uE8FD", "待辦、進行中、完成三個群組欄位", BuildKanban),
        new("swot", "SWOT 四象限", "\uE80A", "優勢、劣勢、機會、威脅 2×2 分析框架", BuildSwot),
        new("blank", "空白白板", "\uE7C3", "清空目前畫布（可按 Ctrl+Z 復原）", _ => ([], [])),
    ];

    static BoardNode Node(string kind, string title, double x, double y, double w = 220, double h = 104, string content = "", string color = "", string? groupId = null) => new()
    {
        Kind = kind,
        Title = title,
        Content = content,
        X = x,
        Y = y,
        Width = w,
        Height = h,
        ColorTag = color,
        GroupId = groupId,
    };

    static BoardEdge Edge(BoardNode from, BoardNode to, string fromAnchor = "right", string toAnchor = "left", string label = "") => new()
    {
        FromId = from.Id,
        ToId = to.Id,
        FromAnchor = fromAnchor,
        ToAnchor = toAnchor,
        Label = label,
    };

    static (List<BoardNode>, List<BoardEdge>) BuildFlowchart(Point origin)
    {
        var ox = origin.X;
        var oy = origin.Y;

        var start = Node("text", "開始", ox, oy, 180, 88, "定義目標與輸入條件", "sage");
        var gather = Node("task", "步驟一：蒐集資訊", ox + 250, oy - 22, 232, 132, "盤點現況與需求", "sky");
        var plan = Node("task", "步驟二：規劃方案", ox + 550, oy - 22, 232, 132, "拆解工作並排列順序", "sky");
        var check = Node("text", "確認是否通過？", ox + 850, oy, 200, 96, "檢查品質與目標達成度", "amber");
        var done = Node("text", "完成", ox + 1120, oy, 180, 88, "交付成果並紀錄心得", "sage");
        var revise = Node("task", "修正與調整", ox + 550, oy + 170, 232, 132, "針對回饋修改方案", "rose");

        List<BoardNode> nodes = [start, gather, plan, check, done, revise];
        List<BoardEdge> edges =
        [
            Edge(start, gather),
            Edge(gather, plan),
            Edge(plan, check),
            Edge(check, done, "right", "left", "是"),
            Edge(check, revise, "bottom", "right", "否"),
            Edge(revise, plan, "top", "bottom"),
        ];
        return (nodes, edges);
    }

    static (List<BoardNode>, List<BoardEdge>) BuildMindMap(Point origin)
    {
        var cx = origin.X;
        var cy = origin.Y;

        var center = Node("text", "核心主題", cx - 115, cy - 52, 230, 104, "雙擊輸入這次發想的主題", "violet");

        var leftTop = Node("text", "目標", cx - 440, cy - 190, 210, 92, "希望達成什麼結果？", "sage");
        var leftBottom = Node("text", "關鍵問題", cx - 440, cy + 98, 210, 92, "目前有哪些限制或風險？", "rose");
        var rightTop = Node("text", "靈感與方案", cx + 230, cy - 190, 210, 92, "有哪些可能的做法？", "sky");
        var rightBottom = Node("task", "下一步行動", cx + 230, cy + 98, 210, 132, "立刻能開始的第一件事", "amber");

        var subIdea1 = Node("text", "想法 A", cx + 520, cy - 250, 180, 82, "補充說明", "sky");
        var subIdea2 = Node("text", "想法 B", cx + 520, cy - 130, 180, 82, "補充說明", "sky");

        List<BoardNode> nodes = [center, leftTop, leftBottom, rightTop, rightBottom, subIdea1, subIdea2];
        List<BoardEdge> edges =
        [
            Edge(center, leftTop, "left", "right"),
            Edge(center, leftBottom, "left", "right"),
            Edge(center, rightTop, "right", "left"),
            Edge(center, rightBottom, "right", "left"),
            Edge(rightTop, subIdea1, "right", "left"),
            Edge(rightTop, subIdea2, "right", "left"),
        ];
        return (nodes, edges);
    }

    static (List<BoardNode>, List<BoardEdge>) BuildKanban(Point origin)
    {
        const double colW = 300;
        const double colH = 380;
        const double gap = 36;
        var ox = origin.X;
        var oy = origin.Y;

        var todoGroup = Node("group", "待辦", ox, oy, colW, colH, "", "sky");
        var doingGroup = Node("group", "進行中", ox + colW + gap, oy, colW, colH, "", "amber");
        var doneGroup = Node("group", "完成", ox + (colW + gap) * 2, oy, colW, colH, "", "sage");

        var todo1 = Node("task", "待辦項目 1", todoGroup.X + 24, todoGroup.Y + 54, 252, 132, "雙擊編輯內容", "", todoGroup.Id);
        var todo2 = Node("task", "待辦項目 2", todoGroup.X + 24, todoGroup.Y + 202, 252, 132, "雙擊編輯內容", "", todoGroup.Id);
        var doing1 = Node("task", "目前專注項目", doingGroup.X + 24, doingGroup.Y + 54, 252, 132, "進行中的工作", "", doingGroup.Id);
        var done1 = Node("task", "已完成項目", doneGroup.X + 24, doneGroup.Y + 54, 252, 132, "階段成果", "", doneGroup.Id);
        done1.Done = true;

        return ([todoGroup, doingGroup, doneGroup, todo1, todo2, doing1, done1], []);
    }

    static (List<BoardNode>, List<BoardEdge>) BuildSwot(Point origin)
    {
        const double boxW = 340;
        const double boxH = 260;
        const double gap = 28;
        var ox = origin.X;
        var oy = origin.Y;

        var s = Node("group", "優勢 (Strengths)", ox, oy, boxW, boxH, "", "sage");
        var w = Node("group", "劣勢 (Weaknesses)", ox + boxW + gap, oy, boxW, boxH, "", "rose");
        var o = Node("group", "機會 (Opportunities)", ox, oy + boxH + gap, boxW, boxH, "", "sky");
        var t = Node("group", "威脅 (Threats)", ox + boxW + gap, oy + boxH + gap, boxW, boxH, "", "amber");

        var s1 = Node("text", "內部優勢", s.X + 24, s.Y + 56, 292, 108, "我們擅長什麼？有哪些獨特資源？", "", s.Id);
        var w1 = Node("text", "內部劣勢", w.X + 24, w.Y + 56, 292, 108, "有哪些待補強的地方或資源限制？", "", w.Id);
        var o1 = Node("text", "外部機會", o.X + 24, o.Y + 56, 292, 108, "有哪些趨勢或合作機會可以把握？", "", o.Id);
        var t1 = Node("text", "外部威脅", t.X + 24, t.Y + 56, 292, 108, "有哪些競爭或潛在風險需要留意？", "", t.Id);

        return ([s, w, o, t, s1, w1, o1, t1], []);
    }
}

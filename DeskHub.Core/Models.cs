using System.Text.Json.Serialization;

namespace DeskHub;

// 重複任務的規則：完成時不留在「已完成」，而是把截止日推到下一次。
static class Repeats
{
    public const string Review = "review";
    static readonly int[] ReviewDays = [1, 2, 4, 7, 15, 30]; // 遺忘曲線：每次複習後隔幾天再複習
    public static readonly string[] Keys = ["", "daily", "weekly", "monthly", Review];

    public static string Name(string key) => key switch { "daily" => "每日", "weekly" => "每週", "monthly" => "每月", Review => "遺忘曲線", _ => "不重複" };

    // done 是包含這次在內完成過幾次；null 代表已經全部複習完。day 是每月固定的日子，月底不足時才提前。
    public static DateTime? Next(string key, DateTime due, DateTime today, int done, int day)
    {
        if (key == Review) return done <= ReviewDays.Length ? today.AddDays(ReviewDays[done - 1]) : null;
        var next = due;
        do
        {
            if (key == "monthly")
            {
                next = next.AddDays(1 - next.Day).AddMonths(1);
                next = next.AddDays(Math.Min(day, DateTime.DaysInMonth(next.Year, next.Month)) - 1);
            }
            else next = next.AddDays(key == "weekly" ? 7 : 1);
        }
        while (next <= today);
        return next;
    }
}

class Step
{
    public string Name { get; set; } = "";
    public bool Done { get; set; }
}

class TodoTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public int Column { get; set; } // 0 待處理, 1 進行中, 2 已完成
    public bool InBacklog { get; set; } // 待辦池：無限期，拖進看板才算待處理
    public DateTime? CompletedAt { get; set; }
    public DateTime? DueDate { get; set { field = value; if (value == null) DueTime = null; } }
    public TimeSpan? DueTime { get; set; }         // 截止日當天幾點；和日期分開存，改日期或重複時時間不變
    public DateTime? RemindedFor { get; set; }     // 已經為哪個截止時間提醒過
    public DateTime? SnoozeUntil { get; set; }     // 按了延後，到這個時間再提醒一次
    public string Note { get; set; } = "";
    public List<Step> Steps { get; set; } = [];
    public string? GoogleEventId { get; set; }
    public string? GoogleCalendarId { get; set; }
    public DateTime? GoogleSyncedAt { get; set; }
    public string ColorTag { get; set; } = "";
    public List<string> Attachments { get; set; } = [];
    public DateTime? GoogleSyncedDue { get; set; } // 上次同步時兩邊一致的截止日，用來分辨是哪一邊改了
    public string Repeat { get; set; } = "";       // Repeats.Keys
    public int RepeatCount { get; set; }           // 完成過幾次
    public int RepeatDay { get; set; }             // 每月固定的日子
    public DateTime? RepeatedAt { get; set; }      // 上次完成的時間
    public DateTime? RepeatedDue { get; set; }     // 上次完成前的截止日，按錯時用來還原

    [JsonIgnore]
    public DateTime? DueAt => DueDate?.Date + DueTime;
    [JsonIgnore]
    public string DueClock => Clock(DueTime);
    public static string Clock(TimeSpan? time) => time?.ToString(@"hh\:mm") ?? "";

    [JsonIgnore]
    public bool Repeating => Repeat.Length > 0;
    [JsonIgnore]
    public bool RepeatedToday => Repeating && RepeatedAt?.Date == DateTime.Today;
    // 今天要出現在桌面層「每日必做」的：到期還沒做，或今天做過的
    [JsonIgnore]
    public bool IsRoutineToday => Repeating && !InBacklog && (RepeatedToday || (!IsDone && (DueDate == null || DueDate.Value.Date <= DateTime.Today)));
    [JsonIgnore]
    public bool IsDone => Column == 2;
    [JsonIgnore]
    public bool IsOverdue => !IsDone && DueDate is DateTime d && d.Date < DateTime.Today;

    public void SetColumn(int column)
    {
        if (column == Column) return;
        if (column == 2 && Repeating)
        {
            if (RepeatedToday) return; // 連點兩次不會多跳一期
            var due = (DueDate ?? DateTime.Today).Date;
            if (RepeatDay == 0 || due.Day != Math.Min(RepeatDay, DateTime.DaysInMonth(due.Year, due.Month))) RepeatDay = due.Day;
            var next = Repeats.Next(Repeat, due, DateTime.Today, RepeatCount + 1, RepeatDay);
            (RepeatedDue, RepeatedAt, RepeatCount) = (DueDate, DateTime.Now, RepeatCount + 1);
            if (next != null)
            {
                DueDate = next;
                Column = 0;
                foreach (var step in Steps) step.Done = false;
                return;
            }
        }
        Column = column;
        CompletedAt = column == 2 ? DateTime.Now : null;
    }

    public const int RemindMinutes = 10;

    // 前幾天錯過的不再逐一跳，由每天早上的截止提醒彙整。
    public bool NeedsReminder(DateTime now)
    {
        if (IsDone || (InBacklog && Repeating) || DueAt is not DateTime at) return false;
        return RemindedFor == at ? SnoozeUntil <= now : at.Date >= now.Date && now >= at.AddMinutes(-RemindMinutes);
    }

    public void MarkReminded() => (RemindedFor, SnoozeUntil) = (DueAt, null);

    public void SetRepeat(string key)
    {
        if (key == Repeat) return;
        (Repeat, RepeatCount, RepeatDay, RepeatedAt, RepeatedDue) = (key, 0, 0, null, null);
        if (key.Length == 0) return;
        DueDate ??= DateTime.Today;
        InBacklog = false;
        if (Column == 2) (Column, CompletedAt) = (0, null);
    }

    // 今天按錯了完成：回到完成前的狀態。
    public void UndoRepeat()
    {
        if (!RepeatedToday) return;
        (DueDate, RepeatedAt, RepeatedDue, RepeatCount) = (RepeatedDue, null, null, RepeatCount - 1);
        (Column, CompletedAt) = (0, null);
    }
}

class NoteItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = ""; // 選填的短標題；空白時便利貼顯示建立時間
    public string Content { get; set; } = "";
    public bool Pinned { get; set; }
    public bool Archived { get; set; } // 封存：不出現在牆上和桌面層，但還找得到
    public string ColorTag { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    // 紙條牆自由畫布座標與外觀（舊版 notes.json 缺欄位時自動使用預設值，double.IsNaN 表示尚未排位）
    public double X { get; set; } = double.NaN;
    public double Y { get; set; } = double.NaN;
    public double Width { get; set; } = 220;
    public double Height { get; set; } = 160;
    public double Rotation { get; set; }
    public int ZIndex { get; set; }

    [JsonIgnore]
    public bool HasBoardPosition => !double.IsNaN(X) && !double.IsNaN(Y) && !double.IsInfinity(X) && !double.IsInfinity(Y);

    // 有標題就用標題，否則第一行當任務名稱；其餘文字留在備註。整張空白時沒有東西可轉。
    public TodoTask? ToTask()
    {
        var (title, rest) = (Title.Trim(), Content.Trim());
        if (title.Length == 0)
        {
            var lines = rest.Split('\n', 2);
            (title, rest) = (lines[0].Trim(), lines.Length > 1 ? lines[1].Trim() : "");
        }
        return title.Length == 0 ? null : new TodoTask { Title = title, Note = rest, InBacklog = true };
    }
}

sealed class BoardIndexEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "未命名白板";
    public string? ParentBoardId { get; set; } // null 表示頂層專案白板；有值表示某任務節點的深層子白板
    public bool Shelved { get; set; } // 收起來：不佔分頁，要看時再打開
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

sealed class BoardNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "task"; // task | text | image | link | file | group
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 248;
    public double Height { get; set; } = 128;
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string? MediaPath { get; set; }        // attachments/ 內的 GUID 檔名（相對）
    public string? OriginalFileName { get; set; } // 原始顯示檔名
    public string? Url { get; set; }
    public string ColorTag { get; set; } = "";
    public string? LinkedTaskId { get; set; }     // 對應 TodoTask.Id
    public string? ChildBoardId { get; set; }     // 任務節點專屬的深層子白板 ID
    public string? GroupId { get; set; }          // 所屬群組節點 Id；null 代表未分組
    public bool Collapsed { get; set; }           // 群組是否收合
    public bool Done { get; set; }                // 非連動節點的完成狀態
    public int ZIndex { get; set; }
}

sealed class BoardEdge
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FromId { get; set; } = "";
    public string ToId { get; set; } = "";
    public string FromAnchor { get; set; } = "right"; // top | bottom | left | right
    public string ToAnchor { get; set; } = "left";
    public string Label { get; set; } = "";
}

sealed class BoardData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "我的工作站白板";
    public string? ParentBoardId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public double ViewportX { get; set; }
    public double ViewportY { get; set; }
    public double Zoom { get; set; } = 1.0;
    public List<BoardNode> Nodes { get; set; } = [];
    public List<BoardEdge> Edges { get; set; } = [];

    // 檔案還在但讀不到時的空白替身：只供顯示，絕不能存檔，否則會蓋掉原檔。
    [JsonIgnore]
    public bool Unread { get; init; }

    // Cycle-safe BFS：避免手動拉線產生環狀參照導致遞迴爆堆疊
    public HashSet<string> GetSubtreeNodeIds(string rootId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        visited.Add(rootId);
        queue.Enqueue(rootId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var edge in Edges)
            {
                if (edge.FromId == current && visited.Add(edge.ToId))
                    queue.Enqueue(edge.ToId);
            }
            // 收合的群組在畫面上是一張卡片，藏在裡面的節點跟著它走
            if (Nodes.Any(n => n.Id == current && n.Kind == "group" && n.Collapsed))
                foreach (var member in Nodes.Where(n => n.GroupId == current && visited.Add(n.Id)))
                    queue.Enqueue(member.Id);
        }
        return visited;
    }

    public const double GroupPadX = 24;
    public const double GroupPadTop = 48;
    public const double GroupPadBottom = 24;

    // 讓群組框包住成員；onlyExpand 時只會變大，不會縮小。
    public void FitGroup(BoardNode group, bool onlyExpand = false)
    {
        var members = Nodes.Where(n => n.Kind != "group" && n.GroupId == group.Id).ToList();
        if (members.Count == 0) return;
        var left = members.Min(n => n.X) - GroupPadX;
        var top = members.Min(n => n.Y) - GroupPadTop;
        var right = members.Max(n => n.X + n.Width) + GroupPadX;
        var bottom = members.Max(n => n.Y + n.Height) + GroupPadBottom;
        if (onlyExpand)
        {
            left = Math.Min(group.X, left);
            top = Math.Min(group.Y, top);
            right = Math.Max(group.X + group.Width, right);
            bottom = Math.Max(group.Y + group.Height, bottom);
        }
        (group.X, group.Y) = (left, top);
        group.Width = Math.Max(260, right - left);
        group.Height = Math.Max(160, bottom - top);
    }

    public bool HasEdge(string fromId, string toId) =>
        Edges.Any(e => e.FromId == fromId && e.ToId == toId);
}

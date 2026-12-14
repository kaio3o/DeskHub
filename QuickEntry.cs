using System.Text.RegularExpressions;

namespace DeskHub;

// What the bottom input line means: a task (title, due date, where it goes) or, with @time, a calendar event.
record QuickEntry(string Title, DateTime? Due, bool Backlog, int Column, DateTime? EventStart, DateTime? EventEnd, bool Note = false)
{
    public bool IsEvent => EventStart.HasValue;

    // !日期 → due date, #backlog / #待辦池 / #待處理 / #進行中 / #記 → where it goes, @[日期]時間[-時間] → calendar event.
    public static QuickEntry Parse(string text)
    {
        DateTime? due = null;
        DateTime? eventDay = null;
        TimeSpan? from = null, to = null;
        var backlog = false;
        var note = false;
        var column = 0;
        var words = new List<string>();

        foreach (var word in Regex.Split(text.Trim(), @"\s+").Where(w => w.Length > 0))
        {
            var mark = word[0];
            var rest = word[1..];
            if (rest.Length > 0 && mark is '!' or '！' && NaturalDateParser.TryParse(rest, out var d, out _))
            {
                due = d;
                continue;
            }
            if (rest.Length > 0 && mark is '#' or '＃')
            {
                switch (rest.ToLowerInvariant())
                {
                    case "backlog" or "待辦池" or "池": backlog = true; note = false; continue;
                    case "待處理" or "todo": backlog = false; note = false; column = 0; continue;
                    case "進行中" or "doing": backlog = false; note = false; column = 1; continue;
                    case "記" or "隨手記" or "note": note = true; continue;
                }
            }
            if (rest.Length > 0 && mark is '@' or '＠' && TryParseTime(rest, out var day, out var start, out var end))
            {
                eventDay = day;
                (from, to) = (start, end);
                continue;
            }
            words.Add(word);
        }

        var title = string.Join(' ', words);
        if (note || from is not TimeSpan f) return new QuickEntry(title, due, backlog, column, null, null, note);
        var date = (eventDay ?? due ?? DateTime.Today).Date;
        var endTime = to is TimeSpan t && t > f ? t : f.Add(TimeSpan.FromHours(1));
        return new QuickEntry(title, due, backlog, column, date + f, date + endTime);
    }

    public static readonly char[] Marks = ['!', '！', '#', '＃', '@', '＠'];

    // What the suggestion list offers after a mark; Token is what replaces the word being typed.
    public static List<(string Token, string Label, string Hint)> Suggest(string word, DateTime now)
    {
        var list = new List<(string Token, string Label, string Hint)>();
        if (word.Length == 0) return list;
        var rest = word[1..];
        var today = now.Date;
        static string Day(DateTime d) => $"{d:M月d日} 週{"日一二三四五六"[(int)d.DayOfWeek]}";

        switch (word[0])
        {
            case '!' or '！':
            {
                foreach (var w in new[] { "今天", "明天", "後天", "這週五", "下週一", "下週五" })
                    if (w.StartsWith(rest) && NaturalDateParser.TryParse(w, out var d, out _))
                        list.Add(("!" + w, w, Day(d)));
                if (list.Count == 0 && rest.Length > 0 && NaturalDateParser.TryParse(rest, out var typed, out var left) && left.Length == 0)
                    list.Add(("!" + rest, rest, Day(typed)));
                list.Add(("", "選擇日期…", "開啟日曆"));
                break;
            }
            case '#' or '＃':
                foreach (var (tag, hint) in new[] { ("待處理", "看板第一欄（預設）"), ("進行中", "看板第二欄"), ("待辦池", "沒有期限，之後再拖進看板"), ("記", "存成隨手記，不是任務") })
                    if (tag.StartsWith(rest) || (tag == "待辦池" && "backlog".StartsWith(rest, StringComparison.OrdinalIgnoreCase)))
                        list.Add(("#" + tag, "#" + tag, hint));
                break;
            case '@' or '＠':
            {
                var m = Regex.Match(rest, @"^(?<d>\D*)(?<h>\d{1,2})?$");
                var dayText = m.Success ? m.Groups["d"].Value : "";
                DateTime? day = null;
                if (dayText.Length > 0)
                {
                    if (!NaturalDateParser.TryParse(dayText, out var d, out _)) break;
                    day = d;
                }
                if (m.Success && m.Groups["h"].Success && int.TryParse(m.Groups["h"].Value, out var h) && h < 24)
                {
                    foreach (var (s, e) in new[] { ($"{h:00}:00", $"{(h + 1) % 24:00}:00"), ($"{h:00}:30", $"{(h + 1) % 24:00}:30") })
                    {
                        list.Add(($"@{dayText}{s}", $"{dayText}{s}", "預設 1 小時"));
                        list.Add(($"@{dayText}{s}-{e}", $"{dayText}{s}-{e}", "指定結束時間"));
                    }
                    break;
                }
                if (day is null)
                {
                    var next = now.AddHours(1);
                    var slot = $"{next.Hour:00}:00";
                    list.Add(($"@{slot}", slot, "今天，一小時"));
                    list.Add(("@明天09:00", "明天09:00", Day(today.AddDays(1))));
                    list.Add(("@明天14:00", "明天14:00", Day(today.AddDays(1))));
                }
                else
                {
                    list.Add(($"@{dayText}09:00", $"{dayText}09:00", Day(day.Value)));
                    list.Add(($"@{dayText}14:00", $"{dayText}14:00", Day(day.Value)));
                }
                break;
            }
        }
        return list;
    }

    // "15:00", "15", "15:00-16:30", "明天15:00", "12/18 14:00" (date glued to the time).
    static bool TryParseTime(string s, out DateTime? day, out TimeSpan start, out TimeSpan? end)
    {
        day = null;
        start = default;
        end = null;
        var m = Regex.Match(s, @"^(?<d>.*?)(?<h1>\d{1,2})(?::(?<m1>\d{2}))?(?:[-~～](?<h2>\d{1,2})(?::(?<m2>\d{2}))?)?$");
        if (!m.Success) return false;
        if (m.Groups["d"].Value is { Length: > 0 } dayText)
        {
            if (!NaturalDateParser.TryParse(dayText, out var d, out _)) return false;
            day = d;
        }
        if (!TryTime(m.Groups["h1"].Value, m.Groups["m1"].Value, out start)) return false;
        if (m.Groups["h2"].Success)
        {
            if (!TryTime(m.Groups["h2"].Value, m.Groups["m2"].Value, out var e)) return false;
            end = e;
        }
        return true;
    }

    static bool TryTime(string h, string m, out TimeSpan time)
    {
        time = default;
        var hour = int.Parse(h);
        var minute = m.Length > 0 ? int.Parse(m) : 0;
        if (hour > 23 || minute > 59) return false;
        time = new TimeSpan(hour, minute, 0);
        return true;
    }
}

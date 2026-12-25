using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DeskHub;

class GoogleEvent
{
    public string Id { get; set; } = "";
    public string CalendarId { get; set; } = "primary";
    public string ColorHex { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public bool IsAllDay { get; set; }
    public string HtmlLink { get; set; } = "";
    public string Location { get; set; } = "";
    public string MeetingUrl { get; set; } = "";
    public string? DeskHubTaskId { get; set; }

    [JsonIgnore]
    public string TimeLabel => IsAllDay ? "全天" : Start.ToString("HH:mm");

    public bool OccursOn(DateTime day)
    {
        var d = day.Date;
        if (IsAllDay)
            return d >= Start.Date && d < End.Date;
        var endDate = End > Start && End.TimeOfDay == TimeSpan.Zero ? End.Date.AddDays(-1) : End.Date;
        return d >= Start.Date && d <= endDate;
    }
}

static class NaturalDateParser
{
    static readonly Dictionary<string, DayOfWeek> DayMap = new()
    {
        ["一"] = DayOfWeek.Monday, ["二"] = DayOfWeek.Tuesday, ["三"] = DayOfWeek.Wednesday,
        ["四"] = DayOfWeek.Thursday, ["五"] = DayOfWeek.Friday, ["六"] = DayOfWeek.Saturday,
        ["日"] = DayOfWeek.Sunday, ["天"] = DayOfWeek.Sunday,
    };

    public static bool TryParse(string input, out DateTime date, out string cleanedTitle)
    {
        date = default;
        cleanedTitle = input.Trim();
        if (string.IsNullOrWhiteSpace(input)) return false;

        var today = DateTime.Today;
        string? matched = null;

        // 1. 相對天數：今天/明天/後天/大後天
        var rel = Regex.Match(input, @"(?<!\S)(今天|今日|明天|明日|後天|大後天)(?!\S)");
        if (!rel.Success) rel = Regex.Match(input, @"(今天|今日|明天|明日|後天|大後天)");
        if (rel.Success)
        {
            matched = rel.Value;
            date = rel.Value switch
            {
                "今天" or "今日" => today,
                "明天" or "明日" => today.AddDays(1),
                "後天" => today.AddDays(2),
                "大後天" => today.AddDays(3),
                _ => today,
            };
        }

        // 2. N 天後
        if (matched == null)
        {
            var daysAfter = Regex.Match(input, @"(\d{1,3})\s*天[後內]");
            if (daysAfter.Success && int.TryParse(daysAfter.Groups[1].Value, out var n) && n is >= 0 and <= 365)
            {
                matched = daysAfter.Value;
                date = today.AddDays(n);
            }
        }

        // 3. 這週X / 下週X
        if (matched == null)
        {
            var weekMatch = Regex.Match(input, @"(這|本|下)[週周]([一二三四五六日天])");
            if (weekMatch.Success && DayMap.TryGetValue(weekMatch.Groups[2].Value, out var targetDow))
            {
                matched = weekMatch.Value;
                int curDow = ((int)today.DayOfWeek + 6) % 7; // Monday=0 .. Sunday=6
                int targetIdx = ((int)targetDow + 6) % 7;
                int offset = targetIdx - curDow;
                if (weekMatch.Groups[1].Value == "下") offset += 7;
                else if (offset < 0) offset += 7;
                date = today.AddDays(offset);
            }
        }

        // 4. 明確日期：yyyy/M/d, M/d, M月d日/號
        if (matched == null)
        {
            var ymd = Regex.Match(input, @"(?:(\d{4})[/-])?(\d{1,2})[/-](\d{1,2})(?!\d)");
            if (ymd.Success
                && int.TryParse(ymd.Groups[2].Value, out var m)
                && int.TryParse(ymd.Groups[3].Value, out var d))
            {
                int y = ymd.Groups[1].Success && int.TryParse(ymd.Groups[1].Value, out var parsedY) ? parsedY : today.Year;
                if (m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m))
                {
                    var candidate = new DateTime(y, m, d);
                    if (!ymd.Groups[1].Success && candidate < today)
                        candidate = candidate.AddYears(1);
                    matched = ymd.Value;
                    date = candidate;
                }
            }
        }

        if (matched == null)
        {
            var zhDate = Regex.Match(input, @"(\d{1,2})\s*月\s*(\d{1,2})\s*[日號]");
            if (zhDate.Success
                && int.TryParse(zhDate.Groups[1].Value, out var m)
                && int.TryParse(zhDate.Groups[2].Value, out var d)
                && m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(today.Year, m))
            {
                var candidate = new DateTime(today.Year, m, d);
                if (candidate < today) candidate = candidate.AddYears(1);
                matched = zhDate.Value;
                date = candidate;
            }
        }

        if (matched == null) return false;
        cleanedTitle = Regex.Replace(input.Replace(matched, " "), @"\s{2,}", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleanedTitle)) cleanedTitle = input.Trim();
        return true;
    }
}

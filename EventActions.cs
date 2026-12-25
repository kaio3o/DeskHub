using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Controls;

namespace DeskHub;

// 行程卡的動作，桌面層和時間線共用。
static partial class EventActions
{
    [GeneratedRegex(@"https://(?:[\w-]+\.)*(?:zoom\.us|meet\.google\.com|teams\.microsoft\.com|teams\.live\.com|webex\.com)/[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingLink();

    // Zoom、Teams 等邀請通常只把連結寫在地點或說明裡。
    public static string FindMeeting(string text) => MeetingLink().Match(System.Net.WebUtility.HtmlDecode(text)).Value;

    // 地點只是會議網址時不重複顯示。
    public static string Place(GoogleEvent ev) => ev.Location.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? "" : ev.Location.ReplaceLineEndings(" ").Trim();

    // 網址來自行程內容，只開網頁，不執行其他東西。
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { } // 沒有預設瀏覽器
    }

    public static TodoTask Prepare(GoogleEvent ev)
    {
        var lines = new List<string> { ev.IsAllDay ? $"{ev.Start:M月d日} 全天" : $"{ev.Start:M月d日 HH:mm}-{ev.End:HH:mm}" };
        if (Place(ev) is { Length: > 0 } place) lines.Add("地點：" + place);
        if (ev.MeetingUrl.Length > 0) lines.Add("會議：" + ev.MeetingUrl);
        var day = ev.Start.Date < DateTime.Today ? DateTime.Today : ev.Start.Date;
        return new TodoTask { Title = "準備：" + ev.Title, DueDate = day, Note = string.Join("\n", lines) };
    }

    public static ContextMenu Menu(GoogleEvent ev, ContextMenu menu)
    {
        void Add(string header, Action act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        Add("建立準備任務", () =>
        {
            Hub.Tasks.Add(Prepare(ev));
            Hub.Commit(ChangeSource.Tasks);
        });
        if (ev.MeetingUrl.Length > 0) Add("加入會議", () => OpenUrl(ev.MeetingUrl));
        if (ev.HtmlLink.Length > 0) Add("在 Google 日曆開啟", () => OpenUrl(ev.HtmlLink));
        return menu;
    }
}

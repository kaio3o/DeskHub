using System.Windows.Media;

namespace DeskHub;

// 桌面層輸入列送出之後的畫面變化，以及下方的提示列；輸入列本身在 QuickInput。
public partial class MainWindow
{
    #region 輸入列

    void InputAdded(QuickEntry entry)
    {
        if (entry.Note)
        {
            showNotes = true;
            ApplyTab();
            notePage = int.MaxValue; // the newest note is on the last page
            RenderNotes();
        }
        else if (entry.IsEvent) ShowDay(entry.EventStart!.Value);
        else if (entry.Backlog)
        {
            showNotes = false;
            ApplyTab();
        }
    }

    // null brings back the syntax hint (or a lasting save error).
    void ShowHint(string? message, bool error = false)
    {
        hintTimer.Stop();
        if (message == null)
        {
            var status = Hub.Status;
            HintText.Text = status == "" ? Hint : status;
            HintText.Foreground = Res(status == "" ? "Faint" : "Error");
            return;
        }
        HintText.Text = message;
        HintText.Foreground = Res(error ? "Error" : "Accent");
        hintTimer.Start();
    }

    #endregion
}

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace DeskHub;

sealed class TrayIcon : IDisposable
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    readonly Forms.NotifyIcon notify;
    readonly Icon icon;

    public TrayIcon(App app)
    {
        icon = BuildIcon();
        var menu = new Forms.ContextMenuStrip();

        var openWorkspace = new Forms.ToolStripMenuItem("開啟工作站", null, (_, _) => app.Dispatcher.Invoke(() => WorkspaceWindow.Open()))
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        };
        menu.Items.Add(openWorkspace);
        menu.Items.Add(new Forms.ToolStripMenuItem("快速記錄", null, (_, _) => app.Dispatcher.Invoke(QuickCapture.Toggle)));
        menu.Items.Add(new Forms.ToolStripMenuItem("截圖轉文字", null, (_, _) => app.Dispatcher.Invoke(ImageText.CaptureToNote)) { ToolTipText = "讀出剪貼簿圖片裡的文字，存成隨手記" });
        menu.Items.Add(new Forms.ToolStripMenuItem("每日規劃", null, (_, _) => app.Dispatcher.Invoke(DailyPlan.Open)));
        var stopFocus = new Forms.ToolStripMenuItem("停止番茄鐘", null, (_, _) => app.Dispatcher.Invoke(Pomodoro.Stop));
        menu.Items.Add(stopFocus);
        var openSettings = new Forms.ToolStripMenuItem("開啟設定", null, (_, _) => app.Dispatcher.Invoke(SettingsWindow.Open));
        menu.Items.Add(openSettings);
        menu.Items.Add(new Forms.ToolStripMenuItem("回收桶", null, (_, _) => app.Dispatcher.Invoke(() => Trash.Open(null))));
        var undoAiItem = new Forms.ToolStripMenuItem("復原 AI 操作", null, (_, _) => app.Dispatcher.Invoke(() =>
        {
            var undone = Hub.UndoLastAiAction(null);
            if (undone != null) Notify("已復原 AI 操作", undone.Summary);
        }));
        menu.Items.Add(undoAiItem);
        menu.Items.Add(new Forms.ToolStripMenuItem("傳送測試通知", null, (_, _) => app.Dispatcher.Invoke(Reminders.Test)));
        menu.Items.Add(new Forms.ToolStripSeparator());

        var lockItem = new Forms.ToolStripMenuItem("鎖定位置", null, (_, _) =>
        {
            Settings.Current.Locked = !Settings.Current.Locked;
            if (Settings.Current.Locked) app.RememberPlacements();
            Settings.Current.Save();
            app.ApplySettings();
        });
        menu.Items.Add(lockItem);

        menu.Items.Add(new Forms.ToolStripMenuItem("還原預設位置", null, (_, _) => app.ResetPlacements()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("結束 DeskHub", null, (_, _) => app.Quit()));

        menu.Opening += (_, _) =>
        {
            lockItem.Checked = Settings.Current.Locked;
            var latest = Hub.AiUndo.Peek();
            undoAiItem.Enabled = latest != null;
            undoAiItem.Text = latest == null ? "復原 AI 操作（無紀錄）" : $"復原 AI：{latest.Summary}";
            stopFocus.Visible = Pomodoro.Running;
        };

        notify = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = Idle,
            ContextMenuStrip = menu,
            Visible = true,
        };
        Pomodoro.Changed += ShowFocus;
        notify.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                app.Dispatcher.Invoke(() => WorkspaceWindow.Open());
        };
    }

    const string Idle = "DeskHub（點此開啟工作站）";

    void ShowFocus()
    {
        var text = Pomodoro.Running ? Pomodoro.Label : Idle;
        notify.Text = text.Length > 60 ? text[..60] : text; // 系統匣提示有長度上限
    }

    static Icon BuildIcon()
    {
        var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream("DeskHub.app.ico");
        if (stream != null)
        {
            using (stream) return new Icon(stream, 32, 32);
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = new GraphicsPath();
            path.AddArc(2, 2, 12, 12, 180, 90);
            path.AddArc(18, 2, 12, 12, 270, 90);
            path.AddArc(18, 18, 12, 12, 0, 90);
            path.AddArc(2, 18, 12, 12, 90, 90);
            path.CloseFigure();

            using var bg = new LinearGradientBrush(new Point(0, 0), new Point(32, 32),
                Color.FromArgb(0x1E, 0x29, 0x3B), Color.FromArgb(0x0F, 0x17, 0x2A));
            g.FillPath(bg, path);

            using var border = new Pen(Color.FromArgb(0x64, 0xE8, 0xFF), 2f);
            g.DrawPath(border, path);

            using var check = new Pen(Color.FromArgb(0x64, 0xE8, 0xFF), 3f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            g.DrawLines(check, [new Point(9, 16), new Point(14, 21), new Point(23, 11)]);
        }

        var hIcon = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
        finally { DestroyIcon(hIcon); }
    }

    public void Notify(string title, string message) =>
        notify.ShowBalloonTip(4000, title, message, Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        Pomodoro.Changed -= ShowFocus;
        notify.Visible = false;
        notify.Dispose();
        icon.Dispose();
    }
}

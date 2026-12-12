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

        var openSettings = new Forms.ToolStripMenuItem("開啟設定", null, (_, _) => app.Dispatcher.Invoke(SettingsWindow.Open))
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        };
        menu.Items.Add(openSettings);
        menu.Items.Add(new Forms.ToolStripSeparator());

        var toggles = new List<(string Key, Forms.ToolStripMenuItem Item)>();
        foreach (var (key, name) in Settings.Optional)
        {
            var k = key;
            var item = new Forms.ToolStripMenuItem($"顯示「{name}」", null, (_, _) =>
            {
                var visible = Settings.Current.Hidden.Contains(k);
                if (!Settings.Current.SetVisible(k, visible)) return;
                Settings.Current.Save();
                app.ApplySettings();
            });
            toggles.Add((k, item));
            menu.Items.Add(item);
        }

        menu.Items.Add(new Forms.ToolStripSeparator());

        var lockItem = new Forms.ToolStripMenuItem("鎖定小工具位置", null, (_, _) =>
        {
            Settings.Current.Locked = !Settings.Current.Locked;
            if (Settings.Current.Locked) app.RememberPlacements();
            Settings.Current.Save();
            app.ApplySettings();
        });
        menu.Items.Add(lockItem);

        menu.Items.Add(new Forms.ToolStripMenuItem("還原預設排列", null, (_, _) => app.ResetPlacements()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("結束 DeskHub", null, (_, _) => app.Quit()));

        menu.Opening += (_, _) =>
        {
            foreach (var (k, item) in toggles)
                item.Checked = !Settings.Current.Hidden.Contains(k);
            lockItem.Checked = Settings.Current.Locked;
        };

        notify = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "DeskHub（點此開啟設定）",
            ContextMenuStrip = menu,
            Visible = true,
        };
        notify.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                app.Dispatcher.Invoke(SettingsWindow.Open);
        };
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
        notify.Visible = false;
        notify.Dispose();
        icon.Dispose();
    }
}

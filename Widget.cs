using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// The shared frame: a desktop-layer window with a title bar.
class Widget : Window
{
    readonly Placement fallback;
    readonly Border frame;
    readonly DockPanel header;
    readonly FrameworkElement dragHandle;
    readonly Action? closeAction;
    int lastBackdropW = -1, lastBackdropH = -1;
    string lastBackdropTheme = "";
    public string Key { get; }

    public Widget(string key, string title, UIElement body, Placement fallback, string iconData = "", string? closeTip = null, Action? close = null)
    {
        Key = key;
        this.fallback = fallback;
        closeAction = close;
        Title = "DeskHub " + title;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        MinWidth = 220;
        MinHeight = 130;
        SetResourceReference(TextElement.ForegroundProperty, "Text");
        SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");

        header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 8) };
        header.MouseLeftButtonDown += (_, _) =>
        {
            if (Settings.Current.Locked) return;
            DragMove();
            AlignToSiblings();
            KeepInsideScreen();
            Remember();
        };
        header.ContextMenu = BuildHeaderMenu(closeTip);

        var titleGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        dragHandle = Icons.Create(Icons.Drag, 14, "Subtle");
        dragHandle.Margin = new Thickness(0, 0, 5, 0);
        titleGroup.Children.Add(dragHandle);
        if (!string.IsNullOrEmpty(iconData))
        {
            var titleIcon = Icons.Create(iconData, 16, "Accent");
            titleIcon.Margin = new Thickness(0, 0, 7, 0);
            titleGroup.Children.Add(titleIcon);
        }
        titleGroup.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(titleGroup);

        var divider = new Border { Height = 1, Opacity = 0.45, Margin = new Thickness(0, 0, 0, 12) };
        divider.SetResourceReference(Border.BackgroundProperty, "OutlineVariant");

        var panel = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(divider, Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(divider);
        panel.Children.Add(body);

        frame = new Border { Padding = new Thickness(16), Child = panel, ClipToBounds = true };
        frame.SetResourceReference(Border.CornerRadiusProperty, "PanelCornerRadius");
        frame.SetResourceReference(Border.BorderThicknessProperty, "PanelBorderThickness");
        frame.SetResourceReference(Border.BackgroundProperty, "Panel");
        frame.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        Content = frame;

        Place(Settings.Current.Widgets.GetValueOrDefault(key) is { } saved && OnScreen(saved) ? saved : fallback);
        ApplyLock();
        SourceInitialized += (_, _) => DesktopLayer.Attach(this);
        Loaded += (_, _) => ApplyBackdrop(true);
        SizeChanged += (_, _) => ApplyBackdrop(false);
    }

    ContextMenu BuildHeaderMenu(string? closeTip)
    {
        var menu = new ContextMenu();
        var lockItem = new MenuItem();
        lockItem.Click += (_, _) =>
        {
            var app = (App)Application.Current;
            Settings.Current.Locked = !Settings.Current.Locked;
            if (Settings.Current.Locked) app.RememberPlacements();
            Settings.Current.Save();
            app.ApplySettings();
        };
        menu.Items.Add(lockItem);

        if (closeAction != null && Key == "detail")
        {
            var closeItem = new MenuItem { Header = closeTip ?? "關閉細項" };
            closeItem.Click += (_, _) => closeAction();
            menu.Items.Add(closeItem);
        }
        else if (Settings.Optional.Any(o => o.Key == Key))
        {
            var hideItem = new MenuItem { Header = "隱藏這個小工具" };
            hideItem.Click += (_, _) =>
            {
                if (!Settings.Current.SetVisible(Key, false)) return;
                Settings.Current.Save();
                ((App)Application.Current).ApplySettings();
            };
            menu.Items.Add(hideItem);
        }

        menu.Items.Add(new Separator());

        var resetItem = new MenuItem { Header = "還原預設排列" };
        resetItem.Click += (_, _) => ((App)Application.Current).ResetPlacements();
        menu.Items.Add(resetItem);

        var settingsItem = new MenuItem { Header = "開啟系統設定" };
        settingsItem.Click += (_, _) => SettingsWindow.Open();
        menu.Items.Add(settingsItem);

        menu.Items.Add(new Separator());

        var quitItem = new MenuItem { Header = "結束 DeskHub" };
        quitItem.Click += (_, _) => ((App)Application.Current).Quit();
        menu.Items.Add(quitItem);

        menu.Opened += (_, _) =>
        {
            lockItem.Header = Settings.Current.Locked ? "解鎖位置（可拖曳與縮放）" : "鎖定小工具位置";
        };
        return menu;
    }

    static bool OnScreen(Placement p) =>
        p.Left > SystemParameters.VirtualScreenLeft - p.Width + 80
        && p.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
        && p.Top >= SystemParameters.VirtualScreenTop
        && p.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;

    void Place(Placement p)
    {
        var area = SystemParameters.WorkArea;
        (Width, Height) = (p.Width, p.Height);
        Left = p.Left;
        Top = Math.Min(p.Top, Math.Max(area.Top, area.Bottom - 60));
    }

    public void ResetPlacement() => Place(fallback);

    void AlignToSiblings()
    {
        const double threshold = 8;
        const double gap = 10;
        var siblings = Application.Current.Windows.OfType<Widget>()
            .Where(w => w != this && w.IsVisible && w.ActualWidth > 0)
            .ToList();
        if (siblings.Count == 0) return;

        double? bestDx = null, bestDy = null;
        double minDx = threshold + 1, minDy = threshold + 1;

        foreach (var s in siblings)
        {
            // 水平對齊：左對左、右對右、左貼右(+gap)、右貼左(-gap)
            double[] xCandidates =
            [
                s.Left - Left,
                (s.Left + s.ActualWidth) - (Left + ActualWidth),
                (s.Left + s.ActualWidth + gap) - Left,
                (s.Left - gap) - (Left + ActualWidth),
            ];
            foreach (var dx in xCandidates)
            {
                if (Math.Abs(dx) < minDx) { minDx = Math.Abs(dx); bestDx = dx; }
            }

            // 垂直對齊：上對上、下對下、上貼下(+gap)、下貼上(-gap)
            double[] yCandidates =
            [
                s.Top - Top,
                (s.Top + s.ActualHeight) - (Top + ActualHeight),
                (s.Top + s.ActualHeight + gap) - Top,
                (s.Top - gap) - (Top + ActualHeight),
            ];
            foreach (var dy in yCandidates)
            {
                if (Math.Abs(dy) < minDy) { minDy = Math.Abs(dy); bestDy = dy; }
            }
        }

        if (bestDx.HasValue) Left += bestDx.Value;
        if (bestDy.HasValue) Top += bestDy.Value;
    }

    void KeepInsideScreen()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var center = new System.Drawing.Point(
            (int)Math.Round((Left + ActualWidth / 2) * dpi.DpiScaleX),
            (int)Math.Round((Top + ActualHeight / 2) * dpi.DpiScaleY));
        var wa = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;

        var minLeft = wa.Left / dpi.DpiScaleX;
        var minTop = wa.Top / dpi.DpiScaleY;
        var maxLeft = Math.Max(minLeft, wa.Right / dpi.DpiScaleX - ActualWidth);
        var maxTop = Math.Max(minTop, wa.Bottom / dpi.DpiScaleY - ActualHeight);

        Left = Math.Clamp(Left, minLeft, maxLeft);
        Top = Math.Clamp(Top, minTop, maxTop);
    }

    public void ApplyLock()
    {
        var locked = Settings.Current.Locked;
        ResizeMode = locked ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
        dragHandle.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        header.Cursor = locked ? Cursors.Arrow : Cursors.SizeAll;
        frame.SetResourceReference(Border.BorderBrushProperty, locked ? "PanelBorder" : "Accent");
    }

    public void ApplyBackdrop(bool force = true)
    {
        var w = (int)Math.Round(ActualWidth);
        var h = (int)Math.Round(ActualHeight);
        var theme = Settings.Current.ThemeName;
        if (!force && w == lastBackdropW && h == lastBackdropH && theme == lastBackdropTheme) return;
        lastBackdropW = w;
        lastBackdropH = h;
        lastBackdropTheme = theme;
        NativeBackdrop.Apply(this);
    }

    public void Remember()
    {
        if (ActualWidth == 0) return; // never shown: keep the saved placement
        Settings.Current.Widgets[Key] = new Placement(Left, Top, ActualWidth, ActualHeight);
        Settings.Current.Save();
    }
}

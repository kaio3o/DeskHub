using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskHub;

// 桌面層的位置、鎖定與邊緣吸附。
public partial class MainWindow
{
    #region 位置與鎖定

    static bool OnScreen(Placement p) =>
        p.Left > SystemParameters.VirtualScreenLeft - p.Width + 80
        && p.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
        && p.Top >= SystemParameters.VirtualScreenTop
        && p.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;

    void Place(Placement p)
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(p.Width, area.Width);
        Height = Math.Min(p.Height, area.Height);
        Left = p.Left;
        Top = Math.Min(p.Top, Math.Max(area.Top, area.Bottom - 60));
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
        Left = Math.Clamp(Left, minLeft, Math.Max(minLeft, wa.Right / dpi.DpiScaleX - ActualWidth));
        Top = Math.Clamp(Top, minTop, Math.Max(minTop, wa.Bottom / dpi.DpiScaleY - ActualHeight));
    }

    public void RestoreForCurrentTopology()
    {
        Place(Settings.Current.GetWidgetPlacement("main") is { } saved && OnScreen(saved) ? saved : Fallback);
        KeepInsideScreen();
    }

    public void ResetPlacement()
    {
        Settings.Current.ClearCurrentPlacements();
        Place(Fallback);
        Settings.Current.Save();
    }

    public void Remember()
    {
        if (ActualWidth == 0) return; // never shown: keep the saved placement
        Settings.Current.SetWidgetPlacement("main", new Placement(Left, Top, ActualWidth, ActualHeight));
        Settings.Current.Save();
    }

    public void ApplyTheme()
    {
        var spec = ThemeManager.Current;
        LeftPanelBorder.BorderThickness = spec.IsTransparentHud ? new Thickness(0) : new Thickness(0, 0, 1, 0);
        ApplyLock();
        Board.Children.Clear();
        BuildColumns();
        Render();
        RenderNotes();
        ShowHint(null);
    }

    public void ApplyLock()
    {
        var locked = Settings.Current.Locked;
        ResizeMode = locked ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
        Root.BorderBrush = Res(locked ? "PanelBorder" : "Accent");
        Root.BorderThickness = !locked
            ? new Thickness(1.5)
            : (Thickness)Application.Current.Resources["PanelBorderThickness"];
        Dispatcher.BeginInvoke(ClipRootContent, DispatcherPriority.Loaded); // after the theme's corner radius has applied
    }

    // ClipToBounds only clips square, so the left pane's background would poke out of rounded corners.
    void ClipRootContent()
    {
        if (Root.Child is not FrameworkElement content || content.ActualWidth == 0) return;
        var r = Math.Max(0, Root.CornerRadius.TopLeft - Root.BorderThickness.Left);
        content.Clip = new RectangleGeometry(new Rect(0, 0, content.ActualWidth, content.ActualHeight), r, r);
    }

    // Empty space and plain text reach here; controls and cards handle their own presses.
    void RootMouseDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.ClearFocus();
        if (Settings.Current.Locked || e.ButtonState != MouseButtonState.Pressed) return;
        DragMove();
        KeepInsideScreen();
        Remember();
    }

    void RootMenuOpened(object sender, RoutedEventArgs e) =>
        LockItem.Header = Settings.Current.Locked ? "解鎖位置（可拖曳與縮放）" : "鎖定位置";

    void LockClick(object sender, RoutedEventArgs e)
    {
        Settings.Current.Locked = !Settings.Current.Locked;
        if (Settings.Current.Locked) Remember();
        Settings.Current.Save();
        ApplyLock();
    }

    void ResetPlacementClick(object sender, RoutedEventArgs e) => ResetPlacement();

    // 對齊到：corners, edge centres and the middle of the current screen, 16 px in from the edge.
    void AlignClick(object sender, RoutedEventArgs e)
    {
        var parts = ((string)((MenuItem)sender).Tag).Split(',').Select(int.Parse).ToArray();
        var dpi = VisualTreeHelper.GetDpi(this);
        var center = new System.Drawing.Point(
            (int)Math.Round((Left + ActualWidth / 2) * dpi.DpiScaleX),
            (int)Math.Round((Top + ActualHeight / 2) * dpi.DpiScaleY));
        var wa = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;
        double l = wa.Left / dpi.DpiScaleX, t = wa.Top / dpi.DpiScaleY, r = wa.Right / dpi.DpiScaleX, b = wa.Bottom / dpi.DpiScaleY;
        const double Gap = 16;
        Left = parts[0] < 0 ? l + Gap : parts[0] > 0 ? r - ActualWidth - Gap : (l + r - ActualWidth) / 2;
        Top = parts[1] < 0 ? t + Gap : parts[1] > 0 ? b - ActualHeight - Gap : (t + b - ActualHeight) / 2;
        Remember();
    }

    const int WM_SIZING = 0x0214, WM_MOVING = 0x0216, WM_EXITSIZEMOVE = 0x0232;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    // While dragging or resizing, edges within reach snap to the screen edge, a 16 px margin, or the centre line.
    IntPtr SnapHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_EXITSIZEMOVE) { ShowHint(null); return IntPtr.Zero; }
        if (msg is not (WM_MOVING or WM_SIZING)) return IntPtr.Zero;

        var r = Marshal.PtrToStructure<RECT>(lParam);
        var wa = System.Windows.Forms.Screen.FromRectangle(System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)).WorkingArea;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int reach = (int)(14 * scale), gap = (int)(16 * scale);
        string? sx = null, sy = null;

        if (msg == WM_MOVING)
        {
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            r.Left = Snap(r.Left, [(wa.Left, "左緣"), (wa.Left + gap, "左側留白"), (wa.Right - w, "右緣"), (wa.Right - w - gap, "右側留白"), ((wa.Left + wa.Right - w) / 2, "水平置中")], reach, ref sx);
            r.Top = Snap(r.Top, [(wa.Top, "上緣"), (wa.Top + gap, "上方留白"), (wa.Bottom - h, "下緣"), (wa.Bottom - h - gap, "下方留白"), ((wa.Top + wa.Bottom - h) / 2, "垂直置中")], reach, ref sy);
            r.Right = r.Left + w;
            r.Bottom = r.Top + h;
        }
        else
        {
            var edge = wParam.ToInt32(); // 1 left, 2 right, 3 top, 4 top-left, 5 top-right, 6 bottom, 7 bottom-left, 8 bottom-right
            if (edge is 1 or 4 or 7) r.Left = Snap(r.Left, [(wa.Left, "左緣"), (wa.Left + gap, "左側留白")], reach, ref sx);
            if (edge is 2 or 5 or 8) r.Right = Snap(r.Right, [(wa.Right, "右緣"), (wa.Right - gap, "右側留白")], reach, ref sx);
            if (edge is 3 or 4 or 5) r.Top = Snap(r.Top, [(wa.Top, "上緣"), (wa.Top + gap, "上方留白")], reach, ref sy);
            if (edge is 6 or 7 or 8) r.Bottom = Snap(r.Bottom, [(wa.Bottom, "下緣"), (wa.Bottom - gap, "下方留白")], reach, ref sy);
        }
        Marshal.StructureToPtr(r, lParam, false);

        var aligned = string.Join("、", new[] { sx, sy }.Where(x => x != null));
        HintText.Text = aligned.Length > 0 ? $"已對齊：{aligned}" : "拖曳時靠近螢幕邊緣或中線會自動對齊";
        HintText.Foreground = Res(aligned.Length > 0 ? "Accent" : "Faint");
        handled = true;
        return 1;
    }

    static int Snap(int value, (int At, string Name)[] targets, int reach, ref string? name)
    {
        var best = targets.MinBy(t => Math.Abs(t.At - value));
        if (Math.Abs(best.At - value) > reach) return value;
        name = best.Name;
        return best.At;
    }
    void SettingsClick(object sender, RoutedEventArgs e) => SettingsWindow.Open();
    void OpenWorkspaceClick(object sender, RoutedEventArgs e) => WorkspaceWindow.Open();
    void QuitClick(object sender, RoutedEventArgs e) => ((App)Application.Current).Quit();

    #endregion
}

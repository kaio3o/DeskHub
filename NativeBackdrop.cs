using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeskHub;

static class NativeBackdrop
{
    const int DwmUseImmersiveDarkMode = 20;
    const uint DwmBbEnable = 0x00000001;
    const uint DwmBbBlurRegion = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    struct DwmBlurBehind
    {
        public uint dwFlags;
        public bool fEnable;
        public IntPtr hRgnBlur;
        public bool fTransitionOnMaximized;
    }

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    [DllImport("dwmapi.dll")]
    static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DwmBlurBehind blurBehind);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void Apply(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var isGlass = Settings.Current.ThemeName == Theme.Light;
        if (!isGlass)
        {
            var disable = new DwmBlurBehind { dwFlags = DwmBbEnable, fEnable = false };
            DwmEnableBlurBehindWindow(hwnd, ref disable);
            return;
        }

        if (window.ActualWidth <= 0 || window.ActualHeight <= 0) return;

        var dpi = VisualTreeHelper.GetDpi(window);
        var w = (int)Math.Round(window.ActualWidth * dpi.DpiScaleX);
        var h = (int)Math.Round(window.ActualHeight * dpi.DpiScaleY);
        var r = (int)Math.Round(20 * 2 * dpi.DpiScaleX);
        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r, r);
        try
        {
            // DwmEnableBlurBehindWindow clips the blur strictly to hRgnBlur so corners never leak.
            var bb = new DwmBlurBehind
            {
                dwFlags = DwmBbEnable | DwmBbBlurRegion,
                fEnable = true,
                hRgnBlur = rgn,
            };
            DwmEnableBlurBehindWindow(hwnd, ref bb);
        }
        finally
        {
            DeleteObject(rgn);
        }
    }

    // Syncs the native title bar dark/light mode for SettingsWindow and AddDialog.
    public static void ApplyTitleBarTheme(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = Settings.Current.LightTheme ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }
}

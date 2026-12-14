using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskHub;

// Keeps a window on the desktop: under every other window, still clickable, still there after Win+D.
static class DesktopLayer
{
    const int GWLP_HWNDPARENT = -8, WM_WINDOWPOSCHANGING = 0x46;
    const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    static readonly IntPtr HWND_BOTTOM = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? title);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    // Returns unused working-set pages back to Windows when idle.
    public static void TrimWorkingSet()
    {
        try { SetProcessWorkingSetSizeEx(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1), 0); }
        catch { }
    }

    public static void Attach(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        // Owned by the desktop window, so "show desktop" keeps it. (64-bit only, as is this app.)
        SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, FindWindow("Progman", null));
        HwndSource.FromHwnd(hwnd).AddHook(Hook);
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            pos.hwndInsertAfter = HWND_BOTTOM;
            pos.flags = (pos.flags & ~SWP_NOZORDER) | SWP_NOOWNERZORDER;
            Marshal.StructureToPtr(pos, lParam, false);
        }
        return IntPtr.Zero;
    }
}

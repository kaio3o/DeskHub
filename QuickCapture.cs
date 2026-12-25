using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DeskHub;

// 全域快速記錄：在任何程式按熱鍵，跳出和桌面層相同的輸入列。
sealed class QuickCapture : Window
{
    public static readonly string[] Hotkeys = ["Win+Alt+Space", "Ctrl+Shift+Space", "Win+Alt+N", "Ctrl+Alt+A", ""]; // 空字串是不使用

    const int WM_HOTKEY = 0x312, HotkeyId = 1;
    const uint MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

    static HwndSource? source;
    static QuickCapture? instance;

    // 換掉目前的熱鍵；false 代表被其他程式占用或寫法不對，這時沒有熱鍵可用。
    public static bool Register(string hotkey)
    {
        if (source == null)
        {
            source = new HwndSource(new HwndSourceParameters("DeskHubHotkey") { ParentWindow = -3 }); // HWND_MESSAGE：只收訊息、沒有畫面
            source.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
            {
                if (msg == WM_HOTKEY) { handled = true; Toggle(); }
                return IntPtr.Zero;
            });
        }
        UnregisterHotKey(source.Handle, HotkeyId);
        if (hotkey.Length == 0) return true;
        return TryParse(hotkey, out var modifiers, out var key) && RegisterHotKey(source.Handle, HotkeyId, modifiers | MOD_NOREPEAT, key);
    }

    internal static bool TryParse(string hotkey, out uint modifiers, out uint key)
    {
        (modifiers, key) = (0, 0);
        var parts = hotkey.Split('+');
        foreach (var part in parts[..^1])
        {
            var bit = part switch { "Alt" => 1u, "Ctrl" => 2u, "Shift" => 4u, "Win" => 8u, _ => 0u };
            if (bit == 0) return false;
            modifiers |= bit;
        }
        key = parts[^1] switch { "Space" => 0x20u, [var c] when char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) => c, _ => 0u };
        return modifiers != 0 && key != 0;
    }

    public static void Toggle()
    {
        if (instance is { IsVisible: true }) { instance.Dismiss(); return; }
        (instance ??= new QuickCapture()).Popup();
    }

    readonly QuickInput input = new();
    readonly TextBlock hint = new() { FontSize = 12.5, Margin = new Thickness(6, 8, 6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    readonly DispatcherTimer closing = new() { Interval = TimeSpan.FromMilliseconds(1100) };
    IntPtr previous;

    QuickCapture()
    {
        Title = "快速記錄";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 780;
        SizeToContent = SizeToContent.Height;
        FontSize = 13;
        UseLayoutRounding = true;
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        SetResourceReference(ForegroundProperty, "Text");
        var card = new Border
        {
            Margin = new Thickness(16),
            Padding = new Thickness(14),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black },
            Child = new StackPanel { Children = { input, hint } },
        };
        card.SetResourceReference(Border.BackgroundProperty, "DialogPanel");
        card.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        card.SetResourceReference(Border.CornerRadiusProperty, "CardCornerRadius");
        Content = card;

        input.Escaped += Dismiss;
        input.Message += (text, error) =>
        {
            // 新增行程要等 Google 回應，這段時間視窗可能已經收起來了
            if (!IsVisible)
            {
                if (error) Toast.Post("快速記錄", "沒有新增", text, Palette.Res("Error"));
                return;
            }
            ShowHint(text, error ? "Error" : "Accent");
            if (!error) closing.Start(); // 讓人看到結果再收；接著打字就留著
        };
        input.InputBox.TextChanged += (_, _) => { if (input.InputBox.Text.Length > 0) closing.Stop(); };
        closing.Tick += (_, _) => Dismiss();
        Deactivated += (_, _) => { if (OwnedWindows.Count == 0) { closing.Stop(); Hide(); } }; // 點到別處就收起來，打到一半的字會留著
    }

    void ShowHint(string text, string color)
    {
        hint.Text = text;
        hint.SetResourceReference(TextBlock.ForegroundProperty, color);
    }

    void Popup()
    {
        previous = GetForegroundWindow();
        ShowHint("! 截止日與時間　# 類型　@ 日曆行程　~ 重複　·　Enter 新增　Esc 關閉", "Subtle");
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow ?? this);
        Left = screen.Left / dpi.DpiScaleX + (screen.Width / dpi.DpiScaleX - Width) / 2;
        Top = (screen.Top + screen.Height * 0.28) / dpi.DpiScaleY;
        Show();
        input.FocusBox();
    }

    void Dismiss()
    {
        closing.Stop();
        // 不先還給原本的程式，Windows 會改為啟用 DeskHub 的其他視窗
        if (IsActive && previous != IntPtr.Zero) SetForegroundWindow(previous);
        Hide();
    }
}

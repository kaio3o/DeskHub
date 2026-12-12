using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DeskHub;

static class Theme
{
    public const string Light = "明亮";
    public const string Minimal = "極簡";
    public const string Cute = "可愛";
    public const string Pixel = "像素";
    public static readonly string[] Names = [Light, Minimal, Cute, Pixel];

    // Swaps the brushes, shapes, fonts, and effects every widget refers to with DynamicResource.
    public static void Apply()
    {
        var name = Names.Contains(Settings.Current.ThemeName) ? Settings.Current.ThemeName : Light;
        Settings.Current.ThemeName = name;
        Settings.Current.LightTheme = true;

        var opacity = Math.Clamp(Settings.Current.Opacity, 0.4, 1.0);
        var alpha = (byte)(opacity * 255);
        var glassStartAlpha = (byte)Math.Clamp(opacity * 176, 76, 240);
        var glassEndAlpha = (byte)Math.Clamp(opacity * 108, 46, 200);

        // 主面板背景
        Brush panel = name switch
        {
            Minimal => new SolidColorBrush(Color.FromArgb(alpha, 0xF4, 0xEF, 0xE6)), // #F4EFE6 極簡米黃紙張
            Cute => new SolidColorBrush(Color.FromArgb(alpha, 0xFF, 0xF9, 0xF0)),    // #FFF9F0 奶油暖底
            Pixel => new SolidColorBrush(Color.FromArgb(alpha, 0xED, 0xE4, 0xD3)),   // #EDE4D3 復古像素紙底
            _ => new LinearGradientBrush(                                             // 明亮暖白通透玻璃
                Color.FromArgb(glassStartAlpha, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(glassEndAlpha, 0xFF, 0xFF, 0xFF),
                new Point(0, 0), new Point(1, 1)),
        };

        // 彈窗表面色彩（SettingsWindow / AddDialog）
        Color dialogPanel = name switch
        {
            Minimal => Color.FromRgb(0xF4, 0xEF, 0xE6),
            Cute => Color.FromRgb(0xFF, 0xF9, 0xF0),
            Pixel => Color.FromRgb(0xED, 0xE4, 0xD3),
            _ => Color.FromRgb(0xFD, 0xF9, 0xF5),
        };
        Color dialogCard = name switch
        {
            Minimal => Color.FromRgb(0xFA, 0xF6, 0xEE),
            Cute => Color.FromRgb(0xFF, 0xFF, 0xFF),
            Pixel => Color.FromRgb(0xFF, 0xFD, 0xF5),
            _ => Color.FromRgb(0xFF, 0xFF, 0xFF),
        };

        Set("Panel", panel);
        Set("DialogPanel", dialogPanel);
        Set("DialogCard", dialogCard);

        // 各風格專屬幾何形狀：圓角、邊框粗細、字型與立體陰影（支援 CornerOverride 與 FontScale）
        var cornerStyle = Settings.Current.CornerOverride switch
        {
            "直角" => Pixel,
            "微圓" => Minimal,
            "圓潤" => Cute,
            _ => name,
        };
        var res = Application.Current.Resources;
        res["PanelCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),
            Minimal => new CornerRadius(4),
            Cute => new CornerRadius(26),
            _ => new CornerRadius(20),
        };
        res["PanelBorderThickness"] = name switch
        {
            Pixel => new Thickness(2),
            Cute => new Thickness(2),
            Minimal => new Thickness(1),
            _ => new Thickness(1.5),
        };
        res["CardCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),
            Minimal => new CornerRadius(4),
            Cute => new CornerRadius(18),
            _ => new CornerRadius(14),
        };
        res["CardBorderThickness"] = name switch
        {
            Pixel => new Thickness(2),
            Cute => new Thickness(1.5),
            Minimal => new Thickness(1),
            _ => new Thickness(1),
        };
        res["ControlCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),
            Minimal => new CornerRadius(4),
            Cute => new CornerRadius(14),
            _ => new CornerRadius(10),
        };
        res["ControlBorderThickness"] = name switch
        {
            Pixel => new Thickness(2),
            Cute => new Thickness(1.5),
            Minimal => new Thickness(1),
            _ => new Thickness(1),
        };
        res["PillCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),
            Minimal => new CornerRadius(4),
            Cute => new CornerRadius(16),
            _ => new CornerRadius(15),
        };
        res["SubPillCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),
            Minimal => new CornerRadius(3),
            Cute => new CornerRadius(13),
            _ => new CornerRadius(12),
        };
        res["CheckCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),  // 8-bit 方框
            Minimal => new CornerRadius(2), // 極簡微方框
            Cute => new CornerRadius(9),    // 可愛圓形框
            _ => new CornerRadius(5),
        };
        res["ProgressCornerRadius"] = cornerStyle switch
        {
            Pixel => new CornerRadius(0),
            Minimal => new CornerRadius(1),
            Cute => new CornerRadius(5),
            _ => new CornerRadius(4),
        };
        res["AppFontFamily"] = name switch
        {
            Pixel => new FontFamily("Consolas, Microsoft JhengHei UI"),
            _ => new FontFamily("Segoe UI, Microsoft JhengHei UI"),
        };
        res["AppFontSize"] = Math.Round(13.0 * Math.Clamp(Settings.Current.FontScale, 0.85, 1.4), 1);

        // 陰影：像素風硬邊右下黑影 (2px 2px 0 #2A211B)、可愛風貼紙底邊影 (0 3px 0 #F3E5D8)
        Effect? cardShadow = null;
        if (name == Pixel)
        {
            var eff = new DropShadowEffect
            {
                Color = Color.FromRgb(0x2A, 0x21, 0x1B),
                Direction = 315,
                ShadowDepth = 3,
                BlurRadius = 0,
                Opacity = 1,
            };
            eff.Freeze();
            cardShadow = eff;
        }
        else if (name == Cute)
        {
            var eff = new DropShadowEffect
            {
                Color = Color.FromRgb(0xF3, 0xE5, 0xD8),
                Direction = 270,
                ShadowDepth = 4,
                BlurRadius = 0,
                Opacity = 1,
            };
            eff.Freeze();
            cardShadow = eff;
        }
        res["CardShadow"] = cardShadow;

        Set("PanelBorder", name switch
        {
            Minimal => Color.FromRgb(0xE2, 0xD9, 0xC8), // hairline
            Cute => Color.FromRgb(0xFD, 0xBA, 0x74),    // 暖橘邊框
            Pixel => Color.FromRgb(0x2A, 0x21, 0x1B),   // px-ink 像素黑框
            _ => Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF),
        });

        Set("OutlineVariant", name switch
        {
            Minimal => Color.FromRgb(0xE2, 0xD9, 0xC8),
            Cute => Color.FromRgb(0xFE, 0xD7, 0xAA),
            Pixel => Color.FromRgb(0x2A, 0x21, 0x1B),
            _ => Color.FromArgb(0x80, 0xDD, 0xC0, 0xB6),
        });

        Set("Text", name switch
        {
            Minimal => Color.FromRgb(0x2C, 0x28, 0x25), // #2C2825
            Cute => Color.FromRgb(0x4A, 0x37, 0x28),    // #4A3728 可可色
            Pixel => Color.FromRgb(0x2A, 0x21, 0x1B),   // #2A211B 像素墨黑
            _ => Color.FromRgb(0x1C, 0x1C, 0x19),
        });

        Set("Subtle", name switch
        {
            Minimal => Color.FromRgb(0x6E, 0x66, 0x5E),
            Cute => Color.FromRgb(0x8A, 0x70, 0x60),
            Pixel => Color.FromRgb(0x6B, 0x5D, 0x52),
            _ => Color.FromRgb(0x57, 0x42, 0x3B),
        });

        // 卡片表面
        Brush cardBrush = name switch
        {
            Minimal => new SolidColorBrush(Color.FromRgb(0xFA, 0xF6, 0xEE)),
            Cute => new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
            Pixel => new SolidColorBrush(Color.FromRgb(0xFF, 0xFD, 0xF5)),
            _ => new LinearGradientBrush(
                Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x5C, 0xFF, 0xFF, 0xFF),
                new Point(0, 0), new Point(1, 1)),
        };
        Set("CardBrush", cardBrush);

        Set("CardBorder", name switch
        {
            Minimal => Color.FromRgb(0xE2, 0xD9, 0xC8),
            Cute => Color.FromRgb(0xFE, 0xD7, 0xAA),
            Pixel => Color.FromRgb(0x2A, 0x21, 0x1B),
            _ => Color.FromArgb(0xD2, 0xFF, 0xFF, 0xFF),
        });

        Set("CardHover", name switch
        {
            Minimal => Color.FromRgb(0xEF, 0xE9, 0xDD),
            Cute => Color.FromRgb(0xFF, 0xED, 0xD5),
            Pixel => Color.FromRgb(0xFD, 0xF0, 0xC4), // px-gold-soft
            _ => Color.FromArgb(0xDA, 0xFF, 0xFF, 0xFF),
        });

        Set("ColumnBrush", name switch
        {
            Minimal => Color.FromRgb(0xEF, 0xE9, 0xDD),
            Cute => Color.FromArgb(0x88, 0xFF, 0xED, 0xD5),
            Pixel => Color.FromRgb(0xF4, 0xEC, 0xDC),
            _ => Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF),
        });

        Set("ColumnBorder", name switch
        {
            Minimal => Color.FromRgb(0xE2, 0xD9, 0xC8),
            Cute => Color.FromRgb(0xFD, 0xBA, 0x74),
            Pixel => Color.FromRgb(0x2A, 0x21, 0x1B),
            _ => Color.FromArgb(0xBF, 0xFF, 0xFF, 0xFF),
        });

        Set("PillContainer", name switch
        {
            Minimal => Color.FromRgb(0xEF, 0xE9, 0xDD),
            Cute => Color.FromRgb(0xFF, 0xF9, 0xF0),
            Pixel => Color.FromRgb(0xF4, 0xEC, 0xDC),
            _ => Color.FromArgb(0xBF, 0xF1, 0xED, 0xE9),
        });

        Set("SurfaceLowest", name switch
        {
            Minimal => Color.FromRgb(0xFA, 0xF6, 0xEE),
            Cute => Color.FromRgb(0xFF, 0xFF, 0xFF),
            Pixel => Color.FromRgb(0xFF, 0xFD, 0xF5),
            _ => Color.FromRgb(0xFF, 0xFF, 0xFF),
        });

        Set("InputBg", name switch
        {
            Minimal => Color.FromRgb(0xEF, 0xE9, 0xDD),
            Cute => Color.FromRgb(0xFF, 0xFF, 0xFF),
            Pixel => Color.FromRgb(0xFF, 0xFD, 0xF5),
            _ => Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF),
        });

        Set("Accent", name switch
        {
            Minimal => Color.FromRgb(0xB8, 0x43, 0x2E), // #B8432E 極簡朱紅
            Cute => Color.FromRgb(0xEA, 0x58, 0x0C),    // #EA580C 橘子主色
            Pixel => Color.FromRgb(0xE8, 0x6A, 0x17),   // #E86A17 像素橘
            _ => Color.FromRgb(0x9D, 0x3E, 0x11),
        });

        Set("AccentSoft", name switch
        {
            Minimal => Color.FromRgb(0xF5, 0xE4, 0xDE),
            Cute => Color.FromRgb(0xFF, 0xED, 0xD5),
            Pixel => Color.FromRgb(0xFF, 0xE5, 0xD0),
            _ => Color.FromArgb(0xCC, 0xFB, 0xDC, 0xD1),
        });

        Set("AccentText", Colors.White);

        Set("Tertiary", name switch
        {
            Minimal => Color.FromRgb(0x2C, 0x28, 0x25), // 極簡墨色
            Cute => Color.FromRgb(0x0E, 0xA5, 0xE9),    // #0EA5E9 天空藍
            Pixel => Color.FromRgb(0x2E, 0x86, 0xAB),   // #2E86AB 像素藍
            _ => Color.FromRgb(0x00, 0x64, 0x7E),
        });

        Set("TertiarySoft", name switch
        {
            Minimal => Color.FromRgb(0xEF, 0xE9, 0xDD),
            Cute => Color.FromRgb(0xE0, 0xF2, 0xFE),
            Pixel => Color.FromRgb(0xD8, 0xEE, 0xF7),
            _ => Color.FromArgb(0x24, 0x00, 0x64, 0x7E),
        });

        Set("Success", name switch
        {
            Cute => Color.FromRgb(0x10, 0xB9, 0x81),
            Pixel => Color.FromRgb(0x2E, 0x8B, 0x57),
            _ => Color.FromRgb(0x1E, 0x6F, 0x4E),
        });

        Set("Warning", name switch
        {
            Cute => Color.FromRgb(0xF5, 0x9E, 0x0B),
            Pixel => Color.FromRgb(0xD9, 0x9B, 0x16),
            _ => Color.FromRgb(0x9A, 0x5B, 0x00),
        });

        Set("Error", name switch
        {
            Minimal => Color.FromRgb(0xB8, 0x43, 0x2E),
            Cute => Color.FromRgb(0xE1, 0x1D, 0x48),
            Pixel => Color.FromRgb(0xC0, 0x39, 0x2B),
            _ => Color.FromRgb(0xBA, 0x1A, 0x1A),
        });

        Set("ErrorSoft", name switch
        {
            Minimal => Color.FromRgb(0xF5, 0xE4, 0xDE),
            Cute => Color.FromRgb(0xFF, 0xE4, 0xE6),
            Pixel => Color.FromRgb(0xFA, 0xDB, 0xD8),
            _ => Color.FromRgb(0xFF, 0xDA, 0xD6),
        });
    }

    static void Set(string key, Color color) => Application.Current.Resources[key] = new SolidColorBrush(color);
    static void Set(string key, Brush brush) => Application.Current.Resources[key] = brush;
}

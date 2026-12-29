using System.Windows;
using System.Windows.Controls;

namespace DeskHub;

// 給人看的快捷鍵清單，設定和白板的說明都讀這一份；改按鍵時記得一起改。
static class Shortcuts
{
    public const string Board = "白板";

    public static readonly (string Where, (string Keys, string What)[] Items)[] All =
    [
        ("工作站", [("Ctrl+1～6", "切換頁面，順序同側邊欄"), ("Ctrl+K", "搜尋任務、隨手記和白板")]),
        (Board, [
            ("Ctrl+A", "全選"), ("Shift／Ctrl+點擊", "加選或取消選取"), ("空白處拖曳", "框選"), ("Esc", "取消選取"),
            ("Ctrl+C／X／V", "複製、剪下、貼上"), ("Ctrl+D", "建立副本"), ("Ctrl+拖曳", "拖出一份副本"), ("Delete", "刪除"),
            ("Ctrl+G", "成組，加 Shift 解散群組"), ("Ctrl+B", "收進新的子白板"), ("拖到任務卡片上", "收進它的子白板"),
            ("Ctrl+Z／Ctrl+Y", "復原、重做"), ("方向鍵", "微調位置，加 Shift 移動更多"), ("F2", "編輯節點"),
            ("Alt+A／H／D", "靠左、水平置中、靠右"), ("Alt+W／V／S", "靠上、垂直置中、靠下"), ("Alt+Shift+H／V", "水平、垂直均分間距"),
            ("Ctrl+9", "顯示整塊白板"), ("Ctrl+0", "回到原點與 100%"), ("Ctrl++／−", "放大、縮小"), ("滾輪", "縮放"), ("Space 或中鍵拖曳", "移動畫布"),
        ]),
        ("白板大綱", [("Tab", "縮排，加 Shift 往外退"), ("Enter", "接下一個項目；空的項目會往外退一層"), ("->", "列出可以連的名稱"), ("雙擊節點", "跳到大綱的那一行"), ("Esc", "回到畫布")]),
        ("隨手記", [("Ctrl+V", "在牆面貼上文字、網址、圖片或檔案"), ("Esc", "結束編輯")]),
        ("輸入列與搜尋", [("Enter", "送出或開啟"), ("↑／↓", "選擇建議或結果"), ("Tab", "套用輸入列的建議"), ("Esc", "關閉或清空")]),
    ];

    public static UIElement List(params string[] only)
    {
        var panel = new StackPanel();
        foreach (var (where, items) in All.Where(g => only.Length == 0 || only.Contains(g.Where)))
        {
            if (only.Length != 1) panel.Children.Add(Text(where, "Subtle", new Thickness(0, 12, 0, 4)));
            foreach (var (keys, what) in items)
            {
                var row = new DockPanel { MinHeight = 27 };
                var key = Text(keys, "Accent", default);
                key.Width = 150;
                row.Children.Add(key);
                row.Children.Add(Text(what, "Text", default));
                panel.Children.Add(row);
            }
        }
        return panel;
    }

    static TextBlock Text(string text, string color, Thickness margin)
    {
        var block = new TextBlock { Text = text, Margin = margin, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontWeight = color == "Text" ? FontWeights.Normal : FontWeights.SemiBold };
        block.SetResourceReference(TextBlock.ForegroundProperty, color);
        return block;
    }
}

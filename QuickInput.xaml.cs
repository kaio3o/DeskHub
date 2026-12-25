using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskHub;

// 快速輸入列：桌面層和全域快速記錄共用，送出後內容已經存好。
public partial class QuickInput : UserControl
{
    internal event Action<QuickEntry>? Added;
    internal event Action<string, bool>? Message; // 文字、是不是錯誤
    internal event Action? Escaped;               // 沒有人接時，Esc 清空輸入

    public QuickInput()
    {
        InitializeComponent();
        InputBox.Loaded += (_, _) =>
        {
            if (InputBox.Template.FindName("PART_ContentHost", InputBox) is ScrollViewer host)
                host.ScrollChanged += (_, _) => InputMirrorShift.X = -host.HorizontalOffset;
        };
        DataObject.AddPastingHandler(InputBox, InputPasting);
    }

    List<(string Token, string Label, string Hint)> suggestions = [];
    int suggestIndex;
    int suggestStart, suggestEnd;
    string suggestWord = "";

    void InputChanged(object sender, TextChangedEventArgs e)
    {
        RenderMirror();
        RenderChips();
        UpdateSuggestions();
    }

    void InputCaretMoved(object sender, RoutedEventArgs e) => UpdateSuggestions();

    void InputLostFocus(object sender, KeyboardFocusChangedEventArgs e) => SuggestPopup.IsOpen = false;

    // The word at the caret starting with ! # @ opens a list of what can follow it.
    void UpdateSuggestions()
    {
        var text = InputBox.Text;
        var caret = Math.Min(InputBox.CaretIndex, text.Length);
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        var end = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var word = text[start..caret];

        suggestions = InputBox.IsKeyboardFocused && word.Length > 0 && QuickEntry.Marks.Contains(word[0])
            ? QuickEntry.Suggest(word, DateTime.Now)
            : [];
        if (suggestions.Count == 0)
        {
            SuggestPopup.IsOpen = false;
            return;
        }
        if (word != suggestWord) suggestIndex = 0;
        (suggestWord, suggestStart, suggestEnd) = (word, start, end);
        suggestIndex = Math.Clamp(suggestIndex, 0, suggestions.Count - 1);
        RenderSuggestions();
        SuggestPopup.IsOpen = true;
    }

    void RenderSuggestions()
    {
        SuggestList.Children.Clear();
        for (var i = 0; i < suggestions.Count; i++)
        {
            var index = i;
            var (_, label, hint) = suggestions[i];
            var row = new DockPanel();
            var hintText = new TextBlock { Text = hint, FontSize = 12, Foreground = Palette.Res("Faint"), Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(hintText, Dock.Right);
            row.Children.Add(hintText);
            row.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = i == suggestIndex ? Palette.Res("Accent") : Palette.Res("Text") });
            var item = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Background = i == suggestIndex ? Palette.Res("CardHover") : Brushes.Transparent,
                Cursor = Cursors.Hand,
            };
            item.MouseEnter += (_, _) => { if (suggestIndex != index) { suggestIndex = index; RenderSuggestions(); } };
            item.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; ApplySuggestion(index); };
            SuggestList.Children.Add(item);
        }
    }

    void ApplySuggestion(int index)
    {
        var token = suggestions[index].Token;
        SuggestPopup.IsOpen = false;
        if (token == "") // 選擇日期…
        {
            DuePickClick(this, new RoutedEventArgs());
            return;
        }
        var text = InputBox.Text;
        var before = text[..suggestStart] + token + " ";
        InputBox.Text = before + text[suggestEnd..].TrimStart();
        InputBox.Focus();
        InputBox.CaretIndex = before.Length;
    }

    // Same colours as the chips: recognised tokens get a background, ones still being typed only a colour.
    void RenderMirror()
    {
        InputMirror.Inlines.Clear();
        foreach (var part in System.Text.RegularExpressions.Regex.Split(InputBox.Text, @"(\s+)"))
        {
            if (part.Length == 0) continue;
            var run = new Run(part);
            if (QuickEntry.Marks.Contains(part[0]))
            {
                if (QuickEntry.Parse(part).Title.Length > 0) run.Foreground = Palette.Res("Accent");
                else
                {
                    var (bg, fg) = part[0] switch
                    {
                        '!' or '！' => ("Yellow", "YellowText"),
                        '@' or '＠' => ("Blue", "YellowText"),
                        _ => ("PurpleSoft", "PurpleText"),
                    };
                    run.Background = Palette.Res(bg);
                    run.Foreground = Palette.Res(fg);
                }
            }
            InputMirror.Inlines.Add(run);
        }
    }

    void RenderChips()
    {
        Chips.Children.Clear();
        if (InputBox.Text.Trim().Length == 0) return;
        var entry = QuickEntry.Parse(InputBox.Text);
        if (entry.Note)
        {
            Chips.Children.Add(Chip("#隨手記", "PurpleSoft", "PurpleText", "Purple"));
            return;
        }
        if (entry.IsEvent)
        {
            var day = entry.EventStart!.Value.Date == DateTime.Today ? "" : $"{entry.EventStart:M/d} ";
            Chips.Children.Add(Chip($"@ {day}{entry.EventStart:HH:mm}-{entry.EventEnd:HH:mm}", "Blue", "YellowText"));
            return;
        }
        if (entry.Due is DateTime due) Chips.Children.Add(Chip(entry.DueTime == null ? $"{due:M月d日}截止" : $"{due:M月d日} {TodoTask.Clock(entry.DueTime)} 截止", "Yellow", "YellowText"));
        if (entry.Repeat.Length > 0) Chips.Children.Add(Chip($"↻ {Repeats.Name(entry.Repeat)} {(entry.Due == null ? TodoTask.Clock(entry.DueTime) : "")}".TrimEnd(), "PurpleSoft", "PurpleText", "Purple"));
        Chips.Children.Add(Chip(entry.Backlog ? "#待辦池" : "#" + MainWindow.ColumnNames[entry.Column], "PurpleSoft", "PurpleText", "Purple"));
    }

    Border Chip(string text, string bg, string fg, string? border = null) => new()
    {
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(9, 3, 9, 4),
        Margin = new Thickness(6, 0, 0, 0),
        Background = Palette.Res(bg),
        BorderBrush = border == null ? Brushes.Transparent : Palette.Res(border),
        BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Palette.Res(fg) },
    };

    void InputKey(object sender, KeyEventArgs e)
    {
        if (SuggestPopup.IsOpen && suggestions.Count > 0)
        {
            switch (e.Key)
            {
                case Key.Down or Key.Up:
                    suggestIndex = (suggestIndex + (e.Key == Key.Down ? 1 : -1) + suggestions.Count) % suggestions.Count;
                    RenderSuggestions();
                    e.Handled = true;
                    return;
                case Key.Tab or Key.Enter:
                    ApplySuggestion(suggestIndex);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    SuggestPopup.IsOpen = false;
                    e.Handled = true;
                    return;
            }
        }
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            try
            {
                if (!Clipboard.ContainsFileDropList() || Clipboard.GetDataObject() is not { } files) return; // 文字照常貼進輸入框
                e.Handled = true;
                if (Intake.AddTasks(Intake.Read(files), backlog: false, column: 0) is { Length: > 0 } added) Message?.Invoke(added, false);
            }
            catch (System.Runtime.InteropServices.ExternalException) { } // 剪貼簿正被其他程式使用
        }
        else if (e.Key == Key.Enter) { e.Handled = true; Submit(); }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (Escaped != null) Escaped();
            else InputBox.Clear();
        }
    }

    // 貼上多行時先問要怎麼放；單行照常貼進輸入框。
    void InputPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || QuickEntry.Lines(text) is not { Count: > 1 } lines) return;
        e.CancelCommand();
        Dispatcher.BeginInvoke(() => AskLines(lines)); // 等貼上的指令結束再開對話框
    }

    void AskLines(List<string> lines)
    {
        var split = new RadioButton { Content = $"拆成 {lines.Count} 個任務，一行一個", IsChecked = true, Margin = new Thickness(0, 4, 0, 0) };
        var single = new RadioButton { Content = "建立一個任務：第一行當標題，其餘當備註", Margin = new Thickness(0, 10, 0, 0) };
        foreach (var radio in new[] { split, single }) radio.SetResourceReference(ForegroundProperty, "Text");
        var preview = string.Join("\n", lines.Take(5)) + (lines.Count > 5 ? $"\n…還有 {lines.Count - 5} 行" : "");
        if (!Dialogs.Show(Window.GetWindow(this), $"貼上了 {lines.Count} 行文字", new StackPanel { Children = { Dialogs.Text(preview, 12), split, single } }, "新增", width: 420)) return;
        List<TodoTask> tasks = single.IsChecked == true
            ? [new TodoTask { Title = lines[0], Note = string.Join("\n", lines.Skip(1)) }]
            : [.. lines.Select(QuickEntry.LineTask)];
        Hub.Tasks.AddRange(tasks);
        Hub.Commit(ChangeSource.Tasks);
        Message?.Invoke(tasks.Count == 1 ? $"已新增：{tasks[0].Title}" : $"已新增 {tasks.Count} 個任務", false);
    }

    void SendClick(object sender, RoutedEventArgs e) => Submit();

    // Swaps any earlier token of the same kind for the new one.
    void SetToken(char mark, string token)
    {
        var words = InputBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var at = mark == '!' ? words.FindIndex(w => w[0] == mark) : -1; // 截止日換在原位，後面的時間才接得上
        words.RemoveAll(w => w[0] == mark);
        words.Insert(at < 0 ? words.Count : at, token);
        InputBox.Text = string.Join(' ', words);
        FocusBox();
    }

    void TodayDueClick(object sender, RoutedEventArgs e) => SetToken('!', "!今天");

    void DuePickClick(object sender, RoutedEventArgs e)
    {
        DueCalendar.SelectedDate = null;
        DueCalendar.DisplayDate = DateTime.Today;
        DuePopup.IsOpen = true;
    }

    void DueCalendarPicked(object sender, SelectionChangedEventArgs e)
    {
        if (DueCalendar.SelectedDate is not DateTime d) return;
        DuePopup.IsOpen = false;
        SetToken('!', $"!{d:M/d}");
        Dispatcher.BeginInvoke(ReleaseCalendar); // 選好就關掉彈窗，月曆可能收不到放開滑鼠的事件
    }

    void DueCalendarMouseUp(object sender, MouseButtonEventArgs e) => ReleaseCalendar();

    // Calendar 會抓著滑鼠不放，下一次點擊會失效
    static void ReleaseCalendar()
    {
        if (Mouse.Captured is CalendarItem) Mouse.Capture(null);
    }

    void EventTokenClick(object sender, RoutedEventArgs e) => SetToken('@', "@");

    public void FocusBox()
    {
        Window.GetWindow(this)?.Activate();
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    async void Submit()
    {
        SuggestPopup.IsOpen = false;
        var entry = QuickEntry.Parse(InputBox.Text);
        if (entry.Title.Length == 0) { Message?.Invoke("請先輸入內容", true); return; }
        string done;
        if (entry.Note)
        {
            Hub.Notes.Add(new NoteItem { Content = entry.Title });
            Hub.Commit(ChangeSource.Notes, triggerSync: false);
            done = $"已記下：{entry.Title}";
        }
        else if (entry.IsEvent)
        {
            SendButton.IsEnabled = false;
            var (ok, message) = await GoogleCalendarService.CreateEventAsync(entry.Title, entry.EventStart!.Value, entry.EventEnd!.Value);
            SendButton.IsEnabled = true;
            if (!ok) { Message?.Invoke(message, true); return; }
            done = $"已新增行程「{entry.Title}」";
        }
        else
        {
            Hub.Tasks.Add(entry.ToTask());
            Hub.Commit(ChangeSource.Tasks);
            done = entry.Backlog ? $"已加入待辦池：{entry.Title}" : $"已新增：{entry.Title}";
        }
        InputBox.Clear();
        Added?.Invoke(entry);
        Message?.Invoke(done, false);
    }
}

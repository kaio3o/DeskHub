using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskHub;

interface IWorkspaceTabView
{
    void MarkDirty();
    void EnsureSynced();
    void ApplyTheme() { MarkDirty(); EnsureSynced(); }
}

// 時間線頁：一天一列的連續日程，沒有盡頭；上下緣半透明露出前後幾天，提示還能往兩邊滑。
sealed class TimelineView : UserControl, IWorkspaceTabView
{
    sealed class DayRow(DateTime date, FrameworkElement el)
    {
        public readonly DateTime Date = date;
        public readonly FrameworkElement El = el;
        public bool Shown;
        public double Top => VisualTreeHelper.GetOffset(El).Y; // 等於把這天捲到定位點的捲動量
    }

    const double AnchorY = 104; // 目前這天停在畫面上緣往下這麼多，上面留給前幾天

    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly StackPanel list = new() { Margin = new Thickness(28, AnchorY, 28, 460), MaxWidth = 920 };
    readonly TextBlock monthText = new() { FontSize = 26, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly Border topEdge;
    readonly Border bottomEdge;
    readonly List<DayRow> rows = [];
    DateTime from, to; // 已建立的日期範圍，含頭含尾
    DateTime shownDay = DateTime.Today;
    double lastOffset;
    DateTime? pending; // 還沒排好版時先記著要去哪天
    bool dirty = true;
    bool building;  // 重建或補列時版面會跳動，期間不判斷進出畫面
    bool extending;

    public Action<DateTime>? DayShown { get; set; }

    public TimelineView()
    {
        var header = new DockPanel { Margin = new Thickness(28, 6, 28, 8), MaxWidth = 920, LastChildFill = false };
        header.Children.Add(monthText);
        var today = Ui.Btn("今天", null, () => ScrollToDate(DateTime.Today), "WsPill");
        var previous = Ui.Btn("上個月", null, () => ScrollToDate(MonthGridHelp.FirstOfMonth(shownDay).AddMonths(-1)), "WsGhost");
        previous.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(today, Dock.Right);
        DockPanel.SetDock(previous, Dock.Right);
        header.Children.Add(today);
        header.Children.Add(previous);
        DockPanel.SetDock(header, Dock.Top);

        topEdge = Edge(true);
        bottomEdge = Edge(false);
        Motion.SetSmoothWheel(scroll, true);
        scroll.Content = list;
        scroll.ScrollChanged += (_, _) => OnScrolled();
        Content = new DockPanel { Children = { header, new Grid { Children = { scroll, topEdge, bottomEdge } } } };
        Loaded += (_, _) => { if (pending is DateTime day) ScrollToDate(day); };
        ResetRange(DateTime.Today);
    }

    // 邊緣用一層漸層蓋住就好；對整個清單套 OpacityMask 每一格都要重算，會卡。
    static Border Edge(bool top)
    {
        var border = new Border
        {
            Height = top ? AnchorY - 8 : 130,
            VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 14, 0),
            IsHitTestVisible = false,
        };
        UpdateEdgeBrush(border, top);
        return border;
    }

    static void UpdateEdgeBrush(Border border, bool top)
    {
        var solid = Ui.Res("WsBase") is SolidColorBrush scb ? scb.Color : Color.FromRgb(0x14, 0x12, 0x19);
        Color At(byte alpha) => Color.FromArgb(alpha, solid.R, solid.G, solid.B);
        border.Background = new LinearGradientBrush(top ? At(0xF0) : At(0), top ? At(0) : At(0xF0), 90);
    }

    public void ApplyTheme()
    {
        UpdateEdgeBrush(topEdge, true);
        UpdateEdgeBrush(bottomEdge, false);
        MarkDirty();
        EnsureSynced();
    }

    public static DateTime GetMondayOfWeek(DateTime date)
    {
        var d = date.Date;
        int diff = ((int)d.DayOfWeek + 6) % 7; // Monday = 0 .. Sunday = 6
        return d.AddDays(-diff);
    }

    public void MarkDirty() => dirty = true;

    public void EnsureSynced()
    {
        if (!dirty) return;
        dirty = false;
        if (rows.Count == 0) ScrollToDate(DateTime.Today);
        else if (pending == null) Rebuild();
    }

    void ResetRange(DateTime around)
    {
        from = GetMondayOfWeek(around).AddDays(-14);
        to = from.AddDays(41);
    }

    public void ScrollToDate(DateTime date)
    {
        dirty = false;
        pending = date;
        // 等這一頁排好版才有位置可捲
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => GoTo(date.Date));
    }

    void GoTo(DateTime day)
    {
        if (!IsLoaded || scroll.ViewportHeight <= 0) return; // 頁面還沒顯示，等 Loaded 再來
        pending = null;
        var fresh = rows.Count == 0 || day < from || day > to;
        building = true;
        if (fresh)
        {
            ResetRange(day);
            rows.Clear();
            list.Children.Clear();
            AddRows(from, to, false);
            scroll.UpdateLayout();
        }
        var y = rows[(day - from).Days].Top;
        if (!fresh && Math.Abs(y - scroll.VerticalOffset) < scroll.ViewportHeight * 1.5)
        {
            building = false;
            Motion.ScrollTo(scroll, y);
            return;
        }
        // 太遠就不一路捲過去：直接到定位，再讓那幾天依序浮上來
        foreach (var row in rows) Hide(row);
        Motion.JumpTo(scroll, y);
        scroll.UpdateLayout();
        building = false;
        lastOffset = scroll.VerticalOffset;
        OnScrolled();
        FetchEvents();
    }

    // 資料變了：重畫已載入的日期，畫面停在原本那一天，不重播進場。
    void Rebuild()
    {
        building = true;
        var anchor = rows.Find(r => r.Date == shownDay) ?? rows[0];
        var before = anchor.Top;
        rows.Clear();
        list.Children.Clear();
        AddRows(from, to, false);
        scroll.UpdateLayout();
        Motion.ShiftScroll(scroll, rows[(anchor.Date - from).Days].Top - before);
        scroll.UpdateLayout();
        building = false;
        OnScrolled(animate: false);
    }

    void AddRows(DateTime first, DateTime last, bool atTop)
    {
        var tasks = Hub.LiveTasks.ToLookup(t => t.DueDate?.Date ?? (t.IsDone ? t.CompletedAt?.Date : null));
        var at = atTop ? 0 : rows.Count;
        for (var d = first; d <= last; d = d.AddDays(1), at++)
        {
            var row = new DayRow(d, BuildDay(d, [.. Hub.EventsOn(d)], [.. tasks[d].OrderBy(t => t.IsDone).ThenBy(t => t.DueTime ?? TimeSpan.MaxValue)]));
            Hide(row);
            rows.Insert(at, row);
            list.Children.Insert(at, row.El);
        }
    }

    static void Hide(DayRow row)
    {
        row.Shown = false;
        if (Motion.On) row.El.Opacity = 0;
    }

    void OnScrolled() => OnScrolled(true);

    void OnScrolled(bool animate)
    {
        if (building || rows.Count == 0 || scroll.ViewportHeight <= 0) return;
        var offset = scroll.VerticalOffset;
        var down = offset >= lastOffset;
        lastOffset = offset;

        var entering = 0;
        DayRow top = rows[0];
        foreach (var row in rows)
        {
            var y = row.Top;
            if (y <= offset + 24) top = row;
            var visible = y + AnchorY + row.El.ActualHeight > offset && y + AnchorY < offset + scroll.ViewportHeight;
            if (visible == row.Shown) continue;
            if (!visible) { Hide(row); continue; }
            row.Shown = true;
            if (animate) Motion.Rise(row.El, down ? 30 : -30, 480, Math.Min(entering++, 9) * 45);
            else row.El.Opacity = 1;
        }

        if (top.Date != shownDay || monthText.Text.Length == 0)
        {
            var title = $"{top.Date:yyyy年M月}";
            if (monthText.Text != title)
            {
                monthText.Text = title;
                Motion.Slide(monthText, 0, top.Date >= shownDay ? 12 : -12);
            }
            shownDay = top.Date;
            DayShown?.Invoke(shownDay);
        }

        if (!extending && (offset < 900 || offset > scroll.ScrollableHeight - 900))
        {
            extending = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, Extend);
        }
    }

    // 快捲到頭時補一週，一次只補一點才不會頓。
    // shortcut: 捲過的日期不回收，連續捲上好幾年會越來越慢；真的有人這樣用時再改成虛擬化。
    void Extend()
    {
        extending = false;
        if (!IsVisible) return;
        building = true;
        if (scroll.VerticalOffset < 900)
        {
            var anchor = rows[0];
            from = from.AddDays(-7);
            AddRows(from, anchor.Date.AddDays(-1), true);
            scroll.UpdateLayout();
            Motion.ShiftScroll(scroll, anchor.Top);
        }
        else
        {
            var first = to.AddDays(1);
            to = to.AddDays(7);
            AddRows(first, to, false);
        }
        scroll.UpdateLayout();
        building = false;
        lastOffset = scroll.VerticalOffset;
        OnScrolled();
        FetchEvents();
    }

    void FetchEvents() => _ = GoogleCalendarService.EnsureRangeAsync(from, to);

    // 一天一列：日期｜軸線｜當天的事。軸線不留縫，前後連成一條；沒事的日子縮成矮矮一列。
    static FrameworkElement BuildDay(DateTime day, List<GoogleEvent> events, List<TodoTask> tasks)
    {
        var today = DateTime.Today;
        var isToday = day == today;
        var isPast = day < today;
        var empty = events.Count + tasks.Count == 0 && !isToday;
        var row = new Grid { MinHeight = empty ? 40 : 70 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        row.ColumnDefinitions.Add(new ColumnDefinition());

        var weekday = isToday ? "今天" : day == today.AddDays(1) ? "明天" : day == today.AddDays(-1) ? "昨天" : "週" + "日一二三四五六"[(int)day.DayOfWeek];
        var number = new TextBlock
        {
            Text = day.Day.ToString(),
            FontSize = empty ? 15 : 26,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ui.Res(isToday ? "Accent" : isPast || empty ? "Faint" : "Text"),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var name = new TextBlock { Text = weekday, FontSize = 12, Foreground = Ui.Res(isToday ? "Accent" : "Faint"), HorizontalAlignment = HorizontalAlignment.Right };
        var date = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, empty ? 9 : 4, 0, 0) };
        if (empty)
        {
            date.Orientation = Orientation.Horizontal;
            name.Margin = new Thickness(0, 0, 8, 0);
            name.VerticalAlignment = number.VerticalAlignment = VerticalAlignment.Center;
            date.Children.Add(name);
            date.Children.Add(number);
        }
        else
        {
            date.Children.Add(number);
            date.Children.Add(name);
        }
        row.Children.Add(date);

        var line = new Rectangle { Width = 2, Fill = Ui.Res("OutlineVariant") };
        var node = new Ellipse
        {
            Width = isToday ? 15 : empty ? 7 : 11,
            Height = isToday ? 15 : empty ? 7 : 11,
            Fill = Ui.Res(isToday ? "Accent" : "WsBase"),
            Stroke = Ui.Res(isPast || empty ? "OutlineVariant" : "Accent"),
            StrokeThickness = 2,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, isToday ? 15 : 17, 0, 0),
        };
        Grid.SetColumn(line, 1);
        Grid.SetColumn(node, 1);
        row.Children.Add(line);
        row.Children.Add(node);

        if (!empty)
        {
            var items = new StackPanel { Margin = new Thickness(0, 4, 0, 18) };
            Grid.SetColumn(items, 2);
            row.Children.Add(items);
            if (events.Count + tasks.Count == 0)
                items.Children.Add(new TextBlock { Text = "今天沒有安排", FontSize = 13, Foreground = Ui.Res("Faint"), Margin = new Thickness(4, 11, 0, 0) });

            var nowShown = !isToday || events.Count == 0;
            foreach (var ev in events)
            {
                if (!nowShown && !ev.IsAllDay && ev.Start > DateTime.Now)
                {
                    items.Children.Add(BuildNowLine());
                    nowShown = true;
                }
                items.Children.Add(BuildEventCard(ev));
            }
            if (!nowShown) items.Children.Add(BuildNowLine());
            foreach (var task in tasks) items.Children.Add(BuildTaskCard(task));
        }
        if (day.Day != 1) return row;
        return new StackPanel
        {
            Children =
            {
                new TextBlock { Text = $"{day:yyyy年M月}", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Subtle"), Margin = new Thickness(108, 22, 0, 12) },
                row,
            },
        };
    }

    // shortcut: 時間只在重畫時更新（切頁、資料變動），需要逐分鐘走動時再接計時器。
    static UIElement BuildNowLine()
    {
        var row = new DockPanel { Margin = new Thickness(-16, 0, 0, 8) };
        row.Children.Add(new Border { Width = 12, Height = 2, Background = Ui.Res("Accent") });
        row.Children.Add(new TextBlock { Text = $"現在 {DateTime.Now:HH:mm}", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("Accent"), Margin = new Thickness(8, 0, 10, 0) });
        row.Children.Add(new Border { Height = 1, Background = Ui.Res("Accent"), Opacity = 0.4 });
        return row;
    }

    // flat：首頁的清單用。沒有卡片底，名稱和任務對齊，時間放右邊。
    internal static Border BuildEventCard(GoogleEvent ev, bool flat = false)
    {
        var row = new DockPanel();
        row.Children.Add(new Border { Width = 4, CornerRadius = new CornerRadius(2), Margin = flat ? new Thickness(7, 0, 17, 0) : new Thickness(0, 0, 12, 0), Background = Palette.Event(ev) });
        var time = new TextBlock
        {
            Text = ev.IsAllDay ? "全天" : $"{ev.Start:HH:mm}–{ev.End:HH:mm}",
            Width = flat ? double.NaN : 88,
            FontSize = 12.5,
            Foreground = Ui.Res("Subtle"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (flat) DockPanel.SetDock(time, Dock.Right);
        row.Children.Add(time);
        if (ev.MeetingUrl.Length > 0)
        {
            var join = Ui.Btn("加入會議", null, () => EventActions.OpenUrl(ev.MeetingUrl), "WsPill", ev.MeetingUrl);
            join.Margin = new Thickness(10, -4, flat ? 12 : -4, -4);
            DockPanel.SetDock(join, Dock.Right);
            row.Children.Add(join);
        }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(text);
        text.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(ev.Title) ? "（無標題行程）" : ev.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (EventActions.Place(ev) is { Length: > 0 } place)
            text.Children.Add(new TextBlock { Text = place, FontSize = 12, Foreground = Ui.Res("Subtle"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
        var card = new Border
        {
            MinHeight = 42,
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res("CardBrush"),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = row,
            ContextMenu = EventActions.Menu(ev, Ui.Menu()),
        };
        if (!string.IsNullOrWhiteSpace(ev.HtmlLink))
        {
            card.Cursor = Cursors.Hand;
            card.ToolTip = "在瀏覽器開啟行程";
            card.MouseLeftButtonUp += (_, _) =>
            {
                EventActions.OpenUrl(ev.HtmlLink);
            };
        }
        return card;
    }

    internal static Border BuildTaskCard(TodoTask task, bool flat = false)
    {
        var isDone = task.IsDone;
        var isDoing = !isDone && task.Column == 1;
        var isOverdue = task.IsOverdue;

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Ui.Res(isDoing ? "WsDoingBg" : isDone ? "DoneCardBg" : "CardBrush"),
            BorderBrush = Ui.Res(isOverdue ? "Error" : isDoing ? "Accent" : "CardBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
        };

        var row = new DockPanel();
        var check = new CheckBox
        {
            IsChecked = isDone,
            IsEnabled = !task.RepeatedToday, // 今天做過了，這張是下一次的
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        check.Click += (_, _) =>
        {
            task.SetColumn(check.IsChecked == true ? 2 : 0);
            if (!task.IsDone) task.InBacklog = false;
            Hub.Commit(ChangeSource.Tasks);
        };
        DockPanel.SetDock(check, Dock.Left);
        row.Children.Add(check);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var openBoard = Ui.Btn(null, "\uF003", () => WorkspaceWindow.OpenTask(task), "WsGhost", "開啟白板");
        openBoard.Margin = new Thickness(6, -3, flat ? -8 : 0, -3); // 首頁讓圖示本身對齊右緣
        actions.Children.Add(openBoard);

        var (statusLabel, pillBgKey, pillFgKey) = isDone
            ? ("已完成", "DoneCardBg", "Green")
            : isOverdue
                ? ("已逾期", "ErrorSoft", "Error")
                : isDoing
                    ? ("進行中", "AccentSoft", "Accent")
                    : task.InBacklog
                        ? ("待辦池", "BadgeMutedBg", "Subtle")
                        : ("", "", ""); // 待處理是預設狀態，不另外標

        if (statusLabel.Length > 0) actions.Children.Insert(0, new Border
        {
            Background = Ui.Res(pillBgKey),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = statusLabel, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res(pillFgKey) },
        });
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = task.Title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ui.Res(isDone ? "Faint" : "Text"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextDecorations = isDone ? TextDecorations.Strikethrough : null,
        });

        if (task.DueDate is DateTime due && (isDone || isOverdue || task.DueTime != null))
        {
            info.Children.Add(new TextBlock
            {
                Text = isDone
                    ? $"完成於 {(task.CompletedAt ?? due):M/d HH:mm}"
                    : isOverdue ? $"逾期 {(DateTime.Today - due.Date).Days} 天，原定 {due:M/d} {task.DueClock}".TrimEnd()
                    : $"{task.DueClock} 截止",
                FontSize = 11.5,
                Foreground = Ui.Res(isOverdue ? "Error" : "Subtle"),
                Margin = new Thickness(0, 2, 0, 0),
            });
        }
        row.Children.Add(info);

        card.Child = row;
        return card;
    }
}

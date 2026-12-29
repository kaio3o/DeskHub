using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace DeskHub;

enum MascotEvent { Click, Done, Batch, AiRead, AiWrite, AiFailed, Reminder }

// 工作站上方的小熊貓：首頁是大頭加名字和狀態，其他頁只留小圓形，點了回首頁。
// 圖片在資料夾的 assets\mascot，由 manifest.json 指定；缺圖時退回程式圖示。
sealed class Mascot : StackPanel
{
    [StructLayout(LayoutKind.Sequential)] struct LastInput { public int Size; public int Tick; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);

    internal sealed record Look(string Face, string Fx = "");
    internal sealed record Status(string Glyph, string Text, string Face = "", string Fx = ""); // Face 空白就照滑鼠方向

    const double Size = 104, SmallScale = 44 / Size;
    public static string Dir => Path.Combine(DataDir.Dir, "assets", "mascot");

    static Mascot? current;
    static int failures; // 連續失敗幾次

    readonly Dictionary<string, string> files = [];
    readonly Dictionary<string, ImageSource?> images = [];
    readonly double maxOffset = 10;
    readonly ImageSource? fallback;
    readonly Image face = new() { Width = Size * 0.9, Height = Size * 0.9, Stretch = Stretch.Uniform };
    readonly Image fx = new() { Width = 34, Height = 34, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -4, -10, 0) };
    readonly TranslateTransform shift = new(), hop = new(), place = new();
    readonly ScaleTransform scale = new(1, 1);
    readonly Button head = new() { Cursor = System.Windows.Input.Cursors.Hand, Width = Size, Height = Size };
    readonly StackPanel labels = new() { IsHitTestVisible = false, Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock glyph, text = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    HashSet<string> open = OpenTasks();
    Status status = new("", "");
    DateTime statusAt;
    (MascotEvent Kind, Look Look, string Text, DateTime Until)? playing;
    string shown = "", shownFx = "";
    int turn;
    double aim;
    bool compact;

    public Action? GoHome { get; init; }

    public Mascot(ImageSource? fallback)
    {
        this.fallback = fallback;
        var name = "DeskHub";
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "manifest.json"))) is JsonObject manifest)
            {
                foreach (var group in new[] { "angles", "expressions", "poses", "fx" })
                    foreach (var (key, file) in manifest[group] as JsonObject ?? [])
                        files[$"{group}/{key}"] = $"{group}/{Path.GetFileName(file!.GetValue<string>())}"; // 只讀這個資料夾裡的
                if ((string?)manifest["name"] is { Length: > 0 } given) name = given;
                if (manifest["maxOffset"] is { } max) maxOffset = Math.Clamp(max.GetValue<double>(), 0, 20);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or NullReferenceException) { }

        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 8, 0, 0);

        RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(fx, BitmapScalingMode.HighQuality);
        face.RenderTransform = new TransformGroup { Children = { new TranslateTransform(0, -4), shift, hop } }; // 素材的留白偏上，往上挪才置中
        var back = new Ellipse { StrokeThickness = 2 };
        back.SetResourceReference(Shape.FillProperty, "WsRail");
        back.SetResourceReference(Shape.StrokeProperty, "Accent");
        var stage = new Grid { Children = { back, new Grid { Clip = new EllipseGeometry(new Rect(2, 2, Size - 4, Size - 4)), Children = { face } }, fx } };
        head.Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        head.Content = stage;
        head.FocusVisualStyle = Ui.Style("WsFocus");
        head.RenderTransformOrigin = new Point(0.5, 0);
        head.RenderTransform = new TransformGroup { Children = { scale, place } };
        head.Click += (_, _) => { if (compact) GoHome?.Invoke(); else React(MascotEvent.Click); };
        WindowChrome.SetIsHitTestVisibleInChrome(head, true);
        Children.Add(head);

        var nameText = new TextBlock { Text = name, FontSize = 12.5, FontWeight = FontWeights.SemiBold };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var pill = Ui.Float(nameText, 12, 0);
        pill.Padding = new Thickness(12, 2, 12, 3);
        pill.HorizontalAlignment = HorizontalAlignment.Center;
        glyph = Ui.Glyph("", 12);
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        glyph.Margin = new Thickness(0, 0, 6, 0);
        text.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        labels.Children.Add(pill);
        labels.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0), Children = { glyph, text } });
        Children.Add(labels);

        timer.Tick += (_, _) => Tick();
        IsVisibleChanged += (_, _) => { timer.IsEnabled = IsVisible; if (IsVisible) Tick(); };
        current = this;
    }

    public void Close()
    {
        timer.Stop();
        if (current == this) current = null;
    }

    public void SetCompact(bool small, bool animate)
    {
        compact = small;
        var ms = animate ? 240 : 0;
        Motion.To(scale, ScaleTransform.ScaleXProperty, small ? SmallScale : 1, ms);
        Motion.To(scale, ScaleTransform.ScaleYProperty, small ? SmallScale : 1, ms);
        Motion.To(place, TranslateTransform.YProperty, small ? -6 : 0, ms);
        Motion.To(labels, OpacityProperty, small ? 0 : 1, ms);
        Describe();
    }

    // 任務變動時呼叫：原本還沒做、現在做完的才算，還原或匯入的已完成任務不算。
    public void TasksChanged()
    {
        var done = Hub.Tasks.Count(t => (t.IsDone || t.RepeatedToday) && open.Contains(t.Id));
        open = OpenTasks();
        statusAt = default;
        if (done > 0) Play(done > 1 ? MascotEvent.Batch : MascotEvent.Done, done > 1 ? $"完成 {done} 件！" : "完成了！");
    }

    static HashSet<string> OpenTasks() => [.. Hub.Tasks.Where(t => !t.IsDone && !t.RepeatedToday).Select(t => t.Id)];

    // 任何執行緒都能呼叫；工作站沒開就不做事。
    public static void React(MascotEvent kind, string message = "") =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (kind == MascotEvent.AiFailed) failures++;
            else if (kind == MascotEvent.AiWrite) failures = 0;
            current?.Play(kind, message);
        });

    static int Rank(MascotEvent kind) => kind switch { MascotEvent.AiFailed or MascotEvent.Reminder => 0, MascotEvent.AiRead => 2, _ => 1 };

    internal static Look LookOf(MascotEvent kind, int failures = 1) => kind switch
    {
        MascotEvent.Click => new("expressions/shy", "fx/heart"),
        MascotEvent.Done => new("poses/hug", "fx/heart"),
        MascotEvent.Batch or MascotEvent.AiWrite => new("poses/cheer", "fx/sparkle"),
        MascotEvent.AiRead => new("poses/listen"),
        MascotEvent.Reminder => new("expressions/surprised", "fx/question"),
        _ => failures > 1 ? new("expressions/sad") : new("expressions/angry", "fx/anger"),
    };

    void Play(MascotEvent kind, string message)
    {
        if (!IsVisible || playing is { } now && now.Until > DateTime.Now && Rank(now.Kind) < Rank(kind)) return;
        playing = (kind, LookOf(kind, failures), message, DateTime.Now.AddSeconds(Rank(kind) == 0 ? 5 : 2.5));
        if (kind != MascotEvent.AiRead) Motion.To(hop, TranslateTransform.YProperty, 0, 320, from: -12);
        Tick();
    }

    void Tick()
    {
        if (Window.GetWindow(this) is not { WindowState: not WindowState.Minimized } || !IsVisible) return;
        var now = DateTime.Now;
        var idle = Idle();
        if ((now - statusAt).TotalSeconds >= 5) (status, statusAt) = (Read(now), now);

        if (playing is { } play && play.Until > now)
        {
            Show(play.Look, play.Kind == MascotEvent.Click || play.Text.Length == 0 ? status : status with { Text = play.Text });
            return;
        }
        playing = null;
        if (Resting(now, idle) is { } rest) { Aim(0); Show(rest, rest.Fx.Length > 0 ? new("\uE708", "睡覺中") : status); return; }

        var at = System.Windows.Forms.Cursor.Position;
        var from = head.PointFromScreen(new Point(at.X, at.Y)); // 頭自己的座標，縮小時會跟著放大
        var zoom = compact ? SmallScale : 1;
        var (dx, dy) = ((from.X - Size / 2) * zoom, (from.Y - Size / 2) * zoom);
        turn = Turn(dx, turn);
        Aim(Math.Clamp(dx / 40, -maxOffset, maxOffset));
        var near = Math.Sqrt(dx * dx + dy * dy) < Size * 1.2 * zoom;
        Show(near && !head.IsMouseOver ? new("poses/listen") : Gaze(turn, dy, status), status);
    }

    // 2.5 分鐘沒動就發呆，5 分鐘睡著；深夜快一點睡。
    internal static Look? Resting(DateTime now, TimeSpan idle)
    {
        var sleep = now.Hour is >= 23 or < 6 ? 1 : 5;
        return idle.TotalMinutes >= sleep ? new("expressions/sleep", "fx/zzz") : idle.TotalMinutes >= 2.5 ? new("poses/idle") : null;
    }

    // 滑鼠在左右哪一段：-2 側面、-1 斜側、0 正面…；剛越過界線一點點不換，免得在邊界來回跳。
    internal static int Turn(double dx, int was)
    {
        static int At(double x) => x < -560 ? -2 : x < -130 ? -1 : x <= 130 ? 0 : x <= 560 ? 1 : 2;
        return At(dx - 24) == was || At(dx + 24) == was ? was : At(dx);
    }

    internal static Look Gaze(int turn, double dy, Status status) => turn switch
    {
        -2 => new("angles/side_l"),
        -1 => new("angles/three_q_l"),
        1 => new("angles/three_q_r"),
        2 => new("angles/side_r"),
        _ => dy < -70 ? new("angles/top") : status.Face.Length > 0 ? new(status.Face, status.Fx) : new("angles/front"),
    };

    static Status Read(DateTime now)
    {
        var soon = Hub.EventsOn(now.Date).Concat(Hub.EventsOn(now.AddMinutes(10).Date)).Where(e => !e.IsAllDay && e.Start > now && e.Start <= now.AddMinutes(10)).MinBy(e => e.Start);
        var tasks = HomeView.TodayTasks();
        var done = Hub.LiveTasks.Any(t => t.RepeatedToday || t.IsDone && t.CompletedAt?.Date == now.Date);
        return Describe(now, soon, tasks.Count(t => t.IsOverdue), tasks.Count(t => !t.IsOverdue), done);
    }

    internal static Status Describe(DateTime now, GoogleEvent? soon, int overdue, int left, bool done) =>
        soon != null ? new("\uE823", $"{Math.Max(1, (int)Math.Ceiling((soon.Start - now).TotalMinutes))} 分鐘後：{(soon.Title.Length > 24 ? soon.Title[..24] + "…" : soon.Title)}", "expressions/surprised")
        : overdue > 0 ? new("\uE7BA", $"{overdue} 件逾期", "expressions/confused", "fx/question")
        : left > 0 ? new("\uE8FD", $"今天還有 {left} 件")
        : done ? new("\uE73E", "今天都做完了", "expressions/happy")
        : new("\uE945", "今天沒有安排");

    static TimeSpan Idle()
    {
        var info = new LastInput { Size = Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)(Environment.TickCount - info.Tick))) : TimeSpan.Zero;
    }

    void Aim(double to)
    {
        if (Math.Abs(to - aim) < 1) return;
        aim = to;
        Motion.To(shift, TranslateTransform.XProperty, to, 220);
    }

    void Show(Look look, Status say)
    {
        if (shown != look.Face) face.Source = Load(shown = look.Face) ?? Load("angles/front") ?? fallback;
        if (shownFx != look.Fx) fx.Source = (shownFx = look.Fx).Length > 0 ? Load(look.Fx) : null;
        if (text.Text == say.Text && glyph.Text == say.Glyph) return;
        (text.Text, glyph.Text) = (say.Text, say.Glyph);
        Describe();
    }

    void Describe()
    {
        head.ToolTip = compact ? $"{text.Text}\n點一下回首頁" : null;
        AutomationProperties.SetName(head, compact ? $"回首頁，{text.Text}" : $"小熊貓，{text.Text}");
    }

    ImageSource? Load(string key)
    {
        if (images.TryGetValue(key, out var done)) return done;
        if (!files.TryGetValue(key, out var file)) return images[key] = null;
        try
        {
            // 用串流讀完就放開，換圖時檔案不會被佔用
            using var stream = File.OpenRead(Path.Combine(Dir, file));
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = (int)Size * 2;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return images[key] = image;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FileFormatException or COMException)
        {
            Log.Write($"讀不到小熊貓圖片 {file}", e);
            return images[key] = null;
        }
    }

    internal (bool Compact, string Face, bool FromFile) StateForTest => (compact, shown, face.Source != fallback);
}

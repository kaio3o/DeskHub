using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DeskHub;

// 全 app 共用的動畫。Windows 關閉「動畫效果」時一律直接跳到結果。
public static class Motion
{
    static readonly CubicEase EaseOut = Frozen();
    static CubicEase Frozen() { var e = new CubicEase { EasingMode = EasingMode.EaseOut }; e.Freeze(); return e; }

    public static bool On => SystemParameters.ClientAreaAnimation;

    // 先把本地值設成終點再播，播完屬性不會被動畫鎖住。
    public static void To<T>(T target, DependencyProperty property, double to, int ms = 180, double? from = null, Action? done = null)
        where T : DependencyObject, IAnimatable
    {
        var start = from ?? (double)target.GetValue(property);
        target.SetValue(property, to);
        if (!On || ms <= 0) { target.BeginAnimation(property, null); done?.Invoke(); return; }
        var anim = new DoubleAnimation(start, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop };
        if (done != null) anim.Completed += (_, _) => done();
        target.BeginAnimation(property, anim);
    }

    public static void Fade(UIElement el, double from, double to, int ms = 180, Action? done = null) =>
        To(el, UIElement.OpacityProperty, to, ms, from, done);

    // 從 RenderTransformOrigin 縮放進場；origin 就是觸發它的位置。
    public static void Pop(UIElement el, double from = 0.94, int ms = 170, Point? origin = null)
    {
        if (!On) return;
        if (origin is Point o) el.RenderTransformOrigin = o;
        var scale = new ScaleTransform(1, 1);
        el.RenderTransform = scale;
        To(scale, ScaleTransform.ScaleXProperty, 1, ms, from);
        To(scale, ScaleTransform.ScaleYProperty, 1, ms, from);
        Fade(el, 0, 1, ms);
    }

    public static void Slide(UIElement el, double dx, double dy, int ms = 220)
    {
        if (!On) return;
        var move = new TranslateTransform();
        el.RenderTransform = move;
        To(move, TranslateTransform.XProperty, 0, ms, dx);
        To(move, TranslateTransform.YProperty, 0, ms, dy);
        Fade(el, 0, 1, ms);
    }

    // 慢慢浮現：從 dy 的位置邊淡入邊移到定位；delay 讓一群東西依序出現。
    public static void Rise(UIElement el, double dy, int ms, int delay)
    {
        el.Opacity = 1;
        if (!On) return;
        DoubleAnimationUsingKeyFrames Wait(double start, double end) => new()
        {
            FillBehavior = FillBehavior.Stop,
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(start, TimeSpan.Zero),
                new DiscreteDoubleKeyFrame(start, TimeSpan.FromMilliseconds(delay)),
                new EasingDoubleKeyFrame(end, TimeSpan.FromMilliseconds(delay + ms), EaseOut),
            },
        };
        var move = new TranslateTransform();
        el.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.YProperty, Wait(dy, 0));
        el.BeginAnimation(UIElement.OpacityProperty, Wait(0, 1));
    }

    // XAML 用：local:Motion.PopIn="True"，選單、彈窗每次顯示時進場。
    public static readonly DependencyProperty PopInProperty = DependencyProperty.RegisterAttached(
        "PopIn", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is FrameworkElement el && e.NewValue is true) el.Loaded += (_, _) => Pop(el);
        }));
    public static bool GetPopIn(DependencyObject d) => (bool)d.GetValue(PopInProperty);
    public static void SetPopIn(DependencyObject d, bool value) => d.SetValue(PopInProperty, value);

    static readonly DependencyProperty GlideProperty = DependencyProperty.RegisterAttached("Glide", typeof(Glide), typeof(Motion));
    static Glide GlideOf(ScrollViewer view)
    {
        if (view.GetValue(GlideProperty) is not Glide glide) view.SetValue(GlideProperty, glide = new Glide(view));
        return glide;
    }

    public static void JumpTo(ScrollViewer view, double to) => GlideOf(view).Jump(to);

    public static void ScrollTo(ScrollViewer view, double to) => GlideOf(view).To(to, false);

    // 連續滾動時從上一次的終點累加，才不會越滾越慢。
    public static void Wheel(ScrollViewer view, int delta, bool horizontal = false)
    {
        var glide = GlideOf(view);
        glide.To(glide.End(horizontal) - delta, horizontal);
    }

    // 上方插入內容後，畫面與滑動終點一起往下移同樣的距離。
    public static void ShiftScroll(ScrollViewer view, double by) => GlideOf(view).Shift(by);

    // 每一格畫面都往終點靠近固定比例：終點中途改變時速度仍然連續，不會每滾一格就頓一下。
    sealed class Glide(ScrollViewer view)
    {
        double at, target;
        bool running, horizontal;
        TimeSpan last;

        double Offset => horizontal ? view.HorizontalOffset : view.VerticalOffset;
        public double End(bool h) => running && h == horizontal ? target : h ? view.HorizontalOffset : view.VerticalOffset;

        public void To(double to, bool h)
        {
            horizontal = h;
            target = Math.Clamp(to, 0, h ? view.ScrollableWidth : view.ScrollableHeight);
            if (!On) { Apply(target); return; }
            if (running) return;
            at = Offset;
            last = TimeSpan.Zero;
            running = true;
            CompositionTarget.Rendering += Step;
        }

        public void Jump(double to)
        {
            if (running) Stop();
            view.ScrollToVerticalOffset(to);
        }

        public void Shift(double by)
        {
            if (running) { at += by; target += by; Apply(at); }
            else view.ScrollToVerticalOffset(view.VerticalOffset + by);
        }

        void Step(object? sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == last) return;
            var dt = last == TimeSpan.Zero ? 1 / 60.0 : Math.Min(0.05, (now - last).TotalSeconds);
            var first = last == TimeSpan.Zero;
            last = now;
            // 使用者中途拖捲軸或頁面被換掉，就讓出控制
            if (!view.IsVisible || (!first && Math.Abs(Offset - at) > 2)) { Stop(); return; }
            target = Math.Min(target, horizontal ? view.ScrollableWidth : view.ScrollableHeight);
            at += (target - at) * (1 - Math.Exp(-dt / 0.085));
            if (Math.Abs(target - at) < 0.5) { at = target; Stop(); }
            Apply(at);
        }

        void Stop() { running = false; CompositionTarget.Rendering -= Step; }
        void Apply(double y) { if (horizontal) view.ScrollToHorizontalOffset(y); else view.ScrollToVerticalOffset(y); }
    }

    // XAML 用：local:Motion.SmoothWheel="True"
    public static readonly DependencyProperty SmoothWheelProperty = DependencyProperty.RegisterAttached(
        "SmoothWheel", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is ScrollViewer view && e.NewValue is true) view.PreviewMouseWheel += OnWheel;
        }));
    public static bool GetSmoothWheel(DependencyObject d) => (bool)d.GetValue(SmoothWheelProperty);
    public static void SetSmoothWheel(DependencyObject d, bool value) => d.SetValue(SmoothWheelProperty, value);

    static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var view = (ScrollViewer)sender;
        if (view.ScrollableHeight <= 0) return;
        // 滑鼠在內層可捲動區（例如便利貼文字框）時讓內層自己捲。
        for (var x = e.OriginalSource as DependencyObject; x != null && x != view; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is ScrollViewer { ScrollableHeight: > 0 }) return;
        e.Handled = true;
        Wheel(view, e.Delta);
    }
}

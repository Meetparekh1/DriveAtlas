using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SmartDiskHub.Desktop.Services;

namespace SmartDiskHub.Desktop;

public enum MotionMode { Full, Reduced, Off }

/// <summary>
/// Central motion gate and lightweight GPU-composited animation behaviors (v3 Part 2).
/// Zero idle CPU: every storyboard terminates cleanly; no RepeatBehavior.Forever or idle Rendering loops.
/// </summary>
public static class Motion
{
    public static MotionMode CurrentMode { get; private set; } = MotionMode.Full;
    public static string UserAnimationsSetting { get; private set; } = "Full";
    public static string CurrentPerformanceMode { get; private set; } = "Balanced";

    private static readonly CubicEase EaseEnter = CreateFrozenEase(EasingMode.EaseOut);
    private static readonly BackEase EaseJump = CreateFrozenJump();

    private static CubicEase CreateFrozenEase(EasingMode mode)
    {
        var e = new CubicEase { EasingMode = mode };
        e.Freeze();
        return e;
    }

    private static BackEase CreateFrozenJump()
    {
        var e = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        e.Freeze();
        return e;
    }

    public static void UpdateGate(string? animationsSetting, string? performanceMode)
    {
        UserAnimationsSetting = animationsSetting is "Full" or "Reduced" or "Off" ? animationsSetting : "Full";
        CurrentPerformanceMode = performanceMode is "Low" or "Balanced" or "High" ? performanceMode : "Balanced";

        if (UserAnimationsSetting == "Off")
        {
            CurrentMode = MotionMode.Off;
            return;
        }

        var perf = PerformanceProfile.Parse(CurrentPerformanceMode);
        var tier = RenderCapability.Tier >> 16;
        if (perf.ForceReducedAnimations || tier < 1 || UserAnimationsSetting == "Reduced")
            CurrentMode = MotionMode.Reduced;
        else
            CurrentMode = MotionMode.Full;
    }

    /// <summary>
    /// Ensures a non-frozen TransformGroup(ScaleTransform, TranslateTransform) with center origin before animating.
    /// </summary>
    public static TransformGroup EnsureTransformGroup(UIElement element, double originX = 0.5, double originY = 0.5)
    {
        element.RenderTransformOrigin = new Point(originX, originY);
        if (element.RenderTransform is TransformGroup { IsFrozen: false } existing &&
            existing.Children.Count >= 2 &&
            existing.Children[0] is ScaleTransform { IsFrozen: false } &&
            existing.Children[1] is TranslateTransform { IsFrozen: false })
        {
            return existing;
        }

        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(1, 1));
        group.Children.Add(new TranslateTransform(0, 0));
        element.RenderTransform = group;
        return group;
    }

    public static void AnimateScaleAndTranslate(UIElement element, double scaleX, double scaleY, double translateX, double translateY, int durationMs, IEasingFunction? easing = null)
    {
        var tg = EnsureTransformGroup(element);
        var scale = (ScaleTransform)tg.Children[0];
        var trans = (TranslateTransform)tg.Children[1];

        if (durationMs <= 0 || CurrentMode == MotionMode.Off)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            trans.BeginAnimation(TranslateTransform.XProperty, null);
            trans.BeginAnimation(TranslateTransform.YProperty, null);
            scale.ScaleX = scaleX;
            scale.ScaleY = scaleY;
            trans.X = translateX;
            trans.Y = translateY;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(durationMs);
        var ease = easing ?? EaseEnter;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scaleX, dur) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scaleY, dur) { EasingFunction = ease });
        trans.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(translateX, dur) { EasingFunction = ease });
        trans.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(translateY, dur) { EasingFunction = ease });
    }

    // -------------------------------------------------------------------------
    // 1. Legacy Enabled / Shift (kept compatible)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(Motion), new PropertyMetadata(false, Changed));
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        element.IsVisibleChanged -= VisibilityChanged;
        if (!(bool)args.NewValue) return;
        EnsureTransformGroup(element);
        element.IsVisibleChanged += VisibilityChanged;
    }

    private static void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)sender;
        if (CurrentMode == MotionMode.Off || !(bool)args.NewValue) return;
        var tg = EnsureTransformGroup(element);
        var move = (TranslateTransform)tg.Children[1];
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(160))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = EaseEnter
        });
    }

    public static readonly DependencyProperty ShiftProperty = DependencyProperty.RegisterAttached(
        "Shift", typeof(double), typeof(Motion), new PropertyMetadata(0d, ShiftChanged));
    public static void SetShift(DependencyObject target, double value) => target.SetValue(ShiftProperty, value);
    public static double GetShift(DependencyObject target) => (double)target.GetValue(ShiftProperty);

    internal static void Slide(FrameworkElement element, double offset, bool vertical, bool animate = true)
    {
        var tg = EnsureTransformGroup(element);
        var move = (TranslateTransform)tg.Children[1];
        var axis = vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        var start = (double)move.GetValue(axis);
        move.BeginAnimation(axis, null);
        move.SetValue(axis, offset);
        if (animate && start != offset && element.IsVisible && CurrentMode != MotionMode.Off)
        {
            move.BeginAnimation(axis, new DoubleAnimation(start, offset, TimeSpan.FromMilliseconds(150))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = EaseEnter
            });
        }
    }

    private static void ShiftChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is FrameworkElement element) Slide(element, (double)args.NewValue, false);
    }

    // -------------------------------------------------------------------------
    // 2. HoverLift (cards lift smoothly on hover; reduced mode still keeps hover)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty HoverLiftProperty = DependencyProperty.RegisterAttached(
        "HoverLift", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnHoverLiftChanged));
    public static void SetHoverLift(DependencyObject target, bool value) => target.SetValue(HoverLiftProperty, value);
    public static bool GetHoverLift(DependencyObject target) => (bool)target.GetValue(HoverLiftProperty);

    public static readonly DependencyProperty ShadowTargetProperty = DependencyProperty.RegisterAttached(
        "ShadowTarget", typeof(UIElement), typeof(Motion), new PropertyMetadata(null));
    public static void SetShadowTarget(DependencyObject target, UIElement? value) => target.SetValue(ShadowTargetProperty, value);
    public static UIElement? GetShadowTarget(DependencyObject target) => (UIElement?)target.GetValue(ShadowTargetProperty);

    private static void OnHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el) return;
        el.MouseEnter -= OnHoverLiftEnter;
        el.MouseLeave -= OnHoverLiftLeave;
        if ((bool)e.NewValue)
        {
            EnsureTransformGroup(el);
            el.MouseEnter += OnHoverLiftEnter;
            el.MouseLeave += OnHoverLiftLeave;
        }
    }

    private static void OnHoverLiftEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not FrameworkElement el || CurrentMode == MotionMode.Off) return;
        AnimateScaleAndTranslate(el, 1.015, 1.015, 0, -3, 120, EaseEnter);
        if (GetShadowTarget(el) is { } shadow)
            shadow.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = EaseEnter });
    }

    private static void OnHoverLiftLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not FrameworkElement el) return;
        AnimateScaleAndTranslate(el, 1.0, 1.0, 0, 0, CurrentMode == MotionMode.Off ? 0 : 150, EaseEnter);
        if (GetShadowTarget(el) is { } shadow)
            shadow.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.45, TimeSpan.FromMilliseconds(150)) { EasingFunction = EaseEnter });
    }

    // -------------------------------------------------------------------------
    // 3. IconJump (button / nav icons jump on MouseEnter in Full mode)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty IconJumpProperty = DependencyProperty.RegisterAttached(
        "IconJump", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnIconJumpChanged));
    public static void SetIconJump(DependencyObject target, bool value) => target.SetValue(IconJumpProperty, value);
    public static bool GetIconJump(DependencyObject target) => (bool)target.GetValue(IconJumpProperty);

    private static void OnIconJumpChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement icon) return;
        icon.Loaded -= OnIconLoaded;
        if ((bool)e.NewValue)
        {
            EnsureTransformGroup(icon);
            icon.Loaded += OnIconLoaded;
            if (icon.IsLoaded) HookIconTrigger(icon);
        }
    }

    private static void OnIconLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement icon) HookIconTrigger(icon);
    }

    private static void HookIconTrigger(FrameworkElement icon)
    {
        var host = FindTriggerHost(icon) ?? icon;
        host.MouseEnter -= OnIconHostMouseEnter;
        host.MouseEnter += OnIconHostMouseEnter;
    }

    private static FrameworkElement? FindTriggerHost(DependencyObject icon)
    {
        var cur = VisualTreeHelper.GetParent(icon);
        while (cur is not null)
        {
            if (cur is ButtonBase or Border) return cur as FrameworkElement;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static void OnIconHostMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (CurrentMode != MotionMode.Full || sender is not DependencyObject host) return;
        foreach (var icon in FindVisualChildren<FrameworkElement>(host).Where(GetIconJump))
        {
            var tg = EnsureTransformGroup(icon);
            var trans = (TranslateTransform)tg.Children[1];
            var anim = new DoubleAnimationUsingKeyFrames();
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(-3.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)), EaseEnter));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), EaseJump));
            trans.BeginAnimation(TranslateTransform.YProperty, anim);
        }
    }

    // -------------------------------------------------------------------------
    // 4. PageTransition (animates ContentControl incoming page after Loaded)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty PageTransitionProperty = DependencyProperty.RegisterAttached(
        "PageTransition", typeof(object), typeof(Motion), new PropertyMetadata(null, OnPageTransitionChanged));
    public static void SetPageTransition(DependencyObject target, object? value) => target.SetValue(PageTransitionProperty, value);
    public static object? GetPageTransition(DependencyObject target) => target.GetValue(PageTransitionProperty);

    private static void OnPageTransitionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement host || e.NewValue is null) return;
        EnsureTransformGroup(host);

        if (CurrentMode == MotionMode.Off)
        {
            host.Opacity = 1;
            AnimateScaleAndTranslate(host, 1, 1, 0, 0, 0);
            return;
        }

        // Wait until the new content is measured and Loaded (DispatcherPriority.Loaded)
        host.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (CurrentMode == MotionMode.Off) return;
            var tg = EnsureTransformGroup(host);
            var trans = (TranslateTransform)tg.Children[1];

            if (CurrentMode == MotionMode.Reduced)
            {
                host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = EaseEnter });
                trans.BeginAnimation(TranslateTransform.YProperty, null);
                trans.Y = 0;
            }
            else
            {
                host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseEnter });
                trans.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseEnter });
            }
        });
    }

    // -------------------------------------------------------------------------
    // 5. StaggerChildren (row / card stagger on Loaded)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty StaggerChildrenProperty = DependencyProperty.RegisterAttached(
        "StaggerChildren", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnStaggerChanged));
    public static void SetStaggerChildren(DependencyObject target, bool value) => target.SetValue(StaggerChildrenProperty, value);
    public static bool GetStaggerChildren(DependencyObject target) => (bool)target.GetValue(StaggerChildrenProperty);

    private static void OnStaggerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel panel) return;
        panel.Loaded -= OnStaggerLoaded;
        if ((bool)e.NewValue) panel.Loaded += OnStaggerLoaded;
    }

    private static void OnStaggerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Panel panel) PlayStagger(panel);
    }

    public static void PlayStagger(Panel panel)
    {
        if (CurrentMode != MotionMode.Full) return;
        panel.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var count = Math.Min(panel.Children.Count, 8);
            for (int i = 0; i < count; i++)
            {
                if (panel.Children[i] is not FrameworkElement child || child.Visibility != Visibility.Visible) continue;
                var tg = EnsureTransformGroup(child);
                var trans = (TranslateTransform)tg.Children[1];
                var delay = TimeSpan.FromMilliseconds(i * 28);
                var dur = TimeSpan.FromMilliseconds(180);

                child.Opacity = 0;
                trans.Y = 8;

                child.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = delay, EasingFunction = EaseEnter });
                trans.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, dur) { BeginTime = delay, EasingFunction = EaseEnter });
            }
        });
    }

    // -------------------------------------------------------------------------
    // 6. CountUp (animates TextBlock number from 0 -> target on Loaded & value change)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty CountUpValueProperty = DependencyProperty.RegisterAttached(
        "CountUpValue", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnCountUpChanged));
    public static void SetCountUpValue(DependencyObject target, double value) => target.SetValue(CountUpValueProperty, value);
    public static double GetCountUpValue(DependencyObject target) => (double)target.GetValue(CountUpValueProperty);

    public static readonly DependencyProperty CountUpFormatProperty = DependencyProperty.RegisterAttached(
        "CountUpFormat", typeof(string), typeof(Motion), new PropertyMetadata("N0"));
    public static void SetCountUpFormat(DependencyObject target, string value) => target.SetValue(CountUpFormatProperty, value);
    public static string GetCountUpFormat(DependencyObject target) => (string)target.GetValue(CountUpFormatProperty);

    public static readonly DependencyProperty ReplayNonceProperty = DependencyProperty.RegisterAttached(
        "ReplayNonce", typeof(int), typeof(Motion), new PropertyMetadata(0, OnReplayNonceChanged));
    public static void SetReplayNonce(DependencyObject target, int value) => target.SetValue(ReplayNonceProperty, value);
    public static int GetReplayNonce(DependencyObject target) => (int)target.GetValue(ReplayNonceProperty);

    private static readonly DependencyProperty AnimatedCounterProperty = DependencyProperty.RegisterAttached(
        "AnimatedCounter", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnAnimatedCounterChanged));

    private static void OnCountUpChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Loaded -= OnCountUpLoaded;
        tb.Loaded += OnCountUpLoaded;
        if (tb.IsLoaded) StartCountUp(tb);
    }

    private static void OnCountUpLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb)
            tb.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => StartCountUp(tb));
    }

    private static void OnReplayNonceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock tb && tb.IsLoaded) StartCountUp(tb);
        else if (d is FrameworkElement el && el.IsLoaded && GetAnimateBar(el)) StartBarGrowth(el);
    }

    public static void StartCountUp(TextBlock tb)
    {
        var target = GetCountUpValue(tb);
        if (CurrentMode != MotionMode.Full || target <= 0)
        {
            tb.BeginAnimation(AnimatedCounterProperty, null);
            tb.SetValue(AnimatedCounterProperty, target);
            tb.Text = target.ToString(GetCountUpFormat(tb), CultureInfo.CurrentCulture);
            return;
        }

        tb.BeginAnimation(AnimatedCounterProperty, new DoubleAnimation(0, target, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = EaseEnter
        });
    }

    private static void OnAnimatedCounterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock tb)
        {
            var fmt = GetCountUpFormat(tb);
            tb.Text = ((double)e.NewValue).ToString(fmt, CultureInfo.CurrentCulture);
        }
    }

    // -------------------------------------------------------------------------
    // 7. AnimateBar (smooth ScaleX 0 -> 1 growth on Loaded; kept in Reduced mode!)
    // -------------------------------------------------------------------------
    public static readonly DependencyProperty AnimateBarProperty = DependencyProperty.RegisterAttached(
        "AnimateBar", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnAnimateBarChanged));
    public static void SetAnimateBar(DependencyObject target, bool value) => target.SetValue(AnimateBarProperty, value);
    public static bool GetAnimateBar(DependencyObject target) => (bool)target.GetValue(AnimateBarProperty);

    private static void OnAnimateBarChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement bar) return;
        bar.Loaded -= OnBarLoaded;
        if ((bool)e.NewValue)
        {
            EnsureTransformGroup(bar, 0, 0.5);
            bar.Loaded += OnBarLoaded;
            if (bar.IsLoaded) StartBarGrowth(bar);
        }
    }

    private static void OnBarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement bar)
            bar.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => StartBarGrowth(bar));
    }

    public static void StartBarGrowth(FrameworkElement bar)
    {
        var tg = EnsureTransformGroup(bar, 0, 0.5);
        var scale = (ScaleTransform)tg.Children[0];
        if (CurrentMode == MotionMode.Off)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.ScaleX = 1;
            return;
        }
        var ms = CurrentMode == MotionMode.Reduced ? 200 : 340;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = EaseEnter
        });
    }

    // -------------------------------------------------------------------------
    // 8. Nav-indicator slide helper
    // -------------------------------------------------------------------------
    public static void SlideNavIndicator(FrameworkElement indicator, FrameworkElement? activeButton, FrameworkElement container)
    {
        if (activeButton is null || !activeButton.IsVisible)
        {
            indicator.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var top = activeButton.TransformToAncestor(container).Transform(new Point(0, 0)).Y + 7;
            var height = Math.Max(14, activeButton.ActualHeight - 14);
            indicator.Height = height;
            indicator.Visibility = Visibility.Visible;

            var tg = EnsureTransformGroup(indicator, 0.5, 0.5);
            var trans = (TranslateTransform)tg.Children[1];
            if (CurrentMode != MotionMode.Full || Math.Abs(trans.Y) < 0.1 && indicator.Tag is null)
            {
                indicator.Tag = "init";
                trans.BeginAnimation(TranslateTransform.YProperty, null);
                trans.Y = top;
                return;
            }
            indicator.Tag = "init";
            trans.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(top, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = EaseEnter
            });
        }
        catch
        {
            indicator.Visibility = Visibility.Collapsed;
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var sub in FindVisualChildren<T>(child)) yield return sub;
        }
    }
}

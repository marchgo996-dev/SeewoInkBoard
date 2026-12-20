using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SeewoInkBoard.Services;

/// <summary>
/// 全局统一窗口与悬浮面板动效助手：纯 GPU 合成（Opacity + Scale + TranslateY），60/120FPS 零卡顿。
/// </summary>
public static class WindowMotionHelper
{
    private static readonly IEasingFunction EaseOutQuart = new QuarticEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseOutCubic = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseInCubic = new CubicEase { EasingMode = EasingMode.EaseIn };
    private static readonly IEasingFunction EaseOutBack = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 };
    private static readonly IEasingFunction EaseOutBackSoft = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 };

    /// <summary>
    /// 为窗口根节点挂载加载入场动效（柔和淡入 + 轻微弹性上浮/回弹）。
    /// </summary>
    public static void AttachEntranceAnimation(Window window, bool useScale = true, double slideY = 14.0, int durationMs = 240)
    {
        window.Loaded += (_, _) =>
        {
            if (window.Content is not FrameworkElement root)
                return;

            AnimateContainerIn(root, useScale, slideY, durationMs);
        };
    }

    /// <summary>
    /// 直接对容器元素执行弹性入场动画（Opacity + Scale + TranslateY）。
    /// </summary>
    public static void AnimateContainerIn(FrameworkElement root, bool useScale = true, double slideY = 12.0, int durationMs = 230)
    {
        root.BeginAnimation(UIElement.OpacityProperty, null);
        root.Opacity = 1.0;

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        root.RenderTransformOrigin = new Point(0.5, 0.5);
        root.RenderTransform = group;

        var dur = TimeSpan.FromMilliseconds(Math.Max(120, durationMs));
        root.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(120, durationMs - 55)))
            {
                EasingFunction = EaseOutCubic,
                FillBehavior = FillBehavior.Stop
            });

        if (useScale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.90, 1.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.90, 1.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
        }

        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slideY, 0.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
    }

    /// <summary>
    /// 悬浮弹出层与套索气泡弹性伸出动效（淡入 + 回弹上浮 + 轻微缩放）。
    /// </summary>
    public static void AnimatePopoverIn(UIElement el, double slideY = 10.0, int durationMs = 215)
    {
        el.BeginAnimation(UIElement.OpacityProperty, null);
        el.Opacity = 1.0;
        var dur = TimeSpan.FromMilliseconds(Math.Max(100, durationMs));
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(90, durationMs - 45)))
            {
                EasingFunction = EaseOutCubic,
                FillBehavior = FillBehavior.Stop
            });

        TranslateTransform? tt = el.RenderTransform as TranslateTransform;
        ScaleTransform? st = el.RenderTransform as ScaleTransform;
        if (el.RenderTransform is TransformGroup tg)
        {
            foreach (var child in tg.Children)
            {
                if (child is TranslateTransform foundT && tt == null)
                    tt = foundT;
                else if (child is ScaleTransform foundS && st == null)
                    st = foundS;
            }
        }

        if (st != null)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.91, 1.0, dur) { EasingFunction = EaseOutBack, FillBehavior = FillBehavior.Stop });
            st.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.91, 1.0, dur) { EasingFunction = EaseOutBack, FillBehavior = FillBehavior.Stop });
        }

        if (tt != null)
        {
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(slideY, 0.0, dur) { EasingFunction = EaseOutBack, FillBehavior = FillBehavior.Stop });
        }
    }

    /// <summary>
    /// 套索次级抽屉/内联条轻量弹性伸出。
    /// </summary>
    public static void AnimateSubPanelFade(UIElement el, int durationMs = 175)
    {
        var dur = TimeSpan.FromMilliseconds(Math.Max(90, durationMs));
        if (el is FrameworkElement root)
        {
            root.RenderTransformOrigin = new Point(0.5, 0.0);
            var scale = new ScaleTransform(1.0, 1.0);
            root.RenderTransform = scale;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.92, 1.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.88, 1.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
        }

        el.BeginAnimation(UIElement.OpacityProperty, null);
        el.Opacity = 1.0;
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(80, durationMs - 30)))
            {
                EasingFunction = EaseOutCubic,
                FillBehavior = FillBehavior.Stop
            });
    }

    /// <summary>
    /// 类似 PPT 平滑切换的通用弹性过渡动效：淡入 + 位移滑入 + 微缩放回弹，使用 FillBehavior.Stop 绝不锁定 Transform。
    /// </summary>
    public static void AnimateMorphTransition(FrameworkElement target, double slideX = 0.0, double slideY = 10.0, double fromScale = 0.96, int durationMs = 240)
    {
        var dur = TimeSpan.FromMilliseconds(Math.Max(90, durationMs));
        var fadeDur = TimeSpan.FromMilliseconds(Math.Max(90, durationMs - 40));

        target.BeginAnimation(UIElement.OpacityProperty, null);
        target.Opacity = 1.0;
        target.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, fadeDur)
            {
                EasingFunction = EaseOutCubic,
                FillBehavior = FillBehavior.Stop
            });

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        target.RenderTransformOrigin = new Point(0.5, 0.5);
        target.RenderTransform = group;

        if (Math.Abs(fromScale - 1.0) > 0.001)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
        }

        if (Math.Abs(slideX) > 0.1)
        {
            translate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(slideX, 0.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
        }

        if (Math.Abs(slideY) > 0.1)
        {
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(slideY, 0.0, dur) { EasingFunction = EaseOutBackSoft, FillBehavior = FillBehavior.Stop });
        }
    }

    /// <summary>
    /// 通用弹性伸出动画（用于侧边栏、悬浮条、次级工具组等展开）。
    /// </summary>
    public static void AnimateExtendIn(
        FrameworkElement target,
        double fromX,
        double fromY,
        double fromScaleX = 0.92,
        double fromScaleY = 0.92,
        int durationMs = 240,
        double backAmplitude = 0.30)
    {
        var dur = TimeSpan.FromMilliseconds(Math.Max(90, durationMs));
        var fadeDur = TimeSpan.FromMilliseconds(Math.Max(80, (int)(durationMs * 0.68)));
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = backAmplitude };

        target.BeginAnimation(UIElement.OpacityProperty, null);
        target.Opacity = 1.0;
        target.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, fadeDur)
            {
                EasingFunction = EaseOutCubic,
                FillBehavior = FillBehavior.Stop
            });

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        target.RenderTransform = group;

        if (Math.Abs(fromScaleX - 1.0) > 0.001)
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(fromScaleX, 1.0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        if (Math.Abs(fromScaleY - 1.0) > 0.001)
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(fromScaleY, 1.0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        if (Math.Abs(fromX) > 0.1)
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0.0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        if (Math.Abs(fromY) > 0.1)
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0.0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    /// <summary>
    /// 通用收回动画（用于弹出层、侧边栏、悬浮条等收起，完成后回调）。
    /// </summary>
    public static void AnimateRetractOut(
        FrameworkElement target,
        double toX,
        double toY,
        double toScaleX = 0.92,
        double toScaleY = 0.92,
        int durationMs = 145,
        Action? onCompleted = null)
    {
        var dur = TimeSpan.FromMilliseconds(Math.Max(60, durationMs));

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        target.RenderTransform = group;

        var fade = new DoubleAnimation(target.Opacity, 0.0, dur)
        {
            EasingFunction = EaseInCubic,
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) => onCompleted?.Invoke();
        target.BeginAnimation(UIElement.OpacityProperty, fade);

        if (Math.Abs(toScaleX - 1.0) > 0.001)
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, toScaleX, dur) { EasingFunction = EaseInCubic, FillBehavior = FillBehavior.Stop });
        if (Math.Abs(toScaleY - 1.0) > 0.001)
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, toScaleY, dur) { EasingFunction = EaseInCubic, FillBehavior = FillBehavior.Stop });
        if (Math.Abs(toX) > 0.1)
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, toX, dur) { EasingFunction = EaseInCubic, FillBehavior = FillBehavior.Stop });
        if (Math.Abs(toY) > 0.1)
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, toY, dur) { EasingFunction = EaseInCubic, FillBehavior = FillBehavior.Stop });
    }
}

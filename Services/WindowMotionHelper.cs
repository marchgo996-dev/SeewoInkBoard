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

    /// <summary>
    /// 为窗口根节点挂载加载入场动效（柔和淡入 + 轻微上浮/回弹）。
    /// </summary>
    public static void AttachEntranceAnimation(Window window, bool useScale = true, double slideY = 14.0, int durationMs = 210)
    {
        window.Loaded += (_, _) =>
        {
            if (window.Content is not FrameworkElement root)
                return;

            AnimateContainerIn(root, useScale, slideY, durationMs);
        };
    }

    /// <summary>
    /// 直接对容器元素执行入场动画（Opacity + Scale + TranslateY）。
    /// </summary>
    public static void AnimateContainerIn(FrameworkElement root, bool useScale = true, double slideY = 12.0, int durationMs = 200)
    {
        root.Opacity = 0;

        var scale = new ScaleTransform(useScale ? 0.94 : 1.0, useScale ? 0.94 : 1.0);
        var translate = new TranslateTransform(0, slideY);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        root.RenderTransformOrigin = new Point(0.5, 0.5);
        root.RenderTransform = group;

        var dur = TimeSpan.FromMilliseconds(durationMs);
        root.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(140, durationMs - 20)))
            {
                EasingFunction = EaseOutCubic
            });

        if (useScale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = EaseOutQuart });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = EaseOutQuart });
        }

        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slideY, 0.0, dur) { EasingFunction = EaseOutQuart });
    }

    /// <summary>
    /// 悬浮弹出层与套索气泡平滑出现动效（淡入 + 上浮）。
    /// </summary>
    public static void AnimatePopoverIn(UIElement el, double slideY = 10.0, int durationMs = 190)
    {
        el.Opacity = 0;
        var dur = TimeSpan.FromMilliseconds(durationMs);
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = EaseOutCubic });

        TranslateTransform? tt = el.RenderTransform as TranslateTransform;
        if (tt == null && el.RenderTransform is TransformGroup tg)
        {
            foreach (var child in tg.Children)
            {
                if (child is TranslateTransform found)
                {
                    tt = found;
                    break;
                }
            }
        }

        if (tt != null)
        {
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(slideY, 0.0, dur) { EasingFunction = EaseOutQuart });
        }
    }

    /// <summary>
    /// 套索次级抽屉/内联条轻量淡入。
    /// </summary>
    public static void AnimateSubPanelFade(UIElement el, int durationMs = 145)
    {
        if (el is FrameworkElement root)
        {
            root.RenderTransformOrigin = new Point(0.5, 0.0);
            var scale = new ScaleTransform(0.96, 0.96);
            root.RenderTransform = scale;
            var duration = TimeSpan.FromMilliseconds(durationMs);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.96, 1.0, duration) { EasingFunction = EaseOutQuart });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.96, 1.0, duration) { EasingFunction = EaseOutQuart });
        }

        el.Opacity = 0;
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = EaseOutCubic });
    }

    /// <summary>
    /// 类似 PPT 平滑切换的通用过渡动效：淡入 + 位移滑入 + 微缩放落位，使用 FillBehavior.Stop 绝不锁定 Transform。
    /// </summary>
    public static void AnimateMorphTransition(FrameworkElement target, double slideX = 0.0, double slideY = 10.0, double fromScale = 0.98, int durationMs = 230)
    {
        var dur = TimeSpan.FromMilliseconds(Math.Max(90, durationMs));
        var fadeDur = TimeSpan.FromMilliseconds(Math.Max(90, durationMs - 20));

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
                new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = EaseOutQuart, FillBehavior = FillBehavior.Stop });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = EaseOutQuart, FillBehavior = FillBehavior.Stop });
        }

        if (Math.Abs(slideX) > 0.1)
        {
            translate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(slideX, 0.0, dur) { EasingFunction = EaseOutQuart, FillBehavior = FillBehavior.Stop });
        }

        if (Math.Abs(slideY) > 0.1)
        {
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(slideY, 0.0, dur) { EasingFunction = EaseOutQuart, FillBehavior = FillBehavior.Stop });
        }
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SeewoInkBoard.Services;

/// <summary>
/// 触屏优先的上下滑动调值行为：
/// - 所有数字输入框（TextBox）按住上下滑动即可增减数值（上滑增大、下滑减小），轻点仍可输入
/// - 所有滑块（Slider）与数值标签支持上下滑动微调，并关闭系统长按右键圆圈干扰
/// </summary>
public static class TouchNumericDrag
{
    public static void AttachToWindow(Window window)
    {
        Stylus.SetIsPressAndHoldEnabled(window, false);
        window.Loaded += (_, _) => AttachToTree(window);
        if (window.IsLoaded)
            AttachToTree(window);
    }

    public static void AttachToTree(DependencyObject root)
    {
        var sliders = new List<Slider>();
        var textBoxes = new List<TextBox>();
        CollectControls(root, sliders, textBoxes);

        foreach (var slider in sliders)
            AttachVerticalSwipeToSlider(slider);

        foreach (var tb in textBoxes)
        {
            if (double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                AttachVerticalSwipeToTextBox(tb);
        }
    }

    private static void CollectControls(DependencyObject parent, List<Slider> sliders, List<TextBox> textBoxes)
    {
        if (parent is Slider s) sliders.Add(s);
        else if (parent is TextBox tb) textBoxes.Add(tb);

        int count = VisualTreeHelper.GetChildrenCount(parent);
        if (count > 0)
        {
            for (int i = 0; i < count; i++)
                CollectControls(VisualTreeHelper.GetChild(parent, i), sliders, textBoxes);
            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(parent))
        {
            if (child is DependencyObject d)
                CollectControls(d, sliders, textBoxes);
        }
    }

    private static void AttachVerticalSwipeToSlider(Slider slider)
    {
        if (slider.Tag is string tag && tag.Contains("__touch_swipe_bound"))
            return;

        Stylus.SetIsPressAndHoldEnabled(slider, false);

        // 在滑块上支持上下滑动同步调值（上滑增、下滑减），同时保留原本左右拖动
        bool isVerticalSwiping = false;
        Point startPt = default;
        double startVal = 0;

        slider.PreviewMouseLeftButtonDown += (_, e) =>
        {
            startPt = e.GetPosition(slider);
            startVal = slider.Value;
            isVerticalSwiping = false;
        };
        slider.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            Point cur = e.GetPosition(slider);
            double dx = Math.Abs(cur.X - startPt.X);
            double dy = startPt.Y - cur.Y; // 上滑为正
            if (!isVerticalSwiping && Math.Abs(dy) > 10 && Math.Abs(dy) > dx * 1.35)
                isVerticalSwiping = true;

            if (isVerticalSwiping)
            {
                double range = Math.Max(0.001, slider.Maximum - slider.Minimum);
                double deltaVal = (dy / 160.0) * range;
                double next = Math.Clamp(startVal + deltaVal, slider.Minimum, slider.Maximum);
                if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
                    next = Math.Round(next / slider.TickFrequency) * slider.TickFrequency;
                slider.Value = Math.Clamp(next, slider.Minimum, slider.Maximum);
                e.Handled = true;
            }
        };
        slider.PreviewMouseLeftButtonUp += (_, _) => isVerticalSwiping = false;
    }

    private static void AttachVerticalSwipeToTextBox(TextBox tb)
    {
        Stylus.SetIsPressAndHoldEnabled(tb, false);
        tb.Cursor = Cursors.SizeNS;
        tb.ToolTip ??= "上下滑动调整数值，轻点可直接输入";

        bool isDragging = false;
        bool moved = false;
        Point startPt = default;
        double startVal = 0;
        bool isInteger = true;

        tb.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out startVal))
                return;
            isInteger = !tb.Text.Contains('.');
            startPt = e.GetPosition(tb);
            isDragging = true;
            moved = false;
        };

        tb.PreviewMouseMove += (_, e) =>
        {
            if (!isDragging || e.LeftButton != MouseButtonState.Pressed)
                return;

            Point cur = e.GetPosition(tb);
            double dy = startPt.Y - cur.Y; // 上滑增大，下滑减小
            if (!moved && Math.Abs(dy) > 6.0)
            {
                moved = true;
                tb.CaptureMouse();
            }

            if (moved)
            {
                double step = isInteger ? 1.0 : 0.5;
                double next = startVal + Math.Round(dy / 12.0) * step;
                tb.Text = isInteger
                    ? ((int)Math.Round(next)).ToString(CultureInfo.InvariantCulture)
                    : next.ToString("0.0", CultureInfo.InvariantCulture);
                e.Handled = true;
            }
        };

        tb.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (isDragging)
            {
                isDragging = false;
                if (moved)
                {
                    tb.ReleaseMouseCapture();
                    e.Handled = true;
                }
            }
        };
    }
}

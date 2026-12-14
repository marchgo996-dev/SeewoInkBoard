using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SeewoInkBoard.Services;

/// <summary>
/// 触屏/鼠标拖拽垂直滚动辅助器：
/// 让设置页与所有弹出二级菜单都支持像手机/平板一样直接按住上下拖动滑动（不与 Slider 冲突，拖动后自动拦截误触点击）
/// </summary>
public static class TouchScrollHelper
{
    private sealed class DragState
    {
        public bool IsPressed;
        public bool IsDragging;
        public Point StartPoint;
        public double StartOffset;
    }

    private static readonly DependencyProperty IsAttachedProperty =
        DependencyProperty.RegisterAttached("IsAttached", typeof(bool), typeof(TouchScrollHelper), new PropertyMetadata(false));

    private static readonly DependencyProperty DragStateProperty =
        DependencyProperty.RegisterAttached("DragState", typeof(DragState), typeof(TouchScrollHelper), new PropertyMetadata(null));

    private static bool _suppressNextClick;

    public static void AttachToTree(DependencyObject root)
    {
        if (root == null) return;
        if (root is ScrollViewer sv)
            Attach(sv);

        int count = VisualTreeHelper.GetChildrenCount(root);
        if (count == 0 && root is ContentControl cc && cc.Content is DependencyObject contentDep)
        {
            AttachToTree(contentDep);
            return;
        }
        if (count == 0 && root is Decorator dec && dec.Child != null)
        {
            AttachToTree(dec.Child);
            return;
        }
        if (count == 0 && root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
                AttachToTree(child);
            return;
        }

        for (int i = 0; i < count; i++)
            AttachToTree(VisualTreeHelper.GetChild(root, i));
    }

    public static void Attach(ScrollViewer sv)
    {
        sv.PanningMode = PanningMode.VerticalOnly;
        sv.IsDeferredScrollingEnabled = false;
        sv.IsManipulationEnabled = true;

        if ((bool)sv.GetValue(IsAttachedProperty))
            return;

        sv.SetValue(IsAttachedProperty, true);
        var state = new DragState();
        sv.SetValue(DragStateProperty, state);

        sv.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (IsInteractiveInput(e.OriginalSource as DependencyObject))
                return;
            state.IsPressed = true;
            state.IsDragging = false;
            state.StartPoint = e.GetPosition(sv);
            state.StartOffset = sv.VerticalOffset;
        };

        sv.PreviewMouseMove += (s, e) =>
        {
            if (!state.IsPressed) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                state.IsPressed = false;
                state.IsDragging = false;
                return;
            }

            Point cur = e.GetPosition(sv);
            double dy = cur.Y - state.StartPoint.Y;
            if (!state.IsDragging && Math.Abs(dy) > 6.5)
            {
                state.IsDragging = true;
                sv.CaptureMouse();
            }

            if (state.IsDragging)
            {
                sv.ScrollToVerticalOffset(Math.Clamp(state.StartOffset - dy, 0, sv.ScrollableHeight));
                e.Handled = true;
            }
        };

        sv.PreviewMouseLeftButtonUp += (s, e) =>
        {
            if (!state.IsPressed) return;
            bool wasDragging = state.IsDragging;
            state.IsPressed = false;
            state.IsDragging = false;
            if (sv.IsMouseCaptured)
                sv.ReleaseMouseCapture();
            if (wasDragging)
            {
                _suppressNextClick = true;
                e.Handled = true;
                sv.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => _suppressNextClick = false);
            }
        };

        sv.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, ev) =>
        {
            if (_suppressNextClick)
            {
                ev.Handled = true;
                _suppressNextClick = false;
            }
        }), handledEventsToo: false);
    }

    private static bool IsInteractiveInput(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Slider or Thumb or ScrollBar or TextBox or PasswordBox)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
}

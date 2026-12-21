using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SeewoInkBoard.Services;

/// <summary>
/// 全窗口触屏增强与数值滑动行为（适配 Win10 / Win11 希沃/鸿合交互大屏）：
/// - 全局禁用长按右键圆圈、触控轻拂手势（Flicks）与系统触控水波纹，杜绝吃首笔与延迟
/// - 所有 ScrollViewer 自动启用手指惯性滑动（PanningMode）
/// - 所有数字输入框（TextBox）与滑块（Slider）支持上下滑动调值
/// - 安全窗口拖动（SafeDragMove）与 Win10/Win11 原生屏幕触控键盘唤起（ITipInvocation + TabTip/osk 兜底）
/// </summary>
public static class TouchNumericDrag
{
    public static void DisableSystemTouchInterference(DependencyObject target)
    {
        Stylus.SetIsPressAndHoldEnabled(target, false);
        Stylus.SetIsFlicksEnabled(target, false);
        Stylus.SetIsTapFeedbackEnabled(target, false);
        Stylus.SetIsTouchFeedbackEnabled(target, false);
    }

    public static void AttachToWindow(Window window)
    {
        DisableSystemTouchInterference(window);
        AttachDirectTouchButtonTap(window);
        window.Loaded += (_, _) => AttachToTree(window);
        if (window.IsLoaded)
            AttachToTree(window);
    }

    private sealed class TouchTapState
    {
        public required ButtonBase Button;
        public Point DownScreenPos;
        public long DownTick;
        public ScrollViewer? ScrollViewer;
        public double StartVerticalOffset;
        public double StartHorizontalOffset;
    }

    private static readonly ConditionalWeakTable<Window, Dictionary<int, TouchTapState>> WindowTouchTapStates = new();
    private static readonly ConditionalWeakTable<Window, StrongBox<long>> WindowLastTouchTapTicks = new();
    private static readonly ConditionalWeakTable<ButtonBase, StrongBox<long>> ButtonTouchDedupTicks = new();
    private static readonly ConditionalWeakTable<ButtonBase, Func<int>> TouchLongPressDelays = new();
    private static readonly ConditionalWeakTable<Slider, object> BoundSwipeSliders = new();

    public static bool IsRecentDirectTouchTap(Window window, int windowMs = 240)
    {
        if (!WindowLastTouchTapTicks.TryGetValue(window, out var box))
            return false;
        return Environment.TickCount64 - box.Value <= windowMs;
    }

    public static void SetTouchLongPressDelay(ButtonBase button, Func<int> delayProvider)
    {
        TouchLongPressDelays.Remove(button);
        TouchLongPressDelays.Add(button, delayProvider);
    }

    private sealed class TouchSliderDragState
    {
        public required Point StartPoint { get; init; }
        public required double StartValue { get; init; }
        public bool IsVerticalSwipe { get; set; }
        public bool HasMoved { get; set; }
    }

    private static void AttachDirectTouchButtonTap(Window window)
    {
        if (WindowTouchTapStates.TryGetValue(window, out _))
            return;

        var tracked = new Dictionary<int, TouchTapState>();
        WindowTouchTapStates.Add(window, tracked);

        window.PreviewTouchDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject src)
                return;

            var btn = FindTapTargetButton(src);
            if (btn == null || !btn.IsEnabled || !btn.IsVisible)
                return;

            var sv = FindAncestorScrollViewer(btn);
            tracked[e.TouchDevice.Id] = new TouchTapState
            {
                Button = btn,
                DownScreenPos = e.GetTouchPoint(window).Position,
                DownTick = Environment.TickCount64,
                ScrollViewer = sv,
                StartVerticalOffset = sv?.VerticalOffset ?? 0,
                StartHorizontalOffset = sv?.HorizontalOffset ?? 0
            };
        };

        window.PreviewTouchUp += (_, e) =>
        {
            int id = e.TouchDevice.Id;
            if (!tracked.Remove(id, out var state))
                return;

            long elapsed = Environment.TickCount64 - state.DownTick;
            // 长按色块由控件自己的计时器处理，其余按钮保留原有触控去抖阈值。
            long longPressThreshold = TouchLongPressDelays.TryGetValue(state.Button, out var delayProvider)
                ? Math.Clamp(delayProvider(), 250, 1200)
                : 390;
            if (elapsed >= longPressThreshold)
                return;

            var btn = state.Button;
            if (!btn.IsEnabled || !btn.IsVisible)
                return;

            if (state.ScrollViewer != null &&
                (Math.Abs(state.ScrollViewer.VerticalOffset - state.StartVerticalOffset) > 2.5 ||
                 Math.Abs(state.ScrollViewer.HorizontalOffset - state.StartHorizontalOffset) > 2.5))
                return;

            Point upWin = e.GetTouchPoint(window).Position;
            Vector move = upWin - state.DownScreenPos;
            double maxMove = state.ScrollViewer != null ? 24.0 : 32.0;
            if (move.Length > maxMove)
                return;

            Point ptInBtn = e.GetTouchPoint(btn).Position;
            Rect hitRect = new(-12, -12, btn.ActualWidth + 24, btn.ActualHeight + 24);
            if (!hitRect.Contains(ptInBtn))
                return;

            if (Mouse.Captured is DependencyObject cap && (ReferenceEquals(cap, btn) || IsDescendantOf(cap, btn)))
                Mouse.Capture(null);

            // 标记刚刚通过触控直接触发，屏蔽 WPF 随后延迟补发的合成鼠标事件（杜绝双触发/吞点击）
            MarkButtonTouchInvoked(btn);
            WindowLastTouchTapTicks.GetOrCreateValue(window).Value = Environment.TickCount64;
            e.Handled = true;
            InvokeButtonDirect(btn);
        };

        window.LostTouchCapture += (_, e) => tracked.Remove(e.TouchDevice.Id);

        window.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.StylusDevice != null && e.OriginalSource is DependencyObject src)
            {
                var btn = FindTapTargetButton(src);
                if ((btn != null && IsWithinTouchDedupWindow(btn)) || IsRecentDirectTouchTap(window, 450))
                {
                    if (Mouse.Captured is DependencyObject cap && (cap is ButtonBase || FindTapTargetButton(cap) != null))
                        Mouse.Capture(null);
                    e.Handled = true;
                }
            }
        };

        window.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.StylusDevice != null && e.OriginalSource is DependencyObject src)
            {
                var btn = FindTapTargetButton(src);
                if ((btn != null && IsWithinTouchDedupWindow(btn)) || IsRecentDirectTouchTap(window, 450))
                {
                    if (Mouse.Captured is DependencyObject cap && (cap is ButtonBase || FindTapTargetButton(cap) != null))
                        Mouse.Capture(null);
                    e.Handled = true;
                }
            }
        };
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject? current)
    {
        while (current != null)
        {
            if (current is ScrollViewer sv)
                return sv;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        var current = node;
        while (current != null)
        {
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private static ButtonBase? FindTapTargetButton(DependencyObject? current)
    {
        ButtonBase? found = null;
        while (current != null)
        {
            if (current is Slider || current is ScrollBar || current is TextBoxBase ||
                current is Thumb || current is RepeatButton || current is ComboBox)
                return null;

            if (found == null && current is ButtonBase btn)
                found = btn;

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return found;
    }

    private static void MarkButtonTouchInvoked(ButtonBase btn)
    {
        var box = ButtonTouchDedupTicks.GetOrCreateValue(btn);
        box.Value = Environment.TickCount64;
    }

    private static bool IsWithinTouchDedupWindow(ButtonBase btn)
    {
        if (!ButtonTouchDedupTicks.TryGetValue(btn, out var box))
            return false;
        return Environment.TickCount64 - box.Value <= 500;
    }

    private static void InvokeButtonDirect(ButtonBase btn)
    {
        try
        {
            if (btn is RadioButton rb)
            {
                var peer = new RadioButtonAutomationPeer(rb);
                if (peer.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider sel)
                {
                    sel.Select();
                    return;
                }
            }
            if (btn is ToggleButton tb)
            {
                var peer = new ToggleButtonAutomationPeer(tb);
                if (peer.GetPattern(PatternInterface.Toggle) is IToggleProvider tog)
                {
                    tog.Toggle();
                    return;
                }
            }
            if (btn is Button b)
            {
                var peer = new ButtonAutomationPeer(b);
                if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider inv)
                {
                    inv.Invoke();
                    return;
                }
            }
        }
        catch { }

        RaiseClickAndCommand(btn);
    }

    private static void RaiseClickAndCommand(ButtonBase btn)
    {
        btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btn));
        if (btn.Command is RoutedCommand routed)
        {
            IInputElement target = btn.CommandTarget ?? btn;
            if (routed.CanExecute(btn.CommandParameter, target))
                routed.Execute(btn.CommandParameter, target);
        }
        else if (btn.Command != null && btn.Command.CanExecute(btn.CommandParameter))
        {
            btn.Command.Execute(btn.CommandParameter);
        }
    }

    public static void SafeDragMove(Window window, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;
        try
        {
            window.DragMove();
        }
        catch
        {
            // Win10 触屏快速点按标题栏时可能已抬手，忽略 InvalidOperationException
        }
    }

    public static void AttachToTree(DependencyObject root)
    {
        var sliders = new List<Slider>();
        var textBoxes = new List<TextBox>();
        var scrollViewers = new List<ScrollViewer>();
        CollectControls(root, sliders, textBoxes, scrollViewers);

        foreach (var sv in scrollViewers)
            ConfigureTouchScrollViewer(sv);

        foreach (var slider in sliders)
            AttachVerticalSwipeToSlider(slider);

        foreach (var tb in textBoxes)
        {
            DisableSystemTouchInterference(tb);
            if (double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                AttachVerticalSwipeToTextBox(tb);
        }
    }

    private static void ConfigureTouchScrollViewer(ScrollViewer sv)
    {
        DisableSystemTouchInterference(sv);
        if (sv.PanningMode == PanningMode.None)
        {
            bool hEnabled = sv.HorizontalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible;
            bool vEnabled = sv.VerticalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible;
            sv.PanningMode = (hEnabled && vEnabled)
                ? PanningMode.Both
                : (hEnabled ? PanningMode.HorizontalOnly : PanningMode.VerticalOnly);
            sv.PanningDeceleration = 0.0015;
        }
    }

    private static void CollectControls(
        DependencyObject parent,
        List<Slider> sliders,
        List<TextBox> textBoxes,
        List<ScrollViewer> scrollViewers)
    {
        if (parent is Slider s) sliders.Add(s);
        else if (parent is TextBox tb) textBoxes.Add(tb);
        else if (parent is ScrollViewer sv) scrollViewers.Add(sv);

        if (parent is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            if (count > 0)
            {
                for (int i = 0; i < count; i++)
                    CollectControls(VisualTreeHelper.GetChild(parent, i), sliders, textBoxes, scrollViewers);
                return;
            }
        }

        foreach (var child in LogicalTreeHelper.GetChildren(parent))
        {
            if (child is DependencyObject d)
                CollectControls(d, sliders, textBoxes, scrollViewers);
        }
    }

    /// <summary>
    /// 唤起 Windows 10 / Windows 11 原生屏幕触控键盘（优先走 UIHostNoLaunch COM 接口，兼容 Win10 1809+ 免聚焦直呼）
    /// </summary>
    public static bool ShowTouchKeyboard()
    {
        try
        {
            string commonFiles = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            string tabTipPath = Path.Combine(commonFiles, "microsoft shared", "ink", "TabTip.exe");
            if (File.Exists(tabTipPath))
            {
                if (Process.GetProcessesByName("TabTip").Length == 0)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = tabTipPath,
                        UseShellExecute = true
                    });
                    Thread.Sleep(120);
                }

                try
                {
                    var clsid = new Guid("4ce576fa-83dc-4F88-951c-9d0782b4e376");
                    var type = Type.GetTypeFromCLSID(clsid);
                    if (type != null && Activator.CreateInstance(type) is ITipInvocation tip)
                    {
                        tip.Toggle(GetDesktopWindow());
                        Marshal.ReleaseComObject(tip);
                        return true;
                    }
                }
                catch
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = tabTipPath,
                        UseShellExecute = true
                    });
                    return true;
                }
            }
        }
        catch { }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "osk.exe",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    [ComImport]
    [Guid("37c994e7-432b-4834-a2f7-dce1f13b834b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITipInvocation
    {
        void Toggle(IntPtr hwnd);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    private static void AttachVerticalSwipeToSlider(Slider slider)
    {
        if (BoundSwipeSliders.TryGetValue(slider, out _))
            return;
        BoundSwipeSliders.Add(slider, new object());

        Stylus.SetIsPressAndHoldEnabled(slider, false);
        Stylus.SetIsTapFeedbackEnabled(slider, false);
        slider.IsMoveToPointEnabled = true;

        var activeTouchDrags = new Dictionary<int, TouchSliderDragState>();
        slider.IsVisibleChanged += (_, _) =>
        {
            if (!slider.IsVisible)
                activeTouchDrags.Clear();
        };

        slider.PreviewTouchDown += (_, e) =>
        {
            if (activeTouchDrags.Count > 0)
                return;

            if (!e.TouchDevice.Capture(slider, CaptureMode.SubTree))
                return;

            Point start = e.GetTouchPoint(slider).Position;
            activeTouchDrags[e.TouchDevice.Id] = new TouchSliderDragState
            {
                StartPoint = start,
                StartValue = slider.Value
            };

            e.Handled = true;
        };

        slider.PreviewTouchMove += (_, e) =>
        {
            if (!activeTouchDrags.TryGetValue(e.TouchDevice.Id, out var state))
                return;

            Point current = e.GetTouchPoint(slider).Position;
            double dx = Math.Abs(current.X - state.StartPoint.X);
            double dy = state.StartPoint.Y - current.Y;
            state.HasMoved |= dx > 3 || Math.Abs(dy) > 3;
            if (!state.IsVerticalSwipe && Math.Abs(dy) > 10 && Math.Abs(dy) > dx * 1.35)
                state.IsVerticalSwipe = true;

            if (state.IsVerticalSwipe)
            {
                double range = Math.Max(0.001, slider.Maximum - slider.Minimum);
                SetSliderValue(slider, state.StartValue + (dy / 160.0) * range);
            }
            else if (state.HasMoved)
            {
                SetSliderValueFromTouch(slider, current);
            }

            e.Handled = true;
        };

        slider.PreviewTouchUp += (_, e) =>
        {
            if (activeTouchDrags.Remove(e.TouchDevice.Id, out var state))
            {
                if (!state.HasMoved)
                    SetSliderValueFromTouch(slider, e.GetTouchPoint(slider).Position);
                e.TouchDevice.Capture(null);
                e.Handled = true;
            }
        };

        slider.LostTouchCapture += (_, e) => activeTouchDrags.Remove(e.TouchDevice.Id);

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

    private static void SetSliderValueFromTouch(Slider slider, Point point)
    {
        double position;
        slider.ApplyTemplate();
        if (slider.Template.FindName("PART_Track", slider) is Track track && track.ActualWidth > 0 && track.ActualHeight > 0)
        {
            Rect trackBounds = track.TransformToAncestor(slider).TransformBounds(
                new Rect(0, 0, track.ActualWidth, track.ActualHeight));
            double thumbHalfSize = track.Thumb == null
                ? 0
                : (slider.Orientation == Orientation.Horizontal ? track.Thumb.ActualWidth : track.Thumb.ActualHeight) * 0.5;

            if (slider.Orientation == Orientation.Horizontal)
            {
                double usableWidth = Math.Max(1.0, trackBounds.Width - thumbHalfSize * 2.0);
                position = (point.X - trackBounds.Left - thumbHalfSize) / usableWidth;
            }
            else
            {
                double usableHeight = Math.Max(1.0, trackBounds.Height - thumbHalfSize * 2.0);
                position = (trackBounds.Bottom - thumbHalfSize - point.Y) / usableHeight;
            }
        }
        else
        {
            position = slider.Orientation == Orientation.Horizontal
                ? point.X / Math.Max(1.0, slider.ActualWidth)
                : 1.0 - point.Y / Math.Max(1.0, slider.ActualHeight);
        }

        if (slider.IsDirectionReversed)
            position = 1.0 - position;

        SetSliderValue(slider, slider.Minimum + Math.Clamp(position, 0.0, 1.0) * (slider.Maximum - slider.Minimum));
    }

    private static void SetSliderValue(Slider slider, double value)
    {
        double next = Math.Clamp(value, slider.Minimum, slider.Maximum);
        if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
            next = slider.Minimum + Math.Round((next - slider.Minimum) / slider.TickFrequency) * slider.TickFrequency;
        slider.Value = Math.Clamp(next, slider.Minimum, slider.Maximum);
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

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace SeewoInkBoard.Dialogs;

/// <summary>
/// FlipFlow 风格翻页时钟：极简近黑底、暖白大字、六张真实上下分体翻牌。
/// 支持三种模式：当前时钟（12/24 小时制、AM/PM）、正计时秒表（开始/暂停/继续/清零）、倒计时（常用 1/3/5/10/25 分钟，开始/暂停/重置、归零提醒）。
/// 支持全屏（按钮或 F11）：无边框置顶、整块矢量界面等比放大铺满屏幕；Esc 在全屏时先退出全屏，再按一次关闭。
/// </summary>
public partial class FlipClockWindow : Window
{
    private enum ClockMode { Clock, Stopwatch, Countdown }

    private readonly FlipDigitTile[] _tiles;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly CultureInfo _zhCulture = CultureInfo.GetCultureInfo("zh-CN");
    private readonly Stopwatch _timingWatch = new();
    private ClockMode _mode = ClockMode.Clock;
    private bool _use24Hour = true;
    private bool _closed;

    private bool _timingRunning;
    private long _countdownEndTimestamp;
    private double _countdownRemainingMs = 300_000.0;
    private int _countdownPresetSeconds = 300;
    private bool _countdownFinished;

    private bool _isFullscreen;
    private bool _panelOpen;
    private Rect _windowedBounds;
    private WindowState _windowedState = WindowState.Normal;
    private Effect? _windowedRootEffect;

    private static readonly SolidColorBrush ActiveChipBackground = Freeze(new SolidColorBrush(Color.FromRgb(242, 241, 236)));
    private static readonly SolidColorBrush ActiveChipForeground = Freeze(new SolidColorBrush(Color.FromRgb(18, 19, 23)));
    private static readonly SolidColorBrush ActiveChipBorder = Freeze(new SolidColorBrush(Color.FromRgb(242, 241, 236)));
    private static readonly SolidColorBrush InactiveChipBackground = Freeze(new SolidColorBrush(Color.FromRgb(27, 29, 34)));
    private static readonly SolidColorBrush InactiveChipForeground = Freeze(new SolidColorBrush(Color.FromRgb(167, 172, 184)));
    private static readonly SolidColorBrush InactiveChipBorder = Freeze(new SolidColorBrush(Color.FromRgb(51, 54, 64)));
    private static readonly SolidColorBrush PresetSelectedBackground = Freeze(new SolidColorBrush(Color.FromRgb(42, 45, 53)));
    private static readonly SolidColorBrush PresetSelectedForeground = Freeze(new SolidColorBrush(Color.FromRgb(242, 241, 236)));
    private static readonly SolidColorBrush PresetSelectedBorder = Freeze(new SolidColorBrush(Color.FromRgb(110, 116, 130)));
    private static readonly SolidColorBrush StatusIdle = Freeze(new SolidColorBrush(Color.FromRgb(141, 146, 158)));
    private static readonly SolidColorBrush StatusRunning = Freeze(new SolidColorBrush(Color.FromRgb(96, 211, 148)));
    private static readonly SolidColorBrush StatusPaused = Freeze(new SolidColorBrush(Color.FromRgb(214, 179, 106)));
    private static readonly SolidColorBrush StatusFinished = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush FullscreenWindowBackground = Freeze(new SolidColorBrush(Color.FromRgb(8, 9, 11)));

    public FlipClockWindow()
    {
        InitializeComponent();
        _tiles = [TileH10, TileH1, TileM10, TileM1, TileS10, TileS1];
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _timer.Tick += (_, _) => UpdateClock();
        Loaded += (_, _) =>
        {
            UpdateModeControls();
            UpdateClock();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            try { _cts.Cancel(); } catch { }
        };
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    // ------------------------------------------------------------------
    // Display / timing clock
    // ------------------------------------------------------------------

    private void UpdateClock()
    {
        if (_closed)
            return;
        DateTime now = DateTime.Now;
        string target;
        switch (_mode)
        {
            case ClockMode.Stopwatch:
            {
                long totalSeconds = (long)_timingWatch.Elapsed.TotalSeconds;
                if (totalSeconds < 0) totalSeconds = 0;
                if (totalSeconds > 99 * 3600 + 59 * 60 + 59) totalSeconds = 99 * 3600 + 59 * 60 + 59;
                target = FormatTimerDigits(totalSeconds);
                if (_timingRunning)
                    SetStatus("正计时进行中… 点击「暂停」可定格", StatusRunning);
                else if (_timingWatch.ElapsedTicks > 0)
                    SetStatus("正计时已暂停 · 点击「继续」接着计时", StatusPaused);
                else
                    SetStatus("正计时 · 点击「开始」累计用时，可暂停、清零", StatusIdle);
                break;
            }
            case ClockMode.Countdown:
            {
                if (_timingRunning)
                {
                    double remaining = (_countdownEndTimestamp - Stopwatch.GetTimestamp()) * (1000.0 / Stopwatch.Frequency);
                    if (remaining <= 0.0)
                    {
                        remaining = 0.0;
                        _timingRunning = false;
                        _countdownFinished = true;
                        BtnTimingStart.Content = "重新开始";
                        try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
                    }
                    _countdownRemainingMs = remaining;
                }
                long displaySeconds = (long)Math.Ceiling(Math.Max(0.0, _countdownRemainingMs) / 1000.0 - 1e-9);
                if (displaySeconds < 0) displaySeconds = 0;
                target = FormatTimerDigits(displaySeconds);
                if (_countdownFinished)
                    SetStatus("倒计时结束 · 时间到！点击「重新开始」或选择其它时长", StatusFinished);
                else if (_timingRunning)
                    SetStatus($"倒计时进行中… 剩余 {FormatTimerLabel(displaySeconds)}", StatusRunning);
                else if (_countdownRemainingMs < _countdownPresetSeconds * 1000.0 - 1.0)
                    SetStatus("倒计时已暂停 · 点击「继续」接着倒数", StatusPaused);
                else
                    SetStatus("倒计时 · 选择 1 / 3 / 5 / 10 / 25 分钟，点击「开始」", StatusIdle);
                break;
            }
            default:
            {
                int hour = _use24Hour ? now.Hour : (now.Hour % 12 == 0 ? 12 : now.Hour % 12);
                target = $"{hour:00}{now.Minute:00}{now.Second:00}";
                DateText.Text = now.ToString("yyyy年M月d日 dddd", _zhCulture);
                StatusDot.Fill = StatusIdle;
                if (_use24Hour)
                {
                    PeriodText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    PeriodText.Visibility = Visibility.Visible;
                    PeriodText.Text = now.Hour < 12 ? "AM" : "PM";
                }
                break;
            }
        }
        for (int i = 0; i < _tiles.Length && i < target.Length; i++)
            _ = _tiles[i].SetDigitAsync(target[i], _cts.Token);
    }

    private void SetStatus(string text, Brush dotBrush)
    {
        DateText.Text = text;
        StatusDot.Fill = dotBrush;
    }

    private static string FormatTimerDigits(long totalSeconds)
    {
        totalSeconds = Math.Clamp(totalSeconds, 0, 99 * 3600 + 59 * 60 + 59);
        long h = totalSeconds / 3600;
        long m = totalSeconds % 3600 / 60;
        long s = totalSeconds % 60;
        return $"{h:00}{m:00}{s:00}";
    }

    private static string FormatTimerLabel(long totalSeconds)
    {
        long m = totalSeconds / 60;
        long s = totalSeconds % 60;
        return m > 0 ? $"{m} 分 {s:00} 秒" : $"{s} 秒";
    }

    // ------------------------------------------------------------------
    // Mode switching and timing controls
    // ------------------------------------------------------------------

    private void BtnMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
            return;
        ClockMode next = tag switch
        {
            "stopwatch" => ClockMode.Stopwatch,
            "countdown" => ClockMode.Countdown,
            _ => ClockMode.Clock
        };
        SwitchMode(next);
    }

    private void SwitchMode(ClockMode next)
    {
        if (_mode == next)
            return;
        _timingRunning = false;
        _countdownFinished = false;
        _mode = next;
        if (next == ClockMode.Stopwatch)
        {
            _timingWatch.Reset();
        }
        else if (next == ClockMode.Countdown)
        {
            _countdownRemainingMs = _countdownPresetSeconds * 1000.0;
            _countdownEndTimestamp = 0;
        }
        UpdateModeControls();
        UpdateClock();
    }

    private void UpdateModeControls()
    {
        bool timing = _mode != ClockMode.Clock;
        SetChipActive(BtnModeClock, _mode == ClockMode.Clock);
        SetChipActive(BtnModeStopwatch, _mode == ClockMode.Stopwatch);
        SetChipActive(BtnModeCountdown, _mode == ClockMode.Countdown);

        ModeSeparator.Visibility = timing ? Visibility.Visible : Visibility.Collapsed;
        BtnTimingStart.Visibility = timing ? Visibility.Visible : Visibility.Collapsed;
        BtnTimingReset.Visibility = timing ? Visibility.Visible : Visibility.Collapsed;
        PresetPanel.Visibility = _mode == ClockMode.Countdown ? Visibility.Visible : Visibility.Collapsed;
        BtnHourFormat.Visibility = _mode == ClockMode.Clock ? Visibility.Visible : Visibility.Collapsed;

        if (_mode == ClockMode.Stopwatch)
        {
            BtnTimingStart.Content = _timingRunning ? "暂停" : (_timingWatch.ElapsedTicks > 0 ? "继续" : "开始");
            BtnTimingReset.IsEnabled = true;
        }
        else if (_mode == ClockMode.Countdown)
        {
            BtnTimingStart.Content = _timingRunning ? "暂停" : (_countdownFinished ? "重新开始" : (_countdownRemainingMs < _countdownPresetSeconds * 1000.0 - 1.0 ? "继续" : "开始"));
            BtnTimingReset.IsEnabled = true;
        }

        foreach (var child in PresetPanel.Children)
        {
            if (child is not Button pb || pb.Tag is not string tagText || !int.TryParse(tagText, out int sec))
                continue;
            bool selected = sec == _countdownPresetSeconds;
            pb.Background = selected ? PresetSelectedBackground : InactiveChipBackground;
            pb.Foreground = selected ? PresetSelectedForeground : InactiveChipForeground;
            pb.BorderBrush = selected ? PresetSelectedBorder : InactiveChipBorder;
        }
    }

    private static void SetChipActive(Button btn, bool active)
    {
        btn.Background = active ? ActiveChipBackground : InactiveChipBackground;
        btn.Foreground = active ? ActiveChipForeground : InactiveChipForeground;
        btn.BorderBrush = active ? ActiveChipBorder : InactiveChipBorder;
    }

    private void BtnTimingStart_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == ClockMode.Stopwatch)
        {
            if (_timingRunning)
            {
                _timingWatch.Stop();
                _timingRunning = false;
                BtnTimingStart.Content = "继续";
            }
            else
            {
                _timingWatch.Start();
                _timingRunning = true;
                BtnTimingStart.Content = "暂停";
            }
            UpdateClock();
        }
        else if (_mode == ClockMode.Countdown)
        {
            if (_timingRunning)
            {
                double remaining = (_countdownEndTimestamp - Stopwatch.GetTimestamp()) * (1000.0 / Stopwatch.Frequency);
                _countdownRemainingMs = Math.Max(0.0, remaining);
                _timingRunning = false;
                if (_countdownRemainingMs <= 0.0)
                {
                    _countdownFinished = true;
                    BtnTimingStart.Content = "重新开始";
                }
                else
                {
                    BtnTimingStart.Content = "继续";
                }
            }
            else
            {
                if (_countdownFinished || _countdownRemainingMs <= 0.0)
                {
                    _countdownRemainingMs = _countdownPresetSeconds * 1000.0;
                    _countdownFinished = false;
                }
                _countdownEndTimestamp = Stopwatch.GetTimestamp() + (long)(_countdownRemainingMs / 1000.0 * Stopwatch.Frequency);
                _timingRunning = true;
                BtnTimingStart.Content = "暂停";
            }
            UpdateClock();
        }
    }

    private void BtnTimingReset_Click(object sender, RoutedEventArgs e)
    {
        _timingRunning = false;
        _countdownFinished = false;
        if (_mode == ClockMode.Stopwatch)
        {
            _timingWatch.Reset();
            BtnTimingStart.Content = "开始";
        }
        else if (_mode == ClockMode.Countdown)
        {
            _countdownRemainingMs = _countdownPresetSeconds * 1000.0;
            BtnTimingStart.Content = "开始";
        }
        UpdateClock();
    }

    private void BtnPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tagText || !int.TryParse(tagText, out int seconds))
            return;
        _countdownPresetSeconds = Math.Clamp(seconds, 1, 99 * 3600 + 59 * 60);
        _countdownRemainingMs = _countdownPresetSeconds * 1000.0;
        _timingRunning = false;
        _countdownFinished = false;
        BtnTimingStart.Content = "开始";
        UpdateModeControls();
        UpdateClock();
    }

    // ------------------------------------------------------------------
    // Clock format / fullscreen / window chrome
    // ------------------------------------------------------------------

    private void BtnHourFormat_Click(object sender, RoutedEventArgs e) => ToggleHourFormat();

    private void ToggleHourFormat()
    {
        if (_mode != ClockMode.Clock)
            return;
        _use24Hour = !_use24Hour;
        BtnHourFormat.Content = _use24Hour ? "24 小时制" : "12 小时制";
        UpdateClock();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void BtnGear_Click(object sender, RoutedEventArgs e) => SetPanelOpen(!_panelOpen);

    private void BtnGear_MouseEnter(object sender, MouseEventArgs e)
    {
        BtnGear.Opacity = 1.0;
    }

    private void BtnGear_MouseLeave(object sender, MouseEventArgs e)
    {
        BtnGear.Opacity = _panelOpen ? 1.0 : 0.34;
    }

    private void SetPanelOpen(bool open)
    {
        _panelOpen = open;
        ControlPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BtnGear.Content = open ? "✕" : "⚙";
        BtnGear.Opacity = open ? 1.0 : 0.34;
        if (open)
            UpdateModeControls();
    }

    private void ToggleFullscreen()
    {
        if (_isFullscreen)
            ExitFullscreen();
        else
            EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_isFullscreen)
            return;
        _windowedState = WindowState;
        _windowedBounds = new Rect(Left, Top, Width, Height);
        _windowedRootEffect = RootCard.Effect;
        _isFullscreen = true;
        SetPanelOpen(false);

        WindowState = WindowState.Normal;
        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        var bounds = screen.Bounds;
        // WinForms Screen.Bounds 为物理像素；WPF Window 的 Left/Top/Width/Height 使用 DIP，需按当前窗口 DPI 换算，
        // 这样在 125% / 150% 缩放的希沃一体机上也能精确铺满整个显示区域（含任务栏区域）。
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;
        Left = bounds.Left / sx;
        Top = bounds.Top / sy;
        Width = Math.Max(320, bounds.Width / sx);
        Height = Math.Max(240, bounds.Height / sy);

        Background = FullscreenWindowBackground;
        RootCard.CornerRadius = new CornerRadius(0);
        RootCard.BorderThickness = new Thickness(0);
        RootCard.Effect = null; // 全屏放大后关闭大半径阴影，避免触摸大屏上无谓的 GPU 开销
        BtnFullscreen.Content = "退出全屏";
        Topmost = true;
        Activate();
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
            return;
        _isFullscreen = false;
        Background = Brushes.Transparent;
        RootCard.CornerRadius = new CornerRadius(34);
        RootCard.BorderThickness = new Thickness(1);
        RootCard.Effect = _windowedRootEffect;
        BtnFullscreen.Content = "全屏";
        WindowState = WindowState.Normal;
        Left = _windowedBounds.Left;
        Top = _windowedBounds.Top;
        Width = _windowedBounds.Width;
        Height = _windowedBounds.Height;
        if (_windowedState != WindowState.Normal)
            WindowState = _windowedState;
        Topmost = true;
    }

    private void Chrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            // 全屏时 Esc 先退回窗口模式；窗口模式下 Esc 才关闭时钟。
            if (_isFullscreen)
                ExitFullscreen();
            else if (_panelOpen)
                SetPanelOpen(false);
            else
                Close();
            e.Handled = true;
        }
    }
}

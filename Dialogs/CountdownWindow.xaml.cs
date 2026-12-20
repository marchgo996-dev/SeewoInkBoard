using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SeewoInkBoard.Dialogs;

public partial class CountdownWindow : Window
{
    private readonly DispatcherTimer _timer;
    private int _totalSeconds = 300;
    private int _remainingSeconds = 300;
    private bool _isRunning;

    public CountdownWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += Timer_Tick;
        UpdateDisplay();
        Services.TouchNumericDrag.AttachToWindow(this);
        Services.WindowMotionHelper.AttachEntranceAnimation(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void PresetTime_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s && int.TryParse(s, out int sec))
        {
            _timer.Stop();
            _isRunning = false;
            _totalSeconds = sec;
            _remainingSeconds = sec;
            BtnStartPause.Content = "▶ 开始";
            UpdateDisplay();
        }
    }

    private void BtnSubMinute_Click(object sender, RoutedEventArgs e)
    {
        if (_remainingSeconds <= 60)
        {
            _remainingSeconds = Math.Max(0, _remainingSeconds - 10);
            _totalSeconds = Math.Max(60, _totalSeconds);
        }
        else
        {
            _totalSeconds = Math.Max(60, _totalSeconds - 60);
            _remainingSeconds = Math.Max(0, _remainingSeconds - 60);
        }
        UpdateDisplay();
    }

    private void BtnAddMinute_Click(object sender, RoutedEventArgs e)
    {
        _totalSeconds += 60;
        _remainingSeconds += 60;
        UpdateDisplay();
    }

    private void BtnStartPause_Click(object sender, RoutedEventArgs e)
    {
        if (_remainingSeconds <= 0)
            _remainingSeconds = _totalSeconds;

        if (_isRunning)
        {
            _timer.Stop();
            _isRunning = false;
            BtnStartPause.Content = "▶ 继续";
        }
        else
        {
            _timer.Start();
            _isRunning = true;
            BtnStartPause.Content = "⏸ 暂停";
        }
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _isRunning = false;
        _remainingSeconds = _totalSeconds;
        BtnStartPause.Content = "▶ 开始";
        UpdateDisplay();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_remainingSeconds > 0)
        {
            _remainingSeconds--;
            UpdateDisplay();
        }

        if (_remainingSeconds <= 0)
        {
            _timer.Stop();
            _isRunning = false;
            BtnStartPause.Content = "▶ 开始";
            TimeDisplay.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            Services.WindowMotionHelper.AnimateMorphTransition(TimeDisplay, slideY: 0, fromScale: 1.12, durationMs: 240);
            SystemSounds.Exclamation.Play();
        }
        else if (_remainingSeconds <= 10)
        {
            Services.WindowMotionHelper.AnimateMorphTransition(TimeDisplay, slideY: 0, fromScale: 1.07, durationMs: 170);
        }
    }

    private void TimeProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDisplay();

    private void UpdateDisplay()
    {
        int mins = _remainingSeconds / 60;
        int secs = _remainingSeconds % 60;
        TimeDisplay.Text = $"{mins:00}:{secs:00}";
        TimeDisplay.Foreground = _remainingSeconds <= 10 && _remainingSeconds > 0
            ? new SolidColorBrush(Color.FromRgb(234, 179, 8))
            : (Brush)Application.Current.Resources["TextPrimaryBrush"];

        if (TimeProgressTrack != null && TimeProgressFill != null)
        {
            double ratio = Math.Clamp(_remainingSeconds / (double)Math.Max(1, _totalSeconds), 0.0, 1.0);
            double trackW = TimeProgressTrack.ActualWidth > 0 ? TimeProgressTrack.ActualWidth : 284.0;
            TimeProgressFill.Width = trackW * ratio;
            TimeProgressFill.Background = _remainingSeconds <= 10 && _remainingSeconds > 0
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : (Brush)Application.Current.Resources["AccentGradientBrush"];
        }
    }
}

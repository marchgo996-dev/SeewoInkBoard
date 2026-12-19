using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SeewoInkBoard.Dialogs;

/// <summary>
/// 课堂翻页时钟：六张分体翻牌 HH:MM:SS，每秒对变化的数字执行翻页下沉/翻开动效。
/// 无边框置顶、可拖动标题栏移动，支持 12/24 小时制切换，Esc 关闭。
/// </summary>
public partial class FlipClockWindow : Window
{
    private sealed class DigitState
    {
        public required TextBlock Text { get; init; }
        public required ScaleTransform Scale { get; init; }
        public char Value = '?';
        public int Generation;
    }

    private readonly DigitState[] _digits;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly CultureInfo _zhCulture = CultureInfo.GetCultureInfo("zh-CN");
    private bool _use24Hour = true;
    private bool _closed;

    public FlipClockWindow()
    {
        InitializeComponent();
        _digits =
        [
            new DigitState { Text = DigitH10, Scale = ScaleH10 },
            new DigitState { Text = DigitH1, Scale = ScaleH1 },
            new DigitState { Text = DigitM10, Scale = ScaleM10 },
            new DigitState { Text = DigitM1, Scale = ScaleM1 },
            new DigitState { Text = DigitS10, Scale = ScaleS10 },
            new DigitState { Text = DigitS1, Scale = ScaleS1 }
        ];
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _timer.Tick += (_, _) => UpdateClock();
        Loaded += (_, _) =>
        {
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

    private void UpdateClock()
    {
        DateTime now = DateTime.Now;
        DateText.Text = now.ToString("yyyy年M月d日 dddd", _zhCulture);
        int hour = _use24Hour ? now.Hour : (now.Hour % 12 == 0 ? 12 : now.Hour % 12);
        string target = $"{hour:00}{now.Minute:00}{now.Second:00}";
        for (int i = 0; i < _digits.Length && i < target.Length; i++)
        {
            var state = _digits[i];
            char next = target[i];
            if (state.Value == next)
                continue;
            if (state.Value == '?')
            {
                state.Value = next;
                state.Text.Text = next.ToString();
                continue;
            }
            _ = FlipAsync(state, next);
        }
    }

    private async Task FlipAsync(DigitState state, char next)
    {
        if (state.Value == next)
            return;
        state.Value = next;
        int generation = ++state.Generation;
        try
        {
            // 上半页绕中轴向下翻折：1 → 0
            var foldDown = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(105))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
                FillBehavior = FillBehavior.HoldEnd
            };
            state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, foldDown);

            await Task.Delay(108, _cts.Token).ConfigureAwait(false);
            if (_closed)
                return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_closed || generation != state.Generation)
                    return;
                // 翻到中线后换成新数字，再从 0 → 1 翻开并带轻微回弹。
                state.Text.Text = next.ToString();
                var unfold = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(195))
                {
                    EasingFunction = new BackEase { Amplitude = 0.16, EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                };
                state.Scale.ScaleY = 1.0;
                state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, unfold);
            }, DispatcherPriority.Normal, _cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ToggleHourFormat()
    {
        _use24Hour = !_use24Hour;
        BtnHourFormat.Content = _use24Hour ? "24 小时制" : "12 小时制";
        UpdateClock();
    }

    private void BtnHourFormat_Click(object sender, RoutedEventArgs e) => ToggleHourFormat();

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleHourFormat();
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace SeewoInkBoard.Dialogs;

/// <summary>
/// FlipFlow 风格翻页时钟：极简近黑底、暖白大字、六张真实上下分体翻牌，每秒仅对变化数字执行折下/展开两相翻页。
/// 支持 12/24 小时制（12 小时制显示 AM/PM）、拖动标题栏或时钟区域移动，Esc 关闭。
/// </summary>
public partial class FlipClockWindow : Window
{
    private readonly FlipDigitTile[] _tiles;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly CultureInfo _zhCulture = CultureInfo.GetCultureInfo("zh-CN");
    private bool _use24Hour = true;
    private bool _closed;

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
        if (_closed)
            return;
        DateTime now = DateTime.Now;
        DateText.Text = now.ToString("yyyy年M月d日 dddd", _zhCulture);
        int hour = _use24Hour ? now.Hour : (now.Hour % 12 == 0 ? 12 : now.Hour % 12);
        if (_use24Hour)
        {
            PeriodText.Visibility = Visibility.Collapsed;
        }
        else
        {
            PeriodText.Visibility = Visibility.Visible;
            PeriodText.Text = now.Hour < 12 ? "AM" : "PM";
        }
        string target = $"{hour:00}{now.Minute:00}{now.Second:00}";
        for (int i = 0; i < _tiles.Length && i < target.Length; i++)
            _ = _tiles[i].SetDigitAsync(target[i], _cts.Token);
    }

    private void ToggleHourFormat()
    {
        _use24Hour = !_use24Hour;
        BtnHourFormat.Content = _use24Hour ? "24 小时制" : "12 小时制";
        UpdateClock();
    }

    private void BtnHourFormat_Click(object sender, RoutedEventArgs e) => ToggleHourFormat();

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Chrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleHourFormat();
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
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}

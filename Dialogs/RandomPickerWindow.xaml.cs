using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SeewoInkBoard.Dialogs;

public partial class RandomPickerWindow : Window
{
    private readonly Random _rng = new();
    private readonly DispatcherTimer _rollTimer;
    private List<string> _pool = new();
    private readonly HashSet<string> _used = new();
    private int _rollTicksRemaining;
    private int _pendingPickCount = 1;

    public RandomPickerWindow()
    {
        InitializeComponent();
        Services.TouchNumericDrag.AttachToWindow(this);
        Services.WindowMotionHelper.AttachEntranceAnimation(this);
        RebuildPool();
        _rollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
        _rollTimer.Tick += RollTimer_Tick;
    }

    protected override void OnClosed(EventArgs e)
    {
        _rollTimer.Stop();
        base.OnClosed(e);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void NamesInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        _used.Clear();
        RebuildPool();
    }

    private void RebuildPool()
    {
        string raw = NamesInput?.Text.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            _pool = Enumerable.Range(1, 50).Select(i => $"{i} 号").ToList();
        }
        else
        {
            _pool = raw.Split(new[] { ' ', ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                       .Distinct()
                       .ToList();
            if (_pool.Count == 0)
                _pool = Enumerable.Range(1, 50).Select(i => $"{i} 号").ToList();
        }

        UpdatePoolInfo();
    }

    private void UpdatePoolInfo()
    {
        if (PoolInfoText == null) return;
        int avail = ChkNoRepeat?.IsChecked == true ? _pool.Count - _used.Count : _pool.Count;
        PoolInfoText.Text = $"剩余可抽：{avail} / {_pool.Count}";
    }

    private void BtnPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s && int.TryParse(s, out int count))
        {
            _pendingPickCount = count;
            if (ChkNoRepeat.IsChecked == true && _pool.Count - _used.Count < count)
            {
                _used.Clear();
            }

            _rollTicksRemaining = 14;
            _rollTimer.Interval = TimeSpan.FromMilliseconds(42);
            ResultDisplay.Foreground = (Brush)Application.Current.Resources["TextMutedBrush"];
            _rollTimer.Start();
        }
    }

    private void RollTimer_Tick(object? sender, EventArgs e)
    {
        var candidates = ChkNoRepeat.IsChecked == true
            ? _pool.Where(x => !_used.Contains(x)).ToList()
            : _pool;

        if (candidates.Count == 0)
        {
            _rollTimer.Stop();
            return;
        }

        var sample = candidates.OrderBy(_ => _rng.Next()).Take(Math.Min(_pendingPickCount, candidates.Count)).ToList();
        ResultDisplay.Text = string.Join("   ", sample);
        _rollTicksRemaining--;

        if (_rollTicksRemaining <= 0)
        {
            _rollTimer.Stop();
            ResultDisplay.Foreground = (Brush)Application.Current.Resources["AccentBrush"];
            Services.WindowMotionHelper.AnimateMorphTransition(ResultDisplay, slideY: 6.0, fromScale: 0.84, durationMs: 260);
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            if (ChkNoRepeat.IsChecked == true)
            {
                foreach (var picked in sample)
                    _used.Add(picked);
            }
            UpdatePoolInfo();
        }
        else if (_rollTicksRemaining <= 5)
        {
            _rollTimer.Interval = TimeSpan.FromMilliseconds(65 + (6 - _rollTicksRemaining) * 14);
        }
    }

    private void BtnResetPool_Click(object sender, RoutedEventArgs e)
    {
        _rollTimer.Stop();
        _used.Clear();
        ResultDisplay.Text = "已重置名单";
        UpdatePoolInfo();
    }
}

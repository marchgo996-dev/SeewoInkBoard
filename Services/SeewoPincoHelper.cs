using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace SeewoInkBoard.Services;

/// <summary>
/// 希沃品课批注接管服务：
/// 开启后每次启动自动在后台监听，一旦检测到希沃品课打开了自带批注窗口，
/// 立即自动隐藏/关闭品课自带批注，并触发事件将本工具切换为屏幕批注模式。
/// </summary>
public sealed class SeewoPincoHelper : IDisposable
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const uint WM_CLOSE = 0x0010;
    private const int SW_HIDE = 0;

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly DispatcherTimer _timer;
    private DateTime _lastTakeoverUtc = DateTime.MinValue;
    private int _isChecking;

    public bool IsEnabled { get; set; }
    public event EventHandler<int>? PincoAnnotationIntercepted;

    public SeewoPincoHelper()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _timer.Tick += async (_, _) => await PollOnceAsync();
    }

    public void Start()
    {
        if (!_timer.IsEnabled)
            _timer.Start();
        _ = PollOnceAsync();
    }

    public void Stop() => _timer.Stop();

    private async Task PollOnceAsync()
    {
        if (!IsEnabled) return;
        if (Interlocked.Exchange(ref _isChecking, 1) == 1) return;

        try
        {
            int count = await Task.Run(HideOrClosePincoAnnotations);
            if (count > 0 && (DateTime.UtcNow - _lastTakeoverUtc).TotalMilliseconds > 1200)
            {
                _lastTakeoverUtc = DateTime.UtcNow;
                PincoAnnotationIntercepted?.Invoke(this, count);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    /// <summary>
    /// 查找并隐藏/关闭希沃品课已打开的批注浮窗，返回处理到的窗口数（绝不关闭品课主课件窗口）
    /// </summary>
    public static int HideOrClosePincoAnnotations()
    {
        int handled = 0;
        var pincoPids = new HashSet<uint>();
        uint selfPid = (uint)Environment.ProcessId;

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if ((uint)proc.Id == selfPid) continue;
                    string name = proc.ProcessName;
                    if (name.Contains("Pinco", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoPinco", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("PinKe", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoAnnotation", StringComparison.OrdinalIgnoreCase))
                    {
                        pincoPids.Add((uint)proc.Id);
                    }
                }
                catch { }
            }
        }
        catch { }

        if (pincoPids.Count == 0)
            return 0;

        var titleSb = new StringBuilder(256);
        var classSb = new StringBuilder(128);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd))
                return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == selfPid || !pincoPids.Contains(pid))
                return true;

            titleSb.Clear();
            classSb.Clear();
            GetWindowText(hWnd, titleSb, titleSb.Capacity);
            GetClassName(hWnd, classSb, classSb.Capacity);

            string title = titleSb.ToString();
            string cls = classSb.ToString();

            bool isAnnotationWindow =
                title.Contains("批注", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Annotation", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("画板", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("黑板", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("白板", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Annotation", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("InkCanvas", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Board", StringComparison.OrdinalIgnoreCase);

            if (isAnnotationWindow)
            {
                PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                ShowWindow(hWnd, SW_HIDE);
                handled++;
            }

            return true;
        }, IntPtr.Zero);

        return handled;
    }

    public void Dispose() => Stop();
}

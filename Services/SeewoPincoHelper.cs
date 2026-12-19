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
    private readonly Dictionary<int, DateTime> _handledProcessCooldowns = new();
    private DateTime _lastTakeoverUtc = DateTime.MinValue;
    private DateTime _lastWhiteboardTakeoverUtc = DateTime.MinValue;
    private DateTime _lastCameraTakeoverUtc = DateTime.MinValue;
    private DateTime _lastPincoKillUtc = DateTime.MinValue;
    private int _isChecking;

    public bool IsEnabled { get; set; }
    /// <summary>后台发现希沃品课（Pinco）相关进程时自动强制结束整个进程树。</summary>
    public bool AutoKillPincoProcess { get; set; }
    public bool AutoReplaceWhiteboard { get; set; } = true;
    public bool AutoReplaceCamera { get; set; } = true;

    public event EventHandler<int>? PincoAnnotationIntercepted;
    public event EventHandler<int>? PincoProcessesKilled;
    public event EventHandler<int>? SeewoWhiteboardIntercepted;
    public event EventHandler<int>? SeewoCameraIntercepted;

    public SeewoPincoHelper()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _timer.Tick += async (_, _) => await PollOnceAsync();
    }

    public void Start()
    {
        if (!_timer.IsEnabled)
            _timer.Start();
        _ = PollOnceAsync();
    }

    public void Stop() => _timer.Stop();

    private readonly record struct PollResult(int PincoCount, int WhiteboardCount, int CameraCount, int PincoKilledCount);

    private async Task PollOnceAsync()
    {
        if (!IsEnabled && !AutoKillPincoProcess && !AutoReplaceWhiteboard && !AutoReplaceCamera) return;
        if (Interlocked.Exchange(ref _isChecking, 1) == 1) return;

        bool checkPinco = IsEnabled;
        bool autoKillPinco = AutoKillPincoProcess;
        bool checkWb = AutoReplaceWhiteboard;
        bool checkCam = AutoReplaceCamera;

        try
        {
            var res = await Task.Run(() => PollAll(checkPinco, checkWb, checkCam, autoKillPinco));
            if (res.PincoCount > 0 && (DateTime.UtcNow - _lastTakeoverUtc).TotalMilliseconds > 1200)
            {
                _lastTakeoverUtc = DateTime.UtcNow;
                PincoAnnotationIntercepted?.Invoke(this, res.PincoCount);
            }
            if (res.PincoKilledCount > 0 && (DateTime.UtcNow - _lastPincoKillUtc).TotalMilliseconds > 1200)
            {
                _lastPincoKillUtc = DateTime.UtcNow;
                PincoProcessesKilled?.Invoke(this, res.PincoKilledCount);
            }
            if (res.CameraCount > 0 && (DateTime.UtcNow - _lastCameraTakeoverUtc).TotalMilliseconds > 1800)
            {
                _lastCameraTakeoverUtc = DateTime.UtcNow;
                SeewoCameraIntercepted?.Invoke(this, res.CameraCount);
            }
            else if (res.WhiteboardCount > 0 && (DateTime.UtcNow - _lastWhiteboardTakeoverUtc).TotalMilliseconds > 1800)
            {
                _lastWhiteboardTakeoverUtc = DateTime.UtcNow;
                SeewoWhiteboardIntercepted?.Invoke(this, res.WhiteboardCount);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    private PollResult PollAll(bool checkPinco, bool checkWb, bool checkCam, bool autoKillPinco)
    {
        int pinco = checkPinco ? HideOrClosePincoAnnotations() : 0;
        int pincoKilled = autoKillPinco ? KillPincoProcesses() : 0;
        int wb = 0;
        int cam = 0;

        if (!checkWb && !checkCam)
            return new PollResult(pinco, 0, 0, pincoKilled);

        uint selfPid = (uint)Environment.ProcessId;
        var now = DateTime.UtcNow;
        var wbProcs = new List<Process>();
        var camProcs = new List<Process>();
        Process[]? snapshot = null;

        try
        {
            snapshot = Process.GetProcesses();
            foreach (var proc in snapshot)
            {
                bool keepProc = false;
                try
                {
                    if ((uint)proc.Id == selfPid) continue;
                    string name = proc.ProcessName;

                    bool isCam = checkCam && (
                        name.Contains("EasiCamera", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoCamera", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoVisualPresenter", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoVisualizer", StringComparison.OrdinalIgnoreCase));

                    bool isWb = checkWb && !isCam && (
                        name.Equals("EasiNote", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("EasiNote5", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoNote", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoWhiteboard", StringComparison.OrdinalIgnoreCase));

                    if (!isCam && !isWb)
                        continue;

                    if (_handledProcessCooldowns.TryGetValue(proc.Id, out var until) && until > now)
                        continue;

                    if (isCam) { camProcs.Add(proc); keepProc = true; }
                    else if (isWb) { wbProcs.Add(proc); keepProc = true; }
                }
                catch { }
                finally
                {
                    if (!keepProc)
                        try { proc.Dispose(); } catch { }
                }
            }
        }
        catch { }

        try
        {
            cam = InterceptTargetProcesses(camProcs, now);
            wb = InterceptTargetProcesses(wbProcs, now);
        }
        finally
        {
            foreach (var p in camProcs) try { p.Dispose(); } catch { }
            foreach (var p in wbProcs) try { p.Dispose(); } catch { }
        }

        return new PollResult(pinco, wb, cam, pincoKilled);
    }

    private static bool IsPincoProcessName(string name)
    {
        return name.Contains("Pinco", StringComparison.OrdinalIgnoreCase)
            || name.Contains("SeewoPinco", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PinKe", StringComparison.OrdinalIgnoreCase)
            || name.Contains("SeewoAnnotation", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 立即强制结束所有希沃品课（Pinco / 品课批注）相关进程及其子进程。
    /// 返回成功发起结束的进程数；不触碰希沃白板、展台或其它无关程序。
    /// </summary>
    public static int KillPincoProcesses()
    {
        int killed = 0;
        uint selfPid = (uint)Environment.ProcessId;
        Process[]? snapshot = null;
        try { snapshot = Process.GetProcesses(); } catch { return 0; }
        foreach (var proc in snapshot)
        {
            bool keep = false;
            try
            {
                if ((uint)proc.Id == selfPid)
                    continue;
                if (!IsPincoProcessName(proc.ProcessName))
                    continue;
                keep = true;
                if (proc.HasExited)
                    continue;
                try
                {
                    proc.Kill(entireProcessTree: true);
                    killed++;
                }
                catch
                {
                    // 部分保护进程可能禁止 Kill；退回先关主窗口再强杀，失败则等待下次轮询重试。
                    try { proc.CloseMainWindow(); } catch { }
                    try
                    {
                        if (!proc.HasExited && proc.WaitForExit(120) == false)
                        {
                            proc.Kill();
                            killed++;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (!keep)
                    try { proc.Dispose(); } catch { }
            }
        }
        if (snapshot != null)
        {
            foreach (var p in snapshot)
                try { p.Dispose(); } catch { }
        }
        return killed;
    }

    private int InterceptTargetProcesses(List<Process> procs, DateTime now)
    {
        if (procs.Count == 0) return 0;
        int count = 0;
        var targetPids = new HashSet<uint>();
        foreach (var p in procs)
        {
            try
            {
                targetPids.Add((uint)p.Id);
                _handledProcessCooldowns[p.Id] = now.AddSeconds(3);
                try { p.CloseMainWindow(); } catch { }
            }
            catch { }
        }

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (!targetPids.Contains(pid)) return true;
            PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            ShowWindow(hWnd, SW_HIDE);
            return true;
        }, IntPtr.Zero);

        foreach (var p in procs)
        {
            try
            {
                if (!p.HasExited)
                {
                    if (!p.WaitForExit(180))
                        p.Kill(entireProcessTree: true);
                }
                count++;
            }
            catch
            {
                count++;
            }
        }
        return count;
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
                    if (IsPincoProcessName(name))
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

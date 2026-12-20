using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace SeewoInkBoard.Services;

public sealed class PptSlideState
{
    public bool IsSlideShowActive { get; init; }
    public int CurrentSlideIndex { get; init; }
    public int TotalSlides { get; init; }
    public string PresentationName { get; init; } = string.Empty;
}

/// <summary>
/// PowerPoint / WPS 全版本（WPS 2019 / WPS 教育版 2019 / WPS 教育版 365）演示放映联动服务：
/// 优先使用 COM Late-Binding 获取精确页码与控制；若教育版/精简版 WPS 未注册 ROT COM 接口，
/// 自动通过 Win32 EnumWindows 检测全屏放映窗口并用消息机制无缝翻页与退出。
/// </summary>
public sealed class PptSyncService : IDisposable
{
    private readonly DispatcherTimer _pollTimer;
    private int _isPolling;
    private bool _lastActive;
    private int _lastSlideIndex = -1;
    private int _lastTotalSlides;
    private string _lastName = string.Empty;
    private IntPtr _activeShowHwnd;
    private int _fallbackSlideIndex = 1;

    private static readonly string[] ProgIds =
    [
        "PowerPoint.Application",
        "KWPP.Application",
        "Kwpp.Application",
        "KWPP.Application.9",
        "kwpp.Application.9",
        "WPP.Application",
        "Wpp.Application"
    ];

    private static readonly HashSet<string> KnownSlideShowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "screenClass",
        "wppSlideShowWindowClass",
        "KPTSlideShowWindowClass",
        "WPPSlideShowWindowClass",
        "KWppSlideShowWindow",
        "KSO_SlideShow"
    };

    public bool IsEnabled { get; set; } = true;
    public PptSlideState CurrentState { get; private set; } = new();

    public event EventHandler<PptSlideState>? StateChanged;

    public PptSyncService()
    {
        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(650)
        };
        _pollTimer.Tick += (_, _) => _ = PollPowerPointAsync();
    }

    public void Start() => _pollTimer.Start();
    public void Stop() => _pollTimer.Stop();

    public void NextSlide()
    {
        bool comHandled = false;
        try
        {
            object? comObj = TryGetRunningPptApp();
            if (comObj is not null)
            {
                dynamic app = comObj;
                if ((int)app.SlideShowWindows.Count > 0)
                {
                    app.SlideShowWindows[1].View.Next();
                    comHandled = true;
                    PollPowerPoint();
                }
            }
        }
        catch { }

        if (!comHandled && _activeShowHwnd != IntPtr.Zero && IsWindow(_activeShowHwnd))
        {
            SendKeyToWindow(_activeShowHwnd, VK_NEXT);
            _fallbackSlideIndex++;
            PublishFallbackIfActive();
        }
    }

    public void PreviousSlide()
    {
        bool comHandled = false;
        try
        {
            object? comObj = TryGetRunningPptApp();
            if (comObj is not null)
            {
                dynamic app = comObj;
                if ((int)app.SlideShowWindows.Count > 0)
                {
                    app.SlideShowWindows[1].View.Previous();
                    comHandled = true;
                    PollPowerPoint();
                }
            }
        }
        catch { }

        if (!comHandled && _activeShowHwnd != IntPtr.Zero && IsWindow(_activeShowHwnd))
        {
            SendKeyToWindow(_activeShowHwnd, VK_PRIOR);
            _fallbackSlideIndex = Math.Max(1, _fallbackSlideIndex - 1);
            PublishFallbackIfActive();
        }
    }

    public void ExitSlideShow()
    {
        bool comHandled = false;
        try
        {
            object? comObj = TryGetRunningPptApp();
            if (comObj is not null)
            {
                dynamic app = comObj;
                if ((int)app.SlideShowWindows.Count > 0)
                {
                    app.SlideShowWindows[1].View.Exit();
                    comHandled = true;
                    PollPowerPoint();
                }
            }
        }
        catch { }

        if (!comHandled && _activeShowHwnd != IntPtr.Zero && IsWindow(_activeShowHwnd))
        {
            SendKeyToWindow(_activeShowHwnd, VK_ESCAPE);
        }
    }

    private void PublishFallbackIfActive()
    {
        if (!_lastActive) return;
        PublishState(new PptSlideState
        {
            IsSlideShowActive = true,
            CurrentSlideIndex = _fallbackSlideIndex,
            TotalSlides = Math.Max(_fallbackSlideIndex, _lastTotalSlides),
            PresentationName = string.IsNullOrEmpty(_lastName) ? "WPS 演示" : _lastName
        });
    }

    private async Task PollPowerPointAsync()
    {
        if (Interlocked.Exchange(ref _isPolling, 1) == 1)
            return;
        try
        {
            if (!IsEnabled)
            {
                _activeShowHwnd = IntPtr.Zero;
                if (_lastActive)
                    PublishState(new PptSlideState { IsSlideShowActive = false });
                return;
            }

            // 后台轻量 Win32 扫描 PowerPoint / WPS 全版本（含 2019 / 教育版 2019 / 教育版 365）放映窗口
            var detected = await Task.Run(FindActiveSlideShowWindow);
            if (detected.Hwnd == IntPtr.Zero)
            {
                _activeShowHwnd = IntPtr.Zero;
                _fallbackSlideIndex = 1;
                if (_lastActive)
                    PublishState(new PptSlideState { IsSlideShowActive = false });
                return;
            }

            _activeShowHwnd = detected.Hwnd;
            PollPowerPoint(detected.Title);
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private void PollPowerPoint(string detectedTitle = "")
    {
        if (!IsEnabled)
        {
            if (_lastActive)
                PublishState(new PptSlideState { IsSlideShowActive = false });
            return;
        }

        try
        {
            dynamic? app = TryGetRunningPptApp();
            if (app != null)
            {
                int showCount = (int)app.SlideShowWindows.Count;
                if (showCount > 0)
                {
                    dynamic showWin = app.SlideShowWindows[1];
                    dynamic view = showWin.View;
                    dynamic pres = showWin.Presentation;

                    int currentPos = (int)view.CurrentShowPosition;
                    int totalSlides = (int)pres.Slides.Count;
                    string name = (string)(pres.Name ?? "PowerPoint / WPS");

                    if (!_lastActive || currentPos != _lastSlideIndex || totalSlides != _lastTotalSlides || name != _lastName)
                    {
                        PublishState(new PptSlideState
                        {
                            IsSlideShowActive = true,
                            CurrentSlideIndex = currentPos,
                            TotalSlides = totalSlides,
                            PresentationName = name
                        });
                    }
                    return;
                }
            }
        }
        catch
        {
            // COM 未注册、沙箱隔离（部分 WPS 教育版 365）或动画切换瞬时拒绝时自动回退 Win32 窗口检测
        }

        if (_activeShowHwnd != IntPtr.Zero && IsWindow(_activeShowHwnd))
        {
            string fallbackName = string.IsNullOrWhiteSpace(detectedTitle) ? "WPS 演示放映" : detectedTitle;
            if (!_lastActive || _lastName != fallbackName)
            {
                _fallbackSlideIndex = Math.Max(1, _fallbackSlideIndex);
                PublishState(new PptSlideState
                {
                    IsSlideShowActive = true,
                    CurrentSlideIndex = _fallbackSlideIndex,
                    TotalSlides = 0,
                    PresentationName = fallbackName
                });
            }
        }
        else if (_lastActive)
        {
            PublishState(new PptSlideState { IsSlideShowActive = false });
        }
    }

    private void PublishState(PptSlideState state)
    {
        _lastActive = state.IsSlideShowActive;
        _lastSlideIndex = state.CurrentSlideIndex;
        _lastTotalSlides = state.TotalSlides;
        _lastName = state.PresentationName;
        CurrentState = state;
        StateChanged?.Invoke(this, state);
    }

    private static (IntPtr Hwnd, string Title) FindActiveSlideShowWindow()
    {
        IntPtr foundHwnd = IntPtr.Zero;
        string foundTitle = string.Empty;
        int screenW = Math.Max(800, GetSystemMetrics(0));
        int screenH = Math.Max(600, GetSystemMetrics(1));

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            var clsSb = new StringBuilder(128);
            GetClassName(hwnd, clsSb, clsSb.Capacity);
            string cls = clsSb.ToString();

            var titleSb = new StringBuilder(256);
            GetWindowText(hwnd, titleSb, titleSb.Capacity);
            string title = titleSb.ToString();

            if (KnownSlideShowClasses.Contains(cls))
            {
                foundHwnd = hwnd;
                foundTitle = title;
                return false;
            }

            // 兼容 WPS 2019 / 教育版 2019 / 教育版 365 的独立全屏放映窗口，避免将普通最大化编辑窗口误判为放映态
            if (GetWindowRect(hwnd, out RECT rect))
            {
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                bool isFullScreen = w >= screenW * 0.90 && h >= screenH * 0.90;
                if (isFullScreen)
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    string procName = GetProcessNameSafe(pid);
                    bool isOfficeProc = procName is "wpp" or "wps" or "wpscloudsvr" or "powerpnt";
                    if (isOfficeProc)
                    {
                        bool isBorderlessFull = w >= screenW * 0.98 && h >= screenH * 0.98 && (GetWindowLong(hwnd, GWL_STYLE) & WS_CAPTION) == 0;
                        bool explicitSlideTitle =
                            title.Contains("幻灯片放映", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Slide Show", StringComparison.OrdinalIgnoreCase) ||
                            cls.Contains("SlideShow", StringComparison.OrdinalIgnoreCase);
                        bool looksLikeSlideShow =
                            explicitSlideTitle ||
                            (isBorderlessFull && (
                                title.Contains("WPS 演示", StringComparison.OrdinalIgnoreCase) ||
                                title.Contains(".ppt", StringComparison.OrdinalIgnoreCase) ||
                                title.Contains(".dps", StringComparison.OrdinalIgnoreCase) ||
                                cls.StartsWith("Qt5", StringComparison.Ordinal) ||
                                cls.StartsWith("Qt6", StringComparison.Ordinal)));
                        if (looksLikeSlideShow)
                        {
                            foundHwnd = hwnd;
                            foundTitle = title;
                            return false;
                        }
                    }
                }
            }

            return true;
        }, IntPtr.Zero);

        return (foundHwnd, foundTitle);
    }

    private static string GetProcessNameSafe(uint pid)
    {
        if (pid == 0) return string.Empty;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName.ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void SendKeyToWindow(IntPtr hwnd, int vk)
    {
        PostMessage(hwnd, WM_KEYDOWN, (IntPtr)vk, IntPtr.Zero);
        PostMessage(hwnd, WM_KEYUP, (IntPtr)vk, IntPtr.Zero);
    }

    private static object? TryGetRunningPptApp()
    {
        foreach (string progId in ProgIds)
        {
            if (CLSIDFromProgID(progId, out Guid clsid) >= 0)
            {
                int hr = GetActiveObject(ref clsid, IntPtr.Zero, out object? obj);
                if (hr >= 0 && obj != null)
                    return obj;
            }
        }
        return null;
    }

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int VK_PRIOR = 0x21;
    private const int VK_NEXT = 0x22;
    private const int VK_ESCAPE = 0x1B;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private const int GWL_STYLE = -16;
    private const int WS_CAPTION = 0x00C00000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid pclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    public void Dispose()
    {
        _pollTimer.Stop();
    }
}

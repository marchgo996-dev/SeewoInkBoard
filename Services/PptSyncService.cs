using System.Runtime.InteropServices;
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
/// PowerPoint / WPS 演示放映联动服务（无外部 Office PIA 依赖，基于原生 COM Late-Binding）
/// 支持：自动检测放映状态、页码同步、上一页/下一页/退出放映控制、每页独立笔迹保存与恢复
/// </summary>
public sealed class PptSyncService : IDisposable
{
    private readonly DispatcherTimer _pollTimer;
    private int _isPolling;
    private bool _lastActive;
    private int _lastSlideIndex = -1;
    private int _lastTotalSlides;
    private string _lastName = string.Empty;

    private static readonly Guid? PptClsid = ResolveClsid("PowerPoint.Application");
    private static readonly Guid? KwppClsid = ResolveClsid("KWPP.Application");
    private static readonly Guid? KwppAltClsid = ResolveClsid("Kwpp.Application");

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
        try
        {
            object? comObj = TryGetRunningPptApp();
            if (comObj is null)
                return;
            dynamic app = comObj;
            if ((int)app.SlideShowWindows.Count > 0)
            {
                app.SlideShowWindows[1].View.Next();
                PollPowerPoint();
            }
        }
        catch
        {
            // Ignore transient COM busy errors
        }
    }

    public void PreviousSlide()
    {
        try
        {
            object? comObj = TryGetRunningPptApp();
            if (comObj is null)
                return;
            dynamic app = comObj;
            if ((int)app.SlideShowWindows.Count > 0)
            {
                app.SlideShowWindows[1].View.Previous();
                PollPowerPoint();
            }
        }
        catch
        {
            // Ignore transient COM busy errors
        }
    }

    public void ExitSlideShow()
    {
        try
        {
            object? comObj = TryGetRunningPptApp();
            if (comObj is null)
                return;
            dynamic app = comObj;
            if ((int)app.SlideShowWindows.Count > 0)
            {
                app.SlideShowWindows[1].View.Exit();
                PollPowerPoint();
            }
        }
        catch
        {
            // Ignore transient COM busy errors
        }
    }

    private async Task PollPowerPointAsync()
    {
        if (Interlocked.Exchange(ref _isPolling, 1) == 1)
            return;
        try
        {
            if (!IsEnabled)
            {
                if (_lastActive)
                    PublishState(new PptSlideState { IsSlideShowActive = false });
                return;
            }

            // 先在后台用轻量 Win32 FindWindow 判断是否存在 PowerPoint / WPS 放映窗口，
            // 未放映时零 COM 调用、零注册表查询、彻底杜绝 Win10 下书写周期性微卡顿！
            bool hasSlideShow = await Task.Run(HasAnySlideShowWindow);
            if (!hasSlideShow)
            {
                if (_lastActive)
                    PublishState(new PptSlideState { IsSlideShowActive = false });
                return;
            }

            PollPowerPoint();
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private static bool HasAnySlideShowWindow()
    {
        return FindWindow("screenClass", null) != IntPtr.Zero
               || FindWindow("wppSlideShowWindowClass", null) != IntPtr.Zero
               || FindWindow("KPTSlideShowWindowClass", null) != IntPtr.Zero
               || FindWindow("WPPSlideShowWindowClass", null) != IntPtr.Zero;
    }

    private void PollPowerPoint()
    {
        if (!IsEnabled)
        {
            if (_lastActive)
            {
                PublishState(new PptSlideState { IsSlideShowActive = false });
            }
            return;
        }

        try
        {
            dynamic? app = TryGetRunningPptApp();
            if (app == null)
            {
                if (_lastActive)
                    PublishState(new PptSlideState { IsSlideShowActive = false });
                return;
            }

            int showCount = (int)app.SlideShowWindows.Count;
            if (showCount <= 0)
            {
                if (_lastActive)
                    PublishState(new PptSlideState { IsSlideShowActive = false });
                return;
            }

            dynamic showWin = app.SlideShowWindows[1];
            dynamic view = showWin.View;
            dynamic pres = showWin.Presentation;

            int currentPos = (int)view.CurrentShowPosition;
            int totalSlides = (int)pres.Slides.Count;
            string name = (string)(pres.Name ?? "PowerPoint");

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
        }
        catch
        {
            // PowerPoint 正在切换动画或关闭时 COM 可能短暂抛出 RPC_E_CALL_REJECTED，静默跳过本次轮询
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

    private static Guid? ResolveClsid(string progId)
    {
        return CLSIDFromProgID(progId, out Guid clsid) >= 0 ? clsid : null;
    }

    private static object? TryGetRunningPptApp()
    {
        return TryGetActiveByClsid(PptClsid)
               ?? TryGetActiveByClsid(KwppClsid)
               ?? TryGetActiveByClsid(KwppAltClsid);
    }

    private static object? TryGetActiveByClsid(Guid? clsid)
    {
        if (!clsid.HasValue) return null;
        Guid g = clsid.Value;
        int hr = GetActiveObject(ref g, IntPtr.Zero, out object? obj);
        return hr >= 0 ? obj : null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid pclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    public void Dispose()
    {
        _pollTimer.Stop();
    }
}

using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace SeewoInkBoard.Services;

/// <summary>
/// 内存监控与优化服务：
/// - 定时检测进程工作集内存，超过阈值自动回收 LOH/GC 并发起工作集瘦身
/// - 支持用户一键手动内存优化并返回释放前后的 MB 数值
/// </summary>
public sealed class MemoryOptimizerService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private DateTime _lastAutoOptimizeUtc = DateTime.MinValue;

    public bool AutoOptimizeEnabled { get; set; } = true;
    public int AutoThresholdMb { get; set; } = 480;

    public event EventHandler<(double BeforeMb, double AfterMb)>? AutoOptimized;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimumWorkingSetSize, nint maximumWorkingSetSize);

    public MemoryOptimizerService()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += OnTick;
    }

    public void Start() => _timer.Start();
    public void Stop() => _timer.Stop();

    public static double GetCurrentMemoryMb()
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return proc.WorkingSet64 / (1024.0 * 1024.0);
    }

    public (double BeforeMb, double AfterMb) OptimizeNow(Action? beforeGcCleanup = null)
    {
        double before = GetCurrentMemoryMb();
        try
        {
            beforeGcCleanup?.Invoke();

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            using var proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, -1, -1);
        }
        catch { }

        double after = GetCurrentMemoryMb();
        return (before, after);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!AutoOptimizeEnabled)
            return;

        if ((DateTime.UtcNow - _lastAutoOptimizeUtc).TotalSeconds < 60)
            return;

        double currentMb = GetCurrentMemoryMb();
        if (currentMb >= Math.Max(220, AutoThresholdMb))
        {
            _lastAutoOptimizeUtc = DateTime.UtcNow;
            var result = OptimizeNow();
            AutoOptimized?.Invoke(this, result);
        }
    }

    public void Dispose() => _timer.Stop();
}

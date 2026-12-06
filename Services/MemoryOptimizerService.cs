using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace SeewoInkBoard.Services;

/// <summary>
/// Mem Reduct 风格系统级内存清理与自动监控服务：
/// - 内置与 henrypp/memreduct 一致的 Windows Native API 内存清理（工作集 / 系统文件缓存 / 备用列表 / 修改页列表 / 内存合并）
/// - 同时支持调用同目录或 Tools 中的 memreduct.exe -clean（若存在且已提权）
/// - 后台定时监测系统/本进程内存，超过阈值自动清理；并支持一键手动清理
/// </summary>
public sealed class MemoryOptimizerService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private DateTime _lastAutoOptimizeUtc = DateTime.MinValue;

    public bool AutoOptimizeEnabled { get; set; } = true;
    public int AutoThresholdMb { get; set; } = 480;

    public event EventHandler<(double BeforeMb, double AfterMb, int SystemLoadPercent)>? AutoOptimized;

    #region Native Mem Reduct Win32 / NT API

    private const int SystemFileCacheInformation = 21;
    private const int SystemMemoryListInformation = 80;
    private const int SystemCombinePhysicalMemoryInformation = 130;

    private const int MemoryEmptyWorkingSets = 2;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_FILECACHE_INFORMATION
    {
        public nint CurrentSize;
        public nint PeakSize;
        public uint PageFaultCount;
        public nint MinimumWorkingSet;
        public nint MaximumWorkingSet;
        public nint CurrentSizeIncludingTransitionInPages;
        public nint PeakSizeIncludingTransitionInPages;
        public uint TransitionRePurposeCount;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_COMBINE_INFORMATION_EX
    {
        public IntPtr Handle;
        public nuint PagesCombined;
        public uint Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimumWorkingSetSize, nint maximumWorkingSetSize);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion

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

    public static (double UsedMb, double TotalMb, int LoadPercent) GetSystemMemoryInfo()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref ms))
        {
            double total = ms.ullTotalPhys / (1024.0 * 1024.0);
            double avail = ms.ullAvailPhys / (1024.0 * 1024.0);
            return (Math.Max(0, total - avail), total, (int)ms.dwMemoryLoad);
        }
        return (GetCurrentMemoryMb(), 0, 0);
    }

    public (double FreedMb, double CurrentProcMb, int SystemLoadPercent, bool UsedSystemClean) OptimizeNow(Action? beforeGcCleanup = null)
    {
        var sysBefore = GetSystemMemoryInfo();
        double procBefore = GetCurrentMemoryMb();
        bool systemCleaned = false;

        try
        {
            beforeGcCleanup?.Invoke();

            // 1. 回收本进程托管堆与 LOH 碎片
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            // 2. 尝试启用 Mem Reduct 所需特权并执行系统级内存列表清理（工作集 + 备用列表 + 修改页 + 文件缓存 + 内存合并）
            EnablePrivilege("SeProfileSingleProcessPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");

            systemCleaned |= TrySystemMemoryListCommand(MemoryEmptyWorkingSets);
            systemCleaned |= TrySystemMemoryListCommand(MemoryFlushModifiedList);
            systemCleaned |= TrySystemMemoryListCommand(MemoryPurgeStandbyList);
            systemCleaned |= TrySystemMemoryListCommand(MemoryPurgeLowPriorityStandbyList);
            systemCleaned |= TryFlushSystemFileCache();
            TryCombinePhysicalMemory();

            // 3. 精简本进程及所有可访问用户进程的工作集（无管理员权限时也能显著释放内存）
            TrimAccessibleProcesses();

            // 4. 若内置 Native 系统清理未提权生效，则尝试静默调用同目录打包的 memreduct.exe -clean
            if (!systemCleaned)
                TryInvokeBundledMemReduct();
        }
        catch { }

        var sysAfter = GetSystemMemoryInfo();
        double procAfter = GetCurrentMemoryMb();

        double sysFreed = Math.Max(0, sysBefore.UsedMb - sysAfter.UsedMb);
        double procFreed = Math.Max(0, procBefore - procAfter);
        double freed = systemCleaned && sysFreed > procFreed ? sysFreed : Math.Max(sysFreed, procFreed);

        return (freed, procAfter, sysAfter.LoadPercent, systemCleaned);
    }

    private static void EnablePrivilege(string privilegeName)
    {
        try
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
                return;
            try
            {
                if (LookupPrivilegeValue(null, privilegeName, out LUID luid))
                {
                    var tp = new TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Luid = luid,
                        Attributes = SE_PRIVILEGE_ENABLED
                    };
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch { }
    }

    private static bool TrySystemMemoryListCommand(int command)
    {
        IntPtr ptr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(ptr, command);
            int status = NtSetSystemInformation(SystemMemoryListInformation, ptr, sizeof(int));
            return status == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static bool TryFlushSystemFileCache()
    {
        int size = Marshal.SizeOf<SYSTEM_FILECACHE_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            var info = new SYSTEM_FILECACHE_INFORMATION
            {
                MinimumWorkingSet = -1,
                MaximumWorkingSet = -1
            };
            Marshal.StructureToPtr(info, ptr, false);
            int status = NtSetSystemInformation(SystemFileCacheInformation, ptr, size);
            return status == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static void TryCombinePhysicalMemory()
    {
        int size = Marshal.SizeOf<MEMORY_COMBINE_INFORMATION_EX>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(new MEMORY_COMBINE_INFORMATION_EX(), ptr, false);
            NtSetSystemInformation(SystemCombinePhysicalMemoryInformation, ptr, size);
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static void TrimAccessibleProcesses()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(current.Handle, -1, -1);

            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == current.Id || proc.Id <= 4) continue;
                    SetProcessWorkingSetSize(proc.Handle, -1, -1);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }
    }

    private static void TryInvokeBundledMemReduct()
    {
        try
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "memreduct.exe"),
                Path.Combine(baseDir, "Tools", "memreduct", "memreduct", "64", "memreduct.exe")
            ];
            string? exe = candidates.FirstOrDefault(File.Exists);
            if (exe == null) return;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-clean",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(1800);
        }
        catch { }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!AutoOptimizeEnabled)
            return;

        if ((DateTime.UtcNow - _lastAutoOptimizeUtc).TotalSeconds < 60)
            return;

        double currentMb = GetCurrentMemoryMb();
        var sys = GetSystemMemoryInfo();
        if (currentMb >= Math.Max(220, AutoThresholdMb) || sys.LoadPercent >= 86)
        {
            _lastAutoOptimizeUtc = DateTime.UtcNow;
            var result = OptimizeNow();
            AutoOptimized?.Invoke(this, (currentMb, result.CurrentProcMb, result.SystemLoadPercent));
        }
    }

    public void Dispose() => _timer.Stop();
}

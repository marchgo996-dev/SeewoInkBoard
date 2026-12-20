using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SeewoInkBoard.Services;

/// <summary>
/// 方案 2：WebRTC 极速直连底层无边框视频接收窗宿主（调用系统自带 Edge / Chrome 硬件解码，零额外体积）。
/// InkFlow 透明批注层直接叠在全屏视频窗上方，实现 50~80ms 局域网极限低延迟批注。
/// </summary>
public sealed class WebRtcReceiverHost
{
    public static WebRtcReceiverHost Instance { get; } = new();

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int GWL_STYLE = -16;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WS_SYSMENU = 0x00080000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly object _gate = new();
    private Process? _browserProc;

    private WebRtcReceiverHost() { }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                if (_browserProc == null) return false;
                try { return !_browserProc.HasExited; }
                catch { return false; }
            }
        }
    }

    public static void EnsureWindowAboveReceiver(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch { }
    }

    public static string? ResolveBrowserExe()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe")
        ];

        foreach (string p in candidates)
        {
            if (File.Exists(p))
                return p;
        }
        return null;
    }

    public (bool Ok, string Message) Start(int httpPort)
    {
        Stop();

        string? exe = ResolveBrowserExe();
        if (exe == null)
            return (false, "未找到 Microsoft Edge 或 Chrome 浏览器，无法启动 WebRTC 接收窗");

        string profileDir = Path.Combine(AppDataPaths.DataRoot, "webrtc_rx_profile");
        try { Directory.CreateDirectory(profileDir); } catch { }

        int screenW = GetSystemMetrics(SM_CXSCREEN);
        int screenH = GetSystemMetrics(SM_CYSCREEN);
        if (screenW <= 0) screenW = 1920;
        if (screenH <= 0) screenH = 1080;

        string url = $"http://127.0.0.1:{httpPort}/webrtc-rx";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--app=\"{url}\" --window-position=0,0 --window-size={screenW},{screenH} --autoplay-policy=no-user-gesture-required --disable-infobars --no-first-run --user-data-dir=\"{profileDir}\"",
            UseShellExecute = false
        };

        try
        {
            var proc = Process.Start(psi);
            if (proc == null)
                return (false, "无法启动 WebRTC 接收窗口");

            lock (_gate)
            {
                _browserProc = proc;
            }

            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 40; i++)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    try
                    {
                        if (proc.HasExited) return;
                        proc.Refresh();
                        IntPtr hwnd = proc.MainWindowHandle;
                        if (hwnd == IntPtr.Zero) continue;

                        int style = GetWindowLong(hwnd, GWL_STYLE);
                        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
                        SetWindowLong(hwnd, GWL_STYLE, style);
                        SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, screenW, screenH, SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                        return;
                    }
                    catch
                    {
                        return;
                    }
                }
            });

            return (true, "已启动 WebRTC 极速接收窗（无边框底层，工具栏保持置顶）");
        }
        catch (Exception ex)
        {
            return (false, $"启动 WebRTC 接收窗失败：{ex.Message}");
        }
    }

    public void Stop()
    {
        Process? proc;
        lock (_gate)
        {
            proc = _browserProc;
            _browserProc = null;
        }

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
    }
}

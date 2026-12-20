using System.Diagnostics;
using System.IO;

namespace SeewoInkBoard.Services;

/// <summary>
/// 方案 2：WebRTC 极速直连底层无边框视频接收窗宿主（调用系统自带 Edge / Chrome 硬件解码，零额外体积）。
/// InkFlow 透明批注层直接叠在全屏视频窗上方，实现 50~80ms 局域网极限低延迟批注。
/// </summary>
public sealed class WebRtcReceiverHost
{
    public static WebRtcReceiverHost Instance { get; } = new();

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

        string url = $"http://127.0.0.1:{httpPort}/webrtc-rx";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--app=\"{url}\" --start-fullscreen --autoplay-policy=no-user-gesture-required --disable-infobars --no-first-run --user-data-dir=\"{profileDir}\"",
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
            return (true, "已启动 WebRTC 极速接收窗（请保持透明批注模式直接书写）");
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

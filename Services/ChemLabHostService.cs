using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SeewoInkBoard.Services;

/// <summary>
/// 交互式「元素 · 化学实验室」本地宿主服务：
/// 使用轻量级 127.0.0.1 静态 HTTP 服务提供 ChemLab 网页与字体，并通过系统内置 Edge/Chrome
/// 以无边框底层应用窗启动，使 InkFlow 工具栏与透明批注层始终保持置顶，支持边操作实验边批注。
/// </summary>
public sealed class ChemLabHostService
{
    public static ChemLabHostService Instance { get; } = new();

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int GWL_STYLE = -16;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WS_SYSMENU = 0x00080000;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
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
    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private int _port;
    private string _rootDir = string.Empty;

    public event Action? Exited;

    private ChemLabHostService() { }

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

    public int CurrentPort
    {
        get { lock (_gate) return _port; }
    }

    public (bool Ok, string Message) Start(string entryFile = "元素实验室.html")
    {
        Stop();

        string rootDir = Path.Combine(AppContext.BaseDirectory, "ChemLab");
        if (!Directory.Exists(rootDir))
            return (false, "未找到 ChemLab 资源目录，请确认应用安装包完整");

        string entryPath = Path.Combine(rootDir, entryFile);
        if (!File.Exists(entryPath))
        {
            entryFile = "元素实验室.html";
            entryPath = Path.Combine(rootDir, entryFile);
            if (!File.Exists(entryPath))
                return (false, "未找到化学实验室入口页面（元素实验室.html）");
        }

        string? exe = WebRtcReceiverHost.ResolveBrowserExe();
        if (exe == null)
            return (false, "未找到 Microsoft Edge 或 Chrome 浏览器，无法启动化学实验室");

        if (!TryStartServer(rootDir, out int port, out string serverErr))
            return (false, $"启动化学实验室本地服务失败：{serverErr}");

        string profileDir = Path.Combine(AppDataPaths.DataRoot, "chemlab_profile");
        try { Directory.CreateDirectory(profileDir); } catch { }

        int screenW = GetSystemMetrics(SM_CXSCREEN);
        int screenH = GetSystemMetrics(SM_CYSCREEN);
        if (screenW <= 0) screenW = 1920;
        if (screenH <= 0) screenH = 1080;

        string url = $"http://127.0.0.1:{port}/{Uri.EscapeDataString(entryFile)}";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--app=\"{url}\" --window-position=0,0 --window-size={screenW},{screenH} --disable-infobars --no-first-run --user-data-dir=\"{profileDir}\"",
            UseShellExecute = false
        };

        try
        {
            var proc = Process.Start(psi);
            if (proc == null)
            {
                StopServer();
                return (false, "无法启动化学实验室窗口");
            }

            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                bool wasCurrent = false;
                lock (_gate)
                {
                    if (ReferenceEquals(_browserProc, proc))
                    {
                        _browserProc = null;
                        wasCurrent = true;
                    }
                }
                try { proc.Dispose(); } catch { }
                if (wasCurrent)
                {
                    StopServer();
                    Exited?.Invoke();
                }
            };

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

            return (true, "已启动化学实验室");
        }
        catch (Exception ex)
        {
            StopServer();
            return (false, $"启动化学实验室失败：{ex.Message}");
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
                try { proc.Dispose(); } catch { }
            }
        }

        StopServer();
    }

    private bool TryStartServer(string rootDir, out int port, out string error)
    {
        port = 0;
        error = string.Empty;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                _rootDir = Path.GetFullPath(rootDir);
                if (!_rootDir.EndsWith(Path.DirectorySeparatorChar))
                    _rootDir += Path.DirectorySeparatorChar;
                _listener = listener;
                _serverCts = cts;
                _port = port;
            }

            _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private void StopServer()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            listener = _listener;
            cts = _serverCts;
            _listener = null;
            _serverCts = null;
            _port = 0;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch (SocketException)
            {
                client?.Dispose();
                if (ct.IsCancellationRequested) break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 10000;
                using var stream = client.GetStream();

                string? requestLine = await ReadRequestLineAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;

                string[] parts = requestLine.Split(' ');
                if (parts.Length < 2)
                {
                    await WriteStatusAsync(stream, "400 Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                string method = parts[0].ToUpperInvariant();
                if (method != "GET" && method != "HEAD")
                {
                    await WriteStatusAsync(stream, "405 Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                string rawTarget = parts[1];
                int queryIdx = rawTarget.IndexOf('?');
                string rawPath = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;
                int hashIdx = rawPath.IndexOf('#');
                if (hashIdx >= 0) rawPath = rawPath[..hashIdx];

                string decodedPath;
                try { decodedPath = Uri.UnescapeDataString(rawPath); }
                catch { decodedPath = rawPath; }

                if (string.IsNullOrEmpty(decodedPath) || decodedPath == "/")
                    decodedPath = "/元素实验室.html";

                string relativePath = decodedPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);

                string rootFull;
                lock (_gate) rootFull = _rootDir;
                if (string.IsNullOrEmpty(rootFull))
                {
                    await WriteStatusAsync(stream, "503 Service Unavailable", ct).ConfigureAwait(false);
                    return;
                }

                string fullPath;
                try { fullPath = Path.GetFullPath(Path.Combine(rootFull, relativePath)); }
                catch
                {
                    await WriteStatusAsync(stream, "400 Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                if (!fullPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(stream, "403 Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                if (!File.Exists(fullPath))
                {
                    await WriteStatusAsync(stream, "404 Not Found", ct).ConfigureAwait(false);
                    return;
                }

                var fi = new FileInfo(fullPath);
                string contentType = GetContentType(fi.Extension);
                string cacheControl = fi.Extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                    ? "public, max-age=86400"
                    : "no-cache";

                var headerSb = new StringBuilder();
                headerSb.Append("HTTP/1.1 200 OK\r\n");
                headerSb.Append($"Content-Type: {contentType}\r\n");
                headerSb.Append($"Content-Length: {fi.Length}\r\n");
                headerSb.Append($"Cache-Control: {cacheControl}\r\n");
                headerSb.Append("Connection: close\r\n\r\n");

                byte[] headerBytes = Encoding.ASCII.GetBytes(headerSb.ToString());
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

                if (method == "GET")
                {
                    await using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                    await fs.CopyToAsync(stream, ct).ConfigureAwait(false);
                }

                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // 客户端主动断开或取消时静默忽略
            }
        }
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        var ms = new MemoryStream();
        int total = 0;

        while (total < 16384)
        {
            int read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, 16384 - total)), ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buf, 0, read);
            total += read;

            byte[] data = ms.ToArray();
            int headerEnd = IndexOfHeaderEnd(data);
            if (headerEnd >= 0)
            {
                string head = Encoding.ASCII.GetString(data, 0, headerEnd);
                int lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
                return lineEnd >= 0 ? head[..lineEnd] : head;
            }
        }

        return null;
    }

    private static int IndexOfHeaderEnd(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, string status, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(status);
        byte[] resp = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(resp, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string GetContentType(string ext) => ext.ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "application/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".ttf" => "font/ttf",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".ico" => "image/x-icon",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };
}

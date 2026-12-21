using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows.Media.Imaging;

namespace SeewoInkBoard.Services;

public sealed record NetworkAdapterIp(string DisplayName, string IpAddress, bool IsHotspot);

/// <summary>
/// 零管理员权限本地 HTTPS + HTTP 手机扫码无线展台 / 投屏服务器：
/// - 自动生成包含本机热点/局域网所有 IPv4 的自签名 SAN 证书（确保 iPhone Safari 与 Android Chrome 拥有 HTTPS 安全上下文以调用摄像头与屏幕共享）
/// - 支持 HTTP/1.1 Keep-Alive 复用 TLS 连接，实现 20~30 FPS 超低延迟实时传画面
/// - 同时兼容 iPhone Safari（实时摄像头 + 拍照/截屏秒传）与 Android/PC（实时摄像头 + 实时传屏幕 + 拍照秒传）
/// </summary>
public sealed class PhoneCastServer : IDisposable
{
    public const int HttpsPort = 8443;
    public const int HttpPort = 8080;

    private TcpListener? _httpsListener;
    private TcpListener? _httpListener;
    private X509Certificate2? _cert;
    private CancellationTokenSource? _cts;
    private int _isDecoding;
    private long _frameCountWindow;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private double _currentFps;
    private readonly MfH264Decoder _h264Decoder = new();
    private readonly object _wsGate = new();
    private readonly List<Stream> _senderSockets = new();
    private readonly List<Stream> _receiverSockets = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Stream, SemaphoreSlim> _wsWriteLocks = new();
    private string? _lastReceiverViewJson;
    private TaskCompletionSource<BitmapSource?>? _pendingWebRtcSnapTcs;

    private SemaphoreSlim GetWriteLock(Stream stream) =>
        _wsWriteLocks.GetOrAdd(stream, _ => new SemaphoreSlim(1, 1));

    private SeewoInkBoard.Ink.PhoneCastStreamMode _streamMode = SeewoInkBoard.Ink.PhoneCastStreamMode.H264WebCodecs;
    public SeewoInkBoard.Ink.PhoneCastStreamMode StreamMode
    {
        get => _streamMode;
        set
        {
            if (_streamMode != value)
            {
                _streamMode = value;
                _h264Decoder.ResetStream();
                BroadcastStreamModeToSenders();
            }
        }
    }

    private string StreamModeWireName => _streamMode switch
    {
        SeewoInkBoard.Ink.PhoneCastStreamMode.WebRtcDirect => "webrtc",
        SeewoInkBoard.Ink.PhoneCastStreamMode.JpegAdaptive => "jpeg",
        _ => "h264"
    };

    public bool IsRunning { get; private set; }
    public bool IsFrozen { get; set; }
    public bool PreferHdDefault { get; set; } = true;
    public SeewoInkBoard.Ink.ToolbarTheme ActiveTheme { get; set; } = SeewoInkBoard.Ink.ToolbarTheme.ArtistryLight;
    public string ActiveSourceLabel { get; private set; } = "手机无线展台";

    public event EventHandler<BitmapSource>? FrameArrived;
    public event EventHandler<BitmapSource>? PhotoUploaded;
    public event EventHandler<bool>? FreezeStateChanged;
    public event EventHandler<bool>? ScanEnhanceChanged;
    public event EventHandler<(string Status, double Fps)>? StatusChanged;

    public static List<NetworkAdapterIp> GetLocalIpv4Addresses()
    {
        var result = new List<NetworkAdapterIp>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                continue;

            var props = ni.GetIPProperties();
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                string ip = ua.Address.ToString();
                if (ip.StartsWith("169.254.") || ip == "127.0.0.1")
                    continue;

                bool isHotspot = ip == "192.168.137.1" ||
                                 ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                                 ni.Name.Contains("Local Area Connection*", StringComparison.OrdinalIgnoreCase);

                string label = isHotspot
                    ? $"电脑热点 ({ip})"
                    : $"{ni.Name} ({ip})";

                result.Add(new NetworkAdapterIp(label, ip, isHotspot));
            }
        }

        // 优先排电脑热点 (192.168.137.1)，其次 192.168.* 局域网
        return result
            .OrderByDescending(x => x.IsHotspot)
            .ThenByDescending(x => x.IpAddress.StartsWith("192.168."))
            .ThenBy(x => x.IpAddress)
            .ToList();
    }

    public void Start()
    {
        if (IsRunning) return;

        var ips = GetLocalIpv4Addresses().Select(x => x.IpAddress).ToList();
        _cert = CreateSelfSignedCertificate(ips);
        _cts = new CancellationTokenSource();
        IsRunning = true;

        _httpsListener = new TcpListener(IPAddress.Any, HttpsPort);
        _httpsListener.Start();
        _ = AcceptLoopAsync(_httpsListener, useTls: true, _cts.Token);

        try
        {
            _httpListener = new TcpListener(IPAddress.Any, HttpPort);
            _httpListener.Start();
            _ = AcceptLoopAsync(_httpListener, useTls: false, _cts.Token);
        }
        catch
        {
            // HTTP 备用端口被占用时不影响 HTTPS 主服务
        }

        StatusChanged?.Invoke(this, ("等待手机扫码连接...", 0));
    }

    public void Stop()
    {
        IsRunning = false;
        IsFrozen = false;
        try { _cts?.Cancel(); } catch { }
        try { _httpsListener?.Stop(); } catch { }
        try { _httpListener?.Stop(); } catch { }
        _httpsListener = null;
        _httpListener = null;
        _cert?.Dispose();
        _cert = null;
        _cts?.Dispose();
        _cts = null;
        _h264Decoder.ResetStream();
        lock (_wsGate)
        {
            _senderSockets.Clear();
            _receiverSockets.Clear();
        }
        _lastReceiverViewJson = null;
        _pendingWebRtcSnapTcs?.TrySetResult(null);
        _pendingWebRtcSnapTcs = null;
        foreach (var kv in _wsWriteLocks)
        {
            if (_wsWriteLocks.TryRemove(kv.Key, out var sem))
                sem.Dispose();
        }
    }

    public void BroadcastReceiverViewState(double zoom, double panX, double panY, double rotationDeg, bool mirrored, bool fillMode, bool frozen, bool scanEnhanced)
    {
        string json = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{{\"type\":\"rx_view\",\"zoom\":{zoom:0.###},\"panX\":{panX:0.#},\"panY\":{panY:0.#},\"rotation\":{rotationDeg:0.#},\"mirror\":{(mirrored ? "true" : "false")},\"fit\":\"{(fillMode ? "fill" : "contain")}\",\"frozen\":{(frozen ? "true" : "false")},\"scan\":{(scanEnhanced ? "true" : "false")}}}");
        _lastReceiverViewJson = json;
        List<Stream> targets;
        lock (_wsGate)
            targets = _receiverSockets.ToList();
        foreach (var s in targets)
            _ = SendWsTextSafeAsync(s, json);
    }

    public void BroadcastControlToSenders(string type, bool value)
    {
        string field = type == "remote_freeze" ? "frozen" : "scan";
        string json = $"{{\"type\":\"{type}\",\"{field}\":{(value ? "true" : "false")}}}";
        List<Stream> targets;
        lock (_wsGate)
            targets = _senderSockets.ToList();
        foreach (var s in targets)
            _ = SendWsTextSafeAsync(s, json);
    }

    public async Task<BitmapSource?> CaptureWebRtcSnapshotAsync(int timeoutMs = 1500)
    {
        List<Stream> targets;
        lock (_wsGate)
            targets = _receiverSockets.ToList();
        if (targets.Count == 0)
            return null;

        var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingWebRtcSnapTcs = tcs;
        foreach (var s in targets)
            _ = SendWsTextSafeAsync(s, "{\"type\":\"rx_snap\"}");

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        return completed == tcs.Task ? await tcs.Task.ConfigureAwait(false) : null;
    }

    private void BroadcastStreamModeToSenders()
    {
        string json = $"{{\"type\":\"stream_mode\",\"mode\":\"{StreamModeWireName}\"}}";
        List<Stream> targets;
        lock (_wsGate)
            targets = _senderSockets.ToList();
        foreach (var s in targets)
            _ = SendWsTextSafeAsync(s, json);
    }

    private async Task SendWsTextSafeAsync(Stream stream, string text)
    {
        var gate = GetWriteLock(stream);
        bool entered = false;
        try
        {
            await gate.WaitAsync().ConfigureAwait(false);
            entered = true;
            byte[] payload = Encoding.UTF8.GetBytes(text);
            int len = payload.Length;
            byte[] header;
            if (len < 126)
            {
                header = [0x81, (byte)len];
            }
            else if (len < 65536)
            {
                header = [0x81, 126, (byte)(len >> 8), (byte)(len & 0xFF)];
            }
            else
            {
                header = new byte[10];
                header[0] = 0x81;
                header[1] = 127;
                long l = len;
                for (int i = 9; i >= 2; i--)
                {
                    header[i] = (byte)(l & 0xFF);
                    l >>= 8;
                }
            }

            byte[] frame = new byte[header.Length + len];
            Buffer.BlockCopy(header, 0, frame, 0, header.Length);
            Buffer.BlockCopy(payload, 0, frame, header.Length, len);
            await stream.WriteAsync(frame).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch { }
        finally
        {
            if (entered)
            {
                try { gate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, bool useTls, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = HandleClientAsync(client, useTls, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, bool useTls, CancellationToken ct)
    {
        using (client)
        {
            // 关键：关闭 Nagle 算法，彻底消除每帧 200ms TCP Delayed ACK 延迟！
            try
            {
                client.NoDelay = true;
                client.ReceiveBufferSize = 262144;
                client.SendBufferSize = 65536;
            }
            catch { }

            Stream stream = client.GetStream();
            if (useTls)
            {
                if (_cert == null) return;
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _cert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, ct);
                    stream = ssl;
                }
                catch
                {
                    await ssl.DisposeAsync();
                    return;
                }
            }

            var reader = new BufferedStreamReader(stream);
            try
            {
                // HTTP/1.1 Keep-Alive 循环：复用同一 TLS 连接 + 64KB 块缓冲读取，超低延迟 25~30 FPS
                while (!ct.IsCancellationRequested && client.Connected)
                {
                    var req = await ReadHttpRequestAsync(reader, ct);
                    if (req == null)
                        break;

                    if (req.Method == "GET" && req.Path.StartsWith("/ws") && !string.IsNullOrEmpty(req.WebSocketKey))
                    {
                        bool isReceiver = req.Path.Contains("role=receiver", StringComparison.OrdinalIgnoreCase);
                        await HandleWebSocketLoopAsync(stream, reader, req.WebSocketKey, isReceiver, ct);
                        break;
                    }
                    else if (req.Method == "GET" && req.Path.StartsWith("/webrtc-rx", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] rxBytes = Encoding.UTF8.GetBytes(WebRtcReceiverHtml);
                        await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", rxBytes, keepAlive: true, ct);
                    }
                    else if (req.Method == "GET" && (req.Path == "/" || req.Path.StartsWith("/?")))
                    {
                        string html = MobileWebPageHtml
                            .Replace("__INITIAL_THEME_JSON__", ThemeManager.GetMobileThemeJson(ActiveTheme))
                            .Replace("__INITIAL_HD_MODE__", PreferHdDefault ? "true" : "false")
                            .Replace("__INITIAL_STREAM_MODE__", StreamModeWireName);
                        byte[] htmlBytes = Encoding.UTF8.GetBytes(html);
                        await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", htmlBytes, keepAlive: true, ct);
                    }
                    else if (req.Method == "GET" && req.Path.StartsWith("/theme"))
                    {
                        byte[] themeBytes = Encoding.UTF8.GetBytes(ThemeManager.GetMobileThemeJson(ActiveTheme));
                        await WriteHttpResponseAsync(stream, "200 OK", "application/json; charset=utf-8", themeBytes, keepAlive: true, ct);
                    }
                    else if (req.Method == "POST" && req.Path.StartsWith("/frame"))
                    {
                        bool isPhoto = req.QueryMode == "photo";
                        if (req.QueryMode == "screen") ActiveSourceLabel = "无线共享屏幕";
                        else if (isPhoto) ActiveSourceLabel = "手机多图相册";
                        else ActiveSourceLabel = "手机无线摄像头";

                        if (req.Body.Length > 0 && (isPhoto || (!IsFrozen && Volatile.Read(ref _isDecoding) == 0)))
                        {
                            byte[] frameCopy = req.Body;
                            if (isPhoto)
                            {
                                DecodeAndPublishFrame(frameCopy, 0, frameCopy.Length, isPhoto: true);
                            }
                            else
                            {
                                // 非阻塞立即回 ACK，后台异步解码最新帧，大幅降低手机端等待延迟、拉满 FPS
                                _ = Task.Run(() => DecodeAndPublishFrame(frameCopy, 0, frameCopy.Length, isPhoto: false));
                            }
                        }

                        byte[] okBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
                        await WriteHttpResponseAsync(stream, "200 OK", "application/json", okBytes, keepAlive: true, ct);
                    }
                    else if (req.Method == "POST" && req.Path.StartsWith("/control"))
                    {
                        if (req.Path.Contains("action=freeze", StringComparison.OrdinalIgnoreCase))
                        {
                            IsFrozen = true;
                            FreezeStateChanged?.Invoke(this, true);
                        }
                        else if (req.Path.Contains("action=unfreeze", StringComparison.OrdinalIgnoreCase))
                        {
                            IsFrozen = false;
                            FreezeStateChanged?.Invoke(this, false);
                        }
                        else if (req.Path.Contains("action=scan_on", StringComparison.OrdinalIgnoreCase))
                        {
                            ScanEnhanceChanged?.Invoke(this, true);
                        }
                        else if (req.Path.Contains("action=scan_off", StringComparison.OrdinalIgnoreCase))
                        {
                            ScanEnhanceChanged?.Invoke(this, false);
                        }

                        byte[] okBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
                        await WriteHttpResponseAsync(stream, "200 OK", "application/json", okBytes, keepAlive: true, ct);
                    }
                    else if (req.Method == "OPTIONS")
                    {
                        await WriteHttpResponseAsync(stream, "204 No Content", "text/plain", Array.Empty<byte>(), keepAlive: true, ct);
                    }
                    else
                    {
                        byte[] notFound = Encoding.UTF8.GetBytes("Not Found");
                        await WriteHttpResponseAsync(stream, "404 Not Found", "text/plain", notFound, keepAlive: false, ct);
                        break;
                    }
                }
            }
            catch
            {
                // Client disconnected
            }
        }
    }

    private sealed class SimpleHttpRequest
    {
        public string Method { get; init; } = "";
        public string Path { get; init; } = "";
        public string QueryMode { get; init; } = "camera";
        public string WebSocketKey { get; init; } = "";
        public byte[] Body { get; init; } = Array.Empty<byte>();
    }

    private async Task HandleWebSocketLoopAsync(Stream stream, BufferedStreamReader reader, string wsKey, bool isReceiver, CancellationToken ct)
    {
        string acceptKey = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

        string handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);
        await stream.FlushAsync(ct);

        lock (_wsGate)
        {
            if (isReceiver) _receiverSockets.Add(stream);
            else _senderSockets.Add(stream);
        }

        if (!isReceiver)
            _ = SendWsTextSafeAsync(stream, $"{{\"type\":\"stream_mode\",\"mode\":\"{StreamModeWireName}\"}}");

        try
        {
        byte[] header2 = new byte[2];
        byte[] maskKey = new byte[4];
        using var wsFragBuf = new MemoryStream(256 * 1024);
        bool wsFragActive = false;

        while (!ct.IsCancellationRequested)
        {
            if (!await reader.ReadExactAsync(header2, ct)) break;
            bool fin = (header2[0] & 0x80) != 0;
            int opcode = header2[0] & 0x0F;
            bool masked = (header2[1] & 0x80) != 0;
            long payloadLen = header2[1] & 0x7F;

            if (payloadLen == 126)
            {
                byte[] ext = new byte[2];
                if (!await reader.ReadExactAsync(ext, ct)) break;
                payloadLen = (ext[0] << 8) | ext[1];
            }
            else if (payloadLen == 127)
            {
                byte[] ext = new byte[8];
                if (!await reader.ReadExactAsync(ext, ct)) break;
                payloadLen = 0;
                for (int i = 0; i < 8; i++) payloadLen = (payloadLen << 8) | ext[i];
            }

            if (payloadLen < 0 || payloadLen > 12 * 1024 * 1024) break;
            if (masked && !await reader.ReadExactAsync(maskKey, ct)) break;

            byte[] payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
            if (payloadLen > 0 && !await reader.ReadExactAsync(payload, ct)) break;

            if (opcode == 0x8) // Close
                break;

            if (opcode == 0x9) // Ping -> Pong
            {
                if (masked)
                {
                    for (int i = 0; i < payload.Length; i++)
                        payload[i] ^= maskKey[i & 3];
                }
                byte[] pong = new byte[2];
                pong[0] = 0x8A;
                pong[1] = 0x00;
                var pongGate = GetWriteLock(stream);
                await pongGate.WaitAsync(ct);
                try
                {
                    await stream.WriteAsync(pong, ct);
                    await stream.FlushAsync(ct);
                }
                finally
                {
                    pongGate.Release();
                }
                continue;
            }

            if (opcode == 0x1 && payload.Length > 0) // Text signaling frame (WebRTC offer/answer/ice)
            {
                if (masked)
                {
                    for (int i = 0; i < payload.Length; i++)
                        payload[i] ^= maskKey[i & 3];
                }
                string msg = Encoding.UTF8.GetString(payload);
                if (isReceiver && msg.Contains("\"rx_ready\"", StringComparison.Ordinal) && _lastReceiverViewJson != null)
                    _ = SendWsTextSafeAsync(stream, _lastReceiverViewJson);
                List<Stream> relays;
                lock (_wsGate)
                    relays = (isReceiver ? _senderSockets : _receiverSockets).ToList();
                foreach (var target in relays)
                    _ = SendWsTextSafeAsync(target, msg);
                continue;
            }

            // 对实时视频首帧做前置忙闲剪枝：正在定格或上一帧解码未完成时直接跳过 XOR 解掩码与分片分配
            // modeByte == 3 (H.264) 不能丢帧，否则参考帧会花屏！
            if (opcode == 0x2 && payload.Length > 0)
            {
                byte peekMode = (byte)(masked ? (payload[0] ^ maskKey[0]) : payload[0]);
                bool peekPhoto = peekMode == 2;
                bool peekH264 = peekMode == 3;
                if (!peekPhoto && !peekH264 && (IsFrozen || Volatile.Read(ref _isDecoding) != 0))
                {
                    wsFragActive = false;
                    wsFragBuf.SetLength(0);
                    continue;
                }
            }
            else if (opcode == 0x0 && !wsFragActive)
            {
                continue;
            }

            if (masked)
            {
                for (int i = 0; i < payload.Length; i++)
                    payload[i] ^= maskKey[i & 3];
            }

            // RFC 6455 完整重组二进制分片（1920px 高清 JPEG 超过 128KB 时浏览器会拆为 FIN=0 + opcode=0x0 续帧，必须拼完整再解码，彻底消除底部灰条）
            byte[]? fullMessage = null;
            int fullLen = 0;
            if (opcode == 0x2)
            {
                if (fin)
                {
                    wsFragActive = false;
                    fullMessage = payload;
                    fullLen = payload.Length;
                }
                else
                {
                    wsFragBuf.SetLength(0);
                    wsFragBuf.Write(payload, 0, payload.Length);
                    wsFragActive = true;
                    continue;
                }
            }
            else if (opcode == 0x0 && wsFragActive)
            {
                if (wsFragBuf.Length + payload.Length <= 15 * 1024 * 1024)
                    wsFragBuf.Write(payload, 0, payload.Length);
                if (!fin)
                    continue;
                wsFragActive = false;
                fullMessage = wsFragBuf.ToArray();
                fullLen = fullMessage.Length;
                wsFragBuf.SetLength(0);
            }

            if (fullMessage != null && fullLen > 3) // Binary frame: [0]=mode (0=camera,1=screen,2=photo,3=H264 AnnexB,4=WebRTC snap)
            {
                byte modeByte = fullMessage[0];
                if (isReceiver && modeByte == 4 && fullLen > 5)
                {
                    try
                    {
                        using var snapMs = new MemoryStream(fullMessage, 1, fullLen - 1, writable: false);
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = snapMs;
                        bmp.EndInit();
                        bmp.Freeze();
                        _pendingWebRtcSnapTcs?.TrySetResult(bmp);
                    }
                    catch
                    {
                        _pendingWebRtcSnapTcs?.TrySetResult(null);
                    }
                    continue;
                }
                if (modeByte == 3 && fullLen > 4)
                {
                    byte subMode = fullMessage[1];
                    bool isKey = fullMessage[2] != 0;
                    ActiveSourceLabel = subMode == 1 ? "无线共享屏幕 (H.264)" : "手机无线摄像头 (H.264)";
                    if (!IsFrozen)
                    {
                        // 严格顺序在当前 WS 读取线程解码，杜绝线程池乱序与参考帧堆积延迟
                        DecodeAndPublishH264Frame(fullMessage, 3, fullLen - 3, isKey);
                    }
                    continue;
                }

                bool isPhoto = modeByte == 2;
                ActiveSourceLabel = modeByte == 1 ? "无线共享屏幕" : (isPhoto ? "手机多图相册" : "手机无线摄像头");

                if (isPhoto || (!IsFrozen && Volatile.Read(ref _isDecoding) == 0))
                {
                    int jpegLen = fullLen - 1;
                    // 校验 JPEG SOI/EOI 完整性，防止残缺帧解码出灰块；零拷贝偏移传参直接解码
                    if (jpegLen > 4 && fullMessage[1] == 0xFF && fullMessage[2] == 0xD8 &&
                        fullMessage[fullLen - 2] == 0xFF && fullMessage[fullLen - 1] == 0xD9)
                    {
                        var frameBuf = fullMessage;
                        if (isPhoto)
                            DecodeAndPublishFrame(frameBuf, 1, jpegLen, isPhoto: true);
                        else
                            _ = Task.Run(() => DecodeAndPublishFrame(frameBuf, 1, jpegLen, isPhoto: false));
                    }
                }
            }
        }
        }
        finally
        {
            lock (_wsGate)
            {
                if (isReceiver) _receiverSockets.Remove(stream);
                else _senderSockets.Remove(stream);
            }
            if (_wsWriteLocks.TryRemove(stream, out var removedSem))
                removedSem.Dispose();
        }
    }

    private sealed class BufferedStreamReader(Stream stream)
    {
        private readonly byte[] _buf = new byte[65536];
        private int _pos;
        private int _len;

        public async ValueTask<int> ReadByteAsync(CancellationToken ct)
        {
            if (_pos >= _len)
            {
                _len = await stream.ReadAsync(_buf, ct);
                _pos = 0;
                if (_len == 0) return -1;
            }
            return _buf[_pos++];
        }

        public async ValueTask<bool> ReadExactAsync(byte[] dst, CancellationToken ct)
        {
            int offset = 0;
            while (offset < dst.Length)
            {
                int avail = _len - _pos;
                if (avail > 0)
                {
                    int take = Math.Min(avail, dst.Length - offset);
                    Buffer.BlockCopy(_buf, _pos, dst, offset, take);
                    _pos += take;
                    offset += take;
                }
                else
                {
                    int r = await stream.ReadAsync(dst.AsMemory(offset, dst.Length - offset), ct);
                    if (r == 0) return false;
                    offset += r;
                }
            }
            return true;
        }
    }

    private static async Task<SimpleHttpRequest?> ReadHttpRequestAsync(BufferedStreamReader reader, CancellationToken ct)
    {
        var headerBuf = new MemoryStream(512);
        int matchState = 0;

        while (headerBuf.Length < 16384)
        {
            int val = await reader.ReadByteAsync(ct);
            if (val < 0) return null;
            byte b = (byte)val;
            headerBuf.WriteByte(b);

            if ((matchState == 0 || matchState == 2) && b == '\r') matchState++;
            else if ((matchState == 1 || matchState == 3) && b == '\n') matchState++;
            else matchState = b == '\r' ? 1 : 0;

            if (matchState == 4) break;
        }

        string headerText = Encoding.ASCII.GetString(headerBuf.GetBuffer(), 0, (int)headerBuf.Length);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;

        string method = parts[0].ToUpperInvariant();
        string rawPath = parts[1];
        string mode = "camera";
        if (rawPath.Contains("mode=screen", StringComparison.OrdinalIgnoreCase)) mode = "screen";
        else if (rawPath.Contains("mode=photo", StringComparison.OrdinalIgnoreCase)) mode = "photo";

        int contentLength = 0;
        string wsKey = "";
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(lines[i]["Content-Length:".Length..].Trim(), out contentLength);
            }
            else if (lines[i].StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            {
                wsKey = lines[i]["Sec-WebSocket-Key:".Length..].Trim();
            }
        }

        byte[] body = Array.Empty<byte>();
        if (contentLength > 0 && contentLength <= 15 * 1024 * 1024)
        {
            body = new byte[contentLength];
            if (!await reader.ReadExactAsync(body, ct))
                return null;
        }

        return new SimpleHttpRequest { Method = method, Path = rawPath, QueryMode = mode, WebSocketKey = wsKey, Body = body };
    }

    private static async Task WriteHttpResponseAsync(Stream stream, string status, string contentType, byte[] body, bool keepAlive, CancellationToken ct)
    {
        string headers =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Cache-Control: no-store\r\n" +
            $"Connection: {(keepAlive ? "keep-alive" : "close")}\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, ct);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static int TryReadJpegWidth(byte[] buf, int offset, int count)
    {
        int i = offset + 2;
        int end = offset + count;
        while (i + 9 < end)
        {
            if (buf[i] != 0xFF) break;
            byte marker = buf[i + 1];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker is >= 0xC0 and <= 0xC3 or >= 0xC5 and <= 0xC7 or >= 0xC9 and <= 0xCB or >= 0xCD and <= 0xCF)
                return (buf[i + 7] << 8) | buf[i + 8];
            int segLen = (buf[i + 2] << 8) | buf[i + 3];
            if (segLen < 2) break;
            i += 2 + segLen;
        }
        return 0;
    }

    private void DecodeAndPublishFrame(byte[] imageBytes, int offset, int count, bool isPhoto)
    {
        if (!isPhoto && Interlocked.CompareExchange(ref _isDecoding, 1, 0) != 0)
            return;

        try
        {
            using var ms = new MemoryStream(imageBytes, offset, count, writable: false);
            int capW = isPhoto ? 0 : (PreferHdDefault ? 1280 : 800);
            int naturalW = capW > 0 ? TryReadJpegWidth(imageBytes, offset, count) : 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (capW > 0 && naturalW > capW)
                bmp.DecodePixelWidth = capW;
            bmp.StreamSource = ms;
            bmp.EndInit();

            System.Windows.Media.Imaging.BitmapSource ready = bmp;
            if (!isPhoto &&
                bmp.Format != System.Windows.Media.PixelFormats.Bgr32 &&
                bmp.Format != System.Windows.Media.PixelFormats.Bgra32 &&
                bmp.Format != System.Windows.Media.PixelFormats.Pbgra32)
            {
                bmp.Freeze();
                var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap(bmp, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                ready = conv;
            }
            else
            {
                ready.Freeze();
            }

            if (isPhoto)
            {
                StatusChanged?.Invoke(this, ("已收到手机照片", 0));
                PhotoUploaded?.Invoke(this, ready);
                return;
            }

            _frameCountWindow++;
            var elapsed = (DateTime.UtcNow - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = _frameCountWindow / elapsed;
                _frameCountWindow = 0;
                _fpsWindowStart = DateTime.UtcNow;
                StatusChanged?.Invoke(this, ($"已连接 · {ActiveSourceLabel}", _currentFps));
            }

            FrameArrived?.Invoke(this, ready);
        }
        catch
        {
            // Ignore malformed image frame
        }
        finally
        {
            if (!isPhoto)
                Interlocked.Exchange(ref _isDecoding, 0);
        }
    }

    private static X509Certificate2 CreateSelfSignedCertificate(List<string> ips)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=SeewoInkBoard Local Cast", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var ipStr in ips)
        {
            if (IPAddress.TryParse(ipStr, out var ip))
                san.AddIpAddress(ip);
        }
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));

        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        // 重新加载为 Exportable 以供 Windows SChannel SslStream 正常握手
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    private void DecodeAndPublishH264Frame(byte[] annexB, int offset, int count, bool isKeyFrame)
    {
        try
        {
            var bmp = _h264Decoder.DecodeAnnexB(annexB, offset, count, isKeyFrame);
            if (bmp == null)
                return;

            _frameCountWindow++;
            var elapsed = (DateTime.UtcNow - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = _frameCountWindow / elapsed;
                _frameCountWindow = 0;
                _fpsWindowStart = DateTime.UtcNow;
                StatusChanged?.Invoke(this, ($"已连接 · {ActiveSourceLabel}", _currentFps));
            }
            FrameArrived?.Invoke(this, bmp);
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        _h264Decoder.Dispose();
    }

    private const string WebRtcReceiverHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8"/>
<title>InkFlow WebRTC 极速接收端</title>
<style>
  html, body { margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden; background: #000; user-select: none; }
  #viewport { position: fixed; inset: 0; width: 100vw; height: 100vh; transform-origin: 0 0; overflow: hidden;
              display: flex; align-items: center; justify-content: center; will-change: transform; }
  video { width: 100vw; height: 100vh; object-fit: contain; display: block; transform-origin: center center; transition: filter 0.15s ease; }
  video.scan-enhanced { filter: url(#docScanFilter); }
  #hint {
    position: fixed; left: 50%; top: 50%; transform: translate(-50%, -50%);
    color: rgba(255,255,255,0.82); font-family: system-ui, "Microsoft YaHei UI", sans-serif;
    font-size: 16px; pointer-events: none; text-align: center; padding: 12px 20px;
    background: rgba(15,23,42,0.72); border: 1px solid rgba(255,255,255,0.14); border-radius: 14px;
    backdrop-filter: blur(12px);
  }
  #rxHud {
    position: fixed; top: 14px; right: 16px; padding: 6px 12px; border-radius: 999px;
    background: rgba(15,23,42,0.72); border: 1px solid rgba(255,255,255,0.14);
    color: #f8fafc; font-family: system-ui, "Microsoft YaHei UI", sans-serif; font-size: 12px; font-weight: 600;
    backdrop-filter: blur(12px); pointer-events: none; opacity: 0; transition: opacity 0.25s ease;
    display: flex; align-items: center; gap: 6px;
  }
  #rxHud.show { opacity: 1; }
</style>
</head>
<body oncontextmenu="return false">
<svg width="0" height="0" style="position:absolute" aria-hidden="true">
  <defs>
    <filter id="docScanFilter">
      <feColorMatrix type="saturate" values="0.14"/>
      <feComponentTransfer>
        <feFuncR type="linear" slope="1.52" intercept="-0.18"/>
        <feFuncG type="linear" slope="1.52" intercept="-0.18"/>
        <feFuncB type="linear" slope="1.52" intercept="-0.18"/>
      </feComponentTransfer>
      <feConvolveMatrix order="3" kernelMatrix="0 -0.65 0 -0.65 3.6 -0.65 0 -0.65 0" preserveAlpha="true"/>
    </filter>
  </defs>
</svg>
<div id="viewport">
  <video id="remoteVideo" autoplay playsinline muted></video>
</div>
<div id="hint">等待手机 WebRTC 极速直连画面...</div>
<div id="rxHud"></div>
<script>
(function() {
  var viewport = document.getElementById('viewport');
  var video = document.getElementById('remoteVideo');
  var hint = document.getElementById('hint');
  var rxHud = document.getElementById('rxHud');
  var pc = null;
  var ws = null;
  var pendingIce = [];
  var curRot = 0;
  var curMirror = false;
  var curFrozen = false;
  var hudFadeTimer = null;

  function showHud(text, persist) {
    if (!rxHud) return;
    if (hudFadeTimer) { clearTimeout(hudFadeTimer); hudFadeTimer = null; }
    rxHud.textContent = text;
    rxHud.classList.add('show');
    if (!persist) {
      hudFadeTimer = setTimeout(function() { rxHud.classList.remove('show'); }, 2200);
    }
  }

  function applyView(msg) {
    if (!msg) return;
    var z = (typeof msg.zoom === 'number' && msg.zoom > 0.1) ? msg.zoom : 1;
    var px = typeof msg.panX === 'number' ? msg.panX : 0;
    var py = typeof msg.panY === 'number' ? msg.panY : 0;
    viewport.style.transform = 'translate(' + px + 'px,' + py + 'px) scale(' + z + ')';

    video.style.objectFit = (msg.fit === 'fill') ? 'cover' : 'contain';

    curRot = (((msg.rotation || 0) % 360) + 360) % 360;
    curMirror = !!msg.mirror;
    var odd = (curRot === 90 || curRot === 270);
    video.style.width = odd ? '100vh' : '100vw';
    video.style.height = odd ? '100vw' : '100vh';
    video.style.transform = 'rotate(' + curRot + 'deg) scaleX(' + (curMirror ? -1 : 1) + ')';

    video.classList.toggle('scan-enhanced', !!msg.scan);

    var nextFrozen = !!msg.frozen;
    if (nextFrozen !== curFrozen) {
      curFrozen = nextFrozen;
      if (curFrozen) {
        try { video.pause(); } catch (e) {}
        showHud('⏸ 画面已定格', true);
      } else {
        video.play().catch(function() {});
        showHud('▶ 已恢复实时画面', false);
      }
    }
  }

  function sendSnapshot() {
    if (!ws || ws.readyState !== 1) return;
    if (video.readyState < 2 || video.videoWidth <= 0 || video.videoHeight <= 0) return;
    try {
      var vw = video.videoWidth;
      var vh = video.videoHeight;
      var odd = (curRot === 90 || curRot === 270);
      var c = document.createElement('canvas');
      c.width = odd ? vh : vw;
      c.height = odd ? vw : vh;
      var g = c.getContext('2d');
      g.translate(c.width * 0.5, c.height * 0.5);
      g.rotate(curRot * Math.PI / 180);
      if (curMirror) g.scale(-1, 1);
      g.drawImage(video, -vw * 0.5, -vh * 0.5, vw, vh);
      c.toBlob(function(blob) {
        if (!blob || !ws || ws.readyState !== 1) return;
        blob.arrayBuffer().then(function(buf) {
          var bytes = new Uint8Array(buf);
          var pkt = new Uint8Array(bytes.length + 1);
          pkt[0] = 4;
          pkt.set(bytes, 1);
          ws.send(pkt.buffer);
        }).catch(function() {});
      }, 'image/jpeg', 0.92);
    } catch (e) {}
  }

  video.onloadeddata = function() { hint.style.display = 'none'; };
  video.onplaying = function() { hint.style.display = 'none'; showHud('⚡ WebRTC 极速直连', false); };

  function setHint(text) {
    hint.textContent = text;
    hint.style.display = 'block';
  }

  function createPc() {
    if (pc) { try { pc.close(); } catch (e) {} }
    pendingIce = [];
    pc = new RTCPeerConnection({ iceServers: [] });
    pc.ontrack = function(ev) {
      var stream = (ev.streams && ev.streams[0]) ? ev.streams[0] : new MediaStream([ev.track]);
      video.srcObject = stream;
      if (!curFrozen) video.play().catch(function() {});
      hint.style.display = 'none';
    };
    pc.onicecandidate = function(ev) {
      if (ev.candidate && ws && ws.readyState === 1) {
        ws.send(JSON.stringify({ type: 'ice', candidate: ev.candidate }));
      }
    };
    pc.oniceconnectionstatechange = function() {
      var st = pc ? pc.iceConnectionState : '';
      if (st === 'connected' || st === 'completed') {
        hint.style.display = 'none';
        if (!curFrozen) showHud('⚡ WebRTC 极速直连', false);
      } else if (st === 'failed') {
        setHint('ICE 连接失败：请确认手机与电脑在同一局域网或热点（ME Frp 仅支持 H.264/JPEG）');
      } else if (st === 'disconnected' || st === 'closed') {
        setHint('WebRTC 已断开，等待手机重新连接...');
      }
    };
    return pc;
  }

  async function flushPendingIce() {
    if (!pc || !pc.remoteDescription) return;
    while (pendingIce.length > 0) {
      var cand = pendingIce.shift();
      try { await pc.addIceCandidate(new RTCIceCandidate(cand)); } catch (e) {}
    }
  }

  function connect() {
    ws = new WebSocket('ws://' + location.host + '/ws?role=receiver');
    ws.binaryType = 'arraybuffer';
    ws.onopen = function() {
      setHint('信令已连接，等待手机开启摄像头/共享屏幕...');
      ws.send(JSON.stringify({ type: 'rx_ready' }));
    };
    ws.onmessage = async function(ev) {
      if (typeof ev.data !== 'string') return;
      try {
        var msg = JSON.parse(ev.data);
        if (msg.type === 'rx_view') {
          applyView(msg);
        } else if (msg.type === 'rx_snap') {
          sendSnapshot();
        } else if (msg.type === 'offer' && msg.sdp) {
          setHint('收到手机画面请求，正在建立极速连接...');
          var peer = createPc();
          await peer.setRemoteDescription(new RTCSessionDescription(msg.sdp));
          await flushPendingIce();
          var answer = await peer.createAnswer();
          await peer.setLocalDescription(answer);
          ws.send(JSON.stringify({ type: 'answer', sdp: peer.localDescription }));
        } else if (msg.type === 'ice' && msg.candidate) {
          if (pc && pc.remoteDescription) {
            await pc.addIceCandidate(new RTCIceCandidate(msg.candidate));
          } else {
            pendingIce.push(msg.candidate);
          }
        }
      } catch (e) {
        setHint('WebRTC 握手异常: ' + (e && e.message ? e.message : e));
      }
    };
    ws.onclose = function() {
      setHint('信令已断开，正在重连...');
      setTimeout(connect, 1200);
    };
  }
  connect();
})();
</script>
</body>
</html>
""";

    private const string MobileWebPageHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover" />
<meta name="x5-orientation" content="portrait" />
<meta name="x5-fullscreen" content="false" />
<title>无线展台</title>
<style>
  :root { --bar: #0c0d0f; --surface: #111214; --btn: #18191c; --border: #27272a; --text: #f4f4f5; --muted: #a1a1aa; --accent: #2563eb; --accentText: #ffffff; }
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  html, body { margin: 0; height: 100%; background: var(--surface); color: var(--text);
               font-family: -apple-system, BlinkMacSystemFont, "PingFang SC", "HarmonyOS Sans", "MiSans", "Microsoft YaHei", sans-serif;
               overflow: hidden; }
  body { display: flex; flex-direction: column; height: 100vh; height: 100dvh; }

  /* 顶部极简状态条（同步电脑端主题） */
  .topbar { height: 46px; padding: 0 14px; background: var(--bar); border-bottom: 1px solid var(--border);
            display: flex; align-items: center; justify-content: space-between; flex-shrink: 0; transition: background 0.25s, color 0.25s; }
  .brand { font-size: 14px; font-weight: 600; letter-spacing: 0.2px; color: var(--text); }
  .status { display: flex; align-items: center; gap: 6px; font-size: 12px; color: var(--muted);
            max-width: 60%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .dot { width: 7px; height: 7px; border-radius: 50%; background: var(--muted); flex-shrink: 0; transition: background 0.2s; }
  @keyframes livePulse { 0%, 100% { box-shadow: 0 0 0 0 rgba(34, 197, 94, 0.55); } 50% { box-shadow: 0 0 0 5px rgba(34, 197, 94, 0); } }
  .dot.live { background: #22c55e; animation: livePulse 1.8s ease-in-out infinite; }
  .dot.frozen { background: #f59e0b; box-shadow: 0 0 0 3px rgba(245, 158, 11, 0.2); }
  .brand-wrap { display: flex; align-items: center; gap: 7px; min-width: 0; }
  .mode-pill { font-size: 10px; font-weight: 600; padding: 2px 7px; border-radius: 999px;
               background: rgba(56, 189, 248, 0.16); color: var(--accent); border: 1px solid rgba(56, 189, 248, 0.28);
               letter-spacing: 0.2px; flex-shrink: 0; }
  .grid-guide { position: absolute; inset: 0; pointer-events: none; display: none;
                background-image: linear-gradient(to right, rgba(255,255,255,0.12) 1px, transparent 1px),
                                  linear-gradient(to bottom, rgba(255,255,255,0.12) 1px, transparent 1px);
                background-size: 33.333% 33.333%; opacity: 0.65; }

  /* 全黑原生相机取景框 */
  .stage { flex: 1; position: relative; background: #000; display: flex; align-items: center; justify-content: center;
           overflow: hidden; touch-action: none; }
  video, #photoPreview { width: 100%; height: 100%; object-fit: contain; display: none;
                         transform-origin: center center; transition: transform 0.06s linear; touch-action: none; }
  .placeholder { text-align: center; color: #71717a; padding: 24px; font-size: 13px; line-height: 1.8; }
  .placeholder strong { color: #d4d4d8; font-weight: 500; }

  /* 取景框底部悬浮变焦胶囊 */
  .zoom-float { position: absolute; left: 12px; right: 12px; bottom: 12px; display: flex; flex-direction: column;
                align-items: center; gap: 7px; pointer-events: none; }
  .zoom-pills { pointer-events: auto; display: inline-flex; align-items: center; gap: 4px; padding: 4px;
                background: rgba(16, 17, 20, 0.78); border: 1px solid rgba(255,255,255,0.14); border-radius: 999px;
                -webkit-backdrop-filter: blur(10px); backdrop-filter: blur(10px); }
  .zoom-pill { border: none; border-radius: 999px; min-width: 38px; height: 28px; padding: 0 9px;
               font-size: 12px; font-weight: 600; color: #d4d4d8; background: transparent; cursor: pointer; }
  .zoom-pill.active { background: var(--accent); color: var(--accentText); }
  .zoom-slider-row { pointer-events: auto; width: 100%; max-width: 300px; display: flex; align-items: center; gap: 8px;
                     padding: 4px 12px; background: rgba(16, 17, 20, 0.68); border-radius: 999px;
                     border: 1px solid rgba(255,255,255,0.08); }
  .zoom-slider-row span { font-size: 11px; color: #d4d4d8; font-variant-numeric: tabular-nums; min-width: 32px; }
  .zoom-slider-row input[type=range] { flex: 1; height: 3px; accent-color: var(--accent); margin: 0; }

  /* 底部控制面板（同步电脑端主题） */
  .controls { padding: 10px 12px calc(12px + env(safe-area-inset-bottom)); background: var(--surface);
              border-top: 1px solid var(--border); display: grid; gap: 8px; flex-shrink: 0; transition: background 0.25s, color 0.25s; }
  .shutter-flash { position: absolute; inset: 0; background: #ffffff; opacity: 0; pointer-events: none; transition: opacity 0.16s ease-out; }
  .row3 { display: grid; grid-template-columns: 1fr 1fr 1fr; gap: 7px; }
  .row2 { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; }
  .row4 { display: grid; grid-template-columns: repeat(4, 1fr); gap: 7px; }
  button, label.btn { appearance: none; border: 1px solid var(--border); border-radius: 10px; padding: 10px 6px;
                      font-size: 13px; font-weight: 500; color: var(--text); background: var(--btn); cursor: pointer;
                      display: flex; align-items: center; justify-content: center; gap: 5px; user-select: none;
                      touch-action: manipulation; }
  button.primary { background: var(--accent); border-color: var(--accent); color: var(--accentText); font-weight: 600; }
  button.on { background: var(--accent); border-color: var(--accent); color: var(--accentText); }
  button.stop { background: transparent; border-color: rgba(239, 68, 68, 0.45); color: #ef4444; }
  button:active, label.btn:active { transform: scale(0.96); opacity: 0.88; }
  button svg, label.btn svg { width: 15px; height: 15px; stroke: currentColor; fill: none; stroke-width: 1.8;
                              stroke-linecap: round; stroke-linejoin: round; flex-shrink: 0; }
  .mini { font-size: 12px; padding: 9px 4px; }
  .tip { font-size: 11px; color: var(--muted); text-align: center; line-height: 1.45; min-height: 16px;
         padding: 0 4px; word-break: break-word; }
  input[type=file] { display: none; }
</style>
</head>
<body>
<div class="topbar">
  <div class="brand-wrap">
    <div class="brand">InkFlow 展台</div>
    <span id="modeBadge" class="mode-pill">H.264</span>
  </div>
  <div class="status"><span id="statusDot" class="dot"></span><span id="statusBadge">就绪</span></div>
</div>

<div class="stage" id="stageBox">
  <video id="preview" autoplay="autoplay" playsinline="true" webkit-playsinline="true" x5-playsinline="true" x5-video-player-type="h5-page" muted="muted"></video>
  <img id="photoPreview" alt="preview" />
  <div id="gridGuide" class="grid-guide"></div>
  <div id="placeholder" class="placeholder">
    <strong>点击下方「相机」开始实时画面传输</strong><br/>
    也可直接拍照或从相册一次选择多张图片<br/>
    <span id="browserTag" style="color:#52525b"></span>
  </div>

  <div id="shutterFlash" class="shutter-flash"></div>
  <div id="zoomBar" class="zoom-float">
    <div class="zoom-pills">
      <button class="zoom-pill" id="zp05" onclick="switchUltraWide()">0.5x</button>
      <button class="zoom-pill active" id="zp1" onclick="setZoom(1)">1x</button>
      <button class="zoom-pill" id="zp2" onclick="setZoom(2)">2x</button>
      <button class="zoom-pill" id="zp3" onclick="setZoom(3)">3x</button>
    </div>
    <div class="zoom-slider-row">
      <span id="zoomValText">1.0x</span>
      <input id="zoomSlider" type="range" min="1" max="10" step="0.1" value="1" oninput="setZoom(parseFloat(this.value))" onchange="setZoom(parseFloat(this.value))" />
    </div>
  </div>
</div>

<div class="controls">
  <div class="row3">
    <button id="btnStartCamera" class="primary" onclick="startCamera(null, null, null, { userInitiated: true })">
      <svg viewBox="0 0 24 24"><path d="M23 7l-7 5 7 5V7z"/><rect x="1" y="5" width="15" height="14" rx="2"/></svg>
      相机传输
    </button>
    <button id="btnMultiSnap" onclick="snapMultiPhoto()">
      <svg viewBox="0 0 24 24"><rect x="3" y="6" width="14" height="14" rx="2"/><path d="M7 3h11a3 3 0 0 1 3 3v11"/><circle cx="10" cy="13" r="3"/></svg>
      拍多图
    </button>
    <button onclick="startScreen()">
      <svg viewBox="0 0 24 24"><rect x="2" y="3" width="20" height="14" rx="2"/><line x1="8" y1="21" x2="16" y2="21"/><line x1="12" y1="17" x2="12" y2="21"/></svg>
      共享屏幕
    </button>
  </div>
  <div class="row4">
    <button class="mini" id="btnFacing" onclick="switchFacing()">后置 ⇄</button>
    <label class="btn mini" for="cameraSnapInput">拍照</label>
    <label class="btn mini" for="multiPhotoInput">多图</label>
    <label class="btn mini" for="screenVideoInput">录屏文件</label>
  </div>
  <div class="row4">
    <button class="mini" id="btnFreeze" onclick="toggleFreeze()">定格</button>
    <button class="mini on" id="btnQuality" onclick="toggleQuality()">高清</button>
    <button class="mini" id="btnScan" onclick="toggleScanEnhance()">扫描</button>
    <button class="mini stop" onclick="stopStream()">停止</button>
  </div>
  <input id="cameraSnapInput" type="file" accept="image/*" capture="environment" onchange="uploadPhotos(this)" />
  <input id="multiPhotoInput" type="file" accept="image/*" multiple="multiple" onchange="uploadPhotos(this)" />
  <input id="screenVideoInput" type="file" accept="video/*" onchange="streamLocalVideo(this)" />
  <div id="tipText" class="tip">双指可捏合缩放与拖动，定格自动抓取高清帧</div>
</div>

<canvas id="captureCanvas" style="display:none"></canvas>

<script>
var activeStream = null;
var streaming = false;
var cameraReqGen = 0;
var cameraOpenTimer = null;
var cameraFallbackTimer = null;
var pumpTimer = null;
var facingMode = 'environment';
var currentDeviceIndex = -1;
var videoDevices = [];
var currentMode = 'camera';
var sentFrames = 0;
var lastFpsTime = Date.now();
var inFlightRequests = 0;
var currentZoom = 1.0;
var hwZoomConfirmed = 1.0;
var hwZoomMin = 1.0;
var hwZoomMax = 1.0;
var panX = 0.0;
var panY = 0.0;
var pinchStartDist = 0;
var pinchStartZoom = 1.0;
var pinchLastMidX = 0;
var pinchLastMidY = 0;
var localVideoUrl = null;
var isFrozen = false;
var isScanEnhanced = false;
var isHdMode = __INITIAL_HD_MODE__;
var wsConn = null;
var wsReady = false;
var triedBackDeviceIds = {};
var autoWideAttempted = false;
var WIDE_CACHE_KEY = 'seewo_ultrawide_back_id_v2';
var cachedWideDeviceId = '';
try {
  localStorage.removeItem('seewo_ultrawide_id');
  cachedWideDeviceId = localStorage.getItem(WIDE_CACHE_KEY) || '';
} catch (e) {}

var video = document.getElementById('preview');
var btnStartCamera = document.getElementById('btnStartCamera');
var btnFacing = document.getElementById('btnFacing');
var btnFreeze = document.getElementById('btnFreeze');
var btnQuality = document.getElementById('btnQuality');
var btnScan = document.getElementById('btnScan');
var btnMultiSnap = document.getElementById('btnMultiSnap');
var shutterFlash = document.getElementById('shutterFlash');
var multiSnapCount = 0;
var multiSnapBusy = false;
var photoPreview = document.getElementById('photoPreview');
var placeholder = document.getElementById('placeholder');
var canvas = document.getElementById('captureCanvas');
var ctx = canvas.getContext('2d');
var badge = document.getElementById('statusBadge');
var statusDot = document.getElementById('statusDot');
var tipText = document.getElementById('tipText');
var zoomBar = document.getElementById('zoomBar');
var zoomSlider = document.getElementById('zoomSlider');
var zoomValText = document.getElementById('zoomValText');
var stageBox = document.getElementById('stageBox');

function updateModeBadge() {
  var mb = document.getElementById('modeBadge');
  if (!mb) return;
  mb.textContent = preferredStreamMode === 'webrtc' ? 'WebRTC 直连' : (preferredStreamMode === 'jpeg' ? 'JPEG 兼容' : 'H.264 硬编');
}

function setStatus(msg, state) {
  badge.textContent = msg;
  if (statusDot) {
    statusDot.className = state === 'live' ? 'dot live' : (state === 'frozen' ? 'dot frozen' : 'dot');
  }
  var guide = document.getElementById('gridGuide');
  if (guide) guide.style.display = (streaming && currentMode === 'camera' && !isFrozen) ? 'block' : 'none';
  if (btnStartCamera) {
    var camLive = streaming && currentMode === 'camera';
    btnStartCamera.innerHTML = '<svg viewBox="0 0 24 24"><path d="M23 7l-7 5 7 5V7z"/><rect x="1" y="5" width="15" height="14" rx="2"/></svg> ' + (camLive ? '正在传输' : '相机传输');
  }
}

function detectBrowserName() {
  var ua = navigator.userAgent || '';
  if (/MQQBrowser|QQBrowser/i.test(ua)) return 'QQ浏览器';
  if (/HuaweiBrowser|HMSCore/i.test(ua)) return '华为浏览器';
  if (/MiuiBrowser|XiaoMi/i.test(ua)) return '小米浏览器';
  if (/HeyTapBrowser|OPPO/i.test(ua)) return 'OPPO浏览器';
  if (/VivoBrowser/i.test(ua)) return 'vivo浏览器';
  if (/SamsungBrowser/i.test(ua)) return '三星浏览器';
  if (/UCBrowser/i.test(ua)) return 'UC浏览器';
  if (/Quark/i.test(ua)) return '夸克浏览器';
  if (/EdgA|Edg/i.test(ua)) return 'Edge 浏览器';
  if (/Firefox/i.test(ua)) return 'Firefox';
  if (/Chrome/i.test(ua)) return 'Chrome';
  if (/Safari/i.test(ua)) return 'Safari';
  return '手机浏览器';
}

if (btnQuality) {
  btnQuality.textContent = isHdMode ? '高清' : '流畅';
  btnQuality.className = isHdMode ? 'mini on' : 'mini';
}
document.getElementById('browserTag').textContent = detectBrowserName();

function updateFacingButton() {
  if (!btnFacing) return;
  btnFacing.textContent = facingMode === 'user' ? '前置 ⇄' : '后置 ⇄';
}
updateFacingButton();

// 双指捏合缩放 + 双指拖动平移画面（阻止浏览器缩放整个网页）
stageBox.addEventListener('touchstart', function(e) {
  if (streaming && e.touches && e.touches.length === 2) {
    e.preventDefault();
    var dx = e.touches[0].clientX - e.touches[1].clientX;
    var dy = e.touches[0].clientY - e.touches[1].clientY;
    pinchStartDist = Math.sqrt(dx * dx + dy * dy);
    pinchStartZoom = currentZoom;
    pinchLastMidX = (e.touches[0].clientX + e.touches[1].clientX) * 0.5;
    pinchLastMidY = (e.touches[0].clientY + e.touches[1].clientY) * 0.5;
  }
}, { passive: false });

stageBox.addEventListener('touchmove', function(e) {
  if (streaming && e.touches && e.touches.length === 2 && pinchStartDist > 10) {
    e.preventDefault();
    var dx = e.touches[0].clientX - e.touches[1].clientX;
    var dy = e.touches[0].clientY - e.touches[1].clientY;
    var dist = Math.sqrt(dx * dx + dy * dy);
    var midX = (e.touches[0].clientX + e.touches[1].clientX) * 0.5;
    var midY = (e.touches[0].clientY + e.touches[1].clientY) * 0.5;
    var moveX = midX - pinchLastMidX;
    var moveY = midY - pinchLastMidY;
    pinchLastMidX = midX;
    pinchLastMidY = midY;

    setZoom(pinchStartZoom * (dist / pinchStartDist));

    var dz = currentZoom / Math.max(0.1, hwZoomConfirmed);
    if (dz > 1.02) {
      var rect = video.getBoundingClientRect();
      var refW = Math.max(120, rect.width || stageBox.clientWidth || 320);
      var refH = Math.max(120, rect.height || stageBox.clientHeight || 240);
      var maxShift = (1.0 - 1.0 / dz) * 0.5;
      panX = Math.max(-maxShift, Math.min(maxShift, panX - (moveX / refW) / dz));
      panY = Math.max(-maxShift, Math.min(maxShift, panY - (moveY / refH) / dz));
      applyDigitalPreviewZoom();
    }
  }
}, { passive: false });

function ensureHttpsHint() {
  if (location.protocol !== 'https:' && location.hostname !== 'localhost') {
    var httpsUrl = 'https://' + location.hostname + ':8443/';
    setStatus('请切换 HTTPS 模式');
    tipText.innerHTML = '当前为 HTTP 模式，调用摄像头/录屏需要 HTTPS。<a href="' + httpsUrl + '" style="color:#38bdf8;font-weight:700">点此一键切换 HTTPS</a>（证书提示点“继续访问”即可），或直接使用「📷 拍照连传 / 🖼 选多张图」。';
    return false;
  }
  return true;
}

function getLegacyUserMedia(constraints) {
  if (navigator.mediaDevices && navigator.mediaDevices.getUserMedia) {
    return navigator.mediaDevices.getUserMedia(constraints);
  }
  var legacy = navigator.webkitGetUserMedia || navigator.mozGetUserMedia || navigator.getUserMedia;
  if (!legacy) {
    return Promise.reject(new Error('当前浏览器未开放摄像头接口'));
  }
  return new Promise(function(resolve, reject) {
    legacy.call(navigator, constraints, resolve, reject);
  });
}

function setupCameraZoomCapabilities() {
  hwZoomConfirmed = 1.0;
  hwZoomMin = 1.0;
  hwZoomMax = 1.0;
  currentZoom = 1.0;
  zoomSlider.value = '1';
  zoomValText.textContent = '1.0x';
  video.style.transform = 'none';
  updateZoomPills();

  if (!activeStream) return;
  var tracks = activeStream.getVideoTracks();
  if (!tracks || tracks.length === 0) return;
  var track = tracks[0];
  try {
    if (typeof track.getCapabilities === 'function') {
      var caps = track.getCapabilities();
      if (caps && caps.zoom && typeof caps.zoom.max === 'number' && caps.zoom.max > 1) {
        hwZoomMin = (typeof caps.zoom.min === 'number' && caps.zoom.min > 0) ? caps.zoom.min : 1.0;
        hwZoomMax = Math.min(16.0, caps.zoom.max);
        zoomSlider.min = String(hwZoomMin < 0.95 ? hwZoomMin : 1);
      } else {
        zoomSlider.min = '1';
      }
    }
  } catch (e) {}
}

function applyDigitalPreviewZoom() {
  var digitalFallback = currentZoom / Math.max(0.1, hwZoomConfirmed);
  if (digitalFallback <= 1.01) {
    panX = 0;
    panY = 0;
    video.style.transform = 'none';
  } else {
    var maxShift = (1.0 - 1.0 / digitalFallback) * 0.5;
    panX = Math.max(-maxShift, Math.min(maxShift, panX));
    panY = Math.max(-maxShift, Math.min(maxShift, panY));
    var txPct = (-panX * 100 * digitalFallback).toFixed(2);
    var tyPct = (-panY * 100 * digitalFallback).toFixed(2);
    video.style.transform = 'translate(' + txPct + '%, ' + tyPct + '%) scale(' + digitalFallback.toFixed(2) + ')';
  }
}

function ensureWebSocket() {
  if (typeof WebSocket !== 'function') return;
  if (wsConn && (wsConn.readyState === 0 || wsConn.readyState === 1)) return;
  try {
    var proto = location.protocol === 'https:' ? 'wss://' : 'ws://';
    wsConn = new WebSocket(proto + location.host + '/ws');
    wsConn.binaryType = 'arraybuffer';
    wsConn.onopen = function() {
      wsReady = true;
      if (preferredStreamMode === 'webrtc' && activeStream && streaming && !isFrozen) startWebRtcPublish();
    };
    wsConn.onmessage = function(ev) {
      if (typeof ev.data !== 'string') return;
      try {
        var msg = JSON.parse(ev.data);
        if (msg.type === 'stream_mode' && msg.mode) {
          preferredStreamMode = msg.mode;
          updateModeBadge();
          if (msg.mode === 'webrtc') {
            if (activeStream && streaming && !isFrozen) startWebRtcPublish();
          } else {
            stopWebRtcPublish();
            if (msg.mode !== 'h264') stopH264Encoder();
            if (streaming && !isFrozen) scheduleNextPump(0);
          }
        } else if (msg.type === 'remote_freeze') {
          var nextFr = !!msg.frozen;
          if (nextFr !== isFrozen) {
            isFrozen = nextFr;
            btnFreeze.textContent = isFrozen ? '恢复' : '定格';
            btnFreeze.className = isFrozen ? 'mini on' : 'mini';
            if (isFrozen) {
              try { video.pause(); } catch (e) {}
              setStatus('电脑端已定格', 'frozen');
            } else {
              try { video.play(); } catch (e) {}
              setStatus('已恢复实时传输', 'live');
              scheduleNextPump(0);
            }
          }
        } else if (msg.type === 'remote_scan') {
          isScanEnhanced = !!msg.scan;
          btnScan.textContent = isScanEnhanced ? '扫描：开' : '扫描';
          btnScan.className = isScanEnhanced ? 'mini on' : 'mini';
          tipText.textContent = isScanEnhanced ? '已同步开启文档扫描增强' : '已恢复原图';
        } else if (msg.type === 'rx_ready') {
          if (preferredStreamMode === 'webrtc' && activeStream && streaming && !isFrozen) startWebRtcPublish();
        } else if (msg.type === 'answer' && msg.sdp && rtcPc) {
          rtcPc.setRemoteDescription(new RTCSessionDescription(msg.sdp)).then(function() {
            flushPendingRtcIce();
          }).catch(function() {});
        } else if (msg.type === 'ice' && msg.candidate) {
          if (rtcPc && rtcPc.remoteDescription) {
            rtcPc.addIceCandidate(new RTCIceCandidate(msg.candidate)).catch(function() {});
          } else {
            pendingRtcIce.push(msg.candidate);
          }
        }
      } catch (e) {}
    };
    wsConn.onclose = function() { wsReady = false; };
    wsConn.onerror = function() { wsReady = false; };
  } catch (e) {
    wsReady = false;
  }
}

var preferredStreamMode = "__INITIAL_STREAM_MODE__";
updateModeBadge();
var h264Encoder = null;
var h264CfgKey = '';
var h264FrameIdx = 0;
var h264Disabled = false;
var rtcPc = null;
var pendingRtcIce = [];

function flushPendingRtcIce() {
  if (!rtcPc || !rtcPc.remoteDescription) return;
  while (pendingRtcIce.length > 0) {
    var cand = pendingRtcIce.shift();
    try { rtcPc.addIceCandidate(new RTCIceCandidate(cand)).catch(function() {}); } catch (e) {}
  }
}

function stopH264Encoder() {
  if (h264Encoder) {
    try { h264Encoder.close(); } catch (e) {}
    h264Encoder = null;
    h264CfgKey = '';
  }
}

function stopWebRtcPublish() {
  pendingRtcIce = [];
  if (rtcPc) {
    try { rtcPc.close(); } catch (e) {}
    rtcPc = null;
  }
}

function applyWebRtcQuality() {
  if (activeStream && activeStream.getVideoTracks) {
    var tracks = activeStream.getVideoTracks();
    for (var ti = 0; ti < tracks.length; ti++) {
      try {
        tracks[ti].contentHint = isHdMode ? 'detail' : 'motion';
      } catch (e) {}
    }
  }
  if (!rtcPc || typeof rtcPc.getSenders !== 'function') return;
  try {
    var senders = rtcPc.getSenders();
    for (var i = 0; i < senders.length; i++) {
      var sender = senders[i];
      if (!sender || !sender.track || sender.track.kind !== 'video') continue;
      if (typeof sender.getParameters !== 'function' || typeof sender.setParameters !== 'function') continue;
      var params = sender.getParameters() || {};
      if (!params.encodings || params.encodings.length === 0) params.encodings = [{}];
      if (isHdMode) {
        params.encodings[0].maxBitrate = 6000000;
        params.encodings[0].scaleResolutionDownBy = 1.0;
        params.encodings[0].maxFramerate = 30;
        params.degradationPreference = 'maintain-resolution';
      } else {
        params.encodings[0].maxBitrate = 1200000;
        params.encodings[0].scaleResolutionDownBy = 2.0;
        params.encodings[0].maxFramerate = 24;
        params.degradationPreference = 'maintain-framerate';
      }
      sender.setParameters(params).catch(function() {});
    }
  } catch (e) {}
}

function startWebRtcPublish() {
  if (!activeStream || typeof RTCPeerConnection !== 'function') return;
  if (!wsReady || !wsConn || wsConn.readyState !== 1) return;
  stopWebRtcPublish();
  stopH264Encoder();
  try {
    rtcPc = new RTCPeerConnection({ iceServers: [] });
    activeStream.getVideoTracks().forEach(function(t) { rtcPc.addTrack(t, activeStream); });
    applyWebRtcQuality();
    rtcPc.onicecandidate = function(ev) {
      if (ev.candidate && wsConn && wsConn.readyState === 1) {
        wsConn.send(JSON.stringify({ type: 'ice', candidate: ev.candidate }));
      }
    };
    rtcPc.onconnectionstatechange = function() {
      if (rtcPc && rtcPc.connectionState === 'connected') {
        applyWebRtcQuality();
        setStatus('WebRTC 极速直连中', 'live');
      }
    };
    rtcPc.createOffer().then(function(offer) {
      return rtcPc.setLocalDescription(offer);
    }).then(function() {
      if (wsConn && wsConn.readyState === 1 && rtcPc.localDescription) {
        wsConn.send(JSON.stringify({ type: 'offer', sdp: rtcPc.localDescription }));
        setStatus('WebRTC 正在握手...', 'live');
      }
    }).catch(function() {
      stopWebRtcPublish();
    });
  } catch (e) {
    stopWebRtcPublish();
  }
}

function ensureH264Encoder(w, h) {
  if (h264Disabled || typeof VideoEncoder !== 'function' || !window.isSecureContext) return false;
  var ew = Math.max(2, w & ~1);
  var eh = Math.max(2, h & ~1);
  var bitrate = isHdMode ? 4500000 : 1000000;
  var key = ew + 'x' + eh + ':' + bitrate;
  if (h264Encoder && h264CfgKey === key && h264Encoder.state === 'configured') return true;
  stopH264Encoder();
  try {
    var subMode = currentMode === 'screen' ? 1 : 0;
    h264Encoder = new VideoEncoder({
      output: function(chunk) {
        if (!wsReady || !wsConn || wsConn.readyState !== 1) return;
        if (wsConn.bufferedAmount > 180000 && chunk.type !== 'key') return;
        var out = new Uint8Array(3 + chunk.byteLength);
        out[0] = 3;
        out[1] = subMode;
        out[2] = chunk.type === 'key' ? 1 : 0;
        chunk.copyTo(out.subarray(3));
        try { wsConn.send(out.buffer); } catch (e) {}
        sentFrames++;
        var now = Date.now();
        if (now - lastFpsTime >= 1000) {
          var fps = Math.round(sentFrames * 1000 / (now - lastFpsTime));
          setStatus('H.264 硬编 ' + fps + 'fps · ' + ew + 'x' + eh, 'live');
          sentFrames = 0;
          lastFpsTime = now;
        }
      },
      error: function() {
        h264Disabled = true;
        stopH264Encoder();
      }
    });
    h264Encoder.configure({
      codec: 'avc1.42001f',
      width: ew,
      height: eh,
      bitrate: bitrate,
      framerate: 24,
      latencyMode: 'realtime',
      hardwareAcceleration: 'prefer-hardware',
      avc: { format: 'annexb' }
    });
    h264CfgKey = key;
    h264FrameIdx = 0;
    return true;
  } catch (e) {
    h264Disabled = true;
    stopH264Encoder();
    return false;
  }
}

function sendFrameFast(modeName, blob, onDone, onFail) {
  if (wsReady && wsConn && wsConn.readyState === 1 && wsConn.bufferedAmount < 600000) {
    var modeByte = modeName === 'screen' ? 1 : (modeName === 'photo' ? 2 : 0);
    if (typeof Blob === 'function') {
      try {
        wsConn.send(new Blob([new Uint8Array([modeByte]), blob]));
        onDone();
        return;
      } catch (e) {}
    }
    if (typeof blob.arrayBuffer === 'function') {
      blob.arrayBuffer().then(function(buf) {
        try {
          var jpegBytes = new Uint8Array(buf);
          var packet = new Uint8Array(jpegBytes.length + 1);
          packet[0] = modeByte;
          packet.set(jpegBytes, 1);
          wsConn.send(packet.buffer);
          onDone();
        } catch (e) {
          postJpegBlob('/frame?mode=' + modeName, blob, onDone, onFail);
        }
      }, function() { postJpegBlob('/frame?mode=' + modeName, blob, onDone, onFail); });
      return;
    }
    var fr = new FileReader();
    fr.onload = function() {
      try {
        var jpegBytes = new Uint8Array(fr.result);
        var packet = new Uint8Array(jpegBytes.length + 1);
        packet[0] = modeByte;
        packet.set(jpegBytes, 1);
        wsConn.send(packet.buffer);
        onDone();
      } catch (e) {
        postJpegBlob('/frame?mode=' + modeName, blob, onDone, onFail);
      }
    };
    fr.onerror = function() { postJpegBlob('/frame?mode=' + modeName, blob, onDone, onFail); };
    fr.readAsArrayBuffer(blob);
    return;
  }
  postJpegBlob('/frame?mode=' + modeName, blob, onDone, onFail);
}

function isFrontCameraLabel(label) {
  var lbl = (label || '').toLowerCase();
  return lbl.indexOf('front') >= 0 || lbl.indexOf('user') >= 0 || lbl.indexOf('selfie') >= 0 ||
    lbl.indexOf('facetime') >= 0 || lbl.indexOf('前置') >= 0 || lbl.indexOf('正面') >= 0 ||
    lbl.indexOf('前面') >= 0 || lbl.indexOf('前摄') >= 0 || lbl.indexOf('自拍') >= 0 ||
    lbl.indexOf('原深感') >= 0;
}

function isBackCameraLabel(label) {
  if (isFrontCameraLabel(label)) return false;
  var lbl = (label || '').toLowerCase();
  return lbl.indexOf('back') >= 0 || lbl.indexOf('rear') >= 0 || lbl.indexOf('environment') >= 0 ||
    lbl.indexOf('后置') >= 0 || lbl.indexOf('背面') >= 0 || lbl.indexOf('后面') >= 0 ||
    lbl.indexOf('后摄') >= 0 || lbl.indexOf('主摄') >= 0;
}

function isAuxNonWideBackLabel(label) {
  var lbl = (label || '').toLowerCase();
  return lbl.indexOf('tele') >= 0 || lbl.indexOf('长焦') >= 0 || lbl.indexOf('macro') >= 0 ||
    lbl.indexOf('微距') >= 0 || lbl.indexOf('depth') >= 0 || lbl.indexOf('ir') >= 0 ||
    lbl.indexOf('tof') >= 0;
}

function pickCameraDeviceIdByFacing(devs, targetFacing, excludeId) {
  if (!devs || devs.length === 0) return null;
  var wantFront = (targetFacing === 'user');
  var i, d, id, lbl;
  if (wantFront) {
    for (i = 0; i < devs.length; i++) {
      d = devs[i]; id = d.deviceId; lbl = d.label || '';
      if (id && id !== excludeId && isFrontCameraLabel(lbl)) return id;
    }
    for (i = 0; i < devs.length; i++) {
      d = devs[i]; id = d.deviceId; lbl = d.label || '';
      if (id && id !== excludeId && !isBackCameraLabel(lbl)) return id;
    }
  } else {
    for (i = 0; i < devs.length; i++) {
      d = devs[i]; id = d.deviceId; lbl = d.label || '';
      if (id && id !== excludeId && isBackCameraLabel(lbl) && !isAuxNonWideBackLabel(lbl)) return id;
    }
    for (i = 0; i < devs.length; i++) {
      d = devs[i]; id = d.deviceId; lbl = d.label || '';
      if (id && id !== excludeId && isBackCameraLabel(lbl)) return id;
    }
    for (i = 0; i < devs.length; i++) {
      d = devs[i]; id = d.deviceId; lbl = d.label || '';
      if (id && id !== excludeId && !isFrontCameraLabel(lbl)) return id;
    }
  }
  for (i = 0; i < devs.length; i++) {
    d = devs[i]; id = d.deviceId;
    if (id && id !== excludeId) return id;
  }
  return null;
}

function switchUltraWide() {
  if (!streaming || currentMode !== 'camera') {
    tipText.textContent = '请先开启「实时传摄像头」再切换 0.5x 超广角镜头。';
    return;
  }
  if (facingMode !== 'environment') {
    facingMode = 'environment';
    updateFacingButton();
    autoWideAttempted = false;
    startCamera(null);
    return;
  }
  // 方案 1：如果当前镜头原生支持硬件超广角变焦（zoom.min < 1），零延迟直接切到真实光学 0.5x
  if (hwZoomMin < 0.95) {
    setZoom(hwZoomMin);
    tipText.textContent = '已切换至真实硬件超广角 (' + hwZoomMin.toFixed(1) + 'x)。';
    return;
  }
  // 方案 2：仅尝试带明确 wide/ultra 标识或未失败过的后置镜头，且带 2.5 秒超时保护与自动回退，绝不黑屏卡死！
  refreshVideoDevices().then(function(devs) {
    var backDevs = [];
    for (var i = 0; i < devs.length; i++) {
      if (!isFrontCameraLabel(devs[i].label || '')) {
        backDevs.push(devs[i]);
      }
    }
    if (backDevs.length < 2) {
      setZoom(1.0);
      tipText.textContent = '当前浏览器仅开放了 1 颗主摄（手机系统未向网页开放 0.5x 超广角副摄）。';
      return;
    }

    var curTrack = activeStream ? activeStream.getVideoTracks()[0] : null;
    var curId = (curTrack && typeof curTrack.getSettings === 'function') ? curTrack.getSettings().deviceId : '';
    var pick = findExplicitWideBackDevice(backDevs, curId, triedBackDeviceIds);
    if (!pick) {
      for (var k = 0; k < backDevs.length; k++) {
        var id2 = backDevs[k].deviceId;
        if (id2 !== curId && !triedBackDeviceIds[id2]) { pick = id2; break; }
      }
    }
    if (!pick) {
      triedBackDeviceIds = {};
      setZoom(1.0);
      tipText.textContent = '已轮询全部可用后置镜头，当前手机系统未向网页开放可用的 0.5x 超广角镜头。';
      return;
    }

    trySwitchToWideDevice(pick, curId, '该副摄不支持网页输出，已自动切回主摄。');
  });
}

function findExplicitWideBackDevice(devs, excludeId, skipMap) {
  for (var j = 0; j < devs.length; j++) {
    var id = devs[j].deviceId;
    var l = (devs[j].label || '').toLowerCase();
    if (id === excludeId) continue;
    if (skipMap && skipMap[id]) continue;
    if (isFrontCameraLabel(l)) continue;
    if (isAuxNonWideBackLabel(l)) continue;
    if (l.indexOf('ultra') >= 0 || l.indexOf('wide') >= 0 || l.indexOf('0.5') >= 0 || l.indexOf('0.6') >= 0 || l.indexOf('广角') >= 0) {
      return id;
    }
  }
  return null;
}

function trySwitchToWideDevice(pickId, fallbackId, failTip) {
  setStatus('正在切换广角镜头...');
  triedBackDeviceIds[pickId] = true;
  if (cameraFallbackTimer) { clearTimeout(cameraFallbackTimer); cameraFallbackTimer = null; }
  var myFallbackGen = cameraReqGen + 1;
  cameraFallbackTimer = setTimeout(function() {
    cameraFallbackTimer = null;
    if (cameraReqGen !== myFallbackGen) return;
    if (!streaming || video.videoWidth <= 0) {
      tipText.textContent = failTip || '该广角镜头不支持网页输出，已自动切回主摄。';
      startCamera(fallbackId || null);
    }
  }, 2500);

  facingMode = 'environment';
  updateFacingButton();
  startCamera(pickId, function() {
    if (cameraFallbackTimer) { clearTimeout(cameraFallbackTimer); cameraFallbackTimer = null; }
    cachedWideDeviceId = pickId;
    try { localStorage.setItem(WIDE_CACHE_KEY, pickId); } catch (e) {}
    tipText.textContent = '已开启广角镜头，视野更广；支持双指缩放与一键定格高清！';
  }, function() {
    if (cameraFallbackTimer) { clearTimeout(cameraFallbackTimer); cameraFallbackTimer = null; }
    if (cachedWideDeviceId === pickId) {
      cachedWideDeviceId = '';
      try { localStorage.removeItem(WIDE_CACHE_KEY); } catch (e) {}
    }
    tipText.textContent = failTip || '该广角镜头不支持网页输出，已自动切回主摄。';
    startCamera(fallbackId || null);
  });
}

function setZoom(z) {
  if (isNaN(z)) return;
  var minZ = hwZoomMin < 0.95 ? hwZoomMin : 1.0;
  z = Math.max(minZ, Math.min(10.0, Math.round(z * 10) / 10));
  currentZoom = z;
  zoomSlider.value = String(z);
  zoomValText.textContent = z.toFixed(1) + 'x';
  updateZoomPills();

  // 绝不把画面缩小加黑边：仅在硬件光学变焦生效或 >=1.0x 放大时处理
  hwZoomConfirmed = 1.0;
  applyDigitalPreviewZoom();

  if ((hwZoomMax > 1.05 || hwZoomMin < 0.95) && activeStream && currentMode === 'camera') {
    var tracks = activeStream.getVideoTracks();
    if (tracks && tracks.length > 0) {
      var track = tracks[0];
      var hwTarget = Math.min(hwZoomMax, Math.max(hwZoomMin, z));
      try {
        var res = track.applyConstraints({ advanced: [{ zoom: hwTarget }] });
        if (res && typeof res.then === 'function') {
          res.then(function() {
            try {
              var st = typeof track.getSettings === 'function' ? track.getSettings() : null;
              if (st && typeof st.zoom === 'number' && Math.abs(st.zoom - hwTarget) < 0.25) {
                hwZoomConfirmed = Math.max(0.2, st.zoom);
                applyDigitalPreviewZoom();
              }
            } catch (e) {}
          }).catch(function() {
            hwZoomConfirmed = 1.0;
            applyDigitalPreviewZoom();
          });
        }
      } catch (e) {
        hwZoomConfirmed = 1.0;
        applyDigitalPreviewZoom();
      }
    }
  }
}

function updateZoomPills() {
  var pairs = [[0.5, 'zp05'], [1, 'zp1'], [2, 'zp2'], [3, 'zp3']];
  for (var i = 0; i < pairs.length; i++) {
    var el = document.getElementById(pairs[i][1]);
    if (el) {
      el.className = Math.abs(currentZoom - pairs[i][0]) < 0.15 ? 'zoom-pill active' : 'zoom-pill';
    }
  }
}

function refreshVideoDevices() {
  if (!navigator.mediaDevices || typeof navigator.mediaDevices.enumerateDevices !== 'function') return Promise.resolve([]);
  return navigator.mediaDevices.enumerateDevices().then(function(list) {
    videoDevices = [];
    for (var i = 0; i < list.length; i++) {
      if (list[i].kind === 'videoinput') videoDevices.push(list[i]);
    }
    return videoDevices;
  }).catch(function() { return []; });
}

function openCameraStream(preferExactDeviceId, reqGen) {
  // 快速渐进式请求 4:3 全传感器流，若部分机型仅输出 16:9 则在裁剪管线居中裁切为 4:3，避免长串 exact 试探导致按钮无响应
  var tries = [];
  if (preferExactDeviceId) {
    tries.push({
      video: { deviceId: { exact: preferExactDeviceId }, width: { ideal: 1920 }, height: { ideal: 1440 }, aspectRatio: { exact: 4 / 3 }, resizeMode: 'none', frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { deviceId: { exact: preferExactDeviceId }, width: { ideal: 1920 }, height: { ideal: 1440 }, aspectRatio: { ideal: 4 / 3 }, resizeMode: 'none', frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { deviceId: { exact: preferExactDeviceId } },
      audio: false
    });
    tries.push({
      video: { facingMode: { ideal: facingMode } },
      audio: false
    });
    tries.push({ video: true, audio: false });
  } else {
    tries.push({
      video: { facingMode: { exact: facingMode }, width: { ideal: 1920 }, height: { ideal: 1440 }, aspectRatio: { exact: 4 / 3 }, resizeMode: 'none', frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { facingMode: { exact: facingMode }, width: { ideal: 1920 }, height: { ideal: 1440 }, aspectRatio: { ideal: 4 / 3 }, resizeMode: 'none', frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { facingMode: { exact: facingMode }, aspectRatio: { ideal: 4 / 3 } },
      audio: false
    });
    tries.push({
      video: { facingMode: { exact: facingMode } },
      audio: false
    });
    tries.push({ video: true, audio: false });
  }

  function stopTracksOf(stream) {
    if (!stream || !stream.getTracks) return;
    try {
      var ts = stream.getTracks();
      for (var i = 0; i < ts.length; i++) ts[i].stop();
    } catch (e) {}
  }

  var idx = 0;
  function tryNext(lastErr) {
    if (typeof reqGen === 'number' && reqGen !== cameraReqGen) {
      return Promise.reject({ name: 'StaleRequest', message: 'stale' });
    }
    if (idx >= tries.length) return Promise.reject(lastErr || new Error('无法打开摄像头'));
    var c = tries[idx++];
    return getLegacyUserMedia(c).then(function(stream) {
      if (typeof reqGen === 'number' && reqGen !== cameraReqGen) {
        stopTracksOf(stream);
        return Promise.reject({ name: 'StaleRequest', message: 'stale' });
      }
      return stream;
    }).catch(function(err) {
      if (err && (err.name === 'NotAllowedError' || err.name === 'StaleRequest')) throw err;
      return tryNext(err);
    });
  }
  return tryNext(null);
}

function startCamera(preferExactDeviceId, onReadyCb, onFailCb, opts) {
  if (!ensureHttpsHint()) return;
  opts = opts || {};
  var myGen = ++cameraReqGen;
  if (cameraOpenTimer) { clearTimeout(cameraOpenTimer); cameraOpenTimer = null; }
  if (cameraFallbackTimer) { clearTimeout(cameraFallbackTimer); cameraFallbackTimer = null; }
  var hadActiveStream = !!activeStream;
  stopStream(true);
  ensureWebSocket();
  currentMode = 'camera';
  panX = 0;
  panY = 0;
  updateFacingButton();

  setStatus('正在打开' + (facingMode === 'user' ? '前置' : '后置') + '摄像头...');

  var useCachedWide = (facingMode === 'environment' && !preferExactDeviceId && !opts.skipCachedWide && !!cachedWideDeviceId);
  var requestedId = preferExactDeviceId || (useCachedWide ? cachedWideDeviceId : null);

  function stopTracksOf(stream) {
    if (!stream || !stream.getTracks) return;
    try {
      var ts = stream.getTracks();
      for (var i = 0; i < ts.length; i++) ts[i].stop();
    } catch (e) {}
  }

  function onStreamReady(stream, usedCached) {
      if (myGen !== cameraReqGen) { stopTracksOf(stream); return; }
      var tracks = stream.getVideoTracks();
      var track = (tracks && tracks.length > 0) ? tracks[0] : null;
      var settings = (track && typeof track.getSettings === 'function') ? track.getSettings() : {};
      var activeId = settings.deviceId || '';
      var actualFacing = settings.facingMode || '';
      var trackLabel = (track && track.label) ? track.label : '';

      if (usedCached && (actualFacing === 'user' || isFrontCameraLabel(trackLabel))) {
        cachedWideDeviceId = '';
        try { localStorage.removeItem(WIDE_CACHE_KEY); } catch (e) {}
      }

      var wantFront = (facingMode === 'user');
      var gotSameAsAvoid = !!(opts.avoidDeviceId && activeId && activeId === opts.avoidDeviceId);
      var gotWrongFacing = (wantFront && (actualFacing === 'environment' || isBackCameraLabel(trackLabel))) ||
        (!wantFront && (actualFacing === 'user' || isFrontCameraLabel(trackLabel)));

      if ((gotSameAsAvoid || gotWrongFacing) && !opts.triedFacingFix) {
        refreshVideoDevices().then(function(devs) {
          if (myGen !== cameraReqGen) { stopTracksOf(stream); return; }
          var altId = pickCameraDeviceIdByFacing(devs, facingMode, activeId || opts.avoidDeviceId || '');
          if (altId && altId !== activeId) {
            stopTracksOf(stream);
            startCamera(altId, onReadyCb, onFailCb, { skipCachedWide: true, triedFacingFix: true, forceDelay: true });
            return;
          }
          finishReady();
        });
        return;
      }

      function finishReady() {
        if (myGen !== cameraReqGen) { stopTracksOf(stream); return; }
        activeStream = stream;
        setupCameraZoomCapabilities();
        refreshVideoDevices().then(function(devs) {
          if (myGen !== cameraReqGen || activeStream !== stream) return;
          if (activeId) {
            for (var i = 0; i < devs.length; i++) {
              if (devs[i].deviceId === activeId) { currentDeviceIndex = i; break; }
            }
          }
          // 后置模式首次打开：优先硬件超广角变焦 (hwZoomMin < 0.95)，否则自动匹配标签含超广角的后置镜头
          if (facingMode === 'environment' && !preferExactDeviceId && !autoWideAttempted) {
            autoWideAttempted = true;
            if (hwZoomMin < 0.95) {
              setZoom(hwZoomMin);
              tipText.textContent = '已直接开启 0.5x 广角镜头，支持双指缩放与一键定格高清！';
            } else if (!usedCached) {
              var widePick = findExplicitWideBackDevice(devs, activeId, triedBackDeviceIds);
              if (widePick) {
                trySwitchToWideDevice(widePick, activeId, '已自动回退至后置主摄，可随时轻点 0.5x 切换广角');
                return;
              }
            }
          }
        });
        beginSendingStream((facingMode === 'user' ? '前置' : (hwZoomMin < 0.95 || usedCached || preferExactDeviceId ? '广角' : '后置')) + '摄像头');
        tipText.textContent = '已开启实时摄像头（' + (facingMode === 'user' ? '前置' : '后置') + '），支持双指缩放/拖动与一键定格高清！';
        if (typeof onReadyCb === 'function') onReadyCb();
      }

      finishReady();
  }

  function handleFinalError(err) {
    if (myGen !== cameraReqGen || (err && err.name === 'StaleRequest')) return;
    if (hadActiveStream && (opts.retryCount || 0) < 1 && err && (err.name === 'NotReadableError' || err.name === 'AbortError')) {
      cameraOpenTimer = setTimeout(function() {
        cameraOpenTimer = null;
        if (myGen !== cameraReqGen) return;
        startCamera(preferExactDeviceId, onReadyCb, onFailCb, {
          skipCachedWide: true,
          avoidDeviceId: opts.avoidDeviceId,
          triedFacingFix: opts.triedFacingFix,
          retryCount: (opts.retryCount || 0) + 1
        });
      }, 260);
      return;
    }
    if (!preferExactDeviceId && (!err || err.name !== 'NotAllowedError') && !opts.triedFacingFix) {
      refreshVideoDevices().then(function(devs) {
        if (myGen !== cameraReqGen) return;
        var altId = pickCameraDeviceIdByFacing(devs, facingMode, opts.avoidDeviceId || '');
        if (altId) {
          startCamera(altId, onReadyCb, onFailCb, { skipCachedWide: true, triedFacingFix: true, retryCount: opts.retryCount || 0 });
          return;
        }
        if (typeof onFailCb === 'function') { onFailCb(err); return; }
        setStatus('摄像头打开失败');
        tipText.textContent = '无法打开摄像头：' + (err && err.message ? err.message : '权限被拒绝或设备被占用') + '（请确认已允许' + detectBrowserName() + '使用相机）';
      });
      return;
    }
    if (typeof onFailCb === 'function') { onFailCb(err); return; }
    setStatus('摄像头打开失败');
    tipText.textContent = '无法打开摄像头：' + (err && err.message ? err.message : '权限被拒绝或设备被占用') + '（请确认已允许' + detectBrowserName() + '使用相机）';
  }

  function doOpen() {
    if (myGen !== cameraReqGen) return;
    openCameraStream(requestedId, myGen).then(function(stream) {
      onStreamReady(stream, useCachedWide);
    }).catch(function(err) {
      if (myGen !== cameraReqGen || (err && err.name === 'StaleRequest')) return;
      if (useCachedWide && (!err || err.name !== 'NotAllowedError')) {
        cachedWideDeviceId = '';
        try { localStorage.removeItem(WIDE_CACHE_KEY); } catch (e) {}
        openCameraStream(null, myGen).then(function(stream) {
          onStreamReady(stream, false);
        }).catch(handleFinalError);
        return;
      }
      handleFinalError(err);
    });
  }

  // 用户首次点击直接在手势回调内同步调用 getUserMedia（保留 iOS/Android 用户激活态）；仅切换镜头时等待 150ms 释放硬件
  if (hadActiveStream || opts.forceDelay) {
    cameraOpenTimer = setTimeout(function() {
      cameraOpenTimer = null;
      doOpen();
    }, 150);
  } else {
    doOpen();
  }
}

function switchFacing() {
  var prevId = '';
  if (activeStream && activeStream.getVideoTracks) {
    var ts = activeStream.getVideoTracks();
    if (ts && ts.length > 0 && typeof ts[0].getSettings === 'function') {
      prevId = ts[0].getSettings().deviceId || '';
    }
  }
  facingMode = (facingMode === 'environment') ? 'user' : 'environment';
  updateFacingButton();
  if (facingMode === 'environment') {
    autoWideAttempted = false;
  }
  if (!streaming || currentMode !== 'camera') {
    setStatus('已设为' + (facingMode === 'user' ? '前置' : '后置') + '摄像头');
    return;
  }
  startCamera(null, null, null, { skipCachedWide: true, avoidDeviceId: prevId });
}

function tryGetDisplayStream() {
  if (navigator.mediaDevices && typeof navigator.mediaDevices.getDisplayMedia === 'function') {
    return navigator.mediaDevices.getDisplayMedia({ video: { frameRate: { ideal: 20, max: 30 } }, audio: false })
      .catch(function(err) {
        if (err && err.name === 'NotAllowedError') throw err;
        return navigator.mediaDevices.getDisplayMedia({ video: true });
      });
  }
  if (typeof navigator.getDisplayMedia === 'function') {
    return navigator.getDisplayMedia({ video: true });
  }
  if (navigator.mediaDevices && typeof navigator.mediaDevices.getUserMedia === 'function' && /Firefox/i.test(navigator.userAgent)) {
    return navigator.mediaDevices.getUserMedia({ video: { mediaSource: 'screen' }, audio: false });
  }
  return Promise.reject({ code: 'UNSUPPORTED' });
}

function startScreen() {
  if (!ensureHttpsHint()) return;
  stopStream();
  currentMode = 'screen';
  setStatus('请求屏幕录制权限...');

  tryGetDisplayStream().then(function(stream) {
    activeStream = stream;
    currentZoom = 1.0;
    hwZoomConfirmed = 1.0;
    hwZoomMax = 1.0;
    var tracks = activeStream.getVideoTracks();
    if (tracks && tracks.length > 0) {
      tracks[0].onended = function() { stopStream(); };
    }
    beginSendingStream('网页实时录屏');
    tipText.textContent = '已开启网页实时录屏，电脑白板自动自适应屏幕大小，可直接批注。';
  }).catch(function(err) {
    var bName = detectBrowserName();
    if (err && err.code === 'UNSUPPORTED') {
      setStatus(bName + '系统限制网页录屏');
      var isIOS = /iPhone|iPad|iPod/i.test(navigator.userAgent);
      if (isIOS) {
        tipText.innerHTML = '<b>苹果系统内核限制：</b>iOS Safari 底层未开放网页 <code>getDisplayMedia</code> 录屏接口。<br/>• <b>替代 1</b>：点上方「🎬 传录屏视频」把系统录屏实时推流到电脑白板播放并批注。<br/>• <b>替代 2</b>：电脑装 AirPlay 接收端（如 UxPlay / 5KPlayer / 幕享）+ 控制中心「屏幕镜像」整机实时同屏。';
      } else {
        tipText.innerHTML = '<b>' + bName + ' 内核限制：</b>安卓手机版浏览器内核底层未开放网页 <code>getDisplayMedia</code> 录屏。<br/>• <b>零延迟实时共享整机屏幕</b>：请在电脑扫码窗点击「打开 Windows 无线投屏接收」，手机下拉点「无线投屏 / 多屏互动」即可实时同屏并批注！<br/>• <b>或点上方「🎬 传录屏视频」</b>直接把手机录屏实时播放到白板。';
      }
    } else {
      setStatus('已取消网页录屏');
      tipText.textContent = '未授予屏幕录制权限，可再次点击「🖥 网页实时录屏」重试。';
    }
  });
}

function streamLocalVideo(input) {
  var file = input.files && input.files[0];
  if (!file) return;
  stopStream();
  currentMode = 'screen';
  currentZoom = 1.0;
  hwZoomConfirmed = 1.0;
  hwZoomMax = 1.0;
  if (localVideoUrl) { URL.revokeObjectURL(localVideoUrl); localVideoUrl = null; }
  localVideoUrl = URL.createObjectURL(file);
  photoPreview.style.display = 'none';
  placeholder.style.display = 'none';
  video.style.display = 'block';
  video.srcObject = null;
  video.src = localVideoUrl;
  video.loop = true;
  var p = video.play();
  if (p && typeof p.catch === 'function') p.catch(function() {});
  streaming = true;
  sentFrames = 0;
  lastFpsTime = Date.now();
  setStatus('录屏视频播放推流中...');
  tipText.textContent = '正在将手机录屏视频实时推流到电脑白板，可随时点击「❄ 定格画面」暂停讲解！';
  input.value = '';
  pumpNextFrame();
}

function beginSendingStream(label) {
  photoPreview.style.display = 'none';
  placeholder.style.display = 'none';
  video.style.display = 'block';
  video.srcObject = activeStream;
  var p = video.play();
  if (p && typeof p.catch === 'function') p.catch(function() {});
  streaming = true;
  sentFrames = 0;
  lastFpsTime = Date.now();
  setStatus(label + '...');
  pumpNextFrame();
}

function canvasToJpegBlob(quality, callback) {
  if (typeof canvas.toBlob === 'function') {
    try {
      canvas.toBlob(function(blob) {
        if (blob) { callback(blob); return; }
        callback(dataUrlToBlob(canvas.toDataURL('image/jpeg', quality)));
      }, 'image/jpeg', quality);
      return;
    } catch (e) {}
  }
  callback(dataUrlToBlob(canvas.toDataURL('image/jpeg', quality)));
}

function dataUrlToBlob(dataUrl) {
  var parts = dataUrl.split(',');
  var bin = atob(parts[1]);
  var arr = new Uint8Array(bin.length);
  for (var i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
  return new Blob([arr], { type: 'image/jpeg' });
}

function postJpegBlob(url, blob, onDone, onFail) {
  if (typeof fetch === 'function') {
    fetch(url, { method: 'POST', headers: { 'Content-Type': 'image/jpeg' }, body: blob })
      .then(function() { onDone(); })
      .catch(function() { onFail(); });
    return;
  }
  var xhr = new XMLHttpRequest();
  xhr.open('POST', url, true);
  xhr.setRequestHeader('Content-Type', 'image/jpeg');
  xhr.onload = function() { onDone(); };
  xhr.onerror = function() { onFail(); };
  xhr.send(blob);
}

function sendControl(action) {
  var url = '/control?action=' + action;
  if (typeof fetch === 'function') {
    fetch(url, { method: 'POST' }).catch(function() {});
    return;
  }
  var xhr = new XMLHttpRequest();
  xhr.open('POST', url, true);
  xhr.send();
}

function toggleQuality() {
  isHdMode = !isHdMode;
  btnQuality.textContent = isHdMode ? '高清' : '流畅';
  btnQuality.className = isHdMode ? 'mini on' : 'mini';
  tipText.textContent = isHdMode ? '超清模式 (2560×1920 · 高码率细节优先)' : '流畅模式 (960×720 · 省带宽高帧率)';
  if (activeStream && currentMode === 'camera' && activeStream.getVideoTracks) {
    var ts = activeStream.getVideoTracks();
    if (ts && ts.length > 0 && typeof ts[0].applyConstraints === 'function') {
      ts[0].applyConstraints({
        width: { ideal: isHdMode ? 2560 : 960 },
        height: { ideal: isHdMode ? 1920 : 720 }
      }).catch(function() {});
    }
  }
  applyWebRtcQuality();
  if (preferredStreamMode === 'h264') {
    stopH264Encoder();
  }
}

function compute43SourceCrop(vw, vh, digitalZoom) {
  var baseW = vw;
  var baseH = vh;
  if (currentMode === 'camera' && vw > 0 && vh > 0) {
    if (vw >= vh && vw / vh > 1.38) {
      baseW = Math.round(vh * 4 / 3);
    } else if (vh > vw && vh / vw > 1.38) {
      baseH = Math.round(vw * 4 / 3);
    }
  }
  var baseX = (vw - baseW) * 0.5;
  var baseY = (vh - baseH) * 0.5;
  if (digitalZoom > 1.02) {
    var sw = baseW / digitalZoom;
    var sh = baseH / digitalZoom;
    var sx = Math.max(baseX, Math.min(baseX + baseW - sw, baseX + (baseW - sw) * 0.5 + panX * baseW));
    var sy = Math.max(baseY, Math.min(baseY + baseH - sh, baseY + (baseH - sh) * 0.5 + panY * baseH));
    return { sx: sx, sy: sy, sw: sw, sh: sh };
  }
  return { sx: baseX, sy: baseY, sw: baseW, sh: baseH };
}

function captureCamera43Blob(preferTakePhoto, maxOutSide, quality, onBlob) {
  var track = (activeStream && activeStream.getVideoTracks && activeStream.getVideoTracks().length > 0)
    ? activeStream.getVideoTracks()[0] : null;
  var digitalZoom = currentZoom / Math.max(0.1, hwZoomConfirmed);

  function fromVideo() {
    if (video.readyState < 2 || video.videoWidth <= 0) { onBlob(null); return; }
    var vw = video.videoWidth;
    var vh = video.videoHeight;
    var crop = compute43SourceCrop(vw, vh, digitalZoom);
    var sc = Math.max(crop.sw, crop.sh) > maxOutSide ? (maxOutSide / Math.max(crop.sw, crop.sh)) : 1;
    canvas.width = Math.round(crop.sw * sc);
    canvas.height = Math.round(crop.sh * sc);
    ctx.drawImage(video, crop.sx, crop.sy, crop.sw, crop.sh, 0, 0, canvas.width, canvas.height);
    canvasToJpegBlob(quality, onBlob);
  }

  if (preferTakePhoto && currentMode === 'camera' && track && typeof window.ImageCapture === 'function') {
    try {
      var ic = new ImageCapture(track);
      ic.takePhoto().then(function(photoBlob) {
        if (!photoBlob) { fromVideo(); return; }
        var u = URL.createObjectURL(photoBlob);
        var im = new Image();
        im.onload = function() {
          var iw = im.width, ih = im.height;
          var crop = compute43SourceCrop(iw, ih, digitalZoom);
          var needProcess = digitalZoom > 1.02 || Math.abs(crop.sw - iw) > 4 || Math.abs(crop.sh - ih) > 4 || photoBlob.size > 10 * 1024 * 1024;
          if (!needProcess) {
            URL.revokeObjectURL(u);
            onBlob(photoBlob);
            return;
          }
          var sc = Math.max(crop.sw, crop.sh) > maxOutSide ? (maxOutSide / Math.max(crop.sw, crop.sh)) : 1;
          canvas.width = Math.round(crop.sw * sc);
          canvas.height = Math.round(crop.sh * sc);
          ctx.drawImage(im, crop.sx, crop.sy, crop.sw, crop.sh, 0, 0, canvas.width, canvas.height);
          URL.revokeObjectURL(u);
          canvasToJpegBlob(quality, onBlob);
        };
        im.onerror = function() { URL.revokeObjectURL(u); fromVideo(); };
        im.src = u;
      }).catch(fromVideo);
      return;
    } catch (e) {}
  }

  fromVideo();
}

function sendHighResStillBeforeFreeze(doneCb) {
  if (!streaming) { doneCb(); return; }
  captureCamera43Blob(true, 3600, 0.93, function(blob) {
    if (!blob) { doneCb(); return; }
    postJpegBlob('/frame?mode=' + currentMode, blob, doneCb, doneCb);
  });
}

function flashMultiSnapShutter() {
  if (!shutterFlash) return;
  shutterFlash.style.opacity = '0.78';
  setTimeout(function() { shutterFlash.style.opacity = '0'; }, 140);
}

function snapMultiPhoto() {
  if (multiSnapBusy) return;
  if (!streaming || currentMode !== 'camera') {
    if (!ensureHttpsHint()) {
      var fallbackInput = document.getElementById('cameraSnapInput');
      if (fallbackInput) fallbackInput.click();
      return;
    }
    setStatus('正在开启广角连拍...');
    startCamera(null, function() {
      var waitCount = 0;
      function waitReady() {
        if (video.readyState >= 2 && video.videoWidth > 0) {
          snapMultiPhoto();
          return;
        }
        if (++waitCount < 15) setTimeout(waitReady, 100);
        else tipText.textContent = '广角镜头已就绪，轻点「拍多图」连续拍照传到电脑白板！';
      }
      setTimeout(waitReady, 180);
    }, function() {
      var fallbackInput = document.getElementById('cameraSnapInput');
      if (fallbackInput) fallbackInput.click();
    });
    return;
  }

  multiSnapBusy = true;
  flashMultiSnapShutter();
  setStatus('正在连拍第 ' + (multiSnapCount + 1) + ' 张...');
  captureCamera43Blob(true, 3200, 0.92, function(blob) {
    if (!blob) {
      multiSnapBusy = false;
      setStatus('取景尚未就绪');
      return;
    }
    postJpegBlob('/frame?mode=photo', blob, function() {
      multiSnapBusy = false;
      multiSnapCount++;
      if (btnMultiSnap) {
        btnMultiSnap.innerHTML = '<svg viewBox="0 0 24 24"><rect x="3" y="6" width="14" height="14" rx="2"/><path d="M7 3h11a3 3 0 0 1 3 3v11"/><circle cx="10" cy="13" r="3"/></svg> 拍多图 (' + multiSnapCount + ')';
        btnMultiSnap.className = 'on';
      }
      tipText.textContent = '已连拍 ' + multiSnapCount + ' 张并传入白板相册，移动作业纸继续点击「拍多图」！';
    }, function() {
      multiSnapBusy = false;
      tipText.textContent = '网络发送失败，请重试拍多图';
    });
  });
}

function toggleFreeze() {
  if (!streaming && photoPreview.style.display !== 'block') {
    tipText.textContent = '请先开启相机或屏幕传输';
    return;
  }
  isFrozen = !isFrozen;
  btnFreeze.textContent = isFrozen ? '恢复' : '定格';
  btnFreeze.className = isFrozen ? 'mini on' : 'mini';
  if (streaming) {
    if (isFrozen) {
      setStatus('正在定格...', 'frozen');
      sendHighResStillBeforeFreeze(function() {
        try { video.pause(); } catch (e) {}
        setStatus('已定格', 'frozen');
        sendControl('freeze');
      });
      return;
    } else {
      try { video.play(); } catch (e) {}
      setStatus('已恢复', 'live');
      sendControl('unfreeze');
      scheduleNextPump(0);
      return;
    }
  }
  sendControl(isFrozen ? 'freeze' : 'unfreeze');
}

function toggleScanEnhance() {
  isScanEnhanced = !isScanEnhanced;
  btnScan.textContent = isScanEnhanced ? '扫描：开' : '扫描';
  btnScan.className = isScanEnhanced ? 'mini on' : 'mini';
  sendControl(isScanEnhanced ? 'scan_on' : 'scan_off');
  tipText.textContent = isScanEnhanced ? '已开启文档扫描增强' : '已恢复原图';
}

function scheduleNextPump(ms) {
  if (pumpTimer) { clearTimeout(pumpTimer); pumpTimer = null; }
  if (!streaming || isFrozen) return;
  pumpTimer = setTimeout(function() {
    pumpTimer = null;
    pumpNextFrame();
  }, ms);
}

var adaptiveQualityOffset = 0;
function pumpNextFrame() {
  if (!streaming || isFrozen) return;
  if (preferredStreamMode === 'webrtc') {
    if (!rtcPc && activeStream && wsReady) startWebRtcPublish();
    scheduleNextPump(400);
    return;
  }
  if (video.readyState >= 2 && video.videoWidth > 0) {
    var frameStart = Date.now();
    var vw = video.videoWidth;
    var vh = video.videoHeight;
    var digitalZoom = currentZoom / Math.max(0.1, hwZoomConfirmed);
    var crop = compute43SourceCrop(vw, vh, digitalZoom);
    var isSlowLink = adaptiveQualityOffset < -0.10;
    var maxSide = currentMode === 'screen' ? (isSlowLink ? 1280 : 1600) : (isHdMode ? (isSlowLink ? 1920 : 2560) : 800);
    var longest = Math.max(crop.sw, crop.sh);
    var scale = longest > maxSide ? (maxSide / longest) : 1;
    var w = Math.max(2, Math.round(crop.sw * scale) & ~1);
    var h = Math.max(2, Math.round(crop.sh * scale) & ~1);
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
    }

    // H.264 零 Canvas 直出：无数字放大时直接喂 video 给硬件编码器 + 背压丢帧防延迟堆积
    if (preferredStreamMode === 'h264' && wsReady) {
      if (wsConn && wsConn.bufferedAmount > 120000) {
        scheduleNextPump(25);
        return;
      }
      if (isHdMode && digitalZoom <= 1.02) {
        var directW = Math.max(2, vw & ~1);
        var directH = Math.max(2, vh & ~1);
        if (ensureH264Encoder(directW, directH)) {
          try {
            var directVf = new VideoFrame(video, { timestamp: h264FrameIdx * 41667 });
            var directKey = (h264FrameIdx % 25) === 0;
            h264Encoder.encode(directVf, { keyFrame: directKey });
            directVf.close();
            h264FrameIdx++;
            if (streaming && !isFrozen) {
              scheduleNextPump(Math.max(0, 42 - (Date.now() - frameStart)));
            }
            return;
          } catch (e) {
            // 若设备不支持直接编码 video，回退到 canvas 路径
          }
        }
      }
    }

    ctx.drawImage(video, crop.sx, crop.sy, crop.sw, crop.sh, 0, 0, w, h);

    if (preferredStreamMode === 'h264' && wsReady && ensureH264Encoder(w, h)) {
      try {
        var vf = new VideoFrame(canvas, { timestamp: h264FrameIdx * 41667 });
        var needKey = (h264FrameIdx % 25) === 0;
        h264Encoder.encode(vf, { keyFrame: needKey });
        vf.close();
        h264FrameIdx++;
        if (streaming && !isFrozen) {
          var h264Delay = Math.max(0, 42 - (Date.now() - frameStart));
          scheduleNextPump(h264Delay);
        }
        return;
      } catch (e) {
        h264Disabled = true;
        stopH264Encoder();
      }
    }

    var baseQ = currentMode === 'screen' ? 0.72 : (isHdMode ? 0.86 : 0.52);
    var q = Math.max(0.38, Math.min(isHdMode ? 0.88 : 0.75, baseQ + adaptiveQualityOffset));
    var t0 = Date.now();
    canvasToJpegBlob(q, function(blob) {
      if (!blob || !streaming || isFrozen) return;
      sendFrameFast(currentMode, blob, function() {
        var sendMs = Date.now() - t0;
        if (sendMs > 70) adaptiveQualityOffset = Math.max(-0.24, adaptiveQualityOffset - 0.04);
        else if (sendMs < 35) adaptiveQualityOffset = Math.min(0, adaptiveQualityOffset + 0.02);
        sentFrames++;
        var now = Date.now();
        if (now - lastFpsTime >= 1000) {
          var fps = Math.round(sentFrames * 1000 / (now - lastFpsTime));
          setStatus('JPEG ' + fps + 'fps · ' + w + 'x' + h, 'live');
          sentFrames = 0;
          lastFpsTime = now;
        }
        if (streaming && !isFrozen) {
          var delay = Math.max(0, 50 - (Date.now() - frameStart));
          scheduleNextPump(delay);
        }
      }, function() {
        adaptiveQualityOffset = Math.max(-0.24, adaptiveQualityOffset - 0.06);
        setStatus('网络重连中...');
        if (streaming && !isFrozen) scheduleNextPump(200);
      });
    });
  } else {
    scheduleNextPump(30);
  }
}

function uploadPhotos(input) {
  var files = input.files ? Array.prototype.slice.call(input.files) : [];
  if (files.length === 0) return;
  stopStream();

  var idx = 0;
  var successCount = 0;

  function nextFile() {
    if (idx >= files.length) {
      setStatus('已传 ' + successCount + ' 张到白板 ✓');
      tipText.textContent = '已上传 ' + successCount + ' 张照片到电脑白板，支持同屏多图对比与自适应缩放！';
      input.value = '';
      return;
    }
    var file = files[idx];
    setStatus('上传中 ' + (idx + 1) + '/' + files.length + '...');
    var imgUrl = URL.createObjectURL(file);
    photoPreview.src = imgUrl;
    photoPreview.style.display = 'block';
    placeholder.style.display = 'none';
    video.style.display = 'none';

    var img = new Image();
    img.onload = function() {
      var maxW = 1920;
      var scale = img.width > maxW ? (maxW / img.width) : 1;
      canvas.width = Math.round(img.width * scale);
      canvas.height = Math.round(img.height * scale);
      ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
      canvasToJpegBlob(0.85, function(blob) {
        postJpegBlob('/frame?mode=photo', blob, function() {
          successCount++;
          URL.revokeObjectURL(imgUrl);
          idx++;
          nextFile();
        }, function() {
          URL.revokeObjectURL(imgUrl);
          idx++;
          nextFile();
        });
      });
    };
    img.onerror = function() {
      URL.revokeObjectURL(imgUrl);
      idx++;
      nextFile();
    };
    img.src = imgUrl;
  }

  nextFile();
}

function stopStream(keepStatus) {
  if (!keepStatus) {
    cameraReqGen++;
  }
  if (cameraOpenTimer) { clearTimeout(cameraOpenTimer); cameraOpenTimer = null; }
  if (cameraFallbackTimer) { clearTimeout(cameraFallbackTimer); cameraFallbackTimer = null; }
  if (pumpTimer) { clearTimeout(pumpTimer); pumpTimer = null; }
  stopWebRtcPublish();
  stopH264Encoder();
  streaming = false;
  isFrozen = false;
  multiSnapBusy = false;
  inFlightRequests = 0;
  if (btnFreeze) {
    btnFreeze.textContent = '定格';
    btnFreeze.className = 'mini';
  }
  if (btnMultiSnap) {
    multiSnapCount = 0;
    btnMultiSnap.innerHTML = '<svg viewBox="0 0 24 24"><rect x="3" y="6" width="14" height="14" rx="2"/><path d="M7 3h11a3 3 0 0 1 3 3v11"/><circle cx="10" cy="13" r="3"/></svg> 拍多图';
    btnMultiSnap.className = '';
  }
  video.style.transform = 'none';
  if (activeStream) {
    var tracks = activeStream.getTracks();
    for (var i = 0; i < tracks.length; i++) tracks[i].stop();
    activeStream = null;
  }
  if (localVideoUrl) {
    URL.revokeObjectURL(localVideoUrl);
    localVideoUrl = null;
  }
  video.srcObject = null;
  video.removeAttribute('src');
  video.style.display = 'none';
  if (photoPreview.style.display !== 'block') placeholder.style.display = 'block';
  if (!keepStatus) {
    setStatus('已停止');
  }
}

function applyThemePalette(t) {
  if (!t || !document.documentElement) return;
  var r = document.documentElement.style;
  if (t.bar) r.setProperty('--bar', t.bar);
  if (t.surface) r.setProperty('--surface', t.surface);
  if (t.btn) r.setProperty('--btn', t.btn);
  if (t.border) r.setProperty('--border', t.border);
  if (t.text) r.setProperty('--text', t.text);
  if (t.muted) r.setProperty('--muted', t.muted);
  if (t.accent) r.setProperty('--accent', t.accent);
  if (t.accentText) r.setProperty('--accentText', t.accentText);
}

try { applyThemePalette(__INITIAL_THEME_JSON__); } catch (e) {}

setInterval(function() {
  if (streaming || typeof fetch !== 'function') return;
  fetch('/theme').then(function(r) { return r.json(); }).then(applyThemePalette).catch(function() {});
}, 15000);

if (ensureHttpsHint()) {
  setTimeout(function() {
    if (!streaming && currentMode === 'camera') {
      startCamera(null, null, function() {
        setStatus('待开启广角镜头');
        tipText.textContent = '请轻点下方「相机传输」授权并立即打开广角镜头';
      }, { isAutoStart: true });
    }
  }, 180);
}
</script>
</body>
</html>
""";
}

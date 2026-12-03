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

    public bool IsRunning { get; private set; }
    public bool IsFrozen { get; set; }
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
                        await HandleWebSocketLoopAsync(stream, reader, req.WebSocketKey, ct);
                        break;
                    }
                    else if (req.Method == "GET" && (req.Path == "/" || req.Path.StartsWith("/?")))
                    {
                        byte[] htmlBytes = Encoding.UTF8.GetBytes(MobileWebPageHtml);
                        await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", htmlBytes, keepAlive: true, ct);
                    }
                    else if (req.Method == "POST" && req.Path.StartsWith("/frame"))
                    {
                        bool isPhoto = req.QueryMode == "photo";
                        if (req.QueryMode == "screen") ActiveSourceLabel = "无线共享屏幕";
                        else if (isPhoto) ActiveSourceLabel = "手机多图相册";
                        else ActiveSourceLabel = "手机无线摄像头";

                        if (req.Body.Length > 0 && (isPhoto || !IsFrozen))
                        {
                            byte[] frameCopy = req.Body;
                            if (isPhoto)
                            {
                                DecodeAndPublishFrame(frameCopy, isPhoto: true);
                            }
                            else
                            {
                                // 非阻塞立即回 ACK，后台异步解码最新帧，大幅降低手机端等待延迟、拉满 FPS
                                _ = Task.Run(() => DecodeAndPublishFrame(frameCopy, isPhoto: false));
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

    private async Task HandleWebSocketLoopAsync(Stream stream, BufferedStreamReader reader, string wsKey, CancellationToken ct)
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

        byte[] header2 = new byte[2];
        byte[] maskKey = new byte[4];

        while (!ct.IsCancellationRequested)
        {
            if (!await reader.ReadExactAsync(header2, ct)) break;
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

            if (masked)
            {
                for (int i = 0; i < payload.Length; i++)
                    payload[i] ^= maskKey[i & 3];
            }

            if (opcode == 0x8) // Close
                break;

            if (opcode == 0x9) // Ping -> Pong
            {
                byte[] pong = new byte[2];
                pong[0] = 0x8A;
                pong[1] = 0x00;
                await stream.WriteAsync(pong, ct);
                continue;
            }

            if (opcode == 0x2 && payload.Length > 1) // Binary frame: [0]=mode (0=camera,1=screen,2=photo), [1..]=JPEG
            {
                byte modeByte = payload[0];
                bool isPhoto = modeByte == 2;
                ActiveSourceLabel = modeByte == 1 ? "无线共享屏幕" : (isPhoto ? "手机多图相册" : "手机无线摄像头");

                if (isPhoto || !IsFrozen)
                {
                    byte[] jpeg = new byte[payload.Length - 1];
                    Buffer.BlockCopy(payload, 1, jpeg, 0, jpeg.Length);
                    if (isPhoto)
                        DecodeAndPublishFrame(jpeg, isPhoto: true);
                    else
                        _ = Task.Run(() => DecodeAndPublishFrame(jpeg, isPhoto: false));
                }
            }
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

    private void DecodeAndPublishFrame(byte[] imageBytes, bool isPhoto)
    {
        if (!isPhoto && Interlocked.CompareExchange(ref _isDecoding, 1, 0) != 0)
            return;

        try
        {
            using var ms = new MemoryStream(imageBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            if (isPhoto)
            {
                StatusChanged?.Invoke(this, ("已收到手机照片", 0));
                PhotoUploaded?.Invoke(this, bmp);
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

            FrameArrived?.Invoke(this, bmp);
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

    public void Dispose() => Stop();

    private const string MobileWebPageHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover" />
<meta name="x5-orientation" content="portrait" />
<meta name="x5-fullscreen" content="false" />
<title>SeewoInkBoard 无线展台与投屏</title>
<style>
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "PingFang SC", "HarmonyOS Sans", "MiSans", "Microsoft YaHei", sans-serif;
         background: #0f172a; color: #f8fafc; min-height: 100vh; display: flex; flex-direction: column; }
  header { padding: 12px 16px; background: rgba(30,41,59,0.92); border-bottom: 1px solid rgba(255,255,255,0.1);
           display: flex; align-items: center; justify-content: space-between; }
  .title { font-weight: 700; font-size: 15px; }
  .badge { font-size: 12px; padding: 4px 10px; border-radius: 999px; background: rgba(56,189,248,0.18); color: #7dd3fc; max-width: 52%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .stage { flex: 1; position: relative; background: #020617; display: flex; align-items: center; justify-content: center; overflow: hidden; min-height: 40vh; touch-action: none; }
  video, #photoPreview { max-width: 100%; max-height: 52vh; object-fit: contain; display: none; transform-origin: center center; transition: transform 0.06s linear; touch-action: none; }
  .placeholder { text-align: center; color: #94a3b8; padding: 24px; font-size: 14px; line-height: 1.7; }
  .zoom-bar { display: flex; align-items: center; gap: 6px; padding: 8px 10px; background: #0f172a; border-radius: 12px; border: 1px solid rgba(56,189,248,0.28); }
  .zoom-bar input[type=range] { flex: 1; accent-color: #38bdf8; min-width: 70px; }
  .zoom-pill { border: none; border-radius: 8px; padding: 6px 9px; font-size: 12px; font-weight: 700; color: #cbd5e1; background: #1e293b; }
  .zoom-pill.active { background: #2563eb; color: #fff; }
  .controls { padding: 12px 14px 18px; background: #1e293b; border-top: 1px solid rgba(255,255,255,0.1); display: grid; gap: 9px; }
  .row { display: grid; grid-template-columns: 1fr 1fr; gap: 9px; }
  .row3 { display: grid; grid-template-columns: 1fr 1fr 1fr; gap: 8px; }
  button, label.btn { border: none; border-radius: 12px; padding: 12px 8px; font-size: 14px; font-weight: 600;
                      color: #fff; background: #334155; cursor: pointer; text-align: center; display: block; }
  button.primary { background: linear-gradient(135deg, #3b82f6, #2563eb); }
  button.green { background: linear-gradient(135deg, #22c55e, #16a34a); }
  button.danger { background: #dc2626; }
  button:active, label.btn:active { opacity: 0.85; transform: scale(0.98); }
  .tip { font-size: 12px; color: #94a3b8; text-align: center; line-height: 1.55; word-break: break-word; }
  input[type=file] { display: none; }
</style>
</head>
<body>
<header>
  <div class="title">📹 SeewoInkBoard 无线展台</div>
  <div id="statusBadge" class="badge">就绪</div>
</header>

<div class="stage" id="stageBox">
  <video id="preview" autoplay="autoplay" playsinline="true" webkit-playsinline="true" x5-playsinline="true" x5-video-player-type="h5-page" muted="muted"></video>
  <img id="photoPreview" alt="preview" />
  <div id="placeholder" class="placeholder">
    点击下方 <b>「实时传摄像头」</b> 或 <b>「网页实时录屏」</b><br/>
    也可一次上传多张照片，电脑白板自动同屏并排展示<br/>
    <span id="browserTag" style="font-size:12px;color:#64748b">兼容华为/小米/OPPO/vivo/三星/QQ浏览器与 Safari</span>
  </div>
</div>

<div class="controls">
  <div id="zoomBar" class="zoom-bar">
    <button class="zoom-pill" onclick="setZoom(currentZoom - 0.2)">－</button>
    <span style="font-size:12px;color:#94a3b8;white-space:nowrap">🔍 <b id="zoomValText" style="color:#7dd3fc">1.0x</b></span>
    <input id="zoomSlider" type="range" min="1" max="5" step="0.1" value="1" oninput="setZoom(parseFloat(this.value))" onchange="setZoom(parseFloat(this.value))" />
    <button class="zoom-pill" onclick="setZoom(currentZoom + 0.2)">＋</button>
    <button class="zoom-pill" id="zp05" onclick="switchUltraWide()">0.5x广角</button>
    <button class="zoom-pill active" id="zp1" onclick="setZoom(1)">1x</button>
    <button class="zoom-pill" id="zp2" onclick="setZoom(2)">2x</button>
    <button class="zoom-pill" id="zp3" onclick="setZoom(3)">3x</button>
  </div>
  <div class="row">
    <button class="primary" onclick="startCamera()">📹 实时传摄像头</button>
    <button class="green" onclick="startScreen()">🖥 网页实时录屏</button>
  </div>
  <div class="row3">
    <button onclick="switchFacing()">🔄 切换前后</button>
    <label class="btn" for="cameraSnapInput">📷 拍照连传</label>
    <label class="btn" for="multiPhotoInput">🖼 选多张图</label>
  </div>
  <div class="row3">
    <button id="btnFreeze" onclick="toggleFreeze()">❄ 定格高清</button>
    <button id="btnQuality" onclick="toggleQuality()">⚡ 流畅模式</button>
    <button id="btnScan" onclick="toggleScanEnhance()">✨ 扫描增强</button>
  </div>
  <div class="row">
    <label class="btn" for="screenVideoInput">🎬 传录屏视频</label>
    <button class="danger" onclick="stopStream()">⏹ 停止传输</button>
  </div>
  <input id="cameraSnapInput" type="file" accept="image/*" capture="environment" onchange="uploadPhotos(this)" />
  <input id="multiPhotoInput" type="file" accept="image/*" multiple="multiple" onchange="uploadPhotos(this)" />
  <input id="screenVideoInput" type="file" accept="video/*" onchange="streamLocalVideo(this)" />
  <div id="tipText" class="tip">支持摄像头 1x~5x 变焦、多张照片同屏展示与网页实时录屏（兼容主流国产浏览器与 QQ 浏览器）。</div>
</div>

<canvas id="captureCanvas" style="display:none"></canvas>

<script>
var activeStream = null;
var streaming = false;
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
var isHdMode = false;
var wsConn = null;
var wsReady = false;
var triedBackDeviceIds = {};
var autoWideAttempted = false;
var cachedWideDeviceId = '';
try { cachedWideDeviceId = localStorage.getItem('seewo_ultrawide_id') || ''; } catch (e) {}

var video = document.getElementById('preview');
var btnFreeze = document.getElementById('btnFreeze');
var btnQuality = document.getElementById('btnQuality');
var btnScan = document.getElementById('btnScan');
var photoPreview = document.getElementById('photoPreview');
var placeholder = document.getElementById('placeholder');
var canvas = document.getElementById('captureCanvas');
var ctx = canvas.getContext('2d');
var badge = document.getElementById('statusBadge');
var tipText = document.getElementById('tipText');
var zoomBar = document.getElementById('zoomBar');
var zoomSlider = document.getElementById('zoomSlider');
var zoomValText = document.getElementById('zoomValText');
var stageBox = document.getElementById('stageBox');

function setStatus(msg) { badge.textContent = msg; }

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

document.getElementById('browserTag').textContent = '已适配：' + detectBrowserName() + '（支持变焦与多图同屏）';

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
        hwZoomMax = Math.min(8.0, caps.zoom.max);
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
    wsConn.onopen = function() { wsReady = true; };
    wsConn.onclose = function() { wsReady = false; };
    wsConn.onerror = function() { wsReady = false; };
  } catch (e) {
    wsReady = false;
  }
}

function sendFrameFast(modeName, blob, onDone, onFail) {
  if (wsReady && wsConn && wsConn.readyState === 1 && wsConn.bufferedAmount < 120000) {
    var modeByte = modeName === 'screen' ? 1 : (modeName === 'photo' ? 2 : 0);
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

function switchUltraWide() {
  if (!streaming || currentMode !== 'camera') {
    tipText.textContent = '请先开启「实时传摄像头」再切换 0.5x 超广角镜头。';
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
      var lbl = (devs[i].label || '').toLowerCase();
      if (lbl.indexOf('front') < 0 && lbl.indexOf('user') < 0 && lbl.indexOf('前置') < 0) {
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
    var pick = null;
    for (var j = 0; j < backDevs.length; j++) {
      var id = backDevs[j].deviceId;
      var l = (backDevs[j].label || '').toLowerCase();
      if (id !== curId && !triedBackDeviceIds[id] && (l.indexOf('ultra') >= 0 || l.indexOf('wide') >= 0 || l.indexOf('0.5') >= 0 || l.indexOf('广角') >= 0)) {
        pick = id; break;
      }
    }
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

    setStatus('正在探测广角镜头...');
    triedBackDeviceIds[pick] = true;
    var fallbackTimer = setTimeout(function() {
      if (!streaming || video.videoWidth <= 0) {
        tipText.textContent = '该副摄不支持网页输出，已自动切回主摄。';
        startCamera(curId || null);
      }
    }, 2500);

    facingMode = 'environment';
    startCamera(pick, function() {
      clearTimeout(fallbackTimer);
      cachedWideDeviceId = pick;
      try { localStorage.setItem('seewo_ultrawide_id', pick); } catch (e) {}
    }, function() {
      clearTimeout(fallbackTimer);
      if (cachedWideDeviceId === pick) {
        cachedWideDeviceId = '';
        try { localStorage.removeItem('seewo_ultrawide_id'); } catch (e) {}
      }
      tipText.textContent = '该副摄不支持网页输出，已自动切回主摄。';
      startCamera(curId || null);
    });
  });
}

function setZoom(z) {
  if (isNaN(z)) return;
  var minZ = hwZoomMin < 0.95 ? hwZoomMin : 1.0;
  z = Math.max(minZ, Math.min(5.0, Math.round(z * 10) / 10));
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

function openCameraStream(preferExactDeviceId) {
  // 自动匹配当前握持方向（竖屏 3:4 / 横屏 4:3）+ resizeMode:'none'，确保完整原生传感器视野不裁切！
  var isPortrait = window.innerHeight > window.innerWidth;
  var nativeAspect = isPortrait ? (3 / 4) : (4 / 3);
  var tries = [];
  if (preferExactDeviceId) {
    tries.push({
      video: { deviceId: { exact: preferExactDeviceId }, aspectRatio: { ideal: nativeAspect }, resizeMode: 'none', frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { deviceId: { exact: preferExactDeviceId } },
      audio: false
    });
  } else {
    tries.push({
      video: { facingMode: { exact: facingMode }, aspectRatio: { ideal: nativeAspect }, resizeMode: 'none', frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { facingMode: { exact: facingMode }, frameRate: { ideal: 30 } },
      audio: false
    });
    tries.push({
      video: { facingMode: facingMode },
      audio: false
    });
    tries.push({ video: true, audio: false });
  }

  var idx = 0;
  function tryNext(lastErr) {
    if (idx >= tries.length) return Promise.reject(lastErr || new Error('无法打开摄像头'));
    var c = tries[idx++];
    return getLegacyUserMedia(c).catch(function(err) {
      if (err && err.name === 'NotAllowedError') throw err;
      return tryNext(err);
    });
  }
  return tryNext(null);
}

function startCamera(preferExactDeviceId, onReadyCb, onFailCb) {
  if (!ensureHttpsHint()) return;
  stopStream();
  ensureWebSocket();
  currentMode = 'camera';
  panX = 0;
  panY = 0;

  // 若是后置首次进入且本地已记住上次成功的 0.5x 超广角镜头 ID，直接一步到位打开，无需二次切换！
  var usingCachedWide = false;
  if (!preferExactDeviceId && facingMode === 'environment' && cachedWideDeviceId) {
    preferExactDeviceId = cachedWideDeviceId;
    usingCachedWide = true;
  }

  setStatus('正在打开' + (facingMode === 'user' ? '前置' : '后置广角') + '摄像头...');

  // 等待 150ms 让手机系统彻底释放上一颗摄像头硬件
  setTimeout(function() {
    openCameraStream(preferExactDeviceId).then(function(stream) {
      activeStream = stream;
      setupCameraZoomCapabilities();
      refreshVideoDevices().then(function(devs) {
        var tracks = stream.getVideoTracks();
        if (tracks && tracks.length > 0 && typeof tracks[0].getSettings === 'function') {
          var activeId = tracks[0].getSettings().deviceId;
          for (var i = 0; i < devs.length; i++) {
            if (devs[i].deviceId === activeId) { currentDeviceIndex = i; break; }
          }
        }
      });
      beginSendingStream((facingMode === 'user' ? '前置' : '后置') + '摄像头');
      tipText.textContent = '已自动进入⚡流畅模式 + 0.5x广角，支持双指捏合缩放/拖动与一键定格高清！';
      if (typeof onReadyCb === 'function') onReadyCb();

      // 首次进入后置摄像头且未使用缓存广角时，自动触发一次 0.5x 广角逻辑
      if (facingMode === 'environment' && !preferExactDeviceId && !autoWideAttempted) {
        autoWideAttempted = true;
        if (hwZoomMin < 0.95) {
          setZoom(hwZoomMin);
        } else {
          setTimeout(function() {
            if (streaming && currentMode === 'camera') switchUltraWide();
          }, 260);
        }
      }
    }).catch(function(err) {
      if (usingCachedWide) {
        cachedWideDeviceId = '';
        try { localStorage.removeItem('seewo_ultrawide_id'); } catch (e) {}
        startCamera(null, onReadyCb, onFailCb);
        return;
      }
      if (typeof onFailCb === 'function') { onFailCb(err); return; }
      setStatus('摄像头权限失败');
      tipText.textContent = '无法打开摄像头：' + (err && err.message ? err.message : '权限被拒绝') + '（请确认已允许' + detectBrowserName() + '使用相机）';
    });
  }, 150);
}

function switchFacing() {
  facingMode = (facingMode === 'environment') ? 'user' : 'environment';
  if (!streaming || currentMode !== 'camera') {
    setStatus('已设为' + (facingMode === 'user' ? '前置' : '后置') + '摄像头');
    return;
  }

  refreshVideoDevices().then(function(devs) {
    var nextDeviceId = null;
    if (devs && devs.length >= 2) {
      // 优先按 label 匹配前置/后置，否则按序号轮换下一颗镜头
      var wantFront = (facingMode === 'user');
      for (var i = 0; i < devs.length; i++) {
        var lbl = (devs[i].label || '').toLowerCase();
        if (wantFront && (lbl.indexOf('front') >= 0 || lbl.indexOf('user') >= 0 || lbl.indexOf('前置') >= 0)) {
          nextDeviceId = devs[i].deviceId;
          currentDeviceIndex = i;
          break;
        }
        if (!wantFront && (lbl.indexOf('back') >= 0 || lbl.indexOf('rear') >= 0 || lbl.indexOf('environment') >= 0 || lbl.indexOf('后置') >= 0)) {
          nextDeviceId = devs[i].deviceId;
          currentDeviceIndex = i;
          break;
        }
      }
      if (!nextDeviceId) {
        currentDeviceIndex = (currentDeviceIndex + 1) % devs.length;
        nextDeviceId = devs[currentDeviceIndex].deviceId;
      }
    }
    startCamera(nextDeviceId);
  });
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
  btnQuality.textContent = isHdMode ? '💎 高清模式' : '⚡ 流畅模式';
  btnQuality.style.background = isHdMode ? '#0284c7' : '#334155';
  tipText.textContent = isHdMode
    ? '已切至高清模式（1120px 高清传输，细节更锐利）'
    : '已切至流畅高帧率模式（25~30 FPS 丝滑不卡顿，点击定格时自动补发超清图）';
}

function sendHighResStillBeforeFreeze(doneCb) {
  if (!streaming || video.readyState < 2 || video.videoWidth <= 0) { doneCb(); return; }
  var vw = video.videoWidth;
  var vh = video.videoHeight;
  var maxW = 1600;
  var scale = vw > maxW ? (maxW / vw) : 1;
  canvas.width = Math.round(vw * scale);
  canvas.height = Math.round(vh * scale);
  var digitalZoom = currentZoom / Math.max(0.1, hwZoomConfirmed);
  if (digitalZoom > 1.02) {
    var sw = vw / digitalZoom;
    var sh = vh / digitalZoom;
    var sx = Math.max(0, Math.min(vw - sw, (vw - sw) * 0.5 + panX * vw));
    var sy = Math.max(0, Math.min(vh - sh, (vh - sh) * 0.5 + panY * vh));
    ctx.drawImage(video, sx, sy, sw, sh, 0, 0, canvas.width, canvas.height);
  } else {
    ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
  }
  canvasToJpegBlob(0.88, function(blob) {
    if (!blob) { doneCb(); return; }
    postJpegBlob('/frame?mode=' + currentMode, blob, doneCb, doneCb);
  });
}

function toggleFreeze() {
  if (!streaming && photoPreview.style.display !== 'block') {
    tipText.textContent = '请先开启「实时传摄像头」或「网页实时录屏」后再定格画面。';
    return;
  }
  isFrozen = !isFrozen;
  btnFreeze.textContent = isFrozen ? '▶ 恢复画面' : '❄ 定格高清';
  btnFreeze.style.background = isFrozen ? '#0284c7' : '#334155';
  if (streaming) {
    if (isFrozen) {
      setStatus('正在抓拍高清定格帧...');
      sendHighResStillBeforeFreeze(function() {
        try { video.pause(); } catch (e) {}
        setStatus('已高清定格 ❄');
        sendControl('freeze');
      });
      return;
    } else {
      try { video.play(); } catch (e) {}
      setStatus('已恢复实时传输');
      sendControl('unfreeze');
      setTimeout(pumpNextFrame, 0);
      return;
    }
  }
  sendControl(isFrozen ? 'freeze' : 'unfreeze');
}

function toggleScanEnhance() {
  isScanEnhanced = !isScanEnhanced;
  btnScan.textContent = isScanEnhanced ? '✨ 扫描增强：开' : '✨ 文档扫描增强';
  btnScan.style.background = isScanEnhanced ? '#7c3aed' : '#334155';
  sendControl(isScanEnhanced ? 'scan_on' : 'scan_off');
  tipText.textContent = isScanEnhanced
    ? '已开启文档扫描增强：拍照/传图/定格时自动漂白纸底、加深清晰字迹！'
    : '已关闭文档扫描增强，恢复原图显示。';
}

function pumpNextFrame() {
  if (!streaming || isFrozen) return;
  if (video.readyState >= 2 && video.videoWidth > 0) {
    var vw = video.videoWidth;
    var vh = video.videoHeight;
    var maxSide = currentMode === 'screen' ? 1080 : (isHdMode ? 1024 : 640);
    var longest = Math.max(vw, vh);
    var scale = longest > maxSide ? (maxSide / longest) : 1;
    var w = Math.round(vw * scale);
    var h = Math.round(vh * scale);
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
    }

    // 默认 1.0x 原生完整视野无裁切；放大 (>1.0x) 时支持双指拖动平移 (panX/panY)
    var digitalZoom = currentZoom / Math.max(0.1, hwZoomConfirmed);
    if (digitalZoom > 1.02) {
      var sw = vw / digitalZoom;
      var sh = vh / digitalZoom;
      var sx = Math.max(0, Math.min(vw - sw, (vw - sw) * 0.5 + panX * vw));
      var sy = Math.max(0, Math.min(vh - sh, (vh - sh) * 0.5 + panY * vh));
      ctx.drawImage(video, sx, sy, sw, sh, 0, 0, w, h);
    } else {
      ctx.drawImage(video, 0, 0, w, h);
    }

    var q = currentMode === 'screen' ? 0.66 : (isHdMode ? 0.72 : 0.50);
    canvasToJpegBlob(q, function(blob) {
      if (!blob || !streaming || isFrozen) return;
      sendFrameFast(currentMode, blob, function() {
        sentFrames++;
        var now = Date.now();
        if (now - lastFpsTime >= 1000) {
          var fps = Math.round(sentFrames * 1000 / (now - lastFpsTime));
          setStatus((wsReady ? '⚡' : '') + (currentMode === 'screen' ? '录屏 ' : '直播 ') + fps + 'FPS ' + w + 'x' + h);
          sentFrames = 0;
          lastFpsTime = now;
        }
        if (streaming && !isFrozen) {
          if (typeof requestAnimationFrame === 'function') requestAnimationFrame(pumpNextFrame);
          else setTimeout(pumpNextFrame, 0);
        }
      }, function() {
        setStatus('网络重连中...');
        if (streaming && !isFrozen) setTimeout(pumpNextFrame, 200);
      });
    });
  } else {
    setTimeout(pumpNextFrame, 30);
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

function stopStream() {
  streaming = false;
  isFrozen = false;
  inFlightRequests = 0;
  if (btnFreeze) {
    btnFreeze.textContent = '❄ 定格画面';
    btnFreeze.style.background = '#334155';
  }
  zoomBar.className = 'zoom-bar';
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
  setStatus('已停止');
}

ensureHttpsHint();
</script>
</body>
</html>
""";
}

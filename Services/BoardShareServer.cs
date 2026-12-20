using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SeewoInkBoard.Services;

/// <summary>
/// 板书「扫码带走」轻量本地 HTTP 服务（零额外依赖）：
/// 学生用手机/平板扫描二维码即可在线预览所有板书页面、逐页保存高清 PNG，或一键下载完整合集 PDF。
/// </summary>
public sealed class BoardShareServer : IDisposable
{
    private readonly IReadOnlyList<byte[]> _pngPages;
    private readonly byte[] _pdfBytes;
    private readonly string _title;
    private readonly string _pdfFileName;
    private readonly string _createdTime;
    private readonly byte[] _indexHtmlBytes;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public int Port { get; private set; }
    public int PageCount => _pngPages.Count;
    public int PdfSizeBytes => _pdfBytes.Length;

    public BoardShareServer(
        IReadOnlyList<byte[]> pngPages,
        byte[] pdfBytes,
        string title = "课堂板书笔记")
    {
        _pngPages = pngPages;
        _pdfBytes = pdfBytes;
        _title = string.IsNullOrWhiteSpace(title) ? "课堂板书笔记" : title.Trim();
        _pdfFileName = $"{SanitizeFileName(_title)}_{DateTime.Now:yyyyMMdd_HHmm}.pdf";
        _createdTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        _indexHtmlBytes = Encoding.UTF8.GetBytes(BuildHtmlPage());
    }

    public void Start(int preferredPort = 0)
    {
        if (_listener != null)
            return;

        _cts = new CancellationTokenSource();
        if (preferredPort is >= 1024 and <= 65535)
        {
            try
            {
                var fixedListener = new TcpListener(IPAddress.Any, preferredPort);
                fixedListener.Start(32);
                _listener = fixedListener;
            }
            catch (SocketException)
            {
                // 固定端口被占用时自动回退至随机可用端口，确保局域网分享可用
                var fallback = new TcpListener(IPAddress.Any, 0);
                fallback.Start(32);
                _listener = fallback;
            }
        }
        else
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start(32);
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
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
                client.SendTimeout = 15000;
                using var stream = client.GetStream();

                var headerBuf = new byte[4096];
                int totalRead = 0;
                while (totalRead < headerBuf.Length)
                {
                    int read = await stream.ReadAsync(headerBuf.AsMemory(totalRead, headerBuf.Length - totalRead), ct).ConfigureAwait(false);
                    if (read <= 0)
                        return;
                    totalRead += read;
                    if (headerBuf.AsSpan(0, totalRead).IndexOf("\r\n\r\n"u8) >= 0)
                        break;
                }

                string reqText = Encoding.ASCII.GetString(headerBuf, 0, totalRead);
                int firstCrLf = reqText.IndexOf("\r\n", StringComparison.Ordinal);
                string reqLine = firstCrLf > 0 ? reqText[..firstCrLf] : reqText;
                string[] parts = reqLine.Split(' ');
                if (parts.Length < 2)
                {
                    await WriteResponseAsync(stream, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Bad Request"), null, ct).ConfigureAwait(false);
                    return;
                }

                string rawTarget = parts[1];
                int qIdx = rawTarget.IndexOf('?');
                string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
                string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;

                if (path is "/" or "/index.html")
                {
                    await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", _indexHtmlBytes, null, ct).ConfigureAwait(false);
                    return;
                }

                if (path == "/notes.pdf")
                {
                    string cd = $"attachment; filename=\"board_notes.pdf\"; filename*=UTF-8''{Uri.EscapeDataString(_pdfFileName)}";
                    await WriteResponseAsync(stream, "200 OK", "application/pdf", _pdfBytes, cd, ct).ConfigureAwait(false);
                    return;
                }

                if (path.StartsWith("/page/", StringComparison.Ordinal) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    string numPart = path.Substring("/page/".Length, path.Length - "/page/".Length - ".png".Length);
                    if (int.TryParse(numPart, out int oneBased) && oneBased >= 1 && oneBased <= _pngPages.Count)
                    {
                        byte[] imgBytes = _pngPages[oneBased - 1];
                        string? cd = query.Contains("download=1", StringComparison.Ordinal)
                            ? $"attachment; filename=\"board_page_{oneBased}.png\""
                            : null;
                        await WriteResponseAsync(stream, "200 OK", "image/png", imgBytes, cd, ct).ConfigureAwait(false);
                        return;
                    }
                }

                await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), null, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        string status,
        string contentType,
        byte[] body,
        string? contentDisposition,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        if (!string.IsNullOrEmpty(contentDisposition))
            sb.Append($"Content-Disposition: {contentDisposition}\r\n");
        sb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private string BuildHtmlPage()
    {
        string safeTitle = WebUtility.HtmlEncode(_title);
        string safeTime = WebUtility.HtmlEncode(_createdTime);
        string pdfMb = (_pdfBytes.Length / (1024.0 * 1024.0)).ToString("0.00");

        var cards = new StringBuilder();
        for (int i = 0; i < _pngPages.Count; i++)
        {
            int p = i + 1;
            cards.Append($@"
<div class=""card"">
  <div class=""card-head"">
    <span>第 {p} / {_pngPages.Count} 页</span>
    <a class=""btn-sm"" href=""/page/{p}.png?download=1"" download=""board_page_{p}.png"">保存本页图片</a>
  </div>
  <a href=""/page/{p}.png"" target=""_blank"" rel=""noopener"">
    <img src=""/page/{p}.png"" alt=""第 {p} 页板书"" loading=""lazy"" />
  </a>
</div>");
        }

        return $@"<!DOCTYPE html>
<html lang=""zh-CN"">
<head>
<meta charset=""utf-8""/>
<meta name=""viewport"" content=""width=device-width,initial-scale=1,maximum-scale=4""/>
<title>{safeTitle} - 扫码带走</title>
<style>
  :root {{ --bg:#0f172a; --card:#1e293b; --border:rgba(148,163,184,0.22); --text:#f8fafc; --muted:#94a3b8; --accent:#3b82f6; }}
  * {{ box-sizing:border-box; }}
  body {{ margin:0; padding:16px 14px 36px; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI','PingFang SC','Microsoft YaHei',sans-serif; background:var(--bg); color:var(--text); }}
  .wrap {{ max-width:860px; margin:0 auto; }}
  .hero {{ background:linear-gradient(135deg,#1e3a8a,#1d4ed8); border-radius:18px; padding:18px; margin-bottom:16px; box-shadow:0 12px 30px rgba(0,0,0,.35); }}
  .hero h1 {{ margin:0 0 6px; font-size:20px; }}
  .meta {{ font-size:13px; color:#cbd5e1; margin-bottom:14px; }}
  .btn-pdf {{ display:block; width:100%; text-align:center; background:#ffffff; color:#1d4ed8; font-weight:700; font-size:15px; padding:12px 16px; border-radius:12px; text-decoration:none; }}
  .tip {{ font-size:12px; color:var(--muted); margin:10px 2px 14px; }}
  .card {{ background:var(--card); border:1px solid var(--border); border-radius:16px; padding:12px; margin-bottom:14px; }}
  .card-head {{ display:flex; align-items:center; justify-content:space-between; font-size:13px; color:var(--muted); margin-bottom:10px; }}
  .btn-sm {{ background:rgba(59,130,246,.2); color:#93c5fd; border:1px solid rgba(59,130,246,.4); border-radius:8px; padding:5px 10px; font-size:12px; text-decoration:none; font-weight:600; }}
  img {{ width:100%; height:auto; border-radius:10px; display:block; background:#0b1120; }}
</style>
</head>
<body>
<div class=""wrap"">
  <div class=""hero"">
    <h1>📘 {safeTitle}</h1>
    <div class=""meta"">生成时间：{safeTime} · 共 {_pngPages.Count} 页 · PDF {pdfMb} MB</div>
    <a class=""btn-pdf"" href=""/notes.pdf"">⬇ 一键保存全套板书 PDF</a>
  </div>
  <div class=""tip"">提示：长按下方任意一页图片也可直接保存到手机相册，或点击右上角“保存本页图片”。</div>
  {cards}
</div>
</body>
</html>";
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "InkFlow_Board" : name;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
    }
}

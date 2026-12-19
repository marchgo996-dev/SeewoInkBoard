using System.IO;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SeewoInkBoard.Services;

/// <summary>
/// 基于 Windows 原生 WinRT Windows.Data.Pdf 的零依赖高性能 PDF 渲染服务
/// </summary>
public sealed class PdfDocumentService
{
    private PdfDocument? _doc;
    // WinRT PDF 渲染与显示/缩略图两个按需队列共享同一文档，串行化避免并发访问冲突。
    private readonly SemaphoreSlim _renderGate = new(1, 1);

    public readonly record struct PdfPageMetrics(double WidthDip, double HeightDip)
    {
        public double AspectRatio => WidthDip > 0.01 && HeightDip > 0.01 ? WidthDip / HeightDip : 210.0 / 297.0;
    }

    public string FilePath { get; private set; } = string.Empty;
    public string FileName => string.IsNullOrEmpty(FilePath) ? string.Empty : Path.GetFileName(FilePath);
    public int PageCount => (int)(_doc?.PageCount ?? 0);
    public bool IsLoaded => _doc != null && PageCount > 0;

    public async Task<bool> LoadAsync(string filePath, string? renderContentFilePath = null)
    {
        Close();
        // 对 InkFlow 导出的可编辑 PDF：对外身份仍是用户打开的导出文件，实际屏幕渲染使用内嵌提取的干净底稿，批注由记忆层恢复为活墨迹。
        string actualContentPath = string.IsNullOrWhiteSpace(renderContentFilePath) ? filePath : renderContentFilePath;
        var file = await StorageFile.GetFileFromPathAsync(actualContentPath);
        _doc = await PdfDocument.LoadFromFileAsync(file);
        FilePath = filePath;
        return PageCount > 0;
    }

    /// <summary>读取任意一页的原始页面尺寸（不触发渲染，可安全用于数百页大文档）。</summary>
    public PdfPageMetrics GetPageMetrics(int pageIndex)
    {
        if (_doc == null || pageIndex < 0 || pageIndex >= PageCount)
            return new PdfPageMetrics(794, 1123);
        using var page = _doc.GetPage((uint)pageIndex);
        double w = page.Size.Width;
        double h = page.Size.Height;
        if (w <= 0.01 || h <= 0.01 || double.IsNaN(w) || double.IsNaN(h))
            return new PdfPageMetrics(794, 1123);
        return new PdfPageMetrics(w, h);
    }

    public async Task<BitmapSource?> RenderPageAsync(int pageIndex, double targetWidthPx = 2200, bool allowSmallSize = false)
    {
        if (_doc == null || pageIndex < 0 || pageIndex >= PageCount)
            return null;

        await _renderGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_doc == null || pageIndex < 0 || pageIndex >= PageCount)
                return null;

            using var page = _doc.GetPage((uint)pageIndex);
            double srcW = Math.Max(1.0, page.Size.Width);
            double srcH = Math.Max(1.0, page.Size.Height);
            double minScale = allowSmallSize ? 0.05 : 1.2;
            double maxScale = 3.5;
            double scale = Math.Clamp(targetWidthPx / srcW, minScale, maxScale);

            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Round(srcW * scale),
                DestinationHeight = (uint)Math.Round(srcH * scale),
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };

            using var ras = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ras, options);
            ras.Seek(0);

            using var netStream = ras.AsStreamForRead();
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = netStream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            _renderGate.Release();
        }
    }

    /// <summary>
    /// 将内存中的矢量 PDF（已含批注）交给 Windows 原生引擎渲染为 PNG 预览字节，仅用于「扫码带走」网页预览卡。
    /// </summary>
    public static async Task<List<byte[]>> RenderPdfBytesToPngAsync(byte[] pdfBytes, double targetWidthPx = 1400)
    {
        var results = new List<byte[]>();
        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pdfBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        input.Seek(0);
        var doc = await PdfDocument.LoadFromStreamAsync(input);
        uint count = doc.PageCount;
        for (uint i = 0; i < count; i++)
        {
            using var page = doc.GetPage(i);
            double srcW = Math.Max(1.0, page.Size.Width);
            double srcH = Math.Max(1.0, page.Size.Height);
            double scale = Math.Clamp(targetWidthPx / srcW, 0.4, 3.5);
            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(srcW * scale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(srcH * scale)),
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };
            using var ras = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ras, options);
            ras.Seek(0);
            using var net = ras.AsStreamForRead();
            using var ms = new MemoryStream();
            await net.CopyToAsync(ms);
            results.Add(ms.ToArray());
        }
        return results;
    }

    public void Close()
    {
        _doc = null;
        FilePath = string.Empty;
    }
}

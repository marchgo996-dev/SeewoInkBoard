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

    public string FilePath { get; private set; } = string.Empty;
    public string FileName => string.IsNullOrEmpty(FilePath) ? string.Empty : Path.GetFileName(FilePath);
    public int PageCount => (int)(_doc?.PageCount ?? 0);
    public bool IsLoaded => _doc != null && PageCount > 0;

    public async Task<bool> LoadAsync(string filePath)
    {
        Close();
        var file = await StorageFile.GetFileFromPathAsync(filePath);
        _doc = await PdfDocument.LoadFromFileAsync(file);
        FilePath = filePath;
        return PageCount > 0;
    }

    public async Task<BitmapSource?> RenderPageAsync(int pageIndex, double targetWidthPx = 1600)
    {
        if (_doc == null || pageIndex < 0 || pageIndex >= PageCount)
            return null;

        using var page = _doc.GetPage((uint)pageIndex);
        double srcW = Math.Max(1.0, page.Size.Width);
        double srcH = Math.Max(1.0, page.Size.Height);
        double scale = Math.Clamp(targetWidthPx / srcW, 1.0, 2.5);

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

    public void Close()
    {
        _doc = null;
        FilePath = string.Empty;
    }
}

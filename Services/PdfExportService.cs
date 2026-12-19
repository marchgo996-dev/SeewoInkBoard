using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 纯矢量 PDF 导出器（PDFsharp，MIT 开源）：
/// - 原 PDF 页面按原页矢量内容导入（文字/路径/渐变/表单完整保留），绝不渲染成位图；
/// - 白板自由笔迹、图形、荧光填色、胶带、函数曲线等全部以原生矢量路径写入 PDF；
/// - 新增的 A4/横线/网格模板页以矢量底色与矢量线条绘制；
/// - 仅用户主动粘贴的位图贴纸、实物展台/手机照片等本来就是位图的素材作为图像对象保留。
/// 屏幕缩略图预览仍由 WPF 位图辅助方法负责，两者互不混用。
/// </summary>
public static class PdfExportService
{
    public sealed record PdfEmbeddedAttachment(string Name, byte[] Data);

    /// <summary>
    /// 导出文档中的一页矢量描述。
    /// </summary>
    public sealed class VectorExportPage
    {
        /// <summary>新绘制页面的宽度（PDF 点，1pt = 1/72 inch）</summary>
        public double PdfWidthPt { get; init; } = 595.28;
        /// <summary>新绘制页面的高度（PDF 点）</summary>
        public double PdfHeightPt { get; init; } = 841.89;

        /// <summary>非空时：从该原始 PDF 文件导入指定页的原始矢量内容，并在其上方追加矢量批注。</summary>
        public string? SourcePdfPath { get; init; }
        /// <summary>原始 PDF 的 0 基页索引；&lt; 0 表示这是白板 / A4 / 插入的新页面。</summary>
        public int SourcePageIndex { get; init; } = -1;

        /// <summary>矢量纸张模板（自由白板 / A4 / 横线 / 网格）。</summary>
        public PaperTemplate Template { get; init; } = PaperTemplate.FreeCanvas;
        /// <summary>矢量页面底色（白板底色或所选纸张底色）。</summary>
        public Color BackgroundColor { get; init; } = Colors.White;

        /// <summary>非空时：该页底图本身就是照片/位图（仅展台/手机拍照等场景），其上笔迹依然以矢量叠加。</summary>
        public BitmapSource? RasterBackground { get; init; }

        /// <summary>该页在书写坐标系（画布 DIP）中所对应的矩形。笔迹坐标据此映射到 PDF 点。</summary>
        public Rect MapRect { get; init; }

        /// <summary>需要叠加到本页的笔迹（已带最终矢量轮廓 CachedGeometry）。</summary>
        public IReadOnlyList<InkStrokeData> Strokes { get; init; } = Array.Empty<InkStrokeData>();

        /// <summary>非空时在页面底部居中绘制该逻辑页码（矢量轮廓）。</summary>
        public int? PrintedPageNumber { get; init; }
        /// <summary>页码颜色；通常浅底用深灰、深底用浅灰。</summary>
        public Color PageNumberColor { get; init; } = Color.FromRgb(100, 116, 139);

        public bool IsOriginalPdfPage => SourcePageIndex >= 0 && !string.IsNullOrEmpty(SourcePdfPath);
    }

    internal static readonly Color PageNumberDark = Color.FromRgb(100, 116, 139);
    internal static readonly Color PageNumberLight = Color.FromRgb(203, 213, 225);

    /// <summary>
    /// 生成一张白板或 A4 模板页面的屏幕预览位图（仅用于界面显示、缩略图与扫码分享 PNG 预览，绝不写入 PDF）。
    /// </summary>
    public static BitmapSource RenderTemplatePaperBitmap(PaperTemplate template, Color freeBgColor, int baseWidth = 2100, Color? paperBgOverride = null)
    {
        bool isLandscape = template is PaperTemplate.A4Landscape or PaperTemplate.A4RuledLandscape or PaperTemplate.A4GridLandscape;
        bool isA4 = template != PaperTemplate.FreeCanvas;

        int w = isA4 ? (isLandscape ? 2970 : 2100) : Math.Max(2100, baseWidth);
        int h = isA4 ? (isLandscape ? 2100 : 2970) : Math.Max(1182, (int)Math.Round(w * 9.0 / 16.0));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            Color bg = paperBgOverride ?? (isA4 ? Color.FromRgb(255, 255, 255) : freeBgColor);
            dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, w, h));

            bool drawRuled = template is PaperTemplate.A4RuledPortrait or PaperTemplate.A4RuledLandscape;
            bool drawGrid = template is PaperTemplate.A4GridPortrait or PaperTemplate.A4GridLandscape;

            if (drawRuled || drawGrid)
            {
                double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
                Color lineColor = luma > 140
                    ? Color.FromArgb(68, 100, 116, 139)
                    : Color.FromArgb(68, 226, 232, 240);
                var linePen = new Pen(new SolidColorBrush(lineColor), 1.8);
                linePen.Freeze();
                int marginX = 108;
                int marginY = 128;
                int step = drawGrid ? 80 : 94;

                for (int y = marginY; y <= h - marginY; y += step)
                    dc.DrawLine(linePen, new Point(marginX, y), new Point(w - marginX, y));

                if (drawGrid)
                {
                    for (int x = marginX; x <= w - marginX; x += step)
                        dc.DrawLine(linePen, new Point(x, marginY), new Point(x, h - marginY));
                }
                else
                {
                    var headPen = new Pen(new SolidColorBrush(Color.FromArgb(95, 239, 68, 68)), 2.4);
                    headPen.Freeze();
                    dc.DrawLine(headPen, new Point(marginX, marginY - 20), new Point(w - marginX, marginY - 20));
                }
            }
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static byte[] EncodePng(BitmapSource bmp)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static byte[] EncodeJpeg(BitmapSource bmp, int quality)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static void ExportToPdfFile(string filePath, IReadOnlyList<VectorExportPage> pages, string? title = null, IReadOnlyList<PdfEmbeddedAttachment>? attachments = null)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("没有可导出的页面。");

        byte[] bytes = ExportToPdfBytes(pages, title, includeAnnotations: true, attachments);
        File.WriteAllBytes(filePath, bytes);
    }

    /// <summary>
    /// 导出可再次编辑的 PDF：最终文件含完整矢量批注 + 内嵌干净底稿与归一化批注工程。
    /// 其它阅读器看到完整批注；InkFlow 再次打开时自动还原为可擦除/移动的原生活笔迹。
    /// </summary>
    public static void ExportEditableProjectToFile(string filePath, IReadOnlyList<VectorExportPage> pages, string? title, PdfEditableProject project)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("没有可导出的页面。");
        // 先构建不含任何批注/页码的干净矢量底稿，作为再次打开时的真实页面背景。
        byte[] basePdf = ExportToPdfBytes(pages, title, includeAnnotations: false, attachments: null);
        byte[] metaJson = PdfProjectEmbedService.SerializeProject(project);
        var attachments = new List<PdfEmbeddedAttachment>
        {
            new(PdfProjectEmbedService.BaseEntryName, basePdf),
            new(PdfProjectEmbedService.MetadataEntryName, metaJson)
        };
        byte[] finalPdf = ExportToPdfBytes(pages, title, includeAnnotations: true, attachments);
        File.WriteAllBytes(filePath, finalPdf);
    }

    public static byte[] ExportToPdfBytes(IReadOnlyList<VectorExportPage> pages, string? title = null, bool includeAnnotations = true, IReadOnlyList<PdfEmbeddedAttachment>? attachments = null)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("没有可导出的页面。");

        var sources = new Dictionary<string, PdfDocument>(StringComparer.OrdinalIgnoreCase);
        using var output = new PdfDocument();
        try
        {
            if (!string.IsNullOrWhiteSpace(title))
                output.Info.Title = title;
            output.Info.Creator = "InkFlow SeewoInkBoard";

            foreach (var spec in pages)
            {
                PdfPage page;
                double pw, ph;

                if (spec.IsOriginalPdfPage)
                {
                    string path = spec.SourcePdfPath!;
                    if (!sources.TryGetValue(path, out var source))
                    {
                        source = PdfReader.Open(path, PdfDocumentOpenMode.Import);
                        sources[path] = source;
                    }
                    if (spec.SourcePageIndex < 0 || spec.SourcePageIndex >= source.PageCount)
                        throw new InvalidOperationException($"原 PDF 页码越界：{spec.SourcePageIndex + 1} / {source.PageCount}");

                    // 直接导入原始页面对象：不重绘、不栅格化，原文矢量内容原样保留。
                    page = output.AddPage(source.Pages[spec.SourcePageIndex]);
                    pw = page.Width.Point;
                    ph = page.Height.Point;
                }
                else
                {
                    page = output.AddPage();
                    pw = Math.Max(1.0, spec.PdfWidthPt);
                    ph = Math.Max(1.0, spec.PdfHeightPt);
                    page.Width = XUnit.FromPoint(pw);
                    page.Height = XUnit.FromPoint(ph);
                }

                using (var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
                {
                    if (!spec.IsOriginalPdfPage)
                    {
                        if (spec.RasterBackground != null)
                            DrawRasterBackground(gfx, spec.RasterBackground, pw, ph);
                        else
                            DrawVectorPaper(gfx, pw, ph, spec.Template, spec.BackgroundColor);
                    }

                    if (includeAnnotations)
                    {
                        // 笔迹永远以矢量路径叠加（即使底图是展台照片，笔迹层仍是矢量）。
                        if (spec.IsOriginalPdfPage)
                        {
                            // 原页可能带 /Rotate（横置扫描件等）：XGraphics 的坐标基于未旋转的原始 MediaBox，
                            // 而画布显示与批注坐标基于旋转后的页面，因此需按 /Rotate 逆变换后追加。
                            int rotation = ((page.Rotate % 360) + 360) % 360;
                            double unrotatedW = pw, unrotatedH = ph;
                            double displayW = rotation is 90 or 270 ? unrotatedH : unrotatedW;
                            double displayH = rotation is 90 or 270 ? unrotatedW : unrotatedH;
                            PdfVectorInkRenderer.DrawStrokes(gfx, spec.Strokes, spec.MapRect, displayW, displayH, rotation, unrotatedW, unrotatedH);
                            if (spec.PrintedPageNumber is int rotatedNumber)
                                PdfVectorInkRenderer.DrawPageNumber(gfx, rotatedNumber, displayW, displayH, spec.PageNumberColor, rotation, unrotatedW, unrotatedH);
                        }
                        else
                        {
                            PdfVectorInkRenderer.DrawStrokes(gfx, spec.Strokes, spec.MapRect, pw, ph);
                            if (spec.PrintedPageNumber is int number)
                                PdfVectorInkRenderer.DrawPageNumber(gfx, number, pw, ph, spec.PageNumberColor);
                        }
                    }
                }
            }

            if (attachments != null)
            {
                foreach (var attachment in attachments)
                {
                    using var payload = new MemoryStream(attachment.Data, writable: false);
                    output.AddEmbeddedFile(attachment.Name, payload);
                }
            }

            using var ms = new MemoryStream();
            output.Save(ms, closeStream: false);
            return ms.ToArray();
        }
        finally
        {
            foreach (var src in sources.Values)
            {
                try { src.Dispose(); } catch { }
            }
            sources.Clear();
        }
    }

    private static void DrawRasterBackground(XGraphics gfx, BitmapSource bmp, double pw, double ph)
    {
        byte[] bytes;
        try
        {
            bytes = bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
                ? EncodePng(bmp)
                : EncodeJpeg(bmp, 95);
        }
        catch
        {
            bytes = EncodePng(bmp);
        }
        using var ms = new MemoryStream(bytes, writable: false);
        using var ximg = XImage.FromStream(ms);
        gfx.DrawImage(ximg, 0, 0, pw, ph);
    }

    /// <summary>
    /// 矢量纸张：底色矩形 + 横线/网格/标题红线，全部为 PDF 线段与填充指令。
    /// 坐标比例与屏幕 RenderTemplatePaperBitmap 保持 1:1 对应。
    /// </summary>
    private static void DrawVectorPaper(XGraphics gfx, double pageWidthPt, double pageHeightPt, PaperTemplate template, Color bg)
    {
        var bgBrush = new XSolidBrush(XColor.FromArgb(bg.A, bg.R, bg.G, bg.B));
        gfx.DrawRectangle(bgBrush, 0, 0, pageWidthPt, pageHeightPt);

        bool isLandscape = template is PaperTemplate.A4Landscape or PaperTemplate.A4RuledLandscape or PaperTemplate.A4GridLandscape;
        bool isA4 = template != PaperTemplate.FreeCanvas;
        double w = isA4 ? (isLandscape ? 2970 : 2100) : 2100;
        double h = isA4 ? (isLandscape ? 2100 : 2970) : 1182;
        double sx = pageWidthPt / w;
        double sy = pageHeightPt / h;
        double sw = (sx + sy) * 0.5;

        bool drawRuled = template is PaperTemplate.A4RuledPortrait or PaperTemplate.A4RuledLandscape;
        bool drawGrid = template is PaperTemplate.A4GridPortrait or PaperTemplate.A4GridLandscape;
        if (!drawRuled && !drawGrid)
            return;

        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        Color lineColor = luma > 140
            ? Color.FromArgb(68, 100, 116, 139)
            : Color.FromArgb(68, 226, 232, 240);
        var linePen = new XPen(XColor.FromArgb(lineColor.A, lineColor.R, lineColor.G, lineColor.B), 1.8 * sw)
        {
            LineCap = XLineCap.Flat,
            LineJoin = XLineJoin.Miter
        };
        const int marginX = 108;
        const int marginY = 128;
        int step = drawGrid ? 80 : 94;

        for (int y = marginY; y <= h - marginY; y += step)
            gfx.DrawLine(linePen, marginX * sx, y * sy, (w - marginX) * sx, y * sy);

        if (drawGrid)
        {
            for (int x = marginX; x <= w - marginX; x += step)
                gfx.DrawLine(linePen, x * sx, marginY * sy, x * sx, (h - marginY) * sy);
        }
        else
        {
            var headPen = new XPen(XColor.FromArgb(95, 239, 68, 68), 2.4 * sw)
            {
                LineCap = XLineCap.Flat
            };
            gfx.DrawLine(headPen, marginX * sx, (marginY - 20) * sy, (w - marginX) * sx, (marginY - 20) * sy);
        }
    }
}

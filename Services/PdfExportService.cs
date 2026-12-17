using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 零第三方依赖的标准 PDF 1.4 导出器：
/// 直接将每页白板/A4纸/已批注PDF页面高质量渲染并封装为标准 DCTDecode JPEG 矢量页面，
/// 完美兼容 Adobe Acrobat / Edge / Chrome / WPS / 打印机直接打印。
/// </summary>
public static class PdfExportService
{
    public sealed class ExportPageSpec
    {
        public required BitmapSource PageBitmap { get; init; }
        public double PdfWidthPt { get; init; } = 595.28;  // 默认 A4 竖版宽度 (pt)
        public double PdfHeightPt { get; init; } = 841.89; // 默认 A4 竖版高度 (pt)
    }

    /// <summary>
    /// 生成一张白板或 A4 模板页面的高分辨率位图（2100x2970 ~254 DPI，用于 PDF 中插页、A4 分页显示及高清导出）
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

    /// <summary>
    /// 将单页背景（PDF原页 / A4纸 / 白板底色 / 手机投屏照片）与该页上的所有笔迹合成为高分辨率导出位图
    /// </summary>
    public static BitmapSource CompositePageWithInk(
        BitmapSource? bgBitmap,
        Color solidBg,
        IReadOnlyList<InkStrokeData> strokes,
        double canvasWidth,
        double canvasHeight,
        Rect contentRectOnCanvas)
    {
        int outW = bgBitmap != null
            ? Math.Clamp(Math.Max(bgBitmap.PixelWidth, 2100), 2100, 3200)
            : (int)Math.Clamp(canvasWidth * 2.0, 2200, 3200);
        int outH = bgBitmap != null
            ? (int)Math.Round(outW * (bgBitmap.PixelHeight / (double)Math.Max(1, bgBitmap.PixelWidth)))
            : (int)Math.Clamp(canvasHeight * 2.0, 1240, 2400);

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen())
        {
            if (bgBitmap != null)
            {
                dc.DrawImage(bgBitmap, new Rect(0, 0, outW, outH));
            }
            else
            {
                dc.DrawRectangle(new SolidColorBrush(solidBg), null, new Rect(0, 0, outW, outH));
            }

            // 将画布坐标映射到导出页坐标系
            double srcX = contentRectOnCanvas.IsEmpty ? 0 : contentRectOnCanvas.X;
            double srcY = contentRectOnCanvas.IsEmpty ? 0 : contentRectOnCanvas.Y;
            double srcW = Math.Max(1.0, contentRectOnCanvas.IsEmpty ? canvasWidth : contentRectOnCanvas.Width);
            double srcH = Math.Max(1.0, contentRectOnCanvas.IsEmpty ? canvasHeight : contentRectOnCanvas.Height);

            double sx = outW / srcW;
            double sy = outH / srcH;

            dc.PushClip(new RectangleGeometry(new Rect(0, 0, outW, outH)));
            dc.PushTransform(new ScaleTransform(sx, sy));
            dc.PushTransform(new TranslateTransform(-srcX, -srcY));

            foreach (var stroke in strokes)
            {
                if (stroke.CachedGeometry == null) continue;
                var brush = new SolidColorBrush(stroke.EffectiveRenderColor);
                brush.Freeze();

                if (stroke.IsShape)
                {
                    var pen = new Pen(brush, stroke.BaseThickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    if (stroke.IsDashedShape)
                        pen.DashStyle = new DashStyle(new[] { 4.0, 3.0 }, 0);
                    pen.Freeze();
                    dc.DrawGeometry(null, pen, stroke.CachedGeometry);
                }
                else
                {
                    dc.DrawGeometry(brush, null, stroke.CachedGeometry);
                }
            }

            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(outW, outH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static void ExportToPdfFile(string filePath, IReadOnlyList<ExportPageSpec> pages)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("没有可导出的页面。");

        using var fs = File.Create(filePath);
        ExportToPdfStream(fs, pages);
    }

    public static byte[] ExportToPdfBytes(IReadOnlyList<ExportPageSpec> pages)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("没有可导出的页面。");

        using var ms = new MemoryStream();
        ExportToPdfStream(ms, pages);
        return ms.ToArray();
    }

    public static byte[] EncodePng(BitmapSource bmp)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static void ExportToPdfStream(Stream output, IReadOnlyList<ExportPageSpec> pages)
    {
        if (pages.Count == 0)
            throw new InvalidOperationException("没有可导出的页面。");

        long baseOffset = output.Position;
        var offsets = new List<long> { 0 }; // obj 0 free

        void WriteAscii(string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            output.Write(b, 0, b.Length);
        }

        int BeginObj()
        {
            offsets.Add(output.Position - baseOffset);
            int id = offsets.Count - 1;
            WriteAscii($"{id} 0 obj\n");
            return id;
        }

        void EndObj() => WriteAscii("\nendobj\n");

        WriteAscii("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        // 预分配对象号：1=Catalog, 2=Pages, 每页 3 个对象 (Page, Image XObject, Contents)
        int pageCount = pages.Count;
        var pageObjIds = new List<int>(pageCount);
        for (int i = 0; i < pageCount; i++)
            pageObjIds.Add(3 + i * 3);

        // Obj 1: Catalog
        BeginObj();
        WriteAscii("<< /Type /Catalog /Pages 2 0 R >>");
        EndObj();

        // Obj 2: Pages
        BeginObj();
        WriteAscii("<< /Type /Pages /Kids [");
        foreach (int pid in pageObjIds)
            WriteAscii($" {pid} 0 R");
        WriteAscii($" ] /Count {pageCount} >>");
        EndObj();

        for (int i = 0; i < pageCount; i++)
        {
            var spec = pages[i];
            byte[] jpeg = EncodeJpeg(spec.PageBitmap, 95);
            int imgW = spec.PageBitmap.PixelWidth;
            int imgH = spec.PageBitmap.PixelHeight;
            double ptW = spec.PdfWidthPt;
            double ptH = spec.PdfHeightPt;

            int pageId = 3 + i * 3;
            int imgId = pageId + 1;
            int contentId = pageId + 2;

            // Page Obj
            BeginObj();
            WriteAscii(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {ptW:0.##} {ptH:0.##}] " +
                $"/Resources << /XObject << /Im0 {imgId} 0 R >> >> /Contents {contentId} 0 R >>");
            EndObj();

            // Image XObject Obj
            BeginObj();
            WriteAscii(
                $"<< /Type /XObject /Subtype /Image /Width {imgW} /Height {imgH} " +
                $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
            output.Write(jpeg, 0, jpeg.Length);
            WriteAscii("\nendstream");
            EndObj();

            // Contents Obj
            string drawCmd = $"q {ptW:0.##} 0 0 {ptH:0.##} 0 0 cm /Im0 Do Q\n";
            byte[] drawBytes = Encoding.ASCII.GetBytes(drawCmd);
            BeginObj();
            WriteAscii($"<< /Length {drawBytes.Length} >>\nstream\n");
            output.Write(drawBytes, 0, drawBytes.Length);
            WriteAscii("endstream");
            EndObj();
        }

        long xrefPos = output.Position - baseOffset;
        WriteAscii($"xref\n0 {offsets.Count}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
            WriteAscii($"{offsets[i]:0000000000} 00000 n \n");

        WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
    }

    private static byte[] EncodeJpeg(BitmapSource bmp, int quality)
    {
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }
}

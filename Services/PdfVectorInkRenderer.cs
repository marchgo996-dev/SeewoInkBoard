using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Dialogs;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace SeewoInkBoard.Services;

/// <summary>
/// 白板坐标 → PDF 页面坐标的仿射映射（平移 + 缩放）。
/// </summary>
internal readonly record struct PdfPageMap(double M11, double M12, double M21, double M22, double OffsetX, double OffsetY)
{
    public double ScaleX => Math.Sqrt(M11 * M11 + M21 * M21);
    public double ScaleY => Math.Sqrt(M12 * M12 + M22 * M22);
    public double AverageScale => (ScaleX + ScaleY) * 0.5;
    public bool IsAxisAlignedPositive => Math.Abs(M12) < 1e-12 && Math.Abs(M21) < 1e-12 && M11 > 0 && M22 > 0;

    public XPoint MapPoint(WpfPoint p) => new(M11 * p.X + M12 * p.Y + OffsetX, M21 * p.X + M22 * p.Y + OffsetY);

    /// <summary>
    /// 建立「画布 DIP → PDF 原始（未旋转）页面坐标」的仿射映射。
    /// rotation 为 PDF /Rotate（顺时针 0/90/180/270）：显示坐标系先按比例映射，再逆旋转到 PDF 原始
    /// 用户空间，从而与 XGraphics 在导入页上追加内容时的坐标系严格一致。
    /// </summary>
    public static PdfPageMap Create(Rect mapRect, double displayWidth, double displayHeight, int rotation, double unrotatedWidth, double unrotatedHeight)
    {
        double sx = displayWidth / Math.Max(0.0001, mapRect.Width);
        double sy = displayHeight / Math.Max(0.0001, mapRect.Height);
        double tx = -mapRect.X * sx;
        double ty = -mapRect.Y * sy;
        switch (((rotation % 360) + 360) % 360)
        {
            case 90:
                return new PdfPageMap(0, sy, -sx, 0, ty, unrotatedHeight - tx);
            case 180:
                return new PdfPageMap(-sx, 0, 0, -sy, unrotatedWidth - tx, unrotatedHeight - ty);
            case 270:
                return new PdfPageMap(0, -sy, sx, 0, unrotatedWidth - ty, tx);
            default:
                return new PdfPageMap(sx, 0, 0, sy, tx, ty);
        }
    }
}

/// <summary>
/// 将白板原生的矢量几何（笔锋轮廓、橡皮布尔切分结果、几何图形、文字轮廓）
/// 直接写入 PDF 内容流为路径/填充/描边指令，绝不经过位图渲染。
/// 仅「贴纸」「照片底图」这类本身就是位图的素材才作为图像对象嵌入。
/// </summary>
internal static class PdfVectorInkRenderer
{
    private static readonly Typeface CircleMathTypeface = new(
        new FontFamily("Times New Roman, Cambria Math, Georgia"),
        FontStyles.Italic,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly Typeface PageNumberTypeface = new(
        new FontFamily("Segoe UI, Microsoft YaHei, Arial"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static XColor ToXColor(WpfColor c) => XColor.FromArgb(c.A, c.R, c.G, c.B);

    /// <summary>
    /// 在已经建立好的 XGraphics（PDF 点坐标、左上角原点）上绘制一页的笔迹。
    /// mapRect 为该页在画布 DIP 坐标系中的显示矩形。
    /// </summary>
    public static void DrawStrokes(
        XGraphics gfx,
        IReadOnlyList<InkStrokeData> strokes,
        Rect mapRect,
        double pageWidthPt,
        double pageHeightPt,
        int pageRotation = 0,
        double unrotatedWidthPt = 0,
        double unrotatedHeightPt = 0)
    {
        if (strokes.Count == 0 || mapRect.Width <= 0.01 || mapRect.Height <= 0.01)
            return;

        if (unrotatedWidthPt <= 0.01 || unrotatedHeightPt <= 0.01)
        {
            unrotatedWidthPt = pageWidthPt;
            unrotatedHeightPt = pageHeightPt;
        }
        var map = PdfPageMap.Create(mapRect, pageWidthPt, pageHeightPt, pageRotation, unrotatedWidthPt, unrotatedHeightPt);

        foreach (var stroke in strokes)
        {
            if (!MayTouchPage(stroke, mapRect))
                continue;
            DrawStroke(gfx, stroke, map, strokes);
        }
    }

    private static bool MayTouchPage(InkStrokeData stroke, Rect pageRectOnCanvas)
    {
        Rect bounds = stroke.Bounds;
        if (bounds.IsEmpty && stroke.CachedGeometry != null)
            bounds = stroke.CachedGeometry.Bounds;
        if (bounds.IsEmpty || bounds.Width <= 0 && bounds.Height <= 0)
            return true;

        // 坐标轴刻度文字、圆心 O 标注等附属元素可能略微超出几何外框，留出安全边距。
        double pad = Math.Max(72.0, stroke.BaseThickness * 4.0);
        return bounds.Right + pad >= pageRectOnCanvas.Left
            && bounds.Left - pad <= pageRectOnCanvas.Right
            && bounds.Bottom + pad >= pageRectOnCanvas.Top
            && bounds.Top - pad <= pageRectOnCanvas.Bottom;
    }

    private static XSolidBrush Solid(WpfColor color) => new(ToXColor(color));

    private static void DrawStroke(XGraphics gfx, InkStrokeData stroke, in PdfPageMap map, IReadOnlyList<InkStrokeData>? pageStrokes = null)
    {
        if (stroke.CachedGeometry == null)
            return;

        Color baseColor = stroke.EffectiveRenderColor;
        Color renderColor = baseColor;

        if (stroke.ShapeMode == ToolMode.StickerImage && stroke.StickerImage != null)
        {
            DrawSticker(gfx, stroke, map);
            return;
        }

        if (stroke.IsShape)
        {
            var path = BuildPdfPath(stroke.CachedGeometry, map);
            if (path == null)
                return;

            // 1) 半透明高亮填色（若该图形被荧光笔填色）
            if (stroke.FillColor is { } fc)
            {
                byte fa = stroke.FillAlpha;
                if (fa > 0)
                {
                    var fillBrush = Solid(Color.FromArgb(fa, fc.R, fc.G, fc.B));
                    gfx.DrawPath(fillBrush, path);
                }
            }

            // 2) 图形描边（与屏幕 GetCachedShapePen 一致：圆头圆角；虚线图形用虚线笔）
            if (renderColor.A > 0)
            {
                var pen = new XPen(ToXColor(renderColor), Math.Max(0.05, stroke.BaseThickness * map.AverageScale))
                {
                    LineCap = XLineCap.Round,
                    LineJoin = XLineJoin.Round,
                    DashStyle = stroke.IsDashedShape ? XDashStyle.Dash : XDashStyle.Solid
                };
                gfx.DrawPath(pen, path);
            }

            // 3) 与屏幕 DrawStroke 相同的附属标注：圆心 O、坐标轴 x/y/O 与刻度数字
            DrawShapeDecorations(gfx, stroke, map, renderColor, pageStrokes);
            return;
        }

        // 普通笔锋 / 荧光笔 / 胶带：它们本身已是闭合矢量轮廓
        var outline = BuildPdfPath(stroke.CachedGeometry, map);
        if (outline == null)
            return;

        if (stroke.PenStyle == PenStyle.Tape && stroke.IsTapeRevealed)
        {
            // 已揭开胶带：极淡胶带底 + 虚线轮廓（与 DrawStroke 一致）
            if (baseColor.A > 0)
                gfx.DrawPath(Solid(baseColor), outline);

            var outlinePen = new XPen(XColor.FromArgb(140, baseColor.R, baseColor.G, baseColor.B), Math.Max(0.05, 1.4 * map.AverageScale))
            {
                LineCap = XLineCap.Round,
                LineJoin = XLineJoin.Round,
                DashStyle = XDashStyle.Dash
            };
            gfx.DrawPath(outlinePen, outline);
            return;
        }

        if (renderColor.A <= 0)
            return;
        gfx.DrawPath(Solid(renderColor), outline);
    }

    private static void DrawSticker(XGraphics gfx, InkStrokeData stroke, in PdfPageMap map)
    {
        var bmp = stroke.StickerImage;
        if (bmp == null)
            return;

        var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
        if (r.Width < 2 || r.Height < 2)
            return;

        bool hasRotSticker = Math.Abs(stroke.StickerRotationDeg) > 0.1;
        bool hasFlipSticker = stroke.StickerFlipX || stroke.StickerFlipY;

        // 旋转过的原 PDF 页（/Rotate）：画布→原始页坐标含 90° 倍数旋转。将贴纸自身（位图素材）
        // 按完整仿射矩阵预渲染为透明 PNG，再轴对齐嵌入原始页；矢量笔迹仍走纯 PDF 路径不受影响。
        if (!map.IsAxisAlignedPositive)
        {
            DrawStickerOnRotatedPage(gfx, bmp, stroke, r, map, hasRotSticker, hasFlipSticker);
            return;
        }

        byte[] png;
        try
        {
            png = PdfExportService.EncodePng(bmp);
        }
        catch
        {
            return;
        }

        // XImage 在嵌入时可能需要回读流，保持 MemoryStream 存活至绘制结束。
        var ms = new MemoryStream(png, writable: false);
        using var ximg = XImage.FromStream(ms);

        double sx = map.ScaleX;
        double sy = map.ScaleY;
        double x = (r.Left - map.OffsetX) * sx;
        double y = (r.Top - map.OffsetY) * sy;
        double w = r.Width * sx;
        double h = r.Height * sy;

        bool hasRot = hasRotSticker;
        bool hasFlip = hasFlipSticker;
        if (!hasRot && !hasFlip)
        {
            gfx.DrawImage(ximg, x, y, w, h);
            return;
        }

        double cx = x + w * 0.5;
        double cy = y + h * 0.5;
        var state = gfx.Save();
        try
        {
            gfx.TranslateTransform(cx, cy);
            if (hasRot)
                gfx.RotateTransform(stroke.StickerRotationDeg);
            if (hasFlip)
                gfx.ScaleTransform(stroke.StickerFlipX ? -1.0 : 1.0, stroke.StickerFlipY ? -1.0 : 1.0);
            gfx.TranslateTransform(-cx, -cy);
            gfx.DrawImage(ximg, x, y, w, h);
        }
        finally
        {
            gfx.Restore(state);
        }
    }

    private static void DrawStickerOnRotatedPage(XGraphics gfx, BitmapSource bmp, InkStrokeData stroke, Rect r, in PdfPageMap map, bool hasRot, bool hasFlip)
    {
        double cx = r.Left + r.Width * 0.5;
        double cy = r.Top + r.Height * 0.5;

        // 贴纸在画布中的外包旋转矩形 → 映射到未旋转 PDF 点坐标，求轴对齐外接框。
        var rotMatrix = Matrix.Identity;
        if (hasRot)
            rotMatrix.RotateAt(stroke.StickerRotationDeg, cx, cy);
        WpfPoint[] corners = [new(r.Left, r.Top), new(r.Right, r.Top), new(r.Right, r.Bottom), new(r.Left, r.Bottom)];
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var corner in corners)
        {
            WpfPoint pc = hasRot ? rotMatrix.Transform(corner) : corner;
            XPoint q = map.MapPoint(pc);
            minX = Math.Min(minX, q.X);
            maxX = Math.Max(maxX, q.X);
            minY = Math.Min(minY, q.Y);
            maxY = Math.Max(maxY, q.Y);
        }
        double bw = maxX - minX, bh = maxY - minY;
        if (!(bw > 0.01) || !(bh > 0.01) || !double.IsFinite(bw) || !double.IsFinite(bh))
            return;

        // 保持贴纸素材清晰度：优先接近原始像素密度，并限制为合理的内存上限。
        double k = Math.Clamp(Math.Max(bmp.PixelWidth, bmp.PixelHeight) / Math.Max(bw, bh), 2.0, 6.0);
        double maxDimension = Math.Max(bw, bh) * k;
        if (maxDimension > 3000.0)
            k *= 3000.0 / maxDimension;
        int pxW = Math.Max(1, (int)Math.Ceiling(bw * k));
        int pxH = Math.Max(1, (int)Math.Ceiling(bh * k));

        // System.Windows.Media.Matrix 为行向量约定：x' = x*M11 + y*M21 + OffsetX。
        var mapMatrix = new Matrix(map.M11, map.M21, map.M12, map.M22, map.OffsetX, map.OffsetY);
        var pixelMatrix = new Matrix(k, 0, 0, k, -minX * k, -minY * k);
        var total = Matrix.Multiply(mapMatrix, pixelMatrix);

        var dv = new DrawingVisual { Transform = new MatrixTransform(total) };
        using (var dc = dv.RenderOpen())
        {
            bool pushed = false;
            if (hasRot || hasFlip)
            {
                var tg = new TransformGroup();
                if (hasFlip)
                    tg.Children.Add(new ScaleTransform(stroke.StickerFlipX ? -1.0 : 1.0, stroke.StickerFlipY ? -1.0 : 1.0, cx, cy));
                if (hasRot)
                    tg.Children.Add(new RotateTransform(stroke.StickerRotationDeg, cx, cy));
                tg.Freeze();
                dc.PushTransform(tg);
                pushed = true;
            }
            dc.DrawImage(bmp, r);
            if (pushed)
                dc.Pop();
        }

        BitmapSource rendered;
        try
        {
            var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            rendered = rtb;
        }
        catch
        {
            return;
        }

        byte[] png = PdfExportService.EncodePng(rendered);
        var ms = new MemoryStream(png, writable: false);
        using var ximg = XImage.FromStream(ms);
        gfx.DrawImage(ximg, minX, minY, bw, bh);
    }

    private static void DrawShapeDecorations(XGraphics gfx, InkStrokeData stroke, in PdfPageMap map, Color color, IReadOnlyList<InkStrokeData>? pageStrokes = null)
    {
        if (stroke.ShapeMode == ToolMode.ShapeEllipse && stroke.ShowCircleCenterO)
        {
            var rBox = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            var center = new WpfPoint(rBox.Left + rBox.Width * 0.5, rBox.Top + rBox.Height * 0.5);
            double dotR = Math.Clamp(stroke.BaseThickness * 0.62, 2.8, 5.4);
            DrawDisc(gfx, map, center, dotR, color);

            double fontSize = Math.Clamp(14.0 + stroke.BaseThickness * 1.1, 15.0, 28.0);
            DrawMathText(gfx, map, "O", center.X + dotR + 4.5, center.Y + 1.0, fontSize, color);
        }
        else if (stroke.ShapeMode == ToolMode.ShapeAxes &&
                 (stroke.ShowCircleCenterO || stroke.ShowAxesPositiveDirection || stroke.AxesTickMode != AxesTickMode.None))
        {
            var rAxes = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            if (rAxes.Width < 10 || rAxes.Height < 10)
                rAxes = stroke.Bounds;
            WpfPoint origin = SeewoInkCanvas.GetAxesOriginPoint(stroke);
            double fontSize = Math.Clamp(14.5 + stroke.BaseThickness * 1.1, 15.0, 26.0);
            var smartCallouts = AxisSmartAnnotationEngine.Analyze(stroke, pageStrokes);
            bool hasSmartCallouts = smartCallouts.Count > 0;

            if (stroke.ShowCircleCenterO)
            {
                double dotR = Math.Clamp(stroke.BaseThickness * 0.72, 2.8, 5.2);
                DrawDisc(gfx, map, origin, dotR, color);
                double ftOWidth = MeasureMathText("O", fontSize).Width;
                DrawMathText(gfx, map, "O", origin.X - ftOWidth - dotR - 4.0, origin.Y + 2.0, fontSize, color);
            }

            if (stroke.ShowAxesPositiveDirection)
            {
                double xWidth = MeasureMathText("x", fontSize).Width;
                DrawMathText(gfx, map, "x", rAxes.Right - xWidth - 6.0, origin.Y + 5.0, fontSize, color);
                DrawMathText(gfx, map, "y", origin.X + 8.0, rAxes.Top + 2.0, fontSize, color);
            }

            if (stroke.AxesTickMode != AxesTickMode.None && stroke.AxesPxPerUnit > 2.0)
            {
                double origW = Math.Max(40.0, (stroke.AxesXMax - stroke.AxesXMin) > 0 ? Math.Max(rAxes.Width, 40.0) : rAxes.Width);
                double spanX = Math.Max(1e-4, stroke.AxesXMax - stroke.AxesXMin);
                double effectivePpu = stroke.AxesPxPerUnit;
                if (effectivePpu <= 0)
                    effectivePpu = origW / Math.Max(20.0, spanX);

                double tickFont = Math.Clamp(11.0 + stroke.BaseThickness * 0.65, 11.5, 19.0);
                double lastDrawnX = double.NegativeInfinity;
                foreach (int n in FunctionPlotWindow.EnumerateAxisTickValues(rAxes.Left + 16, rAxes.Right - 22, origin.X, effectivePpu, stroke.AxesTickMode, positiveIsUp: false))
                {
                    double tx = origin.X + n * effectivePpu;
                    if (Math.Abs(tx - origin.X) < 12.0 || (tx - lastDrawnX) < 18.0 && Math.Abs(n) != 1)
                        continue;
                    string text = n.ToString(CultureInfo.InvariantCulture);
                    var ft = MeasureMathText(text, tickFont);
                    if (hasSmartCallouts && (Math.Abs(n) != 1 || SmartLabelCollides(smartCallouts, tx - ft.Width * 0.5, origin.Y + 6.0, ft.Width, ft.Height)))
                        continue;
                    DrawMathText(gfx, map, text, tx - ft.Width * 0.5, origin.Y + 6.0, tickFont, color, ft);
                    lastDrawnX = tx;
                }

                double lastDrawnY = double.PositiveInfinity;
                foreach (int n in FunctionPlotWindow.EnumerateAxisTickValues(rAxes.Top + 22, rAxes.Bottom - 14, origin.Y, effectivePpu, stroke.AxesTickMode, positiveIsUp: true))
                {
                    double ty = origin.Y - n * effectivePpu;
                    if (Math.Abs(ty - origin.Y) < 12.0 || (lastDrawnY - ty) < 16.0 && Math.Abs(n) != 1)
                        continue;
                    string text = n.ToString(CultureInfo.InvariantCulture);
                    var ft = MeasureMathText(text, tickFont);
                    if (hasSmartCallouts && (Math.Abs(n) != 1 || SmartLabelCollides(smartCallouts, origin.X - ft.Width - 7.0, ty - ft.Height * 0.5, ft.Width, ft.Height)))
                        continue;
                    DrawMathText(gfx, map, text, origin.X - ft.Width - 7.0, ty - ft.Height * 0.5, tickFont, color, ft);
                    lastDrawnY = ty;
                }
            }

            if (hasSmartCallouts)
                DrawSmartAxisCallouts(gfx, map, smartCallouts);
        }
    }

    private static bool SmartLabelCollides(IReadOnlyList<AxisSmartCallout> callouts, double x, double y, double w, double h)
    {
        var r = new Rect(x, y, w, h);
        r.Inflate(3.0, 3.0);
        foreach (var c in callouts)
        {
            if (c.HasMarker && c.Bounds.IntersectsWith(r))
                return true;
        }
        return false;
    }

    /// <summary>矢量导出智能要点：虚线对称轴、实心标记点、圆角胶囊底与文字轮廓全部是 PDF 路径。</summary>
    private static void DrawSmartAxisCallouts(XGraphics gfx, in PdfPageMap map, IReadOnlyList<AxisSmartCallout> callouts)
    {
        double scale = map.AverageScale;
        var violet = AxisSmartAnnotationEngine.AccentSymmetry;
        var guidePen = new XPen(XColor.FromArgb(185, violet.R, violet.G, violet.B), Math.Max(0.1, 1.6 * scale))
        {
            DashStyle = XDashStyle.Dash,
            LineCap = XLineCap.Round
        };
        foreach (var c in callouts)
        {
            if (c.Kind != AxisSmartKind.SymmetryAxis || double.IsNaN(c.GuideX))
                continue;
            XPoint p1 = map.MapPoint(new WpfPoint(c.GuideX, c.GuideTop));
            XPoint p2 = map.MapPoint(new WpfPoint(c.GuideX, c.GuideBottom));
            gfx.DrawLine(guidePen, p1, p2);
        }

        var darkPen = new XPen(XColor.FromArgb(255, AxisSmartAnnotationEngine.MarkerOutline.R, AxisSmartAnnotationEngine.MarkerOutline.G, AxisSmartAnnotationEngine.MarkerOutline.B), Math.Max(0.12, 1.5 * scale))
        {
            LineCap = XLineCap.Round
        };
        foreach (var c in callouts)
        {
            if (!c.HasMarker)
                continue;
            XPoint center = map.MapPoint(c.Marker);
            double r = 4.2 * scale;
            gfx.DrawEllipse(darkPen, new XSolidBrush(XColor.FromArgb(255, c.Accent.R, c.Accent.G, c.Accent.B)), center.X - r, center.Y - r, r * 2, r * 2);
            double ri = 1.25 * scale;
            gfx.DrawEllipse(new XSolidBrush(XColor.FromArgb(255, 255, 255, 255)), center.X - ri, center.Y - ri, ri * 2, ri * 2);
        }

        var pillColor = AxisSmartAnnotationEngine.PillBackground;
        var pillBrush = new XSolidBrush(XColor.FromArgb(pillColor.A, pillColor.R, pillColor.G, pillColor.B));
        foreach (var c in callouts)
        {
            double radius = c.Bounds.Height * 0.5;
            Geometry pillGeo = new RectangleGeometry(c.Bounds, radius, radius);
            var pillPath = BuildPdfPath(pillGeo, map);
            if (pillPath != null)
            {
                gfx.DrawPath(pillBrush, pillPath);
                var pillPen = new XPen(XColor.FromArgb(235, c.Accent.R, c.Accent.G, c.Accent.B), Math.Max(0.1, 1.05 * scale));
                gfx.DrawPath(pillPen, pillPath);
            }
            try
            {
                var ft = AxisSmartAnnotationEngine.CreateText(c.Text, Brushes.Black);
                var outline = ft.BuildGeometry(new WpfPoint(c.Bounds.X + 7.0, c.Bounds.Y + 3.2));
                FillOutline(gfx, outline, map, Color.FromArgb(255, c.Accent.R, c.Accent.G, c.Accent.B));
            }
            catch { }
        }
    }

    private static void DrawDisc(XGraphics gfx, in PdfPageMap map, WpfPoint center, double radiusCanvas, Color color)
    {
        if (color.A <= 0)
            return;
        XPoint c = map.MapPoint(center);
        double r = radiusCanvas * map.AverageScale;
        gfx.DrawEllipse(Solid(color), c.X - r, c.Y - r, r * 2.0, r * 2.0);
    }

    private static FormattedText MeasureMathText(string text, double fontSize)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            CircleMathTypeface,
            fontSize,
            Brushes.Black,
            1.0);
    }

    private static void DrawMathText(XGraphics gfx, in PdfPageMap map, string text, double x, double y, double fontSize, Color color, FormattedText? measured = null)
    {
        if (color.A <= 0)
            return;
        var ft = measured ?? MeasureMathText(text, fontSize);
        Geometry? outline = null;
        try
        {
            outline = ft.BuildGeometry(new WpfPoint(x, y));
        }
        catch
        {
            return;
        }
        FillOutline(gfx, outline, map, color);
    }

    /// <summary>
    /// 在导出页底部居中写入矢量页码（字形轮廓路径，不依赖 PDF 字体嵌入）。
    /// </summary>
    public static void DrawPageNumber(XGraphics gfx, int pageNumber, double pageWidthPt, double pageHeightPt, Color color, int pageRotation = 0, double unrotatedWidthPt = 0, double unrotatedHeightPt = 0)
    {
        string text = pageNumber.ToString(CultureInfo.InvariantCulture);
        const double fontSize = 10.5;
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            PageNumberTypeface,
            fontSize,
            Brushes.Black,
            1.0);
        double x = (pageWidthPt - ft.Width) * 0.5;
        double y = pageHeightPt - 20.0 - ft.Height;
        Geometry outline;
        try
        {
            outline = ft.BuildGeometry(new WpfPoint(x, y));
        }
        catch
        {
            return;
        }
        if (unrotatedWidthPt <= 0.01 || unrotatedHeightPt <= 0.01)
        {
            unrotatedWidthPt = pageWidthPt;
            unrotatedHeightPt = pageHeightPt;
        }
        var map = PdfPageMap.Create(new Rect(0, 0, pageWidthPt, pageHeightPt), pageWidthPt, pageHeightPt, pageRotation, unrotatedWidthPt, unrotatedHeightPt);
        FillOutline(gfx, outline, map, color);
    }

    private static void FillOutline(XGraphics gfx, Geometry outline, in PdfPageMap map, Color color)
    {
        if (color.A <= 0)
            return;
        var path = BuildPdfPath(outline, map);
        if (path == null)
            return;
        gfx.DrawPath(Solid(color), path);
    }

    /// <summary>
    /// 将任意 WPF Geometry（StreamGeometry / PathGeometry / 椭圆 / 圆角矩形 / 布尔运算结果 / 字形轮廓）
    /// 无损转换为 PDF 矢量路径：折线→l，三次贝塞尔→c，二次贝塞尔与圆弧→精确分段三次贝塞尔。
    /// </summary>
    internal static XGraphicsPath? BuildPdfPath(Geometry geometry, in PdfPageMap map)
    {
        PathGeometry? pg;
        try
        {
            pg = geometry as PathGeometry ?? PathGeometry.CreateFromGeometry(geometry);
        }
        catch
        {
            return null;
        }
        if (pg == null)
            return null;

        var path = new XGraphicsPath
        {
            FillMode = pg.FillRule == FillRule.EvenOdd ? XFillMode.Alternate : XFillMode.Winding
        };

        bool hasFigure = false;
        foreach (var fig in pg.Figures)
        {
            WpfPoint cur = fig.StartPoint;
            // PDFsharp 公共 StartFigure 在上一开放子路径未 Close 时不会可靠写入新的 m 指令；
            // 通过同一实例内部 CoreGraphicsPath.MoveTo 显式开启每条子路径，开放折线/刻度不会互相连错。
            ForceMoveTo(path, map.MapPoint(cur));
            hasFigure = true;

            foreach (var seg in fig.Segments)
            {
                switch (seg)
                {
                    case LineSegment line:
                    {
                        WpfPoint p = line.Point;
                        path.AddLine(map.MapPoint(cur), map.MapPoint(p));
                        cur = p;
                        break;
                    }
                    case PolyLineSegment poly:
                    {
                        foreach (var p in poly.Points)
                        {
                            path.AddLine(map.MapPoint(cur), map.MapPoint(p));
                            cur = p;
                        }
                        break;
                    }
                    case BezierSegment bez:
                    {
                        WpfPoint p1 = bez.Point1, p2 = bez.Point2, p3 = bez.Point3;
                        path.AddBezier(map.MapPoint(cur), map.MapPoint(p1), map.MapPoint(p2), map.MapPoint(p3));
                        cur = p3;
                        break;
                    }
                    case PolyBezierSegment polyBez:
                    {
                        var pts = polyBez.Points;
                        for (int i = 0; i + 2 < pts.Count; i += 3)
                        {
                            WpfPoint p1 = pts[i], p2 = pts[i + 1], p3 = pts[i + 2];
                            path.AddBezier(map.MapPoint(cur), map.MapPoint(p1), map.MapPoint(p2), map.MapPoint(p3));
                            cur = p3;
                        }
                        break;
                    }
                    case QuadraticBezierSegment quad:
                    {
                        WpfPoint c = quad.Point1, p = quad.Point2;
                        AddQuadraticAsCubic(path, map, cur, c, p);
                        cur = p;
                        break;
                    }
                    case PolyQuadraticBezierSegment polyQuad:
                    {
                        var pts = polyQuad.Points;
                        for (int i = 0; i + 1 < pts.Count; i += 2)
                        {
                            WpfPoint c = pts[i], p = pts[i + 1];
                            AddQuadraticAsCubic(path, map, cur, c, p);
                            cur = p;
                        }
                        break;
                    }
                    case ArcSegment arc:
                    {
                        AppendArcAsBeziers(path, map, ref cur, arc);
                        break;
                    }
                }
            }

            if (fig.IsClosed)
                path.CloseFigure();
        }

        return hasFigure ? path : null;
    }

    private static readonly System.Reflection.FieldInfo? CorePathField =
        typeof(XGraphicsPath).GetField("CorePath", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.MethodInfo? CoreMoveToMethod =
        CorePathField?.FieldType.GetMethod("MoveTo", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

    private static void ForceMoveTo(XGraphicsPath path, XPoint point)
    {
        try
        {
            object? core = CorePathField?.GetValue(path);
            if (core != null && CoreMoveToMethod != null)
            {
                CoreMoveToMethod.Invoke(core, new object[] { point.X, point.Y });
                return;
            }
        }
        catch { }
        path.StartFigure();
        path.AddLine(point, point);
    }

    private static void AddQuadraticAsCubic(XGraphicsPath path, in PdfPageMap map, WpfPoint p0, WpfPoint control, WpfPoint p2)
    {
        // 二次贝塞尔升阶为三次：C1 = P0 + 2/3(C-P0)，C2 = P2 + 2/3(C-P2)
        var c1 = new WpfPoint(p0.X + 2.0 / 3.0 * (control.X - p0.X), p0.Y + 2.0 / 3.0 * (control.Y - p0.Y));
        var c2 = new WpfPoint(p2.X + 2.0 / 3.0 * (control.X - p2.X), p2.Y + 2.0 / 3.0 * (control.Y - p2.Y));
        path.AddBezier(map.MapPoint(p0), map.MapPoint(c1), map.MapPoint(c2), map.MapPoint(p2));
    }

    /// <summary>
    /// WPF ArcSegment（SVG 端点参数化）→ 若干不超过 90° 的三次贝塞尔段。
    /// </summary>
    private static void AppendArcAsBeziers(XGraphicsPath path, in PdfPageMap map, ref WpfPoint cur, ArcSegment arc)
    {
        WpfPoint end = arc.Point;
        double rx = Math.Abs(arc.Size.Width);
        double ry = Math.Abs(arc.Size.Height);
        if (rx < 1e-9 || ry < 1e-9 || (Math.Abs(cur.X - end.X) < 1e-9 && Math.Abs(cur.Y - end.Y) < 1e-9))
        {
            path.AddLine(map.MapPoint(cur), map.MapPoint(end));
            cur = end;
            return;
        }

        double phi = arc.RotationAngle * Math.PI / 180.0;
        double cosPhi = Math.Cos(phi), sinPhi = Math.Sin(phi);
        double dx2 = (cur.X - end.X) * 0.5, dy2 = (cur.Y - end.Y) * 0.5;
        double x1p = cosPhi * dx2 + sinPhi * dy2;
        double y1p = -sinPhi * dx2 + cosPhi * dy2;

        double lambda = (x1p * x1p) / (rx * rx) + (y1p * y1p) / (ry * ry);
        if (lambda > 1.0)
        {
            double sl = Math.Sqrt(lambda);
            rx *= sl;
            ry *= sl;
        }

        double rx2 = rx * rx, ry2 = ry * ry;
        double x1p2 = x1p * x1p, y1p2 = y1p * y1p;
        double denom = rx2 * y1p2 + ry2 * x1p2;
        double numer = rx2 * ry2 - denom;
        double coef = denom <= 1e-12 ? 0.0 : Math.Sqrt(Math.Max(0.0, numer / denom));
        bool sweep = arc.SweepDirection == SweepDirection.Clockwise;
        if (arc.IsLargeArc == sweep)
            coef = -coef;

        double cxp = coef * rx * y1p / ry;
        double cyp = -coef * ry * x1p / rx;
        double cx = cosPhi * cxp - sinPhi * cyp + (cur.X + end.X) * 0.5;
        double cy = sinPhi * cxp + cosPhi * cyp + (cur.Y + end.Y) * 0.5;

        double ux = (x1p - cxp) / rx;
        double uy = (y1p - cyp) / ry;
        double vx = (-x1p - cxp) / rx;
        double vy = (-y1p - cyp) / ry;
        double theta1 = Math.Atan2(uy, ux);
        double dtheta = Math.Acos(Math.Clamp((ux * vx + uy * vy) / (Math.Sqrt(ux * ux + uy * uy) * Math.Sqrt(vx * vx + vy * vy)), -1.0, 1.0));
        if (!sweep && dtheta > 0)
            dtheta -= 2.0 * Math.PI;
        else if (sweep && dtheta < 0)
            dtheta += 2.0 * Math.PI;

        int segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(dtheta) / (Math.PI * 0.5) - 1e-9));
        double delta = dtheta / segments;
        double alpha = 4.0 / 3.0 * Math.Tan(delta / 4.0);

        double EllipseX(double t) => cx + rx * cosPhi * Math.Cos(t) - ry * sinPhi * Math.Sin(t);
        double EllipseY(double t) => cy + rx * sinPhi * Math.Cos(t) + ry * cosPhi * Math.Sin(t);
        double DerivX(double t) => -rx * cosPhi * Math.Sin(t) - ry * sinPhi * Math.Cos(t);
        double DerivY(double t) => -rx * sinPhi * Math.Sin(t) + ry * cosPhi * Math.Cos(t);

        WpfPoint from = cur;
        for (int i = 0; i < segments; i++)
        {
            double t1 = theta1 + i * delta;
            double t2 = t1 + delta;
            var p1 = new WpfPoint(EllipseX(t1) + alpha * DerivX(t1), EllipseY(t1) + alpha * DerivY(t1));
            var p2 = new WpfPoint(EllipseX(t2) - alpha * DerivX(t2), EllipseY(t2) - alpha * DerivY(t2));
            var p3 = new WpfPoint(EllipseX(t2), EllipseY(t2));
            path.AddBezier(map.MapPoint(from), map.MapPoint(p1), map.MapPoint(p2), map.MapPoint(p3));
            from = p3;
        }
        cur = end;
    }
}

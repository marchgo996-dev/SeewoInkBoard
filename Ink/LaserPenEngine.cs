using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 极速 GPU 教学激光笔渲染引擎：
/// - 单几何体方案（1 个轻量带状笔锋多边形同时绘制主体 + 霓虹光晕，彻底告别 4 重多边形重算与三次贝塞尔卡顿）
/// - 已完成笔画直接冻结在 _laserCommittedLayer，淡出阶段仅修改图层 Opacity（0 CPU 重绘）
/// - 完整支持连续多笔写字不吃字，带起笔轻入锋 + 收笔利落笔锋 + 实时笔尖激光光斑
/// </summary>
public static class LaserPenEngine
{
    public readonly struct LaserPoint
    {
        public readonly double X;
        public readonly double Y;

        public LaserPoint(double x, double y)
        {
            X = x;
            Y = y;
        }
    }

    public sealed class LaserPenTrail
    {
        public List<LaserPoint> Points { get; } = new(96);
        public Color Color { get; init; }
        public double MaxWidth { get; init; }
        public double HaloIntensity { get; init; }
        public double HaloSpread { get; init; }
        public bool IsActive { get; set; }
    }

    /// <summary>
    /// 极速单遍构建带笔锋的激光轮廓（起笔轻入锋 + 主体清晰饱满 + 尾端收尖）
    /// </summary>
    private static (StreamGeometry? BodyGeo, StreamGeometry? CoreGeo) BuildFastLaserGeometries(List<LaserPoint> pts, double baseRadius)
    {
        int n = pts.Count;
        if (n < 2 || baseRadius <= 0.05)
            return (null, null);

        // 1 轮极速邻域平滑（O(N)，无三次贝塞尔点数膨胀）
        var smooth = new Point[n];
        smooth[0] = new Point(pts[0].X, pts[0].Y);
        smooth[n - 1] = new Point(pts[n - 1].X, pts[n - 1].Y);
        for (int i = 1; i < n - 1; i++)
        {
            smooth[i] = new Point(
                pts[i - 1].X * 0.25 + pts[i].X * 0.5 + pts[i + 1].X * 0.25,
                pts[i - 1].Y * 0.25 + pts[i].Y * 0.5 + pts[i + 1].Y * 0.25);
        }

        var cumLen = new double[n];
        for (int i = 1; i < n; i++)
        {
            double dx = smooth[i].X - smooth[i - 1].X;
            double dy = smooth[i].Y - smooth[i - 1].Y;
            cumLen[i] = cumLen[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }

        double totalLen = cumLen[n - 1];
        if (totalLen < 1.0)
            return (null, null);

        double startTaperLen = Math.Min(totalLen * 0.14, Math.Max(6.0, baseRadius * 2.2));
        double endTaperLen = Math.Min(totalLen * 0.28, Math.Max(12.0, baseRadius * 4.8));

        var left = new List<Point>(n);
        var right = new List<Point>(n);

        for (int i = 0; i < n; i++)
        {
            double distStart = cumLen[i];
            double distEnd = totalLen - cumLen[i];

            double factor = 1.0;
            if (startTaperLen > 0.5 && distStart < startTaperLen)
            {
                double u = distStart / startTaperLen;
                factor = Math.Min(factor, 0.35 + 0.65 * (u * (2.0 - u)));
            }
            if (endTaperLen > 0.5 && distEnd < endTaperLen)
            {
                double u = distEnd / endTaperLen;
                double s = u * u * (3.0 - 2.0 * u);
                factor = Math.Min(factor, 0.08 + 0.92 * s);
            }

            double r = Math.Max(0.2, baseRadius * factor);

            Point prev = smooth[Math.Max(0, i - 1)];
            Point next = smooth[Math.Min(n - 1, i + 1)];
            double tx = next.X - prev.X;
            double ty = next.Y - prev.Y;
            double len = Math.Sqrt(tx * tx + ty * ty);
            if (len < 1e-4)
                continue;

            double nx = -ty / len;
            double ny = tx / len;
            Point p = smooth[i];

            left.Add(new Point(p.X + nx * r, p.Y + ny * r));
            right.Add(new Point(p.X - nx * r, p.Y - ny * r));
        }

        if (left.Count < 2)
            return (null, null);

        var poly = new List<Point>(left.Count + right.Count + 2);
        poly.AddRange(left);
        poly.Add(smooth[n - 1]);
        for (int i = right.Count - 1; i >= 0; i--)
            poly.Add(right[i]);

        var bodyGeo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = bodyGeo.Open())
        {
            ctx.BeginFigure(poly[0], isFilled: true, isClosed: true);
            ctx.PolyLineTo(poly, isStroked: false, isSmoothJoin: false);
        }
        bodyGeo.Freeze();

        // 极轻量中心高亮白芯路径（直接复用 smooth 点列）
        var coreGeo = new StreamGeometry();
        using (var ctx = coreGeo.Open())
        {
            ctx.BeginFigure(smooth[0], isFilled: false, isClosed: false);
            ctx.PolyLineTo(smooth, isStroked: true, isSmoothJoin: true);
        }
        coreGeo.Freeze();

        return (bodyGeo, coreGeo);
    }

    /// <summary>
    /// 绘制单条激光笔迹：最多 2 个极速几何体（带笔锋主体 + 外晕描边 + 高亮白芯 + 活动笔尖光斑）
    /// </summary>
    public static void RenderTrail(DrawingContext dc, LaserPenTrail trail)
    {
        var pts = trail.Points;
        if (pts.Count == 0)
            return;

        Color c = trail.Color;
        double intensity = Math.Clamp(trail.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(trail.HaloSpread, 0.5, 4.0);
        double maxR = Math.Max(1.8, trail.MaxWidth * 0.5);

        byte hr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.88, 0, 255);
        byte hg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.88, 0, 255);
        byte hb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.88, 0, 255);

        var (bodyGeo, coreGeo) = BuildFastLaserGeometries(pts, maxR);
        if (bodyGeo != null && coreGeo != null)
        {
            // 1. 外层柔光气晕：用中心线粗描边一步到位，纯 GPU 零额外多边形！
            if (intensity > 0.01)
            {
                var outerBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(62 * intensity, 0, 255), c.R, c.G, c.B));
                outerBrush.Freeze();
                var outerPen = new Pen(outerBrush, maxR * (3.6 + spread * 1.1))
                {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                outerPen.Freeze();
                dc.DrawGeometry(null, outerPen, coreGeo);
            }

            // 2. 带笔锋激光主体 + 贴身霓虹内晕（单次 DrawGeometry 同时画完！）
            var bodyBrush = new SolidColorBrush(Color.FromArgb(238, c.R, c.G, c.B));
            bodyBrush.Freeze();
            Pen? innerHaloPen = null;
            if (intensity > 0.01)
            {
                var innerBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(115 * intensity, 0, 255), c.R, c.G, c.B));
                innerBrush.Freeze();
                innerHaloPen = new Pen(innerBrush, maxR * (0.75 + spread * 0.25))
                {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                innerHaloPen.Freeze();
            }
            dc.DrawGeometry(bodyBrush, innerHaloPen, bodyGeo);

            // 3. 高亮白芯
            var coreBrush = new SolidColorBrush(Color.FromArgb(245, hr, hg, hb));
            coreBrush.Freeze();
            var corePen = new Pen(coreBrush, Math.Clamp(maxR * 0.52, 1.1, 3.2))
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            };
            corePen.Freeze();
            dc.DrawGeometry(null, corePen, coreGeo);
        }
        else
        {
            Point p0 = new(pts[0].X, pts[0].Y);
            var dotBrush = new SolidColorBrush(Color.FromArgb(238, c.R, c.G, c.B));
            dotBrush.Freeze();
            dc.DrawEllipse(dotBrush, null, p0, maxR, maxR);
        }

        // 4. 实时书写笔尖聚光光斑
        if (trail.IsActive)
        {
            Point tip = new(pts[^1].X, pts[^1].Y);
            double tipR = maxR * (2.0 + spread * 0.72);
            var tipBrush = new RadialGradientBrush
            {
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Colors.White, 0.0),
                    new GradientStop(Color.FromArgb(245, hr, hg, hb), 0.26),
                    new GradientStop(Color.FromArgb((byte)Math.Clamp(188 * intensity, 40, 220), c.R, c.G, c.B), 0.56),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0)
                }
            };
            tipBrush.Freeze();
            dc.DrawEllipse(tipBrush, null, tip, tipR, tipR);
        }
    }
}

using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 基于 GitHub SilentTiger/laser-pen 切线张力三次贝塞尔算法改良的教学白板激光笔引擎：
/// 1. 完整支持连续写字/多笔批注：书写与连续落笔期间绝不中途吃字，停笔后先短暂保持再 120Hz VSync 平滑淡出
/// 2. 切线张力三次贝塞尔拟合（tension = 0.3）+ 均匀弧长重采样，写字曲线丝滑无折角
/// 3. 起笔轻入锋 + 收笔自然收尖的激光笔锋带状轮廓（Tapered Ribbon），叠加三层纯 GPU 霓虹光晕、饱和激光主体、高亮白芯与实时笔尖光斑
/// </summary>
public static class LaserPenEngine
{
    private const double Tension = 0.3;

    public readonly struct LaserPoint
    {
        public readonly double X;
        public readonly double Y;
        public readonly double TimeMs;

        public LaserPoint(double x, double y, double timeMs)
        {
            X = x;
            Y = y;
            TimeMs = timeMs;
        }
    }

    public sealed class LaserPenTrail
    {
        public List<LaserPoint> Points { get; } = new(128);
        public Color Color { get; init; }
        public double MaxWidth { get; init; }
        public double HaloIntensity { get; init; }
        public double HaloSpread { get; init; }
        public bool IsActive { get; set; }

        // 缓存已冻结的几何体，抬笔淡出期间零重算，仅纯 GPU 改变透明度！
        public int CachedPointCount { get; set; } = -1;
        public StreamGeometry? CachedOuterGeo { get; set; }
        public StreamGeometry? CachedMidGeo { get; set; }
        public StreamGeometry? CachedBodyGeo { get; set; }
        public StreamGeometry? CachedCoreGeo { get; set; }
    }

    private readonly struct ControlPair
    {
        public readonly Point Cp;
        public readonly Point Cn;

        public ControlPair(Point cp, Point cn)
        {
            Cp = cp;
            Cn = cn;
        }
    }

    private static ControlPair[] CalControlPoints(List<LaserPoint> pts)
    {
        int l = pts.Count;
        var cps = new ControlPair[l];

        for (int i = l - 2; i > 0; i--)
        {
            var pi = pts[i];
            var pp = pts[i + 1];
            var pn = pts[i - 1];

            double rdx = pn.X - pp.X;
            double rdy = pn.Y - pp.Y;
            double rd = Math.Sqrt(rdx * rdx + rdy * rdy);
            if (rd < 1e-4)
            {
                var p = new Point(pi.X, pi.Y);
                cps[i] = new ControlPair(p, p);
                continue;
            }

            double dx = rdx / rd;
            double dy = rdy / rd;
            double dp = Math.Sqrt((pi.X - pp.X) * (pi.X - pp.X) + (pi.Y - pp.Y) * (pi.Y - pp.Y));
            double dn = Math.Sqrt((pi.X - pn.X) * (pi.X - pn.X) + (pi.Y - pn.Y) * (pi.Y - pn.Y));

            var cn = new Point(pi.X - dx * dp * Tension, pi.Y - dy * dp * Tension);
            var cp = new Point(pi.X + dx * dn * Tension, pi.Y + dy * dn * Tension);
            cps[i] = new ControlPair(cp, cn);
        }

        cps[l - 1] = new ControlPair(
            new Point((pts[l - 1].X + pts[l - 2].X) * 0.5, (pts[l - 1].Y + pts[l - 2].Y) * 0.5),
            new Point(pts[l - 1].X, pts[l - 1].Y));
        cps[0] = new ControlPair(
            new Point(pts[0].X, pts[0].Y),
            new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5));

        return cps;
    }

    private static Point EvalCubicBezier(Point p0, Point p1, Point p2, Point p3, double t)
    {
        double mt = 1.0 - t;
        double mt2 = mt * mt;
        double t2 = t * t;
        double a = mt2 * mt;
        double b = 3.0 * mt2 * t;
        double c = 3.0 * mt * t2;
        double d = t2 * t;
        return new Point(
            a * p0.X + b * p1.X + c * p2.X + d * p3.X,
            a * p0.Y + b * p1.Y + c * p2.Y + d * p3.Y);
    }

    private static List<Point> SampleSmoothCurve(List<LaserPoint> pts)
    {
        int n = pts.Count;
        if (n < 3)
        {
            var simple = new List<Point>(n);
            for (int i = 0; i < n; i++)
                simple.Add(new Point(pts[i].X, pts[i].Y));
            return simple;
        }

        var cps = CalControlPoints(pts);

        double approxTotal = 0.0;
        for (int i = 1; i < n; i++)
        {
            double dx = pts[i].X - pts[i - 1].X;
            double dy = pts[i].Y - pts[i - 1].Y;
            approxTotal += Math.Sqrt(dx * dx + dy * dy);
        }

        double step = Math.Clamp(approxTotal / 96.0, 2.5, 6.0);
        var sampled = new List<Point>(Math.Min(256, n * 3));
        sampled.Add(new Point(pts[0].X, pts[0].Y));

        for (int i = 1; i < n; i++)
        {
            Point p0 = new(pts[i - 1].X, pts[i - 1].Y);
            Point p3 = new(pts[i].X, pts[i].Y);
            Point p1 = cps[i - 1].Cn;
            Point p2 = cps[i].Cp;

            double segLen = Math.Sqrt((p3.X - p0.X) * (p3.X - p0.X) + (p3.Y - p0.Y) * (p3.Y - p0.Y));
            int steps = Math.Clamp((int)Math.Ceiling(segLen / step), 2, 8);

            for (int s = 1; s <= steps; s++)
            {
                double t = (double)s / steps;
                Point q = EvalCubicBezier(p0, p1, p2, p3, t);
                Point last = sampled[^1];
                double d2 = (q.X - last.X) * (q.X - last.X) + (q.Y - last.Y) * (q.Y - last.Y);
                if (d2 >= 0.49 || (i == n - 1 && s == steps))
                    sampled.Add(q);
            }
        }

        return sampled;
    }

    /// <summary>
    /// 构建可写字的双向微收锋激光带：起笔轻微入锋 + 主体饱满清晰（方便写字认读）+ 尾端自然收尖笔锋
    /// </summary>
    private static StreamGeometry? BuildLaserNibRibbon(List<Point> centerPts, double[] cumLen, double totalLen, double baseRadius)
    {
        int n = centerPts.Count;
        if (n < 2 || totalLen < 0.8 || baseRadius <= 0.05)
            return null;

        // 起笔短促轻入锋，收笔优雅拉尖（长短随总弧长自适应，短笔画也能清晰成字）
        double startTaperLen = Math.Min(totalLen * 0.14, Math.Max(6.0, baseRadius * 2.2));
        double endTaperLen = Math.Min(totalLen * 0.28, Math.Max(12.0, baseRadius * 4.8));

        var left = new List<Point>(n);
        var right = new List<Point>(n);

        for (int i = 0; i < n; i++)
        {
            double distFromStart = cumLen[i];
            double distFromEnd = totalLen - cumLen[i];

            double factor = 1.0;
            if (startTaperLen > 0.5 && distFromStart < startTaperLen)
            {
                double u = distFromStart / startTaperLen;
                // 起笔从 0.35 -> 1.0，写字起笔清晰有力不发虚
                factor = Math.Min(factor, 0.35 + 0.65 * (u * (2.0 - u)));
            }
            if (endTaperLen > 0.5 && distFromEnd < endTaperLen)
            {
                double u = distFromEnd / endTaperLen;
                // 收笔三次缓出收尖至 0.08，呈现利落激光笔锋
                double smooth = u * u * (3.0 - 2.0 * u);
                factor = Math.Min(factor, 0.08 + 0.92 * smooth);
            }

            double r = Math.Max(0.15, baseRadius * factor);

            Point prev = centerPts[Math.Max(0, i - 1)];
            Point next = centerPts[Math.Min(n - 1, i + 1)];
            double tx = next.X - prev.X;
            double ty = next.Y - prev.Y;
            double len = Math.Sqrt(tx * tx + ty * ty);
            if (len < 1e-4)
                continue;

            double nx = -ty / len;
            double ny = tx / len;
            Point p = centerPts[i];

            left.Add(new Point(p.X + nx * r, p.Y + ny * r));
            right.Add(new Point(p.X - nx * r, p.Y - ny * r));
        }

        if (left.Count < 2)
            return null;

        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(left[0], isFilled: true, isClosed: true);
            for (int i = 1; i < left.Count; i++)
                ctx.LineTo(left[i], isStroked: false, isSmoothJoin: false);

            // 尾部收尖点
            ctx.LineTo(centerPts[^1], isStroked: false, isSmoothJoin: false);

            // 右侧轮廓逆序返回
            for (int i = right.Count - 1; i >= 0; i--)
                ctx.LineTo(right[i], isStroked: false, isSmoothJoin: false);

            // 头部轻圆封帽
            Point startP = centerPts[0];
            Point startNext = centerPts[1];
            double startR = Math.Max(0.15, baseRadius * 0.35);
            double startAngle = Math.Atan2(startNext.Y - startP.Y, startNext.X - startP.X);
            const int capSegs = 4;
            for (int k = 1; k < capSegs; k++)
            {
                double a = startAngle - Math.PI * 0.5 - (Math.PI * k) / capSegs;
                ctx.LineTo(new Point(startP.X + Math.Cos(a) * startR, startP.Y + Math.Sin(a) * startR), isStroked: false, isSmoothJoin: false);
            }
        }

        geo.Freeze();
        return geo;
    }

    private static void EnsureGeometryCache(LaserPenTrail trail)
    {
        var pts = trail.Points;
        if (pts.Count == trail.CachedPointCount)
            return;

        trail.CachedPointCount = pts.Count;
        trail.CachedOuterGeo = null;
        trail.CachedMidGeo = null;
        trail.CachedBodyGeo = null;
        trail.CachedCoreGeo = null;

        if (pts.Count < 2)
            return;

        var sampled = SampleSmoothCurve(pts);
        int m = sampled.Count;
        if (m < 2)
            return;

        var cumLen = new double[m];
        for (int i = 1; i < m; i++)
        {
            double dx = sampled[i].X - sampled[i - 1].X;
            double dy = sampled[i].Y - sampled[i - 1].Y;
            cumLen[i] = cumLen[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }

        double totalLen = cumLen[m - 1];
        if (totalLen < 1.0)
            return;

        double maxR = Math.Max(1.8, trail.MaxWidth * 0.5);
        double spread = Math.Clamp(trail.HaloSpread, 0.5, 4.0);
        double intensity = Math.Clamp(trail.HaloIntensity, 0.0, 1.0);

        if (intensity > 0.01)
        {
            trail.CachedOuterGeo = BuildLaserNibRibbon(sampled, cumLen, totalLen, maxR * (2.0 + spread * 0.72));
            trail.CachedMidGeo = BuildLaserNibRibbon(sampled, cumLen, totalLen, maxR * (1.35 + spread * 0.28));
        }

        trail.CachedBodyGeo = BuildLaserNibRibbon(sampled, cumLen, totalLen, maxR);
        trail.CachedCoreGeo = BuildLaserNibRibbon(sampled, cumLen, totalLen, Math.Max(0.8, maxR * 0.40));
    }

    /// <summary>
    /// 渲染单条可写字激光笔迹（书写时保持完整清晰、带自然笔锋与笔尖光斑，停笔后按 alpha 平滑淡出）
    /// </summary>
    public static void RenderTrail(DrawingContext dc, LaserPenTrail trail, double opacityScale)
    {
        var pts = trail.Points;
        if (pts.Count == 0 || opacityScale <= 0.01)
            return;

        EnsureGeometryCache(trail);

        Color c = trail.Color;
        double intensity = Math.Clamp(trail.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(trail.HaloSpread, 0.5, 4.0);
        double maxR = Math.Max(1.8, trail.MaxWidth * 0.5);

        byte hr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.88, 0, 255);
        byte hg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.88, 0, 255);
        byte hb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.88, 0, 255);

        if (trail.CachedBodyGeo != null)
        {
            if (trail.CachedOuterGeo != null && intensity > 0.01)
            {
                var outerBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(58 * intensity * opacityScale, 0, 255), c.R, c.G, c.B));
                outerBrush.Freeze();
                dc.DrawGeometry(outerBrush, null, trail.CachedOuterGeo);
            }

            if (trail.CachedMidGeo != null && intensity > 0.01)
            {
                var midBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(118 * intensity * opacityScale, 0, 255), c.R, c.G, c.B));
                midBrush.Freeze();
                dc.DrawGeometry(midBrush, null, trail.CachedMidGeo);
            }

            var bodyBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(236 * opacityScale, 0, 255), c.R, c.G, c.B));
            bodyBrush.Freeze();
            dc.DrawGeometry(bodyBrush, null, trail.CachedBodyGeo);

            if (trail.CachedCoreGeo != null)
            {
                var coreBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(248 * opacityScale, 0, 255), hr, hg, hb));
                coreBrush.Freeze();
                dc.DrawGeometry(coreBrush, null, trail.CachedCoreGeo);
            }
        }
        else
        {
            // 单点轻点也显示清晰激光点
            Point p0 = new(pts[0].X, pts[0].Y);
            var dotBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(236 * opacityScale, 0, 255), c.R, c.G, c.B));
            dotBrush.Freeze();
            dc.DrawEllipse(dotBrush, null, p0, maxR, maxR);
        }

        // 实时书写时在笔尖绘制聚光激光头光斑
        if (trail.IsActive)
        {
            Point tip = new(pts[^1].X, pts[^1].Y);
            double tipR = maxR * (2.0 + spread * 0.75);
            var tipBrush = new RadialGradientBrush
            {
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Colors.White, 0.0),
                    new GradientStop(Color.FromArgb(245, hr, hg, hb), 0.26),
                    new GradientStop(Color.FromArgb((byte)Math.Clamp(190 * intensity, 40, 225), c.R, c.G, c.B), 0.56),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0)
                }
            };
            tipBrush.Freeze();
            dc.DrawEllipse(tipBrush, null, tip, tipR, tipR);
        }
    }
}

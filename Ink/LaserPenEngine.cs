using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 移植自 GitHub 开源项目 SilentTiger/laser-pen (MIT License) 的彗星拖尾激光笔引擎。
/// 核心特性：
/// 1. drainPoints 时间窗口实时衰减：书写过程与抬笔后均实时收缩拖尾，形成流畅追随笔尖的彗星光束
/// 2. calControlPoints 切线张力三次贝塞尔拟合（tension = 0.3）+ 均匀弧长重采样，轨迹丝滑无折角
/// 3. 弧长驱动笔锋收尖（尾部 0px 针尖 -> 头部饱满圆帽）+ 多层纯 GPU 霓虹光晕与高亮白芯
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
        public double DelayMs { get; init; }
        public double HaloIntensity { get; init; }
        public double HaloSpread { get; init; }
        public bool IsActive { get; set; }
    }

    private readonly struct ControlPair
    {
        public readonly Point Cp; // 前控制点
        public readonly Point Cn; // 后控制点

        public ControlPair(Point cp, Point cn)
        {
            Cp = cp;
            Cn = cn;
        }
    }

    /// <summary>
    /// 对应 SilentTiger/laser-pen 的 drainPoints：
    /// 按时间窗口移除过期点，并清理连续重复与来回抖动冗余点。
    /// </summary>
    public static void DrainPoints(List<LaserPoint> points, double nowMs, double delayMs)
    {
        if (points.Count == 0)
            return;

        double threshold = nowMs - Math.Max(180.0, delayMs);
        int keepFrom = points.Count;
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i].TimeMs >= threshold)
            {
                keepFrom = i;
                break;
            }
        }

        if (keepFrom >= points.Count)
        {
            points.Clear();
            return;
        }

        if (keepFrom > 0)
            points.RemoveRange(0, keepFrom);

        // 去重相邻相同点
        for (int i = points.Count - 1; i > 0; i--)
        {
            double dx = points[i].X - points[i - 1].X;
            double dy = points[i].Y - points[i - 1].Y;
            if (dx * dx + dy * dy < 0.25)
                points.RemoveAt(i);
        }

        // 清理 A-B-A 原地抖动回折点
        for (int i = points.Count - 1; i > 1; i--)
        {
            double dx = points[i].X - points[i - 2].X;
            double dy = points[i].Y - points[i - 2].Y;
            if (dx * dx + dy * dy < 0.25)
            {
                points.RemoveRange(i - 1, 2);
                i--;
            }
        }
    }

    /// <summary>
    /// 对应 SilentTiger/laser-pen 的 calControlPoints：
    /// 根据前后点切线方向与 tension 计算三次贝塞尔控制点。
    /// </summary>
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

    /// <summary>
    /// 将原始点拟合为三次贝塞尔曲线并重采样为平滑点列与累计弧长
    /// </summary>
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

        // 估算总长度以决定每段细分步数（目标总点数 ~56，兼顾极高流畅度与丝滑曲率）
        double approxTotal = 0.0;
        for (int i = 1; i < n; i++)
        {
            double dx = pts[i].X - pts[i - 1].X;
            double dy = pts[i].Y - pts[i - 1].Y;
            approxTotal += Math.Sqrt(dx * dx + dy * dy);
        }

        double step = Math.Max(approxTotal / 56.0, 2.5);
        var sampled = new List<Point>(72);
        sampled.Add(new Point(pts[0].X, pts[0].Y));

        for (int i = 1; i < n; i++)
        {
            Point p0 = new(pts[i - 1].X, pts[i - 1].Y);
            Point p3 = new(pts[i].X, pts[i].Y);
            Point p1 = cps[i - 1].Cn;
            Point p2 = cps[i].Cp;

            double segLen = Math.Sqrt((p3.X - p0.X) * (p3.X - p0.X) + (p3.Y - p0.Y) * (p3.Y - p0.Y));
            int steps = Math.Clamp((int)Math.Ceiling(segLen / step), 2, 10);

            for (int s = 1; s <= steps; s++)
            {
                double t = (double)s / steps;
                Point q = EvalCubicBezier(p0, p1, p2, p3, t);
                Point last = sampled[^1];
                double d2 = (q.X - last.X) * (q.X - last.X) + (q.Y - last.Y) * (q.Y - last.Y);
                if (d2 >= 0.36 || (i == n - 1 && s == steps))
                    sampled.Add(q);
            }
        }

        return sampled;
    }

    /// <summary>
    /// 根据平滑中心点列构建从尾部针尖 (0) 到头部圆帽 (headRadius) 的闭合彗星带状 StreamGeometry
    /// </summary>
    private static StreamGeometry? BuildTaperedRibbon(List<Point> centerPts, double[] cumLen, double totalLen, double headRadius, double power)
    {
        int n = centerPts.Count;
        if (n < 2 || totalLen < 0.5 || headRadius <= 0.05)
            return null;

        var left = new List<Point>(n);
        var right = new List<Point>(n);

        for (int i = 0; i < n; i++)
        {
            double u = Math.Clamp(cumLen[i] / totalLen, 0.0, 1.0);
            // 尾部针尖平滑过渡到头部饱满半径
            double r = headRadius * Math.Pow(u, power);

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
            // 从最细尾部尖点出发
            ctx.BeginFigure(centerPts[0], isFilled: true, isClosed: true);
            for (int i = 1; i < left.Count; i++)
                ctx.LineTo(left[i], isStroked: false, isSmoothJoin: false);

            // 头部外凸半圆封帽（drawRoundCap）
            Point head = centerPts[^1];
            Point headPrev = centerPts[^2];
            double headAngle = Math.Atan2(head.Y - headPrev.Y, head.X - headPrev.X);
            const int capSegs = 6;
            for (int k = 1; k < capSegs; k++)
            {
                double a = headAngle + Math.PI * 0.5 - (Math.PI * k) / capSegs;
                ctx.LineTo(new Point(head.X + Math.Cos(a) * headRadius, head.Y + Math.Sin(a) * headRadius), isStroked: false, isSmoothJoin: false);
            }

            // 沿右侧返回尾部尖点
            for (int i = right.Count - 1; i >= 1; i--)
                ctx.LineTo(right[i], isStroked: false, isSmoothJoin: false);
        }

        geo.Freeze();
        return geo;
    }

    /// <summary>
    /// 渲染单条彗星拖尾激光笔（尾尖渐细淡出 + 三层纯 GPU 霓虹光束 + 头部激光光斑）
    /// </summary>
    public static void RenderTrail(DrawingContext dc, LaserPenTrail trail, double nowMs)
    {
        var pts = trail.Points;
        if (pts.Count == 0)
            return;

        Color c = trail.Color;
        double intensity = Math.Clamp(trail.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(trail.HaloSpread, 0.5, 4.0);
        double maxR = Math.Max(2.2, trail.MaxWidth * 0.52);

        // 根据最新点寿命平滑淡出（当笔停住不动或抬笔尾段即将消失时无突兀闪断）
        double newestAge = Math.Max(0.0, nowMs - pts[^1].TimeMs);
        double lifeFactor = trail.IsActive
            ? 1.0
            : Math.Clamp(1.0 - newestAge / Math.Max(180.0, trail.DelayMs), 0.0, 1.0);
        if (lifeFactor <= 0.01)
            return;

        byte hr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.88, 0, 255);
        byte hg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.88, 0, 255);
        byte hb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.88, 0, 255);

        if (pts.Count >= 2)
        {
            var sampled = SampleSmoothCurve(pts);
            int m = sampled.Count;
            if (m >= 2)
            {
                var cumLen = new double[m];
                for (int i = 1; i < m; i++)
                {
                    double dx = sampled[i].X - sampled[i - 1].X;
                    double dy = sampled[i].Y - sampled[i - 1].Y;
                    cumLen[i] = cumLen[i - 1] + Math.Sqrt(dx * dx + dy * dy);
                }

                double totalLen = cumLen[m - 1];
                if (totalLen >= 1.5)
                {
                    Point tailP = sampled[0];
                    Point headP = sampled[^1];

                    // 1. 外层柔光霓虹气晕（从尾尖透明到头部明亮的渐细光带）
                    if (intensity > 0.01)
                    {
                        var outerGeo = BuildTaperedRibbon(sampled, cumLen, totalLen, maxR * (2.0 + spread * 0.72) * lifeFactor, power: 1.15);
                        if (outerGeo != null)
                        {
                            byte aOuter = (byte)Math.Clamp(68 * intensity * lifeFactor, 0, 255);
                            var outerBrush = new LinearGradientBrush(
                                Color.FromArgb(0, c.R, c.G, c.B),
                                Color.FromArgb(aOuter, c.R, c.G, c.B),
                                tailP, headP)
                            { MappingMode = BrushMappingMode.Absolute };
                            outerBrush.Freeze();
                            dc.DrawGeometry(outerBrush, null, outerGeo);
                        }

                        var midGeo = BuildTaperedRibbon(sampled, cumLen, totalLen, maxR * (1.35 + spread * 0.28) * lifeFactor, power: 1.05);
                        if (midGeo != null)
                        {
                            byte aMid = (byte)Math.Clamp(135 * intensity * lifeFactor, 0, 255);
                            var midBrush = new LinearGradientBrush(
                                Color.FromArgb((byte)(aMid * 0.08), c.R, c.G, c.B),
                                Color.FromArgb(aMid, c.R, c.G, c.B),
                                tailP, headP)
                            { MappingMode = BrushMappingMode.Absolute };
                            midBrush.Freeze();
                            dc.DrawGeometry(midBrush, null, midGeo);
                        }
                    }

                    // 2. 饱和本色彗星主体（尾尖 0 -> 头部 maxR）
                    var bodyGeo = BuildTaperedRibbon(sampled, cumLen, totalLen, maxR * lifeFactor, power: 0.92);
                    if (bodyGeo != null)
                    {
                        byte aBody = (byte)Math.Clamp(238 * lifeFactor, 0, 255);
                        var bodyBrush = new LinearGradientBrush(
                            Color.FromArgb((byte)(aBody * 0.15), c.R, c.G, c.B),
                            Color.FromArgb(aBody, c.R, c.G, c.B),
                            tailP, headP)
                        { MappingMode = BrushMappingMode.Absolute };
                        bodyBrush.Freeze();
                        dc.DrawGeometry(bodyBrush, null, bodyGeo);
                    }

                    // 3. 高亮激光白芯（更细更锐利）
                    var coreGeo = BuildTaperedRibbon(sampled, cumLen, totalLen, Math.Max(0.9, maxR * 0.42 * lifeFactor), power: 1.0);
                    if (coreGeo != null)
                    {
                        byte aCore = (byte)Math.Clamp(250 * lifeFactor, 0, 255);
                        var coreBrush = new LinearGradientBrush(
                            Color.FromArgb((byte)(aCore * 0.10), hr, hg, hb),
                            Color.FromArgb(aCore, hr, hg, hb),
                            tailP, headP)
                        { MappingMode = BrushMappingMode.Absolute };
                        coreBrush.Freeze();
                        dc.DrawGeometry(coreBrush, null, coreGeo);
                    }
                }
            }
        }

        // 4. 头部激光高亮光斑（紧贴笔尖，书写与拖尾收缩时均保持聚光感）
        Point tip = new(pts[^1].X, pts[^1].Y);
        double tipScale = trail.IsActive ? 1.0 : Math.Pow(lifeFactor, 0.7);
        double tipR = maxR * (2.1 + spread * 0.8) * tipScale;
        if (tipR > 0.6)
        {
            var tipBrush = new RadialGradientBrush
            {
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb((byte)(255 * tipScale), 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb((byte)(245 * tipScale), hr, hg, hb), 0.26),
                    new GradientStop(Color.FromArgb((byte)Math.Clamp(195 * intensity * tipScale, 40, 230), c.R, c.G, c.B), 0.56),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0)
                }
            };
            tipBrush.Freeze();
            dc.DrawEllipse(tipBrush, null, tip, tipR, tipR);
        }
    }
}

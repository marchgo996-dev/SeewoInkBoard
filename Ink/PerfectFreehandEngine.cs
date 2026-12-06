using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 移植自 GitHub 开源项目 steveruizok/perfect-freehand (MIT License) 的压感笔锋轮廓引擎。
/// 核心特性：
/// 1. Streamline 实时流线插值去抖（O(N)，无 Catmull-Rom 过冲与高倍点数膨胀）
/// 2. 速度自适应模拟压感（simulatePressure）+ 起笔前 10 点压感均值防肥头 + 硬件压感直通
/// 3. 锐角折笔检测（dpr &lt; 0 自动圆角转折帽，汉字折/钩/撇/捺无扭结穿插）
/// 4. 起笔与收笔弧长缓动笔锋（taperStart + taperEnd）
/// 5. 基于 minDistance 的轮廓自动抽稀 + 中点二次贝塞尔闭合（超低顶点数、120Hz 丝滑）
/// </summary>
public static class PerfectFreehandEngine
{
    private const double RateOfPressureChange = 0.275;
    private const double FixedPi = Math.PI + 0.0001;
    private const int StartCapSegments = 10;
    private const int EndCapSegments = 14;
    private const int CornerCapSegments = 8;
    private const double EndNoiseThreshold = 2.0;
    private const double MinStreamlineT = 0.15;
    private const double StreamlineTRange = 0.85;
    private const double MinRadius = 0.015;
    private const double DefaultFirstPressure = 0.28;
    private const double DefaultPressure = 0.5;

    public readonly struct FreehandOptions
    {
        public double Size { get; init; }
        public double Thinning { get; init; }
        public double Smoothing { get; init; }
        public double Streamline { get; init; }
        public double CurveGamma { get; init; }
        public bool SimulatePressure { get; init; }
        public double TaperStart { get; init; }
        public double TaperEnd { get; init; }
        public bool CapStart { get; init; }
        public bool CapEnd { get; init; }
        public bool IsComplete { get; init; }
        public double InitialPressureOverride { get; init; }
    }

    public struct StrokePoint
    {
        public double X;
        public double Y;
        public double Pressure;
        public double Vx;
        public double Vy;
        public double Distance;
        public double RunningLength;
    }

    /// <summary>
    /// 将原始采样点流线化为等语义 StrokePoint 序列（对应 perfect-freehand 的 getStrokePoints）
    /// </summary>
    public static List<StrokePoint> GetStrokePoints(
        List<InkSamplePoint> rawPoints,
        int startIndex,
        int count,
        in FreehandOptions options)
    {
        int totalRaw = rawPoints.Count;
        if (totalRaw == 0 || count <= 0 || startIndex >= totalRaw)
            return [];

        int endIndex = Math.Min(totalRaw, startIndex + count);
        int n = endIndex - startIndex;
        if (n <= 0)
            return [];

        double streamline = Math.Clamp(options.Streamline, 0.0, 1.0);
        double t = MinStreamlineT + (1.0 - streamline) * StreamlineTRange;
        double size = Math.Max(0.3, options.Size);

        // 准备输入点缓冲（1 点与 2 点的短笔划特殊处理，防止短点/短撇消失）
        var pts = new List<(double X, double Y, double P)>(n + 4);
        if (n == 1)
        {
            var p0 = rawPoints[startIndex];
            pts.Add((p0.Position.X, p0.Position.Y, p0.Pressure));
            pts.Add((p0.Position.X + 0.5, p0.Position.Y + 0.5, p0.Pressure));
        }
        else if (n == 2)
        {
            var p0 = rawPoints[startIndex];
            var p1 = rawPoints[startIndex + 1];
            pts.Add((p0.Position.X, p0.Position.Y, p0.Pressure));
            for (int k = 1; k <= 4; k++)
            {
                double u = k / 4.0;
                pts.Add((
                    p0.Position.X + (p1.Position.X - p0.Position.X) * u,
                    p0.Position.Y + (p1.Position.Y - p0.Position.Y) * u,
                    p0.Pressure + (p1.Pressure - p0.Pressure) * u));
            }
        }
        else
        {
            for (int i = startIndex; i < endIndex; i++)
            {
                var p = rawPoints[i];
                pts.Add((p.Position.X, p.Position.Y, p.Pressure));
            }
        }

        double firstP = pts[0].P > 0 ? pts[0].P : DefaultFirstPressure;
        var strokePoints = new List<StrokePoint>(pts.Count)
        {
            new()
            {
                X = pts[0].X,
                Y = pts[0].Y,
                Pressure = firstP,
                Vx = 1.0,
                Vy = 1.0,
                Distance = 0.0,
                RunningLength = 0.0
            }
        };

        bool hasReachedMinLen = startIndex > 0; // 分片续接段不跳过开头
        double minLeadLen = Math.Min(size * 0.65, 6.0);
        double runningLength = 0.0;
        StrokePoint prev = strokePoints[0];
        int max = pts.Count - 1;

        for (int i = 1; i <= max; i++)
        {
            double px, py;
            if (options.IsComplete && i == max)
            {
                px = pts[i].X;
                py = pts[i].Y;
            }
            else
            {
                px = prev.X + (pts[i].X - prev.X) * t;
                py = prev.Y + (pts[i].Y - prev.Y) * t;
            }

            double dx = prev.X - px;
            double dy = prev.Y - py;
            double distSq = dx * dx + dy * dy;
            if (distSq < 1e-8)
                continue;

            double distance = Math.Sqrt(distSq);
            runningLength += distance;

            if (i < max && !hasReachedMinLen)
            {
                if (runningLength < minLeadLen)
                    continue;
                hasReachedMinLen = true;
            }

            double invDist = 1.0 / distance;
            prev = new StrokePoint
            {
                X = px,
                Y = py,
                Pressure = pts[i].P > 0 ? pts[i].P : DefaultPressure,
                Vx = dx * invDist,
                Vy = dy * invDist,
                Distance = distance,
                RunningLength = runningLength
            };
            strokePoints.Add(prev);
        }

        if (strokePoints.Count > 1)
        {
            var first = strokePoints[0];
            first.Vx = strokePoints[1].Vx;
            first.Vy = strokePoints[1].Vy;
            strokePoints[0] = first;
        }

        return strokePoints;
    }

    private static double SimulatePressure(double prevPressure, double distance, double size)
    {
        double sp = Math.Min(1.0, distance / Math.Max(size, 1.5));
        double rp = Math.Min(1.0, 1.0 - sp);
        return Math.Min(1.0, prevPressure + (rp - prevPressure) * (sp * RateOfPressureChange));
    }

    private static double GetStrokeRadius(double size, double thinning, double pressure, double curveGamma)
    {
        double raw = Math.Clamp(0.5 - thinning * (0.5 - pressure), 0.02, 1.0);
        double eased = Math.Abs(curveGamma - 1.0) < 0.01 ? raw : Math.Pow(raw, curveGamma);
        return size * eased;
    }

    private static double ComputeInitialPressure(List<StrokePoint> points, bool shouldSimulate, double size)
    {
        int count = Math.Min(10, points.Count);
        double acc = points[0].Pressure;
        for (int i = 0; i < count; i++)
        {
            double p = points[i].Pressure;
            if (shouldSimulate)
                p = SimulatePressure(acc, points[i].Distance, size);
            acc = (acc + p) * 0.5;
        }
        return acc;
    }

    private static Point RotAround(double ax, double ay, double cx, double cy, double radians)
    {
        double s = Math.Sin(radians);
        double c = Math.Cos(radians);
        double px = ax - cx;
        double py = ay - cy;
        return new Point(px * c - py * s + cx, px * s + py * c + cy);
    }

    /// <summary>
    /// 计算闭合笔锋轮廓多边形点集（对应 perfect-freehand 的 getStrokeOutlinePoints）
    /// </summary>
    public static List<Point> GetStrokeOutlinePoints(
        List<StrokePoint> points,
        in FreehandOptions options,
        List<double>? outRadii = null)
    {
        int n = points.Count;
        double size = Math.Max(0.3, options.Size);
        if (n == 0 || size <= 0)
            return [];

        double totalLength = points[n - 1].RunningLength;
        double taperStart = options.TaperStart;
        double taperEnd = options.TaperEnd;
        double minDist = Math.Clamp(size * options.Smoothing, 0.4, 3.5);
        double minDistSq = minDist * minDist;

        var leftPts = new List<Point>(n + 16);
        var rightPts = new List<Point>(n + 16);

        double prevPressure = options.InitialPressureOverride > 0
            ? options.InitialPressureOverride
            : ComputeInitialPressure(points, options.SimulatePressure, size);

        double radius = GetStrokeRadius(size, options.Thinning, points[n - 1].Pressure, options.CurveGamma);
        double firstRadius = -1.0;

        double prevVx = points[0].Vx;
        double prevVy = points[0].Vy;

        Point prevLeft = new(points[0].X, points[0].Y);
        Point prevRight = prevLeft;
        bool isPrevSharpCorner = false;

        for (int i = 0; i < n; i++)
        {
            var sp = points[i];
            double pressure = sp.Pressure;
            bool isLast = i == n - 1;

            if (!isLast && totalLength > EndNoiseThreshold * 3.0 && (totalLength - sp.RunningLength) < EndNoiseThreshold)
            {
                outRadii?.Add(radius);
                continue;
            }

            if (Math.Abs(options.Thinning) > 1e-4)
            {
                if (options.SimulatePressure)
                    pressure = SimulatePressure(prevPressure, sp.Distance, size);
                radius = GetStrokeRadius(size, options.Thinning, pressure, options.CurveGamma);
            }
            else
            {
                radius = size * 0.5;
            }

            if (firstRadius < 0)
                firstRadius = radius;

            // 起笔笔锋（easeOutQuad: t * (2 - t)）
            double taperStartStrength = 1.0;
            if (taperStart > 0.0 && sp.RunningLength < taperStart)
            {
                double u = Math.Clamp(sp.RunningLength / taperStart, 0.0, 1.0);
                taperStartStrength = u * (2.0 - u);
            }

            // 收笔笔锋（easeOutCubic: --t * t * t + 1）
            double taperEndStrength = 1.0;
            if (taperEnd > 0.0 && (totalLength - sp.RunningLength) < taperEnd)
            {
                double u = Math.Clamp((totalLength - sp.RunningLength) / taperEnd, 0.0, 1.0);
                double tm = u - 1.0;
                taperEndStrength = tm * tm * tm + 1.0;
            }

            double minFloor = Math.Min(MinRadius, Math.Max(0.01, size * 0.02));
            radius = Math.Max(minFloor, radius * Math.Min(taperStartStrength, taperEndStrength));
            outRadii?.Add(radius);

            double nextVx = !isLast ? points[i + 1].Vx : sp.Vx;
            double nextVy = !isLast ? points[i + 1].Vy : sp.Vy;
            double nextDpr = !isLast ? (sp.Vx * nextVx + sp.Vy * nextVy) : 1.0;
            double prevDpr = sp.Vx * prevVx + sp.Vy * prevVy;

            bool isPointSharpCorner = prevDpr < 0.0 && !isPrevSharpCorner;
            bool isNextSharpCorner = nextDpr < 0.0;

            if (isPointSharpCorner || isNextSharpCorner)
            {
                // 锐角折笔：在拐点插入平滑圆弧，避免汉字折钩处轮廓自交穿插
                double ox = prevVy * radius;
                double oy = -prevVx * radius;
                double step = 1.0 / CornerCapSegments;
                Point tempL = prevLeft;
                Point tempR = prevRight;
                for (int k = 0; k <= CornerCapSegments; k++)
                {
                    double frac = k * step;
                    tempL = RotAround(sp.X - ox, sp.Y - oy, sp.X, sp.Y, FixedPi * frac);
                    leftPts.Add(tempL);
                    tempR = RotAround(sp.X + ox, sp.Y + oy, sp.X, sp.Y, -FixedPi * frac);
                    rightPts.Add(tempR);
                }

                prevLeft = tempL;
                prevRight = tempR;
                if (isNextSharpCorner)
                    isPrevSharpCorner = true;
                prevPressure = pressure;
                prevVx = sp.Vx;
                prevVy = sp.Vy;
                continue;
            }

            isPrevSharpCorner = false;

            if (isLast)
            {
                double ox = sp.Vy * radius;
                double oy = -sp.Vx * radius;
                leftPts.Add(new Point(sp.X - ox, sp.Y - oy));
                rightPts.Add(new Point(sp.X + ox, sp.Y + oy));
                continue;
            }

            // 常规点：按相邻方向点积混合切线法向，再做 minDistance 轮廓抽稀
            double mixVx = nextVx + (sp.Vx - nextVx) * nextDpr;
            double mixVy = nextVy + (sp.Vy - nextVy) * nextDpr;
            double offX = mixVy * radius;
            double offY = -mixVx * radius;

            var tl = new Point(sp.X - offX, sp.Y - offY);
            double dlx = tl.X - prevLeft.X;
            double dly = tl.Y - prevLeft.Y;
            if (i <= 1 || (dlx * dlx + dly * dly) > minDistSq)
            {
                leftPts.Add(tl);
                prevLeft = tl;
            }

            var tr = new Point(sp.X + offX, sp.Y + offY);
            double drx = tr.X - prevRight.X;
            double dry = tr.Y - prevRight.Y;
            if (i <= 1 || (drx * drx + dry * dry) > minDistSq)
            {
                rightPts.Add(tr);
                prevRight = tr;
            }

            prevPressure = pressure;
            prevVx = sp.Vx;
            prevVy = sp.Vy;
        }

        Point firstPoint = new(points[0].X, points[0].Y);
        Point lastPoint = n > 1
            ? new(points[n - 1].X, points[n - 1].Y)
            : new(points[0].X + 1.0, points[0].Y + 1.0);

        if (n == 1 || leftPts.Count == 0 || rightPts.Count == 0)
        {
            double dotR = Math.Max(firstRadius > 0 ? firstRadius : radius, 0.6);
            var dotPts = new List<Point>(StartCapSegments);
            for (int k = 0; k < StartCapSegments; k++)
            {
                double a = FixedPi * 2.0 * k / StartCapSegments;
                dotPts.Add(new Point(firstPoint.X + Math.Cos(a) * dotR, firstPoint.Y + Math.Sin(a) * dotR));
            }
            return dotPts;
        }

        var result = new List<Point>(leftPts.Count + rightPts.Count + StartCapSegments + EndCapSegments + 4);
        result.AddRange(leftPts);

        // 尾部封帽或收尖笔锋
        double endDirX = -points[n - 1].Vy;
        double endDirY = points[n - 1].Vx;
        if (taperEnd > 0.0)
        {
            result.Add(lastPoint);
        }
        else if (options.CapEnd)
        {
            double sx = lastPoint.X + endDirX * radius;
            double sy = lastPoint.Y + endDirY * radius;
            for (int k = 1; k < EndCapSegments; k++)
            {
                double frac = (double)k / EndCapSegments;
                result.Add(RotAround(sx, sy, lastPoint.X, lastPoint.Y, FixedPi * 3.0 * frac));
            }
        }
        else
        {
            result.Add(new Point(lastPoint.X + endDirX * radius, lastPoint.Y + endDirY * radius));
            result.Add(new Point(lastPoint.X - endDirX * radius, lastPoint.Y - endDirY * radius));
        }

        // 右侧轮廓逆序闭合
        for (int i = rightPts.Count - 1; i >= 0; i--)
            result.Add(rightPts[i]);

        // 头部封帽或起笔笔锋
        if (taperStart > 0.0)
        {
            result.Add(firstPoint);
        }
        else if (options.CapStart)
        {
            Point r0 = rightPts[0];
            for (int k = 1; k <= StartCapSegments; k++)
            {
                double frac = (double)k / StartCapSegments;
                result.Add(RotAround(r0.X, r0.Y, firstPoint.X, firstPoint.Y, FixedPi * frac));
            }
        }
        else
        {
            result.Add(rightPts[0]);
            result.Add(leftPts[0]);
        }

        return result;
    }

    /// <summary>
    /// 使用 perfect-freehand 官方推荐的中点二次贝塞尔闭合路径生成 Frozen StreamGeometry
    /// </summary>
    public static StreamGeometry BuildStreamGeometry(List<Point> outline)
    {
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        int count = outline.Count;
        if (count < 3)
        {
            geo.Freeze();
            return geo;
        }

        using (var ctx = geo.Open())
        {
            Point p0 = outline[0];
            Point p1 = outline[1];
            Point mid0 = new((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5);
            ctx.BeginFigure(mid0, isFilled: true, isClosed: true);

            for (int i = 1; i < count; i++)
            {
                Point curr = outline[i];
                Point next = outline[(i + 1) % count];
                Point mid = new((curr.X + next.X) * 0.5, (curr.Y + next.Y) * 0.5);
                ctx.QuadraticBezierTo(curr, mid, isStroked: false, isSmoothJoin: false);
            }

            // 闭合回首段中点
            ctx.QuadraticBezierTo(p0, mid0, isStroked: false, isSmoothJoin: false);
        }

        geo.Freeze();
        return geo;
    }
}

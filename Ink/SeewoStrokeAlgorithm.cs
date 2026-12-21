using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 完整移植并扩展自 seewo-ink-test.html 的希沃笔迹算法引擎：
/// 1. 速度模拟压感（结合真实压感笔）+ 可调最小采样间距去抖
/// 2. 可调多轮拉普拉斯去抖（DebouncePasses）+ 向心 Catmull-Rom 样条曲线拟合（Barry & Goldman 递推）
/// 3. 3 轮半径邻域平滑 + 宽窗口切线 + 2 轮左右轮廓平滑 + 外凸半圆封帽 + 闭合中点二次贝塞尔曲线（C1 连续）
/// 4. 基于弧长的 Smoothstep 收笔笔锋（高灵敏度，速度自适应）
/// 5. 精准矢量切分擦除（VectorSplit）与整笔擦除（WholeStroke）
/// 6. 12 种教学几何图形 + 画完停顿自动图形识别（Draw & Hold）
/// </summary>
public static class SeewoStrokeAlgorithm
{
    private const double InterpolationStep = 2.4;

    #region 1. 采样与速度压感

    private static double ComputeRadius(double velocity, double hardwarePressure, double baseSize, PenStyle style, BrushCurveConfig cfg)
    {
        double baseR = baseSize * 0.5;
        double floorR = Math.Min(0.15, Math.Max(0.02, baseR * 0.18));
        if (style == PenStyle.Highlighter)
            return Math.Max(baseSize * 1.4, 10.0);
        if (style == PenStyle.Ballpoint)
            return Math.Max(floorR, baseR);
        // 流光灵动（钢笔模式）：最粗处严格锁死为 baseR，行笔主体微幅稳重变化，不发飘、不忽粗忽细
        if (style == PenStyle.SeewoCalligraphy && cfg.StrokeEngine == CalligraphyStrokeEngine.LaserFluid)
        {
            double lfMinR = Math.Max(floorR, baseR * 0.88);
            double lfMaxR = Math.Max(lfMinR + 0.02, baseR);
            if (Math.Abs(hardwarePressure - 0.5) > 0.02 && hardwarePressure > 0)
            {
                double p = Math.Clamp(hardwarePressure, 0.05, 1.0);
                return lfMinR + (lfMaxR - lfMinR) * Math.Pow(p, cfg.CurveGamma);
            }
            if (!cfg.EnableVelocityPressure)
                return Math.Max(floorR, baseR);

            double lfVNorm = Math.Clamp(velocity * cfg.VelocitySensitivity, 0.0, 2.8) / 2.8;
            return lfMinR + (lfMaxR - lfMinR) * Math.Pow(1.0 - lfVNorm, cfg.CurveGamma);
        }
        // SeewoCalligraphy 与 Laser 支持速度/压感调制，实现自然粗细变化与笔锋收尖
        // 细笔（<3px）适当增强粗细反差，让极细笔触依然能看出清晰笔锋变化
        double effectiveMaxRatio = baseSize < 3.0 ? Math.Max(cfg.MaxWidthRatio, 1.38) : cfg.MaxWidthRatio;
        double effectiveMinRatio = baseSize < 3.0 ? Math.Min(cfg.MinWidthRatio, 0.34) : cfg.MinWidthRatio;

        if (Math.Abs(hardwarePressure - 0.5) > 0.02 && hardwarePressure > 0)
        {
            double p = Math.Clamp(hardwarePressure, 0.05, 1.0);
            double ratio = effectiveMinRatio + (effectiveMaxRatio - effectiveMinRatio) * Math.Pow(p, cfg.CurveGamma);
            return Math.Max(floorR, baseR * ratio);
        }

        if (!cfg.EnableVelocityPressure)
            return Math.Max(floorR, baseR);

        double minR = Math.Max(floorR, baseR * effectiveMinRatio);
        double maxR = Math.Max(minR + 0.02, baseR * effectiveMaxRatio);
        double vNorm = Math.Clamp(velocity * cfg.VelocitySensitivity, 0.0, 2.8) / 2.8;
        return minR + (maxR - minR) * Math.Pow(1.0 - vNorm, cfg.CurveGamma);
    }

    public static bool TryAppendPoint(
        InkStrokeData stroke,
        Point position,
        double timestampMs,
        double hardwarePressure)
    {
        var raw = stroke.RawPoints;
        var cfg = stroke.CurveConfig;

        if (raw.Count == 0)
        {
            stroke.FilteredVelocity = 0.25;
            bool isLaserFluidPen = stroke.PenStyle == PenStyle.SeewoCalligraphy && cfg.StrokeEngine == CalligraphyStrokeEngine.LaserFluid;
            double r0 = isLaserFluidPen
                ? Math.Max(0.02, stroke.BaseThickness * 0.5)
                : ComputeRadius(stroke.FilteredVelocity, hardwarePressure, stroke.BaseThickness, stroke.PenStyle, cfg);
            raw.Add(new InkSamplePoint(position, timestampMs, hardwarePressure, r0));
            return true;
        }

        var prev = raw[^1];
        double dx = position.X - prev.Position.X;
        double dy = position.Y - prev.Position.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        // 可调稳定性 (0 ~ 100%) 连续影响采样最小间距；同时按笔粗等比缩放，高缩放/细笔下不丢细节
        double stab = Math.Clamp(cfg.StabilityPercent, 0.0, 100.0) / 100.0;
        double baseMinDist = Math.Clamp(cfg.MinSampleDistance * (0.45 + stab * 0.55), 0.8, 5.5);
        double minDist = Math.Min(baseMinDist, Math.Max(0.12, stroke.BaseThickness * 0.25));
        if (dist < minDist)
            return false;

        double dt = Math.Max(timestampMs - prev.TimestampMs, 1.0);
        double v = dist / dt;
        double velAlpha = 0.34 - stab * 0.24; // 0%: 0.34(高灵敏) -> 100%: 0.10(高稳定)
        stroke.FilteredVelocity = stroke.FilteredVelocity * (1.0 - velAlpha) + v * velAlpha;

        double targetR = ComputeRadius(stroke.FilteredVelocity, hardwarePressure, stroke.BaseThickness, stroke.PenStyle, cfg);
        double radAlpha = 0.28 - stab * 0.16; // 降低半径抖动权重，行笔粗细更干净稳定
        double smoothR = prev.Radius * (1.0 - radAlpha) + targetR * radAlpha;

        raw.Add(new InkSamplePoint(position, timestampMs, hardwarePressure, smoothR));
        return true;
    }

    #endregion

    #region 2. 拉普拉斯去抖 + 向心 Catmull-Rom 拟合

    private static double ComputeTurnDeg(Point prev, Point curr, Point next)
    {
        double ax = curr.X - prev.X;
        double ay = curr.Y - prev.Y;
        double bx = next.X - curr.X;
        double by = next.Y - curr.Y;
        double al = Math.Sqrt(ax * ax + ay * ay);
        double bl = Math.Sqrt(bx * bx + by * by);
        if (al < 0.05 || bl < 0.05)
            return 0.0;
        double dot = Math.Clamp((ax * bx + ay * by) / (al * bl), -1.0, 1.0);
        return Math.Acos(dot) * 180.0 / Math.PI;
    }

    private static List<InkSamplePoint> SanitizeEndpointNoise(List<InkSamplePoint> raw, double baseThickness)
    {
        if (raw.Count < 4)
            return raw;

        double maxHookLen = Math.Clamp(baseThickness * 0.9, 0.5, 6.0);
        int start = 0;
        int end = raw.Count - 1;

        // 过滤落笔瞬间的微折返毛刺
        if (end - start >= 3)
        {
            double l0 = Distance(raw[start].Position, raw[start + 1].Position);
            if (l0 < maxHookLen)
            {
                double ax = raw[start + 1].Position.X - raw[start].Position.X;
                double ay = raw[start + 1].Position.Y - raw[start].Position.Y;
                double bx = raw[start + 2].Position.X - raw[start + 1].Position.X;
                double by = raw[start + 2].Position.Y - raw[start + 1].Position.Y;
                double bl = Math.Sqrt(bx * bx + by * by);
                if (l0 > 1e-4 && bl > 1e-4 && (ax * bx + ay * by) / (l0 * bl) < -0.25)
                    start++;
            }
        }

        // 过滤抬笔瞬间的微折返毛刺
        if (end - start >= 3)
        {
            double lLast = Distance(raw[end - 1].Position, raw[end].Position);
            if (lLast < maxHookLen)
            {
                double ax = raw[end - 1].Position.X - raw[end - 2].Position.X;
                double ay = raw[end - 1].Position.Y - raw[end - 2].Position.Y;
                double bx = raw[end].Position.X - raw[end - 1].Position.X;
                double by = raw[end].Position.Y - raw[end - 1].Position.Y;
                double al = Math.Sqrt(ax * ax + ay * ay);
                if (al > 1e-4 && lLast > 1e-4 && (ax * bx + ay * by) / (al * lLast) < -0.25)
                    end--;
            }
        }

        if (start == 0 && end == raw.Count - 1)
            return raw;

        return raw.GetRange(start, end - start + 1);
    }

    private static List<InkSamplePoint> SmoothPolyline(List<InkSamplePoint> pts, double continuousPasses)
    {
        if (pts.Count < 3 || continuousPasses <= 0.001)
            return new List<InkSamplePoint>(pts);

        var cur = new List<InkSamplePoint>(pts);
        int n = cur.Count;
        int fullPasses = (int)Math.Floor(continuousPasses);
        double frac = Math.Clamp(continuousPasses - fullPasses, 0.0, 1.0);

        for (int pass = 0; pass < fullPasses; pass++)
        {
            var next = new List<InkSamplePoint>(cur);
            for (int i = 1; i < n - 1; i++)
            {
                double turnDeg = ComputeTurnDeg(cur[i - 1].Position, cur[i].Position, cur[i + 1].Position);
                // >=52° 真急折 100% 锁定到手指折前最远顶点，零回缩
                double cornerFactor = 1.0 - Math.Clamp((turnDeg - 28.0) / 24.0, 0.0, 1.0);
                double lx = cur[i - 1].Position.X * 0.25 + cur[i].Position.X * 0.5 + cur[i + 1].Position.X * 0.25;
                double ly = cur[i - 1].Position.Y * 0.25 + cur[i].Position.Y * 0.5 + cur[i + 1].Position.Y * 0.25;
                double x = cur[i].Position.X + (lx - cur[i].Position.X) * cornerFactor;
                double y = cur[i].Position.Y + (ly - cur[i].Position.Y) * cornerFactor;
                double r = cur[i - 1].Radius * 0.25 + cur[i].Radius * 0.5 + cur[i + 1].Radius * 0.25;
                next[i] = cur[i] with { Position = new Point(x, y), Radius = r };
            }
            cur = next;
        }

        if (frac > 0.001)
        {
            var next = new List<InkSamplePoint>(cur);
            for (int i = 1; i < n - 1; i++)
            {
                double turnDeg = ComputeTurnDeg(cur[i - 1].Position, cur[i].Position, cur[i + 1].Position);
                double posFrac = frac * (1.0 - Math.Clamp((turnDeg - 28.0) / 24.0, 0.0, 1.0));
                double lx = cur[i - 1].Position.X * 0.25 + cur[i].Position.X * 0.5 + cur[i + 1].Position.X * 0.25;
                double ly = cur[i - 1].Position.Y * 0.25 + cur[i].Position.Y * 0.5 + cur[i + 1].Position.Y * 0.25;
                double lr = cur[i - 1].Radius * 0.25 + cur[i].Radius * 0.5 + cur[i + 1].Radius * 0.25;
                double x = cur[i].Position.X + (lx - cur[i].Position.X) * posFrac;
                double y = cur[i].Position.Y + (ly - cur[i].Position.Y) * posFrac;
                double r = cur[i].Radius + (lr - cur[i].Radius) * frac;
                next[i] = cur[i] with { Position = new Point(x, y), Radius = r };
            }
            cur = next;
        }

        return cur;
    }

    private static List<Point> SmoothPointsOnly(List<Point> pts, int passes)
    {
        if (pts.Count < 3 || passes <= 0)
            return new List<Point>(pts);

        var cur = new List<Point>(pts);
        int n = cur.Count;
        for (int pass = 0; pass < passes; pass++)
        {
            var next = new List<Point>(cur);
            for (int i = 1; i < n - 1; i++)
            {
                double turnDeg = ComputeTurnDeg(cur[i - 1], cur[i], cur[i + 1]);
                double cornerFactor = 1.0 - Math.Clamp((turnDeg - 35.0) / 45.0, 0.0, 1.0);
                double lx = cur[i - 1].X * 0.25 + cur[i].X * 0.5 + cur[i + 1].X * 0.25;
                double ly = cur[i - 1].Y * 0.25 + cur[i].Y * 0.5 + cur[i + 1].Y * 0.25;
                next[i] = new Point(
                    cur[i].X + (lx - cur[i].X) * cornerFactor,
                    cur[i].Y + (ly - cur[i].Y) * cornerFactor);
            }
            cur = next;
        }

        return cur;
    }

    private static List<InkSamplePoint> CatmullRomFit(List<InkSamplePoint> rawPts, double continuousDebouncePasses, double baseThickness = 6.5, double? interpStepOverride = null)
    {
        int n = rawPts.Count;
        if (n == 0) return new List<InkSamplePoint>();
        if (n == 1) return new List<InkSamplePoint> { rawPts[0] };

        var srcPts = SmoothPolyline(rawPts, continuousDebouncePasses);
        var result = new List<InkSamplePoint>(n * 4);
        const double alpha = 0.5;
        double interpStep = interpStepOverride ?? Math.Clamp(baseThickness * 0.35, 0.25, InterpolationStep);
        double minEmitDist = interpStepOverride.HasValue ? interpStep * 0.45 : Math.Clamp(baseThickness * 0.16, 0.08, 1.15);

        static double Tj(double ti, Point p0, Point p1)
        {
            double d = Distance(p0, p1);
            return ti + Math.Pow(Math.Max(d, 0.001), alpha);
        }

        for (int i = 0; i < n - 1; i++)
        {
            var p0 = i == 0 ? srcPts[0] : srcPts[i - 1];
            var p1 = srcPts[i];
            var p2 = srcPts[i + 1];
            var p3 = i + 2 < n ? srcPts[i + 2] : srcPts[n - 1];

            double segDist = Distance(p1.Position, p2.Position);
            int steps = Math.Clamp((int)Math.Ceiling(segDist / interpStep), 2, 24);

            double t0 = 0;
            double t1 = Tj(t0, p0.Position, p1.Position);
            double t2 = Tj(t1, p1.Position, p2.Position);
            double t3 = Tj(t2, p2.Position, p3.Position);

            // 急折（>=52°）直接贴合手指折前最远顶点，不切内角
            double c1 = i > 0 ? Math.Clamp((ComputeTurnDeg(p0.Position, p1.Position, p2.Position) - 38.0) / 14.0, 0.0, 1.0) : 0.0;
            double c2 = i + 2 < n ? Math.Clamp((ComputeTurnDeg(p1.Position, p2.Position, p3.Position) - 38.0) / 14.0, 0.0, 1.0) : 0.0;

            for (int s = 0; s < steps; s++)
            {
                double u = (double)s / steps;
                double t = t1 + (t2 - t1) * u;

                // Barry & Goldman 递推求值
                double A1x = (t1 - t) / (t1 - t0) * p0.Position.X + (t - t0) / (t1 - t0) * p1.Position.X;
                double A1y = (t1 - t) / (t1 - t0) * p0.Position.Y + (t - t0) / (t1 - t0) * p1.Position.Y;
                double A2x = (t2 - t) / (t2 - t1) * p1.Position.X + (t - t1) / (t2 - t1) * p2.Position.X;
                double A2y = (t2 - t) / (t2 - t1) * p1.Position.Y + (t - t1) / (t2 - t1) * p2.Position.Y;
                double A3x = (t3 - t) / (t3 - t2) * p2.Position.X + (t - t2) / (t3 - t2) * p3.Position.X;
                double A3y = (t3 - t) / (t3 - t2) * p2.Position.Y + (t - t2) / (t3 - t2) * p3.Position.Y;

                double B1x = (t2 - t) / (t2 - t0) * A1x + (t - t0) / (t2 - t0) * A2x;
                double B1y = (t2 - t) / (t2 - t0) * A1y + (t - t0) / (t2 - t0) * A2y;
                double B2x = (t3 - t) / (t3 - t1) * A2x + (t - t1) / (t3 - t1) * A3x;
                double B2y = (t3 - t) / (t3 - t1) * A2y + (t - t1) / (t3 - t1) * A3y;

                double Cx = (t2 - t) / (t2 - t1) * B1x + (t - t1) / (t2 - t1) * B2x;
                double Cy = (t2 - t) / (t2 - t1) * B1y + (t - t1) / (t2 - t1) * B2y;
                double cornerBlend = c1 * (1.0 - u) + c2 * u;
                if (cornerBlend > 0.001)
                {
                    double lx = p1.Position.X + (p2.Position.X - p1.Position.X) * u;
                    double ly = p1.Position.Y + (p2.Position.Y - p1.Position.Y) * u;
                    Cx += (lx - Cx) * cornerBlend;
                    Cy += (ly - Cy) * cornerBlend;
                }
                double r = p1.Radius + (p2.Radius - p1.Radius) * u;
                double ts = p1.TimestampMs + (p2.TimestampMs - p1.TimestampMs) * u;

                var pt = new Point(Cx, Cy);
                if (result.Count == 0 || Distance(pt, result[^1].Position) >= minEmitDist)
                {
                    result.Add(new InkSamplePoint(pt, ts, p1.Pressure, r));
                }
            }
        }

        result.Add(srcPts[^1]);
        return result;
    }

    #endregion

    #region 3. 弧长 Smoothstep 收笔笔锋 & 闭合中点二次贝塞尔轮廓

    /// <summary>
    /// 检测并裁除收笔处因连笔/回勾产生的短急折尾段，避免轮廓内折产生凹陷缺口，直接利落收为平头。
    /// </summary>
    private static List<InkSamplePoint> TrimTailHookIfConcave(
        List<InkSamplePoint> fitted,
        double baseThickness,
        out bool trimmedHook)
    {
        trimmedHook = false;
        int n = fitted.Count;
        double minTotalLen = Math.Max(baseThickness * 2.4, 8.0);
        if (n < 6)
            return fitted;

        var cumLen = new double[n];
        for (int i = 1; i < n; i++)
            cumLen[i] = cumLen[i - 1] + Distance(fitted[i - 1].Position, fitted[i].Position);

        double totalLen = cumLen[n - 1];
        if (totalLen < minTotalLen)
            return fitted;

        double maxHookLen = Math.Min(totalLen * 0.24, Math.Max(baseThickness * 1.45, 5.0));
        double bodyLookback = Math.Max(baseThickness * 1.2, 4.0);
        Point endPos = fitted[n - 1].Position;

        int cutIdx = -1;
        for (int i = n - 2; i >= 2 && totalLen - cumLen[i] <= maxHookLen; i--)
        {
            int anchor = i - 1;
            while (anchor > 0 && cumLen[i] - cumLen[anchor] < bodyLookback)
                anchor--;

            Vector vBody = fitted[i].Position - fitted[anchor].Position;
            Vector vTail = endPos - fitted[i].Position;
            if (vBody.Length <= 1e-3 || vTail.Length <= 1e-3)
                continue;

            vBody.Normalize();
            vTail.Normalize();
            double dot = Math.Clamp(Vector.Multiply(vBody, vTail), -1.0, 1.0);
            double turnDeg = Math.Acos(dot) * 180.0 / Math.PI;
            if (turnDeg >= 68.0)
                cutIdx = i; // 继续向前找同一窗口内最早的急折点
        }

        if (cutIdx >= 2)
        {
            trimmedHook = true;
            return fitted.GetRange(0, cutIdx + 1);
        }

        return fitted;
    }

    private enum ShortStrokeKind
    {
        None,
        Dot,
        ShortHorizontal,
        ShortVertical
    }

    /// <summary>
    /// 识别点画、短横、短竖，使其按各自书写规律独立塑形与收笔。
    /// </summary>
    private static ShortStrokeKind ClassifyShortStroke(List<InkSamplePoint> fitted, double baseThickness)
    {
        int n = fitted.Count;
        if (n < 2)
            return ShortStrokeKind.None;

        double totalLen = 0.0;
        for (int i = 1; i < n; i++)
            totalLen += Distance(fitted[i - 1].Position, fitted[i].Position);

        Vector chord = fitted[^1].Position - fitted[0].Position;
        double chordLen = chord.Length;
        if (chordLen < 0.35)
            return ShortStrokeKind.Dot;

        double straightness = chordLen / Math.Max(totalLen, 1e-4);
        double absAngleDeg = Math.Abs(Math.Atan2(chord.Y, chord.X) * 180.0 / Math.PI);
        bool isHorizontal = absAngleDeg <= 22.0 || absAngleDeg >= 158.0;
        bool isVertical = Math.Abs(absAngleDeg - 90.0) <= 20.0;

        if (!isHorizontal && !isVertical && totalLen <= Math.Max(baseThickness * 2.8, 12.0) && straightness >= 0.68)
            return ShortStrokeKind.Dot;
        if (isHorizontal && totalLen <= Math.Max(baseThickness * 5.0, 22.0) && straightness >= 0.82)
            return ShortStrokeKind.ShortHorizontal;
        if (isVertical && totalLen <= Math.Max(baseThickness * 4.6, 20.0) && straightness >= 0.82)
            return ShortStrokeKind.ShortVertical;

        return ShortStrokeKind.None;
    }

    private static List<InkSamplePoint> ApplyTailTaper(List<InkSamplePoint> fitted, InkStrokeData stroke, bool forceBlunt, ShortStrokeKind shortKind = ShortStrokeKind.None)
    {
        int n = fitted.Count;
        var cfg = stroke.CurveConfig;
        double baseThickness = stroke.BaseThickness;

        if (forceBlunt || shortKind == ShortStrokeKind.Dot || n < 3)
        {
            stroke.SmoothedTailTaper = 0.0;
            return fitted;
        }

        var cumLen = new double[n];
        cumLen[0] = 0;
        for (int i = 1; i < n; i++)
            cumLen[i] = cumLen[i - 1] + Distance(fitted[i - 1].Position, fitted[i].Position);

        double totalLen = cumLen[n - 1];
        double minTotalLen = Math.Min(8.0, Math.Max(1.6, baseThickness * 2.0));
        if (totalLen < minTotalLen)
        {
            stroke.SmoothedTailTaper = 0.0;
            return fitted;
        }

        // 1. 速度驱动平头 ↔ 笔锋（按短横/短竖/长笔分级阈值，短横稳、短竖挺、长笔顺滑出锋）
        double sens = Math.Clamp(cfg.VelocitySensitivity, 0.40, 2.50);
        double effVel = stroke.FilteredVelocity * Math.Sqrt(sens);
        (double vLow, double vHigh) = shortKind switch
        {
            ShortStrokeKind.ShortHorizontal => (0.55, 1.15),
            ShortStrokeKind.ShortVertical => (0.36, 0.85),
            _ => (0.14, 0.52)
        };
        double vt = Math.Clamp((effVel - vLow) / (vHigh - vLow), 0.0, 1.0);
        double speedTaper = vt * vt * (3.0 - 2.0 * vt);

        // 2. 停顿缩短衰减
        double tau = 55.0 / Math.Clamp(stroke.DwellTaperSensitivity, 0.40, 2.00);
        double dwellDecay = (stroke.EnableDwellTaperShorten && stroke.EndDwellMs > 45.0)
            ? Math.Exp(-(stroke.EndDwellMs - 45.0) / tau)
            : 1.0;

        // 3. 尾段方向一致性（撇/捺/弧线保持自然出锋，仅急折回勾时平滑退回平头）
        double alignFactor = 1.0;
        double tailProbe = Math.Min(totalLen * 0.22, Math.Max(baseThickness * 1.4, 4.0));
        int splitIdx = n - 2;
        while (splitIdx > 1 && totalLen - cumLen[splitIdx] < tailProbe)
            splitIdx--;
        int bodyAnchor = splitIdx - 1;
        while (bodyAnchor > 0 && cumLen[splitIdx] - cumLen[bodyAnchor] < Math.Max(baseThickness * 1.2, 4.0))
            bodyAnchor--;
        Vector vBody = fitted[splitIdx].Position - fitted[bodyAnchor].Position;
        Vector vTail = fitted[n - 1].Position - fitted[splitIdx].Position;
        if (vBody.Length > 1e-3 && vTail.Length > 1e-3)
        {
            vBody.Normalize();
            vTail.Normalize();
            double dot = Math.Clamp(Vector.Multiply(vBody, vTail), -1.0, 1.0);
            double rawAlign = Math.Clamp((dot - 0.15) / 0.50, 0.0, 1.0);
            alignFactor = rawAlign * rawAlign * (3.0 - 2.0 * rawAlign);
        }

        bool isLaserFluidPen = stroke.PenStyle == PenStyle.SeewoCalligraphy && cfg.StrokeEngine == CalligraphyStrokeEngine.LaserFluid;
        double targetTaper = speedTaper * dwellDecay * alignFactor;
        if (isLaserFluidPen && !stroke.IsFinalized)
        {
            targetTaper = Math.Clamp(targetTaper, 0.45, 0.85) * dwellDecay * alignFactor;
        }

        // 4. EMA 平滑避免实时书写笔锋抽动，同时保持跟手灵敏度
        if (stroke.SmoothedTailTaper < 0.0)
        {
            stroke.SmoothedTailTaper = stroke.IsFinalized ? targetTaper : targetTaper * 0.65;
        }
        else if (!stroke.IsFinalized)
        {
            double alpha = isLaserFluidPen ? 0.14 : (targetTaper >= stroke.SmoothedTailTaper ? 0.30 : 0.22);
            stroke.SmoothedTailTaper += (targetTaper - stroke.SmoothedTailTaper) * alpha;
        }
        else
        {
            stroke.SmoothedTailTaper = stroke.SmoothedTailTaper * 0.25 + targetTaper * 0.75;
        }

        double taperBlend = Math.Clamp(stroke.SmoothedTailTaper, 0.0, 1.0);
        double effectiveTaperStrength = cfg.EndTaperStrength * taperBlend;
        if (effectiveTaperStrength <= 0.015)
            return fitted;

        double taperLen;
        double minFactor;
        double tipFloor;
        double tailExp;
        if (isLaserFluidPen)
        {
            // 流光灵动：笔锋段长度固定且显著长于起笔段（约 2.6×），起笔增粗更快、收笔变细更舒缓，且末尾保持饱满不发细针
            double entryGuard = Math.Max(baseThickness * 1.15, 3.2);
            double maxAvail = Math.Max(0.0, totalLen - entryGuard);
            double targetTailLen = Math.Max(baseThickness * 2.9, 8.0) * (0.55 + 0.45 * taperBlend);
            taperLen = Math.Min(maxAvail, targetTailLen);
            if (taperLen < Math.Min(2.4, Math.Max(0.5, baseThickness * 0.55)))
                return fitted;
            minFactor = Math.Clamp(1.0 - effectiveTaperStrength * 0.72, 0.28, 1.0);
            tipFloor = Math.Max(0.22, baseThickness * 0.14);
            tailExp = 1.18;
        }
        else
        {
            double maxTaperLen = (baseThickness * 2.1 + stroke.FilteredVelocity * 4.2 * cfg.VelocitySensitivity) * taperBlend;
            taperLen = Math.Min(
                totalLen * Math.Clamp(cfg.EndTaperLengthRatio * 0.65, 0.06, 0.18) * (0.35 + 0.65 * taperBlend),
                Math.Max(Math.Min(10.0, baseThickness * 2.5) * taperBlend, maxTaperLen));
            if (taperLen < Math.Min(3.0, Math.Max(0.5, baseThickness * 0.6)))
                return fitted;
            minFactor = Math.Clamp(1.0 - effectiveTaperStrength * 0.985, 0.015, 1.0);
            tipFloor = Math.Clamp(baseThickness * 0.012, 0.04, 0.14);
            tailExp = 0.72;
        }
        double startTaperAt = totalLen - taperLen;

        for (int i = n - 1; i >= 0; i--)
        {
            if (cumLen[i] <= startTaperAt)
                break;

            double u = Math.Clamp((totalLen - cumLen[i]) / taperLen, 0.0, 1.0); // 0(笔尾) -> 1(过渡起点)
            double shapeU = Math.Pow(u, tailExp);
            double factor = minFactor + (1.0 - minFactor) * shapeU;
            fitted[i] = fitted[i] with { Radius = Math.Max(tipFloor, fitted[i].Radius * factor) };
        }

        return fitted;
    }

    public static void RebuildStrokeGeometry(InkStrokeData stroke, bool applyTailTaper = true)
    {
        stroke.CachedIsAutoStar = null;
        // 局部擦除后的坐标系/函数以实心布尔轮廓为准，改颜色/笔宽等操作也不能从原始元数据重建回完整图形。
        if (stroke.IsVectorCarved && stroke.CachedGeometry != null)
            return;
        if (stroke.IsShape)
        {
            RebuildShapeGeometry(stroke);
            return;
        }

        if (stroke.RawPoints.Count == 0)
        {
            stroke.CachedGeometry = null;
            stroke.Bounds = Rect.Empty;
            return;
        }

        if (stroke.PenStyle == PenStyle.Tape)
        {
            BuildTapeGeometry(stroke);
            return;
        }

        double continuousDebounce = Math.Clamp(stroke.CurveConfig.StabilityPercent, 0.0, 100.0) / 100.0 * 6.0;
        var cleanRaw = SanitizeEndpointNoise(stroke.RawPoints, stroke.BaseThickness);
        var fitted = CatmullRomFit(cleanRaw, continuousDebounce, stroke.BaseThickness);
        var engine = stroke.CurveConfig.StrokeEngine;
        bool useNewKaiti = stroke.PenStyle == PenStyle.SeewoCalligraphy && engine == CalligraphyStrokeEngine.NewKaiti;
        bool isLaserFluidPen = stroke.PenStyle == PenStyle.SeewoCalligraphy && engine == CalligraphyStrokeEngine.LaserFluid;
        bool isLaserPointer = stroke.PenStyle == PenStyle.Laser;
        ShortStrokeKind shortKind = useNewKaiti && fitted.Count >= 2
            ? ClassifyShortStroke(fitted, stroke.BaseThickness)
            : ShortStrokeKind.None;
        if (useNewKaiti && fitted.Count >= 2)
        {
            fitted = ApplySeewoCalligraphyPauseDynamics(
                fitted,
                stroke.FilteredVelocity,
                stroke.BaseThickness,
                stroke.EndDwellMs,
                stroke.EnableDwellTaperShorten,
                stroke.DwellTaperSensitivity,
                isFinalized: stroke.IsFinalized,
                shortKind: shortKind);
        }
        else if (isLaserFluidPen && fitted.Count >= 3)
        {
            // 流光灵动：固定弧长起笔段（绝不随 totalLen 伸缩，彻底消除书写时前段“在动”的感觉）
            // 饱满起笔（0.58）+ 快升 ease-out 曲线，让笔尖粗度增加明显快于笔锋收细
            var cum = new double[fitted.Count];
            for (int i = 1; i < fitted.Count; i++)
                cum[i] = cum[i - 1] + Distance(fitted[i - 1].Position, fitted[i].Position);
            double entryLen = Math.Max(stroke.BaseThickness * 1.15, 3.2);
            double entryFloor = 0.58;
            double minR = Math.Max(0.22, stroke.BaseThickness * 0.14);
            for (int i = 0; i < fitted.Count && cum[i] < entryLen; i++)
            {
                double u = Math.Clamp(cum[i] / entryLen, 0.0, 1.0);
                double ramp = 1.0 - Math.Pow(1.0 - u, 2.3);
                double factor = entryFloor + (1.0 - entryFloor) * ramp;
                fitted[i] = fitted[i] with { Radius = Math.Max(minR, fitted[i].Radius * factor) };
            }
        }
        else if (isLaserPointer && fitted.Count >= 4)
        {
            var cum = new double[fitted.Count];
            for (int i = 1; i < fitted.Count; i++)
                cum[i] = cum[i - 1] + Distance(fitted[i - 1].Position, fitted[i].Position);
            double totalLen = cum[^1];
            double lenLo = Math.Max(1.0, stroke.BaseThickness * 0.8);
            double lenHi = Math.Max(lenLo + 2.0, stroke.BaseThickness * 3.5);
            double lenT = Math.Clamp((totalLen - lenLo) / (lenHi - lenLo), 0.0, 1.0);
            double startBlend = lenT * lenT * (3.0 - 2.0 * lenT);
            if (startBlend > 0.005)
            {
                double startTaper = Math.Min(totalLen * 0.16, Math.Max(stroke.BaseThickness * 2.4, 5.0)) * startBlend;
                if (startTaper > 0.2)
                {
                    double entryFloor = 1.0 - 0.42 * startBlend;
                    double minR = Math.Min(0.10, Math.Max(0.03, stroke.BaseThickness * 0.04));
                    for (int i = 0; i < fitted.Count && cum[i] < startTaper; i++)
                    {
                        double u = cum[i] / startTaper;
                        double smoothU = u * u * (3.0 - 2.0 * u);
                        double factor = entryFloor + (1.0 - entryFloor) * smoothU;
                        fitted[i] = fitted[i] with { Radius = Math.Max(minR, fitted[i].Radius * factor) };
                    }
                }
            }
        }
        // 收笔短急折连笔/回勾裁除（仅新版楷行模式）：直接收为平头，防止内折产生凹陷缺口
        bool trimmedTailHook = false;
        if (useNewKaiti && shortKind != ShortStrokeKind.Dot && fitted.Count >= 6)
        {
            fitted = TrimTailHookIfConcave(fitted, stroke.BaseThickness, out trimmedTailHook);
        }
        // 实时绘制笔锋（慢速平头、快速出锋，平滑过渡不抽动）
        if (applyTailTaper && (stroke.PenStyle == PenStyle.SeewoCalligraphy || stroke.PenStyle == PenStyle.Laser) && fitted.Count >= 3)
        {
            fitted = ApplyTailTaper(fitted, stroke, forceBlunt: trimmedTailHook, shortKind: shortKind);
        }

        stroke.SmoothedPoints = fitted;
        stroke.CachedLaserOuterHaloGeometry = null;
        stroke.CachedLaserCoreGeometry = null;
        stroke.CachedLaserCorePointCount = 0;
        BuildGeometryFromFittedPoints(stroke, fitted);
    }

    private static List<InkSamplePoint> ApplySeewoCalligraphyPauseDynamics(
        List<InkSamplePoint> fitted,
        double endVelocity,
        double baseThickness,
        double endDwellMs,
        bool enableDwellShorten,
        double dwellSensitivity,
        bool isFinalized = true,
        ShortStrokeKind shortKind = ShortStrokeKind.None)
    {
        int n = fitted.Count;
        if (n < 2)
            return fitted;

        var cumLen = new double[n];
        for (int i = 1; i < n; i++)
            cumLen[i] = cumLen[i - 1] + Distance(fitted[i - 1].Position, fitted[i].Position);

        double totalLen = cumLen[n - 1];

        // 点画 / 短横 / 短竖专属饱满塑形
        if (shortKind != ShortStrokeKind.None)
        {
            double baseR = baseThickness * 0.5;
            double shortMinFloor = Math.Max(0.14, baseThickness * 0.08);
            for (int i = 0; i < n; i++)
            {
                double u = totalLen > 1e-4 ? Math.Clamp(cumLen[i] / totalLen, 0.0, 1.0) : (shortKind == ShortStrokeKind.Dot ? 1.0 : 0.5);
                double env;
                double blend;
                if (shortKind == ShortStrokeKind.Dot)
                {
                    // 点画：轻入重收，饱满水滴形
                    env = 0.44 + 0.62 * Math.Pow(u, 0.68);
                    blend = 0.75;
                }
                else if (shortKind == ShortStrokeKind.ShortHorizontal)
                {
                    // 短横：稳重干练，微轻入微重收
                    env = 0.94 + 0.10 * (u * u * (3.0 - 2.0 * u));
                    blend = 0.65;
                }
                else
                {
                    // 短竖：利落起笔，挺拔均匀，饱满收尾
                    double startLift = 0.07 * Math.Pow(1.0 - Math.Clamp(u / 0.35, 0.0, 1.0), 2.0);
                    double endSettle = 0.04 * Math.Pow(Math.Clamp((u - 0.65) / 0.35, 0.0, 1.0), 2.0);
                    env = 0.97 + startLift + endSettle;
                    blend = 0.65;
                }
                double targetR = Math.Max(shortMinFloor, baseR * env);
                fitted[i] = fitted[i] with { Radius = fitted[i].Radius * (1.0 - blend) + targetR * blend };
            }
            return fitted;
        }

        var mul = new double[n];
        Array.Fill(mul, 1.0);

        // 1. 起笔利落轻顿（等比缩放，高缩放细笔同样自然稳定）
        if (totalLen >= Math.Max(1.2, baseThickness * 1.2))
        {
            double releaseLen = Math.Min(totalLen * 0.30, Math.Max(0.8, baseThickness * 1.45));
            for (int i = 0; i < n && cumLen[i] <= releaseLen; i++)
            {
                double u = Math.Clamp(cumLen[i] / Math.Max(0.2, releaseLen), 0.0, 1.0);
                double smoothU = u * u * (3.0 - 2.0 * u);
                mul[i] = 1.10 - 0.10 * smoothU;
            }
        }

        // 2. 急折利落顿笔（>42° 给饱满干净的顿挫，无需外撑尖刺）
        if (totalLen >= Math.Max(1.5, baseThickness * 1.5) && n >= 5)
        {
            double turnInfluence = Math.Max(baseThickness * 1.25, 1.0);
            int win = Math.Clamp(n / 20, 2, 4);
            for (int i = win; i < n - win; i++)
            {
                Vector v1 = fitted[i].Position - fitted[i - win].Position;
                Vector v2 = fitted[i + win].Position - fitted[i].Position;
                if (v1.Length < 1.2 || v2.Length < 1.2)
                    continue;
                v1.Normalize();
                v2.Normalize();
                double turnDeg = Math.Acos(Math.Clamp(Vector.Multiply(v1, v2), -1.0, 1.0)) * 180.0 / Math.PI;
                if (turnDeg <= 42.0)
                    continue;

                double cornerStrength = 0.16 * Math.Clamp((turnDeg - 42.0) / 48.0, 0.0, 1.0);
                if (cornerStrength < 0.005)
                    continue;

                double centerLen = cumLen[i];
                for (int j = i; j >= 0 && centerLen - cumLen[j] <= turnInfluence; j--)
                {
                    double w = 1.0 - (centerLen - cumLen[j]) / turnInfluence;
                    mul[j] = Math.Max(mul[j], 1.0 + cornerStrength * w * w);
                }
                for (int j = i + 1; j < n && cumLen[j] - centerLen <= turnInfluence; j++)
                {
                    double w = 1.0 - (cumLen[j] - centerLen) / turnInfluence;
                    mul[j] = Math.Max(mul[j], 1.0 + cornerStrength * w * w);
                }
            }
        }

        // 3. 停顿 / 慢收轻顿（实时拖动未抬笔时不随瞬时速度闪跳，保证视觉连贯）
        double sens = Math.Clamp(dwellSensitivity, 0.40, 2.00);
        double dwell = enableDwellShorten ? Math.Clamp((endDwellMs - 32.0) * sens / 105.0, 0.0, 1.0) : 0.0;
        double slow = Math.Clamp((0.45 - endVelocity) / 0.45, 0.0, 1.0);
        double endBoost = (isFinalized || dwell > 0.15) ? 0.09 * Math.Max(dwell, isFinalized ? slow * 0.85 : 0.0) : 0.0;
        if (totalLen >= Math.Max(1.5, baseThickness * 1.2) && endBoost > 0.02)
        {
            double endLen = Math.Min(totalLen * 0.16, Math.Max(0.8, baseThickness * 1.45));
            double startAt = totalLen - endLen;
            for (int i = n - 1; i >= 0 && cumLen[i] >= startAt; i--)
            {
                double u = Math.Clamp((cumLen[i] - startAt) / Math.Max(1.0, endLen), 0.0, 1.0);
                double rise = u * u * (3.0 - 2.0 * u);
                mul[i] += endBoost * rise;
            }
        }

        double minFloor = Math.Max(0.18, baseThickness * 0.08);
        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(mul[i] - 1.0) > 1e-4)
                fitted[i] = fitted[i] with { Radius = Math.Max(minFloor, fitted[i].Radius * mul[i]) };
        }
        return fitted;
    }

    public static void FinalizeStroke(InkStrokeData stroke)
    {
        stroke.IsFinalized = true;
        if (stroke.IsShape)
        {
            RebuildShapeGeometry(stroke);
            return;
        }

        if (stroke.RawPoints.Count == 0)
            return;

        RebuildStrokeGeometry(stroke);
    }

    private static void BuildTapeGeometry(InkStrokeData stroke)
    {
        if (stroke.RawPoints.Count == 0)
        {
            stroke.CachedGeometry = null;
            stroke.Bounds = Rect.Empty;
            return;
        }

        Point start = stroke.RawPoints[0].Position;
        Point end = stroke.RawPoints[^1].Position;

        // 胶带笔自动水平/垂直微吸附，像方形直尺荧光带一样整齐遮挡文字
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len > 12.0)
        {
            double angle = Math.Abs(Math.Atan2(dy, dx) * 180.0 / Math.PI);
            if (angle < 12.0 || angle > 168.0)
                end = new Point(end.X, start.Y);
            else if (Math.Abs(angle - 90.0) < 12.0)
                end = new Point(start.X, end.Y);
        }
        else
        {
            end = new Point(start.X + Math.Max(20.0, stroke.BaseThickness * 3.0), start.Y);
        }

        Vector dir = end - start;
        double segLen = Math.Max(1.0, dir.Length);
        dir /= segLen;
        Vector perp = new(-dir.Y, dir.X);
        double halfH = Math.Clamp(stroke.BaseThickness * 1.9, 10.0, 36.0);

        Point p1 = start + perp * halfH;
        Point p2 = end + perp * halfH;
        Point p3 = end - perp * halfH;
        Point p4 = start - perp * halfH;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p1, true, true);
            ctx.LineTo(p2, true, false);
            ctx.LineTo(p3, true, false);
            ctx.LineTo(p4, true, false);
        }
        geo.Freeze();

        stroke.SmoothedPoints = new List<InkSamplePoint>
        {
            new(start, 0, 0.5, halfH),
            new(end, 1, 0.5, halfH)
        };
        stroke.CachedGeometry = geo;
        stroke.Bounds = geo.Bounds;
    }

    public static void BuildGeometryFromFittedPoints(InkStrokeData stroke, List<InkSamplePoint> points)
    {
        if (points.Count == 0)
        {
            stroke.CachedGeometry = null;
            stroke.Bounds = Rect.Empty;
            return;
        }

        double stab = Math.Clamp(stroke.CurveConfig.StabilityPercent, 0.0, 100.0) / 100.0;
        int outlinePasses = stab < 0.05
            ? 0
            : Math.Clamp((int)Math.Round(stroke.CurveConfig.OutlineSmoothPasses * (0.45 + stab * 0.85)), 0, 5);
        double minFloor = Math.Min(0.4, Math.Max(0.08, stroke.BaseThickness * 0.08));
        var geo = BuildScaledCalligraphyGeometry(
            points,
            1.0,
            minFloor,
            outlinePasses,
            seewoFountainCaps: stroke.PenStyle == PenStyle.SeewoCalligraphy && stroke.CurveConfig.StrokeEngine == CalligraphyStrokeEngine.NewKaiti);
        stroke.CachedGeometry = geo;
        stroke.Bounds = geo?.Bounds ?? Rect.Empty;
    }

    /// <summary>
    /// 单次遍历同时生成激光笔三层带笔锋闭合轮廓（外光晕 / 主笔 / 纯白亮芯）。
    /// 对任意切片保持 100% 原始采样精度（绝不降级成折线/直线），供增量烘焙前段与实时尾锋共用。
    /// </summary>
    public static void BuildLaserSegmentTripleGeometries(
        IReadOnlyList<InkSamplePoint> rawSlice,
        InkStrokeData stroke,
        double haloScale,
        double coreScale,
        bool applyStartTaper,
        bool applyTailTaper,
        out Geometry? haloGeo,
        out Geometry? bodyGeo,
        out Geometry? coreGeo)
    {
        haloGeo = null;
        bodyGeo = null;
        coreGeo = null;
        if (rawSlice.Count == 0)
            return;

        double continuousDebounce = Math.Clamp(stroke.CurveConfig.StabilityPercent, 0.0, 100.0) / 100.0 * 6.0;
        var srcList = rawSlice is List<InkSamplePoint> list ? list : new List<InkSamplePoint>(rawSlice);
        if (applyStartTaper && applyTailTaper && srcList.Count >= 4)
            srcList = SanitizeEndpointNoise(srcList, stroke.BaseThickness);

        var fitted = CatmullRomFit(srcList, continuousDebounce, stroke.BaseThickness);

        // 平滑起笔渐入（仅在包含真实起笔点时生效）
        if (applyStartTaper && fitted.Count >= 4)
        {
            var cum = new double[fitted.Count];
            for (int i = 1; i < fitted.Count; i++)
                cum[i] = cum[i - 1] + Distance(fitted[i - 1].Position, fitted[i].Position);
            double totalLen = cum[^1];
            double lenLo = Math.Max(1.0, stroke.BaseThickness * 0.8);
            double lenHi = Math.Max(lenLo + 2.0, stroke.BaseThickness * 3.5);
            double lenT = Math.Clamp((totalLen - lenLo) / (lenHi - lenLo), 0.0, 1.0);
            double startBlend = lenT * lenT * (3.0 - 2.0 * lenT);
            if (startBlend > 0.005)
            {
                double startTaper = Math.Min(totalLen * 0.16, Math.Max(stroke.BaseThickness * 2.4, 5.0)) * startBlend;
                if (startTaper > 0.2)
                {
                    double entryFloor = 1.0 - 0.42 * startBlend;
                    double minR = Math.Min(0.10, Math.Max(0.03, stroke.BaseThickness * 0.04));
                    for (int i = 0; i < fitted.Count && cum[i] < startTaper; i++)
                    {
                        double u = cum[i] / startTaper;
                        double smoothU = u * u * (3.0 - 2.0 * u);
                        double factor = entryFloor + (1.0 - entryFloor) * smoothU;
                        fitted[i] = fitted[i] with { Radius = Math.Max(minR, fitted[i].Radius * factor) };
                    }
                }
            }
        }

        // 实时收笔笔锋（仅对当前活跃尾段计算，光晕/主笔/白芯共享同一 fitted.Radius）
        if (applyTailTaper && fitted.Count >= 3)
            fitted = ApplyTailTaper(fitted, stroke, forceBlunt: false, shortKind: ShortStrokeKind.None);

        int n = fitted.Count;
        double baseW = Math.Max(0.6, stroke.BaseThickness);

        if (n == 1)
        {
            var p = fitted[0].Position;
            double r = Math.Max(fitted[0].Radius, 0.12);
            var hGeo = new EllipseGeometry(p, r * haloScale, r * haloScale); hGeo.Freeze();
            var bGeo = new EllipseGeometry(p, r, r); bGeo.Freeze();
            var cGeo = new EllipseGeometry(p, Math.Max(0.05, r * coreScale), Math.Max(0.05, r * coreScale)); cGeo.Freeze();
            haloGeo = hGeo;
            bodyGeo = bGeo;
            coreGeo = cGeo;
            return;
        }

        // 3 轮半径平滑（锁定首尾半径，确保衔接与尖端精确）
        var smoothR = new double[n];
        for (int i = 0; i < n; i++) smoothR[i] = fitted[i].Radius;
        var tmpR = new double[n];
        for (int pass = 0; pass < 3; pass++)
        {
            tmpR[0] = smoothR[0];
            tmpR[n - 1] = smoothR[n - 1];
            for (int i = 1; i < n - 1; i++)
                tmpR[i] = smoothR[i - 1] * 0.25 + smoothR[i] * 0.5 + smoothR[i + 1] * 0.25;
            Array.Copy(tmpR, smoothR, n);
            smoothR[0] = fitted[0].Radius;
            if (applyTailTaper)
            {
                smoothR[n - 1] = Math.Min(smoothR[n - 1], fitted[n - 1].Radius);
                if (n >= 3)
                    smoothR[n - 2] = Math.Min(smoothR[n - 2], fitted[n - 2].Radius * 1.05);
            }
            else
            {
                smoothR[n - 1] = fitted[n - 1].Radius;
            }
        }

        // 单遍计算切线 + 1 轮平滑
        var txs = new double[n];
        var tys = new double[n];
        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - 1);
            int hi = Math.Min(n - 1, i + 1);
            double dx = fitted[hi].Position.X - fitted[lo].Position.X;
            double dy = fitted[hi].Position.Y - fitted[lo].Position.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len > 1e-4)
            {
                txs[i] = dx / len;
                tys[i] = dy / len;
            }
            else if (i > 0)
            {
                txs[i] = txs[i - 1];
                tys[i] = tys[i - 1];
            }
            else
            {
                txs[i] = 1.0;
                tys[i] = 0.0;
            }
        }
        var ntx = new double[n];
        var nty = new double[n];
        ntx[0] = txs[0]; nty[0] = tys[0];
        ntx[n - 1] = txs[n - 1]; nty[n - 1] = tys[n - 1];
        for (int i = 1; i < n - 1; i++)
        {
            double sx = txs[i - 1] * 0.25 + txs[i] * 0.5 + txs[i + 1] * 0.25;
            double sy = tys[i - 1] * 0.25 + tys[i] * 0.5 + tys[i + 1] * 0.25;
            double sl = Math.Sqrt(sx * sx + sy * sy);
            if (sl > 1e-4) { ntx[i] = sx / sl; nty[i] = sy / sl; }
            else { ntx[i] = txs[i]; nty[i] = tys[i]; }
        }
        txs = ntx;
        tys = nty;

        double bodyFloor = Math.Clamp(baseW * 0.03, 0.05, 0.22);
        double haloFloor = Math.Clamp(baseW * 0.05, 0.08, 0.34);
        double coreFloor = Math.Clamp(baseW * 0.015, 0.03, 0.12);
        double tailTipFloor = Math.Min(0.06, coreFloor);

        var haloL = new List<Point>(n);
        var haloR = new List<Point>(n);
        var bodyL = new List<Point>(n);
        var bodyR = new List<Point>(n);
        var coreL = new List<Point>(n);
        var coreR = new List<Point>(n);

        for (int i = 0; i < n; i++)
        {
            var p = fitted[i].Position;
            double nx = -tys[i];
            double ny = txs[i];
            double rawR = smoothR[i];
            bool isTailTip = applyTailTaper && i >= n - 2;
            double rh = Math.Max(rawR * haloScale, isTailTip ? tailTipFloor * 1.4 : haloFloor);
            double rb = Math.Max(rawR, isTailTip ? tailTipFloor : bodyFloor);
            double rc = Math.Max(rawR * coreScale, isTailTip ? tailTipFloor * 0.6 : coreFloor);

            haloL.Add(new Point(p.X + nx * rh, p.Y + ny * rh));
            haloR.Add(new Point(p.X - nx * rh, p.Y - ny * rh));
            bodyL.Add(new Point(p.X + nx * rb, p.Y + ny * rb));
            bodyR.Add(new Point(p.X - nx * rb, p.Y - ny * rb));
            coreL.Add(new Point(p.X + nx * rc, p.Y + ny * rc));
            coreR.Add(new Point(p.X - nx * rc, p.Y - ny * rc));
        }

        Point startP = fitted[0].Position;
        Point endP = fitted[n - 1].Position;
        double startAngle = Math.Atan2(tys[0], txs[0]);
        double endAngle = Math.Atan2(tys[n - 1], txs[n - 1]);
        double srH = Math.Max(smoothR[0] * haloScale, haloFloor);
        double erH = Math.Max(smoothR[n - 1] * haloScale, applyTailTaper ? tailTipFloor * 1.4 : haloFloor);
        double srB = Math.Max(smoothR[0], bodyFloor);
        double erB = Math.Max(smoothR[n - 1], applyTailTaper ? tailTipFloor : bodyFloor);
        double srC = Math.Max(smoothR[0] * coreScale, coreFloor);
        double erC = Math.Max(smoothR[n - 1] * coreScale, applyTailTaper ? tailTipFloor * 0.6 : coreFloor);

        static Geometry BuildLaserRibbon(
            List<Point> left, List<Point> right,
            Point sP, Point eP,
            double sAng, double eAng,
            double sR, double eR,
            double uniqueEps)
        {
            var poly = new List<Point>(left.Count + right.Count + 10);
            void AddPt(Point pt)
            {
                if (poly.Count == 0 || Distance(pt, poly[^1]) >= uniqueEps)
                    poly.Add(pt);
            }
            for (int i = 0; i < left.Count; i++) AddPt(left[i]);
            const int capSteps = 4;
            for (int i = 1; i < capSteps; i++)
            {
                double a = eAng + Math.PI / 2.0 - (Math.PI * i) / capSteps;
                AddPt(new Point(eP.X + Math.Cos(a) * eR, eP.Y + Math.Sin(a) * eR));
            }
            for (int i = right.Count - 1; i >= 0; i--) AddPt(right[i]);
            for (int i = 1; i < capSteps; i++)
            {
                double a = sAng - Math.PI / 2.0 - (Math.PI * i) / capSteps;
                AddPt(new Point(sP.X + Math.Cos(a) * sR, sP.Y + Math.Sin(a) * sR));
            }

            if (poly.Count < 3)
            {
                var ell = new EllipseGeometry(eP, Math.Max(eR, 0.08), Math.Max(eR, 0.08));
                ell.Freeze();
                return ell;
            }

            var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = geo.Open())
            {
                int m = poly.Count;
                ctx.BeginFigure(Midpoint(poly[m - 1], poly[0]), isFilled: true, isClosed: true);
                for (int i = 0; i < m; i++)
                    ctx.QuadraticBezierTo(poly[i], Midpoint(poly[i], poly[(i + 1) % m]), true, true);
            }
            geo.Freeze();
            return geo;
        }

        double eps = Math.Clamp(baseW * 0.02, 0.03, 0.18);
        haloGeo = BuildLaserRibbon(haloL, haloR, startP, endP, startAngle, endAngle, srH, erH, eps * 1.4);
        bodyGeo = BuildLaserRibbon(bodyL, bodyR, startP, endP, startAngle, endAngle, srB, erB, eps);
        coreGeo = BuildLaserRibbon(coreL, coreR, startP, endP, startAngle, endAngle, srC, erC, eps * 0.7);
    }

    public static void BuildLaserTripleGeometries(
        InkStrokeData stroke,
        double haloScale,
        double coreScale,
        bool applyTailTaper = true)
    {
        BuildLaserSegmentTripleGeometries(
            stroke.RawPoints,
            stroke,
            haloScale,
            coreScale,
            applyStartTaper: true,
            applyTailTaper: applyTailTaper,
            out var haloGeo,
            out var bodyGeo,
            out var coreGeo);
        stroke.CachedLaserOuterHaloGeometry = haloGeo;
        stroke.CachedGeometry = bodyGeo;
        stroke.CachedLaserCoreGeometry = coreGeo;
        stroke.CachedLaserCorePointCount = stroke.RawPoints.Count;
        stroke.Bounds = bodyGeo?.Bounds ?? Rect.Empty;
    }

    /// <summary>
    /// 按给定半径比例生成与主体笔锋完全同源的变宽闭合矢量轮廓。主体宽度由压力与速度控制，起止端使用平滑圆弧封帽。
    /// </summary>
    public static Geometry? BuildScaledCalligraphyGeometry(
        List<InkSamplePoint> points,
        double radiusScale,
        double minRadiusFloor = 0.08,
        int outlinePasses = 2,
        bool seewoFountainCaps = false)
    {
        int n = points.Count;
        if (n == 0)
            return null;

        if (n == 1)
        {
            var p = points[0];
            double r = Math.Max(p.Radius * radiusScale, minRadiusFloor);
            if (!seewoFountainCaps)
            {
                var ell = new EllipseGeometry(p.Position, r, r);
                ell.Freeze();
                return ell;
            }

            // 新版楷行单点：42° 左上尖、右下圆水滴形
            const double cosA = 0.743144825; // cos 42°
            const double sinA = 0.669130606; // sin 42°
            double halfLen = r * 1.28;
            double halfW = Math.Max(minRadiusFloor * 0.85, r * 0.90);
            var c = p.Position;
            const int dotSteps = 20;
            var dotPoly = new Point[dotSteps];
            for (int i = 0; i < dotSteps; i++)
            {
                double a = (2.0 * Math.PI * i) / dotSteps;
                double lx = Math.Cos(a) * halfLen;
                double u = (Math.Cos(a) + 1.0) * 0.5; // 0(左上尖) -> 1(右下圆)
                double widthEnv = 0.22 + 0.88 * Math.Pow(u, 0.72) * (1.0 - 0.10 * u);
                double ly = Math.Sin(a) * halfW * widthEnv - halfW * 0.14 * (1.0 - 4.0 * (u - 0.5) * (u - 0.5));
                dotPoly[i] = new Point(c.X + lx * cosA - ly * sinA, c.Y + lx * sinA + ly * cosA);
            }

            var dotGeo = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = dotGeo.Open())
            {
                Point firstMid = Midpoint(dotPoly[dotSteps - 1], dotPoly[0]);
                ctx.BeginFigure(firstMid, isFilled: true, isClosed: true);
                for (int i = 0; i < dotSteps; i++)
                    ctx.QuadraticBezierTo(dotPoly[i], Midpoint(dotPoly[i], dotPoly[(i + 1) % dotSteps]), true, true);
            }
            dotGeo.Freeze();
            return dotGeo;
        }

        // 5 轮半径邻域平滑（锁定起笔宽度与锐利出锋尖端，彻底消除行笔中段粗细抖动）
        var smoothR = new double[n];
        for (int i = 0; i < n; i++) smoothR[i] = points[i].Radius;
        for (int pass = 0; pass < 5; pass++)
        {
            var tmp = (double[])smoothR.Clone();
            for (int i = 1; i < n - 1; i++)
            {
                tmp[i] = smoothR[i - 1] * 0.25 + smoothR[i] * 0.5 + smoothR[i + 1] * 0.25;
            }
            Array.Copy(tmp, smoothR, n);
            smoothR[0] = points[0].Radius;
            if (n >= 2)
                smoothR[n - 1] = Math.Min(smoothR[n - 1], points[n - 1].Radius);
            if (n >= 3)
                smoothR[n - 2] = Math.Min(smoothR[n - 2], points[n - 2].Radius * 1.08);
        }

        // 按等比弧长跨度计算切向量（绝不跨过急折顶点，防止高缩放/细笔切线翻转撕裂轮廓）
        var isBend = new bool[n];
        for (int i = 1; i < n - 1; i++)
            isBend[i] = ComputeTurnDeg(points[i - 1].Position, points[i].Position, points[i + 1].Position) > 38.0;

        var txs = new double[n];
        var tys = new double[n];
        for (int i = 0; i < n; i++)
        {
            double minSpan = Math.Max(0.12, smoothR[i] * radiusScale * 0.42);
            int lo = i;
            int hi = i;
            if (isBend[i])
            {
                lo = i - 1;
                hi = i + 1;
            }
            else
            {
                while (lo > 0 && !isBend[lo] && Distance(points[lo].Position, points[i].Position) < minSpan)
                    lo--;
                while (hi < n - 1 && !isBend[hi] && Distance(points[hi].Position, points[i].Position) < minSpan)
                    hi++;
            }
            double dx = points[hi].Position.X - points[lo].Position.X;
            double dy = points[hi].Position.Y - points[lo].Position.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len > 1e-4)
            {
                txs[i] = dx / len;
                tys[i] = dy / len;
            }
            else if (i > 0)
            {
                txs[i] = txs[i - 1];
                tys[i] = tys[i - 1];
            }
            else
            {
                txs[i] = 1.0;
                tys[i] = 0.0;
            }
        }

        // 平滑切向量时跳过真折角，防止法线塌缩导致弯折处凹陷
        var rawTx = (double[])txs.Clone();
        var rawTy = (double[])tys.Clone();
        for (int pass = 0; pass < 2; pass++)
        {
            var nxArr = (double[])txs.Clone();
            var nyArr = (double[])tys.Clone();
            for (int i = 1; i < n - 1; i++)
            {
                if (isBend[i])
                    continue;
                double sx = txs[i - 1] * 0.25 + txs[i] * 0.5 + txs[i + 1] * 0.25;
                double sy = tys[i - 1] * 0.25 + tys[i] * 0.5 + tys[i + 1] * 0.25;
                double sl = Math.Sqrt(sx * sx + sy * sy);
                if (sl > 1e-4)
                {
                    nxArr[i] = sx / sl;
                    nyArr[i] = sy / sl;
                }
            }
            Array.Copy(nxArr, txs, n);
            Array.Copy(nyArr, tys, n);
        }

        var cumLen = new double[n];
        for (int i = 1; i < n; i++)
            cumLen[i] = cumLen[i - 1] + Distance(points[i - 1].Position, points[i].Position);
        double totalArcLen = cumLen[n - 1];

        // 局部速度（用于慢折魏碑方肩 vs 快转行草圆转）
        var localVel = new double[n];
        for (int i = 0; i < n; i++)
        {
            int vlo = Math.Max(0, i - 2);
            int vhi = Math.Min(n - 1, i + 2);
            double dt = Math.Max(1.0, points[vhi].TimestampMs - points[vlo].TimestampMs);
            localVel[i] = Math.Max(0.0, cumLen[vhi] - cumLen[vlo]) / dt;
        }

        // 约 42° 执笔角方向不变斜切（收敛至 0.36，兼具辨识度与书写美感）：
        // slant = k * (u·t) * (u·n) —— 横笔呈上左下右，竖笔呈左高右低，不随笔顺反转
        const double nibCos = 0.743144825; // cos 42°
        const double nibSin = 0.669130606; // sin 42°
        const double nibSlantK = 0.36;
        static double ComputeNibSlant(double tx, double ty)
        {
            double nx = -ty;
            double ny = tx;
            return nibSlantK * (nibCos * tx + nibSin * ty) * (nibCos * nx + nibSin * ny);
        }

        double tipMinFloor = Math.Min(0.10, minRadiusFloor * 0.30);
        double startRVal = Math.Max(smoothR[0] * radiusScale, minRadiusFloor);
        double endRVal = Math.Max(smoothR[n - 1] * radiusScale, tipMinFloor);
        double bodyRefRVal = Math.Max(smoothR[Math.Max(0, n - 6)] * radiusScale, minRadiusFloor);
        double maxEndR = Math.Max(startRVal, endRVal);

        // 短粗起笔/轻点防自交：弧长小于半径时，点画生成顺向水滴，短横/竖生成双端圆润胶囊
        if (totalArcLen < maxEndR * 0.85)
        {
            Point p0 = points[0].Position;
            Point p1 = points[n - 1].Position;
            double cdx = p1.X - p0.X;
            double cdy = p1.Y - p0.Y;
            double cLen = Math.Sqrt(cdx * cdx + cdy * cdy);
            double chordAngDeg = cLen >= 0.05 ? Math.Abs(Math.Atan2(cdy, cdx) * 180.0 / Math.PI) : 42.0;
            bool isChordH = chordAngDeg <= 22.0 || chordAngDeg >= 158.0;
            bool isChordV = Math.Abs(chordAngDeg - 90.0) <= 20.0;
            if (seewoFountainCaps && (cLen < maxEndR * 0.40 || (!isChordH && !isChordV)))
            {
                double cosA = cLen >= 0.05 ? cdx / cLen : 0.743144825; // cos 42°
                double sinA = cLen >= 0.05 ? cdy / cLen : 0.669130606; // sin 42°
                double halfLen = Math.Max(maxEndR * 1.25, cLen * 0.5 + maxEndR * 0.85);
                double halfW = Math.Max(minRadiusFloor * 0.85, maxEndR * 0.90);
                Point center = new((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5);
                const int dotSteps = 20;
                var dotPoly = new Point[dotSteps];
                for (int i = 0; i < dotSteps; i++)
                {
                    double a = (2.0 * Math.PI * i) / dotSteps;
                    double lx = Math.Cos(a) * halfLen;
                    double u = (Math.Cos(a) + 1.0) * 0.5;
                    double widthEnv = 0.22 + 0.88 * Math.Pow(u, 0.72) * (1.0 - 0.10 * u);
                    double ly = Math.Sin(a) * halfW * widthEnv - halfW * 0.14 * (1.0 - 4.0 * (u - 0.5) * (u - 0.5));
                    dotPoly[i] = new Point(center.X + lx * cosA - ly * sinA, center.Y + lx * sinA + ly * cosA);
                }
                var dotGeo = new StreamGeometry { FillRule = FillRule.Nonzero };
                using (var ctx = dotGeo.Open())
                {
                    Point firstMid = Midpoint(dotPoly[dotSteps - 1], dotPoly[0]);
                    ctx.BeginFigure(firstMid, isFilled: true, isClosed: true);
                    for (int i = 0; i < dotSteps; i++)
                        ctx.QuadraticBezierTo(dotPoly[i], Midpoint(dotPoly[i], dotPoly[(i + 1) % dotSteps]), true, true);
                }
                dotGeo.Freeze();
                return dotGeo;
            }
            if (cLen < 0.05)
            {
                var ell = new EllipseGeometry(p0, maxEndR, maxEndR);
                ell.Freeze();
                return ell;
            }
            double ctx0 = cdx / cLen;
            double cty0 = cdy / cLen;
            double baseAng = Math.Atan2(cty0, ctx0);
            const int arcSteps = 12;
            var capGeo = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = capGeo.Open())
            {
                Point startArc0 = new(p0.X + Math.Cos(baseAng + Math.PI / 2.0) * startRVal, p0.Y + Math.Sin(baseAng + Math.PI / 2.0) * startRVal);
                ctx.BeginFigure(startArc0, isFilled: true, isClosed: true);
                for (int i = 1; i <= arcSteps; i++)
                {
                    double a = baseAng + Math.PI / 2.0 + (Math.PI * i) / arcSteps;
                    ctx.LineTo(new Point(p0.X + Math.Cos(a) * startRVal, p0.Y + Math.Sin(a) * startRVal), true, true);
                }
                for (int i = 0; i <= arcSteps; i++)
                {
                    double a = baseAng - Math.PI / 2.0 + (Math.PI * i) / arcSteps;
                    ctx.LineTo(new Point(p1.X + Math.Cos(a) * endRVal, p1.Y + Math.Sin(a) * endRVal), true, true);
                }
            }
            capGeo.Freeze();
            return capGeo;
        }

        double endRatio = endRVal / Math.Max(bodyRefRVal, minRadiusFloor);
        double flickT = Math.Clamp((0.80 - endRatio) / (0.80 - 0.28), 0.0, 1.0);
        double flickBlend = flickT * flickT * (3.0 - 2.0 * flickT); // 0 = 柔润平头, 1 = 利落笔锋
        double slantLenScale = Math.Clamp(totalArcLen / Math.Max(1.0, 1.4 * (startRVal + endRVal)), 0.0, 1.0);
        double startSlantRatio = seewoFountainCaps ? ComputeNibSlant(txs[0], tys[0]) * slantLenScale : 0.0;
        double endSlantRatio = seewoFountainCaps ? ComputeNibSlant(txs[n - 1], tys[n - 1]) * 0.45 * slantLenScale * (1.0 - flickBlend) : 0.0;
        double blendStartLen = Math.Max(0.4, startRVal * 1.25);
        double blendEndLen = Math.Max(0.4, endRVal * 1.25);

        var leftPts = new List<Point>(n);
        var rightPts = new List<Point>(n);
        var leftDirs = new List<Vector>(n);
        var rightDirs = new List<Vector>(n);
        double maxRailR = maxEndR;

        for (int i = 0; i < n; i++)
        {
            double nx = -tys[i];
            double ny = txs[i];
            var p = points[i].Position;
            double localFloor = i >= n - 3 ? tipMinFloor : minRadiusFloor;
            double r = Math.Max(smoothR[i] * radiusScale, localFloor);
            if (r > maxRailR) maxRailR = r;

            double wStart = Math.Clamp(1.0 - cumLen[i] / blendStartLen, 0.0, 1.0);
            double wEnd = Math.Clamp(1.0 - (totalArcLen - cumLen[i]) / blendEndLen, 0.0, 1.0) * (1.0 - flickBlend);
            double effSlant = startSlantRatio * wStart + endSlantRatio * wEnd;
            double slantX = effSlant * r * txs[i];
            double slantY = effSlant * r * tys[i];
            Vector dir = new(txs[i], tys[i]);

            // 弯折外侧插入 3 点凸圆弧，保证急折处饱满圆润绝不凹陷，且单闭合轮廓零破洞零毛刺
            if (i > 0 && i < n - 1)
            {
                double ix = p.X - points[i - 1].Position.X;
                double iy = p.Y - points[i - 1].Position.Y;
                double ox = points[i + 1].Position.X - p.X;
                double oy = points[i + 1].Position.Y - p.Y;
                double il = Math.Sqrt(ix * ix + iy * iy);
                double ol = Math.Sqrt(ox * ox + oy * oy);
                if (il > 0.05 && ol > 0.05)
                {
                    ix /= il; iy /= il;
                    ox /= ol; oy /= ol;
                    double dot = Math.Clamp(ix * ox + iy * oy, -1.0, 1.0);
                    double turnDeg = Math.Acos(dot) * 180.0 / Math.PI;
                    if (turnDeg > 35.0)
                    {
                        double cross = ix * oy - iy * ox;
                        double inNx = -iy, inNy = ix;
                        double outNx = -oy, outNy = ox;
                        if (cross > 0)
                        {
                            // 右侧（-n）为外弯侧，插入 3 点凸圆弧
                            double a0 = Math.Atan2(-inNy, -inNx);
                            double a1 = Math.Atan2(-outNy, -outNx);
                            double da = a1 - a0;
                            while (da > Math.PI) da -= 2.0 * Math.PI;
                            while (da < -Math.PI) da += 2.0 * Math.PI;
                            leftPts.Add(new Point(p.X + nx * r + slantX, p.Y + ny * r + slantY));
                            leftDirs.Add(dir);
                            for (int k = 0; k <= 2; k++)
                            {
                                double a = a0 + da * (k * 0.5);
                                rightPts.Add(new Point(p.X + Math.Cos(a) * r - slantX, p.Y + Math.Sin(a) * r - slantY));
                                rightDirs.Add(dir);
                            }
                            continue;
                        }
                        if (cross < 0)
                        {
                            // 左侧（+n）为外弯侧，插入 3 点凸圆弧
                            double a0 = Math.Atan2(inNy, inNx);
                            double a1 = Math.Atan2(outNy, outNx);
                            double da = a1 - a0;
                            while (da > Math.PI) da -= 2.0 * Math.PI;
                            while (da < -Math.PI) da += 2.0 * Math.PI;
                            for (int k = 0; k <= 2; k++)
                            {
                                double a = a0 + da * (k * 0.5);
                                leftPts.Add(new Point(p.X + Math.Cos(a) * r + slantX, p.Y + Math.Sin(a) * r + slantY));
                                leftDirs.Add(dir);
                            }
                            rightPts.Add(new Point(p.X - nx * r - slantX, p.Y - ny * r - slantY));
                            rightDirs.Add(dir);
                            continue;
                        }
                    }
                }
            }

            Point lp = new(p.X + nx * r + slantX, p.Y + ny * r + slantY);
            Point rp = new(p.X - nx * r - slantX, p.Y - ny * r - slantY);

            leftPts.Add(lp);
            leftDirs.Add(dir);
            rightPts.Add(rp);
            rightDirs.Add(dir);
        }

        if (leftPts.Count == 0)
        {
            var p = points[0];
            double r = Math.Max(p.Radius * radiusScale, minRadiusFloor);
            var ell = new EllipseGeometry(p.Position, r, r);
            ell.Freeze();
            return ell;
        }

        // 剪除内弯自交形成的逆向折返尖角，防止轮廓撕裂或内部白缝
        static List<Point> RemoveBackwardRailFolds(List<Point> rail, List<Vector> dirs, double maxR)
        {
            if (rail.Count < 4)
                return rail;
            double maxFoldDist = maxR * 1.5;
            var cleaned = new List<Point>(rail.Count) { rail[0] };
            for (int i = 1; i < rail.Count - 1; i++)
            {
                Point prev = cleaned[^1];
                Vector seg = rail[i] - prev;
                double len = seg.Length;
                if (len < maxFoldDist && len > 1e-4 && Vector.Multiply(seg, dirs[i]) < 0.0)
                    continue;
                cleaned.Add(rail[i]);
            }
            cleaned.Add(rail[^1]);
            return cleaned;
        }

        leftPts = RemoveBackwardRailFolds(leftPts, leftDirs, maxRailR);
        rightPts = RemoveBackwardRailFolds(rightPts, rightDirs, maxRailR);

        int clampedPasses = Math.Clamp(outlinePasses, 0, 5);
        var smoothLeft = SmoothPointsOnly(leftPts, clampedPasses);
        var smoothRight = SmoothPointsOnly(rightPts, clampedPasses);

        double uniqueEps = Math.Clamp(minRadiusFloor * 0.4, 0.04, 0.35);
        void AppendUnique(List<Point> list, Point pt)
        {
            if (list.Count == 0 || Distance(pt, list[^1]) >= uniqueEps)
                list.Add(pt);
        }

        var poly = new List<Point>(smoothLeft.Count + smoothRight.Count + 16);
        foreach (var pt in smoothLeft)
            AppendUnique(poly, pt);

        // 头部与尾部封帽：希沃参考偏圆润微方超椭圆弧度（不过方也非正圆）+ 方向不变书法斜切；快挑收笔保持锐利
        Point endP = points[n - 1].Position;
        Point endPrev = points[Math.Max(0, n - 3)].Position;
        double endR = endRVal;
        double endAngle = Math.Atan2(endP.Y - endPrev.Y, endP.X - endPrev.X);

        if (seewoFountainCaps)
        {
            double etx = txs[n - 1];
            double ety = tys[n - 1];
            double enx = -ety;
            double eny = etx;

            if (flickBlend >= 0.72)
            {
                // 利落笔锋直收尖端，绝不残留小圆头
                double tipReach = Math.Max(endR * 0.9, Math.Min(bodyRefRVal * 0.28, totalArcLen * 0.06));
                AppendUnique(poly, new Point(endP.X + etx * tipReach, endP.Y + ety * tipReach));
            }
            else
            {
                const int capStepsSq = 6;
                double axialScale = 0.70 + 0.16 * flickBlend; // 柔润饱满平头 -> 顺滑过渡到锋尖
                double sqExp = 0.96 + 0.36 * flickBlend;      // 0.96(圆润自然垂露) -> 收尖出锋
                double latScale = 1.0 - 0.45 * flickBlend;
                for (int i = 1; i < capStepsSq; i++)
                {
                    double t = Math.PI / 2.0 - (Math.PI * i) / capStepsSq;
                    double cosT = Math.Max(0.0, Math.Cos(t));
                    double sinT = Math.Sin(t);
                    double axial = axialScale * Math.Pow(cosT, sqExp) * endR;
                    double lateral = Math.Sign(sinT) * Math.Pow(Math.Abs(sinT), sqExp) * endR * latScale;
                    double slant = endSlantRatio * lateral;
                    AppendUnique(poly, new Point(endP.X + etx * (axial + slant) + enx * lateral, endP.Y + ety * (axial + slant) + eny * lateral));
                }
            }
        }
        else
        {
            const int capSteps = 8;
            for (int i = 1; i < capSteps; i++)
            {
                double a = endAngle + Math.PI / 2.0 - (Math.PI * i) / capSteps;
                AppendUnique(poly, new Point(endP.X + Math.Cos(a) * endR, endP.Y + Math.Sin(a) * endR));
            }
        }

        for (int i = smoothRight.Count - 1; i >= 0; i--)
        {
            AppendUnique(poly, smoothRight[i]);
        }

        Point startP = points[0].Position;
        Point startNext = points[Math.Min(n - 1, 2)].Position;
        double startR = startRVal;
        double startAngle = Math.Atan2(startNext.Y - startP.Y, startNext.X - startP.X);

        if (seewoFountainCaps)
        {
            double stx = txs[0];
            double sty = tys[0];
            double snx = -sty;
            double sny = stx;
            const int capStepsSq = 6;
            const double sqExp = 0.88; // 利落楷书入笔
            for (int i = 1; i < capStepsSq; i++)
            {
                double t = -Math.PI / 2.0 + (Math.PI * i) / capStepsSq;
                double cosT = Math.Max(0.0, Math.Cos(t));
                double sinT = Math.Sin(t);
                double axial = 0.56 * Math.Pow(cosT, sqExp) * startR;
                double lateral = Math.Sign(sinT) * Math.Pow(Math.Abs(sinT), sqExp) * startR;
                double slant = startSlantRatio * lateral;
                AppendUnique(poly, new Point(startP.X + stx * (-axial + slant) + snx * lateral, startP.Y + sty * (-axial + slant) + sny * lateral));
            }
        }
        else
        {
            const int capSteps = 8;
            for (int i = 1; i < capSteps; i++)
            {
                double a = startAngle - Math.PI / 2.0 - (Math.PI * i) / capSteps;
                AppendUnique(poly, new Point(startP.X + Math.Cos(a) * startR, startP.Y + Math.Sin(a) * startR));
            }
        }

        // 闭合中点二次贝塞尔连接，实现 C1 连续丝滑边缘
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            int m = poly.Count;
            if (m >= 3)
            {
                Point firstMid = Midpoint(poly[m - 1], poly[0]);
                ctx.BeginFigure(firstMid, isFilled: true, isClosed: true);
                for (int i = 0; i < m; i++)
                {
                    Point curr = poly[i];
                    Point next = poly[(i + 1) % m];
                    ctx.QuadraticBezierTo(curr, Midpoint(curr, next), isStroked: true, isSmoothJoin: true);
                }
            }
            else if (m > 0)
            {
                ctx.BeginFigure(poly[0], isFilled: true, isClosed: true);
                for (int i = 1; i < m; i++)
                    ctx.LineTo(poly[i], isStroked: true, isSmoothJoin: true);
            }
        }

        geo.Freeze();
        return geo;
    }

    #endregion

    #region 4. 12 种教学几何图形构建

    public static void RebuildShapeGeometry(InkStrokeData stroke)
    {
        stroke.CachedIsAutoStar = null;
        // 自定义函数曲线由 MathExpressionEvaluator 生成并经仿射矩阵缩放，绝不可被默认直线逻辑覆盖
        if (stroke.ShapeMode == ToolMode.CustomFunction)
        {
            if (stroke.CachedGeometry != null)
                return;
            if (!string.IsNullOrWhiteSpace(stroke.FunctionExpression))
            {
                try
                {
                    var funcRect = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
                    if (funcRect.Width >= 4.0 && funcRect.Height >= 4.0)
                    {
                        var eval = MathExpressionEvaluator.Compile(stroke.FunctionExpression);
                        Point origin = new(
                            funcRect.Left + funcRect.Width * Math.Clamp(stroke.AxesOriginRatioX, 0.0, 1.0),
                            funcRect.Top + funcRect.Height * Math.Clamp(stroke.AxesOriginRatioY, 0.0, 1.0));
                        double spanX = stroke.AxesXMax > stroke.AxesXMin ? Math.Max(20.0, stroke.AxesXMax - stroke.AxesXMin) : 20.0;
                        double spanY = stroke.AxesYMax > stroke.AxesYMin ? Math.Max(12.0, stroke.AxesYMax - stroke.AxesYMin) : 12.0;
                        double ppu = stroke.AxesPxPerUnit > 2.0
                            ? stroke.AxesPxPerUnit
                            : Math.Min(funcRect.Width / spanX, funcRect.Height / spanY);
                        var rebuilt = MathExpressionEvaluator.BuildFunctionGeometryFixedScale(
                            eval, origin, ppu,
                            stroke.AxesXMin, stroke.AxesXMax, stroke.AxesYMin, stroke.AxesYMax,
                            clipRect: null, samples: 900);
                        stroke.CachedGeometry = rebuilt;
                        var fb = rebuilt.Bounds;
                        if (fb.IsEmpty)
                            fb = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
                        fb.Inflate(stroke.BaseThickness * 0.5 + 4.0, stroke.BaseThickness * 0.5 + 4.0);
                        stroke.Bounds = fb;
                        return;
                    }
                }
                catch { }
            }
            return;
        }

        Point a = stroke.ShapeStart;
        Point b = stroke.ShapeEnd;
        var rect = new Rect(a, b);
        double headLen = Math.Max(stroke.BaseThickness * 3.2, 14.0);

        Geometry geo = stroke.ShapeMode switch
        {
            ToolMode.ShapeLine or ToolMode.ShapeDashedLine => new LineGeometry(a, b),
            ToolMode.ShapeArrow => BuildArrowGeometry(a, b, headLen, doubleEnded: false),
            ToolMode.ShapeDoubleArrow => BuildArrowGeometry(a, b, headLen, doubleEnded: true),
            ToolMode.ShapeRect => new RectangleGeometry(rect),
            ToolMode.ShapeRoundedRect => new RectangleGeometry(rect, Math.Min(22, rect.Width * 0.2), Math.Min(22, rect.Height * 0.2)),
            ToolMode.ShapeEllipse => new EllipseGeometry(rect),
            ToolMode.ShapeCenterCircle => new EllipseGeometry(a, Math.Max(0.5, Distance(a, b)), Math.Max(0.5, Distance(a, b))),
            ToolMode.ShapeTriangle => BuildPolygonGeometry(new[]
            {
                new Point(rect.Left + rect.Width * 0.5, rect.Top),
                new Point(rect.Right, rect.Bottom),
                new Point(rect.Left, rect.Bottom)
            }),
            ToolMode.ShapeRightTriangle => BuildPolygonGeometry(new[]
            {
                new Point(rect.Left, rect.Top),
                new Point(rect.Left, rect.Bottom),
                new Point(rect.Right, rect.Bottom)
            }),
            ToolMode.ShapeDiamond => BuildPolygonGeometry(new[]
            {
                new Point(rect.Left + rect.Width * 0.5, rect.Top),
                new Point(rect.Right, rect.Top + rect.Height * 0.5),
                new Point(rect.Left + rect.Width * 0.5, rect.Bottom),
                new Point(rect.Left, rect.Top + rect.Height * 0.5)
            }),
            ToolMode.ShapeStar => BuildStarGeometry(rect),
            ToolMode.ShapeAxes => BuildCoordinateAxesGeometry(rect, Math.Max(stroke.BaseThickness * 2.4, 10.0), stroke.AxesOriginRatioX, stroke.AxesOriginRatioY),
            ToolMode.ShapeCuboid => BuildCuboidGeometry(
                rect,
                Math.Max(6.0, stroke.BaseThickness * 1.8),
                stroke.HasCustomCuboidDepth,
                stroke.CuboidDepthX,
                stroke.CuboidDepthY),
            ToolMode.ShapeCylinder => BuildCylinderGeometry(rect, Math.Max(6.0, stroke.BaseThickness * 1.8)),
            ToolMode.ShapeCone => BuildConeGeometry(rect, Math.Max(6.0, stroke.BaseThickness * 1.8)),
            ToolMode.ShapeSphere => BuildSphereGeometry(rect, Math.Max(6.0, stroke.BaseThickness * 1.8)),
            ToolMode.StickerImage => Math.Abs(stroke.StickerRotationDeg) > 0.1
                ? new RectangleGeometry(rect, 0, 0, new RotateTransform(stroke.StickerRotationDeg, rect.Left + rect.Width * 0.5, rect.Top + rect.Height * 0.5))
                : new RectangleGeometry(rect),
            ToolMode.RecognizedPolygon or ToolMode.RecognizedPolyline or ToolMode.RecognizedParabola or ToolMode.RecognizedArc or ToolMode.RecognizedCurve =>
                BuildCustomPathGeometry(stroke.CustomPathPoints, stroke.IsCustomPathClosed),
            _ => new LineGeometry(a, b)
        };

        geo.Freeze();
        stroke.CachedGeometry = geo;
        var bounds = geo.Bounds;
        if (bounds.IsEmpty)
            bounds = rect;
        if (stroke.ShapeMode != ToolMode.StickerImage)
            bounds.Inflate(stroke.BaseThickness + 6, stroke.BaseThickness + 6);
        stroke.Bounds = bounds;
    }

    public static bool TryComputeCircumcircle(Point p1, Point p2, Point p3, out Point center, out double radius)
    {
        double ax = p1.X, ay = p1.Y;
        double bx = p2.X, by = p2.Y;
        double cx = p3.X, cy = p3.Y;
        double d = 2.0 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
        if (Math.Abs(d) < 1e-4)
        {
            center = default;
            radius = 0;
            return false;
        }
        double a2 = ax * ax + ay * ay;
        double b2 = bx * bx + by * by;
        double c2 = cx * cx + cy * cy;
        double ux = (a2 * (by - cy) + b2 * (cy - ay) + c2 * (ay - by)) / d;
        double uy = (a2 * (cx - bx) + b2 * (ax - cx) + c2 * (bx - ax)) / d;
        center = new Point(ux, uy);
        radius = Distance(center, p1);
        if (double.IsNaN(radius) || double.IsInfinity(radius) || radius < 2.0 || radius > 12000.0)
        {
            center = default;
            radius = 0;
            return false;
        }
        return true;
    }

    private static StreamGeometry BuildPolygonGeometry(Point[] vertices)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();
        ctx.BeginFigure(vertices[0], isFilled: true, isClosed: true);
        for (int i = 1; i < vertices.Length; i++)
            ctx.LineTo(vertices[i], isStroked: true, isSmoothJoin: true);
        return sg;
    }

    private static StreamGeometry BuildCustomPathGeometry(List<Point>? pts, bool isClosed)
    {
        var sg = new StreamGeometry();
        if (pts == null || pts.Count < 2)
            return sg;

        using var ctx = sg.Open();
        ctx.BeginFigure(pts[0], isFilled: isClosed, isClosed: isClosed);
        for (int i = 1; i < pts.Count; i++)
            ctx.LineTo(pts[i], isStroked: true, isSmoothJoin: true);
        return sg;
    }

    private static StreamGeometry BuildStarGeometry(Rect rect)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();
        double cx = rect.Left + rect.Width * 0.5;
        double cy = rect.Top + rect.Height * 0.5;
        double rx = Math.Max(rect.Width * 0.5, 1);
        double ry = Math.Max(rect.Height * 0.5, 1);

        const int points = 5;
        for (int i = 0; i < points * 2; i++)
        {
            double angle = -Math.PI / 2.0 + i * Math.PI / points;
            double scale = (i % 2 == 0) ? 1.0 : 0.42;
            Point pt = new(cx + Math.Cos(angle) * rx * scale, cy + Math.Sin(angle) * ry * scale);
            if (i == 0)
                ctx.BeginFigure(pt, isFilled: true, isClosed: true);
            else
                ctx.LineTo(pt, isStroked: true, isSmoothJoin: true);
        }
        return sg;
    }

    private static StreamGeometry BuildCoordinateAxesGeometry(Rect rect, double arrowLen, double originRatioX = 0.5, double originRatioY = 0.5)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();

        double cx = rect.Left + rect.Width * Math.Clamp(originRatioX, 0.02, 0.98);
        double cy = rect.Top + rect.Height * Math.Clamp(originRatioY, 0.02, 0.98);

        // X 轴（无刻度极简教学坐标系）
        ctx.BeginFigure(new Point(rect.Left, cy), false, false);
        ctx.LineTo(new Point(rect.Right, cy), true, true);
        ctx.BeginFigure(new Point(rect.Right - arrowLen, cy - arrowLen * 0.45), false, false);
        ctx.LineTo(new Point(rect.Right, cy), true, true);
        ctx.LineTo(new Point(rect.Right - arrowLen, cy + arrowLen * 0.45), true, true);

        // Y 轴
        ctx.BeginFigure(new Point(cx, rect.Bottom), false, false);
        ctx.LineTo(new Point(cx, rect.Top), true, true);
        ctx.BeginFigure(new Point(cx - arrowLen * 0.45, rect.Top + arrowLen), false, false);
        ctx.LineTo(new Point(cx, rect.Top), true, true);
        ctx.LineTo(new Point(cx + arrowLen * 0.45, rect.Top + arrowLen), true, true);

        return sg;
    }

    private static StreamGeometry BuildArrowGeometry(Point start, Point end, double headLength, bool doubleEnded)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();
        ctx.BeginFigure(start, isFilled: false, isClosed: false);
        ctx.LineTo(end, isStroked: true, isSmoothJoin: true);

        Vector dir = end - start;
        if (dir.Length > 4.0)
        {
            dir.Normalize();
            AddArrowHead(ctx, end, dir, headLength);
            if (doubleEnded)
            {
                AddArrowHead(ctx, start, -dir, headLength);
            }
        }

        return sg;
    }

    private static void AddArrowHead(StreamGeometryContext ctx, Point tip, Vector dir, double headLength)
    {
        double angle = Math.PI / 6.5;
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);

        Vector leftWing = new(-(dir.X * cos - dir.Y * sin) * headLength, -(dir.X * sin + dir.Y * cos) * headLength);
        Vector rightWing = new(-(dir.X * cos + dir.Y * sin) * headLength, -(-dir.X * sin + dir.Y * cos) * headLength);

        ctx.BeginFigure(tip + leftWing, false, false);
        ctx.LineTo(tip, true, true);
        ctx.LineTo(tip + rightWing, true, true);
    }

    private static void AddDashedLine(StreamGeometryContext ctx, Point a, Point b, double dashLen, double gapLen)
    {
        Vector diff = b - a;
        double total = diff.Length;
        if (total < 1.0) return;
        Vector dir = diff / total;
        double d = Math.Max(4.0, dashLen);
        double g = Math.Max(3.0, gapLen);
        double pos = 0;
        while (pos < total)
        {
            double next = Math.Min(total, pos + d);
            ctx.BeginFigure(a + dir * pos, isFilled: false, isClosed: false);
            ctx.LineTo(a + dir * next, isStroked: true, isSmoothJoin: false);
            pos = next + g;
        }
    }

    private static void AddEllipseArcPoints(StreamGeometryContext ctx, double cx, double cy, double rx, double ry, double startRad, double endRad, int segments, bool dashed)
    {
        if (rx < 1 || ry < 1) return;
        if (!dashed)
        {
            Point p0 = new(cx + rx * Math.Cos(startRad), cy + ry * Math.Sin(startRad));
            ctx.BeginFigure(p0, isFilled: false, isClosed: false);
            for (int i = 1; i <= segments; i++)
            {
                double t = startRad + (endRad - startRad) * (i / (double)segments);
                ctx.LineTo(new Point(cx + rx * Math.Cos(t), cy + ry * Math.Sin(t)), true, true);
            }
            return;
        }

        // 虚线弧：每 2 段画 1 段留 1 段，呈现教科书级标准背面虚线
        int dashSteps = Math.Max(12, segments);
        for (int i = 0; i < dashSteps; i += 2)
        {
            double t0 = startRad + (endRad - startRad) * (i / (double)dashSteps);
            double t1 = startRad + (endRad - startRad) * (Math.Min(dashSteps, i + 1) / (double)dashSteps);
            ctx.BeginFigure(new Point(cx + rx * Math.Cos(t0), cy + ry * Math.Sin(t0)), false, false);
            ctx.LineTo(new Point(cx + rx * Math.Cos(t1), cy + ry * Math.Sin(t1)), true, true);
        }
    }

    /// <summary>立体几何：长方体（含标准虚线隐藏棱；支持两步自定义深度偏移向量）</summary>
    private static StreamGeometry BuildCuboidGeometry(
        Rect rect,
        double dashLen,
        bool hasCustomDepth = false,
        double customDx = 0,
        double customDy = 0)
    {
        var sg = new StreamGeometry();
        if (rect.Width < 6 || rect.Height < 6) return sg;

        double gap = dashLen * 0.72;
        using var ctx = sg.Open();

        if (hasCustomDepth)
        {
            // 第一步确定正面矩形（rect 即正面）
            Point fTL = new(rect.Left, rect.Top);
            Point fTR = new(rect.Right, rect.Top);
            Point fBR = new(rect.Right, rect.Bottom);
            Point fBL = new(rect.Left, rect.Bottom);

            // 前面实线框
            ctx.BeginFigure(fTL, false, true);
            ctx.LineTo(fTR, true, true);
            ctx.LineTo(fBR, true, true);
            ctx.LineTo(fBL, true, true);

            if (Math.Abs(customDx) < 2.0 && Math.Abs(customDy) < 2.0)
                return sg;

            Vector d = new(customDx, customDy);
            Point bTL = fTL + d;
            Point bTR = fTR + d;
            Point bBR = fBR + d;
            Point bBL = fBL + d;

            // 根据深度方向象限判定被正面遮挡的背面顶点（连接该顶点的 3 条棱为虚线）
            Point[] f = [fTL, fTR, fBR, fBL];
            Point[] b = [bTL, bTR, bBR, bBL];
            int hiddenIdx = (customDx >= 0, customDy <= 0) switch
            {
                (true, true) => 3,   // 右上：bBL 被挡
                (false, true) => 2,  // 左上：bBR 被挡
                (true, false) => 0,  // 右下：bTL 被挡
                (false, false) => 1  // 左下：bTR 被挡
            };

            // 背面四边：与 hiddenIdx 相连的两条为虚线，其余两条为实线
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                bool isHidden = i == hiddenIdx || j == hiddenIdx;
                if (isHidden)
                {
                    AddDashedLine(ctx, b[i], b[j], dashLen, gap);
                }
                else
                {
                    ctx.BeginFigure(b[i], false, false);
                    ctx.LineTo(b[j], true, true);
                }
            }

            // 前后连接棱：hiddenIdx 对应棱为虚线，其余三条为实线
            for (int i = 0; i < 4; i++)
            {
                if (i == hiddenIdx)
                {
                    AddDashedLine(ctx, f[i], b[i], dashLen, gap);
                }
                else
                {
                    ctx.BeginFigure(f[i], false, false);
                    ctx.LineTo(b[i], true, true);
                }
            }

            return sg;
        }

        double dx = Math.Min(rect.Width * 0.28, rect.Height * 0.35);
        double dy = Math.Min(rect.Height * 0.24, rect.Width * 0.28);

        // 前面矩形
        Point dfTL = new(rect.Left, rect.Top + dy);
        Point dfTR = new(rect.Right - dx, rect.Top + dy);
        Point dfBR = new(rect.Right - dx, rect.Bottom);
        Point dfBL = new(rect.Left, rect.Bottom);

        // 背面矩形
        Point dbTL = new(rect.Left + dx, rect.Top);
        Point dbTR = new(rect.Right, rect.Top);
        Point dbBR = new(rect.Right, rect.Bottom - dy);
        Point dbBL = new(rect.Left + dx, rect.Bottom - dy);

        // 前面实线框
        ctx.BeginFigure(dfTL, false, true);
        ctx.LineTo(dfTR, true, true);
        ctx.LineTo(dfBR, true, true);
        ctx.LineTo(dfBL, true, true);

        // 顶面与右侧面可见实线
        ctx.BeginFigure(dfTL, false, false);
        ctx.LineTo(dbTL, true, true);
        ctx.LineTo(dbTR, true, true);
        ctx.LineTo(dfTR, true, true);

        ctx.BeginFigure(dbTR, false, false);
        ctx.LineTo(dbBR, true, true);
        ctx.LineTo(dfBR, true, true);

        // 背面三条隐藏棱（虚线）
        AddDashedLine(ctx, dbTL, dbBL, dashLen, gap);
        AddDashedLine(ctx, dbBL, dfBL, dashLen, gap);
        AddDashedLine(ctx, dbBL, dbBR, dashLen, gap);

        return sg;
    }

    /// <summary>立体几何：圆柱（顶面实线椭圆 + 侧棱 + 底面前半实线/后半虚线）</summary>
    private static StreamGeometry BuildCylinderGeometry(Rect rect, double dashLen)
    {
        var sg = new StreamGeometry();
        if (rect.Width < 6 || rect.Height < 6) return sg;

        double rx = rect.Width * 0.5;
        double ry = Math.Min(rect.Height * 0.16, rx * 0.42);
        double cx = rect.Left + rx;
        double topY = rect.Top + ry;
        double botY = rect.Bottom - ry;

        using var ctx = sg.Open();
        // 顶面完整椭圆
        AddEllipseArcPoints(ctx, cx, topY, rx, ry, 0, Math.PI * 2, 48, dashed: false);
        // 左右两条母线
        ctx.BeginFigure(new Point(rect.Left, topY), false, false);
        ctx.LineTo(new Point(rect.Left, botY), true, true);
        ctx.BeginFigure(new Point(rect.Right, topY), false, false);
        ctx.LineTo(new Point(rect.Right, botY), true, true);
        // 底面：前半可见实线 (0 -> PI)，后半隐藏虚线 (PI -> 2*PI)
        AddEllipseArcPoints(ctx, cx, botY, rx, ry, 0, Math.PI, 28, dashed: false);
        AddEllipseArcPoints(ctx, cx, botY, rx, ry, Math.PI, Math.PI * 2, 24, dashed: true);

        return sg;
    }

    /// <summary>立体几何：圆锥（顶点 + 左右母线 + 底面前半实线/后半虚线）</summary>
    private static StreamGeometry BuildConeGeometry(Rect rect, double dashLen)
    {
        var sg = new StreamGeometry();
        if (rect.Width < 6 || rect.Height < 6) return sg;

        double rx = rect.Width * 0.5;
        double ry = Math.Min(rect.Height * 0.16, rx * 0.42);
        double cx = rect.Left + rx;
        double botY = rect.Bottom - ry;
        Point apex = new(cx, rect.Top);

        using var ctx = sg.Open();
        ctx.BeginFigure(new Point(rect.Left, botY), false, false);
        ctx.LineTo(apex, true, true);
        ctx.LineTo(new Point(rect.Right, botY), true, true);

        AddEllipseArcPoints(ctx, cx, botY, rx, ry, 0, Math.PI, 28, dashed: false);
        AddEllipseArcPoints(ctx, cx, botY, rx, ry, Math.PI, Math.PI * 2, 24, dashed: true);

        return sg;
    }

    /// <summary>立体几何：球体（外圆 + 赤道前半实线/后半虚线）</summary>
    private static StreamGeometry BuildSphereGeometry(Rect rect, double dashLen)
    {
        var sg = new StreamGeometry();
        if (rect.Width < 6 || rect.Height < 6) return sg;

        double r = Math.Min(rect.Width, rect.Height) * 0.5;
        double cx = rect.Left + rect.Width * 0.5;
        double cy = rect.Top + rect.Height * 0.5;
        double ry = r * 0.30;

        using var ctx = sg.Open();
        AddEllipseArcPoints(ctx, cx, cy, r, r, 0, Math.PI * 2, 56, dashed: false);
        AddEllipseArcPoints(ctx, cx, cy, r, ry, 0, Math.PI, 28, dashed: false);
        AddEllipseArcPoints(ctx, cx, cy, r, ry, Math.PI, Math.PI * 2, 24, dashed: true);

        return sg;
    }

    #endregion

    #region 5. 智能图形识别 (直线 / 任意多边形 / 椭圆 / 抛物线 / 折线)

    /// <summary>
    /// 识别手绘笔迹为：直线、圆/椭圆、任意多边形（保留真实顶点，不强行变正多边形）、抛物线、折线
    /// </summary>
    public static bool TryRecognizeShape(InkStrokeData stroke, ShapeRecognitionConfig cfg, out string recognizedLabel)
    {
        recognizedLabel = string.Empty;
        if (!cfg.Enabled || stroke.IsShape || stroke.RawPoints.Count < 5)
            return false;

        var pts = stroke.RawPoints.Select(p => p.Position).ToList();
        double arcLen = 0;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (i > 0) arcLen += Distance(pts[i - 1], p);
        }

        double bboxW = maxX - minX;
        double bboxH = maxY - minY;
        double diag = Math.Sqrt(bboxW * bboxW + bboxH * bboxH);
        if (diag < 28.0 || arcLen < 28.0)
            return false;

        Point start = pts[0];
        Point end = pts[^1];
        double chord = Distance(start, end);
        Point center = new((minX + maxX) * 0.5, (minY + maxY) * 0.5);

        // 1. 直线识别（支持 0° / 45° / 90° / 135° / 180° 自动吸附）
        if (cfg.RecognizeLine)
        {
            double lineThreshold = Math.Clamp(0.93 - (cfg.Sensitivity - 1.0) * 0.05, 0.85, 0.96);
            if (chord / arcLen >= lineThreshold)
            {
                Point snappedEnd = cfg.SnapAxis ? SnapLineEndpoint(start, end, 6.5) : end;
                stroke.ShapeMode = ToolMode.ShapeLine;
                stroke.ShapeStart = start;
                stroke.ShapeEnd = snappedEnd;
                stroke.IsRecognizedByHold = true;
                stroke.RecognizedCenter = Midpoint(start, snappedEnd);
                stroke.RecognizedDragOrigin = end;
                RebuildShapeGeometry(stroke);
                recognizedLabel = "直线";
                return true;
            }
        }

        if (!cfg.RecognizeShapes)
            return false;

        // 2. 闭合图形识别（圆/椭圆 或 保留真实顶点的任意多边形）
        double closeThreshold = Math.Max(34.0, diag * (0.28 * cfg.Sensitivity));
        if (chord <= closeThreshold && bboxW > 18 && bboxH > 18)
        {
            double rx = bboxW * 0.5;
            double ry = bboxH * 0.5;

            double sumErr = 0;
            double maxEllipseErr = 0;
            double totalAngleSweep = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                double nx = (p.X - center.X) / Math.Max(rx, 1);
                double ny = (p.Y - center.Y) / Math.Max(ry, 1);
                double err = Math.Abs(Math.Sqrt(nx * nx + ny * ny) - 1.0);
                sumErr += err;
                if (err > maxEllipseErr)
                    maxEllipseErr = err;

                if (i > 0)
                {
                    Vector vPrev = pts[i - 1] - center;
                    Vector vCurr = p - center;
                    if (vPrev.Length > 1e-3 && vCurr.Length > 1e-3)
                    {
                        double cross = vPrev.X * vCurr.Y - vPrev.Y * vCurr.X;
                        double dot = Vector.Multiply(vPrev, vCurr);
                        totalAngleSweep += Math.Atan2(cross, dot);
                    }
                }
            }
            double meanEllipseErr = sumErr / pts.Count;
            double aspectRatio = Math.Min(bboxW, bboxH) / Math.Max(bboxW, bboxH);

            var simplified = SimplifyRdp(pts, diag * 0.065);
            if (simplified.Count > 2 && Distance(simplified[0], simplified[^1]) < closeThreshold * 1.15)
                simplified.RemoveAt(simplified.Count - 1);

            double minCornerDeg = ComputeMinInteriorAngleDeg(simplified);
            bool ellipseConditionMet =
                (simplified.Count >= 6 || (simplified.Count == 5 && minCornerDeg >= 122.0)) &&
                meanEllipseErr < 0.095 * Math.Clamp(cfg.Sensitivity, 0.75, 1.15) &&
                maxEllipseErr < 0.24 &&
                Math.Abs(totalAngleSweep) >= 290.0 * Math.PI / 180.0 &&
                aspectRatio >= 0.22;

            bool preferPolygonFirst = simplified.Count is 3 or 4 || (simplified.Count <= 6 && minCornerDeg < 115.0);

            double regSens = Math.Clamp(cfg.RegularPolygonSensitivity > 0 ? cfg.RegularPolygonSensitivity : 1.25, 0.50, 1.80);
            double circleAspectTol = Math.Clamp(0.14 * regSens, 0.06, 0.28);

            // 若有明显尖角或 3/4 边形特征，则优先按多边形识别，防止矩形/菱形/三角形被误判为椭圆
            if (!preferPolygonFirst && ellipseConditionMet)
            {
                Rect rect = new(minX, minY, bboxW, bboxH);
                bool isCircle = Math.Abs(bboxW - bboxH) / Math.Max(bboxW, bboxH) < circleAspectTol;
                if (isCircle)
                {
                    double side = (bboxW + bboxH) * 0.5;
                    rect = new Rect(center.X - side * 0.5, center.Y - side * 0.5, side, side);
                }

                stroke.ShapeMode = ToolMode.ShapeEllipse;
                stroke.ShapeStart = rect.TopLeft;
                stroke.ShapeEnd = rect.BottomRight;
                stroke.IsRecognizedByHold = true;
                stroke.IsRecognizedPerfectCircle = isCircle;
                stroke.RecognizedCenter = center;
                stroke.RecognizedDragOrigin = end;
                stroke.RecognizedBaseRect = rect;
                RebuildShapeGeometry(stroke);
                recognizedLabel = isCircle ? "正圆" : "椭圆";
                return true;
            }

            // 任意闭合多边形（3~6 边形）：支持识别正三/四/五/六边形、矩形、菱形，缩放保持形状且 100% 粘手！
            if (simplified.Count is >= 3 and <= 6)
            {
                var polyVerts = cfg.SnapAxis ? SnapPolygonEdges(simplified, closed: true, angleTolDeg: 6.5) : simplified;
                bool isRegular = IsNearlyRegularPolygon(polyVerts, regSens);
                bool isRect = false;
                bool isDiamond = false;

                if (polyVerts.Count == 4 && !isRegular)
                {
                    if (IsNearlyDiamond(polyVerts, center, out var diamondVerts))
                    {
                        polyVerts = diamondVerts;
                        isDiamond = true;
                    }
                    else if (IsNearlyRectangle(polyVerts, out var rectBounds))
                    {
                        polyVerts = new List<Point>
                        {
                            rectBounds.TopLeft,
                            rectBounds.TopRight,
                            rectBounds.BottomRight,
                            rectBounds.BottomLeft
                        };
                        isRect = true;
                    }
                }
                else if (isRegular)
                {
                    polyVerts = BuildRegularizedPolygon(polyVerts, cfg.SnapAxis);
                }

                int activeIdx = FindNearestVertexIndex(polyVerts, end);
                stroke.ShapeMode = ToolMode.RecognizedPolygon;
                stroke.CustomPathPoints = polyVerts;
                stroke.IsCustomPathClosed = true;
                stroke.IsRecognizedByHold = true;
                stroke.IsRecognizedRegularPolygon = isRegular;
                stroke.IsRecognizedRectangle = isRect;
                stroke.IsRecognizedDiamond = isDiamond;
                stroke.RecognizedActiveVertexIndex = activeIdx;
                stroke.RecognizedCenter = ComputeCentroid(polyVerts);
                stroke.RecognizedAnchorCorner = polyVerts[(activeIdx + 2) % polyVerts.Count];
                stroke.RecognizedDragOrigin = end;
                stroke.RecognizedBasePoints = new List<Point>(polyVerts);
                stroke.RecognizedBaseRect = ComputeBounds(polyVerts);
                RebuildShapeGeometry(stroke);

                recognizedLabel = (polyVerts.Count, isRegular, isRect, isDiamond) switch
                {
                    (3, true, _, _) => "正三角形",
                    (3, false, _, _) => "三角形",
                    (4, true, _, _) => "正方形",
                    (4, _, _, true) => "菱形",
                    (4, _, true, _) => "矩形",
                    (4, _, _, _) => "四边形",
                    (5, true, _, _) => "正五边形",
                    (5, false, _, _) => "五边形",
                    (6, true, _, _) => "正六边形",
                    (6, false, _, _) => "六边形",
                    _ => $"{polyVerts.Count}边形"
                };
                return true;
            }

            if (ellipseConditionMet)
            {
                Rect rect = new(minX, minY, bboxW, bboxH);
                bool isCircle = Math.Abs(bboxW - bboxH) / Math.Max(bboxW, bboxH) < circleAspectTol;
                if (isCircle)
                {
                    double side = (bboxW + bboxH) * 0.5;
                    rect = new Rect(center.X - side * 0.5, center.Y - side * 0.5, side, side);
                }

                stroke.ShapeMode = ToolMode.ShapeEllipse;
                stroke.ShapeStart = rect.TopLeft;
                stroke.ShapeEnd = rect.BottomRight;
                stroke.IsRecognizedByHold = true;
                stroke.IsRecognizedPerfectCircle = isCircle;
                stroke.RecognizedCenter = center;
                stroke.RecognizedDragOrigin = end;
                stroke.RecognizedBaseRect = rect;
                RebuildShapeGeometry(stroke);
                recognizedLabel = isCircle ? "正圆" : "椭圆";
                return true;
            }
        }

        // 3. 开放曲线与折线识别：圆弧 / 抛物线 / 折线 / 平滑曲线（S形、波浪线、任意光滑曲线）
        var polyLine = SimplifyRdp(pts, diag * 0.055);
        double polyAvgErr = polyLine.Count >= 3 ? ComputeAverageDistanceToPolyline(pts, polyLine) : double.MaxValue;
        bool hasSharpCorners = HasSharpInteriorCorners(pts, polyLine);

        bool hasArc = TryFitCircularArc(pts, diag, cfg.Sensitivity, out var arcThreePts, out var arcSamplePts, out double arcRms);
        bool hasParabola = TryFitParabola(pts, bboxW, bboxH, diag, cfg.Sensitivity, out var parabolaPts, out double parabolaRms, out Point parabolaVertex);

        // 3a. 标准圆弧（如四分之一圆、半圆、优弧，等曲率明显优于折线且不差于抛物线）
        if (hasArc && (!hasParabola || arcRms <= parabolaRms * 0.92) && (!hasSharpCorners || arcRms < polyAvgErr * 0.72))
        {
            stroke.ShapeMode = ToolMode.RecognizedArc;
            stroke.CustomPathPoints = arcSamplePts;
            stroke.IsCustomPathClosed = false;
            stroke.IsRecognizedByHold = true;
            stroke.RecognizedCenter = arcThreePts[1];
            stroke.RecognizedDragOrigin = end;
            stroke.RecognizedBasePoints = new List<Point>(arcThreePts); // [起点, 弧上中点, 终点]
            RebuildShapeGeometry(stroke);
            recognizedLabel = "圆弧";
            return true;
        }

        // 3b. 抛物线
        if (hasParabola && (polyLine.Count != 3 || !hasSharpCorners || parabolaRms <= polyAvgErr * 1.15))
        {
            stroke.ShapeMode = ToolMode.RecognizedParabola;
            stroke.CustomPathPoints = parabolaPts;
            stroke.IsCustomPathClosed = false;
            stroke.IsRecognizedByHold = true;
            stroke.RecognizedCenter = parabolaVertex;
            stroke.RecognizedDragOrigin = end;
            stroke.RecognizedBasePoints = new List<Point>(parabolaPts);
            RebuildShapeGeometry(stroke);
            recognizedLabel = "抛物线";
            return true;
        }

        // 3c. 带明显尖角转折的开放折线（V形、L形、Z形、阶梯线）
        if (polyLine.Count is >= 3 and <= 7 && hasSharpCorners && polyAvgErr <= diag * 0.034 * cfg.Sensitivity)
        {
            var snapped = cfg.SnapAxis ? SnapPolygonEdges(polyLine, closed: false, angleTolDeg: 7.0) : polyLine;
            stroke.ShapeMode = ToolMode.RecognizedPolyline;
            stroke.CustomPathPoints = snapped;
            stroke.IsCustomPathClosed = false;
            stroke.IsRecognizedByHold = true;
            stroke.RecognizedActiveVertexIndex = snapped.Count - 1;
            stroke.RecognizedCenter = ComputeCentroid(snapped);
            stroke.RecognizedDragOrigin = end;
            stroke.RecognizedBasePoints = new List<Point>(snapped);
            RebuildShapeGeometry(stroke);
            recognizedLabel = $"折线（{snapped.Count - 1}段）";
            return true;
        }

        // 3d. 平滑曲线识别（S形曲线、三次曲线、正弦波浪线、任意圆润弯曲曲线；过滤来回涂抹擦除手势）
        if (TryBuildSmoothCurve(pts, arcLen, chord, diag, out var curveKnots, out var smoothCurvePts, out bool isClosedCurve))
        {
            stroke.ShapeMode = ToolMode.RecognizedCurve;
            stroke.CustomPathPoints = smoothCurvePts;
            stroke.IsCustomPathClosed = isClosedCurve;
            stroke.IsRecognizedByHold = true;
            stroke.RecognizedCenter = ComputeCentroid(curveKnots);
            stroke.RecognizedDragOrigin = end;
            stroke.RecognizedBasePoints = curveKnots;
            RebuildShapeGeometry(stroke);
            recognizedLabel = isClosedCurve ? "封闭曲线" : "曲线";
            return true;
        }

        return false;
    }

    /// <summary>
    /// 100% 粘手（光标即顶点/边线）的识别后实时拖拽：
    /// - 直线：终点直接 = currentPos（支持 0°/45°/90° 吸附）
    /// - 矩形：对角锚定，当前角直接 = currentPos，始终保持标准 90° 矩形！
    /// - 菱形：中心锚定，按菱形 L1 方程缩放，边线/顶点严丝合缝贴合 currentPos，始终保持标准菱形！
    /// - 正多边形（正三/四/五/六边形）：活动顶点直接 = currentPos，围绕中心等比例缩放并平滑旋转！
    /// - 任意多边形/折线：活动顶点直接 = currentPos，指哪到哪！
    /// - 正圆：半径 = Distance(center, currentPos)，圆周直接穿过光标！
    /// - 椭圆：按椭圆方程缩放，椭圆曲线严丝合缝穿过光标 currentPos！
    /// </summary>
    public static void UpdateRecognizedShapeDrag(InkStrokeData stroke, Point currentPos, bool snapAxis)
    {
        if (stroke.ShapeMode == ToolMode.ShapeLine)
        {
            stroke.ShapeEnd = snapAxis ? SnapLineEndpoint(stroke.ShapeStart, currentPos, 6.5) : currentPos;
            RebuildShapeGeometry(stroke);
            return;
        }

        if (stroke.ShapeMode is ToolMode.RecognizedPolygon or ToolMode.RecognizedPolyline &&
            stroke.CustomPathPoints != null && stroke.RecognizedBasePoints != null && stroke.CustomPathPoints.Count >= 2)
        {
            // 1. 矩形：固定对角点，另一角直接等于 currentPos，100% 粘手且永远保持标准矩形！
            if (stroke.ShapeMode == ToolMode.RecognizedPolygon && stroke.IsRecognizedRectangle)
            {
                var r = new Rect(stroke.RecognizedAnchorCorner, currentPos);
                stroke.CustomPathPoints = new List<Point> { r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft };
                RebuildShapeGeometry(stroke);
                return;
            }

            // 2. 菱形：固定中心，按菱形 L1 范数缩放使菱形边界直接穿过 currentPos，永远保持标准菱形！
            if (stroke.ShapeMode == ToolMode.RecognizedPolygon && stroke.IsRecognizedDiamond && !stroke.RecognizedBaseRect.IsEmpty)
            {
                double rx0 = Math.Max(stroke.RecognizedBaseRect.Width * 0.5, 1.0);
                double ry0 = Math.Max(stroke.RecognizedBaseRect.Height * 0.5, 1.0);
                double dx = Math.Abs(currentPos.X - stroke.RecognizedCenter.X);
                double dy = Math.Abs(currentPos.Y - stroke.RecognizedCenter.Y);
                double s = Math.Max(0.01, dx / rx0 + dy / ry0);
                double rx = rx0 * s;
                double ry = ry0 * s;
                Point c = stroke.RecognizedCenter;
                stroke.CustomPathPoints = new List<Point>
                {
                    new(c.X, c.Y - ry),
                    new(c.X + rx, c.Y),
                    new(c.X, c.Y + ry),
                    new(c.X - rx, c.Y)
                };
                RebuildShapeGeometry(stroke);
                return;
            }

            // 3. 正多边形（正三/四/五/六边形）：活动顶点直接粘在 currentPos，围绕中心等比例缩放+跟手旋转！
            if (stroke.ShapeMode == ToolMode.RecognizedPolygon && stroke.IsRecognizedRegularPolygon)
            {
                int n = stroke.RecognizedBasePoints.Count;
                Point c = stroke.RecognizedCenter;
                double r = Math.Max(1.0, Distance(c, currentPos));
                double angle = Math.Atan2(currentPos.Y - c.Y, currentPos.X - c.X);
                if (snapAxis)
                {
                    double deg = angle * 180.0 / Math.PI;
                    double step = n == 4 ? 45.0 : 15.0;
                    double snapped = Math.Round(deg / step) * step;
                    if (Math.Abs(deg - snapped) <= 5.0)
                        angle = snapped * Math.PI / 180.0;
                }

                var verts = new List<Point>(n);
                for (int i = 0; i < n; i++)
                {
                    double a = angle + 2.0 * Math.PI * i / n;
                    verts.Add(new Point(c.X + Math.Cos(a) * r, c.Y + Math.Sin(a) * r));
                }
                stroke.CustomPathPoints = verts;
                RebuildShapeGeometry(stroke);
                return;
            }

            // 4. 任意三角形/四边形/折线：活动顶点直接等于 currentPos（指哪到哪，零偏移！）
            int idx = stroke.RecognizedActiveVertexIndex;
            if (idx < 0 || idx >= stroke.CustomPathPoints.Count)
                idx = stroke.CustomPathPoints.Count - 1;

            Point newPt = currentPos;
            if (snapAxis && stroke.CustomPathPoints.Count >= 2)
            {
                int prevIdx = (idx - 1 + stroke.CustomPathPoints.Count) % stroke.CustomPathPoints.Count;
                newPt = SnapLineEndpoint(stroke.CustomPathPoints[prevIdx], newPt, 5.5);
            }

            stroke.CustomPathPoints[idx] = newPt;
            RebuildShapeGeometry(stroke);
            return;
        }

        // 正圆与椭圆：圆周/椭圆曲线直接穿过光标 currentPos（100% 粘手、无上限！）
        if (stroke.ShapeMode == ToolMode.ShapeEllipse && !stroke.RecognizedBaseRect.IsEmpty)
        {
            Point c = stroke.RecognizedCenter;
            if (stroke.IsRecognizedPerfectCircle)
            {
                double r = Math.Max(1.0, Distance(c, currentPos));
                stroke.ShapeStart = new Point(c.X - r, c.Y - r);
                stroke.ShapeEnd = new Point(c.X + r, c.Y + r);
            }
            else
            {
                double rx0 = Math.Max(stroke.RecognizedBaseRect.Width * 0.5, 1.0);
                double ry0 = Math.Max(stroke.RecognizedBaseRect.Height * 0.5, 1.0);
                double dx = currentPos.X - c.X;
                double dy = currentPos.Y - c.Y;
                // 椭圆 L2 方程：使缩放后的椭圆曲线精确穿过 currentPos！
                double s = Math.Max(0.01, Math.Sqrt((dx * dx) / (rx0 * rx0) + (dy * dy) / (ry0 * ry0)));
                double newRx = rx0 * s;
                double newRy = ry0 * s;
                stroke.ShapeStart = new Point(c.X - newRx, c.Y - newRy);
                stroke.ShapeEnd = new Point(c.X + newRx, c.Y + newRy);
            }
            RebuildShapeGeometry(stroke);
            return;
        }

        // 圆弧：识别后继续拖动笔尖时，起点与弯曲比例联动跟随
        if (stroke.ShapeMode == ToolMode.RecognizedArc && stroke.RecognizedBasePoints is { Count: 3 })
        {
            Point p0 = stroke.RecognizedBasePoints[0];
            Point oldEnd = stroke.RecognizedBasePoints[2];
            Point oldMid = stroke.RecognizedBasePoints[1];
            Vector oldChord = oldEnd - p0;
            Vector newChord = currentPos - p0;
            if (oldChord.Length > 1.0 && newChord.Length > 1.0)
            {
                double scale = newChord.Length / oldChord.Length;
                double rot = Math.Atan2(newChord.Y, newChord.X) - Math.Atan2(oldChord.Y, oldChord.X);
                Vector relMid = oldMid - p0;
                double cos = Math.Cos(rot), sin = Math.Sin(rot);
                Point nextMid = new(
                    p0.X + (relMid.X * cos - relMid.Y * sin) * scale,
                    p0.Y + (relMid.X * sin + relMid.Y * cos) * scale);
                stroke.RecognizedBasePoints = [p0, nextMid, currentPos];
                stroke.CustomPathPoints = BuildThreePointArcPoints(p0, nextMid, currentPos);
                RebuildShapeGeometry(stroke);
            }
            return;
        }

        // 平滑曲线：识别后拖动笔尖时，直接调整末端控制节点并实时重算插值平滑样条
        if (stroke.ShapeMode == ToolMode.RecognizedCurve && stroke.RecognizedBasePoints is { Count: >= 3 })
        {
            stroke.RecognizedBasePoints[^1] = currentPos;
            stroke.CustomPathPoints = BuildSmoothSplineThroughKnots(stroke.RecognizedBasePoints, stroke.IsCustomPathClosed);
            RebuildShapeGeometry(stroke);
            return;
        }

        // 抛物线：拖动时仅调整当前活动一端顶点（另一端点与抛物线顶点固定不动，使用二次贝塞尔精确穿过三点）
        if (stroke.RecognizedBasePoints != null && stroke.RecognizedBasePoints.Count >= 3)
        {
            Point pFirst = stroke.RecognizedBasePoints[0];
            Point pLast = stroke.RecognizedBasePoints[^1];
            bool dragStart = Distance(stroke.RecognizedDragOrigin, pFirst) < Distance(stroke.RecognizedDragOrigin, pLast);
            Point fixedEnd = dragStart ? pLast : pFirst;
            Point activeEnd = currentPos;
            Point vertex = stroke.RecognizedCenter;

            // 二次贝塞尔曲线 B(t) 满足 B(0)=fixedEnd, B(0.5)=vertex, B(1)=activeEnd，数学上严格为抛物线！
            Point ctrl = new(
                2.0 * vertex.X - 0.5 * (fixedEnd.X + activeEnd.X),
                2.0 * vertex.Y - 0.5 * (fixedEnd.Y + activeEnd.Y));

            const int samples = 36;
            var curve = new List<Point>(samples + 1);
            for (int i = 0; i <= samples; i++)
            {
                double t = i / (double)samples;
                double u = 1.0 - t;
                double x = u * u * fixedEnd.X + 2.0 * u * t * ctrl.X + t * t * activeEnd.X;
                double y = u * u * fixedEnd.Y + 2.0 * u * t * ctrl.Y + t * t * activeEnd.Y;
                curve.Add(new Point(x, y));
            }
            if (dragStart)
                curve.Reverse();

            stroke.CustomPathPoints = curve;
            RebuildShapeGeometry(stroke);
        }
    }

    private static double ComputeMinInteriorAngleDeg(List<Point> verts)
    {
        if (verts.Count < 3)
            return 180.0;

        double minDeg = 180.0;
        for (int i = 0; i < verts.Count; i++)
        {
            Point prev = verts[(i + verts.Count - 1) % verts.Count];
            Point curr = verts[i];
            Point next = verts[(i + 1) % verts.Count];
            Vector v1 = prev - curr;
            Vector v2 = next - curr;
            if (v1.Length < 1e-3 || v2.Length < 1e-3)
                continue;
            v1.Normalize();
            v2.Normalize();
            double cos = Math.Clamp(Vector.Multiply(v1, v2), -1.0, 1.0);
            double deg = Math.Acos(cos) * 180.0 / Math.PI;
            if (deg < minDeg)
                minDeg = deg;
        }
        return minDeg;
    }

    private static bool IsNearlyRectangle(List<Point> verts, out Rect bounds)
    {
        bounds = ComputeBounds(verts);
        if (verts.Count != 4 || bounds.Width < 16 || bounds.Height < 16)
            return false;

        // 检查 4 个内角是否均接近 90°（允许 ±18° 手绘误差）
        for (int i = 0; i < 4; i++)
        {
            Point prev = verts[(i + 3) % 4];
            Point curr = verts[i];
            Point next = verts[(i + 1) % 4];
            Vector v1 = prev - curr;
            Vector v2 = next - curr;
            if (v1.Length < 8 || v2.Length < 8) return false;
            v1.Normalize(); v2.Normalize();
            double dot = Math.Abs(Vector.Multiply(v1, v2));
            if (dot > 0.32) return false; // cos(71°) ≈ 0.32
        }
        return true;
    }

    private static bool IsNearlyDiamond(List<Point> verts, Point center, out List<Point> diamondVerts)
    {
        diamondVerts = new List<Point>();
        if (verts.Count != 4) return false;

        // 菱形特征：四条边近似相等，且顶点大致位于上下左右四象限轴附近（对角线近似垂直）
        double minSide = double.MaxValue, maxSide = 0;
        for (int i = 0; i < 4; i++)
        {
            double len = Distance(verts[i], verts[(i + 1) % 4]);
            if (len < minSide) minSide = len;
            if (len > maxSide) maxSide = len;
        }
        if (maxSide < 16 || (maxSide - minSide) / maxSide > 0.28)
            return false;

        Vector diag1 = verts[2] - verts[0];
        Vector diag2 = verts[3] - verts[1];
        if (diag1.Length < 14 || diag2.Length < 14) return false;
        diag1.Normalize(); diag2.Normalize();
        if (Math.Abs(Vector.Multiply(diag1, diag2)) > 0.28) // 对角线需近似垂直
            return false;

        // 判断是否是倾斜 45° 的菱形（顶点接近上下左右，而非四角）
        Rect r = ComputeBounds(verts);
        double rx = r.Width * 0.5;
        double ry = r.Height * 0.5;
        int axisAlignedVerts = 0;
        foreach (var v in verts)
        {
            if (Math.Abs(v.X - center.X) < rx * 0.38 || Math.Abs(v.Y - center.Y) < ry * 0.38)
                axisAlignedVerts++;
        }
        if (axisAlignedVerts < 3) return false;

        diamondVerts = new List<Point>
        {
            new(center.X, center.Y - ry),
            new(center.X + rx, center.Y),
            new(center.X, center.Y + ry),
            new(center.X - rx, center.Y)
        };
        return true;
    }

    private static Rect ComputeBounds(List<Point> pts)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new Rect(new Point(minX, minY), new Point(maxX, maxY));
    }

    /// <summary>
    /// 检测 3~6 边形是否接近正多边形（边长均匀度 + 顶点到质心半径均匀度）
    /// </summary>
    private static bool IsNearlyRegularPolygon(List<Point> verts, double sensitivity = 1.25)
    {
        int n = verts.Count;
        if (n is < 3 or > 6)
            return false;

        double sens = Math.Clamp(sensitivity > 0 ? sensitivity : 1.25, 0.50, 1.80);
        double sideTol = Math.Clamp(0.24 * sens, 0.10, 0.42);
        double radTol = Math.Clamp(0.22 * sens, 0.09, 0.40);
        double diagTol = Math.Clamp(0.18 * sens, 0.08, 0.34);

        double minSide = double.MaxValue, maxSide = 0;
        for (int i = 0; i < n; i++)
        {
            double len = Distance(verts[i], verts[(i + 1) % n]);
            if (len < minSide) minSide = len;
            if (len > maxSide) maxSide = len;
        }
        if (maxSide < 1e-4 || (maxSide - minSide) / maxSide > sideTol)
            return false;

        Point center = ComputeCentroid(verts);
        double minR = double.MaxValue, maxR = 0;
        foreach (var v in verts)
        {
            double r = Distance(center, v);
            if (r < minR) minR = r;
            if (r > maxR) maxR = r;
        }
        if (maxR < 1e-4 || (maxR - minR) / maxR > radTol)
            return false;

        if (n == 4)
        {
            double d1 = Distance(verts[0], verts[2]);
            double d2 = Distance(verts[1], verts[3]);
            if (Math.Abs(d1 - d2) / Math.Max(d1, d2) > diagTol)
                return false;
        }

        return true;
    }

    /// <summary>
    /// 将近似正多边形规整为数学标准正 N 边形（保留手绘朝向，开启吸附时自动摆正到 15°/45° 倍数）
    /// </summary>
    private static List<Point> BuildRegularizedPolygon(List<Point> rawVerts, bool snapAxis)
    {
        int n = rawVerts.Count;
        Point center = ComputeCentroid(rawVerts);
        double avgR = rawVerts.Average(v => Distance(center, v));

        // 判断手绘顺逆时针方向
        double signedArea = 0;
        for (int i = 0; i < n; i++)
        {
            Point a = rawVerts[i];
            Point b = rawVerts[(i + 1) % n];
            signedArea += (a.X * b.Y - b.X * a.Y);
        }
        double dir = signedArea >= 0 ? 1.0 : -1.0;

        // 取第一个顶点的角度作为起始角
        double startAngle = Math.Atan2(rawVerts[0].Y - center.Y, rawVerts[0].X - center.X);
        if (snapAxis)
        {
            double deg = startAngle * 180.0 / Math.PI;
            double step = n == 4 ? 45.0 : 15.0;
            double snapped = Math.Round(deg / step) * step;
            if (Math.Abs(deg - snapped) <= 10.0)
                startAngle = snapped * Math.PI / 180.0;
        }

        var result = new List<Point>(n);
        for (int i = 0; i < n; i++)
        {
            double a = startAngle + dir * (2.0 * Math.PI * i / n);
            result.Add(new Point(center.X + Math.Cos(a) * avgR, center.Y + Math.Sin(a) * avgR));
        }
        return result;
    }

    private static int FindNearestVertexIndex(List<Point> verts, Point target)
    {
        int bestIdx = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < verts.Count; i++)
        {
            double d = Distance(verts[i], target);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static bool TryFitParabola(List<Point> pts, double bboxW, double bboxH, double diag, double sensitivity, out List<Point> sampled, out double bestRms, out Point vertex)
    {
        sampled = new List<Point>();
        bestRms = double.MaxValue;
        vertex = new Point();
        if (pts.Count < 8 || bboxW < 12 || bboxH < 14)
            return false;

        List<Point> c1 = new(), c2 = new();
        double rms1 = double.MaxValue, rms2 = double.MaxValue;
        Point v1 = new(), v2 = new();

        // 开口向上/向下的抛物线（含窄开口高陡 U 形抛物线）
        bool xValid = (IsMostlyMonotonic(pts, isX: true) || Math.Abs(pts[^1].X - pts[0].X) >= bboxW * 0.55) &&
                      FitQuadratic(pts, swapXY: false, diag, sensitivity, out c1, out rms1, out v1);

        // 开口向左/向右的抛物线
        bool yValid = (IsMostlyMonotonic(pts, isX: false) || Math.Abs(pts[^1].Y - pts[0].Y) >= bboxH * 0.55) &&
                      FitQuadratic(pts, swapXY: true, diag, sensitivity, out c2, out rms2, out v2);

        if (xValid && (!yValid || rms1 <= rms2))
        {
            sampled = c1; bestRms = rms1; vertex = v1;
            return true;
        }
        if (yValid)
        {
            sampled = c2; bestRms = rms2; vertex = v2;
            return true;
        }
        return false;
    }

    private static bool IsMostlyMonotonic(List<Point> pts, bool isX)
    {
        int pos = 0, neg = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            double d = isX ? (pts[i].X - pts[i - 1].X) : (pts[i].Y - pts[i - 1].Y);
            if (d > 0.8) pos++;
            else if (d < -0.8) neg++;
        }
        int total = pos + neg;
        if (total < 3) return false;
        return (double)Math.Max(pos, neg) / total >= 0.72;
    }

    private static bool FitQuadratic(List<Point> pts, bool swapXY, double diag, double sensitivity, out List<Point> curve, out double rms, out Point vertex)
    {
        curve = new List<Point>();
        rms = double.MaxValue;
        vertex = new Point();
        int n = pts.Count;

        double uMin = double.MaxValue, uMax = double.MinValue;
        double vMin = double.MaxValue, vMax = double.MinValue;
        foreach (var p in pts)
        {
            double u = swapXY ? p.Y : p.X;
            double v = swapXY ? p.X : p.Y;
            if (u < uMin) uMin = u;
            if (u > uMax) uMax = u;
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;
        }

        double uSpan = uMax - uMin;
        double vSpan = vMax - vMin;
        if (uSpan < 12 || vSpan < 14) return false;
        double uMid = (uMin + uMax) * 0.5;
        double uHalf = uSpan * 0.5;

        double s0 = n, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
        double t0 = 0, t1 = 0, t2 = 0;

        foreach (var p in pts)
        {
            double u = ((swapXY ? p.Y : p.X) - uMid) / uHalf;
            double v = swapXY ? p.X : p.Y;
            double u2 = u * u;
            s1 += u;
            s2 += u2;
            s3 += u2 * u;
            s4 += u2 * u2;
            t0 += v;
            t1 += u * v;
            t2 += u2 * v;
        }

        if (!Solve3x3(s4, s3, s2, s3, s2, s1, s2, s1, s0, t2, t1, t0, out double a, out double b, out double c))
            return false;

        if (Math.Abs(a) < vSpan * 0.22)
            return false;

        double sqErr = 0;
        foreach (var p in pts)
        {
            double u = ((swapXY ? p.Y : p.X) - uMid) / uHalf;
            double v = swapXY ? p.X : p.Y;
            double pred = a * u * u + b * u + c;
            double err = v - pred;
            sqErr += err * err;
        }
        rms = Math.Sqrt(sqErr / n);
        if (rms > diag * 0.055 * sensitivity)
            return false;

        double uVertexNorm = Math.Clamp(-b / (2.0 * a), -1.0, 1.0);
        double uVertexReal = uMid + uVertexNorm * uHalf;
        double vVertexReal = a * uVertexNorm * uVertexNorm + b * uVertexNorm + c;
        vertex = swapXY ? new Point(vVertexReal, uVertexReal) : new Point(uVertexReal, vVertexReal);

        double uStart = swapXY ? pts[0].Y : pts[0].X;
        double uEnd = swapXY ? pts[^1].Y : pts[^1].X;
        const int steps = 52;
        for (int i = 0; i <= steps; i++)
        {
            double frac = (double)i / steps;
            double uReal = uStart + (uEnd - uStart) * frac;
            double uNorm = (uReal - uMid) / uHalf;
            double vReal = a * uNorm * uNorm + b * uNorm + c;
            curve.Add(swapXY ? new Point(vReal, uReal) : new Point(uReal, vReal));
        }

        return true;
    }

    private static bool Solve3x3(
        double a11, double a12, double a13,
        double a21, double a22, double a23,
        double a31, double a32, double a33,
        double b1, double b2, double b3,
        out double x1, out double x2, out double x3)
    {
        static double Det(double m11, double m12, double m13, double m21, double m22, double m23, double m31, double m32, double m33) =>
            m11 * (m22 * m33 - m23 * m32) - m12 * (m21 * m33 - m23 * m31) + m13 * (m21 * m32 - m22 * m31);

        double d = Det(a11, a12, a13, a21, a22, a23, a31, a32, a33);
        if (Math.Abs(d) < 1e-8)
        {
            x1 = x2 = x3 = 0;
            return false;
        }

        x1 = Det(b1, a12, a13, b2, a22, a23, b3, a32, a33) / d;
        x2 = Det(a11, b1, a13, a21, b2, a23, a31, b3, a33) / d;
        x3 = Det(a11, a12, b1, a21, a22, b2, a31, a32, b3) / d;
        return true;
    }

    private static double ComputeAverageDistanceToPolyline(List<Point> rawPts, List<Point> poly)
    {
        double sum = 0;
        foreach (var p in rawPts)
        {
            double best = double.MaxValue;
            for (int i = 0; i < poly.Count - 1; i++)
            {
                double d = DistancePointToSegment(p, poly[i], poly[i + 1]);
                if (d < best) best = d;
            }
            sum += best;
        }
        return sum / Math.Max(rawPts.Count, 1);
    }

    /// <summary>
    /// 支持 0° / 45° / 90° / 135° / 180°（所有 45° 倍数角度）自动吸附
    /// </summary>
    private static Point SnapLineEndpoint(Point start, Point end, double angleTolDeg)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4)
            return end;

        double angleDeg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        double nearest45 = Math.Round(angleDeg / 45.0) * 45.0;
        if (Math.Abs(angleDeg - nearest45) <= angleTolDeg)
        {
            double rad = nearest45 * Math.PI / 180.0;
            return new Point(start.X + Math.Cos(rad) * len, start.Y + Math.Sin(rad) * len);
        }

        return end;
    }

    private static List<Point> SnapPolygonEdges(List<Point> verts, bool closed, double angleTolDeg)
    {
        var result = new List<Point>(verts);
        int edgeCount = closed ? result.Count : result.Count - 1;
        for (int i = 0; i < edgeCount; i++)
        {
            int nextIdx = (i + 1) % result.Count;
            Point a = result[i];
            Point b = result[nextIdx];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-4) continue;

            double angleDeg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
            double nearest45 = Math.Round(angleDeg / 45.0) * 45.0;
            if (Math.Abs(angleDeg - nearest45) <= angleTolDeg)
            {
                if (Math.Abs(nearest45 % 180.0) < 1e-3)
                {
                    double midY = (a.Y + b.Y) * 0.5;
                    result[i] = new Point(a.X, midY);
                    result[nextIdx] = new Point(b.X, midY);
                }
                else if (Math.Abs(Math.Abs(nearest45) - 90.0) < 1e-3)
                {
                    double midX = (a.X + b.X) * 0.5;
                    result[i] = new Point(midX, a.Y);
                    result[nextIdx] = new Point(midX, b.Y);
                }
                else
                {
                    // 45° / 135° 斜边吸附
                    double rad = nearest45 * Math.PI / 180.0;
                    Point mid = Midpoint(a, b);
                    Vector half = new(Math.Cos(rad) * len * 0.5, Math.Sin(rad) * len * 0.5);
                    result[i] = mid - half;
                    result[nextIdx] = mid + half;
                }
            }
        }
        return result;
    }

    private static Point ComputeCentroid(List<Point> pts)
    {
        double sx = 0, sy = 0;
        foreach (var p in pts) { sx += p.X; sy += p.Y; }
        return new Point(sx / Math.Max(pts.Count, 1), sy / Math.Max(pts.Count, 1));
    }

    public static List<Point> SimplifyRdp(IReadOnlyList<Point> points, double epsilon)
    {
        int n = points.Count;
        if (n < 3)
        {
            var small = new List<Point>(n);
            for (int i = 0; i < n; i++) small.Add(points[i]);
            return small;
        }

        var keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;

        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, n - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end - start < 2)
                continue;

            Point a = points[start];
            Point b = points[end];
            double maxDist = 0;
            int index = start;
            for (int i = start + 1; i < end; i++)
            {
                double d = DistancePointToSegment(points[i], a, b);
                if (d > maxDist)
                {
                    maxDist = d;
                    index = i;
                }
            }

            if (maxDist > epsilon && index > start && index < end)
            {
                keep[index] = true;
                stack.Push((start, index));
                stack.Push((index, end));
            }
        }

        var result = new List<Point>(n);
        for (int i = 0; i < n; i++)
        {
            if (keep[i])
                result.Add(points[i]);
        }
        return result;
    }

    #endregion

    #region 6. 精准矢量切分擦除 & 整笔命中检测

    private static Geometry BuildEraserCapsuleGeometry(Point p0, Point p1, double radius)
    {
        double r = Math.Max(1.0, radius);
        double dx = p1.X - p0.X;
        double dy = p1.Y - p0.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.5)
        {
            var ell = new EllipseGeometry(p0, r, r);
            ell.Freeze();
            return ell;
        }

        double nx = -dy / len * r;
        double ny = dx / len * r;
        var sg = new StreamGeometry();
        using (var ctx = sg.Open())
        {
            Point a = new(p0.X + nx, p0.Y + ny);
            Point b = new(p1.X + nx, p1.Y + ny);
            Point c = new(p1.X - nx, p1.Y - ny);
            Point d = new(p0.X - nx, p0.Y - ny);
            ctx.BeginFigure(a, isFilled: true, isClosed: true);
            ctx.LineTo(b, true, false);
            ctx.ArcTo(c, new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(d, true, false);
            ctx.ArcTo(a, new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
        }
        sg.Freeze();
        return sg;
    }

    private static Geometry BuildEraserRectSweepGeometry(Point p0, Point p1, double halfW, double halfH)
    {
        double hw = Math.Max(1.0, halfW);
        double hh = Math.Max(1.0, halfH);
        double dx = p1.X - p0.X;
        double dy = p1.Y - p0.Y;
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5)
        {
            var rect = new RectangleGeometry(new Rect(p0.X - hw, p0.Y - hh, hw * 2.0, hh * 2.0), Math.Min(hw, hh) * 0.28, Math.Min(hw, hh) * 0.28);
            rect.Freeze();
            return rect;
        }

        // Minkowski sum of segment (p0, p1) and axis-aligned rectangle [-hw..hw] × [-hh..hh]
        Point a = dx >= 0 ? p0 : p1;
        Point b = dx >= 0 ? p1 : p0;
        var sg = new StreamGeometry();
        using (var ctx = sg.Open())
        {
            if (b.Y >= a.Y)
            {
                ctx.BeginFigure(new Point(a.X - hw, a.Y - hh), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(a.X + hw, a.Y - hh), true, false);
                ctx.LineTo(new Point(b.X + hw, b.Y - hh), true, false);
                ctx.LineTo(new Point(b.X + hw, b.Y + hh), true, false);
                ctx.LineTo(new Point(b.X - hw, b.Y + hh), true, false);
                ctx.LineTo(new Point(a.X - hw, a.Y + hh), true, false);
            }
            else
            {
                ctx.BeginFigure(new Point(a.X - hw, a.Y - hh), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(b.X - hw, b.Y - hh), true, false);
                ctx.LineTo(new Point(b.X + hw, b.Y - hh), true, false);
                ctx.LineTo(new Point(b.X + hw, b.Y + hh), true, false);
                ctx.LineTo(new Point(a.X + hw, a.Y + hh), true, false);
                ctx.LineTo(new Point(a.X - hw, a.Y + hh), true, false);
            }
        }
        sg.Freeze();
        return sg;
    }

    public static bool ApplyVectorSplitErase(List<InkStrokeData> strokes, Point p0, Point p1, double eraserRadius, bool isRectangular = false)
    {
        double halfW = isRectangular ? eraserRadius * 0.725 : eraserRadius;
        double halfH = isRectangular ? eraserRadius * 1.075 : eraserRadius;
        double eMinX = Math.Min(p0.X, p1.X) - halfW;
        double eMaxX = Math.Max(p0.X, p1.X) + halfW;
        double eMinY = Math.Min(p0.Y, p1.Y) - halfH;
        double eMaxY = Math.Max(p0.Y, p1.Y) + halfH;

        bool changed = false;
        var nextStrokes = new List<InkStrokeData>(strokes.Count);
        Geometry? eraserGeo = null;
        Geometry GetEraserGeo() => eraserGeo ??= isRectangular
            ? BuildEraserRectSweepGeometry(p0, p1, halfW, halfH)
            : BuildEraserCapsuleGeometry(p0, p1, eraserRadius);

        foreach (var stroke in strokes)
        {
            double pad = (stroke.IsShape && stroke.ShapeMode == ToolMode.ShapeAxes && !stroke.IsVectorCarved) ? 42.0 : 0.0;
            if (stroke.ShapeMode == ToolMode.StickerImage ||
                stroke.Bounds.IsEmpty ||
                stroke.Bounds.Right < eMinX - pad || stroke.Bounds.Left > eMaxX + pad ||
                stroke.Bounds.Bottom < eMinY - pad || stroke.Bounds.Top > eMaxY + pad)
            {
                nextStrokes.Add(stroke);
                continue;
            }

            // 坐标系 / 函数曲线支持精准局部擦除：先把可见描边、刻度、数字与符号转成实心矢量轮廓，再做布尔切削。
            if (stroke.IsShape && stroke.ShapeMode is ToolMode.CustomFunction or ToolMode.ShapeAxes)
            {
                eraserGeo = GetEraserGeo();
                Geometry? inkOutline = stroke.IsVectorCarved
                    ? stroke.CachedGeometry
                    : BuildCarvedInkOutline(stroke, strokes);
                if (inkOutline == null || inkOutline.FillContainsWithDetail(eraserGeo) == IntersectionDetail.Empty)
                {
                    nextStrokes.Add(stroke);
                    continue;
                }
                Geometry diff = Geometry.Combine(inkOutline, eraserGeo, GeometryCombineMode.Exclude, null, 0.25, ToleranceType.Absolute);
                changed = true;
                if (diff.IsEmpty() || diff.Bounds.IsEmpty || diff.GetArea(0.3, ToleranceType.Absolute) < 0.5)
                    continue;
                diff.Freeze();
                var carvedShape = CloneStroke(stroke);
                carvedShape.CachedGeometry = diff;
                carvedShape.Bounds = diff.Bounds;
                carvedShape.IsVectorCarved = true;
                // 只保存切削后的实心轮廓，避免归档恢复时又从原始表达式/坐标轴重建整条曲线。
                carvedShape.RawPoints.Clear();
                carvedShape.SmoothedPoints = new List<InkSamplePoint>();
                carvedShape.CustomPathPoints = null;
                nextStrokes.Add(carvedShape);
                continue;
            }

            // 其它几何图形仍采用整条命中擦除（防止快划跨过图形）
            if (stroke.IsShape)
            {
                if (HitTestStrokeSegment(stroke, p0, p1, eraserRadius))
                    changed = true;
                else
                    nextStrokes.Add(stroke);
                continue;
            }

            // 直接对已落笔几何执行布尔减法擦除：绝对不重算笔迹、不改变未擦除区域的形状
            if (stroke.CachedGeometry != null)
            {
                eraserGeo = GetEraserGeo();
                if (stroke.CachedGeometry.FillContainsWithDetail(eraserGeo) == IntersectionDetail.Empty)
                {
                    nextStrokes.Add(stroke);
                    continue;
                }

                var diff = Geometry.Combine(stroke.CachedGeometry, eraserGeo, GeometryCombineMode.Exclude, null, 0.35, ToleranceType.Absolute);
                changed = true;
                if (diff.IsEmpty() || diff.Bounds.IsEmpty || diff.GetArea(0.5, ToleranceType.Absolute) < 1.0)
                    continue;

                diff.Freeze();
                var carved = new InkStrokeData
                {
                    Color = stroke.Color,
                    BaseThickness = stroke.BaseThickness,
                    PenStyle = stroke.PenStyle,
                    ShapeMode = stroke.ShapeMode,
                    HighlighterAlpha = stroke.HighlighterAlpha,
                    IsTapeRevealed = stroke.IsTapeRevealed,
                    CurveConfig = stroke.CurveConfig.Clone(),
                    SmoothedPoints = stroke.SmoothedPoints,
                    CachedGeometry = diff,
                    Bounds = diff.Bounds,
                    IsFinalized = true
                };
                nextStrokes.Add(carved);
                continue;
            }

            nextStrokes.Add(stroke);
        }

        if (changed)
        {
            strokes.Clear();
            strokes.AddRange(nextStrokes);
        }

        return changed;
    }

    /// <summary>把开放骨架几何（函数曲线/坐标轴）按绘制笔宽扩成实心轮廓，供精准橡皮逐段布尔切削；不改变未擦区域。</summary>
    private static Geometry? BuildCarvedInkOutline(InkStrokeData stroke, IReadOnlyList<InkStrokeData>? allStrokes = null)
    {
        if (stroke.CachedGeometry == null)
            return null;
        try
        {
            var pen = new Pen(Brushes.Black, Math.Max(0.8, stroke.BaseThickness))
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();

            if (stroke.ShapeMode != ToolMode.ShapeAxes)
            {
                var widened = stroke.CachedGeometry.GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
                if (widened == null || widened.IsEmpty())
                    return null;
                widened.Freeze();
                return widened;
            }

            // 坐标系：合并轴线、箭头、刻度线以及 O / x / y / 刻度数字，确保橡皮可擦除任意可见元素
            var rAxes = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            if (rAxes.Width < 10 || rAxes.Height < 10)
                rAxes = stroke.Bounds;
            Point origin = new(
                rAxes.Left + rAxes.Width * Math.Clamp(stroke.AxesOriginRatioX, 0.08, 0.92),
                rAxes.Top + rAxes.Height * Math.Clamp(stroke.AxesOriginRatioY, 0.08, 0.92));

            Geometry axesBase = stroke.CachedGeometry;
            if (stroke.AxesTickMode == AxesTickMode.UnitAndKey && stroke.AxesPxPerUnit > 2.0 && rAxes.Width >= 10 && rAxes.Height >= 10)
                axesBase = Dialogs.FunctionPlotWindow.BuildAxesGeometry(rAxes, origin, stroke.AxesPxPerUnit, 12, stroke.AxesTickMode);

            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            var widenedAxes = axesBase.GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
            if (widenedAxes != null && !widenedAxes.IsEmpty())
                group.Children.Add(widenedAxes);

            var typeface = new Typeface(new FontFamily("Times New Roman"), FontStyles.Italic, FontWeights.SemiBold, FontStretches.Normal);
            static FormattedText MakeFt(string text, Typeface tf, double size) =>
                new(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, Brushes.Black, 1.0);

            double fontSize = Math.Clamp(14.5 + stroke.BaseThickness * 1.1, 15.0, 26.0);
            double tickFont = Math.Clamp(11.0 + stroke.BaseThickness * 0.65, 11.5, 19.0);
            IReadOnlyList<AxisSmartTickLabel> smartTickLabels = allStrokes != null
                ? AxisSmartAnnotationEngine.Analyze(stroke, allStrokes)
                : Array.Empty<AxisSmartTickLabel>();
            bool hasSmartTicks = smartTickLabels.Count > 0;

            if (stroke.ShowCircleCenterO)
            {
                double dotR = Math.Clamp(stroke.BaseThickness * 0.72, 2.8, 5.2);
                group.Children.Add(new EllipseGeometry(origin, dotR, dotR));
                var ftO = MakeFt("O", typeface, fontSize);
                group.Children.Add(ftO.BuildGeometry(new Point(origin.X - ftO.Width - dotR - 4.0, origin.Y + 2.0)));
            }

            if (stroke.ShowAxesPositiveDirection)
            {
                var ftX = MakeFt("x", typeface, fontSize);
                group.Children.Add(ftX.BuildGeometry(new Point(rAxes.Right - ftX.Width - 6.0, origin.Y + 5.0)));
                var ftY = MakeFt("y", typeface, fontSize);
                group.Children.Add(ftY.BuildGeometry(new Point(origin.X + 8.0, rAxes.Top + 2.0)));
            }

            if (hasSmartTicks)
            {
                const double tickHalf = 5.0;
                foreach (var label in smartTickLabels)
                {
                    var formulaGeo = MathFormulaEngine.BuildGeometry(label.Text, label.Bounds.TopLeft, tickFont);
                    if (formulaGeo != null && !formulaGeo.IsEmpty())
                        group.Children.Add(formulaGeo);
                    if (Math.Abs(label.Value - 1.0) >= 1e-7)
                    {
                        LineGeometry tickLine = label.Axis == AxisSmartAxis.X
                            ? new LineGeometry(
                                new Point(label.Bounds.Left + label.Bounds.Width * 0.5, origin.Y - tickHalf),
                                new Point(label.Bounds.Left + label.Bounds.Width * 0.5, origin.Y + tickHalf))
                            : new LineGeometry(
                                new Point(origin.X - tickHalf, label.Bounds.Top + label.Bounds.Height * 0.5),
                                new Point(origin.X + tickHalf, label.Bounds.Top + label.Bounds.Height * 0.5));
                        var wTick = tickLine.GetWidenedPathGeometry(pen, 0.12, ToleranceType.Absolute);
                        if (wTick != null && !wTick.IsEmpty())
                            group.Children.Add(wTick);
                    }
                }
            }
            else if (stroke.AxesTickMode != AxesTickMode.None && stroke.AxesPxPerUnit > 2.0)
            {
                double effectivePpu = stroke.AxesPxPerUnit;
                double lastDrawnX = double.NegativeInfinity;
                foreach (int n in Dialogs.FunctionPlotWindow.EnumerateAxisTickValues(rAxes.Left + 16, rAxes.Right - 22, origin.X, effectivePpu, stroke.AxesTickMode, positiveIsUp: false))
                {
                    double tx = origin.X + n * effectivePpu;
                    if (Math.Abs(tx - origin.X) < 12.0 || (tx - lastDrawnX) < 18.0 && Math.Abs(n) != 1)
                        continue;
                    var ftNum = MakeFt(n.ToString(System.Globalization.CultureInfo.InvariantCulture), typeface, tickFont);
                    group.Children.Add(ftNum.BuildGeometry(new Point(tx - ftNum.Width * 0.5, origin.Y + 6.0)));
                    lastDrawnX = tx;
                }

                double lastDrawnY = double.PositiveInfinity;
                foreach (int n in Dialogs.FunctionPlotWindow.EnumerateAxisTickValues(rAxes.Top + 22, rAxes.Bottom - 14, origin.Y, effectivePpu, stroke.AxesTickMode, positiveIsUp: true))
                {
                    double ty = origin.Y - n * effectivePpu;
                    if (Math.Abs(ty - origin.Y) < 12.0 || (lastDrawnY - ty) < 16.0 && Math.Abs(n) != 1)
                        continue;
                    var ftNum = MakeFt(n.ToString(System.Globalization.CultureInfo.InvariantCulture), typeface, tickFont);
                    group.Children.Add(ftNum.BuildGeometry(new Point(origin.X - ftNum.Width - 7.0, ty - ftNum.Height * 0.5)));
                    lastDrawnY = ty;
                }
            }

            if (group.Children.Count == 0)
                return null;
            var combined = Geometry.Combine(group, Geometry.Empty, GeometryCombineMode.Union, null, 0.25, ToleranceType.Absolute);
            if (combined == null || combined.IsEmpty())
                return null;
            combined.Freeze();
            return combined;
        }
        catch
        {
            return null;
        }
    }

    public static bool HitTestStrokeSegment(InkStrokeData stroke, Point p0, Point p1, double eraserRadius)
    {
        if (stroke.Bounds.IsEmpty)
            return false;

        double segMinX = Math.Min(p0.X, p1.X) - eraserRadius;
        double segMaxX = Math.Max(p0.X, p1.X) + eraserRadius;
        double segMinY = Math.Min(p0.Y, p1.Y) - eraserRadius;
        double segMaxY = Math.Max(p0.Y, p1.Y) + eraserRadius;
        if (stroke.Bounds.Right < segMinX || stroke.Bounds.Left > segMaxX ||
            stroke.Bounds.Bottom < segMinY || stroke.Bounds.Top > segMaxY)
            return false;

        if (stroke.IsShape && stroke.CachedGeometry != null)
        {
            var hitPen = new Pen(Brushes.Black, stroke.BaseThickness + eraserRadius * 2.0);
            double dist = Distance(p0, p1);
            int samples = Math.Max(1, (int)Math.Ceiling(dist / Math.Max(4.0, eraserRadius * 0.5)));
            samples = Math.Min(samples, 48);
            for (int s = 0; s <= samples; s++)
            {
                double t = (double)s / samples;
                Point pt = new(p0.X + (p1.X - p0.X) * t, p0.Y + (p1.Y - p0.Y) * t);
                if (stroke.CachedGeometry.StrokeContains(hitPen, pt))
                    return true;
            }
            return false;
        }

        // 已落笔笔迹优先直接用最终几何体命中检测，确保与屏幕所见（含局部擦除后的形态）1:1 一致
        if (stroke.CachedGeometry != null)
        {
            var eraserGeo = BuildEraserCapsuleGeometry(p0, p1, eraserRadius);
            return stroke.CachedGeometry.FillContainsWithDetail(eraserGeo) != IntersectionDetail.Empty;
        }

        var pts = stroke.SmoothedPoints.Count > 0 ? stroke.SmoothedPoints : stroke.RawPoints;
        if (pts.Count == 0)
            return false;
        if (pts.Count == 1)
            return DistancePointToSegment(pts[0].Position, p0, p1) <= pts[0].Radius + eraserRadius;

        for (int i = 0; i < pts.Count - 1; i++)
        {
            double threshold = Math.Max(pts[i].Radius, pts[i + 1].Radius) + eraserRadius;
            if (DistanceSegmentToSegment(pts[i].Position, pts[i + 1].Position, p0, p1) <= threshold)
                return true;
        }
        return false;
    }

    public static bool HitTestStroke(InkStrokeData stroke, Point eraserPos, double eraserRadius)
    {
        if (stroke.Bounds.IsEmpty)
            return false;

        var expanded = stroke.Bounds;
        expanded.Inflate(eraserRadius, eraserRadius);
        if (!expanded.Contains(eraserPos))
            return false;

        if (stroke.IsShape && stroke.CachedGeometry != null)
        {
            var hitPen = new Pen(Brushes.Black, stroke.BaseThickness + eraserRadius * 2.0);
            return stroke.CachedGeometry.StrokeContains(hitPen, eraserPos);
        }

        var pts = stroke.SmoothedPoints.Count > 0 ? stroke.SmoothedPoints : stroke.RawPoints;
        if (pts.Count == 0)
            return false;

        if (pts.Count == 1)
            return Distance(pts[0].Position, eraserPos) <= pts[0].Radius + eraserRadius;

        for (int i = 0; i < pts.Count - 1; i++)
        {
            double threshold = Math.Max(pts[i].Radius, pts[i + 1].Radius) + eraserRadius;
            if (DistancePointToSegment(eraserPos, pts[i].Position, pts[i + 1].Position) <= threshold)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 射线法判断点是否在套索多边形内
    /// </summary>
    public static bool IsPointInPolygon(Point pt, List<Point> polygon)
    {
        if (polygon.Count < 3) return false;
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var pi = polygon[i];
            var pj = polygon[j];
            bool intersect = ((pi.Y > pt.Y) != (pj.Y > pt.Y)) &&
                             (pt.X < (pj.X - pi.X) * (pt.Y - pi.Y) / ((pj.Y - pi.Y) + 1e-9) + pi.X);
            if (intersect) inside = !inside;
        }
        return inside;
    }

    /// <summary>
    /// 平移单条笔迹或图形（供套索拖动使用）
    /// </summary>
    /// <summary>
    /// 检测手绘笔迹是否为「涂抹清除（Scribble to Erase）」手势：
    /// 至少 3 次大幅往返折返（>=110°）且局部路径密度足够高，并命中的已有笔迹列表
    /// </summary>
    public static List<InkStrokeData> DetectScribbleEraseTargets(
        InkStrokeData scribble,
        IReadOnlyList<InkStrokeData> existingStrokes,
        int requiredReversals = 6)
    {
        var hits = new List<InkStrokeData>();
        if (scribble.IsShape || scribble.PenStyle == PenStyle.Laser || scribble.PenStyle == PenStyle.Tape || existingStrokes.Count == 0)
            return hits;

        int minRev = Math.Clamp(requiredReversals, 2, 12);
        var raw = scribble.RawPoints;
        if (raw.Count < Math.Max(10, minRev * 3))
            return hits;

        // 1. 按 10px 步长抽稀轨迹并计算总路程与往返折返次数
        var simplified = new List<Point> { raw[0].Position };
        double totalLen = 0;
        for (int i = 1; i < raw.Count; i++)
        {
            double d = Distance(simplified[^1], raw[i].Position);
            if (d >= 10.0)
            {
                totalLen += d;
                simplified.Add(raw[i].Position);
            }
        }
        if (simplified.Count < minRev + 2 || totalLen < 120.0)
            return hits;

        Rect bounds = new Rect(simplified[0], simplified[0]);
        for (int i = 1; i < simplified.Count; i++)
            bounds.Union(simplified[i]);

        double maxDim = Math.Max(bounds.Width, bounds.Height);
        if (maxDim < 22.0)
            return hits;

        // 密集往返涂抹特征：总路程 / 包围盒最大边 >= 阈值
        double minRatio = Math.Clamp(minRev * 0.62, 2.2, 5.0);
        if (totalLen / maxDim < minRatio)
            return hits;

        int reversals = 0;
        Vector prevDir = new(0, 0);
        for (int i = 1; i < simplified.Count; i++)
        {
            Vector seg = simplified[i] - simplified[i - 1];
            if (seg.Length < 10.0) continue;
            seg.Normalize();
            if (prevDir.Length > 0.5)
            {
                double dot = prevDir.X * seg.X + prevDir.Y * seg.Y;
                if (dot < -0.35) // 折返角度 > ~110°
                {
                    reversals++;
                    prevDir = seg;
                }
                else if (dot > 0.65)
                {
                    prevDir = seg;
                }
            }
            else
            {
                prevDir = seg;
            }
        }

        if (reversals < minRev)
            return hits;

        // 2. 检查涂抹区域是否与已有笔迹实际相交
        if (bounds.IsEmpty)
            return hits;
        Rect hitBounds = bounds;
        hitBounds.Inflate(10, 10);
        foreach (var target in existingStrokes)
        {
            if (target.Bounds.IsEmpty || !target.Bounds.IntersectsWith(hitBounds))
                continue;

            bool overlapped = false;
            var pts = target.SmoothedPoints.Count > 0 ? target.SmoothedPoints : target.RawPoints;
            if (pts.Count > 0)
            {
                for (int i = 0; i < pts.Count; i++)
                {
                    if (hitBounds.Contains(pts[i].Position))
                    {
                        overlapped = true;
                        break;
                    }
                }
            }
            else
            {
                overlapped = true;
            }

            if (overlapped)
                hits.Add(target);
        }

        return hits;
    }

    public static void TranslateStroke(InkStrokeData stroke, Vector delta)
    {
        if (Math.Abs(delta.X) < 1e-6 && Math.Abs(delta.Y) < 1e-6)
            return;

        for (int i = 0; i < stroke.RawPoints.Count; i++)
            stroke.RawPoints[i] = stroke.RawPoints[i] with { Position = stroke.RawPoints[i].Position + delta };

        for (int i = 0; i < stroke.SmoothedPoints.Count; i++)
            stroke.SmoothedPoints[i] = stroke.SmoothedPoints[i] with { Position = stroke.SmoothedPoints[i].Position + delta };

        stroke.ShapeStart += delta;
        stroke.ShapeEnd += delta;
        stroke.RecognizedCenter += delta;

        if (stroke.CustomPathPoints != null)
        {
            for (int i = 0; i < stroke.CustomPathPoints.Count; i++)
                stroke.CustomPathPoints[i] += delta;
        }

        if (stroke.RecognizedBasePoints != null)
        {
            for (int i = 0; i < stroke.RecognizedBasePoints.Count; i++)
                stroke.RecognizedBasePoints[i] += delta;
        }

        if (stroke.CachedGeometry != null)
        {
            var cloned = stroke.CachedGeometry.Clone();
            Matrix existing = cloned.Transform?.Value ?? Matrix.Identity;
            existing.Translate(delta.X, delta.Y);
            cloned.Transform = new MatrixTransform(existing);
            cloned.Freeze();
            stroke.CachedGeometry = cloned;
            if (!stroke.Bounds.IsEmpty)
            {
                stroke.Bounds = new Rect(
                    stroke.Bounds.X + delta.X,
                    stroke.Bounds.Y + delta.Y,
                    stroke.Bounds.Width,
                    stroke.Bounds.Height);
            }
            else
            {
                stroke.Bounds = cloned.Bounds;
            }
        }
    }

    /// <summary>
    /// 对单条笔迹或图形施加仿射矩阵变换（用于套索 9 点缩放与旋转）
    /// </summary>
    public static void TransformStroke(InkStrokeData stroke, Matrix matrix)
    {
        if (matrix.IsIdentity)
            return;

        if (stroke.ShapeMode == ToolMode.StickerImage)
        {
            var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            Point oldCenter = new(r.Left + r.Width * 0.5, r.Top + r.Height * 0.5);
            Point newCenter = matrix.Transform(oldCenter);
            double sx, sy, rotDelta;
            if (Math.Abs(matrix.M12) < 1e-4 && Math.Abs(matrix.M21) < 1e-4)
            {
                sx = Math.Abs(matrix.M11);
                sy = Math.Abs(matrix.M22);
                rotDelta = 0;
                if (matrix.M11 < 0) stroke.StickerFlipX = !stroke.StickerFlipX;
                if (matrix.M22 < 0) stroke.StickerFlipY = !stroke.StickerFlipY;
            }
            else
            {
                double stickerDet = matrix.M11 * matrix.M22 - matrix.M12 * matrix.M21;
                sx = Math.Sqrt(matrix.M11 * matrix.M11 + matrix.M12 * matrix.M12);
                sy = Math.Sqrt(matrix.M21 * matrix.M21 + matrix.M22 * matrix.M22);
                rotDelta = Math.Atan2(matrix.M12, matrix.M11) * 180.0 / Math.PI;
                if (stickerDet < 0) stroke.StickerFlipX = !stroke.StickerFlipX;
            }
            double newW = Math.Max(16.0, r.Width * sx);
            double newH = Math.Max(16.0, r.Height * sy);
            stroke.ShapeStart = new Point(newCenter.X - newW * 0.5, newCenter.Y - newH * 0.5);
            stroke.ShapeEnd = new Point(newCenter.X + newW * 0.5, newCenter.Y + newH * 0.5);
            stroke.StickerRotationDeg = (stroke.StickerRotationDeg + rotDelta) % 360.0;
            RebuildShapeGeometry(stroke);
            return;
        }

        double det = Math.Abs(matrix.M11 * matrix.M22 - matrix.M12 * matrix.M21);
        double avgScale = Math.Sqrt(Math.Max(0.01, det));
        stroke.BaseThickness = Math.Clamp(stroke.BaseThickness * avgScale, 0.3, 96.0);

        for (int i = 0; i < stroke.RawPoints.Count; i++)
            stroke.RawPoints[i] = stroke.RawPoints[i] with
            {
                Position = matrix.Transform(stroke.RawPoints[i].Position),
                Radius = stroke.RawPoints[i].Radius * avgScale
            };

        for (int i = 0; i < stroke.SmoothedPoints.Count; i++)
            stroke.SmoothedPoints[i] = stroke.SmoothedPoints[i] with
            {
                Position = matrix.Transform(stroke.SmoothedPoints[i].Position),
                Radius = stroke.SmoothedPoints[i].Radius * avgScale
            };

        stroke.ShapeStart = matrix.Transform(stroke.ShapeStart);
        stroke.ShapeEnd = matrix.Transform(stroke.ShapeEnd);
        stroke.RecognizedCenter = matrix.Transform(stroke.RecognizedCenter);
        if (stroke.ShapeMode == ToolMode.ShapeCuboid && stroke.HasCustomCuboidDepth)
        {
            var depthVec = new Vector(stroke.CuboidDepthX, stroke.CuboidDepthY);
            var transformed = matrix.Transform(depthVec);
            stroke.CuboidDepthX = transformed.X;
            stroke.CuboidDepthY = transformed.Y;
        }

        if (stroke.CustomPathPoints != null)
        {
            for (int i = 0; i < stroke.CustomPathPoints.Count; i++)
                stroke.CustomPathPoints[i] = matrix.Transform(stroke.CustomPathPoints[i]);
        }

        if (stroke.RecognizedBasePoints != null)
        {
            for (int i = 0; i < stroke.RecognizedBasePoints.Count; i++)
                stroke.RecognizedBasePoints[i] = matrix.Transform(stroke.RecognizedBasePoints[i]);
        }

        if (stroke.CachedGeometry != null)
        {
            var cloned = stroke.CachedGeometry.Clone();
            Matrix existing = cloned.Transform?.Value ?? Matrix.Identity;
            existing.Append(matrix);
            cloned.Transform = new MatrixTransform(existing);
            cloned.Freeze();
            stroke.CachedGeometry = cloned;
            var b = cloned.Bounds;
            if (stroke.IsShape && !b.IsEmpty)
                b.Inflate(stroke.BaseThickness * 0.5 + 4, stroke.BaseThickness * 0.5 + 4);
            stroke.Bounds = b;
        }
    }

    /// <summary>
    /// 深拷贝一条笔迹（供套索复制使用）
    /// </summary>
    public static InkStrokeData CloneStroke(InkStrokeData src)
    {
        var copy = new InkStrokeData
        {
            Color = src.Color,
            BaseThickness = src.BaseThickness,
            PenStyle = src.PenStyle,
            ShapeMode = src.ShapeMode,
            CurveConfig = src.CurveConfig.Clone(),
            FilteredVelocity = src.FilteredVelocity,
            EndDwellMs = src.EndDwellMs,
            EnableDwellTaperShorten = src.EnableDwellTaperShorten,
            DwellTaperSensitivity = src.DwellTaperSensitivity,
            ShapeStart = src.ShapeStart,
            ShapeEnd = src.ShapeEnd,
            IsCustomPathClosed = src.IsCustomPathClosed,
            IsRecognizedByHold = src.IsRecognizedByHold,
            IsRecognizedPerfectCircle = src.IsRecognizedPerfectCircle,
            ShowCircleCenterO = src.ShowCircleCenterO,
            ShowAxesPositiveDirection = src.ShowAxesPositiveDirection,
            AxesTickMode = src.AxesTickMode,
            AxesPxPerUnit = src.AxesPxPerUnit,
            FunctionExpression = src.FunctionExpression,
            AxesOriginRatioX = src.AxesOriginRatioX,
            AxesOriginRatioY = src.AxesOriginRatioY,
            HasCustomCuboidDepth = src.HasCustomCuboidDepth,
            CuboidDepthX = src.CuboidDepthX,
            CuboidDepthY = src.CuboidDepthY,
            AxesXMin = src.AxesXMin,
            AxesXMax = src.AxesXMax,
            AxesYMin = src.AxesYMin,
            AxesYMax = src.AxesYMax,
            FillColor = src.FillColor,
            FillAlpha = src.FillAlpha,
            HighlighterAlpha = src.HighlighterAlpha,
            IsTapeRevealed = src.IsTapeRevealed,
            StickerImage = src.StickerImage,
            StickerRotationDeg = src.StickerRotationDeg,
            StickerFlipX = src.StickerFlipX,
            StickerFlipY = src.StickerFlipY,
            IsRecognizedRegularPolygon = src.IsRecognizedRegularPolygon,
            IsRecognizedRectangle = src.IsRecognizedRectangle,
            IsRecognizedDiamond = src.IsRecognizedDiamond,
            RecognizedActiveVertexIndex = src.RecognizedActiveVertexIndex,
            RecognizedAnchorCorner = src.RecognizedAnchorCorner,
            RecognizedCenter = src.RecognizedCenter,
            RecognizedDragOrigin = src.RecognizedDragOrigin,
            RecognizedBaseRect = src.RecognizedBaseRect,
            IsFinalized = src.IsFinalized,
            Bounds = src.Bounds,
            CachedGeometry = src.CachedGeometry,
            IsVectorCarved = src.IsVectorCarved,
            CachedLaserOuterHaloGeometry = src.CachedLaserOuterHaloGeometry,
            CachedLaserCoreGeometry = src.CachedLaserCoreGeometry,
            CachedLaserCorePointCount = src.CachedLaserCorePointCount
        };
        copy.RawPoints.AddRange(src.RawPoints);
        copy.SmoothedPoints = new List<InkSamplePoint>(src.SmoothedPoints);
        if (src.CustomPathPoints != null)
            copy.CustomPathPoints = new List<Point>(src.CustomPathPoints);
        if (src.RecognizedBasePoints != null)
            copy.RecognizedBasePoints = new List<Point>(src.RecognizedBasePoints);
        return copy;
    }

    /// <summary>
    /// 获取单个几何图形的原生交互控制点（用于套索点选图形后直接拖拽顶点/端点重塑图形）
    /// </summary>
    public static Point[] GetShapeControlPoints(InkStrokeData stroke)
    {
        if (!stroke.IsShape)
            return [];
        // 已局部擦除的坐标系/函数只剩实心轮廓片段，不再提供会重建整条原始几何的顶点手柄。
        if (stroke.IsVectorCarved)
            return [];

        if (stroke.ShapeMode is ToolMode.ShapeLine or ToolMode.ShapeDashedLine or ToolMode.ShapeArrow or ToolMode.ShapeDoubleArrow)
            return [stroke.ShapeStart, stroke.ShapeEnd];

        // 正圆：仅显示圆周上上、右、下、左 4 个点，无外框，拖动永远保持严格正圆！
        if (stroke.ShapeMode == ToolMode.ShapeEllipse && stroke.IsRecognizedPerfectCircle)
        {
            var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            double cx = r.Left + r.Width * 0.5;
            double cy = r.Top + r.Height * 0.5;
            double rad = (r.Width + r.Height) * 0.25;
            return
            [
                new Point(cx, cy - rad), // 0: 上
                new Point(cx + rad, cy), // 1: 右
                new Point(cx, cy + rad), // 2: 下
                new Point(cx - rad, cy)  // 3: 左
            ];
        }

        if (stroke.ShapeMode == ToolMode.ShapeTriangle)
        {
            var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            return
            [
                new Point(r.Left + r.Width * 0.5, r.Top),
                new Point(r.Right, r.Bottom),
                new Point(r.Left, r.Bottom)
            ];
        }

        if (stroke.ShapeMode == ToolMode.ShapeRightTriangle)
        {
            var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            return
            [
                new Point(r.Left, r.Top),
                new Point(r.Left, r.Bottom),
                new Point(r.Right, r.Bottom)
            ];
        }

        if (stroke.ShapeMode == ToolMode.RecognizedParabola && stroke.CustomPathPoints is { Count: >= 3 })
        {
            return
            [
                stroke.CustomPathPoints[0],
                stroke.RecognizedCenter,
                stroke.CustomPathPoints[^1]
            ];
        }

        if (stroke.ShapeMode is ToolMode.RecognizedArc or ToolMode.RecognizedCurve &&
            stroke.RecognizedBasePoints is { Count: >= 3 })
        {
            return stroke.RecognizedBasePoints.ToArray();
        }

        if (stroke.ShapeMode is ToolMode.RecognizedPolygon or ToolMode.RecognizedPolyline &&
            stroke.CustomPathPoints is { Count: >= 2 } &&
            !stroke.IsRecognizedRectangle)
        {
            return stroke.CustomPathPoints.ToArray();
        }

        // 框体类图形（矩形、圆角矩形、椭圆、菱形、五角星、坐标系，以及识别出的标准矩形）：8 个框点控制点
        Rect box = stroke.IsRecognizedRectangle && stroke.CustomPathPoints is { Count: >= 4 }
            ? ComputeBounds(stroke.CustomPathPoints)
            : new Rect(stroke.ShapeStart, stroke.ShapeEnd);
        double mx = box.Left + box.Width * 0.5;
        double my = box.Top + box.Height * 0.5;
        return
        [
            new Point(box.Left, box.Top),      // 0: TL
            new Point(mx, box.Top),            // 1: TC
            new Point(box.Right, box.Top),     // 2: TR
            new Point(box.Right, my),          // 3: MR
            new Point(box.Right, box.Bottom),  // 4: BR
            new Point(mx, box.Bottom),         // 5: BC
            new Point(box.Left, box.Bottom),   // 6: BL
            new Point(box.Left, my)            // 7: ML
        ];
    }

    /// <summary>
    /// 拖动几何图形的指定控制点并实时重建清晰矢量几何（返回翻转后更新的控制点索引）
    /// </summary>
    public static int DragShapeControlPoint(InkStrokeData stroke, int controlIndex, Point newPos, bool snapAxis)
    {
        if (!stroke.IsShape || controlIndex < 0)
            return controlIndex;

        // 1. 直线 / 虚线 / 单向箭头 / 双向箭头：自由拖动任一端点
        if (stroke.ShapeMode is ToolMode.ShapeLine or ToolMode.ShapeDashedLine or ToolMode.ShapeArrow or ToolMode.ShapeDoubleArrow)
        {
            if (controlIndex == 0)
                stroke.ShapeStart = snapAxis ? SnapLineEndpoint(stroke.ShapeEnd, newPos, 5.0) : newPos;
            else
                stroke.ShapeEnd = snapAxis ? SnapLineEndpoint(stroke.ShapeStart, newPos, 5.0) : newPos;
            RebuildShapeGeometry(stroke);
            return controlIndex;
        }

        // 1.5 正圆：圆心固定，圆周严丝合缝穿过手指位置，永远保持严格正圆不变成椭圆！
        if (stroke.ShapeMode == ToolMode.ShapeEllipse && stroke.IsRecognizedPerfectCircle)
        {
            var rBox = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            Point center = new(rBox.Left + rBox.Width * 0.5, rBox.Top + rBox.Height * 0.5);
            double radius = Math.Max(1.0, Distance(center, newPos));
            stroke.ShapeStart = new Point(center.X - radius, center.Y - radius);
            stroke.ShapeEnd = new Point(center.X + radius, center.Y + radius);
            stroke.RecognizedCenter = center;
            stroke.RecognizedBaseRect = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            stroke.IsRecognizedPerfectCircle = true;
            RebuildShapeGeometry(stroke);
            return controlIndex;
        }

        // 2. 工具栏画出的等腰三角形 / 直角三角形：首次拖顶点即升级为自由三顶点多边形，任意塑形！
        if (stroke.ShapeMode is ToolMode.ShapeTriangle or ToolMode.ShapeRightTriangle)
        {
            var verts = GetShapeControlPoints(stroke).ToList();
            stroke.ShapeMode = ToolMode.RecognizedPolygon;
            stroke.IsCustomPathClosed = true;
            stroke.IsRecognizedRectangle = false;
            stroke.IsRecognizedDiamond = false;
            stroke.IsRecognizedRegularPolygon = false;
            stroke.CustomPathPoints = verts;
            if (controlIndex < verts.Count)
                stroke.CustomPathPoints[controlIndex] = newPos;
            RebuildShapeGeometry(stroke);
            return controlIndex;
        }

        // 3. 抛物线：0=左端点，1=抛物线顶点，2=右端点（精确二次贝塞尔穿过三点）
        if (stroke.ShapeMode == ToolMode.RecognizedParabola && stroke.CustomPathPoints is { Count: >= 3 })
        {
            Point p0 = stroke.CustomPathPoints[0];
            Point vertex = stroke.RecognizedCenter;
            Point p2 = stroke.CustomPathPoints[^1];

            if (controlIndex == 0) p0 = newPos;
            else if (controlIndex == 1) { vertex = newPos; stroke.RecognizedCenter = newPos; }
            else p2 = newPos;

            Point ctrl = new(
                2.0 * vertex.X - 0.5 * (p0.X + p2.X),
                2.0 * vertex.Y - 0.5 * (p0.Y + p2.Y));

            const int samples = 36;
            var curve = new List<Point>(samples + 1);
            for (int i = 0; i <= samples; i++)
            {
                double t = i / (double)samples;
                double u = 1.0 - t;
                curve.Add(new Point(
                    u * u * p0.X + 2.0 * u * t * ctrl.X + t * t * p2.X,
                    u * u * p0.Y + 2.0 * u * t * ctrl.Y + t * t * p2.Y));
            }
            stroke.CustomPathPoints = curve;
            stroke.RecognizedBasePoints = new List<Point>(curve);
            RebuildShapeGeometry(stroke);
            return controlIndex;
        }

        // 3.5 圆弧：3 个圆弧控制点（0=起点，1=弧顶弯曲度控制点，2=终点），三点唯一确定精确圆弧！
        if (stroke.ShapeMode == ToolMode.RecognizedArc && stroke.RecognizedBasePoints is { Count: 3 })
        {
            if (controlIndex < 3)
            {
                stroke.RecognizedBasePoints[controlIndex] = newPos;
                stroke.CustomPathPoints = BuildThreePointArcPoints(
                    stroke.RecognizedBasePoints[0],
                    stroke.RecognizedBasePoints[1],
                    stroke.RecognizedBasePoints[2]);
                stroke.RecognizedCenter = stroke.RecognizedBasePoints[1];
                RebuildShapeGeometry(stroke);
            }
            return controlIndex;
        }

        // 3.6 平滑曲线：拖动任意插值控制节点，向心样条曲线实时平滑穿过所有节点（支持开放/封闭曲线）
        if (stroke.ShapeMode == ToolMode.RecognizedCurve && stroke.RecognizedBasePoints is { Count: >= 3 })
        {
            if (controlIndex < stroke.RecognizedBasePoints.Count)
            {
                stroke.RecognizedBasePoints[controlIndex] = newPos;
                stroke.CustomPathPoints = BuildSmoothSplineThroughKnots(stroke.RecognizedBasePoints, stroke.IsCustomPathClosed);
                stroke.RecognizedCenter = ComputeCentroid(stroke.RecognizedBasePoints);
                RebuildShapeGeometry(stroke);
            }
            return controlIndex;
        }

        // 4. 任意多边形 / 折线（非标准矩形）：逐顶点自由拖动
        if (stroke.ShapeMode is ToolMode.RecognizedPolygon or ToolMode.RecognizedPolyline &&
            stroke.CustomPathPoints is { Count: >= 2 } &&
            !stroke.IsRecognizedRectangle)
        {
            if (controlIndex < stroke.CustomPathPoints.Count)
            {
                Point pt = newPos;
                if (snapAxis && stroke.CustomPathPoints.Count >= 2)
                {
                    int prevIdx = (controlIndex - 1 + stroke.CustomPathPoints.Count) % stroke.CustomPathPoints.Count;
                    pt = SnapLineEndpoint(stroke.CustomPathPoints[prevIdx], pt, 4.5);
                }
                stroke.CustomPathPoints[controlIndex] = pt;
                stroke.RecognizedCenter = ComputeCentroid(stroke.CustomPathPoints);
                RebuildShapeGeometry(stroke);
            }
            return controlIndex;
        }

        // 5. 框体类图形（矩形、圆角矩形、椭圆/圆、菱形、五角星、坐标系，及识别标准矩形）：8 点重塑并支持丝滑翻转
        Rect curBox = stroke.IsRecognizedRectangle && stroke.CustomPathPoints is { Count: >= 4 }
            ? ComputeBounds(stroke.CustomPathPoints)
            : new Rect(stroke.ShapeStart, stroke.ShapeEnd);

        double left = curBox.Left;
        double top = curBox.Top;
        double right = curBox.Right;
        double bottom = curBox.Bottom;

        switch (controlIndex)
        {
            case 0: left = newPos.X; top = newPos.Y; break;      // TL
            case 1: top = newPos.Y; break;                       // TC
            case 2: right = newPos.X; top = newPos.Y; break;     // TR
            case 3: right = newPos.X; break;                     // MR
            case 4: right = newPos.X; bottom = newPos.Y; break;  // BR
            case 5: bottom = newPos.Y; break;                    // BC
            case 6: left = newPos.X; bottom = newPos.Y; break;   // BL
            case 7: left = newPos.X; break;                      // ML
        }

        bool flipX = left > right;
        bool flipY = top > bottom;
        int nextIndex = controlIndex;
        if (flipX)
        {
            (left, right) = (right, left);
            nextIndex = nextIndex switch { 0 => 2, 2 => 0, 3 => 7, 7 => 3, 4 => 6, 6 => 4, _ => nextIndex };
        }
        if (flipY)
        {
            (top, bottom) = (bottom, top);
            nextIndex = nextIndex switch { 0 => 6, 6 => 0, 1 => 5, 5 => 1, 2 => 4, 4 => 2, _ => nextIndex };
        }

        if (right - left < 1.0) right = left + 1.0;
        if (bottom - top < 1.0) bottom = top + 1.0;

        stroke.ShapeStart = new Point(left, top);
        stroke.ShapeEnd = new Point(right, bottom);
        stroke.IsRecognizedPerfectCircle = false;
        stroke.RecognizedCenter = new Point((left + right) * 0.5, (top + bottom) * 0.5);
        stroke.RecognizedBaseRect = new Rect(stroke.ShapeStart, stroke.ShapeEnd);

        if (stroke.ShapeMode == ToolMode.CustomFunction && stroke.CachedGeometry != null)
        {
            double sx = (right - left) / Math.Max(1e-3, curBox.Width);
            double sy = (bottom - top) / Math.Max(1e-3, curBox.Height);
            Matrix m = Matrix.Identity;
            m.Translate(-curBox.Left, -curBox.Top);
            m.Scale(flipX ? -sx : sx, flipY ? -sy : sy);
            m.Translate(flipX ? right : left, flipY ? bottom : top);

            var cloned = stroke.CachedGeometry.Clone();
            Matrix existing = cloned.Transform?.Value ?? Matrix.Identity;
            existing.Append(m);
            cloned.Transform = new MatrixTransform(existing);
            cloned.Freeze();
            stroke.CachedGeometry = cloned;
            var b = cloned.Bounds;
            if (!b.IsEmpty)
                b.Inflate(stroke.BaseThickness * 0.5 + 4, stroke.BaseThickness * 0.5 + 4);
            stroke.Bounds = b;
            return nextIndex;
        }

        if (stroke.IsRecognizedRectangle)
        {
            var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            stroke.CustomPathPoints = new List<Point> { r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft };
        }

        RebuildShapeGeometry(stroke);
        return nextIndex;
    }

    private static bool HasSharpInteriorCorners(List<Point> pts, List<Point> poly)
    {
        if (poly.Count < 3 || pts.Count < 7)
            return false;

        int win = Math.Clamp(pts.Count / 14, 2, 6);
        for (int k = 1; k < poly.Count - 1; k++)
        {
            Point corner = poly[k];
            int bestIdx = 0;
            double bestD = double.MaxValue;
            for (int i = 0; i < pts.Count; i++)
            {
                double d = Distance(pts[i], corner);
                if (d < bestD) { bestD = d; bestIdx = i; }
            }

            int iPrev = Math.Max(0, bestIdx - win);
            int iNext = Math.Min(pts.Count - 1, bestIdx + win);
            Vector v1 = pts[bestIdx] - pts[iPrev];
            Vector v2 = pts[iNext] - pts[bestIdx];
            if (v1.Length < 4.0 || v2.Length < 4.0)
                return false;
            v1.Normalize();
            v2.Normalize();
            double dot = Math.Clamp(Vector.Multiply(v1, v2), -1.0, 1.0);
            double turnDeg = Math.Acos(dot) * 180.0 / Math.PI;
            // 若内部折点在局部窗口内转角不足 34°，说明是圆滑过渡曲线而非尖角折线
            if (turnDeg < 34.0)
                return false;
        }
        return true;
    }

    private static bool TryFitCircularArc(
        List<Point> pts,
        double diag,
        double sensitivity,
        out List<Point> threePts,
        out List<Point> sampledArc,
        out double rmsErr)
    {
        threePts = [];
        sampledArc = [];
        rmsErr = double.MaxValue;
        if (pts.Count < 8)
            return false;

        // 中心化 Kåsa 最小二乘拟合圆心与半径
        double mx = 0, my = 0;
        foreach (var p in pts) { mx += p.X; my += p.Y; }
        mx /= pts.Count;
        my /= pts.Count;

        double suu = 0, suv = 0, svv = 0, suuu = 0, svvv = 0, suvv = 0, svuu = 0;
        foreach (var p in pts)
        {
            double u = p.X - mx;
            double v = p.Y - my;
            double uu = u * u;
            double vv = v * v;
            suu += uu;
            suv += u * v;
            svv += vv;
            suuu += uu * u;
            svvv += vv * v;
            suvv += u * vv;
            svuu += v * uu;
        }

        double det = suu * svv - suv * suv;
        if (Math.Abs(det) < 1e-5)
            return false;

        double rhs1 = 0.5 * (suuu + suvv);
        double rhs2 = 0.5 * (svvv + svuu);
        double uc = (rhs1 * svv - rhs2 * suv) / det;
        double vc = (suu * rhs2 - suv * rhs1) / det;
        double cx = mx + uc;
        double cy = my + vc;
        double r = Math.Sqrt(uc * uc + vc * vc + (suu + svv) / pts.Count);

        if (r < diag * 0.26 || r > diag * 3.6)
            return false;

        double sumSq = 0;
        double totalSweep = 0;
        int posSteps = 0, negSteps = 0;
        double prevAng = Math.Atan2(pts[0].Y - cy, pts[0].X - cx);

        for (int i = 0; i < pts.Count; i++)
        {
            double d = Math.Sqrt((pts[i].X - cx) * (pts[i].X - cx) + (pts[i].Y - cy) * (pts[i].Y - cy));
            double err = d - r;
            sumSq += err * err;

            if (i > 0)
            {
                double ang = Math.Atan2(pts[i].Y - cy, pts[i].X - cx);
                double da = ang - prevAng;
                while (da > Math.PI) da -= 2.0 * Math.PI;
                while (da <= -Math.PI) da += 2.0 * Math.PI;
                totalSweep += da;
                if (da > 0.015) posSteps++;
                else if (da < -0.015) negSteps++;
                prevAng = ang;
            }
        }

        rmsErr = Math.Sqrt(sumSq / pts.Count);
        if (rmsErr > diag * 0.028 * sensitivity)
            return false;

        // 排除 S 形反向弯曲，确保圆弧单调旋转且圆心角在 38° ~ 325° 之间
        int totalDirSteps = posSteps + negSteps;
        if (totalDirSteps > 4 && Math.Min(posSteps, negSteps) > totalDirSteps * 0.16)
            return false;

        double sweepDeg = Math.Abs(totalSweep) * 180.0 / Math.PI;
        if (sweepDeg is < 38.0 or > 325.0)
            return false;

        double aStart = Math.Atan2(pts[0].Y - cy, pts[0].X - cx);
        double aMid = aStart + totalSweep * 0.5;
        double aEnd = aStart + totalSweep;

        Point p0 = new(cx + Math.Cos(aStart) * r, cy + Math.Sin(aStart) * r);
        Point pMid = new(cx + Math.Cos(aMid) * r, cy + Math.Sin(aMid) * r);
        Point p2 = new(cx + Math.Cos(aEnd) * r, cy + Math.Sin(aEnd) * r);

        threePts = [p0, pMid, p2];
        sampledArc = BuildThreePointArcPoints(p0, pMid, p2);
        return sampledArc.Count >= 3;
    }

    public static List<Point> BuildThreePointArcPoints(Point p0, Point pMid, Point p2)
    {
        double d = 2.0 * (p0.X * (pMid.Y - p2.Y) + pMid.X * (p2.Y - p0.Y) + p2.X * (p0.Y - pMid.Y));
        if (Math.Abs(d) < 1e-2)
            return [p0, pMid, p2];

        double p0Sq = p0.X * p0.X + p0.Y * p0.Y;
        double pMidSq = pMid.X * pMid.X + pMid.Y * pMid.Y;
        double p2Sq = p2.X * p2.X + p2.Y * p2.Y;

        double cx = (p0Sq * (pMid.Y - p2.Y) + pMidSq * (p2.Y - p0.Y) + p2Sq * (p0.Y - pMid.Y)) / d;
        double cy = (p0Sq * (p2.X - pMid.X) + pMidSq * (p0.X - p2.X) + p2Sq * (pMid.X - p0.X)) / d;
        double r = Math.Sqrt((p0.X - cx) * (p0.X - cx) + (p0.Y - cy) * (p0.Y - cy));

        if (r > 12000.0 || double.IsNaN(r) || double.IsInfinity(r))
            return [p0, pMid, p2];

        static double WrapTwoPi(double a)
        {
            double twoPi = 2.0 * Math.PI;
            a %= twoPi;
            return a < 0 ? a + twoPi : a;
        }

        double a0 = Math.Atan2(p0.Y - cy, p0.X - cx);
        double a1 = Math.Atan2(pMid.Y - cy, pMid.X - cx);
        double a2 = Math.Atan2(p2.Y - cy, p2.X - cx);

        double ccwMid = WrapTwoPi(a1 - a0);
        double ccwEnd = WrapTwoPi(a2 - a0);
        double sweep = ccwMid <= ccwEnd ? ccwEnd : -(2.0 * Math.PI - ccwEnd);

        const int steps = 44;
        var res = new List<Point>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            double ang = a0 + sweep * (i / (double)steps);
            res.Add(new Point(cx + Math.Cos(ang) * r, cy + Math.Sin(ang) * r));
        }
        res[0] = p0;
        res[^1] = p2;
        return res;
    }

    private static bool TryBuildSmoothCurve(
        List<Point> pts,
        double arcLen,
        double chord,
        double diag,
        out List<Point> knots,
        out List<Point> smoothPts,
        out bool isClosed)
    {
        knots = [];
        smoothPts = [];
        isClosed = false;
        if (pts.Count < 8 || arcLen > diag * 4.8)
            return false;

        // 封闭曲线判定：首尾距离较近且总弧长足够长
        bool closedCandidate = chord <= Math.Max(36.0, diag * 0.24) && arcLen >= diag * 1.45;
        if (!closedCandidate && arcLen < chord * 1.04)
            return false;

        // 先做轻度重采样消除局部点簇，检测是否包含涂抹擦除式的急促 140°+ 折返尖刺
        var denoised = SmoothPointsOnly(pts, passes: 10);
        double totalAbsTurnDeg = 0;
        int stride = Math.Max(1, denoised.Count / 28);
        for (int i = stride; i < denoised.Count - stride; i += stride)
        {
            Vector v1 = denoised[i] - denoised[i - stride];
            Vector v2 = denoised[i + stride] - denoised[i];
            if (v1.Length < 2.0 || v2.Length < 2.0) continue;
            v1.Normalize();
            v2.Normalize();
            double turn = Math.Acos(Math.Clamp(Vector.Multiply(v1, v2), -1.0, 1.0)) * 180.0 / Math.PI;
            if (turn > 135.0)
                return false;
            totalAbsTurnDeg += turn;
        }

        if (totalAbsTurnDeg is < 18.0 or > 760.0)
            return false;

        // 按弧长均匀提取插值控制点
        var cum = new double[denoised.Count];
        for (int i = 1; i < denoised.Count; i++)
            cum[i] = cum[i - 1] + Distance(denoised[i - 1], denoised[i]);
        double total = cum[^1];
        if (total < 24.0)
            return false;

        if (closedCandidate)
        {
            isClosed = true;
            int closedKnotCount = Math.Clamp((int)Math.Round(totalAbsTurnDeg / 70.0) + 4, 5, 8);
            knots = new List<Point>(closedKnotCount) { denoised[0] };
            for (int k = 1; k < closedKnotCount; k++)
            {
                double targetLen = total * (k / (double)closedKnotCount);
                int idx = Array.BinarySearch(cum, targetLen);
                idx = Math.Clamp(idx < 0 ? ~idx : idx, 1, denoised.Count - 1);
                double seg = Math.Max(1e-6, cum[idx] - cum[idx - 1]);
                double t = Math.Clamp((targetLen - cum[idx - 1]) / seg, 0.0, 1.0);
                knots.Add(new Point(
                    denoised[idx - 1].X + (denoised[idx].X - denoised[idx - 1].X) * t,
                    denoised[idx - 1].Y + (denoised[idx].Y - denoised[idx - 1].Y) * t));
            }
            smoothPts = BuildSmoothSplineThroughKnots(knots, isClosed: true);
            return smoothPts.Count >= 6;
        }

        int knotCount = Math.Clamp((int)Math.Round(totalAbsTurnDeg / 85.0) + 3, 4, 6);
        knots = new List<Point>(knotCount) { pts[0] };
        for (int k = 1; k < knotCount - 1; k++)
        {
            double targetLen = total * (k / (double)(knotCount - 1));
            int idx = Array.BinarySearch(cum, targetLen);
            idx = Math.Clamp(idx < 0 ? ~idx : idx, 1, denoised.Count - 1);
            double seg = Math.Max(1e-6, cum[idx] - cum[idx - 1]);
            double t = Math.Clamp((targetLen - cum[idx - 1]) / seg, 0.0, 1.0);
            knots.Add(new Point(
                denoised[idx - 1].X + (denoised[idx].X - denoised[idx - 1].X) * t,
                denoised[idx - 1].Y + (denoised[idx].Y - denoised[idx - 1].Y) * t));
        }
        knots.Add(pts[^1]);

        smoothPts = BuildSmoothSplineThroughKnots(knots, isClosed: false);
        return smoothPts.Count >= 4;
    }

    public static List<Point> BuildSmoothSplineThroughKnots(IReadOnlyList<Point> knots, bool isClosed = false)
    {
        if (knots.Count == 0) return [];
        if (knots.Count == 1) return [knots[0]];
        if (knots.Count == 2) return [knots[0], knots[1]];

        int n = knots.Count;
        int spanCount = isClosed ? n : n - 1;
        var res = new List<Point>(spanCount * 18 + 1);
        const int stepsPerSpan = 18;

        static double KnotT(double ti, Point a, Point b) =>
            ti + Math.Sqrt(Math.Max(1.0, Distance(a, b)));

        for (int i = 0; i < spanCount; i++)
        {
            Point p1 = knots[i];
            Point p2 = knots[(i + 1) % n];
            Point p0 = isClosed
                ? knots[(i - 1 + n) % n]
                : (i == 0 ? new Point(2 * p1.X - p2.X, 2 * p1.Y - p2.Y) : knots[i - 1]);
            Point p3 = isClosed
                ? knots[(i + 2) % n]
                : (i + 2 >= n ? new Point(2 * p2.X - p1.X, 2 * p2.Y - p1.Y) : knots[i + 2]);

            double t0 = 0;
            double t1 = KnotT(t0, p0, p1);
            double t2 = KnotT(t1, p1, p2);
            double t3 = KnotT(t2, p2, p3);

            int maxS = (!isClosed && i == spanCount - 1) ? stepsPerSpan : stepsPerSpan - 1;
            for (int s = 0; s <= maxS; s++)
            {
                double t = t1 + (t2 - t1) * (s / (double)stepsPerSpan);
                Point a1 = LerpTime(p0, p1, t0, t1, t);
                Point a2 = LerpTime(p1, p2, t1, t2, t);
                Point a3 = LerpTime(p2, p3, t2, t3, t);
                Point b1 = LerpTime(a1, a2, t0, t2, t);
                Point b2 = LerpTime(a2, a3, t1, t3, t);
                res.Add(LerpTime(b1, b2, t1, t2, t));
            }
        }
        return res;

        static Point LerpTime(Point pa, Point pb, double ta, double tb, double t)
        {
            double span = Math.Max(1e-6, tb - ta);
            double u = (t - ta) / span;
            return new Point(pa.X + (pb.X - pa.X) * u, pa.Y + (pb.Y - pa.Y) * u);
        }
    }

    #endregion

    #region 7. 实时曲线预览样本

    public static Geometry BuildCurvePreviewGeometry(BrushCurveConfig cfg, double width, double height, double baseThickness, PenStyle style = PenStyle.SeewoCalligraphy)
    {
        return BuildCurvePreviewStroke(cfg, style, width, height, baseThickness).CachedGeometry ?? Geometry.Empty;
    }

    public static InkStrokeData BuildCurvePreviewStroke(BrushCurveConfig cfg, PenStyle style, double width, double height, double baseThickness)
    {
        var preview = new InkStrokeData
        {
            BaseThickness = Math.Clamp(baseThickness, 0.3, 15.0),
            PenStyle = style,
            CurveConfig = cfg.Clone()
        };

        if (style == PenStyle.Tape)
        {
            double padX = 28.0;
            double midY = height * 0.50;
            TryAppendPoint(preview, new Point(padX, midY), 0, 0.5);
            TryAppendPoint(preview, new Point(Math.Max(padX + 40.0, width - padX), midY), 100, 0.5);
            FinalizeStroke(preview);
            return preview;
        }

        const int sampleCount = 38;
        double pad = 18.0;
        double usableW = Math.Max(40.0, width - pad * 2);
        double midY2 = height * 0.52;
        double ampY = style == PenStyle.Highlighter
            ? Math.Max(4.0, height * 0.14)
            : Math.Max(6.0, height * 0.28);

        double timeMs = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / (sampleCount - 1);
            double x = pad + usableW * t;
            // 故意加入一点微小手抖，让用户拖动“去抖轮数”滑块时能直观看到去抖变化！
            double jitter = (i % 2 == 0 ? 1.3 : -1.3) * (i > 2 && i < sampleCount - 2 ? 1.0 : 0.0);
            double y = midY2 - Math.Sin(t * Math.PI * 1.65) * ampY + jitter;
            double dt = t < 0.22 ? 22.0 : (t < 0.55 ? 7.0 : (t < 0.72 ? 20.0 : 5.5));
            timeMs += dt;
            TryAppendPoint(preview, new Point(x, y), timeMs, 0.5);
        }

        FinalizeStroke(preview);
        return preview;
    }

    #endregion

    /// <summary>
    /// 检测一条笔迹是否为五角星标记（支持几何工具画出的五角星，也支持手绘一笔五角星 ☆/★）
    /// </summary>
    public static bool IsFivePointedStarStroke(InkStrokeData stroke)
    {
        if (stroke.ShapeMode == ToolMode.ShapeStar)
            return true;

        // 手绘一笔五角星（五芒星）识别：4~6 个尖锐锐角顶点（转角 >= 108°）+ 至少 2 处非相邻线段相交
        if (stroke.IsShape || stroke.RawPoints.Count < 10 || stroke.Bounds.IsEmpty)
            return false;

        double w = stroke.Bounds.Width;
        double h = stroke.Bounds.Height;
        double diag = Math.Sqrt(w * w + h * h);
        if (diag < 20.0 || Math.Max(w, h) / Math.Max(1.0, Math.Min(w, h)) > 2.4)
            return false;

        var rawPts = stroke.RawPoints.Select(p => p.Position).ToList();
        var poly = SimplifyRdp(rawPts, diag * 0.085);
        if (poly.Count is < 5 or > 8)
            return false;

        int sharpTips = 0;
        for (int i = 1; i < poly.Count - 1; i++)
        {
            Vector v1 = poly[i] - poly[i - 1];
            Vector v2 = poly[i + 1] - poly[i];
            if (v1.Length < diag * 0.14 || v2.Length < diag * 0.14)
                continue;
            v1.Normalize();
            v2.Normalize();
            double turnDeg = Math.Acos(Math.Clamp(Vector.Multiply(v1, v2), -1.0, 1.0)) * 180.0 / Math.PI;
            if (turnDeg >= 108.0)
                sharpTips++;
        }

        if (sharpTips < 4)
            return false;

        int intersections = 0;
        int segCount = poly.Count - 1;
        for (int i = 0; i < segCount; i++)
        {
            for (int j = i + 2; j < segCount; j++)
            {
                if (i == 0 && j == segCount - 1 && Distance(poly[0], poly[^1]) < diag * 0.18)
                    continue;
                if (SegmentsProperlyIntersect(poly[i], poly[i + 1], poly[j], poly[j + 1]))
                    intersections++;
            }
        }

        return intersections >= 2;
    }

    public static bool SegmentsIntersect(Point a1, Point a2, Point b1, Point b2) =>
        SegmentsProperlyIntersect(a1, a2, b1, b2) ||
        DistancePointToSegment(a1, b1, b2) < 1e-4 ||
        DistancePointToSegment(a2, b1, b2) < 1e-4 ||
        DistancePointToSegment(b1, a1, a2) < 1e-4 ||
        DistancePointToSegment(b2, a1, a2) < 1e-4;

    private static bool SegmentsProperlyIntersect(Point a1, Point a2, Point b1, Point b2)
    {
        static double Cross(Point o, Point a, Point b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        double d1 = Cross(a1, a2, b1);
        double d2 = Cross(a1, a2, b2);
        double d3 = Cross(b1, b2, a1);
        double d4 = Cross(b1, b2, a2);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
               ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static Point Midpoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    private static double Distance(Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistancePointToSegment(Point p, Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6)
            return Distance(p, a);

        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        Point proj = new(a.X + t * dx, a.Y + t * dy);
        return Distance(p, proj);
    }

    private static double DistanceSegmentToSegment(Point a0, Point a1, Point b0, Point b1)
    {
        if (SegmentsProperlyIntersect(a0, a1, b0, b1))
            return 0.0;

        double d1 = DistancePointToSegment(a0, b0, b1);
        double d2 = DistancePointToSegment(a1, b0, b1);
        double d3 = DistancePointToSegment(b0, a0, a1);
        double d4 = DistancePointToSegment(b1, a0, a1);
        return Math.Min(Math.Min(d1, d2), Math.Min(d3, d4));
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

public enum AxisSmartKind
{
    XIntercept,
    YIntercept,
    Vertex,
    Extremum,
    Intersection,
    SymmetryAxis
}

/// <summary>坐标轴上的智能要点标注（全部使用画布逻辑坐标，屏幕与矢量 PDF 导出共用同一布局结果）。</summary>
public sealed class AxisSmartCallout
{
    public required string Text { get; init; }
    public required AxisSmartKind Kind { get; init; }
    /// <summary>数据点（或对称轴与坐标轴交点）在画布上的锚点。</summary>
    public Point Marker { get; init; }
    /// <summary>整枚胶囊标签在画布逻辑坐标中的外框。</summary>
    public Rect Bounds { get; init; }
    public bool HasMarker { get; init; } = true;
    /// <summary>对称轴竖直虚线参考线（画布坐标），非对称轴标注为 NaN。</summary>
    public double GuideX { get; init; } = double.NaN;
    public double GuideTop { get; init; }
    public double GuideBottom { get; init; }
    public Color Accent { get; init; }
}

/// <summary>
/// 坐标系「重要刻度」智能标注引擎：
/// - 与 x 轴交点（含重根切点）、与 y 轴交点；
/// - 对称轴（二次函数、偶函数、三角函数等，经数值对称性校验，避免把普通极值误当对称轴）；
/// - 顶点 / 极大值 / 极小值；
/// - 同一坐标系（含点选原点合并进来的多个函数）之间两两交点。
/// 周期函数等出现大量重复特征时，每类只挑选离原点最近的一两个代表标注，避免满屏标签。
/// </summary>
public static class AxisSmartAnnotationEngine
{
    public const double CalloutFontSize = 12.5;
    private const double PadX = 7.0;
    private const double PadY = 3.2;

    private static readonly Typeface CalloutTypeface = new(
        new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static readonly CultureInfo ZhCulture = CultureInfo.GetCultureInfo("zh-CN");

    public static readonly Color AccentIntercept = Color.FromRgb(251, 191, 36);   // amber
    public static readonly Color AccentExtremum = Color.FromRgb(34, 211, 238);    // cyan
    public static readonly Color AccentIntersection = Color.FromRgb(251, 113, 133); // rose
    public static readonly Color AccentSymmetry = Color.FromRgb(167, 139, 250);   // violet
    public static readonly Color PillBackground = Color.FromArgb(234, 15, 23, 42);
    public static readonly Color MarkerOutline = Color.FromRgb(15, 23, 42);

    public static FormattedText CreateText(string text, Brush brush, double fontSize = CalloutFontSize)
        => new(text, ZhCulture, FlowDirection.LeftToRight, CalloutTypeface, fontSize, brush, 1.0);

    private sealed class CurveInfo
    {
        public required InkStrokeData Stroke { get; init; }
        public required MathExpressionEvaluator Evaluator { get; init; }
        public double XMin { get; init; }
        public double XMax { get; init; }
        public double YMin { get; init; }
        public double YMax { get; init; }
    }

    private sealed class RawMark
    {
        public required AxisSmartKind Kind { get; init; }
        public required string Text { get; init; }
        public Point Marker { get; init; }
        public double GuideX { get; init; } = double.NaN;
        public int Priority { get; init; }
        /// <summary>来自周期函数等拥有大量重复特征的对象；跨函数汇总时每类最多保留一两个代表。</summary>
        public bool IsRepeated { get; init; }
    }

    private readonly record struct ExtremumPoint(double X, double Y, bool IsMax);

    public static List<AxisSmartCallout> Analyze(InkStrokeData axesStroke, IReadOnlyList<InkStrokeData>? allStrokes)
    {
        var result = new List<AxisSmartCallout>();
        try
        {
            if (axesStroke.ShapeMode != ToolMode.ShapeAxes || allStrokes == null || allStrokes.Count == 0)
                return result;
            // 仅「1 与重要刻度（智能要点）」模式启用；无刻度/仅标1/全部整数刻度保持原行为。
            if (axesStroke.AxesTickMode != AxesTickMode.UnitAndKey)
                return result;

            Rect axesRect = new(axesStroke.ShapeStart, axesStroke.ShapeEnd);
            if (axesRect.Width < 10 || axesRect.Height < 10)
                axesRect = axesStroke.Bounds;
            if (axesRect.Width < 10 || axesRect.Height < 10)
                return result;

            Point origin = SeewoInkCanvas.GetAxesOriginPoint(axesStroke);
            double ppu = axesStroke.AxesPxPerUnit;
            if (ppu <= 2.0)
            {
                double origW = Math.Max(40.0, (axesStroke.AxesXMax - axesStroke.AxesXMin) > 0 ? Math.Max(axesRect.Width, 40.0) : axesRect.Width);
                double spanX = Math.Max(1e-4, axesStroke.AxesXMax - axesStroke.AxesXMin);
                ppu = origW / Math.Max(20.0, spanX);
            }
            if (ppu <= 2.0 || double.IsNaN(ppu) || double.IsInfinity(ppu))
                return result;

            double originTolerance = Math.Max(2.8, axesStroke.BaseThickness * 1.1);
            var curves = new List<CurveInfo>();
            foreach (var s in allStrokes)
            {
                if (s.ShapeMode != ToolMode.CustomFunction || string.IsNullOrWhiteSpace(s.FunctionExpression))
                    continue;
                Point fo = SeewoInkCanvas.GetAxesOriginPoint(s);
                if (Math.Abs(fo.X - origin.X) > originTolerance || Math.Abs(fo.Y - origin.Y) > originTolerance)
                    continue;
                if (s.AxesXMax <= s.AxesXMin || s.AxesYMax <= s.AxesYMin)
                    continue;
                try
                {
                    var ev = MathExpressionEvaluator.Compile(s.FunctionExpression);
                    curves.Add(new CurveInfo
                    {
                        Stroke = s,
                        Evaluator = ev,
                        XMin = s.AxesXMin,
                        XMax = s.AxesXMax,
                        YMin = s.AxesYMin,
                        YMax = s.AxesYMax
                    });
                }
                catch { }
                if (curves.Count >= 10)
                    break;
            }
            if (curves.Count == 0)
                return result;

            var raw = new List<RawMark>();
            foreach (var c in curves)
            {
                try { CollectCurveMarks(c, raw, axesRect, origin, ppu); }
                catch { }
            }

            for (int i = 0; i < curves.Count; i++)
            {
                for (int j = i + 1; j < curves.Count; j++)
                {
                    try { CollectIntersectionMarks(curves[i], curves[j], curves, raw, axesRect, origin, ppu); }
                    catch { }
                }
            }

            LimitRepeatedAcrossCurves(raw, origin);
            // 相同锚点/相同文字的重复标注去重（例如三函数共点只保留一枚交点标签）。
            raw = DeduplicateRawMarks(raw);
            if (raw.Count == 0)
                return result;
            // 标签总量上限，优先保留交点、顶点、根与对称轴；极端复杂表达式也不会铺满画布。
            if (raw.Count > 8)
                raw = raw.OrderByDescending(m => m.Priority).Take(8).ToList();

            LayoutCallouts(raw, axesRect, origin, result);
        }
        catch { }
        return result;
    }

    private static void CollectCurveMarks(CurveInfo c, List<RawMark> raw, Rect axesRect, Point origin, double ppu)
    {
        double visXMin = Math.Max(c.XMin, (axesRect.Left - origin.X) / ppu);
        double visXMax = Math.Min(c.XMax, (axesRect.Right - origin.X) / ppu);
        if (visXMax <= visXMin + 1e-9)
            return;
        double span = visXMax - visXMin;
        int samples = Math.Clamp((int)Math.Round(span * 112.0), 1024, 7200);

        double EvalDiff(double x) => EvalSafe(c.Evaluator, x);

        // ---- 极值点（顶点 / 极大 / 极小）----
        var extrema = FindExtrema(EvalDiff, visXMin, visXMax, samples);
        // 只保留曲线自身 Y 范围与坐标轴矩形内可见的极值。
        extrema = extrema.Where(e => IsVisible(c, e.X, e.Y, axesRect, origin, ppu)).ToList();
        foreach (var grp in GroupByX(extrema, e => e.X, Math.Max(1e-5, span * 2e-4)))
        {
            // 同一 x 理论只有一个极值，保留最靠近样本的那个即可。
            _ = grp;
        }
        var distinctExtrema = new List<ExtremumPoint>();
        foreach (var e in extrema)
        {
            if (distinctExtrema.Any(q => Math.Abs(q.X - e.X) <= Math.Max(1e-5, span * 2e-4)))
                continue;
            distinctExtrema.Add(e);
        }
        extrema = distinctExtrema;

        // ---- 对称轴：极值点处检验 f(c+t)≈f(c-t) ----
        var symmetricExtrema = new List<ExtremumPoint>();
        foreach (var e in extrema)
        {
            if (IsSymmetricAbout(c.Evaluator, e.X, visXMin, visXMax))
                symmetricExtrema.Add(e);
        }

        // ---- 与 x 轴交点：变号根 + 偶重切点（极值贴近 y=0）----
        var roots = new List<double>();
        bool zeroInRange = c.YMin <= 1e-9 && c.YMax >= -1e-9;
        if (zeroInRange)
        {
            roots.AddRange(FindRoots(EvalDiff, visXMin, visXMax, samples));
            double tangentTol = Math.Max(1e-7, 1e-6 * (c.YMax - c.YMin));
            foreach (var e in extrema)
            {
                if (Math.Abs(e.Y) <= tangentTol && IsVisible(c, e.X, 0.0, axesRect, origin, ppu))
                    roots.Add(e.X);
            }
            roots = DedupeSorted(roots, Math.Max(1e-5, span * 2e-4));
        }
        roots = roots.Where(x => IsVisible(c, x, 0.0, axesRect, origin, ppu)).ToList();

        // 周期/重复特征很多时仅取离原点最近的一两个（优先非零代表点）。
        var selectedRoots = SelectRepresentatives(roots, x => x, 4, 2, 1e-6 * (1 + span));
        bool repeatedRoots = roots.Count > 4;
        var selectedExtrema = SelectRepresentatives(extrema, e => e.X, 4, 2, 1e-5 * (1 + span), preferNonZeroOnlyWhenRepeated: true);
        var selectedSym = symmetricExtrema.Count <= 2 || symmetricExtrema.Count <= 4 && symmetricExtrema.Count == extrema.Count
            ? symmetricExtrema
            : SelectRepresentatives(symmetricExtrema, e => e.X, 2, 2, 1e-5 * (1 + span), preferNonZeroOnlyWhenRepeated: true);
        // 周期函数：极值众多时对称轴与极值点本来就重合，只保留对称轴参考线与标签，极值不再重复标注。
        bool manyRepeatedFeatures = extrema.Count > 4 || roots.Count > 4;
        bool extremaCoincideWithSymmetry = extrema.Count > 4 && symmetricExtrema.Count > 0;

        var selectedExtSet = new List<ExtremumPoint>();
        if (!extremaCoincideWithSymmetry)
            selectedExtSet.AddRange(selectedExtrema);

        double xtolRoot = Math.Max(1e-5, span * 3e-4);
        foreach (var root in selectedRoots)
        {
            // 原点 O 已显式标注；y=x² 这类原点切点由顶点标签表达。
            if (Math.Abs(root) <= xtolRoot)
                continue;
            // 切点同时是顶点时由顶点标签表达坐标。
            if (selectedExtSet.Any(e => Math.Abs(e.X - root) <= xtolRoot && Math.Abs(e.Y) <= 1e-4))
                continue;
            double sx = origin.X + root * ppu;
            double sy = origin.Y;
            raw.Add(new RawMark
            {
                Kind = AxisSmartKind.XIntercept,
                Text = $"({FormatNumber(root)}, 0)",
                Marker = new Point(sx, sy),
                Priority = 70,
                IsRepeated = repeatedRoots
            });
        }

        foreach (var e in selectedExtSet)
        {
            double sx = origin.X + e.X * ppu;
            double sy = origin.Y - e.Y * ppu;
            bool isVertex = symmetricExtrema.Count == 1 && extrema.Count == 1;
            string prefix = isVertex ? "顶点" : e.IsMax ? "极大" : "极小";
            raw.Add(new RawMark
            {
                Kind = isVertex ? AxisSmartKind.Vertex : AxisSmartKind.Extremum,
                Text = $"{prefix} ({FormatNumber(e.X)}, {FormatNumber(e.Y)})",
                Marker = new Point(sx, sy),
                Priority = isVertex ? 92 : 86,
                IsRepeated = extrema.Count > 4
            });
        }

        foreach (var e in selectedSym)
        {
            double sx = origin.X + e.X * ppu;
            raw.Add(new RawMark
            {
                Kind = AxisSmartKind.SymmetryAxis,
                Text = $"对称轴 x = {FormatNumber(e.X)}",
                Marker = new Point(sx, axesRect.Top),
                GuideX = sx,
                Priority = 98,
                IsRepeated = symmetricExtrema.Count > 4
            });
        }

        // ---- 与 y 轴交点（原点已标 O，不再重复）----
        if (c.XMin <= 1e-9 && c.XMax >= -1e-9)
        {
            double y0 = EvalDiff(0.0);
            if (IsFinite(y0) && Math.Abs(y0) > 1e-7 && IsVisible(c, 0.0, y0, axesRect, origin, ppu))
            {
                raw.Add(new RawMark
                {
                    Kind = AxisSmartKind.YIntercept,
                    Text = $"(0, {FormatNumber(y0)})",
                    Marker = new Point(origin.X, origin.Y - y0 * ppu),
                    Priority = 64
                });
            }
        }
    }

    private static void CollectIntersectionMarks(CurveInfo a, CurveInfo b, List<CurveInfo> allCurves, List<RawMark> raw, Rect axesRect, Point origin, double ppu)
    {
        double lo = Math.Max(Math.Max(a.XMin, b.XMin), (axesRect.Left - origin.X) / ppu);
        double hi = Math.Min(Math.Min(a.XMax, b.XMax), (axesRect.Right - origin.X) / ppu);
        if (hi <= lo + 1e-9)
            return;
        if (Math.Min(a.YMax, b.YMax) < Math.Max(a.YMin, b.YMin) - 1e-9)
            return;
        double span = hi - lo;
        int samples = Math.Clamp((int)Math.Round(span * 96.0), 900, 6000);

        double Diff(double x)
        {
            double y1 = EvalSafe(a.Evaluator, x);
            double y2 = EvalSafe(b.Evaluator, x);
            if (!IsFinite(y1) || !IsFinite(y2))
                return double.NaN;
            return y1 - y2;
        }

        // 重合/几乎完全相同的函数视为处处相交，不挑选任意点冒充离散交点。
        int validCount = 0;
        double maxDiff = 0, maxVal = 0;
        for (int i = 0; i <= 64; i++)
        {
            double x = lo + span * i / 64.0;
            double y1 = EvalSafe(a.Evaluator, x);
            double y2 = EvalSafe(b.Evaluator, x);
            if (!IsFinite(y1) || !IsFinite(y2)) continue;
            validCount++;
            double d = Math.Abs(y1 - y2);
            if (d > maxDiff) maxDiff = d;
            double mv = Math.Max(Math.Abs(y1), Math.Abs(y2));
            if (mv > maxVal) maxVal = mv;
        }
        if (validCount < 8 || maxDiff <= 1e-7 * (1.0 + maxVal))
            return;

        var roots = FindRoots(Diff, lo, hi, samples);
        // 相切型交点（两曲线接触不穿越）：差函数的局部极值贴近 0。
        var diffExtrema = FindExtrema(Diff, lo, hi, samples);
        double touchTol = Math.Max(1e-7, 1e-6 * Math.Min(maxVal, 1e5) + 1e-8);
        foreach (var e in diffExtrema)
        {
            if (Math.Abs(e.Y) <= Math.Max(touchTol, 1e-6 * Math.Max(1.0, maxDiff)))
                roots.Add(e.X);
        }
        roots = DedupeSorted(roots, Math.Max(1e-5, span * 2e-4));

        var validRoots = new List<(double X, double Y)>();
        foreach (double x in roots)
        {
            double y1 = EvalSafe(a.Evaluator, x);
            double y2 = EvalSafe(b.Evaluator, x);
            if (!IsFinite(y1) || !IsFinite(y2))
                continue;
            double y = (y1 + y2) * 0.5;
            if (!IsVisible(a, x, y, axesRect, origin, ppu) || !IsVisible(b, x, y, axesRect, origin, ppu))
                continue;
            if (Math.Abs(y1 - y2) > Math.Max(2e-3, 2e-4 * (1 + Math.Abs(y))))
                continue;
            validRoots.Add((x, y));
        }

        bool repeatedIntersections = validRoots.Count > 4;
        var selected = SelectRepresentatives(validRoots, p => p.X, 4, 2, 1e-5 * (1 + span), preferNonZeroOnlyWhenRepeated: false);
        foreach (var p in selected)
        {
            raw.Add(new RawMark
            {
                Kind = AxisSmartKind.Intersection,
                Text = $"交点 ({FormatNumber(p.X)}, {FormatNumber(p.Y)})",
                Marker = new Point(origin.X + p.X * ppu, origin.Y - p.Y * ppu),
                Priority = 96,
                IsRepeated = repeatedIntersections
            });
        }
    }

    // ---------------------------------------------------------------------
    // Numerical feature detection
    // ---------------------------------------------------------------------

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static double EvalSafe(MathExpressionEvaluator ev, double x)
    {
        try
        {
            double y = ev.Evaluate(x);
            return IsFinite(y) ? y : double.NaN;
        }
        catch { return double.NaN; }
    }

    private static bool IsVisible(CurveInfo c, double x, double y, Rect axesRect, Point origin, double ppu)
    {
        if (!IsFinite(x) || !IsFinite(y)) return false;
        double xEps = 1e-7 * Math.Max(1.0, c.XMax - c.XMin);
        double yEps = 1e-7 * Math.Max(1.0, c.YMax - c.YMin);
        if (x < c.XMin - xEps || x > c.XMax + xEps) return false;
        if (y < c.YMin - yEps || y > c.YMax + yEps) return false;
        double sx = origin.X + x * ppu;
        double sy = origin.Y - y * ppu;
        const double pad = 1.5;
        return sx >= axesRect.Left - pad && sx <= axesRect.Right + pad && sy >= axesRect.Top - pad && sy <= axesRect.Bottom + pad;
    }

    private static List<double> FindRoots(Func<double, double> f, double a, double b, int samples)
    {
        var roots = new List<double>();
        if (!(b > a))
            return roots;
        int n = Math.Max(64, samples);
        double step = (b - a) / n;
        double prevX = a;
        double prevY = f(a);
        if (double.IsNaN(prevY) || double.IsInfinity(prevY))
            prevY = double.NaN;
        if (IsFinite(prevY) && Math.Abs(prevY) <= 1e-12)
            roots.Add(a);
        bool prevFinite = IsFinite(prevY);

        for (int i = 1; i <= n && roots.Count < 4096; i++)
        {
            double x = a + step * i;
            double y = f(x);
            if (!IsFinite(y))
            {
                prevFinite = false;
                prevY = double.NaN;
                continue;
            }
            if (IsFinite(prevY))
            {
                double py = prevY;
                if (Math.Abs(y) <= 1e-12)
                {
                    roots.Add(x);
                }
                else if (Math.Abs(py) > 1e-12 && ((py < 0 && y > 0) || (py > 0 && y < 0)))
                {
                    double? root = BisectRoot(f, prevX, x, py, y);
                    if (root.HasValue)
                        roots.Add(root.Value);
                }
            }
            prevX = x;
            prevY = y;
            prevFinite = true;
        }
        _ = prevFinite;
        return DedupeSorted(roots, Math.Max(1e-6, (b - a) * 1e-7));
    }

    private static double? BisectRoot(Func<double, double> f, double a, double b, double fa, double fb)
    {
        double left = a, right = b, fl = fa;
        for (int i = 0; i < 72; i++)
        {
            double mid = (left + right) * 0.5;
            double fm = f(mid);
            if (!IsFinite(fm))
                return null;
            if (Math.Abs(fm) <= 1e-13)
            {
                left = right = mid;
                fl = fm;
                break;
            }
            if ((fl < 0 && fm > 0) || (fl > 0 && fm < 0))
            {
                right = mid;
            }
            else
            {
                left = mid;
                fl = fm;
            }
        }
        double root = (left + right) * 0.5;
        double fr = f(root);
        if (!IsFinite(fr) || Math.Abs(fr) > Math.Max(1e-5, 1e-4 * Math.Min(Math.Abs(fa), Math.Abs(fb)) + 1e-7))
            return null; // 渐近线/跳跃间断处的“伪变号”不是根
        return root;
    }

    private static List<ExtremumPoint> FindExtrema(Func<double, double> f, double a, double b, int samples)
    {
        var list = new List<ExtremumPoint>();
        if (!(b > a))
            return list;
        int n = Math.Max(64, samples);
        double step = (b - a) / n;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double xPrevPrev = a, xPrev = a, xNext = a;
        double yPrev = double.NaN, yCur = double.NaN, yNext = double.NaN;
        int finiteCount = 0;
        for (int i = 0; i <= n; i++)
        {
            double x = a + step * i;
            double y = f(x);
            if (IsFinite(y))
            {
                finiteCount++;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (finiteCount < 3 || !(maxY > minY) || maxY - minY < 1e-10 * (1 + Math.Abs(maxY)))
            return list;

        xPrevPrev = a;
        yPrev = f(a);
        xPrev = a + step;
        yCur = f(xPrev);
        for (int i = 2; i <= n; i++)
        {
            double x = a + step * i;
            yNext = f(x);
            xNext = x;
            if (IsFinite(yPrev) && IsFinite(yCur) && IsFinite(yNext))
            {
                bool isMax = yCur >= yPrev && yCur >= yNext && (yCur > yPrev || yCur > yNext);
                bool isMin = yCur <= yPrev && yCur <= yNext && (yCur < yPrev || yCur < yNext);
                if (isMax || isMin)
                {
                    double rx = RefineExtremum(f, xPrevPrev, xNext, isMax);
                    double ry = f(rx);
                    if (IsFinite(rx) && IsFinite(ry))
                        list.Add(new ExtremumPoint(rx, ry, isMax));
                }
            }
            xPrevPrev = xPrev;
            xPrev = x;
            yPrev = yCur;
            yCur = yNext;
        }
        return list;
    }

    private static double RefineExtremum(Func<double, double> f, double a, double b, bool isMax)
    {
        // Golden-section search on the tiny bracket around a sampled local extremum.
        double left = a, right = b;
        double m1 = left + (right - left) * 0.38196601125;
        double m2 = left + (right - left) * 0.61803398875;
        double v1 = f(m1), v2 = f(m2);
        if (!IsFinite(v1) || !IsFinite(v2))
            return (a + b) * 0.5;
        for (int i = 0; i < 44; i++)
        {
            if (isMax ? v1 < v2 : v1 > v2)
            {
                left = m1;
                m1 = m2;
                v1 = v2;
                m2 = left + (right - left) * 0.61803398875;
                v2 = f(m2);
                if (!IsFinite(v2)) break;
            }
            else
            {
                right = m2;
                m2 = m1;
                v2 = v1;
                m1 = left + (right - left) * 0.38196601125;
                v1 = f(m1);
                if (!IsFinite(v1)) break;
            }
        }
        return (left + right) * 0.5;
    }

    private static bool IsSymmetricAbout(MathExpressionEvaluator ev, double c, double visMin, double visMax)
    {
        double available = Math.Min(c - visMin, visMax - c);
        double total = visMax - visMin;
        if (available < total * 0.015)
            return false;
        double radius = Math.Min(available, Math.Max(total * 0.22, 0.75));
        if (radius <= 1e-6)
            return false;
        double[] fractions = [0.08, 0.17, 0.29, 0.41, 0.55, 0.68, 0.81, 0.93, 1.0];
        foreach (double frac in fractions)
        {
            double t = radius * frac;
            double y1 = EvalSafe(ev, c + t);
            double y2 = EvalSafe(ev, c - t);
            if (!IsFinite(y1) || !IsFinite(y2))
                return false;
            double tol = 2e-4 * (1.0 + Math.Abs(y1) + Math.Abs(y2));
            if (Math.Abs(y1 - y2) > tol)
                return false;
        }
        return true;
    }

    private static List<double> DedupeSorted(List<double> values, double tolerance)
    {
        var result = new List<double>();
        if (values.Count == 0)
            return result;
        values.Sort();
        double last = double.NaN;
        foreach (double v in values)
        {
            if (!IsFinite(v)) continue;
            if (double.IsNaN(last) || Math.Abs(v - last) > tolerance)
            {
                result.Add(v);
                last = v;
            }
        }
        return result;
    }

    private static IEnumerable<T> GroupByX<T>(IEnumerable<T> source, Func<T, double> xSelector, double tol)
    {
        var groups = new List<List<T>>();
        foreach (var item in source)
        {
            double x = xSelector(item);
            var g = groups.FirstOrDefault(q => Math.Abs(xSelector(q[0]) - x) <= tol);
            if (g == null)
            {
                g = new List<T>();
                groups.Add(g);
            }
            g.Add(item);
        }
        return groups.Select(g => g[0]);
    }

    /// <summary>
    /// 常规数量（≤softLimit）全部保留；出现大量重复特征时只选最多 maxWhenRepeated 个，
    /// 排序优先离原点最近，并在重复场景优先非零代表点。
    /// </summary>
    private static List<T> SelectRepresentatives<T>(IReadOnlyList<T> items, Func<T, double> xSelector, int softLimit, int maxWhenRepeated, double nearZeroTol, bool preferNonZeroOnlyWhenRepeated = true)
    {
        if (items.Count <= softLimit)
            return items.ToList();
        var chosen = new List<T>();
        var ordered = items.OrderBy(i => Math.Abs(xSelector(i))).ToList();
        if (preferNonZeroOnlyWhenRepeated)
        {
            foreach (var item in ordered)
            {
                if (chosen.Count >= maxWhenRepeated) break;
                if (Math.Abs(xSelector(item)) <= nearZeroTol) continue;
                if (chosen.Any(c => Math.Abs(xSelector(c) - xSelector(item)) <= nearZeroTol)) continue;
                chosen.Add(item);
            }
        }
        if (chosen.Count < maxWhenRepeated)
        {
            foreach (var item in ordered)
            {
                if (chosen.Count >= maxWhenRepeated) break;
                if (chosen.Any(c => ReferenceEquals(c, item) || Math.Abs(xSelector(c) - xSelector(item)) <= nearZeroTol)) continue;
                chosen.Add(item);
            }
        }
        return chosen.OrderBy(xSelector).ToList();
    }

    // ---------------------------------------------------------------------
    // Number formatting: integers, simple fractions and π fractions
    // ---------------------------------------------------------------------

    public static string FormatNumber(double value)
    {
        if (!IsFinite(value)) return "?";
        if (Math.Abs(value) < 5e-7) return "0";
        // π 的简单有理倍数（π/6、π/4、π/3、π/2、2π/3、3π/4、π…）
        double ratio = value / Math.PI;
        foreach (int q in new[] { 1, 2, 3, 4, 6, 8 })
        {
            double pReal = ratio * q;
            long p = (long)Math.Round(pReal);
            if (p == 0) continue;
            if (Math.Abs(pReal - p) <= 1e-5 * (1 + Math.Abs(pReal)))
            {
                long g = Gcd(Math.Abs(p), q);
                long num = p / g, den = q / g;
                string sign = num < 0 ? "-" : "";
                long an = Math.Abs(num);
                string numPart = an == 1 ? "π" : $"{an}π";
                return den == 1 ? sign + numPart : $"{sign}{numPart}/{den}";
            }
        }
        double rounded = Math.Round(value, 3);
        if (Math.Abs(value - rounded) <= 1.2e-4 * (1 + Math.Abs(value)))
            return rounded.ToString("0.###", CultureInfo.InvariantCulture);
        // 无限循环小数用最接近的简单分数表达（如 1/3、2/3）
        for (int q = 2; q <= 12; q++)
        {
            long p = (long)Math.Round(value * q);
            if (Math.Abs(value - (double)p / q) <= 1.5e-4 * (1 + Math.Abs(value)))
            {
                long g = Gcd(Math.Abs(p), q);
                return $"{p / g}/{q / g}";
            }
        }
        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0)
        {
            long t = a % b;
            a = b;
            b = t;
        }
        return a == 0 ? 1 : a;
    }

    // ---------------------------------------------------------------------
    // Label layout (collision-avoiding capsules)
    // ---------------------------------------------------------------------

    private static void LimitRepeatedAcrossCurves(List<RawMark> raw, Point origin)
    {
        // 同一个坐标系里合并了多条周期函数时，重复性特征跨函数统一收敛：对称轴/零点/极值最多两个代表，
        // 周期函数交点最多保留四个（覆盖两对函数的典型情况），优先离原点最近的代表。
        AxisSmartKind[] limitedKinds = [AxisSmartKind.SymmetryAxis, AxisSmartKind.XIntercept, AxisSmartKind.Extremum, AxisSmartKind.Intersection];
        foreach (var kind in limitedKinds)
        {
            var repeated = raw.Where(m => m.Kind == kind && m.IsRepeated).ToList();
            if (repeated.Count == 0)
                continue;
            int maxKeep = kind == AxisSmartKind.Intersection ? 4 : 2;
            if (repeated.Count <= maxKeep)
                continue;
            var keep = repeated.OrderBy(m => Math.Abs(m.Marker.X - origin.X)).Take(maxKeep).ToHashSet();
            raw.RemoveAll(m => m.Kind == kind && m.IsRepeated && !keep.Contains(m));
        }
    }

    private static List<RawMark> DeduplicateRawMarks(List<RawMark> raw)
    {
        var result = new List<RawMark>();
        foreach (var m in raw.OrderByDescending(x => x.Priority))
        {
            bool duplicate = result.Any(r =>
            {
                if (r.Kind == AxisSmartKind.SymmetryAxis || m.Kind == AxisSmartKind.SymmetryAxis)
                    return r.Kind == m.Kind && Math.Abs(r.Marker.X - m.Marker.X) < 1.0;
                // 同一位置同时有顶点/极值和交点时保留更具体的交点/顶点，不重复叠标签。
                double dist = Math.Sqrt((r.Marker.X - m.Marker.X) * (r.Marker.X - m.Marker.X) + (r.Marker.Y - m.Marker.Y) * (r.Marker.Y - m.Marker.Y));
                return dist < 3.0;
            });
            if (!duplicate)
                result.Add(m);
        }
        return result;
    }

    private static void LayoutCallouts(List<RawMark> raw, Rect axesRect, Point origin, List<AxisSmartCallout> output)
    {
        var placed = new List<Rect>();
        foreach (var m in raw.OrderByDescending(x => x.Priority))
        {
            var measure = CreateText(m.Text, Brushes.Black);
            double w = Math.Ceiling(measure.Width) + PadX * 2;
            double h = Math.Ceiling(measure.Height) + PadY * 2;
            var options = BuildPlacementOptions(m, w, h, axesRect, origin.Y);
            Rect? best = null;
            double bestPenalty = double.PositiveInfinity;
            Rect fallback = default;
            foreach (var opt in options)
            {
                Rect candidate = new(opt.X, opt.Y, w, h);
                double penalty = 0;
                if (candidate.Left < 2 || candidate.Top < 2)
                    penalty += 10000;
                if (m.Kind != AxisSmartKind.SymmetryAxis)
                {
                    // Point labels should stay near their coordinate system rectangle.
                    if (candidate.Left < axesRect.Left - 4 || candidate.Right > axesRect.Right + 4 ||
                        candidate.Top < axesRect.Top - 4 || candidate.Bottom > axesRect.Bottom + 4)
                        penalty += 5000 + (candidate.Left < axesRect.Left - 4 ? axesRect.Left - 4 - candidate.Left : 0) +
                                   (candidate.Top < axesRect.Top - 4 ? axesRect.Top - 4 - candidate.Top : 0) +
                                   (candidate.Right > axesRect.Right + 4 ? candidate.Right - axesRect.Right - 4 : 0) +
                                   (candidate.Bottom > axesRect.Bottom + 4 ? candidate.Bottom - axesRect.Bottom - 4 : 0);
                }
                else
                {
                    if (candidate.Left < axesRect.Left - 30 || candidate.Right > axesRect.Right + 30)
                        penalty += 2000;
                }
                foreach (var p in placed)
                {
                    Rect inter = Rect.Intersect(candidate, p);
                    if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                        penalty += 500 + inter.Width * inter.Height;
                }
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    best = candidate;
                    fallback = candidate;
                }
                if (penalty == 0)
                {
                    best = candidate;
                    break;
                }
            }
            Rect bounds = best ?? fallback;
            placed.Add(bounds);
            Color accent = m.Kind switch
            {
                AxisSmartKind.Vertex or AxisSmartKind.Extremum => AccentExtremum,
                AxisSmartKind.Intersection => AccentIntersection,
                AxisSmartKind.SymmetryAxis => AccentSymmetry,
                _ => AccentIntercept
            };
            bool isSym = m.Kind == AxisSmartKind.SymmetryAxis;
            output.Add(new AxisSmartCallout
            {
                Text = m.Text,
                Kind = m.Kind,
                Marker = m.Marker,
                Bounds = bounds,
                HasMarker = !isSym,
                GuideX = m.GuideX,
                GuideTop = axesRect.Top + 3,
                GuideBottom = axesRect.Bottom - 3,
                Accent = accent
            });
        }
    }

    private static List<Point> BuildPlacementOptions(RawMark m, double w, double h, Rect axesRect, double axisY)
    {
        var opts = new List<Point>();
        double ax = m.Marker.X, ay = m.Marker.Y;
        if (m.Kind == AxisSmartKind.SymmetryAxis)
        {
            double gx = m.GuideX;
            double topY = axesRect.Top - h - 3;
            if (topY < 2) topY = axesRect.Top + 5;
            double x = Math.Clamp(gx - w * 0.5, axesRect.Left - 18, Math.Max(axesRect.Left - 18, axesRect.Right - w + 18));
            x = Math.Max(2, x);
            opts.Add(new Point(x, topY));
            opts.Add(new Point(Math.Max(2, Math.Clamp(gx - w * 0.5, axesRect.Left + 2, Math.Max(2, axesRect.Right - w - 2))), axesRect.Top + 6));
            opts.Add(new Point(Math.Max(2, Math.Clamp(gx + 10, axesRect.Left + 2, Math.Max(2, axesRect.Right - w - 2))), ay + 12));
            return opts;
        }
        switch (m.Kind)
        {
            case AxisSmartKind.XIntercept:
                opts.Add(new Point(ax - w * 0.5, ay + 10));
                opts.Add(new Point(ax - w * 0.5, ay - h - 10));
                opts.Add(new Point(ax + 7, ay + 9));
                opts.Add(new Point(ax - w - 7, ay + 9));
                opts.Add(new Point(ax + 8, ay - h - 8));
                opts.Add(new Point(ax - w - 8, ay - h - 8));
                break;
            case AxisSmartKind.YIntercept:
                opts.Add(new Point(ax + 9, ay - h * 0.5));
                opts.Add(new Point(ax - w - 9, ay - h * 0.5));
                opts.Add(new Point(ax + 9, ay - h - 4));
                opts.Add(new Point(ax + 9, ay + 4));
                opts.Add(new Point(ax - w - 9, ay - h - 4));
                opts.Add(new Point(ax - w - 9, ay + 4));
                break;
            case AxisSmartKind.Vertex:
            case AxisSmartKind.Extremum:
                opts.Add(new Point(ax + 9, ay - h - 4));
                opts.Add(new Point(ax - w - 9, ay - h - 4));
                opts.Add(new Point(ax + 9, ay + 5));
                opts.Add(new Point(ax - w - 9, ay + 5));
                opts.Add(new Point(ax + 9, ay - h * 0.5));
                opts.Add(new Point(ax - w - 9, ay - h * 0.5));
                opts.Add(new Point(ax - w * 0.5, ay - h - 10));
                opts.Add(new Point(ax - w * 0.5, ay + 10));
                break;
            case AxisSmartKind.Intersection:
                if (ay > axisY + 2.0)
                {
                    // 交点位于 x 轴下方时优先向下方外侧展开，不挤压 x 轴刻度与零点标签。
                    opts.Add(new Point(ax + 9, ay + 5));
                    opts.Add(new Point(ax - w - 9, ay + 5));
                    opts.Add(new Point(ax + 9, ay - h * 0.5));
                    opts.Add(new Point(ax - w - 9, ay - h * 0.5));
                    opts.Add(new Point(ax + 9, ay - h - 4));
                    opts.Add(new Point(ax - w - 9, ay - h - 4));
                }
                else
                {
                    opts.Add(new Point(ax + 9, ay - h - 4));
                    opts.Add(new Point(ax - w - 9, ay - h - 4));
                    opts.Add(new Point(ax + 9, ay + 5));
                    opts.Add(new Point(ax - w - 9, ay + 5));
                }
                opts.Add(new Point(ax + 9, ay - h * 0.5));
                opts.Add(new Point(ax - w - 9, ay - h * 0.5));
                opts.Add(new Point(ax - w * 0.5, ay - h - 11));
                opts.Add(new Point(ax - w * 0.5, ay + 11));
                break;
        }
        return opts;
    }
}

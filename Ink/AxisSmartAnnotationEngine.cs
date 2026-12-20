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

public enum AxisSmartAxis
{
    X,
    Y
}

/// <summary>
/// 坐标轴上的一个「重要刻度」：只是普通刻度样式的短刻度线与斜体数字，不使用彩色胶囊、圆点或虚线。
/// 重要点的 x/y 坐标分别投影到 x/y 轴；同一个数值只出现一次（含普通的单位刻度 1）。
/// 全部使用画布逻辑坐标，屏幕与矢量 PDF 导出共用同一布局结果。
/// </summary>
public sealed class AxisSmartTickLabel
{
    public required string Text { get; init; }
    public required AxisSmartAxis Axis { get; init; }
    public double Value { get; init; }
    /// <summary>与普通刻度数字相同字体与颜色的文字外框（画布逻辑坐标）。</summary>
    public Rect Bounds { get; init; }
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
    // 与坐标轴普通刻度数字完全相同的字体：Times New Roman 斜体半粗。
    private static readonly Typeface TickTypeface = new(
        new FontFamily("Times New Roman, Cambria Math, Georgia"),
        FontStyles.Italic,
        FontWeights.SemiBold,
        FontStretches.Normal);

    public static FormattedText CreateTickText(string text, Brush brush, double fontSize)
        => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, TickTypeface, fontSize, brush, 1.0);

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
        /// <summary>该重要点需要投影到 x 轴 / y 轴的数值坐标（无则 NaN）。</summary>
        public double XValue { get; init; } = double.NaN;
        public double YValue { get; init; } = double.NaN;
        public int Priority { get; init; }
        /// <summary>来自周期函数等拥有大量重复特征的对象；跨函数汇总时每类最多保留一两个代表。</summary>
        public bool IsRepeated { get; init; }
    }

    private readonly record struct ExtremumPoint(double X, double Y, bool IsMax);

    public static List<AxisSmartTickLabel> Analyze(InkStrokeData axesStroke, IReadOnlyList<InkStrokeData>? allStrokes)
    {
        var result = new List<AxisSmartTickLabel>();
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
            // 投影后的刻度会按数值去重；此处保留足够的重要点代表，极端复杂表达式仍然受上面的重复特征限制。
            if (raw.Count > 16)
                raw = raw.OrderByDescending(m => m.Priority).Take(16).ToList();

            LayoutTickLabels(raw, axesRect, origin, ppu, axesStroke.BaseThickness, result);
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
        // 周期函数的极值点与对称轴常常同 x：x 刻度会按数值去重，但极值的 y 值仍是重要的 y 轴刻度。
        bool manyRepeatedFeatures = extrema.Count > 4 || roots.Count > 4;

        var selectedExtSet = new List<ExtremumPoint>();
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
                XValue = root,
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
                XValue = e.X,
                YValue = e.Y,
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
                XValue = e.X,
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
                    YValue = y0,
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
                XValue = p.X,
                YValue = p.Y,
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

        // 1. 精确整数
        double nearestInt = Math.Round(value);
        if (Math.Abs(value - nearestInt) <= 1e-5 * (1.0 + Math.Abs(value)))
            return ((long)nearestInt).ToString(CultureInfo.InvariantCulture);

        // 2. π 的简单有理倍数（π/6、π/4、π/3、π/2、2π/3、3π/4、π…）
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

        // 3. 常见根号形式（±k*sqrt(n)/d，如 sqrt(2)、sqrt(2)/2、-sqrt(3)/2、sqrt(3)/3、2sqrt(2)）
        double absVal = Math.Abs(value);
        string absSign = value < 0 ? "-" : "";
        int[] rads = [2, 3, 5, 6, 7, 10];
        int[] dens = [1, 2, 3, 4, 6];
        double radTol = 1.5e-4 * (1.0 + absVal);
        foreach (int n in rads)
        {
            double sq = Math.Sqrt(n);
            foreach (int d in dens)
            {
                for (int k = 1; k <= 6; k++)
                {
                    if (Gcd(k, d) != 1) continue;
                    double cand = k * sq / d;
                    if (Math.Abs(absVal - cand) <= radTol)
                    {
                        string numExpr = k == 1 ? $"\\sqrt{{{n}}}" : $"{k}\\sqrt{{{n}}}";
                        return d == 1 ? $"{absSign}{numExpr}" : $"{absSign}\\frac{{{numExpr}}}{{{d}}}";
                    }
                }
            }
        }

        // 4. 简单有理分数（如 1/2、-3/4、1/3、2/3、5/2）
        for (int q = 2; q <= 12; q++)
        {
            long p = (long)Math.Round(value * q);
            if (Math.Abs(value - (double)p / q) <= 1.5e-4 * (1 + Math.Abs(value)))
            {
                long g = Gcd(Math.Abs(p), q);
                long num = p / g;
                long den = q / g;
                if (den == 1)
                    return num.ToString(CultureInfo.InvariantCulture);
                string fSign = num < 0 ? "-" : "";
                return $"{fSign}\\frac{{{Math.Abs(num)}}}{{{den}}}";
            }
        }

        // 5. 常见自然常数 e 形式
        (double Val, string Expr)[] eForms =
        [
            (Math.E, "e"),
            (1.0 / Math.E, "\\frac{1}{e}"),
            (Math.E * 0.5, "\\frac{e}{2}"),
            (Math.E * 2.0, "2e")
        ];
        foreach (var (ev, expr) in eForms)
        {
            if (Math.Abs(absVal - ev) <= 1.5e-4 * (1.0 + absVal))
                return absSign + expr;
        }

        // 6. 干净小数兜底
        double rounded = Math.Round(value, 3);
        if (Math.Abs(value - rounded) <= 1.2e-4 * (1 + Math.Abs(value)))
            return rounded.ToString("0.###", CultureInfo.InvariantCulture);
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

    // ---------------------------------------------------------------------
    // Plain axis tick layout: same typography as ordinary ticks, only 1 + key coordinate values
    // ---------------------------------------------------------------------

    private readonly record struct TickCandidate(AxisSmartAxis Axis, double Value, string Text, int Priority);

    private static void LayoutTickLabels(List<RawMark> raw, Rect axesRect, Point origin, double ppu, double baseThickness, List<AxisSmartTickLabel> output)
    {
        double tickFont = Math.Clamp(11.0 + baseThickness * 0.65, 11.5, 19.0);
        var candidates = new List<TickCandidate>();

        // 普通单位刻度：只标正方向的「1」，与「仅标1」的简单刻度一致。
        if (ppu > 2.0)
        {
            candidates.Add(new TickCandidate(AxisSmartAxis.X, 1.0, "1", 1000));
            candidates.Add(new TickCandidate(AxisSmartAxis.Y, 1.0, "1", 1000));
        }

        // 重要点的坐标分别投影到两条轴：根/对称轴/极值/交点的 x -> x轴；y截距/极值/交点的 y -> y轴。
        // 例如顶点(1,-4) 只在 x轴标 1、y轴标 -4，不再出现「顶点」胶囊。
        foreach (var m in raw)
        {
            if (IsFinite(m.XValue) && Math.Abs(m.XValue) > 1e-7)
                candidates.Add(new TickCandidate(AxisSmartAxis.X, m.XValue, FormatNumber(m.XValue), m.Priority));
            if (IsFinite(m.YValue) && Math.Abs(m.YValue) > 1e-7)
                candidates.Add(new TickCandidate(AxisSmartAxis.Y, m.YValue, FormatNumber(m.YValue), m.Priority));
        }

        var seen = new List<(AxisSmartAxis Axis, double Value, string Text)>();
        var placed = new List<Rect>();
        foreach (var c in candidates
                     .OrderByDescending(c => c.Priority)
                     .ThenBy(c => Math.Abs(c.Value))
                     .ThenBy(c => c.Axis)
                     .ThenBy(c => c.Text, StringComparer.Ordinal))
        {
            // 同一数值/同一显示文字只标一次；普通刻度1与重要点投影值1自然合并。
            bool duplicate = seen.Any(s => s.Axis == c.Axis &&
                (string.Equals(s.Text, c.Text, StringComparison.Ordinal) ||
                 Math.Abs(s.Value - c.Value) <= 1e-5 * (1.0 + Math.Abs(c.Value))));
            if (duplicate)
                continue;
            seen.Add((c.Axis, c.Value, c.Text));

            double coord = c.Axis == AxisSmartAxis.X
                ? origin.X + c.Value * ppu
                : origin.Y - c.Value * ppu;
            double originCoord = c.Axis == AxisSmartAxis.X ? origin.X : origin.Y;
            if (Math.Abs(coord - originCoord) < 12.0)
                continue;

            // 与普通刻度的可用范围一致，避开坐标轴箭头/字母「x / y」。
            if (c.Axis == AxisSmartAxis.X)
            {
                if (coord < axesRect.Left + 16.0 || coord > axesRect.Right - 22.0)
                    continue;
            }
            else
            {
                if (coord < axesRect.Top + 22.0 || coord > axesRect.Bottom - 14.0)
                    continue;
            }

            MathFormulaMetrics fm = MathFormulaEngine.Measure(c.Text, tickFont);
            double w = fm.Width, h = fm.Height;
            Rect bounds = c.Axis == AxisSmartAxis.X
                ? new Rect(coord - w * 0.5, origin.Y + 6.0, w, h)
                : new Rect(origin.X - w - 7.0, coord - h * 0.5, w, h);
            if (bounds.Left < axesRect.Left - 4.0 || bounds.Right > axesRect.Right + 4.0 ||
                bounds.Top < axesRect.Top - 4.0 || bounds.Bottom > axesRect.Bottom + 4.0)
                continue;

            // 普通刻度样式只有文字；不同重要数值距离过近时，只保留优先级更高的那一个数字。
            if (bounds.IsEmpty)
                continue;
            var test = bounds;
            test.Inflate(3.0, 2.0);
            if (placed.Any(r => r.IntersectsWith(test)))
                continue;
            placed.Add(test);
            output.Add(new AxisSmartTickLabel { Text = c.Text, Axis = c.Axis, Value = c.Value, Bounds = bounds });
        }
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Dialogs;

public partial class FunctionPlotWindow : Window
{
    private readonly Color _curveColor;
    private readonly double _curveThickness;
    private Color _axesColor = Color.FromArgb(220, 226, 232, 240);
    private bool _isReady;

    public string Expression => ExprInput.Text.Trim();
    public double XMin { get; private set; } = -10;
    public double XMax { get; private set; } = 10;
    public double YMin { get; private set; } = -6;
    public double YMax { get; private set; } = 6;
    public bool IncludeAxes => ChkIncludeAxes.IsChecked == true;
    public bool ShowPositiveDirection => ChkShowPositiveDir?.IsChecked == true;
    public AxesTickMode SelectedTickMode =>
        BtnTickAll?.IsChecked == true ? AxesTickMode.AllTicks :
        BtnTickKey?.IsChecked == true ? AxesTickMode.UnitAndKey :
        BtnTickUnit?.IsChecked == true ? AxesTickMode.UnitOnly :
        AxesTickMode.None;
    public bool MergeIntoExistingAxes { get; private set; }
    public MathExpressionEvaluator? CompiledEvaluator { get; private set; }

    public FunctionPlotWindow(Color curveColor, double curveThickness, bool hasExistingAxes = false)
    {
        _curveColor = curveColor;
        _curveThickness = curveThickness;
        InitializeComponent();
        BtnMergePlot.Visibility = hasExistingAxes ? Visibility.Visible : Visibility.Collapsed;
        PreviewCurvePath.Stroke = new SolidColorBrush(curveColor == Color.FromRgb(17, 24, 39) ? Color.FromRgb(56, 189, 248) : curveColor);
        _isReady = true;
        UpdatePreview();
        Services.TouchNumericDrag.AttachToWindow(this);
        Services.WindowMotionHelper.AttachEntranceAnimation(this);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void PresetExpr_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string expr)
        {
            ExprInput.Text = expr;
            ExprInput.CaretIndex = expr.Length;
        }
    }

    private void InsertToken_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string token)
            return;

        int caret = Math.Clamp(ExprInput.CaretIndex, 0, ExprInput.Text.Length);
        string text = ExprInput.Text;
        ExprInput.Text = text[..caret] + token + text[caret..];
        int offset = token switch
        {
            "\\frac{}{}" => 6,
            "\\sqrt{}" => 6,
            "\\sqrt[]{}" => 6,
            "^{}" => 2,
            "\\log_{}()" => 6,
            _ when token.EndsWith("()", StringComparison.Ordinal) ||
                   token.EndsWith("(,)", StringComparison.Ordinal) ||
                   token.EndsWith("(2,)", StringComparison.Ordinal) => token.Length - 1,
            _ => token.Length
        };
        ExprInput.CaretIndex = caret + offset;
        ExprInput.Focus();
    }

    private void Input_Changed(object sender, TextChangedEventArgs e)
    {
        if (_isReady) UpdatePreview();
    }

    private void ChkAxes_Changed(object sender, RoutedEventArgs e)
    {
        if (_isReady) UpdatePreview();
    }

    private void TickMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        BtnTickNone.IsChecked = ReferenceEquals(sender, BtnTickNone);
        BtnTickUnit.IsChecked = ReferenceEquals(sender, BtnTickUnit);
        BtnTickKey.IsChecked = ReferenceEquals(sender, BtnTickKey);
        BtnTickAll.IsChecked = ReferenceEquals(sender, BtnTickAll);
        UpdatePreview();
    }

    private void AxesColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            try
            {
                _axesColor = (Color)ColorConverter.ConvertFromString(hex);
                PreviewAxesPath.Stroke = new SolidColorBrush(_axesColor);
            }
            catch { }
        }
    }

    private void BtnCustomAxesColor_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ColorPickerWindow(_axesColor) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            _axesColor = picker.SelectedColor;
            PreviewAxesPath.Stroke = new SolidColorBrush(_axesColor);
        }
    }

    private void UpdatePreview()
    {
        if (FormulaPreview != null)
        {
            string rawExpr = ExprInput.Text.Trim();
            FormulaPreview.Formula = string.IsNullOrWhiteSpace(rawExpr) ? "y = ?" : $"y = {rawExpr}";
        }

        if (!double.TryParse(XMinBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double xMin) ||
            !double.TryParse(XMaxBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double xMax) ||
            !double.TryParse(YMinBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double yMin) ||
            !double.TryParse(YMaxBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double yMax) ||
            xMax <= xMin || yMax <= yMin)
        {
            ShowError("请输入有效的坐标范围（最大值必须大于最小值）");
            return;
        }

        XMin = xMin; XMax = xMax; YMin = yMin; YMax = yMax;

        try
        {
            var eval = MathExpressionEvaluator.Compile(ExprInput.Text);
            CompiledEvaluator = eval;
            ErrorText.Visibility = Visibility.Collapsed;
            BtnPlot.IsEnabled = true;

            Rect rect = new(14, 12, 472, 150);
            double viewXMin = Math.Min(-10.0, XMin);
            double viewXMax = Math.Max(10.0, XMax);
            double viewYMin = Math.Min(-6.0, YMin);
            double viewYMax = Math.Max(6.0, YMax);
            double pxPerUnit = Math.Min(rect.Width / Math.Max(1e-4, viewXMax - viewXMin), rect.Height / Math.Max(1e-4, viewYMax - viewYMin));
            Point origin = new(
                rect.Left + rect.Width * 0.5 - (viewXMin + viewXMax) * 0.5 * pxPerUnit,
                rect.Top + rect.Height * 0.5 + (viewYMin + viewYMax) * 0.5 * pxPerUnit);
            PreviewAxesPath.Visibility = IncludeAxes ? Visibility.Visible : Visibility.Collapsed;
            PreviewAxesLabelsCanvas.Visibility = IncludeAxes ? Visibility.Visible : Visibility.Collapsed;
            PreviewAxesLabelsCanvas.Children.Clear();
            if (IncludeAxes)
            {
                var tickMode = SelectedTickMode;
                PreviewAxesPath.Data = BuildAxesGeometry(rect, origin, pxPerUnit, 8, tickMode);
                PopulatePreviewLabels(rect, origin, pxPerUnit, tickMode, ShowPositiveDirection);
            }

            PreviewCurvePath.Data = MathExpressionEvaluator.BuildFunctionGeometryFixedScale(eval, origin, pxPerUnit, XMin, XMax, YMin, YMax, rect, 480);
        }
        catch (Exception ex)
        {
            CompiledEvaluator = null;
            ShowError(ex.Message);
        }
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
        BtnPlot.IsEnabled = false;
        PreviewCurvePath.Data = Geometry.Empty;
    }

    public static StreamGeometry BuildCleanAxesAtOrigin(Rect rect, Point origin, double arrowLen) =>
        BuildAxesGeometry(rect, origin, 0, arrowLen, AxesTickMode.None);

    public static StreamGeometry BuildAxesGeometry(Rect rect, Point origin, double pxPerUnit, double arrowLen, AxesTickMode tickMode)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();

        double ox = Math.Clamp(origin.X, rect.Left + 8, rect.Right - 8);
        double oy = Math.Clamp(origin.Y, rect.Top + 8, rect.Bottom - 8);

        // X 轴
        ctx.BeginFigure(new Point(rect.Left, oy), false, false);
        ctx.LineTo(new Point(rect.Right, oy), true, true);
        ctx.BeginFigure(new Point(rect.Right - arrowLen, oy - arrowLen * 0.45), false, false);
        ctx.LineTo(new Point(rect.Right, oy), true, true);
        ctx.LineTo(new Point(rect.Right - arrowLen, oy + arrowLen * 0.45), true, true);

        // Y 轴
        ctx.BeginFigure(new Point(ox, rect.Bottom), false, false);
        ctx.LineTo(new Point(ox, rect.Top), true, true);
        ctx.BeginFigure(new Point(ox - arrowLen * 0.45, rect.Top + arrowLen), false, false);
        ctx.LineTo(new Point(ox, rect.Top), true, true);
        ctx.LineTo(new Point(ox + arrowLen * 0.45, rect.Top + arrowLen), true, true);

        if (tickMode != AxesTickMode.None && pxPerUnit > 2.0)
        {
            double tickHalf = Math.Clamp(arrowLen * 0.42, 3.0, 5.5);
            foreach (int n in EnumerateAxisTickValues(rect.Left + 10, rect.Right - arrowLen - 6, ox, pxPerUnit, tickMode, positiveIsUp: false))
            {
                double x = ox + n * pxPerUnit;
                ctx.BeginFigure(new Point(x, oy - tickHalf), false, false);
                ctx.LineTo(new Point(x, oy + tickHalf), true, true);
            }
            foreach (int n in EnumerateAxisTickValues(rect.Top + arrowLen + 6, rect.Bottom - 10, oy, pxPerUnit, tickMode, positiveIsUp: true))
            {
                double y = oy - n * pxPerUnit;
                ctx.BeginFigure(new Point(ox - tickHalf, y), false, false);
                ctx.LineTo(new Point(ox + tickHalf, y), true, true);
            }
        }

        sg.Freeze();
        return sg;
    }

    public static List<int> EnumerateAxisTickValues(double minCoord, double maxCoord, double originCoord, double pxPerUnit, AxesTickMode mode, bool positiveIsUp)
    {
        var list = new List<int>();
        if (mode == AxesTickMode.None || pxPerUnit < 2.0 || maxCoord <= minCoord)
            return list;

        int minN = positiveIsUp
            ? (int)Math.Ceiling((originCoord - maxCoord) / pxPerUnit)
            : (int)Math.Ceiling((minCoord - originCoord) / pxPerUnit);
        int maxN = positiveIsUp
            ? (int)Math.Floor((originCoord - minCoord) / pxPerUnit)
            : (int)Math.Floor((maxCoord - originCoord) / pxPerUnit);

        if (mode == AxesTickMode.UnitOnly)
        {
            if (1 >= minN && 1 <= maxN) list.Add(1);
            return list;
        }
        if (mode == AxesTickMode.UnitAndKey)
        {
            // 「1 与智能要点」的普通刻度只保留单位刻度 1；其它短刻度/数字由智能引擎按重要坐标动态补充，
            // 不再铺 10、15、20 这类等距数字（它们仍可在「全部整数刻度」模式中显示）。
            if (1 >= minN && 1 <= maxN && pxPerUnit >= 8.0) list.Add(1);
            return list;
        }

        int keyStep = PickKeyTickStep(pxPerUnit);
        int allStep = pxPerUnit < 16.0 ? PickKeyTickStep(pxPerUnit) : 1;

        var set = new SortedSet<int>();
        if (1 >= minN && 1 <= maxN && pxPerUnit >= 8.0)
            set.Add(1);

        int step = mode == AxesTickMode.UnitAndKey ? keyStep : allStep;
        int lo = (int)Math.Ceiling((double)minN / step) * step;
        for (int n = lo; n <= maxN; n += step)
        {
            if (n != 0)
                set.Add(n);
        }

        list.AddRange(set);
        return list;
    }

    private static int PickKeyTickStep(double pxPerUnit)
    {
        int[] candidates = [2, 5, 10, 20, 50, 100];
        foreach (int step in candidates)
        {
            if (step * pxPerUnit >= 34.0)
                return step;
        }
        return 100;
    }

    private void PopulatePreviewLabels(Rect rect, Point origin, double pxPerUnit, AxesTickMode tickMode, bool showPositiveDir)
    {
        double ox = Math.Clamp(origin.X, rect.Left + 8, rect.Right - 8);
        double oy = Math.Clamp(origin.Y, rect.Top + 8, rect.Bottom - 8);
        Brush lblBrush = new SolidColorBrush(_axesColor);
        lblBrush.Freeze();

        void AddLbl(string text, double x, double y, bool italic = false)
        {
            var tb = new TextBlock
            {
                Text = text,
                Foreground = lblBrush,
                FontSize = 10,
                FontStyle = italic ? FontStyles.Italic : FontStyles.Normal,
                FontFamily = new FontFamily("Cambria Math, Consolas, Microsoft YaHei UI"),
                Opacity = 0.85
            };
            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            PreviewAxesLabelsCanvas.Children.Add(tb);
        }

        AddLbl("O", ox - 11, oy + 2, italic: true);
        if (showPositiveDir)
        {
            AddLbl("x", rect.Right - 10, oy + 3, italic: true);
            AddLbl("y", ox + 6, rect.Top - 2, italic: true);
        }

        if (tickMode == AxesTickMode.None || pxPerUnit < 4.0)
            return;

        foreach (int n in EnumerateAxisTickValues(rect.Left + 14, rect.Right - 16, ox, pxPerUnit, tickMode, positiveIsUp: false))
        {
            double x = ox + n * pxPerUnit;
            AddLbl(n.ToString(CultureInfo.InvariantCulture), x - (n < 0 ? 6 : 3), oy + 4);
        }

        foreach (int n in EnumerateAxisTickValues(rect.Top + 14, rect.Bottom - 12, oy, pxPerUnit, tickMode, positiveIsUp: true))
        {
            double y = oy - n * pxPerUnit;
            AddLbl(n.ToString(CultureInfo.InvariantCulture), ox + 5, y - 7);
        }
    }

    public List<InkStrokeData> BuildCanvasStrokes(Rect canvasPlotRect)
    {
        var result = new List<InkStrokeData>();
        if (CompiledEvaluator == null)
            return result;

        Point origin = new(canvasPlotRect.Left + canvasPlotRect.Width * 0.5, canvasPlotRect.Top + canvasPlotRect.Height * 0.5);
        double pxPerUnit = Math.Min(canvasPlotRect.Width / 20.0, canvasPlotRect.Height / 12.0);

        // 坐标轴按用户输入的 X/Y 范围自由延展（不设上限），同时保持固定等比单位刻度
        double axesLeft = Math.Min(canvasPlotRect.Left, origin.X + XMin * pxPerUnit - 18);
        double axesRight = Math.Max(canvasPlotRect.Right, origin.X + XMax * pxPerUnit + 18);
        double axesTop = Math.Min(canvasPlotRect.Top, origin.Y - YMax * pxPerUnit - 18);
        double axesBottom = Math.Max(canvasPlotRect.Bottom, origin.Y - YMin * pxPerUnit + 18);
        Rect axesRect = new(axesLeft, axesTop, Math.Max(40, axesRight - axesLeft), Math.Max(40, axesBottom - axesTop));
        double oxRatio = Math.Clamp((origin.X - axesRect.Left) / axesRect.Width, 0.0, 1.0);
        double oyRatio = Math.Clamp((origin.Y - axesRect.Top) / axesRect.Height, 0.0, 1.0);

        if (IncludeAxes)
        {
            var tickMode = SelectedTickMode;
            bool showPosDir = ShowPositiveDirection;
            var axesGeo = BuildAxesGeometry(axesRect, origin, pxPerUnit, 12, tickMode);
            result.Add(new InkStrokeData
            {
                Color = _axesColor,
                BaseThickness = Math.Max(2.2, _curveThickness * 0.42),
                PenStyle = PenStyle.Ballpoint,
                ShapeMode = ToolMode.ShapeAxes,
                ShapeStart = axesRect.TopLeft,
                ShapeEnd = axesRect.BottomRight,
                ShowCircleCenterO = true,
                ShowAxesPositiveDirection = showPosDir,
                AxesTickMode = tickMode,
                AxesPxPerUnit = pxPerUnit,
                AxesOriginRatioX = oxRatio,
                AxesOriginRatioY = oyRatio,
                AxesXMin = XMin,
                AxesXMax = XMax,
                AxesYMin = YMin,
                AxesYMax = YMax,
                CachedGeometry = axesGeo,
                Bounds = axesGeo.Bounds,
                IsFinalized = true
            });
        }

        var curveGeo = MathExpressionEvaluator.BuildFunctionGeometryFixedScale(CompiledEvaluator, origin, pxPerUnit, XMin, XMax, YMin, YMax, clipRect: null, samples: 900);
        var bounds = curveGeo.Bounds;
        if (bounds.IsEmpty)
            bounds = axesRect;
        bounds.Inflate(_curveThickness + 6, _curveThickness + 6);
        result.Add(new InkStrokeData
        {
            Color = _curveColor,
            BaseThickness = Math.Max(3.0, _curveThickness * 0.72),
            PenStyle = PenStyle.Ballpoint,
            ShapeMode = ToolMode.CustomFunction,
            ShapeStart = axesRect.TopLeft,
            ShapeEnd = axesRect.BottomRight,
            AxesPxPerUnit = pxPerUnit,
            AxesOriginRatioX = oxRatio,
            AxesOriginRatioY = oyRatio,
            AxesXMin = XMin,
            AxesXMax = XMax,
            AxesYMin = YMin,
            AxesYMax = YMax,
            FunctionExpression = CompiledEvaluator.NormalizedExpression,
            CachedGeometry = curveGeo,
            Bounds = bounds,
            IsFinalized = true
        });

        return result;
    }

    /// <summary>
    /// 直接按目标坐标系的固定单位比例与原点位置绘制函数曲线，严格使用用户输入的 X/Y 取值范围（无人工上限）
    /// </summary>
    public InkStrokeData? BuildMergedFunctionStroke(InkStrokeData targetAxes)
    {
        if (CompiledEvaluator == null)
            return null;

        Rect targetRect = new(targetAxes.ShapeStart, targetAxes.ShapeEnd);
        if (targetRect.Width < 20 || targetRect.Height < 20)
            targetRect = targetAxes.Bounds;
        if (targetRect.Width < 20 || targetRect.Height < 20)
            return null;

        Point origin = SeewoInkCanvas.GetAxesOriginPoint(targetAxes);
        double refSpanX = targetAxes.AxesXMax > targetAxes.AxesXMin ? Math.Max(20.0, targetAxes.AxesXMax - targetAxes.AxesXMin) : 20.0;
        double refSpanY = targetAxes.AxesYMax > targetAxes.AxesYMin ? Math.Max(12.0, targetAxes.AxesYMax - targetAxes.AxesYMin) : 12.0;
        double pxPerUnit = Math.Min(targetRect.Width / refSpanX, targetRect.Height / refSpanY);

        var curveGeo = MathExpressionEvaluator.BuildFunctionGeometryFixedScale(CompiledEvaluator, origin, pxPerUnit, XMin, XMax, YMin, YMax, clipRect: null, samples: 900);
        var bounds = curveGeo.Bounds;
        if (bounds.IsEmpty)
            bounds = targetRect;
        bounds.Inflate(_curveThickness + 6, _curveThickness + 6);
        return new InkStrokeData
        {
            Color = _curveColor,
            BaseThickness = Math.Max(3.0, _curveThickness * 0.72),
            PenStyle = PenStyle.Ballpoint,
            ShapeMode = ToolMode.CustomFunction,
            ShapeStart = targetRect.TopLeft,
            ShapeEnd = targetRect.BottomRight,
            AxesPxPerUnit = pxPerUnit,
            AxesOriginRatioX = targetAxes.AxesOriginRatioX,
            AxesOriginRatioY = targetAxes.AxesOriginRatioY,
            AxesXMin = XMin,
            AxesXMax = XMax,
            AxesYMin = YMin,
            AxesYMax = YMax,
            FunctionExpression = CompiledEvaluator.NormalizedExpression,
            CachedGeometry = curveGeo,
            Bounds = bounds,
            IsFinalized = true
        };
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnMergePlot_Click(object sender, RoutedEventArgs e)
    {
        if (CompiledEvaluator == null)
            return;
        MergeIntoExistingAxes = true;
        DialogResult = true;
        Close();
    }

    private void BtnPlot_Click(object sender, RoutedEventArgs e)
    {
        if (CompiledEvaluator == null)
            return;
        MergeIntoExistingAxes = false;
        DialogResult = true;
        Close();
    }
}

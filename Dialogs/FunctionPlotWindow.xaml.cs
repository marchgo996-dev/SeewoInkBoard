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
    public MathExpressionEvaluator? CompiledEvaluator { get; private set; }

    public FunctionPlotWindow(Color curveColor, double curveThickness)
    {
        _curveColor = curveColor;
        _curveThickness = curveThickness;
        InitializeComponent();
        PreviewCurvePath.Stroke = new SolidColorBrush(curveColor == Color.FromRgb(17, 24, 39) ? Color.FromRgb(56, 189, 248) : curveColor);
        _isReady = true;
        UpdatePreview();
        Services.TouchNumericDrag.AttachToWindow(this);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void PresetExpr_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string expr)
        {
            ExprInput.Text = expr;
            ExprInput.CaretIndex = expr.Length;
        }
    }

    private void Input_Changed(object sender, TextChangedEventArgs e)
    {
        if (_isReady) UpdatePreview();
    }

    private void ChkAxes_Changed(object sender, RoutedEventArgs e)
    {
        if (_isReady) UpdatePreview();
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

            Rect rect = new(14, 12, 430, 162);
            PreviewAxesPath.Visibility = IncludeAxes ? Visibility.Visible : Visibility.Collapsed;
            if (IncludeAxes)
            {
                PreviewAxesPath.Data = BuildCleanAxesForRange(rect, XMin, XMax, YMin, YMax, 8);
            }

            PreviewCurvePath.Data = MathExpressionEvaluator.BuildFunctionGeometry(eval, rect, XMin, XMax, YMin, YMax, 420);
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

    public static StreamGeometry BuildCleanAxesForRange(Rect rect, double xMin, double xMax, double yMin, double yMax, double arrowLen)
    {
        var sg = new StreamGeometry();
        using var ctx = sg.Open();

        // 计算原点在画布上的位置（若 0 不在范围内则贴边）
        double ox = rect.Left + Math.Clamp((0 - xMin) / (xMax - xMin), 0.05, 0.95) * rect.Width;
        double oy = rect.Bottom - Math.Clamp((0 - yMin) / (yMax - yMin), 0.05, 0.95) * rect.Height;

        // X 轴（无刻度）
        ctx.BeginFigure(new Point(rect.Left, oy), false, false);
        ctx.LineTo(new Point(rect.Right, oy), true, true);
        ctx.BeginFigure(new Point(rect.Right - arrowLen, oy - arrowLen * 0.45), false, false);
        ctx.LineTo(new Point(rect.Right, oy), true, true);
        ctx.LineTo(new Point(rect.Right - arrowLen, oy + arrowLen * 0.45), true, true);

        // Y 轴（无刻度）
        ctx.BeginFigure(new Point(ox, rect.Bottom), false, false);
        ctx.LineTo(new Point(ox, rect.Top), true, true);
        ctx.BeginFigure(new Point(ox - arrowLen * 0.45, rect.Top + arrowLen), false, false);
        ctx.LineTo(new Point(ox, rect.Top), true, true);
        ctx.LineTo(new Point(ox + arrowLen * 0.45, rect.Top + arrowLen), true, true);

        sg.Freeze();
        return sg;
    }

    public List<InkStrokeData> BuildCanvasStrokes(Rect canvasPlotRect)
    {
        var result = new List<InkStrokeData>();
        if (CompiledEvaluator == null)
            return result;

        if (IncludeAxes)
        {
            var axesGeo = BuildCleanAxesForRange(canvasPlotRect, XMin, XMax, YMin, YMax, 12);
            result.Add(new InkStrokeData
            {
                Color = _axesColor,
                BaseThickness = Math.Max(2.2, _curveThickness * 0.42),
                PenStyle = PenStyle.Ballpoint,
                ShapeMode = ToolMode.ShapeAxes,
                CachedGeometry = axesGeo,
                Bounds = axesGeo.Bounds,
                IsFinalized = true
            });
        }

        var curveGeo = MathExpressionEvaluator.BuildFunctionGeometry(CompiledEvaluator, canvasPlotRect, XMin, XMax, YMin, YMax, 750);
        var bounds = curveGeo.Bounds;
        bounds.Inflate(_curveThickness + 6, _curveThickness + 6);
        result.Add(new InkStrokeData
        {
            Color = _curveColor,
            BaseThickness = Math.Max(3.0, _curveThickness * 0.72),
            PenStyle = PenStyle.Ballpoint,
            ShapeMode = ToolMode.CustomFunction,
            CachedGeometry = curveGeo,
            Bounds = bounds,
            IsFinalized = true
        });

        return result;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnPlot_Click(object sender, RoutedEventArgs e)
    {
        if (CompiledEvaluator == null)
            return;
        DialogResult = true;
        Close();
    }
}

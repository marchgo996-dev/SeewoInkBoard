using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 触屏交互式教学几何教具层（教学直尺 + 180° 量角器 + 交互式圆规 + 45°/30°60° 三角板）：
/// - 支持单指拖动、双指捏合缩放/旋转、旋钮调节、量角器可动测角线
/// - 圆规支持拖动针脚定位圆心、调节半径（cm 实时读数）、旋转笔尖直接绘制真圆弧/整圆
/// - 三角板支持一键切换 45° / 30°60°，三边均支持画笔磁吸划线（实时显示厘米长度）
/// </summary>
public sealed class GeometryToolsOverlay : FrameworkElement
{
    private enum ActiveDragKind
    {
        None,
        RulerMove,
        RulerRotateResize,
        ProtractorMove,
        ProtractorRotateScale,
        ProtractorRay,
        CompassMoveCenter,
        CompassResizeRadius,
        CompassDrawSweep,
        SetSquareMove,
        SetSquareRotateResize
    }

    private enum ManipulateTarget
    {
        Ruler,
        Protractor,
        SetSquare
    }

    private enum SnapMode
    {
        None,
        RulerTop,
        RulerBottom,
        ProtractorArc,
        ProtractorBase,
        SetSquareBottom,
        SetSquareLeft,
        SetSquareHypotenuse
    }

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _visual = new();

    // 直尺状态（屏幕 DIP 坐标，1cm ≈ 37.8 DIP）
    private const double DipPerCm = 37.795;
    private Point _rulerCenter = new(640, 460);
    private double _rulerLength = 560; // ~15cm
    private const double RulerHeight = 86;
    private double _rulerAngleDeg;
    private double? _rulerLiveDrawCm;

    // 量角器状态（半圆，圆心在底边中点）
    private Point _protractorOrigin = new(640, 520);
    private double _protractorRadius = 230;
    private double _protractorAngleDeg;
    private double _protractorRayDeg = 60.0; // 0..180 可动测角线
    private double? _protractorLiveSweepDeg;

    // 圆规状态（针脚圆心 + 半径臂 + 铅笔扫弧）
    private Point _compassCenter = new(640, 480);
    private double _compassRadius = 155;
    private double _compassAngleDeg;
    private double _compassSweepStartDeg;
    private double _compassSweepAccumDeg;
    private double _compassPrevAngleDeg;
    private bool _isCompassSweeping;

    // 三角板状态（直角顶点为局部原点 (0,0)，底边沿 +X，竖边沿 -Y）
    private Point _setSquareOrigin = new(520, 620);
    private double _setSquareLegW = 300;
    private bool _setSquareIs3060;
    private double _setSquareAngleDeg;
    private double? _setSquareLiveDrawCm;

    // 交互状态
    private ActiveDragKind _dragKind = ActiveDragKind.None;
    private Point _dragStartScreen;
    private Point _dragStartOrigin;
    private double _dragStartAngle;
    private double _dragStartSize;
    private ManipulateTarget _manipTarget = ManipulateTarget.Ruler;

    // 磁吸绘图锁定状态
    private SnapMode _snapMode = SnapMode.None;
    private double _snapStartParam;

    private static readonly Typeface UiTypeface = new(new FontFamily("Consolas, Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly SolidColorBrush BodyFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(216, 248, 250, 252)));
    private static readonly SolidColorBrush CompassLegBrush = Freeze(new SolidColorBrush(Color.FromArgb(240, 226, 232, 240)));
    private static readonly SolidColorBrush TickMajorBrush = Freeze(new SolidColorBrush(Color.FromRgb(15, 23, 42)));
    private static readonly SolidColorBrush TickMinorBrush = Freeze(new SolidColorBrush(Color.FromArgb(170, 51, 65, 85)));
    private static readonly SolidColorBrush DangerFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(239, 68, 68)));
    private static readonly SolidColorBrush GreenDrawBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)));
    private static readonly Pen TickMajorPen = FreezePen(TickMajorBrush, 1.5);
    private static readonly Pen TickMedPen = FreezePen(TickMinorBrush, 1.15);
    private static readonly Pen TickMinorPen = FreezePen(TickMinorBrush, 0.85);
    private static readonly Pen MetalArmPen = FreezePen(Freeze(new SolidColorBrush(Color.FromRgb(71, 85, 105))), 3.2);
    private static readonly Pen CompassPreviewDashPen = FreezeDashPen(Freeze(new SolidColorBrush(Color.FromArgb(135, 100, 116, 139))), 1.3);

    // 主题自适应强调色画刷/画笔
    private SolidColorBrush BodyBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(235, 37, 99, 235)));
    private SolidColorBrush AccentFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
    private SolidColorBrush AccentSoftBrush = Freeze(new SolidColorBrush(Color.FromArgb(38, 37, 99, 235)));
    private SolidColorBrush RayBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
    private Pen BorderPen = FreezePen(Freeze(new SolidColorBrush(Color.FromArgb(235, 37, 99, 235))), 2.0);
    private Pen RayPen = FreezePen(Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235))), 2.2);

    public void ApplyThemeAccent(Color accent)
    {
        BodyBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(230, accent.R, accent.G, accent.B)));
        AccentFillBrush = Freeze(new SolidColorBrush(accent));
        AccentSoftBrush = Freeze(new SolidColorBrush(Color.FromArgb(38, accent.R, accent.G, accent.B)));
        RayBrush = AccentFillBrush;
        BorderPen = FreezePen(BodyBorderBrush, 2.0);
        RayPen = FreezePen(RayBrush, 2.2);
        if (IsAnyToolVisible)
            Redraw();
    }

    public bool IsRulerVisible { get; private set; }
    public bool IsProtractorVisible { get; private set; }
    public bool IsCompassVisible { get; private set; }
    public bool IsSetSquareVisible { get; private set; }
    public bool IsAnyToolVisible => IsRulerVisible || IsProtractorVisible || IsCompassVisible || IsSetSquareVisible;

    public event EventHandler? VisibilityStateChanged;
    public event Action<Point, double, double, double>? CompassArcUpdated;
    public event Action<Point, double, double, double>? CompassArcCompleted;

    public GeometryToolsOverlay()
    {
        _visuals = new VisualCollection(this) { _visual };
        IsManipulationEnabled = true;
        Focusable = false;
        TouchNumericDrag.DisableSystemTouchInterference(this);
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    private double SetSquareHeight => _setSquareIs3060 ? _setSquareLegW / Math.Sqrt(3.0) : _setSquareLegW;

    public void ToggleRuler(Point screenCenter)
    {
        IsRulerVisible = !IsRulerVisible;
        if (IsRulerVisible)
        {
            _rulerCenter = new Point(screenCenter.X, screenCenter.Y + (IsProtractorVisible ? 90 : 0));
            _rulerAngleDeg = 0;
        }
        Redraw();
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleProtractor(Point screenCenter)
    {
        IsProtractorVisible = !IsProtractorVisible;
        if (IsProtractorVisible)
        {
            _protractorOrigin = new Point(screenCenter.X, screenCenter.Y + 40);
            _protractorAngleDeg = 0;
        }
        Redraw();
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleCompass(Point screenCenter)
    {
        IsCompassVisible = !IsCompassVisible;
        if (IsCompassVisible)
        {
            _compassCenter = screenCenter;
            _compassRadius = 155;
            _compassAngleDeg = 0;
            _isCompassSweeping = false;
            _compassSweepAccumDeg = 0;
        }
        Redraw();
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleSetSquare(Point screenCenter)
    {
        IsSetSquareVisible = !IsSetSquareVisible;
        if (IsSetSquareVisible)
        {
            _setSquareLegW = 300;
            double h = SetSquareHeight;
            _setSquareOrigin = new Point(screenCenter.X - _setSquareLegW * 0.42, screenCenter.Y + h * 0.45);
            _setSquareAngleDeg = 0;
        }
        Redraw();
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void HideAll()
    {
        if (!IsAnyToolVisible) return;
        IsRulerVisible = false;
        IsProtractorVisible = false;
        IsCompassVisible = false;
        IsSetSquareVisible = false;
        _snapMode = SnapMode.None;
        _isCompassSweeping = false;
        Redraw();
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 笔迹/激光笔磁吸接口：靠近直尺、量角器或三角板边缘时自动吸附，返回吸附后的屏幕坐标
    /// </summary>
    public Point ApplyMagneticSnap(Point screenPos, bool isStartOfStroke)
    {
        if (!IsRulerVisible && !IsProtractorVisible && !IsSetSquareVisible)
            return screenPos;

        if (isStartOfStroke)
        {
            _snapMode = SnapMode.None;
            _rulerLiveDrawCm = null;
            _protractorLiveSweepDeg = null;
            _setSquareLiveDrawCm = null;

            const double snapThreshold = 16.0;
            double bestDist = snapThreshold;

            if (IsRulerVisible)
            {
                Point local = ToRulerLocal(screenPos);
                double halfL = _rulerLength * 0.5 + 16;
                double halfH = RulerHeight * 0.5;
                if (Math.Abs(local.X) <= halfL)
                {
                    double dTop = Math.Abs(local.Y - (-halfH));
                    if (dTop < bestDist)
                    {
                        bestDist = dTop;
                        _snapMode = SnapMode.RulerTop;
                        _snapStartParam = Math.Clamp(local.X, -_rulerLength * 0.5, _rulerLength * 0.5);
                    }

                    double dBot = Math.Abs(local.Y - halfH);
                    if (dBot < bestDist)
                    {
                        bestDist = dBot;
                        _snapMode = SnapMode.RulerBottom;
                        _snapStartParam = Math.Clamp(local.X, -_rulerLength * 0.5, _rulerLength * 0.5);
                    }
                }
            }

            if (IsProtractorVisible)
            {
                Point local = ToProtractorLocal(screenPos);
                double r = Math.Sqrt(local.X * local.X + local.Y * local.Y);
                if (local.Y <= 8 && Math.Abs(r - _protractorRadius) < bestDist)
                {
                    bestDist = Math.Abs(r - _protractorRadius);
                    _snapMode = SnapMode.ProtractorArc;
                    _snapStartParam = Math.Atan2(-local.Y, local.X) * 180.0 / Math.PI;
                }
                else if (Math.Abs(local.Y) < bestDist && Math.Abs(local.X) <= _protractorRadius + 12)
                {
                    bestDist = Math.Abs(local.Y);
                    _snapMode = SnapMode.ProtractorBase;
                    _snapStartParam = Math.Clamp(local.X, -_protractorRadius, _protractorRadius);
                }
            }

            if (IsSetSquareVisible)
            {
                Point local = ToSetSquareLocal(screenPos);
                double w = _setSquareLegW;
                double h = SetSquareHeight;

                // 1. 底边 (0,0)->(w,0)
                if (local.X >= -12 && local.X <= w + 12 && Math.Abs(local.Y) < bestDist)
                {
                    bestDist = Math.Abs(local.Y);
                    _snapMode = SnapMode.SetSquareBottom;
                    _snapStartParam = Math.Clamp(local.X, 0, w);
                }

                // 2. 左直角边 (0,0)->(0,-h)
                if (local.Y <= 12 && local.Y >= -h - 12 && Math.Abs(local.X) < bestDist)
                {
                    bestDist = Math.Abs(local.X);
                    _snapMode = SnapMode.SetSquareLeft;
                    _snapStartParam = Math.Clamp(-local.Y, 0, h);
                }

                // 3. 斜边 (0,-h)->(w,0)
                double hypLen = Math.Sqrt(w * w + h * h);
                if (hypLen > 10)
                {
                    double ux = w / hypLen, uy = h / hypLen; // 从 (0,-h) 到 (w,0) 的单位方向
                    double relX = local.X - 0;
                    double relY = local.Y - (-h);
                    double proj = relX * ux + relY * uy;
                    if (proj >= -14 && proj <= hypLen + 14)
                    {
                        double perp = Math.Abs(relX * (-uy) + relY * ux);
                        if (perp < bestDist)
                        {
                            bestDist = perp;
                            _snapMode = SnapMode.SetSquareHypotenuse;
                            _snapStartParam = Math.Clamp(proj, 0, hypLen);
                        }
                    }
                }
            }
        }

        if (_snapMode == SnapMode.None)
            return screenPos;

        if (_snapMode is SnapMode.RulerTop or SnapMode.RulerBottom && IsRulerVisible)
        {
            Point local = ToRulerLocal(screenPos);
            double edgeY = _snapMode == SnapMode.RulerTop ? -RulerHeight * 0.5 : RulerHeight * 0.5;
            if (Math.Abs(local.Y - edgeY) > 32.0)
            {
                ClearSnapFeedback();
                return screenPos;
            }
            double clampedX = Math.Clamp(local.X, -_rulerLength * 0.5, _rulerLength * 0.5);
            _rulerLiveDrawCm = Math.Abs(clampedX - _snapStartParam) / DipPerCm;
            Redraw();
            return FromRulerLocal(new Point(clampedX, edgeY));
        }

        if (_snapMode == SnapMode.ProtractorArc && IsProtractorVisible)
        {
            Point local = ToProtractorLocal(screenPos);
            double r = Math.Sqrt(local.X * local.X + local.Y * local.Y);
            if (Math.Abs(r - _protractorRadius) > 32.0 || r < 8.0)
            {
                ClearSnapFeedback();
                return screenPos;
            }
            double rad = Math.Atan2(Math.Min(0, local.Y), local.X);
            double deg = Math.Clamp(-rad * 180.0 / Math.PI, 0.0, 180.0);
            _protractorLiveSweepDeg = Math.Abs(deg - _snapStartParam);
            Redraw();
            double snappedRad = -deg * Math.PI / 180.0;
            return FromProtractorLocal(new Point(Math.Cos(snappedRad) * _protractorRadius, Math.Sin(snappedRad) * _protractorRadius));
        }

        if (_snapMode == SnapMode.ProtractorBase && IsProtractorVisible)
        {
            Point local = ToProtractorLocal(screenPos);
            if (Math.Abs(local.Y) > 32.0)
            {
                ClearSnapFeedback();
                return screenPos;
            }
            double clampedX = Math.Clamp(local.X, -_protractorRadius, _protractorRadius);
            return FromProtractorLocal(new Point(clampedX, 0));
        }

        if (_snapMode is SnapMode.SetSquareBottom or SnapMode.SetSquareLeft or SnapMode.SetSquareHypotenuse && IsSetSquareVisible)
        {
            Point local = ToSetSquareLocal(screenPos);
            double w = _setSquareLegW;
            double h = SetSquareHeight;

            if (_snapMode == SnapMode.SetSquareBottom)
            {
                if (Math.Abs(local.Y) > 32.0) { ClearSnapFeedback(); return screenPos; }
                double cx = Math.Clamp(local.X, 0, w);
                _setSquareLiveDrawCm = Math.Abs(cx - _snapStartParam) / DipPerCm;
                Redraw();
                return FromSetSquareLocal(new Point(cx, 0));
            }
            if (_snapMode == SnapMode.SetSquareLeft)
            {
                if (Math.Abs(local.X) > 32.0) { ClearSnapFeedback(); return screenPos; }
                double cy = Math.Clamp(local.Y, -h, 0);
                _setSquareLiveDrawCm = Math.Abs(-cy - _snapStartParam) / DipPerCm;
                Redraw();
                return FromSetSquareLocal(new Point(0, cy));
            }
            double hypLen = Math.Sqrt(w * w + h * h);
            double ux = w / hypLen, uy = h / hypLen;
            double proj = Math.Clamp(local.X * ux + (local.Y + h) * uy, 0, hypLen);
            double distToHyp = Math.Abs(local.X * (-uy) + (local.Y + h) * ux);
            if (distToHyp > 32.0) { ClearSnapFeedback(); return screenPos; }
            _setSquareLiveDrawCm = Math.Abs(proj - _snapStartParam) / DipPerCm;
            Redraw();
            return FromSetSquareLocal(new Point(proj * ux, -h + proj * uy));
        }

        return screenPos;
    }

    public void ClearSnapFeedback()
    {
        if (_snapMode == SnapMode.None && _rulerLiveDrawCm == null && _protractorLiveSweepDeg == null && _setSquareLiveDrawCm == null)
            return;
        _snapMode = SnapMode.None;
        _rulerLiveDrawCm = null;
        _protractorLiveSweepDeg = null;
        _setSquareLiveDrawCm = null;
        Redraw();
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
    {
        Point p = hitTestParameters.HitPoint;
        if (IsCompassVisible && (HitTestCompassInterior(p) != ActiveDragKind.None || IsPointOnCompassClose(p)))
            return new PointHitTestResult(this, p);
        if (IsProtractorVisible && (HitTestProtractorInterior(p) != ActiveDragKind.None || IsPointOnProtractorClose(p)))
            return new PointHitTestResult(this, p);
        if (IsSetSquareVisible && (HitTestSetSquareInterior(p) != ActiveDragKind.None || IsPointOnSetSquareClose(p) || IsPointOnSetSquareModeToggle(p)))
            return new PointHitTestResult(this, p);
        if (IsRulerVisible && (HitTestRulerInterior(p) != ActiveDragKind.None || IsPointOnRulerClose(p)))
            return new PointHitTestResult(this, p);
        return null!;
    }

    #region Mouse & Multi-Touch Manipulation

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        base.OnPreviewTouchDown(e);
        Point p = e.GetTouchPoint(this).Position;
        if (TryHandleActionButtons(p))
            e.Handled = true;
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        base.OnStylusDown(e);
        Point p = e.GetPosition(this);
        if (TryHandleActionButtons(p))
            e.Handled = true;
    }

    private bool TryHandleActionButtons(Point p)
    {
        if (IsCompassVisible && IsPointOnCompassClose(p))
        {
            IsCompassVisible = false;
            _dragKind = ActiveDragKind.None;
            _isCompassSweeping = false;
            Redraw();
            VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (IsProtractorVisible && IsPointOnProtractorClose(p))
        {
            IsProtractorVisible = false;
            _dragKind = ActiveDragKind.None;
            Redraw();
            VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (IsSetSquareVisible)
        {
            if (IsPointOnSetSquareClose(p))
            {
                IsSetSquareVisible = false;
                _dragKind = ActiveDragKind.None;
                Redraw();
                VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
            if (IsPointOnSetSquareModeToggle(p))
            {
                _setSquareIs3060 = !_setSquareIs3060;
                Redraw();
                return true;
            }
        }

        if (IsRulerVisible && IsPointOnRulerClose(p))
        {
            IsRulerVisible = false;
            _dragKind = ActiveDragKind.None;
            Redraw();
            VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        return false;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Point p = e.GetPosition(this);

        if (TryHandleActionButtons(p))
        {
            e.Handled = true;
            return;
        }

        var cKind = IsCompassVisible ? HitTestCompassInterior(p) : ActiveDragKind.None;
        if (cKind != ActiveDragKind.None)
        {
            _dragKind = cKind;
            _dragStartScreen = p;
            _dragStartOrigin = _compassCenter;
            _dragStartAngle = _compassAngleDeg;
            _dragStartSize = _compassRadius;
            if (cKind == ActiveDragKind.CompassDrawSweep)
            {
                Vector v = p - _compassCenter;
                double a = v.Length > 2 ? Math.Atan2(v.Y, v.X) * 180.0 / Math.PI : _compassAngleDeg;
                _compassAngleDeg = a;
                _compassSweepStartDeg = a;
                _compassPrevAngleDeg = a;
                _compassSweepAccumDeg = 0;
                _isCompassSweeping = true;
            }
            CaptureMouse();
            e.Handled = true;
            return;
        }

        var pKind = IsProtractorVisible ? HitTestProtractorInterior(p) : ActiveDragKind.None;
        if (pKind != ActiveDragKind.None)
        {
            _dragKind = pKind;
            _dragStartScreen = p;
            _dragStartOrigin = _protractorOrigin;
            _dragStartAngle = _protractorAngleDeg;
            _dragStartSize = _protractorRadius;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        var sKind = IsSetSquareVisible ? HitTestSetSquareInterior(p) : ActiveDragKind.None;
        if (sKind != ActiveDragKind.None)
        {
            _dragKind = sKind;
            _dragStartScreen = p;
            _dragStartOrigin = _setSquareOrigin;
            _dragStartAngle = _setSquareAngleDeg;
            _dragStartSize = _setSquareLegW;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        var rKind = IsRulerVisible ? HitTestRulerInterior(p) : ActiveDragKind.None;
        if (rKind != ActiveDragKind.None)
        {
            _dragKind = rKind;
            _dragStartScreen = p;
            _dragStartOrigin = _rulerCenter;
            _dragStartAngle = _rulerAngleDeg;
            _dragStartSize = _rulerLength;
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragKind == ActiveDragKind.None || e.LeftButton != MouseButtonState.Pressed)
            return;

        Point p = e.GetPosition(this);
        Vector d = p - _dragStartScreen;

        switch (_dragKind)
        {
            case ActiveDragKind.CompassMoveCenter:
                _compassCenter = _dragStartOrigin + d;
                break;

            case ActiveDragKind.CompassResizeRadius:
            {
                Vector v = p - _compassCenter;
                double rad = _compassAngleDeg * Math.PI / 180.0;
                double proj = v.X * Math.Cos(rad) + v.Y * Math.Sin(rad);
                // 保持平滑线性 1:1 调半径（中点手柄位置在 0.52*R，直接按径向偏移缩放最跟手）
                double deltaRadial = (p - _dragStartScreen).X * Math.Cos(rad) + (p - _dragStartScreen).Y * Math.Sin(rad);
                _compassRadius = Math.Clamp(_dragStartSize + deltaRadial, 55, 420);
                if (proj > 24 && d.Length < 4)
                    _compassRadius = Math.Clamp(_compassRadius, 55, 420);
                break;
            }

            case ActiveDragKind.CompassDrawSweep:
            {
                Vector v = p - _compassCenter;
                if (v.Length > 14)
                {
                    double newAngle = Math.Atan2(v.Y, v.X) * 180.0 / Math.PI;
                    double delta = NormalizeAngle(newAngle - _compassPrevAngleDeg);
                    _compassPrevAngleDeg = newAngle;
                    _compassSweepAccumDeg = Math.Clamp(_compassSweepAccumDeg + delta, -360.0, 360.0);
                    _compassAngleDeg = newAngle;
                    CompassArcUpdated?.Invoke(_compassCenter, _compassRadius, _compassSweepStartDeg, _compassSweepAccumDeg);
                }
                break;
            }

            case ActiveDragKind.SetSquareMove:
                _setSquareOrigin = _dragStartOrigin + d;
                break;

            case ActiveDragKind.SetSquareRotateResize:
            {
                Vector v = p - _setSquareOrigin;
                if (v.Length > 60)
                {
                    double diagAngleLocal = Math.Atan2(-SetSquareHeight * 0.5, _setSquareLegW * 0.5) * 180.0 / Math.PI;
                    double rawDeg = Math.Atan2(v.Y, v.X) * 180.0 / Math.PI - diagAngleLocal;
                    _setSquareAngleDeg = SnapCommonAngle(rawDeg);
                    Vector hypMidLocal = new(_setSquareLegW * 0.5, -SetSquareHeight * 0.5);
                    double origMidDist = hypMidLocal.Length;
                    double ratio = v.Length / Math.Max(40, origMidDist);
                    // Wait: use hypotenuse corner/handle distance directly
                    double hFactor = _setSquareIs3060 ? 1.0 / Math.Sqrt(3.0) : 1.0;
                    double unitMid = Math.Sqrt(0.25 + 0.25 * hFactor * hFactor);
                    _setSquareLegW = Math.Clamp(v.Length / unitMid * 0.85, 160, 560);
                }
                break;
            }

            case ActiveDragKind.RulerMove:
                _rulerCenter = _dragStartOrigin + d;
                break;

            case ActiveDragKind.RulerRotateResize:
            {
                Vector v = p - _rulerCenter;
                if (v.Length > 60)
                {
                    double rawDeg = Math.Atan2(v.Y, v.X) * 180.0 / Math.PI;
                    _rulerAngleDeg = SnapCommonAngle(rawDeg);
                    _rulerLength = Math.Clamp(v.Length * 2.0, 260, 1280);
                }
                break;
            }

            case ActiveDragKind.ProtractorMove:
                _protractorOrigin = _dragStartOrigin + d;
                break;

            case ActiveDragKind.ProtractorRotateScale:
            {
                Vector v = p - _protractorOrigin;
                if (v.Length > 90)
                {
                    double rawDeg = Math.Atan2(v.Y, v.X) * 180.0 / Math.PI;
                    _protractorAngleDeg = SnapCommonAngle(rawDeg);
                    _protractorRadius = Math.Clamp(v.Length, 140, 480);
                }
                break;
            }

            case ActiveDragKind.ProtractorRay:
            {
                Point local = ToProtractorLocal(p);
                if (local.X * local.X + local.Y * local.Y > 100)
                {
                    double deg = Math.Atan2(-local.Y, local.X) * 180.0 / Math.PI;
                    _protractorRayDeg = Math.Clamp(deg, 0.0, 180.0);
                    double nearest15 = Math.Round(_protractorRayDeg / 15.0) * 15.0;
                    if (Math.Abs(_protractorRayDeg - nearest15) < 1.1)
                        _protractorRayDeg = nearest15;
                }
                break;
            }
        }

        Redraw();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragKind != ActiveDragKind.None)
        {
            if (_dragKind == ActiveDragKind.CompassDrawSweep)
            {
                _isCompassSweeping = false;
                double sweep = _compassSweepAccumDeg;
                _compassSweepAccumDeg = 0;
                if (Math.Abs(sweep) >= 6.0)
                    CompassArcCompleted?.Invoke(_compassCenter, _compassRadius, _compassSweepStartDeg, sweep);
                else
                    CompassArcUpdated?.Invoke(_compassCenter, _compassRadius, 0, 0);
            }
            _dragKind = ActiveDragKind.None;
            ReleaseMouseCapture();
            Redraw();
            e.Handled = true;
        }
    }

    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        base.OnManipulationStarting(e);
        var origin = e.Manipulators.FirstOrDefault()?.GetPosition(this) ?? _rulerCenter;

        // 单指交互专属手柄（测角线、圆规画圆/调半径/移针脚、按钮）直接交由鼠标/触摸指针 1:1 驱动
        if ((IsCompassVisible && (IsPointOnCompassClose(origin) || HitTestCompassInterior(origin) != ActiveDragKind.None)) ||
            (IsProtractorVisible && (IsPointOnProtractorClose(origin) || HitTestProtractorInterior(origin) == ActiveDragKind.ProtractorRay)) ||
            (IsSetSquareVisible && (IsPointOnSetSquareClose(origin) || IsPointOnSetSquareModeToggle(origin))) ||
            (IsRulerVisible && IsPointOnRulerClose(origin)))
        {
            e.Cancel();
            return;
        }

        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Translate | ManipulationModes.Rotate | ManipulationModes.Scale;

        if (IsRulerVisible && HitTestRulerInterior(origin) != ActiveDragKind.None)
            _manipTarget = ManipulateTarget.Ruler;
        else if (IsSetSquareVisible && HitTestSetSquareInterior(origin) != ActiveDragKind.None)
            _manipTarget = ManipulateTarget.SetSquare;
        else if (IsProtractorVisible)
            _manipTarget = ManipulateTarget.Protractor;
        else if (IsRulerVisible)
            _manipTarget = ManipulateTarget.Ruler;
        else
            _manipTarget = ManipulateTarget.SetSquare;

        e.Handled = true;
    }

    protected override void OnManipulationDelta(ManipulationDeltaEventArgs e)
    {
        base.OnManipulationDelta(e);
        if (e.Manipulators.Count() < 2)
            return;

        _dragKind = ActiveDragKind.None;
        var delta = e.DeltaManipulation;
        double scale = (delta.Scale.X + delta.Scale.Y) * 0.5;

        if (_manipTarget == ManipulateTarget.Ruler && IsRulerVisible)
        {
            _rulerCenter += delta.Translation;
            _rulerAngleDeg = NormalizeAngle(_rulerAngleDeg + delta.Rotation);
            _rulerLength = Math.Clamp(_rulerLength * scale, 260, 1280);
        }
        else if (_manipTarget == ManipulateTarget.SetSquare && IsSetSquareVisible)
        {
            _setSquareOrigin += delta.Translation;
            _setSquareAngleDeg = NormalizeAngle(_setSquareAngleDeg + delta.Rotation);
            _setSquareLegW = Math.Clamp(_setSquareLegW * scale, 160, 560);
        }
        else if (IsProtractorVisible)
        {
            _protractorOrigin += delta.Translation;
            _protractorAngleDeg = NormalizeAngle(_protractorAngleDeg + delta.Rotation);
            _protractorRadius = Math.Clamp(_protractorRadius * scale, 140, 480);
        }

        Redraw();
        e.Handled = true;
    }

    #endregion

    #region Hit Testing & Coordinate Transforms

    private Point ToRulerLocal(Point screen)
    {
        Vector v = screen - _rulerCenter;
        double rad = -_rulerAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return new Point(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    private Point FromRulerLocal(Point local)
    {
        double rad = _rulerAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return new Point(_rulerCenter.X + local.X * cos - local.Y * sin, _rulerCenter.Y + local.X * sin + local.Y * cos);
    }

    private Point ToProtractorLocal(Point screen)
    {
        Vector v = screen - _protractorOrigin;
        double rad = -_protractorAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return new Point(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    private Point FromProtractorLocal(Point local)
    {
        double rad = _protractorAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return new Point(_protractorOrigin.X + local.X * cos - local.Y * sin, _protractorOrigin.Y + local.X * sin + local.Y * cos);
    }

    private Point ToSetSquareLocal(Point screen)
    {
        Vector v = screen - _setSquareOrigin;
        double rad = -_setSquareAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return new Point(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    private Point FromSetSquareLocal(Point local)
    {
        double rad = _setSquareAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return new Point(_setSquareOrigin.X + local.X * cos - local.Y * sin, _setSquareOrigin.Y + local.X * sin + local.Y * cos);
    }

    private Point GetCompassHingeScreen()
    {
        double rad = _compassAngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        Point tip = new(_compassCenter.X + cos * _compassRadius, _compassCenter.Y + sin * _compassRadius);
        Point mid = new((_compassCenter.X + tip.X) * 0.5, (_compassCenter.Y + tip.Y) * 0.5);
        double legLift = Math.Clamp(Math.Max(105.0, _compassRadius * 0.78), 105, 220);
        // 尽量使圆规铰链朝上显示，避免倒立遮挡手指
        double nx = sin, ny = -cos;
        if (ny > 0.25) { nx = -nx; ny = -ny; }
        return new Point(mid.X + nx * legLift, mid.Y + ny * legLift);
    }

    private Point GetCompassTipScreen()
    {
        double rad = _compassAngleDeg * Math.PI / 180.0;
        return new Point(_compassCenter.X + Math.Cos(rad) * _compassRadius, _compassCenter.Y + Math.Sin(rad) * _compassRadius);
    }

    private Point GetCompassRadiusHandleScreen()
    {
        double rad = _compassAngleDeg * Math.PI / 180.0;
        return new Point(_compassCenter.X + Math.Cos(rad) * (_compassRadius * 0.52), _compassCenter.Y + Math.Sin(rad) * (_compassRadius * 0.52));
    }

    private bool IsPointOnCompassClose(Point screen)
    {
        Point hinge = GetCompassHingeScreen();
        Point closeBtn = new(hinge.X, hinge.Y - 26);
        return (screen - closeBtn).Length <= 22;
    }

    private ActiveDragKind HitTestCompassInterior(Point screen)
    {
        if ((screen - GetCompassTipScreen()).Length <= 26)
            return ActiveDragKind.CompassDrawSweep;
        if ((screen - _compassCenter).Length <= 26)
            return ActiveDragKind.CompassMoveCenter;
        if ((screen - GetCompassRadiusHandleScreen()).Length <= 22)
            return ActiveDragKind.CompassResizeRadius;
        Point hinge = GetCompassHingeScreen();
        if ((screen - hinge).Length <= 24)
            return ActiveDragKind.CompassMoveCenter;
        return ActiveDragKind.None;
    }

    private bool IsPointOnSetSquareClose(Point screen)
    {
        Point local = ToSetSquareLocal(screen);
        double w = _setSquareLegW;
        double h = SetSquareHeight;
        Point closeBtn = new(w * 0.16, -h * 0.18);
        return (local - closeBtn).Length <= 22;
    }

    private bool IsPointOnSetSquareModeToggle(Point screen)
    {
        Point local = ToSetSquareLocal(screen);
        double w = _setSquareLegW;
        double h = SetSquareHeight;
        Rect pill = new(w * 0.25 - 32, -h * 0.24 - 13, 64, 26);
        return pill.Contains(local);
    }

    private ActiveDragKind HitTestSetSquareInterior(Point screen)
    {
        Point local = ToSetSquareLocal(screen);
        double w = _setSquareLegW;
        double h = SetSquareHeight;

        Point rotKnob = new(w * 0.48, -h * 0.46);
        if ((local - rotKnob).Length <= 22)
            return ActiveDragKind.SetSquareRotateResize;

        // 三角形内部判定（外边留 10px 给画笔磁吸划线）
        if (local.X >= 10 && local.Y <= -10)
        {
            // 斜边方程：local.X / w + (-local.Y) / h <= 1 - inset
            double ratio = local.X / w + (-local.Y) / h;
            if (ratio <= 0.90)
                return ActiveDragKind.SetSquareMove;
        }
        return ActiveDragKind.None;
    }

    private bool IsPointOnRulerClose(Point screen)
    {
        Point local = ToRulerLocal(screen);
        Point closeBtn = new(-_rulerLength * 0.5 + 26, 0);
        return (local - closeBtn).Length <= 26;
    }

    private ActiveDragKind HitTestRulerInterior(Point screen)
    {
        Point local = ToRulerLocal(screen);
        Point rotHandle = new(_rulerLength * 0.5 - 28, 0);
        if ((local - rotHandle).Length <= 22)
            return ActiveDragKind.RulerRotateResize;

        if (Math.Abs(local.X) <= _rulerLength * 0.5 - 4 && Math.Abs(local.Y) <= RulerHeight * 0.5 - 9)
            return ActiveDragKind.RulerMove;

        return ActiveDragKind.None;
    }

    private bool IsPointOnProtractorClose(Point screen)
    {
        Point local = ToProtractorLocal(screen);
        Point closeBtn = new(-_protractorRadius * 0.55, -34);
        return (local - closeBtn).Length <= 26;
    }

    private ActiveDragKind HitTestProtractorInterior(Point screen)
    {
        Point local = ToProtractorLocal(screen);
        double rayRad = -_protractorRayDeg * Math.PI / 180.0;
        Point rayKnob = new(Math.Cos(rayRad) * (_protractorRadius * 0.72), Math.Sin(rayRad) * (_protractorRadius * 0.72));
        if ((local - rayKnob).Length <= 22)
            return ActiveDragKind.ProtractorRay;

        Point scaleKnob = new(_protractorRadius * 0.58, -34);
        if ((local - scaleKnob).Length <= 20)
            return ActiveDragKind.ProtractorRotateScale;

        double r = Math.Sqrt(local.X * local.X + local.Y * local.Y);
        if (local.Y <= -9 && r <= _protractorRadius - 12)
            return ActiveDragKind.ProtractorMove;

        return ActiveDragKind.None;
    }

    private static double SnapCommonAngle(double deg)
    {
        double norm = NormalizeAngle(deg);
        double[] targets = [0, 30, 45, 60, 90, 120, 135, 150, 180, -180, -150, -135, -120, -90, -60, -45, -30];
        foreach (double t in targets)
        {
            if (Math.Abs(norm - t) <= 1.8)
                return t == -180 ? 180 : t;
        }
        return norm;
    }

    private static double NormalizeAngle(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg <= -180) deg += 360;
        return deg;
    }

    #endregion

    #region Vector Rendering

    public void Redraw()
    {
        using var dc = _visual.RenderOpen();
        if (IsRulerVisible)
            DrawRuler(dc);
        if (IsSetSquareVisible)
            DrawSetSquare(dc);
        if (IsProtractorVisible)
            DrawProtractor(dc);
        if (IsCompassVisible)
            DrawCompass(dc);
    }

    private void DrawRuler(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_rulerCenter.X, _rulerCenter.Y));
        dc.PushTransform(new RotateTransform(_rulerAngleDeg));

        double halfL = _rulerLength * 0.5;
        double halfH = RulerHeight * 0.5;
        var rect = new Rect(-halfL, -halfH, _rulerLength, RulerHeight);
        dc.DrawRoundedRectangle(BodyFillBrush, BorderPen, rect, 10, 10);

        if (_snapMode == SnapMode.RulerTop)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(-halfL + 6, -halfH), new Point(halfL - 6, -halfH));
        else if (_snapMode == SnapMode.RulerBottom)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(-halfL + 6, halfH), new Point(halfL - 6, halfH));

        double startX = -halfL + 22;
        double usable = Math.Max(40, _rulerLength - 44);
        int totalMm = (int)Math.Floor(usable / (DipPerCm * 0.1));
        for (int mm = 0; mm <= totalMm; mm++)
        {
            double x = startX + mm * (DipPerCm * 0.1);
            bool isCm = mm % 10 == 0;
            bool isHalf = mm % 5 == 0;
            double tickLen = isCm ? 17 : (isHalf ? 11.5 : 7);
            Pen pen = isCm ? TickMajorPen : (isHalf ? TickMedPen : TickMinorPen);
            dc.DrawLine(pen, new Point(x, -halfH), new Point(x, -halfH + tickLen));
            dc.DrawLine(pen, new Point(x, halfH), new Point(x, halfH - (isCm ? 12 : (isHalf ? 8 : 5))));

            if (isCm)
            {
                int cmVal = mm / 10;
                var ft = MakeText(cmVal.ToString(CultureInfo.InvariantCulture), 10.5, TickMajorBrush);
                dc.DrawText(ft, new Point(x - ft.Width * 0.5, -halfH + 18));
            }
        }

        string badgeText = _rulerLiveDrawCm.HasValue
            ? $"{_rulerAngleDeg:0.0}° · 已画 {_rulerLiveDrawCm.Value:0.1} cm"
            : $"直尺 {_rulerAngleDeg:0.0}°（靠边画直线 / 双指旋转）";
        var badgeFt = MakeText(badgeText, 11.5, AccentFillBrush);
        double bw = badgeFt.Width + 20;
        dc.DrawRoundedRectangle(AccentSoftBrush, null, new Rect(-bw * 0.5, -13, bw, 26), 13, 13);
        dc.DrawText(badgeFt, new Point(-badgeFt.Width * 0.5, -badgeFt.Height * 0.5));

        Point closeCenter = new(-halfL + 26, 0);
        dc.DrawEllipse(DangerFillBrush, null, closeCenter, 13, 13);
        DrawCloseCross(dc, closeCenter);

        Point rotCenter = new(halfL - 28, 0);
        dc.DrawEllipse(AccentFillBrush, null, rotCenter, 14, 14);
        var rotText = MakeText("↻", 13.5, Brushes.White);
        dc.DrawText(rotText, new Point(rotCenter.X - rotText.Width * 0.5, rotCenter.Y - rotText.Height * 0.5 - 1));

        dc.Pop();
        dc.Pop();
    }

    private void DrawSetSquare(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_setSquareOrigin.X, _setSquareOrigin.Y));
        dc.PushTransform(new RotateTransform(_setSquareAngleDeg));

        double w = _setSquareLegW;
        double h = SetSquareHeight;

        var outer = new StreamGeometry();
        using (var ctx = outer.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true, true);
            ctx.LineTo(new Point(w, 0), true, false);
            ctx.LineTo(new Point(0, -h), true, false);
        }
        outer.Freeze();
        dc.DrawGeometry(BodyFillBrush, BorderPen, outer);

        // 内层镂空三角形参考孔
        double inset = 34.0;
        double hypSlope = Math.Sqrt(w * w + h * h);
        double innerMaxX = Math.Max(40, w - inset * (1.0 + hypSlope / h) * 0.5);
        double innerMaxY = Math.Max(40, h - inset * (1.0 + hypSlope / w) * 0.5);
        if (innerMaxX > inset + 24 && innerMaxY > inset + 24)
        {
            var hole = new StreamGeometry();
            using (var ctx = hole.Open())
            {
                ctx.BeginFigure(new Point(inset, -inset), true, true);
                ctx.LineTo(new Point(innerMaxX, -inset), true, false);
                ctx.LineTo(new Point(inset, -innerMaxY), true, false);
            }
            hole.Freeze();
            dc.DrawGeometry(null, TickMinorPen, hole);
        }

        // 磁吸边缘高亮
        if (_snapMode == SnapMode.SetSquareBottom)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(0, 0), new Point(w, 0));
        else if (_snapMode == SnapMode.SetSquareLeft)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(0, 0), new Point(0, -h));
        else if (_snapMode == SnapMode.SetSquareHypotenuse)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(0, -h), new Point(w, 0));

        // 直角标记 + 刻度
        dc.DrawLine(TickMedPen, new Point(14, 0), new Point(14, -14));
        dc.DrawLine(TickMedPen, new Point(0, -14), new Point(14, -14));

        int bottomMm = (int)Math.Floor((w - 22) / (DipPerCm * 0.1));
        for (int mm = 0; mm <= bottomMm; mm += 2)
        {
            double x = mm * (DipPerCm * 0.1);
            bool isCm = mm % 10 == 0;
            double len = isCm ? 13 : 6;
            dc.DrawLine(isCm ? TickMajorPen : TickMinorPen, new Point(x, 0), new Point(x, -len));
            if (isCm && mm > 0)
            {
                var ft = MakeText((mm / 10).ToString(CultureInfo.InvariantCulture), 9.5, TickMajorBrush);
                dc.DrawText(ft, new Point(x - ft.Width * 0.5, -24));
            }
        }

        int leftMm = (int)Math.Floor((h - 22) / (DipPerCm * 0.1));
        for (int mm = 0; mm <= leftMm; mm += 2)
        {
            double y = -mm * (DipPerCm * 0.1);
            bool isCm = mm % 10 == 0;
            double len = isCm ? 13 : 6;
            dc.DrawLine(isCm ? TickMajorPen : TickMinorPen, new Point(0, y), new Point(len, y));
            if (isCm && mm > 0)
            {
                var ft = MakeText((mm / 10).ToString(CultureInfo.InvariantCulture), 9.5, TickMajorBrush);
                dc.DrawText(ft, new Point(15, y - ft.Height * 0.5));
            }
        }

        // 角度读数或边长反馈胶囊
        string degKind = _setSquareIs3060 ? "30°/60°" : "45°";
        string infoText = _setSquareLiveDrawCm.HasValue
            ? $"已画 {_setSquareLiveDrawCm.Value:0.1} cm"
            : $"{degKind} · {_setSquareAngleDeg:0.0}°";
        var infoFt = MakeText(infoText, 11, AccentFillBrush);
        double ibw = infoFt.Width + 16;
        Point infoPos = new(w * 0.34, -h * 0.12);
        dc.DrawRoundedRectangle(AccentSoftBrush, null, new Rect(infoPos.X - ibw * 0.5, infoPos.Y - 12, ibw, 24), 12, 12);
        dc.DrawText(infoFt, new Point(infoPos.X - infoFt.Width * 0.5, infoPos.Y - infoFt.Height * 0.5));

        // 规格切换按钮 (45° <-> 30°/60°)
        Point toggleCenter = new(w * 0.25, -h * 0.24);
        var modeFt = MakeText(_setSquareIs3060 ? "切45°" : "切30/60", 10, Brushes.White);
        dc.DrawRoundedRectangle(AccentFillBrush, null, new Rect(toggleCenter.X - 30, toggleCenter.Y - 12, 60, 24), 12, 12);
        dc.DrawText(modeFt, new Point(toggleCenter.X - modeFt.Width * 0.5, toggleCenter.Y - modeFt.Height * 0.5));

        // 左下关闭按钮
        Point closeCenter = new(w * 0.16, -h * 0.18);
        if ((closeCenter - toggleCenter).Length < 34)
            closeCenter = new Point(28, -28);
        dc.DrawEllipse(DangerFillBrush, null, closeCenter, 12, 12);
        DrawCloseCross(dc, closeCenter);

        // 斜边旁旋转缩放手柄
        Point rotKnob = new(w * 0.48, -h * 0.46);
        dc.DrawEllipse(AccentFillBrush, FreezePen(Brushes.White, 1.8), rotKnob, 13, 13);
        var rotFt = MakeText("↻", 13, Brushes.White);
        dc.DrawText(rotFt, new Point(rotKnob.X - rotFt.Width * 0.5, rotKnob.Y - rotFt.Height * 0.5 - 1));

        dc.Pop();
        dc.Pop();
    }

    private void DrawProtractor(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_protractorOrigin.X, _protractorOrigin.Y));
        dc.PushTransform(new RotateTransform(_protractorAngleDeg));

        double r = _protractorRadius;

        var semiGeo = new StreamGeometry();
        using (var ctx = semiGeo.Open())
        {
            ctx.BeginFigure(new Point(-r, 0), true, true);
            ctx.ArcTo(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
        }
        semiGeo.Freeze();
        dc.DrawGeometry(BodyFillBrush, BorderPen, semiGeo);

        double innerR = r * 0.42;
        var innerGeo = new StreamGeometry();
        using (var ctx = innerGeo.Open())
        {
            ctx.BeginFigure(new Point(-innerR, 0), false, false);
            ctx.ArcTo(new Point(innerR, 0), new Size(innerR, innerR), 0, false, SweepDirection.Clockwise, true, false);
        }
        innerGeo.Freeze();
        dc.DrawGeometry(null, TickMinorPen, innerGeo);

        dc.DrawEllipse(AccentFillBrush, null, new Point(0, 0), 4.5, 4.5);
        dc.DrawLine(TickMedPen, new Point(-12, 0), new Point(12, 0));
        dc.DrawLine(TickMedPen, new Point(0, -14), new Point(0, 0));

        for (int deg = 0; deg <= 180; deg++)
        {
            bool is10 = deg % 10 == 0;
            bool is5 = deg % 5 == 0;
            if (!is5 && r < 190) continue;

            double rad = -deg * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            double len = is10 ? 16 : (is5 ? 10 : 5.5);
            Pen pen = is10 ? TickMajorPen : (is5 ? TickMedPen : TickMinorPen);
            dc.DrawLine(pen, new Point(cos * r, sin * r), new Point(cos * (r - len), sin * (r - len)));

            if (is10 && deg > 0 && deg < 180)
            {
                var ft = MakeText(deg.ToString(CultureInfo.InvariantCulture), 9.5, TickMajorBrush);
                double tx = cos * (r - 27) - ft.Width * 0.5;
                double ty = sin * (r - 27) - ft.Height * 0.5;
                dc.DrawText(ft, new Point(tx, ty));
            }
        }

        double rayRad = -_protractorRayDeg * Math.PI / 180.0;
        Point rayEnd = new(Math.Cos(rayRad) * (r - 4), Math.Sin(rayRad) * (r - 4));
        Point rayKnob = new(Math.Cos(rayRad) * (r * 0.72), Math.Sin(rayRad) * (r * 0.72));
        dc.DrawLine(RayPen, new Point(0, 0), rayEnd);
        dc.DrawEllipse(RayBrush, FreezePen(Brushes.White, 2.0), rayKnob, 11, 11);

        string label = _protractorLiveSweepDeg.HasValue
            ? $"圆弧 Δ{Math.Round(_protractorLiveSweepDeg.Value):0}°"
            : $"∠ {Math.Round(_protractorRayDeg):0}°";
        var badgeFt = MakeText(label, 12, RayBrush);
        double bw = badgeFt.Width + 18;
        dc.DrawRoundedRectangle(AccentSoftBrush, null, new Rect(-bw * 0.5, -innerR * 0.62 - 12, bw, 24), 12, 12);
        dc.DrawText(badgeFt, new Point(-badgeFt.Width * 0.5, -innerR * 0.62 - badgeFt.Height * 0.5));

        Point closeCenter = new(-r * 0.55, -34);
        dc.DrawEllipse(DangerFillBrush, null, closeCenter, 13, 13);
        DrawCloseCross(dc, closeCenter);

        Point scaleCenter = new(r * 0.58, -34);
        dc.DrawEllipse(AccentFillBrush, null, scaleCenter, 13, 13);
        var sText = MakeText("⤢", 12.5, Brushes.White);
        dc.DrawText(sText, new Point(scaleCenter.X - sText.Width * 0.5, scaleCenter.Y - sText.Height * 0.5));

        dc.Pop();
        dc.Pop();
    }

    private void DrawCompass(DrawingContext dc)
    {
        Point center = _compassCenter;
        Point tip = GetCompassTipScreen();
        Point hinge = GetCompassHingeScreen();
        Point radiusKnob = GetCompassRadiusHandleScreen();

        // 虚线预览整圆轨迹 + 半径虚线
        dc.DrawEllipse(null, CompassPreviewDashPen, center, _compassRadius, _compassRadius);
        dc.DrawLine(CompassPreviewDashPen, center, tip);

        // 圆规双臂金属线（针脚腿 + 笔尖腿）与中间调距横杆
        dc.DrawLine(MetalArmPen, hinge, center);
        dc.DrawLine(MetalArmPen, hinge, tip);
        Point leftMid = new((hinge.X + center.X) * 0.5, (hinge.Y + center.Y) * 0.5);
        Point rightMid = new((hinge.X + tip.X) * 0.5, (hinge.Y + tip.Y) * 0.5);
        dc.DrawLine(FreezePen(CompassLegBrush, 2.5), leftMid, rightMid);

        // 顶部铰链旋钮 + 顶部关闭按钮
        dc.DrawEllipse(TickMajorBrush, FreezePen(Brushes.White, 2.0), hinge, 10, 10);
        Point closeCenter = new(hinge.X, hinge.Y - 26);
        dc.DrawEllipse(DangerFillBrush, null, closeCenter, 12, 12);
        DrawCloseCross(dc, closeCenter);

        // 针脚圆心定位手柄
        dc.DrawEllipse(BodyFillBrush, BorderPen, center, 13, 13);
        dc.DrawEllipse(AccentFillBrush, null, center, 4.2, 4.2);

        // 半径调节滑钮 + 厘米/度读数胶囊
        dc.DrawEllipse(AccentFillBrush, FreezePen(Brushes.White, 2.0), radiusKnob, 10.5, 10.5);
        double cm = _compassRadius / DipPerCm;
        string rText = _isCompassSweeping
            ? $"r = {cm:0.1}cm · {Math.Round(Math.Abs(_compassSweepAccumDeg)):0}°"
            : $"r = {cm:0.1}cm";
        var rFt = MakeText(rText, 11, AccentFillBrush);
        double bw = rFt.Width + 16;
        dc.DrawRoundedRectangle(BodyFillBrush, BorderPen, new Rect(radiusKnob.X - bw * 0.5, radiusKnob.Y - 28, bw, 22), 11, 11);
        dc.DrawText(rFt, new Point(radiusKnob.X - rFt.Width * 0.5, radiusKnob.Y - 17 - rFt.Height * 0.5));

        // 铅笔端绘制圆弧把手（按住绕圆心旋转即可直接落笔成圆）
        dc.DrawEllipse(GreenDrawBrush, FreezePen(Brushes.White, 2.2), tip, 13.5, 13.5);
        var tipFt = MakeText("✎", 12, Brushes.White);
        dc.DrawText(tipFt, new Point(tip.X - tipFt.Width * 0.5, tip.Y - tipFt.Height * 0.5));
    }

    private void DrawCloseCross(DrawingContext dc, Point c)
    {
        var xPen = FreezePen(Brushes.White, 2.0);
        dc.DrawLine(xPen, new Point(c.X - 4.2, c.Y - 4.2), new Point(c.X + 4.2, c.Y + 4.2));
        dc.DrawLine(xPen, new Point(c.X + 4.2, c.Y - 4.2), new Point(c.X - 4.2, c.Y + 4.2));
    }

    private FormattedText MakeText(string text, double size, Brush brush)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, size, brush, dpi > 0 ? dpi : 1.0);
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Brush b, double t) { var p = new Pen(b, t); p.Freeze(); return p; }
    private static Pen FreezeDashPen(Brush b, double t)
    {
        var dash = new DashStyle([5.0, 4.0], 0);
        dash.Freeze();
        var p = new Pen(b, t) { DashStyle = dash };
        p.Freeze();
        return p;
    }

    #endregion
}

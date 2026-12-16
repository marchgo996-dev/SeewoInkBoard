using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 触屏交互式教学几何教具层（教学直尺 + 180° 量角器）：
/// - 支持单指拖动、双指捏合缩放/旋转、右侧旋钮单指旋转调长、量角器可动测角射线
/// - 边缘穿透设计：笔尖靠近直尺上下边缘或量角器圆弧/底边时，自动磁吸画出笔直长线与标准圆弧，并实时显示厘米长度/圆心角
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
        ProtractorRay
    }

    private enum SnapMode
    {
        None,
        RulerTop,
        RulerBottom,
        ProtractorArc,
        ProtractorBase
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

    // 交互状态
    private ActiveDragKind _dragKind = ActiveDragKind.None;
    private Point _dragStartScreen;
    private Point _dragStartOrigin;
    private double _dragStartAngle;
    private double _dragStartSize;
    private bool _manipulatingRuler;

    // 磁吸绘图锁定状态
    private SnapMode _snapMode = SnapMode.None;
    private double _snapStartParam;

    private static readonly Typeface UiTypeface = new(new FontFamily("Consolas, Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly SolidColorBrush BodyFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(216, 248, 250, 252)));
    private static readonly SolidColorBrush TickMajorBrush = Freeze(new SolidColorBrush(Color.FromRgb(15, 23, 42)));
    private static readonly SolidColorBrush TickMinorBrush = Freeze(new SolidColorBrush(Color.FromArgb(170, 51, 65, 85)));
    private static readonly SolidColorBrush DangerFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(239, 68, 68)));
    private static readonly Pen TickMajorPen = FreezePen(TickMajorBrush, 1.5);
    private static readonly Pen TickMedPen = FreezePen(TickMinorBrush, 1.15);
    private static readonly Pen TickMinorPen = FreezePen(TickMinorBrush, 0.85);

    // 主题自适应强调色画刷/画笔（直尺边框、旋钮、量角器测角线与读数胶囊全部随主题色统一）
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
        if (IsRulerVisible || IsProtractorVisible)
            Redraw();
    }

    public bool IsRulerVisible { get; private set; }
    public bool IsProtractorVisible { get; private set; }

    public event EventHandler? VisibilityStateChanged;

    public GeometryToolsOverlay()
    {
        _visuals = new VisualCollection(this) { _visual };
        IsManipulationEnabled = true;
        Focusable = false;
        TouchNumericDrag.DisableSystemTouchInterference(this);
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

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

    public void HideAll()
    {
        if (!IsRulerVisible && !IsProtractorVisible) return;
        IsRulerVisible = false;
        IsProtractorVisible = false;
        _snapMode = SnapMode.None;
        Redraw();
        VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 笔迹/激光笔磁吸接口：靠近直尺边缘或量角器圆弧时自动吸附，返回吸附后的屏幕坐标
    /// </summary>
    public Point ApplyMagneticSnap(Point screenPos, bool isStartOfStroke)
    {
        if (!IsRulerVisible && !IsProtractorVisible)
            return screenPos;

        if (isStartOfStroke)
        {
            _snapMode = SnapMode.None;
            _rulerLiveDrawCm = null;
            _protractorLiveSweepDeg = null;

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
                // 上半圆弧：local.Y <= 8
                if (local.Y <= 8 && Math.Abs(r - _protractorRadius) < bestDist)
                {
                    bestDist = Math.Abs(r - _protractorRadius);
                    _snapMode = SnapMode.ProtractorArc;
                    _snapStartParam = Math.Atan2(-local.Y, local.X) * 180.0 / Math.PI;
                }
                else if (Math.Abs(local.Y) < bestDist && Math.Abs(local.X) <= _protractorRadius + 12)
                {
                    _snapMode = SnapMode.ProtractorBase;
                    _snapStartParam = Math.Clamp(local.X, -_protractorRadius, _protractorRadius);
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
            double cm = Math.Abs(clampedX - _snapStartParam) / DipPerCm;
            _rulerLiveDrawCm = cm;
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

        return screenPos;
    }

    public void ClearSnapFeedback()
    {
        if (_snapMode == SnapMode.None && _rulerLiveDrawCm == null && _protractorLiveSweepDeg == null)
            return;
        _snapMode = SnapMode.None;
        _rulerLiveDrawCm = null;
        _protractorLiveSweepDeg = null;
        Redraw();
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
    {
        Point p = hitTestParameters.HitPoint;
        // 仅命中尺身内部与手柄时拦截，边缘 10px 留给画布触发磁吸划线！
        if (IsProtractorVisible && HitTestProtractorInterior(p) != ActiveDragKind.None || (IsProtractorVisible && IsPointOnProtractorClose(p)))
            return new PointHitTestResult(this, p);
        if (IsRulerVisible && HitTestRulerInterior(p) != ActiveDragKind.None || (IsRulerVisible && IsPointOnRulerClose(p)))
            return new PointHitTestResult(this, p);
        return null!;
    }

    #region Mouse & Multi-Touch Manipulation

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        base.OnPreviewTouchDown(e);
        Point p = e.GetTouchPoint(this).Position;
        if (TryHandleCloseButtonClick(p))
        {
            e.Handled = true;
        }
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        base.OnStylusDown(e);
        Point p = e.GetPosition(this);
        if (TryHandleCloseButtonClick(p))
        {
            e.Handled = true;
        }
    }

    private bool TryHandleCloseButtonClick(Point p)
    {
        if (IsProtractorVisible && IsPointOnProtractorClose(p))
        {
            IsProtractorVisible = false;
            _dragKind = ActiveDragKind.None;
            Redraw();
            VisibilityStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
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

        if (TryHandleCloseButtonClick(p))
        {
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
                    // 靠近整 15° 微吸附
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
            _dragKind = ActiveDragKind.None;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        base.OnManipulationStarting(e);
        var origin = e.Manipulators.FirstOrDefault()?.GetPosition(this) ?? _rulerCenter;
        if ((IsProtractorVisible && IsPointOnProtractorClose(origin)) ||
            (IsRulerVisible && IsPointOnRulerClose(origin)))
        {
            e.Cancel();
            return;
        }

        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Translate | ManipulationModes.Rotate | ManipulationModes.Scale;

        _manipulatingRuler = IsRulerVisible && (!IsProtractorVisible || HitTestRulerInterior(origin) != ActiveDragKind.None);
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

        if (_manipulatingRuler && IsRulerVisible)
        {
            _rulerCenter += delta.Translation;
            _rulerAngleDeg = NormalizeAngle(_rulerAngleDeg + delta.Rotation);
            _rulerLength = Math.Clamp(_rulerLength * scale, 260, 1280);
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

        // 上下边缘各留 9px 给画布磁吸划线，中间 68px 区域用于手指拖动直尺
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
        if (IsProtractorVisible)
            DrawProtractor(dc);
    }

    private void DrawRuler(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_rulerCenter.X, _rulerCenter.Y));
        dc.PushTransform(new RotateTransform(_rulerAngleDeg));

        double halfL = _rulerLength * 0.5;
        double halfH = RulerHeight * 0.5;
        var rect = new Rect(-halfL, -halfH, _rulerLength, RulerHeight);
        dc.DrawRoundedRectangle(BodyFillBrush, BorderPen, rect, 10, 10);

        // 上下磁吸边缘高亮带
        if (_snapMode == SnapMode.RulerTop)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(-halfL + 6, -halfH), new Point(halfL - 6, -halfH));
        else if (_snapMode == SnapMode.RulerBottom)
            dc.DrawLine(FreezePen(AccentFillBrush, 3.2), new Point(-halfL + 6, halfH), new Point(halfL - 6, halfH));

        // 厘米与毫米刻度（上沿刻度）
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

        // 中央角度与划线长度读数胶囊
        string badgeText = _rulerLiveDrawCm.HasValue
            ? $"{_rulerAngleDeg:0.0}° · 已画 {_rulerLiveDrawCm.Value:0.1} cm"
            : $"直尺 {_rulerAngleDeg:0.0}°（靠边画直线 / 双指旋转）";
        var badgeFt = MakeText(badgeText, 11.5, AccentFillBrush);
        double bw = badgeFt.Width + 20;
        dc.DrawRoundedRectangle(AccentSoftBrush, null, new Rect(-bw * 0.5, -13, bw, 26), 13, 13);
        dc.DrawText(badgeFt, new Point(-badgeFt.Width * 0.5, -badgeFt.Height * 0.5));

        // 左侧关闭红叉按钮
        Point closeCenter = new(-halfL + 26, 0);
        dc.DrawEllipse(DangerFillBrush, null, closeCenter, 13, 13);
        var xPen = FreezePen(Brushes.White, 2.0);
        dc.DrawLine(xPen, new Point(closeCenter.X - 4.5, closeCenter.Y - 4.5), new Point(closeCenter.X + 4.5, closeCenter.Y + 4.5));
        dc.DrawLine(xPen, new Point(closeCenter.X + 4.5, closeCenter.Y - 4.5), new Point(closeCenter.X - 4.5, closeCenter.Y + 4.5));

        // 右侧单指旋转/伸缩手柄
        Point rotCenter = new(halfL - 28, 0);
        dc.DrawEllipse(AccentFillBrush, null, rotCenter, 14, 14);
        var rotText = MakeText("↻", 13.5, Brushes.White);
        dc.DrawText(rotText, new Point(rotCenter.X - rotText.Width * 0.5, rotCenter.Y - rotText.Height * 0.5 - 1));

        dc.Pop();
        dc.Pop();
    }

    private void DrawProtractor(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_protractorOrigin.X, _protractorOrigin.Y));
        dc.PushTransform(new RotateTransform(_protractorAngleDeg));

        double r = _protractorRadius;

        // 半圆主体
        var semiGeo = new StreamGeometry();
        using (var ctx = semiGeo.Open())
        {
            ctx.BeginFigure(new Point(-r, 0), true, true);
            ctx.ArcTo(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
        }
        semiGeo.Freeze();
        dc.DrawGeometry(BodyFillBrush, BorderPen, semiGeo);

        // 内层镂空参考弧
        double innerR = r * 0.42;
        var innerGeo = new StreamGeometry();
        using (var ctx = innerGeo.Open())
        {
            ctx.BeginFigure(new Point(-innerR, 0), false, false);
            ctx.ArcTo(new Point(innerR, 0), new Size(innerR, innerR), 0, false, SweepDirection.Clockwise, true, false);
        }
        innerGeo.Freeze();
        dc.DrawGeometry(null, TickMinorPen, innerGeo);

        // 圆心十字准星
        dc.DrawEllipse(AccentFillBrush, null, new Point(0, 0), 4.5, 4.5);
        dc.DrawLine(TickMedPen, new Point(-12, 0), new Point(12, 0));
        dc.DrawLine(TickMedPen, new Point(0, -14), new Point(0, 0));

        // 0° ~ 180° 刻度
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

        // 可动测角射线 + 手柄
        double rayRad = -_protractorRayDeg * Math.PI / 180.0;
        Point rayEnd = new(Math.Cos(rayRad) * (r - 4), Math.Sin(rayRad) * (r - 4));
        Point rayKnob = new(Math.Cos(rayRad) * (r * 0.72), Math.Sin(rayRad) * (r * 0.72));
        dc.DrawLine(RayPen, new Point(0, 0), rayEnd);
        dc.DrawEllipse(RayBrush, FreezePen(Brushes.White, 2.0), rayKnob, 11, 11);

        // 读数胶囊（整数度数）
        string label = _protractorLiveSweepDeg.HasValue
            ? $"圆弧 Δ{Math.Round(_protractorLiveSweepDeg.Value):0}°"
            : $"∠ {Math.Round(_protractorRayDeg):0}°";
        var badgeFt = MakeText(label, 12, RayBrush);
        double bw = badgeFt.Width + 18;
        dc.DrawRoundedRectangle(AccentSoftBrush, null, new Rect(-bw * 0.5, -innerR * 0.62 - 12, bw, 24), 12, 12);
        dc.DrawText(badgeFt, new Point(-badgeFt.Width * 0.5, -innerR * 0.62 - badgeFt.Height * 0.5));

        // 左下关闭按钮
        Point closeCenter = new(-r * 0.55, -34);
        dc.DrawEllipse(DangerFillBrush, null, closeCenter, 13, 13);
        var xPen = FreezePen(Brushes.White, 2.0);
        dc.DrawLine(xPen, new Point(closeCenter.X - 4.5, closeCenter.Y - 4.5), new Point(closeCenter.X + 4.5, closeCenter.Y + 4.5));
        dc.DrawLine(xPen, new Point(closeCenter.X + 4.5, closeCenter.Y - 4.5), new Point(closeCenter.X - 4.5, closeCenter.Y + 4.5));

        // 右下旋转缩放手柄
        Point scaleCenter = new(r * 0.58, -34);
        dc.DrawEllipse(AccentFillBrush, null, scaleCenter, 13, 13);
        var sText = MakeText("⤢", 12.5, Brushes.White);
        dc.DrawText(sText, new Point(scaleCenter.X - sText.Width * 0.5, scaleCenter.Y - sText.Height * 0.5));

        dc.Pop();
        dc.Pop();
    }

    private FormattedText MakeText(string text, double size, Brush brush)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, size, brush, dpi > 0 ? dpi : 1.0);
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Brush b, double t) { var p = new Pen(b, t); p.Freeze(); return p; }

    #endregion
}

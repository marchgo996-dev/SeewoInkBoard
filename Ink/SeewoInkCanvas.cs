using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 高性能多图层 WPF 墨迹画布：
/// - 完整集成 seewo-ink-test.html 算法（可调去抖、Catmull-Rom、闭合贝塞尔轮廓、矢量切分擦除）
/// - 画完停顿自动图形识别（Draw & Hold）
/// - 激光笔（拖尾淡出 / 点状激光）
/// - 手掌擦除 / 压感笔尾擦除 / 鼠标右键快擦
/// </summary>
public sealed class SeewoInkCanvas : FrameworkElement
{
    private readonly VisualCollection _visuals;
    private readonly ContainerVisual _committedLayer = new();
    private readonly ContainerVisual _activePrefixLayer = new();
    private readonly DrawingVisual _activeLayer = new();
    private readonly ContainerVisual _laserCommittedLayer = new();
    private readonly DrawingVisual _laserActiveLayer = new();
    private readonly DrawingVisual _overlayLayer = new();

    // 超长笔划滑动尾段烘焙状态：每满 32 个采样点将前段烘焙为静态块，活动尾段永远 <= 48 点，O(1) 永不卡顿且松手零变形！
    private int _activeBakedRawEnd;
    private readonly List<Geometry> _activePrefixGeometries = new();
    private Geometry? _activeTailGeometry;
    private Geometry? _activeLaserTailCore;

    // 仿 InkCanvasForClass RealtimeInkFrameScheduler：对齐显示器 VSync（CompositionTarget.Rendering）合批出帧
    private bool _activeDirty;
    private bool _isRenderingSubscribed;
    private readonly ScaleTransform _zoomTransform = new(1.0, 1.0);
    private readonly TranslateTransform _panTransform = new();
    private readonly TransformGroup _viewportTransform = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _laserTimer;
    private readonly DispatcherTimer _holdShapeTimer;

    // 多人同时书写 & 白板/投屏双指缩放拖动/侧键拖动状态
    private readonly Dictionary<int, Point> _activeTouchPoints = new();
    private readonly Dictionary<int, InkStrokeData> _multiTouchStrokes = new();
    private bool _isTwoFingerPanning;
    private Point _lastTwoFingerMid;
    private double _lastTwoFingerDist;
    private bool _isSideButtonPanning;
    private Point _lastSidePanPos;

    public bool IsWhiteboardMode { get; set; }
    public bool IsScrollDocumentActive { get; set; }
    public bool IsPanAllowed { get; set; }
    public double ZoomFactor => CurrentPage.ZoomFactor;
    public event EventHandler<Vector>? PanOffsetChanged;
    public event EventHandler<(double Zoom, Vector Pan)>? ViewportChanged;

    private LaserPenEngine.LaserPenTrail? _activeLaserTrail;
    private double _laserGroupFadeStartMs;
    private double _laserGroupFadeDurationMs = 1250.0;
    private InkStrokeData? _activeStroke;
    private bool _isDrawing;
    private bool _isLaserDotActive;
    private Point _laserDotPos;
    private bool _isErasing;
    private bool _isPalmErasing;
    private bool _isRightButtonErasing;
    private bool _eraserDidRemoveAny;
    private Point _lastEraserPos;
    private Point _lastMovePosForHold;
    private double _activeEraserRadius = 22.0;
    private int? _palmTouchId;

    private enum LassoHandle
    {
        None,
        TopLeft, TopCenter, TopRight,
        MidLeft, MidRight,
        BottomLeft, BottomCenter, BottomRight,
        Rotate
    }

    // 套索选择状态（支持自由套索、方形套索与 9 点缩放旋转手柄）
    private readonly List<Point> _lassoLoop = new();
    private readonly List<InkStrokeData> _selectedStrokes = new();
    private Rect _selectionBounds = Rect.Empty;
    private Point _rectLassoStart;
    private Rect _rectLassoCurrent = Rect.Empty;
    private Rect _lastLassoRect = Rect.Empty;
    private bool _isLassoSelecting;
    private bool _isDraggingSelection;
    private bool _selectionMovedOnce;
    private Point _lastSelectionDragPos;
    private LassoHandle _activeLassoHandle = LassoHandle.None;
    private Point _lassoTransformAnchor;
    private Point _lassoTransformLastPos;
    private bool _lassoTransformSavedUndo;

    public bool IsRectLasso { get; set; }
    public bool HasSelection => _selectedStrokes.Count > 0 || !_lastLassoRect.IsEmpty;
    public bool HasSelectedStrokes => _selectedStrokes.Count > 0;
    public Rect ActiveLassoScreenBounds
    {
        get
        {
            Rect logical = !_lastLassoRect.IsEmpty ? _lastLassoRect : _selectionBounds;
            if (logical.IsEmpty) return Rect.Empty;
            double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, 3.50);
            return new Rect(
                logical.X * z + CurrentPage.PanOffset.X,
                logical.Y * z + CurrentPage.PanOffset.Y,
                logical.Width * z,
                logical.Height * z);
        }
    }
    public event EventHandler<bool>? SelectionChanged;

    public WhiteboardPage CurrentPage { get; private set; } = new();
    public AppSettings Settings { get; set; } = new();

    public ToolMode ToolMode { get; set; } = ToolMode.Pen;
    public PenStyle PenStyle { get; set; } = PenStyle.SeewoCalligraphy;
    public Color PenColor { get; set; } = Color.FromRgb(239, 68, 68);
    public double PenThickness { get; set; } = 6.5;

    public event EventHandler? StateChanged;
    public event EventHandler<bool>? PalmEraserStateChanged;
    public event EventHandler<string>? StatusToastRequested;

    public SeewoInkCanvas()
    {
        _visuals = new VisualCollection(this)
        {
            _committedLayer,
            _activePrefixLayer,
            _activeLayer,
            _laserCommittedLayer,
            _laserActiveLayer,
            _overlayLayer
        };

        _viewportTransform.Children.Add(_zoomTransform);
        _viewportTransform.Children.Add(_panTransform);

        _committedLayer.Transform = _viewportTransform;
        _activePrefixLayer.Transform = _viewportTransform;
        _activeLayer.Transform = _viewportTransform;
        _laserCommittedLayer.Transform = _viewportTransform;
        _laserActiveLayer.Transform = _viewportTransform;
        _overlayLayer.Transform = _viewportTransform;

        Focusable = false;
        IsManipulationEnabled = false;

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _laserTimer.Tick += OnLaserTick;

        _holdShapeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _holdShapeTimer.Tick += OnHoldShapeTimerTick;
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (ToolMode == ToolMode.Cursor)
            return null!;
        return new PointHitTestResult(this, hitTestParameters.HitPoint);
    }

    public void SetPage(WhiteboardPage page)
    {
        _holdShapeTimer.Stop();
        _activeStroke = null;
        _multiTouchStrokes.Clear();
        _activeTouchPoints.Clear();
        _isTwoFingerPanning = false;
        _isDrawing = false;
        _isLaserDotActive = false;
        _isErasing = false;
        _isPalmErasing = false;
        _isRightButtonErasing = false;
        _palmTouchId = null;
        CurrentPage = page;
        ApplyPanTransform();
        RenderCommittedLayer();
        _activePrefixLayer.Children.Clear();
        _activePrefixGeometries.Clear();
        _activeBakedRawEnd = 0;
        _activeTailGeometry = null;
        _activeLaserTailCore = null;
        ClearVisual(_activeLayer);
        ClearVisual(_overlayLayer);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ResetPanOffset()
    {
        CurrentPage.PanOffset = new Vector(0, 0);
        CurrentPage.ZoomFactor = 1.0;
        ApplyPanTransform();
    }

    public void SetZoom(double newZoom, Point? anchorScreen = null)
    {
        double oldZoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, 3.50);
        double clamped = Math.Clamp(newZoom, 0.40, 3.50);
        if (Math.Abs(clamped - oldZoom) < 0.001)
            return;

        Point anchor = anchorScreen ?? new Point(
            (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth) * 0.5,
            (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight) * 0.5);

        // 保持锚点处的逻辑坐标在屏幕上位置不变
        Point logicalAtAnchor = new(
            (anchor.X - CurrentPage.PanOffset.X) / oldZoom,
            (anchor.Y - CurrentPage.PanOffset.Y) / oldZoom);

        CurrentPage.ZoomFactor = clamped;
        CurrentPage.PanOffset = new Vector(
            anchor.X - logicalAtAnchor.X * clamped,
            anchor.Y - logicalAtAnchor.Y * clamped);

        ApplyPanTransform();
    }

    private void ApplyPanTransform()
    {
        double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, 3.50);
        CurrentPage.ZoomFactor = z;
        _zoomTransform.ScaleX = z;
        _zoomTransform.ScaleY = z;
        _panTransform.X = CurrentPage.PanOffset.X;
        _panTransform.Y = CurrentPage.PanOffset.Y;

        PanOffsetChanged?.Invoke(this, CurrentPage.PanOffset);
        ViewportChanged?.Invoke(this, (z, CurrentPage.PanOffset));
    }

    private Point ToLogical(Point screenPos)
    {
        double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, 3.50);
        return new Point((screenPos.X - CurrentPage.PanOffset.X) / z, (screenPos.Y - CurrentPage.PanOffset.Y) / z);
    }

    public void Undo()
    {
        if (CurrentPage.Undo())
        {
            RenderCommittedLayer();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Redo()
    {
        if (CurrentPage.Redo())
        {
            RenderCommittedLayer();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ClearCurrentPage()
    {
        ClearSelection();
        CurrentPage.ClearWithUndo();
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        if (_selectedStrokes.Count == 0 && _lassoLoop.Count == 0 && _lastLassoRect.IsEmpty && _rectLassoCurrent.IsEmpty)
            return;

        _selectedStrokes.Clear();
        _lassoLoop.Clear();
        _selectionBounds = Rect.Empty;
        _rectLassoCurrent = Rect.Empty;
        _lastLassoRect = Rect.Empty;
        _isLassoSelecting = false;
        _isDraggingSelection = false;
        ClearVisual(_overlayLayer);
        SelectionChanged?.Invoke(this, false);
    }

    /// <summary>
    /// 将当前套索选中的笔迹渲染为透明背景位图（用于“存为贴纸 · 仅笔迹”）
    /// </summary>
    public BitmapSource? RenderSelectedStrokesToBitmap()
    {
        if (_selectedStrokes.Count == 0)
            return null;

        Rect union = Rect.Empty;
        foreach (var s in _selectedStrokes)
        {
            if (!s.Bounds.IsEmpty)
                union.Union(s.Bounds);
        }
        if (union.IsEmpty || union.Width < 2 || union.Height < 2)
            return null;

        const double pad = 12.0;
        int pixelW = Math.Clamp((int)Math.Ceiling(union.Width + pad * 2), 16, 4096);
        int pixelH = Math.Clamp((int)Math.Ceiling(union.Height + pad * 2), 16, 4096);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-union.X + pad, -union.Y + pad));
            foreach (var stroke in _selectedStrokes)
                DrawStroke(dc, stroke, 1.0);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(pixelW, pixelH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public void DeleteSelectedStrokes()
    {
        if (_selectedStrokes.Count == 0)
            return;

        CurrentPage.SaveUndoSnapshot();
        foreach (var s in _selectedStrokes)
            CurrentPage.Strokes.Remove(s);

        ClearSelection();
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DuplicateSelectedStrokes()
    {
        if (_selectedStrokes.Count == 0)
            return;

        CurrentPage.SaveUndoSnapshot();
        var copies = new List<InkStrokeData>();
        foreach (var s in _selectedStrokes)
        {
            var copy = SeewoStrokeAlgorithm.CloneStroke(s);
            SeewoStrokeAlgorithm.TranslateStroke(copy, new Vector(24, 24));
            CurrentPage.Strokes.Add(copy);
            copies.Add(copy);
        }

        _selectedStrokes.Clear();
        _selectedStrokes.AddRange(copies);
        RecomputeSelectionBounds();
        RenderCommittedLayer();
        RenderLassoOverlay();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddCommittedStrokes(IEnumerable<InkStrokeData> strokes)
    {
        var list = strokes.ToList();
        if (list.Count == 0)
            return;

        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.AddRange(list);
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    #region Draw & Hold Shape Recognition

    private void ResetHoldTimer(Point pos)
    {
        bool autoShapeMode = ToolMode == ToolMode.AutoShape;
        if ((!Settings.ShapeRecognition.Enabled && !autoShapeMode) || _activeStroke == null || _activeStroke.IsShape ||
            _activeStroke.PenStyle == PenStyle.Highlighter || _activeStroke.PenStyle == PenStyle.Tape)
        {
            _holdShapeTimer.Stop();
            return;
        }

        if (Distance(_lastMovePosForHold, pos) > 4.5)
        {
            _lastMovePosForHold = pos;
            _holdShapeTimer.Stop();
            int delay = autoShapeMode
                ? Math.Min(Settings.ShapeRecognition.HoldDelayMs, 340)
                : Math.Clamp(Settings.ShapeRecognition.HoldDelayMs, 200, 1200);
            _holdShapeTimer.Interval = TimeSpan.FromMilliseconds(delay);
            _holdShapeTimer.Start();
        }
    }

    private void OnHoldShapeTimerTick(object? sender, EventArgs e)
    {
        _holdShapeTimer.Stop();
        if (!_isDrawing || _activeStroke == null || _activeStroke.IsShape)
            return;

        var cfg = ToolMode == ToolMode.AutoShape
            ? new ShapeRecognitionConfig
            {
                Enabled = true,
                HoldDelayMs = Settings.ShapeRecognition.HoldDelayMs,
                SnapAxis = Settings.ShapeRecognition.SnapAxis,
                Sensitivity = Math.Max(Settings.ShapeRecognition.Sensitivity, 1.15)
            }
            : Settings.ShapeRecognition;

        if (SeewoStrokeAlgorithm.TryRecognizeShape(_activeStroke, cfg, out string recognizedLabel))
        {
            _activePrefixLayer.Children.Clear();
            _activePrefixGeometries.Clear();
            _activeBakedRawEnd = 0;
            _activeTailGeometry = null;
            _activeLaserTailCore = null;
            RenderActiveLayer();
            StatusToastRequested?.Invoke(this, $"已自动识别：{recognizedLabel}");
        }
    }

    #endregion

    #region Touch (Palm Eraser + Multi-User Writing + Whiteboard Two-Finger Pan/Scroll)

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        if (ToolMode == ToolMode.Cursor)
            return;

        var tp = e.GetTouchPoint(this);
        Point screenPos = tp.Position;
        Point logicalPos = ToLogical(screenPos);
        int id = e.TouchDevice.Id;

        if (Settings.EnablePalmEraser && IsPalmContact(tp.Bounds))
        {
            StartPalmErase(logicalPos, CalculatePalmRadius(tp.Bounds), id);
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }

        _activeTouchPoints[id] = screenPos;

        // 白板 / 投屏模式双指缩放 + 拖动判定（两指距离 < 420px 判定为单人双指手势；距离更远则判定为多人同时书写！）
        if ((IsWhiteboardMode || IsPanAllowed) && (IsPanAllowed || Settings.WhiteboardPanMode != WhiteboardPanMode.Disabled) && _activeTouchPoints.Count == 2)
        {
            var pts = _activeTouchPoints.Values.ToList();
            double dist = Distance(pts[0], pts[1]);
            if (dist < 420.0)
            {
                _isTwoFingerPanning = true;
                _lastTwoFingerMid = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
                _lastTwoFingerDist = Math.Max(20.0, dist);
                // 丢弃第一根手指刚刚触发的零碎起笔
                _multiTouchStrokes.Clear();
                _isDrawing = false;
                _activeStroke = null;
                RenderActiveLayer();
                e.TouchDevice.Capture(this);
                e.Handled = true;
                return;
            }
        }

        // 多人同时书写（当启用多人书写且处于画笔模式时，每个触控 ID 维护独立笔迹）
        if (Settings.EnableMultiUserInk && ToolMode == ToolMode.Pen && PenStyle != PenStyle.Laser && !_isTwoFingerPanning)
        {
            var stroke = new InkStrokeData
            {
                Color = PenColor,
                BaseThickness = PenThickness,
                PenStyle = PenStyle,
                ShapeMode = ToolMode.Pen,
                HighlighterAlpha = (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 40, 225),
                CurveConfig = Settings.Brush.Clone()
            };
            SeewoStrokeAlgorithm.TryAppendPoint(stroke, logicalPos, _clock.Elapsed.TotalMilliseconds, 0.5);
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(stroke);
            _multiTouchStrokes[id] = stroke;
            RenderActiveLayer();
            e.TouchDevice.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        if (ToolMode == ToolMode.Cursor)
            return;

        var tp = e.GetTouchPoint(this);
        Point screenPos = tp.Position;
        Point logicalPos = ToLogical(screenPos);
        int id = e.TouchDevice.Id;

        if (_isPalmErasing && _palmTouchId == id)
        {
            _activeEraserRadius = CalculatePalmRadius(tp.Bounds);
            RenderEraserCursor(logicalPos, true, isPalm: true);
            TryEraseSegment(_lastEraserPos, logicalPos, _activeEraserRadius);
            _lastEraserPos = logicalPos;
            e.Handled = true;
            return;
        }

        if (Settings.EnablePalmEraser && !_isPalmErasing && IsPalmContact(tp.Bounds))
        {
            _multiTouchStrokes.Remove(id);
            StartPalmErase(logicalPos, CalculatePalmRadius(tp.Bounds), id);
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }

        if (_activeTouchPoints.ContainsKey(id))
            _activeTouchPoints[id] = screenPos;

        if (_isTwoFingerPanning && _activeTouchPoints.Count >= 2)
        {
            var pts = _activeTouchPoints.Values.Take(2).ToList();
            Point mid = new((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            double dist = Math.Max(20.0, Distance(pts[0], pts[1]));

            // 双指捏合放大/缩小（以双指中点为锚点，背景与笔迹同步缩放）
            if (_lastTwoFingerDist > 18.0)
            {
                double scaleDelta = dist / _lastTwoFingerDist;
                if (Math.Abs(scaleDelta - 1.0) > 0.006)
                {
                    SetZoom(CurrentPage.ZoomFactor * scaleDelta, mid);
                    _lastTwoFingerDist = dist;
                }
            }

            Vector delta = mid - _lastTwoFingerMid;
            _lastTwoFingerMid = mid;
            if (delta.Length > 0.2)
                ApplyPanDelta(delta, forceFreePan: CurrentPage.ZoomFactor > 1.02 || IsPanAllowed);
            e.Handled = true;
            return;
        }

        if (_multiTouchStrokes.TryGetValue(id, out var stroke))
        {
            if (SeewoStrokeAlgorithm.TryAppendPoint(stroke, logicalPos, _clock.Elapsed.TotalMilliseconds, 0.5))
                RequestActiveFrame();
            e.Handled = true;
        }
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        int id = e.TouchDevice.Id;
        _activeTouchPoints.Remove(id);

        if (_isPalmErasing && _palmTouchId == id)
        {
            EndPalmErase();
            ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
            return;
        }

        if (_isTwoFingerPanning)
        {
            if (_activeTouchPoints.Count < 2)
                _isTwoFingerPanning = false;
            ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
            return;
        }

        if (_multiTouchStrokes.TryGetValue(id, out var finished))
        {
            _multiTouchStrokes.Remove(id);
            SeewoStrokeAlgorithm.FinalizeStroke(finished);
            CurrentPage.SaveUndoSnapshot();
            CurrentPage.Strokes.Add(finished);
            AppendCommittedStrokeVisual(finished);
            RenderActiveLayer();
            StateChanged?.Invoke(this, EventArgs.Empty);
            ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!IsWhiteboardMode && !IsPanAllowed)
            return;

        // Ctrl + 滚轮：以鼠标位置为锚点平滑缩放白板（背景与笔迹同步缩放）
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double factor = e.Delta > 0 ? 1.12 : (1.0 / 1.12);
            SetZoom(CurrentPage.ZoomFactor * factor, e.GetPosition(this));
            e.Handled = true;
            return;
        }

        if (!IsScrollDocumentActive && !IsPanAllowed && Settings.WhiteboardPanMode == WhiteboardPanMode.Disabled)
            return;

        double step = e.Delta * Math.Clamp(Settings.WhiteboardScrollStep, 0.25, 1.60);
        Vector delta = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 && (IsPanAllowed || Settings.WhiteboardPanMode == WhiteboardPanMode.TwoFingerPan) && !IsScrollDocumentActive
            ? new Vector(step, 0)
            : new Vector(0, step);

        ApplyPanDelta(delta, forceFreePan: IsPanAllowed && !IsScrollDocumentActive);
        e.Handled = true;
    }

    private void ApplyPanDelta(Vector delta, bool forceFreePan = false)
    {
        if (IsScrollDocumentActive || (!forceFreePan && !IsPanAllowed && Settings.WhiteboardPanMode == WhiteboardPanMode.ScrollDownOnly))
        {
            double newY = Math.Min(0, CurrentPage.PanOffset.Y + delta.Y);
            CurrentPage.PanOffset = new Vector(0, newY);
        }
        else if (forceFreePan || IsPanAllowed || Settings.WhiteboardPanMode == WhiteboardPanMode.TwoFingerPan)
        {
            CurrentPage.PanOffset += delta;
        }
        ApplyPanTransform();
    }

    private bool IsPalmContact(Rect bounds)
    {
        double thr = Settings.PalmThresholdPx;
        return Math.Max(bounds.Width, bounds.Height) >= thr || bounds.Width * bounds.Height >= thr * thr * 0.85;
    }

    private static double CalculatePalmRadius(Rect bounds) => Math.Clamp(Math.Max(bounds.Width, bounds.Height) * 0.58, 30.0, 120.0);

    private void StartPalmErase(Point pos, double radius, int? touchId)
    {
        _holdShapeTimer.Stop();
        if (_isDrawing)
        {
            _isDrawing = false;
            _activeStroke = null;
            ClearVisual(_activeLayer);
        }

        _isPalmErasing = true;
        _isErasing = true;
        _palmTouchId = touchId;
        _eraserDidRemoveAny = false;
        _activeEraserRadius = radius;
        _lastEraserPos = pos;

        PalmEraserStateChanged?.Invoke(this, true);
        RenderEraserCursor(pos, true, isPalm: true);
        TryEraseSegment(pos, pos, _activeEraserRadius);
    }

    private void EndPalmErase()
    {
        _isPalmErasing = false;
        _isErasing = false;
        _palmTouchId = null;
        ClearVisual(_overlayLayer);
        PalmEraserStateChanged?.Invoke(this, false);

        if (_eraserDidRemoveAny)
            StateChanged?.Invoke(this, EventArgs.Empty);
    }

    #endregion

    #region Stylus Input

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        base.OnStylusDown(e);
        if (ToolMode == ToolMode.Cursor || _isPalmErasing || _isTwoFingerPanning || _multiTouchStrokes.Count > 0)
            return;

        var pts = e.GetStylusPoints(this);
        Point pos = ToLogical(e.GetPosition(this));

        if (e.Inverted)
        {
            StartPalmErase(pos, Math.Max(Settings.EraserRadius * 1.4, 28.0), null);
            CaptureStylus();
            e.Handled = true;
            return;
        }

        if (Settings.EnablePalmEraser && TryGetStylusPalmRadius(pts, out double palmRadius))
        {
            StartPalmErase(pos, palmRadius, null);
            CaptureStylus();
            e.Handled = true;
            return;
        }

        double pressure = pts.Count > 0 ? pts[0].PressureFactor : 0.5;
        BeginInput(pos, pressure);
        CaptureStylus();
        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        base.OnStylusMove(e);
        if (_isTwoFingerPanning || _multiTouchStrokes.Count > 0)
            return;

        Point pos = ToLogical(e.GetPosition(this));
        var pts = e.GetStylusPoints(this);

        if (_isPalmErasing && _palmTouchId == null)
        {
            if (TryGetStylusPalmRadius(pts, out double palmRadius))
                _activeEraserRadius = palmRadius;
            RenderEraserCursor(pos, true, isPalm: true);
            TryEraseSegment(_lastEraserPos, pos, _activeEraserRadius);
            _lastEraserPos = pos;
            e.Handled = true;
            return;
        }

        if (!_isDrawing && !_isErasing && !_isLaserDotActive && !_isLassoSelecting && !_isDraggingSelection && _activeLassoHandle == LassoHandle.None)
            return;

        if (Settings.EnablePalmEraser && _isDrawing && TryGetStylusPalmRadius(pts, out double detectedPalm))
        {
            StartPalmErase(pos, detectedPalm, null);
            e.Handled = true;
            return;
        }

        double pressure = pts.Count > 0 ? pts[^1].PressureFactor : 0.5;
        ContinueInput(pos, pressure);
        e.Handled = true;
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        base.OnStylusUp(e);
        if (_isPalmErasing && _palmTouchId == null)
        {
            EndPalmErase();
            ReleaseStylusCapture();
            e.Handled = true;
            return;
        }

        if (!_isDrawing && !_isErasing && !_isLaserDotActive && !_isLassoSelecting && !_isDraggingSelection && _activeLassoHandle == LassoHandle.None)
            return;

        EndInput();
        ReleaseStylusCapture();
        e.Handled = true;
    }

    private bool TryGetStylusPalmRadius(StylusPointCollection pts, out double radius)
    {
        radius = 45.0;
        if (pts.Count == 0) return false;
        var last = pts[^1];
        double w = last.HasProperty(StylusPointProperties.Width) ? last.GetPropertyValue(StylusPointProperties.Width) : 0;
        double h = last.HasProperty(StylusPointProperties.Height) ? last.GetPropertyValue(StylusPointProperties.Height) : 0;
        double maxDim = Math.Max(w, h);
        if (maxDim >= Settings.PalmThresholdPx)
        {
            radius = Math.Clamp(maxDim * 0.55, 32.0, 120.0);
            return true;
        }
        return false;
    }

    #endregion

    #region Mouse Input

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            if (e.StylusDevice != null || ToolMode == ToolMode.Cursor)
                return;
            if (!IsWhiteboardMode && !IsPanAllowed && !IsScrollDocumentActive)
                return;

            _isSideButtonPanning = true;
            _lastSidePanPos = e.GetPosition(this);
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isSideButtonPanning && e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            _isSideButtonPanning = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.StylusDevice != null || ToolMode == ToolMode.Cursor || _isPalmErasing || _isSideButtonPanning)
            return;

        BeginInput(ToLogical(e.GetPosition(this)), 0.5);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (e.StylusDevice != null || ToolMode == ToolMode.Cursor || !Settings.EnablePalmEraser || _isSideButtonPanning)
            return;

        _isRightButtonErasing = true;
        StartPalmErase(ToLogical(e.GetPosition(this)), Math.Max(Settings.EraserRadius * 1.8, 40.0), null);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.StylusDevice != null)
            return;

        if (_isSideButtonPanning)
        {
            Point screenPos = e.GetPosition(this);
            Vector delta = screenPos - _lastSidePanPos;
            _lastSidePanPos = screenPos;
            ApplyPanDelta(delta, forceFreePan: !IsScrollDocumentActive);
            e.Handled = true;
            return;
        }

        Point pos = ToLogical(e.GetPosition(this));

        if (_isRightButtonErasing && _isPalmErasing)
        {
            RenderEraserCursor(pos, true, isPalm: true);
            TryEraseSegment(_lastEraserPos, pos, _activeEraserRadius);
            _lastEraserPos = pos;
            e.Handled = true;
            return;
        }

        if (ToolMode == ToolMode.Eraser)
        {
            RenderEraserCursor(pos, _isErasing, isPalm: false);
        }

        if (_isDrawing || _isErasing || _isLaserDotActive || _isLassoSelecting || _isDraggingSelection || _activeLassoHandle != LassoHandle.None)
        {
            ContinueInput(pos, 0.5);
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (e.StylusDevice != null || (!_isDrawing && !_isErasing && !_isLaserDotActive && !_isLassoSelecting && !_isDraggingSelection && _activeLassoHandle == LassoHandle.None) || _isRightButtonErasing)
            return;

        EndInput();
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (!_isRightButtonErasing)
            return;

        _isRightButtonErasing = false;
        EndPalmErase();
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_isErasing && !_isPalmErasing && !_isLaserDotActive)
            ClearVisual(_overlayLayer);
    }

    #endregion

    private void BeginInput(Point pos, double pressure)
    {
        if (ToolMode == ToolMode.Lasso)
        {
            if (_selectedStrokes.Count > 0 && !_selectionBounds.IsEmpty)
            {
                var hitHandle = HitTestLassoHandle(_selectionBounds, pos);
                if (hitHandle != LassoHandle.None)
                {
                    _activeLassoHandle = hitHandle;
                    _lassoTransformLastPos = pos;
                    _lassoTransformSavedUndo = false;
                    _lassoTransformAnchor = GetHandleAnchor(_selectionBounds, hitHandle);
                    return;
                }

                if (_selectionBounds.Contains(pos))
                {
                    _isDraggingSelection = true;
                    _selectionMovedOnce = false;
                    _lastSelectionDragPos = pos;
                    return;
                }
            }

            ClearSelection();
            _isLassoSelecting = true;
            if (IsRectLasso)
            {
                _rectLassoStart = pos;
                _rectLassoCurrent = new Rect(pos, pos);
            }
            else
            {
                _lassoLoop.Clear();
                _lassoLoop.Add(pos);
            }
            RenderLassoOverlay();
            return;
        }

        if (HasSelection)
            ClearSelection();

        if (ToolMode == ToolMode.Eraser)
        {
            _isErasing = true;
            _eraserDidRemoveAny = false;
            _activeEraserRadius = Settings.EraserRadius;
            _lastEraserPos = pos;
            RenderEraserCursor(pos, true, isPalm: false);
            TryEraseSegment(pos, pos, _activeEraserRadius);
            return;
        }

        // 点状激光模式
        if (ToolMode == ToolMode.Pen && PenStyle == PenStyle.Laser && Settings.Laser.Mode == LaserMode.Dot)
        {
            _isLaserDotActive = true;
            _laserDotPos = pos;
            RenderLaserLayer();
            return;
        }

        _isDrawing = true;
        _lastMovePosForHold = pos;
        _activePrefixLayer.Children.Clear();
        _activePrefixGeometries.Clear();
        _activeBakedRawEnd = 0;
        _activeTailGeometry = null;
        _activeLaserTailCore = null;
        bool isLaser = ToolMode == ToolMode.Pen && PenStyle == PenStyle.Laser;

        _activeStroke = new InkStrokeData
        {
            Color = PenColor,
            BaseThickness = PenThickness,
            PenStyle = ToolMode == ToolMode.Pen ? PenStyle : PenStyle.Ballpoint,
            ShapeMode = ToolMode,
            HighlighterAlpha = (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 40, 225),
            CurveConfig = Settings.Brush.Clone(),
            ShapeStart = pos,
            ShapeEnd = pos
        };

        if (_activeStroke.IsShape)
        {
            SeewoStrokeAlgorithm.RebuildShapeGeometry(_activeStroke);
        }
        else if (isLaser)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            _laserGroupFadeStartMs = now;
            _laserGroupFadeDurationMs = Math.Clamp(Settings.Laser.FadeDurationMs, 450.0, 4000.0);
            _laserCommittedLayer.Opacity = 1.0;
            _activeLaserTrail = new LaserPenEngine.LaserPenTrail
            {
                Color = PenColor,
                MaxWidth = Math.Max(3.6, PenThickness),
                HaloIntensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0),
                HaloSpread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0),
                IsActive = true
            };
            _activeLaserTrail.Points.Add(new LaserPenEngine.LaserPoint(pos.X, pos.Y));
            RenderLaserActiveLayer();
            EnsureRenderingSubscribed();
        }
        else
        {
            SeewoStrokeAlgorithm.TryAppendPoint(_activeStroke, pos, _clock.Elapsed.TotalMilliseconds, pressure);
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(_activeStroke);
        }

        RenderActiveLayer();
    }

    private void ContinueInput(Point pos, double pressure)
    {
        if (_activeLassoHandle != LassoHandle.None && _selectedStrokes.Count > 0)
        {
            if (!_lassoTransformSavedUndo)
            {
                CurrentPage.SaveUndoSnapshot();
                _lassoTransformSavedUndo = true;
            }

            Matrix m = Matrix.Identity;
            if (_activeLassoHandle == LassoHandle.Rotate)
            {
                Point c = _lassoTransformAnchor;
                double a0 = Math.Atan2(_lassoTransformLastPos.Y - c.Y, _lassoTransformLastPos.X - c.X);
                double a1 = Math.Atan2(pos.Y - c.Y, pos.X - c.X);
                double deg = (a1 - a0) * 180.0 / Math.PI;
                if (Math.Abs(deg) > 0.05)
                {
                    m.RotateAt(deg, c.X, c.Y);
                    _lassoTransformLastPos = pos;
                }
            }
            else
            {
                Point anchor = _lassoTransformAnchor;
                double oldDx = _lassoTransformLastPos.X - anchor.X;
                double oldDy = _lassoTransformLastPos.Y - anchor.Y;
                double newDx = pos.X - anchor.X;
                double newDy = pos.Y - anchor.Y;

                bool scaleX = _activeLassoHandle is LassoHandle.TopLeft or LassoHandle.TopRight
                    or LassoHandle.MidLeft or LassoHandle.MidRight
                    or LassoHandle.BottomLeft or LassoHandle.BottomRight;
                bool scaleY = _activeLassoHandle is LassoHandle.TopLeft or LassoHandle.TopCenter or LassoHandle.TopRight
                    or LassoHandle.BottomLeft or LassoHandle.BottomCenter or LassoHandle.BottomRight;

                double sx = 1.0;
                double sy = 1.0;
                if (scaleX && Math.Abs(oldDx) > 12.0 && Math.Sign(newDx) == Math.Sign(oldDx) && Math.Abs(newDx) > 12.0)
                    sx = Math.Clamp(newDx / oldDx, 0.5, 2.0);
                if (scaleY && Math.Abs(oldDy) > 12.0 && Math.Sign(newDy) == Math.Sign(oldDy) && Math.Abs(newDy) > 12.0)
                    sy = Math.Clamp(newDy / oldDy, 0.5, 2.0);

                if (Math.Abs(sx - 1.0) > 0.002 || Math.Abs(sy - 1.0) > 0.002)
                {
                    m.ScaleAt(sx, sy, anchor.X, anchor.Y);
                    _lassoTransformLastPos = pos;
                }
            }

            if (!m.IsIdentity)
            {
                foreach (var s in _selectedStrokes)
                    SeewoStrokeAlgorithm.TransformStroke(s, m);
                RecomputeSelectionBounds();
                _lastLassoRect = _selectionBounds;
                RenderCommittedLayer();
                RenderLassoOverlay();
            }
            return;
        }

        if (_isDraggingSelection)
        {
            Vector delta = pos - _lastSelectionDragPos;
            if (delta.Length > 0.5)
            {
                if (!_selectionMovedOnce)
                {
                    CurrentPage.SaveUndoSnapshot();
                    _selectionMovedOnce = true;
                }
                foreach (var s in _selectedStrokes)
                    SeewoStrokeAlgorithm.TranslateStroke(s, delta);
                if (!_lastLassoRect.IsEmpty)
                    _lastLassoRect.Offset(delta);
                _lastSelectionDragPos = pos;
                RecomputeSelectionBounds();
                RenderCommittedLayer();
                RenderLassoOverlay();
            }
            return;
        }

        if (_isLassoSelecting)
        {
            if (IsRectLasso)
            {
                _rectLassoCurrent = new Rect(_rectLassoStart, pos);
                RenderLassoOverlay();
            }
            else if (_lassoLoop.Count == 0 || Distance(_lassoLoop[^1], pos) >= 4.0)
            {
                _lassoLoop.Add(pos);
                RenderLassoOverlay();
            }
            return;
        }

        if (_isLaserDotActive)
        {
            _laserDotPos = pos;
            RenderLaserLayer();
            return;
        }

        if (_isErasing)
        {
            RenderEraserCursor(pos, true, isPalm: _isPalmErasing);
            TryEraseSegment(_lastEraserPos, pos, _activeEraserRadius);
            _lastEraserPos = pos;
            return;
        }

        if (!_isDrawing || _activeStroke == null)
            return;

        if (_activeStroke.IsShape)
        {
            if (_activeStroke.IsRecognizedByHold)
            {
                SeewoStrokeAlgorithm.UpdateRecognizedShapeDrag(_activeStroke, pos, Settings.ShapeRecognition.SnapAxis);
            }
            else
            {
                _activeStroke.ShapeEnd = ApplyShiftConstraint(_activeStroke.ShapeStart, pos, _activeStroke.ShapeMode);
                SeewoStrokeAlgorithm.RebuildShapeGeometry(_activeStroke);
            }
            RenderActiveLayer();
        }
        else if (_activeStroke.PenStyle == PenStyle.Laser && _activeLaserTrail != null)
        {
            var pts = _activeLaserTrail.Points;
            if (pts.Count == 0)
            {
                pts.Add(new LaserPenEngine.LaserPoint(pos.X, pos.Y));
                RequestActiveFrame();
            }
            else
            {
                var last = pts[^1];
                double dx = pos.X - last.X;
                double dy = pos.Y - last.Y;
                if (dx * dx + dy * dy >= 6.25) // 2.5px 去抖，点数精简流畅
                {
                    pts.Add(new LaserPenEngine.LaserPoint(pos.X, pos.Y));
                    RequestActiveFrame();
                }
            }
        }
        else
        {
            ResetHoldTimer(pos);
            if (SeewoStrokeAlgorithm.TryAppendPoint(_activeStroke, pos, _clock.Elapsed.TotalMilliseconds, pressure))
            {
                if (_activeStroke.PenStyle == PenStyle.Tape)
                    SeewoStrokeAlgorithm.RebuildStrokeGeometry(_activeStroke);
                RequestActiveFrame();
            }
        }
    }

    private void EndInput()
    {
        _holdShapeTimer.Stop();

        if (_activeLassoHandle != LassoHandle.None)
        {
            _activeLassoHandle = LassoHandle.None;
            if (_lassoTransformSavedUndo)
                StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            if (_selectionMovedOnce)
                StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_isLassoSelecting)
        {
            _isLassoSelecting = false;
            _selectedStrokes.Clear();
            _lastLassoRect = Rect.Empty;

            if (IsRectLasso)
            {
                if (_rectLassoCurrent.Width >= 14 && _rectLassoCurrent.Height >= 14)
                {
                    _lastLassoRect = _rectLassoCurrent;
                    foreach (var s in CurrentPage.Strokes)
                    {
                        if (!s.Bounds.IsEmpty && s.Bounds.IntersectsWith(_lastLassoRect))
                            _selectedStrokes.Add(s);
                    }
                }
                _rectLassoCurrent = Rect.Empty;
            }
            else if (_lassoLoop.Count >= 3)
            {
                Rect loopBounds = Rect.Empty;
                foreach (var pt in _lassoLoop)
                    loopBounds.Union(pt);
                if (loopBounds.Width >= 14 && loopBounds.Height >= 14)
                    _lastLassoRect = loopBounds;

                foreach (var s in CurrentPage.Strokes)
                {
                    if (s.Bounds.IsEmpty) continue;
                    Point center = new(s.Bounds.Left + s.Bounds.Width * 0.5, s.Bounds.Top + s.Bounds.Height * 0.5);
                    bool hit = SeewoStrokeAlgorithm.IsPointInPolygon(center, _lassoLoop);
                    if (!hit && s.SmoothedPoints.Count > 0)
                    {
                        for (int i = 0; i < s.SmoothedPoints.Count; i += Math.Max(1, s.SmoothedPoints.Count / 8))
                        {
                            if (SeewoStrokeAlgorithm.IsPointInPolygon(s.SmoothedPoints[i].Position, _lassoLoop))
                            {
                                hit = true;
                                break;
                            }
                        }
                    }
                    if (hit) _selectedStrokes.Add(s);
                }
            }

            _lassoLoop.Clear();
            RecomputeSelectionBounds();
            RenderLassoOverlay();
            SelectionChanged?.Invoke(this, HasSelection);
            if (IsRectLasso && !_lastLassoRect.IsEmpty)
                StatusToastRequested?.Invoke(this, _selectedStrokes.Count > 0
                    ? $"已框选区域（{_selectedStrokes.Count} 条笔迹），可截屏或存为贴纸"
                    : "已框选区域，可直接截屏或存为贴纸");
            else if (_selectedStrokes.Count > 0)
                StatusToastRequested?.Invoke(this, $"已选中 {_selectedStrokes.Count} 条笔迹，可拖动或存为贴纸");
            return;
        }

        if (_isLaserDotActive)
        {
            _isLaserDotActive = false;
            RenderLaserLayer();
            return;
        }

        if (_isErasing)
        {
            _isErasing = false;
            RenderEraserCursor(_lastEraserPos, false, isPalm: false);
            if (_eraserDidRemoveAny)
                StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!_isDrawing || _activeStroke == null)
            return;

        _isDrawing = false;
        var finished = _activeStroke;
        _activeStroke = null;
        bool hadChunks = _activeBakedRawEnd > 0;
        if (hadChunks && !finished.IsShape)
        {
            // 若松手前还有最后几个未刷新的点，先补算一次尾段
            if (_activeDirty)
            {
                _activeDirty = false;
                UpdateActiveStrokeSlidingChunks(finished);
            }
            // 直接把已实时烘焙的前缀块 + 尾段合成为最终几何体，松手 100% 零变形、零重算！
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var g in _activePrefixGeometries)
                group.Children.Add(g);
            if (_activeTailGeometry != null)
                group.Children.Add(_activeTailGeometry);
            group.Freeze();
            finished.CachedGeometry = group;
            finished.Bounds = group.Bounds;
            finished.SmoothedPoints = new List<InkSamplePoint>(finished.RawPoints);
            finished.IsFinalized = true;
        }
        else if (!finished.IsShape && _activeDirty)
        {
            _activeDirty = false;
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(finished);
            finished.IsFinalized = true;
        }
        else
        {
            finished.IsFinalized = true;
            if (finished.CachedGeometry == null)
                SeewoStrokeAlgorithm.FinalizeStroke(finished);
        }

        _activePrefixLayer.Children.Clear();
        _activePrefixGeometries.Clear();
        _activeBakedRawEnd = 0;
        _activeTailGeometry = null;
        _activeLaserTailCore = null;
        ClearVisual(_activeLayer);
        if (finished.PenStyle != PenStyle.Laser)
            ClearVisual(_laserActiveLayer);

        // 智能图形画笔模式：松手时若尚未触发停顿识别，再尝试一次自动识别
        if (ToolMode == ToolMode.AutoShape && !finished.IsShape)
        {
            var autoCfg = new ShapeRecognitionConfig
            {
                Enabled = true,
                SnapAxis = Settings.ShapeRecognition.SnapAxis,
                Sensitivity = Math.Max(Settings.ShapeRecognition.Sensitivity, 1.18)
            };
            if (SeewoStrokeAlgorithm.TryRecognizeShape(finished, autoCfg, out string recognizedLabel))
            {
                StatusToastRequested?.Invoke(this, $"智能图形：{recognizedLabel}");
            }
        }

        // 胶带轻点切换揭开/遮盖状态（类似 GoodNotes 胶带复习）
        if (finished.PenStyle == PenStyle.Tape && finished.RawPoints.Count > 0)
        {
            double span = Distance(finished.RawPoints[0].Position, finished.RawPoints[^1].Position);
            if (span < 12.0)
            {
                Point tapPos = finished.RawPoints[0].Position;
                for (int i = CurrentPage.Strokes.Count - 1; i >= 0; i--)
                {
                    var s = CurrentPage.Strokes[i];
                    if (s.PenStyle == PenStyle.Tape && s.CachedGeometry != null && s.CachedGeometry.FillContains(tapPos))
                    {
                        s.IsTapeRevealed = !s.IsTapeRevealed;
                        RenderCommittedLayer();
                        StatusToastRequested?.Invoke(this, s.IsTapeRevealed ? "已揭开胶带" : "已重新遮盖胶带");
                        return;
                    }
                }
            }
        }

        // 涂抹清除（Scribble to Erase）：在已有笔迹上来回涂抹自动擦除
        if (Settings.EnableScribbleErase &&
            !finished.IsShape &&
            finished.PenStyle != PenStyle.Laser &&
            finished.PenStyle != PenStyle.Tape &&
            CurrentPage.Strokes.Count > 0)
        {
            var targets = SeewoStrokeAlgorithm.DetectScribbleEraseTargets(finished, CurrentPage.Strokes, Settings.ScribbleEraseReversals);
            if (targets.Count > 0)
            {
                CurrentPage.SaveUndoSnapshot();
                foreach (var t in targets)
                    CurrentPage.Strokes.Remove(t);
                RenderCommittedLayer();
                StateChanged?.Invoke(this, EventArgs.Empty);
                StatusToastRequested?.Invoke(this, $"已涂抹清除 {targets.Count} 条笔迹");
                return;
            }
        }

        if (finished.PenStyle == PenStyle.Laser)
        {
            if (_activeLaserTrail != null)
            {
                var completedTrail = _activeLaserTrail;
                completedTrail.IsActive = false;
                _activeLaserTrail = null;

                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                    LaserPenEngine.RenderTrail(dc, completedTrail);
                _laserCommittedLayer.Children.Add(dv);
            }
            ClearVisual(_laserActiveLayer);
            _laserGroupFadeStartMs = _clock.Elapsed.TotalMilliseconds;
            _laserGroupFadeDurationMs = Math.Clamp(Settings.Laser.FadeDurationMs, 450.0, 4000.0);
            _laserCommittedLayer.Opacity = 1.0;
            EnsureRenderingSubscribed();
            return;
        }

        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.Add(finished);
        AppendCommittedStrokeVisual(finished);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static Point ApplyShiftConstraint(Point start, Point end, ToolMode mode)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            return end;

        double dx = end.X - start.X;
        double dy = end.Y - start.Y;

        if (mode is ToolMode.ShapeLine or ToolMode.ShapeDashedLine or ToolMode.ShapeArrow or ToolMode.ShapeDoubleArrow)
        {
            double angle = Math.Atan2(dy, dx);
            double snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            double len = Math.Sqrt(dx * dx + dy * dy);
            return new Point(start.X + Math.Cos(snapped) * len, start.Y + Math.Sin(snapped) * len);
        }

        double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
        return new Point(start.X + Math.Sign(dx) * side, start.Y + Math.Sign(dy) * side);
    }

    private void TryEraseSegment(Point p0, Point p1, double radius)
    {
        bool changed = false;

        if (Settings.EraserMode == EraserMode.VectorSplit)
        {
            var copy = new List<InkStrokeData>(CurrentPage.Strokes);
            if (SeewoStrokeAlgorithm.ApplyVectorSplitErase(copy, p0, p1, radius))
            {
                if (!_eraserDidRemoveAny)
                {
                    CurrentPage.SaveUndoSnapshot();
                    _eraserDidRemoveAny = true;
                }
                CurrentPage.Strokes.Clear();
                CurrentPage.Strokes.AddRange(copy);
                changed = true;
            }
        }
        else
        {
            for (int i = CurrentPage.Strokes.Count - 1; i >= 0; i--)
            {
                if (SeewoStrokeAlgorithm.HitTestStroke(CurrentPage.Strokes[i], p1, radius))
                {
                    if (!_eraserDidRemoveAny)
                    {
                        CurrentPage.SaveUndoSnapshot();
                        _eraserDidRemoveAny = true;
                    }
                    CurrentPage.Strokes.RemoveAt(i);
                    changed = true;
                }
            }
        }

        if (changed)
            RenderCommittedLayer();
    }

    #region Rendering (Pure Direct3D GPU Pipeline: Fast Continuous Live Polyline + O(1) Committed Visuals)

    private void AppendCommittedStrokeVisual(InkStrokeData stroke)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            DrawStroke(dc, stroke, 1.0);
        _committedLayer.Children.Add(dv);
    }

    private void RenderCommittedLayer()
    {
        _committedLayer.Children.Clear();
        foreach (var stroke in CurrentPage.Strokes)
            AppendCommittedStrokeVisual(stroke);
    }

    private void EnsureRenderingSubscribed()
    {
        if (!_isRenderingSubscribed)
        {
            _isRenderingSubscribed = true;
            CompositionTarget.Rendering += OnCompositionTargetRendering;
        }
    }

    private void RequestActiveFrame()
    {
        _activeDirty = true;
        EnsureRenderingSubscribed();
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (_activeDirty)
        {
            _activeDirty = false;
            if (_activeStroke != null && !_activeStroke.IsShape && _activeStroke.PenStyle != PenStyle.Laser)
            {
                UpdateActiveStrokeSlidingChunks(_activeStroke);
            }
            foreach (var s in _multiTouchStrokes.Values)
                SeewoStrokeAlgorithm.RebuildStrokeGeometry(s);
            RenderActiveLayer();
        }

        // 零 CPU 重绘的纯 GPU 图层透明度淡出（仅修改 _laserCommittedLayer.Opacity）
        if (_laserCommittedLayer.Children.Count > 0)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            if (_activeLaserTrail != null)
            {
                _laserGroupFadeStartMs = now;
                _laserCommittedLayer.Opacity = 1.0;
            }
            else
            {
                double t = Math.Clamp((now - _laserGroupFadeStartMs) / Math.Max(300.0, _laserGroupFadeDurationMs), 0.0, 1.0);
                double fadeT = t <= 0.35 ? 0.0 : (t - 0.35) / 0.65;
                double alpha = Math.Clamp(1.0 - fadeT * fadeT, 0.0, 1.0);
                if (alpha <= 0.01)
                {
                    _laserCommittedLayer.Children.Clear();
                    _laserCommittedLayer.Opacity = 1.0;
                }
                else
                {
                    _laserCommittedLayer.Opacity = alpha;
                }
            }
        }

        if (!_activeDirty && !_isDrawing && _multiTouchStrokes.Count == 0 && _laserCommittedLayer.Children.Count == 0 && _activeLaserTrail == null && !_isLaserDotActive)
        {
            _isRenderingSubscribed = false;
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
        }
    }

    private void UpdateActiveStrokeSlidingChunks(InkStrokeData stroke)
    {
        if (stroke.PenStyle == PenStyle.Tape || stroke.RawPoints.Count <= 48)
        {
            _activeBakedRawEnd = 0;
            _activeTailGeometry = null;
            _activeLaserTailCore = null;
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(stroke);
            return;
        }

        // 每累积超过 48 个未烘焙点，将前 32 个点（带 2 点无缝重叠）烘焙进 _activePrefixLayer，永不重算！
        const int chunkStep = 32;
        const int tailKeep = 16;
        while (stroke.RawPoints.Count - _activeBakedRawEnd >= chunkStep + tailKeep)
        {
            int sliceStart = Math.Max(0, _activeBakedRawEnd - 2);
            int nextEnd = _activeBakedRawEnd + chunkStep;
            int sliceCount = (nextEnd + 1) - sliceStart;
            var chunkGeo = SeewoStrokeAlgorithm.BuildSliceGeometry(stroke, sliceStart, sliceCount, applyTailTaper: false);
            if (chunkGeo != null)
            {
                _activePrefixGeometries.Add(chunkGeo);
                AppendPrefixChunkVisual(stroke, chunkGeo, sliceStart, sliceCount);
            }
            _activeBakedRawEnd = nextEnd;
        }

        // 仅对最后 <= 48 个点实时计算压感与收尖笔锋（耗时恒定 < 0.15ms！）
        int tailStart = Math.Max(0, _activeBakedRawEnd - 2);
        int tailCount = stroke.RawPoints.Count - tailStart;
        _activeTailGeometry = SeewoStrokeAlgorithm.BuildSliceGeometry(stroke, tailStart, tailCount, applyTailTaper: true);

        if (stroke.PenStyle == PenStyle.Laser && tailCount >= 2)
        {
            var core = new StreamGeometry();
            using (var ctx = core.Open())
            {
                ctx.BeginFigure(stroke.RawPoints[tailStart].Position, false, false);
                for (int i = tailStart + 1; i < stroke.RawPoints.Count; i++)
                    ctx.LineTo(stroke.RawPoints[i].Position, true, true);
            }
            core.Freeze();
            _activeLaserTailCore = core;
        }
    }

    private void AppendPrefixChunkVisual(InkStrokeData stroke, Geometry chunkGeo, int sliceStart, int sliceCount)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (stroke.PenStyle == PenStyle.Laser)
            {
                double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
                double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
                Color c = stroke.Color;
                double baseW = Math.Max(3.0, stroke.BaseThickness);

                var core = new StreamGeometry();
                int end = Math.Min(stroke.RawPoints.Count, sliceStart + sliceCount);
                using (var ctx = core.Open())
                {
                    ctx.BeginFigure(stroke.RawPoints[sliceStart].Position, false, false);
                    for (int i = sliceStart + 1; i < end; i++)
                        ctx.LineTo(stroke.RawPoints[i].Position, true, true);
                }
                core.Freeze();

                if (intensity > 0.01)
                {
                    var haloBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(92 * intensity, 0, 255), c.R, c.G, c.B));
                    haloBrush.Freeze();
                    var haloPen = new Pen(haloBrush, baseW * (1.65 + spread * 0.72)) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                    haloPen.Freeze();
                    dc.DrawGeometry(null, haloPen, core);
                }
                var mainBrush = new SolidColorBrush(c);
                mainBrush.Freeze();
                dc.DrawGeometry(mainBrush, null, chunkGeo);

                byte hr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.82, 0, 255);
                byte hg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.82, 0, 255);
                byte hb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.82, 0, 255);
                var coreBrush = new SolidColorBrush(Color.FromArgb(235, hr, hg, hb));
                coreBrush.Freeze();
                var corePen = new Pen(coreBrush, Math.Clamp(baseW * 0.24, 1.2, 3.0)) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                corePen.Freeze();
                dc.DrawGeometry(null, corePen, core);
            }
            else
            {
                var brush = new SolidColorBrush(stroke.EffectiveRenderColor);
                brush.Freeze();
                dc.DrawGeometry(brush, null, chunkGeo);
            }
        }
        _activePrefixLayer.Children.Add(dv);
    }

    private void RenderActiveLayer()
    {
        using (var dc = _activeLayer.RenderOpen())
        {
            if (_activeStroke != null && _activeStroke.PenStyle != PenStyle.Laser)
            {
                if (_activeBakedRawEnd > 0 && _activeTailGeometry != null)
                {
                    var brush = new SolidColorBrush(_activeStroke.EffectiveRenderColor);
                    brush.Freeze();
                    dc.DrawGeometry(brush, null, _activeTailGeometry);
                }
                else
                {
                    DrawStroke(dc, _activeStroke, 1.0);
                }
            }
            foreach (var s in _multiTouchStrokes.Values)
                DrawStroke(dc, s, 1.0);
        }

        // 激光笔实时书写时只重绘单条带笔锋活动轨迹（超长时仅画尾段），已画完的历史激光轨迹零重绘！
        if (_activeStroke != null && _activeStroke.PenStyle == PenStyle.Laser)
            RenderLaserActiveLayer();
    }

    private void OnLaserTick(object? sender, EventArgs e) => _laserTimer.Stop();

    private void RenderLaserLayer() => RenderLaserActiveLayer();

    /// <summary>
    /// 激光笔专属轻量化平滑路径：中点二次贝塞尔单线，零多边形开销，书写与抬笔 100% 一致
    /// </summary>
    private static Geometry? BuildLaserPathGeometry(List<InkSamplePoint> pts)
    {
        int n = pts.Count;
        if (n == 0) return null;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (n == 1)
            {
                Point p = pts[0].Position;
                ctx.BeginFigure(p, isFilled: false, isClosed: false);
                ctx.LineTo(new Point(p.X + 0.5, p.Y + 0.5), isStroked: true, isSmoothJoin: true);
            }
            else if (n == 2)
            {
                ctx.BeginFigure(pts[0].Position, isFilled: false, isClosed: false);
                ctx.LineTo(pts[1].Position, isStroked: true, isSmoothJoin: true);
            }
            else
            {
                ctx.BeginFigure(pts[0].Position, isFilled: false, isClosed: false);
                for (int i = 1; i < n - 1; i++)
                {
                    Point curr = pts[i].Position;
                    Point next = pts[i + 1].Position;
                    Point mid = new((curr.X + next.X) * 0.5, (curr.Y + next.Y) * 0.5);
                    ctx.QuadraticBezierTo(curr, mid, isStroked: true, isSmoothJoin: true);
                }
                ctx.LineTo(pts[^1].Position, isStroked: true, isSmoothJoin: true);
            }
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>
    /// 三层纯 GPU 激光束绘制：外层柔光气晕 + 中层饱和霓虹主体 + 内层高亮白芯 + 笔尖激光光斑
    /// </summary>
    private static void DrawLaserBeam(
        DrawingContext dc,
        Geometry geo,
        Color c,
        double baseThickness,
        double intensity,
        double spread,
        Point? activeTip)
    {
        double w = Math.Max(3.2, baseThickness);

        // 1. 外层柔光气晕
        if (intensity > 0.01)
        {
            byte aOuter = (byte)Math.Clamp(56 * intensity, 0, 255);
            var outerBrush = new SolidColorBrush(Color.FromArgb(aOuter, c.R, c.G, c.B));
            outerBrush.Freeze();
            var outerPen = new Pen(outerBrush, w * (2.2 + spread * 0.85))
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            };
            outerPen.Freeze();
            dc.DrawGeometry(null, outerPen, geo);

            byte aMid = (byte)Math.Clamp(110 * intensity, 0, 255);
            var midBrush = new SolidColorBrush(Color.FromArgb(aMid, c.R, c.G, c.B));
            midBrush.Freeze();
            var midPen = new Pen(midBrush, w * (1.38 + spread * 0.32))
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            };
            midPen.Freeze();
            dc.DrawGeometry(null, midPen, geo);
        }

        // 2. 饱和本色激光主体
        var bodyBrush = new SolidColorBrush(Color.FromArgb(232, c.R, c.G, c.B));
        bodyBrush.Freeze();
        var bodyPen = new Pen(bodyBrush, w * 0.88)
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        bodyPen.Freeze();
        dc.DrawGeometry(null, bodyPen, geo);

        // 3. 锐利高亮白芯
        byte hr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.88, 0, 255);
        byte hg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.88, 0, 255);
        byte hb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.88, 0, 255);
        var coreBrush = new SolidColorBrush(Color.FromArgb(248, hr, hg, hb));
        coreBrush.Freeze();
        var corePen = new Pen(coreBrush, Math.Clamp(w * 0.34, 1.4, 3.8))
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        corePen.Freeze();
        dc.DrawGeometry(null, corePen, geo);

        // 4. 实时书写笔尖激光高亮光点
        if (activeTip.HasValue)
        {
            double tipR = w * (1.15 + spread * 0.45);
            var tipBrush = new RadialGradientBrush
            {
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Colors.White, 0.0),
                    new GradientStop(Color.FromArgb(245, hr, hg, hb), 0.28),
                    new GradientStop(Color.FromArgb((byte)Math.Clamp(185 * intensity, 40, 220), c.R, c.G, c.B), 0.58),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0)
                }
            };
            tipBrush.Freeze();
            dc.DrawEllipse(tipBrush, null, activeTip.Value, tipR, tipR);
        }
    }

    private void AppendLaserCommittedTrail(InkStrokeData stroke)
    {
        if (stroke.CachedGeometry == null) return;
        double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
        _laserCommittedLayer.Opacity = 1.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            DrawLaserBeam(dc, stroke.CachedGeometry, stroke.Color, stroke.BaseThickness, intensity, spread, activeTip: null);
        _laserCommittedLayer.Children.Add(dv);
    }

    private void RenderLaserActiveLayer()
    {
        double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);

        using var dc = _laserActiveLayer.RenderOpen();
        if (_activeLaserTrail != null)
        {
            LaserPenEngine.RenderTrail(dc, _activeLaserTrail);
        }

        if (_isLaserDotActive)
        {
            Color c = PenColor;
            double r = Math.Max(PenThickness * 1.1, 6.0);
            var haloBrush = new RadialGradientBrush
            {
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Colors.White, 0.0),
                    new GradientStop(Color.FromArgb(255, c.R, c.G, c.B), 0.30),
                    new GradientStop(Color.FromArgb((byte)(180 * intensity), c.R, c.G, c.B), 0.62),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0)
                }
            };
            haloBrush.Freeze();
            dc.DrawEllipse(haloBrush, null, _laserDotPos, r * (1.2 + spread * 1.1), r * (1.2 + spread * 1.1));
        }
    }

    private static void DrawLaserGlow(DrawingContext dc, InkStrokeData stroke, double opacityScale, double spread)
    {
        Geometry? geo = stroke.IsShape ? stroke.CachedGeometry : EnsureLaserCoreGeometry(stroke);
        if (geo == null) return;

        Color c = stroke.Color;
        double baseW = Math.Max(3.0, stroke.BaseThickness);

        // 单层轻量化矢量柔光外晕（配合 BitmapCache，书写与淡出全程 O(1) 满帧）
        byte aHalo = (byte)Math.Clamp(92 * opacityScale, 0, 255);
        var haloBrush = new SolidColorBrush(Color.FromArgb(aHalo, c.R, c.G, c.B));
        haloBrush.Freeze();
        var haloPen = new Pen(haloBrush, baseW * (1.65 + spread * 0.72))
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        haloPen.Freeze();
        dc.DrawGeometry(null, haloPen, geo);
    }

    private static Geometry? EnsureLaserCoreGeometry(InkStrokeData stroke)
    {
        var pts = stroke.SmoothedPoints;
        if (pts.Count < 2)
            return stroke.CachedGeometry;

        if (stroke.CachedLaserCoreGeometry == null || stroke.CachedLaserCorePointCount != pts.Count)
        {
            var centerGeo = new StreamGeometry();
            using (var ctx = centerGeo.Open())
            {
                int endIdx = pts.Count >= 4 ? pts.Count - 1 : pts.Count;
                ctx.BeginFigure(pts[0].Position, false, false);
                for (int i = 1; i < endIdx; i++)
                    ctx.LineTo(pts[i].Position, true, true);
            }
            centerGeo.Freeze();
            stroke.CachedLaserCoreGeometry = centerGeo;
            stroke.CachedLaserCorePointCount = pts.Count;
        }
        return stroke.CachedLaserCoreGeometry;
    }

    private static void DrawLaserBody(DrawingContext dc, InkStrokeData stroke, double opacityScale)
    {
        if (stroke.CachedGeometry == null) return;
        Color c = stroke.Color;
        byte a = (byte)Math.Clamp(255 * opacityScale, 0, 255);
        var mainBrush = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
        mainBrush.Freeze();

        if (stroke.IsShape)
        {
            var mainPen = new Pen(mainBrush, stroke.BaseThickness)
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            };
            mainPen.Freeze();
            dc.DrawGeometry(null, mainPen, stroke.CachedGeometry);

            byte shr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.82, 0, 255);
            byte shg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.82, 0, 255);
            byte shb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.82, 0, 255);
            var shapeCoreBrush = new SolidColorBrush(Color.FromArgb((byte)(a * 0.92), shr, shg, shb));
            shapeCoreBrush.Freeze();
            var shapeCorePen = new Pen(shapeCoreBrush, Math.Clamp(stroke.BaseThickness * 0.24, 1.2, 3.0))
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            };
            shapeCorePen.Freeze();
            dc.DrawGeometry(null, shapeCorePen, stroke.CachedGeometry);
            return;
        }

        // 1. 纯正本色带笔锋主体
        dc.DrawGeometry(mainBrush, null, stroke.CachedGeometry);

        // 2. 复用缓存的中心高亮光丝几何体（避免每帧重新构造 StreamGeometry 导致卡顿）
        var pts = stroke.SmoothedPoints;
        if (pts.Count >= 3)
        {
            if (stroke.CachedLaserCoreGeometry == null || stroke.CachedLaserCorePointCount != pts.Count)
            {
                var centerGeo = new StreamGeometry();
                using (var ctx = centerGeo.Open())
                {
                    int endIdx = Math.Max(2, pts.Count - 2);
                    ctx.BeginFigure(pts[0].Position, false, false);
                    for (int i = 1; i < endIdx; i++)
                        ctx.LineTo(pts[i].Position, true, true);
                }
                centerGeo.Freeze();
                stroke.CachedLaserCoreGeometry = centerGeo;
                stroke.CachedLaserCorePointCount = pts.Count;
            }

            byte hr = (byte)Math.Clamp(c.R + (255 - c.R) * 0.82, 0, 255);
            byte hg = (byte)Math.Clamp(c.G + (255 - c.G) * 0.82, 0, 255);
            byte hb = (byte)Math.Clamp(c.B + (255 - c.B) * 0.82, 0, 255);
            var coreBrush = new SolidColorBrush(Color.FromArgb((byte)(a * 0.92), hr, hg, hb));
            coreBrush.Freeze();
            var corePen = new Pen(coreBrush, Math.Clamp(stroke.BaseThickness * 0.24, 1.2, 3.2))
            {
                LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
            };
            corePen.Freeze();
            dc.DrawGeometry(null, corePen, stroke.CachedLaserCoreGeometry);
        }
    }

    private void RecomputeSelectionBounds()
    {
        if (_selectedStrokes.Count == 0)
        {
            _selectionBounds = Rect.Empty;
            return;
        }

        Rect union = Rect.Empty;
        foreach (var s in _selectedStrokes)
        {
            if (!s.Bounds.IsEmpty)
                union.Union(s.Bounds);
        }
        if (!union.IsEmpty)
            union.Inflate(10, 10);
        _selectionBounds = union;
    }

    private static (LassoHandle Handle, Point Pos)[] GetLassoHandles(Rect b)
    {
        double mx = b.Left + b.Width * 0.5;
        double my = b.Top + b.Height * 0.5;
        return
        [
            (LassoHandle.TopLeft, new Point(b.Left, b.Top)),
            (LassoHandle.TopCenter, new Point(mx, b.Top)),
            (LassoHandle.TopRight, new Point(b.Right, b.Top)),
            (LassoHandle.MidLeft, new Point(b.Left, my)),
            (LassoHandle.MidRight, new Point(b.Right, my)),
            (LassoHandle.BottomLeft, new Point(b.Left, b.Bottom)),
            (LassoHandle.BottomCenter, new Point(mx, b.Bottom)),
            (LassoHandle.BottomRight, new Point(b.Right, b.Bottom)),
            (LassoHandle.Rotate, new Point(mx, b.Top - 28.0))
        ];
    }

    private static LassoHandle HitTestLassoHandle(Rect box, Point pos)
    {
        const double hitR = 14.0;
        foreach (var (handle, pt) in GetLassoHandles(box))
        {
            if (Distance(pt, pos) <= hitR)
                return handle;
        }
        return LassoHandle.None;
    }

    private static Point GetHandleAnchor(Rect b, LassoHandle handle)
    {
        double mx = b.Left + b.Width * 0.5;
        double my = b.Top + b.Height * 0.5;
        return handle switch
        {
            LassoHandle.TopLeft => new Point(b.Right, b.Bottom),
            LassoHandle.TopCenter => new Point(mx, b.Bottom),
            LassoHandle.TopRight => new Point(b.Left, b.Bottom),
            LassoHandle.MidLeft => new Point(b.Right, my),
            LassoHandle.MidRight => new Point(b.Left, my),
            LassoHandle.BottomLeft => new Point(b.Right, b.Top),
            LassoHandle.BottomCenter => new Point(mx, b.Top),
            LassoHandle.BottomRight => new Point(b.Left, b.Top),
            _ => new Point(mx, my)
        };
    }

    private void RenderLassoOverlay()
    {
        using var dc = _overlayLayer.RenderOpen();

        if (_isLassoSelecting)
        {
            if (IsRectLasso && !_rectLassoCurrent.IsEmpty)
            {
                var fill = new SolidColorBrush(Color.FromArgb(26, 56, 189, 248));
                var pen = new Pen(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 2.0) { DashStyle = DashStyles.Dash };
                dc.DrawRectangle(fill, pen, _rectLassoCurrent);
            }
            else if (_lassoLoop.Count >= 2)
            {
                var sg = new StreamGeometry();
                using (var ctx = sg.Open())
                {
                    ctx.BeginFigure(_lassoLoop[0], isFilled: true, isClosed: true);
                    for (int i = 1; i < _lassoLoop.Count; i++)
                        ctx.LineTo(_lassoLoop[i], isStroked: true, isSmoothJoin: true);
                }
                var fill = new SolidColorBrush(Color.FromArgb(26, 56, 189, 248));
                var pen = new Pen(new SolidColorBrush(Color.FromRgb(56, 189, 248)), 2.0) { DashStyle = DashStyles.Dash };
                dc.DrawGeometry(fill, pen, sg);
            }
        }

        Rect box = !_selectionBounds.IsEmpty ? _selectionBounds : _lastLassoRect;
        if (!box.IsEmpty && (_selectedStrokes.Count > 0 || !_lastLassoRect.IsEmpty))
        {
            var accentBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            accentBrush.Freeze();
            var fill = new SolidColorBrush(Color.FromArgb(20, 56, 189, 248));
            fill.Freeze();
            var pen = new Pen(accentBrush, 1.8) { DashStyle = DashStyles.Dash };
            pen.Freeze();
            dc.DrawRoundedRectangle(fill, pen, box, IsRectLasso ? 2 : 8, IsRectLasso ? 2 : 8);

            // 选中笔迹时绘制经典 9 点控制手柄（8 个缩放点 + 顶部 1 个旋转点）
            if (_selectedStrokes.Count > 0 && !_selectionBounds.IsEmpty)
            {
                var solidPen = new Pen(accentBrush, 1.8);
                solidPen.Freeze();
                Point topCenter = new(box.Left + box.Width * 0.5, box.Top);
                Point rotPt = new(topCenter.X, box.Top - 28.0);
                dc.DrawLine(solidPen, topCenter, rotPt);

                foreach (var (handle, pt) in GetLassoHandles(box))
                {
                    if (handle == LassoHandle.Rotate)
                    {
                        dc.DrawEllipse(Brushes.White, solidPen, pt, 6.5, 6.5);
                        dc.DrawEllipse(accentBrush, null, pt, 2.2, 2.2);
                    }
                    else
                    {
                        dc.DrawRoundedRectangle(Brushes.White, solidPen, new Rect(pt.X - 5.0, pt.Y - 5.0, 10.0, 10.0), 2.5, 2.5);
                    }
                }
            }
        }
    }

    private void RenderEraserCursor(Point pos, bool active, bool isPalm)
    {
        using var dc = _overlayLayer.RenderOpen();
        double r = isPalm ? _activeEraserRadius : Settings.EraserRadius;

        if (isPalm)
        {
            var fill = new SolidColorBrush(Color.FromArgb(48, 56, 189, 248));
            var outerPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 56, 189, 248)), 2.2) { DashStyle = DashStyles.Dash };
            dc.DrawEllipse(fill, outerPen, pos, r, r);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), 1.0), pos, r * 0.72, r * 0.72);
        }
        else
        {
            var fill = new SolidColorBrush(active ? Color.FromArgb(60, 239, 68, 68) : Color.FromArgb(26, 255, 255, 255));
            var pen = new Pen(new SolidColorBrush(active ? Color.FromRgb(239, 68, 68) : Color.FromArgb(210, 255, 255, 255)), 1.8);
            dc.DrawEllipse(fill, pen, pos, r, r);
        }
    }

    private void DrawStroke(DrawingContext dc, InkStrokeData stroke, double opacityScale)
    {
        if (stroke.CachedGeometry == null)
            return;

        Color baseColor = stroke.EffectiveRenderColor;
        byte a = (byte)Math.Clamp(baseColor.A * opacityScale, 0, 255);
        Color renderColor = Color.FromArgb(a, baseColor.R, baseColor.G, baseColor.B);

        if (stroke.IsShape)
        {
            var penBrush = new SolidColorBrush(renderColor);
            penBrush.Freeze();
            var pen = new Pen(penBrush, stroke.BaseThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
                DashStyle = stroke.IsDashedShape ? DashStyles.Dash : DashStyles.Solid
            };
            pen.Freeze();
            dc.DrawGeometry(null, pen, stroke.CachedGeometry);
            return;
        }

        if (stroke.PenStyle == PenStyle.Laser)
        {
            // 1. 外层柔光光晕（现在 isStroked=true 真正生效，光晕饱满包在笔迹外面！）
            double t = Math.Max(stroke.BaseThickness, 4.0);
            double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
            double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);

            if (intensity > 0.01)
            {
                var outerHalo = new Pen(
                    new SolidColorBrush(Color.FromArgb((byte)(a * 0.22 * intensity), baseColor.R, baseColor.G, baseColor.B)),
                    t * (1.6 + spread * 2.0))
                {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                dc.DrawGeometry(null, outerHalo, stroke.CachedGeometry);

                var midHalo = new Pen(
                    new SolidColorBrush(Color.FromArgb((byte)(a * 0.42 * intensity), baseColor.R, baseColor.G, baseColor.B)),
                    t * (0.85 + spread * 1.05))
                {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                dc.DrawGeometry(null, midHalo, stroke.CachedGeometry);

                var innerHalo = new Pen(
                    new SolidColorBrush(Color.FromArgb((byte)(a * 0.68 * intensity), baseColor.R, baseColor.G, baseColor.B)),
                    t * (0.35 + spread * 0.42))
                {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                dc.DrawGeometry(null, innerHalo, stroke.CachedGeometry);
            }

            // 2. 纯正本色带笔锋主体
            var mainBrush = new SolidColorBrush(renderColor);
            dc.DrawGeometry(mainBrush, null, stroke.CachedGeometry);

            // 3. 沿着笔迹中心骨架绘制一条细的高亮光丝（不遮挡主体本色！）
            var pts = stroke.SmoothedPoints;
            if (pts.Count >= 2)
            {
                var centerGeo = new StreamGeometry();
                using (var ctx = centerGeo.Open())
                {
                    ctx.BeginFigure(pts[0].Position, isFilled: false, isClosed: false);
                    for (int i = 1; i < pts.Count; i++)
                        ctx.LineTo(pts[i].Position, isStroked: true, isSmoothJoin: true);
                }
                centerGeo.Freeze();

                // 细高亮光丝：极细（约 26% 线宽），高光向柔和亮白混合，淡出时同步自然消散
                byte hr = (byte)Math.Clamp(baseColor.R + (255 - baseColor.R) * 0.78, 0, 255);
                byte hg = (byte)Math.Clamp(baseColor.G + (255 - baseColor.G) * 0.78, 0, 255);
                byte hb = (byte)Math.Clamp(baseColor.B + (255 - baseColor.B) * 0.78, 0, 255);
                var corePen = new Pen(
                    new SolidColorBrush(Color.FromArgb((byte)(a * 0.90), hr, hg, hb)),
                    Math.Clamp(t * 0.26, 1.4, 3.6))
                {
                    LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
                };
                dc.DrawGeometry(null, corePen, centerGeo);
            }
            return;
        }

        var brush = new SolidColorBrush(renderColor);
        brush.Freeze();
        if (stroke.PenStyle == PenStyle.Tape && stroke.IsTapeRevealed)
        {
            var outlineBrush = new SolidColorBrush(Color.FromArgb(140, baseColor.R, baseColor.G, baseColor.B));
            outlineBrush.Freeze();
            var outlinePen = new Pen(outlineBrush, 1.4) { DashStyle = DashStyles.Dash };
            outlinePen.Freeze();
            dc.DrawGeometry(brush, outlinePen, stroke.CachedGeometry);
            return;
        }
        dc.DrawGeometry(brush, null, stroke.CachedGeometry);
    }

    private static void ClearVisual(DrawingVisual visual)
    {
        using var _ = visual.RenderOpen();
    }

    private static double Distance(Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    #endregion
}

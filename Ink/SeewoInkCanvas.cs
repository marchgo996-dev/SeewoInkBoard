using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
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
    private readonly DrawingVisual _committedLayer = new();
    private readonly DrawingVisual _activeLayer = new();
    private readonly ContainerVisual _laserHaloPlane = new();
    private readonly ContainerVisual _laserTrailHaloLayer = new();
    private readonly DrawingVisual _activeLaserLiveHalo = new();
    private readonly ContainerVisual _laserBodyPlane = new();
    private readonly ContainerVisual _laserTrailBodyLayer = new();
    private readonly DrawingVisual _activeLaserLiveBody = new();
    private readonly ContainerVisual _laserCorePlane = new();
    private readonly ContainerVisual _laserTrailCoreLayer = new();
    private readonly DrawingVisual _activeLaserLiveCore = new();
    private const int MaxLaserTrails = 24;
    private readonly BlurEffect _laserHaloBlurEffect = new()
    {
        Radius = 11.0,
        KernelType = KernelType.Box,
        RenderingBias = RenderingBias.Performance
    };
    private readonly BlurEffect _activeLaserHaloBlurEffect = new()
    {
        Radius = 11.0,
        KernelType = KernelType.Box,
        RenderingBias = RenderingBias.Performance
    };
    private readonly DrawingVisual _overlayLayer = new();
    private readonly ScaleTransform _zoomTransform = new(1.0, 1.0);
    private readonly TranslateTransform _panTransform = new();
    private readonly TransformGroup _viewportTransform = new();
    private readonly MatrixTransform _activeLassoGpuTransform = new();
    private readonly MatrixTransform _overlayDragTransform = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _laserTimer;
    private readonly DispatcherTimer _holdShapeTimer;
    private readonly DispatcherTimer _zoomAnimationTimer;
    private double _zoomAnimationStart;
    private double _zoomAnimationTarget;
    private double _zoomAnimationStartedAtMs;
    private Point _zoomAnimationAnchor;
    private Vector _zoomAnimationStartPan;
    private Vector _zoomAnimationTargetPan;
    private double _lastLaserRenderMs;
    private double _lastLassoOverlayMs;
    private readonly Dictionary<(string Text, Color Color, int SizeTenths), FormattedText> _formattedTextCache = new();

    private FormattedText GetCachedFormattedText(string text, Brush brush, double fontSize)
    {
        Color c = brush is SolidColorBrush sb ? sb.Color : Colors.Black;
        int sizeTenths = Math.Max(40, (int)Math.Round(fontSize * 10.0));
        var key = (text, c, sizeTenths);
        if (_formattedTextCache.TryGetValue(key, out var ft))
            return ft;
        if (_formattedTextCache.Count >= 256)
            _formattedTextCache.Clear();
        ft = new FormattedText(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            CircleMathTypeface,
            sizeTenths / 10.0,
            brush,
            1.0);
        _formattedTextCache[key] = ft;
        return ft;
    }

    // 冻结画刷/画笔缓存（避免套索拖动与重绘时高频重复分配）
    private readonly Dictionary<Color, SolidColorBrush> _strokeBrushCache = new();
    private readonly Dictionary<(Color Color, int ThicknessTenths, bool IsDashed), Pen> _shapePenCache = new();

    private SolidColorBrush GetCachedStrokeBrush(Color color)
    {
        if (_strokeBrushCache.TryGetValue(color, out var brush))
            return brush;
        if (_strokeBrushCache.Count >= 256)
            _strokeBrushCache.Clear();
        brush = CreateFrozenBrush(color);
        _strokeBrushCache[color] = brush;
        return brush;
    }

    private Pen GetCachedShapePen(Color color, double thickness, bool isDashed)
    {
        int tenths = Math.Max(1, (int)Math.Round(thickness * 10.0));
        var key = (color, tenths, isDashed);
        if (_shapePenCache.TryGetValue(key, out var pen))
            return pen;
        if (_shapePenCache.Count >= 256)
            _shapePenCache.Clear();
        pen = new Pen(GetCachedStrokeBrush(color), tenths / 10.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
            DashStyle = isDashed ? DashStyles.Dash : DashStyles.Solid
        };
        pen.Freeze();
        _shapePenCache[key] = pen;
        return pen;
    }

    // 激光笔冻结画刷/画笔缓存（避免实时书写每帧重复分配）
    private (Color Color, double Thickness, double Intensity, double Spread) _cachedLaserKey;
    private Pen? _cachedLaserOuterPen;
    private Pen? _cachedLaserHaloExpandPen;
    private SolidColorBrush? _cachedLaserHaloBrush;
    private Pen? _cachedLaserBodyPen;
    private SolidColorBrush? _cachedLaserMainBrush;
    private SolidColorBrush? _cachedLaserCoreBrush;
    private Pen? _cachedLaserCorePen;
    private RadialGradientBrush? _cachedLaserDotBrush;

    // 多人同时书写 & 白板/投屏双指缩放拖动/侧键拖动状态 & ICC-CE 触控/手掌擦隔离追踪
    private readonly Dictionary<int, Point> _activeTouchPoints = new();
    private readonly Dictionary<int, long> _touchDownTicks = new();
    private readonly Dictionary<int, InkStrokeData> _multiTouchStrokes = new();
    private readonly Dictionary<int, PalmEraserContactTracker> _palmTrackers = new();
    private readonly HashSet<int> _palmSuppressedTouches = new();
    private readonly PalmContactGroupTracker _palmGroupTracker = new()
    {
        MinimumContacts = 3,
        WindowMilliseconds = 150,
        Width = 125.0,
        Height = 125.0,
        Tolerance = 1.0
    };
    private const double CloseTwoFingerThresholdPx = 720.0;
    public const double MaxZoomFactor = 7.0;
    private bool _isTwoFingerPanning;
    private Point _lastTwoFingerMid;
    private double _lastTwoFingerDist;
    private int? _twoFingerAbsorbedTouchId;
    private bool _isCursorPanning;
    private Point _lastCursorPanPos;
    private int? _cursorPanTouchId;
    private bool _isSideButtonPanning;
    private Point _lastSidePanPos;
    private int? _activeStylusId;
    private int? _primaryTouchId;
    private int? _touchHoldStrokeId;
    private bool _isPalmGroupErasing;

    public bool IsWhiteboardMode { get; set; }
    public bool IsScrollDocumentActive { get; set; }
    public bool IsPanAllowed { get; set; }
    public double ZoomFactor => CurrentPage.ZoomFactor;
    public event EventHandler<Vector>? PanOffsetChanged;
    public event EventHandler<(double Zoom, Vector Pan)>? ViewportChanged;
    public event EventHandler<bool>? ReplayStateChanged;
    public bool IsReplayingInk => _isReplayingInk;

    private bool _isReplayingInk;
    private List<InkStrokeData>? _replayStrokes;
    private int _replayStrokeIndex;
    private double _replayStrokeProgress;
    private DispatcherTimer? _replayTimer;

    private readonly ContainerVisual _activeLaserBakedHalo = new();
    private readonly ContainerVisual _activeLaserBakedBody = new();
    private readonly ContainerVisual _activeLaserBakedCore = new();
    private int _laserBakedRawEnd;

    private sealed class LaserTrail
    {
        public required InkStrokeData Stroke { get; init; }
        public required ContainerVisual HaloVisual { get; init; }
        public required ContainerVisual BodyVisual { get; init; }
        public required ContainerVisual CoreVisual { get; init; }
        public double CreatedAtMs { get; set; }
        public double HoldDurationMs { get; init; }
        public double FadeDurationMs { get; init; }
    }

    private readonly List<LaserTrail> _laserTrails = new();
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
    private int? _touchEraserId;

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
    private readonly DispatcherTimer _circleLassoAnimTimer;
    private bool _isCircleLassoMorphing;
    private double _circleLassoAnimStartMs;
    private Geometry? _circleLassoSourceGeo;
    private Color _circleLassoSourceColor;
    private Point _circleLassoCenter;
    private List<Point>? _circleLassoTargetPoly;
    private readonly List<Point> _committedLassoLoop = new();
    private readonly List<InkStrokeData> _selectedStrokes = new();
    private readonly HashSet<InkStrokeData> _selectedStrokeSet = new();
    private Rect _selectionBounds = Rect.Empty;
    private Point _rectLassoStart;
    private Rect _rectLassoCurrent = Rect.Empty;
    private Rect _lastLassoRect = Rect.Empty;
    private bool _isLassoSelecting;
    private bool _isDraggingSelection;
    private bool _selectionMovedOnce;
    private bool _isLassoGpuDragActive;
    private bool _isLassoInteractionActive;
    private bool _isShapeVertexLayerSplit;
    private Vector _lassoDragTotalDelta;
    private bool _isLassoBubbleVisible;
    private bool _isLassoEditBoxActive;
    private bool _lassoTapCandidate;
    private Point _lassoPressStartPos;
    private Point _lastSelectionDragPos;
    private LassoHandle _activeLassoHandle = LassoHandle.None;
    private int _activeShapeControlIndex = -1;
    private Point _lassoTransformAnchor;
    private Point _lassoTransformStartPos;
    private Rect _lassoTransformInitialBounds = Rect.Empty;
    private Matrix _lassoTransformCurrentMatrix = Matrix.Identity;
    private bool _lassoTransformSavedUndo;

    private InkStrokeData? SingleSelectedShape =>
        _selectedStrokes.Count == 1 && _selectedStrokes[0].IsShape && _selectedStrokes[0].ShapeMode != ToolMode.StickerImage
            ? _selectedStrokes[0]
            : null;

    private bool IsAnyInputActive =>
        _isDrawing || _isErasing || _isLaserDotActive || _isLassoSelecting || _isDraggingSelection ||
        _activeLassoHandle != LassoHandle.None || _activeShapeControlIndex >= 0 ||
        _isDraggingAxesRay || _isDraggingThreePointCircle || _isDraggingCuboidDepth;

    public bool IsActiveInking => IsAnyInputActive;
    public bool IsRectLasso { get; set; }
    public bool HasSelection => _selectedStrokes.Count > 0 || !_lastLassoRect.IsEmpty;
    public bool HasSelectedStrokes => _selectedStrokes.Count > 0;
    public bool IsLassoBubbleVisible => _isLassoBubbleVisible;
    public bool IsLassoEditBoxActive => _isLassoEditBoxActive;
    public bool HasFillableSelectedShapes => _selectedStrokes.Any(s => s.IsClosedFillableShape);
    public bool AreSelectedShapesFilled => _selectedStrokes.Any(s => s.IsClosedFillableShape && s.FillColor.HasValue);
    public bool HasRecolorableSelectedStrokes => _selectedStrokes.Any(s => s.ShapeMode != ToolMode.StickerImage);
    public bool HasResizableThicknessSelectedStrokes => _selectedStrokes.Any(s => s.ShapeMode != ToolMode.StickerImage);
    public bool HasAnyAxesOnCurrentPage => CurrentPage.Strokes.Any(s => s.ShapeMode == ToolMode.ShapeAxes);

    public void EnableLassoEditBox()
    {
        if (!HasSelectedStrokes) return;
        _isLassoEditBoxActive = true;
        RenderLassoOverlay();
        SelectionChanged?.Invoke(this, HasSelection);
    }

    public void ToggleSelectedShapesHighlighterFill()
    {
        var fillable = _selectedStrokes.Where(s => s.IsClosedFillableShape).ToList();
        if (fillable.Count == 0)
            return;

        CurrentPage.SaveUndoSnapshot();
        bool allSameFilled = fillable.All(s => s.FillColor.HasValue && s.FillColor.Value == PenColor);
        byte alpha = (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 55, 180);
        foreach (var s in fillable)
        {
            if (allSameFilled)
            {
                s.FillColor = null;
            }
            else
            {
                s.FillColor = PenColor;
                s.FillAlpha = alpha;
            }
        }
        RenderCommittedLayer();
        SelectionChanged?.Invoke(this, HasSelection);
        StateChanged?.Invoke(this, EventArgs.Empty);
        StatusToastRequested?.Invoke(this, allSameFilled ? "已取消图形填色" : "已用荧光笔填色");
    }

    public int RecolorSelectedStrokes(Color color)
    {
        var targets = _selectedStrokes.Where(s => s.ShapeMode != ToolMode.StickerImage).ToList();
        if (targets.Count == 0)
            return 0;

        CurrentPage.SaveUndoSnapshot();
        foreach (var s in targets)
            s.Color = color;
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return targets.Count;
    }

    public double GetSelectedStrokesAverageThickness()
    {
        var targets = _selectedStrokes.Where(s => s.ShapeMode != ToolMode.StickerImage).ToList();
        if (targets.Count == 0)
            return Math.Clamp(PenThickness, 0.5, 28.0);
        return Math.Clamp(targets.Average(s => s.BaseThickness), 0.5, 28.0);
    }

    public int SetSelectedStrokesThickness(double newThickness, bool saveUndo = true, bool notifyState = true)
    {
        var targets = _selectedStrokes.Where(s => s.ShapeMode != ToolMode.StickerImage).ToList();
        if (targets.Count == 0)
            return 0;

        newThickness = Math.Clamp(newThickness, 0.5, 28.0);
        if (saveUndo)
            CurrentPage.SaveUndoSnapshot();

        foreach (var s in targets)
        {
            double oldThick = Math.Max(0.3, s.BaseThickness);
            double ratio = newThickness / oldThick;
            s.BaseThickness = newThickness;
            if (!s.IsShape)
            {
                for (int i = 0; i < s.RawPoints.Count; i++)
                {
                    var pt = s.RawPoints[i];
                    s.RawPoints[i] = pt with { Radius = Math.Clamp(pt.Radius * ratio, 0.2, 60.0) };
                }
                SeewoStrokeAlgorithm.RebuildStrokeGeometry(s);
            }
            else
            {
                SeewoStrokeAlgorithm.RebuildShapeGeometry(s);
            }
        }

        RecomputeSelectionBounds();
        RenderCommittedLayer();
        RenderLassoOverlay();
        if (notifyState)
            StateChanged?.Invoke(this, EventArgs.Empty);
        return targets.Count;
    }

    public void NotifyLassoThicknessCommitted()
    {
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddStickerStroke(BitmapSource bmp, Rect logicalRect)
    {
        var stroke = new InkStrokeData
        {
            ShapeMode = ToolMode.StickerImage,
            ShapeStart = logicalRect.TopLeft,
            ShapeEnd = logicalRect.BottomRight,
            StickerImage = bmp,
            IsFinalized = true
        };
        SeewoStrokeAlgorithm.RebuildShapeGeometry(stroke);
        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.Add(stroke);
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public int ClearStickerStrokes()
    {
        int removed = CurrentPage.Strokes.Count(s => s.ShapeMode == ToolMode.StickerImage);
        if (removed == 0)
            return 0;

        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.RemoveAll(s => s.ShapeMode == ToolMode.StickerImage);
        ClearSelection();
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return removed;
    }
    public bool IsSingleCircleSelected => SingleSelectedShape?.ShapeMode == ToolMode.ShapeEllipse;
    public bool IsSingleAxesSelected => SingleSelectedShape?.ShapeMode == ToolMode.ShapeAxes;
    public bool IsSingleOriginTargetSelected => SingleSelectedShape?.ShapeMode is ToolMode.ShapeEllipse or ToolMode.ShapeAxes;
    public bool IsSelectedCircleCenterShown => SingleSelectedShape?.ShowCircleCenterO == true;

    private Func<InkStrokeData, InkStrokeData?>? _pendingFunctionMergeBuilder;
    private string _pendingFunctionMergeLabel = string.Empty;
    public bool IsPickingAxesOrigin => _pendingFunctionMergeBuilder != null;

    public static Point GetAxesOriginPoint(InkStrokeData stroke)
    {
        var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
        if (r.Width < 4 || r.Height < 4)
            r = stroke.Bounds;
        return new Point(
            r.Left + r.Width * Math.Clamp(stroke.AxesOriginRatioX, 0.0, 1.0),
            r.Top + r.Height * Math.Clamp(stroke.AxesOriginRatioY, 0.0, 1.0));
    }

    public void ToggleSelectedCircleCenterO()
    {
        if (SingleSelectedShape is not { ShapeMode: ToolMode.ShapeEllipse or ToolMode.ShapeAxes } shape)
            return;

        CurrentPage.SaveUndoSnapshot();
        shape.ShowCircleCenterO = !shape.ShowCircleCenterO;
        RenderCommittedLayer();
        RenderLassoOverlay();
        SelectionChanged?.Invoke(this, HasSelection);
        StateChanged?.Invoke(this, EventArgs.Empty);
        string name = shape.ShapeMode == ToolMode.ShapeAxes ? "原点 O" : "圆心 O";
        StatusToastRequested?.Invoke(this, shape.ShowCircleCenterO ? $"已添加{name}" : $"已隐藏{name}");
    }

    public void BeginPickAxesOriginForFunction(Func<InkStrokeData, InkStrokeData?> builder, string exprLabel)
    {
        ClearSelection();
        _pendingFunctionMergeBuilder = builder;
        _pendingFunctionMergeLabel = exprLabel;
        RenderPickAxesOriginOverlay();
        StatusToastRequested?.Invoke(this, $"请点击目标坐标系的原点 O，将 y = {exprLabel} 合并绘入（按 Esc 取消）");
    }

    public void CancelPickAxesOrigin(bool notify = true)
    {
        if (_pendingFunctionMergeBuilder == null)
            return;
        _pendingFunctionMergeBuilder = null;
        _pendingFunctionMergeLabel = string.Empty;
        ClearVisual(_overlayLayer);
        if (notify)
            StatusToastRequested?.Invoke(this, "已取消合并坐标系");
    }
    public bool IsSelectionExceedingScreen(double screenW, double screenH)
    {
        if (_selectedStrokes.Count == 0)
            return false;
        Rect r = ActiveLassoScreenBounds;
        if (r.IsEmpty)
            return false;
        return r.Left < 10 || r.Top < 10 || r.Right > screenW - 10 || r.Bottom > screenH - 96;
    }

    public void FitSelectedStrokesToScreen(double screenW, double screenH)
    {
        if (_selectedStrokes.Count == 0 || screenW < 120 || screenH < 120)
            return;

        Rect selBox = Rect.Empty;
        foreach (var s in _selectedStrokes)
        {
            if (!s.Bounds.IsEmpty)
                selBox.Union(s.Bounds);
        }
        if (selBox.IsEmpty || selBox.Width < 4 || selBox.Height < 4)
            return;

        double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        double safeLeft = (56.0 - CurrentPage.PanOffset.X) / z;
        double safeTop = (44.0 - CurrentPage.PanOffset.Y) / z;
        double safeRight = (screenW - 56.0 - CurrentPage.PanOffset.X) / z;
        double safeBottom = (screenH - 116.0 - CurrentPage.PanOffset.Y) / z;
        double safeW = Math.Max(80.0, safeRight - safeLeft);
        double safeH = Math.Max(80.0, safeBottom - safeTop);

        double scale = Math.Min(safeW / selBox.Width, safeH / selBox.Height);
        if (scale <= 0.01)
            return;

        Point srcCenter = new(selBox.Left + selBox.Width * 0.5, selBox.Top + selBox.Height * 0.5);
        Point dstCenter = new((safeLeft + safeRight) * 0.5, (safeTop + safeBottom) * 0.5);

        Matrix m = Matrix.Identity;
        m.Translate(-srcCenter.X, -srcCenter.Y);
        m.Scale(scale, scale);
        m.Translate(dstCenter.X, dstCenter.Y);

        CurrentPage.SaveUndoSnapshot();
        foreach (var s in _selectedStrokes)
            SeewoStrokeAlgorithm.TransformStroke(s, m);
        for (int i = 0; i < _committedLassoLoop.Count; i++)
            _committedLassoLoop[i] = m.Transform(_committedLassoLoop[i]);

        RecomputeSelectionBounds();
        _lastLassoRect = _selectionBounds;
        RenderCommittedLayer();
        RenderLassoOverlay();
        SelectionChanged?.Invoke(this, HasSelection);
        StateChanged?.Invoke(this, EventArgs.Empty);
        StatusToastRequested?.Invoke(this, "已自适应缩放并居中至屏幕内");
    }

    public Rect ActiveLassoScreenBounds
    {
        get
        {
            Rect logical = !_lastLassoRect.IsEmpty ? _lastLassoRect : _selectionBounds;
            if (logical.IsEmpty) return Rect.Empty;
            double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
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
    public GeometryToolsOverlay? GeometryTools { get; set; }

    private double _lastCommittedStrokeEndMs = -10000;
    private Point _lastCommittedStrokeEndPos;
    private readonly HashSet<int> _concurrentTouchStrokeIds = new();
    private readonly List<Point> _threePointCirclePts = new(3);
    private bool _isDraggingThreePointCircle;
    private Point _threePointDragStart;
    private Point _threePointDragCurrent;
    private Point? _axesClickOrigin;
    private double? _axesHalfRight;
    private double? _axesHalfLeft;
    private double? _axesHalfTop;
    private double? _axesHalfBottom;
    private int _axesClickCount;
    private bool _isDraggingAxesRay;
    private Point _axesDragStartPos;
    private Point _axesCurrentDragPos;
    private InkStrokeData? _pendingCuboidStroke;
    private bool _isDraggingCuboidDepth;
    private Point _cuboidDepthDragStart;

    public bool HasPendingThreePointCircle => _threePointCirclePts.Count > 0;
    public bool HasPendingAxesClicks => _axesClickOrigin.HasValue;
    public bool HasPendingCuboid => _pendingCuboidStroke != null;

    public void CancelThreePointCircle()
    {
        _isDraggingThreePointCircle = false;
        if (_threePointCirclePts.Count > 0)
        {
            _threePointCirclePts.Clear();
            ClearVisual(_overlayLayer);
        }
    }

    public void CancelAxesClicks()
    {
        _isDraggingAxesRay = false;
        if (_axesClickOrigin.HasValue)
        {
            _axesClickOrigin = null;
            _axesHalfRight = _axesHalfLeft = _axesHalfTop = _axesHalfBottom = null;
            _axesClickCount = 0;
            ClearVisual(_overlayLayer);
        }
    }

    public void CancelPendingCuboid()
    {
        _isDraggingCuboidDepth = false;
        if (_pendingCuboidStroke != null)
        {
            _pendingCuboidStroke = null;
            _activeStroke = null;
            ClearVisual(_activeLayer);
            ClearVisual(_overlayLayer);
        }
    }

    private ToolMode _toolMode = ToolMode.Pen;
    public ToolMode ToolMode
    {
        get => _toolMode;
        set
        {
            if (_toolMode != value)
            {
                _toolMode = value;
                if (value != ToolMode.Lasso)
                    SetLassoGpuCaching(false);
                if (value != ToolMode.ShapeThreePointCircle)
                    CancelThreePointCircle();
                if (value != ToolMode.ShapeAxes)
                    CancelAxesClicks();
                if (value != ToolMode.ShapeCuboid)
                    CancelPendingCuboid();
            }
        }
    }
    public PenStyle PenStyle { get; set; } = PenStyle.SeewoCalligraphy;
    public Color PenColor { get; set; } = Color.FromRgb(239, 68, 68);
    public double PenThickness { get; set; } = 6.5;

    private double GetEffectivePenThickness(double minThickness = 0.2)
    {
        double raw = Math.Max(minThickness, PenThickness);
        if (Settings.PenThicknessMode == PenThicknessMode.AbsoluteCanvas)
            return raw;
        return Math.Max(minThickness, raw / Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor));
    }

    public event EventHandler? StateChanged;
    public event EventHandler<bool>? PalmEraserStateChanged;
    public event EventHandler<string>? StatusToastRequested;
    public event EventHandler<bool>? LassoInteractionActiveChanged;
    public event EventHandler? CircleHoldLassoTriggered;

    public SeewoInkCanvas()
    {
        _laserHaloPlane.Children.Add(_laserTrailHaloLayer);
        _laserHaloPlane.Children.Add(_activeLaserBakedHalo);
        _laserHaloPlane.Children.Add(_activeLaserLiveHalo);
        _activeLaserBakedHalo.Effect = _activeLaserHaloBlurEffect;
        _activeLaserBakedHalo.CacheMode = new BitmapCache { RenderAtScale = 0.5 };
        _activeLaserLiveHalo.Effect = _activeLaserHaloBlurEffect;
        _activeLaserLiveHalo.CacheMode = new BitmapCache { RenderAtScale = 0.5 };

        _laserBodyPlane.Children.Add(_laserTrailBodyLayer);
        _laserBodyPlane.Children.Add(_activeLaserBakedBody);
        _laserBodyPlane.Children.Add(_activeLaserLiveBody);

        _laserCorePlane.Children.Add(_laserTrailCoreLayer);
        _laserCorePlane.Children.Add(_activeLaserBakedCore);
        _laserCorePlane.Children.Add(_activeLaserLiveCore);

        _visuals = new VisualCollection(this)
        {
            _committedLayer,
            _activeLayer,
            _laserHaloPlane,
            _laserBodyPlane,
            _laserCorePlane,
            _overlayLayer
        };

        _viewportTransform.Children.Add(_zoomTransform);
        _viewportTransform.Children.Add(_panTransform);

        _committedLayer.Transform = _viewportTransform;
        var activeTransformGroup = new TransformGroup();
        activeTransformGroup.Children.Add(_activeLassoGpuTransform);
        activeTransformGroup.Children.Add(_viewportTransform);
        _activeLayer.Transform = activeTransformGroup;
        _laserHaloPlane.Transform = _viewportTransform;
        _laserBodyPlane.Transform = _viewportTransform;
        _laserCorePlane.Transform = _viewportTransform;
        var overlayTransformGroup = new TransformGroup();
        overlayTransformGroup.Children.Add(_overlayDragTransform);
        overlayTransformGroup.Children.Add(_viewportTransform);
        _overlayLayer.Transform = overlayTransformGroup;

        Focusable = false;
        IsManipulationEnabled = false;
        Services.TouchNumericDrag.DisableSystemTouchInterference(this);

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _laserTimer.Tick += OnLaserTick;

        _holdShapeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _holdShapeTimer.Tick += OnHoldShapeTimerTick;
        _circleLassoAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _circleLassoAnimTimer.Tick += OnCircleLassoAnimTick;

        _zoomAnimationTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _zoomAnimationTimer.Tick += OnZoomAnimationTick;
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (ToolMode == ToolMode.Cursor && !IsWhiteboardMode && !IsPanAllowed && !IsScrollDocumentActive)
            return null!;
        return new PointHitTestResult(this, hitTestParameters.HitPoint);
    }

    public void SetPage(WhiteboardPage page)
    {
        _zoomAnimationTimer.Stop();
        _holdShapeTimer.Stop();
        GeometryTools?.ClearSnapFeedback();
        _activeStroke = null;
        _multiTouchStrokes.Clear();
        _activeTouchPoints.Clear();
        _touchDownTicks.Clear();
        _palmTrackers.Clear();
        _palmSuppressedTouches.Clear();
        _palmGroupTracker.Reset();
        _activeStylusId = null;
        _primaryTouchId = null;
        _touchHoldStrokeId = null;
        _touchEraserId = null;
        _isTwoFingerPanning = false;
        _twoFingerAbsorbedTouchId = null;
        _isCursorPanning = false;
        _cursorPanTouchId = null;
        _isLassoGpuDragActive = false;
        _isShapeVertexLayerSplit = false;
        _lassoDragTotalDelta = default;
        SetLassoGpuCaching(false);
        _isDrawing = false;
        _isLaserDotActive = false;
        _isErasing = false;
        _isPalmErasing = false;
        _isPalmGroupErasing = false;
        _isRightButtonErasing = false;
        _palmTouchId = null;
        ClearSelection();
        CurrentPage = page;
        ApplyPanTransform();
        RenderCommittedLayer();
        ClearVisual(_activeLayer);
        ClearActiveLaserVisuals();
        ClearVisual(_overlayLayer);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ResetPanOffset()
    {
        _zoomAnimationTimer.Stop();
        CurrentPage.PanOffset = new Vector(0, 0);
        CurrentPage.ZoomFactor = 1.0;
        ApplyPanTransform();
    }

    public void SetZoom(double newZoom, Point? anchorScreen = null)
    {
        _zoomAnimationTimer.Stop();
        ApplyZoomAndPan(newZoom, anchorScreen, default);
    }

    public void AnimateZoomTo(double newZoom, Point? anchorScreen = null, int durationMs = 190)
    {
        _zoomAnimationTimer.Stop();
        _zoomAnimationStart = Math.Clamp(CurrentPage.ZoomFactor, 0.40, EffectiveMaxZoom);
        _zoomAnimationTarget = Math.Clamp(newZoom, 0.40, EffectiveMaxZoom);
        _zoomAnimationAnchor = anchorScreen ?? new Point(
            (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth) * 0.5,
            (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight) * 0.5);
        _zoomAnimationStartPan = CurrentPage.PanOffset;
        Point logicalAtAnchor = new(
            (_zoomAnimationAnchor.X - _zoomAnimationStartPan.X) / Math.Max(0.40, _zoomAnimationStart),
            (_zoomAnimationAnchor.Y - _zoomAnimationStartPan.Y) / Math.Max(0.40, _zoomAnimationStart));
        _zoomAnimationTargetPan = new Vector(
            _zoomAnimationAnchor.X - logicalAtAnchor.X * _zoomAnimationTarget,
            _zoomAnimationAnchor.Y - logicalAtAnchor.Y * _zoomAnimationTarget);
        _zoomAnimationStartedAtMs = _clock.Elapsed.TotalMilliseconds;
        _zoomAnimationDurationMs = Math.Clamp(durationMs, 100, 500);

        if (Math.Abs(_zoomAnimationTarget - _zoomAnimationStart) < 0.0005)
            return;

        _zoomAnimationTimer.Start();
    }

    public void AnimateViewportReset(int durationMs = 190)
    {
        _zoomAnimationTimer.Stop();
        _zoomAnimationStart = Math.Clamp(CurrentPage.ZoomFactor, 0.40, EffectiveMaxZoom);
        _zoomAnimationTarget = 1.0;
        _zoomAnimationStartPan = CurrentPage.PanOffset;
        _zoomAnimationTargetPan = default;
        _zoomAnimationStartedAtMs = _clock.Elapsed.TotalMilliseconds;
        _zoomAnimationDurationMs = Math.Clamp(durationMs, 100, 500);

        if (Math.Abs(_zoomAnimationTarget - _zoomAnimationStart) < 0.0005 && _zoomAnimationStartPan.Length < 0.1)
            return;

        _zoomAnimationTimer.Start();
    }

    private int _zoomAnimationDurationMs = 190;

    private void OnZoomAnimationTick(object? sender, EventArgs e)
    {
        double progress = Math.Clamp(
            (_clock.Elapsed.TotalMilliseconds - _zoomAnimationStartedAtMs) / _zoomAnimationDurationMs,
            0.0,
            1.0);
        double eased = 1.0 - Math.Pow(1.0 - progress, 3.0);
        CurrentPage.ZoomFactor = _zoomAnimationStart + (_zoomAnimationTarget - _zoomAnimationStart) * eased;
        CurrentPage.PanOffset = _zoomAnimationStartPan + (_zoomAnimationTargetPan - _zoomAnimationStartPan) * eased;
        ApplyPanTransform();

        if (progress >= 1.0)
            _zoomAnimationTimer.Stop();
    }

    private double EffectiveMaxZoom => Math.Clamp(Settings.MaxZoomLimit, 3.5, MaxZoomFactor);

    private void ApplyZoomAndPan(double newZoom, Point? anchorScreen, Vector extraPanDelta, bool forceFreePan = true)
    {
        if (_zoomAnimationTimer.IsEnabled)
            _zoomAnimationTimer.Stop();

        double maxZ = EffectiveMaxZoom;
        double oldZoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, maxZ);
        double clamped = Math.Clamp(newZoom, 0.40, maxZ);
        bool zoomChanged = Math.Abs(clamped - oldZoom) >= 0.0005;

        if (zoomChanged)
        {
            Point anchor = anchorScreen ?? new Point(
                (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth) * 0.5,
                (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight) * 0.5);

            Point logicalAtAnchor = new(
                (anchor.X - CurrentPage.PanOffset.X) / oldZoom,
                (anchor.Y - CurrentPage.PanOffset.Y) / oldZoom);

            CurrentPage.ZoomFactor = clamped;
            CurrentPage.PanOffset = new Vector(
                anchor.X - logicalAtAnchor.X * clamped,
                anchor.Y - logicalAtAnchor.Y * clamped);
        }

        if (extraPanDelta.LengthSquared > 1e-4)
        {
            if (IsScrollDocumentActive && CurrentPage.ZoomFactor <= 1.02)
            {
                double newY = Math.Min(0, CurrentPage.PanOffset.Y + extraPanDelta.Y);
                CurrentPage.PanOffset = new Vector(0, newY);
            }
            else if (!forceFreePan && !IsPanAllowed && Settings.WhiteboardPanMode == WhiteboardPanMode.ScrollDownOnly)
            {
                double newY = Math.Min(0, CurrentPage.PanOffset.Y + extraPanDelta.Y);
                CurrentPage.PanOffset = new Vector(0, newY);
            }
            else if (forceFreePan || IsPanAllowed || IsScrollDocumentActive || Settings.WhiteboardPanMode == WhiteboardPanMode.TwoFingerPan)
            {
                CurrentPage.PanOffset += extraPanDelta;
            }
        }

        if (zoomChanged || extraPanDelta.LengthSquared > 1e-4)
            ApplyPanTransform();
    }

    private void ApplyPanTransform()
    {
        double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, EffectiveMaxZoom);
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
        double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        return new Point((screenPos.X - CurrentPage.PanOffset.X) / z, (screenPos.Y - CurrentPage.PanOffset.Y) / z);
    }

    private Point SnapAndToLogical(Point screenPos, bool isStartOfStroke)
    {
        if (GeometryTools != null && ToolMode == ToolMode.Pen)
            screenPos = GeometryTools.ApplyMagneticSnap(screenPos, isStartOfStroke);
        return ToLogical(screenPos);
    }

    public void Undo()
    {
        if (CurrentPage.Undo())
        {
            ClearSelection();
            RenderCommittedLayer();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Redo()
    {
        if (CurrentPage.Redo())
        {
            ClearSelection();
            RenderCommittedLayer();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ClearCurrentPage()
    {
        StopInkReplay();
        ClearSelection();
        CurrentPage.ClearWithUndo();
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 仿 Ink Canvas Ultra 墨迹回放：按书写顺序逐笔动画重现当前页全部板书，支持速度调节与随时中断恢复
    /// </summary>
    public bool StartInkReplay()
    {
        if (_isReplayingInk)
        {
            StopInkReplay();
            return false;
        }

        if (CurrentPage.Strokes.Count == 0)
            return false;

        ClearSelection();
        _replayStrokes = CurrentPage.Strokes.ToList();
        _replayStrokeIndex = 0;
        _replayStrokeProgress = 0;
        _isReplayingInk = true;

        _replayTimer ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _replayTimer.Tick -= ReplayTimer_Tick;
        _replayTimer.Tick += ReplayTimer_Tick;
        _replayTimer.Start();

        RenderReplayFrame();
        ReplayStateChanged?.Invoke(this, true);
        return true;
    }

    public void StopInkReplay()
    {
        if (!_isReplayingInk)
            return;

        _replayTimer?.Stop();
        _isReplayingInk = false;
        _replayStrokes = null;
        RenderCommittedLayer();
        ReplayStateChanged?.Invoke(this, false);
    }

    private void ReplayTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isReplayingInk || _replayStrokes == null || _replayStrokeIndex >= _replayStrokes.Count)
        {
            StopInkReplay();
            return;
        }

        var current = _replayStrokes[_replayStrokeIndex];
        double speed = Math.Clamp(Settings.InkReplaySpeed, 0.5, 4.0);
        double baseDurationFrames = current.IsShape
            ? 14.0
            : Math.Clamp(current.RawPoints.Count * 0.45, 10.0, 42.0);
        _replayStrokeProgress += speed / baseDurationFrames;

        if (_replayStrokeProgress >= 1.0)
        {
            _replayStrokeIndex++;
            _replayStrokeProgress = 0;
            if (_replayStrokeIndex >= _replayStrokes.Count)
            {
                StopInkReplay();
                return;
            }
        }

        RenderReplayFrame();
    }

    private void RenderReplayFrame()
    {
        if (_replayStrokes == null) return;
        using var dc = _committedLayer.RenderOpen();
        for (int i = 0; i < _replayStrokeIndex && i < _replayStrokes.Count; i++)
            DrawStroke(dc, _replayStrokes[i], 1.0);

        if (_replayStrokeIndex < _replayStrokes.Count)
        {
            var cur = _replayStrokes[_replayStrokeIndex];
            if (!cur.IsShape && cur.RawPoints.Count >= 3)
            {
                int take = Math.Clamp((int)Math.Ceiling(cur.RawPoints.Count * Math.Clamp(_replayStrokeProgress, 0.05, 1.0)), 2, cur.RawPoints.Count);
                var partial = new InkStrokeData
                {
                    Color = cur.Color,
                    BaseThickness = cur.BaseThickness,
                    PenStyle = cur.PenStyle,
                    CurveConfig = cur.CurveConfig.Clone(),
                    EndDwellMs = take >= cur.RawPoints.Count ? cur.EndDwellMs : 0,
                    EnableDwellTaperShorten = cur.EnableDwellTaperShorten,
                    DwellTaperSensitivity = cur.DwellTaperSensitivity,
                    IsFinalized = take >= cur.RawPoints.Count
                };
                for (int k = 0; k < take; k++)
                    partial.RawPoints.Add(cur.RawPoints[k]);
                SeewoStrokeAlgorithm.RebuildStrokeGeometry(partial, applyTailTaper: true);
                DrawStroke(dc, partial, 1.0);
            }
            else
            {
                DrawStroke(dc, cur, Math.Clamp(_replayStrokeProgress, 0.15, 1.0));
            }
        }
    }

    private void SetLassoGpuCaching(bool enabled, bool cacheActiveLayer = true)
    {
        if (enabled)
        {
            if (cacheActiveLayer && _activeLayer.CacheMode is not BitmapCache)
            {
                _activeLayer.CacheMode = new BitmapCache
                {
                    RenderAtScale = Math.Clamp(CurrentPage.ZoomFactor, 1.0, 2.0),
                    EnableClearType = false
                };
            }
            if (_committedLayer.CacheMode is not BitmapCache)
            {
                _committedLayer.CacheMode = new BitmapCache
                {
                    RenderAtScale = 1.0,
                    EnableClearType = false
                };
            }
            if (!_isLassoInteractionActive)
            {
                _isLassoInteractionActive = true;
                LassoInteractionActiveChanged?.Invoke(this, true);
            }
        }
        else
        {
            _activeLayer.CacheMode = null;
            _committedLayer.CacheMode = null;
            _overlayDragTransform.Matrix = Matrix.Identity;
            if (_isLassoInteractionActive)
            {
                _isLassoInteractionActive = false;
                LassoInteractionActiveChanged?.Invoke(this, false);
            }
        }
    }

    public void ClearSelection()
    {
        if (_isCircleLassoMorphing)
        {
            _circleLassoAnimTimer.Stop();
            _isCircleLassoMorphing = false;
            _circleLassoSourceGeo = null;
            _circleLassoTargetPoly = null;
        }
        if (_selectedStrokes.Count == 0 && _lassoLoop.Count == 0 && _committedLassoLoop.Count == 0 && _lastLassoRect.IsEmpty && _rectLassoCurrent.IsEmpty)
            return;

        _selectedStrokes.Clear();
        _selectedStrokeSet.Clear();
        _lassoLoop.Clear();
        _committedLassoLoop.Clear();
        _selectionBounds = Rect.Empty;
        _rectLassoCurrent = Rect.Empty;
        _lastLassoRect = Rect.Empty;
        _isLassoSelecting = false;
        _isDraggingSelection = false;
        _isLassoBubbleVisible = false;
        _isLassoEditBoxActive = false;
        _lassoTapCandidate = false;
        bool wasTransformingLasso = _activeLassoHandle != LassoHandle.None || _isLassoGpuDragActive || _isShapeVertexLayerSplit;
        _activeLassoHandle = LassoHandle.None;
        _isLassoGpuDragActive = false;
        _isShapeVertexLayerSplit = false;
        _lassoDragTotalDelta = default;
        _activeShapeControlIndex = -1;
        _lassoTransformInitialBounds = Rect.Empty;
        _lassoTransformCurrentMatrix = Matrix.Identity;
        _activeLassoGpuTransform.Matrix = Matrix.Identity;
        SetLassoGpuCaching(false);
        if (wasTransformingLasso)
        {
            ClearVisual(_activeLayer);
            RenderCommittedLayer();
        }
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
        double logicalW = union.Width + pad * 2;
        double logicalH = union.Height + pad * 2;
        // 高清：3 倍超采样（最长边上限 6000px），DPI 同步放大保持显示尺寸不变
        double scale = Math.Min(3.0, 6000.0 / Math.Max(logicalW, logicalH));
        scale = Math.Max(1.0, scale);
        int pixelW = Math.Max(16, (int)Math.Ceiling(logicalW * scale));
        int pixelH = Math.Max(16, (int)Math.Ceiling(logicalH * scale));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-union.X + pad, -union.Y + pad));
            foreach (var stroke in _selectedStrokes)
                DrawStroke(dc, stroke, 1.0);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(pixelW, pixelH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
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
        _selectedStrokeSet.Clear();
        _selectedStrokes.AddRange(copies);
        foreach (var c in copies)
            _selectedStrokeSet.Add(c);
        for (int i = 0; i < _committedLassoLoop.Count; i++)
            _committedLassoLoop[i] += new Vector(24, 24);
        if (!_lastLassoRect.IsEmpty)
            _lastLassoRect.Offset(24, 24);
        RecomputeSelectionBounds();
        RenderCommittedLayer();
        RenderLassoOverlay();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public List<InkStrokeData> CloneSelectedStrokes()
    {
        var copies = new List<InkStrokeData>(_selectedStrokes.Count);
        foreach (var s in _selectedStrokes)
            copies.Add(SeewoStrokeAlgorithm.CloneStroke(s));
        return copies;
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

    public void SetCompassPreviewArc(Point centerScreen, double radiusScreen, double startDeg, double sweepDeg)
    {
        _activeStroke = BuildCompassArcStroke(centerScreen, radiusScreen, startDeg, sweepDeg, commit: false);
        RenderActiveLayer();
    }

    public void CommitCompassArc(Point centerScreen, double radiusScreen, double startDeg, double sweepDeg)
    {
        _activeStroke = null;
        var stroke = BuildCompassArcStroke(centerScreen, radiusScreen, startDeg, sweepDeg, commit: true);
        if (stroke == null)
        {
            RenderActiveLayer();
            return;
        }

        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.Add(stroke);
        RenderCommittedLayer();
        RenderActiveLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private InkStrokeData? BuildCompassArcStroke(Point centerScreen, double radiusScreen, double startDeg, double sweepDeg, bool commit)
    {
        double absSweep = Math.Abs(sweepDeg);
        if (absSweep < (commit ? 4.0 : 1.5) || radiusScreen < 8.0)
            return null;

        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        Point centerLogical = ToLogical(centerScreen);
        double radiusLogical = radiusScreen / zoom;
        bool isHighlighter = PenStyle == PenStyle.Highlighter;
        byte alpha = isHighlighter
            ? (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 55, 220)
            : (byte)107;

        var stroke = new InkStrokeData
        {
            Color = PenColor,
            HighlighterAlpha = alpha,
            PenStyle = isHighlighter ? PenStyle.Highlighter : PenStyle.Ballpoint,
            BaseThickness = GetEffectivePenThickness(2.0),
            CurveConfig = Settings.Brush.Clone(),
            IsFinalized = commit
        };

        if (commit && absSweep >= 352.0)
        {
            stroke.ShapeMode = ToolMode.ShapeEllipse;
            stroke.IsRecognizedPerfectCircle = true;
            stroke.ShowCircleCenterO = true;
            stroke.ShapeStart = new Point(centerLogical.X - radiusLogical, centerLogical.Y - radiusLogical);
            stroke.ShapeEnd = new Point(centerLogical.X + radiusLogical, centerLogical.Y + radiusLogical);
            SeewoStrokeAlgorithm.RebuildShapeGeometry(stroke);
            return stroke;
        }

        double clampedSweep = Math.Clamp(sweepDeg, -360.0, 360.0);
        int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(clampedSweep) / 4.0), 6, 96);
        var pts = new List<Point>(steps + 1);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i <= steps; i++)
        {
            double ang = (startDeg + clampedSweep * i / steps) * Math.PI / 180.0;
            var p = new Point(
                centerLogical.X + Math.Cos(ang) * radiusLogical,
                centerLogical.Y + Math.Sin(ang) * radiusLogical);
            pts.Add(p);
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        var threePts = new List<Point>(3) { pts[0], pts[pts.Count / 2], pts[^1] };
        stroke.ShapeMode = ToolMode.RecognizedArc;
        stroke.CustomPathPoints = pts;
        stroke.IsCustomPathClosed = false;
        stroke.IsRecognizedByHold = true;
        stroke.RecognizedCenter = threePts[1];
        stroke.RecognizedDragOrigin = pts[^1];
        stroke.RecognizedBasePoints = threePts;
        stroke.ShapeStart = new Point(minX, minY);
        stroke.ShapeEnd = new Point(maxX, maxY);
        SeewoStrokeAlgorithm.RebuildShapeGeometry(stroke);
        return stroke;
    }

    #region Draw & Hold Shape Recognition

    private void ResetHoldTimer(Point pos)
    {
        bool autoShapeMode = ToolMode == ToolMode.AutoShape;
        bool normalHoldEnabled = Settings.ShapeRecognition.Enabled &&
            (Settings.ShapeRecognition.RecognizeLine || Settings.ShapeRecognition.RecognizeShapes);

        InkStrokeData? target = _activeStroke;
        if (target == null && _touchHoldStrokeId.HasValue && _multiTouchStrokes.Count == 1)
            _multiTouchStrokes.TryGetValue(_touchHoldStrokeId.Value, out target);

        bool circleLassoAllowed = ToolMode == ToolMode.Pen &&
            Settings.EnableCircleHoldLasso &&
            target != null &&
            !target.IsShape &&
            target.PenStyle is PenStyle.SeewoCalligraphy or PenStyle.Ballpoint;

        if ((!normalHoldEnabled && !autoShapeMode && !circleLassoAllowed) || target == null || target.IsShape ||
            target.PenStyle == PenStyle.Highlighter || target.PenStyle == PenStyle.Tape ||
            (target.PenStyle == PenStyle.Laser && !Settings.EnableLaserHoldShapeRecognition))
        {
            _holdShapeTimer.Stop();
            return;
        }

        if (!_holdShapeTimer.IsEnabled || Distance(_lastMovePosForHold, pos) > 4.5)
        {
            _lastMovePosForHold = pos;
            _holdShapeTimer.Stop();
            int delay = Math.Clamp(Settings.ShapeRecognition.HoldDelayMs, 150, 1500);
            _holdShapeTimer.Interval = TimeSpan.FromMilliseconds(delay);
            _holdShapeTimer.Start();
        }
    }

    private void OnHoldShapeTimerTick(object? sender, EventArgs e)
    {
        _holdShapeTimer.Stop();

        InkStrokeData? target = _isDrawing ? _activeStroke : null;
        bool isTouchTarget = false;
        if (target == null && _touchHoldStrokeId.HasValue && _multiTouchStrokes.Count == 1 &&
            _multiTouchStrokes.TryGetValue(_touchHoldStrokeId.Value, out var touchStroke))
        {
            target = touchStroke;
            isTouchTarget = true;
        }

        if (target == null || target.IsShape ||
            (target.PenStyle == PenStyle.Laser && !Settings.EnableLaserHoldShapeRecognition))
            return;

        // 画笔模式下画圈松手后，再次长按该圆圈笔迹转为套索（空圈忽略，不影响正常写字/图形识别）
        if (Settings.EnableCircleHoldLasso && ToolMode == ToolMode.Pen &&
            target.PenStyle is PenStyle.SeewoCalligraphy or PenStyle.Ballpoint &&
            TryConvertExistingCircleAtPressToLasso(target, isTouchTarget))
            return;

        bool shapeRecogEnabled = ToolMode == ToolMode.AutoShape ||
            (Settings.ShapeRecognition.Enabled && (Settings.ShapeRecognition.RecognizeLine || Settings.ShapeRecognition.RecognizeShapes));
        if (!shapeRecogEnabled)
            return;

        var cfg = ToolMode == ToolMode.AutoShape
            ? new ShapeRecognitionConfig
            {
                Enabled = true,
                RecognizeLine = true,
                RecognizeShapes = true,
                HoldDelayMs = Settings.ShapeRecognition.HoldDelayMs,
                SnapAxis = Settings.ShapeRecognition.SnapAxis,
                Sensitivity = Math.Max(Settings.ShapeRecognition.Sensitivity, 1.15),
                RegularPolygonSensitivity = Settings.ShapeRecognition.RegularPolygonSensitivity
            }
            : Settings.ShapeRecognition;

        if (SeewoStrokeAlgorithm.TryRecognizeShape(target, cfg, out string recognizedLabel))
        {
            if (target.ShapeMode is ToolMode.ShapeLine or ToolMode.ShapeDashedLine or ToolMode.ShapeArrow or ToolMode.ShapeDoubleArrow)
            {
                bool allowSnap = Settings.EnableEndpointSnap || Settings.EnablePenEndpointSnap;
                target.ShapeStart = SnapToAnyEndpoint(target.ShapeStart, target, allowSnap, out _);
                target.ShapeEnd = SnapToAnyEndpoint(target.ShapeEnd, target, allowSnap, out _);
                SeewoStrokeAlgorithm.RebuildShapeGeometry(target);
            }
            if (!isTouchTarget && target.PenStyle == PenStyle.Laser)
                ClearActiveLaserVisuals();
            RenderActiveLayer();
            StatusToastRequested?.Invoke(this, $"已自动识别：{recognizedLabel}");
        }
    }

    private bool TryConvertExistingCircleAtPressToLasso(InkStrokeData pressStroke, bool isTouchTarget)
    {
        if (pressStroke.RawPoints.Count == 0 || CurrentPage.Strokes.Count < 2)
            return false;

        Point pressPos = pressStroke.RawPoints[0].Position;
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        double maxPressDrift = 12.0 / zoom;
        for (int i = 1; i < pressStroke.RawPoints.Count; i++)
        {
            if (Distance(pressPos, pressStroke.RawPoints[i].Position) > maxPressDrift)
                return false;
        }

        // 从最新到最旧查找长按点命中的已落笔圆圈/椭圆
        for (int i = CurrentPage.Strokes.Count - 1; i >= 0; i--)
        {
            var cand = CurrentPage.Strokes[i];
            if (cand.ShapeMode == ToolMode.StickerImage || cand.Bounds.IsEmpty)
                continue;

            double hitRadius = Math.Max(14.0 / zoom, cand.BaseThickness * 2.0);
            Rect hitBox = cand.Bounds;
            if (hitBox.IsEmpty)
                continue;
            hitBox.Inflate(hitRadius, hitRadius);
            if (!hitBox.Contains(pressPos))
                continue;

            Rect loopBounds = Rect.Empty;
            List<Point>? simplified = null;

            if (!cand.IsShape && cand.RawPoints.Count >= 10)
            {
                if (!SeewoStrokeAlgorithm.HitTestStrokeSegment(cand, pressPos, pressPos, hitRadius))
                    continue;

                double perimeter = 0.0;
                var rawPositions = new List<Point>(cand.RawPoints.Count);
                for (int k = 0; k < cand.RawPoints.Count; k++)
                {
                    Point p = cand.RawPoints[k].Position;
                    rawPositions.Add(p);
                    loopBounds.Union(p);
                    if (k > 0)
                        perimeter += Distance(rawPositions[k - 1], p);
                }

                if (loopBounds.Width < 20.0 || loopBounds.Height < 20.0)
                    continue;
                double maxDim = Math.Max(loopBounds.Width, loopBounds.Height);
                double endGap = Distance(rawPositions[0], rawPositions[^1]);
                if (endGap > Math.Max(36.0, maxDim * 0.42))
                    continue;
                if (perimeter < (loopBounds.Width + loopBounds.Height) * 1.45)
                    continue;

                simplified = SeewoStrokeAlgorithm.SimplifyRdp(rawPositions, 3.0);
                if (simplified.Count < 3)
                    simplified = rawPositions;
            }
            else if (cand.ShapeMode == ToolMode.ShapeEllipse)
            {
                if (!SeewoStrokeAlgorithm.HitTestStrokeSegment(cand, pressPos, pressPos, hitRadius))
                    continue;

                Rect er = new(cand.ShapeStart, cand.ShapeEnd);
                if (er.Width < 20.0 || er.Height < 20.0)
                    continue;

                loopBounds = er;
                double cx = er.Left + er.Width * 0.5;
                double cy = er.Top + er.Height * 0.5;
                double rx = er.Width * 0.5;
                double ry = er.Height * 0.5;
                const int segs = 32;
                simplified = new List<Point>(segs);
                for (int k = 0; k < segs; k++)
                {
                    double a = (2.0 * Math.PI * k) / segs;
                    simplified.Add(new Point(cx + Math.Cos(a) * rx, cy + Math.Sin(a) * ry));
                }
            }
            else
            {
                continue;
            }

            var polyGeo = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using (var ctx = polyGeo.Open())
            {
                ctx.BeginFigure(simplified[0], isFilled: true, isClosed: true);
                for (int k = 1; k < simplified.Count; k++)
                    ctx.LineTo(simplified[k], isStroked: false, isSmoothJoin: false);
            }
            polyGeo.Freeze();

            Rect tolerantBounds = loopBounds;
            if (!tolerantBounds.IsEmpty)
                tolerantBounds.Inflate(2.0, 2.0);
            var hits = new List<InkStrokeData>();
            foreach (var s in CurrentPage.Strokes)
            {
                if (ReferenceEquals(s, cand))
                    continue;
                if (IsStrokeTouchedByPolygonFast(s, simplified, polyGeo, loopBounds, tolerantBounds))
                    hits.Add(s);
            }

            if (hits.Count == 0)
                continue;

            // 1. 撤销当前长按产生的临时墨点
            if (isTouchTarget && _touchHoldStrokeId.HasValue)
            {
                _multiTouchStrokes.Remove(_touchHoldStrokeId.Value);
                _touchHoldStrokeId = null;
            }
            else
            {
                _activeStroke = null;
                _isDrawing = false;
            }
            RenderActiveLayer();

            // 2. 移除已落笔的原圈（保留撤销快照）
            Geometry? srcGeo = cand.CachedGeometry;
            Color srcColor = cand.Color;
            CurrentPage.SaveUndoSnapshot();
            CurrentPage.Strokes.RemoveAt(i);
            RenderCommittedLayer();
            StateChanged?.Invoke(this, EventArgs.Empty);

            // 3. 切换为套索选中态
            _selectedStrokes.Clear();
            _selectedStrokeSet.Clear();
            _lassoLoop.Clear();
            _committedLassoLoop.Clear();
            _lastLassoRect = loopBounds;
            _committedLassoLoop.AddRange(simplified);
            foreach (var s in hits)
            {
                _selectedStrokes.Add(s);
                _selectedStrokeSet.Add(s);
            }
            RecomputeSelectionBounds();
            _isLassoBubbleVisible = false;

            // 4. 播放 260ms 原圈溶散 -> 涟漪扩散 -> 套索虚线浮现动画
            _isCircleLassoMorphing = true;
            _circleLassoAnimStartMs = _clock.Elapsed.TotalMilliseconds;
            _circleLassoSourceGeo = srcGeo;
            _circleLassoSourceColor = srcColor;
            _circleLassoCenter = new Point(loopBounds.Left + loopBounds.Width * 0.5, loopBounds.Top + loopBounds.Height * 0.5);
            _circleLassoTargetPoly = new List<Point>(simplified);
            _circleLassoAnimTimer.Start();
            OnCircleLassoAnimTick(null, EventArgs.Empty);

            SelectionChanged?.Invoke(this, HasSelection);
            CircleHoldLassoTriggered?.Invoke(this, EventArgs.Empty);
            StatusToastRequested?.Invoke(this, $"长按圈转套索：已套中 {_selectedStrokes.Count} 项（拖动移动 · 轻点打开菜单）");
            return true;
        }

        return false;
    }

    private void OnCircleLassoAnimTick(object? sender, EventArgs e)
    {
        if (!_isCircleLassoMorphing || _circleLassoTargetPoly == null || _circleLassoTargetPoly.Count < 3)
        {
            _circleLassoAnimTimer.Stop();
            _isCircleLassoMorphing = false;
            _circleLassoSourceGeo = null;
            _circleLassoTargetPoly = null;
            RenderLassoOverlay();
            return;
        }

        double t = Math.Clamp((_clock.Elapsed.TotalMilliseconds - _circleLassoAnimStartMs) / 260.0, 0.0, 1.0);
        if (t >= 1.0)
        {
            _circleLassoAnimTimer.Stop();
            _isCircleLassoMorphing = false;
            _circleLassoSourceGeo = null;
            _circleLassoTargetPoly = null;
            RenderLassoOverlay();
            return;
        }

        double ease = 1.0 - Math.Pow(1.0 - t, 3.0);
        double pulse = 1.0 + 0.032 * Math.Sin(t * Math.PI);
        double invZoom = 1.0 / Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);

        var polyGeo = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = polyGeo.Open())
        {
            ctx.BeginFigure(_circleLassoTargetPoly[0], isFilled: true, isClosed: true);
            for (int i = 1; i < _circleLassoTargetPoly.Count; i++)
                ctx.LineTo(_circleLassoTargetPoly[i], isStroked: true, isSmoothJoin: true);
        }
        polyGeo.Freeze();

        using var dc = _overlayLayer.RenderOpen();
        dc.PushTransform(new ScaleTransform(pulse, pulse, _circleLassoCenter.X, _circleLassoCenter.Y));

        // 1. 原墨圈淡出溶散
        if (_circleLassoSourceGeo != null)
        {
            byte inkAlpha = (byte)Math.Clamp((1.0 - ease) * 255.0, 0, 255);
            if (inkAlpha > 2)
            {
                var inkBrush = new SolidColorBrush(Color.FromArgb(inkAlpha, _circleLassoSourceColor.R, _circleLassoSourceColor.G, _circleLassoSourceColor.B));
                dc.DrawGeometry(inkBrush, null, _circleLassoSourceGeo);
            }
        }

        // 2. 向外扩散的柔和光环涟漪
        Color accent = _lassoAccentBrush.Color;
        byte rippleAlpha = (byte)Math.Clamp(115.0 * Math.Sin(t * Math.PI), 0, 140);
        if (rippleAlpha > 2)
        {
            double rippleScale = 1.0 + 0.055 * ease;
            var ripplePen = new Pen(new SolidColorBrush(Color.FromArgb(rippleAlpha, accent.R, accent.G, accent.B)), 2.2 * invZoom);
            dc.PushTransform(new ScaleTransform(rippleScale, rippleScale, _circleLassoCenter.X, _circleLassoCenter.Y));
            dc.DrawGeometry(null, ripplePen, polyGeo);
            dc.Pop();
        }

        // 3. 浮现并流动收敛的套索虚线区域
        byte baseFillA = _lassoSelectFillBrush is SolidColorBrush sfb ? sfb.Color.A : (byte)42;
        byte fillAlpha = (byte)Math.Clamp(baseFillA * ease, 0, 255);
        byte strokeAlpha = (byte)Math.Clamp(255.0 * ease, 0, 255);
        var morphFill = new SolidColorBrush(Color.FromArgb(fillAlpha, accent.R, accent.G, accent.B));
        var morphPen = new Pen(new SolidColorBrush(Color.FromArgb(strokeAlpha, accent.R, accent.G, accent.B)), 1.7 * invZoom)
        {
            DashStyle = new DashStyle(new[] { 6.0, 4.0 }, (1.0 - ease) * 14.0)
        };
        dc.DrawGeometry(morphFill, morphPen, polyGeo);

        dc.Pop();
    }

    #endregion

    #region Touch (Palm Eraser + Multi-User Writing + Whiteboard Two-Finger Pan/Scroll)

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);

        var tp = e.GetTouchPoint(this);
        Point screenPos = tp.Position;
        Point logicalPos = ToLogical(screenPos);
        int id = e.TouchDevice.Id;
        long nowMs = Environment.TickCount64;

        _activeTouchPoints[id] = screenPos;
        _touchDownTicks[id] = nowMs;

        if (ToolMode == ToolMode.Cursor)
        {
            if (!(IsWhiteboardMode || IsPanAllowed || IsScrollDocumentActive))
                return;

            if (_activeTouchPoints.Count >= 2 &&
                (IsPanAllowed || IsScrollDocumentActive || Settings.WhiteboardPanMode != WhiteboardPanMode.Disabled))
            {
                var pts = _activeTouchPoints.Values.Take(2).ToList();
                _isTwoFingerPanning = true;
                _cursorPanTouchId = null;
                _lastTwoFingerMid = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
                _lastTwoFingerDist = Math.Max(8.0, Distance(pts[0], pts[1]));
                e.TouchDevice.Capture(this);
                e.Handled = true;
                return;
            }

            if (Settings.EnableCursorModeSingleFingerPan && _cursorPanTouchId == null)
            {
                _cursorPanTouchId = id;
                _lastCursorPanPos = screenPos;
                e.TouchDevice.Capture(this);
                e.Handled = true;
            }
            return;
        }

        if (_isPalmErasing)
        {
            _palmSuppressedTouches.Add(id);
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }

        if (!_palmTrackers.TryGetValue(id, out var palmTracker))
        {
            palmTracker = new PalmEraserContactTracker();
            _palmTrackers[id] = palmTracker;
        }

        if (Settings.EnablePalmEraser && ToolMode is ToolMode.Pen or ToolMode.AutoShape &&
            palmTracker.Update(tp.Bounds.Width, tp.Bounds.Height, GetPalmThresholdPx(), GetPalmSizeFactor(),
                ellipse: true, out double palmW, out double palmH))
        {
            CancelTouchDraftForPalm(id);
            _palmSuppressedTouches.Add(id);
            StartPalmErase(logicalPos, ComputePalmRadiusFromSize(palmW, palmH), id);
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }

        if (Settings.EnablePalmEraser && Settings.EnablePalmGroupDetection && ToolMode == ToolMode.Pen && !_isTwoFingerPanning)
        {
            _palmGroupTracker.Down(id, screenPos.X, screenPos.Y, nowMs);
            _palmGroupTracker.Evaluate(nowMs);
            if (_palmGroupTracker.HasAnyPalm && _palmGroupTracker.TryGetCenter(out double px, out double py))
            {
                ActivateGroupPalmEraser(new Point(px, py));
                e.TouchDevice.Capture(this);
                e.Handled = true;
                return;
            }
        }

        // 橡皮擦模式下直接按触控接触面积动态调整橡皮大小（面积越大橡皮越大）
        if (ToolMode == ToolMode.Eraser && !_isTwoFingerPanning)
        {
            if (_touchEraserId == null)
            {
                _isErasing = true;
                _touchEraserId = id;
                _eraserDidRemoveAny = false;
                double zEra = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
                _activeEraserRadius = CalculateAreaDrivenRadius(tp.Bounds.Width, tp.Bounds.Height, Settings.EraserRadius / zEra, 185.0);
                _lastEraserPos = logicalPos;
                RenderEraserCursor(logicalPos, true, isPalm: false);
                TryEraseSegment(logicalPos, logicalPos, _activeEraserRadius);
            }
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }

        // 白板 / 投屏 / PDF 模式双指缩放 + 拖动判定（两指靠近 ≤ 240px 且满足设置条件时判定为双指缩放/拖动；两指较远则各自独立书写）
        bool inActiveLassoTransform = ToolMode == ToolMode.Lasso &&
            (_isLassoGpuDragActive || _isDraggingSelection || _activeLassoHandle != LassoHandle.None || _activeShapeControlIndex >= 0);
        if (!inActiveLassoTransform &&
            (IsWhiteboardMode || IsPanAllowed || IsScrollDocumentActive) &&
            (IsPanAllowed || IsScrollDocumentActive || Settings.WhiteboardPanMode != WhiteboardPanMode.Disabled) &&
            _activeTouchPoints.Count == 2)
        {
            var pts = _activeTouchPoints.Values.ToList();
            double dist = Distance(pts[0], pts[1]);
            bool allowCloseGesture = !Settings.EnableMultiUserInk || (Settings.PreferCloseTwoFingerPanZoom && CanPromoteToTwoFingerPan(nowMs));
            if (dist <= CloseTwoFingerThresholdPx && allowCloseGesture)
            {
                _isTwoFingerPanning = true;
                _twoFingerAbsorbedTouchId = null;
                _lastTwoFingerMid = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
                _lastTwoFingerDist = Math.Max(8.0, dist);
                _holdShapeTimer.Stop();
                _touchHoldStrokeId = null;
                _primaryTouchId = null;
                _multiTouchStrokes.Clear();
                _isDrawing = false;
                _activeStroke = null;
                RenderActiveLayer();
                e.TouchDevice.Capture(this);
                e.Handled = true;
                return;
            }
        }

        if (_twoFingerAbsorbedTouchId == id)
        {
            e.Handled = true;
            return;
        }

        // 多人同时书写（每个触控 ID 独立维护 InkStrokeData，彻底消除多指横跳）
        if (Settings.EnableMultiUserInk && ToolMode == ToolMode.Pen && PenStyle != PenStyle.Laser && !_isTwoFingerPanning)
        {
            Point startScreen = GeometryTools != null ? GeometryTools.ApplyMagneticSnap(screenPos, true) : screenPos;
            Point startPos = ToLogical(startScreen);
            if (Settings.EnablePenEndpointSnap && PenStyle != PenStyle.Highlighter && PenStyle != PenStyle.Tape)
                startPos = SnapToAnyEndpoint(startPos, null, true, out _);

            var stroke = new InkStrokeData
            {
                Color = PenColor,
                BaseThickness = GetEffectivePenThickness(),
                PenStyle = PenStyle,
                ShapeMode = ToolMode.Pen,
                HighlighterAlpha = (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 40, 225),
                CurveConfig = Settings.Brush.Clone(),
                EnableDwellTaperShorten = Settings.EnableDwellTaperShorten,
                DwellTaperSensitivity = Settings.DwellTaperSensitivity
            };
            SeewoStrokeAlgorithm.TryAppendPoint(stroke, startPos, _clock.Elapsed.TotalMilliseconds, 0.5);
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(stroke, applyTailTaper: true);
            _multiTouchStrokes[id] = stroke;

            if (_multiTouchStrokes.Count > 1)
            {
                foreach (int activeId in _multiTouchStrokes.Keys)
                    _concurrentTouchStrokeIds.Add(activeId);
            }

            if (_multiTouchStrokes.Count == 1)
            {
                _touchHoldStrokeId = id;
                _lastMovePosForHold = startPos;
                ResetHoldTimer(startPos);
            }
            else
            {
                _touchHoldStrokeId = null;
                _holdShapeTimer.Stop();
            }

            RenderActiveLayer();
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }

        // 单指模式或图形/套索/激光/智能识别工具：锁定主触控 ID，防止其余手指混入造成横跳
        if (!_isTwoFingerPanning)
        {
            if (_primaryTouchId == null)
            {
                _primaryTouchId = id;
                BeginInput(SnapAndToLogical(screenPos, true), 0.5);
                e.TouchDevice.Capture(this);
            }
            e.Handled = true;
        }
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);

        var tp = e.GetTouchPoint(this);
        Point screenPos = tp.Position;
        Point logicalPos = ToLogical(screenPos);
        int id = e.TouchDevice.Id;
        long nowMs = Environment.TickCount64;

        _activeTouchPoints[id] = screenPos;

        if (ToolMode == ToolMode.Cursor)
        {
            if (_isTwoFingerPanning && _activeTouchPoints.Count >= 2)
            {
                var pts = _activeTouchPoints.Values.Take(2).ToList();
                Point mid = new((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
                double dist = Math.Max(8.0, Distance(pts[0], pts[1]));
                double zoomSens = Math.Clamp(Settings.TwoFingerZoomSensitivity, 0.30, 2.50);
                double panSens = Math.Clamp(Settings.TwoFingerPanSensitivity, 0.30, 2.50);

                double targetZoom = CurrentPage.ZoomFactor;
                if (_lastTwoFingerDist > 8.0)
                {
                    double scaleDelta = Math.Pow(dist / _lastTwoFingerDist, zoomSens);
                    if (Math.Abs(scaleDelta - 1.0) > 0.0025)
                        targetZoom = CurrentPage.ZoomFactor * scaleDelta;
                }
                _lastTwoFingerDist = dist;

                Vector delta = mid - _lastTwoFingerMid;
                _lastTwoFingerMid = mid;
                Vector panDelta = delta.Length > 0.15 ? delta * panSens : default;
                ApplyZoomAndPan(targetZoom, mid, panDelta, forceFreePan: CurrentPage.ZoomFactor > 1.02 || IsPanAllowed || !IsScrollDocumentActive);
                e.Handled = true;
                return;
            }

            if (_cursorPanTouchId == id && (IsWhiteboardMode || IsPanAllowed || IsScrollDocumentActive))
            {
                double panSens = Math.Clamp(Settings.TwoFingerPanSensitivity, 0.30, 2.50);
                Vector delta = (screenPos - _lastCursorPanPos) * panSens;
                _lastCursorPanPos = screenPos;
                if (delta.Length > 0.15)
                    ApplyPanDelta(delta, forceFreePan: CurrentPage.ZoomFactor > 1.02 || IsPanAllowed || !IsScrollDocumentActive);
                e.Handled = true;
            }
            return;
        }

        if (_isPalmErasing && _palmTouchId == id)
        {
            if (_palmTrackers.TryGetValue(id, out var ptTracker) &&
                ptTracker.Update(tp.Bounds.Width, tp.Bounds.Height, GetPalmThresholdPx(), GetPalmSizeFactor(),
                    ellipse: true, out double ew, out double eh))
            {
                UpdateMonotonicEraserRadius(ComputePalmRadiusFromSize(ew, eh));
            }
            RenderEraserCursor(logicalPos, true, isPalm: true);
            TryEraseSegment(_lastEraserPos, logicalPos, _activeEraserRadius);
            _lastEraserPos = logicalPos;
            e.Handled = true;
            return;
        }

        if (_isPalmErasing && _isPalmGroupErasing && _palmGroupTracker.IsPalm(id))
        {
            _palmGroupTracker.Move(id, screenPos.X, screenPos.Y);
            if (_palmGroupTracker.TryGetCenter(out double cx, out double cy))
            {
                Point centerLogical = ToLogical(new Point(cx, cy));
                RenderEraserCursor(centerLogical, true, isPalm: true);
                TryEraseSegment(_lastEraserPos, centerLogical, _activeEraserRadius);
                _lastEraserPos = centerLogical;
            }
            e.Handled = true;
            return;
        }

        if (_isPalmErasing || _palmSuppressedTouches.Contains(id))
        {
            e.Handled = true;
            return;
        }

        if (_isErasing && _touchEraserId == id)
        {
            double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
            UpdateMonotonicEraserRadius(
                CalculateAreaDrivenRadius(tp.Bounds.Width, tp.Bounds.Height, Settings.EraserRadius / zoom, 185.0));
            var intermediates = e.GetIntermediateTouchPoints(this);
            if (intermediates.Count > 0)
            {
                Point lastLog = _lastEraserPos;
                for (int i = 0; i < intermediates.Count; i++)
                {
                    Point pLog = ToLogical(intermediates[i].Position);
                    TryEraseSegment(lastLog, pLog, _activeEraserRadius);
                    lastLog = pLog;
                }
                RenderEraserCursor(lastLog, true, isPalm: false);
                _lastEraserPos = lastLog;
            }
            else
            {
                RenderEraserCursor(logicalPos, true, isPalm: false);
                TryEraseSegment(_lastEraserPos, logicalPos, _activeEraserRadius);
                _lastEraserPos = logicalPos;
            }
            e.Handled = true;
            return;
        }

        if (Settings.EnablePalmEraser && ToolMode is ToolMode.Pen or ToolMode.AutoShape)
        {
            if (!_palmTrackers.TryGetValue(id, out var tracker))
            {
                tracker = new PalmEraserContactTracker();
                _palmTrackers[id] = tracker;
            }
            if (tracker.Update(tp.Bounds.Width, tp.Bounds.Height, GetPalmThresholdPx(), GetPalmSizeFactor(),
                    ellipse: true, out double pw, out double ph))
            {
                CancelTouchDraftForPalm(id);
                _palmSuppressedTouches.Add(id);
                StartPalmErase(logicalPos, ComputePalmRadiusFromSize(pw, ph), id);
                e.TouchDevice.Capture(this);
                e.Handled = true;
                return;
            }

            if (Settings.EnablePalmGroupDetection && ToolMode == ToolMode.Pen && !_isTwoFingerPanning)
            {
                _palmGroupTracker.Move(id, screenPos.X, screenPos.Y);
                _palmGroupTracker.Evaluate(nowMs);
                if (_palmGroupTracker.HasAnyPalm && _palmGroupTracker.TryGetCenter(out double gcx, out double gcy))
                {
                    ActivateGroupPalmEraser(new Point(gcx, gcy));
                    e.TouchDevice.Capture(this);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (_isTwoFingerPanning && _activeTouchPoints.Count >= 2)
        {
            var pts = _activeTouchPoints.Values.Take(2).ToList();
            Point mid = new((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            double dist = Math.Max(8.0, Distance(pts[0], pts[1]));
            double zoomSens = Math.Clamp(Settings.TwoFingerZoomSensitivity, 0.30, 2.50);
            double panSens = Math.Clamp(Settings.TwoFingerPanSensitivity, 0.30, 2.50);

            // 双指捏合放大/缩小 + 平移一次原子提交（消除双重重排抖动，提升跟手度）
            double targetZoom = CurrentPage.ZoomFactor;
            if (_lastTwoFingerDist > 8.0)
            {
                double rawRatio = dist / _lastTwoFingerDist;
                double scaleDelta = Math.Pow(rawRatio, zoomSens);
                if (Math.Abs(scaleDelta - 1.0) > 0.0025)
                    targetZoom = CurrentPage.ZoomFactor * scaleDelta;
            }
            _lastTwoFingerDist = dist;

            Vector delta = mid - _lastTwoFingerMid;
            _lastTwoFingerMid = mid;
            Vector panDelta = delta.Length > 0.15 ? delta * panSens : default;
            ApplyZoomAndPan(targetZoom, mid, panDelta, forceFreePan: CurrentPage.ZoomFactor > 1.02 || IsPanAllowed);
            e.Handled = true;
            return;
        }

        if (_twoFingerAbsorbedTouchId == id)
        {
            e.Handled = true;
            return;
        }

        if (_multiTouchStrokes.TryGetValue(id, out var stroke))
        {
            // 修复：长按识别成图形后，在多指笔迹分支也直接联动图形尺寸与角度调整
            if (stroke.IsShape && stroke.IsRecognizedByHold)
            {
                Point snapped = SnapToExistingShapeVertex(logicalPos, stroke, out bool didSnap);
                SeewoStrokeAlgorithm.UpdateRecognizedShapeDrag(stroke, snapped, Settings.ShapeRecognition.SnapAxis);
                RenderEndpointSnapIndicator(snapped, didSnap);
                RenderActiveLayer();
                e.Handled = true;
                return;
            }

            var intermediates = e.GetIntermediateTouchPoints(this);
            bool appendedAny = false;
            Point lastPos = logicalPos;
            double strokeNowMs = _clock.Elapsed.TotalMilliseconds;

            if (intermediates.Count > 0)
            {
                for (int i = 0; i < intermediates.Count; i++)
                {
                    Point pScreen = intermediates[i].Position;
                    if (GeometryTools != null)
                        pScreen = GeometryTools.ApplyMagneticSnap(pScreen, false);
                    Point pLogical = ToLogical(pScreen);
                    if (SeewoStrokeAlgorithm.TryAppendPoint(stroke, pLogical, strokeNowMs, 0.5))
                    {
                        appendedAny = true;
                        lastPos = pLogical;
                    }
                }
            }
            else
            {
                Point pScreen = GeometryTools != null ? GeometryTools.ApplyMagneticSnap(screenPos, false) : screenPos;
                Point pLogical = ToLogical(pScreen);
                if (SeewoStrokeAlgorithm.TryAppendPoint(stroke, pLogical, strokeNowMs, 0.5))
                {
                    appendedAny = true;
                    lastPos = pLogical;
                }
            }

            if (appendedAny)
            {
                stroke.EndDwellMs = 0;
                SeewoStrokeAlgorithm.RebuildStrokeGeometry(stroke, applyTailTaper: true);
                RenderActiveLayer();
            }
            else if (stroke.RawPoints.Count >= 3 && !stroke.IsShape &&
                     stroke.PenStyle is PenStyle.SeewoCalligraphy or PenStyle.Laser)
            {
                double dwell = Math.Max(0, strokeNowMs - stroke.RawPoints[^1].TimestampMs);
                if (dwell > 55.0 && Math.Abs(dwell - stroke.EndDwellMs) >= 35.0)
                {
                    stroke.EndDwellMs = dwell;
                    SeewoStrokeAlgorithm.RebuildStrokeGeometry(stroke);
                    RenderActiveLayer();
                }
            }

            if (_touchHoldStrokeId == id && _multiTouchStrokes.Count == 1)
                ResetHoldTimer(lastPos);

            e.Handled = true;
            return;
        }

        if (_primaryTouchId == id && IsAnyInputActive)
        {
            if (ToolMode == ToolMode.Lasso)
            {
                ContinueInput(SnapAndToLogical(screenPos, false), 0.5);
            }
            else
            {
                var intermediates = e.GetIntermediateTouchPoints(this);
                if (intermediates.Count > 0)
                {
                    for (int i = 0; i < intermediates.Count; i++)
                        ContinueInput(SnapAndToLogical(intermediates[i].Position, false), 0.5);
                }
                else
                {
                    ContinueInput(SnapAndToLogical(screenPos, false), 0.5);
                }
            }
            e.Handled = true;
        }
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        CompleteTouchContact(e.TouchDevice, canceled: false);
        e.Handled = true;
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        CompleteTouchContact(e.TouchDevice, canceled: false);
    }

    private void CompleteTouchContact(TouchDevice device, bool canceled)
    {
        int id = device.Id;
        _activeTouchPoints.Remove(id);
        _touchDownTicks.Remove(id);
        _palmTrackers.Remove(id);
        _palmGroupTracker.Up(id);

        if (_isPalmErasing)
        {
            if (_palmTouchId == id || (_isPalmGroupErasing && _palmGroupTracker.Count == 0))
                EndPalmErase();
            if (_activeTouchPoints.Count == 0)
            {
                _palmSuppressedTouches.Clear();
                _palmGroupTracker.Reset();
            }
            ReleaseTouchCapture(device);
            return;
        }

        if (_palmSuppressedTouches.Remove(id))
        {
            if (_activeTouchPoints.Count == 0)
            {
                _palmSuppressedTouches.Clear();
                _palmGroupTracker.Reset();
            }
            ReleaseTouchCapture(device);
            return;
        }

        if (_isErasing && _touchEraserId == id)
        {
            _isErasing = false;
            _touchEraserId = null;
            ClearVisual(_overlayLayer);
            if (_eraserDidRemoveAny)
                StateChanged?.Invoke(this, EventArgs.Empty);
            ReleaseTouchCapture(device);
            return;
        }

        if (_twoFingerAbsorbedTouchId == id)
        {
            _twoFingerAbsorbedTouchId = null;
            ReleaseTouchCapture(device);
            return;
        }

        if (_cursorPanTouchId == id)
        {
            _cursorPanTouchId = null;
            ReleaseTouchCapture(device);
            return;
        }

        if (_isTwoFingerPanning)
        {
            if (_activeTouchPoints.Count < 2)
            {
                _isTwoFingerPanning = false;
                if (_activeTouchPoints.Count == 1)
                {
                    int remId = _activeTouchPoints.Keys.First();
                    if (ToolMode == ToolMode.Cursor)
                    {
                        _cursorPanTouchId = remId;
                        _lastCursorPanPos = _activeTouchPoints[remId];
                    }
                    else
                    {
                        _twoFingerAbsorbedTouchId = remId;
                    }
                }
            }
            ReleaseTouchCapture(device);
            return;
        }

        if (_multiTouchStrokes.Remove(id, out var finished))
        {
            bool wasConcurrent = _concurrentTouchStrokeIds.Remove(id);
            if (_touchHoldStrokeId == id)
            {
                _holdShapeTimer.Stop();
                _touchHoldStrokeId = null;
            }

            if (!canceled && finished.RawPoints.Count > 0)
            {
                if (!finished.IsShape)
                    finished.EndDwellMs = Math.Max(0, _clock.Elapsed.TotalMilliseconds - finished.RawPoints[^1].TimestampMs);
                if (Settings.EnablePenEndpointSnap &&
                    !finished.IsShape &&
                    finished.PenStyle != PenStyle.Highlighter &&
                    finished.PenStyle != PenStyle.Tape &&
                    finished.RawPoints.Count >= 2 &&
                    Distance(finished.RawPoints[0].Position, finished.RawPoints[^1].Position) > 6.0)
                {
                    Point snappedEnd = SnapToAnyEndpoint(finished.RawPoints[^1].Position, finished, true, out bool didSnap);
                    if (didSnap)
                    {
                        SeewoStrokeAlgorithm.TryAppendPoint(finished, snappedEnd, _clock.Elapsed.TotalMilliseconds + 1.0, 0.5);
                        SeewoStrokeAlgorithm.RebuildStrokeGeometry(finished);
                    }
                }
                CommitCompletedStroke(finished, wasConcurrent);
            }
            else
            {
                RenderActiveLayer();
            }
            ReleaseTouchCapture(device);
            return;
        }

        if (_primaryTouchId == id)
        {
            _primaryTouchId = null;
            EndInput();
            ReleaseTouchCapture(device);
        }
    }

    private double GetPalmThresholdPx() => Math.Clamp(Settings.PalmThresholdPx, 18.0, 120.0);

    private double GetPalmSizeFactor() => Math.Clamp(Settings.PalmEraserSensitivity, 0.50, 2.40) * 0.62;

    private double ComputePalmRadiusFromSize(double width, double height)
    {
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        double maxR = Math.Clamp(185.0 * Settings.PalmEraserSensitivity, 120.0, 340.0);
        double r = (Math.Max(width, height) * 0.5) / zoom;
        return Math.Clamp(r, Math.Max(Settings.EraserRadius / zoom, 24.0 / zoom), maxR);
    }

    private void UpdateMonotonicEraserRadius(double targetRadius)
    {
        double deadband = Math.Max(1.5, _activeEraserRadius * 0.03);
        if (targetRadius > _activeEraserRadius + deadband)
            _activeEraserRadius = _activeEraserRadius * 0.62 + targetRadius * 0.38;
    }

    private bool CanPromoteToTwoFingerPan(long nowMs)
    {
        if (IsPanAllowed || IsScrollDocumentActive)
            return true;
        foreach (long tick in _touchDownTicks.Values)
        {
            if (nowMs - tick > 450)
                return false;
        }
        foreach (var s in _multiTouchStrokes.Values)
        {
            if (s.RawPoints.Count > 28)
                return false;
        }
        return true;
    }

    private void CancelTouchDraftForPalm(int touchId)
    {
        _holdShapeTimer.Stop();
        if (_touchHoldStrokeId == touchId)
            _touchHoldStrokeId = null;
        if (_multiTouchStrokes.Remove(touchId))
            RenderActiveLayer();
        if (_primaryTouchId == touchId)
        {
            _primaryTouchId = null;
            _isDrawing = false;
            _activeStroke = null;
            ClearVisual(_activeLayer);
            ClearActiveLaserVisuals();
        }
    }

    private void ActivateGroupPalmEraser(Point centerScreen)
    {
        _holdShapeTimer.Stop();
        _touchHoldStrokeId = null;
        _primaryTouchId = null;
        _multiTouchStrokes.Clear();
        _isDrawing = false;
        _activeStroke = null;
        ClearVisual(_activeLayer);
        ClearActiveLaserVisuals();

        foreach (int tid in _activeTouchPoints.Keys)
            _palmSuppressedTouches.Add(tid);

        _isPalmGroupErasing = true;
        double radius = Math.Clamp(Math.Max(Settings.EraserRadius * 2.4, 58.0) * Settings.PalmEraserSensitivity, 42.0, 260.0);
        StartPalmErase(ToLogical(centerScreen), radius, null);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!IsWhiteboardMode && !IsPanAllowed)
            return;

        // Ctrl + 滚轮：以鼠标位置为锚点平滑缩放白板（背景与笔迹同步缩放）
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double zoomSens = Math.Clamp(Settings.TwoFingerZoomSensitivity, 0.30, 2.50);
            double stepRatio = 1.0 + 0.12 * zoomSens;
            double factor = e.Delta > 0 ? stepRatio : (1.0 / stepRatio);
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
        if (IsScrollDocumentActive && CurrentPage.ZoomFactor <= 1.02)
        {
            double newY = Math.Min(0, CurrentPage.PanOffset.Y + delta.Y);
            CurrentPage.PanOffset = new Vector(0, newY);
        }
        else if (!forceFreePan && !IsPanAllowed && Settings.WhiteboardPanMode == WhiteboardPanMode.ScrollDownOnly)
        {
            double newY = Math.Min(0, CurrentPage.PanOffset.Y + delta.Y);
            CurrentPage.PanOffset = new Vector(0, newY);
        }
        else if (forceFreePan || IsPanAllowed || IsScrollDocumentActive || Settings.WhiteboardPanMode == WhiteboardPanMode.TwoFingerPan)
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

    private double CalculateAreaDrivenRadius(double contactW, double contactH, double minRadius, double maxRadius, double sensitivity = 1.0)
    {
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        double sens = Math.Clamp(sensitivity, 0.50, 2.40);
        double areaR = Math.Sqrt(Math.Max(0, contactW * contactH) / Math.PI) * 0.95 * sens;
        double maxR = Math.Max(contactW, contactH) * 0.50 * sens;
        double logicalR = Math.Max(areaR, maxR) / zoom;
        double scaledMax = Math.Clamp(maxRadius * sens, 120.0, 340.0) / zoom;
        return Math.Clamp(logicalR, minRadius, scaledMax);
    }

    private double CalculatePalmRadius(Rect bounds) =>
        CalculateAreaDrivenRadius(bounds.Width, bounds.Height, Math.Max(Settings.EraserRadius, 28.0), 185.0, Settings.PalmEraserSensitivity);

    private void StartPalmErase(Point pos, double radius, int? touchId)
    {
        _holdShapeTimer.Stop();
        GeometryTools?.ClearSnapFeedback();
        if (_isDrawing)
        {
            _isDrawing = false;
            _activeStroke = null;
            ClearVisual(_activeLayer);
            ClearActiveLaserVisuals();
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
        _isPalmGroupErasing = false;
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
        // 关键：触摸屏事件一律交由 OnTouchDown/Move/Up 按 TouchDevice.Id 独立成笔，防止多指横跳！
        if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        if (ToolMode == ToolMode.Cursor || _isPalmErasing || _isTwoFingerPanning || _multiTouchStrokes.Count > 0)
            return;
        if (_activeStylusId != null && _activeStylusId != e.StylusDevice?.Id)
            return;

        _activeStylusId = e.StylusDevice?.Id;
        var pts = e.GetStylusPoints(this);
        Point rawScreen = e.GetPosition(this);
        Point pos = ToLogical(rawScreen);

        if (Settings.EnableStylusInvertedEraser && e.Inverted)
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

        double pressure = Settings.EnableDrawingTabletSupport && pts.Count > 0 ? pts[0].PressureFactor : 0.5;
        BeginInput(SnapAndToLogical(rawScreen, true), pressure);
        CaptureStylus();
        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        base.OnStylusMove(e);
        if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        if (_activeStylusId != e.StylusDevice?.Id || _isTwoFingerPanning || _multiTouchStrokes.Count > 0)
            return;

        Point rawScreen = e.GetPosition(this);
        Point pos = ToLogical(rawScreen);
        if (!_isPalmErasing && ToolMode == ToolMode.Lasso && IsAnyInputActive)
        {
            ContinueInput(pos, 0.5);
            e.Handled = true;
            return;
        }

        var pts = e.GetStylusPoints(this);

        if (_isPalmErasing && _palmTouchId == null)
        {
            if (TryGetStylusPalmRadius(pts, out double palmRadius))
                UpdateMonotonicEraserRadius(palmRadius);
            RenderEraserCursor(pos, true, isPalm: true);
            TryEraseSegment(_lastEraserPos, pos, _activeEraserRadius);
            _lastEraserPos = pos;
            e.Handled = true;
            return;
        }

        if (!IsAnyInputActive)
            return;

        if (_isErasing && ToolMode == ToolMode.Eraser && TryGetStylusContactRadius(pts, Settings.EraserRadius, out double stylusEraserR))
        {
            UpdateMonotonicEraserRadius(stylusEraserR);
        }

        if (Settings.EnablePalmEraser && _isDrawing && TryGetStylusPalmRadius(pts, out double detectedPalm))
        {
            StartPalmErase(pos, detectedPalm, null);
            e.Handled = true;
            return;
        }

        double pressure = Settings.EnableDrawingTabletSupport && pts.Count > 0 ? pts[^1].PressureFactor : 0.5;
        ContinueInput(SnapAndToLogical(rawScreen, false), pressure);
        e.Handled = true;
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        base.OnStylusUp(e);
        if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        if (_activeStylusId != e.StylusDevice?.Id)
            return;
        _activeStylusId = null;

        if (_isPalmErasing && _palmTouchId == null)
        {
            EndPalmErase();
            ReleaseStylusCapture();
            e.Handled = true;
            return;
        }

        if (!IsAnyInputActive)
        {
            if (ToolMode is ToolMode.ShapeThreePointCircle or ToolMode.ShapeAxes)
            {
                ReleaseStylusCapture();
                e.Handled = true;
            }
            return;
        }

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
        if (maxDim >= Settings.PalmThresholdPx || w * h >= Settings.PalmThresholdPx * Settings.PalmThresholdPx * 0.85)
        {
            radius = CalculateAreaDrivenRadius(w, h, Math.Max(Settings.EraserRadius, 30.0), 185.0, Settings.PalmEraserSensitivity);
            return true;
        }
        return false;
    }

    private bool TryGetStylusContactRadius(StylusPointCollection pts, double minRadius, out double radius)
    {
        radius = minRadius;
        if (pts.Count == 0) return false;
        var last = pts[^1];
        double w = last.HasProperty(StylusPointProperties.Width) ? last.GetPropertyValue(StylusPointProperties.Width) : 0;
        double h = last.HasProperty(StylusPointProperties.Height) ? last.GetPropertyValue(StylusPointProperties.Height) : 0;
        if (Math.Max(w, h) <= 4.0) return false;
        radius = CalculateAreaDrivenRadius(w, h, minRadius, 185.0);
        return true;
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
        if (e.StylusDevice != null || _isPalmErasing || _isSideButtonPanning)
            return;

        if (ToolMode == ToolMode.Cursor)
        {
            if (Settings.EnableCursorModeSingleFingerPan && (IsWhiteboardMode || IsPanAllowed || IsScrollDocumentActive))
            {
                _isCursorPanning = true;
                _lastCursorPanPos = e.GetPosition(this);
                CaptureMouse();
                e.Handled = true;
            }
            return;
        }

        Point clickPos = SnapAndToLogical(e.GetPosition(this), true);
        BeginInput(clickPos, 0.5);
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
            Vector delta = (screenPos - _lastSidePanPos) * Math.Clamp(Settings.TwoFingerPanSensitivity, 0.30, 2.50);
            _lastSidePanPos = screenPos;
            ApplyPanDelta(delta, forceFreePan: !IsScrollDocumentActive);
            e.Handled = true;
            return;
        }

        if (_isCursorPanning)
        {
            Point screenPos = e.GetPosition(this);
            double panSens = Math.Clamp(Settings.TwoFingerPanSensitivity, 0.30, 2.50);
            Vector delta = (screenPos - _lastCursorPanPos) * panSens;
            _lastCursorPanPos = screenPos;
            if (delta.Length > 0.15)
                ApplyPanDelta(delta, forceFreePan: CurrentPage.ZoomFactor > 1.02 || IsPanAllowed || !IsScrollDocumentActive);
            e.Handled = true;
            return;
        }

        if (ToolMode == ToolMode.Cursor)
            return;

        Point rawScreen = e.GetPosition(this);
        Point pos = ToLogical(rawScreen);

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

        if (ToolMode == ToolMode.ShapeThreePointCircle && _threePointCirclePts.Count == 2)
        {
            Point snapped = SnapToExistingShapeVertex(pos, null, out _);
            RenderThreePointCircleOverlay(snapped);
        }
        else if (ToolMode == ToolMode.ShapeAxes && _axesClickOrigin.HasValue)
        {
            Point snapped = SnapToExistingShapeVertex(pos, null, out _);
            RenderAxesClickOverlay(snapped);
        }

        if (IsAnyInputActive)
        {
            ContinueInput(SnapAndToLogical(rawScreen, false), 0.5);
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (e.StylusDevice != null || _isRightButtonErasing)
            return;

        if (_isCursorPanning)
        {
            _isCursorPanning = false;
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (!IsAnyInputActive)
        {
            if (ToolMode is ToolMode.ShapeThreePointCircle or ToolMode.ShapeAxes || IsMouseCaptured)
            {
                ReleaseMouseCapture();
                e.Handled = true;
            }
            return;
        }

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
        // 仅清理悬停橡皮光标，绝不能在鼠标移向底部操作条时误清已选中的套索区域或原点合并目标！
        if (!_isErasing && !_isPalmErasing && !_isLaserDotActive && !HasSelection && !_isLassoSelecting && !IsPickingAxesOrigin)
            ClearVisual(_overlayLayer);
    }

    #endregion

    private Point SnapToExistingShapeVertex(Point pos, InkStrokeData? excludeStroke) =>
        SnapToAnyEndpoint(pos, excludeStroke, Settings.EnableEndpointSnap, out _);

    private Point SnapToExistingShapeVertex(Point pos, InkStrokeData? excludeStroke, out bool didSnap) =>
        SnapToAnyEndpoint(pos, excludeStroke, Settings.EnableEndpointSnap, out didSnap);

    private Point SnapToAnyEndpoint(Point pos, InkStrokeData? excludeStroke, bool enabled, out bool didSnap)
    {
        didSnap = false;
        if (!enabled || CurrentPage.Strokes.Count == 0)
            return pos;

        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        double threshold = Math.Clamp(Settings.EndpointSnapDistancePx, 4.0, 22.0) / Math.Max(zoom, 1.0);
        Point best = pos;
        double bestDist = threshold;

        foreach (var s in CurrentPage.Strokes)
        {
            if (s == excludeStroke || s.ShapeMode == ToolMode.StickerImage)
                continue;

            if (!s.Bounds.IsEmpty)
            {
                if (pos.X < s.Bounds.Left - bestDist || pos.X > s.Bounds.Right + bestDist ||
                    pos.Y < s.Bounds.Top - bestDist || pos.Y > s.Bounds.Bottom + bestDist)
                    continue;
            }

            if (s.IsShape)
            {
                var pts = SeewoStrokeAlgorithm.GetShapeControlPoints(s);
                for (int i = 0; i < pts.Length; i++)
                {
                    double d = Distance(pts[i], pos);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = pts[i];
                        didSnap = true;
                    }
                }
            }
            else if (s.RawPoints.Count >= 2)
            {
                // 同时吸附到已有自由线条/曲线的首尾端点
                Point pStart = s.RawPoints[0].Position;
                Point pEnd = s.RawPoints[^1].Position;
                double ds = Distance(pStart, pos);
                if (ds < bestDist) { bestDist = ds; best = pStart; didSnap = true; }
                double de = Distance(pEnd, pos);
                if (de < bestDist) { bestDist = de; best = pEnd; didSnap = true; }
            }
        }
        return best;
    }

    private void RenderEndpointSnapIndicator(Point snappedPt, bool show)
    {
        if (HasSelection || IsPickingAxesOrigin)
            return;
        using var dc = _overlayLayer.RenderOpen();
        if (!show) return;
        double invZoom = 1.0 / Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        dc.DrawEllipse(_lassoSelectFillBrush, _lassoHandlePen, snappedPt, 9.5 * invZoom, 9.5 * invZoom);
        dc.DrawEllipse(_lassoAccentBrush, null, snappedPt, 2.8 * invZoom, 2.8 * invZoom);
    }

    private void BeginInput(Point pos, double pressure)
    {
        if (_isReplayingInk)
            StopInkReplay();

        // 若处于「画函数点选已有坐标系原点 O 合并」模式，点击任意坐标系原点 O 直接合并绘入
        if (_pendingFunctionMergeBuilder != null)
        {
            double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
            double hitR = 42.0 / z;
            InkStrokeData? hitAxes = null;
            double bestDist = hitR;
            foreach (var s in CurrentPage.Strokes)
            {
                if (s.ShapeMode != ToolMode.ShapeAxes) continue;
                double d = Distance(pos, GetAxesOriginPoint(s));
                if (d <= bestDist)
                {
                    bestDist = d;
                    hitAxes = s;
                }
            }

            if (hitAxes != null)
            {
                var curve = _pendingFunctionMergeBuilder(hitAxes);
                string label = _pendingFunctionMergeLabel;
                _pendingFunctionMergeBuilder = null;
                _pendingFunctionMergeLabel = string.Empty;
                ClearVisual(_overlayLayer);

                if (curve != null)
                {
                    CurrentPage.SaveUndoSnapshot();
                    hitAxes.ShowCircleCenterO = true;
                    CurrentPage.Strokes.Add(curve);
                    RenderCommittedLayer();
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    StatusToastRequested?.Invoke(this, $"已将 y = {label} 合并至目标坐标系 O");
                }
            }
            else
            {
                StatusToastRequested?.Invoke(this, "请点击高亮的坐标系原点 O 进行合并（按 Esc 取消）");
            }
            return;
        }

        if (ToolMode == ToolMode.Lasso)
        {
            double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
            double shapeHitR = 18.0 / zoom;

            // 0. 若当前选中的是坐标系或函数曲线，点击画布上另一个坐标系的原点 O 直接对齐合并坐标系！
            if (_selectedStrokes.Any(s => s.ShapeMode is ToolMode.ShapeAxes or ToolMode.CustomFunction))
            {
                InkStrokeData? mergeTarget = FindOtherAxesAtOrigin(pos, 32.0 / zoom);
                if (mergeTarget != null)
                {
                    MergeSelectedIntoAxes(mergeTarget);
                    return;
                }
            }

            // 1. 仅在点击气泡「编辑」后才启用原生顶点/端点控制柄（若为圆/坐标系，轻点圆心/原点可直接切换 O）
            if (SingleSelectedShape is { } curShape)
            {
                if (_isLassoEditBoxActive)
                {
                    int cpIdx = HitTestShapeControlPoint(curShape, pos, shapeHitR);
                    if (cpIdx >= 0)
                    {
                        _activeShapeControlIndex = cpIdx;
                        _lassoTransformSavedUndo = false;
                        RenderLassoOverlay();
                        return;
                    }
                }

                if (curShape.ShapeMode == ToolMode.ShapeEllipse)
                {
                    var rBox = new Rect(curShape.ShapeStart, curShape.ShapeEnd);
                    Point center = new(rBox.Left + rBox.Width * 0.5, rBox.Top + rBox.Height * 0.5);
                    if (Math.Min(rBox.Width, rBox.Height) >= 38.0 / zoom && Distance(pos, center) <= 22.0 / zoom)
                    {
                        ToggleSelectedCircleCenterO();
                        return;
                    }
                }
                else if (curShape.ShapeMode == ToolMode.ShapeAxes)
                {
                    Point origin = GetAxesOriginPoint(curShape);
                    if (Distance(pos, origin) <= 24.0 / zoom)
                    {
                        ToggleSelectedCircleCenterO();
                        return;
                    }
                }
            }

            // 2. 仅在点击气泡「编辑」后，多笔/贴纸/自由笔迹才启用 9 点缩放/旋转编辑框手柄
            if (_isLassoEditBoxActive && SingleSelectedShape == null && _selectedStrokes.Count > 0 && !_selectionBounds.IsEmpty)
            {
                var hitHandle = HitTestLassoHandle(_selectionBounds, pos, 1.0 / zoom);
                if (hitHandle != LassoHandle.None)
                {
                    _activeLassoHandle = hitHandle;
                    _lassoTransformInitialBounds = _selectionBounds;
                    _lassoTransformStartPos = pos;
                    _lassoTransformCurrentMatrix = Matrix.Identity;
                    _activeLassoGpuTransform.Matrix = Matrix.Identity;
                    _lassoTransformSavedUndo = false;
                    _lassoTransformAnchor = GetHandleAnchor(_selectionBounds, hitHandle);
                    RenderCommittedLayerExcluding(_selectedStrokeSet);
                    RenderSelectedStrokesToActiveLayer();
                    SetLassoGpuCaching(true, cacheActiveLayer: true);
                    RenderLassoOverlay();
                    return;
                }
            }

            // 3. 若按在当前已圈选的套索区域内（不管内部有无笔迹）：拖动移动，轻点则弹出/收起操作菜单！
            if (HasSelection && IsPointInsideCurrentLasso(pos))
            {
                _isDraggingSelection = true;
                _selectionMovedOnce = false;
                _lassoTapCandidate = true;
                _lassoPressStartPos = pos;
                _lastSelectionDragPos = pos;
                return;
            }

            // 套索必须先完整圈住对象才允许拖动（移除未圈选直接点拖图形/贴纸的逻辑，方便直接在对象上起笔圈选）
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
            double zEra = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
            _activeEraserRadius = Settings.EraserRadius / zEra;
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
            _lastLaserRenderMs = _clock.Elapsed.TotalMilliseconds;
            RenderActiveLaserLayer();
            return;
        }

        // 触屏友好坐标系：第 1 次按下定原点 O，向 4 个方向拖出半轴（也兼容点击定轴长）
        if (ToolMode == ToolMode.ShapeAxes)
        {
            Point snapped = SnapToExistingShapeVertex(pos, null, out _);
            _isDraggingAxesRay = true;
            _axesDragStartPos = snapped;
            _axesCurrentDragPos = snapped;

            if (!_axesClickOrigin.HasValue)
            {
                _axesClickOrigin = snapped;
                _axesHalfRight = _axesHalfLeft = _axesHalfTop = _axesHalfBottom = null;
                _axesClickCount = 0;
                RenderAxesClickOverlay(snapped);
                StatusToastRequested?.Invoke(this, "已定原点 O · 从原点向四个方向拖出坐标轴（也支持点击，Esc 取消）");
                return;
            }

            RenderAxesClickOverlay(snapped);
            return;
        }

        // 三点画圆：点第 1 点后，按住第 2 点向第 3 点拖动实时预览并松手成圆（也兼容三下点击）
        if (ToolMode == ToolMode.ShapeThreePointCircle)
        {
            Point snapped = SnapToExistingShapeVertex(pos, null, out _);
            if (_threePointCirclePts.Count == 0)
            {
                _threePointCirclePts.Add(snapped);
                RenderThreePointCircleOverlay(snapped);
                StatusToastRequested?.Invoke(this, "三点圆：已定第 1 点 · 按住第 2 点向第 3 点拖动（Esc 取消）");
                return;
            }

            if (_threePointCirclePts.Count == 1)
            {
                _threePointCirclePts.Add(snapped);
                _isDraggingThreePointCircle = true;
                _threePointDragStart = snapped;
                _threePointDragCurrent = snapped;
                RenderThreePointCircleOverlay(snapped);
                return;
            }

            // 兼容：若用户第 2 下是轻点而非拖动，则第 3 下直接成圆
            Point p1 = _threePointCirclePts[0];
            Point p2 = _threePointCirclePts[1];
            _threePointCirclePts.Clear();
            ClearVisual(_overlayLayer);
            TryCommitThreePointCircle(p1, p2, snapped);
            return;
        }

        // 长方体两步绘制：第二步按住滑动确定立体深度/宽度向量
        if (ToolMode == ToolMode.ShapeCuboid && _pendingCuboidStroke != null)
        {
            _isDraggingCuboidDepth = true;
            _cuboidDepthDragStart = pos;
            _activeStroke = _pendingCuboidStroke;
            RenderCuboidPendingOverlay(_pendingCuboidStroke, pos);
            return;
        }

        _isDrawing = true;
        _lastMovePosForHold = pos;
        bool isLaser = ToolMode == ToolMode.Pen && PenStyle == PenStyle.Laser;

        _activeStroke = new InkStrokeData
        {
            Color = PenColor,
            BaseThickness = GetEffectivePenThickness(),
            PenStyle = ToolMode == ToolMode.Pen ? PenStyle : PenStyle.Ballpoint,
            ShapeMode = ToolMode,
            HighlighterAlpha = (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 40, 225),
            CurveConfig = Settings.Brush.Clone(),
            EnableDwellTaperShorten = Settings.EnableDwellTaperShorten,
            DwellTaperSensitivity = Settings.DwellTaperSensitivity,
            ShapeStart = pos,
            ShapeEnd = pos,
            HasCustomCuboidDepth = ToolMode == ToolMode.ShapeCuboid
        };

        if (_activeStroke.IsShape)
        {
            Point snappedStart = SnapToExistingShapeVertex(pos, _activeStroke);
            _activeStroke.ShapeStart = snappedStart;
            _activeStroke.ShapeEnd = snappedStart;
            if (_activeStroke.ShapeMode == ToolMode.ShapeCenterCircle)
            {
                _activeStroke.IsRecognizedPerfectCircle = true;
                _activeStroke.ShowCircleCenterO = true;
            }
            SeewoStrokeAlgorithm.RebuildShapeGeometry(_activeStroke);
        }
        else
        {
            Point startPos = Settings.EnablePenEndpointSnap && PenStyle != PenStyle.Laser &&
                             PenStyle != PenStyle.Highlighter && PenStyle != PenStyle.Tape
                ? SnapToAnyEndpoint(pos, _activeStroke, true, out _)
                : pos;
            SeewoStrokeAlgorithm.TryAppendPoint(_activeStroke, startPos, _clock.Elapsed.TotalMilliseconds, pressure);
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(_activeStroke, applyTailTaper: true);
            _lastMovePosForHold = startPos;
            ResetHoldTimer(startPos);
        }

        if (isLaser)
        {
            // 书写新激光笔迹期间暂停淡出定时器，并将已有轨迹瞬间恢复为 100% 不透明（零重绘）
            _laserTimer.Stop();
            ClearActiveLaserVisuals();
            if (_laserTrails.Count > 0)
            {
                double now = _clock.Elapsed.TotalMilliseconds;
                foreach (var trail in _laserTrails)
                {
                    trail.CreatedAtMs = now;
                    if (trail.HaloVisual.Opacity < 0.999)
                    {
                        trail.HaloVisual.Opacity = 1.0;
                        trail.BodyVisual.Opacity = 1.0;
                        trail.CoreVisual.Opacity = 1.0;
                    }
                }
            }
            _lastLaserRenderMs = _clock.Elapsed.TotalMilliseconds;
            RenderActiveLaserIncremental();
        }
        else
        {
            RenderActiveLayer();
        }
    }

    private void ContinueInput(Point pos, double pressure)
    {
        if (_isDraggingAxesRay && _axesClickOrigin.HasValue)
        {
            _axesCurrentDragPos = SnapToExistingShapeVertex(pos, null, out _);
            RenderAxesClickOverlay(_axesCurrentDragPos);
            return;
        }

        if (_isDraggingThreePointCircle && _threePointCirclePts.Count == 2)
        {
            _threePointDragCurrent = SnapToExistingShapeVertex(pos, null, out _);
            RenderThreePointCircleOverlay(_threePointDragCurrent);
            return;
        }

        if (_isDraggingCuboidDepth && _pendingCuboidStroke != null)
        {
            _pendingCuboidStroke.CuboidDepthX = pos.X - _cuboidDepthDragStart.X;
            _pendingCuboidStroke.CuboidDepthY = pos.Y - _cuboidDepthDragStart.Y;
            SeewoStrokeAlgorithm.RebuildShapeGeometry(_pendingCuboidStroke);
            using (var dc = _activeLayer.RenderOpen())
                DrawStroke(dc, _pendingCuboidStroke, 1.0);
            RenderCuboidPendingOverlay(_pendingCuboidStroke, pos);
            return;
        }

        if (_activeShapeControlIndex >= 0 && SingleSelectedShape is { } editShape)
        {
            if (!_lassoTransformSavedUndo)
            {
                CurrentPage.SaveUndoSnapshot();
                _lassoTransformSavedUndo = true;
            }
            if (!_isShapeVertexLayerSplit)
            {
                _isShapeVertexLayerSplit = true;
                RenderCommittedLayerExcluding(new HashSet<InkStrokeData> { editShape });
                SetLassoGpuCaching(true, cacheActiveLayer: false);
            }

            Point snappedPos = SnapToExistingShapeVertex(pos, editShape);
            _activeShapeControlIndex = SeewoStrokeAlgorithm.DragShapeControlPoint(
                editShape, _activeShapeControlIndex, snappedPos, Settings.ShapeRecognition.SnapAxis);
            double nowShapeMs = _clock.Elapsed.TotalMilliseconds;
            if (nowShapeMs - _lastLassoOverlayMs >= 14.0)
            {
                _lastLassoOverlayMs = nowShapeMs;
                using (var dc = _activeLayer.RenderOpen())
                    DrawStroke(dc, editShape, 1.0);
                RecomputeSelectionBounds();
                _lastLassoRect = _selectionBounds;
                RenderLassoOverlay();
            }
            return;
        }

        if (_activeLassoHandle != LassoHandle.None && _selectedStrokes.Count > 0)
        {
            Matrix m = Matrix.Identity;
            if (_activeLassoHandle == LassoHandle.Rotate)
            {
                Point c = _lassoTransformAnchor;
                double a0 = Math.Atan2(_lassoTransformStartPos.Y - c.Y, _lassoTransformStartPos.X - c.X);
                double a1 = Math.Atan2(pos.Y - c.Y, pos.X - c.X);
                double deg = (a1 - a0) * 180.0 / Math.PI;
                if (Math.Abs(deg) > 0.01)
                    m.RotateAt(deg, c.X, c.Y);
            }
            else
            {
                Point anchor = _lassoTransformAnchor;
                double origDx = _lassoTransformStartPos.X - anchor.X;
                double origDy = _lassoTransformStartPos.Y - anchor.Y;
                double curDx = pos.X - anchor.X;
                double curDy = pos.Y - anchor.Y;

                bool scaleX = _activeLassoHandle is LassoHandle.TopLeft or LassoHandle.TopRight
                    or LassoHandle.MidLeft or LassoHandle.MidRight
                    or LassoHandle.BottomLeft or LassoHandle.BottomRight;
                bool scaleY = _activeLassoHandle is LassoHandle.TopLeft or LassoHandle.TopCenter or LassoHandle.TopRight
                    or LassoHandle.BottomLeft or LassoHandle.BottomCenter or LassoHandle.BottomRight;
                bool isCorner = scaleX && scaleY;

                double sx = 1.0;
                double sy = 1.0;
                if (scaleX && Math.Abs(origDx) > 1.0)
                {
                    double origSignX = Math.Sign(origDx);
                    double rawSignX = Math.Abs(curDx) < 1e-3 ? origSignX : Math.Sign(curDx);
                    double absX = Math.Max(1.0, Math.Abs(curDx));
                    double magX = Math.Clamp(absX / Math.Abs(origDx), 0.01, 20.0);
                    sx = (rawSignX * origSignX) * magX;
                }
                if (scaleY && Math.Abs(origDy) > 1.0)
                {
                    double origSignY = Math.Sign(origDy);
                    double rawSignY = Math.Abs(curDy) < 1e-3 ? origSignY : Math.Sign(curDy);
                    double absY = Math.Max(1.0, Math.Abs(curDy));
                    double magY = Math.Clamp(absY / Math.Abs(origDy), 0.01, 20.0);
                    sy = (rawSignY * origSignY) * magY;
                }

                if (isCorner && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
                {
                    double mag = Math.Clamp(Math.Max(Math.Abs(sx), Math.Abs(sy)), 0.01, 20.0);
                    sx = Math.Sign(sx) * mag;
                    sy = Math.Sign(sy) * mag;
                }

                if (Math.Abs(sx - 1.0) > 1e-4 || Math.Abs(sy - 1.0) > 1e-4)
                    m.ScaleAt(sx, sy, anchor.X, anchor.Y);
            }

            _lassoTransformCurrentMatrix = m;
            _activeLassoGpuTransform.Matrix = m;
            double nowHandleMs = _clock.Elapsed.TotalMilliseconds;
            if (nowHandleMs - _lastLassoOverlayMs >= 14.0)
            {
                _lastLassoOverlayMs = nowHandleMs;
                RenderLassoOverlay();
            }
            return;
        }

        if (_isDraggingSelection)
        {
            if (_lassoTapCandidate && Distance(pos, _lassoPressStartPos) < 8.0)
                return;

            _lassoTapCandidate = false;
            Vector delta = pos - _lastSelectionDragPos;
            if (delta.Length > 0.4)
            {
                if (!_isLassoGpuDragActive)
                {
                    _isLassoGpuDragActive = true;
                    _lassoDragTotalDelta = default;
                    _activeLassoGpuTransform.Matrix = Matrix.Identity;
                    _overlayDragTransform.Matrix = Matrix.Identity;
                    if (_selectedStrokes.Count > 0)
                    {
                        RenderCommittedLayerExcluding(_selectedStrokeSet);
                        RenderSelectedStrokesToActiveLayer();
                    }
                    SetLassoGpuCaching(true, cacheActiveLayer: true);
                }

                _selectionMovedOnce = true;
                _lassoDragTotalDelta += delta;
                var dragMat = new Matrix(1, 0, 0, 1, _lassoDragTotalDelta.X, _lassoDragTotalDelta.Y);
                if (_selectedStrokes.Count > 0)
                    _activeLassoGpuTransform.Matrix = dragMat;
                _overlayDragTransform.Matrix = dragMat;
                _lastSelectionDragPos = pos;
            }
            return;
        }

        if (_isLassoSelecting)
        {
            if (IsRectLasso)
            {
                _rectLassoCurrent = new Rect(_rectLassoStart, pos);
                double nowRectMs = _clock.Elapsed.TotalMilliseconds;
                if (nowRectMs - _lastLassoOverlayMs >= 14.0)
                {
                    _lastLassoOverlayMs = nowRectMs;
                    RenderLassoOverlay();
                }
            }
            else if (_lassoLoop.Count == 0 || Distance(_lassoLoop[^1], pos) >= 7.0)
            {
                _lassoLoop.Add(pos);
                double nowLoopMs = _clock.Elapsed.TotalMilliseconds;
                if (nowLoopMs - _lastLassoOverlayMs >= 14.0)
                {
                    _lastLassoOverlayMs = nowLoopMs;
                    RenderLassoOverlay();
                }
            }
            return;
        }

        if (_isLaserDotActive)
        {
            _laserDotPos = pos;
            double nowDot = _clock.Elapsed.TotalMilliseconds;
            if (nowDot - _lastLaserRenderMs >= 14.0)
            {
                _lastLaserRenderMs = nowDot;
                RenderActiveLaserLayer();
            }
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
                Point snapped = SnapToExistingShapeVertex(pos, _activeStroke, out bool didSnap);
                SeewoStrokeAlgorithm.UpdateRecognizedShapeDrag(_activeStroke, snapped, Settings.ShapeRecognition.SnapAxis);
                RenderEndpointSnapIndicator(snapped, didSnap);
            }
            else
            {
                Point constrained = ApplyShiftConstraint(_activeStroke.ShapeStart, pos, _activeStroke.ShapeMode);
                Point snapped = SnapToExistingShapeVertex(constrained, _activeStroke, out bool didSnap);
                _activeStroke.ShapeEnd = snapped;
                RenderEndpointSnapIndicator(snapped, didSnap);
                if (_activeStroke.ShapeMode == ToolMode.ShapeEllipse)
                {
                    _activeStroke.IsRecognizedPerfectCircle = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                }
                else if (_activeStroke.ShapeMode == ToolMode.ShapeCenterCircle)
                {
                    RenderCenterCircleRadiusOverlay(_activeStroke.ShapeStart, snapped);
                }
                SeewoStrokeAlgorithm.RebuildShapeGeometry(_activeStroke);
            }
            RenderActiveLayer();
        }
        else
        {
            // 平常书写首尾端点吸附：封闭曲线自动闭合回起点，普通落笔/收笔可吸附到已有端点
            Point effectivePos = pos;
            if (Settings.EnablePenEndpointSnap && _activeStroke.PenStyle != PenStyle.Laser && _activeStroke.RawPoints.Count >= 14)
            {
                double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
                double snapR = Math.Clamp(Settings.EndpointSnapDistancePx, 4.0, 22.0) / Math.Max(zoom, 1.0);
                Point startPt = _activeStroke.RawPoints[0].Position;
                if (Distance(pos, startPt) <= snapR)
                {
                    effectivePos = startPt;
                    using var dc = _overlayLayer.RenderOpen();
                    dc.DrawEllipse(_lassoSelectFillBrush, _lassoHandlePen, startPt, 9.0 / zoom, 9.0 / zoom);
                    dc.DrawEllipse(_lassoAccentBrush, null, startPt, 2.8 / zoom, 2.8 / zoom);
                }
                else if (!HasSelection && !IsPickingAxesOrigin)
                {
                    ClearVisual(_overlayLayer);
                }
            }

            ResetHoldTimer(effectivePos);
            double nowMs = _clock.Elapsed.TotalMilliseconds;
            if (SeewoStrokeAlgorithm.TryAppendPoint(_activeStroke, effectivePos, nowMs, pressure))
            {
                _activeStroke.EndDwellMs = 0;
                if (_activeStroke.PenStyle == PenStyle.Laser)
                {
                    // 增量烘焙已稳定前段，仅实时计算最后 28 点尾锋（100% 原始曲线，不降级成直线且 80fps 丝滑）
                    if (nowMs - _lastLaserRenderMs >= 12.0)
                    {
                        _lastLaserRenderMs = nowMs;
                        RenderActiveLaserIncremental();
                    }
                }
                else
                {
                    SeewoStrokeAlgorithm.RebuildStrokeGeometry(_activeStroke, applyTailTaper: true);
                    RenderActiveLayer();
                }
            }
            else if (_activeStroke.RawPoints.Count >= 3 &&
                     _activeStroke.PenStyle is PenStyle.SeewoCalligraphy or PenStyle.Laser)
            {
                double dwell = Math.Max(0, nowMs - _activeStroke.RawPoints[^1].TimestampMs);
                if (dwell > 55.0 && Math.Abs(dwell - _activeStroke.EndDwellMs) >= 35.0)
                {
                    _activeStroke.EndDwellMs = dwell;
                    if (_activeStroke.PenStyle == PenStyle.Laser)
                    {
                        RenderActiveLaserIncremental();
                    }
                    else
                    {
                        SeewoStrokeAlgorithm.RebuildStrokeGeometry(_activeStroke);
                        RenderActiveLayer();
                    }
                }
            }
        }
    }

    private void EndInput()
    {
        _holdShapeTimer.Stop();
        GeometryTools?.ClearSnapFeedback();

        if (_isDraggingAxesRay)
        {
            _isDraggingAxesRay = false;
            if (!_axesClickOrigin.HasValue)
                return;

            double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
            Point origin = _axesClickOrigin.Value;
            double minDrag = 16.0 / zoom;
            double dragDist = Distance(_axesDragStartPos, _axesCurrentDragPos);
            double distFromOrigin = Distance(origin, _axesCurrentDragPos);

            // 第 1 次轻点仅定住原点 O
            if (_axesClickCount == 0 && dragDist < minDrag && distFromOrigin < minDrag)
            {
                RenderAxesClickOverlay(origin);
                return;
            }

            double dx = _axesCurrentDragPos.X - origin.X;
            double dy = _axesCurrentDragPos.Y - origin.Y;
            if (Math.Abs(dx) < minDrag && Math.Abs(dy) < minDrag)
            {
                dx = _axesCurrentDragPos.X - _axesDragStartPos.X;
                dy = _axesCurrentDragPos.Y - _axesDragStartPos.Y;
            }

            double minHalf = Math.Max(32.0 / zoom, 24.0);
            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                if (dx >= 0) _axesHalfRight = Math.Max(minHalf, Math.Abs(dx));
                else _axesHalfLeft = Math.Max(minHalf, Math.Abs(dx));
            }
            else
            {
                if (dy < 0) _axesHalfTop = Math.Max(minHalf, Math.Abs(dy));
                else _axesHalfBottom = Math.Max(minHalf, Math.Abs(dy));
            }

            _axesClickCount++;
            int filledCount = (_axesHalfRight.HasValue ? 1 : 0) +
                              (_axesHalfLeft.HasValue ? 1 : 0) +
                              (_axesHalfTop.HasValue ? 1 : 0) +
                              (_axesHalfBottom.HasValue ? 1 : 0);
            if (filledCount < 4 && _axesClickCount < 4)
            {
                RenderAxesClickOverlay(origin);
                StatusToastRequested?.Invoke(this, $"已定 {filledCount}/4 条半轴 · 请继续从原点拖出其余方向");
                return;
            }

            CommitAxesFromOrigin(origin, zoom);
            return;
        }

        if (_isDraggingThreePointCircle)
        {
            _isDraggingThreePointCircle = false;
            double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
            if (_threePointCirclePts.Count == 2 && Distance(_threePointDragStart, _threePointDragCurrent) >= 10.0 / zoom)
            {
                Point p1 = _threePointCirclePts[0];
                Point p2 = _threePointCirclePts[1];
                Point p3 = _threePointDragCurrent;
                _threePointCirclePts.Clear();
                ClearVisual(_overlayLayer);
                TryCommitThreePointCircle(p1, p2, p3);
                return;
            }

            if (_threePointCirclePts.Count == 2)
                StatusToastRequested?.Invoke(this, "三点圆：已定第 2 点 · 拖动或点击第 3 点确定圆");
            return;
        }

        if (_isDraggingCuboidDepth)
        {
            _isDraggingCuboidDepth = false;
            var cuboid = _pendingCuboidStroke;
            _pendingCuboidStroke = null;
            _activeStroke = null;
            ClearVisual(_activeLayer);
            ClearVisual(_overlayLayer);
            if (cuboid == null)
                return;

            double depthLen = Math.Sqrt(cuboid.CuboidDepthX * cuboid.CuboidDepthX + cuboid.CuboidDepthY * cuboid.CuboidDepthY);
            if (depthLen < 6.0)
            {
                Rect r = new(cuboid.ShapeStart, cuboid.ShapeEnd);
                cuboid.CuboidDepthX = Math.Min(r.Width * 0.30, 80.0);
                cuboid.CuboidDepthY = -Math.Min(r.Height * 0.24, 64.0);
            }
            SeewoStrokeAlgorithm.RebuildShapeGeometry(cuboid);
            CommitCompletedStroke(cuboid, wasMultiTouchConcurrent: false);
            StatusToastRequested?.Invoke(this, "长方体已生成");
            return;
        }

        if (_activeShapeControlIndex >= 0)
        {
            _activeShapeControlIndex = -1;
            if (_isShapeVertexLayerSplit)
            {
                _isShapeVertexLayerSplit = false;
                ClearVisual(_activeLayer);
                SetLassoGpuCaching(false);
                RecomputeSelectionBounds();
                _lastLassoRect = _selectionBounds;
                RenderCommittedLayer();
            }
            RenderLassoOverlay();
            SelectionChanged?.Invoke(this, HasSelection);
            if (_lassoTransformSavedUndo)
                StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_activeLassoHandle != LassoHandle.None)
        {
            Matrix finalM = _lassoTransformCurrentMatrix;
            _activeLassoHandle = LassoHandle.None;
            _lassoTransformCurrentMatrix = Matrix.Identity;
            _lassoTransformInitialBounds = Rect.Empty;
            _activeLassoGpuTransform.Matrix = Matrix.Identity;
            ClearVisual(_activeLayer);
            SetLassoGpuCaching(false);

            bool transformed = !finalM.IsIdentity;
            if (transformed)
            {
                CurrentPage.SaveUndoSnapshot();
                foreach (var s in _selectedStrokes)
                    SeewoStrokeAlgorithm.TransformStroke(s, finalM);
                for (int i = 0; i < _committedLassoLoop.Count; i++)
                    _committedLassoLoop[i] = finalM.Transform(_committedLassoLoop[i]);
                RecomputeSelectionBounds();
                _lastLassoRect = _selectionBounds;
            }

            RenderCommittedLayer();
            RenderLassoOverlay();
            SelectionChanged?.Invoke(this, HasSelection);
            if (transformed)
                StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            bool wasGpuDragging = _isLassoGpuDragActive;
            Vector totalDelta = _lassoDragTotalDelta;
            _isLassoGpuDragActive = false;
            _lassoDragTotalDelta = default;
            _activeLassoGpuTransform.Matrix = Matrix.Identity;
            SetLassoGpuCaching(false);

            if (wasGpuDragging)
            {
                ClearVisual(_activeLayer);
                if (totalDelta.Length > 0.1)
                {
                    for (int i = 0; i < _committedLassoLoop.Count; i++)
                        _committedLassoLoop[i] += totalDelta;
                    if (!_lastLassoRect.IsEmpty)
                        _lastLassoRect.Offset(totalDelta);
                    if (_selectedStrokes.Count > 0)
                    {
                        CurrentPage.SaveUndoSnapshot();
                        foreach (var s in _selectedStrokes)
                            SeewoStrokeAlgorithm.TranslateStroke(s, totalDelta);
                        _selectionMovedOnce = true;
                    }
                }
                RecomputeSelectionBounds();
                if (_selectedStrokes.Count > 0)
                    RenderCommittedLayer();
                RenderLassoOverlay();
            }

            if (_lassoTapCandidate && !_selectionMovedOnce)
            {
                _lassoTapCandidate = false;
                _isLassoBubbleVisible = !_isLassoBubbleVisible;
            }
            SelectionChanged?.Invoke(this, HasSelection);
            if (_selectionMovedOnce && _selectedStrokes.Count > 0)
                StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_isLassoSelecting)
        {
            _isLassoSelecting = false;
            _selectedStrokes.Clear();
            _selectedStrokeSet.Clear();
            _committedLassoLoop.Clear();
            _lastLassoRect = Rect.Empty;
            _isLassoEditBoxActive = false;

            if (IsRectLasso)
            {
                if (_rectLassoCurrent.Width >= 4 && _rectLassoCurrent.Height >= 4)
                {
                    _lastLassoRect = _rectLassoCurrent;
                    var rectGeo = new RectangleGeometry(_lastLassoRect);
                    rectGeo.Freeze();
                    Rect tolerantRect = _lastLassoRect;
                    if (!tolerantRect.IsEmpty)
                        tolerantRect.Inflate(2.0, 2.0);
                    foreach (var s in CurrentPage.Strokes)
                    {
                        if (IsStrokeTouchedByRectFast(s, rectGeo, _lastLassoRect, tolerantRect))
                        {
                            _selectedStrokes.Add(s);
                            _selectedStrokeSet.Add(s);
                        }
                    }
                }
                _rectLassoCurrent = Rect.Empty;
            }
            else if (_lassoLoop.Count >= 3)
            {
                var simplified = SeewoStrokeAlgorithm.SimplifyRdp(_lassoLoop, 3.0);
                if (simplified.Count < 3)
                    simplified = new List<Point>(_lassoLoop);

                Rect loopBounds = Rect.Empty;
                foreach (var pt in simplified)
                    loopBounds.Union(pt);
                // 只要圈到一点即可：细长/很小的套索（例如贴着函数线绕一圈）也进行命中判定。
                if (loopBounds.Width >= 3 && loopBounds.Height >= 3)
                {
                    _lastLassoRect = loopBounds;
                    _committedLassoLoop.AddRange(simplified);

                    var polyGeo = new StreamGeometry { FillRule = FillRule.EvenOdd };
                    using (var ctx = polyGeo.Open())
                    {
                        ctx.BeginFigure(simplified[0], isFilled: true, isClosed: true);
                        for (int i = 1; i < simplified.Count; i++)
                            ctx.LineTo(simplified[i], isStroked: false, isSmoothJoin: false);
                    }
                    polyGeo.Freeze();

                    Rect tolerantBounds = loopBounds;
                    if (!tolerantBounds.IsEmpty)
                        tolerantBounds.Inflate(2.0, 2.0);
                    foreach (var s in CurrentPage.Strokes)
                    {
                        if (IsStrokeTouchedByPolygonFast(s, simplified, polyGeo, loopBounds, tolerantBounds))
                        {
                            _selectedStrokes.Add(s);
                            _selectedStrokeSet.Add(s);
                        }
                    }
                }
            }

            _lassoLoop.Clear();
            RecomputeSelectionBounds();
            // 圈完保持原始套索区域不动（不变框也不自动弹气泡），点住套索区域内任意位置即可打开菜单！
            _isLassoBubbleVisible = false;
            RenderLassoOverlay();
            SelectionChanged?.Invoke(this, HasSelection);
            if (_selectedStrokes.Count > 0)
                StatusToastRequested?.Invoke(this, $"已套中 {_selectedStrokes.Count} 项：拖动移动 · 轻点套索区域打开菜单");
            else if (!_lastLassoRect.IsEmpty)
                StatusToastRequested?.Invoke(this, "已圈选区域：轻点套索区域打开菜单");
            return;
        }

        if (_isLaserDotActive)
        {
            _isLaserDotActive = false;
            ClearVisual(_activeLaserLiveBody);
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
        if (!finished.IsShape && finished.RawPoints.Count > 0)
            finished.EndDwellMs = Math.Max(0, _clock.Elapsed.TotalMilliseconds - finished.RawPoints[^1].TimestampMs);
        if (finished.PenStyle != PenStyle.Laser)
            ClearVisual(_activeLayer);

        // 长方体两步绘制第一步：松手锁定正面矩形，提示第二步滑动定立体深度/宽度
        if (finished.ShapeMode == ToolMode.ShapeCuboid && finished.HasCustomCuboidDepth && _pendingCuboidStroke == null)
        {
            Rect r = new(finished.ShapeStart, finished.ShapeEnd);
            if (r.Width < 6.0 || r.Height < 6.0)
                return;
            finished.ShapeStart = r.TopLeft;
            finished.ShapeEnd = r.BottomRight;
            finished.CuboidDepthX = 0;
            finished.CuboidDepthY = 0;
            SeewoStrokeAlgorithm.RebuildShapeGeometry(finished);
            _pendingCuboidStroke = finished;
            using (var dc = _activeLayer.RenderOpen())
                DrawStroke(dc, finished, 1.0);
            RenderCuboidPendingOverlay(finished, null);
            StatusToastRequested?.Invoke(this, "已定长方体正面 · 第二下滑动确定立体深度/宽度（Esc 取消）");
            return;
        }

        // 智能图形画笔模式：松手时若尚未触发停顿识别，再尝试一次自动识别
        if (ToolMode == ToolMode.AutoShape && !finished.IsShape)
        {
            var autoCfg = new ShapeRecognitionConfig
            {
                Enabled = true,
                RecognizeLine = true,
                RecognizeShapes = true,
                SnapAxis = Settings.ShapeRecognition.SnapAxis,
                Sensitivity = Math.Max(Settings.ShapeRecognition.Sensitivity, 1.18)
            };
            if (SeewoStrokeAlgorithm.TryRecognizeShape(finished, autoCfg, out string recognizedLabel))
            {
                if (finished.ShapeMode is ToolMode.ShapeLine or ToolMode.ShapeDashedLine or ToolMode.ShapeArrow or ToolMode.ShapeDoubleArrow)
                {
                    bool allowSnap = Settings.EnableEndpointSnap || Settings.EnablePenEndpointSnap;
                    finished.ShapeStart = SnapToAnyEndpoint(finished.ShapeStart, finished, allowSnap, out _);
                    finished.ShapeEnd = SnapToAnyEndpoint(finished.ShapeEnd, finished, allowSnap, out _);
                    SeewoStrokeAlgorithm.RebuildShapeGeometry(finished);
                }
                StatusToastRequested?.Invoke(this, $"智能图形：{recognizedLabel}");
            }
        }
        else if (Settings.EnablePenEndpointSnap && !finished.IsShape &&
                 finished.PenStyle != PenStyle.Laser && finished.PenStyle != PenStyle.Highlighter &&
                 finished.PenStyle != PenStyle.Tape && finished.RawPoints.Count >= 2 &&
                 Distance(finished.RawPoints[0].Position, finished.RawPoints[^1].Position) > 6.0)
        {
            Point snappedEnd = SnapToAnyEndpoint(finished.RawPoints[^1].Position, finished, true, out bool didSnap);
            if (didSnap)
            {
                SeewoStrokeAlgorithm.TryAppendPoint(finished, snappedEnd, _clock.Elapsed.TotalMilliseconds + 1.0, 0.5);
                SeewoStrokeAlgorithm.RebuildStrokeGeometry(finished);
            }
        }

        if (!HasSelection && !IsPickingAxesOrigin)
            ClearVisual(_overlayLayer);

        if (finished.PenStyle == PenStyle.Laser)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            foreach (var existing in _laserTrails)
            {
                existing.CreatedAtMs = now;
                if (existing.HaloVisual.Opacity < 0.999)
                {
                    existing.HaloVisual.Opacity = 1.0;
                    existing.BodyVisual.Opacity = 1.0;
                    existing.CoreVisual.Opacity = 1.0;
                }
            }

            // 抬笔后直接将已烘焙前段 + 最终收锋尾段转移至淡出层，零全笔重算、零跳变
            finished.IsFinalized = true;
            double laserSpread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
            double laserIntensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
            double laserBaseW = Math.Max(1.2, finished.BaseThickness);
            double laserHaloScale = Math.Clamp(1.42 + laserSpread * 0.14, 1.50, 2.05);
            double laserCoreScale = Math.Clamp(0.34 + (laserBaseW - 3.0) * 0.006, 0.30, 0.42);
            EnsureLaserResources(finished.Color, finished.BaseThickness, laserIntensity, laserSpread);

            var haloContainer = new ContainerVisual();
            var bodyContainer = new ContainerVisual();
            var coreContainer = new ContainerVisual();

            if (!finished.IsShape)
            {
                const int overlap = 3;
                int tailStart = Math.Max(0, _laserBakedRawEnd - overlap);
                int count = finished.RawPoints.Count - tailStart;
                var tailSlice = finished.RawPoints.GetRange(tailStart, Math.Max(0, count));

                // 转移已烘焙前段
                while (_activeLaserBakedHalo.Children.Count > 0)
                {
                    var v = _activeLaserBakedHalo.Children[0];
                    _activeLaserBakedHalo.Children.RemoveAt(0);
                    haloContainer.Children.Add(v);
                }
                while (_activeLaserBakedBody.Children.Count > 0)
                {
                    var v = _activeLaserBakedBody.Children[0];
                    _activeLaserBakedBody.Children.RemoveAt(0);
                    bodyContainer.Children.Add(v);
                }
                while (_activeLaserBakedCore.Children.Count > 0)
                {
                    var v = _activeLaserBakedCore.Children[0];
                    _activeLaserBakedCore.Children.RemoveAt(0);
                    coreContainer.Children.Add(v);
                }

                // 仅烘焙最后活跃尾锋段
                if (tailSlice.Count > 0)
                {
                    SeewoStrokeAlgorithm.BuildLaserSegmentTripleGeometries(
                        tailSlice, finished, laserHaloScale, laserCoreScale,
                        applyStartTaper: tailStart == 0, applyTailTaper: true,
                        out var hTail, out var bTail, out var cTail);
                    if (laserIntensity > 0.01 && hTail != null)
                    {
                        var hv = new DrawingVisual();
                        using (var dc = hv.RenderOpen()) dc.DrawGeometry(_cachedLaserHaloBrush, null, hTail);
                        haloContainer.Children.Add(hv);
                    }
                    if (bTail != null)
                    {
                        var bv = new DrawingVisual();
                        using (var dc = bv.RenderOpen()) dc.DrawGeometry(_cachedLaserMainBrush, null, bTail);
                        bodyContainer.Children.Add(bv);
                    }
                    if (cTail != null)
                    {
                        var cv = new DrawingVisual();
                        using (var dc = cv.RenderOpen()) dc.DrawGeometry(_cachedLaserCoreBrush, null, cTail);
                        coreContainer.Children.Add(cv);
                    }
                }
            }
            else
            {
                SeewoStrokeAlgorithm.FinalizeStroke(finished);
                var hv = new DrawingVisual();
                using (var hdc = hv.RenderOpen()) DrawLaserStrokeHalo(hdc, finished, trimCoreTail: true);
                haloContainer.Children.Add(hv);
                var bv = new DrawingVisual();
                using (var bdc = bv.RenderOpen()) DrawLaserStrokeBody(bdc, finished, trimCoreTail: true, includeHalo: false);
                bodyContainer.Children.Add(bv);
                var cv = new DrawingVisual();
                using (var cdc = cv.RenderOpen()) DrawLaserStrokeCore(cdc, finished, trimCoreTail: true);
                coreContainer.Children.Add(cv);
            }

            ClearActiveLaserVisuals();

            if (_laserHaloBlurEffect.Radius > 0.1)
            {
                var trailBlur = new BlurEffect
                {
                    Radius = _laserHaloBlurEffect.Radius,
                    KernelType = KernelType.Box,
                    RenderingBias = RenderingBias.Performance
                };
                trailBlur.Freeze();
                haloContainer.Effect = trailBlur;
            }
            haloContainer.CacheMode = new BitmapCache { RenderAtScale = 0.5 };

            while (_laserTrails.Count >= MaxLaserTrails)
            {
                var oldest = _laserTrails[0];
                _laserTrailHaloLayer.Children.Remove(oldest.HaloVisual);
                _laserTrailBodyLayer.Children.Remove(oldest.BodyVisual);
                _laserTrailCoreLayer.Children.Remove(oldest.CoreVisual);
                _laserTrails.RemoveAt(0);
            }

            _laserTrailHaloLayer.Children.Add(haloContainer);
            _laserTrailBodyLayer.Children.Add(bodyContainer);
            _laserTrailCoreLayer.Children.Add(coreContainer);

            double fadeMs = Math.Clamp(Settings.Laser.FadeDurationMs, 400, 4000);
            double holdMs = Math.Clamp(fadeMs * 0.45, 450, 900);
            _laserTrails.Add(new LaserTrail
            {
                Stroke = finished,
                HaloVisual = haloContainer,
                BodyVisual = bodyContainer,
                CoreVisual = coreContainer,
                CreatedAtMs = now,
                HoldDurationMs = holdMs,
                FadeDurationMs = fadeMs
            });

            if (!_laserTimer.IsEnabled)
                _laserTimer.Start();
            return;
        }

        if (finished.ShapeMode == ToolMode.ShapeCenterCircle)
        {
            double radius = Distance(finished.ShapeStart, finished.ShapeEnd);
            if (radius < 2.0)
            {
                RenderActiveLayer();
                return;
            }
            Point center = finished.ShapeStart;
            finished.ShapeMode = ToolMode.ShapeEllipse;
            finished.ShapeStart = new Point(center.X - radius, center.Y - radius);
            finished.ShapeEnd = new Point(center.X + radius, center.Y + radius);
            finished.IsRecognizedPerfectCircle = true;
            finished.ShowCircleCenterO = true;
            SeewoStrokeAlgorithm.RebuildShapeGeometry(finished);
        }

        CommitCompletedStroke(finished, wasMultiTouchConcurrent: false);
    }

    private void RenderCenterCircleRadiusOverlay(Point center, Point edge)
    {
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        var dashPen = new Pen(_lassoAccentBrush, 1.5 / zoom) { DashStyle = new DashStyle(new[] { 5.0, 4.0 }, 0) };
        dashPen.Freeze();
        using var dc = _overlayLayer.RenderOpen();
        dc.DrawLine(dashPen, center, edge);
        dc.DrawEllipse(_lassoAccentBrush, null, center, 4.2 / zoom, 4.2 / zoom);
        dc.DrawEllipse(_lassoAccentBrush, null, edge, 3.2 / zoom, 3.2 / zoom);
    }

    private void CommitAxesFromOrigin(Point origin, double zoom)
    {
        double sum = 0;
        int cnt = 0;
        if (_axesHalfLeft.HasValue) { sum += _axesHalfLeft.Value; cnt++; }
        if (_axesHalfRight.HasValue) { sum += _axesHalfRight.Value; cnt++; }
        if (_axesHalfTop.HasValue) { sum += _axesHalfTop.Value; cnt++; }
        if (_axesHalfBottom.HasValue) { sum += _axesHalfBottom.Value; cnt++; }
        double fallback = Math.Max(60.0 / zoom, cnt > 0 ? sum / cnt : 120.0 / zoom);

        double l = _axesHalfLeft ?? _axesHalfRight ?? fallback;
        double r = _axesHalfRight ?? _axesHalfLeft ?? fallback;
        double t = _axesHalfTop ?? _axesHalfBottom ?? fallback;
        double b = _axesHalfBottom ?? _axesHalfTop ?? fallback;

        _axesClickOrigin = null;
        _axesHalfRight = _axesHalfLeft = _axesHalfTop = _axesHalfBottom = null;
        _axesClickCount = 0;
        ClearVisual(_overlayLayer);

        Rect rect = new(origin.X - l, origin.Y - t, l + r, t + b);
        var axesStroke = new InkStrokeData
        {
            Color = PenColor,
            BaseThickness = GetEffectivePenThickness(),
            PenStyle = PenStyle.Ballpoint,
            ShapeMode = ToolMode.ShapeAxes,
            ShapeStart = rect.TopLeft,
            ShapeEnd = rect.BottomRight,
            AxesOriginRatioX = l / Math.Max(1.0, l + r),
            AxesOriginRatioY = t / Math.Max(1.0, t + b),
            ShowCircleCenterO = true,
            ShowAxesPositiveDirection = true,
            AxesTickMode = AxesTickMode.None,
            AxesPxPerUnit = Math.Clamp(Math.Min(l + r, t + b) / 10.0, 24.0, 64.0),
            CurveConfig = Settings.Brush.Clone(),
            IsFinalized = true
        };
        SeewoStrokeAlgorithm.RebuildShapeGeometry(axesStroke);
        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.Add(axesStroke);
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
        StatusToastRequested?.Invoke(this, "坐标系已生成（原点 O 与四向轴长已锁定）");
    }

    private void TryCommitThreePointCircle(Point p1, Point p2, Point p3)
    {
        if (!SeewoStrokeAlgorithm.TryComputeCircumcircle(p1, p2, p3, out Point center, out double radius))
        {
            StatusToastRequested?.Invoke(this, "三点共线或过于接近，无法确定圆");
            return;
        }

        var circle = new InkStrokeData
        {
            Color = PenColor,
            BaseThickness = GetEffectivePenThickness(),
            PenStyle = PenStyle.Ballpoint,
            ShapeMode = ToolMode.ShapeEllipse,
            HighlighterAlpha = (byte)Math.Clamp(Settings.HighlighterOpacity * 255, 40, 225),
            CurveConfig = Settings.Brush.Clone(),
            ShapeStart = new Point(center.X - radius, center.Y - radius),
            ShapeEnd = new Point(center.X + radius, center.Y + radius),
            IsRecognizedPerfectCircle = true,
            ShowCircleCenterO = true
        };
        SeewoStrokeAlgorithm.RebuildShapeGeometry(circle);
        CommitCompletedStroke(circle, wasMultiTouchConcurrent: false);
    }

    private void RenderCuboidPendingOverlay(InkStrokeData cuboid, Point? dragPos)
    {
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        Rect r = new(cuboid.ShapeStart, cuboid.ShapeEnd);
        using var dc = _overlayLayer.RenderOpen();

        Point[] corners = [r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft];
        foreach (var c in corners)
            dc.DrawEllipse(_lassoAccentBrush, _lassoHandlePen, c, 4.4 / zoom, 4.4 / zoom);

        if (dragPos.HasValue)
        {
            var dashPen = new Pen(_lassoAccentBrush, 1.5 / zoom)
            {
                DashStyle = new DashStyle(new[] { 6.0, 4.0 }, 0)
            };
            dashPen.Freeze();
            dc.DrawLine(dashPen, _cuboidDepthDragStart, dragPos.Value);
            dc.DrawEllipse(_lassoAccentBrush, null, dragPos.Value, 3.8 / zoom, 3.8 / zoom);
        }
    }

    private void RenderThreePointCircleOverlay(Point cursorPos)
    {
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        var dashPen = new Pen(_lassoAccentBrush, 1.6 / zoom) { DashStyle = new DashStyle(new[] { 6.0, 4.0 }, 0) };
        dashPen.Freeze();
        using var dc = _overlayLayer.RenderOpen();

        if (_threePointCirclePts.Count >= 2)
        {
            dc.DrawLine(dashPen, _threePointCirclePts[0], _threePointCirclePts[1]);
            if (SeewoStrokeAlgorithm.TryComputeCircumcircle(_threePointCirclePts[0], _threePointCirclePts[1], cursorPos, out Point center, out double r))
            {
                var previewPen = new Pen(new SolidColorBrush(Color.FromArgb(200, PenColor.R, PenColor.G, PenColor.B)), Math.Max(1.0, PenThickness))
                {
                    DashStyle = new DashStyle(new[] { 5.0, 4.0 }, 0)
                };
                previewPen.Freeze();
                dc.DrawEllipse(null, previewPen, center, r, r);
                dc.DrawEllipse(_lassoAccentBrush, null, center, 3.6 / zoom, 3.6 / zoom);
            }
        }

        for (int i = 0; i < _threePointCirclePts.Count; i++)
        {
            Point pt = _threePointCirclePts[i];
            dc.DrawEllipse(_lassoAccentBrush, _lassoHandlePen, pt, 5.5 / zoom, 5.5 / zoom);
            var ft = new FormattedText(
                (i + 1).ToString(),
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                CircleMathTypeface,
                12.0 / zoom,
                _lassoAccentBrush,
                1.0);
            dc.DrawText(ft, new Point(pt.X + 8.0 / zoom, pt.Y - 14.0 / zoom));
        }
    }

    private void RenderAxesClickOverlay(Point cursorPos)
    {
        if (!_axesClickOrigin.HasValue)
            return;

        Point origin = _axesClickOrigin.Value;
        double zoom = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        var solidPen = new Pen(new SolidColorBrush(Color.FromArgb(230, PenColor.R, PenColor.G, PenColor.B)), Math.Max(1.5, PenThickness * 0.75))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        solidPen.Freeze();

        var dashPen = new Pen(_lassoAccentBrush, 1.6 / zoom)
        {
            DashStyle = new DashStyle(new[] { 6.0, 4.0 }, 0)
        };
        dashPen.Freeze();

        using var dc = _overlayLayer.RenderOpen();

        if (_axesHalfRight.HasValue)
            dc.DrawLine(solidPen, origin, new Point(origin.X + _axesHalfRight.Value, origin.Y));
        if (_axesHalfLeft.HasValue)
            dc.DrawLine(solidPen, origin, new Point(origin.X - _axesHalfLeft.Value, origin.Y));
        if (_axesHalfTop.HasValue)
            dc.DrawLine(solidPen, origin, new Point(origin.X, origin.Y - _axesHalfTop.Value));
        if (_axesHalfBottom.HasValue)
            dc.DrawLine(solidPen, origin, new Point(origin.X, origin.Y + _axesHalfBottom.Value));

        double dx = cursorPos.X - origin.X;
        double dy = cursorPos.Y - origin.Y;
        if (Math.Abs(dx) > 4.0 || Math.Abs(dy) > 4.0)
        {
            Point proj = Math.Abs(dx) >= Math.Abs(dy)
                ? new Point(cursorPos.X, origin.Y)
                : new Point(origin.X, cursorPos.Y);
            dc.DrawLine(dashPen, origin, proj);
            dc.DrawEllipse(_lassoAccentBrush, null, proj, 4.2 / zoom, 4.2 / zoom);
        }

        dc.DrawEllipse(_lassoAccentBrush, _lassoHandlePen, origin, 5.5 / zoom, 5.5 / zoom);
        var ftO = new FormattedText(
            "O",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            CircleMathTypeface,
            13.0 / zoom,
            _lassoAccentBrush,
            1.0);
        dc.DrawText(ftO, new Point(origin.X - ftO.Width - 8.0 / zoom, origin.Y + 4.0 / zoom));
    }

    private bool ShouldDiscardFragmentStroke(InkStrokeData finished, bool wasMultiTouchConcurrent)
    {
        if (finished.IsShape || finished.RawPoints.Count == 0)
            return false;
        if (finished.PenStyle is not (PenStyle.SeewoCalligraphy or PenStyle.Ballpoint))
            return false;

        double arcLen = 0.0;
        for (int i = 1; i < finished.RawPoints.Count; i++)
            arcLen += Distance(finished.RawPoints[i - 1].Position, finished.RawPoints[i].Position);

        double durationMs = Math.Max(0.0, finished.RawPoints[^1].TimestampMs - finished.RawPoints[0].TimestampMs)
                            + Math.Max(0.0, finished.EndDwellMs);

        if (arcLen < 3.0 && durationMs < 48.0)
            return true;
        if (wasMultiTouchConcurrent && arcLen < 6.0 && durationMs < 95.0)
            return true;

        double nowMs = _clock.Elapsed.TotalMilliseconds;
        if (finished.RawPoints.Count <= 2 &&
            arcLen < 4.5 &&
            (nowMs - _lastCommittedStrokeEndMs) < 110.0 &&
            Distance(finished.RawPoints[0].Position, _lastCommittedStrokeEndPos) < 42.0)
        {
            return true;
        }

        return false;
    }

    private void CommitCompletedStroke(InkStrokeData finished, bool wasMultiTouchConcurrent = false)
    {
        if (ShouldDiscardFragmentStroke(finished, wasMultiTouchConcurrent))
        {
            RenderActiveLayer();
            return;
        }

        SeewoStrokeAlgorithm.FinalizeStroke(finished);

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
                        RenderActiveLayer();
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
                RenderActiveLayer();
                StateChanged?.Invoke(this, EventArgs.Empty);
                StatusToastRequested?.Invoke(this, $"已涂抹清除 {targets.Count} 条笔迹");
                return;
            }
        }

        CurrentPage.SaveUndoSnapshot();
        CurrentPage.Strokes.Add(finished);
        if (!finished.IsShape && finished.RawPoints.Count > 0 && finished.PenStyle is PenStyle.SeewoCalligraphy or PenStyle.Ballpoint)
        {
            _lastCommittedStrokeEndMs = _clock.Elapsed.TotalMilliseconds;
            _lastCommittedStrokeEndPos = finished.RawPoints[^1].Position;
        }
        RenderCommittedLayer();
        RenderActiveLayer();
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
        double effectiveRadius = Math.Max(3.0, radius);

        if (Settings.EraserMode == EraserMode.VectorSplit || _isPalmErasing)
        {
            var copy = new List<InkStrokeData>(CurrentPage.Strokes);
            bool useRect = Settings.EraserShape == EraserShape.Rectangle && !_isPalmErasing;
            if (SeewoStrokeAlgorithm.ApplyVectorSplitErase(copy, p0, p1, effectiveRadius, isRectangular: useRect))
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
            // 整笔擦除：无面积点选命中，碰到哪一笔直接移除整笔
            double pointRadius = Math.Max(1.5, 2.0 / Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor));
            for (int i = CurrentPage.Strokes.Count - 1; i >= 0; i--)
            {
                if (SeewoStrokeAlgorithm.HitTestStrokeSegment(CurrentPage.Strokes[i], p0, p1, pointRadius))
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

    #region Rendering

    private void RenderCommittedLayer()
    {
        using var dc = _committedLayer.RenderOpen();
        foreach (var stroke in CurrentPage.Strokes)
            DrawStroke(dc, stroke, 1.0);
    }

    private void RenderCommittedLayerExcluding(HashSet<InkStrokeData> excluded)
    {
        using var dc = _committedLayer.RenderOpen();
        foreach (var stroke in CurrentPage.Strokes)
        {
            if (!excluded.Contains(stroke))
                DrawStroke(dc, stroke, 1.0);
        }
    }

    private void RenderSelectedStrokesToActiveLayer()
    {
        using var dc = _activeLayer.RenderOpen();
        foreach (var stroke in _selectedStrokes)
            DrawStroke(dc, stroke, 1.0);
    }

    private void RenderActiveLayer()
    {
        if (_activeStroke != null && _activeStroke.PenStyle == PenStyle.Laser)
        {
            RenderActiveLaserLayer();
            return;
        }

        using var dc = _activeLayer.RenderOpen();
        if (_activeStroke != null)
            DrawStroke(dc, _activeStroke, 1.0);
        foreach (var s in _multiTouchStrokes.Values)
            DrawStroke(dc, s, 1.0);
    }

    private void OnLaserTick(object? sender, EventArgs e)
    {
        bool isWritingLaser = _isDrawing && _activeStroke != null && _activeStroke.PenStyle == PenStyle.Laser;
        if (isWritingLaser)
        {
            _laserTimer.Stop();
            return;
        }

        double now = _clock.Elapsed.TotalMilliseconds;
        for (int i = _laserTrails.Count - 1; i >= 0; i--)
        {
            var trail = _laserTrails[i];
            double elapsed = now - trail.CreatedAtMs;
            if (elapsed < trail.HoldDurationMs)
            {
                if (trail.HaloVisual.Opacity < 0.999)
                {
                    trail.HaloVisual.Opacity = 1.0;
                    trail.BodyVisual.Opacity = 1.0;
                    trail.CoreVisual.Opacity = 1.0;
                }
                continue;
            }

            double alpha = Math.Clamp(1.0 - ((elapsed - trail.HoldDurationMs) / trail.FadeDurationMs), 0.0, 1.0);
            if (alpha <= 0.005)
            {
                _laserTrailHaloLayer.Children.Remove(trail.HaloVisual);
                _laserTrailBodyLayer.Children.Remove(trail.BodyVisual);
                _laserTrailCoreLayer.Children.Remove(trail.CoreVisual);
                _laserTrails.RemoveAt(i);
            }
            else
            {
                // 纯属性改 Opacity（零 RenderOpen、零几何重建、零 Brush/Pen 分配，丝滑淡出）
                trail.HaloVisual.Opacity = alpha;
                trail.BodyVisual.Opacity = alpha;
                trail.CoreVisual.Opacity = alpha;
            }
        }

        if (_laserTrails.Count == 0 && !_isLaserDotActive)
            _laserTimer.Stop();
    }

    private void EnsureLaserResources(Color c, double thickness, double intensity, double spread)
    {
        double baseW = Math.Max(1.2, thickness);
        var key = (c, Math.Round(baseW, 2), Math.Round(intensity, 2), Math.Round(spread, 2));
        if (_cachedLaserMainBrush != null && _cachedLaserCoreBrush != null && _cachedLaserKey == key)
            return;

        _cachedLaserKey = key;

        double eff = intensity > 0.01 ? Math.Max(intensity, 0.72) : 0.0;
        double blurRadius = intensity > 0.01 ? Math.Clamp(baseW * (1.05 + spread * 0.45), 6.0, 18.0) : 0.0;
        if (Math.Abs(_laserHaloBlurEffect.Radius - blurRadius) > 0.1)
            _laserHaloBlurEffect.Radius = blurRadius;
        if (Math.Abs(_activeLaserHaloBlurEffect.Radius - blurRadius) > 0.1)
            _activeLaserHaloBlurEffect.Radius = blurRadius;

        var haloBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(255 * eff, 0, 255), c.R, c.G, c.B));
        haloBrush.Freeze();
        _cachedLaserHaloBrush = haloBrush;
        _cachedLaserHaloExpandPen = new Pen(haloBrush, Math.Max(1.0, baseW * (0.42 + spread * 0.16)))
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        _cachedLaserHaloExpandPen.Freeze();
        _cachedLaserOuterPen = new Pen(haloBrush, baseW * (1.28 + spread * 0.25))
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        _cachedLaserOuterPen.Freeze();

        _cachedLaserMainBrush = new SolidColorBrush(c);
        _cachedLaserMainBrush.Freeze();

        _cachedLaserBodyPen = new Pen(_cachedLaserMainBrush, baseW * 0.96)
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        _cachedLaserBodyPen.Freeze();

        var coreBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        coreBrush.Freeze();
        _cachedLaserCoreBrush = coreBrush;

        double coreScale = Math.Clamp(0.34 + (baseW - 3.0) * 0.006, 0.30, 0.42);
        _cachedLaserCorePen = new Pen(coreBrush, Math.Max(0.40, baseW * coreScale))
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        _cachedLaserCorePen.Freeze();

        var dotBrush = new RadialGradientBrush
        {
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Colors.White, 0.0),
                new GradientStop(Color.FromArgb(255, c.R, c.G, c.B), 0.32),
                new GradientStop(Color.FromArgb((byte)(185 * intensity), c.R, c.G, c.B), 0.65),
                new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0)
            }
        };
        dotBrush.Freeze();
        _cachedLaserDotBrush = dotBrush;
    }

    private void ClearActiveLaserVisuals()
    {
        _activeLaserBakedHalo.Children.Clear();
        _activeLaserBakedBody.Children.Clear();
        _activeLaserBakedCore.Children.Clear();
        _laserBakedRawEnd = 0;
        ClearVisual(_activeLaserLiveHalo);
        ClearVisual(_activeLaserLiveBody);
        ClearVisual(_activeLaserLiveCore);
    }

    private void RenderActiveLaserIncremental()
    {
        if (!_isDrawing || _activeStroke == null || _activeStroke.PenStyle != PenStyle.Laser)
            return;

        if (_activeStroke.IsShape)
        {
            RenderActiveLaserLayer();
            return;
        }

        int total = _activeStroke.RawPoints.Count;
        if (total == 0)
            return;

        double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
        EnsureLaserResources(_activeStroke.Color, _activeStroke.BaseThickness, intensity, spread);

        double baseW = Math.Max(1.2, _activeStroke.BaseThickness);
        double haloScale = Math.Clamp(1.42 + spread * 0.14, 1.50, 2.05);
        double coreScale = Math.Clamp(0.34 + (baseW - 3.0) * 0.006, 0.30, 0.42);

        const int liveTailWindow = 28;
        const int bakeChunkSize = 16;
        const int overlap = 3;

        // 将已稳定的前段以原始全精度曲线增量烘焙，与活跃尾段保留 3 点重叠，既不重算也不脱离
        while (total - _laserBakedRawEnd >= liveTailWindow + bakeChunkSize)
        {
            int newBakeEnd = total - liveTailWindow;
            int sliceStart = Math.Max(0, _laserBakedRawEnd - overlap);
            int chunkLen = newBakeEnd - sliceStart;
            if (chunkLen < 2)
                break;

            var chunkSlice = _activeStroke.RawPoints.GetRange(sliceStart, chunkLen);
            SeewoStrokeAlgorithm.BuildLaserSegmentTripleGeometries(
                chunkSlice, _activeStroke, haloScale, coreScale,
                applyStartTaper: sliceStart == 0, applyTailTaper: false,
                out var hChunk, out var bChunk, out var cChunk);

            if (intensity > 0.01 && hChunk != null)
            {
                var hv = new DrawingVisual();
                using (var dc = hv.RenderOpen()) dc.DrawGeometry(_cachedLaserHaloBrush, null, hChunk);
                _activeLaserBakedHalo.Children.Add(hv);
            }
            if (bChunk != null)
            {
                var bv = new DrawingVisual();
                using (var dc = bv.RenderOpen()) dc.DrawGeometry(_cachedLaserMainBrush, null, bChunk);
                _activeLaserBakedBody.Children.Add(bv);
            }
            if (cChunk != null)
            {
                var cv = new DrawingVisual();
                using (var dc = cv.RenderOpen()) dc.DrawGeometry(_cachedLaserCoreBrush, null, cChunk);
                _activeLaserBakedCore.Children.Add(cv);
            }
            _laserBakedRawEnd = newBakeEnd;
        }

        // 仅实时计算当前最后 ~28–44 点活跃笔锋段，三层（光晕/主笔/白芯）实时出锋且恒定 O(1) 耗时
        int tailStart = Math.Max(0, _laserBakedRawEnd - overlap);
        var tailSlice = _activeStroke.RawPoints.GetRange(tailStart, total - tailStart);
        SeewoStrokeAlgorithm.BuildLaserSegmentTripleGeometries(
            tailSlice, _activeStroke, haloScale, coreScale,
            applyStartTaper: tailStart == 0, applyTailTaper: true,
            out var hTail, out var bTail, out var cTail);

        using (var hdc = _activeLaserLiveHalo.RenderOpen())
        {
            if (intensity > 0.01 && hTail != null)
                hdc.DrawGeometry(_cachedLaserHaloBrush, null, hTail);
        }

        using (var bdc = _activeLaserLiveBody.RenderOpen())
        {
            if (bTail != null)
                bdc.DrawGeometry(_cachedLaserMainBrush, null, bTail);
        }

        using (var cdc = _activeLaserLiveCore.RenderOpen())
        {
            if (cTail != null)
                cdc.DrawGeometry(_cachedLaserCoreBrush, null, cTail);
        }
    }

    private void RenderActiveLaserLayer()
    {
        bool isWritingLaser = _isDrawing && _activeStroke != null && _activeStroke.PenStyle == PenStyle.Laser;
        using (var hdc = _activeLaserLiveHalo.RenderOpen())
        {
            if (isWritingLaser && _activeStroke != null)
                DrawLaserStrokeHalo(hdc, _activeStroke, trimCoreTail: true);
        }

        using (var bdc = _activeLaserLiveBody.RenderOpen())
        {
            if (isWritingLaser && _activeStroke != null)
                DrawLaserStrokeBody(bdc, _activeStroke, trimCoreTail: true, includeHalo: false);

            if (_isLaserDotActive)
            {
                double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
                double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
                EnsureLaserResources(PenColor, PenThickness, intensity, spread);
                double r = Math.Max(PenThickness * 1.1, 6.0);
                double radius = r * (1.2 + spread * 1.1);
                bdc.DrawEllipse(_cachedLaserDotBrush, null, _laserDotPos, radius, radius);
            }
        }

        using (var cdc = _activeLaserLiveCore.RenderOpen())
        {
            if (isWritingLaser && _activeStroke != null)
                DrawLaserStrokeCore(cdc, _activeStroke, trimCoreTail: true);
        }
    }

    private void DrawLaserStroke(DrawingContext dc, InkStrokeData stroke)
    {
        DrawLaserStrokeHalo(dc, stroke, trimCoreTail: true);
        DrawLaserStrokeBody(dc, stroke, trimCoreTail: true, includeHalo: false);
        DrawLaserStrokeCore(dc, stroke, trimCoreTail: true);
    }

    private static Geometry? GetUnifiedLaserCenterGeometry(InkStrokeData stroke)
    {
        if (stroke.IsShape)
            return stroke.CachedGeometry;

        var pts = stroke.SmoothedPoints.Count >= 1 ? stroke.SmoothedPoints : stroke.RawPoints;
        if (pts.Count == 0)
            return null;

        return BuildSmoothCenterGeometry(pts);
    }

    private static void EnsureLaserCalligraphicGeometries(InkStrokeData stroke, double spread)
    {
        var pts = stroke.SmoothedPoints.Count >= 1 ? stroke.SmoothedPoints : stroke.RawPoints;
        if (pts.Count == 0)
            return;

        if (stroke.CachedLaserOuterHaloGeometry != null &&
            stroke.CachedLaserCoreGeometry != null &&
            stroke.CachedLaserCorePointCount == pts.Count)
            return;

        double baseW = Math.Max(1.2, stroke.BaseThickness);
        double haloScale = Math.Clamp(1.42 + spread * 0.14, 1.50, 2.05);
        double coreScale = Math.Clamp(0.34 + (baseW - 3.0) * 0.006, 0.30, 0.42);

        double minHaloFloor = Math.Clamp(baseW * 0.06, 0.14, 0.42);
        double minCoreFloor = Math.Clamp(baseW * 0.020, 0.04, 0.18);

        int outlinePasses = stroke.CurveConfig.StabilityPercent < 5.0
            ? 0
            : Math.Clamp((int)Math.Round(stroke.CurveConfig.OutlineSmoothPasses * (0.45 + Math.Clamp(stroke.CurveConfig.StabilityPercent, 0.0, 100.0) / 100.0 * 0.85)), 0, 5);

        stroke.CachedLaserOuterHaloGeometry = SeewoStrokeAlgorithm.BuildScaledCalligraphyGeometry(pts, haloScale, minHaloFloor, outlinePasses);
        stroke.CachedLaserCoreGeometry = SeewoStrokeAlgorithm.BuildScaledCalligraphyGeometry(pts, coreScale, minCoreFloor, outlinePasses);
        stroke.CachedLaserCorePointCount = pts.Count;
    }

    private void DrawLaserStrokeHalo(DrawingContext dc, InkStrokeData stroke, bool trimCoreTail)
    {
        double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
        if (intensity <= 0.01) return;

        double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
        EnsureLaserResources(stroke.Color, stroke.BaseThickness, intensity, spread);

        if (stroke.IsShape)
        {
            Geometry? geo = GetUnifiedLaserCenterGeometry(stroke);
            if (geo != null)
                dc.DrawGeometry(null, _cachedLaserOuterPen, geo);
            return;
        }

        if (stroke.CachedLaserOuterHaloGeometry == null)
        {
            double baseW = Math.Max(1.2, stroke.BaseThickness);
            double haloScale = Math.Clamp(1.42 + spread * 0.14, 1.50, 2.05);
            double coreScale = Math.Clamp(0.34 + (baseW - 3.0) * 0.006, 0.30, 0.42);
            SeewoStrokeAlgorithm.BuildLaserTripleGeometries(stroke, haloScale, coreScale, applyTailTaper: true);
        }

        if (stroke.CachedLaserOuterHaloGeometry != null)
            dc.DrawGeometry(_cachedLaserHaloBrush, null, stroke.CachedLaserOuterHaloGeometry);
    }

    private void DrawLaserStrokeBody(DrawingContext dc, InkStrokeData stroke, bool trimCoreTail, bool includeHalo = true)
    {
        double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
        EnsureLaserResources(stroke.Color, stroke.BaseThickness, intensity, spread);

        if (includeHalo)
        {
            DrawLaserStrokeHalo(dc, stroke, trimCoreTail);
        }

        if (stroke.IsShape)
        {
            if (stroke.CachedGeometry != null)
                dc.DrawGeometry(null, _cachedLaserBodyPen, stroke.CachedGeometry);
            return;
        }

        if (stroke.CachedGeometry == null)
            SeewoStrokeAlgorithm.RebuildStrokeGeometry(stroke, applyTailTaper: true);

        if (stroke.CachedGeometry != null)
            dc.DrawGeometry(_cachedLaserMainBrush, null, stroke.CachedGeometry);
    }

    private void DrawLaserStrokeCore(DrawingContext dc, InkStrokeData stroke, bool trimCoreTail)
    {
        double intensity = Math.Clamp(Settings.Laser.HaloIntensity, 0.0, 1.0);
        double spread = Math.Clamp(Settings.Laser.HaloSpread, 0.5, 4.0);
        EnsureLaserResources(stroke.Color, stroke.BaseThickness, intensity, spread);

        if (stroke.IsShape)
        {
            if (stroke.CachedGeometry != null)
                dc.DrawGeometry(null, _cachedLaserCorePen, stroke.CachedGeometry);
            return;
        }

        if (stroke.CachedLaserCoreGeometry == null)
        {
            double baseW = Math.Max(1.2, stroke.BaseThickness);
            double haloScale = Math.Clamp(1.42 + spread * 0.14, 1.50, 2.05);
            double coreScale = Math.Clamp(0.34 + (baseW - 3.0) * 0.006, 0.30, 0.42);
            SeewoStrokeAlgorithm.BuildLaserTripleGeometries(stroke, haloScale, coreScale, applyTailTaper: true);
        }
        if (stroke.CachedLaserCoreGeometry != null)
            dc.DrawGeometry(_cachedLaserCoreBrush, null, stroke.CachedLaserCoreGeometry);
    }

    private static Geometry? BuildSmoothCenterGeometry(List<InkSamplePoint> pts)
    {
        int n = pts.Count;
        if (n == 0)
            return null;

        if (n == 1)
        {
            var pt = pts[0].Position;
            var dotGeo = new StreamGeometry();
            using (var ctx = dotGeo.Open())
            {
                ctx.BeginFigure(pt, false, false);
                ctx.LineTo(new Point(pt.X + 0.1, pt.Y), true, true);
            }
            dotGeo.Freeze();
            return dotGeo;
        }

        // 保留完整首尾与紧密采样点（minDistSq = 4.0），让外晕、荧光主干、白芯从头到尾 100% 重合对齐
        var sampled = new List<Point>(n) { pts[0].Position };
        Point last = pts[0].Position;
        const double minDistSq = 4.0;
        for (int i = 1; i < n - 1; i++)
        {
            Point p = pts[i].Position;
            double dx = p.X - last.X;
            double dy = p.Y - last.Y;
            if (dx * dx + dy * dy >= minDistSq)
            {
                sampled.Add(p);
                last = p;
            }
        }
        Point endPt = pts[n - 1].Position;
        if (sampled.Count == 1 || Distance(last, endPt) >= 0.4)
            sampled.Add(endPt);

        var centerGeo = new StreamGeometry();
        using (var ctx = centerGeo.Open())
        {
            ctx.BeginFigure(sampled[0], false, false);
            if (sampled.Count == 2)
            {
                ctx.LineTo(sampled[1], true, true);
            }
            else
            {
                for (int i = 1; i < sampled.Count - 1; i++)
                {
                    Point mid = new((sampled[i].X + sampled[i + 1].X) * 0.5, (sampled[i].Y + sampled[i + 1].Y) * 0.5);
                    ctx.QuadraticBezierTo(sampled[i], mid, true, true);
                }
                ctx.LineTo(sampled[^1], true, true);
            }
        }
        centerGeo.Freeze();
        return centerGeo;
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

    private static (LassoHandle Handle, Point Pos)[] GetLassoHandles(Rect b, double invZoom = 1.0)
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
            (LassoHandle.Rotate, new Point(mx, b.Top - 28.0 * invZoom))
        ];
    }

    private static LassoHandle HitTestLassoHandle(Rect box, Point pos, double invZoom = 1.0)
    {
        double hitR = 22.0 * invZoom;
        foreach (var (handle, pt) in GetLassoHandles(box, invZoom))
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

    private static int HitTestShapeControlPoint(InkStrokeData shape, Point pos, double hitRadius)
    {
        var pts = SeewoStrokeAlgorithm.GetShapeControlPoints(shape);
        int bestIdx = -1;
        double bestDist = hitRadius;
        for (int i = 0; i < pts.Length; i++)
        {
            double d = Distance(pts[i], pos);
            if (d <= bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    // 主题自适应冻结的液态玻璃套索与透明橡皮光标画刷/画笔（所有非笔迹元素与主题色统一）
    private static readonly DashStyle LassoSilkyDash = CreateFrozenDash(4.5, 3.5);
    private static readonly SolidColorBrush LassoHandleGlassGlowBrush = CreateFrozenBrush(Color.FromArgb(72, 255, 255, 255));
    private SolidColorBrush _lassoAccentBrush = CreateFrozenBrush(Color.FromRgb(37, 99, 235));
    private SolidColorBrush _shapeVertexActiveBrush = CreateFrozenBrush(Color.FromRgb(29, 78, 216));
    private Brush _lassoSelectFillBrush = CreateLiquidGlassFillBrush(Color.FromRgb(37, 99, 235), 22);
    private Brush _lassoBoxFillBrush = CreateLiquidGlassFillBrush(Color.FromRgb(37, 99, 235), 14);
    private Pen _lassoHandlePen = CreateFrozenPen(CreateFrozenBrush(Color.FromRgb(37, 99, 235)), 1.6);
    private Pen _shapeVertexActivePen = CreateFrozenPen(CreateFrozenBrush(Color.FromRgb(29, 78, 216)), 2.2);
    private static readonly Pen LassoActiveHandleBorderPen = CreateFrozenPen(Brushes.White, 1.6);

    // 透明磨砂玻璃橡皮擦样式（手掌擦与普通橡皮统一）
    private static readonly SolidColorBrush EraserActiveFillBrush = CreateFrozenBrush(Color.FromArgb(46, 255, 255, 255));
    private static readonly SolidColorBrush EraserIdleFillBrush = CreateFrozenBrush(Color.FromArgb(24, 255, 255, 255));
    private static readonly Pen EraserInnerRimPen = CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(150, 255, 255, 255)), 1.1);
    private Pen _eraserOuterPen = CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(205, 37, 99, 235)), 1.8);
    private Pen _eraserIdleOuterPen = CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(145, 37, 99, 235)), 1.5);
    private SolidColorBrush _eraserCenterDotBrush = CreateFrozenBrush(Color.FromArgb(165, 37, 99, 235));

    public void ApplyThemeAccent(Color accent)
    {
        Color deep = Color.FromRgb(
            (byte)Math.Max(0, accent.R * 0.82),
            (byte)Math.Max(0, accent.G * 0.82),
            (byte)Math.Max(0, accent.B * 0.82));

        _lassoAccentBrush = CreateFrozenBrush(accent);
        _shapeVertexActiveBrush = CreateFrozenBrush(deep);
        _lassoSelectFillBrush = CreateLiquidGlassFillBrush(accent, 22);
        _lassoBoxFillBrush = CreateLiquidGlassFillBrush(accent, 14);
        _lassoHandlePen = CreateFrozenPen(_lassoAccentBrush, 1.6);
        _shapeVertexActivePen = CreateFrozenPen(_shapeVertexActiveBrush, 2.2);

        _eraserOuterPen = CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(205, accent.R, accent.G, accent.B)), 1.8);
        _eraserIdleOuterPen = CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(145, accent.R, accent.G, accent.B)), 1.5);
        _eraserCenterDotBrush = CreateFrozenBrush(Color.FromArgb(165, accent.R, accent.G, accent.B));

        if (HasSelection)
            RenderLassoOverlay();
    }

    private static DashStyle CreateFrozenDash(double dashLen, double gapLen)
    {
        var d = new DashStyle(new[] { dashLen, gapLen }, 0);
        d.Freeze();
        return d;
    }

    private static Brush CreateLiquidGlassFillBrush(Color accent, byte glassAlpha)
    {
        var lgb = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        lgb.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Min(70, glassAlpha + 18), 255, 255, 255), 0.0));
        lgb.GradientStops.Add(new GradientStop(Color.FromArgb(glassAlpha, accent.R, accent.G, accent.B), 0.55));
        lgb.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Max(10, glassAlpha - 6), accent.R, accent.G, accent.B), 1.0));
        lgb.Freeze();
        return lgb;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness, DashStyle? dash = null, bool roundCaps = false)
    {
        var p = new Pen(brush, thickness);
        if (dash != null) p.DashStyle = dash;
        if (roundCaps)
        {
            p.DashCap = PenLineCap.Round;
            p.StartLineCap = PenLineCap.Round;
            p.EndLineCap = PenLineCap.Round;
            p.LineJoin = PenLineJoin.Round;
        }
        else if (dash != null)
        {
            p.DashCap = PenLineCap.Flat;
            p.LineJoin = PenLineJoin.Bevel;
        }
        p.Freeze();
        return p;
    }

    private (Brush Accent, int InvZoomKey) _cachedLassoPenKey;
    private Pen? _cachedSelectPen;
    private Pen? _cachedDashedBoxPen;
    private Pen? _cachedSolidEditPen;
    private Pen? _cachedHandlePen;

    private void RenderLassoOverlay()
    {
        using var dc = _overlayLayer.RenderOpen();
        double invZoom = 1.0 / Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        int invKey = (int)Math.Round(invZoom * 1000.0);
        if (_cachedSelectPen == null || !Equals(_cachedLassoPenKey.Accent, _lassoAccentBrush) || _cachedLassoPenKey.InvZoomKey != invKey)
        {
            _cachedLassoPenKey = (_lassoAccentBrush, invKey);
            _cachedSelectPen = CreateFrozenPen(_lassoAccentBrush, 1.6 * invZoom, LassoSilkyDash, roundCaps: false);
            _cachedDashedBoxPen = CreateFrozenPen(_lassoAccentBrush, 1.4 * invZoom, LassoSilkyDash, roundCaps: false);
            _cachedSolidEditPen = CreateFrozenPen(_lassoAccentBrush, 1.35 * invZoom, null, roundCaps: true);
            _cachedHandlePen = CreateFrozenPen(_lassoAccentBrush, 1.6 * invZoom, null, roundCaps: true);
        }
        Pen selectPen = _cachedSelectPen;
        Pen dashedBoxPen = _cachedDashedBoxPen!;
        Pen solidEditPen = _cachedSolidEditPen!;
        Pen handlePen = _cachedHandlePen!;

        if (_isLassoSelecting)
        {
            if (IsRectLasso && !_rectLassoCurrent.IsEmpty)
            {
                dc.DrawRectangle(_lassoSelectFillBrush, selectPen, _rectLassoCurrent);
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
                sg.Freeze();
                dc.DrawGeometry(_lassoSelectFillBrush, selectPen, sg);
            }
        }

        // 单选几何图形时：先显示简洁圆角框；点击气泡「编辑」后才展开原生顶点/端点控制柄！
        if (SingleSelectedShape is { } selShape)
        {
            var ctrlPts = SeewoStrokeAlgorithm.GetShapeControlPoints(selShape);
            if (_isLassoEditBoxActive)
            {
                if (ctrlPts.Length == 8)
                {
                    Rect shapeBox = new(ctrlPts[0], ctrlPts[4]);
                    dc.DrawRectangle(null, dashedBoxPen, shapeBox);
                }
                else if (selShape.ShapeMode == ToolMode.RecognizedParabola && ctrlPts.Length == 3)
                {
                    dc.DrawLine(dashedBoxPen, ctrlPts[0], ctrlPts[1]);
                    dc.DrawLine(dashedBoxPen, ctrlPts[2], ctrlPts[1]);
                }
            }
            else
            {
                DrawCommittedLassoContour(dc, selectPen, dashedBoxPen, invZoom);
            }

            double rNormal = 6.2 * invZoom;
            double rActive = 8.4 * invZoom;
            double rDot = 2.4 * invZoom;

            // 圆/椭圆或坐标系被套索点中时，在圆心/原点位置显示可点击的「+O」轻触靶标（点一下即添加/隐藏 O）
            if (selShape.ShapeMode is ToolMode.ShapeEllipse or ToolMode.ShapeAxes)
            {
                Point center = selShape.ShapeMode == ToolMode.ShapeAxes
                    ? GetAxesOriginPoint(selShape)
                    : new Point(
                        Math.Min(selShape.ShapeStart.X, selShape.ShapeEnd.X) + Math.Abs(selShape.ShapeEnd.X - selShape.ShapeStart.X) * 0.5,
                        Math.Min(selShape.ShapeStart.Y, selShape.ShapeEnd.Y) + Math.Abs(selShape.ShapeEnd.Y - selShape.ShapeStart.Y) * 0.5);
                if (!selShape.ShowCircleCenterO)
                {
                    dc.DrawEllipse(_lassoSelectFillBrush, dashedBoxPen, center, 11.5 * invZoom, 11.5 * invZoom);
                    dc.DrawEllipse(_lassoAccentBrush, null, center, 2.5 * invZoom, 2.5 * invZoom);
                    var hintFt = GetCachedFormattedText("+O", _lassoAccentBrush, 11.5 * invZoom);
                    dc.DrawText(hintFt, new Point(center.X + 13 * invZoom, center.Y - hintFt.Height * 0.5));
                }
                else
                {
                    dc.DrawEllipse(null, dashedBoxPen, center, 11.0 * invZoom, 11.0 * invZoom);
                }
            }

            if (selShape.ShapeMode is ToolMode.ShapeAxes or ToolMode.CustomFunction)
                DrawOtherAxesMergeTargets(dc, invZoom);

            if (_isLassoEditBoxActive)
            {
                for (int i = 0; i < ctrlPts.Length; i++)
                {
                    bool active = i == _activeShapeControlIndex;
                    dc.DrawEllipse(
                        Brushes.White,
                        active ? _shapeVertexActivePen : handlePen,
                        ctrlPts[i],
                        active ? rActive : rNormal,
                        active ? rActive : rNormal);
                    dc.DrawEllipse(
                        active ? _shapeVertexActiveBrush : _lassoAccentBrush,
                        null,
                        ctrlPts[i],
                        rDot,
                        rDot);
                }
            }
            return;
        }

        Rect box = !_selectionBounds.IsEmpty ? _selectionBounds : _lastLassoRect;
        if (!box.IsEmpty && (_selectedStrokes.Count > 0 || !_lastLassoRect.IsEmpty))
        {
            // 点击「编辑」后显示 Figma 风格实线 9 点编辑框；此前显示紧贴选区的极简圆角细虚线框
            if (_isLassoEditBoxActive && _selectedStrokes.Count > 0 && !_selectionBounds.IsEmpty)
            {
                (LassoHandle Handle, Point Pos)[] handles;
                Point topCenter;
                Point rotPt;

                if (_activeLassoHandle != LassoHandle.None && !_lassoTransformInitialBounds.IsEmpty)
                {
                    Rect b0 = _lassoTransformInitialBounds;
                    Point tl = _lassoTransformCurrentMatrix.Transform(new Point(b0.Left, b0.Top));
                    Point tr = _lassoTransformCurrentMatrix.Transform(new Point(b0.Right, b0.Top));
                    Point br = _lassoTransformCurrentMatrix.Transform(new Point(b0.Right, b0.Bottom));
                    Point bl = _lassoTransformCurrentMatrix.Transform(new Point(b0.Left, b0.Bottom));

                    var quad = new StreamGeometry();
                    using (var ctx = quad.Open())
                    {
                        ctx.BeginFigure(tl, isFilled: true, isClosed: true);
                        ctx.LineTo(tr, isStroked: true, isSmoothJoin: true);
                        ctx.LineTo(br, isStroked: true, isSmoothJoin: true);
                        ctx.LineTo(bl, isStroked: true, isSmoothJoin: true);
                    }
                    quad.Freeze();
                    dc.DrawGeometry(_lassoBoxFillBrush, solidEditPen, quad);

                    topCenter = new Point((tl.X + tr.X) * 0.5, (tl.Y + tr.Y) * 0.5);
                    double det = _lassoTransformCurrentMatrix.M11 * _lassoTransformCurrentMatrix.M22
                        - _lassoTransformCurrentMatrix.M12 * _lassoTransformCurrentMatrix.M21;
                    Vector edge = tr - tl;
                    Vector upDir = edge.Length > 1e-3 ? new Vector(edge.Y, -edge.X) : new Vector(0, -1);
                    if (det < 0)
                        upDir = -upDir;
                    upDir.Normalize();
                    rotPt = topCenter + upDir * (28.0 * invZoom);

                    handles =
                    [
                        (LassoHandle.TopLeft, tl),
                        (LassoHandle.TopCenter, topCenter),
                        (LassoHandle.TopRight, tr),
                        (LassoHandle.MidLeft, new Point((tl.X + bl.X) * 0.5, (tl.Y + bl.Y) * 0.5)),
                        (LassoHandle.MidRight, new Point((tr.X + br.X) * 0.5, (tr.Y + br.Y) * 0.5)),
                        (LassoHandle.BottomLeft, bl),
                        (LassoHandle.BottomCenter, new Point((bl.X + br.X) * 0.5, (bl.Y + br.Y) * 0.5)),
                        (LassoHandle.BottomRight, br),
                        (LassoHandle.Rotate, rotPt)
                    ];
                }
                else
                {
                    dc.DrawRoundedRectangle(_lassoBoxFillBrush, solidEditPen, _selectionBounds, 4 * invZoom, 4 * invZoom);
                    topCenter = new Point(_selectionBounds.Left + _selectionBounds.Width * 0.5, _selectionBounds.Top);
                    rotPt = new Point(topCenter.X, _selectionBounds.Top - 28.0 * invZoom);
                    handles = GetLassoHandles(_selectionBounds, invZoom);
                }

                dc.DrawLine(solidEditPen, topCenter, rotPt);

                double rNormal = 4.6 * invZoom;
                double rActive = 6.0 * invZoom;
                double rGlowNormal = 6.4 * invZoom;
                double rGlowActive = 8.2 * invZoom;
                foreach (var (handle, pt) in handles)
                {
                    bool isActive = handle == _activeLassoHandle;
                    dc.DrawEllipse(
                        LassoHandleGlassGlowBrush,
                        null,
                        pt,
                        isActive ? rGlowActive : rGlowNormal,
                        isActive ? rGlowActive : rGlowNormal);

                    if (handle == LassoHandle.Rotate)
                    {
                        dc.DrawEllipse(
                            Brushes.White,
                            isActive ? _shapeVertexActivePen : handlePen,
                            pt,
                            (isActive ? 7.6 : 6.2) * invZoom,
                            (isActive ? 7.6 : 6.2) * invZoom);
                        dc.DrawEllipse(
                            isActive ? _shapeVertexActiveBrush : _lassoAccentBrush,
                            null,
                            pt,
                            (isActive ? 2.6 : 2.1) * invZoom,
                            (isActive ? 2.6 : 2.1) * invZoom);
                    }
                    else if (isActive)
                    {
                        dc.DrawEllipse(_lassoAccentBrush, LassoActiveHandleBorderPen, pt, rActive, rActive);
                    }
                    else
                    {
                        dc.DrawEllipse(Brushes.White, handlePen, pt, rNormal, rNormal);
                    }
                }
            }
            else
            {
                DrawCommittedLassoContour(dc, selectPen, dashedBoxPen, invZoom);
            }

            if (_selectedStrokes.Any(s => s.ShapeMode is ToolMode.ShapeAxes or ToolMode.CustomFunction))
            {
                DrawOtherAxesMergeTargets(dc, invZoom);
            }
        }
    }

    private void DrawCommittedLassoContour(DrawingContext dc, Pen selectPen, Pen dashedBoxPen, double invZoom)
    {
        if (!IsRectLasso && _committedLassoLoop.Count >= 3)
        {
            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                ctx.BeginFigure(_committedLassoLoop[0], isFilled: true, isClosed: true);
                for (int i = 1; i < _committedLassoLoop.Count; i++)
                    ctx.LineTo(_committedLassoLoop[i], isStroked: true, isSmoothJoin: true);
            }
            sg.Freeze();
            dc.DrawGeometry(_lassoSelectFillBrush, selectPen, sg);
        }
        else if (!_lastLassoRect.IsEmpty)
        {
            dc.DrawRectangle(_lassoSelectFillBrush, selectPen, _lastLassoRect);
        }
        else if (!_selectionBounds.IsEmpty)
        {
            dc.DrawRoundedRectangle(_lassoBoxFillBrush, dashedBoxPen, _selectionBounds, 6 * invZoom, 6 * invZoom);
        }
    }

    // 套索高性能命中检测：外提几何构造 + 包围盒剪枝 + 纯托管点线判定 + 贴纸降采样 Alpha 蒙版缓存
    private static bool IsStrokeTouchedByRectFast(InkStrokeData stroke, Geometry rectGeo, Rect lassoRect, Rect tolerantBounds)
    {
        if (stroke.Bounds.IsEmpty || !tolerantBounds.IntersectsWith(stroke.Bounds))
            return false;

        if (stroke.ShapeMode == ToolMode.StickerImage)
            return IsStickerColoredAreaTouchedFast(stroke, null, lassoRect);

        if (stroke.CachedGeometry == null)
            return false;

        if (!stroke.IsShape)
        {
            if (IsFreehandPolylineHitByRect(stroke, lassoRect))
                return true;
            if (stroke.RawPoints.Count <= 2)
                return rectGeo.FillContainsWithDetail(stroke.CachedGeometry, 2.0, ToleranceType.Absolute) != IntersectionDetail.Empty;
            return false;
        }

        if (stroke.FillColor.HasValue &&
            rectGeo.FillContainsWithDetail(stroke.CachedGeometry, 2.0, ToleranceType.Absolute) != IntersectionDetail.Empty)
            return true;

        var ctrl = SeewoStrokeAlgorithm.GetShapeControlPoints(stroke);
        for (int i = 0; i < ctrl.Length; i++)
        {
            if (lassoRect.Contains(ctrl[i]))
                return true;
        }
        if (stroke.CustomPathPoints != null)
        {
            foreach (var p in stroke.CustomPathPoints)
            {
                if (lassoRect.Contains(p))
                    return true;
            }
        }

        if (IsShapeGeometryEdgeHit(stroke, null, lassoRect, Math.Max(stroke.BaseThickness * 0.5, 4.0)))
            return true;

        if (stroke.ShowCircleCenterO && stroke.ShapeMode is ToolMode.ShapeEllipse or ToolMode.ShapeAxes)
        {
            Point oPos = stroke.ShapeMode == ToolMode.ShapeAxes
                ? GetAxesOriginPoint(stroke)
                : new Point((stroke.ShapeStart.X + stroke.ShapeEnd.X) * 0.5, (stroke.ShapeStart.Y + stroke.ShapeEnd.Y) * 0.5);
            Rect oRect = new(oPos.X - 6.0, oPos.Y - 6.0, 12.0, 12.0);
            if (lassoRect.IntersectsWith(oRect))
                return true;
        }

        return false;
    }

    private static bool IsStrokeTouchedByPolygonFast(InkStrokeData stroke, List<Point> polygon, Geometry polyGeo, Rect polygonBounds, Rect tolerantBounds)
    {
        if (stroke.Bounds.IsEmpty || polygon.Count < 3 || !tolerantBounds.IntersectsWith(stroke.Bounds))
            return false;

        if (stroke.ShapeMode == ToolMode.StickerImage)
            return IsStickerColoredAreaTouchedFast(stroke, polygon, polygonBounds);

        if (stroke.CachedGeometry == null)
            return false;

        if (!stroke.IsShape)
        {
            if (IsFreehandPolylineHitByPolygon(stroke, polygon, polygonBounds))
                return true;
            if (stroke.RawPoints.Count <= 2)
                return polyGeo.FillContainsWithDetail(stroke.CachedGeometry, 2.0, ToleranceType.Absolute) != IntersectionDetail.Empty;
            return false;
        }

        if (stroke.FillColor.HasValue &&
            polyGeo.FillContainsWithDetail(stroke.CachedGeometry, 2.0, ToleranceType.Absolute) != IntersectionDetail.Empty)
            return true;

        var ctrl = SeewoStrokeAlgorithm.GetShapeControlPoints(stroke);
        for (int i = 0; i < ctrl.Length; i++)
        {
            if (polygonBounds.Contains(ctrl[i]) && SeewoStrokeAlgorithm.IsPointInPolygon(ctrl[i], polygon))
                return true;
        }
        if (stroke.CustomPathPoints != null)
        {
            foreach (var p in stroke.CustomPathPoints)
            {
                if (polygonBounds.Contains(p) && SeewoStrokeAlgorithm.IsPointInPolygon(p, polygon))
                    return true;
            }
        }

        if (IsShapeGeometryEdgeHit(stroke, polygon, polygonBounds, Math.Max(stroke.BaseThickness * 0.5, 4.0)))
            return true;

        if (stroke.ShowCircleCenterO && stroke.ShapeMode is ToolMode.ShapeEllipse or ToolMode.ShapeAxes)
        {
            Point oPos = stroke.ShapeMode == ToolMode.ShapeAxes
                ? GetAxesOriginPoint(stroke)
                : new Point((stroke.ShapeStart.X + stroke.ShapeEnd.X) * 0.5, (stroke.ShapeStart.Y + stroke.ShapeEnd.Y) * 0.5);
            if (IsPointNearOrInPolygon(oPos, polygon, polygonBounds, 6.0))
                return true;
        }

        return false;
    }

    private static bool IsFreehandPolylineHitByRect(InkStrokeData stroke, Rect lassoRect)
    {
        var pts = stroke.SmoothedPoints.Count >= 2 ? stroke.SmoothedPoints : stroke.RawPoints;
        int n = pts.Count;
        if (n == 0)
            return false;

        double pad = Math.Max(stroke.BaseThickness * 0.6, 2.5);
        Rect inflated = lassoRect;
        if (inflated.IsEmpty)
            return false;
        inflated.Inflate(pad, pad);

        Point tl = lassoRect.TopLeft;
        Point tr = lassoRect.TopRight;
        Point br = lassoRect.BottomRight;
        Point bl = lassoRect.BottomLeft;

        int step = n > 120 ? 2 : 1;
        Point prev = pts[0].Position;
        if (inflated.Contains(prev))
            return true;

        for (int i = step; i < n; i += step)
        {
            Point cur = pts[i].Position;
            if (inflated.Contains(cur))
                return true;
            if (SegmentIntersectsRect(prev, cur, lassoRect, tl, tr, br, bl))
                return true;
            prev = cur;
        }

        if (n > 1 && prev != pts[^1].Position)
        {
            Point last = pts[^1].Position;
            if (inflated.Contains(last) || SegmentIntersectsRect(prev, last, lassoRect, tl, tr, br, bl))
                return true;
        }

        return false;
    }

    private static bool IsFreehandPolylineHitByPolygon(InkStrokeData stroke, List<Point> polygon, Rect polyBounds)
    {
        var pts = stroke.SmoothedPoints.Count >= 2 ? stroke.SmoothedPoints : stroke.RawPoints;
        int n = pts.Count;
        if (n == 0)
            return false;

        double hitPad = Math.Max(stroke.BaseThickness * 0.65, 3.0);
        int polyN = polygon.Count;

        int step = n > 120 ? 2 : 1;
        Point prev = pts[0].Position;
        if (polyBounds.Contains(prev) && SeewoStrokeAlgorithm.IsPointInPolygon(prev, polygon))
            return true;

        for (int i = step; i < n; i += step)
        {
            Point cur = pts[i].Position;
            if (polyBounds.Contains(cur) && SeewoStrokeAlgorithm.IsPointInPolygon(cur, polygon))
                return true;

            double minX = Math.Min(prev.X, cur.X) - hitPad;
            double maxX = Math.Max(prev.X, cur.X) + hitPad;
            double minY = Math.Min(prev.Y, cur.Y) - hitPad;
            double maxY = Math.Max(prev.Y, cur.Y) + hitPad;

            if (maxX >= polyBounds.Left && minX <= polyBounds.Right &&
                maxY >= polyBounds.Top && minY <= polyBounds.Bottom)
            {
                for (int e = 0; e < polyN; e++)
                {
                    Point ea = polygon[e];
                    Point eb = polygon[(e + 1) % polyN];
                    if (SeewoStrokeAlgorithm.SegmentsIntersect(prev, cur, ea, eb))
                        return true;
                    if (DistancePointToSegmentStatic(ea, prev, cur) <= hitPad)
                        return true;
                }
            }
            prev = cur;
        }

        if (n > 1 && prev != pts[^1].Position)
        {
            Point cur = pts[^1].Position;
            if (polyBounds.Contains(cur) && SeewoStrokeAlgorithm.IsPointInPolygon(cur, polygon))
                return true;
            for (int e = 0; e < polyN; e++)
            {
                Point ea = polygon[e];
                Point eb = polygon[(e + 1) % polyN];
                if (SeewoStrokeAlgorithm.SegmentsIntersect(prev, cur, ea, eb) ||
                    DistancePointToSegmentStatic(ea, prev, cur) <= hitPad)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 套索部分命中：用图形实际绘制出来的「描边墨水区域」与套索内部求交。
    /// 坐标轴、函数曲线都是开放/无填充的流几何，GetFlattenedPathGeometry 会得到空集合；
    /// 因此直接用 StrokeContainsWithDetail 对外扩到笔宽的可见描边做判定：
    /// 套索只要盖住线上任意一点（甚至只圈到半个笔宽）就命中整个对象。
    /// </summary>
    private static bool IsShapeGeometryEdgeHit(InkStrokeData stroke, List<Point>? polygon, Rect bounds, double hitPad)
    {
        var geo = stroke.CachedGeometry;
        if (geo == null)
            return false;
        try
        {
            Geometry lassoGeo;
            if (polygon == null)
            {
                lassoGeo = new RectangleGeometry(bounds);
            }
            else
            {
                if (polygon.Count < 3)
                    return false;
                var sg = new StreamGeometry { FillRule = FillRule.EvenOdd };
                using (var ctx = sg.Open())
                {
                    ctx.BeginFigure(polygon[0], isFilled: true, isClosed: true);
                    for (int i = 1; i < polygon.Count; i++)
                        ctx.LineTo(polygon[i], isStroked: false, isSmoothJoin: false);
                }
                sg.Freeze();
                lassoGeo = sg;
            }
            if (stroke.IsVectorCarved)
            {
                // 局部擦除后的坐标系/函数保存的是实心墨迹轮廓，直接与套索内部求交（圈到任意一小块墨迹即可）。
                return geo.FillContainsWithDetail(lassoGeo, 1.0, ToleranceType.Absolute) != IntersectionDetail.Empty;
            }
            double width = Math.Max(stroke.BaseThickness, 1.0) + Math.Max(0.0, hitPad) * 2.0;
            var inkPen = new Pen(Brushes.Black, width);
            inkPen.Freeze();
            return geo.StrokeContainsWithDetail(inkPen, lassoGeo) != IntersectionDetail.Empty;
        }
        catch
        {
            return false;
        }
    }
    private static bool SegmentIntersectsRect(Point a, Point b, Rect r, Point tl, Point tr, Point br, Point bl)
    {
        if (Math.Max(a.X, b.X) < r.Left || Math.Min(a.X, b.X) > r.Right ||
            Math.Max(a.Y, b.Y) < r.Top || Math.Min(a.Y, b.Y) > r.Bottom)
            return false;
        if (r.Contains(a) || r.Contains(b))
            return true;
        return SeewoStrokeAlgorithm.SegmentsIntersect(a, b, tl, tr) ||
               SeewoStrokeAlgorithm.SegmentsIntersect(a, b, tr, br) ||
               SeewoStrokeAlgorithm.SegmentsIntersect(a, b, br, bl) ||
               SeewoStrokeAlgorithm.SegmentsIntersect(a, b, bl, tl);
    }

    private static bool IsPointNearOrInPolygon(Point pt, List<Point> polygon, Rect bounds, double pad)
    {
        if (bounds.IsEmpty) return false;
        Rect inf = bounds;
        inf.Inflate(pad, pad);
        if (!inf.Contains(pt)) return false;
        if (bounds.Contains(pt) && SeewoStrokeAlgorithm.IsPointInPolygon(pt, polygon))
            return true;
        int n = polygon.Count;
        for (int i = 0; i < n; i++)
        {
            if (DistancePointToSegmentStatic(pt, polygon[i], polygon[(i + 1) % n]) <= pad)
                return true;
        }
        return false;
    }

    private static double DistancePointToSegmentStatic(Point p, Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        double px = a.X + t * dx - p.X;
        double py = a.Y + t * dy - p.Y;
        return Math.Sqrt(px * px + py * py);
    }

    private static bool IsStickerColoredAreaTouchedFast(InkStrokeData stroke, List<Point>? polygon, Rect lassoBounds)
    {
        if (stroke.StickerImage == null)
            return false;

        var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
        if (r.Width < 2 || r.Height < 2)
            return false;

        bool hasFlip = stroke.StickerFlipX || stroke.StickerFlipY;
        bool hasRot = Math.Abs(stroke.StickerRotationDeg) > 0.1;
        double cx = r.Left + r.Width * 0.5;
        double cy = r.Top + r.Height * 0.5;
        Matrix mat = Matrix.Identity;
        if (hasFlip)
            mat.ScaleAt(stroke.StickerFlipX ? -1.0 : 1.0, stroke.StickerFlipY ? -1.0 : 1.0, cx, cy);
        if (hasRot)
            mat.RotateAt(stroke.StickerRotationDeg, cx, cy);

        Rect stickerBounds = mat.IsIdentity ? r : stroke.Bounds;
        Rect inter = Rect.Intersect(lassoBounds, stickerBounds);
        if (inter.IsEmpty)
            return false;

        var bmp = stroke.StickerImage;
        if (bmp.Format == PixelFormats.Bgr24 || bmp.Format == PixelFormats.Bgr32 || bmp.Format == PixelFormats.Gray8)
        {
            if (polygon == null) return true;
            Point center = new(inter.Left + inter.Width * 0.5, inter.Top + inter.Height * 0.5);
            return SeewoStrokeAlgorithm.IsPointInPolygon(center, polygon) ||
                   SeewoStrokeAlgorithm.IsPointInPolygon(inter.TopLeft, polygon) ||
                   SeewoStrokeAlgorithm.IsPointInPolygon(inter.BottomRight, polygon);
        }

        if (!mat.HasInverse)
            return true;

        try
        {
            // 懒构造贴纸 <=128x128 透明 Alpha 蒙版缓存（<=16KB，零 LOH 分配）
            if (stroke.CachedStickerAlphaMask == null || stroke.AlphaMaskWidth <= 0 || stroke.AlphaMaskHeight <= 0)
            {
                int pw = bmp.PixelWidth;
                int ph = bmp.PixelHeight;
                if (pw <= 0 || ph <= 0) return true;
                double s = Math.Min(1.0, 128.0 / Math.Max(pw, ph));
                int mw = Math.Max(1, (int)Math.Round(pw * s));
                int mh = Math.Max(1, (int)Math.Round(ph * s));
                BitmapSource scaled = s < 0.999 ? new TransformedBitmap(bmp, new ScaleTransform(mw / (double)pw, mh / (double)ph)) : bmp;
                BitmapSource bgra = scaled.Format == PixelFormats.Bgra32 || scaled.Format == PixelFormats.Pbgra32
                    ? scaled
                    : new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
                int bStride = bgra.PixelWidth * 4;
                int bW = bgra.PixelWidth;
                int bH = bgra.PixelHeight;
                byte[] rgba = new byte[bStride * bH];
                bgra.CopyPixels(rgba, bStride, 0);
                byte[] mask = new byte[bW * bH];
                for (int i = 0; i < mask.Length; i++)
                    mask[i] = rgba[i * 4 + 3];
                stroke.CachedStickerAlphaMask = mask;
                stroke.AlphaMaskWidth = bW;
                stroke.AlphaMaskHeight = bH;
            }

            Matrix inv = mat;
            inv.Invert();
            byte[] alphaMask = stroke.CachedStickerAlphaMask;
            int mwCache = stroke.AlphaMaskWidth;
            int mhCache = stroke.AlphaMaskHeight;

            int cols = Math.Clamp((int)Math.Ceiling(inter.Width / 5.0), 8, 48);
            int rows = Math.Clamp((int)Math.Ceiling(inter.Height / 5.0), 8, 48);
            for (int ry = 0; ry <= rows; ry++)
            {
                double wy = inter.Top + inter.Height * ry / rows;
                for (int rx = 0; rx <= cols; rx++)
                {
                    double wx = inter.Left + inter.Width * rx / cols;
                    Point wp = new(wx, wy);
                    if (polygon != null && !SeewoStrokeAlgorithm.IsPointInPolygon(wp, polygon))
                        continue;

                    Point lp = mat.IsIdentity ? wp : inv.Transform(wp);
                    if (!r.Contains(lp))
                        continue;

                    int px = Math.Clamp((int)Math.Floor((lp.X - r.Left) / r.Width * mwCache), 0, mwCache - 1);
                    int py = Math.Clamp((int)Math.Floor((lp.Y - r.Top) / r.Height * mhCache), 0, mhCache - 1);
                    if (alphaMask[py * mwCache + px] > 16)
                        return true;
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    private bool IsPointInsideCurrentLasso(Point pos)
    {
        if (_isLassoEditBoxActive && !_selectionBounds.IsEmpty && _selectionBounds.Contains(pos))
            return true;
        if (!IsRectLasso && _committedLassoLoop.Count >= 3)
        {
            if (!_lastLassoRect.IsEmpty && !_lastLassoRect.Contains(pos))
                return false;
            return SeewoStrokeAlgorithm.IsPointInPolygon(pos, _committedLassoLoop);
        }
        if (!_lastLassoRect.IsEmpty && _lastLassoRect.Contains(pos))
            return true;
        return false;
    }

    private InkStrokeData? FindOtherAxesAtOrigin(Point pos, double hitRadius)
    {
        InkStrokeData? best = null;
        double bestDist = hitRadius;
        foreach (var s in CurrentPage.Strokes)
        {
            if (s.ShapeMode != ToolMode.ShapeAxes || _selectedStrokeSet.Contains(s))
                continue;
            double d = Distance(pos, GetAxesOriginPoint(s));
            if (d <= bestDist)
            {
                bestDist = d;
                best = s;
            }
        }
        return best;
    }

    private void MergeSelectedIntoAxes(InkStrokeData targetAxes)
    {
        var sourceAnchorStroke = _selectedStrokes.FirstOrDefault(s => s.ShapeMode == ToolMode.ShapeAxes)
            ?? _selectedStrokes.FirstOrDefault(s => s.ShapeMode == ToolMode.CustomFunction);
        if (sourceAnchorStroke == null)
            return;

        Point srcOrigin = GetAxesOriginPoint(sourceAnchorStroke);
        Point dstOrigin = GetAxesOriginPoint(targetAxes);
        Vector shift = dstOrigin - srcOrigin;

        CurrentPage.SaveUndoSnapshot();
        targetAxes.ShowCircleCenterO = true;

        foreach (var s in _selectedStrokes.ToList())
        {
            if (s.ShapeMode == ToolMode.ShapeAxes)
            {
                CurrentPage.Strokes.Remove(s);
            }
            else
            {
                SeewoStrokeAlgorithm.TranslateStroke(s, shift);
            }
        }

        ClearSelection();
        RenderCommittedLayer();
        StateChanged?.Invoke(this, EventArgs.Empty);
        StatusToastRequested?.Invoke(this, "已对齐原点 O 并合并坐标系");
    }

    private void DrawOtherAxesMergeTargets(DrawingContext dc, double invZoom)
    {
        foreach (var s in CurrentPage.Strokes)
        {
            if (s.ShapeMode != ToolMode.ShapeAxes || _selectedStrokeSet.Contains(s))
                continue;
            Point origin = GetAxesOriginPoint(s);
            dc.DrawEllipse(_lassoSelectFillBrush, _lassoHandlePen, origin, 16.0 * invZoom, 16.0 * invZoom);
            dc.DrawEllipse(_lassoAccentBrush, null, origin, 3.5 * invZoom, 3.5 * invZoom);
            var ft = GetCachedFormattedText("点 O 合并", _lassoAccentBrush, 11.5 * invZoom);
            dc.DrawText(ft, new Point(origin.X + 18 * invZoom, origin.Y - ft.Height * 0.5));
        }
    }

    private void RenderPickAxesOriginOverlay()
    {
        using var dc = _overlayLayer.RenderOpen();
        double invZoom = 1.0 / Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);
        foreach (var s in CurrentPage.Strokes)
        {
            if (s.ShapeMode != ToolMode.ShapeAxes)
                continue;
            Point origin = GetAxesOriginPoint(s);
            dc.DrawEllipse(_lassoSelectFillBrush, _lassoHandlePen, origin, 20.0 * invZoom, 20.0 * invZoom);
            dc.DrawEllipse(_lassoAccentBrush, null, origin, 4.2 * invZoom, 4.2 * invZoom);
            var ft = GetCachedFormattedText("点击 O 合并", _lassoAccentBrush, 12.5 * invZoom);
            dc.DrawText(ft, new Point(origin.X + 22 * invZoom, origin.Y - ft.Height * 0.5));
        }
    }

    private void RenderEraserCursor(Point pos, bool active, bool isPalm)
    {
        using var dc = _overlayLayer.RenderOpen();
        double z = Math.Clamp(CurrentPage.ZoomFactor, 0.40, MaxZoomFactor);

        // 整笔擦除模式（非手掌擦）：无大面积圆盘，仅显示精致小准星点
        if (Settings.EraserMode == EraserMode.WholeStroke && !isPalm)
        {
            double pr = 5.0 / z;
            dc.DrawEllipse(active ? EraserActiveFillBrush : null, active ? _eraserOuterPen : _eraserIdleOuterPen, pos, pr, pr);
            double cross = 8.0 / z;
            dc.DrawLine(EraserInnerRimPen, new Point(pos.X - cross, pos.Y), new Point(pos.X + cross, pos.Y));
            dc.DrawLine(EraserInnerRimPen, new Point(pos.X, pos.Y - cross), new Point(pos.X, pos.Y + cross));
            return;
        }

        double r = Math.Max(3.0, (active || isPalm) ? _activeEraserRadius : (Settings.EraserRadius / z));

        // 希沃风磨砂圆角长方形板擦（自动适配当前主题色与深浅底板）
        if (Settings.EraserShape == EraserShape.Rectangle && !isPalm)
        {
            double w = r * 1.42;
            double h = r * 2.04;
            double cr = Math.Clamp(Math.Min(w, h) * 0.26, 4.0, 14.0);
            var bodyRect = new Rect(pos.X - w * 0.5, pos.Y - h * 0.5, w, h);

            Color panelColor = TryFindResource("PanelBgBrush") is SolidColorBrush pb ? pb.Color : Color.FromRgb(250, 251, 253);
            Color accentColor = TryFindResource("AccentBrush") is SolidColorBrush ab ? ab.Color : Color.FromRgb(59, 130, 246);
            Color borderColor = TryFindResource("DockBorderBrush") is SolidColorBrush bb ? bb.Color : Color.FromRgb(180, 190, 205);
            bool isDark = (0.299 * panelColor.R + 0.587 * panelColor.G + 0.114 * panelColor.B) < 128.0;

            // 1. 双层柔和弥散阴影
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(24, 0, 0, 0)), null,
                new Rect(bodyRect.X, bodyRect.Y + 3.0 / z, w, h), cr, cr);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(34, 0, 0, 0)), null,
                new Rect(bodyRect.X, bodyRect.Y + 1.2 / z, w, h), cr, cr);

            // 2. 磨砂竖向渐变主体
            byte bodyA = (byte)(active ? 242 : 210);
            var bodyBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            if (isDark)
            {
                bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyA, 59, 72, 92), 0.0));
                bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyA, 41, 52, 71), 0.52));
                bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyA, 29, 37, 52), 1.0));
            }
            else
            {
                bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyA, 250, 252, 255), 0.0));
                bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyA, 238, 242, 247), 0.52));
                bodyBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyA, 226, 232, 240), 1.0));
            }
            dc.DrawRoundedRectangle(bodyBrush, null, bodyRect, cr, cr);

            // 3. 内部高光、毛毡擦面与居中胶囊握槽（裁剪到圆角矩形内）
            var clipGeo = new RectangleGeometry(bodyRect, cr, cr);
            dc.PushClip(clipGeo);

            // 顶部玻璃高光边
            var specularBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            byte specA = (byte)(isDark ? 48 : 95);
            specularBrush.GradientStops.Add(new GradientStop(Color.FromArgb(specA, 255, 255, 255), 0.0));
            specularBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
            dc.DrawRectangle(specularBrush, null, new Rect(bodyRect.X, bodyRect.Y, w, h * 0.08));

            // 底部 24% 毛毡擦面色带 + 1px 细腻凹槽
            double padH = h * 0.24;
            double padY = bodyRect.Bottom - padH;
            var padColor = isDark ? Color.FromArgb(bodyA, 19, 26, 38) : Color.FromArgb(bodyA, 214, 220, 230);
            dc.DrawRectangle(new SolidColorBrush(padColor), null, new Rect(bodyRect.X, padY, w, padH));
            var grooveColor = isDark ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(110, 148, 163, 184);
            dc.DrawLine(new Pen(new SolidColorBrush(grooveColor), 1.0 / z),
                new Point(bodyRect.X, padY), new Point(bodyRect.Right, padY));

            // 居中极简胶囊握槽（主题强调色半透明）
            double gripW = w * 0.42;
            double gripH = Math.Clamp(h * 0.065, 3.0 / z, 6.0 / z);
            var gripRect = new Rect(pos.X - gripW * 0.5, bodyRect.Y + h * 0.36 - gripH * 0.5, gripW, gripH);
            byte gripA = (byte)(active ? 215 : 145);
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromArgb(gripA, accentColor.R, accentColor.G, accentColor.B)),
                null, gripRect, gripH * 0.5, gripH * 0.5);

            dc.Pop();

            // 4. 外描边（激活时叠加柔和主题光晕 + 锐利描边）
            if (active)
            {
                var haloPen = new Pen(new SolidColorBrush(Color.FromArgb(55, accentColor.R, accentColor.G, accentColor.B)), 3.0 / z);
                dc.DrawRoundedRectangle(null, haloPen, bodyRect, cr, cr);
                var activePen = new Pen(new SolidColorBrush(Color.FromArgb(235, accentColor.R, accentColor.G, accentColor.B)), 1.6 / z);
                dc.DrawRoundedRectangle(null, activePen, bodyRect, cr, cr);
            }
            else
            {
                Color rimC = isDark ? Color.FromArgb(145, 148, 163, 184) : Color.FromArgb(170, borderColor.R, borderColor.G, borderColor.B);
                var idlePen = new Pen(new SolidColorBrush(rimC), 1.1 / z);
                dc.DrawRoundedRectangle(null, idlePen, bodyRect, cr, cr);
            }
            return;
        }

        // 精准圆形擦除边界与实际命中半径 r 1:1 完全一致，内部叠加小巧居中板擦准星，指哪擦哪
        dc.DrawEllipse(active ? EraserActiveFillBrush : EraserIdleFillBrush, active ? _eraserOuterPen : _eraserIdleOuterPen, pos, r, r);
        if (r > 7.0)
        {
            dc.DrawEllipse(null, EraserInnerRimPen, pos, r - 2.0, r - 2.0);
            double cross = Math.Clamp(r * 0.28, 3.0, 8.0);
            dc.DrawLine(EraserInnerRimPen, new Point(pos.X - cross, pos.Y), new Point(pos.X + cross, pos.Y));
            dc.DrawLine(EraserInnerRimPen, new Point(pos.X, pos.Y - cross), new Point(pos.X, pos.Y + cross));
        }
    }

    private static readonly Typeface CircleMathTypeface = new(
        new FontFamily("Times New Roman, Cambria Math, Georgia"),
        FontStyles.Italic,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private void DrawStroke(DrawingContext dc, InkStrokeData stroke, double opacityScale)
    {
        if (stroke.CachedGeometry == null)
            return;

        Color baseColor = stroke.EffectiveRenderColor;
        byte a = (byte)Math.Clamp(baseColor.A * opacityScale, 0, 255);
        Color renderColor = Color.FromArgb(a, baseColor.R, baseColor.G, baseColor.B);

        if (stroke.ShapeMode == ToolMode.StickerImage && stroke.StickerImage != null)
        {
            var r = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
            if (r.Width >= 2 && r.Height >= 2)
            {
                bool hasRot = Math.Abs(stroke.StickerRotationDeg) > 0.1;
                bool hasFlip = stroke.StickerFlipX || stroke.StickerFlipY;
                double cx = r.Left + r.Width * 0.5;
                double cy = r.Top + r.Height * 0.5;
                if (hasRot || hasFlip)
                {
                    var tg = new TransformGroup();
                    if (hasFlip)
                        tg.Children.Add(new ScaleTransform(stroke.StickerFlipX ? -1.0 : 1.0, stroke.StickerFlipY ? -1.0 : 1.0, cx, cy));
                    if (hasRot)
                        tg.Children.Add(new RotateTransform(stroke.StickerRotationDeg, cx, cy));
                    tg.Freeze();
                    dc.PushTransform(tg);
                }
                dc.DrawImage(stroke.StickerImage, r);
                if (hasRot || hasFlip)
                    dc.Pop();
            }
            return;
        }

        if (stroke.IsShape)
        {
            SolidColorBrush? fillBrush = null;
            if (stroke.FillColor is { } fc)
            {
                byte fa = (byte)Math.Clamp(stroke.FillAlpha * opacityScale, 0, 255);
                fillBrush = GetCachedStrokeBrush(Color.FromArgb(fa, fc.R, fc.G, fc.B));
            }

            var penBrush = GetCachedStrokeBrush(renderColor);
            var pen = GetCachedShapePen(renderColor, stroke.BaseThickness, stroke.IsDashedShape);
            if (stroke.IsVectorCarved)
            {
                // 精准橡皮部分擦除后的实心轮廓：直接填充，不重新描骨架，也不重建整条坐标轴。
                dc.DrawGeometry(penBrush, null, stroke.CachedGeometry);
            }
            else
            {
                Geometry axesGeometry = stroke.CachedGeometry;
                if (stroke.ShapeMode == ToolMode.ShapeAxes && stroke.AxesTickMode == AxesTickMode.UnitAndKey && stroke.AxesPxPerUnit > 2.0)
                {
                    // 兼容旧版已保存/记忆恢复的坐标轴：旧几何里烙有 2、5、10、15… 等距短刻度；
                    // 重绘时按新规则重建显示几何，只保留单位刻度 1，重要刻度由智能引擎动态补上。
                    var legacyAxesRect = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
                    if (legacyAxesRect.Width >= 10 && legacyAxesRect.Height >= 10)
                        axesGeometry = Dialogs.FunctionPlotWindow.BuildAxesGeometry(legacyAxesRect, GetAxesOriginPoint(stroke), stroke.AxesPxPerUnit, 12, stroke.AxesTickMode);
                }
                dc.DrawGeometry(fillBrush, pen, axesGeometry);
            }

            if (stroke.ShapeMode == ToolMode.ShapeEllipse && stroke.ShowCircleCenterO)
            {
                var rBox = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
                Point center = new(rBox.Left + rBox.Width * 0.5, rBox.Top + rBox.Height * 0.5);
                double dotR = Math.Clamp(stroke.BaseThickness * 0.62, 2.8, 5.4);
                dc.DrawEllipse(penBrush, null, center, dotR, dotR);

                double fontSize = Math.Clamp(14.0 + stroke.BaseThickness * 1.1, 15.0, 28.0);
                var ft = GetCachedFormattedText("O", penBrush, fontSize);
                dc.DrawText(ft, new Point(center.X + dotR + 4.5, center.Y + 1.0));
            }
            else if (!stroke.IsVectorCarved && stroke.ShapeMode == ToolMode.ShapeAxes && (stroke.ShowCircleCenterO || stroke.ShowAxesPositiveDirection || stroke.AxesTickMode != AxesTickMode.None))
            {
                var rAxes = new Rect(stroke.ShapeStart, stroke.ShapeEnd);
                if (rAxes.Width < 10 || rAxes.Height < 10)
                    rAxes = stroke.Bounds;
                Point origin = GetAxesOriginPoint(stroke);
                double fontSize = Math.Clamp(14.5 + stroke.BaseThickness * 1.1, 15.0, 26.0);
                var smartTickLabels = AxisSmartAnnotationEngine.Analyze(stroke, CurrentPage.Strokes);
                bool hasSmartTicks = smartTickLabels.Count > 0;

                if (stroke.ShowCircleCenterO)
                {
                    double dotR = Math.Clamp(stroke.BaseThickness * 0.72, 2.8, 5.2);
                    dc.DrawEllipse(penBrush, null, origin, dotR, dotR);

                    var ftO = GetCachedFormattedText("O", penBrush, fontSize);
                    dc.DrawText(ftO, new Point(origin.X - ftO.Width - dotR - 4.0, origin.Y + 2.0));
                }

                if (stroke.ShowAxesPositiveDirection)
                {
                    var ftX = GetCachedFormattedText("x", penBrush, fontSize);
                    dc.DrawText(ftX, new Point(rAxes.Right - ftX.Width - 6.0, origin.Y + 5.0));

                    var ftY = GetCachedFormattedText("y", penBrush, fontSize);
                    dc.DrawText(ftY, new Point(origin.X + 8.0, rAxes.Top + 2.0));
                }

                if (stroke.AxesTickMode != AxesTickMode.None && stroke.AxesPxPerUnit > 2.0)
                {
                    double origW = Math.Max(40.0, (stroke.AxesXMax - stroke.AxesXMin) > 0 ? Math.Max(rAxes.Width, 40.0) : rAxes.Width);
                    double spanX = Math.Max(1e-4, stroke.AxesXMax - stroke.AxesXMin);
                    double effectivePpu = stroke.AxesPxPerUnit;
                    if (effectivePpu <= 0)
                        effectivePpu = origW / Math.Max(20.0, spanX);

                    double tickFont = Math.Clamp(11.0 + stroke.BaseThickness * 0.65, 11.5, 19.0);
                    double lastDrawnX = double.NegativeInfinity;
                    foreach (int n in Dialogs.FunctionPlotWindow.EnumerateAxisTickValues(rAxes.Left + 16, rAxes.Right - 22, origin.X, effectivePpu, stroke.AxesTickMode, positiveIsUp: false))
                    {
                        double tx = origin.X + n * effectivePpu;
                        if (Math.Abs(tx - origin.X) < 12.0 || (tx - lastDrawnX) < 18.0 && Math.Abs(n) != 1)
                            continue;
                        var ftNum = GetCachedFormattedText(n.ToString(System.Globalization.CultureInfo.InvariantCulture), penBrush, tickFont);
                        if (hasSmartTicks)
                            continue;
                        dc.DrawText(ftNum, new Point(tx - ftNum.Width * 0.5, origin.Y + 6.0));
                        lastDrawnX = tx;
                    }

                    double lastDrawnY = double.PositiveInfinity;
                    foreach (int n in Dialogs.FunctionPlotWindow.EnumerateAxisTickValues(rAxes.Top + 22, rAxes.Bottom - 14, origin.Y, effectivePpu, stroke.AxesTickMode, positiveIsUp: true))
                    {
                        double ty = origin.Y - n * effectivePpu;
                        if (Math.Abs(ty - origin.Y) < 12.0 || (lastDrawnY - ty) < 16.0 && Math.Abs(n) != 1)
                            continue;
                        var ftNum = GetCachedFormattedText(n.ToString(System.Globalization.CultureInfo.InvariantCulture), penBrush, tickFont);
                        if (hasSmartTicks)
                            continue;
                        dc.DrawText(ftNum, new Point(origin.X - ftNum.Width - 7.0, ty - ftNum.Height * 0.5));
                        lastDrawnY = ty;
                    }
                }

                if (hasSmartTicks)
                    DrawSmartAxisTicks(dc, pen, origin, stroke.BaseThickness, smartTickLabels);
            }
            return;
        }

        var brush = GetCachedStrokeBrush(renderColor);
        if (stroke.PenStyle == PenStyle.Tape && stroke.IsTapeRevealed)
        {
            var outlinePen = GetCachedShapePen(Color.FromArgb(140, baseColor.R, baseColor.G, baseColor.B), 1.4, isDashed: true);
            dc.DrawGeometry(brush, outlinePen, stroke.CachedGeometry);
            return;
        }
        dc.DrawGeometry(brush, null, stroke.CachedGeometry);
    }

    /// <summary>
    /// 智能重要刻度与普通刻度完全同款：同一轴笔颜色、同款 Times 斜体小字、同长度短刻度线。
    /// 不绘制胶囊、彩色圆点或对称轴虚线，只把重要坐标作为普通数字标到 x/y 轴上。
    /// </summary>
    private void DrawSmartAxisTicks(DrawingContext dc, Pen axisPen, Point origin, double baseThickness, IReadOnlyList<AxisSmartTickLabel> labels)
    {
        double tickFont = Math.Clamp(11.0 + baseThickness * 0.65, 11.5, 19.0);
        const double tickHalf = 5.0;
        Brush textBrush = axisPen.Brush ?? Brushes.Black;
        foreach (var label in labels)
        {
            MathFormulaEngine.Draw(dc, label.Text, label.Bounds.TopLeft, textBrush, tickFont);
            // +1 的刻度线已经由坐标轴几何本身画出，避免重复描一遍变深。
            if (Math.Abs(label.Value - 1.0) < 1e-7)
                continue;
            if (label.Axis == AxisSmartAxis.X)
            {
                double tx = label.Bounds.Left + label.Bounds.Width * 0.5;
                dc.DrawLine(axisPen, new Point(tx, origin.Y - tickHalf), new Point(tx, origin.Y + tickHalf));
            }
            else
            {
                double ty = label.Bounds.Top + label.Bounds.Height * 0.5;
                dc.DrawLine(axisPen, new Point(origin.X - tickHalf, ty), new Point(origin.X + tickHalf, ty));
            }
        }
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

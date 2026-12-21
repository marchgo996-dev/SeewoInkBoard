using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using SeewoInkBoard.Dialogs;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Services;
using SeewoInkBoard.Settings;

namespace SeewoInkBoard;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings = SettingsPersistence.Load();
    private readonly WhiteboardPage _screenPage = new();
    private readonly List<WhiteboardPage> _boardPages = new() { new WhiteboardPage() };
    private readonly Dictionary<int, WhiteboardPage> _pptSlidePages = new();
    private readonly PptSyncService _pptSync = new();
    private readonly SeewoPincoHelper _pincoWatcher = new();
    private readonly CameraService _cameraService = new();
    private readonly PhoneCastServer _phoneCastServer = new();
    private readonly MemoryOptimizerService _memoryOptimizer = new();
    private PdfDocumentService? _pdfService;
    private SettingsWindow? _settingsWindow;
    private CountdownWindow? _countdownWindow;
    private FlipClockWindow? _flipClockWindow;
    private RandomPickerWindow? _randomPickerWindow;
    private PhoneCastWindow? _phoneCastWindow;
    private FlashcardWindow? _flashcardWindow;
    private ScoreboardWindow? _scoreboardWindow;
    private BoardShareWindow? _boardShareWindow;

    // 贴纸库与画布贴纸状态
    private string _activeStickerFolder = "常用贴纸";
    private string? _editingStickerFolder;
    private bool _isStickerLibEditMode;
    private FrameworkElement? _draggingSticker;
    private Point _stickerDragStart;
    private double _stickerStartLeft;
    private double _stickerStartTop;

    // 实物展台 & 手机无线传屏 & 扫描增强状态
    private bool _hasCameraActive;
    private bool _hasPhoneCastActive;
    private bool _phoneCastFirstFrameReceived;
    private readonly List<BitmapSource> _phonePhotoOriginals = new();
    private readonly List<BitmapSource> _phonePhotos = new();
    private int _phonePhotoIndex = -1;
    private bool _isMultiPhotoGridMode;
    private bool _isScanEnhanced;
    private BitmapSource? _lastRawLiveFrame;
    private int _uiFramePending;
    private int _liveScanBusy;
    private long _lastLiveScanTick;
    private DispatcherTimer? _settingsSaveDebounceTimer;
    private DispatcherTimer? _inkAutoSaveTimer;
    private bool _isInkDirty;
    private DateTime _lastSessionFlushUtc = DateTime.MinValue;
    private ToolbarTheme _lastAppliedTheme = ToolbarTheme.ArtistryLight;
    private IconPackStyle _lastAppliedIconPack = IconPackStyle.FluentRegular;
    private double _lastAppliedDockScale = -1;
    private double _lastAppliedUiFont = -1;
    private double _lastAppliedUiIcon = -1;
    private bool _lastAppliedShowLabels = true;
    private bool _lastAppliedShowQuickColors = true;
    private int _cameraDeviceIndex;
    private double _cameraRotation;
    private bool _cameraMirrored;
    private double _cameraZoom = 1.0;

    // PDF 讲义 & GoodNotes 风格连续 A4 分页状态
    private bool _hasPdfLoaded;
    private bool _isPdfScrollMode = true;
    private int _pdfCurrentPageIndex;
    private double _pdfZoom = 1.0;
    /// <summary>矢量导出时实际导入的干净底稿路径：普通 PDF 即原文件；InkFlow 导出的可编辑 PDF 为内嵌提取的底稿。</summary>
    private string _pdfExportSourcePath = string.Empty;
    // 所有页（原始 PDF 页 + 当前文档中插入的模板页）的轻量描述；位图仅为可丢弃的按需显示缓存
    private readonly List<PdfWorkspacePage> _pdfPages = new();
    // 逻辑页码起点：索引 < 该值的页面为不计页码的卷首页，从该页起重新标为第 1 页
    private int _pdfFirstNumberedPageIndex;
    private readonly Dictionary<PdfWorkspacePage, Image> _pdfScrollPageImages = new();
    private readonly Dictionary<PdfWorkspacePage, Image> _pdfSidebarThumbImages = new();
    private readonly List<int> _pdfRenderQueue = new();
    private readonly HashSet<int> _pdfRenderQueued = new();
    private readonly Queue<PdfWorkspacePage> _pdfThumbQueue = new();
    private readonly HashSet<PdfWorkspacePage> _pdfThumbRequested = new();
    private bool _pdfRenderPumpRunning;
    private bool _pdfThumbPumpRunning;
    private int _pdfDocumentGeneration;
    private DispatcherTimer? _pdfMemorySaveTimer;
    private bool _isPdfMemoryDirty;
    private bool _isPdfMemoryReady;
    private const int PdfFullBitmapCacheLimit = 24;
    private readonly Dictionary<int, WhiteboardPage> _pdfSingleInkPages = new();
    private readonly WhiteboardPage _pdfScrollInkPage = new();
    private readonly HashSet<int> _pdfManualStarredPages = new();
    private readonly HashSet<int> _pdfAutoStarredPages = new();
    private readonly Dictionary<int, List<string>> _pdfPageTags = new();
    private int _pdfSidebarFilter; // 0=全部, 1=★星标, 2=已标签
    private bool _isPdfSidebarOpen;
    private bool _isA4ScrollMode;
    private readonly List<BitmapSource> _a4SheetBitmaps = new();
    private readonly List<Color> _a4SheetColors = new();
    private readonly List<PaperTemplate> _a4SheetTemplates = new();
    private readonly WhiteboardPage _a4ScrollInkPage = new();
    private int _a4CurrentPageIndex;
    private double _a4Zoom = 1.0;
    private Color _pendingPaperBgColor = Colors.White;
    private bool _isPromptingFirstA4Page;

    // 顶部垂落全屏板中板状态（与主画布共用工具栏）
    private readonly WhiteboardPage _miniBoardPage = new();
    private WhiteboardPage? _pageBeforeMiniBoard;
    private bool _isMiniBoardOpen;
    private bool _isDraggingMiniBoardHandle;
    private bool _miniBoardHandleMoved;
    private double _miniBoardDragStartY;
    private double _miniBoardStartHeight;
    private int _miniBoardBgIndex;
    private readonly Color[] _miniBoardColors =
    [
        Color.FromRgb(29, 60, 52),
        Color.FromRgb(24, 27, 34),
        Color.FromRgb(248, 250, 252),
        Color.FromRgb(253, 246, 227)
    ];
    private bool _isDockMirrored;
    private bool _allowExit;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ContextMenuStrip? _trayContextMenu;
    private System.Drawing.Icon? _trayIconImage;
    private DateTime _lastClearClickUtc = DateTime.MinValue;
    private ToolMode _toolBeforeCollapse = ToolMode.Pen;
    private bool _wasWhiteboardBeforeCollapse;

    // 课堂聚光灯状态
    private bool _isSpotlightDragging;
    private Point _spotlightCenter = new(640, 360);
    private double _spotlightRadius = 155.0;
    private bool _isSpotlightBarMode;
    private int _spotlightDimLevel = 1;

    private bool _isDraggingFloatingBall;
    private bool _floatingBallMoved;
    private bool _returnToPenAfterCircleLasso;
    private bool _floatingBallUserPositioned;
    private bool _floatingBallOnLeftEdge;
    private Point _ballDragStart;
    private double _ballStartLeft;
    private double _ballStartTop;
    private bool _isDockCompactMode;
    private bool _dockDragMoved;

    private int _currentBoardPageIndex;
    private bool _isWhiteboardMode;
    private bool _isPptActive;
    private int _currentPptSlide = 1;
    private int _totalPptSlides = 1;

    private bool _hasVideoBackground;
    private bool _isVideoPlaying;
    private bool _isScrubbingVideo;
    private bool _isGridVisible;
    private bool _isPalmActive;
    private bool _isUiReady;

    private long _lastLiveFrameUiTick;
    private bool _isViewingCapturedPhoto;
    private bool _isCameraSidebarOpen;
    private readonly double[] _videoSpeeds = { 0.5, 1.0, 1.5, 2.0 };
    private int _videoSpeedIndex = 1;

    // 左上角系统性能监测浮窗状态（仅在开启时采样，关闭零开销）
    private DispatcherTimer? _perfMonitorTimer;
    private bool _perfRenderHooked;
    private int _perfFrameCount;
    private ulong _prevSysIdle;
    private ulong _prevSysKernel;
    private ulong _prevSysUser;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
    private readonly DispatcherTimer _videoProgressTimer;
    private readonly DispatcherTimer _toastTimer;
    private int _toastAnimVersion;
    private readonly DispatcherTimer _colorLongPressTimer;
    private Button? _longPressSwatch;
    private bool _colorLongPressFired;

    // Dock dragging & animation state
    private bool _isDraggingDock;
    private Point _dockDragStartMouse;
    private double _dockStartLeft;
    private double _dockStartBottom;
    private int _dockSnapAnimVersion;
    private readonly Dictionary<Border, int> _popoverAnimGen = new();

    private static readonly SolidColorBrush ScreenHitBrush = new(Color.FromArgb(1, 0, 0, 0));

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;

    public MainWindow()
    {
        InitializeComponent();
        DetachPopoversToOverlayCanvas();
        InitializeTrayIcon();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _settings.MinimizeToTray && _trayIcon?.Visible == true)
            {
                FlushPersistentStateNow(force: false);
                Hide();
                WindowState = WindowState.Normal;
            }
        };
        Application.Current.SessionEnding += (_, _) =>
        {
            _allowExit = true;
            FlushPersistentStateNow(force: true);
        };
        SystemEvents.SessionEnding += OnSystemSessionEnding;
        _isUiReady = true;

        InkCanvas.Settings = _settings;
        InkCanvas.SetPage(_screenPage);
        InkCanvas.StateChanged += (_, _) =>
        {
            UpdateToolbarState();
            ScheduleInkAutoSave();
            if (_hasPdfLoaded)
            {
                SyncPdfAutoStarsFromInk();
                SchedulePdfMemorySave();
            }
        };
        InkCanvas.ReplayStateChanged += (_, active) =>
        {
            ToolsReplayLabel.Text = active ? "停止回放" : "墨迹回放";
            if (!active)
                ShowToast("板书回放已完成");
        };
        InkCanvas.PalmEraserStateChanged += (_, active) =>
        {
            _isPalmActive = active;
            UpdateStatusBadge();
        };
        InkCanvas.StatusToastRequested += (_, msg) => ShowToast(msg);
        InkCanvas.CircleHoldLassoTriggered += (_, _) =>
        {
            _returnToPenAfterCircleLasso = true;
            ApplyToolMode(ToolMode.Lasso);
        };
        InkCanvas.LassoInteractionActiveChanged += (_, active) =>
        {
            if (active)
            {
                LassoActionBar.Visibility = Visibility.Collapsed;
            }
            else if (InkCanvas.HasSelection && InkCanvas.IsLassoBubbleVisible)
            {
                LassoActionBar.Visibility = Visibility.Visible;
                PositionLassoActionBar();
            }
        };
        InkCanvas.SelectionChanged += (_, hasSel) =>
        {
            if (!hasSel && _returnToPenAfterCircleLasso && InkCanvas.ToolMode == ToolMode.Lasso)
            {
                _returnToPenAfterCircleLasso = false;
                ApplyToolMode(ToolMode.Pen);
                return;
            }
            bool showBubble = hasSel && InkCanvas.IsLassoBubbleVisible;
            bool wasVisible = LassoActionBar.Visibility == Visibility.Visible;
            LassoActionBar.Visibility = showBubble ? Visibility.Visible : Visibility.Collapsed;
            if (showBubble && !wasVisible)
                WindowMotionHelper.AnimatePopoverIn(LassoActionBar, 8.0, 165);
            bool hasStrokes = InkCanvas.HasSelectedStrokes;
            BtnLassoEditBox.Visibility = hasStrokes && !InkCanvas.IsLassoEditBoxActive ? Visibility.Visible : Visibility.Collapsed;
            bool hasFillable = InkCanvas.HasFillableSelectedShapes;
            BtnLassoHighlighterFill.Visibility = hasFillable ? Visibility.Visible : Visibility.Collapsed;
            if (hasFillable)
                BtnLassoHighlighterFill.Content = InkCanvas.AreSelectedShapesFilled ? "取消填色" : "填色";
            BtnLassoRecolor.Visibility = InkCanvas.HasRecolorableSelectedStrokes ? Visibility.Visible : Visibility.Collapsed;
            BtnLassoThickness.Visibility = InkCanvas.HasResizableThicknessSelectedStrokes ? Visibility.Visible : Visibility.Collapsed;
            if (!showBubble)
            {
                LassoColorPanel.Visibility = Visibility.Collapsed;
                LassoThicknessPanel.Visibility = Visibility.Collapsed;
                LassoBoardPanel.Visibility = Visibility.Collapsed;
                LassoExportPanel.Visibility = Visibility.Collapsed;
            }
            else if (!InkCanvas.HasRecolorableSelectedStrokes)
            {
                LassoColorPanel.Visibility = Visibility.Collapsed;
                LassoThicknessPanel.Visibility = Visibility.Collapsed;
            }

            bool isOriginTarget = InkCanvas.IsSingleOriginTargetSelected;
            BtnLassoCircleCenterO.Visibility = isOriginTarget ? Visibility.Visible : Visibility.Collapsed;
            if (isOriginTarget)
            {
                string label = InkCanvas.IsSingleAxesSelected ? "原点O" : "圆心O";
                BtnLassoCircleCenterO.Content = InkCanvas.IsSelectedCircleCenterShown ? $"隐藏{label}" : $"+{label}";
            }
            double sw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double sh = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            BtnLassoFitScreen.Visibility = hasStrokes && InkCanvas.IsSelectionExceedingScreen(sw, sh)
                ? Visibility.Visible
                : Visibility.Collapsed;
            BtnLassoSendToBoardInkOnly.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            BtnLassoSaveStickerInkOnly.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            BtnLassoDuplicate.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            BtnLassoDelete.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            if (showBubble)
                PositionLassoActionBar();
        };
        InkCanvas.ViewportChanged += (_, vp) =>
        {
            double z = vp.Zoom;
            Vector offset = vp.Pan;
            BtnResetPan.Visibility = (offset.Length > 8.0 || Math.Abs(z - 1.0) > 0.02) ? Visibility.Visible : Visibility.Collapsed;

            StickerScaleTransform.ScaleX = z;
            StickerScaleTransform.ScaleY = z;
            StickerPanTransform.X = offset.X;
            StickerPanTransform.Y = offset.Y;

            BgImageScaleTransform.ScaleX = z;
            BgImageScaleTransform.ScaleY = z;
            BgImagePanTransform.X = offset.X;
            BgImagePanTransform.Y = offset.Y;

            UpdateGridViewportTransform();

            if (_hasPhoneCastActive || _hasCameraActive)
            {
                _cameraZoom = z;
                CameraScaleTransform.ScaleX = z;
                CameraScaleTransform.ScaleY = z;
                CameraPanTransform.X = offset.X;
                CameraPanTransform.Y = offset.Y;
                string zoomTxt = $"{z:0.0}x";
                BtnCameraZoomReset.Content = zoomTxt;
                BtnCameraZoomResetRight.Content = zoomTxt;
                BtnCameraZoomResetBottom.Content = zoomTxt;
                SyncWebRtcReceiverView();
            }

            if ((_hasPdfLoaded && _isPdfScrollMode) || _isA4ScrollMode)
            {
                PdfScrollScaleTransform.ScaleX = z;
                PdfScrollScaleTransform.ScaleY = z;
                PdfScrollTransform.X = offset.X;
                PdfScrollTransform.Y = offset.Y;
                if (_hasPdfLoaded)
                {
                    _pdfZoom = z;
                    string zoomText = $"{Math.Round(z * 100)}%";
                    if (!Equals(BtnPdfZoomReset.Content, zoomText))
                        BtnPdfZoomReset.Content = zoomText;
                    UpdatePdfCurrentPageFromScroll(offset.Y / Math.Max(0.2, z));
                }
                else if (_isA4ScrollMode)
                {
                    _a4Zoom = z;
                    string zoomText = $"{Math.Round(z * 100)}%";
                    if (!Equals(BtnA4ZoomReset.Content, zoomText))
                        BtnA4ZoomReset.Content = zoomText;
                    UpdateA4CurrentPageFromScroll(offset.Y / Math.Max(0.2, z));
                }
            }
            else if (_hasPdfLoaded && !_isPdfScrollMode)
            {
                _pdfZoom = z;
                PdfSingleScaleTransform.ScaleX = z;
                PdfSingleScaleTransform.ScaleY = z;
                PdfSinglePanTransform.X = offset.X;
                PdfSinglePanTransform.Y = offset.Y;
                string zoomText = $"{Math.Round(z * 100)}%";
                if (!Equals(BtnPdfZoomReset.Content, zoomText))
                    BtnPdfZoomReset.Content = zoomText;
            }

            if (LassoActionBar.Visibility == Visibility.Visible)
                PositionLassoActionBar();
        };

        _memoryOptimizer.AutoOptimized += (_, r) =>
        {
            Dispatcher.BeginInvoke(() => ShowToast($"Mem Reduct 自动清理：本进程 {r.BeforeMb:0}→{r.AfterMb:0} MB，系统内存 {r.SystemLoadPercent}%"));
        };

        TouchNumericDrag.AttachToWindow(this);

        _pptSync.StateChanged += OnPptStateChanged;
        _pincoWatcher.PincoProcessesKilled += (_, count) =>
        {
            ShowToast($"已自动查杀 {count} 个希沃品课（Pinco）进程，讲台批注环境已清爽");
        };
        _pincoWatcher.PincoAnnotationIntercepted += (_, _) =>
        {
            // 检测到希沃品课打开了自带批注：自动展开本工具并切换到屏幕批注画笔！
            ShowFromTray();
            if (DockContainer.Visibility != Visibility.Visible)
            {
                FloatingBall.Visibility = Visibility.Collapsed;
                DockContainer.Visibility = Visibility.Visible;
                PlayDockEntranceAnimation();
            }
            if (_isWhiteboardMode)
                SetWhiteboardMode(false);
            ApplyToolMode(ToolMode.Pen);
            Topmost = false;
            Topmost = true;
            ShowToast("已接管希沃品课批注，可直接书写");
        };
        _pincoWatcher.SeewoWhiteboardIntercepted += (_, _) =>
        {
            // 检测到打开希沃白板：自动关闭希沃白板并切入 InkFlow 白板
            ShowFromTray();
            if (DockContainer.Visibility != Visibility.Visible)
            {
                FloatingBall.Visibility = Visibility.Collapsed;
                DockContainer.Visibility = Visibility.Visible;
                PlayDockEntranceAnimation();
            }
            SetWhiteboardMode(true);
            ApplyToolMode(ToolMode.Pen);
            Topmost = false;
            Topmost = true;
            ShowToast("已自动将希沃白板替换为 InkFlow 白板");
        };
        _pincoWatcher.SeewoCameraIntercepted += async (_, _) =>
        {
            // 检测到打开希沃展台：自动关闭希沃展台并开启 InkFlow 高清展台
            ShowFromTray();
            if (DockContainer.Visibility != Visibility.Visible)
            {
                FloatingBall.Visibility = Visibility.Collapsed;
                DockContainer.Visibility = Visibility.Visible;
                PlayDockEntranceAnimation();
            }
            SetWhiteboardMode(true);
            Topmost = false;
            Topmost = true;
            if (!_hasCameraActive)
                await StartCameraAsync(_cameraDeviceIndex);
            ShowToast("已自动将希沃展台替换为 InkFlow 展台");
        };
        _cameraService.ShouldAcceptFrame = () =>
            !_isViewingCapturedPhoto &&
            !(_isScanEnhanced && Volatile.Read(ref _liveScanBusy) != 0) &&
            Volatile.Read(ref _uiFramePending) == 0 &&
            (Environment.TickCount64 - _lastLiveFrameUiTick) >= (InkCanvas.IsActiveInking ? 95 : 50);
        _cameraService.FrameArrived += (_, frame) =>
        {
            _lastRawLiveFrame = frame;
            if (_isViewingCapturedPhoto) return;
            long now = Environment.TickCount64;
            if (_isScanEnhanced)
            {
                if (now - _lastLiveScanTick < 80) return;
                if (Interlocked.CompareExchange(ref _liveScanBusy, 1, 0) != 0)
                    return;
                _lastLiveScanTick = now;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var enhanced = DocumentScanEnhancer.EnhanceForLivePreview(frame);
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_hasCameraActive && !_isViewingCapturedPhoto && _isScanEnhanced)
                                UpdateLiveCameraSurface(enhanced);
                        }, DispatcherPriority.Background);
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref _liveScanBusy, 0);
                    }
                });
                return;
            }
            long minInterval = InkCanvas.IsActiveInking ? 95 : 50;
            if (now - _lastLiveFrameUiTick < minInterval) return;
            if (Interlocked.Exchange(ref _uiFramePending, 1) == 1)
                return;
            _lastLiveFrameUiTick = now;
            // 使用 Background 优先级，严禁高于 Input(5) 饿死画笔输入事件，彻底消除实时画面下书写卡顿
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiFramePending, 0);
                var latest = _lastRawLiveFrame;
                if (_hasCameraActive && !_isViewingCapturedPhoto && latest != null && !_isScanEnhanced)
                    UpdateLiveCameraSurface(latest);
            }, DispatcherPriority.Background);
        };
        _phoneCastServer.FrameArrived += (_, frame) =>
        {
            _lastRawLiveFrame = frame;
            if (_isViewingCapturedPhoto && _phoneCastFirstFrameReceived) return;
            long now = Environment.TickCount64;
            if (_isScanEnhanced && _phoneCastFirstFrameReceived)
            {
                if (now - _lastLiveScanTick < 80) return;
                if (Interlocked.CompareExchange(ref _liveScanBusy, 1, 0) != 0)
                    return;
                _lastLiveScanTick = now;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var enhanced = DocumentScanEnhancer.EnhanceForLivePreview(frame);
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_hasPhoneCastActive && !_isViewingCapturedPhoto && _isScanEnhanced)
                                UpdateLiveCameraSurface(enhanced);
                        }, DispatcherPriority.Background);
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref _liveScanBusy, 0);
                    }
                });
                return;
            }
            long minInterval = (_phoneCastFirstFrameReceived && InkCanvas.IsActiveInking) ? 95 : 50;
            if (_phoneCastFirstFrameReceived && now - _lastLiveFrameUiTick < minInterval) return;
            if (Interlocked.Exchange(ref _uiFramePending, 1) == 1)
                return;
            _lastLiveFrameUiTick = now;
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiFramePending, 0);
                var latest = _lastRawLiveFrame;
                if (!_hasPhoneCastActive || latest == null) return;
                if (_isViewingCapturedPhoto && _phoneCastFirstFrameReceived) return;
                if (PhonePhotoNavPanel.Visibility != Visibility.Collapsed)
                    PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
                if (MultiPhotoGrid.Visibility != Visibility.Collapsed)
                    MultiPhotoGrid.Visibility = Visibility.Collapsed;
                if (CameraFeedImage.Visibility != Visibility.Visible)
                    CameraFeedImage.Visibility = Visibility.Visible;
                if (!_isScanEnhanced)
                    UpdateLiveCameraSurface(latest);
                string srcLabel = _phoneCastServer.ActiveSourceLabel;
                if (CameraNameText.Text != srcLabel)
                    CameraNameText.Text = srcLabel;
                if (CameraNameTextRight.Text != srcLabel)
                    CameraNameTextRight.Text = srcLabel;
                if (!_phoneCastFirstFrameReceived)
                {
                    _phoneCastFirstFrameReceived = true;
                    if (!_settings.AllowCameraPdfSplitScreen && _hasPdfLoaded)
                        ClosePdfDocument();
                    _cameraZoom = 1.0;
                    _cameraRotation = 0;
                    InkCanvas.SetZoom(1.0);
                    InkCanvas.ResetPanOffset();
                    ApplyMediaFitMode();
                    ApplyCameraTransform();
                    CameraFeedImage.Visibility = Visibility.Visible;
                    MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
                    UpdateMediaSplitLayout();
                    BtnCameraSwitch.Visibility = Visibility.Collapsed;
                    BtnCameraSwitchRight.Visibility = Visibility.Collapsed;
                    BtnPhoneQrReopen.Visibility = Visibility.Visible;
                    BtnPhoneQrReopenRight.Visibility = Visibility.Visible;
                    SetWhiteboardMode(true);
                    _phoneCastWindow?.Hide();
                    ShowToast($"已接入{_phoneCastServer.ActiveSourceLabel}，已自适应屏幕大小");
                }
            }, DispatcherPriority.Background);
        };
        _phoneCastServer.PhotoUploaded += (_, photo) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_hasPhoneCastActive) return;
                _phonePhotoOriginals.Add(photo);
                _phonePhotos.Add(photo);
                int capturedIdx = _phonePhotos.Count - 1;
                _phonePhotoIndex = capturedIdx;
                _isViewingCapturedPhoto = true;
                if (_phonePhotos.Count >= 2)
                    _isMultiPhotoGridMode = false;
                if (!_settings.AllowCameraPdfSplitScreen && _hasPdfLoaded)
                    ClosePdfDocument();
                _cameraZoom = 1.0;
                InkCanvas.SetZoom(1.0);
                InkCanvas.ResetPanOffset();
                ApplyMediaFitMode();
                ApplyCameraTransform();
                ShowCurrentPhonePhoto();
                RebuildCameraPhotoSidebar();
                if (!_phoneCastFirstFrameReceived)
                {
                    _phoneCastFirstFrameReceived = true;
                    MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
                    UpdateMediaSplitLayout();
                    BtnCameraSwitch.Visibility = Visibility.Collapsed;
                    BtnCameraSwitchRight.Visibility = Visibility.Collapsed;
                    BtnPhoneQrReopen.Visibility = Visibility.Visible;
                    BtnPhoneQrReopenRight.Visibility = Visibility.Visible;
                    SetWhiteboardMode(true);
                    _phoneCastWindow?.Hide();
                }
                ShowToast(_isMultiPhotoGridMode
                    ? $"已收到手机照片（共 {_phonePhotos.Count} 张），已自动同屏展示"
                    : (_isScanEnhanced ? "已收到手机照片，正在后台扫描增强..." : "已收到手机照片，已自适应屏幕大小"));

                if (_isScanEnhanced)
                {
                    _ = Task.Run(() => DocumentScanEnhancer.Enhance(photo)).ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully && t.Result != null)
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (_hasPhoneCastActive && _isScanEnhanced && capturedIdx >= 0 && capturedIdx < _phonePhotos.Count)
                                {
                                    _phonePhotos[capturedIdx] = t.Result;
                                    if (_isViewingCapturedPhoto && _phonePhotoIndex == capturedIdx)
                                        ShowCurrentPhonePhoto();
                                    RebuildCameraPhotoSidebar();
                                    ShowToast("已完成手机照片文档扫描增强");
                                }
                            });
                        }
                    });
                }
            });
        };
        _phoneCastServer.FreezeStateChanged += (_, frozen) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_hasPhoneCastActive) return;
                ApplyFreezeState(frozen, fromPhone: true);
            });
        };
        _phoneCastServer.ScanEnhanceChanged += (_, enhanced) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_hasPhoneCastActive) return;
                BtnScanEnhance.IsChecked = enhanced;
                ApplyScanEnhanceState(enhanced);
            });
        };
        _phoneCastServer.StatusChanged += (_, info) =>
        {
            Dispatcher.BeginInvoke(() => _phoneCastWindow?.UpdateConnectionStatus(info.Status, info.Fps));
        };

        _videoProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _videoProgressTimer.Tick += VideoProgressTimer_Tick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            int ver = _toastAnimVersion;
            var fadeOut = new DoubleAnimation(ToastBadge.Opacity, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (ver == _toastAnimVersion)
                    ToastBadge.Visibility = Visibility.Collapsed;
            };
            ToastBadge.BeginAnimation(OpacityProperty, fadeOut);
            ToastSlideTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(ToastSlideTransform.Y, -8, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                });
        };

        _colorLongPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _colorLongPressTimer.Tick += OnColorLongPressTick;

        SizeChanged += (_, _) =>
        {
            if (_isGridVisible)
                UpdateGridViewportTransform();
            if (FloatingBall.Visibility == Visibility.Visible)
                PositionFloatingBallOnEdge();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 设置 WS_EX_NOACTIVATE：批注时不抢占底层视频/PPT/浏览器窗口焦点，确保背景实时播放绝不定格！
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _lastAppliedTheme = _settings.ToolbarTheme;
        _lastAppliedIconPack = _settings.IconPack;
        _lastAppliedDockScale = _settings.DockScaleFactor;
        _lastAppliedUiFont = _settings.UiFontSize;
        _lastAppliedUiIcon = _settings.UiIconSize;
        _lastAppliedShowLabels = _settings.ShowDockButtonLabels;
        _lastAppliedShowQuickColors = _settings.ShowDockQuickColors;

        ApplyToolbarTheme(_settings.ToolbarTheme);
        _pptSync.IsEnabled = _settings.EnablePptSync;
        try
        {
            var savedPen = (Color)ColorConverter.ConvertFromString(_settings.LastPenColorHex);
            InkCanvas.PenColor = savedPen;
            PenColorDot.Fill = new SolidColorBrush(savedPen);
            FloatingBallColorDot.Fill = new SolidColorBrush(savedPen);
            SyncDockQuickColorHighlights();
        }
        catch { }

        _isUiReady = false;
        ThicknessSlider.Value = Math.Clamp(_settings.LastPenThickness, 0.3, 26.0);
        ThicknessValueText.Text = $"{ThicknessSlider.Value:0.0}px";
        _isUiReady = true;
        InkCanvas.PenThickness = ThicknessSlider.Value;

        // 记忆上次画笔样式，且启动时默认直接打开画笔模式并加载该笔独占配置
        PenStyle startupPenStyle = Enum.IsDefined(_settings.LastPenStyle)
            ? _settings.LastPenStyle
            : PenStyle.SeewoCalligraphy;
        InkCanvas.PenStyle = startupPenStyle;
        ApplyPenStyleProfile(startupPenStyle);
        BtnStyleCalligraphy.IsChecked = startupPenStyle == PenStyle.SeewoCalligraphy;
        BtnStyleBallpoint.IsChecked = startupPenStyle == PenStyle.Ballpoint;
        BtnStyleHighlighter.IsChecked = startupPenStyle == PenStyle.Highlighter;
        BtnStyleTape.IsChecked = startupPenStyle == PenStyle.Tape;
        BtnStyleLaser.IsChecked = startupPenStyle == PenStyle.Laser;
        SyncPenPopoverFromSettings();

        InkCanvas.GeometryTools = GeometryOverlay;
        GeometryOverlay.CompassArcUpdated += (center, radius, startDeg, sweepDeg) =>
            InkCanvas.SetCompassPreviewArc(center, radius, startDeg, sweepDeg);
        GeometryOverlay.CompassArcCompleted += (center, radius, startDeg, sweepDeg) =>
            InkCanvas.CommitCompassArc(center, radius, startDeg, sweepDeg);
        TouchScrollHelper.AttachToTree(DockContainer);
        TouchNumericDrag.DisableSystemTouchInterference(CurtainSheet);
        SyncDockQuickColorsFromSettings();
        ApplyBoardAndDisplaySettings();
        ApplyToolbarVisibility();
        UpdateTouchWingsVisibility();
        SnapDockToEdge(_settings.DockSnapMode, animate: false);

        _memoryOptimizer.AutoOptimizeEnabled = _settings.AutoMemoryOptimize;
        _memoryOptimizer.AutoThresholdMb = _settings.AutoMemoryThresholdMb;
        _memoryOptimizer.IsBusyMediaOrInking = () =>
            _hasCameraActive || _hasPhoneCastActive || InkCanvas.IsActiveInking;
        _memoryOptimizer.Start();
        var (restoredAnyInk, savedWbMode, restoredStrokeCount) = RestoreAutoSavedSession();

        bool openWhiteboard = restoredAnyInk
            ? (savedWbMode ?? (_boardPages.Any(p => p.Strokes.Count > 0) && _screenPage.Strokes.Count == 0))
            : _settings.StartupMode == StartupMode.Whiteboard;
        SetWhiteboardMode(openWhiteboard);
        if (openWhiteboard)
            RefreshCurrentBoardPageVisual();
        ApplyToolMode(_settings.DefaultOpenPenOnStartup
            ? ToolMode.Pen
            : (_settings.StartupMode == StartupMode.ScreenCursor ? ToolMode.Cursor : ToolMode.Pen));

        UpdateToolbarState();
        PlayDockEntranceAnimation();
        _pptSync.Start();

        _pincoWatcher.IsEnabled = _settings.AutoCloseSeewoPincoAnnotation;
        _pincoWatcher.AutoKillPincoProcess = _settings.AutoKillSeewoPincoProcess;
        _pincoWatcher.AutoReplaceWhiteboard = _settings.AutoReplaceSeewoWhiteboard;
        _pincoWatcher.AutoReplaceCamera = _settings.AutoReplaceSeewoCamera;
        if (_pincoWatcher.IsEnabled || _pincoWatcher.AutoKillPincoProcess || _pincoWatcher.AutoReplaceWhiteboard || _pincoWatcher.AutoReplaceCamera)
            _pincoWatcher.Start();

        if (_settings.AutoCheckUpdateOnStartup)
            _ = CheckForUpdateOnStartupAsync();

        var dfEnv = AppDataPaths.GetEnvironmentInfo();
        if (dfEnv.WasAutoRecoveredFromVault)
            ShowToast(restoredAnyInk
                ? $"已从 {dfEnv.DataDriveRoot} 恢复设置与上次 {restoredStrokeCount} 笔笔迹（抗 C 盘还原）"
                : $"已从 {dfEnv.DataDriveRoot} 自动恢复全部设置与教学数据（抗 C 盘还原）");
        else if (dfEnv.IsDeepFreezeDetected && dfEnv.IsDataOnSystemDrive)
            ShowToast("检测到 C 盘还原保护，建议在「设置 → 系统」一键迁移至 D 盘");
        else if (restoredAnyInk)
            ShowToast($"已直接打开上次保存的笔迹与页面（共 {restoredStrokeCount} 笔）");
    }

    private async Task CheckForUpdateOnStartupAsync()
    {
        try
        {
            await Task.Delay(2500);
            var info = await AutoUpdateService.CheckForUpdateAsync(_settings.UpdateFeedUrl);
            if (info == null || !info.HasUpdate)
                return;
            if (string.Equals(info.VersionText, _settings.LastSkippedUpdateVersion, StringComparison.OrdinalIgnoreCase))
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsLoaded) return;
                var prompt = new UpdatePromptWindow(info, _settings) { Owner = this };
                prompt.UpdateReadyToRestart += (_, _) =>
                {
                    _allowExit = true;
                    StopAndClearVideo();
                    Close();
                };
                prompt.Show();
            });
        }
        catch { }
    }

    private void PlayDockEntranceAnimation()
    {
        DockContainer.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        DockContainer.BeginAnimation(OpacityProperty, fade);
        DockEntranceTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private static void FadeInElement(UIElement el, int ms = 190) =>
        WindowMotionHelper.AnimatePopoverIn(el, 10.0, ms);

    private void ApplyBoardAndDisplaySettings(bool applyIconsAndLayout = true)
    {
        try
        {
            var savedBoard = (Color)ColorConverter.ConvertFromString(_settings.LastBoardColorHex);
            SolidBgBorder.Background = new SolidColorBrush(savedBoard);
        }
        catch { }

        _isGridVisible = _settings.WhiteboardGridStyle != WhiteboardGridStyle.None;
        BtnGridToggle.IsChecked = _isGridVisible;
        SyncBgPopoverGridButtons();
        GridOverlay.Visibility = _isGridVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_isGridVisible)
            RedrawTeachingGrid();

        ApplyMediaFitMode();
        if (_hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived))
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;

        double scale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        DockScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DockScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        DockScale.ScaleX = scale;
        DockScale.ScaleY = scale;
        LeftWingScale.ScaleX = scale;
        LeftWingScale.ScaleY = scale;
        RightWingScale.ScaleX = scale;
        RightWingScale.ScaleY = scale;
        LassoBarScale.ScaleX = scale;
        LassoBarScale.ScaleY = scale;
        StatusBadge.Visibility = _settings.ShowStatusBadge ? Visibility.Visible : Visibility.Collapsed;
        UpdatePerfMonitorVisibility();

        double corner = Math.Clamp(_settings.DockCornerRadius, 10.0, 28.0);
        DockCapsule1.CornerRadius = new CornerRadius(corner);
        DockCapsule2.CornerRadius = new CornerRadius(corner);
        A4ControlBar.CornerRadius = new CornerRadius(corner);
        PdfControlBar.CornerRadius = new CornerRadius(corner);
        CameraBottomBar.CornerRadius = new CornerRadius(corner);
        if (applyIconsAndLayout)
        {
            ApplyDockLabelMode();
            SyncDockQuickColorsFromSettings();
            if (_settings.DockSnapMode != DockSnapMode.Manual)
                SnapDockToEdge(_settings.DockSnapMode, animate: false);
            RealignDockAfterLayout();
        }
        ApplyDockDimming(isHovered: false);
        ApplyPptFlipButtonLayout();
        UpdateTouchWingsVisibility();
        UpdateMediaSplitLayout();

        _memoryOptimizer.AutoOptimizeEnabled = _settings.AutoMemoryOptimize;
        _memoryOptimizer.AutoThresholdMb = _settings.AutoMemoryThresholdMb;
        _cameraService.PreferHighResolution = _settings.PreferHighResVisualizer;
        _phoneCastServer.PreferHdDefault = _settings.PreferHighResVisualizer;
    }

    private void ApplyDockLabelMode()
    {
        IconPackManager.ApplyDockMetricsAndIcons(
            _settings,
            [DockCapsule1Panel, DockCapsule2Panel],
            [LeftTouchWing, RightTouchWing, LassoActionBar],
            PageIndicatorText,
            PptPageIndicatorText);
        IconPackManager.ApplyIconPackOnly(PenPopover, _settings.IconPack);
        IconPackManager.ApplyIconPackOnly(EraserPopover, _settings.IconPack);
    }

    private void ApplyDockDimming(bool isHovered)
    {
        double baseOp = Math.Clamp(_settings.DockOpacity, 0.65, 1.0);
        double target = (_settings.DimDockInCursorMode && InkCanvas.ToolMode == ToolMode.Cursor && !isHovered)
            ? Math.Max(0.42, baseOp * 0.56)
            : baseOp;
        MainDock.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(160)));
    }

    private void MainDock_MouseEnter(object sender, MouseEventArgs e) => ApplyDockDimming(isHovered: true);
    private void MainDock_MouseLeave(object sender, MouseEventArgs e) => ApplyDockDimming(isHovered: false);

    private void ApplyPptFlipButtonLayout()
    {
        double offsetY = Math.Clamp(_settings.PptFlipButtonOffsetY, -260.0, 260.0);
        if (_settings.PptFlipButtonAtBottomCorners)
        {
            PptLeftFlipBtn.VerticalAlignment = VerticalAlignment.Bottom;
            PptLeftFlipBtn.Margin = new Thickness(22, 0, 0, 22);
            PptRightFlipBtn.VerticalAlignment = VerticalAlignment.Bottom;
            PptRightFlipBtn.Margin = new Thickness(0, 0, 22, 22);
        }
        else
        {
            PptLeftFlipBtn.VerticalAlignment = VerticalAlignment.Center;
            PptLeftFlipBtn.Margin = new Thickness(14, 0, 0, 0);
            PptRightFlipBtn.VerticalAlignment = VerticalAlignment.Center;
            PptRightFlipBtn.Margin = new Thickness(0, 0, 14, 0);
        }
        PptLeftFlipOffset.Y = offsetY;
        PptRightFlipOffset.Y = offsetY;
        bool showFlip = _isPptActive && _settings.PptShowSideFlipButtons &&
                        _settings.DockSnapMode != DockSnapMode.BottomCenter &&
                        FloatingBall.Visibility != Visibility.Visible;
        Visibility vis = showFlip ? Visibility.Visible : Visibility.Collapsed;
        PptLeftFlipBtn.Visibility = vis;
        PptRightFlipBtn.Visibility = vis;
    }

    private void ApplyMediaFitMode()
    {
        Stretch stretch = _settings.MediaFitMode == MediaFitMode.UniformToFill
            ? Stretch.UniformToFill
            : Stretch.Uniform;
        CameraFeedImage.Stretch = stretch;
        BgImage.Stretch = stretch;
        BgVideo.Stretch = stretch;
        string fitTxt = stretch == Stretch.Uniform ? "自适应" : "铺满";
        CameraFitLabel.Text = fitTxt;
        CameraFitLabelRight.Text = fitTxt;
    }

    private void ApplyToolbarTheme(ToolbarTheme theme)
    {
        ThemeManager.Apply(theme);
        _phoneCastServer.ActiveTheme = theme;
        if (TryFindResource("AccentBrush") is SolidColorBrush accentBrush)
        {
            InkCanvas.ApplyThemeAccent(accentBrush.Color);
            GeometryOverlay.ApplyThemeAccent(accentBrush.Color);
        }

        double corner = theme == ToolbarTheme.MacFrosted
            ? Math.Max(24.0, Math.Clamp(_settings.DockCornerRadius, 10.0, 28.0))
            : Math.Clamp(_settings.DockCornerRadius, 10.0, 28.0);
        DockCapsule1.CornerRadius = new CornerRadius(corner);
        DockCapsule2.CornerRadius = new CornerRadius(corner);
        A4ControlBar.CornerRadius = new CornerRadius(corner);
        PdfControlBar.CornerRadius = new CornerRadius(corner);
        CameraBottomBar.CornerRadius = new CornerRadius(corner);
        DockCapsule2.Margin = theme == ToolbarTheme.MacFrosted ? new Thickness(6, 0, 0, 0) : new Thickness(9, 0, 0, 0);

        // 切换主题后同步更新连续页卡阴影对比度
        if (_hasPdfLoaded && _isPdfScrollMode)
            RebuildPdfScrollCards();
        else if (_isA4ScrollMode && _a4SheetBitmaps.Count > 0)
            RefreshCurrentBoardPageVisual();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        FlushPersistentStateNow(force: true);
        if (!_allowExit && _settings.CloseToTray && _trayIcon?.Visible == true)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void InitializeTrayIcon()
    {
        try
        {
            string? executablePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(executablePath))
                _trayIconImage = System.Drawing.Icon.ExtractAssociatedIcon(executablePath);

            _trayContextMenu = new System.Windows.Forms.ContextMenuStrip();
            _trayContextMenu.Items.Add("显示窗口", null, (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray)));
            _trayContextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            _trayContextMenu.Items.Add("退出程序", null, (_, _) => Dispatcher.BeginInvoke(new Action(ExitFromTray)));

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = _trayIconImage ?? System.Drawing.SystemIcons.Application,
                Text = "InkFlow 流墨教学白板",
                ContextMenuStrip = _trayContextMenu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
        }
        catch
        {
            _trayIcon?.Dispose();
            _trayContextMenu?.Dispose();
            _trayIconImage?.Dispose();
            _trayIcon = null;
            _trayContextMenu = null;
            _trayIconImage = null;
        }
    }

    private void ShowFromTray()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitFromTray()
    {
        _allowExit = true;
        StopAndClearVideo();
        Close();
    }

    private void OnSystemSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        try
        {
            void SaveOnShutdown()
            {
                _allowExit = true;
                FlushPersistentStateNow(force: true);
            }

            if (Dispatcher.CheckAccess())
                SaveOnShutdown();
            else
                Dispatcher.Invoke(SaveOnShutdown, TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    private void ScheduleInkAutoSave()
    {
        _isInkDirty = true;
        if (_inkAutoSaveTimer == null)
        {
            _inkAutoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _inkAutoSaveTimer.Tick += (_, _) =>
            {
                _inkAutoSaveTimer.Stop();
                FlushPersistentStateNow(force: false);
            };
        }
        _inkAutoSaveTimer.Stop();
        _inkAutoSaveTimer.Start();
    }

    private void FlushPersistentStateNow(bool force)
    {
        bool hasPendingSettings = _settingsSaveDebounceTimer != null && _settingsSaveDebounceTimer.IsEnabled;
        if (!force && !_isInkDirty && !hasPendingSettings)
            return;

        _settingsSaveDebounceTimer?.Stop();
        _inkAutoSaveTimer?.Stop();

        try
        {
            var c = InkCanvas.PenColor;
            _settings.LastPenColorHex = $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
            _settings.LastPenThickness = InkCanvas.PenThickness;
            _settings.LastPenStyle = InkCanvas.PenStyle;
            if (SolidBgBorder.Background is SolidColorBrush sb)
            {
                var bg = sb.Color;
                _settings.LastBoardColorHex = $"#{bg.A:X2}{bg.R:X2}{bg.G:X2}{bg.B:X2}";
            }
            SettingsPersistence.Save(_settings);
        }
        catch { }

        try
        {
            InkArchiveService.AutoSaveSession(_screenPage, _boardPages, _currentBoardPageIndex, _isWhiteboardMode);
            _isInkDirty = false;
            _lastSessionFlushUtc = DateTime.UtcNow;
        }
        catch { }

        try
        {
            if (_hasPdfLoaded && _isPdfMemoryReady && (_isPdfMemoryDirty || force))
                SavePdfMemoryNow();
        }
        catch { }
    }

    private void ScheduleSettingsSave()
    {
        if (_settingsSaveDebounceTimer == null)
        {
            _settingsSaveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _settingsSaveDebounceTimer.Tick += (_, _) =>
            {
                _settingsSaveDebounceTimer.Stop();
                SettingsPersistence.Save(_settings);
            };
        }
        _settingsSaveDebounceTimer.Stop();
        _settingsSaveDebounceTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.SessionEnding -= OnSystemSessionEnding;
        _inkAutoSaveTimer?.Stop();
        _settingsSaveDebounceTimer?.Stop();
        _pdfMemorySaveTimer?.Stop();
        if (_isInkDirty || (DateTime.UtcNow - _lastSessionFlushUtc).TotalMilliseconds > 300)
            FlushPersistentStateNow(force: true);
        StopPerfMonitorSampling();
        _ = _cameraService.StopAsync();
        WebRtcReceiverHost.Instance.Stop();
        ChemLabHostService.Instance.Stop();
        ChmlFrpService.Instance.StopAll();
        _phoneCastServer.Dispose();
        _memoryOptimizer.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayContextMenu?.Dispose();
        _trayContextMenu = null;
        _trayIconImage?.Dispose();
        _trayIconImage = null;
        _phoneCastWindow?.Close();
        _settingsWindow?.Close();
        _countdownWindow?.Close();
        _flipClockWindow?.Close();
        _randomPickerWindow?.Close();
        _flashcardWindow?.Close();
        _scoreboardWindow?.Close();
        _boardShareWindow?.Close();
        _pptSync.Dispose();
        _pincoWatcher.Dispose();
        base.OnClosed(e);
    }

    #region Toast, Animations & Auto-Snap Docking

    private void ShowToast(string message)
    {
        ++_toastAnimVersion;
        ToastText.Text = message;
        ToastBadge.Visibility = Visibility.Visible;
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        ToastBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        ToastSlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static void AnimateSlideInLeft(Border panel, TranslateTransform tx)
    {
        panel.Visibility = Visibility.Visible;
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        tx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-24, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private static void AnimateSlideOutLeft(Border panel, TranslateTransform tx)
    {
        if (panel.Visibility != Visibility.Visible) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(panel.Opacity, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (panel.Opacity < 0.05)
                panel.Visibility = Visibility.Collapsed;
        };
        panel.BeginAnimation(OpacityProperty, fade);
        tx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -18, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
    }

    private void SnapDockToEdge(DockSnapMode mode, bool animate)
    {
        ApplyDockSymmetry(mode == DockSnapMode.BottomRight);
        ApplyPptFlipButtonLayout();

        if (mode == DockSnapMode.Manual)
            return;

        DockContainer.UpdateLayout();
        double scale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        double rawW = DockContainer.ActualWidth > 0 ? DockContainer.ActualWidth : 860;
        double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double targetLeft = ComputeDockLeft(mode, scale, rawW, screenW);

        double bottomMargin = Math.Clamp(_settings.DockBottomMargin, 4.0, 240.0);
        Canvas.SetTop(DockContainer, double.NaN);
        Canvas.SetBottom(DockContainer, bottomMargin);

        int animVer = ++_dockSnapAnimVersion;
        double currentLeft = Canvas.GetLeft(DockContainer);
        if (!animate || double.IsNaN(currentLeft))
        {
            DockContainer.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(DockContainer, targetLeft);
            return;
        }

        var anim = new DoubleAnimation
        {
            From = currentLeft,
            To = targetLeft,
            Duration = TimeSpan.FromMilliseconds(280),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        anim.Completed += (_, _) =>
        {
            if (animVer == _dockSnapAnimVersion)
                Canvas.SetLeft(DockContainer, targetLeft);
        };
        DockContainer.BeginAnimation(Canvas.LeftProperty, anim);
    }

    private void ApplyDockSymmetry(bool mirrorForRight)
    {
        if (_isDockMirrored == mirrorForRight)
            return;

        _isDockMirrored = mirrorForRight;

        // 交换主副胶囊位置，使吸附右下角时核心书写胶囊紧贴右下角边缘，同时保留 A4/PDF 同排浮岛
        MainDock.Children.Clear();
        double gap = _settings.ToolbarTheme == ToolbarTheme.MacFrosted ? 6.0 : 9.0;
        if (mirrorForRight)
        {
            A4ControlBar.Margin = new Thickness(0, 0, gap, 0);
            PdfControlBar.Margin = new Thickness(0, 0, gap, 0);
            CameraBottomBar.Margin = new Thickness(0, 0, gap, 0);
            DockCapsule2.Margin = new Thickness(0);
            DockCapsule1.Margin = new Thickness(gap, 0, 0, 0);
            MainDock.Children.Add(A4ControlBar);
            MainDock.Children.Add(PdfControlBar);
            MainDock.Children.Add(CameraBottomBar);
            MainDock.Children.Add(DockCapsule2);
            MainDock.Children.Add(DockCapsule1);
        }
        else
        {
            DockCapsule1.Margin = new Thickness(0);
            DockCapsule2.Margin = new Thickness(gap, 0, 0, 0);
            A4ControlBar.Margin = new Thickness(gap, 0, 0, 0);
            PdfControlBar.Margin = new Thickness(gap, 0, 0, 0);
            CameraBottomBar.Margin = new Thickness(gap, 0, 0, 0);
            MainDock.Children.Add(DockCapsule1);
            MainDock.Children.Add(DockCapsule2);
            MainDock.Children.Add(A4ControlBar);
            MainDock.Children.Add(PdfControlBar);
            MainDock.Children.Add(CameraBottomBar);
        }

        ReversePanelChildren(DockCapsule1Panel);
        ReversePanelChildren(DockCapsule2Panel);
    }

    private void RealignDockAfterLayout()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_settings.DockSnapMode != DockSnapMode.Manual)
            {
                SnapDockToEdge(_settings.DockSnapMode, animate: false);
            }
            else
            {
                DockContainer.UpdateLayout();
                double scale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
                double rawW = DockContainer.ActualWidth > 0 ? DockContainer.ActualWidth : 860;
                double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
                double left = Canvas.GetLeft(DockContainer);
                if (!double.IsNaN(left))
                    Canvas.SetLeft(DockContainer, ClampDockLeft(left, scale, rawW, screenW));
            }
        });
    }

    private static double ComputeDockLeft(DockSnapMode mode, double scale, double rawW, double screenW)
    {
        double visualW = rawW * scale;
        double leftShift = rawW * 0.5 * (1.0 - scale);
        double desired = mode switch
        {
            DockSnapMode.BottomLeft => 22.0 - leftShift,
            DockSnapMode.BottomRight => (screenW - visualW - 22.0) - leftShift,
            _ => (screenW - rawW) * 0.5
        };
        return ClampDockLeft(desired, scale, rawW, screenW);
    }

    private static double ClampDockLeft(double rawLeft, double scale, double rawW, double screenW)
    {
        double visualW = rawW * scale;
        double leftShift = rawW * 0.5 * (1.0 - scale);
        if (visualW >= screenW - 16.0)
            return (screenW - rawW) * 0.5;
        double minLeft = 8.0 - leftShift;
        double maxLeft = screenW - visualW - 8.0 - leftShift;
        return Math.Clamp(rawLeft, minLeft, maxLeft);
    }

    private static void ReversePanelChildren(Panel panel)
    {
        var items = new UIElement[panel.Children.Count];
        panel.Children.CopyTo(items, 0);
        panel.Children.Clear();
        for (int i = items.Length - 1; i >= 0; i--)
            panel.Children.Add(items[i]);
    }

    private void DetachPopoversToOverlayCanvas()
    {
        Border[] popovers =
        [
            EraserPopover,
            PenPopover,
            ShapePopover,
            BgPopover,
            ToolsPopover,
            StickerPopover,
            AddPageTemplatePopover
        ];

        foreach (var popover in popovers)
        {
            if (popover.Parent is Panel parent && !ReferenceEquals(parent, UiOverlayCanvas))
            {
                parent.Children.Remove(popover);
                popover.Margin = new Thickness(0);
                popover.HorizontalAlignment = HorizontalAlignment.Left;
                popover.VerticalAlignment = VerticalAlignment.Bottom;
                Panel.SetZIndex(popover, 50);
                UiOverlayCanvas.Children.Add(popover);
            }
        }
    }

    private FrameworkElement? ResolvePopoverAnchor(Border popover)
    {
        if (ReferenceEquals(popover, PenPopover)) return BtnPen;
        if (ReferenceEquals(popover, EraserPopover)) return BtnEraser;
        if (ReferenceEquals(popover, ShapePopover)) return BtnShape;
        if (ReferenceEquals(popover, BgPopover)) return BtnBackgroundPanel;
        if (ReferenceEquals(popover, ToolsPopover)) return BtnTools;
        if (ReferenceEquals(popover, StickerPopover)) return BtnStickersDock;
        return MainDock;
    }

    private void PositionPopoverAboveAnchor(Border popover, FrameworkElement? anchor, out double originXRatio)
    {
        double dockScale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        double canvasW = UiOverlayCanvas.ActualWidth > 0 ? UiOverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
        double canvasH = UiOverlayCanvas.ActualHeight > 0 ? UiOverlayCanvas.ActualHeight : (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight);

        popover.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double rawW = popover.DesiredSize.Width > 1.0 ? popover.DesiredSize.Width : (popover.ActualWidth > 1.0 ? popover.ActualWidth : 360.0);
        double rawH = popover.DesiredSize.Height > 1.0 ? popover.DesiredSize.Height : (popover.ActualHeight > 1.0 ? popover.ActualHeight : 240.0);

        FrameworkElement targetAnchor = (anchor != null && anchor.IsVisible && anchor.ActualWidth > 1.0)
            ? anchor
            : MainDock;

        double anchorCenterX = canvasW * 0.5;
        double dockTopY = canvasH - 86.0;

        try
        {
            if (targetAnchor.IsVisible && targetAnchor.ActualWidth > 1.0)
            {
                Point pt = targetAnchor.TransformToAncestor(UiOverlayCanvas).Transform(new Point(targetAnchor.ActualWidth * 0.5, 0));
                anchorCenterX = pt.X;
            }
            if (MainDock.IsVisible && MainDock.ActualHeight > 1.0)
            {
                Point dockPt = MainDock.TransformToAncestor(UiOverlayCanvas).Transform(new Point(0, 0));
                dockTopY = dockPt.Y;
            }
        }
        catch { }

        double visualW = rawW * dockScale;
        double maxVisualLeft = Math.Max(10.0, canvasW - visualW - 10.0);
        double clampedVisualLeft = Math.Clamp(anchorCenterX - visualW * 0.5, 10.0, maxVisualLeft);
        originXRatio = Math.Clamp((anchorCenterX - clampedVisualLeft) / Math.Max(1.0, visualW), 0.12, 0.88);

        double canvasLeft = clampedVisualLeft - rawW * originXRatio * (1.0 - dockScale);
        double bottom = Math.Clamp(canvasH - dockTopY + 10.0, 10.0, Math.Max(10.0, canvasH - rawH * dockScale - 10.0));

        Canvas.SetTop(popover, double.NaN);
        Canvas.SetLeft(popover, canvasLeft);
        Canvas.SetBottom(popover, bottom);
    }

    private void ShowPopoverAnimated(Border popover)
    {
        // 强制保持 DockContainer 以 Canvas.Bottom 锚定，且二级菜单独立挂载于 UiOverlayCanvas，彻底杜绝主栏下沉或位移
        EnsureDockAnchoredAtBottom();
        PopoverDismissBackdrop.Visibility = _settings.EnableOutsideClickClosePopover ? Visibility.Visible : Visibility.Collapsed;

        int gen = _popoverAnimGen.TryGetValue(popover, out int prev) ? prev + 1 : 1;
        _popoverAnimGen[popover] = gen;

        double dockScale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        popover.BeginAnimation(OpacityProperty, null);
        bool needsPostLayout = popover.ActualWidth < 1.0;
        popover.Visibility = Visibility.Visible;
        PositionPopoverAboveAnchor(popover, ResolvePopoverAnchor(popover), out double originXRatio);
        popover.RenderTransformOrigin = new Point(originXRatio, 1.0);
        popover.Opacity = 0;

        if (needsPostLayout)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_popoverAnimGen.TryGetValue(popover, out int cur) && cur == gen && popover.Visibility == Visibility.Visible)
                {
                    PositionPopoverAboveAnchor(popover, ResolvePopoverAnchor(popover), out double updatedOriginX);
                    popover.RenderTransformOrigin = new Point(updatedOriginX, 1.0);
                }
            });
        }

        if (popover.RenderTransform is not TransformGroup tg || tg.Children.Count < 2 ||
            tg.Children[0] is not ScaleTransform || tg.Children[1] is not TranslateTransform)
        {
            tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(dockScale, dockScale));
            tg.Children.Add(new TranslateTransform(0, 0));
            popover.RenderTransform = tg;
        }

        var st = (ScaleTransform)tg.Children[0];
        var tt = (TranslateTransform)tg.Children[1];
        st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        tt.BeginAnimation(TranslateTransform.YProperty, null);
        st.ScaleX = dockScale;
        st.ScaleY = dockScale;
        tt.Y = 0;

        var extendEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = fadeEase,
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (_popoverAnimGen.TryGetValue(popover, out int cur) && cur == gen)
                popover.Opacity = 1.0;
        };
        popover.BeginAnimation(OpacityProperty, fade);

        var scaleXAnim = new DoubleAnimation(dockScale * 0.76, dockScale, TimeSpan.FromMilliseconds(270))
        {
            EasingFunction = extendEase,
            FillBehavior = FillBehavior.Stop
        };
        var scaleYAnim = new DoubleAnimation(dockScale * 0.14, dockScale, TimeSpan.FromMilliseconds(270))
        {
            EasingFunction = extendEase,
            FillBehavior = FillBehavior.Stop
        };
        var slideAnim = new DoubleAnimation(24.0, 0.0, TimeSpan.FromMilliseconds(270))
        {
            EasingFunction = extendEase,
            FillBehavior = FillBehavior.Stop
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim);
        tt.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    private void EnsureDockAnchoredAtBottom()
    {
        double top = Canvas.GetTop(DockContainer);
        if (!double.IsNaN(top))
        {
            double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            double dockH = DockContainer.ActualHeight > 0 ? DockContainer.ActualHeight : 64;
            double convertedBottom = Math.Max(8.0, h - top - dockH);
            Canvas.SetTop(DockContainer, double.NaN);
            Canvas.SetBottom(DockContainer, convertedBottom);
        }
        else if (double.IsNaN(Canvas.GetBottom(DockContainer)))
        {
            Canvas.SetBottom(DockContainer, Math.Clamp(_settings.DockBottomMargin, 4.0, 240.0));
        }
    }

    private void HidePopoverAnimated(Border popover, bool immediate = false)
    {
        int gen = _popoverAnimGen.TryGetValue(popover, out int prev) ? prev + 1 : 1;
        _popoverAnimGen[popover] = gen;

        if (popover.Visibility != Visibility.Visible)
            return;

        if (immediate)
        {
            popover.BeginAnimation(OpacityProperty, null);
            popover.Opacity = 1;
            popover.Visibility = Visibility.Collapsed;
            return;
        }

        double dockScale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        var retractEase = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeEase = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(popover.Opacity, 0, TimeSpan.FromMilliseconds(175))
        {
            BeginTime = TimeSpan.FromMilliseconds(20),
            EasingFunction = fadeEase,
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (_popoverAnimGen.TryGetValue(popover, out int cur) && cur == gen)
            {
                popover.Opacity = 1;
                popover.Visibility = Visibility.Collapsed;
            }
        };
        popover.BeginAnimation(OpacityProperty, fade);

        if (popover.RenderTransform is TransformGroup tg && tg.Children.Count >= 2 &&
            tg.Children[0] is ScaleTransform st && tg.Children[1] is TranslateTransform tt)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(dockScale, dockScale * 0.78, TimeSpan.FromMilliseconds(190)) { EasingFunction = retractEase, FillBehavior = FillBehavior.Stop });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(dockScale, dockScale * 0.12, TimeSpan.FromMilliseconds(190)) { EasingFunction = retractEase, FillBehavior = FillBehavior.Stop });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 22, TimeSpan.FromMilliseconds(190)) { EasingFunction = retractEase, FillBehavior = FillBehavior.Stop });
        }
    }

    private void RealignDockImmediate()
    {
        DockContainer.UpdateLayout();
        if (_settings.DockSnapMode != DockSnapMode.Manual)
        {
            SnapDockToEdge(_settings.DockSnapMode, animate: false);
        }
        else
        {
            double scale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
            double rawW = DockContainer.ActualWidth > 0 ? DockContainer.ActualWidth : 860;
            double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double left = Canvas.GetLeft(DockContainer);
            if (!double.IsNaN(left))
                Canvas.SetLeft(DockContainer, ClampDockLeft(left, scale, rawW, screenW));
        }
    }

    #endregion

    #region Dedicated Settings Module

    private void BtnOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (InkCanvas.HasSelection) InkCanvas.ClearSelection();
        CloseAllPopovers();

        if (_settingsWindow != null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings)
        {
            Owner = this
        };
        _settingsWindow.SettingsUpdated += (_, _) =>
        {
            _pptSync.IsEnabled = _settings.EnablePptSync;
            _pincoWatcher.IsEnabled = _settings.AutoCloseSeewoPincoAnnotation;
            _pincoWatcher.AutoKillPincoProcess = _settings.AutoKillSeewoPincoProcess;
            _pincoWatcher.AutoReplaceWhiteboard = _settings.AutoReplaceSeewoWhiteboard;
            _pincoWatcher.AutoReplaceCamera = _settings.AutoReplaceSeewoCamera;
            if (_pincoWatcher.IsEnabled || _pincoWatcher.AutoKillPincoProcess || _pincoWatcher.AutoReplaceWhiteboard || _pincoWatcher.AutoReplaceCamera)
                _pincoWatcher.Start();
            else
                _pincoWatcher.Stop();

            if (Enum.IsDefined(_settings.LastPenStyle) && InkCanvas.PenStyle != _settings.LastPenStyle)
            {
                InkCanvas.PenStyle = _settings.LastPenStyle;
                BtnStyleCalligraphy.IsChecked = _settings.LastPenStyle == PenStyle.SeewoCalligraphy;
                BtnStyleBallpoint.IsChecked = _settings.LastPenStyle == PenStyle.Ballpoint;
                BtnStyleHighlighter.IsChecked = _settings.LastPenStyle == PenStyle.Highlighter;
                BtnStyleTape.IsChecked = _settings.LastPenStyle == PenStyle.Tape;
                BtnStyleLaser.IsChecked = _settings.LastPenStyle == PenStyle.Laser;
            }

            if (InkCanvas.PenStyle == PenStyle.Laser)
            {
                InkCanvas.PenColor = _settings.Laser.Color;
                PenColorDot.Fill = new SolidColorBrush(_settings.Laser.Color);
                FloatingBallColorDot.Fill = new SolidColorBrush(_settings.Laser.Color);
                _isUiReady = false;
                ThicknessSlider.Value = Math.Clamp(_settings.Laser.Size, 2.0, 26.0);
                ThicknessValueText.Text = $"{ThicknessSlider.Value:0.0}px";
                InkCanvas.PenThickness = ThicknessSlider.Value;
                _isUiReady = true;
            }
            else
            {
                _isUiReady = false;
                ThicknessSlider.Value = Math.Clamp(_settings.LastPenThickness, 0.3, 26.0);
                ThicknessValueText.Text = $"{ThicknessSlider.Value:0.0}px";
                InkCanvas.PenThickness = ThicknessSlider.Value;
                _isUiReady = true;
            }

            bool themeChanged = _lastAppliedTheme != _settings.ToolbarTheme;
            bool dockAppearanceChanged =
                _lastAppliedIconPack != _settings.IconPack ||
                Math.Abs(_lastAppliedDockScale - _settings.DockScaleFactor) > 0.001 ||
                Math.Abs(_lastAppliedUiFont - _settings.UiFontSize) > 0.05 ||
                Math.Abs(_lastAppliedUiIcon - _settings.UiIconSize) > 0.05 ||
                _lastAppliedShowLabels != _settings.ShowDockButtonLabels ||
                _lastAppliedShowQuickColors != _settings.ShowDockQuickColors;

            ApplyBoardAndDisplaySettings(applyIconsAndLayout: dockAppearanceChanged);
            SyncPenPopoverFromSettings();
            if (themeChanged)
            {
                _lastAppliedTheme = _settings.ToolbarTheme;
                ApplyToolbarTheme(_settings.ToolbarTheme);
            }
            if (dockAppearanceChanged)
            {
                _lastAppliedIconPack = _settings.IconPack;
                _lastAppliedDockScale = _settings.DockScaleFactor;
                _lastAppliedUiFont = _settings.UiFontSize;
                _lastAppliedUiIcon = _settings.UiIconSize;
                _lastAppliedShowLabels = _settings.ShowDockButtonLabels;
                _lastAppliedShowQuickColors = _settings.ShowDockQuickColors;
            }
            ScheduleSettingsSave();
            UpdateStatusBadge();
        };
        _settingsWindow.ExitAppRequested += (_, _) =>
        {
            _allowExit = true;
            StopAndClearVideo();
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease };
            var slide = new DoubleAnimation(0, 26, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease };
            fade.Completed += (_, _) => Close();
            DockEntranceTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
            RootGrid.BeginAnimation(OpacityProperty, fade);
        };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    #endregion

    #region Tool & Mode Management

    private void ApplyToolMode(ToolMode mode)
    {
        if (mode != ToolMode.Lasso)
        {
            _returnToPenAfterCircleLasso = false;
            if (InkCanvas.HasSelection)
                InkCanvas.ClearSelection();
        }

        InkCanvas.ToolMode = mode;

        BtnCursor.IsChecked = mode == ToolMode.Cursor;
        BtnPen.IsChecked = mode == ToolMode.Pen;
        BtnLasso.IsChecked = mode == ToolMode.Lasso;
        BtnEraser.IsChecked = mode == ToolMode.Eraser;
        BtnTools.IsChecked = false;
        BtnShape.IsChecked = mode is not (ToolMode.Cursor or ToolMode.Pen or ToolMode.Lasso or ToolMode.Eraser);

        bool webRtcInteractive = _hasPhoneCastActive && _isWebRtcDirectActive && !_isViewingCapturedPhoto;
        if (!_isWhiteboardMode && !webRtcInteractive)
        {
            ScreenHitLayer.Background = mode == ToolMode.Cursor ? null : ScreenHitBrush;
            InkCanvas.IsHitTestVisible = mode != ToolMode.Cursor;
        }
        else
        {
            ScreenHitLayer.Background = webRtcInteractive ? ScreenHitBrush : null;
            // 白板 / 展台 / PDF / WebRTC 直连模式下，鼠标模式保持 InkCanvas 可命中，以支持单指拖动与双指缩放
            InkCanvas.IsHitTestVisible = true;
        }

        StickerOverlayCanvas.IsHitTestVisible = mode is ToolMode.Lasso or ToolMode.Cursor;
        UpdateStatusBadge();
        ApplyDockDimming(isHovered: false);
    }

    private void SetWhiteboardMode(bool enabled)
    {
        _isWhiteboardMode = enabled;
        InkCanvas.IsWhiteboardMode = enabled;
        BtnWhiteboardMode.IsChecked = enabled;
        bool wasBoard = WhiteboardBgLayer.Visibility == Visibility.Visible;
        if (enabled)
        {
            WhiteboardBgLayer.BeginAnimation(OpacityProperty, null);
            WhiteboardBgLayer.Visibility = Visibility.Visible;
            if (!wasBoard)
                FadeInElement(WhiteboardBgLayer, 200);
            else
                WhiteboardBgLayer.Opacity = 1;
        }
        else if (wasBoard)
        {
            var fadeOut = new DoubleAnimation(WhiteboardBgLayer.Opacity, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isWhiteboardMode)
                    WhiteboardBgLayer.Visibility = Visibility.Collapsed;
            };
            WhiteboardBgLayer.BeginAnimation(OpacityProperty, fadeOut);
        }
        else
        {
            WhiteboardBgLayer.Visibility = Visibility.Collapsed;
        }
        bool camOrCastActive = _hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived);
        PageControlsPanel.Visibility = enabled && !_hasPdfLoaded && !_isA4ScrollMode && !camOrCastActive ? Visibility.Visible : Visibility.Collapsed;
        A4ControlBar.Visibility = enabled && !_hasPdfLoaded && _isA4ScrollMode ? Visibility.Visible : Visibility.Collapsed;
        PdfSidebar.Visibility = enabled && _hasPdfLoaded && _isPdfSidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        VideoControlBar.Visibility = enabled && _hasVideoBackground ? Visibility.Visible : Visibility.Collapsed;
        UpdateMediaSplitLayout();
        ModeBtnLabel.Text = enabled ? "桌面" : "白板";

        if (enabled)
        {
            if (_hasPdfLoaded)
            {
                InkCanvas.SetPage(_isPdfScrollMode ? _pdfScrollInkPage : GetOrCreatePdfSinglePage(_pdfCurrentPageIndex));
            }
            else
            {
                InkCanvas.SetPage(_boardPages[_currentBoardPageIndex]);
                RefreshCurrentBoardPageVisual();
            }
            ApplyToolMode(InkCanvas.ToolMode == ToolMode.Cursor ? ToolMode.Pen : InkCanvas.ToolMode);
        }
        else
        {
            InkCanvas.SetPage(_isPptActive ? GetOrCreatePptPage(_currentPptSlide) : _screenPage);
            ApplyToolMode(InkCanvas.ToolMode);
        }

        UpdateToolbarState();
        UpdateStatusBadge();
        SnapDockToEdge(_settings.DockSnapMode, animate: true);
    }

    private void UpdateToolbarState()
    {
        BtnUndo.IsEnabled = InkCanvas.CurrentPage.CanUndo;
        BtnRedo.IsEnabled = InkCanvas.CurrentPage.CanRedo;
        BtnDeletePage.IsEnabled = _boardPages.Count > 1;
        PageIndicatorText.Text = $"{_currentBoardPageIndex + 1} / {_boardPages.Count}";
        PptPageIndicatorText.Text = $"{_currentPptSlide}/{_totalPptSlides}";

        bool isPen = InkCanvas.ToolMode == ToolMode.Pen;
        bool isEraser = InkCanvas.ToolMode == ToolMode.Eraser;
        WingLeftPenBtn.IsChecked = isPen;
        WingRightPenBtn.IsChecked = isPen;
        WingLeftEraserBtn.IsChecked = isEraser;
        WingRightEraserBtn.IsChecked = isEraser;
        WingLeftBoardBtn.IsChecked = _isWhiteboardMode;
        WingRightBoardBtn.IsChecked = _isWhiteboardMode;
    }

    private void UpdateStatusBadge()
    {
        if (_isPalmActive)
        {
            StatusText.Text = "手掌擦除中...";
            ModeDot.Fill = TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
            return;
        }

        string modeName = _isWhiteboardMode
            ? (_hasPhoneCastActive && _phoneCastFirstFrameReceived ? _phoneCastServer.ActiveSourceLabel
                : (_hasCameraActive ? "实物展台（摄像头）" : (_hasVideoBackground ? "教学白板 · 视频背景" : "教学白板")))
            : (_hasPhoneCastActive && _isWebRtcDirectActive
                ? "⚡ WebRTC 极速直连"
                : (_isPptActive
                    ? $"PPT 放映联动 ({_currentPptSlide}/{_totalPptSlides})"
                    : (InkCanvas.ToolMode == ToolMode.Cursor ? "桌面穿透模式" : "屏幕批注（实时背景）")));

        string toolName = InkCanvas.ToolMode switch
        {
            ToolMode.Cursor => "鼠标交互",
            ToolMode.AutoShape => "智能图形（自动识别）",
            ToolMode.Lasso => "套索选笔",
            ToolMode.Eraser => _settings.EraserMode == EraserMode.VectorSplit ? "精准橡皮" : "整笔橡皮",
            ToolMode.ShapeLine => "直线",
            ToolMode.ShapeDashedLine => "虚线",
            ToolMode.ShapeArrow => "箭头",
            ToolMode.ShapeDoubleArrow => "双向箭头",
            ToolMode.ShapeRect => "矩形",
            ToolMode.ShapeRoundedRect => "圆角矩形",
            ToolMode.ShapeEllipse => "椭圆/圆",
            ToolMode.ShapeCenterCircle => "圆心圆（按住拖半径）",
            ToolMode.ShapeThreePointCircle => "三点圆（依次点 3 点）",
            ToolMode.ShapeTriangle => "三角形",
            ToolMode.ShapeRightTriangle => "直角三角",
            ToolMode.ShapeDiamond => "菱形",
            ToolMode.ShapeStar => "五角星",
            ToolMode.ShapeAxes => "坐标系",
            ToolMode.ShapeCuboid => "长方体",
            ToolMode.ShapeCylinder => "圆柱",
            ToolMode.ShapeCone => "圆锥",
            ToolMode.ShapeSphere => "球体",
            _ => InkCanvas.PenStyle switch
            {
                PenStyle.SeewoCalligraphy => $"希沃笔锋 · 去抖{_settings.Brush.DebouncePasses}",
                PenStyle.Ballpoint => "圆珠笔",
                PenStyle.Highlighter => "荧光笔",
                PenStyle.Laser => _settings.Laser.Mode == LaserMode.Dot ? "点状激光" : "拖尾激光",
                _ => "画笔"
            }
        };

        StatusText.Text = $"{modeName} · {toolName}";
        ModeDot.Fill = InkCanvas.ToolMode == ToolMode.Cursor
            ? new SolidColorBrush(Color.FromRgb(156, 163, 175))
            : (TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue);
    }

    private void CloseAllPopovers(bool immediate = false)
    {
        PopoverDismissBackdrop.Visibility = Visibility.Collapsed;
        HidePopoverAnimated(PenPopover, immediate);
        HidePopoverAnimated(EraserPopover, immediate);
        HidePopoverAnimated(ShapePopover, immediate);
        HidePopoverAnimated(BgPopover, immediate);
        HidePopoverAnimated(ToolsPopover, immediate);
        HidePopoverAnimated(StickerPopover, immediate);
        HidePopoverAnimated(AddPageTemplatePopover, immediate);
        BtnBackgroundPanel.IsChecked = false;
        BtnStickersDock.IsChecked = false;
        BtnTools.IsChecked = false;
    }

    private void PopoverDismissBackdrop_Down(object sender, InputEventArgs e)
    {
        if (e is MouseEventArgs me && me.StylusDevice != null && TouchNumericDrag.IsRecentDirectTouchTap(this, 240))
        {
            e.Handled = true;
            return;
        }
        CloseAllPopovers();
        e.Handled = true;
    }

    private void BtnClosePopovers_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (PopoverDismissBackdrop.Visibility == Visibility.Visible)
            CloseAllPopovers(immediate: true);
    }

    #endregion

    #region PPT Slideshow Sync

    private void OnPptStateChanged(object? sender, PptSlideState state)
    {
        _isPptActive = state.IsSlideShowActive;
        _currentPptSlide = Math.Max(1, state.CurrentSlideIndex);
        _totalPptSlides = Math.Max(1, state.TotalSlides);

        Visibility pptVis = _isPptActive ? Visibility.Visible : Visibility.Collapsed;
        PptControlsPanel.Visibility = pptVis;
        ApplyPptFlipButtonLayout();

        if (_isPptActive)
        {
            if (DockContainer.Visibility != Visibility.Visible)
            {
                FloatingBall.Visibility = Visibility.Collapsed;
                DockContainer.Visibility = Visibility.Visible;
                PlayDockEntranceAnimation();
            }
            if (_isWhiteboardMode)
                SetWhiteboardMode(false);
            InkCanvas.SetPage(GetOrCreatePptPage(_currentPptSlide));
            if (_settings.PptAutoSwitchPenOnShow && InkCanvas.ToolMode == ToolMode.Cursor)
                ApplyToolMode(ToolMode.Pen);
        }
        else if (!_isWhiteboardMode)
        {
            InkCanvas.SetPage(_screenPage);
            if (_settings.PptAutoSwitchPenOnShow && InkCanvas.ToolMode != ToolMode.Cursor)
                ApplyToolMode(ToolMode.Cursor);
        }

        UpdateToolbarState();
        UpdateStatusBadge();
        SnapDockToEdge(_settings.DockSnapMode, animate: true);
    }

    private WhiteboardPage GetOrCreatePptPage(int slideIndex)
    {
        if (!_pptSlidePages.TryGetValue(slideIndex, out var page))
        {
            page = new WhiteboardPage();
            _pptSlidePages[slideIndex] = page;
        }
        return page;
    }

    private void BtnPptPrev_Click(object sender, RoutedEventArgs e) => _pptSync.PreviousSlide();
    private void BtnPptNext_Click(object sender, RoutedEventArgs e) => _pptSync.NextSlide();
    private void BtnPptExit_Click(object sender, RoutedEventArgs e) => _pptSync.ExitSlideShow();

    #endregion

    #region Toolbar Click Handlers

    private void ToolCursor_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        ApplyToolMode(ToolMode.Cursor);
        SnapDockToEdge(_settings.DockSnapMode, animate: true);
    }

    private void ToolPen_Click(object sender, RoutedEventArgs e)
    {
        bool wasPen = InkCanvas.ToolMode == ToolMode.Pen;
        ApplyToolMode(ToolMode.Pen);
        SnapDockToEdge(_settings.DockSnapMode, animate: true);

        if (wasPen)
        {
            bool show = PenPopover.Visibility != Visibility.Visible;
            CloseAllPopovers(immediate: show);
            if (show)
            {
                PenPopoverScroll.ScrollToTop();
                ShowPopoverAnimated(PenPopover);
            }
        }
        else
        {
            CloseAllPopovers();
        }
    }

    private void ToolShape_Click(object sender, RoutedEventArgs e)
    {
        if (InkCanvas.HasSelection) InkCanvas.ClearSelection();
        bool wasInShapeGroup = InkCanvas.ToolMode is not (ToolMode.Cursor or ToolMode.Pen or ToolMode.Lasso or ToolMode.Eraser);
        if (!wasInShapeGroup)
        {
            // 点一下图形：默认直接进入「画笔自动识别」模式
            CloseAllPopovers();
            ApplyToolMode(ToolMode.AutoShape);
            ShowToast("智能图形画笔：手绘自动识别（再点「图形」选择具体形状或画函数）");
            return;
        }

        // 再点一下图形：打开图形与函数选择界面
        bool show = ShapePopover.Visibility != Visibility.Visible;
        CloseAllPopovers(immediate: show);
        if (show)
            ShowPopoverAnimated(ShapePopover);
        BtnShape.IsChecked = true;
    }

    private void BtnTools_Click(object sender, RoutedEventArgs e)
    {
        if (InkCanvas.HasSelection) InkCanvas.ClearSelection();
        bool show = ToolsPopover.Visibility != Visibility.Visible;
        CloseAllPopovers(immediate: show);
        if (show)
        {
            UpdateToolsMemoryBadge();
            ShowPopoverAnimated(ToolsPopover);
        }
        BtnTools.IsChecked = show;
    }

    private void UpdateToolsMemoryBadge()
    {
        var sys = MemoryOptimizerService.GetSystemMemoryInfo();
        double procMb = MemoryOptimizerService.GetCurrentMemoryMb();
        ToolsMemLabel.Text = sys.TotalMb > 0 ? $"内存 {sys.LoadPercent}%" : $"内存 {procMb:0}M";
        ToolsMemLabel.Foreground = sys.LoadPercent >= 85
            ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
            : (sys.LoadPercent >= 75
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : (Brush)FindResource("TextPrimaryBrush"));
        BtnToolsOptimizeMemory.ToolTip = sys.TotalMb > 0
            ? $"系统内存占用 {sys.LoadPercent}%（{sys.UsedMb / 1024.0:0.0} / {sys.TotalMb / 1024.0:0.0} GB）· 本软件 {procMb:0} MB，点击清理"
            : $"当前进程内存 {procMb:0} MB，点击立即清理";
    }

    private void ShapeSelect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<ToolMode>(tag, out var shapeMode))
        {
            CloseAllPopovers();
            ApplyToolMode(shapeMode);
        }
    }

    private void ToolEraser_Click(object sender, RoutedEventArgs e)
    {
        bool wasEraser = InkCanvas.ToolMode == ToolMode.Eraser;
        ApplyToolMode(ToolMode.Eraser);
        SnapDockToEdge(_settings.DockSnapMode, animate: true);

        if (wasEraser)
        {
            bool show = EraserPopover.Visibility != Visibility.Visible;
            CloseAllPopovers(immediate: show);
            if (show)
            {
                SyncEraserPopoverFromSettings();
                ShowPopoverAnimated(EraserPopover);
            }
        }
        else
        {
            CloseAllPopovers();
        }
    }

    private void SyncEraserPopoverFromSettings()
    {
        if (!_isUiReady) return;
        _isUiReady = false;
        PopBtnEraserVector.IsChecked = _settings.EraserMode == EraserMode.VectorSplit;
        PopBtnEraserWhole.IsChecked = _settings.EraserMode == EraserMode.WholeStroke;
        PopBtnEraserCircle.IsChecked = _settings.EraserShape == EraserShape.Circle;
        PopBtnEraserRect.IsChecked = _settings.EraserShape == EraserShape.Rectangle;
        double r = Math.Clamp(_settings.EraserRadius, 6, 220);
        PopEraserSizeSlider.Value = r;
        PopEraserSizeText.Text = $"{Math.Round(r)}px";
        bool isWhole = _settings.EraserMode == EraserMode.WholeStroke;
        PopEraserSizeSection.IsEnabled = !isWhole;
        PopEraserSizeSection.Opacity = isWhole ? 0.42 : 1.0;
        PopChkPalmEraser.IsChecked = _settings.EnablePalmEraser;
        PopChkEraserScribble.IsChecked = _settings.EnableScribbleErase;
        _isUiReady = true;
    }

    private void PopEraserMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<EraserMode>(tag, out var mode))
        {
            _settings.EraserMode = mode;
            PopBtnEraserVector.IsChecked = mode == EraserMode.VectorSplit;
            PopBtnEraserWhole.IsChecked = mode == EraserMode.WholeStroke;
            bool isWhole = mode == EraserMode.WholeStroke;
            PopEraserSizeSection.IsEnabled = !isWhole;
            PopEraserSizeSection.Opacity = isWhole ? 0.42 : 1.0;
            InkCanvas.Settings = _settings;
            SettingsPersistence.Save(_settings);
        }
    }

    private void PopEraserShape_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<EraserShape>(tag, out var shape))
        {
            _settings.EraserShape = shape;
            PopBtnEraserCircle.IsChecked = shape == EraserShape.Circle;
            PopBtnEraserRect.IsChecked = shape == EraserShape.Rectangle;
            InkCanvas.Settings = _settings;
            SettingsPersistence.Save(_settings);
            UpdateStatusBadge();
        }
    }

    private void PopEraserSizePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && double.TryParse(tag, out double size))
        {
            PopEraserSizeSlider.Value = Math.Clamp(size, 6, 220);
        }
    }

    private void PopEraserSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        double r = Math.Clamp(Math.Round(PopEraserSizeSlider.Value), 6, 220);
        _settings.EraserRadius = r;
        PopEraserSizeText.Text = $"{r:0}px";
        InkCanvas.Settings = _settings;
        SettingsPersistence.Save(_settings);
    }

    private void PopEraserToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isUiReady) return;
        _settings.EnablePalmEraser = PopChkPalmEraser.IsChecked == true;
        _settings.EnableScribbleErase = PopChkEraserScribble.IsChecked == true;
        InkCanvas.Settings = _settings;
        SettingsPersistence.Save(_settings);
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        if (InkCanvas.HasSelection) InkCanvas.ClearSelection();
        CloseAllPopovers();
        DateTime now = DateTime.UtcNow;
        bool isDoubleTap = (now - _lastClearClickUtc).TotalMilliseconds <= 480;
        _lastClearClickUtc = now;

        int count = InkCanvas.CurrentPage.Strokes.Count;
        if (count > 0)
        {
            if (_settings.EnableClearConfirm && !isDoubleTap && count >= Math.Clamp(_settings.ClearConfirmMinStrokes, 1, 100))
            {
                var res = ThemedMessageBox.Show(this,
                    $"当前页面共有 {count} 条笔迹，确定要一键清屏吗？（清屏后仍可按撤销恢复）",
                    "清屏防误触确认",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (res != MessageBoxResult.Yes)
                    return;
            }

            if (_settings.AutoSaveSnapshotOnClear)
                SaveAutoClearSnapshot();

            InkCanvas.ClearCurrentPage();
        }

        if (isDoubleTap && _settings.DoubleTapClearToCursor && InkCanvas.ToolMode != ToolMode.Cursor)
        {
            if (_isWhiteboardMode)
                SetWhiteboardMode(false);
            ApplyToolMode(ToolMode.Cursor);
            ShowToast("双击清屏：已切回鼠标穿透模式");
        }
    }

    private void SaveAutoClearSnapshot()
    {
        try
        {
            string dir = AppDataPaths.AutoSnapshotsDir;
            Directory.CreateDirectory(dir);
            string file = System.IO.Path.Combine(dir, $"Board_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            int pixelW = Math.Max(1, (int)Math.Round(ActualWidth * VisualTreeHelper.GetDpi(this).DpiScaleX));
            int pixelH = Math.Max(1, (int)Math.Round(ActualHeight * VisualTreeHelper.GetDpi(this).DpiScaleY));
            var rtb = new RenderTargetBitmap(pixelW, pixelH,
                VisualTreeHelper.GetDpi(this).PixelsPerInchX,
                VisualTreeHelper.GetDpi(this).PixelsPerInchY,
                PixelFormats.Pbgra32);
            if (_isWhiteboardMode)
                rtb.Render(WhiteboardBgLayer);
            rtb.Render(InkCanvas);
            if (StickerOverlayCanvas.Children.Count > 0)
                rtb.Render(StickerOverlayCanvas);

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = new FileStream(file, FileMode.Create, FileAccess.Write);
            enc.Save(fs);
            ShowToast("清屏前已自动备份板书截图");
        }
        catch { }
    }

    private void BtnInkReplay_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (InkCanvas.IsReplayingInk)
        {
            InkCanvas.StopInkReplay();
            ToolsReplayLabel.Text = "墨迹回放";
            ShowToast("已停止墨迹回放");
            return;
        }

        if (InkCanvas.StartInkReplay())
        {
            ToolsReplayLabel.Text = "停止回放";
            ShowToast($"正在回放板书 ({_settings.InkReplaySpeed:0.0}x) · 点击画布或按 Esc 可随时结束");
        }
        else
        {
            ShowToast("当前页面暂无可回放的笔迹");
        }
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => InkCanvas.Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => InkCanvas.Redo();

    private void BtnWhiteboardMode_Click(object sender, RoutedEventArgs e)
    {
        if (InkCanvas.HasSelection) InkCanvas.ClearSelection();
        CloseAllPopovers();
        SetWhiteboardMode(!_isWhiteboardMode);
    }

    private void BtnBackgroundPanel_Click(object sender, RoutedEventArgs e)
    {
        if (InkCanvas.HasSelection) InkCanvas.ClearSelection();
        bool show = BgPopover.Visibility != Visibility.Visible;
        CloseAllPopovers(immediate: show);
        if (show)
            ShowPopoverAnimated(BgPopover);
        BtnBackgroundPanel.IsChecked = show;
    }

    private void PenStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<PenStyle>(tag, out var style))
        {
            InkCanvas.PenStyle = style;
            _settings.LastPenStyle = style;
            ApplyPenStyleProfile(style);
            SettingsPersistence.Save(_settings);
            BtnStyleCalligraphy.IsChecked = style == PenStyle.SeewoCalligraphy;
            BtnStyleBallpoint.IsChecked = style == PenStyle.Ballpoint;
            BtnStyleHighlighter.IsChecked = style == PenStyle.Highlighter;
            BtnStyleTape.IsChecked = style == PenStyle.Tape;
            BtnStyleLaser.IsChecked = style == PenStyle.Laser;
            SyncPenPopoverFromSettings();
            ApplyToolMode(ToolMode.Pen);
        }
    }

    private void ApplyPenStyleProfile(PenStyle style)
    {
        var profile = _settings.GetPenProfile(style);
        double thickness = Math.Clamp(profile.Thickness, 0.3, 26.0);
        Color color;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(profile.ColorHex);
        }
        catch
        {
            color = style == PenStyle.Highlighter ? Color.FromRgb(250, 204, 21) : Color.FromRgb(239, 68, 68);
        }

        _isUiReady = false;
        ThicknessSlider.Value = thickness;
        ThicknessValueText.Text = $"{thickness:0.0}px";
        GnThickThin.IsChecked = Math.Abs(thickness - 3.5) < 0.5;
        GnThickMed.IsChecked = Math.Abs(thickness - 6.5) < 0.5;
        GnThickBold.IsChecked = Math.Abs(thickness - 13.0) < 0.5;
        _isUiReady = true;

        InkCanvas.PenThickness = thickness;
        InkCanvas.PenColor = color;
        _settings.LastPenThickness = thickness;
        _settings.LastPenColorHex = $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
        if (style == PenStyle.Laser)
        {
            _settings.Laser.Color = color;
            _settings.Laser.Size = thickness;
        }
        PenColorDot.Fill = new SolidColorBrush(color);
        FloatingBallColorDot.Fill = new SolidColorBrush(color);
        SyncDockQuickColorHighlights();
    }

    private void CalligraphyEngine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton btn || btn.Tag is not string tag || !Enum.TryParse<CalligraphyStrokeEngine>(tag, out var engine))
            return;
        _settings.Brush.StrokeEngine = engine;
        BtnEngineLaserFluid.IsChecked = engine == CalligraphyStrokeEngine.LaserFluid;
        BtnEngineNewKaiti.IsChecked = engine == CalligraphyStrokeEngine.NewKaiti;
        BtnEngineLegacy.IsChecked = engine == CalligraphyStrokeEngine.Legacy;
        InkCanvas.Settings = _settings;
        SettingsPersistence.Save(_settings);
        RefreshPenPopoverPreview();
    }

    private void PenThicknessMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton btn || btn.Tag is not string tag || !Enum.TryParse<PenThicknessMode>(tag, out var mode))
            return;
        _settings.PenThicknessMode = mode;
        BtnPopThicknessRelative.IsChecked = mode == PenThicknessMode.RelativeToScreen;
        BtnPopThicknessAbsolute.IsChecked = mode == PenThicknessMode.AbsoluteCanvas;
        InkCanvas.Settings = _settings;
        SettingsPersistence.Save(_settings);
    }

    private void SyncPenPopoverFromSettings()
    {
        if (!_isUiReady) return;
        _isUiReady = false;
        var b = _settings.Brush;
        PopTipSlider.Value = Math.Clamp(b.EndTaperStrength, 0, 0.97);
        PopPressureSlider.Value = Math.Clamp(b.VelocitySensitivity, 0.4, 2.4);
        PopStabilitySlider.Value = Math.Clamp(b.StabilityPercent, 0.0, 100.0);
        PopChkCircleHoldLasso.IsChecked = _settings.EnableCircleHoldLasso;
        PopChkHoldShape.IsChecked = _settings.ShapeRecognition.Enabled;
        PopChkRecognizeLine.IsChecked = _settings.ShapeRecognition.RecognizeLine;
        PopChkRecognizeShapes.IsChecked = _settings.ShapeRecognition.RecognizeShapes;
        PopChkPenEndpointSnap.IsChecked = _settings.EnablePenEndpointSnap;
        int holdMs = Math.Clamp(_settings.ShapeRecognition.HoldDelayMs, 150, 1500);
        PopHoldDelaySlider.Value = holdMs;
        PopHoldDelayValueText.Text = $"{holdMs}ms";
        int colorHoldMs = Math.Clamp(_settings.ColorSwatchHoldDelayMs, 250, 1200);
        PopColorHoldDelaySlider.Value = colorHoldMs;
        PopColorHoldDelayValueText.Text = $"{colorHoldMs}ms";
        PopChkScribbleErase.IsChecked = _settings.EnableScribbleErase;
        PopScribbleSlider.Value = Math.Clamp(_settings.ScribbleEraseReversals, 2, 10);
        PopScribbleValueText.Text = $"{Math.Clamp(_settings.ScribbleEraseReversals, 2, 10)} 次";
        var engine = b.StrokeEngine;
        BtnEngineLaserFluid.IsChecked = engine == CalligraphyStrokeEngine.LaserFluid;
        BtnEngineNewKaiti.IsChecked = engine == CalligraphyStrokeEngine.NewKaiti;
        BtnEngineLegacy.IsChecked = engine == CalligraphyStrokeEngine.Legacy;
        BtnPopThicknessRelative.IsChecked = _settings.PenThicknessMode == PenThicknessMode.RelativeToScreen;
        BtnPopThicknessAbsolute.IsChecked = _settings.PenThicknessMode == PenThicknessMode.AbsoluteCanvas;
        CalligraphyEngineRow.Visibility = InkCanvas.PenStyle == PenStyle.SeewoCalligraphy
            ? Visibility.Visible
            : Visibility.Collapsed;
        _isUiReady = true;

        PenPopoverTitleText.Text = InkCanvas.PenStyle switch
        {
            PenStyle.Ballpoint => "圆珠笔",
            PenStyle.Highlighter => "荧光笔",
            PenStyle.Tape => "胶带（遮盖/轻点揭开）",
            PenStyle.Laser => "激光笔",
            _ => "钢笔"
        };

        PopTipValueText.Text = $"{Math.Round(b.EndTaperStrength * 100)}%";
        PopPressureValueText.Text = $"{Math.Round(((b.VelocitySensitivity - 0.4) / 2.0) * 100)}%";
        PopStabilityValueText.Text = $"{Math.Round(b.StabilityPercent)}%";
        RefreshPenPopoverPreview();
    }

    private void RefreshPenPopoverPreview()
    {
        PenStyle style = InkCanvas.PenStyle;
        Color c = InkCanvas.PenColor;

        // 重置各笔型专属图层
        PenPopoverPreviewSampleText.Visibility = (style == PenStyle.Highlighter || style == PenStyle.Tape)
            ? Visibility.Visible : Visibility.Collapsed;
        PenPopoverPreviewGlowOuter.Visibility = Visibility.Collapsed;
        PenPopoverPreviewGlowOuter.Effect = null;
        PenPopoverPreviewGlowInner.Visibility = Visibility.Collapsed;
        PenPopoverPreviewCore.Visibility = Visibility.Collapsed;
        PenPopoverPreviewDot.Visibility = Visibility.Collapsed;
        PenPopoverPreviewPath.Visibility = Visibility.Visible;
        PenPopoverPreviewPath.Stroke = null;
        PenPopoverPreviewPath.StrokeThickness = 0;

        // 激光笔·点状模式：直接预览发光激光点
        if (style == PenStyle.Laser && _settings.Laser.Mode == LaserMode.Dot)
        {
            PenPopoverPreviewPath.Visibility = Visibility.Collapsed;
            double intensity = Math.Clamp(_settings.Laser.HaloIntensity, 0.0, 1.0);
            double spread = Math.Clamp(_settings.Laser.HaloSpread, 0.5, 4.0);
            double r = Math.Clamp(Math.Max(InkCanvas.PenThickness * 1.1, 6.0) * (1.1 + spread * 0.65), 14.0, 32.0);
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
            PenPopoverPreviewDot.Width = r * 2;
            PenPopoverPreviewDot.Height = r * 2;
            PenPopoverPreviewDot.Fill = haloBrush;
            Canvas.SetLeft(PenPopoverPreviewDot, 170.0 - r);
            Canvas.SetTop(PenPopoverPreviewDot, 36.0 - r);
            PenPopoverPreviewDot.Visibility = Visibility.Visible;
            return;
        }

        double previewThickness = style switch
        {
            PenStyle.Highlighter => Math.Clamp(InkCanvas.PenThickness * 0.72, 3.0, 10.5),
            PenStyle.Tape => Math.Clamp(InkCanvas.PenThickness * 0.85, 5.5, 11.5),
            PenStyle.Laser => Math.Clamp(InkCanvas.PenThickness * 0.95, 2.5, 11.5),
            _ => Math.Clamp(InkCanvas.PenThickness * 1.1, 0.3, 13.0)
        };

        var previewStroke = SeewoStrokeAlgorithm.BuildCurvePreviewStroke(
            _settings.Brush, style, 340, 72, previewThickness);
        PenPopoverPreviewPath.Data = previewStroke.CachedGeometry ?? Geometry.Empty;

        byte alpha = style switch
        {
            PenStyle.Highlighter => (byte)Math.Clamp(_settings.HighlighterOpacity * 255, 60, 225),
            PenStyle.Tape => 245,
            _ => 255
        };
        var fill = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        fill.Freeze();
        PenPopoverPreviewPath.Fill = fill;

        // 胶带：增加细腻虚线边框提示“可轻点揭开”
        if (style == PenStyle.Tape)
        {
            var edge = new SolidColorBrush(Color.FromArgb(130, 255, 255, 255));
            edge.Freeze();
            PenPopoverPreviewPath.Stroke = edge;
            PenPopoverPreviewPath.StrokeThickness = 1.0;
            PenPopoverPreviewPath.StrokeDashArray = new DoubleCollection { 4, 3 };
        }
        else
        {
            PenPopoverPreviewPath.StrokeDashArray = null;
        }

        // 激光笔·拖尾模式：单层高斯柔光晕（无分层圈边）+ 饱和霓虹边 + 纯白亮芯
        if (style == PenStyle.Laser && previewStroke.SmoothedPoints.Count >= 3)
        {
            var pts = previewStroke.SmoothedPoints;
            double intensity = Math.Clamp(_settings.Laser.HaloIntensity, 0.0, 1.0);
            double spread = Math.Clamp(_settings.Laser.HaloSpread, 0.5, 4.0);
            int outlinePasses = Math.Clamp((int)Math.Round(_settings.Brush.OutlineSmoothPasses * (0.45 + Math.Clamp(_settings.Brush.StabilityPercent, 0.0, 100.0) / 100.0 * 0.85)), 0, 5);

            if (intensity > 0.01)
            {
                double eff = Math.Max(intensity, 0.75);
                double haloScale = Math.Clamp(1.45 + spread * 0.12, 1.50, 1.95);
                var haloBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(255 * eff, 0, 255), c.R, c.G, c.B));
                haloBrush.Freeze();
                PenPopoverPreviewGlowOuter.Data = SeewoStrokeAlgorithm.BuildScaledCalligraphyGeometry(pts, haloScale, 0.18, outlinePasses);
                PenPopoverPreviewGlowOuter.Stroke = null;
                PenPopoverPreviewGlowOuter.Fill = haloBrush;
                PenPopoverPreviewGlowOuter.Effect = new System.Windows.Media.Effects.BlurEffect
                {
                    Radius = Math.Clamp(previewThickness * (1.15 + spread * 0.55), 8.0, 22.0),
                    KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
                    RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance
                };
                PenPopoverPreviewGlowOuter.Visibility = Visibility.Visible;
            }

            double coreScale = 0.36;
            var coreBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
            coreBrush.Freeze();
            PenPopoverPreviewCore.Data = SeewoStrokeAlgorithm.BuildScaledCalligraphyGeometry(pts, coreScale, 0.05, outlinePasses);
            PenPopoverPreviewCore.Stroke = null;
            PenPopoverPreviewCore.Fill = coreBrush;
            PenPopoverPreviewCore.Visibility = Visibility.Visible;
        }
    }

    private void PopHoldDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        int ms = Math.Clamp((int)Math.Round(e.NewValue / 10.0) * 10, 150, 1500);
        _settings.ShapeRecognition.HoldDelayMs = ms;
        PopHoldDelayValueText.Text = $"{ms}ms";
        ScheduleSettingsSave();
    }

    private void PopColorHoldDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        int ms = Math.Clamp((int)Math.Round(e.NewValue / 25.0) * 25, 250, 1200);
        _settings.ColorSwatchHoldDelayMs = ms;
        PopColorHoldDelayValueText.Text = $"{ms}ms";
        ScheduleSettingsSave();
    }

    private void BtnLassoEditBox_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.EnableLassoEditBox();
    }

    private void BtnLassoHighlighterFill_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.ToggleSelectedShapesHighlighterFill();
    }

    private void BtnLassoCircleCenterO_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.ToggleSelectedCircleCenterO();
    }

    private void BtnLassoFitScreen_Click(object sender, RoutedEventArgs e)
    {
        double sw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double sh = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        InkCanvas.FitSelectedStrokesToScreen(sw, sh);
    }

    private void PositionLassoActionBar()
    {
        if (LassoActionBar.Visibility != Visibility.Visible)
            return;

        Rect sel = InkCanvas.ActiveLassoScreenBounds;
        if (sel.IsEmpty)
            return;

        double barW = LassoActionBar.ActualWidth;
        double barH = LassoActionBar.ActualHeight;
        if (barW <= 0 || barH <= 0)
        {
            LassoActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            barW = LassoActionBar.DesiredSize.Width > 0 ? LassoActionBar.DesiredSize.Width : 340;
            barH = LassoActionBar.DesiredSize.Height > 0 ? LassoActionBar.DesiredSize.Height : 38;
        }
        double sw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double sh = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        double left = Math.Clamp(sel.Left + (sel.Width - barW) * 0.5, 14, Math.Max(14, sw - barW - 14));
        // 工具条放在选区下方，优先给上方旋转手柄和套索控制点留出空间
        double topClearance = InkCanvas.HasSelectedStrokes ? 54.0 : 16.0;
        double topBelow = sel.Bottom + 16;
        double maxBottomTop = Math.Max(14, sh - barH - 102);
        double topAbove = sel.Top - barH - Math.Max(88.0, topClearance);
        double top = topBelow <= maxBottomTop
            ? topBelow
            : Math.Clamp(topAbove, 14, maxBottomTop);

        LassoBarTranslate.X = left;
        LassoBarTranslate.Y = top;
    }

    private void PopScribbleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        int count = (int)Math.Round(e.NewValue);
        _settings.ScribbleEraseReversals = Math.Clamp(count, 2, 10);
        PopScribbleValueText.Text = $"{_settings.ScribbleEraseReversals} 次";
        ScheduleSettingsSave();
    }

    private void PopPenParamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        _settings.Brush.EndTaperStrength = PopTipSlider.Value;
        _settings.Brush.VelocitySensitivity = PopPressureSlider.Value;
        _settings.Brush.StabilityPercent = Math.Round(PopStabilitySlider.Value);
        _settings.Brush.DebouncePasses = (int)Math.Round(_settings.Brush.StabilityPercent / 100.0 * 6.0);
        PopTipValueText.Text = $"{Math.Round(_settings.Brush.EndTaperStrength * 100)}%";
        PopPressureValueText.Text = $"{Math.Round(((_settings.Brush.VelocitySensitivity - 0.4) / 2.0) * 100)}%";
        PopStabilityValueText.Text = $"{Math.Round(_settings.Brush.StabilityPercent)}%";
        RefreshPenPopoverPreview();
        ScheduleSettingsSave();
    }

    private void PopPenToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isUiReady) return;
        _settings.EnableCircleHoldLasso = PopChkCircleHoldLasso.IsChecked == true;
        _settings.ShapeRecognition.Enabled = PopChkHoldShape.IsChecked == true;
        _settings.ShapeRecognition.RecognizeLine = PopChkRecognizeLine.IsChecked == true;
        _settings.ShapeRecognition.RecognizeShapes = PopChkRecognizeShapes.IsChecked == true;
        _settings.EnablePenEndpointSnap = PopChkPenEndpointSnap.IsChecked == true;
        _settings.EnableScribbleErase = PopChkScribbleErase.IsChecked == true;
        SettingsPersistence.Save(_settings);
    }

    private void ColorSwatch_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button btn)
        {
            TouchNumericDrag.SetTouchLongPressDelay(btn, () => _settings.ColorSwatchHoldDelayMs);
            _longPressSwatch = btn;
            _colorLongPressFired = false;
            _colorLongPressTimer.Stop();
            _colorLongPressTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settings.ColorSwatchHoldDelayMs, 250, 1200));
            _colorLongPressTimer.Start();
        }
    }

    private void ColorSwatch_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _colorLongPressTimer.Stop();
    }

    private void ColorSwatch_MouseLeave(object sender, MouseEventArgs e)
    {
        _colorLongPressTimer.Stop();
    }

    private void OnColorLongPressTick(object? sender, EventArgs e)
    {
        _colorLongPressTimer.Stop();
        if (_longPressSwatch == null)
            return;

        _colorLongPressFired = true;
        var swatch = _longPressSwatch;
        Color initial = Colors.White;
        if (swatch.Tag is string hex)
        {
            try { initial = (Color)ColorConverter.ConvertFromString(hex); } catch { }
        }

        var picker = new ColorPickerWindow(initial) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            Color chosen = picker.SelectedColor;
            string newHex = $"#FF{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}";
            swatch.Tag = newHex;
            swatch.Background = new SolidColorBrush(chosen);
            if (IsInsideElement(swatch, LassoColorPanel))
            {
                int count = InkCanvas.RecolorSelectedStrokes(chosen);
                LassoColorPanel.Visibility = Visibility.Collapsed;
                PositionLassoActionBar();
                if (count > 0)
                    ShowToast($"已将 {count} 项笔迹改为 {newHex}");
                return;
            }
            if (int.TryParse(swatch.Uid, out int qIdx) && qIdx >= 0 && qIdx < 4)
            {
                EnsureDockQuickColorsList();
                _settings.DockQuickColors[qIdx] = newHex;
            }
            ApplyChosenPenColor(chosen, newHex);
            SettingsPersistence.Save(_settings);
            ShowToast($"已自定义颜色 {newHex}");
        }
    }

    private static bool IsInsideElement(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? current = element; current != null;
             current = current is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (_colorLongPressFired)
        {
            _colorLongPressFired = false;
            return;
        }

        if (sender is Button btn && btn.Tag is string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            ApplyChosenPenColor(color, hex);
            SettingsPersistence.Save(_settings);
        }
    }

    private void DockQuickColor_Click(object sender, RoutedEventArgs e)
    {
        if (_colorLongPressFired)
        {
            _colorLongPressFired = false;
            return;
        }

        if (sender is Button btn && btn.Tag is string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            ApplyChosenPenColor(color, hex);
            SettingsPersistence.Save(_settings);
            CloseAllPopovers();
            ApplyToolMode(ToolMode.Pen);
        }
    }

    private void BtnOpenColorPalette_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ColorPickerWindow(InkCanvas.PenColor) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            Color chosen = picker.SelectedColor;
            string hex = $"#FF{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}";
            ApplyChosenPenColor(chosen, hex);
            SettingsPersistence.Save(_settings);
            ShowToast($"已选用颜色 #{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}");
        }
    }

    private void ApplyChosenPenColor(Color chosen, string hex)
    {
        if (InkCanvas.HasSelection)
            InkCanvas.ClearSelection();
        InkCanvas.PenColor = chosen;
        var profile = _settings.GetPenProfile(InkCanvas.PenStyle);
        profile.ColorHex = hex;
        if (InkCanvas.PenStyle == PenStyle.Laser)
            _settings.Laser.Color = chosen;
        _settings.LastPenColorHex = hex;
        PenColorDot.Fill = new SolidColorBrush(chosen);
        FloatingBallColorDot.Fill = new SolidColorBrush(chosen);
        RefreshPenPopoverPreview();
        SyncDockQuickColorHighlights();
        ScheduleSettingsSave();
    }

    private void EnsureDockQuickColorsList()
    {
        if (_settings.DockQuickColors == null || _settings.DockQuickColors.Count < 4)
        {
            _settings.DockQuickColors = new List<string> { "#FFEF4444", "#FF3B82F6", "#FFFACC15", "#FF111827" };
        }
    }

    private void SyncDockQuickColorsFromSettings()
    {
        EnsureDockQuickColorsList();
        var btns = new[] { BtnDockQuickColor0, BtnDockQuickColor1, BtnDockQuickColor2, BtnDockQuickColor3 };
        for (int i = 0; i < btns.Length; i++)
        {
            string hex = _settings.DockQuickColors[i];
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                btns[i].Tag = hex;
                btns[i].Background = new SolidColorBrush(c);
            }
            catch { }
        }
        DockQuickColorsPanel.Visibility = _settings.ShowDockQuickColors && !_isDockCompactMode
            ? Visibility.Visible
            : Visibility.Collapsed;
        SyncDockQuickColorHighlights();
    }

    private void SyncDockQuickColorHighlights()
    {
        var activeBrush = TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var normalBrush = TryFindResource("DockBorderBrush") as Brush ?? Brushes.Gray;
        Color cur = InkCanvas.PenColor;
        var btns = new[] { BtnDockQuickColor0, BtnDockQuickColor1, BtnDockQuickColor2, BtnDockQuickColor3 };
        foreach (var b in btns)
        {
            bool match = false;
            if (b.Tag is string hex)
            {
                try
                {
                    var bc = (Color)ColorConverter.ConvertFromString(hex);
                    match = bc.R == cur.R && bc.G == cur.G && bc.B == cur.B;
                }
                catch { }
            }
            b.BorderBrush = match ? activeBrush : normalBrush;
        }
    }

    private void GnThicknessPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string valStr && double.TryParse(valStr, out double thickness))
        {
            ThicknessSlider.Value = thickness;
            GnThickThin.IsChecked = Math.Abs(thickness - 3.5) < 0.5;
            GnThickMed.IsChecked = Math.Abs(thickness - 6.5) < 0.5;
            GnThickBold.IsChecked = Math.Abs(thickness - 13.0) < 0.5;
        }
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady)
            return;

        InkCanvas.PenThickness = e.NewValue;
        var profile = _settings.GetPenProfile(InkCanvas.PenStyle);
        profile.Thickness = e.NewValue;
        if (InkCanvas.PenStyle == PenStyle.Laser)
            _settings.Laser.Size = e.NewValue;
        _settings.LastPenThickness = e.NewValue;
        ThicknessValueText.Text = $"{e.NewValue:0.0}px";
        RefreshPenPopoverPreview();
        ScheduleSettingsSave();
    }

    #endregion

    #region Snapshot, Collapse/Expand, Dock Dragging & Shortcuts

    private void BtnSnapshot_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new SaveFileDialog
        {
            Title = "导出当前白板截图",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"SeewoInkBoard_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        UiOverlayCanvas.Visibility = Visibility.Hidden;
        StatusBadge.Visibility = Visibility.Hidden;
        ToastBadge.Visibility = Visibility.Hidden;
        UpdateLayout();

        try
        {
            BitmapSource bmp;
            if (!_isWhiteboardMode && !_isMiniBoardOpen)
            {
                Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                bmp = CaptureLiveScreenRegion(new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)))
                      ?? throw new InvalidOperationException("无法捕获当前屏幕画面");
            }
            else
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                int width = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
                int height = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
                var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb.Render(RootGrid);
                bmp = rtb;
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(dlg.FileName);
            encoder.Save(fs);
            ShowToast($"已保存高清截图：{System.IO.Path.GetFileName(dlg.FileName)}");
        }
        finally
        {
            UiOverlayCanvas.Visibility = Visibility.Visible;
            StatusBadge.Visibility = _settings.ShowStatusBadge ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BtnCollapse_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        _toolBeforeCollapse = InkCanvas.ToolMode;
        _wasWhiteboardBeforeCollapse = _isWhiteboardMode;

        // 收起时全收起：隐藏所有辅助层、切回桌面穿透（仅留右下角悬浮球，彻底不遮挡桌面）
        if (_isWhiteboardMode)
            SetWhiteboardMode(false);
        ApplyToolMode(ToolMode.Cursor);

        StatusBadge.Visibility = Visibility.Collapsed;
        PerfMonitorCard.Visibility = Visibility.Collapsed;
        StopPerfMonitorSampling();
        ToastBadge.Visibility = Visibility.Collapsed;
        SpotlightLayer.Visibility = Visibility.Collapsed;
        PptLeftFlipBtn.Visibility = Visibility.Collapsed;
        PptRightFlipBtn.Visibility = Visibility.Collapsed;
        LeftTouchWing.Visibility = Visibility.Collapsed;
        RightTouchWing.Visibility = Visibility.Collapsed;
        CameraControlBar.Visibility = Visibility.Collapsed;
        CameraControlBarRight.Visibility = Visibility.Collapsed;
        PdfSideToolbarLeft.Visibility = Visibility.Collapsed;
        PdfSideToolbarRight.Visibility = Visibility.Collapsed;
        SplitSideToolbar.Visibility = Visibility.Collapsed;
        SplitSideToolbarRight.Visibility = Visibility.Collapsed;
        PdfSidebar.Visibility = Visibility.Collapsed;
        CameraPhotoSidebar.Visibility = Visibility.Collapsed;
        LassoActionBar.Visibility = Visibility.Collapsed;
        _phoneCastWindow?.Hide();

        double curScale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        var shrink = new DoubleAnimation(curScale, curScale * 0.85, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (_, _) =>
        {
            DockContainer.Visibility = Visibility.Collapsed;
            PositionFloatingBallOnEdge();
            FloatingBall.Visibility = Visibility.Visible;
            var pop = new DoubleAnimation(0.66, 1.0, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.42 },
                FillBehavior = FillBehavior.Stop
            };
            BallScale.ScaleX = 1.0;
            BallScale.ScaleY = 1.0;
            BallScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            BallScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        };
        DockScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        DockScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        DockContainer.BeginAnimation(OpacityProperty, fade);
    }

    private void PositionFloatingBallOnEdge(bool? forceLeftEdge = null)
    {
        FloatingBall.BeginAnimation(Canvas.LeftProperty, null);
        double w = UiOverlayCanvas.ActualWidth > 0 ? UiOverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
        double h = UiOverlayCanvas.ActualHeight > 0 ? UiOverlayCanvas.ActualHeight : (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight);

        bool onLeft;
        if (forceLeftEdge.HasValue)
        {
            onLeft = forceLeftEdge.Value;
            _floatingBallOnLeftEdge = onLeft;
        }
        else if (!_floatingBallUserPositioned)
        {
            double dockLeft = Canvas.GetLeft(DockContainer);
            double dockCenterX = !double.IsNaN(dockLeft) ? dockLeft + DockContainer.ActualWidth * 0.5 : w * 0.5;
            bool isLeftSnapMode = _settings.DockSnapMode == DockSnapMode.BottomLeft;
            onLeft = isLeftSnapMode || (!double.IsNaN(dockLeft) && DockContainer.ActualWidth > 0 && dockCenterX < w * 0.4);
            _floatingBallOnLeftEdge = onLeft;
        }
        else
        {
            onLeft = _floatingBallOnLeftEdge;
        }

        Canvas.SetRight(FloatingBall, double.NaN);
        Canvas.SetBottom(FloatingBall, double.NaN);
        Canvas.SetLeft(FloatingBall, onLeft ? 0.0 : Math.Max(0.0, w - FloatingBall.Width));

        double rawTop = (!_floatingBallUserPositioned || double.IsNaN(Canvas.GetTop(FloatingBall)))
            ? h * (2.0 / 3.0) - FloatingBall.Height * 0.5
            : Canvas.GetTop(FloatingBall);
        Canvas.SetTop(FloatingBall, Math.Clamp(rawTop, 24.0, Math.Max(24.0, h - FloatingBall.Height - 24.0)));
        ApplyFloatingBallEdgeStyle(onLeft);
    }

    private void FloatingBall_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingFloatingBall = true;
        _floatingBallMoved = false;
        FloatingBall.BeginAnimation(Canvas.LeftProperty, null);
        _ballDragStart = e.GetPosition(UiOverlayCanvas);

        double w = UiOverlayCanvas.ActualWidth > 0 ? UiOverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
        double h = UiOverlayCanvas.ActualHeight > 0 ? UiOverlayCanvas.ActualHeight : (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight);

        double left = Canvas.GetLeft(FloatingBall);
        if (double.IsNaN(left))
        {
            double right = Canvas.GetRight(FloatingBall);
            if (double.IsNaN(right)) right = 0;
            left = w - FloatingBall.Width - right;
            Canvas.SetRight(FloatingBall, double.NaN);
            Canvas.SetLeft(FloatingBall, left);
        }

        double top = Canvas.GetTop(FloatingBall);
        if (double.IsNaN(top))
        {
            double bottom = Canvas.GetBottom(FloatingBall);
            if (double.IsNaN(bottom))
            {
                top = Math.Clamp(h * (2.0 / 3.0) - FloatingBall.Height * 0.5, 24, Math.Max(24, h - FloatingBall.Height - 24));
            }
            else
            {
                top = h - FloatingBall.Height - bottom;
            }
            Canvas.SetBottom(FloatingBall, double.NaN);
            Canvas.SetTop(FloatingBall, top);
        }

        _ballStartLeft = left;
        _ballStartTop = top;
        FloatingBall.CaptureMouse();
        e.Handled = true;
    }

    private void FloatingBall_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingFloatingBall) return;
        Point cur = e.GetPosition(UiOverlayCanvas);
        double dx = cur.X - _ballDragStart.X;
        double dy = cur.Y - _ballDragStart.Y;
        if (!_floatingBallMoved && (dx * dx + dy * dy) > 64.0)
            _floatingBallMoved = true;

        if (_floatingBallMoved)
        {
            double w = UiOverlayCanvas.ActualWidth > 0 ? UiOverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
            double h = UiOverlayCanvas.ActualHeight > 0 ? UiOverlayCanvas.ActualHeight : (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight);
            Canvas.SetLeft(FloatingBall, Math.Clamp(_ballStartLeft + dx, 0, Math.Max(0, w - FloatingBall.Width)));
            Canvas.SetTop(FloatingBall, Math.Clamp(_ballStartTop + dy, 24, Math.Max(24, h - FloatingBall.Height - 24)));
        }
        e.Handled = true;
    }

    private void ApplyFloatingBallEdgeStyle(bool isLeftEdge)
    {
        if (isLeftEdge)
        {
            FloatingBall.CornerRadius = new CornerRadius(0, 16, 16, 0);
            FloatingBall.BorderThickness = new Thickness(0, 1.2, 1.2, 1.2);
            FloatingBallIcon.Symbol = FluentIcons.Common.Symbol.Edit;
        }
        else
        {
            FloatingBall.CornerRadius = new CornerRadius(16, 0, 0, 16);
            FloatingBall.BorderThickness = new Thickness(1.2, 1.2, 0, 1.2);
            FloatingBallIcon.Symbol = FluentIcons.Common.Symbol.Edit;
        }
    }

    private void FloatingBall_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingFloatingBall) return;
        _isDraggingFloatingBall = false;
        FloatingBall.ReleaseMouseCapture();
        e.Handled = true;

        if (_floatingBallMoved)
        {
            double w = UiOverlayCanvas.ActualWidth > 0 ? UiOverlayCanvas.ActualWidth : (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
            double curLeft = Canvas.GetLeft(FloatingBall);
            bool snapLeft = curLeft + FloatingBall.Width * 0.5 < w * 0.5;
            double targetLeft = snapLeft ? 0.0 : Math.Max(0.0, w - FloatingBall.Width);
            _floatingBallUserPositioned = true;
            _floatingBallOnLeftEdge = snapLeft;
            ApplyFloatingBallEdgeStyle(snapLeft);
            var snapAnim = new DoubleAnimation(curLeft, targetLeft, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            snapAnim.Completed += (_, _) =>
            {
                FloatingBall.BeginAnimation(Canvas.LeftProperty, null);
                Canvas.SetLeft(FloatingBall, targetLeft);
            };
            FloatingBall.BeginAnimation(Canvas.LeftProperty, snapAnim);
            if (_settings.FloatingBallAutoEdgeHide)
                FloatingBall.BeginAnimation(OpacityProperty, new DoubleAnimation(0.58, TimeSpan.FromMilliseconds(220)));
            return;
        }

        ExpandFromFloatingBall();
    }

    private void FloatingBall_MouseEnter(object sender, MouseEventArgs e)
    {
        FloatingBall.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BallScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        BallScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
    }

    private void FloatingBall_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_settings.FloatingBallAutoEdgeHide && !_isDraggingFloatingBall)
            FloatingBall.BeginAnimation(OpacityProperty, new DoubleAnimation(0.82, TimeSpan.FromMilliseconds(220)));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BallScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        BallScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
    }

    private void ExpandFromFloatingBall()
    {
        FloatingBall.Visibility = Visibility.Collapsed;
        DockContainer.Visibility = Visibility.Visible;
        StatusBadge.Visibility = _settings.ShowStatusBadge ? Visibility.Visible : Visibility.Collapsed;
        UpdatePerfMonitorVisibility();
        UpdateTouchWingsVisibility();
        if (_wasWhiteboardBeforeCollapse)
            SetWhiteboardMode(true);
        UpdateMediaSplitLayout();
        if ((_hasPhoneCastActive && _isWebRtcDirectActive) || ChemLabHostService.Instance.IsRunning)
            WebRtcReceiverHost.EnsureWindowAboveReceiver(new WindowInteropHelper(this).Handle);
        ApplyPptFlipButtonLayout();
        ApplyToolMode(_toolBeforeCollapse);

        double targetScale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        DockScale.ScaleX = targetScale;
        DockScale.ScaleY = targetScale;
        var grow = new DoubleAnimation(targetScale * 0.84, targetScale, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.36 },
            FillBehavior = FillBehavior.Stop
        };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        DockContainer.Opacity = 1;
        DockScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        DockScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        DockContainer.BeginAnimation(OpacityProperty, fade);
    }

    private void UpdatePerfMonitorVisibility()
    {
        bool show = _settings.ShowPerfMonitor && FloatingBall.Visibility != Visibility.Visible;
        PerfMonitorCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            StopPerfMonitorSampling();
            return;
        }

        double top = _settings.ShowStatusBadge ? 52.0 : 14.0;
        PerfMonitorCard.Margin = new Thickness(16, top, 0, 0);
        StartPerfMonitorSampling();
    }

    private void StartPerfMonitorSampling()
    {
        if (!_perfRenderHooked)
        {
            _perfFrameCount = 0;
            CompositionTarget.Rendering += PerfMonitor_OnRendering;
            _perfRenderHooked = true;
        }

        if (_perfMonitorTimer == null)
        {
            _perfMonitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _perfMonitorTimer.Tick += (_, _) => SampleAndRenderPerfMonitor();
        }

        if (!_perfMonitorTimer.IsEnabled)
        {
            GetSystemTimes(out _prevSysIdle, out _prevSysKernel, out _prevSysUser);
            SampleAndRenderPerfMonitor();
            _perfMonitorTimer.Start();
        }
    }

    private void StopPerfMonitorSampling()
    {
        _perfMonitorTimer?.Stop();
        if (_perfRenderHooked)
        {
            CompositionTarget.Rendering -= PerfMonitor_OnRendering;
            _perfRenderHooked = false;
        }
    }

    private void PerfMonitor_OnRendering(object? sender, EventArgs e)
    {
        _perfFrameCount++;
    }

    private void SampleAndRenderPerfMonitor()
    {
        int cpuPct = 0;
        if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            ulong dIdle = idle - _prevSysIdle;
            ulong dKernel = kernel - _prevSysKernel;
            ulong dUser = user - _prevSysUser;
            ulong total = dKernel + dUser;
            if (total > 0)
                cpuPct = (int)Math.Clamp(Math.Round((total - dIdle) * 100.0 / total), 0, 100);
            _prevSysIdle = idle;
            _prevSysKernel = kernel;
            _prevSysUser = user;
        }

        int ramPct = 0;
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref mem))
            ramPct = (int)mem.dwMemoryLoad;

        long appMb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
        int fps = Math.Clamp(_perfFrameCount, 0, 240);
        _perfFrameCount = 0;

        PerfCpuText.Text = $"{cpuPct}%";
        PerfRamText.Text = $"{ramPct}%";
        PerfAppMemText.Text = $"{appMb}MB";
        PerfFpsText.Text = $"{fps}";

        int peak = Math.Max(cpuPct, ramPct);
        Color dotColor = peak >= 85
            ? Color.FromRgb(239, 68, 68)
            : (peak >= 65 ? Color.FromRgb(245, 158, 11) : Color.FromRgb(34, 197, 94));
        PerfStatusDot.Fill = new SolidColorBrush(dotColor);
    }

    private void BtnClosePerfMonitor_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowPerfMonitor = false;
        SettingsPersistence.Save(_settings);
        UpdatePerfMonitorVisibility();
        ShowToast("已隐藏性能监测浮窗（可在设置中重新开启）");
    }

    private (bool RestoredAnyInk, bool? SavedWhiteboardMode, int TotalStrokes) RestoreAutoSavedSession()
    {
        var loaded = InkArchiveService.TryLoadLatestSessionDetailed();
        if (loaded == null)
            return (false, null, 0);

        var (screen, boards, curIdx, savedWbMode) = loaded.Value;
        int totalStrokes = 0;

        if (screen != null && screen.Strokes.Count > 0)
        {
            _screenPage.Strokes.Clear();
            _screenPage.Strokes.AddRange(screen.Strokes);
            _screenPage.ZoomFactor = screen.ZoomFactor;
            _screenPage.PanOffset = screen.PanOffset;
            totalStrokes += screen.Strokes.Count;
        }

        if (boards.Count > 0)
        {
            _boardPages.Clear();
            _boardPages.AddRange(boards);
            _currentBoardPageIndex = Math.Clamp(curIdx, 0, _boardPages.Count - 1);
            PageIndicatorText.Text = $"{_currentBoardPageIndex + 1} / {_boardPages.Count}";
            totalStrokes += boards.Sum(p => p.Strokes.Count);
        }

        return (totalStrokes > 0, savedWbMode, totalStrokes);
    }

    private void BtnExportInk_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new SaveFileDialog
        {
            Title = "导出矢量笔迹存档",
            Filter = "SeewoInkBoard 笔迹文件 (*.seewoink)|*.seewoink|所有文件 (*.*)|*.*",
            FileName = $"笔迹存档_{DateTime.Now:yyyyMMdd_HHmm}.seewoink",
            DefaultExt = ".seewoink"
        };
        if (dlg.ShowDialog(this) != true) return;

        var exportPages = new List<WhiteboardPage>(_boardPages);
        if (_hasPdfLoaded)
        {
            var pdfPage = _isPdfScrollMode ? _pdfScrollInkPage : GetOrCreatePdfSinglePage(_pdfCurrentPageIndex);
            if (pdfPage.Strokes.Count > 0) exportPages.Add(pdfPage);
        }
        else if (_isA4ScrollMode && _a4ScrollInkPage.Strokes.Count > 0)
        {
            exportPages.Add(_a4ScrollInkPage);
        }

        bool ok = InkArchiveService.ExportToFile(dlg.FileName, _screenPage, exportPages, _currentBoardPageIndex);
        ShowToast(ok ? $"已导出矢量笔迹至 {System.IO.Path.GetFileName(dlg.FileName)}" : "导出笔迹失败");
    }

    private void BtnImportInk_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        Directory.CreateDirectory(InkArchiveService.AutosaveDir);
        var dlg = new OpenFileDialog
        {
            Title = "导入矢量笔迹存档（默认打开自动保存目录）",
            Filter = "SeewoInkBoard 笔迹文件 (*.seewoink)|*.seewoink|所有文件 (*.*)|*.*",
            InitialDirectory = InkArchiveService.AutosaveDir
        };
        if (dlg.ShowDialog(this) != true) return;
        ImportInkFromFile(dlg.FileName);
    }

    private void ImportInkFromFile(string filePath)
    {
        var loaded = InkArchiveService.ImportFromFile(filePath);
        if (loaded == null)
        {
            ShowToast("无法解析该笔迹文件");
            return;
        }

        var (screen, boards, curIdx) = loaded.Value;
        int importedStrokes = 0;

        if (screen != null && screen.Strokes.Count > 0)
        {
            _screenPage.Strokes.Clear();
            _screenPage.Strokes.AddRange(screen.Strokes);
            importedStrokes += screen.Strokes.Count;
        }

        if (boards.Count > 0)
        {
            if (_isWhiteboardMode || (screen == null || screen.Strokes.Count == 0))
            {
                _boardPages.Clear();
                _boardPages.AddRange(boards);
                _currentBoardPageIndex = Math.Clamp(curIdx, 0, _boardPages.Count - 1);
                importedStrokes += boards.Sum(p => p.Strokes.Count);
                SetWhiteboardMode(true);
                InkCanvas.SetPage(_boardPages[_currentBoardPageIndex]);
                PageIndicatorText.Text = $"{_currentBoardPageIndex + 1} / {_boardPages.Count}";
            }
            else
            {
                _boardPages.Clear();
                _boardPages.AddRange(boards);
                _currentBoardPageIndex = Math.Clamp(curIdx, 0, _boardPages.Count - 1);
                importedStrokes += boards.Sum(p => p.Strokes.Count);
            }
        }
        else if (!_isWhiteboardMode)
        {
            InkCanvas.SetPage(_screenPage);
        }

        UpdateToolbarState();
        ShowToast($"已导入 {importedStrokes} 条笔迹（{System.IO.Path.GetFileName(filePath)}）");
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e)
    {
        StopPerfMonitorSampling();
        StopAndClearVideo();
        Close();
    }

    private void DockDragHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingDock = true;
        _dockDragMoved = false;
        ++_dockSnapAnimVersion;
        DockContainer.BeginAnimation(Canvas.LeftProperty, null);
        _dockDragStartMouse = e.GetPosition(UiOverlayCanvas);

        EnsureDockAnchoredAtBottom();
        double left = Canvas.GetLeft(DockContainer);
        if (double.IsNaN(left)) left = 200;
        double bottom = Canvas.GetBottom(DockContainer);
        if (double.IsNaN(bottom)) bottom = Math.Clamp(_settings.DockBottomMargin, 4.0, 240.0);

        _dockStartLeft = left;
        _dockStartBottom = bottom;
        DockDragHandle.CaptureMouse();
        e.Handled = true;
    }

    private void DockDragHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingDock)
            return;

        Point pos = e.GetPosition(UiOverlayCanvas);
        double dx = pos.X - _dockDragStartMouse.X;
        double dy = pos.Y - _dockDragStartMouse.Y;
        if (!_dockDragMoved && (dx * dx + dy * dy) > 25.0)
            _dockDragMoved = true;

        if (!_dockDragMoved)
            return;

        double scale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        double rawW = DockContainer.ActualWidth > 0 ? DockContainer.ActualWidth : 860;
        double rawH = DockContainer.ActualHeight > 0 ? DockContainer.ActualHeight : 68;
        double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        double newLeft = ClampDockLeft(_dockStartLeft + dx, scale, rawW, screenW);
        double maxBottom = Math.Max(8.0, screenH - rawH * scale - 8.0);
        double newBottom = Math.Clamp(_dockStartBottom - dy, 8.0, maxBottom);

        Canvas.SetTop(DockContainer, double.NaN);
        Canvas.SetLeft(DockContainer, newLeft);
        Canvas.SetBottom(DockContainer, newBottom);
    }

    private void DockDragHandle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingDock)
            return;

        _isDraggingDock = false;
        DockDragHandle.ReleaseMouseCapture();

        if (!_dockDragMoved)
            ToggleDockCompactMode();
    }

    private void ToggleDockCompactMode()
    {
        double oldWidth = DockCapsule1.ActualWidth;
        DockCapsule1.BeginAnimation(FrameworkElement.WidthProperty, null);
        DockCapsule1.Width = double.NaN;

        _isDockCompactMode = !_isDockCompactMode;
        ApplyDockCompactMode();

        double targetScale = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        DockScale.ScaleX = targetScale;
        DockScale.ScaleY = targetScale;

        DockCapsule1.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double targetWidth = DockCapsule1.DesiredSize.Width;
        if (oldWidth > 1.0 && targetWidth > 1.0 && Math.Abs(oldWidth - targetWidth) > 2.0)
        {
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.26 };
            DockCapsule1.ClipToBounds = true;
            var widthAnim = new DoubleAnimation(oldWidth, targetWidth, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            widthAnim.Completed += (_, _) =>
            {
                DockCapsule1.BeginAnimation(FrameworkElement.WidthProperty, null);
                DockCapsule1.Width = double.NaN;
                DockCapsule1.ClipToBounds = false;
                RealignDockAfterLayout();
            };
            DockCapsule1.BeginAnimation(FrameworkElement.WidthProperty, widthAnim);
        }

        if (!_isDockCompactMode && DockCapsule2.Visibility == Visibility.Visible)
        {
            WindowMotionHelper.AnimateExtendIn(DockCapsule2, fromX: -14.0, fromY: 0.0, fromScaleX: 0.90, fromScaleY: 0.94, durationMs: 250, backAmplitude: 0.30);
        }

        var pulseEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.28 };
        var pulse = new DoubleAnimation(targetScale * 0.93, targetScale, TimeSpan.FromMilliseconds(230))
        {
            EasingFunction = pulseEase,
            FillBehavior = FillBehavior.Stop
        };
        DockScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        DockScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
        ShowToast(_isDockCompactMode ? "极简模式（仅保留 Logo · 鼠标 · 画笔 · 橡皮）" : "已恢复完整工具栏");
    }

    private void ApplyDockCompactMode()
    {
        if (_isDockCompactMode)
        {
            CloseAllPopovers();
            DockCapsule2.Visibility = Visibility.Collapsed;
            A4ControlBar.Visibility = Visibility.Collapsed;
            PdfControlBar.Visibility = Visibility.Collapsed;
            CameraBottomBar.Visibility = Visibility.Collapsed;

            foreach (UIElement child in DockCapsule1Panel.Children)
            {
                bool keep = ReferenceEquals(child, DockDragHandle)
                            || ReferenceEquals(child, BtnCursor)
                            || ReferenceEquals(child, BtnPen)
                            || ReferenceEquals(child, BtnEraser)
                            || (ReferenceEquals(child, PptControlsPanel) && _isPptActive);
                child.Visibility = keep ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        else
        {
            DockCapsule2.Visibility = Visibility.Visible;
            foreach (UIElement child in DockCapsule1Panel.Children)
            {
                child.Visibility = ReferenceEquals(child, PptControlsPanel)
                    ? (_isPptActive ? Visibility.Visible : Visibility.Collapsed)
                    : Visibility.Visible;
            }

            ApplyToolbarVisibility();
            A4ControlBar.Visibility = (_isWhiteboardMode && _isA4ScrollMode) ? Visibility.Visible : Visibility.Collapsed;
            UpdateMediaSplitLayout();
        }

        RealignDockAfterLayout();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            string file = files[0];
            string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".pdf")
                await LoadPdfAsync(file);
            else if (ext == ".seewoink")
                ImportInkFromFile(file);
            else if (ext is ".mp4" or ".wmv" or ".mov" or ".avi" or ".mkv" or ".m4v")
                LoadVideoBackground(file);
            else if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")
                LoadImageBackground(file);
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.Z) { InkCanvas.Undo(); e.Handled = true; }
            else if (e.Key == Key.Y) { InkCanvas.Redo(); e.Handled = true; }
            else if (Keyboard.FocusedElement is not TextBox)
            {
                if (e.Key == Key.V)
                {
                    PasteImageFromClipboard();
                    e.Handled = true;
                }
                else if (e.Key == Key.D && InkCanvas.HasSelectedStrokes)
                {
                    InkCanvas.DuplicateSelectedStrokes();
                    e.Handled = true;
                }
                else if (e.Key == Key.C && InkCanvas.HasSelection)
                {
                    BtnLassoCopyImage_Click(sender, new RoutedEventArgs());
                    e.Handled = true;
                }
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (InkCanvas.IsPickingAxesOrigin)
            {
                InkCanvas.CancelPickAxesOrigin();
            }
            else if (InkCanvas.HasPendingAxesClicks)
            {
                InkCanvas.CancelAxesClicks();
            }
            else if (InkCanvas.HasPendingThreePointCircle)
            {
                InkCanvas.CancelThreePointCircle();
            }
            else if (InkCanvas.HasPendingCuboid)
            {
                InkCanvas.CancelPendingCuboid();
            }
            else if (InkCanvas.IsReplayingInk)
            {
                InkCanvas.StopInkReplay();
            }
            else if (SpotlightLayer.Visibility == Visibility.Visible)
            {
                SpotlightLayer.Visibility = Visibility.Collapsed;
            }
            else if (CurtainLayer.Visibility == Visibility.Visible)
            {
                CurtainLayer.Visibility = Visibility.Collapsed;
            }
            else if (PenPopover.Visibility == Visibility.Visible ||
                EraserPopover.Visibility == Visibility.Visible ||
                ShapePopover.Visibility == Visibility.Visible ||
                BgPopover.Visibility == Visibility.Visible ||
                ToolsPopover.Visibility == Visibility.Visible ||
                StickerPopover.Visibility == Visibility.Visible ||
                AddPageTemplatePopover.Visibility == Visibility.Visible)
            {
                CloseAllPopovers();
            }
            else if (_isMiniBoardOpen)
            {
                RetractMiniBoard();
            }
            else if (GeometryOverlay.IsAnyToolVisible)
            {
                GeometryOverlay.HideAll();
            }
            else if (_isCameraSidebarOpen)
            {
                BtnCameraSidebar_Click(sender, new RoutedEventArgs());
            }
            else if (_isPdfSidebarOpen)
            {
                BtnClosePdfSidebar_Click(sender, new RoutedEventArgs());
            }
            else if (InkCanvas.HasSelection)
            {
                InkCanvas.ClearSelection();
            }
            else
            {
                ApplyToolMode(ToolMode.Cursor);
                SnapDockToEdge(_settings.DockSnapMode, animate: true);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.B && Keyboard.FocusedElement is not TextBox)
        {
            SetWhiteboardMode(!_isWhiteboardMode);
            e.Handled = true;
        }
        else if ((e.Key == Key.Delete || e.Key == Key.Back) && InkCanvas.HasSelection)
        {
            InkCanvas.DeleteSelectedStrokes();
            e.Handled = true;
        }
        else if (e.Key == Key.Space && _isWhiteboardMode && _hasVideoBackground)
        {
            BtnVideoPlayPause_Click(sender, e);
            e.Handled = true;
        }
    }

    #endregion
}

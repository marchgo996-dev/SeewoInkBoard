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
using System.Windows.Shell;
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
    private RandomPickerWindow? _randomPickerWindow;
    private PhoneCastWindow? _phoneCastWindow;
    private FlashcardWindow? _flashcardWindow;

    // 贴纸库与画布贴纸状态
    private string _activeStickerFolder = "常用贴纸";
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
    private int _cameraDeviceIndex;
    private double _cameraRotation;
    private bool _cameraMirrored;
    private double _cameraZoom = 1.0;

    // PDF 讲义 & GoodNotes 风格连续 A4 分页状态
    private bool _hasPdfLoaded;
    private bool _isPdfScrollMode = true;
    private int _pdfCurrentPageIndex;
    private double _pdfZoom = 1.0;
    private readonly List<BitmapSource> _pdfPageBitmaps = new();
    private readonly Dictionary<int, WhiteboardPage> _pdfSingleInkPages = new();
    private readonly WhiteboardPage _pdfScrollInkPage = new();
    private bool _isA4ScrollMode;
    private readonly List<BitmapSource> _a4SheetBitmaps = new();
    private readonly List<Color> _a4SheetColors = new();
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
    private ToolMode _toolBeforeCollapse = ToolMode.Pen;
    private bool _wasWhiteboardBeforeCollapse;

    // 课堂聚光灯状态
    private bool _isSpotlightDragging;
    private Point _spotlightCenter = new(640, 360);
    private double _spotlightRadius = 155.0;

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

    private readonly double[] _videoSpeeds = { 0.5, 1.0, 1.5, 2.0 };
    private int _videoSpeedIndex = 1;
    private readonly DispatcherTimer _videoProgressTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _colorLongPressTimer;
    private Button? _longPressSwatch;
    private bool _colorLongPressFired;

    // Dock dragging state
    private bool _isDraggingDock;
    private Point _dockDragStartMouse;
    private double _dockStartLeft;
    private double _dockStartTop;

    private static readonly SolidColorBrush ScreenHitBrush = new(Color.FromArgb(1, 0, 0, 0));

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WM_STYLECHANGING = 0x007C;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;

    private bool _useWindowChromeRendering;
    private bool _isPassThroughMode;
    private bool _isWin32TransparentApplied;
    private readonly DispatcherTimer _passThroughCursorTimer;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT_WIN32
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT_WIN32 lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct STYLESTRUCT
    {
        public int styleOld;
        public int styleNew;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled(out bool enabled);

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
        ConfigureHardwareTransparentWindow();
        InitializeComponent();
        _isUiReady = true;

        InkCanvas.Settings = _settings;
        InkCanvas.SetPage(_screenPage);
        InkCanvas.StateChanged += (_, _) => UpdateToolbarState();
        InkCanvas.PalmEraserStateChanged += (_, active) =>
        {
            _isPalmActive = active;
            UpdateStatusBadge();
        };
        InkCanvas.StatusToastRequested += (_, msg) => ShowToast(msg);
        InkCanvas.SelectionChanged += (_, hasSel) =>
        {
            LassoActionBar.Visibility = hasSel ? Visibility.Visible : Visibility.Collapsed;
            bool hasStrokes = InkCanvas.HasSelectedStrokes;
            BtnLassoSaveStickerInkOnly.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            BtnLassoDuplicate.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            BtnLassoDelete.Visibility = hasStrokes ? Visibility.Visible : Visibility.Collapsed;
            LassoActionHintText.Text = hasStrokes ? "已选笔迹：" : "已选区域：";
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

            GridScaleTransform.ScaleX = z;
            GridScaleTransform.ScaleY = z;
            GridPanTransform.X = offset.X;
            GridPanTransform.Y = offset.Y;

            if (_hasPhoneCastActive || _hasCameraActive)
            {
                _cameraZoom = z;
                CameraScaleTransform.ScaleX = _cameraMirrored ? -z : z;
                CameraScaleTransform.ScaleY = z;
                CameraPanTransform.X = offset.X;
                CameraPanTransform.Y = offset.Y;
                MultiPhotoScaleTransform.ScaleX = z;
                MultiPhotoScaleTransform.ScaleY = z;
                MultiPhotoPanTransform.X = offset.X;
                MultiPhotoPanTransform.Y = offset.Y;
                BtnCameraZoomReset.Content = $"{z:0.0}x";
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
                    BtnPdfZoomReset.Content = $"{Math.Round(z * 100)}%";
                    UpdatePdfCurrentPageFromScroll(offset.Y / Math.Max(0.2, z));
                }
                else if (_isA4ScrollMode)
                {
                    _a4Zoom = z;
                    BtnA4ZoomReset.Content = $"{Math.Round(z * 100)}%";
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
                BtnPdfZoomReset.Content = $"{Math.Round(z * 100)}%";
            }
        };

        _memoryOptimizer.AutoOptimized += (_, r) =>
        {
            Dispatcher.BeginInvoke(() => ShowToast($"Mem Reduct 自动清理：本进程 {r.BeforeMb:0}→{r.AfterMb:0} MB，系统内存 {r.SystemLoadPercent}%"));
        };

        TouchNumericDrag.AttachToWindow(this);

        _pptSync.StateChanged += OnPptStateChanged;
        _pincoWatcher.PincoAnnotationIntercepted += (_, _) =>
        {
            // 检测到希沃品课打开了自带批注：自动展开本工具并切换到屏幕批注画笔！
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
        _cameraService.FrameArrived += (_, frame) =>
        {
            _lastRawLiveFrame = frame;
            if (Interlocked.Exchange(ref _uiFramePending, 1) == 1)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiFramePending, 0);
                if (_hasCameraActive && _lastRawLiveFrame != null)
                    CameraFeedImage.Source = _lastRawLiveFrame;
            }, DispatcherPriority.Render);
        };
        _phoneCastServer.FrameArrived += (_, frame) =>
        {
            _lastRawLiveFrame = frame;
            if (Interlocked.Exchange(ref _uiFramePending, 1) == 1)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiFramePending, 0);
                if (!_hasPhoneCastActive || _lastRawLiveFrame == null) return;
                PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
                MultiPhotoGrid.Visibility = Visibility.Collapsed;
                CameraFeedImage.Visibility = Visibility.Visible;
                CameraFeedImage.Source = _lastRawLiveFrame;
                CameraNameText.Text = $"📱 {_phoneCastServer.ActiveSourceLabel}";
                if (!_phoneCastFirstFrameReceived)
                {
                    _phoneCastFirstFrameReceived = true;
                    _cameraZoom = 1.0;
                    _cameraRotation = 0;
                    ApplyMediaFitMode();
                    ApplyCameraTransform();
                    CameraFeedImage.Visibility = Visibility.Visible;
                    MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
                    CameraControlBar.Visibility = Visibility.Visible;
                    BtnCameraSwitch.Visibility = Visibility.Collapsed;
                    BtnPhoneQrReopen.Visibility = Visibility.Visible;
                    SetWhiteboardMode(true);
                    _phoneCastWindow?.Hide();
                    ShowToast($"已接入{_phoneCastServer.ActiveSourceLabel}，已自适应屏幕大小");
                }
            }, DispatcherPriority.Render);
        };
        _phoneCastServer.PhotoUploaded += (_, photo) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_hasPhoneCastActive) return;
                _phonePhotoOriginals.Add(photo);
                _phonePhotos.Add(_isScanEnhanced ? DocumentScanEnhancer.Enhance(photo) : photo);
                _phonePhotoIndex = _phonePhotos.Count - 1;
                if (_phonePhotos.Count >= 2)
                    _isMultiPhotoGridMode = true;
                _cameraZoom = 1.0;
                ApplyMediaFitMode();
                ApplyCameraTransform();
                ShowCurrentPhonePhoto();
                if (!_phoneCastFirstFrameReceived)
                {
                    _phoneCastFirstFrameReceived = true;
                    MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
                    CameraControlBar.Visibility = Visibility.Visible;
                    BtnCameraSwitch.Visibility = Visibility.Collapsed;
                    BtnPhoneQrReopen.Visibility = Visibility.Visible;
                    SetWhiteboardMode(true);
                    _phoneCastWindow?.Hide();
                }
                ShowToast(_isMultiPhotoGridMode
                    ? $"已收到手机照片（共 {_phonePhotos.Count} 张），已自动同屏展示"
                    : (_isScanEnhanced ? "已收到手机照片并完成文档扫描增强" : "已收到手机照片，已自适应屏幕大小"));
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
            var fadeOut = new DoubleAnimation(ToastBadge.Opacity, 0, TimeSpan.FromMilliseconds(240));
            fadeOut.Completed += (_, _) => ToastBadge.Visibility = Visibility.Collapsed;
            ToastBadge.BeginAnimation(OpacityProperty, fadeOut);
        };

        _colorLongPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _colorLongPressTimer.Tick += OnColorLongPressTick;

        _passThroughCursorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _passThroughCursorTimer.Tick += (_, _) => UpdateWin32PassThroughForCursor();

        SizeChanged += (_, _) =>
        {
            if (_isGridVisible)
                RedrawTeachingGrid();
        };
    }

    private void ConfigureHardwareTransparentWindow()
    {
        bool dwmEnabled = false;
        try { DwmIsCompositionEnabled(out dwmEnabled); } catch { }

        if (dwmEnabled)
        {
            // 学习 InkCanvasForClass 的 PerformanceTransparentWin：
            // 用 DWM WindowChrome 全屏玻璃帧替代 AllowsTransparency="True"，
            // 彻底摆脱 WPF 软件分层窗口（UpdateLayeredWindow）回读瓶颈，开启真 Direct3D 硬件加速！
            _useWindowChromeRendering = true;
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                GlassFrameThickness = WindowChrome.GlassFrameCompleteThickness,
                CaptionHeight = 0,
                CornerRadius = new CornerRadius(0),
                ResizeBorderThickness = new Thickness(0)
            });

            var root = new FrameworkElementFactory(typeof(Border));
            root.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            var decorator = new FrameworkElementFactory(typeof(System.Windows.Documents.AdornerDecorator));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(UIElement.ClipToBoundsProperty, true);
            decorator.AppendChild(presenter);
            root.AppendChild(decorator);
            Template = new ControlTemplate { TargetType = typeof(Window), VisualTree = root };
            Background = Brushes.Transparent;
        }
        else
        {
            _useWindowChromeRendering = false;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 设置 WS_EX_NOACTIVATE：批注时不抢占底层视频/PPT/浏览器窗口焦点，确保背景实时播放绝不定格！
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        int extra = _useWindowChromeRendering ? (WS_EX_NOACTIVATE | WS_EX_LAYERED) : WS_EX_NOACTIVATE;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | extra);

        if (_useWindowChromeRendering && HwndSource.FromHwnd(hwnd) is HwndSource source)
        {
            source.AddHook(WindowChromeHook);
        }
    }

    private IntPtr WindowChromeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_STYLECHANGING && wParam.ToInt32() == GWL_EXSTYLE)
        {
            var ss = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
            ss.styleNew |= WS_EX_LAYERED;
            Marshal.StructureToPtr(ss, lParam, false);
            handled = true;
        }
        else if (msg == WM_NCHITTEST && _isPassThroughMode)
        {
            long val = lParam.ToInt64();
            int sx = unchecked((short)(val & 0xFFFF));
            int sy = unchecked((short)((val >> 16) & 0xFFFF));
            Point pt = PointFromScreen(new Point(sx, sy));
            if (!IsPointOverInteractiveUi(pt))
            {
                handled = true;
                return new IntPtr(HTTRANSPARENT);
            }
        }
        return IntPtr.Zero;
    }

    private bool IsPointOverInteractiveUi(Point windowPoint)
    {
        if (IsPointInElementBounds(DockContainer, windowPoint, 8)) return true;
        if (IsPointInElementBounds(FloatingBall, windowPoint, 8)) return true;
        if (IsPointInElementBounds(PptLeftFlipBtn, windowPoint, 6)) return true;
        if (IsPointInElementBounds(PptRightFlipBtn, windowPoint, 6)) return true;
        if (SpotlightLayer.Visibility == Visibility.Visible) return true;
        if (StickerOverlayCanvas.Children.Count > 0)
        {
            foreach (UIElement child in StickerOverlayCanvas.Children)
            {
                if (child is FrameworkElement fe && IsPointInElementBounds(fe, windowPoint, 4))
                    return true;
            }
        }
        return false;
    }

    private bool IsPointInElementBounds(FrameworkElement el, Point windowPoint, double pad)
    {
        if (el.Visibility != Visibility.Visible || el.ActualWidth <= 0 || el.ActualHeight <= 0)
            return false;
        try
        {
            Point tl = el.TranslatePoint(new Point(0, 0), this);
            Rect r = new(tl.X - pad, tl.Y - pad, el.ActualWidth + pad * 2, el.ActualHeight + pad * 2);
            return r.Contains(windowPoint);
        }
        catch
        {
            return false;
        }
    }

    private void SyncPassThroughMode(bool enabled)
    {
        _isPassThroughMode = enabled;
        if (enabled)
        {
            if (!_passThroughCursorTimer.IsEnabled)
                _passThroughCursorTimer.Start();
            UpdateWin32PassThroughForCursor();
        }
        else
        {
            _passThroughCursorTimer.Stop();
            SetWin32ClickThrough(false);
        }
    }

    private void UpdateWin32PassThroughForCursor()
    {
        if (!_isPassThroughMode)
        {
            SetWin32ClickThrough(false);
            return;
        }

        if (!GetCursorPos(out var ptScreen))
            return;

        try
        {
            Point winPt = PointFromScreen(new Point(ptScreen.X, ptScreen.Y));
            bool overUi = IsPointOverInteractiveUi(winPt);
            SetWin32ClickThrough(!overUi);
        }
        catch { }
    }

    private void SetWin32ClickThrough(bool clickThrough)
    {
        if (_isWin32TransparentApplied == clickThrough)
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        int next = clickThrough
            ? (exStyle | WS_EX_TRANSPARENT)
            : (exStyle & ~WS_EX_TRANSPARENT);
        SetWindowLong(hwnd, GWL_EXSTYLE, next);
        _isWin32TransparentApplied = clickThrough;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyToolbarTheme(_settings.ToolbarTheme);
        _pptSync.IsEnabled = _settings.EnablePptSync;
        try
        {
            var savedPen = (Color)ColorConverter.ConvertFromString(_settings.LastPenColorHex);
            InkCanvas.PenColor = savedPen;
            PenColorDot.Fill = new SolidColorBrush(savedPen);
        }
        catch { }

        _isUiReady = false;
        ThicknessSlider.Value = Math.Clamp(_settings.LastPenThickness, 0.3, 26.0);
        ThicknessValueText.Text = $"{ThicknessSlider.Value:0.0}px";
        _isUiReady = true;
        InkCanvas.PenThickness = ThicknessSlider.Value;

        // 默认进入始终为普通画笔（钢笔），打开即可直接批注
        PenStyle startupPenStyle = PenStyle.SeewoCalligraphy;
        InkCanvas.PenStyle = startupPenStyle;
        BtnStyleCalligraphy.IsChecked = true;
        BtnStyleBallpoint.IsChecked = false;
        BtnStyleHighlighter.IsChecked = false;
        BtnStyleTape.IsChecked = false;
        BtnStyleLaser.IsChecked = false;
        SyncPenPopoverFromSettings();

        ApplyBoardAndDisplaySettings();
        ApplyToolbarVisibility();
        SnapDockToEdge(_settings.DockSnapMode, animate: false);

        _memoryOptimizer.AutoOptimizeEnabled = _settings.AutoMemoryOptimize;
        _memoryOptimizer.AutoThresholdMb = _settings.AutoMemoryThresholdMb;
        _memoryOptimizer.Start();

        switch (_settings.StartupMode)
        {
            case StartupMode.Whiteboard:
                SetWhiteboardMode(true);
                ApplyToolMode(ToolMode.Pen);
                break;
            case StartupMode.ScreenCursor:
                SetWhiteboardMode(false);
                ApplyToolMode(ToolMode.Cursor);
                break;
            default:
                // 默认直接进入屏幕批注模式，打开即可写
                SetWhiteboardMode(false);
                ApplyToolMode(ToolMode.Pen);
                break;
        }

        UpdateToolbarState();
        PlayDockEntranceAnimation();
        _pptSync.Start();

        _pincoWatcher.IsEnabled = _settings.AutoCloseSeewoPincoAnnotation;
        if (_pincoWatcher.IsEnabled)
            _pincoWatcher.Start();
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

    private static void FadeInElement(UIElement el, int ms = 190)
    {
        el.Opacity = 0;
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void ApplyBoardAndDisplaySettings()
    {
        try
        {
            var savedBoard = (Color)ColorConverter.ConvertFromString(_settings.LastBoardColorHex);
            SolidBgBorder.Background = new SolidColorBrush(savedBoard);
        }
        catch { }

        _isGridVisible = _settings.WhiteboardGridStyle != WhiteboardGridStyle.None;
        BtnGridToggle.IsChecked = _isGridVisible;
        GridOverlay.Visibility = _isGridVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_isGridVisible)
            RedrawTeachingGrid();

        ApplyMediaFitMode();
        if (_hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived))
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;

        double scale = Math.Clamp(_settings.DockScaleFactor, 0.80, 1.25);
        DockScale.ScaleX = scale;
        DockScale.ScaleY = scale;
        MainDock.Opacity = Math.Clamp(_settings.DockOpacity, 0.65, 1.0);
        StatusBadge.Visibility = _settings.ShowStatusBadge ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyMediaFitMode()
    {
        Stretch stretch = _settings.MediaFitMode == MediaFitMode.UniformToFill
            ? Stretch.UniformToFill
            : Stretch.Uniform;
        CameraFeedImage.Stretch = stretch;
        BgImage.Stretch = stretch;
        BtnCameraFitMode.Content = stretch == Stretch.Uniform ? "⛶ 自适应" : "⊞ 铺满";
    }

    private void ApplyToolbarTheme(ToolbarTheme theme)
    {
        ThemeManager.Apply(theme);
        _phoneCastServer.ActiveTheme = theme;

        if (theme == ToolbarTheme.MacFrosted)
        {
            DockCapsule1.CornerRadius = new CornerRadius(26);
            DockCapsule2.CornerRadius = new CornerRadius(26);
            DockCapsule2.Margin = new Thickness(6, 0, 0, 0);
        }
        else
        {
            DockCapsule1.CornerRadius = new CornerRadius(16);
            DockCapsule2.CornerRadius = new CornerRadius(16);
            DockCapsule2.Margin = new Thickness(9, 0, 0, 0);
        }

        // 切换主题后同步更新连续页卡阴影对比度
        if (_hasPdfLoaded && _isPdfScrollMode)
            RebuildPdfScrollCards();
        else if (_isA4ScrollMode && _a4SheetBitmaps.Count > 0)
            RefreshCurrentBoardPageVisual();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            ShowToast("为防止课堂误关，请点击「设置 → 退出程序」关闭软件");
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        SettingsPersistence.Save(_settings);
        _ = _cameraService.StopAsync();
        _phoneCastServer.Dispose();
        _memoryOptimizer.Dispose();
        _phoneCastWindow?.Close();
        _settingsWindow?.Close();
        _countdownWindow?.Close();
        _randomPickerWindow?.Close();
        _pptSync.Dispose();
        _pincoWatcher.Dispose();
        base.OnClosed(e);
    }

    #region Toast, Animations & Auto-Snap Docking

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBadge.Visibility = Visibility.Visible;
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160));
        ToastBadge.BeginAnimation(OpacityProperty, fadeIn);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void SnapDockToEdge(DockSnapMode mode, bool animate)
    {
        ApplyDockSymmetry(mode == DockSnapMode.BottomRight);

        if (mode == DockSnapMode.Manual)
            return;

        DockContainer.UpdateLayout();
        double scale = Math.Clamp(_settings.DockScaleFactor, 0.80, 1.25);
        double dockW = (DockContainer.ActualWidth > 0 ? DockContainer.ActualWidth : 860) * scale;
        double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;

        double targetLeft = mode switch
        {
            DockSnapMode.BottomLeft => 22.0,
            DockSnapMode.BottomRight => Math.Max(16.0, screenW - dockW - 22.0),
            _ => Math.Max(16.0, (screenW - dockW) / 2.0)
        };

        Canvas.SetTop(DockContainer, double.NaN);
        Canvas.SetBottom(DockContainer, 22.0);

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
        anim.Completed += (_, _) => Canvas.SetLeft(DockContainer, targetLeft);
        DockContainer.BeginAnimation(Canvas.LeftProperty, anim);
    }

    private void ApplyDockSymmetry(bool mirrorForRight)
    {
        if (_isDockMirrored == mirrorForRight)
            return;

        _isDockMirrored = mirrorForRight;

        // 交换主副胶囊位置，使吸附右下角时核心书写胶囊紧贴右下角边缘
        MainDock.Children.Clear();
        double gap = _settings.ToolbarTheme == ToolbarTheme.MacFrosted ? 6.0 : 9.0;
        if (mirrorForRight)
        {
            DockCapsule2.Margin = new Thickness(0);
            DockCapsule1.Margin = new Thickness(gap, 0, 0, 0);
            MainDock.Children.Add(DockCapsule2);
            MainDock.Children.Add(DockCapsule1);
        }
        else
        {
            DockCapsule1.Margin = new Thickness(0);
            DockCapsule2.Margin = new Thickness(gap, 0, 0, 0);
            MainDock.Children.Add(DockCapsule1);
            MainDock.Children.Add(DockCapsule2);
        }

        ReversePanelChildren(DockCapsule1Panel);
        ReversePanelChildren(DockCapsule2Panel);
    }

    private static void ReversePanelChildren(Panel panel)
    {
        var items = new UIElement[panel.Children.Count];
        panel.Children.CopyTo(items, 0);
        panel.Children.Clear();
        for (int i = items.Length - 1; i >= 0; i--)
            panel.Children.Add(items[i]);
    }

    private static void ShowPopoverAnimated(Border popover)
    {
        popover.Visibility = Visibility.Visible;
        popover.Opacity = 0;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        popover.BeginAnimation(OpacityProperty, fade);

        if (popover.RenderTransform is TranslateTransform tt)
        {
            var slide = new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            tt.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private static void HidePopoverAnimated(Border popover)
    {
        if (popover.Visibility != Visibility.Visible)
            return;

        var fade = new DoubleAnimation(popover.Opacity, 0, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (popover.Opacity < 0.05)
                popover.Visibility = Visibility.Collapsed;
        };
        popover.BeginAnimation(OpacityProperty, fade);
    }

    #endregion

    #region Dedicated Settings Module

    private void BtnOpenSettings_Click(object sender, RoutedEventArgs e)
    {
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
            if (_pincoWatcher.IsEnabled) _pincoWatcher.Start();
            else _pincoWatcher.Stop();
            if (InkCanvas.PenStyle == PenStyle.Laser)
            {
                InkCanvas.PenColor = _settings.Laser.Color;
                PenColorDot.Fill = new SolidColorBrush(_settings.Laser.Color);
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
            ApplyBoardAndDisplaySettings();
            SyncPenPopoverFromSettings();
            ApplyToolbarTheme(_settings.ToolbarTheme);
            SnapDockToEdge(_settings.DockSnapMode, animate: true);
            SettingsPersistence.Save(_settings);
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
        InkCanvas.ToolMode = mode;

        BtnCursor.IsChecked = mode == ToolMode.Cursor;
        BtnPen.IsChecked = mode == ToolMode.Pen;
        BtnLasso.IsChecked = mode == ToolMode.Lasso;
        BtnEraser.IsChecked = mode == ToolMode.Eraser;
        BtnTools.IsChecked = false;
        BtnShape.IsChecked = mode is not (ToolMode.Cursor or ToolMode.Pen or ToolMode.Lasso or ToolMode.Eraser);

        if (!_isWhiteboardMode)
        {
            ScreenHitLayer.Background = mode == ToolMode.Cursor ? null : ScreenHitBrush;
            InkCanvas.IsHitTestVisible = mode != ToolMode.Cursor;
        }
        else
        {
            ScreenHitLayer.Background = null;
            InkCanvas.IsHitTestVisible = mode != ToolMode.Cursor;
        }

        SyncPassThroughMode(!_isWhiteboardMode && !_isMiniBoardOpen && mode == ToolMode.Cursor);
        StickerOverlayCanvas.IsHitTestVisible = mode is ToolMode.Lasso or ToolMode.Cursor;
        UpdateStatusBadge();
    }

    private void SetWhiteboardMode(bool enabled)
    {
        _isWhiteboardMode = enabled;
        SyncPassThroughMode(!enabled && !_isMiniBoardOpen && InkCanvas.ToolMode == ToolMode.Cursor);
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
        PageControlsPanel.Visibility = enabled && !_hasPdfLoaded ? Visibility.Visible : Visibility.Collapsed;
        PdfControlBar.Visibility = enabled && _hasPdfLoaded ? Visibility.Visible : Visibility.Collapsed;
        VideoControlBar.Visibility = enabled && _hasVideoBackground ? Visibility.Visible : Visibility.Collapsed;
        bool showCamBar = enabled && (_hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived));
        bool wasCamBar = CameraControlBar.Visibility == Visibility.Visible;
        CameraControlBar.Visibility = showCamBar ? Visibility.Visible : Visibility.Collapsed;
        if (showCamBar && !wasCamBar)
            FadeInElement(CameraControlBar, 180);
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
        PageIndicatorText.Text = $"{_currentBoardPageIndex + 1} / {_boardPages.Count}";
        PptPageIndicatorText.Text = $"PPT {_currentPptSlide}/{_totalPptSlides}";
    }

    private void UpdateStatusBadge()
    {
        if (_isPalmActive)
        {
            StatusText.Text = "手掌擦除中...";
            ModeDot.Fill = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            return;
        }

        string modeName = _isWhiteboardMode
            ? (_hasPhoneCastActive && _phoneCastFirstFrameReceived ? _phoneCastServer.ActiveSourceLabel
                : (_hasCameraActive ? "实物展台（摄像头）" : (_hasVideoBackground ? "教学白板 · 视频背景" : "教学白板")))
            : (_isPptActive
                ? $"PPT 放映联动 ({_currentPptSlide}/{_totalPptSlides})"
                : (InkCanvas.ToolMode == ToolMode.Cursor ? "桌面穿透模式" : "屏幕批注（实时背景）"));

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
            ToolMode.ShapeTriangle => "三角形",
            ToolMode.ShapeRightTriangle => "直角三角",
            ToolMode.ShapeDiamond => "菱形",
            ToolMode.ShapeStar => "五角星",
            ToolMode.ShapeAxes => "坐标系",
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
            : (_isPptActive && !_isWhiteboardMode
                ? new SolidColorBrush(Color.FromRgb(249, 115, 22))
                : (_hasVideoBackground && _isWhiteboardMode
                    ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
                    : new SolidColorBrush(Color.FromRgb(34, 197, 94))));
    }

    private void CloseAllPopovers()
    {
        HidePopoverAnimated(PenPopover);
        HidePopoverAnimated(ShapePopover);
        HidePopoverAnimated(BgPopover);
        HidePopoverAnimated(ToolsPopover);
        HidePopoverAnimated(StickerPopover);
        HidePopoverAnimated(AddPageTemplatePopover);
        BtnBackgroundPanel.IsChecked = false;
        BtnStickersDock.IsChecked = false;
        BtnTools.IsChecked = false;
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
        PptLeftFlipBtn.Visibility = pptVis;
        PptRightFlipBtn.Visibility = pptVis;

        if (_isPptActive)
        {
            if (_isWhiteboardMode)
                SetWhiteboardMode(false);
            InkCanvas.SetPage(GetOrCreatePptPage(_currentPptSlide));
        }
        else if (!_isWhiteboardMode)
        {
            InkCanvas.SetPage(_screenPage);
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
            CloseAllPopovers();
            if (show)
                ShowPopoverAnimated(PenPopover);
        }
        else
        {
            CloseAllPopovers();
        }
    }

    private void ToolShape_Click(object sender, RoutedEventArgs e)
    {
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
        CloseAllPopovers();
        if (show)
            ShowPopoverAnimated(ShapePopover);
        BtnShape.IsChecked = true;
    }

    private void BtnTools_Click(object sender, RoutedEventArgs e)
    {
        bool show = ToolsPopover.Visibility != Visibility.Visible;
        CloseAllPopovers();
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

    private void BtnOpenMiniBoard_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_isMiniBoardOpen)
            RetractMiniBoard();
        else
            PullDownMiniBoard();
    }

    private void PullDownMiniBoard()
    {
        _isMiniBoardOpen = true;
        _pageBeforeMiniBoard = InkCanvas.CurrentPage;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double h = Math.Max(360, screenH - 104);
        MiniBoardCurtain.Height = h;
        MiniBoardCurtain.Visibility = Visibility.Visible;
        InkCanvas.SetPage(_miniBoardPage);
        if (InkCanvas.ToolMode == ToolMode.Cursor)
            ApplyToolMode(ToolMode.Pen);

        Color bg = _miniBoardColors[_miniBoardBgIndex];
        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        if (luma < 90 && InkCanvas.PenColor == Color.FromRgb(17, 24, 39))
        {
            InkCanvas.PenColor = Colors.White;
            PenColorDot.Fill = Brushes.White;
            RefreshPenPopoverPreview();
        }

        MiniBoardSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        MiniBoardSlideTransform.Y = -h - 20;
        var anim = new DoubleAnimation(-h - 20, 0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        MiniBoardSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
        UpdateToolbarState();
    }

    private void RetractMiniBoard()
    {
        _isMiniBoardOpen = false;
        double h = MiniBoardCurtain.Height > 0 ? MiniBoardCurtain.Height : 720;
        var restorePage = _pageBeforeMiniBoard ?? (_isWhiteboardMode ? _boardPages[_currentBoardPageIndex] : _screenPage);
        InkCanvas.SetPage(restorePage);
        _pageBeforeMiniBoard = null;

        var anim = new DoubleAnimation(MiniBoardSlideTransform.Y, -h - 24, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        anim.Completed += (_, _) =>
        {
            if (!_isMiniBoardOpen)
                MiniBoardCurtain.Visibility = Visibility.Collapsed;
        };
        MiniBoardSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
        UpdateToolbarState();
    }

    private void BtnMiniBoardRetract_Click(object sender, RoutedEventArgs e) => RetractMiniBoard();

    private void BtnMiniBoardBg_Click(object sender, RoutedEventArgs e)
    {
        _miniBoardBgIndex = (_miniBoardBgIndex + 1) % _miniBoardColors.Length;
        Color bg = _miniBoardColors[_miniBoardBgIndex];
        MiniBoardCurtain.Background = new SolidColorBrush(bg);

        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        if (luma > 165 && InkCanvas.PenColor == Colors.White)
        {
            InkCanvas.PenColor = Color.FromRgb(17, 24, 39);
            PenColorDot.Fill = new SolidColorBrush(InkCanvas.PenColor);
            RefreshPenPopoverPreview();
        }
        else if (luma < 90 && InkCanvas.PenColor == Color.FromRgb(17, 24, 39))
        {
            InkCanvas.PenColor = Colors.White;
            PenColorDot.Fill = Brushes.White;
            RefreshPenPopoverPreview();
        }
    }

    private void MiniBoardHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _isDraggingMiniBoardHandle = true;
        _miniBoardDragStartY = e.GetPosition(RootGrid).Y;
        _miniBoardStartHeight = MiniBoardCurtain.Height;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void MiniBoardHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingMiniBoardHandle) return;
        double curY = e.GetPosition(RootGrid).Y;
        double maxH = Math.Max(360, (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight) - 96);
        MiniBoardCurtain.Height = Math.Clamp(_miniBoardStartHeight + (curY - _miniBoardDragStartY), 240, maxH);
        e.Handled = true;
    }

    private void MiniBoardHandle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingMiniBoardHandle) return;
        _isDraggingMiniBoardHandle = false;
        ((UIElement)sender).ReleaseMouseCapture();
        e.Handled = true;
    }

    private void BtnOpenToolbarEditor_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new ToolbarEditorWindow(_settings.HiddenDockTools) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _settings.HiddenDockTools = dlg.HiddenToolKeys;
            SettingsPersistence.Save(_settings);
            ApplyToolbarVisibility();
            SnapDockToEdge(_settings.DockSnapMode, animate: true);
            ShowToast("已更新底栏工具显示");
        }
    }

    private void ApplyToolbarVisibility()
    {
        var hidden = new HashSet<string>(_settings.HiddenDockTools ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        BtnCursor.Visibility = hidden.Contains("Cursor") ? Visibility.Collapsed : Visibility.Visible;
        BtnShape.Visibility = hidden.Contains("Shape") ? Visibility.Collapsed : Visibility.Visible;
        BtnLasso.Visibility = hidden.Contains("Lasso") ? Visibility.Collapsed : Visibility.Visible;
        BtnEraser.Visibility = hidden.Contains("Eraser") ? Visibility.Collapsed : Visibility.Visible;
        BtnClear.Visibility = hidden.Contains("Clear") ? Visibility.Collapsed : Visibility.Visible;
        Visibility undoVis = hidden.Contains("UndoRedo") ? Visibility.Collapsed : Visibility.Visible;
        BtnUndo.Visibility = undoVis;
        BtnRedo.Visibility = undoVis;
        BtnWhiteboardMode.Visibility = hidden.Contains("Whiteboard") ? Visibility.Collapsed : Visibility.Visible;
        BtnVisualizerDock.Visibility = hidden.Contains("Visualizer") ? Visibility.Collapsed : Visibility.Visible;
        BtnPhoneCastDock.Visibility = hidden.Contains("PhoneCast") ? Visibility.Collapsed : Visibility.Visible;
        BtnStickersDock.Visibility = hidden.Contains("Stickers") ? Visibility.Collapsed : Visibility.Visible;
        BtnBackgroundPanel.Visibility = hidden.Contains("Background") ? Visibility.Collapsed : Visibility.Visible;
        BtnTools.Visibility = hidden.Contains("Tools") ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BtnOptimizeMemory_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var r = _memoryOptimizer.OptimizeNow();
        UpdateToolsMemoryBadge();
        string mode = r.UsedSystemClean ? "Mem Reduct 系统级清理" : "Mem Reduct 深度清理";
        ShowToast($"{mode}：释放 {r.FreedMb:0.0} MB · 当前系统内存 {r.SystemLoadPercent}%（本软件 {r.CurrentProcMb:0} MB）");
    }

    private void ToolLasso_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (InkCanvas.ToolMode == ToolMode.Lasso)
        {
            InkCanvas.ClearSelection();
            InkCanvas.IsRectLasso = !InkCanvas.IsRectLasso;
            LassoBtnLabel.Text = InkCanvas.IsRectLasso ? "方框" : "套索";
            ShowToast(InkCanvas.IsRectLasso
                ? "已切换为方形套索（支持直接截屏与存为贴纸）"
                : "已切换为自由套索");
            return;
        }

        ApplyToolMode(ToolMode.Lasso);
        LassoBtnLabel.Text = InkCanvas.IsRectLasso ? "方框" : "套索";
        ShowToast(InkCanvas.IsRectLasso
            ? "方形套索：框选后可直接截屏或存为贴纸（再点切换自由套索）"
            : "套索模式：圈选笔迹后可拖动或存为贴纸（再点切换方形套索）");
    }

    private void BtnLassoDuplicate_Click(object sender, RoutedEventArgs e) => InkCanvas.DuplicateSelectedStrokes();
    private void BtnLassoDelete_Click(object sender, RoutedEventArgs e) => InkCanvas.DeleteSelectedStrokes();
    private void BtnLassoClear_Click(object sender, RoutedEventArgs e) => InkCanvas.ClearSelection();

    private BitmapSource? CaptureLiveScreenRegion(Rect dipRect)
    {
        try
        {
            Point tl = PointToScreen(new Point(dipRect.Left, dipRect.Top));
            Point br = PointToScreen(new Point(dipRect.Right, dipRect.Bottom));
            int sx = (int)Math.Floor(tl.X);
            int sy = (int)Math.Floor(tl.Y);
            int sw = Math.Max(1, (int)Math.Ceiling(br.X - tl.X));
            int sh = Math.Max(1, (int)Math.Ceiling(br.Y - tl.Y));

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBmp = CreateCompatibleBitmap(screenDc, sw, sh);
            IntPtr oldObj = SelectObject(memDc, hBmp);
            try
            {
                BitBlt(memDc, 0, 0, sw, sh, screenDc, sx, sy, SRCCOPY | CAPTUREBLT);
                var rawBmp = Imaging.CreateBitmapSourceFromHBitmap(
                    hBmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                // GDI BitBlt 抓取的 32 位桌面位图 Alpha 通道为 0，必须转换为不透明 Bgr32 否则在 WPF Image 中不可见
                var opaque = new FormatConvertedBitmap(rawBmp, PixelFormats.Bgr32, null, 0);
                opaque.Freeze();
                return opaque;
            }
            finally
            {
                SelectObject(memDc, oldObj);
                DeleteObject(hBmp);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
        catch
        {
            return null;
        }
    }

    private BitmapSource? CaptureRegionBitmap(Rect screenRect)
    {
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        var clamped = Rect.Intersect(screenRect, new Rect(0, 0, w, h));
        if (clamped.IsEmpty || clamped.Width < 8 || clamped.Height < 8)
            return null;

        var uiVis = UiOverlayCanvas.Visibility;
        var statusVis = StatusBadge.Visibility;
        var toastVis = ToastBadge.Visibility;
        var pptL = PptLeftFlipBtn.Visibility;
        var pptR = PptRightFlipBtn.Visibility;

        try
        {
            UiOverlayCanvas.Visibility = Visibility.Collapsed;
            StatusBadge.Visibility = Visibility.Collapsed;
            ToastBadge.Visibility = Visibility.Collapsed;
            PptLeftFlipBtn.Visibility = Visibility.Collapsed;
            PptRightFlipBtn.Visibility = Visibility.Collapsed;
            RootGrid.UpdateLayout();

            // 非白板模式（屏幕透明批注）：通过 GDI BitBlt 直接截取真实桌面画面 + 当前笔迹与贴纸
            if (!_isWhiteboardMode && !_isMiniBoardOpen)
            {
                Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                return CaptureLiveScreenRegion(clamped);
            }

            int fullW = Math.Max(1, (int)Math.Round(w));
            int fullH = Math.Max(1, (int)Math.Round(h));
            var rtb = new RenderTargetBitmap(fullW, fullH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(RootGrid);

            int cropX = Math.Clamp((int)Math.Floor(clamped.X), 0, fullW - 1);
            int cropY = Math.Clamp((int)Math.Floor(clamped.Y), 0, fullH - 1);
            int cropW = Math.Clamp((int)Math.Ceiling(clamped.Width), 1, fullW - cropX);
            int cropH = Math.Clamp((int)Math.Ceiling(clamped.Height), 1, fullH - cropY);

            var cropped = new CroppedBitmap(rtb, new Int32Rect(cropX, cropY, cropW, cropH));
            cropped.Freeze();
            return cropped;
        }
        finally
        {
            UiOverlayCanvas.Visibility = uiVis;
            StatusBadge.Visibility = statusVis;
            ToastBadge.Visibility = toastVis;
            PptLeftFlipBtn.Visibility = pptL;
            PptRightFlipBtn.Visibility = pptR;
        }
    }

    private void BtnLassoCopyImage_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        InkCanvas.ClearSelection();
        var bmp = CaptureRegionBitmap(rect);
        if (bmp == null) return;

        try
        {
            Clipboard.SetImage(bmp);
            ShowToast("已复制选区截图到剪贴板");
        }
        catch (Exception ex)
        {
            ShowToast($"复制失败：{ex.Message}");
        }
    }

    private void BtnLassoSendToBoard_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        bool wasWhiteboard = _isWhiteboardMode;
        InkCanvas.ClearSelection();
        var bmp = CaptureRegionBitmap(rect);
        if (bmp == null)
        {
            ShowToast("选区截取失败，请重试");
            return;
        }

        if (_isMiniBoardOpen)
            RetractMiniBoard();

        if (!_isWhiteboardMode)
            SetWhiteboardMode(true);

        PlaceBitmapOnCanvas(bmp, useOriginalSize: true, withFrame: true, offsetDelta: wasWhiteboard ? 24.0 : 0.0);
        ShowToast("已衍至白板（套索/鼠标模式下可拖动，右键移除）");
    }

    private void BtnLassoScreenshot_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        // 先清除套索虚线框再截屏，避免把虚线框截进图片
        InkCanvas.ClearSelection();
        var bmp = CaptureRegionBitmap(rect);
        if (bmp == null) return;

        var dlg = new SaveFileDialog
        {
            Title = "保存选区截图",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"选区截图_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };
        if (dlg.ShowDialog(this) == true)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = new FileStream(dlg.FileName, FileMode.Create, FileAccess.Write);
            encoder.Save(fs);
            ShowToast($"已保存选区截图：{System.IO.Path.GetFileName(dlg.FileName)}");
        }
    }

    private void BtnLassoSaveStickerWithBg_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        InkCanvas.ClearSelection();
        var bmp = CaptureRegionBitmap(rect);
        if (bmp == null) return;

        StickerLibraryService.SaveSticker(_activeStickerFolder, bmp);
        ShowToast($"已存为贴纸（含背景）→「{_activeStickerFolder}」");
    }

    private void BtnLassoSaveStickerInkOnly_Click(object sender, RoutedEventArgs e)
    {
        var bmp = InkCanvas.RenderSelectedStrokesToBitmap();
        if (bmp == null)
        {
            ShowToast("选区内没有可保存的笔迹");
            return;
        }

        StickerLibraryService.SaveSticker(_activeStickerFolder, bmp);
        InkCanvas.ClearSelection();
        ShowToast($"已存为透明贴纸（仅笔迹）→「{_activeStickerFolder}」");
    }

    private void BtnOpenStickers_Click(object sender, RoutedEventArgs e)
    {
        bool show = StickerPopover.Visibility != Visibility.Visible;
        CloseAllPopovers();
        if (show)
        {
            _isStickerLibEditMode = false;
            RefreshStickerPopover();
            ShowPopoverAnimated(StickerPopover);
        }
        BtnStickersDock.IsChecked = show;
    }

    private void BtnStickerEditDone_Click(object sender, RoutedEventArgs e)
    {
        _isStickerLibEditMode = false;
        RefreshStickerPopover();
    }

    private bool ConfirmDeleteSticker(string message)
    {
        if (!_settings.ConfirmBeforeDeleteSticker)
            return true;
        return MessageBox.Show(this, message, "删除贴纸", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private static void StartJiggleAnimation(RotateTransform rt)
    {
        var anim = new DoubleAnimation(-2.3, 2.3, TimeSpan.FromMilliseconds(115))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        rt.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    private static void StopJiggleAnimation(RotateTransform rt)
    {
        rt.BeginAnimation(RotateTransform.AngleProperty, null);
        rt.Angle = 0;
    }

    private static Border CreateRedCloseBadge(Action onClick)
    {
        var badge = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.6),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -7, -7, 0),
            Cursor = Cursors.Hand,
            ToolTip = "点击删除贴纸",
            Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 2, Opacity = 0.35 },
            Child = new TextBlock
            {
                Text = "×",
                Foreground = Brushes.White,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            }
        };
        badge.MouseLeftButtonDown += (_, args) => { args.Handled = true; };
        badge.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            onClick();
        };
        return badge;
    }

    private void RefreshStickerPopover()
    {
        BtnStickerEditDone.Visibility = _isStickerLibEditMode ? Visibility.Visible : Visibility.Collapsed;

        var folders = StickerLibraryService.GetFolders();
        if (!folders.Contains(_activeStickerFolder) && folders.Count > 0)
            _activeStickerFolder = folders[0];

        StickerFoldersPanel.Children.Clear();
        foreach (string folder in folders)
        {
            bool isActive = string.Equals(folder, _activeStickerFolder, StringComparison.OrdinalIgnoreCase);
            var tab = new ToggleButton
            {
                Content = folder,
                IsChecked = isActive,
                Style = (Style)FindResource("ToolToggleStyle"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 0),
                FontSize = 11.5
            };
            string captured = folder;
            tab.Click += (_, _) =>
            {
                _activeStickerFolder = captured;
                _isStickerLibEditMode = false;
                RefreshStickerPopover();
            };
            StickerFoldersPanel.Children.Add(tab);
        }

        StickerThumbPanel.Children.Clear();
        var items = StickerLibraryService.GetStickers(_activeStickerFolder);
        StickerEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in items)
        {
            var thumbBmp = StickerLibraryService.LoadBitmap(item.FilePath, 140);
            if (thumbBmp == null) continue;

            var rot = new RotateTransform(0);
            var wrapper = new Grid
            {
                Width = 84,
                Height = 84,
                Margin = new Thickness(6),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = rot
            };

            var card = new Border
            {
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(10),
                Background = (Brush)FindResource("PanelBgBrush"),
                BorderBrush = (Brush)FindResource("CardBorderBrush"),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = _isStickerLibEditMode ? "点击右上角红叉删除" : "单击放置到画布 / 长按进入删除模式",
                Child = new Image
                {
                    Source = thumbBmp,
                    Stretch = Stretch.Uniform
                }
            };
            wrapper.Children.Add(card);

            string path = item.FilePath;
            var holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
            bool holdFired = false;
            holdTimer.Tick += (_, _) =>
            {
                holdTimer.Stop();
                holdFired = true;
                if (!_isStickerLibEditMode)
                {
                    _isStickerLibEditMode = true;
                    RefreshStickerPopover();
                }
            };

            card.MouseLeftButtonDown += (_, _) =>
            {
                holdFired = false;
                if (!_isStickerLibEditMode)
                    holdTimer.Start();
            };
            card.MouseLeave += (_, _) => holdTimer.Stop();
            card.MouseLeftButtonUp += (_, _) =>
            {
                holdTimer.Stop();
                if (holdFired || _isStickerLibEditMode)
                    return;
                PlaceStickerOnCanvas(path);
                HidePopoverAnimated(StickerPopover);
                BtnStickersDock.IsChecked = false;
            };
            card.MouseRightButtonUp += (_, _) =>
            {
                if (ConfirmDeleteSticker("确定要删除这张贴纸吗？"))
                {
                    StickerLibraryService.DeleteSticker(path);
                    RefreshStickerPopover();
                    ShowToast("已删除贴纸");
                }
            };

            if (_isStickerLibEditMode)
            {
                var closeBadge = CreateRedCloseBadge(() =>
                {
                    if (ConfirmDeleteSticker("确定要从贴纸夹中永久删除这张贴纸吗？"))
                    {
                        StickerLibraryService.DeleteSticker(path);
                        RefreshStickerPopover();
                        ShowToast("已删除贴纸");
                    }
                });
                wrapper.Children.Add(closeBadge);
                StartJiggleAnimation(rot);
            }

            StickerThumbPanel.Children.Add(wrapper);
        }
    }

    private void BtnCreateStickerFolder_Click(object sender, RoutedEventArgs e)
    {
        string? created = StickerLibraryService.CreateFolder(NewStickerFolderBox.Text);
        if (string.IsNullOrWhiteSpace(created))
        {
            ShowToast("请输入有效的贴纸夹名称");
            return;
        }
        _activeStickerFolder = created;
        NewStickerFolderBox.Text = string.Empty;
        RefreshStickerPopover();
        ShowToast($"已创建贴纸夹「{created}」");
    }

    private void PlaceStickerOnCanvas(string filePath)
    {
        var bmp = StickerLibraryService.LoadBitmap(filePath);
        if (bmp == null) return;
        PlaceBitmapOnCanvas(bmp, useOriginalSize: true, withFrame: false);
        ShowToast("已按原大小放置贴纸（套索/鼠标模式下可拖动，右键删除）");
    }

    private void PlaceBitmapOnCanvas(BitmapSource bmp, bool useOriginalSize = true, bool withFrame = false, double offsetDelta = 0.0)
    {
        double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        double w = bmp.Width > 0 ? bmp.Width : bmp.PixelWidth;
        double h = bmp.Height > 0 ? bmp.Height : bmp.PixelHeight;
        if (!useOriginalSize)
        {
            double s = Math.Min(1.0, 260.0 / Math.Max(1.0, Math.Max(w, h)));
            w *= s;
            h *= s;
        }
        else
        {
            // 按原大小放置，仅在超出屏幕 92% 时等比收进可视区域
            double fit = Math.Min(1.0, Math.Min((screenW * 0.92) / Math.Max(1.0, w), (screenH * 0.88) / Math.Max(1.0, h)));
            w = Math.Max(32, w * fit);
            h = Math.Max(32, h * fit);
        }

        var rot = new RotateTransform(0);
        var hostGrid = new Grid
        {
            Width = w,
            Height = h,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = rot
        };

        var stickerBorder = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = withFrame ? new SolidColorBrush(Color.FromArgb(140, 56, 189, 248)) : null,
            BorderThickness = withFrame ? new Thickness(1.2) : new Thickness(0),
            CornerRadius = withFrame ? new CornerRadius(6) : new CornerRadius(0),
            Cursor = Cursors.SizeAll,
            ToolTip = "拖动移动 / 长按出现晃动红叉删除",
            Effect = withFrame
                ? new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 16, ShadowDepth = 4, Opacity = 0.30 }
                : null,
            Child = new Image
            {
                Source = bmp,
                Stretch = Stretch.Uniform
            }
        };
        hostGrid.Children.Add(stickerBorder);

        var closeBadge = CreateRedCloseBadge(() =>
        {
            if (ConfirmDeleteSticker("确定要删除画布上的这张贴纸吗？"))
            {
                StickerOverlayCanvas.Children.Remove(hostGrid);
                ShowToast("已删除贴纸");
            }
        });
        closeBadge.Visibility = Visibility.Collapsed;
        hostGrid.Children.Add(closeBadge);

        var holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        bool isJiggling = false;
        holdTimer.Tick += (_, _) =>
        {
            holdTimer.Stop();
            isJiggling = true;
            _draggingSticker = null;
            stickerBorder.ReleaseMouseCapture();
            closeBadge.Visibility = Visibility.Visible;
            StartJiggleAnimation(rot);
        };

        stickerBorder.MouseLeftButtonDown += (s, args) =>
        {
            if (isJiggling)
            {
                isJiggling = false;
                closeBadge.Visibility = Visibility.Collapsed;
                StopJiggleAnimation(rot);
            }
            _draggingSticker = hostGrid;
            _stickerDragStart = args.GetPosition(StickerOverlayCanvas);
            _stickerStartLeft = Canvas.GetLeft(hostGrid);
            _stickerStartTop = Canvas.GetTop(hostGrid);
            holdTimer.Start();
            stickerBorder.CaptureMouse();
            args.Handled = true;
        };
        stickerBorder.MouseMove += (s, args) =>
        {
            if (_draggingSticker == hostGrid && args.LeftButton == MouseButtonState.Pressed)
            {
                Point cur = args.GetPosition(StickerOverlayCanvas);
                double dx = cur.X - _stickerDragStart.X;
                double dy = cur.Y - _stickerDragStart.Y;
                if (dx * dx + dy * dy > 36.0)
                    holdTimer.Stop();
                Canvas.SetLeft(hostGrid, _stickerStartLeft + dx);
                Canvas.SetTop(hostGrid, _stickerStartTop + dy);
                args.Handled = true;
            }
        };
        stickerBorder.MouseLeftButtonUp += (s, args) =>
        {
            holdTimer.Stop();
            if (_draggingSticker == hostGrid)
            {
                _draggingSticker = null;
                stickerBorder.ReleaseMouseCapture();
                args.Handled = true;
            }
        };
        stickerBorder.MouseRightButtonUp += (s, args) =>
        {
            holdTimer.Stop();
            if (ConfirmDeleteSticker("确定要删除画布上的这张贴纸吗？"))
                StickerOverlayCanvas.Children.Remove(hostGrid);
            args.Handled = true;
        };

        double left = (screenW - w) * 0.5 - StickerPanTransform.X + offsetDelta;
        double top = (screenH - h) * 0.45 - StickerPanTransform.Y + offsetDelta;
        Canvas.SetLeft(hostGrid, left);
        Canvas.SetTop(hostGrid, top);
        StickerOverlayCanvas.Children.Add(hostGrid);
    }

    private void BtnClearCanvasStickers_Click(object sender, RoutedEventArgs e)
    {
        StickerOverlayCanvas.Children.Clear();
        ShowToast("已清空画布上的贴纸");
    }

    private void BtnOpenFlashcards_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_flashcardWindow != null && _flashcardWindow.IsLoaded)
        {
            _flashcardWindow.Activate();
            return;
        }
        _flashcardWindow = new FlashcardWindow { Owner = this };
        _flashcardWindow.Closed += (_, _) => _flashcardWindow = null;
        _flashcardWindow.Show();
    }

    private void BtnOpenCountdown_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_countdownWindow != null && _countdownWindow.IsLoaded)
        {
            _countdownWindow.Activate();
            return;
        }
        _countdownWindow = new CountdownWindow { Owner = this };
        _countdownWindow.Closed += (_, _) => _countdownWindow = null;
        _countdownWindow.Show();
    }

    private void BtnOpenRandomPicker_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_randomPickerWindow != null && _randomPickerWindow.IsLoaded)
        {
            _randomPickerWindow.Activate();
            return;
        }
        _randomPickerWindow = new RandomPickerWindow { Owner = this };
        _randomPickerWindow.Closed += (_, _) => _randomPickerWindow = null;
        _randomPickerWindow.Show();
    }

    private void BtnToggleSpotlight_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        bool show = SpotlightLayer.Visibility != Visibility.Visible;
        SpotlightLayer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            _spotlightCenter = new Point(w * 0.5, h * 0.48);
            UpdateSpotlightMask();
        }
    }

    private void BtnCloseSpotlight_Click(object sender, RoutedEventArgs e)
    {
        SpotlightLayer.Visibility = Visibility.Collapsed;
    }

    private void Spotlight_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isSpotlightDragging = true;
        _spotlightCenter = e.GetPosition(SpotlightLayer);
        UpdateSpotlightMask();
        SpotlightLayer.CaptureMouse();
    }

    private void Spotlight_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isSpotlightDragging) return;
        _spotlightCenter = e.GetPosition(SpotlightLayer);
        UpdateSpotlightMask();
    }

    private void Spotlight_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSpotlightDragging) return;
        _isSpotlightDragging = false;
        SpotlightLayer.ReleaseMouseCapture();
    }

    private void Spotlight_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _spotlightRadius = Math.Clamp(_spotlightRadius + (e.Delta > 0 ? 18 : -18), 70, 440);
        UpdateSpotlightMask();
    }

    private void UpdateSpotlightMask()
    {
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        var full = new RectangleGeometry(new Rect(0, 0, w, h));
        var hole = new EllipseGeometry(_spotlightCenter, _spotlightRadius, _spotlightRadius);
        var combined = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
        combined.Freeze();
        SpotlightMaskPath.Data = combined;
    }

    private void BtnOpenFunctionPlot_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new FunctionPlotWindow(InkCanvas.PenColor, InkCanvas.PenThickness)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true)
        {
            double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            double plotW = Math.Min(w * 0.68, 980);
            double plotH = Math.Min(h * 0.72, 760);
            Rect plotRect = new((w - plotW) * 0.5, (h - plotH) * 0.46, plotW, plotH);

            var strokes = dlg.BuildCanvasStrokes(plotRect);
            InkCanvas.AddCommittedStrokes(strokes);
            ShowToast($"已绘制函数 y = {dlg.Expression}");
        }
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
        CloseAllPopovers();
        ApplyToolMode(ToolMode.Eraser);
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        InkCanvas.ClearCurrentPage();
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => InkCanvas.Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => InkCanvas.Redo();

    private void BtnWhiteboardMode_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        SetWhiteboardMode(!_isWhiteboardMode);
    }

    private void BtnBackgroundPanel_Click(object sender, RoutedEventArgs e)
    {
        bool show = BgPopover.Visibility != Visibility.Visible;
        CloseAllPopovers();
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

    private void SyncPenPopoverFromSettings()
    {
        if (!_isUiReady) return;
        _isUiReady = false;
        var b = _settings.Brush;
        PopTipSlider.Value = Math.Clamp(b.EndTaperStrength, 0, 0.97);
        PopPressureSlider.Value = Math.Clamp(b.VelocitySensitivity, 0.4, 2.4);
        PopStabilitySlider.Value = Math.Clamp(b.DebouncePasses, 0, 6);
        PopChkHoldShape.IsChecked = _settings.ShapeRecognition.Enabled;
        PopChkScribbleErase.IsChecked = _settings.EnableScribbleErase;
        PopScribbleSlider.Value = Math.Clamp(_settings.ScribbleEraseReversals, 2, 10);
        PopScribbleValueText.Text = $"{Math.Clamp(_settings.ScribbleEraseReversals, 2, 10)} 次";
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
        PopStabilityValueText.Text = $"{Math.Round((b.DebouncePasses / 6.0) * 100)}%";
        RefreshPenPopoverPreview();
    }

    private void RefreshPenPopoverPreview()
    {
        PenPopoverPreviewPath.Data = SeewoStrokeAlgorithm.BuildCurvePreviewGeometry(
            _settings.Brush, 340, 72, Math.Clamp(InkCanvas.PenThickness * 1.1, 0.5, 13.0));

        Color c = InkCanvas.PenColor;
        byte alpha = InkCanvas.PenStyle switch
        {
            PenStyle.Highlighter => (byte)Math.Clamp(_settings.HighlighterOpacity * 255, 60, 225),
            PenStyle.Tape => 245,
            _ => 255
        };
        var fill = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        fill.Freeze();
        PenPopoverPreviewPath.Fill = fill;
    }

    private void PopScribbleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        int count = (int)Math.Round(e.NewValue);
        _settings.ScribbleEraseReversals = Math.Clamp(count, 2, 10);
        PopScribbleValueText.Text = $"{_settings.ScribbleEraseReversals} 次";
        SettingsPersistence.Save(_settings);
    }

    private void PopPenParamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady) return;
        _settings.Brush.EndTaperStrength = PopTipSlider.Value;
        _settings.Brush.VelocitySensitivity = PopPressureSlider.Value;
        _settings.Brush.DebouncePasses = (int)Math.Round(PopStabilitySlider.Value);
        PopTipValueText.Text = $"{Math.Round(_settings.Brush.EndTaperStrength * 100)}%";
        PopPressureValueText.Text = $"{Math.Round(((_settings.Brush.VelocitySensitivity - 0.4) / 2.0) * 100)}%";
        PopStabilityValueText.Text = $"{Math.Round((_settings.Brush.DebouncePasses / 6.0) * 100)}%";
        RefreshPenPopoverPreview();
        SettingsPersistence.Save(_settings);
    }

    private void PopPenToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isUiReady) return;
        _settings.ShapeRecognition.Enabled = PopChkHoldShape.IsChecked == true;
        _settings.EnableScribbleErase = PopChkScribbleErase.IsChecked == true;
        SettingsPersistence.Save(_settings);
    }

    private void ColorSwatch_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button btn)
        {
            _longPressSwatch = btn;
            _colorLongPressFired = false;
            _colorLongPressTimer.Stop();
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
            InkCanvas.PenColor = chosen;
            PenColorDot.Fill = new SolidColorBrush(chosen);
            RefreshPenPopoverPreview();
            ShowToast($"已自定义颜色 {newHex}");
        }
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
            InkCanvas.PenColor = color;
            _settings.Laser.Color = color;
            _settings.LastPenColorHex = hex;
            SettingsPersistence.Save(_settings);
            PenColorDot.Fill = new SolidColorBrush(color);
            RefreshPenPopoverPreview();
        }
    }

    private void BtnOpenColorPalette_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ColorPickerWindow(InkCanvas.PenColor) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            Color chosen = picker.SelectedColor;
            string hex = $"#FF{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}";
            InkCanvas.PenColor = chosen;
            _settings.Laser.Color = chosen;
            _settings.LastPenColorHex = hex;
            SettingsPersistence.Save(_settings);
            PenColorDot.Fill = new SolidColorBrush(chosen);
            RefreshPenPopoverPreview();
            ShowToast($"已选用颜色 #{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}");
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
        _settings.LastPenThickness = e.NewValue;
        _settings.Laser.Size = e.NewValue;
        ThicknessValueText.Text = $"{e.NewValue:0.0}px";
        RefreshPenPopoverPreview();
        SettingsPersistence.Save(_settings);
    }

    #endregion

    #region Background & Video Engine

    private void BgPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex)
            return;

        ApplyWhiteboardColor((Color)ColorConverter.ConvertFromString(hex));
    }

    private void BtnCustomBoardColor_Click(object sender, RoutedEventArgs e)
    {
        Color current = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);
        var picker = new ColorPickerWindow(current) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            ApplyWhiteboardColor(picker.SelectedColor);
        }
    }

    private void ApplyWhiteboardColor(Color c)
    {
        SetWhiteboardMode(true);
        SolidBgBorder.Background = new SolidColorBrush(c);
        _settings.LastBoardColorHex = $"#FF{c.R:X2}{c.G:X2}{c.B:X2}";
        SettingsPersistence.Save(_settings);

        // 根据底色明度自动避免笔色与底色融为一体
        double luma = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
        if (luma > 180 && InkCanvas.PenColor == Colors.White)
        {
            InkCanvas.PenColor = Color.FromRgb(17, 24, 39);
            PenColorDot.Fill = new SolidColorBrush(InkCanvas.PenColor);
        }
        else if (luma < 90 && InkCanvas.PenColor == Color.FromRgb(17, 24, 39))
        {
            InkCanvas.PenColor = Colors.White;
            PenColorDot.Fill = Brushes.White;
        }
    }

    private void BtnResetPan_Click(object sender, RoutedEventArgs e) => InkCanvas.ResetPanOffset();

    private void BtnGridToggle_Click(object sender, RoutedEventArgs e)
    {
        _isGridVisible = BtnGridToggle.IsChecked == true;
        _settings.WhiteboardGridStyle = _isGridVisible
            ? (_settings.WhiteboardGridStyle == WhiteboardGridStyle.None ? WhiteboardGridStyle.Grid : _settings.WhiteboardGridStyle)
            : WhiteboardGridStyle.None;
        SettingsPersistence.Save(_settings);
        GridOverlay.Visibility = _isGridVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_isGridVisible)
        {
            SetWhiteboardMode(true);
            RedrawTeachingGrid();
        }
    }

    private void RedrawTeachingGrid()
    {
        GridOverlay.Children.Clear();
        if (_settings.WhiteboardGridStyle == WhiteboardGridStyle.None)
            return;

        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double step = Math.Clamp(_settings.WhiteboardGridSpacing, 24.0, 96.0);
        byte alpha = (byte)Math.Clamp(_settings.WhiteboardGridOpacity * 255, 18, 175);

        Color bg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);
        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        Color ink = luma > 155 ? Color.FromArgb(alpha, 30, 41, 59) : Color.FromArgb(alpha, 255, 255, 255);
        var lineBrush = new SolidColorBrush(ink);
        lineBrush.Freeze();

        switch (_settings.WhiteboardGridStyle)
        {
            case WhiteboardGridStyle.Grid:
                for (double x = step; x < w; x += step)
                    GridOverlay.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = h, Stroke = lineBrush, StrokeThickness = 1 });
                for (double y = step; y < h; y += step)
                    GridOverlay.Children.Add(new Line { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = lineBrush, StrokeThickness = 1 });
                break;

            case WhiteboardGridStyle.Ruled:
                for (double y = step; y < h; y += step)
                    GridOverlay.Children.Add(new Line { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = lineBrush, StrokeThickness = 1 });
                break;

            case WhiteboardGridStyle.Dot:
                var dotGeo = new StreamGeometry();
                using (var ctx = dotGeo.Open())
                {
                    for (double x = step; x < w; x += step)
                    {
                        for (double y = step; y < h; y += step)
                        {
                            ctx.BeginFigure(new Point(x - 1.4, y), true, true);
                            ctx.ArcTo(new Point(x + 1.4, y), new Size(1.4, 1.4), 0, false, SweepDirection.Clockwise, false, false);
                            ctx.ArcTo(new Point(x - 1.4, y), new Size(1.4, 1.4), 0, false, SweepDirection.Clockwise, false, false);
                        }
                    }
                }
                dotGeo.Freeze();
                GridOverlay.Children.Add(new System.Windows.Shapes.Path { Data = dotGeo, Fill = lineBrush });
                break;

            case WhiteboardGridStyle.Cross:
                double cx = w * 0.5;
                double cy = h * 0.5;
                var axisBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Min(230, alpha + 70), ink.R, ink.G, ink.B));
                axisBrush.Freeze();
                for (double x = step; x < w; x += step)
                    GridOverlay.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = h, Stroke = lineBrush, StrokeThickness = 0.8 });
                for (double y = step; y < h; y += step)
                    GridOverlay.Children.Add(new Line { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = lineBrush, StrokeThickness = 0.8 });
                GridOverlay.Children.Add(new Line { X1 = 0, Y1 = cy, X2 = w, Y2 = cy, Stroke = axisBrush, StrokeThickness = 1.8 });
                GridOverlay.Children.Add(new Line { X1 = cx, Y1 = 0, X2 = cx, Y2 = h, Stroke = axisBrush, StrokeThickness = 1.8 });
                break;
        }
    }

    private void BtnLoadVideo_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new OpenFileDialog
        {
            Title = "选择教学白板视频背景",
            Filter = "视频文件 (*.mp4;*.wmv;*.mov;*.avi;*.mkv;*.m4v)|*.mp4;*.wmv;*.mov;*.avi;*.mkv;*.m4v|所有文件 (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
            LoadVideoBackground(dlg.FileName);
    }

    private void LoadVideoBackground(string filePath)
    {
        try
        {
            BgImage.Visibility = Visibility.Collapsed;
            BgImage.Source = null;

            BgVideo.Stop();
            BgVideo.Source = new Uri(filePath, UriKind.Absolute);
            BgVideo.Visibility = Visibility.Visible;
            BgVideo.SpeedRatio = _videoSpeeds[_videoSpeedIndex];
            BgVideo.Play();

            _hasVideoBackground = true;
            _isVideoPlaying = true;
            BtnVideoPlayPause.Content = "⏸ 暂停";
            VideoDimmer.Visibility = Visibility.Visible;
            VideoDimmer.Background = new SolidColorBrush(Color.FromArgb((byte)(VideoDimSlider.Value * 255), 0, 0, 0));

            SetWhiteboardMode(true);
            VideoControlBar.Visibility = Visibility.Visible;
            _videoProgressTimer.Start();
            UpdateStatusBadge();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法加载视频背景：{ex.Message}", "视频加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnLoadImage_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new OpenFileDialog
        {
            Title = "选择教学白板图片背景",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件 (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
            LoadImageBackground(dlg.FileName);
    }

    private void LoadImageBackground(string filePath)
    {
        try
        {
            StopAndClearVideo();
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();

            BgImage.Source = bitmap;
            BgImage.Visibility = Visibility.Visible;
            SetWhiteboardMode(true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法加载图片背景：{ex.Message}", "图片加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnToggleCamera_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_hasCameraActive)
        {
            await StopCameraAsync();
            return;
        }

        await StartCameraAsync(_cameraDeviceIndex);
        BtnVisualizerDock.IsChecked = _hasCameraActive;
    }

    private async void BtnOpenPhoneCast_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_hasCameraActive)
            await StopCameraAsync();
        StopAndClearVideo();

        try
        {
            if (!_phoneCastServer.IsRunning)
            {
                _phoneCastServer.Start();
            }

            _hasPhoneCastActive = true;
            InkCanvas.IsPanAllowed = true;
            BtnPhoneCastDock.IsChecked = true;
            if (_phoneCastWindow == null || !_phoneCastWindow.IsLoaded)
            {
                _phoneCastWindow = new PhoneCastWindow(_phoneCastServer) { Owner = this };
                _phoneCastWindow.StopServiceRequested += (_, _) => StopPhoneCast();
                _phoneCastWindow.Closed += (_, _) => _phoneCastWindow = null;
                _phoneCastWindow.Show();
            }
            else
            {
                _phoneCastWindow.Show();
                _phoneCastWindow.Activate();
            }
        }
        catch (Exception ex)
        {
            _hasPhoneCastActive = false;
            BtnPhoneCastDock.IsChecked = false;
            MessageBox.Show(this, $"无法启动手机扫码服务：{ex.Message}", "手机无线传屏", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowCurrentPhonePhoto()
    {
        if (_phonePhotos.Count == 0)
        {
            MultiPhotoGrid.Visibility = Visibility.Collapsed;
            MultiPhotoGrid.Children.Clear();
            CameraFeedImage.Visibility = Visibility.Collapsed;
            PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
            return;
        }

        _phonePhotoIndex = Math.Clamp(_phonePhotoIndex, 0, _phonePhotos.Count - 1);
        CameraNameText.Text = _isMultiPhotoGridMode && _phonePhotos.Count > 1
            ? $"📱 同屏对比 ({_phonePhotos.Count}张)"
            : "📱 手机相册";
        PhonePhotoNavPanel.Visibility = Visibility.Visible;
        PhonePhotoIndexText.Text = $"图 {_phonePhotoIndex + 1}/{_phonePhotos.Count}";
        BtnMultiPhotoToggle.IsChecked = _isMultiPhotoGridMode;
        BtnMultiPhotoToggle.Content = _isMultiPhotoGridMode ? "⛶ 单图" : "⊞ 同屏";

        if (_isMultiPhotoGridMode && _phonePhotos.Count > 1)
        {
            CameraFeedImage.Visibility = Visibility.Collapsed;
            RebuildMultiPhotoGrid();
            MultiPhotoGrid.Visibility = Visibility.Visible;
            FadeInElement(MultiPhotoGrid, 180);
        }
        else
        {
            MultiPhotoGrid.Visibility = Visibility.Collapsed;
            CameraFeedImage.Source = _phonePhotos[_phonePhotoIndex];
            CameraFeedImage.Visibility = Visibility.Visible;
        }
    }

    private void RebuildMultiPhotoGrid()
    {
        MultiPhotoGrid.Children.Clear();
        int count = _phonePhotos.Count;
        if (count == 0) return;

        int cols = count switch
        {
            1 => 1,
            2 => 2,
            <= 4 => 2,
            <= 9 => 3,
            _ => 4
        };
        int rows = (int)Math.Ceiling(count / (double)cols);
        MultiPhotoGrid.Columns = cols;
        MultiPhotoGrid.Rows = rows;

        Stretch stretch = _settings.MediaFitMode == MediaFitMode.UniformToFill
            ? Stretch.UniformToFill
            : Stretch.Uniform;

        for (int i = 0; i < count; i++)
        {
            var img = new Image
            {
                Source = _phonePhotos[i],
                Stretch = stretch,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                LayoutTransform = new RotateTransform(_cameraRotation)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(180, 15, 23, 42)),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(7, 2, 7, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"图 {i + 1}",
                    Foreground = Brushes.White,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                }
            };

            var cellGrid = new Grid { ClipToBounds = true };
            cellGrid.Children.Add(img);
            cellGrid.Children.Add(badge);

            var card = new Border
            {
                Margin = new Thickness(6),
                CornerRadius = new CornerRadius(12),
                Background = TryFindResource("CardBgBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(140, 15, 23, 42)),
                BorderBrush = TryFindResource("CardBorderBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Child = cellGrid
            };
            MultiPhotoGrid.Children.Add(card);
        }
    }

    private void BtnMultiPhotoToggle_Click(object sender, RoutedEventArgs e)
    {
        _isMultiPhotoGridMode = BtnMultiPhotoToggle.IsChecked == true;
        if (_isMultiPhotoGridMode && _phonePhotos.Count < 2)
        {
            ShowToast("上传 2 张及以上照片即可同屏并排对比");
        }
        ShowCurrentPhonePhoto();
    }

    private void BtnClearPhonePhotos_Click(object sender, RoutedEventArgs e)
    {
        _phonePhotoOriginals.Clear();
        _phonePhotos.Clear();
        _phonePhotoIndex = -1;
        _isMultiPhotoGridMode = false;
        MultiPhotoGrid.Children.Clear();
        MultiPhotoGrid.Visibility = Visibility.Collapsed;
        CameraFeedImage.Source = null;
        CameraFeedImage.Visibility = Visibility.Collapsed;
        PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
        ShowToast("已清空手机照片列表");
    }

    private void BtnPrevPhonePhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_phonePhotoIndex > 0)
        {
            _isMultiPhotoGridMode = false;
            _phonePhotoIndex--;
            ShowCurrentPhonePhoto();
        }
    }

    private void BtnNextPhonePhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_phonePhotoIndex < _phonePhotos.Count - 1)
        {
            _isMultiPhotoGridMode = false;
            _phonePhotoIndex++;
            ShowCurrentPhonePhoto();
        }
    }

    private void StopPhoneCast()
    {
        _hasPhoneCastActive = false;
        InkCanvas.IsPanAllowed = _hasCameraActive;
        CameraPanTransform.X = 0;
        CameraPanTransform.Y = 0;
        MultiPhotoPanTransform.X = 0;
        MultiPhotoPanTransform.Y = 0;
        _phoneCastFirstFrameReceived = false;
        _isMultiPhotoGridMode = false;
        _isScanEnhanced = false;
        BtnScanEnhance.IsChecked = false;
        _lastRawLiveFrame = null;
        _phonePhotoOriginals.Clear();
        _phonePhotos.Clear();
        _phonePhotoIndex = -1;
        MultiPhotoGrid.Children.Clear();
        MultiPhotoGrid.Visibility = Visibility.Collapsed;
        PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
        BtnPhoneCastDock.IsChecked = false;
        _phoneCastServer.Stop();
        if (!_hasCameraActive)
        {
            CameraFeedImage.Visibility = Visibility.Collapsed;
            CameraFeedImage.Source = null;
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
            CameraControlBar.Visibility = Visibility.Collapsed;
        }
        BtnPhoneQrReopen.Visibility = Visibility.Collapsed;
        BtnCameraSwitch.Visibility = Visibility.Visible;
        UpdateStatusBadge();
    }

    private async Task StartCameraAsync(int deviceIndex)
    {
        try
        {
            if (_hasPhoneCastActive)
                StopPhoneCast();
            StopAndClearVideo();
            BgImage.Source = null;
            BgImage.Visibility = Visibility.Collapsed;

            bool ok = await _cameraService.StartAsync(deviceIndex);
            if (!ok)
            {
                MessageBox.Show(this, "未检测到可用的摄像头或实物展台设备，请检查连接与系统摄像头权限。", "实物展台", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _hasCameraActive = true;
            InkCanvas.IsPanAllowed = true;
            _cameraZoom = 1.0;
            BtnVisualizerDock.IsChecked = true;
            ApplyMediaFitMode();
            CameraFeedImage.Visibility = Visibility.Visible;
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
            CameraControlBar.Visibility = Visibility.Visible;
            BtnCameraSwitch.Visibility = Visibility.Visible;
            BtnPhoneQrReopen.Visibility = Visibility.Collapsed;
            CameraNameText.Text = $"📹 {_cameraService.ActiveCameraName}";
            BtnCameraFreeze.IsChecked = false;
            ApplyCameraTransform();
            SetWhiteboardMode(true);
            ShowToast($"实物展台已开启：{_cameraService.ActiveCameraName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法启动摄像头：{ex.Message}", "实物展台错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task StopCameraAsync()
    {
        _hasCameraActive = false;
        InkCanvas.IsPanAllowed = _hasPhoneCastActive;
        CameraPanTransform.X = 0;
        CameraPanTransform.Y = 0;
        BtnVisualizerDock.IsChecked = false;
        await _cameraService.StopAsync();
        CameraFeedImage.Visibility = Visibility.Collapsed;
        CameraFeedImage.Source = null;
        MediaBackdropBorder.Visibility = Visibility.Collapsed;
        CameraControlBar.Visibility = Visibility.Collapsed;
        UpdateStatusBadge();
    }

    private async void BtnCameraSwitch_Click(object sender, RoutedEventArgs e)
    {
        var cams = _cameraService.GetAvailableCameras();
        if (cams.Count <= 1)
        {
            ShowToast("当前仅检测到 1 个摄像头设备");
            return;
        }
        _cameraDeviceIndex = (_cameraDeviceIndex + 1) % cams.Count;
        await StartCameraAsync(_cameraDeviceIndex);
    }

    private void BtnCameraFitMode_Click(object sender, RoutedEventArgs e)
    {
        _settings.MediaFitMode = _settings.MediaFitMode == MediaFitMode.Uniform
            ? MediaFitMode.UniformToFill
            : MediaFitMode.Uniform;
        _cameraZoom = 1.0;
        ApplyMediaFitMode();
        ApplyCameraTransform();
        SettingsPersistence.Save(_settings);
        ShowToast(_settings.MediaFitMode == MediaFitMode.Uniform ? "画面已设为自适应完整显示" : "画面已设为铺满全屏");
    }

    private void BtnCameraZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _cameraZoom = 1.0;
        InkCanvas.ResetPanOffset();
        CameraPanTransform.X = 0;
        CameraPanTransform.Y = 0;
        MultiPhotoPanTransform.X = 0;
        MultiPhotoPanTransform.Y = 0;
        ApplyCameraTransform();
        ShowToast("已重置为自适应 1.0x");
    }

    private void BtnCameraRotate_Click(object sender, RoutedEventArgs e)
    {
        _cameraRotation = (_cameraRotation + 90) % 360;
        ApplyCameraTransform();
    }

    private void BtnExportPhoneCastPdf_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var sources = new List<BitmapSource>();
        if (_phonePhotos.Count > 0)
        {
            sources.AddRange(_phonePhotos);
        }
        else if (CameraFeedImage.Source is BitmapSource liveBmp)
        {
            sources.Add(liveBmp);
        }

        if (sources.Count == 0)
        {
            ShowToast("当前没有可导出的手机传屏/展台画面");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "导出手机同传 / 展台为 PDF",
            Filter = "PDF 文档 (*.pdf)|*.pdf",
            FileName = $"手机同传_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            double cw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double ch = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            Color bg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Colors.White;
            var specs = new List<PdfExportService.ExportPageSpec>();

            for (int i = 0; i < sources.Count; i++)
            {
                var bmp = sources[i];
                bool landscape = bmp.PixelWidth > bmp.PixelHeight;
                double ptW = landscape ? 841.89 : 595.28;
                double ptH = landscape ? 595.28 : 841.89;

                // 仅当前显示的画面叠加当前画布笔迹
                bool attachInk = sources.Count == 1 || i == _phonePhotoIndex;
                IReadOnlyList<InkStrokeData> strokes = attachInk ? InkCanvas.CurrentPage.Strokes : Array.Empty<InkStrokeData>();

                double fitScale = Math.Min(cw / Math.Max(1, bmp.PixelWidth), ch / Math.Max(1, bmp.PixelHeight)) * _cameraZoom;
                double dispW = bmp.PixelWidth * fitScale;
                double dispH = bmp.PixelHeight * fitScale;
                var mapRect = new Rect((cw - dispW) * 0.5, (ch - dispH) * 0.5, dispW, dispH);

                var composited = PdfExportService.CompositePageWithInk(bmp, bg, strokes, cw, ch, mapRect);
                specs.Add(new PdfExportService.ExportPageSpec { PageBitmap = composited, PdfWidthPt = ptW, PdfHeightPt = ptH });
            }

            PdfExportService.ExportToPdfFile(dlg.FileName, specs);
            ShowToast($"已高清导出 PDF：{System.IO.Path.GetFileName(dlg.FileName)}（共 {specs.Count} 页）");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出 PDF 失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnCameraMirror_Click(object sender, RoutedEventArgs e)
    {
        _cameraMirrored = BtnCameraMirror.IsChecked == true;
        ApplyCameraTransform();
    }

    private void BtnCameraFreeze_Click(object sender, RoutedEventArgs e)
    {
        ApplyFreezeState(BtnCameraFreeze.IsChecked == true, fromPhone: false);
    }

    private void ApplyFreezeState(bool frozen, bool fromPhone)
    {
        BtnCameraFreeze.IsChecked = frozen;
        _cameraService.IsFrozen = frozen;
        _phoneCastServer.IsFrozen = frozen;
        BtnCameraFreeze.Content = frozen ? "▶ 恢复" : "❄ 定格";

        if (frozen && _isScanEnhanced && _lastRawLiveFrame != null && _phonePhotoOriginals.Count == 0)
        {
            CameraFeedImage.Source = DocumentScanEnhancer.Enhance(_lastRawLiveFrame);
        }
        else if (!frozen && _lastRawLiveFrame != null && _phonePhotoOriginals.Count == 0)
        {
            CameraFeedImage.Source = _lastRawLiveFrame;
        }

        if (fromPhone)
            ShowToast(frozen ? "手机端已定格画面" : "手机端已恢复实时传输");
    }

    private void BtnScanEnhance_Click(object sender, RoutedEventArgs e)
    {
        ApplyScanEnhanceState(BtnScanEnhance.IsChecked == true);
    }

    private void ApplyScanEnhanceState(bool enhanced)
    {
        _isScanEnhanced = enhanced;
        BtnScanEnhance.IsChecked = enhanced;

        if (_phonePhotoOriginals.Count > 0)
        {
            _phonePhotos.Clear();
            foreach (var raw in _phonePhotoOriginals)
                _phonePhotos.Add(enhanced ? DocumentScanEnhancer.Enhance(raw) : raw);
            ShowCurrentPhonePhoto();
            ShowToast(enhanced ? "已开启文档扫描增强（纸底漂白 + 字迹锐化）" : "已恢复照片原图");
            return;
        }

        if (_lastRawLiveFrame != null)
        {
            if (enhanced && BtnCameraFreeze.IsChecked != true)
            {
                ApplyFreezeState(true, fromPhone: false);
            }
            CameraFeedImage.Source = enhanced
                ? DocumentScanEnhancer.Enhance(_lastRawLiveFrame)
                : _lastRawLiveFrame;
            ShowToast(enhanced ? "已定格并应用文档扫描增强" : "已恢复原画");
        }
    }

    private void BtnCameraZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _cameraZoom = Math.Min(5.0, Math.Round(_cameraZoom + 0.25, 2));
        ApplyCameraTransform();
    }

    private void BtnCameraZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _cameraZoom = Math.Max(0.5, Math.Round(_cameraZoom - 0.25, 2));
        ApplyCameraTransform();
    }

    private void ApplyCameraTransform()
    {
        CameraRotateTransform.Angle = _cameraRotation;
        CameraScaleTransform.ScaleX = _cameraMirrored ? -_cameraZoom : _cameraZoom;
        CameraScaleTransform.ScaleY = _cameraZoom;
        MultiPhotoScaleTransform.ScaleX = _cameraZoom;
        MultiPhotoScaleTransform.ScaleY = _cameraZoom;
        if (_isMultiPhotoGridMode && _phonePhotos.Count > 1)
            RebuildMultiPhotoGrid();
        BtnCameraZoomReset.Content = $"{_cameraZoom:0.0}x";
    }

    private async void BtnCloseCamera_Click(object sender, RoutedEventArgs e)
    {
        if (_hasPhoneCastActive)
            StopPhoneCast();
        if (_hasCameraActive)
            await StopCameraAsync();
    }

    private async void BtnClearMediaBg_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        StopAndClearVideo();
        ClosePdfDocument();
        if (_hasPhoneCastActive)
            StopPhoneCast();
        if (_hasCameraActive)
            await StopCameraAsync();
        BgImage.Source = null;
        BgImage.Visibility = Visibility.Collapsed;
        UpdateStatusBadge();
    }

    #region PDF Document Reader & Scroll Annotation

    private async void BtnLoadPdf_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new OpenFileDialog
        {
            Title = "选择 PDF 讲义 / 试卷",
            Filter = "PDF 文档 (*.pdf)|*.pdf|所有文件 (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
            await LoadPdfAsync(dlg.FileName);
    }

    private async Task LoadPdfAsync(string filePath)
    {
        try
        {
            if (_hasPhoneCastActive) StopPhoneCast();
            if (_hasCameraActive) await StopCameraAsync();
            StopAndClearVideo();
            BgImage.Source = null;
            BgImage.Visibility = Visibility.Collapsed;

            ShowToast("正在加载 PDF 讲义...");
            _pdfService ??= new PdfDocumentService();
            bool ok = await _pdfService.LoadAsync(filePath);
            if (!ok)
            {
                MessageBox.Show(this, "该 PDF 文件没有可显示的页面。", "PDF 加载提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _hasPdfLoaded = true;
            _isPdfScrollMode = _settings.PdfDefaultScrollMode;
            _pdfCurrentPageIndex = 0;
            _pdfZoom = 1.0;
            _pdfPageBitmaps.Clear();
            _pdfSingleInkPages.Clear();
            _pdfScrollInkPage.Strokes.Clear();
            _pdfScrollInkPage.PanOffset = new Vector(0, 0);

            // 先快速渲染前 3 页，实现秒开体验
            int total = _pdfService.PageCount;
            int preload = Math.Min(total, 3);
            for (int i = 0; i < preload; i++)
            {
                var bmp = await _pdfService.RenderPageAsync(i, 1600);
                if (bmp != null) _pdfPageBitmaps.Add(bmp);
            }

            PdfFileNameText.Text = $"📄 {_pdfService.FileName}";
            BtnPdfScrollMode.IsChecked = _isPdfScrollMode;
            BtnPdfScrollMode.Content = _isPdfScrollMode ? "📜 连续滚动" : "📄 单页翻页";
            BtnPdfZoomReset.Content = "100%";
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;

            SetWhiteboardMode(true);
            ApplyPdfViewMode();
            ShowToast($"已打开 PDF（共 {total} 页，{(_isPdfScrollMode ? "连续滚动模式，滚轮/双指即可上下翻阅" : "单页翻页模式")}）");

            // 后台渐进渲染剩余页面（最多预渲染 40 页，防止超大文档占满内存）
            int maxRender = Math.Min(total, 40);
            string loadedPath = filePath;
            for (int i = preload; i < maxRender; i++)
            {
                if (!_hasPdfLoaded || _pdfService.FilePath != loadedPath)
                    break;
                var bmp = await _pdfService.RenderPageAsync(i, 1500);
                if (bmp != null && _hasPdfLoaded && _pdfService.FilePath == loadedPath)
                {
                    _pdfPageBitmaps.Add(bmp);
                    if (_isPdfScrollMode)
                        AppendPdfScrollPageCard(bmp, _pdfPageBitmaps.Count);
                    UpdatePdfIndicator();
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开 PDF 文件：{ex.Message}", "PDF 加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            ClosePdfDocument();
        }
    }

    private WhiteboardPage GetOrCreatePdfSinglePage(int index)
    {
        if (!_pdfSingleInkPages.TryGetValue(index, out var page))
        {
            page = new WhiteboardPage();
            _pdfSingleInkPages[index] = page;
        }
        return page;
    }

    private void ApplyPdfViewMode()
    {
        if (!_hasPdfLoaded || _pdfPageBitmaps.Count == 0)
            return;

        PdfControlBar.Visibility = _isWhiteboardMode ? Visibility.Visible : Visibility.Collapsed;
        BtnPdfScrollMode.IsChecked = _isPdfScrollMode;
        BtnPdfScrollMode.Content = _isPdfScrollMode ? "📜 连续滚动" : "📄 单页翻页";

        if (_isPdfScrollMode)
        {
            InkCanvas.IsScrollDocumentActive = true;
            PdfSinglePageImage.Visibility = Visibility.Collapsed;
            PdfScrollContainer.Visibility = Visibility.Visible;
            RebuildPdfScrollCards();
            InkCanvas.SetPage(_pdfScrollInkPage);
            PdfScrollTransform.X = _pdfScrollInkPage.PanOffset.X;
            PdfScrollTransform.Y = _pdfScrollInkPage.PanOffset.Y;
        }
        else
        {
            InkCanvas.IsScrollDocumentActive = false;
            PdfScrollContainer.Visibility = Visibility.Collapsed;
            _pdfCurrentPageIndex = Math.Clamp(_pdfCurrentPageIndex, 0, _pdfPageBitmaps.Count - 1);
            PdfSinglePageImage.Source = _pdfPageBitmaps[_pdfCurrentPageIndex];
            PdfSingleScaleTransform.ScaleX = _pdfZoom;
            PdfSingleScaleTransform.ScaleY = _pdfZoom;
            PdfSinglePageImage.Visibility = Visibility.Visible;
            InkCanvas.SetPage(GetOrCreatePdfSinglePage(_pdfCurrentPageIndex));
        }

        UpdatePdfIndicator();
    }

    private void RebuildPdfScrollCards()
    {
        PdfScrollPagesPanel.Children.Clear();
        for (int i = 0; i < _pdfPageBitmaps.Count; i++)
            AppendPdfScrollPageCard(_pdfPageBitmaps[i], i + 1);
    }

    private Size GetScrollPageCardSize(BitmapSource bmp, double zoom, bool fitByHeight)
    {
        double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double aspect = bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight);

        if (fitByHeight)
        {
            // A4 连续分页按屏幕高度缩放：100% 时高约 86% 屏高，缩小至 75% 即达屏幕高的 2/3，最低可缩至 40%
            double targetH = Math.Max(260, screenH * 0.86 * zoom);
            double targetW = targetH * aspect;
            double maxW = screenW * 0.88 * Math.Max(zoom, 0.75);
            if (targetW > maxW)
            {
                targetW = maxW;
                targetH = targetW / Math.Max(0.1, aspect);
            }
            return new Size(targetW, targetH);
        }

        double pdfW = Math.Clamp(screenW * 0.78, 560, 1280) * zoom;
        double pdfH = pdfW / Math.Max(0.1, aspect);
        return new Size(pdfW, pdfH);
    }

    private void AppendPdfScrollPageCard(BitmapSource bmp, int pageNumber, double zoomOverride = -1, Color? pageBgColor = null, bool fitByHeight = false)
    {
        double effectiveZoom = zoomOverride > 0 ? zoomOverride : _pdfZoom;
        Size cardSize = GetScrollPageCardSize(bmp, effectiveZoom, fitByHeight);

        var img = new Image
        {
            Source = bmp,
            Width = cardSize.Width,
            Height = cardSize.Height,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        // 当纸张颜色与周边主题背景色相近时，自动增强投影与柔和描边，保证页面边界清晰分明
        Color paperColor = pageBgColor ?? Colors.White;
        Color backdropColor = TryFindResource("MediaBackdropBrush") is SolidColorBrush mb ? mb.Color : Color.FromRgb(241, 245, 249);
        double dr = paperColor.R - backdropColor.R;
        double dg = paperColor.G - backdropColor.G;
        double db = paperColor.B - backdropColor.B;
        double colorDist = Math.Sqrt(dr * dr + dg * dg + db * db);
        bool isSimilarToBg = colorDist < 95.0;

        double backdropLuma = 0.299 * backdropColor.R + 0.587 * backdropColor.G + 0.114 * backdropColor.B;
        Color borderColor = isSimilarToBg
            ? (backdropLuma > 135 ? Color.FromArgb(95, 15, 23, 42) : Color.FromArgb(105, 255, 255, 255))
            : Color.FromArgb(40, 100, 116, 139);

        var card = new Border
        {
            Width = cardSize.Width,
            Height = cardSize.Height,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 18),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(paperColor),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(isSimilarToBg ? 1.2 : 1.0),
            ClipToBounds = true,
            Child = img,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = isSimilarToBg ? 28 : 18,
                ShadowDepth = isSimilarToBg ? 6 : 4,
                Opacity = isSimilarToBg ? 0.44 : 0.24
            }
        };
        PdfScrollPagesPanel.Children.Add(card);
    }

    private void UpdatePdfCurrentPageFromScroll(double offsetY)
    {
        if (_pdfPageBitmaps.Count == 0 || PdfScrollPagesPanel.Children.Count == 0)
            return;

        double scrolled = Math.Max(0, -offsetY);
        double accum = 0;
        int found = 0;
        for (int i = 0; i < PdfScrollPagesPanel.Children.Count; i++)
        {
            if (PdfScrollPagesPanel.Children[i] is FrameworkElement fe)
            {
                double h = fe.ActualHeight > 10 ? fe.ActualHeight + 18 : 900;
                if (scrolled < accum + h * 0.65)
                {
                    found = i;
                    break;
                }
                accum += h;
                found = i;
            }
        }
        _pdfCurrentPageIndex = Math.Clamp(found, 0, _pdfPageBitmaps.Count - 1);
        UpdatePdfIndicator();
    }

    private void UpdatePdfIndicator()
    {
        int total = Math.Max(_pdfService?.PageCount ?? 0, _pdfPageBitmaps.Count);
        PdfPageIndicatorText.Text = $"{_pdfCurrentPageIndex + 1} / {Math.Max(1, total)}";
    }

    private void BtnPdfPrev_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPdfLoaded || _pdfCurrentPageIndex <= 0) return;
        _pdfCurrentPageIndex--;
        if (_isPdfScrollMode)
            JumpPdfScrollToPage(_pdfCurrentPageIndex);
        else
            ApplyPdfViewMode();
    }

    private void BtnPdfNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPdfLoaded || _pdfCurrentPageIndex >= _pdfPageBitmaps.Count - 1) return;
        _pdfCurrentPageIndex++;
        if (_isPdfScrollMode)
            JumpPdfScrollToPage(_pdfCurrentPageIndex);
        else
            ApplyPdfViewMode();
    }

    private void JumpPdfScrollToPage(int pageIdx)
    {
        double targetY = 0;
        for (int i = 0; i < pageIdx && i < PdfScrollPagesPanel.Children.Count; i++)
        {
            if (PdfScrollPagesPanel.Children[i] is FrameworkElement fe)
                targetY += (fe.ActualHeight > 10 ? fe.ActualHeight : 900) + 18;
        }
        _pdfScrollInkPage.PanOffset = new Vector(0, -targetY);
        InkCanvas.SetPage(_pdfScrollInkPage);
        PdfScrollTransform.X = 0;
        PdfScrollTransform.Y = -targetY;
        UpdatePdfIndicator();
    }

    private void BtnPdfScrollMode_Click(object sender, RoutedEventArgs e)
    {
        _isPdfScrollMode = BtnPdfScrollMode.IsChecked == true;
        _settings.PdfDefaultScrollMode = _isPdfScrollMode;
        SettingsPersistence.Save(_settings);
        ApplyPdfViewMode();
        ShowToast(_isPdfScrollMode ? "已切换为 PDF 连续滚动模式" : "已切换为 PDF 单页翻页模式（每页独立笔迹）");
    }

    private void BtnPdfZoomIn_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.SetZoom(Math.Min(2.8, Math.Round(InkCanvas.ZoomFactor + 0.15, 2)));
    }

    private void BtnPdfZoomOut_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.SetZoom(Math.Max(0.45, Math.Round(InkCanvas.ZoomFactor - 0.15, 2)));
    }

    private void BtnPdfZoomReset_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.ResetPanOffset();
    }

    private void BtnPdfAddPage_Click(object sender, RoutedEventArgs e)
    {
        bool show = AddPageTemplatePopover.Visibility != Visibility.Visible;
        CloseAllPopovers();
        if (show)
            ShowPopoverAnimated(AddPageTemplatePopover);
    }

    private void BtnClosePdf_Click(object sender, RoutedEventArgs e)
    {
        ClosePdfDocument();
        SetWhiteboardMode(_isWhiteboardMode);
    }

    private void ClosePdfDocument()
    {
        _hasPdfLoaded = false;
        InkCanvas.IsScrollDocumentActive = _isA4ScrollMode;
        _pdfService?.Close();
        _pdfPageBitmaps.Clear();
        _pdfSingleInkPages.Clear();
        PdfScrollPagesPanel.Children.Clear();
        PdfSinglePageImage.Source = null;
        PdfSinglePageImage.Visibility = Visibility.Collapsed;
        PdfScrollContainer.Visibility = Visibility.Collapsed;
        PdfControlBar.Visibility = Visibility.Collapsed;
        if (!_hasCameraActive && !_hasPhoneCastActive)
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
    }

    #endregion

    private void StopAndClearVideo()
    {
        _passThroughCursorTimer.Stop();
        _videoProgressTimer.Stop();
        BgVideo.Stop();
        BgVideo.Source = null;
        BgVideo.Visibility = Visibility.Collapsed;
        VideoDimmer.Visibility = Visibility.Collapsed;
        VideoControlBar.Visibility = Visibility.Collapsed;
        _hasVideoBackground = false;
        _isVideoPlaying = false;
    }

    private void BgVideo_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (BgVideo.NaturalDuration.HasTimeSpan)
        {
            VideoSeekSlider.Maximum = BgVideo.NaturalDuration.TimeSpan.TotalSeconds;
            UpdateVideoTimeText();
        }
    }

    private void BgVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (BtnVideoLoop.IsChecked == true)
        {
            BgVideo.Position = TimeSpan.Zero;
            BgVideo.Play();
            _isVideoPlaying = true;
            BtnVideoPlayPause.Content = "⏸ 暂停";
        }
        else
        {
            _isVideoPlaying = false;
            BtnVideoPlayPause.Content = "▶ 播放";
        }
    }

    private void BgVideo_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        MessageBox.Show(this, $"视频解码失败：{e.ErrorException?.Message ?? "未知格式错误"}\n建议使用标准 H.264 MP4/WMV 视频。",
            "视频背景提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        StopAndClearVideo();
    }

    private void VideoProgressTimer_Tick(object? sender, EventArgs e)
    {
        if (!_hasVideoBackground || _isScrubbingVideo || !BgVideo.NaturalDuration.HasTimeSpan)
            return;

        VideoSeekSlider.Value = BgVideo.Position.TotalSeconds;
        UpdateVideoTimeText();
    }

    private void UpdateVideoTimeText()
    {
        if (!BgVideo.NaturalDuration.HasTimeSpan)
            return;

        VideoTimeText.Text = $"{BgVideo.Position:mm\\:ss} / {BgVideo.NaturalDuration.TimeSpan:mm\\:ss}";
    }

    private void BtnVideoPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasVideoBackground)
            return;

        if (_isVideoPlaying)
        {
            BgVideo.Pause();
            _isVideoPlaying = false;
            BtnVideoPlayPause.Content = "▶ 播放";
        }
        else
        {
            BgVideo.Play();
            _isVideoPlaying = true;
            BtnVideoPlayPause.Content = "⏸ 暂停";
        }
    }

    private void VideoSeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _isScrubbingVideo = true;

    private void VideoSeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _isScrubbingVideo = false;
        if (_hasVideoBackground)
        {
            BgVideo.Position = TimeSpan.FromSeconds(VideoSeekSlider.Value);
            UpdateVideoTimeText();
        }
    }

    private void BtnVideoSpeed_Click(object sender, RoutedEventArgs e)
    {
        _videoSpeedIndex = (_videoSpeedIndex + 1) % _videoSpeeds.Length;
        double speed = _videoSpeeds[_videoSpeedIndex];
        BgVideo.SpeedRatio = speed;
        BtnVideoSpeed.Content = $"{speed:0.0}x";
    }

    private void BtnVideoMute_Click(object sender, RoutedEventArgs e)
    {
        bool muted = BtnVideoMute.IsChecked == true;
        BgVideo.IsMuted = muted;
        BtnVideoMute.Content = muted ? "🔇" : "🔊";
    }

    private void VideoDimSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady || VideoDimmer == null)
            return;

        byte alpha = (byte)Math.Clamp(e.NewValue * 255, 0, 220);
        VideoDimmer.Background = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
    }

    private void BtnVideoStretch_Click(object sender, RoutedEventArgs e)
    {
        if (BgVideo.Stretch == Stretch.Uniform)
        {
            BgVideo.Stretch = Stretch.UniformToFill;
            BtnVideoStretch.Content = "适应";
        }
        else
        {
            BgVideo.Stretch = Stretch.Uniform;
            BtnVideoStretch.Content = "铺满";
        }
    }

    #endregion

    #region Multi-Page Whiteboard, A4 Paper Split & Export PDF

    private void RefreshCurrentBoardPageVisual()
    {
        if (_hasPdfLoaded || _hasCameraActive || _hasPhoneCastActive || _hasVideoBackground)
            return;

        BtnA4SplitMode.IsChecked = _isA4ScrollMode;
        InkCanvas.IsScrollDocumentActive = _isA4ScrollMode;

        if (_isA4ScrollMode && _a4SheetBitmaps.Count > 0)
        {
            while (_a4SheetColors.Count < _a4SheetBitmaps.Count)
                _a4SheetColors.Add(Colors.White);

            _a4CurrentPageIndex = Math.Clamp(_a4CurrentPageIndex, 0, _a4SheetBitmaps.Count - 1);
            PdfSinglePageImage.Visibility = Visibility.Collapsed;
            PdfScrollPagesPanel.Children.Clear();
            for (int i = 0; i < _a4SheetBitmaps.Count; i++)
                AppendPdfScrollPageCard(_a4SheetBitmaps[i], i + 1, 1.0, _a4SheetColors[i], fitByHeight: true);

            PdfScrollContainer.Visibility = Visibility.Visible;
            MediaBackdropBorder.Visibility = Visibility.Visible;
            A4ControlBar.Visibility = Visibility.Visible;
            InkCanvas.IsPanAllowed = false;
            InkCanvas.SetPage(_a4ScrollInkPage);
            PdfScrollScaleTransform.ScaleX = _a4ScrollInkPage.ZoomFactor;
            PdfScrollScaleTransform.ScaleY = _a4ScrollInkPage.ZoomFactor;
            PdfScrollTransform.X = _a4ScrollInkPage.PanOffset.X;
            PdfScrollTransform.Y = _a4ScrollInkPage.PanOffset.Y;
            A4PageIndicatorText.Text = $"{_a4CurrentPageIndex + 1} / {_a4SheetBitmaps.Count}";
            BtnA4ZoomReset.Content = $"{Math.Round(_a4ScrollInkPage.ZoomFactor * 100)}%";
            PageIndicatorText.Text = $"A4 {_a4CurrentPageIndex + 1}/{_a4SheetBitmaps.Count}";
        }
        else
        {
            PdfScrollContainer.Visibility = Visibility.Collapsed;
            PdfSinglePageImage.Source = null;
            PdfSinglePageImage.Visibility = Visibility.Collapsed;
            A4ControlBar.Visibility = Visibility.Collapsed;
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
            InkCanvas.IsPanAllowed = false;
            InkCanvas.SetPage(_boardPages[_currentBoardPageIndex]);
        }
    }

    private void UpdateA4CurrentPageFromScroll(double offsetY)
    {
        if (_a4SheetBitmaps.Count == 0 || PdfScrollPagesPanel.Children.Count == 0)
            return;

        double scrolled = Math.Max(0, -offsetY);
        double accum = 0;
        int idx = 0;

        for (int i = 0; i < _a4SheetBitmaps.Count; i++)
        {
            Size sz = GetScrollPageCardSize(_a4SheetBitmaps[i], 1.0, fitByHeight: true);
            double cardH = sz.Height + 18.0;
            if (scrolled < accum + cardH * 0.65)
            {
                idx = i;
                break;
            }
            accum += cardH;
            idx = i;
        }

        if (idx != _a4CurrentPageIndex)
        {
            _a4CurrentPageIndex = idx;
            A4PageIndicatorText.Text = $"{_a4CurrentPageIndex + 1} / {_a4SheetBitmaps.Count}";
            PageIndicatorText.Text = $"A4 {_a4CurrentPageIndex + 1}/{_a4SheetBitmaps.Count}";
        }
    }

    private void JumpA4ScrollToPage(int targetIndex)
    {
        if (!_isA4ScrollMode || _a4SheetBitmaps.Count == 0)
            return;

        targetIndex = Math.Clamp(targetIndex, 0, _a4SheetBitmaps.Count - 1);
        double y = 0;
        for (int i = 0; i < targetIndex; i++)
        {
            Size sz = GetScrollPageCardSize(_a4SheetBitmaps[i], 1.0, fitByHeight: true);
            y += sz.Height + 18.0;
        }
        double z = Math.Clamp(_a4ScrollInkPage.ZoomFactor, 0.40, 3.50);
        _a4CurrentPageIndex = targetIndex;
        _a4ScrollInkPage.PanOffset = new Vector(_a4ScrollInkPage.PanOffset.X, -y * z);
        InkCanvas.SetPage(_a4ScrollInkPage);
        PdfScrollTransform.X = 0;
        PdfScrollTransform.Y = -y;
        A4PageIndicatorText.Text = $"{_a4CurrentPageIndex + 1} / {_a4SheetBitmaps.Count}";
        PageIndicatorText.Text = $"A4 {_a4CurrentPageIndex + 1}/{_a4SheetBitmaps.Count}";
    }

    private void BtnA4SplitMode_Click(object sender, RoutedEventArgs e)
    {
        if (_hasPdfLoaded) return;
        bool wantA4 = BtnA4SplitMode.IsChecked == true;
        if (wantA4)
        {
            if (_a4SheetBitmaps.Count == 0)
            {
                // 第一页主动询问用户想要的 A4 纸张底色与模板
                BtnA4SplitMode.IsChecked = false;
                _isPromptingFirstA4Page = true;
                AddPagePromptTitle.Text = "选择第 1 页 A4 纸张底色与模板";
                CloseAllPopovers();
                ShowPopoverAnimated(AddPageTemplatePopover);
                return;
            }
            _isA4ScrollMode = true;
            ShowToast("已进入 A4 分页模式（支持缩放、翻页与加页）");
        }
        else
        {
            _isA4ScrollMode = false;
            ShowToast("已恢复自由白板");
        }
        RefreshCurrentBoardPageVisual();
        UpdateToolbarState();
    }

    private void BtnA4Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_isA4ScrollMode && _a4CurrentPageIndex > 0)
            JumpA4ScrollToPage(_a4CurrentPageIndex - 1);
    }

    private void BtnA4Next_Click(object sender, RoutedEventArgs e)
    {
        if (_isA4ScrollMode && _a4CurrentPageIndex < _a4SheetBitmaps.Count - 1)
            JumpA4ScrollToPage(_a4CurrentPageIndex + 1);
    }

    private void BtnA4ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.SetZoom(Math.Min(2.8, Math.Round(InkCanvas.ZoomFactor + 0.15, 2)));
    }

    private void BtnA4ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.SetZoom(Math.Max(0.40, Math.Round(InkCanvas.ZoomFactor - 0.12, 2)));
    }

    private void BtnA4ZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _a4Zoom = 1.0;
        InkCanvas.ResetPanOffset();
    }

    private void BtnExitA4Mode_Click(object sender, RoutedEventArgs e)
    {
        _isA4ScrollMode = false;
        _isPromptingFirstA4Page = false;
        RefreshCurrentBoardPageVisual();
        UpdateToolbarState();
        ShowToast("已退出 A4 分页模式");
    }

    private void PaperBgColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            try
            {
                _pendingPaperBgColor = (Color)ColorConverter.ConvertFromString(hex);
                ShowToast($"已选纸张底色 {hex}，请点击下方模板");
            }
            catch { }
        }
    }

    private void BtnCustomPaperBgColor_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ColorPickerWindow(_pendingPaperBgColor) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            _pendingPaperBgColor = picker.SelectedColor;
            ShowToast("已选自定义纸张底色，请点击下方模板");
        }
    }

    private void BtnPrevPage_Click(object sender, RoutedEventArgs e)
    {
        if (_isA4ScrollMode)
        {
            BtnA4Prev_Click(sender, e);
            return;
        }
        if (_currentBoardPageIndex > 0)
        {
            _currentBoardPageIndex--;
            InkCanvas.SetPage(_boardPages[_currentBoardPageIndex]);
            RefreshCurrentBoardPageVisual();
            UpdateToolbarState();
        }
    }

    private void BtnNextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_isA4ScrollMode)
        {
            BtnA4Next_Click(sender, e);
            return;
        }
        if (_currentBoardPageIndex < _boardPages.Count - 1)
        {
            _currentBoardPageIndex++;
            InkCanvas.SetPage(_boardPages[_currentBoardPageIndex]);
            RefreshCurrentBoardPageVisual();
            UpdateToolbarState();
        }
    }

    private void BtnAddPage_Click(object sender, RoutedEventArgs e)
    {
        _isPromptingFirstA4Page = false;
        AddPagePromptTitle.Text = _isA4ScrollMode
            ? $"选择第 {_a4SheetBitmaps.Count + 1} 页 A4 纸张底色与模板"
            : "选择新页面纸张底色与模板";
        bool show = AddPageTemplatePopover.Visibility != Visibility.Visible;
        CloseAllPopovers();
        if (show)
            ShowPopoverAnimated(AddPageTemplatePopover);
    }

    private void AddPageTemplate_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (sender is not Button btn || btn.Tag is not string tag || !Enum.TryParse<PaperTemplate>(tag, out var template))
            return;

        Color boardBg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);

        if (_hasPdfLoaded)
        {
            var newBmp = PdfExportService.RenderTemplatePaperBitmap(template, boardBg, paperBgOverride: _pendingPaperBgColor);
            int insertIdx = Math.Clamp(_pdfCurrentPageIndex + 1, 0, _pdfPageBitmaps.Count);
            _pdfPageBitmaps.Insert(insertIdx, newBmp);

            // 同步后移单页模式下后续页的独立笔迹字典索引
            var shifted = new Dictionary<int, WhiteboardPage>();
            foreach (var kv in _pdfSingleInkPages)
                shifted[kv.Key >= insertIdx ? kv.Key + 1 : kv.Key] = kv.Value;
            _pdfSingleInkPages.Clear();
            foreach (var kv in shifted)
                _pdfSingleInkPages[kv.Key] = kv.Value;

            _pdfCurrentPageIndex = insertIdx;
            ApplyPdfViewMode();
            if (_isPdfScrollMode)
                JumpPdfScrollToPage(insertIdx);
            ShowToast($"已在 PDF 第 {insertIdx + 1} 页插入新模板页");
            return;
        }

        if (_isPromptingFirstA4Page || _isA4ScrollMode || template != PaperTemplate.FreeCanvas)
        {
            if (_isPromptingFirstA4Page && template == PaperTemplate.FreeCanvas)
            {
                _isPromptingFirstA4Page = false;
                ShowToast("已保持自由白板模式");
                return;
            }

            _isPromptingFirstA4Page = false;
            _isA4ScrollMode = true;
            var newSheet = PdfExportService.RenderTemplatePaperBitmap(template, boardBg, paperBgOverride: _pendingPaperBgColor);
            _a4SheetBitmaps.Add(newSheet);
            _a4SheetColors.Add(_pendingPaperBgColor);
            _a4CurrentPageIndex = _a4SheetBitmaps.Count - 1;
            RefreshCurrentBoardPageVisual();
            JumpA4ScrollToPage(_a4CurrentPageIndex);
            UpdateToolbarState();

            double luma = 0.299 * _pendingPaperBgColor.R + 0.587 * _pendingPaperBgColor.G + 0.114 * _pendingPaperBgColor.B;
            if (luma > 175 && InkCanvas.PenColor == Colors.White)
            {
                InkCanvas.PenColor = Color.FromRgb(17, 24, 39);
                PenColorDot.Fill = new SolidColorBrush(InkCanvas.PenColor);
                RefreshPenPopoverPreview();
            }
            else if (luma < 90 && InkCanvas.PenColor == Color.FromRgb(17, 24, 39))
            {
                InkCanvas.PenColor = Colors.White;
                PenColorDot.Fill = Brushes.White;
                RefreshPenPopoverPreview();
            }

            ShowToast($"已创建 A4 第 {_a4SheetBitmaps.Count} 页（支持缩放、翻页与加页）");
            return;
        }

        var page = new WhiteboardPage { Template = PaperTemplate.FreeCanvas };
        _boardPages.Insert(_currentBoardPageIndex + 1, page);
        _currentBoardPageIndex++;
        InkCanvas.SetPage(page);
        RefreshCurrentBoardPageVisual();
        UpdateToolbarState();
        ShowToast($"已新建第 {_currentBoardPageIndex + 1} 页");
    }

    private void BtnExportPdf_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        var dlg = new SaveFileDialog
        {
            Title = "导出为 PDF 文档",
            Filter = "PDF 文档 (*.pdf)|*.pdf",
            FileName = _hasPdfLoaded && _pdfService != null && !string.IsNullOrEmpty(_pdfService.FileName)
                ? $"{System.IO.Path.GetFileNameWithoutExtension(_pdfService.FileName)}_批注.pdf"
                : $"SeewoInkBoard_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            double cw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double ch = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            Color boardBg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);
            var specs = new List<PdfExportService.ExportPageSpec>();

            if (_hasPdfLoaded && _pdfPageBitmaps.Count > 0)
            {
                double accumY = 20.0;
                for (int i = 0; i < _pdfPageBitmaps.Count; i++)
                {
                    var bmp = _pdfPageBitmaps[i];
                    bool landscape = bmp.PixelWidth > bmp.PixelHeight;
                    double ptW = landscape ? 841.89 : 595.28;
                    double ptH = landscape ? 595.28 : 841.89;

                    IReadOnlyList<InkStrokeData> strokes;
                    Rect mapRect;

                    if (_isPdfScrollMode)
                    {
                        double cardW = Math.Clamp(cw * 0.78, 560, 1280) * _pdfZoom;
                        double cardH = cardW * (bmp.PixelHeight / (double)Math.Max(1, bmp.PixelWidth));
                        double cardX = (cw - cardW) * 0.5;
                        mapRect = new Rect(cardX, accumY, cardW, cardH);
                        accumY += cardH + 18.0;
                        strokes = _pdfScrollInkPage.Strokes;
                    }
                    else
                    {
                        // 单页模式：PdfSinglePageImage 居中 Uniform 显示在 Margin(0,12,0,92) 区域内
                        double availW = cw;
                        double availH = Math.Max(100, ch - 104);
                        double fitScale = Math.Min(availW / bmp.PixelWidth, availH / bmp.PixelHeight) * _pdfZoom;
                        double dispW = bmp.PixelWidth * fitScale;
                        double dispH = bmp.PixelHeight * fitScale;
                        mapRect = new Rect((availW - dispW) * 0.5, 12 + (availH - dispH) * 0.5, dispW, dispH);
                        strokes = _pdfSingleInkPages.TryGetValue(i, out var sp) ? sp.Strokes : Array.Empty<InkStrokeData>();
                    }

                    var composited = PdfExportService.CompositePageWithInk(bmp, boardBg, strokes, cw, ch, mapRect);
                    specs.Add(new PdfExportService.ExportPageSpec { PageBitmap = composited, PdfWidthPt = ptW, PdfHeightPt = ptH });
                }
            }
            else if (_isA4ScrollMode && _a4SheetBitmaps.Count > 0)
            {
                double accumY = 20.0;
                for (int i = 0; i < _a4SheetBitmaps.Count; i++)
                {
                    var bmp = _a4SheetBitmaps[i];
                    bool landscape = bmp.PixelWidth > bmp.PixelHeight;
                    double ptW = landscape ? 841.89 : 595.28;
                    double ptH = landscape ? 595.28 : 841.89;
                    Size sz = GetScrollPageCardSize(bmp, 1.0, fitByHeight: true);
                    double cardX = (cw - sz.Width) * 0.5;
                    var mapRect = new Rect(cardX, accumY, sz.Width, sz.Height);
                    accumY += sz.Height + 18.0;
                    var composited = PdfExportService.CompositePageWithInk(bmp, boardBg, _a4ScrollInkPage.Strokes, cw, ch, mapRect);
                    specs.Add(new PdfExportService.ExportPageSpec { PageBitmap = composited, PdfWidthPt = ptW, PdfHeightPt = ptH });
                }
            }
            else
            {
                foreach (var page in _boardPages)
                {
                    bool isA4 = page.Template != PaperTemplate.FreeCanvas;
                    BitmapSource? bgBmp = isA4
                        ? (page.BackgroundPageImage ?? PdfExportService.RenderTemplatePaperBitmap(page.Template, boardBg))
                        : null;

                    Rect mapRect;
                    double ptW, ptH;
                    if (bgBmp != null)
                    {
                        bool landscape = bgBmp.PixelWidth > bgBmp.PixelHeight;
                        ptW = landscape ? 841.89 : 595.28;
                        ptH = landscape ? 595.28 : 841.89;
                        double availW = cw;
                        double availH = Math.Max(100, ch - 104);
                        double fitScale = Math.Min(availW / bgBmp.PixelWidth, availH / bgBmp.PixelHeight);
                        double dispW = bgBmp.PixelWidth * fitScale;
                        double dispH = bgBmp.PixelHeight * fitScale;
                        mapRect = new Rect((availW - dispW) * 0.5, 12 + (availH - dispH) * 0.5, dispW, dispH);
                    }
                    else
                    {
                        ptW = 841.89;
                        ptH = 841.89 * (ch / Math.Max(1.0, cw));
                        mapRect = new Rect(0, 0, cw, ch);
                    }

                    var composited = PdfExportService.CompositePageWithInk(bgBmp, boardBg, page.Strokes, cw, ch, mapRect);
                    specs.Add(new PdfExportService.ExportPageSpec { PageBitmap = composited, PdfWidthPt = ptW, PdfHeightPt = ptH });
                }
            }

            PdfExportService.ExportToPdfFile(dlg.FileName, specs);
            ShowToast($"已导出 PDF：{System.IO.Path.GetFileName(dlg.FileName)}（共 {specs.Count} 页）");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出 PDF 失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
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
            int width = (int)Math.Max(1, ActualWidth);
            int height = (int)Math.Max(1, ActualHeight);
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(RootGrid);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(dlg.FileName);
            encoder.Save(fs);
            ShowToast($"已保存截图：{System.IO.Path.GetFileName(dlg.FileName)}");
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
        ToastBadge.Visibility = Visibility.Collapsed;
        SpotlightLayer.Visibility = Visibility.Collapsed;
        PptLeftFlipBtn.Visibility = Visibility.Collapsed;
        PptRightFlipBtn.Visibility = Visibility.Collapsed;
        LassoActionBar.Visibility = Visibility.Collapsed;
        _phoneCastWindow?.Hide();

        double curScale = Math.Clamp(_settings.DockScaleFactor, 0.80, 1.25);
        var shrink = new DoubleAnimation(curScale, curScale * 0.85, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (_, _) =>
        {
            DockContainer.Visibility = Visibility.Collapsed;
            FloatingBall.Visibility = Visibility.Visible;
            var pop = new DoubleAnimation(0.5, 1.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 }
            };
            BallScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            BallScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        };
        DockScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        DockScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        DockContainer.BeginAnimation(OpacityProperty, fade);
    }

    private void FloatingBall_Click(object sender, MouseButtonEventArgs e)
    {
        FloatingBall.Visibility = Visibility.Collapsed;
        DockContainer.Visibility = Visibility.Visible;
        StatusBadge.Visibility = _settings.ShowStatusBadge ? Visibility.Visible : Visibility.Collapsed;
        if (_isPptActive)
        {
            PptLeftFlipBtn.Visibility = Visibility.Visible;
            PptRightFlipBtn.Visibility = Visibility.Visible;
        }
        if (_wasWhiteboardBeforeCollapse)
            SetWhiteboardMode(true);
        ApplyToolMode(_toolBeforeCollapse);

        double targetScale = Math.Clamp(_settings.DockScaleFactor, 0.80, 1.25);
        var grow = new DoubleAnimation(targetScale * 0.88, targetScale, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200));
        DockScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        DockScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        DockContainer.BeginAnimation(OpacityProperty, fade);
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e)
    {
        StopAndClearVideo();
        Close();
    }

    private void DockDragHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingDock = true;
        DockContainer.BeginAnimation(Canvas.LeftProperty, null);
        _dockDragStartMouse = e.GetPosition(UiOverlayCanvas);

        double left = Canvas.GetLeft(DockContainer);
        if (double.IsNaN(left)) left = 200;
        double top = Canvas.GetTop(DockContainer);
        if (double.IsNaN(top))
        {
            double bottom = Canvas.GetBottom(DockContainer);
            if (double.IsNaN(bottom)) bottom = 22;
            top = ActualHeight - DockContainer.ActualHeight - bottom;
            Canvas.SetBottom(DockContainer, double.NaN);
            Canvas.SetTop(DockContainer, top);
        }

        _dockStartLeft = left;
        _dockStartTop = top;
        DockDragHandle.CaptureMouse();
        e.Handled = true;
    }

    private void DockDragHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingDock)
            return;

        Point pos = e.GetPosition(UiOverlayCanvas);
        double newLeft = Math.Clamp(_dockStartLeft + (pos.X - _dockDragStartMouse.X), 8, Math.Max(8, ActualWidth - DockContainer.ActualWidth - 8));
        double newTop = Math.Clamp(_dockStartTop + (pos.Y - _dockDragStartMouse.Y), 8, Math.Max(8, ActualHeight - DockContainer.ActualHeight - 8));

        Canvas.SetLeft(DockContainer, newLeft);
        Canvas.SetTop(DockContainer, newTop);
    }

    private void DockDragHandle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingDock)
            return;

        _isDraggingDock = false;
        DockDragHandle.ReleaseMouseCapture();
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
        }
        else if (e.Key == Key.Escape)
        {
            if (SpotlightLayer.Visibility == Visibility.Visible)
            {
                SpotlightLayer.Visibility = Visibility.Collapsed;
            }
            else if (PenPopover.Visibility == Visibility.Visible ||
                ShapePopover.Visibility == Visibility.Visible ||
                BgPopover.Visibility == Visibility.Visible ||
                ToolsPopover.Visibility == Visibility.Visible ||
                AddPageTemplatePopover.Visibility == Visibility.Visible)
            {
                CloseAllPopovers();
            }
            else
            {
                ApplyToolMode(ToolMode.Cursor);
                SnapDockToEdge(_settings.DockSnapMode, animate: true);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.B)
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

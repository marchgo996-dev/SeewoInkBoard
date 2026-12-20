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

namespace SeewoInkBoard;

public partial class MainWindow
{
    private DispatcherTimer? _lassoThicknessDebounceTimer;
    private double _pendingLassoThickness;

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
        MiniBoardCurtain.Height = screenH;
        MiniBoardCurtain.CornerRadius = new CornerRadius(0);
        MiniBoardCurtain.BorderThickness = new Thickness(0);
        MiniBoardCurtain.Visibility = Visibility.Visible;
        InkCanvas.SetPage(_miniBoardPage);
        if (InkCanvas.ToolMode == ToolMode.Cursor)
            ApplyToolMode(ToolMode.Pen);

        Color bg = _miniBoardColors[_miniBoardBgIndex];
        MiniBoardCurtain.Background = new SolidColorBrush(bg);
        MiniBoardBgDotBrush.Color = bg;

        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        if (luma < 90 && InkCanvas.PenColor == Color.FromRgb(17, 24, 39))
        {
            InkCanvas.PenColor = Colors.White;
            PenColorDot.Fill = Brushes.White;
            FloatingBallColorDot.Fill = Brushes.White;
            RefreshPenPopoverPreview();
        }

        MiniBoardSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        MiniBoardSlideTransform.Y = -screenH - 20;
        var anim = new DoubleAnimation(-screenH - 20, 0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        MiniBoardSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);

        MiniBoardPullTab.Visibility = Visibility.Visible;
        UpdateMiniBoardPullTabPosition(screenH, screenH);
        UpdateToolbarState();
    }

    private void RetractMiniBoard()
    {
        _isMiniBoardOpen = false;
        MiniBoardPullTab.Visibility = Visibility.Collapsed;
        double h = MiniBoardCurtain.Height > 0 ? MiniBoardCurtain.Height : SystemParameters.PrimaryScreenHeight;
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

    private void UpdateMiniBoardPullTabPosition(double curtainHeight, double screenH)
    {
        bool isFullScreen = curtainHeight >= screenH - 12;
        MiniBoardCurtain.CornerRadius = isFullScreen ? new CornerRadius(0) : new CornerRadius(0, 0, 18, 18);
        MiniBoardCurtain.BorderThickness = isFullScreen ? new Thickness(0) : new Thickness(0, 0, 0, 1.2);
        double maxTabTop = Math.Max(40, screenH - 104);
        double tabTop = isFullScreen ? maxTabTop : Math.Clamp(curtainHeight - 13, 12, maxTabTop);
        MiniBoardPullTabTransform.Y = tabTop;
    }

    private void BtnCloseMiniBoard_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RetractMiniBoard();
    }

    private void BtnMiniBoardBgDot_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 阻止点击色点时触发拉耳拖动或收起
        e.Handled = false;
    }

    private void BtnMiniBoardBg_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _miniBoardBgIndex = (_miniBoardBgIndex + 1) % _miniBoardColors.Length;
        Color bg = _miniBoardColors[_miniBoardBgIndex];
        MiniBoardCurtain.Background = new SolidColorBrush(bg);
        MiniBoardBgDotBrush.Color = bg;

        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        if (luma > 165 && InkCanvas.PenColor == Colors.White)
        {
            InkCanvas.PenColor = Color.FromRgb(17, 24, 39);
            PenColorDot.Fill = new SolidColorBrush(InkCanvas.PenColor);
            FloatingBallColorDot.Fill = new SolidColorBrush(InkCanvas.PenColor);
            RefreshPenPopoverPreview();
        }
        else if (luma < 90 && InkCanvas.PenColor == Color.FromRgb(17, 24, 39))
        {
            InkCanvas.PenColor = Colors.White;
            PenColorDot.Fill = Brushes.White;
            FloatingBallColorDot.Fill = Brushes.White;
            RefreshPenPopoverPreview();
        }
    }

    private void MiniBoardHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        // 如果点在切底色圆点按钮上，交由按钮 Click 处理
        if (e.OriginalSource is DependencyObject src)
        {
            DependencyObject? cur = src;
            while (cur != null && cur != MiniBoardPullTab)
            {
                if (cur is ButtonBase) return;
                cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(cur)
                    : LogicalTreeHelper.GetParent(cur);
            }
        }

        _isDraggingMiniBoardHandle = true;
        _miniBoardHandleMoved = false;
        _miniBoardDragStartY = e.GetPosition(RootGrid).Y;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        _miniBoardStartHeight = MiniBoardCurtain.Height >= screenH - 12
            ? Math.Min(screenH, _miniBoardDragStartY + 13)
            : MiniBoardCurtain.Height;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void MiniBoardHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingMiniBoardHandle) return;
        double curY = e.GetPosition(RootGrid).Y;
        double delta = curY - _miniBoardDragStartY;
        if (!_miniBoardHandleMoved && Math.Abs(delta) < 6)
            return;

        _miniBoardHandleMoved = true;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double targetH = Math.Clamp(_miniBoardStartHeight + delta, 80, screenH);
        if (curY >= screenH - 108)
            targetH = screenH;

        MiniBoardCurtain.Height = targetH;
        UpdateMiniBoardPullTabPosition(targetH, screenH);
        e.Handled = true;
    }

    private void MiniBoardHandle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingMiniBoardHandle) return;
        _isDraggingMiniBoardHandle = false;
        ((UIElement)sender).ReleaseMouseCapture();
        e.Handled = true;

        if (!_miniBoardHandleMoved)
        {
            RetractMiniBoard();
            return;
        }

        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        if (MiniBoardCurtain.Height <= 140)
        {
            RetractMiniBoard();
        }
        else if (MiniBoardCurtain.Height >= screenH - 96)
        {
            MiniBoardCurtain.Height = screenH;
            UpdateMiniBoardPullTabPosition(screenH, screenH);
        }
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
        BtnShape.Visibility = hidden.Contains("Shape") ? Visibility.Collapsed : Visibility.Visible;
        BtnLasso.Visibility = hidden.Contains("Lasso") ? Visibility.Collapsed : Visibility.Visible;
        BtnEraser.Visibility = hidden.Contains("Eraser") ? Visibility.Collapsed : Visibility.Visible;
        BtnClear.Visibility = hidden.Contains("Clear") ? Visibility.Collapsed : Visibility.Visible;
        Visibility undoVis = hidden.Contains("UndoRedo") ? Visibility.Collapsed : Visibility.Visible;
        BtnUndo.Visibility = undoVis;
        BtnRedo.Visibility = undoVis;
        BtnWhiteboardMode.Visibility = hidden.Contains("Whiteboard") ? Visibility.Collapsed : Visibility.Visible;
        // 展台、扫码、贴纸已收纳进工具箱，保持底栏精简
        BtnVisualizerDock.Visibility = Visibility.Collapsed;
        BtnPhoneCastDock.Visibility = Visibility.Collapsed;
        BtnStickersDock.Visibility = Visibility.Collapsed;
        BtnBackgroundPanel.Visibility = hidden.Contains("Background") ? Visibility.Collapsed : Visibility.Visible;
        BtnTools.Visibility = hidden.Contains("Tools") ? Visibility.Collapsed : Visibility.Visible;
        DockQuickColorsPanel.Visibility = _settings.ShowDockQuickColors && !_isDockCompactMode
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_isDockCompactMode)
            ApplyDockCompactMode();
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

    private bool _isSyncingLassoThickness;
    private bool _lassoThicknessUndoSaved;

    private void BtnLassoDuplicate_Click(object sender, RoutedEventArgs e) => InkCanvas.DuplicateSelectedStrokes();

    private void ToggleLassoSubPanel(StackPanel target)
    {
        bool show = target.Visibility != Visibility.Visible;
        LassoColorPanel.Visibility = Visibility.Collapsed;
        LassoThicknessPanel.Visibility = Visibility.Collapsed;
        LassoBoardPanel.Visibility = Visibility.Collapsed;
        LassoExportPanel.Visibility = Visibility.Collapsed;
        if (show)
        {
            target.Visibility = Visibility.Visible;
            WindowMotionHelper.AnimateSubPanelFade(target, 145);
        }
        PositionLassoActionBar();
    }

    private void BtnLassoRecolor_Click(object sender, RoutedEventArgs e)
    {
        if (!InkCanvas.HasRecolorableSelectedStrokes)
            return;
        ToggleLassoSubPanel(LassoColorPanel);
    }

    private void BtnLassoBoardMenu_Click(object sender, RoutedEventArgs e) => ToggleLassoSubPanel(LassoBoardPanel);

    private void BtnLassoExportMenu_Click(object sender, RoutedEventArgs e) => ToggleLassoSubPanel(LassoExportPanel);

    private void LassoColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (_colorLongPressFired)
        {
            _colorLongPressFired = false;
            return;
        }

        if (sender is not Button btn || btn.Tag is not string hex)
            return;
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            int count = InkCanvas.RecolorSelectedStrokes(c);
            LassoColorPanel.Visibility = Visibility.Collapsed;
            PositionLassoActionBar();
            if (count > 0)
                ShowToast($"已将 {count} 项笔迹改为 {hex}");
        }
        catch { }
    }

    private void BtnLassoCustomColor_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ColorPickerWindow(InkCanvas.PenColor) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            int count = InkCanvas.RecolorSelectedStrokes(dlg.SelectedColor);
            LassoColorPanel.Visibility = Visibility.Collapsed;
            PositionLassoActionBar();
            if (count > 0)
                ShowToast($"已将 {count} 项笔迹改为 #{dlg.SelectedColor.R:X2}{dlg.SelectedColor.G:X2}{dlg.SelectedColor.B:X2}");
        }
    }

    private void BtnLassoThickness_Click(object sender, RoutedEventArgs e)
    {
        if (!InkCanvas.HasResizableThicknessSelectedStrokes)
            return;
        ToggleLassoSubPanel(LassoThicknessPanel);
        if (LassoThicknessPanel.Visibility == Visibility.Visible)
        {
            _isSyncingLassoThickness = true;
            try
            {
                double avg = InkCanvas.GetSelectedStrokesAverageThickness();
                LassoThicknessSlider.Value = avg;
                LassoThicknessValueText.Text = $"{avg:0.0}px";
            }
            finally
            {
                _isSyncingLassoThickness = false;
            }
        }
    }

    private void LassoThicknessPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string s ||
            !double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val))
            return;

        int count = InkCanvas.SetSelectedStrokesThickness(val, saveUndo: true);
        _isSyncingLassoThickness = true;
        try
        {
            LassoThicknessSlider.Value = val;
            LassoThicknessValueText.Text = $"{val:0.0}px";
        }
        finally
        {
            _isSyncingLassoThickness = false;
        }
        if (count > 0)
            ShowToast($"已将 {count} 项笔迹粗细调整为 {val:0.0}px");
    }

    private void LassoThicknessSlider_DragStart(object sender, MouseButtonEventArgs e) => _lassoThicknessUndoSaved = false;

    private void LassoThicknessSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        if (_lassoThicknessDebounceTimer is { IsEnabled: true })
        {
            _lassoThicknessDebounceTimer.Stop();
            ApplyPendingLassoThickness(notifyState: true);
        }
        else if (_lassoThicknessUndoSaved && InkCanvas.HasResizableThicknessSelectedStrokes)
        {
            InkCanvas.NotifyLassoThicknessCommitted();
        }
        _lassoThicknessUndoSaved = false;
    }

    private void ApplyPendingLassoThickness(bool notifyState)
    {
        if (!InkCanvas.HasResizableThicknessSelectedStrokes)
            return;
        InkCanvas.SetSelectedStrokesThickness(_pendingLassoThickness, saveUndo: !_lassoThicknessUndoSaved, notifyState: notifyState);
        _lassoThicknessUndoSaved = true;
    }

    private void LassoThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUiReady || _isSyncingLassoThickness || !InkCanvas.HasResizableThicknessSelectedStrokes)
            return;
        double val = Math.Round(e.NewValue, 1);
        _pendingLassoThickness = val;
        LassoThicknessValueText.Text = $"{val:0.0}px";
        if (_lassoThicknessDebounceTimer == null)
        {
            _lassoThicknessDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _lassoThicknessDebounceTimer.Tick += (_, _) =>
            {
                _lassoThicknessDebounceTimer.Stop();
                ApplyPendingLassoThickness(notifyState: false);
            };
        }
        _lassoThicknessDebounceTimer.Stop();
        _lassoThicknessDebounceTimer.Start();
    }

    private void BtnLassoDelete_Click(object sender, RoutedEventArgs e) => InkCanvas.DeleteSelectedStrokes();
    private void BtnLassoClear_Click(object sender, RoutedEventArgs e) => InkCanvas.ClearSelection();

    private void BtnPasteImage_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        PasteImageFromClipboard();
    }

    private void PasteImageFromClipboard()
    {
        try
        {
            BitmapSource? bmp = null;
            if (Clipboard.ContainsImage())
            {
                bmp = Clipboard.GetImage();
            }
            else if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                foreach (string? file in files)
                {
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")
                    {
                        bmp = StickerLibraryService.LoadBitmap(file);
                        if (bmp != null) break;
                    }
                }
            }

            if (bmp == null)
            {
                ShowToast("剪贴板中没有可粘贴的图片");
                return;
            }

            if (!bmp.IsFrozen && bmp.CanFreeze)
                bmp.Freeze();
            PlaceStickerAsStroke(bmp, useOriginalSize: true);
            ShowToast("已粘贴剪贴板图片（可用套索圈选移动/缩放）");
        }
        catch (Exception ex)
        {
            ShowToast($"粘贴图片失败：{ex.Message}");
        }
    }

    private BitmapSource? CaptureLiveScreenRegion(Rect dipRect)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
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
                var opaque = new FormatConvertedBitmap(rawBmp, PixelFormats.Bgr32, null, 0);

                // 写入当前屏幕真实 DPI（兼容 Win10/Win11 125%/150%/200% 4K 缩放，确保发送到白板时 1:1 尺寸不放大）
                int stride = sw * 4;
                byte[] pixels = new byte[stride * sh];
                opaque.CopyPixels(pixels, stride, 0);
                var dpiAwareBmp = BitmapSource.Create(
                    sw, sh,
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                    PixelFormats.Bgr32, null, pixels, stride);
                dpiAwareBmp.Freeze();
                return dpiAwareBmp;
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

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private async Task<BitmapSource?> CaptureRegionBitmapAsync(Rect screenRect)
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
        var miniTabVis = MiniBoardPullTab.Visibility;
        var sidebarVis = PdfSidebar.Visibility;

        try
        {
            UiOverlayCanvas.Visibility = Visibility.Collapsed;
            StatusBadge.Visibility = Visibility.Collapsed;
            ToastBadge.Visibility = Visibility.Collapsed;
            PptLeftFlipBtn.Visibility = Visibility.Collapsed;
            PptRightFlipBtn.Visibility = Visibility.Collapsed;
            MiniBoardPullTab.Visibility = Visibility.Collapsed;
            PdfSidebar.Visibility = Visibility.Collapsed;
            RootGrid.UpdateLayout();

            // 非白板模式（屏幕透明批注）：等待 WPF 渲染线程与 DWM 合成器完成两帧刷新后再 BitBlt，彻底杜绝把套索虚线或气泡截进贴纸/截图
            if (!_isWhiteboardMode && !_isMiniBoardOpen)
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Task.Delay(50);
                try { DwmFlush(); } catch { }
                return CaptureLiveScreenRegion(clamped);
            }

            // 高清截图：只渲染选区，并按屏幕 DPI 的 2 倍超采样（最长边上限 6000px），DPI 同步放大保证放到白板上尺寸不变
            var dpi = VisualTreeHelper.GetDpi(this);
            double scale = Math.Max(2.0, dpi.DpiScaleX * 2.0);
            double maxSide = Math.Max(clamped.Width, clamped.Height) * scale;
            if (maxSide > 6000)
                scale *= 6000 / maxSide;
            int pxW = Math.Max(1, (int)Math.Ceiling(clamped.Width * scale));
            int pxH = Math.Max(1, (int)Math.Ceiling(clamped.Height * scale));

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var vb = new VisualBrush(RootGrid)
                {
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = clamped,
                    Stretch = Stretch.Fill
                };
                dc.DrawRectangle(vb, null, new Rect(0, 0, clamped.Width, clamped.Height));
            }
            var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }
        finally
        {
            UiOverlayCanvas.Visibility = uiVis;
            StatusBadge.Visibility = statusVis;
            ToastBadge.Visibility = toastVis;
            PptLeftFlipBtn.Visibility = pptL;
            PptRightFlipBtn.Visibility = pptR;
            MiniBoardPullTab.Visibility = miniTabVis;
            PdfSidebar.Visibility = sidebarVis;
        }
    }

    private async void BtnLassoCopyImage_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        InkCanvas.ClearSelection();
        var bmp = await CaptureRegionBitmapAsync(rect);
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

    private async void BtnLassoSendToBoard_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        bool wasWhiteboard = _isWhiteboardMode;
        InkCanvas.ClearSelection();
        var bmp = await CaptureRegionBitmapAsync(rect);
        if (bmp == null)
        {
            ShowToast("选区截取失败，请重试");
            return;
        }

        if (_isMiniBoardOpen)
            RetractMiniBoard();

        if (!_isWhiteboardMode)
            SetWhiteboardMode(true);

        PlaceStickerAsStroke(bmp, useOriginalSize: true, offsetDelta: wasWhiteboard ? 24.0 : 0.0);
        ShowToast("已发送到白板（含背景图片，可用套索圈选移动/缩放/删除）");
    }

    private void BtnLassoSendToBoardInkOnly_Click(object sender, RoutedEventArgs e)
    {
        if (!InkCanvas.HasSelectedStrokes)
        {
            ShowToast("选区内没有可发送的笔迹");
            return;
        }

        var srcPage = InkCanvas.CurrentPage;
        double srcZoom = Math.Clamp(srcPage.ZoomFactor, 0.40, SeewoInkCanvas.MaxZoomFactor);
        Vector srcPan = srcPage.PanOffset;
        var clones = InkCanvas.CloneSelectedStrokes();
        if (clones.Count == 0)
        {
            ShowToast("选区内没有可发送的笔迹");
            return;
        }

        InkCanvas.ClearSelection();

        if (_isMiniBoardOpen)
            RetractMiniBoard();

        if (!_isWhiteboardMode)
            SetWhiteboardMode(true);

        var dstPage = InkCanvas.CurrentPage;
        bool samePage = ReferenceEquals(srcPage, dstPage);
        double dstZoom = Math.Clamp(dstPage.ZoomFactor, 0.40, SeewoInkCanvas.MaxZoomFactor);
        Vector dstPan = dstPage.PanOffset;

        if (samePage)
        {
            var delta = new Vector(24.0 / dstZoom, 24.0 / dstZoom);
            foreach (var s in clones)
                SeewoStrokeAlgorithm.TranslateStroke(s, delta);
        }
        else if (Math.Abs(srcZoom - dstZoom) > 1e-4 || (srcPan - dstPan).Length > 1e-3)
        {
            double scale = srcZoom / dstZoom;
            var m = new Matrix(scale, 0, 0, scale, (srcPan.X - dstPan.X) / dstZoom, (srcPan.Y - dstPan.Y) / dstZoom);
            foreach (var s in clones)
                SeewoStrokeAlgorithm.TransformStroke(s, m);
        }

        InkCanvas.AddCommittedStrokes(clones);
        ShowToast($"已发送 {clones.Count} 条纯笔迹到白板（不含背景，可继续编辑）");
    }

    private async void BtnLassoScreenshot_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        // 先清除套索虚线框并等待 DWM 刷新再截屏，确保绝不把套索截进图片
        InkCanvas.ClearSelection();
        var bmp = await CaptureRegionBitmapAsync(rect);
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

    private async void BtnLassoSaveStickerWithBg_Click(object sender, RoutedEventArgs e)
    {
        Rect rect = InkCanvas.ActiveLassoScreenBounds;
        if (rect.IsEmpty) return;

        InkCanvas.ClearSelection();
        var bmp = await CaptureRegionBitmapAsync(rect);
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
        CloseAllPopovers(immediate: show);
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
        return ThemedMessageBox.Show(this, message, "删除贴纸", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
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

        if (!string.IsNullOrWhiteSpace(_editingStickerFolder) && !folders.Contains(_editingStickerFolder))
            CloseStickerFolderEditBar();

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
                FontSize = 11.5,
                ToolTip = "点击切换 · 长按或右键可改名/删除贴纸夹"
            };
            string captured = folder;
            var folderHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
            bool folderHoldFired = false;
            Point folderPressPos = default;

            folderHoldTimer.Tick += (_, _) =>
            {
                folderHoldTimer.Stop();
                folderHoldFired = true;
                BeginEditStickerFolder(captured);
            };

            tab.PreviewMouseLeftButtonDown += (_, me) =>
            {
                folderHoldFired = false;
                folderPressPos = me.GetPosition(tab);
                folderHoldTimer.Start();
            };
            tab.PreviewMouseMove += (_, me) =>
            {
                if (!folderHoldTimer.IsEnabled) return;
                Point cur = me.GetPosition(tab);
                if (Math.Abs(cur.X - folderPressPos.X) > 10 || Math.Abs(cur.Y - folderPressPos.Y) > 10)
                    folderHoldTimer.Stop();
            };
            tab.PreviewMouseLeftButtonUp += (_, _) => folderHoldTimer.Stop();
            tab.MouseLeave += (_, _) => folderHoldTimer.Stop();
            tab.MouseRightButtonUp += (_, re) =>
            {
                folderHoldTimer.Stop();
                BeginEditStickerFolder(captured);
                re.Handled = true;
            };
            tab.Click += (_, _) =>
            {
                folderHoldTimer.Stop();
                if (folderHoldFired)
                {
                    folderHoldFired = false;
                    tab.IsChecked = string.Equals(captured, _activeStickerFolder, StringComparison.OrdinalIgnoreCase);
                    return;
                }
                CloseStickerFolderEditBar();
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
        CloseStickerFolderEditBar();
        _activeStickerFolder = created;
        NewStickerFolderBox.Text = string.Empty;
        RefreshStickerPopover();
        ShowToast($"已创建贴纸夹「{created}」");
    }

    private void BeginEditStickerFolder(string folder)
    {
        _editingStickerFolder = folder;
        _activeStickerFolder = folder;
        StickerFolderEditBar.Visibility = Visibility.Visible;
        RenameStickerFolderBox.Text = folder;
        BtnDeleteStickerFolder.IsEnabled = StickerLibraryService.GetFolders().Count > 1;
        RenameStickerFolderBox.Focus();
        RenameStickerFolderBox.SelectAll();
    }

    private void CloseStickerFolderEditBar()
    {
        _editingStickerFolder = null;
        if (StickerFolderEditBar != null)
            StickerFolderEditBar.Visibility = Visibility.Collapsed;
    }

    private void BtnCancelStickerFolderEdit_Click(object sender, RoutedEventArgs e)
    {
        CloseStickerFolderEditBar();
    }

    private void RenameStickerFolderBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitRenameStickerFolder();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseStickerFolderEditBar();
        }
    }

    private void BtnRenameStickerFolderConfirm_Click(object sender, RoutedEventArgs e)
    {
        CommitRenameStickerFolder();
    }

    private void CommitRenameStickerFolder()
    {
        if (string.IsNullOrWhiteSpace(_editingStickerFolder))
            return;

        string oldName = _editingStickerFolder;
        string rawNew = RenameStickerFolderBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawNew))
        {
            ShowToast("贴纸夹名称不能为空");
            return;
        }

        string? renamed = StickerLibraryService.RenameFolder(oldName, rawNew);
        if (string.IsNullOrWhiteSpace(renamed))
        {
            ShowToast("改名失败：名称无效或已存在同名贴纸夹");
            return;
        }

        _activeStickerFolder = renamed;
        CloseStickerFolderEditBar();
        RefreshStickerPopover();
        ShowToast($"已重命名为「{renamed}」");
    }

    private void BtnDeleteStickerFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_editingStickerFolder))
            return;

        string target = _editingStickerFolder;
        var folders = StickerLibraryService.GetFolders();
        if (folders.Count <= 1)
        {
            ShowToast("至少保留一个贴纸夹");
            return;
        }

        int count = StickerLibraryService.GetStickers(target).Count;
        string msg = count > 0
            ? $"确定要删除贴纸夹「{target}」及其中的 {count} 张贴纸吗？"
            : $"确定要删除贴纸夹「{target}」吗？";
        if (!ConfirmDeleteSticker(msg))
            return;

        if (StickerLibraryService.DeleteFolder(target))
        {
            CloseStickerFolderEditBar();
            var remaining = StickerLibraryService.GetFolders();
            if (remaining.Count > 0)
                _activeStickerFolder = remaining[0];
            RefreshStickerPopover();
            ShowToast($"已删除贴纸夹「{target}」");
        }
        else
        {
            ShowToast("删除贴纸夹失败");
        }
    }

    private void PlaceStickerOnCanvas(string filePath)
    {
        var bmp = StickerLibraryService.LoadBitmap(filePath);
        if (bmp == null) return;
        PlaceStickerAsStroke(bmp, useOriginalSize: true);
        ShowToast("已放置贴纸（本质为笔划，可用套索圈选移动、点击编辑缩放/旋转/删除）");
    }

    private void PlaceStickerAsStroke(BitmapSource bmp, bool useOriginalSize = true, double offsetDelta = 0.0)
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
            double fit = Math.Min(1.0, Math.Min((screenW * 0.92) / Math.Max(1.0, w), (screenH * 0.88) / Math.Max(1.0, h)));
            w = Math.Max(32, w * fit);
            h = Math.Max(32, h * fit);
        }

        double z = Math.Clamp(InkCanvas.ZoomFactor, 0.40, SeewoInkCanvas.MaxZoomFactor);
        double logicalW = w / z;
        double logicalH = h / z;
        double centerScreenX = screenW * 0.5 + offsetDelta;
        double centerScreenY = screenH * 0.46 + offsetDelta;
        double logicalLeft = (centerScreenX - InkCanvas.CurrentPage.PanOffset.X) / z - logicalW * 0.5;
        double logicalTop = (centerScreenY - InkCanvas.CurrentPage.PanOffset.Y) / z - logicalH * 0.5;

        InkCanvas.AddStickerStroke(bmp, new Rect(logicalLeft, logicalTop, logicalW, logicalH));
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

        var scaleTrans = new ScaleTransform(1.0, 1.0);
        var rot = new RotateTransform(0);
        var tg = new TransformGroup();
        tg.Children.Add(scaleTrans);
        tg.Children.Add(rot);

        var hostGrid = new Grid
        {
            Width = w,
            Height = h,
            IsManipulationEnabled = true,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = tg
        };
        TouchNumericDrag.DisableSystemTouchInterference(hostGrid);

        var stickerBorder = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = withFrame ? new SolidColorBrush(Color.FromArgb(140, 56, 189, 248)) : null,
            BorderThickness = withFrame ? new Thickness(1.2) : new Thickness(0),
            CornerRadius = withFrame ? new CornerRadius(6) : new CornerRadius(0),
            Cursor = Cursors.SizeAll,
            ToolTip = "单指拖动 / 双指捏合缩放旋转 / 长按复制或删除",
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

        // 左上角蓝色复制角标（长按晃动时显示）
        var dupBadge = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-8, -8, 0, 0),
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed,
            ToolTip = "复制一份此贴纸",
            Child = new TextBlock
            {
                Text = "+",
                Foreground = Brushes.White,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -2, 0, 0)
            }
        };
        dupBadge.MouseLeftButtonDown += (_, ev) =>
        {
            PlaceBitmapOnCanvas(bmp, useOriginalSize, withFrame, offsetDelta: 28.0);
            ShowToast("已复制贴纸");
            ev.Handled = true;
        };
        hostGrid.Children.Add(dupBadge);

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
            dupBadge.Visibility = Visibility.Visible;
            closeBadge.Visibility = Visibility.Visible;
            StartJiggleAnimation(rot);
        };

        // 双指触控捏合缩放 + 双指扭转旋转 + 平移
        hostGrid.ManipulationStarting += (_, mArgs) =>
        {
            mArgs.ManipulationContainer = StickerOverlayCanvas;
            mArgs.Mode = ManipulationModes.Scale | ManipulationModes.Rotate | ManipulationModes.Translate;
            mArgs.Handled = true;
        };
        hostGrid.ManipulationDelta += (_, mArgs) =>
        {
            if (mArgs.Manipulators.Count() < 2)
                return;
            holdTimer.Stop();
            _draggingSticker = null;
            var d = mArgs.DeltaManipulation;
            double sFactor = (d.Scale.X + d.Scale.Y) * 0.5;
            double nextScale = Math.Clamp(scaleTrans.ScaleX * sFactor, 0.25, 9.0);
            scaleTrans.ScaleX = nextScale;
            scaleTrans.ScaleY = nextScale;
            rot.Angle += d.Rotation;
            Canvas.SetLeft(hostGrid, Canvas.GetLeft(hostGrid) + d.Translation.X);
            Canvas.SetTop(hostGrid, Canvas.GetTop(hostGrid) + d.Translation.Y);
            mArgs.Handled = true;
        };

        stickerBorder.MouseLeftButtonDown += (s, args) =>
        {
            if (isJiggling)
            {
                isJiggling = false;
                dupBadge.Visibility = Visibility.Collapsed;
                closeBadge.Visibility = Visibility.Collapsed;
                StopJiggleAnimation(rot);
            }
            // 点击自动置顶
            StickerOverlayCanvas.Children.Remove(hostGrid);
            StickerOverlayCanvas.Children.Add(hostGrid);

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
        InkCanvas.ClearStickerStrokes();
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

    private void BtnOpenFlipClock_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_flipClockWindow != null && _flipClockWindow.IsLoaded)
        {
            _flipClockWindow.Activate();
            return;
        }
        _flipClockWindow = new FlipClockWindow { Owner = this };
        _flipClockWindow.Closed += (_, _) => _flipClockWindow = null;
        _flipClockWindow.Show();
    }

    private void BtnOpenScoreboard_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_scoreboardWindow != null && _scoreboardWindow.IsLoaded)
        {
            _scoreboardWindow.Activate();
            return;
        }
        _scoreboardWindow = new ScoreboardWindow { Owner = this };
        _scoreboardWindow.Closed += (_, _) => _scoreboardWindow = null;
        _scoreboardWindow.Show();
    }

    private double _curtainLeftFrac;
    private double _curtainTopFrac;
    private double _curtainRightFrac = 1.0;
    private double _curtainBottomFrac = 1.0;
    private string? _curtainDragMode;
    private FrameworkElement? _curtainDragElement;
    private Point _curtainDragStart;
    private double _curtainStartL;
    private double _curtainStartT;
    private double _curtainStartR;
    private double _curtainStartB;

    private void BtnToggleCurtain_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        bool show = CurtainLayer.Visibility != Visibility.Visible;
        if (show)
        {
            _curtainLeftFrac = 0.0;
            _curtainTopFrac = 0.0;
            _curtainRightFrac = 1.0;
            _curtainBottomFrac = 1.0;
            CurtainLayer.Visibility = Visibility.Visible;
            UpdateCurtainLayout();
            ShowToast("已开启课堂遮屏幕布：拖动四边拉手逐步展开");
        }
        else
        {
            CurtainLayer.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnCloseCurtain_Click(object sender, RoutedEventArgs e)
    {
        CurtainLayer.Visibility = Visibility.Collapsed;
    }

    private void BtnCurtainReset_Click(object sender, RoutedEventArgs e)
    {
        _curtainLeftFrac = 0.0;
        _curtainTopFrac = 0.0;
        _curtainRightFrac = 1.0;
        _curtainBottomFrac = 1.0;
        UpdateCurtainLayout();
    }

    private void BtnCurtainHalf_Click(object sender, RoutedEventArgs e)
    {
        _curtainLeftFrac = 0.0;
        _curtainTopFrac = 0.5;
        _curtainRightFrac = 1.0;
        _curtainBottomFrac = 1.0;
        UpdateCurtainLayout();
    }

    private void CurtainLayer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CurtainLayer.Visibility == Visibility.Visible)
            UpdateCurtainLayout();
    }

    private void UpdateCurtainLayout()
    {
        double cw = CurtainCanvas.ActualWidth > 0
            ? CurtainCanvas.ActualWidth
            : (ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
        double ch = CurtainCanvas.ActualHeight > 0
            ? CurtainCanvas.ActualHeight
            : (ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight);

        double left = Math.Clamp(_curtainLeftFrac, 0.0, 0.92) * cw;
        double top = Math.Clamp(_curtainTopFrac, 0.0, 0.92) * ch;
        double right = Math.Clamp(_curtainRightFrac, 0.08, 1.0) * cw;
        double bottom = Math.Clamp(_curtainBottomFrac, 0.08, 1.0) * ch;

        double w = Math.Max(140.0, right - left);
        double h = Math.Max(120.0, bottom - top);
        if (left + w > cw) left = Math.Max(0.0, cw - w);
        if (top + h > ch) top = Math.Max(0.0, ch - h);

        Canvas.SetLeft(CurtainSheet, left);
        Canvas.SetTop(CurtainSheet, top);
        CurtainSheet.Width = Math.Min(cw, w);
        CurtainSheet.Height = Math.Min(ch, h);
    }

    private void Curtain_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not string mode)
            return;

        double cw = CurtainCanvas.ActualWidth > 0 ? CurtainCanvas.ActualWidth : ActualWidth;
        double ch = CurtainCanvas.ActualHeight > 0 ? CurtainCanvas.ActualHeight : ActualHeight;
        if (cw <= 0 || ch <= 0)
            return;

        _curtainDragMode = mode;
        _curtainDragElement = el;
        _curtainDragStart = e.GetPosition(CurtainCanvas);
        _curtainStartL = Canvas.GetLeft(CurtainSheet);
        _curtainStartT = Canvas.GetTop(CurtainSheet);
        _curtainStartR = _curtainStartL + CurtainSheet.Width;
        _curtainStartB = _curtainStartT + CurtainSheet.Height;
        el.CaptureMouse();
        e.Handled = true;
    }

    private void Curtain_MouseMove(object sender, MouseEventArgs e)
    {
        if (string.IsNullOrEmpty(_curtainDragMode))
            return;

        double cw = CurtainCanvas.ActualWidth > 0 ? CurtainCanvas.ActualWidth : ActualWidth;
        double ch = CurtainCanvas.ActualHeight > 0 ? CurtainCanvas.ActualHeight : ActualHeight;
        if (cw <= 0 || ch <= 0)
            return;

        Point pos = e.GetPosition(CurtainCanvas);
        double dx = pos.X - _curtainDragStart.X;
        double dy = pos.Y - _curtainDragStart.Y;
        const double minW = 140.0;
        const double minH = 120.0;

        switch (_curtainDragMode)
        {
            case "Left":
            {
                double newL = Math.Clamp(_curtainStartL + dx, 0.0, Math.Max(0.0, _curtainStartR - minW));
                _curtainLeftFrac = newL / cw;
                break;
            }
            case "Right":
            {
                double newR = Math.Clamp(_curtainStartR + dx, Math.Min(cw, _curtainStartL + minW), cw);
                _curtainRightFrac = newR / cw;
                break;
            }
            case "Top":
            {
                double newT = Math.Clamp(_curtainStartT + dy, 0.0, Math.Max(0.0, _curtainStartB - minH));
                _curtainTopFrac = newT / ch;
                break;
            }
            case "Bottom":
            {
                double newB = Math.Clamp(_curtainStartB + dy, Math.Min(ch, _curtainStartT + minH), ch);
                _curtainBottomFrac = newB / ch;
                break;
            }
            case "Move":
            {
                double w = _curtainStartR - _curtainStartL;
                double h = _curtainStartB - _curtainStartT;
                double newL = Math.Clamp(_curtainStartL + dx, 0.0, Math.Max(0.0, cw - w));
                double newT = Math.Clamp(_curtainStartT + dy, 0.0, Math.Max(0.0, ch - h));
                _curtainLeftFrac = newL / cw;
                _curtainRightFrac = (newL + w) / cw;
                _curtainTopFrac = newT / ch;
                _curtainBottomFrac = (newT + h) / ch;
                break;
            }
        }

        UpdateCurtainLayout();
        e.Handled = true;
    }

    private void Curtain_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrEmpty(_curtainDragMode))
            return;

        _curtainDragMode = null;
        _curtainDragElement?.ReleaseMouseCapture();
        _curtainDragElement = null;
        e.Handled = true;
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

    private void BtnSpotlightMode_Click(object sender, RoutedEventArgs e)
    {
        _isSpotlightBarMode = !_isSpotlightBarMode;
        BtnSpotlightMode.Content = _isSpotlightBarMode ? "切换圆形" : "切换阅读条";
        UpdateSpotlightMask();
    }

    private void BtnSpotlightSmaller_Click(object sender, RoutedEventArgs e)
    {
        _spotlightRadius = Math.Clamp(_spotlightRadius - 24, 55, 520);
        UpdateSpotlightMask();
    }

    private void BtnSpotlightLarger_Click(object sender, RoutedEventArgs e)
    {
        _spotlightRadius = Math.Clamp(_spotlightRadius + 24, 55, 520);
        UpdateSpotlightMask();
    }

    private void BtnSpotlightDim_Click(object sender, RoutedEventArgs e)
    {
        _spotlightDimLevel = (_spotlightDimLevel + 1) % 3;
        (byte alpha, string name) = _spotlightDimLevel switch
        {
            0 => ((byte)140, "暗度：柔和"),
            2 => ((byte)236, "暗度：全暗"),
            _ => ((byte)186, "暗度：标准")
        };
        SpotlightMaskPath.Fill = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
        BtnSpotlightDim.Content = name;
    }

    private void Spotlight_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
    {
        e.ManipulationContainer = SpotlightLayer;
        e.Mode = ManipulationModes.Scale | ManipulationModes.Translate;
        e.Handled = true;
    }

    private void Spotlight_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
    {
        if (e.Manipulators.Count() >= 2)
        {
            _isSpotlightDragging = false;
            double s = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) * 0.5;
            _spotlightRadius = Math.Clamp(_spotlightRadius * s, 55, 520);
            _spotlightCenter += e.DeltaManipulation.Translation;
            UpdateSpotlightMask();
            e.Handled = true;
        }
    }

    private void Spotlight_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            // 点击顶部工具条按钮时不移动聚光中心
            for (DependencyObject? cur = dep; cur != null && cur != SpotlightLayer;
                 cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                     ? VisualTreeHelper.GetParent(cur)
                     : LogicalTreeHelper.GetParent(cur))
            {
                if (cur is Button) return;
            }
        }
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
        _spotlightRadius = Math.Clamp(_spotlightRadius + (e.Delta > 0 ? 18 : -18), 55, 520);
        UpdateSpotlightMask();
    }

    private void UpdateSpotlightMask()
    {
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        var full = new RectangleGeometry(new Rect(0, 0, w, h));
        Geometry hole;
        if (_isSpotlightBarMode)
        {
            // 矩形阅读条模式：横向铺宽方便逐行精读课文/英语长难句
            double barH = Math.Clamp(_spotlightRadius * 0.72, 42, 320);
            double barW = Math.Max(320, w - 120);
            double left = Math.Clamp(_spotlightCenter.X - barW * 0.5, 24, Math.Max(24, w - barW - 24));
            double top = Math.Clamp(_spotlightCenter.Y - barH * 0.5, 16, Math.Max(16, h - barH - 16));
            hole = new RectangleGeometry(new Rect(left, top, barW, barH), 14, 14);
        }
        else
        {
            hole = new EllipseGeometry(_spotlightCenter, _spotlightRadius, _spotlightRadius);
        }
        var combined = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
        combined.Freeze();
        SpotlightMaskPath.Data = combined;
    }

    private void BtnOpenRuler_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        GeometryOverlay.ToggleRuler(new Point(w * 0.5, h * 0.48));
        if (GeometryOverlay.IsRulerVisible && InkCanvas.ToolMode == ToolMode.Cursor)
            ApplyToolMode(ToolMode.Pen);
        ShowToast(GeometryOverlay.IsRulerVisible
            ? "已开启教学直尺：靠近上下尺边自动磁吸画直线，支持双指旋转缩放"
            : "已收起教学直尺");
    }

    private void BtnOpenProtractor_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        GeometryOverlay.ToggleProtractor(new Point(w * 0.5, h * 0.54));
        if (GeometryOverlay.IsProtractorVisible && InkCanvas.ToolMode == ToolMode.Cursor)
            ApplyToolMode(ToolMode.Pen);
        ShowToast(GeometryOverlay.IsProtractorVisible
            ? "已开启 180° 量角器：拖动橙色圆点测角，靠近圆弧自动磁吸画标准圆弧"
            : "已收起量角器");
    }

    private void BtnOpenCompass_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        GeometryOverlay.ToggleCompass(new Point(w * 0.5, h * 0.48));
        ShowToast(GeometryOverlay.IsCompassVisible
            ? "已开启圆规：拖动针脚定圆心，拉蓝点调半径，拖绿笔尖旋转画弧/整圆"
            : "已收起圆规");
    }

    private void BtnOpenSetSquare_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        GeometryOverlay.ToggleSetSquare(new Point(w * 0.42, h * 0.62));
        if (GeometryOverlay.IsSetSquareVisible && InkCanvas.ToolMode == ToolMode.Cursor)
            ApplyToolMode(ToolMode.Pen);
        ShowToast(GeometryOverlay.IsSetSquareVisible
            ? "已开启三角板：点击板面按钮可切换 45° / 30°60°，三边均支持磁吸画线"
            : "已收起三角板");
    }

    private void BtnToggleTouchWings_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        bool nextOn = _settings.TouchWingMode == TouchWingPlacementMode.None;
        _settings.TouchWingMode = nextOn ? TouchWingPlacementMode.Both : TouchWingPlacementMode.None;
        _settings.EnableDualSideTouchWings = nextOn;
        SettingsPersistence.Save(_settings);
        UpdateTouchWingsVisibility();
        ShowToast(nextOn
            ? "已开启左右双侧触控翼栏（可在设置中切换单侧/双侧/关闭）"
            : "已隐藏触控翼栏");
    }

    private void UpdateTouchWingsVisibility()
    {
        bool mediaActive = _isWhiteboardMode && (_hasPdfLoaded || _hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived));
        bool canShow = FloatingBall.Visibility != Visibility.Visible && !mediaActive;
        var mode = _settings.TouchWingMode;
        LeftTouchWing.Visibility = (canShow && (mode == TouchWingPlacementMode.LeftOnly || mode == TouchWingPlacementMode.Both))
            ? Visibility.Visible
            : Visibility.Collapsed;
        RightTouchWing.Visibility = (canShow && (mode == TouchWingPlacementMode.RightOnly || mode == TouchWingPlacementMode.Both))
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToolsWingsLabel.Text = mode != TouchWingPlacementMode.None ? "关闭翼栏" : "触控翼栏";
        UpdateSideWingOffsets();
    }

    private void WingPen_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        ApplyToolMode(ToolMode.Pen);
    }

    private void WingPrev_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (!_isWhiteboardMode && _isPptActive)
            _pptSync.PreviousSlide();
        else if (_isWhiteboardMode && _hasPdfLoaded)
            BtnPdfPrev_Click(sender, e);
        else if (_isWhiteboardMode && _isA4ScrollMode)
            BtnA4Prev_Click(sender, e);
        else if (_isWhiteboardMode)
            BtnPrevPage_Click(sender, e);
        else
            ShowToast("当前处于桌面批注模式（开启 PPT 放映或切到白板可翻页）");
    }

    private void WingNext_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (!_isWhiteboardMode && _isPptActive)
            _pptSync.NextSlide();
        else if (_isWhiteboardMode && _hasPdfLoaded)
            BtnPdfNext_Click(sender, e);
        else if (_isWhiteboardMode && _isA4ScrollMode)
            BtnA4Next_Click(sender, e);
        else if (_isWhiteboardMode)
            BtnNextPage_Click(sender, e);
        else
            ShowToast("当前处于桌面批注模式（开启 PPT 放映或切到白板可翻页）");
    }

    private void BtnOpenTouchKeyboard_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (!TouchNumericDrag.ShowTouchKeyboard())
            ShowToast("未能唤起系统屏幕键盘，请检查系统触摸键盘服务");
    }

    private void BtnOpenFunctionPlot_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        bool hasAxes = InkCanvas.HasAnyAxesOnCurrentPage;
        var dlg = new FunctionPlotWindow(InkCanvas.PenColor, InkCanvas.PenThickness, hasAxes)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true)
        {
            if (dlg.MergeIntoExistingAxes && InkCanvas.HasAnyAxesOnCurrentPage)
            {
                if (InkCanvas.ToolMode == ToolMode.Cursor)
                    ApplyToolMode(ToolMode.Pen);
                InkCanvas.BeginPickAxesOriginForFunction(
                    targetAxes => dlg.BuildMergedFunctionStroke(targetAxes),
                    dlg.Expression);
                return;
            }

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

    private bool _chemLabExitHooked;

    private void EnsureChemLabExitHooked()
    {
        if (_chemLabExitHooked) return;
        _chemLabExitHooked = true;
        ChemLabHostService.Instance.Exited += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                ChemLabBar.Visibility = Visibility.Collapsed;
                ToolsChemLabLabel.Text = "化学实验";
            });
        };
    }

    private void BtnOpenChemLab_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (ChemLabHostService.Instance.IsRunning)
            StopChemLab();
        else
            StartChemLab("元素实验室.html");
    }

    private void StartChemLab(string entryFile)
    {
        EnsureChemLabExitHooked();
        var (ok, msg) = ChemLabHostService.Instance.Start(entryFile);
        if (!ok)
        {
            ShowToast(msg);
            return;
        }

        SetWhiteboardMode(false);
        ApplyToolMode(ToolMode.Cursor);
        ChemLabBar.Visibility = Visibility.Visible;
        ToolsChemLabLabel.Text = "关实验室";

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        WebRtcReceiverHost.EnsureWindowAboveReceiver(hwnd);
        _ = Task.Run(async () =>
        {
            await Task.Delay(600).ConfigureAwait(false);
            if (!ChemLabHostService.Instance.IsRunning) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (ChemLabHostService.Instance.IsRunning)
                    WebRtcReceiverHost.EnsureWindowAboveReceiver(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            });
        });

        ShowToast("化学实验室已打开：当前为鼠标操作模式，点工具栏画笔即可在实验上直接批注");
    }

    private void StopChemLab()
    {
        ChemLabHostService.Instance.Stop();
        ChemLabBar.Visibility = Visibility.Collapsed;
        ToolsChemLabLabel.Text = "化学实验";
        ShowToast("已关闭化学实验室");
    }

    private void BtnChemLabAnnotate_Click(object sender, RoutedEventArgs e)
    {
        ApplyToolMode(ToolMode.Pen);
        ShowToast("已切到批注模式，可在实验画面上直接书写");
    }

    private void BtnChemLabInteract_Click(object sender, RoutedEventArgs e)
    {
        ApplyToolMode(ToolMode.Cursor);
        ShowToast("已切到操作模式，可点击和拖拽实验器材");
    }

    private void BtnChemLabFree_Click(object sender, RoutedEventArgs e)
    {
        StartChemLab("free.html");
    }

    private void BtnCloseChemLab_Click(object sender, RoutedEventArgs e)
    {
        StopChemLab();
    }
}

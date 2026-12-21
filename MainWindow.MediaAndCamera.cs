using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
    private bool _isWebRtcDirectActive;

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
        SyncBgPopoverGridButtons();
    }

    private void SyncBgPopoverGridButtons()
    {
        string current = _settings.WhiteboardGridStyle.ToString();
        foreach (var child in BgGridStylePanel.Children)
        {
            if (child is System.Windows.Controls.Primitives.ToggleButton tb && tb.Tag is string tag)
                tb.IsChecked = string.Equals(tag, current, StringComparison.Ordinal);
        }
    }

    private void BgGridStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton btn &&
            btn.Tag is string tag &&
            Enum.TryParse<WhiteboardGridStyle>(tag, out var style))
        {
            _settings.WhiteboardGridStyle = style;
            _isGridVisible = style != WhiteboardGridStyle.None;
            BtnGridToggle.IsChecked = _isGridVisible;
            SettingsPersistence.Save(_settings);
            GridOverlay.Visibility = _isGridVisible ? Visibility.Visible : Visibility.Collapsed;
            if (_isGridVisible)
            {
                SetWhiteboardMode(true);
                RedrawTeachingGrid();
            }
            else
            {
                GridOverlay.Children.Clear();
                GridOverlay.Background = null;
                _activeGridTileBrush = null;
                _crossAxisXLine = null;
                _crossAxisYLine = null;
            }
            SyncBgPopoverGridButtons();
        }
    }

    private void BgGridColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            _settings.WhiteboardGridColorHex = hex;
            SettingsPersistence.Save(_settings);
            if (_isGridVisible)
                RedrawTeachingGrid();
            ShowToast(string.IsNullOrEmpty(hex) ? "底纹颜色已设为自动对比" : "已应用自定义底纹颜色");
        }
    }

    private void BtnCustomGridColor_Click(object sender, RoutedEventArgs e)
    {
        Color initial = Color.FromRgb(148, 163, 184);
        if (!string.IsNullOrWhiteSpace(_settings.WhiteboardGridColorHex))
        {
            try { initial = (Color)ColorConverter.ConvertFromString(_settings.WhiteboardGridColorHex); }
            catch { }
        }
        var picker = new ColorPickerWindow(initial) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            var c = picker.SelectedColor;
            _settings.WhiteboardGridColorHex = $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
            SettingsPersistence.Save(_settings);
            if (_isGridVisible)
                RedrawTeachingGrid();
            ShowToast("已应用自定义底纹颜色");
        }
    }

    private DrawingBrush? _activeGridTileBrush;
    private readonly MatrixTransform _gridBrushTransform = new();
    private System.Windows.Shapes.Line? _crossAxisXLine;
    private System.Windows.Shapes.Line? _crossAxisYLine;

    private void UpdateGridViewportTransform()
    {
        if (GridOverlay.Visibility != Visibility.Visible)
            return;

        double z = Math.Clamp(InkCanvas.CurrentPage.ZoomFactor, 0.40, SeewoInkCanvas.MaxZoomFactor);
        Vector offset = InkCanvas.CurrentPage.PanOffset;
        Matrix m = Matrix.Identity;
        m.Scale(z, z);
        m.Translate(offset.X, offset.Y);
        _gridBrushTransform.Matrix = m;

        if (_settings.WhiteboardGridStyle == WhiteboardGridStyle.Cross &&
            _crossAxisXLine != null && _crossAxisYLine != null)
        {
            double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            double cx = w * 0.5 * z + offset.X;
            double cy = h * 0.5 * z + offset.Y;
            _crossAxisXLine.X1 = 0;
            _crossAxisXLine.X2 = w;
            _crossAxisXLine.Y1 = cy;
            _crossAxisXLine.Y2 = cy;
            _crossAxisYLine.X1 = cx;
            _crossAxisYLine.X2 = cx;
            _crossAxisYLine.Y1 = 0;
            _crossAxisYLine.Y2 = h;
        }
    }

    private void RedrawTeachingGrid()
    {
        GridOverlay.Children.Clear();
        GridOverlay.Background = null;
        _activeGridTileBrush = null;
        _crossAxisXLine = null;
        _crossAxisYLine = null;

        // GridOverlay 始终保持 1:1 全屏覆盖，缩放与平移全部交由无限平铺 DrawingBrush.Transform 处理
        GridScaleTransform.ScaleX = 1.0;
        GridScaleTransform.ScaleY = 1.0;
        GridPanTransform.X = 0.0;
        GridPanTransform.Y = 0.0;

        if (_settings.WhiteboardGridStyle == WhiteboardGridStyle.None)
            return;

        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double step = Math.Clamp(_settings.WhiteboardGridSpacing, 24.0, 96.0);
        byte alpha = (byte)Math.Clamp(_settings.WhiteboardGridOpacity * 255, 18, 175);

        Color bg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);
        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        bool isLight = luma > 155;
        Color ink = isLight ? Color.FromArgb(alpha, 30, 41, 59) : Color.FromArgb(alpha, 255, 255, 255);
        if (!string.IsNullOrWhiteSpace(_settings.WhiteboardGridColorHex))
        {
            try
            {
                var custom = (Color)ColorConverter.ConvertFromString(_settings.WhiteboardGridColorHex);
                ink = Color.FromArgb(alpha, custom.R, custom.G, custom.B);
            }
            catch { }
        }
        var lineBrush = new SolidColorBrush(ink);
        lineBrush.Freeze();

        var tileDrawing = new DrawingGroup();
        double tileW = step;
        double tileH = step;

        using (var dc = tileDrawing.Open())
        {
            switch (_settings.WhiteboardGridStyle)
            {
                case WhiteboardGridStyle.Grid:
                {
                    var pen = new Pen(lineBrush, 1.0);
                    pen.Freeze();
                    dc.DrawLine(pen, new Point(0, 0), new Point(step, 0));
                    dc.DrawLine(pen, new Point(0, 0), new Point(0, step));
                    break;
                }

                case WhiteboardGridStyle.Ruled:
                {
                    var pen = new Pen(lineBrush, 1.0);
                    pen.Freeze();
                    dc.DrawLine(pen, new Point(0, 0), new Point(step, 0));
                    break;
                }

                case WhiteboardGridStyle.Dot:
                {
                    double c = step * 0.5;
                    dc.DrawEllipse(lineBrush, null, new Point(c, c), 1.45, 1.45);
                    break;
                }

                case WhiteboardGridStyle.Cross:
                {
                    var minorPen = new Pen(lineBrush, 0.85);
                    minorPen.Freeze();
                    dc.DrawLine(minorPen, new Point(0, 0), new Point(step, 0));
                    dc.DrawLine(minorPen, new Point(0, 0), new Point(0, step));

                    var axisBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Min(230, alpha + 75), ink.R, ink.G, ink.B));
                    axisBrush.Freeze();
                    _crossAxisXLine = new System.Windows.Shapes.Line { Stroke = axisBrush, StrokeThickness = 1.9 };
                    _crossAxisYLine = new System.Windows.Shapes.Line { Stroke = axisBrush, StrokeThickness = 1.9 };
                    GridOverlay.Children.Add(_crossAxisXLine);
                    GridOverlay.Children.Add(_crossAxisYLine);
                    break;
                }

                case WhiteboardGridStyle.TianZiGe:
                case WhiteboardGridStyle.MiZiGe:
                {
                    bool isMiZi = _settings.WhiteboardGridStyle == WhiteboardGridStyle.MiZiGe;
                    double cell = Math.Clamp(step * 2.25, 76.0, 176.0);
                    tileW = cell;
                    tileH = cell;

                    var outerBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Min(225, alpha + 45), ink.R, ink.G, ink.B));
                    outerBrush.Freeze();
                    var innerBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Max(20, (int)(alpha * 0.72)), ink.R, ink.G, ink.B));
                    innerBrush.Freeze();

                    var outerPen = new Pen(outerBrush, 1.45);
                    outerPen.Freeze();
                    var innerPen = new Pen(innerBrush, 0.95)
                    {
                        DashStyle = new DashStyle([5.0, 4.0], 0)
                    };
                    innerPen.Freeze();

                    dc.DrawLine(outerPen, new Point(0, 0), new Point(cell, 0));
                    dc.DrawLine(outerPen, new Point(0, 0), new Point(0, cell));
                    dc.DrawLine(innerPen, new Point(cell * 0.5, 0), new Point(cell * 0.5, cell));
                    dc.DrawLine(innerPen, new Point(0, cell * 0.5), new Point(cell, cell * 0.5));
                    if (isMiZi)
                    {
                        dc.DrawLine(innerPen, new Point(0, 0), new Point(cell, cell));
                        dc.DrawLine(innerPen, new Point(cell, 0), new Point(0, cell));
                    }
                    break;
                }

                case WhiteboardGridStyle.FourLineThreeGrid:
                {
                    double band = Math.Clamp(step * 0.42, 14.0, 32.0);
                    double staffH = band * 3.0;
                    double staffPitch = staffH + Math.Clamp(band * 1.6, 22.0, 56.0);
                    tileW = step;
                    tileH = staffPitch;

                    var baseLineBrush = new SolidColorBrush(Color.FromArgb(
                        (byte)Math.Min(230, alpha + 55),
                        isLight ? (byte)220 : (byte)251,
                        isLight ? (byte)38 : (byte)113,
                        isLight ? (byte)38 : (byte)133));
                    baseLineBrush.Freeze();
                    var middleFill = new SolidColorBrush(Color.FromArgb((byte)Math.Max(10, (int)(alpha * 0.16)), ink.R, ink.G, ink.B));
                    middleFill.Freeze();

                    var mainPen = new Pen(lineBrush, 1.05);
                    mainPen.Freeze();
                    var thirdPen = new Pen(baseLineBrush, 1.45);
                    thirdPen.Freeze();

                    dc.DrawRectangle(middleFill, null, new Rect(0, band, tileW, band));
                    dc.DrawLine(mainPen, new Point(0, 0), new Point(tileW, 0));
                    dc.DrawLine(mainPen, new Point(0, band), new Point(tileW, band));
                    dc.DrawLine(thirdPen, new Point(0, band * 2.0), new Point(tileW, band * 2.0));
                    dc.DrawLine(mainPen, new Point(0, band * 3.0), new Point(tileW, band * 3.0));
                    break;
                }

                case WhiteboardGridStyle.MusicStaff:
                {
                    double lineGap = Math.Clamp(step * 0.25, 8.0, 18.0);
                    double staffH = lineGap * 4.0;
                    double staffPitch = staffH + Math.Clamp(lineGap * 5.2, 46.0, 96.0);
                    double barSpan = Math.Max(180.0, w / 4.0);
                    tileW = barSpan;
                    tileH = staffPitch;

                    var pen = new Pen(lineBrush, 1.15);
                    pen.Freeze();
                    for (int i = 0; i < 5; i++)
                    {
                        double ly = i * lineGap;
                        dc.DrawLine(pen, new Point(0, ly), new Point(tileW, ly));
                    }
                    dc.DrawLine(pen, new Point(0, 0), new Point(0, staffH));
                    break;
                }
            }
        }

        tileDrawing.ClipGeometry = new RectangleGeometry(new Rect(0, 0, tileW, tileH));
        tileDrawing.Freeze();

        _activeGridTileBrush = new DrawingBrush(tileDrawing)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, tileW, tileH),
            Stretch = Stretch.None,
            Transform = _gridBrushTransform
        };
        GridOverlay.Background = _activeGridTileBrush;
        UpdateGridViewportTransform();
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
            ThemedMessageBox.Show(this, $"无法加载视频背景：{ex.Message}", "视频加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            ThemedMessageBox.Show(this, $"无法加载图片背景：{ex.Message}", "图片加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                await Task.Run(() => _phoneCastServer.Start());
            }

            _hasPhoneCastActive = true;
            InkCanvas.IsPanAllowed = true;
            BtnPhoneCastDock.IsChecked = true;
            if (_phoneCastWindow == null || !_phoneCastWindow.IsLoaded)
            {
                _phoneCastServer.StreamMode = _settings.PhoneCastStreamMode;
                _phoneCastWindow = new PhoneCastWindow(_phoneCastServer, _settings) { Owner = this };
                _phoneCastWindow.WebRtcDirectModeChanged += (_, active) =>
                {
                    if (active)
                    {
                        _isWebRtcDirectActive = true;
                        SetWhiteboardMode(false);
                        CameraFeedImage.Visibility = Visibility.Collapsed;
                        MediaBackdropBorder.Visibility = Visibility.Collapsed;
                        CameraNameText.Text = "⚡ WebRTC 直连";
                        CameraNameTextRight.Text = "⚡ WebRTC 直连";
                        BtnCameraSwitch.Visibility = Visibility.Collapsed;
                        BtnCameraSwitchRight.Visibility = Visibility.Collapsed;
                        BtnCameraFormat.Visibility = Visibility.Collapsed;
                        BtnCameraFormatRight.Visibility = Visibility.Collapsed;
                        BtnPhoneQrReopen.Visibility = Visibility.Visible;
                        BtnPhoneQrReopenRight.Visibility = Visibility.Visible;
                        UpdateMediaSplitLayout();

                        void EnsureAbove()
                        {
                            if (!_isWebRtcDirectActive) return;
                            Topmost = true;
                            WebRtcReceiverHost.EnsureWindowAboveReceiver(new System.Windows.Interop.WindowInteropHelper(this).Handle);
                        }
                        EnsureAbove();
                        _ = Task.Delay(500).ContinueWith(_ => Dispatcher.BeginInvoke(EnsureAbove));
                        _ = Task.Delay(1500).ContinueWith(_ => Dispatcher.BeginInvoke(EnsureAbove));

                        ShowToast("WebRTC 极速直连已开启：工具栏已置顶，可直接透明批注");
                        SyncWebRtcReceiverView();
                    }
                    else
                    {
                        _isWebRtcDirectActive = false;
                        if (_hasPhoneCastActive)
                        {
                            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
                            CameraFeedImage.Visibility = Visibility.Visible;
                        }
                        UpdateMediaSplitLayout();
                    }
                };
                _phoneCastWindow.StopServiceRequested += (_, _) => StopPhoneCast();
                _phoneCastWindow.Closed += (_, _) =>
                {
                    _phoneCastWindow = null;
                    if (_hasPhoneCastActive && !_phoneCastFirstFrameReceived && !_isWebRtcDirectActive)
                        StopPhoneCast();
                };
                _phoneCastWindow.Show();
                _phoneCastWindow.EnsureInitialStreamModeReady();
            }
            else
            {
                _phoneCastWindow.Show();
                _phoneCastWindow.Activate();
                if (_settings.PhoneCastStreamMode == PhoneCastStreamMode.WebRtcDirect && !WebRtcReceiverHost.Instance.IsRunning)
                    _phoneCastWindow.EnsureInitialStreamModeReady();
            }
        }
        catch (Exception ex)
        {
            _hasPhoneCastActive = false;
            _isWebRtcDirectActive = false;
            BtnPhoneCastDock.IsChecked = false;
            ThemedMessageBox.Show(this, $"无法启动手机扫码服务：{ex.Message}", "手机无线传屏", MessageBoxButton.OK, MessageBoxImage.Warning);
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
        string albumLabel = _hasCameraActive ? "📷 展台相册" : "📱 手机相册";
        CameraNameText.Text = _isMultiPhotoGridMode && _phonePhotos.Count > 1
            ? $"🖼 同屏对比 ({_phonePhotos.Count}张)"
            : albumLabel;
        CameraNameTextRight.Text = CameraNameText.Text;
        PhonePhotoNavPanel.Visibility = Visibility.Visible;
        PhonePhotoIndexText.Text = $"{_phonePhotoIndex + 1}/{_phonePhotos.Count}";
        BtnMultiPhotoToggle.IsChecked = _isMultiPhotoGridMode;
        MultiPhotoLabel.Text = _isMultiPhotoGridMode ? "单图" : "同屏";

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
            RenderOptions.SetBitmapScalingMode(CameraFeedImage, BitmapScalingMode.HighQuality);
            CameraFeedImage.Source = _phonePhotos[_phonePhotoIndex];
            CameraFeedImage.Visibility = Visibility.Visible;
        }
        if (_hasPhoneCastActive && _isWebRtcDirectActive && _isViewingCapturedPhoto)
        {
            WhiteboardBgLayer.Visibility = Visibility.Visible;
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
            UpdateMediaSplitLayout();
        }
    }

    private void UpdateLiveCameraSurface(BitmapSource frame)
    {
        if (frame == null)
            return;

        BitmapSource src = frame;
        if (src.Format != PixelFormats.Bgr32 &&
            src.Format != PixelFormats.Bgra32 &&
            src.Format != PixelFormats.Pbgra32)
        {
            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            conv.Freeze();
            src = conv;
        }

        int w = src.PixelWidth;
        int h = src.PixelHeight;
        if (w <= 0 || h <= 0)
            return;

        RenderOptions.SetBitmapScalingMode(CameraFeedImage, BitmapScalingMode.Linear);
        // 直接绑定后台已 Freeze 的 BitmapSource，避免每帧在 UI 线程 Lock + CopyPixels 拷贝数 MB 像素
        if (!ReferenceEquals(CameraFeedImage.Source, src))
            CameraFeedImage.Source = src;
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
        _isViewingCapturedPhoto = false;
        MultiPhotoGrid.Children.Clear();
        MultiPhotoGrid.Visibility = Visibility.Collapsed;
        PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
        if (_hasPhoneCastActive && _isWebRtcDirectActive)
        {
            CameraFeedImage.Source = null;
            CameraFeedImage.Visibility = Visibility.Collapsed;
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
            CameraNameText.Text = "⚡ WebRTC 直连";
            CameraNameTextRight.Text = "⚡ WebRTC 直连";
            SetWhiteboardMode(false);
            UpdateMediaSplitLayout();
            WebRtcReceiverHost.EnsureWindowAboveReceiver(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        }
        else if (_lastRawLiveFrame != null)
        {
            CameraFeedImage.Source = _lastRawLiveFrame;
            CameraFeedImage.Visibility = Visibility.Visible;
        }
        else
        {
            CameraFeedImage.Source = null;
            CameraFeedImage.Visibility = Visibility.Collapsed;
        }
        RebuildCameraPhotoSidebar();
        ShowToast("已清空拍照相册");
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
        _isWebRtcDirectActive = false;
        InkCanvas.IsPanAllowed = _hasCameraActive;
        CameraPanTransform.X = 0;
        CameraPanTransform.Y = 0;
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
        WebRtcReceiverHost.Instance.Stop();
        ChmlFrpService.Instance.StopTunnel("phonecast");
        _phoneCastServer.Stop();
        if (!_hasCameraActive)
        {
            CameraFeedImage.Visibility = Visibility.Collapsed;
            CameraFeedImage.Source = null;
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
            UpdateMediaSplitLayout();
        }
        BtnPhoneQrReopen.Visibility = Visibility.Collapsed;
        BtnPhoneQrReopenRight.Visibility = Visibility.Collapsed;
        BtnCameraSwitch.Visibility = Visibility.Visible;
        BtnCameraSwitchRight.Visibility = Visibility.Visible;
        BtnCameraFormat.Visibility = Visibility.Visible;
        BtnCameraFormatRight.Visibility = Visibility.Visible;
        if (!_hasCameraActive)
            ResetLiveFreezeUi();
        if (_phoneCastWindow != null)
        {
            try { _phoneCastWindow.Close(); } catch { }
            _phoneCastWindow = null;
        }
        UpdateStatusBadge();
    }

    private async Task StartCameraAsync(int deviceIndex, FlashCap.VideoCharacteristics? explicitFormat = null)
    {
        try
        {
            if (_hasPhoneCastActive)
                StopPhoneCast();
            StopAndClearVideo();
            BgImage.Source = null;
            BgImage.Visibility = Visibility.Collapsed;
            _isViewingCapturedPhoto = false;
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

            _cameraService.PreferHighResolution = _settings.PreferHighResVisualizer;
            bool ok = await _cameraService.StartAsync(
                deviceIndex,
                explicitFormat,
                _settings.VisualizerPreferredWidth,
                _settings.VisualizerPreferredHeight);
            if (!ok)
            {
                ThemedMessageBox.Show(this, "未检测到可用的摄像头或实物展台设备，请检查连接与系统摄像头权限。", "实物展台", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!_settings.AllowCameraPdfSplitScreen && _hasPdfLoaded)
                ClosePdfDocument();
            _hasCameraActive = true;
            InkCanvas.IsPanAllowed = true;
            _cameraZoom = 1.0;
            InkCanvas.SetZoom(1.0);
            InkCanvas.ResetPanOffset();
            BtnVisualizerDock.IsChecked = true;
            _settings.MediaFitMode = MediaFitMode.Uniform;
            ApplyMediaFitMode();
            CameraFeedImage.Visibility = Visibility.Visible;
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;
            UpdateMediaSplitLayout();
            BtnCameraSwitch.Visibility = Visibility.Visible;
            BtnCameraSwitchRight.Visibility = Visibility.Visible;
            BtnCameraFormat.Visibility = Visibility.Visible;
            BtnCameraFormatRight.Visibility = Visibility.Visible;
            UpdateCameraFormatBadge();
            BtnPhoneQrReopen.Visibility = Visibility.Collapsed;
            BtnPhoneQrReopenRight.Visibility = Visibility.Collapsed;
            CameraNameText.Text = _cameraService.ActiveCameraName;
            CameraNameTextRight.Text = _cameraService.ActiveCameraName;
            BtnCameraFreeze.IsChecked = false;
            ResetLiveFreezeUi();
            ApplyCameraTransform();
            SetWhiteboardMode(true);
            ShowToast($"实物展台已开启：{_cameraService.ActiveCameraName}（{_cameraService.ActiveFormatSummary}）");
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"无法启动摄像头：{ex.Message}", "实物展台错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateCameraFormatBadge()
    {
        var active = _cameraService.ActiveCharacteristics;
        if (active == null)
        {
            CameraFormatLabel.Text = "分辨率";
            CameraFormatLabelRight.Text = "分辨率";
            CameraFormatCurrentText.Text = "当前：自动";
            return;
        }

        string shortBadge = active.Width >= 3200 ? "4K"
            : active.Width >= 2400 ? "2K+"
            : active.Width >= 1900 ? "1080P"
            : active.Width >= 1200 ? "720P"
            : $"{active.Height}P";
        CameraFormatLabel.Text = shortBadge;
        CameraFormatLabelRight.Text = shortBadge;
        CameraFormatCurrentText.Text = $"当前：{active.Width} × {active.Height} · {FormatAspectRatio(active.Width, active.Height)} · {active.FramesPerSecond.PrettyPrint}fps";
    }

    private static string FormatAspectRatio(int w, int h)
    {
        double r = (double)w / Math.Max(1, h);
        if (Math.Abs(r - 4.0 / 3.0) < 0.08) return "4:3";
        if (Math.Abs(r - 16.0 / 9.0) < 0.08) return "16:9";
        if (Math.Abs(r - 16.0 / 10.0) < 0.08) return "16:10";
        if (Math.Abs(r - 3.0 / 2.0) < 0.08) return "3:2";
        if (Math.Abs(r - 5.0 / 4.0) < 0.08) return "5:4";
        return $"{r:0.0}:1";
    }

    private void BtnCameraFormat_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasCameraActive)
        {
            ShowToast("请先打开实物展台");
            return;
        }

        bool show = CameraFormatPopover.Visibility != Visibility.Visible;
        CloseAllPopovers(immediate: show);
        if (!show) return;

        PopulateCameraFormatPopover();
        ShowPopoverAnimated(CameraFormatPopover);
    }

    private void PopulateCameraFormatPopover()
    {
        BtnCamQualityHd.IsChecked = _settings.PreferHighResVisualizer;
        BtnCamQualitySmooth.IsChecked = !_settings.PreferHighResVisualizer;
        BtnCamFitUniform.IsChecked = _settings.MediaFitMode == MediaFitMode.Uniform;
        BtnCamFitFill.IsChecked = _settings.MediaFitMode == MediaFitMode.UniformToFill;
        UpdateCameraFormatBadge();

        CameraFormatListPanel.Children.Clear();
        var formats = _cameraService.GetAvailableFormats(_cameraDeviceIndex);
        var active = _cameraService.ActiveCharacteristics;
        if (formats.Count == 0)
        {
            CameraFormatListPanel.Children.Add(new TextBlock
            {
                Text = "未获取到可选分辨率",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 11.5,
                Margin = new Thickness(4, 8, 4, 8),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return;
        }

        foreach (var fmt in formats)
        {
            bool isCurrent = active != null && active.Width == fmt.Width && active.Height == fmt.Height;
            var btn = new Button
            {
                Style = (Style)FindResource("PillButtonStyle"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 4)
            };
            if (isCurrent)
            {
                btn.Background = (Brush)FindResource("IcaActiveBgBrush");
                btn.BorderBrush = (Brush)FindResource("AccentBrush");
                btn.BorderThickness = new Thickness(1.2);
            }

            var dp = new DockPanel();
            var rightTxt = new TextBlock
            {
                Text = $"{FormatAspectRatio(fmt.Width, fmt.Height)} · {fmt.FramesPerSecond.PrettyPrint}fps · {fmt.PixelFormat}",
                Foreground = isCurrent ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("TextMutedBrush"),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(rightTxt, Dock.Right);
            dp.Children.Add(rightTxt);

            var leftTxt = new TextBlock
            {
                Text = isCurrent ? $"✓ {fmt.Width} × {fmt.Height}" : $"{fmt.Width} × {fmt.Height}",
                Foreground = isCurrent ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("TextPrimaryBrush"),
                FontSize = 12,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            dp.Children.Add(leftTxt);
            btn.Content = dp;

            var captured = fmt;
            btn.Click += async (_, _) =>
            {
                _settings.VisualizerPreferredWidth = captured.Width;
                _settings.VisualizerPreferredHeight = captured.Height;
                ScheduleSettingsSave();
                CloseAllPopovers();
                await StartCameraAsync(_cameraDeviceIndex, captured);
            };
            CameraFormatListPanel.Children.Add(btn);
        }
    }

    private async void BtnCamQualityHd_Click(object sender, RoutedEventArgs e)
    {
        _settings.PreferHighResVisualizer = true;
        _settings.VisualizerPreferredWidth = 0;
        _settings.VisualizerPreferredHeight = 0;
        _cameraService.PreferHighResolution = true;
        ScheduleSettingsSave();
        CloseAllPopovers();
        await StartCameraAsync(_cameraDeviceIndex);
    }

    private async void BtnCamQualitySmooth_Click(object sender, RoutedEventArgs e)
    {
        _settings.PreferHighResVisualizer = false;
        _settings.VisualizerPreferredWidth = 0;
        _settings.VisualizerPreferredHeight = 0;
        _cameraService.PreferHighResolution = false;
        ScheduleSettingsSave();
        CloseAllPopovers();
        await StartCameraAsync(_cameraDeviceIndex);
    }

    private void BtnCamFitUniform_Click(object sender, RoutedEventArgs e)
    {
        _settings.MediaFitMode = MediaFitMode.Uniform;
        ScheduleSettingsSave();
        ApplyMediaFitMode();
        BtnCamFitUniform.IsChecked = true;
        BtnCamFitFill.IsChecked = false;
        ShowToast("画面已设为自适应完整显示（不裁切）");
    }

    private void BtnCamFitFill_Click(object sender, RoutedEventArgs e)
    {
        _settings.MediaFitMode = MediaFitMode.UniformToFill;
        ScheduleSettingsSave();
        ApplyMediaFitMode();
        BtnCamFitUniform.IsChecked = false;
        BtnCamFitFill.IsChecked = true;
        ShowToast("画面已设为铺满全屏");
    }

    private void BtnCamZoomPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag &&
            double.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double zoom))
        {
            _cameraZoom = zoom;
            InkCanvas.SetZoom(zoom);
            if (Math.Abs(zoom - 1.0) < 0.01)
                InkCanvas.ResetPanOffset();
            ApplyCameraTransform();
            ShowToast($"展台缩放：{zoom:0.#}x");
        }
    }

    private async Task StopCameraAsync()
    {
        _hasCameraActive = false;
        InkCanvas.IsPanAllowed = _hasPhoneCastActive;
        CameraPanTransform.X = 0;
        CameraPanTransform.Y = 0;
        _isViewingCapturedPhoto = false;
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
        BtnVisualizerDock.IsChecked = false;
        if (!_hasPhoneCastActive)
            ResetLiveFreezeUi();
        await _cameraService.StopAsync();
        CameraFeedImage.Visibility = Visibility.Collapsed;
        CameraFeedImage.Source = null;
        MediaBackdropBorder.Visibility = Visibility.Collapsed;
        UpdateMediaSplitLayout();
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
        if (_isMultiPhotoGridMode)
            ShowCurrentPhonePhoto();
        InkCanvas.AnimateViewportReset();
        SettingsPersistence.Save(_settings);
        SyncWebRtcReceiverView();
        ShowToast(_settings.MediaFitMode == MediaFitMode.Uniform ? "画面已设为自适应完整显示" : "画面已设为铺满全屏");
    }

    private void BtnCameraZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _cameraZoom = 1.0;
        InkCanvas.AnimateViewportReset();
        ShowToast("已重置为自适应 1.0x");
    }

    private void BtnCameraRotate_Click(object sender, RoutedEventArgs e)
    {
        _cameraRotation = (_cameraRotation + 90) % 360;
        ApplyCameraTransform();
    }

    private async void BtnExportPhoneCastPdf_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        bool hasPhotoList = _phonePhotos.Count > 0;
        var currentPages = new List<BitmapSource>();
        var originalPages = new List<BitmapSource>();
        int activePhotoIdx = _phonePhotoIndex;

        if (hasPhotoList)
        {
            currentPages.AddRange(_phonePhotos);
            originalPages.AddRange(_phonePhotoOriginals);
        }
        else if (_lastRawLiveFrame != null)
        {
            currentPages.Add(_lastRawLiveFrame);
            originalPages.Add(_lastRawLiveFrame);
        }
        else if (CameraFeedImage.Source is BitmapSource liveBmp)
        {
            currentPages.Add(liveBmp);
            originalPages.Add(liveBmp);
        }

        if (currentPages.Count == 0 && _hasPhoneCastActive && _isWebRtcDirectActive)
        {
            var rtcSnap = await _phoneCastServer.CaptureWebRtcSnapshotAsync();
            if (rtcSnap != null)
            {
                currentPages.Add(rtcSnap);
                originalPages.Add(rtcSnap);
            }
        }

        if (currentPages.Count == 0)
        {
            ShowToast("当前没有可导出的手机传屏/展台画面");
            return;
        }

        string srcTitle = _hasCameraActive ? "展台" : "手机同传";
        bool applyScan = _isScanEnhanced;
        if (!applyScan)
        {
            var res = ThemedMessageBox.Show(
                this,
                $"是否对导出的 {currentPages.Count} 页{srcTitle}画面应用「文档扫描增强」（自动漂白纸底、去除阴影并锐化字迹）？",
                "PDF 扫描增强导出",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            if (res == MessageBoxResult.Cancel)
                return;
            applyScan = res == MessageBoxResult.Yes;
        }

        var dlg = new SaveFileDialog
        {
            Title = "导出手机同传 / 展台为 PDF",
            Filter = "PDF 文档 (*.pdf)|*.pdf",
            FileName = applyScan
                ? $"{srcTitle}_扫描增强_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
                : $"{srcTitle}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            var exportBitmaps = new List<BitmapSource>(currentPages.Count);
            if (applyScan)
            {
                ShowToast(currentPages.Count > 1
                    ? $"正在扫描增强 {currentPages.Count} 页并导出高清 PDF..."
                    : "正在文档扫描增强并生成高清 PDF...");

                for (int i = 0; i < currentPages.Count; i++)
                {
                    BitmapSource cur = currentPages[i];
                    BitmapSource raw = i < originalPages.Count ? originalPages[i] : cur;
                    bool needsEnhance = !hasPhotoList || ReferenceEquals(cur, raw);
                    if (needsEnhance)
                    {
                        if (!raw.IsFrozen && raw.CanFreeze)
                            raw.Freeze();
                        var enhanced = await Task.Run(() => DocumentScanEnhancer.Enhance(raw));
                        exportBitmaps.Add(enhanced);
                    }
                    else
                    {
                        exportBitmaps.Add(cur);
                    }
                }
            }
            else
            {
                for (int i = 0; i < currentPages.Count; i++)
                    exportBitmaps.Add(i < originalPages.Count ? originalPages[i] : currentPages[i]);
            }

            double cw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            double ch = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
            Color bg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Colors.White;
            var specs = new List<PdfExportService.VectorExportPage>();

            for (int i = 0; i < exportBitmaps.Count; i++)
            {
                var bmp = exportBitmaps[i];
                bool landscape = bmp.PixelWidth > bmp.PixelHeight;
                double ptW = landscape ? 841.89 : 595.28;
                double ptH = landscape ? 595.28 : 841.89;

                // 仅当前显示的画面叠加当前画布笔迹
                bool attachInk = exportBitmaps.Count == 1 || i == activePhotoIdx;
                IReadOnlyList<InkStrokeData> strokes = attachInk ? InkCanvas.CurrentPage.Strokes : Array.Empty<InkStrokeData>();

                double fitScale = Math.Min(cw / Math.Max(1, bmp.PixelWidth), ch / Math.Max(1, bmp.PixelHeight)) * _cameraZoom;
                double dispW = bmp.PixelWidth * fitScale;
                double dispH = bmp.PixelHeight * fitScale;
                var mapRect = new Rect((cw - dispW) * 0.5, (ch - dispH) * 0.5, dispW, dispH);

                // 照片/扫描增强底图天然是位图，作为图像对象嵌入；其上批注笔迹以矢量路径叠加，不再整页栅格化为 JPEG。
                specs.Add(new PdfExportService.VectorExportPage
                {
                    RasterBackground = bmp,
                    Template = PaperTemplate.FreeCanvas,
                    BackgroundColor = bg,
                    PdfWidthPt = ptW,
                    PdfHeightPt = ptH,
                    MapRect = mapRect,
                    Strokes = strokes
                });
            }

            PdfExportService.ExportToPdfFile(dlg.FileName, specs, srcTitle);
            ShowToast(applyScan
                ? $"已导出扫描增强 PDF：{System.IO.Path.GetFileName(dlg.FileName)}（共 {specs.Count} 页）"
                : $"已高清导出原图 PDF：{System.IO.Path.GetFileName(dlg.FileName)}（共 {specs.Count} 页）");
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"导出 PDF 失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnCameraMirror_Click(object sender, RoutedEventArgs e)
    {
        _cameraMirrored = BtnCameraMirror.IsChecked == true;
        ApplyCameraTransform();
    }

    private void BtnCameraMirrorRight_Click(object sender, RoutedEventArgs e)
    {
        BtnCameraMirror.IsChecked = BtnCameraMirror.IsChecked != true;
        BtnCameraMirror_Click(BtnCameraMirror, e);
    }

    private CancellationTokenSource? _scanEnhanceCts;

    private void PlayCameraShutterFlash()
    {
        CameraShutterFlash.Visibility = Visibility.Visible;
        var flash = new DoubleAnimation(0.52, 0.0, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        flash.Completed += (_, _) => CameraShutterFlash.Visibility = Visibility.Collapsed;
        CameraShutterFlash.BeginAnimation(OpacityProperty, flash);
    }

    private async void BtnCameraTakePhoto_Click(object sender, RoutedEventArgs e)
    {
        BtnCameraFreeze.IsChecked = false;
        BitmapSource? snap = _lastRawLiveFrame ?? (CameraFeedImage.Source as BitmapSource);
        if (snap == null && _hasPhoneCastActive && _isWebRtcDirectActive)
            snap = await _phoneCastServer.CaptureWebRtcSnapshotAsync();
        if (snap == null)
        {
            ShowToast("暂无可拍照的实时画面");
            return;
        }

        PlayCameraShutterFlash();
        _phonePhotoOriginals.Add(snap);
        _phonePhotos.Add(snap);
        int capturedIdx = _phonePhotos.Count - 1;
        _phonePhotoIndex = capturedIdx;
        _isViewingCapturedPhoto = true;
        _isMultiPhotoGridMode = false;
        ShowCurrentPhonePhoto();

        _isCameraSidebarOpen = true;
        PdfSidebar.Visibility = Visibility.Collapsed;
        _isPdfSidebarOpen = false;
        RebuildCameraPhotoSidebar();
        if (CameraPhotoSidebar.Visibility != Visibility.Visible)
            AnimateSlideInLeft(CameraPhotoSidebar, CameraSidebarSlide);
        ShowToast($"已拍照保存（共 {_phonePhotos.Count} 张），可在左侧相册随时切换");

        if (_isScanEnhanced)
        {
            _ = Task.Run(() => DocumentScanEnhancer.Enhance(snap)).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result != null)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_isScanEnhanced && capturedIdx >= 0 && capturedIdx < _phonePhotos.Count)
                        {
                            _phonePhotos[capturedIdx] = t.Result;
                            if (_isViewingCapturedPhoto && _phonePhotoIndex == capturedIdx)
                                ShowCurrentPhonePhoto();
                            RebuildCameraPhotoSidebar();
                        }
                    });
                }
            });
        }
    }

    private void BtnCameraSidebar_Click(object sender, RoutedEventArgs e)
    {
        _isCameraSidebarOpen = !_isCameraSidebarOpen;
        if (_isCameraSidebarOpen)
        {
            PdfSidebar.Visibility = Visibility.Collapsed;
            _isPdfSidebarOpen = false;
            RebuildCameraPhotoSidebar();
            AnimateSlideInLeft(CameraPhotoSidebar, CameraSidebarSlide);
        }
        else
        {
            AnimateSlideOutLeft(CameraPhotoSidebar, CameraSidebarSlide);
        }
    }

    private void BtnBackToLiveCamera_Click(object sender, RoutedEventArgs e)
    {
        _isViewingCapturedPhoto = false;
        _isMultiPhotoGridMode = false;
        ResetLiveFreezeUi();
        PhonePhotoNavPanel.Visibility = Visibility.Collapsed;
        MultiPhotoGrid.Visibility = Visibility.Collapsed;
        if (_hasPhoneCastActive && _isWebRtcDirectActive)
        {
            CameraFeedImage.Visibility = Visibility.Collapsed;
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
            CameraNameText.Text = "⚡ WebRTC 直连";
            CameraNameTextRight.Text = "⚡ WebRTC 直连";
            SetWhiteboardMode(false);
            UpdateMediaSplitLayout();
            WebRtcReceiverHost.EnsureWindowAboveReceiver(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            RebuildCameraPhotoSidebar();
            ShowToast("已返回 WebRTC 实时画面");
            return;
        }
        CameraFeedImage.Visibility = Visibility.Visible;
        CameraNameText.Text = _hasCameraActive ? _cameraService.ActiveCameraName : _phoneCastServer.ActiveSourceLabel;
        CameraNameTextRight.Text = CameraNameText.Text;
        if (_lastRawLiveFrame != null)
        {
            var rawLive = _lastRawLiveFrame;
            UpdateLiveCameraSurface(rawLive);
            if (_isScanEnhanced)
            {
                _ = Task.Run(() => DocumentScanEnhancer.EnhanceForLivePreview(rawLive)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if ((_hasCameraActive || _hasPhoneCastActive) && !_isViewingCapturedPhoto && _isScanEnhanced)
                                UpdateLiveCameraSurface(t.Result);
                        }, System.Windows.Threading.DispatcherPriority.Background);
                    }
                });
            }
        }
        RebuildCameraPhotoSidebar();
        ShowToast("已返回实时画面");
    }

    private void BtnMultiPhotoFromSidebar_Click(object sender, RoutedEventArgs e)
    {
        if (_phonePhotos.Count < 2)
        {
            ShowToast("至少拍 2 张照片才能同屏对比");
            return;
        }
        _isViewingCapturedPhoto = true;
        _isMultiPhotoGridMode = !_isMultiPhotoGridMode;
        BtnMultiPhotoToggle.IsChecked = _isMultiPhotoGridMode;
        ShowCurrentPhonePhoto();
        RebuildCameraPhotoSidebar();
    }

    private void RebuildCameraPhotoSidebar()
    {
        CameraPhotoCountText.Text = $"{_phonePhotos.Count} 张";
        CameraPhotoThumbList.Children.Clear();

        if (_phonePhotos.Count == 0)
        {
            CameraPhotoThumbList.Children.Add(new TextBlock
            {
                Text = "暂无照片，点击侧栏「拍照」即可连续抓拍并在此切换",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 16, 4, 0)
            });
            return;
        }

        var accentBrush = (Brush)FindResource("AccentBrush");
        var cardBg = (Brush)FindResource("CardBgBrush");
        var cardBorder = (Brush)FindResource("CardBorderBrush");
        var textPrimary = (Brush)FindResource("TextPrimaryBrush");

        for (int i = 0; i < _phonePhotos.Count; i++)
        {
            int idx = i;
            bool isSelected = _isViewingCapturedPhoto && !_isMultiPhotoGridMode && idx == _phonePhotoIndex;
            var card = new Border
            {
                Margin = new Thickness(0, 0, 0, 10),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(12),
                Background = cardBg,
                BorderBrush = isSelected ? accentBrush : cardBorder,
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                Cursor = Cursors.Hand
            };

            var sp = new StackPanel();
            var imgBorder = new Border
            {
                Height = 116,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Background = Brushes.Black,
                Child = new Image
                {
                    Source = _phonePhotos[idx],
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true
                }
            };
            sp.Children.Add(imgBorder);

            var footer = new DockPanel { Margin = new Thickness(2, 6, 0, 0) };
            var delBtn = new Button
            {
                Content = "✕",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = "删除此张照片"
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            delBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                if (idx >= 0 && idx < _phonePhotos.Count)
                {
                    _phonePhotos.RemoveAt(idx);
                    if (idx < _phonePhotoOriginals.Count)
                        _phonePhotoOriginals.RemoveAt(idx);
                    if (_phonePhotos.Count == 0)
                    {
                        _isViewingCapturedPhoto = false;
                        _isMultiPhotoGridMode = false;
                        MultiPhotoGrid.Visibility = Visibility.Collapsed;
                        if (_hasPhoneCastActive && _isWebRtcDirectActive)
                        {
                            CameraFeedImage.Source = null;
                            CameraFeedImage.Visibility = Visibility.Collapsed;
                            MediaBackdropBorder.Visibility = Visibility.Collapsed;
                            CameraNameText.Text = "⚡ WebRTC 直连";
                            CameraNameTextRight.Text = "⚡ WebRTC 直连";
                            SetWhiteboardMode(false);
                            UpdateMediaSplitLayout();
                            WebRtcReceiverHost.EnsureWindowAboveReceiver(new System.Windows.Interop.WindowInteropHelper(this).Handle);
                        }
                        else
                        {
                            CameraFeedImage.Visibility = Visibility.Visible;
                            if (_lastRawLiveFrame != null)
                                CameraFeedImage.Source = _lastRawLiveFrame;
                        }
                    }
                    else
                    {
                        _phonePhotoIndex = Math.Clamp(_phonePhotoIndex, 0, _phonePhotos.Count - 1);
                        if (_isViewingCapturedPhoto)
                            ShowCurrentPhonePhoto();
                    }
                    RebuildCameraPhotoSidebar();
                }
            };
            footer.Children.Add(delBtn);

            footer.Children.Add(new TextBlock
            {
                Text = isSelected ? $"第 {idx + 1} 张 · 当前" : $"第 {idx + 1} 张",
                Foreground = isSelected ? accentBrush : textPrimary,
                FontSize = 11.5,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(footer);

            card.Child = sp;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _phonePhotoIndex = idx;
                _isViewingCapturedPhoto = true;
                _isMultiPhotoGridMode = false;
                BtnMultiPhotoToggle.IsChecked = false;
                ShowCurrentPhonePhoto();
                RebuildCameraPhotoSidebar();
            };

            CameraPhotoThumbList.Children.Add(card);
        }
    }

    private void ResetLiveFreezeUi()
    {
        _cameraService.IsFrozen = false;
        _phoneCastServer.IsFrozen = false;
        BtnCameraFreeze.IsChecked = false;
        BtnCameraLiveFreeze.IsChecked = false;
        BtnCameraLiveFreezeRight.IsChecked = false;
        CameraLiveFreezeLabel.Text = "定格";
        CameraLiveFreezeLabelRight.Text = "定格";
    }

    private void BtnCameraLiveFreeze_Click(object sender, RoutedEventArgs e)
    {
        bool next = (sender as System.Windows.Controls.Primitives.ToggleButton)?.IsChecked == true;
        ApplyFreezeState(next, fromPhone: false);
        ShowToast(next ? "已定格展台画面（可随时点击恢复）" : "已恢复实时画面");
    }

    private void BtnCameraFreeze_Click(object sender, RoutedEventArgs e)
    {
        bool next = BtnCameraLiveFreeze.IsChecked != true;
        ApplyFreezeState(next, fromPhone: false);
        ShowToast(next ? "已定格展台画面（可随时点击恢复）" : "已恢复实时画面");
    }

    private void ApplyFreezeState(bool frozen, bool fromPhone)
    {
        BtnCameraFreeze.IsChecked = false;
        BtnCameraLiveFreeze.IsChecked = frozen;
        BtnCameraLiveFreezeRight.IsChecked = frozen;
        string liveTxt = frozen ? "恢复" : "定格";
        CameraLiveFreezeLabel.Text = liveTxt;
        CameraLiveFreezeLabelRight.Text = liveTxt;
        _cameraService.IsFrozen = frozen;
        _phoneCastServer.IsFrozen = frozen;
        if (!fromPhone && _hasPhoneCastActive)
            _phoneCastServer.BroadcastControlToSenders("remote_freeze", frozen);
        SyncWebRtcReceiverView();
        string freezeTxt = "拍照";
        CameraFreezeLabel.Text = freezeTxt;
        CameraFreezeLabelRight.Text = freezeTxt;
        CameraFreezeLabelBottom.Text = freezeTxt;
        SplitFreezeLabel.Text = freezeTxt;
        SplitFreezeLabelRight.Text = freezeTxt;

        if (frozen && _isScanEnhanced && _lastRawLiveFrame != null && _phonePhotoOriginals.Count == 0)
        {
            var snapRaw = _lastRawLiveFrame;
            _ = Task.Run(() => DocumentScanEnhancer.Enhance(snapRaw)).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result != null)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if ((_hasCameraActive || _hasPhoneCastActive) && _isScanEnhanced && _phonePhotoOriginals.Count == 0)
                        {
                            RenderOptions.SetBitmapScalingMode(CameraFeedImage, BitmapScalingMode.HighQuality);
                            CameraFeedImage.Source = t.Result;
                        }
                    });
                }
            });
        }
        else if (!frozen && _lastRawLiveFrame != null && _phonePhotoOriginals.Count == 0)
        {
            UpdateLiveCameraSurface(_lastRawLiveFrame);
        }

        if (fromPhone)
            ShowToast(frozen ? "手机端已定格画面" : "手机端已恢复实时传输");
    }

    private void BtnScanEnhance_Click(object sender, RoutedEventArgs e)
    {
        ApplyScanEnhanceState(BtnScanEnhance.IsChecked == true);
    }

    private void StartScanSweepAnimation()
    {
        double h = CameraSplitHost.ActualHeight > 60 ? CameraSplitHost.ActualHeight : (ActualHeight > 60 ? ActualHeight : 900.0);
        ScanSweepOverlay.Visibility = Visibility.Visible;
        ScanSweepOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));

        var sweep = new DoubleAnimation(-96.0, h + 16.0, TimeSpan.FromMilliseconds(920))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        ScanSweepTranslate.BeginAnimation(TranslateTransform.YProperty, sweep);
    }

    private void StopScanSweepAnimation()
    {
        if (ScanSweepOverlay.Visibility != Visibility.Visible) return;
        var fade = new DoubleAnimation(ScanSweepOverlay.Opacity, 0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) =>
        {
            ScanSweepTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ScanSweepOverlay.Visibility = Visibility.Collapsed;
        };
        ScanSweepOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private async void ApplyScanEnhanceState(bool enhanced)
    {
        _isScanEnhanced = enhanced;
        BtnScanEnhance.IsChecked = enhanced;
        if (_hasPhoneCastActive)
            _phoneCastServer.BroadcastControlToSenders("remote_scan", enhanced);
        SyncWebRtcReceiverView();

        try { _scanEnhanceCts?.Cancel(); } catch { }
        _scanEnhanceCts?.Dispose();
        _scanEnhanceCts = new CancellationTokenSource();
        CancellationToken ct = _scanEnhanceCts.Token;

        if (_phonePhotoOriginals.Count > 0)
        {
            if (!enhanced)
            {
                StopScanSweepAnimation();
                _phonePhotos.Clear();
                foreach (var raw in _phonePhotoOriginals)
                    _phonePhotos.Add(raw);
                ShowCurrentPhonePhoto();
                RebuildCameraPhotoSidebar();
                ShowToast("已恢复照片原图");
                return;
            }

            // 后台异步逐张增强 + GPU 合成激光扫光动效（优先增强当前正在看的照片，绝不卡死主线程）
            var originals = _phonePhotoOriginals.ToList();
            int curIdx = Math.Clamp(_phonePhotoIndex, 0, originals.Count - 1);
            StartScanSweepAnimation();
            ShowToast(originals.Count > 1 ? $"正在后台扫描增强 {originals.Count} 张照片..." : "正在应用文档扫描增强...");

            // 1. 优先处理当前展示的照片，立即可见
            try
            {
                var firstEnhanced = await Task.Run(() => DocumentScanEnhancer.Enhance(originals[curIdx]), ct);
                if (ct.IsCancellationRequested) return;
                if (curIdx < _phonePhotos.Count)
                {
                    _phonePhotos[curIdx] = firstEnhanced;
                    if (_isViewingCapturedPhoto && _phonePhotoIndex == curIdx)
                        ShowCurrentPhonePhoto();
                }

                // 2. 后台逐张增强其余照片，每张处理完平滑更新缩略图
                for (int i = 0; i < originals.Count; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    if (i == curIdx) continue;
                    int idx = i;
                    var bmp = await Task.Run(() => DocumentScanEnhancer.Enhance(originals[idx]), ct);
                    if (ct.IsCancellationRequested) return;
                    if (idx < _phonePhotos.Count)
                        _phonePhotos[idx] = bmp;
                }

                if (!ct.IsCancellationRequested)
                {
                    if (_isMultiPhotoGridMode)
                        ShowCurrentPhonePhoto();
                    RebuildCameraPhotoSidebar();
                    ShowToast($"已完成 {originals.Count} 张文档扫描增强（纸底漂白 + 字迹锐化）");
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                StopScanSweepAnimation();
            }
            return;
        }

        if (_lastRawLiveFrame != null)
        {
            var rawLive = _lastRawLiveFrame;
            if (!enhanced)
            {
                StopScanSweepAnimation();
                UpdateLiveCameraSurface(rawLive);
                ShowToast("已恢复原画");
                return;
            }

            StartScanSweepAnimation();
            try
            {
                var enhancedLive = await Task.Run(() => DocumentScanEnhancer.EnhanceForLivePreview(rawLive), ct);
                if (!ct.IsCancellationRequested)
                {
                    UpdateLiveCameraSurface(enhancedLive);
                    ShowToast("已应用文档扫描增强");
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                StopScanSweepAnimation();
            }
        }
    }

    private void BtnSplitCameraFreeze_Click(object sender, RoutedEventArgs e)
    {
        bool next = !(_cameraService.IsFrozen || _phoneCastServer.IsFrozen);
        ApplyFreezeState(next, fromPhone: false);
        ShowToast(next ? "已定格画面（可随时点击恢复）" : "已恢复实时画面");
    }

    private void BtnSplitScanEnhance_Click(object sender, RoutedEventArgs e)
    {
        BtnScanEnhance.IsChecked = BtnScanEnhance.IsChecked != true;
        BtnScanEnhance_Click(BtnScanEnhance, e);
    }

    private void BtnCameraZoomIn_Click(object sender, RoutedEventArgs e)
    {
        double maxZ = Math.Clamp(_settings.MaxZoomLimit, 3.5, SeewoInkCanvas.MaxZoomFactor);
        InkCanvas.AnimateZoomTo(Math.Min(maxZ, Math.Round(InkCanvas.ZoomFactor + 0.25, 2)));
    }

    private void BtnCameraZoomOut_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.AnimateZoomTo(Math.Max(0.45, Math.Round(InkCanvas.ZoomFactor - 0.25, 2)));
    }

    internal void SyncWebRtcReceiverView()
    {
        if (!_hasPhoneCastActive || !_isWebRtcDirectActive) return;
        Vector pan = InkCanvas.CurrentPage.PanOffset;
        _phoneCastServer.BroadcastReceiverViewState(
            InkCanvas.ZoomFactor,
            pan.X,
            pan.Y,
            _cameraRotation,
            _cameraMirrored,
            _settings.MediaFitMode == MediaFitMode.UniformToFill,
            _phoneCastServer.IsFrozen,
            _isScanEnhanced);
    }

    private void ApplyCameraTransform()
    {
        CameraRotateTransform.Angle = _cameraRotation;
        CameraMirrorTransform.ScaleX = _cameraMirrored ? -1.0 : 1.0;
        // 严格与 InkCanvas 缩放和平移保持一致，确保批注与画面绝不错位
        double z = InkCanvas.ZoomFactor;
        Vector pan = InkCanvas.CurrentPage.PanOffset;
        _cameraZoom = z;
        CameraScaleTransform.ScaleX = z;
        CameraScaleTransform.ScaleY = z;
        CameraPanTransform.X = pan.X;
        CameraPanTransform.Y = pan.Y;
        if (_isMultiPhotoGridMode && _phonePhotos.Count > 1)
            RebuildMultiPhotoGrid();
        string zoomTxt = $"{z:0.0}x";
        BtnCameraZoomReset.Content = zoomTxt;
        BtnCameraZoomResetRight.Content = zoomTxt;
        BtnCameraZoomResetBottom.Content = zoomTxt;
        SyncWebRtcReceiverView();
    }

    private void UpdateMediaSplitLayout()
    {
        bool collapsed = FloatingBall.Visibility == Visibility.Visible;
        bool webrtcPhotoOn = !collapsed && _hasPhoneCastActive && _isWebRtcDirectActive && _isViewingCapturedPhoto;
        bool camOn = !collapsed && ((_isWhiteboardMode && (_hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived))) || webrtcPhotoOn);
        bool webrtcOn = !collapsed && _hasPhoneCastActive && _isWebRtcDirectActive;
        bool showCamToolbar = camOn || webrtcOn;
        bool pdfOn = !collapsed && _isWhiteboardMode && _hasPdfLoaded;
        bool a4On = !collapsed && _isWhiteboardMode && _isA4ScrollMode;

        // 若设置关闭了左右分屏展示，当两者同时存在时仅保留展台并关闭 PDF
        if (!_settings.AllowCameraPdfSplitScreen && camOn && pdfOn)
        {
            ClosePdfDocument();
            return;
        }

        bool isSplit = _settings.AllowCameraPdfSplitScreen && camOn && pdfOn;
        bool pdfOrA4On = pdfOn || a4On;
        var layout = _settings.MediaToolbarLayout;
        bool showRightSide = layout == MediaToolbarLayoutMode.BothSides;
        bool showBottomBar = layout == MediaToolbarLayoutMode.BottomAndLeft && !_isDockCompactMode;

        if (isSplit)
        {
            CameraSplitCol.Width = new GridLength(1, GridUnitType.Star);
            PdfSplitCol.Width = new GridLength(1, GridUnitType.Star);
            SplitScreenDivider.Visibility = Visibility.Visible;
            SplitSideToolbar.Visibility = Visibility.Visible;
            SplitSideToolbarRight.Visibility = showRightSide ? Visibility.Visible : Visibility.Collapsed;
            CameraControlBar.Visibility = Visibility.Collapsed;
            CameraControlBarRight.Visibility = Visibility.Collapsed;
            PdfSideToolbarLeft.Visibility = Visibility.Collapsed;
            PdfSideToolbarRight.Visibility = Visibility.Collapsed;
            PdfControlBar.Visibility = showBottomBar ? Visibility.Visible : Visibility.Collapsed;
            CameraBottomBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            CameraSplitCol.Width = camOn ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            PdfSplitCol.Width = pdfOrA4On ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            SplitScreenDivider.Visibility = Visibility.Collapsed;
            SplitSideToolbar.Visibility = Visibility.Collapsed;
            SplitSideToolbarRight.Visibility = Visibility.Collapsed;

            CameraControlBar.Visibility = showCamToolbar ? Visibility.Visible : Visibility.Collapsed;
            CameraControlBarRight.Visibility = (showCamToolbar && showRightSide) ? Visibility.Visible : Visibility.Collapsed;
            CameraBottomBar.Visibility = (showCamToolbar && showBottomBar) ? Visibility.Visible : Visibility.Collapsed;

            PdfSideToolbarLeft.Visibility = pdfOn ? Visibility.Visible : Visibility.Collapsed;
            PdfSideToolbarRight.Visibility = (pdfOn && showRightSide) ? Visibility.Visible : Visibility.Collapsed;
            PdfControlBar.Visibility = (pdfOn && showBottomBar) ? Visibility.Visible : Visibility.Collapsed;
        }

        // 同步隐藏/显示多页白板翻页控制（扫码/展台模式下禁止白板加页，改用拍照相册）
        PageControlsPanel.Visibility = (!collapsed && _isWhiteboardMode && !_hasPdfLoaded && !_isA4ScrollMode && !camOn)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!showCamToolbar)
        {
            _isCameraSidebarOpen = false;
            _isViewingCapturedPhoto = false;
            CameraPhotoSidebar.Visibility = Visibility.Collapsed;
        }

        UpdateTouchWingsVisibility();
        RealignDockAfterLayout();
    }

    private Border? _draggingSideWing;
    private double _sideWingDragStartY;
    private double _sideWingStartTop;
    private double? _touchWingSyncedTop;
    private double? _mediaWingSyncedTop;

    private (double TopPad, double BottomLimit, double Gap) GetSideWingVerticalBounds()
    {
        const double topPad = 14.0;
        const double gap = 8.0;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double bottomMargin = Math.Clamp(_settings.DockBottomMargin, 4.0, 240.0);
        double bottomLimit = Math.Max(topPad + 240.0, screenH - bottomMargin - 86.0);
        return (topPad, bottomLimit, gap);
    }

    private Border? GetActiveLeftMediaWing()
    {
        if (SplitSideToolbar.Visibility == Visibility.Visible) return SplitSideToolbar;
        if (PdfSideToolbarLeft.Visibility == Visibility.Visible) return PdfSideToolbarLeft;
        if (CameraControlBar.Visibility == Visibility.Visible) return CameraControlBar;
        return null;
    }

    private Border? GetActiveRightMediaWing()
    {
        if (SplitSideToolbarRight.Visibility == Visibility.Visible) return SplitSideToolbarRight;
        if (PdfSideToolbarRight.Visibility == Visibility.Visible) return PdfSideToolbarRight;
        if (CameraControlBarRight.Visibility == Visibility.Visible) return CameraControlBarRight;
        return null;
    }

    private static double MeasureWingHeight(Border wing, double maxHeight)
    {
        wing.MaxHeight = Math.Max(120.0, maxHeight);
        wing.Measure(new Size(120.0, wing.MaxHeight));
        double h = wing.DesiredSize.Height;
        if (h <= 1.0 && wing.ActualHeight > 1.0) h = wing.ActualHeight;
        return Math.Clamp(h > 1.0 ? h : 240.0, 80.0, wing.MaxHeight);
    }

    private void LayoutEdgeColumn(Border touchWing, Border? mediaWing, bool isLeft)
    {
        var (topPad, bottomLimit, gap) = GetSideWingVerticalBounds();
        double availH = Math.Max(220.0, bottomLimit - topPad);

        bool hasTouch = touchWing.Visibility == Visibility.Visible;
        bool hasMedia = mediaWing != null && mediaWing.Visibility == Visibility.Visible;

        if (isLeft)
        {
            Canvas.SetLeft(touchWing, 12.0);
            if (mediaWing != null) Canvas.SetLeft(mediaWing, 12.0);
        }
        else
        {
            Canvas.SetRight(touchWing, 12.0);
            if (mediaWing != null) Canvas.SetRight(mediaWing, 12.0);
        }

        if (hasTouch && hasMedia && mediaWing != null)
        {
            // 按自然高度等比分配高度预算：空间足够时 1:1 原尺寸展示，空间紧张时等比微缩，确保所有按钮完整可见且绝不超出屏幕或重叠
            double natTouchH = MeasureWingHeight(touchWing, availH);
            double natMediaH = MeasureWingHeight(mediaWing, availH);
            double maxCombined = Math.Max(220.0, availH - gap);
            double touchMax, mediaMax;
            if (natTouchH + natMediaH <= maxCombined)
            {
                touchMax = natTouchH;
                mediaMax = natMediaH;
            }
            else
            {
                double ratio = maxCombined / Math.Max(1.0, natTouchH + natMediaH);
                touchMax = Math.Max(110.0, natTouchH * ratio);
                mediaMax = Math.Max(110.0, maxCombined - touchMax);
            }

            double touchH = MeasureWingHeight(touchWing, touchMax);
            double mediaH = MeasureWingHeight(mediaWing, mediaMax);

            double totalH = touchH + gap + mediaH;
            double defaultTop1 = topPad + Math.Max(0.0, (availH - totalH) * 0.5);
            double top1 = _touchWingSyncedTop ?? defaultTop1;
            top1 = Math.Clamp(top1, topPad, Math.Max(topPad, bottomLimit - totalH));

            double defaultTop2 = top1 + touchH + gap;
            double top2 = _mediaWingSyncedTop ?? defaultTop2;
            top2 = Math.Clamp(top2, top1 + touchH + gap, Math.Max(top1 + touchH + gap, bottomLimit - mediaH));

            Canvas.SetTop(touchWing, top1);
            Canvas.SetTop(mediaWing, top2);
        }
        else if (hasTouch)
        {
            double touchH = MeasureWingHeight(touchWing, availH);
            double defaultTop = topPad + Math.Max(0.0, (availH - touchH) * 0.5);
            double top = _touchWingSyncedTop ?? defaultTop;
            top = Math.Clamp(top, topPad, Math.Max(topPad, bottomLimit - touchH));
            Canvas.SetTop(touchWing, top);
        }
        else if (hasMedia && mediaWing != null)
        {
            double mediaH = MeasureWingHeight(mediaWing, availH);
            double defaultTop = topPad + Math.Max(0.0, (availH - mediaH) * 0.5);
            double top = _mediaWingSyncedTop ?? defaultTop;
            top = Math.Clamp(top, topPad, Math.Max(topPad, bottomLimit - mediaH));
            Canvas.SetTop(mediaWing, top);
        }
    }

    private void UpdateSideWingOffsets()
    {
        LayoutEdgeColumn(LeftTouchWing, GetActiveLeftMediaWing(), isLeft: true);
        LayoutEdgeColumn(RightTouchWing, GetActiveRightMediaWing(), isLeft: false);

        bool anyLeftWing = LeftTouchWing.Visibility == Visibility.Visible || GetActiveLeftMediaWing() != null;
        double pdfSidebarLeft = anyLeftWing ? 78.0 : 16.0;
        PdfSidebar.Margin = new Thickness(pdfSidebarLeft, 52, 0, 98);
        CameraPhotoSidebar.Margin = new Thickness(pdfSidebarLeft, 52, 0, 98);
    }

    private Border? ResolveSideWingByTag(object? tag) => tag?.ToString() switch
    {
        "LeftTouchWing" => LeftTouchWing,
        "RightTouchWing" => RightTouchWing,
        "CameraControlBar" => CameraControlBar,
        "CameraControlBarRight" => CameraControlBarRight,
        "PdfSideToolbarLeft" => PdfSideToolbarLeft,
        "PdfSideToolbarRight" => PdfSideToolbarRight,
        "SplitSideToolbar" => SplitSideToolbar,
        "SplitSideToolbarRight" => SplitSideToolbarRight,
        _ => null
    };

    private void SideWing_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement handle) return;
        Border? wing = ResolveSideWingByTag(handle.Tag);
        if (wing == null) return;

        _draggingSideWing = wing;
        _sideWingDragStartY = e.GetPosition(UiOverlayCanvas).Y;
        double curTop = Canvas.GetTop(wing);
        _sideWingStartTop = double.IsNaN(curTop) ? 24.0 : curTop;
        handle.CaptureMouse();
        e.Handled = true;
    }

    private void SideWing_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingSideWing == null) return;

        double dy = e.GetPosition(UiOverlayCanvas).Y - _sideWingDragStartY;
        var (topPad, bottomLimit, gap) = GetSideWingVerticalBounds();
        Border wing = _draggingSideWing;
        double wingH = wing.ActualHeight > 1.0 ? wing.ActualHeight : MeasureWingHeight(wing, bottomLimit - topPad);

        bool isTouchWing = ReferenceEquals(wing, LeftTouchWing) || ReferenceEquals(wing, RightTouchWing);
        bool isLeft = ReferenceEquals(wing, LeftTouchWing)
                      || ReferenceEquals(wing, CameraControlBar)
                      || ReferenceEquals(wing, PdfSideToolbarLeft)
                      || ReferenceEquals(wing, SplitSideToolbar);

        Border touchWing = isLeft ? LeftTouchWing : RightTouchWing;
        Border? mediaWing = isLeft ? GetActiveLeftMediaWing() : GetActiveRightMediaWing();
        bool hasBoth = touchWing.Visibility == Visibility.Visible && mediaWing != null && mediaWing.Visibility == Visibility.Visible;

        if (!hasBoth || mediaWing == null)
        {
            double clamped = Math.Clamp(_sideWingStartTop + dy, topPad, Math.Max(topPad, bottomLimit - wingH));
            if (isTouchWing)
                _touchWingSyncedTop = clamped;
            else
                _mediaWingSyncedTop = clamped;
        }
        else
        {
            double touchH = touchWing.ActualHeight > 1.0 ? touchWing.ActualHeight : MeasureWingHeight(touchWing, (bottomLimit - topPad) * 0.44);
            double mediaH = mediaWing.ActualHeight > 1.0 ? mediaWing.ActualHeight : MeasureWingHeight(mediaWing, bottomLimit - topPad - touchH - gap);

            if (isTouchWing)
            {
                // 拖动上方触控翼栏：向下推时联动推开下方 PDF/展台侧栏，并左右双侧同步高度
                double maxTouchTop = Math.Max(topPad, bottomLimit - mediaH - gap - touchH);
                double newTouchTop = Math.Clamp(_sideWingStartTop + dy, topPad, maxTouchTop);
                _touchWingSyncedTop = newTouchTop;

                double curMediaTop = Canvas.GetTop(mediaWing);
                if (double.IsNaN(curMediaTop)) curMediaTop = newTouchTop + touchH + gap;
                double minMediaTop = newTouchTop + touchH + gap;
                if (curMediaTop < minMediaTop)
                    _mediaWingSyncedTop = Math.Min(minMediaTop, Math.Max(minMediaTop, bottomLimit - mediaH));
            }
            else
            {
                // 拖动下方 PDF/展台侧栏：向上推时联动推开上方触控翼栏，并左右双侧同步高度
                double minMediaTop = topPad + touchH + gap;
                double maxMediaTop = Math.Max(minMediaTop, bottomLimit - mediaH);
                double newMediaTop = Math.Clamp(_sideWingStartTop + dy, minMediaTop, maxMediaTop);
                _mediaWingSyncedTop = newMediaTop;

                double curTouchTop = Canvas.GetTop(touchWing);
                if (double.IsNaN(curTouchTop)) curTouchTop = topPad;
                double maxAllowedTouchTop = newMediaTop - gap - touchH;
                if (curTouchTop > maxAllowedTouchTop)
                    _touchWingSyncedTop = Math.Max(topPad, maxAllowedTouchTop);
            }
        }

        // 左右两侧翼栏实时同步高度与防重叠约束
        LayoutEdgeColumn(LeftTouchWing, GetActiveLeftMediaWing(), isLeft: true);
        LayoutEdgeColumn(RightTouchWing, GetActiveRightMediaWing(), isLeft: false);
        e.Handled = true;
    }

    private void SideWing_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingSideWing == null) return;
        _draggingSideWing = null;
        if (sender is FrameworkElement handle && handle.IsMouseCaptured)
            handle.ReleaseMouseCapture();
        e.Handled = true;
    }

    private async void BtnCloseCamera_Click(object sender, RoutedEventArgs e)
    {
        string? saved = InkArchiveService.ArchiveSnapshot("camera", new[] { InkCanvas.CurrentPage });
        if (_hasPhoneCastActive)
            StopPhoneCast();
        if (_hasCameraActive)
            await StopCameraAsync();
        if (saved != null)
            ShowToast("已自动保存展台笔迹，可在「工具 → 导入笔迹」恢复");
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

    private void StopAndClearVideo()
    {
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
        ThemedMessageBox.Show(this, $"视频解码失败：{e.ErrorException?.Message ?? "未知格式错误"}\n建议使用标准 H.264 MP4/WMV 视频。",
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
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SeewoInkBoard.Dialogs;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Settings;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private bool _isReady;
    private bool _isClosingAnimated;

    public event EventHandler? SettingsUpdated;
    public event EventHandler? ExitAppRequested;

    public SettingsWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        LoadFromSettings();
        _isReady = true;
        RefreshPreview();
        Services.TouchNumericDrag.AttachToWindow(this);
        Services.TouchScrollHelper.AttachToTree(this);
        Loaded += (_, _) =>
        {
            RootCardBorder.Opacity = 0;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            RootCardBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
            WindowScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
            WindowScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
            WindowTranslateTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
        };
    }

    private void LoadFromSettings()
    {
        // Pen & Debounce
        var b = _settings.Brush;
        StabilityPercentSlider.Value = Math.Clamp(b.StabilityPercent, 0.0, 100.0);
        MinDistSlider.Value = b.MinSampleDistance;
        OutlineSmoothSlider.Value = b.OutlineSmoothPasses;
        ChkVelocityPressure.IsChecked = b.EnableVelocityPressure;
        SyncStrokeEngineButtons();
        BtnPenThickRelative.IsChecked = _settings.PenThicknessMode == PenThicknessMode.RelativeToScreen;
        BtnPenThickAbsolute.IsChecked = _settings.PenThicknessMode == PenThicknessMode.AbsoluteCanvas;
        ChkInkGlow.IsChecked = _settings.EnableInkGlow;
        DefaultPenThicknessSlider.Value = Math.Clamp(_settings.LastPenThickness, 0.3, 26.0);
        HighlighterOpacitySlider.Value = Math.Clamp(_settings.HighlighterOpacity, 0.18, 0.85);
        EndTaperStrengthSlider.Value = b.EndTaperStrength;
        EndTaperLenSlider.Value = b.EndTaperLengthRatio;
        VelocitySensSlider.Value = b.VelocitySensitivity;
        CurveGammaSlider.Value = b.CurveGamma;
        MinWidthRatioSlider.Value = b.MinWidthRatio;
        MaxWidthRatioSlider.Value = b.MaxWidthRatio;
        ChkDwellTaperShorten.IsChecked = _settings.EnableDwellTaperShorten;
        DwellTaperSensSlider.Value = Math.Clamp(_settings.DwellTaperSensitivity, 0.40, 2.00);

        // Eraser
        BtnEraserVectorSplit.IsChecked = _settings.EraserMode == EraserMode.VectorSplit;
        BtnEraserWholeStroke.IsChecked = _settings.EraserMode == EraserMode.WholeStroke;
        BtnEraserShapeCircle.IsChecked = _settings.EraserShape == EraserShape.Circle;
        BtnEraserShapeRect.IsChecked = _settings.EraserShape == EraserShape.Rectangle;
        EraserRadiusSlider.Value = _settings.EraserRadius;

        // Shape Recognition
        var sr = _settings.ShapeRecognition;
        ChkCircleHoldLasso.IsChecked = _settings.EnableCircleHoldLasso;
        ChkShapeRecog.IsChecked = sr.Enabled;
        ChkShapeRecognizeLine.IsChecked = sr.RecognizeLine;
        ChkShapeRecognizeShapes.IsChecked = sr.RecognizeShapes;
        ChkShapeSnapAxis.IsChecked = sr.SnapAxis;
        HoldDelaySlider.Value = Math.Clamp(sr.HoldDelayMs, 150, 1500);
        ShapeSensSlider.Value = sr.Sensitivity;
        RegularPolySensSlider.Value = Math.Clamp(sr.RegularPolygonSensitivity > 0 ? sr.RegularPolygonSensitivity : 1.25, 0.50, 1.80);
        ChkEndpointSnap.IsChecked = _settings.EnableEndpointSnap;
        ChkPenEndpointSnap.IsChecked = _settings.EnablePenEndpointSnap;
        EndpointSnapDistSlider.Value = Math.Clamp(_settings.EndpointSnapDistancePx, 4.0, 22.0);

        // Laser
        var l = _settings.Laser;
        BtnLaserTrail.IsChecked = l.Mode == LaserMode.Trail;
        BtnLaserDot.IsChecked = l.Mode == LaserMode.Dot;
        ChkLaserHoldShape.IsChecked = _settings.EnableLaserHoldShapeRecognition;
        LaserFadeSlider.Value = l.FadeDurationMs;
        LaserSizeSlider.Value = Math.Clamp(l.Size, 2.5, 18.0);
        LaserHaloIntensitySlider.Value = l.HaloIntensity;
        LaserHaloSpreadSlider.Value = l.HaloSpread;

        // Whiteboard
        try
        {
            BoardColorPreviewBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_settings.LastBoardColorHex));
        }
        catch { }
        SyncGridStyleButtons();
        GridSpacingSlider.Value = Math.Clamp(_settings.WhiteboardGridSpacing, 24.0, 96.0);
        GridOpacitySlider.Value = Math.Clamp(_settings.WhiteboardGridOpacity, 0.08, 0.65);
        SyncPanModeButtons();
        ChkPreferCloseTwoFingerPanZoom.IsChecked = _settings.PreferCloseTwoFingerPanZoom;
        ScrollStepSlider.Value = Math.Clamp(_settings.WhiteboardScrollStep, 0.25, 1.60);
        PanSensitivitySlider.Value = Math.Clamp(_settings.TwoFingerPanSensitivity, 0.30, 2.50);
        ZoomSensitivitySlider.Value = Math.Clamp(_settings.TwoFingerZoomSensitivity, 0.30, 2.50);
        SyncMediaFitButtons();
        ChkDarkBackdropMedia.IsChecked = _settings.DarkBackdropForMedia;
        ChkPdfDefaultScroll.IsChecked = _settings.PdfDefaultScrollMode;
        ChkAllowCameraPdfSplit.IsChecked = _settings.AllowCameraPdfSplitScreen;
        ChkPreferHighResVisualizer.IsChecked = _settings.PreferHighResVisualizer;
        MaxZoomLimitSlider.Value = Math.Clamp(_settings.MaxZoomLimit, 3.5, 7.0);
        SyncMediaLayoutAndWingButtons();

        // Interaction & Appearance
        SyncStartupModeButtons();
        SyncStartupToolButtons();
        ChkOutsideClickClosePopover.IsChecked = _settings.EnableOutsideClickClosePopover;
        SyncThemeButtons();
        SyncIconPackButtons();
        DockScaleSlider.Value = Math.Clamp(_settings.DockScaleFactor, 0.75, 1.45);
        UiFontSizeSlider.Value = Math.Clamp(_settings.UiFontSize, 9.0, 18.0);
        UiIconSizeSlider.Value = Math.Clamp(_settings.UiIconSize, 13.0, 28.0);
        DockOpacitySlider.Value = Math.Clamp(_settings.DockOpacity, 0.65, 1.0);
        DockCornerRadiusSlider.Value = Math.Clamp(_settings.DockCornerRadius, 10.0, 28.0);
        DockBottomMarginSlider.Value = Math.Clamp(_settings.DockBottomMargin, 4.0, 240.0);
        ChkShowDockLabels.IsChecked = _settings.ShowDockButtonLabels;
        ChkShowDockQuickColors.IsChecked = _settings.ShowDockQuickColors;
        ChkDimDockCursor.IsChecked = _settings.DimDockInCursorMode;
        ChkFloatingBallAutoHide.IsChecked = _settings.FloatingBallAutoEdgeHide;
        ChkDualSideWings.IsChecked = _settings.EnableDualSideTouchWings;
        ChkShowStatusBadge.IsChecked = _settings.ShowStatusBadge;
        ChkShowPerfMonitor.IsChecked = _settings.ShowPerfMonitor;
        SyncSnapButtons();
        ChkPalmEraser.IsChecked = _settings.EnablePalmEraser;
        ChkPalmGroupDetection.IsChecked = _settings.EnablePalmGroupDetection;
        PalmThresholdSlider.Value = _settings.PalmThresholdPx;
        PalmSensitivitySlider.Value = Math.Clamp(_settings.PalmEraserSensitivity, 0.50, 2.40);
        ChkMultiUserInk.IsChecked = _settings.EnableMultiUserInk;
        ChkCursorSingleFingerPan.IsChecked = _settings.EnableCursorModeSingleFingerPan;
        ChkPptSync.IsChecked = _settings.EnablePptSync;
        ChkAutoClosePinco.IsChecked = _settings.AutoCloseSeewoPincoAnnotation;
        ChkAutoKillPinco.IsChecked = _settings.AutoKillSeewoPincoProcess;
        ChkAutoReplaceSeewoWb.IsChecked = _settings.AutoReplaceSeewoWhiteboard;
        ChkAutoReplaceSeewoCam.IsChecked = _settings.AutoReplaceSeewoCamera;
        ChkConfirmDeleteSticker.IsChecked = _settings.ConfirmBeforeDeleteSticker;

        // PPT & Automation
        ChkPptAutoSwitchPen.IsChecked = _settings.PptAutoSwitchPenOnShow;
        ChkPptShowFlipBtns.IsChecked = _settings.PptShowSideFlipButtons;
        ChkPptFlipBottomCorners.IsChecked = _settings.PptFlipButtonAtBottomCorners;
        PptFlipOffsetSlider.Value = Math.Clamp(_settings.PptFlipButtonOffsetY, -260.0, 260.0);
        ChkClearConfirm.IsChecked = _settings.EnableClearConfirm;
        ClearConfirmMinSlider.Value = Math.Clamp(_settings.ClearConfirmMinStrokes, 1, 50);
        ChkAutoSaveSnapshotOnClear.IsChecked = _settings.AutoSaveSnapshotOnClear;
        ChkDoubleTapClearToCursor.IsChecked = _settings.DoubleTapClearToCursor;
        ChkDrawingTabletSupport.IsChecked = _settings.EnableDrawingTabletSupport;
        ChkStylusInvertedEraser.IsChecked = _settings.EnableStylusInvertedEraser;
        InkReplaySpeedSlider.Value = Math.Clamp(_settings.InkReplaySpeed, 0.5, 4.0);
        ChkAutoMemOpt.IsChecked = _settings.AutoMemoryOptimize;
        AutoMemThresholdSlider.Value = Math.Clamp(_settings.AutoMemoryThresholdMb, 220, 1200);
        ChkRunAtStartup.IsChecked = _settings.RunAtWindowsStartup;
        ChkMinimizeToTray.IsChecked = _settings.MinimizeToTray;
        ChkCloseToTray.IsChecked = _settings.CloseToTray;
        ChkAutoCheckUpdate.IsChecked = _settings.AutoCheckUpdateOnStartup;
        UpdateFeedUrlBox.Text = _settings.UpdateFeedUrl;
        UpdateStatusHintText.Text = $"当前版本：v{Services.AutoUpdateService.GetCurrentVersionText()}";
        SyncPortableConfigStatus();

        // Home Quick Toggles
        SyncHomeQuickToggles();
        UpdateAllLabels();
    }

    private void SyncHomeQuickToggles()
    {
        HomeChkGlow.IsChecked = _settings.EnableInkGlow;
        HomeChkShapeRecog.IsChecked = _settings.ShapeRecognition.Enabled;
        HomeChkPalm.IsChecked = _settings.EnablePalmEraser;
        HomeChkMultiUser.IsChecked = _settings.EnableMultiUserInk;
        HomeChkPpt.IsChecked = _settings.EnablePptSync;
        SyncStartupToolButtons();
        SyncHomeSeewoTakeover();
    }

    private void SyncHomeSeewoTakeover()
    {
        if (HomeChkSeewoTakeover == null) return;
        bool anyOn = _settings.AutoCloseSeewoPincoAnnotation
            || _settings.AutoKillSeewoPincoProcess
            || _settings.AutoReplaceSeewoWhiteboard
            || _settings.AutoReplaceSeewoCamera;
        HomeChkSeewoTakeover.IsChecked = anyOn;
    }

    private void HomeSeewoTakeover_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _isReady = false;
        bool enable = HomeChkSeewoTakeover.IsChecked == true;
        _settings.AutoCloseSeewoPincoAnnotation = enable;
        _settings.AutoKillSeewoPincoProcess = enable;
        _settings.AutoReplaceSeewoWhiteboard = enable;
        _settings.AutoReplaceSeewoCamera = enable;
        ChkAutoClosePinco.IsChecked = enable;
        ChkAutoKillPinco.IsChecked = enable;
        ChkAutoReplaceSeewoWb.IsChecked = enable;
        ChkAutoReplaceSeewoCam.IsChecked = enable;
        _isReady = true;
        NotifyChanged();
    }

    private void UpdateAllLabels()
    {
        var b = _settings.Brush;
        StabilityPercentText.Text = $"{Math.Round(b.StabilityPercent)}%";
        MinDistText.Text = $"{b.MinSampleDistance:0.0} px";
        OutlineSmoothText.Text = $"{b.OutlineSmoothPasses} 轮";
        DefaultPenThicknessText.Text = $"{_settings.LastPenThickness:0.0} px";
        HighlighterOpacityText.Text = $"{Math.Round(_settings.HighlighterOpacity * 100)}%";
        EndTaperStrengthText.Text = $"{Math.Round(b.EndTaperStrength * 100)}%";
        EndTaperLenText.Text = $"{Math.Round(b.EndTaperLengthRatio * 100)}%";
        VelocitySensText.Text = $"{b.VelocitySensitivity:0.00}";
        CurveGammaText.Text = $"{b.CurveGamma:0.00}";
        MinWidthRatioText.Text = $"{Math.Round(b.MinWidthRatio * 100)}%";
        MaxWidthRatioText.Text = $"{Math.Round(b.MaxWidthRatio * 100)}%";
        DwellTaperSensText.Text = $"{_settings.DwellTaperSensitivity:0.0}x";

        EraserRadiusText.Text = $"{Math.Round(_settings.EraserRadius)} px";
        HoldDelayText.Text = $"{_settings.ShapeRecognition.HoldDelayMs} ms";
        ShapeSensText.Text = $"{_settings.ShapeRecognition.Sensitivity:0.00}";
        RegularPolySensText.Text = $"{_settings.ShapeRecognition.RegularPolygonSensitivity:0.00}";
        LaserFadeText.Text = $"{_settings.Laser.FadeDurationMs / 1000.0:0.0} s";
        LaserSizeText.Text = $"{_settings.Laser.Size:0.0} px";
        LaserHaloIntensityText.Text = $"{Math.Round(_settings.Laser.HaloIntensity * 100)}%";
        LaserHaloSpreadText.Text = $"{_settings.Laser.HaloSpread:0.0}x";

        GridSpacingText.Text = $"{Math.Round(_settings.WhiteboardGridSpacing)} px";
        GridOpacityText.Text = $"{Math.Round(_settings.WhiteboardGridOpacity * 100)}%";
        ScrollStepText.Text = $"{_settings.WhiteboardScrollStep:0.00}x";
        PanSensitivityText.Text = $"{_settings.TwoFingerPanSensitivity:0.00}x";
        ZoomSensitivityText.Text = $"{_settings.TwoFingerZoomSensitivity:0.00}x";
        MaxZoomLimitText.Text = $"{_settings.MaxZoomLimit:0.0}x";

        DockScaleText.Text = $"{Math.Round(_settings.DockScaleFactor * 100)}%";
        UiFontSizeText.Text = $"{_settings.UiFontSize:0.0} px";
        UiIconSizeText.Text = $"{Math.Round(_settings.UiIconSize)} px";
        DockOpacityText.Text = $"{Math.Round(_settings.DockOpacity * 100)}%";
        DockCornerRadiusText.Text = $"{Math.Round(_settings.DockCornerRadius)} px";
        DockBottomMarginText.Text = $"{Math.Round(_settings.DockBottomMargin)} px";
        PalmThresholdText.Text = $"{Math.Round(_settings.PalmThresholdPx)} px";
        PalmSensitivityText.Text = $"{Math.Round(_settings.PalmEraserSensitivity * 100)}%";
        EndpointSnapDistText.Text = $"{Math.Round(_settings.EndpointSnapDistancePx)} px";
        PptFlipOffsetText.Text = $"{Math.Round(_settings.PptFlipButtonOffsetY)} px";
        ClearConfirmMinText.Text = $"{_settings.ClearConfirmMinStrokes} 条";
        InkReplaySpeedText.Text = $"{_settings.InkReplaySpeed:0.0#}x";
        AutoMemThresholdText.Text = $"{_settings.AutoMemoryThresholdMb} MB";

        string themeName = _settings.ToolbarTheme switch
        {
            ToolbarTheme.ObsidianGlass => "深空暗黑",
            ToolbarTheme.SeewoCyan => "希沃冰珀",
            ToolbarTheme.ObsidianGold => "曜石鎏金",
            ToolbarTheme.MacFrosted => "极简胶囊",
            ToolbarTheme.ChalkboardEmerald => "黑板翠绿",
            ToolbarTheme.WarmPaper => "暖纸米白",
            ToolbarTheme.NordicBlue => "北欧冰蓝",
            ToolbarTheme.SakuraBlush => "樱花粉雾",
            ToolbarTheme.MidnightViolet => "星夜深紫",
            ToolbarTheme.LiquidCrystal => "冰川微光",
            ToolbarTheme.LiquidObsidian => "曜石薄雾",
            ToolbarTheme.LiquidAurora => "极光翠雾",
            ToolbarTheme.LiquidSunset => "晚霞轻纱",
            ToolbarTheme.LiquidNebula => "星云暮紫",
            _ => "清透浅色"
        };
        HomePillTheme.Text = $"主题：{themeName}";
        HomePillSnap.Text = _settings.EnableEndpointSnap ? "端点磁吸：已开" : "端点磁吸：关";
        var sysMem = Services.MemoryOptimizerService.GetSystemMemoryInfo();
        HomePillMemory.Text = sysMem.TotalMb > 0 ? $"系统内存：{sysMem.LoadPercent}%" : "系统内存：正常";

        string startLabel = _settings.StartupMode switch
        {
            StartupMode.Whiteboard => "启动默认进入教学白板",
            StartupMode.ScreenCursor => "启动默认鼠标穿透",
            _ => "启动默认进入桌面批注"
        };
        HomeSummaryText.Text =
            $"拉普拉斯去抖 {b.DebouncePasses} 轮 · " +
            $"{(_settings.ShapeRecognition.Enabled ? "图形识别已就绪" : "图形识别已关闭")} · " +
            $"{startLabel}";
    }

    private void RefreshPreview()
    {
        PreviewPath.Data = SeewoStrokeAlgorithm.BuildCurvePreviewGeometry(_settings.Brush, 620, 78, Math.Clamp(_settings.LastPenThickness * 1.15, 5.0, 14.0), PenStyle.SeewoCalligraphy);
    }

    private void NotifyChanged()
    {
        UpdateAllLabels();
        SettingsUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingAnimated) return;
        _isClosingAnimated = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        fade.Completed += (_, _) => Close();
        RootCardBorder.BeginAnimation(OpacityProperty, fade);
        WindowScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        WindowScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        WindowTranslateTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 12, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
    }

    private void BtnExitApp_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingAnimated) return;
        _isClosingAnimated = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            Close();
            ExitAppRequested?.Invoke(this, EventArgs.Empty);
        };
        RootCardBorder.BeginAnimation(OpacityProperty, fade);
        WindowScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        WindowScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
    }

    private void NavigateTo(string tag)
    {
        NavHome.IsChecked = tag == "Home";
        NavPen.IsChecked = tag == "Pen";
        NavShape.IsChecked = tag == "Shape";
        NavLaser.IsChecked = tag == "Laser";
        NavWhiteboard.IsChecked = tag == "Whiteboard";
        NavInteraction.IsChecked = tag == "Interaction";
        NavTouch.IsChecked = tag == "Touch";
        NavAutomation.IsChecked = tag == "Automation";
        NavAbout.IsChecked = tag == "About";

        PanelHome.Visibility = tag == "Home" ? Visibility.Visible : Visibility.Collapsed;
        PanelPen.Visibility = tag == "Pen" ? Visibility.Visible : Visibility.Collapsed;
        PanelShape.Visibility = tag == "Shape" ? Visibility.Visible : Visibility.Collapsed;
        PanelLaser.Visibility = tag == "Laser" ? Visibility.Visible : Visibility.Collapsed;
        PanelWhiteboard.Visibility = tag == "Whiteboard" ? Visibility.Visible : Visibility.Collapsed;
        PanelInteraction.Visibility = tag == "Interaction" ? Visibility.Visible : Visibility.Collapsed;
        PanelTouch.Visibility = tag == "Touch" ? Visibility.Visible : Visibility.Collapsed;
        PanelAutomation.Visibility = tag == "Automation" ? Visibility.Visible : Visibility.Collapsed;
        PanelAbout.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;

        (PageHeaderTitle.Text, PageHeaderSubtitle.Text) = tag switch
        {
            "Pen" => ("画笔与橡皮", "精细调节类希沃笔锋曲线、拉普拉斯去抖、荧光笔与橡皮擦行为"),
            "Shape" => ("图形与吸附", "独立开关平常书写自动直线/图形、端点磁吸及停顿规整"),
            "Laser" => ("激光笔", "调节外光晕强度与范围、统一白芯光束粗细及拖尾淡出时长"),
            "Whiteboard" => ("白板与媒体", "白板底色、五种纸张底纹、双指漫游及展台/PDF 分屏布局"),
            "Interaction" => ("外观与底栏", "15 套全局主题（含 5 套晶透薄雾）、底栏圆角、吸附与双侧触控翼栏"),
            "Touch" => ("触控与手掌擦", "ICC-CE 手掌擦面积阈值、多点聚合手掌检测与多人同屏独立书写"),
            "Automation" => ("PPT / WPS 与系统", "适配 Office PPT 与 WPS 2019 / 教育版 2019 / 教育版 365、希沃品课与内存自清理"),
            "About" => ("快捷键与关于", "课堂快捷操作指南与出厂配置管理"),
            _ => ("主页概览", "所有更改即时生效并自动保存")
        };

        var fade = new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        PageHost.BeginAnimation(OpacityProperty, fade);
        PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void NavTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag)
            NavigateTo(tag);
    }

    private void QuickJump_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
            NavigateTo(tag);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        string q = SearchBox.Text.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q)) return;

        if (q.Contains("手掌") || q.Contains("多人") || q.Contains("多指") || q.Contains("贴纸") || q.Contains("触控"))
            NavigateTo("Touch");
        else if (q.Contains("ppt") || q.Contains("wps") || q.Contains("自启") || q.Contains("开机") || q.Contains("内存") || q.Contains("清屏") || q.Contains("导出") || q.Contains("导入") || q.Contains("自动") || q.Contains("品课"))
            NavigateTo("Automation");
        else if (q.Contains("白板") || q.Contains("网格") || q.Contains("底色") || q.Contains("点阵") || q.Contains("自适应") || q.Contains("传屏") || q.Contains("展台") || q.Contains("滚动") || q.Contains("双指") || q.Contains("pdf"))
            NavigateTo("Whiteboard");
        else if (q.Contains("去抖") || q.Contains("稳定") || q.Contains("笔") || q.Contains("平头") || q.Contains("顿笔") || q.Contains("荧光") || q.Contains("橡皮") || q.Contains("压感") || q.Contains("粗细"))
            NavigateTo("Pen");
        else if (q.Contains("图") && !q.Contains("图标"))
            NavigateTo("Shape");
        else if (q.Contains("抛物线") || q.Contains("折线") || q.Contains("识别") || q.Contains("多边形") || q.Contains("菱形") || q.Contains("矩形") || q.Contains("直线") || q.Contains("端点"))
            NavigateTo("Shape");
        else if (q.Contains("激光") || q.Contains("拖尾") || q.Contains("光晕") || q.Contains("白芯"))
            NavigateTo("Laser");
        else if (q.Contains("启动") || q.Contains("主题") || q.Contains("晶透") || q.Contains("薄雾") || q.Contains("缩放") || q.Contains("ui") || q.Contains("字体") || q.Contains("大小") || q.Contains("透明") || q.Contains("底栏") || q.Contains("圆角") || q.Contains("图标") || q.Contains("颜色") || q.Contains("快捷") || q.Contains("翼栏") || q.Contains("吸附"))
            NavigateTo("Interaction");
        else if (q.Contains("快捷") || q.Contains("关于") || q.Contains("重置"))
            NavigateTo("About");
    }

    private void HomeQuickToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _isReady = false;
        _settings.EnableInkGlow = HomeChkGlow.IsChecked == true;
        _settings.ShapeRecognition.Enabled = HomeChkShapeRecog.IsChecked == true;
        _settings.EnablePalmEraser = HomeChkPalm.IsChecked == true;
        _settings.EnableMultiUserInk = HomeChkMultiUser.IsChecked == true;
        _settings.EnablePptSync = HomeChkPpt.IsChecked == true;

        ChkInkGlow.IsChecked = _settings.EnableInkGlow;
        ChkShapeRecog.IsChecked = _settings.ShapeRecognition.Enabled;
        ChkPalmEraser.IsChecked = _settings.EnablePalmEraser;
        ChkMultiUserInk.IsChecked = _settings.EnableMultiUserInk;
        ChkPptSync.IsChecked = _settings.EnablePptSync;
        ChkAutoClosePinco.IsChecked = _settings.AutoCloseSeewoPincoAnnotation;
        ChkAutoKillPinco.IsChecked = _settings.AutoKillSeewoPincoProcess;
        ChkAutoReplaceSeewoWb.IsChecked = _settings.AutoReplaceSeewoWhiteboard;
        ChkAutoReplaceSeewoCam.IsChecked = _settings.AutoReplaceSeewoCamera;
        ChkConfirmDeleteSticker.IsChecked = _settings.ConfirmBeforeDeleteSticker;
        _isReady = true;
        NotifyChanged();
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string preset)
            return;

        var keepEngine = _settings.Brush.StrokeEngine;
        _settings.Brush = preset switch
        {
            "Balanced" => BrushCurveConfig.BalancedBoard(),
            "Sharp" => BrushCurveConfig.SharpCalligraphy(),
            "FastFlick" => BrushCurveConfig.FastFlick(),
            "AntiShake" => BrushCurveConfig.AntiShakeSmooth(),
            _ => BrushCurveConfig.SeewoClassic()
        };
        _settings.Brush.StrokeEngine = keepEngine;

        _isReady = false;
        LoadFromSettings();
        _isReady = true;
        RefreshPreview();
        NotifyChanged();
    }

    private void BrushSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;

        var b = _settings.Brush;
        b.StabilityPercent = Math.Round(StabilityPercentSlider.Value);
        b.DebouncePasses = (int)Math.Round(b.StabilityPercent / 100.0 * 6.0);
        b.MinSampleDistance = MinDistSlider.Value;
        b.OutlineSmoothPasses = (int)Math.Round(OutlineSmoothSlider.Value);
        _settings.LastPenThickness = DefaultPenThicknessSlider.Value;
        _settings.HighlighterOpacity = HighlighterOpacitySlider.Value;
        b.EndTaperStrength = EndTaperStrengthSlider.Value;
        b.EndTaperLengthRatio = EndTaperLenSlider.Value;
        b.VelocitySensitivity = VelocitySensSlider.Value;
        b.CurveGamma = CurveGammaSlider.Value;
        b.MinWidthRatio = MinWidthRatioSlider.Value;
        b.MaxWidthRatio = MaxWidthRatioSlider.Value;
        _settings.DwellTaperSensitivity = Math.Round(DwellTaperSensSlider.Value, 2);

        RefreshPreview();
        NotifyChanged();
    }

    private void BrushCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _isReady = false;
        _settings.Brush.EnableVelocityPressure = ChkVelocityPressure.IsChecked == true;
        _settings.EnableInkGlow = ChkInkGlow.IsChecked == true;
        _settings.EnableDwellTaperShorten = ChkDwellTaperShorten.IsChecked == true;
        HomeChkGlow.IsChecked = _settings.EnableInkGlow;
        _isReady = true;
        RefreshPreview();
        NotifyChanged();
    }

    private void SyncStrokeEngineButtons()
    {
        var engine = _settings.Brush.StrokeEngine;
        BtnSettingsEngineLaserFluid.IsChecked = engine == CalligraphyStrokeEngine.LaserFluid;
        BtnSettingsEngineNewKaiti.IsChecked = engine == CalligraphyStrokeEngine.NewKaiti;
        BtnSettingsEngineLegacy.IsChecked = engine == CalligraphyStrokeEngine.Legacy;
    }

    private void StrokeEngine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<CalligraphyStrokeEngine>(tag, out var engine))
        {
            _settings.Brush.StrokeEngine = engine;
            SyncStrokeEngineButtons();
            RefreshPreview();
            NotifyChanged();
        }
    }

    private void PenThicknessMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<PenThicknessMode>(tag, out var mode))
        {
            _settings.PenThicknessMode = mode;
            BtnPenThickRelative.IsChecked = mode == PenThicknessMode.RelativeToScreen;
            BtnPenThickAbsolute.IsChecked = mode == PenThicknessMode.AbsoluteCanvas;
            NotifyChanged();
        }
    }

    private void EraserMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<EraserMode>(tag, out var mode))
        {
            _settings.EraserMode = mode;
            BtnEraserVectorSplit.IsChecked = mode == EraserMode.VectorSplit;
            BtnEraserWholeStroke.IsChecked = mode == EraserMode.WholeStroke;
            NotifyChanged();
        }
    }

    private void EraserShape_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<EraserShape>(tag, out var shape))
        {
            _settings.EraserShape = shape;
            BtnEraserShapeCircle.IsChecked = shape == EraserShape.Circle;
            BtnEraserShapeRect.IsChecked = shape == EraserShape.Rectangle;
            NotifyChanged();
        }
    }

    private void EraserRadius_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.EraserRadius = EraserRadiusSlider.Value;
        NotifyChanged();
    }

    private void ShapeConfig_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _isReady = false;
        _settings.EnableCircleHoldLasso = ChkCircleHoldLasso.IsChecked == true;
        _settings.ShapeRecognition.Enabled = ChkShapeRecog.IsChecked == true;
        _settings.ShapeRecognition.RecognizeLine = ChkShapeRecognizeLine.IsChecked == true;
        _settings.ShapeRecognition.RecognizeShapes = ChkShapeRecognizeShapes.IsChecked == true;
        _settings.ShapeRecognition.SnapAxis = ChkShapeSnapAxis.IsChecked == true;
        _settings.EnableEndpointSnap = ChkEndpointSnap.IsChecked == true;
        _settings.EnablePenEndpointSnap = ChkPenEndpointSnap.IsChecked == true;
        HomeChkShapeRecog.IsChecked = _settings.ShapeRecognition.Enabled;
        _isReady = true;
        NotifyChanged();
    }

    private void ShapeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.ShapeRecognition.HoldDelayMs = (int)Math.Round(HoldDelaySlider.Value);
        _settings.ShapeRecognition.Sensitivity = ShapeSensSlider.Value;
        _settings.ShapeRecognition.RegularPolygonSensitivity = Math.Round(RegularPolySensSlider.Value, 2);
        _settings.EndpointSnapDistancePx = EndpointSnapDistSlider.Value;
        NotifyChanged();
    }

    private void LaserMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<LaserMode>(tag, out var mode))
        {
            _settings.Laser.Mode = mode;
            BtnLaserTrail.IsChecked = mode == LaserMode.Trail;
            BtnLaserDot.IsChecked = mode == LaserMode.Dot;
            NotifyChanged();
        }
    }

    private void LaserCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _settings.EnableLaserHoldShapeRecognition = ChkLaserHoldShape.IsChecked == true;
        NotifyChanged();
    }

    private void LaserColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            _settings.Laser.Color = (Color)ColorConverter.ConvertFromString(hex);
            NotifyChanged();
        }
    }

    private void BtnCustomLaserColor_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ColorPickerWindow(_settings.Laser.Color) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            _settings.Laser.Color = picker.SelectedColor;
            NotifyChanged();
        }
    }

    private void LaserSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.Laser.FadeDurationMs = LaserFadeSlider.Value;
        _settings.Laser.Size = LaserSizeSlider.Value;
        _settings.Laser.HaloIntensity = LaserHaloIntensitySlider.Value;
        _settings.Laser.HaloSpread = LaserHaloSpreadSlider.Value;
        NotifyChanged();
    }

    // Whiteboard tab handlers
    private void BoardColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            _settings.LastBoardColorHex = hex;
            try
            {
                BoardColorPreviewBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            }
            catch { }
            NotifyChanged();
        }
    }

    private void BtnCustomBoardColor_Click(object sender, RoutedEventArgs e)
    {
        Color current = Color.FromRgb(29, 60, 52);
        try { current = (Color)ColorConverter.ConvertFromString(_settings.LastBoardColorHex); } catch { }
        var picker = new ColorPickerWindow(current) { Owner = this };
        if (picker.ShowDialog() == true)
        {
            var c = picker.SelectedColor;
            _settings.LastBoardColorHex = $"#FF{c.R:X2}{c.G:X2}{c.B:X2}";
            BoardColorPreviewBadge.Background = new SolidColorBrush(c);
            NotifyChanged();
        }
    }

    private void SyncGridStyleButtons()
    {
        GridStyleNoneBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.None;
        GridStyleGridBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.Grid;
        GridStyleDotBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.Dot;
        GridStyleRuledBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.Ruled;
        GridStyleCrossBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.Cross;
        GridStyleTianZiGeBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.TianZiGe;
        GridStyleMiZiGeBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.MiZiGe;
        GridStyleFourLineThreeBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.FourLineThreeGrid;
        GridStyleMusicStaffBtn.IsChecked = _settings.WhiteboardGridStyle == WhiteboardGridStyle.MusicStaff;
    }

    private void GridStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<WhiteboardGridStyle>(tag, out var style))
        {
            _settings.WhiteboardGridStyle = style;
            SyncGridStyleButtons();
            NotifyChanged();
        }
    }

    private void WhiteboardSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.WhiteboardGridSpacing = GridSpacingSlider.Value;
        _settings.WhiteboardGridOpacity = GridOpacitySlider.Value;
        _settings.WhiteboardScrollStep = ScrollStepSlider.Value;
        _settings.TwoFingerPanSensitivity = Math.Round(PanSensitivitySlider.Value, 2);
        _settings.TwoFingerZoomSensitivity = Math.Round(ZoomSensitivitySlider.Value, 2);
        _settings.MaxZoomLimit = Math.Round(MaxZoomLimitSlider.Value, 1);
        NotifyChanged();
    }

    private void SyncMediaFitButtons()
    {
        MediaFitUniformBtn.IsChecked = _settings.MediaFitMode == MediaFitMode.Uniform;
        MediaFitFillBtn.IsChecked = _settings.MediaFitMode == MediaFitMode.UniformToFill;
    }

    private void MediaFitMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<MediaFitMode>(tag, out var mode))
        {
            _settings.MediaFitMode = mode;
            SyncMediaFitButtons();
            NotifyChanged();
        }
    }

    private void WhiteboardCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _settings.DarkBackdropForMedia = ChkDarkBackdropMedia.IsChecked == true;
        _settings.PdfDefaultScrollMode = ChkPdfDefaultScroll.IsChecked == true;
        _settings.AllowCameraPdfSplitScreen = ChkAllowCameraPdfSplit.IsChecked == true;
        _settings.PreferCloseTwoFingerPanZoom = ChkPreferCloseTwoFingerPanZoom.IsChecked == true;
        _settings.PreferHighResVisualizer = ChkPreferHighResVisualizer.IsChecked == true;
        NotifyChanged();
    }

    private void SyncMediaLayoutAndWingButtons()
    {
        MediaBarBothBtn.IsChecked = _settings.MediaToolbarLayout == MediaToolbarLayoutMode.BothSides;
        MediaBarBottomSideBtn.IsChecked = _settings.MediaToolbarLayout == MediaToolbarLayoutMode.BottomAndLeft;
        MediaBarLeftOnlyBtn.IsChecked = _settings.MediaToolbarLayout == MediaToolbarLayoutMode.LeftOnly;

        WingNoneBtn.IsChecked = _settings.TouchWingMode == TouchWingPlacementMode.None;
        WingLeftBtn.IsChecked = _settings.TouchWingMode == TouchWingPlacementMode.LeftOnly;
        WingRightBtn.IsChecked = _settings.TouchWingMode == TouchWingPlacementMode.RightOnly;
        WingBothBtn.IsChecked = _settings.TouchWingMode == TouchWingPlacementMode.Both;
    }

    private void MediaToolbarLayout_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<MediaToolbarLayoutMode>(tag, out var mode))
        {
            _settings.MediaToolbarLayout = mode;
            SyncMediaLayoutAndWingButtons();
            NotifyChanged();
        }
    }

    private void TouchWingMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<TouchWingPlacementMode>(tag, out var mode))
        {
            _settings.TouchWingMode = mode;
            _settings.EnableDualSideTouchWings = mode != TouchWingPlacementMode.None;
            SyncMediaLayoutAndWingButtons();
            NotifyChanged();
        }
    }

    // Interaction & Appearance handlers
    private void SyncStartupModeButtons()
    {
        StartupAnnotationBtn.IsChecked = _settings.StartupMode == StartupMode.ScreenAnnotation;
        StartupWhiteboardBtn.IsChecked = _settings.StartupMode == StartupMode.Whiteboard;
        StartupCursorBtn.IsChecked = _settings.StartupMode == StartupMode.ScreenCursor;
    }

    private void SyncStartupToolButtons()
    {
        bool openPen = _settings.DefaultOpenPenOnStartup;
        if (HomeStartupToolCursorBtn != null) HomeStartupToolCursorBtn.IsChecked = !openPen;
        if (HomeStartupToolPenBtn != null) HomeStartupToolPenBtn.IsChecked = openPen;
        if (BtnStartupToolCursor != null) BtnStartupToolCursor.IsChecked = !openPen;
        if (BtnStartupToolPen != null) BtnStartupToolPen.IsChecked = openPen;
    }

    private void StartupTool_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        if (sender is ToggleButton btn && btn.Tag is string tag)
        {
            bool openPen = string.Equals(tag, "Pen", StringComparison.OrdinalIgnoreCase);
            _settings.DefaultOpenPenOnStartup = openPen;
            if (!openPen && _settings.StartupMode == StartupMode.ScreenAnnotation)
                _settings.StartupMode = StartupMode.ScreenCursor;
            else if (openPen && _settings.StartupMode == StartupMode.ScreenCursor)
                _settings.StartupMode = StartupMode.ScreenAnnotation;
            SyncStartupModeButtons();
            SyncStartupToolButtons();
            NotifyChanged();
        }
    }

    private void StartupMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<StartupMode>(tag, out var mode))
        {
            _settings.StartupMode = mode;
            if (mode == StartupMode.ScreenCursor)
                _settings.DefaultOpenPenOnStartup = false;
            else if (mode == StartupMode.ScreenAnnotation)
                _settings.DefaultOpenPenOnStartup = true;
            SyncStartupModeButtons();
            SyncStartupToolButtons();
            NotifyChanged();
        }
    }

    private void SyncThemeButtons()
    {
        ThemeArtistryBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.ArtistryLight;
        ThemeObsidianBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.ObsidianGlass;
        ThemeSeewoCyanBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.SeewoCyan;
        ThemeObsidianGoldBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.ObsidianGold;
        ThemeMacBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.MacFrosted;
        ThemeEmeraldBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.ChalkboardEmerald;
        ThemeWarmPaperBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.WarmPaper;
        ThemeNordicBlueBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.NordicBlue;
        ThemeSakuraBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.SakuraBlush;
        ThemeVioletBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.MidnightViolet;
        ThemeLiquidCrystalBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.LiquidCrystal;
        ThemeLiquidObsidianBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.LiquidObsidian;
        ThemeLiquidAuroraBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.LiquidAurora;
        ThemeLiquidSunsetBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.LiquidSunset;
        ThemeLiquidNebulaBtn.IsChecked = _settings.ToolbarTheme == ToolbarTheme.LiquidNebula;
        Services.IconPackManager.ApplyIconPackOnly(SidebarNavPanel, _settings.IconPack);
    }

    private void SyncIconPackButtons()
    {
        IconPackFluentRegularBtn.IsChecked = _settings.IconPack == IconPackStyle.FluentRegular;
        IconPackFluentFilledBtn.IsChecked = _settings.IconPack == IconPackStyle.FluentFilled;
        IconPackLucideRoundedBtn.IsChecked = _settings.IconPack == IconPackStyle.LucideRounded;
        IconPackPhosphorDuotoneBtn.IsChecked = _settings.IconPack == IconPackStyle.PhosphorDuotone;
        IconPackMaterialSharpBtn.IsChecked = _settings.IconPack == IconPackStyle.MaterialSharp;
        Services.IconPackManager.ApplyIconPackOnly(SidebarNavPanel, _settings.IconPack);
    }

    private void IconPack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<IconPackStyle>(tag, out var pack))
        {
            _settings.IconPack = pack;
            SyncIconPackButtons();
            NotifyChanged();
        }
    }

    private void ToolbarTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<ToolbarTheme>(tag, out var theme))
        {
            _settings.ToolbarTheme = theme;
            SyncThemeButtons();
            NotifyChanged();
        }
    }

    private void DockAppearanceSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.DockScaleFactor = DockScaleSlider.Value;
        _settings.UiFontSize = UiFontSizeSlider.Value;
        _settings.UiIconSize = UiIconSizeSlider.Value;
        _settings.DockOpacity = DockOpacitySlider.Value;
        _settings.DockCornerRadius = DockCornerRadiusSlider.Value;
        _settings.DockBottomMargin = DockBottomMarginSlider.Value;
        NotifyChanged();
    }

    private void SyncSnapButtons()
    {
        SnapBottomCenterBtn.IsChecked = _settings.DockSnapMode == DockSnapMode.BottomCenter;
        SnapBottomLeftBtn.IsChecked = _settings.DockSnapMode == DockSnapMode.BottomLeft;
        SnapBottomRightBtn.IsChecked = _settings.DockSnapMode == DockSnapMode.BottomRight;
        SnapManualBtn.IsChecked = _settings.DockSnapMode == DockSnapMode.Manual;
    }

    private void SnapMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<DockSnapMode>(tag, out var mode))
        {
            _settings.DockSnapMode = mode;
            SyncSnapButtons();
            NotifyChanged();
        }
    }

    private void SyncPanModeButtons()
    {
        PanTwoFingerBtn.IsChecked = _settings.WhiteboardPanMode == WhiteboardPanMode.TwoFingerPan;
        PanScrollDownBtn.IsChecked = _settings.WhiteboardPanMode == WhiteboardPanMode.ScrollDownOnly;
        PanDisabledBtn.IsChecked = _settings.WhiteboardPanMode == WhiteboardPanMode.Disabled;
    }

    private void PanMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag && Enum.TryParse<WhiteboardPanMode>(tag, out var mode))
        {
            _settings.WhiteboardPanMode = mode;
            SyncPanModeButtons();
            NotifyChanged();
        }
    }

    private void Interaction_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _isReady = false;
        _settings.EnablePalmEraser = ChkPalmEraser.IsChecked == true;
        _settings.EnablePalmGroupDetection = ChkPalmGroupDetection.IsChecked == true;
        _settings.EnableMultiUserInk = ChkMultiUserInk.IsChecked == true;
        _settings.EnableCursorModeSingleFingerPan = ChkCursorSingleFingerPan.IsChecked == true;
        _settings.EnableOutsideClickClosePopover = ChkOutsideClickClosePopover.IsChecked == true;
        _settings.EnablePptSync = ChkPptSync.IsChecked == true;
        _settings.AutoCloseSeewoPincoAnnotation = ChkAutoClosePinco.IsChecked == true;
        _settings.AutoKillSeewoPincoProcess = ChkAutoKillPinco.IsChecked == true;
        _settings.AutoReplaceSeewoWhiteboard = ChkAutoReplaceSeewoWb.IsChecked == true;
        _settings.AutoReplaceSeewoCamera = ChkAutoReplaceSeewoCam.IsChecked == true;
        SyncHomeSeewoTakeover();
        _settings.MinimizeToTray = ChkMinimizeToTray.IsChecked == true;
        _settings.CloseToTray = ChkCloseToTray.IsChecked == true;
        _settings.ConfirmBeforeDeleteSticker = ChkConfirmDeleteSticker.IsChecked == true;
        _settings.ShowStatusBadge = ChkShowStatusBadge.IsChecked == true;
        _settings.ShowPerfMonitor = ChkShowPerfMonitor.IsChecked == true;
        _settings.ShowDockButtonLabels = ChkShowDockLabels.IsChecked == true;
        _settings.ShowDockQuickColors = ChkShowDockQuickColors.IsChecked == true;
        _settings.DimDockInCursorMode = ChkDimDockCursor.IsChecked == true;
        _settings.FloatingBallAutoEdgeHide = ChkFloatingBallAutoHide.IsChecked == true;
        _settings.EnableDualSideTouchWings = ChkDualSideWings.IsChecked == true;
        if (!_settings.EnableDualSideTouchWings)
            _settings.TouchWingMode = TouchWingPlacementMode.None;
        else if (_settings.TouchWingMode == TouchWingPlacementMode.None)
            _settings.TouchWingMode = TouchWingPlacementMode.Both;
        SyncMediaLayoutAndWingButtons();
        HomeChkPalm.IsChecked = _settings.EnablePalmEraser;
        HomeChkMultiUser.IsChecked = _settings.EnableMultiUserInk;
        HomeChkPpt.IsChecked = _settings.EnablePptSync;
        _isReady = true;
        NotifyChanged();
    }

    private void Automation_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        _settings.PptAutoSwitchPenOnShow = ChkPptAutoSwitchPen.IsChecked == true;
        _settings.PptShowSideFlipButtons = ChkPptShowFlipBtns.IsChecked == true;
        _settings.PptFlipButtonAtBottomCorners = ChkPptFlipBottomCorners.IsChecked == true;
        _settings.AutoCheckUpdateOnStartup = ChkAutoCheckUpdate.IsChecked == true;
        _settings.EnableClearConfirm = ChkClearConfirm.IsChecked == true;
        _settings.AutoSaveSnapshotOnClear = ChkAutoSaveSnapshotOnClear.IsChecked == true;
        _settings.DoubleTapClearToCursor = ChkDoubleTapClearToCursor.IsChecked == true;
        _settings.EnableDrawingTabletSupport = ChkDrawingTabletSupport.IsChecked == true;
        _settings.EnableStylusInvertedEraser = ChkStylusInvertedEraser.IsChecked == true;
        _settings.AutoMemoryOptimize = ChkAutoMemOpt.IsChecked == true;
        NotifyChanged();
    }

    private void AutomationSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.PptFlipButtonOffsetY = PptFlipOffsetSlider.Value;
        _settings.ClearConfirmMinStrokes = (int)Math.Round(ClearConfirmMinSlider.Value);
        _settings.InkReplaySpeed = Math.Round(InkReplaySpeedSlider.Value, 2);
        _settings.AutoMemoryThresholdMb = (int)Math.Round(AutoMemThresholdSlider.Value);
        NotifyChanged();
    }

    private void BtnOpenAutoSaveDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Services.AppDataPaths.AutoSnapshotsDir;
            System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch { }
    }

    private void ChkRunAtStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        bool want = ChkRunAtStartup.IsChecked == true;
        if (Services.SettingsPersistence.ApplyWindowsStartup(want))
        {
            _settings.RunAtWindowsStartup = want;
            NotifyChanged();
            SyncPortableConfigStatus();
            var env = Services.AppDataPaths.GetEnvironmentInfo();
            if (want && env.IsDeepFreezeDetected)
            {
                ThemedMessageBox.Show(this,
                    $"已写入开机自启项。由于检测到「{env.DetectedProtectionName}」，若当前处于冻结状态，C 盘重启后注册表将被还原。\n\n请在机房管理员【解冻期】运行一次「📜 导出解冻自启脚本」或在解冻后重新打开此开关，即可永久开机自启。",
                    "冰点还原开机自启提示",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        else
        {
            _isReady = false;
            ChkRunAtStartup.IsChecked = _settings.RunAtWindowsStartup;
            _isReady = true;
            ThemedMessageBox.Show(this, "无法写入 Windows 自启动项，请检查安全软件拦截状态。", "开机自启", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnExportConfig_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 InkFlow 配置文件",
            Filter = "JSON 配置文件 (*.json)|*.json",
            FileName = $"InkFlow_Profile_{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) == true)
        {
            if (Services.SettingsPersistence.ExportToFile(_settings, dlg.FileName))
                ThemedMessageBox.Show(this, $"已成功导出配置至：\n{dlg.FileName}", "导出配置", MessageBoxButton.OK, MessageBoxImage.Information);
            else
                ThemedMessageBox.Show(this, "导出配置失败，请检查目标路径权限。", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnImportConfig_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入 InkFlow 配置文件",
            Filter = "JSON 配置文件 (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) == true)
        {
            if (Services.SettingsPersistence.ImportInto(_settings, dlg.FileName))
            {
                _isReady = false;
                LoadFromSettings();
                _isReady = true;
                RefreshPreview();
                NotifyChanged();
                ThemedMessageBox.Show(this, "配置导入成功，已立即生效！", "导入配置", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                ThemedMessageBox.Show(this, "配置文件格式无效或无法读取。", "导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void BtnOpenConfigDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Services.SettingsPersistence.GetConfigDirectory(),
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void SyncPortableConfigStatus()
    {
        var env = Services.AppDataPaths.GetEnvironmentInfo();
        BtnPortableConfigToggle.Content = env.IsPortableMode ? "切回默认目录" : "启用程序目录便携";

        string protText = env.IsDeepFreezeDetected
            ? $"已检测到还原环境：{env.DetectedProtectionName}"
            : "未检测到活跃还原驱动";
        string modeDesc = env.IsPortableMode
            ? (env.IsAppOnSystemDrive
                ? "绿色便携模式（程序与全部数据在 C 盘同目录，建议一键迁移至 D 盘彻底抗还原）"
                : $"非系统盘绿色便携（程序与数据均在 {env.AppDriveRoot}，完全免疫 C 盘冰点还原）")
            : (env.IsAutoRedirectedToVault
                ? $"非 C 盘保险库模式（程序在 {env.AppDriveRoot}，全部配置/贴纸/闪卡/笔迹自动保存在 {env.DataRoot}，免疫 C 盘还原）"
                : $"默认 C 盘模式（全部数据当前保存在 {env.DataRoot}；若开启 C 盘还原，重启将会丢失）");

        string drivesHint = env.AvailableNonSystemDrives.Count > 0
            ? $"可用非系统盘：{string.Join("、", env.AvailableNonSystemDrives)}"
            : "未检测到其它可写本地磁盘（可使用 U 盘或仅迁移配置导出）";

        PortableConfigStatusText.Text = $"{protText} · {modeDesc}\n包含设置、贴纸库、闪卡、自动保存、计分板与自选色板 · {drivesHint}";

        bool regOn = Services.SettingsPersistence.IsWindowsStartupRegistered(out string? regCmd);
        if (regOn)
        {
            DeepFreezeStartupStatusText.Text = env.IsDeepFreezeDetected
                ? $"开机自启：已写入注册表（{regCmd}）— 注意：若当前为冰点冻结状态，重启会失效，需在解冻期执行自启脚本"
                : $"开机自启：已启用（{regCmd}）";
        }
        else
        {
            DeepFreezeStartupStatusText.Text = env.IsDeepFreezeDetected
                ? "开机自启：未生效（若因 C 盘还原失效，迁移至非 C 盘后可在冰点解冻期运行「导出解冻自启脚本」永久恢复）"
                : "开机自启：未启用";
        }

        BtnMigrateAppToNonC.IsEnabled = env.AvailableNonSystemDrives.Count > 0;
        BtnMigrateDataToVault.IsEnabled = env.AvailableNonSystemDrives.Count > 0;
    }

    private void BtnTogglePortableConfig_Click(object sender, RoutedEventArgs e)
    {
        if (Services.SettingsPersistence.IsUsingPortableConfig)
        {
            Services.SettingsPersistence.DisablePortableConfig(_settings);
            SyncPortableConfigStatus();
            ThemedMessageBox.Show(this, $"已关闭程序目录便携模式。\n当前数据目录：{Services.AppDataPaths.DataRoot}", "配置存储位置", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (Services.SettingsPersistence.EnablePortableConfig(_settings))
        {
            SyncPortableConfigStatus();
            var env = Services.AppDataPaths.GetEnvironmentInfo();
            string tip = env.IsAppOnSystemDrive
                ? "注意：当前程序仍在 C 盘，建议再点击「🚀 迁移程序+数据到非C盘」以彻底免疫 C 盘冰点还原。"
                : "当前程序已在非还原盘运行，重启后全部数据与设置永不丢失！";
            ThemedMessageBox.Show(this, $"已启用程序目录便携模式：\n配置：{Services.SettingsPersistence.PortableConfigFile}\n数据：{Services.AppDataPaths.DataRoot}\n\n{tip}", "便携模式已开启", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            ThemedMessageBox.Show(this, "当前程序目录没有写入权限（如在 C:\\Program Files 下），请点击「🚀 迁移程序+数据到非C盘」将软件整体迁至 D 盘。", "写入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnMigrateAppToNonC_Click(object sender, RoutedEventArgs e)
    {
        string defaultRoot = Services.AppDataPaths.GetFirstRecommendedNonSystemRoot()
            ?? System.IO.Path.GetPathRoot(Environment.SystemDirectory)
            ?? @"C:\";
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择非 C 盘目标位置（将自动建立 InkFlow 便携文件夹）",
            InitialDirectory = defaultRoot
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string chosen = dlg.FolderName.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string folderName = System.IO.Path.GetFileName(chosen);
        string targetAppDir = string.Equals(folderName, "InkFlow", StringComparison.OrdinalIgnoreCase)
            || System.IO.File.Exists(System.IO.Path.Combine(chosen, "InkFlow.exe"))
            ? chosen
            : System.IO.Path.Combine(chosen + (chosen.EndsWith(':') ? "\\" : ""), "InkFlow");

        if (!Services.AppDataPaths.MigrateAppAndDataToFolder(targetAppDir, _settings, updateDesktopShortcut: true, out string targetExePath, out string error))
        {
            ThemedMessageBox.Show(this, $"迁移失败：{error}", "迁移程序到非 C 盘", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var choice = ThemedMessageBox.Show(this,
            $"已成功将 InkFlow 主程序与全部数据（设置、贴纸库、闪卡、自动保存、计分板、自选色板）迁移至：\n{targetAppDir}\n桌面快捷方式已同步指向新位置。\n\n是否立即启动新位置的 InkFlow 并关闭当前实例？",
            "一键迁移完成",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (choice == MessageBoxResult.Yes && System.IO.File.Exists(targetExePath))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = targetExePath,
                    WorkingDirectory = targetAppDir,
                    UseShellExecute = true
                });
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                ThemedMessageBox.Show(this, $"未能自动启动新程序，请手动双击运行：\n{targetExePath}\n原因：{ex.Message}", "启动提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }

    private void BtnMigrateDataToVault_Click(object sender, RoutedEventArgs e)
    {
        string defaultRoot = Services.AppDataPaths.GetFirstRecommendedNonSystemRoot()
            ?? System.IO.Path.GetPathRoot(Environment.SystemDirectory)
            ?? @"C:\";
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择非 C 盘位置用于保存全部教学数据（自动创建 InkFlowData 保险库）",
            InitialDirectory = defaultRoot
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        if (!Services.AppDataPaths.MigrateDataOnlyToVault(dlg.FolderName, _settings, out string resolvedVaultDir, out string error))
        {
            ThemedMessageBox.Show(this, $"数据迁移失败：{error}", "迁移数据到非 C 盘", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SyncPortableConfigStatus();
        ThemedMessageBox.Show(this,
            $"已启用非 C 盘数据保险库：\n{resolvedVaultDir}\n\n即使机房 C 盘冰点还原重置桌面或重装回当前版本，下次打开软件时仍会自动从该目录无感恢复您的全部配置、贴纸、闪卡与笔迹！",
            "数据保险库已就绪",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void BtnExportStartupScript_Click(object sender, RoutedEventArgs e)
    {
        var env = Services.AppDataPaths.GetEnvironmentInfo();
        string recommendedExe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
            ?? System.IO.Path.Combine(AppContext.BaseDirectory, "InkFlow.exe");

        // 若当前程序在 C 盘，优先探测是否已存在迁移到非 C 盘的 InkFlow.exe
        if (env.IsAppOnSystemDrive)
        {
            foreach (string drive in env.AvailableNonSystemDrives)
            {
                string cand1 = System.IO.Path.Combine(drive, "InkFlow", "InkFlow.exe");
                string cand2 = System.IO.Path.Combine(drive, "Programs", "InkFlow", "InkFlow.exe");
                if (System.IO.File.Exists(cand1)) { recommendedExe = cand1; break; }
                if (System.IO.File.Exists(cand2)) { recommendedExe = cand2; break; }
            }
        }

        string? initialDir = env.AvailableNonSystemDrives.Count > 0 ? env.AvailableNonSystemDrives[0] : null;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出冰点还原解冻期开机自启配置脚本",
            Filter = "Windows 批处理脚本 (*.bat)|*.bat",
            FileName = "InkFlow_解冻期配置开机自启.bat",
            InitialDirectory = initialDir ?? AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            Services.AppDataPaths.GenerateThawedStartupScript(dlg.FileName, recommendedExe);
            ThemedMessageBox.Show(this,
                $"已生成脚本：{dlg.FileName}\n\n目标自启程序：{recommendedExe}\n\n使用说明：\n1. 请老师或机房管理员将电脑切换至「冰点解冻 (Thawed)」状态；\n2. 双击运行此脚本（自动写入永久自启注册表）；\n3. 重新开启冰点保护 (Frozen) 后，此后每次开机即可自动运行且不受 C 盘还原影响。",
                "解冻自启脚本已生成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"生成脚本失败：{ex.Message}", "生成失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateFeedUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        string url = UpdateFeedUrlBox.Text.Trim();
        if (!string.IsNullOrEmpty(url))
        {
            _settings.UpdateFeedUrl = url;
            NotifyChanged();
        }
    }

    private async void BtnCheckUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        string url = UpdateFeedUrlBox.Text.Trim();
        if (!string.IsNullOrEmpty(url))
        {
            _settings.UpdateFeedUrl = url;
            Services.SettingsPersistence.Save(_settings);
        }

        UpdateStatusHintText.Text = "正在解析链接并检查更新...";
        try
        {
            var info = await Services.AutoUpdateService.CheckForUpdateAsync(url);
            if (info == null)
            {
                UpdateStatusHintText.Text = $"未能连接更新源（当前版本 v{Services.AutoUpdateService.GetCurrentVersionText()}）";
                ThemedMessageBox.Show(this, "暂时无法连接更新源，请检查网络或直接粘贴有效的 AirPortal 下载直链。", "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (info.IsAirPortalUrl)
            {
                string expInfo = info.AirPortalExpiresUtc.HasValue
                    ? (info.IsLinkExpired
                        ? $"签名已于 {info.AirPortalExpiresUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss} 过期"
                        : $"有效期至 {info.AirPortalExpiresUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}")
                    : "无过期时间戳";
                UpdateStatusHintText.Text = $"已解析 AirPortal 包：v{info.VersionText} · {expInfo}";
            }
            else
            {
                UpdateStatusHintText.Text = info.HasUpdate
                    ? $"发现新版本：v{info.VersionText}（当前 v{Services.AutoUpdateService.GetCurrentVersionText()}）"
                    : $"已是最新版本：v{Services.AutoUpdateService.GetCurrentVersionText()}";
            }

            if (info.HasUpdate || info.IsAirPortalUrl)
            {
                var dlg = new Dialogs.UpdatePromptWindow(info, _settings) { Owner = this };
                dlg.UpdateReadyToRestart += (_, _) => ExitAppRequested?.Invoke(this, EventArgs.Empty);
                dlg.ShowDialog();
            }
            else
            {
                ThemedMessageBox.Show(this, $"当前已是最新版本 v{Services.AutoUpdateService.GetCurrentVersionText()}！", "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            UpdateStatusHintText.Text = $"检查失败：{ex.Message}";
            ThemedMessageBox.Show(this, $"检查更新失败：{ex.Message}", "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnClosePincoNow_Click(object sender, RoutedEventArgs e)
    {
        int killed = Services.SeewoPincoHelper.KillPincoProcesses();
        int count = Services.SeewoPincoHelper.HideOrClosePincoAnnotations();
        ThemedMessageBox.Show(this,
            killed > 0 || count > 0
                ? $"已查杀 {killed} 个希沃品课相关进程，并处理 {count} 个品课批注窗口。"
                : "未检测到正在运行的希沃品课进程或批注窗口。",
            "希沃品课自动查杀", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void PalmThreshold_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        _settings.PalmThresholdPx = PalmThresholdSlider.Value;
        _settings.PalmEraserSensitivity = Math.Round(PalmSensitivitySlider.Value, 2);
        NotifyChanged();
    }

    private void BtnResetAllSettings_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        _settings.Brush = defaults.Brush;
        _settings.ShapeRecognition = defaults.ShapeRecognition;
        _settings.Laser = defaults.Laser;
        _settings.EraserMode = defaults.EraserMode;
        _settings.EraserShape = defaults.EraserShape;
        _settings.EraserRadius = defaults.EraserRadius;
        _settings.EnableInkGlow = defaults.EnableInkGlow;
        _settings.EnableScribbleErase = defaults.EnableScribbleErase;
        _settings.ScribbleEraseReversals = defaults.ScribbleEraseReversals;
        _settings.AutoMemoryOptimize = defaults.AutoMemoryOptimize;
        _settings.AutoMemoryThresholdMb = defaults.AutoMemoryThresholdMb;
        _settings.ConfirmBeforeDeleteSticker = defaults.ConfirmBeforeDeleteSticker;
        _settings.EnableEndpointSnap = defaults.EnableEndpointSnap;
        _settings.EnablePenEndpointSnap = defaults.EnablePenEndpointSnap;
        _settings.EnableLaserHoldShapeRecognition = defaults.EnableLaserHoldShapeRecognition;
        _settings.EnableCircleHoldLasso = defaults.EnableCircleHoldLasso;
        _settings.EndpointSnapDistancePx = defaults.EndpointSnapDistancePx;
        _settings.EnableClearConfirm = defaults.EnableClearConfirm;
        _settings.ClearConfirmMinStrokes = defaults.ClearConfirmMinStrokes;
        _settings.AutoSaveSnapshotOnClear = defaults.AutoSaveSnapshotOnClear;
        _settings.DoubleTapClearToCursor = defaults.DoubleTapClearToCursor;
        _settings.InkReplaySpeed = defaults.InkReplaySpeed;
        _settings.EnableDrawingTabletSupport = defaults.EnableDrawingTabletSupport;
        _settings.EnableStylusInvertedEraser = defaults.EnableStylusInvertedEraser;
        _settings.PenThicknessMode = defaults.PenThicknessMode;
        _settings.PptAutoSwitchPenOnShow = defaults.PptAutoSwitchPenOnShow;
        _settings.PptShowSideFlipButtons = defaults.PptShowSideFlipButtons;
        _settings.PptFlipButtonOffsetY = defaults.PptFlipButtonOffsetY;
        _settings.DimDockInCursorMode = defaults.DimDockInCursorMode;
        _settings.ShowDockButtonLabels = defaults.ShowDockButtonLabels;
        _settings.DockCornerRadius = defaults.DockCornerRadius;
        _settings.DockBottomMargin = defaults.DockBottomMargin;
        _settings.FloatingBallAutoEdgeHide = defaults.FloatingBallAutoEdgeHide;
        _settings.EnablePalmEraser = defaults.EnablePalmEraser;
        _settings.EnablePalmGroupDetection = defaults.EnablePalmGroupDetection;
        _settings.PalmThresholdPx = defaults.PalmThresholdPx;
        _settings.PalmEraserSensitivity = defaults.PalmEraserSensitivity;
        _settings.EnablePptSync = defaults.EnablePptSync;
        _settings.AutoCloseSeewoPincoAnnotation = defaults.AutoCloseSeewoPincoAnnotation;
        _settings.AutoKillSeewoPincoProcess = defaults.AutoKillSeewoPincoProcess;
        _settings.AutoReplaceSeewoWhiteboard = defaults.AutoReplaceSeewoWhiteboard;
        _settings.AutoReplaceSeewoCamera = defaults.AutoReplaceSeewoCamera;
        _settings.EnableMultiUserInk = defaults.EnableMultiUserInk;
        _settings.PreferCloseTwoFingerPanZoom = defaults.PreferCloseTwoFingerPanZoom;
        _settings.WhiteboardPanMode = defaults.WhiteboardPanMode;
        _settings.WhiteboardScrollStep = defaults.WhiteboardScrollStep;
        _settings.TwoFingerPanSensitivity = defaults.TwoFingerPanSensitivity;
        _settings.TwoFingerZoomSensitivity = defaults.TwoFingerZoomSensitivity;
        _settings.WhiteboardGridStyle = defaults.WhiteboardGridStyle;
        _settings.WhiteboardGridSpacing = defaults.WhiteboardGridSpacing;
        _settings.WhiteboardGridOpacity = defaults.WhiteboardGridOpacity;
        _settings.MediaFitMode = defaults.MediaFitMode;
        _settings.DarkBackdropForMedia = defaults.DarkBackdropForMedia;
        _settings.PdfDefaultScrollMode = defaults.PdfDefaultScrollMode;
        _settings.AllowCameraPdfSplitScreen = defaults.AllowCameraPdfSplitScreen;
        _settings.MediaToolbarLayout = defaults.MediaToolbarLayout;
        _settings.TouchWingMode = defaults.TouchWingMode;
        _settings.EnableDualSideTouchWings = defaults.EnableDualSideTouchWings;
        _settings.MinimizeToTray = defaults.MinimizeToTray;
        _settings.CloseToTray = defaults.CloseToTray;
        _settings.StartupMode = defaults.StartupMode;
        _settings.DefaultOpenPenOnStartup = defaults.DefaultOpenPenOnStartup;
        _settings.EnableDwellTaperShorten = defaults.EnableDwellTaperShorten;
        _settings.DwellTaperSensitivity = defaults.DwellTaperSensitivity;
        _settings.EnableOutsideClickClosePopover = defaults.EnableOutsideClickClosePopover;
        _settings.EnableCursorModeSingleFingerPan = defaults.EnableCursorModeSingleFingerPan;
        _settings.MaxZoomLimit = defaults.MaxZoomLimit;
        _settings.PreferHighResVisualizer = defaults.PreferHighResVisualizer;
        _settings.PptFlipButtonAtBottomCorners = defaults.PptFlipButtonAtBottomCorners;
        _settings.AutoCheckUpdateOnStartup = defaults.AutoCheckUpdateOnStartup;
        _settings.UpdateFeedUrl = defaults.UpdateFeedUrl;
        _settings.LastSkippedUpdateVersion = "";
        _settings.HighlighterOpacity = defaults.HighlighterOpacity;
        _settings.DockScaleFactor = defaults.DockScaleFactor;
        _settings.UiFontSize = defaults.UiFontSize;
        _settings.UiIconSize = defaults.UiIconSize;
        _settings.IconPack = defaults.IconPack;
        _settings.ShowDockQuickColors = defaults.ShowDockQuickColors;
        _settings.DockQuickColors = new List<string>(defaults.DockQuickColors);
        _settings.CustomPaletteColors = new List<string>();
        _settings.DockOpacity = defaults.DockOpacity;
        _settings.ShowStatusBadge = defaults.ShowStatusBadge;
        _settings.ShowPerfMonitor = defaults.ShowPerfMonitor;
        _settings.DockSnapMode = defaults.DockSnapMode;
        _settings.ToolbarTheme = defaults.ToolbarTheme;
        _settings.LastPenColorHex = defaults.LastPenColorHex;
        _settings.LastPenThickness = defaults.LastPenThickness;
        _settings.LastPenStyle = defaults.LastPenStyle;
        _settings.LastBoardColorHex = defaults.LastBoardColorHex;

        _isReady = false;
        LoadFromSettings();
        _isReady = true;
        RefreshPreview();
        NotifyChanged();
    }
}

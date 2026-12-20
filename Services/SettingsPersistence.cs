using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using Microsoft.Win32;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 自动持久化用户配置至 %LocalAppData%\SeewoInkBoard\settings.json，支持导入/导出配置与开机自启
/// </summary>
public static class SettingsPersistence
{
    public static string PortableConfigFile => AppDataPaths.PortableSettingsFile;
    public static bool IsUsingPortableConfig => AppDataPaths.IsPortableMode;
    private static string ActiveConfigFile => AppDataPaths.SettingsFile;

    public static string GetConfigDirectory()
    {
        string dir = AppDataPaths.DataRoot;
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static bool EnablePortableConfig(AppSettings settings) => AppDataPaths.EnablePortableMode(settings);

    public static void DisablePortableConfig(AppSettings settings) => AppDataPaths.DisablePortableMode(settings);

    private sealed class SettingsDto
    {
        public BrushCurveConfig? Brush { get; set; }
        public ShapeRecognitionConfig? ShapeRecognition { get; set; }
        public LaserMode LaserMode { get; set; } = LaserMode.Trail;
        public string LaserColorHex { get; set; } = "#FFEF4444";
        public double LaserFadeDurationMs { get; set; } = 1250;
        public double LaserSize { get; set; } = 7.0;
        public double LaserHaloIntensity { get; set; } = 0.90;
        public double LaserHaloSpread { get; set; } = 2.2;
        public EraserMode EraserMode { get; set; } = EraserMode.VectorSplit;
        public EraserShape EraserShape { get; set; } = EraserShape.Circle;
        public double EraserRadius { get; set; } = 22.0;
        public bool EnableInkGlow { get; set; } = false;
        public bool EnableScribbleErase { get; set; } = true;
        public int ScribbleEraseReversals { get; set; } = 6;
        public bool AutoMemoryOptimize { get; set; } = true;
        public int AutoMemoryThresholdMb { get; set; } = 480;
        public List<string>? HiddenDockTools { get; set; }
        public bool ConfirmBeforeDeleteSticker { get; set; } = true;
        public bool EnableDualSideTouchWings { get; set; } = false;
        public bool EnableEndpointSnap { get; set; } = true;
        public bool EnablePenEndpointSnap { get; set; } = false;
        public bool EnableLaserHoldShapeRecognition { get; set; } = false;
        public bool EnableCircleHoldLasso { get; set; } = true;
        public double EndpointSnapDistancePx { get; set; } = 12.0;
        public bool EnableClearConfirm { get; set; } = true;
        public int ClearConfirmMinStrokes { get; set; } = 12;
        public bool AutoSaveSnapshotOnClear { get; set; } = false;
        public bool DoubleTapClearToCursor { get; set; } = true;
        public double InkReplaySpeed { get; set; } = 1.5;
        public bool EnableDrawingTabletSupport { get; set; } = true;
        public bool EnableStylusInvertedEraser { get; set; } = true;
        public PenThicknessMode PenThicknessMode { get; set; } = PenThicknessMode.RelativeToScreen;
        public bool PptAutoSwitchPenOnShow { get; set; } = true;
        public bool PptShowSideFlipButtons { get; set; } = true;
        public double PptFlipButtonOffsetY { get; set; } = 0.0;
        public bool DimDockInCursorMode { get; set; } = false;
        public bool ShowDockButtonLabels { get; set; } = true;
        public double DockCornerRadius { get; set; } = 18.0;
        public double DockBottomMargin { get; set; } = 22.0;
        public bool FloatingBallAutoEdgeHide { get; set; } = true;
        public bool RunAtWindowsStartup { get; set; } = false;
        public bool MinimizeToTray { get; set; } = true;
        public bool CloseToTray { get; set; } = true;
        public bool EnablePalmEraser { get; set; } = true;
        public double PalmThresholdPx { get; set; } = 56.0;
        public double PalmEraserSensitivity { get; set; } = 1.0;
        public bool EnablePalmGroupDetection { get; set; } = true;
        public bool EnablePptSync { get; set; } = true;
        public bool AutoCloseSeewoPincoAnnotation { get; set; } = false;
        public bool AutoKillSeewoPincoProcess { get; set; } = true;
        public bool AutoReplaceSeewoWhiteboard { get; set; } = true;
        public bool AutoReplaceSeewoCamera { get; set; } = true;
        public bool EnableMultiUserInk { get; set; } = true;
        public bool PreferCloseTwoFingerPanZoom { get; set; } = true;
        public WhiteboardPanMode WhiteboardPanMode { get; set; } = WhiteboardPanMode.TwoFingerPan;
        public double WhiteboardScrollStep { get; set; } = 0.65;
        public double TwoFingerPanSensitivity { get; set; } = 1.0;
        public double TwoFingerZoomSensitivity { get; set; } = 1.0;
        public WhiteboardGridStyle WhiteboardGridStyle { get; set; } = WhiteboardGridStyle.None;
        public double WhiteboardGridSpacing { get; set; } = 48.0;
        public double WhiteboardGridOpacity { get; set; } = 0.22;
        public string WhiteboardGridColorHex { get; set; } = "";
        public MediaFitMode MediaFitMode { get; set; } = MediaFitMode.Uniform;
        public bool DarkBackdropForMedia { get; set; } = true;
        public bool PdfDefaultScrollMode { get; set; } = true;
        public bool AllowCameraPdfSplitScreen { get; set; } = true;
        public MediaToolbarLayoutMode MediaToolbarLayout { get; set; } = MediaToolbarLayoutMode.BothSides;
        public TouchWingPlacementMode? TouchWingMode { get; set; }
        public StartupMode StartupMode { get; set; } = StartupMode.ScreenAnnotation;
        public bool DefaultOpenPenOnStartup { get; set; } = true;
        public bool EnableDwellTaperShorten { get; set; } = true;
        public double DwellTaperSensitivity { get; set; } = 1.0;
        public bool EnableOutsideClickClosePopover { get; set; } = true;
        public bool EnableCursorModeSingleFingerPan { get; set; } = true;
        public double MaxZoomLimit { get; set; } = 7.0;
        public bool PreferHighResVisualizer { get; set; } = true;
        public PhoneCastStreamMode PhoneCastStreamMode { get; set; } = PhoneCastStreamMode.H264WebCodecs;
        public bool PptFlipButtonAtBottomCorners { get; set; } = true;
        public bool AutoCheckUpdateOnStartup { get; set; } = true;
        public string UpdateFeedUrl { get; set; } = "https://raw.githubusercontent.com/marchgo996-dev/SeewoInkBoard/main/update.json";
        public string LastSkippedUpdateVersion { get; set; } = "";
        public double HighlighterOpacity { get; set; } = 0.42;
        public double DockScaleFactor { get; set; } = 1.0;
        public double UiFontSize { get; set; } = 12.0;
        public double UiIconSize { get; set; } = 18.0;
        public IconPackStyle IconPack { get; set; } = IconPackStyle.FluentRegular;
        public bool ShowDockQuickColors { get; set; } = true;
        public List<string>? DockQuickColors { get; set; }
        public List<string>? CustomPaletteColors { get; set; }
        public double DockOpacity { get; set; } = 1.0;
        public bool ShowStatusBadge { get; set; } = false;
        public bool ShowPerfMonitor { get; set; } = false;
        public DockSnapMode DockSnapMode { get; set; } = DockSnapMode.BottomCenter;
        public ToolbarTheme ToolbarTheme { get; set; } = ToolbarTheme.ArtistryLight;
        public string LastPenColorHex { get; set; } = "#FFEF4444";
        public double LastPenThickness { get; set; } = 6.5;
        public PenStyle LastPenStyle { get; set; } = PenStyle.SeewoCalligraphy;
        public string LastBoardColorHex { get; set; } = "#FF1D3C34";
        public ChmlFrpSettings? ChmlFrp { get; set; }
    }

    public static AppSettings Load() => LoadFromFile(ActiveConfigFile);

    public static AppSettings LoadFromFile(string filePath)
    {
        var settings = new AppSettings();
        try
        {
            if (!File.Exists(filePath))
                return settings;

            string json = File.ReadAllText(filePath);
            var dto = JsonSerializer.Deserialize<SettingsDto>(json);
            if (dto == null)
                return settings;

            ApplyDto(dto, settings);
        }
        catch
        {
            // Ignore corrupted config file and fall back to defaults
        }

        return settings;
    }

    private static void ApplyDto(SettingsDto dto, AppSettings settings)
    {
        if (dto.Brush != null)
            settings.Brush = dto.Brush;
        if (dto.ShapeRecognition != null)
        {
            settings.ShapeRecognition = dto.ShapeRecognition;
            settings.ShapeRecognition.RegularPolygonSensitivity = Math.Clamp(
                settings.ShapeRecognition.RegularPolygonSensitivity > 0 ? settings.ShapeRecognition.RegularPolygonSensitivity : 1.25,
                0.50, 1.80);
        }
        settings.Laser.Mode = dto.LaserMode;
        settings.Laser.FadeDurationMs = dto.LaserFadeDurationMs;
        settings.Laser.Size = dto.LaserSize;
        settings.Laser.HaloIntensity = dto.LaserHaloIntensity;
        settings.Laser.HaloSpread = dto.LaserHaloSpread;
        try { settings.Laser.Color = (Color)ColorConverter.ConvertFromString(dto.LaserColorHex); } catch { }
        settings.EraserMode = dto.EraserMode;
        settings.EraserShape = Enum.IsDefined(dto.EraserShape) ? dto.EraserShape : EraserShape.Circle;
        settings.EraserRadius = dto.EraserRadius;
        settings.EnableInkGlow = dto.EnableInkGlow;
        settings.EnableScribbleErase = dto.EnableScribbleErase;
        settings.ScribbleEraseReversals = Math.Clamp(dto.ScribbleEraseReversals, 2, 10);
        settings.AutoMemoryOptimize = dto.AutoMemoryOptimize;
        settings.AutoMemoryThresholdMb = Math.Clamp(dto.AutoMemoryThresholdMb, 220, 2048);
        if (dto.HiddenDockTools != null) settings.HiddenDockTools = dto.HiddenDockTools;
        settings.ConfirmBeforeDeleteSticker = dto.ConfirmBeforeDeleteSticker;
        settings.EnableDualSideTouchWings = dto.EnableDualSideTouchWings;
        settings.EnableEndpointSnap = dto.EnableEndpointSnap;
        settings.EnablePenEndpointSnap = dto.EnablePenEndpointSnap;
        settings.EnableLaserHoldShapeRecognition = dto.EnableLaserHoldShapeRecognition;
        settings.EnableCircleHoldLasso = dto.EnableCircleHoldLasso;
        settings.EndpointSnapDistancePx = Math.Clamp(dto.EndpointSnapDistancePx, 4.0, 22.0);
        settings.EnableClearConfirm = dto.EnableClearConfirm;
        settings.ClearConfirmMinStrokes = Math.Clamp(dto.ClearConfirmMinStrokes, 1, 100);
        settings.AutoSaveSnapshotOnClear = dto.AutoSaveSnapshotOnClear;
        settings.DoubleTapClearToCursor = dto.DoubleTapClearToCursor;
        settings.InkReplaySpeed = Math.Clamp(dto.InkReplaySpeed, 0.5, 4.0);
        settings.EnableDrawingTabletSupport = dto.EnableDrawingTabletSupport;
        settings.EnableStylusInvertedEraser = dto.EnableStylusInvertedEraser;
        settings.PenThicknessMode = Enum.IsDefined(dto.PenThicknessMode) ? dto.PenThicknessMode : PenThicknessMode.RelativeToScreen;
        settings.PptAutoSwitchPenOnShow = dto.PptAutoSwitchPenOnShow;
        settings.PptShowSideFlipButtons = dto.PptShowSideFlipButtons;
        settings.PptFlipButtonOffsetY = Math.Clamp(dto.PptFlipButtonOffsetY, -260.0, 260.0);
        settings.DimDockInCursorMode = dto.DimDockInCursorMode;
        settings.ShowDockButtonLabels = dto.ShowDockButtonLabels;
        settings.DockCornerRadius = Math.Clamp(dto.DockCornerRadius, 10.0, 28.0);
        settings.DockBottomMargin = Math.Clamp(dto.DockBottomMargin, 4.0, 240.0);
        settings.FloatingBallAutoEdgeHide = dto.FloatingBallAutoEdgeHide;
        settings.RunAtWindowsStartup = dto.RunAtWindowsStartup;
        settings.MinimizeToTray = dto.MinimizeToTray;
        settings.CloseToTray = dto.CloseToTray;
        settings.EnablePalmEraser = dto.EnablePalmEraser;
        settings.PalmThresholdPx = dto.PalmThresholdPx;
        settings.PalmEraserSensitivity = Math.Clamp(dto.PalmEraserSensitivity > 0 ? dto.PalmEraserSensitivity : 1.0, 0.50, 2.40);
        settings.EnablePalmGroupDetection = dto.EnablePalmGroupDetection;
        settings.EnablePptSync = dto.EnablePptSync;
        settings.AutoCloseSeewoPincoAnnotation = dto.AutoCloseSeewoPincoAnnotation;
        settings.AutoKillSeewoPincoProcess = dto.AutoKillSeewoPincoProcess;
        settings.AutoReplaceSeewoWhiteboard = dto.AutoReplaceSeewoWhiteboard;
        settings.AutoReplaceSeewoCamera = dto.AutoReplaceSeewoCamera;
        settings.EnableMultiUserInk = dto.EnableMultiUserInk;
        settings.PreferCloseTwoFingerPanZoom = dto.PreferCloseTwoFingerPanZoom;
        settings.WhiteboardPanMode = dto.WhiteboardPanMode;
        settings.WhiteboardScrollStep = Math.Clamp(dto.WhiteboardScrollStep, 0.25, 1.60);
        settings.TwoFingerPanSensitivity = Math.Clamp(dto.TwoFingerPanSensitivity > 0 ? dto.TwoFingerPanSensitivity : 1.0, 0.30, 2.50);
        settings.TwoFingerZoomSensitivity = Math.Clamp(dto.TwoFingerZoomSensitivity > 0 ? dto.TwoFingerZoomSensitivity : 1.0, 0.30, 2.50);
        settings.WhiteboardGridStyle = dto.WhiteboardGridStyle;
        settings.WhiteboardGridSpacing = Math.Clamp(dto.WhiteboardGridSpacing, 24.0, 96.0);
        settings.WhiteboardGridOpacity = Math.Clamp(dto.WhiteboardGridOpacity, 0.08, 0.65);
        settings.WhiteboardGridColorHex = dto.WhiteboardGridColorHex ?? "";
        settings.MediaFitMode = dto.MediaFitMode;
        settings.DarkBackdropForMedia = dto.DarkBackdropForMedia;
        settings.PdfDefaultScrollMode = dto.PdfDefaultScrollMode;
        settings.AllowCameraPdfSplitScreen = dto.AllowCameraPdfSplitScreen;
        settings.MediaToolbarLayout = dto.MediaToolbarLayout;
        settings.TouchWingMode = dto.TouchWingMode ?? (dto.EnableDualSideTouchWings ? TouchWingPlacementMode.Both : TouchWingPlacementMode.None);
        settings.EnableDualSideTouchWings = settings.TouchWingMode != TouchWingPlacementMode.None;
        settings.StartupMode = dto.StartupMode;
        settings.DefaultOpenPenOnStartup = dto.DefaultOpenPenOnStartup;
        settings.EnableDwellTaperShorten = dto.EnableDwellTaperShorten;
        settings.DwellTaperSensitivity = Math.Clamp(dto.DwellTaperSensitivity > 0 ? dto.DwellTaperSensitivity : 1.0, 0.40, 2.00);
        settings.EnableOutsideClickClosePopover = dto.EnableOutsideClickClosePopover;
        settings.EnableCursorModeSingleFingerPan = dto.EnableCursorModeSingleFingerPan;
        settings.MaxZoomLimit = Math.Clamp(dto.MaxZoomLimit >= 3.5 ? dto.MaxZoomLimit : 7.0, 3.5, 7.0);
        settings.PreferHighResVisualizer = dto.PreferHighResVisualizer;
        settings.PhoneCastStreamMode = Enum.IsDefined(dto.PhoneCastStreamMode)
            ? dto.PhoneCastStreamMode
            : PhoneCastStreamMode.H264WebCodecs;
        settings.PptFlipButtonAtBottomCorners = dto.PptFlipButtonAtBottomCorners;
        settings.AutoCheckUpdateOnStartup = dto.AutoCheckUpdateOnStartup;
        if (!string.IsNullOrWhiteSpace(dto.UpdateFeedUrl))
            settings.UpdateFeedUrl = dto.UpdateFeedUrl.Trim();
        settings.LastSkippedUpdateVersion = dto.LastSkippedUpdateVersion ?? "";
        settings.HighlighterOpacity = Math.Clamp(dto.HighlighterOpacity, 0.18, 0.85);
        settings.DockScaleFactor = Math.Clamp(dto.DockScaleFactor, 0.75, 1.45);
        settings.UiFontSize = Math.Clamp(dto.UiFontSize > 0 ? dto.UiFontSize : 12.0, 9.0, 18.0);
        settings.UiIconSize = Math.Clamp(dto.UiIconSize > 0 ? dto.UiIconSize : 18.0, 13.0, 28.0);
        settings.IconPack = Enum.IsDefined(dto.IconPack) ? dto.IconPack : IconPackStyle.FluentRegular;
        settings.ShowDockQuickColors = dto.ShowDockQuickColors;
        if (dto.DockQuickColors is { Count: > 0 })
            settings.DockQuickColors = new List<string>(dto.DockQuickColors);
        if (dto.CustomPaletteColors != null)
            settings.CustomPaletteColors = new List<string>(dto.CustomPaletteColors);
        settings.DockOpacity = Math.Clamp(dto.DockOpacity, 0.65, 1.0);
        settings.ShowStatusBadge = dto.ShowStatusBadge;
        settings.ShowPerfMonitor = dto.ShowPerfMonitor;
        settings.DockSnapMode = dto.DockSnapMode;
        settings.ToolbarTheme = dto.ToolbarTheme;
        settings.LastPenColorHex = string.IsNullOrWhiteSpace(dto.LastPenColorHex) ? "#FFEF4444" : dto.LastPenColorHex;
        settings.LastPenThickness = dto.LastPenThickness > 0 ? dto.LastPenThickness : 6.5;
        settings.LastPenStyle = Enum.IsDefined(dto.LastPenStyle) ? dto.LastPenStyle : PenStyle.SeewoCalligraphy;
        settings.LastBoardColorHex = string.IsNullOrWhiteSpace(dto.LastBoardColorHex) ? "#FF1D3C34" : dto.LastBoardColorHex;
        if (dto.ChmlFrp != null)
        {
            settings.ChmlFrp = new ChmlFrpSettings
            {
                PreferPublicTunnel = dto.ChmlFrp.PreferPublicTunnel,
                FrpcExePath = dto.ChmlFrp.FrpcExePath ?? "",
                UserToken = dto.ChmlFrp.UserToken ?? "",
                FrpToken = dto.ChmlFrp.FrpToken ?? "",
                PhoneCastProxyId = dto.ChmlFrp.PhoneCastProxyId ?? "",
                PhoneCastTunnelIni = dto.ChmlFrp.PhoneCastTunnelIni ?? "",
                PhoneCastPublicUrl = dto.ChmlFrp.PhoneCastPublicUrl ?? "",
                BoardShareProxyId = dto.ChmlFrp.BoardShareProxyId ?? "",
                BoardShareTunnelIni = dto.ChmlFrp.BoardShareTunnelIni ?? "",
                BoardSharePublicUrl = dto.ChmlFrp.BoardSharePublicUrl ?? "",
                BoardShareLocalPort = dto.ChmlFrp.BoardShareLocalPort is >= 1024 and <= 65535
                    ? dto.ChmlFrp.BoardShareLocalPort
                    : 8081
            };
        }
    }

    public static void Save(AppSettings settings) => ExportToFile(settings, ActiveConfigFile);

    public static bool ExportToFile(AppSettings settings, string filePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var c = settings.Laser.Color;
            var dto = new SettingsDto
            {
                Brush = settings.Brush,
                ShapeRecognition = settings.ShapeRecognition,
                LaserMode = settings.Laser.Mode,
                LaserColorHex = $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}",
                LaserFadeDurationMs = settings.Laser.FadeDurationMs,
                LaserSize = settings.Laser.Size,
                LaserHaloIntensity = settings.Laser.HaloIntensity,
                LaserHaloSpread = settings.Laser.HaloSpread,
                EraserMode = settings.EraserMode,
                EraserShape = settings.EraserShape,
                EraserRadius = settings.EraserRadius,
                EnableInkGlow = settings.EnableInkGlow,
                EnableScribbleErase = settings.EnableScribbleErase,
                ScribbleEraseReversals = settings.ScribbleEraseReversals,
                AutoMemoryOptimize = settings.AutoMemoryOptimize,
                AutoMemoryThresholdMb = settings.AutoMemoryThresholdMb,
                HiddenDockTools = settings.HiddenDockTools,
                ConfirmBeforeDeleteSticker = settings.ConfirmBeforeDeleteSticker,
                EnableDualSideTouchWings = settings.EnableDualSideTouchWings,
                EnableEndpointSnap = settings.EnableEndpointSnap,
                EnablePenEndpointSnap = settings.EnablePenEndpointSnap,
                EnableLaserHoldShapeRecognition = settings.EnableLaserHoldShapeRecognition,
                EnableCircleHoldLasso = settings.EnableCircleHoldLasso,
                EndpointSnapDistancePx = settings.EndpointSnapDistancePx,
                EnableClearConfirm = settings.EnableClearConfirm,
                ClearConfirmMinStrokes = settings.ClearConfirmMinStrokes,
                AutoSaveSnapshotOnClear = settings.AutoSaveSnapshotOnClear,
                DoubleTapClearToCursor = settings.DoubleTapClearToCursor,
                InkReplaySpeed = settings.InkReplaySpeed,
                EnableDrawingTabletSupport = settings.EnableDrawingTabletSupport,
                EnableStylusInvertedEraser = settings.EnableStylusInvertedEraser,
                PenThicknessMode = settings.PenThicknessMode,
                PptAutoSwitchPenOnShow = settings.PptAutoSwitchPenOnShow,
                PptShowSideFlipButtons = settings.PptShowSideFlipButtons,
                PptFlipButtonOffsetY = settings.PptFlipButtonOffsetY,
                DimDockInCursorMode = settings.DimDockInCursorMode,
                ShowDockButtonLabels = settings.ShowDockButtonLabels,
                DockCornerRadius = settings.DockCornerRadius,
                DockBottomMargin = settings.DockBottomMargin,
                FloatingBallAutoEdgeHide = settings.FloatingBallAutoEdgeHide,
                RunAtWindowsStartup = settings.RunAtWindowsStartup,
                MinimizeToTray = settings.MinimizeToTray,
                CloseToTray = settings.CloseToTray,
                EnablePalmEraser = settings.EnablePalmEraser,
                PalmThresholdPx = settings.PalmThresholdPx,
                PalmEraserSensitivity = settings.PalmEraserSensitivity,
                EnablePalmGroupDetection = settings.EnablePalmGroupDetection,
                EnablePptSync = settings.EnablePptSync,
                AutoCloseSeewoPincoAnnotation = settings.AutoCloseSeewoPincoAnnotation,
                AutoKillSeewoPincoProcess = settings.AutoKillSeewoPincoProcess,
                AutoReplaceSeewoWhiteboard = settings.AutoReplaceSeewoWhiteboard,
                AutoReplaceSeewoCamera = settings.AutoReplaceSeewoCamera,
                EnableMultiUserInk = settings.EnableMultiUserInk,
                PreferCloseTwoFingerPanZoom = settings.PreferCloseTwoFingerPanZoom,
                WhiteboardPanMode = settings.WhiteboardPanMode,
                WhiteboardScrollStep = settings.WhiteboardScrollStep,
                TwoFingerPanSensitivity = settings.TwoFingerPanSensitivity,
                TwoFingerZoomSensitivity = settings.TwoFingerZoomSensitivity,
                WhiteboardGridStyle = settings.WhiteboardGridStyle,
                WhiteboardGridSpacing = settings.WhiteboardGridSpacing,
                WhiteboardGridOpacity = settings.WhiteboardGridOpacity,
                WhiteboardGridColorHex = settings.WhiteboardGridColorHex,
                MediaFitMode = settings.MediaFitMode,
                DarkBackdropForMedia = settings.DarkBackdropForMedia,
                PdfDefaultScrollMode = settings.PdfDefaultScrollMode,
                AllowCameraPdfSplitScreen = settings.AllowCameraPdfSplitScreen,
                MediaToolbarLayout = settings.MediaToolbarLayout,
                TouchWingMode = settings.TouchWingMode,
                StartupMode = settings.StartupMode,
                DefaultOpenPenOnStartup = settings.DefaultOpenPenOnStartup,
                EnableDwellTaperShorten = settings.EnableDwellTaperShorten,
                DwellTaperSensitivity = settings.DwellTaperSensitivity,
                EnableOutsideClickClosePopover = settings.EnableOutsideClickClosePopover,
                EnableCursorModeSingleFingerPan = settings.EnableCursorModeSingleFingerPan,
                MaxZoomLimit = settings.MaxZoomLimit,
                PreferHighResVisualizer = settings.PreferHighResVisualizer,
                PhoneCastStreamMode = settings.PhoneCastStreamMode,
                PptFlipButtonAtBottomCorners = settings.PptFlipButtonAtBottomCorners,
                AutoCheckUpdateOnStartup = settings.AutoCheckUpdateOnStartup,
                UpdateFeedUrl = settings.UpdateFeedUrl,
                LastSkippedUpdateVersion = settings.LastSkippedUpdateVersion,
                HighlighterOpacity = settings.HighlighterOpacity,
                DockScaleFactor = settings.DockScaleFactor,
                UiFontSize = settings.UiFontSize,
                UiIconSize = settings.UiIconSize,
                IconPack = settings.IconPack,
                ShowDockQuickColors = settings.ShowDockQuickColors,
                DockQuickColors = settings.DockQuickColors,
                CustomPaletteColors = settings.CustomPaletteColors,
                DockOpacity = settings.DockOpacity,
                ShowStatusBadge = settings.ShowStatusBadge,
                ShowPerfMonitor = settings.ShowPerfMonitor,
                DockSnapMode = settings.DockSnapMode,
                ToolbarTheme = settings.ToolbarTheme,
                LastPenColorHex = settings.LastPenColorHex,
                LastPenThickness = settings.LastPenThickness,
                LastPenStyle = settings.LastPenStyle,
                LastBoardColorHex = settings.LastBoardColorHex,
                ChmlFrp = settings.ChmlFrp
            };

            string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            AppDataPaths.WriteAllTextAtomic(filePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ImportInto(AppSettings target, string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            var dto = JsonSerializer.Deserialize<SettingsDto>(File.ReadAllText(filePath));
            if (dto == null) return false;
            ApplyDto(dto, target);
            Save(target);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsWindowsStartupRegistered(out string? registeredCommand)
    {
        registeredCommand = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            if (key == null) return false;
            registeredCommand = key.GetValue("SeewoInkBoard") as string;
            return !string.IsNullOrWhiteSpace(registeredCommand);
        }
        catch
        {
            return false;
        }
    }

    public static bool ApplyWindowsStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return false;
            const string appName = "SeewoInkBoard";
            if (enabled)
            {
                string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exePath)) return false;
                key.SetValue(appName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(appName, throwOnMissingValue: false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}

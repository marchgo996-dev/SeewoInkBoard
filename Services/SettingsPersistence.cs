using System.IO;
using System.Text.Json;
using System.Windows.Media;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 自动持久化用户配置至 %LocalAppData%\SeewoInkBoard\settings.json
/// </summary>
public static class SettingsPersistence
{
    private static readonly string ConfigDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SeewoInkBoard");
    private static readonly string ConfigFile = Path.Combine(ConfigDir, "settings.json");

    private sealed class SettingsDto
    {
        public BrushCurveConfig? Brush { get; set; }
        public ShapeRecognitionConfig? ShapeRecognition { get; set; }
        public LaserMode LaserMode { get; set; } = LaserMode.Trail;
        public string LaserColorHex { get; set; } = "#FFEF4444";
        public double LaserFadeDurationMs { get; set; } = 1250;
        public double LaserSize { get; set; } = 7.0;
        public double LaserHaloIntensity { get; set; } = 0.78;
        public double LaserHaloSpread { get; set; } = 2.2;
        public EraserMode EraserMode { get; set; } = EraserMode.VectorSplit;
        public double EraserRadius { get; set; } = 22.0;
        public bool EnableInkGlow { get; set; } = false;
        public bool EnableScribbleErase { get; set; } = true;
        public bool EnablePalmEraser { get; set; } = true;
        public double PalmThresholdPx { get; set; } = 40.0;
        public bool EnablePptSync { get; set; } = true;
        public bool AutoCloseSeewoPincoAnnotation { get; set; } = false;
        public bool EnableMultiUserInk { get; set; } = true;
        public WhiteboardPanMode WhiteboardPanMode { get; set; } = WhiteboardPanMode.TwoFingerPan;
        public double WhiteboardScrollStep { get; set; } = 0.65;
        public WhiteboardGridStyle WhiteboardGridStyle { get; set; } = WhiteboardGridStyle.None;
        public double WhiteboardGridSpacing { get; set; } = 48.0;
        public double WhiteboardGridOpacity { get; set; } = 0.22;
        public MediaFitMode MediaFitMode { get; set; } = MediaFitMode.Uniform;
        public bool DarkBackdropForMedia { get; set; } = true;
        public bool PdfDefaultScrollMode { get; set; } = true;
        public StartupMode StartupMode { get; set; } = StartupMode.ScreenAnnotation;
        public double HighlighterOpacity { get; set; } = 0.42;
        public double DockScaleFactor { get; set; } = 1.0;
        public double DockOpacity { get; set; } = 1.0;
        public bool ShowStatusBadge { get; set; } = false;
        public DockSnapMode DockSnapMode { get; set; } = DockSnapMode.BottomCenter;
        public ToolbarTheme ToolbarTheme { get; set; } = ToolbarTheme.ArtistryLight;
        public string LastPenColorHex { get; set; } = "#FFEF4444";
        public double LastPenThickness { get; set; } = 6.5;
        public PenStyle LastPenStyle { get; set; } = PenStyle.SeewoCalligraphy;
        public string LastBoardColorHex { get; set; } = "#FF1D3C34";
    }

    public static AppSettings Load()
    {
        var settings = new AppSettings();
        try
        {
            if (!File.Exists(ConfigFile))
                return settings;

            string json = File.ReadAllText(ConfigFile);
            var dto = JsonSerializer.Deserialize<SettingsDto>(json);
            if (dto == null)
                return settings;

            if (dto.Brush != null) settings.Brush = dto.Brush;
            if (dto.ShapeRecognition != null) settings.ShapeRecognition = dto.ShapeRecognition;
            settings.Laser.Mode = dto.LaserMode;
            settings.Laser.FadeDurationMs = dto.LaserFadeDurationMs;
            settings.Laser.Size = dto.LaserSize;
            settings.Laser.HaloIntensity = dto.LaserHaloIntensity;
            settings.Laser.HaloSpread = dto.LaserHaloSpread;
            try { settings.Laser.Color = (Color)ColorConverter.ConvertFromString(dto.LaserColorHex); } catch { }
            settings.EraserMode = dto.EraserMode;
            settings.EraserRadius = dto.EraserRadius;
            settings.EnableInkGlow = dto.EnableInkGlow;
            settings.EnableScribbleErase = dto.EnableScribbleErase;
            settings.EnablePalmEraser = dto.EnablePalmEraser;
            settings.PalmThresholdPx = dto.PalmThresholdPx;
            settings.EnablePptSync = dto.EnablePptSync;
            settings.AutoCloseSeewoPincoAnnotation = dto.AutoCloseSeewoPincoAnnotation;
            settings.EnableMultiUserInk = dto.EnableMultiUserInk;
            settings.WhiteboardPanMode = dto.WhiteboardPanMode;
            settings.WhiteboardScrollStep = Math.Clamp(dto.WhiteboardScrollStep, 0.25, 1.60);
            settings.WhiteboardGridStyle = dto.WhiteboardGridStyle;
            settings.WhiteboardGridSpacing = Math.Clamp(dto.WhiteboardGridSpacing, 24.0, 96.0);
            settings.WhiteboardGridOpacity = Math.Clamp(dto.WhiteboardGridOpacity, 0.08, 0.65);
            settings.MediaFitMode = dto.MediaFitMode;
            settings.DarkBackdropForMedia = dto.DarkBackdropForMedia;
            settings.PdfDefaultScrollMode = dto.PdfDefaultScrollMode;
            settings.StartupMode = dto.StartupMode;
            settings.HighlighterOpacity = Math.Clamp(dto.HighlighterOpacity, 0.18, 0.85);
            settings.DockScaleFactor = Math.Clamp(dto.DockScaleFactor, 0.80, 1.25);
            settings.DockOpacity = Math.Clamp(dto.DockOpacity, 0.65, 1.0);
            settings.ShowStatusBadge = dto.ShowStatusBadge;
            settings.DockSnapMode = dto.DockSnapMode;
            settings.ToolbarTheme = dto.ToolbarTheme;
            settings.LastPenColorHex = string.IsNullOrWhiteSpace(dto.LastPenColorHex) ? "#FFEF4444" : dto.LastPenColorHex;
            settings.LastPenThickness = dto.LastPenThickness > 0 ? dto.LastPenThickness : 6.5;
            settings.LastPenStyle = dto.LastPenStyle;
            settings.LastBoardColorHex = string.IsNullOrWhiteSpace(dto.LastBoardColorHex) ? "#FF1D3C34" : dto.LastBoardColorHex;
        }
        catch
        {
            // Ignore corrupted config file and fall back to defaults
        }

        return settings;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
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
                EraserRadius = settings.EraserRadius,
                EnableInkGlow = settings.EnableInkGlow,
                EnableScribbleErase = settings.EnableScribbleErase,
                EnablePalmEraser = settings.EnablePalmEraser,
                PalmThresholdPx = settings.PalmThresholdPx,
                EnablePptSync = settings.EnablePptSync,
                AutoCloseSeewoPincoAnnotation = settings.AutoCloseSeewoPincoAnnotation,
                EnableMultiUserInk = settings.EnableMultiUserInk,
                WhiteboardPanMode = settings.WhiteboardPanMode,
                WhiteboardScrollStep = settings.WhiteboardScrollStep,
                WhiteboardGridStyle = settings.WhiteboardGridStyle,
                WhiteboardGridSpacing = settings.WhiteboardGridSpacing,
                WhiteboardGridOpacity = settings.WhiteboardGridOpacity,
                MediaFitMode = settings.MediaFitMode,
                DarkBackdropForMedia = settings.DarkBackdropForMedia,
                PdfDefaultScrollMode = settings.PdfDefaultScrollMode,
                StartupMode = settings.StartupMode,
                HighlighterOpacity = settings.HighlighterOpacity,
                DockScaleFactor = settings.DockScaleFactor,
                DockOpacity = settings.DockOpacity,
                ShowStatusBadge = settings.ShowStatusBadge,
                DockSnapMode = settings.DockSnapMode,
                ToolbarTheme = settings.ToolbarTheme,
                LastPenColorHex = settings.LastPenColorHex,
                LastPenThickness = settings.LastPenThickness,
                LastPenStyle = settings.LastPenStyle,
                LastBoardColorHex = settings.LastBoardColorHex
            };

            string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigFile, json);
        }
        catch
        {
            // Non-fatal
        }
    }
}

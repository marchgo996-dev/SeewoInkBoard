using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 矢量笔迹归档与自动保存服务（.seewoink JSON 格式）：
/// - 支持手动导出 / 导入桌面与多页白板笔迹（含图形、函数、填色、贴纸）
/// - 支持关闭 PDF / 展台 / A4 时自动保存笔迹快照至 %LOCALAPPDATA%\SeewoInkBoard\Autosave
/// - 支持关闭软件时自动保存桌面与白板笔迹，并在下次启动时自动恢复
/// </summary>
public static class InkArchiveService
{
    public static string AutosaveDir => AppDataPaths.AutosaveDir;

    private static string LatestSessionFile => Path.Combine(AutosaveDir, "session_latest.seewoink");
    private static string LatestSessionBackupFile => Path.Combine(AutosaveDir, "session_latest.bak");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private sealed class InkArchiveDto
    {
        public int Version { get; set; } = 1;
        public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
        public string Category { get; set; } = "session";
        public int CurrentBoardPageIndex { get; set; }
        public bool? WasWhiteboardMode { get; set; }
        public PageDto? ScreenPage { get; set; }
        public List<PageDto> BoardPages { get; set; } = new();
    }

    private sealed class PageDto
    {
        public string? BackgroundColorHex { get; set; }
        public PaperTemplate Template { get; set; } = PaperTemplate.FreeCanvas;
        public double ZoomFactor { get; set; } = 1.0;
        public double PanX { get; set; }
        public double PanY { get; set; }
        public List<StrokeDto> Strokes { get; set; } = new();
    }

    public sealed class StrokeDto
    {
        public string ColorHex { get; set; } = "#FFEF4444";
        public double BaseThickness { get; set; } = 6.5;
        public PenStyle PenStyle { get; set; } = PenStyle.SeewoCalligraphy;
        public ToolMode ShapeMode { get; set; } = ToolMode.Pen;
        public byte HighlighterAlpha { get; set; } = 107;
        public bool IsTapeRevealed { get; set; }
        public double? EndDwellMs { get; set; }
        public double StartX { get; set; }
        public double StartY { get; set; }
        public double EndX { get; set; }
        public double EndY { get; set; }
        public bool IsCustomPathClosed { get; set; }
        public bool IsRecognizedPerfectCircle { get; set; }
        public bool ShowCircleCenterO { get; set; }
        public bool ShowAxesPositiveDirection { get; set; } = true;
        public AxesTickMode AxesTickMode { get; set; }
        public double AxesPxPerUnit { get; set; }
        public string? FunctionExpression { get; set; }
        public double AxesOriginRatioX { get; set; } = 0.5;
        public double AxesOriginRatioY { get; set; } = 0.5;
        public bool HasCustomCuboidDepth { get; set; }
        public double CuboidDepthX { get; set; }
        public double CuboidDepthY { get; set; }
        public double AxesXMin { get; set; } = -10.0;
        public double AxesXMax { get; set; } = 10.0;
        public double AxesYMin { get; set; } = -8.0;
        public double AxesYMax { get; set; } = 8.0;
        public string? FillColorHex { get; set; }
        public byte FillAlpha { get; set; } = 96;
        public double StickerRotationDeg { get; set; }
        public bool StickerFlipX { get; set; }
        public bool StickerFlipY { get; set; }
        public string? StickerPngBase64 { get; set; }
        /// <summary>矢量切分橡皮擦后产生的无采样点布尔轮廓（WPF PathGeometry 路径数据），用于记忆恢复后继续编辑。</summary>
        public string? GeometryPathData { get; set; }
        /// <summary>坐标系/函数曲线被精准橡皮局部切削后的实心轮廓标记（保留原几何类型与智能刻度元数据）。</summary>
        public bool IsVectorCarved { get; set; }
        public List<double[]> Points { get; set; } = new();
        public List<double[]>? CustomPath { get; set; }
    }

    public static bool ExportToFile(
        string filePath,
        WhiteboardPage? screenPage,
        IReadOnlyList<WhiteboardPage> boardPages,
        int currentBoardPageIndex,
        string category = "export",
        bool? wasWhiteboardMode = null)
    {
        try
        {
            var dto = new InkArchiveDto
            {
                Category = category,
                CurrentBoardPageIndex = currentBoardPageIndex,
                WasWhiteboardMode = wasWhiteboardMode,
                ScreenPage = screenPage != null ? ToPageDto(screenPage) : null,
                BoardPages = boardPages.Select(ToPageDto).ToList()
            };

            string json = JsonSerializer.Serialize(dto, JsonOpts);
            AppDataPaths.WriteAllTextAtomic(filePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static (WhiteboardPage? ScreenPage, List<WhiteboardPage> BoardPages, int CurrentPageIndex)? ImportFromFile(string filePath)
    {
        var detailed = ImportFromFileDetailed(filePath);
        if (detailed == null)
            return null;
        return (detailed.Value.ScreenPage, detailed.Value.BoardPages, detailed.Value.CurrentPageIndex);
    }

    private static (WhiteboardPage? ScreenPage, List<WhiteboardPage> BoardPages, int CurrentPageIndex, bool? WasWhiteboardMode)? ImportFromFileDetailed(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            string json = File.ReadAllText(filePath);
            var dto = JsonSerializer.Deserialize<InkArchiveDto>(json, JsonOpts);
            if (dto == null) return null;

            WhiteboardPage? screen = dto.ScreenPage != null ? FromPageDto(dto.ScreenPage) : null;
            var boards = dto.BoardPages.Select(FromPageDto).ToList();
            return (screen, boards, dto.CurrentBoardPageIndex, dto.WasWhiteboardMode);
        }
        catch
        {
            return null;
        }
    }

    public static void AutoSaveSession(
        WhiteboardPage screenPage,
        IReadOnlyList<WhiteboardPage> boardPages,
        int currentPageIndex,
        bool isWhiteboardMode = false)
    {
        try
        {
            if (File.Exists(LatestSessionFile) && new FileInfo(LatestSessionFile).Length > 16)
                File.Copy(LatestSessionFile, LatestSessionBackupFile, overwrite: true);
        }
        catch { }

        ExportToFile(
            LatestSessionFile,
            screenPage,
            boardPages,
            currentPageIndex,
            category: "session",
            wasWhiteboardMode: isWhiteboardMode);
    }

    public static (WhiteboardPage? ScreenPage, List<WhiteboardPage> BoardPages, int CurrentPageIndex)? TryLoadLatestSession()
    {
        var detailed = TryLoadLatestSessionDetailed();
        if (detailed == null)
            return null;
        return (detailed.Value.ScreenPage, detailed.Value.BoardPages, detailed.Value.CurrentPageIndex);
    }

    public static (WhiteboardPage? ScreenPage, List<WhiteboardPage> BoardPages, int CurrentPageIndex, bool? WasWhiteboardMode)? TryLoadLatestSessionDetailed()
    {
        return ImportFromFileDetailed(LatestSessionFile) ?? ImportFromFileDetailed(LatestSessionBackupFile);
    }

    public static string? ArchiveSnapshot(string category, IEnumerable<WhiteboardPage> pages)
    {
        var list = pages.Where(p => p != null && p.Strokes.Count > 0).ToList();
        if (list.Count == 0)
            return null;

        try
        {
            Directory.CreateDirectory(AutosaveDir);
            string safeCat = string.Concat(category.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
            string file = Path.Combine(AutosaveDir, $"{safeCat}_{DateTime.Now:yyyyMMdd_HHmmss}.seewoink");
            if (!ExportToFile(file, screenPage: null, list, 0, category: safeCat))
                return null;

            PruneOldArchives(50);
            return file;
        }
        catch
        {
            return null;
        }
    }

    private static void PruneOldArchives(int maxKeep)
    {
        try
        {
            var files = Directory.GetFiles(AutosaveDir, "*.seewoink")
                .Where(f => !string.Equals(Path.GetFileName(f), "session_latest.seewoink", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(maxKeep)
                .ToList();
            foreach (var f in files)
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    private static PageDto ToPageDto(WhiteboardPage page)
    {
        var dto = new PageDto
        {
            Template = page.Template,
            ZoomFactor = page.ZoomFactor,
            PanX = page.PanOffset.X,
            PanY = page.PanOffset.Y
        };

        foreach (var st in page.Strokes)
            dto.Strokes.Add(ToStrokeDto(st));
        return dto;
    }

    private static WhiteboardPage FromPageDto(PageDto dto)
    {
        var page = new WhiteboardPage
        {
            Template = Enum.IsDefined(dto.Template) ? dto.Template : PaperTemplate.FreeCanvas,
            ZoomFactor = Math.Clamp(dto.ZoomFactor > 0.1 ? dto.ZoomFactor : 1.0, 0.35, 4.0),
            PanOffset = new Vector(dto.PanX, dto.PanY)
        };

        foreach (var sDto in dto.Strokes)
        {
            var st = FromStrokeDto(sDto);
            if (st != null)
                page.Strokes.Add(st);
        }
        return page;
    }

    internal static StrokeDto ToStrokeDto(InkStrokeData st)
    {
        var dto = new StrokeDto
        {
            ColorHex = ColorToHex(st.Color),
            BaseThickness = st.BaseThickness,
            PenStyle = st.PenStyle,
            ShapeMode = st.ShapeMode,
            HighlighterAlpha = st.HighlighterAlpha,
            IsTapeRevealed = st.IsTapeRevealed,
            EndDwellMs = st.EndDwellMs > 0 ? Math.Round(st.EndDwellMs, 1) : null,
            StartX = st.ShapeStart.X,
            StartY = st.ShapeStart.Y,
            EndX = st.ShapeEnd.X,
            EndY = st.ShapeEnd.Y,
            IsCustomPathClosed = st.IsCustomPathClosed,
            IsRecognizedPerfectCircle = st.IsRecognizedPerfectCircle,
            ShowCircleCenterO = st.ShowCircleCenterO,
            ShowAxesPositiveDirection = st.ShowAxesPositiveDirection,
            AxesTickMode = st.AxesTickMode,
            AxesPxPerUnit = st.AxesPxPerUnit,
            FunctionExpression = st.FunctionExpression,
            IsVectorCarved = st.IsVectorCarved,
            AxesOriginRatioX = st.AxesOriginRatioX,
            AxesOriginRatioY = st.AxesOriginRatioY,
            HasCustomCuboidDepth = st.HasCustomCuboidDepth,
            CuboidDepthX = st.CuboidDepthX,
            CuboidDepthY = st.CuboidDepthY,
            AxesXMin = st.AxesXMin,
            AxesXMax = st.AxesXMax,
            AxesYMin = st.AxesYMin,
            AxesYMax = st.AxesYMax,
            FillColorHex = st.FillColor.HasValue ? ColorToHex(st.FillColor.Value) : null,
            FillAlpha = st.FillAlpha,
            StickerRotationDeg = st.StickerRotationDeg,
            StickerFlipX = st.StickerFlipX,
            StickerFlipY = st.StickerFlipY
        };

        foreach (var pt in st.RawPoints)
            dto.Points.Add(new[] { Math.Round(pt.Position.X, 2), Math.Round(pt.Position.Y, 2), Math.Round(pt.TimestampMs, 1), Math.Round(pt.Pressure, 3), Math.Round(pt.Radius, 2) });

        if (st.CustomPathPoints != null && st.CustomPathPoints.Count > 0)
            dto.CustomPath = st.CustomPathPoints.Select(p => new[] { Math.Round(p.X, 2), Math.Round(p.Y, 2) }).ToList();

        if (st.ShapeMode == ToolMode.StickerImage && st.StickerImage != null)
        {
            try
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(st.StickerImage));
                using var ms = new MemoryStream();
                enc.Save(ms);
                dto.StickerPngBase64 = Convert.ToBase64String(ms.ToArray());
            }
            catch { }
        }

        // 精准矢量切分擦除后的笔迹片段及自定义函数曲线没有 RawPoints，单独保存矢量轮廓路径，
        // 避免重启恢复时被重建成默认直线。
        if ((!st.IsShape || st.IsVectorCarved || st.ShapeMode == ToolMode.CustomFunction) && st.RawPoints.Count == 0 && st.CachedGeometry != null)
        {
            try
            {
                // GetFlattenedPathGeometry 会把套索移动/缩放/旋转后挂在 Geometry.Transform 上的矩阵一并烘焙进坐标，
                // 再以极细容差写出矢量路径（ToString 单独不会包含 Transform）。
                var baked = PathGeometry.CreateFromGeometry(st.CachedGeometry);
                var flat = baked.GetFlattenedPathGeometry(0.02, ToleranceType.Absolute);
                flat.Freeze();
                dto.GeometryPathData = flat.ToString(CultureInfo.InvariantCulture);
            }
            catch { }
        }

        return dto;
    }

    internal static InkStrokeData? FromStrokeDto(StrokeDto dto)
    {
        var st = new InkStrokeData
        {
            Color = TryParseColor(dto.ColorHex) ?? Color.FromRgb(239, 68, 68),
            BaseThickness = Math.Clamp(dto.BaseThickness, 0.3, 60.0),
            PenStyle = Enum.IsDefined(dto.PenStyle) ? dto.PenStyle : PenStyle.SeewoCalligraphy,
            ShapeMode = dto.ShapeMode,
            IsVectorCarved = dto.IsVectorCarved,
            HighlighterAlpha = dto.HighlighterAlpha,
            IsTapeRevealed = dto.IsTapeRevealed,
            EndDwellMs = dto.EndDwellMs ?? 0.0,
            ShapeStart = new Point(dto.StartX, dto.StartY),
            ShapeEnd = new Point(dto.EndX, dto.EndY),
            IsCustomPathClosed = dto.IsCustomPathClosed,
            IsRecognizedPerfectCircle = dto.IsRecognizedPerfectCircle,
            ShowCircleCenterO = dto.ShowCircleCenterO,
            ShowAxesPositiveDirection = dto.ShowAxesPositiveDirection,
            AxesTickMode = dto.AxesTickMode,
            AxesPxPerUnit = dto.AxesPxPerUnit,
            FunctionExpression = dto.FunctionExpression,
            AxesOriginRatioX = dto.AxesOriginRatioX,
            AxesOriginRatioY = dto.AxesOriginRatioY,
            HasCustomCuboidDepth = dto.HasCustomCuboidDepth,
            CuboidDepthX = dto.CuboidDepthX,
            CuboidDepthY = dto.CuboidDepthY,
            AxesXMin = dto.AxesXMin,
            AxesXMax = dto.AxesXMax,
            AxesYMin = dto.AxesYMin,
            AxesYMax = dto.AxesYMax,
            FillColor = TryParseColor(dto.FillColorHex),
            FillAlpha = dto.FillAlpha,
            StickerRotationDeg = dto.StickerRotationDeg,
            StickerFlipX = dto.StickerFlipX,
            StickerFlipY = dto.StickerFlipY,
            IsFinalized = true
        };

        foreach (var arr in dto.Points)
        {
            if (arr.Length >= 5)
                st.RawPoints.Add(new InkSamplePoint(new Point(arr[0], arr[1]), arr[2], arr[3], arr[4]));
            else if (arr.Length >= 2)
                st.RawPoints.Add(new InkSamplePoint(new Point(arr[0], arr[1]), 0, 0.5, st.BaseThickness * 0.5));
        }

        if (dto.CustomPath != null && dto.CustomPath.Count > 0)
            st.CustomPathPoints = dto.CustomPath.Where(a => a.Length >= 2).Select(a => new Point(a[0], a[1])).ToList();

        if ((!st.IsShape || dto.IsVectorCarved || st.ShapeMode == ToolMode.CustomFunction) && !string.IsNullOrWhiteSpace(dto.GeometryPathData))
        {
            try
            {
                Geometry? parsed = Geometry.Parse(dto.GeometryPathData);
                if (parsed != null)
                {
                    parsed.Freeze();
                    st.CachedGeometry = parsed;
                    var b = parsed.Bounds;
                    if (st.ShapeMode == ToolMode.CustomFunction && !b.IsEmpty)
                        b.Inflate(st.BaseThickness * 0.5 + 4.0, st.BaseThickness * 0.5 + 4.0);
                    st.Bounds = b;
                    return st;
                }
            }
            catch { }
        }

        if (st.ShapeMode == ToolMode.StickerImage && !string.IsNullOrEmpty(dto.StickerPngBase64))
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(dto.StickerPngBase64);
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                st.StickerImage = bmp;
                SeewoStrokeAlgorithm.RebuildShapeGeometry(st);
                return st;
            }
            catch
            {
                return null;
            }
        }

        SeewoStrokeAlgorithm.RebuildStrokeGeometry(st);
        return st.CachedGeometry != null ? st : null;
    }

    private static string ColorToHex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static Color? TryParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return null; }
    }
}

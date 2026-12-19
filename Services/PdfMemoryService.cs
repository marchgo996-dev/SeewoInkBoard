using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// PDF 讲义「记忆」：按源文件路径为每个 PDF 建立独立记忆档案，持久保存
/// 手动星标、标签、逻辑首页起点、插入的模板页结构、滚动/单页两种模式下的全部批注笔迹。
/// 笔迹以原始采样点 + 图形参数归档（不存位图/不存轮廓缓存），恢复后重建为可继续书写、擦除、套索编辑的原生 InkStrokeData。
/// </summary>
public static class PdfMemoryService
{
    public sealed class PdfMemorySnapshot
    {
        public int Version { get; set; } = 1;
        public string SourcePath { get; set; } = string.Empty;
        public long SourceLength { get; set; }
        public long SourceLastWriteUtcTicks { get; set; }
        public int SourcePageCount { get; set; }
        public int FirstNumberedPageIndex { get; set; }
        public bool WasScrollMode { get; set; } = true;
        public int LastPageIndex { get; set; }
        public List<int> ManualStarredPages { get; set; } = new();
        public Dictionary<int, List<string>> PageTags { get; set; } = new();
        public List<PdfMemoryWorkspacePage> WorkspacePages { get; set; } = new();
        public List<PdfMemoryInkPage> ScrollInk { get; set; } = new();
        public List<PdfMemoryInkPage> SingleInk { get; set; } = new();
        public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class PdfMemoryWorkspacePage
    {
        /// <summary>&gt;= 0 为原 PDF 的 0 基页索引；-1 表示用户在本文档中插入的模板页。</summary>
        public int OriginalPageIndex { get; set; } = -1;
        public PaperTemplate Template { get; set; } = PaperTemplate.FreeCanvas;
        public string PaperColorHex { get; set; } = "#FFFFFFFF";
        public double AspectRatio { get; set; } = 210.0 / 297.0;
    }

    public sealed class PdfMemoryInkPage
    {
        public int PageIndex { get; set; }
        /// <summary>坐标已归一化到所属页面：以页面显示矩形宽度为 1 单位。</summary>
        public List<InkArchiveService.StrokeDto> Strokes { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly object IoLock = new();

    public static string GetMemoryFilePath(string pdfPath)
    {
        string full;
        try { full = Path.GetFullPath(pdfPath).Trim(); }
        catch { full = pdfPath ?? string.Empty; }
        // Windows 路径大小写不敏感：统一规范化后再哈希，重命名大小写不影响记忆命中。
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant()));
        return Path.Combine(AppDataPaths.PdfMemoryDir, Convert.ToHexString(hash).ToLowerInvariant() + ".json");
    }

    /// <summary>读取与当前 PDF 页数兼容的记忆；无档案/损坏/源文件页数已变化时返回 null。</summary>
    public static PdfMemorySnapshot? Load(string pdfPath, int currentSourcePageCount, bool requireMatchingFileIdentity = false)
    {
        try
        {
            string file = GetMemoryFilePath(pdfPath);
            if (!File.Exists(file))
                return null;
            string json = File.ReadAllText(file, Encoding.UTF8);
            var snapshot = JsonSerializer.Deserialize<PdfMemorySnapshot>(json, JsonOpts);
            if (snapshot == null || snapshot.Version != 1)
                return null;
            if (snapshot.SourcePageCount != currentSourcePageCount || currentSourcePageCount <= 0)
                return null;
            if (requireMatchingFileIdentity)
            {
                // 覆盖保存同名导出 PDF 后，旧文件留下的记忆必须失效；文件大小与最后写入时间都一致才视为本次导出的新鲜记忆。
                var fi = new FileInfo(pdfPath);
                if (!fi.Exists || snapshot.SourceLength != fi.Length || snapshot.SourceLastWriteUtcTicks != fi.LastWriteTimeUtc.Ticks)
                    return null;
            }
            snapshot.ManualStarredPages ??= new();
            snapshot.PageTags ??= new();
            snapshot.WorkspacePages ??= new();
            snapshot.ScrollInk ??= new();
            snapshot.SingleInk ??= new();
            return snapshot;
        }
        catch
        {
            return null;
        }
    }

    public static bool Save(string pdfPath, PdfMemorySnapshot snapshot)
    {
        try
        {
            lock (IoLock)
            {
                string file = GetMemoryFilePath(pdfPath);
                string? dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                snapshot.SavedAtUtc = DateTime.UtcNow;
                string json = JsonSerializer.Serialize(snapshot, JsonOpts);
                string temp = file + ".tmp";
                File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, file, overwrite: true);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>将运行时画布逻辑坐标笔迹 DTO 归一化为页面相对坐标（x,y,线宽,半径 统一除以页面矩形宽度）。</summary>
    internal static void NormalizeStroke(InkArchiveService.StrokeDto dto, Rect pageRect)
    {
        if (pageRect.Width <= 0.01 || pageRect.Height <= 0.01)
            return;
        double k = 1.0 / pageRect.Width;
        double ox = pageRect.Left, oy = pageRect.Top;
        dto.BaseThickness *= k;
        if (dto.AxesPxPerUnit > 0)
            dto.AxesPxPerUnit *= k;
        dto.StartX = (dto.StartX - ox) * k;
        dto.StartY = (dto.StartY - oy) * k;
        dto.EndX = (dto.EndX - ox) * k;
        dto.EndY = (dto.EndY - oy) * k;
        if (dto.Points != null)
        {
            foreach (var arr in dto.Points)
            {
                if (arr == null || arr.Length < 2) continue;
                arr[0] = (arr[0] - ox) * k;
                arr[1] = (arr[1] - oy) * k;
                if (arr.Length > 4)
                    arr[4] *= k;
            }
        }
        if (dto.CustomPath != null)
        {
            foreach (var arr in dto.CustomPath)
            {
                if (arr == null || arr.Length < 2) continue;
                arr[0] = (arr[0] - ox) * k;
                arr[1] = (arr[1] - oy) * k;
            }
        }
        if (!string.IsNullOrWhiteSpace(dto.GeometryPathData))
        {
            try { dto.GeometryPathData = TransformGeometryPathData(dto.GeometryPathData, new Matrix(k, 0, 0, k, -ox * k, -oy * k), 4e-5); }
            catch { }
        }
    }

    /// <summary>将页面相对坐标 DTO 还原到当前窗口/布局下指定页面的画布逻辑坐标。</summary>
    internal static void DenormalizeStroke(InkArchiveService.StrokeDto dto, Rect pageRect)
    {
        if (pageRect.Width <= 0.01 || pageRect.Height <= 0.01)
            return;
        double k = pageRect.Width;
        double ox = pageRect.Left, oy = pageRect.Top;
        dto.BaseThickness *= k;
        if (dto.AxesPxPerUnit > 0)
            dto.AxesPxPerUnit *= k;
        dto.StartX = ox + dto.StartX * k;
        dto.StartY = oy + dto.StartY * k;
        dto.EndX = ox + dto.EndX * k;
        dto.EndY = oy + dto.EndY * k;
        if (dto.Points != null)
        {
            foreach (var arr in dto.Points)
            {
                if (arr == null || arr.Length < 2) continue;
                arr[0] = ox + arr[0] * k;
                arr[1] = oy + arr[1] * k;
                if (arr.Length > 4)
                    arr[4] *= k;
            }
        }
        if (dto.CustomPath != null)
        {
            foreach (var arr in dto.CustomPath)
            {
                if (arr == null || arr.Length < 2) continue;
                arr[0] = ox + arr[0] * k;
                arr[1] = oy + arr[1] * k;
            }
        }
        if (!string.IsNullOrWhiteSpace(dto.GeometryPathData))
        {
            try { dto.GeometryPathData = TransformGeometryPathData(dto.GeometryPathData, new Matrix(k, 0, 0, k, ox, oy), 0.02); }
            catch { }
        }
    }

    /// <summary>
    /// 对矢量擦除后保存的布尔轮廓路径施加坐标变换并重新序列化；用极细容差展平变换后的曲线，
    /// 保持为可继续擦除/移动/缩放的矢量路径（不转位图）。
    /// </summary>
    private static string TransformGeometryPathData(string pathData, Matrix matrix, double tolerance)
    {
        Geometry parsed = Geometry.Parse(pathData);
        var pg = PathGeometry.CreateFromGeometry(parsed);
        pg.Transform = new MatrixTransform(matrix);
        var transformed = pg.GetFlattenedPathGeometry(tolerance, ToleranceType.Absolute);
        transformed.Freeze();
        return transformed.ToString(CultureInfo.InvariantCulture);
    }
}

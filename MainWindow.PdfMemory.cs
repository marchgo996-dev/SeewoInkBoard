using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Services;

namespace SeewoInkBoard;

public partial class MainWindow
{
    #region PDF Document Memory (stars / editable ink / first page / inserted pages)

    private void SchedulePdfMemorySave()
    {
        if (!_hasPdfLoaded || !_isPdfMemoryReady)
            return;
        _isPdfMemoryDirty = true;
        if (_pdfMemorySaveTimer == null)
        {
            _pdfMemorySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            _pdfMemorySaveTimer.Tick += (_, _) =>
            {
                _pdfMemorySaveTimer.Stop();
                SavePdfMemoryNow();
            };
        }
        _pdfMemorySaveTimer.Stop();
        _pdfMemorySaveTimer.Start();
    }

    /// <summary>构建当前 PDF 工作区的完整可编辑快照（星标、标签、首页起点、插入页结构、归一化原生笔迹）；记忆落盘与导出内嵌工程共用。</summary>
    private PdfMemoryService.PdfMemorySnapshot? BuildCurrentPdfMemorySnapshot()
    {
        if (!_hasPdfLoaded || !_isPdfMemoryReady || _pdfService == null || _pdfPages.Count == 0)
            return null;
        string sourcePath = _pdfService.FilePath;
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;

        try
        {
            long length = 0, ticks = 0;
            try
            {
                var fi = new FileInfo(sourcePath);
                if (fi.Exists)
                {
                    length = fi.Length;
                    ticks = fi.LastWriteTimeUtc.Ticks;
                }
            }
            catch { }

            var snapshot = new PdfMemoryService.PdfMemorySnapshot
            {
                SourcePath = sourcePath,
                SourceLength = length,
                SourceLastWriteUtcTicks = ticks,
                SourcePageCount = _pdfService.PageCount,
                FirstNumberedPageIndex = Math.Clamp(_pdfFirstNumberedPageIndex, 0, Math.Max(0, _pdfPages.Count - 1)),
                WasScrollMode = _isPdfScrollMode,
                LastPageIndex = Math.Clamp(_pdfCurrentPageIndex, 0, Math.Max(0, _pdfPages.Count - 1)),
                ManualStarredPages = _pdfManualStarredPages.Where(i => i >= 0 && i < _pdfPages.Count).OrderBy(i => i).ToList(),
                PageTags = _pdfPageTags
                    .Where(kv => kv.Key >= 0 && kv.Key < _pdfPages.Count && kv.Value is { Count: > 0 })
                    .ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value))
            };

            foreach (var page in _pdfPages)
            {
                snapshot.WorkspacePages.Add(new PdfMemoryService.PdfMemoryWorkspacePage
                {
                    OriginalPageIndex = page.OriginalPageIndex,
                    Template = page.Template,
                    PaperColorHex = ToPdfMemoryHex(page.PaperColor),
                    AspectRatio = page.AspectRatio
                });
            }

            // 1) 连续滚动模式：按笔迹所属页面的逻辑卡片矩形归一化，恢复时自动适配当前窗口宽度与分页位置。
            if (_pdfScrollInkPage.Strokes.Count > 0)
            {
                var rects = GetPdfScrollLogicalRectsForMemory();
                var grouped = new Dictionary<int, List<InkArchiveService.StrokeDto>>();
                foreach (var stroke in _pdfScrollInkPage.Strokes)
                {
                    if (stroke.CachedGeometry == null)
                        continue;
                    int owner = FindOwningPdfPageIndex(stroke, rects);
                    if (owner < 0 || owner >= rects.Count)
                        continue;
                    try
                    {
                        var dto = InkArchiveService.ToStrokeDto(stroke);
                        PdfMemoryService.NormalizeStroke(dto, rects[owner]);
                        if (!grouped.TryGetValue(owner, out var list))
                        {
                            list = new List<InkArchiveService.StrokeDto>();
                            grouped[owner] = list;
                        }
                        list.Add(dto);
                    }
                    catch { }
                }
                foreach (var kv in grouped.OrderBy(k => k.Key))
                    snapshot.ScrollInk.Add(new PdfMemoryService.PdfMemoryInkPage { PageIndex = kv.Key, Strokes = kv.Value });
            }

            // 2) 单页翻页模式：每页独立笔迹同样归一化保存，恢复后与白板一样可擦除、撤销、套索移动/缩放/旋转。
            foreach (var kv in _pdfSingleInkPages.OrderBy(k => k.Key))
            {
                if (kv.Value.Strokes.Count == 0 || kv.Key < 0 || kv.Key >= _pdfPages.Count)
                    continue;
                Rect rect = GetPdfSingleLogicalRectForMemory(kv.Key);
                var list = new List<InkArchiveService.StrokeDto>();
                foreach (var stroke in kv.Value.Strokes)
                {
                    if (stroke.CachedGeometry == null)
                        continue;
                    try
                    {
                        var dto = InkArchiveService.ToStrokeDto(stroke);
                        PdfMemoryService.NormalizeStroke(dto, rect);
                        list.Add(dto);
                    }
                    catch { }
                }
                if (list.Count > 0)
                    snapshot.SingleInk.Add(new PdfMemoryService.PdfMemoryInkPage { PageIndex = kv.Key, Strokes = list });
            }

            return snapshot;
        }
        catch { return null; }
    }

    /// <summary>立即把当前 PDF 的星标、标签、首页起点、插入页与全部可编辑笔迹写入该文档专属记忆档案。</summary>
    private void SavePdfMemoryNow()
    {
        _pdfMemorySaveTimer?.Stop();
        var snapshot = BuildCurrentPdfMemorySnapshot();
        if (snapshot == null)
            return;
        if (PdfMemoryService.Save(snapshot.SourcePath, snapshot))
            _isPdfMemoryDirty = false;
    }

    /// <summary>
    /// 在已加载原 PDF 页信息后调用：若存在页数兼容的记忆档案，恢复插入页结构、星标、标签、首页起点及两种模式笔迹。
    /// 笔迹重建为普通 InkStrokeData 并直接加入画布页面，因此恢复后就是可继续编辑的原生笔迹。
    /// </summary>
    private bool TryRestorePdfMemory(string filePath, int sourcePageCount, List<PdfWorkspacePage> originalPages, out int restoredStrokeCount, bool requireFreshFileIdentity = false)
    {
        restoredStrokeCount = 0;
        var snapshot = PdfMemoryService.Load(filePath, sourcePageCount, requireFreshFileIdentity);
        if (snapshot == null)
            return false;

        try
        {
            // 校验并重建可见页工作区结构（原页 + 用户插入的模板页）。
            var restored = new List<PdfWorkspacePage>();
            if (snapshot.WorkspacePages.Count == 0)
            {
                restored.AddRange(originalPages);
            }
            else
            {
                var seen = new bool[sourcePageCount];
                bool valid = true;
                Color boardBg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);
                foreach (var wp in snapshot.WorkspacePages)
                {
                    if (wp == null)
                    {
                        valid = false;
                        break;
                    }
                    if (wp.OriginalPageIndex >= 0)
                    {
                        if (wp.OriginalPageIndex >= sourcePageCount || seen[wp.OriginalPageIndex])
                        {
                            valid = false;
                            break;
                        }
                        seen[wp.OriginalPageIndex] = true;
                        restored.Add(originalPages[wp.OriginalPageIndex]);
                    }
                    else if (wp.OriginalPageIndex == -1)
                    {
                        PaperTemplate template = Enum.IsDefined(wp.Template) ? wp.Template : PaperTemplate.FreeCanvas;
                        Color paper = TryParsePdfMemoryColor(wp.PaperColorHex) ?? Colors.White;
                        BitmapSource? preview = null;
                        try { preview = PdfExportService.RenderTemplatePaperBitmap(template, boardBg, paperBgOverride: paper); } catch { }
                        double aspect = wp.AspectRatio > 0.03 && wp.AspectRatio < 30
                            ? wp.AspectRatio
                            : preview != null ? preview.PixelWidth / (double)Math.Max(1, preview.PixelHeight) : 210.0 / 297.0;
                        restored.Add(new PdfWorkspacePage
                        {
                            OriginalPageIndex = -1,
                            Template = template,
                            PaperColor = paper,
                            AspectRatio = aspect,
                            Bitmap = preview,
                            Thumbnail = preview,
                            LastAccessTick = Environment.TickCount64
                        });
                    }
                    else
                    {
                        valid = false;
                        break;
                    }
                }
                if (!valid || seen.Any(v => !v))
                    return false;
            }

            _pdfPages.Clear();
            _pdfPages.AddRange(restored);
            int count = _pdfPages.Count;

            _isPdfScrollMode = snapshot.WasScrollMode;
            _pdfFirstNumberedPageIndex = Math.Clamp(snapshot.FirstNumberedPageIndex, 0, Math.Max(0, count - 1));
            // 每次打开从文档顶部开始，避免在逻辑布局尚未测量时恢复到中途滚动偏移；记忆重点是星标、笔迹与首页起点。
            _pdfCurrentPageIndex = 0;

            foreach (int star in snapshot.ManualStarredPages)
                if (star >= 0 && star < count)
                    _pdfManualStarredPages.Add(star);
            foreach (var kv in snapshot.PageTags)
                if (kv.Key >= 0 && kv.Key < count && kv.Value is { Count: > 0 })
                    _pdfPageTags[kv.Key] = kv.Value.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();

            // 恢复连续滚动模式笔迹：归一化坐标 → 当前窗口下各逻辑页卡片矩形坐标。
            var scrollRects = GetPdfScrollLogicalRectsForMemory();
            foreach (var inkPage in snapshot.ScrollInk)
            {
                if (inkPage == null || inkPage.PageIndex < 0 || inkPage.PageIndex >= scrollRects.Count || inkPage.Strokes == null)
                    continue;
                Rect rect = scrollRects[inkPage.PageIndex];
                foreach (var dto in inkPage.Strokes)
                {
                    if (dto == null) continue;
                    try
                    {
                        PdfMemoryService.DenormalizeStroke(dto, rect);
                        var stroke = InkArchiveService.FromStrokeDto(dto);
                        if (stroke != null)
                        {
                            _pdfScrollInkPage.Strokes.Add(stroke);
                            restoredStrokeCount++;
                        }
                    }
                    catch { }
                }
            }

            // 恢复单页翻页模式各页独立笔迹。
            foreach (var inkPage in snapshot.SingleInk)
            {
                if (inkPage == null || inkPage.PageIndex < 0 || inkPage.PageIndex >= count || inkPage.Strokes == null)
                    continue;
                Rect rect = GetPdfSingleLogicalRectForMemory(inkPage.PageIndex);
                foreach (var dto in inkPage.Strokes)
                {
                    if (dto == null) continue;
                    try
                    {
                        PdfMemoryService.DenormalizeStroke(dto, rect);
                        var stroke = InkArchiveService.FromStrokeDto(dto);
                        if (stroke != null)
                        {
                            GetOrCreatePdfSinglePage(inkPage.PageIndex).Strokes.Add(stroke);
                            restoredStrokeCount++;
                        }
                    }
                    catch { }
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 打开 InkFlow 导出的 PDF：从内嵌工程恢复为活墨迹。底稿由内嵌干净 PDF 提供（_pdfPages 每页对应底稿原始页），
    /// 这里把归一化笔迹、星标、标签、首页起点恢复到当前窗口布局，之后可继续擦除/移动/再导出。
    /// </summary>
    private bool TryRestoreEmbeddedExportedProject(PdfEditableProject project, int basePageCount, List<PdfWorkspacePage> basePages, out int restoredStrokeCount)
    {
        restoredStrokeCount = 0;
        var snapshot = project.Memory;
        if (snapshot == null || basePageCount <= 0 || basePages.Count != basePageCount)
            return false;
        try
        {
            _pdfPages.Clear();
            _pdfPages.AddRange(basePages);
            int count = _pdfPages.Count;
            _isPdfScrollMode = snapshot.WasScrollMode;
            _pdfFirstNumberedPageIndex = Math.Clamp(snapshot.FirstNumberedPageIndex, 0, Math.Max(0, count - 1));
            _pdfCurrentPageIndex = 0;
            foreach (int star in snapshot.ManualStarredPages)
                if (star >= 0 && star < count)
                    _pdfManualStarredPages.Add(star);
            foreach (var kv in snapshot.PageTags)
                if (kv.Key >= 0 && kv.Key < count && kv.Value is { Count: > 0 })
                    _pdfPageTags[kv.Key] = kv.Value.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();

            var scrollRects = GetPdfScrollLogicalRectsForMemory();
            foreach (var inkPage in snapshot.ScrollInk)
            {
                if (inkPage == null || inkPage.PageIndex < 0 || inkPage.PageIndex >= scrollRects.Count || inkPage.Strokes == null)
                    continue;
                Rect rect = scrollRects[inkPage.PageIndex];
                foreach (var dto in inkPage.Strokes)
                {
                    if (dto == null) continue;
                    try
                    {
                        PdfMemoryService.DenormalizeStroke(dto, rect);
                        var stroke = InkArchiveService.FromStrokeDto(dto);
                        if (stroke != null)
                        {
                            _pdfScrollInkPage.Strokes.Add(stroke);
                            restoredStrokeCount++;
                        }
                    }
                    catch { }
                }
            }
            foreach (var inkPage in snapshot.SingleInk)
            {
                if (inkPage == null || inkPage.PageIndex < 0 || inkPage.PageIndex >= count || inkPage.Strokes == null)
                    continue;
                Rect rect = GetPdfSingleLogicalRectForMemory(inkPage.PageIndex);
                foreach (var dto in inkPage.Strokes)
                {
                    if (dto == null) continue;
                    try
                    {
                        PdfMemoryService.DenormalizeStroke(dto, rect);
                        var stroke = InkArchiveService.FromStrokeDto(dto);
                        if (stroke != null)
                        {
                            GetOrCreatePdfSinglePage(inkPage.PageIndex).Strokes.Add(stroke);
                            restoredStrokeCount++;
                        }
                    }
                    catch { }
                }
            }
            return true;
        }
        catch { return false; }
    }

    private List<Rect> GetPdfScrollLogicalRectsForMemory()
    {
        var rects = new List<Rect>(_pdfPages.Count);
        double cw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double cardW = Math.Clamp(cw * 0.78, 560, 1280);
        double y = 20.0;
        foreach (var page in _pdfPages)
        {
            double aspect = page.AspectRatio > 0.03 ? page.AspectRatio : 210.0 / 297.0;
            double cardH = cardW / aspect;
            rects.Add(new Rect((cw - cardW) * 0.5, y, cardW, cardH));
            y += cardH + 18.0;
        }
        return rects;
    }

    private Rect GetPdfSingleLogicalRectForMemory(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= _pdfPages.Count)
            return new Rect(0, 0, 1, 1);
        double cw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double ch = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        double aspect = _pdfPages[pageIndex].AspectRatio > 0.03 ? _pdfPages[pageIndex].AspectRatio : 210.0 / 297.0;
        double availW = cw;
        double availH = Math.Max(100, ch - 104);
        double dispH = Math.Min(availH, availW / aspect);
        double dispW = dispH * aspect;
        return new Rect((availW - dispW) * 0.5, 12 + (availH - dispH) * 0.5, dispW, dispH);
    }

    private static int FindOwningPdfPageIndex(InkStrokeData stroke, IReadOnlyList<Rect> pageRects)
    {
        if (pageRects.Count == 0)
            return -1;
        Rect bounds = stroke.Bounds;
        if (bounds.IsEmpty && stroke.RawPoints.Count > 0)
        {
            var first = stroke.RawPoints[0].Position;
            bounds = new Rect(first, first);
        }
        if (bounds.IsEmpty && stroke.CachedGeometry != null)
            bounds = stroke.CachedGeometry.Bounds;
        if (bounds.IsEmpty)
            return 0;

        int best = 0;
        double bestArea = 0;
        for (int i = 0; i < pageRects.Count; i++)
        {
            Rect inter = Rect.Intersect(bounds, pageRects[i]);
            double area = inter.IsEmpty ? 0 : inter.Width * inter.Height;
            if (area > bestArea)
            {
                bestArea = area;
                best = i;
            }
        }
        if (bestArea > 0.01)
            return best;

        // 没有重叠（例如笔迹刚好落在页间空隙）：归到离笔迹中心最近的一页。
        var center = new Point(bounds.Left + bounds.Width * 0.5, bounds.Top + bounds.Height * 0.5);
        double bestDist = double.PositiveInfinity;
        for (int i = 0; i < pageRects.Count; i++)
        {
            Rect r = pageRects[i];
            double dx = center.X < r.Left ? r.Left - center.X : center.X > r.Right ? center.X - r.Right : 0;
            double dy = center.Y < r.Top ? r.Top - center.Y : center.Y > r.Bottom ? center.Y - r.Bottom : 0;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }
        return best;
    }

    private static string ToPdfMemoryHex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static Color? TryParsePdfMemoryColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return null;
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return null; }
    }

    #endregion
}

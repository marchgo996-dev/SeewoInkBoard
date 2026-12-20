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
    private bool _isPreparingBoardShare;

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
            if (!_settings.AllowCameraPdfSplitScreen)
            {
                if (_hasPhoneCastActive) StopPhoneCast();
                if (_hasCameraActive) await StopCameraAsync();
            }
            StopAndClearVideo();
            BgImage.Source = null;
            BgImage.Visibility = Visibility.Collapsed;

            ShowToast("正在加载 PDF 讲义...");
            _pdfService ??= new PdfDocumentService();
            // 若打开的是 InkFlow 自己导出的可编辑 PDF：提取内嵌干净底稿供屏幕渲染/再次导出，批注由内嵌工程还原为活笔迹。
            PdfEditableProject? embeddedProject = null;
            string renderContentPath = filePath;
            string exportSourcePath = filePath;
            if (PdfProjectEmbedService.TryReadExportedProject(filePath, out var embedded, out var embeddedBaseBytes) &&
                embedded != null && embeddedBaseBytes != null)
            {
                try
                {
                    renderContentPath = PdfProjectEmbedService.WriteExtractedBase(embeddedBaseBytes, filePath);
                    exportSourcePath = renderContentPath;
                    embeddedProject = embedded;
                }
                catch
                {
                    renderContentPath = filePath;
                    exportSourcePath = filePath;
                    embeddedProject = null;
                }
            }
            bool ok = await _pdfService.LoadAsync(filePath, renderContentPath);
            if (!ok)
            {
                ThemedMessageBox.Show(this, "该 PDF 文件没有可显示的页面。", "PDF 加载提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _pdfMemorySaveTimer?.Stop();
            _isPdfMemoryDirty = false;
            _isPdfMemoryReady = false;
            _pdfDocumentGeneration++;
            _hasPdfLoaded = true;
            _pdfExportSourcePath = exportSourcePath;
            _isA4ScrollMode = false;
            A4ControlBar.Visibility = Visibility.Collapsed;
            _isPdfScrollMode = _settings.PdfDefaultScrollMode;
            _pdfCurrentPageIndex = 0;
            _pdfFirstNumberedPageIndex = 0;
            _pdfZoom = 1.0;
            _pdfPages.Clear();
            _pdfScrollPageImages.Clear();
            _pdfSidebarThumbImages.Clear();
            _pdfRenderQueue.Clear();
            _pdfRenderQueued.Clear();
            _pdfThumbQueue.Clear();
            _pdfThumbRequested.Clear();
            _pdfSingleInkPages.Clear();
            _pdfManualStarredPages.Clear();
            _pdfAutoStarredPages.Clear();
            _pdfPageTags.Clear();
            _pdfSidebarFilter = 0;
            _pdfScrollInkPage.Strokes.Clear();
            _pdfScrollInkPage.PanOffset = new Vector(0, 0);
            _pdfScrollInkPage.ZoomFactor = 1.0;

            // 为全部页面建立轻量描述（不再限制 40 页）：仅记录原页索引与宽高比，不一次性解码全部大图。
            int total = _pdfService.PageCount;
            var originalPages = new List<PdfWorkspacePage>(total);
            for (int i = 0; i < total; i++)
            {
                var metrics = _pdfService.GetPageMetrics(i);
                originalPages.Add(new PdfWorkspacePage
                {
                    OriginalPageIndex = i,
                    AspectRatio = metrics.AspectRatio,
                    PaperColor = Colors.White
                });
            }

            // 尝试恢复该 PDF 专属记忆：星标、标签、第一页起点、插入页结构以及可编辑的原生笔迹。
            // 导出 PDF 优先采用与该导出文件大小/修改时间完全匹配的新鲜记忆（导出后在 InkFlow 中继续编辑的内容）；
            // 没有新鲜记忆时，直接使用 PDF 内嵌的可编辑工程还原批注。
            bool memoryRestored;
            bool restoredFromExportProject = false;
            int restoredStrokeCount;
            if (embeddedProject != null)
            {
                memoryRestored = TryRestorePdfMemory(filePath, total, originalPages, out restoredStrokeCount, requireFreshFileIdentity: true);
                if (!memoryRestored)
                {
                    memoryRestored = TryRestoreEmbeddedExportedProject(embeddedProject, total, originalPages, out restoredStrokeCount);
                    restoredFromExportProject = memoryRestored;
                }
            }
            else
            {
                memoryRestored = TryRestorePdfMemory(filePath, total, originalPages, out restoredStrokeCount);
            }
            int restoredStars = _pdfManualStarredPages.Count;
            if (!memoryRestored)
            {
                _pdfPages.Clear();
                _pdfPages.AddRange(originalPages);
            }

            // 先快速渲染前几页，实现秒开体验
            int preload = Math.Min(total, 3);
            for (int i = 0; i < preload; i++)
            {
                var bmp = await _pdfService.RenderPageAsync(i, 1600);
                if (bmp != null)
                {
                    var page = originalPages[i];
                    page.Bitmap = bmp;
                    page.LastAccessTick = Environment.TickCount64;
                }
            }

            PdfFileNameText.Text = _pdfService.FileName;
            PdfScrollModeText.Text = _isPdfScrollMode ? "滚动" : "单页";
            BtnPdfZoomReset.Content = "100%";
            MediaBackdropBorder.Visibility = _settings.DarkBackdropForMedia ? Visibility.Visible : Visibility.Collapsed;

            SetWhiteboardMode(true);
            ApplyPdfViewMode();
            _isPdfMemoryReady = true;
            _isPdfMemoryDirty = false;
            if (memoryRestored)
            {
                // 自动星标由笔迹几何识别得到：恢复笔迹后静默重算，手动画星与自动星标都能回来。
                SyncPdfAutoStarsFromInk(silent: true);
                UpdatePdfIndicator();
            }
            if (restoredFromExportProject)
                ShowToast($"已打开导出的可编辑 PDF：{_pdfPages.Count} 页 · 原批注 {restoredStrokeCount} 条已还原为可继续擦除/编辑的活笔迹");
            else if (memoryRestored && (restoredStrokeCount > 0 || restoredStars > 0 || _pdfFirstNumberedPageIndex > 0))
                ShowToast($"已打开 PDF 并恢复记忆（{_pdfPages.Count} 页 · {restoredStrokeCount} 条可编辑笔迹 · {restoredStars} 个星标 · 第一页第 {_pdfFirstNumberedPageIndex + 1} 张）");
            else
                ShowToast($"已打开 PDF（共 {_pdfPages.Count} 页，{(_isPdfScrollMode ? "连续滚动模式，滚轮/双指即可上下翻阅" : "单页翻页模式")}）");
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"无法打开 PDF 文件：{ex.Message}", "PDF 加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            ClosePdfDocument();
        }
    }

    #region Lazy PDF Page Rendering Cache (unlimited pages)

    private void TouchPdfPage(PdfWorkspacePage page)
    {
        page.LastAccessTick = Environment.TickCount64;
    }

    /// <summary>请求渲染某页显示位图（已缓存或模板页立即返回）。priority=true 时插队优先渲染。</summary>
    private void RequestPdfPageRender(PdfWorkspacePage page, bool priority = false)
    {
        if (!_hasPdfLoaded || !page.IsOriginalPdfPage || page.Bitmap != null)
            return;
        int idx = _pdfPages.IndexOf(page);
        if (idx < 0)
            return;
        TouchPdfPage(page);
        if (!_pdfRenderQueued.Add(idx))
            return;
        if (priority)
            _pdfRenderQueue.Insert(0, idx);
        else
            _pdfRenderQueue.Add(idx);
        PumpPdfRenderQueue();
    }

    private void PumpPdfRenderQueue()
    {
        if (_pdfRenderPumpRunning || !_hasPdfLoaded || _pdfRenderQueue.Count == 0)
            return;
        _pdfRenderPumpRunning = true;
        _ = RunPdfRenderPumpAsync(_pdfDocumentGeneration, _pdfService?.FilePath);
    }

    private async Task RunPdfRenderPumpAsync(int generation, string? loadedPath)
    {
        try
        {
            while (_hasPdfLoaded && generation == _pdfDocumentGeneration && _pdfRenderQueue.Count > 0)
            {
                int idx = _pdfRenderQueue[0];
                _pdfRenderQueue.RemoveAt(0);
                _pdfRenderQueued.Remove(idx);
                if (idx < 0 || idx >= _pdfPages.Count)
                    continue;
                var page = _pdfPages[idx];
                if (!page.IsOriginalPdfPage || page.Bitmap != null)
                    continue;

                BitmapSource? bmp = null;
                try
                {
                    bmp = await _pdfService!.RenderPageAsync(page.OriginalPageIndex, 1600);
                }
                catch { }

                if (bmp == null || !_hasPdfLoaded || generation != _pdfDocumentGeneration || _pdfService?.FilePath != loadedPath)
                    continue;
                if (!_pdfPages.Contains(page))
                    continue;

                page.Bitmap = bmp;
                TouchPdfPage(page);
                OnPdfPageBitmapReady(page);
                TrimPdfBitmapCache();
            }
        }
        catch { }
        finally
        {
            _pdfRenderPumpRunning = false;
            if (_hasPdfLoaded && _pdfRenderQueue.Count > 0)
                PumpPdfRenderQueue();
        }
    }

    private void OnPdfPageBitmapReady(PdfWorkspacePage page)
    {
        if (!_hasPdfLoaded)
            return;
        if (_pdfScrollPageImages.TryGetValue(page, out var scrollImg))
            scrollImg.Source = page.Bitmap;
        if (!_isPdfScrollMode && _pdfCurrentPageIndex >= 0 && _pdfCurrentPageIndex < _pdfPages.Count &&
            ReferenceEquals(_pdfPages[_pdfCurrentPageIndex], page))
            PdfSinglePageImage.Source = page.Bitmap;
        if (_pdfSidebarThumbImages.TryGetValue(page, out var thumbImg))
            thumbImg.Source = page.Bitmap ?? page.Thumbnail;
    }

    /// <summary>限制完整显示位图缓存数量，优先淘汰远离当前页的旧页；页码、来源与矢量导出完全不依赖这些缓存。</summary>
    private void TrimPdfBitmapCache()
    {
        var cached = new List<PdfWorkspacePage>();
        foreach (var p in _pdfPages)
            if (p.IsOriginalPdfPage && p.Bitmap != null)
                cached.Add(p);
        if (cached.Count <= PdfFullBitmapCacheLimit)
            return;

        var protect = new HashSet<PdfWorkspacePage>();
        for (int d = -2; d <= 4; d++)
        {
            int i = _pdfCurrentPageIndex + d;
            if (i >= 0 && i < _pdfPages.Count)
                protect.Add(_pdfPages[i]);
        }
        if (_isPdfSidebarOpen)
        {
            // 侧栏打开时保留当前缩略图源页
            if (_pdfCurrentPageIndex >= 0 && _pdfCurrentPageIndex < _pdfPages.Count)
                protect.Add(_pdfPages[_pdfCurrentPageIndex]);
        }

        foreach (var candidate in cached.OrderBy(p => p.LastAccessTick).ToList())
        {
            if (cached.Count <= PdfFullBitmapCacheLimit)
                break;
            if (protect.Contains(candidate))
                continue;
            candidate.Bitmap = null;
            cached.Remove(candidate);
            if (candidate.Thumbnail == null)
                RequestPdfThumbnail(candidate);
            if (_pdfScrollPageImages.TryGetValue(candidate, out var img))
                img.Source = candidate.Thumbnail;
            if (_pdfSidebarThumbImages.TryGetValue(candidate, out var timg) && timg.Source != null)
                timg.Source = candidate.Thumbnail;
        }
    }

    /// <summary>为当前视野预取本页及前后若干页的显示位图；模板页无需渲染。</summary>
    private void SchedulePdfPrefetchAround(int current)
    {
        if (!_hasPdfLoaded || _pdfPages.Count == 0)
            return;
        current = Math.Clamp(current, 0, _pdfPages.Count - 1);
        int[] offsets = [0, 1, -1, 2, -2, 3, 4];
        bool first = true;
        foreach (int d in offsets)
        {
            int i = current + d;
            if (i < 0 || i >= _pdfPages.Count)
                continue;
            var page = _pdfPages[i];
            if (!page.IsOriginalPdfPage || page.Bitmap != null)
            {
                if (!first || page.Bitmap != null)
                    continue;
            }
            TouchPdfPage(page);
            RequestPdfPageRender(page, priority: first);
            first = false;
        }
    }

    private void RequestPdfThumbnail(PdfWorkspacePage page)
    {
        if (!_hasPdfLoaded || !page.IsOriginalPdfPage || page.Bitmap != null || page.Thumbnail != null)
            return;
        if (!_pdfThumbRequested.Add(page))
            return;
        _pdfThumbQueue.Enqueue(page);
        if (!_pdfThumbPumpRunning)
        {
            _pdfThumbPumpRunning = true;
            _ = RunPdfThumbnailPumpAsync(_pdfDocumentGeneration, _pdfService?.FilePath);
        }
    }

    private async Task RunPdfThumbnailPumpAsync(int generation, string? loadedPath)
    {
        try
        {
            while (_hasPdfLoaded && generation == _pdfDocumentGeneration && _pdfThumbQueue.Count > 0)
            {
                var page = _pdfThumbQueue.Dequeue();
                if (page == null || !page.IsOriginalPdfPage || page.Bitmap != null || page.Thumbnail != null)
                    continue;
                BitmapSource? thumb = null;
                try
                {
                    thumb = await _pdfService!.RenderPageAsync(page.OriginalPageIndex, 180, allowSmallSize: true);
                }
                catch { }
                if (thumb == null || !_hasPdfLoaded || generation != _pdfDocumentGeneration || _pdfService?.FilePath != loadedPath)
                    continue;
                if (!_pdfPages.Contains(page))
                    continue;
                page.Thumbnail = thumb;
                if (_pdfSidebarThumbImages.TryGetValue(page, out var thumbImg) && page.Bitmap == null)
                    thumbImg.Source = thumb;
                if (_pdfScrollPageImages.TryGetValue(page, out var scrollImg) && page.Bitmap == null)
                    scrollImg.Source = thumb;
            }
        }
        catch { }
        finally
        {
            _pdfThumbPumpRunning = false;
            if (_hasPdfLoaded && _pdfThumbQueue.Count > 0)
            {
                _pdfThumbPumpRunning = true;
                _ = RunPdfThumbnailPumpAsync(_pdfDocumentGeneration, _pdfService?.FilePath);
            }
        }
    }

    #endregion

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
        if (!_hasPdfLoaded || _pdfPages.Count == 0)
            return;

        A4ControlBar.Visibility = Visibility.Collapsed;
        UpdateMediaSplitLayout();
        PdfSidebar.Visibility = (_isWhiteboardMode && _isPdfSidebarOpen) ? Visibility.Visible : Visibility.Collapsed;
        UpdatePdfSidebarButtonStyle();
        PdfScrollModeText.Text = _isPdfScrollMode ? "滚动" : "单页";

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
            _pdfCurrentPageIndex = Math.Clamp(_pdfCurrentPageIndex, 0, _pdfPages.Count - 1);
            var currentPage = _pdfPages[_pdfCurrentPageIndex];
            TouchPdfPage(currentPage);
            PdfSinglePageImage.Source = currentPage.Bitmap ?? currentPage.Thumbnail;
            RequestPdfPageRender(currentPage, priority: true);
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
        _pdfScrollPageImages.Clear();
        for (int i = 0; i < _pdfPages.Count; i++)
            AppendPdfScrollPageCard(_pdfPages[i]);
    }

    private Size GetScrollPageCardSize(BitmapSource bmp, double zoom, bool fitByHeight)
        => GetScrollPageCardSize(bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight), zoom, fitByHeight);

    private Size GetScrollPageCardSize(double aspect, double zoom, bool fitByHeight)
    {
        double screenW = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double screenH = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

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

    private Image AppendPdfScrollPageCard(BitmapSource? bmp, double aspect, double zoomOverride = -1, Color? pageBgColor = null, bool fitByHeight = false)
    {
        double effectiveZoom = zoomOverride > 0 ? zoomOverride : _pdfZoom;
        Size cardSize = GetScrollPageCardSize(aspect, effectiveZoom, fitByHeight);

        var img = new Image
        {
            Source = bmp,
            Width = cardSize.Width,
            Height = cardSize.Height,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);

        // 当纸张颜色与周边主题背景色相近时，增强柔和描边保证页面边界清晰分明（避免每页套 DropShadowEffect 导致缩放重绘卡顿）
        Color paperColor = pageBgColor ?? Colors.White;
        Color backdropColor = TryFindResource("MediaBackdropBrush") is SolidColorBrush mb ? mb.Color : Color.FromRgb(241, 245, 249);
        double dr = paperColor.R - backdropColor.R;
        double dg = paperColor.G - backdropColor.G;
        double db = paperColor.B - backdropColor.B;
        double colorDist = Math.Sqrt(dr * dr + dg * dg + db * db);
        bool isSimilarToBg = colorDist < 95.0;

        double backdropLuma = 0.299 * backdropColor.R + 0.587 * backdropColor.G + 0.114 * backdropColor.B;
        Color borderColor = isSimilarToBg
            ? (backdropLuma > 135 ? Color.FromArgb(90, 15, 23, 42) : Color.FromArgb(100, 255, 255, 255))
            : Color.FromArgb(46, 100, 116, 139);

        var paperBrush = new SolidColorBrush(paperColor);
        paperBrush.Freeze();
        var borderBrush = new SolidColorBrush(borderColor);
        borderBrush.Freeze();

        var card = new Border
        {
            Width = cardSize.Width,
            Height = cardSize.Height,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 18),
            CornerRadius = new CornerRadius(6),
            Background = paperBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(isSimilarToBg ? 1.5 : 1.0),
            Child = img
        };
        PdfScrollPagesPanel.Children.Add(card);
        return img;
    }

    private void AppendPdfScrollPageCard(PdfWorkspacePage page, double zoomOverride = -1)
    {
        var img = AppendPdfScrollPageCard(page.Bitmap ?? page.Thumbnail, page.AspectRatio, zoomOverride, page.PaperColor, fitByHeight: false);
        _pdfScrollPageImages[page] = img;
    }

    private void UpdatePdfCurrentPageFromScroll(double offsetY)
    {
        if (_pdfPages.Count == 0 || PdfScrollPagesPanel.Children.Count == 0)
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
        int nextIdx = Math.Clamp(found, 0, _pdfPages.Count - 1);
        if (nextIdx != _pdfCurrentPageIndex)
        {
            _pdfCurrentPageIndex = nextIdx;
            TouchPdfPage(_pdfPages[nextIdx]);
            UpdatePdfIndicator();
        }
    }

    #region Logical Page Numbering (re-mark any page as page 1)

    /// <summary>当前页在重新编号后的逻辑页码（1 基）；位于指定起始页之前的卷首页返回 null（不编页码）。</summary>
    private int? GetPdfLogicalPageNumber(int pageIndex)
    {
        if (pageIndex < _pdfFirstNumberedPageIndex || pageIndex >= _pdfPages.Count)
            return null;
        return pageIndex - _pdfFirstNumberedPageIndex + 1;
    }

    private string GetPdfPageDisplayLabel(int pageIndex)
    {
        int? logical = GetPdfLogicalPageNumber(pageIndex);
        return logical.HasValue ? $"第 {logical.Value} 页" : "未编号";
    }

    private string GetPdfPageToastLabel(int pageIndex)
        => GetPdfLogicalPageNumber(pageIndex) is int n ? $"第 {n} 页" : $"原第 {pageIndex + 1} 张（未编号）";

    private void UpdatePdfNumberingUi()
    {
        int total = _pdfPages.Count;
        int? logical = GetPdfLogicalPageNumber(_pdfCurrentPageIndex);
        int numberedTotal = Math.Max(0, total - _pdfFirstNumberedPageIndex);
        // 起始页之前不显示页码；起始页显示为第 1 页，总数为参与编号的页数
        PdfPageIndicatorText.Text = logical.HasValue ? $"{logical.Value} / {Math.Max(1, numberedTotal)}" : "未编号";
        PdfPageIndicatorText.ToolTip = logical.HasValue
            ? $"逻辑页码 第 {logical.Value} / {numberedTotal} 页（共 {total} 张，其中起始页之前 {_pdfFirstNumberedPageIndex} 张不编页码）"
            : $"本页位于重新标记的第一页之前，不编页码（共 {total} 张）";
        PdfSidebarCurrentPageTitle.Text = logical.HasValue ? $"第 {logical.Value} 页标签" : "未编号页标签";

        if (BtnPdfSetFirstPage != null)
        {
            bool alreadyFirst = _pdfCurrentPageIndex == _pdfFirstNumberedPageIndex;
            BtnPdfSetFirstPage.Content = alreadyFirst ? "✓ 本页已是第一页" : "将本页设为第一页";
            BtnPdfSetFirstPage.IsEnabled = total > 0 && !alreadyFirst;
        }
    }

    private void SetPdfFirstNumberedPage(int pageIndex)
    {
        if (!_hasPdfLoaded || pageIndex < 0 || pageIndex >= _pdfPages.Count)
            return;
        if (_pdfFirstNumberedPageIndex == pageIndex)
        {
            ShowToast("本页已经是第一页");
            return;
        }

        _pdfFirstNumberedPageIndex = pageIndex;
        UpdatePdfIndicator();
        SyncPdfAutoStarsFromInk(silent: true);
        if (pageIndex == 0)
            ShowToast("已将第 1 张设为第一页，全部页面从 1 开始连续编号");
        else
            ShowToast($"已将原第 {pageIndex + 1} 张重新标为第一页，其前 {pageIndex} 页不编页码");
    }

    private void BtnPdfSetFirstPage_Click(object sender, RoutedEventArgs e)
    {
        SetPdfFirstNumberedPage(_pdfCurrentPageIndex);
    }

    #endregion

    private void UpdatePdfIndicator()
    {
        int total = _pdfPages.Count;
        UpdatePdfNumberingUi();

        int starCount = _pdfManualStarredPages.Union(_pdfAutoStarredPages).Count();
        string summary = total + " 页";
        if (_pdfFirstNumberedPageIndex > 0)
            summary += $" · 前{_pdfFirstNumberedPageIndex}张无页码";
        if (starCount > 0)
            summary += $" · {starCount}★";
        PdfSidebarSummaryText.Text = summary;
        PdfSidebarBtnText.Text = starCount > 0 ? $"目录 · {starCount}" : "目录";
        UpdatePdfSidebarButtonStyle();
        if (_isPdfSidebarOpen)
            RefreshPdfSidebar();
        SchedulePdfPrefetchAround(_pdfCurrentPageIndex);
        SchedulePdfMemorySave();
    }

    private void UpdatePdfSidebarButtonStyle()
    {
        if (BtnPdfSidebar == null) return;
        BtnPdfSidebar.Background = _isPdfSidebarOpen
            ? (TryFindResource("IcaActiveBgBrush") as Brush ?? Brushes.Transparent)
            : Brushes.Transparent;
        BtnPdfSidebar.Foreground = _isPdfSidebarOpen
            ? (TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue)
            : (TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black);
    }

    private void BtnPdfSidebar_Click(object sender, RoutedEventArgs e)
    {
        _isPdfSidebarOpen = !_isPdfSidebarOpen;
        bool shouldShow = _hasPdfLoaded && _isWhiteboardMode && _isPdfSidebarOpen;
        if (shouldShow)
        {
            CameraPhotoSidebar.Visibility = Visibility.Collapsed;
            _isCameraSidebarOpen = false;
            SyncPdfAutoStarsFromInk(silent: true);
            RefreshPdfSidebar();
            AnimateSlideInLeft(PdfSidebar, PdfSidebarSlide);
        }
        else
        {
            AnimateSlideOutLeft(PdfSidebar, PdfSidebarSlide);
        }
        UpdatePdfSidebarButtonStyle();
    }

    private void BtnClosePdfSidebar_Click(object sender, RoutedEventArgs e)
    {
        _isPdfSidebarOpen = false;
        AnimateSlideOutLeft(PdfSidebar, PdfSidebarSlide);
        UpdatePdfSidebarButtonStyle();
    }

    private void PdfSidebarFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s && int.TryParse(s, out int mode))
        {
            _pdfSidebarFilter = mode;
            var activeBg = TryFindResource("CardBgBrush") as Brush ?? Brushes.White;
            var primaryFg = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
            var mutedFg = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;

            Button[] tabs = [BtnPdfFilterAll, BtnPdfFilterStar, BtnPdfFilterTagged];
            for (int i = 0; i < tabs.Length; i++)
            {
                bool active = i == mode;
                tabs[i].Background = active ? activeBg : Brushes.Transparent;
                tabs[i].Foreground = active ? primaryFg : mutedFg;
                tabs[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
            RefreshPdfSidebar();
        }
    }

    private void PdfCustomTagBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            BtnPdfAddCustomTag_Click(sender, e);
            e.Handled = true;
        }
    }

    private void PdfQuickTag_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPdfLoaded || sender is not Button btn || btn.Tag is not string tag)
            return;
        TogglePdfPageTag(_pdfCurrentPageIndex, tag);
    }

    private void BtnPdfAddCustomTag_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPdfLoaded) return;
        string tag = PdfCustomTagBox.Text.Trim();
        if (string.IsNullOrEmpty(tag)) return;
        PdfCustomTagBox.Text = string.Empty;
        TogglePdfPageTag(_pdfCurrentPageIndex, tag, forceAdd: true);
    }

    private void TogglePdfPageTag(int pageIdx, string tag, bool forceAdd = false)
    {
        if (!_pdfPageTags.TryGetValue(pageIdx, out var list))
        {
            list = new List<string>();
            _pdfPageTags[pageIdx] = list;
        }

        if (list.Contains(tag))
        {
            if (!forceAdd)
            {
                list.Remove(tag);
                ShowToast($"已从{GetPdfPageToastLabel(pageIdx)}移除标签「{tag}」");
            }
        }
        else
        {
            list.Add(tag);
            ShowToast($"已为{GetPdfPageToastLabel(pageIdx)}添加标签「{tag}」");
        }

        if (list.Count == 0)
            _pdfPageTags.Remove(pageIdx);

        RefreshPdfSidebar();
        SchedulePdfMemorySave();
    }

    private void JumpToPdfPage(int pageIdx)
    {
        if (!_hasPdfLoaded || _pdfPages.Count == 0)
            return;

        _pdfCurrentPageIndex = Math.Clamp(pageIdx, 0, _pdfPages.Count - 1);
        TouchPdfPage(_pdfPages[_pdfCurrentPageIndex]);
        if (_isPdfScrollMode)
            JumpPdfScrollToPage(_pdfCurrentPageIndex);
        else
            ApplyPdfViewMode();
    }

    private int GetPdfScrollPageIndexAtLogicalY(double logicalY)
    {
        if (_pdfPages.Count == 0) return 0;
        double accum = 0;
        for (int i = 0; i < PdfScrollPagesPanel.Children.Count; i++)
        {
            if (PdfScrollPagesPanel.Children[i] is FrameworkElement fe)
            {
                double h = fe.ActualHeight > 10 ? fe.ActualHeight : (fe.Height > 10 ? fe.Height : 900);
                double endY = accum + h + 18;
                if (logicalY <= endY)
                    return Math.Clamp(i, 0, _pdfPages.Count - 1);
                accum = endY;
            }
        }
        return Math.Max(0, _pdfPages.Count - 1);
    }

    private void SyncPdfAutoStarsFromInk(bool silent = false)
    {
        if (!_hasPdfLoaded) return;

        var newlyDetected = new HashSet<int>();
        if (_isPdfScrollMode)
        {
            foreach (var stroke in _pdfScrollInkPage.Strokes)
            {
                bool isStar = stroke.CachedIsAutoStar ??= SeewoStrokeAlgorithm.IsFivePointedStarStroke(stroke);
                if (isStar && !stroke.Bounds.IsEmpty)
                {
                    double cy = stroke.Bounds.Top + stroke.Bounds.Height * 0.5;
                    newlyDetected.Add(GetPdfScrollPageIndexAtLogicalY(cy));
                }
            }
        }
        else
        {
            foreach (var kv in _pdfSingleInkPages)
            {
                foreach (var stroke in kv.Value.Strokes)
                {
                    bool isStar = stroke.CachedIsAutoStar ??= SeewoStrokeAlgorithm.IsFivePointedStarStroke(stroke);
                    if (isStar)
                    {
                        newlyDetected.Add(kv.Key);
                        break;
                    }
                }
            }
        }

        if (!newlyDetected.SetEquals(_pdfAutoStarredPages))
        {
            var addedPages = newlyDetected.Except(_pdfAutoStarredPages).OrderBy(x => x).ToList();
            _pdfAutoStarredPages.Clear();
            foreach (int p in newlyDetected)
                _pdfAutoStarredPages.Add(p);

            if (!silent && addedPages.Count > 0)
            {
                ShowToast($"{GetPdfPageToastLabel(addedPages[^1])}已检测到 ★ 五角星，已在 PDF 侧边栏标星（点击可跳回）");
            }
            UpdatePdfIndicator();
        }
    }

    private static Color GetPdfTagDotColor(string tag) => tag switch
    {
        "重点" => Color.FromRgb(239, 68, 68),
        "易错" => Color.FromRgb(245, 158, 11),
        "例题" => Color.FromRgb(59, 130, 246),
        "作业" => Color.FromRgb(16, 185, 129),
        _ => Color.FromRgb(139, 92, 246)
    };

    private void RefreshPdfSidebar()
    {
        if (!_hasPdfLoaded || PdfSidebarPagesPanel == null)
            return;

        PdfSidebarPagesPanel.Children.Clear();
        _pdfSidebarThumbImages.Clear();
        var accentBrush = TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
        var activeBg = TryFindResource("IcaActiveBgBrush") as Brush ?? Brushes.AliceBlue;
        var cardBorder = TryFindResource("CardBorderBrush") as Brush ?? Brushes.LightGray;
        var pillBg = TryFindResource("PillBgBrush") as Brush ?? Brushes.WhiteSmoke;
        var textPrimary = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        var textMuted = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;
        var goldBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        goldBrush.Freeze();

        int shown = 0;
        for (int i = 0; i < _pdfPages.Count; i++)
        {
            int pageIdx = i;
            var page = _pdfPages[i];
            int? logicalNumber = GetPdfLogicalPageNumber(pageIdx);
            bool isAutoStar = _pdfAutoStarredPages.Contains(pageIdx);
            bool isManualStar = _pdfManualStarredPages.Contains(pageIdx);
            bool isStarred = isAutoStar || isManualStar;
            _pdfPageTags.TryGetValue(pageIdx, out var tags);
            bool hasTags = tags is { Count: > 0 };

            if (_pdfSidebarFilter == 1 && !isStarred) continue;
            if (_pdfSidebarFilter == 2 && !hasTags) continue;

            shown++;
            bool isCurrent = pageIdx == _pdfCurrentPageIndex;

            var card = new Border
            {
                Background = isCurrent ? activeBg : Brushes.Transparent,
                BorderBrush = isCurrent ? accentBrush : Brushes.Transparent,
                BorderThickness = new Thickness(isCurrent ? 1.2 : 1.0),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = Cursors.Hand
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 精致纸张缩略图
            BitmapSource? thumbSource = page.Bitmap ?? page.Thumbnail;
            var thumbImage = new Image
            {
                Source = thumbSource,
                Stretch = Stretch.UniformToFill
            };
            if (thumbSource == null)
                RequestPdfThumbnail(page);
            var thumbBorder = new Border
            {
                Width = 48,
                Height = 64,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(page.PaperColor),
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(0.8),
                ClipToBounds = true,
                Child = thumbImage,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 6,
                    ShadowDepth = 1,
                    Opacity = 0.12
                }
            };
            _pdfSidebarThumbImages[page] = thumbImage;
            Grid.SetColumn(thumbBorder, 0);
            row.Children.Add(thumbBorder);

            var info = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(info, 1);

            var topBar = new DockPanel();
            var starBtn = new Button
            {
                Content = isStarred ? "★" : "☆",
                Foreground = isStarred ? goldBrush : textMuted,
                Opacity = isStarred ? 1.0 : 0.45,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontSize = 15,
                Padding = new Thickness(4, 0, 2, 0),
                Cursor = Cursors.Hand,
                ToolTip = isAutoStar ? "已识别页面五角星（点击可手动星标）" : "星标此页"
            };
            DockPanel.SetDock(starBtn, Dock.Right);
            starBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                if (_pdfManualStarredPages.Contains(pageIdx))
                    _pdfManualStarredPages.Remove(pageIdx);
                else
                    _pdfManualStarredPages.Add(pageIdx);
                UpdatePdfIndicator();
            };
            topBar.Children.Add(starBtn);

            topBar.Children.Add(new TextBlock
            {
                Text = logicalNumber.HasValue ? $"第 {logicalNumber.Value} 页" : "未编号",
                Foreground = isCurrent ? accentBrush : textPrimary,
                FontSize = 13,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = logicalNumber.HasValue ? 1.0 : 0.72
            });
            info.Children.Add(topBar);

            // 仅在存在标签时渲染色点胶囊（零废话占位文字）
            if (hasTags && tags != null)
            {
                var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var t in tags.ToList())
                {
                    string tagCopy = t;
                    var dotBrush = new SolidColorBrush(GetPdfTagDotColor(tagCopy));
                    dotBrush.Freeze();

                    var chip = new Border
                    {
                        Background = pillBg,
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(6, 2.5, 6, 2.5),
                        Margin = new Thickness(0, 0, 4, 4),
                        Cursor = Cursors.Hand,
                        ToolTip = "点击移除标签"
                    };
                    var chipRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    chipRow.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = dotBrush, Margin = new Thickness(0, 0, 4, 0) });
                    chipRow.Children.Add(new TextBlock { Text = tagCopy, Foreground = textPrimary, FontSize = 10.5 });
                    chip.Child = chipRow;
                    chip.MouseLeftButtonDown += (_, ev) =>
                    {
                        ev.Handled = true;
                        TogglePdfPageTag(pageIdx, tagCopy);
                    };
                    wrap.Children.Add(chip);
                }
                info.Children.Add(wrap);
            }

            row.Children.Add(info);
            card.Child = row;
            card.MouseLeftButtonDown += (_, ev) =>
            {
                JumpToPdfPage(pageIdx);
                ev.Handled = true;
            };
            var pageMenu = new ContextMenu();
            var setFirstItem = new MenuItem
            {
                Header = pageIdx == _pdfFirstNumberedPageIndex ? "✓ 本页已是第一页" : "将本页设为第一页",
                IsEnabled = pageIdx != _pdfFirstNumberedPageIndex
            };
            setFirstItem.Click += (_, _) => SetPdfFirstNumberedPage(pageIdx);
            pageMenu.Items.Add(setFirstItem);
            card.ContextMenu = pageMenu;
            PdfSidebarPagesPanel.Children.Add(card);
        }

        if (shown == 0)
        {
            PdfSidebarPagesPanel.Children.Add(new TextBlock
            {
                Text = _pdfSidebarFilter == 1 ? "暂无星标页面" : "暂无标签页面",
                Foreground = textMuted,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 32, 0, 0)
            });
        }
    }

    private void BtnPdfPrev_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPdfLoaded || _pdfCurrentPageIndex <= 0) return;
        _pdfCurrentPageIndex--;
        TouchPdfPage(_pdfPages[_pdfCurrentPageIndex]);
        if (_isPdfScrollMode)
            JumpPdfScrollToPage(_pdfCurrentPageIndex);
        else
            ApplyPdfViewMode();
    }

    private void BtnPdfNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPdfLoaded || _pdfCurrentPageIndex >= _pdfPages.Count - 1) return;
        _pdfCurrentPageIndex++;
        TouchPdfPage(_pdfPages[_pdfCurrentPageIndex]);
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
        _isPdfScrollMode = !_isPdfScrollMode;
        _settings.PdfDefaultScrollMode = _isPdfScrollMode;
        SettingsPersistence.Save(_settings);
        ApplyPdfViewMode();
        ShowToast(_isPdfScrollMode ? "已切换为 PDF 连续滚动模式" : "已切换为 PDF 单页翻页模式");
    }

    private void BtnPdfZoomIn_Click(object sender, RoutedEventArgs e)
    {
        double maxZ = Math.Clamp(_settings.MaxZoomLimit * 0.8, 2.8, 5.6);
        InkCanvas.AnimateZoomTo(Math.Min(maxZ, Math.Round(InkCanvas.ZoomFactor + 0.15, 2)));
    }

    private void BtnPdfZoomOut_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.AnimateZoomTo(Math.Max(0.45, Math.Round(InkCanvas.ZoomFactor - 0.15, 2)));
    }

    private void BtnPdfZoomReset_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.AnimateViewportReset();
    }

    private void BtnPdfAddPage_Click(object sender, RoutedEventArgs e)
    {
        bool show = AddPageTemplatePopover.Visibility != Visibility.Visible;
        CloseAllPopovers(immediate: show);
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
        // 关闭前立即落盘该 PDF 的记忆（星标、第一页、全部笔迹），下次打开同文件自动恢复。
        try { SavePdfMemoryNow(); } catch { }
        _isPdfMemoryReady = false;
        _pdfMemorySaveTimer?.Stop();
        _isPdfMemoryDirty = false;

        var pdfInkToSave = new List<WhiteboardPage>();
        if (_pdfScrollInkPage.Strokes.Count > 0) pdfInkToSave.Add(_pdfScrollInkPage);
        foreach (var kv in _pdfSingleInkPages.OrderBy(k => k.Key))
            if (kv.Value.Strokes.Count > 0) pdfInkToSave.Add(kv.Value);
        string? savedPdfInk = InkArchiveService.ArchiveSnapshot("pdf", pdfInkToSave);

        _hasPdfLoaded = false;
        _pdfExportSourcePath = string.Empty;
        _pdfDocumentGeneration++;
        InkCanvas.IsScrollDocumentActive = _isA4ScrollMode;
        _pdfService?.Close();
        _pdfRenderQueue.Clear();
        _pdfRenderQueued.Clear();
        _pdfThumbQueue.Clear();
        _pdfThumbRequested.Clear();
        _pdfPages.Clear();
        _pdfScrollPageImages.Clear();
        _pdfSidebarThumbImages.Clear();
        _pdfFirstNumberedPageIndex = 0;
        _pdfSingleInkPages.Clear();
        PdfScrollPagesPanel.Children.Clear();
        PdfSinglePageImage.Source = null;
        PdfSinglePageImage.Visibility = Visibility.Collapsed;
        PdfScrollContainer.Visibility = Visibility.Collapsed;
        PdfControlBar.Visibility = Visibility.Collapsed;
        PdfSidebar.Visibility = Visibility.Collapsed;
        _isPdfSidebarOpen = false;
        UpdatePdfSidebarButtonStyle();
        UpdateMediaSplitLayout();
        _pdfManualStarredPages.Clear();
        _pdfAutoStarredPages.Clear();
        _pdfPageTags.Clear();
        if (!_hasCameraActive && !_hasPhoneCastActive)
            MediaBackdropBorder.Visibility = Visibility.Collapsed;
        if (savedPdfInk != null)
            ShowToast("已记住本 PDF 的星标、页码起点与批注笔迹，下次打开自动恢复并可继续编辑");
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
            PageControlsPanel.Visibility = Visibility.Collapsed;
            UpdateMediaSplitLayout();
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
            bool camOrCast = _hasCameraActive || (_hasPhoneCastActive && _phoneCastFirstFrameReceived);
        PageControlsPanel.Visibility = _isWhiteboardMode && !_hasPdfLoaded && !camOrCast ? Visibility.Visible : Visibility.Collapsed;
            UpdateMediaSplitLayout();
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
        double z = Math.Clamp(_a4ScrollInkPage.ZoomFactor, 0.40, SeewoInkCanvas.MaxZoomFactor);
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
                CloseAllPopovers(immediate: true);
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
        double maxZ = Math.Clamp(_settings.MaxZoomLimit * 0.8, 2.8, 5.6);
        InkCanvas.AnimateZoomTo(Math.Min(maxZ, Math.Round(InkCanvas.ZoomFactor + 0.15, 2)));
    }

    private void BtnA4ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        InkCanvas.AnimateZoomTo(Math.Max(0.40, Math.Round(InkCanvas.ZoomFactor - 0.12, 2)));
    }

    private void BtnA4ZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _a4Zoom = 1.0;
        InkCanvas.AnimateViewportReset();
    }

    private void BtnExitA4Mode_Click(object sender, RoutedEventArgs e)
    {
        string? savedA4 = InkArchiveService.ArchiveSnapshot("a4", new[] { _a4ScrollInkPage });
        _isA4ScrollMode = false;
        _isPromptingFirstA4Page = false;
        RefreshCurrentBoardPageVisual();
        UpdateToolbarState();
        ShowToast(savedA4 != null ? "已退出 A4 模式并自动保存笔迹" : "已退出 A4 分页模式");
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
        CloseAllPopovers(immediate: show);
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
            int insertIdx = Math.Clamp(_pdfCurrentPageIndex + 1, 0, _pdfPages.Count);
            var insertedPage = new PdfWorkspacePage
            {
                OriginalPageIndex = -1,
                Template = template,
                PaperColor = _pendingPaperBgColor,
                AspectRatio = newBmp.PixelWidth / (double)Math.Max(1, newBmp.PixelHeight),
                Bitmap = newBmp,
                Thumbnail = newBmp,
                LastAccessTick = Environment.TickCount64
            };
            _pdfPages.Insert(insertIdx, insertedPage);
            _pdfRenderQueued.Clear();
            _pdfRenderQueue.Clear();

            // 同步后移单页模式下后续页的独立笔迹字典索引
            var shifted = new Dictionary<int, WhiteboardPage>();
            foreach (var kv in _pdfSingleInkPages)
                shifted[kv.Key >= insertIdx ? kv.Key + 1 : kv.Key] = kv.Value;
            _pdfSingleInkPages.Clear();
            foreach (var kv in shifted)
                _pdfSingleInkPages[kv.Key] = kv.Value;

            // 若新页插入在已标记的起始页之前（含紧邻之前），它属于卷首不编号，原有起始页后移一位继续保持“第一页”身份。
            if (_pdfFirstNumberedPageIndex > 0 && insertIdx <= _pdfFirstNumberedPageIndex)
                _pdfFirstNumberedPageIndex++;

            _pdfCurrentPageIndex = insertIdx;
            ApplyPdfViewMode();
            if (_isPdfScrollMode)
                JumpPdfScrollToPage(insertIdx);
            UpdatePdfIndicator();
            int? insertedLogical = GetPdfLogicalPageNumber(insertIdx);
            ShowToast(insertedLogical.HasValue
                ? $"已插入新模板页（第 {insertedLogical.Value} 页）"
                : "已在卷首不编号区域插入新模板页");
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
            _a4SheetTemplates.Add(template);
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

    private void BtnDeletePage_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_boardPages.Count <= 1)
        {
            ShowToast("至少需保留 1 页白板");
            return;
        }

        var current = _boardPages[_currentBoardPageIndex];
        if (current.Strokes.Count > 0)
        {
            var res = ThemedMessageBox.Show(
                this,
                $"确定删除第 {_currentBoardPageIndex + 1} 页白板吗？（包含 {current.Strokes.Count} 条笔迹，删除后不可恢复）",
                "删除白板页",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
                return;
        }

        _boardPages.RemoveAt(_currentBoardPageIndex);
        _currentBoardPageIndex = Math.Clamp(_currentBoardPageIndex, 0, _boardPages.Count - 1);
        InkCanvas.SetPage(_boardPages[_currentBoardPageIndex]);
        RefreshCurrentBoardPageVisual();
        UpdateToolbarState();
        ShowToast($"已删除白板页，当前第 {_currentBoardPageIndex + 1} / {_boardPages.Count} 页");
    }

    private static bool IsLandscapeTemplate(PaperTemplate template)
        => template is PaperTemplate.A4Landscape or PaperTemplate.A4RuledLandscape or PaperTemplate.A4GridLandscape;

    private static (double WidthPt, double HeightPt) GetVectorPaperSize(PaperTemplate template, double aspectRatio)
    {
        if (template != PaperTemplate.FreeCanvas)
            return IsLandscapeTemplate(template) ? (841.89, 595.28) : (595.28, 841.89);
        double w = 841.89;
        double h = aspectRatio > 0.05 ? w / aspectRatio : w * 9.0 / 16.0;
        return (w, h);
    }

    private static Color GetPageNumberColorForBackground(Color bg)
    {
        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        return luma < 135.0 ? PdfExportService.PageNumberLight : PdfExportService.PageNumberDark;
    }

    /// <summary>
    /// 构建矢量导出页描述：不读取/不依赖显示位图缓存，因此数百页 PDF 也能逐页完整矢量导出。
    /// 原 PDF 页直接导入原页矢量内容；新模板页以矢量绘制；所有笔迹始终是矢量路径。
    /// </summary>
    private List<PdfExportService.VectorExportPage> BuildCurrentExportPdfSpecs(out string defaultTitle)
    {
        defaultTitle = _hasPdfLoaded && _pdfService != null && !string.IsNullOrEmpty(_pdfService.FileName)
            ? System.IO.Path.GetFileNameWithoutExtension(_pdfService.FileName)
            : "课堂板书笔记";

        double cw = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        double ch = ActualHeight > 0 ? ActualHeight : SystemParameters.PrimaryScreenHeight;
        Color boardBg = SolidBgBorder.Background is SolidColorBrush sb ? sb.Color : Color.FromRgb(29, 60, 52);
        var specs = new List<PdfExportService.VectorExportPage>();

        if (_hasPdfLoaded && _pdfPages.Count > 0)
        {
            double accumY = 20.0;
            for (int i = 0; i < _pdfPages.Count; i++)
            {
                var model = _pdfPages[i];
                double aspect = model.AspectRatio > 0.03 ? model.AspectRatio : 210.0 / 297.0;
                IReadOnlyList<InkStrokeData> strokes;
                Rect mapRect;

                if (_isPdfScrollMode)
                {
                    // 笔迹 RawPoints 始终保存在“未缩放逻辑画布”坐标系中（InkCanvas 输入时已按 (screen-pan)/zoom 反算），
                    // 页面卡片布局也是缩放前的逻辑尺寸；_pdfZoom 只作用于屏幕 RenderTransform，绝不能乘进导出映射，
                    // 否则放大书写后的笔迹会被缩成极小点甚至落到页面外，看起来就像“导出的 PDF 没有笔记”。
                    double cardW = Math.Clamp(cw * 0.78, 560, 1280);
                    double cardH = cardW / aspect;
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
                    // 同上：单页笔迹坐标为未缩放逻辑坐标，映射矩形固定按 100% 页面布局计算。
                    double dispH = Math.Min(availH, availW / aspect);
                    double dispW = dispH * aspect;
                    mapRect = new Rect((availW - dispW) * 0.5, 12 + (availH - dispH) * 0.5, dispW, dispH);
                    strokes = _pdfSingleInkPages.TryGetValue(i, out var sp) ? sp.Strokes : Array.Empty<InkStrokeData>();
                }

                int? printedNumber = GetPdfLogicalPageNumber(i);
                if (model.IsOriginalPdfPage)
                {
                    specs.Add(new PdfExportService.VectorExportPage
                    {
                        SourcePdfPath = string.IsNullOrWhiteSpace(_pdfExportSourcePath) ? _pdfService!.FilePath : _pdfExportSourcePath,
                        SourcePageIndex = model.OriginalPageIndex,
                        MapRect = mapRect,
                        Strokes = strokes,
                        PrintedPageNumber = printedNumber,
                        PageNumberColor = PdfExportService.PageNumberDark
                    });
                }
                else
                {
                    var (ptW, ptH) = GetVectorPaperSize(model.Template, aspect);
                    Color paperBg = model.PaperColor;
                    specs.Add(new PdfExportService.VectorExportPage
                    {
                        Template = model.Template,
                        BackgroundColor = paperBg,
                        PdfWidthPt = ptW,
                        PdfHeightPt = ptH,
                        MapRect = mapRect,
                        Strokes = strokes,
                        PrintedPageNumber = printedNumber,
                        PageNumberColor = GetPageNumberColorForBackground(paperBg)
                    });
                }
            }
        }
        else if (_isA4ScrollMode && _a4SheetBitmaps.Count > 0)
        {
            double accumY = 20.0;
            for (int i = 0; i < _a4SheetBitmaps.Count; i++)
            {
                var bmp = _a4SheetBitmaps[i];
                double aspect = bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight);
                PaperTemplate template = i < _a4SheetTemplates.Count ? _a4SheetTemplates[i] : PaperTemplate.A4Portrait;
                Color paperBg = i < _a4SheetColors.Count ? _a4SheetColors[i] : Colors.White;
                var (ptW, ptH) = GetVectorPaperSize(template, aspect);
                Size sz = GetScrollPageCardSize(aspect, 1.0, fitByHeight: true);
                double cardX = (cw - sz.Width) * 0.5;
                var mapRect = new Rect(cardX, accumY, sz.Width, sz.Height);
                accumY += sz.Height + 18.0;
                specs.Add(new PdfExportService.VectorExportPage
                {
                    Template = template,
                    BackgroundColor = paperBg,
                    PdfWidthPt = ptW,
                    PdfHeightPt = ptH,
                    MapRect = mapRect,
                    Strokes = _a4ScrollInkPage.Strokes
                });
            }
        }
        else
        {
            foreach (var page in _boardPages)
            {
                bool isA4 = page.Template != PaperTemplate.FreeCanvas;
                if (page.BackgroundPageImage != null)
                {
                    // 背景本身就是位图（如历史导入底图）：底图作为图像对象，笔迹仍为矢量叠加。
                    var bgBmp = page.BackgroundPageImage;
                    double aspect = bgBmp.PixelWidth / (double)Math.Max(1, bgBmp.PixelHeight);
                    var (ptW, ptH) = GetVectorPaperSize(page.Template, aspect);
                    double availW = cw;
                    double availH = Math.Max(100, ch - 104);
                    double dispH = Math.Min(availH, availW / aspect);
                    double dispW = dispH * aspect;
                    var mapRect = new Rect((availW - dispW) * 0.5, 12 + (availH - dispH) * 0.5, dispW, dispH);
                    specs.Add(new PdfExportService.VectorExportPage
                    {
                        RasterBackground = bgBmp,
                        Template = page.Template,
                        BackgroundColor = Colors.White,
                        PdfWidthPt = ptW,
                        PdfHeightPt = ptH,
                        MapRect = mapRect,
                        Strokes = page.Strokes
                    });
                }
                else if (isA4)
                {
                    double aspect = IsLandscapeTemplate(page.Template) ? 2970.0 / 2100.0 : 2100.0 / 2970.0;
                    var (ptW, ptH) = GetVectorPaperSize(page.Template, aspect);
                    double availW = cw;
                    double availH = Math.Max(100, ch - 104);
                    double dispH = Math.Min(availH, availW / aspect);
                    double dispW = dispH * aspect;
                    var mapRect = new Rect((availW - dispW) * 0.5, 12 + (availH - dispH) * 0.5, dispW, dispH);
                    specs.Add(new PdfExportService.VectorExportPage
                    {
                        Template = page.Template,
                        BackgroundColor = Colors.White,
                        PdfWidthPt = ptW,
                        PdfHeightPt = ptH,
                        MapRect = mapRect,
                        Strokes = page.Strokes
                    });
                }
                else
                {
                    double ptW = 841.89;
                    double ptH = 841.89 * (ch / Math.Max(1.0, cw));
                    specs.Add(new PdfExportService.VectorExportPage
                    {
                        Template = PaperTemplate.FreeCanvas,
                        BackgroundColor = boardBg,
                        PdfWidthPt = ptW,
                        PdfHeightPt = ptH,
                        MapRect = new Rect(0, 0, cw, ch),
                        Strokes = page.Strokes
                    });
                }
            }
        }

        return specs;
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
            var specs = BuildCurrentExportPdfSpecs(out string title);
            var editableSnapshot = _hasPdfLoaded && _isPdfMemoryReady ? BuildCurrentPdfMemorySnapshot() : null;
            if (editableSnapshot != null)
            {
                editableSnapshot.SourcePath = dlg.FileName;
                var project = new PdfEditableProject { Title = title, Memory = editableSnapshot };
                PdfExportService.ExportEditableProjectToFile(dlg.FileName, specs, title, project);
                ShowToast($"已导出可编辑矢量 PDF：{System.IO.Path.GetFileName(dlg.FileName)}（{specs.Count} 页，再次打开原批注仍可编辑）");
            }
            else
            {
                PdfExportService.ExportToPdfFile(dlg.FileName, specs, title);
                ShowToast($"已导出矢量 PDF：{System.IO.Path.GetFileName(dlg.FileName)}（共 {specs.Count} 页）");
            }
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"导出 PDF 失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnOpenBoardShare_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (_isPreparingBoardShare)
            return;

        _isPreparingBoardShare = true;
        BoardShareServer? server = null;
        try
        {
            var specs = BuildCurrentExportPdfSpecs(out string title);
            if (specs.Count == 0)
            {
                ShowToast("当前没有可分享的板书页面");
                return;
            }

            ShowToast($"正在生成 {specs.Count} 页板书分享包...");
            // 分享包中的 PDF 与本地导出完全一致（原页矢量 + 笔迹矢量）；网页 PNG 预览由 Windows 原生引擎从该矢量 PDF 渲染。
            byte[] pdfBytes = PdfExportService.ExportToPdfBytes(specs, title);
            var pngPages = await PdfDocumentService.RenderPdfBytesToPngAsync(pdfBytes);

            _boardShareWindow?.Close();
            server = new BoardShareServer(pngPages, pdfBytes, title);
            server.Start(_settings.ChmlFrp.BoardShareLocalPort);

            _boardShareWindow = new BoardShareWindow(server, _settings) { Owner = this };
            _boardShareWindow.Closed += (_, _) => _boardShareWindow = null;
            _boardShareWindow.Show();
            server = null; // BoardShareWindow owns disposal now
        }
        catch (Exception ex)
        {
            server?.Dispose();
            ThemedMessageBox.Show(this, $"生成扫码带走分享包失败：{ex.Message}", "扫码带走", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isPreparingBoardShare = false;
        }
    }

    #endregion
}

/// <summary>
/// PDF 批注工作区中的一个逻辑页：要么指向原 PDF 的某页（矢量导出时直接导入原页），
/// 要么是当前文档内插入的 A4/横线/网格模板页。Bitmap/Thumbnail 仅是可随时重建的屏幕缓存。
/// </summary>
internal sealed class PdfWorkspacePage
{
    public int OriginalPageIndex { get; init; } = -1;
    public PaperTemplate Template { get; init; } = PaperTemplate.FreeCanvas;
    public Color PaperColor { get; init; } = Colors.White;
    public double AspectRatio { get; init; } = 210.0 / 297.0;
    public BitmapSource? Bitmap { get; set; }
    public BitmapSource? Thumbnail { get; set; }
    public long LastAccessTick { get; set; }

    public bool IsOriginalPdfPage => OriginalPageIndex >= 0;
}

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
}

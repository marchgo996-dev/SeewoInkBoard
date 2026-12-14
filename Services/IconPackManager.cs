using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using FluentIcons.Common;
using FluentIcons.Wpf;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 真实多套图标包引擎与 UI 尺寸管理器：
/// 切换图标包时会真正替换底层矢量图标形状（Fluent 线性 / Fluent 实心 / Lucide 圆润 / Phosphor 双层 / Material 硬朗几何），
/// 而非仅修改颜色；颜色始终保持与当前主题及选中态一致。
/// </summary>
public static class IconPackManager
{
    public static readonly DependencyProperty LogicalSymbolProperty =
        DependencyProperty.RegisterAttached("LogicalSymbol", typeof(Symbol?), typeof(IconPackManager), new PropertyMetadata(null));

    private static readonly DependencyProperty DangerIconProperty =
        DependencyProperty.RegisterAttached("DangerIcon", typeof(bool), typeof(IconPackManager), new PropertyMetadata(false));

    private sealed record VectorIconDef(string StrokeOrFill, string? DuotoneFill = null, string? MaterialFill = null);

    public static void ApplyDockMetricsAndIcons(
        AppSettings settings,
        IEnumerable<Panel> dockPanels,
        IEnumerable<FrameworkElement> auxiliaryContainers,
        TextBlock? pageIndicatorText = null,
        TextBlock? pptIndicatorText = null)
    {
        bool showLabels = settings.ShowDockButtonLabels;
        Visibility labelVis = showLabels ? Visibility.Visible : Visibility.Collapsed;
        double iconSize = Math.Clamp(settings.UiIconSize, 13.0, 28.0);
        double fontSize = Math.Clamp(settings.UiFontSize, 9.0, 18.0);
        double dockLabelSize = Math.Clamp(fontSize * 0.84, 8.5, 16.5);

        double labelHeight = showLabels ? Math.Ceiling(dockLabelSize * 1.45) + 4.0 : 0.0;
        double btnH = Math.Max(showLabels ? 48.0 : 42.0, iconSize + labelHeight + 12.0);
        double btnMinW = Math.Max(showLabels ? 48.0 : 42.0, Math.Max(iconSize + 18.0, showLabels ? dockLabelSize * 2.4 + 10.0 : 0.0));

        foreach (var panel in dockPanels)
        {
            foreach (var child in panel.Children)
            {
                ApplyButtonRecursive(child, iconSize, dockLabelSize, labelVis, btnMinW, btnH, settings.IconPack);
            }
        }

        if (pageIndicatorText != null)
            pageIndicatorText.FontSize = Math.Clamp(fontSize, 9.5, 18.0);
        if (pptIndicatorText != null)
            pptIndicatorText.FontSize = Math.Clamp(fontSize * 0.92, 9.0, 17.0);

        double auxIconSize = Math.Clamp(iconSize * 0.86, 12.0, 25.0);
        double auxFontSize = Math.Clamp(fontSize * 0.96, 9.5, 17.5);
        foreach (var container in auxiliaryContainers)
        {
            ApplyAuxContainer(container, auxIconSize, auxFontSize, settings.IconPack);
        }
    }

    public static void ApplyIconPackOnly(DependencyObject root, IconPackStyle pack, double? overrideIconSize = null)
    {
        ApplyIconStyleInSubtree(root, overrideIconSize, pack, forceDanger: false);
    }

    private static void ApplyButtonRecursive(
        object element,
        double iconSize,
        double labelFontSize,
        Visibility labelVis,
        double btnMinW,
        double btnH,
        IconPackStyle pack)
    {
        if (element is StackPanel quickPanel && quickPanel.Name == "DockQuickColorsPanel")
            return;

        if (element is ButtonBase btn)
        {
            btn.Width = double.NaN;
            btn.MinWidth = btnMinW;
            btn.Height = btnH;
            btn.Padding = new Thickness(5, 2, 5, 2);

            bool isSemanticDanger = btn.Name is "BtnDeletePage"
                || (btn.Foreground is SolidColorBrush b && b.Color == Color.FromRgb(0xEF, 0x44, 0x44));

            if (btn.Content is DependencyObject contentRoot)
            {
                ApplyToSubtree(contentRoot, iconSize, labelFontSize, labelVis, pack, isSemanticDanger, scaleTexts: true);
            }
            return;
        }

        if (element is Panel subPanel)
        {
            foreach (var child in subPanel.Children)
                ApplyButtonRecursive(child, iconSize, labelFontSize, labelVis, btnMinW, btnH, pack);
        }
    }

    private static void ApplyAuxContainer(
        DependencyObject root,
        double auxIconSize,
        double auxFontSize,
        IconPackStyle pack)
    {
        if (root is Border b && b.Name is "LeftTouchWing" or "RightTouchWing")
        {
            double wingBtnW = Math.Max(42.0, auxIconSize + 22.0);
            double wingBtnH = Math.Max(36.0, auxIconSize + 18.0);
            ApplyTouchWingSizes(root, wingBtnW, wingBtnH, auxIconSize, pack);
            return;
        }

        ApplyToSubtree(root, auxIconSize, auxFontSize, Visibility.Visible, pack, forceDanger: false, scaleTexts: root is Border lb && lb.Name == "LassoActionBar");
    }

    private static void ApplyTouchWingSizes(
        DependencyObject parent,
        double btnW,
        double btnH,
        double iconSize,
        IconPackStyle pack)
    {
        if (parent is ButtonBase btn)
        {
            bool isDismiss = btn.ToolTip?.ToString()?.Contains("隐藏") == true;
            btn.Width = btnW;
            btn.Height = isDismiss ? Math.Max(28.0, btnH * 0.72) : btnH;
            ApplyIconStyleInSubtree(btn, isDismiss ? Math.Max(11.0, iconSize * 0.72) : iconSize, pack, forceDanger: false);
            return;
        }

        if (parent is Decorator dec && dec.Child != null)
        {
            ApplyTouchWingSizes(dec.Child, btnW, btnH, iconSize, pack);
            return;
        }
        if (parent is ContentControl cc && cc.Content is DependencyObject dep)
        {
            ApplyTouchWingSizes(dep, btnW, btnH, iconSize, pack);
            return;
        }
        if (parent is Panel panel)
        {
            foreach (UIElement child in panel.Children)
                ApplyTouchWingSizes(child, btnW, btnH, iconSize, pack);
            return;
        }

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
            ApplyTouchWingSizes(VisualTreeHelper.GetChild(parent, i), btnW, btnH, iconSize, pack);
    }

    private static void ApplyToSubtree(
        DependencyObject node,
        double iconSize,
        double fontSize,
        Visibility labelVis,
        IconPackStyle pack,
        bool forceDanger,
        bool scaleTexts)
    {
        if (IsIconSlot(node))
        {
            double targetSize = iconSize;
            var fe = (FrameworkElement)node;
            Symbol? sym = GetOrRememberSymbol(fe);
            if (sym == Symbol.Dismiss && fontSize < iconSize)
                targetSize = Math.Max(11.0, iconSize * 0.76);
            bool danger = forceDanger || IsDangerSlot(fe, sym);
            ReplaceIconSlot(fe, sym, targetSize, pack, danger);
            return;
        }

        if (node is TextBlock tb)
        {
            if (scaleTexts)
            {
                if (labelVis != Visibility.Visible && tb.Parent is StackPanel)
                    tb.Visibility = labelVis;
                else
                {
                    if (labelVis == Visibility.Visible)
                        tb.Visibility = Visibility.Visible;
                    tb.FontSize = fontSize;
                }
            }
            return;
        }

        if (node is Panel p)
        {
            for (int i = 0; i < p.Children.Count; i++)
                ApplyToSubtree(p.Children[i], iconSize, fontSize, labelVis, pack, forceDanger, scaleTexts);
            return;
        }

        if (node is Decorator dec && dec.Child != null)
        {
            ApplyToSubtree(dec.Child, iconSize, fontSize, labelVis, pack, forceDanger, scaleTexts);
            return;
        }

        if (node is ContentControl cc && cc.Content is DependencyObject ccDep)
        {
            bool ccDanger = forceDanger || (cc.Foreground is SolidColorBrush cb && cb.Color == Color.FromRgb(0xEF, 0x44, 0x44));
            if (cc is ButtonBase && scaleTexts)
                cc.FontSize = fontSize;
            ApplyToSubtree(ccDep, iconSize, fontSize, labelVis, pack, ccDanger, scaleTexts);
        }
    }

    private static void ApplyIconStyleInSubtree(DependencyObject node, double? iconSize, IconPackStyle pack, bool forceDanger)
    {
        if (node is StackPanel qp && qp.Name == "DockQuickColorsPanel")
            return;

        if (IsIconSlot(node))
        {
            var fe = (FrameworkElement)node;
            Symbol? sym = GetOrRememberSymbol(fe);
            bool danger = forceDanger || IsDangerSlot(fe, sym);
            double size = iconSize ?? (fe is SymbolIcon s ? s.FontSize : (!double.IsNaN(fe.Width) ? fe.Width : 18.0));
            ReplaceIconSlot(fe, sym, size, pack, danger);
            return;
        }

        if (node is Panel p)
        {
            for (int i = 0; i < p.Children.Count; i++)
                ApplyIconStyleInSubtree(p.Children[i], iconSize, pack, forceDanger);
            return;
        }

        if (node is Decorator dec && dec.Child != null)
        {
            ApplyIconStyleInSubtree(dec.Child, iconSize, pack, forceDanger);
            return;
        }

        if (node is ContentControl cc && cc.Content is DependencyObject ccDep)
        {
            bool ccDanger = forceDanger || (cc.Foreground is SolidColorBrush cb && cb.Color == Color.FromRgb(0xEF, 0x44, 0x44));
            ApplyIconStyleInSubtree(ccDep, iconSize, pack, ccDanger);
        }
    }

    private static bool IsIconSlot(DependencyObject node) =>
        node is SymbolIcon || (node is FrameworkElement fe && fe.GetValue(LogicalSymbolProperty) is Symbol);

    private static Symbol? GetOrRememberSymbol(FrameworkElement fe)
    {
        if (fe.GetValue(LogicalSymbolProperty) is Symbol stored)
            return stored;
        if (fe is SymbolIcon symIcon)
        {
            fe.SetValue(LogicalSymbolProperty, symIcon.Symbol);
            bool danger = symIcon.Symbol is Symbol.DismissCircle
                || (symIcon.Foreground is SolidColorBrush sb && sb.Color == Color.FromRgb(0xEF, 0x44, 0x44));
            fe.SetValue(DangerIconProperty, danger);
            return symIcon.Symbol;
        }
        return null;
    }

    private static bool IsDangerSlot(FrameworkElement fe, Symbol? sym) =>
        (bool)fe.GetValue(DangerIconProperty) || sym == Symbol.DismissCircle;

    private static void ReplaceIconSlot(FrameworkElement current, Symbol? symbolOpt, double size, IconPackStyle pack, bool danger)
    {
        if (symbolOpt is not { } symbol)
            return;

        FrameworkElement replacement;
        if (pack is IconPackStyle.FluentRegular or IconPackStyle.FluentFilled || !TryBuildCustomVectorIcon(symbol, pack, size, danger, out replacement!))
        {
            var symIcon = current as SymbolIcon ?? new SymbolIcon();
            symIcon.Symbol = symbol;
            symIcon.IconVariant = pack == IconPackStyle.FluentFilled ? IconVariant.Filled : IconVariant.Regular;
            symIcon.FontSize = size;
            symIcon.Effect = null;
            if (danger)
            {
                var red = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                red.Freeze();
                symIcon.Foreground = red;
            }
            else
            {
                symIcon.ClearValue(Control.ForegroundProperty);
            }
            CopySlotLayout(current, symIcon);
            symIcon.SetValue(LogicalSymbolProperty, symbol);
            symIcon.SetValue(DangerIconProperty, danger);
            if (ReferenceEquals(current, symIcon))
                return;
            replacement = symIcon;
        }
        else
        {
            CopySlotLayout(current, replacement);
            replacement.SetValue(LogicalSymbolProperty, symbol);
            replacement.SetValue(DangerIconProperty, danger);
        }

        // 替换所在父容器里的该图标槽位
        DependencyObject? parent = current.Parent ?? LogicalTreeHelper.GetParent(current);
        if (parent is Panel panel)
        {
            int idx = panel.Children.IndexOf(current);
            if (idx >= 0)
            {
                panel.Children.RemoveAt(idx);
                panel.Children.Insert(idx, replacement);
            }
        }
        else if (parent is ContentControl cc && ReferenceEquals(cc.Content, current))
        {
            cc.Content = replacement;
        }
        else if (parent is Decorator dec && ReferenceEquals(dec.Child, current))
        {
            dec.Child = replacement;
        }
    }

    private static void CopySlotLayout(FrameworkElement src, FrameworkElement dst)
    {
        if (ReferenceEquals(src, dst)) return;
        dst.Margin = src.Margin;
        dst.HorizontalAlignment = src.HorizontalAlignment;
        dst.VerticalAlignment = src.VerticalAlignment;
        dst.IsHitTestVisible = false;
        DockPanel.SetDock(dst, DockPanel.GetDock(src));
    }

    private static bool TryBuildCustomVectorIcon(Symbol symbol, IconPackStyle pack, double size, bool danger, out FrameworkElement element)
    {
        var def = GetVectorDef(symbol);
        if (def == null)
        {
            element = null!;
            return false;
        }

        var canvas = new Canvas { Width = 24, Height = 24 };

        if (pack == IconPackStyle.MaterialSharp)
        {
            string fillData = def.MaterialFill ?? def.StrokeOrFill;
            var path = new Path
            {
                Data = Geometry.Parse(fillData),
                SnapsToDevicePixels = false
            };
            if (def.MaterialFill != null)
            {
                BindBrush(path, Shape.FillProperty, danger, 1.0);
            }
            else
            {
                path.StrokeThickness = 2.2;
                path.StrokeStartLineCap = PenLineCap.Square;
                path.StrokeEndLineCap = PenLineCap.Square;
                path.StrokeLineJoin = PenLineJoin.Miter;
                BindBrush(path, Shape.StrokeProperty, danger, 1.0);
            }
            canvas.Children.Add(path);
        }
        else if (pack == IconPackStyle.PhosphorDuotone)
        {
            if (!string.IsNullOrEmpty(def.DuotoneFill))
            {
                var bgPath = new Path
                {
                    Data = Geometry.Parse(def.DuotoneFill),
                    Opacity = 0.22
                };
                BindBrush(bgPath, Shape.FillProperty, danger, 1.0);
                canvas.Children.Add(bgPath);
            }

            var strokePath = new Path
            {
                Data = Geometry.Parse(def.StrokeOrFill),
                StrokeThickness = 1.9,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            BindBrush(strokePath, Shape.StrokeProperty, danger, 1.0);
            canvas.Children.Add(strokePath);
        }
        else // LucideRounded
        {
            var path = new Path
            {
                Data = Geometry.Parse(def.StrokeOrFill),
                StrokeThickness = 1.85,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            BindBrush(path, Shape.StrokeProperty, danger, 1.0);
            canvas.Children.Add(path);
        }

        var vb = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
        element = vb;
        return true;
    }

    private static void BindBrush(FrameworkElement target, DependencyProperty prop, bool danger, double opacity)
    {
        if (danger)
        {
            var b = new SolidColorBrush(Color.FromArgb((byte)(opacity * 255), 0xEF, 0x44, 0x44));
            b.Freeze();
            target.SetValue(prop, b);
            return;
        }

        target.SetBinding(prop, new Binding
        {
            Path = new PropertyPath(TextElement.ForegroundProperty),
            RelativeSource = new RelativeSource(RelativeSourceMode.Self)
        });
    }

    private static VectorIconDef? GetVectorDef(Symbol symbol) => symbol switch
    {
        // 光标 / 指针
        Symbol.Cursor => new VectorIconDef(
            "M 5,3 L 19,12 L 12.5,13.5 L 15.5,20 L 13,21 L 10,14.5 L 5,18.5 Z",
            "M 5,3 L 19,12 L 12.5,13.5 L 10,14.5 L 5,18.5 Z",
            "M 4,2 L 20,11 L 13,13.5 L 16.5,20.5 L 13.5,22 L 10,15 L 4,19.5 Z"),

        // 批注笔 / 钢笔 / 圆珠笔
        Symbol.InkingTool or Symbol.CalligraphyPen or Symbol.Pen => new VectorIconDef(
            "M 16.5,3.5 L 20.5,7.5 L 8.5,19.5 L 3.5,20.5 L 4.5,15.5 Z M 13.5,6.5 L 17.5,10.5",
            "M 16.5,3.5 L 20.5,7.5 L 8.5,19.5 L 4.5,15.5 Z",
            "M 3,17.25 L 3,21 L 6.75,21 L 17.81,9.94 L 14.06,6.19 Z M 21.41,6.34 L 17.66,2.59 L 15.13,5.13 L 18.88,8.88 Z"),

        // 荧光笔
        Symbol.Highlight => new VectorIconDef(
            "M 9,15 L 5,19 L 9,20 L 11,17 M 9,15 L 17.5,6.5 L 20.5,9.5 L 12,18 Z M 4,21 H 20",
            "M 9,15 L 17.5,6.5 L 20.5,9.5 L 12,18 Z",
            "M 6,14 L 15,5 L 19,9 L 10,18 L 6,18 Z M 4,20 H 20 V 22 H 4 Z"),

        // 遮盖胶带
        Symbol.RectangleLandscape => new VectorIconDef(
            "M 3,7 H 21 V 17 H 3 Z M 7,7 L 10,17 M 14,7 L 17,17",
            "M 3,7 H 21 V 17 H 3 Z",
            "M 2,6 H 22 V 18 H 2 Z M 7,8 V 16 H 17 V 8 Z"),

        // 激光笔
        Symbol.Target => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 M 12,7.5 A 4.5,4.5 0 1 0 16.5,12 A 4.5,4.5 0 1 0 12,7.5 M 12,12 H 12.01",
            "M 12,7.5 A 4.5,4.5 0 1 0 16.5,12 A 4.5,4.5 0 1 0 12,7.5 Z",
            "M 12,2 A 10,10 0 1 0 22,12 A 10,10 0 1 0 12,2 Z M 12,6 A 6,6 0 1 1 6,12 A 6,6 0 0 1 12,6 Z M 12,9.5 A 2.5,2.5 0 1 0 14.5,12 A 2.5,2.5 0 1 0 12,9.5 Z"),

        // 图形
        Symbol.Shapes => new VectorIconDef(
            "M 8,3 L 13,11 H 3 Z M 17.5,4 A 3.5,3.5 0 1 0 21,7.5 A 3.5,3.5 0 1 0 17.5,4 M 13,14 H 21 V 21 H 13 Z M 4,14 H 10 V 21 H 4 Z",
            "M 8,3 L 13,11 H 3 Z M 13,14 H 21 V 21 H 13 Z",
            "M 8,2 L 13.5,11 H 2.5 Z M 17.5,3 A 4,4 0 1 0 21.5,7 A 4,4 0 1 0 17.5,3 Z M 13,13.5 H 21.5 V 21.5 H 13 Z M 3.5,14 H 10.5 V 21 H 3.5 Z"),

        // 套索
        Symbol.Lasso => new VectorIconDef(
            "M 4,10 A 8,5.5 0 1 1 20,10 A 8,5.5 0 1 1 4,10 M 7.5,15 C 6.5,18.5 9.5,20.5 11.5,19",
            "M 4,10 A 8,5.5 0 1 1 20,10 A 8,5.5 0 1 1 4,10 Z",
            "M 12,4 C 6.8,4 3,7 3,10.5 C 3,13.2 5.3,15.5 8.6,16.4 C 7.7,18.8 9.7,21 12,21 H 13 V 19 H 12 C 10.9,19 10.3,17.9 10.8,16.9 C 11.2,17 11.6,17 12,17 C 17.2,17 21,14 21,10.5 C 21,7 17.2,4 12,4 Z M 12,6.4 C 15.8,6.4 18.6,8.3 18.6,10.5 C 18.6,12.7 15.8,14.6 12,14.6 C 8.2,14.6 5.4,12.7 5.4,10.5 C 5.4,8.3 8.2,6.4 12,6.4 Z"),

        // 橡皮
        Symbol.Eraser => new VectorIconDef(
            "M 15,4 L 20,9 L 10.5,18.5 H 5.5 L 3.5,16.5 L 15,4 Z M 7.5,11.5 L 13,17 M 10.5,18.5 H 20.5",
            "M 15,4 L 20,9 L 13,16 L 8,11 Z",
            "M 15.14,3 L 21,8.86 L 11,19 H 20 V 21 H 4 L 2,19 L 15.14,3 Z M 6.2,16.2 L 10.2,16.2 L 13,13.4 L 9.8,10.2 Z"),

        // 清屏 / 删页
        Symbol.Delete => new VectorIconDef(
            "M 4,6 H 20 M 9,6 V 4 H 15 V 6 M 6,6 L 7,20 H 17 L 18,6 M 10,10 V 16 M 14,10 V 16",
            "M 6,6 L 7,20 H 17 L 18,6 Z",
            "M 6,19 C 6,20.1 6.9,21 8,21 H 16 C 17.1,21 18,20.1 18,19 V 7 H 6 V 19 Z M 19,4 H 15.5 L 14.5,3 H 9.5 L 8.5,4 H 5 V 6 H 19 V 4 Z"),

        // 撤销
        Symbol.ArrowUndo => new VectorIconDef(
            "M 9,14 L 4,9 L 9,4 M 4,9 H 14.5 A 5.5,5.5 0 0 1 14.5,20 H 11",
            "M 4,9 L 9,4 V 14 Z",
            "M 12.5,8 C 9.85,8 7.45,9 5.6,10.6 L 2,7 V 16 H 11 L 7.38,12.38 C 8.77,11.22 10.54,10.5 12.5,10.5 C 16.04,10.5 19.05,12.81 20.1,16 L 22.47,15.22 C 21.08,11.03 17.15,8 12.5,8 Z"),

        // 重做
        Symbol.ArrowRedo => new VectorIconDef(
            "M 15,14 L 20,9 L 15,4 M 20,9 H 9.5 A 5.5,5.5 0 0 0 9.5,20 H 13",
            "M 20,9 L 15,4 V 14 Z",
            "M 18.4,10.6 C 16.55,9 14.15,8 11.5,8 C 6.85,8 2.92,11.03 1.54,15.22 L 3.9,16 C 4.95,12.81 7.95,10.5 11.5,10.5 C 13.45,10.5 15.23,11.22 16.62,12.38 L 13,16 H 22 V 7 Z"),

        // 白板
        Symbol.Whiteboard => new VectorIconDef(
            "M 3,5 H 21 V 16 H 3 Z M 12,3 V 5 M 8,20 L 12,16 L 16,20",
            "M 3,5 H 21 V 16 H 3 Z",
            "M 2,4 H 22 V 17 H 14 L 17.5,21 H 14.8 L 12,17.5 L 9.2,21 H 6.5 L 10,17 H 2 V 4 Z M 4.5,6.5 V 14.5 H 19.5 V 6.5 Z"),

        // 背景 / 布局
        Symbol.SlideLayout => new VectorIconDef(
            "M 3,4 H 21 V 20 H 3 Z M 3,9 H 21 M 9,9 V 20",
            "M 3,4 H 21 V 9 H 3 Z M 3,9 H 9 V 20 H 3 Z",
            "M 3,3 V 21 H 21 V 3 H 3 Z M 19,9 H 5 V 5 H 19 V 9 Z M 5,11 H 10 V 19 H 5 V 11 Z M 12,11 H 19 V 19 H 12 V 11 Z"),

        // 工具箱
        Symbol.Apps => new VectorIconDef(
            "M 4,4 H 10 V 10 H 4 Z M 14,4 H 20 V 10 H 14 Z M 4,14 H 10 V 20 H 4 Z M 14,14 H 20 V 20 H 14 Z",
            "M 4,4 H 10 V 10 H 4 Z M 14,14 H 20 V 20 H 14 Z",
            "M 3,3 H 10.5 V 10.5 H 3 Z M 13.5,3 H 21 V 10.5 H 13.5 Z M 3,13.5 H 10.5 V 21 H 3 Z M 13.5,13.5 H 21 V 21 H 13.5 Z"),

        // 左右上翻页
        Symbol.ChevronLeft => new VectorIconDef(
            "M 15,6 L 9,12 L 15,18",
            "M 15,6 L 9,12 L 15,18 Z",
            "M 15.7,6.3 L 14.3,4.9 L 7.2,12 L 14.3,19.1 L 15.7,17.7 L 10,12 Z"),
        Symbol.ChevronRight => new VectorIconDef(
            "M 9,6 L 15,12 L 9,18",
            "M 9,6 L 15,12 L 9,18 Z",
            "M 8.3,6.3 L 9.7,4.9 L 16.8,12 L 9.7,19.1 L 8.3,17.7 L 14,12 Z"),
        Symbol.ArrowUp => new VectorIconDef(
            "M 12,19 V 5 M 6,11 L 12,5 L 18,11",
            "M 6,11 L 12,5 L 18,11 Z",
            "M 4,12 L 5.41,13.41 L 11,7.83 V 20 H 13 V 7.83 L 18.58,13.42 L 20,12 L 12,4 Z"),

        // 加页
        Symbol.DocumentAdd => new VectorIconDef(
            "M 6,3 H 14 L 18,7 V 21 H 6 Z M 12,11 V 17 M 9,14 H 15",
            "M 6,3 H 14 L 18,7 V 21 H 6 Z",
            "M 14,2 H 4 V 22 H 20 V 8 L 14,2 Z M 16,16 H 13 V 19 H 11 V 16 H 8 V 14 H 11 V 11 H 13 V 14 H 16 V 16 Z M 13,9 V 3.5 L 18.5,9 H 13 Z"),

        // A4 分页
        Symbol.DocumentMultiple => new VectorIconDef(
            "M 8,3 H 19 V 17 H 8 Z M 5,7 V 21 H 16",
            "M 8,3 H 19 V 17 H 8 Z",
            "M 3,6 V 22 H 17 V 20 H 5 V 6 H 3 Z M 21,2 H 7 V 18 H 21 V 2 Z M 19,16 H 9 V 4 H 19 V 16 Z"),

        // 导出
        Symbol.ArrowExportUp => new VectorIconDef(
            "M 12,15 V 4 M 7,9 L 12,4 L 17,9 M 4,16 V 20 H 20 V 16",
            "M 4,16 V 20 H 20 V 16 Z",
            "M 9,16 H 15 V 10 H 19 L 12,3 L 5,10 H 9 V 16 Z M 5,18 H 19 V 20 H 5 V 18 Z"),

        // 设置
        Symbol.Settings => new VectorIconDef(
            "M 12,9 A 3,3 0 1 0 15,12 A 3,3 0 1 0 12,9 M 12,3 V 5.5 M 12,18.5 V 21 M 3,12 H 5.5 M 18.5,12 H 21 M 5.6,5.6 L 7.4,7.4 M 16.6,16.6 L 18.4,18.4 M 18.4,5.6 L 16.6,7.4 M 7.4,16.6 L 5.6,18.4 M 12,6 A 6,6 0 1 0 18,12 A 6,6 0 1 0 12,6",
            "M 12,6 A 6,6 0 1 0 18,12 A 6,6 0 1 0 12,6 Z",
            "M 19.14,12.94 C 19.18,12.64 19.2,12.33 19.2,12 C 19.2,11.68 19.18,11.36 19.13,11.06 L 21.16,9.48 C 21.34,9.34 21.39,9.07 21.28,8.87 L 19.36,5.55 C 19.24,5.33 18.99,5.26 18.77,5.33 L 16.38,6.29 C 15.88,5.91 15.35,5.59 14.76,5.35 L 14.4,2.81 C 14.36,2.57 14.16,2.4 13.92,2.4 H 10.08 C 9.84,2.4 9.65,2.57 9.61,2.81 L 9.25,5.35 C 8.66,5.59 8.12,5.92 7.63,6.29 L 5.24,5.33 C 5.02,5.25 4.77,5.33 4.65,5.55 L 2.74,8.87 C 2.62,9.08 2.66,9.34 2.86,9.48 L 4.89,11.06 C 4.84,11.36 4.8,11.69 4.8,12 C 4.8,12.31 4.82,12.64 4.87,12.94 L 2.84,14.52 C 2.66,14.66 2.61,14.93 2.72,15.13 L 4.64,18.45 C 4.76,18.67 5.01,18.74 5.23,18.67 L 7.62,17.71 C 8.12,18.09 8.65,18.41 9.24,18.65 L 9.6,21.19 C 9.65,21.43 9.84,21.6 10.08,21.6 H 13.92 C 14.16,21.6 14.36,21.43 14.39,21.19 L 14.75,18.65 C 15.34,18.41 15.88,18.09 16.37,17.71 L 18.76,18.67 C 18.98,18.75 19.23,18.67 19.35,18.45 L 21.27,15.13 C 21.39,14.91 21.34,14.66 21.15,14.52 Z M 12,15.5 C 10.07,15.5 8.5,13.93 8.5,12 C 8.5,10.07 10.07,8.5 12,8.5 C 13.93,8.5 15.5,10.07 15.5,12 C 15.5,13.93 13.93,15.5 12,15.5 Z"),

        // 收起
        Symbol.Subtract => new VectorIconDef(
            "M 5,12 H 19",
            "M 5,10 H 19 V 14 H 5 Z",
            "M 4,10.5 H 20 V 13.5 H 4 Z"),

        // 关闭 / 结束
        Symbol.Dismiss => new VectorIconDef(
            "M 6,6 L 18,18 M 18,6 L 6,18",
            "M 6,6 L 18,18 M 18,6 L 6,18",
            "M 19,6.41 L 17.59,5 L 12,10.59 L 6.41,5 L 5,6.41 L 10.59,12 L 5,17.59 L 6.41,19 L 12,13.41 L 17.59,19 L 19,17.59 L 13.41,12 Z"),
        Symbol.DismissCircle => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 M 9,9 L 15,15 M 15,9 L 9,15",
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 Z",
            "M 12,2 C 6.47,2 2,6.47 2,12 C 2,17.53 6.47,22 12,22 C 17.53,22 22,17.53 22,12 C 22,6.47 17.53,2 12,2 Z M 17,15.59 L 15.59,17 L 12,13.41 L 8.41,17 L 7,15.59 L 10.59,12 L 7,8.41 L 8.41,7 L 12,10.59 L 15.59,7 L 17,8.41 L 13.41,12 Z"),

        // 颜色图标 & 设置页导航常用图标
        Symbol.Color => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 19.5,17 C 19.5,14.5 17,13.5 15.5,13.5 H 14 C 12.6,13.5 12,12.5 12.5,11.2 C 13.2,9.3 15.2,9.5 17.5,9.5 C 19.8,9.5 21,7.5 19.5,5.5 C 17.8,3.8 15,3 12,3 Z",
            "M 12,3 A 9,9 0 1 0 19.5,17 H 14 C 12.6,13.5 12,12.5 12.5,11.2 Z",
            "M 12,2 C 6.49,2 2,6.49 2,12 C 2,17.51 6.49,22 12,22 C 13.38,22 14.5,20.88 14.5,19.5 C 14.5,18.89 14.27,18.33 13.89,17.89 C 13.53,17.48 13.31,16.96 13.31,16.38 C 13.31,15 14.43,13.88 15.81,13.88 H 18.5 C 20.43,13.88 22,12.31 22,10.38 C 22,5.67 17.52,2 12,2 Z"),
        Symbol.Home => new VectorIconDef(
            "M 3,10.5 L 12,3 L 21,10.5 V 20 H 15 V 14 H 9 V 20 H 3 Z",
            "M 3,10.5 L 12,3 L 21,10.5 V 20 H 3 Z",
            "M 10,20 V 14 H 14 V 20 H 19 V 12 H 22 L 12,3 L 2,12 H 5 V 20 Z"),
        Symbol.People => new VectorIconDef(
            "M 9,7 A 3.5,3.5 0 1 0 16,7 A 3.5,3.5 0 1 0 9,7 M 4,20 C 4,16.5 7,14.5 12,14.5 C 17,14.5 20,16.5 20,20",
            "M 9,7 A 3.5,3.5 0 1 0 16,7 A 3.5,3.5 0 1 0 9,7 Z",
            "M 12,12 C 14.21,12 16,10.21 16,8 C 16,5.79 14.21,4 12,4 C 9.79,4 8,5.79 8,8 C 8,10.21 9.79,12 12,12 Z M 12,14 C 9.33,14 4,15.34 4,18 V 20 H 20 V 18 C 20,15.34 14.67,14 12,14 Z"),
        Symbol.Info => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 M 12,11 V 16 M 12,8 V 8.2",
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 Z",
            "M 12,2 C 6.48,2 2,6.48 2,12 C 2,17.52 6.48,22 12,22 C 17.52,22 22,17.52 22,12 C 22,6.48 17.52,2 12,2 Z M 13,17 H 11 V 11 H 13 V 17 Z M 13,9 H 11 V 7 H 13 V 9 Z"),
        _ => null
    };
}

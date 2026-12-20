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
/// 1. FluentRegular：微软 Fluent 线性轮廓
/// 2. FluentFilled：微软 Fluent 实心填充
/// 3. LucideRounded：轻盈圆润手绘线稿（钢笔尖/圆点网格/滑杆设置/三脚画架等）
/// 4. PhosphorDuotone：双层柔底圆角徽章 + 居中线框字形
/// 5. MaterialSharp：硬朗方正几何实心块（锐角矩形/六角螺母/粗体标记笔）
/// </summary>
public static class IconPackManager
{
    public static readonly DependencyProperty LogicalSymbolProperty =
        DependencyProperty.RegisterAttached("LogicalSymbol", typeof(Symbol?), typeof(IconPackManager), new PropertyMetadata(null));

    private static readonly DependencyProperty DangerIconProperty =
        DependencyProperty.RegisterAttached("DangerIcon", typeof(bool), typeof(IconPackManager), new PropertyMetadata(false));

    private const string SquircleBadgePath = "M 5.5,2 H 18.5 Q 22,2 22,5.5 V 18.5 Q 22,22 18.5,22 H 5.5 Q 2,22 2,18.5 V 5.5 Q 2,2 5.5,2 Z";

    private sealed record VectorIconDef(string LucideStroke, string DuotoneGlyph, string MaterialSolid);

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

        if (parent is not (Visual or System.Windows.Media.Media3D.Visual3D))
            return;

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
            var path = new Path
            {
                Data = Geometry.Parse(def.MaterialSolid),
                SnapsToDevicePixels = false
            };
            BindBrush(path, Shape.FillProperty, danger);
            canvas.Children.Add(path);
        }
        else if (pack == IconPackStyle.PhosphorDuotone)
        {
            // 双层圆角徽章风：浅透圆角方底 + 居中粗轮廓字形
            var badgeBg = new Path
            {
                Data = Geometry.Parse(SquircleBadgePath),
                Opacity = 0.22
            };
            BindBrush(badgeBg, Shape.FillProperty, danger);
            canvas.Children.Add(badgeBg);

            var badgeRim = new Path
            {
                Data = Geometry.Parse(SquircleBadgePath),
                StrokeThickness = 1.2,
                Opacity = 0.45
            };
            BindBrush(badgeRim, Shape.StrokeProperty, danger);
            canvas.Children.Add(badgeRim);

            var glyph = new Path
            {
                Data = Geometry.Parse(def.DuotoneGlyph),
                StrokeThickness = 2.05,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                RenderTransform = new ScaleTransform(0.68, 0.68, 12, 12)
            };
            BindBrush(glyph, Shape.StrokeProperty, danger);
            canvas.Children.Add(glyph);
        }
        else // LucideRounded：轻盈圆润手绘线稿
        {
            var path = new Path
            {
                Data = Geometry.Parse(def.LucideStroke),
                StrokeThickness = 1.65,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            BindBrush(path, Shape.StrokeProperty, danger);
            canvas.Children.Add(path);
        }

        element = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
        return true;
    }

    private static void BindBrush(FrameworkElement target, DependencyProperty prop, bool danger)
    {
        if (danger)
        {
            var b = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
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
            "M 6,4 L 18.5,11.5 L 12.5,13.5 L 10,19.5 Z",
            "M 5,3 L 19,11.5 L 12.5,13.5 L 10,19.5 Z M 13,14 L 18,19",
            "M 4,2 L 21,11 L 13.5,13.5 L 17,21 L 14,22 L 10.5,14.5 L 4,19 Z"),

        // 平头顿笔（宽扁斜切凿形笔尖）
        Symbol.InkingTool => new VectorIconDef(
            "M 7,4 H 17 L 19.5,10 L 14,19.5 H 10 L 4.5,10 Z M 6.5,10 H 17.5 M 12,10 V 19.5",
            "M 5,15 L 15,5 L 19,9 L 9,19 L 4,20 Z M 4,21.5 H 16",
            "M 4,15.5 L 14.5,5 L 19.5,10 L 9,20.5 L 3.5,21.5 Z M 15.5,4 L 18,1.5 L 23,6.5 L 20.5,9 Z"),

        // 批注 / 钢笔 / 圆珠笔（Lucide：垂直钢笔尖+墨孔；Phosphor：徽章斜笔；Material：粗体平头马克笔）
        Symbol.CalligraphyPen or Symbol.Pen => new VectorIconDef(
            "M 12,3 L 18,13 L 14.5,20.5 H 9.5 L 6,13 Z M 12,3 V 11 M 10.6,12.2 A 1.4,1.4 0 1 0 13.4,12.2 A 1.4,1.4 0 1 0 10.6,12.2",
            "M 16.5,3.5 L 20.5,7.5 L 8.5,19.5 L 3.5,20.5 L 4.5,15.5 Z",
            "M 2,16.5 L 2,22 H 7.5 L 18.2,11.3 L 12.7,5.8 Z M 22,7.5 L 16.5,2 L 14,4.5 L 19.5,10 Z"),

        // 荧光笔
        Symbol.Highlight => new VectorIconDef(
            "M 8.5,15 L 5,19 H 10 L 11.5,17 M 8.5,15 L 17,6.5 L 20,9.5 L 11.5,18 Z M 4,21 H 20",
            "M 9,14 L 17,6 L 20,9 L 12,17 H 7 Z M 5,20 H 19",
            "M 4,14 L 14,4 L 20,10 L 10,20 H 4 Z M 3,21 H 21 V 22.5 H 3 Z"),

        // 遮盖胶带
        Symbol.RectangleLandscape => new VectorIconDef(
            "M 3,8 H 21 V 16 H 3 Z M 8,8 L 10.5,16 M 13.5,8 L 16,16",
            "M 3,7 H 21 V 17 H 3 Z M 7,12 H 17",
            "M 2,6 H 22 V 18 H 2 Z M 5,9 V 15 H 19 V 9 Z"),

        // 激光笔
        Symbol.Target => new VectorIconDef(
            "M 12,3 V 6 M 12,18 V 21 M 3,12 H 6 M 18,12 H 21 M 12,7.5 A 4.5,4.5 0 1 0 16.5,12 A 4.5,4.5 0 1 0 12,7.5",
            "M 12,4 A 8,8 0 1 0 20,12 A 8,8 0 1 0 12,4 M 12,9 A 3,3 0 1 0 15,12 A 3,3 0 1 0 12,9",
            "M 11,2 H 13 V 6 H 11 Z M 11,18 H 13 V 22 H 11 Z M 2,11 H 6 V 13 H 2 Z M 18,11 H 22 V 13 H 18 Z M 12,7 A 5,5 0 1 0 17,12 A 5,5 0 1 0 12,7 Z"),

        // 图形
        Symbol.Shapes => new VectorIconDef(
            "M 8,4 L 14,14 H 2 Z M 15.5,9 A 4.5,4.5 0 1 0 20,13.5 A 4.5,4.5 0 1 0 15.5,9",
            "M 8,3 L 13,11 H 3 Z M 14,13 H 21 V 20 H 14 Z M 16.5,4 A 3.5,3.5 0 1 0 20,7.5 A 3.5,3.5 0 1 0 16.5,4",
            "M 12,2 L 18.5,11 H 5.5 Z M 2,13.5 H 10.5 V 22 H 2 Z M 13.5,13.5 H 22 V 22 H 13.5 Z"),

        // 套索
        Symbol.Lasso => new VectorIconDef(
            "M 4,10 C 4,5.5 20,5.5 20,10 C 20,14.5 4,14.5 4,10 M 7.5,14.5 C 5.5,18.5 9.5,21 12,18.5",
            "M 5,10 A 7,5 0 1 1 19,10 A 7,5 0 1 1 5,10 M 8,15 C 7,19 10,20.5 12,19",
            "M 3,10 C 3,6.2 7,3.5 12,3.5 C 17,3.5 21,6.2 21,10 C 21,13.8 17,16.5 12,16.5 H 10.8 C 10.2,17.8 11,19 12.2,19 H 13.5 V 21.5 H 12 C 9.3,21.5 7.4,19.2 8.2,16.3 C 4.9,15.3 3,12.9 3,10 Z M 6,10 C 6,12 8.5,13.6 12,13.6 C 15.5,13.6 18,12 18,10 C 18,8 15.5,6.4 12,6.4 C 8.5,6.4 6,8 6,10 Z"),

        // 橡皮
        Symbol.Eraser => new VectorIconDef(
            "M 7,14 L 14,7 C 15.5,5.5 18,5.5 19.5,7 C 21,8.5 21,11 19.5,12.5 L 12.5,19.5 H 7.5 L 5.5,17.5 C 4,16 5.5,15.5 7,14 Z M 10,11 L 15.5,16.5",
            "M 15,4 L 20,9 L 10.5,18.5 H 5.5 L 3.5,16.5 Z M 8,11 L 13,16",
            "M 14.5,2.5 L 21.5,9.5 L 11.5,19.5 H 20.5 V 22 H 4.5 L 1.5,19 Z M 5.5,17.5 H 10 L 13,14.5 L 9.5,11 Z"),

        // 清屏 / 删页
        Symbol.Delete => new VectorIconDef(
            "M 5,7 H 19 M 9.5,7 V 4.5 H 14.5 V 7 M 7,7 L 8,19.5 H 16 L 17,7 M 12,10.5 V 16.5",
            "M 5,7 H 19 M 9,7 V 4 H 15 V 7 M 7,7 L 8,19 H 16 L 17,7",
            "M 5,6 H 19 V 21 H 5 V 6 Z M 4,3 H 9 L 10,1.5 H 14 L 15,3 H 20 V 5 H 4 Z"),

        // 撤销 / 重做
        Symbol.ArrowUndo => new VectorIconDef(
            "M 9,13 L 4,8.5 L 9,4 M 4,8.5 H 14.5 C 18,8.5 20,11 20,14.5 C 20,18 17.5,20 14,20 H 10",
            "M 9,14 L 4,9 L 9,4 M 4,9 H 14.5 A 5.5,5.5 0 0 1 14.5,20 H 11",
            "M 2,10 L 9,3 V 8 H 21 V 19 H 17 V 12 H 9 V 17 Z"),
        Symbol.ArrowRedo => new VectorIconDef(
            "M 15,13 L 20,8.5 L 15,4 M 20,8.5 H 9.5 C 6,8.5 4,11 4,14.5 C 4,18 6.5,20 10,20 H 14",
            "M 15,14 L 20,9 L 15,4 M 20,9 H 9.5 A 5.5,5.5 0 0 0 9.5,20 H 13",
            "M 22,10 L 15,3 V 8 H 3 V 19 H 7 V 12 H 15 V 17 Z"),

        // 白板
        Symbol.Whiteboard => new VectorIconDef(
            "M 4,5 H 20 V 15 H 4 Z M 7,15 L 5,20 M 17,15 L 19,20 M 12,15 V 19",
            "M 3,5 H 21 V 16 H 3 Z M 8,20 L 12,16 L 16,20",
            "M 2,3 H 22 V 17 H 14 L 18,22 H 14.5 L 12,18 L 9.5,22 H 6 L 10,17 H 2 Z M 5,6 V 14 H 19 V 6 Z"),

        // 背景
        Symbol.SlideLayout => new VectorIconDef(
            "M 4,4 H 20 V 20 H 4 Z M 4,9 H 20 M 10,9 V 20",
            "M 4,5 H 20 V 19 H 4 Z M 4,10 H 20",
            "M 2,2 H 22 V 8 H 2 Z M 2,10 H 9 V 22 H 2 Z M 11,10 H 22 V 22 H 11 Z"),

        // 工具箱（Lucide：四圆点；Phosphor：徽章网格；Material：实心方块阵）
        Symbol.Apps => new VectorIconDef(
            "M 7,7 A 2.4,2.4 0 1 0 7.1,7.1 M 17,7 A 2.4,2.4 0 1 0 17.1,7.1 M 7,17 A 2.4,2.4 0 1 0 7.1,17.1 M 17,17 A 2.4,2.4 0 1 0 17.1,17.1",
            "M 4,4 H 10 V 10 H 4 Z M 14,4 H 20 V 10 H 14 Z M 4,14 H 10 V 20 H 4 Z M 14,14 H 20 V 20 H 14 Z",
            "M 2,2 H 10.5 V 10.5 H 2 Z M 13.5,2 H 22 V 10.5 H 13.5 Z M 2,13.5 H 10.5 V 22 H 2 Z M 13.5,13.5 H 22 V 22 H 13.5 Z"),

        // 翻页箭头
        Symbol.ChevronLeft => new VectorIconDef(
            "M 15,6 L 9,12 L 15,18",
            "M 15,6 L 9,12 L 15,18",
            "M 16,4 L 7,12 L 16,20 L 18,18 L 11,12 L 18,6 Z"),
        Symbol.ChevronRight => new VectorIconDef(
            "M 9,6 L 15,12 L 9,18",
            "M 9,6 L 15,12 L 9,18",
            "M 8,4 L 17,12 L 8,20 L 6,18 L 13,12 L 6,6 Z"),
        Symbol.ArrowUp => new VectorIconDef(
            "M 12,19 V 5 M 6,11 L 12,5 L 18,11",
            "M 12,19 V 5 M 6,11 L 12,5 L 18,11",
            "M 3,12 L 12,3 L 21,12 H 15 V 21 H 9 V 12 Z"),

        // 加页 / 分页 / 导出
        Symbol.DocumentAdd => new VectorIconDef(
            "M 6,3 H 14 L 18,7 V 21 H 6 Z M 12,11 V 17 M 9,14 H 15",
            "M 6,3 H 14 L 18,7 V 21 H 6 Z M 12,11 V 17 M 9,14 H 15",
            "M 4,2 H 14 L 20,8 V 22 H 4 Z M 11,11 V 14 H 8 V 16 H 11 V 19 H 13 V 16 H 16 V 14 H 13 V 11 Z"),
        Symbol.DocumentMultiple => new VectorIconDef(
            "M 8,3 H 19 V 17 H 8 Z M 5,7 V 21 H 16",
            "M 8,4 H 19 V 17 H 8 Z M 5,8 V 20 H 16",
            "M 7,2 H 21 V 18 H 7 Z M 3,6 V 22 H 17 V 20 H 5 V 6 Z"),
        Symbol.ArrowExportUp => new VectorIconDef(
            "M 12,15 V 4 M 7,9 L 12,4 L 17,9 M 4,16 V 20 H 20 V 16",
            "M 12,15 V 4 M 7,9 L 12,4 L 17,9 M 5,18 H 19",
            "M 8,16 H 16 V 10 H 20 L 12,2 L 4,10 H 8 Z M 4,18 H 20 V 21 H 4 Z"),

        // 设置（Lucide：三横调音滑杆；Phosphor：徽章齿轮；Material：硬朗六角螺母）
        Symbol.Settings => new VectorIconDef(
            "M 4,7 H 20 M 4,12 H 20 M 4,17 H 20 M 8.5,5 V 9 M 15.5,10 V 14 M 9.5,15 V 19",
            "M 12,8.5 A 3.5,3.5 0 1 0 15.5,12 A 3.5,3.5 0 1 0 12,8.5 M 12,3 V 5.5 M 12,18.5 V 21 M 3,12 H 5.5 M 18.5,12 H 21 M 5.6,5.6 L 7.4,7.4 M 16.6,16.6 L 18.4,18.4 M 18.4,5.6 L 16.6,7.4 M 7.4,16.6 L 5.6,18.4",
            "M 12,2 L 21,7 V 17 L 12,22 L 3,17 V 7 Z M 12,8 A 4,4 0 1 0 16,12 A 4,4 0 1 0 12,8 Z"),

        // 收起 & 关闭
        Symbol.Subtract => new VectorIconDef(
            "M 5,12 H 19",
            "M 6,12 H 18",
            "M 3,10 H 21 V 14 H 3 Z"),
        Symbol.Dismiss => new VectorIconDef(
            "M 6,6 L 18,18 M 18,6 L 6,18",
            "M 6,6 L 18,18 M 18,6 L 6,18",
            "M 19.5,6.5 L 17.5,4.5 L 12,10 L 6.5,4.5 L 4.5,6.5 L 10,12 L 4.5,17.5 L 6.5,19.5 L 12,14 L 17.5,19.5 L 19.5,17.5 L 14,12 Z"),
        Symbol.DismissCircle => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 M 9,9 L 15,15 M 15,9 L 9,15",
            "M 8.5,8.5 L 15.5,15.5 M 15.5,8.5 L 8.5,15.5",
            "M 2,2 H 22 V 22 H 2 Z M 17,15.5 L 15.5,17 L 12,13.5 L 8.5,17 L 7,15.5 L 10.5,12 L 7,8.5 L 8.5,7 L 12,10.5 L 15.5,7 L 17,8.5 L 13.5,12 Z"),

        // 导航常用图标
        Symbol.Color => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 19.5,17 C 19.5,14.5 17,13.5 15.5,13.5 H 14 C 12.6,13.5 12,12.5 12.5,11.2 C 13.2,9.3 15.2,9.5 17.5,9.5 C 19.8,9.5 21,7.5 19.5,5.5 C 17.8,3.8 15,3 12,3 Z",
            "M 12,3 A 9,9 0 1 0 19.5,17 H 14 C 12.6,13.5 12,12.5 12.5,11.2 Z",
            "M 12,2 A 10,10 0 1 0 20,18 C 20,15 17,14 15,14 H 13.5 C 12.2,14 12,12.5 13,11.5 C 14.5,10 17,10.5 19.5,10.5 C 21.5,10.5 22.5,8 20.5,5.5 C 18.5,3.2 15.5,2 12,2 Z"),
        Symbol.Home => new VectorIconDef(
            "M 3,10.5 L 12,3 L 21,10.5 V 20 H 15 V 14 H 9 V 20 H 3 Z",
            "M 3,10.5 L 12,3 L 21,10.5 V 20 H 3 Z",
            "M 10,21 V 14 H 14 V 21 H 20 V 11 H 23 L 12,2 L 1,11 H 4 V 21 Z"),
        Symbol.People => new VectorIconDef(
            "M 9,7 A 3.5,3.5 0 1 0 16,7 A 3.5,3.5 0 1 0 9,7 M 4,20 C 4,16.5 7,14.5 12,14.5 C 17,14.5 20,16.5 20,20",
            "M 9,7 A 3.5,3.5 0 1 0 16,7 A 3.5,3.5 0 1 0 9,7 M 5,20 C 5,16.5 8,14.5 12,14.5 C 16,14.5 19,16.5 19,20",
            "M 12,12 A 4.5,4.5 0 1 0 12,3 A 4.5,4.5 0 1 0 12,12 Z M 3,18.5 C 3,15.5 8,14 12,14 C 16,14 21,15.5 21,18.5 V 21 H 3 Z"),
        Symbol.Info => new VectorIconDef(
            "M 12,3 A 9,9 0 1 0 21,12 A 9,9 0 1 0 12,3 M 12,11 V 16 M 12,8 V 8.2",
            "M 12,11 V 16 M 12,7.5 V 8",
            "M 2,2 H 22 V 22 H 2 Z M 13,17 H 11 V 11 H 13 V 17 Z M 13,9 H 11 V 7 H 13 V 9 Z"),
        _ => null
    };
}

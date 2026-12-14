using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FluentIcons.Common;
using FluentIcons.Wpf;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 统一图标包与 UI 尺寸管理器：
/// 1. 驱动 5 套可选图标包（Fluent 线性 / Fluent 填充 / 多彩课堂 / 霓虹微光 / 极简几何）
/// 2. 联动工具栏文字大小（UiFontSize）、图标尺寸（UiIconSize）及按钮自适应防裁剪尺寸
/// </summary>
public static class IconPackManager
{
    public static string GetPackDisplayName(IconPackStyle pack) => pack switch
    {
        IconPackStyle.FluentRegular => "Fluent 线性",
        IconPackStyle.FluentFilled => "Fluent 填充",
        IconPackStyle.ColorfulClass => "多彩课堂",
        IconPackStyle.NeonGlow => "霓虹微光",
        IconPackStyle.MinimalMono => "极简几何",
        _ => "Fluent 线性"
    };

    /// <summary>
    /// 根据当前图标包解析 SymbolIcon 对应的 FluentIcons 变体
    /// </summary>
    public static IconVariant ResolveVariant(IconPackStyle pack) => pack switch
    {
        IconPackStyle.FluentFilled => IconVariant.Filled,
        IconPackStyle.ColorfulClass => IconVariant.Filled,
        IconPackStyle.NeonGlow => IconVariant.Filled,
        IconPackStyle.MinimalMono => IconVariant.Light,
        _ => IconVariant.Regular
    };

    /// <summary>
    /// 批量应用工具栏缩放、字体大小、图标尺寸与图标包样式到主界面各工具栏与侧翼
    /// </summary>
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

    private static void ApplyButtonRecursive(
        object element,
        double iconSize,
        double labelFontSize,
        Visibility labelVis,
        double btnMinW,
        double btnH,
        IconPackStyle pack)
    {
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
            {
                ApplyButtonRecursive(child, iconSize, labelFontSize, labelVis, btnMinW, btnH, pack);
            }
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
        int count = VisualTreeHelper.GetChildrenCount(parent);
        if (count == 0 && parent is Decorator dec && dec.Child != null)
        {
            ApplyTouchWingSizes(dec.Child, btnW, btnH, iconSize, pack);
            return;
        }
        if (count == 0 && parent is ContentControl cc && cc.Content is DependencyObject dep)
        {
            ApplyTouchWingSizes(dep, btnW, btnH, iconSize, pack);
            return;
        }
        if (count == 0 && parent is Panel panel)
        {
            foreach (UIElement child in panel.Children)
                ApplyTouchWingSizes(child, btnW, btnH, iconSize, pack);
            return;
        }

        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ButtonBase btn)
            {
                bool isDismiss = btn.ToolTip?.ToString()?.Contains("隐藏") == true;
                btn.Width = btnW;
                btn.Height = isDismiss ? Math.Max(28.0, btnH * 0.72) : btnH;
                ApplyIconStyleInSubtree(btn, isDismiss ? Math.Max(11.0, iconSize * 0.72) : iconSize, pack, forceDanger: false);
            }
            else
            {
                ApplyTouchWingSizes(child, btnW, btnH, iconSize, pack);
            }
        }
    }

    /// <summary>
    /// 仅向指定树内的 SymbolIcon 应用图标包样式（适用于设置页、弹窗图标预览等）
    /// </summary>
    public static void ApplyIconPackOnly(DependencyObject root, IconPackStyle pack, double? overrideIconSize = null)
    {
        ApplyIconStyleInSubtree(root, overrideIconSize, pack, forceDanger: false);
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
        if (node is SymbolIcon sym)
        {
            bool preserveDanger = forceDanger
                || sym.Symbol is Symbol.DismissCircle
                || (sym.Tag as string == "DangerIcon")
                || (sym.Foreground is SolidColorBrush sb && sb.Color == Color.FromRgb(0xEF, 0x44, 0x44) && sym.Tag as string != "PackColored");

            bool isCompactAuxIcon = sym.Symbol is Symbol.Dismiss && fontSize < iconSize;
            sym.FontSize = isCompactAuxIcon ? Math.Max(11.0, iconSize * 0.76) : iconSize;
            ApplyPackToSymbol(sym, pack, preserveDanger);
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
            foreach (UIElement child in p.Children)
                ApplyToSubtree(child, iconSize, fontSize, labelVis, pack, forceDanger, scaleTexts);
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
        if (node is SymbolIcon sym)
        {
            if (iconSize.HasValue)
                sym.FontSize = iconSize.Value;
            bool preserveDanger = forceDanger || sym.Symbol is Symbol.DismissCircle;
            ApplyPackToSymbol(sym, pack, preserveDanger);
            return;
        }

        if (node is Panel p)
        {
            foreach (UIElement child in p.Children)
                ApplyIconStyleInSubtree(child, iconSize, pack, forceDanger);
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

    private static void ApplyPackToSymbol(SymbolIcon sym, IconPackStyle pack, bool preserveDanger)
    {
        sym.IconVariant = ResolveVariant(pack);

        if (preserveDanger)
        {
            sym.Foreground = CreateFrozenBrush("#FFEF4444");
            sym.Effect = pack == IconPackStyle.NeonGlow
                ? CreateGlowEffect(Color.FromRgb(0xEF, 0x44, 0x44))
                : null;
            return;
        }

        switch (pack)
        {
            case IconPackStyle.ColorfulClass:
            {
                Color c = GetSemanticClassColor(sym.Symbol);
                sym.Tag = "PackColored";
                sym.Foreground = CreateFrozenBrush(c);
                sym.Effect = null;
                break;
            }
            case IconPackStyle.NeonGlow:
            {
                Color c = GetNeonGlowColor(sym.Symbol);
                sym.Tag = "PackColored";
                sym.Foreground = CreateFrozenBrush(c);
                sym.Effect = CreateGlowEffect(c);
                break;
            }
            default:
                if (sym.Tag as string == "PackColored")
                    sym.Tag = null;
                sym.ClearValue(Control.ForegroundProperty);
                sym.Effect = null;
                break;
        }
    }

    private static Color GetSemanticClassColor(Symbol symbol) => symbol switch
    {
        Symbol.Cursor => Color.FromRgb(0x02, 0x84, 0xC7),
        Symbol.InkingTool or Symbol.CalligraphyPen or Symbol.Pen => Color.FromRgb(0xEF, 0x44, 0x44),
        Symbol.Highlight => Color.FromRgb(0xF5, 0x9E, 0x0B),
        Symbol.Shapes => Color.FromRgb(0x63, 0x66, 0xF1),
        Symbol.Lasso => Color.FromRgb(0x8B, 0x5C, 0xF6),
        Symbol.Eraser => Color.FromRgb(0xEC, 0x48, 0x99),
        Symbol.Delete => Color.FromRgb(0xF9, 0x73, 0x16),
        Symbol.ArrowUndo or Symbol.ArrowRedo => Color.FromRgb(0x10, 0xB9, 0x81),
        Symbol.Whiteboard => Color.FromRgb(0x05, 0x96, 0x69),
        Symbol.SlideLayout or Symbol.Grid => Color.FromRgb(0x0E, 0xA5, 0xE9),
        Symbol.Apps or Symbol.Sparkle => Color.FromRgb(0xD9, 0x77, 0x06),
        Symbol.DocumentAdd or Symbol.DocumentMultiple => Color.FromRgb(0x3B, 0x82, 0xF6),
        Symbol.ArrowExportUp => Color.FromRgb(0x06, 0xB6, 0xD4),
        Symbol.Settings => Color.FromRgb(0x47, 0x55, 0x69),
        Symbol.ChevronLeft or Symbol.ChevronRight or Symbol.ArrowUp => Color.FromRgb(0x02, 0x84, 0xC7),
        Symbol.Target => Color.FromRgb(0xDC, 0x26, 0x26),
        _ => Color.FromRgb(0x3B, 0x82, 0xF6)
    };

    private static Color GetNeonGlowColor(Symbol symbol) => symbol switch
    {
        Symbol.Cursor => Color.FromRgb(0x38, 0xBD, 0xF8),
        Symbol.InkingTool or Symbol.CalligraphyPen or Symbol.Pen => Color.FromRgb(0xFB, 0x71, 0x85),
        Symbol.Highlight => Color.FromRgb(0xFA, 0xCC, 0x15),
        Symbol.Shapes => Color.FromRgb(0x81, 0x8C, 0xF8),
        Symbol.Lasso => Color.FromRgb(0xC0, 0x84, 0xFC),
        Symbol.Eraser => Color.FromRgb(0xF4, 0x72, 0xB6),
        Symbol.Delete => Color.FromRgb(0xFB, 0x92, 0x3C),
        Symbol.ArrowUndo or Symbol.ArrowRedo => Color.FromRgb(0x34, 0xD3, 0x99),
        Symbol.Whiteboard => Color.FromRgb(0x2D, 0xD4, 0xBF),
        Symbol.SlideLayout or Symbol.Grid => Color.FromRgb(0x22, 0xD3, 0xEE),
        Symbol.Apps or Symbol.Sparkle => Color.FromRgb(0xFB, 0xBF, 0x24),
        Symbol.DocumentAdd or Symbol.DocumentMultiple or Symbol.ArrowExportUp => Color.FromRgb(0x60, 0xA5, 0xFA),
        Symbol.Settings => Color.FromRgb(0xA5, 0xB4, 0xFC),
        _ => Color.FromRgb(0x38, 0xBD, 0xF8)
    };

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        return CreateFrozenBrush(c);
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static DropShadowEffect CreateGlowEffect(Color c)
    {
        var eff = new DropShadowEffect
        {
            Color = c,
            BlurRadius = 9,
            ShadowDepth = 0,
            Opacity = 0.72,
            RenderingBias = RenderingBias.Performance
        };
        eff.Freeze();
        return eff;
    }
}

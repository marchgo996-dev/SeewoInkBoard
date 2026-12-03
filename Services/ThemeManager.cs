using System.Windows;
using System.Windows.Media;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

/// <summary>
/// 全局统一主题管理器：一次切换同步更新底栏、所有弹出面板、设置中心、选色板、函数绘图、倒计时与随机点名界面！
/// </summary>
public static class ThemeManager
{
    public static void Apply(ToolbarTheme theme)
    {
        var res = Application.Current?.Resources;
        if (res == null) return;

        switch (theme)
        {
            case ToolbarTheme.ObsidianGlass:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(242, 28, 32, 42),
                    dockBottom: Color.FromArgb(236, 18, 21, 28),
                    panelTop: Color.FromArgb(248, 30, 34, 46),
                    panelBottom: Color.FromArgb(245, 20, 23, 32),
                    border: Color.FromArgb(54, 255, 255, 255),
                    text: Color.FromRgb(243, 244, 246),
                    muted: Color.FromRgb(156, 163, 175),
                    accent: Color.FromRgb(56, 189, 248),
                    accentEnd: Color.FromRgb(37, 99, 235),
                    hoverBg: Color.FromArgb(30, 255, 255, 255),
                    activeBg: Color.FromArgb(44, 56, 189, 248),
                    divider: Color.FromArgb(40, 255, 255, 255),
                    cardBg: Color.FromArgb(22, 255, 255, 255),
                    cardBorder: Color.FromArgb(34, 255, 255, 255),
                    sidebarBg: Color.FromArgb(18, 255, 255, 255),
                    inputBg: Color.FromArgb(28, 255, 255, 255),
                    pillBg: Color.FromArgb(36, 255, 255, 255));
                break;

            case ToolbarTheme.MacFrosted:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(248, 255, 255, 255),
                    dockBottom: Color.FromArgb(240, 244, 246, 250),
                    panelTop: Color.FromArgb(250, 255, 255, 255),
                    panelBottom: Color.FromArgb(246, 242, 245, 249),
                    border: Color.FromArgb(215, 203, 213, 225),
                    text: Color.FromRgb(15, 23, 42),
                    muted: Color.FromRgb(100, 116, 139),
                    accent: Color.FromRgb(0, 122, 255),
                    accentEnd: Color.FromRgb(37, 99, 235),
                    hoverBg: Color.FromArgb(18, 15, 23, 42),
                    activeBg: Color.FromArgb(28, 0, 122, 255),
                    divider: Color.FromArgb(34, 15, 23, 42),
                    cardBg: Color.FromArgb(230, 255, 255, 255),
                    cardBorder: Color.FromArgb(180, 226, 232, 240),
                    sidebarBg: Color.FromArgb(150, 241, 245, 249),
                    inputBg: Color.FromArgb(255, 255, 255, 255),
                    pillBg: Color.FromArgb(22, 15, 23, 42));
                break;

            case ToolbarTheme.ChalkboardEmerald:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(244, 20, 52, 43),
                    dockBottom: Color.FromArgb(238, 13, 38, 31),
                    panelTop: Color.FromArgb(248, 22, 56, 46),
                    panelBottom: Color.FromArgb(245, 14, 40, 33),
                    border: Color.FromArgb(66, 110, 231, 183),
                    text: Color.FromRgb(236, 253, 245),
                    muted: Color.FromRgb(167, 243, 208),
                    accent: Color.FromRgb(52, 211, 153),
                    accentEnd: Color.FromRgb(16, 185, 129),
                    hoverBg: Color.FromArgb(28, 255, 255, 255),
                    activeBg: Color.FromArgb(46, 52, 211, 153),
                    divider: Color.FromArgb(46, 167, 243, 208),
                    cardBg: Color.FromArgb(26, 255, 255, 255),
                    cardBorder: Color.FromArgb(44, 110, 231, 183),
                    sidebarBg: Color.FromArgb(22, 0, 0, 0),
                    inputBg: Color.FromArgb(30, 255, 255, 255),
                    pillBg: Color.FromArgb(38, 255, 255, 255));
                break;

            default: // ArtistryLight
                ApplyPalette(res,
                    dockTop: Color.FromArgb(250, 255, 255, 255),
                    dockBottom: Color.FromArgb(242, 238, 242, 247),
                    panelTop: Color.FromArgb(250, 255, 255, 255),
                    panelBottom: Color.FromArgb(246, 241, 245, 249),
                    border: Color.FromArgb(224, 203, 213, 225),
                    text: Color.FromRgb(30, 41, 59),
                    muted: Color.FromRgb(100, 116, 139),
                    accent: Color.FromRgb(37, 99, 235),
                    accentEnd: Color.FromRgb(29, 78, 216),
                    hoverBg: Color.FromArgb(20, 15, 23, 42),
                    activeBg: Color.FromArgb(28, 37, 99, 235),
                    divider: Color.FromArgb(36, 15, 23, 42),
                    cardBg: Color.FromArgb(235, 255, 255, 255),
                    cardBorder: Color.FromArgb(190, 226, 232, 240),
                    sidebarBg: Color.FromArgb(165, 241, 245, 249),
                    inputBg: Color.FromArgb(255, 255, 255, 255),
                    pillBg: Color.FromArgb(20, 15, 23, 42));
                break;
        }
    }

    private static void ApplyPalette(
        ResourceDictionary res,
        Color dockTop, Color dockBottom,
        Color panelTop, Color panelBottom,
        Color border, Color text, Color muted,
        Color accent, Color accentEnd,
        Color hoverBg, Color activeBg, Color divider,
        Color cardBg, Color cardBorder, Color sidebarBg,
        Color inputBg, Color pillBg)
    {
        var dockBrush = new LinearGradientBrush(dockTop, dockBottom, 90);
        var panelBrush = new LinearGradientBrush(panelTop, panelBottom, 90);
        var accentGrad = new LinearGradientBrush(accent, accentEnd, 45);

        res["DockBgBrush"] = dockBrush;
        res["PanelBgBrush"] = panelBrush;
        res["DockBorderBrush"] = new SolidColorBrush(border);
        res["TextPrimaryBrush"] = new SolidColorBrush(text);
        res["TextMutedBrush"] = new SolidColorBrush(muted);
        res["AccentBrush"] = new SolidColorBrush(accent);
        res["AccentGradientBrush"] = accentGrad;
        res["CardBgBrush"] = new SolidColorBrush(cardBg);
        res["CardBorderBrush"] = new SolidColorBrush(cardBorder);
        res["SidebarBgBrush"] = new SolidColorBrush(sidebarBg);
        res["InputBgBrush"] = new SolidColorBrush(inputBg);
        res["PillBgBrush"] = new SolidColorBrush(pillBg);

        // 同步 ICA 底栏专用资源键
        res["IcaDockBgBrush"] = dockBrush;
        res["IcaDockBorderBrush"] = new SolidColorBrush(border);
        res["IcaTextBrush"] = new SolidColorBrush(text);
        res["IcaMutedBrush"] = new SolidColorBrush(muted);
        res["IcaAccentBrush"] = new SolidColorBrush(accent);
        res["IcaHoverBgBrush"] = new SolidColorBrush(hoverBg);
        res["IcaActiveBgBrush"] = new SolidColorBrush(activeBg);
        res["IcaDividerBrush"] = new SolidColorBrush(divider);
    }
}

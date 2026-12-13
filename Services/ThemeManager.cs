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

            case ToolbarTheme.WarmPaper:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(250, 253, 248, 238),
                    dockBottom: Color.FromArgb(244, 245, 236, 220),
                    panelTop: Color.FromArgb(252, 253, 248, 238),
                    panelBottom: Color.FromArgb(248, 244, 234, 216),
                    border: Color.FromArgb(215, 214, 198, 174),
                    text: Color.FromRgb(54, 42, 30),
                    muted: Color.FromRgb(125, 106, 86),
                    accent: Color.FromRgb(194, 102, 34),
                    accentEnd: Color.FromRgb(164, 78, 20),
                    hoverBg: Color.FromArgb(18, 54, 42, 30),
                    activeBg: Color.FromArgb(28, 194, 102, 34),
                    divider: Color.FromArgb(34, 54, 42, 30),
                    cardBg: Color.FromArgb(236, 255, 252, 246),
                    cardBorder: Color.FromArgb(185, 224, 210, 188),
                    sidebarBg: Color.FromArgb(160, 240, 230, 212),
                    inputBg: Color.FromArgb(255, 255, 252, 246),
                    pillBg: Color.FromArgb(20, 54, 42, 30));
                break;

            case ToolbarTheme.NordicBlue:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(246, 22, 35, 54),
                    dockBottom: Color.FromArgb(240, 15, 25, 42),
                    panelTop: Color.FromArgb(248, 24, 38, 58),
                    panelBottom: Color.FromArgb(245, 16, 27, 44),
                    border: Color.FromArgb(72, 125, 211, 252),
                    text: Color.FromRgb(240, 249, 255),
                    muted: Color.FromRgb(148, 184, 212),
                    accent: Color.FromRgb(56, 189, 248),
                    accentEnd: Color.FromRgb(14, 165, 233),
                    hoverBg: Color.FromArgb(26, 255, 255, 255),
                    activeBg: Color.FromArgb(42, 56, 189, 248),
                    divider: Color.FromArgb(44, 148, 184, 212),
                    cardBg: Color.FromArgb(24, 255, 255, 255),
                    cardBorder: Color.FromArgb(46, 125, 211, 252),
                    sidebarBg: Color.FromArgb(28, 0, 0, 0),
                    inputBg: Color.FromArgb(30, 255, 255, 255),
                    pillBg: Color.FromArgb(34, 255, 255, 255));
                break;

            case ToolbarTheme.SakuraBlush:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(250, 255, 245, 248),
                    dockBottom: Color.FromArgb(244, 252, 234, 240),
                    panelTop: Color.FromArgb(252, 255, 245, 248),
                    panelBottom: Color.FromArgb(248, 251, 233, 240),
                    border: Color.FromArgb(215, 244, 198, 214),
                    text: Color.FromRgb(59, 28, 42),
                    muted: Color.FromRgb(144, 98, 118),
                    accent: Color.FromRgb(225, 76, 128),
                    accentEnd: Color.FromRgb(190, 48, 102),
                    hoverBg: Color.FromArgb(18, 190, 48, 102),
                    activeBg: Color.FromArgb(28, 225, 76, 128),
                    divider: Color.FromArgb(34, 144, 98, 118),
                    cardBg: Color.FromArgb(240, 255, 250, 252),
                    cardBorder: Color.FromArgb(190, 246, 208, 222),
                    sidebarBg: Color.FromArgb(160, 250, 228, 237),
                    inputBg: Color.FromArgb(255, 255, 252, 253),
                    pillBg: Color.FromArgb(20, 144, 98, 118));
                break;

            case ToolbarTheme.MidnightViolet:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(246, 30, 24, 52),
                    dockBottom: Color.FromArgb(240, 20, 16, 38),
                    panelTop: Color.FromArgb(248, 32, 26, 56),
                    panelBottom: Color.FromArgb(245, 21, 17, 40),
                    border: Color.FromArgb(72, 192, 132, 252),
                    text: Color.FromRgb(245, 243, 255),
                    muted: Color.FromRgb(178, 164, 214),
                    accent: Color.FromRgb(168, 85, 247),
                    accentEnd: Color.FromRgb(126, 34, 206),
                    hoverBg: Color.FromArgb(26, 255, 255, 255),
                    activeBg: Color.FromArgb(46, 168, 85, 247),
                    divider: Color.FromArgb(44, 178, 164, 214),
                    cardBg: Color.FromArgb(24, 255, 255, 255),
                    cardBorder: Color.FromArgb(46, 192, 132, 252),
                    sidebarBg: Color.FromArgb(28, 0, 0, 0),
                    inputBg: Color.FromArgb(30, 255, 255, 255),
                    pillBg: Color.FromArgb(34, 255, 255, 255));
                break;

            case ToolbarTheme.SeewoCyan:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(250, 246, 253, 255),
                    dockBottom: Color.FromArgb(242, 232, 246, 250),
                    panelTop: Color.FromArgb(252, 248, 253, 255),
                    panelBottom: Color.FromArgb(246, 236, 248, 252),
                    border: Color.FromArgb(210, 165, 218, 232),
                    text: Color.FromRgb(15, 38, 52),
                    muted: Color.FromRgb(78, 118, 136),
                    accent: Color.FromRgb(8, 145, 178),
                    accentEnd: Color.FromRgb(2, 132, 199),
                    hoverBg: Color.FromArgb(18, 8, 145, 178),
                    activeBg: Color.FromArgb(30, 8, 145, 178),
                    divider: Color.FromArgb(36, 15, 38, 52),
                    cardBg: Color.FromArgb(242, 255, 255, 255),
                    cardBorder: Color.FromArgb(190, 198, 232, 242),
                    sidebarBg: Color.FromArgb(170, 228, 244, 250),
                    inputBg: Color.FromArgb(255, 255, 255, 255),
                    pillBg: Color.FromArgb(20, 8, 145, 178));
                break;

            case ToolbarTheme.ObsidianGold:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(246, 26, 28, 36),
                    dockBottom: Color.FromArgb(240, 16, 18, 24),
                    panelTop: Color.FromArgb(250, 28, 30, 38),
                    panelBottom: Color.FromArgb(246, 18, 20, 26),
                    border: Color.FromArgb(72, 245, 158, 11),
                    text: Color.FromRgb(250, 247, 240),
                    muted: Color.FromRgb(186, 174, 154),
                    accent: Color.FromRgb(245, 158, 11),
                    accentEnd: Color.FromRgb(217, 119, 6),
                    hoverBg: Color.FromArgb(26, 255, 255, 255),
                    activeBg: Color.FromArgb(46, 245, 158, 11),
                    divider: Color.FromArgb(42, 245, 158, 11),
                    cardBg: Color.FromArgb(22, 255, 255, 255),
                    cardBorder: Color.FromArgb(44, 245, 158, 11),
                    sidebarBg: Color.FromArgb(30, 0, 0, 0),
                    inputBg: Color.FromArgb(28, 255, 255, 255),
                    pillBg: Color.FromArgb(34, 255, 255, 255));
                break;

            case ToolbarTheme.LiquidCrystal:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(242, 248, 251, 255),
                    dockBottom: Color.FromArgb(228, 232, 241, 254),
                    panelTop: Color.FromArgb(248, 250, 252, 255),
                    panelBottom: Color.FromArgb(238, 236, 244, 255),
                    border: Color.FromArgb(220, 203, 219, 242),
                    text: Color.FromRgb(15, 23, 42),
                    muted: Color.FromRgb(82, 102, 128),
                    accent: Color.FromRgb(0, 122, 255),
                    accentEnd: Color.FromRgb(37, 99, 235),
                    hoverBg: Color.FromArgb(22, 0, 122, 255),
                    activeBg: Color.FromArgb(34, 0, 122, 255),
                    divider: Color.FromArgb(36, 15, 23, 42),
                    cardBg: Color.FromArgb(215, 255, 255, 255),
                    cardBorder: Color.FromArgb(210, 214, 226, 244),
                    sidebarBg: Color.FromArgb(165, 236, 244, 255),
                    inputBg: Color.FromArgb(235, 255, 255, 255),
                    pillBg: Color.FromArgb(22, 15, 23, 42));
                break;

            case ToolbarTheme.LiquidObsidian:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(238, 24, 29, 42),
                    dockBottom: Color.FromArgb(224, 15, 19, 29),
                    panelTop: Color.FromArgb(244, 26, 32, 46),
                    panelBottom: Color.FromArgb(234, 16, 20, 31),
                    border: Color.FromArgb(88, 186, 212, 245),
                    text: Color.FromRgb(241, 245, 249),
                    muted: Color.FromRgb(148, 163, 184),
                    accent: Color.FromRgb(56, 189, 248),
                    accentEnd: Color.FromRgb(2, 132, 199),
                    hoverBg: Color.FromArgb(32, 255, 255, 255),
                    activeBg: Color.FromArgb(46, 56, 189, 248),
                    divider: Color.FromArgb(48, 255, 255, 255),
                    cardBg: Color.FromArgb(28, 255, 255, 255),
                    cardBorder: Color.FromArgb(52, 255, 255, 255),
                    sidebarBg: Color.FromArgb(38, 0, 0, 0),
                    inputBg: Color.FromArgb(32, 255, 255, 255),
                    pillBg: Color.FromArgb(36, 255, 255, 255));
                break;

            case ToolbarTheme.LiquidAurora:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(238, 16, 44, 45),
                    dockBottom: Color.FromArgb(224, 10, 31, 34),
                    panelTop: Color.FromArgb(244, 18, 49, 49),
                    panelBottom: Color.FromArgb(234, 11, 34, 37),
                    border: Color.FromArgb(105, 94, 234, 212),
                    text: Color.FromRgb(240, 253, 250),
                    muted: Color.FromRgb(153, 246, 228),
                    accent: Color.FromRgb(45, 212, 191),
                    accentEnd: Color.FromRgb(13, 148, 136),
                    hoverBg: Color.FromArgb(30, 94, 234, 212),
                    activeBg: Color.FromArgb(46, 45, 212, 191),
                    divider: Color.FromArgb(48, 94, 234, 212),
                    cardBg: Color.FromArgb(24, 255, 255, 255),
                    cardBorder: Color.FromArgb(56, 94, 234, 212),
                    sidebarBg: Color.FromArgb(36, 0, 0, 0),
                    inputBg: Color.FromArgb(30, 255, 255, 255),
                    pillBg: Color.FromArgb(36, 255, 255, 255));
                break;

            case ToolbarTheme.LiquidSunset:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(242, 255, 245, 247),
                    dockBottom: Color.FromArgb(228, 252, 229, 237),
                    panelTop: Color.FromArgb(248, 255, 247, 249),
                    panelBottom: Color.FromArgb(238, 252, 234, 240),
                    border: Color.FromArgb(220, 246, 195, 211),
                    text: Color.FromRgb(64, 24, 38),
                    muted: Color.FromRgb(142, 86, 106),
                    accent: Color.FromRgb(244, 63, 94),
                    accentEnd: Color.FromRgb(225, 29, 72),
                    hoverBg: Color.FromArgb(22, 244, 63, 94),
                    activeBg: Color.FromArgb(34, 244, 63, 94),
                    divider: Color.FromArgb(36, 64, 24, 38),
                    cardBg: Color.FromArgb(215, 255, 255, 255),
                    cardBorder: Color.FromArgb(210, 248, 210, 222),
                    sidebarBg: Color.FromArgb(165, 253, 232, 240),
                    inputBg: Color.FromArgb(235, 255, 255, 255),
                    pillBg: Color.FromArgb(22, 64, 24, 38));
                break;

            case ToolbarTheme.LiquidNebula:
                ApplyPalette(res,
                    dockTop: Color.FromArgb(238, 30, 24, 56),
                    dockBottom: Color.FromArgb(224, 18, 14, 39),
                    panelTop: Color.FromArgb(244, 34, 27, 62),
                    panelBottom: Color.FromArgb(234, 20, 16, 43),
                    border: Color.FromArgb(105, 196, 181, 253),
                    text: Color.FromRgb(245, 243, 255),
                    muted: Color.FromRgb(196, 181, 253),
                    accent: Color.FromRgb(168, 85, 247),
                    accentEnd: Color.FromRgb(124, 58, 237),
                    hoverBg: Color.FromArgb(30, 196, 181, 253),
                    activeBg: Color.FromArgb(46, 168, 85, 247),
                    divider: Color.FromArgb(48, 196, 181, 253),
                    cardBg: Color.FromArgb(24, 255, 255, 255),
                    cardBorder: Color.FromArgb(56, 196, 181, 253),
                    sidebarBg: Color.FromArgb(36, 0, 0, 0),
                    inputBg: Color.FromArgb(30, 255, 255, 255),
                    pillBg: Color.FromArgb(36, 255, 255, 255));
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
        res["ButtonHoverBrush"] = new SolidColorBrush(hoverBg);

        // 同步底栏专用资源键
        res["IcaDockBgBrush"] = dockBrush;
        res["IcaDockBorderBrush"] = new SolidColorBrush(border);
        res["IcaTextBrush"] = new SolidColorBrush(text);
        res["IcaMutedBrush"] = new SolidColorBrush(muted);
        res["IcaAccentBrush"] = new SolidColorBrush(accent);
        res["IcaHoverBgBrush"] = new SolidColorBrush(hoverBg);
        res["IcaActiveBgBrush"] = new SolidColorBrush(activeBg);
        res["IcaDividerBrush"] = new SolidColorBrush(divider);

        // 主题自适应阴影深度：浅色主题清透克制，暗色主题沉稳有层次
        double luma = 0.299 * panelTop.R + 0.587 * panelTop.G + 0.114 * panelTop.B;
        bool isLight = luma > 150;
        res["AmbientShadowOpacity"] = isLight ? 0.13 : 0.36;
        res["DockHighlightRimBrush"] = new SolidColorBrush(
            isLight ? Color.FromArgb(170, 255, 255, 255) : Color.FromArgb(36, 255, 255, 255));

        // 液态玻璃浮动条（支持随 10 套明暗主题自动切换高透光/暗晶玻璃质感）
        res["LiquidGlassBgBrush"] = isLight
            ? new LinearGradientBrush(
                Color.FromArgb(204, 255, 255, 255),
                Color.FromArgb(178, dockBottom.R, dockBottom.G, dockBottom.B),
                45)
            : new LinearGradientBrush(
                Color.FromArgb(196, dockTop.R, dockTop.G, dockTop.B),
                Color.FromArgb(172, dockBottom.R, dockBottom.G, dockBottom.B),
                45);
        res["LiquidGlassSheenBrush"] = new LinearGradientBrush(
            isLight ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(42, 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255),
            90);
        res["LiquidGlassBorderBrush"] = new SolidColorBrush(
            isLight ? Color.FromArgb(200, 255, 255, 255) : Color.FromArgb(92, 255, 255, 255));

        // 展台/传屏/PDF/A4 周边衬底色：严格跟随主题色，消除生硬黑边
        Color backdrop = Color.FromRgb(
            (byte)Math.Clamp(panelBottom.R * 0.94 + accent.R * 0.06, 0, 255),
            (byte)Math.Clamp(panelBottom.G * 0.94 + accent.G * 0.06, 0, 255),
            (byte)Math.Clamp(panelBottom.B * 0.94 + accent.B * 0.06, 0, 255));
        res["MediaBackdropBrush"] = new SolidColorBrush(backdrop);
    }

    /// <summary>
    /// 将当前桌面端主题转换为手机扫码网页可直接使用的 JSON CSS 变量配色
    /// </summary>
    public static string GetMobileThemeJson(ToolbarTheme theme) => theme switch
    {
        ToolbarTheme.ArtistryLight =>
            """{"name":"ArtistryLight","bar":"#f8fafc","surface":"#ffffff","btn":"#f1f5f9","border":"#cbd5e1","text":"#0f172a","muted":"#64748b","accent":"#2563eb","accentText":"#ffffff"}""",
        ToolbarTheme.MacFrosted =>
            """{"name":"MacFrosted","bar":"#f4f6fa","surface":"#ffffff","btn":"#eef2f7","border":"#d1d9e6","text":"#0f172a","muted":"#64748b","accent":"#007aff","accentText":"#ffffff"}""",
        ToolbarTheme.ChalkboardEmerald =>
            """{"name":"ChalkboardEmerald","bar":"#0d261f","surface":"#123229","btn":"#184237","border":"#2a5c4c","text":"#ecfdf5","muted":"#a7f3d0","accent":"#10b981","accentText":"#052e16"}""",
        ToolbarTheme.WarmPaper =>
            """{"name":"WarmPaper","bar":"#f5ecdc","surface":"#fdf8ee","btn":"#efe4cf","border":"#d6c6ae","text":"#362a1e","muted":"#7d6a56","accent":"#c26622","accentText":"#ffffff"}""",
        ToolbarTheme.NordicBlue =>
            """{"name":"NordicBlue","bar":"#0f192a","surface":"#162336","btn":"#1e304a","border":"#2b466b","text":"#f0f9ff","muted":"#94b8d4","accent":"#0ea5e9","accentText":"#ffffff"}""",
        ToolbarTheme.SakuraBlush =>
            """{"name":"SakuraBlush","bar":"#fceaf0","surface":"#fff5f8","btn":"#f8dce6","border":"#f0bfd0","text":"#3b1c2a","muted":"#906276","accent":"#e14c80","accentText":"#ffffff"}""",
        ToolbarTheme.MidnightViolet =>
            """{"name":"MidnightViolet","bar":"#141026","surface":"#1e1834","btn":"#2a2248","border":"#42346e","text":"#f5f3ff","muted":"#b2a4d6","accent":"#a855f7","accentText":"#ffffff"}""",
        ToolbarTheme.SeewoCyan =>
            """{"name":"SeewoCyan","bar":"#e8f6fa","surface":"#ffffff","btn":"#dff2f8","border":"#a5dae8","text":"#0f2634","muted":"#4e7688","accent":"#0891b2","accentText":"#ffffff"}""",
        ToolbarTheme.ObsidianGold =>
            """{"name":"ObsidianGold","bar":"#101218","surface":"#1a1c24","btn":"#242732","border":"#4d3914","text":"#faf7f0","muted":"#baae9a","accent":"#f59e0b","accentText":"#101218"}""",
        ToolbarTheme.LiquidCrystal =>
            """{"name":"LiquidCrystal","bar":"#eef5ff","surface":"#ffffff","btn":"#e8f1fe","border":"#c7daf8","text":"#0f172a","muted":"#526680","accent":"#007aff","accentText":"#ffffff"}""",
        ToolbarTheme.LiquidObsidian =>
            """{"name":"LiquidObsidian","bar":"#0d1119","surface":"#161b26","btn":"#1f2736","border":"#334155","text":"#f1f5f9","muted":"#94a3b8","accent":"#38bdf8","accentText":"#082f49"}""",
        ToolbarTheme.LiquidAurora =>
            """{"name":"LiquidAurora","bar":"#091d20","surface":"#0f2929","btn":"#163838","border":"#1f5752","text":"#f0fdfa","muted":"#99f6e4","accent":"#2dd4bf","accentText":"#042f2e"}""",
        ToolbarTheme.LiquidSunset =>
            """{"name":"LiquidSunset","bar":"#fce7ee","surface":"#fff5f7","btn":"#fadbe5","border":"#f6c3d3","text":"#401826","muted":"#8e566a","accent":"#f43f5e","accentText":"#ffffff"}""",
        ToolbarTheme.LiquidNebula =>
            """{"name":"LiquidNebula","bar":"#110d24","surface":"#1c1634","btn":"#281f49","border":"#443578","text":"#f5f3ff","muted":"#c4b5fd","accent":"#a855f7","accentText":"#ffffff"}""",
        _ => // ObsidianGlass
            """{"name":"ObsidianGlass","bar":"#0c0d0f","surface":"#111214","btn":"#18191c","border":"#27272a","text":"#f4f4f5","muted":"#a1a1aa","accent":"#2563eb","accentText":"#ffffff"}"""
    };
}

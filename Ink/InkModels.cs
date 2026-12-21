using System.Windows;
using System.Windows.Media;

namespace SeewoInkBoard.Ink;

public enum ToolMode
{
    Cursor,
    Pen,
    AutoShape,
    Lasso,
    Eraser,
    ShapeLine,
    ShapeDashedLine,
    ShapeArrow,
    ShapeDoubleArrow,
    ShapeRect,
    ShapeRoundedRect,
    ShapeEllipse,
    ShapeCenterCircle,
    ShapeThreePointCircle,
    ShapeTriangle,
    ShapeRightTriangle,
    ShapeDiamond,
    ShapeStar,
    ShapeAxes,
    ShapeCuboid,
    ShapeCylinder,
    ShapeCone,
    ShapeSphere,
    CustomFunction,
    RecognizedPolygon,
    RecognizedPolyline,
    RecognizedParabola,
    RecognizedArc,
    RecognizedCurve,
    StickerImage
}

public enum PenStyle
{
    SeewoCalligraphy,
    Ballpoint,
    Highlighter,
    Tape,
    Laser
}

public enum CalligraphyStrokeEngine
{
    /// <summary>流光灵动（移植自激光笔顺滑笔锋，自然轻入、丝滑圆润收锋，默认）</summary>
    LaserFluid,
    /// <summary>新版楷行（42°斜切、点画/短横竖塑形与急折顿笔）</summary>
    NewKaiti,
    /// <summary>原版笔迹（经典圆润封帽笔迹）</summary>
    Legacy
}

public enum PenThicknessMode
{
    /// <summary>相对笔粗：按屏幕视觉比例恒定，缩放画布后新写笔迹在屏幕上粗细一致</summary>
    RelativeToScreen,
    /// <summary>绝对笔粗：按画布逻辑像素固定，与缩放倍率无关</summary>
    AbsoluteCanvas
}

public enum EraserMode
{
    /// <summary>精准矢量切分擦除</summary>
    VectorSplit,
    /// <summary>整笔擦除</summary>
    WholeStroke
}

public enum EraserShape
{
    /// <summary>经典圆形橡皮</summary>
    Circle,
    /// <summary>希沃风竖向圆角长方形板擦（自动适配当前主题）</summary>
    Rectangle
}

public enum LaserMode
{
    /// <summary>拖尾自动淡出</summary>
    Trail,
    /// <summary>点状激光指示</summary>
    Dot
}

public enum IconPackStyle
{
    /// <summary>Fluent 线性轮廓（微软经典线条图标）</summary>
    FluentRegular,
    /// <summary>Fluent 实心填充（微软实心高对比图标）</summary>
    FluentFilled,
    /// <summary>Lucide 圆润极简（纯矢量圆头线稿图标）</summary>
    LucideRounded,
    /// <summary>Phosphor 双层质感（浅底填充 + 粗线轮廓双层图标）</summary>
    PhosphorDuotone,
    /// <summary>Material 硬朗几何（方正几何实心轮廓图标）</summary>
    MaterialSharp
}

public enum DockSnapMode
{
    BottomCenter,
    BottomLeft,
    BottomRight,
    Manual
}

public enum MediaToolbarLayoutMode
{
    /// <summary>左右两边各一个竖向侧栏</summary>
    BothSides,
    /// <summary>底部一个控制条 + 左侧一个竖向侧栏</summary>
    BottomAndLeft,
    /// <summary>仅左侧一个竖向侧栏</summary>
    LeftOnly
}

public enum TouchWingPlacementMode
{
    /// <summary>不加随手触控侧翼</summary>
    None,
    /// <summary>仅左侧一个随手触控翼栏</summary>
    LeftOnly,
    /// <summary>仅右侧一个随手触控翼栏</summary>
    RightOnly,
    /// <summary>左右双侧触控翼栏</summary>
    Both
}

public enum ToolbarTheme
{
    ArtistryLight,
    ObsidianGlass,
    MacFrosted,
    ChalkboardEmerald,
    WarmPaper,
    NordicBlue,
    SakuraBlush,
    MidnightViolet,
    SeewoCyan,
    ObsidianGold,
    LiquidCrystal,
    LiquidObsidian,
    LiquidAurora,
    LiquidSunset,
    LiquidNebula
}

public enum AxesTickMode
{
    None,
    UnitOnly,
    UnitAndKey,
    AllTicks
}

public enum WhiteboardPanMode
{
    TwoFingerPan,
    ScrollDownOnly,
    Disabled
}

public enum StartupMode
{
    ScreenAnnotation,
    Whiteboard,
    ScreenCursor
}

public enum WhiteboardGridStyle
{
    None,
    Grid,
    Dot,
    Ruled,
    Cross,
    TianZiGe,
    MiZiGe,
    FourLineThreeGrid,
    MusicStaff
}

public enum MediaFitMode
{
    Uniform,
    UniformToFill
}

public enum PhoneCastStreamMode
{
    H264WebCodecs,
    WebRtcDirect,
    JpegAdaptive
}

public enum PaperTemplate
{
    FreeCanvas,
    A4Portrait,
    A4Landscape,
    A4RuledPortrait,
    A4GridPortrait,
    A4RuledLandscape,
    A4GridLandscape
}

/// <summary>
/// 参考 seewo-ink-test.html 扩展的笔迹与去抖参数配置
/// </summary>
public sealed class BrushCurveConfig
{
    /// <summary>启用速度模拟压感</summary>
    public bool EnableVelocityPressure { get; set; } = true;

    /// <summary>画笔稳定性 0 ~ 100%（连续调节采样去抖 + 速度/轨迹平滑权重）</summary>
    public double StabilityPercent { get; set; } = 33.0;

    /// <summary>拉普拉斯去抖轮数 (0 ~ 6，默认 2；随 StabilityPercent 同步)</summary>
    public int DebouncePasses { get; set; } = 2;

    /// <summary>最小采样间距去抖阈值 px (1.0 ~ 8.0，默认 3.2)</summary>
    public double MinSampleDistance { get; set; } = 3.2;

    /// <summary>左右轮廓边界平滑轮数 (0 ~ 4，默认 2)</summary>
    public int OutlineSmoothPasses { get; set; } = 2;

    /// <summary>高速书写时的最细宽度比例 (0.15 ~ 0.85)</summary>
    public double MinWidthRatio { get; set; } = 0.50;

    /// <summary>低速顿笔时的最粗宽度比例 (0.95 ~ 1.50)</summary>
    public double MaxWidthRatio { get; set; } = 1.15;

    /// <summary>速度压感敏感度 (0.4 ~ 2.5)</summary>
    public double VelocitySensitivity { get; set; } = 1.05;

    /// <summary>速度响应幂次 Gamma (0.4 ~ 2.0)</summary>
    public double CurveGamma { get; set; } = 1.12;

    /// <summary>收笔笔锋锐度 (0.0 ~ 0.96，越大收笔越细尖)</summary>
    public double EndTaperStrength { get; set; } = 0.86;

    /// <summary>收笔笔锋占比长度 (0.10 ~ 0.45)</summary>
    public double EndTaperLengthRatio { get; set; } = 0.24;

    private CalligraphyStrokeEngine _strokeEngine = CalligraphyStrokeEngine.LaserFluid;

    /// <summary>钢笔笔迹引擎：流光灵动（默认，移植自激光笔）/ 新版楷行 / 原版笔迹</summary>
    public CalligraphyStrokeEngine StrokeEngine
    {
        get => _strokeEngine;
        set => _strokeEngine = Enum.IsDefined(value) ? value : CalligraphyStrokeEngine.LaserFluid;
    }

    /// <summary>兼容旧版配置文件的只读/迁移属性</summary>
    public bool UseLegacyStrokeEngine
    {
        get => _strokeEngine == CalligraphyStrokeEngine.Legacy;
        set
        {
            if (value)
                _strokeEngine = CalligraphyStrokeEngine.Legacy;
        }
    }

    public BrushCurveConfig Clone() => new()
    {
        EnableVelocityPressure = EnableVelocityPressure,
        StabilityPercent = StabilityPercent,
        DebouncePasses = DebouncePasses,
        MinSampleDistance = MinSampleDistance,
        OutlineSmoothPasses = OutlineSmoothPasses,
        MinWidthRatio = MinWidthRatio,
        MaxWidthRatio = MaxWidthRatio,
        VelocitySensitivity = VelocitySensitivity,
        CurveGamma = CurveGamma,
        EndTaperStrength = EndTaperStrength,
        EndTaperLengthRatio = EndTaperLengthRatio,
        StrokeEngine = StrokeEngine
    };

    /// <summary>日常板书：粗细变化克制、收笔短促利落、清晰易读</summary>
    public static BrushCurveConfig BalancedBoard() => new()
    {
        EnableVelocityPressure = true,
        StabilityPercent = 34.0,
        DebouncePasses = 2,
        MinSampleDistance = 3.0,
        OutlineSmoothPasses = 2,
        MinWidthRatio = 0.72,
        MaxWidthRatio = 1.06,
        VelocitySensitivity = 0.70,
        CurveGamma = 1.10,
        EndTaperStrength = 0.78,
        EndTaperLengthRatio = 0.18
    };

    public static BrushCurveConfig SeewoClassic() => new()
    {
        EnableVelocityPressure = true,
        StabilityPercent = 33.0,
        DebouncePasses = 2,
        MinSampleDistance = 3.2,
        OutlineSmoothPasses = 2,
        MinWidthRatio = 0.50,
        MaxWidthRatio = 1.15,
        VelocitySensitivity = 1.05,
        CurveGamma = 1.12,
        EndTaperStrength = 0.86,
        EndTaperLengthRatio = 0.24,
        StrokeEngine = CalligraphyStrokeEngine.LaserFluid
    };

    public static BrushCurveConfig SharpCalligraphy() => new()
    {
        EnableVelocityPressure = true,
        StabilityPercent = 30.0,
        DebouncePasses = 2,
        MinSampleDistance = 2.6,
        OutlineSmoothPasses = 2,
        MinWidthRatio = 0.20,
        MaxWidthRatio = 1.35,
        VelocitySensitivity = 1.75,
        CurveGamma = 0.85,
        EndTaperStrength = 0.88,
        EndTaperLengthRatio = 0.36
    };

    public static BrushCurveConfig AntiShakeSmooth() => new()
    {
        EnableVelocityPressure = true,
        StabilityPercent = 82.0,
        DebouncePasses = 5,
        MinSampleDistance = 4.5,
        OutlineSmoothPasses = 3,
        MinWidthRatio = 0.50,
        MaxWidthRatio = 1.12,
        VelocitySensitivity = 1.0,
        CurveGamma = 1.15,
        EndTaperStrength = 0.55,
        EndTaperLengthRatio = 0.24
    };

    public static BrushCurveConfig FastFlick() => new()
    {
        EnableVelocityPressure = true,
        StabilityPercent = 16.0,
        DebouncePasses = 1,
        MinSampleDistance = 2.2,
        OutlineSmoothPasses = 2,
        MinWidthRatio = 0.22,
        MaxWidthRatio = 1.22,
        VelocitySensitivity = 2.10,
        CurveGamma = 0.75,
        EndTaperStrength = 0.90,
        EndTaperLengthRatio = 0.40
    };
}

/// <summary>
/// 智能图形识别设置（画完停顿自动规整）
/// </summary>
public sealed class ShapeRecognitionConfig
{
    public bool Enabled { get; set; } = false;
    /// <summary>平常书写停顿自动拉直（直线）</summary>
    public bool RecognizeLine { get; set; } = true;
    /// <summary>平常书写停顿自动规整几何图形（圆/椭圆/多边形/抛物线/折线）</summary>
    public bool RecognizeShapes { get; set; } = true;
    /// <summary>停顿触发识别的毫秒数 (250 ~ 900ms)</summary>
    public int HoldDelayMs { get; set; } = 420;
    /// <summary>水平/垂直直线自动吸附</summary>
    public bool SnapAxis { get; set; } = true;
    /// <summary>识别宽松度 (0.5 ~ 1.5，越高越容易识别为标准图形)</summary>
    public double Sensitivity { get; set; } = 1.0;
    /// <summary>正多边形（含正圆）识别敏感度 (0.50 ~ 1.80，默认 1.25 略宽松更容易规整为正多边形/正圆)</summary>
    public double RegularPolygonSensitivity { get; set; } = 1.25;
}

/// <summary>
/// 激光笔设置
/// </summary>
public sealed class LaserConfig
{
    public LaserMode Mode { get; set; } = LaserMode.Trail;
    public Color Color { get; set; } = Color.FromRgb(239, 68, 68);
    /// <summary>拖尾淡出时长 ms (500 ~ 3000ms)</summary>
    public double FadeDurationMs { get; set; } = 1250;
    public double Size { get; set; } = 7.0;
    /// <summary>光晕强度 (0.0 ~ 1.0，默认 0.90 鲜明霓虹光效)</summary>
    public double HaloIntensity { get; set; } = 0.90;
    /// <summary>光晕扩散范围倍率 (0.5 ~ 4.0，默认 2.2)</summary>
    public double HaloSpread { get; set; } = 2.2;
}

/// <summary>
/// 统一应用设置模型
/// </summary>
public sealed class PenStyleProfile
{
    public double Thickness { get; set; } = 6.5;
    public string ColorHex { get; set; } = "#FFEF4444";
}

public sealed class AppSettings
{
    public BrushCurveConfig Brush { get; set; } = BrushCurveConfig.SeewoClassic();
    public ShapeRecognitionConfig ShapeRecognition { get; set; } = new();
    public LaserConfig Laser { get; set; } = new();
    public EraserMode EraserMode { get; set; } = EraserMode.VectorSplit;
    public EraserShape EraserShape { get; set; } = EraserShape.Circle;
    public double EraserRadius { get; set; } = 22.0;
    /// <summary>启用笔迹柔和光晕（默认关闭，仅激光笔保留光晕）</summary>
    public bool EnableInkGlow { get; set; } = false;
    public bool EnableScribbleErase { get; set; } = true;
    /// <summary>涂抹清除所需来回折返次数（默认 6 个来回，可调 2~10）</summary>
    public int ScribbleEraseReversals { get; set; } = 6;
    /// <summary>自动内存优化：当工作集内存超过阈值时自动清理缓存并回收内存</summary>
    public bool AutoMemoryOptimize { get; set; } = true;
    public int AutoMemoryThresholdMb { get; set; } = 480;
    /// <summary>工具栏自定义隐藏的按钮键名列表</summary>
    public List<string> HiddenDockTools { get; set; } = new();
    /// <summary>删除贴纸前是否弹窗提示确认（默认开启）</summary>
    public bool ConfirmBeforeDeleteSticker { get; set; } = true;
    /// <summary>大屏左右双侧触控快捷翼栏（适合 65~86 寸教室一体机站在两侧随手切笔/橡皮/翻页）</summary>
    public bool EnableDualSideTouchWings { get; set; } = false;

    // 仿 ICC-CE 扩展：几何端点磁吸、清屏保护、PPT 深度自动化、外观精细化与开机自启
    /// <summary>几何图形/直线端点靠近已有图形顶点时自动磁吸闭合</summary>
    public bool EnableEndpointSnap { get; set; } = true;
    /// <summary>平常书写时起笔/收笔靠近已有笔迹/图形端点时自动吸附连接</summary>
    /// <summary>启用普通书写长按停顿图形识别（默认关闭）</summary>
    public bool EnablePenEndpointSnap { get; set; } = false;
    /// <summary>激光笔停顿图形识别（默认关闭）</summary>
    public bool EnableLaserHoldShapeRecognition { get; set; } = false;
    /// <summary>画笔模式下画圈松手后，再次长按该圆圈笔迹，平滑动画转为套索选中（默认开启）</summary>
    public bool EnableCircleHoldLasso { get; set; } = true;
    public double EndpointSnapDistancePx { get; set; } = 12.0;
    /// <summary>画布笔迹较多时点击清屏弹窗二次确认防误触</summary>
    public bool EnableClearConfirm { get; set; } = true;
    public int ClearConfirmMinStrokes { get; set; } = 12;
    /// <summary>清屏前自动静默保存一张当前画面截图到图片目录（仿 Ink Canvas Ultra）</summary>
    public bool AutoSaveSnapshotOnClear { get; set; } = false;
    /// <summary>双击清屏按钮时在清屏后自动切回鼠标穿透模式（仿 Ink Canvas Ultra）</summary>
    public bool DoubleTapClearToCursor { get; set; } = true;
    /// <summary>墨迹回放速度倍率 (0.5x ~ 4.0x)</summary>
    public double InkReplaySpeed { get; set; } = 1.5;
    /// <summary>是否启用数位板/压感笔硬件压感（关闭后数位板仍可正常书写，但屏蔽硬件压感改用速度计算笔锋）</summary>
    public bool EnableDrawingTabletSupport { get; set; } = true;
    /// <summary>压感笔尾/粗头倒置时自动切换橡皮擦（仿 Ink Canvas Ultra）</summary>
    public bool EnableStylusInvertedEraser { get; set; } = true;
    /// <summary>笔迹粗细模式：相对（随屏幕视觉比例）/ 绝对（固定画布逻辑粗细）</summary>
    public PenThicknessMode PenThicknessMode { get; set; } = PenThicknessMode.RelativeToScreen;
    /// <summary>PPT 放映自动切换批注画笔，退出放映自动切回鼠标穿透</summary>
    public bool PptAutoSwitchPenOnShow { get; set; } = true;
    /// <summary>PPT 放映时显示屏幕左右边缘翻页按钮</summary>
    public bool PptShowSideFlipButtons { get; set; } = true;
    /// <summary>PPT 左右翻页按钮垂直偏移（-260 ~ +260 px）</summary>
    public double PptFlipButtonOffsetY { get; set; } = 0.0;
    /// <summary>鼠标穿透模式下底栏自动降低不透明度防干扰（悬停或触碰恢复）</summary>
    public bool DimDockInCursorMode { get; set; } = false;
    /// <summary>底栏按钮显示文字标签（关闭则切换为极简纯图标胶囊模式）</summary>
    public bool ShowDockButtonLabels { get; set; } = true;
    /// <summary>悬浮底栏圆角弧度（10 ~ 28 px）</summary>
    public double DockCornerRadius { get; set; } = 18.0;
    /// <summary>底栏自动吸附时距离屏幕底部的高度（4 ~ 240 px）</summary>
    public double DockBottomMargin { get; set; } = 22.0;
    /// <summary>悬浮球贴边时自动柔和半透明防遮挡课件</summary>
    public bool FloatingBallAutoEdgeHide { get; set; } = true;
    /// <summary>随 Windows 开机自动启动（写入当前用户启动项，无需管理员）</summary>
    public bool RunAtWindowsStartup { get; set; } = false;
    /// <summary>最小化时隐藏到系统托盘</summary>
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>关闭窗口时隐藏到系统托盘并继续后台监听</summary>
    public bool CloseToTray { get; set; } = true;
    public bool EnablePalmEraser { get; set; } = true;
    public double PalmThresholdPx { get; set; } = 56.0;
    /// <summary>手掌擦面积灵敏度倍率（0.50 ~ 2.40，越大则相同触控面积下手掌擦越大）</summary>
    public double PalmEraserSensitivity { get; set; } = 1.0;
    /// <summary>多点聚合手掌擦（适配希沃红外框将手掌/握拳识别为 3~5 个聚集小触点）</summary>
    public bool EnablePalmGroupDetection { get; set; } = true;
    public bool EnablePptSync { get; set; } = true;
    public bool AutoCloseSeewoPincoAnnotation { get; set; } = false;
    /// <summary>自动查杀希沃品课（Pinco）相关进程树，防止抢占屏幕批注与课堂声音</summary>
    public bool AutoKillSeewoPincoProcess { get; set; } = true;
    /// <summary>检测到希沃白板 (EasiNote) 打开时自动接管并切换至本白板</summary>
    public bool AutoReplaceSeewoWhiteboard { get; set; } = true;
    /// <summary>检测到希沃展台 (EasiCamera) 打开时自动接管并开启本展台</summary>
    public bool AutoReplaceSeewoCamera { get; set; } = true;
    public bool EnableMultiUserInk { get; set; } = true;
    /// <summary>两指靠近（≤ 240px）优先执行拖动/缩放，两指较远（&gt; 240px）切换为多人书写</summary>
    public bool PreferCloseTwoFingerPanZoom { get; set; } = true;
    public WhiteboardPanMode WhiteboardPanMode { get; set; } = WhiteboardPanMode.TwoFingerPan;
    public double WhiteboardScrollStep { get; set; } = 0.65;
    /// <summary>双指拖动灵敏度倍率（0.30 ~ 2.50）</summary>
    public double TwoFingerPanSensitivity { get; set; } = 1.0;
    /// <summary>双指缩放灵敏度倍率（0.30 ~ 2.50）</summary>
    public double TwoFingerZoomSensitivity { get; set; } = 1.0;
    public WhiteboardGridStyle WhiteboardGridStyle { get; set; } = WhiteboardGridStyle.None;
    public double WhiteboardGridSpacing { get; set; } = 48.0;
    public double WhiteboardGridOpacity { get; set; } = 0.22;
    /// <summary>白板辅助网格/底纹自定义颜色（空字符串表示随深浅底板自动反色）</summary>
    public string WhiteboardGridColorHex { get; set; } = "";
    public MediaFitMode MediaFitMode { get; set; } = MediaFitMode.Uniform;
    public bool DarkBackdropForMedia { get; set; } = true;
    public bool PdfDefaultScrollMode { get; set; } = true;
    /// <summary>展台/扫码与 PDF 是否允许左右分屏同时展示（关闭时互斥展示，打开其中一个自动关闭另一个）</summary>
    public bool AllowCameraPdfSplitScreen { get; set; } = true;
    /// <summary>展台/扫码与 PDF 侧栏布局：左右双侧 / 底部+左侧 / 仅左侧</summary>
    public MediaToolbarLayoutMode MediaToolbarLayout { get; set; } = MediaToolbarLayoutMode.BothSides;
    /// <summary>大屏随手触控侧翼位置：无 / 仅左侧 / 仅右侧 / 双侧</summary>
    public TouchWingPlacementMode TouchWingMode { get; set; } = TouchWingPlacementMode.None;
    public StartupMode StartupMode { get; set; } = StartupMode.ScreenAnnotation;
    /// <summary>打开软件时默认直接进入画笔批注模式</summary>
    public bool DefaultOpenPenOnStartup { get; set; } = true;
    /// <summary>收笔前停顿较长时笔锋急剧缩短</summary>
    public bool EnableDwellTaperShorten { get; set; } = true;
    /// <summary>笔锋停顿收尖灵敏度（0.40 ~ 2.00）</summary>
    public double DwellTaperSensitivity { get; set; } = 1.0;
    /// <summary>点击二级菜单外部区域自动关闭弹出面板</summary>
    public bool EnableOutsideClickClosePopover { get; set; } = true;
    /// <summary>鼠标模式下支持单指/左键拖动白板、展台与 PDF</summary>
    public bool EnableCursorModeSingleFingerPan { get; set; } = true;
    /// <summary>白板/展台/贴纸等最大放大倍数上限（3.5 ~ 7.0）</summary>
    public double MaxZoomLimit { get; set; } = 7.0;
    /// <summary>电脑展台与手机投屏优先开启高清/最高分辨率</summary>
    public bool PreferHighResVisualizer { get; set; } = true;
    public int VisualizerPreferredWidth { get; set; } = 0;
    public int VisualizerPreferredHeight { get; set; } = 0;
    /// <summary>手机无线传屏传输模式：H.264 硬编 / WebRTC 极速直连 / 20fps JPEG</summary>
    public PhoneCastStreamMode PhoneCastStreamMode { get; set; } = PhoneCastStreamMode.H264WebCodecs;
    /// <summary>PPT 放映翻页按钮置于屏幕左下角/右下角（关闭则居中边缘）</summary>
    public bool PptFlipButtonAtBottomCorners { get; set; } = true;
    /// <summary>启动时自动检查更新并在有新版本时弹窗提醒</summary>
    public bool AutoCheckUpdateOnStartup { get; set; } = true;
    /// <summary>自动更新源 JSON 或 AirPortal 分享直链</summary>
    public string UpdateFeedUrl { get; set; } = "https://raw.githubusercontent.com/marchgo996-dev/SeewoInkBoard/main/update.json";
    /// <summary>用户主动选择跳过的版本号</summary>
    public string LastSkippedUpdateVersion { get; set; } = "";
    public double HighlighterOpacity { get; set; } = 0.42;
    /// <summary>悬浮底栏/侧翼整体缩放比例 (0.75 ~ 1.45)</summary>
    public double DockScaleFactor { get; set; } = 1.0;
    /// <summary>工具栏与按钮文字大小 (9 ~ 18 px)</summary>
    public double UiFontSize { get; set; } = 12.0;
    /// <summary>工具栏图标尺寸 (13 ~ 28 px)</summary>
    public double UiIconSize { get; set; } = 18.0;
    /// <summary>图标包样式（5 套可选真实图标切换）</summary>
    public IconPackStyle IconPack { get; set; } = IconPackStyle.FluentRegular;
    /// <summary>是否在主底栏显示快捷常用颜色按钮</summary>
    public bool ShowDockQuickColors { get; set; } = true;
    /// <summary>底栏快捷常用颜色列表（支持长按自定义）</summary>
    public List<string> DockQuickColors { get; set; } = new() { "#FFEF4444", "#FF3B82F6", "#FFFACC15", "#FF111827" };
    /// <summary>颜色色块长按打开自定义选色器的时间</summary>
    public int ColorSwatchHoldDelayMs { get; set; } = 550;
    /// <summary>自由选色板中用户添加的收藏颜色列表</summary>
    public List<string> CustomPaletteColors { get; set; } = new();
    public double DockOpacity { get; set; } = 1.0;
    public bool ShowStatusBadge { get; set; } = false;
    /// <summary>是否在左上角显示实时系统性能监测浮窗（CPU / 系统内存 / 本软件内存 / FPS）</summary>
    public bool ShowPerfMonitor { get; set; } = false;
    public DockSnapMode DockSnapMode { get; set; } = DockSnapMode.BottomCenter;
    public ToolbarTheme ToolbarTheme { get; set; } = ToolbarTheme.ArtistryLight;

    // 记忆上次使用的画笔与白板状态
    public string LastPenColorHex { get; set; } = "#FFEF4444";
    public double LastPenThickness { get; set; } = 6.5;
    /// <summary>每种笔型独占的粗细与颜色配置</summary>
    public Dictionary<PenStyle, PenStyleProfile> PerPenProfiles { get; set; } = CreateDefaultPerPenProfiles();

    public static Dictionary<PenStyle, PenStyleProfile> CreateDefaultPerPenProfiles() => new()
    {
        [PenStyle.SeewoCalligraphy] = new PenStyleProfile { Thickness = 6.5, ColorHex = "#FFEF4444" },
        [PenStyle.Ballpoint] = new PenStyleProfile { Thickness = 4.5, ColorHex = "#FF3B82F6" },
        [PenStyle.Highlighter] = new PenStyleProfile { Thickness = 18.0, ColorHex = "#FFFACC15" },
        [PenStyle.Tape] = new PenStyleProfile { Thickness = 22.0, ColorHex = "#FFC084FC" },
        [PenStyle.Laser] = new PenStyleProfile { Thickness = 6.0, ColorHex = "#FFEF4444" }
    };

    public PenStyleProfile GetPenProfile(PenStyle style)
    {
        PerPenProfiles ??= CreateDefaultPerPenProfiles();
        if (!PerPenProfiles.TryGetValue(style, out var profile) || profile == null)
        {
            var defaults = CreateDefaultPerPenProfiles();
            profile = defaults.TryGetValue(style, out var d) ? d : new PenStyleProfile();
            PerPenProfiles[style] = profile;
        }
        return profile;
    }
    public PenStyle LastPenStyle { get; set; } = PenStyle.SeewoCalligraphy;
    public string LastBoardColorHex { get; set; } = "#FF1D3C34";
    /// <summary>ChmlFrp 内网穿透设置（手机同传 & 扫码带走板书共用）</summary>
    public ChmlFrpSettings ChmlFrp { get; set; } = new();
}

public sealed class ChmlFrpSettings
{
    public bool PreferPublicTunnel { get; set; }
    public string FrpcExePath { get; set; } = "";
    public string UserToken { get; set; } = "";
    /// <summary>ME Frp 启动密钥（mefrpc -t 使用）</summary>
    public string FrpToken { get; set; } = "";
    public string PhoneCastProxyId { get; set; } = "";
    public string PhoneCastTunnelIni { get; set; } = "";
    public string PhoneCastPublicUrl { get; set; } = "";
    public string BoardShareProxyId { get; set; } = "";
    public string BoardShareTunnelIni { get; set; } = "";
    public string BoardSharePublicUrl { get; set; } = "";
    public int BoardShareLocalPort { get; set; } = 8081;
}

public readonly record struct InkSamplePoint(
    Point Position,
    double TimestampMs,
    double Pressure,
    double Radius);

public sealed class InkStrokeData
{
    public Guid Id { get; } = Guid.NewGuid();
    public Color Color { get; set; } = Color.FromRgb(239, 68, 68);
    public double BaseThickness { get; set; } = 6.5;
    public PenStyle PenStyle { get; set; } = PenStyle.SeewoCalligraphy;
    public ToolMode ShapeMode { get; set; } = ToolMode.Pen;
    public BrushCurveConfig CurveConfig { get; set; } = BrushCurveConfig.SeewoClassic();

    public List<InkSamplePoint> RawPoints { get; } = new();
    public List<InkSamplePoint> SmoothedPoints { get; set; } = new();

    public double FilteredVelocity { get; set; } = 0.25;
    /// <summary>平滑后的实时笔锋混合系数（-1 表示未初始化，0 = 平头，1 = 完整笔锋），防止书写时笔锋抽动</summary>
    public double SmoothedTailTaper { get; set; } = -1.0;
    /// <summary>收笔前在终点处停顿的时长 ms，停顿越长笔锋急剧缩短</summary>
    public double EndDwellMs { get; set; }
    /// <summary>是否启用停顿收锋缩短以及灵敏度（创建笔迹时由 AppSettings 同步）</summary>
    public bool EnableDwellTaperShorten { get; set; } = true;
    public double DwellTaperSensitivity { get; set; } = 1.0;

    /// <summary>For geometric shapes</summary>
    public Point ShapeStart { get; set; }
    public Point ShapeEnd { get; set; }
    public bool IsDashedShape => ShapeMode == ToolMode.ShapeDashedLine;

    /// <summary>For recognized arbitrary polygons, polylines, and parabolas</summary>
    public List<Point>? CustomPathPoints { get; set; }
    public bool IsCustomPathClosed { get; set; }
    public bool IsRecognizedByHold { get; set; }
    public bool IsRecognizedPerfectCircle { get; set; }
    /// <summary>圆/椭圆是否显示圆心点 O，或坐标系是否显示原点 O</summary>
    public bool ShowCircleCenterO { get; set; }
    /// <summary>坐标系/函数原点在 ShapeStart..ShapeEnd 包围盒中的相对位置 (0..1)</summary>
    public double AxesOriginRatioX { get; set; } = 0.5;
    public double AxesOriginRatioY { get; set; } = 0.5;
    /// <summary>坐标系逻辑坐标范围（用于函数合并绘制）</summary>
    public double AxesXMin { get; set; } = -10.0;
    public double AxesXMax { get; set; } = 10.0;
    public double AxesYMin { get; set; } = -8.0;
    public double AxesYMax { get; set; } = 8.0;
    /// <summary>坐标系是否标出正方向 x / y 符号</summary>
    public bool ShowAxesPositiveDirection { get; set; } = true;
    /// <summary>坐标系刻度模式：无刻度 / 仅单位1 / 1与重要刻度 / 全部刻度</summary>
    public AxesTickMode AxesTickMode { get; set; } = AxesTickMode.None;
    /// <summary>坐标系绘制时每单位对应的逻辑像素数</summary>
    public double AxesPxPerUnit { get; set; }
    /// <summary>长方体两步绘制：是否使用第二步滑动自定义的立体深度偏移向量</summary>
    public bool HasCustomCuboidDepth { get; set; }
    public double CuboidDepthX { get; set; }
    public double CuboidDepthY { get; set; }
    /// <summary>函数曲线对应的已编译表达式（规范化文本），用于智能识别零点、对称轴、极值与函数交点并随记忆/归档持久化</summary>
    public string? FunctionExpression { get; set; }

    /// <summary>一键荧光笔填色（适用于封闭图形与封闭曲线）</summary>
    public Color? FillColor { get; set; }
    public byte FillAlpha { get; set; } = 96;

    /// <summary>贴纸本质也是笔划：直接作为矢量画布对象参与套索/拖动/缩放/旋转/撤销/导出</summary>
    public System.Windows.Media.Imaging.BitmapSource? StickerImage { get; set; }
    public double StickerRotationDeg { get; set; }
    public bool StickerFlipX { get; set; }
    public bool StickerFlipY { get; set; }

    public bool IsClosedFillableShape =>
        ShapeMode is ToolMode.ShapeRect or ToolMode.ShapeRoundedRect or ToolMode.ShapeEllipse
            or ToolMode.ShapeTriangle or ToolMode.ShapeRightTriangle or ToolMode.ShapeDiamond
            or ToolMode.ShapeStar or ToolMode.RecognizedPolygon
        || (ShapeMode == ToolMode.RecognizedCurve && IsCustomPathClosed);
    public bool IsRecognizedRegularPolygon { get; set; }
    public bool IsRecognizedRectangle { get; set; }
    public bool IsRecognizedDiamond { get; set; }
    public int RecognizedActiveVertexIndex { get; set; } = -1;
    public Point RecognizedAnchorCorner { get; set; }
    public Point RecognizedCenter { get; set; }
    public Point RecognizedDragOrigin { get; set; }
    public List<Point>? RecognizedBasePoints { get; set; }
    public Rect RecognizedBaseRect { get; set; } = Rect.Empty;

    public Geometry? CachedGeometry { get; set; }
    /// <summary>
    /// 精准橡皮已对坐标系/函数曲线的可见描边做过布尔切削：CachedGeometry 是切削后的实心矢量轮廓，
    /// 应直接填充绘制，不再按原始几何重新描边，也不重建整条坐标轴。
    /// </summary>
    public bool IsVectorCarved { get; set; }
    public Geometry? CachedLaserOuterHaloGeometry { get; set; }
    public Geometry? CachedLaserCoreGeometry { get; set; }
    public int CachedLaserCorePointCount { get; set; }
    public Rect Bounds { get; set; } = Rect.Empty;
    public bool IsFinalized { get; set; }
    /// <summary>PDF 五角星标记识别缓存（重建笔迹几何后自动失效，避免全文档重复递归抽稀）</summary>
    public bool? CachedIsAutoStar { get; set; }
    /// <summary>贴纸降采样 Alpha 透明蒙版缓存（<=128x128，加速套索仅圈选有色区域判定且零 LOH 分配）</summary>
    public byte[]? CachedStickerAlphaMask { get; set; }
    public int AlphaMaskWidth { get; set; }
    public int AlphaMaskHeight { get; set; }

    public bool IsShape => ShapeMode is not (ToolMode.Cursor or ToolMode.Pen or ToolMode.AutoShape or ToolMode.Lasso or ToolMode.Eraser);

    public byte HighlighterAlpha { get; set; } = 107;
    /// <summary>胶带笔专属：点击后切换揭示/遮挡状态</summary>
    public bool IsTapeRevealed { get; set; }

    public Color EffectiveRenderColor => PenStyle switch
    {
        PenStyle.Highlighter => Color.FromArgb(HighlighterAlpha, Color.R, Color.G, Color.B),
        PenStyle.Tape => IsTapeRevealed
            ? Color.FromArgb(46, Color.R, Color.G, Color.B)
            : Color.FromArgb(245, Color.R, Color.G, Color.B),
        _ => Color
    };
}

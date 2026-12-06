using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SeewoInkBoard;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Win10 / Win11 硬件渲染兼容：默认启用 D3D 硬件加速 + 120Hz 动画帧率；
        // 若老款 Win10 一体机显卡驱动不支持硬件分层透明窗口（RenderCapability.Tier == 0），自动优雅降级
        RenderOptions.ProcessRenderMode = (RenderCapability.Tier >> 16) == 0
            ? RenderMode.SoftwareOnly
            : RenderMode.Default;

        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata { DefaultValue = 120 });

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        base.OnStartup(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Win10 老显卡驱动偶发 UCEERR_RENDERTHREADFAILURE (0x88980406) 时自动切换软件渲染恢复运行
        if (e.Exception is COMException comEx && unchecked((uint)comEx.HResult) == 0x88980406u)
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        LogCrash(e.Exception);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogCrash(ex);
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SeewoInkBoard");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}

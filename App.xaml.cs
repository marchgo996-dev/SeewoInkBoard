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
    private static string ForceSwFlagPath => Services.AppDataPaths.ForceSwFlagFile;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        bool forceSoftware = e.Args.Any(a => a.Equals("--sw", StringComparison.OrdinalIgnoreCase))
            || File.Exists(ForceSwFlagPath)
            || (RenderCapability.Tier >> 16) == 0;
        RenderOptions.ProcessRenderMode = forceSoftware
            ? RenderMode.SoftwareOnly
            : RenderMode.Default;

        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata { DefaultValue = forceSoftware ? 60 : 120 });

        base.OnStartup(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is COMException comEx && unchecked((uint)comEx.HResult) == 0x88980406u)
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            try
            {
                string? dir = Path.GetDirectoryName(ForceSwFlagPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(ForceSwFlagPath, DateTime.UtcNow.ToString("O"));
            }
            catch { }
        }
        LogCrash(e.Exception);
        if (Current?.MainWindow == null || !Current.MainWindow.IsLoaded)
        {
            MessageBox.Show(e.Exception.ToString(), "InkFlow 启动异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show(ex.ToString(), "InkFlow 致命异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void LogCrash(Exception ex)
    {
        string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n";
        string? routedDir = null;
        try { routedDir = Services.AppDataPaths.DataRoot; } catch { }
        foreach (string dir in new[]
        {
            routedDir ?? string.Empty,
            AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SeewoInkBoard")
        })
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"), entry);
                break;
            }
            catch { }
        }
    }
}
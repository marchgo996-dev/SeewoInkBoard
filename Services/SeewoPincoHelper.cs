using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SeewoInkBoard.Services;

/// <summary>
/// 希沃品课批注联动助手：
/// 可选在每次启动 SeewoInkBoard 时自动查找并关闭/隐藏希沃品课自带的桌面批注窗口，避免两套批注层冲突
/// </summary>
public static class SeewoPincoHelper
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const uint WM_CLOSE = 0x0010;
    private const int SW_HIDE = 0;

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 查找并隐藏/关闭希沃品课已打开的批注浮窗，返回处理到的窗口数
    /// </summary>
    public static int HideOrClosePincoAnnotations()
    {
        int handled = 0;
        var pincoPids = new HashSet<uint>();

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    string name = proc.ProcessName;
                    if (name.Contains("Pinco", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoPinco", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("PinKe", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("SeewoAnnotation", StringComparison.OrdinalIgnoreCase))
                    {
                        pincoPids.Add((uint)proc.Id);
                    }
                }
                catch { }
            }
        }
        catch { }

        var titleSb = new StringBuilder(256);
        var classSb = new StringBuilder(128);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd))
                return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            titleSb.Clear();
            classSb.Clear();
            GetWindowText(hWnd, titleSb, titleSb.Capacity);
            GetClassName(hWnd, classSb, classSb.Capacity);

            string title = titleSb.ToString();
            string cls = classSb.ToString();

            bool isPincoProc = pincoPids.Contains(pid);
            bool isAnnotationWindow =
                title.Contains("批注", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Annotation", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("黑板", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("白板", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Annotation", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("InkCanvas", StringComparison.OrdinalIgnoreCase);

            bool isExplicitPincoTitle =
                (title.Contains("希沃品课", StringComparison.OrdinalIgnoreCase) ||
                 title.Contains("Pinco", StringComparison.OrdinalIgnoreCase)) &&
                isAnnotationWindow;

            if ((isPincoProc && isAnnotationWindow) || isExplicitPincoTitle)
            {
                // 先发送关闭消息，若窗口阻止关闭则直接隐藏，绝不影响希沃品课主教学窗口
                PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                ShowWindow(hWnd, SW_HIDE);
                handled++;
            }

            return true;
        }, IntPtr.Zero);

        return handled;
    }
}

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace SeewoInkBoardSetup;

public partial class MainWindow : Window
{
    private bool _isInstalling;
    private bool _isCompleted;
    private string _installedExePath = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = ResolveDefaultInstallPath();
    }

    private static string ResolveDefaultInstallPath()
    {
        try
        {
            string sysRoot = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\');
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;
                string root = drive.RootDirectory.FullName.TrimEnd('\\');
                if (string.Equals(root, sysRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (drive.AvailableFreeSpace < 200L * 1024 * 1024)
                    continue;
                return Path.Combine(drive.RootDirectory.FullName, "InkFlow");
            }
        }
        catch { }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "InkFlow");
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInstalling)
            Close();
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 InkFlow 安装目录",
            InitialDirectory = InstallPathBox.Text
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            InstallPathBox.Text = Path.Combine(dlg.FolderName, "InkFlow");
        }
    }

    private async void BtnInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_isCompleted)
        {
            if (ChkLaunchAfter.IsChecked == true && File.Exists(_installedExePath))
                Process.Start(new ProcessStartInfo(_installedExePath) { UseShellExecute = true });
            Close();
            return;
        }

        if (_isInstalling)
            return;

        string targetDir = InstallPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show(this, "请先选择有效的安装目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _isInstalling = true;
        BtnInstall.IsEnabled = false;
        BtnBrowse.IsEnabled = false;
        InstallPathBox.IsEnabled = false;

        bool createDesktop = ChkDesktopShortcut.IsChecked == true;
        bool createStartMenu = ChkStartMenuShortcut.IsChecked == true;

        try
        {
            StatusText.Text = "正在关闭正在运行的旧实例...";
            InstallProgress.Value = 5;
            await Task.Run(() =>
            {
                foreach (string procName in new[] { "InkFlow", "SeewoInkBoard" })
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try { p.Kill(); p.WaitForExit(1500); } catch { }
                    }
                }
            });

            StatusText.Text = "正在解压 InkFlow 核心文件...";
            await Task.Run(() => ExtractPayload(targetDir, pct =>
            {
                Dispatcher.Invoke(() => InstallProgress.Value = 10 + pct * 75);
            }));

            try
            {
                string sysRoot = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\');
                string dstRoot = (Path.GetPathRoot(Path.GetFullPath(targetDir)) ?? sysRoot).TrimEnd('\\');
                if (!string.Equals(dstRoot, sysRoot, StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(
                        Path.Combine(targetDir, "portable.flag"),
                        $"portable=1\ninstalled={DateTime.Now:O}\n");
                }
            }
            catch { }

            _installedExePath = Path.Combine(targetDir, "InkFlow.exe");

            StatusText.Text = "正在创建快捷方式与卸载脚本...";
            InstallProgress.Value = 90;
            await Task.Run(() =>
            {
                string uninstallBat = WriteUninstaller(targetDir);
                if (createDesktop)
                {
                    string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "InkFlow 流墨教学白板.lnk");
                    CreateShortcut(desktopLnk, _installedExePath, targetDir, "InkFlow 流墨教学白板（希沃适配版）");
                }
                if (createStartMenu)
                {
                    string startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "InkFlow");
                    Directory.CreateDirectory(startDir);
                    CreateShortcut(Path.Combine(startDir, "InkFlow 流墨教学白板.lnk"), _installedExePath, targetDir, "InkFlow 流墨教学白板（希沃适配版）");
                    CreateShortcut(Path.Combine(startDir, "卸载 InkFlow.lnk"), uninstallBat, targetDir, "卸载 InkFlow");
                }
                RegisterUninstallEntry(targetDir, _installedExePath, uninstallBat);
            });

            InstallProgress.Value = 100;
            StatusText.Text = "安装成功！可点击「完成并启动」立即开始使用。";
            _isCompleted = true;
            BtnInstall.Content = ChkLaunchAfter.IsChecked == true ? "完成并启动" : "完成";
            BtnInstall.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"安装失败：{ex.Message}";
            MessageBox.Show(this, $"安装过程中发生错误：\n{ex.Message}", "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
            BtnInstall.IsEnabled = true;
            BtnBrowse.IsEnabled = true;
            InstallPathBox.IsEnabled = true;
        }
        finally
        {
            _isInstalling = false;
        }
    }

    private static void ExtractPayload(string targetDir, Action<double> onProgress)
    {
        Directory.CreateDirectory(targetDir);
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
            ?? throw new InvalidOperationException("安装包内嵌数据缺失（payload.zip）。");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        int total = Math.Max(1, archive.Entries.Count);
        int done = 0;

        foreach (var entry in archive.Entries)
        {
            string fullPath = Path.Combine(targetDir, entry.FullName);
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(fullPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                entry.ExtractToFile(fullPath, overwrite: true);
            }
            done++;
            onProgress(done / (double)total);
        }
    }

    private static string WriteUninstaller(string targetDir)
    {
        string uninstallPath = Path.Combine(targetDir, "Uninstall.cmd");
        string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "InkFlow 流墨教学白板.lnk");
        string startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "InkFlow");

        string script = $"""
            @echo off
            chcp 65001 >nul
            echo 正在卸载 InkFlow...
            taskkill /F /IM InkFlow.exe >nul 2>&1
            timeout /t 1 /nobreak >nul
            del /F /Q "{desktopLnk}" >nul 2>&1
            rmdir /S /Q "{startDir}" >nul 2>&1
            reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\InkFlow" /f >nul 2>&1
            start "" /b cmd /c "timeout /t 1 /nobreak >nul & rmdir /S /Q "{targetDir}""
            echo InkFlow 已卸载完成。
            """;
        File.WriteAllText(uninstallPath, script);
        return uninstallPath;
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell == null) return;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDir;
        shortcut.Description = description;
        shortcut.Save();
    }

    private static void RegisterUninstallEntry(string installDir, string exePath, string uninstallCmd)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\InkFlow");
        if (key == null) return;
        key.SetValue("DisplayName", "InkFlow 流墨教学白板");
        key.SetValue("DisplayVersion", "1.2.2");
        key.SetValue("Publisher", "InkFlow");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", exePath);
        key.SetValue("UninstallString", $"\"{uninstallCmd}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }
}

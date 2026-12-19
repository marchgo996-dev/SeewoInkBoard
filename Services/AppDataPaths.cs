using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

public sealed class DeepFreezeEnvironmentInfo
{
    public string SystemDriveRoot { get; init; } = @"C:\";
    public string AppDirectory { get; init; } = string.Empty;
    public string AppDriveRoot { get; init; } = @"C:\";
    public bool IsAppOnSystemDrive { get; init; }
    public string DataRoot { get; init; } = string.Empty;
    public string DataDriveRoot { get; init; } = @"C:\";
    public string SettingsFile { get; init; } = string.Empty;
    public bool IsDataOnSystemDrive { get; init; }
    public bool IsPortableMode { get; init; }
    public bool IsAutoRedirectedToVault { get; init; }
    public bool WasAutoRecoveredFromVault { get; init; }
    public string? DetectedProtectionName { get; init; }
    public bool IsDeepFreezeDetected => !string.IsNullOrEmpty(DetectedProtectionName);
    public IReadOnlyList<string> AvailableNonSystemDrives { get; init; } = Array.Empty<string>();
}

/// <summary>
/// C 盘冰点还原（Deep Freeze / 还原卡）深度适配与全量数据统一路由：
/// 1. 当程序放在非系统盘（如 D:\InkFlow）或启用便携标志时，自动将配置、贴纸库、闪卡、自动保存、计分板、自定义色板、崩溃日志与更新临时目录全部收敛至程序目录，不依赖 C 盘；
/// 2. 当程序仍在 C 盘运行且存在非系统盘（D:\ 等）时，支持自动或一键将全部教学数据持久化至非 C 盘保险库（如 D:\InkFlowData），C 盘重启还原后下次启动自动无感恢复；
/// 3. 只读检测常见机房还原驱动/服务，绝不绕过或修改系统还原软件本身。
/// </summary>
public static class AppDataPaths
{
    private static readonly object _sync = new();
    private static readonly object _fileIoLock = new();

    public static string LegacyLocalRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SeewoInkBoard");

    public static string PortableFlagFile => Path.Combine(AppContext.BaseDirectory, "portable.flag");
    public static string PortableSettingsFile => Path.Combine(AppContext.BaseDirectory, "settings.json");
    public static string VaultMarkerFileName => "inkflow_vault.flag";

    private static bool _initialized;
    private static DeepFreezeEnvironmentInfo _cachedInfo = new();

    public static string DataRoot { get { EnsureInitialized(); return _cachedInfo.DataRoot; } }
    public static string SettingsFile { get { EnsureInitialized(); return _cachedInfo.SettingsFile; } }
    public static bool IsPortableMode { get { EnsureInitialized(); return _cachedInfo.IsPortableMode; } }

    public static string StickersDir => Path.Combine(DataRoot, "Stickers");
    public static string FlashcardsFile => Path.Combine(DataRoot, "flashcards.json");
    public static string AutosaveDir => Path.Combine(DataRoot, "Autosave");
    public static string PdfMemoryDir => Path.Combine(DataRoot, "PdfMemory");
    public static string CustomColorsFile => Path.Combine(DataRoot, "custom_colors.json");
    public static string ScoreboardFile => Path.Combine(DataRoot, "scoreboard.json");
    public static string ForceSwFlagFile => Path.Combine(DataRoot, "force_sw.flag");
    public static string CrashLogFile => Path.Combine(DataRoot, "crash.log");

    public static string AutoSnapshotsDir
    {
        get
        {
            var info = GetEnvironmentInfo();
            if (info.IsPortableMode || !info.IsDataOnSystemDrive)
                return Path.Combine(info.DataRoot, "Snapshots");
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "SeewoInkBoard",
                "AutoSave");
        }
    }

    public static string UpdateTempRoot
    {
        get
        {
            var info = GetEnvironmentInfo();
            if (info.IsPortableMode || !info.IsDataOnSystemDrive)
                return Path.Combine(info.DataRoot, "_update_tmp");
            return Path.GetTempPath();
        }
    }

    public static DeepFreezeEnvironmentInfo GetEnvironmentInfo()
    {
        EnsureInitialized();
        return _cachedInfo;
    }

    public static void RefreshPaths()
    {
        lock (_sync)
        {
            _initialized = false;
            EnsureInitializedLocked();
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;
        lock (_sync)
        {
            if (!_initialized)
                EnsureInitializedLocked();
        }
    }

    private static void EnsureInitializedLocked()
    {
        string sysRoot = NormalizeDriveRoot(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string appDrive = NormalizeDriveRoot(Path.GetPathRoot(appDir) ?? sysRoot);
        bool isAppOnSys = string.Equals(appDrive, sysRoot, StringComparison.OrdinalIgnoreCase);

        var nonSysDrives = DiscoverWritableNonSystemDrives(sysRoot);
        string? detectedProt = DetectProtectionName();
        bool appWritable = IsDirectoryWritable(appDir);

        bool hasPortableMarker = File.Exists(PortableFlagFile) || File.Exists(PortableSettingsFile);
        if ((hasPortableMarker || !isAppOnSys) && appWritable)
        {
            if (!File.Exists(PortableFlagFile))
                WriteTextSafe(PortableFlagFile, $"portable=1\ncreated={DateTime.Now:O}\n");

            string dataRoot = Path.Combine(appDir, "Data");
            Directory.CreateDirectory(dataRoot);
            MigrateLegacyDataIfMissing(dataRoot, PortableSettingsFile);

            _cachedInfo = new DeepFreezeEnvironmentInfo
            {
                SystemDriveRoot = sysRoot,
                AppDirectory = appDir,
                AppDriveRoot = appDrive,
                IsAppOnSystemDrive = isAppOnSys,
                DataRoot = dataRoot,
                DataDriveRoot = appDrive,
                SettingsFile = PortableSettingsFile,
                IsDataOnSystemDrive = isAppOnSys,
                IsPortableMode = true,
                IsAutoRedirectedToVault = false,
                WasAutoRecoveredFromVault = false,
                DetectedProtectionName = detectedProt,
                AvailableNonSystemDrives = nonSysDrives
            };
            _initialized = true;
            return;
        }

        // 若程序仍在 C 盘，则优先查找非系统盘上的持久化数据保险库（如 D:\InkFlowData）
        foreach (string drive in nonSysDrives)
        {
            string vaultDir = Path.Combine(drive, "InkFlowData");
            string vaultFlag = Path.Combine(vaultDir, VaultMarkerFileName);
            string vaultSettings = Path.Combine(vaultDir, "settings.json");
            if ((File.Exists(vaultFlag) || File.Exists(vaultSettings)) && IsDirectoryWritable(vaultDir))
            {
                MigrateLegacyDataIfMissing(vaultDir, vaultSettings);
                _cachedInfo = new DeepFreezeEnvironmentInfo
                {
                    SystemDriveRoot = sysRoot,
                    AppDirectory = appDir,
                    AppDriveRoot = appDrive,
                    IsAppOnSystemDrive = isAppOnSys,
                    DataRoot = vaultDir,
                    DataDriveRoot = drive,
                    SettingsFile = vaultSettings,
                    IsDataOnSystemDrive = false,
                    IsPortableMode = false,
                    IsAutoRedirectedToVault = true,
                    WasAutoRecoveredFromVault = true,
                    DetectedProtectionName = detectedProt,
                    AvailableNonSystemDrives = nonSysDrives
                };
                _initialized = true;
                return;
            }
        }

        // 若检测到 C 盘存在冰点还原/还原卡保护且有可写非系统盘，自动建立 D:\InkFlowData 持久化保险库
        if (!string.IsNullOrEmpty(detectedProt) && nonSysDrives.Count > 0)
        {
            string targetDrive = nonSysDrives[0];
            string vaultDir = Path.Combine(targetDrive, "InkFlowData");
            if (IsDirectoryWritable(vaultDir))
            {
                Directory.CreateDirectory(vaultDir);
                WriteTextSafe(Path.Combine(vaultDir, VaultMarkerFileName), $"vault=1\nprotection={detectedProt}\ncreated={DateTime.Now:O}\n");
                string vaultSettings = Path.Combine(vaultDir, "settings.json");
                MigrateLegacyDataIfMissing(vaultDir, vaultSettings);

                _cachedInfo = new DeepFreezeEnvironmentInfo
                {
                    SystemDriveRoot = sysRoot,
                    AppDirectory = appDir,
                    AppDriveRoot = appDrive,
                    IsAppOnSystemDrive = isAppOnSys,
                    DataRoot = vaultDir,
                    DataDriveRoot = targetDrive,
                    SettingsFile = vaultSettings,
                    IsDataOnSystemDrive = false,
                    IsPortableMode = false,
                    IsAutoRedirectedToVault = true,
                    WasAutoRecoveredFromVault = false,
                    DetectedProtectionName = detectedProt,
                    AvailableNonSystemDrives = nonSysDrives
                };
                _initialized = true;
                return;
            }
        }

        string defaultSettings = Path.Combine(LegacyLocalRoot, "settings.json");
        _cachedInfo = new DeepFreezeEnvironmentInfo
        {
            SystemDriveRoot = sysRoot,
            AppDirectory = appDir,
            AppDriveRoot = appDrive,
            IsAppOnSystemDrive = isAppOnSys,
            DataRoot = LegacyLocalRoot,
            DataDriveRoot = sysRoot,
            SettingsFile = defaultSettings,
            IsDataOnSystemDrive = true,
            IsPortableMode = false,
            IsAutoRedirectedToVault = false,
            WasAutoRecoveredFromVault = false,
            DetectedProtectionName = detectedProt,
            AvailableNonSystemDrives = nonSysDrives
        };
        _initialized = true;
    }

    public static string? GetFirstRecommendedNonSystemRoot()
    {
        var drives = GetEnvironmentInfo().AvailableNonSystemDrives;
        return drives.Count > 0 ? drives[0] : null;
    }

    public static bool EnablePortableMode(AppSettings settings)
    {
        string prevData = DataRoot;
        string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!IsDirectoryWritable(appDir))
            return false;

        string targetData = Path.Combine(appDir, "Data");
        Directory.CreateDirectory(targetData);
        CopyUserDataContents(prevData, targetData, overwriteExisting: false);
        CopyUserDataContents(LegacyLocalRoot, targetData, overwriteExisting: false);

        if (!WriteTextSafe(PortableFlagFile, $"portable=1\nenabled={DateTime.Now:O}\n"))
            return false;

        bool saved = SettingsPersistence.ExportToFile(settings, PortableSettingsFile);
        RefreshPaths();
        return saved;
    }

    public static void DisablePortableMode(AppSettings settings)
    {
        string prevData = DataRoot;
        try
        {
            if (File.Exists(PortableFlagFile))
                File.Delete(PortableFlagFile);
        }
        catch { }
        try
        {
            if (File.Exists(PortableSettingsFile))
                File.Delete(PortableSettingsFile);
        }
        catch { }

        RefreshPaths();
        if (!string.Equals(prevData, DataRoot, StringComparison.OrdinalIgnoreCase))
            CopyUserDataContents(prevData, DataRoot, overwriteExisting: false);
        SettingsPersistence.Save(settings);
    }

    public static bool MigrateDataOnlyToVault(string targetParentOrVaultDir, AppSettings settings, out string resolvedVaultDir, out string error)
    {
        resolvedVaultDir = string.Empty;
        error = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(targetParentOrVaultDir))
            {
                error = "目标目录不能为空。";
                return false;
            }

            string trimmed = targetParentOrVaultDir.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // 若直接选磁盘根目录（如 D:\）或普通父目录，则创建 InkFlowData 子目录；若本来就叫 InkFlowData 则直接使用
            string folderName = Path.GetFileName(trimmed);
            resolvedVaultDir = string.Equals(folderName, "InkFlowData", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : Path.Combine(trimmed + (trimmed.EndsWith(':') ? "\\" : ""), "InkFlowData");

            if (!IsDirectoryWritable(resolvedVaultDir))
            {
                error = $"目标路径无写入权限：{resolvedVaultDir}";
                return false;
            }

            string prevData = DataRoot;
            Directory.CreateDirectory(resolvedVaultDir);
            CopyUserDataContents(prevData, resolvedVaultDir, overwriteExisting: true);
            CopyUserDataContents(LegacyLocalRoot, resolvedVaultDir, overwriteExisting: false);

            WriteTextSafe(Path.Combine(resolvedVaultDir, VaultMarkerFileName), $"vault=1\nmigrated={DateTime.Now:O}\n");
            string vaultSettings = Path.Combine(resolvedVaultDir, "settings.json");
            if (!SettingsPersistence.ExportToFile(settings, vaultSettings))
            {
                error = "写入配置文件失败。";
                return false;
            }

            // 若程序在 C 盘且存在旧 portable.flag，取消 C 盘便携标志以便下次启动切到非 C 盘保险库
            if (GetEnvironmentInfo().IsAppOnSystemDrive)
            {
                try { if (File.Exists(PortableFlagFile)) File.Delete(PortableFlagFile); } catch { }
                try { if (File.Exists(PortableSettingsFile)) File.Delete(PortableSettingsFile); } catch { }
            }

            RefreshPaths();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool MigrateAppAndDataToFolder(
        string targetAppDir,
        AppSettings settings,
        bool updateDesktopShortcut,
        out string targetExePath,
        out string error)
    {
        targetExePath = string.Empty;
        error = string.Empty;
        try
        {
            string srcAppDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string dstDir = Path.GetFullPath(targetAppDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(srcAppDir, dstDir, StringComparison.OrdinalIgnoreCase) ||
                dstDir.StartsWith(srcAppDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "目标目录不能与当前程序目录相同或为其子目录。";
                return false;
            }

            if (!IsDirectoryWritable(dstDir))
            {
                error = $"目标目录无法写入：{dstDir}";
                return false;
            }

            Directory.CreateDirectory(dstDir);
            CopyAppBinariesRecursive(srcAppDir, dstDir);

            string dstData = Path.Combine(dstDir, "Data");
            Directory.CreateDirectory(dstData);
            CopyUserDataContents(DataRoot, dstData, overwriteExisting: true);
            CopyUserDataContents(LegacyLocalRoot, dstData, overwriteExisting: false);

            WriteTextSafe(Path.Combine(dstDir, "portable.flag"), $"portable=1\nmigrated={DateTime.Now:O}\n");
            SettingsPersistence.ExportToFile(settings, Path.Combine(dstDir, "settings.json"));

            targetExePath = Path.Combine(dstDir, "InkFlow.exe");
            if (updateDesktopShortcut && File.Exists(targetExePath))
                TryUpdateDesktopShortcut(targetExePath, dstDir);

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void GenerateThawedStartupScript(string filePath, string exePath)
    {
        string normalizedExe = Path.GetFullPath(exePath);
        string script = $"""
@echo off
chcp 65001 >nul
echo ====================================================
echo   InkFlow 流墨教学白板 - 冰点解冻期开机自启配置脚本
echo ====================================================
echo.
echo [说明] 请确认当前机房处于「冰点解冻 (Thawed)」状态后运行本脚本，
echo        脚本将把非还原盘主程序写入系统自启项。
echo        程序路径: {normalizedExe}
echo.
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v "SeewoInkBoard" /t REG_SZ /d "\"{normalizedExe}\"" /f
if errorlevel 1 (
    echo.
    echo [失败] 写入注册表失败，请检查杀毒拦截或使用右键「以管理员身份运行」。
) else (
    echo.
    echo [成功] 已写入开机自启项！重新锁定冰点还原 (Frozen) 后即可永久生效。
)
echo.
pause
""";
        File.WriteAllText(filePath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static void WriteAllTextAtomic(string filePath, string content)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = filePath + ".tmp";
        lock (_fileIoLock)
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, filePath, overwrite: true);
        }
    }

    private static List<string> DiscoverWritableNonSystemDrives(string sysRoot)
    {
        var result = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed)
                    continue;
                string root = NormalizeDriveRoot(d.RootDirectory.FullName);
                if (string.Equals(root, sysRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (d.AvailableFreeSpace < 128L * 1024 * 1024)
                    continue;
                if (IsDirectoryWritable(root))
                    result.Add(root);
            }
        }
        catch { }
        return result;
    }

    private static string? DetectProtectionName()
    {
        (string Key, string Label)[] serviceHints =
        [
            ("DFServ", "Deep Freeze 冰点还原"),
            ("DeepFrz", "Deep Freeze 冰点还原"),
            ("FrzState2k", "Deep Freeze 冰点还原"),
            ("DF6Serv", "Deep Freeze 冰点还原"),
            ("SeewoFreeze", "希沃系统还原 / 冰点"),
            ("SeewoProtect", "希沃系统保护"),
            ("EduFreeze", "教学机房还原保护"),
            ("ShadowDefender", "Shadow Defender 影子系统"),
            ("ShadowSystem", "影子系统还原保护"),
            ("RxService", "机房还原卡保护")
        ];

        foreach (var (keyName, label) in serviceHints)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{keyName}", writable: false);
                if (key != null)
                    return label;
            }
            catch { }
        }

        string[] procHints = ["DFServ", "FrzState2k", "DF5Serv", "DF6Serv", "SeewoFreezeService", "ShadowDefender", "RxService"];
        foreach (string pName in procHints)
        {
            Process[]? procs = null;
            try
            {
                procs = Process.GetProcessesByName(pName);
                if (procs.Length > 0)
                    return pName.Contains("Seewo", StringComparison.OrdinalIgnoreCase)
                        ? "希沃系统还原保护"
                        : "机房还原 / 冰点软件";
            }
            catch { }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        return null;
    }

    private static void MigrateLegacyDataIfMissing(string targetDataRoot, string targetSettingsFile)
    {
        try
        {
            string legacySettings = Path.Combine(LegacyLocalRoot, "settings.json");
            if (!File.Exists(targetSettingsFile) && File.Exists(legacySettings))
            {
                string? dir = Path.GetDirectoryName(targetSettingsFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.Copy(legacySettings, targetSettingsFile, overwrite: false);
            }

            if (!string.Equals(LegacyLocalRoot, targetDataRoot, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(LegacyLocalRoot))
            {
                CopyUserDataContents(LegacyLocalRoot, targetDataRoot, overwriteExisting: false);
            }
        }
        catch { }
    }

    private static void CopyUserDataContents(string srcRoot, string dstRoot, bool overwriteExisting)
    {
        if (string.IsNullOrWhiteSpace(srcRoot) || string.IsNullOrWhiteSpace(dstRoot) ||
            string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(srcRoot))
            return;

        Directory.CreateDirectory(dstRoot);

        foreach (string fileName in new[] { "flashcards.json", "scoreboard.json", "custom_colors.json", "force_sw.flag" })
        {
            try
            {
                string src = Path.Combine(srcRoot, fileName);
                string dst = Path.Combine(dstRoot, fileName);
                if (File.Exists(src) && (overwriteExisting || !File.Exists(dst)))
                    File.Copy(src, dst, overwrite: true);
            }
            catch { }
        }

        foreach (string subDir in new[] { "Stickers", "Autosave", "Snapshots" })
        {
            try
            {
                string src = Path.Combine(srcRoot, subDir);
                string dst = Path.Combine(dstRoot, subDir);
                if (Directory.Exists(src))
                    CopyDirectoryRecursive(src, dst, overwriteExisting);
            }
            catch { }
        }

        // 兼容旧版「我的图片\SeewoInkBoard\AutoSave」截图自动保存目录
        try
        {
            string oldPics = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "SeewoInkBoard",
                "AutoSave");
            if (Directory.Exists(oldPics))
                CopyDirectoryRecursive(oldPics, Path.Combine(dstRoot, "Snapshots"), overwriteExisting: false);
        }
        catch { }
    }

    private static void CopyAppBinariesRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("portable.flag", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("crash.log", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;

            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
        }

        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            string name = Path.GetFileName(sub);
            if (name.Equals("Data", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("_update_tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, name), overwriteExisting: true);
        }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir, bool overwriteExisting)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            string dst = Path.Combine(dstDir, Path.GetFileName(file));
            if (overwriteExisting || !File.Exists(dst))
                File.Copy(file, dst, overwrite: true);
        }

        foreach (string sub in Directory.GetDirectories(srcDir))
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)), overwriteExisting);
    }

    private static void TryUpdateDesktopShortcut(string exePath, string workingDir)
    {
        try
        {
            string lnkPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "InkFlow 流墨教学白板.lnk");
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null)
                return;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = exePath;
            shortcut.WorkingDirectory = workingDir;
            shortcut.Description = "InkFlow 流墨教学白板（非还原盘便携版）";
            shortcut.Save();
        }
        catch { }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".write_probe_{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64, FileOptions.DeleteOnClose))
                fs.WriteByte(0x1);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool WriteTextSafe(string path, string content)
    {
        try
        {
            WriteAllTextAtomic(path, content);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeDriveRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return @"C:\";
        string cleaned = root.Trim();
        if (!cleaned.EndsWith(Path.DirectorySeparatorChar))
            cleaned += Path.DirectorySeparatorChar;
        return cleaned;
    }
}

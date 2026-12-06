using System.IO;
using System.Windows.Media.Imaging;

namespace SeewoInkBoard.Services;

public sealed class StickerItem
{
    public required string FilePath { get; init; }
    public required string Name { get; init; }
    public required string FolderName { get; init; }
}

/// <summary>
/// 贴纸库服务：按贴纸夹（文件夹）分类管理本地 PNG 贴纸，支持新建贴纸夹、保存/读取/删除贴纸。
/// 存储路径：%LocalAppData%\SeewoInkBoard\Stickers\<贴纸夹名>\*.png
/// </summary>
public static class StickerLibraryService
{
    private static readonly string RootDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SeewoInkBoard",
        "Stickers");

    private static readonly string[] DefaultFolders = ["常用贴纸", "学科图表", "课堂印章"];

    public static void EnsureInitialized()
    {
        bool isFirstInit = !Directory.Exists(RootDir);
        Directory.CreateDirectory(RootDir);
        if (isFirstInit)
        {
            foreach (string folder in DefaultFolders)
                Directory.CreateDirectory(Path.Combine(RootDir, folder));
        }
        else if (Directory.GetDirectories(RootDir).Length == 0)
        {
            Directory.CreateDirectory(Path.Combine(RootDir, DefaultFolders[0]));
        }
    }

    public static List<string> GetFolders()
    {
        EnsureInitialized();
        return Directory.GetDirectories(RootDir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .OrderBy(n => Array.IndexOf(DefaultFolders, n) is int idx and >= 0 ? idx : 999)
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? CreateFolder(string rawName)
    {
        EnsureInitialized();
        string safe = SanitizeName(rawName);
        if (string.IsNullOrWhiteSpace(safe))
            return null;

        string dir = Path.Combine(RootDir, safe);
        Directory.CreateDirectory(dir);
        return safe;
    }

    public static string? RenameFolder(string oldName, string newRawName)
    {
        EnsureInitialized();
        string safeOld = SanitizeName(oldName);
        string safeNew = SanitizeName(newRawName);
        if (string.IsNullOrWhiteSpace(safeOld) || string.IsNullOrWhiteSpace(safeNew))
            return null;

        if (string.Equals(safeOld, safeNew, StringComparison.OrdinalIgnoreCase))
            return safeOld;

        string oldDir = Path.Combine(RootDir, safeOld);
        string newDir = Path.Combine(RootDir, safeNew);
        if (!Directory.Exists(oldDir) || Directory.Exists(newDir))
            return null;

        try
        {
            Directory.Move(oldDir, newDir);
            return safeNew;
        }
        catch
        {
            return null;
        }
    }

    public static bool DeleteFolder(string folderName)
    {
        EnsureInitialized();
        var folders = GetFolders();
        if (folders.Count <= 1)
            return false;

        string safe = SanitizeName(folderName);
        if (string.IsNullOrWhiteSpace(safe))
            return false;

        string dir = Path.Combine(RootDir, safe);
        if (!Directory.Exists(dir))
            return false;

        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static List<StickerItem> GetStickers(string folderName)
    {
        EnsureInitialized();
        string dir = Path.Combine(RootDir, SanitizeName(folderName));
        if (!Directory.Exists(dir))
            return [];

        return Directory.GetFiles(dir, "*.png")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(path => new StickerItem
            {
                FilePath = path,
                Name = Path.GetFileNameWithoutExtension(path),
                FolderName = folderName
            })
            .ToList();
    }

    public static string SaveSticker(string folderName, BitmapSource bitmap)
    {
        EnsureInitialized();
        string safeFolder = SanitizeName(folderName);
        if (string.IsNullOrWhiteSpace(safeFolder))
            safeFolder = DefaultFolders[0];

        string dir = Path.Combine(RootDir, safeFolder);
        Directory.CreateDirectory(dir);

        string fileName = $"sticker_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
        string fullPath = Path.Combine(dir, fileName);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
        return fullPath;
    }

    public static void DeleteSticker(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch { }
    }

    public static BitmapImage? LoadBitmap(string filePath, int decodePixelWidth = 0)
    {
        try
        {
            if (!File.Exists(filePath))
                return null;

            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
                bi.DecodePixelWidth = decodePixelWidth;
            bi.UriSource = new Uri(filePath, UriKind.Absolute);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(raw.Trim().Where(c => !invalid.Contains(c)).ToArray());
        return cleaned.Length > 32 ? cleaned[..32] : cleaned;
    }
}

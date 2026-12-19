using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace SeewoInkBoard.Services;

/// <summary>
/// InkFlow 导出 PDF 内嵌的「可编辑源工程」：包含一份不含批注的干净矢量底稿 PDF（原始页/纸张模板），
/// 以及星标、标签、页码起点与归一化矢量笔迹数据。导出文件在任意 PDF 阅读器中仍显示完整批注；
/// 用 InkFlow 再次打开时自动读取内嵌工程，以内嵌底稿作为背景、把批注恢复为原生可继续编辑的墨迹，避免重复/无法擦除。
/// </summary>
public sealed class PdfEditableProject
{
    public int Version { get; set; } = 1;
    public string Title { get; set; } = string.Empty;
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>与 PdfMemorySnapshot 相同结构的归一化批注/星标/首页元数据；WorkspacePages 在导出工程中不参与恢复。</summary>
    public PdfMemoryService.PdfMemorySnapshot? Memory { get; set; }
}

public static class PdfProjectEmbedService
{
    public const string MetadataEntryName = "InkFlowEditable.json";
    public const string BaseEntryName = "InkFlowBase.pdf";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("%PDF-");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] SerializeProject(PdfEditableProject project)
        => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(project, JsonOpts));

    public static PdfEditableProject? DeserializeProject(byte[] json)
    {
        try
        {
            var p = JsonSerializer.Deserialize<PdfEditableProject>(json, JsonOpts);
            return p is { Version: 1 } ? p : null;
        }
        catch { return null; }
    }

    public static string GetExtractedBasePath(string exportedPdfPath)
    {
        string key = PdfMemoryService.GetMemoryFilePath(exportedPdfPath);
        string name = Path.GetFileNameWithoutExtension(key) + ".base.pdf";
        return Path.Combine(AppDataPaths.PdfMemoryDir, "Bases", name);
    }

    public static bool TryReadExportedProject(string pdfPath, out PdfEditableProject? project, out byte[]? basePdfBytes)
    {
        project = null;
        basePdfBytes = null;
        try
        {
            using var doc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
            var catalog = doc.Internals.Catalog;
            var names = catalog.Elements.GetDictionary("/Names");
            var embeddedFiles = names?.Elements.GetDictionary("/EmbeddedFiles");
            var nameArray = embeddedFiles?.Elements.GetArray("/Names");
            if (nameArray == null || nameArray.Elements.Count < 2)
                return false;

            byte[]? json = null;
            byte[]? baseBytes = null;
            for (int i = 0; i + 1 < nameArray.Elements.Count; i += 2)
            {
                string? name = null;
                var nameItem = nameArray.Elements[i];
                string rawName = nameItem?.ToString() ?? string.Empty;
                if (rawName.Length >= 2 && rawName[0] == '(' && rawName[^1] == ')')
                    name = rawName[1..^1];
                else if (rawName.StartsWith("<", StringComparison.Ordinal))
                    name = rawName.Trim('<', '>');
                if (name != MetadataEntryName && name != BaseEntryName)
                    continue;

                PdfDictionary? fileSpec = null;
                var specItem = nameArray.Elements[i + 1];
                if (specItem is PdfReference sr) fileSpec = sr.Value as PdfDictionary;
                else if (specItem is PdfDictionary sd) fileSpec = sd;
                if (fileSpec == null) continue;
                var ef = fileSpec.Elements.GetDictionary("/EF");
                if (ef == null) continue;
                PdfDictionary? streamDict = null;
                var streamRef = ef.Elements["/UF"] ?? ef.Elements["/F"];
                if (streamRef is PdfReference str) streamDict = str.Value as PdfDictionary;
                else if (streamRef is PdfDictionary std) streamDict = std;
                byte[]? data = streamDict?.Stream?.UnfilteredValue;
                if (data == null)
                    continue;
                if (name == MetadataEntryName) json = data;
                else if (name == BaseEntryName) baseBytes = data;
            }

            if (json == null || baseBytes == null || baseBytes.Length < Magic.Length)
                return false;
            for (int i = 0; i < Magic.Length; i++)
                if (baseBytes[i] != Magic[i])
                    return false;
            var parsed = DeserializeProject(json);
            if (parsed == null)
                return false;
            project = parsed;
            basePdfBytes = baseBytes;
            return true;
        }
        catch
        {
            project = null;
            basePdfBytes = null;
            return false;
        }
    }

    public static string WriteExtractedBase(byte[] basePdfBytes, string exportedPdfPath)
    {
        string path = GetExtractedBasePath(exportedPdfPath);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, basePdfBytes);
        File.Move(temp, path, overwrite: true);
        return path;
    }
}

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SeewoInkBoard.Ink;

namespace SeewoInkBoard.Services;

public sealed class UpdateReleaseInfo
{
    public Version Version { get; init; } = new(1, 0, 0);
    public string VersionText { get; init; } = "1.0.0";
    public string Notes { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string FallbackUrl { get; init; } = string.Empty;
    public string PublishedAt { get; init; } = string.Empty;
    public bool IsAirPortalUrl { get; init; }
    public DateTimeOffset? AirPortalExpiresUtc { get; init; }
    public bool IsLinkExpired => AirPortalExpiresUtc.HasValue && DateTimeOffset.UtcNow >= AirPortalExpiresUtc.Value;
    public bool HasUpdate => Version > AutoUpdateService.GetCurrentVersion();
}

/// <summary>
/// 自动更新服务：
/// - 启动时/手动检查 GitHub / update.json 或直接解析 AirPortal 临时下载链接（含 OSS STS Expires 过期检测）
/// - 自动下载更新包（AirPortal 失效时自动回退备用直链）、解压并跳过覆盖 settings.json / custom_colors.json，完整继承用户设置
/// </summary>
public static partial class AutoUpdateService
{
    private const string DefaultFeedUrl = "https://raw.githubusercontent.com/marchgo996-dev/SeewoInkBoard/main/update.json";
    private const string GitHubLatestApiUrl = "https://api.github.com/repos/marchgo996-dev/SeewoInkBoard/releases/latest";

    private static readonly string[] GitHubMirrors =
    [
        "https://ghfast.top/",
        "https://gh-proxy.com/",
        "https://hk.gh-proxy.com/",
        "https://edgeone.gh-proxy.com/",
        "https://ghproxy.net/",
        ""
    ];

    private static List<string> BuildCandidateUrls(string primaryUrl, string fallbackUrl)
    {
        var list = new List<string>();
        void AddUnique(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            string trimmed = candidate.Trim();
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
        }

        void ExpandGitHubUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;
            string raw = url.Trim();

            // 若已是镜像包装链接，先解包出原始 GitHub 地址以便按顺序自动故障切换
            string? unwrappedGh = null;
            foreach (string m in GitHubMirrors)
            {
                if (!string.IsNullOrEmpty(m) && raw.StartsWith(m + "https://", StringComparison.OrdinalIgnoreCase))
                {
                    unwrappedGh = raw[m.Length..];
                    break;
                }
            }

            string target = unwrappedGh ?? raw;
            bool isGh = target.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);

            if (isGh)
            {
                foreach (string m in GitHubMirrors)
                    AddUnique(string.IsNullOrEmpty(m) ? target : m + target);
            }
            else
            {
                AddUnique(raw);
            }
        }

        ExpandGitHubUrl(primaryUrl);
        ExpandGitHubUrl(fallbackUrl);
        return list;
    }

    [GeneratedRegex(@"InkFlow[-_]?v?(\d+\.\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex InkFlowVersionRegex();

    [GeneratedRegex(@"v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex GenericSemverRegex();

    [GeneratedRegex(@"https://file\.airportal\.cn/[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex AirPortalUrlRegex();

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        if (v == null) return new Version(1, 2, 2);
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static string GetCurrentVersionText()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static UpdateReleaseInfo ParseDirectUrl(string rawUrl, string? notes = null, string? explicitVersion = null, string? fallbackUrl = null)
    {
        string url = (rawUrl ?? string.Empty).Trim();
        Version ver = new(0, 0, 0);
        if (!string.IsNullOrWhiteSpace(explicitVersion) && Version.TryParse(NormalizeVer(explicitVersion), out var pv))
        {
            ver = pv;
        }
        else
        {
            var m = InkFlowVersionRegex().Match(url);
            if (!m.Success)
                m = GenericSemverRegex().Match(url);
            if (m.Success && Version.TryParse(NormalizeVer(m.Groups[1].Value), out var uv))
                ver = uv;
        }

        bool isAirPortal = false;
        DateTimeOffset? expiresUtc = null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            isAirPortal = uri.Host.Contains("airportal.cn", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = Uri.UnescapeDataString(pair[..eq]);
                    if (key.Equals("Expires", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = Uri.UnescapeDataString(pair[(eq + 1)..]);
                        if (long.TryParse(val, out long epochSec) && epochSec > 0)
                            expiresUtc = DateTimeOffset.FromUnixTimeSeconds(epochSec);
                        break;
                    }
                }
            }
        }

        return new UpdateReleaseInfo
        {
            Version = ver.Major > 0 ? ver : GetCurrentVersion(),
            VersionText = ver.Major > 0 ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : GetCurrentVersionText(),
            Notes = notes ?? string.Empty,
            DownloadUrl = url,
            FallbackUrl = fallbackUrl?.Trim() ?? string.Empty,
            IsAirPortalUrl = isAirPortal,
            AirPortalExpiresUtc = expiresUtc
        };
    }

    public static async Task<UpdateReleaseInfo?> CheckForUpdateAsync(string? feedOrDirectUrl, CancellationToken ct = default)
    {
        string target = string.IsNullOrWhiteSpace(feedOrDirectUrl) ? DefaultFeedUrl : feedOrDirectUrl.Trim();

        // 若用户直接填入 .zip / AirPortal 下载直链，直接本地解析
        if (target.Contains(".zip", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("file.airportal.cn", StringComparison.OrdinalIgnoreCase))
        {
            return ParseDirectUrl(target, "来自自定义 / AirPortal 下载链接");
        }

        using var http = CreateHttpClient(TimeSpan.FromSeconds(10));

        // 1. 并行竞速读取 update.json 清单（首个返回有效清单的镜像胜出并取消其余请求）
        var feedCandidates = BuildCandidateUrls(target, string.Empty);
        if (feedCandidates.Count > 0)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = feedCandidates.Select(async feedCandidate =>
            {
                try
                {
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(raceCts.Token);
                    reqCts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var resp = await http.GetAsync(feedCandidate, reqCts.Token);
                    if (!resp.IsSuccessStatusCode)
                        return null;
                    string json = await resp.Content.ReadAsStringAsync(reqCts.Token);
                    return ParseFeedJson(json);
                }
                catch
                {
                    return null;
                }
            }).ToList();

            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks);
                tasks.Remove(finished);
                var parsed = await finished;
                if (parsed != null)
                {
                    raceCts.Cancel();
                    return parsed;
                }
            }
        }

        // 2. 自动回退 GitHub Releases API 检查最新版本（如果 Release 说明中带 AirPortal 链接则优先使用）
        try
        {
            using var resp = await http.GetAsync(GitHubLatestApiUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string tag = root.TryGetProperty("tag_name", out var tEl) ? tEl.GetString() ?? "" : "";
                string body = root.TryGetProperty("body", out var bEl) ? bEl.GetString() ?? "" : "";
                string pub = root.TryGetProperty("published_at", out var pEl) ? pEl.GetString() ?? "" : "";

                string ghPortableUrl = string.Empty;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string? name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                        string? dl = asset.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(dl) &&
                            name.Contains("Portable", StringComparison.OrdinalIgnoreCase) &&
                            name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            ghPortableUrl = dl;
                            break;
                        }
                    }
                }

                string airPortalInBody = string.Empty;
                var apMatch = AirPortalUrlRegex().Match(body);
                if (apMatch.Success)
                    airPortalInBody = apMatch.Value;

                string primaryUrl = !string.IsNullOrEmpty(airPortalInBody) ? airPortalInBody : ghPortableUrl;
                string fallbackUrl = !string.IsNullOrEmpty(airPortalInBody) ? ghPortableUrl : string.Empty;
                var info = ParseDirectUrl(primaryUrl, body, tag, fallbackUrl);
                return new UpdateReleaseInfo
                {
                    Version = info.Version,
                    VersionText = info.VersionText,
                    Notes = info.Notes,
                    DownloadUrl = info.DownloadUrl,
                    FallbackUrl = info.FallbackUrl,
                    PublishedAt = pub,
                    IsAirPortalUrl = info.IsAirPortalUrl,
                    AirPortalExpiresUtc = info.AirPortalExpiresUtc
                };
            }
        }
        catch when (!ct.IsCancellationRequested) { }

        return null;
    }

    private static UpdateReleaseInfo? ParseFeedJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string ver = root.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "" : "";
            string notes = root.TryGetProperty("notes", out var nEl) ? nEl.GetString() ?? "" : "";
            string dl = root.TryGetProperty("downloadUrl", out var dEl) ? dEl.GetString() ?? "" : "";
            string fb = root.TryGetProperty("fallbackUrl", out var fEl) ? fEl.GetString() ?? "" : "";
            string pub = root.TryGetProperty("publishedAt", out var pEl) ? pEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(ver) && string.IsNullOrWhiteSpace(dl))
                return null;

            var info = ParseDirectUrl(dl, notes, ver, fb);
            return new UpdateReleaseInfo
            {
                Version = info.Version,
                VersionText = info.VersionText,
                Notes = info.Notes,
                DownloadUrl = info.DownloadUrl,
                FallbackUrl = info.FallbackUrl,
                PublishedAt = pub,
                IsAirPortalUrl = info.IsAirPortalUrl,
                AirPortalExpiresUtc = info.AirPortalExpiresUtc
            };
        }
        catch
        {
            return null;
        }
    }

    public static async Task DownloadAndLaunchUpdaterAsync(
        UpdateReleaseInfo info,
        AppSettings settings,
        IProgress<(double Percent, string Message)>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl) && string.IsNullOrWhiteSpace(info.FallbackUrl))
            throw new InvalidOperationException("未找到可用的更新压缩包下载地址。");

        string chosenUrl = info.DownloadUrl;
        if (info.IsLinkExpired)
        {
            if (!string.IsNullOrWhiteSpace(info.FallbackUrl))
            {
                chosenUrl = info.FallbackUrl;
                progress?.Report((5, "AirPortal 临时签名已过期，正在自动切换备用高速链接..."));
            }
            else
            {
                string expLocal = info.AirPortalExpiresUtc!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                throw new InvalidOperationException($"该 AirPortal 临时下载链接已于 {expLocal} 过期（OSS STS 临时令牌失效），请重新获取最新 AirPortal 链接或配置备用直链。");
            }
        }

        string tempRoot = Path.Combine(AppDataPaths.UpdateTempRoot, $"InkFlow_Update_{info.VersionText}_{Guid.NewGuid():N}"[..32]);
        Directory.CreateDirectory(tempRoot);
        string zipPath = Path.Combine(tempRoot, "update.zip");
        string extractDir = Path.Combine(tempRoot, "extracted");

        await DownloadZipWithFallbackAsync(chosenUrl, info.FallbackUrl, zipPath, progress, ct);

        ct.ThrowIfCancellationRequested();
        progress?.Report((82, "正在解压更新包..."));

        Directory.CreateDirectory(extractDir);
        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

        // 兼容包内含单层子目录（如 InkFlow-v1.2.3/InkFlow.exe）或根目录直接包含 InkFlow.exe
        string payloadDir = FindPayloadRoot(extractDir);

        progress?.Report((92, "正在备份并继承现有用户设置..."));
        SettingsPersistence.Save(settings);

        string targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(targetDir, "InkFlow.exe");
        int pid = Environment.ProcessId;

        // 写出自动升级批处理脚本：等待主进程退出后拷贝更新文件，严格排除 settings.json 与 custom_colors.json 保持配置继承，随后重启软件
        string scriptPath = Path.Combine(tempRoot, "apply_update.cmd");
        string bat = $"""
@echo off
chcp 65001 >nul
set "SRC={payloadDir}"
set "DST={targetDir}"
set "EXE={currentExe}"
:wait_pid
tasklist /FI "PID eq {pid}" 2>nul | find /I "{pid}" >nul
if not errorlevel 1 (
    timeout /t 1 /nobreak >nul
    goto wait_pid
)
robocopy "%SRC%" "%DST%" /E /R:4 /W:1 /NFL /NDL /NJH /NJS /XD Data _update_tmp /XF settings.json custom_colors.json portable.flag inkflow_vault.flag >nul
if exist "%EXE%" (
    start "" "%EXE%"
)
timeout /t 2 /nobreak >nul
rmdir /S /Q "{tempRoot}" >nul 2>nul
""";
        File.WriteAllText(scriptPath, bat, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        progress?.Report((100, "更新包已就绪，即将重启 InkFlow 完成升级..."));
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{scriptPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static async Task<List<(string Url, double BytesPerSec)>> RankCandidatesBySpeedAsync(
        List<string> candidates,
        IProgress<(double Percent, string Message)>? progress,
        CancellationToken ct)
    {
        if (candidates.Count <= 1)
            return candidates.Select(c => (c, 0.0)).ToList();

        progress?.Report((3, $"正在并行测速 {candidates.Count} 个下载节点，自动选择最快链接..."));

        const int probeBytes = 262144; // 256 KB
        var probeTasks = candidates.Select(async candidate =>
        {
            try
            {
                using var http = CreateHttpClient(TimeSpan.FromSeconds(5));
                using var req = new HttpRequestMessage(HttpMethod.Get, candidate);
                req.Headers.Range = new RangeHeaderValue(0, probeBytes - 1);
                if (candidate.Contains("airportal.cn", StringComparison.OrdinalIgnoreCase))
                    req.Headers.Referrer = new Uri("https://airportal.cn/");

                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(5));

                var sw = Stopwatch.StartNew();
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                if (!resp.IsSuccessStatusCode)
                    return (Url: candidate, Ok: false, BytesPerSec: 0.0);

                await using var stream = await resp.Content.ReadAsStreamAsync(probeCts.Token);
                var buf = new byte[32768];
                int totalRead = 0;
                int b0 = -1, b1 = -1;

                while (totalRead < probeBytes && sw.Elapsed.TotalSeconds < 2.5)
                {
                    int toRead = Math.Min(buf.Length, probeBytes - totalRead);
                    int n = await stream.ReadAsync(buf.AsMemory(0, toRead), probeCts.Token);
                    if (n <= 0)
                        break;

                    if (totalRead == 0)
                        b0 = buf[0];
                    if (totalRead <= 1 && totalRead + n > 1)
                        b1 = buf[1 - totalRead];

                    totalRead += n;
                }

                sw.Stop();
                if (totalRead < 4 || b0 != 'P' || b1 != 'K')
                    return (Url: candidate, Ok: false, BytesPerSec: 0.0);

                double speed = totalRead / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                return (Url: candidate, Ok: true, BytesPerSec: speed);
            }
            catch
            {
                return (Url: candidate, Ok: false, BytesPerSec: 0.0);
            }
        }).ToList();

        var results = await Task.WhenAll(probeTasks);
        var valid = results.Where(r => r.Ok).OrderByDescending(r => r.BytesPerSec).Select(r => (r.Url, r.BytesPerSec)).ToList();
        var failed = results.Where(r => !r.Ok).Select(r => (r.Url, 0.0)).ToList();

        if (valid.Count > 0)
        {
            string bestHost = Uri.TryCreate(valid[0].Url, UriKind.Absolute, out var u) ? u.Host : "最快节点";
            progress?.Report((5, $"测速完成，已选最快节点：{bestHost}（约 {valid[0].BytesPerSec / 1048576.0:0.1} MB/s）"));
        }

        valid.AddRange(failed);
        return valid;
    }

    private static async Task DownloadZipWithFallbackAsync(
        string url,
        string fallbackUrl,
        string destPath,
        IProgress<(double Percent, string Message)>? progress,
        CancellationToken ct)
    {
        var candidates = BuildCandidateUrls(url, fallbackUrl);
        if (candidates.Count == 0)
            throw new InvalidOperationException("未找到可用的更新压缩包下载地址。");

        var ranked = await RankCandidatesBySpeedAsync(candidates, progress, ct);

        Exception? lastErr = null;
        for (int i = 0; i < ranked.Count; i++)
        {
            string candidate = ranked[i].Url;
            string hostLabel = Uri.TryCreate(candidate, UriKind.Absolute, out var u) ? u.Host : "下载节点";
            try
            {
                if (File.Exists(destPath))
                    File.Delete(destPath);

                using var http = CreateHttpClient(TimeSpan.FromMinutes(3));
                if (candidate.Contains("airportal.cn", StringComparison.OrdinalIgnoreCase))
                    http.DefaultRequestHeaders.Referrer = new Uri("https://airportal.cn/");

                progress?.Report((5, $"正在连接节点 {i + 1}/{ranked.Count}（{hostLabel}）..."));

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(12));
                using var resp = await http.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");

                long? totalBytes = resp.Content.Headers.ContentLength;
                await using (var remoteStream = await resp.Content.ReadAsStreamAsync(connectCts.Token))
                await using (var fs = File.Create(destPath))
                {
                    var buf = new byte[65536];
                    long received = 0;
                    long lastReportedBytes = 0;
                    var speedSw = Stopwatch.StartNew();
                    double lastElapsedSec = 0;
                    double currentSpeedBytesPerSec = ranked[i].BytesPerSec;

                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(15));
                        int read = await remoteStream.ReadAsync(buf, readCts.Token);
                        if (read <= 0)
                            break;

                        await fs.WriteAsync(buf.AsMemory(0, read), ct);
                        received += read;

                        double nowSec = speedSw.Elapsed.TotalSeconds;
                        double dt = nowSec - lastElapsedSec;
                        if (dt >= 0.3)
                        {
                            double instSpeed = (received - lastReportedBytes) / dt;
                            currentSpeedBytesPerSec = currentSpeedBytesPerSec > 0
                                ? currentSpeedBytesPerSec * 0.4 + instSpeed * 0.6
                                : instSpeed;
                            lastReportedBytes = received;
                            lastElapsedSec = nowSec;
                        }

                        double speedMbps = currentSpeedBytesPerSec / 1048576.0;
                        if (totalBytes is > 0)
                        {
                            double pct = Math.Clamp(received * 78.0 / totalBytes.Value, 5, 78);
                            progress?.Report((pct, $"[{hostLabel}] 正在下载 ({received / 1048576.0:0.1} / {totalBytes.Value / 1048576.0:0.1} MB · {speedMbps:0.1} MB/s)..."));
                        }
                        else
                        {
                            progress?.Report((35, $"[{hostLabel}] 正在下载 ({received / 1048576.0:0.1} MB · {speedMbps:0.1} MB/s)..."));
                        }
                    }
                }

                // 校验 ZIP 文件头 magic "PK"（防止下回 HTML 提示页）
                await using (var checkFs = File.OpenRead(destPath))
                {
                    if (checkFs.Length < 4)
                        throw new InvalidDataException("下载的文件为空，无法解压。");
                    int b0 = checkFs.ReadByte();
                    int b1 = checkFs.ReadByte();
                    if (b0 != 'P' || b1 != 'K')
                        throw new InvalidDataException("下载链接返回的不是有效 ZIP 更新包。");
                }

                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                if (i < ranked.Count - 1)
                {
                    progress?.Report((8, $"节点 {i + 1}/{ranked.Count}（{hostLabel}）超时或失败，正在自动切换下一最快节点..."));
                }
            }
        }

        throw new InvalidOperationException($"所有下载镜像均超时或失败（最后错误：{lastErr?.Message}）。");
    }

    private static string FindPayloadRoot(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, "InkFlow.exe")))
            return extractDir;

        var subDirs = Directory.GetDirectories(extractDir);
        foreach (string sub in subDirs)
        {
            if (File.Exists(Path.Combine(sub, "InkFlow.exe")))
                return sub;
        }
        return extractDir;
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) InkFlow-Updater/1.2");
        return client;
    }

    private static string NormalizeVer(string raw)
    {
        string s = raw.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s;
    }
}

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SeewoInkBoard.Services;

public sealed class ChmlFrpTunnelInfo
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public string Node { get; init; } = "";
    public string Type { get; init; } = "tcp";
    public string LocalIp { get; init; } = "127.0.0.1";
    public int LocalPort { get; init; }
    public string RemotePortOrDomain { get; init; } = "";
    public string NodeIp { get; init; } = "";

    public string DisplayName =>
        $"[{Type.ToUpperInvariant()}] {Name} · 本地 {LocalPort} → {RemotePortOrDomain} ({Node})";
}

/// <summary>
/// ChmlFrp 内网穿透管理服务（零额外依赖）：
/// - 支持从本地/便携目录自动定位 frpc.exe；
/// - 支持通过 ChmlFrp API v2 (cf-v2.uapis.cn) 使用用户 Token 拉取隧道列表与配置；
/// - 按 key 管理子进程生命周期（phonecast / boardshare），关闭或退出软件时自动清理。
/// </summary>
public sealed class ChmlFrpService
{
    public static ChmlFrpService Instance { get; } = new();

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly object _gate = new();
    private readonly Dictionary<string, Process> _running = new(StringComparer.OrdinalIgnoreCase);

    private ChmlFrpService() { }

    public bool IsRunning(string key)
    {
        lock (_gate)
        {
            if (_running.TryGetValue(key, out var p))
            {
                try { return !p.HasExited; }
                catch { return false; }
            }
            return false;
        }
    }

    public static string? ResolveFrpcExePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string trimmed = configuredPath.Trim().Trim('"');
            if (File.Exists(trimmed))
                return trimmed;
        }

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "frpc.exe"),
            Path.Combine(baseDir, "Tools", "frpc.exe"),
            Path.Combine(AppDataPaths.DataRoot, "frpc", "frpc.exe"),
            Path.Combine(AppDataPaths.DataRoot, "frpc.exe")
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return c;
        }
        return null;
    }

    /// <summary>
    /// 从 ChmlFrp 生成的 frpc.ini 或 frpc.toml 文本中自动推断公网访问地址。
    /// </summary>
    public static string TryInferPublicUrl(string? configText, bool preferHttps)
    {
        if (string.IsNullOrWhiteSpace(configText))
            return "";

        string serverAddr = "";
        string remotePort = "";
        string customDomain = "";
        string proxyType = "";

        // 兼容 INI (key = val) 与 TOML (key = "val" / key = ["domain"])
        var mServer = Regex.Match(configText, @"(?mi)^\s*(?:server_addr|serverAddr)\s*=\s*[""']?([^""'\r\n#\s]+)");
        if (mServer.Success) serverAddr = mServer.Groups[1].Value.Trim();

        var mPort = Regex.Match(configText, @"(?mi)^\s*(?:remote_port|remotePort)\s*=\s*[""']?(\d+)");
        if (mPort.Success) remotePort = mPort.Groups[1].Value.Trim();

        var mDomain = Regex.Match(configText, @"(?mi)^\s*(?:custom_domains|customDomains)\s*=\s*\[?\s*[""']?([^""',\r\n\]#\s]+)");
        if (mDomain.Success) customDomain = mDomain.Groups[1].Value.Trim();

        var mType = Regex.Match(configText, @"(?mi)^\s*type\s*=\s*[""']?([a-zA-Z]+)");
        if (mType.Success) proxyType = mType.Groups[1].Value.Trim().ToLowerInvariant();

        string scheme = proxyType switch
        {
            "https" => "https",
            "http" => "http",
            _ => preferHttps ? "https" : "http"
        };

        if (!string.IsNullOrEmpty(customDomain))
        {
            if (proxyType is "http" or "https" || string.IsNullOrEmpty(remotePort))
                return $"{scheme}://{customDomain}/";
            return $"{scheme}://{customDomain}:{remotePort}/";
        }

        if (!string.IsNullOrEmpty(serverAddr) && !string.IsNullOrEmpty(remotePort))
            return $"{scheme}://{serverAddr}:{remotePort}/";

        return "";
    }

    /// <summary>
    /// 调用 ChmlFrp API v2 获取当前 Token 名下的隧道列表。
    /// </summary>
    public static async Task<(bool Ok, List<ChmlFrpTunnelInfo> Tunnels, string Message)> FetchTunnelsAsync(
        string userToken,
        CancellationToken ct = default)
    {
        string token = userToken.Trim();
        if (string.IsNullOrEmpty(token))
            return (false, new List<ChmlFrpTunnelInfo>(), "请先填写 ChmlFrp 用户 Token");

        try
        {
            string url = $"https://cf-v2.uapis.cn/tunnel?token={Uri.EscapeDataString(token)}";
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<ChmlFrpTunnelInfo>(), $"接口返回 HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("state", out var stateEl) &&
                !string.Equals(stateEl.GetString(), "success", StringComparison.OrdinalIgnoreCase))
            {
                string msg = root.TryGetProperty("msg", out var msgEl) ? msgEl.GetString() ?? "拉取失败" : "拉取失败";
                return (false, new List<ChmlFrpTunnelInfo>(), msg);
            }

            var list = new List<ChmlFrpTunnelInfo>();
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataEl.EnumerateArray())
                {
                    int id = ReadInt(item, "id");
                    string name = ReadString(item, "name");
                    string node = ReadString(item, "node");
                    string type = ReadString(item, "type");
                    if (string.IsNullOrEmpty(type)) type = "tcp";
                    string localIp = ReadString(item, "localip");
                    if (string.IsNullOrEmpty(localIp)) localIp = "127.0.0.1";
                    int localPort = ReadInt(item, "nport");
                    if (localPort <= 0) localPort = ReadInt(item, "local_port");
                    string dorp = ReadString(item, "dorp");
                    if (string.IsNullOrEmpty(dorp)) dorp = ReadString(item, "remote_port");
                    string nodeIp = ReadString(item, "ip");
                    if (string.IsNullOrEmpty(nodeIp)) nodeIp = ReadString(item, "node_ip");

                    list.Add(new ChmlFrpTunnelInfo
                    {
                        Id = id,
                        Name = name,
                        Node = node,
                        Type = type,
                        LocalIp = localIp,
                        LocalPort = localPort,
                        RemotePortOrDomain = dorp,
                        NodeIp = nodeIp
                    });
                }
            }

            if (list.Count == 0)
                return (true, list, "已连接，但该账号下暂无隧道");
            return (true, list, $"成功拉取 {list.Count} 条隧道");
        }
        catch (TaskCanceledException)
        {
            return (false, new List<ChmlFrpTunnelInfo>(), "请求 ChmlFrp 接口超时，请检查网络");
        }
        catch (Exception ex)
        {
            return (false, new List<ChmlFrpTunnelInfo>(), $"拉取隧道失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 拉取指定隧道的 frpc 配置文本；若 API 未直接返回配置正文，则根据隧道元数据合成标准 INI 配置。
    /// </summary>
    public static async Task<(bool Ok, string ConfigText, string Message)> FetchTunnelConfigAsync(
        string userToken,
        ChmlFrpTunnelInfo tunnel,
        CancellationToken ct = default)
    {
        string token = userToken.Trim();
        if (string.IsNullOrEmpty(token))
            return (false, "", "缺少 ChmlFrp Token");

        try
        {
            string url = $"https://cf-v2.uapis.cn/tunnel_config?token={Uri.EscapeDataString(token)}&node={Uri.EscapeDataString(tunnel.Node)}&tunnel_names={Uri.EscapeDataString(tunnel.Name)}";
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.String)
                {
                    string cfg = dataEl.GetString() ?? "";
                    if (cfg.Contains("[common]", StringComparison.OrdinalIgnoreCase) || cfg.Contains("serverAddr", StringComparison.OrdinalIgnoreCase))
                        return (true, cfg.Trim(), "已获取官方隧道配置");
                }
            }
        }
        catch
        {
            // 网络或接口路径差异时降级为标准模板合成
        }

        string fallback = BuildFallbackIni(token, tunnel);
        return (true, fallback, "已生成标准 INI 配置（如无法连通请从面板复制粘贴）");
    }

    private static string BuildFallbackIni(string token, ChmlFrpTunnelInfo t)
    {
        string serverAddr = !string.IsNullOrWhiteSpace(t.NodeIp) ? t.NodeIp : t.Node;
        var sb = new StringBuilder();
        sb.AppendLine("[common]");
        sb.AppendLine($"server_addr = {serverAddr}");
        sb.AppendLine("server_port = 7000");
        sb.AppendLine("tls_enable = false");
        sb.AppendLine($"user = {token}");
        sb.AppendLine();
        sb.AppendLine($"[{t.Name}]");
        sb.AppendLine($"type = {t.Type.ToLowerInvariant()}");
        sb.AppendLine($"local_ip = {t.LocalIp}");
        sb.AppendLine($"local_port = {t.LocalPort}");
        if (t.Type.Equals("http", StringComparison.OrdinalIgnoreCase) || t.Type.Equals("https", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine($"custom_domains = {t.RemotePortOrDomain}");
        else
            sb.AppendLine($"remote_port = {t.RemotePortOrDomain}");
        return sb.ToString();
    }

    public async Task<(bool Ok, string Message)> StartTunnelAsync(
        string key,
        string configText,
        string? frpcPathOverride,
        Action<string>? onStatus = null)
    {
        StopTunnel(key);

        if (string.IsNullOrWhiteSpace(configText))
            return (false, "隧道配置为空，请先在穿透配置中填入 frpc.ini/toml 或用 Token 拉取");

        string? exePath = ResolveFrpcExePath(frpcPathOverride);
        if (exePath == null)
            return (false, "未找到 frpc.exe，请在穿透配置中指定路径（或放到软件目录）");

        string runDir = Path.Combine(AppDataPaths.DataRoot, "frpc_run");
        Directory.CreateDirectory(runDir);
        bool isToml = configText.Contains("serverAddr", StringComparison.OrdinalIgnoreCase);
        string ext = isToml ? "toml" : "ini";
        string cfgPath = Path.Combine(runDir, $"chmlfrp_{key}.{ext}");
        AppDataPaths.WriteAllTextAtomic(cfgPath, configText);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"-c \"{cfgPath}\"",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? runDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        try
        {
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var readyTcs = new TaskCompletionSource<(bool Ok, string Msg)>(TaskCreationOptions.RunContinuationsAsynchronously);

            void HandleLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                string lower = line.ToLowerInvariant();
                if (lower.Contains("start proxy success") || lower.Contains("代理启动成功"))
                {
                    onStatus?.Invoke("ChmlFrp 公网穿透已连通 ✓");
                    readyTcs.TrySetResult((true, "ChmlFrp 公网穿透已连通 ✓"));
                }
                else if (lower.Contains("login to server success") || lower.Contains("登录服务器成功"))
                {
                    onStatus?.Invoke("已登录 ChmlFrp 节点，正在启动隧道...");
                }
                else if (lower.Contains("login to server failed") || lower.Contains("start error") || lower.Contains("port already used") || lower.Contains("token"))
                {
                    if (lower.Contains("fail") || lower.Contains("error") || lower.Contains("already used"))
                    {
                        string shortMsg = line.Length > 100 ? line[..100] : line;
                        onStatus?.Invoke($"穿透异常：{shortMsg}");
                        readyTcs.TrySetResult((false, shortMsg));
                    }
                }
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
            proc.Exited += (_, _) =>
            {
                readyTcs.TrySetResult((false, "frpc 进程已意外退出，请检查配置文件"));
            };

            if (!proc.Start())
                return (false, "无法启动 frpc.exe");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (_gate)
            {
                _running[key] = proc;
            }

            onStatus?.Invoke("正在连接 ChmlFrp 节点...");
            var completed = await Task.WhenAny(readyTcs.Task, Task.Delay(5000)).ConfigureAwait(false);
            if (completed == readyTcs.Task)
                return await readyTcs.Task.ConfigureAwait(false);

            return proc.HasExited
                ? (false, "frpc 启动失败，请检查配置与网络")
                : (true, "frpc 已在后台运行，正在等待节点响应...");
        }
        catch (Exception ex)
        {
            return (false, $"启动 frpc 失败：{ex.Message}");
        }
    }

    public void StopTunnel(string key)
    {
        Process? proc = null;
        lock (_gate)
        {
            if (_running.TryGetValue(key, out proc))
                _running.Remove(key);
        }

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
    }

    public void StopAll()
    {
        List<Process> procs;
        lock (_gate)
        {
            procs = _running.Values.ToList();
            _running.Clear();
        }

        foreach (var p in procs)
        {
            try
            {
                if (!p.HasExited)
                    p.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }
    }

    private static string ReadString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return "";
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            _ => ""
        };
    }

    private static int ReadInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int sv)) return sv;
        return 0;
    }
}

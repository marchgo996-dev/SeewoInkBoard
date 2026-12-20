using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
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
        $"#{Id} [{Type.ToUpperInvariant()}] {Name} · 本地 {LocalPort} → {RemotePortOrDomain} ({Node})";
}

/// <summary>
/// ME Frp (https://www.mefrp.com/) 内网穿透管理服务（零额外依赖）：
/// - 支持自动定位 mefrpc.exe / frpc.exe；
/// - 支持通过 ME Frp 5.0 开放 API (https://api.mefrp.com) 使用 Bearer Token 拉取隧道列表与 TOML 配置；
/// - 支持两种启动方式：配置文件 (-c frpc.toml/ini) 与 ME Frp 快捷参数 (-t frpToken -p proxyId)；
/// - 按 key 管理子进程生命周期（phonecast / boardshare），关闭或退出软件时自动清理。
/// </summary>
public sealed class ChmlFrpService
{
    public static ChmlFrpService Instance { get; } = new();

    private const string ApiBase = "https://api.mefrp.com";
    private const string ApiUserAgent = "InkFlow/1.2 (SeewoInkBoard)";

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly object _gate = new();
    private readonly Dictionary<string, Process> _running = new(StringComparer.OrdinalIgnoreCase);

    private ChmlFrpService() { }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ApiUserAgent);
        return client;
    }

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
            Path.Combine(baseDir, "mefrpc.exe"),
            Path.Combine(baseDir, "frpc.exe"),
            Path.Combine(baseDir, "Tools", "mefrpc.exe"),
            Path.Combine(baseDir, "Tools", "frpc.exe"),
            Path.Combine(AppDataPaths.DataRoot, "mefrp", "mefrpc.exe"),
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
    /// 从 ME Frp 生成的 frpc.toml 或 frpc.ini 文本中自动推断公网访问地址。
    /// </summary>
    public static string TryInferPublicUrl(string? configText, bool preferHttps)
    {
        if (string.IsNullOrWhiteSpace(configText))
            return "";

        string serverAddr = "";
        string remotePort = "";
        string customDomain = "";
        string proxyType = "";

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
    /// 调用 ME Frp 5.0 开放 API 获取当前 Bearer Token 名下的隧道列表。
    /// </summary>
    public static async Task<(bool Ok, List<ChmlFrpTunnelInfo> Tunnels, string Message)> FetchTunnelsAsync(
        string apiToken,
        CancellationToken ct = default)
    {
        string token = apiToken.Trim();
        if (string.IsNullOrEmpty(token))
            return (false, new List<ChmlFrpTunnelInfo>(), "请先填写 ME Frp API Token");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/api/auth/proxy/list");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("User-Agent", ApiUserAgent);

            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode == 401)
                    return (false, new List<ChmlFrpTunnelInfo>(), "HTTP 401：ME Frp 个人中心的密钥是 frpToken（启动密钥），不能用于 API 拉取。请直接填到下方「frpToken + 隧道 ID」或直接粘贴面板里的 TOML/INI 配置文件即可！");
                return (false, new List<ChmlFrpTunnelInfo>(), $"ME Frp 接口返回 HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number && codeEl.GetInt32() != 200)
            {
                string msg = ReadString(root, "message", "msg");
                return (false, new List<ChmlFrpTunnelInfo>(), string.IsNullOrEmpty(msg) ? "拉取隧道失败" : msg);
            }

            var list = new List<ChmlFrpTunnelInfo>();
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataEl.EnumerateArray())
                {
                    int id = ReadInt(item, "proxyId", "id");
                    string name = ReadString(item, "proxyName", "name");
                    string node = ReadString(item, "nodeName", "node");
                    string type = ReadString(item, "proxyType", "type");
                    if (string.IsNullOrEmpty(type)) type = "tcp";
                    string localIp = ReadString(item, "localIp", "local_ip", "localip");
                    if (string.IsNullOrEmpty(localIp)) localIp = "127.0.0.1";
                    int localPort = ReadInt(item, "localPort", "local_port", "nport");
                    string remote = ReadString(item, "remotePort", "remote_port", "domain", "customDomain", "dorp");
                    string nodeIp = ReadString(item, "nodeHostname", "nodeIp", "node_ip", "ip");

                    list.Add(new ChmlFrpTunnelInfo
                    {
                        Id = id,
                        Name = name,
                        Node = node,
                        Type = type,
                        LocalIp = localIp,
                        LocalPort = localPort,
                        RemotePortOrDomain = remote,
                        NodeIp = nodeIp
                    });
                }
            }

            if (list.Count == 0)
                return (true, list, "已连接 ME Frp，但该账号下暂无隧道");
            return (true, list, $"成功拉取 {list.Count} 条 ME Frp 隧道");
        }
        catch (TaskCanceledException)
        {
            return (false, new List<ChmlFrpTunnelInfo>(), "请求 ME Frp 接口超时，请检查网络");
        }
        catch (Exception ex)
        {
            return (false, new List<ChmlFrpTunnelInfo>(), $"拉取隧道失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 通过 ME Frp 5.0 API 获取单条隧道的 TOML 配置文件。
    /// </summary>
    public static async Task<(bool Ok, string ConfigText, string Message)> FetchTunnelConfigAsync(
        string apiToken,
        ChmlFrpTunnelInfo tunnel,
        CancellationToken ct = default)
    {
        string token = apiToken.Trim();
        if (string.IsNullOrEmpty(token))
            return (false, "", "缺少 ME Frp API Token");

        try
        {
            string body = JsonSerializer.Serialize(new { proxyId = tunnel.Id, format = "TOML" });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/api/auth/proxy/config")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("User-Agent", ApiUserAgent);

            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, "", $"获取配置失败（HTTP {(int)resp.StatusCode}），你也可使用 frpToken + 隧道 ID 快捷启动");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var dataEl))
            {
                if (dataEl.ValueKind == JsonValueKind.Object && dataEl.TryGetProperty("config", out var cfgEl) && cfgEl.ValueKind == JsonValueKind.String)
                {
                    string cfg = cfgEl.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(cfg))
                        return (true, cfg.Trim(), "已获取 ME Frp 官方隧道配置");
                }
                else if (dataEl.ValueKind == JsonValueKind.String)
                {
                    string cfg = dataEl.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(cfg))
                        return (true, cfg.Trim(), "已获取 ME Frp 官方隧道配置");
                }
            }

            string errMsg = ReadString(root, "message", "msg");
            return (false, "", string.IsNullOrEmpty(errMsg) ? "未返回配置正文，可直接用 frpToken + 隧道 ID 启动" : errMsg);
        }
        catch (Exception ex)
        {
            return (false, "", $"获取配置异常：{ex.Message}（也可直接使用 frpToken + 隧道 ID 启动）");
        }
    }

    public async Task<(bool Ok, string Message)> StartTunnelAsync(
        string key,
        string configText,
        string? frpcPathOverride,
        Action<string>? onStatus = null,
        string? frpToken = null,
        string? proxyId = null,
        int? overrideLocalPort = null)
    {
        StopTunnel(key);

        bool hasConfig = !string.IsNullOrWhiteSpace(configText);
        bool hasQuickArgs = !string.IsNullOrWhiteSpace(frpToken) && !string.IsNullOrWhiteSpace(proxyId);
        if (!hasConfig && !hasQuickArgs)
            return (false, "请先填入 ME Frp 配置文本，或填写 frpToken + 隧道 ID");

        string? exePath = ResolveFrpcExePath(frpcPathOverride);
        if (exePath == null)
            return (false, "未找到 mefrpc.exe / frpc.exe，请在穿透配置中指定路径（或放到软件目录）");

        string runDir = Path.Combine(AppDataPaths.DataRoot, "frpc_run");
        Directory.CreateDirectory(runDir);

        string args;
        if (hasConfig)
        {
            string effectiveConfig = overrideLocalPort is >= 1 and <= 65535
                ? RewriteLocalEndpoint(configText, overrideLocalPort.Value)
                : configText;
            bool isToml = effectiveConfig.Contains("serverAddr", StringComparison.OrdinalIgnoreCase) ||
                          effectiveConfig.Contains("[[proxies]]", StringComparison.OrdinalIgnoreCase);
            string ext = isToml ? "toml" : "ini";
            string cfgPath = Path.Combine(runDir, $"mefrp_{key}.{ext}");
            AppDataPaths.WriteAllTextAtomic(cfgPath, effectiveConfig);
            args = $"-c \"{cfgPath}\"";
        }
        else
        {
            string exeName = Path.GetFileName(exePath);
            if (!exeName.Contains("mefrpc", StringComparison.OrdinalIgnoreCase))
                return (false, "当前使用内置开源 frpc 核心，请直接从 ME Frp 面板复制隧道的 TOML/INI 配置文件粘贴到配置框即可（无需下载外部客户端）");
            args = $"-t \"{frpToken!.Trim()}\" -p \"{proxyId!.Trim()}\"";
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = args,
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
            bool proxyStarted = false;

            void HandleLine(string? rawLine)
            {
                if (string.IsNullOrWhiteSpace(rawLine)) return;
                string line = CleanFrpcLogLine(rawLine);
                if (string.IsNullOrWhiteSpace(line)) return;
                string lower = line.ToLowerInvariant();
                if (lower.Contains("start proxy success") || lower.Contains("代理启动成功"))
                {
                    proxyStarted = true;
                    onStatus?.Invoke("ME Frp 公网穿透已连通 ✓");
                    readyTcs.TrySetResult((true, "ME Frp 公网穿透已连通 ✓"));
                }
                else if (lower.Contains("login to server success") || lower.Contains("登录服务器成功"))
                {
                    if (!proxyStarted)
                        onStatus?.Invoke("已登录 ME Frp 节点，正在启动隧道...");
                }
                else if (!proxyStarted &&
                         (lower.Contains("login to server failed") || lower.Contains("start error") ||
                          lower.Contains("port already used") || lower.Contains("fail") || lower.Contains("error")))
                {
                    string shortMsg = line.Length > 90 ? line[..90] : line;
                    onStatus?.Invoke($"穿透异常：{shortMsg}");
                    readyTcs.TrySetResult((false, shortMsg));
                }
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
            proc.Exited += (_, _) =>
            {
                readyTcs.TrySetResult((false, "mefrpc/frpc 进程已意外退出，请检查配置或密钥"));
            };

            if (!proc.Start())
                return (false, "无法启动 mefrpc.exe / frpc.exe");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (_gate)
            {
                _running[key] = proc;
            }

            onStatus?.Invoke("正在连接 ME Frp 节点...");
            var completed = await Task.WhenAny(readyTcs.Task, Task.Delay(5000)).ConfigureAwait(false);
            if (completed == readyTcs.Task)
                return await readyTcs.Task.ConfigureAwait(false);

            return proc.HasExited
                ? (false, "mefrpc/frpc 启动失败，请检查配置与网络")
                : (true, "ME Frp 已在后台运行，正在等待节点响应...");
        }
        catch (Exception ex)
        {
            return (false, $"启动 ME Frp 客户端失败：{ex.Message}");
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

    /// <summary>
    /// 自动将客户端侧 localIP / localPort 映射到 InkFlow 实际监听端口（ME Frp 仅校验服务端隧道元信息，不影响认证）。
    /// </summary>
    private static string RewriteLocalEndpoint(string configText, int localPort)
    {
        string result = Regex.Replace(
            configText,
            @"(?mi)^(\s*(?:localIP|local_ip)\s*=\s*)(['""]?)[^'""\r\n#\s]+(\2)",
            m =>
            {
                string quote = m.Groups[2].Value;
                return $"{m.Groups[1].Value}{quote}127.0.0.1{quote}";
            });

        result = Regex.Replace(
            result,
            @"(?mi)^(\s*(?:localPort|local_port)\s*=\s*)['""]?\d+['""]?",
            $"${{1}}{localPort}");

        return result;
    }

    private static string CleanFrpcLogLine(string rawLine)
    {
        string noAnsi = Regex.Replace(rawLine, @"\x1b\[[0-9;]*m", "");
        noAnsi = Regex.Replace(noAnsi, @"^\s*\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}(?:\.\d+)?\s+\[[A-Z]\]\s+(?:\[[^\]]+\]\s*)+", "");
        return noAnsi.Trim();
    }

    private static string ReadString(JsonElement obj, params string[] props)
    {
        foreach (string prop in props)
        {
            if (!obj.TryGetProperty(prop, out var el)) continue;
            string s = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString() ?? "",
                JsonValueKind.Number => el.GetRawText(),
                _ => ""
            };
            if (!string.IsNullOrEmpty(s))
                return s;
        }
        return "";
    }

    private static int ReadInt(JsonElement obj, params string[] props)
    {
        foreach (string prop in props)
        {
            if (!obj.TryGetProperty(prop, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int sv)) return sv;
        }
        return 0;
    }
}

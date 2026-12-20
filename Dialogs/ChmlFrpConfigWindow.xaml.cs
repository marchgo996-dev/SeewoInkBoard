using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class ChmlFrpConfigWindow : Window
{
    private readonly AppSettings _settings;
    private List<ChmlFrpTunnelInfo> _tunnels = new();

    public ChmlFrpConfigWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this);

        var cfg = _settings.ChmlFrp ??= new ChmlFrpSettings();
        FrpcPathBox.Text = cfg.FrpcExePath;
        TokenBox.Password = cfg.UserToken;
        FrpTokenBox.Password = cfg.FrpToken;
        PhoneCastProxyIdBox.Text = cfg.PhoneCastProxyId;
        PhoneCastIniBox.Text = cfg.PhoneCastTunnelIni;
        PhoneCastUrlBox.Text = cfg.PhoneCastPublicUrl;
        BoardSharePortBox.Text = cfg.BoardShareLocalPort.ToString();
        BoardShareProxyIdBox.Text = cfg.BoardShareProxyId;
        BoardShareIniBox.Text = cfg.BoardShareTunnelIni;
        BoardShareUrlBox.Text = cfg.BoardSharePublicUrl;
        UpdateCoreStatusBanner();
    }

    private void UpdateCoreStatusBanner()
    {
        if (CoreStatusText == null)
            return;
        string? resolved = ChmlFrpService.ResolveFrpcExePath(FrpcPathBox?.Text);
        if (resolved == null)
        {
            CoreStatusText.Text = "⚠ 未检测到内置或自定义 frpc 核心，请在下方高级设置中指定路径。";
        }
        else if (System.IO.Path.GetFileName(resolved).Contains("mefrpc", StringComparison.OrdinalIgnoreCase))
        {
            CoreStatusText.Text = $"✅ 正在使用自定义 ME Frp 核心：{resolved}";
        }
        else
        {
            CoreStatusText.Text = "✅ 已内置 frpc 核心（v0.72.1），无需下载外部客户端！只需在 ME Frp 面板复制隧道 TOML/INI 配置粘贴即可。";
        }
    }

    private void FrpcPath_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateCoreStatusBanner();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnOpenPanel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://www.mefrp.com/",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void BtnBrowseFrpc_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 ME Frp 客户端 (mefrpc.exe / frpc.exe)",
            Filter = "ME Frp 客户端 (mefrpc*.exe;frpc*.exe)|mefrpc*.exe;frpc*.exe|所有可执行文件 (*.exe)|*.exe"
        };
        if (dlg.ShowDialog(this) == true)
            FrpcPathBox.Text = dlg.FileName;
    }

    private async void BtnFetchTunnels_Click(object sender, RoutedEventArgs e)
    {
        string token = TokenBox.Password.Trim();
        if (string.IsNullOrEmpty(token))
        {
            ApiStatusText.Text = "请先填写 ME Frp API Token（Bearer Token）";
            return;
        }

        BtnFetchTunnels.IsEnabled = false;
        ApiStatusText.Text = "正在连接 ME Frp 开放 API 拉取隧道列表...";
        try
        {
            var (ok, tunnels, msg) = await ChmlFrpService.FetchTunnelsAsync(token);
            ApiStatusText.Text = msg;
            if (ok)
            {
                _tunnels = tunnels;
                TunnelComboBox.ItemsSource = tunnels.Select(t => t.DisplayName).ToList();
                if (tunnels.Count > 0)
                    TunnelComboBox.SelectedIndex = 0;
            }
        }
        finally
        {
            BtnFetchTunnels.IsEnabled = true;
        }
    }

    private async void BtnApplyToPhoneCast_Click(object sender, RoutedEventArgs e)
    {
        await ApplySelectedTunnelAsync(isPhoneCast: true);
    }

    private async void BtnApplyToBoardShare_Click(object sender, RoutedEventArgs e)
    {
        await ApplySelectedTunnelAsync(isPhoneCast: false);
    }

    private async Task ApplySelectedTunnelAsync(bool isPhoneCast)
    {
        int idx = TunnelComboBox.SelectedIndex;
        if (idx < 0 || idx >= _tunnels.Count)
        {
            ApiStatusText.Text = "请先拉取并选择一条隧道";
            return;
        }

        var tunnel = _tunnels[idx];
        if (isPhoneCast)
            PhoneCastProxyIdBox.Text = tunnel.Id.ToString();
        else
        {
            BoardShareProxyIdBox.Text = tunnel.Id.ToString();
            if (tunnel.LocalPort is >= 1024 and <= 65535)
                BoardSharePortBox.Text = tunnel.LocalPort.ToString();
        }

        string token = TokenBox.Password.Trim();
        ApiStatusText.Text = $"正在获取隧道「{tunnel.Name}」TOML 配置...";
        var (ok, configText, msg) = await ChmlFrpService.FetchTunnelConfigAsync(token, tunnel);
        ApiStatusText.Text = msg;
        if (!ok || string.IsNullOrWhiteSpace(configText))
            return;

        if (isPhoneCast)
        {
            PhoneCastIniBox.Text = configText;
            string inferred = ChmlFrpService.TryInferPublicUrl(configText, preferHttps: tunnel.LocalPort == PhoneCastServer.HttpsPort);
            if (!string.IsNullOrEmpty(inferred))
                PhoneCastUrlBox.Text = inferred;
        }
        else
        {
            BoardShareIniBox.Text = configText;
            string inferred = ChmlFrpService.TryInferPublicUrl(configText, preferHttps: false);
            if (!string.IsNullOrEmpty(inferred))
                BoardShareUrlBox.Text = inferred;
        }
    }

    private void PhoneCastIni_Changed(object sender, TextChangedEventArgs e)
    {
        string inferred = ChmlFrpService.TryInferPublicUrl(PhoneCastIniBox.Text, preferHttps: true);
        if (!string.IsNullOrEmpty(inferred))
            PhoneCastUrlBox.Text = inferred;
    }

    private void BoardShareIni_Changed(object sender, TextChangedEventArgs e)
    {
        string inferred = ChmlFrpService.TryInferPublicUrl(BoardShareIniBox.Text, preferHttps: false);
        if (!string.IsNullOrEmpty(inferred))
            BoardShareUrlBox.Text = inferred;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _settings.ChmlFrp ??= new ChmlFrpSettings();
        cfg.FrpcExePath = FrpcPathBox.Text.Trim();
        cfg.UserToken = TokenBox.Password.Trim();
        cfg.FrpToken = FrpTokenBox.Password.Trim();
        cfg.PhoneCastProxyId = PhoneCastProxyIdBox.Text.Trim();
        cfg.PhoneCastTunnelIni = PhoneCastIniBox.Text.Trim();
        cfg.PhoneCastPublicUrl = PhoneCastUrlBox.Text.Trim();
        cfg.BoardShareProxyId = BoardShareProxyIdBox.Text.Trim();
        cfg.BoardShareTunnelIni = BoardShareIniBox.Text.Trim();
        cfg.BoardSharePublicUrl = BoardShareUrlBox.Text.Trim();
        if (int.TryParse(BoardSharePortBox.Text.Trim(), out int port) && port is >= 1024 and <= 65535)
            cfg.BoardShareLocalPort = port;
        else
            cfg.BoardShareLocalPort = 8081;

        SettingsPersistence.Save(_settings);
        DialogResult = true;
        Close();
    }
}

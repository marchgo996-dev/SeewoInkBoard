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
        PhoneCastIniBox.Text = cfg.PhoneCastTunnelIni;
        PhoneCastUrlBox.Text = cfg.PhoneCastPublicUrl;
        BoardSharePortBox.Text = cfg.BoardShareLocalPort.ToString();
        BoardShareIniBox.Text = cfg.BoardShareTunnelIni;
        BoardShareUrlBox.Text = cfg.BoardSharePublicUrl;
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
                FileName = "https://panel.chmlfrp.cn/",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void BtnBrowseFrpc_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 ChmlFrp frpc.exe",
            Filter = "frpc 可执行文件 (frpc*.exe)|frpc*.exe|所有可执行文件 (*.exe)|*.exe"
        };
        if (dlg.ShowDialog(this) == true)
            FrpcPathBox.Text = dlg.FileName;
    }

    private async void BtnFetchTunnels_Click(object sender, RoutedEventArgs e)
    {
        string token = TokenBox.Password.Trim();
        if (string.IsNullOrEmpty(token))
        {
            ApiStatusText.Text = "请先填写 ChmlFrp 用户 Token（在网页面板个人信息中复制）";
            return;
        }

        BtnFetchTunnels.IsEnabled = false;
        ApiStatusText.Text = "正在连接 ChmlFrp API v2 拉取隧道列表...";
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

        string token = TokenBox.Password.Trim();
        var tunnel = _tunnels[idx];
        ApiStatusText.Text = $"正在获取隧道「{tunnel.Name}」配置...";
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
            if (tunnel.LocalPort is >= 1024 and <= 65535)
                BoardSharePortBox.Text = tunnel.LocalPort.ToString();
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
        cfg.PhoneCastTunnelIni = PhoneCastIniBox.Text.Trim();
        cfg.PhoneCastPublicUrl = PhoneCastUrlBox.Text.Trim();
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

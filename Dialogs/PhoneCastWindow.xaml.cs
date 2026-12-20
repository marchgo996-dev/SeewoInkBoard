using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using QRCoder;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class PhoneCastWindow : Window
{
    private readonly PhoneCastServer _server;
    private readonly AppSettings _settings;
    private List<NetworkAdapterIp> _adapters = new();
    private string _currentUrl = string.Empty;
    private bool _usePublicTunnel;

    public event EventHandler? StopServiceRequested;
    public event EventHandler<bool>? WebRtcDirectModeChanged;

    public PhoneCastWindow(PhoneCastServer server, AppSettings settings)
    {
        _server = server;
        _settings = settings;
        InitializeComponent();
        Services.TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this);
        _server.StreamMode = _settings.PhoneCastStreamMode;
        SyncStreamModeButtons();
        RefreshNetworkList();
        if (_settings.ChmlFrp.PreferPublicTunnel &&
            (!string.IsNullOrWhiteSpace(_settings.ChmlFrp.PhoneCastTunnelIni) ||
             (!string.IsNullOrWhiteSpace(_settings.ChmlFrp.FrpToken) && !string.IsNullOrWhiteSpace(_settings.ChmlFrp.PhoneCastProxyId))))
            _ = ActivatePublicTunnelAsync();
    }

    private void SyncStreamModeButtons()
    {
        BtnStreamH264.IsChecked = _settings.PhoneCastStreamMode == PhoneCastStreamMode.H264WebCodecs;
        BtnStreamWebRtc.IsChecked = _settings.PhoneCastStreamMode == PhoneCastStreamMode.WebRtcDirect;
        BtnStreamJpeg.IsChecked = _settings.PhoneCastStreamMode == PhoneCastStreamMode.JpegAdaptive;
    }

    public void EnsureInitialStreamModeReady()
    {
        if (_settings.PhoneCastStreamMode == PhoneCastStreamMode.WebRtcDirect)
        {
            var (ok, msg) = WebRtcReceiverHost.Instance.Start(PhoneCastServer.HttpPort);
            StatusText.Text = $"状态：{msg}";
            if (ok)
                WebRtcDirectModeChanged?.Invoke(this, true);
        }
    }

    private void StreamMode_Click(object sender, RoutedEventArgs e)
    {
        var mode = ReferenceEquals(sender, BtnStreamWebRtc)
            ? PhoneCastStreamMode.WebRtcDirect
            : ReferenceEquals(sender, BtnStreamJpeg)
                ? PhoneCastStreamMode.JpegAdaptive
                : PhoneCastStreamMode.H264WebCodecs;

        _settings.PhoneCastStreamMode = mode;
        _server.StreamMode = mode;
        SettingsPersistence.Save(_settings);
        SyncStreamModeButtons();

        if (mode == PhoneCastStreamMode.WebRtcDirect)
        {
            var (ok, msg) = WebRtcReceiverHost.Instance.Start(PhoneCastServer.HttpPort);
            StatusText.Text = $"状态：{msg}";
            if (ok)
                WebRtcDirectModeChanged?.Invoke(this, true);
        }
        else
        {
            WebRtcReceiverHost.Instance.Stop();
            WebRtcDirectModeChanged?.Invoke(this, false);
            StatusText.Text = mode == PhoneCastStreamMode.H264WebCodecs
                ? "状态：已切换为 H.264 低延迟硬编（不支持的手机自动回退 JPEG）"
                : "状态：已切换为 20fps 自适应 JPEG 兼容模式";
        }
    }

    public void UpdateConnectionStatus(string status, double fps)
    {
        StatusText.Text = fps > 0.5
            ? $"状态：{status} ({fps:0.0} FPS)"
            : $"状态：{status}";
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnRefreshIps_Click(object sender, RoutedEventArgs e) => RefreshNetworkList();

    private void RefreshNetworkList()
    {
        _adapters = PhoneCastServer.GetLocalIpv4Addresses();
        IpComboBox.ItemsSource = _adapters.Select(a => a.DisplayName).ToList();
        if (_adapters.Count > 0)
        {
            IpComboBox.SelectedIndex = 0;
        }
        else
        {
            _currentUrl = $"https://127.0.0.1:{PhoneCastServer.HttpsPort}/";
            UrlText.Text = "未检测到热点或局域网 IP，请开启电脑热点后点刷新";
            QrImage.Source = null;
        }
    }

    private void IpComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_usePublicTunnel)
            RegenerateQr();
    }

    private void Protocol_Changed(object sender, RoutedEventArgs e)
    {
        if (!_usePublicTunnel)
        {
            RegenerateQr();
            return;
        }
        _ = ActivatePublicTunnelAsync();
    }

    private async void ModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, BtnModeFrp))
        {
            await ActivatePublicTunnelAsync();
        }
        else
        {
            _usePublicTunnel = false;
            _settings.ChmlFrp.PreferPublicTunnel = false;
            BtnModeLan.IsChecked = true;
            BtnModeFrp.IsChecked = false;
            LanSelectorPanel.Visibility = Visibility.Visible;
            FrpStatusBanner.Visibility = Visibility.Collapsed;
            ChmlFrpService.Instance.StopTunnel("phonecast");
            RegenerateQr();
        }
    }

    private void BtnOpenFrpConfig_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ChmlFrpConfigWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() == true && _usePublicTunnel)
            _ = ActivatePublicTunnelAsync();
    }

    private async Task ActivatePublicTunnelAsync()
    {
        var cfg = _settings.ChmlFrp ??= new ChmlFrpSettings();
        bool hasQuick = !string.IsNullOrWhiteSpace(cfg.FrpToken) && !string.IsNullOrWhiteSpace(cfg.PhoneCastProxyId);
        if ((string.IsNullOrWhiteSpace(cfg.PhoneCastTunnelIni) && !hasQuick) || ChmlFrpService.ResolveFrpcExePath(cfg.FrpcExePath) == null)
        {
            var dlg = new ChmlFrpConfigWindow(_settings) { Owner = this };
            if (dlg.ShowDialog() != true)
            {
                BtnModeLan.IsChecked = true;
                BtnModeFrp.IsChecked = false;
                return;
            }
        }

        _usePublicTunnel = true;
        cfg.PreferPublicTunnel = true;
        BtnModeLan.IsChecked = false;
        BtnModeFrp.IsChecked = true;
        LanSelectorPanel.Visibility = Visibility.Collapsed;
        FrpStatusBanner.Visibility = Visibility.Visible;
        FrpHintText.Text = "正在启动 ME Frp 手机同传隧道...";

        bool useHttp = ChkHttpFallback?.IsChecked == true;
        int localPort = useHttp ? PhoneCastServer.HttpPort : PhoneCastServer.HttpsPort;
        string pubUrl = string.IsNullOrWhiteSpace(cfg.PhoneCastPublicUrl)
            ? ChmlFrpService.TryInferPublicUrl(cfg.PhoneCastTunnelIni, preferHttps: !useHttp)
            : cfg.PhoneCastPublicUrl.Trim();
        if (!string.IsNullOrEmpty(pubUrl))
        {
            if (useHttp && pubUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                pubUrl = "http://" + pubUrl[8..];
            else if (!useHttp && pubUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                pubUrl = "https://" + pubUrl[7..];
            _currentUrl = pubUrl;
            UrlText.Text = _currentUrl;
            RenderQrBitmap(_currentUrl);
        }

        var (ok, msg) = await ChmlFrpService.Instance.StartTunnelAsync(
            "phonecast",
            cfg.PhoneCastTunnelIni,
            cfg.FrpcExePath,
            status => Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded) return;
                FrpHintText.Text = status;
                StatusText.Text = $"状态：{status}";
            }),
            cfg.FrpToken,
            cfg.PhoneCastProxyId,
            overrideLocalPort: localPort);

        FrpHintText.Text = msg;
        if (!ok)
            StatusText.Text = $"状态：{msg}";
    }

    private void RegenerateQr()
    {
        if (_usePublicTunnel)
        {
            if (!string.IsNullOrEmpty(_currentUrl))
                RenderQrBitmap(_currentUrl);
            return;
        }

        int idx = IpComboBox.SelectedIndex;
        if (idx < 0 || idx >= _adapters.Count)
            return;

        string ip = _adapters[idx].IpAddress;
        bool useHttp = ChkHttpFallback?.IsChecked == true;
        _currentUrl = useHttp
            ? $"http://{ip}:{PhoneCastServer.HttpPort}/"
            : $"https://{ip}:{PhoneCastServer.HttpsPort}/";

        UrlText.Text = _currentUrl;
        RenderQrBitmap(_currentUrl);
    }

    private void RenderQrBitmap(string url)
    {
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            using var qr = new PngByteQRCode(data);
            byte[] png = qr.GetGraphic(8);

            using var ms = new MemoryStream(png);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            QrImage.Source = bmp;
        }
        catch
        {
            QrImage.Source = null;
        }
    }

    private void BtnCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentUrl))
        {
            Clipboard.SetText(_currentUrl);
            StatusText.Text = "已复制链接到剪贴板 ✓";
        }
    }

    private void BtnHide_Click(object sender, RoutedEventArgs e) => Hide();

    private void BtnOpenWindowsConnect_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ms-settings:project",
                UseShellExecute = true
            });
        }
        catch
        {
            StatusText.Text = "请在 Windows 设置中搜索「投影到此电脑」开启";
        }
    }

    private void BtnStopService_Click(object sender, RoutedEventArgs e)
    {
        WebRtcReceiverHost.Instance.Stop();
        WebRtcDirectModeChanged?.Invoke(this, false);
        ChmlFrpService.Instance.StopTunnel("phonecast");
        StopServiceRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }
}

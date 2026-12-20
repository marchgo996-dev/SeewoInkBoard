using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using QRCoder;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class BoardShareWindow : Window
{
    private readonly BoardShareServer _server;
    private readonly AppSettings _settings;
    private List<NetworkAdapterIp> _adapters = new();
    private string _currentUrl = string.Empty;
    private bool _usePublicTunnel;

    public BoardShareWindow(BoardShareServer server, AppSettings settings)
    {
        _server = server;
        _settings = settings;
        InitializeComponent();
        TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this);

        double pdfMb = server.PdfSizeBytes / (1024.0 * 1024.0);
        SummaryText.Text = $"共 {server.PageCount} 页板书 · 全套 PDF {pdfMb:0.00} MB";
        RefreshNetworkList();
        if (_settings.ChmlFrp.PreferPublicTunnel &&
            (!string.IsNullOrWhiteSpace(_settings.ChmlFrp.BoardShareTunnelIni) ||
             (!string.IsNullOrWhiteSpace(_settings.ChmlFrp.FrpToken) && !string.IsNullOrWhiteSpace(_settings.ChmlFrp.BoardShareProxyId))))
            _ = ActivatePublicTunnelAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        ChmlFrpService.Instance.StopTunnel("boardshare");
        _server.Dispose();
        base.OnClosed(e);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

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
            _currentUrl = $"http://127.0.0.1:{_server.Port}/";
            UrlText.Text = "未检测到 Wi-Fi 或热点 IP，请连接局域网后刷新";
            QrImage.Source = null;
        }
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
            ChmlFrpService.Instance.StopTunnel("boardshare");
            RegenerateLanQr();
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
        bool hasQuick = !string.IsNullOrWhiteSpace(cfg.FrpToken) && !string.IsNullOrWhiteSpace(cfg.BoardShareProxyId);
        if ((string.IsNullOrWhiteSpace(cfg.BoardShareTunnelIni) && !hasQuick) || ChmlFrpService.ResolveFrpcExePath(cfg.FrpcExePath) == null)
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
        FrpHintText.Text = "正在启动 ME Frp 板书分享隧道...";

        string pubUrl = string.IsNullOrWhiteSpace(cfg.BoardSharePublicUrl)
            ? ChmlFrpService.TryInferPublicUrl(cfg.BoardShareTunnelIni, preferHttps: false)
            : cfg.BoardSharePublicUrl.Trim();
        if (!string.IsNullOrEmpty(pubUrl))
        {
            _currentUrl = pubUrl;
            UrlText.Text = _currentUrl;
            RenderQrBitmap(_currentUrl);
        }

        var (ok, msg) = await ChmlFrpService.Instance.StartTunnelAsync(
            "boardshare",
            cfg.BoardShareTunnelIni,
            cfg.FrpcExePath,
            status => Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded) return;
                FrpHintText.Text = status;
            }),
            cfg.FrpToken,
            cfg.BoardShareProxyId,
            overrideLocalPort: _server.Port);

        FrpHintText.Text = msg;
        if (!ok)
            UrlText.Text = _currentUrl;
    }

    private void IpComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_usePublicTunnel)
            RegenerateLanQr();
    }

    private void RegenerateLanQr()
    {
        int idx = IpComboBox.SelectedIndex;
        if (idx < 0 || idx >= _adapters.Count)
            return;

        string ip = _adapters[idx].IpAddress;
        _currentUrl = $"http://{ip}:{_server.Port}/";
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
            UrlText.Text = $"{_currentUrl}  (已复制)";
        }
    }
}

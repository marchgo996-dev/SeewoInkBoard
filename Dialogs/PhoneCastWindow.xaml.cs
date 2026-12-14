using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using QRCoder;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class PhoneCastWindow : Window
{
    private readonly PhoneCastServer _server;
    private List<NetworkAdapterIp> _adapters = new();
    private string _currentUrl = string.Empty;

    public event EventHandler? StopServiceRequested;

    public PhoneCastWindow(PhoneCastServer server)
    {
        _server = server;
        InitializeComponent();
        Services.TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this);
        RefreshNetworkList();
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

    private void IpComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RegenerateQr();
    private void Protocol_Changed(object sender, RoutedEventArgs e) => RegenerateQr();

    private void RegenerateQr()
    {
        int idx = IpComboBox.SelectedIndex;
        if (idx < 0 || idx >= _adapters.Count)
            return;

        string ip = _adapters[idx].IpAddress;
        bool useHttp = ChkHttpFallback?.IsChecked == true;
        _currentUrl = useHttp
            ? $"http://{ip}:{PhoneCastServer.HttpPort}/"
            : $"https://{ip}:{PhoneCastServer.HttpsPort}/";

        UrlText.Text = _currentUrl;

        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(_currentUrl, QRCodeGenerator.ECCLevel.M);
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
        StopServiceRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }
}

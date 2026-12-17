using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using QRCoder;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class BoardShareWindow : Window
{
    private readonly BoardShareServer _server;
    private List<NetworkAdapterIp> _adapters = new();
    private string _currentUrl = string.Empty;

    public BoardShareWindow(BoardShareServer server)
    {
        _server = server;
        InitializeComponent();
        TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this);

        double pdfMb = server.PdfSizeBytes / (1024.0 * 1024.0);
        SummaryText.Text = $"共 {server.PageCount} 页板书 · 全套 PDF {pdfMb:0.00} MB";
        RefreshNetworkList();
    }

    protected override void OnClosed(EventArgs e)
    {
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

    private void IpComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int idx = IpComboBox.SelectedIndex;
        if (idx < 0 || idx >= _adapters.Count)
            return;

        string ip = _adapters[idx].IpAddress;
        _currentUrl = $"http://{ip}:{_server.Port}/";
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
            UrlText.Text = $"{_currentUrl}  (已复制)";
        }
    }
}

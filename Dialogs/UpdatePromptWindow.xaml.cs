using System.Windows;
using System.Windows.Input;
using SeewoInkBoard.Ink;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class UpdatePromptWindow : Window
{
    private readonly UpdateReleaseInfo _release;
    private readonly AppSettings _settings;
    private CancellationTokenSource? _cts;

    public event EventHandler? UpdateReadyToRestart;

    public UpdatePromptWindow(UpdateReleaseInfo release, AppSettings settings)
    {
        _release = release;
        _settings = settings;
        InitializeComponent();

        TitleText.Text = $"发现 InkFlow v{release.VersionText}";
        VersionSummaryText.Text = $"当前版本：v{AutoUpdateService.GetCurrentVersionText()}  →  最新版本：v{release.VersionText}";
        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.Notes)
            ? "包含体验优化与问题修复，升级后将自动保留您当前的所有配置与自定义颜色。"
            : release.Notes;

        if (release.IsAirPortalUrl)
        {
            if (release.IsLinkExpired)
                SourceInfoText.Text = $"AirPortal 临时链接已于 {release.AirPortalExpiresUtc!.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss} 过期" +
                    (string.IsNullOrWhiteSpace(release.FallbackUrl) ? "" : "（将自动使用备用直链）");
            else if (release.AirPortalExpiresUtc.HasValue)
                SourceInfoText.Text = $"来源：AirPortal 高速直链（有效期至 {release.AirPortalExpiresUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}）";
            else
                SourceInfoText.Text = "来源：AirPortal 下载链接";
        }
        else
        {
            SourceInfoText.Text = "来源：在线更新源（支持自动解压与设置继承）";
        }

        TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        TouchNumericDrag.SafeDragMove(this, e);
    }

    private async void BtnUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        BtnUpdateNow.IsEnabled = false;
        BtnSkip.IsEnabled = false;
        BtnLater.Content = "取消";
        ProgressPanel.Visibility = Visibility.Visible;

        _cts = new CancellationTokenSource();
        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            UpdateProgressBar.Value = p.Percent;
            ProgressText.Text = p.Message;
        });

        try
        {
            await AutoUpdateService.DownloadAndLaunchUpdaterAsync(_release, _settings, progress, _cts.Token);
            UpdateReadyToRestart?.Invoke(this, EventArgs.Empty);
            Close();
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消更新";
            BtnUpdateNow.IsEnabled = true;
            BtnSkip.IsEnabled = true;
            BtnLater.Content = "稍后提醒";
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            BtnUpdateNow.IsEnabled = true;
            BtnSkip.IsEnabled = true;
            BtnLater.Content = "稍后提醒";
            ThemedMessageBox.Show(this, ex.Message, "自动更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void BtnSkip_Click(object sender, RoutedEventArgs e)
    {
        _settings.LastSkippedUpdateVersion = _release.VersionText;
        SettingsPersistence.Save(_settings);
        Close();
    }

    private void BtnLater_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Close();
    }
}

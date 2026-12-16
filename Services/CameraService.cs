using System.IO;
using System.Windows.Media.Imaging;
using FlashCap;

namespace SeewoInkBoard.Services;

/// <summary>
/// 轻量级实时摄像头 / 实物展台采集服务（基于 FlashCap，支持笔记本内置摄像头与外接 USB 高拍仪/展台）
/// </summary>
public sealed class CameraService : IAsyncDisposable
{
    private readonly CaptureDevices _devices = new();
    private CaptureDevice? _activeDevice;
    private int _isDecoding;

    public bool IsRunning { get; private set; }
    public bool IsFrozen { get; set; }
    public bool PreferHighResolution { get; set; } = true;
    public string ActiveCameraName { get; private set; } = string.Empty;

    public event EventHandler<BitmapSource>? FrameArrived;

    public List<CaptureDeviceDescriptor> GetAvailableCameras()
    {
        return _devices.EnumerateDescriptors()
            .Where(d => d.Characteristics.Length > 0)
            .ToList();
    }

    public async Task<bool> StartAsync(int deviceIndex)
    {
        await StopAsync();

        var list = GetAvailableCameras();
        if (list.Count == 0)
            return false;

        int safeIdx = ((deviceIndex % list.Count) + list.Count) % list.Count;
        var descriptor = list[safeIdx];

        // 优先选择 15fps+ 最高清晰度 MJPEG 流（当开启 PreferHighResolution 时优先 4K/2K/5MP/1080P；关闭时优先流畅 <=1600x1200）
        var chosen = PreferHighResolution
            ? (descriptor.Characteristics
                .Where(c => c.PixelFormat != PixelFormats.Unknown)
                .OrderByDescending(c => c.FramesPerSecond >= 15)
                .ThenByDescending(c => (long)c.Width * c.Height / 100000L)
                .ThenByDescending(c => Math.Abs((double)c.Width / Math.Max(1, c.Height) - 4.0 / 3.0) < 0.08)
                .ThenByDescending(c => c.PixelFormat == PixelFormats.JPEG)
                .ThenByDescending(c => c.Width * c.Height)
                .ThenByDescending(c => c.FramesPerSecond)
                .FirstOrDefault() ?? descriptor.Characteristics[0])
            : (descriptor.Characteristics
                .Where(c => c.PixelFormat != PixelFormats.Unknown)
                .OrderByDescending(c => c.FramesPerSecond >= 24)
                .ThenByDescending(c => Math.Abs((double)c.Width / Math.Max(1, c.Height) - 4.0 / 3.0) < 0.08 && c.Width <= 1600 && c.Height <= 1200)
                .ThenByDescending(c => c.Width <= 1600 && c.Height <= 1200)
                .ThenByDescending(c => c.PixelFormat == PixelFormats.JPEG)
                .ThenByDescending(c => c.FramesPerSecond)
                .FirstOrDefault() ?? descriptor.Characteristics[0]);

        ActiveCameraName = descriptor.Name;
        try
        {
            _activeDevice = await descriptor.OpenAsync(chosen, OnPixelBufferArrived);
            await _activeDevice.StartAsync();
            IsRunning = true;
            IsFrozen = false;
            return true;
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private void OnPixelBufferArrived(PixelBufferScope bufferScope)
    {
        if (IsFrozen || !IsRunning)
            return;

        // 丢帧防堆积：若上一帧还在解码，直接跳过本帧保持低延迟
        if (Interlocked.CompareExchange(ref _isDecoding, 1, 0) != 0)
            return;

        try
        {
            byte[] imageBytes = bufferScope.Buffer.ExtractImage();
            if (imageBytes == null || imageBytes.Length == 0)
                return;

            using var ms = new MemoryStream(imageBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            FrameArrived?.Invoke(this, bmp);
        }
        catch
        {
            // Ignore transient malformed camera frames
        }
        finally
        {
            Interlocked.Exchange(ref _isDecoding, 0);
        }
    }

    public async Task StopAsync()
    {
        IsRunning = false;
        IsFrozen = false;
        var dev = _activeDevice;
        _activeDevice = null;

        if (dev != null)
        {
            try
            {
                await dev.StopAsync();
                await dev.DisposeAsync();
            }
            catch
            {
                // Ignore device release errors
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}

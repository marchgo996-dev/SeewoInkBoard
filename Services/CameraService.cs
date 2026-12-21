using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashCap;

namespace SeewoInkBoard.Services;

/// <summary>
/// 高帧率低延迟摄像头 / 实物展台采集服务（基于 FlashCap）：
/// - 自动去重同一物理设备在 MediaFoundation / DirectShow / VfW 下的重复项，优先 MediaFoundation + MJPEG
/// - 优先保证 24~30+ FPS 流畅传输，避免高分辨率低帧率或 CPU YUYV->RGB24 软转码卡顿
/// - 使用 ReferImage 零拷贝视图 + 复用帧缓冲 + ReleaseNow() 即时归还队列 + UI 背压限流解码
/// </summary>
public sealed class CameraService : IAsyncDisposable
{
    private readonly CaptureDevices _devices = new();
    private CaptureDevice? _activeDevice;
    private int _isDecoding;
    private byte[] _frameCopyBuf = [];
    private int _chosenDecodeWidthCap;

    public bool IsRunning { get; private set; }
    public bool IsFrozen { get; set; }
    public bool PreferHighResolution { get; set; } = true;
    public int ActiveDeviceIndex { get; private set; }
    public VideoCharacteristics? ActiveCharacteristics { get; private set; }
    public string ActiveCameraName { get; private set; } = string.Empty;
    public string ActiveFormatSummary { get; private set; } = string.Empty;

    /// <summary>UI 背压门控回调（返回 false 时立即释放原生帧缓冲且跳过解码）</summary>
    public Func<bool>? ShouldAcceptFrame { get; set; }

    public int MaxLiveDecodeWidth => PreferHighResolution ? 2560 : 1600;

    public event EventHandler<BitmapSource>? FrameArrived;

    public List<CaptureDeviceDescriptor> GetAvailableCameras()
    {
        return _devices.EnumerateDescriptors()
            .Where(d => d.Characteristics.Length > 0)
            .GroupBy(d => (d.Name ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderByDescending(d => !d.GetType().Name.Contains("VideoForWindows", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => d.Characteristics.Any(c => c.PixelFormat == FlashCap.PixelFormats.JPEG)
                    ? d.Characteristics.Where(c => c.PixelFormat == FlashCap.PixelFormats.JPEG).Max(c => (long)c.Width * c.Height)
                    : d.Characteristics.Max(c => (long)c.Width * c.Height))
                .ThenByDescending(d => d.DeviceType == DeviceTypes.MediaFoundation ||
                                        d.GetType().Name.Contains("MediaFoundation", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => d.Characteristics.Any(c => c.PixelFormat == FlashCap.PixelFormats.JPEG && c.FramesPerSecond >= 24))
                .ThenByDescending(d => d.Characteristics.Length)
                .First())
            .ToList();
    }

    public List<VideoCharacteristics> GetAvailableFormats(int deviceIndex)
    {
        var list = GetAvailableCameras();
        if (list.Count == 0)
            return [];

        int safeIdx = ((deviceIndex % list.Count) + list.Count) % list.Count;
        var descriptor = list[safeIdx];
        var valid = descriptor.Characteristics
            .Where(c => c.PixelFormat != FlashCap.PixelFormats.Unknown && c.Width >= 320 && c.Height >= 240)
            .ToList();
        if (valid.Count == 0)
            valid = descriptor.Characteristics.ToList();

        return valid
            .GroupBy(c => (c.Width, c.Height))
            .Select(g => g
                .OrderByDescending(c => c.PixelFormat == FlashCap.PixelFormats.JPEG)
                .ThenByDescending(c => c.FramesPerSecond)
                .First())
            .OrderByDescending(c => (long)c.Width * c.Height)
            .ThenByDescending(c => c.FramesPerSecond)
            .ToList();
    }

    public async Task<bool> StartAsync(
        int deviceIndex,
        VideoCharacteristics? explicitFormat = null,
        int preferredWidth = 0,
        int preferredHeight = 0)
    {
        await StopAsync();

        var list = GetAvailableCameras();
        if (list.Count == 0)
            return false;

        int safeIdx = ((deviceIndex % list.Count) + list.Count) % list.Count;
        var descriptor = list[safeIdx];

        var validChars = descriptor.Characteristics
            .Where(c => c.PixelFormat != FlashCap.PixelFormats.Unknown && c.Width >= 320 && c.Height >= 240)
            .ToList();
        if (validChars.Count == 0)
            validChars = descriptor.Characteristics.ToList();

        VideoCharacteristics? chosen = explicitFormat;
        if (chosen == null && preferredWidth > 0 && preferredHeight > 0)
        {
            chosen = validChars
                .Where(c => c.Width == preferredWidth && c.Height == preferredHeight)
                .OrderByDescending(c => c.PixelFormat == FlashCap.PixelFormats.JPEG)
                .ThenByDescending(c => c.FramesPerSecond)
                .FirstOrDefault();
        }

        // 高清模式：优先 MJPEG + 原生 4:3 全视野高清（最高 8MP，不因 FPS<24 或 >1280px 误降级成裁切 16:9 或 640x480）
        chosen ??= PreferHighResolution
            ? (validChars
                .OrderByDescending(c => c.PixelFormat == FlashCap.PixelFormats.JPEG)
                .ThenByDescending(c => c.FramesPerSecond >= 15)
                .ThenByDescending(c => c.Width >= 1600)
                .ThenByDescending(c => (long)c.Width * c.Height <= 8_600_000L)
                .ThenByDescending(c => Math.Abs((double)c.Width / Math.Max(1, c.Height) - 4.0 / 3.0) < 0.12)
                .ThenByDescending(c => c.FramesPerSecond >= 20)
                .ThenByDescending(c => (long)c.Width * c.Height)
                .ThenByDescending(c => c.FramesPerSecond)
                .FirstOrDefault() ?? descriptor.Characteristics[0])
            : (validChars
                .OrderByDescending(c => c.PixelFormat == FlashCap.PixelFormats.JPEG)
                .ThenByDescending(c => c.FramesPerSecond >= 20)
                .ThenByDescending(c => c.Width >= 1280 && c.Width <= 2048)
                .ThenByDescending(c => Math.Abs((double)c.Width / Math.Max(1, c.Height) - 4.0 / 3.0) < 0.12)
                .ThenByDescending(c => (long)c.Width * c.Height)
                .ThenByDescending(c => c.FramesPerSecond)
                .FirstOrDefault() ?? descriptor.Characteristics[0]);

        ActiveDeviceIndex = safeIdx;
        ActiveCharacteristics = chosen;
        ActiveCameraName = descriptor.Name;
        // 高清或手动指定分辨率时 100% 原生像素解码，不再降采样
        _chosenDecodeWidthCap = (PreferHighResolution || explicitFormat != null)
            ? 0
            : (chosen.Width > 1600 ? 1600 : 0);
        ActiveFormatSummary = $"{chosen.Width}x{chosen.Height} {chosen.FramesPerSecond.PrettyPrint}fps {chosen.PixelFormat}";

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
        if (IsFrozen || !IsRunning || (ShouldAcceptFrame != null && !ShouldAcceptFrame()))
        {
            bufferScope.ReleaseNow();
            return;
        }

        // 丢帧防堆积：若上一帧还在解码，立刻归还缓冲区并跳过本帧
        if (Interlocked.CompareExchange(ref _isDecoding, 1, 0) != 0)
        {
            bufferScope.ReleaseNow();
            return;
        }

        try
        {
            int len;
            ArraySegment<byte> refSeg = bufferScope.Buffer.ReferImage();
            if (refSeg.Array != null && refSeg.Count > 0)
            {
                len = refSeg.Count;
                if (_frameCopyBuf.Length < len)
                    _frameCopyBuf = new byte[len];
                Buffer.BlockCopy(refSeg.Array, refSeg.Offset, _frameCopyBuf, 0, len);
                bufferScope.ReleaseNow();
            }
            else
            {
                byte[] extracted = bufferScope.Buffer.ExtractImage();
                bufferScope.ReleaseNow();
                if (extracted == null || extracted.Length == 0)
                    return;
                len = extracted.Length;
                if (_frameCopyBuf.Length < len)
                    _frameCopyBuf = new byte[len];
                Buffer.BlockCopy(extracted, 0, _frameCopyBuf, 0, len);
            }

            if (len == 0)
                return;

            using var ms = new MemoryStream(_frameCopyBuf, 0, len, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (_chosenDecodeWidthCap > 0)
                bmp.DecodePixelWidth = _chosenDecodeWidthCap;
            bmp.StreamSource = ms;
            bmp.EndInit();

            BitmapSource ready = bmp;
            if (bmp.Format != System.Windows.Media.PixelFormats.Bgr32 &&
                bmp.Format != System.Windows.Media.PixelFormats.Bgra32 &&
                bmp.Format != System.Windows.Media.PixelFormats.Pbgra32)
            {
                bmp.Freeze();
                var conv = new FormatConvertedBitmap(bmp, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                ready = conv;
            }
            else
            {
                ready.Freeze();
            }

            FrameArrived?.Invoke(this, ready);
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
        ActiveFormatSummary = string.Empty;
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

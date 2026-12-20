using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SeewoInkBoard.Services;

/// <summary>
/// 零依赖 Windows 原生 Media Foundation H.264 解码器（CLSID_CMSH264DecoderMFT + LowLatencyMode）：
/// 直接将手机 WebCodecs 硬件编码的 Annex-B H.264 帧解码为冻结的 Bgr32 BitmapSource。
/// </summary>
public sealed class MfH264Decoder : IDisposable
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_NOSOCKET = 0x1;
    private const uint MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
    private const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    private const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    private static readonly Guid CLSID_CMSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid CODECAPI_AVLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private readonly object _gate = new();
    private IMFTransform? _decoder;
    private bool _mfStarted;
    private bool _initialized;
    private bool _disposed;
    private bool _hasReceivedKeyFrame;
    private int _width;
    private int _height;
    private int _stride;
    private uint _outputBufferSize;
    private byte[] _nv12Buf = Array.Empty<byte>();
    private byte[] _bgrBuf = Array.Empty<byte>();
    private long _pts;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return EnsureInitialized();
            }
        }
    }

    public void ResetStream()
    {
        lock (_gate)
        {
            _hasReceivedKeyFrame = false;
            if (_decoder != null)
            {
                try { _decoder.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); }
                catch { }
            }
        }
    }

    public BitmapSource? DecodeAnnexB(byte[] data, int offset, int count, bool isKeyFrame)
    {
        if (count <= 4 || offset < 0 || offset + count > data.Length)
            return null;

        lock (_gate)
        {
            if (_disposed || !EnsureInitialized() || _decoder == null)
                return null;

            if (!_hasReceivedKeyFrame)
            {
                if (!isKeyFrame)
                    return null;
                _hasReceivedKeyFrame = true;
            }

            IMFSample? sample = null;
            IMFMediaBuffer? buffer = null;
            try
            {
                int hr = MFCreateSample(out sample);
                if (hr < 0 || sample == null) return null;

                hr = MFCreateMemoryBuffer((uint)count, out buffer);
                if (hr < 0 || buffer == null) return null;

                hr = buffer.Lock(out IntPtr dstPtr, out _, out _);
                if (hr < 0) return null;
                try
                {
                    Marshal.Copy(data, offset, dstPtr, count);
                }
                finally
                {
                    buffer.Unlock();
                }

                buffer.SetCurrentLength((uint)count);
                sample.AddBuffer(buffer);
                sample.SetSampleTime(_pts);
                _pts += 416667; // ~24fps in 100ns units

                hr = _decoder.ProcessInput(0, sample, 0);
                if (hr < 0)
                    return null;

                return DrainLatestFrame();
            }
            catch
            {
                return null;
            }
            finally
            {
                if (buffer != null) Marshal.ReleaseComObject(buffer);
                if (sample != null) Marshal.ReleaseComObject(sample);
            }
        }
    }

    private BitmapSource? DrainLatestFrame()
    {
        if (_decoder == null) return null;
        BitmapSource? latest = null;

        for (int iter = 0; iter < 4; iter++)
        {
            if (_outputBufferSize == 0)
                ConfigureOutputType();

            IMFSample? outSample = null;
            IMFMediaBuffer? outBuffer = null;
            bool createdOutSample = false;

            try
            {
                var info = new MFT_OUTPUT_STREAM_INFO();
                _decoder.GetOutputStreamInfo(0, out info);
                bool mftProvidesSamples = (info.dwFlags & 0x100) != 0; // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
                uint needSize = Math.Max(info.cbSize, _outputBufferSize);

                if (!mftProvidesSamples)
                {
                    if (MFCreateSample(out outSample) < 0 || outSample == null)
                        break;
                    if (MFCreateMemoryBuffer(Math.Max(needSize, 65536u), out outBuffer) < 0 || outBuffer == null)
                        break;
                    outSample.AddBuffer(outBuffer);
                    createdOutSample = true;
                }

                var outData = new MFT_OUTPUT_DATA_BUFFER[1];
                outData[0].dwStreamID = 0;
                outData[0].pSample = outSample;
                outData[0].dwStatus = 0;
                outData[0].pEvents = null;

                int hr = _decoder.ProcessOutput(0, 1, outData, out _);
                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (outData[0].pEvents is { } ev1) Marshal.ReleaseComObject(ev1);
                    if (createdOutSample && outBuffer != null) { Marshal.ReleaseComObject(outBuffer); outBuffer = null; }
                    if (outSample != null) { Marshal.ReleaseComObject(outSample); outSample = null; }
                    ConfigureOutputType();
                    continue;
                }
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0)
                {
                    if (outData[0].pEvents is { } ev2) Marshal.ReleaseComObject(ev2);
                    break;
                }

                var readySample = outData[0].pSample;
                if (readySample != null)
                {
                    IMFMediaBuffer? contig = null;
                    try
                    {
                        if (readySample.ConvertToContiguousBuffer(out contig) >= 0 && contig != null)
                        {
                            if (contig.Lock(out IntPtr srcPtr, out _, out uint curLen) >= 0 && curLen > 0)
                            {
                                try
                                {
                                    if (_nv12Buf.Length < curLen)
                                        _nv12Buf = new byte[curLen];
                                    Marshal.Copy(srcPtr, _nv12Buf, 0, (int)curLen);
                                    latest = ConvertNv12ToBgr32(_nv12Buf, _width, _height, _stride > 0 ? _stride : _width);
                                }
                                finally
                                {
                                    contig.Unlock();
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (contig != null) Marshal.ReleaseComObject(contig);
                        if (!createdOutSample) Marshal.ReleaseComObject(readySample);
                    }
                }

                if (outData[0].pEvents is { } ev3)
                    Marshal.ReleaseComObject(ev3);
            }
            finally
            {
                if (outBuffer != null) Marshal.ReleaseComObject(outBuffer);
                if (outSample != null) Marshal.ReleaseComObject(outSample);
            }
        }

        return latest;
    }

    private bool EnsureInitialized()
    {
        if (_initialized) return _decoder != null;
        _initialized = true;

        try
        {
            if (MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET) < 0)
                return false;
            _mfStarted = true;

            Type? mftType = Type.GetTypeFromCLSID(CLSID_CMSH264DecoderMFT);
            if (mftType == null) return false;
            object? obj = Activator.CreateInstance(mftType);
            if (obj is not IMFTransform mft) return false;
            _decoder = mft;

            // 开启低延迟模式，关闭 B 帧缓冲排队
            if (_decoder.GetAttributes(out IMFAttributes? attrs) >= 0 && attrs != null)
            {
                try { attrs.SetUINT32(CODECAPI_AVLowLatencyMode, 1); }
                catch { }
                finally { Marshal.ReleaseComObject(attrs); }
            }

            if (MFCreateMediaType(out IMFMediaType? inType) < 0 || inType == null)
                return false;
            try
            {
                inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
                if (_decoder.SetInputType(0, inType, 0) < 0)
                    return false;
            }
            finally
            {
                Marshal.ReleaseComObject(inType);
            }

            if (!ConfigureOutputType())
                return false;

            _decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            _decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
            return true;
        }
        catch
        {
            DisposeDecoderOnly();
            return false;
        }
    }

    private bool ConfigureOutputType()
    {
        if (_decoder == null) return false;
        for (uint i = 0; i < 16; i++)
        {
            int hr = _decoder.GetOutputAvailableType(0, i, out IMFMediaType? avail);
            if (hr < 0 || avail == null) break;
            try
            {
                if (avail.GetGUID(MF_MT_SUBTYPE, out Guid sub) >= 0 && sub == MFVideoFormat_NV12)
                {
                    if (_decoder.SetOutputType(0, avail, 0) >= 0)
                    {
                        if (avail.GetUINT64(MF_MT_FRAME_SIZE, out ulong frameSize) >= 0)
                        {
                            _width = (int)(frameSize >> 32);
                            _height = (int)(frameSize & 0xFFFFFFFF);
                        }
                        if (avail.GetUINT32(MF_MT_DEFAULT_STRIDE, out uint strideVal) >= 0)
                            _stride = (int)strideVal;
                        else
                            _stride = _width;

                        _decoder.GetOutputStreamInfo(0, out MFT_OUTPUT_STREAM_INFO info);
                        _outputBufferSize = info.cbSize > 0
                            ? info.cbSize
                            : (uint)Math.Max(65536, _stride * _height * 3 / 2);
                        return true;
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(avail);
            }
        }
        return false;
    }

    private BitmapSource? ConvertNv12ToBgr32(byte[] nv12, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0) return null;
        int yPlaneSize = stride * height;
        if (nv12.Length < yPlaneSize + stride * (height / 2))
            return null;

        int bgrStride = width * 4;
        int needed = bgrStride * height;
        if (_bgrBuf.Length < needed)
            _bgrBuf = new byte[needed];

        for (int y = 0; y < height; y++)
        {
            int yRow = y * stride;
            int uvRow = yPlaneSize + (y >> 1) * stride;
            int dstRow = y * bgrStride;
            for (int x = 0; x < width; x++)
            {
                int Y = nv12[yRow + x] - 16;
                if (Y < 0) Y = 0;
                int uvIdx = uvRow + (x & ~1);
                int U = nv12[uvIdx] - 128;
                int V = nv12[uvIdx + 1] - 128;

                int c = 298 * Y;
                int r = (c + 409 * V + 128) >> 8;
                int g = (c - 100 * U - 208 * V + 128) >> 8;
                int b = (c + 516 * U + 128) >> 8;

                int p = dstRow + (x << 2);
                _bgrBuf[p] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                _bgrBuf[p + 1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                _bgrBuf[p + 2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                _bgrBuf[p + 3] = 255;
            }
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, _bgrBuf, bgrStride);
        bmp.Freeze();
        return bmp;
    }

    private void DisposeDecoderOnly()
    {
        if (_decoder != null)
        {
            try { _decoder.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
            try { Marshal.ReleaseComObject(_decoder); } catch { }
            _decoder = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeDecoderOnly();
            if (_mfStarted)
            {
                try { MFShutdown(); } catch { }
                _mfStarted = false;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Minimal Media Foundation P/Invoke & COM Interop
    // ---------------------------------------------------------------------

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType? ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample? ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer? ppBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        [MarshalAs(UnmanagedType.Interface)] public IMFSample? pSample;
        public uint dwStatus;
        [MarshalAs(UnmanagedType.Interface)] public IMFCollection? pEvents;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("5BC8A76B-869A-46A3-9B03-FA218A66AEBE")]
    private interface IMFCollection { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3")]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems([MarshalAs(UnmanagedType.Interface)] IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555")]
    private interface IMFMediaType : IMFAttributes
    {
        // Re-declare inherited IMFAttributes slots in exact order for COM vtable layout
        [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare([MarshalAs(UnmanagedType.Interface)] IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems([MarshalAs(UnmanagedType.Interface)] IMFAttributes pDest);
        // IMFMediaType methods
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual([MarshalAs(UnmanagedType.Interface)] IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045FA593-8799-42B8-BC8D-8968C6453507")]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4")]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare([MarshalAs(UnmanagedType.Interface)] IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems([MarshalAs(UnmanagedType.Interface)] IMFAttributes pDest);
        // IMFSample methods
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int AddBuffer([MarshalAs(UnmanagedType.Interface)] IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer([MarshalAs(UnmanagedType.Interface)] IMFMediaBuffer pBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BF94C121-5B05-4E6F-8000-BA598961414D")]
    private interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out uint pdwInputMinimum, out uint pdwInputMaximum, out uint pdwOutputMinimum, out uint pdwOutputMaximum);
        [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        [PreserveSig] int GetStreamIDs(uint dwInputIDArraySize, IntPtr pdwInputIDs, uint dwOutputIDArraySize, IntPtr pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes? pAttributes);
        [PreserveSig] int GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes? pAttributes);
        [PreserveSig] int GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes? pAttributes);
        [PreserveSig] int DeleteInputStream(uint dwStreamID);
        [PreserveSig] int AddInputStreams(uint cStreams, IntPtr adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType? ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType? ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, [MarshalAs(UnmanagedType.Interface)] IMFMediaType? pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, [MarshalAs(UnmanagedType.Interface)] IMFMediaType? pType, uint dwFlags);
        [PreserveSig] int GetInputCurrentType(uint dwInputStreamID, out IMFMediaType? ppType);
        [PreserveSig] int GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType? ppType);
        [PreserveSig] int GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        [PreserveSig] int GetOutputStatus(out uint pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(uint eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, [MarshalAs(UnmanagedType.Interface)] IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, [In, Out, MarshalAs(UnmanagedType.LPArray)] MFT_OUTPUT_DATA_BUFFER[] pOutputSamples, out uint pdwStatus);
    }
}

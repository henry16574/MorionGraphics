using System.Runtime.Versioning;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Capture;

/// <summary>Linux V4L2 原生影格編碼類型。</summary>
public enum V4l2PixelEncoding : byte
{
    Yuyv = 0,
    Nv12 = 1,
    Mjpeg = 2
}

/// <summary>
/// 零第三方相依 Linux V4L2 攝影機即時擷取來源。
/// 內部採用純 <see cref="System.Runtime.InteropServices.LibraryImportAttribute"/> 呼叫 libc，
/// 並提供 <c>protected virtual</c> Extract-and-Override 接縫供無攝影機環境單元測試使用。
/// </summary>
[SupportedOSPlatform("linux")]
public unsafe class LinuxV4l2CameraSource : ICameraCaptureSource
{
    private const int MaxVideoDeviceNodes = 64;
    private const int MmapBufferCount = 4;
    private const int PollTimeoutMs = 1000;

    private readonly PixelFormat _defaultTargetFormat;
    private int _fd = -1;
    private bool _streaming;
    private V4l2PixelEncoding _encoding;
    private nint[]? _mappedPtrs;
    private uint[]? _mappedLengths;
    private byte[]? _rawScratch;
    private byte[]? _rgbaScratch;
    private int _disposed;

    /// <summary>開啟指定索引與選項之 Linux V4L2 攝影機裝置。</summary>
    public LinuxV4l2CameraSource(int deviceIndex = 0, in CameraCaptureOptions options = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deviceIndex);
        _defaultTargetFormat = options.PreferredFormat;

        try
        {
            bool opened = OpenNativeCamera(
                deviceIndex,
                options.Width,
                options.Height,
                options.Fps,
                out int actualWidth,
                out int actualHeight,
                out double actualFps,
                out V4l2PixelEncoding encoding,
                out string deviceName);

            if (!opened || actualWidth <= 0 || actualHeight <= 0)
            {
                throw new InvalidOperationException($"Failed to open V4L2 camera at index {deviceIndex}.");
            }

            Width = actualWidth;
            Height = actualHeight;
            Fps = actualFps;
            _encoding = encoding;
            DeviceName = deviceName;
        }
        catch
        {
            _ = Interlocked.Exchange(ref _disposed, 1);
            CloseNativeCamera();
            throw;
        }
    }

    /// <inheritdoc />
    public string DeviceName { get; }

    /// <inheritdoc />
    public int Width { get; }

    /// <inheritdoc />
    public int Height { get; }

    /// <inheritdoc />
    public double Fps { get; }

    /// <inheritdoc />
    public PixelFormat NativeFormat => PixelFormat.Rgba8888;

    /// <inheritdoc />
    public bool IsOpened => Volatile.Read(ref _disposed) == 0;

    /// <summary>掃描 <c>/dev/video0..63</c> 並回傳支援 V4L2 視訊擷取之裝置清單。</summary>
    public static CameraDeviceInfo[] EnumerateDevices()
    {
        var list = new List<CameraDeviceInfo>();
        int logicalIndex = 0;
        for (int i = 0; i < MaxVideoDeviceNodes; i++)
        {
            string path = $"/dev/video{i}";
            int fd = V4l2NativeInterop.Open(path, V4l2NativeInterop.ORdOnly | V4l2NativeInterop.ONonBlock);
            if (fd < 0)
            {
                continue;
            }

            try
            {
                V4l2NativeInterop.V4l2Capability cap = default;
                if (V4l2NativeInterop.Ioctl(fd, V4l2NativeInterop.VidiocQueryCap, &cap) != 0)
                {
                    continue;
                }

                uint effectiveCaps = cap.Capabilities;
                if ((effectiveCaps & 0x80000000u) != 0) // V4L2_CAP_DEVICE_CAPS
                {
                    effectiveCaps = cap.DeviceCaps;
                }

                if ((effectiveCaps & V4l2NativeInterop.V4l2CapVideoCapture) == 0)
                {
                    continue;
                }

                string card = V4l2NativeInterop.ReadNullTerminatedAscii(cap.Card, 32);
                if (string.IsNullOrWhiteSpace(card))
                {
                    card = V4l2NativeInterop.ReadNullTerminatedAscii(cap.Driver, 16);
                }

                list.Add(new CameraDeviceInfo(logicalIndex++, string.IsNullOrWhiteSpace(card) ? path : card, path));
            }
            finally
            {
                _ = V4l2NativeInterop.Close(fd);
            }
        }

        return [.. list];
    }

    /// <inheritdoc />
    public bool TryReadFramePixmapInto(
        Span<byte> destination,
        out PixmapInfo info,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0)
    {
        info = default;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        PixelFormat effectiveTarget = targetFormat ?? _defaultTargetFormat;
        PixmapInfo dstInfo = CameraPixelHelper.CreateOpaqueInfo(Width, Height, effectiveTarget);
        if (!CameraPixelHelper.TryValidateDestination(in dstInfo, destinationRowBytes, destination.Length, out int dstStride))
        {
            return false;
        }

        int rawCapacity = checked(Math.Max(Width * Height * 2, 1024 * 1024));
        if (!CameraPixelHelper.TryEnsureBuffer(ref _rawScratch, rawCapacity))
        {
            return false;
        }

        if (!ReadNativeFrame(_rawScratch!, out int bytesWritten, out V4l2PixelEncoding frameEncoding) ||
            bytesWritten <= 0 || bytesWritten > _rawScratch!.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> rawFrame = _rawScratch.AsSpan(0, bytesWritten);
        if (frameEncoding == V4l2PixelEncoding.Mjpeg)
        {
            return ImageCodec.TryDecodePixmapInto(rawFrame, destination, out info, out _, effectiveTarget, dstStride);
        }

        if (effectiveTarget == PixelFormat.Rgba8888 && dstStride == dstInfo.MinimumRowBytes)
        {
            bool directOk = frameEncoding == V4l2PixelEncoding.Yuyv
                ? CameraPixelHelper.DecodeYuyvToRgba(rawFrame, Width, Height, destination)
                : CameraPixelHelper.DecodeNv12ToRgba(rawFrame, Width, Height, destination);
            if (!directOk)
            {
                return false;
            }

            info = dstInfo;
            return true;
        }

        int rgbaBytes = checked(Width * Height * 4);
        if (!CameraPixelHelper.TryEnsureBuffer(ref _rgbaScratch, rgbaBytes))
        {
            return false;
        }

        Span<byte> rgbaSpan = _rgbaScratch!.AsSpan(0, rgbaBytes);
        bool decoded = frameEncoding == V4l2PixelEncoding.Yuyv
            ? CameraPixelHelper.DecodeYuyvToRgba(rawFrame, Width, Height, rgbaSpan)
            : CameraPixelHelper.DecodeNv12ToRgba(rawFrame, Width, Height, rgbaSpan);
        if (!decoded)
        {
            return false;
        }

        PixmapInfo srcInfo = CameraPixelHelper.CreateOpaqueInfo(Width, Height, PixelFormat.Rgba8888);
        CameraPixelHelper.ConvertScratchToDestination(rgbaSpan, in srcInfo, destination, in dstInfo, dstStride);
        info = dstInfo;
        return true;
    }

    /// <inheritdoc />
    public bool TryGetProperty(CameraProperty property, out double value)
    {
        value = 0.0;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        return TryGetNativeProperty(property, out value);
    }

    /// <inheritdoc />
    public bool TrySetProperty(CameraProperty property, double value)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(value))
        {
            return false;
        }

        return TrySetNativeProperty(property, value);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Finalizer 備援釋放 V4L2 mmap 緩衝與檔案描述子。</summary>
    ~LinuxV4l2CameraSource() => Dispose(disposing: false);

    /// <summary>釋放託管與非託管 V4L2 資源（冪等）。</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (disposing)
        {
            _rawScratch = null;
            _rgbaScratch = null;
            CloseNativeCamera();
        }
        else if (!Environment.HasShutdownStarted)
        {
            CloseNativeCamera();
        }
    }

    /// <summary>開啟原生 V4L2 裝置並協商 YUYV/NV12/MJPEG 格式與 mmap 串流（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool OpenNativeCamera(
        int deviceIndex,
        int desiredWidth,
        int desiredHeight,
        double desiredFps,
        out int actualWidth,
        out int actualHeight,
        out double actualFps,
        out V4l2PixelEncoding encoding,
        out string deviceName)
    {
        actualWidth = 0;
        actualHeight = 0;
        actualFps = 0.0;
        encoding = V4l2PixelEncoding.Yuyv;
        deviceName = string.Empty;

        CameraDeviceInfo[] devices = EnumerateDevices();
        if ((uint)deviceIndex >= (uint)devices.Length)
        {
            return false;
        }

        CameraDeviceInfo target = devices[deviceIndex];
        deviceName = target.FriendlyName;
        _fd = V4l2NativeInterop.Open(target.DeviceId, V4l2NativeInterop.ORdWr | V4l2NativeInterop.ONonBlock);
        if (_fd < 0)
        {
            return false;
        }

        uint reqWidth = desiredWidth > 0 ? (uint)desiredWidth : 640u;
        uint reqHeight = desiredHeight > 0 ? (uint)desiredHeight : 480u;
        Span<uint> candidates = [V4l2NativeInterop.V4l2PixFmtYuyv, V4l2NativeInterop.V4l2PixFmtNv12, V4l2NativeInterop.V4l2PixFmtMjpeg];
        bool fmtOk = false;
        uint chosenFourCc = 0;

        foreach (uint fourCc in candidates)
        {
            V4l2NativeInterop.V4l2Format fmt = default;
            fmt.Type = V4l2NativeInterop.V4l2BufTypeVideoCapture;
            fmt.Pix.Width = reqWidth;
            fmt.Pix.Height = reqHeight;
            fmt.Pix.PixelFormat = fourCc;
            fmt.Pix.Field = V4l2NativeInterop.V4l2FieldAny;
            if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocSetFmt, &fmt) == 0 && fmt.Pix.Width > 0 && fmt.Pix.Height > 0)
            {
                actualWidth = (int)fmt.Pix.Width;
                actualHeight = (int)fmt.Pix.Height;
                chosenFourCc = fmt.Pix.PixelFormat;
                fmtOk = TryMapEncoding(chosenFourCc, out encoding);
                if (fmtOk)
                {
                    break;
                }
            }
        }

        if (!fmtOk)
        {
            CloseNativeCamera();
            return false;
        }

        if (double.IsFinite(desiredFps) && desiredFps > 0.0)
        {
            V4l2NativeInterop.V4l2StreamParm parm = default;
            parm.Type = V4l2NativeInterop.V4l2BufTypeVideoCapture;
            parm.TimePerFrameNumerator = 1u;
            parm.TimePerFrameDenominator = (uint)Math.Clamp(Math.Round(desiredFps), 1.0, uint.MaxValue);
            if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocSetParm, &parm) == 0 &&
                parm.TimePerFrameNumerator > 0 && parm.TimePerFrameDenominator > 0)
            {
                actualFps = (double)parm.TimePerFrameDenominator / parm.TimePerFrameNumerator;
            }
            else
            {
                actualFps = desiredFps;
            }
        }
        else
        {
            actualFps = 30.0;
        }

        V4l2NativeInterop.V4l2RequestBuffers req = default;
        req.Count = MmapBufferCount;
        req.Type = V4l2NativeInterop.V4l2BufTypeVideoCapture;
        req.Memory = V4l2NativeInterop.V4l2MemoryMmap;
        if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocReqBufs, &req) != 0 || req.Count == 0)
        {
            CloseNativeCamera();
            return false;
        }

        int bufCount = (int)req.Count;
        _mappedPtrs = new nint[bufCount];
        _mappedLengths = new uint[bufCount];

        for (int i = 0; i < bufCount; i++)
        {
            V4l2NativeInterop.V4l2Buffer buf = default;
            buf.Type = V4l2NativeInterop.V4l2BufTypeVideoCapture;
            buf.Memory = V4l2NativeInterop.V4l2MemoryMmap;
            buf.Index = (uint)i;
            if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocQueryBuf, &buf) != 0)
            {
                CloseNativeCamera();
                return false;
            }

            nint mapped = V4l2NativeInterop.Mmap(
                0,
                buf.Length,
                V4l2NativeInterop.ProtRead | V4l2NativeInterop.ProtWrite,
                V4l2NativeInterop.MapShared,
                _fd,
                (nint)buf.OffsetOrUserPtr);
            if (mapped == V4l2NativeInterop.MapFailed)
            {
                CloseNativeCamera();
                return false;
            }

            _mappedPtrs[i] = mapped;
            _mappedLengths[i] = buf.Length;

            if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocQBuf, &buf) != 0)
            {
                CloseNativeCamera();
                return false;
            }
        }

        int streamType = (int)V4l2NativeInterop.V4l2BufTypeVideoCapture;
        if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocStreamOn, &streamType) != 0)
        {
            CloseNativeCamera();
            return false;
        }

        _streaming = true;
        return true;
    }

    /// <summary>從 V4L2 mmap 環形佇列讀取一幀原始資料（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool ReadNativeFrame(byte[] scratchBuffer, out int bytesWritten, out V4l2PixelEncoding encoding)
    {
        bytesWritten = 0;
        encoding = _encoding;
        if (_fd < 0 || !_streaming || _mappedPtrs is null || _mappedLengths is null)
        {
            return false;
        }

        V4l2NativeInterop.V4l2PollFd pfd = new()
        {
            Fd = _fd,
            Events = V4l2NativeInterop.PollIn
        };
        if (V4l2NativeInterop.Poll(&pfd, 1, PollTimeoutMs) <= 0 || (pfd.Revents & V4l2NativeInterop.PollIn) == 0)
        {
            return false;
        }

        V4l2NativeInterop.V4l2Buffer buf = default;
        buf.Type = V4l2NativeInterop.V4l2BufTypeVideoCapture;
        buf.Memory = V4l2NativeInterop.V4l2MemoryMmap;
        if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocDQBuf, &buf) != 0)
        {
            return false;
        }

        try
        {
            int idx = (int)buf.Index;
            if ((uint)idx >= (uint)_mappedPtrs.Length)
            {
                return false;
            }

            nint ptr = _mappedPtrs[idx];
            int count = (int)Math.Min(buf.BytesUsed, _mappedLengths[idx]);
            if (ptr == 0 || count <= 0 || count > scratchBuffer.Length)
            {
                return false;
            }

            new ReadOnlySpan<byte>((void*)ptr, count).CopyTo(scratchBuffer);
            bytesWritten = count;
            return true;
        }
        finally
        {
            _ = V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocQBuf, &buf);
        }
    }

    /// <summary>透過 <c>VIDIOC_G_CTRL</c> 讀取攝影機屬性（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TryGetNativeProperty(CameraProperty property, out double value)
    {
        value = 0.0;
        if (_fd < 0 || !TryMapControlId(property, out uint cid, out bool isAutoExposure))
        {
            return false;
        }

        V4l2NativeInterop.V4l2Control ctrl = new() { Id = cid };
        if (V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocGetCtrl, &ctrl) != 0)
        {
            return false;
        }

        value = isAutoExposure
            ? (ctrl.Value == V4l2NativeInterop.V4l2ExposureAuto ? 1.0 : 0.0)
            : ctrl.Value;
        return true;
    }

    /// <summary>透過 <c>VIDIOC_S_CTRL</c> 設定攝影機屬性（Extract-and-Override 測試接縫）。</summary>
    protected virtual bool TrySetNativeProperty(CameraProperty property, double value)
    {
        if (_fd < 0 || !TryMapControlId(property, out uint cid, out bool isAutoExposure))
        {
            return false;
        }

        int nativeVal = isAutoExposure
            ? (value > 0.5 ? V4l2NativeInterop.V4l2ExposureAuto : V4l2NativeInterop.V4l2ExposureManual)
            : (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);

        V4l2NativeInterop.V4l2Control ctrl = new() { Id = cid, Value = nativeVal };
        return V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocSetCtrl, &ctrl) == 0;
    }

    /// <summary>停止串流、解除 mmap 並關閉檔案描述子（Extract-and-Override 測試接縫）。</summary>
    protected virtual void CloseNativeCamera()
    {
        if (_fd >= 0 && _streaming)
        {
            int streamType = (int)V4l2NativeInterop.V4l2BufTypeVideoCapture;
            _ = V4l2NativeInterop.Ioctl(_fd, V4l2NativeInterop.VidiocStreamOff, &streamType);
            _streaming = false;
        }

        if (_mappedPtrs is not null && _mappedLengths is not null)
        {
            for (int i = 0; i < _mappedPtrs.Length; i++)
            {
                if (_mappedPtrs[i] != 0 && _mappedLengths[i] > 0)
                {
                    _ = V4l2NativeInterop.Munmap(_mappedPtrs[i], _mappedLengths[i]);
                }
            }
        }

        _mappedPtrs = null;
        _mappedLengths = null;

        if (_fd >= 0)
        {
            _ = V4l2NativeInterop.Close(_fd);
            _fd = -1;
        }
    }

    private static bool TryMapEncoding(uint fourCc, out V4l2PixelEncoding encoding)
    {
        switch (fourCc)
        {
            case V4l2NativeInterop.V4l2PixFmtYuyv:
                encoding = V4l2PixelEncoding.Yuyv;
                return true;
            case V4l2NativeInterop.V4l2PixFmtNv12:
                encoding = V4l2PixelEncoding.Nv12;
                return true;
            case V4l2NativeInterop.V4l2PixFmtMjpeg:
                encoding = V4l2PixelEncoding.Mjpeg;
                return true;
            default:
                encoding = default;
                return false;
        }
    }

    private static bool TryMapControlId(CameraProperty property, out uint cid, out bool isAutoExposure)
    {
        isAutoExposure = false;
        switch (property)
        {
            case CameraProperty.Brightness:
                cid = V4l2NativeInterop.CidBrightness;
                return true;
            case CameraProperty.Contrast:
                cid = V4l2NativeInterop.CidContrast;
                return true;
            case CameraProperty.Saturation:
                cid = V4l2NativeInterop.CidSaturation;
                return true;
            case CameraProperty.Exposure:
                cid = V4l2NativeInterop.CidExposureAbsolute;
                return true;
            case CameraProperty.AutoExposure:
                cid = V4l2NativeInterop.CidExposureAuto;
                isAutoExposure = true;
                return true;
            case CameraProperty.Gain:
                cid = V4l2NativeInterop.CidGain;
                return true;
            case CameraProperty.Focus:
                cid = V4l2NativeInterop.CidFocusAbsolute;
                return true;
            case CameraProperty.AutoFocus:
                cid = V4l2NativeInterop.CidFocusAuto;
                return true;
            case CameraProperty.WhiteBalance:
                cid = V4l2NativeInterop.CidWhiteBalanceTemperature;
                return true;
            case CameraProperty.Zoom:
                cid = V4l2NativeInterop.CidZoomAbsolute;
                return true;
            default:
                cid = 0;
                return false;
        }
    }
}

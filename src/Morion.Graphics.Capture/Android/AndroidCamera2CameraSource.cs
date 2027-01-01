using Morion.Graphics.Imaging;

namespace Morion.Graphics.Capture;

/// <summary>
/// 跨平台可測試的 Android Camera2 攝影機擷取來源。
/// 支援注入自訂 <see cref="IAndroidCamera2NativeBridge"/> 供非 Android 環境進行單元測試，
/// 並於穩態以零託管配置將 <c>YUV_420_888</c>（平面 I420 / 半平面 NV12 / NV21）轉換為目標像素格式。
/// </summary>
public sealed class AndroidCamera2CameraSource : ICameraCaptureSource
{
    private readonly IAndroidCamera2NativeBridge _bridge;
    private readonly bool _ownsBridge;
    private readonly PixelFormat _defaultTargetFormat;
    private byte[]? _yScratch;
    private byte[]? _uScratch;
    private byte[]? _vScratch;
    private byte[]? _rgbaScratch;
    private int _disposed;

    /// <summary>在 Android 平台使用預設 Camera2 NDK 橋接開啟指定索引之攝影機。</summary>
    public AndroidCamera2CameraSource(int deviceIndex = 0, in CameraCaptureOptions options = default)
        : this(
            OperatingSystem.IsAndroid()
                ? new AndroidCamera2NativeBridge()
                : throw new PlatformNotSupportedException("Android Camera2 capture is only supported on Android."),
            ownsBridge: true,
            deviceIndex,
            in options)
    {
    }

    /// <summary>使用外部注入之 <see cref="IAndroidCamera2NativeBridge"/> 開啟指定索引之攝影機。</summary>
    public AndroidCamera2CameraSource(
        IAndroidCamera2NativeBridge bridge,
        int deviceIndex = 0,
        in CameraCaptureOptions options = default)
        : this(bridge, ownsBridge: false, deviceIndex, in options)
    {
    }

    internal AndroidCamera2CameraSource(
        IAndroidCamera2NativeBridge bridge,
        bool ownsBridge,
        int deviceIndex,
        in CameraCaptureOptions options)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentOutOfRangeException.ThrowIfNegative(deviceIndex);

        _bridge = bridge;
        _ownsBridge = ownsBridge;
        _defaultTargetFormat = options.PreferredFormat;

        try
        {
            if (!_bridge.TryOpen(
                deviceIndex,
                options.Width,
                options.Height,
                options.Fps,
                out int actualWidth,
                out int actualHeight,
                out double actualFps,
                out string deviceName) || actualWidth <= 0 || actualHeight <= 0)
            {
                throw new InvalidOperationException($"Failed to open Android Camera2 device at index {deviceIndex}.");
            }

            Width = actualWidth;
            Height = actualHeight;
            Fps = actualFps;
            DeviceName = deviceName;
        }
        catch
        {
            _ = Interlocked.Exchange(ref _disposed, 1);
            try
            {
                _bridge.Close();
            }
            finally
            {
                if (_ownsBridge)
                {
                    _bridge.Dispose();
                }
            }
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

    /// <summary>列舉目前系統可用的 Android Camera2 攝影機裝置。</summary>
    public static CameraDeviceInfo[] EnumerateDevices()
    {
        if (!OperatingSystem.IsAndroid())
        {
            return [];
        }

        using var bridge = new AndroidCamera2NativeBridge();
        return bridge.EnumerateDevices();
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

        int yCapacity = checked(Width * Height);
        int chromaW = (Width + 1) >> 1;
        int chromaH = (Height + 1) >> 1;
        int uvCapacity = checked(chromaW * 2 * chromaH);

        if (!CameraPixelHelper.TryEnsureBuffer(ref _yScratch, yCapacity) ||
            !CameraPixelHelper.TryEnsureBuffer(ref _uScratch, uvCapacity) ||
            !CameraPixelHelper.TryEnsureBuffer(ref _vScratch, uvCapacity))
        {
            return false;
        }

        if (!_bridge.TryReadFrameYuv420(_yScratch!, _uScratch!, _vScratch!, out AndroidYuv420Frame frame))
        {
            return false;
        }

        if (frame.Width != Width || frame.Height != Height)
        {
            return false;
        }

        if (!ValidateYuv420Frame(in frame))
        {
            return false;
        }

        switch (effectiveTarget)
        {
            case PixelFormat.Rgba8888:
                DecodeYuv420Direct(in frame, destination, dstStride, DirectOutputMode.Rgba8888);
                break;
            case PixelFormat.Bgra8888:
                DecodeYuv420Direct(in frame, destination, dstStride, DirectOutputMode.Bgra8888);
                break;
            case PixelFormat.Rgb888:
                DecodeYuv420Direct(in frame, destination, dstStride, DirectOutputMode.Rgb888);
                break;
            case PixelFormat.Bgr888:
                DecodeYuv420Direct(in frame, destination, dstStride, DirectOutputMode.Bgr888);
                break;
            case PixelFormat.Gray8:
                DecodeYuv420Direct(in frame, destination, dstStride, DirectOutputMode.Gray8);
                break;
            default:
                int rgbaBytes = checked(Width * Height * 4);
                if (!CameraPixelHelper.TryEnsureBuffer(ref _rgbaScratch, rgbaBytes))
                {
                    return false;
                }

                Span<byte> rgbaSpan = _rgbaScratch!.AsSpan(0, rgbaBytes);
                DecodeYuv420Direct(in frame, rgbaSpan, Width * 4, DirectOutputMode.Rgba8888);
                PixmapInfo srcInfo = CameraPixelHelper.CreateOpaqueInfo(Width, Height, PixelFormat.Rgba8888);
                CameraPixelHelper.ConvertScratchToDestination(rgbaSpan, in srcInfo, destination, in dstInfo, dstStride);
                break;
        }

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

        return _bridge.TryGetProperty(property, out value);
    }

    /// <inheritdoc />
    public bool TrySetProperty(CameraProperty property, double value)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(value))
        {
            return false;
        }

        return _bridge.TrySetProperty(property, value);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _yScratch = null;
        _uScratch = null;
        _vScratch = null;
        _rgbaScratch = null;
        try
        {
            _bridge.Close();
        }
        finally
        {
            if (_ownsBridge)
            {
                _bridge.Dispose();
            }
        }
    }

    private enum DirectOutputMode : byte
    {
        Rgba8888 = 0,
        Bgra8888 = 1,
        Rgb888 = 2,
        Bgr888 = 3,
        Gray8 = 4
    }

    private static bool ValidateYuv420Frame(in AndroidYuv420Frame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            return false;
        }

        if (frame.YPlane is null || frame.UPlane is null || frame.VPlane is null)
        {
            return false;
        }

        if (frame.YRowStride < frame.Width ||
            frame.UPixelStride <= 0 || frame.VPixelStride <= 0 ||
            frame.URowStride <= 0 || frame.VRowStride <= 0)
        {
            return false;
        }

        if (frame.YLen <= 0 || frame.YLen > frame.YPlane.Length ||
            frame.ULen <= 0 || frame.ULen > frame.UPlane.Length ||
            frame.VLen <= 0 || frame.VLen > frame.VPlane.Length)
        {
            return false;
        }

        int chromaW = (frame.Width + 1) >> 1;
        int chromaH = (frame.Height + 1) >> 1;

        long minY = ((long)(frame.Height - 1) * frame.YRowStride) + frame.Width;
        long minU = ((long)(chromaH - 1) * frame.URowStride) + ((long)(chromaW - 1) * frame.UPixelStride) + 1L;
        long minV = ((long)(chromaH - 1) * frame.VRowStride) + ((long)(chromaW - 1) * frame.VPixelStride) + 1L;

        return frame.YLen >= minY && frame.ULen >= minU && frame.VLen >= minV &&
               frame.URowStride >= ((long)(chromaW - 1) * frame.UPixelStride) + 1L &&
               frame.VRowStride >= ((long)(chromaW - 1) * frame.VPixelStride) + 1L;
    }

    private static void DecodeYuv420Direct(
        in AndroidYuv420Frame frame,
        Span<byte> dst,
        int dstStride,
        DirectOutputMode mode)
    {
        int width = frame.Width;
        int height = frame.Height;
        ReadOnlySpan<byte> yPlane = frame.YPlane.AsSpan(0, frame.YLen);
        ReadOnlySpan<byte> uPlane = frame.UPlane.AsSpan(0, frame.ULen);
        ReadOnlySpan<byte> vPlane = frame.VPlane.AsSpan(0, frame.VLen);
        int yRowStride = frame.YRowStride;
        int uRowStride = frame.URowStride;
        int vRowStride = frame.VRowStride;
        int uPixelStride = frame.UPixelStride;
        int vPixelStride = frame.VPixelStride;

        if (mode == DirectOutputMode.Gray8)
        {
            for (int y = 0; y < height; y++)
            {
                int yRow = y * yRowStride;
                int dstRow = y * dstStride;
                for (int x = 0; x < width; x++)
                {
                    int c = yPlane[yRow + x] - 16;
                    if (c < 0)
                    {
                        c = 0;
                    }

                    dst[dstRow + x] = (byte)Math.Clamp((298 * c + 128) >> 8, 0, 255);
                }
            }
            return;
        }

        int bpp = mode is DirectOutputMode.Rgba8888 or DirectOutputMode.Bgra8888 ? 4 : 3;
        bool swapRb = mode is DirectOutputMode.Bgra8888 or DirectOutputMode.Bgr888;
        bool hasAlpha = bpp == 4;

        for (int y = 0; y < height; y++)
        {
            int yRow = y * yRowStride;
            int cy = y >> 1;
            int uRow = cy * uRowStride;
            int vRow = cy * vRowStride;
            int dstRow = y * dstStride;

            for (int x = 0; x < width; x++)
            {
                int c = yPlane[yRow + x] - 16;
                if (c < 0)
                {
                    c = 0;
                }

                int cx = x >> 1;
                int u = uPlane[uRow + (cx * uPixelStride)] - 128;
                int v = vPlane[vRow + (cx * vPixelStride)] - 128;

                int r = Math.Clamp((298 * c + 409 * v + 128) >> 8, 0, 255);
                int g = Math.Clamp((298 * c - 100 * u - 208 * v + 128) >> 8, 0, 255);
                int b = Math.Clamp((298 * c + 516 * u + 128) >> 8, 0, 255);

                int dstIdx = dstRow + (x * bpp);
                if (swapRb)
                {
                    dst[dstIdx] = (byte)b;
                    dst[dstIdx + 1] = (byte)g;
                    dst[dstIdx + 2] = (byte)r;
                }
                else
                {
                    dst[dstIdx] = (byte)r;
                    dst[dstIdx + 1] = (byte)g;
                    dst[dstIdx + 2] = (byte)b;
                }

                if (hasAlpha)
                {
                    dst[dstIdx + 3] = 255;
                }
            }
        }
    }
}

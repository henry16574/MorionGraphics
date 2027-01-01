using Morion.Graphics.Imaging;

namespace Morion.Graphics.Capture;

/// <summary>
/// 跨平台可測試的 macOS AVFoundation 攝影機擷取來源。
/// 支援注入自訂 <see cref="IMacOsCameraNativeBridge"/> 供非 macOS 環境進行單元測試。
/// </summary>
public sealed class MacOsAvFoundationCameraSource : ICameraCaptureSource
{
    private readonly IMacOsCameraNativeBridge _bridge;
    private readonly bool _ownsBridge;
    private readonly PixelFormat _defaultTargetFormat;
    private byte[]? _nativeScratch;
    private int _disposed;

    /// <summary>在 macOS 平台使用預設 AVFoundation Objective-C 橋接開啟指定索引之攝影機。</summary>
    public MacOsAvFoundationCameraSource(int deviceIndex = 0, in CameraCaptureOptions options = default)
        : this(
            OperatingSystem.IsMacOS()
                ? new MacOsAvFoundationNativeBridge()
                : throw new PlatformNotSupportedException("AVFoundation camera capture is only supported on macOS."),
            ownsBridge: true,
            deviceIndex,
            in options)
    {
    }

    /// <summary>使用外部注入之 <see cref="IMacOsCameraNativeBridge"/> 開啟指定索引之攝影機。</summary>
    public MacOsAvFoundationCameraSource(
        IMacOsCameraNativeBridge bridge,
        int deviceIndex = 0,
        in CameraCaptureOptions options = default)
        : this(bridge, ownsBridge: false, deviceIndex, in options)
    {
    }

    private MacOsAvFoundationCameraSource(
        IMacOsCameraNativeBridge bridge,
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
                out PixelFormat nativeFormat,
                out string deviceName) || actualWidth <= 0 || actualHeight <= 0)
            {
                throw new InvalidOperationException($"Failed to open AVFoundation camera at index {deviceIndex}.");
            }

            Width = actualWidth;
            Height = actualHeight;
            Fps = actualFps;
            NativeFormat = nativeFormat;
            DeviceName = deviceName;
        }
        catch
        {
            _bridge.Close();
            if (_ownsBridge)
            {
                _bridge.Dispose();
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
    public PixelFormat NativeFormat { get; }

    /// <inheritdoc />
    public bool IsOpened => Volatile.Read(ref _disposed) == 0;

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

        PixmapInfo srcInfo = CameraPixelHelper.CreateOpaqueInfo(Width, Height, NativeFormat);
        int srcBytes = checked(srcInfo.MinimumRowBytes * Height);

        if (!CameraPixelHelper.TryEnsureBuffer(ref _nativeScratch, srcBytes))
        {
            return false;
        }

        byte[] scratchBuffer = _nativeScratch!;
        if (!_bridge.TryReadFrame(scratchBuffer, 0, srcBytes, out int written) || written < srcBytes)
        {
            return false;
        }

        CameraPixelHelper.ConvertScratchToDestination(scratchBuffer.AsSpan(0, srcBytes), in srcInfo, destination, in dstInfo, dstStride);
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

        _nativeScratch = null;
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
}

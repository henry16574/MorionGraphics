using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>macOS VideoToolbox 原生視訊編解碼橋接契約（零配置指標界面，相容 NativeAOT 與 NSubstitute Mock）。</summary>
public interface IMacOsVideoToolboxBridge
{
    /// <summary>指示目前環境之 VideoToolbox 是否支援硬體加速。</summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>組態 VideoToolbox 編碼會話。</summary>
    bool TryConfigureEncoder(in VideoEncodeConfig config, out ReadOnlyMemory<byte> codecConfig);

    /// <summary>透過 VideoToolbox 編碼單一視訊影格（傳入已固定之像素指標與長度以達成零拷貝並相容 Mock）。</summary>
    bool TryEncodeFrame(
        nint pixelsPtr,
        int pixelsLength,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded);

    /// <summary>排出 VideoToolbox 編碼會話中剩餘影格。</summary>
    bool TryFlushEncoder(out EncodedVideoFrame encoded);

    /// <summary>組態 VideoToolbox 解碼會話。</summary>
    bool TryConfigureDecoder(in VideoTrackConfig config);

    /// <summary>透過 VideoToolbox 解碼單一封包為 RGBA 影格。</summary>
    bool TryDecodeFrame(nint packetPtr, int packetLength, [NotNullWhen(true)] out RgbaImage? frame);

    /// <summary>重置解碼會話狀態。</summary>
    void ResetDecoder();

    /// <summary>釋放編碼器原生會話資源。</summary>
    void DisposeEncoder();

    /// <summary>釋放解碼器原生會話資源。</summary>
    void DisposeDecoder();
}

/// <summary>Linux VA-API / Vulkan Video 原生視訊編解碼橋接契約（零配置指標界面，相容 NativeAOT 與 NSubstitute Mock）。</summary>
public interface ILinuxVaApiVideoBridge
{
    /// <summary>指示目前環境之 VA-API / Vulkan Video 是否支援硬體加速。</summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>組態 VA-API 編碼管線。</summary>
    bool TryConfigureEncoder(in VideoEncodeConfig config, out ReadOnlyMemory<byte> codecConfig);

    /// <summary>透過 VA-API 編碼單一視訊影格。</summary>
    bool TryEncodeFrame(
        nint pixelsPtr,
        int pixelsLength,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded);

    /// <summary>排出 VA-API 編碼管線中剩餘影格。</summary>
    bool TryFlushEncoder(out EncodedVideoFrame encoded);

    /// <summary>組態 VA-API 解碼管線。</summary>
    bool TryConfigureDecoder(in VideoTrackConfig config);

    /// <summary>透過 VA-API 解碼單一封包為 RGBA 影格。</summary>
    bool TryDecodeFrame(nint packetPtr, int packetLength, [NotNullWhen(true)] out RgbaImage? frame);

    /// <summary>重置解碼管線狀態。</summary>
    void ResetDecoder();

    /// <summary>釋放編碼器原生資源。</summary>
    void DisposeEncoder();

    /// <summary>釋放解碼器原生資源。</summary>
    void DisposeDecoder();
}

/// <summary>Android <c>AMediaCodec</c> 原生視訊編解碼橋接契約（零配置指標界面，相容 NativeAOT 與 NSubstitute Mock）。</summary>
public interface IAndroidMediaCodecBridge
{
    /// <summary>指示目前環境之 <c>AMediaCodec</c> 是否支援硬體加速。</summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>組態 <c>AMediaCodec</c> 編碼器。</summary>
    bool TryConfigureEncoder(in VideoEncodeConfig config, out ReadOnlyMemory<byte> codecConfig);

    /// <summary>透過 <c>AMediaCodec</c> 編碼單一視訊影格。</summary>
    bool TryEncodeFrame(
        nint pixelsPtr,
        int pixelsLength,
        int rowBytes,
        PixelFormat format,
        long pts,
        bool forceKeyFrame,
        out EncodedVideoFrame encoded);

    /// <summary>排出 <c>AMediaCodec</c> 編碼器中剩餘影格。</summary>
    bool TryFlushEncoder(out EncodedVideoFrame encoded);

    /// <summary>組態 <c>AMediaCodec</c> 解碼器。</summary>
    bool TryConfigureDecoder(in VideoTrackConfig config);

    /// <summary>透過 <c>AMediaCodec</c> 解碼單一封包為 RGBA 影格。</summary>
    bool TryDecodeFrame(nint packetPtr, int packetLength, [NotNullWhen(true)] out RgbaImage? frame);

    /// <summary>重置解碼器狀態。</summary>
    void ResetDecoder();

    /// <summary>釋放編碼器原生資源。</summary>
    void DisposeEncoder();

    /// <summary>釋放解碼器原生資源。</summary>
    void DisposeDecoder();
}

internal static class CrossPlatformVideoValidation
{
    public const int MaxVideoDimension = 16384;

    public static bool IsValidEncodeConfig(in VideoEncodeConfig config, string expectedFourCc) =>
        string.Equals(config.CodecFourCc, expectedFourCc, StringComparison.Ordinal) &&
        config.Width > 0 && config.Height > 0 &&
        config.Width <= MaxVideoDimension && config.Height <= MaxVideoDimension &&
        config.FpsNumerator > 0 && config.FpsDenominator > 0 &&
        config.BitrateBps > 0 &&
        config.KeyFrameInterval >= 0;

    public static bool IsValidEncodeInput(ReadOnlySpan<byte> pixels, int rowBytes, int width, int height, PixelFormat format)
    {
        if (pixels.IsEmpty || width <= 0 || height <= 0) return false;
        int bpp = format switch
        {
            PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x => 4,
            PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
            _ => 0
        };
        if (bpp == 0) return false;
        long minRow = (long)width * bpp;
        if (rowBytes < minRow) return false;
        return pixels.Length >= (long)(height - 1) * rowBytes + minRow;
    }

    public static bool IsValidDecodeConfig(in VideoTrackConfig config, string expectedFourCc) =>
        string.Equals(config.CodecFourCc, expectedFourCc, StringComparison.Ordinal) &&
        config.Width >= 0 && config.Height >= 0 &&
        config.Width <= MaxVideoDimension && config.Height <= MaxVideoDimension;

    public static void ValidateFourCc(string codecFourCc)
    {
        if (string.IsNullOrWhiteSpace(codecFourCc))
            throw new ArgumentException("CodecFourCc cannot be null or whitespace.", nameof(codecFourCc));
    }
}

/// <summary>macOS VideoToolbox 硬體視訊編碼器配接類別。</summary>
public sealed unsafe class MacOsVideoToolboxVideoEncoder : IVideoFrameEncoder
{
    private readonly IMacOsVideoToolboxBridge _bridge;
    private readonly Lock _gate = new();
    private VideoEncodeConfig _config;
    private bool _configured;
    private bool _disposed;

    public MacOsVideoToolboxVideoEncoder(string codecFourCc, IMacOsVideoToolboxBridge bridge)
    {
        CrossPlatformVideoValidation.ValidateFourCc(codecFourCc);
        ArgumentNullException.ThrowIfNull(bridge);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated => _bridge.IsHardwareAccelerated;
    public ReadOnlyMemory<byte> CodecConfiguration { get; private set; }

    public bool TryConfigure(in VideoEncodeConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CrossPlatformVideoValidation.IsValidEncodeConfig(in config, CodecFourCc))
                return false;

            if (!_bridge.TryConfigureEncoder(in config, out ReadOnlyMemory<byte> codecConfig))
                return false;

            _config = config;
            CodecConfiguration = codecConfig;
            _configured = true;
            return true;
        }
    }

    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels, int rowBytes, PixelFormat format, long pts, bool forceKeyFrame, out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            if (!_configured || !CrossPlatformVideoValidation.IsValidEncodeInput(pixels, rowBytes, _config.Width, _config.Height, format))
                return false;

            bool ok;
            fixed (byte* pPixels = pixels)
            {
                ok = _bridge.TryEncodeFrame((nint)pPixels, pixels.Length, rowBytes, format, pts, forceKeyFrame, out encoded);
            }
            if (ok && !encoded.CodecConfiguration.IsEmpty)
                CodecConfiguration = encoded.CodecConfiguration;
            return ok;
        }
    }

    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            return _configured && _bridge.TryFlushEncoder(out encoded);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _configured = false;
            _bridge.DisposeEncoder();
        }
    }
}

/// <summary>macOS VideoToolbox 硬體視訊解碼器配接類別。</summary>
public sealed unsafe class MacOsVideoToolboxVideoDecoder : IVideoTrackDecoder
{
    private readonly IMacOsVideoToolboxBridge _bridge;
    private readonly Lock _gate = new();
    private bool _configured;
    private bool _disposed;

    public MacOsVideoToolboxVideoDecoder(string codecFourCc, IMacOsVideoToolboxBridge bridge)
    {
        CrossPlatformVideoValidation.ValidateFourCc(codecFourCc);
        ArgumentNullException.ThrowIfNull(bridge);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated => _bridge.IsHardwareAccelerated;

    public bool TryConfigure(in VideoTrackConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CrossPlatformVideoValidation.IsValidDecodeConfig(in config, CodecFourCc))
                return false;
            _configured = _bridge.TryConfigureDecoder(in config);
            return _configured;
        }
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            frame = null;
            if (!_configured || packetBytes.IsEmpty)
                return false;
            fixed (byte* pPacket = packetBytes)
            {
                return _bridge.TryDecodeFrame((nint)pPacket, packetBytes.Length, out frame);
            }
        }
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    public void Reset()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_configured) _bridge.ResetDecoder();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _configured = false;
            _bridge.DisposeDecoder();
        }
    }
}

/// <summary>Linux VA-API / Vulkan Video 硬體視訊編碼器配接類別。</summary>
public sealed unsafe class LinuxVaApiVideoEncoder : IVideoFrameEncoder
{
    private readonly ILinuxVaApiVideoBridge _bridge;
    private readonly Lock _gate = new();
    private VideoEncodeConfig _config;
    private bool _configured;
    private bool _disposed;

    public LinuxVaApiVideoEncoder(string codecFourCc, ILinuxVaApiVideoBridge bridge)
    {
        CrossPlatformVideoValidation.ValidateFourCc(codecFourCc);
        ArgumentNullException.ThrowIfNull(bridge);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated => _bridge.IsHardwareAccelerated;
    public ReadOnlyMemory<byte> CodecConfiguration { get; private set; }

    public bool TryConfigure(in VideoEncodeConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CrossPlatformVideoValidation.IsValidEncodeConfig(in config, CodecFourCc))
                return false;

            if (!_bridge.TryConfigureEncoder(in config, out ReadOnlyMemory<byte> codecConfig))
                return false;

            _config = config;
            CodecConfiguration = codecConfig;
            _configured = true;
            return true;
        }
    }

    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels, int rowBytes, PixelFormat format, long pts, bool forceKeyFrame, out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            if (!_configured || !CrossPlatformVideoValidation.IsValidEncodeInput(pixels, rowBytes, _config.Width, _config.Height, format))
                return false;

            bool ok;
            fixed (byte* pPixels = pixels)
            {
                ok = _bridge.TryEncodeFrame((nint)pPixels, pixels.Length, rowBytes, format, pts, forceKeyFrame, out encoded);
            }
            if (ok && !encoded.CodecConfiguration.IsEmpty)
                CodecConfiguration = encoded.CodecConfiguration;
            return ok;
        }
    }

    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            return _configured && _bridge.TryFlushEncoder(out encoded);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _configured = false;
            _bridge.DisposeEncoder();
        }
    }
}

/// <summary>Linux VA-API / Vulkan Video 硬體視訊解碼器配接類別。</summary>
public sealed unsafe class LinuxVaApiVideoDecoder : IVideoTrackDecoder
{
    private readonly ILinuxVaApiVideoBridge _bridge;
    private readonly Lock _gate = new();
    private bool _configured;
    private bool _disposed;

    public LinuxVaApiVideoDecoder(string codecFourCc, ILinuxVaApiVideoBridge bridge)
    {
        CrossPlatformVideoValidation.ValidateFourCc(codecFourCc);
        ArgumentNullException.ThrowIfNull(bridge);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated => _bridge.IsHardwareAccelerated;

    public bool TryConfigure(in VideoTrackConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CrossPlatformVideoValidation.IsValidDecodeConfig(in config, CodecFourCc))
                return false;
            _configured = _bridge.TryConfigureDecoder(in config);
            return _configured;
        }
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            frame = null;
            if (!_configured || packetBytes.IsEmpty)
                return false;
            fixed (byte* pPacket = packetBytes)
            {
                return _bridge.TryDecodeFrame((nint)pPacket, packetBytes.Length, out frame);
            }
        }
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    public void Reset()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_configured) _bridge.ResetDecoder();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _configured = false;
            _bridge.DisposeDecoder();
        }
    }
}

/// <summary>Android <c>AMediaCodec</c> 硬體視訊編碼器配接類別。</summary>
public sealed unsafe class AndroidMediaCodecVideoEncoder : IVideoFrameEncoder
{
    private readonly IAndroidMediaCodecBridge _bridge;
    private readonly Lock _gate = new();
    private VideoEncodeConfig _config;
    private bool _configured;
    private bool _disposed;

    public AndroidMediaCodecVideoEncoder(string codecFourCc, IAndroidMediaCodecBridge bridge)
    {
        CrossPlatformVideoValidation.ValidateFourCc(codecFourCc);
        ArgumentNullException.ThrowIfNull(bridge);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated => _bridge.IsHardwareAccelerated;
    public ReadOnlyMemory<byte> CodecConfiguration { get; private set; }

    public bool TryConfigure(in VideoEncodeConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CrossPlatformVideoValidation.IsValidEncodeConfig(in config, CodecFourCc))
                return false;

            if (!_bridge.TryConfigureEncoder(in config, out ReadOnlyMemory<byte> codecConfig))
                return false;

            _config = config;
            CodecConfiguration = codecConfig;
            _configured = true;
            return true;
        }
    }

    public bool TryEncodeFrame(
        ReadOnlySpan<byte> pixels, int rowBytes, PixelFormat format, long pts, bool forceKeyFrame, out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            if (!_configured || !CrossPlatformVideoValidation.IsValidEncodeInput(pixels, rowBytes, _config.Width, _config.Height, format))
                return false;

            bool ok;
            fixed (byte* pPixels = pixels)
            {
                ok = _bridge.TryEncodeFrame((nint)pPixels, pixels.Length, rowBytes, format, pts, forceKeyFrame, out encoded);
            }
            if (ok && !encoded.CodecConfiguration.IsEmpty)
                CodecConfiguration = encoded.CodecConfiguration;
            return ok;
        }
    }

    public bool TryFlush(out EncodedVideoFrame encoded)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            encoded = default;
            return _configured && _bridge.TryFlushEncoder(out encoded);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _configured = false;
            _bridge.DisposeEncoder();
        }
    }
}

/// <summary>Android <c>AMediaCodec</c> 硬體視訊解碼器配接類別。</summary>
public sealed unsafe class AndroidMediaCodecVideoDecoder : IVideoTrackDecoder
{
    private readonly IAndroidMediaCodecBridge _bridge;
    private readonly Lock _gate = new();
    private bool _configured;
    private bool _disposed;

    public AndroidMediaCodecVideoDecoder(string codecFourCc, IAndroidMediaCodecBridge bridge)
    {
        CrossPlatformVideoValidation.ValidateFourCc(codecFourCc);
        ArgumentNullException.ThrowIfNull(bridge);
        CodecFourCc = codecFourCc;
        _bridge = bridge;
    }

    public string CodecFourCc { get; }
    public bool IsHardwareAccelerated => _bridge.IsHardwareAccelerated;

    public bool TryConfigure(in VideoTrackConfig config)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CrossPlatformVideoValidation.IsValidDecodeConfig(in config, CodecFourCc))
                return false;
            _configured = _bridge.TryConfigureDecoder(in config);
            return _configured;
        }
    }

    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            frame = null;
            if (!_configured || packetBytes.IsEmpty)
                return false;
            fixed (byte* pPacket = packetBytes)
            {
                return _bridge.TryDecodeFrame((nint)pPacket, packetBytes.Length, out frame);
            }
        }
    }

    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true) => VideoAlphaPlaneHelper.TryDecodeAlphaViaPixmapInto(this, packetBytes, target, fullRange);

    public void Reset()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_configured) _bridge.ResetDecoder();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _configured = false;
            _bridge.DisposeDecoder();
        }
    }
}

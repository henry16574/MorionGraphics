using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Morion.Graphics.Codecs.Avc.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Avc;

/// <summary>
/// 實作 <see cref="IVideoTrackDecoder"/> 之純託管 ITU-T H.264（<c>avc1</c>）Constrained-Baseline 視訊軌解碼器。
/// 支援 AVCC（長度前綴）與 Annex-B 封包，並可直接輸出 <see cref="RgbaImage"/>、輔助 Alpha 平面或任意 14 種格式 <see cref="Pixmap"/>。
/// </summary>
public sealed class AvcVideoTrackDecoder : IVideoTrackDecoder
{
    private readonly AvcDecoderCore _core = new();
    private AvcDecoderCore? _alphaCore;
    private byte[]? _scratch;
    private VideoTrackConfig _config;
    private bool _disposed;

    /// <inheritdoc />
    public string CodecFourCc => "avc1";

    /// <inheritdoc />
    public bool SupportsAlphaPlane => true;

    /// <inheritdoc />
    public bool TryConfigure(in VideoTrackConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!string.Equals(config.CodecFourCc, "avc1", StringComparison.OrdinalIgnoreCase))
            return false;
        if (config.Width <= 0 || config.Height <= 0)
            return false;

        _config = config;
        _core.Reset();
        _alphaCore?.Reset();
        if (!config.CodecConfiguration.IsEmpty)
            return _core.ConfigureFromAvcC(config.CodecConfiguration.Span);

        return true;
    }

    /// <inheritdoc />
    public bool TryDecodeFrame(ReadOnlySpan<byte> packetBytes, [NotNullWhen(true)] out RgbaImage? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (packetBytes.IsEmpty || !_core.TryDecodeAccessUnit(packetBytes))
            return false;

        ResolveOutputWindow(_core, out int cropX, out int cropY, out int outW, out int outH, out bool fullRange);
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(outW * outH * 4));
        if (!AvcCommon.ConvertYuv420ToPixels(_core.LastFrame, cropX, cropY, outW, outH, fullRange, rgba, PixelFormat.Rgba8888, outW * 4))
            return false;

        frame = new RgbaImage(outW, outH, rgba, hasNonOpaqueAlpha: false);
        return true;
    }

    /// <inheritdoc />
    public bool TryDecodeFrameInto(ReadOnlySpan<byte> packetBytes, RgbaImage destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        if (packetBytes.IsEmpty || !_core.TryDecodeAccessUnit(packetBytes))
            return false;

        ResolveOutputWindow(_core, out int cropX, out int cropY, out int outW, out int outH, out bool fullRange);
        if (outW != destination.Width || outH != destination.Height)
            return false;

        return AvcCommon.ConvertYuv420ToPixels(
            _core.LastFrame, cropX, cropY, outW, outH, fullRange,
            destination.RgbaPixels, PixelFormat.Rgba8888, outW * 4);
    }

    /// <inheritdoc />
    public bool TryDecodeFramePixmap(
        ReadOnlySpan<byte> packetBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        if (packetBytes.IsEmpty || !_core.TryDecodeAccessUnit(packetBytes))
            return false;

        ResolveOutputWindow(_core, out int cropX, out int cropY, out int outW, out int outH, out _);
        PixelFormat fmt = targetFormat ?? PixelFormat.Rgba8888;
        var dstInfo = new PixmapInfo(outW, outH, fmt, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] buf = GC.AllocateUninitializedArray<byte>(checked(outH * dstInfo.MinimumRowBytes));
        if (!TryConvertCurrentFrameInto(buf, fmt, dstInfo.MinimumRowBytes, out PixmapInfo writtenInfo))
            return false;

        frame = new Pixmap(writtenInfo, buf, writtenInfo.MinimumRowBytes);
        return true;
    }

    /// <inheritdoc />
    public bool TryDecodeFramePixmapInto(
        ReadOnlySpan<byte> packetBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        info = default;
        if (packetBytes.IsEmpty || !_core.TryDecodeAccessUnit(packetBytes))
            return false;

        PixelFormat fmt = targetFormat ?? PixelFormat.Rgba8888;
        return TryConvertCurrentFrameInto(destination, fmt, destinationRowBytes, out info);
    }

    private bool TryConvertCurrentFrameInto(Span<byte> destination, PixelFormat fmt, int destinationRowBytes, out PixmapInfo info)
    {
        ResolveOutputWindow(_core, out int cropX, out int cropY, out int outW, out int outH, out bool fullRange);
        var dstInfo = new PixmapInfo(outW, outH, fmt, AlphaType.Opaque, ColorSpace.Srgb);
        if (!PixelConverter.TryValidateSpan(in dstInfo, destinationRowBytes, destination.Length, isDecode: true, out int dstStride, out _))
        {
            info = default;
            return false;
        }

        if (fmt is PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x or PixelFormat.Rgb888 or PixelFormat.Bgr888 or PixelFormat.Gray8)
        {
            if (AvcCommon.ConvertYuv420ToPixels(_core.LastFrame, cropX, cropY, outW, outH, fullRange, destination, fmt, dstStride))
            {
                info = dstInfo;
                return true;
            }
            info = default;
            return false;
        }

        return ConvertNonNativePixmapInto(cropX, cropY, outW, outH, fullRange, destination, in dstInfo, dstStride, out info);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ConvertNonNativePixmapInto(int cropX, int cropY, int outW, int outH, bool fullRange, Span<byte> destination, in PixmapInfo dstInfo, int dstStride, out PixmapInfo info)
    {
        long rgbaNeedLong = (long)outW * outH * 4L;
        if (rgbaNeedLong <= 0 || rgbaNeedLong > int.MaxValue)
        {
            info = default;
            return false;
        }

        int rgbaNeed = (int)rgbaNeedLong;
        byte[] buf = RentScratch(rgbaNeed, out bool fromPool);
        try
        {
            Span<byte> rgbaSpan = buf.AsSpan(0, rgbaNeed);
            if (!AvcCommon.ConvertYuv420ToPixels(_core.LastFrame, cropX, cropY, outW, outH, fullRange, rgbaSpan, PixelFormat.Rgba8888, outW * 4))
            {
                info = default;
                return false;
            }

            var srcInfo = new PixmapInfo(outW, outH, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);
            PixelConverter.Convert(rgbaSpan, in srcInfo, destination, in dstInfo, outW * 4, dstStride);
            info = dstInfo;
            return true;
        }
        finally
        {
            if (fromPool)
                ArrayPool<byte>.Shared.Return(buf, clearArray: false);
        }
    }

    /// <inheritdoc />
    public bool TryDecodeAlphaPlane(ReadOnlySpan<byte> packetBytes, RgbaImage target, bool fullRange = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (target is null || packetBytes.IsEmpty)
            return false;

        AvcDecoderCore alphaCore = _alphaCore ??= CreateConfiguredAlphaCore();
        if (!alphaCore.TryDecodeAccessUnit(packetBytes))
            return false;

        ResolveOutputWindow(alphaCore, out int cropX, out int cropY, out int outW, out int outH, out _);
        if (outW != target.Width || outH != target.Height || outW <= 0 || outH <= 0)
            return false;

        long pxLong = (long)outW * outH;
        if (pxLong > int.MaxValue / 4 || target.RgbaPixels.Length < pxLong * 4)
            return false;
        int pxCount = (int)pxLong;
        bool effFull = alphaCore.CurrentSps is { VuiPresent: true } sps ? sps.VideoFullRangeFlag : fullRange;
        AvcFrameBuffer f = alphaCore.LastFrame;
        if (outW > f.CodedWidth - cropX || outH > f.CodedHeight - cropY) return false;
        int lStr = f.LumaStride;
        Span<byte> dstRgba = target.RgbaPixels.AsSpan(0, pxCount * 4);
        if (cropX == 0 && outW == lStr) { VideoAlphaPlaneHelper.ScatterAlpha(f.Y.AsSpan(cropY * lStr, pxCount), 1, dstRgba, pxCount, effFull); }
        else { for (int y = 0; y < outH; y++) VideoAlphaPlaneHelper.ScatterAlpha(f.Y.AsSpan(((cropY + y) * lStr) + cropX, outW), 1, dstRgba.Slice(y * outW * 4, outW * 4), outW, effFull); }
        return true;
    }

    private AvcDecoderCore CreateConfiguredAlphaCore()
    {
        var c = new AvcDecoderCore();
        if (!_config.CodecConfiguration.IsEmpty)
            _ = c.ConfigureFromAvcC(_config.CodecConfiguration.Span);
        return c;
    }

    private byte[] RentScratch(int requiredBytes, out bool fromPool)
    {
        if (requiredBytes <= 2 * 1024 * 1024)
        {
            fromPool = false;
            if (_scratch is null || _scratch.Length < requiredBytes)
                _scratch = GC.AllocateUninitializedArray<byte>(requiredBytes);
            return _scratch;
        }

        fromPool = true;
        return ArrayPool<byte>.Shared.Rent(requiredBytes);
    }

    /// <inheritdoc />
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _core.Reset();
        _alphaCore?.Reset();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _core.Reset();
        _alphaCore?.Reset();
        _scratch = null;
    }

    private void ResolveOutputWindow(AvcDecoderCore core, out int cropX, out int cropY, out int outW, out int outH, out bool fullRange)
    {
        AvcSps? sps = core.CurrentSps;
        if (sps is not null)
        {
            cropX = sps.CropLeft * 2;
            cropY = sps.CropTop * 2;
            outW = sps.CroppedWidth;
            outH = sps.CroppedHeight;
            fullRange = sps.VuiPresent ? sps.VideoFullRangeFlag : (_config.HasColorInfo ? _config.FullRange : true);
        }
        else
        {
            cropX = 0;
            cropY = 0;
            outW = Math.Clamp(_config.Width, 1, core.LastFrame.CodedWidth);
            outH = Math.Clamp(_config.Height, 1, core.LastFrame.CodedHeight);
            fullRange = _config.HasColorInfo ? _config.FullRange : true;
        }
    }
}

/// <summary>建立純託管 <see cref="AvcVideoTrackDecoder"/> 之工廠實作。</summary>
public sealed class AvcVideoTrackDecoderFactory : IVideoTrackDecoderFactory
{
    /// <summary>單例工廠實例。</summary>
    public static AvcVideoTrackDecoderFactory Instance { get; } = new();

    private AvcVideoTrackDecoderFactory() { }

    /// <inheritdoc />
    public string CodecFourCc => "avc1";

    /// <inheritdoc />
    public IVideoTrackDecoder CreateDecoder() => new AvcVideoTrackDecoder();
}

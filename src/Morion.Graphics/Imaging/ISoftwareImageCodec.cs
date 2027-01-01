using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Imaging;

/// <summary>
/// 串流式逐幀動畫影像解碼器契約（避免大型動畫一次展開全部 RGBA 影格造成記憶體膨脹）。
/// </summary>
public interface IAnimatedImageDecoder : IDisposable
{
    int Width { get; }
    int Height { get; }

    /// <summary>總影格數；未知串流長度時為 <c>-1</c>。</summary>
    int FrameCount { get; }

    /// <summary>循環播放次數（<c>0</c> 表示無限循環，<c>&gt;= 1</c> 表示有限播放次數）。</summary>
    int LoopCount { get; }

    /// <summary>讀取並解碼下一個影格；已無後續影格或發生無法恢復之錯誤時回傳 <c>false</c>。</summary>
    bool TryReadNextFrame(out ImageFrame frame);

    /// <summary>讀取下一個影格並直接寫入呼叫端 RGBA8888 <paramref name="destinationRgba"/>（零每幀陣列配置）。</summary>
    bool TryReadNextFrameInto(Span<byte> destinationRgba, out int delayMs) =>
        TryReadNextFramePixmapInto(destinationRgba, out _, out delayMs, PixelFormat.Rgba8888, 0);
    /// <summary>讀取下一個影格並直接寫入呼叫端任意 <see cref="PixelFormat"/> 與列跨距之 <paramref name="destination"/>（零每幀配置）。</summary>
    bool TryReadNextFramePixmapInto(
        Span<byte> destination, out PixmapInfo info, out int delayMs,
        PixelFormat? targetFormat = null, int destinationRowBytes = 0) =>
        SoftwareCodecSpanFallback.TryReadNextFramePixmapIntoDefault(this, destination, out info, out delayMs, targetFormat, destinationRowBytes);

    /// <summary>將解碼游標重置回第 0 幀，並清空跨幀解碼狀態。</summary>
    void Reset();
}

/// <summary>多頁影像文件（如 Multi-Page TIFF）之串流式分頁解碼器契約。</summary>
public interface IMultiPageImageDecoder : IDisposable
{
    int PageCount { get; }
    bool TryGetPageInfo(int pageIndex, out ImageHeaderInfo info);
    bool TryDecodePagePixmapInto(
        int pageIndex,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0);
}

/// <summary>
/// 單一影像格式的純託管軟體編解碼外掛契約（透過 <see cref="ImageCodec.RegisterSoftwareCodec"/> 無反射顯式註冊，相容 NativeAOT）。
/// </summary>
public interface ISoftwareImageCodec
{
    ImageFormat Format { get; }

    bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error);

    bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error);

    bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error);

    bool TryEncode(
        RgbaImage image,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error);

    /// <summary>將編碼位元流解碼為高位深／指定格式 <see cref="Pixmap"/>（預設委派至 <see cref="TryDecode"/>）。</summary>
    bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        pixmap = null;
        if (!TryDecode(encodedBytes, out RgbaImage? img, out error))
            return false;
        Pixmap basePm = Pixmap.FromRgbaImage(img);
        pixmap = targetFormat.HasValue && targetFormat.Value != basePm.Info.Format
            ? basePm.ConvertTo(basePm.Info with { Format = targetFormat.Value })
            : basePm;
        return true;
    }

    /// <summary>將編碼位元流直接解碼寫入呼叫端緩衝區 <paramref name="destinationRgba"/>（零輸出像素陣列配置）。</summary>
    bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        if (!TryDecode(encodedBytes, out RgbaImage? img, out error) || img is null)
        {
            error ??= "IMAGE_DECODE_FAILED: Failed to decode image.";
            return false;
        }
        int need = checked(img.Width * img.Height * 4);
        if (destinationRgba.Length < need)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {destinationRgba.Length}.";
            return false;
        }
        img.Pixels.Slice(0, need).CopyTo(destinationRgba);
        width = img.Width;
        height = img.Height;
        hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
        error = null;
        return true;
    }

    /// <summary>將原始 RGBA8 緩衝區編碼為位元流（免建立中繼 <see cref="RgbaImage"/> 像素複本）。</summary>
    bool TryEncodeRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        int byteLen = checked(width * height * 4);
        var img = new RgbaImage(width, height, rgba[..byteLen].ToArray());
        return TryEncode(img, in options, out encoded, out error);
    }

    /// <summary>將影像直接編碼寫入呼叫端緩衝區 <paramref name="destination"/>（零輸出陣列配置）。</summary>
    bool TryEncodeInto(
        RgbaImage image,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        out string? error)
    {
        bytesWritten = 0;
        if (!TryEncode(image, in options, out byte[]? encoded, out error))
            return false;
        if (destination.Length < encoded.Length)
        {
            error = $"ENCODE_BUFFER_TOO_SMALL: Required {encoded.Length} bytes, got {destination.Length}.";
            return false;
        }
        encoded.CopyTo(destination);
        bytesWritten = encoded.Length;
        return true;
    }

    /// <summary>將原始 RGBA8 緩衝區直接編碼寫入呼叫端 <paramref name="destination"/>（零像素複製與零輸出陣列配置）。</summary>
    bool TryEncodeRgbaInto(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        out string? error)
    {
        int byteLen = checked(width * height * 4);
        var img = new RgbaImage(width, height, rgba[..byteLen].ToArray());
        return TryEncodeInto(img, in options, destination, out bytesWritten, out error);
    }

    /// <summary>將高位深 <see cref="Pixmap"/> 編碼為位元流（預設轉為 8-bit RGBA 後委派至 <see cref="TryEncode"/>）。</summary>
    bool TryEncodePixmap(
        Pixmap pixmap,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return TryEncode(pixmap.ToRgbaImage(), in options, out encoded, out error);
    }

    /// <summary>將多幀影像序列編碼為動畫位元流（預設不支援）。</summary>
    bool TryEncodeAnimated(
        IReadOnlyList<ImageFrame> frames,
        int loopCount,
        int quality,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        error = $"ANIMATED_ENCODE_UNSUPPORTED: Software codec for '{Format}' does not support animated encoding.";
        return false;
    }

    /// <summary>開啟多頁影像解碼器（如多頁 TIFF；預設回傳不支援）。</summary>
    bool TryOpenMultiPage(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IMultiPageImageDecoder? decoder,
        out string? error)
    {
        decoder = null;
        error = $"MULTIPAGE_UNSUPPORTED: Software codec for '{Format}' does not support multi-page decoding.";
        return false;
    }

    /// <summary>將位元流直接解碼為任意 <see cref="PixelFormat"/> 與自訂列跨距之呼叫端 <paramref name="destination"/>（零輸出陣列配置）。</summary>
    bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes, Span<byte> destination, PixelFormat? targetFormat,
        int destinationRowBytes, out PixmapInfo info, [NotNullWhen(false)] out string? error)
        => SoftwareCodecSpanFallback.TryDecodePixmapIntoDefault(this, encodedBytes, destination, targetFormat, destinationRowBytes, out info, out error);

    /// <summary>將任意 <see cref="PixelFormat"/> 與自訂列跨距之像素直接編碼寫入呼叫端 <paramref name="destination"/>（零配置中繼轉換）。</summary>
    bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes,
        in CodecOptions options, Span<byte> destination, out int bytesWritten, [NotNullWhen(false)] out string? error)
        => SoftwareCodecSpanFallback.TryEncodePixmapIntoDefault(this, sourcePixels, in sourceInfo, sourceRowBytes, in options, destination, out bytesWritten, out error);
}

/// <summary>將已展開的 <see cref="AnimatedImage"/> 包裝為 <see cref="IAnimatedImageDecoder"/> 供統一串流 API 存取。</summary>
public sealed class BufferedAnimatedImageDecoder : IAnimatedImageDecoder
{
    private readonly AnimatedImage _animated;
    private int _index;
    private bool _disposed;

    public BufferedAnimatedImageDecoder(AnimatedImage animated)
    {
        _animated = animated ?? throw new ArgumentNullException(nameof(animated));
    }

    public int Width => _animated.Width;
    public int Height => _animated.Height;
    public int FrameCount => _animated.Frames.Count;
    public int LoopCount => _animated.LoopCount;

    public bool TryReadNextFrame(out ImageFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)_index >= (uint)_animated.Frames.Count)
        {
            frame = default;
            return false;
        }
        frame = _animated.Frames[_index++];
        return true;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _index = 0;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

/// <summary>Adobe DNG 專屬軟體編解碼外掛擴充契約（保留 Bayer CFA / Deflate / Endianness / Orientation 參數）。</summary>
public interface IDngSoftwareImageCodec : ISoftwareImageCodec
{
    byte[] EncodeDng(
        ReadOnlySpan<byte> rgba, int width, int height,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1);

    bool TryEncodeDngInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1)
    {
        byte[] enc = EncodeDng(rgba, width, height, bayerCfa, useDeflate, bigEndian, orientation);
        if (destination.Length < enc.Length)
        {
            bytesWritten = 0;
            return false;
        }
        enc.CopyTo(destination);
        bytesWritten = enc.Length;
        return true;
    }

    bool TryEncodeDngPixmapInto(
        ReadOnlySpan<byte> sourcePixels, in PixmapInfo sourceInfo, int sourceRowBytes, Span<byte> destination, out int bytesWritten,
        bool bayerCfa = true, bool useDeflate = false, bool bigEndian = false, int orientation = 1)
        => SoftwareCodecSpanFallback.TryEncodeDngPixmapIntoDefault(this, sourcePixels, in sourceInfo, sourceRowBytes, destination, out bytesWritten, bayerCfa, useDeflate, bigEndian, orientation);
}

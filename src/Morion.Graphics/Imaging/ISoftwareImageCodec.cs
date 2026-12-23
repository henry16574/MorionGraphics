using System.Diagnostics.CodeAnalysis;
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

    /// <summary>將解碼游標重置回第 0 幀，並清空跨幀解碼狀態。</summary>
    void Reset();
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
}

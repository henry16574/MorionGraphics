using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Imaging;

public static partial class ImageCodec
{
    /// <summary>從 <see cref="Stream"/> 解碼影像為 <see cref="RgbaImage"/>。</summary>
    public static bool TryDecode(Stream stream, [NotNullWhen(true)] out RgbaImage? image, out string? error)
    {
        ArgumentNullException.ThrowIfNull(stream);
        image = null;
        if (!TryReadAllBytesChecked(stream, out byte[]? data, out error))
            return false;
        return TryDecode(data, out image, out error);
    }

    /// <summary>依 <see cref="CodecOptions"/> 從 <see cref="Stream"/> 解碼影像。</summary>
    public static bool TryDecode(
        Stream stream,
        in CodecOptions options,
        [NotNullWhen(true)] out RgbaImage? image,
        out CodecExecutionInfo executionInfo,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(stream);
        image = null;
        long t0 = Stopwatch.GetTimestamp();
        if (!TryReadAllBytesChecked(stream, out byte[]? data, out error))
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", ImageFormat.Unknown, ElapsedUs(t0));
            return false;
        }
        return TryDecode(data, in options, out image, out executionInfo, out error);
    }

    /// <summary>從 <see cref="Stream"/> 解碼高位深／指定格式 <see cref="Pixmap"/>。</summary>
    public static bool TryDecodePixmap(
        Stream stream,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error,
        PixelFormat? targetFormat = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        pixmap = null;
        if (!TryReadAllBytesChecked(stream, out byte[]? data, out error))
            return false;
        return TryDecodePixmap(data, out pixmap, out error, targetFormat);
    }

    /// <summary>依 <see cref="CodecOptions"/> 從 <see cref="Stream"/> 解碼高位深 <see cref="Pixmap"/>。</summary>
    public static bool TryDecodePixmap(
        Stream stream,
        in CodecOptions options,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out CodecExecutionInfo executionInfo,
        out string? error,
        PixelFormat? targetFormat = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        pixmap = null;
        long t0 = Stopwatch.GetTimestamp();
        if (!TryReadAllBytesChecked(stream, out byte[]? data, out error))
        {
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", ImageFormat.Unknown, ElapsedUs(t0));
            return false;
        }
        return TryDecodePixmap(data, in options, out pixmap, out executionInfo, out error, targetFormat);
    }

    /// <summary>從 <see cref="Stream"/> 解碼動畫影像。</summary>
    public static bool TryDecodeAnimated(Stream stream, [NotNullWhen(true)] out AnimatedImage? animated, out string? error)
    {
        ArgumentNullException.ThrowIfNull(stream);
        animated = null;
        if (!TryReadAllBytesChecked(stream, out byte[]? data, out error))
            return false;
        return TryDecodeAnimated(data, out animated, out error);
    }

    /// <summary>從 <see cref="Stream"/> 建立支援零解碼標頭查詢與真・串流掃描線讀取的 <see cref="ImageCodecReader"/>。</summary>
    public static bool TryOpenReader(
        Stream stream, [NotNullWhen(true)] out ImageCodecReader? reader, bool leaveOpen = false) =>
        ImageCodecReader.TryCreate(stream, out reader, leaveOpen);

    /// <summary>將 <see cref="RgbaImage"/> 編碼並直接寫入 <see cref="Stream"/>。</summary>
    public static void Encode(
        RgbaImage image,
        ImageFormat format,
        Stream destination,
        in CodecOptions options,
        out CodecExecutionInfo executionInfo)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = Encode(image, format, in options, out executionInfo);
        destination.Write(bytes, 0, bytes.Length);
    }

    /// <summary>將高位深 <see cref="Pixmap"/> 編碼並直接寫入 <see cref="Stream"/>。</summary>
    public static void Encode(
        Pixmap pixmap,
        ImageFormat format,
        Stream destination,
        in CodecOptions options,
        out CodecExecutionInfo executionInfo)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        ArgumentNullException.ThrowIfNull(destination);
        if (format == ImageFormat.Png && options.Mode != HardwareCodecMode.HardwareOnly)
        {
            long t0 = Stopwatch.GetTimestamp();
            var pngOpts = new PngEncodeOptions(
                options.PngColorMode,
                options.PngCompressionLevel,
                options.PngAdaptiveFilter,
                pixmap.Info.ColorSpace,
                MaxDegreeOfParallelism: options.PngMaxDegreeOfParallelism);
            PngCodec.Encode(pixmap, destination, in pngOpts);
            executionInfo = new CodecExecutionInfo(false, "Morion.Graphics.Software", format, ElapsedUs(t0));
            return;
        }
        byte[] bytes = Encode(pixmap, format, in options, out executionInfo);
        destination.Write(bytes, 0, bytes.Length);
    }

    private static bool TryReadAllBytesChecked(Stream stream, [NotNullWhen(true)] out byte[]? data, out string? error)
    {
        data = null;
        error = null;
        if (!stream.CanRead)
        {
            error = "STREAM_NOT_READABLE: Input stream must be readable.";
            return false;
        }

        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining <= 0)
            {
                error = "STREAM_EMPTY: Input stream contains no unread bytes.";
                return false;
            }
            if (remaining > Array.MaxLength)
            {
                error = $"STREAM_TOO_LARGE: Stream size ({remaining} bytes) exceeds contiguous buffer limit; use ImageCodecReader or streaming video demuxer.";
                return false;
            }
            byte[] buf = new byte[(int)remaining];
            int offset = 0;
            while (offset < buf.Length)
            {
                int n = stream.Read(buf, offset, buf.Length - offset);
                if (n <= 0) break;
                offset += n;
            }
            if (offset != buf.Length)
            {
                Array.Resize(ref buf, offset);
            }
            data = buf;
            return true;
        }

        using var ms = new MemoryStream();
        byte[] chunk = new byte[65536];
        long total = 0;
        while (true)
        {
            int n = stream.Read(chunk, 0, chunk.Length);
            if (n <= 0) break;
            total += n;
            if (total > Array.MaxLength)
            {
                error = "STREAM_TOO_LARGE: Non-seekable stream exceeds contiguous buffer limit.";
                return false;
            }
            ms.Write(chunk, 0, n);
        }
        if (total == 0)
        {
            error = "STREAM_EMPTY: Input stream contains no bytes.";
            return false;
        }
        data = ms.ToArray();
        return true;
    }
}

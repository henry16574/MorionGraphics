using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

public static partial class ImageCodec
{
    /// <summary>
    /// 將影像解碼至呼叫端提供的可重複使用 RGBA8888 緩衝區（PNG / JPEG / WebP 支援零 LOH 直接寫入）。
    /// 若緩衝區容量不足，回傳 <c>false</c> 並於 <paramref name="error"/> 回報 <c>DECODE_BUFFER_TOO_SMALL</c>。
    /// </summary>
    public static bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        byte[] destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(destinationRgba);
        return TryDecodeIntoArray(encodedBytes, destinationRgba, maxDegreeOfParallelism: 1, out width, out height, out hasNonOpaqueAlpha, out error);
    }

    /// <summary>
    /// 將影像解碼至呼叫端提供的可重複使用 RGBA8888 緩衝區，並可透過 <paramref name="maxDegreeOfParallelism"/> 控制內部平行度（<c>1</c> 可避免外部批次平行時搶佔執行緒）。
    /// </summary>
    public static bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        byte[] destinationRgba,
        int maxDegreeOfParallelism,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(destinationRgba);
        return TryDecodeIntoArray(encodedBytes, destinationRgba, maxDegreeOfParallelism, out width, out height, out hasNonOpaqueAlpha, out error);
    }

    /// <summary>
    /// 將影像解碼至呼叫端提供的可重複使用 <see cref="Memory{T}"/> RGBA8888 緩衝區。
    /// 當底層為偏移量 0 的陣列且格式為 PNG / JPEG / WebP 時直接解碼，零額外 LOH 記憶體配置。
    /// </summary>
    public static bool TryDecodeInto(
        ReadOnlySpan<byte> encodedBytes,
        Memory<byte> destinationRgba,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        if (MemoryMarshal.TryGetArray(destinationRgba, out ArraySegment<byte> seg) &&
            seg.Array is not null && seg.Offset == 0 && seg.Count == seg.Array.Length)
        {
            return TryDecodeIntoArray(encodedBytes, seg.Array, maxDegreeOfParallelism: 1, out width, out height, out hasNonOpaqueAlpha, out error);
        }

        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        if (!TryDecode(encodedBytes, out RgbaImage? img, out error))
        {
            error ??= "IMAGE_DECODE_FAILED: Failed to decode image.";
            return false;
        }

        width = img.Width;
        height = img.Height;
        hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
        int required = width * height * 4;
        if (destinationRgba.Length < required)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {required} bytes, got {destinationRgba.Length}.";
            return false;
        }

        img.Pixels.Slice(0, required).CopyTo(destinationRgba.Span);
        error = null;
        return true;
    }

    private static bool TryDecodeIntoArray(
        ReadOnlySpan<byte> encodedBytes,
        byte[] destinationRgba,
        int maxDegreeOfParallelism,
        out int width,
        out int height,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        width = 0;
        height = 0;
        hasNonOpaqueAlpha = false;
        ImageFormat fmt = DetectFormat(encodedBytes);

        switch (fmt)
        {
            case ImageFormat.Png:
                return PngCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error, maxDegreeOfParallelism);

            case ImageFormat.Jpeg:
                hasNonOpaqueAlpha = false;
                return JpegDecoder.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out error);

            case ImageFormat.WebP:
                return WebPDecoder.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

            case ImageFormat.Bmp:
                return BmpDecoder.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

            case ImageFormat.Gif:
                return GifDecoder.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

            case ImageFormat.Ico:
                return IcoCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

            default:
                if (!TryDecodeFormat(encodedBytes, fmt, out RgbaImage? img, out error) || img is null)
                {
                    error ??= "IMAGE_DECODE_FAILED: Unrecognized raster image format.";
                    return false;
                }
                width = img.Width;
                height = img.Height;
                hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
                int required = width * height * 4;
                if (destinationRgba.Length < required)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {required} bytes, got {destinationRgba.Length}.";
                    return false;
                }
                img.Pixels.Slice(0, required).CopyTo(destinationRgba);
                error = null;
                return true;
        }
    }
}

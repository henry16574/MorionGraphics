using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Imaging;

public static partial class ImageCodec
{
    private static byte[]? s_decodeScratch;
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
    /// 將影像直接解碼至呼叫端提供的 <see cref="Span{T}"/> RGBA8888 緩衝區（次世代外掛與池化緩衝區支援零輸出像素配置直寫）。
    /// </summary>
    public static bool TryDecodeInto(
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
        ImageFormat fmt = DetectFormat(encodedBytes);
        if (fmt == ImageFormat.Pnm)
            return PnmCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);
        if (fmt == ImageFormat.Hdr)
            return RadianceHdrCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);
        if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? swCodec))
            return swCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

        if (fmt is ImageFormat.Png or ImageFormat.Jpeg or ImageFormat.WebP or ImageFormat.Bmp or ImageFormat.Gif or ImageFormat.Ico)
        {
            bool hasHeader = TryReadHeader(encodedBytes, out ImageHeaderInfo hInfo) && hInfo.Width > 0 && hInfo.Height > 0;
            if (hasHeader)
            {
                long exact = (long)hInfo.Width * hInfo.Height * 4L;
                if (exact > int.MaxValue || destinationRgba.Length < exact)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {exact} bytes, got {destinationRgba.Length}.";
                    return false;
                }
            }
            if (destinationRgba.IsEmpty)
            {
                error = "DECODE_BUFFER_TOO_SMALL: Destination buffer is empty.";
                return false;
            }
            int scratchNeed = hasHeader
                ? (int)((long)hInfo.Width * hInfo.Height * 4L)
                : destinationRgba.Length;
            byte[]? tls = scratchNeed <= 4 * 1024 * 1024 ? System.Threading.Interlocked.Exchange(ref s_decodeScratch, null) : null;
            bool fromPool = tls is null || tls.Length < scratchNeed;
            byte[] rented = fromPool ? System.Buffers.ArrayPool<byte>.Shared.Rent(scratchNeed) : tls!;
            if (fromPool && tls is not null && System.Threading.Interlocked.CompareExchange(ref s_decodeScratch, tls, null) is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(tls);
            }
            try
            {
                if (!TryDecodeIntoArray(encodedBytes, rented, maxDegreeOfParallelism: 1, out width, out height, out hasNonOpaqueAlpha, out error))
                    return false;
                int need = checked(width * height * 4);
                if (destinationRgba.Length < need)
                {
                    error = $"DECODE_BUFFER_TOO_SMALL: Required {need} bytes, got {destinationRgba.Length}.";
                    return false;
                }
                rented.AsSpan(0, need).CopyTo(destinationRgba);
                error = null;
                return true;
            }
            finally
            {
                if (rented.Length > 4 * 1024 * 1024 || System.Threading.Interlocked.CompareExchange(ref s_decodeScratch, rented, null) is not null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        if (!TryDecodeFormat(encodedBytes, fmt, out RgbaImage? img, out error) || img is null)
        {
            error ??= "IMAGE_DECODE_FAILED: Unrecognized raster image format.";
            return false;
        }
        width = img.Width;
        height = img.Height;
        hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
        int required = checked(width * height * 4);
        if (destinationRgba.Length < required)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {required} bytes, got {destinationRgba.Length}.";
            return false;
        }
        img.Pixels.Slice(0, required).CopyTo(destinationRgba);
        error = null;
        return true;
    }

    /// <summary>
    /// 將影像解碼至呼叫端提供的可重複使用 <see cref="Memory{T}"/> RGBA8888 緩衝區。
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
        return TryDecodeInto(encodedBytes, destinationRgba.Span, out width, out height, out hasNonOpaqueAlpha, out error);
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

            case ImageFormat.Pnm:
                return PnmCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

            case ImageFormat.Hdr:
                return RadianceHdrCodec.TryDecodeInto(encodedBytes, destinationRgba, out width, out height, out hasNonOpaqueAlpha, out error);

            default:
                if (TryGetSoftwareCodec(fmt, out ISoftwareImageCodec? swCodec))
                    return swCodec.TryDecodeInto(encodedBytes, destinationRgba.AsSpan(), out width, out height, out hasNonOpaqueAlpha, out error);

                if (!TryDecodeFormat(encodedBytes, fmt, out RgbaImage? img, out error) || img is null)
                {
                    error ??= "IMAGE_DECODE_FAILED: Unrecognized raster image format.";
                    return false;
                }
                width = img.Width;
                height = img.Height;
                hasNonOpaqueAlpha = img.HasNonOpaqueAlpha;
                int required = checked(width * height * 4);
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

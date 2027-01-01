using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Codecs.Jp2.Core;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jp2;

/// <summary>
/// 純託管 <see cref="ISoftwareImageCodec"/> 外掛實作：提供 ISO/IEC 15444-1 JPEG 2000（.jp2 / .j2k）
/// 無損 5/3+RCT 與有損 9/7+ICT 編解碼（支援 8-bit 與 16-bit、1/3/4 通道及零輸出配置 <c>*Into</c>）。
/// </summary>
public sealed class Jp2SoftwareImageCodec : ISoftwareImageCodec
{
    internal const int MaxPixelCount = 64_000_000;

    public static Jp2SoftwareImageCodec Instance { get; } = new();

    private Jp2SoftwareImageCodec()
    {
    }

    public ImageFormat Format => ImageFormat.Jpeg2000;

    /// <summary>將 <see cref="Pixmap"/> 直接編碼為原始 <c>.j2k</c> codestream 位元組（無 JP2 外層容器）。</summary>
    public static bool TryEncodeCodestream(
        Pixmap pixmap,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? codestream,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return TryEncodeCore(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, in options, wrapContainer: false, out codestream, out error);
    }

    public bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        if (!TryDecodeCore(encodedBytes, out J2kDecodedImage? dec, out _, out error) || dec is null)
            return false;

        int pxCount = checked(dec.Width * dec.Height);
        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(pxCount * 4));
        WriteRgba8(dec, rgba);
        bool hasAlpha = dec.NumComponents is 2 or 4 && RgbaImage.HasAnyNonOpaqueAlpha(rgba, dec.Width, dec.Height);
        image = new RgbaImage(dec.Width, dec.Height, rgba, hasAlpha);
        error = null;
        return true;
    }

    public bool TryDecodeInto(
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
        if (!TryDecodeCore(encodedBytes, out J2kDecodedImage? dec, out _, out error) || dec is null)
        {
            error ??= "JP2_DECODE_FAILED: Failed to decode JPEG 2000 image.";
            return false;
        }

        int needed = checked(dec.Width * dec.Height * 4);
        if (destinationRgba.Length < needed)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {destinationRgba.Length}.";
            return false;
        }

        WriteRgba8(dec, destinationRgba[..needed]);
        width = dec.Width;
        height = dec.Height;
        hasNonOpaqueAlpha = dec.NumComponents is 2 or 4 && RgbaImage.HasAnyNonOpaqueAlpha(destinationRgba[..needed], width, height);
        error = null;
        return true;
    }

    public bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        pixmap = null;
        if (!TryDecodeCore(encodedBytes, out J2kDecodedImage? dec, out Jp2BoxMetadata meta, out error) || dec is null)
            return false;

        PixelFormat nativeFmt = ResolveNativeFormat(dec, meta);
        AlphaType alpha = dec.NumComponents is 2 or 4 || meta.HasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque;
        var nativeInfo = new PixmapInfo(dec.Width, dec.Height, nativeFmt, alpha, ColorSpace.Srgb);
        Pixmap nativePm = Pixmap.Allocate(nativeInfo);
        WriteNative(dec, nativePm.Span, nativeFmt, nativePm.RowBytes);

        pixmap = targetFormat.HasValue && targetFormat.Value != nativeFmt
            ? nativePm.ConvertTo(nativeInfo with { Format = targetFormat.Value })
            : nativePm;
        error = null;
        return true;
    }

    public bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error)
    {
        info = default;
        if (!TryDecodeCore(encodedBytes, out J2kDecodedImage? dec, out Jp2BoxMetadata meta, out error) || dec is null)
        {
            error ??= "JP2_DECODE_FAILED: Failed to decode JPEG 2000 image.";
            return false;
        }

        PixelFormat nativeFmt = ResolveNativeFormat(dec, meta);
        AlphaType alpha = dec.NumComponents is 2 or 4 || meta.HasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque;
        PixelFormat effFmt = targetFormat ?? nativeFmt;
        info = new PixmapInfo(dec.Width, dec.Height, effFmt, alpha, ColorSpace.Srgb);

        int minRow = checked(info.Width * info.BytesPerPixel);
        int dstStride = destinationRowBytes <= 0 ? minRow : destinationRowBytes;
        if (dstStride < minRow)
        {
            error = $"INVALID_ROW_STRIDE: Row stride {dstStride} < {minRow}.";
            return false;
        }
        long required = ((long)(info.Height - 1) * dstStride) + minRow;
        if (destination.Length < required)
        {
            error = $"DECODE_BUFFER_TOO_SMALL: Required {required} bytes, got {destination.Length}.";
            return false;
        }

        if (effFmt == nativeFmt)
        {
            WriteNative(dec, destination, nativeFmt, dstStride);
            error = null;
            return true;
        }

        var nativeInfo = new PixmapInfo(dec.Width, dec.Height, nativeFmt, alpha, ColorSpace.Srgb);
        Pixmap nativePm = Pixmap.Allocate(nativeInfo);
        WriteNative(dec, nativePm.Span, nativeFmt, nativePm.RowBytes);
        PixelConverter.Convert(nativePm.ReadOnlySpan, in nativeInfo, destination, in info, nativePm.RowBytes, dstStride);
        error = null;
        return true;
    }

    public bool TryDecodeAnimated(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out AnimatedImage? animated,
        out string? error)
    {
        _ = encodedBytes;
        animated = null;
        error = "ANIMATED_DECODE_UNSUPPORTED: JPEG 2000 Part 1 does not represent animated sequences.";
        return false;
    }

    public bool TryOpenAnimation(
        ReadOnlyMemory<byte> encodedBytes,
        [NotNullWhen(true)] out IAnimatedImageDecoder? decoder,
        out string? error)
    {
        _ = encodedBytes;
        decoder = null;
        error = "ANIMATED_DECODE_UNSUPPORTED: JPEG 2000 Part 1 does not represent animated sequences.";
        return false;
    }

    public bool TryEncode(
        RgbaImage image,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(image);
        var info = new PixmapInfo(
            image.Width,
            image.Height,
            PixelFormat.Rgba8888,
            image.HasNonOpaqueAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque,
            ColorSpace.Srgb);
        return TryEncodeCore(image.Pixels, in info, image.Width * 4, in options, wrapContainer: true, out encoded, out error);
    }

    public bool TryEncodeRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4L > rgba.Length)
        {
            encoded = null;
            error = "INVALID_DIMENSIONS_OR_BUFFER";
            return false;
        }
        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height);
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888, hasAlpha ? AlphaType.Unpremultiplied : AlphaType.Opaque, ColorSpace.Srgb);
        return TryEncodeCore(rgba, in info, width * 4, in options, wrapContainer: true, out encoded, out error);
    }

    public bool TryEncodePixmap(
        Pixmap pixmap,
        in CodecOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(pixmap);
        return TryEncodeCore(pixmap.ReadOnlySpan, pixmap.Info, pixmap.RowBytes, in options, wrapContainer: true, out encoded, out error);
    }

    public bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        in CodecOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        if (!TryEncodeCore(sourcePixels, in sourceInfo, sourceRowBytes, in options, wrapContainer: true, out byte[]? encoded, out error) || encoded is null)
        {
            error ??= "JP2_ENCODE_FAILED";
            return false;
        }
        if (destination.Length < encoded.Length)
        {
            error = $"ENCODE_BUFFER_TOO_SMALL: Required {encoded.Length} bytes, got {destination.Length}.";
            return false;
        }
        encoded.CopyTo(destination);
        bytesWritten = encoded.Length;
        error = null;
        return true;
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> data,
        out J2kDecodedImage? dec,
        out Jp2BoxMetadata meta,
        out string? error)
    {
        dec = null;
        if (!Jp2BoxContainer.TryExtractCodestream(data, out ReadOnlySpan<byte> codestream, out meta, out error))
            return false;
        return J2kTier2Codestream.TryDecode(codestream, out dec, out error);
    }

    private static bool TryEncodeCore(
        ReadOnlySpan<byte> src,
        in PixmapInfo info,
        int rowBytes,
        in CodecOptions options,
        bool wrapContainer,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > MaxPixelCount)
        {
            error = "JP2_INVALID_DIMENSIONS: Image dimensions must be positive and within limits.";
            return false;
        }

        int minRow = checked(info.Width * info.BytesPerPixel);
        int stride = rowBytes <= 0 ? minRow : rowBytes;
        if (stride < minRow)
        {
            error = $"INVALID_ROW_STRIDE: Row stride {stride} < {minRow}.";
            return false;
        }
        long required = ((long)(info.Height - 1) * stride) + minRow;
        if (src.Length < required)
        {
            error = $"SOURCE_BUFFER_TOO_SMALL: Required {required} bytes, got {src.Length}.";
            return false;
        }

        int w = info.Width, h = info.Height, pxCount = w * h;
        int numComp, bitDepth;
        int[][] comps = [];
        try
        {
        switch (info.Format)
        {
            case PixelFormat.Gray8:
                numComp = 1; bitDepth = 8;
                comps = [System.Buffers.ArrayPool<int>.Shared.Rent(pxCount)];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        comps[0][(y * w) + x] = src[(y * stride) + x];
                break;

            case PixelFormat.Rgb888:
                numComp = 3; bitDepth = 8;
                comps = [System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount)];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int p = row + (x * 3);
                        int di = (y * w) + x;
                        comps[0][di] = src[p];
                        comps[1][di] = src[p + 1];
                        comps[2][di] = src[p + 2];
                    }
                }
                break;

            case PixelFormat.Rgba8888:
                numComp = 4; bitDepth = 8;
                comps = [System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount)];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int p = row + (x * 4);
                        int di = (y * w) + x;
                        comps[0][di] = src[p];
                        comps[1][di] = src[p + 1];
                        comps[2][di] = src[p + 2];
                        comps[3][di] = src[p + 3];
                    }
                }
                break;

            case PixelFormat.Gray16:
                numComp = 1; bitDepth = 16;
                comps = [System.Buffers.ArrayPool<int>.Shared.Rent(pxCount)];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        comps[0][(y * w) + x] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice((y * stride) + (x * 2), 2));
                break;

            case PixelFormat.Rgb161616:
                numComp = 3; bitDepth = 16;
                comps = [System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount)];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int p = row + (x * 6);
                        int di = (y * w) + x;
                        comps[0][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p, 2));
                        comps[1][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p + 2, 2));
                        comps[2][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p + 4, 2));
                    }
                }
                break;

            case PixelFormat.Rgba16161616:
                numComp = 4; bitDepth = 16;
                comps = [System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount), System.Buffers.ArrayPool<int>.Shared.Rent(pxCount)];
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int p = row + (x * 8);
                        int di = (y * w) + x;
                        comps[0][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p, 2));
                        comps[1][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p + 2, 2));
                        comps[2][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p + 4, 2));
                        comps[3][di] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(p + 6, 2));
                    }
                }
                break;

            default:
                var rgbaInfo = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
                int convLen = checked(pxCount * 4);
                byte[] conv = System.Buffers.ArrayPool<byte>.Shared.Rent(convLen);
                try
                {
                    PixelConverter.Convert(src, in info, conv.AsSpan(0, convLen), in rgbaInfo, stride, w * 4);
                    return TryEncodeCore(conv.AsSpan(0, convLen), in rgbaInfo, w * 4, in options, wrapContainer, out encoded, out error);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(conv);
                }
        }

        bool lossless = options.Quality >= 100;
        byte[] codestream = J2kTier2Codestream.Encode(comps, w, h, bitDepth, lossless, options.Quality);
        encoded = wrapContainer ? Jp2BoxContainer.WrapCodestream(codestream, w, h, numComp, bitDepth) : codestream;
        error = null;
        return true;
        }
        finally
        {
            for (int c = 0; c < comps.Length; c++)
                System.Buffers.ArrayPool<int>.Shared.Return(comps[c]);
        }
    }

    private static PixelFormat ResolveNativeFormat(J2kDecodedImage dec, Jp2BoxMetadata meta)
    {
        bool is16 = dec.BitDepth > 8;
        bool hasAlpha = dec.NumComponents is 2 or 4 || meta.HasAlpha;
        return is16
            ? (dec.NumComponents == 1 ? PixelFormat.Gray16 : (dec.NumComponents == 3 && !hasAlpha ? PixelFormat.Rgb161616 : PixelFormat.Rgba16161616))
            : (dec.NumComponents == 1 ? PixelFormat.Gray8 : (dec.NumComponents == 3 && !hasAlpha ? PixelFormat.Rgb888 : PixelFormat.Rgba8888));
    }

    private static void WriteRgba8(J2kDecodedImage dec, Span<byte> dst)
    {
        int n = dec.Width * dec.Height;
        int shift = dec.BitDepth > 8 ? dec.BitDepth - 8 : 0;
        int[] c0 = dec.Components[0];
        if (dec.NumComponents == 1)
        {
            for (int i = 0; i < n; i++)
            {
                byte g = (byte)Math.Clamp(c0[i] >> shift, 0, 255);
                int o = i * 4;
                dst[o] = g; dst[o + 1] = g; dst[o + 2] = g; dst[o + 3] = 255;
            }
        }
        else if (dec.NumComponents == 2)
        {
            int[] c1 = dec.Components[1];
            for (int i = 0; i < n; i++)
            {
                byte g = (byte)Math.Clamp(c0[i] >> shift, 0, 255);
                int o = i * 4;
                dst[o] = g; dst[o + 1] = g; dst[o + 2] = g; dst[o + 3] = (byte)Math.Clamp(c1[i] >> shift, 0, 255);
            }
        }
        else
        {
            int[] c1 = dec.Components[1];
            int[] c2 = dec.Components[2];
            int[]? c3 = dec.NumComponents >= 4 ? dec.Components[3] : null;
            for (int i = 0; i < n; i++)
            {
                int o = i * 4;
                dst[o] = (byte)Math.Clamp(c0[i] >> shift, 0, 255);
                dst[o + 1] = (byte)Math.Clamp(c1[i] >> shift, 0, 255);
                dst[o + 2] = (byte)Math.Clamp(c2[i] >> shift, 0, 255);
                dst[o + 3] = c3 is not null ? (byte)Math.Clamp(c3[i] >> shift, 0, 255) : (byte)255;
            }
        }
    }

    private static void WriteNative(J2kDecodedImage dec, Span<byte> dst, PixelFormat fmt, int rowBytes)
    {
        int w = dec.Width, h = dec.Height;
        switch (fmt)
        {
            case PixelFormat.Gray8:
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        dst[(y * rowBytes) + x] = (byte)Math.Clamp(dec.Components[0][(y * w) + x], 0, 255);
                break;

            case PixelFormat.Rgb888:
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w) + x, o = (y * rowBytes) + (x * 3);
                        dst[o] = (byte)Math.Clamp(dec.Components[0][i], 0, 255);
                        dst[o + 1] = (byte)Math.Clamp(dec.Components[1][i], 0, 255);
                        dst[o + 2] = (byte)Math.Clamp(dec.Components[2][i], 0, 255);
                    }
                break;

            case PixelFormat.Rgba8888:
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w) + x, o = (y * rowBytes) + (x * 4);
                        dst[o] = (byte)Math.Clamp(dec.Components[0][i], 0, 255);
                        dst[o + 1] = (byte)Math.Clamp((dec.NumComponents >= 3 ? dec.Components[1][i] : dec.Components[0][i]), 0, 255);
                        dst[o + 2] = (byte)Math.Clamp((dec.NumComponents >= 3 ? dec.Components[2][i] : dec.Components[0][i]), 0, 255);
                        dst[o + 3] = (byte)Math.Clamp(dec.NumComponents >= 4 ? dec.Components[3][i] : (dec.NumComponents == 2 ? dec.Components[1][i] : 255), 0, 255);
                    }
                break;

            case PixelFormat.Gray16:
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice((y * rowBytes) + (x * 2), 2), (ushort)Math.Clamp(dec.Components[0][(y * w) + x], 0, 65535));
                break;

            case PixelFormat.Rgb161616:
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w) + x, o = (y * rowBytes) + (x * 6);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o, 2), (ushort)Math.Clamp(dec.Components[0][i], 0, 65535));
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + 2, 2), (ushort)Math.Clamp(dec.Components[1][i], 0, 65535));
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + 4, 2), (ushort)Math.Clamp(dec.Components[2][i], 0, 65535));
                    }
                break;

            case PixelFormat.Rgba16161616:
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (y * w) + x, o = (y * rowBytes) + (x * 8);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o, 2), (ushort)Math.Clamp(dec.Components[0][i], 0, 65535));
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + 2, 2), (ushort)Math.Clamp(dec.NumComponents >= 3 ? dec.Components[1][i] : dec.Components[0][i], 0, 65535));
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + 4, 2), (ushort)Math.Clamp(dec.NumComponents >= 3 ? dec.Components[2][i] : dec.Components[0][i], 0, 65535));
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(o + 6, 2), (ushort)Math.Clamp(dec.NumComponents >= 4 ? dec.Components[3][i] : (dec.NumComponents == 2 ? dec.Components[1][i] : 65535), 0, 65535));
                    }
                break;
        }
    }
}

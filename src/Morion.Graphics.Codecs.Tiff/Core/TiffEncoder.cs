using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Tiff.Core;

/// <summary>TIFF 編碼壓縮方式。</summary>
public enum TiffCompression
{
    None = 1,
    PackBits = 32773,
    Deflate = 8
}

/// <summary>TIFF 編碼預測器模式。</summary>
public enum TiffPredictor
{
    None = 1,
    Horizontal = 2,
    FloatingPoint = 3
}

/// <summary>純託管 TIFF 6.0 單頁與多頁無損編碼器（支援 8U/16U/32F Gray/RGB/BGR/RGBA、None/PackBits/Deflate 與 Predictors 1/2/3）。</summary>
public static class TiffEncoder
{
    private readonly record struct PreparedPage(
        int Width,
        int Height,
        int SamplesPerPixel,
        int BitsPerSample,
        int Photometric,
        int SampleFormat,
        bool HasAlpha,
        ushort ExtraSample,
        TiffCompression Compression,
        TiffPredictor Predictor,
        byte[] StripData);

    /// <summary>將像素緩衝區編碼為單頁 Little-Endian TIFF 6.0 位元組陣列。</summary>
    public static byte[] Encode(
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        int rowBytes = 0,
        TiffCompression compression = TiffCompression.Deflate,
        TiffPredictor predictor = TiffPredictor.Horizontal)
    {
        PreparedPage page = PreparePage(pixels, in info, rowBytes, compression, predictor);
        var writer = new ArrayBufferWriter<byte>(Math.Max(256, page.StripData.Length + 256));
        WritePages(writer, [page]);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>將多張 <see cref="Pixmap"/> 編碼為多頁（IFD 串鏈）Little-Endian TIFF 6.0 位元組陣列。</summary>
    public static byte[] EncodeMultiPage(
        IReadOnlyList<Pixmap> pages,
        TiffCompression compression = TiffCompression.Deflate,
        TiffPredictor predictor = TiffPredictor.Horizontal)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
            throw new ArgumentException("At least one page is required to encode a multi-page TIFF.", nameof(pages));

        var prepared = new PreparedPage[pages.Count];
        long estimated = 16;
        for (int i = 0; i < pages.Count; i++)
        {
            Pixmap pm = pages[i] ?? throw new ArgumentException($"Page {i} is null.", nameof(pages));
            prepared[i] = PreparePage(pm.ReadOnlySpan, pm.Info, pm.RowBytes, compression, predictor);
            estimated += prepared[i].StripData.Length + 256;
        }

        var writer = new ArrayBufferWriter<byte>((int)Math.Min(int.MaxValue, estimated));
        WritePages(writer, prepared);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>將像素緩衝區直接編碼寫入呼叫端 <paramref name="destination"/>（不於緩衝區不足時拋出例外）。</summary>
    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error,
        int rowBytes = 0,
        TiffCompression compression = TiffCompression.Deflate,
        TiffPredictor predictor = TiffPredictor.Horizontal)
    {
        bytesWritten = 0;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > RgbaImage.MaxPixelCount)
        {
            error = "TIFF_INVALID_DIMENSIONS: Image dimensions are invalid or exceed safety limit.";
            return false;
        }
        int minRow = checked(info.Width * info.BytesPerPixel);
        int stride = rowBytes <= 0 ? minRow : rowBytes;
        if (stride < minRow || pixels.Length < ((long)(info.Height - 1) * stride) + minRow)
        {
            error = "TIFF_SOURCE_BUFFER_TOO_SMALL: Source pixel buffer is smaller than required.";
            return false;
        }

        PreparedPage page = PreparePage(pixels, in info, stride, compression, predictor);
        int totalSize = ComputeTotalSize([page]);
        if (destination.Length < totalSize)
        {
            error = $"ENCODE_BUFFER_TOO_SMALL: Required {totalSize} bytes, got {destination.Length}.";
            return false;
        }

        WritePagesToSpan(destination, [page]);
        bytesWritten = totalSize;
        error = null;
        return true;
    }

    private static PreparedPage PreparePage(
        ReadOnlySpan<byte> pixels,
        in PixmapInfo info,
        int rowBytes,
        TiffCompression compression,
        TiffPredictor predictor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(info.Width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(info.Height, 0);
        if ((long)info.Width * info.Height > RgbaImage.MaxPixelCount)
            throw new ArgumentOutOfRangeException(nameof(info), "Image pixel count exceeds RgbaImage.MaxPixelCount.");

        int w = info.Width;
        int h = info.Height;
        int minRow = checked(w * info.BytesPerPixel);
        int srcStride = rowBytes <= 0 ? minRow : rowBytes;
        if (srcStride < minRow || pixels.Length < ((long)(h - 1) * srcStride) + minRow)
            throw new ArgumentException("Source pixel buffer is smaller than required stride * height.", nameof(pixels));

        GetEncodingLayout(info.Format, info.AlphaType, out int spp, out int bps, out int photometric, out int sampleFmt, out bool hasAlpha, out ushort extraSample);

        int rawRowBytes = checked(w * spp * (bps / 8));
        int rawTotal = checked(rawRowBytes * h);
        byte[] raw = ArrayPool<byte>.Shared.Rent(rawTotal);

        try
        {
            Span<byte> rawSpan = raw.AsSpan(0, rawTotal);
            ExtractNormalizedSamples(pixels, in info, srcStride, rawSpan, rawRowBytes);

            TiffPredictor effPredictor = ResolveEffectivePredictor(compression, predictor, sampleFmt);
            if (effPredictor != TiffPredictor.None)
            {
                TiffLzwAndPredictors.ApplyPredictorRows(
                    rawSpan, h, rawRowBytes, w * spp, spp, bps, (int)effPredictor, bigEndian: false);
            }

            byte[] stripData = compression switch
            {
                TiffCompression.None => rawSpan.ToArray(),
                TiffCompression.PackBits => CompressPackBitsArray(rawSpan),
                TiffCompression.Deflate => TiffLzwAndPredictors.CompressDeflate(rawSpan),
                _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported TIFF compression.")
            };

            return new PreparedPage(w, h, spp, bps, photometric, sampleFmt, hasAlpha, extraSample, compression, effPredictor, stripData);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    private static void GetEncodingLayout(
        PixelFormat format,
        AlphaType alphaType,
        out int spp,
        out int bps,
        out int photometric,
        out int sampleFmt,
        out bool hasAlpha,
        out ushort extraSample)
    {
        extraSample = alphaType == AlphaType.Premultiplied ? (ushort)1 : (ushort)2;
        switch (format)
        {
            case PixelFormat.Gray8:
            case PixelFormat.Alpha8:
                spp = 1; bps = 8; photometric = 1; sampleFmt = 1; hasAlpha = false;
                break;
            case PixelFormat.Gray16:
                spp = 1; bps = 16; photometric = 1; sampleFmt = 1; hasAlpha = false;
                break;
            case PixelFormat.GrayF32:
                spp = 1; bps = 32; photometric = 1; sampleFmt = 3; hasAlpha = false;
                break;
            case PixelFormat.Rgb888:
            case PixelFormat.Bgr888:
            case PixelFormat.Rgb888x:
                spp = 3; bps = 8; photometric = 2; sampleFmt = 1; hasAlpha = false;
                break;
            case PixelFormat.Rgb161616:
            case PixelFormat.Bgr161616:
                spp = 3; bps = 16; photometric = 2; sampleFmt = 1; hasAlpha = false;
                break;
            case PixelFormat.RgbF32:
                spp = 3; bps = 32; photometric = 2; sampleFmt = 3; hasAlpha = false;
                break;
            case PixelFormat.Rgba16161616:
            case PixelFormat.Rgba1010102:
                spp = 4; bps = 16; photometric = 2; sampleFmt = 1; hasAlpha = true;
                break;
            case PixelFormat.RgbaF32:
            case PixelFormat.RgbaF16:
                spp = 4; bps = 32; photometric = 2; sampleFmt = 3; hasAlpha = true;
                break;
            default:
                spp = 4; bps = 8; photometric = 2; sampleFmt = 1; hasAlpha = true;
                break;
        }
    }

    private static TiffPredictor ResolveEffectivePredictor(TiffCompression compression, TiffPredictor requested, int sampleFormat)
    {
        if (compression == TiffCompression.None || requested == TiffPredictor.None)
            return TiffPredictor.None;
        if (sampleFormat == 3)
            return TiffPredictor.FloatingPoint;
        return TiffPredictor.Horizontal;
    }

    private static void ExtractNormalizedSamples(
        ReadOnlySpan<byte> src,
        in PixmapInfo info,
        int srcStride,
        Span<byte> dst,
        int dstRowBytes)
    {
        int w = info.Width;
        int h = info.Height;

        switch (info.Format)
        {
            case PixelFormat.Gray8:
            case PixelFormat.Alpha8:
            case PixelFormat.Gray16:
            case PixelFormat.GrayF32:
            case PixelFormat.Rgb888:
            case PixelFormat.Rgb161616:
            case PixelFormat.RgbF32:
            case PixelFormat.Rgba8888:
            case PixelFormat.Rgba16161616:
            case PixelFormat.RgbaF32:
                for (int y = 0; y < h; y++)
                    src.Slice(y * srcStride, dstRowBytes).CopyTo(dst.Slice(y * dstRowBytes, dstRowBytes));
                return;

            case PixelFormat.Bgr888:
            {
                var rgbInfo = info with { Format = PixelFormat.Rgb888 };
                PixelConverter.Convert(src, in info, dst, in rgbInfo, srcStride, dstRowBytes);
                return;
            }

            case PixelFormat.Bgr161616:
                for (int y = 0; y < h; y++)
                {
                    ReadOnlySpan<byte> sRow = src.Slice(y * srcStride, w * 6);
                    Span<byte> dRow = dst.Slice(y * dstRowBytes, w * 6);
                    for (int x = 0; x < w; x++)
                    {
                        int o = x * 6;
                        dRow[o] = sRow[o + 4];
                        dRow[o + 1] = sRow[o + 5];
                        dRow[o + 2] = sRow[o + 2];
                        dRow[o + 3] = sRow[o + 3];
                        dRow[o + 4] = sRow[o];
                        dRow[o + 5] = sRow[o + 1];
                    }
                }
                return;

            case PixelFormat.Bgra8888:
            {
                var rgbaInfo = info with { Format = PixelFormat.Rgba8888 };
                PixelConverter.Convert(src, in info, dst, in rgbaInfo, srcStride, dstRowBytes);
                return;
            }

            case PixelFormat.Rgb888x:
            {
                var rgbInfo = info with { Format = PixelFormat.Rgb888, AlphaType = AlphaType.Opaque };
                PixelConverter.Convert(src, in info, dst, in rgbInfo, srcStride, dstRowBytes);
                return;
            }

            case PixelFormat.Rgba1010102:
            {
                var dstInfo = info with { Format = PixelFormat.Rgba16161616 };
                PixelConverter.Convert(src, in info, dst, in dstInfo, srcStride, dstRowBytes);
                return;
            }

            case PixelFormat.RgbaF16:
            {
                var dstInfo = info with { Format = PixelFormat.RgbaF32 };
                PixelConverter.Convert(src, in info, dst, in dstInfo, srcStride, dstRowBytes);
                return;
            }

            default:
            {
                var dstInfo = info with { Format = PixelFormat.Rgba8888 };
                PixelConverter.Convert(src, in info, dst, in dstInfo, srcStride, dstRowBytes);
                return;
            }
        }
    }

    private static byte[] CompressPackBitsArray(ReadOnlySpan<byte> source)
    {
        var writer = new ArrayBufferWriter<byte>(Math.Max(32, source.Length));
        TiffLzwAndPredictors.CompressPackBits(source, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static int ComputeIfdExtraBytes(in PreparedPage page)
    {
        int extra = 0;
        if (page.SamplesPerPixel > 2)
        {
            extra += page.SamplesPerPixel * 2; // BitsPerSample
            extra += page.SamplesPerPixel * 2; // SampleFormat
        }
        return extra;
    }

    private static int ComputeIfdEntryCount(in PreparedPage page) => page.HasAlpha ? 14 : 13;

    private static int ComputeTotalSize(IReadOnlyList<PreparedPage> pages)
    {
        long total = 8; // classic TIFF header
        for (int i = 0; i < pages.Count; i++)
        {
            PreparedPage p = pages[i];
            int entries = ComputeIfdEntryCount(in p);
            int ifdSize = 2 + (entries * 12) + 4;
            int extraSize = ComputeIfdExtraBytes(in p);
            int stripPad = (p.StripData.Length & 1) != 0 ? 1 : 0;
            total += ifdSize + extraSize + p.StripData.Length + stripPad;
        }
        return checked((int)total);
    }

    private static void WritePages(ArrayBufferWriter<byte> writer, IReadOnlyList<PreparedPage> pages)
    {
        int total = ComputeTotalSize(pages);
        Span<byte> span = writer.GetSpan(total);
        WritePagesToSpan(span, pages);
        writer.Advance(total);
    }

    private static void WritePagesToSpan(Span<byte> buffer, IReadOnlyList<PreparedPage> pages)
    {
        // Classic Little-Endian TIFF 6.0 header
        buffer[0] = (byte)'I';
        buffer[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(4, 4), 8);

        int cursor = 8;
        for (int i = 0; i < pages.Count; i++)
        {
            PreparedPage page = pages[i];
            int entryCount = ComputeIfdEntryCount(in page);
            int ifdSize = 2 + (entryCount * 12) + 4;
            int extraOffset = cursor + ifdSize;
            int extraSize = ComputeIfdExtraBytes(in page);
            int stripOffset = extraOffset + extraSize;
            int stripPad = (page.StripData.Length & 1) != 0 ? 1 : 0;
            int nextIfdOffset = i + 1 < pages.Count ? stripOffset + page.StripData.Length + stripPad : 0;

            int bpsOffset = extraOffset;
            int sfOffset = page.SamplesPerPixel > 2 ? extraOffset + (page.SamplesPerPixel * 2) : 0;

            int pos = cursor;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(pos, 2), (ushort)entryCount);
            pos += 2;

            // Tags MUST be emitted in strictly ascending order!
            WriteLongEntry(buffer, ref pos, TiffTags.ImageWidth, (uint)page.Width);
            WriteLongEntry(buffer, ref pos, TiffTags.ImageLength, (uint)page.Height);

            if (page.SamplesPerPixel > 2)
                WriteArrayRefEntry(buffer, ref pos, TiffTags.BitsPerSample, TiffFieldType.Short, (uint)page.SamplesPerPixel, (uint)bpsOffset);
            else
                WriteShortArrayInlineEntry(buffer, ref pos, TiffTags.BitsPerSample, page.SamplesPerPixel, (ushort)page.BitsPerSample);

            WriteShortEntry(buffer, ref pos, TiffTags.Compression, (ushort)page.Compression);
            WriteShortEntry(buffer, ref pos, TiffTags.PhotometricInterpretation, (ushort)page.Photometric);
            WriteLongEntry(buffer, ref pos, TiffTags.StripOffsets, (uint)stripOffset);
            WriteShortEntry(buffer, ref pos, TiffTags.Orientation, 1);
            WriteShortEntry(buffer, ref pos, TiffTags.SamplesPerPixel, (ushort)page.SamplesPerPixel);
            WriteLongEntry(buffer, ref pos, TiffTags.RowsPerStrip, (uint)page.Height);
            WriteLongEntry(buffer, ref pos, TiffTags.StripByteCounts, (uint)page.StripData.Length);
            WriteShortEntry(buffer, ref pos, TiffTags.PlanarConfiguration, 1);
            WriteShortEntry(buffer, ref pos, TiffTags.Predictor, (ushort)page.Predictor);

            if (page.HasAlpha)
                WriteShortEntry(buffer, ref pos, TiffTags.ExtraSamples, page.ExtraSample);

            if (page.SamplesPerPixel > 2)
                WriteArrayRefEntry(buffer, ref pos, TiffTags.SampleFormat, TiffFieldType.Short, (uint)page.SamplesPerPixel, (uint)sfOffset);
            else
                WriteShortArrayInlineEntry(buffer, ref pos, TiffTags.SampleFormat, page.SamplesPerPixel, (ushort)page.SampleFormat);

            BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(pos, 4), (uint)nextIfdOffset);

            if (page.SamplesPerPixel > 2)
            {
                for (int s = 0; s < page.SamplesPerPixel; s++)
                    BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(bpsOffset + (s * 2), 2), (ushort)page.BitsPerSample);
                for (int s = 0; s < page.SamplesPerPixel; s++)
                    BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(sfOffset + (s * 2), 2), (ushort)page.SampleFormat);
            }

            page.StripData.CopyTo(buffer.Slice(stripOffset, page.StripData.Length));
            if (stripPad != 0)
                buffer[stripOffset + page.StripData.Length] = 0;

            cursor = stripOffset + page.StripData.Length + stripPad;
        }
    }

    private static void WriteShortEntry(Span<byte> buf, ref int pos, ushort tag, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 2, 2), (ushort)TiffFieldType.Short);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(pos + 4, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 8, 2), value);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 10, 2), 0);
        pos += 12;
    }

    private static void WriteShortArrayInlineEntry(Span<byte> buf, ref int pos, ushort tag, int count, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 2, 2), (ushort)TiffFieldType.Short);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(pos + 4, 4), (uint)count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 8, 2), value);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 10, 2), count >= 2 ? value : (ushort)0);
        pos += 12;
    }

    private static void WriteLongEntry(Span<byte> buf, ref int pos, ushort tag, uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 2, 2), (ushort)TiffFieldType.Long);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(pos + 4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(pos + 8, 4), value);
        pos += 12;
    }

    private static void WriteArrayRefEntry(Span<byte> buf, ref int pos, ushort tag, TiffFieldType type, uint count, uint offset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(pos + 2, 2), (ushort)type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(pos + 4, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(pos + 8, 4), offset);
        pos += 12;
    }
}

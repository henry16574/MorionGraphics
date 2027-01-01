using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Exr;

/// <summary>
/// 純託管 OpenEXR 2.0 掃描線編碼器（支援 None / RLE / ZIPS / ZIP、HALF / FLOAT、
/// IncreasingY / DecreasingY、字母序通道平面佈局與零配置 *Into 緩衝區輸出）。
/// </summary>
internal static class ExrScanlineEncoder
{
    private enum ChannelLayout : byte
    {
        GrayY = 0,     // Y
        Rgb = 1,       // B, G, R
        Rgba = 2       // A, B, G, R
    }

    public static bool TryEncode(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        in ExrEncodeOptions options,
        [NotNullWhen(true)] out byte[]? encoded,
        out string? error)
    {
        encoded = null;
        if (!ValidateInputs(sourcePixels, in sourceInfo, sourceRowBytes, in options, out ExrPixelType pixelType, out ChannelLayout layout, out int width, out int height, out int effRowBytes, out error))
            return false;

        int channelCount = layout switch
        {
            ChannelLayout.GrayY => 1,
            ChannelLayout.Rgb => 3,
            _ => 4
        };
        int pxSize = pixelType == ExrPixelType.Half ? 2 : 4;
        int scanlineBytes = checked(width * channelCount * pxSize);
        int linesPerChunk = options.Compression == ExrCompression.Zip ? 16 : 1;
        int chunkCount = (int)(((long)height + linesPerChunk - 1) / linesPerChunk);

        // Exact worst-case size: header (<= 384 B) + offset table (8*N) + chunk headers (8*N) + raw pixels
        long maxSizeLong = 384L + (chunkCount * 16L) + ((long)height * scanlineBytes);
        if (maxSizeLong > int.MaxValue)
            return Fail("EXR_OUTPUT_TOO_LARGE: Encoded OpenEXR buffer exceeds supported size.", out error);

        byte[] scratch = ArrayPool<byte>.Shared.Rent((int)maxSizeLong);
        try
        {
            if (!TryEncodeCore(
                sourcePixels, in sourceInfo, effRowBytes, width, height,
                options.Compression, pixelType, options.LineOrder, layout,
                scratch.AsSpan(0, (int)maxSizeLong), out int bytesWritten, out error))
            {
                return false;
            }

            encoded = scratch.AsSpan(0, bytesWritten).ToArray();
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public static bool TryEncodePixmapInto(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        in ExrEncodeOptions options,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        if (!ValidateInputs(sourcePixels, in sourceInfo, sourceRowBytes, in options, out ExrPixelType pixelType, out ChannelLayout layout, out int width, out int height, out int effRowBytes, out error))
            return false;

        return TryEncodeCore(
            sourcePixels, in sourceInfo, effRowBytes, width, height,
            options.Compression, pixelType, options.LineOrder, layout,
            destination, out bytesWritten, out error);
    }

    private static bool ValidateInputs(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        in ExrEncodeOptions options,
        out ExrPixelType resolvedPixelType,
        out ChannelLayout layout,
        out int width,
        out int height,
        out int effRowBytes,
        [NotNullWhen(false)] out string? error)
    {
        resolvedPixelType = ExrPixelType.Float;
        layout = ChannelLayout.Rgba;
        width = sourceInfo.Width;
        height = sourceInfo.Height;
        effRowBytes = 0;
        error = null;

        if (width <= 0 || height <= 0)
            return Fail("EXR_INVALID_DIMENSIONS: Width and height must be positive.", out error);

        if ((long)width * height > RgbaImage.MaxPixelCount)
            return Fail($"EXR_DIMENSIONS_TOO_LARGE: Image dimensions {width}x{height} exceed limit.", out error);

        if (options.Compression > ExrCompression.Zip)
            return Fail($"EXR_UNSUPPORTED_COMPRESSION: Unsupported compression mode {(int)options.Compression}.", out error);

        if (options.LineOrder is not (ExrLineOrder.IncreasingY or ExrLineOrder.DecreasingY))
            return Fail($"EXR_INVALID_LINE_ORDER: Unsupported encode lineOrder {(int)options.LineOrder}.", out error);

        resolvedPixelType = options.PixelType ?? DefaultPixelTypeFor(sourceInfo.Format);
        if (resolvedPixelType is not (ExrPixelType.Half or ExrPixelType.Float))
            return Fail("EXR_UNSUPPORTED_PIXEL_TYPE: Only ExrPixelType.Half and ExrPixelType.Float are supported for encoding.", out error);

        int minRowBytes = sourceInfo.MinimumRowBytes;
        effRowBytes = sourceRowBytes <= 0 ? minRowBytes : sourceRowBytes;
        if (effRowBytes < minRowBytes)
            return Fail($"ENCODE_INVALID_STRIDE: Source rowBytes {effRowBytes} is smaller than minimum {minRowBytes}.", out error);

        long required = ((long)(height - 1) * effRowBytes) + minRowBytes;
        if (sourcePixels.Length < required)
            return Fail($"ENCODE_BUFFER_TOO_SMALL: Source buffer length {sourcePixels.Length} is smaller than required {required}.", out error);

        layout = sourceInfo.Format switch
        {
            PixelFormat.GrayF32 or PixelFormat.Gray8 or PixelFormat.Gray16 => ChannelLayout.GrayY,
            PixelFormat.RgbF32 or PixelFormat.Rgb888 or PixelFormat.Bgr888 or PixelFormat.Rgb888x or PixelFormat.Rgb565 or PixelFormat.Rgb161616 or PixelFormat.Bgr161616 => ChannelLayout.Rgb,
            _ => ChannelLayout.Rgba
        };

        return true;
    }

    private static bool TryEncodeCore(
        ReadOnlySpan<byte> sourcePixels,
        in PixmapInfo sourceInfo,
        int sourceRowBytes,
        int width,
        int height,
        ExrCompression compression,
        ExrPixelType pixelType,
        ExrLineOrder lineOrder,
        ChannelLayout layout,
        Span<byte> destination,
        out int bytesWritten,
        [NotNullWhen(false)] out string? error)
    {
        bytesWritten = 0;
        error = null;

        int pos = 0;
        if (!TryWriteHeader(destination, ref pos, width, height, compression, pixelType, lineOrder, layout, out error))
            return false;

        int channelCount = layout switch
        {
            ChannelLayout.GrayY => 1,
            ChannelLayout.Rgb => 3,
            _ => 4
        };
        int pxSize = pixelType == ExrPixelType.Half ? 2 : 4;
        long scanlineBytesLong = (long)width * channelCount * pxSize;
        if (scanlineBytesLong <= 0 || scanlineBytesLong > int.MaxValue)
            return Fail("EXR_INVALID_SCANLINE_SIZE: Scanline byte count overflows supported limits.", out error);

        int scanlineBytes = (int)scanlineBytesLong;
        int linesPerChunk = compression == ExrCompression.Zip ? 16 : 1;
        int chunkCount = (int)(((long)height + linesPerChunk - 1) / linesPerChunk);
        long offsetTableBytes = chunkCount * 8L;

        if (offsetTableBytes > destination.Length - pos)
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for OpenEXR offset table.", out error);

        int offsetTableStart = pos;
        pos += (int)offsetTableBytes;

        long maxRawChunkSizeLong = (long)scanlineBytes * Math.Min(linesPerChunk, height);
        if (maxRawChunkSizeLong > int.MaxValue)
            return Fail("EXR_CHUNK_TOO_LARGE: Chunk size overflows supported limits.", out error);

        int maxRawChunkSize = (int)maxRawChunkSizeLong;
        bool sourceIsLinear = IsLinearSourceFormat(sourceInfo.Format) ||
            ReferenceEquals(sourceInfo.EffectiveColorSpace, ColorSpace.LinearSrgb);

        byte[] rawRented = ArrayPool<byte>.Shared.Rent(maxRawChunkSize);
        byte[]? tmpRented = null;
        byte[]? compRented = null;

        try
        {
            if (compression != ExrCompression.None)
            {
                tmpRented = ArrayPool<byte>.Shared.Rent(maxRawChunkSize);
                // Reserve headroom for worst-case zlib framing on incompressible chunks so MemoryStream never overflows.
                int compCap = maxRawChunkSize + (maxRawChunkSize / 16384 * 5) + 64;
                compRented = ArrayPool<byte>.Shared.Rent(compCap);
            }

            for (int tableIdx = 0; tableIdx < chunkCount; tableIdx++)
            {
                int logicalChunk = lineOrder == ExrLineOrder.DecreasingY
                    ? (chunkCount - 1 - tableIdx)
                    : tableIdx;

                int rowStart = logicalChunk * linesPerChunk;
                int linesInChunk = Math.Min(linesPerChunk, height - rowStart);
                int rawChunkSize = linesInChunk * scanlineBytes;
                Span<byte> rawChunk = rawRented.AsSpan(0, rawChunkSize);

                for (int line = 0; line < linesInChunk; line++)
                {
                    int srcY = rowStart + line;
                    ReadOnlySpan<byte> srcRow = sourcePixels.Slice(srcY * sourceRowBytes, sourceInfo.MinimumRowBytes);
                    Span<byte> dstScanline = rawChunk.Slice(line * scanlineBytes, scanlineBytes);
                    EncodeScanline(srcRow, dstScanline, width, sourceInfo.Format, sourceIsLinear, pixelType, layout);
                }

                ReadOnlySpan<byte> chunkPayload;
                if (compression == ExrCompression.None)
                {
                    chunkPayload = rawChunk;
                }
                else
                {
                    Span<byte> tmp = tmpRented!.AsSpan(0, rawChunkSize);
                    Reorder(rawChunk, tmp);
                    ApplyDeltaPredictorEncode(tmp);

                    if (compression == ExrCompression.Rle)
                    {
                        Span<byte> comp = compRented!.AsSpan(0, Math.Max(0, rawChunkSize - 1));
                        int compLen = RleCompress(tmp, comp);
                        chunkPayload = (compLen >= 0 && compLen < rawChunkSize)
                            ? comp[..compLen]
                            : rawChunk;
                    }
                    else // Zips or Zip
                    {
                        int compLen = TryZlibCompress(tmp, compRented!, rawChunkSize - 1);
                        chunkPayload = (compLen >= 0 && compLen < rawChunkSize)
                            ? compRented.AsSpan(0, compLen)
                            : rawChunk;
                    }
                }

                if (8L + chunkPayload.Length > destination.Length - pos)
                    return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for OpenEXR chunk payload.", out error);

                BinaryPrimitives.WriteUInt64LittleEndian(
                    destination.Slice(offsetTableStart + (tableIdx * 8), 8),
                    (ulong)pos);
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(pos, 4), rowStart);
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(pos + 4, 4), chunkPayload.Length);
                pos += 8;
                chunkPayload.CopyTo(destination.Slice(pos, chunkPayload.Length));
                pos += chunkPayload.Length;
            }

            bytesWritten = pos;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawRented);
            if (tmpRented is not null) ArrayPool<byte>.Shared.Return(tmpRented);
            if (compRented is not null) ArrayPool<byte>.Shared.Return(compRented);
        }
    }

    private static bool TryWriteHeader(
        Span<byte> dst,
        ref int pos,
        int width,
        int height,
        ExrCompression compression,
        ExrPixelType pixelType,
        ExrLineOrder lineOrder,
        ChannelLayout layout,
        [NotNullWhen(false)] out string? error)
    {
        if (!TryWriteBytes(dst, ref pos, ExrHeaderParser.Magic) ||
            !TryWriteUInt32LE(dst, ref pos, 2u))
        {
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for OpenEXR header.", out error);
        }

        // channels (alphabetical order: Y, or B/G/R, or A/B/G/R)
        int chListSize = layout switch
        {
            ChannelLayout.GrayY => 19,
            ChannelLayout.Rgb => 55,
            _ => 73
        };
        if (!TryWriteAttrPrefix(dst, ref pos, "channels"u8, "chlist"u8, chListSize))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for channels attribute.", out error);

        bool chOk = layout switch
        {
            ChannelLayout.GrayY => TryWriteChannelEntry(dst, ref pos, (byte)'Y', pixelType),
            ChannelLayout.Rgb =>
                TryWriteChannelEntry(dst, ref pos, (byte)'B', pixelType) &&
                TryWriteChannelEntry(dst, ref pos, (byte)'G', pixelType) &&
                TryWriteChannelEntry(dst, ref pos, (byte)'R', pixelType),
            _ =>
                TryWriteChannelEntry(dst, ref pos, (byte)'A', pixelType) &&
                TryWriteChannelEntry(dst, ref pos, (byte)'B', pixelType) &&
                TryWriteChannelEntry(dst, ref pos, (byte)'G', pixelType) &&
                TryWriteChannelEntry(dst, ref pos, (byte)'R', pixelType)
        };
        if (!chOk || !TryWriteByte(dst, ref pos, 0))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for channel list.", out error);

        // compression
        if (!TryWriteAttrPrefix(dst, ref pos, "compression"u8, "compression"u8, 1) ||
            !TryWriteByte(dst, ref pos, (byte)compression))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for compression attribute.", out error);

        // dataWindow
        if (!TryWriteAttrPrefix(dst, ref pos, "dataWindow"u8, "box2i"u8, 16) ||
            !TryWriteBox2i(dst, ref pos, 0, 0, width - 1, height - 1))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for dataWindow attribute.", out error);

        // displayWindow
        if (!TryWriteAttrPrefix(dst, ref pos, "displayWindow"u8, "box2i"u8, 16) ||
            !TryWriteBox2i(dst, ref pos, 0, 0, width - 1, height - 1))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for displayWindow attribute.", out error);

        // lineOrder
        if (!TryWriteAttrPrefix(dst, ref pos, "lineOrder"u8, "lineOrder"u8, 1) ||
            !TryWriteByte(dst, ref pos, (byte)lineOrder))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for lineOrder attribute.", out error);

        // pixelAspectRatio
        if (!TryWriteAttrPrefix(dst, ref pos, "pixelAspectRatio"u8, "float"u8, 4) ||
            !TryWriteSingleLE(dst, ref pos, 1.0f))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for pixelAspectRatio attribute.", out error);

        // screenWindowCenter
        if (!TryWriteAttrPrefix(dst, ref pos, "screenWindowCenter"u8, "v2f"u8, 8) ||
            !TryWriteSingleLE(dst, ref pos, 0.0f) ||
            !TryWriteSingleLE(dst, ref pos, 0.0f))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for screenWindowCenter attribute.", out error);

        // screenWindowWidth
        if (!TryWriteAttrPrefix(dst, ref pos, "screenWindowWidth"u8, "float"u8, 4) ||
            !TryWriteSingleLE(dst, ref pos, 1.0f))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for screenWindowWidth attribute.", out error);

        // End-of-header null byte
        if (!TryWriteByte(dst, ref pos, 0))
            return Fail("ENCODE_BUFFER_TOO_SMALL: Destination buffer too small for header terminator.", out error);

        error = null;
        return true;
    }

    private static void EncodeScanline(
        ReadOnlySpan<byte> srcRow,
        Span<byte> dstScanline,
        int width,
        PixelFormat sourceFormat,
        bool sourceIsLinear,
        ExrPixelType pixelType,
        ChannelLayout layout)
    {
        int pxSize = pixelType == ExrPixelType.Half ? 2 : 4;
        int planeBytes = width * pxSize;

        switch (layout)
        {
            case ChannelLayout.GrayY:
            {
                for (int x = 0; x < width; x++)
                {
                    float y = ReadGraySample(srcRow, x, sourceFormat, sourceIsLinear);
                    WriteSample(dstScanline, 0, x, y, pixelType);
                }
                break;
            }
            case ChannelLayout.Rgb:
            {
                // Alphabetical order: B, G, R
                int bBase = 0;
                int gBase = planeBytes;
                int rBase = planeBytes * 2;
                for (int x = 0; x < width; x++)
                {
                    ReadRgbaSample(srcRow, x, sourceFormat, sourceIsLinear, out float r, out float g, out float b, out _);
                    WriteSample(dstScanline, bBase, x, b, pixelType);
                    WriteSample(dstScanline, gBase, x, g, pixelType);
                    WriteSample(dstScanline, rBase, x, r, pixelType);
                }
                break;
            }
            default:
            {
                // Alphabetical order: A, B, G, R
                int aBase = 0;
                int bBase = planeBytes;
                int gBase = planeBytes * 2;
                int rBase = planeBytes * 3;
                for (int x = 0; x < width; x++)
                {
                    ReadRgbaSample(srcRow, x, sourceFormat, sourceIsLinear, out float r, out float g, out float b, out float a);
                    WriteSample(dstScanline, aBase, x, a, pixelType);
                    WriteSample(dstScanline, bBase, x, b, pixelType);
                    WriteSample(dstScanline, gBase, x, g, pixelType);
                    WriteSample(dstScanline, rBase, x, r, pixelType);
                }
                break;
            }
        }
    }

    private static float ReadGraySample(ReadOnlySpan<byte> srcRow, int x, PixelFormat format, bool sourceIsLinear)
    {
        switch (format)
        {
            case PixelFormat.GrayF32:
                return BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(x * 4, 4));
            case PixelFormat.Gray8:
            {
                float v = srcRow[x] / 255f;
                return sourceIsLinear ? v : ColorSpace.SrgbToLinear(v);
            }
            case PixelFormat.Gray16:
            {
                float v = BinaryPrimitives.ReadUInt16LittleEndian(srcRow.Slice(x * 2, 2)) / 65535f;
                return sourceIsLinear ? v : ColorSpace.SrgbToLinear(v);
            }
            default:
                ReadRgbaSample(srcRow, x, format, sourceIsLinear, out float r, out float g, out float b, out _);
                return (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
        }
    }

    private static void ReadRgbaSample(
        ReadOnlySpan<byte> srcRow,
        int x,
        PixelFormat format,
        bool sourceIsLinear,
        out float r,
        out float g,
        out float b,
        out float a)
    {
        switch (format)
        {
            case PixelFormat.RgbaF32:
            {
                int off = x * 16;
                r = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off, 4));
                g = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off + 4, 4));
                b = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off + 8, 4));
                a = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off + 12, 4));
                return;
            }
            case PixelFormat.RgbF32:
            {
                int off = x * 12;
                r = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off, 4));
                g = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off + 4, 4));
                b = BinaryPrimitives.ReadSingleLittleEndian(srcRow.Slice(off + 8, 4));
                a = 1f;
                return;
            }
            case PixelFormat.RgbaF16:
            {
                int off = x * 8;
                r = (float)BinaryPrimitives.ReadHalfLittleEndian(srcRow.Slice(off, 2));
                g = (float)BinaryPrimitives.ReadHalfLittleEndian(srcRow.Slice(off + 2, 2));
                b = (float)BinaryPrimitives.ReadHalfLittleEndian(srcRow.Slice(off + 4, 2));
                a = (float)BinaryPrimitives.ReadHalfLittleEndian(srcRow.Slice(off + 6, 2));
                return;
            }
            case PixelFormat.Rgba8888:
            {
                int off = x * 4;
                r = ToLinear(srcRow[off] / 255f, sourceIsLinear);
                g = ToLinear(srcRow[off + 1] / 255f, sourceIsLinear);
                b = ToLinear(srcRow[off + 2] / 255f, sourceIsLinear);
                a = srcRow[off + 3] / 255f;
                return;
            }
            case PixelFormat.Rgb888:
            {
                int off = x * 3;
                r = ToLinear(srcRow[off] / 255f, sourceIsLinear);
                g = ToLinear(srcRow[off + 1] / 255f, sourceIsLinear);
                b = ToLinear(srcRow[off + 2] / 255f, sourceIsLinear);
                a = 1f;
                return;
            }
            case PixelFormat.Bgr888:
            {
                int off = x * 3;
                b = ToLinear(srcRow[off] / 255f, sourceIsLinear);
                g = ToLinear(srcRow[off + 1] / 255f, sourceIsLinear);
                r = ToLinear(srcRow[off + 2] / 255f, sourceIsLinear);
                a = 1f;
                return;
            }
            default:
            {
                int bpp = format switch
                {
                    PixelFormat.Bgra8888 or PixelFormat.Rgb888x or PixelFormat.Rgba1010102 or PixelFormat.GrayF32 => 4,
                    PixelFormat.Rgb565 or PixelFormat.Gray16 => 2,
                    PixelFormat.Rgba16161616 => 8,
                    PixelFormat.Rgb161616 or PixelFormat.Bgr161616 => 6,
                    PixelFormat.Gray8 or PixelFormat.Alpha8 => 1,
                    _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
                };
                ColorF c = PixelConverter.ReadPixel(srcRow.Slice(x * bpp, bpp), format);
                r = ToLinear(c.R, sourceIsLinear);
                g = ToLinear(c.G, sourceIsLinear);
                b = ToLinear(c.B, sourceIsLinear);
                a = c.A;
                return;
            }
        }
    }

    private static void WriteSample(Span<byte> scanline, int planeBase, int x, float value, ExrPixelType pixelType)
    {
        if (pixelType == ExrPixelType.Half)
        {
            BinaryPrimitives.WriteHalfLittleEndian(scanline.Slice(planeBase + (x * 2), 2), (Half)value);
        }
        else
        {
            BinaryPrimitives.WriteSingleLittleEndian(scanline.Slice(planeBase + (x * 4), 4), value);
        }
    }

    /// <summary>OpenEXR 位元組重排（委託 <see cref="ExrScanlineDecoder.Reorder"/>）。</summary>
    private static void Reorder(ReadOnlySpan<byte> src, Span<byte> dst) =>
        ExrScanlineDecoder.Reorder(src, dst);

    /// <summary>OpenEXR Delta 預測編碼（委託 <see cref="ExrScanlineDecoder.ApplyDeltaPredictorEncode"/>）。</summary>
    private static void ApplyDeltaPredictorEncode(Span<byte> data) =>
        ExrScanlineDecoder.ApplyDeltaPredictorEncode(data);

    /// <summary>OpenEXR 帶符號位元組 RLE 壓縮；若無法小於 <paramref name="output"/> 長度則回傳 <c>-1</c>。</summary>
    internal static int RleCompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        const int MinRunLength = 3;
        const int MaxRunLength = 127;

        int inPos = 0;
        int outPos = 0;
        int n = input.Length;

        while (inPos < n)
        {
            int runStart = inPos;
            byte b = input[inPos];
            int runEnd = inPos + 1;
            while (runEnd < n && input[runEnd] == b && (runEnd - runStart) < MaxRunLength)
                runEnd++;

            int runLen = runEnd - runStart;
            if (runLen >= MinRunLength)
            {
                if (2 > output.Length - outPos)
                    return -1;
                output[outPos++] = (byte)(runLen - 1);
                output[outPos++] = b;
                inPos = runEnd;
                continue;
            }

            int litStart = inPos;
            inPos++;
            while (inPos < n && (inPos - litStart) < 128)
            {
                byte cur = input[inPos];
                if (inPos + 2 < n && input[inPos + 1] == cur && input[inPos + 2] == cur)
                    break;
                inPos++;
            }

            int litLen = inPos - litStart;
            if (1 + litLen > output.Length - outPos)
                return -1;
            output[outPos++] = (byte)(sbyte)(-litLen);
            input.Slice(litStart, litLen).CopyTo(output.Slice(outPos, litLen));
            outPos += litLen;
        }

        return outPos;
    }

    private static int TryZlibCompress(ReadOnlySpan<byte> input, byte[] outputBuffer, int maxOutputBytes)
    {
        if (maxOutputBytes <= 0)
            return -1;

        using var ms = new MemoryStream(outputBuffer, 0, outputBuffer.Length, writable: true, publiclyVisible: true);
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(input);
        }

        int written = (int)ms.Position;
        return written <= maxOutputBytes ? written : -1;
    }

    private static ExrPixelType DefaultPixelTypeFor(PixelFormat format) => format switch
    {
        PixelFormat.RgbaF16 => ExrPixelType.Half,
        PixelFormat.RgbaF32 or PixelFormat.RgbF32 or PixelFormat.GrayF32 => ExrPixelType.Float,
        _ => ExrPixelType.Half
    };

    private static bool IsLinearSourceFormat(PixelFormat format) =>
        format is PixelFormat.RgbaF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF16 or PixelFormat.GrayF32;

    private static float ToLinear(float v, bool alreadyLinear) =>
        alreadyLinear ? v : ColorSpace.SrgbToLinear(v);

    private static bool TryWriteAttrPrefix(Span<byte> dst, ref int pos, ReadOnlySpan<byte> name, ReadOnlySpan<byte> type, int valueSize) =>
        TryWriteBytes(dst, ref pos, name) &&
        TryWriteByte(dst, ref pos, 0) &&
        TryWriteBytes(dst, ref pos, type) &&
        TryWriteByte(dst, ref pos, 0) &&
        TryWriteInt32LE(dst, ref pos, valueSize);

    private static bool TryWriteChannelEntry(Span<byte> dst, ref int pos, byte chName, ExrPixelType pixelType) =>
        TryWriteByte(dst, ref pos, chName) &&
        TryWriteByte(dst, ref pos, 0) &&
        TryWriteInt32LE(dst, ref pos, (int)pixelType) &&
        TryWriteByte(dst, ref pos, 0) && // pLinear
        TryWriteByte(dst, ref pos, 0) && // reserved
        TryWriteByte(dst, ref pos, 0) && // reserved
        TryWriteByte(dst, ref pos, 0) && // reserved
        TryWriteInt32LE(dst, ref pos, 1) && // xSampling
        TryWriteInt32LE(dst, ref pos, 1);   // ySampling

    private static bool TryWriteBox2i(Span<byte> dst, ref int pos, int xMin, int yMin, int xMax, int yMax) =>
        TryWriteInt32LE(dst, ref pos, xMin) &&
        TryWriteInt32LE(dst, ref pos, yMin) &&
        TryWriteInt32LE(dst, ref pos, xMax) &&
        TryWriteInt32LE(dst, ref pos, yMax);

    private static bool TryWriteBytes(Span<byte> dst, ref int pos, ReadOnlySpan<byte> src)
    {
        if (src.Length > dst.Length - pos) return false;
        src.CopyTo(dst.Slice(pos, src.Length));
        pos += src.Length;
        return true;
    }

    private static bool TryWriteByte(Span<byte> dst, ref int pos, byte value)
    {
        if (1 > dst.Length - pos) return false;
        dst[pos++] = value;
        return true;
    }

    private static bool TryWriteInt32LE(Span<byte> dst, ref int pos, int value)
    {
        if (4 > dst.Length - pos) return false;
        BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos, 4), value);
        pos += 4;
        return true;
    }

    private static bool TryWriteUInt32LE(Span<byte> dst, ref int pos, uint value)
    {
        if (4 > dst.Length - pos) return false;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos, 4), value);
        pos += 4;
        return true;
    }

    private static bool TryWriteSingleLE(Span<byte> dst, ref int pos, float value)
    {
        if (4 > dst.Length - pos) return false;
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(pos, 4), value);
        pos += 4;
        return true;
    }

    private static bool Fail(string message, [NotNullWhen(false)] out string? error)
    {
        error = message;
        return false;
    }
}

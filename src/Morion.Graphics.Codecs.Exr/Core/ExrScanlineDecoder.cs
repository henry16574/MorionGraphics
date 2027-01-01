using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Exr;

/// <summary>
/// 純託管 OpenEXR 2.0 掃描線解碼器（支援 None / RLE / ZIPS / ZIP、UINT / HALF / FLOAT、
/// 通道字母序平面佈局、負值與 HDR &gt; 1.0f 保留、Reinhard 色調映射與零配置 *Into 直寫）。
/// </summary>
internal static class ExrScanlineDecoder
{
    public static bool TryDecode(
        ReadOnlySpan<byte> encodedBytes,
        [NotNullWhen(true)] out RgbaImage? image,
        out string? error)
    {
        image = null;
        if (!ExrHeaderParser.TryParse(encodedBytes, out ExrHeader header, out error))
            return false;

        int byteCount = checked(header.Width * header.Height * 4);
        byte[] rgba = GC.AllocateUninitializedArray<byte>(byteCount);
        if (!TryDecodeCore(encodedBytes, in header, rgba, PixelFormat.Rgba8888, header.Width * 4, out bool hasNonOpaqueAlpha, out error))
            return false;

        image = new RgbaImage(header.Width, header.Height, rgba, hasNonOpaqueAlpha);
        return true;
    }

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
        if (!ExrHeaderParser.TryParse(encodedBytes, out ExrHeader header, out error))
            return false;

        int rowBytes = checked(header.Width * 4);
        long needed = (long)rowBytes * header.Height;
        if (destinationRgba.Length < needed)
            return Fail($"DECODE_BUFFER_TOO_SMALL: Required {needed} bytes, got {destinationRgba.Length}.", out error);

        if (!TryDecodeCore(encodedBytes, in header, destinationRgba, PixelFormat.Rgba8888, rowBytes, out hasNonOpaqueAlpha, out error))
            return false;

        width = header.Width;
        height = header.Height;
        return true;
    }

    public static bool TryDecodePixmap(
        ReadOnlySpan<byte> encodedBytes,
        PixelFormat? targetFormat,
        [NotNullWhen(true)] out Pixmap? pixmap,
        out string? error)
    {
        pixmap = null;
        if (!ExrHeaderParser.TryParse(encodedBytes, out ExrHeader header, out error))
            return false;

        PixelFormat outFmt = targetFormat ?? header.RecommendedFormat;
        ColorSpace cs = IsLinearFloatFormat(outFmt) ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
        AlphaType alpha = ResolveOutputAlphaType(in header, outFmt);
        var info = new PixmapInfo(header.Width, header.Height, outFmt, alpha, cs);
        byte[] buffer = GC.AllocateUninitializedArray<byte>(checked(header.Height * info.MinimumRowBytes));
        if (!TryDecodeCore(encodedBytes, in header, buffer, outFmt, info.MinimumRowBytes, out _, out error))
            return false;

        pixmap = new Pixmap(info, buffer, info.MinimumRowBytes);
        return true;
    }

    public static bool TryDecodePixmapInto(
        ReadOnlySpan<byte> encodedBytes,
        Span<byte> destination,
        PixelFormat? targetFormat,
        int destinationRowBytes,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error)
    {
        info = default;
        if (!ExrHeaderParser.TryParse(encodedBytes, out ExrHeader header, out error))
            return false;

        PixelFormat outFmt = targetFormat ?? header.RecommendedFormat;
        ColorSpace cs = IsLinearFloatFormat(outFmt) ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
        AlphaType alpha = ResolveOutputAlphaType(in header, outFmt);
        var outInfo = new PixmapInfo(header.Width, header.Height, outFmt, alpha, cs);

        int minRowBytes = outInfo.MinimumRowBytes;
        int rowBytes = destinationRowBytes <= 0 ? minRowBytes : destinationRowBytes;
        if (rowBytes < minRowBytes)
            return Fail($"DECODE_INVALID_STRIDE: RowBytes {rowBytes} is smaller than minimum {minRowBytes}.", out error);

        long required = ((long)(header.Height - 1) * rowBytes) + minRowBytes;
        if (destination.Length < required)
            return Fail($"DECODE_BUFFER_TOO_SMALL: Required {required} bytes, got {destination.Length}.", out error);

        if (!TryDecodeCore(encodedBytes, in header, destination, outFmt, rowBytes, out _, out error))
            return false;

        info = outInfo;
        return true;
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> data,
        in ExrHeader header,
        Span<byte> destination,
        PixelFormat outputFormat,
        int destinationRowBytes,
        out bool hasNonOpaqueAlpha,
        [NotNullWhen(false)] out string? error)
    {
        hasNonOpaqueAlpha = false;
        error = null;

        bool preserveHdr = IsLinearFloatFormat(outputFormat);
        int width = header.Width;
        int height = header.Height;
        int scanlineBytes = header.ScanlineByteCount;
        int linesPerChunk = header.LinesPerChunk;
        int chunkCount = header.ChunkCount;
        int offsetTableStart = header.OffsetTableStart;
        int yMin = header.DataWindow.YMin;

        long maxRawChunkSizeLong = (long)scanlineBytes * Math.Min(linesPerChunk, height);
        if (maxRawChunkSizeLong <= 0 || maxRawChunkSizeLong > int.MaxValue)
            return Fail("EXR_CHUNK_TOO_LARGE: Chunk uncompressed size overflows supported limits.", out error);

        int maxRawChunkSize = (int)maxRawChunkSizeLong;
        bool needsScratch = header.Compression != ExrCompression.None;

        byte[]? tmpRented = null;
        byte[]? outRented = null;
        byte[]? compRented = null;

        try
        {
            if (needsScratch)
            {
                tmpRented = ArrayPool<byte>.Shared.Rent(maxRawChunkSize);
                outRented = ArrayPool<byte>.Shared.Rent(maxRawChunkSize);
            }

            for (int c = 0; c < chunkCount; c++)
            {
                ulong chunkOffsetU64 = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offsetTableStart + (c * 8), 8));
                if (chunkOffsetU64 > (ulong)(data.Length - 8))
                    return Fail("EXR_TRUNCATED_CHUNK: Chunk offset exceeds file bounds.", out error);

                int chunkOffset = (int)chunkOffsetU64;
                int yCoord = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(chunkOffset, 4));
                int dataSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(chunkOffset + 4, 4));
                int payloadStart = chunkOffset + 8;

                if (dataSize < 0 || dataSize > data.Length - payloadStart)
                    return Fail("EXR_TRUNCATED_CHUNK: Chunk data size exceeds remaining file bounds.", out error);

                long rowStartLong = (long)yCoord - yMin;
                if (rowStartLong < 0 || rowStartLong >= height)
                    return Fail($"EXR_INVALID_CHUNK_Y: Chunk y-coordinate {yCoord} is outside dataWindow.", out error);

                int rowStart = (int)rowStartLong;
                int linesInChunk = Math.Min(linesPerChunk, height - rowStart);
                int rawChunkSize = linesInChunk * scanlineBytes;
                ReadOnlySpan<byte> payload = data.Slice(payloadStart, dataSize);
                ReadOnlySpan<byte> rawScanlines;

                if (header.Compression == ExrCompression.None)
                {
                    if (dataSize != rawChunkSize)
                        return Fail($"EXR_INVALID_CHUNK_SIZE: Uncompressed chunk expected {rawChunkSize} bytes, got {dataSize}.", out error);
                    rawScanlines = payload;
                }
                else if (dataSize == rawChunkSize)
                {
                    // Per OpenEXR spec: when compression does not shrink the block, it is stored verbatim.
                    rawScanlines = payload;
                }
                else if (header.Compression == ExrCompression.Rle)
                {
                    Span<byte> tmp = tmpRented!.AsSpan(0, rawChunkSize);
                    Span<byte> decoded = outRented!.AsSpan(0, rawChunkSize);
                    if (!TryRleDecompress(payload, tmp, out error))
                        return false;
                    ApplyDeltaPredictorDecode(tmp);
                    InverseReorder(tmp, decoded);
                    rawScanlines = decoded;
                }
                else // Zips or Zip
                {
                    if (compRented is null || compRented.Length < dataSize)
                    {
                        if (compRented is not null)
                            ArrayPool<byte>.Shared.Return(compRented);
                        compRented = ArrayPool<byte>.Shared.Rent(dataSize);
                    }

                    Span<byte> tmp = tmpRented!.AsSpan(0, rawChunkSize);
                    Span<byte> decoded = outRented!.AsSpan(0, rawChunkSize);
                    payload.CopyTo(compRented.AsSpan(0, dataSize));
                    if (!TryZlibDecompress(compRented, dataSize, tmp, out error))
                        return false;
                    ApplyDeltaPredictorDecode(tmp);
                    InverseReorder(tmp, decoded);
                    rawScanlines = decoded;
                }

                for (int line = 0; line < linesInChunk; line++)
                {
                    int dstY = rowStart + line;
                    ReadOnlySpan<byte> scanline = rawScanlines.Slice(line * scanlineBytes, scanlineBytes);
                    Span<byte> dstRow = destination.Slice(dstY * destinationRowBytes, width * BytesPerPixel(outputFormat));
                    DecodeScanline(scanline, dstRow, width, in header, outputFormat, preserveHdr, ref hasNonOpaqueAlpha);
                }
            }

            return true;
        }
        finally
        {
            if (tmpRented is not null) ArrayPool<byte>.Shared.Return(tmpRented);
            if (outRented is not null) ArrayPool<byte>.Shared.Return(outRented);
            if (compRented is not null) ArrayPool<byte>.Shared.Return(compRented);
        }
    }

    private static void DecodeScanline(
        ReadOnlySpan<byte> scanline,
        Span<byte> dstRow,
        int width,
        in ExrHeader header,
        PixelFormat outputFormat,
        bool preserveHdr,
        ref bool hasNonOpaqueAlpha)
    {
        bool hasColor = header.HasColor;
        bool hasY = header.HasLuminance;
        bool hasA = header.HasAlpha;
        int bpp = BytesPerPixel(outputFormat);

        ExrChannelSlot chR = header.ChannelR;
        ExrChannelSlot chG = header.ChannelG;
        ExrChannelSlot chB = header.ChannelB;
        ExrChannelSlot chA = header.ChannelA;
        ExrChannelSlot chY = header.ChannelY;
        ExrChannelSlot chFirst = header.FirstChannel;

        int rBase = chR.PixelOffsetInRow * width;
        int gBase = chG.PixelOffsetInRow * width;
        int bBase = chB.PixelOffsetInRow * width;
        int aBase = chA.PixelOffsetInRow * width;
        int yBase = chY.PixelOffsetInRow * width;
        int firstBase = chFirst.PixelOffsetInRow * width;

        for (int x = 0; x < width; x++)
        {
            float r, g, b;
            if (hasColor)
            {
                r = chR.IsPresent ? ReadSample(scanline, rBase, x, chR.PixelType) : 0f;
                g = chG.IsPresent ? ReadSample(scanline, gBase, x, chG.PixelType) : 0f;
                b = chB.IsPresent ? ReadSample(scanline, bBase, x, chB.PixelType) : 0f;
            }
            else if (hasY)
            {
                float y = ReadSample(scanline, yBase, x, chY.PixelType);
                r = y;
                g = y;
                b = y;
            }
            else
            {
                float v = ReadSample(scanline, firstBase, x, chFirst.PixelType);
                r = v;
                g = v;
                b = v;
            }

            float a = hasA ? ReadSample(scanline, aBase, x, chA.PixelType) : 1f;
            Span<byte> px = dstRow.Slice(x * bpp, bpp);

            switch (outputFormat)
            {
                case PixelFormat.RgbaF32:
                    BinaryPrimitives.WriteSingleLittleEndian(px, r);
                    BinaryPrimitives.WriteSingleLittleEndian(px.Slice(4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(px.Slice(8, 4), b);
                    BinaryPrimitives.WriteSingleLittleEndian(px.Slice(12, 4), a);
                    if (hasA && a < 1f) hasNonOpaqueAlpha = true;
                    break;

                case PixelFormat.RgbF32:
                    BinaryPrimitives.WriteSingleLittleEndian(px, r);
                    BinaryPrimitives.WriteSingleLittleEndian(px.Slice(4, 4), g);
                    BinaryPrimitives.WriteSingleLittleEndian(px.Slice(8, 4), b);
                    break;

                case PixelFormat.RgbaF16:
                    BinaryPrimitives.WriteHalfLittleEndian(px, (Half)r);
                    BinaryPrimitives.WriteHalfLittleEndian(px.Slice(2, 2), (Half)g);
                    BinaryPrimitives.WriteHalfLittleEndian(px.Slice(4, 2), (Half)b);
                    BinaryPrimitives.WriteHalfLittleEndian(px.Slice(6, 2), (Half)a);
                    if (hasA && a < 1f) hasNonOpaqueAlpha = true;
                    break;

                case PixelFormat.GrayF32:
                    float gray = hasY && !hasColor
                        ? r
                        : ((0.2126f * r) + (0.7152f * g) + (0.0722f * b));
                    BinaryPrimitives.WriteSingleLittleEndian(px, gray);
                    break;

                case PixelFormat.Rgba8888:
                    byte r8 = ToneMapToSrgbByte(r);
                    byte g8 = ToneMapToSrgbByte(g);
                    byte b8 = ToneMapToSrgbByte(b);
                    byte a8 = AlphaToByte(a);
                    px[0] = r8;
                    px[1] = g8;
                    px[2] = b8;
                    px[3] = a8;
                    if (a8 < 255) hasNonOpaqueAlpha = true;
                    break;

                default:
                    if (preserveHdr)
                    {
                        PixelConverter.WritePixel(px, outputFormat, new ColorF(r, g, b, a));
                    }
                    else
                    {
                        float tr = ColorSpace.LinearToSrgb(ToneMapReinhard(r));
                        float tg = ColorSpace.LinearToSrgb(ToneMapReinhard(g));
                        float tb = ColorSpace.LinearToSrgb(ToneMapReinhard(b));
                        float ta = Math.Clamp(a, 0f, 1f);
                        PixelConverter.WritePixel(px, outputFormat, new ColorF(tr, tg, tb, ta));
                        if (hasA && ta < 1f) hasNonOpaqueAlpha = true;
                    }
                    break;
            }
        }
    }

    private static float ReadSample(ReadOnlySpan<byte> scanline, int channelBaseOffset, int x, ExrPixelType pixelType) =>
        pixelType switch
        {
            ExrPixelType.Half => (float)BinaryPrimitives.ReadHalfLittleEndian(scanline.Slice(channelBaseOffset + (x * 2), 2)),
            ExrPixelType.Float => BinaryPrimitives.ReadSingleLittleEndian(scanline.Slice(channelBaseOffset + (x * 4), 4)),
            ExrPixelType.Uint => BinaryPrimitives.ReadUInt32LittleEndian(scanline.Slice(channelBaseOffset + (x * 4), 4)),
            _ => 0f
        };

    /// <summary>OpenEXR 位元組重排（編碼前）：偶數位元組排至前半、奇數位元組排至後半。</summary>
    internal static void Reorder(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length;
        int t1 = 0;
        int t2 = (n + 1) >> 1;
        int s = 0;
        while (s < n)
        {
            dst[t1++] = src[s++];
            if (s < n)
                dst[t2++] = src[s++];
        }
    }

    /// <summary>OpenEXR 位元組反重排（解碼後）：交錯還原前半偶數與後半奇數位元組。</summary>
    internal static void InverseReorder(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length;
        int t1 = 0;
        int t2 = (n + 1) >> 1;
        int s = 0;
        while (s < n)
        {
            dst[s++] = src[t1++];
            if (s < n)
                dst[s++] = src[t2++];
        }
    }

    /// <summary>OpenEXR Delta 預測編碼（原地操作）。</summary>
    internal static void ApplyDeltaPredictorEncode(Span<byte> data)
    {
        if (data.Length <= 1)
            return;

        int prev = data[0];
        for (int i = 1; i < data.Length; i++)
        {
            int cur = data[i];
            data[i] = (byte)(cur - prev + 128);
            prev = cur;
        }
    }

    /// <summary>OpenEXR Delta 預測解碼（原地操作：<c>p[i] = p[i] + p[i - 1] - 128</c>）。</summary>
    internal static void ApplyDeltaPredictorDecode(Span<byte> data)
    {
        for (int i = 1; i < data.Length; i++)
        {
            data[i] = (byte)(data[i - 1] + data[i] - 128);
        }
    }

    /// <summary>OpenEXR 帶符號位元組 RLE 解壓縮。</summary>
    internal static bool TryRleDecompress(
        ReadOnlySpan<byte> input,
        Span<byte> output,
        [NotNullWhen(false)] out string? error)
    {
        int inPos = 0;
        int outPos = 0;

        while (inPos < input.Length)
        {
            int count = (sbyte)input[inPos++];
            if (count < 0)
            {
                int litLen = -count;
                if (litLen > input.Length - inPos)
                    return Fail("EXR_CORRUPT_RLE: RLE literal run exceeds compressed chunk length.", out error);
                if (litLen > output.Length - outPos)
                    return Fail("EXR_CORRUPT_RLE: RLE literal run overflows uncompressed chunk size.", out error);

                input.Slice(inPos, litLen).CopyTo(output.Slice(outPos, litLen));
                inPos += litLen;
                outPos += litLen;
            }
            else
            {
                int runLen = count + 1;
                if (inPos >= input.Length)
                    return Fail("EXR_CORRUPT_RLE: Truncated RLE repeated value byte.", out error);
                if (runLen > output.Length - outPos)
                    return Fail("EXR_CORRUPT_RLE: RLE repeat run overflows uncompressed chunk size.", out error);

                byte val = input[inPos++];
                output.Slice(outPos, runLen).Fill(val);
                outPos += runLen;
            }
        }

        if (outPos != output.Length)
            return Fail($"EXR_CORRUPT_RLE: Decompressed length {outPos} does not match expected {output.Length}.", out error);

        error = null;
        return true;
    }

    private static bool TryZlibDecompress(
        byte[] compressedBuffer,
        int compressedLength,
        Span<byte> output,
        [NotNullWhen(false)] out string? error)
    {
        try
        {
            using var ms = new MemoryStream(compressedBuffer, 0, compressedLength, writable: false);
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
            int totalRead = 0;
            while (totalRead < output.Length)
            {
                int n = zlib.Read(output[totalRead..]);
                if (n <= 0)
                    break;
                totalRead += n;
            }

            if (totalRead != output.Length)
                return Fail($"EXR_CORRUPT_ZLIB: Decompressed {totalRead} bytes, expected {output.Length}.", out error);

            error = null;
            return true;
        }
        catch (InvalidDataException ex)
        {
            return Fail($"EXR_CORRUPT_ZLIB: Invalid zlib stream ({ex.Message}).", out error);
        }
    }

    internal static bool IsLinearFloatFormat(PixelFormat format) =>
        format is PixelFormat.RgbaF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF16 or PixelFormat.GrayF32;

    private static AlphaType ResolveOutputAlphaType(in ExrHeader header, PixelFormat outputFormat)
    {
        if (!header.HasAlpha)
            return AlphaType.Opaque;
        return outputFormat is PixelFormat.RgbF32 or PixelFormat.GrayF32 or PixelFormat.Rgb888 or PixelFormat.Bgr888 or PixelFormat.Rgb888x or PixelFormat.Gray8 or PixelFormat.Rgb565 or PixelFormat.Rgb161616 or PixelFormat.Bgr161616
            ? AlphaType.Opaque
            : AlphaType.Premultiplied;
    }

    private static int BytesPerPixel(PixelFormat format) => format switch
    {
        PixelFormat.Rgba8888 or PixelFormat.Bgra8888 or PixelFormat.Rgb888x or PixelFormat.Rgba1010102 or PixelFormat.GrayF32 => 4,
        PixelFormat.Rgb565 or PixelFormat.Gray16 => 2,
        PixelFormat.RgbaF16 or PixelFormat.Rgba16161616 => 8,
        PixelFormat.RgbaF32 => 16,
        PixelFormat.RgbF32 => 12,
        PixelFormat.Rgb888 or PixelFormat.Bgr888 => 3,
        PixelFormat.Rgb161616 or PixelFormat.Bgr161616 => 6,
        PixelFormat.Gray8 or PixelFormat.Alpha8 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
    };

    private static float ToneMapReinhard(float v) =>
        !float.IsFinite(v) ? (v > 0f ? 1f : 0f) : (v <= 0f ? 0f : v / (1f + v));

    private static byte ToneMapToSrgbByte(float v)
    {
        float srgb = ColorSpace.LinearToSrgb(ToneMapReinhard(v));
        return (byte)Math.Clamp(MathF.Round(srgb * 255f), 0f, 255f);
    }

    private static byte AlphaToByte(float a)
    {
        if (!float.IsFinite(a))
            return a > 0f ? (byte)255 : (byte)0;
        return (byte)Math.Clamp(MathF.Round(Math.Clamp(a, 0f, 1f) * 255f), 0f, 255f);
    }

    private static bool Fail(string message, [NotNullWhen(false)] out string? error)
    {
        error = message;
        return false;
    }
}

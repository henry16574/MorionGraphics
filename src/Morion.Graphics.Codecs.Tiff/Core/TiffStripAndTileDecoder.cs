using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Tiff.Core;

/// <summary>無安全碼之 TIFF Strip/Tile、Chunky/Planar、多色彩空間與多通道位深解碼器。</summary>
internal static partial class TiffStripAndTileDecoder
{
    private const int InlineOffsetCapacity = 64;

    private readonly struct DecodeContext
    {
        public readonly int Width;
        public readonly int Height;
        public readonly int Compression;
        public readonly int Photometric;
        public readonly int SamplesPerPixel;
        public readonly int BitsPerSample;
        public readonly int SampleFormat;
        public readonly int PlanarConfig;
        public readonly int Predictor;
        public readonly uint RowsPerStrip;
        public readonly int TileWidth;
        public readonly int TileLength;
        public readonly bool BigEndian;
        public readonly bool HasAlpha;
        public readonly int AlphaSampleIndex;
        public readonly AlphaType AlphaType;
        public readonly PixelFormat NativeFormat;
        public readonly ColorSpace NativeColorSpace;
        public readonly ushort[]? ColorMap;

        public bool IsTiled => TileWidth > 0 && TileLength > 0;
        public bool IsFloat => SampleFormat == 3 && BitsPerSample == 32;
        public bool IsUInt32 => SampleFormat == 1 && BitsPerSample == 32;

        public DecodeContext(TiffIfd ifd, bool bigEndian)
        {
            Width = ifd.Width;
            Height = ifd.Height;
            Compression = ifd.Compression;
            Photometric = ifd.Photometric;
            SamplesPerPixel = ifd.SamplesPerPixel;
            BitsPerSample = ifd.GetBitsPerSample(0);
            SampleFormat = ifd.GetSampleFormat(0);
            PlanarConfig = ifd.PlanarConfiguration;
            Predictor = ifd.Predictor;
            RowsPerStrip = ifd.RowsPerStrip;
            TileWidth = ifd.IsTiled ? ifd.TileWidth : 0;
            TileLength = ifd.IsTiled ? ifd.TileLength : 0;
            BigEndian = bigEndian;
            HasAlpha = ifd.HasAlphaChannel(out AlphaType, out AlphaSampleIndex);
            ifd.DetermineOutputFormat(out NativeFormat, out _, out _, out bool isFloat);
            NativeColorSpace = isFloat ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
            ColorMap = ifd.ColorMap;
        }

        public DecodeContext(
            int width, int height, int compression, int photometric, int samplesPerPixel,
            int bitsPerSample, int sampleFormat, int planarConfig, int predictor,
            uint rowsPerStrip, int tileWidth, int tileLength, bool bigEndian, ushort extraSample, bool hasExtraSample)
        {
            Width = width;
            Height = height;
            Compression = compression;
            Photometric = photometric;
            SamplesPerPixel = samplesPerPixel;
            BitsPerSample = bitsPerSample;
            SampleFormat = sampleFormat;
            PlanarConfig = planarConfig;
            Predictor = predictor;
            RowsPerStrip = rowsPerStrip == 0 ? (uint)height : rowsPerStrip;
            TileWidth = tileWidth;
            TileLength = tileLength;
            BigEndian = bigEndian;
            ColorMap = null;

            int colorSamples = photometric switch { 2 => 3, 5 => 4, _ => 1 };
            if (samplesPerPixel > colorSamples && (hasExtraSample ||
                (photometric is 0 or 1 or 3 && samplesPerPixel == 2) ||
                (photometric == 2 && samplesPerPixel == 4) ||
                (photometric == 5 && samplesPerPixel == 5)))
            {
                HasAlpha = true;
                AlphaSampleIndex = colorSamples;
                AlphaType = hasExtraSample && extraSample == 1 ? AlphaType.Premultiplied : AlphaType.Unpremultiplied;
            }
            else
            {
                HasAlpha = false;
                AlphaSampleIndex = -1;
                AlphaType = AlphaType.Opaque;
            }

            bool isFloat = sampleFormat == 3 && bitsPerSample == 32;
            bool isUInt32 = sampleFormat == 1 && bitsPerSample == 32;
            bool isGray = photometric is 0 or 1 && !HasAlpha && samplesPerPixel == 1;
            NativeFormat = (isFloat || isUInt32)
                ? (isGray ? PixelFormat.GrayF32 : (HasAlpha ? PixelFormat.RgbaF32 : PixelFormat.RgbF32))
                : (photometric == 3
                    ? (HasAlpha ? PixelFormat.Rgba8888 : PixelFormat.Rgb888)
                    : (bitsPerSample == 16
                        ? (isGray ? PixelFormat.Gray16 : (HasAlpha ? PixelFormat.Rgba16161616 : PixelFormat.Rgb161616))
                        : (isGray ? PixelFormat.Gray8 : (HasAlpha ? PixelFormat.Rgba8888 : PixelFormat.Rgb888))));
            NativeColorSpace = isFloat ? ColorSpace.LinearSrgb : ColorSpace.Srgb;
        }
    }

    /// <summary>零配置快路解碼 IFD0（小型 Strip/Tile 數與非調色盤影像免除 IFD 堆積配置）。</summary>
    public static bool TryDecodeIfd0Into(
        ReadOnlySpan<byte> data,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0)
    {
        info = default;
        if (!TiffIfdParser.TryParseHeader(data, out TiffHeader header, out error))
            return false;

        if (TryDecodeFirstIfdZeroAlloc(data, in header, destination, out info, out bool fellBack, out error, targetFormat, destinationRowBytes))
            return true;

        if (!fellBack)
        {
            error ??= "TIFF_DECODE_FAILED: Invalid TIFF IFD.";
            return false;
        }

        if (!TiffIfdParser.TryParseAllIfds(data, out header, out List<TiffIfd>? ifds, out error))
            return false;

        return TryDecodeIfdInto(data, header.BigEndian, ifds[0], destination, out info, out error, targetFormat, destinationRowBytes);
    }

    private static bool TryDecodeFirstIfdZeroAlloc(
        ReadOnlySpan<byte> data,
        in TiffHeader header,
        Span<byte> destination,
        out PixmapInfo info,
        out bool needsFallback,
        out string? error,
        PixelFormat? targetFormat,
        int destinationRowBytes)
    {
        info = default;
        needsFallback = false;
        error = null;

        bool be = header.BigEndian;
        bool big = header.IsBigTiff;
        int countFieldSize = big ? 8 : 2;
        int entrySize = big ? 20 : 12;
        int nextPtrSize = big ? 8 : 4;
        ulong ifdOff = header.FirstIfdOffset;

        if (ifdOff >= (ulong)data.Length || (ulong)countFieldSize > (ulong)data.Length - ifdOff)
        {
            error = "TIFF_IFD_OUT_OF_BOUNDS: IFD offset exceeds input length.";
            return false;
        }

        int pos = (int)ifdOff;
        ulong entryCount = big ? TiffIfdParser.ReadUInt64(data, pos, be) : TiffIfdParser.ReadUInt16(data, pos, be);
        pos += countFieldSize;
        if (entryCount > TiffIfdParser.MaxEntriesPerIfd)
        {
            error = "TIFF_IFD_TOO_MANY_ENTRIES: IFD entry count exceeds safety limit.";
            return false;
        }
        if ((entryCount * (ulong)entrySize) + (ulong)nextPtrSize > (ulong)(data.Length - pos))
        {
            error = "TIFF_IFD_TRUNCATED: IFD entries exceed input length.";
            return false;
        }

        int width = 0, height = 0, compression = 1, photometric = 1, spp = 1, planar = 1, predictor = 1;
        int bps = 1, sampleFmt = 1, tileW = 0, tileL = 0;
        uint rowsPerStrip = uint.MaxValue;
        ushort extraSample = 0;
        bool hasPhotometric = false, hasExtra = false;

        Span<ulong> stripOffsets = stackalloc ulong[InlineOffsetCapacity];
        Span<ulong> stripCounts = stackalloc ulong[InlineOffsetCapacity];
        Span<ulong> tileOffsets = stackalloc ulong[InlineOffsetCapacity];
        Span<ulong> tileCounts = stackalloc ulong[InlineOffsetCapacity];
        int stripOffLen = 0, stripCntLen = 0, tileOffLen = 0, tileCntLen = 0;

        for (ulong i = 0; i < entryCount; i++, pos += entrySize)
        {
            ushort tag = TiffIfdParser.ReadUInt16(data, pos, be);
            var type = (TiffFieldType)TiffIfdParser.ReadUInt16(data, pos + 2, be);
            ulong count = big ? TiffIfdParser.ReadUInt64(data, pos + 4, be) : TiffIfdParser.ReadUInt32(data, pos + 4, be);
            int valOff = big ? pos + 12 : pos + 8;

            switch (tag)
            {
                case TiffTags.ImageWidth:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong wv, out error) || wv > int.MaxValue) { error ??= "TIFF_VALUE_OVERFLOW"; return false; }
                    width = (int)wv;
                    break;
                case TiffTags.ImageLength:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong hv, out error) || hv > int.MaxValue) { error ??= "TIFF_VALUE_OVERFLOW"; return false; }
                    height = (int)hv;
                    break;
                case TiffTags.BitsPerSample:
                    if (!TryReadFirstUniformUInt16(data, be, big, type, count, valOff, out int bVal, out bool uniformB, out error)) return false;
                    if (!uniformB) { needsFallback = true; return false; }
                    bps = bVal;
                    break;
                case TiffTags.Compression:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong cv, out error)) return false;
                    compression = (int)cv;
                    break;
                case TiffTags.PhotometricInterpretation:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong pmv, out error)) return false;
                    photometric = (int)pmv;
                    hasPhotometric = true;
                    break;
                case TiffTags.SamplesPerPixel:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong spv, out error)) return false;
                    spp = (int)spv;
                    break;
                case TiffTags.RowsPerStrip:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong rpv, out error)) return false;
                    rowsPerStrip = rpv > uint.MaxValue ? uint.MaxValue : (uint)rpv;
                    break;
                case TiffTags.PlanarConfiguration:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong pcv, out error)) return false;
                    planar = (int)pcv;
                    break;
                case TiffTags.Predictor:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong prv, out error)) return false;
                    predictor = (int)prv;
                    break;
                case TiffTags.ColorMap:
                    needsFallback = true;
                    return false;
                case TiffTags.TileWidth:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong twv, out error) || twv > int.MaxValue) { error ??= "TIFF_VALUE_OVERFLOW"; return false; }
                    tileW = (int)twv;
                    break;
                case TiffTags.TileLength:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong tlv, out error) || tlv > int.MaxValue) { error ??= "TIFF_VALUE_OVERFLOW"; return false; }
                    tileL = (int)tlv;
                    break;
                case TiffTags.StripOffsets:
                    if (count > InlineOffsetCapacity) { needsFallback = true; return false; }
                    if (!TryReadUInt64Span(data, be, big, type, count, valOff, stripOffsets, out stripOffLen, out error)) return false;
                    break;
                case TiffTags.StripByteCounts:
                    if (count > InlineOffsetCapacity) { needsFallback = true; return false; }
                    if (!TryReadUInt64Span(data, be, big, type, count, valOff, stripCounts, out stripCntLen, out error)) return false;
                    break;
                case TiffTags.TileOffsets:
                    if (count > InlineOffsetCapacity) { needsFallback = true; return false; }
                    if (!TryReadUInt64Span(data, be, big, type, count, valOff, tileOffsets, out tileOffLen, out error)) return false;
                    break;
                case TiffTags.TileByteCounts:
                    if (count > InlineOffsetCapacity) { needsFallback = true; return false; }
                    if (!TryReadUInt64Span(data, be, big, type, count, valOff, tileCounts, out tileCntLen, out error)) return false;
                    break;
                case TiffTags.ExtraSamples:
                    if (!TiffIfdParser.TryReadSingleUInt64(data, be, big, type, count, valOff, out ulong esv, out error)) return false;
                    extraSample = (ushort)esv;
                    hasExtra = true;
                    break;
                case TiffTags.SampleFormat:
                    if (!TryReadFirstUniformUInt16(data, be, big, type, count, valOff, out int sfVal, out bool uniformSf, out error)) return false;
                    if (!uniformSf) { needsFallback = true; return false; }
                    sampleFmt = sfVal;
                    break;
            }
        }

        // 檢查 IFD 鏈循環（若有多頁或指向自身）
        ulong nextIfd = big ? TiffIfdParser.ReadUInt64(data, pos, be) : TiffIfdParser.ReadUInt32(data, pos, be);
        if (nextIfd != 0 && !ValidateNextIfdChainNoCycle(data, in header, ifdOff, nextIfd, out error))
            return false;

        if (width <= 0 || height <= 0 || (long)width * height > RgbaImage.MaxPixelCount)
        {
            error = "TIFF_INVALID_DIMENSIONS: Image dimensions are invalid or exceed safety limit.";
            return false;
        }
        if (spp <= 0 || spp > 16 || planar is not (1 or 2) || predictor is not (1 or 2 or 3))
        {
            error = "TIFF_UNSUPPORTED_HEADER: Unsupported SamplesPerPixel, PlanarConfiguration, or Predictor.";
            return false;
        }
        if (!hasPhotometric)
            photometric = spp >= 3 ? 2 : 1;
        if (photometric == 3)
        {
            needsFallback = true;
            return false;
        }

        var ctx = new DecodeContext(width, height, compression, photometric, spp, bps, sampleFmt, planar, predictor, rowsPerStrip, tileW > 0 && tileL > 0 && tileOffLen > 0 ? tileW : 0, tileW > 0 && tileL > 0 && tileOffLen > 0 ? tileL : 0, be, extraSample, hasExtra);
        ReadOnlySpan<ulong> offsets = ctx.IsTiled ? tileOffsets[..tileOffLen] : stripOffsets[..stripOffLen];
        ReadOnlySpan<ulong> counts = ctx.IsTiled ? tileCounts[..tileCntLen] : stripCounts[..stripCntLen];
        return TryDecodeCore(data, in ctx, offsets, counts, destination, out info, out error, targetFormat, destinationRowBytes);
    }

    private static bool ValidateNextIfdChainNoCycle(
        ReadOnlySpan<byte> data,
        in TiffHeader header,
        ulong firstIfd,
        ulong nextIfd,
        [NotNullWhen(false)] out string? error)
    {
        Span<ulong> visited = stackalloc ulong[64];
        visited[0] = firstIfd;
        int vCount = 1;
        bool be = header.BigEndian;
        bool big = header.IsBigTiff;
        int countSize = big ? 8 : 2;
        int entrySize = big ? 20 : 12;
        int ptrSize = big ? 8 : 4;

        ulong cur = nextIfd;
        while (cur != 0)
        {
            if (cur >= (ulong)data.Length || (ulong)countSize > (ulong)data.Length - cur)
            {
                error = "TIFF_NEXT_IFD_OUT_OF_BOUNDS: Next IFD offset exceeds input length.";
                return false;
            }
            for (int i = 0; i < vCount; i++)
            {
                if (visited[i] == cur)
                {
                    error = "TIFF_IFD_CYCLE: Circular IFD offset chain detected.";
                    return false;
                }
            }
            if (vCount < visited.Length)
                visited[vCount++] = cur;
            else
                break;

            int p = (int)cur;
            ulong cnt = big ? TiffIfdParser.ReadUInt64(data, p, be) : TiffIfdParser.ReadUInt16(data, p, be);
            p += countSize;
            if (cnt > TiffIfdParser.MaxEntriesPerIfd)
            {
                error = "TIFF_IFD_TOO_MANY_ENTRIES: Chained IFD entry count exceeds safety limit.";
                return false;
            }
            ulong skip = cnt * (ulong)entrySize;
            if (skip + (ulong)ptrSize > (ulong)(data.Length - p))
            {
                error = "TIFF_IFD_TRUNCATED: Chained IFD exceeds input length.";
                return false;
            }
            cur = big ? TiffIfdParser.ReadUInt64(data, p + (int)skip, be) : TiffIfdParser.ReadUInt32(data, p + (int)skip, be);
        }

        error = null;
        return true;
    }

    private static bool TryReadFirstUniformUInt16(
        ReadOnlySpan<byte> data, bool be, bool big, TiffFieldType type, ulong count, int valOff,
        out int firstValue, out bool uniform, [NotNullWhen(false)] out string? error)
    {
        firstValue = 0;
        uniform = true;
        if (!TiffIfdParser.TryResolveValueOffset(data, be, big, type, count, valOff, out int off, out int elemSize, out error))
            return false;

        firstValue = (int)TiffIfdParser.ReadElementAsUInt64(data, off, elemSize, be);
        for (ulong i = 1; i < count; i++)
        {
            if ((int)TiffIfdParser.ReadElementAsUInt64(data, off + (int)(i * (ulong)elemSize), elemSize, be) != firstValue)
            {
                uniform = false;
                break;
            }
        }
        return true;
    }

    private static bool TryReadUInt64Span(
        ReadOnlySpan<byte> data, bool be, bool big, TiffFieldType type, ulong count, int valOff,
        Span<ulong> destination, out int length, [NotNullWhen(false)] out string? error)
    {
        length = 0;
        if (!TiffIfdParser.TryResolveValueOffset(data, be, big, type, count, valOff, out int off, out int elemSize, out error))
            return false;
        int n = (int)count;
        for (int i = 0; i < n; i++)
            destination[i] = TiffIfdParser.ReadElementAsUInt64(data, off + (i * elemSize), elemSize, be);
        length = n;
        return true;
    }

    public static bool TryDecodeIfdInto(
        ReadOnlySpan<byte> data,
        bool bigEndian,
        TiffIfd ifd,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat = null,
        int destinationRowBytes = 0)
    {
        var ctx = new DecodeContext(ifd, bigEndian);
        ReadOnlySpan<ulong> offsets = ctx.IsTiled ? ifd.TileOffsets : ifd.StripOffsets;
        ReadOnlySpan<ulong> counts = ctx.IsTiled ? ifd.TileByteCounts : ifd.StripByteCounts;
        return TryDecodeCore(data, in ctx, offsets, counts, destination, out info, out error, targetFormat, destinationRowBytes);
    }

    private static bool TryDecodeCore(
        ReadOnlySpan<byte> data,
        in DecodeContext ctx,
        ReadOnlySpan<ulong> offsets,
        ReadOnlySpan<ulong> byteCounts,
        Span<byte> destination,
        out PixmapInfo info,
        [NotNullWhen(false)] out string? error,
        PixelFormat? targetFormat,
        int destinationRowBytes)
    {
        info = default;
        if (!ValidateFormat(in ctx, out error))
            return false;
        if (offsets.IsEmpty)
        {
            error = "TIFF_MISSING_DATA_OFFSETS: Neither StripOffsets nor TileOffsets were provided.";
            return false;
        }

        PixelFormat effFormat = targetFormat ?? ctx.NativeFormat;
        var dstInfo = new PixmapInfo(ctx.Width, ctx.Height, effFormat, ctx.AlphaType, ctx.NativeColorSpace);
        if (!PixelConverter.TryValidateSpan(in dstInfo, destinationRowBytes, destination.Length, isDecode: true, out int dstStride, out error))
            return false;

        if (ctx.IsTiled)
        {
            if (!TryDecodeTiled(data, in ctx, offsets, byteCounts, destination, in dstInfo, dstStride, out error))
                return false;
        }
        else
        {
            if (!TryDecodeStriped(data, in ctx, offsets, byteCounts, destination, in dstInfo, dstStride, out error))
                return false;
        }

        info = dstInfo;
        error = null;
        return true;
    }

    private static bool ValidateFormat(in DecodeContext ctx, [NotNullWhen(false)] out string? error)
    {
        if (ctx.BitsPerSample is not (1 or 8 or 16 or 32) && !(ctx.Photometric == 3 && ctx.BitsPerSample is 2 or 4))
        {
            error = $"TIFF_UNSUPPORTED_BPS: BitsPerSample={ctx.BitsPerSample} is not supported.";
            return false;
        }
        if (ctx.SampleFormat is not (1 or 3))
        {
            error = $"TIFF_UNSUPPORTED_SAMPLE_FORMAT: SampleFormat={ctx.SampleFormat} is not supported.";
            return false;
        }
        if (ctx.SampleFormat == 3 && ctx.BitsPerSample != 32)
        {
            error = $"TIFF_UNSUPPORTED_FLOAT_BPS: Floating-point BitsPerSample={ctx.BitsPerSample} is not supported.";
            return false;
        }
        if (ctx.Photometric is not (0 or 1 or 2 or 3 or 5))
        {
            error = $"TIFF_UNSUPPORTED_PHOTOMETRIC: PhotometricInterpretation={ctx.Photometric} is not supported.";
            return false;
        }
        if (ctx.Photometric == 3)
        {
            if (ctx.BitsPerSample > 8)
            {
                error = "TIFF_INVALID_PALETTE_BPS: Palette images must use <= 8 bits per sample.";
                return false;
            }
            int expectedEntries = 3 * (1 << ctx.BitsPerSample);
            if (ctx.ColorMap is null || ctx.ColorMap.Length < expectedEntries)
            {
                error = $"TIFF_MISSING_COLORMAP: Expected {expectedEntries} ColorMap entries.";
                return false;
            }
        }
        if (ctx.Predictor == TiffLzwAndPredictors.PredictorFloatingPoint && ctx.BitsPerSample < 8)
        {
            error = "TIFF_INVALID_PREDICTOR: Floating-point predictor requires >= 8 bits per sample.";
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryDecodeStriped(
        ReadOnlySpan<byte> data,
        in DecodeContext ctx,
        ReadOnlySpan<ulong> offsets,
        ReadOnlySpan<ulong> byteCounts,
        Span<byte> destination,
        in PixmapInfo dstInfo,
        int dstStride,
        [NotNullWhen(false)] out string? error)
    {
        int rps = (int)Math.Min((uint)ctx.Height, Math.Max(1u, ctx.RowsPerStrip));
        int stripsPerPlane = (ctx.Height + rps - 1) / rps;
        int planes = ctx.PlanarConfig == 2 ? ctx.SamplesPerPixel : 1;
        int expectedChunks = checked(stripsPerPlane * planes);

        if (offsets.Length < expectedChunks)
        {
            error = $"TIFF_STRIP_COUNT_MISMATCH: Expected {expectedChunks} strips, found {offsets.Length}.";
            return false;
        }

        int nativeBpp = dstInfo.Format == ctx.NativeFormat ? dstInfo.BytesPerPixel : new PixmapInfo(1, 1, ctx.NativeFormat).BytesPerPixel;
        bool directWrite = dstInfo.Format == ctx.NativeFormat;
        int nativeRowBytes = checked(ctx.Width * nativeBpp);
        int maxRawStripBytes = ComputeRawChunkBytes(ctx.Width, rps, ctx.PlanarConfig == 2 ? 1 : ctx.SamplesPerPixel, ctx.BitsPerSample);

        byte[] rawBuf = ArrayPool<byte>.Shared.Rent(maxRawStripBytes);
        byte[]? stageBuf = directWrite ? null : ArrayPool<byte>.Shared.Rent(nativeRowBytes);
        byte[][]? planeBufs = null;

        try
        {
            if (ctx.PlanarConfig == 2)
            {
                planeBufs = new byte[ctx.SamplesPerPixel][];
                int maxPlaneStripBytes = ComputeRawChunkBytes(ctx.Width, rps, 1, ctx.BitsPerSample);
                for (int p = 0; p < ctx.SamplesPerPixel; p++)
                    planeBufs[p] = ArrayPool<byte>.Shared.Rent(maxPlaneStripBytes);
            }

            for (int s = 0; s < stripsPerPlane; s++)
            {
                int rowStart = s * rps;
                int rowCount = Math.Min(rps, ctx.Height - rowStart);

                if (ctx.PlanarConfig == 1)
                {
                    int rawRowBytes = ComputeRawRowBytes(ctx.Width, ctx.SamplesPerPixel, ctx.BitsPerSample);
                    int stripBytes = checked(rawRowBytes * rowCount);
                    if (!TryDecompressChunk(data, offsets[s], GetByteCount(byteCounts, s, data.Length, offsets[s], stripBytes), ctx.Compression, rawBuf.AsSpan(0, stripBytes), out error))
                        return false;

                    TiffLzwAndPredictors.UndoPredictorRows(
                        rawBuf.AsSpan(0, stripBytes), rowCount, rawRowBytes,
                        ctx.Width * ctx.SamplesPerPixel, ctx.SamplesPerPixel, ctx.BitsPerSample, ctx.Predictor, ctx.BigEndian);

                    for (int r = 0; r < rowCount; r++)
                    {
                        ReadOnlySpan<byte> srcRow = rawBuf.AsSpan(r * rawRowBytes, rawRowBytes);
                        int dstY = rowStart + r;
                        WriteDecodedRowChunky(srcRow, in ctx, destination, dstY, 0, ctx.Width, in dstInfo, dstStride, directWrite, stageBuf, nativeRowBytes);
                    }
                }
                else
                {
                    int rawRowBytes = ComputeRawRowBytes(ctx.Width, 1, ctx.BitsPerSample);
                    int planeStripBytes = checked(rawRowBytes * rowCount);
                    for (int p = 0; p < ctx.SamplesPerPixel; p++)
                    {
                        int idx = (p * stripsPerPlane) + s;
                        Span<byte> pSpan = planeBufs![p].AsSpan(0, planeStripBytes);
                        if (!TryDecompressChunk(data, offsets[idx], GetByteCount(byteCounts, idx, data.Length, offsets[idx], planeStripBytes), ctx.Compression, pSpan, out error))
                            return false;

                        TiffLzwAndPredictors.UndoPredictorRows(
                            pSpan, rowCount, rawRowBytes, ctx.Width, 1, ctx.BitsPerSample, ctx.Predictor, ctx.BigEndian);
                    }

                    for (int r = 0; r < rowCount; r++)
                    {
                        int dstY = rowStart + r;
                        WriteDecodedRowPlanar(planeBufs!, r * rawRowBytes, in ctx, destination, dstY, 0, ctx.Width, in dstInfo, dstStride, directWrite, stageBuf, nativeRowBytes);
                    }
                }
            }

            error = null;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuf);
            if (stageBuf is not null)
                ArrayPool<byte>.Shared.Return(stageBuf);
            if (planeBufs is not null)
            {
                for (int p = 0; p < planeBufs.Length; p++)
                {
                    if (planeBufs[p] is not null)
                        ArrayPool<byte>.Shared.Return(planeBufs[p]);
                }
            }
        }
    }

    private static bool TryDecodeTiled(
        ReadOnlySpan<byte> data,
        in DecodeContext ctx,
        ReadOnlySpan<ulong> offsets,
        ReadOnlySpan<ulong> byteCounts,
        Span<byte> destination,
        in PixmapInfo dstInfo,
        int dstStride,
        [NotNullWhen(false)] out string? error)
    {
        int tw = ctx.TileWidth;
        int tl = ctx.TileLength;
        long totalTilePx = (long)tw * tl;
        if (totalTilePx > RgbaImage.MaxPixelCount)
        {
            error = "TIFF_TILE_TOO_LARGE: Tile dimensions exceed safety limit.";
            return false;
        }

        int tilesAcross = (ctx.Width + tw - 1) / tw;
        int tilesDown = (ctx.Height + tl - 1) / tl;
        int tilesPerPlane = checked(tilesAcross * tilesDown);
        int planes = ctx.PlanarConfig == 2 ? ctx.SamplesPerPixel : 1;
        int expectedChunks = checked(tilesPerPlane * planes);

        if (offsets.Length < expectedChunks)
        {
            error = $"TIFF_TILE_COUNT_MISMATCH: Expected {expectedChunks} tiles, found {offsets.Length}.";
            return false;
        }

        int nativeBpp = dstInfo.Format == ctx.NativeFormat ? dstInfo.BytesPerPixel : new PixmapInfo(1, 1, ctx.NativeFormat).BytesPerPixel;
        bool directWrite = dstInfo.Format == ctx.NativeFormat;
        int tileNativeRowBytes = checked(tw * nativeBpp);
        int maxRawTileBytes = ComputeRawChunkBytes(tw, tl, ctx.PlanarConfig == 2 ? 1 : ctx.SamplesPerPixel, ctx.BitsPerSample);

        byte[] rawBuf = ArrayPool<byte>.Shared.Rent(maxRawTileBytes);
        byte[]? stageBuf = directWrite ? null : ArrayPool<byte>.Shared.Rent(tileNativeRowBytes);
        byte[][]? planeBufs = null;

        try
        {
            if (ctx.PlanarConfig == 2)
            {
                planeBufs = new byte[ctx.SamplesPerPixel][];
                int maxPlaneTileBytes = ComputeRawChunkBytes(tw, tl, 1, ctx.BitsPerSample);
                for (int p = 0; p < ctx.SamplesPerPixel; p++)
                    planeBufs[p] = ArrayPool<byte>.Shared.Rent(maxPlaneTileBytes);
            }

            for (int ty = 0; ty < tilesDown; ty++)
            {
                int dstY0 = ty * tl;
                int copyH = Math.Min(tl, ctx.Height - dstY0);

                for (int tx = 0; tx < tilesAcross; tx++)
                {
                    int dstX0 = tx * tw;
                    int copyW = Math.Min(tw, ctx.Width - dstX0);
                    int tileIdx = (ty * tilesAcross) + tx;

                    if (ctx.PlanarConfig == 1)
                    {
                        int rawRowBytes = ComputeRawRowBytes(tw, ctx.SamplesPerPixel, ctx.BitsPerSample);
                        int tileBytes = checked(rawRowBytes * tl);
                        if (!TryDecompressChunk(data, offsets[tileIdx], GetByteCount(byteCounts, tileIdx, data.Length, offsets[tileIdx], tileBytes), ctx.Compression, rawBuf.AsSpan(0, tileBytes), out error))
                            return false;

                        TiffLzwAndPredictors.UndoPredictorRows(
                            rawBuf.AsSpan(0, tileBytes), tl, rawRowBytes,
                            tw * ctx.SamplesPerPixel, ctx.SamplesPerPixel, ctx.BitsPerSample, ctx.Predictor, ctx.BigEndian);

                        for (int r = 0; r < copyH; r++)
                        {
                            ReadOnlySpan<byte> srcRow = rawBuf.AsSpan(r * rawRowBytes, rawRowBytes);
                            WriteDecodedRowChunky(srcRow, in ctx, destination, dstY0 + r, dstX0, copyW, in dstInfo, dstStride, directWrite, stageBuf, copyW * nativeBpp);
                        }
                    }
                    else
                    {
                        int rawRowBytes = ComputeRawRowBytes(tw, 1, ctx.BitsPerSample);
                        int planeTileBytes = checked(rawRowBytes * tl);
                        for (int p = 0; p < ctx.SamplesPerPixel; p++)
                        {
                            int idx = (p * tilesPerPlane) + tileIdx;
                            Span<byte> pSpan = planeBufs![p].AsSpan(0, planeTileBytes);
                            if (!TryDecompressChunk(data, offsets[idx], GetByteCount(byteCounts, idx, data.Length, offsets[idx], planeTileBytes), ctx.Compression, pSpan, out error))
                                return false;

                            TiffLzwAndPredictors.UndoPredictorRows(
                                pSpan, tl, rawRowBytes, tw, 1, ctx.BitsPerSample, ctx.Predictor, ctx.BigEndian);
                        }

                        for (int r = 0; r < copyH; r++)
                        {
                            WriteDecodedRowPlanar(planeBufs!, r * rawRowBytes, in ctx, destination, dstY0 + r, dstX0, copyW, in dstInfo, dstStride, directWrite, stageBuf, copyW * nativeBpp);
                        }
                    }
                }
            }

            error = null;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuf);
            if (stageBuf is not null)
                ArrayPool<byte>.Shared.Return(stageBuf);
            if (planeBufs is not null)
            {
                for (int p = 0; p < planeBufs.Length; p++)
                {
                    if (planeBufs[p] is not null)
                        ArrayPool<byte>.Shared.Return(planeBufs[p]);
                }
            }
        }
    }

    private static ulong GetByteCount(ReadOnlySpan<ulong> counts, int index, int dataLen, ulong offset, int fallbackRawBytes)
    {
        if ((uint)index < (uint)counts.Length)
            return counts[index];
        if (offset >= (ulong)dataLen)
            return 0;
        return Math.Min((ulong)fallbackRawBytes, (ulong)dataLen - offset);
    }

    private static bool TryDecompressChunk(
        ReadOnlySpan<byte> data,
        ulong offset,
        ulong byteCount,
        int compression,
        Span<byte> destination,
        [NotNullWhen(false)] out string? error)
    {
        if (offset >= (ulong)data.Length || byteCount > (ulong)data.Length - offset)
        {
            error = "TIFF_CHUNK_OUT_OF_BOUNDS: Strip or tile data range exceeds input length.";
            return false;
        }
        ReadOnlySpan<byte> src = data.Slice((int)offset, (int)byteCount);
        return TiffLzwAndPredictors.TryDecompress(compression, src, destination, out _, out error);
    }

    private static int ComputeRawRowBytes(int pixelWidth, int samplesPerRowPixel, int bitsPerSample)
    {
        long bits = (long)pixelWidth * samplesPerRowPixel * bitsPerSample;
        return checked((int)((bits + 7L) >> 3));
    }

    private static int ComputeRawChunkBytes(int pixelWidth, int rows, int samplesPerRowPixel, int bitsPerSample) =>
        checked(ComputeRawRowBytes(pixelWidth, samplesPerRowPixel, bitsPerSample) * rows);

    private static void WriteDecodedRowChunky(
        ReadOnlySpan<byte> srcRow,
        in DecodeContext ctx,
        Span<byte> destination,
        int dstY,
        int dstX,
        int pixelCount,
        in PixmapInfo dstInfo,
        int dstStride,
        bool directWrite,
        byte[]? stageBuf,
        int nativeBytes)
    {
        int dstOff = (dstY * dstStride) + (dstX * dstInfo.BytesPerPixel);
        Span<byte> nativeTarget = directWrite
            ? destination.Slice(dstOff, nativeBytes)
            : stageBuf!.AsSpan(0, nativeBytes);

        ConvertChunkyRowToNative(srcRow, in ctx, pixelCount, nativeTarget);

        if (!directWrite)
        {
            var srcInfo = new PixmapInfo(pixelCount, 1, ctx.NativeFormat, ctx.AlphaType, ctx.NativeColorSpace);
            var rowDstInfo = new PixmapInfo(pixelCount, 1, dstInfo.Format, dstInfo.AlphaType, ctx.NativeColorSpace);
            PixelConverter.Convert(nativeTarget, in srcInfo, destination.Slice(dstOff, pixelCount * dstInfo.BytesPerPixel), in rowDstInfo);
        }
    }

    private static void WriteDecodedRowPlanar(
        byte[][] planeBufs,
        int planeRowOffset,
        in DecodeContext ctx,
        Span<byte> destination,
        int dstY,
        int dstX,
        int pixelCount,
        in PixmapInfo dstInfo,
        int dstStride,
        bool directWrite,
        byte[]? stageBuf,
        int nativeBytes)
    {
        int dstOff = (dstY * dstStride) + (dstX * dstInfo.BytesPerPixel);
        Span<byte> nativeTarget = directWrite
            ? destination.Slice(dstOff, nativeBytes)
            : stageBuf!.AsSpan(0, nativeBytes);

        ConvertPlanarRowToNative(planeBufs, planeRowOffset, in ctx, pixelCount, nativeTarget);

        if (!directWrite)
        {
            var srcInfo = new PixmapInfo(pixelCount, 1, ctx.NativeFormat, ctx.AlphaType, ctx.NativeColorSpace);
            var rowDstInfo = new PixmapInfo(pixelCount, 1, dstInfo.Format, dstInfo.AlphaType, ctx.NativeColorSpace);
            PixelConverter.Convert(nativeTarget, in srcInfo, destination.Slice(dstOff, pixelCount * dstInfo.BytesPerPixel), in rowDstInfo);
        }
    }

}

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Tiff.Core;

internal enum TiffFieldType : ushort
{
    Byte = 1,
    Ascii = 2,
    Short = 3,
    Long = 4,
    Rational = 5,
    SByte = 6,
    Undefined = 7,
    SShort = 8,
    SLong = 9,
    SRational = 10,
    Float = 11,
    Double = 12,
    Ifd = 13,
    Long8 = 16,
    SLong8 = 17,
    Ifd8 = 18
}

internal static class TiffTags
{
    public const ushort ImageWidth = 256;
    public const ushort ImageLength = 257;
    public const ushort BitsPerSample = 258;
    public const ushort Compression = 259;
    public const ushort PhotometricInterpretation = 262;
    public const ushort StripOffsets = 273;
    public const ushort Orientation = 274;
    public const ushort SamplesPerPixel = 277;
    public const ushort RowsPerStrip = 278;
    public const ushort StripByteCounts = 279;
    public const ushort PlanarConfiguration = 284;
    public const ushort Predictor = 317;
    public const ushort ColorMap = 320;
    public const ushort TileWidth = 322;
    public const ushort TileLength = 323;
    public const ushort TileOffsets = 324;
    public const ushort TileByteCounts = 325;
    public const ushort ExtraSamples = 338;
    public const ushort SampleFormat = 339;
}

internal readonly record struct TiffHeader(bool BigEndian, bool IsBigTiff, ulong FirstIfdOffset);

/// <summary>單一 TIFF / BigTIFF 影像檔案目錄（IFD）快照。</summary>
internal sealed class TiffIfd
{
    public int Width { get; set; }
    public int Height { get; set; }
    public ushort[] BitsPerSample { get; set; } = [];
    public int Compression { get; set; } = 1;
    public int Photometric { get; set; } = 1;
    public bool HasPhotometric { get; set; }
    public int Orientation { get; set; } = 1;
    public int SamplesPerPixel { get; set; } = 1;
    public uint RowsPerStrip { get; set; } = uint.MaxValue;
    public int PlanarConfiguration { get; set; } = 1;
    public int Predictor { get; set; } = 1;
    public ushort[]? ColorMap { get; set; }
    public int TileWidth { get; set; }
    public int TileLength { get; set; }
    public ulong[] StripOffsets { get; set; } = [];
    public ulong[] StripByteCounts { get; set; } = [];
    public ulong[] TileOffsets { get; set; } = [];
    public ulong[] TileByteCounts { get; set; } = [];
    public ushort[] ExtraSamples { get; set; } = [];
    public ushort[] SampleFormat { get; set; } = [];

    public bool IsTiled => TileWidth > 0 && TileLength > 0 && TileOffsets.Length > 0;

    public int GetBitsPerSample(int sampleIndex)
    {
        if (BitsPerSample.Length == 0)
            return 1;
        return (uint)sampleIndex < (uint)BitsPerSample.Length ? BitsPerSample[sampleIndex] : BitsPerSample[0];
    }

    public int GetSampleFormat(int sampleIndex)
    {
        if (SampleFormat.Length == 0)
            return 1;
        return (uint)sampleIndex < (uint)SampleFormat.Length ? SampleFormat[sampleIndex] : SampleFormat[0];
    }

    public bool HasAlphaChannel(out AlphaType alphaType, out int alphaSampleIndex)
    {
        alphaSampleIndex = -1;
        alphaType = AlphaType.Opaque;

        int colorSamples = Photometric switch
        {
            2 => 3, // RGB
            5 => 4, // CMYK
            _ => 1  // MinIsWhite / MinIsBlack / Palette
        };

        if (SamplesPerPixel <= colorSamples)
            return false;

        if (ExtraSamples.Length > 0)
        {
            alphaSampleIndex = colorSamples;
            ushort extra = ExtraSamples[0];
            alphaType = extra == 1 ? AlphaType.Premultiplied : AlphaType.Unpremultiplied;
            return true;
        }

        // 部分 TIFF 產生器在 Gray+A (spp=2) 或 RGB+A (spp=4) 時省略 ExtraSamples 標籤
        if ((Photometric is 0 or 1 or 3 && SamplesPerPixel == 2) ||
            (Photometric == 2 && SamplesPerPixel == 4) ||
            (Photometric == 5 && SamplesPerPixel == 5))
        {
            alphaSampleIndex = colorSamples;
            alphaType = AlphaType.Unpremultiplied;
            return true;
        }

        return false;
    }

    public void DetermineOutputFormat(out PixelFormat format, out AlphaType alphaType, out int bitsPerChannel, out bool isFloat)
    {
        int bps = GetBitsPerSample(0);
        int fmt = GetSampleFormat(0);
        isFloat = fmt == 3 && bps == 32;
        bool isUInt32 = fmt == 1 && bps == 32;
        bool hasAlpha = HasAlphaChannel(out alphaType, out _);
        bool isGray = Photometric is 0 or 1 && !hasAlpha && SamplesPerPixel == 1;

        if (isFloat || isUInt32)
        {
            bitsPerChannel = 32;
            format = isGray ? PixelFormat.GrayF32 : (hasAlpha ? PixelFormat.RgbaF32 : PixelFormat.RgbF32);
            return;
        }

        if (Photometric == 3)
        {
            bitsPerChannel = 8;
            format = hasAlpha ? PixelFormat.Rgba8888 : PixelFormat.Rgb888;
            return;
        }

        if (bps == 16)
        {
            bitsPerChannel = 16;
            format = isGray ? PixelFormat.Gray16 : (hasAlpha ? PixelFormat.Rgba16161616 : PixelFormat.Rgb161616);
            return;
        }

        bitsPerChannel = bps == 1 ? 1 : 8;
        format = isGray ? PixelFormat.Gray8 : (hasAlpha ? PixelFormat.Rgba8888 : PixelFormat.Rgb888);
    }

    public ImageHeaderInfo ToHeaderInfo(int pageCount)
    {
        DetermineOutputFormat(out PixelFormat recFmt, out AlphaType alpha, out int bpc, out bool isFloat);
        EncodedOrigin ori = Orientation is >= 1 and <= 8 ? (EncodedOrigin)Orientation : EncodedOrigin.TopLeft;
        return new ImageHeaderInfo(
            ImageFormat.Tiff,
            Width,
            Height,
            bpc,
            recFmt,
            alpha,
            ori,
            Math.Max(1, pageCount),
            isFloat ? ColorSpace.LinearSrgb : ColorSpace.Srgb,
            false,
            false);
    }
}

/// <summary>無安全碼、具邊界與循環偵測保護之 TIFF 6.0 / BigTIFF IFD 解析器。</summary>
internal static class TiffIfdParser
{
    public const int MaxPages = 10_000;
    public const int MaxEntriesPerIfd = 4_096;
    private const int MaxTagArrayElements = 1_048_576;

    public static bool TryParseHeader(
        ReadOnlySpan<byte> data,
        out TiffHeader header,
        [NotNullWhen(false)] out string? error)
    {
        header = default;
        if (data.Length < 8)
        {
            error = "TIFF_TRUNCATED_HEADER: Input is shorter than 8 bytes.";
            return false;
        }

        bool bigEndian;
        if (data[0] == (byte)'I' && data[1] == (byte)'I')
            bigEndian = false;
        else if (data[0] == (byte)'M' && data[1] == (byte)'M')
            bigEndian = true;
        else
        {
            error = "TIFF_INVALID_BYTE_ORDER: Expected 'II' or 'MM'.";
            return false;
        }

        ushort version = ReadUInt16(data, 2, bigEndian);
        if (version == 42)
        {
            ulong firstIfd = ReadUInt32(data, 4, bigEndian);
            if (firstIfd < 8 || firstIfd >= (ulong)data.Length)
            {
                error = "TIFF_INVALID_IFD_OFFSET: First IFD offset is out of range.";
                return false;
            }
            header = new TiffHeader(bigEndian, false, firstIfd);
            error = null;
            return true;
        }

        if (version == 43)
        {
            if (data.Length < 16)
            {
                error = "BIGTIFF_TRUNCATED_HEADER: BigTIFF input is shorter than 16 bytes.";
                return false;
            }
            ushort offsetSize = ReadUInt16(data, 4, bigEndian);
            ushort reserved = ReadUInt16(data, 6, bigEndian);
            if (offsetSize != 8 || reserved != 0)
            {
                error = "BIGTIFF_INVALID_HEADER: Unsupported offset size or non-zero reserved field.";
                return false;
            }
            ulong firstIfd = ReadUInt64(data, 8, bigEndian);
            if (firstIfd < 16 || firstIfd >= (ulong)data.Length)
            {
                error = "BIGTIFF_INVALID_IFD_OFFSET: First IFD offset is out of range.";
                return false;
            }
            header = new TiffHeader(bigEndian, true, firstIfd);
            error = null;
            return true;
        }

        error = "TIFF_INVALID_VERSION: Expected version 42 (TIFF) or 43 (BigTIFF).";
        return false;
    }

    public static bool TryParseAllIfds(
        ReadOnlySpan<byte> data,
        out TiffHeader header,
        [NotNullWhen(true)] out List<TiffIfd>? ifds,
        [NotNullWhen(false)] out string? error)
    {
        ifds = null;
        if (!TryParseHeader(data, out header, out error))
            return false;

        var list = new List<TiffIfd>(1);
        var visited = new HashSet<ulong>();
        ulong current = header.FirstIfdOffset;

        while (current != 0)
        {
            if (list.Count >= MaxPages)
            {
                error = "TIFF_TOO_MANY_PAGES: Exceeded maximum IFD page limit.";
                return false;
            }
            if (!visited.Add(current))
            {
                error = "TIFF_IFD_CYCLE: Circular IFD offset chain detected.";
                return false;
            }
            if (!TryParseIfdAt(data, in header, current, out TiffIfd? ifd, out ulong nextOffset, out error))
                return false;

            list.Add(ifd);
            current = nextOffset;
        }

        if (list.Count == 0)
        {
            error = "TIFF_NO_IFD: No valid IFD found.";
            return false;
        }

        ifds = list;
        error = null;
        return true;
    }

    public static bool TryParseIfdAt(
        ReadOnlySpan<byte> data,
        in TiffHeader header,
        ulong ifdOffset,
        [NotNullWhen(true)] out TiffIfd? ifd,
        out ulong nextIfdOffset,
        [NotNullWhen(false)] out string? error)
    {
        ifd = null;
        nextIfdOffset = 0;

        bool be = header.BigEndian;
        bool big = header.IsBigTiff;
        int countFieldSize = big ? 8 : 2;
        int entrySize = big ? 20 : 12;
        int nextPtrSize = big ? 8 : 4;

        if (ifdOffset >= (ulong)data.Length || (ulong)countFieldSize > (ulong)data.Length - ifdOffset)
        {
            error = "TIFF_IFD_OUT_OF_BOUNDS: IFD offset exceeds input length.";
            return false;
        }

        int pos = (int)ifdOffset;
        ulong entryCount = big ? ReadUInt64(data, pos, be) : ReadUInt16(data, pos, be);
        pos += countFieldSize;

        if (entryCount > MaxEntriesPerIfd)
        {
            error = "TIFF_IFD_TOO_MANY_ENTRIES: IFD entry count exceeds safety limit.";
            return false;
        }

        ulong dirBytes = entryCount * (ulong)entrySize;
        if (dirBytes + (ulong)nextPtrSize > (ulong)(data.Length - pos))
        {
            error = "TIFF_IFD_TRUNCATED: IFD entries or next-IFD pointer exceed input length.";
            return false;
        }

        var result = new TiffIfd();
        for (ulong i = 0; i < entryCount; i++, pos += entrySize)
        {
            ushort tag = ReadUInt16(data, pos, be);
            ushort type = ReadUInt16(data, pos + 2, be);
            ulong count = big ? ReadUInt64(data, pos + 4, be) : ReadUInt32(data, pos + 4, be);
            int valFieldOff = big ? pos + 12 : pos + 8;

            if (!TryApplyTag(data, be, big, result, tag, (TiffFieldType)type, count, valFieldOff, out error))
                return false;
        }

        nextIfdOffset = big ? ReadUInt64(data, pos, be) : ReadUInt32(data, pos, be);
        if (nextIfdOffset != 0 && nextIfdOffset >= (ulong)data.Length)
        {
            error = "TIFF_NEXT_IFD_OUT_OF_BOUNDS: Next IFD offset exceeds input length.";
            return false;
        }

        if (!ValidateAndFinalizeIfd(result, out error))
            return false;

        ifd = result;
        error = null;
        return true;
    }

    private static bool TryApplyTag(
        ReadOnlySpan<byte> data,
        bool be,
        bool big,
        TiffIfd ifd,
        ushort tag,
        TiffFieldType type,
        ulong count,
        int valFieldOff,
        [NotNullWhen(false)] out string? error)
    {
        error = null;
        switch (tag)
        {
            case TiffTags.ImageWidth:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int w, out error)) return false;
                ifd.Width = w;
                return true;
            case TiffTags.ImageLength:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int h, out error)) return false;
                ifd.Height = h;
                return true;
            case TiffTags.BitsPerSample:
                if (!TryReadUInt16Array(data, be, big, type, count, valFieldOff, out ushort[]? bps, out error)) return false;
                ifd.BitsPerSample = bps;
                return true;
            case TiffTags.Compression:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int comp, out error)) return false;
                ifd.Compression = comp;
                return true;
            case TiffTags.PhotometricInterpretation:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int pm, out error)) return false;
                ifd.Photometric = pm;
                ifd.HasPhotometric = true;
                return true;
            case TiffTags.Orientation:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int ori, out error)) return false;
                ifd.Orientation = ori;
                return true;
            case TiffTags.SamplesPerPixel:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int spp, out error)) return false;
                ifd.SamplesPerPixel = spp;
                return true;
            case TiffTags.RowsPerStrip:
                if (!TryReadSingleUInt64(data, be, big, type, count, valFieldOff, out ulong rps, out error)) return false;
                ifd.RowsPerStrip = rps > uint.MaxValue ? uint.MaxValue : (uint)rps;
                return true;
            case TiffTags.PlanarConfiguration:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int pc, out error)) return false;
                ifd.PlanarConfiguration = pc;
                return true;
            case TiffTags.Predictor:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int pred, out error)) return false;
                ifd.Predictor = pred;
                return true;
            case TiffTags.ColorMap:
                if (!TryReadUInt16Array(data, be, big, type, count, valFieldOff, out ushort[]? cm, out error)) return false;
                ifd.ColorMap = cm;
                return true;
            case TiffTags.TileWidth:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int tw, out error)) return false;
                ifd.TileWidth = tw;
                return true;
            case TiffTags.TileLength:
                if (!TryReadSingleInt(data, be, big, type, count, valFieldOff, out int tl, out error)) return false;
                ifd.TileLength = tl;
                return true;
            case TiffTags.StripOffsets:
                if (!TryReadUInt64Array(data, be, big, type, count, valFieldOff, out ulong[]? so, out error)) return false;
                ifd.StripOffsets = so;
                return true;
            case TiffTags.StripByteCounts:
                if (!TryReadUInt64Array(data, be, big, type, count, valFieldOff, out ulong[]? sbc, out error)) return false;
                ifd.StripByteCounts = sbc;
                return true;
            case TiffTags.TileOffsets:
                if (!TryReadUInt64Array(data, be, big, type, count, valFieldOff, out ulong[]? to, out error)) return false;
                ifd.TileOffsets = to;
                return true;
            case TiffTags.TileByteCounts:
                if (!TryReadUInt64Array(data, be, big, type, count, valFieldOff, out ulong[]? tbc, out error)) return false;
                ifd.TileByteCounts = tbc;
                return true;
            case TiffTags.ExtraSamples:
                if (!TryReadUInt16Array(data, be, big, type, count, valFieldOff, out ushort[]? es, out error)) return false;
                ifd.ExtraSamples = es;
                return true;
            case TiffTags.SampleFormat:
                if (!TryReadUInt16Array(data, be, big, type, count, valFieldOff, out ushort[]? sf, out error)) return false;
                ifd.SampleFormat = sf;
                return true;
            default:
                return true;
        }
    }

    private static bool ValidateAndFinalizeIfd(TiffIfd ifd, [NotNullWhen(false)] out string? error)
    {
        if (ifd.Width <= 0 || ifd.Height <= 0)
        {
            error = "TIFF_INVALID_DIMENSIONS: ImageWidth and ImageLength must be positive.";
            return false;
        }
        if ((long)ifd.Width * ifd.Height > RgbaImage.MaxPixelCount)
        {
            error = $"TIFF_IMAGE_TOO_LARGE: {ifd.Width}x{ifd.Height} exceeds limit of {RgbaImage.MaxPixelCount} pixels.";
            return false;
        }
        if (ifd.SamplesPerPixel <= 0 || ifd.SamplesPerPixel > 16)
        {
            error = $"TIFF_UNSUPPORTED_SPP: Unsupported SamplesPerPixel value {ifd.SamplesPerPixel}.";
            return false;
        }
        if (ifd.PlanarConfiguration is not (1 or 2))
        {
            error = $"TIFF_UNSUPPORTED_PLANAR_CONFIG: Unsupported PlanarConfiguration {ifd.PlanarConfiguration}.";
            return false;
        }
        if (ifd.Predictor is not (1 or 2 or 3))
        {
            error = $"TIFF_UNSUPPORTED_PREDICTOR: Unsupported Predictor {ifd.Predictor}.";
            return false;
        }
        if (ifd.BitsPerSample.Length == 0)
        {
            ifd.BitsPerSample = [1];
        }
        if (ifd.RowsPerStrip == 0)
        {
            ifd.RowsPerStrip = (uint)ifd.Height;
        }
        if (!ifd.HasPhotometric)
        {
            ifd.Photometric = ifd.SamplesPerPixel >= 3 ? 2 : 1;
        }
        error = null;
        return true;
    }

    internal static int GetElementSize(TiffFieldType type) => type switch
    {
        TiffFieldType.Byte or TiffFieldType.Ascii or TiffFieldType.SByte or TiffFieldType.Undefined => 1,
        TiffFieldType.Short or TiffFieldType.SShort => 2,
        TiffFieldType.Long or TiffFieldType.SLong or TiffFieldType.Float or TiffFieldType.Ifd => 4,
        TiffFieldType.Rational or TiffFieldType.SRational or TiffFieldType.Double or
        TiffFieldType.Long8 or TiffFieldType.SLong8 or TiffFieldType.Ifd8 => 8,
        _ => 0
    };

    internal static bool TryResolveValueOffset(
        ReadOnlySpan<byte> data,
        bool be,
        bool big,
        TiffFieldType type,
        ulong count,
        int valFieldOff,
        out int resolvedOffset,
        out int elemSize,
        [NotNullWhen(false)] out string? error)
    {
        resolvedOffset = 0;
        elemSize = GetElementSize(type);
        if (elemSize == 0)
        {
            error = $"TIFF_INVALID_FIELD_TYPE: Unknown field type {(ushort)type}.";
            return false;
        }
        if (count == 0)
        {
            error = "TIFF_EMPTY_FIELD: Field count is zero.";
            return false;
        }
        if (count > (ulong)(data.Length / elemSize))
        {
            error = "TIFF_FIELD_OVERFLOW: Field byte size exceeds input length.";
            return false;
        }

        ulong totalBytes = count * (ulong)elemSize;
        ulong inlineLimit = big ? 8UL : 4UL;
        if (totalBytes <= inlineLimit)
        {
            if (totalBytes > (ulong)(data.Length - valFieldOff))
            {
                error = "TIFF_FIELD_TRUNCATED: Inline field exceeds input length.";
                return false;
            }
            resolvedOffset = valFieldOff;
            error = null;
            return true;
        }

        ulong ptr = big ? ReadUInt64(data, valFieldOff, be) : ReadUInt32(data, valFieldOff, be);
        if (ptr >= (ulong)data.Length || totalBytes > (ulong)data.Length - ptr)
        {
            error = "TIFF_FIELD_OFFSET_OUT_OF_BOUNDS: Out-of-line field exceeds input length.";
            return false;
        }

        resolvedOffset = (int)ptr;
        error = null;
        return true;
    }

    internal static bool TryReadSingleUInt64(
        ReadOnlySpan<byte> data,
        bool be,
        bool big,
        TiffFieldType type,
        ulong count,
        int valFieldOff,
        out ulong value,
        [NotNullWhen(false)] out string? error)
    {
        value = 0;
        if (!TryResolveValueOffset(data, be, big, type, count, valFieldOff, out int off, out int elemSize, out error))
            return false;
        value = ReadElementAsUInt64(data, off, elemSize, be);
        return true;
    }

    private static bool TryReadSingleInt(
        ReadOnlySpan<byte> data,
        bool be,
        bool big,
        TiffFieldType type,
        ulong count,
        int valFieldOff,
        out int value,
        [NotNullWhen(false)] out string? error)
    {
        value = 0;
        if (!TryReadSingleUInt64(data, be, big, type, count, valFieldOff, out ulong raw, out error))
            return false;
        if (raw > int.MaxValue)
        {
            error = "TIFF_VALUE_OVERFLOW: Integer tag value exceeds Int32.MaxValue.";
            return false;
        }
        value = (int)raw;
        return true;
    }

    private static bool TryReadUInt16Array(
        ReadOnlySpan<byte> data,
        bool be,
        bool big,
        TiffFieldType type,
        ulong count,
        int valFieldOff,
        [NotNullWhen(true)] out ushort[]? values,
        [NotNullWhen(false)] out string? error)
    {
        values = null;
        if (count > MaxTagArrayElements)
        {
            error = "TIFF_ARRAY_TOO_LARGE: Tag array count exceeds safety limit.";
            return false;
        }
        if (!TryResolveValueOffset(data, be, big, type, count, valFieldOff, out int off, out int elemSize, out error))
            return false;

        int n = (int)count;
        var arr = new ushort[n];
        for (int i = 0; i < n; i++)
        {
            ulong raw = ReadElementAsUInt64(data, off + (i * elemSize), elemSize, be);
            arr[i] = raw > ushort.MaxValue ? ushort.MaxValue : (ushort)raw;
        }
        values = arr;
        return true;
    }

    private static bool TryReadUInt64Array(
        ReadOnlySpan<byte> data,
        bool be,
        bool big,
        TiffFieldType type,
        ulong count,
        int valFieldOff,
        [NotNullWhen(true)] out ulong[]? values,
        [NotNullWhen(false)] out string? error)
    {
        values = null;
        if (count > MaxTagArrayElements)
        {
            error = "TIFF_ARRAY_TOO_LARGE: Tag array count exceeds safety limit.";
            return false;
        }
        if (!TryResolveValueOffset(data, be, big, type, count, valFieldOff, out int off, out int elemSize, out error))
            return false;

        int n = (int)count;
        var arr = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            arr[i] = ReadElementAsUInt64(data, off + (i * elemSize), elemSize, be);
        }
        values = arr;
        return true;
    }

    internal static ulong ReadElementAsUInt64(ReadOnlySpan<byte> data, int offset, int elemSize, bool bigEndian) =>
        elemSize switch
        {
            1 => data[offset],
            2 => ReadUInt16(data, offset, bigEndian),
            4 => ReadUInt32(data, offset, bigEndian),
            8 => ReadUInt64(data, offset, bigEndian),
            _ => 0
        };

    internal static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2))
            : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));

    internal static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

    internal static ulong ReadUInt64(ReadOnlySpan<byte> data, int offset, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8))
            : BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
}

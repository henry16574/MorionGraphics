using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Exr;

/// <summary>OpenEXR 支援之掃描線壓縮演算法。</summary>
public enum ExrCompression : byte
{
    /// <summary>無壓縮（每區塊 1 條掃描線）。</summary>
    None = 0,
    /// <summary>OpenEXR 帶符號位元組 RLE 壓縮（含 reorder + delta 預測，每區塊 1 條掃描線）。</summary>
    Rle = 1,
    /// <summary>單掃描線 ZLib 壓縮（含 reorder + delta 預測，每區塊 1 條掃描線）。</summary>
    Zips = 2,
    /// <summary>16 掃描線區塊 ZLib 壓縮（含 reorder + delta 預測，每區塊最多 16 條掃描線）。</summary>
    Zip = 3
}

/// <summary>OpenEXR 通道像素資料型別。</summary>
public enum ExrPixelType
{
    /// <summary>32-bit 無號整數（UINT）。</summary>
    Uint = 0,
    /// <summary>16-bit IEEE 754 半精度浮點數（HALF / <see cref="Half"/>）。</summary>
    Half = 1,
    /// <summary>32-bit IEEE 754 單精度浮點數（FLOAT）。</summary>
    Float = 2
}

/// <summary>OpenEXR 區塊掃描線排列順序。</summary>
public enum ExrLineOrder : byte
{
    /// <summary>由上而下（Y 遞增）。</summary>
    IncreasingY = 0,
    /// <summary>由下而上（Y 遞減，各區塊內部掃描線仍依 Y 遞增儲存）。</summary>
    DecreasingY = 1,
    /// <summary>任意順序。</summary>
    RandomY = 2
}

/// <summary>OpenEXR 編碼選項。</summary>
public readonly record struct ExrEncodeOptions(
    ExrCompression Compression = ExrCompression.Zip,
    ExrPixelType? PixelType = null,
    ExrLineOrder LineOrder = ExrLineOrder.IncreasingY)
{
    /// <summary>預設編碼選項（ZIP 壓縮、依來源格式自動選擇 HALF/FLOAT、IncreasingY）。</summary>
    public static ExrEncodeOptions Default => new(ExrCompression.Zip, null, ExrLineOrder.IncreasingY);
}

internal readonly record struct ExrBox2i(int XMin, int YMin, int XMax, int YMax)
{
    public int Width => XMax - XMin + 1;
    public int Height => YMax - YMin + 1;
}

internal readonly record struct ExrChannelSlot(
    ExrPixelType PixelType,
    int PixelOffsetInRow,
    int PixelSize)
{
    public bool IsPresent => PixelSize > 0;
}

internal readonly record struct ExrHeader(
    int Version,
    uint Flags,
    ExrBox2i DataWindow,
    ExrBox2i DisplayWindow,
    int Width,
    int Height,
    ExrCompression Compression,
    ExrLineOrder LineOrder,
    float PixelAspectRatio,
    float ScreenWindowCenterX,
    float ScreenWindowCenterY,
    float ScreenWindowWidth,
    ExrChannelSlot ChannelR,
    ExrChannelSlot ChannelG,
    ExrChannelSlot ChannelB,
    ExrChannelSlot ChannelA,
    ExrChannelSlot ChannelY,
    ExrChannelSlot FirstChannel,
    int BytesPerPixel,
    int ScanlineByteCount,
    int LinesPerChunk,
    int ChunkCount,
    int OffsetTableStart,
    ExrPixelType MaxPixelType,
    PixelFormat RecommendedFormat,
    AlphaType AlphaType)
{
    public bool HasColor => ChannelR.IsPresent || ChannelG.IsPresent || ChannelB.IsPresent;
    public bool HasAlpha => ChannelA.IsPresent;
    public bool HasLuminance => ChannelY.IsPresent;
}

/// <summary>
/// 零配置 OpenEXR 2.0 Scanline 標頭解析器（嚴格驗證魔術數字、版本旗標、屬性邊界與維度溢位）。
/// </summary>
internal static class ExrHeaderParser
{
    internal const uint VersionNumberMask = 0x000000FFu;
    internal const uint FlagTiled = 0x00000200u;
    internal const uint FlagLongNames = 0x00000400u;
    internal const uint FlagNonImage = 0x00000800u;
    internal const uint FlagMultiPart = 0x00001000u;
    private const uint KnownFlagsMask = FlagTiled | FlagLongNames | FlagNonImage | FlagMultiPart;

    internal static ReadOnlySpan<byte> Magic => [0x76, 0x2F, 0x31, 0x01];

    private struct RawChannelEntry
    {
        public int NameStart;
        public int NameLen;
        public ExrPixelType PixelType;
        public int PixelSize;
    }

    public static bool IsExr(ReadOnlySpan<byte> data) =>
        data.Length >= 4 &&
        data[0] == 0x76 && data[1] == 0x2F && data[2] == 0x31 && data[3] == 0x01;

    public static bool TryParse(
        ReadOnlySpan<byte> data,
        out ExrHeader header,
        [NotNullWhen(false)] out string? error)
    {
        header = default;
        if (!IsExr(data))
            return Fail("EXR_INVALID_MAGIC: Missing OpenEXR magic bytes (0x76 0x2F 0x31 0x01).", out error);

        if (data.Length < 10)
            return Fail("EXR_TRUNCATED_HEADER: OpenEXR header is shorter than 10 bytes.", out error);

        uint versionField = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        int version = (int)(versionField & VersionNumberMask);
        uint flags = versionField & ~VersionNumberMask;

        if (version != 2)
            return Fail($"EXR_UNSUPPORTED_VERSION: Expected OpenEXR version 2, got {version}.", out error);

        if ((flags & FlagTiled) != 0)
            return Fail("EXR_UNSUPPORTED_TILED: Tiled OpenEXR images are not supported by the scanline codec.", out error);

        if ((flags & FlagNonImage) != 0)
            return Fail("EXR_UNSUPPORTED_DEEP: Deep/non-image OpenEXR files are not supported.", out error);

        if ((flags & FlagMultiPart) != 0)
            return Fail("EXR_UNSUPPORTED_MULTIPART: Multi-part OpenEXR files are not supported.", out error);

        if ((flags & ~KnownFlagsMask) != 0)
            return Fail($"EXR_UNSUPPORTED_FLAGS: Unknown OpenEXR version flags 0x{flags:X8}.", out error);

        int maxNameLen = (flags & FlagLongNames) != 0 ? 255 : 31;
        int pos = 8;

        bool hasDataWindow = false;
        bool hasDisplayWindow = false;
        bool hasChannels = false;
        bool hasChunkCountAttr = false;
        int chunkCountAttr = 0;

        ExrBox2i dataWindow = default;
        ExrBox2i displayWindow = default;
        ExrCompression compression = ExrCompression.None;
        ExrLineOrder lineOrder = ExrLineOrder.IncreasingY;
        float pixelAspectRatio = 1f;
        float screenWindowCenterX = 0f;
        float screenWindowCenterY = 0f;
        float screenWindowWidth = 1f;

        ExrChannelSlot chR = default, chG = default, chB = default, chA = default, chY = default, chFirst = default;
        ExrPixelType maxType = ExrPixelType.Half;
        bool sawAnyChannel = false;
        int bytesPerPixel = 0;

        bool endOfHeader = false;
        while (pos < data.Length)
        {
            if (data[pos] == 0)
            {
                pos++;
                endOfHeader = true;
                break;
            }

            int nameLen = data[pos..].IndexOf((byte)0);
            if (nameLen <= 0 || nameLen > maxNameLen)
                return Fail("EXR_INVALID_ATTRIBUTE: Malformed or oversized attribute name.", out error);

            ReadOnlySpan<byte> attrName = data.Slice(pos, nameLen);
            pos += nameLen + 1;
            if (pos >= data.Length)
                return Fail("EXR_TRUNCATED_HEADER: Missing attribute type.", out error);

            int typeLen = data[pos..].IndexOf((byte)0);
            if (typeLen <= 0 || typeLen > maxNameLen)
                return Fail("EXR_INVALID_ATTRIBUTE: Malformed or oversized attribute type.", out error);

            pos += typeLen + 1;
            if (4 > data.Length - pos)
                return Fail("EXR_TRUNCATED_HEADER: Missing attribute size.", out error);

            int attrSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (attrSize < 0 || attrSize > data.Length - pos)
                return Fail("EXR_TRUNCATED_HEADER: Attribute size exceeds remaining buffer length.", out error);

            ReadOnlySpan<byte> val = data.Slice(pos, attrSize);
            pos += attrSize;

            if (attrName.SequenceEqual("dataWindow"u8))
            {
                if (!TryParseBox2i(val, out dataWindow, out long w, out long h))
                    return Fail("EXR_INVALID_DATA_WINDOW: Invalid or overflowing dataWindow attribute.", out error);
                if (w > RgbaImage.MaxPixelCount || h > RgbaImage.MaxPixelCount || w * h > RgbaImage.MaxPixelCount)
                    return Fail($"EXR_DIMENSIONS_TOO_LARGE: Image dimensions {w}x{h} exceed limit.", out error);
                hasDataWindow = true;
            }
            else if (attrName.SequenceEqual("displayWindow"u8))
            {
                if (val.Length != 16)
                    return Fail("EXR_INVALID_DISPLAY_WINDOW: Expected 16 bytes for displayWindow.", out error);
                displayWindow = ReadBox2i(val);
                hasDisplayWindow = true;
            }
            else if (attrName.SequenceEqual("compression"u8))
            {
                if (val.Length != 1)
                    return Fail("EXR_INVALID_COMPRESSION: Expected 1 byte for compression attribute.", out error);
                byte comp = val[0];
                if (comp > (byte)ExrCompression.Zip)
                    return Fail($"EXR_UNSUPPORTED_COMPRESSION: Unsupported OpenEXR compression mode {comp}.", out error);
                compression = (ExrCompression)comp;
            }
            else if (attrName.SequenceEqual("lineOrder"u8))
            {
                if (val.Length != 1 || val[0] > (byte)ExrLineOrder.RandomY)
                    return Fail("EXR_INVALID_LINE_ORDER: Invalid OpenEXR lineOrder attribute.", out error);
                lineOrder = (ExrLineOrder)val[0];
            }
            else if (attrName.SequenceEqual("pixelAspectRatio"u8))
            {
                if (val.Length != 4)
                    return Fail("EXR_INVALID_HEADER: Expected 4 bytes for pixelAspectRatio.", out error);
                pixelAspectRatio = BinaryPrimitives.ReadSingleLittleEndian(val);
            }
            else if (attrName.SequenceEqual("screenWindowCenter"u8))
            {
                if (val.Length != 8)
                    return Fail("EXR_INVALID_HEADER: Expected 8 bytes for screenWindowCenter.", out error);
                screenWindowCenterX = BinaryPrimitives.ReadSingleLittleEndian(val);
                screenWindowCenterY = BinaryPrimitives.ReadSingleLittleEndian(val.Slice(4, 4));
            }
            else if (attrName.SequenceEqual("screenWindowWidth"u8))
            {
                if (val.Length != 4)
                    return Fail("EXR_INVALID_HEADER: Expected 4 bytes for screenWindowWidth.", out error);
                screenWindowWidth = BinaryPrimitives.ReadSingleLittleEndian(val);
            }
            else if (attrName.SequenceEqual("chunkCount"u8))
            {
                if (val.Length != 4)
                    return Fail("EXR_INVALID_HEADER: Expected 4 bytes for chunkCount.", out error);
                chunkCountAttr = BinaryPrimitives.ReadInt32LittleEndian(val);
                hasChunkCountAttr = true;
            }
            else if (attrName.SequenceEqual("channels"u8))
            {
                if (!TryParseChannels(
                    val,
                    out chR, out chG, out chB, out chA, out chY, out chFirst,
                    out maxType, out bytesPerPixel, out sawAnyChannel, out error))
                {
                    return false;
                }
                hasChannels = sawAnyChannel;
            }
            // Unknown attributes are safely skipped via attrSize bounds check above.
        }

        if (!endOfHeader)
            return Fail("EXR_TRUNCATED_HEADER: Missing terminating null byte at end of header.", out error);

        if (!hasDataWindow)
            return Fail("EXR_MISSING_DATA_WINDOW: Missing required dataWindow attribute.", out error);

        if (!hasChannels)
            return Fail("EXR_MISSING_CHANNELS: Missing required channels attribute.", out error);

        if (!hasDisplayWindow)
            displayWindow = dataWindow;

        int width = dataWindow.Width;
        int height = dataWindow.Height;
        long scanlineBytesLong = (long)bytesPerPixel * width;
        if (scanlineBytesLong <= 0 || scanlineBytesLong > int.MaxValue)
            return Fail("EXR_INVALID_SCANLINE_SIZE: Scanline byte count overflows supported limits.", out error);

        int linesPerChunk = compression == ExrCompression.Zip ? 16 : 1;
        long chunkCountLong = ((long)height + linesPerChunk - 1) / linesPerChunk;
        if (chunkCountLong <= 0 || chunkCountLong > int.MaxValue)
            return Fail("EXR_INVALID_CHUNK_COUNT: Chunk count overflows supported limits.", out error);

        int chunkCount = (int)chunkCountLong;
        if (hasChunkCountAttr && chunkCountAttr != chunkCount)
            return Fail($"EXR_INVALID_CHUNK_COUNT: Header chunkCount {chunkCountAttr} does not match expected {chunkCount}.", out error);

        long offsetTableBytes = chunkCountLong * 8L;
        if (offsetTableBytes > data.Length - pos)
            return Fail("EXR_TRUNCATED_OFFSET_TABLE: Offset table exceeds file length.", out error);

        bool hasColor = chR.IsPresent || chG.IsPresent || chB.IsPresent;
        bool hasAlpha = chA.IsPresent;
        PixelFormat recFmt = maxType is ExrPixelType.Float or ExrPixelType.Uint
            ? (hasAlpha ? PixelFormat.RgbaF32 : (hasColor ? PixelFormat.RgbF32 : PixelFormat.GrayF32))
            : PixelFormat.RgbaF16;
        AlphaType alphaType = hasAlpha ? AlphaType.Premultiplied : AlphaType.Opaque;

        header = new ExrHeader(
            version,
            flags,
            dataWindow,
            displayWindow,
            width,
            height,
            compression,
            lineOrder,
            pixelAspectRatio,
            screenWindowCenterX,
            screenWindowCenterY,
            screenWindowWidth,
            chR, chG, chB, chA, chY, chFirst,
            bytesPerPixel,
            (int)scanlineBytesLong,
            linesPerChunk,
            chunkCount,
            pos,
            maxType,
            recFmt,
            alphaType);
        error = null;
        return true;
    }

    private static bool TryParseBox2i(ReadOnlySpan<byte> val, out ExrBox2i box, out long width, out long height)
    {
        box = default;
        width = 0;
        height = 0;
        if (val.Length != 16)
            return false;

        box = ReadBox2i(val);
        width = (long)box.XMax - box.XMin + 1;
        height = (long)box.YMax - box.YMin + 1;
        return width > 0 && height > 0 && width <= int.MaxValue && height <= int.MaxValue;
    }

    private static ExrBox2i ReadBox2i(ReadOnlySpan<byte> val) => new(
        BinaryPrimitives.ReadInt32LittleEndian(val),
        BinaryPrimitives.ReadInt32LittleEndian(val.Slice(4, 4)),
        BinaryPrimitives.ReadInt32LittleEndian(val.Slice(8, 4)),
        BinaryPrimitives.ReadInt32LittleEndian(val.Slice(12, 4)));

    private static bool TryParseChannels(
        ReadOnlySpan<byte> val,
        out ExrChannelSlot chR,
        out ExrChannelSlot chG,
        out ExrChannelSlot chB,
        out ExrChannelSlot chA,
        out ExrChannelSlot chY,
        out ExrChannelSlot chFirst,
        out ExrPixelType maxType,
        out int bytesPerPixel,
        out bool sawAny,
        [NotNullWhen(false)] out string? error)
    {
        chR = chG = chB = chA = chY = chFirst = default;
        maxType = ExrPixelType.Half;
        bytesPerPixel = 0;
        sawAny = false;
        error = null;

        const int StackCapacity = 64;
        Span<RawChannelEntry> stackEntries = stackalloc RawChannelEntry[StackCapacity];
        RawChannelEntry[]? rentedEntries = null;
        Span<RawChannelEntry> entries = stackEntries;

        try
        {
            int count = 0;
            int cPos = 0;
            bool outOfOrder = false;
            int prevNameStart = 0;
            int prevNameLen = 0;
            bool endTerminated = false;

            while (cPos < val.Length)
            {
                if (val[cPos] == 0)
                {
                    endTerminated = true;
                    break;
                }

                int nameLen = val[cPos..].IndexOf((byte)0);
                if (nameLen <= 0 || nameLen > 255)
                    return Fail("EXR_INVALID_CHANNELS: Invalid channel name in chlist.", out error);

                int nameStart = cPos;
                cPos += nameLen + 1;
                if (16 > val.Length - cPos)
                    return Fail("EXR_INVALID_CHANNELS: Truncated channel descriptor in chlist.", out error);

                int pxTypeRaw = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(cPos, 4));
                if (pxTypeRaw is < 0 or > 2)
                    return Fail($"EXR_UNSUPPORTED_PIXEL_TYPE: Unsupported OpenEXR pixel type {pxTypeRaw}.", out error);

                // cPos + 4 = pLinear (1 byte), cPos + 5..7 = reserved (3 bytes)
                int xSampling = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(cPos + 8, 4));
                int ySampling = BinaryPrimitives.ReadInt32LittleEndian(val.Slice(cPos + 12, 4));
                cPos += 16;

                if (xSampling != 1 || ySampling != 1)
                    return Fail($"EXR_UNSUPPORTED_SAMPLING: Subsampled OpenEXR channels ({xSampling}x{ySampling}) are not supported.", out error);

                var pxType = (ExrPixelType)pxTypeRaw;
                int pxSize = pxType == ExrPixelType.Half ? 2 : 4;

                if (count > 0 && val.Slice(prevNameStart, prevNameLen).SequenceCompareTo(val.Slice(nameStart, nameLen)) > 0)
                    outOfOrder = true;

                prevNameStart = nameStart;
                prevNameLen = nameLen;

                if (count == entries.Length)
                {
                    if (count >= 1024)
                        return Fail("EXR_INVALID_CHANNELS: Too many channels in chlist.", out error);
                    int newLen = entries.Length * 2;
                    RawChannelEntry[] grown = ArrayPool<RawChannelEntry>.Shared.Rent(newLen);
                    entries[..count].CopyTo(grown);
                    if (rentedEntries is not null)
                        ArrayPool<RawChannelEntry>.Shared.Return(rentedEntries);
                    rentedEntries = grown;
                    entries = grown;
                }

                entries[count++] = new RawChannelEntry
                {
                    NameStart = nameStart,
                    NameLen = nameLen,
                    PixelType = pxType,
                    PixelSize = pxSize
                };
            }

            if (!endTerminated)
                return Fail("EXR_INVALID_CHANNELS: Missing terminating null byte in chlist.", out error);

            if (count == 0)
                return Fail("EXR_INVALID_CHANNELS: OpenEXR chlist contains no channels.", out error);

            if (outOfOrder)
            {
                // Insertion sort by ordinal byte order so scanline planar offsets match OpenEXR spec.
                for (int i = 1; i < count; i++)
                {
                    RawChannelEntry key = entries[i];
                    ReadOnlySpan<byte> keyName = val.Slice(key.NameStart, key.NameLen);
                    int j = i - 1;
                    while (j >= 0 && val.Slice(entries[j].NameStart, entries[j].NameLen).SequenceCompareTo(keyName) > 0)
                    {
                        entries[j + 1] = entries[j];
                        j--;
                    }
                    entries[j + 1] = key;
                }
            }

            long offsetAcc = 0;
            bool hasFloat = false;
            bool hasUint = false;

            for (int i = 0; i < count; i++)
            {
                ref readonly RawChannelEntry entry = ref entries[i];
                if (offsetAcc + entry.PixelSize > int.MaxValue)
                    return Fail("EXR_INVALID_CHANNELS: Channel byte size overflows.", out error);

                var slot = new ExrChannelSlot(entry.PixelType, (int)offsetAcc, entry.PixelSize);
                offsetAcc += entry.PixelSize;

                if (i == 0) chFirst = slot;
                if (entry.PixelType == ExrPixelType.Float) hasFloat = true;
                else if (entry.PixelType == ExrPixelType.Uint) hasUint = true;

                if (entry.NameLen == 1)
                {
                    switch (val[entry.NameStart])
                    {
                        case (byte)'R': chR = slot; break;
                        case (byte)'G': chG = slot; break;
                        case (byte)'B': chB = slot; break;
                        case (byte)'A': chA = slot; break;
                        case (byte)'Y': chY = slot; break;
                    }
                }
            }

            maxType = hasFloat ? ExrPixelType.Float : (hasUint ? ExrPixelType.Uint : ExrPixelType.Half);
            bytesPerPixel = (int)offsetAcc;
            sawAny = true;
            return true;
        }
        finally
        {
            if (rentedEntries is not null)
                ArrayPool<RawChannelEntry>.Shared.Return(rentedEntries);
        }
    }

    private static bool Fail(string message, [NotNullWhen(false)] out string? error)
    {
        error = message;
        return false;
    }
}

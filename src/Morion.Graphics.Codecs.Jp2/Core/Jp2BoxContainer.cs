using System.Buffers.Binary;

namespace Morion.Graphics.Codecs.Jp2.Core;

/// <summary>ISO/IEC 15444-1 JP2 容器中繼資訊。</summary>
internal readonly record struct Jp2BoxMetadata(
    bool IsContainer,
    int Width,
    int Height,
    int NumComponents,
    int BitDepth,
    bool HasAlpha,
    uint EnumColorSpace);

/// <summary>
/// ISO/IEC 15444-1 JP2 檔案格式容器解析與封裝器（支援 <c>jP  </c>、<c>ftyp</c>、<c>jp2h</c>/<c>ihdr</c>/<c>colr</c>/<c>cdef</c>、<c>jp2c</c> 與原始 <c>.j2k</c> 直通）。
/// </summary>
internal static class Jp2BoxContainer
{
    private static ReadOnlySpan<byte> SignatureBox => [0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];

    public const uint EnumSrgb = 16;
    public const uint EnumGreyscale = 17;

    /// <summary>判斷是否為 <c>.jp2</c> 容器簽章。</summary>
    public static bool IsJp2Container(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && data[..12].SequenceEqual(SignatureBox);

    /// <summary>判斷是否為原始 <c>.j2k</c> codestream（<c>SOC</c> + <c>SIZ</c>）。</summary>
    public static bool IsJ2kCodestream(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0xFF && data[1] == 0x4F && data[2] == 0xFF && data[3] == 0x51;

    /// <summary>從 <c>.jp2</c> 容器或原始 <c>.j2k</c> 位元流擷取連續 codestream 切片。</summary>
    public static bool TryExtractCodestream(
        ReadOnlySpan<byte> data,
        out ReadOnlySpan<byte> codestream,
        out Jp2BoxMetadata metadata,
        out string? error)
    {
        codestream = default;
        metadata = default;
        if (IsJ2kCodestream(data))
        {
            codestream = data;
            metadata = new Jp2BoxMetadata(false, 0, 0, 0, 0, false, 0);
            error = null;
            return true;
        }

        if (!IsJp2Container(data))
        {
            error = "JP2_INVALID_SIGNATURE: Input is neither a valid .jp2 container nor a raw .j2k codestream.";
            return false;
        }

        int pos = 12;
        int width = 0, height = 0, numComp = 0, bitDepth = 0;
        bool hasAlpha = false, foundJp2c = false;
        uint enumCs = 0;

        while (pos <= data.Length - 8)
        {
            if (!TryReadBoxBounds(data, pos, out ReadOnlySpan<byte> boxType, out int payloadStart, out int boxEnd, out error))
                return false;

            ReadOnlySpan<byte> payload = data.Slice(payloadStart, boxEnd - payloadStart);
            if (boxType.SequenceEqual("jp2h"u8))
            {
                ParseJp2h(payload, ref width, ref height, ref numComp, ref bitDepth, ref hasAlpha, ref enumCs);
            }
            else if (boxType.SequenceEqual("jp2c"u8))
            {
                if (!IsJ2kCodestream(payload))
                {
                    error = "JP2_INVALID_CODESTREAM: jp2c box does not begin with SOC/SIZ markers.";
                    return false;
                }
                codestream = payload;
                foundJp2c = true;
                break;
            }

            pos = boxEnd;
        }

        if (!foundJp2c)
        {
            error = "JP2_MISSING_CODESTREAM: Container does not contain a jp2c codestream box.";
            return false;
        }

        metadata = new Jp2BoxMetadata(true, width, height, numComp, bitDepth, hasAlpha, enumCs);
        error = null;
        return true;
    }

    /// <summary>將 J2K codestream 封裝為符合 ISO/IEC 15444-1 規格之 <c>.jp2</c> 容器位元組。</summary>
    public static byte[] WrapCodestream(
        ReadOnlySpan<byte> codestream,
        int width,
        int height,
        int numComponents,
        int bitDepth)
    {
        int totalLen = ComputeWrappedLength(codestream.Length, numComponents);
        byte[] result = GC.AllocateUninitializedArray<byte>(totalLen);
        TryWrapCodestreamInto(codestream, width, height, numComponents, bitDepth, result, out _);
        return result;
    }

    /// <summary>計算封裝為 <c>.jp2</c> 容器後的總位元組長度。</summary>
    public static int ComputeWrappedLength(int codestreamLength, int numComponents)
    {
        bool writeCdef = numComponents is 2 or 4;
        int cdefLen = writeCdef ? 8 + 2 + (numComponents * 6) : 0;
        int jp2hLen = 8 + 22 + 15 + cdefLen;
        return 12 + 20 + jp2hLen + 8 + codestreamLength;
    }

    /// <summary>將 J2K codestream 零額外配置封裝進呼叫端緩衝區。</summary>
    public static bool TryWrapCodestreamInto(
        ReadOnlySpan<byte> codestream,
        int width,
        int height,
        int numComponents,
        int bitDepth,
        Span<byte> destination,
        out int bytesWritten)
    {
        int needed = ComputeWrappedLength(codestream.Length, numComponents);
        if (destination.Length < needed)
        {
            bytesWritten = 0;
            return false;
        }

        int pos = 0;
        // 1. jP   signature box (12 bytes)
        SignatureBox.CopyTo(destination.Slice(pos, 12));
        pos += 12;

        // 2. ftyp box (20 bytes)
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos, 4), 20u);
        "ftypjp2 "u8.CopyTo(destination.Slice(pos + 4, 8));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos + 12, 4), 0u);
        "jp2 "u8.CopyTo(destination.Slice(pos + 16, 4));
        pos += 20;

        // 3. jp2h superbox
        bool writeCdef = numComponents is 2 or 4;
        int cdefLen = writeCdef ? 8 + 2 + (numComponents * 6) : 0;
        int jp2hLen = 8 + 22 + 15 + cdefLen;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos, 4), (uint)jp2hLen);
        "jp2h"u8.CopyTo(destination.Slice(pos + 4, 4));
        pos += 8;

        // 3a. ihdr box (22 bytes)
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos, 4), 22u);
        "ihdr"u8.CopyTo(destination.Slice(pos + 4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos + 8, 4), (uint)height);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos + 12, 4), (uint)width);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(pos + 16, 2), (ushort)numComponents);
        destination[pos + 18] = (byte)(bitDepth - 1);
        destination[pos + 19] = 7; // compression type = 7 (JP2)
        destination[pos + 20] = 0; // colorspace known
        destination[pos + 21] = 0; // no IPR
        pos += 22;

        // 3b. colr box (15 bytes)
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos, 4), 15u);
        "colr"u8.CopyTo(destination.Slice(pos + 4, 4));
        destination[pos + 8] = 1; // METH = enumerated colorspace
        destination[pos + 9] = 0;
        destination[pos + 10] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos + 11, 4), numComponents <= 2 ? EnumGreyscale : EnumSrgb);
        pos += 15;

        // 3c. Optional cdef box for alpha-bearing images
        if (writeCdef)
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos, 4), (uint)cdefLen);
            "cdef"u8.CopyTo(destination.Slice(pos + 4, 4));
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(pos + 8, 2), (ushort)numComponents);
            int cOff = pos + 10;
            for (int c = 0; c < numComponents; c++, cOff += 6)
            {
                bool isAlpha = c == numComponents - 1;
                BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cOff, 2), (ushort)c);
                BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cOff + 2, 2), isAlpha ? (ushort)1 : (ushort)0);
                BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cOff + 4, 2), isAlpha ? (ushort)0 : (ushort)(c + 1));
            }
            pos += cdefLen;
        }

        // 4. jp2c box
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(pos, 4), (uint)(8 + codestream.Length));
        "jp2c"u8.CopyTo(destination.Slice(pos + 4, 4));
        codestream.CopyTo(destination.Slice(pos + 8, codestream.Length));
        pos += 8 + codestream.Length;

        bytesWritten = pos;
        return true;
    }

    private static void ParseJp2h(
        ReadOnlySpan<byte> payload,
        ref int width,
        ref int height,
        ref int numComp,
        ref int bitDepth,
        ref bool hasAlpha,
        ref uint enumCs)
    {
        int pos = 0;
        while (pos <= payload.Length - 8)
        {
            if (!TryReadBoxBounds(payload, pos, out ReadOnlySpan<byte> type, out int start, out int end, out _))
                break;

            ReadOnlySpan<byte> sub = payload.Slice(start, end - start);
            if (type.SequenceEqual("ihdr"u8) && sub.Length >= 14)
            {
                uint h = BinaryPrimitives.ReadUInt32BigEndian(sub[..4]);
                uint w = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(4, 4));
                ushort nc = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
                byte bpc = sub[10];
                if (w > 0 && h > 0 && w <= int.MaxValue && h <= int.MaxValue && nc > 0 && bpc != 0xFF)
                {
                    width = (int)w;
                    height = (int)h;
                    numComp = nc;
                    bitDepth = (bpc & 0x7F) + 1;
                }
            }
            else if (type.SequenceEqual("colr"u8) && sub.Length >= 7 && sub[0] == 1)
            {
                enumCs = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(3, 4));
            }
            else if (type.SequenceEqual("cdef"u8) && sub.Length >= 2)
            {
                ushort n = BinaryPrimitives.ReadUInt16BigEndian(sub[..2]);
                int off = 2;
                for (int i = 0; i < n && off <= sub.Length - 6; i++, off += 6)
                {
                    if (BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(off + 2, 2)) == 1)
                        hasAlpha = true;
                }
            }

            pos = end;
        }
    }

    private static bool TryReadBoxBounds(
        ReadOnlySpan<byte> data,
        int pos,
        out ReadOnlySpan<byte> boxType,
        out int payloadStart,
        out int boxEnd,
        out string? error)
    {
        boxType = default;
        payloadStart = 0;
        boxEnd = 0;
        if (pos < 0 || pos > data.Length - 8)
        {
            error = "JP2_TRUNCATED_BOX: Box header truncated.";
            return false;
        }

        uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        boxType = data.Slice(pos + 4, 4);
        if (len == 0)
        {
            payloadStart = pos + 8;
            boxEnd = data.Length;
        }
        else if (len == 1)
        {
            if (pos > data.Length - 16)
            {
                error = "JP2_TRUNCATED_BOX: Extended box length truncated.";
                return false;
            }
            ulong extLen = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
            if (extLen < 16 || extLen > (ulong)(data.Length - pos))
            {
                error = "JP2_INVALID_BOX_LENGTH: Extended box length out of bounds.";
                return false;
            }
            payloadStart = pos + 16;
            boxEnd = pos + (int)extLen;
        }
        else if (len >= 8 && len <= (uint)(data.Length - pos))
        {
            payloadStart = pos + 8;
            boxEnd = pos + (int)len;
        }
        else
        {
            error = "JP2_INVALID_BOX_LENGTH: Box length out of bounds.";
            return false;
        }

        error = null;
        return true;
    }
}

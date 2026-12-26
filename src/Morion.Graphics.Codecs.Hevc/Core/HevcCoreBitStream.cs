using System.Buffers.Binary;

namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>HEVC NAL 單元（不含起始碼或長度前綴）。</summary>
internal readonly record struct HevcNalUnit(int NalType, int LayerId, int TemporalIdPlus1, int Offset, int Length);

/// <summary>ISO/IEC 14496-15 §8.3.3.1 <c>HEVCDecoderConfigurationRecord</c>（<c>hvcC</c>）。</summary>
internal sealed class HevcConfigurationRecord
{
    public int GeneralProfileIdc { get; init; }
    public int GeneralLevelIdc { get; init; }
    public int ChromaFormat { get; init; } = 1;
    public int BitDepthLuma { get; init; } = 8;
    public int BitDepthChroma { get; init; } = 8;
    public int LengthSize { get; init; } = 4;
    public List<byte[]> Vps { get; } = [];
    public List<byte[]> Sps { get; } = [];
    public List<byte[]> Pps { get; } = [];
}

/// <summary>
/// ITU-T H.265 位元流基礎工具：RBSP 防競爭位元組還原／插入、Annex-B 與長度前綴 NALU 切分、
/// <c>hvcC</c> 解析與建構。完全獨立於 <c>Morion.Graphics</c> 內部 HEVC 檔案。
/// </summary>
internal static class HevcCoreBitStream
{
    public const int NalTrailN = 0;
    public const int NalTrailR = 1;
    public const int NalTsaN = 2;
    public const int NalTsaR = 3;
    public const int NalStsaN = 4;
    public const int NalStsaR = 5;
    public const int NalRadlN = 6;
    public const int NalRadlR = 7;
    public const int NalRaslN = 8;
    public const int NalRaslR = 9;
    public const int NalBlaWLp = 16;
    public const int NalBlaWRadl = 17;
    public const int NalBlaNLp = 18;
    public const int NalIdrWRadl = 19;
    public const int NalIdrNLp = 20;
    public const int NalCraNut = 21;
    public const int NalVps = 32;
    public const int NalSps = 33;
    public const int NalPps = 34;
    public const int NalAud = 35;
    public const int NalEos = 36;
    public const int NalEob = 37;
    public const int NalFd = 38;
    public const int NalPrefixSei = 39;
    public const int NalSuffixSei = 40;

    public static bool IsVclNal(int nalType) => nalType >= 0 && nalType <= 31;

    public static bool IsIdrNal(int nalType) => nalType is NalIdrWRadl or NalIdrNLp;

    public static bool IsIrapNal(int nalType) => nalType >= 16 && nalType <= 23;

    public static bool IsBlaNal(int nalType) => nalType is NalBlaWLp or NalBlaWRadl or NalBlaNLp;

    public static bool IsRadlNal(int nalType) => nalType is NalRadlN or NalRadlR;

    public static bool IsRaslNal(int nalType) => nalType is NalRaslN or NalRaslR;

    public static bool IsSubLayerNonReference(int nalType) =>
        nalType is NalTrailN or NalTsaN or NalStsaN or NalRadlN or NalRaslN or 10 or 12 or 14;

    public static byte[] UnescapeRbsp(ReadOnlySpan<byte> payload)
    {
        byte[] dst = new byte[payload.Length];
        int outLen = UnescapeRbspInto(payload, dst);
        return outLen == dst.Length ? dst : dst[..outLen];
    }

    public static int UnescapeRbspInto(ReadOnlySpan<byte> payload, Span<byte> dst)
    {
        int zeros = 0;
        int outPos = 0;
        for (int i = 0; i < payload.Length && outPos < dst.Length; i++)
        {
            byte b = payload[i];
            if (zeros >= 2 && b == 0x03)
            {
                zeros = 0;
                continue;
            }
            dst[outPos++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return outPos;
    }

    public static byte[] EscapeRbsp(ReadOnlySpan<byte> rbsp)
    {
        var list = new List<byte>(rbsp.Length + 16);
        int zeros = 0;
        for (int i = 0; i < rbsp.Length; i++)
        {
            byte b = rbsp[i];
            if (zeros >= 2 && b <= 0x03)
            {
                list.Add(0x03);
                zeros = 0;
            }
            list.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return [.. list];
    }

    public static byte[] WrapNal(int nalType, ReadOnlySpan<byte> rbsp, int layerId = 0, int temporalIdPlus1 = 1)
    {
        byte[] escaped = EscapeRbsp(rbsp);
        byte[] nal = new byte[2 + escaped.Length];
        nal[0] = (byte)(((nalType & 0x3F) << 1) | ((layerId >> 5) & 1));
        nal[1] = (byte)(((layerId & 0x1F) << 3) | (temporalIdPlus1 & 0x07));
        escaped.CopyTo(nal.AsSpan(2));
        return nal;
    }

    public static int WrapNalInto(int nalType, ReadOnlySpan<byte> rbsp, Span<byte> dst, int layerId = 0, int temporalIdPlus1 = 1)
    {
        dst[0] = (byte)(((nalType & 0x3F) << 1) | ((layerId >> 5) & 1));
        dst[1] = (byte)(((layerId & 0x1F) << 3) | (temporalIdPlus1 & 0x07));
        int pos = 2;
        int zeros = 0;
        for (int i = 0; i < rbsp.Length; i++)
        {
            byte b = rbsp[i];
            if (zeros >= 2 && b <= 0x03)
            {
                dst[pos++] = 0x03;
                zeros = 0;
            }
            dst[pos++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return pos;
    }

    /// <summary>單趟零暫存封裝 4-byte 長度前綴 + 2-byte NAL 標頭 + 兩段 RBSP 防競爭跳脫至單一池化陣列。</summary>
    public static int WriteLengthPrefixedEscapedNal(
        int nalType, ReadOnlySpan<byte> rbsp1, ReadOnlySpan<byte> rbsp2, out byte[] rentedDst,
        int layerId = 0, int temporalIdPlus1 = 1)
    {
        int maxEscaped = 6 + rbsp1.Length + rbsp2.Length + ((rbsp1.Length + rbsp2.Length) / 2) + 8;
        rentedDst = System.Buffers.ArrayPool<byte>.Shared.Rent(maxEscaped);
        rentedDst[4] = (byte)(((nalType & 0x3F) << 1) | ((layerId >> 5) & 1));
        rentedDst[5] = (byte)(((layerId & 0x1F) << 3) | (temporalIdPlus1 & 0x07));
        int pos = 6;
        int zeros = 0;
        for (int i = 0; i < rbsp1.Length; i++)
        {
            byte b = rbsp1[i];
            if (zeros >= 2 && b <= 0x03) { rentedDst[pos++] = 0x03; zeros = 0; }
            rentedDst[pos++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        for (int i = 0; i < rbsp2.Length; i++)
        {
            byte b = rbsp2[i];
            if (zeros >= 2 && b <= 0x03) { rentedDst[pos++] = 0x03; zeros = 0; }
            rentedDst[pos++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        BinaryPrimitives.WriteUInt32BigEndian(rentedDst.AsSpan(0, 4), (uint)(pos - 4));
        return pos;
    }

    public static byte[] ToLengthPrefixed(ReadOnlySpan<byte> nal)
    {
        byte[] outBuf = new byte[4 + nal.Length];
        BinaryPrimitives.WriteUInt32BigEndian(outBuf, (uint)nal.Length);
        nal.CopyTo(outBuf.AsSpan(4));
        return outBuf;
    }

    public static int ResolveLengthSize(ReadOnlySpan<byte> hvcC) =>
        hvcC.Length >= 22 ? (hvcC[21] & 0x03) + 1 : 4;

    public static bool TryParseHvcC(ReadOnlySpan<byte> hvcC, out HevcConfigurationRecord? record)
    {
        record = null;
        if (hvcC.Length < 23 || hvcC[0] != 1)
            return false;

        int profileIdc = hvcC[1] & 0x1F;
        int levelIdc = hvcC[12];
        int chroma = hvcC[16] & 0x03;
        int bdLuma = (hvcC[17] & 0x07) + 8;
        int bdChroma = (hvcC[18] & 0x07) + 8;
        int lengthSize = (hvcC[21] & 0x03) + 1;

        var rec = new HevcConfigurationRecord
        {
            GeneralProfileIdc = profileIdc,
            GeneralLevelIdc = levelIdc,
            ChromaFormat = chroma,
            BitDepthLuma = bdLuma,
            BitDepthChroma = bdChroma,
            LengthSize = lengthSize
        };

        int arrays = hvcC[22];
        int pos = 23;
        for (int a = 0; a < arrays; a++)
        {
            if (pos + 3 > hvcC.Length) return false;
            int nalType = hvcC[pos] & 0x3F;
            int count = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos + 1, 2));
            pos += 3;
            for (int i = 0; i < count; i++)
            {
                if (pos + 2 > hvcC.Length) return false;
                int len = BinaryPrimitives.ReadUInt16BigEndian(hvcC.Slice(pos, 2));
                pos += 2;
                if (len < 2 || pos + len > hvcC.Length) return false;
                byte[] nalu = hvcC.Slice(pos, len).ToArray();
                pos += len;
                if (nalType == NalVps) rec.Vps.Add(nalu);
                else if (nalType == NalSps) rec.Sps.Add(nalu);
                else if (nalType == NalPps) rec.Pps.Add(nalu);
            }
        }

        record = rec;
        return true;
    }

    public static byte[] BuildHvcC(
        byte[] vps,
        byte[] sps,
        byte[] pps,
        int profileIdc,
        int profileCompatFlags,
        int levelIdc,
        int chromaFormat,
        int bitDepthLuma,
        int bitDepthChroma,
        int lengthSizeMinus1 = 3,
        int constraintBytesLo = 0,
        byte generalConstraint0 = 0x90)
    {
        using var ms = new MemoryStream(64 + vps.Length + sps.Length + pps.Length);
        ms.WriteByte(1); // configurationVersion
        ms.WriteByte((byte)(profileIdc & 0x1F)); // general_profile_space=0, tier=0, profile_idc
        ms.WriteByte((byte)((profileCompatFlags >> 24) & 0xFF));
        ms.WriteByte((byte)((profileCompatFlags >> 16) & 0xFF));
        ms.WriteByte((byte)((profileCompatFlags >> 8) & 0xFF));
        ms.WriteByte((byte)(profileCompatFlags & 0xFF));
        ms.WriteByte(generalConstraint0);
        ms.WriteByte((byte)((constraintBytesLo >> 24) & 0xFF));
        ms.WriteByte((byte)((constraintBytesLo >> 16) & 0xFF));
        ms.WriteByte((byte)((constraintBytesLo >> 8) & 0xFF));
        ms.WriteByte((byte)(constraintBytesLo & 0xFF));
        ms.WriteByte(0);
        ms.WriteByte((byte)(levelIdc & 0xFF));
        ms.WriteByte(0xF0); // min_spatial_segmentation_idc
        ms.WriteByte(0x00);
        ms.WriteByte(0xFC); // parallelismType = 0
        ms.WriteByte((byte)(0xFC | (chromaFormat & 0x03)));
        ms.WriteByte((byte)(0xF8 | ((bitDepthLuma - 8) & 0x07)));
        ms.WriteByte((byte)(0xF8 | ((bitDepthChroma - 8) & 0x07)));
        ms.WriteByte(0x00); // avgFrameRate
        ms.WriteByte(0x00);
        // constantFrameRate(2)=0, numTemporalLayers(3)=1, temporalIdNested(1)=1, lengthSizeMinusOne(2)
        ms.WriteByte((byte)(0x0C | (lengthSizeMinus1 & 0x03)));
        ms.WriteByte(3); // numOfArrays

        WriteArray(ms, NalVps, vps);
        WriteArray(ms, NalSps, sps);
        WriteArray(ms, NalPps, pps);
        return ms.ToArray();

        static void WriteArray(MemoryStream s, int nalType, byte[] nalu)
        {
            s.WriteByte((byte)(0x80 | (nalType & 0x3F))); // array_completeness=1
            s.WriteByte(0);
            s.WriteByte(1);
            s.WriteByte((byte)((nalu.Length >> 8) & 0xFF));
            s.WriteByte((byte)(nalu.Length & 0xFF));
            s.Write(nalu);
        }
    }

    public static int BuildHvcCInto(
        Span<byte> dst,
        ReadOnlySpan<byte> vps, ReadOnlySpan<byte> sps, ReadOnlySpan<byte> pps,
        int profileIdc, int profileCompatFlags, int levelIdc,
        int chromaFormat, int bitDepthLuma, int bitDepthChroma,
        int lengthSizeMinus1 = 3, int constraintBytesLo = 0, byte generalConstraint0 = 0x90)
    {
        int p = 0;
        dst[p++] = 1;
        dst[p++] = (byte)(profileIdc & 0x1F);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(p, 4), (uint)profileCompatFlags); p += 4;
        dst[p++] = generalConstraint0;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(p, 4), (uint)constraintBytesLo); p += 4;
        dst[p++] = 0;
        dst[p++] = (byte)(levelIdc & 0xFF);
        dst[p++] = 0xF0; dst[p++] = 0x00; dst[p++] = 0xFC;
        dst[p++] = (byte)(0xFC | (chromaFormat & 0x03));
        dst[p++] = (byte)(0xF8 | ((bitDepthLuma - 8) & 0x07));
        dst[p++] = (byte)(0xF8 | ((bitDepthChroma - 8) & 0x07));
        dst[p++] = 0x00; dst[p++] = 0x00;
        dst[p++] = (byte)(0x0C | (lengthSizeMinus1 & 0x03));
        dst[p++] = 3;
        WriteNaluEntry(dst, ref p, NalVps, vps);
        WriteNaluEntry(dst, ref p, NalSps, sps);
        WriteNaluEntry(dst, ref p, NalPps, pps);
        return p;

        static void WriteNaluEntry(Span<byte> d, ref int pos, int nalType, ReadOnlySpan<byte> nalu)
        {
            d[pos++] = (byte)(0x80 | (nalType & 0x3F));
            d[pos++] = 0; d[pos++] = 1;
            d[pos++] = (byte)((nalu.Length >> 8) & 0xFF);
            d[pos++] = (byte)(nalu.Length & 0xFF);
            nalu.CopyTo(d.Slice(pos));
            pos += nalu.Length;
        }
    }

    public static List<HevcNalUnit> SplitNalUnits(ReadOnlySpan<byte> data, int lengthSize, bool preferLengthPrefixed = false)
    {
        var list = new List<HevcNalUnit>();
        SplitNalUnitsInto(data, lengthSize, preferLengthPrefixed, list);
        return list;
    }

    public static void SplitNalUnitsInto(ReadOnlySpan<byte> data, int lengthSize, bool preferLengthPrefixed, List<HevcNalUnit> list)
    {
        list.Clear();
        if (data.Length < 3) return;

        int ls = Math.Clamp(lengthSize, 1, 4);
        if (preferLengthPrefixed || CanParseAsLengthPrefixed(data, ls))
        {
            SplitLengthPrefixed(data, ls, list);
            if (list.Count > 0) return;
        }

        if (LooksLikeAnnexB(data))
            SplitAnnexB(data, list);
        else
            SplitLengthPrefixed(data, ls, list);
    }

    private static bool CanParseAsLengthPrefixed(ReadOnlySpan<byte> data, int lengthSize)
    {
        int pos = 0;
        int total = data.Length;
        int count = 0;
        while (pos + lengthSize <= total)
        {
            int nalLen = lengthSize switch
            {
                1 => data[pos],
                2 => BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)),
                3 => (data[pos] << 16) | (data[pos + 1] << 8) | data[pos + 2],
                _ => (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4))
            };
            pos += lengthSize;
            if (nalLen < 2 || nalLen > total - pos) return false;
            if ((data[pos] & 0x80) != 0 || (data[pos + 1] & 0x07) == 0) return false;
            pos += nalLen;
            count++;
        }
        return count > 0 && pos == total;
    }

    private static bool LooksLikeAnnexB(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1)
            return true;
        if (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1)
            return true;
        return false;
    }

    private static void SplitAnnexB(ReadOnlySpan<byte> data, List<HevcNalUnit> list)
    {
        int i = 0;
        int len = data.Length;
        while (i < len)
        {
            int startCodePos = FindStartCode(data, i, out int scLen);
            if (startCodePos < 0) break;
            int nalStart = startCodePos + scLen;
            int nextSc = FindStartCode(data, nalStart, out _);
            int nalEnd = nextSc < 0 ? len : nextSc;
            while (nalEnd > nalStart && data[nalEnd - 1] == 0)
                nalEnd--;
            if (nalEnd - nalStart >= 2)
                AddNal(data, nalStart, nalEnd - nalStart, list);
            if (nextSc < 0) break;
            i = nextSc;
        }
    }

    private static int FindStartCode(ReadOnlySpan<byte> data, int offset, out int scLen)
    {
        int len = data.Length;
        for (int i = offset; i + 2 < len; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1) { scLen = 3; return i; }
                if (i + 3 < len && data[i + 2] == 0 && data[i + 3] == 1) { scLen = 4; return i; }
            }
        }
        scLen = 0;
        return -1;
    }

    private static void SplitLengthPrefixed(ReadOnlySpan<byte> data, int lengthSize, List<HevcNalUnit> list)
    {
        int pos = 0;
        int total = data.Length;
        while (pos + lengthSize <= total)
        {
            int nalLen = lengthSize switch
            {
                1 => data[pos],
                2 => BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)),
                3 => (data[pos] << 16) | (data[pos + 1] << 8) | data[pos + 2],
                _ => (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4))
            };
            pos += lengthSize;
            if (nalLen < 2 || nalLen > total - pos)
                break;
            AddNal(data, pos, nalLen, list);
            pos += nalLen;
        }
    }

    private static void AddNal(ReadOnlySpan<byte> data, int offset, int length, List<HevcNalUnit> list)
    {
        byte b0 = data[offset];
        byte b1 = data[offset + 1];
        if ((b0 & 0x80) != 0) return; // forbidden_zero_bit
        int nalType = (b0 >> 1) & 0x3F;
        int layerId = ((b0 & 1) << 5) | ((b1 >> 3) & 0x1F);
        int tidPlus1 = b1 & 0x07;
        if (tidPlus1 == 0) return;
        list.Add(new HevcNalUnit(nalType, layerId, tidPlus1, offset, length));
    }

    public static bool TryReadNalHeader(ReadOnlySpan<byte> nal, out int nalType, out int layerId, out int tidPlus1)
    {
        nalType = layerId = tidPlus1 = 0;
        if (nal.Length < 2) return false;
        if ((nal[0] & 0x80) != 0) return false;
        nalType = (nal[0] >> 1) & 0x3F;
        layerId = ((nal[0] & 1) << 5) | ((nal[1] >> 3) & 0x1F);
        tidPlus1 = nal[1] & 0x07;
        return tidPlus1 > 0;
    }
}

/// <summary>ITU-T H.265 RBSP 位元讀取器（支援 <c>u(n)</c>、<c>ue(v)</c>、<c>se(v)</c>）。</summary>
internal ref struct HevcBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bitPos;

    public HevcBitReader(ReadOnlySpan<byte> rbsp)
    {
        _data = rbsp;
        _bitPos = 0;
    }

    public readonly int BitPosition => _bitPos;
    public readonly int TotalBits => _data.Length * 8;
    public readonly int BitsRemaining => (_data.Length * 8) - _bitPos;

    public void SkipBits(int count) => _bitPos += count;

    public uint ReadBit()
    {
        int idx = _bitPos >> 3;
        uint b = idx < _data.Length ? (uint)((_data[idx] >> (7 - (_bitPos & 7))) & 1) : 0u;
        _bitPos++;
        return b;
    }

    public bool ReadFlag() => ReadBit() != 0;

    public uint ReadBits(int count)
    {
        uint v = 0;
        for (int i = 0; i < count; i++)
            v = (v << 1) | ReadBit();
        return v;
    }

    public uint PeekBits(int count)
    {
        int saved = _bitPos;
        uint v = ReadBits(count);
        _bitPos = saved;
        return v;
    }

    public int ReadUe()
    {
        int zeros = 0;
        while (ReadBit() == 0 && zeros < 32)
            zeros++;
        if (zeros == 0) return 0;
        if (zeros >= 31) return 0;
        return ((1 << zeros) - 1) + (int)ReadBits(zeros);
    }

    public int ReadSe()
    {
        int code = ReadUe();
        int mag = (code + 1) >> 1;
        return (code & 1) != 0 ? mag : -mag;
    }

    public void ByteAlign()
    {
        int r = _bitPos & 7;
        if (r != 0) _bitPos += 8 - r;
    }

    public void ReadByteAlignment()
    {
        _ = ReadBit(); // alignment_bit_equal_to_one
        ByteAlign();
    }
}

/// <summary>ITU-T H.265 RBSP 位元寫入器。</summary>
internal sealed class HevcBitWriter
{
    private readonly List<byte> _bytes = [];
    private byte _cur;
    private int _bits;

    public int BitLength => (_bytes.Count * 8) + _bits;

    public void WriteBit(int bit)
    {
        _cur = (byte)((_cur << 1) | (bit & 1));
        if (++_bits == 8)
        {
            _bytes.Add(_cur);
            _cur = 0;
            _bits = 0;
        }
    }

    public void WriteBits(uint value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            WriteBit((int)((value >> i) & 1));
    }

    public void WriteBits(int value, int count) => WriteBits((uint)value, count);

    public void WriteUe(int value)
    {
        uint code = (uint)(value + 1);
        int len = 32 - System.Numerics.BitOperations.LeadingZeroCount(code);
        for (int i = 0; i < len - 1; i++) WriteBit(0);
        WriteBits(code, len);
    }

    public void WriteSe(int value)
    {
        int code = value > 0 ? (value * 2) - 1 : -value * 2;
        WriteUe(code);
    }

    public void WriteRbspTrailingBits()
    {
        WriteBit(1);
        while (_bits != 0) WriteBit(0);
    }

    public void ByteAlignZero()
    {
        while (_bits != 0) WriteBit(0);
    }

    public void WriteRawBytes(ReadOnlySpan<byte> data)
    {
        ByteAlignZero();
        for (int i = 0; i < data.Length; i++)
            _bytes.Add(data[i]);
    }

    public void Reset()
    {
        _bytes.Clear();
        _cur = 0;
        _bits = 0;
    }

    public int CopyToSpan(Span<byte> dst)
    {
        int count = _bytes.Count;
        for (int i = 0; i < count; i++)
            dst[i] = _bytes[i];
        if (_bits != 0)
        {
            dst[count] = (byte)(_cur << (8 - _bits));
            return count + 1;
        }
        return count;
    }

    public byte[] ToArray()
    {
        if (_bits != 0)
        {
            byte last = (byte)(_cur << (8 - _bits));
            byte[] res = new byte[_bytes.Count + 1];
            _bytes.CopyTo(res);
            res[^1] = last;
            return res;
        }
        return [.. _bytes];
    }
}

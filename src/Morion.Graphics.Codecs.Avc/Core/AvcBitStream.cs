using System.Buffers;
using System.Buffers.Binary;

namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>H.264 NAL 單元切片（不含起始碼或長度前綴）。</summary>
internal readonly record struct AvcNalUnit(int NalRefIdc, int NalUnitType, int Offset, int Length);

/// <summary>ISO/IEC 14496-15 §5.2.4.1.1 <c>AVCDecoderConfigurationRecord</c>（<c>avcC</c>）。</summary>
internal sealed class AvcConfigurationRecord
{
    public byte ConfigurationVersion { get; init; } = 1;
    public byte ProfileIndication { get; init; } = 66;
    public byte ProfileCompatibility { get; init; } = 0xC0;
    public byte LevelIndication { get; init; } = 31;
    public int LengthSize { get; init; } = 4;
    public List<byte[]> Sps { get; } = [];
    public List<byte[]> Pps { get; } = [];
}

/// <summary>
/// ITU-T H.264 位元流基礎工具：RBSP 防競爭位元組（<c>0x00 0x00 0x03</c>）、Annex-B 與 4-byte AVCC 互轉、
/// <c>avcC</c> 解析與建構。全安全純託管實作（零 <c>unsafe</c>、NativeAOT 相容）。
/// </summary>
internal static class AvcBitStream
{
    public const int NalSliceNonIdr = 1;
    public const int NalSliceIdr = 5;
    public const int NalSei = 6;
    public const int NalSps = 7;
    public const int NalPps = 8;
    public const int NalAud = 9;
    public const int NalEndSeq = 10;
    public const int NalEndStream = 11;
    public const int NalFiller = 12;

    /// <summary>將 EBSP 還原為 RBSP（移除 <c>0x00 0x00 0x03</c> 防競爭位元組）。</summary>
    public static byte[] EbspToRbsp(ReadOnlySpan<byte> ebsp)
    {
        if (ebsp.IsEmpty)
            return [];

        byte[] dst = new byte[ebsp.Length];
        int len = EbspToRbspInto(ebsp, dst);
        return len == dst.Length ? dst : dst.AsSpan(0, len).ToArray();
    }

    /// <summary>將 EBSP 零配置還原至目標 RBSP 緩衝並回傳寫入長度。</summary>
    public static int EbspToRbspInto(ReadOnlySpan<byte> ebsp, Span<byte> rbsp)
    {
        int zeros = 0;
        int outLen = 0;
        for (int i = 0; i < ebsp.Length; i++)
        {
            byte b = ebsp[i];
            if (zeros >= 2 && b == 0x03 && i + 1 < ebsp.Length && ebsp[i + 1] <= 0x03)
            {
                zeros = 0;
                continue;
            }
            if (outLen >= rbsp.Length)
                return outLen;
            rbsp[outLen++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return outLen;
    }

    /// <summary>將 RBSP 編碼為 EBSP（在 <c>0x00 0x00 {0x00..0x03}</c> 前插入 <c>0x03</c>）。</summary>
    public static byte[] RbspToEbsp(ReadOnlySpan<byte> rbsp)
    {
        if (rbsp.IsEmpty)
            return [];

        byte[] dst = new byte[rbsp.Length + (rbsp.Length >> 1) + 4];
        int len = RbspToEbspInto(rbsp, dst);
        return dst.AsSpan(0, len).ToArray();
    }

    /// <summary>將 RBSP 編碼至預留足夠容量之 EBSP 緩衝區並回傳實際長度。</summary>
    public static int RbspToEbspInto(ReadOnlySpan<byte> rbsp, Span<byte> ebsp)
    {
        int zeros = 0;
        int outLen = 0;
        for (int i = 0; i < rbsp.Length; i++)
        {
            byte b = rbsp[i];
            if (zeros >= 2 && b <= 0x03)
            {
                if (outLen >= ebsp.Length)
                    return outLen;
                ebsp[outLen++] = 0x03;
                zeros = 0;
            }
            if (outLen >= ebsp.Length)
                return outLen;
            ebsp[outLen++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return outLen;
    }

    /// <summary>判斷資料是否為 Annex-B 起始碼格式。</summary>
    public static bool IsAnnexB(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1)
            return true;
        return data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1;
    }

    /// <summary>依 Annex-B 起始碼切分 NAL 單元。</summary>
    public static void ParseAnnexB(ReadOnlySpan<byte> data, List<AvcNalUnit> output)
    {
        output.Clear();
        int i = 0;
        int n = data.Length;
        while (i < n)
        {
            int start = FindStartCode(data, i, out int scLen);
            if (start < 0)
                break;
            int nalStart = start + scLen;
            int next = FindStartCode(data, nalStart, out _);
            int nalEnd = next < 0 ? n : next;
            while (nalEnd > nalStart && data[nalEnd - 1] == 0)
                nalEnd--;
            if (nalEnd > nalStart)
            {
                byte hdr = data[nalStart];
                output.Add(new AvcNalUnit((hdr >> 5) & 3, hdr & 0x1F, nalStart, nalEnd - nalStart));
            }
            i = next < 0 ? n : next;
        }
    }

    /// <summary>依 AVCC 長度前綴切分 NAL 單元。</summary>
    public static bool TryParseAvcc(ReadOnlySpan<byte> data, int lengthSize, List<AvcNalUnit> output)
    {
        output.Clear();
        if (lengthSize is not (1 or 2 or 4))
            return false;

        int pos = 0;
        while (pos < data.Length)
        {
            if (lengthSize > data.Length - pos)
                return false;

            int nalLen = lengthSize switch
            {
                1 => data[pos],
                2 => BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)),
                _ => ReadInt32BeSafe(data.Slice(pos, 4))
            };
            pos += lengthSize;
            if (nalLen < 0 || nalLen > data.Length - pos)
                return false;

            if (nalLen > 0)
            {
                byte hdr = data[pos];
                output.Add(new AvcNalUnit((hdr >> 5) & 3, hdr & 0x1F, pos, nalLen));
            }
            pos += nalLen;
        }
        return output.Count > 0;
    }

    /// <summary>將單一 Annex-B 位元流轉換為 4-byte 長度前綴 AVCC 格式。</summary>
    public static byte[] AnnexBToAvcc(ReadOnlySpan<byte> annexB)
    {
        var nals = new List<AvcNalUnit>(4);
        ParseAnnexB(annexB, nals);
        if (nals.Count == 0)
            return [];

        long total = 0;
        for (int i = 0; i < nals.Count; i++)
            total += 4L + nals[i].Length;
        if (total > int.MaxValue)
            throw new InvalidOperationException("AVCC packet exceeds maximum supported size.");

        byte[] output = GC.AllocateUninitializedArray<byte>((int)total);
        int pos = 0;
        for (int i = 0; i < nals.Count; i++)
        {
            AvcNalUnit u = nals[i];
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(pos, 4), (uint)u.Length);
            pos += 4;
            annexB.Slice(u.Offset, u.Length).CopyTo(output.AsSpan(pos, u.Length));
            pos += u.Length;
        }
        return output;
    }

    /// <summary>將 4-byte（或 1/2-byte）AVCC 轉換為 Annex-B 位元流。</summary>
    public static byte[] AvccToAnnexB(ReadOnlySpan<byte> avcc, int lengthSize = 4)
    {
        var nals = new List<AvcNalUnit>(4);
        if (!TryParseAvcc(avcc, lengthSize, nals))
            return [];

        long total = 0;
        for (int i = 0; i < nals.Count; i++)
            total += 4L + nals[i].Length;
        if (total > int.MaxValue)
            throw new InvalidOperationException("Annex-B stream exceeds maximum supported size.");

        byte[] output = GC.AllocateUninitializedArray<byte>((int)total);
        int pos = 0;
        for (int i = 0; i < nals.Count; i++)
        {
            AvcNalUnit u = nals[i];
            output[pos++] = 0;
            output[pos++] = 0;
            output[pos++] = 0;
            output[pos++] = 1;
            avcc.Slice(u.Offset, u.Length).CopyTo(output.AsSpan(pos, u.Length));
            pos += u.Length;
        }
        return output;
    }

    /// <summary>建構符合 ISO/IEC 14496-15 §5.2.4.1.1 之原始 <c>avcC</c> payload（不含 8-byte box header）。</summary>
    public static byte[] BuildAvcC(
        ReadOnlySpan<byte> spsNal,
        ReadOnlySpan<byte> ppsNal,
        byte profileIndication = 66,
        byte profileCompatibility = 0xC0,
        byte levelIndication = 31)
    {
        if (spsNal.IsEmpty || ppsNal.IsEmpty || spsNal.Length > ushort.MaxValue || ppsNal.Length > ushort.MaxValue)
            throw new ArgumentException("Invalid SPS/PPS NAL length for avcC.");

        byte profile = spsNal.Length >= 4 ? spsNal[1] : profileIndication;
        byte compat = spsNal.Length >= 4 ? spsNal[2] : profileCompatibility;
        byte level = spsNal.Length >= 4 ? spsNal[3] : levelIndication;

        int total = 7 + 2 + spsNal.Length + 1 + 2 + ppsNal.Length;
        byte[] record = GC.AllocateUninitializedArray<byte>(total);
        int p = 0;
        record[p++] = 1;      // configurationVersion
        record[p++] = profile;
        record[p++] = compat;
        record[p++] = level;
        record[p++] = 0xFF;   // reserved(6=111111) | lengthSizeMinusOne(2=3 -> 4 bytes)
        record[p++] = 0xE1;   // reserved(3=111) | numOfSequenceParameterSets(1)
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(p, 2), (ushort)spsNal.Length);
        p += 2;
        spsNal.CopyTo(record.AsSpan(p));
        p += spsNal.Length;
        record[p++] = 1;      // numOfPictureParameterSets
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(p, 2), (ushort)ppsNal.Length);
        p += 2;
        ppsNal.CopyTo(record.AsSpan(p));
        return record;
    }

    /// <summary>解析原始 <c>avcC</c> payload 或完整 <c>avcC</c> box。</summary>
    public static bool TryParseAvcC(ReadOnlySpan<byte> data, out AvcConfigurationRecord? record)
    {
        record = null;
        if (data.Length >= 8 && data.Slice(4, 4).SequenceEqual("avcC"u8))
        {
            uint boxLen = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
            if (boxLen < 15 || boxLen > (uint)data.Length)
                return false;
            data = data.Slice(8, (int)boxLen - 8);
        }

        if (data.Length < 7 || data[0] != 1)
            return false;

        int lengthSize = (data[4] & 0x03) + 1;
        if (lengthSize == 3)
            return false;

        var rec = new AvcConfigurationRecord
        {
            ConfigurationVersion = data[0],
            ProfileIndication = data[1],
            ProfileCompatibility = data[2],
            LevelIndication = data[3],
            LengthSize = lengthSize
        };

        int pos = 5;
        int numSps = data[pos++] & 0x1F;
        for (int i = 0; i < numSps; i++)
        {
            if (2 > data.Length - pos)
                return false;
            int len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            if (len == 0 || len > data.Length - pos)
                return false;
            rec.Sps.Add(data.Slice(pos, len).ToArray());
            pos += len;
        }

        if (1 > data.Length - pos)
            return false;
        int numPps = data[pos++];
        for (int i = 0; i < numPps; i++)
        {
            if (2 > data.Length - pos)
                return false;
            int len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            if (len == 0 || len > data.Length - pos)
                return false;
            rec.Pps.Add(data.Slice(pos, len).ToArray());
            pos += len;
        }

        record = rec;
        return rec.Sps.Count > 0 && rec.Pps.Count > 0;
    }

    private static int FindStartCode(ReadOnlySpan<byte> data, int start, out int length)
    {
        if (start < 0 || start + 2 >= data.Length)
        {
            length = 0;
            return -1;
        }

        int rel = data[start..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        if (rel < 0)
        {
            length = 0;
            return -1;
        }

        int pos = start + rel;
        if (pos > start && data[pos - 1] == 0)
        {
            length = 4;
            return pos - 1;
        }

        length = 3;
        return pos;
    }

    private static int ReadInt32BeSafe(ReadOnlySpan<byte> s)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(s);
        return v > int.MaxValue ? -1 : (int)v;
    }
}

/// <summary>安全防溢位之 H.264 RBSP 位元讀取器（含 Exp-Golomb <c>ue</c>/<c>se</c> 與 <c>MoreRbspData</c>）。</summary>
internal ref struct AvcBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private long _bitPos;
    private readonly long _totalBits;

    public AvcBitReader(ReadOnlySpan<byte> rbsp)
    {
        _data = rbsp;
        _bitPos = 0;
        _totalBits = (long)rbsp.Length * 8L;
    }

    public int BitPosition => (int)Math.Min(int.MaxValue, _bitPos);
    public int BitsRemaining => (int)Math.Min(int.MaxValue, Math.Max(0L, _totalBits - _bitPos));
    public bool IsByteAligned => (_bitPos & 7) == 0;
    public bool HasError { get; private set; }

    public uint ReadBit()
    {
        if (_bitPos >= _totalBits)
        {
            HasError = true;
            return 0;
        }
        int b = (_data[(int)(_bitPos >> 3)] >> (7 - (int)(_bitPos & 7))) & 1;
        _bitPos++;
        return (uint)b;
    }

    public uint ReadBits(int count)
    {
        if (count <= 0)
            return 0;
        if (count > 32 || count > _totalBits - _bitPos)
        {
            HasError = true;
            return 0;
        }

        int byteIdx = (int)(_bitPos >> 3);
        int bitOffset = (int)(_bitPos & 7);
        int bitsLeft = count;
        uint val = 0;

        while (bitsLeft > 0)
        {
            int take = Math.Min(8 - bitOffset, bitsLeft);
            int shift = 8 - bitOffset - take;
            uint mask = (1u << take) - 1u;
            val = (val << take) | ((uint)(_data[byteIdx] >> shift) & mask);
            bitsLeft -= take;
            bitOffset += take;
            if (bitOffset == 8)
            {
                bitOffset = 0;
                byteIdx++;
            }
        }

        _bitPos += count;
        return val;
    }

    public uint PeekBits(int count)
    {
        if (count <= 0)
            return 0;
        if (count > 32 || count > _totalBits - _bitPos)
        {
            HasError = true;
            return 0;
        }

        int byteIdx = (int)(_bitPos >> 3);
        int bitOffset = (int)(_bitPos & 7);
        int bitsLeft = count;
        uint val = 0;

        while (bitsLeft > 0)
        {
            int take = Math.Min(8 - bitOffset, bitsLeft);
            int shift = 8 - bitOffset - take;
            uint mask = (1u << take) - 1u;
            val = (val << take) | ((uint)(_data[byteIdx] >> shift) & mask);
            bitsLeft -= take;
            bitOffset += take;
            if (bitOffset == 8)
            {
                bitOffset = 0;
                byteIdx++;
            }
        }

        return val;
    }

    public bool TryReadUe(out uint value)
    {
        value = 0;
        int leadingZeros = 0;
        while (_bitPos < _totalBits && ReadBit() == 0)
        {
            leadingZeros++;
            if (leadingZeros >= 32)
            {
                HasError = true;
                return false;
            }
        }
        if (HasError)
            return false;
        if (leadingZeros == 0)
            return true;
        if (leadingZeros > _totalBits - _bitPos)
        {
            HasError = true;
            return false;
        }
        uint suffix = ReadBits(leadingZeros);
        if (HasError)
            return false;
        value = ((1u << leadingZeros) - 1u) + suffix;
        return true;
    }

    public uint ReadUe()
    {
        _ = TryReadUe(out uint v);
        return v;
    }

    public int ReadSe()
    {
        uint codeNum = ReadUe();
        if (HasError)
            return 0;
        return (codeNum & 1) != 0
            ? (int)((codeNum + 1) >> 1)
            : -(int)(codeNum >> 1);
    }

    public void AlignToByte()
    {
        int rem = (int)(_bitPos & 7);
        if (rem != 0)
            _bitPos += 8 - rem;
    }

    public bool TryReadByte(out byte value)
    {
        value = 0;
        if (8 > _totalBits - _bitPos)
        {
            HasError = true;
            return false;
        }
        if ((_bitPos & 7) == 0)
        {
            value = _data[(int)(_bitPos >> 3)];
            _bitPos += 8;
            return true;
        }
        value = (byte)ReadBits(8);
        return !HasError;
    }

    /// <summary>ITU-T H.264 §7.2 <c>more_rbsp_data()</c>。</summary>
    public bool MoreRbspData()
    {
        if (HasError || _bitPos >= _totalBits)
            return false;
        int lastByte = _data.Length - 1;
        while (lastByte >= 0 && _data[lastByte] == 0)
            lastByte--;
        if (lastByte < 0)
            return false;

        byte lb = _data[lastByte];
        int trailingZero = 0;
        while (trailingZero < 7 && ((lb >> trailingZero) & 1) == 0)
            trailingZero++;
        long rbspStopBitPos = (long)lastByte * 8L + (7 - trailingZero);
        return _bitPos < rbspStopBitPos;
    }
}

/// <summary>可自動擴容之 H.264 RBSP 位元寫入器（池化緩衝，Dispose 歸還）。</summary>
internal sealed class AvcBitWriter : IDisposable
{
    private byte[] _buffer;
    private int _bitPos;

    public AvcBitWriter(int initialCapacityBytes = 4096)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(64, initialCapacityBytes));
        _buffer.AsSpan().Clear();
    }

    public int BitPosition => _bitPos;
    public int ByteLength => (_bitPos + 7) >> 3;
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, ByteLength);

    public void Reset()
    {
        _bitPos = 0;
        _buffer[0] = 0;
    }

    public void WriteBit(int bit)
    {
        EnsureBits(1);
        int byteIdx = _bitPos >> 3;
        int shift = 7 - (_bitPos & 7);
        if (shift == 7)
            _buffer[byteIdx] = 0;
        if ((bit & 1) != 0)
            _buffer[byteIdx] |= (byte)(1 << shift);
        _bitPos++;
    }

    public void WriteBits(uint value, int count)
    {
        if (count <= 0)
            return;
        EnsureBits(count);
        int bitsLeft = count;
        while (bitsLeft > 0)
        {
            int byteIdx = _bitPos >> 3;
            int bitOffset = _bitPos & 7;
            if (bitOffset == 0)
                _buffer[byteIdx] = 0;
            int space = 8 - bitOffset;
            int take = Math.Min(space, bitsLeft);
            int shift = bitsLeft - take;
            uint mask = (1u << take) - 1u;
            uint chunk = (value >> shift) & mask;
            _buffer[byteIdx] |= (byte)(chunk << (space - take));
            _bitPos += take;
            bitsLeft -= take;
        }
    }

    public void WriteUe(uint value)
    {
        ulong codeNum = (ulong)value + 1UL;
        int bits = 64 - System.Numerics.BitOperations.LeadingZeroCount(codeNum);
        int leadingZeros = bits - 1;
        for (int i = 0; i < leadingZeros; i++)
            WriteBit(0);
        WriteBits((uint)codeNum, bits);
    }

    public void WriteSe(int value)
    {
        uint codeNum = value > 0
            ? (uint)((long)value * 2L - 1L)
            : (uint)(-(long)value * 2L);
        WriteUe(codeNum);
    }

    public void AlignZero()
    {
        int rem = _bitPos & 7;
        if (rem != 0)
        {
            int pad = 8 - rem;
            for (int i = 0; i < pad; i++)
                WriteBit(0);
        }
    }

    public void WriteByteAligned(byte value)
    {
        if ((_bitPos & 7) == 0)
        {
            EnsureBits(8);
            _buffer[_bitPos >> 3] = value;
            _bitPos += 8;
        }
        else
        {
            WriteBits(value, 8);
        }
    }

    public void WriteRbspTrailingBits()
    {
        WriteBit(1);
        AlignZero();
    }

    /// <summary>封裝為帶 1-byte NAL Header 與 EBSP 防競爭位元組之完整 NAL 單元。</summary>
    public byte[] ToNalUnit(int nalRefIdc, int nalUnitType)
    {
        int rbspLen = ByteLength;
        long scratchLen = (long)rbspLen + (rbspLen >> 1) + 8L;
        if (scratchLen > int.MaxValue)
            throw new InvalidOperationException("NAL unit exceeds maximum supported size.");
        byte[] tmp = ArrayPool<byte>.Shared.Rent((int)scratchLen);
        try
        {
            tmp[0] = (byte)(((nalRefIdc & 3) << 5) | (nalUnitType & 0x1F));
            int ebspLen = AvcBitStream.RbspToEbspInto(_buffer.AsSpan(0, rbspLen), tmp.AsSpan(1));
            byte[] result = GC.AllocateUninitializedArray<byte>(1 + ebspLen);
            tmp.AsSpan(0, 1 + ebspLen).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    /// <summary>直接封裝為 4-byte 長度前綴之單一 AVCC 封包（免除中繼 <c>List&lt;byte&gt;</c> 與二次複製）。</summary>
    public byte[] ToAvccPacket(int nalRefIdc, int nalUnitType)
    {
        int rbspLen = ByteLength;
        long scratchLen = (long)rbspLen + (rbspLen >> 1) + 8L;
        if (scratchLen > int.MaxValue)
            throw new InvalidOperationException("AVCC packet exceeds maximum supported size.");
        byte[] tmp = ArrayPool<byte>.Shared.Rent((int)scratchLen);
        try
        {
            tmp[0] = (byte)(((nalRefIdc & 3) << 5) | (nalUnitType & 0x1F));
            int ebspLen = AvcBitStream.RbspToEbspInto(_buffer.AsSpan(0, rbspLen), tmp.AsSpan(1));
            int nalLen = 1 + ebspLen;
            byte[] result = GC.AllocateUninitializedArray<byte>(4 + nalLen);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)nalLen);
            tmp.AsSpan(0, nalLen).CopyTo(result.AsSpan(4));
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    /// <summary>直接將目前 RBSP 寫入長度前綴 AVCC 緩衝（回傳寫入位元組數）。</summary>
    public void WriteAvccNalInto(int nalRefIdc, int nalUnitType, List<byte> destination)
    {
        int rbspLen = ByteLength;
        long scratchLen = (long)rbspLen + (rbspLen >> 1) + 8L;
        if (scratchLen > int.MaxValue)
            throw new InvalidOperationException("AVCC packet exceeds maximum supported size.");
        byte[] tmp = ArrayPool<byte>.Shared.Rent((int)scratchLen);
        try
        {
            tmp[0] = (byte)(((nalRefIdc & 3) << 5) | (nalUnitType & 0x1F));
            int ebspLen = AvcBitStream.RbspToEbspInto(_buffer.AsSpan(0, rbspLen), tmp.AsSpan(1));
            int nalLen = 1 + ebspLen;
            Span<byte> lenBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)nalLen);
            destination.AddRange(lenBytes);
            destination.AddRange(tmp.AsSpan(0, nalLen));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    private void EnsureBits(int additionalBits)
    {
        long requiredBytes = ((long)_bitPos + additionalBits + 7L) >> 3;
        if (requiredBytes <= _buffer.Length)
            return;
        if (requiredBytes > int.MaxValue)
            throw new InvalidOperationException("AVC bitstream buffer exceeded maximum supported size.");
        int nextCap = (int)Math.Min(int.MaxValue, Math.Max((long)_buffer.Length * 2L, requiredBytes));
        byte[] grown = ArrayPool<byte>.Shared.Rent(nextCap);
        _buffer.AsSpan(0, ByteLength).CopyTo(grown);
        grown.AsSpan(ByteLength, grown.Length - ByteLength).Clear();
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = grown;
    }

    public void Dispose()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }
}

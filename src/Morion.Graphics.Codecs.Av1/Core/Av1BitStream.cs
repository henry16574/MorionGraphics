using System.Buffers.Binary;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 規格 MSB-first 位元讀取器（§4.10）：支援 <c>f(n)</c>、<c>uvlc()</c>、<c>ns(n)</c>、<c>su(n)</c>、<c>leb128()</c>、<c>le(n)</c> 與尾部位元驗證。
/// </summary>
internal ref struct Av1BitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bitPos;

    public Av1BitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _bitPos = 0;
    }

    public readonly int BitPosition => _bitPos;
    public readonly int BitsRemaining => (_data.Length * 8) - _bitPos;
    public readonly int BytePosition => (_bitPos + 7) >> 3;
    public readonly bool HasOverrun => _bitPos > (_data.Length * 8);

    public int ReadBit()
    {
        int bIdx = _bitPos >> 3;
        if (bIdx >= _data.Length)
        {
            _bitPos++;
            return 0;
        }
        int bit = (_data[bIdx] >> (7 - (_bitPos & 7))) & 1;
        _bitPos++;
        return bit;
    }

    public uint ReadBits(int count)
    {
        if (count <= 0) return 0;
        uint v = 0;
        for (int i = 0; i < count; i++)
            v = (v << 1) | (uint)ReadBit();
        return v;
    }

    /// <summary>AV1 規格 §4.10.3 <c>uvlc()</c>。</summary>
    public uint ReadUvlc()
    {
        int leadingZeros = 0;
        while (true)
        {
            if (BitsRemaining <= 0) return uint.MaxValue;
            if (ReadBit() == 1) break;
            leadingZeros++;
        }
        if (leadingZeros >= 32) return uint.MaxValue;
        uint value = ReadBits(leadingZeros);
        return unchecked(((1u << leadingZeros) - 1u) + value);
    }

    /// <summary>AV1 規格 §4.10.6 <c>su(n)</c> 有號整數。</summary>
    public int ReadSu(int count)
    {
        int value = (int)ReadBits(count);
        int signMask = 1 << (count - 1);
        return (value & signMask) != 0 ? value - (2 * signMask) : value;
    }

    /// <summary>AV1 規格 §4.10.7 <c>ns(n)</c> 非對稱無號整數。</summary>
    public uint ReadNs(uint n)
    {
        if (n <= 1) return 0;
        int w = Av1Constants.FloorLog2((int)n) + 1;
        uint m = (1u << w) - n;
        uint v = ReadBits(w - 1);
        if (v < m) return v;
        uint extraBit = (uint)ReadBit();
        return (v << 1) - m + extraBit;
    }

    /// <summary>讀取小端序位元組對齊之無號整數（<c>le(n)</c>）。</summary>
    public uint ReadLe(int byteCount)
    {
        uint v = 0;
        for (int i = 0; i < byteCount; i++)
            v |= ReadBits(8) << (i * 8);
        return v;
    }

    public void ByteAlign()
    {
        int rem = _bitPos & 7;
        if (rem != 0) _bitPos += 8 - rem;
    }

    /// <summary>跳過固定位元數。</summary>
    public void SkipBits(int count) => _bitPos += count;

    /// <summary>AV1 規格 §4.10.5 <c>leb128()</c>。</summary>
    public static bool TryReadLeb128(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        ulong acc = 0;
        for (int i = 0; i < 8 && pos < data.Length; i++)
        {
            byte b = data[pos++];
            acc |= (ulong)(b & 0x7F) << (i * 7);
            if ((b & 0x80) == 0)
            {
                if (acc > uint.MaxValue) { value = 0; return false; }
                value = (uint)acc;
                return true;
            }
        }
        value = 0;
        return false;
    }

    public static void WriteLeb128(Stream stream, uint value)
    {
        do
        {
            byte b = (byte)(value & 0x7Fu);
            value >>= 7;
            if (value != 0) b |= 0x80;
            stream.WriteByte(b);
        } while (value != 0);
    }

    public static uint ReadLeUInt(ReadOnlySpan<byte> data, int offset, int byteCount)
    {
        if (offset < 0 || offset + byteCount > data.Length) return 0;
        return byteCount switch
        {
            1 => data[offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)),
            3 => (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16)),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)),
            _ => 0
        };
    }
}

/// <summary>AV1 規格 MSB-first 位元寫入器。</summary>
internal sealed class Av1BitWriter
{
    private readonly List<byte> _bytes = [];
    private byte _cur;
    private int _bits;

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

    public void WriteBits(int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            WriteBit((value >> i) & 1);
    }

    public void WriteBits(uint value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            WriteBit((int)((value >> i) & 1u));
    }

    public void WriteSu(int value, int count)
    {
        int mask = (1 << count) - 1;
        WriteBits(value & mask, count);
    }

    public void WriteNs(uint value, uint n)
    {
        if (n <= 1) return;
        int w = Av1Constants.FloorLog2((int)n) + 1;
        uint m = (1u << w) - n;
        if (value < m)
        {
            WriteBits(value, w - 1);
        }
        else
        {
            WriteBits((value + m) >> 1, w - 1);
            WriteBit((int)((value + m) & 1u));
        }
    }

    public void ByteAlign()
    {
        if (_bits > 0)
        {
            _cur <<= 8 - _bits;
            _bytes.Add(_cur);
            _cur = 0;
            _bits = 0;
        }
    }

    public void WriteTrailingOneBit()
    {
        WriteBit(1);
        ByteAlign();
    }

    public void WriteRawBytes(ReadOnlySpan<byte> data)
    {
        ByteAlign();
        foreach (byte b in data) _bytes.Add(b);
    }

    public byte[] ToArray()
    {
        ByteAlign();
        return [.. _bytes];
    }
}

/// <summary>AV1 OBU（Open Bitstream Unit）讀取與封裝器（§5.3）。</summary>
internal static class Av1ObuReader
{
    public const int SequenceHeader = 1;
    public const int TemporalDelimiter = 2;
    public const int FrameHeader = 3;
    public const int TileGroup = 4;
    public const int Metadata = 5;
    public const int Frame = 6;
    public const int RedundantFrameHeader = 7;
    public const int TileList = 8;
    public const int Padding = 15;

    /// <summary>自 <paramref name="pos"/> 讀取下一個 OBU；格式損毀或超出邊界時回傳 <c>false</c>。</summary>
    public static bool TryRead(ReadOnlySpan<byte> stream, ref int pos, out int obuType, out int payloadStart, out int payloadLength) =>
        TryRead(stream, ref pos, out obuType, out payloadStart, out payloadLength, out _, out _);

    /// <summary>讀取下一個 OBU（含 extension header 的 temporalId / spatialId）。</summary>
    public static bool TryRead(
        ReadOnlySpan<byte> stream,
        ref int pos,
        out int obuType,
        out int payloadStart,
        out int payloadLength,
        out int temporalId,
        out int spatialId)
    {
        obuType = 0;
        payloadStart = payloadLength = 0;
        temporalId = spatialId = 0;
        if (pos >= stream.Length) return false;

        byte hdr = stream[pos++];
        if ((hdr & 0x80) != 0) return false; // obu_forbidden_bit must be 0
        obuType = (hdr >> 3) & 0xF;
        bool hasExt = (hdr & 0x04) != 0;
        bool hasSize = (hdr & 0x02) != 0;
        if (hasExt)
        {
            if (pos >= stream.Length) return false;
            byte ext = stream[pos++];
            temporalId = (ext >> 5) & 0x7;
            spatialId = (ext >> 3) & 0x3;
        }

        uint size = (uint)(stream.Length - pos);
        if (hasSize && !Av1BitReader.TryReadLeb128(stream, ref pos, out size)) return false;
        if ((long)pos + size > stream.Length) return false;

        payloadStart = pos;
        payloadLength = (int)size;
        pos += (int)size;
        return true;
    }

    /// <summary>將 payload 封裝為帶 <c>obu_has_size_field = 1</c> 之標準 OBU。</summary>
    public static byte[] WrapObu(int obuType, ReadOnlySpan<byte> payload)
    {
        Span<byte> h = stackalloc byte[10];
        int l = WriteObuHeader(obuType, payload.Length, h);
        byte[] r = GC.AllocateUninitializedArray<byte>(l + payload.Length);
        h[..l].CopyTo(r);
        payload.CopyTo(r.AsSpan(l));
        return r;
    }

    public static int WriteObuInto(int obuType, ReadOnlySpan<byte> payload, Span<byte> dst)
    {
        int l = WriteObuHeader(obuType, payload.Length, dst);
        payload.CopyTo(dst.Slice(l));
        return l + payload.Length;
    }

    public static int WriteObuHeader(int obuType, int payloadLength, Span<byte> dst)
    {
        dst[0] = (byte)(((obuType & 15) << 3) | 2);
        int l = 1;
        uint v = (uint)payloadLength;
        do
        {
            byte b = (byte)(v & 127u);
            v >>= 7;
            if (v != 0) b |= 128;
            dst[l++] = b;
        } while (v != 0);
        return l;
    }
}

/// <summary>零堆積配置之堆疊 <see cref="Span{T}"/> MSB-first 位元寫入器。</summary>
internal ref struct Av1SpanBitWriter
{
    private readonly Span<byte> _dst;
    private int _pos;
    private byte _cur;
    private int _bits;

    public Av1SpanBitWriter(Span<byte> dst)
    {
        _dst = dst;
        _pos = 0;
        _cur = 0;
        _bits = 0;
    }

    public void WriteBit(int bit)
    {
        _cur = (byte)((_cur << 1) | (bit & 1));
        if (++_bits == 8)
        {
            _dst[_pos++] = _cur;
            _cur = 0;
            _bits = 0;
        }
    }

    public void WriteBits(int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            WriteBit((value >> i) & 1);
    }

    public void WriteBits(uint value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            WriteBit((int)((value >> i) & 1u));
    }

    public void ByteAlign()
    {
        if (_bits > 0)
        {
            _cur <<= 8 - _bits;
            _dst[_pos++] = _cur;
            _cur = 0;
            _bits = 0;
        }
    }

    public void WriteTrailingOneBit()
    {
        WriteBit(1);
        ByteAlign();
    }

    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
            ByteAlign();
            return _dst.Slice(0, _pos);
        }
    }
}
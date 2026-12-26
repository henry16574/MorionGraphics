using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// ISO/IEC 18181-1 LSB-first bit reader with 64-bit accumulator buffer,
/// plus <c>U32</c>, <c>U64</c>, <c>F16</c>, <c>Bool</c>, <c>Enum</c>, and byte alignment.
/// </summary>
internal ref struct JxlBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bytePos;
    private ulong _buf;
    private int _bitsInBuf;
    private bool _overflow;

    public JxlBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _bytePos = 0;
        _buf = 0;
        _bitsInBuf = 0;
        _overflow = false;
        Refill();
    }

    public readonly int TotalBytes => _data.Length;

    /// <summary>Total number of bits consumed since construction (may exceed TotalBytes*8 on overflow).</summary>
    public readonly int BitsRead => (_bytePos * 8) - _bitsInBuf;

    /// <summary>Remaining unread bits in the underlying span (negative if over-read occurred).</summary>
    public readonly int BitsRemaining => (_data.Length * 8) - BitsRead;

    /// <summary>True if reading attempted to go past the end of the buffer.</summary>
    public readonly bool HasError => _overflow;

    /// <summary>Byte position rounded down to the current unread byte.</summary>
    public readonly int BytePosition => _bytePos - (_bitsInBuf >> 3);

    public readonly ReadOnlySpan<byte> SliceFromBytePosition()
    {
        int p = BytePosition;
        return p >= _data.Length ? ReadOnlySpan<byte>.Empty : _data[p..];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refill()
    {
        int avail = _data.Length - _bytePos;
        if (_bitsInBuf == 0 && avail >= 8)
        {
            ulong v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), _bytePos));
            _buf = BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
            _bytePos += 8;
            _bitsInBuf = 64;
            return;
        }
        if (_bitsInBuf <= 32 && avail >= 4)
        {
            uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), _bytePos));
            _buf |= (ulong)(BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v)) << _bitsInBuf;
            _bytePos += 4;
            _bitsInBuf += 32;
        }
        while (_bitsInBuf <= 56 && _bytePos < _data.Length)
        {
            _buf |= (ulong)Unsafe.Add(ref MemoryMarshal.GetReference(_data), _bytePos++) << _bitsInBuf;
            _bitsInBuf += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refill32()
    {
        if (_bitsInBuf <= 32 && _data.Length - _bytePos >= 4)
        {
            uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), _bytePos));
            _buf |= (ulong)(BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v)) << _bitsInBuf;
            _bytePos += 4;
            _bitsInBuf += 32;
            return;
        }
        Refill();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PeekBits10()
    {
        if (_bitsInBuf < 10) Refill32();
        return (int)(_buf & 0x3FFUL);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits16()
    {
        if (_bitsInBuf < 16) Refill32();
        if (_bitsInBuf >= 16)
        {
            uint val = (uint)_buf & 0xFFFFu;
            _buf >>= 16;
            _bitsInBuf -= 16;
            return val;
        }
        return ReadBits(16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong PeekBits(int n)
    {
        if (n <= 0) return 0;
        if (_bitsInBuf < n)
        {
            if (n <= 32) Refill32();
            else Refill();
        }
        if (n >= 64) return _buf;
        return Bmi2.X64.IsSupported
            ? Bmi2.X64.ZeroHighBits(_buf, (ulong)n)
            : _buf & ((1UL << n) - 1UL);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SkipBits(int n)
    {
        if (n <= 0) return;
        if (_bitsInBuf < n) Refill();
        if (_bitsInBuf >= n)
        {
            _buf = n >= 64 ? 0 : _buf >> n;
            _bitsInBuf -= n;
        }
        else
        {
            int deficit = n - _bitsInBuf;
            _buf = 0;
            _bitsInBuf = 0;
            int skipBytes = deficit >> 3;
            int remBits = deficit & 7;
            if ((long)_bytePos + skipBytes >= _data.Length)
            {
                _bytePos = _data.Length;
                _bitsInBuf = -remBits; // mark exact over-read bit offset
                _overflow = true;
            }
            else
            {
                _bytePos += skipBytes;
                Refill();
                if (_bitsInBuf >= remBits)
                {
                    _buf >>= remBits;
                    _bitsInBuf -= remBits;
                }
                else
                {
                    _bitsInBuf = -(remBits - _bitsInBuf);
                    _overflow = true;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBit()
    {
        if (_bitsInBuf < 1) Refill();
        if (_bitsInBuf < 1)
        {
            _overflow = true;
            return 0;
        }
        int b = (int)(_buf & 1UL);
        _buf >>= 1;
        _bitsInBuf--;
        return b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBool() => ReadBit() != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits(int n)
    {
        if (n <= 0) return 0;
        if (_bitsInBuf < n) Refill32();
        if (_bitsInBuf < n)
        {
            ulong available = _buf;
            _buf = 0;
            _bitsInBuf -= n;
            _overflow = true;
            return n >= 32
                ? (uint)available
                : (Bmi2.IsSupported ? Bmi2.ZeroHighBits((uint)available, (uint)n) : (uint)(available & ((1UL << n) - 1UL)));
        }
        uint val = n >= 32
            ? (uint)_buf
            : (Bmi2.IsSupported ? Bmi2.ZeroHighBits((uint)_buf, (uint)n) : (uint)(_buf & ((1UL << n) - 1UL)));
        _buf >>= n;
        _bitsInBuf -= n;
        return val;
    }

    public ulong ReadBits64(int n)
    {
        if (n <= 0) return 0;
        if (n <= 32) return ReadBits(n);
        ulong lo = ReadBits(32);
        ulong hi = ReadBits(n - 32);
        return lo | (hi << 32);
    }

    /// <summary>ISO/IEC 18181-1 §B.2.1 U32(c0, b0, c1, b1, c2, b2, c3, b3).</summary>
    public uint ReadU32(uint c0, int b0, uint c1, int b1, uint c2, int b2, uint c3, int b3) => ReadBits(2) switch
    {
        0 => c0 + ReadBits(b0),
        1 => c1 + ReadBits(b1),
        2 => c2 + ReadBits(b2),
        _ => c3 + ReadBits(b3)
    };

    /// <summary>ISO/IEC 18181-1 §B.2.2 U64().</summary>
    public ulong ReadU64()
    {
        uint selector = ReadBits(2);
        if (selector == 0) return 0;
        if (selector == 1) return 1UL + ReadBits(4);
        if (selector == 2) return 17UL + ReadBits(8);

        ulong value = ReadBits(12);
        int shift = 12;
        while (ReadBit() == 1)
        {
            if (shift == 60)
            {
                value |= (ulong)ReadBits(4) << 60;
                break;
            }
            value |= (ulong)ReadBits(8) << shift;
            shift += 8;
        }
        return value;
    }

    /// <summary>ISO/IEC 18181-1 §B.2.3 F16(). Returns false if NaN/Inf encountered.</summary>
    public bool TryReadF16(out float value)
    {
        uint bits16 = ReadBits(16);
        uint negBit = bits16 >> 15;
        uint abs = bits16 & 0x7FFFu;
        if (abs >= 0x7C00u)
        {
            value = 0f;
            return false;
        }
        uint biasedExp = (abs >> 10) & 0x1Fu;
        uint mantissa = abs & 0x3FFu;
        float mag;
        if (biasedExp == 0)
        {
            mag = mantissa * (1f / 16777216f); // 2^-24
        }
        else
        {
            // IEEE 754 binary16 -> binary32
            uint f32Bits = (negBit << 31) | ((biasedExp + 112u) << 23) | (mantissa << 13);
            value = BitConverter.UInt32BitsToSingle(f32Bits);
            return true;
        }
        value = negBit != 0 ? -mag : mag;
        return true;
    }

    public float ReadF16()
    {
        if (!TryReadF16(out float v))
        {
            _overflow = true;
            return 0f;
        }
        return v;
    }

    /// <summary>ISO/IEC 18181-1 §B.2.4 Enum().</summary>
    public uint ReadEnum() => ReadU32(0, 0, 1, 0, 2, 4, 18, 6);

    /// <summary>ISO/IEC 18181-1 §B.2.5 ZeroPadToByte().</summary>
    public void JumpToByteBoundary()
    {
        int rem = _bitsInBuf & 7;
        if (rem > 0)
        {
            _buf >>= rem;
            _bitsInBuf -= rem;
        }
    }

    /// <summary>Checks and skips zero padding bits to the next byte boundary.</summary>
    public bool ZeroPadToByte()
    {
        int rem = _bitsInBuf & 7;
        if (rem > 0)
        {
            ulong pad = _buf & ((1UL << rem) - 1UL);
            _buf >>= rem;
            _bitsInBuf -= rem;
            return pad == 0;
        }
        return true;
    }

    public byte ReadByteAligned()
    {
        return (byte)ReadBits(8);
    }

    public byte[] ReadBytesAligned(int count)
    {
        byte[] result = new byte[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = (byte)ReadBits(8);
        }
        return result;
    }

    /// <summary>Reads a sub-slice starting at current byte-aligned position and advances past it.</summary>
    public bool TryTakeAlignedBytes(int byteCount, out ReadOnlySpan<byte> slice)
    {
        int start = BytePosition;
        if (byteCount < 0 || (long)start + byteCount > _data.Length)
        {
            slice = default;
            _overflow = true;
            return false;
        }
        slice = _data.Slice(start, byteCount);
        _bytePos = start + byteCount;
        _buf = 0;
        _bitsInBuf = 0;
        Refill();
        return true;
    }

    /// <summary>Creates a new reader starting at a byte offset in the same backing data.</summary>
    public readonly JxlBitReader ForkAtByteOffset(int byteOffset, int length)
    {
        if (byteOffset < 0 || length < 0 || byteOffset + length > _data.Length)
            return new JxlBitReader(ReadOnlySpan<byte>.Empty);
        return new JxlBitReader(_data.Slice(byteOffset, length));
    }
}

/// <summary>ISO/IEC 18181-1 LSB-first bit writer for spec-compliant JXL encoding.</summary>
internal sealed class JxlBitWriter : IDisposable
{
    [ThreadStatic]
    private static JxlBitWriter?[]? t_pool;
    [ThreadStatic]
    private static int t_poolCount;

    private byte[] _bytes = [];
    private int _len;
    private ulong _buf;
    private int _bitsInBuf;
    private bool _pooledInstance;

    private JxlBitWriter() { }

    public JxlBitWriter(int initialCapacity = 256)
    {
        _bytes = ArrayPool<byte>.Shared.Rent(Math.Max(16, initialCapacity));
    }

    public static JxlBitWriter Rent(int initialCapacity = 256)
    {
        JxlBitWriter bw;
        if (t_poolCount > 0 && t_pool is { } pool)
        {
            bw = pool[--t_poolCount]!;
            pool[t_poolCount] = null;
        }
        else
        {
            bw = new JxlBitWriter();
        }
        bw._bytes = ArrayPool<byte>.Shared.Rent(Math.Max(16, initialCapacity));
        bw._len = 0;
        bw._buf = 0;
        bw._bitsInBuf = 0;
        bw._pooledInstance = true;
        return bw;
    }

    public int BitsWritten => (_len * 8) + _bitsInBuf;
    public int BytesWritten => _len + ((_bitsInBuf + 7) >> 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int additional)
    {
        int needed = _len + additional;
        if (needed <= _bytes.Length) return;
        byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(needed, _bytes.Length * 2));
        _bytes.AsSpan(0, _len).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = grown;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBit(int bit)
    {
        _buf |= (ulong)(bit & 1) << _bitsInBuf;
        _bitsInBuf++;
        if (_bitsInBuf >= 32) FlushDword();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBool(bool value) => WriteBit(value ? 1 : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBits(uint value, int count)
    {
        if (count <= 0) return;
        ulong masked = count >= 32 ? value : value & ((1UL << count) - 1UL);
        _buf |= masked << _bitsInBuf;
        _bitsInBuf += count;
        if (_bitsInBuf >= 32) FlushDword();
    }

    public void WriteU32(uint val, uint c0, int b0, uint c1, int b1, uint c2, int b2, uint c3, int b3)
    {
        if (TryWriteU32Choice(val, 0, c0, b0)) return;
        if (TryWriteU32Choice(val, 1, c1, b1)) return;
        if (TryWriteU32Choice(val, 2, c2, b2)) return;
        WriteBits(3, 2);
        WriteBits(val - c3, b3);
    }

    private bool TryWriteU32Choice(uint val, uint selector, uint c, int b)
    {
        if (val < c) return false;
        ulong diff = val - c;
        if (b == 0)
        {
            if (diff != 0) return false;
            WriteBits(selector, 2);
            return true;
        }
        ulong max = b >= 32 ? ulong.MaxValue : (1UL << b) - 1UL;
        if (diff > max) return false;
        WriteBits(selector, 2);
        WriteBits((uint)diff, b);
        return true;
    }

    public void WriteEnum(uint value) => WriteU32(value, 0, 0, 1, 0, 2, 4, 18, 6);

    public void WriteF16(float value)
    {
        Half h = (Half)value;
        ushort bits = BitConverter.HalfToUInt16Bits(h);
        WriteBits(bits, 16);
    }

    public void ZeroPadToByte()
    {
        int rem = _bitsInBuf & 7;
        if (rem > 0)
            _bitsInBuf += 8 - rem;
        FlushBytes();
    }

    public void WriteBytesAligned(ReadOnlySpan<byte> bytes)
    {
        ZeroPadToByte();
        if (bytes.IsEmpty) return;
        EnsureCapacity(bytes.Length);
        bytes.CopyTo(_bytes.AsSpan(_len));
        _len += bytes.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FlushDword()
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_bytes.AsSpan(_len, 4), (uint)_buf);
        _len += 4;
        _buf >>= 32;
        _bitsInBuf -= 32;
    }

    private void FlushBytes()
    {
        EnsureCapacity(8);
        while (_bitsInBuf >= 8)
        {
            _bytes[_len++] = (byte)(_buf & 0xFFUL);
            _buf >>= 8;
            _bitsInBuf -= 8;
        }
    }

    public ReadOnlySpan<byte> AsSpan()
    {
        ZeroPadToByte();
        FlushBytes();
        return _bytes.AsSpan(0, _len);
    }

    public byte[] ToArray() => AsSpan().ToArray();

    public void Dispose()
    {
        byte[] b = _bytes;
        if (b.Length > 0)
        {
            _bytes = [];
            ArrayPool<byte>.Shared.Return(b);
        }
        if (_pooledInstance)
        {
            _pooledInstance = false;
            t_pool ??= new JxlBitWriter?[8];
            if (t_poolCount < t_pool.Length)
                t_pool[t_poolCount++] = this;
        }
    }
}

/// <summary>ISO/IEC 18181-2 JPEG XL container box parser &amp; writer (<c>jxlc</c>, <c>jxlp</c>, bare <c>0xFF 0x0A</c>).</summary>
internal static class JxlContainerHelper
{
    private const uint BoxJxlc = 0x6A786C63; // 'jxlc'
    private const uint BoxJxlp = 0x6A786C70; // 'jxlp'

    private static ReadOnlySpan<byte> ContainerSignatureBox =>
    [
        0x00, 0x00, 0x00, 0x0C,
        (byte)'J', (byte)'X', (byte)'L', (byte)' ',
        0x0D, 0x0A, 0x87, 0x0A
    ];

    private static ReadOnlySpan<byte> ContainerFtypBox =>
    [
        0x00, 0x00, 0x00, 0x14,
        (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'j', (byte)'x', (byte)'l', (byte)' ',
        0x00, 0x00, 0x00, 0x00,
        (byte)'j', (byte)'x', (byte)'l', (byte)' '
    ];

    public static bool IsBareCodestream(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && data[0] == 0xFF && data[1] == 0x0A;

    public static bool IsContainer(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && data[..12].SequenceEqual(ContainerSignatureBox);

    public static bool TryExtractCodestream(
        ReadOnlySpan<byte> data,
        out ReadOnlySpan<byte> codestream,
        out byte[]? joinedBuffer)
    {
        codestream = default;
        joinedBuffer = null;
        if (IsBareCodestream(data))
        {
            codestream = data;
            return true;
        }
        if (!IsContainer(data)) return false;

        MemoryStream? partial = null;
        try
        {
            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                ulong size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                uint type = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
                int headerLen = 8;
                if (size == 1)
                {
                    if (pos + 16 > data.Length) return false;
                    size = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                    headerLen = 16;
                }
                else if (size == 0)
                {
                    size = (ulong)(data.Length - pos);
                }
                if (size < (ulong)headerLen || (ulong)pos + size > (ulong)data.Length) return false;

                ReadOnlySpan<byte> payload = data.Slice(pos + headerLen, (int)size - headerLen);
                if (type == BoxJxlc)
                {
                    if (!IsBareCodestream(payload)) return false;
                    codestream = payload;
                    return true;
                }
                if (type == BoxJxlp && payload.Length > 4)
                {
                    partial ??= new MemoryStream();
                    partial.Write(payload[4..]);
                }
                pos += (int)size;
            }

            if (partial is null || partial.Length < 2) return false;
            byte[] joined = partial.ToArray();
            if (!IsBareCodestream(joined)) return false;
            joinedBuffer = joined;
            codestream = joined;
            return true;
        }
        finally
        {
            partial?.Dispose();
        }
    }

    public static int GetWrappedContainerLength(int codestreamLength) => 40 + codestreamLength;

    public static bool TryWrapInContainerInto(ReadOnlySpan<byte> codestream, Span<byte> destination, out int bytesWritten)
    {
        int total = 40 + codestream.Length;
        if (destination.Length < total)
        {
            bytesWritten = 0;
            return false;
        }
        ContainerSignatureBox.CopyTo(destination.Slice(0, 12));
        ContainerFtypBox.CopyTo(destination.Slice(12, 20));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(32, 4), (uint)(8 + codestream.Length));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(36, 4), BoxJxlc);
        codestream.CopyTo(destination.Slice(40, codestream.Length));
        bytesWritten = total;
        return true;
    }

    /// <summary>Wraps a bare JPEG XL codestream (<c>0xFF 0x0A...</c>) inside an ISO/IEC 18181-2 container.</summary>
    public static byte[] WrapInContainer(ReadOnlySpan<byte> codestream)
    {
        byte[] result = GC.AllocateUninitializedArray<byte>(40 + codestream.Length);
        _ = TryWrapInContainerInto(codestream, result, out _);
        return result;
    }

    public static bool TryExtractCodestreamArray(ReadOnlySpan<byte> data, [NotNullWhen(true)] out byte[]? codestream)
    {
        if (!TryExtractCodestream(data, out ReadOnlySpan<byte> span, out byte[]? joined))
        {
            codestream = null;
            return false;
        }
        codestream = joined ?? span.ToArray();
        return true;
    }
}

/// <summary>Small integer/bit helper functions matching libjxl / ISO/IEC 18181-1 conventions.</summary>
internal static class JxlMath
{
    public static int CeilLog2NonZero(int x)
    {
        if (x <= 1) return 0;
        return 32 - BitOperations.LeadingZeroCount((uint)(x - 1));
    }

    public static int FloorLog2NonZero(int x)
    {
        if (x <= 1) return 0;
        return 31 - BitOperations.LeadingZeroCount((uint)x);
    }

    public static int DivCeil(int a, int b) => (a + b - 1) / b;

    public static int UnpackSigned(uint value) =>
        (value & 1u) == 0u ? (int)(value >> 1) : -(int)((value >> 1) + 1u);

    public static uint PackSigned(int value) =>
        value >= 0 ? (uint)value << 1 : ((uint)(-value) << 1) - 1u;

    public static long UnpackSigned64(ulong value) =>
        (value & 1UL) == 0UL ? (long)(value >> 1) : -(long)((value >> 1) + 1UL);

    public static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

    public static float SrgbToLinear(float s) =>
        s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);

    public static float LinearToSrgb(float l) =>
        l <= 0.0031308f ? l * 12.92f : (1.055f * MathF.Pow(l, 1f / 2.4f)) - 0.055f;
}

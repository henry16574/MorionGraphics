using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Jp2.Core;

/// <summary>ISO/IEC 15444-1 Table C.2 47 狀態機率估計表。</summary>
internal static class J2kMqTables
{
    public const int ContextCount = 19;
    public const int UniformContext = 18;
    public const int RunLengthContext = 17;

    internal readonly record struct MqStateEntry(ushort Qe, byte Nmps, byte Nlps, byte Switch);

    public static readonly MqStateEntry[] States =
    [
        new(0x5601, 1, 1, 1),   // 0
        new(0x3401, 2, 6, 0),   // 1
        new(0x1801, 3, 9, 0),   // 2
        new(0x0AC1, 4, 12, 0),  // 3
        new(0x0521, 5, 29, 0),  // 4
        new(0x0221, 38, 33, 0), // 5
        new(0x5601, 7, 6, 1),   // 6
        new(0x5401, 8, 14, 0),  // 7
        new(0x4801, 9, 14, 0),  // 8
        new(0x3801, 10, 14, 0), // 9
        new(0x3001, 11, 17, 0), // 10
        new(0x2401, 12, 18, 0), // 11
        new(0x1C01, 13, 20, 0), // 12
        new(0x1601, 29, 21, 0), // 13
        new(0x5601, 15, 14, 1), // 14
        new(0x5401, 16, 14, 0), // 15
        new(0x5101, 17, 15, 0), // 16
        new(0x4801, 18, 16, 0), // 17
        new(0x3801, 19, 17, 0), // 18
        new(0x3401, 20, 18, 0), // 19
        new(0x3001, 21, 19, 0), // 20
        new(0x2801, 22, 19, 0), // 21
        new(0x2401, 23, 20, 0), // 22
        new(0x2201, 24, 21, 0), // 23
        new(0x1C01, 25, 22, 0), // 24
        new(0x1801, 26, 23, 0), // 25
        new(0x1601, 27, 24, 0), // 26
        new(0x1401, 28, 25, 0), // 27
        new(0x1201, 29, 26, 0), // 28
        new(0x1101, 30, 27, 0), // 29
        new(0x0AC1, 31, 28, 0), // 30
        new(0x09C1, 32, 29, 0), // 31
        new(0x08A1, 33, 30, 0), // 32
        new(0x0521, 34, 31, 0), // 33
        new(0x0441, 35, 32, 0), // 34
        new(0x02A1, 36, 33, 0), // 35
        new(0x0221, 37, 34, 0), // 36
        new(0x0141, 38, 35, 0), // 37
        new(0x0111, 39, 36, 0), // 38
        new(0x0085, 40, 37, 0), // 39
        new(0x0049, 41, 38, 0), // 40
        new(0x0025, 42, 39, 0), // 41
        new(0x0015, 43, 40, 0), // 42
        new(0x0009, 44, 41, 0), // 43
        new(0x0005, 45, 42, 0), // 44
        new(0x0001, 45, 43, 0), // 45
        new(0x5601, 46, 46, 0)  // 46 (uniform)
    ];

    /// <summary>依 ISO/IEC 15444-1 Table D.7 重置 19 個 EBCOT 上下文初始狀態。</summary>
    public static void ResetEbcotContexts(Span<byte> stateIdx, Span<byte> mps)
    {
        stateIdx.Clear();
        mps.Clear();
        stateIdx[0] = 4;
        stateIdx[RunLengthContext] = 3;
        stateIdx[UniformContext] = 46;
    }
}

/// <summary>ISO/IEC 15444-1 Annex C MQ 算術編碼器（含 <c>0xFF</c> 位元組填充與零反射狀態表）。</summary>
internal sealed class J2kMqEncoder
{
    private readonly byte[] _stateIdx = new byte[J2kMqTables.ContextCount];
    private readonly byte[] _mps = new byte[J2kMqTables.ContextCount];
    private byte[] _buffer;
    private int _bp;
    private uint _a;
    private uint _c;
    private int _ct;

    public J2kMqEncoder(int initialCapacity = 1024)
    {
        _buffer = new byte[Math.Max(64, initialCapacity)];
        Reset();
    }

    public void Reset()
    {
        J2kMqTables.ResetEbcotContexts(_stateIdx, _mps);
        _buffer[0] = 0;
        _bp = 0;
        _a = 0x8000u;
        _c = 0u;
        _ct = 12;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Encode(int context, int bit)
    {
        int idx = _stateIdx[context];
        int mps = _mps[context];
        J2kMqTables.MqStateEntry entry = J2kMqTables.States[idx];
        uint qe = entry.Qe;

        if (bit == mps)
        {
            _a -= qe;
            if ((_a & 0x8000u) == 0)
            {
                if (_a < qe)
                {
                    _c += _a;
                    _a = qe;
                }
                _stateIdx[context] = entry.Nmps;
                RenormE();
            }
        }
        else
        {
            _a -= qe;
            if (_a >= qe)
            {
                _c += _a;
                _a = qe;
            }
            if (entry.Switch != 0)
                _mps[context] = (byte)(mps ^ 1);
            _stateIdx[context] = entry.Nlps;
            RenormE();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EncodeUniform(int bit) => Encode(J2kMqTables.UniformContext, bit);

    /// <summary>完成 MQ 編碼並回傳編碼位元組切片（不含結尾冗餘 <c>0xFF</c>）。</summary>
    public ReadOnlySpan<byte> Flush()
    {
        uint tempC = _c + _a;
        _c |= 0xFFFFu;
        if (_c >= tempC)
            _c -= 0x8000u;

        _c <<= _ct;
        ByteOut();
        _c <<= _ct;
        ByteOut();

        int end = _buffer[_bp] == 0xFF ? _bp : _bp + 1;
        return end > 1 ? _buffer.AsSpan(1, end - 1) : ReadOnlySpan<byte>.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RenormE()
    {
        do
        {
            _a <<= 1;
            _c <<= 1;
            _ct--;
            if (_ct == 0)
                ByteOut();
        } while ((_a & 0x8000u) == 0);
    }

    private void ByteOut()
    {
        if (_bp + 2 >= _buffer.Length)
            Array.Resize(ref _buffer, _buffer.Length * 2);

        if (_buffer[_bp] == 0xFF)
        {
            _bp++;
            _buffer[_bp] = (byte)(_c >> 20);
            _c &= 0xFFFFFu;
            _ct = 7;
        }
        else if ((_c & 0x8000000u) == 0)
        {
            _bp++;
            _buffer[_bp] = (byte)(_c >> 19);
            _c &= 0x7FFFFu;
            _ct = 8;
        }
        else
        {
            _buffer[_bp]++;
            if (_buffer[_bp] == 0xFF)
            {
                _c &= 0x7FFFFFFu;
                _bp++;
                _buffer[_bp] = (byte)(_c >> 20);
                _c &= 0xFFFFFu;
                _ct = 7;
            }
            else
            {
                _bp++;
                _buffer[_bp] = (byte)(_c >> 19);
                _c &= 0x7FFFFu;
                _ct = 8;
            }
        }
    }
}

/// <summary>ISO/IEC 15444-1 Annex C MQ 算術解碼器（<c>ref struct</c> 零堆積配置）。</summary>
internal ref struct J2kMqDecoder
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly Span<byte> _stateIdx;
    private readonly Span<byte> _mps;
    private int _bp;
    private uint _a;
    private uint _c;
    private int _ct;

    public J2kMqDecoder(ReadOnlySpan<byte> data, Span<byte> stateIdx, Span<byte> mps)
    {
        _data = data;
        _stateIdx = stateIdx;
        _mps = mps;
        J2kMqTables.ResetEbcotContexts(_stateIdx, _mps);

        _bp = 0;
        _c = (uint)ReadByte(0) << 16;
        ByteIn();
        _c <<= 7;
        _ct -= 7;
        _a = 0x8000u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decode(int context)
    {
        int idx = _stateIdx[context];
        int mps = _mps[context];
        J2kMqTables.MqStateEntry entry = J2kMqTables.States[idx];
        uint qe = entry.Qe;

        _a -= qe;
        uint cHigh = _c >> 16;
        if (cHigh < _a)
        {
            if ((_a & 0x8000u) != 0)
                return mps;

            return MpsExchange(context, entry, mps);
        }

        _c -= _a << 16;
        return LpsExchange(context, entry, mps);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeUniform() => Decode(J2kMqTables.UniformContext);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MpsExchange(int context, J2kMqTables.MqStateEntry entry, int mps)
    {
        int d;
        uint qe = entry.Qe;
        if (_a < qe)
        {
            d = mps ^ 1;
            if (entry.Switch != 0)
                _mps[context] = (byte)d;
            _stateIdx[context] = entry.Nlps;
        }
        else
        {
            d = mps;
            _stateIdx[context] = entry.Nmps;
        }
        RenormD();
        return d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int LpsExchange(int context, J2kMqTables.MqStateEntry entry, int mps)
    {
        int d;
        uint qe = entry.Qe;
        if (_a < qe)
        {
            _a = qe;
            d = mps;
            _stateIdx[context] = entry.Nmps;
        }
        else
        {
            _a = qe;
            d = mps ^ 1;
            if (entry.Switch != 0)
                _mps[context] = (byte)d;
            _stateIdx[context] = entry.Nlps;
        }
        RenormD();
        return d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RenormD()
    {
        do
        {
            if (_ct == 0)
                ByteIn();
            _a <<= 1;
            _c <<= 1;
            _ct--;
        } while ((_a & 0x8000u) == 0);
    }

    private void ByteIn()
    {
        byte cur = ReadByte(_bp);
        if (cur == 0xFF)
        {
            byte next = ReadByte(_bp + 1);
            if (next > 0x8F)
            {
                _c += 0xFF00u;
                _ct = 8;
            }
            else
            {
                _bp++;
                _c += (uint)next << 9;
                _ct = 7;
            }
        }
        else
        {
            _bp++;
            _c += (uint)ReadByte(_bp) << 8;
            _ct = 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadByte(int index) =>
        (uint)index < (uint)_data.Length ? _data[index] : (byte)0xFF;
}

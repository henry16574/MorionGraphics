using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §9.3.4.3 CABAC 算術解碼引擎（完整支援 Decision、Bypass、Terminate、PCM ByteAlign 與 WPP 狀態保存／還原）。
/// </summary>
internal sealed class HevcCabacDecoder
{
    private byte[] _data;
    private int _bytePos;
    private int _endPos;
    private uint _ivlCurrRange;
    private uint _ivlOffset;
    private int _bitsLeft;

    public readonly byte[] Ctx = new byte[HevcCabacTables.CtxTotal];
    public readonly byte[] SavedWppCtx = new byte[HevcCabacTables.CtxTotal];
    public bool HasSavedWppCtx { get; private set; }

    public int[] StatCoeff = new int[4];
    public int[] SavedWppStatCoeff = new int[4];

    public HevcCabacDecoder(ReadOnlySpan<byte> rbspSliceData, int startOffset = 0, int endOffset = -1)
    {
        _data = rbspSliceData.ToArray();
        _bytePos = startOffset;
        _endPos = endOffset < 0 ? _data.Length : Math.Min(endOffset, _data.Length);
        InitArithmeticEngine();
    }

    public HevcCabacDecoder(byte[] rbspSliceData, int startOffset, int endOffset)
    {
        _data = rbspSliceData;
        _bytePos = startOffset;
        _endPos = Math.Min(endOffset, _data.Length);
        InitArithmeticEngine();
    }

    public void Reset(int startOffset, int endOffset)
    {
        _bytePos = startOffset;
        _endPos = Math.Min(endOffset, _data.Length);
        InitArithmeticEngine();
    }

    public void Reset(byte[] rbspSliceData, int startOffset, int endOffset)
    {
        _data = rbspSliceData;
        _bytePos = startOffset;
        _endPos = Math.Min(endOffset, _data.Length);
        InitArithmeticEngine();
    }

    public void InitContexts(int initType, int sliceQp)
    {
        HevcCabacTables.InitAllContexts(Ctx, initType, sliceQp);
        Array.Clear(StatCoeff);
        HasSavedWppCtx = false;
    }

    public void SaveWppState()
    {
        Ctx.CopyTo(SavedWppCtx, 0);
        StatCoeff.CopyTo(SavedWppStatCoeff, 0);
        HasSavedWppCtx = true;
    }

    public void LoadWppState()
    {
        if (HasSavedWppCtx)
        {
            SavedWppCtx.CopyTo(Ctx, 0);
            SavedWppStatCoeff.CopyTo(StatCoeff, 0);
        }
    }

    public void InitArithmeticEngine()
    {
        _ivlCurrRange = 510;
        int b0 = ReadByte();
        int b1 = ReadByte();
        _ivlOffset = (uint)((b0 << 1) | (b1 >> 7));
        _buffer = (ulong)(b1 & 0x7F);
        _bitsLeft = 7;
        Refill();
    }

    private ulong _buffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadByte() => _bytePos < _endPos ? Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_data), _bytePos++) : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        if (_bitsLeft <= 32 && _bytePos + 4 <= _endPos)
        {
            uint w = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_data), _bytePos));
            if (BitConverter.IsLittleEndian) w = BinaryPrimitives.ReverseEndianness(w);
            _buffer = (_buffer << 32) | w;
            _bytePos += 4;
            _bitsLeft += 32;
            return;
        }
        while (_bitsLeft <= 56 && _bytePos < _endPos)
        {
            _buffer = (_buffer << 8) | Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_data), _bytePos++);
            _bitsLeft += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadBitsBuffered(int count)
    {
        if (_bitsLeft < count) Refill();
        if (_bitsLeft >= count)
        {
            _bitsLeft -= count;
            ulong shifted = _buffer >> _bitsLeft;
            return Bmi2.X64.IsSupported
                ? (uint)Bmi2.X64.ZeroHighBits(shifted, (ulong)count)
                : (uint)(shifted & ((1UL << count) - 1UL));
        }

        // End-of-slice zero-padding (preserves (_bytePos * 8) - _bitsLeft invariant).
        uint avail = _bitsLeft > 0 ? (uint)(_buffer & ((1UL << _bitsLeft) - 1UL)) : 0u;
        int missing = count - _bitsLeft;
        _bitsLeft = 0;
        _buffer = 0;
        return avail << missing;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadOneBit()
    {
        if (_bitsLeft == 0)
        {
            Refill();
            if (_bitsLeft == 0) return 0u;
        }
        _bitsLeft--;
        return (uint)((_buffer >> _bitsLeft) & 1UL);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RenormD()
    {
        if (_ivlCurrRange < 256)
        {
            int shift = BitOperations.LeadingZeroCount(_ivlCurrRange) - 23;
            _ivlCurrRange <<= shift;
            _ivlOffset = (_ivlOffset << shift) | ReadBitsBuffered(shift);
        }
    }

    /// <summary>ITU-T H.265 §9.3.4.3.2 DecodeDecision.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeDecision(int ctxIdx)
    {
        ref byte state = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Ctx), ctxIdx);
        int valMps = state >> 6;
        int pStateIdx = state & 63;

        uint qRangeIdx = (_ivlCurrRange >> 6) & 3u;
        uint ivlLpsRange = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(HevcCabacTables.RangeTabLps), (pStateIdx << 2) | (int)qRangeIdx);
        _ivlCurrRange -= ivlLpsRange;

        int binVal;
        if (_ivlOffset >= _ivlCurrRange)
        {
            binVal = 1 - valMps;
            _ivlOffset -= _ivlCurrRange;
            _ivlCurrRange = ivlLpsRange;
            if (pStateIdx == 0)
                valMps = 1 - valMps;
            pStateIdx = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(HevcCabacTables.TransIdxLps), pStateIdx);
        }
        else
        {
            binVal = valMps;
            pStateIdx = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(HevcCabacTables.TransIdxMps), pStateIdx);
        }

        state = (byte)((valMps << 6) | pStateIdx);
        RenormD();
        return binVal;
    }

    /// <summary>ITU-T H.265 §9.3.4.3.4 DecodeBypass.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeBypass()
    {
        _ivlOffset = (_ivlOffset << 1) | ReadOneBit();
        if (_ivlOffset >= _ivlCurrRange)
        {
            _ivlOffset -= _ivlCurrRange;
            return 1;
        }
        return 0;
    }

    /// <summary>一次讀取多個 bypass 位元（暫存器駐留迴圈，免每 bit 讀寫物件欄位）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeBypassBits(int count)
    {
        if (count <= 0) return 0;
        if (_bitsLeft < count) Refill();
        if (_bitsLeft >= count)
        {
            uint rng = _ivlCurrRange;
            uint off = _ivlOffset;
            ulong buf = _buffer;
            int bits = _bitsLeft;
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                bits--;
                off = (off << 1) | (uint)((buf >> bits) & 1UL);
                int b = 0;
                if (off >= rng)
                {
                    off -= rng;
                    b = 1;
                }
                v = (v << 1) | b;
            }
            _ivlOffset = off;
            _bitsLeft = bits;
            return v;
        }
        int slow = 0;
        for (int i = 0; i < count; i++)
            slow = (slow << 1) | DecodeBypass();
        return slow;
    }

    /// <summary>ITU-T H.265 §9.3.4.3.5 DecodeTerminate.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeTerminate()
    {
        _ivlCurrRange -= 2;
        if (_ivlOffset >= _ivlCurrRange)
            return 1;

        RenormD();
        return 0;
    }

    /// <summary>ITU-T H.265 §9.3.2.6 I_PCM <c>pcm_alignment_zero_bit</c> 後對齊位元組邊界。</summary>
    public void ByteAlignForPcm()
    {
        int totalBitsPulled = (_bytePos * 8) - _bitsLeft;
        int alignedBitPos = (totalBitsPulled + 7) & ~7;
        _bytePos = Math.Min(_endPos, alignedBitPos >> 3);
        _bitsLeft = 0;
        _buffer = 0;
    }

    public byte ReadRawByte() => _bytePos < _endPos ? _data[_bytePos++] : (byte)0;

    public int ReadRawBitsAligned(int bitDepth, ref int bitAccum, ref int bitCount)
    {
        while (bitCount < bitDepth)
        {
            bitAccum = (bitAccum << 8) | ReadRawByte();
            bitCount += 8;
        }
        bitCount -= bitDepth;
        int mask = (1 << bitDepth) - 1;
        return (bitAccum >> bitCount) & mask;
    }

    public void AlignBypassAfterCoeff()
    {
        // Used only when sps_range_extension cabac_bypass_alignment_enabled_flag == 1
        int totalBitsPulled = (_bytePos * 8) - _bitsLeft;
        int currentBitPos = Math.Max(0, totalBitsPulled - 9);
        int alignedBitPos = (currentBitPos + 7) & ~7;
        int skip = alignedBitPos - currentBitPos;
        for (int i = 0; i < skip; i++)
            _ = DecodeBypass();
    }

    /// <summary>ITU-T H.265 §9.3.3.2 截斷萊斯二進位化（TR）解碼。</summary>
    public int DecodeTruncatedRice(int cRiceParam, int cMax)
    {
        int prefix = 0;
        int maxPrefix = cMax >> cRiceParam;
        while (prefix < maxPrefix && DecodeBypass() == 1)
            prefix++;

        if (prefix == maxPrefix)
            return cMax;

        int suffix = cRiceParam > 0 ? DecodeBypassBits(cRiceParam) : 0;
        return (prefix << cRiceParam) + suffix;
    }

    /// <summary>ITU-T H.265 §9.3.3.4 k 階指數哥倫布（EGk）解碼。</summary>
    public int DecodeExpGolombBypass(int k)
    {
        int absVal = 0;
        int order = k;
        while (DecodeBypass() == 1 && order < 24)
        {
            absVal += 1 << order;
            order++;
        }
        if (order > 0)
            absVal += DecodeBypassBits(order);
        return absVal;
    }
}

/// <summary>
/// ITU-T H.265 §9.3.4.3 CABAC 算術編碼引擎（完整支援 Decision、Bypass、Terminate、PCM ByteAlign 與 Flush）。
/// </summary>
internal sealed class HevcCabacEncoder
{
    private byte[] _buf = ArrayPool<byte>.Shared.Rent(1024);
    private int _pos;
    private uint _low;
    private uint _range = 510;
    private int _bitsLeft = 23;
    private int _numBufferedBytes;
    private byte _bufferedByte;
    public readonly byte[] Ctx = new byte[HevcCabacTables.CtxTotal];

    public void InitContexts(int initType, int sliceQp) =>
        HevcCabacTables.InitAllContexts(Ctx, initType, sliceQp);

    public void Reset()
    {
        _pos = 0;
        _low = 0;
        _range = 510;
        _bitsLeft = 23;
        _numBufferedBytes = 0;
        _bufferedByte = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int additional)
    {
        int required = _pos + additional;
        if (required <= _buf.Length) return;
        byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(required, _buf.Length * 2));
        _buf.AsSpan(0, _pos).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_buf);
        _buf = grown;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendByte(byte b)
    {
        if (_pos >= _buf.Length) EnsureCapacity(1);
        _buf[_pos++] = b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EncodeDecision(int ctxIdx, int binVal)
    {
        ref byte state = ref Ctx[ctxIdx];
        int valMps = state >> 6;
        int pStateIdx = state & 63;

        uint qRangeIdx = (_range >> 6) & 3u;
        uint lpsRange = HevcCabacTables.RangeTabLps[(pStateIdx << 2) | (int)qRangeIdx];
        _range -= lpsRange;

        if (binVal != valMps)
        {
            int numBits = RenormShift(lpsRange);
            _low += _range;
            _range = lpsRange << numBits;
            _low <<= numBits;
            _bitsLeft -= numBits;
            if (pStateIdx == 0)
                valMps = 1 - valMps;
            pStateIdx = HevcCabacTables.TransIdxLps[pStateIdx];
            TestAndWriteOut();
        }
        else
        {
            if (_range < 256)
            {
                _low <<= 1;
                _range <<= 1;
                _bitsLeft--;
                TestAndWriteOut();
            }
            pStateIdx = HevcCabacTables.TransIdxMps[pStateIdx];
        }

        state = (byte)((valMps << 6) | pStateIdx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EncodeBypass(int binVal)
    {
        _low <<= 1;
        if (binVal != 0)
            _low += _range;
        _bitsLeft--;
        TestAndWriteOut();
    }

    public void EncodeBypassBits(int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            EncodeBypass((value >> i) & 1);
    }

    public void EncodeTerminate(int binVal)
    {
        _range -= 2;
        if (binVal != 0)
        {
            _low += _range;
            _low <<= 7;
            _range = 2 << 7;
            _bitsLeft -= 7;
        }
        else if (_range < 256)
        {
            _low <<= 1;
            _range <<= 1;
            _bitsLeft--;
        }
        TestAndWriteOut();
    }

    public void WritePcmData(ReadOnlySpan<byte> alignedBytes)
    {
        // Flush pending arithmetic state cleanly (equivalent to end_of_slice_segment_flag=0 + pcm_alignment_zero_bit)
        FinishNoStopBit();
        EnsureCapacity(alignedBytes.Length);
        alignedBytes.CopyTo(_buf.AsSpan(_pos));
        _pos += alignedBytes.Length;
        // Re-initialize arithmetic engine for subsequent CTUs
        _low = 0;
        _range = 510;
        _bitsLeft = 23;
        _numBufferedBytes = 0;
        _bufferedByte = 0;
    }

    public void EncodeTruncatedRice(int value, int cRiceParam, int cMax)
    {
        int prefix = Math.Min(value >> cRiceParam, cMax >> cRiceParam);
        int maxPrefix = cMax >> cRiceParam;
        for (int i = 0; i < prefix; i++)
            EncodeBypass(1);
        if (prefix < maxPrefix)
        {
            EncodeBypass(0);
            if (cRiceParam > 0)
                EncodeBypassBits(value & ((1 << cRiceParam) - 1), cRiceParam);
        }
    }

    public void EncodeExpGolombBypass(int value, int k)
    {
        int v = value;
        int order = k;
        while (v >= (1 << order))
        {
            EncodeBypass(1);
            v -= 1 << order;
            order++;
        }
        EncodeBypass(0);
        if (order > 0)
            EncodeBypassBits(v, order);
    }

    public byte[] Finish()
    {
        if ((_low >> (32 - _bitsLeft)) != 0)
        {
            _bufferedByte++;
            WriteBufferedBytes(0x00);
        }
        else
        {
            WriteBufferedBytes(0xFF);
        }
        // HM / x265 TEncBinCABAC::finish(): write(m_low >> 8, 24 - m_bitsLeft), then 1 stop bit + align zero.
        int pendingBits = 24 - _bitsLeft;
        uint finalBits = _low << _bitsLeft;
        if (pendingBits >= 0 && pendingBits < 32)
            finalBits |= 1u << (31 - pendingBits);
        int totalBits = pendingBits + 1;
        while (totalBits > 0)
        {
            AppendByte((byte)((finalBits >> 24) & 0xFF));
            finalBits <<= 8;
            totalBits -= 8;
        }
        byte[] result = _buf.AsSpan(0, _pos).ToArray();
        ArrayPool<byte>.Shared.Return(_buf);
        _buf = [];
        _pos = 0;
        return result;
    }

    private void FinishNoStopBit()
    {
        if ((_low >> (32 - _bitsLeft)) != 0)
        {
            _bufferedByte++;
            WriteBufferedBytes(0x00);
        }
        else
        {
            WriteBufferedBytes(0xFF);
        }
        // Guarantee ivlOffset >= ivlCurrRange for pcm_flag=1 regardless of the first raw PCM byte's MSB.
        int pendingBits = 24 - _bitsLeft;
        uint finalBits = _low << _bitsLeft;
        if (pendingBits >= 0 && pendingBits < 32)
            finalBits |= 1u << (31 - pendingBits);
        int totalBits = pendingBits + 1;
        while (totalBits > 0)
        {
            AppendByte((byte)((finalBits >> 24) & 0xFF));
            finalBits <<= 8;
            totalBits -= 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TestAndWriteOut()
    {
        if (_bitsLeft < 12)
            WriteOut();
    }

    private void WriteOut()
    {
        uint leadByte = _low >> (24 - _bitsLeft);
        _bitsLeft += 8;
        _low &= (0xFFFFFFFFu >> _bitsLeft);

        if (leadByte == 0xFF)
        {
            _numBufferedBytes++;
        }
        else
        {
            if (_numBufferedBytes > 0)
            {
                uint carry = leadByte >> 8;
                byte byteVal = (byte)(_bufferedByte + carry);
                _bufferedByte = (byte)(leadByte & 0xFF);
                EnsureCapacity(_numBufferedBytes);
                _buf[_pos++] = byteVal;
                byte fill = carry != 0 ? (byte)0x00 : (byte)0xFF;
                while (_numBufferedBytes > 1)
                {
                    _buf[_pos++] = fill;
                    _numBufferedBytes--;
                }
            }
            else
            {
                _numBufferedBytes = 1;
                _bufferedByte = (byte)(leadByte & 0xFF);
            }
        }
    }

    private void WriteBufferedBytes(byte fill)
    {
        if (_numBufferedBytes > 0)
        {
            EnsureCapacity(_numBufferedBytes);
            _buf[_pos++] = _bufferedByte;
            while (_numBufferedBytes > 1)
            {
                _buf[_pos++] = fill;
                _numBufferedBytes--;
            }
            _numBufferedBytes = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RenormShift(uint range) =>
        BitOperations.LeadingZeroCount(range) - 23;
}

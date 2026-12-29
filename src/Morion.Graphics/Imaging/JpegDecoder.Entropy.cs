using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class JpegDecoder
{
    /// <summary>
    /// MSB 左對齊 64-bit 位元讀取器（有效位元恆置於 <c>_bitBuf</c> 最高 <c>_bitCount</c> 位元，低位補 0）。
    /// 支援 32-bit SWAR 無 <c>0xFF</c> 快路重填、無分支 <c>ReceiveExtend</c> 與 DC-only 跳過清零的 Baseline 區塊快速解碼。
    /// </summary>
    private ref struct BitReader(ReadOnlySpan<byte> data, int offset)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly ref byte _baseRef = ref MemoryMarshal.GetReference(data);
        private readonly int _len = data.Length;
        private int _offset = offset;
        private ulong _bitBuf = 0;
        private int _bitCount = 0;

        public int ByteOffset => _offset;

        public (ulong BitBuf, int BitCount) SaveState() => (_bitBuf, _bitCount);

        public void RestoreState(ulong bitBuf, int bitCount)
        {
            _bitBuf = bitBuf;
            _bitCount = bitCount;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureBits(int needed)
        {
            while (_bitCount < needed)
            {
                if (_bitCount == 0 && _offset + 8 <= _len)
                {
                    ulong w64 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref _baseRef, _offset));
                    if (BitConverter.IsLittleEndian) w64 = BinaryPrimitives.ReverseEndianness(w64);
                    ulong inv64 = ~w64;
                    if (((inv64 - 0x0101010101010101UL) & w64 & 0x8080808080808080UL) == 0)
                    {
                        _bitBuf = w64;
                        _bitCount = 64;
                        _offset += 8;
                        continue;
                    }
                }
                if (_bitCount <= 32 && _offset + 4 <= _len)
                {
                    uint word = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref _baseRef, _offset));
                    if (BitConverter.IsLittleEndian) word = BinaryPrimitives.ReverseEndianness(word);
                    uint inv = ~word;
                    if (((inv - 0x01010101u) & word & 0x80808080u) == 0)
                    {
                        _bitBuf |= (ulong)word << (32 - _bitCount);
                        _bitCount += 32;
                        _offset += 4;
                        continue;
                    }
                }

                uint nextByte = 0;
                if (_offset < _len)
                {
                    byte b = Unsafe.Add(ref _baseRef, _offset++);
                    if (b == 0xFF && _offset < _len)
                    {
                        byte b2 = Unsafe.Add(ref _baseRef, _offset);
                        if (b2 == 0x00)
                        {
                            _offset++;
                        }
                        else
                        {
                            _offset--;
                            _bitCount += 8;
                            continue;
                        }
                    }
                    nextByte = b;
                }
                _bitBuf |= (ulong)nextByte << (56 - _bitCount);
                _bitCount += 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadBits(int count)
        {
            if (count <= 0) return 0;
            if (_bitCount < count) EnsureBits(count);
            int v = (int)(_bitBuf >> (64 - count));
            _bitBuf <<= count;
            _bitCount -= count;
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReceiveExtend(int s)
        {
            if (s <= 0 || s > 15) return 0;
            if (_bitCount < s) EnsureBits(s);
            long sbuf = (long)_bitBuf;
            int v = (int)(_bitBuf >> (64 - s));
            _bitBuf <<= s;
            _bitCount -= s;
            return v + ((int)~(sbuf >> 63) & ((-1 << s) + 1));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int DecodeHuffman(HuffmanTable ht)
        {
            if (_bitCount < HuffmanTable.FastBits) EnsureBits(HuffmanTable.FastBits);
            int idxFast = (int)(_bitBuf >> (64 - HuffmanTable.FastBits));
            short entry = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(ht.FastLut), idxFast);
            if (entry >= 0)
            {
                int len = entry & 0x1F;
                _bitBuf <<= len;
                _bitCount -= len;
                return entry >> 5;
            }

            return DecodeHuffmanSlow(ht);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int DecodeHuffmanSlow(HuffmanTable ht)
        {
            int code = 0;
            for (int len = 1; len <= 16; len++)
            {
                code = (code << 1) | ReadBits(1);
                int maxC = ht.MaxCode[len];
                if (maxC >= 0 && code <= maxC)
                {
                    int idx = ht.ValPtr[len] + (code - ht.MinCode[len]);
                    return idx >= 0 && idx < ht.ValuesCount ? ht.Values[idx] : 0;
                }
            }
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RefillLocal32(int needed, ref ulong bitBuf, ref int bitCount, ref int offset)
        {
            if (bitCount <= 32 && offset + 4 <= _len)
            {
                uint word = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref _baseRef, offset));
                if (BitConverter.IsLittleEndian) word = BinaryPrimitives.ReverseEndianness(word);
                uint inv = ~word;
                if (((inv - 0x01010101u) & word & 0x80808080u) == 0)
                {
                    bitBuf |= (ulong)word << (32 - bitCount);
                    bitCount += 32;
                    offset += 4;
                    if (bitCount >= needed) return;
                }
            }
            _bitBuf = bitBuf;
            _bitCount = bitCount;
            _offset = offset;
            EnsureBits(needed);
            bitBuf = _bitBuf;
            bitCount = _bitCount;
            offset = _offset;
        }

        /// <summary>
        /// 解碼單一 8×8 Baseline MCU 區塊至 <paramref name="dstCoeffs"/>；
        /// 採暫存器駐留位元緩衝、10-bit FastAcLut（含快速 EOB）與 DC-only 跳過清零。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public byte DecodeBaselineBlock(
            HuffmanTable dcHt,
            HuffmanTable acHt,
            int[] qt,
            ref int dcPred,
            scoped Span<short> dstCoeffs)
        {
            ref short dcLutRef = ref MemoryMarshal.GetArrayDataReference(dcHt.FastLut);
            ref short acLutRef = ref MemoryMarshal.GetArrayDataReference(acHt.FastLut);
            ref int fastAcRef = ref MemoryMarshal.GetArrayDataReference(acHt.FastAcLut);
            ref int qtRef = ref MemoryMarshal.GetArrayDataReference(qt);
            ref int zzRef = ref MemoryMarshal.GetArrayDataReference(ZigZagToNatural);
            ref short dstRef = ref MemoryMarshal.GetReference(dstCoeffs);

            ulong bitBuf = _bitBuf;
            int bitCount = _bitCount;
            int offset = _offset;

            if (bitCount < 25) RefillLocal32(25, ref bitBuf, ref bitCount, ref offset);

            int dcCat;
            short dcEntry = Unsafe.Add(ref dcLutRef, (int)(bitBuf >> (64 - HuffmanTable.FastBits)));
            if (dcEntry >= 0)
            {
                int len = dcEntry & 0x1F;
                bitBuf <<= len;
                bitCount -= len;
                dcCat = dcEntry >> 5;
            }
            else
            {
                _bitBuf = bitBuf;
                _bitCount = bitCount;
                _offset = offset;
                dcCat = DecodeHuffmanSlow(dcHt);
                bitBuf = _bitBuf;
                bitCount = _bitCount;
                offset = _offset;
            }

            int diff = 0;
            if (dcCat > 0)
            {
                if (dcCat > 15) { _bitBuf = bitBuf; _bitCount = bitCount; _offset = offset; dstRef = 0; return 0; }
                if (bitCount < dcCat) RefillLocal32(dcCat, ref bitBuf, ref bitCount, ref offset);
                long sbuf = (long)bitBuf;
                int v = (int)(bitBuf >> (64 - dcCat));
                bitBuf <<= dcCat;
                bitCount -= dcCat;
                diff = v + ((int)~(sbuf >> 63) & ((-1 << dcCat) + 1));
            }
            dcPred += diff;
            short dcVal = (short)Math.Clamp(dcPred * qtRef, short.MinValue, short.MaxValue);

            if (bitCount < HuffmanTable.FastBits) RefillLocal32(HuffmanTable.FastBits, ref bitBuf, ref bitCount, ref offset);
            int firstFa = Unsafe.Add(ref fastAcRef, (int)(bitBuf >> (64 - HuffmanTable.FastBits)));
            if (firstFa != 0 && (firstFa >> 8) == 0)
            {
                int eobLen = firstFa & 0x0F;
                bitBuf <<= eobLen;
                bitCount -= eobLen;
                dstRef = dcVal;
                _bitBuf = bitBuf;
                _bitCount = bitCount;
                _offset = offset;
                return 0;
            }

            // Clear all 64 shorts with wide SIMD stores before populating AC coefficients.
            if (Avx512F.IsSupported)
            {
                Vector512<short>.Zero.StoreUnsafe(ref dstRef, 0);
                Vector512<short>.Zero.StoreUnsafe(ref dstRef, 32);
            }
            else if (Avx.IsSupported)
            {
                Vector256<short>.Zero.StoreUnsafe(ref dstRef, 0);
                Vector256<short>.Zero.StoreUnsafe(ref dstRef, 16);
                Vector256<short>.Zero.StoreUnsafe(ref dstRef, 32);
                Vector256<short>.Zero.StoreUnsafe(ref dstRef, 48);
            }
            else if (Vector128.IsHardwareAccelerated && dstCoeffs.Length >= 64)
            {
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 0);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 8);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 16);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 24);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 32);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 40);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 48);
                Vector128<short>.Zero.StoreUnsafe(ref dstRef, 56);
            }
            else
            {
                dstCoeffs.Clear();
            }

            dstRef = dcVal;
            byte hasAc = 0;
            int k = 1;
            int fa = firstFa;

            while (true)
            {
                while (fa != 0)
                {
                    int tot = fa & 0x0F;
                    bitBuf <<= tot;
                    bitCount -= tot;
                    int val = fa >> 8;
                    if (val == 0)
                    {
                        // Fast EOB
                        _bitBuf = bitBuf;
                        _bitCount = bitCount;
                        _offset = offset;
                        return hasAc;
                    }
                    k += (fa >> 4) & 0x0F;
                    if (k < 64)
                    {
                        Unsafe.Add(ref dstRef, Unsafe.Add(ref zzRef, k)) =
                            (short)Math.Clamp(val * Unsafe.Add(ref qtRef, k), short.MinValue, short.MaxValue);
                        hasAc = 1;
                    }
                    k++;
                    if (k >= 64)
                    {
                        _bitBuf = bitBuf;
                        _bitCount = bitCount;
                        _offset = offset;
                        return hasAc;
                    }
                    if (bitCount < HuffmanTable.FastBits) RefillLocal32(HuffmanTable.FastBits, ref bitBuf, ref bitCount, ref offset);
                    fa = Unsafe.Add(ref fastAcRef, (int)(bitBuf >> (64 - HuffmanTable.FastBits)));
                }

                if (bitCount < 25) RefillLocal32(25, ref bitBuf, ref bitCount, ref offset);
                int rs;
                short acEntry = Unsafe.Add(ref acLutRef, (int)(bitBuf >> (64 - HuffmanTable.FastBits)));
                if (acEntry >= 0)
                {
                    int len = acEntry & 0x1F;
                    bitBuf <<= len;
                    bitCount -= len;
                    rs = acEntry >> 5;
                }
                else
                {
                    _bitBuf = bitBuf;
                    _bitCount = bitCount;
                    _offset = offset;
                    rs = DecodeHuffmanSlow(acHt);
                    bitBuf = _bitBuf;
                    bitCount = _bitCount;
                    offset = _offset;
                }

                int r = rs >> 4;
                int s = rs & 0x0F;
                if (s == 0)
                {
                    if (r == 15) k += 15;
                    else break;
                }
                else
                {
                    k += r;
                    if (k < 64)
                    {
                        if (bitCount < s) RefillLocal32(s, ref bitBuf, ref bitCount, ref offset);
                        long sbuf = (long)bitBuf;
                        int v = (int)(bitBuf >> (64 - s));
                        bitBuf <<= s;
                        bitCount -= s;
                        v += (int)~(sbuf >> 63) & ((-1 << s) + 1);
                        if (v != 0)
                        {
                            Unsafe.Add(ref dstRef, Unsafe.Add(ref zzRef, k)) =
                                (short)Math.Clamp(v * Unsafe.Add(ref qtRef, k), short.MinValue, short.MaxValue);
                            hasAc = 1;
                        }
                    }
                }

                k++;
                if (k >= 64) break;
                if (bitCount < HuffmanTable.FastBits) RefillLocal32(HuffmanTable.FastBits, ref bitBuf, ref bitCount, ref offset);
                fa = Unsafe.Add(ref fastAcRef, (int)(bitBuf >> (64 - HuffmanTable.FastBits)));
            }

            _bitBuf = bitBuf;
            _bitCount = bitCount;
            _offset = offset;
            return hasAc;
        }

        public void AlignAndConsumeRestart()
        {
            _bitBuf = 0;
            _bitCount = 0;
            while (_offset + 1 < _data.Length)
            {
                if (_data[_offset] == 0xFF && _data[_offset + 1] >= 0xD0 && _data[_offset + 1] <= 0xD7)
                {
                    _offset += 2;
                    return;
                }
                if (_data[_offset] != 0xFF) break;
                _offset++;
            }
        }
    }
}

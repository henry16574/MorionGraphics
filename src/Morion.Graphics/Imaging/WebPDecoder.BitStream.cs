using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class WebPDecoder
{
    private static readonly int[] CodeLengthCodeOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    private static readonly byte[] Rev8 = BuildRev8Table();

    private static byte[] BuildRev8Table()
    {
        byte[] t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int v = i;
            int r = 0;
            for (int b = 0; b < 8; b++)
            {
                r = (r << 1) | (v & 1);
                v >>= 1;
            }
            t[i] = (byte)r;
        }
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReverseBits(int val, int bits)
    {
        if (bits <= 8)
            return Rev8[val & 0xFF] >> (8 - bits);
        return ((Rev8[val & 0xFF] << 8) | Rev8[(val >> 8) & 0xFF]) >> (16 - bits);
    }

    private static readonly (sbyte Dx, sbyte Dy)[] DistanceMap =
    [
        (0, 1),  (1, 0),  (1, 1),  (-1, 1), (0, 2),  (2, 0),  (1, 2),
        (-1, 2), (2, 1),  (-2, 1), (2, 2),  (-2, 2), (0, 3),  (3, 0),
        (1, 3),  (-1, 3), (3, 1),  (-3, 1), (2, 3),  (-2, 3), (3, 2),
        (-3, 2), (0, 4),  (4, 0),  (1, 4),  (-1, 4), (4, 1),  (-4, 1),
        (3, 3),  (-3, 3), (2, 4),  (-2, 4), (4, 2),  (-4, 2), (0, 5),
        (3, 4),  (-3, 4), (4, 3),  (-4, 3), (5, 0),  (1, 5),  (-1, 5),
        (5, 1),  (-5, 1), (2, 5),  (-2, 5), (5, 2),  (-5, 2), (4, 4),
        (-4, 4), (3, 5),  (-3, 5), (5, 3),  (-5, 3), (0, 6),  (6, 0),
        (1, 6),  (-1, 6), (6, 1),  (-6, 1), (2, 6),  (-2, 6), (6, 2),
        (-6, 2), (4, 5),  (-4, 5), (5, 4),  (-5, 4), (3, 6),  (-3, 6),
        (6, 3),  (-6, 3), (0, 7),  (7, 0),  (1, 7),  (-1, 7), (5, 5),
        (-5, 5), (7, 1),  (-7, 1), (4, 6),  (-4, 6), (6, 4),  (-6, 4),
        (2, 7),  (-2, 7), (7, 2),  (-7, 2), (3, 7),  (-3, 7), (7, 3),
        (-7, 3), (5, 6),  (-5, 6), (6, 5),  (-6, 5), (8, 0),  (4, 7),
        (-4, 7), (7, 4),  (-7, 4), (8, 1),  (8, 2),  (6, 6),  (-6, 6),
        (8, 3),  (5, 7),  (-5, 7), (7, 5),  (-7, 5), (8, 4),  (6, 7),
        (-6, 7), (7, 6),  (-7, 6), (8, 5),  (7, 7),  (-7, 7), (8, 6),
        (8, 7)
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddArgb(uint a, uint b)
    {
        uint lo = ((a & 0x00FF00FFu) + (b & 0x00FF00FFu)) & 0x00FF00FFu;
        uint hi = (((a >> 8) & 0x00FF00FFu) + ((b >> 8) & 0x00FF00FFu)) & 0x00FF00FFu;
        return lo | (hi << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint SelectPredictor(uint l, uint t, uint tl)
    {
        if (BitConverter.IsLittleEndian && Sse2.IsSupported)
        {
            Vector128<byte> vtl = Vector128.CreateScalar(tl).AsByte();
            ushort distL = Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(t).AsByte(), vtl).ToScalar();
            ushort distT = Sse2.SumAbsoluteDifferences(Vector128.CreateScalar(l).AsByte(), vtl).ToScalar();
            // RFC 9649 §3.7.1 / libwebp Select(T, L, TL): strictly pL < pT chooses L; ties choose T.
            return distL < distT ? l : t;
        }
        if (BitConverter.IsLittleEndian && AdvSimd.Arm64.IsSupported)
        {
            Vector64<byte> vtl = Vector64.CreateScalar(tl).AsByte();
            ushort distL = AdvSimd.Arm64.AddAcross(AdvSimd.AbsoluteDifference(Vector64.CreateScalar(t).AsByte(), vtl)).ToScalar();
            ushort distT = AdvSimd.Arm64.AddAcross(AdvSimd.AbsoluteDifference(Vector64.CreateScalar(l).AsByte(), vtl)).ToScalar();
            return distL < distT ? l : t;
        }
        return SelectPredictorScalar(l, t, tl);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint SelectPredictorScalar(uint l, uint t, uint tl)
    {
        int sDistL =
            Math.Abs((int)(t >> 24) - (int)(tl >> 24)) +
            Math.Abs((int)((t >> 16) & 0xFFu) - (int)((tl >> 16) & 0xFFu)) +
            Math.Abs((int)((t >> 8) & 0xFFu) - (int)((tl >> 8) & 0xFFu)) +
            Math.Abs((int)(t & 0xFFu) - (int)(tl & 0xFFu));
        int sDistT =
            Math.Abs((int)(l >> 24) - (int)(tl >> 24)) +
            Math.Abs((int)((l >> 16) & 0xFFu) - (int)((tl >> 16) & 0xFFu)) +
            Math.Abs((int)((l >> 8) & 0xFFu) - (int)((tl >> 8) & 0xFFu)) +
            Math.Abs((int)(l & 0xFFu) - (int)(tl & 0xFFu));
        return sDistL < sDistT ? l : t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ClampAddSubtractFull(uint l, uint t, uint tl)
    {
        if (BitConverter.IsLittleEndian && Sse41.IsSupported)
        {
            Vector128<short> vl = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(l).AsByte());
            Vector128<short> vt = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(t).AsByte());
            Vector128<short> vtl = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(tl).AsByte());
            Vector128<short> res = Sse2.Subtract(Sse2.Add(vl, vt), vtl);
            return Sse2.PackUnsignedSaturate(res, res).AsUInt32().ToScalar();
        }
        if (BitConverter.IsLittleEndian && AdvSimd.Arm64.IsSupported)
        {
            Vector128<short> vl = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(l).AsByte()).AsInt16();
            Vector128<short> vt = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(t).AsByte()).AsInt16();
            Vector128<short> vtl = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(tl).AsByte()).AsInt16();
            Vector128<short> res = AdvSimd.Subtract(AdvSimd.Add(vl, vt), vtl);
            return AdvSimd.ExtractNarrowingSaturateUnsignedLower(res).AsUInt32().ToScalar();
        }
        int b = Math.Clamp((int)(l & 0xFFu) + (int)(t & 0xFFu) - (int)(tl & 0xFFu), 0, 255);
        int g = Math.Clamp((int)((l >> 8) & 0xFFu) + (int)((t >> 8) & 0xFFu) - (int)((tl >> 8) & 0xFFu), 0, 255);
        int r = Math.Clamp((int)((l >> 16) & 0xFFu) + (int)((t >> 16) & 0xFFu) - (int)((tl >> 16) & 0xFFu), 0, 255);
        int a = Math.Clamp((int)(l >> 24) + (int)(t >> 24) - (int)(tl >> 24), 0, 255);
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ClampAddSubtractHalf(uint a, uint b)
    {
        if (BitConverter.IsLittleEndian && Sse41.IsSupported)
        {
            Vector128<short> va = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(a).AsByte());
            Vector128<short> vb = Sse41.ConvertToVector128Int16(Vector128.CreateScalar(b).AsByte());
            Vector128<short> diff = Sse2.Subtract(va, vb);
            Vector128<short> half = Sse2.ShiftRightArithmetic(Sse2.Subtract(diff, Sse2.ShiftRightArithmetic(diff, 15)), 1);
            Vector128<short> res = Sse2.Add(va, half);
            return Sse2.PackUnsignedSaturate(res, res).AsUInt32().ToScalar();
        }
        if (BitConverter.IsLittleEndian && AdvSimd.Arm64.IsSupported)
        {
            Vector128<short> va = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(a).AsByte()).AsInt16();
            Vector128<short> vb = AdvSimd.ZeroExtendWideningLower(Vector64.CreateScalar(b).AsByte()).AsInt16();
            Vector128<short> diff = AdvSimd.Subtract(va, vb);
            Vector128<short> half = AdvSimd.ShiftRightArithmetic(AdvSimd.Subtract(diff, AdvSimd.ShiftRightArithmetic(diff, 15)), 1);
            Vector128<short> res = AdvSimd.Add(va, half);
            return AdvSimd.ExtractNarrowingSaturateUnsignedLower(res).AsUInt32().ToScalar();
        }
        int c0 = (int)(a & 0xFFu); c0 = Math.Clamp(c0 + ((c0 - (int)(b & 0xFFu)) / 2), 0, 255);
        int c1 = (int)((a >> 8) & 0xFFu); c1 = Math.Clamp(c1 + ((c1 - (int)((b >> 8) & 0xFFu)) / 2), 0, 255);
        int c2 = (int)((a >> 16) & 0xFFu); c2 = Math.Clamp(c2 + ((c2 - (int)((b >> 16) & 0xFFu)) / 2), 0, 255);
        int c3 = (int)(a >> 24); c3 = Math.Clamp(c3 + ((c3 - (int)(b >> 24)) / 2), 0, 255);
        return ((uint)c3 << 24) | ((uint)c2 << 16) | ((uint)c1 << 8) | (uint)c0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadLengthOrDistanceNoFill(ref LsbBitReader br, int prefixCode)
    {
        if (prefixCode < 4) return prefixCode + 1;
        int extraBits = (prefixCode - 2) >> 1;
        int offset = (2 + (prefixCode & 1)) << extraBits;
        if (br.Bits < extraBits)
        {
            br.Fill();
            if (br.Bits < extraBits) ThrowUnexpectedEof();
        }
        int extra = Bmi2.X64.IsSupported
            ? (int)Bmi2.X64.ZeroHighBits(br.PeekRaw(), (ulong)extraBits)
            : (int)(br.PeekRaw() & ((1UL << extraBits) - 1UL));
        br.Consume(extraBits);
        return offset + extra + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PlaneCodeToDistance(int width, int planeCode)
    {
        if (planeCode > 120) return planeCode - 120;
        (sbyte dx, sbyte dy) = DistanceMap[planeCode - 1];
        int dist = dx + (dy * width);
        return dist < 1 ? 1 : dist;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DivCeilShift(int val, int bits) => bits == 0 ? val : (val + (1 << bits) - 1) >> bits;

    [DoesNotReturn]
    private static void ThrowUnexpectedEof() =>
        throw new InvalidOperationException("Unexpected end of VP8L bitstream.");

    [DoesNotReturn]
    private static void ThrowInvalidHuffmanCode() =>
        throw new InvalidOperationException("Invalid VP8L Huffman code.");

    private static HuffTable ReadHuffmanTree(ref LsbBitReader br, ref HuffArena arena, int alphabetSize, int rootBits)
    {
        if (br.ReadBits(1) == 1)
        {
            int numSymbols = br.ReadBits(1) + 1;
            int firstBits = br.ReadBits(1) == 1 ? 8 : 1;
            int s0 = br.ReadBits(firstBits);
            if (s0 >= alphabetSize) ThrowInvalidHuffmanCode();
            if (numSymbols == 1) return arena.AddSingle(s0);
            int s1 = br.ReadBits(8);
            if (s1 >= alphabetSize) ThrowInvalidHuffmanCode();
            return arena.AddPair(s0, s1);
        }

        int numCodeLengths = br.ReadBits(4) + 4;
        Span<int> clCodeLengths = stackalloc int[19];
        for (int i = 0; i < numCodeLengths; i++)
        {
            clCodeLengths[CodeLengthCodeOrder[i]] = br.ReadBits(3);
        }

        // Code-length alphabet has only 19 symbols with max code length 7 -> fits in small stackalloc table
        Span<uint> clTableBuf = stackalloc uint[128];
        HuffTable clTree = BuildSmallCodeLengthTable(clCodeLengths, clTableBuf);

        int maxSymbol = alphabetSize;
        if (br.ReadBits(1) == 1)
        {
            int lengthNBits = 2 + (2 * br.ReadBits(3));
            maxSymbol = br.ReadBits(lengthNBits) + 2;
            if (maxSymbol > alphabetSize)
                throw new InvalidOperationException("Invalid VP8L max_symbol exceeds alphabet size.");
        }

        int[]? rented = alphabetSize > 512 ? ArrayPool<int>.Shared.Rent(alphabetSize) : null;
        Span<int> codeLengths = rented is not null ? rented.AsSpan(0, alphabetSize) : stackalloc int[alphabetSize];
        codeLengths.Clear();
        try
        {
            ref uint clRef = ref MemoryMarshal.GetReference(clTableBuf);
            int sym = 0, prevNonZero = 8;
            while (sym < alphabetSize)
            {
                if (maxSymbol-- == 0) break;
                br.Fill();
                int cl = clTree.ReadSymbolNoFill(ref br, ref clRef);
                if (cl < 16)
                {
                    codeLengths[sym++] = cl;
                    if (cl > 0) prevNonZero = cl;
                }
                else
                {
                    int repeat = cl switch { 16 => br.ReadBits(2) + 3, 17 => br.ReadBits(3) + 3, _ => br.ReadBits(7) + 11 };
                    int fill = cl == 16 ? prevNonZero : 0;
                    int end = Math.Min(sym + repeat, alphabetSize);
                    codeLengths[sym..end].Fill(fill);
                    sym = end;
                }
            }
            return arena.AddFromCodeLengths(codeLengths, rootBits);
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static HuffTable BuildSmallCodeLengthTable(ReadOnlySpan<int> lengths, Span<uint> tableBuf)
    {
        int maxLen = 0, nonZeroCount = 0, singleSym = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            int l = lengths[i];
            if (l > 0) { nonZeroCount++; singleSym = i; if (l > maxLen) maxLen = l; }
        }
        if (nonZeroCount == 0)
        {
            tableBuf[0] = 0u;
            return new HuffTable(0, 0, 0);
        }
        if (nonZeroCount == 1)
        {
            tableBuf[0] = (uint)singleSym;
            return new HuffTable(0, 0, 0);
        }

        Span<int> blCount = stackalloc int[8];
        for (int i = 0; i < lengths.Length; i++)
        {
            int l = lengths[i];
            if (l > 0) blCount[l]++;
        }

        Span<int> nextCode = stackalloc int[8];
        int code = 0;
        for (int bits = 1; bits <= maxLen; bits++)
        {
            code = (code + blCount[bits - 1]) << 1;
            nextCode[bits] = code;
        }

        int size = 1 << maxLen;
        tableBuf[..size].Fill(0x80000000u);
        for (int s = 0; s < lengths.Length; s++)
        {
            int len = lengths[s];
            if (len <= 0) continue;
            int c = nextCode[len]++;
            if (c >= (1 << len)) ThrowInvalidHuffmanCode();
            int rev = ReverseBits(c, len);
            uint entry = ((uint)len << 16) | (uint)s;
            int step = 1 << len;
            for (int idx = rev; idx < size; idx += step)
            {
                tableBuf[idx] = entry;
            }
        }
        return new HuffTable(0, maxLen, size - 1);
    }

    private ref struct LsbBitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bytePos;
        private ulong _buf;
        private int _bits;

        public LsbBitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bytePos = 0;
            _buf = 0;
            _bits = 0;
        }

        public readonly int Bits => _bits;
        public readonly ReadOnlySpan<byte> Data => _data;
        public readonly int BytePos => _bytePos;
        public readonly ulong BitBuf => _buf;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Restore(int bytePos, ulong bitBuf, int bitCount)
        {
            _bytePos = bytePos;
            _buf = bitBuf;
            _bits = bitCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Fill()
        {
            if (_bits < 56)
            {
                int pos = _bytePos;
                int len = _data.Length;
                if (BitConverter.IsLittleEndian && pos + 8 <= len)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_data), pos));
                    _buf |= word << _bits;
                    _bytePos = pos + ((63 - _bits) >> 3);
                    _bits |= 56;
                    return;
                }
                FillSlow();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FillSlow()
        {
            int len = _data.Length;
            while (_bits <= 55 && _bytePos < len)
            {
                _buf |= (ulong)_data[_bytePos++] << _bits;
                _bits += 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ulong PeekRaw() => _buf;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Consume(int count)
        {
            _buf >>= count;
            _bits -= count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadBits(int count)
        {
            if (count == 0) return 0;
            if (_bits < count)
            {
                Fill();
                if (_bits < count) ThrowUnexpectedEof();
            }
            int val = Bmi2.X64.IsSupported
                ? (int)Bmi2.X64.ZeroHighBits(_buf, (ulong)count)
                : (int)(_buf & ((1UL << count) - 1UL));
            _buf >>= count;
            _bits -= count;
            return val;
        }
    }

    private struct HuffArena
    {
        public uint[] Buffer;
        public int Count;

        public HuffArena(int initialCapacity)
        {
            Buffer = ArrayPool<uint>.Shared.Rent(initialCapacity);
            Count = 0;
        }

        public void Dispose()
        {
            if (Buffer.Length > 0)
            {
                ArrayPool<uint>.Shared.Return(Buffer);
                Buffer = [];
            }
            Count = 0;
        }

        private int Reserve(int size)
        {
            int offset = Count;
            int needed = offset + size;
            if (needed > Buffer.Length)
            {
                int newCap = Math.Max(needed, Buffer.Length * 2);
                uint[] next = ArrayPool<uint>.Shared.Rent(newCap);
                Buffer.AsSpan(0, offset).CopyTo(next);
                ArrayPool<uint>.Shared.Return(Buffer);
                Buffer = next;
            }
            Count = needed;
            return offset;
        }

        public HuffTable AddSingle(int sym)
        {
            int offset = Reserve(1);
            Buffer[offset] = (uint)sym;
            return new HuffTable(offset, 0, 0);
        }

        public HuffTable AddPair(int s0, int s1)
        {
            int offset = Reserve(2);
            Buffer[offset] = (1u << 16) | (uint)s0;
            Buffer[offset + 1] = (1u << 16) | (uint)s1;
            return new HuffTable(offset, 1, 1);
        }

        public HuffTable AddFromCodeLengths(ReadOnlySpan<int> lengths, int maxRootBits)
        {
            Span<int> blCount = stackalloc int[16];
            int maxLen = 0, nonZeroCount = 0, singleSym = 0, lastNonZero = -1;
            for (int i = 0; i < lengths.Length; i++)
            {
                int l = lengths[i];
                if (l > 0)
                {
                    if (l > 15) ThrowInvalidHuffmanCode();
                    blCount[l]++;
                    nonZeroCount++;
                    singleSym = i;
                    lastNonZero = i;
                    if (l > maxLen) maxLen = l;
                }
            }
            if (nonZeroCount == 0) return AddSingle(0);
            if (nonZeroCount == 1) return AddSingle(singleSym);

            Span<int> nextCode = stackalloc int[16];
            int code = 0;
            for (int bits = 1; bits <= maxLen; bits++)
            {
                code = (code + blCount[bits - 1]) << 1;
                nextCode[bits] = code;
            }

            int rootBits = Math.Min(maxRootBits, maxLen);
            int rootSize = 1 << rootBits;
            int activeLen = lastNonZero + 1;

            if (maxLen <= rootBits)
            {
                int offset = Reserve(rootSize);
                Span<uint> rootSpan = Buffer.AsSpan(offset, rootSize);
                rootSpan.Fill(0x80000000u);

                for (int s = 0; s < activeLen; s++)
                {
                    int len = lengths[s];
                    if (len <= 0) continue;
                    int c = nextCode[len]++;
                    if (c >= (1 << len)) ThrowInvalidHuffmanCode();
                    int rev = ReverseBits(c, len);
                    uint entry = ((uint)len << 16) | (uint)s;
                    int step = 1 << len;
                    for (int idx = rev; idx < rootSize; idx += step)
                    {
                        rootSpan[idx] = entry;
                    }
                }
                return new HuffTable(offset, rootBits, rootSize - 1);
            }

            // 2-level O(1) lookup table when maxLen > rootBits (maxLen <= 15)
            Span<int> scanCode = stackalloc int[16];
            nextCode.CopyTo(scanCode);
            Span<byte> subMaxBits = stackalloc byte[rootSize];
            subMaxBits.Clear();

            for (int s = 0; s < activeLen; s++)
            {
                int len = lengths[s];
                if (len <= rootBits) continue;
                int c = scanCode[len]++;
                if (c >= (1 << len)) ThrowInvalidHuffmanCode();
                int rootIdx = ReverseBits(c >> (len - rootBits), rootBits);
                byte subLen = (byte)(len - rootBits);
                if (subLen > subMaxBits[rootIdx]) subMaxBits[rootIdx] = subLen;
            }

            int totalSize = rootSize;
            for (int r = 0; r < rootSize; r++)
            {
                if (subMaxBits[r] > 0) totalSize += 1 << subMaxBits[r];
            }

            int baseOffset = Reserve(totalSize);
            Span<uint> tableSpan = Buffer.AsSpan(baseOffset, totalSize);
            tableSpan.Fill(0x80000000u);

            int nextSubRel = rootSize;
            for (int r = 0; r < rootSize; r++)
            {
                int sb = subMaxBits[r];
                if (sb > 0)
                {
                    tableSpan[r] = 0x80000000u | ((uint)sb << 24) | (uint)nextSubRel;
                    nextSubRel += 1 << sb;
                }
            }

            for (int s = 0; s < activeLen; s++)
            {
                int len = lengths[s];
                if (len <= 0) continue;
                int c = nextCode[len]++;
                if (c >= (1 << len)) ThrowInvalidHuffmanCode();

                uint entry = ((uint)len << 16) | (uint)s;
                if (len <= rootBits)
                {
                    int rev = ReverseBits(c, len);
                    int step = 1 << len;
                    for (int idx = rev; idx < rootSize; idx += step)
                    {
                        tableSpan[idx] = entry;
                    }
                }
                else
                {
                    int subLen = len - rootBits;
                    int rootIdx = ReverseBits(c >> subLen, rootBits);
                    uint rootEntry = tableSpan[rootIdx];
                    int sb = (int)((rootEntry >> 24) & 0x7Fu);
                    int subRel = (int)(rootEntry & 0x00FFFFFFu);
                    int subRev = ReverseBits(c & ((1 << subLen) - 1), subLen);
                    int subSize = 1 << sb;
                    int step = 1 << subLen;
                    for (int idx = subRev; idx < subSize; idx += step)
                    {
                        tableSpan[subRel + idx] = entry;
                    }
                }
            }

            return new HuffTable(baseOffset, rootBits, rootSize - 1);
        }
    }

    private readonly struct HuffTable
    {
        public readonly int Offset;
        public readonly int RootBits;
        public readonly int RootMask;

        public HuffTable(int offset, int rootBits, int rootMask)
        {
            Offset = offset;
            RootBits = rootBits;
            RootMask = rootMask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadSymbolNoFill(ref LsbBitReader br, ref uint arenaRef)
        {
            uint entry = Unsafe.Add(ref arenaRef, Offset + ((int)br.PeekRaw() & RootMask));
            if ((int)entry >= 0)
            {
                int len = (int)(entry >> 16);
                if (br.Bits < len) ThrowUnexpectedEof();
                br.Consume(len);
                return (int)(entry & 0xFFFFu);
            }
            return ReadSymbolSubTable(ref br, ref arenaRef, entry);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ReadSymbolSubTable(ref LsbBitReader br, ref uint arenaRef, uint rootEntry)
        {
            int subBits = (int)((rootEntry >> 24) & 0x7Fu);
            if (subBits == 0) ThrowInvalidHuffmanCode();
            int subRel = (int)(rootEntry & 0x00FFFFFFu);
            int subIdx = (int)(br.PeekRaw() >> RootBits) & ((1 << subBits) - 1);
            uint subEntry = Unsafe.Add(ref arenaRef, Offset + subRel + subIdx);
            if ((int)subEntry < 0) ThrowInvalidHuffmanCode();
            int len = (int)(subEntry >> 16);
            if (br.Bits < len) ThrowUnexpectedEof();
            br.Consume(len);
            return (int)(subEntry & 0xFFFFu);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static uint LookupSubTableEntry(ref uint tableRef, uint rootEntry, ulong bitBuf, int rootBits)
        {
            int subBits = (int)((rootEntry >> 24) & 0x7Fu);
            if (subBits == 0) ThrowInvalidHuffmanCode();
            int subRel = (int)(rootEntry & 0x00FFFFFFu);
            int subIdx = (int)(bitBuf >> rootBits) & ((1 << subBits) - 1);
            uint subEntry = Unsafe.Add(ref tableRef, subRel + subIdx);
            if ((int)subEntry < 0) ThrowInvalidHuffmanCode();
            return subEntry;
        }
    }

    private readonly struct HuffGroup
    {
        public readonly HuffTable Green;
        public readonly HuffTable Red;
        public readonly HuffTable Blue;
        public readonly HuffTable Alpha;
        public readonly HuffTable Dist;

        public HuffGroup(HuffTable green, HuffTable red, HuffTable blue, HuffTable alpha, HuffTable dist)
        {
            Green = green;
            Red = red;
            Blue = blue;
            Alpha = alpha;
            Dist = dist;
        }
    }
}

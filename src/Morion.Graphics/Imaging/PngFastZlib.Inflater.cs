using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class PngFastZlib
{
    private const int LitRootBits = 11;
    private const int LitRootSize = 1 << LitRootBits; // 2048
    private const int LitRootMask = LitRootSize - 1;
    private const int LitLutCap = 3072;

    private const int DistRootBits = 9;
    private const int DistRootSize = 1 << DistRootBits; // 512
    private const int DistRootMask = DistRootSize - 1;
    private const int DistLutCap = 1024;

    private const int ClRootBits = 7;
    private const int ClRootSize = 1 << ClRootBits; // 128
    private const int ClRootMask = ClRootSize - 1;

    private const uint FlagLiteral = 0x8000_0000u;
    private const uint FlagSubTable = 0x4000_0000u;
    private const uint FlagEob = 0x2000_0000u;

    private static ReadOnlySpan<ushort> LengthBase =>
    [
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
        35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258
    ];

    private static ReadOnlySpan<byte> LengthExtra =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
        3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
    ];

    private static ReadOnlySpan<ushort> DistBase =>
    [
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
        257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577
    ];

    private static ReadOnlySpan<byte> DistExtra =>
    [
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
        7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
    ];

    private static ReadOnlySpan<byte> CodeLenOrder =>
    [
        16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
    ];

    private static readonly uint[] FixedLitLut = BuildFixedLitLut();
    private static readonly uint[] FixedDistLut = BuildFixedDistLut();

    private static uint[] BuildFixedLitLut()
    {
        Span<byte> lengths = stackalloc byte[288];
        lengths.Slice(0, 144).Fill(8);
        lengths.Slice(144, 112).Fill(9);
        lengths.Slice(256, 24).Fill(7);
        lengths.Slice(280, 8).Fill(8);
        uint[] lut = new uint[LitLutCap];
        _ = TryBuildLitTable(lengths, lut);
        return lut;
    }

    private static uint[] BuildFixedDistLut()
    {
        Span<byte> lengths = stackalloc byte[32];
        lengths.Fill(5);
        uint[] lut = new uint[DistLutCap];
        _ = TryBuildDistTable(lengths, lut);
        return lut;
    }

    /// <summary>
    /// 高速純託管 Zlib（RFC 1950 + 1951）解壓縮：
    /// 支援 Stored / Fixed / Dynamic Huffman、多字面量展開、16-byte SIMD 匹配複製與 AVX2 Adler-32 校驗。
    /// 若遇不支援標記（例如 <c>FDICT</c>）或損毀資料則回傳 <c>false</c>，呼叫端可安全回退至 <see cref="System.IO.Compression.ZLibStream"/>。
    /// </summary>
    internal static bool TryDecompressZlib(ReadOnlySpan<byte> zlibData, Span<byte> output, int expectedBytes, out int bytesWritten)
    {
        bytesWritten = 0;
        if (zlibData.Length < 6 || expectedBytes < 0 || output.Length < expectedBytes)
            return false;

        byte cmf = zlibData[0];
        byte flg = zlibData[1];
        if ((cmf & 0x0F) != 8 || (cmf >> 4) > 7 || (((cmf << 8) | flg) % 31) != 0)
            return false;
        if ((flg & 0x20) != 0) // FDICT preset dictionary
            return false;

        int payloadEnd = zlibData.Length - 4;
        int fastSrcEnd = payloadEnd - 8;
        int fastDstEnd = output.Length - 306; // allows up to 48-byte slack writes after 258-byte max match

        int srcPos = 2;
        int dstPos = 0;
        ulong bitBuf = 0;
        int bitCount = 0;

        ref byte srcRef = ref MemoryMarshal.GetReference(zlibData);
        ref byte dstRef = ref MemoryMarshal.GetReference(output);

        Span<uint> dynLitLut = stackalloc uint[LitLutCap];
        Span<uint> dynDistLut = stackalloc uint[DistLutCap];
        Span<uint> clLut = stackalloc uint[ClRootSize];
        Span<byte> codeLengths = stackalloc byte[320];
        Span<byte> clLengths = stackalloc byte[19];

        bool isFinal = false;
        while (!isFinal)
        {
            FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 3);
            if (bitCount < 3) return false;

            isFinal = (bitBuf & 1UL) != 0;
            uint btype = (uint)((bitBuf >> 1) & 3UL);
            bitBuf >>= 3;
            bitCount -= 3;

            if (btype == 0) // Stored block
            {
                int drop = bitCount & 7;
                bitBuf >>= drop;
                bitCount -= drop;
                srcPos -= bitCount >> 3;
                bitBuf = 0;
                bitCount = 0;

                if (srcPos + 4 > payloadEnd) return false;
                ushort len = BinaryPrimitives.ReadUInt16LittleEndian(zlibData.Slice(srcPos, 2));
                ushort nlen = BinaryPrimitives.ReadUInt16LittleEndian(zlibData.Slice(srcPos + 2, 2));
                srcPos += 4;
                if ((ushort)~len != nlen || srcPos + len > payloadEnd || dstPos + len > expectedBytes)
                    return false;

                zlibData.Slice(srcPos, len).CopyTo(output.Slice(dstPos, len));
                srcPos += len;
                dstPos += len;
                continue;
            }

            if (btype == 1)
            {
                if (!InflateHuffmanBlock(ref srcRef, payloadEnd, fastSrcEnd, ref srcPos, ref bitBuf, ref bitCount,
                    ref dstRef, expectedBytes, fastDstEnd, ref dstPos, FixedLitLut, FixedDistLut))
                    return false;
            }
            else if (btype == 2)
            {
                if (!TryReadDynamicTables(
                    ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount,
                    clLengths, clLut, codeLengths, dynLitLut, dynDistLut))
                    return false;

                if (!InflateHuffmanBlock(ref srcRef, payloadEnd, fastSrcEnd, ref srcPos, ref bitBuf, ref bitCount,
                    ref dstRef, expectedBytes, fastDstEnd, ref dstPos, dynLitLut, dynDistLut))
                    return false;
            }
            else
            {
                return false;
            }
        }

        // Byte-align stream and verify Adler-32 trailer.
        int tailDrop = bitCount & 7;
        bitBuf >>= tailDrop;
        bitCount -= tailDrop;
        srcPos -= bitCount >> 3;
        if (srcPos < 2 || srcPos + 4 > zlibData.Length) return false;

        uint expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(zlibData.Slice(srcPos, 4));
        if (dstPos != expectedBytes) return false;
        uint actualAdler = ComputeAdler32(output[..dstPos]);
        if (actualAdler != expectedAdler) return false;

        bytesWritten = dstPos;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool InflateHuffmanBlock(
        ref byte srcRef, int payloadEnd, int fastSrcEnd, ref int srcPosRef, ref ulong bitBufRef, ref int bitCountRef,
        ref byte dstRef, int expectedBytes, int fastDstEnd, ref int dstPosRef,
        ReadOnlySpan<uint> litSpan, ReadOnlySpan<uint> distSpan)
    {
        int srcPos = srcPosRef;
        ulong bitBuf = bitBufRef;
        int bitCount = bitCountRef;
        int dstPos = dstPosRef;
        ref uint litRef = ref MemoryMarshal.GetReference(litSpan);
        ref uint distRef = ref MemoryMarshal.GetReference(distSpan);
        bool hitEob = false;

        // Fast inner loop with branchless 64-bit refill, 3x literal unrolling, and 16-byte SIMD match copy.
        while (srcPos <= fastSrcEnd && dstPos <= fastDstEnd)
        {
            bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, srcPos)) << bitCount;
            srcPos += (63 - bitCount) >> 3;
            bitCount |= 56;

            uint e = Unsafe.Add(ref litRef, (int)bitBuf & LitRootMask);
            if ((int)e < 0)
            {
                Unsafe.Add(ref dstRef, dstPos++) = (byte)e;
                int l1 = (int)(e >> 16) & 31;
                bitBuf >>= l1;
                bitCount -= l1;

                uint e2 = Unsafe.Add(ref litRef, (int)bitBuf & LitRootMask);
                if ((int)e2 < 0)
                {
                    Unsafe.Add(ref dstRef, dstPos++) = (byte)e2;
                    int l2 = (int)(e2 >> 16) & 31;
                    bitBuf >>= l2;
                    bitCount -= l2;

                    uint e3 = Unsafe.Add(ref litRef, (int)bitBuf & LitRootMask);
                    if ((int)e3 < 0)
                    {
                        Unsafe.Add(ref dstRef, dstPos++) = (byte)e3;
                        int l3 = (int)(e3 >> 16) & 31;
                        bitBuf >>= l3;
                        bitCount -= l3;
                        continue;
                    }
                    e = e3;
                }
                else
                {
                    e = e2;
                }
            }

            if ((e & FlagSubTable) != 0)
            {
                bitBuf >>= LitRootBits;
                bitCount -= LitRootBits;
                int subOff = (int)(e & 0xFFFFu);
                int subBits = (int)(e >> 16) & 0xF;
                e = Unsafe.Add(ref litRef, subOff + ((int)bitBuf & ((1 << subBits) - 1)));
                if ((int)e < 0)
                {
                    Unsafe.Add(ref dstRef, dstPos++) = (byte)e;
                    int lSub = (int)(e >> 16) & 31;
                    bitBuf >>= lSub;
                    bitCount -= lSub;
                    continue;
                }
            }

            if ((e & FlagEob) != 0)
            {
                int lEob = (int)(e >> 16) & 31;
                bitBuf >>= lEob;
                bitCount -= lEob;
                hitEob = true;
                break;
            }

            // Length symbol
            int lenCodeLen = (int)(e >> 16) & 31;
            int lenExtra = (int)(e >> 21) & 0xF;
            if (lenCodeLen == 0) return false;
            bitBuf >>= lenCodeLen;
            bitCount -= lenCodeLen;
            int matchLen = (int)(e & 0xFFFFu);
            if (lenExtra > 0)
            {
                uint extra = ReadLowBits(bitBuf, lenExtra);
                matchLen += (int)extra;
                bitBuf >>= lenExtra;
                bitCount -= lenExtra;
            }

            if (bitCount < 28)
            {
                if (srcPos <= fastSrcEnd)
                {
                    bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, srcPos)) << bitCount;
                    srcPos += (63 - bitCount) >> 3;
                    bitCount |= 56;
                }
                else
                {
                    FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 28);
                }
            }

            uint de = Unsafe.Add(ref distRef, (int)bitBuf & DistRootMask);
            if ((de & FlagSubTable) != 0)
            {
                bitBuf >>= DistRootBits;
                bitCount -= DistRootBits;
                int dSubOff = (int)(de & 0xFFFFu);
                int dSubBits = (int)(de >> 16) & 0xF;
                de = Unsafe.Add(ref distRef, dSubOff + ((int)bitBuf & ((1 << dSubBits) - 1)));
            }

            int dCodeLen = (int)(de >> 16) & 31;
            int dExtra = (int)(de >> 21) & 0xF;
            if (dCodeLen == 0 || bitCount < dCodeLen + dExtra) return false;
            bitBuf >>= dCodeLen;
            bitCount -= dCodeLen;
            int dist = (int)(de & 0xFFFFu);
            if (dExtra > 0)
            {
                uint extra = ReadLowBits(bitBuf, dExtra);
                dist += (int)extra;
                bitBuf >>= dExtra;
                bitCount -= dExtra;
            }

            if (dist <= 0 || dist > dstPos || dstPos + matchLen > expectedBytes)
                return false;

            CopyMatchFast(ref dstRef, dstPos, dist, matchLen);
            dstPos += matchLen;
        }

        // Safe tail loop for final bytes near EOF or output end (no slack stores).
        while (!hitEob)
        {
            FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 20);
            if (bitCount <= 0) return false;

            uint e = Unsafe.Add(ref litRef, (int)bitBuf & LitRootMask);
            if ((e & FlagSubTable) != 0)
            {
                if (bitCount < LitRootBits) return false;
                bitBuf >>= LitRootBits;
                bitCount -= LitRootBits;
                int subOff = (int)(e & 0xFFFFu);
                int subBits = (int)(e >> 16) & 0xF;
                e = Unsafe.Add(ref litRef, subOff + ((int)bitBuf & ((1 << subBits) - 1)));
            }

            int codeLen = (int)(e >> 16) & 31;
            if (codeLen == 0 || bitCount < codeLen) return false;
            bitBuf >>= codeLen;
            bitCount -= codeLen;

            if ((int)e < 0)
            {
                if (dstPos >= expectedBytes) return false;
                Unsafe.Add(ref dstRef, dstPos++) = (byte)e;
                continue;
            }

            if ((e & FlagEob) != 0)
            {
                hitEob = true;
                break;
            }

            int lenExtra = (int)(e >> 21) & 0xF;
            if (bitCount < lenExtra) return false;
            int matchLen = (int)(e & 0xFFFFu);
            if (lenExtra > 0)
            {
                matchLen += (int)ReadLowBits(bitBuf, lenExtra);
                bitBuf >>= lenExtra;
                bitCount -= lenExtra;
            }

            FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 28);
            uint de = Unsafe.Add(ref distRef, (int)bitBuf & DistRootMask);
            if ((de & FlagSubTable) != 0)
            {
                if (bitCount < DistRootBits) return false;
                bitBuf >>= DistRootBits;
                bitCount -= DistRootBits;
                int dSubOff = (int)(de & 0xFFFFu);
                int dSubBits = (int)(de >> 16) & 0xF;
                de = Unsafe.Add(ref distRef, dSubOff + ((int)bitBuf & ((1 << dSubBits) - 1)));
            }

            int dCodeLen = (int)(de >> 16) & 31;
            int dExtra = (int)(de >> 21) & 0xF;
            if (dCodeLen == 0 || bitCount < dCodeLen + dExtra) return false;
            bitBuf >>= dCodeLen;
            bitCount -= dCodeLen;
            int dist = (int)(de & 0xFFFFu);
            if (dExtra > 0)
            {
                dist += (int)ReadLowBits(bitBuf, dExtra);
                bitBuf >>= dExtra;
                bitCount -= dExtra;
            }

            if (dist <= 0 || dist > dstPos || dstPos + matchLen > expectedBytes)
                return false;

            CopyMatchExact(ref dstRef, dstPos, dist, matchLen);
            dstPos += matchLen;
        }

        srcPosRef = srcPos;
        bitBufRef = bitBuf;
        bitCountRef = bitCount;
        dstPosRef = dstPos;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadLowBits(ulong bitBuf, int count) =>
        Bmi2.IsSupported ? Bmi2.ZeroHighBits((uint)bitBuf, (uint)count) : (uint)bitBuf & ((1u << count) - 1u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillSafe(ref byte srcRef, int payloadEnd, ref int srcPos, ref ulong bitBuf, ref int bitCount, int needed)
    {
        while (bitCount < needed && srcPos < payloadEnd)
        {
            bitBuf |= (ulong)Unsafe.Add(ref srcRef, srcPos++) << bitCount;
            bitCount += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatchFast(ref byte dstRef, int dstPos, int dist, int length)
    {
        ref byte dst = ref Unsafe.Add(ref dstRef, dstPos);
        ref byte src = ref Unsafe.Add(ref dstRef, dstPos - dist);
        if (dist >= 32 && Avx.IsSupported)
        {
            Vector256.LoadUnsafe(ref src).StoreUnsafe(ref dst);
            if (length <= 32) return;
            for (int off = 32; off < length; off += 32)
                Vector256.LoadUnsafe(ref Unsafe.Add(ref src, off)).StoreUnsafe(ref Unsafe.Add(ref dst, off));
            return;
        }

        if (dist >= 16)
        {
            Vector128.LoadUnsafe(ref src).StoreUnsafe(ref dst);
            if (length <= 16) return;
            for (int off = 16; off < length; off += 16)
                Vector128.LoadUnsafe(ref Unsafe.Add(ref src, off)).StoreUnsafe(ref Unsafe.Add(ref dst, off));
            return;
        }

        if (dist == 1)
        {
            Vector128<byte> fill = Vector128.Create(src);
            fill.StoreUnsafe(ref dst);
            if (length <= 16) return;
            for (int off = 16; off < length; off += 16)
                fill.StoreUnsafe(ref Unsafe.Add(ref dst, off));
            return;
        }

        if (dist == 4)
        {
            Vector128<byte> fill = Vector128.Create(Unsafe.ReadUnaligned<uint>(ref src)).AsByte();
            fill.StoreUnsafe(ref dst);
            if (length <= 16) return;
            for (int off = 16; off < length; off += 16)
                fill.StoreUnsafe(ref Unsafe.Add(ref dst, off));
            return;
        }

        if (dist == 2)
        {
            Vector128<byte> fill = Vector128.Create(Unsafe.ReadUnaligned<ushort>(ref src)).AsByte();
            fill.StoreUnsafe(ref dst);
            if (length <= 16) return;
            for (int off = 16; off < length; off += 16)
                fill.StoreUnsafe(ref Unsafe.Add(ref dst, off));
            return;
        }

        if (dist == 8)
        {
            Vector128<byte> fill = Vector128.Create(Unsafe.ReadUnaligned<ulong>(ref src)).AsByte();
            fill.StoreUnsafe(ref dst);
            if (length <= 16) return;
            for (int off = 16; off < length; off += 16)
                fill.StoreUnsafe(ref Unsafe.Add(ref dst, off));
            return;
        }

        // 2 <= dist < 16: expand to exact multiple `step` in [16..30], then copy `step` bytes per iter using 1 or 2 SIMD stores.
        int step = ((16 + dist - 1) / dist) * dist; // always 16 <= step <= 30
        int copied = 0;
        int initEnd = Math.Min(step, length);
        while (copied < initEnd)
        {
            // 使用預先偏移的 src（非負偏移 copied），避免傳入負 int 偏移至 Unsafe.Add（在 Android Mono x64 JIT 會零擴展為 +4GB 觸發 SIGSEGV）。
            Unsafe.Add(ref dst, copied) = Unsafe.Add(ref src, copied);
            copied++;
        }
        if (copied >= length) return;

        for (; copied < length; copied += step)
        {
            Vector128.LoadUnsafe(ref Unsafe.Add(ref dst, copied - step)).StoreUnsafe(ref Unsafe.Add(ref dst, copied));
            if (step > 16)
            {
                Vector128.LoadUnsafe(ref Unsafe.Add(ref dst, copied - 16)).StoreUnsafe(ref Unsafe.Add(ref dst, copied + step - 16));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatchExact(ref byte dstRef, int dstPos, int dist, int length)
    {
        ref byte dst = ref Unsafe.Add(ref dstRef, dstPos);
        ref byte src = ref Unsafe.Add(ref dstRef, dstPos - dist);
        if (dist >= length)
        {
            Unsafe.CopyBlockUnaligned(ref dst, ref src, (uint)length);
            return;
        }
        for (int i = 0; i < length; i++)
            Unsafe.Add(ref dst, i) = Unsafe.Add(ref src, i);
    }

    private static bool TryReadDynamicTables(
        ref byte srcRef, int payloadEnd, ref int srcPos, ref ulong bitBuf, ref int bitCount,
        Span<byte> clLengths, Span<uint> clLut, Span<byte> codeLengths,
        Span<uint> litLut, Span<uint> distLut)
    {
        FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 14);
        if (bitCount < 14) return false;
        int hlit = (int)(bitBuf & 0x1F) + 257;
        int hdist = (int)((bitBuf >> 5) & 0x1F) + 1;
        int hclen = (int)((bitBuf >> 10) & 0x0F) + 4;
        bitBuf >>= 14;
        bitCount -= 14;
        if (hlit > 286 || hdist > 30) return false;

        clLengths.Clear();
        for (int i = 0; i < hclen; i++)
        {
            FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 3);
            if (bitCount < 3) return false;
            clLengths[CodeLenOrder[i]] = (byte)(bitBuf & 7);
            bitBuf >>= 3;
            bitCount -= 3;
        }

        if (!TryBuildSimpleLut(clLengths, ClRootBits, clLut))
            return false;

        int totalCodes = hlit + hdist;
        int idx = 0;
        while (idx < totalCodes)
        {
            FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 15);
            if (bitCount <= 0) return false;
            uint ce = clLut[(int)bitBuf & ClRootMask];
            int cLen = (int)(ce >> 16) & 31;
            if (cLen == 0 || bitCount < cLen) return false;
            int sym = (int)(ce & 0xFF);
            bitBuf >>= cLen;
            bitCount -= cLen;

            if (sym < 16)
            {
                codeLengths[idx++] = (byte)sym;
            }
            else if (sym == 16)
            {
                if (idx == 0) return false;
                FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 2);
                if (bitCount < 2) return false;
                int rep = 3 + (int)(bitBuf & 3);
                bitBuf >>= 2;
                bitCount -= 2;
                if (idx + rep > totalCodes) return false;
                byte prev = codeLengths[idx - 1];
                codeLengths.Slice(idx, rep).Fill(prev);
                idx += rep;
            }
            else if (sym == 17)
            {
                FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 3);
                if (bitCount < 3) return false;
                int rep = 3 + (int)(bitBuf & 7);
                bitBuf >>= 3;
                bitCount -= 3;
                if (idx + rep > totalCodes) return false;
                codeLengths.Slice(idx, rep).Clear();
                idx += rep;
            }
            else
            {
                FillSafe(ref srcRef, payloadEnd, ref srcPos, ref bitBuf, ref bitCount, 7);
                if (bitCount < 7) return false;
                int rep = 11 + (int)(bitBuf & 0x7F);
                bitBuf >>= 7;
                bitCount -= 7;
                if (idx + rep > totalCodes) return false;
                codeLengths.Slice(idx, rep).Clear();
                idx += rep;
            }
        }

        if (codeLengths[256] == 0) return false;
        if (!TryBuildLitTable(codeLengths[..hlit], litLut)) return false;
        return TryBuildDistTable(codeLengths.Slice(hlit, hdist), distLut);
    }

    private static bool TryBuildSimpleLut(ReadOnlySpan<byte> lengths, int rootBits, Span<uint> lut)
    {
        lut.Clear();
        Span<int> blCount = stackalloc int[16];
        int maxLen = 0;
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l > rootBits) return false;
            if (l > 0) { blCount[l]++; if (l > maxLen) maxLen = l; }
        }
        if (maxLen == 0) return false;

        Span<int> nextCode = stackalloc int[16];
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        int rootSize = 1 << rootBits;
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l == 0) continue;
            int rev = ReverseBits(nextCode[l]++, l);
            uint entry = (uint)s | ((uint)l << 16);
            int step = 1 << l;
            for (int k = rev; k < rootSize; k += step)
                lut[k] = entry;
        }
        return true;
    }

    private static bool TryBuildLitTable(ReadOnlySpan<byte> lengths, Span<uint> lut)
    {
        lut.Clear();
        Span<int> blCount = stackalloc int[16];
        int maxLen = 0;
        int symCount = 0;
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l > 15) return false;
            if (l > 0) { blCount[l]++; if (l > maxLen) maxLen = l; symCount++; }
        }
        if (symCount == 0) return false;

        // Validate Kraft completeness (allow single-symbol degenerate code if present)
        if (symCount > 1)
        {
            int left = 1;
            for (int l = 1; l <= maxLen; l++)
            {
                left = (left << 1) - blCount[l];
                if (left < 0) return false;
            }
            if (left != 0) return false;
        }

        Span<int> nextCode = stackalloc int[16];
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        // Allocate subtables for codes longer than LitRootBits
        int subCursor = LitRootSize;
        Span<int> subMaxLen = stackalloc int[LitRootSize];
        subMaxLen.Clear();
        Span<int> symCodes = stackalloc int[288];
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l == 0) continue;
            int rev = ReverseBits(nextCode[l]++, l);
            symCodes[s] = rev;
            if (l > LitRootBits)
            {
                int rootIdx = rev & LitRootMask;
                if (l > subMaxLen[rootIdx]) subMaxLen[rootIdx] = l;
            }
        }

        for (int r = 0; r < LitRootSize; r++)
        {
            if (subMaxLen[r] == 0) continue;
            int subBits = subMaxLen[r] - LitRootBits;
            int subSize = 1 << subBits;
            if (subCursor + subSize > lut.Length) return false;
            lut[r] = FlagSubTable | ((uint)subBits << 16) | (uint)subCursor;
            subCursor += subSize;
        }

        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l == 0) continue;
            uint entry;
            if (s < 256)
                entry = FlagLiteral | ((uint)l << 16) | (uint)s;
            else if (s == 256)
                entry = FlagEob | ((uint)l << 16);
            else if (s <= 285)
            {
                int li = s - 257;
                entry = ((uint)LengthExtra[li] << 21) | ((uint)l << 16) | LengthBase[li];
            }
            else continue;

            int rev = symCodes[s];
            if (l <= LitRootBits)
            {
                int step = 1 << l;
                for (int k = rev; k < LitRootSize; k += step)
                    lut[k] = entry;
            }
            else
            {
                uint rootEntry = lut[rev & LitRootMask];
                int subOff = (int)(rootEntry & 0xFFFFu);
                int subBits = (int)(rootEntry >> 16) & 0xF;
                int subSize = 1 << subBits;
                int subLen = l - LitRootBits;
                uint subEntry = (entry & ~0x001F_0000u) | ((uint)subLen << 16);
                int step = 1 << subLen;
                for (int k = rev >> LitRootBits; k < subSize; k += step)
                    lut[subOff + k] = subEntry;
            }
        }
        return true;
    }

    private static bool TryBuildDistTable(ReadOnlySpan<byte> lengths, Span<uint> lut)
    {
        lut.Clear();
        Span<int> blCount = stackalloc int[16];
        int maxLen = 0;
        int symCount = 0;
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l > 15) return false;
            if (l > 0) { blCount[l]++; if (l > maxLen) maxLen = l; symCount++; }
        }
        if (symCount == 0) return true; // all-literal block allowed by RFC 1951

        if (symCount > 1)
        {
            int left = 1;
            for (int l = 1; l <= maxLen; l++)
            {
                left = (left << 1) - blCount[l];
                if (left < 0) return false;
            }
            if (left != 0) return false;
        }

        Span<int> nextCode = stackalloc int[16];
        int code = 0;
        for (int b = 1; b <= maxLen; b++)
        {
            code = (code + blCount[b - 1]) << 1;
            nextCode[b] = code;
        }

        int subCursor = DistRootSize;
        Span<int> subMaxLen = stackalloc int[DistRootSize];
        subMaxLen.Clear();
        Span<int> symCodes = stackalloc int[32];
        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l == 0) continue;
            int rev = ReverseBits(nextCode[l]++, l);
            symCodes[s] = rev;
            if (l > DistRootBits)
            {
                int rootIdx = rev & DistRootMask;
                if (l > subMaxLen[rootIdx]) subMaxLen[rootIdx] = l;
            }
        }

        for (int r = 0; r < DistRootSize; r++)
        {
            if (subMaxLen[r] == 0) continue;
            int subBits = subMaxLen[r] - DistRootBits;
            int subSize = 1 << subBits;
            if (subCursor + subSize > lut.Length) return false;
            lut[r] = FlagSubTable | ((uint)subBits << 16) | (uint)subCursor;
            subCursor += subSize;
        }

        for (int s = 0; s < lengths.Length; s++)
        {
            int l = lengths[s];
            if (l == 0 || s >= 30) continue;
            uint entry = ((uint)DistExtra[s] << 21) | ((uint)l << 16) | DistBase[s];
            int rev = symCodes[s];
            if (l <= DistRootBits)
            {
                int step = 1 << l;
                for (int k = rev; k < DistRootSize; k += step)
                    lut[k] = entry;
            }
            else
            {
                uint rootEntry = lut[rev & DistRootMask];
                int subOff = (int)(rootEntry & 0xFFFFu);
                int subBits = (int)(rootEntry >> 16) & 0xF;
                int subSize = 1 << subBits;
                int subLen = l - DistRootBits;
                uint subEntry = (entry & ~0x001F_0000u) | ((uint)subLen << 16);
                int step = 1 << subLen;
                for (int k = rev >> DistRootBits; k < subSize; k += step)
                    lut[subOff + k] = subEntry;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReverseBits(int code, int len)
    {
        int r = 0;
        for (int i = 0; i < len; i++)
        {
            r = (r << 1) | (code & 1);
            code >>= 1;
        }
        return r;
    }
}

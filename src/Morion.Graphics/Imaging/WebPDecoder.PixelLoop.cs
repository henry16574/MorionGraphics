using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class WebPDecoder
{
    private static void DecodePixelLoop(
        ref LsbBitReader br,
        Span<uint> pixels,
        int curW,
        int totalPixels,
        uint[] arenaBuffer,
        ulong[]? packedBuffer,
        HuffGroup[] groups,
        int numGroups,
        uint[]? huffmanImage,
        int huffmanBits,
        int huffMaskWidth,
        uint[]? colorCache,
        int colorCacheBits,
        int colorCacheLen)
    {
        if (totalPixels <= 0) return;

        ref uint pixRef = ref MemoryMarshal.GetReference(pixels);
        ref uint arenaRef = ref MemoryMarshal.GetArrayDataReference(arenaBuffer);
        ref HuffGroup groupsRef = ref MemoryMarshal.GetArrayDataReference(groups);
        bool hasMetaHuff = huffmanImage is not null;
        int huffTileSize = hasMetaHuff ? (1 << huffmanBits) : 0;
        int huffTileMask = huffTileSize - 1;
        ref uint huffImgRef = ref (hasMetaHuff ? ref MemoryMarshal.GetArrayDataReference(huffmanImage!) : ref Unsafe.NullRef<uint>());

        bool hasColorCache = colorCache is not null;
        int ccShift = 32 - colorCacheBits;
        ref uint ccRef = ref (hasColorCache ? ref MemoryMarshal.GetArrayDataReference(colorCache!) : ref Unsafe.NullRef<uint>());

        Span<int> distLut = stackalloc int[120];
        for (int i = 0; i < 120; i++)
        {
            (sbyte dx, sbyte dy) = DistanceMap[i];
            int d = dx + (dy * curW);
            distLut[i] = d < 1 ? 1 : d;
        }
        ref int distLutRef = ref MemoryMarshal.GetReference(distLut);

        HuffGroup group = groupsRef;
        int pos = 0;
        int rowStart = 0;
        int y = 0;
        int nextSwitchPos = hasMetaHuff ? 0 : totalPixels;

        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<byte> data = br.Data;
            int fastEnd = data.Length - 16;
            int bytePos = br.BytePos;
            ulong bitBuf = br.BitBuf;
            int bitCount = br.Bits;
            ref byte dataRef = ref MemoryMarshal.GetReference(data);

            ref uint gRef = ref Unsafe.Add(ref arenaRef, group.Green.Offset);
            int gMask = group.Green.RootMask;
            int gBits = group.Green.RootBits;
            ref uint rRef = ref Unsafe.Add(ref arenaRef, group.Red.Offset);
            int rMask = group.Red.RootMask;
            int rBits = group.Red.RootBits;
            ref uint bRef = ref Unsafe.Add(ref arenaRef, group.Blue.Offset);
            int bMask = group.Blue.RootMask;
            int bBits = group.Blue.RootBits;
            ref uint aRef = ref Unsafe.Add(ref arenaRef, group.Alpha.Offset);
            int aMask = group.Alpha.RootMask;
            int aBits = group.Alpha.RootBits;
            uint fixedAlpha = aMask == 0 ? (aRef & 0xFFu) << 24 : 0u;
            ref uint dRef = ref Unsafe.Add(ref arenaRef, group.Dist.Offset);
            int dMask = group.Dist.RootMask;
            int dBits = group.Dist.RootBits;
            bool hasPacked = packedBuffer is not null;
            ref ulong packedBase = ref (hasPacked ? ref MemoryMarshal.GetArrayDataReference(packedBuffer!) : ref Unsafe.NullRef<ulong>());
            ref ulong pRef = ref (hasPacked ? ref packedBase : ref Unsafe.NullRef<ulong>());

            while (pos < totalPixels && bytePos <= fastEnd)
            {
                if (pos >= nextSwitchPos)
                {
                    int rel = pos - rowStart;
                    if (rel >= curW)
                    {
                        if (rel < curW + curW)
                        {
                            y++;
                            rowStart += curW;
                            rel -= curW;
                        }
                        else
                        {
                            int dy = rel / curW;
                            y += dy;
                            rowStart += dy * curW;
                            rel = pos - rowStart;
                        }
                    }
                    int gIdx = (int)((Unsafe.Add(ref huffImgRef, ((y >> huffmanBits) * huffMaskWidth) + (rel >> huffmanBits)) >> 8) & 0xFFFFu);
                    if ((uint)gIdx >= (uint)numGroups) ThrowInvalidHuffmanCode();
                    group = Unsafe.Add(ref groupsRef, gIdx);
                    gRef = ref Unsafe.Add(ref arenaRef, group.Green.Offset);
                    gMask = group.Green.RootMask;
                    gBits = group.Green.RootBits;
                    rRef = ref Unsafe.Add(ref arenaRef, group.Red.Offset);
                    rMask = group.Red.RootMask;
                    rBits = group.Red.RootBits;
                    bRef = ref Unsafe.Add(ref arenaRef, group.Blue.Offset);
                    bMask = group.Blue.RootMask;
                    bBits = group.Blue.RootBits;
                    aRef = ref Unsafe.Add(ref arenaRef, group.Alpha.Offset);
                    aMask = group.Alpha.RootMask;
                    aBits = group.Alpha.RootBits;
                    fixedAlpha = aMask == 0 ? (aRef & 0xFFu) << 24 : 0u;
                    dRef = ref Unsafe.Add(ref arenaRef, group.Dist.Offset);
                    dMask = group.Dist.RootMask;
                    dBits = group.Dist.RootBits;
                    if (hasPacked)
                        pRef = ref Unsafe.Add(ref packedBase, gIdx << PackedTableBits);

                    int remTile = huffTileSize - (rel & huffTileMask);
                    int remRow = curW - rel;
                    nextSwitchPos = pos + (remTile < remRow ? remTile : remRow);
                }

                int chunkEnd = nextSwitchPos < totalPixels ? nextSwitchPos : totalPixels;

                // Specialized hot loop 1: no color cache & constant alpha.
                if (!hasColorCache && aMask == 0)
                {
                    while (pos < chunkEnd && bytePos <= fastEnd)
                    {
                        if (bitCount < 56)
                        {
                            bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dataRef, bytePos)) << bitCount;
                            bytePos += (63 - bitCount) >> 3;
                            bitCount |= 56;
                        }
                        if (hasPacked)
                        {
                            ulong pe = Unsafe.Add(ref pRef, (int)bitBuf & PackedTableMask);
                            if (pe != 0)
                            {
                                int pLen = (int)((pe >> 32) & 0xFFUL);
                                bitBuf >>= pLen;
                                bitCount -= pLen;
                                Unsafe.Add(ref pixRef, pos++) = (uint)pe;
                                continue;
                            }
                        }

                        uint gEntry = Unsafe.Add(ref gRef, (int)bitBuf & gMask);
                        if ((int)gEntry < 0) gEntry = HuffTable.LookupSubTableEntry(ref gRef, gEntry, bitBuf, gBits);
                        int gLen = (int)(gEntry >> 16);
                        bitBuf >>= gLen;
                        bitCount -= gLen;
                        int sym = (int)(gEntry & 0xFFFFu);

                        if (sym < 256)
                        {
                            uint rEntry = Unsafe.Add(ref rRef, (int)bitBuf & rMask);
                            if ((int)rEntry < 0) rEntry = HuffTable.LookupSubTableEntry(ref rRef, rEntry, bitBuf, rBits);
                            int rLen = (int)(rEntry >> 16);
                            bitBuf >>= rLen;
                            bitCount -= rLen;

                            uint bEntry = Unsafe.Add(ref bRef, (int)bitBuf & bMask);
                            if ((int)bEntry < 0) bEntry = HuffTable.LookupSubTableEntry(ref bRef, bEntry, bitBuf, bBits);
                            int bLen = (int)(bEntry >> 16);
                            bitBuf >>= bLen;
                            bitCount -= bLen;

                            Unsafe.Add(ref pixRef, pos++) = fixedAlpha | ((rEntry & 0xFFu) << 16) | ((uint)sym << 8) | (bEntry & 0xFFu);
                        }
                        else if (sym < 280)
                        {
                            int length = ReadExtraLengthFast(sym - 256, ref bitBuf, ref bitCount);
                            uint dEntry = Unsafe.Add(ref dRef, (int)bitBuf & dMask);
                            if ((int)dEntry < 0) dEntry = HuffTable.LookupSubTableEntry(ref dRef, dEntry, bitBuf, dBits);
                            int dLen = (int)(dEntry >> 16);
                            bitBuf >>= dLen;
                            bitCount -= dLen;
                            int distSym = ReadExtraDistFast((int)(dEntry & 0xFFFFu), ref dataRef, ref bytePos, ref bitBuf, ref bitCount);

                            int dist = distSym > 120 ? distSym - 120 : Unsafe.Add(ref distLutRef, distSym - 1);
                            if (dist <= 0 || dist > pos || pos + length > totalPixels)
                                throw new InvalidOperationException("Invalid VP8L backward reference.");

                            CopyBackwardRefNoCache(pixels, ref pixRef, pos, dist, length);
                            pos += length;
                        }
                        else
                        {
                            throw new InvalidOperationException("Unexpected VP8L color cache lookup.");
                        }
                    }
                    continue;
                }

                // Specialized hot loop 2: color cache enabled & constant alpha (common opaque photo VP8L).
                if (hasColorCache && aMask == 0)
                {
                    while (pos < chunkEnd && bytePos <= fastEnd)
                    {
                        if (bitCount < 56)
                        {
                            bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dataRef, bytePos)) << bitCount;
                            bytePos += (63 - bitCount) >> 3;
                            bitCount |= 56;
                        }
                        if (hasPacked)
                        {
                            ulong pe = Unsafe.Add(ref pRef, (int)bitBuf & PackedTableMask);
                            if (pe != 0)
                            {
                                int pLen = (int)((pe >> 32) & 0xFFUL);
                                bitBuf >>= pLen;
                                bitCount -= pLen;
                                if ((long)pe > 0)
                                {
                                    uint litPx = (uint)pe;
                                    Unsafe.Add(ref pixRef, pos++) = litPx;
                                    Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * litPx) >> ccShift)) = litPx;
                                }
                                else
                                {
                                    int ccIdx = (int)(uint)pe;
                                    if ((uint)ccIdx >= (uint)colorCacheLen)
                                        throw new InvalidOperationException("Unexpected VP8L color cache lookup.");
                                    Unsafe.Add(ref pixRef, pos++) = Unsafe.Add(ref ccRef, ccIdx);
                                }
                                continue;
                            }
                        }

                        uint gEntry = Unsafe.Add(ref gRef, (int)bitBuf & gMask);
                        if ((int)gEntry < 0) gEntry = HuffTable.LookupSubTableEntry(ref gRef, gEntry, bitBuf, gBits);
                        int gLen = (int)(gEntry >> 16);
                        bitBuf >>= gLen;
                        bitCount -= gLen;
                        int sym = (int)(gEntry & 0xFFFFu);

                        if (sym < 256)
                        {
                            uint rEntry = Unsafe.Add(ref rRef, (int)bitBuf & rMask);
                            if ((int)rEntry < 0) rEntry = HuffTable.LookupSubTableEntry(ref rRef, rEntry, bitBuf, rBits);
                            int rLen = (int)(rEntry >> 16);
                            bitBuf >>= rLen;
                            bitCount -= rLen;

                            uint bEntry = Unsafe.Add(ref bRef, (int)bitBuf & bMask);
                            if ((int)bEntry < 0) bEntry = HuffTable.LookupSubTableEntry(ref bRef, bEntry, bitBuf, bBits);
                            int bLen = (int)(bEntry >> 16);
                            bitBuf >>= bLen;
                            bitCount -= bLen;

                            uint px = fixedAlpha | ((rEntry & 0xFFu) << 16) | ((uint)sym << 8) | (bEntry & 0xFFu);
                            Unsafe.Add(ref pixRef, pos++) = px;
                            Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * px) >> ccShift)) = px;
                        }
                        else if (sym < 280)
                        {
                            int length = ReadExtraLengthFast(sym - 256, ref bitBuf, ref bitCount);
                            uint dEntry = Unsafe.Add(ref dRef, (int)bitBuf & dMask);
                            if ((int)dEntry < 0) dEntry = HuffTable.LookupSubTableEntry(ref dRef, dEntry, bitBuf, dBits);
                            int dLen = (int)(dEntry >> 16);
                            bitBuf >>= dLen;
                            bitCount -= dLen;
                            int distSym = ReadExtraDistFast((int)(dEntry & 0xFFFFu), ref dataRef, ref bytePos, ref bitBuf, ref bitCount);

                            int dist = distSym > 120 ? distSym - 120 : Unsafe.Add(ref distLutRef, distSym - 1);
                            if (dist <= 0 || dist > pos || pos + length > totalPixels)
                                throw new InvalidOperationException("Invalid VP8L backward reference.");

                            CopyBackwardRef(pixels, ref pixRef, pos, dist, length, hasColorCache: true, ref ccRef, ccShift);
                            pos += length;
                        }
                        else
                        {
                            int ccIdx = sym - 280;
                            if ((uint)ccIdx >= (uint)colorCacheLen)
                                throw new InvalidOperationException("Unexpected VP8L color cache lookup.");
                            Unsafe.Add(ref pixRef, pos++) = Unsafe.Add(ref ccRef, ccIdx);
                        }
                    }
                    continue;
                }

                // General loop (variable alpha, with or without color cache).
                while (pos < chunkEnd && bytePos <= fastEnd)
                {
                    if (hasPacked)
                    {
                        if (bitCount < 8)
                        {
                            bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dataRef, bytePos)) << bitCount;
                            bytePos += (63 - bitCount) >> 3;
                            bitCount |= 56;
                        }
                        ulong pe = Unsafe.Add(ref pRef, (int)bitBuf & PackedTableMask);
                        if (pe != 0)
                        {
                            int pLen = (int)((pe >> 32) & 0xFFUL);
                            bitBuf >>= pLen;
                            bitCount -= pLen;
                            if ((long)pe > 0)
                            {
                                uint litPx = (uint)pe;
                                Unsafe.Add(ref pixRef, pos++) = litPx;
                                if (hasColorCache)
                                    Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * litPx) >> ccShift)) = litPx;
                            }
                            else
                            {
                                int ccIdx = (int)(uint)pe;
                                if ((uint)ccIdx >= (uint)colorCacheLen)
                                    throw new InvalidOperationException("Unexpected VP8L color cache lookup.");
                                Unsafe.Add(ref pixRef, pos++) = Unsafe.Add(ref ccRef, ccIdx);
                            }
                            continue;
                        }
                    }

                    if (bitCount < 56)
                    {
                        bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dataRef, bytePos)) << bitCount;
                        bytePos += (63 - bitCount) >> 3;
                        bitCount |= 56;
                    }

                    uint gEntry = Unsafe.Add(ref gRef, (int)bitBuf & gMask);
                    if ((int)gEntry < 0) gEntry = HuffTable.LookupSubTableEntry(ref gRef, gEntry, bitBuf, gBits);
                    int gLen = (int)(gEntry >> 16);
                    bitBuf >>= gLen;
                    bitCount -= gLen;
                    int sym = (int)(gEntry & 0xFFFFu);

                    if (sym < 256)
                    {
                        uint rEntry = Unsafe.Add(ref rRef, (int)bitBuf & rMask);
                        if ((int)rEntry < 0) rEntry = HuffTable.LookupSubTableEntry(ref rRef, rEntry, bitBuf, rBits);
                        int rLen = (int)(rEntry >> 16);
                        bitBuf >>= rLen;
                        bitCount -= rLen;

                        uint bEntry = Unsafe.Add(ref bRef, (int)bitBuf & bMask);
                        if ((int)bEntry < 0) bEntry = HuffTable.LookupSubTableEntry(ref bRef, bEntry, bitBuf, bBits);
                        int bLen = (int)(bEntry >> 16);
                        bitBuf >>= bLen;
                        bitCount -= bLen;

                        uint alphaBits;
                        if (aMask == 0)
                        {
                            alphaBits = fixedAlpha;
                        }
                        else
                        {
                            if (bitCount < 15)
                            {
                                bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dataRef, bytePos)) << bitCount;
                                bytePos += (63 - bitCount) >> 3;
                                bitCount |= 56;
                            }
                            uint aEntry = Unsafe.Add(ref aRef, (int)bitBuf & aMask);
                            if ((int)aEntry < 0) aEntry = HuffTable.LookupSubTableEntry(ref aRef, aEntry, bitBuf, aBits);
                            int aLen = (int)(aEntry >> 16);
                            bitBuf >>= aLen;
                            bitCount -= aLen;
                            alphaBits = (aEntry & 0xFFu) << 24;
                        }

                        uint px = alphaBits | ((rEntry & 0xFFu) << 16) | ((uint)sym << 8) | (bEntry & 0xFFu);
                        Unsafe.Add(ref pixRef, pos++) = px;
                        if (hasColorCache)
                        {
                            Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * px) >> ccShift)) = px;
                        }
                    }
                    else if (sym < 280)
                    {
                        int length = ReadExtraLengthFast(sym - 256, ref bitBuf, ref bitCount);
                        uint dEntry = Unsafe.Add(ref dRef, (int)bitBuf & dMask);
                        if ((int)dEntry < 0) dEntry = HuffTable.LookupSubTableEntry(ref dRef, dEntry, bitBuf, dBits);
                        int dLen = (int)(dEntry >> 16);
                        bitBuf >>= dLen;
                        bitCount -= dLen;
                        int distSym = ReadExtraDistFast((int)(dEntry & 0xFFFFu), ref dataRef, ref bytePos, ref bitBuf, ref bitCount);

                        int dist = distSym > 120 ? distSym - 120 : Unsafe.Add(ref distLutRef, distSym - 1);
                        if (dist <= 0 || dist > pos || pos + length > totalPixels)
                            throw new InvalidOperationException("Invalid VP8L backward reference.");

                        CopyBackwardRef(pixels, ref pixRef, pos, dist, length, hasColorCache, ref ccRef, ccShift);
                        pos += length;
                    }
                    else
                    {
                        int ccIdx = sym - 280;
                        if ((uint)ccIdx >= (uint)colorCacheLen)
                            throw new InvalidOperationException("Unexpected VP8L color cache lookup.");
                        Unsafe.Add(ref pixRef, pos++) = Unsafe.Add(ref ccRef, ccIdx);
                    }
                }
            }

            br.Restore(bytePos, bitBuf, bitCount);
        }

        // Safe EOF tail loop for the final <= 15 bytes of the bitstream (or big-endian platforms).
        while (pos < totalPixels)
        {
            if (pos >= nextSwitchPos)
            {
                int rel = pos - rowStart;
                if (rel >= curW)
                {
                    if (rel < curW + curW)
                    {
                        y++;
                        rowStart += curW;
                        rel -= curW;
                    }
                    else
                    {
                        int dy = rel / curW;
                        y += dy;
                        rowStart += dy * curW;
                        rel = pos - rowStart;
                    }
                }
                int gIdx = (int)((Unsafe.Add(ref huffImgRef, ((y >> huffmanBits) * huffMaskWidth) + (rel >> huffmanBits)) >> 8) & 0xFFFFu);
                if ((uint)gIdx >= (uint)numGroups) ThrowInvalidHuffmanCode();
                group = Unsafe.Add(ref groupsRef, gIdx);
                int remTile = huffTileSize - (rel & huffTileMask);
                int remRow = curW - rel;
                nextSwitchPos = pos + (remTile < remRow ? remTile : remRow);
            }

            br.Fill();
            int sym = group.Green.ReadSymbolNoFill(ref br, ref arenaRef);
            if (sym < 256)
            {
                int r = group.Red.ReadSymbolNoFill(ref br, ref arenaRef);
                int b = group.Blue.ReadSymbolNoFill(ref br, ref arenaRef);
                if (br.Bits < 15) br.Fill();
                int a = group.Alpha.ReadSymbolNoFill(ref br, ref arenaRef);
                uint px = ((uint)a << 24) | ((uint)r << 16) | ((uint)sym << 8) | (uint)b;
                Unsafe.Add(ref pixRef, pos++) = px;
                if (hasColorCache)
                {
                    Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * px) >> ccShift)) = px;
                }
            }
            else if (sym < 280)
            {
                int length = ReadLengthOrDistanceNoFill(ref br, sym - 256);
                int distCode = group.Dist.ReadSymbolNoFill(ref br, ref arenaRef);
                if (br.Bits < 18) br.Fill();
                int distSym = ReadLengthOrDistanceNoFill(ref br, distCode);
                int dist = distSym > 120 ? distSym - 120 : Unsafe.Add(ref distLutRef, distSym - 1);
                if (dist <= 0 || dist > pos || pos + length > totalPixels)
                    throw new InvalidOperationException("Invalid VP8L backward reference.");

                CopyBackwardRef(pixels, ref pixRef, pos, dist, length, hasColorCache, ref ccRef, ccShift);
                pos += length;
            }
            else
            {
                int ccIdx = sym - 280;
                if ((uint)ccIdx >= (uint)colorCacheLen)
                    throw new InvalidOperationException("Unexpected VP8L color cache lookup.");
                Unsafe.Add(ref pixRef, pos++) = Unsafe.Add(ref ccRef, ccIdx);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadExtraLengthFast(int pCode, ref ulong bitBuf, ref int bitCount)
    {
        if (pCode < 4) return pCode + 1;
        int extraBits = (pCode - 2) >> 1;
        int offset = (2 + (pCode & 1)) << extraBits;
        uint extra = Bmi2.IsSupported
            ? Bmi2.ZeroHighBits((uint)bitBuf, (uint)extraBits)
            : ((uint)bitBuf & ((1u << extraBits) - 1u));
        bitBuf >>= extraBits;
        bitCount -= extraBits;
        return offset + (int)extra + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadExtraDistFast(int distCode, ref byte dataRef, ref int bytePos, ref ulong bitBuf, ref int bitCount)
    {
        if (distCode < 4) return distCode + 1;
        int extraBits = (distCode - 2) >> 1;
        if (bitCount < extraBits)
        {
            bitBuf |= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dataRef, bytePos)) << bitCount;
            bytePos += (63 - bitCount) >> 3;
            bitCount |= 56;
        }
        int offset = (2 + (distCode & 1)) << extraBits;
        uint extra = Bmi2.IsSupported
            ? Bmi2.ZeroHighBits((uint)bitBuf, (uint)extraBits)
            : ((uint)bitBuf & ((1u << extraBits) - 1u));
        bitBuf >>= extraBits;
        bitCount -= extraBits;
        return offset + (int)extra + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBackwardRefNoCache(Span<uint> pixels, ref uint pixRef, int pos, int dist, int length)
    {
        if (dist == 1)
        {
            pixels.Slice(pos, length).Fill(Unsafe.Add(ref pixRef, pos - 1));
            return;
        }
        if (dist >= length)
        {
            Unsafe.CopyBlockUnaligned(
                ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos)),
                ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos - dist)),
                (uint)(length << 2));
            return;
        }
        int copied = dist;
        Unsafe.CopyBlockUnaligned(
            ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos)),
            ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos - dist)),
            (uint)(dist << 2));
        while (copied < length)
        {
            int chunk = Math.Min(copied, length - copied);
            Unsafe.CopyBlockUnaligned(
                ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos + copied)),
                ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos)),
                (uint)(chunk << 2));
            copied += chunk;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBackwardRef(
        Span<uint> pixels,
        ref uint pixRef,
        int pos,
        int dist,
        int length,
        bool hasColorCache,
        ref uint ccRef,
        int ccShift)
    {
        if (!hasColorCache)
        {
            CopyBackwardRefNoCache(pixels, ref pixRef, pos, dist, length);
            return;
        }
        if (dist == 1)
        {
            uint px = Unsafe.Add(ref pixRef, pos - 1);
            pixels.Slice(pos, length).Fill(px);
            Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * px) >> ccShift)) = px;
        }
        else if (dist >= length && length >= 4)
        {
            ref uint src = ref Unsafe.Add(ref pixRef, pos - dist);
            Unsafe.CopyBlockUnaligned(
                ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pixRef, pos)),
                ref Unsafe.As<uint, byte>(ref src),
                (uint)(length << 2));
            for (int k = 0; k < length; k++)
            {
                uint px = Unsafe.Add(ref src, k);
                Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * px) >> ccShift)) = px;
            }
        }
        else
        {
            ref uint src = ref Unsafe.Add(ref pixRef, pos - dist);
            ref uint dst = ref Unsafe.Add(ref pixRef, pos);
            for (int k = 0; k < length; k++)
            {
                uint px = Unsafe.Add(ref src, k);
                Unsafe.Add(ref dst, k) = px;
                Unsafe.Add(ref ccRef, (int)((0x1e35a7bdu * px) >> ccShift)) = px;
            }
        }
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

public static partial class GifDecoder
{
    /// <summary>
    /// 零複製內聯 GIF Sub-Block LZW 直解至 RGBA8888：
    /// 邊讀邊跨越 255-byte 子區塊標頭，完全免除預先雙遍掃描與 <c>ArrayPool</c> 合併緩衝複製。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool TryDecodeLzwDirectRgbaInlineSubBlocks(
        ReadOnlySpan<byte> data,
        ref int pos,
        int minCodeSize,
        Span<uint> output,
        ReadOnlySpan<uint> palRgba)
    {
        if (minCodeSize == 8)
            return TryDecodeLzw8BitDirectRgbaInlineSubBlocks(data, ref pos, output, palRgba);

        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int nextCode = eoiCode + 1;
        int codeSize = minCodeSize + 1;
        int codeLimit = 1 << codeSize;
        int mask = codeLimit - 1;

        int[] offsetsArr = t_lzwOffsets ??= new int[MaxTableSize];
        ushort[] lengthsArr = t_lzwLengths ??= new ushort[MaxTableSize];

        ref int offsets = ref MemoryMarshal.GetArrayDataReference(offsetsArr);
        ref ushort lengths = ref MemoryMarshal.GetArrayDataReference(lengthsArr);
        ref byte src = ref MemoryMarshal.GetReference(data);
        ref uint dst = ref MemoryMarshal.GetReference(output);
        ref uint palRef = ref MemoryMarshal.GetReference(palRgba);

        int expectedPixels = output.Length;
        int dataLen = data.Length;
        int outPos = 0, prevCode = -1, prevStart = 0, prevLen = 0;
        ulong bitBuffer = 0;
        int bitCount = 0;
        int blockRemain = 0;
        bool endOfSubBlocks = false;

        while (outPos < expectedPixels)
        {
            if (bitCount < codeSize)
            {
                if (BitConverter.IsLittleEndian && blockRemain >= 8)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, pos));
                    bitBuffer |= word << bitCount;
                    int take = (63 - bitCount) >> 3;
                    pos += take;
                    blockRemain -= take;
                    bitCount |= 56;
                }
                else
                {
                    while (bitCount < codeSize)
                    {
                        while (blockRemain == 0)
                        {
                            if (endOfSubBlocks || pos >= dataLen)
                            {
                                if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
                                return true;
                            }
                            int sz = Unsafe.Add(ref src, pos++);
                            if (sz == 0)
                            {
                                endOfSubBlocks = true;
                                if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
                                return true;
                            }
                            if (pos + sz > dataLen) return false;
                            blockRemain = sz;
                        }

                        if (BitConverter.IsLittleEndian && blockRemain >= 8 && bitCount <= 56)
                        {
                            ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, pos));
                            bitBuffer |= word << bitCount;
                            int take = (63 - bitCount) >> 3;
                            pos += take;
                            blockRemain -= take;
                            bitCount |= 56;
                            break;
                        }

                        bitBuffer |= (ulong)Unsafe.Add(ref src, pos++) << bitCount;
                        bitCount += 8;
                        blockRemain--;
                    }
                }
            }

            int code = (int)bitBuffer & mask;
            bitBuffer >>= codeSize;
            bitCount -= codeSize;

            if (code == clearCode)
            {
                codeSize = minCodeSize + 1;
                codeLimit = 1 << codeSize;
                mask = codeLimit - 1;
                nextCode = eoiCode + 1;
                prevCode = -1;
                continue;
            }

            if (code == eoiCode) break;

            int curStart = outPos;
            int curLen;

            if (code < clearCode)
            {
                Unsafe.Add(ref dst, outPos++) = Unsafe.Add(ref palRef, code & 0xFF);
                curLen = 1;
            }
            else if (code < nextCode)
            {
                int srcOff = Unsafe.Add(ref offsets, code);
                int len = Unsafe.Add(ref lengths, code);
                int rem = expectedPixels - outPos;
                int toCopy = len <= rem ? len : rem;
                CopyPixelsNonOverlapping(ref dst, outPos, srcOff, toCopy);
                outPos += toCopy;
                curLen = len;
            }
            else if (code == nextCode && prevCode >= 0)
            {
                int rem = expectedPixels - outPos;
                int bodyCopy = prevLen <= rem ? prevLen : rem;
                CopyPixelsNonOverlapping(ref dst, outPos, prevStart, bodyCopy);
                if (prevLen < rem)
                {
                    Unsafe.Add(ref dst, outPos + prevLen) = Unsafe.Add(ref dst, prevStart);
                    outPos += prevLen + 1;
                }
                else
                {
                    outPos = expectedPixels;
                }
                curLen = prevLen + 1;
            }
            else
            {
                return false;
            }

            if (prevCode >= 0 && nextCode < MaxTableSize)
            {
                Unsafe.Add(ref offsets, nextCode) = prevStart;
                Unsafe.Add(ref lengths, nextCode) = (ushort)(prevLen + 1);
                nextCode++;
                if (nextCode == codeLimit && codeSize < 12)
                {
                    codeSize++;
                    codeLimit <<= 1;
                    mask = codeLimit - 1;
                }
            }

            prevCode = code;
            prevStart = curStart;
            prevLen = curLen;
        }

        if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
        pos += blockRemain;
        if (!endOfSubBlocks) SkipSubBlocks(data, ref pos);
        return true;
    }

    /// <summary>
    /// 特化 <c>minCodeSize == 8</c>（佔絕大多數 GIF）之內聯 Sub-Block LZW 解碼器：
    /// 常數化 <c>ClearCode=256</c> / <c>EoiCode=257</c> 並內聯 2–4 像素短字串複製，降低分支與函式呼叫開銷。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool TryDecodeLzw8BitDirectRgbaInlineSubBlocks(
        ReadOnlySpan<byte> data,
        ref int pos,
        Span<uint> output,
        ReadOnlySpan<uint> palRgba)
    {
        const int ClearCode = 256;
        const int EoiCode = 257;
        int nextCode = 258;
        int codeSize = 9;
        int codeLimit = 512;
        int mask = 511;

        int[] offsetsArr = t_lzwOffsets ??= new int[MaxTableSize];
        ushort[] lengthsArr = t_lzwLengths ??= new ushort[MaxTableSize];

        ref int offsets = ref MemoryMarshal.GetArrayDataReference(offsetsArr);
        ref ushort lengths = ref MemoryMarshal.GetArrayDataReference(lengthsArr);
        ref byte src = ref MemoryMarshal.GetReference(data);
        ref uint dst = ref MemoryMarshal.GetReference(output);
        ref uint palRef = ref MemoryMarshal.GetReference(palRgba);

        int expectedPixels = output.Length;
        int dataLen = data.Length;
        int outPos = 0, prevCode = -1, prevStart = 0, prevLen = 0;
        ulong bitBuffer = 0;
        int bitCount = 0;
        int blockRemain = 0;
        bool endOfSubBlocks = false;

        while (outPos < expectedPixels)
        {
            if (bitCount < codeSize)
            {
                if (BitConverter.IsLittleEndian && blockRemain >= 8)
                {
                    ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, pos));
                    bitBuffer |= word << bitCount;
                    int take = (63 - bitCount) >> 3;
                    pos += take;
                    blockRemain -= take;
                    bitCount |= 56;
                }
                else
                {
                    while (bitCount < codeSize)
                    {
                        while (blockRemain == 0)
                        {
                            if (endOfSubBlocks || pos >= dataLen)
                            {
                                if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
                                return true;
                            }
                            int sz = Unsafe.Add(ref src, pos++);
                            if (sz == 0)
                            {
                                endOfSubBlocks = true;
                                if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
                                return true;
                            }
                            if (pos + sz > dataLen) return false;
                            blockRemain = sz;
                        }

                        if (BitConverter.IsLittleEndian && blockRemain >= 8 && bitCount <= 56)
                        {
                            ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, pos));
                            bitBuffer |= word << bitCount;
                            int take = (63 - bitCount) >> 3;
                            pos += take;
                            blockRemain -= take;
                            bitCount |= 56;
                            break;
                        }

                        bitBuffer |= (ulong)Unsafe.Add(ref src, pos++) << bitCount;
                        bitCount += 8;
                        blockRemain--;
                    }
                }
            }

            int code = (int)bitBuffer & mask;
            bitBuffer >>= codeSize;
            bitCount -= codeSize;

            if (code < ClearCode)
            {
                int curStart = outPos;
                Unsafe.Add(ref dst, outPos++) = Unsafe.Add(ref palRef, code);
                if (prevCode >= 0 && nextCode < MaxTableSize)
                {
                    Unsafe.Add(ref offsets, nextCode) = prevStart;
                    Unsafe.Add(ref lengths, nextCode) = (ushort)(prevLen + 1);
                    nextCode++;
                    if (nextCode == codeLimit && codeSize < 12)
                    {
                        codeSize++;
                        codeLimit <<= 1;
                        mask = codeLimit - 1;
                    }
                }
                prevCode = code;
                prevStart = curStart;
                prevLen = 1;
                continue;
            }

            if (code == ClearCode)
            {
                codeSize = 9;
                codeLimit = 512;
                mask = 511;
                nextCode = 258;
                prevCode = -1;
                continue;
            }

            if (code == EoiCode) break;

            int entryStart = outPos;
            int curLen;

            if (code < nextCode)
            {
                int srcOff = Unsafe.Add(ref offsets, code);
                int len = Unsafe.Add(ref lengths, code);
                int rem = expectedPixels - outPos;
                if (Avx.IsSupported && len <= 8 && outPos + 8 <= expectedPixels && outPos - srcOff >= 8)
                {
                    ref byte dPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, outPos));
                    ref byte sPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, srcOff));
                    Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<Vector256<byte>>(ref sPtr));
                    outPos += len;
                }
                else if (Vector128.IsHardwareAccelerated && len <= 8 && outPos + 8 <= expectedPixels && outPos - srcOff >= 8)
                {
                    ref byte dPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, outPos));
                    ref byte sPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, srcOff));
                    Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<Vector128<byte>>(ref sPtr));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dPtr, 16), Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sPtr, 16)));
                    outPos += len;
                }
                else if (len <= 4 && outPos + 4 <= expectedPixels && outPos - srcOff >= 4)
                {
                    ref byte dPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, outPos));
                    ref byte sPtr = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dst, srcOff));
                    Unsafe.WriteUnaligned(ref dPtr, Unsafe.ReadUnaligned<Vector128<byte>>(ref sPtr));
                    outPos += len;
                }
                else
                {
                    int toCopy = len <= rem ? len : rem;
                    CopyPixelsNonOverlapping(ref dst, outPos, srcOff, toCopy);
                    outPos += toCopy;
                }
                curLen = len;
            }
            else if (code == nextCode && prevCode >= 0)
            {
                int rem = expectedPixels - outPos;
                int bodyCopy = prevLen <= rem ? prevLen : rem;
                CopyPixelsNonOverlapping(ref dst, outPos, prevStart, bodyCopy);
                if (prevLen < rem)
                {
                    Unsafe.Add(ref dst, outPos + prevLen) = Unsafe.Add(ref dst, prevStart);
                    outPos += prevLen + 1;
                }
                else
                {
                    outPos = expectedPixels;
                }
                curLen = prevLen + 1;
            }
            else
            {
                return false;
            }

            if (prevCode >= 0 && nextCode < MaxTableSize)
            {
                Unsafe.Add(ref offsets, nextCode) = prevStart;
                Unsafe.Add(ref lengths, nextCode) = (ushort)(prevLen + 1);
                nextCode++;
                if (nextCode == codeLimit && codeSize < 12)
                {
                    codeSize++;
                    codeLimit <<= 1;
                    mask = codeLimit - 1;
                }
            }

            prevCode = code;
            prevStart = entryStart;
            prevLen = curLen;
        }

        if (outPos < expectedPixels) output[outPos..].Fill(palRgba[0]);
        pos += blockRemain;
        if (!endOfSubBlocks) SkipSubBlocks(data, ref pos);
        return true;
    }
}

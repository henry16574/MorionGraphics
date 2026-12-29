using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

internal static partial class WebPLosslessEncoder
{
    /// <summary>將 RGBA8 批次轉換為 ARGB32 並偵測是否包含非不透明像素（AVX2 → Vector128 → Scalar）。</summary>
    internal static bool ConvertRgbaToArgbSimd(ReadOnlySpan<byte> rgbaBytes, uint[] dstArgb, int count)
    {
        if (count <= 0) return false;
        bool hasAlpha = false;
        ref byte srcRef = ref MemoryMarshal.GetReference(rgbaBytes);
        ref uint dstRef = ref MemoryMarshal.GetArrayDataReference(dstArgb);
        int i = 0;

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && count >= 8)
        {
            Vector256<byte> swizzle = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<uint> vAlphaAnd = Vector256.Create(0xFF000000u);
            for (; i + 8 <= count; i += 8)
            {
                Vector256<byte> v = Avx2.Shuffle(Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, i * 4)), swizzle);
                vAlphaAnd = Avx2.And(vAlphaAnd, v.AsUInt32());
                v.AsUInt32().StoreUnsafe(ref dstRef, (nuint)i);
            }
            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(vAlphaAnd, Vector256.Create(0x00FFFFFFu)).AsByte(), Vector256.Create((byte)0xFF))) != -1)
                hasAlpha = true;
        }

        if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count - i >= 4)
        {
            i = ConvertRgbaToArgbVector128Tail(ref srcRef, ref dstRef, i, count, out bool vecHasAlpha);
            hasAlpha |= vecHasAlpha;
        }

        for (; i < count; i++)
        {
            int o = i * 4;
            uint a = Unsafe.Add(ref srcRef, o + 3);
            if (a != 255) hasAlpha = true;
            Unsafe.Add(ref dstRef, i) = (a << 24) | ((uint)Unsafe.Add(ref srcRef, o) << 16) | ((uint)Unsafe.Add(ref srcRef, o + 1) << 8) | Unsafe.Add(ref srcRef, o + 2);
        }
        return hasAlpha;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ConvertRgbaToArgbVector128Tail(ref byte srcRef, ref uint dstRef, int i, int count, out bool hasAlpha)
    {
        Vector128<byte> swizzle = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        Vector128<uint> agMask = Vector128.Create(0xFF00FF00u);
        Vector128<uint> rMask = Vector128.Create(0x00FF0000u);
        Vector128<uint> bMask = Vector128.Create(0x000000FFu);
        Vector128<uint> vAlphaAnd = Vector128.Create(0xFF000000u);
        int lim4 = count - 3;

        for (; i < lim4; i += 4)
        {
            Vector128<byte> raw = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, i * 4));
            Vector128<uint> sw = (!Sse2.IsSupported || Ssse3.IsSupported)
                ? Vector128.ShuffleNative(raw, swizzle).AsUInt32()
                : ((raw.AsUInt32() & agMask) | ((raw.AsUInt32() & rMask) >>> 16) | ((raw.AsUInt32() & bMask) << 16));
            vAlphaAnd &= sw;
            sw.StoreUnsafe(ref dstRef, (nuint)i);
        }

        hasAlpha = !Vector128.EqualsAll(vAlphaAnd | Vector128.Create(0x00FFFFFFu), Vector128.Create(0xFFFFFFFFu));
        return i;
    }

    /// <summary>正向 SubtractGreen 變換（AVX2 → Vector128 零 Shuffle 位移/遮罩 → Scalar）。</summary>
    internal static void ApplyForwardSubtractGreen(uint[] pixels)
    {
        int count = pixels.Length;
        if (count == 0) return;

        ref uint pRef = ref MemoryMarshal.GetArrayDataReference(pixels);
        int i = 0;

        if (BitConverter.IsLittleEndian && Avx2.IsSupported && count >= 8)
        {
            Vector256<byte> gMask = Vector256.Create(
                (byte)1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80,
                1, 0x80, 1, 0x80, 5, 0x80, 5, 0x80, 9, 0x80, 9, 0x80, 13, 0x80, 13, 0x80);
            for (; i + 8 <= count; i += 8)
            {
                Vector256<byte> v = Vector256.LoadUnsafe(ref pRef, (nuint)i).AsByte();
                Avx2.Subtract(v, Avx2.Shuffle(v, gMask)).AsUInt32().StoreUnsafe(ref pRef, (nuint)i);
            }
        }

        if (!Avx2.IsSupported && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && count - i >= 4)
        {
            i = ApplyForwardSubtractGreenVector128Tail(ref pRef, i, count);
        }

        for (; i < count; i++)
        {
            uint p = Unsafe.Add(ref pRef, i);
            uint g = (p >> 8) & 0xFFu;
            uint r = ((p >> 16) - g) & 0xFFu;
            uint b = (p - g) & 0xFFu;
            Unsafe.Add(ref pRef, i) = (p & 0xFF00FF00u) | (r << 16) | b;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ApplyForwardSubtractGreenVector128Tail(ref uint pRef, int i, int count)
    {
        Vector128<uint> maskG = Vector128.Create(0x0000FF00u);
        int lim4 = count - 3;
        for (; i < lim4; i += 4)
        {
            Vector128<uint> v = Vector128.LoadUnsafe(ref pRef, (nuint)i);
            Vector128<uint> g = v & maskG;
            (v.AsByte() - ((g << 8) | (g >>> 8)).AsByte()).AsUInt32().StoreUnsafe(ref pRef, (nuint)i);
        }
        return i;
    }

    /// <summary>跨平台 Vector128 LZ77 最長匹配掃描（4 像素一次比較）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int FindMatchLengthFast(uint[] pixels, int cand, int pos, int maxLen)
    {
        int len = 0;
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && maxLen >= 4)
        {
            ref uint pRef = ref MemoryMarshal.GetArrayDataReference(pixels);
            int lim4 = maxLen - 3;
            while (len < lim4)
            {
                Vector128<uint> eq = Vector128.Equals(
                    Vector128.LoadUnsafe(ref pRef, (nuint)(cand + len)),
                    Vector128.LoadUnsafe(ref pRef, (nuint)(pos + len)));
                uint mask = eq.ExtractMostSignificantBits();
                if (mask != 0b1111u)
                {
                    return len + BitOperations.TrailingZeroCount(~mask & 0b1111u);
                }
                len += 4;
            }
        }
        while (len < maxLen && pixels[cand + len] == pixels[pos + len]) len++;
        return len;
    }

    /// <summary>跨平台 Vector128 預測殘差成本累計（涵蓋模式 0, 1, 2, 3, 4, 7；尾端回退標量）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long ComputePredictorCostVector128(
        uint[] orig, int width, int rx0, int x1, int ry0, int y1, int mode)
    {
        ref uint oRef = ref MemoryMarshal.GetArrayDataReference(orig);
        Vector128<byte> vZero = Vector128<byte>.Zero;
        Vector128<byte> vBlack = Vector128.Create(0xFF000000u).AsByte();
        Vector128<byte> vMaskFE = Vector128.Create((byte)0xFE);
        long cost = 0;

        for (int y = ry0; y < y1; y++)
        {
            int row = y * width;
            int top = row - width;
            int x = rx0;
            // mode 3 accesses top[x + 1..x + 4], so require x + 4 < width for the SIMD loop
            int simdEnd = mode == 3 ? Math.Min(x1 - 3, width - 4) : x1 - 3;

            for (; x < simdEnd; x += 4)
            {
                Vector128<byte> cur = Vector128.LoadUnsafe(ref oRef, (nuint)(row + x)).AsByte();
                Vector128<byte> pred = mode switch
                {
                    0 => vBlack,
                    1 => Vector128.LoadUnsafe(ref oRef, (nuint)(row + x - 1)).AsByte(),
                    2 => Vector128.LoadUnsafe(ref oRef, (nuint)(top + x)).AsByte(),
                    3 => Vector128.LoadUnsafe(ref oRef, (nuint)(top + x + 1)).AsByte(),
                    4 => Vector128.LoadUnsafe(ref oRef, (nuint)(top + x - 1)).AsByte(),
                    _ => Average2Vec128(
                        Vector128.LoadUnsafe(ref oRef, (nuint)(row + x - 1)).AsByte(),
                        Vector128.LoadUnsafe(ref oRef, (nuint)(top + x)).AsByte(),
                        vMaskFE)
                };

                Vector128<byte> diff = cur - pred;
                Vector128<byte> dist = Vector128.Min(diff, vZero - diff);
                if (Sse2.IsSupported)
                {
                    Vector128<ushort> sad = Sse2.SumAbsoluteDifferences(dist, vZero);
                    cost += sad.GetElement(0) + sad.GetElement(4);
                }
                else
                {
                    cost += Vector128.Sum(Vector128.WidenLower(dist) + Vector128.WidenUpper(dist));
                }
            }

            for (; x < x1; x++)
            {
                uint pred = PredictPixel(orig, width, x, y, mode);
                cost += ResidualCost(SubArgb(orig[row + x], pred));
            }
        }

        return cost;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average2Vec128(Vector128<byte> a, Vector128<byte> b, Vector128<byte> maskFE) =>
        (a & b) + (((a ^ b) & maskFE).AsUInt32() >>> 1).AsByte();
}

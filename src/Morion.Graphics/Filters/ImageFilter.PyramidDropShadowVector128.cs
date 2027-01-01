using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AvgBytes31Vector128(Vector128<byte> cur, Vector128<byte> nbr)
    {
        if (Sse2.IsSupported)
            return Sse2.Average(cur, Sse2.Average(cur, nbr));

        Vector128<ushort> vOne = Vector128.Create((ushort)1);
        Vector128<ushort> cLo = Vector128.WidenLower(cur);
        Vector128<ushort> cHi = Vector128.WidenUpper(cur);
        Vector128<ushort> nLo = Vector128.WidenLower(nbr);
        Vector128<ushort> nHi = Vector128.WidenUpper(nbr);
        Vector128<ushort> midLo = (cLo + nLo + vOne) >>> 1;
        Vector128<ushort> midHi = (cHi + nHi + vOne) >>> 1;
        return Vector128.Narrow((cLo + midLo + vOne) >>> 1, (cHi + midHi + vOne) >>> 1);
    }

    /// <summary>跨平台 4-px <see cref="Vector128{T}"/> 2×2 Alpha 降採樣列核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int DownsampleAlpha2x2Vector128Core(
        ref byte sRow0, ref byte sRow1, ref byte dRow, int idxDx, int gx, int gxIntEnd)
    {
        Vector128<uint> vTwo = Vector128.Create(2u);
        Vector128<byte> pack2Idx = Vector128.Create((byte)0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        int simdEnd = gxIntEnd - 3;
        for (; gx < simdEnd; gx += 4)
        {
            nuint sOff = (nuint)(((gx << 1) - idxDx) << 2);
            Vector128<uint> r0a = Vector128.LoadUnsafe(ref sRow0, sOff).AsUInt32();
            Vector128<uint> r0b = Vector128.LoadUnsafe(ref sRow0, sOff + 16).AsUInt32();
            Vector128<uint> r1a = Vector128.LoadUnsafe(ref sRow1, sOff).AsUInt32();
            Vector128<uint> r1b = Vector128.LoadUnsafe(ref sRow1, sOff + 16).AsUInt32();

            Vector128<uint> sumA = (r0a >>> 24) + (r1a >>> 24);
            Vector128<uint> sumB = (r0b >>> 24) + (r1b >>> 24);
            Vector128<uint> pA = (sumA + (sumA.AsUInt64() >>> 32).AsUInt32() + vTwo) >>> 2;
            Vector128<uint> pB = (sumB + (sumB.AsUInt64() >>> 32).AsUInt32() + vTwo) >>> 2;

            uint out4 = (Ssse3.IsSupported || !Sse2.IsSupported) ? (Vector128.ShuffleNative(pA.AsByte(), pack2Idx).AsUInt32().ToScalar() & 0x0000FFFFu) : (uint)((pA.AsUInt64().ToScalar() & 0xFFUL) | ((Sse2.UnpackHigh(pA.AsUInt64(), pA.AsUInt64()).ToScalar() & 0xFFUL) << 8));
            uint hi4 = (Ssse3.IsSupported || !Sse2.IsSupported) ? (Vector128.ShuffleNative(pB.AsByte(), pack2Idx).AsUInt32().ToScalar() << 16) : (uint)(((pB.AsUInt64().ToScalar() & 0xFFUL) << 16) | ((Sse2.UnpackHigh(pB.AsUInt64(), pB.AsUInt64()).ToScalar() & 0xFFUL) << 24));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, gx), out4 | hi4);
        }
        return gx;
    }

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> 垂直 Q8 對稱高斯模糊核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int BlurVerticalAlphaQ8Vector128Core(
        ref byte sBase, ref byte dBase, int dw, int dh, ReadOnlySpan<ushort> weights, int rad, int x)
    {
        if (dw <= 0 || dh <= 0)
            return x;
        Vector128<ushort> vW0 = Vector128.Create(weights[0]);
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        Span<Vector128<ushort>> vW = stackalloc Vector128<ushort>[rad + 1];
        for (int k = 1; k <= rad; k++) vW[k] = Vector128.Create(weights[k]);

        int intStart = Math.Min(dh, rad);
        int intEnd = Math.Max(intStart, dh - rad);

        for (; x + 16 <= dw; x += 16)
        {
            int y = 0;
            for (; y < intStart; y++)
            {
                Vector128<byte> center = Vector128.LoadUnsafe(ref sBase, (nuint)((y * dw) + x));
                Vector128<ushort> acc0 = (Vector128.WidenLower(center) * vW0) + v128;
                Vector128<ushort> acc1 = (Vector128.WidenUpper(center) * vW0) + v128;
                for (int k = 1; k <= rad; k++)
                {
                    Vector128<ushort> s0 = Vector128<ushort>.Zero, s1 = Vector128<ushort>.Zero;
                    int ym = y - k, yp = y + k;
                    if (ym >= 0)
                    {
                        Vector128<byte> vm = Vector128.LoadUnsafe(ref sBase, (nuint)((ym * dw) + x));
                        s0 += Vector128.WidenLower(vm); s1 += Vector128.WidenUpper(vm);
                    }
                    if (yp < dh)
                    {
                        Vector128<byte> vp = Vector128.LoadUnsafe(ref sBase, (nuint)((yp * dw) + x));
                        s0 += Vector128.WidenLower(vp); s1 += Vector128.WidenUpper(vp);
                    }
                    acc0 += s0 * vW[k];
                    acc1 += s1 * vW[k];
                }
                PackU16PairToBytes(acc0 >>> 8, acc1 >>> 8).StoreUnsafe(ref dBase, (nuint)((y * dw) + x));
            }

            for (; y < intEnd; y++)
            {
                int rowOff = (y * dw) + x;
                Vector128<byte> center = Vector128.LoadUnsafe(ref sBase, (nuint)rowOff);
                Vector128<ushort> acc0 = (Vector128.WidenLower(center) * vW0) + v128;
                Vector128<ushort> acc1 = (Vector128.WidenUpper(center) * vW0) + v128;
                for (int k = 1; k <= rad; k++)
                {
                    int kOff = k * dw;
                    Vector128<byte> vm = Vector128.LoadUnsafe(ref sBase, (nuint)(rowOff - kOff));
                    Vector128<byte> vp = Vector128.LoadUnsafe(ref sBase, (nuint)(rowOff + kOff));
                    acc0 += (Vector128.WidenLower(vm) + Vector128.WidenLower(vp)) * vW[k];
                    acc1 += (Vector128.WidenUpper(vm) + Vector128.WidenUpper(vp)) * vW[k];
                }
                PackU16PairToBytes(acc0 >>> 8, acc1 >>> 8).StoreUnsafe(ref dBase, (nuint)rowOff);
            }

            for (; y < dh; y++)
            {
                Vector128<byte> center = Vector128.LoadUnsafe(ref sBase, (nuint)((y * dw) + x));
                Vector128<ushort> acc0 = (Vector128.WidenLower(center) * vW0) + v128;
                Vector128<ushort> acc1 = (Vector128.WidenUpper(center) * vW0) + v128;
                for (int k = 1; k <= rad; k++)
                {
                    Vector128<ushort> s0 = Vector128<ushort>.Zero, s1 = Vector128<ushort>.Zero;
                    int ym = y - k, yp = y + k;
                    if (ym >= 0)
                    {
                        Vector128<byte> vm = Vector128.LoadUnsafe(ref sBase, (nuint)((ym * dw) + x));
                        s0 += Vector128.WidenLower(vm); s1 += Vector128.WidenUpper(vm);
                    }
                    if (yp < dh)
                    {
                        Vector128<byte> vp = Vector128.LoadUnsafe(ref sBase, (nuint)((yp * dw) + x));
                        s0 += Vector128.WidenLower(vp); s1 += Vector128.WidenUpper(vp);
                    }
                    acc0 += s0 * vW[k];
                    acc1 += s1 * vW[k];
                }
                PackU16PairToBytes(acc0 >>> 8, acc1 >>> 8).StoreUnsafe(ref dBase, (nuint)((y * dw) + x));
            }
        }
        return x;
    }

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> 水平 Q8 對稱高斯模糊列核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int BlurHorizontalAlphaQ8RowVector128Core(
        ref byte pBase, ref byte dRow, int dw, ReadOnlySpan<ushort> weights, int rad, byte colorA)
    {
        bool scaleA = colorA < 255;
        Vector128<ushort> vW0 = Vector128.Create(weights[0]);
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        Vector128<ushort> v257 = Vector128.Create((ushort)257);
        Vector128<ushort> vColorA = Vector128.Create((ushort)colorA);
        Span<Vector128<ushort>> vW = stackalloc Vector128<ushort>[rad + 1];
        for (int k = 1; k <= rad; k++) vW[k] = Vector128.Create(weights[k]);

        int x = 0;
        for (; x + 16 <= dw; x += 16)
        {
            int cOff = x + rad;
            Vector128<byte> center = Vector128.LoadUnsafe(ref pBase, (nuint)cOff);
            Vector128<ushort> acc0 = (Vector128.WidenLower(center) * vW0) + v128;
            Vector128<ushort> acc1 = (Vector128.WidenUpper(center) * vW0) + v128;
            for (int k = 1; k <= rad; k++)
            {
                Vector128<byte> vl = Vector128.LoadUnsafe(ref pBase, (nuint)(cOff - k));
                Vector128<byte> vr = Vector128.LoadUnsafe(ref pBase, (nuint)(cOff + k));
                acc0 += (Vector128.WidenLower(vl) + Vector128.WidenLower(vr)) * vW[k];
                acc1 += (Vector128.WidenUpper(vl) + Vector128.WidenUpper(vr)) * vW[k];
            }
            Vector128<ushort> q0 = acc0 >>> 8;
            Vector128<ushort> q1 = acc1 >>> 8;
            if (scaleA)
            {
                q0 = MulHighU16((q0 * vColorA) + v128, v257);
                q1 = MulHighU16((q1 * vColorA) + v128, v257);
            }
            PackU16PairToBytes(q0, q1).StoreUnsafe(ref dRow, (nuint)x);
        }
        return x;
    }

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> (3/4, 1/4) 位元組混色核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int BlendBytesAvg31Vector128Core(ref byte rCur, ref byte rNbr, ref byte dst, int i, int count)
    {
        for (; i + 16 <= count; i += 16)
        {
            Vector128<byte> cur = Vector128.LoadUnsafe(ref rCur, (nuint)i);
            Vector128<byte> nbr = Vector128.LoadUnsafe(ref rNbr, (nuint)i);
            AvgBytes31Vector128(cur, nbr).StoreUnsafe(ref dst, (nuint)i);
        }
        return i;
    }

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> 2× 雙線性升採樣列核心（供非 AVX2 平台與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int UpsampleAlphaRowX2Vector128Core(ref byte sRow, int sw, ref byte dRow, int dx)
    {
        int simdLimit = sw - 17;
        if (Sse2.IsSupported)
        {
            for (; dx <= simdLimit; dx += 16)
            {
                Vector128<byte> prev = Vector128.LoadUnsafe(ref sRow, (nuint)(dx - 1));
                Vector128<byte> cur = Vector128.LoadUnsafe(ref sRow, (nuint)dx);
                Vector128<byte> next = Vector128.LoadUnsafe(ref sRow, (nuint)(dx + 1));
                Vector128<byte> even = Sse2.Average(cur, Sse2.Average(cur, prev));
                Vector128<byte> odd = Sse2.Average(cur, Sse2.Average(cur, next));
                nuint dOff = (nuint)(dx << 1);
                Sse2.UnpackLow(even, odd).StoreUnsafe(ref dRow, dOff);
                Sse2.UnpackHigh(even, odd).StoreUnsafe(ref dRow, dOff + 16);
            }
            return dx;
        }

        for (; dx <= simdLimit; dx += 16)
        {
            Vector128<byte> prev = Vector128.LoadUnsafe(ref sRow, (nuint)(dx - 1));
            Vector128<byte> cur = Vector128.LoadUnsafe(ref sRow, (nuint)dx);
            Vector128<byte> next = Vector128.LoadUnsafe(ref sRow, (nuint)(dx + 1));
            Vector128<byte> even = AvgBytes31Vector128(cur, prev);
            Vector128<byte> odd = AvgBytes31Vector128(cur, next);
            nuint dOff = (nuint)(dx << 1);
            Vector128<byte> outLo = Vector128.Create(
                even.GetElement(0), odd.GetElement(0), even.GetElement(1), odd.GetElement(1),
                even.GetElement(2), odd.GetElement(2), even.GetElement(3), odd.GetElement(3),
                even.GetElement(4), odd.GetElement(4), even.GetElement(5), odd.GetElement(5),
                even.GetElement(6), odd.GetElement(6), even.GetElement(7), odd.GetElement(7));
            Vector128<byte> outHi = Vector128.Create(
                even.GetElement(8), odd.GetElement(8), even.GetElement(9), odd.GetElement(9),
                even.GetElement(10), odd.GetElement(10), even.GetElement(11), odd.GetElement(11),
                even.GetElement(12), odd.GetElement(12), even.GetElement(13), odd.GetElement(13),
                even.GetElement(14), odd.GetElement(14), even.GetElement(15), odd.GetElement(15));
            outLo.StoreUnsafe(ref dRow, dOff);
            outHi.StoreUnsafe(ref dRow, dOff + 16);
        }
        return dx;
    }

    /// <summary>跨平台 4-px <see cref="Vector128{T}"/> 陰影合成列核心（供非 AVX2 平台、尾段與測試基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int CompositeShadowRowVector128Core(
        byte[] sPixels, byte[] dstPixels, int rowByteBase,
        ref byte sRow, ref byte dRow, ref byte shRowRef,
        uint shadowRgb, Color shadowColor, bool shadowOnly,
        int x, int colLen, ref bool hasAlpha)
    {
        Vector128<uint> vAlphaMask = Vector128.Create(0xFF000000u);
        Vector128<uint> vShadowRgb = Vector128.Create(shadowRgb);
        Vector128<uint> vZero = Vector128<uint>.Zero;
        Vector128<uint> vMinAlpha = Vector128.Create(0xFFu);

        for (; x + 4 <= colLen; x += 4)
        {
            nuint bOff = (nuint)(x << 2);
            if (!shadowOnly)
            {
                Vector128<uint> fg = Vector128.LoadUnsafe(ref sRow, bOff).AsUInt32();
                Vector128<uint> fgA = fg & vAlphaMask;
                if (Vector128.EqualsAll(fgA, vAlphaMask))
                {
                    fg.AsByte().StoreUnsafe(ref dRow, bOff);
                    continue;
                }
                if (Vector128.EqualsAll(fgA, vZero))
                {
                    uint raw4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref shRowRef, x));
                    Vector128<uint> shA = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(raw4).AsByte()));
                    vMinAlpha = Vector128.Min(vMinAlpha, shA);
                    Vector128<uint> nonZero = Vector128.GreaterThan(shA, vZero);
                    Vector128<uint> outPx = ((shA << 24) | vShadowRgb) & nonZero;
                    outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                    continue;
                }

                if (CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, 4, ref shRowRef, shadowColor, shadowOnly: false))
                    hasAlpha = true;
            }
            else
            {
                uint raw4 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref shRowRef, x));
                Vector128<uint> shA = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(raw4).AsByte()));
                vMinAlpha = Vector128.Min(vMinAlpha, shA);
                Vector128<uint> nonZero = Vector128.GreaterThan(shA, vZero);
                Vector128<uint> outPx = ((shA << 24) | vShadowRgb) & nonZero;
                outPx.AsByte().StoreUnsafe(ref dRow, bOff);
            }
        }

        if (!Vector128.EqualsAll(vMinAlpha, Vector128.Create(0xFFu)))
            hasAlpha = true;
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool CompositeShadowRowSimd(
        byte[] sPixels, byte[] dstPixels, int imgW, int y,
        ref byte shRowRef, uint shadowRgb, Color shadowColor, bool shadowOnly,
        int colStart = 0, int colLen = -1)
    {
        if (colLen < 0) colLen = imgW - colStart;
        bool hasAlpha = false;
        int rowByteBase = ((y * imgW) + colStart) * 4;
        ref byte sRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(sPixels), rowByteBase);
        ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstPixels), rowByteBase);
        int x = 0;

        if (Avx512F.IsSupported && Avx512BW.IsSupported && colLen >= 16)
        {
            Vector512<uint> vAlphaMask = Vector512.Create(0xFF000000u);
            Vector512<uint> vShadowRgb = Vector512.Create(shadowRgb);
            Vector512<uint> vZero = Vector512<uint>.Zero;
            Vector512<uint> vMinAlpha = Vector512.Create(0xFFu);

            for (; x + 16 <= colLen; x += 16)
            {
                nuint bOff = (nuint)(x << 2);
                if (!shadowOnly)
                {
                    Vector512<uint> fg = Vector512.LoadUnsafe(ref sRow, bOff).AsUInt32();
                    Vector512<uint> fgA = Avx512F.And(fg, vAlphaMask);
                    if (fgA == vAlphaMask)
                    {
                        fg.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }
                    if (fgA == vZero)
                    {
                        Vector512<uint> shA = Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref shRowRef, (nuint)x)).AsUInt32();
                        vMinAlpha = Avx512F.Min(vMinAlpha, shA);
                        Vector512<uint> nonZero = Vector512.GreaterThan(shA, vZero);
                        Vector512<uint> outPx = Avx512F.And(Avx512F.Or(Avx512F.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                        outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }

                    if (CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, 16, ref shRowRef, shadowColor, shadowOnly: false))
                        hasAlpha = true;
                }
                else
                {
                    Vector512<uint> shA = Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref shRowRef, (nuint)x)).AsUInt32();
                    vMinAlpha = Avx512F.Min(vMinAlpha, shA);
                    Vector512<uint> nonZero = Vector512.GreaterThan(shA, vZero);
                    Vector512<uint> outPx = Avx512F.And(Avx512F.Or(Avx512F.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                    outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                }
            }

            if (vMinAlpha != Vector512.Create(0xFFu)) hasAlpha = true;
        }
        else if (Avx2.IsSupported && colLen >= 8)
        {
            Vector256<uint> vAlphaMask = Vector256.Create(0xFF000000u);
            Vector256<uint> vShadowRgb = Vector256.Create(shadowRgb);
            Vector256<uint> vZero = Vector256<uint>.Zero;
            Vector256<uint> vMinAlpha = Vector256.Create(0xFFu);

            for (; x + 8 <= colLen; x += 8)
            {
                nuint bOff = (nuint)(x << 2);
                if (!shadowOnly)
                {
                    Vector256<uint> fg = Vector256.LoadUnsafe(ref sRow, bOff).AsUInt32();
                    Vector256<uint> fgA = Avx2.And(fg, vAlphaMask);
                    if (Avx2.MoveMask(Avx2.CompareEqual(fgA, vAlphaMask).AsByte()) == -1)
                    {
                        fg.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }
                    if (Avx2.TestZ(fgA, fgA))
                    {
                        ulong raw8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref shRowRef, x));
                        Vector256<uint> shA = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(raw8).AsByte()).AsUInt32();
                        vMinAlpha = Avx2.Min(vMinAlpha, shA);
                        Vector256<uint> nonZero = Avx2.CompareGreaterThan(shA.AsInt32(), vZero.AsInt32()).AsUInt32();
                        Vector256<uint> outPx = Avx2.And(Avx2.Or(Avx2.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                        outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }

                    if (CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, 8, ref shRowRef, shadowColor, shadowOnly: false))
                        hasAlpha = true;
                }
                else
                {
                    ulong raw8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref shRowRef, x));
                    Vector256<uint> shA = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(raw8).AsByte()).AsUInt32();
                    vMinAlpha = Avx2.Min(vMinAlpha, shA);
                    Vector256<uint> nonZero = Avx2.CompareGreaterThan(shA.AsInt32(), vZero.AsInt32()).AsUInt32();
                    Vector256<uint> outPx = Avx2.And(Avx2.Or(Avx2.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                    outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                }
            }

            if (Avx2.MoveMask(Avx2.CompareEqual(vMinAlpha, Vector256.Create(0xFFu)).AsByte()) != -1) hasAlpha = true;
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && colLen - x >= 4)
        {
            x = CompositeShadowRowVector128Core(
                sPixels, dstPixels, rowByteBase, ref sRow, ref dRow, ref shRowRef,
                shadowRgb, shadowColor, shadowOnly, x, colLen, ref hasAlpha);
        }

        if (x < colLen &&
            CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, colLen - x, ref shRowRef, shadowColor, shadowOnly))
        {
            hasAlpha = true;
        }
        return hasAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompositeShadowSpanScalar(
        byte[] sPixels, byte[] dstPixels, int rowByteBase, int startX, int count,
        ref byte shRowRef, Color shadowColor, bool shadowOnly)
    {
        bool hasAlpha = false;
        int endX = startX + count;
        for (int c = startX; c < endX; c++)
        {
            int pi = rowByteBase + (c << 2);
            if (!shadowOnly)
            {
                byte srcA = sPixels[pi + 3];
                if (srcA == 255)
                {
                    dstPixels[pi] = sPixels[pi];
                    dstPixels[pi + 1] = sPixels[pi + 1];
                    dstPixels[pi + 2] = sPixels[pi + 2];
                    dstPixels[pi + 3] = 255;
                    continue;
                }
            }

            byte sa = Unsafe.Add(ref shRowRef, c);
            if (sa > 0)
            {
                dstPixels[pi] = shadowColor.R;
                dstPixels[pi + 1] = shadowColor.G;
                dstPixels[pi + 2] = shadowColor.B;
                dstPixels[pi + 3] = sa;
            }
            else
            {
                dstPixels[pi] = 0;
                dstPixels[pi + 1] = 0;
                dstPixels[pi + 2] = 0;
                dstPixels[pi + 3] = 0;
            }
            if (!shadowOnly && sPixels[pi + 3] > 0)
            {
                Surface.SoftwareGraphicsRasterizer.BlendPixel(
                    dstPixels, pi, new Color(sPixels[pi], sPixels[pi + 1], sPixels[pi + 2], sPixels[pi + 3]));
            }
            if (dstPixels[pi + 3] < 255) hasAlpha = true;
        }
        return hasAlpha;
    }
}

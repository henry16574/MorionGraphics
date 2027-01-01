using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Photo;

public static partial class PhotoFilters
{
    private const double Log2E = 1.4426950408889634;

    /// <summary>
    /// 純託管零複製內部直讀 + 半徑分組 + AVX-512F / AVX2 多項式 <c>exp2</c> 雙邊保邊濾波（穩態 0 B 配置）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BilateralFilterDirectSimd(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int w,
        int h,
        int ch,
        int srcStride,
        int dstStride,
        int radius,
        int tapCount,
        ReadOnlySpan<int> offsets,
        ReadOnlySpan<float> spaceWeights,
        ReadOnlySpan<float> colorLut,
        double colorCoeff,
        PhotoBorderMode border)
    {
        Span<int> tapDx = stackalloc int[tapCount];
        Span<int> tapDy = stackalloc int[tapCount];
        Span<int> tapOff = stackalloc int[tapCount];
        Span<float> tapW = stackalloc float[tapCount];
        int activeTaps = 0;
        for (int k = 0; k < tapCount; k++)
        {
            int dx = offsets[k * 2];
            int dy = offsets[(k * 2) + 1];
            if (dx == 0 && dy == 0) continue;
            tapDx[activeTaps] = dx;
            tapDy[activeTaps] = dy;
            tapOff[activeTaps] = (dy * srcStride) + (dx * ch);
            tapW[activeTaps] = spaceWeights[k];
            activeTaps++;
        }

        Span<float> groupW = stackalloc float[activeTaps];
        Span<int> groupStart = stackalloc int[activeTaps];
        Span<int> groupLen = stackalloc int[activeTaps];
        Span<int> groupedOff = stackalloc int[activeTaps];
        int groupCount = 0;
        if (ch == 1)
        {
            Span<int> tapGroup = stackalloc int[activeTaps];
            for (int k = 0; k < activeTaps; k++)
            {
                float wt = tapW[k];
                int g = -1;
                for (int j = 0; j < groupCount; j++)
                {
                    if (groupW[j] == wt) { g = j; break; }
                }
                if (g < 0)
                {
                    g = groupCount++;
                    groupW[g] = wt;
                    groupLen[g] = 0;
                }
                tapGroup[k] = g;
                groupLen[g]++;
            }
            int cursor = 0;
            Span<int> writePtr = stackalloc int[groupCount];
            for (int g = 0; g < groupCount; g++)
            {
                groupStart[g] = cursor;
                writePtr[g] = cursor;
                cursor += groupLen[g];
            }
            for (int k = 0; k < activeTaps; k++)
            {
                groupedOff[writePtr[tapGroup[k]]++] = tapOff[k];
            }
        }

        float colorCoeffLog2e = (float)(colorCoeff * Log2E);
        if (ch == 1)
        {
            Bilateral1ChDirectRange(
                src, dst, w, h, srcStride, dstStride, radius, activeTaps,
                tapDx, tapDy, tapOff, tapW, colorLut, colorCoeffLog2e,
                groupCount, groupStart, groupLen, groupW, groupedOff, border);
        }
        else
        {
            BilateralColorDirectRange(
                src, dst, w, h, ch, srcStride, dstStride, radius, activeTaps,
                tapDx, tapDy, tapOff, tapW, colorLut, border);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> FastExp2Avx512(Vector512<float> t)
    {
        Vector512<float> k = Avx512F.RoundScale(t, 0x08);
        Vector512<float> f = t - k;
        Vector512<float> p = Avx512F.FusedMultiplyAdd(Vector512.Create(0.0013333558f), f, Vector512.Create(0.0096181291f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(0.0555041087f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(0.2402265070f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(0.6931471806f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(1.0f));
        return Avx512F.Scale(p, k);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> FastExp2Avx2(Vector256<float> t)
    {
        Vector256<float> k = Avx.RoundToNearestInteger(t);
        Vector256<float> f = t - k;
        Vector256<float> p = Fma.IsSupported
            ? Fma.MultiplyAdd(Vector256.Create(0.0013333558f), f, Vector256.Create(0.0096181291f))
            : (Vector256.Create(0.0013333558f) * f) + Vector256.Create(0.0096181291f);
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(p, f, Vector256.Create(0.0555041087f))
            : (p * f) + Vector256.Create(0.0555041087f);
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(p, f, Vector256.Create(0.2402265070f))
            : (p * f) + Vector256.Create(0.2402265070f);
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(p, f, Vector256.Create(0.6931471806f))
            : (p * f) + Vector256.Create(0.6931471806f);
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(p, f, Vector256.Create(1.0f))
            : (p * f) + Vector256.Create(1.0f);
        Vector256<int> expBits = Avx2.ShiftLeftLogical(Avx.ConvertToVector256Int32(k) + Vector256.Create(127), 23);
        return p * expBits.AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Bilateral1ChDirectRange(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int w,
        int h,
        int srcStride,
        int dstStride,
        int r,
        int activeTaps,
        ReadOnlySpan<int> tapDx,
        ReadOnlySpan<int> tapDy,
        ReadOnlySpan<int> tapOff,
        ReadOnlySpan<float> tapW,
        ReadOnlySpan<float> lut,
        float colorCoeffLog2e,
        int groupCount,
        ReadOnlySpan<int> groupStart,
        ReadOnlySpan<int> groupLen,
        ReadOnlySpan<float> groupW,
        ReadOnlySpan<int> groupedOff,
        PhotoBorderMode border)
    {
        ref byte srcRef = ref MemoryMarshal.GetReference(src);
        ref byte dstRef = ref MemoryMarshal.GetReference(dst);
        ref float lutRef = ref MemoryMarshal.GetReference(lut);
        ref float tapWRef = ref MemoryMarshal.GetReference(tapW);
        ref int tapOffRef = ref MemoryMarshal.GetReference(tapOff);
        ref int groupStartRef = ref MemoryMarshal.GetReference(groupStart);
        ref int groupLenRef = ref MemoryMarshal.GetReference(groupLen);
        ref float groupWRef = ref MemoryMarshal.GetReference(groupW);
        ref int groupedOffRef = ref MemoryMarshal.GetReference(groupedOff);

        int interiorXStart = r;
        int interiorXEnd = w - r;
        bool hasInterior = interiorXEnd > interiorXStart && h > r * 2;
        bool useAvx512 = hasInterior && BitConverter.IsLittleEndian && Avx512F.IsSupported && (interiorXEnd - interiorXStart) >= 16;
        bool useAvx2 = hasInterior && !useAvx512 && BitConverter.IsLittleEndian && Avx2.IsSupported && (interiorXEnd - interiorXStart) >= 8;

        for (int y = 0; y < h; y++)
        {
            int sRowOff = y * srcStride;
            int dRowOff = y * dstStride;

            if (!hasInterior || y < r || y >= h - r)
            {
                for (int x = 0; x < w; x++)
                {
                    Unsafe.Add(ref dstRef, dRowOff + x) = Bilateral1ChBorderPixel(
                        ref srcRef, srcStride, w, h, x, y, Unsafe.Add(ref srcRef, sRowOff + x),
                        activeTaps, tapDx, tapDy, tapW, lut, border);
                }
                continue;
            }

            for (int x = 0; x < interiorXStart; x++)
            {
                Unsafe.Add(ref dstRef, dRowOff + x) = Bilateral1ChBorderPixel(
                    ref srcRef, srcStride, w, h, x, y, Unsafe.Add(ref srcRef, sRowOff + x),
                    activeTaps, tapDx, tapDy, tapW, lut, border);
            }

            int xCur = interiorXStart;
            if (useAvx512)
            {
                Vector512<float> vOne = Vector512.Create(1.0f);
                Vector512<float> vZero = Vector512<float>.Zero;
                Vector512<float> vMax = Vector512.Create(255.0f);
                Vector512<float> vMinExp = Vector512.Create(-126.0f);
                Vector512<float> vCoeff = Vector512.Create(colorCoeffLog2e);

                for (; xCur + 16 <= interiorXEnd; xCur += 16)
                {
                    ref byte pc = ref Unsafe.Add(ref srcRef, sRowOff + xCur);
                    Vector512<float> vcF = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref pc)));
                    Vector512<float> vSum = vcF;
                    Vector512<float> vWSum = vOne;

                    for (int g = 0; g < groupCount; g++)
                    {
                        int start = Unsafe.Add(ref groupStartRef, g);
                        int end = start + Unsafe.Add(ref groupLenRef, g);
                        Vector512<float> gSum = vZero;
                        Vector512<float> gWSum = vZero;
                        for (int k = start; k < end; k++)
                        {
                            ref byte pn = ref Unsafe.Add(ref pc, Unsafe.Add(ref groupedOffRef, k));
                            Vector512<float> vnF = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref pn)));
                            Vector512<float> diff = vnF - vcF;
                            Vector512<float> t = Vector512.Max((diff * diff) * vCoeff, vMinExp);
                            Vector512<float> vExp = FastExp2Avx512(t);
                            gSum = Avx512F.FusedMultiplyAdd(vnF, vExp, gSum);
                            gWSum += vExp;
                        }
                        Vector512<float> vGW = Vector512.Create(Unsafe.Add(ref groupWRef, g));
                        vSum = Avx512F.FusedMultiplyAdd(gSum, vGW, vSum);
                        vWSum = Avx512F.FusedMultiplyAdd(gWSum, vGW, vWSum);
                    }

                    Vector512<float> resF = Vector512.Min(Vector512.Max(vSum / vWSum, vZero), vMax);
                    Avx512F.ConvertToVector128Byte(Avx512F.ConvertToVector512Int32(resF)).StoreUnsafe(ref Unsafe.Add(ref dstRef, dRowOff + xCur));
                }
            }
            else if (useAvx2)
            {
                Vector256<float> vOne = Vector256.Create(1.0f);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> vMax = Vector256.Create(255.0f);
                Vector256<float> vMinExp = Vector256.Create(-126.0f);
                Vector256<float> vCoeff = Vector256.Create(colorCoeffLog2e);

                for (; xCur + 8 <= interiorXEnd; xCur += 8)
                {
                    ref byte pc = ref Unsafe.Add(ref srcRef, sRowOff + xCur);
                    Vector128<byte> cBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref pc)).AsByte();
                    Vector256<float> vcF = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(cBytes));
                    Vector256<float> vSum = vcF;
                    Vector256<float> vWSum = vOne;

                    for (int g = 0; g < groupCount; g++)
                    {
                        int start = Unsafe.Add(ref groupStartRef, g);
                        int end = start + Unsafe.Add(ref groupLenRef, g);
                        Vector256<float> gSum = vZero;
                        Vector256<float> gWSum = vZero;
                        for (int k = start; k < end; k++)
                        {
                            ref byte pn = ref Unsafe.Add(ref pc, Unsafe.Add(ref groupedOffRef, k));
                            Vector128<byte> nBytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref pn)).AsByte();
                            Vector256<float> vnF = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(nBytes));
                            Vector256<float> diff = vnF - vcF;
                            Vector256<float> t = Vector256.Max((diff * diff) * vCoeff, vMinExp);
                            Vector256<float> vExp = FastExp2Avx2(t);
                            gSum = Fma.IsSupported ? Fma.MultiplyAdd(vnF, vExp, gSum) : gSum + (vnF * vExp);
                            gWSum += vExp;
                        }
                        Vector256<float> vGW = Vector256.Create(Unsafe.Add(ref groupWRef, g));
                        vSum = Fma.IsSupported ? Fma.MultiplyAdd(gSum, vGW, vSum) : vSum + (gSum * vGW);
                        vWSum = Fma.IsSupported ? Fma.MultiplyAdd(gWSum, vGW, vWSum) : vWSum + (gWSum * vGW);
                    }

                    Vector256<float> resF = Vector256.Min(Vector256.Max(vSum / vWSum, vZero), vMax);
                    Vector256<int> resI = Avx.ConvertToVector256Int32(resF);
                    Vector128<short> s16 = Avx2.PackSignedSaturate(resI.GetLower(), resI.GetUpper());
                    Vector128<byte> u8 = Sse2.PackUnsignedSaturate(s16, s16);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, dRowOff + xCur), u8.AsUInt64().GetElement(0));
                }
            }

            for (; xCur < interiorXEnd; xCur++)
            {
                ref byte pc = ref Unsafe.Add(ref srcRef, sRowOff + xCur);
                int c0 = pc;
                float sum = c0, wSum = 1.0f;
                for (int k = 0; k < activeTaps; k++)
                {
                    int v = Unsafe.Add(ref pc, Unsafe.Add(ref tapOffRef, k));
                    int diff = v - c0;
                    if (diff < 0) diff = -diff;
                    float wt = Unsafe.Add(ref tapWRef, k) * Unsafe.Add(ref lutRef, diff);
                    sum += v * wt;
                    wSum += wt;
                }
                Unsafe.Add(ref dstRef, dRowOff + xCur) = (byte)Math.Clamp(MathF.Round(sum / wSum), 0f, 255f);
            }

            for (int x = interiorXEnd; x < w; x++)
            {
                Unsafe.Add(ref dstRef, dRowOff + x) = Bilateral1ChBorderPixel(
                    ref srcRef, srcStride, w, h, x, y, Unsafe.Add(ref srcRef, sRowOff + x),
                    activeTaps, tapDx, tapDy, tapW, lut, border);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Bilateral1ChBorderPixel(
        ref byte srcRef, int srcStride, int w, int h, int x, int y, int c0,
        int activeTaps, ReadOnlySpan<int> tapDx, ReadOnlySpan<int> tapDy,
        ReadOnlySpan<float> tapW, ReadOnlySpan<float> lut, PhotoBorderMode border)
    {
        float sum = c0, wSum = 1.0f;
        for (int k = 0; k < activeTaps; k++)
        {
            int sy = PhotoBorder.Interpolate(y + tapDy[k], h, border);
            int sx = PhotoBorder.Interpolate(x + tapDx[k], w, border);
            int v = (sy < 0 || sx < 0) ? 0 : Unsafe.Add(ref srcRef, (sy * srcStride) + sx);
            int diff = v - c0;
            if (diff < 0) diff = -diff;
            float wt = tapW[k] * lut[diff];
            sum += v * wt;
            wSum += wt;
        }
        return (byte)Math.Clamp(MathF.Round(sum / wSum), 0f, 255f);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BilateralColorDirectRange(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int w,
        int h,
        int ch,
        int srcStride,
        int dstStride,
        int r,
        int activeTaps,
        ReadOnlySpan<int> tapDx,
        ReadOnlySpan<int> tapDy,
        ReadOnlySpan<int> tapOff,
        ReadOnlySpan<float> tapW,
        ReadOnlySpan<float> lut,
        PhotoBorderMode border)
    {
        ref byte srcRef = ref MemoryMarshal.GetReference(src);
        ref byte dstRef = ref MemoryMarshal.GetReference(dst);
        ref float lutRef = ref MemoryMarshal.GetReference(lut);
        ref float tapWRef = ref MemoryMarshal.GetReference(tapW);
        ref int tapOffRef = ref MemoryMarshal.GetReference(tapOff);

        int interiorXStart = r;
        int interiorXEnd = w - r;
        bool hasInterior = interiorXEnd > interiorXStart && h > r * 2;

        for (int y = 0; y < h; y++)
        {
            int sRowOff = y * srcStride;
            int dRowOff = y * dstStride;

            if (!hasInterior || y < r || y >= h - r)
            {
                for (int x = 0; x < w; x++)
                    BilateralColorBorderPixel(ref srcRef, ref dstRef, srcStride, w, h, ch, x, y, sRowOff + (x * ch), dRowOff + (x * ch), activeTaps, tapDx, tapDy, tapW, lut, border);
                continue;
            }

            for (int x = 0; x < interiorXStart; x++)
                BilateralColorBorderPixel(ref srcRef, ref dstRef, srcStride, w, h, ch, x, y, sRowOff + (x * ch), dRowOff + (x * ch), activeTaps, tapDx, tapDy, tapW, lut, border);

            for (int x = interiorXStart; x < interiorXEnd; x++)
            {
                int ci = x * ch;
                ref byte pc = ref Unsafe.Add(ref srcRef, sRowOff + ci);
                int c0 = pc, c1 = Unsafe.Add(ref pc, 1), c2 = Unsafe.Add(ref pc, 2);
                float s0 = c0, s1 = c1, s2 = c2, wSum = 1.0f;

                for (int k = 0; k < activeTaps; k++)
                {
                    ref byte pn = ref Unsafe.Add(ref pc, Unsafe.Add(ref tapOffRef, k));
                    int v0 = pn, v1 = Unsafe.Add(ref pn, 1), v2 = Unsafe.Add(ref pn, 2);
                    int d0 = v0 - c0; if (d0 < 0) d0 = -d0;
                    int d1 = v1 - c1; if (d1 < 0) d1 = -d1;
                    int d2 = v2 - c2; if (d2 < 0) d2 = -d2;
                    float wt = Unsafe.Add(ref tapWRef, k) * Unsafe.Add(ref lutRef, d0 + d1 + d2);
                    s0 += v0 * wt; s1 += v1 * wt; s2 += v2 * wt;
                    wSum += wt;
                }

                float inv = 1.0f / wSum;
                ref byte pd = ref Unsafe.Add(ref dstRef, dRowOff + ci);
                pd = (byte)Math.Clamp(MathF.Round(s0 * inv), 0f, 255f);
                Unsafe.Add(ref pd, 1) = (byte)Math.Clamp(MathF.Round(s1 * inv), 0f, 255f);
                Unsafe.Add(ref pd, 2) = (byte)Math.Clamp(MathF.Round(s2 * inv), 0f, 255f);
                if (ch == 4) Unsafe.Add(ref pd, 3) = Unsafe.Add(ref pc, 3);
            }

            for (int x = interiorXEnd; x < w; x++)
                BilateralColorBorderPixel(ref srcRef, ref dstRef, srcStride, w, h, ch, x, y, sRowOff + (x * ch), dRowOff + (x * ch), activeTaps, tapDx, tapDy, tapW, lut, border);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BilateralColorBorderPixel(
        ref byte srcRef, ref byte dstRef, int srcStride, int w, int h, int ch, int x, int y,
        int srcOff, int dstOff, int activeTaps, ReadOnlySpan<int> tapDx, ReadOnlySpan<int> tapDy,
        ReadOnlySpan<float> tapW, ReadOnlySpan<float> lut, PhotoBorderMode border)
    {
        ref byte pc = ref Unsafe.Add(ref srcRef, srcOff);
        int c0 = pc, c1 = Unsafe.Add(ref pc, 1), c2 = Unsafe.Add(ref pc, 2);
        float s0 = c0, s1 = c1, s2 = c2, wSum = 1.0f;
        for (int k = 0; k < activeTaps; k++)
        {
            int sy = PhotoBorder.Interpolate(y + tapDy[k], h, border);
            int sx = PhotoBorder.Interpolate(x + tapDx[k], w, border);
            int v0 = 0, v1 = 0, v2 = 0;
            if (sy >= 0 && sx >= 0)
            {
                ref byte pn = ref Unsafe.Add(ref srcRef, (sy * srcStride) + (sx * ch));
                v0 = pn; v1 = Unsafe.Add(ref pn, 1); v2 = Unsafe.Add(ref pn, 2);
            }
            int d0 = v0 - c0; if (d0 < 0) d0 = -d0;
            int d1 = v1 - c1; if (d1 < 0) d1 = -d1;
            int d2 = v2 - c2; if (d2 < 0) d2 = -d2;
            float wt = tapW[k] * lut[d0 + d1 + d2];
            s0 += v0 * wt; s1 += v1 * wt; s2 += v2 * wt;
            wSum += wt;
        }
        float inv = 1.0f / wSum;
        ref byte pd = ref Unsafe.Add(ref dstRef, dstOff);
        pd = (byte)Math.Clamp(MathF.Round(s0 * inv), 0f, 255f);
        Unsafe.Add(ref pd, 1) = (byte)Math.Clamp(MathF.Round(s1 * inv), 0f, 255f);
        Unsafe.Add(ref pd, 2) = (byte)Math.Clamp(MathF.Round(s2 * inv), 0f, 255f);
        if (ch == 4) Unsafe.Add(ref pd, 3) = Unsafe.Add(ref pc, 3);
    }
}

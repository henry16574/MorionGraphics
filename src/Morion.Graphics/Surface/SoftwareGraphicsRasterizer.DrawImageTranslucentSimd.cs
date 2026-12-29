using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    // 128 * (4B sx + 4B wx + 16B SoA float) + 16 * 4 * 4B tmp = 3,328 bytes (strictly <= 4 KB stackalloc).
    private const int TranslucentMaxStripPixels = 128;

    /// <summary>
    /// 分離式 AVX-512F / AVX2 整圖半透明雙線性縮放與 SrcOver 合成快速路徑。
    /// 依固定條帶大小於堆疊配置 SoA 預乘緩衝（總量 3,328 bytes，&lt;= 4 KB），每列僅做一次連續垂直預乘混色，
    /// 再以相鄰 float 配對讀取完成零跨行 gather 之水平濾波與合成。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryDrawTranslucentScaledImageSimd(
        byte[] buffer,
        int bufW,
        int x0,
        int x1,
        int y0,
        int y1,
        byte[] pxData,
        int iw,
        int ih,
        RectF dest,
        RectF src,
        bool flipV,
        float opacity,
        int fxStart16,
        int fxStep16,
        int maxFx16)
    {
        if (!BitConverter.IsLittleEndian || !Avx2.IsSupported || !float.IsFinite(opacity) || opacity > 1f) return false;
        if (ReferenceEquals(buffer, pxData)) return false;
        if (y1 <= y0 || x1 <= x0 || opacity <= 0f) return true;
        if (iw <= 0 || ih <= 0 || bufW <= 0 || x0 < 0 || y0 < 0 || x1 > bufW) return false;
        if (iw > 32700 || ih > 32700 ||
            !float.IsFinite(dest.Y) || !float.IsFinite(dest.Height) || dest.Height <= 0f ||
            !float.IsFinite(src.X) || !float.IsFinite(src.Y) || !float.IsFinite(src.Width) || !float.IsFinite(src.Height) ||
            MathF.Abs(src.X) > 32700f || MathF.Abs(src.Right) > 32700f ||
            MathF.Abs(src.Width / MathF.Max(1e-4f, dest.Width)) > 16000f)
        {
            return false;
        }

        long srcBytes = (long)iw * ih * 4;
        long dstBytes = (long)y1 * bufW * 4;
        if (srcBytes > int.MaxValue || dstBytes > int.MaxValue ||
            pxData.Length < srcBytes || buffer.Length < dstBytes)
        {
            return false;
        }

        if (maxFx16 < 0 || maxFx16 > ((iw - 1) << 16)) return false;

        int totalCount = x1 - x0;
        if (totalCount < 8) return false;

        if ((long)fxStep16 == int.MinValue) return false;
        int absStep = Math.Abs(fxStep16);
        if (absStep > (int.MaxValue >> 4)) return false;

        long totalFxEnd = (long)fxStart16 + ((long)(totalCount - 1) * fxStep16);
        if (totalFxEnd < int.MinValue || totalFxEnd > int.MaxValue) return false;

        // Ensure each strip stays within TranslucentMaxStripPixels unique source pixels (max delta = 126 -> <= 128 vRow px).
        int maxOutForSrc = absStep == 0
            ? TranslucentMaxStripPixels
            : Math.Max(1, (int)(((TranslucentMaxStripPixels - 2L) << 16) / absStep));
        int stripCap = Math.Min(TranslucentMaxStripPixels, maxOutForSrc);
        if (stripCap < 8) return false;

        // Avoid separable vertical work on heavy horizontal downscales (> ~3x).
        int totalFc0 = (int)Math.Clamp((long)fxStart16, 0L, maxFx16);
        int totalFc1 = (int)Math.Clamp(totalFxEnd, 0L, maxFx16);
        int totalSrcSpan = Math.Abs((totalFc1 >> 16) - (totalFc0 >> 16)) + 2;
        if (totalSrcSpan > totalCount * 3) return false;

        Span<int> sxIdx = stackalloc int[TranslucentMaxStripPixels];
        Span<float> wxArr = stackalloc float[TranslucentMaxStripPixels];
        Span<float> vR = stackalloc float[TranslucentMaxStripPixels];
        Span<float> vG = stackalloc float[TranslucentMaxStripPixels];
        Span<float> vB = stackalloc float[TranslucentMaxStripPixels];
        Span<float> vA = stackalloc float[TranslucentMaxStripPixels];
        Span<int> tmpSr = stackalloc int[16];
        Span<int> tmpSg = stackalloc int[16];
        Span<int> tmpSb = stackalloc int[16];
        Span<int> tmpSa = stackalloc int[16];

        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(pxData);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref int sxRef = ref MemoryMarshal.GetReference(sxIdx);
        ref float wxRef = ref MemoryMarshal.GetReference(wxArr);
        ref float vRRef = ref MemoryMarshal.GetReference(vR);
        ref float vGRef = ref MemoryMarshal.GetReference(vG);
        ref float vBRef = ref MemoryMarshal.GetReference(vB);
        ref float vARef = ref MemoryMarshal.GetReference(vA);

        bool useAvx512 = Avx512F.IsSupported;
        bool useFma = Fma.IsSupported;
        float invDestH = 1f / dest.Height;
        int dstStride = bufW << 2;
        int srcStride = iw << 2;
        float rgbScale = opacity * (1f / 255f);

        for (int stripOff = 0; stripOff < totalCount; stripOff += stripCap)
        {
            int stripCount = Math.Min(stripCap, totalCount - stripOff);
            int stripX0 = x0 + stripOff;
            int stripFxStart = (int)((long)fxStart16 + ((long)stripOff * fxStep16));
            long stripFxEnd = (long)stripFxStart + ((long)(stripCount - 1) * fxStep16);
            int fc0 = (int)Math.Clamp((long)stripFxStart, 0L, maxFx16);
            int fc1 = (int)Math.Clamp(stripFxEnd, 0L, maxFx16);
            int srcMinX = Math.Min(fc0 >> 16, fc1 >> 16);
            int srcMaxX = Math.Max(fc0 >> 16, fc1 >> 16);
            int validEnd = Math.Min(iw - 1, srcMaxX + 1);
            int srcCopyPixels = validEnd - srcMinX + 1;
            bool padRight = srcMaxX == iw - 1;
            int vRowPixels = srcCopyPixels + (padRight ? 1 : 0);

            if (vRowPixels > TranslucentMaxStripPixels)
            {
                DrawTranslucentStripRowFallback(
                    buffer, dstStride, stripX0, stripX0 + stripCount, y0, y1,
                    pxData, iw, ih, dest, src, flipV, opacity, stripFxStart, fxStep16, maxFx16);
                continue;
            }

            long fx = stripFxStart;
            for (int i = 0; i < stripCount; i++, fx += fxStep16)
            {
                int fc = fx < 0 ? 0 : (fx > maxFx16 ? maxFx16 : (int)fx);
                Unsafe.Add(ref sxRef, i) = (fc >> 16) - srcMinX;
                Unsafe.Add(ref wxRef, i) = ((fc >> 8) & 0xFF) * (1f / 256f);
            }

            int srcMinByte = srcMinX << 2;
            for (int py = y0; py < y1; py++)
            {
                float v = (py + 0.5f - dest.Y) * invDestH;
                if (flipV) v = 1f - v;
                float fy = Math.Clamp((src.Y + (v * src.Height)) - 0.5f, 0f, ih - 1f);
                int sy0 = (int)fy;
                int sy1 = sy0 + 1 < ih ? sy0 + 1 : sy0;
                float wy = fy - sy0;
                int row0Off = (sy0 * srcStride) + srcMinByte;

                if (wy == 0f || sy0 == sy1)
                {
                    PremultiplySingleRowSoa(
                        ref Unsafe.Add(ref srcBase, row0Off),
                        ref vRRef, ref vGRef, ref vBRef, ref vARef,
                        srcCopyPixels, useAvx512);
                }
                else
                {
                    int row1Off = (sy1 * srcStride) + srcMinByte;
                    PremultiplyVerticalRowSoa(
                        ref Unsafe.Add(ref srcBase, row0Off),
                        ref Unsafe.Add(ref srcBase, row1Off),
                        ref vRRef, ref vGRef, ref vBRef, ref vARef,
                        srcCopyPixels, 1f - wy, wy, useAvx512, useFma);
                }

                if (padRight)
                {
                    int last = srcCopyPixels - 1;
                    Unsafe.Add(ref vRRef, srcCopyPixels) = Unsafe.Add(ref vRRef, last);
                    Unsafe.Add(ref vGRef, srcCopyPixels) = Unsafe.Add(ref vGRef, last);
                    Unsafe.Add(ref vBRef, srcCopyPixels) = Unsafe.Add(ref vBRef, last);
                    Unsafe.Add(ref vARef, srcCopyPixels) = Unsafe.Add(ref vARef, last);
                }

                int di = (py * dstStride) + (stripX0 << 2);
                BlendHorizontalSoaRow(
                    buffer, ref dstBase, di,
                    ref vRRef, ref vGRef, ref vBRef, ref vARef,
                    ref sxRef, ref wxRef, stripCount,
                    opacity, rgbScale, useAvx512, useFma,
                    tmpSr, tmpSg, tmpSb, tmpSa);
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PremultiplySingleRowSoa(
        ref byte srcRef,
        ref float vRRef,
        ref float vGRef,
        ref float vBRef,
        ref float vARef,
        int pixels,
        bool useAvx512)
    {
        int i = 0;
        if (useAvx512 && pixels >= 16)
        {
            Vector512<int> vFF = Vector512.Create(0xFF);
            int lim16 = pixels - 15;
            for (; i < lim16; i += 16)
            {
                Vector512<int> px = Vector512.LoadUnsafe(ref Unsafe.Add(ref srcRef, i << 2)).AsInt32();
                Vector512<float> a = Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(px, 24));
                Vector512<float> r = Avx512F.ConvertToVector512Single(Avx512F.And(px, vFF));
                Vector512<float> g = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(px, 8), vFF));
                Vector512<float> b = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(px, 16), vFF));
                a.StoreUnsafe(ref Unsafe.Add(ref vARef, i));
                Avx512F.Multiply(r, a).StoreUnsafe(ref Unsafe.Add(ref vRRef, i));
                Avx512F.Multiply(g, a).StoreUnsafe(ref Unsafe.Add(ref vGRef, i));
                Avx512F.Multiply(b, a).StoreUnsafe(ref Unsafe.Add(ref vBRef, i));
            }
        }

        if (pixels - i >= 8)
        {
            Vector256<int> vFF = Vector256.Create(0xFF);
            int lim8 = pixels - 7;
            for (; i < lim8; i += 8)
            {
                Vector256<int> px = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, i << 2)).AsInt32();
                Vector256<float> a = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(px, 24));
                Vector256<float> r = Avx.ConvertToVector256Single(Avx2.And(px, vFF));
                Vector256<float> g = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 8), vFF));
                Vector256<float> b = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 16), vFF));
                a.StoreUnsafe(ref Unsafe.Add(ref vARef, i));
                Avx.Multiply(r, a).StoreUnsafe(ref Unsafe.Add(ref vRRef, i));
                Avx.Multiply(g, a).StoreUnsafe(ref Unsafe.Add(ref vGRef, i));
                Avx.Multiply(b, a).StoreUnsafe(ref Unsafe.Add(ref vBRef, i));
            }
        }

        for (; i < pixels; i++)
        {
            int o = i << 2;
            float a = Unsafe.Add(ref srcRef, o + 3);
            Unsafe.Add(ref vARef, i) = a;
            Unsafe.Add(ref vRRef, i) = Unsafe.Add(ref srcRef, o) * a;
            Unsafe.Add(ref vGRef, i) = Unsafe.Add(ref srcRef, o + 1) * a;
            Unsafe.Add(ref vBRef, i) = Unsafe.Add(ref srcRef, o + 2) * a;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PremultiplyVerticalRowSoa(
        ref byte r0Ref,
        ref byte r1Ref,
        ref float vRRef,
        ref float vGRef,
        ref float vBRef,
        ref float vARef,
        int pixels,
        float wy0,
        float wy,
        bool useAvx512,
        bool useFma)
    {
        int i = 0;
        if (useAvx512 && pixels >= 16)
        {
            Vector512<int> vFF = Vector512.Create(0xFF);
            Vector512<float> vWy0 = Vector512.Create(wy0);
            Vector512<float> vWy = Vector512.Create(wy);
            int lim16 = pixels - 15;
            for (; i < lim16; i += 16)
            {
                int o = i << 2;
                Vector512<int> p0 = Vector512.LoadUnsafe(ref Unsafe.Add(ref r0Ref, o)).AsInt32();
                Vector512<int> p1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref r1Ref, o)).AsInt32();

                Vector512<float> a0w = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(p0, 24)), vWy0);
                Vector512<float> a1w = Avx512F.Multiply(Avx512F.ConvertToVector512Single(Avx512F.ShiftRightLogical(p1, 24)), vWy);
                Avx512F.Add(a0w, a1w).StoreUnsafe(ref Unsafe.Add(ref vARef, i));

                Vector512<float> r0 = Avx512F.ConvertToVector512Single(Avx512F.And(p0, vFF));
                Vector512<float> r1 = Avx512F.ConvertToVector512Single(Avx512F.And(p1, vFF));
                Avx512F.FusedMultiplyAdd(r1, a1w, Avx512F.Multiply(r0, a0w)).StoreUnsafe(ref Unsafe.Add(ref vRRef, i));

                Vector512<float> g0 = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(p0, 8), vFF));
                Vector512<float> g1 = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(p1, 8), vFF));
                Avx512F.FusedMultiplyAdd(g1, a1w, Avx512F.Multiply(g0, a0w)).StoreUnsafe(ref Unsafe.Add(ref vGRef, i));

                Vector512<float> b0 = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(p0, 16), vFF));
                Vector512<float> b1 = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(p1, 16), vFF));
                Avx512F.FusedMultiplyAdd(b1, a1w, Avx512F.Multiply(b0, a0w)).StoreUnsafe(ref Unsafe.Add(ref vBRef, i));
            }
        }

        if (pixels - i >= 8)
        {
            Vector256<int> vFF = Vector256.Create(0xFF);
            Vector256<float> vWy0 = Vector256.Create(wy0);
            Vector256<float> vWy = Vector256.Create(wy);
            int lim8 = pixels - 7;
            for (; i < lim8; i += 8)
            {
                int o = i << 2;
                Vector256<int> p0 = Vector256.LoadUnsafe(ref Unsafe.Add(ref r0Ref, o)).AsInt32();
                Vector256<int> p1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref r1Ref, o)).AsInt32();

                Vector256<float> a0w = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(p0, 24)), vWy0);
                Vector256<float> a1w = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(p1, 24)), vWy);
                Avx.Add(a0w, a1w).StoreUnsafe(ref Unsafe.Add(ref vARef, i));

                Vector256<float> r0 = Avx.ConvertToVector256Single(Avx2.And(p0, vFF));
                Vector256<float> r1 = Avx.ConvertToVector256Single(Avx2.And(p1, vFF));
                Vector256<float> g0 = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(p0, 8), vFF));
                Vector256<float> g1 = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(p1, 8), vFF));
                Vector256<float> b0 = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(p0, 16), vFF));
                Vector256<float> b1 = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(p1, 16), vFF));

                if (useFma)
                {
                    Fma.MultiplyAdd(r1, a1w, Avx.Multiply(r0, a0w)).StoreUnsafe(ref Unsafe.Add(ref vRRef, i));
                    Fma.MultiplyAdd(g1, a1w, Avx.Multiply(g0, a0w)).StoreUnsafe(ref Unsafe.Add(ref vGRef, i));
                    Fma.MultiplyAdd(b1, a1w, Avx.Multiply(b0, a0w)).StoreUnsafe(ref Unsafe.Add(ref vBRef, i));
                }
                else
                {
                    Avx.Add(Avx.Multiply(r0, a0w), Avx.Multiply(r1, a1w)).StoreUnsafe(ref Unsafe.Add(ref vRRef, i));
                    Avx.Add(Avx.Multiply(g0, a0w), Avx.Multiply(g1, a1w)).StoreUnsafe(ref Unsafe.Add(ref vGRef, i));
                    Avx.Add(Avx.Multiply(b0, a0w), Avx.Multiply(b1, a1w)).StoreUnsafe(ref Unsafe.Add(ref vBRef, i));
                }
            }
        }

        for (; i < pixels; i++)
        {
            int o = i << 2;
            float a0w = Unsafe.Add(ref r0Ref, o + 3) * wy0;
            float a1w = Unsafe.Add(ref r1Ref, o + 3) * wy;
            Unsafe.Add(ref vARef, i) = a0w + a1w;
            Unsafe.Add(ref vRRef, i) = (Unsafe.Add(ref r0Ref, o) * a0w) + (Unsafe.Add(ref r1Ref, o) * a1w);
            Unsafe.Add(ref vGRef, i) = (Unsafe.Add(ref r0Ref, o + 1) * a0w) + (Unsafe.Add(ref r1Ref, o + 1) * a1w);
            Unsafe.Add(ref vBRef, i) = (Unsafe.Add(ref r0Ref, o + 2) * a0w) + (Unsafe.Add(ref r1Ref, o + 2) * a1w);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlendHorizontalSoaRow(
        byte[] buffer,
        ref byte dstBase,
        int di,
        ref float vRRef,
        ref float vGRef,
        ref float vBRef,
        ref float vARef,
        ref int sxRef,
        ref float wxRef,
        int count,
        float opacity,
        float rgbScale,
        bool useAvx512,
        bool useFma,
        Span<int> tmpSr,
        Span<int> tmpSg,
        Span<int> tmpSb,
        Span<int> tmpSa)
    {
        int i = 0;

        if (useAvx512 && count >= 16)
        {
            Vector512<int> idxEven = Vector512.Create(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
            Vector512<int> idxOdd = Vector512.Create(1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31);
            Vector512<int> vFF = Vector512.Create(0xFF);
            Vector512<int> vAlphaMask = Vector512.Create(unchecked((int)0xFF000000));
            Vector512<int> vZeroI = Vector512<int>.Zero;
            Vector512<float> vZeroF = Vector512<float>.Zero;
            Vector512<float> vHalfF = Vector512.Create(0.5f);
            Vector512<float> vOneF = Vector512.Create(1f);
            Vector512<float> v255 = Vector512.Create(255f);
            Vector512<float> vInv255 = Vector512.Create(1f / 255f);
            Vector512<float> vEps = Vector512.Create(1e-4f);
            Vector512<float> vOpacity = Vector512.Create(opacity);
            Vector512<float> vRgbScale = Vector512.Create(rgbScale);

            int lim16 = count - 15;
            for (; i < lim16; i += 16, di += 64)
            {
                int s0 = Unsafe.Add(ref sxRef, i), s1 = Unsafe.Add(ref sxRef, i + 1), s2 = Unsafe.Add(ref sxRef, i + 2), s3 = Unsafe.Add(ref sxRef, i + 3);
                int s4 = Unsafe.Add(ref sxRef, i + 4), s5 = Unsafe.Add(ref sxRef, i + 5), s6 = Unsafe.Add(ref sxRef, i + 6), s7 = Unsafe.Add(ref sxRef, i + 7);
                int s8 = Unsafe.Add(ref sxRef, i + 8), s9 = Unsafe.Add(ref sxRef, i + 9), s10 = Unsafe.Add(ref sxRef, i + 10), s11 = Unsafe.Add(ref sxRef, i + 11);
                int s12 = Unsafe.Add(ref sxRef, i + 12), s13 = Unsafe.Add(ref sxRef, i + 13), s14 = Unsafe.Add(ref sxRef, i + 14), s15 = Unsafe.Add(ref sxRef, i + 15);

                Vector512<float> vWx = Vector512.LoadUnsafe(ref Unsafe.Add(ref wxRef, i));
                Vector512<float> aSum = LerpPair16(ref vARef, s0, s1, s2, s3, s4, s5, s6, s7, s8, s9, s10, s11, s12, s13, s14, s15, idxEven, idxOdd, vWx);
                Vector512<float> outAF = Avx512F.Min(Avx512F.Multiply(aSum, vOpacity), v255);
                if (Vector512.LessThanOrEqualAll(outAF, vHalfF))
                    continue;

                Vector512<float> rSum = LerpPair16(ref vRRef, s0, s1, s2, s3, s4, s5, s6, s7, s8, s9, s10, s11, s12, s13, s14, s15, idxEven, idxOdd, vWx);
                Vector512<float> gSum = LerpPair16(ref vGRef, s0, s1, s2, s3, s4, s5, s6, s7, s8, s9, s10, s11, s12, s13, s14, s15, idxEven, idxOdd, vWx);
                Vector512<float> bSum = LerpPair16(ref vBRef, s0, s1, s2, s3, s4, s5, s6, s7, s8, s9, s10, s11, s12, s13, s14, s15, idxEven, idxOdd, vWx);

                ref byte dstPtr = ref Unsafe.Add(ref dstBase, di);
                Vector512<int> dst = Vector512.LoadUnsafe(ref dstPtr).AsInt32();
                Vector512<int> dstA = Avx512F.And(dst, vAlphaMask);
                Vector512<float> activeMask = Avx512F.CompareGreaterThan(outAF, vHalfF);

                if (Vector512.EqualsAll(dstA, vAlphaMask))
                {
                    Vector512<float> invSa = Avx512F.Subtract(vOneF, Avx512F.Multiply(outAF, vInv255));
                    Vector512<float> dr = Avx512F.ConvertToVector512Single(Avx512F.And(dst, vFF));
                    Vector512<float> dg = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(dst, 8), vFF));
                    Vector512<float> db = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(dst, 16), vFF));

                    Vector512<int> orI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.FusedMultiplyAdd(rSum, vRgbScale, Avx512F.Multiply(dr, invSa)), vZeroF), v255));
                    Vector512<int> ogI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.FusedMultiplyAdd(gSum, vRgbScale, Avx512F.Multiply(dg, invSa)), vZeroF), v255));
                    Vector512<int> obI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.FusedMultiplyAdd(bSum, vRgbScale, Avx512F.Multiply(db, invSa)), vZeroF), v255));

                    Vector512<int> packed = Avx512F.Or(
                        Avx512F.Or(orI, Avx512F.ShiftLeftLogical(ogI, 8)),
                        Avx512F.Or(Avx512F.ShiftLeftLogical(obI, 16), vAlphaMask));
                    Vector512.ConditionalSelect(activeMask.AsInt32(), packed, dst).AsByte().StoreUnsafe(ref dstPtr);
                }
                else if (Vector512.EqualsAll(dstA, vZeroI))
                {
                    Vector512<float> invA = Avx512F.Divide(vOneF, Avx512F.Max(aSum, vEps));
                    Vector512<int> srI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(rSum, invA), vZeroF), v255));
                    Vector512<int> sgI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(gSum, invA), vZeroF), v255));
                    Vector512<int> sbI = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(bSum, invA), vZeroF), v255));
                    Vector512<int> saI = Avx512F.ConvertToVector512Int32(outAF);

                    Vector512<int> packed = Avx512F.Or(
                        Avx512F.Or(srI, Avx512F.ShiftLeftLogical(sgI, 8)),
                        Avx512F.Or(Avx512F.ShiftLeftLogical(sbI, 16), Avx512F.ShiftLeftLogical(saI, 24)));
                    Vector512.ConditionalSelect(activeMask.AsInt32(), packed, dst).AsByte().StoreUnsafe(ref dstPtr);
                }
                else
                {
                    Vector512<float> invA = Avx512F.Divide(vOneF, Avx512F.Max(aSum, vEps));
                    Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(rSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSr));
                    Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(gSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSg));
                    Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Avx512F.Multiply(bSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSb));
                    Avx512F.ConvertToVector512Int32(outAF).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSa));
                    for (int k = 0; k < 16; k++)
                    {
                        int ak = tmpSa[k];
                        if (ak > 0)
                            BlendPixel(buffer, di + (k << 2), new Color((byte)tmpSr[k], (byte)tmpSg[k], (byte)tmpSb[k], (byte)ak));
                    }
                }
            }
        }

        if (count - i >= 8)
        {
            Vector256<int> vFF = Vector256.Create(0xFF);
            Vector256<int> vAlphaMask = Vector256.Create(unchecked((int)0xFF000000));
            Vector256<int> vZeroI = Vector256<int>.Zero;
            Vector256<float> vZeroF = Vector256<float>.Zero;
            Vector256<float> vHalfF = Vector256.Create(0.5f);
            Vector256<float> vOneF = Vector256.Create(1f);
            Vector256<float> v255 = Vector256.Create(255f);
            Vector256<float> vInv255 = Vector256.Create(1f / 255f);
            Vector256<float> vEps = Vector256.Create(1e-4f);
            Vector256<float> vOpacity = Vector256.Create(opacity);
            Vector256<float> vRgbScale = Vector256.Create(rgbScale);

            int lim8 = count - 7;
            for (; i < lim8; i += 8, di += 32)
            {
                int s0 = Unsafe.Add(ref sxRef, i), s1 = Unsafe.Add(ref sxRef, i + 1), s2 = Unsafe.Add(ref sxRef, i + 2), s3 = Unsafe.Add(ref sxRef, i + 3);
                int s4 = Unsafe.Add(ref sxRef, i + 4), s5 = Unsafe.Add(ref sxRef, i + 5), s6 = Unsafe.Add(ref sxRef, i + 6), s7 = Unsafe.Add(ref sxRef, i + 7);

                Vector256<float> vWx = Vector256.LoadUnsafe(ref Unsafe.Add(ref wxRef, i));
                Vector256<float> aSum = LerpPair8(ref vARef, s0, s1, s2, s3, s4, s5, s6, s7, vWx, useFma);
                Vector256<float> outAF = Avx.Min(Avx.Multiply(aSum, vOpacity), v255);
                if (Avx.MoveMask(Avx.CompareLessThanOrEqual(outAF, vHalfF)) == 0xFF)
                    continue;

                Vector256<float> rSum = LerpPair8(ref vRRef, s0, s1, s2, s3, s4, s5, s6, s7, vWx, useFma);
                Vector256<float> gSum = LerpPair8(ref vGRef, s0, s1, s2, s3, s4, s5, s6, s7, vWx, useFma);
                Vector256<float> bSum = LerpPair8(ref vBRef, s0, s1, s2, s3, s4, s5, s6, s7, vWx, useFma);

                ref byte dstPtr = ref Unsafe.Add(ref dstBase, di);
                Vector256<int> dst = Vector256.LoadUnsafe(ref dstPtr).AsInt32();
                Vector256<int> dstA = Avx2.And(dst, vAlphaMask);
                Vector256<float> activeMask = Avx.CompareGreaterThan(outAF, vHalfF);

                if (Avx2.MoveMask(Avx2.CompareEqual(dstA, vAlphaMask).AsByte()) == -1)
                {
                    Vector256<float> invSa = Avx.Subtract(vOneF, Avx.Multiply(outAF, vInv255));
                    Vector256<float> dr = Avx.ConvertToVector256Single(Avx2.And(dst, vFF));
                    Vector256<float> dg = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dst, 8), vFF));
                    Vector256<float> db = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dst, 16), vFF));

                    Vector256<float> outR = useFma
                        ? Fma.MultiplyAdd(rSum, vRgbScale, Avx.Multiply(dr, invSa))
                        : Avx.Add(Avx.Multiply(rSum, vRgbScale), Avx.Multiply(dr, invSa));
                    Vector256<float> outG = useFma
                        ? Fma.MultiplyAdd(gSum, vRgbScale, Avx.Multiply(dg, invSa))
                        : Avx.Add(Avx.Multiply(gSum, vRgbScale), Avx.Multiply(dg, invSa));
                    Vector256<float> outB = useFma
                        ? Fma.MultiplyAdd(bSum, vRgbScale, Avx.Multiply(db, invSa))
                        : Avx.Add(Avx.Multiply(bSum, vRgbScale), Avx.Multiply(db, invSa));

                    Vector256<int> orI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outR, vZeroF), v255));
                    Vector256<int> ogI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outG, vZeroF), v255));
                    Vector256<int> obI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(outB, vZeroF), v255));

                    Vector256<int> packed = Avx2.Or(
                        Avx2.Or(orI, Avx2.ShiftLeftLogical(ogI, 8)),
                        Avx2.Or(Avx2.ShiftLeftLogical(obI, 16), vAlphaMask));
                    Avx.BlendVariable(dst.AsSingle(), packed.AsSingle(), activeMask).AsByte().StoreUnsafe(ref dstPtr);
                }
                else if (Avx2.MoveMask(Avx2.CompareEqual(dstA, vZeroI).AsByte()) == -1)
                {
                    Vector256<float> invA = Avx.Divide(vOneF, Avx.Max(aSum, vEps));
                    Vector256<int> srI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(rSum, invA), vZeroF), v255));
                    Vector256<int> sgI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(gSum, invA), vZeroF), v255));
                    Vector256<int> sbI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(bSum, invA), vZeroF), v255));
                    Vector256<int> saI = Avx.ConvertToVector256Int32(outAF);

                    Vector256<int> packed = Avx2.Or(
                        Avx2.Or(srI, Avx2.ShiftLeftLogical(sgI, 8)),
                        Avx2.Or(Avx2.ShiftLeftLogical(sbI, 16), Avx2.ShiftLeftLogical(saI, 24)));
                    Avx.BlendVariable(dst.AsSingle(), packed.AsSingle(), activeMask).AsByte().StoreUnsafe(ref dstPtr);
                }
                else
                {
                    Vector256<float> invA = Avx.Divide(vOneF, Avx.Max(aSum, vEps));
                    Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(rSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSr));
                    Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(gSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSg));
                    Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Multiply(bSum, invA), vZeroF), v255)).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSb));
                    Avx.ConvertToVector256Int32(outAF).StoreUnsafe(ref MemoryMarshal.GetReference(tmpSa));
                    for (int k = 0; k < 8; k++)
                    {
                        int ak = tmpSa[k];
                        if (ak > 0)
                            BlendPixel(buffer, di + (k << 2), new Color((byte)tmpSr[k], (byte)tmpSg[k], (byte)tmpSb[k], (byte)ak));
                    }
                }
            }
        }

        for (; i < count; i++, di += 4)
        {
            int s = Unsafe.Add(ref sxRef, i);
            float wx = Unsafe.Add(ref wxRef, i);
            float a0 = Unsafe.Add(ref vARef, s);
            float aSum = a0 + (wx * (Unsafe.Add(ref vARef, s + 1) - a0));
            byte outA = (byte)Math.Clamp(MathF.Round(aSum * opacity), 0f, 255f);
            if (outA == 0 || aSum <= 1e-4f) continue;

            float invA = 1f / aSum;
            float r0 = Unsafe.Add(ref vRRef, s);
            float g0 = Unsafe.Add(ref vGRef, s);
            float b0 = Unsafe.Add(ref vBRef, s);
            byte r = (byte)Math.Clamp(MathF.Round((r0 + (wx * (Unsafe.Add(ref vRRef, s + 1) - r0))) * invA), 0f, 255f);
            byte g = (byte)Math.Clamp(MathF.Round((g0 + (wx * (Unsafe.Add(ref vGRef, s + 1) - g0))) * invA), 0f, 255f);
            byte b = (byte)Math.Clamp(MathF.Round((b0 + (wx * (Unsafe.Add(ref vBRef, s + 1) - b0))) * invA), 0f, 255f);
            BlendPixel(buffer, di, new Color(r, g, b, outA));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadPair(ref float chanRef, int s)
        => Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<float, byte>(ref Unsafe.Add(ref chanRef, s)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> LerpPair16(
        ref float chanRef,
        int s0, int s1, int s2, int s3, int s4, int s5, int s6, int s7,
        int s8, int s9, int s10, int s11, int s12, int s13, int s14, int s15,
        Vector512<int> idxEven,
        Vector512<int> idxOdd,
        Vector512<float> vWx)
    {
        Vector512<float> lo = Vector512.Create(
            ReadPair(ref chanRef, s0), ReadPair(ref chanRef, s1), ReadPair(ref chanRef, s2), ReadPair(ref chanRef, s3),
            ReadPair(ref chanRef, s4), ReadPair(ref chanRef, s5), ReadPair(ref chanRef, s6), ReadPair(ref chanRef, s7)).AsSingle();
        Vector512<float> hi = Vector512.Create(
            ReadPair(ref chanRef, s8), ReadPair(ref chanRef, s9), ReadPair(ref chanRef, s10), ReadPair(ref chanRef, s11),
            ReadPair(ref chanRef, s12), ReadPair(ref chanRef, s13), ReadPair(ref chanRef, s14), ReadPair(ref chanRef, s15)).AsSingle();
        Vector512<float> p0 = Avx512F.PermuteVar16x32x2(lo, idxEven, hi);
        Vector512<float> p1 = Avx512F.PermuteVar16x32x2(lo, idxOdd, hi);
        return Avx512F.FusedMultiplyAdd(Avx512F.Subtract(p1, p0), vWx, p0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> LerpPair8(
        ref float chanRef,
        int s0, int s1, int s2, int s3, int s4, int s5, int s6, int s7,
        Vector256<float> vWx,
        bool useFma)
    {
        Vector256<float> lo = Vector256.Create(
            ReadPair(ref chanRef, s0), ReadPair(ref chanRef, s1), ReadPair(ref chanRef, s2), ReadPair(ref chanRef, s3)).AsSingle();
        Vector256<float> hi = Vector256.Create(
            ReadPair(ref chanRef, s4), ReadPair(ref chanRef, s5), ReadPair(ref chanRef, s6), ReadPair(ref chanRef, s7)).AsSingle();
        Vector256<float> p0 = Avx2.Permute4x64(Avx.Shuffle(lo, hi, 0b10_00_10_00).AsUInt64(), 0b11_01_10_00).AsSingle();
        Vector256<float> p1 = Avx2.Permute4x64(Avx.Shuffle(lo, hi, 0b11_01_11_01).AsUInt64(), 0b11_01_10_00).AsSingle();
        Vector256<float> diff = Avx.Subtract(p1, p0);
        return useFma ? Fma.MultiplyAdd(diff, vWx, p0) : Avx.Add(p0, Avx.Multiply(diff, vWx));
    }
}

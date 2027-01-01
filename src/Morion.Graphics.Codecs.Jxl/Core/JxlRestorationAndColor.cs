using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

using Morion.Graphics;
namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// ISO/IEC 18181-1 §J Loop Filters (Gaborish, exact EPF0/EPF1/EPF2 via <see cref="JxlEpfFilter"/>),
/// §J.2 Upsampling, §I Color Transforms (Opsin/XYB ⇄ Linear RGB ⇄ sRGB/Transfer with fused SIMD path),
/// Alpha association, and §K Frame Blending.
/// </summary>
internal static partial class JxlRestorationAndColor
{
    private const int ParallelThresholdPixels = 65_536;

    /// <summary>libjxl symmetric mirror index for out-of-bounds loop-filter lookups.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mirror(int idx, int size)
    {
        if (size <= 1) return 0;
        while (idx < 0 || idx >= size)
        {
            if (idx < 0) idx = -1 - idx;
            else idx = (2 * size) - 1 - idx;
        }
        return idx;
    }

    /// <summary>
    /// Applies the 3×3 inverse Gaborish filter to 3 XYB planes in-place with symmetric mirror boundary.
    /// Uses branchless AVX2+FMA interior pass matching <c>stage_gaborish.cc</c> and <see cref="ArrayPool{T}"/>.
    /// </summary>
    public static void ApplyGaborish(float[][] xyb, int w, int h, JxlRestorationFilter rf)
    {
        if (!rf.Gab || xyb is null || xyb.Length < 3 || w <= 0 || h <= 0) return;
        long totalL = (long)w * h;
        if (totalL > int.MaxValue) return;
        int total = (int)totalL;
        Span<float> w1s = [rf.GabXWeight1, rf.GabYWeight1, rf.GabBWeight1];
        Span<float> w2s = [rf.GabXWeight2, rf.GabYWeight2, rf.GabBWeight2];
        float[] tmp = ArrayPool<float>.Shared.Rent(total);
        bool useAvx = Avx.IsSupported && Fma.IsSupported && w >= 10;

        try
        {
            for (int c = 0; c < 3; c++)
            {
                float w1 = w1s[c];
                float w2 = w2s[c];
                float mul = 1f / (1f + (4f * (w1 + w2)));
                w1 *= mul;
                w2 *= mul;
                float wc = mul;

                float[] src = xyb[c];
                if (MorionExecutionOptions.EnableIntraImageMultiThreading && total >= ParallelThresholdPixels && h >= 16 && Environment.ProcessorCount > 1)
                    ApplyGaborishPlaneParallel(src, tmp, w, h, wc, w1, w2, useAvx);
                else
                    ApplyGaborishRowRange(src, tmp, w, h, 0, h, wc, w1, w2, useAvx);

                Array.Copy(tmp, 0, src, 0, total);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmp);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyGaborishPlaneParallel(
        float[] src, float[] tmp, int w, int h, float wc, float w1, float w2, bool useAvx)
    {
        int strips = Math.Min(Environment.ProcessorCount, h / 16);
        int rowsPerStrip = JxlMath.DivCeil(h, strips);
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(h, y0 + rowsPerStrip);
            if (y0 < y1)
                ApplyGaborishRowRange(src, tmp, w, h, y0, y1, wc, w1, w2, useAvx);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ApplyGaborishRowRange(
        float[] src, float[] tmp, int w, int h, int yStart, int yEnd, float wc, float w1, float w2, bool useAvx)
    {
        long totalL = (long)w * h;
        if (src.Length < totalL || tmp.Length < totalL) return;

        ref float srcRef = ref MemoryMarshal.GetArrayDataReference(src);
        ref float tmpRef = ref MemoryMarshal.GetArrayDataReference(tmp);

        for (int y = yStart; y < yEnd; y++)
        {
            int row = y * w;
            int rowM = Mirror(y - 1, h) * w;
            int rowP = Mirror(y + 1, h) * w;

            if (y == 0 || y == h - 1)
            {
                for (int bx = 0; bx < w; bx++)
                {
                    int xm = Mirror(bx - 1, w);
                    int xp = Mirror(bx + 1, w);
                    float sum0 = src[row + bx];
                    float sum1 = (src[row + xm] + src[row + xp]) + (src[rowM + bx] + src[rowP + bx]);
                    float sum2 = (src[rowM + xm] + src[rowM + xp]) + (src[rowP + xm] + src[rowP + xp]);
                    tmp[row + bx] = MathF.FusedMultiplyAdd(sum2, w2, MathF.FusedMultiplyAdd(sum1, w1, sum0 * wc));
                }
                continue;
            }

            // Left border pixel (x = 0)
            {
                int xm = Mirror(-1, w);
                int xp = Mirror(1, w);
                float sum0 = src[row];
                float sum1 = (src[row + xm] + src[row + xp]) + (src[rowM] + src[rowP]);
                float sum2 = (src[rowM + xm] + src[rowM + xp]) + (src[rowP + xm] + src[rowP + xp]);
                tmp[row] = MathF.FusedMultiplyAdd(sum2, w2, MathF.FusedMultiplyAdd(sum1, w1, sum0 * wc));
            }

            int x = 1;
            if (Avx512F.IsSupported && w >= 18)
            {
                Vector512<float> vw0_512 = Vector512.Create(wc);
                Vector512<float> vw1_512 = Vector512.Create(w1);
                Vector512<float> vw2_512 = Vector512.Create(w2);
                int vecEnd = w - 17;
                for (; x <= vecEnd; x += 16)
                {
                    nuint offM = (nuint)(rowM + x);
                    nuint offC = (nuint)(row + x);
                    nuint offP = (nuint)(rowP + x);
                    Vector512<float> sum1 = (Vector512.LoadUnsafe(ref srcRef, offC - 1) + Vector512.LoadUnsafe(ref srcRef, offC + 1))
                        + (Vector512.LoadUnsafe(ref srcRef, offM) + Vector512.LoadUnsafe(ref srcRef, offP));
                    Vector512<float> sum2 = (Vector512.LoadUnsafe(ref srcRef, offM - 1) + Vector512.LoadUnsafe(ref srcRef, offM + 1))
                        + (Vector512.LoadUnsafe(ref srcRef, offP - 1) + Vector512.LoadUnsafe(ref srcRef, offP + 1));
                    Vector512<float> px = Avx512F.FusedMultiplyAdd(sum2, vw2_512,
                        Avx512F.FusedMultiplyAdd(sum1, vw1_512, Vector512.LoadUnsafe(ref srcRef, offC) * vw0_512));
                    px.StoreUnsafe(ref tmpRef, offC);
                }
            }
            if (useAvx && x <= w - 9)
            {
                Vector256<float> vw0 = Vector256.Create(wc);
                Vector256<float> vw1 = Vector256.Create(w1);
                Vector256<float> vw2 = Vector256.Create(w2);
                int vecEnd = w - 9;
                for (; x <= vecEnd; x += 8)
                {
                    nuint offM = (nuint)(rowM + x);
                    nuint offC = (nuint)(row + x);
                    nuint offP = (nuint)(rowP + x);
                    Vector256<float> t = Vector256.LoadUnsafe(ref srcRef, offM);
                    Vector256<float> tl = Vector256.LoadUnsafe(ref srcRef, offM - 1);
                    Vector256<float> tr = Vector256.LoadUnsafe(ref srcRef, offM + 1);
                    Vector256<float> m = Vector256.LoadUnsafe(ref srcRef, offC);
                    Vector256<float> l = Vector256.LoadUnsafe(ref srcRef, offC - 1);
                    Vector256<float> r = Vector256.LoadUnsafe(ref srcRef, offC + 1);
                    Vector256<float> b = Vector256.LoadUnsafe(ref srcRef, offP);
                    Vector256<float> bl = Vector256.LoadUnsafe(ref srcRef, offP - 1);
                    Vector256<float> br = Vector256.LoadUnsafe(ref srcRef, offP + 1);
                    Vector256<float> sum1 = (l + r) + (t + b);
                    Vector256<float> sum2 = (tl + tr) + (bl + br);
                    Vector256<float> px = Fma.MultiplyAdd(sum2, vw2, Fma.MultiplyAdd(sum1, vw1, m * vw0));
                    px.StoreUnsafe(ref tmpRef, offC);
                }
            }
            else if (AdvSimd.Arm64.IsSupported && w >= 6)
            {
                Vector128<float> nw0 = Vector128.Create(wc);
                Vector128<float> nw1 = Vector128.Create(w1);
                Vector128<float> nw2 = Vector128.Create(w2);
                int vecEnd = w - 5;
                for (; x <= vecEnd; x += 4)
                {
                    nuint offM = (nuint)(rowM + x);
                    nuint offC = (nuint)(row + x);
                    nuint offP = (nuint)(rowP + x);
                    Vector128<float> sum1 = AdvSimd.Add(
                        AdvSimd.Add(Vector128.LoadUnsafe(ref srcRef, offC - 1), Vector128.LoadUnsafe(ref srcRef, offC + 1)),
                        AdvSimd.Add(Vector128.LoadUnsafe(ref srcRef, offM), Vector128.LoadUnsafe(ref srcRef, offP)));
                    Vector128<float> sum2 = AdvSimd.Add(
                        AdvSimd.Add(Vector128.LoadUnsafe(ref srcRef, offM - 1), Vector128.LoadUnsafe(ref srcRef, offM + 1)),
                        AdvSimd.Add(Vector128.LoadUnsafe(ref srcRef, offP - 1), Vector128.LoadUnsafe(ref srcRef, offP + 1)));
                    Vector128<float> px = AdvSimd.FusedMultiplyAdd(
                        AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(Vector128.LoadUnsafe(ref srcRef, offC), nw0), sum1, nw1),
                        sum2, nw2);
                    px.StoreUnsafe(ref tmpRef, offC);
                }
            }
            else if (!Avx512F.IsSupported && !useAvx && !AdvSimd.Arm64.IsSupported && Vector128.IsHardwareAccelerated && w >= 6)
            {
                x = ColorRestApplyGaborishRowVector128(src, tmp, rowM, row, rowP, w, wc, w1, w2, x);
            }

            for (; x < w - 1; x++)
            {
                float sum0 = src[row + x];
                float sum1 = (src[row + x - 1] + src[row + x + 1]) + (src[rowM + x] + src[rowP + x]);
                float sum2 = (src[rowM + x - 1] + src[rowM + x + 1]) + (src[rowP + x - 1] + src[rowP + x + 1]);
                tmp[row + x] = MathF.FusedMultiplyAdd(sum2, w2, MathF.FusedMultiplyAdd(sum1, w1, sum0 * wc));
            }

            // Right border pixel (x = w - 1)
            if (w > 1)
            {
                int rx = w - 1;
                int xm = Mirror(rx - 1, w);
                int xp = Mirror(rx + 1, w);
                float sum0 = src[row + rx];
                float sum1 = (src[row + xm] + src[row + xp]) + (src[rowM + rx] + src[rowP + rx]);
                float sum2 = (src[rowM + xm] + src[rowM + xp]) + (src[rowP + xm] + src[rowP + xp]);
                tmp[row + rx] = MathF.FusedMultiplyAdd(sum2, w2, MathF.FusedMultiplyAdd(sum1, w1, sum0 * wc));
            }
        }
    }

    /// <summary>Delegates exact ISO/IEC 18181-1 §J.1 Edge-Preserving Filter to <see cref="JxlEpfFilter"/>.</summary>
    public static void ApplyEpf(
        float[][] xyb, int w, int h, JxlRestorationFilter rf, float[] sigmaMap, int xBlocks) =>
        JxlEpfFilter.ApplyEpf(xyb, w, h, rf, sigmaMap, xBlocks);

    /// <summary>Bilinear upsampling helper for 2×, 4×, 8× resampled frames.</summary>
    public static float[] Upsample(float[] src, int sw, int sh, int factor)
    {
        if (factor <= 1) return src;
        int dw = sw * factor;
        int dh = sh * factor;
        float[] dst = new float[dw * dh];
        for (int y = 0; y < dh; y++)
        {
            float fy = ((y + 0.5f) / factor) - 0.5f;
            int y0 = JxlMath.Clamp((int)MathF.Floor(fy), 0, sh - 1);
            int y1 = Math.Min(sh - 1, y0 + 1);
            float ty = Math.Clamp(fy - y0, 0f, 1f);
            for (int x = 0; x < dw; x++)
            {
                float fx = ((x + 0.5f) / factor) - 0.5f;
                int x0 = JxlMath.Clamp((int)MathF.Floor(fx), 0, sw - 1);
                int x1 = Math.Min(sw - 1, x0 + 1);
                float tx = Math.Clamp(fx - x0, 0f, 1f);

                float v00 = src[(y0 * sw) + x0];
                float v10 = src[(y0 * sw) + x1];
                float v01 = src[(y1 * sw) + x0];
                float v11 = src[(y1 * sw) + x1];
                float top = v00 + ((v10 - v00) * tx);
                float bot = v01 + ((v11 - v01) * tx);
                dst[(y * dw) + x] = top + ((bot - top) * ty);
            }
        }
        return dst;
    }

    // Exact frozen ISO/IEC 18181-1 opsin absorbance matrix & bias (libjxl opsin_params.h).
    private const float M00 = 0.30f;
    private const float M02 = 0.078f;
    private const float M01 = 1.0f - M02 - M00;
    private const float M10 = 0.23f;
    private const float M12 = 0.078f;
    private const float M11 = 1.0f - M12 - M10;
    private const float M20 = 0.24342268924547819f;
    private const float M21 = 0.20476744424496821f;
    private const float M22 = 1.0f - M20 - M21;
    private const float OpsinBiasVal = 0.0037930732552754493f;
    private static readonly float NegCbrtBias = -MathF.Cbrt(OpsinBiasVal);

    /// <summary>Converts RGBA8 sRGB span to edge-padded XYB float planes using 256-entry LUT.</summary>
    public static void Rgba8ToXyb(
        ReadOnlySpan<byte> rgba, int width, int height, int padW, int padH,
        out float[][] xyb, out byte[]? alpha, bool hasAlpha)
    {
        float[] px = new float[padW * padH];
        float[] py = new float[padW * padH];
        float[] pb = new float[padW * padH];
        alpha = hasAlpha ? new byte[width * height] : null;
        float[] lut = JxlFastMath.SrgbToLinearLut;
        float negCbrtBias = NegCbrtBias;

        for (int y = 0; y < padH; y++)
            Rgba8ToXybRow(rgba, width, height, padW, y, px, py, pb, alpha, lut, negCbrtBias);

        xyb = [px, py, pb];
    }

    /// <summary>Zero-copy RGBA8 sRGB span → edge-padded XYB conversion writing into caller-supplied pooled planes.</summary>
    public static void Rgba8ToXybSpanInto(
        ReadOnlySpan<byte> rgba, int width, int height, int padW, int padH,
        float[] px, float[] py, float[] pb, byte[]? alpha)
    {
        float[] lut = JxlFastMath.SrgbToLinearLut;
        float negCbrtBias = NegCbrtBias;
        for (int y = 0; y < padH; y++)
            Rgba8ToXybRow(rgba, width, height, padW, y, px, py, pb, alpha, lut, negCbrtBias);
    }

    /// <summary>Parallelized RGBA8 sRGB → edge-padded XYB conversion writing into caller-supplied pooled planes.</summary>
    public static void Rgba8ToXybInto(
        ReadOnlyMemory<byte> rgba, int width, int height, int padW, int padH,
        float[] px, float[] py, float[] pb, byte[]? alpha)
    {
        int total = padW * padH;
        float[] lut = JxlFastMath.SrgbToLinearLut;
        float negCbrtBias = NegCbrtBias;

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && total >= ParallelThresholdPixels && padH >= 16 && Environment.ProcessorCount > 1)
            Rgba8ToXybIntoParallel(rgba, width, height, padW, padH, px, py, pb, alpha, lut, negCbrtBias);
        else
            Rgba8ToXybSpanInto(rgba.Span, width, height, padW, padH, px, py, pb, alpha);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Rgba8ToXybIntoParallel(
        ReadOnlyMemory<byte> rgba, int width, int height, int padW, int padH,
        float[] px, float[] py, float[] pb, byte[]? alpha, float[] lut, float negCbrtBias)
    {
        int strips = Math.Min(Environment.ProcessorCount, padH / 16);
        int rowsPerStrip = JxlMath.DivCeil(padH, strips);
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip, y1 = Math.Min(padH, y0 + rowsPerStrip);
            ReadOnlySpan<byte> span = rgba.Span;
            for (int y = y0; y < y1; y++)
                Rgba8ToXybRow(span, width, height, padW, y, px, py, pb, alpha, lut, negCbrtBias);
        });
    }

    /// <summary>Parallelized RGBA8 sRGB → edge-padded XYB float planes conversion for encoder.</summary>
    public static void Rgba8ToXyb(
        ReadOnlyMemory<byte> rgba, int width, int height, int padW, int padH,
        out float[][] xyb, out byte[]? alpha, bool hasAlpha)
    {
        int total = padW * padH;
        float[] px = new float[total];
        float[] py = new float[total];
        float[] pb = new float[total];
        byte[]? aBuf = hasAlpha ? new byte[width * height] : null;
        Rgba8ToXybInto(rgba, width, height, padW, padH, px, py, pb, aBuf);
        alpha = aBuf;
        xyb = [px, py, pb];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rgba8ToXybRow(
        ReadOnlySpan<byte> rgba, int width, int height, int padW, int y,
        float[] px, float[] py, float[] pb, byte[]? alpha, float[] lut, float negCbrtBias)
    {
        int sy = Math.Min(y, height - 1);
        int srcRow = sy * width * 4;
        int dstRow = y * padW;
        bool writeAlpha = alpha is not null && y < height;
        int alphaRow = y * width;

        int x = Rgba8ToXybRowSimd(rgba, srcRow, width, dstRow, px, py, pb, alpha, writeAlpha, alphaRow, lut, negCbrtBias);

        for (; x < padW; x++)
        {
            int sx = Math.Min(x, width - 1);
            int o = srcRow + (sx * 4);
            float r = lut[rgba[o]];
            float g = lut[rgba[o + 1]];
            float b = lut[rgba[o + 2]];

            float mix0 = MathF.Max(0f, MathF.FusedMultiplyAdd(M02, b, MathF.FusedMultiplyAdd(M01, g, MathF.FusedMultiplyAdd(M00, r, OpsinBiasVal))));
            float mix1 = MathF.Max(0f, MathF.FusedMultiplyAdd(M12, b, MathF.FusedMultiplyAdd(M11, g, MathF.FusedMultiplyAdd(M10, r, OpsinBiasVal))));
            float mix2 = MathF.Max(0f, MathF.FusedMultiplyAdd(M22, b, MathF.FusedMultiplyAdd(M21, g, MathF.FusedMultiplyAdd(M20, r, OpsinBiasVal))));

            float c0 = CbrtPositiveFast(mix0) + negCbrtBias;
            float c1 = CbrtPositiveFast(mix1) + negCbrtBias;
            float c2 = CbrtPositiveFast(mix2) + negCbrtBias;

            px[dstRow + x] = 0.5f * (c0 - c1);
            py[dstRow + x] = 0.5f * (c0 + c1);
            pb[dstRow + x] = c2;

            if (writeAlpha && x < width)
                alpha![alphaRow + x] = rgba[o + 3];
        }
    }

    /// <summary>
    /// Fused single-pass SIMD XYB → Linear RGB → <c>TF_SRGB::EncodedFromDisplay</c> → RGBA8 conversion.
    /// Falls back cleanly to <see cref="OpsinToLinearRgb"/> + <see cref="LinearToRgba8"/> for non-sRGB or associated alpha.
    /// </summary>
    public static byte[] OpsinToRgba8(
        float[][] xyb, float[]? alpha, int w, int h,
        JxlOpsinInverseMatrix opsin, JxlColourEncoding ce, bool alphaAssociated)
    {
        if (ce.HaveGamma || ce.TransferFunction != JxlTransferFunction.Srgb || alphaAssociated)
        {
            OpsinToLinearRgb(xyb, w, h, opsin, 255f);
            return LinearToRgba8(xyb, alpha, w, h, ce, alphaAssociated);
        }

        byte[] rgba = GC.AllocateUninitializedArray<byte>(w * h * 4);
        int total = w * h;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && total >= ParallelThresholdPixels && h >= 16 && Environment.ProcessorCount > 1)
            ProcessOpsinToRgba8Parallel(xyb, alpha, rgba, w, h, opsin);
        else
            ProcessOpsinToRgba8Strip(xyb, alpha, rgba, w, 0, h, opsin);
        return rgba;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ProcessOpsinToRgba8Parallel(
        float[][] xyb, float[]? alpha, byte[] rgba, int w, int h, JxlOpsinInverseMatrix opsin)
    {
        int strips = Math.Min(Environment.ProcessorCount, h / 8);
        int rowsPerStrip = JxlMath.DivCeil(h, strips);
        Parallel.For(0, strips, s =>
        {
            int y0 = s * rowsPerStrip;
            int y1 = Math.Min(h, y0 + rowsPerStrip);
            if (y0 < y1)
                ProcessOpsinToRgba8Strip(xyb, alpha, rgba, w, y0, y1, opsin);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ProcessOpsinToRgba8Strip(
        float[][] xyb, float[]? alpha, byte[] rgba, int w, int yStart, int yEnd, JxlOpsinInverseMatrix opsin)
    {
        float[] m = opsin.InvMat;
        float[] bias = opsin.OpsinBias;
        float cb0 = (float)Math.Cbrt(bias[0]);
        float cb1 = (float)Math.Cbrt(bias[1]);
        float cb2 = (float)Math.Cbrt(bias[2]);
        float b0 = bias[0], b1 = bias[1], b2 = bias[2];
        float m0 = m[0], m1 = m[1], m2 = m[2];
        float m3 = m[3], m4 = m[4], m5 = m[5];
        float m6 = m[6], m7 = m[7], m8 = m[8];
        float[] x0 = xyb[0], x1 = xyb[1], x2 = xyb[2];
        bool useAvx = Avx2.IsSupported && Fma.IsSupported;
        bool useAvx512 = Avx512F.IsSupported;
        bool useArm = AdvSimd.Arm64.IsSupported;
        {
            int start = yStart * w;
            int end = yEnd * w;
            int i = start;

            if (useAvx512 && BitConverter.IsLittleEndian && end - i >= 16)
            {
                Vector512<float> vcb0 = Vector512.Create(cb0), vcb1 = Vector512.Create(cb1), vcb2 = Vector512.Create(cb2);
                Vector512<float> vb0 = Vector512.Create(b0), vb1 = Vector512.Create(b1), vb2 = Vector512.Create(b2);
                Vector512<float> vm0 = Vector512.Create(m0), vm1 = Vector512.Create(m1), vm2 = Vector512.Create(m2);
                Vector512<float> vm3 = Vector512.Create(m3), vm4 = Vector512.Create(m4), vm5 = Vector512.Create(m5);
                Vector512<float> vm6 = Vector512.Create(m6), vm7 = Vector512.Create(m7), vm8 = Vector512.Create(m8);
                Vector512<float> vZero = Vector512<float>.Zero, vOne = Vector512<float>.One, v255 = Vector512.Create(255f);
                Vector512<int> vOpaqueA = Vector512.Create(unchecked((int)0xFF000000u));

                ref float x0Ref = ref MemoryMarshal.GetArrayDataReference(x0);
                ref float x1Ref = ref MemoryMarshal.GetArrayDataReference(x1);
                ref float x2Ref = ref MemoryMarshal.GetArrayDataReference(x2);
                ref byte rgbaRef = ref MemoryMarshal.GetArrayDataReference(rgba);
                bool hasAlpha = alpha is not null;
                ref float alphaRef = ref hasAlpha ? ref MemoryMarshal.GetArrayDataReference(alpha!) : ref Unsafe.NullRef<float>();

                for (; i + 16 <= end; i += 16)
                {
                    nuint fi = (nuint)i;
                    Vector512<float> vx = Vector512.LoadUnsafe(ref x0Ref, fi);
                    Vector512<float> vy = Vector512.LoadUnsafe(ref x1Ref, fi);
                    Vector512<float> vb = Vector512.LoadUnsafe(ref x2Ref, fi);

                    Vector512<float> l = (vy + vx) - vcb0;
                    Vector512<float> mv = (vy - vx) - vcb1;
                    Vector512<float> s = vb - vcb2;
                    l = Avx512F.FusedMultiplyAdd(l * l, l, vb0);
                    mv = Avx512F.FusedMultiplyAdd(mv * mv, mv, vb1);
                    s = Avx512F.FusedMultiplyAdd(s * s, s, vb2);

                    Vector512<float> r = Avx512F.FusedMultiplyAdd(vm2, s, Avx512F.FusedMultiplyAdd(vm1, mv, vm0 * l));
                    Vector512<float> g = Avx512F.FusedMultiplyAdd(vm5, s, Avx512F.FusedMultiplyAdd(vm4, mv, vm3 * l));
                    Vector512<float> b = Avx512F.FusedMultiplyAdd(vm8, s, Avx512F.FusedMultiplyAdd(vm7, mv, vm6 * l));

                    r = JxlFastMath.TfSrgbEncodedFromDisplayAvx512(Avx512F.Min(Avx512F.Max(r, vZero), vOne)) * v255;
                    g = JxlFastMath.TfSrgbEncodedFromDisplayAvx512(Avx512F.Min(Avx512F.Max(g, vZero), vOne)) * v255;
                    b = JxlFastMath.TfSrgbEncodedFromDisplayAvx512(Avx512F.Min(Avx512F.Max(b, vZero), vOne)) * v255;

                    Vector512<int> rI = Avx512F.ConvertToVector512Int32(r);
                    Vector512<int> gI = Avx512F.ConvertToVector512Int32(g);
                    Vector512<int> bI = Avx512F.ConvertToVector512Int32(b);
                    Vector512<int> packed = Avx512F.Or(
                        Avx512F.Or(rI, Avx512F.ShiftLeftLogical(gI, 8)),
                        Avx512F.ShiftLeftLogical(bI, 16));
                    if (hasAlpha)
                    {
                        Vector512<float> a = Avx512F.Min(Avx512F.Max(Vector512.LoadUnsafe(ref alphaRef, fi), vZero), vOne) * v255;
                        packed = Avx512F.Or(packed, Avx512F.ShiftLeftLogical(Avx512F.ConvertToVector512Int32(a), 24));
                    }
                    else
                    {
                        packed = Avx512F.Or(packed, vOpaqueA);
                    }
                    packed.AsByte().StoreUnsafe(ref rgbaRef, fi * 4);
                }
            }

            if (useAvx && end - i >= 8)
            {
                Vector256<float> vcb0 = Vector256.Create(cb0);
                Vector256<float> vcb1 = Vector256.Create(cb1);
                Vector256<float> vcb2 = Vector256.Create(cb2);
                Vector256<float> vb0 = Vector256.Create(b0);
                Vector256<float> vb1 = Vector256.Create(b1);
                Vector256<float> vb2 = Vector256.Create(b2);
                Vector256<float> vm0 = Vector256.Create(m0), vm1 = Vector256.Create(m1), vm2 = Vector256.Create(m2);
                Vector256<float> vm3 = Vector256.Create(m3), vm4 = Vector256.Create(m4), vm5 = Vector256.Create(m5);
                Vector256<float> vm6 = Vector256.Create(m6), vm7 = Vector256.Create(m7), vm8 = Vector256.Create(m8);
                Vector256<float> vZero = Vector256<float>.Zero;
                Vector256<float> vOne = Vector256<float>.One;
                Vector256<float> v255 = Vector256.Create(255f);
                Vector256<int> vOpaqueA = Vector256.Create(unchecked((int)0xFF000000u));

                ref float x0Ref = ref MemoryMarshal.GetArrayDataReference(x0);
                ref float x1Ref = ref MemoryMarshal.GetArrayDataReference(x1);
                ref float x2Ref = ref MemoryMarshal.GetArrayDataReference(x2);
                ref byte rgbaRef = ref MemoryMarshal.GetArrayDataReference(rgba);
                bool hasAlpha = alpha is not null;
                ref float alphaRef = ref hasAlpha ? ref MemoryMarshal.GetArrayDataReference(alpha!) : ref Unsafe.NullRef<float>();

                for (; i + 8 <= end; i += 8)
                {
                    nuint fi = (nuint)i;
                    Vector256<float> vx = Vector256.LoadUnsafe(ref x0Ref, fi);
                    Vector256<float> vy = Vector256.LoadUnsafe(ref x1Ref, fi);
                    Vector256<float> vb = Vector256.LoadUnsafe(ref x2Ref, fi);

                    Vector256<float> l = (vy + vx) - vcb0;
                    Vector256<float> mv = (vy - vx) - vcb1;
                    Vector256<float> s = vb - vcb2;
                    l = Fma.MultiplyAdd(l * l, l, vb0);
                    mv = Fma.MultiplyAdd(mv * mv, mv, vb1);
                    s = Fma.MultiplyAdd(s * s, s, vb2);

                    Vector256<float> r = Fma.MultiplyAdd(vm2, s, Fma.MultiplyAdd(vm1, mv, vm0 * l));
                    Vector256<float> g = Fma.MultiplyAdd(vm5, s, Fma.MultiplyAdd(vm4, mv, vm3 * l));
                    Vector256<float> b = Fma.MultiplyAdd(vm8, s, Fma.MultiplyAdd(vm7, mv, vm6 * l));

                    r = Avx.Min(Avx.Max(r, vZero), vOne);
                    g = Avx.Min(Avx.Max(g, vZero), vOne);
                    b = Avx.Min(Avx.Max(b, vZero), vOne);

                    r = JxlFastMath.TfSrgbEncodedFromDisplayAvx(r) * v255;
                    g = JxlFastMath.TfSrgbEncodedFromDisplayAvx(g) * v255;
                    b = JxlFastMath.TfSrgbEncodedFromDisplayAvx(b) * v255;

                    // Round-to-nearest-even matches MathF.Round / libjxl NearestInt.
                    Vector256<int> rI = Avx.ConvertToVector256Int32(r);
                    Vector256<int> gI = Avx.ConvertToVector256Int32(g);
                    Vector256<int> bI = Avx.ConvertToVector256Int32(b);
                    Vector256<int> packed = Avx2.Or(
                        Avx2.Or(rI, Avx2.ShiftLeftLogical(gI, 8)),
                        Avx2.ShiftLeftLogical(bI, 16));

                    if (hasAlpha)
                    {
                        Vector256<float> a = Avx.Min(vOne, Avx.Max(vZero, Vector256.LoadUnsafe(ref alphaRef, fi))) * v255;
                        Vector256<int> aI = Avx.ConvertToVector256Int32(a);
                        packed = Avx2.Or(packed, Avx2.ShiftLeftLogical(aI, 24));
                    }
                    else
                    {
                        packed = Avx2.Or(packed, vOpaqueA);
                    }

                    if (BitConverter.IsLittleEndian)
                    {
                        packed.AsByte().StoreUnsafe(ref rgbaRef, fi * 4);
                    }
                    else
                    {
                        int o = i * 4;
                        for (int k = 0; k < 8; k++, o += 4)
                        {
                            rgba[o] = (byte)rI.GetElement(k);
                            rgba[o + 1] = (byte)gI.GetElement(k);
                            rgba[o + 2] = (byte)bI.GetElement(k);
                            rgba[o + 3] = (byte)(packed.GetElement(k) >> 24);
                        }
                    }
                }
            }

            else if (useArm && BitConverter.IsLittleEndian && end - i >= 4)
            {
                Vector128<float> vcb0 = Vector128.Create(cb0), vcb1 = Vector128.Create(cb1), vcb2 = Vector128.Create(cb2);
                Vector128<float> vb0 = Vector128.Create(b0), vb1 = Vector128.Create(b1), vb2 = Vector128.Create(b2);
                Vector128<float> vm0 = Vector128.Create(m0), vm1 = Vector128.Create(m1), vm2 = Vector128.Create(m2);
                Vector128<float> vm3 = Vector128.Create(m3), vm4 = Vector128.Create(m4), vm5 = Vector128.Create(m5);
                Vector128<float> vm6 = Vector128.Create(m6), vm7 = Vector128.Create(m7), vm8 = Vector128.Create(m8);
                Vector128<float> vZero = Vector128<float>.Zero, vOne = Vector128<float>.One, v255 = Vector128.Create(255f);
                Vector128<int> vOpaqueA = Vector128.Create(unchecked((int)0xFF000000u));

                ref float x0Ref = ref MemoryMarshal.GetArrayDataReference(x0);
                ref float x1Ref = ref MemoryMarshal.GetArrayDataReference(x1);
                ref float x2Ref = ref MemoryMarshal.GetArrayDataReference(x2);
                ref byte rgbaRef = ref MemoryMarshal.GetArrayDataReference(rgba);
                bool hasAlpha = alpha is not null;
                ref float alphaRef = ref hasAlpha ? ref MemoryMarshal.GetArrayDataReference(alpha!) : ref Unsafe.NullRef<float>();

                for (; i + 4 <= end; i += 4)
                {
                    nuint fi = (nuint)i;
                    Vector128<float> vx = Vector128.LoadUnsafe(ref x0Ref, fi);
                    Vector128<float> vy = Vector128.LoadUnsafe(ref x1Ref, fi);
                    Vector128<float> vb = Vector128.LoadUnsafe(ref x2Ref, fi);

                    Vector128<float> l = AdvSimd.Subtract(AdvSimd.Add(vy, vx), vcb0);
                    Vector128<float> mv = AdvSimd.Subtract(AdvSimd.Subtract(vy, vx), vcb1);
                    Vector128<float> s = AdvSimd.Subtract(vb, vcb2);
                    l = AdvSimd.FusedMultiplyAdd(vb0, AdvSimd.Multiply(l, l), l);
                    mv = AdvSimd.FusedMultiplyAdd(vb1, AdvSimd.Multiply(mv, mv), mv);
                    s = AdvSimd.FusedMultiplyAdd(vb2, AdvSimd.Multiply(s, s), s);

                    Vector128<float> r = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(vm0, l), vm1, mv), vm2, s);
                    Vector128<float> g = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(vm3, l), vm4, mv), vm5, s);
                    Vector128<float> b = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(vm6, l), vm7, mv), vm8, s);

                    r = AdvSimd.Multiply(JxlFastMath.TfSrgbEncodedFromDisplayAdvSimd(AdvSimd.Min(vOne, AdvSimd.Max(vZero, r))), v255);
                    g = AdvSimd.Multiply(JxlFastMath.TfSrgbEncodedFromDisplayAdvSimd(AdvSimd.Min(vOne, AdvSimd.Max(vZero, g))), v255);
                    b = AdvSimd.Multiply(JxlFastMath.TfSrgbEncodedFromDisplayAdvSimd(AdvSimd.Min(vOne, AdvSimd.Max(vZero, b))), v255);

                    Vector128<int> rI = AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(r));
                    Vector128<int> gI = AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(g));
                    Vector128<int> bI = AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(b));
                    Vector128<int> packed = AdvSimd.Or(
                        AdvSimd.Or(rI, gI << 8),
                        bI << 16);
                    if (hasAlpha)
                    {
                        Vector128<float> a = AdvSimd.Multiply(AdvSimd.Min(vOne, AdvSimd.Max(vZero, Vector128.LoadUnsafe(ref alphaRef, fi))), v255);
                        packed = AdvSimd.Or(packed, AdvSimd.ConvertToInt32RoundToZero(AdvSimd.RoundToNearest(a)) << 24);
                    }
                    else
                    {
                        packed = AdvSimd.Or(packed, vOpaqueA);
                    }
                    packed.AsByte().StoreUnsafe(ref rgbaRef, fi * 4);
                }
            }
            else if (!useAvx512 && !useAvx && !useArm && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && end - i >= 4)
            {
                i = ColorRestOpsinToRgba8StripVector128(
                    x0, x1, x2, alpha, rgba, i, end,
                    cb0, cb1, cb2, b0, b1, b2, m0, m1, m2, m3, m4, m5, m6, m7, m8);
            }

            for (; i < end; i++)
            {
                float vx = x0[i];
                float vy = x1[i];
                float vb = x2[i];

                float l = (vy + vx) - cb0;
                float mv = (vy - vx) - cb1;
                float s = vb - cb2;
                l = MathF.FusedMultiplyAdd(l * l, l, b0);
                mv = MathF.FusedMultiplyAdd(mv * mv, mv, b1);
                s = MathF.FusedMultiplyAdd(s * s, s, b2);

                float r = MathF.FusedMultiplyAdd(m2, s, MathF.FusedMultiplyAdd(m1, mv, m0 * l));
                float g = MathF.FusedMultiplyAdd(m5, s, MathF.FusedMultiplyAdd(m4, mv, m3 * l));
                float b = MathF.FusedMultiplyAdd(m8, s, MathF.FusedMultiplyAdd(m7, mv, m6 * l));

                r = JxlFastMath.TfSrgbEncodedFromDisplay(Math.Clamp(r, 0f, 1f));
                g = JxlFastMath.TfSrgbEncodedFromDisplay(Math.Clamp(g, 0f, 1f));
                b = JxlFastMath.TfSrgbEncodedFromDisplay(Math.Clamp(b, 0f, 1f));
                float a = alpha is not null ? Math.Clamp(alpha[i], 0f, 1f) : 1f;

                int o = i * 4;
                rgba[o] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
                rgba[o + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
                rgba[o + 2] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
                rgba[o + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            }
        }
    }

    /// <summary>Converts 3 XYB planes to linear RGB using the frame's OpsinInverseMatrix (exact FMA sequence).</summary>
    public static void OpsinToLinearRgb(float[][] xyb, int w, int h, JxlOpsinInverseMatrix opsin, float intensityTarget)
    {
        float[] m = opsin.InvMat;
        float[] bias = opsin.OpsinBias;
        float cb0 = (float)Math.Cbrt(bias[0]);
        float cb1 = (float)Math.Cbrt(bias[1]);
        float cb2 = (float)Math.Cbrt(bias[2]);
        _ = intensityTarget;

        int n = w * h;
        float[] x0 = xyb[0], x1 = xyb[1], x2 = xyb[2];
        float b0 = bias[0], b1 = bias[1], b2 = bias[2];
        float m0 = m[0], m1 = m[1], m2 = m[2];
        float m3 = m[3], m4 = m[4], m5 = m[5];
        float m6 = m[6], m7 = m[7], m8 = m[8];
        for (int i = 0; i < n; i++)
        {
            float vx = x0[i];
            float vy = x1[i];
            float vb = x2[i];

            float l = (vy + vx) - cb0;
            float mVal = (vy - vx) - cb1;
            float s = vb - cb2;

            l = MathF.FusedMultiplyAdd(l * l, l, b0);
            mVal = MathF.FusedMultiplyAdd(mVal * mVal, mVal, b1);
            s = MathF.FusedMultiplyAdd(s * s, s, b2);

            float r = MathF.FusedMultiplyAdd(m2, s, MathF.FusedMultiplyAdd(m1, mVal, m0 * l));
            float g = MathF.FusedMultiplyAdd(m5, s, MathF.FusedMultiplyAdd(m4, mVal, m3 * l));
            float b = MathF.FusedMultiplyAdd(m8, s, MathF.FusedMultiplyAdd(m7, mVal, m6 * l));
            x0[i] = r;
            x1[i] = g;
            x2[i] = b;
        }
    }

    /// <summary>Converts linear RGB floats [0..1] to packed RGBA8 bytes applying transfer function and alpha.</summary>
    public static byte[] LinearToRgba8(
        float[][] rgb, float[]? alpha, int w, int h, JxlColourEncoding ce, bool alphaAssociated)
    {
        byte[] rgba = new byte[w * h * 4];
        int n = w * h;
        for (int i = 0; i < n; i++)
        {
            float r = rgb[0][i];
            float g = rgb[1][i];
            float b = rgb[2][i];
            float a = alpha is not null ? Math.Clamp(alpha[i], 0f, 1f) : 1f;

            if (alphaAssociated && a > 1e-6f && a < 1f)
            {
                r /= a;
                g /= a;
                b /= a;
            }

            r = ApplyTransferEncode(Math.Clamp(r, 0f, 1f), ce);
            g = ApplyTransferEncode(Math.Clamp(g, 0f, 1f), ce);
            b = ApplyTransferEncode(Math.Clamp(b, 0f, 1f), ce);

            int o = i * 4;
            rgba[o] = (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255);
            rgba[o + 1] = (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255);
            rgba[o + 2] = (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255);
            rgba[o + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
        }
        return rgba;
    }

    /// <summary>Converts linear RGB floats directly into a high-bit-depth <see cref="Morion.Graphics.Imaging.Pixmap"/> without 8-bit clamping.</summary>
    public static Morion.Graphics.Imaging.Pixmap LinearToPixmap(
        float[][] rgb, float[]? alpha, int w, int h, JxlColourEncoding ce, bool alphaAssociated,
        Morion.Graphics.Imaging.PixelFormat? targetFormat)
    {
        var outFmt = targetFormat ?? Morion.Graphics.Imaging.PixelFormat.RgbaF16;
        bool writeLinear = outFmt is Morion.Graphics.Imaging.PixelFormat.RgbaF16 or Morion.Graphics.Imaging.PixelFormat.RgbaF32;
        var cs = writeLinear ? Morion.Graphics.ColorManagement.ColorSpace.LinearSrgb : Morion.Graphics.ColorManagement.ColorSpace.Srgb;
        var info = new Morion.Graphics.Imaging.PixmapInfo(
            w, h, outFmt,
            alpha is not null ? Morion.Graphics.Imaging.AlphaType.Unpremultiplied : Morion.Graphics.Imaging.AlphaType.Opaque,
            cs);
        int bpp = info.BytesPerPixel;
        byte[] bytes = new byte[checked(w * h * bpp)];
        LinearToSpanInto(rgb, alpha, w, h, ce, alphaAssociated, outFmt, bytes, w * bpp);
        return new Morion.Graphics.Imaging.Pixmap(info, bytes, w * bpp);
    }

    public static void LinearToSpanInto(
        float[][] rgb, float[]? alpha, int w, int h, JxlColourEncoding ce, bool alphaAssociated,
        Morion.Graphics.Imaging.PixelFormat outFmt, Span<byte> dst, int dstRowBytes)
    {
        bool writeLinear = outFmt is Morion.Graphics.Imaging.PixelFormat.RgbaF16 or Morion.Graphics.Imaging.PixelFormat.RgbaF32;
        int bpp = new Morion.Graphics.Imaging.PixmapInfo(w, h, outFmt).BytesPerPixel;
        int stride = dstRowBytes <= 0 ? w * bpp : dstRowBytes;
        for (int y = 0; y < h; y++)
        {
            int iRow = y * w, dRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                int i = iRow + x;
                float r = rgb[0][i], g = rgb[1][i], b = rgb[2][i], a = alpha is not null ? Math.Clamp(alpha[i], 0f, 1f) : 1f;
                if (alphaAssociated && a > 1e-6f && a < 1f) { r /= a; g /= a; b /= a; }
                if (!writeLinear) { r = ApplyTransferEncode(Math.Clamp(r, 0f, 1f), ce); g = ApplyTransferEncode(Math.Clamp(g, 0f, 1f), ce); b = ApplyTransferEncode(Math.Clamp(b, 0f, 1f), ce); }
                Morion.Graphics.Imaging.PixelConverter.WritePixel(dst.Slice(dRow + (x * bpp), bpp), outFmt, new Morion.Graphics.ColorManagement.ColorF(r, g, b, a));
            }
        }
    }

    private static float ApplyTransferEncode(float linear, JxlColourEncoding ce)
    {
        if (ce.HaveGamma && ce.Gamma > 1e-6f)
            return MathF.Pow(linear, ce.Gamma);

        return ce.TransferFunction switch
        {
            JxlTransferFunction.Linear => linear,
            JxlTransferFunction.Bt709 => linear < 0.018f ? 4.5f * linear : (1.099f * MathF.Pow(linear, 0.45f)) - 0.099f,
            _ => JxlFastMath.TfSrgbEncodedFromDisplay(linear)
        };
    }

    /// <summary>ISO/IEC 18181-1 §K.2 frame blending onto a canvas buffer.</summary>
    public static void BlendFrame(
        byte[] canvas, int canvasW, int canvasH,
        byte[] frame, int frameW, int frameH,
        int x0, int y0,
        JxlBlendMode mode,
        bool clamp)
    {
        for (int fy = 0; fy < frameH; fy++)
        {
            int cy = y0 + fy;
            if ((uint)cy >= (uint)canvasH) continue;
            for (int fx = 0; fx < frameW; fx++)
            {
                int cx = x0 + fx;
                if ((uint)cx >= (uint)canvasW) continue;

                int si = ((fy * frameW) + fx) * 4;
                int di = ((cy * canvasW) + cx) * 4;

                if (mode == JxlBlendMode.Replace)
                {
                    canvas[di] = frame[si];
                    canvas[di + 1] = frame[si + 1];
                    canvas[di + 2] = frame[si + 2];
                    canvas[di + 3] = frame[si + 3];
                    continue;
                }

                float dr = canvas[di] / 255f;
                float dg = canvas[di + 1] / 255f;
                float db = canvas[di + 2] / 255f;
                float da = canvas[di + 3] / 255f;

                float sr = frame[si] / 255f;
                float sg = frame[si + 1] / 255f;
                float sb = frame[si + 2] / 255f;
                float sa = frame[si + 3] / 255f;
                if (clamp) sa = Math.Clamp(sa, 0f, 1f);

                float rr, rg, rb, ra;
                switch (mode)
                {
                    case JxlBlendMode.Add:
                        rr = dr + sr; rg = dg + sg; rb = db + sb; ra = da + sa;
                        break;
                    case JxlBlendMode.Blend:
                    {
                        ra = sa + (da * (1f - sa));
                        if (ra > 1e-6f)
                        {
                            rr = ((sr * sa) + (dr * da * (1f - sa))) / ra;
                            rg = ((sg * sa) + (dg * da * (1f - sa))) / ra;
                            rb = ((sb * sa) + (db * da * (1f - sa))) / ra;
                        }
                        else { rr = rg = rb = 0f; }
                        break;
                    }
                    case JxlBlendMode.AlphaWeightedAdd:
                        rr = dr + (sr * sa); rg = dg + (sg * sa); rb = db + (sb * sa); ra = da;
                        break;
                    case JxlBlendMode.Mul:
                        rr = dr * sr; rg = dg * sg; rb = db * sb; ra = da * sa;
                        break;
                    default:
                        rr = sr; rg = sg; rb = sb; ra = sa;
                        break;
                }

                canvas[di] = (byte)Math.Clamp((int)MathF.Round(rr * 255f), 0, 255);
                canvas[di + 1] = (byte)Math.Clamp((int)MathF.Round(rg * 255f), 0, 255);
                canvas[di + 2] = (byte)Math.Clamp((int)MathF.Round(rb * 255f), 0, 255);
                canvas[di + 3] = (byte)Math.Clamp((int)MathF.Round(ra * 255f), 0, 255);
            }
        }
    }

    /// <summary>Skips optional LfGlobal Patches/Splines/Noise flags if present.</summary>
    public static bool SkipOptionalLfGlobal(ref JxlBitReader br, JxlFrameHeader fh)
    {
        if (fh.HasPatches || fh.HasSplines)
            return false;
        if (fh.HasNoise)
        {
            for (int i = 0; i < 8; i++)
                _ = br.ReadBits(10);
        }
        return !br.HasError;
    }
}

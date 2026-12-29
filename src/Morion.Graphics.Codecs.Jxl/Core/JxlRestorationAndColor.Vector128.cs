using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlRestorationAndColor
{
    /// <summary>
    /// 跨平台 <c>Vector128&lt;float&gt;</c> 3×3 反向 Gaborish 內區列濾波核心（獨立 <c>NoInlining</c>，零 <c>.cctor</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ColorRestApplyGaborishRowVector128(
        float[] src, float[] tmp, int rowM, int row, int rowP, int w, float wc, float w1, float w2, int xStart)
    {
        if (!Vector128.IsHardwareAccelerated || w < 6 || xStart < 1)
            return xStart;

        int vecEnd = w - 5;
        if (xStart > vecEnd)
            return xStart;

        ref float srcRef = ref MemoryMarshal.GetArrayDataReference(src);
        ref float tmpRef = ref MemoryMarshal.GetArrayDataReference(tmp);
        Vector128<float> vw0 = Vector128.Create(wc);
        Vector128<float> vw1 = Vector128.Create(w1);
        Vector128<float> vw2 = Vector128.Create(w2);

        int x = xStart;
        for (; x <= vecEnd; x += 4)
        {
            nuint offM = (nuint)(rowM + x);
            nuint offC = (nuint)(row + x);
            nuint offP = (nuint)(rowP + x);

            Vector128<float> sum1 = (Vector128.LoadUnsafe(ref srcRef, offC - 1) + Vector128.LoadUnsafe(ref srcRef, offC + 1))
                + (Vector128.LoadUnsafe(ref srcRef, offM) + Vector128.LoadUnsafe(ref srcRef, offP));
            Vector128<float> sum2 = (Vector128.LoadUnsafe(ref srcRef, offM - 1) + Vector128.LoadUnsafe(ref srcRef, offM + 1))
                + (Vector128.LoadUnsafe(ref srcRef, offP - 1) + Vector128.LoadUnsafe(ref srcRef, offP + 1));

            Vector128<float> px = JxlFastMath.Fma128Exact(
                sum2, vw2,
                JxlFastMath.Fma128Exact(sum1, vw1, Vector128.LoadUnsafe(ref srcRef, offC) * vw0));
            px.StoreUnsafe(ref tmpRef, offC);
        }

        return x;
    }

    /// <summary>
    /// 跨平台 <c>Vector128&lt;float&gt;</c> 4-像素/迭代 RGBA8 sRGB → XYB 轉換核心（獨立 <c>NoInlining</c>，零 <c>.cctor</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ColorRestRgba8ToXybRowVector128(
        ReadOnlySpan<byte> rgba, int srcRow, int width, int dstRow,
        float[] px, float[] py, float[] pb, byte[]? alpha, bool writeAlpha, int alphaRow,
        float[] lut, float negCbrtBias)
    {
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || width < 4)
            return 0;

        if (srcRow < 0 || dstRow < 0 || (long)srcRow + ((long)width * 4) > rgba.Length ||
            (long)dstRow + width > px.Length || (long)dstRow + width > py.Length || (long)dstRow + width > pb.Length)
        {
            return 0;
        }

        if (writeAlpha && (alpha is null || alphaRow < 0 || (long)alphaRow + width > alpha.Length))
            return 0;

        Vector128<float> vBias = Vector128.Create(OpsinBiasVal);
        Vector128<float> vNegCbrt = Vector128.Create(negCbrtBias);
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> vMinPos = Vector128.Create(1e-30f);
        Vector128<float> vm00 = Vector128.Create(M00), vm01 = Vector128.Create(M01), vm02 = Vector128.Create(M02);
        Vector128<float> vm10 = Vector128.Create(M10), vm11 = Vector128.Create(M11), vm12 = Vector128.Create(M12);
        Vector128<float> vm20 = Vector128.Create(M20), vm21 = Vector128.Create(M21), vm22 = Vector128.Create(M22);

        ref byte srcRef = ref MemoryMarshal.GetReference(rgba);
        ref float lutRef = ref MemoryMarshal.GetArrayDataReference(lut);
        ref float pxRef = ref MemoryMarshal.GetArrayDataReference(px);
        ref float pyRef = ref MemoryMarshal.GetArrayDataReference(py);
        ref float pbRef = ref MemoryMarshal.GetArrayDataReference(pb);

        int x = 0;
        for (; x + 4 <= width; x += 4)
        {
            int o = srcRow + (x * 4);
            Vector128<float> r = Vector128.Create(
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 4)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 8)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 12)));
            Vector128<float> g = Vector128.Create(
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 1)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 5)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 9)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 13)));
            Vector128<float> b = Vector128.Create(
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 2)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 6)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 10)),
                Unsafe.Add(ref lutRef, Unsafe.Add(ref srcRef, o + 14)));

            Vector128<float> mix0 = ColorRestMaxMinPos(
                Vector128.MultiplyAddEstimate(vm02, b, Vector128.MultiplyAddEstimate(vm01, g, Vector128.MultiplyAddEstimate(vm00, r, vBias))), vMinPos);
            Vector128<float> mix1 = ColorRestMaxMinPos(
                Vector128.MultiplyAddEstimate(vm12, b, Vector128.MultiplyAddEstimate(vm11, g, Vector128.MultiplyAddEstimate(vm10, r, vBias))), vMinPos);
            Vector128<float> mix2 = ColorRestMaxMinPos(
                Vector128.MultiplyAddEstimate(vm22, b, Vector128.MultiplyAddEstimate(vm21, g, Vector128.MultiplyAddEstimate(vm20, r, vBias))), vMinPos);

            Vector128<float> c0 = ColorRestCbrtAndAddVector128(mix0, vNegCbrt);
            Vector128<float> c1 = ColorRestCbrtAndAddVector128(mix1, vNegCbrt);
            Vector128<float> c2 = ColorRestCbrtAndAddVector128(mix2, vNegCbrt);

            nuint dstIdx = (nuint)(dstRow + x);
            (vHalf * (c0 - c1)).StoreUnsafe(ref pxRef, dstIdx);
            (vHalf * (c0 + c1)).StoreUnsafe(ref pyRef, dstIdx);
            c2.StoreUnsafe(ref pbRef, dstIdx);

            if (writeAlpha)
            {
                alpha![alphaRow + x] = Unsafe.Add(ref srcRef, o + 3);
                alpha[alphaRow + x + 1] = Unsafe.Add(ref srcRef, o + 7);
                alpha[alphaRow + x + 2] = Unsafe.Add(ref srcRef, o + 11);
                alpha[alphaRow + x + 3] = Unsafe.Add(ref srcRef, o + 15);
            }
        }

        return x;
    }

    /// <summary>
    /// 跨平台 <c>Vector128&lt;float&gt;</c> 融合 XYB → 線性 RGB → sRGB → RGBA8 核心（供 <c>OpsinToRgba8</c> 使用）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ColorRestOpsinToRgba8StripVector128(
        float[] x0, float[] x1, float[] x2, float[]? alpha, byte[] rgba,
        int iStart, int end,
        float cb0, float cb1, float cb2, float b0, float b1, float b2,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8)
    {
        return ColorRestOpsinToRgba8SpanCore(
            x0, x1, x2, alpha, rgba, iStart, end,
            cb0, cb1, cb2, b0, b1, b2, m0, m1, m2, m3, m4, m5, m6, m7, m8,
            trackNonOpaque: false, out _);
    }

    /// <summary>
    /// 跨平台 <c>Vector128&lt;float&gt;</c> 融合 XYB → 線性 RGB → sRGB → RGBA8 核心（供 <c>OpsinToRgba8Into</c> 使用並追蹤透明旗標）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ColorRestOpsinToRgba8IntoVector128(
        float[] x0, float[] x1, float[] x2, float[]? alpha, Span<byte> rgba,
        int iStart, int end,
        float cb0, float cb1, float cb2, float b0, float b1, float b2,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8,
        out bool hasNonOpaqueAlpha)
    {
        return ColorRestOpsinToRgba8SpanCore(
            x0, x1, x2, alpha, rgba, iStart, end,
            cb0, cb1, cb2, b0, b1, b2, m0, m1, m2, m3, m4, m5, m6, m7, m8,
            trackNonOpaque: true, out hasNonOpaqueAlpha);
    }

    private static int ColorRestOpsinToRgba8SpanCore(
        float[] x0, float[] x1, float[] x2, float[]? alpha, Span<byte> rgba,
        int iStart, int end,
        float cb0, float cb1, float cb2, float b0, float b1, float b2,
        float m0, float m1, float m2, float m3, float m4, float m5, float m6, float m7, float m8,
        bool trackNonOpaque, out bool hasNonOpaqueAlpha)
    {
        hasNonOpaqueAlpha = false;
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || iStart < 0 || end - iStart < 4)
            return iStart;

        bool hasAlpha = alpha is not null;
        if (end > x0.Length || end > x1.Length || end > x2.Length || (long)end * 4 > rgba.Length || (hasAlpha && end > alpha!.Length))
            return iStart;

        Vector128<float> vcb0 = Vector128.Create(cb0), vcb1 = Vector128.Create(cb1), vcb2 = Vector128.Create(cb2);
        Vector128<float> vb0 = Vector128.Create(b0), vb1 = Vector128.Create(b1), vb2 = Vector128.Create(b2);
        Vector128<float> vm0 = Vector128.Create(m0), vm1 = Vector128.Create(m1), vm2 = Vector128.Create(m2);
        Vector128<float> vm3 = Vector128.Create(m3), vm4 = Vector128.Create(m4), vm5 = Vector128.Create(m5);
        Vector128<float> vm6 = Vector128.Create(m6), vm7 = Vector128.Create(m7), vm8 = Vector128.Create(m8);
        Vector128<float> vZero = Vector128<float>.Zero, vOne = Vector128.Create(1f), v255 = Vector128.Create(255f);
        Vector128<int> vOpaqueA = Vector128.Create(unchecked((int)0xFF000000u));
        Vector128<int> v255I = Vector128.Create(255);

        ref float x0Ref = ref MemoryMarshal.GetArrayDataReference(x0);
        ref float x1Ref = ref MemoryMarshal.GetArrayDataReference(x1);
        ref float x2Ref = ref MemoryMarshal.GetArrayDataReference(x2);
        ref byte rgbaRef = ref MemoryMarshal.GetReference(rgba);
        ref float alphaRef = ref hasAlpha ? ref MemoryMarshal.GetArrayDataReference(alpha!) : ref Unsafe.NullRef<float>();

        bool nonOpaque = false;
        int i = iStart;
        for (; i + 4 <= end; i += 4)
        {
            nuint fi = (nuint)i;
            Vector128<float> vx = Vector128.LoadUnsafe(ref x0Ref, fi);
            Vector128<float> vy = Vector128.LoadUnsafe(ref x1Ref, fi);
            Vector128<float> vb = Vector128.LoadUnsafe(ref x2Ref, fi);

            Vector128<float> l = (vy + vx) - vcb0;
            Vector128<float> mv = (vy - vx) - vcb1;
            Vector128<float> s = vb - vcb2;
            l = JxlFastMath.Fma128Exact(l * l, l, vb0);
            mv = JxlFastMath.Fma128Exact(mv * mv, mv, vb1);
            s = JxlFastMath.Fma128Exact(s * s, s, vb2);

            Vector128<float> r = JxlFastMath.Fma128Exact(vm2, s, JxlFastMath.Fma128Exact(vm1, mv, vm0 * l));
            Vector128<float> g = JxlFastMath.Fma128Exact(vm5, s, JxlFastMath.Fma128Exact(vm4, mv, vm3 * l));
            Vector128<float> b = JxlFastMath.Fma128Exact(vm8, s, JxlFastMath.Fma128Exact(vm7, mv, vm6 * l));

            r = ColorRestTfSrgbVector128(ColorRestClamp01(r, vZero, vOne)) * v255;
            g = ColorRestTfSrgbVector128(ColorRestClamp01(g, vZero, vOne)) * v255;
            b = ColorRestTfSrgbVector128(ColorRestClamp01(b, vZero, vOne)) * v255;

            Vector128<int> rI = ColorRestConvertToInt32Round(r);
            Vector128<int> gI = ColorRestConvertToInt32Round(g);
            Vector128<int> bI = ColorRestConvertToInt32Round(b);
            Vector128<int> packed = rI | (gI << 8) | (bI << 16);

            if (hasAlpha)
            {
                Vector128<float> a = ColorRestClamp01(Vector128.LoadUnsafe(ref alphaRef, fi), vZero, vOne) * v255;
                Vector128<int> aI = ColorRestConvertToInt32Round(a);
                if (trackNonOpaque && !Vector128.EqualsAll(aI, v255I))
                    nonOpaque = true;
                packed |= aI << 24;
            }
            else
            {
                packed |= vOpaqueA;
            }

            packed.AsByte().StoreUnsafe(ref rgbaRef, fi * 4);
        }

        hasNonOpaqueAlpha = nonOpaque;
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ColorRestCbrtAndAddVector128(Vector128<float> x, Vector128<float> addend)
    {
        Vector128<uint> uBits = x.AsUInt32();
        Vector128<int> div3;
        if (Sse2.IsSupported)
        {
            Vector128<uint> vMagic = Vector128.Create(0x55555556u);
            Vector128<ulong> even64 = Sse2.Multiply(uBits, vMagic);
            Vector128<ulong> odd64 = Sse2.Multiply(Sse2.ShiftRightLogical128BitLane(uBits, 4), vMagic);
            if (Sse41.IsSupported)
            {
                div3 = Sse41.Blend(Sse2.ShiftRightLogical(even64, 32).AsSingle(), odd64.AsSingle(), 0b1010).AsInt32();
            }
            else
            {
                Vector128<float> hiInter = Sse.Shuffle(even64.AsSingle(), odd64.AsSingle(), 0xDD);
                div3 = Sse.Shuffle(hiInter, hiInter, 0xD8).AsInt32();
            }
        }
        else
        {
            Vector128<ulong> vMagic64 = Vector128.Create(0x55555556UL);
            Vector128<ulong> lo = (Vector128.WidenLower(uBits) * vMagic64) >>> 32;
            Vector128<ulong> hi = (Vector128.WidenUpper(uBits) * vMagic64) >>> 32;
            div3 = Vector128.Narrow(lo, hi).AsInt32();
        }

        Vector128<float> r = (Vector128.Create(0x54a21d2a) - div3).AsSingle();
        Vector128<float> negThirdX = x * Vector128.Create(-1.0f / 3.0f);
        Vector128<float> vFourThirds = Vector128.Create(4.0f / 3.0f);

        Vector128<float> r2 = r * r;
        r *= Vector128.MultiplyAddEstimate(negThirdX, r2 * r, vFourThirds);
        r2 = r * r;
        r *= Vector128.MultiplyAddEstimate(negThirdX, r2 * r, vFourThirds);
        r2 = r * r;
        r *= Vector128.MultiplyAddEstimate(negThirdX, r2 * r, vFourThirds);

        return Vector128.MultiplyAddEstimate(x * r, r, addend);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ColorRestTfSrgbVector128(Vector128<float> x)
    {
        Vector128<float> s = Vector128.Sqrt(x);
        Vector128<float> yp = JxlFastMath.Fma128Exact(Vector128.Create(7.352629620e-01f), s, Vector128.Create(1.474205315e+00f));
        yp = JxlFastMath.Fma128Exact(yp, s, Vector128.Create(3.903842876e-01f));
        yp = JxlFastMath.Fma128Exact(yp, s, Vector128.Create(5.287254571e-03f));
        yp = JxlFastMath.Fma128Exact(yp, s, Vector128.Create(-5.135152395e-04f));

        Vector128<float> yq = JxlFastMath.Fma128Exact(Vector128.Create(2.424867759e-02f), s, Vector128.Create(9.258482155e-01f));
        yq = JxlFastMath.Fma128Exact(yq, s, Vector128.Create(1.340816930e+00f));
        yq = JxlFastMath.Fma128Exact(yq, s, Vector128.Create(3.036675394e-01f));
        yq = JxlFastMath.Fma128Exact(yq, s, Vector128.Create(1.004519624e-02f));

        Vector128<float> poly = yp / yq;
        Vector128<float> linear = x * Vector128.Create(12.92f);
        Vector128<float> mask = Vector128.GreaterThan(x, Vector128.Create(0.0031308f));
        return Vector128.ConditionalSelect(mask, poly, linear);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ColorRestClamp01(Vector128<float> x, Vector128<float> vZero, Vector128<float> vOne)
    {
        if (Sse.IsSupported)
            return Sse.Min(Sse.Max(x, vZero), vOne);
        Vector128<float> clamped = Vector128.Min(Vector128.Max(x, vZero), vOne);
        return Vector128.ConditionalSelect(Vector128.Equals(x, x), clamped, vZero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ColorRestMaxMinPos(Vector128<float> x, Vector128<float> vMinPos)
    {
        if (Sse.IsSupported)
            return Sse.Max(x, vMinPos);
        Vector128<float> m = Vector128.Max(x, vMinPos);
        return Vector128.ConditionalSelect(Vector128.Equals(x, x), m, vMinPos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ColorRestConvertToInt32Round(Vector128<float> v) =>
        Sse2.IsSupported ? Sse2.ConvertToVector128Int32(v) : Vector128.ConvertToInt32(Vector128.Round(v));
}

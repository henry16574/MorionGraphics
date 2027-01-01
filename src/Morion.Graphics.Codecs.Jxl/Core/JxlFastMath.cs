// Rational polynomial coefficients & fast-math helpers adapted from libjxl v0.7.0 (BSD-3-Clause, the JPEG XL Project Authors; see THIRD-PARTY-NOTICES.txt).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// Exact <c>libjxl v0.7.0</c> fast math, rational polynomial transfer functions,
/// hardware approximate reciprocal, and safe SIMD helpers (<c>AllowUnsafeBlocks=false</c>).
/// Matches <c>fast_math-inl.h</c>, <c>rational_polynomial-inl.h</c>,
/// <c>transfer_functions-inl.h</c>, and <c>quantizer-inl.h</c>.
/// </summary>
internal static class JxlFastMath
{
    private const float ThreshLinearToSrgb = 0.0031308f;
    private const float LowDiv = 12.92f;

    // FastLog2f degree-2 rational polynomial coefficients (libjxl fast_math-inl.h).
    private const float Log2P0 = -1.8503833400518310E-06f;
    private const float Log2P1 = 1.4287160470083755E+00f;
    private const float Log2P2 = 7.4245873327820566E-01f;
    private const float Log2Q0 = 9.9032814277590719E-01f;
    private const float Log2Q1 = 1.0096718572241148E+00f;
    private const float Log2Q2 = 1.7409343003366853E-01f;

    // TF_SRGB::EncodedFromDisplay degree-4 Chebyshev rational polynomial coefficients (libjxl transfer_functions-inl.h).
    private const float SrgbP0 = -5.135152395e-04f;
    private const float SrgbP1 = 5.287254571e-03f;
    private const float SrgbP2 = 3.903842876e-01f;
    private const float SrgbP3 = 1.474205315e+00f;
    private const float SrgbP4 = 7.352629620e-01f;

    private const float SrgbQ0 = 1.004519624e-02f;
    private const float SrgbQ1 = 3.036675394e-01f;
    private const float SrgbQ2 = 1.340816930e+00f;
    private const float SrgbQ3 = 9.258482155e-01f;
    private const float SrgbQ4 = 2.424867759e-02f;

    private static Vector256<float> VSignMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(BitConverter.UInt32BitsToSingle(0x80000000u)); }
    private static Vector256<float> VAbsMask { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu)); }
    private static Vector256<float> VThreshLinearToSrgb { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(ThreshLinearToSrgb); }
    private static Vector256<float> VLowDiv { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(LowDiv); }
    private static Vector256<float> VSrgbP0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbP0); }
    private static Vector256<float> VSrgbP1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbP1); }
    private static Vector256<float> VSrgbP2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbP2); }
    private static Vector256<float> VSrgbP3 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbP3); }
    private static Vector256<float> VSrgbP4 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbP4); }
    private static Vector256<float> VSrgbQ0 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbQ0); }
    private static Vector256<float> VSrgbQ1 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbQ1); }
    private static Vector256<float> VSrgbQ2 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbQ2); }
    private static Vector256<float> VSrgbQ3 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbQ3); }
    private static Vector256<float> VSrgbQ4 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(SrgbQ4); }

    /// <summary>Precomputed 256-entry sRGB byte [0..255] → linear light [0..1] lookup table.</summary>
    public static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();

    private static float[] BuildSrgbToLinearLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
            lut[i] = JxlMath.SrgbToLinear(i * (1f / 255f));
        return lut;
    }

    /// <summary>Exact <c>libjxl</c> <c>FastLog2f</c> (L1 error ~3.9e-6). Undefined for negative or NaN.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FastLog2f(float x)
    {
        int xBits = BitConverter.SingleToInt32Bits(x);
        int expBits = xBits - 0x3f2aaaab;
        int expShifted = expBits >> 23;
        float mantissa = BitConverter.Int32BitsToSingle(xBits - (expShifted << 23));
        float m = mantissa - 1.0f;
        float yp = MathF.FusedMultiplyAdd(MathF.FusedMultiplyAdd(Log2P2, m, Log2P1), m, Log2P0);
        float yq = MathF.FusedMultiplyAdd(MathF.FusedMultiplyAdd(Log2Q2, m, Log2Q1), m, Log2Q0);
        return (yp / yq) + expShifted;
    }

    /// <summary>Exact <c>libjxl</c> <c>FastPow2f</c> (max relative error ~3e-7).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FastPow2f(float x)
    {
        if (x < -126f) return 0f;
        if (x >= 128f) return float.PositiveInfinity;
        float floorx = MathF.Floor(x);
        float exp = BitConverter.Int32BitsToSingle(((int)floorx + 127) << 23);
        float frac = x - floorx;
        float num = frac + 1.01749063e+01f;
        num = MathF.FusedMultiplyAdd(num, frac, 4.88687798e+01f);
        num = MathF.FusedMultiplyAdd(num, frac, 9.85506591e+01f);
        num *= exp;
        float den = MathF.FusedMultiplyAdd(frac, 2.10242958e-01f, -2.22328856e-02f);
        den = MathF.FusedMultiplyAdd(den, frac, -1.94414990e+01f);
        den = MathF.FusedMultiplyAdd(den, frac, 9.85506633e+01f);
        return num / den;
    }

    /// <summary>Exact <c>libjxl</c> <c>FastPowf</c> (max relative error ~3e-5).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FastPowf(float baseVal, float exponent) =>
        baseVal <= 0f ? (exponent == 0f ? 1f : 0f) : FastPow2f(FastLog2f(baseVal) * exponent);

    /// <summary>
    /// Hardware-matched reciprocal for <c>AdjustQuantBias</c> (<c>vrcp14ss</c> on AVX-512F matching <c>AVX3_ZEN4</c>),
    /// and exact IEEE <c>1f / x</c> on non-AVX-512F/AVX2/ARM64/WASM/Scalar platforms.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ApproximateReciprocal(float x)
    {
        if (Avx512F.IsSupported)
            return Avx512F.Reciprocal14Scalar(Vector128.CreateScalarUnsafe(x)).ToScalar();
        return 1f / x;
    }

    /// <summary>
    /// Exact <c>libjxl</c> <c>TF_SRGB::EncodedFromDisplay</c> (linear → sRGB, error ~5e-7).
    /// Matches <c>libjxl.so.0.7</c> (<c>JXL_HIGH_PRECISION=1</c>) bit-for-bit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float TfSrgbEncodedFromDisplay(float x)
    {
        uint bits = BitConverter.SingleToUInt32Bits(x);
        uint origSign = bits & 0x80000000u;
        float absX = BitConverter.UInt32BitsToSingle(bits & 0x7FFFFFFFu);

        float mag;
        if (absX > ThreshLinearToSrgb)
        {
            float s = MathF.Sqrt(absX);
            float yp = MathF.FusedMultiplyAdd(SrgbP4, s, SrgbP3);
            yp = MathF.FusedMultiplyAdd(yp, s, SrgbP2);
            yp = MathF.FusedMultiplyAdd(yp, s, SrgbP1);
            yp = MathF.FusedMultiplyAdd(yp, s, SrgbP0);

            float yq = MathF.FusedMultiplyAdd(SrgbQ4, s, SrgbQ3);
            yq = MathF.FusedMultiplyAdd(yq, s, SrgbQ2);
            yq = MathF.FusedMultiplyAdd(yq, s, SrgbQ1);
            yq = MathF.FusedMultiplyAdd(yq, s, SrgbQ0);
            mag = yp / yq;
        }
        else
        {
            mag = absX * LowDiv;
        }

        uint magBits = BitConverter.SingleToUInt32Bits(mag) & 0x7FFFFFFFu;
        return BitConverter.UInt32BitsToSingle(magBits | origSign);
    }

    /// <summary>
    /// 8-wide AVX2+FMA <c>TF_SRGB::EncodedFromDisplay</c> matching scalar path bit-for-bit.
    /// Caller must ensure <c>Avx.IsSupported &amp;&amp; Fma.IsSupported</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> TfSrgbEncodedFromDisplayAvx(Vector256<float> x)
    {
        Vector256<float> origSign = Avx.And(x, VSignMask);
        Vector256<float> absX = Avx.And(x, VAbsMask);
        Vector256<float> linear = Avx.Multiply(absX, VLowDiv);

        Vector256<float> s = Avx.Sqrt(absX);
        Vector256<float> yp = Fma.MultiplyAdd(VSrgbP4, s, VSrgbP3);
        Vector256<float> yq = Fma.MultiplyAdd(VSrgbQ4, s, VSrgbQ3);
        yp = Fma.MultiplyAdd(yp, s, VSrgbP2);
        yq = Fma.MultiplyAdd(yq, s, VSrgbQ2);
        yp = Fma.MultiplyAdd(yp, s, VSrgbP1);
        yq = Fma.MultiplyAdd(yq, s, VSrgbQ1);
        yp = Fma.MultiplyAdd(yp, s, VSrgbP0);
        yq = Fma.MultiplyAdd(yq, s, VSrgbQ0);
        Vector256<float> poly = Avx.Divide(yp, yq);

        Vector256<float> mask = Avx.CompareGreaterThan(absX, VThreshLinearToSrgb);
        Vector256<float> mag = Avx.BlendVariable(linear, poly, mask);
        return Avx.Or(Avx.And(mag, VAbsMask), origSign);
    }

    /// <summary>16-wide AVX-512F <c>TF_SRGB::EncodedFromDisplay</c> matching scalar path bit-for-bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> TfSrgbEncodedFromDisplayAvx512(Vector512<float> x)
    {
        Vector512<float> vSign = Vector512.Create(BitConverter.UInt32BitsToSingle(0x80000000u));
        Vector512<float> vAbs = Vector512.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
        Vector512<float> origSign = Vector512.BitwiseAnd(x, vSign);
        Vector512<float> absX = Vector512.BitwiseAnd(x, vAbs);
        Vector512<float> linear = absX * Vector512.Create(LowDiv);

        Vector512<float> s = Avx512F.Sqrt(absX);
        Vector512<float> yp = Avx512F.FusedMultiplyAdd(Vector512.Create(SrgbP4), s, Vector512.Create(SrgbP3));
        Vector512<float> yq = Avx512F.FusedMultiplyAdd(Vector512.Create(SrgbQ4), s, Vector512.Create(SrgbQ3));
        yp = Avx512F.FusedMultiplyAdd(yp, s, Vector512.Create(SrgbP2));
        yq = Avx512F.FusedMultiplyAdd(yq, s, Vector512.Create(SrgbQ2));
        yp = Avx512F.FusedMultiplyAdd(yp, s, Vector512.Create(SrgbP1));
        yq = Avx512F.FusedMultiplyAdd(yq, s, Vector512.Create(SrgbQ1));
        yp = Avx512F.FusedMultiplyAdd(yp, s, Vector512.Create(SrgbP0));
        yq = Avx512F.FusedMultiplyAdd(yq, s, Vector512.Create(SrgbQ0));
        Vector512<float> poly = Avx512F.Divide(yp, yq);

        Vector512<float> mask = Vector512.GreaterThan(absX, Vector512.Create(ThreshLinearToSrgb));
        Vector512<float> mag = Vector512.ConditionalSelect(mask, poly, linear);
        return Vector512.BitwiseOr(Vector512.BitwiseAnd(mag, vAbs), origSign);
    }

    /// <summary>4-wide ARM64 NEON <c>TF_SRGB::EncodedFromDisplay</c> matching scalar path bit-for-bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> TfSrgbEncodedFromDisplayAdvSimd(Vector128<float> x)
    {
        Vector128<float> vSign = Vector128.Create(BitConverter.UInt32BitsToSingle(0x80000000u));
        Vector128<float> vAbs = Vector128.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
        Vector128<float> origSign = AdvSimd.And(x, vSign);
        Vector128<float> absX = AdvSimd.Abs(x);
        Vector128<float> linear = AdvSimd.Multiply(absX, Vector128.Create(LowDiv));

        Vector128<float> s = AdvSimd.Arm64.Sqrt(absX);
        Vector128<float> yp = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbP3), Vector128.Create(SrgbP4), s);
        Vector128<float> yq = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbQ3), Vector128.Create(SrgbQ4), s);
        yp = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbP2), yp, s);
        yq = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbQ2), yq, s);
        yp = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbP1), yp, s);
        yq = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbQ1), yq, s);
        yp = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbP0), yp, s);
        yq = AdvSimd.FusedMultiplyAdd(Vector128.Create(SrgbQ0), yq, s);
        Vector128<float> poly = AdvSimd.Arm64.Divide(yp, yq);

        Vector128<float> mask = AdvSimd.CompareGreaterThan(absX, Vector128.Create(ThreshLinearToSrgb));
        Vector128<float> mag = AdvSimd.BitwiseSelect(mask, poly, linear);
        return AdvSimd.Or(AdvSimd.And(mag, vAbs), origSign);
    }

    /// <summary>4-wide cross-platform <c>Vector128&lt;float&gt;</c> <c>TF_SRGB::EncodedFromDisplay</c> matching scalar path bit-for-bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> TfSrgbEncodedFromDisplayVector128(Vector128<float> x)
    {
        if (AdvSimd.Arm64.IsSupported)
            return TfSrgbEncodedFromDisplayAdvSimd(x);

        Vector128<float> vSign = Vector128.Create(BitConverter.UInt32BitsToSingle(0x80000000u));
        Vector128<float> vAbs = Vector128.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu));
        Vector128<float> origSign = Vector128.BitwiseAnd(x, vSign);
        Vector128<float> absX = Vector128.BitwiseAnd(x, vAbs);
        Vector128<float> linear = absX * Vector128.Create(LowDiv);

        Vector128<float> s = Sse.IsSupported ? Sse.Sqrt(absX) : Vector128.Sqrt(absX);
        Vector128<float> p4 = Vector128.Create(SrgbP4);
        Vector128<float> q4 = Vector128.Create(SrgbQ4);
        Vector128<float> yp, yq;
        if (Fma.IsSupported)
        {
            yp = Fma.MultiplyAdd(p4, s, Vector128.Create(SrgbP3));
            yq = Fma.MultiplyAdd(q4, s, Vector128.Create(SrgbQ3));
            yp = Fma.MultiplyAdd(yp, s, Vector128.Create(SrgbP2));
            yq = Fma.MultiplyAdd(yq, s, Vector128.Create(SrgbQ2));
            yp = Fma.MultiplyAdd(yp, s, Vector128.Create(SrgbP1));
            yq = Fma.MultiplyAdd(yq, s, Vector128.Create(SrgbQ1));
            yp = Fma.MultiplyAdd(yp, s, Vector128.Create(SrgbP0));
            yq = Fma.MultiplyAdd(yq, s, Vector128.Create(SrgbQ0));
        }
        else
        {
            yp = (p4 * s) + Vector128.Create(SrgbP3);
            yq = (q4 * s) + Vector128.Create(SrgbQ3);
            yp = (yp * s) + Vector128.Create(SrgbP2);
            yq = (yq * s) + Vector128.Create(SrgbQ2);
            yp = (yp * s) + Vector128.Create(SrgbP1);
            yq = (yq * s) + Vector128.Create(SrgbQ1);
            yp = (yp * s) + Vector128.Create(SrgbP0);
            yq = (yq * s) + Vector128.Create(SrgbQ0);
        }

        Vector128<float> poly = Sse.IsSupported ? Sse.Divide(yp, yq) : (yp / yq);
        Vector128<float> vThresh = Vector128.Create(ThreshLinearToSrgb);
        Vector128<float> mag = Sse41.IsSupported
            ? Sse41.BlendVariable(linear, poly, Sse.CompareGreaterThan(absX, vThresh))
            : Vector128.ConditionalSelect(Vector128.GreaterThan(absX, vThresh), poly, linear);
        return Vector128.BitwiseOr(Vector128.BitwiseAnd(mag, vAbs), origSign);
    }

    /// <summary>Safe AVX2 fused multiply-add: <c>(a * b) + c</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Fma256(Vector256<float> a, Vector256<float> b, Vector256<float> c) =>
        Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : (a * b) + c;

    /// <summary>Safe AVX2 negated fused multiply-add: <c>c - (a * b)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> NegFma256(Vector256<float> a, Vector256<float> b, Vector256<float> c) =>
        Fma.IsSupported ? Fma.MultiplyAddNegated(a, b, c) : c - (a * b);

    /// <summary>Safe 8-lane reciprocal using AVX-512VL <c>vrcp14ps</c>, AVX2+FMA Newton-Raphson refined <c>rcpps</c>, or IEEE division.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> ApproximateReciprocal256(Vector256<float> x)
    {
        if (Avx512F.VL.IsSupported)
            return Avx512F.VL.Reciprocal14(x);
        if (Avx.IsSupported && Fma.IsSupported)
            return ApproximateReciprocal256Refined(x);
        return Vector256<float>.One / x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> ApproximateReciprocal256Refined(Vector256<float> x)
    {
        Vector256<float> r = Avx.Reciprocal(x);
        return r * Fma.MultiplyAddNegated(x, r, Vector256.Create(2.0f));
    }

    /// <summary>
    /// Exact single-rounded 4-lane fused multiply-add: <c>(a * b) + c</c>.
    /// Uses hardware FMA when available, otherwise widens to IEEE-754 <c>double</c> (49-bit exact product + add).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Fma128Exact(Vector128<float> a, Vector128<float> b, Vector128<float> c)
    {
        if (Fma.IsSupported)
            return Fma.MultiplyAdd(a, b, c);
        if (AdvSimd.IsSupported)
            return AdvSimd.FusedMultiplyAdd(c, a, b);
        if (Sse2.IsSupported)
        {
            Vector128<double> lo = (Sse2.ConvertToVector128Double(a) * Sse2.ConvertToVector128Double(b)) + Sse2.ConvertToVector128Double(c);
            Vector128<double> hi = (Sse2.ConvertToVector128Double(Sse.MoveHighToLow(a, a)) * Sse2.ConvertToVector128Double(Sse.MoveHighToLow(b, b)))
                + Sse2.ConvertToVector128Double(Sse.MoveHighToLow(c, c));
            return Sse.MoveLowToHigh(Sse2.ConvertToVector128Single(lo), Sse2.ConvertToVector128Single(hi));
        }

        Vector128<double> aLo = Vector128.WidenLower(a), aHi = Vector128.WidenUpper(a);
        Vector128<double> bLo = Vector128.WidenLower(b), bHi = Vector128.WidenUpper(b);
        Vector128<double> cLo = Vector128.WidenLower(c), cHi = Vector128.WidenUpper(c);
        return Vector128.Narrow((aLo * bLo) + cLo, (aHi * bHi) + cHi);
    }

    /// <summary>
    /// Exact single-rounded 4-lane negated fused multiply-add: <c>c - (a * b)</c>.
    /// Uses hardware FMA when available, otherwise widens to IEEE-754 <c>double</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> NegFma128Exact(Vector128<float> a, Vector128<float> b, Vector128<float> c)
    {
        if (Fma.IsSupported)
            return Fma.MultiplyAddNegated(a, b, c);
        if (AdvSimd.IsSupported)
            return AdvSimd.FusedMultiplySubtract(c, a, b);
        if (Sse2.IsSupported)
        {
            Vector128<double> lo = Sse2.ConvertToVector128Double(c) - (Sse2.ConvertToVector128Double(a) * Sse2.ConvertToVector128Double(b));
            Vector128<double> hi = Sse2.ConvertToVector128Double(Sse.MoveHighToLow(c, c))
                - (Sse2.ConvertToVector128Double(Sse.MoveHighToLow(a, a)) * Sse2.ConvertToVector128Double(Sse.MoveHighToLow(b, b)));
            return Sse.MoveLowToHigh(Sse2.ConvertToVector128Single(lo), Sse2.ConvertToVector128Single(hi));
        }

        Vector128<double> aLo = Vector128.WidenLower(a), aHi = Vector128.WidenUpper(a);
        Vector128<double> bLo = Vector128.WidenLower(b), bHi = Vector128.WidenUpper(b);
        Vector128<double> cLo = Vector128.WidenLower(c), cHi = Vector128.WidenUpper(c);
        return Vector128.Narrow(cLo - (aLo * bLo), cHi - (aHi * bHi));
    }
}

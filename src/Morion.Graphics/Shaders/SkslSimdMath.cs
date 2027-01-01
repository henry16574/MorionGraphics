using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Shaders;

/// <summary>
/// 純託管零 <c>unsafe</c> SIMD 向量數學核心（支援 <see cref="Vector512{T}"/> / <see cref="Vector256{T}"/> / <see cref="Vector128{T}"/>，
/// 提供 Cody-Waite <c>Sin</c>/<c>Cos</c>、多項式 <c>Exp</c>/<c>Log</c>/<c>Pow</c> 與跨平台 FMA）。
/// </summary>
internal static class SkslSimdMath
{
    // 3-part Cody-Waite constants: C1 (8 bits) and C2 (11 bits) yield exact products for |k| <= 8192 without FMA.
    private const float TwoOverPi = 0.63661977236758134308f;
    private const float PiOver2_1 = 1.5703125f;              // 0x3FC90000 (8 mantissa bits)
    private const float PiOver2_2 = 0.0004837513f;           // 0x39FDA000 (11 mantissa bits)
    private const float PiOver2_3 = 7.54979E-08f;            // 0x33A22169 (err = -1.78e-15 vs double)
    private const float InvPi = 0.31830988618379067154f;
    private const float Pi1 = 3.140625f;                     // 0x40490000 (8 mantissa bits)
    private const float Pi2 = 0.0009675026f;                 // 0x3A7DA000 (11 mantissa bits)
    private const float Pi3 = 1.509958E-07f;                 // 0x34222169 (err = -3.55e-15 vs double)
    // Remez/IRLS minimax degree-9 odd polynomial for sin(r) on [-pi/2, pi/2] (max error ~1.11e-7)
    private const float SinC3 = -0.166666567f;
    private const float SinC5 = 0.00833301712f;
    private const float SinC7 = -0.000198066147f;
    private const float SinC9 = 2.60005345e-6f;
    // Remez/IRLS minimax degree-10 even polynomial for cos(r) on [-pi/2, pi/2] (max error ~1.13e-7)
    private const float CosC2 = -0.5f;
    private const float CosC4 = 0.0416666418f;
    private const float CosC6 = -0.00138884026f;
    private const float CosC8 = 2.47618609e-5f;
    private const float CosC10 = -2.60766825e-7f;
    private const float Log2E = 1.44269504088896340736f;
    private const float Ln2Hi = 0.693145751953125f;
    private const float Ln2Lo = 1.428606765330187045e-6f;
    private const float Sqrt2 = 1.4142135623730950488f;

    #region Vector128 (SSE2 / ARM64 AdvSimd / portable)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Fma128(Vector128<float> a, Vector128<float> b, Vector128<float> c)
    {
        if (Fma.IsSupported) return Fma.MultiplyAdd(a, b, c);
        if (AdvSimd.IsSupported) return AdvSimd.FusedMultiplyAdd(c, a, b);
        return (a * b) + c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Floor128(Vector128<float> x)
    {
        if (Sse41.IsSupported) return Sse41.Floor(x);
        if (AdvSimd.IsSupported) return AdvSimd.RoundToNegativeInfinity(x);
        return Vector128.Floor(x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Ceil128(Vector128<float> x)
    {
        if (Sse41.IsSupported) return Sse41.Ceiling(x);
        if (AdvSimd.IsSupported) return AdvSimd.RoundToPositiveInfinity(x);
        return Vector128.Ceiling(x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Round128(Vector128<float> x)
    {
        if (Sse41.IsSupported) return Sse41.RoundToNearestInteger(x);
        if (AdvSimd.IsSupported) return AdvSimd.RoundToNearest(x);
        return Vector128.Round(x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Sin128(Vector128<float> x)
    {
        Vector128<float> kf = Round128(x * InvPi);
        Vector128<int> k = Vector128.ConvertToInt32(kf);
        Vector128<float> r = Fma128(-kf, Vector128.Create(Pi3), Fma128(-kf, Vector128.Create(Pi2), Fma128(-kf, Vector128.Create(Pi1), x)));
        Vector128<float> r2 = r * r;
        Vector128<float> r3 = r2 * r;
        Vector128<float> p = Fma128(r2, Vector128.Create(SinC9), Vector128.Create(SinC7));
        p = Fma128(p, r2, Vector128.Create(SinC5));
        p = Fma128(p, r2, Vector128.Create(SinC3));
        Vector128<float> s = Fma128(p, r3, r);
        Vector128<float> sign = Vector128.ShiftLeft(k, 31).AsSingle();
        return Vector128.Xor(s, sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Cos128(Vector128<float> x)
    {
        Vector128<float> kf = Round128(x * InvPi);
        Vector128<int> k = Vector128.ConvertToInt32(kf);
        Vector128<float> r = Fma128(-kf, Vector128.Create(Pi3), Fma128(-kf, Vector128.Create(Pi2), Fma128(-kf, Vector128.Create(Pi1), x)));
        Vector128<float> r2 = r * r;
        Vector128<float> p = Fma128(r2, Vector128.Create(CosC10), Vector128.Create(CosC8));
        p = Fma128(p, r2, Vector128.Create(CosC6));
        p = Fma128(p, r2, Vector128.Create(CosC4));
        p = Fma128(p, r2, Vector128.Create(CosC2));
        Vector128<float> c = Fma128(p, r2, Vector128<float>.One);
        Vector128<float> sign = Vector128.ShiftLeft(k, 31).AsSingle();
        return Vector128.Xor(c, sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SinCos128(Vector128<float> x, out Vector128<float> sinVal, out Vector128<float> cosVal)
    {
        Vector128<float> qf = Round128(x * TwoOverPi);
        Vector128<int> q = Vector128.ConvertToInt32(qf);
        Vector128<float> r = Fma128(-qf, Vector128.Create(PiOver2_3), Fma128(-qf, Vector128.Create(PiOver2_2), Fma128(-qf, Vector128.Create(PiOver2_1), x)));
        Vector128<float> r2 = r * r;

        Vector128<float> sPoly = Fma128(r2, Vector128.Create(-1.9515295891e-4f), Vector128.Create(8.3321608736e-3f));
        sPoly = Fma128(sPoly, r2, Vector128.Create(-1.6666654611e-1f));
        sPoly = Fma128(sPoly * r2, r, r);

        Vector128<float> cPoly = Fma128(r2, Vector128.Create(2.4433157118e-5f), Vector128.Create(-1.3887316255e-3f));
        cPoly = Fma128(cPoly, r2, Vector128.Create(4.1666645683e-2f));
        cPoly = Fma128(cPoly * r2, r2, Fma128(r2, Vector128.Create(-0.5f), Vector128<float>.One));

        Vector128<int> qAnd1 = q & Vector128.Create(1);
        Vector128<int> qAnd2 = q & Vector128.Create(2);
        Vector128<float> useCosForSin = Vector128.Equals(qAnd1, Vector128.Create(1)).AsSingle();
        Vector128<float> sinSign = Vector128.ShiftLeft(qAnd2, 30).AsSingle();
        Vector128<float> cosSign = Vector128.ShiftLeft((q + Vector128.Create(1)) & Vector128.Create(2), 30).AsSingle();

        sinVal = Vector128.Xor(Vector128.ConditionalSelect(useCosForSin, cPoly, sPoly), sinSign);
        cosVal = Vector128.Xor(Vector128.ConditionalSelect(useCosForSin, sPoly, cPoly), cosSign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Exp128(Vector128<float> x)
    {
        Vector128<float> clamped = Vector128.Clamp(x, Vector128.Create(-87.336f), Vector128.Create(88.376f));
        Vector128<float> kf = Round128(clamped * Log2E);
        Vector128<float> r = Fma128(-kf, Vector128.Create(Ln2Lo), Fma128(-kf, Vector128.Create(Ln2Hi), clamped));

        Vector128<float> p = Fma128(r, Vector128.Create(1.9875691500e-4f), Vector128.Create(1.3981999507e-3f));
        p = Fma128(p, r, Vector128.Create(8.3334519073e-3f));
        p = Fma128(p, r, Vector128.Create(4.1665795894e-2f));
        p = Fma128(p, r, Vector128.Create(1.6666665459e-1f));
        p = Fma128(p, r, Vector128.Create(0.5f));
        p = Fma128(p * r, r, r + Vector128<float>.One);

        Vector128<int> k = Vector128.ConvertToInt32(kf);
        Vector128<float> pow2k = Vector128.ShiftLeft(k + Vector128.Create(127), 23).AsSingle();
        return p * pow2k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Log128(Vector128<float> x)
    {
        Vector128<float> cx = Vector128.Max(x, Vector128.Create(1e-20f));
        Vector128<int> ix = cx.AsInt32();
        Vector128<int> e = Vector128.ShiftRightArithmetic(ix, 23) - Vector128.Create(127);
        Vector128<float> m = Vector128.BitwiseOr(Vector128.BitwiseAnd(ix, Vector128.Create(0x007FFFFF)), Vector128.Create(0x3F800000)).AsSingle();

        Vector128<float> big = Vector128.GreaterThan(m, Vector128.Create(Sqrt2));
        m = Vector128.ConditionalSelect(big, m * 0.5f, m);
        e = Vector128.ConditionalSelect(big.AsInt32(), e + Vector128.Create(1), e);

        Vector128<float> f = m - Vector128<float>.One;
        Vector128<float> f2 = f * f;
        Vector128<float> p = Fma128(f, Vector128.Create(7.0376836292e-2f), Vector128.Create(-1.1514610310e-1f));
        p = Fma128(p, f, Vector128.Create(1.1676998740e-1f));
        p = Fma128(p, f, Vector128.Create(-1.2420140846e-1f));
        p = Fma128(p, f, Vector128.Create(1.4249322787e-1f));
        p = Fma128(p, f, Vector128.Create(-1.6668057665e-1f));
        p = Fma128(p, f, Vector128.Create(2.0000714765e-1f));
        p = Fma128(p, f, Vector128.Create(-2.4999993993e-1f));
        p = Fma128(p, f, Vector128.Create(3.3333331174e-1f));
        Vector128<float> lnM = Fma128(p * f2, f, Fma128(f2, Vector128.Create(-0.5f), f));

        Vector128<float> ef = Vector128.ConvertToSingle(e);
        return Fma128(ef, Vector128.Create(Ln2Hi), Fma128(ef, Vector128.Create(Ln2Lo), lnM));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Pow128(Vector128<float> a, Vector128<float> b)
    {
        Vector128<float> posMask = Vector128.GreaterThan(a, Vector128<float>.Zero);
        Vector128<float> zeroExp = Vector128.Equals(b, Vector128<float>.Zero);
        Vector128<float> res = Exp128(b * Log128(Vector128.Max(a, Vector128.Create(1e-20f))));
        res = Vector128.ConditionalSelect(posMask, res, Vector128<float>.Zero);
        return Vector128.ConditionalSelect(zeroExp, Vector128<float>.One, res);
    }

    #endregion

    #region Vector256 (AVX2 + FMA)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Fma256(Vector256<float> a, Vector256<float> b, Vector256<float> c) =>
        Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : (a * b) + c;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Floor256(Vector256<float> x) => Avx.Floor(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Ceil256(Vector256<float> x) => Avx.Ceiling(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Round256(Vector256<float> x) => Avx.RoundToNearestInteger(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Sin256(Vector256<float> x)
    {
        Vector256<float> kf = Avx.RoundToNearestInteger(x * InvPi);
        Vector256<int> k = Avx.ConvertToVector256Int32(kf);
        Vector256<float> r = Fma.MultiplyAddNegated(kf, Vector256.Create(Pi3), Fma.MultiplyAddNegated(kf, Vector256.Create(Pi2), Fma.MultiplyAddNegated(kf, Vector256.Create(Pi1), x)));
        Vector256<float> r2 = r * r;
        Vector256<float> r3 = r2 * r;
        Vector256<float> p = Fma.MultiplyAdd(r2, Vector256.Create(SinC9), Vector256.Create(SinC7));
        p = Fma.MultiplyAdd(p, r2, Vector256.Create(SinC5));
        p = Fma.MultiplyAdd(p, r2, Vector256.Create(SinC3));
        Vector256<float> s = Fma.MultiplyAdd(p, r3, r);
        Vector256<float> sign = Avx2.ShiftLeftLogical(k, 31).AsSingle();
        return Avx.Xor(s, sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Cos256(Vector256<float> x)
    {
        Vector256<float> kf = Avx.RoundToNearestInteger(x * InvPi);
        Vector256<int> k = Avx.ConvertToVector256Int32(kf);
        Vector256<float> r = Fma.MultiplyAddNegated(kf, Vector256.Create(Pi3), Fma.MultiplyAddNegated(kf, Vector256.Create(Pi2), Fma.MultiplyAddNegated(kf, Vector256.Create(Pi1), x)));
        Vector256<float> r2 = r * r;
        Vector256<float> p = Fma.MultiplyAdd(r2, Vector256.Create(CosC10), Vector256.Create(CosC8));
        p = Fma.MultiplyAdd(p, r2, Vector256.Create(CosC6));
        p = Fma.MultiplyAdd(p, r2, Vector256.Create(CosC4));
        p = Fma.MultiplyAdd(p, r2, Vector256.Create(CosC2));
        Vector256<float> c = Fma.MultiplyAdd(p, r2, Vector256<float>.One);
        Vector256<float> sign = Avx2.ShiftLeftLogical(k, 31).AsSingle();
        return Avx.Xor(c, sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SinCos256(Vector256<float> x, out Vector256<float> sinVal, out Vector256<float> cosVal)
    {
        Vector256<float> qf = Avx.RoundToNearestInteger(x * TwoOverPi);
        Vector256<int> q = Avx.ConvertToVector256Int32(qf);
        Vector256<float> r = Fma.MultiplyAddNegated(qf, Vector256.Create(PiOver2_3), Fma.MultiplyAddNegated(qf, Vector256.Create(PiOver2_2), Fma.MultiplyAddNegated(qf, Vector256.Create(PiOver2_1), x)));
        Vector256<float> r2 = r * r;

        Vector256<float> sPoly = Fma.MultiplyAdd(r2, Vector256.Create(-1.9515295891e-4f), Vector256.Create(8.3321608736e-3f));
        sPoly = Fma.MultiplyAdd(sPoly, r2, Vector256.Create(-1.6666654611e-1f));
        sPoly = Fma.MultiplyAdd(sPoly * r2, r, r);

        Vector256<float> cPoly = Fma.MultiplyAdd(r2, Vector256.Create(2.4433157118e-5f), Vector256.Create(-1.3887316255e-3f));
        cPoly = Fma.MultiplyAdd(cPoly, r2, Vector256.Create(4.1666645683e-2f));
        cPoly = Fma.MultiplyAdd(cPoly * r2, r2, Fma.MultiplyAddNegated(r2, Vector256.Create(0.5f), Vector256<float>.One));

        Vector256<int> one = Vector256.Create(1);
        Vector256<int> two = Vector256.Create(2);
        Vector256<float> useCosForSin = Avx2.CompareEqual(Avx2.And(q, one), one).AsSingle();
        Vector256<float> sinSign = Avx2.ShiftLeftLogical(Avx2.And(q, two), 30).AsSingle();
        Vector256<float> cosSign = Avx2.ShiftLeftLogical(Avx2.And(Avx2.Add(q, one), two), 30).AsSingle();

        sinVal = Avx.Xor(Avx.BlendVariable(sPoly, cPoly, useCosForSin), sinSign);
        cosVal = Avx.Xor(Avx.BlendVariable(cPoly, sPoly, useCosForSin), cosSign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Exp256(Vector256<float> x)
    {
        Vector256<float> clamped = Avx.Min(Vector256.Create(88.376f), Avx.Max(Vector256.Create(-87.336f), x));
        Vector256<float> kf = Avx.RoundToNearestInteger(clamped * Log2E);
        Vector256<float> r = Fma.MultiplyAddNegated(kf, Vector256.Create(Ln2Lo), Fma.MultiplyAddNegated(kf, Vector256.Create(Ln2Hi), clamped));

        Vector256<float> p = Fma.MultiplyAdd(r, Vector256.Create(1.9875691500e-4f), Vector256.Create(1.3981999507e-3f));
        p = Fma.MultiplyAdd(p, r, Vector256.Create(8.3334519073e-3f));
        p = Fma.MultiplyAdd(p, r, Vector256.Create(4.1665795894e-2f));
        p = Fma.MultiplyAdd(p, r, Vector256.Create(1.6666665459e-1f));
        p = Fma.MultiplyAdd(p, r, Vector256.Create(0.5f));
        p = Fma.MultiplyAdd(p * r, r, r + Vector256<float>.One);

        Vector256<int> k = Avx.ConvertToVector256Int32(kf);
        Vector256<float> pow2k = Avx2.ShiftLeftLogical(Avx2.Add(k, Vector256.Create(127)), 23).AsSingle();
        return p * pow2k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Log256(Vector256<float> x)
    {
        Vector256<float> cx = Avx.Max(x, Vector256.Create(1e-20f));
        Vector256<int> ix = cx.AsInt32();
        Vector256<int> e = Avx2.Subtract(Avx2.ShiftRightArithmetic(ix, 23), Vector256.Create(127));
        Vector256<float> m = Avx2.Or(Avx2.And(ix, Vector256.Create(0x007FFFFF)), Vector256.Create(0x3F800000)).AsSingle();

        Vector256<float> big = Avx.CompareGreaterThan(m, Vector256.Create(Sqrt2));
        m = Avx.BlendVariable(m, m * 0.5f, big);
        e = Avx2.Add(e, Avx2.And(big.AsInt32(), Vector256.Create(1)));

        Vector256<float> f = m - Vector256<float>.One;
        Vector256<float> f2 = f * f;
        Vector256<float> p = Fma.MultiplyAdd(f, Vector256.Create(7.0376836292e-2f), Vector256.Create(-1.1514610310e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(1.1676998740e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(-1.2420140846e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(1.4249322787e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(-1.6668057665e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(2.0000714765e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(-2.4999993993e-1f));
        p = Fma.MultiplyAdd(p, f, Vector256.Create(3.3333331174e-1f));
        Vector256<float> lnM = Fma.MultiplyAdd(p * f2, f, Fma.MultiplyAddNegated(f2, Vector256.Create(0.5f), f));

        Vector256<float> ef = Avx.ConvertToVector256Single(e);
        return Fma.MultiplyAdd(ef, Vector256.Create(Ln2Hi), Fma.MultiplyAdd(ef, Vector256.Create(Ln2Lo), lnM));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Pow256(Vector256<float> a, Vector256<float> b)
    {
        Vector256<float> posMask = Avx.CompareGreaterThan(a, Vector256<float>.Zero);
        Vector256<float> zeroExp = Avx.CompareEqual(b, Vector256<float>.Zero);
        Vector256<float> res = Exp256(b * Log256(Avx.Max(a, Vector256.Create(1e-20f))));
        res = Avx.And(res, posMask);
        return Avx.BlendVariable(res, Vector256<float>.One, zeroExp);
    }

    #endregion

    #region Vector512 (AVX-512F)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> Sin512(Vector512<float> x)
    {
        Vector512<float> kf = Avx512F.RoundScale(x * InvPi, 0x08);
        Vector512<int> k = Avx512F.ConvertToVector512Int32(kf);
        Vector512<float> r = Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Pi3), Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Pi2), Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Pi1), x)));
        Vector512<float> r2 = r * r;
        Vector512<float> r3 = r2 * r;
        Vector512<float> p = Avx512F.FusedMultiplyAdd(r2, Vector512.Create(SinC9), Vector512.Create(SinC7));
        p = Avx512F.FusedMultiplyAdd(p, r2, Vector512.Create(SinC5));
        p = Avx512F.FusedMultiplyAdd(p, r2, Vector512.Create(SinC3));
        Vector512<float> s = Avx512F.FusedMultiplyAdd(p, r3, r);
        Vector512<float> sign = Avx512F.ShiftLeftLogical(k, 31).AsSingle();
        return Vector512.Xor(s, sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> Cos512(Vector512<float> x)
    {
        Vector512<float> kf = Avx512F.RoundScale(x * InvPi, 0x08);
        Vector512<int> k = Avx512F.ConvertToVector512Int32(kf);
        Vector512<float> r = Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Pi3), Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Pi2), Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Pi1), x)));
        Vector512<float> r2 = r * r;
        Vector512<float> p = Avx512F.FusedMultiplyAdd(r2, Vector512.Create(CosC10), Vector512.Create(CosC8));
        p = Avx512F.FusedMultiplyAdd(p, r2, Vector512.Create(CosC6));
        p = Avx512F.FusedMultiplyAdd(p, r2, Vector512.Create(CosC4));
        p = Avx512F.FusedMultiplyAdd(p, r2, Vector512.Create(CosC2));
        Vector512<float> c = Avx512F.FusedMultiplyAdd(p, r2, Vector512<float>.One);
        Vector512<float> sign = Avx512F.ShiftLeftLogical(k, 31).AsSingle();
        return Vector512.Xor(c, sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SinCos512(Vector512<float> x, out Vector512<float> sinVal, out Vector512<float> cosVal)
    {
        Vector512<float> qf = Avx512F.RoundScale(x * TwoOverPi, 0x08);
        Vector512<int> q = Avx512F.ConvertToVector512Int32(qf);
        Vector512<float> r = Avx512F.FusedMultiplyAddNegated(qf, Vector512.Create(PiOver2_3), Avx512F.FusedMultiplyAddNegated(qf, Vector512.Create(PiOver2_2), Avx512F.FusedMultiplyAddNegated(qf, Vector512.Create(PiOver2_1), x)));
        Vector512<float> r2 = r * r;

        Vector512<float> sPoly = Avx512F.FusedMultiplyAdd(r2, Vector512.Create(-1.9515295891e-4f), Vector512.Create(8.3321608736e-3f));
        sPoly = Avx512F.FusedMultiplyAdd(sPoly, r2, Vector512.Create(-1.6666654611e-1f));
        sPoly = Avx512F.FusedMultiplyAdd(sPoly * r2, r, r);

        Vector512<float> cPoly = Avx512F.FusedMultiplyAdd(r2, Vector512.Create(2.4433157118e-5f), Vector512.Create(-1.3887316255e-3f));
        cPoly = Avx512F.FusedMultiplyAdd(cPoly, r2, Vector512.Create(4.1666645683e-2f));
        cPoly = Avx512F.FusedMultiplyAdd(cPoly * r2, r2, Avx512F.FusedMultiplyAddNegated(r2, Vector512.Create(0.5f), Vector512<float>.One));

        Vector512<int> one = Vector512.Create(1);
        Vector512<int> two = Vector512.Create(2);
        Vector512<float> useCosForSin = Vector512.Equals(Vector512.BitwiseAnd(q, one), one).AsSingle();
        Vector512<float> sinSign = Avx512F.ShiftLeftLogical(Vector512.BitwiseAnd(q, two), 30).AsSingle();
        Vector512<float> cosSign = Avx512F.ShiftLeftLogical(Vector512.BitwiseAnd(q + one, two), 30).AsSingle();

        sinVal = Vector512.Xor(Vector512.ConditionalSelect(useCosForSin, cPoly, sPoly), sinSign);
        cosVal = Vector512.Xor(Vector512.ConditionalSelect(useCosForSin, sPoly, cPoly), cosSign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> Exp512(Vector512<float> x)
    {
        Vector512<float> clamped = Avx512F.Min(Vector512.Create(88.376f), Avx512F.Max(Vector512.Create(-87.336f), x));
        Vector512<float> kf = Avx512F.RoundScale(clamped * Log2E, 0x08);
        Vector512<float> r = Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Ln2Lo), Avx512F.FusedMultiplyAddNegated(kf, Vector512.Create(Ln2Hi), clamped));

        Vector512<float> p = Avx512F.FusedMultiplyAdd(r, Vector512.Create(1.9875691500e-4f), Vector512.Create(1.3981999507e-3f));
        p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(8.3334519073e-3f));
        p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(4.1665795894e-2f));
        p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(1.6666665459e-1f));
        p = Avx512F.FusedMultiplyAdd(p, r, Vector512.Create(0.5f));
        p = Avx512F.FusedMultiplyAdd(p * r, r, r + Vector512<float>.One);

        Vector512<int> k = Avx512F.ConvertToVector512Int32(kf);
        Vector512<float> pow2k = Avx512F.ShiftLeftLogical(k + Vector512.Create(127), 23).AsSingle();
        return p * pow2k;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> Log512(Vector512<float> x)
    {
        Vector512<float> cx = Avx512F.Max(x, Vector512.Create(1e-20f));
        Vector512<int> ix = cx.AsInt32();
        Vector512<int> e = Avx512F.ShiftRightArithmetic(ix, 23) - Vector512.Create(127);
        Vector512<float> m = Vector512.BitwiseOr(Vector512.BitwiseAnd(ix, Vector512.Create(0x007FFFFF)), Vector512.Create(0x3F800000)).AsSingle();

        Vector512<float> big = Vector512.GreaterThan(m, Vector512.Create(Sqrt2));
        m = Vector512.ConditionalSelect(big, m * 0.5f, m);
        e = e + Vector512.BitwiseAnd(big.AsInt32(), Vector512.Create(1));

        Vector512<float> f = m - Vector512<float>.One;
        Vector512<float> f2 = f * f;
        Vector512<float> p = Avx512F.FusedMultiplyAdd(f, Vector512.Create(7.0376836292e-2f), Vector512.Create(-1.1514610310e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(1.1676998740e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(-1.2420140846e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(1.4249322787e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(-1.6668057665e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(2.0000714765e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(-2.4999993993e-1f));
        p = Avx512F.FusedMultiplyAdd(p, f, Vector512.Create(3.3333331174e-1f));
        Vector512<float> lnM = Avx512F.FusedMultiplyAdd(p * f2, f, Avx512F.FusedMultiplyAddNegated(f2, Vector512.Create(0.5f), f));

        Vector512<float> ef = Avx512F.ConvertToVector512Single(e);
        return Avx512F.FusedMultiplyAdd(ef, Vector512.Create(Ln2Hi), Avx512F.FusedMultiplyAdd(ef, Vector512.Create(Ln2Lo), lnM));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> Pow512(Vector512<float> a, Vector512<float> b)
    {
        Vector512<float> posMask = Vector512.GreaterThan(a, Vector512<float>.Zero);
        Vector512<float> zeroExp = Vector512.Equals(b, Vector512<float>.Zero);
        Vector512<float> res = Exp512(b * Log512(Avx512F.Max(a, Vector512.Create(1e-20f))));
        res = Vector512.BitwiseAnd(res, posMask);
        return Vector512.ConditionalSelect(zeroExp, Vector512<float>.One, res);
    }

    #endregion
}

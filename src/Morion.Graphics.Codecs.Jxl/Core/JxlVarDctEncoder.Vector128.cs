using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlVarDctEncoder
{
    private static void QuantizeAcNaturalAvx2(
        ReadOnlySpan<float> fwd0, ReadOnlySpan<float> fwd1, ReadOnlySpan<float> fwd2,
        float[] invDqX, float[] invDqY, float[] invDqB, float[] dqY,
        float quantScaleAc, float invQuantScale, float qScaleX, float qScaleB, int numCoeffs,
        Span<int> natX, Span<int> natY, Span<int> natB)
    {
        Vector256<float> vQs = Vector256.Create(quantScaleAc);
        Vector256<float> vInvQs = Vector256.Create(invQuantScale);
        Vector256<float> vQsX = Vector256.Create(qScaleX);
        Vector256<float> vQsB = Vector256.Create(qScaleB);
        Vector256<float> vBias0 = Vector256.Create(DefaultQuantBias[0]);
        Vector256<float> vBias1 = Vector256.Create(DefaultQuantBias[1]);
        Vector256<float> vBias2 = Vector256.Create(DefaultQuantBias[2]);
        Vector256<float> vBias3 = Vector256.Create(DefaultQuantBias[3]);
        Vector256<float> vHalf = Vector256.Create(0.5f);
        Vector256<float> vOneHalf = Vector256.Create(1.5f);
        Vector256<float> vOne = Vector256.Create(1f);
        Vector256<float> vAbsMask = Vector256.Create(0x7FFF_FFFF).AsSingle();
        Vector256<float> vSignMask = Vector256.Create(unchecked((int)0x8000_0000)).AsSingle();
        Vector256<float> vZero = Vector256<float>.Zero;

        ref float f0 = ref MemoryMarshal.GetReference(fwd0);
        ref float f1 = ref MemoryMarshal.GetReference(fwd1);
        ref float f2 = ref MemoryMarshal.GetReference(fwd2);
        ref float ixRef = ref MemoryMarshal.GetArrayDataReference(invDqX);
        ref float iyRef = ref MemoryMarshal.GetArrayDataReference(invDqY);
        ref float ibRef = ref MemoryMarshal.GetArrayDataReference(invDqB);
        ref float dyRef = ref MemoryMarshal.GetArrayDataReference(dqY);
        ref int ox = ref MemoryMarshal.GetReference(natX);
        ref int oy = ref MemoryMarshal.GetReference(natY);
        ref int ob = ref MemoryMarshal.GetReference(natB);

        for (int i = 0; i < numCoeffs; i += 8)
        {
            nuint o = (nuint)i;
            Vector256<float> s1 = Vector256.LoadUnsafe(ref f1, o) * vQs * Vector256.LoadUnsafe(ref iyRef, o);
            Vector256<float> vyF = QuantizeAcVec256(s1, vBias1, vBias3, vHalf, vOneHalf, vOne, vAbsMask, vSignMask, vZero);
            Vector256<int> vyI = Avx.ConvertToVector256Int32(vyF);
            vyI.StoreUnsafe(ref oy, o);

            Vector256<float> adjY = AdjustQuantBiasVec256(vyF, vBias1, vBias3, vOne, vAbsMask, vSignMask, vZero);
            Vector256<float> yRec = adjY * Vector256.LoadUnsafe(ref dyRef, o) * vInvQs;

            Vector256<float> s0 = Vector256.LoadUnsafe(ref f0, o) * vQsX * Vector256.LoadUnsafe(ref ixRef, o);
            Avx.ConvertToVector256Int32(QuantizeAcVec256(s0, vBias0, vBias3, vHalf, vOneHalf, vOne, vAbsMask, vSignMask, vZero)).StoreUnsafe(ref ox, o);

            Vector256<float> s2 = (Vector256.LoadUnsafe(ref f2, o) - yRec) * vQsB * Vector256.LoadUnsafe(ref ibRef, o);
            Avx.ConvertToVector256Int32(QuantizeAcVec256(s2, vBias2, vBias3, vHalf, vOneHalf, vOne, vAbsMask, vSignMask, vZero)).StoreUnsafe(ref ob, o);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> QuantizeAcVec256(
        Vector256<float> val, Vector256<float> bias, Vector256<float> bias3,
        Vector256<float> vHalf, Vector256<float> vOneHalf, Vector256<float> vOne,
        Vector256<float> vAbsMask, Vector256<float> vSignMask, Vector256<float> vZero)
    {
        Vector256<float> a = Avx.And(val, vAbsMask);
        Vector256<float> zeroMask = Avx.CompareLessThan(a, vHalf * bias);
        Vector256<float> geMask = Avx.CompareGreaterThanOrEqual(a, vOneHalf);
        Vector256<float> safeA = Avx.Max(a, vOneHalf);
        Vector256<float> rcpA = Avx512F.VL.IsSupported ? Avx512F.VL.Reciprocal14(safeA) : (vOne / safeA);
        Vector256<float> adj = Avx.BlendVariable(vOne - bias, bias3 * rcpA, geMask);
        Vector256<float> mag = Avx.Max(vOne, Avx.RoundToNearestInteger(a + adj));
        Vector256<float> signed = Avx.Or(mag, Avx.And(val, vSignMask));
        return Avx.BlendVariable(signed, vZero, zeroMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> AdjustQuantBiasVec256(
        Vector256<float> q, Vector256<float> bias, Vector256<float> bias3,
        Vector256<float> vOne, Vector256<float> vAbsMask, Vector256<float> vSignMask, Vector256<float> vZero)
    {
        Vector256<float> absQ = Avx.And(q, vAbsMask);
        Vector256<float> signQ = Avx.And(q, vSignMask);
        Vector256<float> isZero = Avx.CompareEqual(absQ, vZero);
        Vector256<float> isOne = Avx.CompareEqual(absQ, vOne);
        Vector256<float> safeAbs = Avx.Max(absQ, vOne);
        Vector256<float> rcp = Avx512F.VL.IsSupported ? Avx512F.VL.Reciprocal14(safeAbs) : (vOne / safeAbs);
        Vector256<float> gen = Fma.MultiplyAddNegated(bias3, rcp, absQ);
        Vector256<float> mag = Avx.BlendVariable(gen, bias, isOne);
        mag = Avx.BlendVariable(mag, vZero, isZero);
        return Avx.Or(mag, signQ);
    }

    // ──────────────────────── Cross-Platform Vector128<T> Kernels ────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void QuantizeAcNaturalVector128(
        ReadOnlySpan<float> fwd0, ReadOnlySpan<float> fwd1, ReadOnlySpan<float> fwd2,
        float[] invDqX, float[] invDqY, float[] invDqB, float[] dqY,
        float quantScaleAc, float invQuantScale, float qScaleX, float qScaleB, int numCoeffs,
        Span<int> natX, Span<int> natY, Span<int> natB)
    {
        if (numCoeffs <= 0 ||
            fwd0.Length < numCoeffs || fwd1.Length < numCoeffs || fwd2.Length < numCoeffs ||
            invDqX.Length < numCoeffs || invDqY.Length < numCoeffs || invDqB.Length < numCoeffs || dqY.Length < numCoeffs ||
            natX.Length < numCoeffs || natY.Length < numCoeffs || natB.Length < numCoeffs)
        {
            return;
        }

        Vector128<float> vQs = Vector128.Create(quantScaleAc);
        Vector128<float> vInvQs = Vector128.Create(invQuantScale);
        Vector128<float> vQsX = Vector128.Create(qScaleX);
        Vector128<float> vQsB = Vector128.Create(qScaleB);
        Vector128<float> vBias0 = Vector128.Create(DefaultQuantBias[0]);
        Vector128<float> vBias1 = Vector128.Create(DefaultQuantBias[1]);
        Vector128<float> vBias2 = Vector128.Create(DefaultQuantBias[2]);
        Vector128<float> vBias3 = Vector128.Create(DefaultQuantBias[3]);
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> vOneHalf = Vector128.Create(1.5f);
        Vector128<float> vOne = Vector128.Create(1f);
        Vector128<float> vTwo = Vector128.Create(2f);
        Vector128<float> vAbsMask = Vector128.Create(0x7FFF_FFFF).AsSingle();
        Vector128<float> vSignMask = Vector128.Create(unchecked((int)0x8000_0000)).AsSingle();
        Vector128<float> vZero = Vector128<float>.Zero;

        ref float f0 = ref MemoryMarshal.GetReference(fwd0);
        ref float f1 = ref MemoryMarshal.GetReference(fwd1);
        ref float f2 = ref MemoryMarshal.GetReference(fwd2);
        ref float ixRef = ref MemoryMarshal.GetArrayDataReference(invDqX);
        ref float iyRef = ref MemoryMarshal.GetArrayDataReference(invDqY);
        ref float ibRef = ref MemoryMarshal.GetArrayDataReference(invDqB);
        ref float dyRef = ref MemoryMarshal.GetArrayDataReference(dqY);
        ref int ox = ref MemoryMarshal.GetReference(natX);
        ref int oy = ref MemoryMarshal.GetReference(natY);
        ref int ob = ref MemoryMarshal.GetReference(natB);

        int i = 0;
        for (; i + 4 <= numCoeffs; i += 4)
        {
            nuint o = (nuint)i;
            Vector128<float> s1 = Vector128.LoadUnsafe(ref f1, o) * vQs * Vector128.LoadUnsafe(ref iyRef, o);
            Vector128<float> vyF = QuantizeAcVec128(s1, vBias1, vBias3, vHalf, vOneHalf, vOne, vTwo, vAbsMask, vSignMask, vZero);
            Vector128.ConvertToInt32(vyF).StoreUnsafe(ref oy, o);

            Vector128<float> adjY = AdjustQuantBiasVec128(vyF, vBias1, vBias3, vOne, vTwo, vAbsMask, vSignMask, vZero);
            Vector128<float> yRec = adjY * Vector128.LoadUnsafe(ref dyRef, o) * vInvQs;

            Vector128<float> s0 = Vector128.LoadUnsafe(ref f0, o) * vQsX * Vector128.LoadUnsafe(ref ixRef, o);
            Vector128.ConvertToInt32(QuantizeAcVec128(s0, vBias0, vBias3, vHalf, vOneHalf, vOne, vTwo, vAbsMask, vSignMask, vZero)).StoreUnsafe(ref ox, o);

            Vector128<float> s2 = (Vector128.LoadUnsafe(ref f2, o) - yRec) * vQsB * Vector128.LoadUnsafe(ref ibRef, o);
            Vector128.ConvertToInt32(QuantizeAcVec128(s2, vBias2, vBias3, vHalf, vOneHalf, vOne, vTwo, vAbsMask, vSignMask, vZero)).StoreUnsafe(ref ob, o);
        }
        for (; i < numCoeffs; i++)
        {
            int vy = QuantizeAc(fwd1[i] * quantScaleAc * invDqY[i], 1);
            float yRec = AdjustQuantBias(vy, 1) * dqY[i] * invQuantScale;
            natY[i] = vy;
            natX[i] = QuantizeAc(fwd0[i] * qScaleX * invDqX[i], 0);
            natB[i] = QuantizeAc((fwd2[i] - yRec) * qScaleB * invDqB[i], 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> EncRcpNr128(Vector128<float> x, Vector128<float> vOne, Vector128<float> vTwo)
    {
        if (Sse.IsSupported)
        {
            Vector128<float> r = Sse.Reciprocal(x);
            return r * (vTwo - (x * r));
        }
        return vOne / x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> QuantizeAcVec128(
        Vector128<float> val, Vector128<float> bias, Vector128<float> bias3,
        Vector128<float> vHalf, Vector128<float> vOneHalf, Vector128<float> vOne, Vector128<float> vTwo,
        Vector128<float> vAbsMask, Vector128<float> vSignMask, Vector128<float> vZero)
    {
        Vector128<float> a = val & vAbsMask;
        Vector128<float> zeroMask = Vector128.LessThan(a, vHalf * bias);
        Vector128<float> geMask = Vector128.GreaterThanOrEqual(a, vOneHalf);
        Vector128<float> safeA = Vector128.Max(a, vOneHalf);
        Vector128<float> adj = Vector128.ConditionalSelect(geMask, bias3 * EncRcpNr128(safeA, vOne, vTwo), vOne - bias);
        Vector128<float> mag = Vector128.Max(vOne, Vector128.Round(a + adj));
        Vector128<float> signed = mag | (val & vSignMask);
        return Vector128.ConditionalSelect(zeroMask, vZero, signed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> AdjustQuantBiasVec128(
        Vector128<float> q, Vector128<float> bias, Vector128<float> bias3,
        Vector128<float> vOne, Vector128<float> vTwo,
        Vector128<float> vAbsMask, Vector128<float> vSignMask, Vector128<float> vZero)
    {
        Vector128<float> absQ = q & vAbsMask;
        Vector128<float> signQ = q & vSignMask;
        Vector128<float> isZero = Vector128.Equals(absQ, vZero);
        Vector128<float> isOne = Vector128.Equals(absQ, vOne);
        Vector128<float> safeAbs = Vector128.Max(absQ, vOne);
        Vector128<float> gen = absQ - (bias3 * EncRcpNr128(safeAbs, vOne, vTwo));
        Vector128<float> mag = Vector128.ConditionalSelect(isOne, bias, gen);
        mag = Vector128.ConditionalSelect(isZero, vZero, mag);
        return mag | signQ;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static float BlockVarianceVector128(float[] plane, int padW, int px0, int py0)
    {
        ref float pRef = ref MemoryMarshal.GetArrayDataReference(plane);
        Vector128<float> vSum = Vector128<float>.Zero;
        Vector128<float> vSumSq = Vector128<float>.Zero;
        for (int y = 0; y < 16; y++)
        {
            nuint row = (nuint)(((py0 + y) * padW) + px0);
            Vector128<float> a = Vector128.LoadUnsafe(ref pRef, row);
            Vector128<float> b = Vector128.LoadUnsafe(ref pRef, row + 4);
            Vector128<float> c = Vector128.LoadUnsafe(ref pRef, row + 8);
            Vector128<float> d = Vector128.LoadUnsafe(ref pRef, row + 12);
            vSum += (a + b) + (c + d);
            vSumSq += ((a * a) + (b * b)) + ((c * c) + (d * d));
        }
        float m = Vector128.Sum(vSum) * (1f / 256f);
        return (Vector128.Sum(vSumSq) * (1f / 256f)) - (m * m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int QuantizeAcScalarForTest(float val, int channel) => QuantizeAc(val, channel);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static float AdjustQuantBiasScalarForTest(int quant, int channel) => AdjustQuantBias(quant, channel);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static float BlockVarianceScalarForTest(float[] plane, int padW, int px0, int py0)
    {
        float sum = 0f, sumSq = 0f;
        for (int y = 0; y < 16; y++)
        {
            int row = (py0 + y) * padW;
            for (int x = 0; x < 16; x++)
            {
                float v = plane[row + px0 + x];
                sum += v;
                sumSq = MathF.FusedMultiplyAdd(v, v, sumSq);
            }
        }
        float mean = sum * (1f / 256f);
        return (sumSq * (1f / 256f)) - (mean * mean);
    }
}

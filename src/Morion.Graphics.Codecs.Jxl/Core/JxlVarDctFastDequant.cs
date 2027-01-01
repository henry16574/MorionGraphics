using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// High-speed SIMD (<see cref="Vector256{T}"/> + <c>FMA</c> + <c>AVX-512VL vrcp14ps</c>) VarDCT
/// dequantization, CfL, DC-only block fill, and tight non-LZ77 rANS/Prefix AC decoding kernels
/// (<c>AllowUnsafeBlocks=false</c>).
/// </summary>
internal static class JxlVarDctFastDequant
{
    /// <summary>
    /// Exact AVX2+FMA dequantization with <c>AdjustQuantBias</c> + CfL matching <c>dec_group.cc</c>
    /// associativity (<c>AdjustQuantBias * (dq * scale)</c>), with scalar fallback.
    /// </summary>
    public static void DequantizeAndCflBlock(
        int numCoeffs,
        ReadOnlySpan<int> q0, ReadOnlySpan<int> q1, ReadOnlySpan<int> q2,
        ReadOnlySpan<float> dqX, ReadOnlySpan<float> dqY, ReadOnlySpan<float> dqB,
        float scaleX, float scaleY, float scaleB,
        float yToX, float yToB,
        ReadOnlySpan<float> quantBiases,
        Span<float> out0, Span<float> out1, Span<float> out2)
    {
        float b0 = quantBiases[0], b1 = quantBiases[1], b2 = quantBiases[2], b3 = quantBiases[3];

        if (Avx512F.IsSupported && numCoeffs >= 16)
        {
            Vector512<float> vScaleX = Vector512.Create(scaleX);
            Vector512<float> vScaleY = Vector512.Create(scaleY);
            Vector512<float> vScaleB = Vector512.Create(scaleB);
            Vector512<float> vYToX = Vector512.Create(yToX);
            Vector512<float> vYToB = Vector512.Create(yToB);
            Vector512<float> vb0 = Vector512.Create(b0), vnb0 = Vector512.Create(-b0);
            Vector512<float> vb1 = Vector512.Create(b1), vnb1 = Vector512.Create(-b1);
            Vector512<float> vb2 = Vector512.Create(b2), vnb2 = Vector512.Create(-b2);
            Vector512<float> vb3 = Vector512.Create(b3);
            Vector512<int> viZero = Vector512<int>.Zero, viOne = Vector512.Create(1), viNegOne = Vector512.Create(-1);
            Vector512<float> vfZero = Vector512<float>.Zero;

            ref int q0Ref = ref MemoryMarshal.GetReference(q0);
            ref int q1Ref = ref MemoryMarshal.GetReference(q1);
            ref int q2Ref = ref MemoryMarshal.GetReference(q2);
            ref float dqXRef = ref MemoryMarshal.GetReference(dqX);
            ref float dqYRef = ref MemoryMarshal.GetReference(dqY);
            ref float dqBRef = ref MemoryMarshal.GetReference(dqB);
            ref float o0Ref = ref MemoryMarshal.GetReference(out0);
            ref float o1Ref = ref MemoryMarshal.GetReference(out1);
            ref float o2Ref = ref MemoryMarshal.GetReference(out2);

            int k = 0;
            for (; k + 16 <= numCoeffs; k += 16)
            {
                nuint off = (nuint)k;
                Vector512<float> adj0 = AdjustQuantBiasAvx512(Vector512.LoadUnsafe(ref q0Ref, off), vb0, vnb0, vb3, viZero, viOne, viNegOne, vfZero);
                Vector512<float> adj1 = AdjustQuantBiasAvx512(Vector512.LoadUnsafe(ref q1Ref, off), vb1, vnb1, vb3, viZero, viOne, viNegOne, vfZero);
                Vector512<float> adj2 = AdjustQuantBiasAvx512(Vector512.LoadUnsafe(ref q2Ref, off), vb2, vnb2, vb3, viZero, viOne, viNegOne, vfZero);

                Vector512<float> dX = adj0 * (Vector512.LoadUnsafe(ref dqXRef, off) * vScaleX);
                Vector512<float> dY = adj1 * (Vector512.LoadUnsafe(ref dqYRef, off) * vScaleY);
                Vector512<float> dB = adj2 * (Vector512.LoadUnsafe(ref dqBRef, off) * vScaleB);

                Avx512F.FusedMultiplyAdd(vYToX, dY, dX).StoreUnsafe(ref o0Ref, off);
                dY.StoreUnsafe(ref o1Ref, off);
                Avx512F.FusedMultiplyAdd(vYToB, dY, dB).StoreUnsafe(ref o2Ref, off);
            }
            for (; k < numCoeffs; k++)
            {
                float dX = AdjustQuantBiasScalar(q0[k], b0, b3) * (dqX[k] * scaleX);
                float dY = AdjustQuantBiasScalar(q1[k], b1, b3) * (dqY[k] * scaleY);
                float dB = AdjustQuantBiasScalar(q2[k], b2, b3) * (dqB[k] * scaleB);
                out0[k] = MathF.FusedMultiplyAdd(yToX, dY, dX);
                out1[k] = dY;
                out2[k] = MathF.FusedMultiplyAdd(yToB, dY, dB);
            }
            return;
        }

        if (Avx2.IsSupported && Fma.IsSupported && numCoeffs >= 8)
        {
            Vector256<float> vScaleX = Vector256.Create(scaleX);
            Vector256<float> vScaleY = Vector256.Create(scaleY);
            Vector256<float> vScaleB = Vector256.Create(scaleB);
            Vector256<float> vYToX = Vector256.Create(yToX);
            Vector256<float> vYToB = Vector256.Create(yToB);
            Vector256<float> vb0 = Vector256.Create(b0), vnb0 = Vector256.Create(-b0);
            Vector256<float> vb1 = Vector256.Create(b1), vnb1 = Vector256.Create(-b1);
            Vector256<float> vb2 = Vector256.Create(b2), vnb2 = Vector256.Create(-b2);
            Vector256<float> vb3 = Vector256.Create(b3);
            Vector256<int> viZero = Vector256<int>.Zero;
            Vector256<int> viOne = Vector256.Create(1);
            Vector256<int> viNegOne = Vector256.Create(-1);
            Vector256<float> vfZero = Vector256<float>.Zero;

            ref int q0Ref = ref MemoryMarshal.GetReference(q0);
            ref int q1Ref = ref MemoryMarshal.GetReference(q1);
            ref int q2Ref = ref MemoryMarshal.GetReference(q2);
            ref float dqXRef = ref MemoryMarshal.GetReference(dqX);
            ref float dqYRef = ref MemoryMarshal.GetReference(dqY);
            ref float dqBRef = ref MemoryMarshal.GetReference(dqB);
            ref float o0Ref = ref MemoryMarshal.GetReference(out0);
            ref float o1Ref = ref MemoryMarshal.GetReference(out1);
            ref float o2Ref = ref MemoryMarshal.GetReference(out2);

            int k = 0;
            for (; k + 8 <= numCoeffs; k += 8)
            {
                nuint off = (nuint)k;
                Vector256<int> iq0 = Vector256.LoadUnsafe(ref q0Ref, off);
                Vector256<int> iq1 = Vector256.LoadUnsafe(ref q1Ref, off);
                Vector256<int> iq2 = Vector256.LoadUnsafe(ref q2Ref, off);

                Vector256<float> adj0 = AdjustQuantBiasAvx(iq0, vb0, vnb0, vb3, viZero, viOne, viNegOne, vfZero);
                Vector256<float> adj1 = AdjustQuantBiasAvx(iq1, vb1, vnb1, vb3, viZero, viOne, viNegOne, vfZero);
                Vector256<float> adj2 = AdjustQuantBiasAvx(iq2, vb2, vnb2, vb3, viZero, viOne, viNegOne, vfZero);

                Vector256<float> dX = adj0 * (Vector256.LoadUnsafe(ref dqXRef, off) * vScaleX);
                Vector256<float> dY = adj1 * (Vector256.LoadUnsafe(ref dqYRef, off) * vScaleY);
                Vector256<float> dB = adj2 * (Vector256.LoadUnsafe(ref dqBRef, off) * vScaleB);

                Fma.MultiplyAdd(vYToX, dY, dX).StoreUnsafe(ref o0Ref, off);
                dY.StoreUnsafe(ref o1Ref, off);
                Fma.MultiplyAdd(vYToB, dY, dB).StoreUnsafe(ref o2Ref, off);
            }

            for (; k < numCoeffs; k++)
            {
                float dX = AdjustQuantBiasScalar(q0[k], b0, b3) * (dqX[k] * scaleX);
                float dY = AdjustQuantBiasScalar(q1[k], b1, b3) * (dqY[k] * scaleY);
                float dB = AdjustQuantBiasScalar(q2[k], b2, b3) * (dqB[k] * scaleB);
                out0[k] = MathF.FusedMultiplyAdd(yToX, dY, dX);
                out1[k] = dY;
                out2[k] = MathF.FusedMultiplyAdd(yToB, dY, dB);
            }
            return;
        }

        if (Vector128.IsHardwareAccelerated && numCoeffs >= 4)
        {
            DequantizeAndCflBlockVector128(
                numCoeffs, q0, q1, q2, dqX, dqY, dqB, scaleX, scaleY, scaleB, yToX, yToB, b0, b1, b2, b3, out0, out1, out2);
            return;
        }

        for (int k = 0; k < numCoeffs; k++)
        {
            float dX = AdjustQuantBiasScalar(q0[k], b0, b3) * (dqX[k] * scaleX);
            float dY = AdjustQuantBiasScalar(q1[k], b1, b3) * (dqY[k] * scaleY);
            float dB = AdjustQuantBiasScalar(q2[k], b2, b3) * (dqB[k] * scaleB);
            out0[k] = MathF.FusedMultiplyAdd(yToX, dY, dX);
            out1[k] = dY;
            out2[k] = MathF.FusedMultiplyAdd(yToB, dY, dB);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> AdjustQuantBiasAvx512(
        Vector512<int> qI,
        Vector512<float> vBiasC,
        Vector512<float> vNegBiasC,
        Vector512<float> vBias3,
        Vector512<int> viZero,
        Vector512<int> viOne,
        Vector512<int> viNegOne,
        Vector512<float> vfZero)
    {
        Vector512<float> qF = Avx512F.ConvertToVector512Single(qI);
        Vector512<float> rcp = Avx512F.Reciprocal14(qF);
        Vector512<float> res = Avx512F.FusedMultiplyAddNegated(vBias3, rcp, qF);
        res = Vector512.ConditionalSelect(Vector512.Equals(qI, viOne).AsSingle(), vBiasC, res);
        res = Vector512.ConditionalSelect(Vector512.Equals(qI, viNegOne).AsSingle(), vNegBiasC, res);
        return Vector512.ConditionalSelect(Vector512.Equals(qI, viZero).AsSingle(), vfZero, res);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> AdjustQuantBiasAvx(
        Vector256<int> qI,
        Vector256<float> vBiasC,
        Vector256<float> vNegBiasC,
        Vector256<float> vBias3,
        Vector256<int> viZero,
        Vector256<int> viOne,
        Vector256<int> viNegOne,
        Vector256<float> vfZero)
    {
        Vector256<float> qF = Avx.ConvertToVector256Single(qI);
        Vector256<float> rcp;
        if (Avx512F.VL.IsSupported)
        {
            rcp = Avx512F.VL.Reciprocal14(qF);
        }
        else if (Fma.IsSupported)
        {
            // One Newton-Raphson step refines 12-bit rcpps to ~24-bit IEEE precision without division latency.
            Vector256<float> r = Avx.Reciprocal(qF);
            rcp = r * Fma.MultiplyAddNegated(qF, r, Vector256.Create(2.0f));
        }
        else
        {
            rcp = Vector256<float>.One / qF;
        }
        Vector256<float> res = Fma.MultiplyAddNegated(vBias3, rcp, qF);
        res = Avx.BlendVariable(res, vBiasC, Avx2.CompareEqual(qI, viOne).AsSingle());
        res = Avx.BlendVariable(res, vNegBiasC, Avx2.CompareEqual(qI, viNegOne).AsSingle());
        return Avx.BlendVariable(res, vfZero, Avx2.CompareEqual(qI, viZero).AsSingle());
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void DequantizeAndCflBlockVector128(
        int numCoeffs,
        ReadOnlySpan<int> q0, ReadOnlySpan<int> q1, ReadOnlySpan<int> q2,
        ReadOnlySpan<float> dqX, ReadOnlySpan<float> dqY, ReadOnlySpan<float> dqB,
        float scaleX, float scaleY, float scaleB,
        float yToX, float yToB,
        float b0, float b1, float b2, float b3,
        Span<float> out0, Span<float> out1, Span<float> out2)
    {
        if (numCoeffs <= 0 ||
            q0.Length < numCoeffs || q1.Length < numCoeffs || q2.Length < numCoeffs ||
            dqX.Length < numCoeffs || dqY.Length < numCoeffs || dqB.Length < numCoeffs ||
            out0.Length < numCoeffs || out1.Length < numCoeffs || out2.Length < numCoeffs)
        {
            return;
        }

        Vector128<float> vScaleX = Vector128.Create(scaleX), vScaleY = Vector128.Create(scaleY), vScaleB = Vector128.Create(scaleB);
        Vector128<float> vYToX = Vector128.Create(yToX), vYToB = Vector128.Create(yToB);
        Vector128<float> vb0 = Vector128.Create(b0), vnb0 = Vector128.Create(-b0);
        Vector128<float> vb1 = Vector128.Create(b1), vnb1 = Vector128.Create(-b1);
        Vector128<float> vb2 = Vector128.Create(b2), vnb2 = Vector128.Create(-b2);
        Vector128<float> vb3 = Vector128.Create(b3);
        Vector128<int> viZero = Vector128<int>.Zero, viOne = Vector128.Create(1), viNegOne = Vector128.Create(-1);
        Vector128<float> vfZero = Vector128<float>.Zero, vfOne = Vector128.Create(1f);

        ref int q0Ref = ref MemoryMarshal.GetReference(q0), q1Ref = ref MemoryMarshal.GetReference(q1), q2Ref = ref MemoryMarshal.GetReference(q2);
        ref float dqXRef = ref MemoryMarshal.GetReference(dqX), dqYRef = ref MemoryMarshal.GetReference(dqY), dqBRef = ref MemoryMarshal.GetReference(dqB);
        ref float o0Ref = ref MemoryMarshal.GetReference(out0), o1Ref = ref MemoryMarshal.GetReference(out1), o2Ref = ref MemoryMarshal.GetReference(out2);

        int k = 0;
        for (; k + 4 <= numCoeffs; k += 4)
        {
            nuint off = (nuint)k;
            Vector128<float> adj0 = AdjustQuantBiasVector128(Vector128.LoadUnsafe(ref q0Ref, off), vb0, vnb0, vb3, viZero, viOne, viNegOne, vfZero, vfOne);
            Vector128<float> adj1 = AdjustQuantBiasVector128(Vector128.LoadUnsafe(ref q1Ref, off), vb1, vnb1, vb3, viZero, viOne, viNegOne, vfZero, vfOne);
            Vector128<float> adj2 = AdjustQuantBiasVector128(Vector128.LoadUnsafe(ref q2Ref, off), vb2, vnb2, vb3, viZero, viOne, viNegOne, vfZero, vfOne);

            Vector128<float> dX = adj0 * (Vector128.LoadUnsafe(ref dqXRef, off) * vScaleX);
            Vector128<float> dY = adj1 * (Vector128.LoadUnsafe(ref dqYRef, off) * vScaleY);
            Vector128<float> dB = adj2 * (Vector128.LoadUnsafe(ref dqBRef, off) * vScaleB);

            JxlFastMath.Fma128Exact(vYToX, dY, dX).StoreUnsafe(ref o0Ref, off);
            dY.StoreUnsafe(ref o1Ref, off);
            JxlFastMath.Fma128Exact(vYToB, dY, dB).StoreUnsafe(ref o2Ref, off);
        }
        for (; k < numCoeffs; k++)
        {
            float dX = AdjustQuantBiasScalar(q0[k], b0, b3) * (dqX[k] * scaleX);
            float dY = AdjustQuantBiasScalar(q1[k], b1, b3) * (dqY[k] * scaleY);
            float dB = AdjustQuantBiasScalar(q2[k], b2, b3) * (dqB[k] * scaleB);
            out0[k] = MathF.FusedMultiplyAdd(yToX, dY, dX);
            out1[k] = dY;
            out2[k] = MathF.FusedMultiplyAdd(yToB, dY, dB);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> AdjustQuantBiasVector128(
        Vector128<int> qI,
        Vector128<float> vBiasC,
        Vector128<float> vNegBiasC,
        Vector128<float> vBias3,
        Vector128<int> viZero,
        Vector128<int> viOne,
        Vector128<int> viNegOne,
        Vector128<float> vfZero,
        Vector128<float> vfOne)
    {
        Vector128<float> qF = Vector128.ConvertToSingle(qI);
        Vector128<int> isZero = Vector128.Equals(qI, viZero);
        Vector128<float> safeQ = Vector128.ConditionalSelect(isZero.AsSingle(), vfOne, qF);
        Vector128<float> rcp = Sse.IsSupported ? Sse.Divide(vfOne, safeQ) : (vfOne / safeQ);
        Vector128<float> res = JxlFastMath.NegFma128Exact(vBias3, rcp, qF);
        res = Vector128.ConditionalSelect(Vector128.Equals(qI, viOne).AsSingle(), vBiasC, res);
        res = Vector128.ConditionalSelect(Vector128.Equals(qI, viNegOne).AsSingle(), vNegBiasC, res);
        return Vector128.ConditionalSelect(isZero.AsSingle(), vfZero, res);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AdjustQuantBiasScalar(int quant, float biasC, float bias3)
    {
        if (quant == 0) return 0f;
        if (quant == 1) return biasC;
        if (quant == -1) return -biasC;
        float q = quant;
        return MathF.FusedMultiplyAdd(-bias3, JxlFastMath.ApproximateReciprocal(q), q);
    }

    /// <summary>Fills an 8×8 output tile with a constant DC value (for zero-AC <c>Dct8x8</c> blocks).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FillConstant8x8(float val, Span<float> dst, int dstStride)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> v = Vector256.Create(val);
            ref float dRef = ref MemoryMarshal.GetReference(dst);
            nuint s = (nuint)dstStride;
            v.StoreUnsafe(ref dRef, 0 * s);
            v.StoreUnsafe(ref dRef, 1 * s);
            v.StoreUnsafe(ref dRef, 2 * s);
            v.StoreUnsafe(ref dRef, 3 * s);
            v.StoreUnsafe(ref dRef, 4 * s);
            v.StoreUnsafe(ref dRef, 5 * s);
            v.StoreUnsafe(ref dRef, 6 * s);
            v.StoreUnsafe(ref dRef, 7 * s);
            return;
        }

        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> v = Vector128.Create(val);
            ref float dRef = ref MemoryMarshal.GetReference(dst);
            for (int y = 0; y < 8; y++)
            {
                nuint off = (nuint)(y * dstStride);
                v.StoreUnsafe(ref dRef, off);
                v.StoreUnsafe(ref dRef, off + 4);
            }
            return;
        }

        for (int y = 0; y < 8; y++)
            dst.Slice(y * dstStride, 8).Fill(val);
    }

    /// <summary>Tight non-LZ77 rANS AC coefficient decoder for one channel of one transform block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool DecodeBlockAcRans(
        JxlEntropyCode code,
        ref uint state,
        ref JxlBitReader br,
        int zOff,
        int covered,
        int numCoeffs,
        int log2Cov,
        int rem,
        int shift,
        int[] order,
        Span<int> dstQ)
    {
        int prev = rem > numCoeffs / 16 ? 0 : 1;
        int ctxLen = code.ContextCount;
        int ctxMax = ctxLen - 1;
        ref byte ctxMapRef = ref MemoryMarshal.GetArrayDataReference(code.ContextMap);
        ref JxlRansTable ransRef = ref MemoryMarshal.GetArrayDataReference(code.RansTables);
        ref JxlHybridUintConfig cfgRef = ref MemoryMarshal.GetArrayDataReference(code.UintConfigs);
        ref int orderRef = ref MemoryMarshal.GetArrayDataReference(order);
        ref int dstRef = ref MemoryMarshal.GetReference(dstQ);

        bool ctxSafe = (uint)(zOff + 458) <= (uint)ctxLen;
        if (ctxSafe)
        {
            for (int k = covered; k < numCoeffs && rem > 0; k++)
            {
                int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
                int cluster = Unsafe.Add(ref ctxMapRef, ctx);
                uint sym = (uint)Unsafe.Add(ref ransRef, cluster).ReadSymbol(ref state, ref br);
                uint tok = Unsafe.Add(ref cfgRef, cluster).ReadUint(sym, ref br);
                if (tok != 0)
                {
                    int qCoeff = JxlMath.UnpackSigned(tok);
                    Unsafe.Add(ref dstRef, Unsafe.Add(ref orderRef, k)) = shift == 0 ? qCoeff : (qCoeff << shift);
                    rem--;
                    prev = 1;
                }
                else
                {
                    prev = 0;
                }
            }
            return rem == 0;
        }

        for (int k = covered; k < numCoeffs && rem > 0; k++)
        {
            int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
            if ((uint)ctx >= (uint)ctxLen) ctx = ctxMax;
            int cluster = Unsafe.Add(ref ctxMapRef, ctx);
            uint sym = (uint)Unsafe.Add(ref ransRef, cluster).ReadSymbol(ref state, ref br);
            uint tok = Unsafe.Add(ref cfgRef, cluster).ReadUint(sym, ref br);
            if (tok != 0)
            {
                int qCoeff = JxlMath.UnpackSigned(tok);
                Unsafe.Add(ref dstRef, Unsafe.Add(ref orderRef, k)) = shift == 0 ? qCoeff : (qCoeff << shift);
                rem--;
                prev = 1;
            }
            else
            {
                prev = 0;
            }
        }
        return rem == 0;
    }

    /// <summary>Tight non-LZ77 Prefix (Huffman) AC coefficient decoder for one channel of one transform block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool DecodeBlockAcPrefix(
        JxlEntropyCode code,
        ref JxlBitReader br,
        int zOff,
        int covered,
        int numCoeffs,
        int log2Cov,
        int rem,
        int shift,
        int[] order,
        Span<int> dstQ)
    {
        int prev = rem > numCoeffs / 16 ? 0 : 1;
        int ctxLen = code.ContextCount;
        int ctxMax = ctxLen - 1;
        ref byte ctxMapRef = ref MemoryMarshal.GetArrayDataReference(code.ContextMap);
        ref JxlPrefixTable pfxRef = ref MemoryMarshal.GetArrayDataReference(code.PrefixTables);
        ref JxlHybridUintConfig cfgRef = ref MemoryMarshal.GetArrayDataReference(code.UintConfigs);
        ref int orderRef = ref MemoryMarshal.GetArrayDataReference(order);
        ref int dstRef = ref MemoryMarshal.GetReference(dstQ);

        bool ctxSafe = (uint)(zOff + 458) <= (uint)ctxLen;
        if (ctxSafe)
        {
            for (int k = covered; k < numCoeffs && rem > 0; k++)
            {
                int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
                int cluster = Unsafe.Add(ref ctxMapRef, ctx);
                uint sym = (uint)Unsafe.Add(ref pfxRef, cluster).ReadSymbol(ref br);
                uint tok = Unsafe.Add(ref cfgRef, cluster).ReadUint(sym, ref br);
                if (tok != 0)
                {
                    int qCoeff = JxlMath.UnpackSigned(tok);
                    Unsafe.Add(ref dstRef, Unsafe.Add(ref orderRef, k)) = shift == 0 ? qCoeff : (qCoeff << shift);
                    rem--;
                    prev = 1;
                }
                else
                {
                    prev = 0;
                }
            }
            return rem == 0;
        }

        for (int k = covered; k < numCoeffs && rem > 0; k++)
        {
            int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
            if ((uint)ctx >= (uint)ctxLen) ctx = ctxMax;
            int cluster = Unsafe.Add(ref ctxMapRef, ctx);
            uint sym = (uint)Unsafe.Add(ref pfxRef, cluster).ReadSymbol(ref br);
            uint tok = Unsafe.Add(ref cfgRef, cluster).ReadUint(sym, ref br);
            if (tok != 0)
            {
                int qCoeff = JxlMath.UnpackSigned(tok);
                Unsafe.Add(ref dstRef, Unsafe.Add(ref orderRef, k)) = shift == 0 ? qCoeff : (qCoeff << shift);
                rem--;
                prev = 1;
            }
            else
            {
                prev = 0;
            }
        }
        return rem == 0;
    }

    /// <summary>Tight non-LZ77 rANS AC coefficient decoder (accumulates with <c>+=</c> for multi-pass VarDCT).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool DecodeBlockAcRansAdd(
        JxlEntropyCode code,
        ref uint state,
        ref JxlBitReader br,
        int zOff,
        int covered,
        int numCoeffs,
        int log2Cov,
        int rem,
        int shift,
        int[] order,
        Span<int> dstQ)
    {
        int prev = rem > numCoeffs / 16 ? 0 : 1;
        int ctxLen = code.ContextCount;
        int ctxMax = ctxLen - 1;
        ref byte ctxMapRef = ref MemoryMarshal.GetArrayDataReference(code.ContextMap);
        ref JxlRansTable ransRef = ref MemoryMarshal.GetArrayDataReference(code.RansTables);
        ref JxlHybridUintConfig cfgRef = ref MemoryMarshal.GetArrayDataReference(code.UintConfigs);
        ref int orderRef = ref MemoryMarshal.GetArrayDataReference(order);
        ref int dstRef = ref MemoryMarshal.GetReference(dstQ);

        for (int k = covered; k < numCoeffs && rem > 0; k++)
        {
            int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
            if ((uint)ctx >= (uint)ctxLen) ctx = ctxMax;
            int cluster = Unsafe.Add(ref ctxMapRef, ctx);
            uint sym = (uint)Unsafe.Add(ref ransRef, cluster).ReadSymbol(ref state, ref br);
            uint tok = Unsafe.Add(ref cfgRef, cluster).ReadUint(sym, ref br);
            if (tok != 0)
            {
                int qCoeff = JxlMath.UnpackSigned(tok);
                Unsafe.Add(ref dstRef, Unsafe.Add(ref orderRef, k)) += shift == 0 ? qCoeff : (qCoeff << shift);
                rem--;
                prev = 1;
            }
            else
            {
                prev = 0;
            }
        }
        return rem == 0;
    }

    /// <summary>Tight non-LZ77 Prefix (Huffman) AC coefficient decoder (accumulates with <c>+=</c> for multi-pass VarDCT).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool DecodeBlockAcPrefixAdd(
        JxlEntropyCode code,
        ref JxlBitReader br,
        int zOff,
        int covered,
        int numCoeffs,
        int log2Cov,
        int rem,
        int shift,
        int[] order,
        Span<int> dstQ)
    {
        int prev = rem > numCoeffs / 16 ? 0 : 1;
        int ctxLen = code.ContextCount;
        int ctxMax = ctxLen - 1;
        ref byte ctxMapRef = ref MemoryMarshal.GetArrayDataReference(code.ContextMap);
        ref JxlPrefixTable pfxRef = ref MemoryMarshal.GetArrayDataReference(code.PrefixTables);
        ref JxlHybridUintConfig cfgRef = ref MemoryMarshal.GetArrayDataReference(code.UintConfigs);
        ref int orderRef = ref MemoryMarshal.GetArrayDataReference(order);
        ref int dstRef = ref MemoryMarshal.GetReference(dstQ);

        for (int k = covered; k < numCoeffs && rem > 0; k++)
        {
            int ctx = zOff + JxlBlockCtxMap.ZeroDensityContext(rem, k, covered, log2Cov, prev);
            if ((uint)ctx >= (uint)ctxLen) ctx = ctxMax;
            int cluster = Unsafe.Add(ref ctxMapRef, ctx);
            uint sym = (uint)Unsafe.Add(ref pfxRef, cluster).ReadSymbol(ref br);
            uint tok = Unsafe.Add(ref cfgRef, cluster).ReadUint(sym, ref br);
            if (tok != 0)
            {
                int qCoeff = JxlMath.UnpackSigned(tok);
                Unsafe.Add(ref dstRef, Unsafe.Add(ref orderRef, k)) += shift == 0 ? qCoeff : (qCoeff << shift);
                rem--;
                prev = 1;
            }
            else
            {
                prev = 0;
            }
        }
        return rem == 0;
    }
}

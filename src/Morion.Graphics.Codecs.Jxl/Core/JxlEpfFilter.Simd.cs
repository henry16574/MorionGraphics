using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlEpfFilter
{
    private static Vector512<float> VZero512 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512<float>.Zero; }
    private static Vector512<float> VOne512 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512<float>.One; }
    private static Vector512<float> VAbsMask512 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512.Create(BitConverter.UInt32BitsToSingle(0x7FFFFFFFu)); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePatch16Avx512(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        int[] linOffsets, int offsetCount, bool isEpf1,
        Vector512<float> vcs0, Vector512<float> vcs1, Vector512<float> vcs2,
        Vector512<float> vInvSigma)
    {
        nuint ui = (nuint)pIdx;
        Vector512<float> acc0 = Vector512.LoadUnsafe(ref p0Ref, ui);
        Vector512<float> acc1 = Vector512.LoadUnsafe(ref p1Ref, ui);
        Vector512<float> acc2 = Vector512.LoadUnsafe(ref p2Ref, ui);
        Vector512<float> wSum = VOne512;

        Vector512<float> r0c = acc0, r1c = acc1, r2c = acc2;
        nuint oT = (nuint)(pIdx - pw), oB = (nuint)(pIdx + pw), oL = (nuint)(pIdx - 1), oR = (nuint)(pIdx + 1);
        Vector512<float> r0t = Vector512.LoadUnsafe(ref p0Ref, oT);
        Vector512<float> r0b = Vector512.LoadUnsafe(ref p0Ref, oB);
        Vector512<float> r0l = Vector512.LoadUnsafe(ref p0Ref, oL);
        Vector512<float> r0r = Vector512.LoadUnsafe(ref p0Ref, oR);

        Vector512<float> r1t = Vector512.LoadUnsafe(ref p1Ref, oT);
        Vector512<float> r1b = Vector512.LoadUnsafe(ref p1Ref, oB);
        Vector512<float> r1l = Vector512.LoadUnsafe(ref p1Ref, oL);
        Vector512<float> r1r = Vector512.LoadUnsafe(ref p1Ref, oR);

        Vector512<float> r2t = Vector512.LoadUnsafe(ref p2Ref, oT);
        Vector512<float> r2b = Vector512.LoadUnsafe(ref p2Ref, oB);
        Vector512<float> r2l = Vector512.LoadUnsafe(ref p2Ref, oL);
        Vector512<float> r2r = Vector512.LoadUnsafe(ref p2Ref, oR);

        if (isEpf1)
        {
            AccumulatePatchTap16(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx - pw,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            AccumulatePatchTap16(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx - 1,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            AccumulatePatchTap16(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + 1,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            AccumulatePatchTap16(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + pw,
                r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        }
        else
        {
            for (int i = 0; i < offsetCount; i++)
            {
                AccumulatePatchTap16(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + linOffsets[i],
                    r0c, r0t, r0l, r0b, r0r, r1c, r1t, r1l, r1b, r1r, r2c, r2t, r2l, r2b, r2r,
                    vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
            }
        }

        Vector512<float> rW = Avx512F.Reciprocal14(wSum);
        Vector512<float> invW = rW * Avx512F.FusedMultiplyAddNegated(wSum, rW, Vector512.Create(2.0f));
        nuint di = (nuint)dIdx;
        (acc0 * invW).StoreUnsafe(ref d0Ref, di);
        (acc1 * invW).StoreUnsafe(ref d1Ref, di);
        (acc2 * invW).StoreUnsafe(ref d2Ref, di);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulatePatchTap16(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int nIdx,
        Vector512<float> r0c, Vector512<float> r0t, Vector512<float> r0l, Vector512<float> r0b, Vector512<float> r0r,
        Vector512<float> r1c, Vector512<float> r1t, Vector512<float> r1l, Vector512<float> r1b, Vector512<float> r1r,
        Vector512<float> r2c, Vector512<float> r2t, Vector512<float> r2l, Vector512<float> r2b, Vector512<float> r2r,
        Vector512<float> vcs0, Vector512<float> vcs1, Vector512<float> vcs2, Vector512<float> vInvSigma,
        ref Vector512<float> wSum, ref Vector512<float> acc0, ref Vector512<float> acc1, ref Vector512<float> acc2)
    {
        nuint ni = (nuint)nIdx;
        nuint nT = (nuint)(nIdx - pw), nB = (nuint)(nIdx + pw), nL = (nuint)(nIdx - 1), nR = (nuint)(nIdx + 1);

        Vector512<float> n0c = Vector512.LoadUnsafe(ref p0Ref, ni);
        Vector512<float> sad0 = Vector512.BitwiseAnd(r0c - n0c, VAbsMask512)
            + Vector512.BitwiseAnd(r0t - Vector512.LoadUnsafe(ref p0Ref, nT), VAbsMask512)
            + Vector512.BitwiseAnd(r0l - Vector512.LoadUnsafe(ref p0Ref, nL), VAbsMask512)
            + Vector512.BitwiseAnd(r0b - Vector512.LoadUnsafe(ref p0Ref, nB), VAbsMask512)
            + Vector512.BitwiseAnd(r0r - Vector512.LoadUnsafe(ref p0Ref, nR), VAbsMask512);

        Vector512<float> n1c = Vector512.LoadUnsafe(ref p1Ref, ni);
        Vector512<float> sad1 = Vector512.BitwiseAnd(r1c - n1c, VAbsMask512)
            + Vector512.BitwiseAnd(r1t - Vector512.LoadUnsafe(ref p1Ref, nT), VAbsMask512)
            + Vector512.BitwiseAnd(r1l - Vector512.LoadUnsafe(ref p1Ref, nL), VAbsMask512)
            + Vector512.BitwiseAnd(r1b - Vector512.LoadUnsafe(ref p1Ref, nB), VAbsMask512)
            + Vector512.BitwiseAnd(r1r - Vector512.LoadUnsafe(ref p1Ref, nR), VAbsMask512);

        Vector512<float> n2c = Vector512.LoadUnsafe(ref p2Ref, ni);
        Vector512<float> sad2 = Vector512.BitwiseAnd(r2c - n2c, VAbsMask512)
            + Vector512.BitwiseAnd(r2t - Vector512.LoadUnsafe(ref p2Ref, nT), VAbsMask512)
            + Vector512.BitwiseAnd(r2l - Vector512.LoadUnsafe(ref p2Ref, nL), VAbsMask512)
            + Vector512.BitwiseAnd(r2b - Vector512.LoadUnsafe(ref p2Ref, nB), VAbsMask512)
            + Vector512.BitwiseAnd(r2r - Vector512.LoadUnsafe(ref p2Ref, nR), VAbsMask512);

        Vector512<float> sad = Avx512F.FusedMultiplyAdd(sad2, vcs2, Avx512F.FusedMultiplyAdd(sad1, vcs1, sad0 * vcs0));
        Vector512<float> wt = Avx512F.Max(VZero512, Avx512F.FusedMultiplyAdd(sad, vInvSigma, VOne512));
        wSum += wt;
        acc0 = Avx512F.FusedMultiplyAdd(wt, n0c, acc0);
        acc1 = Avx512F.FusedMultiplyAdd(wt, n1c, acc1);
        acc2 = Avx512F.FusedMultiplyAdd(wt, n2c, acc2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePoint16Avx512(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        Vector512<float> vcs0, Vector512<float> vcs1, Vector512<float> vcs2,
        Vector512<float> vInvSigma)
    {
        nuint ui = (nuint)pIdx;
        Vector512<float> xcc = Vector512.LoadUnsafe(ref p0Ref, ui);
        Vector512<float> ycc = Vector512.LoadUnsafe(ref p1Ref, ui);
        Vector512<float> bcc = Vector512.LoadUnsafe(ref p2Ref, ui);
        Vector512<float> acc0 = xcc, acc1 = ycc, acc2 = bcc;
        Vector512<float> wSum = VOne512;

        AccumulatePointTap16(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap16(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap16(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap16(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, ref wSum, ref acc0, ref acc1, ref acc2);

        Vector512<float> rW = Avx512F.Reciprocal14(wSum);
        Vector512<float> invW = rW * Avx512F.FusedMultiplyAddNegated(wSum, rW, Vector512.Create(2.0f));
        nuint di = (nuint)dIdx;
        (acc0 * invW).StoreUnsafe(ref d0Ref, di);
        (acc1 * invW).StoreUnsafe(ref d1Ref, di);
        (acc2 * invW).StoreUnsafe(ref d2Ref, di);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulatePointTap16(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, nuint ni,
        Vector512<float> xcc, Vector512<float> ycc, Vector512<float> bcc,
        Vector512<float> vcs0, Vector512<float> vcs1, Vector512<float> vcs2, Vector512<float> vInvSigma,
        ref Vector512<float> wSum, ref Vector512<float> acc0, ref Vector512<float> acc1, ref Vector512<float> acc2)
    {
        Vector512<float> cx = Vector512.LoadUnsafe(ref p0Ref, ni);
        Vector512<float> cy = Vector512.LoadUnsafe(ref p1Ref, ni);
        Vector512<float> cb = Vector512.LoadUnsafe(ref p2Ref, ni);
        Vector512<float> sad = Avx512F.FusedMultiplyAdd(
            Vector512.BitwiseAnd(cb - bcc, VAbsMask512), vcs2,
            Avx512F.FusedMultiplyAdd(Vector512.BitwiseAnd(cy - ycc, VAbsMask512), vcs1, Vector512.BitwiseAnd(cx - xcc, VAbsMask512) * vcs0));
        Vector512<float> wt = Avx512F.Max(VZero512, Avx512F.FusedMultiplyAdd(sad, vInvSigma, VOne512));
        wSum += wt;
        acc0 = Avx512F.FusedMultiplyAdd(wt, cx, acc0);
        acc1 = Avx512F.FusedMultiplyAdd(wt, cy, acc1);
        acc2 = Avx512F.FusedMultiplyAdd(wt, cb, acc2);
    }

    private static void ComputePatch8AdvSimd(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        int[] linOffsets, int offsetCount, float cs0, float cs1, float cs2, bool yBorder, float sMul, float bsMul)
    {
        Vector128<float> vcs0 = Vector128.Create(cs0);
        Vector128<float> vcs1 = Vector128.Create(cs1);
        Vector128<float> vcs2 = Vector128.Create(cs2);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128<float>.One;
        Vector128<float> inv0 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(bsMul, sMul, sMul, sMul);
        Vector128<float> inv1 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(sMul, sMul, sMul, bsMul);

        ComputePatch4AdvSimd(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx, ref d0Ref, ref d1Ref, ref d2Ref, dIdx, linOffsets, offsetCount, vcs0, vcs1, vcs2, inv0, vZero, vOne);
        ComputePatch4AdvSimd(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + 4, ref d0Ref, ref d1Ref, ref d2Ref, dIdx + 4, linOffsets, offsetCount, vcs0, vcs1, vcs2, inv1, vZero, vOne);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePatch4AdvSimd(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        int[] linOffsets, int offsetCount, Vector128<float> vcs0, Vector128<float> vcs1, Vector128<float> vcs2,
        Vector128<float> vInvSigma, Vector128<float> vZero, Vector128<float> vOne)
    {
        nuint ui = (nuint)pIdx;
        Vector128<float> acc0 = Vector128.LoadUnsafe(ref p0Ref, ui);
        Vector128<float> acc1 = Vector128.LoadUnsafe(ref p1Ref, ui);
        Vector128<float> acc2 = Vector128.LoadUnsafe(ref p2Ref, ui);
        Vector128<float> wSum = vOne;

        Vector128<float> r0c = acc0, r1c = acc1, r2c = acc2;
        nuint oT = (nuint)(pIdx - pw), oB = (nuint)(pIdx + pw), oL = (nuint)(pIdx - 1), oR = (nuint)(pIdx + 1);
        Vector128<float> r0t = Vector128.LoadUnsafe(ref p0Ref, oT), r0b = Vector128.LoadUnsafe(ref p0Ref, oB), r0l = Vector128.LoadUnsafe(ref p0Ref, oL), r0r = Vector128.LoadUnsafe(ref p0Ref, oR);
        Vector128<float> r1t = Vector128.LoadUnsafe(ref p1Ref, oT), r1b = Vector128.LoadUnsafe(ref p1Ref, oB), r1l = Vector128.LoadUnsafe(ref p1Ref, oL), r1r = Vector128.LoadUnsafe(ref p1Ref, oR);
        Vector128<float> r2t = Vector128.LoadUnsafe(ref p2Ref, oT), r2b = Vector128.LoadUnsafe(ref p2Ref, oB), r2l = Vector128.LoadUnsafe(ref p2Ref, oL), r2r = Vector128.LoadUnsafe(ref p2Ref, oR);

        for (int i = 0; i < offsetCount; i++)
        {
            int nIdx = pIdx + linOffsets[i];
            nuint ni = (nuint)nIdx, nT = (nuint)(nIdx - pw), nB = (nuint)(nIdx + pw), nL = (nuint)(nIdx - 1), nR = (nuint)(nIdx + 1);
            Vector128<float> n0c = Vector128.LoadUnsafe(ref p0Ref, ni);
            Vector128<float> sad0 = AdvSimd.Add(AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r0c, n0c)), AdvSimd.Abs(AdvSimd.Subtract(r0t, Vector128.LoadUnsafe(ref p0Ref, nT)))),
                AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r0l, Vector128.LoadUnsafe(ref p0Ref, nL))), AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r0b, Vector128.LoadUnsafe(ref p0Ref, nB))), AdvSimd.Abs(AdvSimd.Subtract(r0r, Vector128.LoadUnsafe(ref p0Ref, nR))))));
            Vector128<float> n1c = Vector128.LoadUnsafe(ref p1Ref, ni);
            Vector128<float> sad1 = AdvSimd.Add(AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r1c, n1c)), AdvSimd.Abs(AdvSimd.Subtract(r1t, Vector128.LoadUnsafe(ref p1Ref, nT)))),
                AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r1l, Vector128.LoadUnsafe(ref p1Ref, nL))), AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r1b, Vector128.LoadUnsafe(ref p1Ref, nB))), AdvSimd.Abs(AdvSimd.Subtract(r1r, Vector128.LoadUnsafe(ref p1Ref, nR))))));
            Vector128<float> n2c = Vector128.LoadUnsafe(ref p2Ref, ni);
            Vector128<float> sad2 = AdvSimd.Add(AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r2c, n2c)), AdvSimd.Abs(AdvSimd.Subtract(r2t, Vector128.LoadUnsafe(ref p2Ref, nT)))),
                AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r2l, Vector128.LoadUnsafe(ref p2Ref, nL))), AdvSimd.Add(AdvSimd.Abs(AdvSimd.Subtract(r2b, Vector128.LoadUnsafe(ref p2Ref, nB))), AdvSimd.Abs(AdvSimd.Subtract(r2r, Vector128.LoadUnsafe(ref p2Ref, nR))))));

            Vector128<float> sad = AdvSimd.FusedMultiplyAdd(AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(sad0, vcs0), sad1, vcs1), sad2, vcs2);
            Vector128<float> wt = AdvSimd.Max(vZero, AdvSimd.FusedMultiplyAdd(vOne, sad, vInvSigma));
            wSum = AdvSimd.Add(wSum, wt);
            acc0 = AdvSimd.FusedMultiplyAdd(acc0, wt, n0c);
            acc1 = AdvSimd.FusedMultiplyAdd(acc1, wt, n1c);
            acc2 = AdvSimd.FusedMultiplyAdd(acc2, wt, n2c);
        }

        Vector128<float> invW = AdvSimd.Arm64.Divide(vOne, wSum);
        nuint di = (nuint)dIdx;
        AdvSimd.Multiply(acc0, invW).StoreUnsafe(ref d0Ref, di);
        AdvSimd.Multiply(acc1, invW).StoreUnsafe(ref d1Ref, di);
        AdvSimd.Multiply(acc2, invW).StoreUnsafe(ref d2Ref, di);
    }

    private static void ComputePoint8AdvSimd(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        float cs0, float cs1, float cs2, bool yBorder, float sMul, float bsMul)
    {
        Vector128<float> vcs0 = Vector128.Create(cs0);
        Vector128<float> vcs1 = Vector128.Create(cs1);
        Vector128<float> vcs2 = Vector128.Create(cs2);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128<float>.One;
        Vector128<float> inv0 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(bsMul, sMul, sMul, sMul);
        Vector128<float> inv1 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(sMul, sMul, sMul, bsMul);

        ComputePoint4AdvSimd(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx, ref d0Ref, ref d1Ref, ref d2Ref, dIdx, vcs0, vcs1, vcs2, inv0, vZero, vOne);
        ComputePoint4AdvSimd(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + 4, ref d0Ref, ref d1Ref, ref d2Ref, dIdx + 4, vcs0, vcs1, vcs2, inv1, vZero, vOne);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputePoint4AdvSimd(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        Vector128<float> vcs0, Vector128<float> vcs1, Vector128<float> vcs2,
        Vector128<float> vInvSigma, Vector128<float> vZero, Vector128<float> vOne)
    {
        nuint ui = (nuint)pIdx;
        Vector128<float> xcc = Vector128.LoadUnsafe(ref p0Ref, ui);
        Vector128<float> ycc = Vector128.LoadUnsafe(ref p1Ref, ui);
        Vector128<float> bcc = Vector128.LoadUnsafe(ref p2Ref, ui);
        Vector128<float> acc0 = xcc, acc1 = ycc, acc2 = bcc;
        Vector128<float> wSum = vOne;

        AccumulatePointTap4(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap4(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap4(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);
        AccumulatePointTap4(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);

        Vector128<float> invW = AdvSimd.Arm64.Divide(vOne, wSum);
        nuint di = (nuint)dIdx;
        AdvSimd.Multiply(acc0, invW).StoreUnsafe(ref d0Ref, di);
        AdvSimd.Multiply(acc1, invW).StoreUnsafe(ref d1Ref, di);
        AdvSimd.Multiply(acc2, invW).StoreUnsafe(ref d2Ref, di);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulatePointTap4(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, nuint ni,
        Vector128<float> xcc, Vector128<float> ycc, Vector128<float> bcc,
        Vector128<float> vcs0, Vector128<float> vcs1, Vector128<float> vcs2,
        Vector128<float> vInvSigma, Vector128<float> vZero, Vector128<float> vOne,
        ref Vector128<float> wSum, ref Vector128<float> acc0, ref Vector128<float> acc1, ref Vector128<float> acc2)
    {
        Vector128<float> cx = Vector128.LoadUnsafe(ref p0Ref, ni);
        Vector128<float> cy = Vector128.LoadUnsafe(ref p1Ref, ni);
        Vector128<float> cb = Vector128.LoadUnsafe(ref p2Ref, ni);
        Vector128<float> sad = AdvSimd.FusedMultiplyAdd(
            AdvSimd.FusedMultiplyAdd(AdvSimd.Multiply(AdvSimd.Abs(AdvSimd.Subtract(cx, xcc)), vcs0), AdvSimd.Abs(AdvSimd.Subtract(cy, ycc)), vcs1),
            AdvSimd.Abs(AdvSimd.Subtract(cb, bcc)), vcs2);
        Vector128<float> wt = AdvSimd.Max(vZero, AdvSimd.FusedMultiplyAdd(vOne, sad, vInvSigma));
        wSum = AdvSimd.Add(wSum, wt);
        acc0 = AdvSimd.FusedMultiplyAdd(acc0, wt, cx);
        acc1 = AdvSimd.FusedMultiplyAdd(acc1, wt, cy);
        acc2 = AdvSimd.FusedMultiplyAdd(acc2, wt, cb);
    }

    /// <summary>
    /// 跨平台 <c>Vector128&lt;float&gt;</c> EPF Patch（EPF0/EPF1）區塊運算核心（獨立 <c>NoInlining</c>，零 <c>.cctor</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int EpfComputePatchBlockVector128(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx, int count,
        int[] linOffsets, int offsetCount, float cs0, float cs1, float cs2, bool yBorder, float sMul, float bsMul)
    {
        if (!Vector128.IsHardwareAccelerated || count < 4)
            return 0;

        Vector128<float> vcs0 = Vector128.Create(cs0);
        Vector128<float> vcs1 = Vector128.Create(cs1);
        Vector128<float> vcs2 = Vector128.Create(cs2);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128<float>.One;
        Vector128<float> inv0 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(bsMul, sMul, sMul, sMul);

        EpfComputePatch4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx, ref d0Ref, ref d1Ref, ref d2Ref, dIdx, linOffsets, offsetCount, vcs0, vcs1, vcs2, inv0, vZero, vOne);
        if (count >= 8)
        {
            Vector128<float> inv1 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(sMul, sMul, sMul, bsMul);
            EpfComputePatch4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + 4, ref d0Ref, ref d1Ref, ref d2Ref, dIdx + 4, linOffsets, offsetCount, vcs0, vcs1, vcs2, inv1, vZero, vOne);
            return 8;
        }
        return 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EpfComputePatch4Vector128(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        int[] linOffsets, int offsetCount, Vector128<float> vcs0, Vector128<float> vcs1, Vector128<float> vcs2,
        Vector128<float> vInvSigma, Vector128<float> vZero, Vector128<float> vOne)
    {
        nuint ui = (nuint)pIdx;
        Vector128<float> acc0 = Vector128.LoadUnsafe(ref p0Ref, ui);
        Vector128<float> acc1 = Vector128.LoadUnsafe(ref p1Ref, ui);
        Vector128<float> acc2 = Vector128.LoadUnsafe(ref p2Ref, ui);
        Vector128<float> wSum = vOne;

        Vector128<float> r0c = acc0, r1c = acc1, r2c = acc2;
        nuint oT = (nuint)(pIdx - pw), oB = (nuint)(pIdx + pw), oL = (nuint)(pIdx - 1), oR = (nuint)(pIdx + 1);
        Vector128<float> r0t = Vector128.LoadUnsafe(ref p0Ref, oT), r0b = Vector128.LoadUnsafe(ref p0Ref, oB), r0l = Vector128.LoadUnsafe(ref p0Ref, oL), r0r = Vector128.LoadUnsafe(ref p0Ref, oR);
        Vector128<float> r1t = Vector128.LoadUnsafe(ref p1Ref, oT), r1b = Vector128.LoadUnsafe(ref p1Ref, oB), r1l = Vector128.LoadUnsafe(ref p1Ref, oL), r1r = Vector128.LoadUnsafe(ref p1Ref, oR);
        Vector128<float> r2t = Vector128.LoadUnsafe(ref p2Ref, oT), r2b = Vector128.LoadUnsafe(ref p2Ref, oB), r2l = Vector128.LoadUnsafe(ref p2Ref, oL), r2r = Vector128.LoadUnsafe(ref p2Ref, oR);

        for (int i = 0; i < offsetCount; i++)
        {
            int nIdx = pIdx + linOffsets[i];
            nuint ni = (nuint)nIdx, nT = (nuint)(nIdx - pw), nB = (nuint)(nIdx + pw), nL = (nuint)(nIdx - 1), nR = (nuint)(nIdx + 1);

            Vector128<float> n0c = Vector128.LoadUnsafe(ref p0Ref, ni);
            Vector128<float> sad0 = Vector128.Abs(r0c - n0c)
                + Vector128.Abs(r0t - Vector128.LoadUnsafe(ref p0Ref, nT))
                + Vector128.Abs(r0l - Vector128.LoadUnsafe(ref p0Ref, nL))
                + Vector128.Abs(r0b - Vector128.LoadUnsafe(ref p0Ref, nB))
                + Vector128.Abs(r0r - Vector128.LoadUnsafe(ref p0Ref, nR));

            Vector128<float> n1c = Vector128.LoadUnsafe(ref p1Ref, ni);
            Vector128<float> sad1 = Vector128.Abs(r1c - n1c)
                + Vector128.Abs(r1t - Vector128.LoadUnsafe(ref p1Ref, nT))
                + Vector128.Abs(r1l - Vector128.LoadUnsafe(ref p1Ref, nL))
                + Vector128.Abs(r1b - Vector128.LoadUnsafe(ref p1Ref, nB))
                + Vector128.Abs(r1r - Vector128.LoadUnsafe(ref p1Ref, nR));

            Vector128<float> n2c = Vector128.LoadUnsafe(ref p2Ref, ni);
            Vector128<float> sad2 = Vector128.Abs(r2c - n2c)
                + Vector128.Abs(r2t - Vector128.LoadUnsafe(ref p2Ref, nT))
                + Vector128.Abs(r2l - Vector128.LoadUnsafe(ref p2Ref, nL))
                + Vector128.Abs(r2b - Vector128.LoadUnsafe(ref p2Ref, nB))
                + Vector128.Abs(r2r - Vector128.LoadUnsafe(ref p2Ref, nR));

            Vector128<float> sad = Vector128.MultiplyAddEstimate(sad2, vcs2, Vector128.MultiplyAddEstimate(sad1, vcs1, sad0 * vcs0));
            Vector128<float> wt = EpfMaxZero(Vector128.MultiplyAddEstimate(sad, vInvSigma, vOne), vZero);
            wSum += wt;
            acc0 = Vector128.MultiplyAddEstimate(wt, n0c, acc0);
            acc1 = Vector128.MultiplyAddEstimate(wt, n1c, acc1);
            acc2 = Vector128.MultiplyAddEstimate(wt, n2c, acc2);
        }

        Vector128<float> invW = vOne / wSum;
        nuint di = (nuint)dIdx;
        (acc0 * invW).StoreUnsafe(ref d0Ref, di);
        (acc1 * invW).StoreUnsafe(ref d1Ref, di);
        (acc2 * invW).StoreUnsafe(ref d2Ref, di);
    }

    /// <summary>
    /// 跨平台 <c>Vector128&lt;float&gt;</c> EPF Point（EPF2）區塊運算核心（獨立 <c>NoInlining</c>，零 <c>.cctor</c>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int EpfComputePointBlockVector128(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx, int count,
        float cs0, float cs1, float cs2, bool yBorder, float sMul, float bsMul)
    {
        if (!Vector128.IsHardwareAccelerated || count < 4)
            return 0;

        Vector128<float> vcs0 = Vector128.Create(cs0);
        Vector128<float> vcs1 = Vector128.Create(cs1);
        Vector128<float> vcs2 = Vector128.Create(cs2);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128<float>.One;
        Vector128<float> inv0 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(bsMul, sMul, sMul, sMul);

        EpfComputePoint4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx, ref d0Ref, ref d1Ref, ref d2Ref, dIdx, vcs0, vcs1, vcs2, inv0, vZero, vOne);
        if (count >= 8)
        {
            Vector128<float> inv1 = yBorder ? Vector128.Create(bsMul) : Vector128.Create(sMul, sMul, sMul, bsMul);
            EpfComputePoint4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, pw, pIdx + 4, ref d0Ref, ref d1Ref, ref d2Ref, dIdx + 4, vcs0, vcs1, vcs2, inv1, vZero, vOne);
            return 8;
        }
        return 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EpfComputePoint4Vector128(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, int pw, int pIdx,
        ref float d0Ref, ref float d1Ref, ref float d2Ref, int dIdx,
        Vector128<float> vcs0, Vector128<float> vcs1, Vector128<float> vcs2,
        Vector128<float> vInvSigma, Vector128<float> vZero, Vector128<float> vOne)
    {
        nuint ui = (nuint)pIdx;
        Vector128<float> xcc = Vector128.LoadUnsafe(ref p0Ref, ui);
        Vector128<float> ycc = Vector128.LoadUnsafe(ref p1Ref, ui);
        Vector128<float> bcc = Vector128.LoadUnsafe(ref p2Ref, ui);
        Vector128<float> acc0 = xcc, acc1 = ycc, acc2 = bcc;
        Vector128<float> wSum = vOne;

        EpfAccumulatePointTap4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);
        EpfAccumulatePointTap4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx - 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);
        EpfAccumulatePointTap4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + 1), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);
        EpfAccumulatePointTap4Vector128(ref p0Ref, ref p1Ref, ref p2Ref, (nuint)(pIdx + pw), xcc, ycc, bcc, vcs0, vcs1, vcs2, vInvSigma, vZero, vOne, ref wSum, ref acc0, ref acc1, ref acc2);

        Vector128<float> invW = vOne / wSum;
        nuint di = (nuint)dIdx;
        (acc0 * invW).StoreUnsafe(ref d0Ref, di);
        (acc1 * invW).StoreUnsafe(ref d1Ref, di);
        (acc2 * invW).StoreUnsafe(ref d2Ref, di);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EpfAccumulatePointTap4Vector128(
        ref float p0Ref, ref float p1Ref, ref float p2Ref, nuint ni,
        Vector128<float> xcc, Vector128<float> ycc, Vector128<float> bcc,
        Vector128<float> vcs0, Vector128<float> vcs1, Vector128<float> vcs2,
        Vector128<float> vInvSigma, Vector128<float> vZero, Vector128<float> vOne,
        ref Vector128<float> wSum, ref Vector128<float> acc0, ref Vector128<float> acc1, ref Vector128<float> acc2)
    {
        Vector128<float> cx = Vector128.LoadUnsafe(ref p0Ref, ni);
        Vector128<float> cy = Vector128.LoadUnsafe(ref p1Ref, ni);
        Vector128<float> cb = Vector128.LoadUnsafe(ref p2Ref, ni);
        Vector128<float> sad = Vector128.MultiplyAddEstimate(
            Vector128.Abs(cb - bcc), vcs2,
            Vector128.MultiplyAddEstimate(Vector128.Abs(cy - ycc), vcs1, Vector128.Abs(cx - xcc) * vcs0));
        Vector128<float> wt = EpfMaxZero(Vector128.MultiplyAddEstimate(sad, vInvSigma, vOne), vZero);
        wSum += wt;
        acc0 = Vector128.MultiplyAddEstimate(wt, cx, acc0);
        acc1 = Vector128.MultiplyAddEstimate(wt, cy, acc1);
        acc2 = Vector128.MultiplyAddEstimate(wt, cb, acc2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> EpfMaxZero(Vector128<float> x, Vector128<float> vZero)
    {
        if (Sse.IsSupported)
            return Sse.Max(x, vZero);
        return Vector128.ConditionalSelect(Vector128.GreaterThan(x, vZero), x, vZero);
    }
}

// Ported from dav1d 1.4.1 src/loopfilter_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1LoopFilter
{
    /// <summary>
    /// 8-bit AVX2 16 像素寬水平邊界濾波（純 8-bit 快速預篩 + 16-bit 精確濾波，100% Bit-Exact）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FilterEdgeH16ByteAvx2(byte* ptr, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        Vector128<byte> bp1 = Sse2.LoadVector128(ptr - (stride * 2));
        Vector128<byte> bp0 = Sse2.LoadVector128(ptr - stride);
        Vector128<byte> bq0 = Sse2.LoadVector128(ptr);
        Vector128<byte> bq1 = Sse2.LoadVector128(ptr + stride);

        Vector128<byte> bIlim = Vector128.Create((byte)iLim);
        Vector128<byte> bElim = Vector128.Create((byte)eLim);

        Vector128<byte> bAbsP1P0 = AbsDiffByte128(bp1, bp0);
        Vector128<byte> bAbsQ1Q0 = AbsDiffByte128(bq1, bq0);
        Vector128<byte> bAbsP0Q0 = AbsDiffByte128(bp0, bq0);
        Vector128<byte> bAbsP1Q1 = AbsDiffByte128(bp1, bq1);

        // Max eLim in AV1 is 2*(63+2)+63 = 193 <= 255, so saturating add is mathematically exact.
        Vector128<byte> bTerm = Sse2.AddSaturate(
            Sse2.AddSaturate(bAbsP0Q0, bAbsP0Q0),
            Sse2.And(Sse2.ShiftRightLogical(bAbsP1Q1.AsUInt16(), 1).AsByte(), Vector128.Create((byte)0x7F)));
        Vector128<byte> bFm = Sse2.And(
            Sse2.And(CmpLeByte128(bAbsP1P0, bIlim), CmpLeByte128(bAbsQ1Q0, bIlim)),
            CmpLeByte128(bTerm, bElim));
        if (Sse2.MoveMask(bFm) == 0)
            return;

        Vector128<byte> bp2 = default, bq2 = default, bp3 = default, bq3 = default;
        if (wd > 4)
        {
            bp2 = Sse2.LoadVector128(ptr - (stride * 3));
            bq2 = Sse2.LoadVector128(ptr + (stride * 2));
            bFm = Sse2.And(bFm, Sse2.And(CmpLeByte128(AbsDiffByte128(bp2, bp1), bIlim), CmpLeByte128(AbsDiffByte128(bq2, bq1), bIlim)));
            if (wd > 6)
            {
                bp3 = Sse2.LoadVector128(ptr - (stride * 4));
                bq3 = Sse2.LoadVector128(ptr + (stride * 3));
                bFm = Sse2.And(bFm, Sse2.And(CmpLeByte128(AbsDiffByte128(bp3, bp2), bIlim), CmpLeByte128(AbsDiffByte128(bq3, bq2), bIlim)));
            }
            if (Sse2.MoveMask(bFm) == 0)
                return;
        }

        // Expand active bytes to 16x int16 lanes for exact overflow-free filtering.
        Vector256<short> p1 = Avx2.ConvertToVector256Int16(bp1);
        Vector256<short> p0 = Avx2.ConvertToVector256Int16(bp0);
        Vector256<short> q0 = Avx2.ConvertToVector256Int16(bq0);
        Vector256<short> q1 = Avx2.ConvertToVector256Int16(bq1);
        Vector256<short> fm = Avx2.ConvertToVector256Int16(bFm.AsSByte());
        Vector256<short> absP1P0 = Avx2.ConvertToVector256Int16(bAbsP1P0);
        Vector256<short> absQ1Q0 = Avx2.ConvertToVector256Int16(bAbsQ1Q0);

        Vector256<short> p2 = wd > 4 ? Avx2.ConvertToVector256Int16(bp2) : default;
        Vector256<short> q2 = wd > 4 ? Avx2.ConvertToVector256Int16(bq2) : default;
        Vector256<short> p3 = wd > 6 ? Avx2.ConvertToVector256Int16(bp3) : default;
        Vector256<short> q3 = wd > 6 ? Avx2.ConvertToVector256Int16(bq3) : default;

        Vector256<short> rP2 = p2, rP1 = p1, rP0 = p0, rQ0 = q0, rQ1 = q1, rQ2 = q2;
        bool touchedP2Q2 = false, touchedP1Q1 = false;

        Vector256<short> flat8In = Vector256<short>.Zero;
        int flat8InMask = 0;
        if (wd >= 6)
        {
            Vector128<byte> one = Vector128.Create((byte)1);
            Vector128<byte> bf = Sse2.And(
                Sse2.And(CmpLeByte128(AbsDiffByte128(bp2, bp0), one), CmpLeByte128(bAbsP1P0, one)),
                Sse2.And(CmpLeByte128(bAbsQ1Q0, one), CmpLeByte128(AbsDiffByte128(bq2, bq0), one)));
            if (wd >= 8)
                bf = Sse2.And(bf, Sse2.And(CmpLeByte128(AbsDiffByte128(bp3, bp0), one), CmpLeByte128(AbsDiffByte128(bq3, bq0), one)));
            bf = Sse2.And(bf, bFm);
            flat8InMask = Sse2.MoveMask(bf);
            flat8In = Avx2.ConvertToVector256Int16(bf.AsSByte());
        }

        Vector256<short> pending = fm;
        int pendingMask = Sse2.MoveMask(bFm);

        if (wd >= 16 && flat8InMask != 0)
        {
            Vector128<byte> bp6 = Sse2.LoadVector128(ptr - (stride * 7));
            Vector128<byte> bp5 = Sse2.LoadVector128(ptr - (stride * 6));
            Vector128<byte> bp4 = Sse2.LoadVector128(ptr - (stride * 5));
            Vector128<byte> bq4 = Sse2.LoadVector128(ptr + (stride * 4));
            Vector128<byte> bq5 = Sse2.LoadVector128(ptr + (stride * 5));
            Vector128<byte> bq6 = Sse2.LoadVector128(ptr + (stride * 6));
            Vector128<byte> one = Vector128.Create((byte)1);
            Vector128<byte> bOut = Sse2.And(
                Sse2.And(Sse2.And(CmpLeByte128(AbsDiffByte128(bp6, bp0), one), CmpLeByte128(AbsDiffByte128(bp5, bp0), one)),
                         CmpLeByte128(AbsDiffByte128(bp4, bp0), one)),
                Sse2.And(Sse2.And(CmpLeByte128(AbsDiffByte128(bq4, bq0), one), CmpLeByte128(AbsDiffByte128(bq5, bq0), one)),
                         CmpLeByte128(AbsDiffByte128(bq6, bq0), one)));
            Vector256<short> m14 = Avx2.And(flat8In, Avx2.ConvertToVector256Int16(bOut.AsSByte()));
            if (Avx2.MoveMask(m14.AsByte()) != 0)
            {
                Vector256<short> p6 = Avx2.ConvertToVector256Int16(bp6);
                Vector256<short> p5 = Avx2.ConvertToVector256Int16(bp5);
                Vector256<short> p4 = Avx2.ConvertToVector256Int16(bp4);
                Vector256<short> q4 = Avx2.ConvertToVector256Int16(bq4);
                Vector256<short> q5 = Avx2.ConvertToVector256Int16(bq5);
                Vector256<short> q6 = Avx2.ConvertToVector256Int16(bq6);
                Compute14Tap256(p6, p5, p4, p3, p2, p1, p0, q0, q1, q2, q3, q4, q5, q6,
                    out var oP5, out var oP4, out var oP3, out var oP2, out var oP1, out var oP0,
                    out var oQ0, out var oQ1, out var oQ2, out var oQ3, out var oQ4, out var oQ5);

                Store16BytesMasked(ptr - (stride * 6), oP5, p5, m14);
                Store16BytesMasked(ptr - (stride * 5), oP4, p4, m14);
                Store16BytesMasked(ptr - (stride * 4), oP3, p3, m14);
                Store16BytesMasked(ptr + (stride * 3), oQ3, q3, m14);
                Store16BytesMasked(ptr + (stride * 4), oQ4, q4, m14);
                Store16BytesMasked(ptr + (stride * 5), oQ5, q5, m14);

                rP2 = Avx2.BlendVariable(rP2, oP2, m14);
                rP1 = Avx2.BlendVariable(rP1, oP1, m14);
                rP0 = Avx2.BlendVariable(rP0, oP0, m14);
                rQ0 = Avx2.BlendVariable(rQ0, oQ0, m14);
                rQ1 = Avx2.BlendVariable(rQ1, oQ1, m14);
                rQ2 = Avx2.BlendVariable(rQ2, oQ2, m14);
                touchedP2Q2 = touchedP1Q1 = true;
                pending = Avx2.AndNot(m14, pending);
                pendingMask = Avx2.MoveMask(pending.AsByte());
            }
        }

        if (pendingMask != 0 && wd >= 8 && flat8InMask != 0)
        {
            Vector256<short> m8 = Avx2.And(flat8In, pending);
            if (Avx2.MoveMask(m8.AsByte()) != 0)
            {
                Vector256<short> r4 = Vector256.Create((short)4);
                Vector256<short> s = Avx2.Add(Avx2.Add(p2, p1), Avx2.Add(p0, q0));
                rP2 = Avx2.BlendVariable(rP2, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(p3, Vector256.Create((short)3)), p2), s), r4), 3), m8);
                rP1 = Avx2.BlendVariable(rP1, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.ShiftLeftLogical(p3, 1), p1), Avx2.Add(s, q1)), r4), 3), m8);
                rP0 = Avx2.BlendVariable(rP0, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(p3, p0), Avx2.Add(s, Avx2.Add(q1, q2))), r4), 3), m8);
                rQ0 = Avx2.BlendVariable(rQ0, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(s, q0), Avx2.Add(Avx2.Add(q1, q2), q3)), r4), 3), m8);
                rQ1 = Avx2.BlendVariable(rQ1, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(p1, p0), Avx2.Add(q0, q1)), Avx2.Add(Avx2.Add(q1, q2), Avx2.ShiftLeftLogical(q3, 1))), r4), 3), m8);
                rQ2 = Avx2.BlendVariable(rQ2, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(p0, q0), Avx2.Add(q1, q2)), Avx2.Add(q2, Avx2.MultiplyLow(q3, Vector256.Create((short)3)))), r4), 3), m8);
                touchedP2Q2 = touchedP1Q1 = true;
                pending = Avx2.AndNot(m8, pending);
                pendingMask = Avx2.MoveMask(pending.AsByte());
            }
        }
        else if (pendingMask != 0 && wd == 6 && flat8InMask != 0)
        {
            Vector256<short> m6 = Avx2.And(flat8In, pending);
            if (Avx2.MoveMask(m6.AsByte()) != 0)
            {
                Vector256<short> r4 = Vector256.Create((short)4);
                Vector256<short> p10 = Avx2.ShiftLeftLogical(Avx2.Add(p1, p0), 1);
                Vector256<short> q01 = Avx2.ShiftLeftLogical(Avx2.Add(q0, q1), 1);
                rP1 = Avx2.BlendVariable(rP1, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(p2, Vector256.Create((short)3)), p10), Avx2.Add(q0, r4)), 3), m6);
                rP0 = Avx2.BlendVariable(rP0, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(p2, p10), Avx2.Add(Avx2.ShiftLeftLogical(q0, 1), Avx2.Add(q1, r4))), 3), m6);
                rQ0 = Avx2.BlendVariable(rQ0, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(p1, Avx2.ShiftLeftLogical(p0, 1)), Avx2.Add(q01, Avx2.Add(q2, r4))), 3), m6);
                rQ1 = Avx2.BlendVariable(rQ1, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(p0, q01), Avx2.Add(Avx2.MultiplyLow(q2, Vector256.Create((short)3)), r4)), 3), m6);
                touchedP1Q1 = true;
                pending = Avx2.AndNot(m6, pending);
                pendingMask = Avx2.MoveMask(pending.AsByte());
            }
        }

        if (pendingMask != 0)
        {
            Vector256<short> vh = Vector256.Create((short)hThresh);
            Vector256<short> hev = Avx2.Or(Avx2.CompareGreaterThan(absP1P0, vh), Avx2.CompareGreaterThan(absQ1Q0, vh));
            Vector256<short> diffMin = Vector256.Create((short)-128);
            Vector256<short> diffMax = Vector256.Create((short)127);

            Vector256<short> p1mQ1 = Avx2.Min(Avx2.Max(Avx2.Subtract(p1, q1), diffMin), diffMax);
            Vector256<short> f = Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(q0, p0), Vector256.Create((short)3)), Avx2.And(hev, p1mQ1));
            f = Avx2.Min(Avx2.Max(f, diffMin), diffMax);
            Vector256<short> f1 = Avx2.ShiftRightArithmetic(Avx2.Min(Avx2.Add(f, Vector256.Create((short)4)), diffMax), 3);
            Vector256<short> f2 = Avx2.ShiftRightArithmetic(Avx2.Min(Avx2.Add(f, Vector256.Create((short)3)), diffMax), 3);
            rP0 = Avx2.BlendVariable(rP0, Avx2.Add(p0, f2), pending);
            rQ0 = Avx2.BlendVariable(rQ0, Avx2.Subtract(q0, f1), pending);

            Vector256<short> notHev = Avx2.AndNot(hev, pending);
            if (Avx2.MoveMask(notHev.AsByte()) != 0)
            {
                Vector256<short> fh = Avx2.ShiftRightArithmetic(Avx2.Add(f1, Vector256.Create((short)1)), 1);
                rP1 = Avx2.BlendVariable(rP1, Avx2.Add(p1, fh), notHev);
                rQ1 = Avx2.BlendVariable(rQ1, Avx2.Subtract(q1, fh), notHev);
                touchedP1Q1 = true;
            }
        }

        Store16Bytes(ptr - stride, rP0);
        Store16Bytes(ptr, rQ0);
        if (touchedP1Q1) { Store16Bytes(ptr - (stride * 2), rP1); Store16Bytes(ptr + stride, rQ1); }
        if (touchedP2Q2) { Store16Bytes(ptr - (stride * 3), rP2); Store16Bytes(ptr + (stride * 2), rQ2); }
    }

    /// <summary>
    /// 8-bit AVX-512BW 32 像素寬水平邊界濾波（雙 16-px 快速路徑 + 單一 32-byte 預篩，100% Bit-Exact）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FilterEdgeH32ByteAvx512(byte* ptr, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        // Single 32-byte pure byte pre-filter skips untouched 8-block strips in ~4 cycles.
        Vector256<byte> bp1 = Avx.LoadVector256(ptr - (stride * 2));
        Vector256<byte> bp0 = Avx.LoadVector256(ptr - stride);
        Vector256<byte> bq0 = Avx.LoadVector256(ptr);
        Vector256<byte> bq1 = Avx.LoadVector256(ptr + stride);
        Vector256<byte> bIlim = Vector256.Create((byte)iLim);
        Vector256<byte> bElim = Vector256.Create((byte)eLim);

        Vector256<byte> bAbsP0Q0 = AbsDiffByte256(bp0, bq0);
        Vector256<byte> bTerm = Avx2.AddSaturate(
            Avx2.AddSaturate(bAbsP0Q0, bAbsP0Q0),
            Avx2.And(Avx2.ShiftRightLogical(AbsDiffByte256(bp1, bq1).AsUInt16(), 1).AsByte(), Vector256.Create((byte)0x7F)));
        Vector256<byte> bFm = Avx2.And(
            Avx2.And(CmpLeByte256(AbsDiffByte256(bp1, bp0), bIlim), CmpLeByte256(AbsDiffByte256(bq1, bq0), bIlim)),
            CmpLeByte256(bTerm, bElim));
        int mask = Avx2.MoveMask(bFm);
        if (mask == 0)
            return;

        if ((mask & 0xFFFF) != 0)
            FilterEdgeH16ByteAvx2(ptr, stride, eLim, iLim, hThresh, wd);
        if ((mask & unchecked((int)0xFFFF0000)) != 0)
            FilterEdgeH16ByteAvx2(ptr + 16, stride, eLim, iLim, hThresh, wd);
    }

    private static void Compute14Tap256(
        Vector256<short> p6, Vector256<short> p5, Vector256<short> p4, Vector256<short> p3,
        Vector256<short> p2, Vector256<short> p1, Vector256<short> p0,
        Vector256<short> q0, Vector256<short> q1, Vector256<short> q2,
        Vector256<short> q3, Vector256<short> q4, Vector256<short> q5, Vector256<short> q6,
        out Vector256<short> oP5, out Vector256<short> oP4, out Vector256<short> oP3,
        out Vector256<short> oP2, out Vector256<short> oP1, out Vector256<short> oP0,
        out Vector256<short> oQ0, out Vector256<short> oQ1, out Vector256<short> oQ2,
        out Vector256<short> oQ3, out Vector256<short> oQ4, out Vector256<short> oQ5)
    {
        Vector256<short> r8 = Vector256.Create((short)8);
        Vector256<short> c3 = Vector256.Create((short)3);
        Vector256<short> c5 = Vector256.Create((short)5);
        Vector256<short> c7 = Vector256.Create((short)7);
        Vector256<short> sumMid = Avx2.Add(Avx2.Add(Avx2.Add(p3, p2), Avx2.Add(p1, p0)),
                                           Avx2.Add(Avx2.Add(q0, q1), Avx2.Add(q2, q3)));

        oP5 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(p6, c7), Avx2.ShiftLeftLogical(Avx2.Add(p5, p4), 1)), Avx2.Add(Avx2.Add(p3, p2), Avx2.Add(p1, p0))), q0), r8), 4);
        oP4 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(p6, c5), Avx2.ShiftLeftLogical(Avx2.Add(Avx2.Add(p5, p4), p3), 1)), Avx2.Add(Avx2.Add(p2, p1), Avx2.Add(p0, q0))), Avx2.Add(q1, r8)), 4);
        oP3 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.ShiftLeftLogical(p6, 2), Avx2.Add(p5, Avx2.ShiftLeftLogical(Avx2.Add(Avx2.Add(p4, p3), p2), 1))), Avx2.Add(Avx2.Add(p1, p0), Avx2.Add(q0, q1))), Avx2.Add(q2, r8)), 4);
        oP2 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.MultiplyLow(p6, c3), Avx2.Add(p5, p4)), Avx2.Add(sumMid, Avx2.Add(p2, p1))), Avx2.Add(p3, r8)), 4);
        oP1 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.ShiftLeftLogical(p6, 1), Avx2.Add(p5, p4)), Avx2.Add(sumMid, Avx2.Add(p2, p1))), Avx2.Add(Avx2.Add(p0, q4), r8)), 4);
        oP0 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(p6, p5), Avx2.Add(p4, sumMid)), Avx2.Add(p1, Avx2.Add(p0, q0))), Avx2.Add(Avx2.Add(q4, q5), r8)), 4);
        oQ0 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(p5, p4), sumMid), Avx2.Add(p0, Avx2.Add(q0, q1))), Avx2.Add(Avx2.Add(q4, q5), Avx2.Add(q6, r8))), 4);
        oQ1 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(p4, sumMid), Avx2.Add(q0, Avx2.Add(q1, q2))), Avx2.Add(Avx2.Add(q4, q5), Avx2.Add(Avx2.ShiftLeftLogical(q6, 1), r8))), 4);
        oQ2 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(sumMid, Avx2.Add(q1, q2)), Avx2.Add(q3, Avx2.Add(q4, q5))), Avx2.Add(Avx2.MultiplyLow(q6, c3), r8)), 4);
        oQ3 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(p2, p1), Avx2.Add(p0, q0)), Avx2.Add(Avx2.Add(q1, Avx2.ShiftLeftLogical(Avx2.Add(Avx2.Add(q2, q3), q4), 1)), q5)), Avx2.Add(Avx2.ShiftLeftLogical(q6, 2), r8)), 4);
        oQ4 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(Avx2.Add(p1, p0), Avx2.Add(q0, q1)), Avx2.Add(q2, Avx2.ShiftLeftLogical(Avx2.Add(Avx2.Add(q3, q4), q5), 1))), Avx2.Add(Avx2.MultiplyLow(q6, c5), r8)), 4);
        oQ5 = Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(Avx2.Add(p0, Avx2.Add(q0, q1)), Avx2.Add(Avx2.Add(q2, q3), Avx2.ShiftLeftLogical(Avx2.Add(q4, q5), 1))), Avx2.Add(Avx2.MultiplyLow(q6, c7), r8)), 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AbsDiffByte128(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.Or(Sse2.SubtractSaturate(a, b), Sse2.SubtractSaturate(b, a));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> CmpLeByte128(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.CompareEqual(Sse2.Max(a, b), b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> AbsDiffByte256(Vector256<byte> a, Vector256<byte> b) =>
        Avx2.Or(Avx2.SubtractSaturate(a, b), Avx2.SubtractSaturate(b, a));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> CmpLeByte256(Vector256<byte> a, Vector256<byte> b) =>
        Avx2.CompareEqual(Avx2.Max(a, b), b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16Bytes(byte* p, Vector256<short> val)
    {
        Vector128<byte> packed = Sse2.PackUnsignedSaturate(val.GetLower(), val.GetUpper());
        Sse2.Store(p, packed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16BytesMasked(byte* p, Vector256<short> newVal, Vector256<short> oldVal, Vector256<short> mask)
    {
        Vector256<short> blended = Avx2.BlendVariable(oldVal, newVal, mask);
        Vector128<byte> packed = Sse2.PackUnsignedSaturate(blended.GetLower(), blended.GetUpper());
        Sse2.Store(p, packed);
    }
}

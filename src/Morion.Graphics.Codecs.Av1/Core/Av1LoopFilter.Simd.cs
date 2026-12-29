// Ported from dav1d 1.4.1 src/loopfilter_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static unsafe partial class Av1LoopFilter
{
    /// <summary>
    /// 8-bit SSE4.1 迴圈去區塊濾波：水平邊界直接 4 像素並行處理；垂直邊界先行快速過濾 <c>fm</c>，
    /// 僅於至少 1 列需濾波時進行 4×N 轉置並共用同一 SIMD 核心。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterEdgeHByteSimd(
        byte* ptr, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        // Horizontal edge: 4 adjacent pixels across columns (strideA = 1, strideB = stride).
        Vector128<short> p1 = Load4BytesToInt16(ptr - (stride * 2));
        Vector128<short> p0 = Load4BytesToInt16(ptr - stride);
        Vector128<short> q0 = Load4BytesToInt16(ptr);
        Vector128<short> q1 = Load4BytesToInt16(ptr + stride);

        Vector128<short> viLim = Vector128.Create((short)iLim);
        Vector128<short> veLim = Vector128.Create((short)eLim);

        Vector128<short> absP1P0 = AbsDiff16(p1, p0);
        Vector128<short> absQ1Q0 = AbsDiff16(q1, q0);
        Vector128<short> absP0Q0 = AbsDiff16(p0, q0);
        Vector128<short> absP1Q1 = AbsDiff16(p1, q1);

        // fm = |p1-p0| <= iLim && |q1-q0| <= iLim && 2*|p0-q0| + (|p1-q1| >> 1) <= eLim
        Vector128<short> fm = Sse2.And(
            Sse2.And(CmpLe16(absP1P0, viLim), CmpLe16(absQ1Q0, viLim)),
            CmpLe16(Sse2.Add(Sse2.ShiftLeftLogical(absP0Q0, 1), Sse2.ShiftRightLogical(absP1Q1, 1)), veLim));

        // Mask to lower 4 int16 lanes (bits 0..7 of byte movemask).
        int fmMask = Sse2.MoveMask(fm.AsByte()) & 0xFF;
        if (fmMask == 0)
            return;

        Vector128<short> p2 = default, q2 = default, p3 = default, q3 = default;
        if (wd > 4)
        {
            p2 = Load4BytesToInt16(ptr - (stride * 3));
            q2 = Load4BytesToInt16(ptr + (stride * 2));
            fm = Sse2.And(fm, Sse2.And(CmpLe16(AbsDiff16(p2, p1), viLim), CmpLe16(AbsDiff16(q2, q1), viLim)));
            if (wd > 6)
            {
                p3 = Load4BytesToInt16(ptr - (stride * 4));
                q3 = Load4BytesToInt16(ptr + (stride * 3));
                fm = Sse2.And(fm, Sse2.And(CmpLe16(AbsDiff16(p3, p2), viLim), CmpLe16(AbsDiff16(q3, q2), viLim)));
            }
            fmMask = Sse2.MoveMask(fm.AsByte()) & 0xFF;
            if (fmMask == 0)
                return;
        }

        Vector128<short> rP2 = p2, rP1 = p1, rP0 = p0, rQ0 = q0, rQ1 = q1, rQ2 = q2;
        bool touchedP2Q2 = false, touchedP1Q1 = false;

        Vector128<short> flat8In = Vector128<short>.Zero;
        int flat8InMask = 0;
        if (wd >= 6)
        {
            Vector128<short> one = Vector128.Create((short)1);
            flat8In = Sse2.And(
                Sse2.And(CmpLe16(AbsDiff16(p2, p0), one), CmpLe16(absP1P0, one)),
                Sse2.And(CmpLe16(absQ1Q0, one), CmpLe16(AbsDiff16(q2, q0), one)));
            if (wd >= 8)
            {
                flat8In = Sse2.And(flat8In,
                    Sse2.And(CmpLe16(AbsDiff16(p3, p0), one), CmpLe16(AbsDiff16(q3, q0), one)));
            }
            flat8In = Sse2.And(flat8In, fm);
            flat8InMask = Sse2.MoveMask(flat8In.AsByte()) & 0xFF;
        }

        // Track remaining lanes that still need lower-tap filtering.
        Vector128<short> pending = fm;
        int pendingMask = fmMask;

        if (wd >= 16 && flat8InMask != 0)
        {
            Vector128<short> p6 = Load4BytesToInt16(ptr - (stride * 7));
            Vector128<short> p5 = Load4BytesToInt16(ptr - (stride * 6));
            Vector128<short> p4 = Load4BytesToInt16(ptr - (stride * 5));
            Vector128<short> q4 = Load4BytesToInt16(ptr + (stride * 4));
            Vector128<short> q5 = Load4BytesToInt16(ptr + (stride * 5));
            Vector128<short> q6 = Load4BytesToInt16(ptr + (stride * 6));

            Vector128<short> one = Vector128.Create((short)1);
            Vector128<short> flat8Out = Sse2.And(
                Sse2.And(
                    Sse2.And(CmpLe16(AbsDiff16(p6, p0), one), CmpLe16(AbsDiff16(p5, p0), one)),
                    CmpLe16(AbsDiff16(p4, p0), one)),
                Sse2.And(
                    Sse2.And(CmpLe16(AbsDiff16(q4, q0), one), CmpLe16(AbsDiff16(q5, q0), one)),
                    CmpLe16(AbsDiff16(q6, q0), one)));
            Vector128<short> m14 = Sse2.And(flat8In, flat8Out);
            if ((Sse2.MoveMask(m14.AsByte()) & 0xFF) != 0)
            {
                Vector128<short> r8 = Vector128.Create((short)8);
                // Common sliding sums matching exact C formula
                Vector128<short> sumMid = Sse2.Add(Sse2.Add(Sse2.Add(p3, p2), Sse2.Add(p1, p0)),
                                                   Sse2.Add(Sse2.Add(q0, q1), Sse2.Add(q2, q3)));
                Vector128<short> oP5 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(Sse2.MultiplyLow(p6, Vector128.Create((short)7)), Sse2.ShiftLeftLogical(Sse2.Add(p5, p4), 1)),
                             Sse2.Add(Sse2.Add(p3, p2), Sse2.Add(p1, p0))), q0), r8), 4);
                Vector128<short> oP4 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.MultiplyLow(p6, Vector128.Create((short)5)), Sse2.ShiftLeftLogical(Sse2.Add(Sse2.Add(p5, p4), p3), 1)),
                    Sse2.Add(Sse2.Add(p2, p1), Sse2.Add(p0, q0))), Sse2.Add(q1, r8)), 4);
                Vector128<short> oP3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.ShiftLeftLogical(p6, 2), Sse2.Add(p5, Sse2.ShiftLeftLogical(Sse2.Add(Sse2.Add(p4, p3), p2), 1))),
                    Sse2.Add(Sse2.Add(p1, p0), Sse2.Add(q0, q1))), Sse2.Add(q2, r8)), 4);
                Vector128<short> oP2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.MultiplyLow(p6, Vector128.Create((short)3)), Sse2.Add(p5, p4)),
                    Sse2.Add(sumMid, Sse2.Add(p2, p1))), Sse2.Add(p3, r8)), 4);
                Vector128<short> oP1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.ShiftLeftLogical(p6, 1), Sse2.Add(p5, p4)),
                    Sse2.Add(sumMid, Sse2.Add(p2, p1))), Sse2.Add(Sse2.Add(p0, q4), r8)), 4);
                Vector128<short> oP0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(p6, p5), Sse2.Add(p4, sumMid)),
                    Sse2.Add(p1, Sse2.Add(p0, q0))), Sse2.Add(Sse2.Add(q4, q5), r8)), 4);
                Vector128<short> oQ0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(p5, p4), sumMid),
                    Sse2.Add(p0, Sse2.Add(q0, q1))), Sse2.Add(Sse2.Add(q4, q5), Sse2.Add(q6, r8))), 4);
                Vector128<short> oQ1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(p4, sumMid),
                    Sse2.Add(q0, Sse2.Add(q1, q2))), Sse2.Add(Sse2.Add(q4, q5), Sse2.Add(Sse2.ShiftLeftLogical(q6, 1), r8))), 4);
                Vector128<short> oQ2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(sumMid, Sse2.Add(q1, q2)),
                    Sse2.Add(q3, Sse2.Add(q4, q5))), Sse2.Add(Sse2.MultiplyLow(q6, Vector128.Create((short)3)), r8)), 4);
                Vector128<short> oQ3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(p2, p1), Sse2.Add(p0, q0)),
                    Sse2.Add(Sse2.Add(q1, Sse2.ShiftLeftLogical(Sse2.Add(Sse2.Add(q2, q3), q4), 1)), q5)),
                    Sse2.Add(Sse2.ShiftLeftLogical(q6, 2), r8)), 4);
                Vector128<short> oQ4 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(p1, p0), Sse2.Add(q0, q1)),
                    Sse2.Add(q2, Sse2.ShiftLeftLogical(Sse2.Add(Sse2.Add(q3, q4), q5), 1))),
                    Sse2.Add(Sse2.MultiplyLow(q6, Vector128.Create((short)5)), r8)), 4);
                Vector128<short> oQ5 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(p0, Sse2.Add(q0, q1)),
                    Sse2.Add(Sse2.Add(q2, q3), Sse2.ShiftLeftLogical(Sse2.Add(q4, q5), 1))),
                    Sse2.Add(Sse2.MultiplyLow(q6, Vector128.Create((short)7)), r8)), 4);

                // Outer 6 rows are exclusively written by the 14-tap branch.
                Store4BytesMasked(ptr - (stride * 6), oP5, p5, m14);
                Store4BytesMasked(ptr - (stride * 5), oP4, p4, m14);
                Store4BytesMasked(ptr - (stride * 4), oP3, p3, m14);
                Store4BytesMasked(ptr + (stride * 3), oQ3, q3, m14);
                Store4BytesMasked(ptr + (stride * 4), oQ4, q4, m14);
                Store4BytesMasked(ptr + (stride * 5), oQ5, q5, m14);

                // Accumulate inner 6 rows to prevent later branches from clobbering mixed lanes.
                rP2 = Sse41.BlendVariable(rP2, oP2, m14);
                rP1 = Sse41.BlendVariable(rP1, oP1, m14);
                rP0 = Sse41.BlendVariable(rP0, oP0, m14);
                rQ0 = Sse41.BlendVariable(rQ0, oQ0, m14);
                rQ1 = Sse41.BlendVariable(rQ1, oQ1, m14);
                rQ2 = Sse41.BlendVariable(rQ2, oQ2, m14);
                touchedP2Q2 = true;
                touchedP1Q1 = true;

                pending = Sse2.AndNot(m14, pending);
                pendingMask = Sse2.MoveMask(pending.AsByte()) & 0xFF;
            }
        }

        if (pendingMask != 0 && wd >= 8 && flat8InMask != 0)
        {
            Vector128<short> m8 = Sse2.And(flat8In, pending);
            if ((Sse2.MoveMask(m8.AsByte()) & 0xFF) != 0)
            {
                Vector128<short> r4 = Vector128.Create((short)4);
                Vector128<short> s = Sse2.Add(Sse2.Add(p2, p1), Sse2.Add(p0, q0));
                Vector128<short> oP2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.MultiplyLow(p3, Vector128.Create((short)3)), p2), s), r4), 3);
                Vector128<short> oP1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.ShiftLeftLogical(p3, 1), p1), Sse2.Add(s, q1)), r4), 3);
                Vector128<short> oP0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(p3, p0), Sse2.Add(s, Sse2.Add(q1, q2))), r4), 3);
                Vector128<short> oQ0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(s, q0), Sse2.Add(Sse2.Add(q1, q2), q3)), r4), 3);
                Vector128<short> oQ1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(p1, p0), Sse2.Add(q0, q1)),
                    Sse2.Add(Sse2.Add(q1, q2), Sse2.ShiftLeftLogical(q3, 1))), r4), 3);
                Vector128<short> oQ2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(
                    Sse2.Add(Sse2.Add(p0, q0), Sse2.Add(q1, q2)),
                    Sse2.Add(q2, Sse2.MultiplyLow(q3, Vector128.Create((short)3)))), r4), 3);

                rP2 = Sse41.BlendVariable(rP2, oP2, m8);
                rP1 = Sse41.BlendVariable(rP1, oP1, m8);
                rP0 = Sse41.BlendVariable(rP0, oP0, m8);
                rQ0 = Sse41.BlendVariable(rQ0, oQ0, m8);
                rQ1 = Sse41.BlendVariable(rQ1, oQ1, m8);
                rQ2 = Sse41.BlendVariable(rQ2, oQ2, m8);
                touchedP2Q2 = true;
                touchedP1Q1 = true;

                pending = Sse2.AndNot(m8, pending);
                pendingMask = Sse2.MoveMask(pending.AsByte()) & 0xFF;
            }
        }
        else if (pendingMask != 0 && wd == 6 && flat8InMask != 0)
        {
            Vector128<short> m6 = Sse2.And(flat8In, pending);
            if ((Sse2.MoveMask(m6.AsByte()) & 0xFF) != 0)
            {
                Vector128<short> r4 = Vector128.Create((short)4);
                Vector128<short> p10 = Sse2.ShiftLeftLogical(Sse2.Add(p1, p0), 1);
                Vector128<short> q01 = Sse2.ShiftLeftLogical(Sse2.Add(q0, q1), 1);
                Vector128<short> oP1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(Sse2.MultiplyLow(p2, Vector128.Create((short)3)), p10), Sse2.Add(q0, r4)), 3);
                Vector128<short> oP0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(p2, p10), Sse2.Add(Sse2.ShiftLeftLogical(q0, 1), Sse2.Add(q1, r4))), 3);
                Vector128<short> oQ0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(p1, Sse2.ShiftLeftLogical(p0, 1)), Sse2.Add(q01, Sse2.Add(q2, r4))), 3);
                Vector128<short> oQ1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(p0, q01), Sse2.Add(Sse2.MultiplyLow(q2, Vector128.Create((short)3)), r4)), 3);

                rP1 = Sse41.BlendVariable(rP1, oP1, m6);
                rP0 = Sse41.BlendVariable(rP0, oP0, m6);
                rQ0 = Sse41.BlendVariable(rQ0, oQ0, m6);
                rQ1 = Sse41.BlendVariable(rQ1, oQ1, m6);
                touchedP1Q1 = true;

                pending = Sse2.AndNot(m6, pending);
                pendingMask = Sse2.MoveMask(pending.AsByte()) & 0xFF;
            }
        }

        if (pendingMask != 0)
        {
            // Normal 4-tap filter for remaining active lanes.
            Vector128<short> vh = Vector128.Create((short)hThresh);
            Vector128<short> hev = Sse2.Or(Sse2.CompareGreaterThan(absP1P0, vh), Sse2.CompareGreaterThan(absQ1Q0, vh));
            Vector128<short> diffMin = Vector128.Create((short)-128);
            Vector128<short> diffMax = Vector128.Create((short)127);

            Vector128<short> p1mQ1 = Sse2.Min(Sse2.Max(Sse2.Subtract(p1, q1), diffMin), diffMax);
            Vector128<short> f = Sse2.Add(Sse2.MultiplyLow(Sse2.Subtract(q0, p0), Vector128.Create((short)3)), Sse2.And(hev, p1mQ1));
            f = Sse2.Min(Sse2.Max(f, diffMin), diffMax);

            Vector128<short> f1 = Sse2.ShiftRightArithmetic(Sse2.Min(Sse2.Add(f, Vector128.Create((short)4)), diffMax), 3);
            Vector128<short> f2 = Sse2.ShiftRightArithmetic(Sse2.Min(Sse2.Add(f, Vector128.Create((short)3)), diffMax), 3);

            rP0 = Sse41.BlendVariable(rP0, Sse2.Add(p0, f2), pending);
            rQ0 = Sse41.BlendVariable(rQ0, Sse2.Subtract(q0, f1), pending);

            Vector128<short> notHev = Sse2.AndNot(hev, pending);
            if ((Sse2.MoveMask(notHev.AsByte()) & 0xFF) != 0)
            {
                Vector128<short> fh = Sse2.ShiftRightArithmetic(Sse2.Add(f1, Vector128.Create((short)1)), 1);
                rP1 = Sse41.BlendVariable(rP1, Sse2.Add(p1, fh), notHev);
                rQ1 = Sse41.BlendVariable(rQ1, Sse2.Subtract(q1, fh), notHev);
                touchedP1Q1 = true;
            }
        }

        Store4Bytes(ptr - stride, rP0);
        Store4Bytes(ptr, rQ0);
        if (touchedP1Q1)
        {
            Store4Bytes(ptr - (stride * 2), rP1);
            Store4Bytes(ptr + stride, rQ1);
        }
        if (touchedP2Q2)
        {
            Store4Bytes(ptr - (stride * 3), rP2);
            Store4Bytes(ptr + (stride * 2), rQ2);
        }
    }

    /// <summary>
    /// 8-bit 垂直邊界濾波：先對 4 列進行快速 <c>fm</c> 檢查；若均不需濾波立即返回。
    /// 若需濾波則走位元精確之指標迴圈（避免垂直 14-tap 大面積轉置之開銷）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterEdgeVByteFast(
        byte* ptr, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        // Quick branch-light pre-filter across 4 rows using raw pointers (no bounds checks, no generic dispatch).
        byte* row = ptr;
        for (int k = 0; k < 4; k++, row += stride)
        {
            int p1 = row[-2];
            int p0 = row[-1];
            int q0 = row[0];
            int q1 = row[1];
            if (Math.Abs(p1 - p0) > iLim || Math.Abs(q1 - q0) > iLim)
                continue;
            if ((Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) >> 1) > eLim)
                continue;

            int p2 = 0, q2 = 0, p3 = 0, q3 = 0;
            if (wd > 4)
            {
                p2 = row[-3];
                q2 = row[2];
                if (Math.Abs(p2 - p1) > iLim || Math.Abs(q2 - q1) > iLim) continue;
                if (wd > 6)
                {
                    p3 = row[-4];
                    q3 = row[3];
                    if (Math.Abs(p3 - p2) > iLim || Math.Abs(q3 - q2) > iLim) continue;
                }
            }

            bool flat8In = wd >= 6 &&
                           Math.Abs(p2 - p0) <= 1 && Math.Abs(p1 - p0) <= 1 &&
                           Math.Abs(q1 - q0) <= 1 && Math.Abs(q2 - q0) <= 1 &&
                           (wd < 8 || (Math.Abs(p3 - p0) <= 1 && Math.Abs(q3 - q0) <= 1));

            if (wd >= 16 && flat8In)
            {
                int p6 = row[-7], p5 = row[-6], p4 = row[-5];
                int q4 = row[4], q5 = row[5], q6 = row[6];
                if (Math.Abs(p6 - p0) <= 1 && Math.Abs(p5 - p0) <= 1 && Math.Abs(p4 - p0) <= 1 &&
                    Math.Abs(q4 - q0) <= 1 && Math.Abs(q5 - q0) <= 1 && Math.Abs(q6 - q0) <= 1)
                {
                    row[-6] = (byte)((p6 * 7 + p5 * 2 + p4 * 2 + p3 + p2 + p1 + p0 + q0 + 8) >> 4);
                    row[-5] = (byte)((p6 * 5 + p5 * 2 + p4 * 2 + p3 * 2 + p2 + p1 + p0 + q0 + q1 + 8) >> 4);
                    row[-4] = (byte)((p6 * 4 + p5 + p4 * 2 + p3 * 2 + p2 * 2 + p1 + p0 + q0 + q1 + q2 + 8) >> 4);
                    row[-3] = (byte)((p6 * 3 + p5 + p4 + p3 * 2 + p2 * 2 + p1 * 2 + p0 + q0 + q1 + q2 + q3 + 8) >> 4);
                    row[-2] = (byte)((p6 * 2 + p5 + p4 + p3 + p2 * 2 + p1 * 2 + p0 * 2 + q0 + q1 + q2 + q3 + q4 + 8) >> 4);
                    row[-1] = (byte)((p6 + p5 + p4 + p3 + p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + q2 + q3 + q4 + q5 + 8) >> 4);
                    row[0]  = (byte)((p5 + p4 + p3 + p2 + p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + q3 + q4 + q5 + q6 + 8) >> 4);
                    row[1]  = (byte)((p4 + p3 + p2 + p1 + p0 + q0 * 2 + q1 * 2 + q2 * 2 + q3 + q4 + q5 + q6 * 2 + 8) >> 4);
                    row[2]  = (byte)((p3 + p2 + p1 + p0 + q0 + q1 * 2 + q2 * 2 + q3 * 2 + q4 + q5 + q6 * 3 + 8) >> 4);
                    row[3]  = (byte)((p2 + p1 + p0 + q0 + q1 + q2 * 2 + q3 * 2 + q4 * 2 + q5 + q6 * 4 + 8) >> 4);
                    row[4]  = (byte)((p1 + p0 + q0 + q1 + q2 + q3 * 2 + q4 * 2 + q5 * 2 + q6 * 5 + 8) >> 4);
                    row[5]  = (byte)((p0 + q0 + q1 + q2 + q3 + q4 * 2 + q5 * 2 + q6 * 7 + 8) >> 4);
                    continue;
                }
            }

            if (wd >= 8 && flat8In)
            {
                row[-3] = (byte)((p3 * 3 + p2 * 2 + p1 + p0 + q0 + 4) >> 3);
                row[-2] = (byte)((p3 * 2 + p2 + p1 * 2 + p0 + q0 + q1 + 4) >> 3);
                row[-1] = (byte)((p3 + p2 + p1 + p0 * 2 + q0 + q1 + q2 + 4) >> 3);
                row[0]  = (byte)((p2 + p1 + p0 + q0 * 2 + q1 + q2 + q3 + 4) >> 3);
                row[1]  = (byte)((p1 + p0 + q0 + q1 * 2 + q2 + q3 * 2 + 4) >> 3);
                row[2]  = (byte)((p0 + q0 + q1 + q2 * 2 + q3 * 3 + 4) >> 3);
            }
            else if (wd == 6 && flat8In)
            {
                row[-2] = (byte)((p2 * 3 + p1 * 2 + p0 * 2 + q0 + 4) >> 3);
                row[-1] = (byte)((p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + 4) >> 3);
                row[0]  = (byte)((p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + 4) >> 3);
                row[1]  = (byte)((p0 + q0 * 2 + q1 * 2 + q2 * 3 + 4) >> 3);
            }
            else
            {
                bool hev = Math.Abs(p1 - p0) > hThresh || Math.Abs(q1 - q0) > hThresh;
                int f = Math.Clamp((3 * (q0 - p0)) + (hev ? Math.Clamp(p1 - q1, -128, 127) : 0), -128, 127);
                int f1 = Math.Min(f + 4, 127) >> 3;
                int f2 = Math.Min(f + 3, 127) >> 3;
                row[-1] = (byte)Math.Clamp(p0 + f2, 0, 255);
                row[0]  = (byte)Math.Clamp(q0 - f1, 0, 255);
                if (!hev)
                {
                    int fh = (f1 + 1) >> 1;
                    row[-2] = (byte)Math.Clamp(p1 + fh, 0, 255);
                    row[1]  = (byte)Math.Clamp(q1 - fh, 0, 255);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4BytesToInt16(byte* p) =>
        Sse41.ConvertToVector128Int16(Sse2.LoadScalarVector128((uint*)p).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4Bytes(byte* p, Vector128<short> val)
    {
        Vector128<byte> packed = Sse2.PackUnsignedSaturate(val, val);
        *(uint*)p = packed.AsUInt32().GetElement(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4BytesMasked(byte* p, Vector128<short> newVal, Vector128<short> oldVal, Vector128<short> mask)
    {
        Vector128<short> blended = Sse41.BlendVariable(oldVal, newVal, mask);
        Vector128<byte> packed = Sse2.PackUnsignedSaturate(blended, blended);
        *(uint*)p = packed.AsUInt32().GetElement(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> AbsDiff16(Vector128<short> a, Vector128<short> b) =>
        Ssse3.Abs(Sse2.Subtract(a, b)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> CmpLe16(Vector128<short> a, Vector128<short> b) =>
        Sse2.CompareEqual(Sse2.Max(a, b), b);

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void FilterEdgeHByteVector128(
        byte* ptr, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        Vector128<short> p1 = LfLoad4BytesToInt16V128(ptr - (stride * 2));
        Vector128<short> p0 = LfLoad4BytesToInt16V128(ptr - stride);
        Vector128<short> q0 = LfLoad4BytesToInt16V128(ptr);
        Vector128<short> q1 = LfLoad4BytesToInt16V128(ptr + stride);

        Vector128<short> viLim = Vector128.Create((short)iLim);
        Vector128<short> veLim = Vector128.Create((short)eLim);

        Vector128<short> absP1P0 = LfAbsDiff16V128(p1, p0);
        Vector128<short> absQ1Q0 = LfAbsDiff16V128(q1, q0);
        Vector128<short> absP0Q0 = LfAbsDiff16V128(p0, q0);
        Vector128<short> absP1Q1 = LfAbsDiff16V128(p1, q1);

        Vector128<short> fm = (LfCmpLe16V128(absP1P0, viLim) & LfCmpLe16V128(absQ1Q0, viLim)) &
                              LfCmpLe16V128((absP0Q0 << 1) + Vector128.ShiftRightLogical(absP1Q1, 1), veLim);
        if (!LfAnyLane4(fm))
            return;

        Vector128<short> p2 = default, q2 = default, p3 = default, q3 = default;
        if (wd > 4)
        {
            p2 = LfLoad4BytesToInt16V128(ptr - (stride * 3));
            q2 = LfLoad4BytesToInt16V128(ptr + (stride * 2));
            fm &= LfCmpLe16V128(LfAbsDiff16V128(p2, p1), viLim) & LfCmpLe16V128(LfAbsDiff16V128(q2, q1), viLim);
            if (wd > 6)
            {
                p3 = LfLoad4BytesToInt16V128(ptr - (stride * 4));
                q3 = LfLoad4BytesToInt16V128(ptr + (stride * 3));
                fm &= LfCmpLe16V128(LfAbsDiff16V128(p3, p2), viLim) & LfCmpLe16V128(LfAbsDiff16V128(q3, q2), viLim);
            }
            if (!LfAnyLane4(fm))
                return;
        }

        Vector128<short> rP2 = p2, rP1 = p1, rP0 = p0, rQ0 = q0, rQ1 = q1, rQ2 = q2;
        bool touchedP2Q2 = false, touchedP1Q1 = false;

        Vector128<short> flat8In = Vector128<short>.Zero;
        bool hasFlat8In = false;
        if (wd >= 6)
        {
            Vector128<short> one = Vector128.Create((short)1);
            flat8In = (LfCmpLe16V128(LfAbsDiff16V128(p2, p0), one) & LfCmpLe16V128(absP1P0, one)) &
                      (LfCmpLe16V128(absQ1Q0, one) & LfCmpLe16V128(LfAbsDiff16V128(q2, q0), one));
            if (wd >= 8)
            {
                flat8In &= LfCmpLe16V128(LfAbsDiff16V128(p3, p0), one) & LfCmpLe16V128(LfAbsDiff16V128(q3, q0), one);
            }
            flat8In &= fm;
            hasFlat8In = LfAnyLane4(flat8In);
        }

        Vector128<short> pending = fm;
        bool hasPending = true;

        if (wd >= 16 && hasFlat8In)
        {
            Vector128<short> p6 = LfLoad4BytesToInt16V128(ptr - (stride * 7));
            Vector128<short> p5 = LfLoad4BytesToInt16V128(ptr - (stride * 6));
            Vector128<short> p4 = LfLoad4BytesToInt16V128(ptr - (stride * 5));
            Vector128<short> q4 = LfLoad4BytesToInt16V128(ptr + (stride * 4));
            Vector128<short> q5 = LfLoad4BytesToInt16V128(ptr + (stride * 5));
            Vector128<short> q6 = LfLoad4BytesToInt16V128(ptr + (stride * 6));

            Vector128<short> one = Vector128.Create((short)1);
            Vector128<short> flat8Out =
                (LfCmpLe16V128(LfAbsDiff16V128(p6, p0), one) & LfCmpLe16V128(LfAbsDiff16V128(p5, p0), one) & LfCmpLe16V128(LfAbsDiff16V128(p4, p0), one)) &
                (LfCmpLe16V128(LfAbsDiff16V128(q4, q0), one) & LfCmpLe16V128(LfAbsDiff16V128(q5, q0), one) & LfCmpLe16V128(LfAbsDiff16V128(q6, q0), one));
            Vector128<short> m14 = flat8In & flat8Out;
            if (LfAnyLane4(m14))
            {
                Vector128<short> r8 = Vector128.Create((short)8);
                Vector128<short> c3 = Vector128.Create((short)3);
                Vector128<short> c5 = Vector128.Create((short)5);
                Vector128<short> c7 = Vector128.Create((short)7);
                Vector128<short> sumMid = ((p3 + p2) + (p1 + p0)) + ((q0 + q1) + (q2 + q3));
                Vector128<short> oP5 = Vector128.ShiftRightArithmetic(((((p6 * c7) + ((p5 + p4) << 1)) + ((p3 + p2) + (p1 + p0))) + q0) + r8, 4);
                Vector128<short> oP4 = Vector128.ShiftRightArithmetic((((p6 * c5) + (((p5 + p4) + p3) << 1)) + ((p2 + p1) + (p0 + q0))) + (q1 + r8), 4);
                Vector128<short> oP3 = Vector128.ShiftRightArithmetic((((p6 << 2) + (p5 + (((p4 + p3) + p2) << 1))) + ((p1 + p0) + (q0 + q1))) + (q2 + r8), 4);
                Vector128<short> oP2 = Vector128.ShiftRightArithmetic((((p6 * c3) + (p5 + p4)) + (sumMid + (p2 + p1))) + (p3 + r8), 4);
                Vector128<short> oP1 = Vector128.ShiftRightArithmetic((((p6 << 1) + (p5 + p4)) + (sumMid + (p2 + p1))) + ((p0 + q4) + r8), 4);
                Vector128<short> oP0 = Vector128.ShiftRightArithmetic((((p6 + p5) + (p4 + sumMid)) + (p1 + (p0 + q0))) + ((q4 + q5) + r8), 4);
                Vector128<short> oQ0 = Vector128.ShiftRightArithmetic((((p5 + p4) + sumMid) + (p0 + (q0 + q1))) + ((q4 + q5) + (q6 + r8)), 4);
                Vector128<short> oQ1 = Vector128.ShiftRightArithmetic(((p4 + sumMid) + (q0 + (q1 + q2))) + ((q4 + q5) + ((q6 << 1) + r8)), 4);
                Vector128<short> oQ2 = Vector128.ShiftRightArithmetic(((sumMid + (q1 + q2)) + (q3 + (q4 + q5))) + ((q6 * c3) + r8), 4);
                Vector128<short> oQ3 = Vector128.ShiftRightArithmetic((((p2 + p1) + (p0 + q0)) + (q1 + (((q2 + q3) + q4) << 1) + q5)) + ((q6 << 2) + r8), 4);
                Vector128<short> oQ4 = Vector128.ShiftRightArithmetic((((p1 + p0) + (q0 + q1)) + (q2 + (((q3 + q4) + q5) << 1))) + ((q6 * c5) + r8), 4);
                Vector128<short> oQ5 = Vector128.ShiftRightArithmetic(((p0 + (q0 + q1)) + ((q2 + q3) + ((q4 + q5) << 1))) + ((q6 * c7) + r8), 4);

                LfStore4BytesMaskedV128(ptr - (stride * 6), oP5, p5, m14);
                LfStore4BytesMaskedV128(ptr - (stride * 5), oP4, p4, m14);
                LfStore4BytesMaskedV128(ptr - (stride * 4), oP3, p3, m14);
                LfStore4BytesMaskedV128(ptr + (stride * 3), oQ3, q3, m14);
                LfStore4BytesMaskedV128(ptr + (stride * 4), oQ4, q4, m14);
                LfStore4BytesMaskedV128(ptr + (stride * 5), oQ5, q5, m14);

                rP2 = Vector128.ConditionalSelect(m14, oP2, rP2);
                rP1 = Vector128.ConditionalSelect(m14, oP1, rP1);
                rP0 = Vector128.ConditionalSelect(m14, oP0, rP0);
                rQ0 = Vector128.ConditionalSelect(m14, oQ0, rQ0);
                rQ1 = Vector128.ConditionalSelect(m14, oQ1, rQ1);
                rQ2 = Vector128.ConditionalSelect(m14, oQ2, rQ2);
                touchedP2Q2 = true;
                touchedP1Q1 = true;

                pending = Vector128.AndNot(pending, m14);
                hasPending = LfAnyLane4(pending);
            }
        }

        if (hasPending && wd >= 8 && hasFlat8In)
        {
            Vector128<short> m8 = flat8In & pending;
            if (LfAnyLane4(m8))
            {
                Vector128<short> r4 = Vector128.Create((short)4);
                Vector128<short> c3 = Vector128.Create((short)3);
                Vector128<short> s = (p2 + p1) + (p0 + q0);
                Vector128<short> oP2 = Vector128.ShiftRightArithmetic((((p3 * c3) + p2) + s) + r4, 3);
                Vector128<short> oP1 = Vector128.ShiftRightArithmetic((((p3 << 1) + p1) + (s + q1)) + r4, 3);
                Vector128<short> oP0 = Vector128.ShiftRightArithmetic(((p3 + p0) + (s + (q1 + q2))) + r4, 3);
                Vector128<short> oQ0 = Vector128.ShiftRightArithmetic(((s + q0) + ((q1 + q2) + q3)) + r4, 3);
                Vector128<short> oQ1 = Vector128.ShiftRightArithmetic((((p1 + p0) + (q0 + q1)) + ((q1 + q2) + (q3 << 1))) + r4, 3);
                Vector128<short> oQ2 = Vector128.ShiftRightArithmetic((((p0 + q0) + (q1 + q2)) + (q2 + (q3 * c3))) + r4, 3);

                rP2 = Vector128.ConditionalSelect(m8, oP2, rP2);
                rP1 = Vector128.ConditionalSelect(m8, oP1, rP1);
                rP0 = Vector128.ConditionalSelect(m8, oP0, rP0);
                rQ0 = Vector128.ConditionalSelect(m8, oQ0, rQ0);
                rQ1 = Vector128.ConditionalSelect(m8, oQ1, rQ1);
                rQ2 = Vector128.ConditionalSelect(m8, oQ2, rQ2);
                touchedP2Q2 = true;
                touchedP1Q1 = true;

                pending = Vector128.AndNot(pending, m8);
                hasPending = LfAnyLane4(pending);
            }
        }
        else if (hasPending && wd == 6 && hasFlat8In)
        {
            Vector128<short> m6 = flat8In & pending;
            if (LfAnyLane4(m6))
            {
                Vector128<short> r4 = Vector128.Create((short)4);
                Vector128<short> c3 = Vector128.Create((short)3);
                Vector128<short> p10 = (p1 + p0) << 1;
                Vector128<short> q01 = (q0 + q1) << 1;
                Vector128<short> oP1 = Vector128.ShiftRightArithmetic((((p2 * c3) + p10) + q0) + r4, 3);
                Vector128<short> oP0 = Vector128.ShiftRightArithmetic(((p2 + p10) + ((q0 << 1) + q1)) + r4, 3);
                Vector128<short> oQ0 = Vector128.ShiftRightArithmetic(((p1 + (p0 << 1)) + (q01 + q2)) + r4, 3);
                Vector128<short> oQ1 = Vector128.ShiftRightArithmetic(((p0 + q01) + (q2 * c3)) + r4, 3);

                rP1 = Vector128.ConditionalSelect(m6, oP1, rP1);
                rP0 = Vector128.ConditionalSelect(m6, oP0, rP0);
                rQ0 = Vector128.ConditionalSelect(m6, oQ0, rQ0);
                rQ1 = Vector128.ConditionalSelect(m6, oQ1, rQ1);
                touchedP1Q1 = true;

                pending = Vector128.AndNot(pending, m6);
                hasPending = LfAnyLane4(pending);
            }
        }

        if (hasPending)
        {
            Vector128<short> vh = Vector128.Create((short)hThresh);
            Vector128<short> hev = Vector128.GreaterThan(absP1P0, vh) | Vector128.GreaterThan(absQ1Q0, vh);
            Vector128<short> diffMin = Vector128.Create((short)-128);
            Vector128<short> diffMax = Vector128.Create((short)127);
            Vector128<short> p1mQ1 = Vector128.Min(Vector128.Max(p1 - q1, diffMin), diffMax);
            Vector128<short> f = ((q0 - p0) * Vector128.Create((short)3)) + (hev & p1mQ1);
            f = Vector128.Min(Vector128.Max(f, diffMin), diffMax);
            Vector128<short> f1 = Vector128.ShiftRightArithmetic(Vector128.Min(f + Vector128.Create((short)4), diffMax), 3);
            Vector128<short> f2 = Vector128.ShiftRightArithmetic(Vector128.Min(f + Vector128.Create((short)3), diffMax), 3);

            rP0 = Vector128.ConditionalSelect(pending, p0 + f2, rP0);
            rQ0 = Vector128.ConditionalSelect(pending, q0 - f1, rQ0);

            Vector128<short> notHev = Vector128.AndNot(pending, hev);
            if (LfAnyLane4(notHev))
            {
                Vector128<short> fh = Vector128.ShiftRightArithmetic(f1 + Vector128.Create((short)1), 1);
                rP1 = Vector128.ConditionalSelect(notHev, p1 + fh, rP1);
                rQ1 = Vector128.ConditionalSelect(notHev, q1 - fh, rQ1);
                touchedP1Q1 = true;
            }
        }

        LfStore4BytesV128(ptr - stride, rP0);
        LfStore4BytesV128(ptr, rQ0);
        if (touchedP1Q1)
        {
            LfStore4BytesV128(ptr - (stride * 2), rP1);
            LfStore4BytesV128(ptr + stride, rQ1);
        }
        if (touchedP2Q2)
        {
            LfStore4BytesV128(ptr - (stride * 3), rP2);
            LfStore4BytesV128(ptr + (stride * 2), rQ2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LfAnyLane4(Vector128<short> mask) =>
        mask.AsUInt64().GetElement(0) != 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LfLoad4BytesToInt16V128(byte* p)
    {
        Vector128<byte> b4 = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(p)).AsByte();
        return Sse2.IsSupported
            ? Sse2.UnpackLow(b4, Vector128<byte>.Zero).AsInt16()
            : Vector128.WidenLower(b4).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LfStore4BytesV128(byte* p, Vector128<short> val)
    {
        Vector128<byte> packed = Sse2.IsSupported
            ? Sse2.PackUnsignedSaturate(val, val)
            : Vector128.Narrow(Vector128.Min(Vector128.Max(val, Vector128<short>.Zero), Vector128.Create((short)255)).AsUInt16(), Vector128<ushort>.Zero);
        *(uint*)p = packed.AsUInt32().GetElement(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LfStore4BytesMaskedV128(byte* p, Vector128<short> newVal, Vector128<short> oldVal, Vector128<short> mask) =>
        LfStore4BytesV128(p, Vector128.ConditionalSelect(mask, newVal, oldVal));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LfAbsDiff16V128(Vector128<short> a, Vector128<short> b) =>
        Vector128.Max(a, b) - Vector128.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LfCmpLe16V128(Vector128<short> a, Vector128<short> b) =>
        Vector128.Equals(Vector128.Max(a, b), b);

    internal static void FilterEdgeHByteVector128ForTest(byte[] buf, int offset, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        fixed (byte* p = buf)
            FilterEdgeHByteVector128(p + offset, stride, eLim, iLim, hThresh, wd);
    }

    internal static void FilterEdgeVByteFastForTest(byte[] buf, int offset, int stride, int eLim, int iLim, int hThresh, int wd)
    {
        fixed (byte* p = buf)
            FilterEdgeVByteFast(p + offset, stride, eLim, iLim, hThresh, wd);
    }
}

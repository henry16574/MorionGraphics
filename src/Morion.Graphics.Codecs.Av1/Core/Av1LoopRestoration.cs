// Ported from dav1d 1.4.1 src/looprestoration_tmpl.c & src/lr_apply_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 迴圈還原濾波器（Wiener 7-tap 與 SGR 3×3 / 5×5 / 混合模式，對標 <c>dav1d/src/looprestoration_tmpl.c</c>）。</summary>
internal static unsafe partial class Av1LoopRestoration
{
    private const int RestUnitStride = 390; // 256 * 1.5 + 3 + 3

    private sealed class LrPlaneWork<TPixel> where TPixel : unmanaged
    {
        public Av1PlaneBuffer<TPixel> Dst = null!;
        public TPixel[] LpfLines = [];
        public int LpfWidth;
        public int Plane;
        public int SsX;
        public int SsY;
        public int W;
        public int H;
        public int UnitSize;
        public int Shift8;
        public int NCols;
        public int NRows;
    }

    private sealed class LrDispatchContext<TPixel> where TPixel : unmanaged
    {
        public readonly Av1FrameState<TPixel> State;
        public readonly LrPlaneWork<TPixel>?[] Planes = new LrPlaneWork<TPixel>?[3];
        public int End0;
        public int End1;
        public int BitDepth;
        public int MaxSample;

        public LrDispatchContext(Av1FrameState<TPixel> state, int bitDepth, int maxSample)
        {
            State = state;
            BitDepth = bitDepth;
            MaxSample = maxSample;
        }
    }

    /// <summary>對整張影格執行 Loop Restoration（必須使用 CDEF 前保存的 4 行 Stripe 邊界快照）。</summary>
    public static unsafe void Apply<TPixel>(Av1FrameState<TPixel> st, Av1PreCdefBoundaries<TPixel>? preCdef)
        where TPixel : unmanaged
    {
        if (st.RestorePlanes == 0 || preCdef is null)
            return;

        int bitDepth = st.Seq.BitDepth;
        int maxSample = st.MaxSample;
        int totalTasks = 0;
        long totalPixels = 0;
        var ctx = new LrDispatchContext<TPixel>(st, bitDepth, maxSample);
        int planeCount = st.SrSb128W * st.Sb128H * 4;

        try
        {
            for (int p = 0; p < 3; p++)
            {
                if (((st.RestorePlanes >> p) & 1) == 0) continue;
                if (p != 0 && st.IsMono) continue;

                Av1PlaneBuffer<TPixel>? plane = p switch { 0 => st.PlaneY, 1 => st.PlaneU, _ => st.PlaneV };
                if (plane is null) continue;

                int planeBase = p * planeCount;
                bool anyActive = false;
                for (int i = 0; i < planeCount; i++)
                {
                    if (st.LrUnits[planeBase + i].Type != Av1RestorationType.None)
                    {
                        anyActive = true;
                        break;
                    }
                }
                if (!anyActive) continue;

                int ssX = p != 0 ? st.SubX : 0;
                int ssY = p != 0 ? st.SubY : 0;
                int w = (st.UpscaledWidth + ssX) >> ssX;
                int h = (st.Height + ssY) >> ssY;
                int unitLog2 = st.Fh.RestorationUnitSizeLog2[p != 0 ? 1 : 0];
                int unitSize = 1 << unitLog2;
                int halfUnit = unitSize >> 1;
                int nCols = Math.Max(1, (w + halfUnit) >> unitLog2);
                int nRows = Math.Max(1, (h + halfUnit) >> unitLog2);

                ctx.Planes[p] = new LrPlaneWork<TPixel>
                {
                    Dst = plane,
                    LpfLines = p switch { 0 => preCdef.LinesY, 1 => preCdef.LinesU, _ => preCdef.LinesV },
                    LpfWidth = p == 0 ? preCdef.WidthY : preCdef.WidthUv,
                    Plane = p,
                    SsX = ssX,
                    SsY = ssY,
                    W = w,
                    H = h,
                    UnitSize = unitSize,
                    Shift8 = 8 >> ssY,
                    NCols = nCols,
                    NRows = nRows
                };

                totalTasks += nRows;
                totalPixels += (long)w * h;
            }

            if (totalTasks == 0) return;
            ctx.End0 = ctx.Planes[0]?.NRows ?? 0;
            ctx.End1 = ctx.End0 + (ctx.Planes[1]?.NRows ?? 0);

            if (totalTasks >= 2 && totalPixels >= 131072)
            {
                Av1WorkerPool.Shared.ParallelFor(totalTasks, &RunLrTask<TPixel>, ctx, 0);
            }
            else
            {
                for (int t = 0; t < totalTasks; t++)
                    RunLrTask<TPixel>(t, ctx, 0);
            }
        }
        finally
        {
        }
    }

    private static void RunLrTask<TPixel>(int taskIdx, object? ctxObj, nint _) where TPixel : unmanaged
    {
        var d = (LrDispatchContext<TPixel>)ctxObj!;
        int r;
        LrPlaneWork<TPixel> pw;
        if (taskIdx < d.End0)
        {
            pw = d.Planes[0]!;
            r = taskIdx;
        }
        else if (taskIdx < d.End1)
        {
            pw = d.Planes[1]!;
            r = taskIdx - d.End0;
        }
        else
        {
            pw = d.Planes[2]!;
            r = taskIdx - d.End1;
        }

        Av1FrameState<TPixel> st = d.State;
        Span<TPixel> dst = pw.Dst.Span;
        int stride = pw.Dst.Stride;
        int origin = pw.Dst.OriginOffset;
        int unitSize = pw.UnitSize;
        int w = pw.W, h = pw.H, ssX = pw.SsX, ssY = pw.SsY;
        int y0 = r == 0 ? 0 : (r * unitSize) - pw.Shift8;
        int y1 = r + 1 == pw.NRows ? h : Math.Min(h, ((r + 1) * unitSize) - pw.Shift8);
        int uh = y1 - y0;
        int alignedY = (r * unitSize) << ssY;

        // Zero-copy: maintain only the rightmost 3 unmodified columns of unit c-1!
        TPixel[] prevLeft3 = ArrayPool<TPixel>.Shared.Rent(Math.Max(1, uh * 3));
        TPixel[] nextLeft3 = ArrayPool<TPixel>.Shared.Rent(Math.Max(1, uh * 3));
        short[]? reusableHor = typeof(TPixel) == typeof(byte) ? ArrayPool<short>.Shared.Rent(Math.Max(1, ((64 >> ssY) + 6) * Math.Min(pw.W, (int)(unitSize * 1.5)))) : null;
        try
        {
            for (int c = 0; c < pw.NCols; c++)
            {
                int x0 = c * unitSize;
                int x1 = c + 1 == pw.NCols ? w : Math.Min(w, x0 + unitSize);
                int uw = x1 - x0;
                int alignedX = x0 << ssX;

                // Snapshot rightmost 3 columns of this unit before filtering overwrites dst.
                if (c + 1 < pw.NCols)
                {
                    int copyCols = Math.Min(3, uw);
                    int srcColOff = x0 + uw - 3;
                    for (int j = 0; j < uh; j++)
                    {
                        int sRow = origin + ((y0 + j) * stride) + srcColOff;
                        for (int k = 0; k < 3; k++)
                            nextLeft3[(j * 3) + k] = dst[sRow + Math.Max(0, k - (3 - copyCols))];
                    }
                }

                int sb128x = alignedX >> 7;
                int sb128y = alignedY >> 7;
                int uIdx = (((alignedY >> 6) & 1) << 1) + ((alignedX >> 6) & 1);
                if (sb128x < st.SrSb128W && sb128y < st.Sb128H)
                {
                    Av1RestorationUnit lr = st.LrUnits[st.GetLrUnitIndex(pw.Plane, sb128x, sb128y, uIdx)];
                    if (lr.Type != Av1RestorationType.None)
                        ApplyUnitStripes(dst, prevLeft3, origin, stride, pw.LpfLines, pw.LpfWidth, x0, y0, uw, uh, w, h, ssY, lr, d.BitDepth, d.MaxSample, reusableHor);
                }

                (prevLeft3, nextLeft3) = (nextLeft3, prevLeft3);
            }
        }
        finally
        {
            if (reusableHor is not null) ArrayPool<short>.Shared.Return(reusableHor);
            ArrayPool<TPixel>.Shared.Return(prevLeft3);
            ArrayPool<TPixel>.Shared.Return(nextLeft3);
        }
    }

    private static void ApplyUnitStripes<TPixel>(
        Span<TPixel> dst, ReadOnlySpan<TPixel> left3, int origin, int stride,
        ReadOnlySpan<TPixel> lpfLines, int lpfWidth,
        int ux0, int uy0, int uw, int uh, int frameW, int frameH, int ssY,
        Av1RestorationUnit lr, int bitDepth, int maxSample, short[]? reusableHor = null)
        where TPixel : unmanaged
    {
        int stripeMaxH = 64 >> ssY;
        int firstStripeEnd = 56 >> ssY;
        int y = uy0;
        int yEnd = uy0 + uh;
        int stripeIdx = y < firstStripeEnd ? 0 : 1 + ((y - firstStripeEnd) / stripeMaxH);

        while (y < yEnd)
        {
            int nextBoundary = firstStripeEnd + (stripeIdx * stripeMaxH);
            int curEnd = Math.Min(yEnd, Math.Min(frameH, nextBoundary));
            int sh = curEnd - y;
            if (sh <= 0) break;

            bool haveTop = y > 0;
            bool haveBottom = curEnd < frameH;
            bool haveLeft = ux0 > 0;
            bool haveRight = ux0 + uw < frameW;

            int topLpfRow = Math.Max(0, stripeIdx - 1);
            int botLpfRow = Math.Min(Math.Max(0, (lpfLines.Length / (4 * Math.Max(1, lpfWidth))) - 1), stripeIdx);

            int[]? tmpRent = ArrayPool<int>.Shared.Rent((sh + 6) * RestUnitStride);
            try
            {
                Span<int> tmp = tmpRent.AsSpan(0, (sh + 6) * RestUnitStride);
                BuildPaddedStripe(tmp, dst, left3, y - uy0, origin, stride, lpfLines, lpfWidth, ux0, y, uw, sh, topLpfRow, botLpfRow, haveLeft, haveRight, haveTop, haveBottom);

                if (lr.Type == Av1RestorationType.Wiener)
                    ApplyWienerStripe(dst, origin, stride, tmp, ux0, y, uw, sh, lr, bitDepth, maxSample, reusableHor);
                else
                    ApplySgrStripe(dst, origin, stride, tmp, ux0, y, uw, sh, lr, bitDepth, maxSample);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(tmpRent);
            }

            y = curEnd;
            stripeIdx++;
        }
    }

    private static void BuildPaddedStripe<TPixel>(
        Span<int> tmp, ReadOnlySpan<TPixel> src, ReadOnlySpan<TPixel> left3, int leftRowOffset, int origin, int stride,
        ReadOnlySpan<TPixel> lpfLines, int lpfWidth,
        int x0, int y0, int uw, int sh, int topLpfRow, int botLpfRow,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom)
        where TPixel : unmanaged
    {
        int xL = haveLeft ? -3 : 0;
        int xR = uw + (haveRight ? 3 : 0);

        // Interior rows read directly from dst; left 3 cols read from saved unmodified left3.
        for (int j = 0; j < sh; j++)
        {
            int dstRow = (j + 3) * RestUnitStride;
            int sRow = origin + ((y0 + j) * stride) + x0;
            if (haveLeft)
            {
                int lOff = (leftRowOffset + j) * 3;
                tmp[dstRow + 0] = ReadPx(left3, lOff + 0);
                tmp[dstRow + 1] = ReadPx(left3, lOff + 1);
                tmp[dstRow + 2] = ReadPx(left3, lOff + 2);
            }
            for (int x = 0; x < xR; x++) tmp[dstRow + 3 + x] = ReadPx(src, sRow + x);
            if (!haveLeft)
            {
                int lv = tmp[dstRow + 3];
                tmp[dstRow] = tmp[dstRow + 1] = tmp[dstRow + 2] = lv;
            }
            if (!haveRight)
            {
                int rv = tmp[dstRow + 3 + uw - 1];
                tmp[dstRow + 3 + uw] = tmp[dstRow + 4 + uw] = tmp[dstRow + 5 + uw] = rv;
            }
        }

        // Top 3 rows (from pre-CDEF boundary snapshot rows 0, 1 if haveTop -> yBoundary - 2, yBoundary - 1)
        int topSrcRow1 = (topLpfRow * 4 + 0) * lpfWidth;
        int topSrcRow2 = (topLpfRow * 4 + 1) * lpfWidth;
        for (int x = xL; x < xR; x++)
        {
            int cx = Math.Clamp(x0 + x, 0, lpfWidth - 1);
            int v1 = haveTop && topSrcRow1 + cx < lpfLines.Length ? ReadPx(lpfLines, topSrcRow1 + cx) : tmp[(3 * RestUnitStride) + 3 + x];
            int v2 = haveTop && topSrcRow2 + cx < lpfLines.Length ? ReadPx(lpfLines, topSrcRow2 + cx) : tmp[(3 * RestUnitStride) + 3 + x];
            tmp[3 + x] = v1;
            tmp[RestUnitStride + 3 + x] = v1;
            tmp[(2 * RestUnitStride) + 3 + x] = v2;
        }

        // Bottom 3 rows (from pre-CDEF boundary snapshot rows 2, 3 of botLpfRow if haveBottom -> yBoundary, yBoundary + 1)
        int botSrcRow1 = (botLpfRow * 4 + 2) * lpfWidth;
        int botSrcRow2 = (botLpfRow * 4 + 3) * lpfWidth;
        for (int x = xL; x < xR; x++)
        {
            int cx = Math.Clamp(x0 + x, 0, lpfWidth - 1);
            int lastRow = ((sh + 2) * RestUnitStride) + 3 + x;
            int v1 = haveBottom && botSrcRow1 + cx < lpfLines.Length ? ReadPx(lpfLines, botSrcRow1 + cx) : tmp[lastRow];
            int v2 = haveBottom && botSrcRow2 + cx < lpfLines.Length ? ReadPx(lpfLines, botSrcRow2 + cx) : tmp[lastRow];
            tmp[((sh + 3) * RestUnitStride) + 3 + x] = v1;
            tmp[((sh + 4) * RestUnitStride) + 3 + x] = v2;
            tmp[((sh + 5) * RestUnitStride) + 3 + x] = v2;
        }

        // Pad left/right corners of top/bottom border rows
        for (int r = 0; r < sh + 6; r++)
        {
            if (r >= 3 && r < sh + 3) continue;
            int row = r * RestUnitStride;
            if (!haveLeft) tmp[row] = tmp[row + 1] = tmp[row + 2] = tmp[row + 3];
            if (!haveRight) tmp[row + 3 + uw] = tmp[row + 4 + uw] = tmp[row + 5 + uw] = tmp[row + 2 + uw];
        }
    }

    internal static void ApplyWienerStripe<TPixel>(
        Span<TPixel> dst, int origin, int stride, ReadOnlySpan<int> tmp,
        int x0, int y0, int w, int h, Av1RestorationUnit lr, int bitDepth, int maxSample, short[]? reusableHor = null)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Avx2.IsSupported)
        {
            ApplyWienerStripeByteAvx2(MemoryMarshal.Cast<TPixel, byte>(dst), origin, stride, tmp, x0, y0, w, h, lr, reusableHor);
            return;
        }
        if (!Avx2.IsSupported && typeof(TPixel) == typeof(byte) && bitDepth == 8 && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
        {
            ApplyWienerStripeByteVector128(MemoryMarshal.Cast<TPixel, byte>(dst), origin, stride, tmp, x0, y0, w, h, lr, reusableHor);
            return;
        }

        Span<int> fh = stackalloc int[7];
        fh[0] = fh[6] = lr.FilterH0;
        fh[1] = fh[5] = lr.FilterH1;
        fh[2] = fh[4] = lr.FilterH2;
        fh[3] = 128 - ((fh[0] + fh[1] + fh[2]) * 2);

        Span<int> fv = stackalloc int[7];
        fv[0] = fv[6] = lr.FilterV0;
        fv[1] = fv[5] = lr.FilterV1;
        fv[2] = fv[4] = lr.FilterV2;
        fv[3] = 128 - ((fv[0] + fv[1] + fv[2]) * 2);

        int roundBitsH = 3 + (bitDepth == 12 ? 2 : 0);
        int roundOffH = 1 << (roundBitsH - 1);
        int clipLim = (1 << (bitDepth + 8 - roundBitsH)) - 1;
        int roundBitsV = 11 - (bitDepth == 12 ? 2 : 0);
        int roundOffV = 1 << (roundBitsV - 1);
        int roundOffset = 1 << (bitDepth + roundBitsV - 1);

        int[] horRent = ArrayPool<int>.Shared.Rent((h + 6) * w);
        try
        {
            Span<int> hor = horRent.AsSpan(0, (h + 6) * w);
            for (int j = 0; j < h + 6; j++)
            {
                int tRow = j * RestUnitStride;
                int hRow = j * w;
                for (int i = 0; i < w; i++)
                {
                    int sum = 1 << (bitDepth + 6);
                    for (int k = 0; k < 7; k++) sum += tmp[tRow + i + k] * fh[k];
                    hor[hRow + i] = Math.Clamp((sum + roundOffH) >> roundBitsH, 0, clipLim);
                }
            }

            for (int j = 0; j < h; j++)
            {
                int dRow = origin + ((y0 + j) * stride) + x0;
                for (int i = 0; i < w; i++)
                {
                    int sum = -roundOffset;
                    for (int k = 0; k < 7; k++) sum += hor[((j + k) * w) + i] * fv[k];
                    WritePx(dst, dRow + i, Av1Constants.ClipBitDepth((sum + roundOffV) >> roundBitsV, maxSample));
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(horRent);
        }
    }

    internal static void ApplySgrStripe<TPixel>(
        Span<TPixel> dst, int origin, int stride, ReadOnlySpan<int> tmp,
        int x0, int y0, int w, int h, Av1RestorationUnit lr, int bitDepth, int maxSample)
        where TPixel : unmanaged
    {
        int sgrIdx = Math.Clamp((int)lr.SgrIdx, 0, 15);
        int s0 = Av1Tables.SgrParams[sgrIdx * 2];
        int s1 = Av1Tables.SgrParams[(sgrIdx * 2) + 1];
        int w0 = lr.SgrX0;
        int w1 = 128 - (lr.SgrX0 + lr.SgrX1);
        int bdm8 = bitDepth - 8;

        int[]? d0 = s0 != 0 ? ArrayPool<int>.Shared.Rent(h * w) : null;
        int[]? d1 = s1 != 0 ? ArrayPool<int>.Shared.Rent(h * w) : null;
        try
        {
            if (d0 is not null) RunSelfGuided(d0, tmp, w, h, n: 25, (uint)s0, bdm8);
            if (d1 is not null) RunSelfGuided(d1, tmp, w, h, n: 9, (uint)s1, bdm8);

            if (typeof(TPixel) == typeof(byte) && bitDepth == 8 && Avx2.IsSupported)
            {
                fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                fixed (int* pD0 = d0)
                fixed (int* pD1 = d1)
                {
                    BlendSgrByteAvx2(pDst, origin, stride, x0, y0, w, h, d0 is not null ? pD0 : null, d1 is not null ? pD1 : null, w0, w1);
                }
            }
            else if (!Avx2.IsSupported && typeof(TPixel) == typeof(byte) && bitDepth == 8 && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
            {
                fixed (byte* pDst = MemoryMarshal.Cast<TPixel, byte>(dst))
                fixed (int* pD0 = d0)
                fixed (int* pD1 = d1)
                {
                    BlendSgrByteVector128(pDst, origin, stride, x0, y0, w, h, d0 is not null ? pD0 : null, d1 is not null ? pD1 : null, w0, w1);
                }
            }
            else
            {
                for (int j = 0; j < h; j++)
                {
                    int dRow = origin + ((y0 + j) * stride) + x0;
                    int fRow = j * w;
                    for (int i = 0; i < w; i++)
                    {
                        int v = (d0 is not null ? w0 * d0[fRow + i] : 0) + (d1 is not null ? w1 * d1[fRow + i] : 0);
                        int cur = ReadPx(dst, dRow + i);
                        WritePx(dst, dRow + i, Av1Constants.ClipBitDepth(cur + ((v + 1024) >> 11), maxSample));
                    }
                }
            }
        }
        finally
        {
            if (d0 is not null) ArrayPool<int>.Shared.Return(d0);
            if (d1 is not null) ArrayPool<int>.Shared.Return(d1);
        }
    }

    private static void RunSelfGuided(Span<int> outDiff, ReadOnlySpan<int> src, int w, int h, int n, uint s, int bdm8)
    {
        uint oneByX = n == 25 ? 164u : 455u;
        int step = n == 25 ? 2 : 1;
        int bw = w + 6, bh = h + 6;
        int[] sumArr = ArrayPool<int>.Shared.Rent(bh * RestUnitStride);
        int[] sqArr = ArrayPool<int>.Shared.Rent(bh * RestUnitStride);
        try
        {
            Span<int> sum = sumArr.AsSpan(0, bh * RestUnitStride);
            Span<int> sq = sqArr.AsSpan(0, bh * RestUnitStride);
            sum.Clear(); sq.Clear();

            if (Avx2.IsSupported)
            {
                fixed (int* pSq = sq)
                fixed (int* pSum = sum)
                fixed (int* pSrc = &MemoryMarshal.GetReference(src))
                {
                    if (n == 25) BoxSum5Avx2(pSq, pSum, pSrc, bw, bh);
                    else BoxSum3Avx2(pSq, pSum, pSrc, bw, bh);
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                fixed (int* pSq = sq)
                fixed (int* pSum = sum)
                fixed (int* pSrc = &MemoryMarshal.GetReference(src))
                {
                    if (n == 25) BoxSum5Vector128(pSq, pSum, pSrc, bw, bh);
                    else BoxSum3Vector128(pSq, pSum, pSrc, bw, bh);
                }
            }
            else
            {
                if (n == 25) BoxSum5(sq, sum, src, bw, bh);
                else BoxSum3(sq, sum, src, bw, bh);
            }

            int aBase = (3 * RestUnitStride) + 3;
            for (int j = -1; j < h + 1; j += step)
            {
                int row = aBase + (j * RestUnitStride);
                for (int i = -1; i < w + 1; i++)
                {
                    int a = (sq[row + i] + (bdm8 > 0 ? (1 << ((2 * bdm8) - 1)) : 0)) >> (2 * bdm8);
                    int b = (sum[row + i] + (bdm8 > 0 ? (1 << (bdm8 - 1)) : 0)) >> bdm8;
                    uint p = (uint)Math.Max((a * n) - (b * b), 0);
                    uint z = (uint)(((ulong)p * s + (1u << 19)) >> 20);
                    uint x = Av1Tables.SgrXByX[Math.Min((int)z, 255)];
                    sq[row + i] = (int)(((ulong)x * (uint)sum[row + i] * oneByX + (1u << 11)) >> 12);
                    sum[row + i] = (int)x;
                }
            }

            int srcBase = (3 * RestUnitStride) + 3;
            int outIdx = 0;
            for (int j = 0; j < h; j++)
            {
                int rB = aBase + (j * RestUnitStride);
                int rS = srcBase + (j * RestUnitStride);
                for (int i = 0; i < w; i++)
                {
                    if (n == 25)
                    {
                        if ((j & 1) == 0)
                        {
                            int a = ((sum[rB + i - RestUnitStride] + sum[rB + i + RestUnitStride]) * 6) +
                                    ((sum[rB + i - 1 - RestUnitStride] + sum[rB + i - 1 + RestUnitStride] + sum[rB + i + 1 - RestUnitStride] + sum[rB + i + 1 + RestUnitStride]) * 5);
                            int b = ((sq[rB + i - RestUnitStride] + sq[rB + i + RestUnitStride]) * 6) +
                                    ((sq[rB + i - 1 - RestUnitStride] + sq[rB + i - 1 + RestUnitStride] + sq[rB + i + 1 - RestUnitStride] + sq[rB + i + 1 + RestUnitStride]) * 5);
                            outDiff[outIdx++] = (b - (a * src[rS + i]) + 256) >> 9;
                        }
                        else
                        {
                            int a = (sum[rB + i] * 6) + ((sum[rB + i - 1] + sum[rB + i + 1]) * 5);
                            int b = (sq[rB + i] * 6) + ((sq[rB + i - 1] + sq[rB + i + 1]) * 5);
                            outDiff[outIdx++] = (b - (a * src[rS + i]) + 128) >> 8;
                        }
                    }
                    else
                    {
                        int a = ((sum[rB + i] + sum[rB + i - 1] + sum[rB + i + 1] + sum[rB + i - RestUnitStride] + sum[rB + i + RestUnitStride]) * 4) +
                                ((sum[rB + i - 1 - RestUnitStride] + sum[rB + i - 1 + RestUnitStride] + sum[rB + i + 1 - RestUnitStride] + sum[rB + i + 1 + RestUnitStride]) * 3);
                        int b = ((sq[rB + i] + sq[rB + i - 1] + sq[rB + i + 1] + sq[rB + i - RestUnitStride] + sq[rB + i + RestUnitStride]) * 4) +
                                ((sq[rB + i - 1 - RestUnitStride] + sq[rB + i - 1 + RestUnitStride] + sq[rB + i + 1 - RestUnitStride] + sq[rB + i + 1 + RestUnitStride]) * 3);
                        outDiff[outIdx++] = (b - (a * src[rS + i]) + 256) >> 9;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(sumArr);
            ArrayPool<int>.Shared.Return(sqArr);
        }
    }

    private static void BoxSum3(Span<int> sq, Span<int> sum, ReadOnlySpan<int> src, int w, int h)
    {
        for (int x = 1; x < w - 1; x++)
        {
            int a = src[RestUnitStride + x], a2 = a * a;
            int b = src[(2 * RestUnitStride) + x], b2 = b * b;
            for (int y = 2; y < h - 2; y++)
            {
                int c = src[((y + 1) * RestUnitStride) + x], c2 = c * c;
                int idx = (y * RestUnitStride) + x;
                sum[idx] = a + b + c; sq[idx] = a2 + b2 + c2;
                a = b; a2 = b2; b = c; b2 = c2;
            }
        }
        for (int y = 2; y < h - 2; y++)
        {
            int row = y * RestUnitStride;
            int a = sum[row + 1], a2 = sq[row + 1];
            int b = sum[row + 2], b2 = sq[row + 2];
            for (int x = 2; x < w - 2; x++)
            {
                int c = sum[row + x + 1], c2 = sq[row + x + 1];
                sum[row + x] = a + b + c; sq[row + x] = a2 + b2 + c2;
                a = b; a2 = b2; b = c; b2 = c2;
            }
        }
    }

    private static void BoxSum5(Span<int> sq, Span<int> sum, ReadOnlySpan<int> src, int w, int h)
    {
        for (int x = 0; x < w; x++)
        {
            int a = src[x], a2 = a * a;
            int b = src[RestUnitStride + x], b2 = b * b;
            int c = src[(2 * RestUnitStride) + x], c2 = c * c;
            int d = src[(3 * RestUnitStride) + x], d2 = d * d;
            for (int y = 2; y < h - 2; y++)
            {
                int e = src[((y + 2) * RestUnitStride) + x], e2 = e * e;
                int idx = (y * RestUnitStride) + x;
                sum[idx] = a + b + c + d + e; sq[idx] = a2 + b2 + c2 + d2 + e2;
                a = b; a2 = b2; b = c; b2 = c2; c = d; c2 = d2; d = e; d2 = e2;
            }
        }
        for (int y = 2; y < h - 2; y++)
        {
            int row = y * RestUnitStride;
            int a = sum[row], a2 = sq[row];
            int b = sum[row + 1], b2 = sq[row + 1];
            int c = sum[row + 2], c2 = sq[row + 2];
            int d = sum[row + 3], d2 = sq[row + 3];
            for (int x = 2; x < w - 2; x++)
            {
                int e = sum[row + x + 2], e2 = sq[row + x + 2];
                sum[row + x] = a + b + c + d + e; sq[row + x] = a2 + b2 + c2 + d2 + e2;
                a = b; a2 = b2; b = c; b2 = c2; c = d; c2 = d2; d = e; d2 = e2;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPx<TPixel>(ReadOnlySpan<TPixel> buf, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx)))
            : Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePx<TPixel>(Span<TPixel> buf, int idx, int value) where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
            Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (byte)value;
        else
            Unsafe.As<TPixel, ushort>(ref MemoryMarshal.GetReference(buf.Slice(idx))) = (ushort)value;
    }
}

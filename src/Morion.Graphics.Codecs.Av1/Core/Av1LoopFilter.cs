// Ported from dav1d 1.4.1 src/loopfilter_tmpl.c & src/lf_mask.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 Deblocking 迴圈濾波器（4/6/8/14-tap、Luma V→H → Chroma V→H、對標 <c>dav1d/src/loopfilter_tmpl.c</c>）。</summary>
internal static unsafe partial class Av1LoopFilter
{
    private struct LfDispatch
    {
        public byte* ELut;
        public byte* ILut;
        public int BitDepthMin8;
        public int MaxSample;
        public int Band;
        public int CountY;
        public int CountU;
        public bool IsVertical;
    }

    /// <summary>依據 AV1 sharpness（0..7）建置 <c>E</c>（outer limit）與 <c>I</c>（interior limit）查找表（對標 <c>dav1d_calc_eih</c>）。</summary>
    public static void BuildLimitLut(int sharpness, Span<byte> eLut, Span<byte> iLut)
    {
        for (int level = 0; level < 64; level++)
        {
            int limit = level;
            if (sharpness > 0)
            {
                limit >>= (sharpness + 3) >> 2;
                limit = Math.Min(limit, 9 - sharpness);
            }
            limit = Math.Max(limit, 1);
            iLut[level] = (byte)limit;
            eLut[level] = (byte)((2 * (level + 2)) + limit);
        }
    }

    /// <summary>對單一 SB 列區間執行垂直去區塊濾波（供 Wavefront 平行重疊呼叫）。</summary>
    internal static void ApplyRowBandV<TPixel>(Av1FrameState<TPixel> st, int byStart, int byEnd, byte* eLut, byte* iLut)
        where TPixel : unmanaged
    {
        int bitDepthMin8 = st.Seq.BitDepth - 8;
        int maxSample = st.MaxSample;
        bool hasUv = !st.IsMono && st.PlaneU is not null && st.PlaneV is not null;
        bool doU = hasUv && st.Fh.LfLevel[2] != 0;
        bool doV = hasUv && st.Fh.LfLevel[3] != 0;
        int ssY = st.SubY;
        int cbh4 = (st.Bh4 + ssY) >> ssY;

        for (int by = byStart; by < byEnd; by++)
            FilterLumaVRow(st, by, eLut, iLut, bitDepthMin8, maxSample);

        if (doU || doV)
        {
            int cbyStart = byStart >> ssY;
            int cbyEnd = Math.Min(cbh4, (byEnd + ssY) >> ssY);
            if (doU) for (int cby = cbyStart; cby < cbyEnd; cby++) FilterUvVRow(st, 0, cby, eLut, iLut, bitDepthMin8, maxSample);
            if (doV) for (int cby = cbyStart; cby < cbyEnd; cby++) FilterUvVRow(st, 1, cby, eLut, iLut, bitDepthMin8, maxSample);
        }
    }

    /// <summary>對整張已解碼影格執行規格順序之 Deblocking（Y-V → Y-H → UV-V → UV-H，可跳過 Wavefront 已完成列）。</summary>
    public static void Apply<TPixel>(Av1FrameState<TPixel> st, Av1WavefrontScheduler<TPixel>? wavefront = null) where TPixel : unmanaged
    {
        Av1FrameHeader fh = st.Fh;
        if (fh.AllLossless || (fh.LfLevel[0] == 0 && fh.LfLevel[1] == 0))
            return;

        byte* eLut = stackalloc byte[64];
        byte* iLut = stackalloc byte[64];
        BuildLimitLut(fh.LfSharpness, new Span<byte>(eLut, 64), new Span<byte>(iLut, 64));

        int bitDepthMin8 = st.Seq.BitDepth - 8;
        int maxSample = st.MaxSample;
        int bw4 = st.Bw4;
        int bh4 = st.Bh4;
        const int band = 16;

        bool hasUv = !st.IsMono && st.PlaneU is not null && st.PlaneV is not null;
        bool doU = hasUv && fh.LfLevel[2] != 0;
        bool doV = hasUv && fh.LfLevel[3] != 0;
        int ssX = st.SubX;
        int ssY = st.SubY;
        int cbw4 = (bw4 + ssX) >> ssX;
        int cbh4 = (bh4 + ssY) >> ssY;
        int yStripesV = (bh4 + band - 1) / band;
        int yStripesH = (bw4 + band - 1) / band;
        int uvStripesV = (cbh4 + band - 1) / band;
        int uvStripesH = (cbw4 + band - 1) / band;

        // If wavefront already completed LF-V on some SB rows, wait for them and only filter remaining rows.
        if (wavefront is not null)
        {
            wavefront.WaitAllPendingLfV();
            for (int r = 0; r < st.Sbh; r++)
            {
                if (wavefront.IsRowLfVDone(r)) continue;
                int byStart = r * st.SbStep;
                int byEnd = Math.Min(bh4, byStart + st.SbStep);
                Av1DecoderSession.FixCrossTileVerticalEdgesRowBand(st, byStart, byEnd);
                ApplyRowBandV(st, byStart, byEnd, eLut, iLut);
            }

            if (bw4 * bh4 >= 16384)
            {
                int countH = yStripesH + (doU ? uvStripesH : 0) + (doV ? uvStripesH : 0);
                var dispH = new LfDispatch
                {
                    ELut = eLut,
                    ILut = iLut,
                    BitDepthMin8 = bitDepthMin8,
                    MaxSample = maxSample,
                    Band = band,
                    IsVertical = false,
                    CountY = yStripesH,
                    CountU = doU ? uvStripesH : 0
                };
                Av1WorkerPool.Shared.ParallelFor(countH, &RunFusedStripe<TPixel>, st, (nint)(&dispH));
            }
            else
            {
                for (int bx = 0; bx < bw4; bx++) FilterLumaHCol(st, bx, eLut, iLut, bitDepthMin8, maxSample);
                if (doU) for (int cbx = 0; cbx < cbw4; cbx++) FilterUvHCol(st, 0, cbx, eLut, iLut, bitDepthMin8, maxSample);
                if (doV) for (int cbx = 0; cbx < cbw4; cbx++) FilterUvHCol(st, 1, cbx, eLut, iLut, bitDepthMin8, maxSample);
            }
            return;
        }

        // Fuse Y + U + V vertical edges into ONE dispatch, then Y + U + V horizontal edges into ONE dispatch (2 barriers total).
        if (bw4 * bh4 >= 16384)
        {
            int countV = yStripesV + (doU ? uvStripesV : 0) + (doV ? uvStripesV : 0);
            int countH = yStripesH + (doU ? uvStripesH : 0) + (doV ? uvStripesH : 0);
            var disp = new LfDispatch
            {
                ELut = eLut,
                ILut = iLut,
                BitDepthMin8 = bitDepthMin8,
                MaxSample = maxSample,
                Band = band,
                IsVertical = true,
                CountY = yStripesV,
                CountU = doU ? uvStripesV : 0
            };
            Av1WorkerPool.Shared.ParallelFor(countV, &RunFusedStripe<TPixel>, st, (nint)(&disp));

            disp.IsVertical = false;
            disp.CountY = yStripesH;
            disp.CountU = doU ? uvStripesH : 0;
            Av1WorkerPool.Shared.ParallelFor(countH, &RunFusedStripe<TPixel>, st, (nint)(&disp));
        }
        else
        {
            for (int by = 0; by < bh4; by++) FilterLumaVRow(st, by, eLut, iLut, bitDepthMin8, maxSample);
            if (doU) for (int cby = 0; cby < cbh4; cby++) FilterUvVRow(st, 0, cby, eLut, iLut, bitDepthMin8, maxSample);
            if (doV) for (int cby = 0; cby < cbh4; cby++) FilterUvVRow(st, 1, cby, eLut, iLut, bitDepthMin8, maxSample);

            for (int bx = 0; bx < bw4; bx++) FilterLumaHCol(st, bx, eLut, iLut, bitDepthMin8, maxSample);
            if (doU) for (int cbx = 0; cbx < cbw4; cbx++) FilterUvHCol(st, 0, cbx, eLut, iLut, bitDepthMin8, maxSample);
            if (doV) for (int cbx = 0; cbx < cbw4; cbx++) FilterUvHCol(st, 1, cbx, eLut, iLut, bitDepthMin8, maxSample);
        }
    }

    private static void RunFusedStripe<TPixel>(int idx, object? ctx, nint statePtr) where TPixel : unmanaged
    {
        LfDispatch* d = (LfDispatch*)statePtr;
        var st = (Av1FrameState<TPixel>)ctx!;
        if (idx < d->CountY)
        {
            int start = idx * d->Band;
            if (d->IsVertical)
            {
                int end = Math.Min(st.Bh4, start + d->Band);
                for (int by = start; by < end; by++)
                    FilterLumaVRow(st, by, d->ELut, d->ILut, d->BitDepthMin8, d->MaxSample);
            }
            else
            {
                int end = Math.Min(st.Bw4, start + d->Band);
                FilterLumaHStrip(st, start, end, d->ELut, d->ILut, d->BitDepthMin8, d->MaxSample);
            }
            return;
        }

        int uvIdx = idx - d->CountY;
        int pl, bi;
        if (uvIdx < d->CountU)
        {
            pl = 0;
            bi = uvIdx;
        }
        else
        {
            pl = 1;
            bi = uvIdx - d->CountU;
        }
        int uvStart = bi * d->Band;
        if (d->IsVertical)
        {
            int cbh4 = (st.Bh4 + st.SubY) >> st.SubY;
            int end = Math.Min(cbh4, uvStart + d->Band);
            for (int cby = uvStart; cby < end; cby++)
                FilterUvVRow(st, pl, cby, d->ELut, d->ILut, d->BitDepthMin8, d->MaxSample);
        }
        else
        {
            int cbw4 = (st.Bw4 + st.SubX) >> st.SubX;
            int end = Math.Min(cbw4, uvStart + d->Band);
            FilterUvHStrip(st, pl, uvStart, end, d->ELut, d->ILut, d->BitDepthMin8, d->MaxSample);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterLumaHStrip<TPixel>(Av1FrameState<TPixel> st, int bxStart, int bxEnd, byte* eLut, byte* iLut, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0 && Avx2.IsSupported)
        {
            Av1PlaneBuffer<TPixel> yPlane = st.PlaneY;
            int bw4 = st.Bw4, bh4 = st.Bh4, yStride = yPlane.Stride, origin = yPlane.OriginOffset;
            fixed (byte* pY = MemoryMarshal.Cast<TPixel, byte>(yPlane.Span))
            {
                int bx = bxStart;
                while (bx + 8 <= bxEnd && Avx512BW.IsSupported)
                {
                    byte* pCol = pY + origin + (bx * 4);
                    for (int by = 1; by < bh4; by++)
                    {
                        int rowBase = (by * bw4) + bx;
                        int wd0 = st.LfMaskYH[rowBase];
                        int lvl0 = st.LfLevelY[(rowBase * 2) + 1];
                        if (lvl0 == 0) lvl0 = st.LfLevelY[((rowBase - bw4) * 2) + 1];
                        bool uniform = wd0 != 0 && lvl0 != 0;
                        if (uniform)
                        {
                            for (int k = 1; k < 8; k++)
                            {
                                int idx = rowBase + k;
                                int lv = st.LfLevelY[(idx * 2) + 1];
                                if (lv == 0) lv = st.LfLevelY[((idx - bw4) * 2) + 1];
                                if (st.LfMaskYH[idx] != wd0 || lv != lvl0) { uniform = false; break; }
                            }
                        }
                        if (uniform)
                        {
                            FilterEdgeH32ByteAvx512(pCol + (by * 4 * yStride), yStride, eLut[lvl0], iLut[lvl0], lvl0 >> 4, wd0);
                        }
                        else
                        {
                            for (int k = 0; k < 8; k++)
                            {
                                int idx = rowBase + k;
                                int wd = st.LfMaskYH[idx];
                                if (wd == 0) continue;
                                int lvl = st.LfLevelY[(idx * 2) + 1];
                                if (lvl == 0) lvl = st.LfLevelY[((idx - bw4) * 2) + 1];
                                if (lvl == 0) continue;
                                FilterEdgeHByteSimd(pCol + (k * 4) + (by * 4 * yStride), yStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                            }
                        }
                    }
                    bx += 8;
                }
                while (bx + 4 <= bxEnd)
                {
                    byte* pCol = pY + origin + (bx * 4);
                    for (int by = 1; by < bh4; by++)
                    {
                        int rowBase = (by * bw4) + bx;
                        int wd0 = st.LfMaskYH[rowBase];
                        int lvl0 = st.LfLevelY[(rowBase * 2) + 1];
                        if (lvl0 == 0) lvl0 = st.LfLevelY[((rowBase - bw4) * 2) + 1];
                        bool uniform = wd0 != 0 && lvl0 != 0;
                        if (uniform)
                        {
                            for (int k = 1; k < 4; k++)
                            {
                                int idx = rowBase + k;
                                int lv = st.LfLevelY[(idx * 2) + 1];
                                if (lv == 0) lv = st.LfLevelY[((idx - bw4) * 2) + 1];
                                if (st.LfMaskYH[idx] != wd0 || lv != lvl0) { uniform = false; break; }
                            }
                        }
                        if (uniform)
                        {
                            FilterEdgeH16ByteAvx2(pCol + (by * 4 * yStride), yStride, eLut[lvl0], iLut[lvl0], lvl0 >> 4, wd0);
                        }
                        else
                        {
                            for (int k = 0; k < 4; k++)
                            {
                                int idx = rowBase + k;
                                int wd = st.LfMaskYH[idx];
                                if (wd == 0) continue;
                                int lvl = st.LfLevelY[(idx * 2) + 1];
                                if (lvl == 0) lvl = st.LfLevelY[((idx - bw4) * 2) + 1];
                                if (lvl == 0) continue;
                                FilterEdgeHByteSimd(pCol + (k * 4) + (by * 4 * yStride), yStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                            }
                        }
                    }
                    bx += 4;
                }
                for (; bx < bxEnd; bx++)
                    FilterLumaHCol(st, bx, eLut, iLut, bitDepthMin8, maxSample);
            }
            return;
        }
        for (int bx = bxStart; bx < bxEnd; bx++)
            FilterLumaHCol(st, bx, eLut, iLut, bitDepthMin8, maxSample);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterUvHStrip<TPixel>(Av1FrameState<TPixel> st, int pl, int cbxStart, int cbxEnd, byte* eLut, byte* iLut, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0 && Avx2.IsSupported)
        {
            Av1PlaneBuffer<TPixel> cPlane = pl == 0 ? st.PlaneU! : st.PlaneV!;
            byte[] lvlMap = pl == 0 ? st.LfLevelU : st.LfLevelV;
            int bw4 = st.Bw4, bh4 = st.Bh4, ssX = st.SubX, ssY = st.SubY;
            int cbw4 = (bw4 + ssX) >> ssX, cbh4 = (bh4 + ssY) >> ssY;
            int uvStride = cPlane.Stride, origin = cPlane.OriginOffset;
            fixed (byte* pC = MemoryMarshal.Cast<TPixel, byte>(cPlane.Span))
            {
                int cbx = cbxStart;
                while (cbx + 4 <= cbxEnd)
                {
                    byte* pCol = pC + origin + (cbx * 4);
                    for (int cby = 1; cby < cbh4; cby++)
                    {
                        int rowBase = (cby * cbw4) + cbx;
                        int prevRowBase = rowBase - cbw4;
                        int wd0 = st.LfMaskUvH[rowBase];
                        int lvl0 = lvlMap[rowBase];
                        if (lvl0 == 0) lvl0 = lvlMap[prevRowBase];
                        bool uniform = wd0 != 0 && lvl0 != 0;
                        if (uniform)
                        {
                            for (int k = 1; k < 4; k++)
                            {
                                int lv = lvlMap[rowBase + k];
                                if (lv == 0) lv = lvlMap[prevRowBase + k];
                                if (st.LfMaskUvH[rowBase + k] != wd0 || lv != lvl0) { uniform = false; break; }
                            }
                        }
                        if (uniform)
                        {
                            FilterEdgeH16ByteAvx2(pCol + (cby * 4 * uvStride), uvStride, eLut[lvl0], iLut[lvl0], lvl0 >> 4, wd0);
                        }
                        else
                        {
                            for (int k = 0; k < 4; k++)
                            {
                                int wd = st.LfMaskUvH[rowBase + k];
                                if (wd == 0) continue;
                                int lvl = lvlMap[rowBase + k];
                                if (lvl == 0) lvl = lvlMap[prevRowBase + k];
                                if (lvl == 0) continue;
                                FilterEdgeHByteSimd(pCol + (k * 4) + (cby * 4 * uvStride), uvStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                            }
                        }
                    }
                    cbx += 4;
                }
                for (; cbx < cbxEnd; cbx++)
                    FilterUvHCol(st, pl, cbx, eLut, iLut, bitDepthMin8, maxSample);
            }
            return;
        }
        for (int cbx = cbxStart; cbx < cbxEnd; cbx++)
            FilterUvHCol(st, pl, cbx, eLut, iLut, bitDepthMin8, maxSample);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterLumaVRow<TPixel>(Av1FrameState<TPixel> st, int by, byte* eLut, byte* iLut, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        Av1PlaneBuffer<TPixel> yPlane = st.PlaneY;
        Span<TPixel> yBuf = yPlane.Span;
        int bw4 = st.Bw4;
        int yStride = yPlane.Stride;
        int rowBase = by * bw4;
        int pyBase = yPlane.OriginOffset + (by * 4 * yStride);
        if (typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0)
        {
            fixed (byte* pY = MemoryMarshal.Cast<TPixel, byte>(yBuf))
            {
                byte* pRow = pY + pyBase;
                for (int bx = 1; bx < bw4; bx++)
                {
                    int idx = rowBase + bx;
                    int wd = st.LfMaskYV[idx];
                    if (wd == 0) continue;
                    int lvl = st.LfLevelY[idx * 2];
                    if (lvl == 0) lvl = st.LfLevelY[(idx - 1) * 2];
                    if (lvl == 0) continue;
                    FilterEdgeVByteFast(pRow + (bx * 4), yStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                }
            }
            return;
        }
        for (int bx = 1; bx < bw4; bx++)
        {
            int idx = rowBase + bx;
            int wd = st.LfMaskYV[idx];
            if (wd == 0) continue;
            int lvl = st.LfLevelY[idx * 2];
            if (lvl == 0) lvl = st.LfLevelY[(idx - 1) * 2];
            if (lvl == 0) continue;
            FilterEdge(yBuf, pyBase + (bx * 4), yStride, 1, eLut[lvl], iLut[lvl], lvl >> 4, wd, bitDepthMin8, maxSample);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterLumaHCol<TPixel>(Av1FrameState<TPixel> st, int bx, byte* eLut, byte* iLut, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        Av1PlaneBuffer<TPixel> yPlane = st.PlaneY;
        Span<TPixel> yBuf = yPlane.Span;
        int bw4 = st.Bw4, bh4 = st.Bh4;
        int yStride = yPlane.Stride;
        int pxBase = yPlane.OriginOffset + (bx * 4);
        if (typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0 && (Sse41.IsSupported || (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)))
        {
            fixed (byte* pY = MemoryMarshal.Cast<TPixel, byte>(yBuf))
            {
                byte* pCol = pY + pxBase;
                for (int by = 1; by < bh4; by++)
                {
                    int idx = (by * bw4) + bx;
                    int wd = st.LfMaskYH[idx];
                    if (wd == 0) continue;
                    int lvl = st.LfLevelY[(idx * 2) + 1];
                    if (lvl == 0) lvl = st.LfLevelY[((idx - bw4) * 2) + 1];
                    if (lvl == 0) continue;
                    if (Sse41.IsSupported)
                        FilterEdgeHByteSimd(pCol + (by * 4 * yStride), yStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                    else
                        FilterEdgeHByteVector128(pCol + (by * 4 * yStride), yStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                }
            }
            return;
        }
        for (int by = 1; by < bh4; by++)
        {
            int idx = (by * bw4) + bx;
            int wd = st.LfMaskYH[idx];
            if (wd == 0) continue;
            int lvl = st.LfLevelY[(idx * 2) + 1];
            if (lvl == 0) lvl = st.LfLevelY[((idx - bw4) * 2) + 1];
            if (lvl == 0) continue;
            FilterEdge(yBuf, pxBase + (by * 4 * yStride), 1, yStride, eLut[lvl], iLut[lvl], lvl >> 4, wd, bitDepthMin8, maxSample);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterUvVRow<TPixel>(Av1FrameState<TPixel> st, int pl, int cby, byte* eLut, byte* iLut, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        Av1PlaneBuffer<TPixel> cPlane = pl == 0 ? st.PlaneU! : st.PlaneV!;
        byte[] lvlMap = pl == 0 ? st.LfLevelU : st.LfLevelV;
        Span<TPixel> cBuf = cPlane.Span;
        int bw4 = st.Bw4, ssX = st.SubX;
        int cbw4 = (bw4 + ssX) >> ssX;
        int uvStride = cPlane.Stride;
        int row = cby * cbw4;
        int pyBase = cPlane.OriginOffset + (cby * 4 * uvStride);
        if (typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0)
        {
            fixed (byte* pC = MemoryMarshal.Cast<TPixel, byte>(cBuf))
            {
                byte* pRow = pC + pyBase;
                for (int cbx = 1; cbx < cbw4; cbx++)
                {
                    int idx = row + cbx;
                    int wd = st.LfMaskUvV[idx];
                    if (wd == 0) continue;
                    int lvl = lvlMap[idx];
                    if (lvl == 0) lvl = lvlMap[idx - 1];
                    if (lvl == 0) continue;
                    FilterEdgeVByteFast(pRow + (cbx * 4), uvStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                }
            }
            return;
        }
        for (int cbx = 1; cbx < cbw4; cbx++)
        {
            int idx = row + cbx;
            int wd = st.LfMaskUvV[idx];
            if (wd == 0) continue;
            int lvl = lvlMap[idx];
            if (lvl == 0) lvl = lvlMap[idx - 1];
            if (lvl == 0) continue;
            FilterEdge(cBuf, pyBase + (cbx * 4), uvStride, 1, eLut[lvl], iLut[lvl], lvl >> 4, wd, bitDepthMin8, maxSample);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterUvHCol<TPixel>(Av1FrameState<TPixel> st, int pl, int cbx, byte* eLut, byte* iLut, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        Av1PlaneBuffer<TPixel> cPlane = pl == 0 ? st.PlaneU! : st.PlaneV!;
        byte[] lvlMap = pl == 0 ? st.LfLevelU : st.LfLevelV;
        Span<TPixel> cBuf = cPlane.Span;
        int bw4 = st.Bw4, bh4 = st.Bh4, ssX = st.SubX, ssY = st.SubY;
        int cbw4 = (bw4 + ssX) >> ssX;
        int cbh4 = (bh4 + ssY) >> ssY;
        int uvStride = cPlane.Stride;
        int pxBase = cPlane.OriginOffset + (cbx * 4);
        if (typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0 && (Sse41.IsSupported || (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)))
        {
            fixed (byte* pC = MemoryMarshal.Cast<TPixel, byte>(cBuf))
            {
                byte* pCol = pC + pxBase;
                for (int cby = 1; cby < cbh4; cby++)
                {
                    int idx = (cby * cbw4) + cbx;
                    int wd = st.LfMaskUvH[idx];
                    if (wd == 0) continue;
                    int lvl = lvlMap[idx];
                    if (lvl == 0) lvl = lvlMap[idx - cbw4];
                    if (lvl == 0) continue;
                    if (Sse41.IsSupported)
                        FilterEdgeHByteSimd(pCol + (cby * 4 * uvStride), uvStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                    else
                        FilterEdgeHByteVector128(pCol + (cby * 4 * uvStride), uvStride, eLut[lvl], iLut[lvl], lvl >> 4, wd);
                }
            }
            return;
        }
        for (int cby = 1; cby < cbh4; cby++)
        {
            int idx = (cby * cbw4) + cbx;
            int wd = st.LfMaskUvH[idx];
            if (wd == 0) continue;
            int lvl = lvlMap[idx];
            if (lvl == 0) lvl = lvlMap[idx - cbw4];
            if (lvl == 0) continue;
            FilterEdge(cBuf, pxBase + (cby * 4 * uvStride), 1, uvStride, eLut[lvl], iLut[lvl], lvl >> 4, wd, bitDepthMin8, maxSample);
        }
    }

    /// <summary>執行單一 4 像素邊界的 4/6/8/14-tap 濾波（<c>wd</c> = 4, 6, 8 或 16）。</summary>
    internal static void FilterEdge<TPixel>(
        Span<TPixel> buf, int offset, int strideA, int strideB,
        int e, int iLim, int hThresh, int wd, int bitDepthMin8, int maxSample)
        where TPixel : unmanaged
    {
        int fLim = 1 << bitDepthMin8;
        int eLim = e << bitDepthMin8;
        iLim <<= bitDepthMin8;
        hThresh <<= bitDepthMin8;
        int diffMin = -128 << bitDepthMin8;
        int diffMax = (128 << bitDepthMin8) - 1;

        for (int k = 0; k < 4; k++, offset += strideA)
        {
            int p1 = ReadPx(buf, offset - (strideB * 2));
            int p0 = ReadPx(buf, offset - strideB);
            int q0 = ReadPx(buf, offset);
            int q1 = ReadPx(buf, offset + strideB);

            bool fm = Math.Abs(p1 - p0) <= iLim && Math.Abs(q1 - q0) <= iLim &&
                      (Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) >> 1) <= eLim;
            if (!fm) continue;

            int p2 = 0, q2 = 0, p3 = 0, q3 = 0;
            if (wd > 4)
            {
                p2 = ReadPx(buf, offset - (strideB * 3));
                q2 = ReadPx(buf, offset + (strideB * 2));
                if (Math.Abs(p2 - p1) > iLim || Math.Abs(q2 - q1) > iLim) continue;
                if (wd > 6)
                {
                    p3 = ReadPx(buf, offset - (strideB * 4));
                    q3 = ReadPx(buf, offset + (strideB * 3));
                    if (Math.Abs(p3 - p2) > iLim || Math.Abs(q3 - q2) > iLim) continue;
                }
            }

            bool flat8In = wd >= 6 &&
                           Math.Abs(p2 - p0) <= fLim && Math.Abs(p1 - p0) <= fLim &&
                           Math.Abs(q1 - q0) <= fLim && Math.Abs(q2 - q0) <= fLim &&
                           (wd < 8 || (Math.Abs(p3 - p0) <= fLim && Math.Abs(q3 - q0) <= fLim));

            if (wd >= 16 && flat8In)
            {
                int p6 = ReadPx(buf, offset - (strideB * 7));
                int p5 = ReadPx(buf, offset - (strideB * 6));
                int p4 = ReadPx(buf, offset - (strideB * 5));
                int q4 = ReadPx(buf, offset + (strideB * 4));
                int q5 = ReadPx(buf, offset + (strideB * 5));
                int q6 = ReadPx(buf, offset + (strideB * 6));

                bool flat8Out = Math.Abs(p6 - p0) <= fLim && Math.Abs(p5 - p0) <= fLim && Math.Abs(p4 - p0) <= fLim &&
                                Math.Abs(q4 - q0) <= fLim && Math.Abs(q5 - q0) <= fLim && Math.Abs(q6 - q0) <= fLim;
                if (flat8Out)
                {
                    WritePx(buf, offset - (strideB * 6), (p6 * 7 + p5 * 2 + p4 * 2 + p3 + p2 + p1 + p0 + q0 + 8) >> 4);
                    WritePx(buf, offset - (strideB * 5), (p6 * 5 + p5 * 2 + p4 * 2 + p3 * 2 + p2 + p1 + p0 + q0 + q1 + 8) >> 4);
                    WritePx(buf, offset - (strideB * 4), (p6 * 4 + p5 + p4 * 2 + p3 * 2 + p2 * 2 + p1 + p0 + q0 + q1 + q2 + 8) >> 4);
                    WritePx(buf, offset - (strideB * 3), (p6 * 3 + p5 + p4 + p3 * 2 + p2 * 2 + p1 * 2 + p0 + q0 + q1 + q2 + q3 + 8) >> 4);
                    WritePx(buf, offset - (strideB * 2), (p6 * 2 + p5 + p4 + p3 + p2 * 2 + p1 * 2 + p0 * 2 + q0 + q1 + q2 + q3 + q4 + 8) >> 4);
                    WritePx(buf, offset - strideB,       (p6 + p5 + p4 + p3 + p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + q2 + q3 + q4 + q5 + 8) >> 4);
                    WritePx(buf, offset,                 (p5 + p4 + p3 + p2 + p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + q3 + q4 + q5 + q6 + 8) >> 4);
                    WritePx(buf, offset + strideB,       (p4 + p3 + p2 + p1 + p0 + q0 * 2 + q1 * 2 + q2 * 2 + q3 + q4 + q5 + q6 * 2 + 8) >> 4);
                    WritePx(buf, offset + (strideB * 2), (p3 + p2 + p1 + p0 + q0 + q1 * 2 + q2 * 2 + q3 * 2 + q4 + q5 + q6 * 3 + 8) >> 4);
                    WritePx(buf, offset + (strideB * 3), (p2 + p1 + p0 + q0 + q1 + q2 * 2 + q3 * 2 + q4 * 2 + q5 + q6 * 4 + 8) >> 4);
                    WritePx(buf, offset + (strideB * 4), (p1 + p0 + q0 + q1 + q2 + q3 * 2 + q4 * 2 + q5 * 2 + q6 * 5 + 8) >> 4);
                    WritePx(buf, offset + (strideB * 5), (p0 + q0 + q1 + q2 + q3 + q4 * 2 + q5 * 2 + q6 * 7 + 8) >> 4);
                    continue;
                }
            }

            if (wd >= 8 && flat8In)
            {
                WritePx(buf, offset - (strideB * 3), (p3 * 3 + p2 * 2 + p1 + p0 + q0 + 4) >> 3);
                WritePx(buf, offset - (strideB * 2), (p3 * 2 + p2 + p1 * 2 + p0 + q0 + q1 + 4) >> 3);
                WritePx(buf, offset - strideB,       (p3 + p2 + p1 + p0 * 2 + q0 + q1 + q2 + 4) >> 3);
                WritePx(buf, offset,                 (p2 + p1 + p0 + q0 * 2 + q1 + q2 + q3 + 4) >> 3);
                WritePx(buf, offset + strideB,       (p1 + p0 + q0 + q1 * 2 + q2 + q3 * 2 + 4) >> 3);
                WritePx(buf, offset + (strideB * 2), (p0 + q0 + q1 + q2 * 2 + q3 * 3 + 4) >> 3);
            }
            else if (wd == 6 && flat8In)
            {
                WritePx(buf, offset - (strideB * 2), (p2 * 3 + p1 * 2 + p0 * 2 + q0 + 4) >> 3);
                WritePx(buf, offset - strideB,       (p2 + p1 * 2 + p0 * 2 + q0 * 2 + q1 + 4) >> 3);
                WritePx(buf, offset,                 (p1 + p0 * 2 + q0 * 2 + q1 * 2 + q2 + 4) >> 3);
                WritePx(buf, offset + strideB,       (p0 + q0 * 2 + q1 * 2 + q2 * 3 + 4) >> 3);
            }
            else
            {
                bool hev = Math.Abs(p1 - p0) > hThresh || Math.Abs(q1 - q0) > hThresh;
                int f = Math.Clamp((3 * (q0 - p0)) + (hev ? Math.Clamp(p1 - q1, diffMin, diffMax) : 0), diffMin, diffMax);
                int f1 = Math.Min(f + 4, diffMax) >> 3;
                int f2 = Math.Min(f + 3, diffMax) >> 3;
                WritePx(buf, offset - strideB, Av1Constants.ClipBitDepth(p0 + f2, maxSample));
                WritePx(buf, offset, Av1Constants.ClipBitDepth(q0 - f1, maxSample));
                if (!hev)
                {
                    int fh = (f1 + 1) >> 1;
                    WritePx(buf, offset - (strideB * 2), Av1Constants.ClipBitDepth(p1 + fh, maxSample));
                    WritePx(buf, offset + strideB, Av1Constants.ClipBitDepth(q1 - fh, maxSample));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPx<TPixel>(ReadOnlySpan<TPixel> buf, int idx) where TPixel : unmanaged =>
        typeof(TPixel) == typeof(byte)
            ? Unsafe.As<TPixel, byte>(ref Unsafe.Add(ref MemoryMarshal.GetReference(buf), idx))
            : Unsafe.As<TPixel, ushort>(ref Unsafe.Add(ref MemoryMarshal.GetReference(buf), idx));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePx<TPixel>(Span<TPixel> buf, int idx, int value) where TPixel : unmanaged
    {
        if (typeof(TPixel) == typeof(byte))
            Unsafe.As<TPixel, byte>(ref Unsafe.Add(ref MemoryMarshal.GetReference(buf), idx)) = (byte)value;
        else
            Unsafe.As<TPixel, ushort>(ref Unsafe.Add(ref MemoryMarshal.GetReference(buf), idx)) = (ushort)value;
    }
}

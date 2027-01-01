// Ported from dav1d 1.4.1 src/cdef_tmpl.c & src/cdef_apply_tmpl.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>Deblock 後、CDEF 前保存的 4 行 Stripe 邊界快照（供 Loop Restoration 精確使用，嚴禁被 CDEF 污染）。</summary>
internal sealed class Av1PreCdefBoundaries<TPixel> : IDisposable where TPixel : unmanaged
{
    public readonly int NumStripes;
    public readonly int WidthY;
    public readonly int WidthUv;
    public readonly TPixel[] LinesY;  // [NumStripes * 4 * WidthY]
    public readonly TPixel[] LinesU;  // [NumStripes * 4 * WidthUv]
    public readonly TPixel[] LinesV;
    private bool _disposed;

    public Av1PreCdefBoundaries(int numStripes, int widthY, int widthUv, bool isMono)
    {
        NumStripes = numStripes;
        WidthY = widthY;
        WidthUv = widthUv;
        int lenY = Math.Max(1, numStripes) * 4 * Math.Max(1, widthY);
        int lenUv = isMono ? 0 : Math.Max(1, numStripes) * 4 * Math.Max(1, widthUv);
        LinesY = Av1PinnedPool<TPixel>.Rent(lenY);
        LinesU = lenUv > 0 ? Av1PinnedPool<TPixel>.Rent(lenUv) : [];
        LinesV = lenUv > 0 ? Av1PinnedPool<TPixel>.Rent(lenUv) : [];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Av1PinnedPool<TPixel>.Return(LinesY);
        if (LinesU.Length > 0) Av1PinnedPool<TPixel>.Return(LinesU);
        if (LinesV.Length > 0) Av1PinnedPool<TPixel>.Return(LinesV);
    }

    public static Av1PreCdefBoundaries<TPixel> Capture(Av1FrameBuffer<TPixel> fb)
    {
        int nStripes = Math.Max(1, (fb.Height + 63) >> 6);
        int wY = fb.Width;
        int ssX = fb.SubX, ssY = fb.SubY;
        int wUv = (fb.Width + ssX) >> ssX;
        int hUv = (fb.Height + ssY) >> ssY;
        var snap = new Av1PreCdefBoundaries<TPixel>(nStripes, wY, wUv, fb.IsMono);

        Span<TPixel> yBuf = fb.PlaneY.Span;
        int yStr = fb.PlaneY.Stride, yOrig = fb.PlaneY.OriginOffset;

        for (int s = 0; s < nStripes; s++)
        {
            int yBase = (s * 64) + 56 - 2;
            for (int r = 0; r < 4; r++)
            {
                int sy = Math.Clamp(yBase + r, 0, fb.Height - 1);
                yBuf.Slice(yOrig + (sy * yStr), wY).CopyTo(snap.LinesY.AsSpan(((s * 4) + r) * wY, wY));
            }
        }

        if (!fb.IsMono && fb.PlaneU is not null && fb.PlaneV is not null)
        {
            Span<TPixel> uBuf = fb.PlaneU.Span;
            Span<TPixel> vBuf = fb.PlaneV.Span;
            int uvStr = fb.PlaneU.Stride, uvOrig = fb.PlaneU.OriginOffset;
            for (int s = 0; s < nStripes; s++)
            {
                int yBase = (((s * 64) + 56) >> ssY) - 2;
                for (int r = 0; r < 4; r++)
                {
                    int sy = Math.Clamp(yBase + r, 0, hUv - 1);
                    uBuf.Slice(uvOrig + (sy * uvStr), wUv).CopyTo(snap.LinesU.AsSpan(((s * 4) + r) * wUv, wUv));
                    vBuf.Slice(uvOrig + (sy * uvStr), wUv).CopyTo(snap.LinesV.AsSpan(((s * 4) + r) * wUv, wUv));
                }
            }
        }

        return snap;
    }
}

/// <summary>AV1 零整面拷貝 CDEF 方向性去振鈴濾波器（僅備份列帶 2+2 邊界與 L1-local 12×12 Patch，對標 <c>dav1d</c>）。</summary>
internal static partial class Av1CdefFilter
{
    private static readonly ushort[] s_divTable = [840, 420, 280, 210, 168, 140, 120];
    private static ReadOnlySpan<ushort> DivTable => s_divTable;
    private static ReadOnlySpan<byte> UvDir422 => [7, 0, 2, 4, 5, 6, 6, 6];

    private struct CdefDispatch
    {
        public int BitDepthMin8;
        public int Damping;
        public int Band;
        public int NRows;
        public bool Is422;
        public int Cw;
        public int Ch;
    }

    /// <summary>僅備份列帶交界 4 列原始像素（較整面拷貝減少約 24× 記憶體流量）。</summary>
    private sealed class CdefBandBorders<TPixel> : IDisposable where TPixel : unmanaged
    {
        public readonly Av1FrameState<TPixel> State;
        public readonly int Band;
        public readonly int NBands;
        public readonly int WY;
        public readonly int WUv;
        public readonly TPixel[] BoundsY; // [NBands * 4 * WY]: top2, bot2
        public readonly TPixel[] BoundsU; // [NBands * 4 * WUv]
        public readonly TPixel[] BoundsV;

        public CdefBandBorders(Av1FrameState<TPixel> state, int band, int nRows)
        {
            State = state;
            Band = band;
            NBands = Math.Max(1, (nRows + band - 1) / band);
            WY = state.Bw4 * 4;
            int hY = state.Bh4 * 4;
            WUv = state.IsMono ? 0 : WY >> state.SubX;
            int hUv = state.IsMono ? 0 : hY >> state.SubY;

            BoundsY = Av1PinnedPool<TPixel>.Rent(NBands * 4 * WY);
            if (!state.IsMono && state.PlaneU is not null && state.PlaneV is not null)
            {
                BoundsU = Av1PinnedPool<TPixel>.Rent(NBands * 4 * WUv);
                BoundsV = Av1PinnedPool<TPixel>.Rent(NBands * 4 * WUv);
            }
            else
            {
                BoundsU = [];
                BoundsV = [];
            }

            Av1PlaneBuffer<TPixel> yP = state.PlaneY;
            ReadOnlySpan<TPixel> ySpan = yP.Span;
            int yOrig = yP.OriginOffset, yStr = yP.Stride;

            for (int bi = 0; bi < NBands; bi++)
            {
                int rStart = bi * band;
                int rEnd = Math.Min(nRows, rStart + band);
                int bBase = bi * 4 * WY;
                if (rStart > 0)
                {
                    int yTop = rStart * 8;
                    ySpan.Slice(yOrig + ((yTop - 2) * yStr), WY).CopyTo(BoundsY.AsSpan(bBase, WY));
                    ySpan.Slice(yOrig + ((yTop - 1) * yStr), WY).CopyTo(BoundsY.AsSpan(bBase + WY, WY));
                }
                if (rEnd < nRows)
                {
                    int yBot = rEnd * 8;
                    ySpan.Slice(yOrig + (yBot * yStr), WY).CopyTo(BoundsY.AsSpan(bBase + (2 * WY), WY));
                    ySpan.Slice(yOrig + ((yBot + 1) * yStr), WY).CopyTo(BoundsY.AsSpan(bBase + (3 * WY), WY));
                }
            }

            if (BoundsU.Length > 0 && state.PlaneU is not null && state.PlaneV is not null)
            {
                ReadOnlySpan<TPixel> uSpan = state.PlaneU.Span;
                ReadOnlySpan<TPixel> vSpan = state.PlaneV.Span;
                int uvOrig = state.PlaneU.OriginOffset, uvStr = state.PlaneU.Stride;
                int ssY = state.SubY;
                for (int bi = 0; bi < NBands; bi++)
                {
                    int rStart = bi * band;
                    int rEnd = Math.Min(nRows, rStart + band);
                    int bBase = bi * 4 * WUv;
                    if (rStart > 0)
                    {
                        int yTop = (rStart * 8) >> ssY;
                        if (yTop >= 2 && yTop - 1 < hUv)
                        {
                            uSpan.Slice(uvOrig + ((yTop - 2) * uvStr), WUv).CopyTo(BoundsU.AsSpan(bBase, WUv));
                            uSpan.Slice(uvOrig + ((yTop - 1) * uvStr), WUv).CopyTo(BoundsU.AsSpan(bBase + WUv, WUv));
                            vSpan.Slice(uvOrig + ((yTop - 2) * uvStr), WUv).CopyTo(BoundsV.AsSpan(bBase, WUv));
                            vSpan.Slice(uvOrig + ((yTop - 1) * uvStr), WUv).CopyTo(BoundsV.AsSpan(bBase + WUv, WUv));
                        }
                    }
                    if (rEnd < nRows)
                    {
                        int yBot = (rEnd * 8) >> ssY;
                        if (yBot + 1 < hUv)
                        {
                            uSpan.Slice(uvOrig + (yBot * uvStr), WUv).CopyTo(BoundsU.AsSpan(bBase + (2 * WUv), WUv));
                            uSpan.Slice(uvOrig + ((yBot + 1) * uvStr), WUv).CopyTo(BoundsU.AsSpan(bBase + (3 * WUv), WUv));
                            vSpan.Slice(uvOrig + (yBot * uvStr), WUv).CopyTo(BoundsV.AsSpan(bBase + (2 * WUv), WUv));
                            vSpan.Slice(uvOrig + ((yBot + 1) * uvStr), WUv).CopyTo(BoundsV.AsSpan(bBase + (3 * WUv), WUv));
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            Av1PinnedPool<TPixel>.Return(BoundsY);
            if (BoundsU.Length > 0) Av1PinnedPool<TPixel>.Return(BoundsU);
            if (BoundsV.Length > 0) Av1PinnedPool<TPixel>.Return(BoundsV);
        }
    }

    /// <summary>對影格套用零整面拷貝 CDEF（呼叫前必須先以 <see cref="Av1PreCdefBoundaries{TPixel}.Capture"/> 備份 Deblock 後邊界）。</summary>
    public static unsafe void Apply<TPixel>(Av1FrameState<TPixel> st) where TPixel : unmanaged
    {
        Av1FrameHeader fh = st.Fh;
        if (!st.Seq.EnableCdef || fh.AllLossless) return;

        int cnt = 1 << fh.CdefBits;
        bool anyStrength = false;
        for (int i = 0; i < cnt; i++)
        {
            if (fh.CdefYStrength[i] != 0 || (!st.IsMono && fh.CdefUvStrength[i] != 0))
            {
                anyStrength = true;
                break;
            }
        }
        if (!anyStrength) return;

        int bitDepthMin8 = st.Seq.BitDepth - 8;
        int damping = fh.CdefDamping + bitDepthMin8;
        int bw4 = st.Bw4, bh4 = st.Bh4;
        int ssX = st.SubX, ssY = st.SubY;
        bool is422 = ssX == 1 && ssY == 0;
        int cw = 8 >> ssX, ch = 8 >> ssY;
        int nRows = (bh4 + 1) >> 1;
        const int band = 8;

        int useBand = bw4 * bh4 >= 4096 ? band : nRows;
        using var borders = new CdefBandBorders<TPixel>(st, useBand, nRows);

        if (bw4 * bh4 >= 4096)
        {
            var disp = new CdefDispatch
            {
                BitDepthMin8 = bitDepthMin8,
                Damping = damping,
                Band = useBand,
                NRows = nRows,
                Is422 = is422,
                Cw = cw,
                Ch = ch
            };
            Av1WorkerPool.Shared.ParallelFor(borders.NBands, &RunCdefBand<TPixel>, borders, (nint)(&disp));
        }
        else
        {
            ProcessBand(borders, 0, bitDepthMin8, damping, nRows, is422, cw, ch);
        }
    }

    private static unsafe void RunCdefBand<TPixel>(int bi, object? ctxObj, nint statePtr) where TPixel : unmanaged
    {
        CdefDispatch* d = (CdefDispatch*)statePtr;
        var borders = (CdefBandBorders<TPixel>)ctxObj!;
        ProcessBand(borders, bi, d->BitDepthMin8, d->Damping, d->NRows, d->Is422, d->Cw, d->Ch);
    }

    private static unsafe void ProcessBand<TPixel>(
        CdefBandBorders<TPixel> borders, int bi,
        int bitDepthMin8, int damping, int nRows, bool is422, int cw, int ch)
        where TPixel : unmanaged
    {
        Av1FrameState<TPixel> st = borders.State;
        Av1FrameHeader fh = st.Fh;
        int bw4 = st.Bw4, bh4 = st.Bh4;
        int ssX = st.SubX, ssY = st.SubY;
        int rStart = bi * borders.Band;
        int rEnd = Math.Min(nRows, rStart + borders.Band);
        int wY = borders.WY, wUv = borders.WUv;
        bool hasUv = !st.IsMono && st.PlaneU is not null && st.PlaneV is not null;

        TPixel[] prevTopY = Av1PinnedPool<TPixel>.Rent(2 * wY);
        TPixel[] nextTopY = Av1PinnedPool<TPixel>.Rent(2 * wY);
        TPixel[] prevTopU = hasUv ? Av1PinnedPool<TPixel>.Rent(2 * wUv) : [];
        TPixel[] nextTopU = hasUv ? Av1PinnedPool<TPixel>.Rent(2 * wUv) : [];
        TPixel[] prevTopV = hasUv ? Av1PinnedPool<TPixel>.Rent(2 * wUv) : [];
        TPixel[] nextTopV = hasUv ? Av1PinnedPool<TPixel>.Rent(2 * wUv) : [];
        TPixel[] left2Y = Av1PinnedPool<TPixel>.Rent(16);
        TPixel[] left2U = hasUv ? Av1PinnedPool<TPixel>.Rent(2 * ch) : [];
        TPixel[] left2V = hasUv ? Av1PinnedPool<TPixel>.Rent(2 * ch) : [];
        TPixel[] patchY = Av1PinnedPool<TPixel>.Rent(12 * 16);
        TPixel[] patchU = hasUv ? Av1PinnedPool<TPixel>.Rent((ch + 4) * 16) : [];
        TPixel[] patchV = hasUv ? Av1PinnedPool<TPixel>.Rent((ch + 4) * 16) : [];

        try
        {
            if (rStart > 0)
            {
                borders.BoundsY.AsSpan(bi * 4 * wY, 2 * wY).CopyTo(prevTopY);
                if (hasUv)
                {
                    borders.BoundsU.AsSpan(bi * 4 * wUv, 2 * wUv).CopyTo(prevTopU);
                    borders.BoundsV.AsSpan(bi * 4 * wUv, 2 * wUv).CopyTo(prevTopV);
                }
            }

            Av1PlaneBuffer<TPixel> yPlane = st.PlaneY;
            Av1PlaneBuffer<TPixel>? uPlane = st.PlaneU;
            Av1PlaneBuffer<TPixel>? vPlane = st.PlaneV;
            int yStr = yPlane.Stride, yOrig = yPlane.OriginOffset;
            int uvStr = uPlane?.Stride ?? 0, uvOrig = uPlane?.OriginOffset ?? 0;

            bool useSimd = typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0 && Sse41.IsSupported && Ssse3.IsSupported;
            bool useVec128 = !useSimd && typeof(TPixel) == typeof(byte) && bitDepthMin8 == 0 && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated;
            bool useFastByte = useSimd || useVec128;

            for (int r = rStart; r < rEnd; r++)
            {
                int by = r * 2;
                bool isLastInBand = r + 1 == rEnd && rEnd < nRows;
                int botBaseY = ((bi * 4) + 2) * wY;
                int botBaseUv = ((bi * 4) + 2) * wUv;
                int yPx = by * 4;
                int uvPx = yPx >> ssY;

                // Save unfiltered bottom 2 rows of current block row for next iteration BEFORE modifying dst.
                yPlane.Span.Slice(yOrig + ((yPx + 6) * yStr), wY).CopyTo(nextTopY.AsSpan(0, wY));
                yPlane.Span.Slice(yOrig + ((yPx + 7) * yStr), wY).CopyTo(nextTopY.AsSpan(wY, wY));
                if (hasUv)
                {
                    uPlane!.Span.Slice(uvOrig + ((uvPx + ch - 2) * uvStr), wUv).CopyTo(nextTopU.AsSpan(0, wUv));
                    uPlane.Span.Slice(uvOrig + ((uvPx + ch - 1) * uvStr), wUv).CopyTo(nextTopU.AsSpan(wUv, wUv));
                    vPlane!.Span.Slice(uvOrig + ((uvPx + ch - 2) * uvStr), wUv).CopyTo(nextTopV.AsSpan(0, wUv));
                    vPlane.Span.Slice(uvOrig + ((uvPx + ch - 1) * uvStr), wUv).CopyTo(nextTopV.AsSpan(wUv, wUv));
                }

                for (int bx = 0; bx < bw4; bx += 2)
                {
                    int xPx = bx * 4;
                    int uxPx = xPx >> ssX;
                    bool anyCoded = false;
                    for (int yy = 0; yy < 2 && by + yy < bh4; yy++)
                        for (int xx = 0; xx < 2 && bx + xx < bw4; xx++)
                            if (st.SkipMap[((by + yy) * bw4) + bx + xx] == 0) anyCoded = true;

                    bool haveLeft = bx > 0;
                    bool haveRight = bx + 2 < bw4;
                    bool haveTop = by > 0;
                    bool haveBottom = by + 2 < bh4;

                    int cdefIdx = -1, yLvl = 0, uvLvl = 0;
                    if (anyCoded)
                    {
                        int sb128x = bx >> 5, sb128y = by >> 5;
                        int sb64Idx = ((by & 16) >> 3) + ((bx & 16) >> 4);
                        cdefIdx = st.CdefIdx[(((sb128y * st.Sb128W) + sb128x) * 4) + sb64Idx];
                        if (cdefIdx >= 0)
                        {
                            yLvl = fh.CdefYStrength[cdefIdx];
                            uvLvl = fh.CdefUvStrength[cdefIdx];
                        }
                    }

                    bool doFilter = anyCoded && cdefIdx >= 0 && (yLvl != 0 || uvLvl != 0);
                    if (!doFilter)
                    {
                        // Still capture unmodified right 2 columns as left2 for next block.
                        if (haveRight)
                        {
                            for (int yy = 0; yy < 8; yy++)
                            {
                                left2Y[(yy * 2) + 0] = yPlane.RawArray[yOrig + ((yPx + yy) * yStr) + xPx + 6];
                                left2Y[(yy * 2) + 1] = yPlane.RawArray[yOrig + ((yPx + yy) * yStr) + xPx + 7];
                            }
                            if (hasUv)
                            {
                                for (int yy = 0; yy < ch; yy++)
                                {
                                    left2U[(yy * 2) + 0] = uPlane!.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 2];
                                    left2U[(yy * 2) + 1] = uPlane.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 1];
                                    left2V[(yy * 2) + 0] = vPlane!.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 2];
                                    left2V[(yy * 2) + 1] = vPlane.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 1];
                                }
                            }
                        }
                        continue;
                    }

                    // Build L1-local padded patches (stride=16) BEFORE overwriting destination.
                    BuildPatch(patchY, yPlane.RawArray, yOrig + (yPx * yStr) + xPx, yStr, prevTopY, wY,
                        isLastInBand ? borders.BoundsY : null, botBaseY, left2Y, xPx, 8, 8, haveLeft, haveRight, haveTop, haveBottom, nextLeft2: left2Y);

                    int yPri = (yLvl >> 2) << (useFastByte ? 0 : bitDepthMin8);
                    int ySec = yLvl & 3; if (ySec == 3) ySec = 4; if (!useFastByte) ySec <<= bitDepthMin8;
                    int uvPri = (uvLvl >> 2) << (useFastByte ? 0 : bitDepthMin8);
                    int uvSec = uvLvl & 3; if (uvSec == 3) uvSec = 4; if (!useFastByte) uvSec <<= bitDepthMin8;

                    if (useFastByte)
                    {
                        RunBlockByteSimd(yPlane, uPlane, vPlane, patchY, patchU, patchV,
                            prevTopU, prevTopV, borders, botBaseUv, isLastInBand, left2U, left2V,
                            yOrig + (yPx * yStr) + xPx, yStr, uvOrig + (uvPx * uvStr) + uxPx, uvStr,
                            uxPx, wUv, cw, ch, yLvl, uvLvl, yPri, ySec, uvPri, uvSec, damping, is422, hasUv,
                            haveLeft, haveRight, haveTop, haveBottom, useSimd);
                    }
                    else
                    {
                        const int pStr = 16;
                        int dir = 0; uint variance = 0;
                        if (yPri != 0 || uvPri != 0)
                            dir = FindDirection(patchY, (2 * pStr) + 2, pStr, bitDepthMin8, out variance);

                        if (yLvl != 0)
                        {
                            int adjPri = yPri != 0 ? AdjustStrength(yPri, variance) : 0;
                            if (adjPri != 0 || ySec != 0)
                                FilterBlockStrided(yPlane.Span, yOrig + (yPx * yStr) + xPx, yStr, patchY, (2 * pStr) + 2, pStr,
                                    adjPri, ySec, yPri != 0 ? dir : 0, damping, 8, 8, haveLeft, haveRight, haveTop, haveBottom, bitDepthMin8);
                        }
                        if (hasUv)
                        {
                            if (uvLvl != 0)
                            {
                                BuildPatch(patchU, uPlane!.RawArray, uvOrig + (uvPx * uvStr) + uxPx, uvStr, prevTopU, wUv,
                                    isLastInBand ? borders.BoundsU : null, botBaseUv, left2U, uxPx, cw, ch, haveLeft, haveRight, haveTop, haveBottom, left2U);
                                BuildPatch(patchV, vPlane!.RawArray, uvOrig + (uvPx * uvStr) + uxPx, uvStr, prevTopV, wUv,
                                    isLastInBand ? borders.BoundsV : null, botBaseUv, left2V, uxPx, cw, ch, haveLeft, haveRight, haveTop, haveBottom, left2V);
                                int uvDir = uvPri != 0 ? (is422 ? UvDir422[dir] : dir) : 0;
                                FilterBlockStrided(uPlane.Span, uvOrig + (uvPx * uvStr) + uxPx, uvStr, patchU, (2 * pStr) + 2, pStr,
                                    uvPri, uvSec, uvDir, damping - 1, cw, ch, haveLeft, haveRight, haveTop, haveBottom, bitDepthMin8);
                                FilterBlockStrided(vPlane.Span, uvOrig + (uvPx * uvStr) + uxPx, uvStr, patchV, (2 * pStr) + 2, pStr,
                                    uvPri, uvSec, uvDir, damping - 1, cw, ch, haveLeft, haveRight, haveTop, haveBottom, bitDepthMin8);
                            }
                            else if (haveRight)
                            {
                                for (int yy = 0; yy < ch; yy++)
                                {
                                    left2U[(yy * 2) + 0] = uPlane!.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 2];
                                    left2U[(yy * 2) + 1] = uPlane.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 1];
                                    left2V[(yy * 2) + 0] = vPlane!.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 2];
                                    left2V[(yy * 2) + 1] = vPlane.RawArray[uvOrig + ((uvPx + yy) * uvStr) + uxPx + cw - 1];
                                }
                            }
                        }
                    }
                }

                (prevTopY, nextTopY) = (nextTopY, prevTopY);
                if (hasUv)
                {
                    (prevTopU, nextTopU) = (nextTopU, prevTopU);
                    (prevTopV, nextTopV) = (nextTopV, prevTopV);
                }
            }
        }
        finally
        {
            Av1PinnedPool<TPixel>.Return(prevTopY);
            Av1PinnedPool<TPixel>.Return(nextTopY);
            if (prevTopU.Length > 0) Av1PinnedPool<TPixel>.Return(prevTopU);
            if (nextTopU.Length > 0) Av1PinnedPool<TPixel>.Return(nextTopU);
            if (prevTopV.Length > 0) Av1PinnedPool<TPixel>.Return(prevTopV);
            if (nextTopV.Length > 0) Av1PinnedPool<TPixel>.Return(nextTopV);
            Av1PinnedPool<TPixel>.Return(left2Y);
            if (left2U.Length > 0) Av1PinnedPool<TPixel>.Return(left2U);
            if (left2V.Length > 0) Av1PinnedPool<TPixel>.Return(left2V);
            Av1PinnedPool<TPixel>.Return(patchY);
            if (patchU.Length > 0) Av1PinnedPool<TPixel>.Return(patchU);
            if (patchV.Length > 0) Av1PinnedPool<TPixel>.Return(patchV);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BuildPatch<TPixel>(
        TPixel[] patch, TPixel[] dst, int dstOff, int dstStr,
        TPixel[] top2, int topW, TPixel[]? botBounds, int botBase,
        TPixel[] left2, int xPx, int bw, int bh,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom,
        TPixel[] nextLeft2) where TPixel : unmanaged
    {
        const int pStr = 16;
        int copyL = haveLeft ? 2 : 0;
        int copyR = haveRight ? 2 : 0;
        int xL = xPx - copyL;
        int copyW = bw + copyR;

        // Top 2 rows from unfiltered prevTop
        if (haveTop)
        {
            int copyTopW = copyL + copyW;
            top2.AsSpan(xL, copyTopW).CopyTo(patch.AsSpan(2 - copyL, copyTopW));
            top2.AsSpan(topW + xL, copyTopW).CopyTo(patch.AsSpan(pStr + 2 - copyL, copyTopW));
        }

        // Interior rows from dst (right cols still unfiltered) + left 2 cols from left2
        for (int yy = 0; yy < bh; yy++)
        {
            int pRow = (yy + 2) * pStr;
            int dRow = dstOff + (yy * dstStr);
            dst.AsSpan(dRow, copyW).CopyTo(patch.AsSpan(pRow + 2, copyW));
            if (haveLeft)
            {
                patch[pRow + 0] = left2[(yy * 2) + 0];
                patch[pRow + 1] = left2[(yy * 2) + 1];
            }
        }

        // Bottom 2 rows from dst (or band bottom snapshot on last row of band)
        if (haveBottom)
        {
            int copyBotW = copyL + copyW;
            if (botBounds is not null)
            {
                botBounds.AsSpan(botBase + xL, copyBotW).CopyTo(patch.AsSpan(((bh + 2) * pStr) + 2 - copyL, copyBotW));
                botBounds.AsSpan(botBase + topW + xL, copyBotW).CopyTo(patch.AsSpan(((bh + 3) * pStr) + 2 - copyL, copyBotW));
            }
            else
            {
                dst.AsSpan(dstOff + (bh * dstStr) - copyL, copyBotW).CopyTo(patch.AsSpan(((bh + 2) * pStr) + 2 - copyL, copyBotW));
                dst.AsSpan(dstOff + ((bh + 1) * dstStr) - copyL, copyBotW).CopyTo(patch.AsSpan(((bh + 3) * pStr) + 2 - copyL, copyBotW));
            }
        }

        // Save right 2 columns of current block for next block's left2 BEFORE filtering overwrites dst!
        if (haveRight)
        {
            for (int yy = 0; yy < bh; yy++)
            {
                int pRow = ((yy + 2) * pStr) + 2 + bw - 2;
                nextLeft2[(yy * 2) + 0] = patch[pRow + 0];
                nextLeft2[(yy * 2) + 1] = patch[pRow + 1];
            }
        }
    }

    private static unsafe void RunBlockByteSimd<TPixel>(
        Av1PlaneBuffer<TPixel> yPlane, Av1PlaneBuffer<TPixel>? uPlane, Av1PlaneBuffer<TPixel>? vPlane,
        TPixel[] patchY, TPixel[] patchU, TPixel[] patchV,
        TPixel[] prevTopU, TPixel[] prevTopV, CdefBandBorders<TPixel> borders, int botBaseUv, bool isLastInBand,
        TPixel[] left2U, TPixel[] left2V,
        int dyOff, int yStr, int duvOff, int uvStr,
        int uxPx, int wUv, int cw, int ch,
        int yLvl, int uvLvl, int yPri, int ySec, int uvPri, int uvSec, int damping,
        bool is422, bool hasUv, bool haveLeft, bool haveRight, bool haveTop, bool haveBottom, bool useSse41)
        where TPixel : unmanaged
    {
        const int pStr = 16;
        TPixel[] yArrT = yPlane.RawArray;
        fixed (byte* pY = Unsafe.As<TPixel[], byte[]>(ref yArrT), pPy = Unsafe.As<TPixel[], byte[]>(ref patchY))
        {
            int dir = 0; uint variance = 0;
            if (yPri != 0 || uvPri != 0)
                dir = FindDirectionByteFast(pPy + (2 * pStr) + 2, pStr, out variance);

            if (yLvl != 0)
            {
                int adjPri = yPri != 0 ? AdjustStrength(yPri, variance) : 0;
                if (adjPri != 0 || ySec != 0)
                {
                    if (useSse41)
                        FilterBlockByteSimd(pY + dyOff, pPy + (2 * pStr) + 2, yStr, pStr, adjPri, ySec, yPri != 0 ? dir : 0,
                            damping, 8, 8, haveLeft, haveRight, haveTop, haveBottom);
                    else
                        FilterBlockByteVector128(pY + dyOff, pPy + (2 * pStr) + 2, yStr, pStr, adjPri, ySec, yPri != 0 ? dir : 0,
                            damping, 8, 8, haveLeft, haveRight, haveTop, haveBottom);
                }
            }

            if (hasUv)
            {
                if (uvLvl != 0)
                {
                    BuildPatch(patchU, uPlane!.RawArray, duvOff, uvStr, prevTopU, wUv,
                        isLastInBand ? borders.BoundsU : null, botBaseUv, left2U, uxPx, cw, ch, haveLeft, haveRight, haveTop, haveBottom, left2U);
                    BuildPatch(patchV, vPlane!.RawArray, duvOff, uvStr, prevTopV, wUv,
                        isLastInBand ? borders.BoundsV : null, botBaseUv, left2V, uxPx, cw, ch, haveLeft, haveRight, haveTop, haveBottom, left2V);

                    int uvDir = uvPri != 0 ? (is422 ? UvDir422[dir] : dir) : 0;
                    TPixel[] uArrT = uPlane.RawArray, vArrT = vPlane.RawArray;
                    fixed (byte* pU = Unsafe.As<TPixel[], byte[]>(ref uArrT), pV = Unsafe.As<TPixel[], byte[]>(ref vArrT),
                                 pPu = Unsafe.As<TPixel[], byte[]>(ref patchU), pPv = Unsafe.As<TPixel[], byte[]>(ref patchV))
                    {
                        if (useSse41)
                        {
                            FilterBlockByteSimd(pU + duvOff, pPu + (2 * pStr) + 2, uvStr, pStr, uvPri, uvSec, uvDir, damping - 1, cw, ch, haveLeft, haveRight, haveTop, haveBottom);
                            FilterBlockByteSimd(pV + duvOff, pPv + (2 * pStr) + 2, uvStr, pStr, uvPri, uvSec, uvDir, damping - 1, cw, ch, haveLeft, haveRight, haveTop, haveBottom);
                        }
                        else
                        {
                            FilterBlockByteVector128(pU + duvOff, pPu + (2 * pStr) + 2, uvStr, pStr, uvPri, uvSec, uvDir, damping - 1, cw, ch, haveLeft, haveRight, haveTop, haveBottom);
                            FilterBlockByteVector128(pV + duvOff, pPv + (2 * pStr) + 2, uvStr, pStr, uvPri, uvSec, uvDir, damping - 1, cw, ch, haveLeft, haveRight, haveTop, haveBottom);
                        }
                    }
                }
                else if (haveRight)
                {
                    for (int yy = 0; yy < ch; yy++)
                    {
                        left2U[(yy * 2) + 0] = uPlane!.RawArray[duvOff + (yy * uvStr) + cw - 2];
                        left2U[(yy * 2) + 1] = uPlane.RawArray[duvOff + (yy * uvStr) + cw - 1];
                        left2V[(yy * 2) + 0] = vPlane!.RawArray[duvOff + (yy * uvStr) + cw - 2];
                        left2V[(yy * 2) + 1] = vPlane.RawArray[duvOff + (yy * uvStr) + cw - 1];
                    }
                }
            }
        }
    }

    internal static int AdjustStrength(int strength, uint variance)
    {
        if (variance == 0) return 0;
        int i = (variance >> 6) != 0 ? Math.Min(Av1Constants.FloorLog2((int)(variance >> 6)), 12) : 0;
        return ((strength * (4 + i)) + 8) >> 4;
    }

    internal static int FindDirection<TPixel>(ReadOnlySpan<TPixel> img, int offset, int stride, int bitDepthMin8, out uint variance)
        where TPixel : unmanaged
    {
        Span<int> hv = stackalloc int[16];
        Span<int> diag = stackalloc int[30];
        Span<int> alt = stackalloc int[44];
        for (int y = 0; y < 8; y++)
        {
            int row = offset + (y * stride);
            for (int x = 0; x < 8; x++)
            {
                int px = (ReadPx(img, row + x) >> bitDepthMin8) - 128;
                diag[y + x] += px;
                alt[y + (x >> 1)] += px;
                hv[y] += px;
                alt[11 + 3 + y - (x >> 1)] += px;
                diag[15 + 7 + y - x] += px;
                alt[22 + 3 - (y >> 1) + x] += px;
                hv[8 + x] += px;
                alt[33 + (y >> 1) + x] += px;
            }
        }

        Span<uint> cost = stackalloc uint[8];
        for (int n = 0; n < 8; n++)
        {
            cost[2] += (uint)(hv[n] * hv[n]);
            cost[6] += (uint)(hv[8 + n] * hv[8 + n]);
        }
        cost[2] *= 105;
        cost[6] *= 105;

        for (int n = 0; n < 7; n++)
        {
            uint d = DivTable[n];
            cost[0] += (uint)((diag[n] * diag[n]) + (diag[14 - n] * diag[14 - n])) * d;
            cost[4] += (uint)((diag[15 + n] * diag[15 + n]) + (diag[15 + 14 - n] * diag[15 + 14 - n])) * d;
        }
        cost[0] += (uint)(diag[7] * diag[7]) * 105;
        cost[4] += (uint)(diag[22] * diag[22]) * 105;

        for (int n = 0; n < 4; n++)
        {
            int ab = n * 11;
            uint c = 0;
            for (int m = 0; m < 5; m++) c += (uint)(alt[ab + 3 + m] * alt[ab + 3 + m]);
            c *= 105;
            for (int m = 0; m < 3; m++)
                c += (uint)((alt[ab + m] * alt[ab + m]) + (alt[ab + 10 - m] * alt[ab + 10 - m])) * DivTable[(2 * m) + 1];
            cost[(n * 2) + 1] = c;
        }

        int bestDir = 0; uint bestCost = cost[0];
        for (int n = 1; n < 8; n++)
            if (cost[n] > bestCost) { bestCost = cost[n]; bestDir = n; }
        variance = (bestCost - cost[(bestDir + 4) & 7]) >> 10;
        return bestDir;
    }

    internal static void FilterBlockStrided<TPixel>(
        Span<TPixel> dst, int dstOff, int dstStride,
        ReadOnlySpan<TPixel> src, int srcOff, int srcStride,
        int pri, int sec, int dir, int damping, int w, int h,
        bool haveLeft, bool haveRight, bool haveTop, bool haveBottom, int bitDepthMin8)
        where TPixel : unmanaged
    {
        const int tmpStride = 12;
        Span<int> tmp = stackalloc int[144];
        tmp.Fill(-1);

        const int tmpOrigin = (2 * tmpStride) + 2;
        int y0 = haveTop ? -2 : 0;
        int y1 = h + (haveBottom ? 2 : 0);
        int x0 = haveLeft ? -2 : 0;
        int x1 = w + (haveRight ? 2 : 0);
        for (int y = y0; y < y1; y++)
        {
            int sRow = srcOff + (y * srcStride);
            int tRow = tmpOrigin + (y * tmpStride);
            for (int x = x0; x < x1; x++)
                tmp[tRow + x] = ReadPx(src, sRow + x);
        }

        int priTap0 = 4 - ((pri >> bitDepthMin8) & 1);
        int priTap1 = (priTap0 & 3) | 2;
        int priShift = pri != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(pri)) : 0;
        int secShift = sec != 0 ? damping - Av1Constants.FloorLog2(sec) : 0;
        bool clampMinMax = pri != 0 && sec != 0;

        ReadOnlySpan<sbyte> dirs = Av1Tables.CdefDirections;
        int offP0 = dirs[((dir + 2) * 2) + 0];
        int offP1 = dirs[((dir + 2) * 2) + 1];
        int offS0a = dirs[((dir + 4) * 2) + 0];
        int offS0b = dirs[(dir * 2) + 0];
        int offS1a = dirs[((dir + 4) * 2) + 1];
        int offS1b = dirs[(dir * 2) + 1];

        for (int y = 0; y < h; y++)
        {
            int tRow = tmpOrigin + (y * tmpStride);
            int dRow = dstOff + (y * dstStride);
            for (int x = 0; x < w; x++)
            {
                int px = tmp[tRow + x];
                int sum = 0, min = px, max = px;

                static void Accum(ReadOnlySpan<int> t, int tIdx, int px, int off, int strength, int shift, int wt, bool clamp, ref int sum, ref int min, ref int max)
                {
                    int p = t[tIdx + off];
                    if (p < 0) return;
                    sum += wt * Constrain(p - px, strength, shift);
                    if (clamp)
                    {
                        if (p < min) min = p;
                        if (p > max) max = p;
                    }
                }

                int tIdx = tRow + x;
                if (pri != 0)
                {
                    Accum(tmp, tIdx, px, offP0, pri, priShift, priTap0, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, -offP0, pri, priShift, priTap0, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, offP1, pri, priShift, priTap1, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, -offP1, pri, priShift, priTap1, clampMinMax, ref sum, ref min, ref max);
                }
                if (sec != 0)
                {
                    Accum(tmp, tIdx, px, offS0a, sec, secShift, 2, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, -offS0a, sec, secShift, 2, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, offS0b, sec, secShift, 2, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, -offS0b, sec, secShift, 2, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, offS1a, sec, secShift, 1, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, -offS1a, sec, secShift, 1, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, offS1b, sec, secShift, 1, clampMinMax, ref sum, ref min, ref max);
                    Accum(tmp, tIdx, px, -offS1b, sec, secShift, 1, clampMinMax, ref sum, ref min, ref max);
                }

                int res = px + ((8 + sum - (sum < 0 ? 1 : 0)) >> 4);
                if (clampMinMax) res = Math.Clamp(res, min, max);
                WritePx(dst, dRow + x, Av1Constants.ClipBitDepth(res, (256 << bitDepthMin8) - 1));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Constrain(int diff, int threshold, int shift)
    {
        if (threshold == 0) return 0;
        int abs = Math.Abs(diff);
        int lim = Math.Max(0, threshold - (abs >> shift));
        return diff < 0 ? -Math.Min(abs, lim) : Math.Min(abs, lim);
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

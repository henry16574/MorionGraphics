using System.Buffers;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §8.7.2 去區塊濾波（Deblocking Filter：BS=0/1/2、強／弱亮度濾波與色度濾波）
/// 與 §8.7.3 樣本適應性偏移（SAO：BO 帶狀偏移與 EO0..EO3 邊緣偏移）。
/// </summary>
internal static partial class HevcLoopFilters
{
    // Table 8-13: beta' table for QP 0..51
    private static readonly byte[] BetaTable =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 20, 22, 24,
        26, 28, 30, 32, 34, 36, 38, 40, 42, 44, 46, 48, 50, 52, 54, 56,
        58, 60, 62, 64
    ];

    // Table 8-14: tc' table for QP 0..53
    private static readonly byte[] TcTable =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 3,
        3, 3, 3, 4, 4, 4, 5, 5, 6, 6, 7, 8, 9, 10, 11, 13,
        14, 16, 18, 20, 22, 24
    ];

    public static void ApplyDeblockingFilter(HevcFrameBuffer fb, HevcPps pps)
    {
        int w = fb.Width;
        int h = fb.Height;
        int gridW = fb.GridW4;
        int gridH = fb.GridH4;

        // Vertical edges (x in multiples of 8 pixels)
        for (int x = 8; x < w; x += 8)
        {
            int x4 = x >> 2;
            for (int y = 0; y < h; y += 4)
            {
                int y4 = y >> 2;
                int ctbX = x >> fb.Sps.Log2CtbSize;
                int ctbY = y >> fb.Sps.Log2CtbSize;
                int ctbRs = (ctbY * fb.CtbsW) + ctbX;
                if (fb.CtbDeblockDisabled[ctbRs] != 0) continue;
                if (!fb.AreSameSliceOrTile(x4 - 1, y4, x4, y4, pps)) continue;

                int idxQ = (y4 * gridW) + x4;
                int idxP = idxQ - 1;
                if (fb.TuBoundaryV[idxQ] == 0 && fb.PuBoundaryV[idxQ] == 0) continue;

                int bs = ComputeBoundaryStrength(fb, idxP, idxQ, true);
                if (bs == 0) continue;

                int qP = (fb.QpY[idxP] + fb.QpY[idxQ] + 1) >> 1;
                int betaOff = fb.CtbBetaOffDiv2[ctbRs] << 1;
                int tcOff = fb.CtbTcOffDiv2[ctbRs] << 1;
                int qBeta = Math.Clamp(qP + betaOff, 0, 51);
                int qTc = Math.Clamp(qP + (2 * (bs - 1)) + tcOff, 0, 53);

                bool skipP = (fb.PcmFlag[idxP] != 0 && fb.Sps.PcmLoopFilterDisabled) || fb.TransquantBypass[idxP] != 0;
                bool skipQ = (fb.PcmFlag[idxQ] != 0 && fb.Sps.PcmLoopFilterDisabled) || fb.TransquantBypass[idxQ] != 0;

                if (y + 4 <= h && (y & 7) == 0 && y + 8 <= h)
                {
                    int idxQ1 = ((y4 + 1) * gridW) + x4;
                    int bs1 = ComputeBoundaryStrength(fb, idxQ1 - 1, idxQ1, true);
                    int qP1 = (fb.QpY[idxQ1 - 1] + fb.QpY[idxQ1] + 1) >> 1;
                    bool skipP1 = (fb.PcmFlag[idxQ1 - 1] != 0 && fb.Sps.PcmLoopFilterDisabled) || fb.TransquantBypass[idxQ1 - 1] != 0;
                    bool skipQ1 = (fb.PcmFlag[idxQ1] != 0 && fb.Sps.PcmLoopFilterDisabled) || fb.TransquantBypass[idxQ1] != 0;
                    if (bs == bs1 && qP == qP1 && !skipP && !skipQ && !skipP1 && !skipQ1 &&
                        (fb.TuBoundaryV[idxQ1] != 0 || fb.PuBoundaryV[idxQ1] != 0) &&
                        fb.AreSameSliceOrTile(x4 - 1, y4 + 1, x4, y4 + 1, pps))
                    {
                        FilterLumaEdge8(fb, x, y, true, qBeta, qTc, skipP, skipQ);
                        if (fb.ChromaArrayType != 0 && bs == 2 && (x % (8 * fb.SubWidthC) == 0))
                        {
                            FilterChromaEdge(fb, pps, x / fb.SubWidthC, y / fb.SubHeightC, true, qP, tcOff, Math.Max(1, 8 / fb.SubHeightC), skipP, skipQ);
                        }
                        y += 4;
                        continue;
                    }
                }
                FilterLumaEdge4(fb, x, y, true, qBeta, qTc, skipP, skipQ);
                if (fb.ChromaArrayType != 0 && bs == 2 && (x % (8 * fb.SubWidthC) == 0))
                    FilterChromaEdge(fb, pps, x / fb.SubWidthC, y / fb.SubHeightC, true, qP, tcOff, Math.Max(1, 4 / fb.SubHeightC), skipP, skipQ);
            }
        }

        // Horizontal edges (y in multiples of 8 pixels)
        for (int y = 8; y < h; y += 8)
        {
            int y4 = y >> 2;
            for (int x = 0; x < w; x += 4)
            {
                int x4 = x >> 2;
                int ctbX = x >> fb.Sps.Log2CtbSize;
                int ctbY = y >> fb.Sps.Log2CtbSize;
                int ctbRs = (ctbY * fb.CtbsW) + ctbX;
                if (fb.CtbDeblockDisabled[ctbRs] != 0) continue;
                if (!fb.AreSameSliceOrTile(x4, y4 - 1, x4, y4, pps)) continue;

                int idxQ = (y4 * gridW) + x4;
                int idxP = ((y4 - 1) * gridW) + x4;
                if (fb.TuBoundaryH[idxQ] == 0 && fb.PuBoundaryH[idxQ] == 0) continue;

                int bs = ComputeBoundaryStrength(fb, idxP, idxQ, false);
                if (bs == 0) continue;

                int qP = (fb.QpY[idxP] + fb.QpY[idxQ] + 1) >> 1;
                int betaOff = fb.CtbBetaOffDiv2[ctbRs] << 1;
                int tcOff = fb.CtbTcOffDiv2[ctbRs] << 1;
                int qBeta = Math.Clamp(qP + betaOff, 0, 51);
                int qTc = Math.Clamp(qP + (2 * (bs - 1)) + tcOff, 0, 53);

                bool skipP = (fb.PcmFlag[idxP] != 0 && fb.Sps.PcmLoopFilterDisabled) || fb.TransquantBypass[idxP] != 0;
                bool skipQ = (fb.PcmFlag[idxQ] != 0 && fb.Sps.PcmLoopFilterDisabled) || fb.TransquantBypass[idxQ] != 0;

                FilterLumaEdge4(fb, x, y, false, qBeta, qTc, skipP, skipQ);
                if (fb.ChromaArrayType != 0 && bs == 2 && (y % (8 * fb.SubHeightC) == 0))
                    FilterChromaEdge(fb, pps, x / fb.SubWidthC, y / fb.SubHeightC, false, qP, tcOff, Math.Max(1, 4 / fb.SubWidthC), skipP, skipQ);
            }
        }
    }

    private static int ComputeBoundaryStrength(HevcFrameBuffer fb, int idxP, int idxQ, bool vertical)
    {
        bool tuEdge = vertical ? fb.TuBoundaryV[idxQ] != 0 : fb.TuBoundaryH[idxQ] != 0;
        bool puEdge = vertical ? fb.PuBoundaryV[idxQ] != 0 : fb.PuBoundaryH[idxQ] != 0;
        if (!tuEdge && !puEdge) return 0;

        if (fb.PredMode[idxP] == (byte)HevcPredMode.Intra || fb.PredMode[idxQ] == (byte)HevcPredMode.Intra)
            return 2;

        if (tuEdge && (fb.CbfY[idxP] != 0 || fb.CbfY[idxQ] != 0))
            return 1;

        if (!puEdge) return 0;

        HevcMvField mp = fb.MvFields[idxP];
        HevcMvField mq = fb.MvFields[idxQ];
        int pPoc0 = (mp.PredFlag & 1) != 0 ? mp.Poc0 : int.MinValue;
        int pPoc1 = (mp.PredFlag & 2) != 0 ? mp.Poc1 : int.MinValue;
        int qPoc0 = (mq.PredFlag & 1) != 0 ? mq.Poc0 : int.MinValue;
        int qPoc1 = (mq.PredFlag & 2) != 0 ? mq.Poc1 : int.MinValue;

        if ((pPoc0 == qPoc0 && pPoc1 == qPoc1) || (pPoc0 == qPoc1 && pPoc1 == qPoc0))
        {
            if (pPoc0 == pPoc1)
            {
                bool same = (Math.Abs(mp.Mv0.X - mq.Mv0.X) < 4 && Math.Abs(mp.Mv0.Y - mq.Mv0.Y) < 4 &&
                             Math.Abs(mp.Mv1.X - mq.Mv1.X) < 4 && Math.Abs(mp.Mv1.Y - mq.Mv1.Y) < 4) ||
                            (Math.Abs(mp.Mv0.X - mq.Mv1.X) < 4 && Math.Abs(mp.Mv0.Y - mq.Mv1.Y) < 4 &&
                             Math.Abs(mp.Mv1.X - mq.Mv0.X) < 4 && Math.Abs(mp.Mv1.Y - mq.Mv0.Y) < 4);
                return same ? 0 : 1;
            }
            if (pPoc0 == qPoc0 && pPoc1 == qPoc1)
            {
                if (Math.Abs(mp.Mv0.X - mq.Mv0.X) >= 4 || Math.Abs(mp.Mv0.Y - mq.Mv0.Y) >= 4 ||
                    Math.Abs(mp.Mv1.X - mq.Mv1.X) >= 4 || Math.Abs(mp.Mv1.Y - mq.Mv1.Y) >= 4)
                    return 1;
                return 0;
            }
            if (Math.Abs(mp.Mv0.X - mq.Mv1.X) >= 4 || Math.Abs(mp.Mv0.Y - mq.Mv1.Y) >= 4 ||
                Math.Abs(mp.Mv1.X - mq.Mv0.X) >= 4 || Math.Abs(mp.Mv1.Y - mq.Mv0.Y) >= 4)
                return 1;
            return 0;
        }
        return 1;
    }

    private static void FilterLumaEdge8(
        HevcFrameBuffer fb, int x, int y, bool vertical, int qBeta, int qTc, bool skipP, bool skipQ)
    {
        FilterLumaEdge4(fb, x, y, vertical, qBeta, qTc, skipP, skipQ);
        if (vertical)
            FilterLumaEdge4(fb, x, y + 4, vertical, qBeta, qTc, skipP, skipQ);
        else
            FilterLumaEdge4(fb, x + 4, y, vertical, qBeta, qTc, skipP, skipQ);
    }

    private static void FilterLumaEdge4(
        HevcFrameBuffer fb, int x, int y, bool vertical, int qBeta, int qTc, bool skipP, bool skipQ)
    {
        ushort[] yPlane = fb.PlaneY;
        int w = fb.Width;
        int h = fb.Height;
        int bd = fb.BitDepthLuma;
        int maxVal = (1 << bd) - 1;
        int beta = BetaTable[qBeta] << (bd - 8);
        int tc = TcTable[qTc] << (bd - 8);
        if (tc <= 0) return;

        int dStep = vertical ? w : 1; // along edge
        int nStep = vertical ? 1 : w; // across edge

        int base0 = (y * w) + x;
        int base3 = base0 + (3 * dStep);
        if (vertical ? (y + 3 >= h || x < 4 || x + 3 >= w) : (x + 3 >= w || y < 4 || y + 3 >= h))
            return;

        int dp0 = Math.Abs(yPlane[base0 - (3 * nStep)] - (2 * yPlane[base0 - (2 * nStep)]) + yPlane[base0 - nStep]);
        int dq0 = Math.Abs(yPlane[base0] - (2 * yPlane[base0 + nStep]) + yPlane[base0 + (2 * nStep)]);
        int dp3 = Math.Abs(yPlane[base3 - (3 * nStep)] - (2 * yPlane[base3 - (2 * nStep)]) + yPlane[base3 - nStep]);
        int dq3 = Math.Abs(yPlane[base3] - (2 * yPlane[base3 + nStep]) + yPlane[base3 + (2 * nStep)]);
        int d = dp0 + dq0 + dp3 + dq3;
        if (d >= beta) return;

        int dpq = (2 * (dp0 + dq0)) < (beta >> 2) ? 1 : 0;
        int dpq3 = (2 * (dp3 + dq3)) < (beta >> 2) ? 1 : 0;
        bool strong = dpq != 0 && dpq3 != 0 &&
                      Math.Abs(yPlane[base0 - (4 * nStep)] - yPlane[base0 - nStep]) + Math.Abs(yPlane[base0] - yPlane[base0 + (3 * nStep)]) < (beta >> 3) &&
                      Math.Abs(yPlane[base3 - (4 * nStep)] - yPlane[base3 - nStep]) + Math.Abs(yPlane[base3] - yPlane[base3 + (3 * nStep)]) < (beta >> 3) &&
                      Math.Abs(yPlane[base0 - nStep] - yPlane[base0]) < ((5 * tc + 1) >> 1) &&
                      Math.Abs(yPlane[base3 - nStep] - yPlane[base3]) < ((5 * tc + 1) >> 1);

        int dp = dp0 + dp3;
        int dq = dq0 + dq3;
        bool ndP = dp < (beta + (beta >> 1)) >> 3;
        bool ndQ = dq < (beta + (beta >> 1)) >> 3;

        if (Sse41.IsSupported && bd <= 14 && (vertical || x + 8 <= w))
        {
            FilterLumaEdge4Simd(yPlane, w, bd, x, y, vertical, beta, tc, strong, ndP, ndQ, skipP, skipQ);
            return;
        }
        if (!Sse41.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && bd <= 14)
        {
            FilterLumaEdge4Vector128(yPlane, w, bd, x, y, vertical, tc, strong, ndP, ndQ, skipP, skipQ);
            return;
        }

        FilterLumaEdge4Scalar(yPlane, w, bd, maxVal, base0, dStep, nStep, tc, strong, ndP, ndQ, skipP, skipQ);
    }

    internal static void FilterLumaEdge4Scalar(
        ushort[] yPlane, int w, int bd, int maxVal, int base0, int dStep, int nStep,
        int tc, bool strong, bool ndP, bool ndQ, bool skipP, bool skipQ)
    {
        _ = w; _ = bd;
        for (int k = 0; k < 4; k++)
        {
            int o = base0 + (k * dStep);
            int p3 = yPlane[o - (4 * nStep)];
            int p2 = yPlane[o - (3 * nStep)];
            int p1 = yPlane[o - (2 * nStep)];
            int p0 = yPlane[o - nStep];
            int q0 = yPlane[o];
            int q1 = yPlane[o + nStep];
            int q2 = yPlane[o + (2 * nStep)];
            int q3 = yPlane[o + (3 * nStep)];

            if (strong)
            {
                int tc2 = tc << 1;
                if (!skipP)
                {
                    yPlane[o - nStep] = (ushort)Math.Clamp(p0 + Math.Clamp(((p2 + (2 * p1) + (2 * p0) + (2 * q0) + q1 + 4) >> 3) - p0, -tc2, tc2), 0, maxVal);
                    yPlane[o - (2 * nStep)] = (ushort)Math.Clamp(p1 + Math.Clamp(((p2 + p1 + p0 + q0 + 2) >> 2) - p1, -tc2, tc2), 0, maxVal);
                    yPlane[o - (3 * nStep)] = (ushort)Math.Clamp(p2 + Math.Clamp((((2 * p3) + (3 * p2) + p1 + p0 + q0 + 4) >> 3) - p2, -tc2, tc2), 0, maxVal);
                }
                if (!skipQ)
                {
                    yPlane[o] = (ushort)Math.Clamp(q0 + Math.Clamp(((p1 + (2 * p0) + (2 * q0) + (2 * q1) + q2 + 4) >> 3) - q0, -tc2, tc2), 0, maxVal);
                    yPlane[o + nStep] = (ushort)Math.Clamp(q1 + Math.Clamp(((p0 + q0 + q1 + q2 + 2) >> 2) - q1, -tc2, tc2), 0, maxVal);
                    yPlane[o + (2 * nStep)] = (ushort)Math.Clamp(q2 + Math.Clamp(((p0 + q0 + q1 + (3 * q2) + (2 * q3) + 4) >> 3) - q2, -tc2, tc2), 0, maxVal);
                }
            }
            else
            {
                int delta = ((9 * (q0 - p0)) - (3 * (q1 - p1)) + 8) >> 4;
                if (Math.Abs(delta) < tc * 10)
                {
                    delta = Math.Clamp(delta, -tc, tc);
                    if (!skipP)
                        yPlane[o - nStep] = (ushort)Math.Clamp(p0 + delta, 0, maxVal);
                    if (!skipQ)
                        yPlane[o] = (ushort)Math.Clamp(q0 - delta, 0, maxVal);
                    int tcHalf = tc >> 1;
                    if (ndP && !skipP)
                    {
                        int dp1 = Math.Clamp((((p2 + p0 + 1) >> 1) - p1 + delta) >> 1, -tcHalf, tcHalf);
                        yPlane[o - (2 * nStep)] = (ushort)Math.Clamp(p1 + dp1, 0, maxVal);
                    }
                    if (ndQ && !skipQ)
                    {
                        int dq1 = Math.Clamp((((q2 + q0 + 1) >> 1) - q1 - delta) >> 1, -tcHalf, tcHalf);
                        yPlane[o + nStep] = (ushort)Math.Clamp(q1 + dq1, 0, maxVal);
                    }
                }
            }
        }
    }

    private static void FilterChromaEdge(
        HevcFrameBuffer fb, HevcPps pps, int cx, int cy, bool vertical, int qP, int tcOff, int count, bool skipP, bool skipQ)
    {
        int bd = fb.BitDepthChroma;
        int maxVal = (1 << bd) - 1;
        int cw = fb.ChromaWidth;
        int ch = fb.ChromaHeight;
        int dStep = vertical ? cw : 1;
        int nStep = vertical ? 1 : cw;

        for (int cIdx = 1; cIdx <= 2; cIdx++)
        {
            int ppsOff = cIdx == 1 ? pps.CbQpOffset : pps.CrQpOffset;
            int qpC = HevcTransformAndQuant.DeriveChromaQp(qP, ppsOff, 0, 0, fb.ChromaArrayType, 0);
            int qTc = Math.Clamp(qpC + 2 + tcOff, 0, 53);
            int tc = TcTable[qTc] << (bd - 8);
            if (tc <= 0) continue;

            ushort[] plane = fb.GetPlane(cIdx);
            for (int k = 0; k < count; k++)
            {
                int px = vertical ? cx : cx + k;
                int py = vertical ? cy + k : cy;
                if (vertical ? (py >= ch || px < 2 || px + 1 >= cw) : (px >= cw || py < 2 || py + 1 >= ch))
                    continue;
                int o = (py * cw) + px;
                int p1 = plane[o - (2 * nStep)];
                int p0 = plane[o - nStep];
                int q0 = plane[o];
                int q1 = plane[o + nStep];
                int delta = Math.Clamp(((((q0 - p0) << 2) + p1 - q1) + 4) >> 3, -tc, tc);
                if (!skipP) plane[o - nStep] = (ushort)Math.Clamp(p0 + delta, 0, maxVal);
                if (!skipQ) plane[o] = (ushort)Math.Clamp(q0 - delta, 0, maxVal);
            }
        }
    }

    /// <summary>ITU-T H.265 §8.7.3 樣本適應性偏移（SAO：BO 與 EO0..EO3）。</summary>
    public static void ApplySaoFilter(HevcFrameBuffer fb, HevcPps pps)
    {
        if (!fb.Sps.SaoEnabled) return;

        int ctbSize = fb.Sps.CtbSizeY;
        int yLen = fb.Width * fb.Height;
        int cbLen = fb.ChromaArrayType == 0 ? 0 : fb.ChromaWidth * fb.ChromaHeight;
        int crLen = cbLen;
        ushort[] srcY = ArrayPool<ushort>.Shared.Rent(yLen);
        ushort[]? srcCb = cbLen > 0 ? ArrayPool<ushort>.Shared.Rent(cbLen) : null;
        ushort[]? srcCr = crLen > 0 ? ArrayPool<ushort>.Shared.Rent(crLen) : null;
        try
        {
            Array.Copy(fb.PlaneY, 0, srcY, 0, yLen);
            if (srcCb is not null) Array.Copy(fb.PlaneCb, 0, srcCb, 0, cbLen);
            if (srcCr is not null) Array.Copy(fb.PlaneCr, 0, srcCr, 0, crLen);

            bool fastTileMode = !pps.TilesEnabled || pps.LoopFilterAcrossTilesEnabled;
            for (int cy = 0; cy < fb.CtbsH; cy++)
            {
                for (int cx = 0; cx < fb.CtbsW; cx++)
                {
                    int rs = (cy * fb.CtbsW) + cx;
                    HevcSaoParams sao = fb.SaoParams[rs];
                    int x0 = cx * ctbSize;
                    int y0 = cy * ctbSize;
                    int bw = Math.Min(ctbSize, fb.Width - x0);
                    int bh = Math.Min(ctbSize, fb.Height - y0);
                    bool fastAcrossBoundary = fastTileMode && fb.CtbFilterAcrossSlices[rs] != 0;

                    if (fb.CtbSaoLuma[rs] != 0 && sao.TypeIdxY != 0)
                    {
                        bool fastYNoPcm = fb.BitDepthLuma <= 14 && CtuHasNoPcmOrBypass(fb, x0, y0, bw, bh, 1, 1);
                        if (Avx2.IsSupported && fastYNoPcm && sao.TypeIdxY == 1)
                        {
                            ApplySaoBoAvx2(srcY, fb.PlaneY, fb.Width, x0, y0, bw, bh,
                                fb.BitDepthLuma, sao.BandPosY, sao.OffsetY0, sao.OffsetY1, sao.OffsetY2, sao.OffsetY3);
                        }
                        else if (Avx2.IsSupported && fastYNoPcm && fastAcrossBoundary)
                        {
                            (int dx, int dy) = sao.TypeIdxY switch { 2 => (1, 0), 3 => (0, 1), 4 => (1, 1), _ => (1, -1) };
                            ApplySaoEoAvx2(srcY, fb.PlaneY, fb.Width, fb.Height, x0, y0, bw, bh,
                                fb.BitDepthLuma, dx, dy, sao.OffsetY0, sao.OffsetY1, sao.OffsetY2, sao.OffsetY3);
                        }
                        else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fastYNoPcm && sao.TypeIdxY == 1)
                        {
                            ApplySaoBoVector128(srcY, fb.PlaneY, fb.Width, x0, y0, bw, bh,
                                fb.BitDepthLuma, sao.BandPosY, sao.OffsetY0, sao.OffsetY1, sao.OffsetY2, sao.OffsetY3);
                        }
                        else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fastYNoPcm && fastAcrossBoundary)
                        {
                            (int dx, int dy) = sao.TypeIdxY switch { 2 => (1, 0), 3 => (0, 1), 4 => (1, 1), _ => (1, -1) };
                            ApplySaoEoVector128(srcY, fb.PlaneY, fb.Width, fb.Height, x0, y0, bw, bh,
                                fb.BitDepthLuma, dx, dy, sao.OffsetY0, sao.OffsetY1, sao.OffsetY2, sao.OffsetY3);
                        }
                        else
                        {
                            ApplySaoCtu(srcY, fb.PlaneY, fb.Width, fb.Height, x0, y0, bw, bh,
                                fb.BitDepthLuma, sao.TypeIdxY, sao.BandPosY,
                                sao.OffsetY0, sao.OffsetY1, sao.OffsetY2, sao.OffsetY3,
                                fb, pps, rs, 1, 1);
                        }
                    }

                    if (fb.ChromaArrayType != 0 && fb.CtbSaoChroma[rs] != 0)
                    {
                        int cx0 = x0 / fb.SubWidthC;
                        int cy0 = y0 / fb.SubHeightC;
                        int cbw = Math.Min(ctbSize / fb.SubWidthC, fb.ChromaWidth - cx0);
                        int cbh = Math.Min(ctbSize / fb.SubHeightC, fb.ChromaHeight - cy0);
                        bool fastCNoPcm = fb.BitDepthChroma <= 14 && CtuHasNoPcmOrBypass(fb, cx0, cy0, cbw, cbh, fb.SubWidthC, fb.SubHeightC);

                        if (sao.TypeIdxCb != 0)
                        {
                            if (Avx2.IsSupported && fastCNoPcm && sao.TypeIdxCb == 1)
                                ApplySaoBoAvx2(srcCb!, fb.PlaneCb, fb.ChromaWidth, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, sao.BandPosCb, sao.OffsetCb0, sao.OffsetCb1, sao.OffsetCb2, sao.OffsetCb3);
                            else if (Avx2.IsSupported && fastCNoPcm && fastAcrossBoundary)
                            {
                                (int dx, int dy) = sao.TypeIdxCb switch { 2 => (1, 0), 3 => (0, 1), 4 => (1, 1), _ => (1, -1) };
                                ApplySaoEoAvx2(srcCb!, fb.PlaneCb, fb.ChromaWidth, fb.ChromaHeight, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, dx, dy, sao.OffsetCb0, sao.OffsetCb1, sao.OffsetCb2, sao.OffsetCb3);
                            }
                            else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fastCNoPcm && sao.TypeIdxCb == 1)
                                ApplySaoBoVector128(srcCb!, fb.PlaneCb, fb.ChromaWidth, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, sao.BandPosCb, sao.OffsetCb0, sao.OffsetCb1, sao.OffsetCb2, sao.OffsetCb3);
                            else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fastCNoPcm && fastAcrossBoundary)
                            {
                                (int dx, int dy) = sao.TypeIdxCb switch { 2 => (1, 0), 3 => (0, 1), 4 => (1, 1), _ => (1, -1) };
                                ApplySaoEoVector128(srcCb!, fb.PlaneCb, fb.ChromaWidth, fb.ChromaHeight, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, dx, dy, sao.OffsetCb0, sao.OffsetCb1, sao.OffsetCb2, sao.OffsetCb3);
                            }
                            else
                                ApplySaoCtu(srcCb!, fb.PlaneCb, fb.ChromaWidth, fb.ChromaHeight, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, sao.TypeIdxCb, sao.BandPosCb,
                                    sao.OffsetCb0, sao.OffsetCb1, sao.OffsetCb2, sao.OffsetCb3,
                                    fb, pps, rs, fb.SubWidthC, fb.SubHeightC);
                        }
                        if (sao.TypeIdxCr != 0)
                        {
                            if (Avx2.IsSupported && fastCNoPcm && sao.TypeIdxCr == 1)
                                ApplySaoBoAvx2(srcCr!, fb.PlaneCr, fb.ChromaWidth, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, sao.BandPosCr, sao.OffsetCr0, sao.OffsetCr1, sao.OffsetCr2, sao.OffsetCr3);
                            else if (Avx2.IsSupported && fastCNoPcm && fastAcrossBoundary)
                            {
                                (int dx, int dy) = sao.TypeIdxCr switch { 2 => (1, 0), 3 => (0, 1), 4 => (1, 1), _ => (1, -1) };
                                ApplySaoEoAvx2(srcCr!, fb.PlaneCr, fb.ChromaWidth, fb.ChromaHeight, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, dx, dy, sao.OffsetCr0, sao.OffsetCr1, sao.OffsetCr2, sao.OffsetCr3);
                            }
                            else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fastCNoPcm && sao.TypeIdxCr == 1)
                                ApplySaoBoVector128(srcCr!, fb.PlaneCr, fb.ChromaWidth, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, sao.BandPosCr, sao.OffsetCr0, sao.OffsetCr1, sao.OffsetCr2, sao.OffsetCr3);
                            else if (!Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && fastCNoPcm && fastAcrossBoundary)
                            {
                                (int dx, int dy) = sao.TypeIdxCr switch { 2 => (1, 0), 3 => (0, 1), 4 => (1, 1), _ => (1, -1) };
                                ApplySaoEoVector128(srcCr!, fb.PlaneCr, fb.ChromaWidth, fb.ChromaHeight, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, dx, dy, sao.OffsetCr0, sao.OffsetCr1, sao.OffsetCr2, sao.OffsetCr3);
                            }
                            else
                                ApplySaoCtu(srcCr!, fb.PlaneCr, fb.ChromaWidth, fb.ChromaHeight, cx0, cy0, cbw, cbh,
                                    fb.BitDepthChroma, sao.TypeIdxCr, sao.BandPosCr,
                                    sao.OffsetCr0, sao.OffsetCr1, sao.OffsetCr2, sao.OffsetCr3,
                                    fb, pps, rs, fb.SubWidthC, fb.SubHeightC);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(srcY);
            if (srcCb is not null) ArrayPool<ushort>.Shared.Return(srcCb);
            if (srcCr is not null) ArrayPool<ushort>.Shared.Return(srcCr);
        }
    }

    private static void ApplySaoCtu(
        ushort[] src, ushort[] dst, int w, int h, int x0, int y0, int bw, int bh,
        int bd, int typeIdx, int bandPos, int o0, int o1, int o2, int o3,
        HevcFrameBuffer fb, HevcPps pps, int ctbRs, int subW, int subH)
    {
        int maxVal = (1 << bd) - 1;
        bool bypassPcm = fb.Sps.PcmLoopFilterDisabled;

        if (typeIdx == 1) // Band Offset (BO)
        {
            int bandShift = bd - 5;
            Span<int> bandTable = stackalloc int[32];
            bandTable.Clear();
            bandTable[bandPos & 31] = o0;
            bandTable[(bandPos + 1) & 31] = o1;
            bandTable[(bandPos + 2) & 31] = o2;
            bandTable[(bandPos + 3) & 31] = o3;

            for (int y = y0; y < y0 + bh; y++)
            {
                int row = y * w;
                for (int x = x0; x < x0 + bw; x++)
                {
                    int idx4 = (((y * subH) >> 2) * fb.GridW4) + ((x * subW) >> 2);
                    if ((bypassPcm && fb.PcmFlag[idx4] != 0) || fb.TransquantBypass[idx4] != 0) continue;
                    int s = src[row + x];
                    dst[row + x] = (ushort)Math.Clamp(s + bandTable[s >> bandShift], 0, maxVal);
                }
            }
            return;
        }

        // Edge Offset (EO0=2: horiz, EO1=3: vert, EO2=4: 135°, EO3=5: 45°)
        (int dx, int dy) = typeIdx switch
        {
            2 => (1, 0),
            3 => (0, 1),
            4 => (1, 1),
            _ => (1, -1)
        };
        Span<int> edgeOffset = stackalloc int[5];
        edgeOffset[0] = 0;
        edgeOffset[1] = o0;
        edgeOffset[2] = o1;
        edgeOffset[3] = o2;
        edgeOffset[4] = o3;

        for (int y = y0; y < y0 + bh; y++)
        {
            int row = y * w;
            for (int x = x0; x < x0 + bw; x++)
            {
                int lx = x * subW;
                int ly = y * subH;
                int idx4 = ((ly >> 2) * fb.GridW4) + (lx >> 2);
                if ((bypassPcm && fb.PcmFlag[idx4] != 0) || fb.TransquantBypass[idx4] != 0) continue;

                int x1 = x - dx, y1 = y - dy;
                int x2 = x + dx, y2 = y + dy;
                if ((uint)x1 >= (uint)w || (uint)y1 >= (uint)h || (uint)x2 >= (uint)w || (uint)y2 >= (uint)h)
                    continue;

                int ctb1 = (((y1 * subH) >> fb.Sps.Log2CtbSize) * fb.CtbsW) + ((x1 * subW) >> fb.Sps.Log2CtbSize);
                int ctb2 = (((y2 * subH) >> fb.Sps.Log2CtbSize) * fb.CtbsW) + ((x2 * subW) >> fb.Sps.Log2CtbSize);
                if (pps.TilesEnabled && !pps.LoopFilterAcrossTilesEnabled)
                {
                    int tc = fb.CtbTileId[ctbRs];
                    if (fb.CtbTileId[ctb1] != tc || fb.CtbTileId[ctb2] != tc) continue;
                }
                if (fb.CtbFilterAcrossSlices[ctbRs] == 0)
                {
                    ushort sc = fb.CtbSliceStart[ctbRs];
                    if (fb.CtbSliceStart[ctb1] != sc || fb.CtbSliceStart[ctb2] != sc) continue;
                }

                int s = src[row + x];
                int n1 = src[(y1 * w) + x1];
                int n2 = src[(y2 * w) + x2];
                int sign1 = Math.Sign(s - n1);
                int sign2 = Math.Sign(s - n2);
                int edgeIdx = 2 + sign1 + sign2;
                int eoClass = edgeIdx switch
                {
                    0 => 1,
                    1 => 2,
                    3 => 3,
                    4 => 4,
                    _ => 0
                };
                dst[row + x] = (ushort)Math.Clamp(s + edgeOffset[eoClass], 0, maxVal);
            }
        }
    }
}

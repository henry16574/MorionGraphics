namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §8.5 完整 Inter 幀間預測引擎：
/// 支援 Merge/Skip（A1/B1/B0/A0/B2 空間候選 + TMVP 時域候選 + Combined Bi-pred + Zero）、
/// AMVP 候選推導、1/4 亮度 / 1/8 色度（4:2:0/4:2:2/4:4:4）8-tap / 4-tap MC 插值、
/// 單向／雙向預測平均與 §8.5.3.3.4 顯式加權預測。
/// </summary>
internal static class HevcInterPrediction
{
    // ITU-T H.265 Table 8-11: 8-tap luma interpolation filter coefficients
    private static readonly sbyte[,] LumaFilter =
    {
        {  0, 0,   0, 64,  0,   0, 0,  0 },
        { -1, 4, -10, 58, 17,  -5, 1,  0 },
        { -1, 4, -11, 40, 40, -11, 4, -1 },
        {  0, 1,  -5, 17, 58, -10, 4, -1 }
    };

    // ITU-T H.265 Table 8-12: 4-tap chroma interpolation filter coefficients (1/8 pel)
    private static readonly sbyte[,] ChromaFilter =
    {
        {  0, 64,  0,  0 },
        { -2, 58, 10, -2 },
        { -4, 54, 16, -2 },
        { -6, 46, 28, -4 },
        { -4, 36, 36, -4 },
        { -4, 28, 46, -6 },
        { -2, 16, 54, -4 },
        { -2, 10, 58, -2 }
    };

    public static HevcMvField DeriveMergeCandidate(
        HevcFrameBuffer fb,
        HevcPps pps,
        HevcSliceHeader sh,
        int xCb,
        int yCb,
        int cbSize,
        int xPb,
        int yPb,
        int nPbW,
        int nPbH,
        int partIdx,
        int partMode,
        int mergeIdx)
    {
        int maxCand = Math.Clamp(sh.MaxNumMergeCand, 1, 5);
        int targetIdx = Math.Clamp(mergeIdx, 0, maxCand - 1);

        // §8.5.3.2.2 Single merge list estimation region (MER)
        int log2Mer = pps.Log2ParallelMergeLevel;
        bool sameMer(int ax, int ay) =>
            (xPb >> log2Mer) == (ax >> log2Mer) && (yPb >> log2Mer) == (ay >> log2Mer);

        Span<HevcMvField> list = stackalloc HevcMvField[5];
        int count = 0;

        bool isSingleMer = (log2Mer > 2 && cbSize <= (1 << log2Mer));
        int ox = isSingleMer ? xCb : xPb;
        int oy = isSingleMer ? yCb : yPb;
        int ow = isSingleMer ? cbSize : nPbW;
        int oh = isSingleMer ? cbSize : nPbH;

        bool a1Avail = TryGetSpatialNeighbor(fb, pps, ox - 1, oy + oh - 1, xPb, yPb, out HevcMvField a1) &&
                       !sameMer(ox - 1, oy + oh - 1) &&
                       !IsSecondPartWithSameRef(partMode, partIdx, ox - 1, oy + oh - 1, xCb, yCb, cbSize);
        bool b1Avail = TryGetSpatialNeighbor(fb, pps, ox + ow - 1, oy - 1, xPb, yPb, out HevcMvField b1) &&
                       !sameMer(ox + ow - 1, oy - 1) &&
                       !IsSecondPartWithSameRef(partMode, partIdx, ox + ow - 1, oy - 1, xCb, yCb, cbSize);
        bool b0Avail = TryGetSpatialNeighbor(fb, pps, ox + ow, oy - 1, xPb, yPb, out HevcMvField b0) &&
                       !sameMer(ox + ow, oy - 1);
        bool a0Avail = TryGetSpatialNeighbor(fb, pps, ox - 1, oy + oh, xPb, yPb, out HevcMvField a0) &&
                       !sameMer(ox - 1, oy + oh);
        bool b2Avail = false;
        HevcMvField b2 = default;

        if (a1Avail) list[count++] = a1;
        if (b1Avail && (!a1Avail || !SameMotion(b1, a1)) && count < maxCand)
            list[count++] = b1;
        if (b0Avail && (!b1Avail || !SameMotion(b0, b1)) && count < maxCand)
            list[count++] = b0;
        if (a0Avail && (!a1Avail || !SameMotion(a0, a1)) && count < maxCand)
            list[count++] = a0;

        if (count < 4 && count < maxCand)
        {
            b2Avail = TryGetSpatialNeighbor(fb, pps, ox - 1, oy - 1, xPb, yPb, out b2) &&
                      !sameMer(ox - 1, oy - 1);
            if (b2Avail && (!a1Avail || !SameMotion(b2, a1)) && (!b1Avail || !SameMotion(b2, b1)))
                list[count++] = b2;
        }

        // Temporal merge candidate (TMVP): L0 and L1 are derived independently (§8.5.3.2.1)
        if (count < maxCand && sh.SliceTemporalMvpEnabled)
        {
            var tmvp = HevcMvField.Intra;
            if (TryGetCollocatedMv(fb, sh, xPb, yPb, nPbW, nPbH, 0, out HevcMv tmMv0, out bool ok0) && ok0)
            {
                tmvp.Mv0 = tmMv0;
                tmvp.RefIdx0 = 0;
                tmvp.PredFlag |= 1;
                tmvp.Poc0 = fb.RefPicList0[0]?.Poc ?? 0;
            }
            if (sh.SliceType == HevcSliceType.B &&
                TryGetCollocatedMv(fb, sh, xPb, yPb, nPbW, nPbH, 1, out HevcMv tmMv1, out bool ok1) && ok1)
            {
                tmvp.Mv1 = tmMv1;
                tmvp.RefIdx1 = 0;
                tmvp.PredFlag |= 2;
                tmvp.Poc1 = fb.RefPicList1[0]?.Poc ?? 0;
            }
            if (tmvp.PredFlag != 0)
                list[count++] = tmvp;
        }

        // §8.5.3.2.3 Combined bi-predictive merge candidates (B slices only)
        if (sh.SliceType == HevcSliceType.B && count >= 2 && count < maxCand)
        {
            int origCount = count;
            for (int cIdx = 0; cIdx < 12 && count < maxCand; cIdx++)
            {
                (int l0Idx, int l1Idx) = cIdx switch
                {
                    0 => (0, 1), 1 => (1, 0), 2 => (0, 2), 3 => (2, 0),
                    4 => (1, 2), 5 => (2, 1), 6 => (0, 3), 7 => (3, 0),
                    8 => (1, 3), 9 => (3, 1), 10 => (2, 3), _ => (3, 2)
                };
                if (l0Idx >= origCount || l1Idx >= origCount) continue;
                HevcMvField c0 = list[l0Idx];
                HevcMvField c1 = list[l1Idx];
                if ((c0.PredFlag & 1) == 0 || (c1.PredFlag & 2) == 0) continue;
                if (c0.Poc0 == c1.Poc1 && c0.Mv0 == c1.Mv1) continue;
                list[count++] = new HevcMvField
                {
                    Mv0 = c0.Mv0, RefIdx0 = c0.RefIdx0, Poc0 = c0.Poc0,
                    Mv1 = c1.Mv1, RefIdx1 = c1.RefIdx1, Poc1 = c1.Poc1,
                    PredFlag = 3
                };
            }
        }

        // §8.5.3.2.4 Zero motion vector candidates
        int numRef = sh.SliceType == HevcSliceType.B
            ? Math.Min(fb.NumRefL0, fb.NumRefL1)
            : fb.NumRefL0;
        int zeroIdx = 0;
        while (count < maxCand)
        {
            sbyte rIdx = (sbyte)(zeroIdx < numRef ? zeroIdx : 0);
            var zmv = new HevcMvField
            {
                Mv0 = HevcMv.Zero,
                RefIdx0 = rIdx,
                Poc0 = fb.RefPicList0[rIdx]?.Poc ?? 0,
                PredFlag = 1
            };
            if (sh.SliceType == HevcSliceType.B && rIdx < fb.NumRefL1)
            {
                zmv.Mv1 = HevcMv.Zero;
                zmv.RefIdx1 = rIdx;
                zmv.Poc1 = fb.RefPicList1[rIdx]?.Poc ?? 0;
                zmv.PredFlag = 3;
            }
            list[count++] = zmv;
            zeroIdx++;
        }

        return list[targetIdx];
    }

    public static HevcMv DeriveAmvpPredictor(
        HevcFrameBuffer fb,
        HevcPps pps,
        HevcSliceHeader sh,
        int xPb,
        int yPb,
        int nPbW,
        int nPbH,
        int refList,
        int refIdx,
        int mvpFlag)
    {
        HevcFrameBuffer? targetRef = refList == 0 ? fb.RefPicList0[refIdx] : fb.RefPicList1[refIdx];
        int targetPoc = targetRef?.Poc ?? 0;
        bool targetLt = targetRef?.IsLongTerm ?? false;

        Span<HevcMv> mvp = stackalloc HevcMv[2];
        int count = 0;

        // Spatial candidate A: A0 then A1
        bool foundA = TryFindSpatialAmvp(fb, pps, xPb - 1, yPb + nPbH, xPb, yPb, refList, targetPoc, targetLt, out HevcMv mvA, false) ||
                      TryFindSpatialAmvp(fb, pps, xPb - 1, yPb + nPbH - 1, xPb, yPb, refList, targetPoc, targetLt, out mvA, false);
        bool foundScaledA = false;
        if (!foundA && !targetLt)
        {
            foundScaledA = TryFindSpatialAmvp(fb, pps, xPb - 1, yPb + nPbH, xPb, yPb, refList, targetPoc, targetLt, out mvA, true) ||
                           TryFindSpatialAmvp(fb, pps, xPb - 1, yPb + nPbH - 1, xPb, yPb, refList, targetPoc, targetLt, out mvA, true);
        }
        if (foundA || foundScaledA) mvp[count++] = mvA;

        // Spatial candidate B: B0, B1, B2
        bool foundB = TryFindSpatialAmvp(fb, pps, xPb + nPbW, yPb - 1, xPb, yPb, refList, targetPoc, targetLt, out HevcMv mvB, false) ||
                      TryFindSpatialAmvp(fb, pps, xPb + nPbW - 1, yPb - 1, xPb, yPb, refList, targetPoc, targetLt, out mvB, false) ||
                      TryFindSpatialAmvp(fb, pps, xPb - 1, yPb - 1, xPb, yPb, refList, targetPoc, targetLt, out mvB, false);
        if (!foundB && !foundScaledA && !targetLt)
        {
            foundB = TryFindSpatialAmvp(fb, pps, xPb + nPbW, yPb - 1, xPb, yPb, refList, targetPoc, targetLt, out mvB, true) ||
                     TryFindSpatialAmvp(fb, pps, xPb + nPbW - 1, yPb - 1, xPb, yPb, refList, targetPoc, targetLt, out mvB, true) ||
                     TryFindSpatialAmvp(fb, pps, xPb - 1, yPb - 1, xPb, yPb, refList, targetPoc, targetLt, out mvB, true);
        }
        if (foundB && (count == 0 || mvp[0] != mvB) && count < 2)
            mvp[count++] = mvB;

        // Temporal candidate
        if (count < 2 && sh.SliceTemporalMvpEnabled &&
            TryGetCollocatedMv(fb, sh, xPb, yPb, nPbW, nPbH, refList, out HevcMv tmMv, out bool tmOk, refIdx) && tmOk)
        {
            if (count == 0 || mvp[0] != tmMv)
                mvp[count++] = tmMv;
        }

        while (count < 2) mvp[count++] = HevcMv.Zero;
        return mvp[mvpFlag & 1];
    }

    private static bool TryGetSpatialNeighbor(
        HevcFrameBuffer fb, HevcPps pps, int nx, int ny, int curX, int curY, out HevcMvField mv)
    {
        mv = HevcMvField.Intra;
        if (nx < 0 || ny < 0 || nx >= fb.Width || ny >= fb.Height) return false;
        int n4X = nx >> 2, n4Y = ny >> 2;
        int c4X = curX >> 2, c4Y = curY >> 2;
        if (!HevcIntraPrediction.IsBeforeInZScan(n4X, n4Y, c4X, c4Y, fb.Sps.Log2CtbSize - 2))
            return false;
        int nIdx = (n4Y * fb.GridW4) + n4X;
        int cIdx = (c4Y * fb.GridW4) + c4X;
        if (fb.SliceAddrRs[nIdx] != fb.SliceAddrRs[cIdx]) return false;
        if (pps.TilesEnabled)
        {
            int nTile = fb.CtbTileId[((ny >> fb.Sps.Log2CtbSize) * fb.CtbsW) + (nx >> fb.Sps.Log2CtbSize)];
            int cTile = fb.CtbTileId[((curY >> fb.Sps.Log2CtbSize) * fb.CtbsW) + (curX >> fb.Sps.Log2CtbSize)];
            if (nTile != cTile) return false;
        }
        if (fb.PredMode[nIdx] == (byte)HevcPredMode.Intra) return false;
        mv = fb.MvFields[nIdx];
        return mv.PredFlag != 0;
    }

    private static bool TryFindSpatialAmvp(
        HevcFrameBuffer fb, HevcPps pps, int nx, int ny, int curX, int curY,
        int refList, int targetPoc, bool targetLt, out HevcMv mvOut, bool allowScale)
    {
        mvOut = HevcMv.Zero;
        if (!TryGetSpatialNeighbor(fb, pps, nx, ny, curX, curY, out HevcMvField n))
            return false;

        int otherList = 1 - refList;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int l = attempt == 0 ? refList : otherList;
            bool has = l == 0 ? (n.PredFlag & 1) != 0 : (n.PredFlag & 2) != 0;
            if (!has) continue;
            int nRefIdx = l == 0 ? n.RefIdx0 : n.RefIdx1;
            int nPoc = l == 0 ? n.Poc0 : n.Poc1;
            HevcMv nMv = l == 0 ? n.Mv0 : n.Mv1;
            HevcFrameBuffer? nRefPic = l == 0
                ? (nRefIdx >= 0 && nRefIdx < 16 ? fb.RefPicList0[nRefIdx] : null)
                : (nRefIdx >= 0 && nRefIdx < 16 ? fb.RefPicList1[nRefIdx] : null);
            bool nLt = nRefPic?.IsLongTerm ?? false;

            if (!allowScale)
            {
                if (nPoc == targetPoc && nLt == targetLt)
                {
                    mvOut = nMv;
                    return true;
                }
            }
            else if (!nLt && !targetLt && nPoc != fb.Poc)
            {
                mvOut = ScaleMv(nMv, fb.Poc - nPoc, fb.Poc - targetPoc);
                return true;
            }
        }
        return false;
    }

    private static bool TryGetCollocatedMv(
        HevcFrameBuffer fb, HevcSliceHeader sh, int xPb, int yPb, int nPbW, int nPbH,
        int refList, out HevcMv mvOut, out bool ok, int targetRefIdx = 0)
    {
        mvOut = HevcMv.Zero;
        ok = false;
        HevcFrameBuffer? colPic = sh.CollocatedFromL0Flag
            ? fb.RefPicList0[Math.Clamp(sh.CollocatedRefIdx, 0, 15)]
            : fb.RefPicList1[Math.Clamp(sh.CollocatedRefIdx, 0, 15)];
        if (colPic is null) return false;

        int ctbMask = fb.Sps.CtbSizeY - 1;
        // Bottom-right position (H) first, else center (C3)
        int xColBr = xPb + nPbW;
        int yColBr = yPb + nPbH;
        bool useBr = ((yPb & ctbMask) + nPbH < fb.Sps.CtbSizeY) && xColBr < fb.Width && yColBr < fb.Height;

        int colX = useBr ? (xColBr & ~15) : ((xPb + (nPbW >> 1)) & ~15);
        int colY = useBr ? (yColBr & ~15) : ((yPb + (nPbH >> 1)) & ~15);

        if (!TrySampleCollocated(colPic, fb, sh, colX, colY, refList, targetRefIdx, out mvOut))
        {
            if (useBr)
            {
                colX = (xPb + (nPbW >> 1)) & ~15;
                colY = (yPb + (nPbH >> 1)) & ~15;
                if (!TrySampleCollocated(colPic, fb, sh, colX, colY, refList, targetRefIdx, out mvOut))
                    return false;
            }
            else
            {
                return false;
            }
        }
        ok = true;
        return true;
    }

    private static bool TrySampleCollocated(
        HevcFrameBuffer colPic, HevcFrameBuffer curr, HevcSliceHeader sh,
        int colX, int colY, int targetList, int targetRefIdx, out HevcMv mvOut)
    {
        mvOut = HevcMv.Zero;
        int x4 = Math.Clamp(colX >> 2, 0, colPic.GridW4 - 1);
        int y4 = Math.Clamp(colY >> 2, 0, colPic.GridH4 - 1);
        int idx = (y4 * colPic.GridW4) + x4;
        if (colPic.PredMode[idx] == (byte)HevcPredMode.Intra) return false;
        HevcMvField col = colPic.MvFields[idx];
        if (col.PredFlag == 0) return false;

        int srcList;
        if ((col.PredFlag & 1) != 0 && (col.PredFlag & 2) == 0) srcList = 0;
        else if ((col.PredFlag & 2) != 0 && (col.PredFlag & 1) == 0) srcList = 1;
        else
        {
            // Both lists available: check if all refs in curr have poc <= curr.Poc
            bool noBackward = true;
            for (int i = 0; i < curr.NumRefL0; i++)
                if (curr.RefPicList0[i]?.Poc > curr.Poc) noBackward = false;
            for (int i = 0; i < curr.NumRefL1; i++)
                if (curr.RefPicList1[i]?.Poc > curr.Poc) noBackward = false;
            srcList = noBackward ? targetList : (sh.CollocatedFromL0Flag ? 1 : 0);
        }

        HevcMv srcMv = srcList == 0 ? col.Mv0 : col.Mv1;
        int srcPoc = srcList == 0 ? col.Poc0 : col.Poc1;
        HevcFrameBuffer? targetRef = targetList == 0 ? curr.RefPicList0[targetRefIdx] : curr.RefPicList1[targetRefIdx];
        if (targetRef is null) return false;

        int td = colPic.Poc - srcPoc;
        int tb = curr.Poc - targetRef.Poc;
        if (td == 0 || td == tb)
            mvOut = srcMv;
        else
            mvOut = ScaleMv(srcMv, td, tb);
        return true;
    }

    private static HevcMv ScaleMv(HevcMv mv, int td, int tb)
    {
        td = Math.Clamp(td, -128, 127);
        tb = Math.Clamp(tb, -128, 127);
        if (td == 0) return mv;
        int tx = (16384 + (Math.Abs(td) >> 1)) / td;
        int distScale = Math.Clamp(((tb * tx) + 32) >> 6, -4096, 4095);
        int sx = Math.Clamp(((distScale * mv.X) + 127 + (distScale * mv.X < 0 ? 1 : 0)) >> 8, -32768, 32767);
        int sy = Math.Clamp(((distScale * mv.Y) + 127 + (distScale * mv.Y < 0 ? 1 : 0)) >> 8, -32768, 32767);
        return new HevcMv(sx, sy);
    }

    private static bool SameMotion(HevcMvField a, HevcMvField b) =>
        a.PredFlag == b.PredFlag &&
        ((a.PredFlag & 1) == 0 || (a.Mv0 == b.Mv0 && a.RefIdx0 == b.RefIdx0)) &&
        ((a.PredFlag & 2) == 0 || (a.Mv1 == b.Mv1 && a.RefIdx1 == b.RefIdx1));

    private static bool IsSecondPartWithSameRef(int partMode, int partIdx, int ax, int ay, int xCb, int yCb, int cbSize)
    {
        if (partIdx != 1) return false;
        return partMode switch
        {
            1 => ay >= yCb && ay < yCb + (cbSize >> 1),         // 2NxN: B1 inside part 0
            4 => ay >= yCb && ay < yCb + (cbSize >> 2),         // 2NxnU: B1 inside part 0 (top 1/4)
            5 => ay >= yCb && ay < yCb + ((cbSize * 3) >> 2),   // 2NxnD: B1 inside part 0 (top 3/4)
            2 => ax >= xCb && ax < xCb + (cbSize >> 1),         // Nx2N: A1 inside part 0
            6 => ax >= xCb && ax < xCb + (cbSize >> 2),         // nLx2N: A1 inside part 0 (left 1/4)
            7 => ax >= xCb && ax < xCb + ((cbSize * 3) >> 2),   // nRx2N: A1 inside part 0 (left 3/4)
            _ => false
        };
    }

    /// <summary>ITU-T H.265 §8.5.3.3 執行完整 PU 亮度／色度運動補償預測（含單／雙向加權平均）。</summary>
    public static void PredictPu(
        HevcFrameBuffer fb,
        HevcSliceHeader sh,
        int xPb,
        int yPb,
        int nPbW,
        int nPbH,
        HevcMvField mv)
    {
        bool useL0 = (mv.PredFlag & 1) != 0 && mv.RefIdx0 >= 0 && mv.RefIdx0 < fb.NumRefL0 && fb.RefPicList0[mv.RefIdx0] is not null;
        bool useL1 = (mv.PredFlag & 2) != 0 && mv.RefIdx1 >= 0 && mv.RefIdx1 < fb.NumRefL1 && fb.RefPicList1[mv.RefIdx1] is not null;
        if (!useL0 && !useL1) return;

        bool weighted = (sh.SliceType == HevcSliceType.P && fb.Sps.SpsId >= 0 && sh.HasExplicitWeights) ||
                        (sh.SliceType == HevcSliceType.B && sh.HasExplicitWeights);

        // Luma
        PredictComponent(fb, sh, 0, xPb, yPb, nPbW, nPbH, mv, useL0, useL1, weighted);

        // Chroma
        if (fb.ChromaArrayType != 0)
        {
            int cw = Math.Max(1, nPbW / fb.SubWidthC);
            int ch = Math.Max(1, nPbH / fb.SubHeightC);
            int cx = xPb / fb.SubWidthC;
            int cy = yPb / fb.SubHeightC;
            PredictComponent(fb, sh, 1, cx, cy, cw, ch, mv, useL0, useL1, weighted);
            PredictComponent(fb, sh, 2, cx, cy, cw, ch, mv, useL0, useL1, weighted);
        }
    }

    private static void PredictComponent(
        HevcFrameBuffer fb,
        HevcSliceHeader sh,
        int cIdx,
        int xPb,
        int yPb,
        int nPbW,
        int nPbH,
        HevcMvField mv,
        bool useL0,
        bool useL1,
        bool weighted)
    {
        int bd = fb.GetBitDepth(cIdx);
        int maxVal = (1 << bd) - 1;
        int shift1 = Math.Max(0, 14 - bd);
        int offset1 = shift1 > 0 ? (1 << (shift1 - 1)) : 0;
        int offset2 = 1 << Math.Max(0, 14 - bd);
        int shift2 = Math.Max(0, 15 - bd);

        int n = nPbW * nPbH;
        int[] pred0 = useL0 ? new int[n] : [];
        int[] pred1 = useL1 ? new int[n] : [];

        if (useL0)
        {
            HevcFrameBuffer ref0 = fb.RefPicList0[mv.RefIdx0]!;
            InterpolatePlane(ref0, cIdx, xPb, yPb, nPbW, nPbH, mv.Mv0, pred0);
        }
        if (useL1)
        {
            HevcFrameBuffer ref1 = fb.RefPicList1[mv.RefIdx1]!;
            InterpolatePlane(ref1, cIdx, xPb, yPb, nPbW, nPbH, mv.Mv1, pred1);
        }

        ushort[] dst = fb.GetPlane(cIdx);
        int dstW = fb.GetPlaneWidth(cIdx);
        int dstH = fb.GetPlaneHeight(cIdx);

        if (useL0 && !useL1)
        {
            if (weighted)
            {
                int log2Wd = cIdx == 0 ? sh.LumaLog2WeightDenom : sh.ChromaLog2WeightDenom;
                int w0 = cIdx == 0 ? sh.LumaWeight[0, mv.RefIdx0] : sh.ChromaWeight[0, mv.RefIdx0, cIdx - 1];
                int o0 = cIdx == 0 ? (sh.LumaOffset[0, mv.RefIdx0] << (bd - 8)) : sh.ChromaOffset[0, mv.RefIdx0, cIdx - 1];
                int shift = shift1 + log2Wd;
                int off = shift > 0 ? (1 << (shift - 1)) : 0;
                WriteUniWeighted(pred0, dst, dstW, dstH, xPb, yPb, nPbW, nPbH, w0, o0, shift, off, maxVal);
            }
            else
            {
                for (int y = 0; y < nPbH && yPb + y < dstH; y++)
                {
                    int rowDst = ((yPb + y) * dstW) + xPb;
                    int rowSrc = y * nPbW;
                    for (int x = 0; x < nPbW && xPb + x < dstW; x++)
                        dst[rowDst + x] = (ushort)Math.Clamp((pred0[rowSrc + x] + offset1) >> shift1, 0, maxVal);
                }
            }
        }
        else if (!useL0 && useL1)
        {
            if (weighted)
            {
                int log2Wd = cIdx == 0 ? sh.LumaLog2WeightDenom : sh.ChromaLog2WeightDenom;
                int w1 = cIdx == 0 ? sh.LumaWeight[1, mv.RefIdx1] : sh.ChromaWeight[1, mv.RefIdx1, cIdx - 1];
                int o1 = cIdx == 0 ? (sh.LumaOffset[1, mv.RefIdx1] << (bd - 8)) : sh.ChromaOffset[1, mv.RefIdx1, cIdx - 1];
                int shift = shift1 + log2Wd;
                int off = shift > 0 ? (1 << (shift - 1)) : 0;
                WriteUniWeighted(pred1, dst, dstW, dstH, xPb, yPb, nPbW, nPbH, w1, o1, shift, off, maxVal);
            }
            else
            {
                for (int y = 0; y < nPbH && yPb + y < dstH; y++)
                {
                    int rowDst = ((yPb + y) * dstW) + xPb;
                    int rowSrc = y * nPbW;
                    for (int x = 0; x < nPbW && xPb + x < dstW; x++)
                        dst[rowDst + x] = (ushort)Math.Clamp((pred1[rowSrc + x] + offset1) >> shift1, 0, maxVal);
                }
            }
        }
        else
        {
            if (weighted)
            {
                int log2Wd = cIdx == 0 ? sh.LumaLog2WeightDenom : sh.ChromaLog2WeightDenom;
                int w0 = cIdx == 0 ? sh.LumaWeight[0, mv.RefIdx0] : sh.ChromaWeight[0, mv.RefIdx0, cIdx - 1];
                int w1 = cIdx == 0 ? sh.LumaWeight[1, mv.RefIdx1] : sh.ChromaWeight[1, mv.RefIdx1, cIdx - 1];
                int o0 = cIdx == 0 ? (sh.LumaOffset[0, mv.RefIdx0] << (bd - 8)) : sh.ChromaOffset[0, mv.RefIdx0, cIdx - 1];
                int o1 = cIdx == 0 ? (sh.LumaOffset[1, mv.RefIdx1] << (bd - 8)) : sh.ChromaOffset[1, mv.RefIdx1, cIdx - 1];
                int shift = shift1 + log2Wd + 1;
                int off = (o0 + o1 + 1) << (log2Wd + shift1);
                for (int y = 0; y < nPbH && yPb + y < dstH; y++)
                {
                    int rowDst = ((yPb + y) * dstW) + xPb;
                    int rowSrc = y * nPbW;
                    for (int x = 0; x < nPbW && xPb + x < dstW; x++)
                    {
                        int v = ((pred0[rowSrc + x] * w0) + (pred1[rowSrc + x] * w1) + off) >> shift;
                        dst[rowDst + x] = (ushort)Math.Clamp(v, 0, maxVal);
                    }
                }
            }
            else
            {
                for (int y = 0; y < nPbH && yPb + y < dstH; y++)
                {
                    int rowDst = ((yPb + y) * dstW) + xPb;
                    int rowSrc = y * nPbW;
                    for (int x = 0; x < nPbW && xPb + x < dstW; x++)
                    {
                        int v = (pred0[rowSrc + x] + pred1[rowSrc + x] + offset2) >> shift2;
                        dst[rowDst + x] = (ushort)Math.Clamp(v, 0, maxVal);
                    }
                }
            }
        }

        static void WriteUniWeighted(
            int[] pred, ushort[] d, int dw, int dh, int x0, int y0, int pw, int ph,
            int w, int o, int shift, int off, int mVal)
        {
            for (int y = 0; y < ph && y0 + y < dh; y++)
            {
                int rd = ((y0 + y) * dw) + x0;
                int rs = y * pw;
                for (int x = 0; x < pw && x0 + x < dw; x++)
                    d[rd + x] = (ushort)Math.Clamp((((pred[rs + x] * w) + off) >> shift) + o, 0, mVal);
            }
        }
    }

    private static void InterpolatePlane(
        HevcFrameBuffer refPic, int cIdx, int xPb, int yPb, int nPbW, int nPbH, HevcMv mv, int[] out14)
    {
        ushort[] src = refPic.GetPlane(cIdx);
        int w = refPic.GetPlaneWidth(cIdx);
        int h = refPic.GetPlaneHeight(cIdx);
        int bd = refPic.GetBitDepth(cIdx);
        int shift0 = 14 - bd;

        if (cIdx == 0)
        {
            int intX = xPb + (mv.X >> 2);
            int intY = yPb + (mv.Y >> 2);
            int fracX = mv.X & 3;
            int fracY = mv.Y & 3;

            if (fracX == 0 && fracY == 0)
            {
                for (int y = 0; y < nPbH; y++)
                {
                    int sy = Math.Clamp(intY + y, 0, h - 1);
                    int rDst = y * nPbW;
                    int rSrc = sy * w;
                    for (int x = 0; x < nPbW; x++)
                        out14[rDst + x] = src[rSrc + Math.Clamp(intX + x, 0, w - 1)] << shift0;
                }
                return;
            }

            if (fracY == 0)
            {
                for (int y = 0; y < nPbH; y++)
                {
                    int sy = Math.Clamp(intY + y, 0, h - 1);
                    int rDst = y * nPbW;
                    int rSrc = sy * w;
                    for (int x = 0; x < nPbW; x++)
                    {
                        int sum = 0;
                        for (int k = 0; k < 8; k++)
                            sum += src[rSrc + Math.Clamp(intX + x + k - 3, 0, w - 1)] * LumaFilter[fracX, k];
                        out14[rDst + x] = sum >> (bd - 8);
                    }
                }
                return;
            }

            if (fracX == 0)
            {
                for (int y = 0; y < nPbH; y++)
                {
                    int rDst = y * nPbW;
                    for (int x = 0; x < nPbW; x++)
                    {
                        int sx = Math.Clamp(intX + x, 0, w - 1);
                        int sum = 0;
                        for (int k = 0; k < 8; k++)
                            sum += src[(Math.Clamp(intY + y + k - 3, 0, h - 1) * w) + sx] * LumaFilter[fracY, k];
                        out14[rDst + x] = sum >> (bd - 8);
                    }
                }
                return;
            }

            // 2D separable 8-tap luma filter
            int tmpH = nPbH + 7;
            int[] tmp = new int[nPbW * tmpH];
            for (int y = 0; y < tmpH; y++)
            {
                int sy = Math.Clamp(intY + y - 3, 0, h - 1);
                int rSrc = sy * w;
                int rTmp = y * nPbW;
                for (int x = 0; x < nPbW; x++)
                {
                    int sum = 0;
                    for (int k = 0; k < 8; k++)
                        sum += src[rSrc + Math.Clamp(intX + x + k - 3, 0, w - 1)] * LumaFilter[fracX, k];
                    tmp[rTmp + x] = sum >> (bd - 8);
                }
            }
            for (int y = 0; y < nPbH; y++)
            {
                int rDst = y * nPbW;
                for (int x = 0; x < nPbW; x++)
                {
                    int sum = 0;
                    for (int k = 0; k < 8; k++)
                        sum += tmp[((y + k) * nPbW) + x] * LumaFilter[fracY, k];
                    out14[rDst + x] = sum >> 6;
                }
            }
        }
        else
        {
            // Chroma: 1/8 pel (4:2:0) or adjusted for 4:2:2 / 4:4:4
            int shiftMvX = refPic.SubWidthC == 2 ? 3 : 2;
            int shiftMvY = refPic.SubHeightC == 2 ? 3 : 2;
            int maskX = (1 << shiftMvX) - 1;
            int maskY = (1 << shiftMvY) - 1;
            int mulX = refPic.SubWidthC == 2 ? 1 : 2;
            int mulY = refPic.SubHeightC == 2 ? 1 : 2;

            int intX = xPb + (mv.X >> shiftMvX);
            int intY = yPb + (mv.Y >> shiftMvY);
            int fracX = (mv.X & maskX) * mulX;
            int fracY = (mv.Y & maskY) * mulY;

            if (fracX == 0 && fracY == 0)
            {
                for (int y = 0; y < nPbH; y++)
                {
                    int sy = Math.Clamp(intY + y, 0, h - 1);
                    int rDst = y * nPbW;
                    int rSrc = sy * w;
                    for (int x = 0; x < nPbW; x++)
                        out14[rDst + x] = src[rSrc + Math.Clamp(intX + x, 0, w - 1)] << shift0;
                }
                return;
            }

            if (fracY == 0)
            {
                for (int y = 0; y < nPbH; y++)
                {
                    int sy = Math.Clamp(intY + y, 0, h - 1);
                    int rDst = y * nPbW;
                    int rSrc = sy * w;
                    for (int x = 0; x < nPbW; x++)
                    {
                        int sum = 0;
                        for (int k = 0; k < 4; k++)
                            sum += src[rSrc + Math.Clamp(intX + x + k - 1, 0, w - 1)] * ChromaFilter[fracX, k];
                        out14[rDst + x] = sum >> (bd - 8);
                    }
                }
                return;
            }

            if (fracX == 0)
            {
                for (int y = 0; y < nPbH; y++)
                {
                    int rDst = y * nPbW;
                    for (int x = 0; x < nPbW; x++)
                    {
                        int sx = Math.Clamp(intX + x, 0, w - 1);
                        int sum = 0;
                        for (int k = 0; k < 4; k++)
                            sum += src[(Math.Clamp(intY + y + k - 1, 0, h - 1) * w) + sx] * ChromaFilter[fracY, k];
                        out14[rDst + x] = sum >> (bd - 8);
                    }
                }
                return;
            }

            int tmpH = nPbH + 3;
            int[] tmp = new int[nPbW * tmpH];
            for (int y = 0; y < tmpH; y++)
            {
                int sy = Math.Clamp(intY + y - 1, 0, h - 1);
                int rSrc = sy * w;
                int rTmp = y * nPbW;
                for (int x = 0; x < nPbW; x++)
                {
                    int sum = 0;
                    for (int k = 0; k < 4; k++)
                        sum += src[rSrc + Math.Clamp(intX + x + k - 1, 0, w - 1)] * ChromaFilter[fracX, k];
                    tmp[rTmp + x] = sum >> (bd - 8);
                }
            }
            for (int y = 0; y < nPbH; y++)
            {
                int rDst = y * nPbW;
                for (int x = 0; x < nPbW; x++)
                {
                    int sum = 0;
                    for (int k = 0; k < 4; k++)
                        sum += tmp[((y + k) * nPbW) + x] * ChromaFilter[fracY, k];
                    out14[rDst + x] = sum >> 6;
                }
            }
        }
    }
}

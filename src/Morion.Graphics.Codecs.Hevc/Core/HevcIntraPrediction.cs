namespace Morion.Graphics.Codecs.Hevc.Core;

/// <summary>
/// ITU-T H.265 §8.4.4.2 完整 35 模式 Intra 幀內預測（4×4 至 32×32，8/10/12-bit）：
/// 涵蓋參考樣本可用性檢查、§8.4.4.2.2 替代填充、§8.4.4.2.3 3-tap 與強平滑濾波（32×32）、
/// Planar（mode 0）、DC 與邊界濾波（mode 1）、Angular 2..34（1/32 像素精度、invAngle 反向投影與邊界濾波）。
/// </summary>
internal static partial class HevcIntraPrediction
{
    // Table 8-4: intraPredAngle for modes 2..34
    private static readonly int[] IntraPredAngle =
    [
        32, 26, 21, 17, 13, 9, 5, 2, 0, -2, -5, -9, -13, -17, -21, -26, -32,
        -26, -21, -17, -13, -9, -5, -2, 0, 2, 5, 9, 13, 17, 21, 26, 32
    ];

    // Table 8-5: invAngle for modes 11..25 (negative intraPredAngle)
    private static readonly int[] InvAngle =
    [
        -4096, -1638, -910, -630, -482, -390, -315, -256,
        -315, -390, -482, -630, -910, -1638, -4096
    ];

    // Table 8-3: intraHorVerDistThres for log2(nTbS) = 2(4), 3(8), 4(16), 5(32)
    private static readonly int[] IntraHorVerDistThres = [0, 0, 10, 7, 1, 0];

    public static void Predict(
        HevcFrameBuffer fb,
        HevcPps pps,
        int cIdx,
        int x0,
        int y0,
        int nTbS,
        int mode,
        ushort[] dst,
        int dstStride)
    {
        ushort[] plane = fb.GetPlane(cIdx);
        int picW = fb.GetPlaneWidth(cIdx);
        int picH = fb.GetPlaneHeight(cIdx);
        int bd = fb.GetBitDepth(cIdx);
        int maxVal = (1 << bd) - 1;
        int defVal = 1 << (bd - 1);
        int subW = cIdx == 0 ? 1 : fb.SubWidthC;
        int subH = cIdx == 0 ? 1 : fb.SubHeightC;
        int nRef = (nTbS * 2) + 1;

        Span<int> pTop = stackalloc int[nRef];
        Span<int> pLeft = stackalloc int[nRef];
        Span<bool> availTop = stackalloc bool[nRef];
        Span<bool> availLeft = stackalloc bool[nRef];

        BuildReferenceSamples(
            fb, pps, plane, picW, picH, x0, y0, nTbS, subW, subH, defVal,
            pTop, pLeft, availTop, availLeft);

        // §8.4.4.2.3 Reference sample filtering
        bool disableFilter = fb.Sps.IntraSmoothingDisabled && (cIdx == 0 || fb.ChromaArrayType == 3);
        int log2S = System.Numerics.BitOperations.TrailingZeroCount((uint)nTbS);
        if (mode != 1 && nTbS != 4 && !disableFilter)
        {
            if (cIdx == 0 || fb.ChromaArrayType == 3)
            {
                int minDistVerHor = Math.Min(Math.Abs(mode - 26), Math.Abs(mode - 10));
                int thres = (log2S >= 2 && log2S <= 5) ? IntraHorVerDistThres[log2S] : 0;
                if (minDistVerHor > thres)
                    ApplyReferenceFilter(pTop, pLeft, nTbS, bd, fb.Sps.StrongIntraSmoothingEnabled && cIdx == 0);
            }
            else if (fb.ChromaArrayType == 3)
            {
                int minDistVerHor = Math.Min(Math.Abs(mode - 26), Math.Abs(mode - 10));
                int thres = (log2S >= 2 && log2S <= 5) ? IntraHorVerDistThres[log2S] : 0;
                if (minDistVerHor > thres)
                    ApplyReferenceFilter(pTop, pLeft, nTbS, bd, false);
            }
        }

        if (mode == 0)
            PredictPlanarSimd(pTop, pLeft, nTbS, log2S, dst, dstStride);
        else if (mode == 1)
            PredictDc(pTop, pLeft, nTbS, log2S, cIdx == 0, maxVal, dst, dstStride);
        else
            PredictAngularSimd(pTop, pLeft, nTbS, mode, cIdx == 0, disableFilter, maxVal, dst, dstStride);
    }

    /// <summary>從預先建構之參考樣本執行指定模式預測（供編碼器 RDO 重用參考樣本）。</summary>
    internal static void BuildRefSamplesForIntra(
        HevcFrameBuffer fb, HevcPps pps, int cIdx, int x0, int y0, int nTbS,
        Span<int> pTop, Span<int> pLeft)
    {
        int nRef = (nTbS * 2) + 1;
        Span<bool> availTop = stackalloc bool[nRef];
        Span<bool> availLeft = stackalloc bool[nRef];
        int subW = cIdx == 0 ? 1 : fb.SubWidthC;
        int subH = cIdx == 0 ? 1 : fb.SubHeightC;
        int defVal = 1 << (fb.GetBitDepth(cIdx) - 1);
        BuildReferenceSamples(
            fb, pps, fb.GetPlane(cIdx), fb.GetPlaneWidth(cIdx), fb.GetPlaneHeight(cIdx),
            x0, y0, nTbS, subW, subH, defVal, pTop, pLeft, availTop, availLeft);
    }

    /// <summary>對預先建構之參考樣本套用 §8.4.4.2.3 平滑濾波。</summary>
    internal static void ApplyRefFilterForIntra(HevcFrameBuffer fb, int cIdx, int nTbS, Span<int> pTop, Span<int> pLeft) =>
        ApplyReferenceFilter(pTop, pLeft, nTbS, fb.GetBitDepth(cIdx), fb.Sps.StrongIntraSmoothingEnabled && cIdx == 0);

    /// <summary>直接由參考樣本陣列產生預測區塊（不重抓鄰居參考像素）。</summary>
    internal static void PredictFromRefSamples(
        HevcFrameBuffer fb, int cIdx, int nTbS, int mode,
        ReadOnlySpan<int> pTop, ReadOnlySpan<int> pLeft, ushort[] dst, int dstStride)
    {
        int bd = fb.GetBitDepth(cIdx);
        int maxVal = (1 << bd) - 1;
        int log2S = System.Numerics.BitOperations.TrailingZeroCount((uint)nTbS);
        bool disableFilter = fb.Sps.IntraSmoothingDisabled && (cIdx == 0 || fb.ChromaArrayType == 3);
        if (mode == 0)
            PredictPlanarSimd(pTop, pLeft, nTbS, log2S, dst, dstStride);
        else if (mode == 1)
            PredictDc(pTop, pLeft, nTbS, log2S, cIdx == 0, maxVal, dst, dstStride);
        else
            PredictAngularSimd(pTop, pLeft, nTbS, mode, cIdx == 0, disableFilter, maxVal, dst, dstStride);
    }

    private static void BuildReferenceSamples(
        HevcFrameBuffer fb,
        HevcPps pps,
        ushort[] plane,
        int picW,
        int picH,
        int x0,
        int y0,
        int nTbS,
        int subW,
        int subH,
        int defVal,
        Span<int> pTop,
        Span<int> pLeft,
        Span<bool> availTop,
        Span<bool> availLeft)
    {
        int xL = x0 * subW;
        int yL = y0 * subH;
        int cur4X = xL >> 2;
        int cur4Y = yL >> 2;
        int curIdx4 = (cur4Y * fb.GridW4) + cur4X;
        ushort curSlice = fb.SliceAddrRs[curIdx4];
        int ctbX = xL >> fb.Sps.Log2CtbSize;
        int ctbY = yL >> fb.Sps.Log2CtbSize;
        int curTile = fb.CtbTileId[(ctbY * fb.CtbsW) + ctbX];
        bool cip = pps.ConstrainedIntraPred;

        bool anyAvail = false;

        // Top-left corner: index 0 of both pTop and pLeft
        bool tlOk = x0 > 0 && y0 > 0 && IsRefAvailable(fb, pps, xL - subW, yL - subH, curSlice, curTile, cip, false, cur4X, cur4Y);
        if (tlOk)
        {
            int v = plane[((y0 - 1) * picW) + (x0 - 1)];
            pTop[0] = v;
            pLeft[0] = v;
            availTop[0] = true;
            availLeft[0] = true;
            anyAvail = true;
        }
        else
        {
            availTop[0] = false;
            availLeft[0] = false;
        }

        bool fastSingleRegion = !cip && !pps.TilesEnabled && cur4Y > 0 && cur4X > 0;
        // Top & Top-Right: pTop[1..2*nTbS] -> (x0 + i, y0 - 1), checked per 4x4 block when aligned.
        int n2 = nTbS * 2;
        for (int i = 0; i < n2; )
        {
            int sx = x0 + i;
            int sy = y0 - 1;
            int step = Math.Min(n2 - i, Math.Max(1, (4 / subW) - (sx % Math.Max(1, 4 / subW))));
            if (sy < 0 || sx >= picW)
            {
                availTop.Slice(i + 1, step).Clear();
                i += step;
                continue;
            }
            int sL_x = sx * subW;
            int sL_y = sy * subH;
            bool ok = (fastSingleRegion && i < nTbS && fb.SliceAddrRs[((sL_y >> 2) * fb.GridW4) + (sL_x >> 2)] == curSlice) ||
                      IsRefAvailable(fb, pps, sL_x, sL_y, curSlice, curTile, cip, true, cur4X, cur4Y);
            if (ok)
            {
                int rowOff = (sy * picW) + sx;
                int lim = Math.Min(step, picW - sx);
                for (int k = 0; k < lim; k++)
                {
                    pTop[i + 1 + k] = plane[rowOff + k];
                    availTop[i + 1 + k] = true;
                }
                if (lim < step) availTop.Slice(i + 1 + lim, step - lim).Clear();
                anyAvail = true;
            }
            else
            {
                availTop.Slice(i + 1, step).Clear();
            }
            i += step;
        }

        // Left & Bottom-Left: pLeft[1..2*nTbS] -> (x0 - 1, y0 + i), checked per 4x4 block.
        for (int i = 0; i < n2; )
        {
            int sx = x0 - 1;
            int sy = y0 + i;
            int step = Math.Min(n2 - i, Math.Max(1, (4 / subH) - (sy % Math.Max(1, 4 / subH))));
            if (sx < 0 || sy >= picH)
            {
                availLeft.Slice(i + 1, step).Clear();
                i += step;
                continue;
            }
            int sL_x = sx * subW;
            int sL_y = sy * subH;
            bool ok = (fastSingleRegion && i < nTbS && fb.SliceAddrRs[((sL_y >> 2) * fb.GridW4) + (sL_x >> 2)] == curSlice) ||
                      IsRefAvailable(fb, pps, sL_x, sL_y, curSlice, curTile, cip, true, cur4X, cur4Y);
            if (ok)
            {
                int lim = Math.Min(step, picH - sy);
                for (int k = 0; k < lim; k++)
                {
                    pLeft[i + 1 + k] = plane[((sy + k) * picW) + sx];
                    availLeft[i + 1 + k] = true;
                }
                if (lim < step) availLeft.Slice(i + 1 + lim, step - lim).Clear();
                anyAvail = true;
            }
            else
            {
                availLeft.Slice(i + 1, step).Clear();
            }
            i += step;
        }

        // §8.4.4.2.2 Reference sample substitution
        if (!anyAvail)
        {
            pTop.Fill(defVal);
            pLeft.Fill(defVal);
            return;
        }

        // Find first available sample walking from bottom-left (pLeft[2*nTbS]) -> TL (0) -> top-right (pTop[2*nTbS])
        int firstAvailVal = defVal;
        bool found = false;
        for (int i = nTbS * 2; i >= 1; i--)
        {
            if (availLeft[i]) { firstAvailVal = pLeft[i]; found = true; break; }
        }
        if (!found && availTop[0])
        {
            firstAvailVal = pTop[0];
            found = true;
        }
        if (!found)
        {
            for (int i = 1; i <= nTbS * 2; i++)
            {
                if (availTop[i]) { firstAvailVal = pTop[i]; break; }
            }
        }

        if (!availLeft[nTbS * 2])
        {
            pLeft[nTbS * 2] = firstAvailVal;
            availLeft[nTbS * 2] = true;
        }
        for (int i = (nTbS * 2) - 1; i >= 1; i--)
        {
            if (!availLeft[i]) pLeft[i] = pLeft[i + 1];
        }
        if (!availTop[0])
        {
            pTop[0] = pLeft[1];
            pLeft[0] = pLeft[1];
        }
        else
        {
            pLeft[0] = pTop[0];
        }
        for (int i = 1; i <= nTbS * 2; i++)
        {
            if (!availTop[i]) pTop[i] = pTop[i - 1];
        }
    }

    private static bool IsRefAvailable(
        HevcFrameBuffer fb,
        HevcPps pps,
        int refLx,
        int refLy,
        ushort curSlice,
        int curTile,
        bool constrainedIntraPred,
        bool checkZScan,
        int cur4X,
        int cur4Y)
    {
        if (refLx < 0 || refLy < 0 || refLx >= fb.Width || refLy >= fb.Height)
            return false;

        int r4X = refLx >> 2;
        int r4Y = refLy >> 2;
        int rIdx4 = (r4Y * fb.GridW4) + r4X;

        if (checkZScan && !IsBeforeInZScan(r4X, r4Y, cur4X, cur4Y, fb.Sps.Log2CtbSize - 2))
            return false;

        if (fb.SliceAddrRs[rIdx4] != curSlice)
            return false;

        if (pps.TilesEnabled)
        {
            int rCtbX = refLx >> fb.Sps.Log2CtbSize;
            int rCtbY = refLy >> fb.Sps.Log2CtbSize;
            if (fb.CtbTileId[(rCtbY * fb.CtbsW) + rCtbX] != curTile)
                return false;
        }

        if (constrainedIntraPred && fb.PredMode[rIdx4] != (byte)HevcPredMode.Intra)
            return false;

        return true;
    }

    /// <summary>判斷兩個 4×4 區塊在 CTB 與 Z-scan 順序下是否為已解碼（ref 在 cur 之前）。</summary>
    public static bool IsBeforeInZScan(int ref4X, int ref4Y, int cur4X, int cur4Y, int log2CtbIn4)
    {
        int rCtbY = ref4Y >> log2CtbIn4;
        int cCtbY = cur4Y >> log2CtbIn4;
        if (rCtbY != cCtbY) return rCtbY < cCtbY;
        int rCtbX = ref4X >> log2CtbIn4;
        int cCtbX = cur4X >> log2CtbIn4;
        if (rCtbX != cCtbX) return rCtbX < cCtbX;

        int mask = (1 << log2CtbIn4) - 1;
        int rx = ref4X & mask;
        int ry = ref4Y & mask;
        int cx = cur4X & mask;
        int cy = cur4Y & mask;
        for (int b = log2CtbIn4 - 1; b >= 0; b--)
        {
            int rBitY = (ry >> b) & 1;
            int cBitY = (cy >> b) & 1;
            if (rBitY != cBitY) return rBitY < cBitY;
            int rBitX = (rx >> b) & 1;
            int cBitX = (cx >> b) & 1;
            if (rBitX != cBitX) return rBitX < cBitX;
        }
        return false;
    }

    private static void ApplyReferenceFilter(Span<int> pTop, Span<int> pLeft, int nTbS, int bd, bool allowStrong)
    {
        int n2 = nTbS * 2;
        bool biIntFlag = allowStrong && nTbS == 32 &&
                         Math.Abs(pLeft[0] + pTop[64] - (2 * pTop[32])) < (1 << (bd - 5)) &&
                         Math.Abs(pLeft[0] + pLeft[64] - (2 * pLeft[32])) < (1 << (bd - 5));

        if (biIntFlag)
        {
            int p0 = pTop[0];
            int pTopEnd = pTop[64];
            int pLeftEnd = pLeft[64];
            for (int i = 1; i < 64; i++)
            {
                pTop[i] = (((64 - i) * p0) + (i * pTopEnd) + 32) >> 6;
                pLeft[i] = (((64 - i) * p0) + (i * pLeftEnd) + 32) >> 6;
            }
            return;
        }

        Span<int> fTop = stackalloc int[n2 + 1];
        Span<int> fLeft = stackalloc int[n2 + 1];

        fTop[0] = (pLeft[1] + (2 * pTop[0]) + pTop[1] + 2) >> 2;
        fLeft[0] = fTop[0];

        fTop[n2] = pTop[n2];
        fLeft[n2] = pLeft[n2];
        for (int i = 1; i < n2; i++)
        {
            fTop[i] = (pTop[i - 1] + (2 * pTop[i]) + pTop[i + 1] + 2) >> 2;
            fLeft[i] = (pLeft[i - 1] + (2 * pLeft[i]) + pLeft[i + 1] + 2) >> 2;
        }
        fTop.CopyTo(pTop);
        fLeft.CopyTo(pLeft);
    }

    internal static void PredictPlanarScalar(
        ReadOnlySpan<int> pTop, ReadOnlySpan<int> pLeft, int nTbS, int log2S, ushort[] dst, int dstStride)
    {
        int topRight = pTop[nTbS + 1];
        int botLeft = pLeft[nTbS + 1];
        int shift = log2S + 1;
        for (int y = 0; y < nTbS; y++)
        {
            int rowOff = y * dstStride;
            int left = pLeft[y + 1];
            int y1 = y + 1;
            int yInv = nTbS - 1 - y;
            for (int x = 0; x < nTbS; x++)
            {
                int val = (((nTbS - 1 - x) * left) + ((x + 1) * topRight) +
                           (yInv * pTop[x + 1]) + (y1 * botLeft) + nTbS) >> shift;
                dst[rowOff + x] = (ushort)val;
            }
        }
    }

    private static void PredictDc(
        ReadOnlySpan<int> pTop, ReadOnlySpan<int> pLeft, int nTbS, int log2S, bool isLuma, int maxVal, ushort[] dst, int dstStride)
    {
        int sum = 0;
        for (int i = 1; i <= nTbS; i++)
            sum += pTop[i] + pLeft[i];
        int dc = (sum + nTbS) >> (log2S + 1);

        if (isLuma && nTbS < 32)
        {
            dst[0] = (ushort)Math.Clamp((pLeft[1] + (2 * dc) + pTop[1] + 2) >> 2, 0, maxVal);
            for (int x = 1; x < nTbS; x++)
                dst[x] = (ushort)Math.Clamp((pTop[x + 1] + (3 * dc) + 2) >> 2, 0, maxVal);
            for (int y = 1; y < nTbS; y++)
            {
                int rowOff = y * dstStride;
                dst[rowOff] = (ushort)Math.Clamp((pLeft[y + 1] + (3 * dc) + 2) >> 2, 0, maxVal);
                for (int x = 1; x < nTbS; x++)
                    dst[rowOff + x] = (ushort)dc;
            }
        }
        else
        {
            ushort dcU = (ushort)dc;
            for (int y = 0; y < nTbS; y++)
                dst.AsSpan(y * dstStride, nTbS).Fill(dcU);
        }
    }

    internal static void PredictAngularScalar(
        ReadOnlySpan<int> pTop,
        ReadOnlySpan<int> pLeft,
        int nTbS,
        int mode,
        bool isLuma,
        bool disableFilter,
        int maxVal,
        ushort[] dst,
        int dstStride)
    {
        int angle = IntraPredAngle[mode - 2];
        bool isVertical = mode >= 18;
        int refLen = (nTbS * 2) + 1;
        Span<int> refMain = stackalloc int[refLen + nTbS + 2];
        int mainBase = nTbS + 1; // index 0 of ref[x] is at mainBase

        if (isVertical)
        {
            for (int x = 0; x <= nTbS * 2; x++)
                refMain[mainBase + x] = pTop[x];
            if (angle < 0)
            {
                int inv = InvAngle[mode - 11];
                int minIdx = (nTbS * angle) >> 5;
                if (minIdx <= -1)
                {
                    for (int x = minIdx; x <= -1; x++)
                    {
                        int srcIdx = ((x * inv) + 128) >> 8;
                        refMain[mainBase + x] = pLeft[Math.Clamp(srcIdx, 0, nTbS * 2)];
                    }
                }
            }

            for (int y = 0; y < nTbS; y++)
            {
                int iIdx = ((y + 1) * angle) >> 5;
                int iFact = ((y + 1) * angle) & 31;
                int rowOff = y * dstStride;
                if (iFact != 0)
                {
                    for (int x = 0; x < nTbS; x++)
                    {
                        int r = mainBase + x + iIdx + 1;
                        int val = (((32 - iFact) * refMain[r]) + (iFact * refMain[r + 1]) + 16) >> 5;
                        dst[rowOff + x] = (ushort)val;
                    }
                }
                else
                {
                    for (int x = 0; x < nTbS; x++)
                        dst[rowOff + x] = (ushort)refMain[mainBase + x + iIdx + 1];
                }
            }

            // §8.4.4.2.6 boundary filtering for pure vertical mode 26
            if (mode == 26 && isLuma && nTbS < 32 && !disableFilter)
            {
                for (int y = 0; y < nTbS; y++)
                    dst[y * dstStride] = (ushort)Math.Clamp(pTop[1] + ((pLeft[y + 1] - pLeft[0]) >> 1), 0, maxVal);
            }
        }
        else
        {
            for (int y = 0; y <= nTbS * 2; y++)
                refMain[mainBase + y] = pLeft[y];
            if (angle < 0)
            {
                int inv = InvAngle[mode - 11];
                int minIdx = (nTbS * angle) >> 5;
                if (minIdx <= -1)
                {
                    for (int x = minIdx; x <= -1; x++)
                    {
                        int srcIdx = ((x * inv) + 128) >> 8;
                        refMain[mainBase + x] = pTop[Math.Clamp(srcIdx, 0, nTbS * 2)];
                    }
                }
            }

            for (int y = 0; y < nTbS; y++)
            {
                int rowOff = y * dstStride;
                for (int x = 0; x < nTbS; x++)
                {
                    int iIdx = ((x + 1) * angle) >> 5;
                    int iFact = ((x + 1) * angle) & 31;
                    int r = mainBase + y + iIdx + 1;
                    int val = iFact != 0
                        ? ((((32 - iFact) * refMain[r]) + (iFact * refMain[r + 1]) + 16) >> 5)
                        : refMain[r];
                    dst[rowOff + x] = (ushort)val;
                }
            }

            // §8.4.4.2.6 boundary filtering for pure horizontal mode 10
            if (mode == 10 && isLuma && nTbS < 32 && !disableFilter)
            {
                for (int x = 0; x < nTbS; x++)
                    dst[x] = (ushort)Math.Clamp(pLeft[1] + ((pTop[x + 1] - pTop[0]) >> 1), 0, maxVal);
            }
        }
    }
}

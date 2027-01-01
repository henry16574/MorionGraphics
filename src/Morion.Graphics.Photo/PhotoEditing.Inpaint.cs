using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Photo;

/// <summary>純託管零配置計算攝影學編輯算子：影像修復與泊松無縫融合。</summary>
public static partial class PhotoEditing
{
    private const byte FmmKnown = 0;
    private const byte FmmBand = 1;
    private const byte FmmInside = 2;
    private const float FmmInf = 1e6f;

    /// <summary>
    /// 依據遮罩修復影像受損區域（支援 1 / 3 / 4 通道 <see cref="byte"/> 影像，4 通道保留 Alpha，穩態 0 B 配置）。
    /// </summary>
    public static void InpaintInto(
        ReadOnlySpan<byte> src,
        int srcStride,
        ReadOnlySpan<byte> inpaintMask,
        int maskStride,
        Span<byte> dst,
        int dstStride,
        int width,
        int height,
        int channels,
        double inpaintRadius = 3.0,
        PhotoInpaintMethod method = PhotoInpaintMethod.Telea)
    {
        if (channels is not (1 or 3 or 4))
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Inpaint requires 1, 3, or 4 channels.");
        PhotoBorder.ValidateImageBuffer(src, width, height, channels, srcStride, nameof(src));
        PhotoBorder.ValidateImageBuffer(inpaintMask, width, height, 1, maskStride, nameof(inpaintMask));
        PhotoBorder.ValidateImageBuffer(dst, width, height, channels, dstStride, nameof(dst));
        if (src.Overlaps(dst))
            throw new InvalidOperationException("Source and destination buffers must not overlap.");
        if (!double.IsFinite(inpaintRadius) || inpaintRadius <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(inpaintRadius), inpaintRadius, "Inpaint radius must be a positive finite number.");
        if (method is not (PhotoInpaintMethod.Telea or PhotoInpaintMethod.NavierStokes))
            throw new ArgumentOutOfRangeException(nameof(method), method, "Unsupported inpaint method.");

        int colorCh = Math.Min(channels, 3);
        int pw = width + 2;
        int ph = height + 2;
        int totalPadded = checked(pw * ph);
        int range = (int)Math.Clamp(Math.Round(inpaintRadius), 1.0, 256.0);

        byte[] flagArr = ArrayPool<byte>.Shared.Rent(totalPadded);
        byte[] origMaskArr = ArrayPool<byte>.Shared.Rent(totalPadded);
        float[] distArr = ArrayPool<float>.Shared.Rent(totalPadded);
        byte[] outFlagArr = ArrayPool<byte>.Shared.Rent(totalPadded);
        float[] outDistArr = ArrayPool<float>.Shared.Rent(totalPadded);
        int[] heapArr = ArrayPool<int>.Shared.Rent(totalPadded);
        int[] heapPosArr = ArrayPool<int>.Shared.Rent(totalPadded);
        float[] imgArr = ArrayPool<float>.Shared.Rent(checked(totalPadded * colorCh));
        try
        {
            Span<byte> flag = flagArr.AsSpan(0, totalPadded);
            Span<byte> origMask = origMaskArr.AsSpan(0, totalPadded);
            Span<float> dist = distArr.AsSpan(0, totalPadded);
            Span<byte> outFlag = outFlagArr.AsSpan(0, totalPadded);
            Span<float> outDist = outDistArr.AsSpan(0, totalPadded);
            Span<int> heap = heapArr.AsSpan(0, totalPadded);
            Span<int> heapPos = heapPosArr.AsSpan(0, totalPadded);
            Span<float> img = imgArr.AsSpan(0, checked(totalPadded * colorCh));

            origMask.Clear();
            flag.Fill(FmmInside);
            dist.Fill(FmmInf);
            outFlag.Fill(FmmInside);
            outDist.Fill(FmmInf);

            int unknownCount = 0;
            for (int y = 0; y < height; y++)
            {
                int sOff = y * srcStride;
                int mOff = y * maskStride;
                int rowBase = (y + 1) * pw;
                for (int x = 0; x < width; x++)
                {
                    int idx = rowBase + x + 1;
                    int pi = idx * colorCh;
                    int si = sOff + (x * channels);
                    for (int c = 0; c < colorCh; c++) img[pi + c] = src[si + c];

                    if (inpaintMask[mOff + x] != 0)
                    {
                        origMask[idx] = 1;
                        outFlag[idx] = FmmKnown;
                        outDist[idx] = 0f;
                        unknownCount++;
                    }
                    else
                    {
                        flag[idx] = FmmKnown;
                        dist[idx] = 0f;
                    }
                }
            }

            if (unknownCount == 0)
            {
                PhotoBorder.CopyImage(src, srcStride, dst, dstStride, width, height, channels);
                return;
            }

            if (unknownCount == width * height)
            {
                int rowBytes = width * channels;
                for (int y = 0; y < height; y++)
                {
                    Span<byte> dr = dst.Slice(y * dstStride, rowBytes);
                    dr.Clear();
                    if (channels == 4)
                    {
                        int sOff = y * srcStride;
                        for (int x = 0; x < width; x++) dr[(x * 4) + 3] = src[sOff + (x * 4) + 3];
                    }
                }
                return;
            }

            ReplicatePaddedBorder(img, width, height, pw, colorCh);

            heapPos.Fill(-1);
            int heapCount = 0;
            for (int y = 1; y <= height; y++)
            {
                int rowBase = y * pw;
                for (int x = 1; x <= width; x++)
                {
                    int idx = rowBase + x;
                    if (outFlag[idx] != FmmInside) continue;
                    if (outFlag[idx - 1] == FmmKnown || outFlag[idx + 1] == FmmKnown ||
                        outFlag[idx - pw] == FmmKnown || outFlag[idx + pw] == FmmKnown)
                    {
                        outFlag[idx] = FmmBand;
                        outDist[idx] = 1f;
                        HeapPushOrDecrease(heap, heapPos, outDist, ref heapCount, idx);
                    }
                }
            }

            float maxOutDist = range + 2f;
            while (heapCount > 0)
            {
                int cur = HeapPop(heap, heapPos, outDist, ref heapCount);
                float curD = outDist[cur];
                outFlag[cur] = FmmKnown;
                dist[cur] = -curD;
                if (curD >= maxOutDist) continue;

                int cy = cur / pw;
                int cx = cur - (cy * pw);
                RelaxNeighbor(cx - 1, cy, width, height, pw, outFlag, outDist, heap, heapPos, ref heapCount);
                RelaxNeighbor(cx + 1, cy, width, height, pw, outFlag, outDist, heap, heapPos, ref heapCount);
                RelaxNeighbor(cx, cy - 1, width, height, pw, outFlag, outDist, heap, heapPos, ref heapCount);
                RelaxNeighbor(cx, cy + 1, width, height, pw, outFlag, outDist, heap, heapPos, ref heapCount);
            }

            heapPos.Fill(-1);
            heapCount = 0;
            for (int y = 1; y <= height; y++)
            {
                int rowBase = y * pw;
                for (int x = 1; x <= width; x++)
                {
                    int idx = rowBase + x;
                    if (flag[idx] != FmmInside) continue;
                    if (flag[idx - 1] == FmmKnown || flag[idx + 1] == FmmKnown ||
                        flag[idx - pw] == FmmKnown || flag[idx + pw] == FmmKnown)
                    {
                        flag[idx] = FmmBand;
                        dist[idx] = 0f;
                        HeapPushOrDecrease(heap, heapPos, dist, ref heapCount, idx);
                    }
                }
            }

            bool isTelea = method == PhotoInpaintMethod.Telea;
            while (heapCount > 0)
            {
                int cur = HeapPop(heap, heapPos, dist, ref heapCount);
                int cy = cur / pw;
                int cx = cur - (cy * pw);

                if (isTelea)
                    ReconstructTeleaPixel(cx, cy, width, height, pw, colorCh, range, flag, dist, img);
                else
                    ReconstructNsPixel(cx, cy, width, height, pw, colorCh, range, flag, dist, img);

                flag[cur] = FmmKnown;

                RelaxNeighbor(cx - 1, cy, width, height, pw, flag, dist, heap, heapPos, ref heapCount);
                RelaxNeighbor(cx + 1, cy, width, height, pw, flag, dist, heap, heapPos, ref heapCount);
                RelaxNeighbor(cx, cy - 1, width, height, pw, flag, dist, heap, heapPos, ref heapCount);
                RelaxNeighbor(cx, cy + 1, width, height, pw, flag, dist, heap, heapPos, ref heapCount);
            }

            if (!isTelea)
            {
                int pdeLen = checked(totalPadded * colorCh);
                float[] lapArr = ArrayPool<float>.Shared.Rent(pdeLen);
                float[] tmpArr = ArrayPool<float>.Shared.Rent(pdeLen);
                try
                {
                    Span<float> lap = lapArr.AsSpan(0, pdeLen);
                    lap.Clear();
                    RunNavierStokesPdeRefinement(width, height, pw, colorCh, range, origMask, img, lap, tmpArr.AsSpan(0, pdeLen));
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(tmpArr);
                    ArrayPool<float>.Shared.Return(lapArr);
                }
            }

            for (int y = 0; y < height; y++)
            {
                int sOff = y * srcStride;
                int dOff = y * dstStride;
                int rowBase = (y + 1) * pw;
                for (int x = 0; x < width; x++)
                {
                    int pi = (rowBase + x + 1) * colorCh;
                    int di = dOff + (x * channels);
                    for (int c = 0; c < colorCh; c++)
                    {
                        dst[di + c] = (byte)Math.Clamp((int)MathF.Round(img[pi + c]), 0, 255);
                    }
                    if (channels == 4) dst[di + 3] = src[sOff + (x * 4) + 3];
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(imgArr);
            ArrayPool<int>.Shared.Return(heapPosArr);
            ArrayPool<int>.Shared.Return(heapArr);
            ArrayPool<float>.Shared.Return(outDistArr);
            ArrayPool<byte>.Shared.Return(outFlagArr);
            ArrayPool<float>.Shared.Return(distArr);
            ArrayPool<byte>.Shared.Return(origMaskArr);
            ArrayPool<byte>.Shared.Return(flagArr);
        }
    }

    private static void ReplicatePaddedBorder(Span<float> img, int w, int h, int pw, int ch)
    {
        for (int y = 1; y <= h; y++)
        {
            int leftSrc = ((y * pw) + 1) * ch;
            int leftDst = (y * pw) * ch;
            int rightSrc = ((y * pw) + w) * ch;
            int rightDst = ((y * pw) + w + 1) * ch;
            for (int c = 0; c < ch; c++)
            {
                img[leftDst + c] = img[leftSrc + c];
                img[rightDst + c] = img[rightSrc + c];
            }
        }
        int rowElems = pw * ch;
        img.Slice(rowElems, rowElems).CopyTo(img.Slice(0, rowElems));
        img.Slice(h * rowElems, rowElems).CopyTo(img.Slice((h + 1) * rowElems, rowElems));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RelaxNeighbor(
        int nx, int ny, int w, int h, int pw,
        Span<byte> flag, Span<float> dist,
        Span<int> heap, Span<int> heapPos, ref int heapCount)
    {
        if (nx < 1 || nx > w || ny < 1 || ny > h) return;
        int nIdx = (ny * pw) + nx;
        if (flag[nIdx] == FmmKnown) return;
        float d = SolveEikonal4(nx, ny, pw, flag, dist);
        if (d < dist[nIdx])
        {
            dist[nIdx] = d;
            flag[nIdx] = FmmBand;
            HeapPushOrDecrease(heap, heapPos, dist, ref heapCount, nIdx);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SolveEikonal4(int x, int y, int pw, ReadOnlySpan<byte> flag, ReadOnlySpan<float> dist)
    {
        int idx = (y * pw) + x;
        float t = MathF.Min(
            SolveEikonalPair(idx - 1, idx - pw, flag, dist),
            SolveEikonalPair(idx + 1, idx - pw, flag, dist));
        t = MathF.Min(t, SolveEikonalPair(idx - 1, idx + pw, flag, dist));
        return MathF.Min(t, SolveEikonalPair(idx + 1, idx + pw, flag, dist));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SolveEikonalPair(int i1, int i2, ReadOnlySpan<byte> flag, ReadOnlySpan<float> dist)
    {
        bool k1 = flag[i1] == FmmKnown;
        bool k2 = flag[i2] == FmmKnown;
        if (k1 && k2)
        {
            float t1 = dist[i1], t2 = dist[i2];
            float diff = t1 - t2;
            float d = 2f - (diff * diff);
            if (d > 0f)
            {
                float r = MathF.Sqrt(d);
                float s = (t1 + t2 + r) * 0.5f;
                if (s >= t1 && s >= t2) return s;
                s = (t1 + t2 - r) * 0.5f;
                if (s >= t1 && s >= t2) return s;
            }
            return MathF.Min(t1, t2) + 1f;
        }
        if (k1) return dist[i1] + 1f;
        if (k2) return dist[i2] + 1f;
        return FmmInf;
    }

    private static void ReconstructTeleaPixel(
        int cx, int cy, int w, int h, int pw, int ch, int range,
        ReadOnlySpan<byte> flag, ReadOnlySpan<float> dist, Span<float> img)
    {
        int pIdx = (cy * pw) + cx;
        float tp = dist[pIdx];
        float gradTx = 0f, gradTy = 0f;
        bool leftValid = cx > 1 && flag[pIdx - 1] != FmmInside;
        bool rightValid = cx < w && flag[pIdx + 1] != FmmInside;
        bool upValid = cy > 1 && flag[pIdx - pw] != FmmInside;
        bool downValid = cy < h && flag[pIdx + pw] != FmmInside;

        if (leftValid && rightValid) gradTx = (dist[pIdx + 1] - dist[pIdx - 1]) * 0.5f;
        else if (rightValid) gradTx = dist[pIdx + 1] - tp;
        else if (leftValid) gradTx = tp - dist[pIdx - 1];

        if (upValid && downValid) gradTy = (dist[pIdx + pw] - dist[pIdx - pw]) * 0.5f;
        else if (downValid) gradTy = dist[pIdx + pw] - tp;
        else if (upValid) gradTy = tp - dist[pIdx - pw];

        int r2 = range * range;
        int y0 = Math.Max(1, cy - range), y1 = Math.Min(h, cy + range);
        int x0 = Math.Max(1, cx - range), x1 = Math.Min(w, cx + range);

        Span<float> acc = stackalloc float[3];
        acc.Clear();
        float weightSum = 0f;

        for (int qy = y0; qy <= y1; qy++)
        {
            int ry = cy - qy, ry2 = ry * ry, qRow = qy * pw;
            for (int qx = x0; qx <= x1; qx++)
            {
                int rx = cx - qx, d2 = (rx * rx) + ry2;
                if (d2 == 0 || d2 > r2) continue;
                int qIdx = qRow + qx;
                if (flag[qIdx] != FmmKnown) continue;

                float d = MathF.Sqrt(d2);
                float dir = MathF.Abs((rx * gradTx) + (ry * gradTy)) / d;
                if (dir < 1e-6f) dir = 1e-6f;
                float wt = dir * (1f / d2) * (1f / (1f + MathF.Abs(tp - dist[qIdx])));

                bool qLeft = qx > 1 && flag[qIdx - 1] == FmmKnown;
                bool qRight = qx < w && flag[qIdx + 1] == FmmKnown;
                bool qUp = qy > 1 && flag[qIdx - pw] == FmmKnown;
                bool qDown = qy < h && flag[qIdx + pw] == FmmKnown;

                int qi = qIdx * ch;
                for (int c = 0; c < ch; c++)
                {
                    float qVal = img[qi + c];
                    float gx = (qLeft && qRight) ? (img[((qIdx + 1) * ch) + c] - img[((qIdx - 1) * ch) + c]) * 0.5f : 0f;
                    float gy = (qUp && qDown) ? (img[((qIdx + pw) * ch) + c] - img[((qIdx - pw) * ch) + c]) * 0.5f : 0f;
                    acc[c] += wt * Math.Clamp(qVal + (gx * rx) + (gy * ry), 0f, 255f);
                }
                weightSum += wt;
            }
        }

        int pi = pIdx * ch;
        if (weightSum > 1e-12f)
        {
            float inv = 1f / weightSum;
            for (int c = 0; c < ch; c++) img[pi + c] = Math.Clamp(acc[c] * inv, 0f, 255f);
        }
        else
        {
            FallbackAverage4(cx, cy, w, h, pw, ch, flag, img);
        }
    }

    private static void ReconstructNsPixel(
        int cx, int cy, int w, int h, int pw, int ch, int range,
        ReadOnlySpan<byte> flag, ReadOnlySpan<float> dist, Span<float> img)
    {
        int pIdx = (cy * pw) + cx;
        float tp = dist[pIdx];
        int r2 = range * range;
        int y0 = Math.Max(1, cy - range), y1 = Math.Min(h, cy + range);
        int x0 = Math.Max(1, cx - range), x1 = Math.Min(w, cx + range);

        Span<float> acc = stackalloc float[3];
        acc.Clear();
        float weightSum = 0f;

        for (int qy = y0; qy <= y1; qy++)
        {
            int ry = cy - qy, ry2 = ry * ry, qRow = qy * pw;
            for (int qx = x0; qx <= x1; qx++)
            {
                int rx = cx - qx, d2 = (rx * rx) + ry2;
                if (d2 == 0 || d2 > r2) continue;
                int qIdx = qRow + qx;
                if (flag[qIdx] != FmmKnown) continue;

                bool qLeft = qx > 1 && flag[qIdx - 1] == FmmKnown;
                bool qRight = qx < w && flag[qIdx + 1] == FmmKnown;
                bool qUp = qy > 1 && flag[qIdx - pw] == FmmKnown;
                bool qDown = qy < h && flag[qIdx + pw] == FmmKnown;

                float gxLum = 0f, gyLum = 0f;
                int qi = qIdx * ch;
                if (qLeft && qRight)
                {
                    for (int c = 0; c < ch; c++) gxLum += img[((qIdx + 1) * ch) + c] - img[((qIdx - 1) * ch) + c];
                    gxLum /= 2f * ch;
                }
                if (qUp && qDown)
                {
                    for (int c = 0; c < ch; c++) gyLum += img[((qIdx + pw) * ch) + c] - img[((qIdx - pw) * ch) + c];
                    gyLum /= 2f * ch;
                }

                float isoX = -gyLum, isoY = gxLum;
                float isoNorm = MathF.Sqrt((isoX * isoX) + (isoY * isoY));
                float d = MathF.Sqrt(d2);
                float dir = isoNorm > 1e-4f ? MathF.Abs((rx * isoX) + (ry * isoY)) / (d * isoNorm) : 0.5f;
                if (dir < 1e-4f) dir = 1e-4f;

                float wt = dir * (1f / d2) * (1f / (1f + MathF.Abs(tp - dist[qIdx])));
                for (int c = 0; c < ch; c++)
                {
                    float qVal = img[qi + c];
                    float gx = (qLeft && qRight) ? (img[((qIdx + 1) * ch) + c] - img[((qIdx - 1) * ch) + c]) * 0.5f : 0f;
                    float gy = (qUp && qDown) ? (img[((qIdx + pw) * ch) + c] - img[((qIdx - pw) * ch) + c]) * 0.5f : 0f;
                    acc[c] += wt * Math.Clamp(qVal + (0.5f * ((gx * rx) + (gy * ry))), 0f, 255f);
                }
                weightSum += wt;
            }
        }

        int pi = pIdx * ch;
        if (weightSum > 1e-12f)
        {
            float inv = 1f / weightSum;
            for (int c = 0; c < ch; c++) img[pi + c] = Math.Clamp(acc[c] * inv, 0f, 255f);
        }
        else
        {
            FallbackAverage4(cx, cy, w, h, pw, ch, flag, img);
        }
    }

    private static void FallbackAverage4(
        int cx, int cy, int w, int h, int pw, int ch, ReadOnlySpan<byte> flag, Span<float> img)
    {
        int pIdx = (cy * pw) + cx;
        Span<float> sum = stackalloc float[3];
        sum.Clear();
        int cnt = 0;
        if (cx > 1 && flag[pIdx - 1] == FmmKnown) { for (int c = 0; c < ch; c++) sum[c] += img[((pIdx - 1) * ch) + c]; cnt++; }
        if (cx < w && flag[pIdx + 1] == FmmKnown) { for (int c = 0; c < ch; c++) sum[c] += img[((pIdx + 1) * ch) + c]; cnt++; }
        if (cy > 1 && flag[pIdx - pw] == FmmKnown) { for (int c = 0; c < ch; c++) sum[c] += img[((pIdx - pw) * ch) + c]; cnt++; }
        if (cy < h && flag[pIdx + pw] == FmmKnown) { for (int c = 0; c < ch; c++) sum[c] += img[((pIdx + pw) * ch) + c]; cnt++; }
        if (cnt > 0)
        {
            float inv = 1f / cnt;
            int pi = pIdx * ch;
            for (int c = 0; c < ch; c++) img[pi + c] = sum[c] * inv;
        }
    }

    private static void RunNavierStokesPdeRefinement(
        int w, int h, int pw, int ch, int range,
        ReadOnlySpan<byte> origMask, Span<float> img, Span<float> lap, Span<float> tmp)
    {
        int minX = w, maxX = 1, minY = h, maxY = 1;
        for (int y = 1; y <= h; y++)
        {
            int rowBase = y * pw;
            for (int x = 1; x <= w; x++)
            {
                if (origMask[rowBase + x] != 0)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (minX > maxX) return;

        int lapY0 = Math.Max(1, minY - 1), lapY1 = Math.Min(h, maxY + 1);
        int lapX0 = Math.Max(1, minX - 1), lapX1 = Math.Min(w, maxX + 1);
        int iters = Math.Clamp(range * 4, 8, 40);
        const float dt = 0.04f, diffWeight = 0.12f;

        for (int iter = 0; iter < iters; iter++)
        {
            ReplicatePaddedBorder(img, w, h, pw, ch);
            for (int y = lapY0; y <= lapY1; y++)
            {
                int rowBase = y * pw;
                for (int x = lapX0; x <= lapX1; x++)
                {
                    int idx = rowBase + x;
                    int pi = idx * ch, pL = (idx - 1) * ch, pR = (idx + 1) * ch, pU = (idx - pw) * ch, pD = (idx + pw) * ch;
                    for (int c = 0; c < ch; c++)
                        lap[pi + c] = img[pL + c] + img[pR + c] + img[pU + c] + img[pD + c] - (4f * img[pi + c]);
                }
            }

            for (int y = minY; y <= maxY; y++)
            {
                int rowBase = y * pw;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowBase + x;
                    if (origMask[idx] == 0) continue;
                    int pi = idx * ch, pL = (idx - 1) * ch, pR = (idx + 1) * ch, pU = (idx - pw) * ch, pD = (idx + pw) * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        float val = img[pi + c];
                        float ix = (img[pR + c] - img[pL + c]) * 0.5f;
                        float iy = (img[pD + c] - img[pU + c]) * 0.5f;
                        float norm = MathF.Sqrt((ix * ix) + (iy * iy) + 1e-4f);
                        float beta = ((-iy / norm) * (lap[pR + c] - lap[pL + c]) * 0.5f) + ((ix / norm) * (lap[pD + c] - lap[pU + c]) * 0.5f);
                        float ixb = val - img[pL + c], ixf = img[pR + c] - val;
                        float iyb = val - img[pU + c], iyf = img[pD + c] - val;
                        float slope;
                        if (beta > 0f)
                        {
                            float sx = MathF.Max(MathF.Min(ixb, 0f) * MathF.Min(ixb, 0f), MathF.Max(ixf, 0f) * MathF.Max(ixf, 0f));
                            float sy = MathF.Max(MathF.Min(iyb, 0f) * MathF.Min(iyb, 0f), MathF.Max(iyf, 0f) * MathF.Max(iyf, 0f));
                            slope = MathF.Sqrt(sx + sy);
                        }
                        else
                        {
                            float sx = MathF.Max(MathF.Max(ixb, 0f) * MathF.Max(ixb, 0f), MathF.Min(ixf, 0f) * MathF.Min(ixf, 0f));
                            float sy = MathF.Max(MathF.Max(iyb, 0f) * MathF.Max(iyb, 0f), MathF.Min(iyf, 0f) * MathF.Min(iyf, 0f));
                            slope = MathF.Sqrt(sx + sy);
                        }
                        float transport = Math.Clamp(beta * slope / (norm + 1f), -40f, 40f);
                        tmp[pi + c] = Math.Clamp(val + (dt * transport) + (diffWeight * lap[pi + c]), 0f, 255f);
                    }
                }
            }

            for (int y = minY; y <= maxY; y++)
            {
                int rowBase = y * pw;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowBase + x;
                    if (origMask[idx] == 0) continue;
                    int pi = idx * ch;
                    for (int c = 0; c < ch; c++) img[pi + c] = tmp[pi + c];
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HeapPushOrDecrease(Span<int> heap, Span<int> heapPos, ReadOnlySpan<float> dist, ref int count, int nodeIdx)
    {
        int pos = heapPos[nodeIdx];
        if (pos < 0) { pos = count++; heap[pos] = nodeIdx; heapPos[nodeIdx] = pos; }
        int node = heap[pos];
        float d = dist[node];
        while (pos > 0)
        {
            int parent = (pos - 1) >> 1;
            int pNode = heap[parent];
            if (dist[pNode] <= d) break;
            heap[pos] = pNode; heapPos[pNode] = pos; pos = parent;
        }
        heap[pos] = node; heapPos[node] = pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HeapPop(Span<int> heap, Span<int> heapPos, ReadOnlySpan<float> dist, ref int count)
    {
        int top = heap[0];
        heapPos[top] = -1;
        count--;
        if (count > 0)
        {
            int last = heap[count];
            heap[0] = last; heapPos[last] = 0;
            int pos = 0, half = count >> 1;
            float d = dist[last];
            while (pos < half)
            {
                int left = (pos << 1) + 1, right = left + 1, best = left;
                float bestD = dist[heap[left]];
                if (right < count)
                {
                    float rd = dist[heap[right]];
                    if (rd < bestD) { best = right; bestD = rd; }
                }
                if (d <= bestD) break;
                int bNode = heap[best];
                heap[pos] = bNode; heapPos[bNode] = pos; pos = best;
            }
            heap[pos] = last; heapPos[last] = pos;
        }
        return top;
    }
}

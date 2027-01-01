using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    /// <summary>
    /// 將單一向量路徑以解析式有向面積抗鋸齒演算法光柵化為含四周 1 px 零值保護邊界之 8-bit 覆蓋率圖塊，
    /// 供硬體渲染後端上傳至 GPU R8 Alpha-Mask Atlas 快取與單批次實例繪製。
    /// 若路徑邊界超過 <paramref name="maxTileSize"/> 則回傳 <c>false</c>，交由呼叫端回退其他幾何路徑。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryRasterizeAnalyticCoverageTile(
        VectorPath sourcePath,
        Paint paint,
        in Transform2D linearSubCtm,
        int maxTileSize,
        out int originX,
        out int originY,
        out int width,
        out int height,
        ref byte[] paddedBuffer)
    {
        originX = 0;
        originY = 0;
        width = 0;
        height = 0;

        if (sourcePath.IsEmpty) return true;

        VectorPath effective = ApplyEffectAndStroke(sourcePath, paint);
        if (effective.IsEmpty) return true;

        VectorPath transformed;
        if (linearSubCtm.IsIdentity)
        {
            transformed = effective;
        }
        else
        {
            transformed = t_transformScratch ??= new VectorPath();
            effective.TransformInto(in linearSubCtm, transformed);
        }

        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> contours = t_flatContours ??= new List<(int, int, bool)>(16);
        transformed.FlattenInto(0.0625f, flatPts, contours);

        ReadOnlySpan<PointF> pts = CollectionsMarshal.AsSpan(flatPts);
        int contourCount = contours.Count;
        if (contourCount == 0 || pts.IsEmpty) return true;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        bool anyPt = false;
        for (int c = 0; c < contourCount; c++)
        {
            (int start, int count, _) = contours[c];
            if (count < 2) continue;
            int end = start + count;
            for (int i = start; i < end; i++)
            {
                PointF p = pts[i];
                anyPt = true;
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }
        if (!anyPt || !float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY))
            return true;

        int x0 = (int)MathF.Floor(minX);
        int y0 = (int)MathF.Floor(minY);
        int x1 = (int)MathF.Ceiling(maxX);
        int y1 = (int)MathF.Ceiling(maxY);
        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return true;
        if (rw > maxTileSize || rh > maxTileSize) return false;

        originX = x0;
        originY = y0;
        width = rw;
        height = rh;

        int paddedW = rw + 2;
        int paddedH = rh + 2;
        int neededBytes = paddedW * paddedH;
        if (paddedBuffer.Length < neededBytes)
        {
            paddedBuffer = GC.AllocateUninitializedArray<byte>(neededBytes);
        }
        paddedBuffer.AsSpan(0, neededBytes).Clear();

        int stride = rw + 1;
        int stripH = (long)stride * rh <= AnalyticMaxSingleBandFloats
            ? rh
            : Math.Clamp(AnalyticMaxSingleBandFloats / stride, 8, 64);

        int neededDelta = stride * stripH;
        float[] deltaBuf = t_analyticDelta is { Length: >= 0 } existing && existing.Length >= neededDelta
            ? existing
            : (t_analyticDelta = new float[neededDelta]);
        int[] minXBuf = t_analyticMinX is { Length: >= 0 } existingMin && existingMin.Length >= stripH
            ? existingMin
            : (t_analyticMinX = new int[stripH]);
        int[] maxXBuf = t_analyticMaxX is { Length: >= 0 } existingMax && existingMax.Length >= stripH
            ? existingMax
            : (t_analyticMaxX = new int[stripH]);

        ref float deltaBase = ref MemoryMarshal.GetArrayDataReference(deltaBuf);
        ref int minXRef = ref MemoryMarshal.GetArrayDataReference(minXBuf);
        ref int maxXRef = ref MemoryMarshal.GetArrayDataReference(maxXBuf);
        bool isEvenOdd = transformed.FillType == PathFillType.EvenOdd;
        bool antialias = paint.Antialias;

        for (int sy0 = 0; sy0 < rh; sy0 += stripH)
        {
            int stripRows = Math.Min(stripH, rh - sy0);
            int stripTopY = y0 + sy0;

            minXBuf.AsSpan(0, stripRows).Fill(rw);
            maxXBuf.AsSpan(0, stripRows).Fill(-1);

            for (int c = 0; c < contourCount; c++)
            {
                (int start, int count, _) = contours[c];
                if (count < 2) continue;
                int last = start + count - 1;
                for (int i = start; i < last; i++)
                {
                    PointF p0 = pts[i];
                    PointF p1 = pts[i + 1];
                    SplatEdgeIntoStrip(
                        ref deltaBase, ref minXRef, ref maxXRef,
                        stride, x0, rw, stripTopY, stripRows,
                        p0.X, p0.Y, p1.X, p1.Y);
                }
                PointF pLast = pts[last];
                PointF pFirst = pts[start];
                SplatEdgeIntoStrip(
                    ref deltaBase, ref minXRef, ref maxXRef,
                    stride, x0, rw, stripTopY, stripRows,
                    pLast.X, pLast.Y, pFirst.X, pFirst.Y);
            }

            WriteAnalyticCoverageStripRows(
                paddedBuffer, paddedW, sy0, rw, stripRows, stride,
                ref deltaBase, ref minXRef, ref maxXRef,
                isEvenOdd, antialias);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteAnalyticCoverageStripRows(
        byte[] paddedBuffer,
        int paddedW,
        int sy0,
        int rw,
        int stripRows,
        int stride,
        ref float deltaBase,
        ref int minXRef,
        ref int maxXRef,
        bool isEvenOdd,
        bool antialias)
    {
        for (int r = 0; r < stripRows; r++)
        {
            int maxD = Unsafe.Add(ref maxXRef, r);
            int minD = Unsafe.Add(ref minXRef, r);
            if (maxD < minD) continue;

            ref float rowDelta = ref Unsafe.Add(ref deltaBase, r * stride);
            int dstRowOff = ((sy0 + r + 1) * paddedW) + 1;
            float w = 0f;
            int rx = minD;
            bool consumedTail = false;

            while (rx <= maxD)
            {
                float d = Unsafe.Add(ref rowDelta, rx);
                if (d != 0f)
                {
                    w += d;
                    Unsafe.Add(ref rowDelta, rx) = 0f;
                }

                float cov = ComputeAnalyticCoverage(w, isEvenOdd);
                if (cov <= 0.002f)
                {
                    rx = SkipZeroDelta(ref rowDelta, rx + 1, maxD);
                    continue;
                }

                if (cov >= 0.998f)
                {
                    int spanStart = rx;
                    rx = SkipZeroDelta(ref rowDelta, rx + 1, maxD);
                    if (rx > maxD)
                    {
                        float tailD = Unsafe.Add(ref rowDelta, maxD + 1);
                        if (tailD != 0f)
                        {
                            w += tailD;
                            Unsafe.Add(ref rowDelta, maxD + 1) = 0f;
                        }
                        consumedTail = true;
                        float tailCov = ComputeAnalyticCoverage(w, isEvenOdd);
                        if (tailCov >= 0.998f)
                        {
                            paddedBuffer.AsSpan(dstRowOff + spanStart, rw - spanStart).Fill(255);
                            break;
                        }
                        paddedBuffer.AsSpan(dstRowOff + spanStart, maxD + 1 - spanStart).Fill(255);
                        if (maxD + 1 < rw && tailCov > 0.002f)
                        {
                            byte tailVal = QuantizeCoverage(tailCov, antialias);
                            if (tailVal > 0) paddedBuffer.AsSpan(dstRowOff + maxD + 1, rw - (maxD + 1)).Fill(tailVal);
                        }
                        break;
                    }
                    paddedBuffer.AsSpan(dstRowOff + spanStart, rx - spanStart).Fill(255);
                    continue;
                }

                byte covByte = QuantizeCoverage(cov, antialias);
                if (rx < maxD && Unsafe.Add(ref rowDelta, rx + 1) == 0f)
                {
                    int spanStart = rx;
                    rx = SkipZeroDelta(ref rowDelta, rx + 1, maxD);
                    if (covByte > 0) paddedBuffer.AsSpan(dstRowOff + spanStart, rx - spanStart).Fill(covByte);
                    continue;
                }

                if (covByte > 0) paddedBuffer[dstRowOff + rx] = covByte;
                rx++;
            }

            if (!consumedTail)
            {
                float tailD = Unsafe.Add(ref rowDelta, maxD + 1);
                if (tailD != 0f)
                {
                    w += tailD;
                    Unsafe.Add(ref rowDelta, maxD + 1) = 0f;
                }
                if (maxD + 1 < rw)
                {
                    float tailCov = ComputeAnalyticCoverage(w, isEvenOdd);
                    byte tailVal = QuantizeCoverage(tailCov, antialias);
                    if (tailVal > 0) paddedBuffer.AsSpan(dstRowOff + maxD + 1, rw - (maxD + 1)).Fill(tailVal);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte QuantizeCoverage(float cov, bool antialias) =>
        antialias
            ? (byte)Math.Min(255, (int)((cov * 255f) + 0.5f))
            : (cov >= 0.5f ? (byte)255 : (byte)0);
}

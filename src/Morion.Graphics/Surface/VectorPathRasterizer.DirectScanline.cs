using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    /// <summary>
    /// 純色 SrcOver 零二維覆蓋率緩衝（Zero-2D-Buffer）直接掃描線光柵化：
    /// 僅使用單列 L1 <c>stackalloc</c> 陣列，並追蹤每列實際髒區段 <c>[minDirtyX..maxDirtyX]</c>，
    /// 避免虛線曲線等稀疏路徑配置並清空大型 <c>float[rw × rh]</c> 覆蓋率陣列，且略過無意義的執行緒派發。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeSolidSrcOverDirect(
        byte[] buffer,
        int bufW,
        int x0,
        int y0,
        int rw,
        int rh,
        int subScanlines,
        bool isEvenOdd,
        List<Edge> edges,
        Color baseColor,
        float opacity)
    {
        ReadOnlySpan<Edge> edgeSpan = CollectionsMarshal.AsSpan(edges);
        int edgeCount = edgeSpan.Length;
        if (edgeCount == 0) return;

        Color solidOpacityColor = opacity >= 0.999f ? baseColor : baseColor.ScaleAlpha(opacity);
        if (solidOpacityColor.A == 0) return;

        float baseAlphaScale = baseColor.A * opacity;
        if (EnableMultiThreading && rh >= 128 && rw * rh >= 65536)
        {
            RasterizeSolidSrcOverDirectParallel(
                buffer, bufW, x0, y0, rw, rh, subScanlines, isEvenOdd,
                edges, baseColor, solidOpacityColor, baseAlphaScale);
            return;
        }

        RasterizeSolidSrcOverDirectBand(
            buffer, bufW, x0, y0, rw, 0, rh, subScanlines, isEvenOdd,
            edges, baseColor, solidOpacityColor, baseAlphaScale);
    }

    private static void RasterizeSolidSrcOverDirectParallel(
        byte[] buffer,
        int bufW,
        int x0,
        int y0,
        int rw,
        int rh,
        int subScanlines,
        bool isEvenOdd,
        List<Edge> edges,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale)
    {
        int workers = Math.Min(rh, MorionExecutionOptions.ResolveHalfCoreWorkerCount());
        int bandRows = (rh + workers - 1) / workers;
        int numBands = (rh + bandRows - 1) / bandRows;
        Parallel.For(0, numBands, b =>
        {
            int ry0 = b * bandRows;
            int ry1 = Math.Min(rh, ry0 + bandRows);
            RasterizeSolidSrcOverDirectBand(
                buffer, bufW, x0, y0, rw, ry0, ry1, subScanlines, isEvenOdd,
                edges, baseColor, solidOpacityColor, baseAlphaScale);
        });
    }

    private struct ActiveEdge
    {
        public float X;
        public float StepX;
        public float YMin;
        public float YMax;
        public float XAtYMin;
        public float InvSlope;
        public int Dir;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeSolidSrcOverDirectBand(
        byte[] buffer,
        int bufW,
        int x0,
        int y0,
        int rw,
        int ryStart,
        int ryEnd,
        int subScanlines,
        bool isEvenOdd,
        List<Edge> edges,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale)
    {
        ReadOnlySpan<Edge> edgeSpan = CollectionsMarshal.AsSpan(edges);
        int edgeCount = edgeSpan.Length;
        float minEdgeY = edgeSpan[0].YMin;
        float maxEdgeY = edgeSpan[0].YMax;
        for (int i = 1; i < edgeCount; i++)
        {
            if (edgeSpan[i].YMax > maxEdgeY) maxEdgeY = edgeSpan[i].YMax;
        }

        float[]? rentedRowCov = null;
        float[]? rentedDelta = null;
        Span<float> rowCov = rw <= 1024
            ? stackalloc float[rw]
            : (rentedRowCov = ArrayPool<float>.Shared.Rent(rw)).AsSpan(0, rw);
        Span<float> spanDelta = rw + 1 <= 1025
            ? stackalloc float[rw + 1]
            : (rentedDelta = ArrayPool<float>.Shared.Rent(rw + 1)).AsSpan(0, rw + 1);
        rowCov.Clear();
        spanDelta.Clear();

        Span<ActiveEdge> stackActive = stackalloc ActiveEdge[64];
        ActiveEdge[]? rentedActive = null;
        Crossing[]? rentedCrossings = null;
        Span<Crossing> stackCrossings = stackalloc Crossing[64];
        try
        {
            float invSub = 1f / subScanlines;
            int firstActive = 0;
            int rowStrideBytes = bufW * 4;
            ref float rowCovRef = ref MemoryMarshal.GetReference(rowCov);
            ref float deltaRef = ref MemoryMarshal.GetReference(spanDelta);

            for (int ry = ryStart; ry < ryEnd; ry++)
            {
                float baseY = y0 + ry;
                float nextY = baseY + 1f;
                if (nextY <= minEdgeY || baseY >= maxEdgeY) continue;

                while (firstActive < edgeCount && edgeSpan[firstActive].YMax <= baseY) firstActive++;

                // Build compact active edge slice for [baseY, baseY + 1)
                Span<ActiveEdge> active = rentedActive is not null ? rentedActive : stackActive;
                int activeCount = 0;
                bool allFullSpan = true;
                float firstSubY = baseY + (0.5f * invSub);

                for (int i = firstActive; i < edgeCount; i++)
                {
                    Edge e = edgeSpan[i];
                    if (e.YMin >= nextY) break;
                    if (e.YMax <= baseY) continue;

                    if (activeCount == active.Length)
                    {
                        ActiveEdge[] grown = ArrayPool<ActiveEdge>.Shared.Rent(active.Length * 2);
                        active.CopyTo(grown);
                        if (rentedActive is not null) ArrayPool<ActiveEdge>.Shared.Return(rentedActive);
                        rentedActive = grown;
                        active = grown;
                    }

                    if (e.YMin > baseY || e.YMax < nextY) allFullSpan = false;
                    active[activeCount++] = new ActiveEdge
                    {
                        X = e.XAtYMin + ((firstSubY - e.YMin) * e.InvSlope),
                        StepX = e.InvSlope * invSub,
                        YMin = e.YMin,
                        YMax = e.YMax,
                        XAtYMin = e.XAtYMin,
                        InvSlope = e.InvSlope,
                        Dir = e.Dir
                    };
                }

                if (activeCount < 2) continue;

                int minDirty = rw;
                int maxDirty = -1;

                if (allFullSpan && activeCount == 2 && (active[0].Dir + active[1].Dir == 0))
                {
                    float ax0 = active[0].X;
                    float sx0 = active[0].StepX;
                    float ax1 = active[1].X;
                    float sx1 = active[1].StepX;
                    for (int s = 0; s < subScanlines; s++)
                    {
                        float lx = ax0 < ax1 ? ax0 : ax1;
                        float rxEnd = ax0 < ax1 ? ax1 : ax0;
                        FillHorizontalSpanDeltaDirty(lx, rxEnd, x0, rw, invSub, rowCov, spanDelta, ref minDirty, ref maxDirty);
                        ax0 += sx0;
                        ax1 += sx1;
                    }
                }
                else
                {
                    if (rentedCrossings is null && activeCount > stackCrossings.Length)
                        rentedCrossings = ArrayPool<Crossing>.Shared.Rent(Math.Max(128, activeCount));
                    else if (rentedCrossings is not null && activeCount > rentedCrossings.Length)
                    {
                        ArrayPool<Crossing>.Shared.Return(rentedCrossings);
                        rentedCrossings = ArrayPool<Crossing>.Shared.Rent(activeCount * 2);
                    }
                    Span<Crossing> crossings = rentedCrossings is not null ? rentedCrossings : stackCrossings;

                    if (allFullSpan)
                    {
                        for (int s = 0; s < subScanlines; s++)
                        {
                            for (int k = 0; k < activeCount; k++)
                            {
                                ref ActiveEdge ae = ref active[k];
                                crossings[k] = new Crossing(ae.X, ae.Dir);
                                ae.X += ae.StepX;
                            }
                            SortCrossingsSpan(crossings, activeCount);
                            AccumulateScanlineDeltaDirtySpan(
                                crossings, activeCount, x0, rw, invSub, isEvenOdd, rowCov, spanDelta, ref minDirty, ref maxDirty);
                        }
                    }
                    else
                    {
                        for (int s = 0; s < subScanlines; s++)
                        {
                            float sy = baseY + ((s + 0.5f) * invSub);
                            int crossCount = 0;
                            for (int k = 0; k < activeCount; k++)
                            {
                                ref readonly ActiveEdge ae = ref active[k];
                                if (sy >= ae.YMin && sy < ae.YMax)
                                    crossings[crossCount++] = new Crossing(ae.XAtYMin + ((sy - ae.YMin) * ae.InvSlope), ae.Dir);
                            }
                            if (crossCount >= 2)
                            {
                                SortCrossingsSpan(crossings, crossCount);
                                AccumulateScanlineDeltaDirtySpan(
                                    crossings, crossCount, x0, rw, invSub, isEvenOdd, rowCov, spanDelta, ref minDirty, ref maxDirty);
                            }
                        }
                    }
                }

                if (maxDirty < minDirty) continue;

                float run = 0f;
                for (int rx = minDirty; rx <= maxDirty; rx++)
                {
                    run += Unsafe.Add(ref deltaRef, rx);
                    float c = Unsafe.Add(ref rowCovRef, rx) + run;
                    Unsafe.Add(ref rowCovRef, rx) = c <= 0f ? 0f : (c >= 1f ? 1f : c);
                }

                int dirtyWidth = maxDirty - minDirty + 1;
                ShadeSolidSrcOverSpan(
                    buffer,
                    (y0 + ry) * rowStrideBytes,
                    x0 + minDirty,
                    dirtyWidth,
                    ref Unsafe.Add(ref rowCovRef, minDirty),
                    baseColor,
                    solidOpacityColor,
                    baseAlphaScale);

                rowCov.Slice(minDirty, dirtyWidth).Clear();
                spanDelta.Slice(minDirty, Math.Min(rw + 1 - minDirty, dirtyWidth + 1)).Clear();
            }
        }
        finally
        {
            if (rentedRowCov is not null) ArrayPool<float>.Shared.Return(rentedRowCov);
            if (rentedDelta is not null) ArrayPool<float>.Shared.Return(rentedDelta);
            if (rentedActive is not null) ArrayPool<ActiveEdge>.Shared.Return(rentedActive);
            if (rentedCrossings is not null) ArrayPool<Crossing>.Shared.Return(rentedCrossings);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SortCrossingsSpan(Span<Crossing> crossings, int count)
    {
        for (int i = 1; i < count; i++)
        {
            Crossing key = crossings[i];
            int j = i - 1;
            while (j >= 0 && crossings[j].X > key.X)
            {
                crossings[j + 1] = crossings[j];
                j--;
            }
            crossings[j + 1] = key;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateScanlineDeltaDirtySpan(
        Span<Crossing> crossings, int count, int minX, int width, float weight, bool evenOdd,
        Span<float> rowCov, Span<float> spanDelta, ref int minDirty, ref int maxDirty)
    {
        if (evenOdd)
        {
            for (int i = 0; i + 1 < count; i += 2)
                FillHorizontalSpanDeltaDirty(crossings[i].X, crossings[i + 1].X, minX, width, weight, rowCov, spanDelta, ref minDirty, ref maxDirty);
            return;
        }

        int winding = 0;
        float spanStart = 0f;
        for (int i = 0; i < count; i++)
        {
            int prev = winding;
            winding += crossings[i].Dir;
            if (prev == 0 && winding != 0) spanStart = crossings[i].X;
            else if (prev != 0 && winding == 0)
                FillHorizontalSpanDeltaDirty(spanStart, crossings[i].X, minX, width, weight, rowCov, spanDelta, ref minDirty, ref maxDirty);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateScanlineDeltaDirty(
        Crossing[] crossings, int count, int minX, int width, float weight, bool evenOdd,
        Span<float> rowCov, Span<float> spanDelta, ref int minDirty, ref int maxDirty)
    {
        if (evenOdd)
        {
            for (int i = 0; i + 1 < count; i += 2)
            {
                FillHorizontalSpanDeltaDirty(crossings[i].X, crossings[i + 1].X, minX, width, weight, rowCov, spanDelta, ref minDirty, ref maxDirty);
            }
            return;
        }

        int winding = 0;
        float spanStart = 0f;
        for (int i = 0; i < count; i++)
        {
            int prev = winding;
            winding += crossings[i].Dir;
            if (prev == 0 && winding != 0) spanStart = crossings[i].X;
            else if (prev != 0 && winding == 0)
            {
                FillHorizontalSpanDeltaDirty(spanStart, crossings[i].X, minX, width, weight, rowCov, spanDelta, ref minDirty, ref maxDirty);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillHorizontalSpanDeltaDirty(
        float x0, float x1, int minX, int width, float weight,
        Span<float> rowCov, Span<float> spanDelta, ref int minDirty, ref int maxDirty)
    {
        float localStart = MathF.Max(0f, x0 - minX);
        float localEnd = MathF.Min(width, x1 - minX);
        if (localEnd <= localStart) return;

        int px0 = (int)localStart;
        if (px0 >= width) px0 = width - 1;
        float endAdj = localEnd - 1e-5f;
        int px1 = endAdj <= 0f ? 0 : (int)endAdj;
        if (px1 >= width) px1 = width - 1;

        if (px0 < minDirty) minDirty = px0;
        if (px1 > maxDirty) maxDirty = px1;

        if (px0 == px1)
        {
            rowCov[px0] += (localEnd - localStart) * weight;
            return;
        }

        rowCov[px0] += ((px0 + 1f) - localStart) * weight;
        if (px0 + 1 < px1)
        {
            spanDelta[px0 + 1] += weight;
            spanDelta[px1] -= weight;
        }
        rowCov[px1] += (localEnd - px1) * weight;
    }
}

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

/// <summary>
/// 通用向量路徑 8× 子掃描線抗鋸齒光柵化器：支援 4 種 <see cref="PathFillType"/>（含挖洞）、
/// <see cref="PathEffect"/>、<see cref="PathStroker"/>、<see cref="Shader"/>、<see cref="ColorFilter"/>、
/// <see cref="MaskFilter"/>、<see cref="BlendMode"/>、抗鋸齒路徑裁切遮罩與大面積多執行緒平行化。
/// </summary>
internal static partial class VectorPathRasterizer
{
    internal readonly record struct Edge(float YMin, float YMax, float XAtYMin, float InvSlope, int Dir);
    private readonly record struct Crossing(float X, int Dir);

    [ThreadStatic]
    private static List<Edge>? t_edgeScratch;
    [ThreadStatic]
    private static List<PointF>? t_flatPts;
    [ThreadStatic]
    private static List<(int Start, int Count, bool IsClosed)>? t_flatContours;
    [ThreadStatic]
    private static VectorPath? t_effectScratch;
    [ThreadStatic]
    private static VectorPath? t_strokeScratch;
    [ThreadStatic]
    private static VectorPath? t_transformScratch;

    public static bool EnableMultiThreading
    {
        get => MorionExecutionOptions.EnableIntraImageMultiThreading;
        set => MorionExecutionOptions.EnableIntraImageMultiThreading = value;
    }

    public static void RasterizePath(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath sourcePath,
        Paint paint,
        in Transform2D ctm,
        float opacity,
        RectF clipRect,
        byte[]? clipMask = null)
    {
        if (opacity <= 0.001f || sourcePath.IsEmpty) return;

        VectorPath effective = ApplyEffectAndStroke(sourcePath, paint);
        if (effective.IsEmpty) return;

        VectorPath transformed;
        Matrix3x3 invCtm = Matrix3x3.Identity;
        bool hasInvCtm = false;
        if (ctm.IsIdentity)
        {
            transformed = effective;
        }
        else
        {
            transformed = t_transformScratch ??= new VectorPath();
            effective.TransformInto(in ctm, transformed);
            if (paint.Shader is not null)
                hasInvCtm = Matrix3x3.FromTransform2D(ctm).TryInvert(out invCtm);
        }
        RasterizePreparedPath(buffer, bufW, bufH, transformed, paint, opacity, clipRect, clipMask, hasInvCtm ? invCtm : null);
    }

    public static void RasterizePath(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath sourcePath,
        Paint paint,
        in Matrix3x3 ctm,
        float opacity,
        RectF clipRect,
        byte[]? clipMask = null)
    {
        if (opacity <= 0.001f || sourcePath.IsEmpty) return;

        VectorPath effective = ApplyEffectAndStroke(sourcePath, paint);
        if (effective.IsEmpty) return;

        VectorPath transformed;
        Matrix3x3 invCtm = Matrix3x3.Identity;
        bool hasInvCtm = false;
        if (ctm.IsIdentity)
        {
            transformed = effective;
        }
        else
        {
            transformed = t_transformScratch ??= new VectorPath();
            effective.TransformInto(in ctm, transformed);
            if (paint.Shader is not null)
                hasInvCtm = ctm.TryInvert(out invCtm);
        }
        RasterizePreparedPath(buffer, bufW, bufH, transformed, paint, opacity, clipRect, clipMask, hasInvCtm ? invCtm : null);
    }

    private static VectorPath ApplyEffectAndStroke(VectorPath sourcePath, Paint paint)
    {
        VectorPath effective = sourcePath;
        if (paint.PathEffect is DashPathEffect dashEffect)
        {
            VectorPath scratch = t_effectScratch ??= new VectorPath();
            dashEffect.ApplyInto(effective, scratch);
            effective = scratch;
        }
        else if (paint.PathEffect is not null)
        {
            effective = paint.PathEffect.Apply(effective);
        }

        if (paint.IsStroke)
        {
            if (paint.StrokeWidth <= 0f) return VectorPath.EmptySingleton;
            VectorPath strokeScratch = t_strokeScratch ??= new VectorPath();
            PathStroker.StrokeToFillPathInto(effective, paint.ToStroke(), strokeScratch);
            effective = strokeScratch;
        }

        return effective;
    }

    private static void RasterizePreparedPath(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath transformed,
        Paint paint,
        float opacity,
        RectF clipRect,
        byte[]? clipMask,
        Matrix3x3? invCtm = null)
    {
        if (transformed.IsEmpty) return;
        bool isSrgbPaint = paint.ColorSpace is null || paint.ColorSpace.Kind == ColorSpaceKind.Srgb;
        bool hasNonDefaultColorF = paint.ColorF is not null;
        bool hasUserSpaceShader = invCtm.HasValue && paint.Shader is not null;

        // 軸對齊純色/W3C 混合矩形零配置快速路徑（跳過邊緣扁平化與覆蓋率陣列）
        if (paint.MaskFilter is null && paint.ImageFilter is null &&
            paint.Shader is null && paint.ColorFilter is null && paint.Blender is null &&
            !hasNonDefaultColorF && isSrgbPaint && clipMask is null &&
            transformed.FillType is PathFillType.Winding or PathFillType.EvenOdd &&
            !paint.Antialias &&
            PixelBlender.SupportsFastSolidSpan(paint.BlendMode) &&
            TryGetAxisAlignedRect(transformed, out RectF aaRect))
        {
            RasterizeAxisAlignedRectFast(buffer, bufW, bufH, aaRect, paint, opacity, clipRect);
            return;
        }

        // 軸對齊影像平鋪著色器快速路徑（1:1 像素對齊直接 Tile 列拷貝，免去覆蓋率陣列與浮點取樣）
        if (!hasUserSpaceShader && paint.Shader is ImagePatternShader &&
            TryRasterizeAxisAlignedImagePattern(buffer, bufW, bufH, transformed, paint, opacity, clipRect, clipMask))
        {
            return;
        }

        // 軸對齊圓角矩形單象限 9-Patch 模糊快速路徑（對標 Skia filterRRectToNine，L1 快取內完成模糊與對稱展開）
        if (paint.MaskFilter is BlurMaskFilter &&
            TryRasterizeBlurredRoundRectNinePatch(buffer, bufW, bufH, transformed, paint, opacity, clipRect, clipMask))
        {
            return;
        }

        // 扇形漸層解析圓／橢圓快速路徑（免除邊緣扁平化與 8× 子掃描線交點排序）
        if (!hasUserSpaceShader && paint.MaskFilter is null && paint.ImageFilter is null &&
            paint.Shader is SweepGradientShader sweepFast &&
            paint.ColorFilter is null && paint.Blender is null &&
            isSrgbPaint && clipMask is null &&
            transformed.FillType is PathFillType.Winding or PathFillType.EvenOdd &&
            paint.BlendMode is BlendMode.SrcOver or BlendMode.Src &&
            TryRasterizeSweepGradientEllipseDirect(buffer, bufW, bufH, transformed, sweepFast, opacity, paint.BlendMode, paint.Antialias, clipRect))
        {
            return;
        }

        // 純色 SrcOver 解析式有向面積抗鋸齒快速路徑（單遍邊緣潑灑 + 零值跳躍 SIMD 著色，免除排序與 8× 子掃描線）
        if (paint.MaskFilter is null && paint.ImageFilter is null &&
            paint.Shader is null && paint.ColorFilter is null && paint.Blender is null &&
            !hasNonDefaultColorF && isSrgbPaint && clipMask is null &&
            paint.Antialias && paint.BlendMode == BlendMode.SrcOver &&
            transformed.FillType is PathFillType.Winding or PathFillType.EvenOdd)
        {
            RasterizeSolidSrcOverAnalytic(
                buffer, bufW, bufH, transformed, paint.Color, opacity,
                transformed.FillType == PathFillType.EvenOdd, clipRect);
            return;
        }

        List<Edge> edges = ExtractEdges(transformed, out RectF tightBounds);
        if (edges.Count == 0 && transformed.FillType is PathFillType.Winding or PathFillType.EvenOdd) return;

        bool isInverse = transformed.FillType is PathFillType.InverseWinding or PathFillType.InverseEvenOdd;
        bool isEvenOdd = transformed.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd;

        RectF bounds = isInverse ? clipRect : tightBounds.Intersect(clipRect);
        if (paint.MaskFilter is BlurMaskFilter blurMf)
        {
            float pad = MathF.Ceiling(blurMf.Sigma * 3f);
            bounds = bounds.Inflate(pad, pad).Intersect(clipRect);
        }
        if (paint.ImageFilter is not null)
        {
            (float fpx, float fpy) = paint.ImageFilter.GetBoundsPadding();
            if (fpx > 0f || fpy > 0f)
                bounds = bounds.Inflate(fpx, fpy).Intersect(clipRect);
        }

        int x0 = Math.Max(0, (int)MathF.Floor(bounds.Left) - 1);
        int y0 = Math.Max(0, (int)MathF.Floor(bounds.Top) - 1);
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(bounds.Right) + 1);
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(bounds.Bottom) + 1);
        int rw = x1 - x0, rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        int subScanlines = paint.Antialias ? 8 : 1;

        // 純色 SrcOver 零二維緩衝直接掃描線快速路徑（免除稀疏大面積路徑之 float[rw × rh] 配置與清零）
        if (paint.MaskFilter is null && paint.ImageFilter is null && !isInverse &&
            paint.Shader is null && paint.ColorFilter is null && paint.Blender is null &&
            !hasNonDefaultColorF && isSrgbPaint && clipMask is null &&
            paint.BlendMode == BlendMode.SrcOver)
        {
            RasterizeSolidSrcOverDirect(buffer, bufW, x0, y0, rw, rh, subScanlines, isEvenOdd, edges, paint.Color, opacity);
            return;
        }

        // 扇形漸層零二維緩衝 + AVX2 快速 atan2 直接掃描線快速路徑
        if (!hasUserSpaceShader && paint.MaskFilter is null && paint.ImageFilter is null && !isInverse &&
            paint.Shader is SweepGradientShader sweepShader &&
            paint.ColorFilter is null && paint.Blender is null &&
            isSrgbPaint && clipMask is null &&
            paint.BlendMode is BlendMode.SrcOver or BlendMode.Src &&
            TryRasterizeSweepGradientDirect(buffer, bufW, x0, y0, rw, rh, subScanlines, isEvenOdd, edges, sweepShader, opacity, paint.BlendMode))
        {
            return;
        }

        // 1. 計算覆蓋率陣列（供 MaskFilter 或直接混合）
        int covLen = rw * rh;
        float[] covMap = ArrayPool<float>.Shared.Rent(covLen);

        try
        {
            if (EnableMultiThreading && covLen >= 4096)
            {
                ComputeCoverageBandParallel(rw, rh, x0, y0, subScanlines, isEvenOdd, isInverse, edges, covMap);
            }
            else
            {
                ComputeCoverageBand(0, rh, x0, y0, rw, subScanlines, isEvenOdd, isInverse, edges, covMap);
            }

            // 2. 選配套用 MaskFilter（Blur / Shader）
            paint.MaskFilter?.ApplyToMask(covMap, rw, rh);

            // 3. 若有 ImageFilter 則在區域離屏緩衝後處理再合成
            if (paint.ImageFilter is not null)
            {
                byte[] localRgba = new byte[covLen * 4];
                ShadePixels(localRgba, rw, rh, 0, 0, rw, rh, x0, y0, covMap, paint, opacity, BlendMode.Src, null, null, bufW, clipMask: null, invCtm);
                var localImg = new RgbaImage(rw, rh, localRgba, true);
                RgbaImage filtered = paint.ImageFilter.Process(localImg);
                byte[] fPx = filtered.RgbaPixels;
                int fw = Math.Min(rw, filtered.Width), fh = Math.Min(rh, filtered.Height);
                for (int ry = 0; ry < fh; ry++)
                {
                    int py = y0 + ry;
                    for (int rx = 0; rx < fw; rx++)
                    {
                        int px = x0 + rx;
                        float cm = clipMask is not null ? clipMask[(py * bufW) + px] / 255f : 1f;
                        if (cm <= 0f) continue;
                        int si = ((ry * filtered.Width) + rx) * 4;
                        byte fa = (byte)Math.Clamp(MathF.Round(fPx[si + 3] * cm), 0f, 255f);
                        if (fa == 0 && paint.BlendMode == BlendMode.SrcOver) continue;
                        PixelBlender.BlendRgba8888(buffer, ((py * bufW) + px) * 4, new Color(fPx[si], fPx[si + 1], fPx[si + 2], fa), paint.BlendMode, paint.Blender);
                    }
                }
                return;
            }

            // 4. 著色與混合至目標緩衝區（Shader / ColorFilter 像素計算重於 4096 即平行；純色 SIMD 於 16384 平行）
            int shadeParallelThreshold = (paint.Shader is not null || paint.ColorFilter is not null || paint.ColorSpace?.IsLinear == true)
                ? 4096
                : 16384;
            if (EnableMultiThreading && covLen >= shadeParallelThreshold && paint.Blender is null)
            {
                ShadeRowsParallel(buffer, bufW, x0, y0, rw, rh, covMap, paint, opacity, clipMask, invCtm);
            }
            else
            {
                ShadePixels(buffer, bufW, bufH, x0, y0, rw, rh, x0, y0, covMap, paint, opacity, paint.BlendMode, paint.Blender, paint.ColorSpace, bufW, clipMask, invCtm);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(covMap);
        }
    }

    /// <summary>光柵化路徑覆蓋率至全畫布 Alpha 遮罩（用於 <see cref="ClipOperation"/> 任意路徑／圓角抗鋸齒裁切）。</summary>
    public static void RasterizeClipMask(
        byte[] mask,
        int bufW,
        int bufH,
        VectorPath path,
        in Transform2D ctm,
        ClipOperation op,
        bool antialias)
    {
        if (mask.Length < bufW * bufH) return;
        VectorPath transformed = ctm.IsIdentity ? path : path.Transformed(in ctm);
        RasterizeClipMaskPrepared(mask, bufW, bufH, transformed, op, antialias);
    }

    /// <summary>光柵化透視變換路徑覆蓋率至全畫布 Alpha 遮罩。</summary>
    public static void RasterizeClipMask(
        byte[] mask,
        int bufW,
        int bufH,
        VectorPath path,
        in Matrix3x3 ctm,
        ClipOperation op,
        bool antialias)
    {
        if (mask.Length < bufW * bufH) return;
        VectorPath transformed = ctm.IsIdentity ? path : path.Transformed(in ctm);
        RasterizeClipMaskPrepared(mask, bufW, bufH, transformed, op, antialias);
    }

    private static void RasterizeClipMaskPrepared(
        byte[] mask,
        int bufW,
        int bufH,
        VectorPath transformed,
        ClipOperation op,
        bool antialias)
    {
        List<Edge> edges = ExtractEdges(transformed);
        bool isInverse = transformed.FillType is PathFillType.InverseWinding or PathFillType.InverseEvenOdd;
        bool isEvenOdd = transformed.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd;
        int sub = antialias ? 8 : 1;

        int count = bufW * bufH;
        float[] cov = ArrayPool<float>.Shared.Rent(count);
        try
        {
            if (EnableMultiThreading && count >= 4096)
            {
                ComputeCoverageBandParallel(bufW, bufH, 0, 0, sub, isEvenOdd, isInverse, edges, cov);
            }
            else
            {
                ComputeCoverageBand(0, bufH, 0, 0, bufW, sub, isEvenOdd, isInverse, edges, cov);
            }

            for (int i = 0; i < count; i++)
            {
                float c = Math.Clamp(cov[i], 0f, 1f);
                float cur = mask[i] / 255f;
                float next = op == ClipOperation.Difference ? cur * (1f - c) : cur * c;
                mask[i] = (byte)Math.Clamp(MathF.Round(next * 255f), 0f, 255f);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(cov);
        }
    }

    internal static List<Edge> ExtractEdges(VectorPath path) =>
        ExtractEdges(path, out _);

    internal static List<Edge> ExtractEdges(VectorPath path, out RectF tightBounds)
    {
        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> contours = t_flatContours ??= new List<(int, int, bool)>(16);
        path.FlattenInto(0.25f, flatPts, contours);

        List<Edge> edges = t_edgeScratch ??= new List<Edge>(128);
        edges.Clear();
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        bool anyPt = false;
        for (int c = 0; c < contours.Count; c++)
        {
            (int start, int count, _) = contours[c];
            if (count < 2) continue;
            for (int i = 0; i < count; i++)
            {
                PointF p = flatPts[start + i];
                anyPt = true;
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            for (int i = 0; i + 1 < count; i++)
            {
                PointF p0 = flatPts[start + i];
                PointF p1 = flatPts[start + i + 1];
                AddPreparedEdge(edges, p0.X, p0.Y, p1.X, p1.Y);
            }
            // 填充路徑一律自動閉合最後一點回起點
            PointF last = flatPts[start + count - 1], first = flatPts[start];
            AddPreparedEdge(edges, last.X, last.Y, first.X, first.Y);
        }
        edges.Sort(static (a, b) => a.YMin.CompareTo(b.YMin));
        tightBounds = anyPt ? new RectF(minX, minY, maxX - minX, maxY - minY) : RectF.Empty;
        return edges;
    }

    private static void AddPreparedEdge(List<Edge> edges, float x0, float y0, float x1, float y1)
    {
        float dy = y1 - y0;
        if (MathF.Abs(dy) <= 1e-5f) return;
        bool downward = dy > 0f;
        float yMin = downward ? y0 : y1;
        float yMax = downward ? y1 : y0;
        float xAtYMin = downward ? x0 : x1;
        float invSlope = (x1 - x0) / dy;
        edges.Add(new Edge(yMin, yMax, xAtYMin, invSlope, downward ? 1 : -1));
    }

    private static void ComputeCoverageBandParallel(
        int rw, int rh, int x0, int y0, int subScanlines, bool isEvenOdd, bool isInverse, List<Edge> edges, float[] covMap)
    {
        int workerCount = Math.Min(rh, Environment.ProcessorCount * 2);
        int bandRows = Math.Max(1, (rh + workerCount - 1) / workerCount);
        int numBands = (rh + bandRows - 1) / bandRows;
        Parallel.For(0, numBands, b =>
        {
            int ry0 = b * bandRows;
            int ry1 = Math.Min(rh, ry0 + bandRows);
            ComputeCoverageBand(ry0, ry1, x0, y0, rw, subScanlines, isEvenOdd, isInverse, edges, covMap);
        });
    }

    private static void ShadeRowsParallel(
        byte[] buffer, int bufW, int x0, int y0, int rw, int rh, float[] covMap, Paint paint, float opacity, byte[]? clipMask, Matrix3x3? invCtm = null)
    {
        int workerCount = Math.Min(rh, Environment.ProcessorCount * 2);
        int bandRows = Math.Max(1, (rh + workerCount - 1) / workerCount);
        int numBands = (rh + bandRows - 1) / bandRows;
        Parallel.For(0, numBands, b =>
        {
            int ry0 = b * bandRows;
            int ry1 = Math.Min(rh, ry0 + bandRows);
            for (int ry = ry0; ry < ry1; ry++)
                ShadeRow(buffer, bufW, x0, y0, x0, y0, ry, rw, covMap, paint, opacity, paint.BlendMode, paint.Blender, clipMask, invCtm);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ComputeCoverageBand(
        int ryStart, int ryEnd, int x0, int y0, int rw, int subScanlines, bool isEvenOdd, bool isInverse, List<Edge> edges, float[] covMap)
    {
        ReadOnlySpan<Edge> edgeSpan = CollectionsMarshal.AsSpan(edges);
        int edgeCount = edgeSpan.Length;
        if (edgeCount == 0)
        {
            Span<float> bandDst = covMap.AsSpan(ryStart * rw, (ryEnd - ryStart) * rw);
            if (isInverse) bandDst.Fill(1f);
            else bandDst.Clear();
            return;
        }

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

        Crossing[] crossings = ArrayPool<Crossing>.Shared.Rent(Math.Max(64, edgeCount));
        try
        {
            float invSub = 1f / subScanlines;
            int firstActive = 0;
            ref float covBase = ref MemoryMarshal.GetArrayDataReference(covMap);
            ref float rowCovRef = ref MemoryMarshal.GetReference(rowCov);
            ref float deltaRef = ref MemoryMarshal.GetReference(spanDelta);

            for (int ry = ryStart; ry < ryEnd; ry++)
            {
                float baseY = y0 + ry;
                int dstRow = ry * rw;
                if (baseY + 1f <= minEdgeY || baseY >= maxEdgeY)
                {
                    Span<float> dstSpan = covMap.AsSpan(dstRow, rw);
                    if (isInverse) dstSpan.Fill(1f);
                    else dstSpan.Clear();
                    continue;
                }

                while (firstActive < edgeCount && edgeSpan[firstActive].YMax <= baseY) firstActive++;

                rowCov.Clear();
                spanDelta.Clear();
                bool anySpan = false;
                for (int s = 0; s < subScanlines; s++)
                {
                    float sy = baseY + ((s + 0.5f) * invSub);
                    int crossCount = CollectCrossings(edgeSpan, firstActive, sy, ref crossings);
                    if (crossCount >= 2)
                    {
                        anySpan = true;
                        SortCrossings(crossings, crossCount);
                        AccumulateScanlineDelta(crossings, crossCount, x0, rw, invSub, isEvenOdd, rowCov, spanDelta);
                    }
                }

                if (!anySpan)
                {
                    Span<float> dstSpan = covMap.AsSpan(dstRow, rw);
                    if (isInverse) dstSpan.Fill(1f);
                    else dstSpan.Clear();
                    continue;
                }

                float run = 0f;
                ref float dstPtr = ref Unsafe.Add(ref covBase, dstRow);
                if (!isInverse)
                {
                    for (int rx = 0; rx < rw; rx++)
                    {
                        run += Unsafe.Add(ref deltaRef, rx);
                        float c = Unsafe.Add(ref rowCovRef, rx) + run;
                        Unsafe.Add(ref dstPtr, rx) = c <= 0f ? 0f : (c >= 1f ? 1f : c);
                    }
                }
                else
                {
                    for (int rx = 0; rx < rw; rx++)
                    {
                        run += Unsafe.Add(ref deltaRef, rx);
                        float c = Unsafe.Add(ref rowCovRef, rx) + run;
                        c = c <= 0f ? 0f : (c >= 1f ? 1f : c);
                        Unsafe.Add(ref dstPtr, rx) = 1f - c;
                    }
                }
            }
        }
        finally
        {
            if (rentedRowCov is not null) ArrayPool<float>.Shared.Return(rentedRowCov);
            if (rentedDelta is not null) ArrayPool<float>.Shared.Return(rentedDelta);
            ArrayPool<Crossing>.Shared.Return(crossings);
        }
    }

    private static void ShadePixels(
        byte[] buffer, int dstStridePx, int dstH,
        int x0, int y0, int rw, int rh, int covOriginX, int covOriginY,
        float[] covMap, Paint paint, float opacity, BlendMode blendMode, IBlender? blender, ColorSpace? cs, int maskStridePx, byte[]? clipMask, Matrix3x3? invCtm = null)
    {
        _ = dstH; _ = cs; _ = maskStridePx;
        for (int ry = 0; ry < rh; ry++)
        {
            ShadeRow(buffer, dstStridePx, x0, y0, covOriginX, covOriginY, ry, rw, covMap, paint, opacity, blendMode, blender, clipMask, invCtm);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ShadeRow(
        byte[] buffer, int bufW, int x0, int y0, int sampleOriginX, int sampleOriginY, int ry, int rw,
        float[] covMap, Paint paint, float opacity, BlendMode blendMode, IBlender? blender, byte[]? clipMask, Matrix3x3? invCtm = null)
    {
        int py = y0 + ry;
        int covRow = ry * rw;
        int dstRow = py * bufW * 4;
        bool linearBlend = paint.ColorSpace?.IsLinear == true;
        bool needsGamutConvert = paint.ColorSpace is not null && paint.ColorSpace.Kind is not (ColorSpaceKind.Srgb or ColorSpaceKind.LinearSrgb);

        bool fastSolidSpan = paint.Shader is null && paint.ColorFilter is null && paint.Blender is null &&
                             paint.ColorF is null && !linearBlend && !needsGamutConvert && clipMask is null && PixelBlender.SupportsFastSolidSpan(blendMode);
        if (fastSolidSpan)
        {
            Color baseCol = paint.Color;
            Color solidOpacityColor = opacity >= 0.999f ? baseCol : baseCol.ScaleAlpha(opacity);
            if (solidOpacityColor.A == 0 && blendMode is BlendMode.SrcOver or BlendMode.Dst) return;

            if (blendMode == BlendMode.SrcOver)
            {
                ShadeSolidSrcOverRow(buffer, dstRow, x0, rw, covMap, covRow, baseCol, solidOpacityColor, baseCol.A * opacity);
                return;
            }

            ref float covPtr = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(covMap), covRow);
            int rx = 0;
            while (rx < rw)
            {
                float cov = Unsafe.Add(ref covPtr, rx);
                if (cov <= 0.002f) { rx++; continue; }
                if (cov >= 0.998f)
                {
                    int spanStart = rx;
                    rx++;
                    while (rx < rw && Unsafe.Add(ref covPtr, rx) >= 0.998f) rx++;
                    PixelBlender.BlendSolidSpan(buffer, dstRow, x0 + spanStart, x0 + rx, solidOpacityColor, blendMode);
                    continue;
                }
                Color c = baseCol.ScaleAlpha(cov * opacity);
                if (c.A > 0)
                {
                    PixelBlender.BlendRgba8888(buffer, dstRow + ((x0 + rx) << 2), c, blendMode);
                }
                rx++;
            }
            return;
        }

        ColorF baseColor = paint.ColorF ?? ColorF.FromColor(paint.Color);
        for (int rx = 0; rx < rw; rx++)
        {
            float cov = covMap[covRow + rx];
            if (cov <= 0.002f) continue;

            int px = x0 + rx;
            if (clipMask is not null)
            {
                cov *= clipMask[(py * bufW) + px] / 255f;
                if (cov <= 0.002f) continue;
            }

            float sx = sampleOriginX + rx + 0.5f;
            float sy = sampleOriginY + ry + 0.5f;
            if (invCtm is { } invM && paint.Shader is not null)
            {
                PointF localPt = invM.TransformPoint(new PointF(sx, sy));
                sx = localPt.X;
                sy = localPt.Y;
            }
            ColorF srcF = paint.Shader is not null
                ? paint.Shader.Sample(sx, sy)
                : baseColor;

            if (needsGamutConvert)
            {
                srcF = paint.ColorSpace!.Convert(srcF, ColorSpace.Srgb);
            }

            if (paint.ColorFilter is not null)
            {
                srcF = paint.ColorFilter.Apply(srcF);
            }

            srcF = srcF with { A = Math.Clamp(srcF.A * cov * opacity, 0f, 1f) };
            if (srcF.A <= 0.002f && blendMode == BlendMode.SrcOver) continue;

            int di = dstRow + (px * 4);
            if (linearBlend && blender is null)
            {
                var dstF = new ColorF(buffer[di] / 255f, buffer[di + 1] / 255f, buffer[di + 2] / 255f, buffer[di + 3] / 255f);
                Color outC = PixelBlender.Blend(dstF, srcF, blendMode, linearSpace: true).ToColor();
                buffer[di] = outC.R; buffer[di + 1] = outC.G; buffer[di + 2] = outC.B; buffer[di + 3] = outC.A;
            }
            else
            {
                PixelBlender.BlendRgba8888(buffer, di, srcF.ToColor(), blendMode, blender);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShadeSolidSrcOverRow(
        byte[] buffer,
        int rowByteOffset,
        int x0,
        int rw,
        float[] covMap,
        int covRow,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale) =>
        ShadeSolidSrcOverSpan(
            buffer,
            rowByteOffset,
            x0,
            rw,
            ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(covMap), covRow),
            baseColor,
            solidOpacityColor,
            baseAlphaScale);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ShadeSolidSrcOverSpan(
        byte[] buffer,
        int rowByteOffset,
        int x0,
        int rw,
        ref float covRef,
        Color baseColor,
        Color solidOpacityColor,
        float baseAlphaScale)
    {
        ref byte dstRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buffer), rowByteOffset + (x0 << 2));
        byte sr = baseColor.R, sg = baseColor.G, sb = baseColor.B;

        int rx = 0;
        if (Avx2.IsSupported && Ssse3.IsSupported && rw >= 4)
        {
            Vector128<float> vMinCov = Vector128.Create(0.002f);
            Vector128<float> vFullCov = Vector128.Create(0.998f);
            Vector128<float> vScale = Vector128.Create(baseAlphaScale);
            Vector128<float> vZero = Vector128<float>.Zero;
            Vector128<float> v255f = Vector128.Create(255f);
            Vector128<byte> vAll255 = Vector128.Create((byte)255);
            Vector128<byte> vRepMask = Vector128.Create(
                (byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3);
            Vector256<ushort> vSrc16 = Vector256.Create(
                (ushort)sr, sg, sb, 255, sr, sg, sb, 255,
                sr, sg, sb, 255, sr, sg, sb, 255);
            Vector256<ushort> v255u16 = Vector256.Create((ushort)255);
            Vector256<ushort> v128u16 = Vector256.Create((ushort)128);

            while (rx <= rw - 4)
            {
                Vector128<float> vCov = Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, rx));
                int gtMinMask = Sse.MoveMask(Sse.CompareGreaterThan(vCov, vMinCov));
                if (gtMinMask == 0)
                {
                    rx += 4;
                    continue;
                }

                if (Sse.MoveMask(Sse.CompareGreaterThanOrEqual(vCov, vFullCov)) == 0xF)
                {
                    int spanStart = rx;
                    rx += 4;
                    while (rx <= rw - 4 && Sse.MoveMask(Sse.CompareGreaterThanOrEqual(
                        Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, rx)), vFullCov)) == 0xF)
                    {
                        rx += 4;
                    }
                    while (rx < rw && Unsafe.Add(ref covRef, rx) >= 0.998f) rx++;
                    PixelBlender.BlendSolidSpan(buffer, rowByteOffset, x0 + spanStart, x0 + rx, solidOpacityColor, BlendMode.SrcOver);
                    continue;
                }

                ref byte pxRef = ref Unsafe.Add(ref dstRowRef, rx << 2);
                Vector128<byte> dstBytes = Vector128.LoadUnsafe(ref pxRef);
                if ((Sse2.MoveMask(Sse2.CompareEqual(dstBytes, vAll255)) & 0x8888) == 0x8888)
                {
                    Vector128<float> vScaled = Sse.Min(Sse.Max(Sse.Multiply(vCov, vScale), vZero), v255f);
                    Vector128<int> vSa32 = Sse2.ConvertToVector128Int32(vScaled);
                    Vector128<short> vSa16Packed = Sse2.PackSignedSaturate(vSa32, vSa32);
                    Vector128<byte> vSaBytes = Sse2.PackUnsignedSaturate(vSa16Packed, Vector128<short>.Zero);
                    Vector128<byte> vSaRep = Ssse3.Shuffle(vSaBytes, vRepMask);
                    Vector256<ushort> vSa16 = Avx2.ConvertToVector256Int16(vSaRep).AsUInt16();
                    Vector256<ushort> vInv16 = Avx2.Subtract(v255u16, vSa16);
                    Vector256<ushort> vDst16 = Avx2.ConvertToVector256Int16(dstBytes).AsUInt16();
                    Vector256<ushort> prod = Avx2.Add(
                        Avx2.Add(Avx2.MultiplyLow(vSrc16, vSa16), Avx2.MultiplyLow(vDst16, vInv16)),
                        v128u16);
                    Vector256<ushort> res16 = Avx2.ShiftRightLogical(Avx2.Add(prod, Avx2.ShiftRightLogical(prod, 8)), 8);
                    Vector128<byte> packed = Sse2.PackUnsignedSaturate(res16.GetLower().AsInt16(), res16.GetUpper().AsInt16());
                    packed.StoreUnsafe(ref pxRef);
                    rx += 4;
                    continue;
                }

                Vector128<byte> alphaOnlyMask = Vector128.Create(0xFF000000u).AsByte();
                if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(dstBytes, alphaOnlyMask), Vector128<byte>.Zero)) == 0xFFFF)
                {
                    Vector128<float> vScaled = Sse.Min(Sse.Max(Sse.Multiply(vCov, vScale), vZero), v255f);
                    Vector128<int> vSa32 = Sse2.ConvertToVector128Int32(vScaled);
                    Vector128<int> vNonZero = Sse2.CompareGreaterThan(vSa32, Vector128<int>.Zero);
                    Vector128<int> vRgb = Vector128.Create((int)(sr | ((uint)sg << 8) | ((uint)sb << 16)));
                    Vector128<int> vPacked = Sse2.And(Sse2.Or(vRgb, Sse2.ShiftLeftLogical(vSa32, 24)), vNonZero);
                    vPacked.AsByte().StoreUnsafe(ref pxRef);
                    rx += 4;
                    continue;
                }

                for (int k = 0; k < 4; k++, rx++)
                {
                    BlendCoveragePixelScalar(buffer, rowByteOffset, x0 + rx, Unsafe.Add(ref covRef, rx), sr, sg, sb, baseAlphaScale);
                }
            }
        }

        while (rx < rw)
        {
            float cov = Unsafe.Add(ref covRef, rx);
            if (cov <= 0.002f) { rx++; continue; }
            if (cov >= 0.998f)
            {
                int spanStart = rx;
                rx++;
                while (rx < rw && Unsafe.Add(ref covRef, rx) >= 0.998f) rx++;
                PixelBlender.BlendSolidSpan(buffer, rowByteOffset, x0 + spanStart, x0 + rx, solidOpacityColor, BlendMode.SrcOver);
                continue;
            }
            BlendCoveragePixelScalar(buffer, rowByteOffset, x0 + rx, cov, sr, sg, sb, baseAlphaScale);
            rx++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendCoveragePixelScalar(
        byte[] buffer, int rowByteOffset, int px, float cov, byte sr, byte sg, byte sb, float baseAlphaScale)
    {
        if (cov <= 0.002f) return;
        int sa = (int)((cov * baseAlphaScale) + 0.5f);
        if (sa <= 0) return;
        if (sa > 255) sa = 255;

        int di = rowByteOffset + (px << 2);
        if (sa == 255)
        {
            buffer[di] = sr; buffer[di + 1] = sg; buffer[di + 2] = sb; buffer[di + 3] = 255;
            return;
        }
        byte da = buffer[di + 3];
        if (da == 255)
        {
            int inv = 255 - sa;
            int r = (sr * sa) + (buffer[di] * inv) + 128;
            int g = (sg * sa) + (buffer[di + 1] * inv) + 128;
            int b = (sb * sa) + (buffer[di + 2] * inv) + 128;
            buffer[di] = (byte)((r + (r >> 8)) >> 8);
            buffer[di + 1] = (byte)((g + (g >> 8)) >> 8);
            buffer[di + 2] = (byte)((b + (b >> 8)) >> 8);
            return;
        }
        if (da == 0)
        {
            buffer[di] = sr; buffer[di + 1] = sg; buffer[di + 2] = sb; buffer[di + 3] = (byte)sa;
            return;
        }
        SoftwareGraphicsRasterizer.BlendPixel(buffer, di, new Color(sr, sg, sb, (byte)sa));
    }

    private static int CollectCrossings(ReadOnlySpan<Edge> edges, int startIdx, float sy, ref Crossing[] crossings)
    {
        int count = 0;
        for (int i = startIdx; i < edges.Length; i++)
        {
            Edge e = edges[i];
            if (e.YMin > sy) break;
            if (sy >= e.YMax) continue;

            float ix = e.XAtYMin + ((sy - e.YMin) * e.InvSlope);
            if (count >= crossings.Length)
            {
                Crossing[] expanded = ArrayPool<Crossing>.Shared.Rent(crossings.Length * 2);
                crossings.AsSpan(0, count).CopyTo(expanded);
                ArrayPool<Crossing>.Shared.Return(crossings);
                crossings = expanded;
            }
            crossings[count++] = new Crossing(ix, e.Dir);
        }
        return count;
    }

    private static void SortCrossings(Crossing[] crossings, int count)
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
    private static void AccumulateScanlineDelta(
        Crossing[] crossings, int count, int minX, int width, float weight, bool evenOdd, Span<float> rowCov, Span<float> spanDelta)
    {
        if (evenOdd)
        {
            for (int i = 0; i + 1 < count; i += 2)
            {
                FillHorizontalSpanDelta(crossings[i].X, crossings[i + 1].X, minX, width, weight, rowCov, spanDelta);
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
            else if (prev != 0 && winding == 0) FillHorizontalSpanDelta(spanStart, crossings[i].X, minX, width, weight, rowCov, spanDelta);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillHorizontalSpanDelta(float x0, float x1, int minX, int width, float weight, Span<float> rowCov, Span<float> spanDelta)
    {
        float localStart = MathF.Max(0f, x0 - minX);
        float localEnd = MathF.Min(width, x1 - minX);
        if (localEnd <= localStart) return;

        int px0 = (int)localStart;
        if (px0 >= width) px0 = width - 1;
        float endAdj = localEnd - 1e-5f;
        int px1 = endAdj <= 0f ? 0 : (int)endAdj;
        if (px1 >= width) px1 = width - 1;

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

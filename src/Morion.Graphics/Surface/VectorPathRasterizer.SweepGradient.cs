using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    /// <summary>
    /// 零二維覆蓋率緩衝 + AVX-512F / AVX2 快速有理多項式 <c>atan2</c> + 預編譯 256-entry 顏色 LUT 掃描線扇形漸層光柵化。
    /// 對不透明且全覆蓋之像素區塊直接執行 <c>uint</c> 寫入，跳過讀取與浮點混合。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryRasterizeSweepGradientDirect(
        byte[] buffer,
        int bufW,
        int x0,
        int y0,
        int rw,
        int rh,
        int subScanlines,
        bool isEvenOdd,
        List<Edge> edges,
        SweepGradientShader shader,
        float opacity,
        BlendMode blendMode)
    {
        if (edges.Count == 0 || opacity <= 0.001f || blendMode is not (BlendMode.SrcOver or BlendMode.Src))
            return false;

        uint[] packedLut = shader.PackedLut;
        bool allOpaqueLut = shader.AllOpaqueLut;

        if (EnableMultiThreading && rh >= 128 && rw * rh >= 65536)
        {
            RasterizeSweepGradientDirectParallel(
                buffer, bufW, x0, y0, rw, rh, subScanlines, isEvenOdd,
                edges, shader, packedLut, allOpaqueLut, opacity, blendMode);
            return true;
        }

        RasterizeSweepGradientBand(
            buffer, bufW, x0, y0, rw, 0, rh, subScanlines, isEvenOdd,
            edges, shader, packedLut, allOpaqueLut, opacity, blendMode);
        return true;
    }

    private static void RasterizeSweepGradientDirectParallel(
        byte[] buffer,
        int bufW,
        int x0,
        int y0,
        int rw,
        int rh,
        int subScanlines,
        bool isEvenOdd,
        List<Edge> edges,
        SweepGradientShader shader,
        uint[] packedLut,
        bool allOpaqueLut,
        float opacity,
        BlendMode blendMode)
    {
        int workers = Math.Min(rh, MorionExecutionOptions.ResolveHalfCoreWorkerCount());
        int bandRows = (rh + workers - 1) / workers;
        int numBands = (rh + bandRows - 1) / bandRows;
        Parallel.For(0, numBands, b =>
        {
            int ry0 = b * bandRows;
            int ry1 = Math.Min(rh, ry0 + bandRows);
            RasterizeSweepGradientBand(
                buffer, bufW, x0, y0, rw, ry0, ry1, subScanlines, isEvenOdd,
                edges, shader, packedLut, allOpaqueLut, opacity, blendMode);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeSweepGradientBand(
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
        SweepGradientShader shader,
        uint[] packedLut,
        bool allOpaqueLut,
        float opacity,
        BlendMode blendMode)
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

        Crossing[] crossings = ArrayPool<Crossing>.Shared.Rent(Math.Max(64, edgeCount));
        try
        {
            float invSub = 1f / subScanlines;
            int firstActive = 0;
            int rowStrideBytes = bufW * 4;
            ref float rowCovRef = ref MemoryMarshal.GetReference(rowCov);
            ref float deltaRef = ref MemoryMarshal.GetReference(spanDelta);

            Transform2D invMat = shader.HasNonIdentityMatrix ? shader.InverseMatrix : Transform2D.Identity;
            float cx = shader.Center.X;
            float cy = shader.Center.Y;
            float startRad = shader.StartRad;
            float invSpanRad = shader.InvSpanRad;
            TileMode tileMode = shader.TileMode;

            for (int ry = ryStart; ry < ryEnd; ry++)
            {
                float baseY = y0 + ry;
                if (baseY + 1f <= minEdgeY || baseY >= maxEdgeY) continue;

                while (firstActive < edgeCount && edgeSpan[firstActive].YMax <= baseY) firstActive++;

                int minDirty = rw;
                int maxDirty = -1;
                for (int s = 0; s < subScanlines; s++)
                {
                    float sy = baseY + ((s + 0.5f) * invSub);
                    int crossCount = CollectCrossings(edgeSpan, firstActive, sy, ref crossings);
                    if (crossCount >= 2)
                    {
                        SortCrossings(crossings, crossCount);
                        AccumulateScanlineDeltaDirty(
                            crossings, crossCount, x0, rw, invSub, isEvenOdd, rowCov, spanDelta, ref minDirty, ref maxDirty);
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
                ShadeSweepGradientSpan(
                    buffer,
                    (y0 + ry) * rowStrideBytes,
                    x0 + minDirty,
                    y0 + ry,
                    dirtyWidth,
                    ref Unsafe.Add(ref rowCovRef, minDirty),
                    packedLut,
                    allOpaqueLut,
                    in invMat,
                    cx,
                    cy,
                    startRad,
                    invSpanRad,
                    tileMode,
                    opacity,
                    blendMode);

                rowCov.Slice(minDirty, dirtyWidth).Clear();
                spanDelta.Slice(minDirty, Math.Min(rw + 1 - minDirty, dirtyWidth + 1)).Clear();
            }
        }
        finally
        {
            if (rentedRowCov is not null) ArrayPool<float>.Shared.Return(rentedRowCov);
            if (rentedDelta is not null) ArrayPool<float>.Shared.Return(rentedDelta);
            ArrayPool<Crossing>.Shared.Return(crossings);
        }
    }

    /// <summary>AVX-512F 快速有理多項式 <c>atan2(y, x)</c> 近似（採用 <c>Reciprocal14</c> 避免除法延遲，最大誤差 &lt; 3e-4 rad）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<float> FastAtan2Avx512(Vector512<float> y, Vector512<float> x)
    {
        Vector512<float> vAbsMask = Vector512.Create(0x7FFF_FFFF).AsSingle();
        Vector512<float> vSignMask = Vector512.Create(unchecked((int)0x8000_0000)).AsSingle();
        Vector512<float> vZero = Vector512<float>.Zero;
        Vector512<float> vPi = Vector512.Create(MathF.PI);
        Vector512<float> vHalfPi = Vector512.Create(MathF.PI * 0.5f);
        Vector512<float> vEps = Vector512.Create(1e-30f);

        Vector512<float> ax = Vector512.BitwiseAnd(x, vAbsMask);
        Vector512<float> ay = Vector512.BitwiseAnd(y, vAbsMask);
        Vector512<float> swap = Vector512.GreaterThan(ay, ax);
        Vector512<float> num = Avx512F.Min(ax, ay);
        Vector512<float> den = Avx512F.Max(Avx512F.Max(ax, ay), vEps);
        Vector512<float> t = Avx512F.Multiply(num, Avx512F.Reciprocal14(den));
        Vector512<float> t2 = Avx512F.Multiply(t, t);

        Vector512<float> p = Vector512.Create(-0.0464964749f);
        p = Avx512F.FusedMultiplyAdd(p, t2, Vector512.Create(0.15931422f));
        p = Avx512F.FusedMultiplyAdd(p, t2, Vector512.Create(-0.327622764f));
        p = Avx512F.FusedMultiplyAdd(Avx512F.Multiply(p, t2), t, t);

        Vector512<float> oct = Vector512.ConditionalSelect(swap, Avx512F.Subtract(vHalfPi, p), p);
        Vector512<float> xNeg = Vector512.LessThan(x, vZero);
        Vector512<float> quad = Vector512.ConditionalSelect(xNeg, Avx512F.Subtract(vPi, oct), oct);
        return Vector512.BitwiseOr(quad, Vector512.BitwiseAnd(y, vSignMask));
    }

    /// <summary>AVX2 快速有理多項式 <c>atan2(y, x)</c> 近似（最大誤差 &lt; 3e-4 rad）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> FastAtan2Avx2(Vector256<float> y, Vector256<float> x)
    {
        Vector256<float> vAbsMask = Vector256.Create(0x7FFF_FFFF).AsSingle();
        Vector256<float> vSignMask = Vector256.Create(unchecked((int)0x8000_0000)).AsSingle();
        Vector256<float> vZero = Vector256<float>.Zero;
        Vector256<float> vPi = Vector256.Create(MathF.PI);
        Vector256<float> vHalfPi = Vector256.Create(MathF.PI * 0.5f);
        Vector256<float> vEps = Vector256.Create(1e-30f);

        Vector256<float> ax = Avx.And(x, vAbsMask);
        Vector256<float> ay = Avx.And(y, vAbsMask);
        Vector256<float> swap = Avx.CompareGreaterThan(ay, ax);
        Vector256<float> num = Avx.Min(ax, ay);
        Vector256<float> den = Avx.Max(Avx.Max(ax, ay), vEps);
        Vector256<float> t = Avx512F.VL.IsSupported
            ? Avx.Multiply(num, Avx512F.VL.Reciprocal14(den))
            : Avx.Divide(num, den);
        Vector256<float> t2 = Avx.Multiply(t, t);

        Vector256<float> p = Vector256.Create(-0.0464964749f);
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(p, t2, Vector256.Create(0.15931422f))
            : Avx.Add(Avx.Multiply(p, t2), Vector256.Create(0.15931422f));
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(p, t2, Vector256.Create(-0.327622764f))
            : Avx.Add(Avx.Multiply(p, t2), Vector256.Create(-0.327622764f));
        p = Fma.IsSupported
            ? Fma.MultiplyAdd(Avx.Multiply(p, t2), t, t)
            : Avx.Add(Avx.Multiply(Avx.Multiply(p, t2), t), t);

        Vector256<float> oct = Avx.BlendVariable(p, Avx.Subtract(vHalfPi, p), swap);
        Vector256<float> xNeg = Avx.CompareLessThan(x, vZero);
        Vector256<float> quad = Avx.BlendVariable(oct, Avx.Subtract(vPi, oct), xNeg);
        Vector256<float> ySign = Avx.And(y, vSignMask);
        return Avx.Or(quad, ySign);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ShadeSweepGradientSpan(
        byte[] buffer,
        int rowByteOffset,
        int xStart,
        int py,
        int count,
        ref float covRef,
        uint[] packedLut,
        bool allOpaqueLut,
        in Transform2D invMat,
        float cx,
        float cy,
        float startRad,
        float invSpanRad,
        TileMode tileMode,
        float opacity,
        BlendMode blendMode)
    {
        float fy = py + 0.5f;
        float fx0 = xStart + 0.5f;
        float lx = (invMat.M11 * fx0) + (invMat.M21 * fy) + invMat.Tx - cx;
        float ly = (invMat.M12 * fx0) + (invMat.M22 * fy) + invMat.Ty - cy;
        float stepX = invMat.M11;
        float stepY = invMat.M12;

        bool fastDefaultClamp = tileMode == TileMode.Clamp && MathF.Abs(startRad) < 1e-6f;
        bool canDirectOpaque = allOpaqueLut && opacity >= 0.999f && tileMode != TileMode.Decal;
        float invSpan255 = invSpanRad * 255f;

        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(packedLut);
        Span<int> idxBuf = stackalloc int[16];
        ref int idxRef = ref MemoryMarshal.GetReference(idxBuf);
        int i = 0;

        if (Avx512F.IsSupported && count >= 16)
        {
            Vector512<float> vOff = Vector512.Create(
                0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f,
                8f, 9f, 10f, 11f, 12f, 13f, 14f, 15f);
            Vector512<float> vStep16X = Vector512.Create(stepX * 16f);
            Vector512<float> vStep16Y = Vector512.Create(stepY * 16f);
            Vector512<float> vLx = Avx512F.Add(Vector512.Create(lx), Avx512F.Multiply(vOff, Vector512.Create(stepX)));
            Vector512<float> vLy = Avx512F.Add(Vector512.Create(ly), Avx512F.Multiply(vOff, Vector512.Create(stepY)));
            Vector512<float> vStartRad = Vector512.Create(startRad);
            Vector512<float> vTwoPi = Vector512.Create(2f * MathF.PI);
            Vector512<float> vInvTwoPi = Vector512.Create(1f / (2f * MathF.PI));
            Vector512<float> vInvSpan = Vector512.Create(invSpanRad);
            Vector512<float> vInvSpan255 = Vector512.Create(invSpan255);
            Vector512<float> vZero = Vector512<float>.Zero;
            Vector512<float> vOne = Vector512.Create(1f);
            Vector512<float> vTwo = Vector512.Create(2f);
            Vector512<float> vHalf = Vector512.Create(0.5f);
            Vector512<float> v255 = Vector512.Create(255f);
            Vector512<float> vMinCov = Vector512.Create(0.002f);
            Vector512<float> vFullCov = Vector512.Create(0.998f);
            Vector512<int> vZeroI = Vector512<int>.Zero;
            Vector512<int> vMaskFF = Vector512.Create(0xFF);
            Vector256<float> vZero256 = Vector256<float>.Zero;
            Vector256<float> vOne256 = Vector256.Create(1f);
            Vector256<float> v255_256 = Vector256.Create(255f);
            Vector256<float> vInv255_256 = Vector256.Create(1f / 255f);
            Vector256<float> vOp256 = Vector256.Create(opacity);
            Vector256<int> vMaskFF256 = Vector256.Create(0xFF);
            Vector256<int> vAlphaMask256 = Vector256.Create(unchecked((int)0xFF000000));

            int lim16 = count - 15;
            for (; i < lim16; i += 16, vLx = Avx512F.Add(vLx, vStep16X), vLy = Avx512F.Add(vLy, vStep16Y))
            {
                Vector512<float> cov = Vector512.LoadUnsafe(ref Unsafe.Add(ref covRef, i));
                if (Vector512.LessThanOrEqualAll(cov, vMinCov)) continue;

                Vector512<float> ang = FastAtan2Avx512(vLy, vLx);
                Vector512<int> idx;
                Vector512<float> valid = Vector512.Create(-1).AsSingle();

                if (fastDefaultClamp)
                {
                    ang = Vector512.ConditionalSelect(Vector512.LessThan(ang, vZero), Avx512F.Add(ang, vTwoPi), ang);
                    idx = Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(ang, vInvSpan255)), vZeroI), vMaskFF);
                }
                else
                {
                    ang = Avx512F.Subtract(ang, vStartRad);
                    Vector512<float> turns = Vector512.Floor(Avx512F.Multiply(ang, vInvTwoPi));
                    ang = Avx512F.Subtract(ang, Avx512F.Multiply(turns, vTwoPi));
                    Vector512<float> t = Avx512F.Multiply(ang, vInvSpan);
                    switch (tileMode)
                    {
                        case TileMode.Clamp:
                            t = Avx512F.Min(Avx512F.Max(t, vZero), vOne);
                            break;
                        case TileMode.Repeat:
                            t = Avx512F.Subtract(t, Vector512.Floor(t));
                            break;
                        case TileMode.Mirror:
                            Vector512<float> m = Avx512F.Subtract(t, Avx512F.Multiply(Vector512.Floor(Avx512F.Multiply(t, vHalf)), vTwo));
                            t = Vector512.ConditionalSelect(Vector512.GreaterThan(m, vOne), Avx512F.Subtract(vTwo, m), m);
                            break;
                        case TileMode.Decal:
                            valid = Vector512.BitwiseAnd(
                                Vector512.GreaterThanOrEqual(t, vZero),
                                Vector512.LessThanOrEqual(t, vOne));
                            t = Avx512F.Min(Avx512F.Max(t, vZero), vOne);
                            break;
                    }
                    idx = Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(t, v255)), vZeroI), vMaskFF);
                }

                idx.StoreUnsafe(ref idxRef);
                int di = rowByteOffset + ((xStart + i) << 2);
                ref uint dstU = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, di));

                if (canDirectOpaque && Vector512.GreaterThanOrEqualAll(cov, vFullCov))
                {
                    dstU = Unsafe.Add(ref lutRef, idxRef);
                    Unsafe.Add(ref dstU, 1) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1));
                    Unsafe.Add(ref dstU, 2) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2));
                    Unsafe.Add(ref dstU, 3) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3));
                    Unsafe.Add(ref dstU, 4) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 4));
                    Unsafe.Add(ref dstU, 5) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 5));
                    Unsafe.Add(ref dstU, 6) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 6));
                    Unsafe.Add(ref dstU, 7) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 7));
                    Unsafe.Add(ref dstU, 8) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 8));
                    Unsafe.Add(ref dstU, 9) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 9));
                    Unsafe.Add(ref dstU, 10) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 10));
                    Unsafe.Add(ref dstU, 11) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 11));
                    Unsafe.Add(ref dstU, 12) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 12));
                    Unsafe.Add(ref dstU, 13) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 13));
                    Unsafe.Add(ref dstU, 14) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 14));
                    Unsafe.Add(ref dstU, 15) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 15));
                    continue;
                }

                Blend8PixelsAvx2(
                    buffer, di, ref dstBase, ref lutRef, ref idxRef, ref Unsafe.Add(ref covRef, i),
                    valid.GetLower(), vZero256, vOne256, v255_256, vInv255_256, vOp256, vMaskFF256, vAlphaMask256, blendMode);
                Blend8PixelsAvx2(
                    buffer, di + 32, ref dstBase, ref lutRef, ref Unsafe.Add(ref idxRef, 8), ref Unsafe.Add(ref covRef, i + 8),
                    valid.GetUpper(), vZero256, vOne256, v255_256, vInv255_256, vOp256, vMaskFF256, vAlphaMask256, blendMode);
            }
        }

        if (Avx2.IsSupported && count - i >= 8)
        {
            Vector256<float> vOff = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
            Vector256<float> vStep8X = Vector256.Create(stepX * 8f);
            Vector256<float> vStep8Y = Vector256.Create(stepY * 8f);
            Vector256<float> vLx = Avx.Add(Vector256.Create(lx + (i * stepX)), Avx.Multiply(vOff, Vector256.Create(stepX)));
            Vector256<float> vLy = Avx.Add(Vector256.Create(ly + (i * stepY)), Avx.Multiply(vOff, Vector256.Create(stepY)));
            Vector256<float> vStartRad = Vector256.Create(startRad);
            Vector256<float> vTwoPi = Vector256.Create(2f * MathF.PI);
            Vector256<float> vInvTwoPi = Vector256.Create(1f / (2f * MathF.PI));
            Vector256<float> vInvSpan = Vector256.Create(invSpanRad);
            Vector256<float> vInvSpan255 = Vector256.Create(invSpan255);
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vOne = Vector256.Create(1f);
            Vector256<float> vTwo = Vector256.Create(2f);
            Vector256<float> vHalf = Vector256.Create(0.5f);
            Vector256<float> v255 = Vector256.Create(255f);
            Vector256<float> vInv255 = Vector256.Create(1f / 255f);
            Vector256<float> vOp = Vector256.Create(opacity);
            Vector256<float> vMinCov = Vector256.Create(0.002f);
            Vector256<float> vFullCov = Vector256.Create(0.998f);
            Vector256<int> vMaskFF = Vector256.Create(0xFF);
            Vector256<int> vAlphaMask = Vector256.Create(unchecked((int)0xFF000000));

            int lim8 = count - 7;
            for (; i < lim8; i += 8, vLx = Avx.Add(vLx, vStep8X), vLy = Avx.Add(vLy, vStep8Y))
            {
                Vector256<float> cov = Vector256.LoadUnsafe(ref Unsafe.Add(ref covRef, i));
                if (Avx.MoveMask(Avx.CompareGreaterThan(cov, vMinCov)) == 0) continue;

                Vector256<float> ang = FastAtan2Avx2(vLy, vLx);
                Vector256<float> valid = Vector256.Create(-1).AsSingle();
                Vector256<int> idx;

                if (fastDefaultClamp)
                {
                    ang = Avx.Add(ang, Avx.And(Avx.CompareLessThan(ang, vZero), vTwoPi));
                    idx = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(ang, vInvSpan255)), Vector256<int>.Zero), vMaskFF);
                }
                else
                {
                    ang = Avx.Subtract(ang, vStartRad);
                    Vector256<float> turns = Avx.Floor(Avx.Multiply(ang, vInvTwoPi));
                    ang = Avx.Subtract(ang, Avx.Multiply(turns, vTwoPi));
                    Vector256<float> t = Avx.Multiply(ang, vInvSpan);
                    switch (tileMode)
                    {
                        case TileMode.Clamp:
                            t = Avx.Min(Avx.Max(t, vZero), vOne);
                            break;
                        case TileMode.Repeat:
                            t = Avx.Subtract(t, Avx.Floor(t));
                            break;
                        case TileMode.Mirror:
                            Vector256<float> m = Avx.Subtract(t, Avx.Multiply(Avx.Floor(Avx.Multiply(t, vHalf)), vTwo));
                            t = Avx.BlendVariable(m, Avx.Subtract(vTwo, m), Avx.CompareGreaterThan(m, vOne));
                            break;
                        case TileMode.Decal:
                            valid = Avx.And(Avx.CompareGreaterThanOrEqual(t, vZero), Avx.CompareLessThanOrEqual(t, vOne));
                            t = Avx.Min(Avx.Max(t, vZero), vOne);
                            break;
                    }
                    idx = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(t, v255)), Vector256<int>.Zero), vMaskFF);
                }

                idx.StoreUnsafe(ref idxRef);
                int di = rowByteOffset + ((xStart + i) << 2);
                ref uint dstU = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, di));

                if (canDirectOpaque && Avx.MoveMask(Avx.CompareGreaterThanOrEqual(cov, vFullCov)) == 0xFF)
                {
                    dstU = Unsafe.Add(ref lutRef, idxRef);
                    Unsafe.Add(ref dstU, 1) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1));
                    Unsafe.Add(ref dstU, 2) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2));
                    Unsafe.Add(ref dstU, 3) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3));
                    Unsafe.Add(ref dstU, 4) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 4));
                    Unsafe.Add(ref dstU, 5) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 5));
                    Unsafe.Add(ref dstU, 6) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 6));
                    Unsafe.Add(ref dstU, 7) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 7));
                    continue;
                }

                Blend8PixelsAvx2(
                    buffer, di, ref dstBase, ref lutRef, ref idxRef, ref Unsafe.Add(ref covRef, i),
                    valid, vZero, vOne, v255, vInv255, vOp, vMaskFF, vAlphaMask, blendMode);
            }
        }

        if (!Avx512F.IsSupported && !Avx2.IsSupported && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && count - i >= 4)
        {
            i = ShadeSweepGradientSpanVector128(
                buffer, rowByteOffset, xStart, count, i,
                lx, ly, stepX, stepY, startRad, invSpanRad, invSpan255,
                fastDefaultClamp, canDirectOpaque, tileMode, opacity, blendMode,
                ref covRef, ref dstBase, ref lutRef, ref idxRef);
        }

        // Scalar tail
        float curLx = lx + (i * stepX);
        float curLy = ly + (i * stepY);
        for (; i < count; i++, curLx += stepX, curLy += stepY)
        {
            float cov = Unsafe.Add(ref covRef, i);
            if (cov <= 0.002f) continue;

            float ang = MathF.Atan2(curLy, curLx) - startRad;
            while (ang < 0f) ang += 2f * MathF.PI;
            while (ang >= 2f * MathF.PI) ang -= 2f * MathF.PI;
            float t = ang * invSpanRad;
            bool inRange = true;
            switch (tileMode)
            {
                case TileMode.Clamp: t = Math.Clamp(t, 0f, 1f); break;
                case TileMode.Repeat: t -= MathF.Floor(t); break;
                case TileMode.Mirror:
                    float m = t - (MathF.Floor(t * 0.5f) * 2f);
                    t = m > 1f ? 2f - m : m;
                    break;
                case TileMode.Decal:
                    if (t < 0f || t > 1f) inRange = false;
                    break;
            }
            if (!inRange)
            {
                if (blendMode == BlendMode.Src)
                    PixelBlender.BlendRgba8888(buffer, rowByteOffset + ((xStart + i) << 2), Color.Transparent, blendMode);
                continue;
            }
            int idx = Math.Clamp((int)MathF.Round(t * 255f), 0, 255);
            uint pk = Unsafe.Add(ref lutRef, idx);
            byte a = (byte)Math.Clamp((int)MathF.Round(((pk >> 24) & 0xFFu) * cov * opacity), 0, 255);
            if (a == 0 && blendMode == BlendMode.SrcOver) continue;
            PixelBlender.BlendRgba8888(
                buffer, rowByteOffset + ((xStart + i) << 2),
                new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), a), blendMode);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Blend8PixelsAvx2(
        byte[] buffer,
        int di,
        ref byte dstBase,
        ref uint lutRef,
        ref int idxRef,
        ref float covRef,
        Vector256<float> valid,
        Vector256<float> vZero,
        Vector256<float> vOne,
        Vector256<float> v255,
        Vector256<float> vInv255,
        Vector256<float> vOp,
        Vector256<int> vMaskFF,
        Vector256<int> vAlphaMask,
        BlendMode blendMode)
    {
        Vector256<float> cov = Vector256.LoadUnsafe(ref covRef);
        Vector256<int> srcU = Vector256.Create(
            Unsafe.Add(ref lutRef, idxRef),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 4)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 5)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 6)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 7))).AsInt32();

        Vector256<float> sr = Avx.ConvertToVector256Single(Avx2.And(srcU, vMaskFF));
        Vector256<float> sg = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(srcU, 8), vMaskFF));
        Vector256<float> sb = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(srcU, 16), vMaskFF));
        Vector256<float> sa = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(srcU, 24)), vInv255);
        sa = Avx.And(Avx.Min(Avx.Max(Avx.Multiply(Avx.Multiply(sa, cov), vOp), vZero), vOne), valid);

        ref byte dstPtr = ref Unsafe.Add(ref dstBase, di);
        Vector256<int> dstU = Vector256.LoadUnsafe(ref dstPtr).AsInt32();

        if (blendMode == BlendMode.SrcOver &&
            Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(dstU, vAlphaMask), vAlphaMask).AsByte()) == -1)
        {
            Vector256<float> invSa = Avx.Subtract(vOne, sa);
            Vector256<float> dr = Avx.ConvertToVector256Single(Avx2.And(dstU, vMaskFF));
            Vector256<float> dg = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dstU, 8), vMaskFF));
            Vector256<float> db = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(dstU, 16), vMaskFF));

            Vector256<int> orI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Add(Avx.Multiply(sr, sa), Avx.Multiply(dr, invSa)), vZero), v255));
            Vector256<int> ogI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Add(Avx.Multiply(sg, sa), Avx.Multiply(dg, invSa)), vZero), v255));
            Vector256<int> obI = Avx.ConvertToVector256Int32(Avx.Min(Avx.Max(Avx.Add(Avx.Multiply(sb, sa), Avx.Multiply(db, invSa)), vZero), v255));
            Avx2.Or(Avx2.Or(orI, Avx2.ShiftLeftLogical(ogI, 8)), Avx2.Or(Avx2.ShiftLeftLogical(obI, 16), vAlphaMask))
                .AsByte().StoreUnsafe(ref dstPtr);
        }
        else
        {
            Vector256<int> saB = Avx.ConvertToVector256Int32(Avx.Multiply(sa, v255));
            for (int k = 0; k < 8; k++)
            {
                float ck = Unsafe.Add(ref covRef, k);
                if (ck <= 0.002f) continue;
                int ak = saB.GetElement(k);
                if (ak <= 0 && blendMode == BlendMode.SrcOver) continue;
                uint pk = (uint)srcU.GetElement(k);
                var col = ak <= 0 ? Color.Transparent : new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), (byte)Math.Clamp(ak, 0, 255));
                PixelBlender.BlendRgba8888(buffer, di + (k << 2), col, blendMode);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ShadeSweepGradientSpanVector128(
        byte[] buffer,
        int rowByteOffset,
        int xStart,
        int count,
        int i,
        float lx,
        float ly,
        float stepX,
        float stepY,
        float startRad,
        float invSpanRad,
        float invSpan255,
        bool fastDefaultClamp,
        bool canDirectOpaque,
        TileMode tileMode,
        float opacity,
        BlendMode blendMode,
        ref float covRef,
        ref byte dstBase,
        ref uint lutRef,
        ref int idxRef)
    {
        Vector128<float> vOff = Vector128.Create(0f, 1f, 2f, 3f);
        Vector128<float> vStep4X = Vector128.Create(stepX * 4f);
        Vector128<float> vStep4Y = Vector128.Create(stepY * 4f);
        Vector128<float> vLx = Vector128.Create(lx + (i * stepX)) + (vOff * Vector128.Create(stepX));
        Vector128<float> vLy = Vector128.Create(ly + (i * stepY)) + (vOff * Vector128.Create(stepY));
        Vector128<float> vStartRad = Vector128.Create(startRad);
        Vector128<float> vTwoPi = Vector128.Create(2f * MathF.PI);
        Vector128<float> vInvTwoPi = Vector128.Create(1f / (2f * MathF.PI));
        Vector128<float> vInvSpan = Vector128.Create(invSpanRad);
        Vector128<float> vInvSpan255 = Vector128.Create(invSpan255);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128.Create(1f);
        Vector128<float> vTwo = Vector128.Create(2f);
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<float> vInv255 = Vector128.Create(1f / 255f);
        Vector128<float> vOp = Vector128.Create(opacity);
        Vector128<float> vMinCov = Vector128.Create(0.002f);
        Vector128<float> vFullCov = Vector128.Create(0.998f);
        Vector128<int> vZeroI = Vector128<int>.Zero;
        Vector128<int> vMaskFF = Vector128.Create(0xFF);
        Vector128<int> vAlphaMask = Vector128.Create(unchecked((int)0xFF000000));

        int lim4 = count - 3;
        for (; i < lim4; i += 4, vLx += vStep4X, vLy += vStep4Y)
        {
            Vector128<float> cov = Vector128.LoadUnsafe(ref Unsafe.Add(ref covRef, i));
            if (Vector128.LessThanOrEqualAll(cov, vMinCov)) continue;

            Vector128<float> ang = FastAtan2Vector128(vLy, vLx);
            Vector128<float> valid = Vector128.Create(-1).AsSingle();
            Vector128<int> idx;

            if (fastDefaultClamp)
            {
                ang = Vector128.ConditionalSelect(Vector128.LessThan(ang, vZero), ang + vTwoPi, ang);
                idx = Vector128.Min(Vector128.Max(Vector128.ConvertToInt32(Vector128.Round(ang * vInvSpan255)), vZeroI), vMaskFF);
            }
            else
            {
                ang -= vStartRad;
                Vector128<float> turns = Vector128.Floor(ang * vInvTwoPi);
                ang -= turns * vTwoPi;
                Vector128<float> t = ang * vInvSpan;
                switch (tileMode)
                {
                    case TileMode.Clamp:
                        t = Vector128.Min(Vector128.Max(t, vZero), vOne);
                        break;
                    case TileMode.Repeat:
                        t -= Vector128.Floor(t);
                        break;
                    case TileMode.Mirror:
                        Vector128<float> m = t - (Vector128.Floor(t * vHalf) * vTwo);
                        t = Vector128.ConditionalSelect(Vector128.GreaterThan(m, vOne), vTwo - m, m);
                        break;
                    case TileMode.Decal:
                        valid = Vector128.BitwiseAnd(
                            Vector128.GreaterThanOrEqual(t, vZero),
                            Vector128.LessThanOrEqual(t, vOne));
                        t = Vector128.Min(Vector128.Max(t, vZero), vOne);
                        break;
                }
                idx = Vector128.Min(Vector128.Max(Vector128.ConvertToInt32(Vector128.Round(t * v255)), vZeroI), vMaskFF);
            }

            idx.StoreUnsafe(ref idxRef);
            int di = rowByteOffset + ((xStart + i) << 2);
            ref uint dstU = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, di));

            if (canDirectOpaque && Vector128.GreaterThanOrEqualAll(cov, vFullCov))
            {
                dstU = Unsafe.Add(ref lutRef, idxRef);
                Unsafe.Add(ref dstU, 1) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1));
                Unsafe.Add(ref dstU, 2) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2));
                Unsafe.Add(ref dstU, 3) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3));
                continue;
            }

            Blend4PixelsVector128(
                buffer, di, ref dstBase, ref lutRef, ref idxRef, ref Unsafe.Add(ref covRef, i),
                valid, vZero, vOne, v255, vInv255, vOp, vMaskFF, vAlphaMask, blendMode);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Blend4PixelsVector128(
        byte[] buffer,
        int di,
        ref byte dstBase,
        ref uint lutRef,
        ref int idxRef,
        ref float covRef,
        Vector128<float> valid,
        Vector128<float> vZero,
        Vector128<float> vOne,
        Vector128<float> v255,
        Vector128<float> vInv255,
        Vector128<float> vOp,
        Vector128<int> vMaskFF,
        Vector128<int> vAlphaMask,
        BlendMode blendMode)
    {
        Vector128<float> cov = Vector128.LoadUnsafe(ref covRef);
        Vector128<int> srcU = Vector128.Create(
            Unsafe.Add(ref lutRef, idxRef),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2)),
            Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3))).AsInt32();

        Vector128<float> sr = Vector128.ConvertToSingle(srcU & vMaskFF);
        Vector128<float> sg = Vector128.ConvertToSingle((srcU >>> 8) & vMaskFF);
        Vector128<float> sb = Vector128.ConvertToSingle((srcU >>> 16) & vMaskFF);
        Vector128<float> sa = Vector128.ConvertToSingle(srcU >>> 24) * vInv255;
        sa = Vector128.BitwiseAnd(Vector128.Min(Vector128.Max((sa * cov) * vOp, vZero), vOne), valid);

        ref byte dstPtr = ref Unsafe.Add(ref dstBase, di);
        Vector128<int> dstU = Vector128.LoadUnsafe(ref dstPtr).AsInt32();

        if (blendMode == BlendMode.SrcOver && Vector128.EqualsAll(dstU & vAlphaMask, vAlphaMask))
        {
            Vector128<float> invSa = vOne - sa;
            Vector128<float> dr = Vector128.ConvertToSingle(dstU & vMaskFF);
            Vector128<float> dg = Vector128.ConvertToSingle((dstU >>> 8) & vMaskFF);
            Vector128<float> db = Vector128.ConvertToSingle((dstU >>> 16) & vMaskFF);

            Vector128<int> orI = Vector128.ConvertToInt32(Vector128.Min(Vector128.Max((sr * sa) + (dr * invSa), vZero), v255));
            Vector128<int> ogI = Vector128.ConvertToInt32(Vector128.Min(Vector128.Max((sg * sa) + (dg * invSa), vZero), v255));
            Vector128<int> obI = Vector128.ConvertToInt32(Vector128.Min(Vector128.Max((sb * sa) + (db * invSa), vZero), v255));
            (orI | (ogI << 8) | (obI << 16) | vAlphaMask).AsByte().StoreUnsafe(ref dstPtr);
        }
        else
        {
            Vector128<int> saB = Vector128.ConvertToInt32(sa * v255);
            for (int k = 0; k < 4; k++)
            {
                float ck = Unsafe.Add(ref covRef, k);
                if (ck <= 0.002f) continue;
                int ak = saB.GetElement(k);
                if (ak <= 0 && blendMode == BlendMode.SrcOver) continue;
                uint pk = (uint)srcU.GetElement(k);
                var col = ak <= 0 ? Color.Transparent : new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), (byte)Math.Clamp(ak, 0, 255));
                PixelBlender.BlendRgba8888(buffer, di + (k << 2), col, blendMode);
            }
        }
    }
}

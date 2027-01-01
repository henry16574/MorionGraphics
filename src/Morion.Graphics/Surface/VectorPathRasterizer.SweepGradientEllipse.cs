using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    private static Vector256<float> SubScanOffsets8 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(0.0625f, 0.1875f, 0.3125f, 0.4375f, 0.5625f, 0.6875f, 0.8125f, 0.9375f); }

    private static Vector512<float> LaneOffsets16 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector512.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 11f, 12f, 13f, 14f, 15f); }

    private static Vector256<float> LaneOffsets8 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f); }

    private static Vector128<float> LaneOffsets4 { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(0f, 1f, 2f, 3f); }

    private static Vector128<float> SubScanOffsets4Lo { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(0.0625f, 0.1875f, 0.3125f, 0.4375f); }

    private static Vector128<float> SubScanOffsets4Hi { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] get => Vector128.Create(0.5625f, 0.6875f, 0.8125f, 0.9375f); }

    /// <summary>跨平台 <see cref="Vector128{T}"/> 快速 3 階多項式 <c>atan2(y, x)</c> 近似（最大誤差 &lt; 3e-4 rad）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<float> FastAtan2Vector128(Vector128<float> y, Vector128<float> x)
    {
        Vector128<float> vAbsMask = Vector128.Create(0x7FFF_FFFF).AsSingle();
        Vector128<float> vSignMask = Vector128.Create(unchecked((int)0x8000_0000)).AsSingle();
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vPi = Vector128.Create(MathF.PI);
        Vector128<float> vHalfPi = Vector128.Create(MathF.PI * 0.5f);
        Vector128<float> vEps = Vector128.Create(1e-30f);

        Vector128<float> ax = x & vAbsMask;
        Vector128<float> ay = y & vAbsMask;
        Vector128<float> swap = Vector128.GreaterThan(ay, ax);
        Vector128<float> num = Vector128.MinNative(ax, ay);
        Vector128<float> den = Vector128.MaxNative(Vector128.MaxNative(ax, ay), vEps);
        Vector128<float> t = num / den;
        Vector128<float> t2 = t * t;

        Vector128<float> p = Vector128.Create(-0.0464964749f);
        p = Vector128.MultiplyAddEstimate(p, t2, Vector128.Create(0.15931422f));
        p = Vector128.MultiplyAddEstimate(p, t2, Vector128.Create(-0.327622764f));
        p = Vector128.MultiplyAddEstimate(p * t2, t, t);

        Vector128<float> oct = Vector128.ConditionalSelect(swap, vHalfPi - p, p);
        Vector128<float> quad = Vector128.ConditionalSelect(Vector128.LessThan(x, vZero), vPi - oct, oct);
        return quad | (y & vSignMask);
    }

    /// <summary>純量快速 3 階多項式 <c>atan2(y, x)</c> 近似（最大誤差 &lt; 3e-4 rad）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FastAtan2Scalar(float y, float x)
    {
        float ax = MathF.Abs(x);
        float ay = MathF.Abs(y);
        bool swap = ay > ax;
        float num = swap ? ax : ay;
        float den = swap ? ay : ax;
        if (den < 1e-30f) den = 1e-30f;
        float t = num / den;
        float t2 = t * t;
        float p = -0.0464964749f;
        p = MathF.FusedMultiplyAdd(p, t2, 0.15931422f);
        p = MathF.FusedMultiplyAdd(p, t2, -0.327622764f);
        p = MathF.FusedMultiplyAdd(p * t2, t, t);
        float oct = swap ? (MathF.PI * 0.5f) - p : p;
        float quad = x < 0f ? MathF.PI - oct : oct;
        return y < 0f ? -quad : quad;
    }

    /// <summary>
    /// 解析圓／橢圓扇形漸層快速路徑：以 AVX2 單指令一次計算 8 條子掃描線水平區間、
    /// 內聯快速邊緣抗鋸齒著色，並對全覆蓋內部區間執行外提常數與 <c>ulong</c> 合併寫入。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryRasterizeSweepGradientEllipseDirect(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath path,
        SweepGradientShader shader,
        float opacity,
        BlendMode blendMode,
        bool antialias,
        RectF clipRect)
    {
        if (opacity <= 0.001f || blendMode is not (BlendMode.SrcOver or BlendMode.Src))
            return false;
        if (!TryExtractAxisAlignedEllipse(path, out float ecX, out float ecY, out float rx, out float ry))
            return false;

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clipRect.Left, ecX - rx)) - 1);
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clipRect.Top, ecY - ry)) - 1);
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(MathF.Min(clipRect.Right, ecX + rx)) + 1);
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(MathF.Min(clipRect.Bottom, ecY + ry)) + 1);
        int rw = x1 - x0;
        if (rw <= 0 || y1 <= y0) return true;

        int subScanlines = antialias ? 8 : 1;
        float invSub = 1f / subScanlines;
        float invRy = 1f / ry;
        int rowStrideBytes = bufW * 4;

        Transform2D invMat = shader.HasNonIdentityMatrix ? shader.InverseMatrix : Transform2D.Identity;
        float cx = shader.Center.X;
        float cy = shader.Center.Y;
        float startRad = shader.StartRad;
        float invSpanRad = shader.InvSpanRad;
        TileMode tileMode = shader.TileMode;
        uint[] packedLut = shader.PackedLut;
        bool allOpaqueLut = shader.AllOpaqueLut;
        bool canDirectOpaque = allOpaqueLut && opacity >= 0.999f && tileMode != TileMode.Decal;
        bool fastDefaultClamp = tileMode == TileMode.Clamp && MathF.Abs(startRad) < 1e-6f;
        float invSpan255 = invSpanRad * 255f;

        if (invMat.IsIdentity && canDirectOpaque && fastDefaultClamp && blendMode == BlendMode.SrcOver &&
            TryRasterizeSweepGradientCenteredSymmetric(
                buffer, bufW, bufH, ecX, ecY, rx, ry, cx, cy, invSpan255, packedLut, antialias, clipRect))
        {
            return true;
        }

        float[]? rentedCov = null;
        Span<float> rowCov = rw <= 1024
            ? stackalloc float[rw]
            : (rentedCov = ArrayPool<float>.Shared.Rent(rw)).AsSpan(0, rw);
        Span<float> fringeCov = stackalloc float[16];
        Span<float> subLeft = stackalloc float[8];
        Span<float> subRight = stackalloc float[8];
        Span<float> dx8Buf = stackalloc float[8];
        Span<int> idxBuf = stackalloc int[16];
        ref int idxRef = ref MemoryMarshal.GetReference(idxBuf);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint lutRef = ref MemoryMarshal.GetArrayDataReference(packedLut);

        bool useAvxSub8 = Avx.IsSupported && subScanlines == 8;
        bool useVec128Sub4 = !useAvxSub8 && Vector128.IsHardwareAccelerated && subScanlines == 8;
        Vector256<float> vSubOff = useAvxSub8 ? SubScanOffsets8 : default;
        Vector256<float> vEcY = useAvxSub8 ? Vector256.Create(ecY) : default;
        Vector256<float> vInvRy = useAvxSub8 ? Vector256.Create(invRy) : default;
        Vector256<float> vRx = useAvxSub8 ? Vector256.Create(rx) : default;
        Vector256<float> vOne256 = useAvxSub8 ? Vector256.Create(1f) : default;
        Vector256<float> vZero256 = default;

        float stepX = invMat.M11;
        float stepY = invMat.M12;
        bool useAvx512Span = Avx512F.IsSupported && BitConverter.IsLittleEndian && canDirectOpaque;
        Vector512<float> vStepOffX512 = useAvx512Span ? Avx512F.Multiply(LaneOffsets16, Vector512.Create(stepX)) : default;
        Vector512<float> vStepOffY512 = useAvx512Span ? Avx512F.Multiply(LaneOffsets16, Vector512.Create(stepY)) : default;
        Vector512<float> vStep16X = useAvx512Span ? Vector512.Create(stepX * 16f) : default;
        Vector512<float> vStep16Y = useAvx512Span ? Vector512.Create(stepY * 16f) : default;
        Vector512<float> vStartRad512 = useAvx512Span ? Vector512.Create(startRad) : default;
        Vector512<float> vTwoPi512 = useAvx512Span ? Vector512.Create(2f * MathF.PI) : default;
        Vector512<float> vInvTwoPi512 = useAvx512Span ? Vector512.Create(1f / (2f * MathF.PI)) : default;
        Vector512<float> vInvSpan512 = useAvx512Span ? Vector512.Create(invSpanRad) : default;
        Vector512<float> vInvSpan255_512 = useAvx512Span ? Vector512.Create(invSpan255) : default;
        Vector512<float> vZero512 = default;
        Vector512<float> vOne512 = useAvx512Span ? Vector512.Create(1f) : default;
        Vector512<float> vTwo512 = useAvx512Span ? Vector512.Create(2f) : default;
        Vector512<float> vHalf512 = useAvx512Span ? Vector512.Create(0.5f) : default;
        Vector512<float> v255_512 = useAvx512Span ? Vector512.Create(255f) : default;
        Vector512<int> vZeroI512 = default;
        Vector512<int> vMaskFF512 = useAvx512Span ? Vector512.Create(0xFF) : default;

        try
        {
            for (int py = y0; py < y1; py++)
            {
                int hitCount = 0;
                float minL = float.PositiveInfinity;
                float maxL = float.NegativeInfinity;
                float minR = float.PositiveInfinity;
                float maxR = float.NegativeInfinity;

                if (useAvxSub8)
                {
                    Vector256<float> vDy = Avx.Multiply(Avx.Subtract(Avx.Add(Vector256.Create((float)py), vSubOff), vEcY), vInvRy);
                    Vector256<float> vD2 = Avx.Subtract(vOne256, Avx.Multiply(vDy, vDy));
                    int mask = Avx.MoveMask(Avx.CompareGreaterThan(vD2, vZero256));
                    if (mask == 0) continue;

                    Vector256<float> vDx = Avx.Multiply(vRx, Avx.Sqrt(Avx.Max(vD2, vZero256)));
                    if (mask == 0xFF)
                    {
                        Vector256<float> vL = Avx.Subtract(Vector256.Create(ecX), vDx);
                        Vector256<float> vR = Avx.Add(Vector256.Create(ecX), vDx);
                        vL.StoreUnsafe(ref MemoryMarshal.GetReference(subLeft));
                        vR.StoreUnsafe(ref MemoryMarshal.GetReference(subRight));
                        hitCount = 8;
                        for (int s = 0; s < 8; s++)
                        {
                            float l = subLeft[s];
                            float r = subRight[s];
                            if (l < minL) minL = l;
                            if (l > maxL) maxL = l;
                            if (r < minR) minR = r;
                            if (r > maxR) maxR = r;
                        }
                    }
                    else
                    {
                        vDx.StoreUnsafe(ref MemoryMarshal.GetReference(dx8Buf));
                        for (int s = 0; s < 8; s++)
                        {
                            if ((mask & (1 << s)) == 0) continue;
                            float dx = dx8Buf[s];
                            float l = ecX - dx;
                            float r = ecX + dx;
                            subLeft[hitCount] = l;
                            subRight[hitCount] = r;
                            hitCount++;
                            if (l < minL) minL = l;
                            if (l > maxL) maxL = l;
                            if (r < minR) minR = r;
                            if (r > maxR) maxR = r;
                        }
                    }
                }
                else if (useVec128Sub4)
                {
                    hitCount = ComputeSubScanIntervalsVector128(
                        py, ecX, ecY, invRy, rx, subLeft, subRight, dx8Buf, out minL, out maxL, out minR, out maxR);
                }
                else
                {
                    for (int s = 0; s < subScanlines; s++)
                    {
                        float dy = (py + ((s + 0.5f) * invSub) - ecY) * invRy;
                        float d2 = 1f - (dy * dy);
                        if (d2 <= 0f) continue;
                        float dx = rx * MathF.Sqrt(d2);
                        float l = ecX - dx;
                        float r = ecX + dx;
                        subLeft[hitCount] = l;
                        subRight[hitCount] = r;
                        hitCount++;
                        if (l < minL) minL = l;
                        if (l > maxL) maxL = l;
                        if (r < minR) minR = r;
                        if (r > maxR) maxR = r;
                    }
                }

                if (hitCount == 0) continue;

                int rowOff = py * rowStrideBytes;
                int outerL = Math.Max(x0, (int)MathF.Floor(minL));
                int outerR = Math.Min(x1, (int)MathF.Ceiling(maxR));
                if (outerR <= outerL) continue;

                int innerL = Math.Max(outerL, (int)MathF.Ceiling(maxL));
                int innerR = Math.Min(outerR, (int)MathF.Floor(minR));

                if (canDirectOpaque && hitCount == subScanlines && innerR > innerL)
                {
                    int leftFringe = innerL - outerL;
                    if (leftFringe > 0)
                    {
                        Span<float> cov = leftFringe <= 16 ? fringeCov[..leftFringe] : rowCov[..leftFringe];
                        ComputeAnalyticFringeCoverage(cov, outerL, subLeft[..hitCount], subRight[..hitCount], invSub);
                        ShadeSweepGradientFringeInline(
                            buffer, ref dstBase, ref lutRef, rowOff, outerL, py, leftFringe,
                            ref MemoryMarshal.GetReference(cov), in invMat, cx, cy, startRad, invSpanRad,
                            invSpan255, tileMode, fastDefaultClamp, blendMode);
                    }

                    int interiorCount = innerR - innerL;
                    if (useAvx512Span && interiorCount >= 16)
                    {
                        ShadeSweepGradientOpaqueInteriorAvx512(
                            ref dstBase, ref lutRef, ref idxRef, rowOff, innerL, py, interiorCount,
                            in invMat, cx, cy, startRad, invSpanRad, tileMode, fastDefaultClamp,
                            vStepOffX512, vStepOffY512, vStep16X, vStep16Y,
                            vStartRad512, vTwoPi512, vInvTwoPi512, vInvSpan512, vInvSpan255_512,
                            vZero512, vOne512, vTwo512, vHalf512, v255_512, vZeroI512, vMaskFF512);
                    }
                    else
                    {
                        ShadeSweepGradientOpaqueInteriorSpan(
                            ref dstBase, ref lutRef, ref idxRef, rowOff, innerL, py, interiorCount,
                            in invMat, cx, cy, startRad, invSpanRad, tileMode, fastDefaultClamp);
                    }

                    int rightFringe = outerR - innerR;
                    if (rightFringe > 0)
                    {
                        Span<float> cov = rightFringe <= 16 ? fringeCov[..rightFringe] : rowCov[..rightFringe];
                        ComputeAnalyticFringeCoverage(cov, innerR, subLeft[..hitCount], subRight[..hitCount], invSub);
                        ShadeSweepGradientFringeInline(
                            buffer, ref dstBase, ref lutRef, rowOff, innerR, py, rightFringe,
                            ref MemoryMarshal.GetReference(cov), in invMat, cx, cy, startRad, invSpanRad,
                            invSpan255, tileMode, fastDefaultClamp, blendMode);
                    }
                    continue;
                }

                int spanW = outerR - outerL;
                ComputeAnalyticFringeCoverage(rowCov[..spanW], outerL, subLeft[..hitCount], subRight[..hitCount], invSub);
                ShadeSweepGradientSpan(buffer, rowOff, outerL, py, spanW, ref MemoryMarshal.GetReference(rowCov),
                    packedLut, allOpaqueLut, in invMat, cx, cy, startRad, invSpanRad, tileMode, opacity, blendMode);
            }
        }
        finally
        {
            if (rentedCov is not null) ArrayPool<float>.Shared.Return(rentedCov);
        }
        return true;
    }

    private static bool TryExtractAxisAlignedEllipse(VectorPath path, out float cx, out float cy, out float rx, out float ry)
    {
        cx = cy = rx = ry = 0f;
        if (path.VerbCount != 6 || path.PointCount != 13) return false;
        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        if (verbs[0] != PathVerb.MoveTo || verbs[1] != PathVerb.CubicTo || verbs[2] != PathVerb.CubicTo ||
            verbs[3] != PathVerb.CubicTo || verbs[4] != PathVerb.CubicTo || verbs[5] != PathVerb.Close)
            return false;

        ReadOnlySpan<PointF> p = path.PointsSpan;
        PointF pRight = p[0];
        PointF pBot = p[3];
        PointF pLeft = p[6];
        PointF pTop = p[9];
        PointF pEnd = p[12];

        cx = (pLeft.X + pRight.X) * 0.5f;
        cy = (pTop.Y + pBot.Y) * 0.5f;
        rx = (pRight.X - pLeft.X) * 0.5f;
        ry = (pBot.Y - pTop.Y) * 0.5f;
        if (rx <= 0.5f || ry <= 0.5f) return false;

        float tol = MathF.Max(0.05f, MathF.Max(rx, ry) * 2e-3f);
        if (MathF.Abs(pRight.Y - cy) > tol || MathF.Abs(pLeft.Y - cy) > tol ||
            MathF.Abs(pTop.X - cx) > tol || MathF.Abs(pBot.X - cx) > tol ||
            MathF.Abs(pEnd.X - pRight.X) > tol || MathF.Abs(pEnd.Y - pRight.Y) > tol)
            return false;

        const float k = 0.55228475f;
        float kx = rx * k;
        float ky = ry * k;
        return MathF.Abs(p[1].X - (cx + rx)) <= tol && MathF.Abs(p[1].Y - (cy + ky)) <= tol &&
               MathF.Abs(p[2].X - (cx + kx)) <= tol && MathF.Abs(p[2].Y - (cy + ry)) <= tol &&
               MathF.Abs(p[4].X - (cx - kx)) <= tol && MathF.Abs(p[4].Y - (cy + ry)) <= tol &&
               MathF.Abs(p[5].X - (cx - rx)) <= tol && MathF.Abs(p[5].Y - (cy + ky)) <= tol &&
               MathF.Abs(p[7].X - (cx - rx)) <= tol && MathF.Abs(p[7].Y - (cy - ky)) <= tol &&
               MathF.Abs(p[8].X - (cx - kx)) <= tol && MathF.Abs(p[8].Y - (cy - ry)) <= tol &&
               MathF.Abs(p[10].X - (cx + kx)) <= tol && MathF.Abs(p[10].Y - (cy - ry)) <= tol &&
               MathF.Abs(p[11].X - (cx + rx)) <= tol && MathF.Abs(p[11].Y - (cy - ky)) <= tol;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeAnalyticFringeCoverage(
        Span<float> covOut, int xStart, ReadOnlySpan<float> subLeft, ReadOnlySpan<float> subRight, float invSub)
    {
        int len = covOut.Length;
        int hits = subLeft.Length;
        covOut.Clear();
        ref float cRef = ref MemoryMarshal.GetReference(covOut);
        for (int s = 0; s < hits; s++)
        {
            float l = subLeft[s] - xStart;
            float r = subRight[s] - xStart;
            if (r <= 0f || l >= len) continue;
            float cl = l < 0f ? 0f : l;
            float cr = r > len ? len : r;
            int i0 = (int)cl;
            int i1 = (int)MathF.Ceiling(cr) - 1;
            if (i1 < i0) continue;
            if (i0 == i1)
            {
                Unsafe.Add(ref cRef, i0) += (cr - cl) * invSub;
                continue;
            }
            Unsafe.Add(ref cRef, i0) += ((i0 + 1) - cl) * invSub;
            for (int k = i0 + 1; k < i1; k++)
                Unsafe.Add(ref cRef, k) += invSub;
            Unsafe.Add(ref cRef, i1) += (cr - i1) * invSub;
        }
    }

    /// <summary>精簡內聯邊緣著色：免除每列 <c>stackalloc int[16]</c> 與 20 個向量常數初始化，並以快速整數混合處理不透明目標。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShadeSweepGradientFringeInline(
        byte[] buffer,
        ref byte dstBase,
        ref uint lutRef,
        int rowByteOffset,
        int xStart,
        int py,
        int count,
        ref float covRef,
        in Transform2D invMat,
        float cx,
        float cy,
        float startRad,
        float invSpanRad,
        float invSpan255,
        TileMode tileMode,
        bool fastDefaultClamp,
        BlendMode blendMode)
    {
        float fy = py + 0.5f;
        float fx0 = xStart + 0.5f;
        float curLx = (invMat.M11 * fx0) + (invMat.M21 * fy) + invMat.Tx - cx;
        float curLy = (invMat.M12 * fx0) + (invMat.M22 * fy) + invMat.Ty - cy;
        float stepX = invMat.M11;
        float stepY = invMat.M12;
        int baseOff = rowByteOffset + (xStart << 2);

        for (int i = 0; i < count; i++, curLx += stepX, curLy += stepY)
        {
            float cov = Unsafe.Add(ref covRef, i);
            if (cov <= 0.002f) continue;

            float ang = FastAtan2Scalar(curLy, curLx);
            int idx;
            if (fastDefaultClamp)
            {
                if (ang < 0f) ang += 2f * MathF.PI;
                idx = Math.Clamp((int)(ang * invSpan255), 0, 255);
            }
            else
            {
                ang -= startRad;
                while (ang < 0f) ang += 2f * MathF.PI;
                while (ang >= 2f * MathF.PI) ang -= 2f * MathF.PI;
                float t = ang * invSpanRad;
                t = tileMode switch
                {
                    TileMode.Repeat => t - MathF.Floor(t),
                    TileMode.Mirror => (t - (MathF.Floor(t * 0.5f) * 2f)) is var m && m > 1f ? 2f - m : m,
                    _ => Math.Clamp(t, 0f, 1f)
                };
                idx = Math.Clamp((int)(t * 255f), 0, 255);
            }

            uint pk = Unsafe.Add(ref lutRef, idx);
            int di = baseOff + (i << 2);
            if (cov >= 0.998f)
            {
                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, di)) = pk;
                continue;
            }

            int sa = (int)MathF.Round(cov * 255f);
            if (sa <= 0 && blendMode == BlendMode.SrcOver) continue;

            ref byte dp = ref Unsafe.Add(ref dstBase, di);
            if (blendMode == BlendMode.SrcOver && Unsafe.Add(ref dp, 3) == 255)
            {
                int inv = 255 - sa;
                int sr = (byte)pk;
                int sg = (byte)(pk >> 8);
                int sb = (byte)(pk >> 16);
                int r = (sr * sa) + (dp * inv) + 128;
                int g = (sg * sa) + (Unsafe.Add(ref dp, 1) * inv) + 128;
                int b = (sb * sa) + (Unsafe.Add(ref dp, 2) * inv) + 128;
                dp = (byte)((r + (r >> 8)) >> 8);
                Unsafe.Add(ref dp, 1) = (byte)((g + (g >> 8)) >> 8);
                Unsafe.Add(ref dp, 2) = (byte)((b + (b >> 8)) >> 8);
            }
            else
            {
                PixelBlender.BlendRgba8888(buffer, di, new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), (byte)Math.Clamp(sa, 0, 255)), blendMode);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ShadeSweepGradientOpaqueInteriorAvx512(
        ref byte dstBase,
        ref uint lutRef,
        ref int idxRef,
        int rowByteOffset,
        int xStart,
        int py,
        int count,
        in Transform2D invMat,
        float cx,
        float cy,
        float startRad,
        float invSpanRad,
        TileMode tileMode,
        bool fastDefaultClamp,
        Vector512<float> vStepOffX,
        Vector512<float> vStepOffY,
        Vector512<float> vStep16X,
        Vector512<float> vStep16Y,
        Vector512<float> vStartRad,
        Vector512<float> vTwoPi,
        Vector512<float> vInvTwoPi,
        Vector512<float> vInvSpan,
        Vector512<float> vInvSpan255,
        Vector512<float> vZero,
        Vector512<float> vOne,
        Vector512<float> vTwo,
        Vector512<float> vHalf,
        Vector512<float> v255,
        Vector512<int> vZeroI,
        Vector512<int> vMaskFF)
    {
        float fy = py + 0.5f;
        float fx0 = xStart + 0.5f;
        float lx = (invMat.M11 * fx0) + (invMat.M21 * fy) + invMat.Tx - cx;
        float ly = (invMat.M12 * fx0) + (invMat.M22 * fy) + invMat.Ty - cy;

        Vector512<float> vLx = Avx512F.Add(Vector512.Create(lx), vStepOffX);
        Vector512<float> vLy = Avx512F.Add(Vector512.Create(ly), vStepOffY);
        int i = 0;
        int lim16 = count - 15;

        for (; i < lim16; i += 16, vLx = Avx512F.Add(vLx, vStep16X), vLy = Avx512F.Add(vLy, vStep16Y))
        {
            Vector512<float> ang = FastAtan2Avx512(vLy, vLx);
            Vector512<int> idx;
            if (fastDefaultClamp)
            {
                ang = Vector512.ConditionalSelect(Vector512.LessThan(ang, vZero), Avx512F.Add(ang, vTwoPi), ang);
                idx = Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(ang, vInvSpan255)), vZeroI), vMaskFF);
            }
            else
            {
                ang = Avx512F.Subtract(ang, vStartRad);
                ang = Avx512F.Subtract(ang, Avx512F.Multiply(Vector512.Floor(Avx512F.Multiply(ang, vInvTwoPi)), vTwoPi));
                Vector512<float> t = Avx512F.Multiply(ang, vInvSpan);
                if (tileMode == TileMode.Repeat) t = Avx512F.Subtract(t, Vector512.Floor(t));
                else if (tileMode == TileMode.Mirror)
                {
                    Vector512<float> m = Avx512F.Subtract(t, Avx512F.Multiply(Vector512.Floor(Avx512F.Multiply(t, vHalf)), vTwo));
                    t = Vector512.ConditionalSelect(Vector512.GreaterThan(m, vOne), Avx512F.Subtract(vTwo, m), m);
                }
                else t = Avx512F.Min(Avx512F.Max(t, vZero), vOne);
                idx = Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(t, v255)), vZeroI), vMaskFF);
            }

            idx.StoreUnsafe(ref idxRef);
            ref ulong dstUL = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref dstBase, rowByteOffset + ((xStart + i) << 2)));
            dstUL = Unsafe.Add(ref lutRef, idxRef) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1)) << 32);
            Unsafe.Add(ref dstUL, 1) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3)) << 32);
            Unsafe.Add(ref dstUL, 2) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 4)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 5)) << 32);
            Unsafe.Add(ref dstUL, 3) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 6)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 7)) << 32);
            Unsafe.Add(ref dstUL, 4) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 8)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 9)) << 32);
            Unsafe.Add(ref dstUL, 5) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 10)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 11)) << 32);
            Unsafe.Add(ref dstUL, 6) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 12)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 13)) << 32);
            Unsafe.Add(ref dstUL, 7) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 14)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 15)) << 32);
        }

        if (i < count)
        {
            ShadeSweepGradientOpaqueInteriorSpan(
                ref dstBase, ref lutRef, ref idxRef, rowByteOffset, xStart + i, py, count - i,
                in invMat, cx, cy, startRad, invSpanRad, tileMode, fastDefaultClamp);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ShadeSweepGradientOpaqueInteriorSpan(
        ref byte dstBase,
        ref uint lutRef,
        ref int idxRef,
        int rowByteOffset,
        int xStart,
        int py,
        int count,
        in Transform2D invMat,
        float cx,
        float cy,
        float startRad,
        float invSpanRad,
        TileMode tileMode,
        bool fastDefaultClamp)
    {
        float fy = py + 0.5f;
        float fx0 = xStart + 0.5f;
        float lx = (invMat.M11 * fx0) + (invMat.M21 * fy) + invMat.Tx - cx;
        float ly = (invMat.M12 * fx0) + (invMat.M22 * fy) + invMat.Ty - cy;
        float stepX = invMat.M11;
        float stepY = invMat.M12;
        float invSpan255 = invSpanRad * 255f;
        int i = 0;

        if (Avx2.IsSupported && count >= 8)
        {
            Vector256<float> vOff = LaneOffsets8;
            Vector256<float> vStep8X = Vector256.Create(stepX * 8f);
            Vector256<float> vStep8Y = Vector256.Create(stepY * 8f);
            Vector256<float> vLx = Avx.Add(Vector256.Create(lx), Avx.Multiply(vOff, Vector256.Create(stepX)));
            Vector256<float> vLy = Avx.Add(Vector256.Create(ly), Avx.Multiply(vOff, Vector256.Create(stepY)));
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
            Vector256<int> vMaskFF = Vector256.Create(0xFF);

            int lim8 = count - 7;
            for (; i < lim8; i += 8, vLx = Avx.Add(vLx, vStep8X), vLy = Avx.Add(vLy, vStep8Y))
            {
                Vector256<float> ang = FastAtan2Avx2(vLy, vLx);
                Vector256<int> idx;
                if (fastDefaultClamp)
                {
                    ang = Avx.Add(ang, Avx.And(Avx.CompareLessThan(ang, vZero), vTwoPi));
                    idx = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(ang, vInvSpan255)), Vector256<int>.Zero), vMaskFF);
                }
                else
                {
                    ang = Avx.Subtract(ang, vStartRad);
                    ang = Avx.Subtract(ang, Avx.Multiply(Avx.Floor(Avx.Multiply(ang, vInvTwoPi)), vTwoPi));
                    Vector256<float> t = Avx.Multiply(ang, vInvSpan);
                    if (tileMode == TileMode.Repeat) t = Avx.Subtract(t, Avx.Floor(t));
                    else if (tileMode == TileMode.Mirror)
                    {
                        Vector256<float> m = Avx.Subtract(t, Avx.Multiply(Avx.Floor(Avx.Multiply(t, vHalf)), vTwo));
                        t = Avx.BlendVariable(m, Avx.Subtract(vTwo, m), Avx.CompareGreaterThan(m, vOne));
                    }
                    else t = Avx.Min(Avx.Max(t, vZero), vOne);
                    idx = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(t, v255)), Vector256<int>.Zero), vMaskFF);
                }

                idx.StoreUnsafe(ref idxRef);
                ref ulong dstUL = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref dstBase, rowByteOffset + ((xStart + i) << 2)));
                dstUL = Unsafe.Add(ref lutRef, idxRef) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1)) << 32);
                Unsafe.Add(ref dstUL, 1) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3)) << 32);
                Unsafe.Add(ref dstUL, 2) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 4)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 5)) << 32);
                Unsafe.Add(ref dstUL, 3) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 6)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 7)) << 32);
            }
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && count - i >= 4)
        {
            i = ShadeSweepGradientOpaqueInteriorVector128(
                ref dstBase, ref lutRef, ref idxRef, rowByteOffset, xStart, py, i, count,
                lx, ly, stepX, stepY, startRad, invSpanRad, invSpan255, tileMode, fastDefaultClamp);
        }

        float curLx = lx + (i * stepX);
        float curLy = ly + (i * stepY);
        for (; i < count; i++, curLx += stepX, curLy += stepY)
        {
            float ang = FastAtan2Scalar(curLy, curLx);
            int idx;
            if (fastDefaultClamp)
            {
                if (ang < 0f) ang += 2f * MathF.PI;
                idx = Math.Clamp((int)(ang * invSpan255), 0, 255);
            }
            else
            {
                ang -= startRad;
                while (ang < 0f) ang += 2f * MathF.PI;
                while (ang >= 2f * MathF.PI) ang -= 2f * MathF.PI;
                float t = ang * invSpanRad;
                t = tileMode switch
                {
                    TileMode.Repeat => t - MathF.Floor(t),
                    TileMode.Mirror => (t - (MathF.Floor(t * 0.5f) * 2f)) is var m && m > 1f ? 2f - m : m,
                    _ => Math.Clamp(t, 0f, 1f)
                };
                idx = Math.Clamp((int)(t * 255f), 0, 255);
            }
            Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, rowByteOffset + ((xStart + i) << 2))) = Unsafe.Add(ref lutRef, idx);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int ComputeSubScanIntervalsVector128(
        int py,
        float ecX,
        float ecY,
        float invRy,
        float rx,
        Span<float> subLeft,
        Span<float> subRight,
        Span<float> dx8Buf,
        out float minL,
        out float maxL,
        out float minR,
        out float maxR)
    {
        Vector128<float> vPy = Vector128.Create((float)py);
        Vector128<float> vEcY = Vector128.Create(ecY);
        Vector128<float> vInvRy = Vector128.Create(invRy);
        Vector128<float> vRx = Vector128.Create(rx);
        Vector128<float> vOne = Vector128.Create(1f);
        Vector128<float> vZero = Vector128<float>.Zero;

        Vector128<float> dyLo = ((vPy + SubScanOffsets4Lo) - vEcY) * vInvRy;
        Vector128<float> d2Lo = vOne - (dyLo * dyLo);
        Vector128<float> dyHi = ((vPy + SubScanOffsets4Hi) - vEcY) * vInvRy;
        Vector128<float> d2Hi = vOne - (dyHi * dyHi);

        uint maskLo = Vector128.ExtractMostSignificantBits(Vector128.GreaterThan(d2Lo, vZero));
        uint maskHi = Vector128.ExtractMostSignificantBits(Vector128.GreaterThan(d2Hi, vZero));
        uint mask = maskLo | (maskHi << 4);

        minL = float.PositiveInfinity;
        maxL = float.NegativeInfinity;
        minR = float.PositiveInfinity;
        maxR = float.NegativeInfinity;
        if (mask == 0u) return 0;

        Vector128<float> dxLo = vRx * Vector128.Sqrt(Vector128.MaxNative(d2Lo, vZero));
        Vector128<float> dxHi = vRx * Vector128.Sqrt(Vector128.MaxNative(d2Hi, vZero));
        ref float dxRef = ref MemoryMarshal.GetReference(dx8Buf);
        dxLo.StoreUnsafe(ref dxRef);
        dxHi.StoreUnsafe(ref Unsafe.Add(ref dxRef, 4));

        int hitCount = 0;
        for (int s = 0; s < 8; s++)
        {
            if ((mask & (1u << s)) == 0u) continue;
            float dx = Unsafe.Add(ref dxRef, s);
            float l = ecX - dx;
            float r = ecX + dx;
            subLeft[hitCount] = l;
            subRight[hitCount] = r;
            hitCount++;
            if (l < minL) minL = l;
            if (l > maxL) maxL = l;
            if (r < minR) minR = r;
            if (r > maxR) maxR = r;
        }
        return hitCount;
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 4 像素扇形漸層內部區間著色核心（回傳已完成像素索引）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ShadeSweepGradientOpaqueInteriorVector128(
        ref byte dstBase,
        ref uint lutRef,
        ref int idxRef,
        int rowByteOffset,
        int xStart,
        int py,
        int start,
        int count,
        float lx,
        float ly,
        float stepX,
        float stepY,
        float startRad,
        float invSpanRad,
        float invSpan255,
        TileMode tileMode,
        bool fastDefaultClamp)
    {
        Vector128<float> vOff = LaneOffsets4;
        Vector128<float> vStep4X = Vector128.Create(stepX * 4f);
        Vector128<float> vStep4Y = Vector128.Create(stepY * 4f);
        Vector128<float> vLx = Vector128.MultiplyAddEstimate(vOff, Vector128.Create(stepX), Vector128.Create(lx + (start * stepX)));
        Vector128<float> vLy = Vector128.MultiplyAddEstimate(vOff, Vector128.Create(stepY), Vector128.Create(ly + (start * stepY)));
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
        Vector128<int> vZeroI = Vector128<int>.Zero;
        Vector128<int> vMaskFF = Vector128.Create(0xFF);

        int i = start;
        int lim4 = count - 3;
        for (; i < lim4; i += 4, vLx += vStep4X, vLy += vStep4Y)
        {
            Vector128<float> ang = FastAtan2Vector128(vLy, vLx);
            Vector128<int> idx;
            if (fastDefaultClamp)
            {
                ang = Vector128.ConditionalSelect(Vector128.LessThan(ang, vZero), ang + vTwoPi, ang);
                Vector128<float> scaled = Vector128.MinNative(Vector128.MaxNative(ang * vInvSpan255, vZero), v255);
                idx = Vector128.ConvertToInt32(Vector128.Floor(scaled));
            }
            else
            {
                ang -= vStartRad;
                ang -= Vector128.Floor(ang * vInvTwoPi) * vTwoPi;
                Vector128<float> t = ang * vInvSpan;
                if (tileMode == TileMode.Repeat) t -= Vector128.Floor(t);
                else if (tileMode == TileMode.Mirror)
                {
                    Vector128<float> m = t - (Vector128.Floor(t * vHalf) * vTwo);
                    t = Vector128.ConditionalSelect(Vector128.GreaterThan(m, vOne), vTwo - m, m);
                }
                else t = Vector128.MinNative(Vector128.MaxNative(t, vZero), vOne);
                Vector128<float> scaled = Vector128.MinNative(Vector128.MaxNative(t * v255, vZero), v255);
                idx = Vector128.Min(Vector128.Max(Vector128.ConvertToInt32(Vector128.Floor(scaled)), vZeroI), vMaskFF);
            }

            idx.StoreUnsafe(ref idxRef);
            ref ulong dstUL = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref dstBase, rowByteOffset + ((xStart + i) << 2)));
            dstUL = Unsafe.Add(ref lutRef, idxRef) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 1)) << 32);
            Unsafe.Add(ref dstUL, 1) = Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 2)) | ((ulong)Unsafe.Add(ref lutRef, Unsafe.Add(ref idxRef, 3)) << 32);
        }
        return i;
    }
}

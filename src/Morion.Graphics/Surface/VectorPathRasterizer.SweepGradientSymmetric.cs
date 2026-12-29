using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    /// <summary>第一象限無號分支快速 3 階多項式 <c>atan2(ay, ax)</c>（輸入須滿足 <c>ay ≥ 0, ax ≥ 0</c>，誤差 &lt; 3e-4 rad）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> FastAtan2FirstQuadrantAvx512(Vector512<float> ay, Vector512<float> ax)
    {
        Vector512<float> vHalfPi = Vector512.Create(MathF.PI * 0.5f);
        Vector512<float> vEps = Vector512.Create(1e-30f);
        Vector512<float> swap = Vector512.GreaterThan(ay, ax);
        Vector512<float> num = Avx512F.Min(ax, ay);
        Vector512<float> den = Avx512F.Max(Avx512F.Max(ax, ay), vEps);
        Vector512<float> t = Avx512F.Multiply(num, Avx512F.Reciprocal14(den));
        Vector512<float> t2 = Avx512F.Multiply(t, t);
        Vector512<float> p = Vector512.Create(-0.0464964749f);
        p = Avx512F.FusedMultiplyAdd(p, t2, Vector512.Create(0.15931422f));
        p = Avx512F.FusedMultiplyAdd(p, t2, Vector512.Create(-0.327622764f));
        p = Avx512F.FusedMultiplyAdd(Avx512F.Multiply(p, t2), t, t);
        return Vector512.ConditionalSelect(swap, Avx512F.Subtract(vHalfPi, p), p);
    }

    /// <summary>第一象限無號分支 AVX2 快速 3 階多項式 <c>atan2(ay, ax)</c>（輸入須滿足 <c>ay ≥ 0, ax ≥ 0</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> FastAtan2FirstQuadrantAvx2(Vector256<float> ay, Vector256<float> ax)
    {
        Vector256<float> vHalfPi = Vector256.Create(MathF.PI * 0.5f);
        Vector256<float> vEps = Vector256.Create(1e-30f);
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
        return Avx.BlendVariable(p, Avx.Subtract(vHalfPi, p), swap);
    }

    /// <summary>第一象限無號分支跨平台 <see cref="Vector128{T}"/> 快速 3 階多項式 <c>atan2(ay, ax)</c>（輸入須滿足 <c>ay ≥ 0, ax ≥ 0</c>）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<float> FastAtan2FirstQuadrantVector128(Vector128<float> ay, Vector128<float> ax)
    {
        Vector128<float> vHalfPi = Vector128.Create(MathF.PI * 0.5f);
        Vector128<float> vEps = Vector128.Create(1e-30f);
        Vector128<float> swap = Vector128.GreaterThan(ay, ax);
        Vector128<float> num = Vector128.MinNative(ax, ay);
        Vector128<float> den = Vector128.MaxNative(Vector128.MaxNative(ax, ay), vEps);
        Vector128<float> t = num / den;
        Vector128<float> t2 = t * t;
        Vector128<float> p = Vector128.Create(-0.0464964749f);
        p = Vector128.MultiplyAddEstimate(p, t2, Vector128.Create(0.15931422f));
        p = Vector128.MultiplyAddEstimate(p, t2, Vector128.Create(-0.327622764f));
        p = Vector128.MultiplyAddEstimate(p * t2, t, t);
        return Vector128.ConditionalSelect(swap, vHalfPi - p, p);
    }

    /// <summary>
    /// 居中圓／橢圓扇形漸層 4 象限對稱快速路徑：
    /// 利用 <c>2*cx, 2*cy ∈ ℤ</c> 與無變換預設 Clamp 條件，每次第一象限 <c>atan2(ay, ax)</c>
    /// 同時寫入 Q1–Q4 四個對稱像素，將 <c>atan2</c> 降為 1/4、<c>sqrt</c> 與邊緣覆蓋率降為 1/2。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryRasterizeSweepGradientCenteredSymmetric(
        byte[] buffer,
        int bufW,
        int bufH,
        float ecX,
        float ecY,
        float rx,
        float ry,
        float cx,
        float cy,
        float invSpan255,
        uint[] packedLut,
        bool antialias,
        RectF clipRect)
    {
        if (MathF.Abs(ecX - cx) >= 1e-4f || MathF.Abs(ecY - cy) >= 1e-4f)
            return false;

        float twoCx = 2f * cx;
        float twoCy = 2f * cy;
        float twoCxRounded = MathF.Round(twoCx);
        float twoCyRounded = MathF.Round(twoCy);
        if (MathF.Abs(twoCx - twoCxRounded) >= 1e-4f || MathF.Abs(twoCy - twoCyRounded) >= 1e-4f)
            return false;

        float boxL = ecX - rx - 1f;
        float boxT = ecY - ry - 1f;
        float boxR = ecX + rx + 1f;
        float boxB = ecY + ry + 1f;
        if (boxL < MathF.Max(0f, clipRect.Left) ||
            boxT < MathF.Max(0f, clipRect.Top) ||
            boxR > MathF.Min(bufW, clipRect.Right) ||
            boxB > MathF.Min(bufH, clipRect.Bottom))
        {
            return false;
        }

        int twoCxInt = (int)twoCxRounded;
        int twoCyInt = (int)twoCyRounded;
        int y0 = Math.Max(0, (int)MathF.Floor(ecY - ry) - 1);
        int midYEnd = (twoCyInt - 1) >> 1;
        int rightStartX = twoCxInt >> 1;
        if (y0 > midYEnd) return true;

        int subScanlines = antialias ? 8 : 1;
        float invSub = 1f / subScanlines;
        float invRy = 1f / ry;
        int rowStrideBytes = bufW << 2;

        Span<float> subLeft = stackalloc float[8];
        Span<float> subRight = stackalloc float[8];
        Span<float> dx8Buf = stackalloc float[8];
        Span<float> fringeCov = stackalloc float[64];
        Span<int> q1Buf = stackalloc int[16];
        Span<int> q2Buf = stackalloc int[16];
        Span<int> q3Buf = stackalloc int[16];
        Span<int> q4Buf = stackalloc int[16];
        ref int q1Ref = ref MemoryMarshal.GetReference(q1Buf);
        ref int q2Ref = ref MemoryMarshal.GetReference(q2Buf);
        ref int q3Ref = ref MemoryMarshal.GetReference(q3Buf);
        ref int q4Ref = ref MemoryMarshal.GetReference(q4Buf);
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

        bool useAvx512 = Avx512F.IsSupported && BitConverter.IsLittleEndian;
        bool useAvx2 = Avx2.IsSupported && BitConverter.IsLittleEndian;
        bool useVec128 = !useAvx512 && !useAvx2 && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;
        Vector512<float> vPi512 = useAvx512 ? Vector512.Create(MathF.PI) : default;
        Vector512<float> vTwoPi512 = useAvx512 ? Vector512.Create(2f * MathF.PI) : default;
        Vector512<float> vInvSpan512 = useAvx512 ? Vector512.Create(invSpan255) : default;
        Vector512<int> vZeroI512 = default;
        Vector512<int> vMaskFF512 = useAvx512 ? Vector512.Create(0xFF) : default;
        Vector512<float> vStep16_512 = useAvx512 ? Vector512.Create(16f) : default;
        Vector512<float> vOff16 = useAvx512 ? LaneOffsets16 : default;

        Vector256<float> vPi256 = useAvx2 ? Vector256.Create(MathF.PI) : default;
        Vector256<float> vTwoPi256 = useAvx2 ? Vector256.Create(2f * MathF.PI) : default;
        Vector256<float> vInvSpan256 = useAvx2 ? Vector256.Create(invSpan255) : default;
        Vector256<int> vMaskFF256 = useAvx2 ? Vector256.Create(0xFF) : default;
        Vector256<float> vStep8_256 = useAvx2 ? Vector256.Create(8f) : default;
        Vector256<float> vOff8 = useAvx2 ? LaneOffsets8 : default;

        for (int py = y0; py <= midYEnd; py++)
        {
            int hitCount = 0;
            float minR = float.PositiveInfinity;
            float maxR = float.NegativeInfinity;
            float minL = float.PositiveInfinity;
            float maxL = float.NegativeInfinity;

            if (useAvxSub8)
            {
                Vector256<float> vDy = Avx.Multiply(Avx.Subtract(Avx.Add(Vector256.Create((float)py), vSubOff), vEcY), vInvRy);
                Vector256<float> vD2 = Avx.Subtract(vOne256, Avx.Multiply(vDy, vDy));
                int mask = Avx.MoveMask(Avx.CompareGreaterThan(vD2, vZero256));
                if (mask == 0) continue;

                Vector256<float> vDx = Avx.Multiply(vRx, Avx.Sqrt(Avx.Max(vD2, vZero256)));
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

            int my = twoCyInt - 1 - py;
            bool sameRow = my == py;
            int topRowOff = py * rowStrideBytes;
            int botRowOff = my * rowStrideBytes;
            float ay = (my + 0.5f) - cy; // >= 0

            int outerR = Math.Min(bufW, (int)MathF.Ceiling(maxR));
            int innerR = Math.Max(rightStartX, Math.Min(outerR, (int)MathF.Floor(minR)));

            if (hitCount == subScanlines && innerR > rightStartX)
            {
                int px = rightStartX;
                if (useAvx512 && innerR - px >= 16)
                {
                    Vector512<float> vAy = Vector512.Create(ay);
                    Vector512<float> vAx = Avx512F.Add(Vector512.Create((px + 0.5f) - cx), vOff16);
                    int lim16 = innerR - 15;
                    for (; px < lim16; px += 16, vAx = Avx512F.Add(vAx, vStep16_512))
                    {
                        Vector512<float> theta = FastAtan2FirstQuadrantAvx512(vAy, vAx);
                        Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(theta, vInvSpan512)), vZeroI512), vMaskFF512).StoreUnsafe(ref q1Ref);
                        Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(Avx512F.Subtract(vPi512, theta), vInvSpan512)), vZeroI512), vMaskFF512).StoreUnsafe(ref q2Ref);
                        Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(Avx512F.Add(vPi512, theta), vInvSpan512)), vZeroI512), vMaskFF512).StoreUnsafe(ref q3Ref);
                        Vector512.Min(Vector512.Max(Avx512F.ConvertToVector512Int32(Avx512F.Multiply(Avx512F.Subtract(vTwoPi512, theta), vInvSpan512)), vZeroI512), vMaskFF512).StoreUnsafe(ref q4Ref);

                        int mxBase = twoCxInt - 1 - px;
                        for (int k = 0; k < 16; k++)
                        {
                            int rxk = px + k;
                            int lxk = mxBase - k;
                            if (!sameRow)
                            {
                                uint c4 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q4Ref, k));
                                uint c3 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q3Ref, k));
                                uint c1 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q1Ref, k));
                                uint c2 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q2Ref, k));
                                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rxk << 2))) = c4;
                                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (rxk << 2))) = c1;
                                if (lxk != rxk)
                                {
                                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lxk << 2))) = c3;
                                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (lxk << 2))) = c2;
                                }
                            }
                            else
                            {
                                uint c1 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q1Ref, k));
                                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rxk << 2))) = c1;
                                if (lxk != rxk)
                                {
                                    uint c2 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q2Ref, k));
                                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lxk << 2))) = c2;
                                }
                            }
                        }
                    }
                }

                if (useAvx2 && innerR - px >= 8)
                {
                    Vector256<float> vAy = Vector256.Create(ay);
                    Vector256<float> vAx = Avx.Add(Vector256.Create((px + 0.5f) - cx), vOff8);
                    int lim8 = innerR - 7;
                    for (; px < lim8; px += 8, vAx = Avx.Add(vAx, vStep8_256))
                    {
                        Vector256<float> theta = FastAtan2FirstQuadrantAvx2(vAy, vAx);
                        Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(theta, vInvSpan256)), Vector256<int>.Zero), vMaskFF256).StoreUnsafe(ref q1Ref);
                        Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(Avx.Subtract(vPi256, theta), vInvSpan256)), Vector256<int>.Zero), vMaskFF256).StoreUnsafe(ref q2Ref);
                        Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(Avx.Add(vPi256, theta), vInvSpan256)), Vector256<int>.Zero), vMaskFF256).StoreUnsafe(ref q3Ref);
                        Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Avx.Multiply(Avx.Subtract(vTwoPi256, theta), vInvSpan256)), Vector256<int>.Zero), vMaskFF256).StoreUnsafe(ref q4Ref);

                        int mxBase = twoCxInt - 1 - px;
                        for (int k = 0; k < 8; k++)
                        {
                            int rxk = px + k;
                            int lxk = mxBase - k;
                            if (!sameRow)
                            {
                                uint c4 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q4Ref, k));
                                uint c3 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q3Ref, k));
                                uint c1 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q1Ref, k));
                                uint c2 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q2Ref, k));
                                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rxk << 2))) = c4;
                                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (rxk << 2))) = c1;
                                if (lxk != rxk)
                                {
                                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lxk << 2))) = c3;
                                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (lxk << 2))) = c2;
                                }
                            }
                            else
                            {
                                uint c1 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q1Ref, k));
                                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rxk << 2))) = c1;
                                if (lxk != rxk)
                                {
                                    uint c2 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q2Ref, k));
                                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lxk << 2))) = c2;
                                }
                            }
                        }
                    }
                }

                if (useVec128 && innerR - px >= 4)
                {
                    px = ShadeSymmetricInteriorVector128(
                        ref dstBase, ref lutRef, ref q1Ref, ref q2Ref, ref q3Ref, ref q4Ref,
                        topRowOff, botRowOff, px, innerR, twoCxInt, sameRow, cx, ay, invSpan255);
                }

                for (; px < innerR; px++)
                {
                    float ax = (px + 0.5f) - cx;
                    float theta = FastAtan2Scalar(ay, ax);
                    int mx = twoCxInt - 1 - px;
                    WriteSymmetricQuadPixel(ref dstBase, ref lutRef, topRowOff, botRowOff, px, mx, sameRow, theta, invSpan255);
                }

                int fringeStart = innerR;
                int fringeLen = outerR - fringeStart;
                if (fringeLen > 0)
                {
                    float[]? rented = null;
                    try
                    {
                        Span<float> cov = fringeLen <= 64
                            ? fringeCov[..fringeLen]
                            : (rented = ArrayPool<float>.Shared.Rent(fringeLen)).AsSpan(0, fringeLen);
                        ComputeAnalyticFringeCoverage(cov, fringeStart, subLeft[..hitCount], subRight[..hitCount], invSub);
                        BlendSymmetricFringe4(buffer, ref dstBase, ref lutRef, topRowOff, botRowOff, fringeStart, twoCxInt, sameRow, cx, ay, invSpan255, cov);
                    }
                    finally
                    {
                        if (rented is not null) ArrayPool<float>.Shared.Return(rented);
                    }
                }
                continue;
            }

            // Cap / polar rows: compute coverage on right half and mirror across X and Y
            int capLen = outerR - rightStartX;
            if (capLen <= 0) continue;
            float[]? rentedCap = null;
            try
            {
                Span<float> capCov = capLen <= 64
                    ? fringeCov[..capLen]
                    : (rentedCap = ArrayPool<float>.Shared.Rent(capLen)).AsSpan(0, capLen);
                ComputeAnalyticFringeCoverage(capCov, rightStartX, subLeft[..hitCount], subRight[..hitCount], invSub);
                BlendSymmetricFringe4(buffer, ref dstBase, ref lutRef, topRowOff, botRowOff, rightStartX, twoCxInt, sameRow, cx, ay, invSpan255, capCov);
            }
            finally
            {
                if (rentedCap is not null) ArrayPool<float>.Shared.Return(rentedCap);
            }
        }

        return true;
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 4 像素對稱扇形漸層第一象限內部區間著色核心（回傳已完成之右半 X 座標）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ShadeSymmetricInteriorVector128(
        ref byte dstBase,
        ref uint lutRef,
        ref int q1Ref,
        ref int q2Ref,
        ref int q3Ref,
        ref int q4Ref,
        int topRowOff,
        int botRowOff,
        int pxStart,
        int innerR,
        int twoCxInt,
        bool sameRow,
        float cx,
        float ay,
        float invSpan255)
    {
        Vector128<float> vPi = Vector128.Create(MathF.PI);
        Vector128<float> vTwoPi = Vector128.Create(2f * MathF.PI);
        Vector128<float> vInvSpan = Vector128.Create(invSpan255);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<float> vStep4 = Vector128.Create(4f);
        Vector128<float> vAy = Vector128.Create(ay);
        Vector128<float> vAx = Vector128.Create((pxStart + 0.5f) - cx) + LaneOffsets4;

        int px = pxStart;
        int lim4 = innerR - 3;
        for (; px < lim4; px += 4, vAx += vStep4)
        {
            Vector128<float> theta = FastAtan2FirstQuadrantVector128(vAy, vAx);
            Vector128.ConvertToInt32(Vector128.Floor(Vector128.MinNative(Vector128.MaxNative(theta * vInvSpan, vZero), v255))).StoreUnsafe(ref q1Ref);
            Vector128.ConvertToInt32(Vector128.Floor(Vector128.MinNative(Vector128.MaxNative((vPi - theta) * vInvSpan, vZero), v255))).StoreUnsafe(ref q2Ref);
            Vector128.ConvertToInt32(Vector128.Floor(Vector128.MinNative(Vector128.MaxNative((vPi + theta) * vInvSpan, vZero), v255))).StoreUnsafe(ref q3Ref);
            Vector128.ConvertToInt32(Vector128.Floor(Vector128.MinNative(Vector128.MaxNative((vTwoPi - theta) * vInvSpan, vZero), v255))).StoreUnsafe(ref q4Ref);

            int mxBase = twoCxInt - 1 - px;
            for (int k = 0; k < 4; k++)
            {
                int rxk = px + k;
                int lxk = mxBase - k;
                if (!sameRow)
                {
                    uint c4 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q4Ref, k));
                    uint c3 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q3Ref, k));
                    uint c1 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q1Ref, k));
                    uint c2 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q2Ref, k));
                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rxk << 2))) = c4;
                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (rxk << 2))) = c1;
                    if (lxk != rxk)
                    {
                        Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lxk << 2))) = c3;
                        Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (lxk << 2))) = c2;
                    }
                }
                else
                {
                    uint c1 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q1Ref, k));
                    Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rxk << 2))) = c1;
                    if (lxk != rxk)
                    {
                        uint c2 = Unsafe.Add(ref lutRef, Unsafe.Add(ref q2Ref, k));
                        Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lxk << 2))) = c2;
                    }
                }
            }
        }
        return px;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSymmetricQuadPixel(
        ref byte dstBase, ref uint lutRef, int topRowOff, int botRowOff, int rx, int lx, bool sameRow, float theta, float invSpan255)
    {
        int i1 = Math.Clamp((int)(theta * invSpan255), 0, 255);
        int i2 = Math.Clamp((int)((MathF.PI - theta) * invSpan255), 0, 255);
        if (!sameRow)
        {
            int i3 = Math.Clamp((int)((MathF.PI + theta) * invSpan255), 0, 255);
            int i4 = Math.Clamp((int)(((2f * MathF.PI) - theta) * invSpan255), 0, 255);
            Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rx << 2))) = Unsafe.Add(ref lutRef, i4);
            Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (rx << 2))) = Unsafe.Add(ref lutRef, i1);
            if (lx != rx)
            {
                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lx << 2))) = Unsafe.Add(ref lutRef, i3);
                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, botRowOff + (lx << 2))) = Unsafe.Add(ref lutRef, i2);
            }
        }
        else
        {
            Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (rx << 2))) = Unsafe.Add(ref lutRef, i1);
            if (lx != rx)
                Unsafe.As<byte, uint>(ref Unsafe.Add(ref dstBase, topRowOff + (lx << 2))) = Unsafe.Add(ref lutRef, i2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendSymmetricFringe4(
        byte[] buffer, ref byte dstBase, ref uint lutRef, int topRowOff, int botRowOff,
        int xStart, int twoCxInt, bool sameRow, float cx, float ay, float invSpan255, ReadOnlySpan<float> cov)
    {
        for (int k = 0; k < cov.Length; k++)
        {
            float c = cov[k];
            if (c <= 0.002f) continue;
            int rx = xStart + k;
            int lx = twoCxInt - 1 - rx;
            float theta = FastAtan2Scalar(ay, (rx + 0.5f) - cx);
            if (c >= 0.998f)
            {
                WriteSymmetricQuadPixel(ref dstBase, ref lutRef, topRowOff, botRowOff, rx, lx, sameRow, theta, invSpan255);
                continue;
            }
            int sa = (int)MathF.Round(c * 255f);
            if (sa <= 0) continue;
            int i1 = Math.Clamp((int)(theta * invSpan255), 0, 255);
            int i2 = Math.Clamp((int)((MathF.PI - theta) * invSpan255), 0, 255);
            if (!sameRow)
            {
                int i3 = Math.Clamp((int)((MathF.PI + theta) * invSpan255), 0, 255);
                int i4 = Math.Clamp((int)(((2f * MathF.PI) - theta) * invSpan255), 0, 255);
                BlendSweepPixelFast(buffer, ref dstBase, topRowOff + (rx << 2), Unsafe.Add(ref lutRef, i4), sa);
                BlendSweepPixelFast(buffer, ref dstBase, botRowOff + (rx << 2), Unsafe.Add(ref lutRef, i1), sa);
                if (lx != rx)
                {
                    BlendSweepPixelFast(buffer, ref dstBase, topRowOff + (lx << 2), Unsafe.Add(ref lutRef, i3), sa);
                    BlendSweepPixelFast(buffer, ref dstBase, botRowOff + (lx << 2), Unsafe.Add(ref lutRef, i2), sa);
                }
            }
            else
            {
                BlendSweepPixelFast(buffer, ref dstBase, topRowOff + (rx << 2), Unsafe.Add(ref lutRef, i1), sa);
                if (lx != rx)
                    BlendSweepPixelFast(buffer, ref dstBase, topRowOff + (lx << 2), Unsafe.Add(ref lutRef, i2), sa);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendSweepPixelFast(byte[] buffer, ref byte dstBase, int di, uint pk, int sa)
    {
        ref byte dp = ref Unsafe.Add(ref dstBase, di);
        if (Unsafe.Add(ref dp, 3) == 255)
        {
            int inv = 255 - sa;
            int r = ((byte)pk * sa) + (dp * inv) + 128;
            int g = ((byte)(pk >> 8) * sa) + (Unsafe.Add(ref dp, 1) * inv) + 128;
            int b = ((byte)(pk >> 16) * sa) + (Unsafe.Add(ref dp, 2) * inv) + 128;
            dp = (byte)((r + (r >> 8)) >> 8);
            Unsafe.Add(ref dp, 1) = (byte)((g + (g >> 8)) >> 8);
            Unsafe.Add(ref dp, 2) = (byte)((b + (b >> 8)) >> 8);
        }
        else
        {
            PixelBlender.BlendRgba8888(buffer, di, new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), (byte)Math.Clamp(sa, 0, 255)), BlendMode.SrcOver);
        }
    }
}

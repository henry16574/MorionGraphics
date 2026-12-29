using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private const int MaxQ8GaussianRadius = 10;

    /// <summary>
    /// 中半徑（3.0 &lt;= σ &lt; 5.0）2× 高斯金字塔降採樣搭配精確對稱 Q8 垂直高斯捲積＋16×16 暫存器轉置：
    /// 全程 <see cref="ArrayPool{T}"/> 池化、無 unsafe、防 2 次方步幅 L1D 衝突、單次外提 <c>stackalloc</c>。
    /// </summary>
    internal static bool TryProcessMidSigmaPyramidGaussianBlur(
        RgbaImage src, int w, int h, float sigmaX, float sigmaY, out RgbaImage result)
    {
        result = null!;
        byte[] dst = GC.AllocateUninitializedArray<byte>(w * h * 4);
        if (!TryProcessMidSigmaPyramidGaussianBlurInto(
                src.RgbaPixels, w, h, src.HasNonOpaqueAlpha, sigmaX, sigmaY, dst, out bool outHasAlpha))
        {
            return false;
        }
        result = new RgbaImage(w, h, dst, outHasAlpha);
        return true;
    }

    internal static bool TryProcessMidSigmaPyramidGaussianBlurInto(
        byte[] srcBytes, int w, int h, bool srcHasAlpha,
        float sigmaX, float sigmaY, byte[] dstBytes, out bool outHasAlpha)
    {
        outHasAlpha = srcHasAlpha;
        if ((!Avx512BW.IsSupported && !Avx2.IsSupported && !(Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)) ||
            w < 64 || h < 64 || sigmaX > 24f || sigmaY > 24f)
        {
            return false;
        }

        bool decX = sigmaX >= 3.0f && w >= 64;
        bool decY = sigmaY >= 3.0f && h >= 64;
        if (!decX && !decY) return false;

        int dw = decX ? (w + 1) >> 1 : w;
        int dh = decY ? (h + 1) >> 1 : h;
        if (dw < 16 || dh < 16) return false;

        float sxPrime = decX ? MathF.Sqrt(MathF.Max(0.25f, (sigmaX * sigmaX) - 0.5f)) * 0.5f : sigmaX;
        float syPrime = decY ? MathF.Sqrt(MathF.Max(0.25f, (sigmaY * sigmaY) - 0.5f)) * 0.5f : sigmaY;
        if (sxPrime > 3.2f || syPrime > 3.2f) return false;

        int fullBytes = w * h * 4;
        int downBytes = dw * dh * 4;
        if (srcBytes.Length < fullBytes || dstBytes.Length < fullBytes) return false;

        Span<ushort> weightsX = stackalloc ushort[MaxQ8GaussianRadius + 1];
        Span<ushort> weightsY = stackalloc ushort[MaxQ8GaussianRadius + 1];
        BuildSymmetricGaussianWeightsQ8(sxPrime, weightsX, out int radX);
        BuildSymmetricGaussianWeightsQ8(syPrime, weightsY, out int radY);

        int midStride = ((dh & 63) == 0) ? (dh + 16) * 4 : dh * 4;
        byte[] downBuf = ArrayPool<byte>.Shared.Rent(downBytes);
        byte[] blurDownBuf = ArrayPool<byte>.Shared.Rent(downBytes);
        byte[] midT = ArrayPool<byte>.Shared.Rent(dw * midStride);

        try
        {
            if (decX && decY)
            {
                DownsampleBox2x2(srcBytes, w, h, downBuf, dw, dh, premultiply: srcHasAlpha);
            }
            else if (decX)
            {
                DownsampleBox2x1(srcBytes, w, h, downBuf, dw, premultiply: srcHasAlpha);
            }
            else
            {
                DownsampleBox1x2(srcBytes, w, h, downBuf, dh, premultiply: srcHasAlpha);
            }

            bool useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported;
            bool useAvx2 = !useAvx512 && Avx2.IsSupported;
            int srcStride1 = dw * 4;
            int dstStride2 = dw * 4;

            // Pass 1: downBuf[dw x dh] -> midT[dh x dw] (vertical Gaussian Y + transpose)
            RunSymmetricQ8Pass(downBuf, srcStride1, midT, midStride, dw, dh, weightsY, radY, forceOpaqueAlpha: false, useAvx512, useAvx2);
            // Pass 2: midT[dh x dw] -> blurDownBuf[dw x dh] (vertical Gaussian X + transpose)
            RunSymmetricQ8Pass(midT, midStride, blurDownBuf, dstStride2, dh, dw, weightsX, radX, forceOpaqueAlpha: !srcHasAlpha, useAvx512, useAvx2);

            if (decX && decY)
            {
                outHasAlpha = UpsampleBilinear2x2(blurDownBuf, dw, dh, dstBytes, w, h, unpremultiply: srcHasAlpha);
            }
            else if (decX)
            {
                outHasAlpha = UpsampleLinearX2(blurDownBuf, dw, dh, dstBytes, w, unpremultiply: srcHasAlpha);
            }
            else
            {
                outHasAlpha = UpsampleLinearY2(blurDownBuf, dw, dh, dstBytes, h, unpremultiply: srcHasAlpha);
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(midT);
            ArrayPool<byte>.Shared.Return(blurDownBuf);
            ArrayPool<byte>.Shared.Return(downBuf);
        }
    }

    /// <summary>零 LOH 高斯模糊快速分派入口：依序嘗試大/中半徑金字塔與融合轉置三階段 Box Blur。</summary>
    internal static bool TryProcessGaussianBlurInto(
        RgbaImage src, byte[] dst, float sigmaX, float sigmaY, TileMode tile, out bool outHasAlpha)
    {
        int w = src.Width;
        int h = src.Height;
        int n = w * h;
        int totalBytes = n * 4;
        if (dst.Length < totalBytes)
        {
            outHasAlpha = false;
            return false;
        }

        if (sigmaX <= 0.05f && sigmaY <= 0.05f)
        {
            src.RgbaPixels.AsSpan(0, totalBytes).CopyTo(dst);
            outHasAlpha = src.HasNonOpaqueAlpha;
            return true;
        }

        if (tile == TileMode.Clamp && w >= 64 && h >= 64 && sigmaX <= 24f && sigmaY <= 24f)
        {
            if ((sigmaX >= 7.5f || sigmaY >= 7.5f) &&
                TryProcessTwoLevelPyramidGaussianBlurInto(src, w, h, sigmaX, sigmaY, dst, out outHasAlpha))
            {
                return true;
            }

            if ((sigmaX >= 5.0f || sigmaY >= 5.0f) &&
                TryProcessPyramidGaussianBlurInto(src, w, h, sigmaX, sigmaY, dst, out outHasAlpha))
            {
                return true;
            }

            if ((sigmaX >= 3.0f || sigmaY >= 3.0f) &&
                TryProcessMidSigmaPyramidGaussianBlurInto(src.RgbaPixels, w, h, src.HasNonOpaqueAlpha, sigmaX, sigmaY, dst, out outHasAlpha))
            {
                return true;
            }
        }

        if (tile == TileMode.Clamp && sigmaX >= 1.5f && sigmaY >= 1.5f &&
            sigmaX <= 16f && sigmaY <= 16f && w >= 16 && h >= 16 && n >= 4096)
        {
            if (!src.HasNonOpaqueAlpha)
            {
                ComputeBoxRadii3Pass(sigmaX, out int rx0, out int rx1, out int rx2);
                ComputeBoxRadii3Pass(sigmaY, out int ry0, out int ry1, out int ry2);
                rx0 = Math.Min(rx0, w - 1); rx1 = Math.Min(rx1, w - 1); rx2 = Math.Min(rx2, w - 1);
                ry0 = Math.Min(ry0, h - 1); ry1 = Math.Min(ry1, h - 1); ry2 = Math.Min(ry2, h - 1);
                if (TryProcessFusedTranspose3PassBoxBlurInto(
                        src.RgbaPixels, dst, w, h, rx0, rx1, rx2, ry0, ry1, ry2, forceOpaqueAlpha: true))
                {
                    outHasAlpha = false;
                    return true;
                }
            }
            else if (TryProcessTranslucentFusedBoxBlurInto(src, w, h, sigmaX, sigmaY, dst, out outHasAlpha))
            {
                return true;
            }
        }

        outHasAlpha = false;
        return false;
    }

    internal static void BuildSymmetricGaussianWeightsQ8(float sigma, Span<ushort> weights, out int radius)
    {
        weights.Clear();
        if (sigma <= 0.05f)
        {
            weights[0] = 256;
            radius = 0;
            return;
        }

        int r = Math.Clamp((int)MathF.Ceiling(3.0f * sigma), 1, MaxQ8GaussianRadius);
        Span<float> raw = stackalloc float[MaxQ8GaussianRadius + 1];
        float invTwoSigmaSq = 1f / (2f * sigma * sigma);
        float sum = 1f;
        raw[0] = 1f;
        for (int k = 1; k <= r; k++)
        {
            float v = MathF.Exp(-(k * k) * invTwoSigmaSq);
            raw[k] = v;
            sum += 2f * v;
        }

        float scale = 256f / sum;
        int intSum = 0;
        for (int k = 0; k <= r; k++)
        {
            int wq = (int)MathF.Round(raw[k] * scale);
            weights[k] = (ushort)Math.Clamp(wq, 0, 256);
            intSum += k == 0 ? weights[k] : 2 * weights[k];
        }

        // 吸收捨入誤差使 w[0] + 2*sum(w[1..r]) == 256（零 DC 漂移且保證 255*256+128 <= 65535）
        int diff = 256 - intSum;
        int w0 = weights[0] + diff;
        if (w0 < 0)
        {
            weights[0] = 0;
            int rem = -w0;
            for (int k = r; k >= 1 && rem > 0; k--)
            {
                if (weights[k] > 0 && rem >= 2)
                {
                    weights[k]--;
                    rem -= 2;
                }
            }
            if (rem != 0) weights[0] = (ushort)rem;
        }
        else
        {
            weights[0] = (ushort)w0;
        }

        while (r > 0 && weights[r] == 0) r--;
        radius = r;
    }

    private static void RunSymmetricQ8Pass(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int width, int height, ReadOnlySpan<ushort> weights, int radius,
        bool forceOpaqueAlpha, bool useAvx512, bool useAvx2)
    {
        if (!useAvx512 && !useAvx2)
        {
            RunSymmetricQ8PassVector128(src, srcStride, dstT, dstStride, width, height, weights, radius, forceOpaqueAlpha);
            return;
        }
        int fullStrips = width >> 4;
        bool hasTail = (width & 15) != 0;
        int maxWorkers = MorionExecutionOptions.EnableIntraImageMultiThreading
            ? MorionExecutionOptions.ResolveHalfCoreWorkerCount()
            : 1;
        int workers = Math.Min(fullStrips, maxWorkers);

        if (workers <= 1 || width * height < 32768)
        {
            Span<uint> tileSpan = stackalloc uint[256];
            if (useAvx512)
            {
                for (int s = 0; s < fullStrips; s++)
                    SymmetricQ8StripAvx512(src, srcStride, dstT, dstStride, height, s << 4, weights, radius, forceOpaqueAlpha, tileSpan);
                if (hasTail)
                    SymmetricQ8StripAvx512(src, srcStride, dstT, dstStride, height, width - 16, weights, radius, forceOpaqueAlpha, tileSpan);
            }
            else
            {
                for (int s = 0; s < fullStrips; s++)
                    SymmetricQ8StripAvx2(src, srcStride, dstT, dstStride, height, s << 4, weights, radius, forceOpaqueAlpha, tileSpan);
                if (hasTail)
                    SymmetricQ8StripAvx2(src, srcStride, dstT, dstStride, height, width - 16, weights, radius, forceOpaqueAlpha, tileSpan);
            }
            return;
        }

        RunSymmetricQ8PassParallel(
            src, srcStride, dstT, dstStride, width, height, fullStrips, hasTail,
            weights[..(radius + 1)].ToArray(), radius, forceOpaqueAlpha, useAvx512, workers);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunSymmetricQ8PassParallel(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int width, int height, int fullStrips, bool hasTail,
        ushort[] wArr, int radius, bool forceOpaqueAlpha, bool useAvx512, int workers)
    {
        int baseStrips = fullStrips / workers;
        int extra = fullStrips % workers;
        Parallel.For(0, workers, worker =>
        {
            Span<uint> tileSpan = stackalloc uint[256];
            int s0 = (worker * baseStrips) + Math.Min(worker, extra);
            int s1 = s0 + baseStrips + (worker < extra ? 1 : 0);
            if (useAvx512)
            {
                for (int s = s0; s < s1; s++)
                    SymmetricQ8StripAvx512(src, srcStride, dstT, dstStride, height, s << 4, wArr, radius, forceOpaqueAlpha, tileSpan);
                if (hasTail && worker == workers - 1)
                    SymmetricQ8StripAvx512(src, srcStride, dstT, dstStride, height, width - 16, wArr, radius, forceOpaqueAlpha, tileSpan);
            }
            else
            {
                for (int s = s0; s < s1; s++)
                    SymmetricQ8StripAvx2(src, srcStride, dstT, dstStride, height, s << 4, wArr, radius, forceOpaqueAlpha, tileSpan);
                if (hasTail && worker == workers - 1)
                    SymmetricQ8StripAvx2(src, srcStride, dstT, dstStride, height, width - 16, wArr, radius, forceOpaqueAlpha, tileSpan);
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SymmetricQ8StripAvx512(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int height, int stripX, ReadOnlySpan<ushort> weights, int radius,
        bool forceOpaqueAlpha, Span<uint> tileSpan)
    {
        Vector512<ushort> vBias = Vector512.Create((ushort)128);
        Vector512<ushort> vW0 = Vector512.Create(weights[0]);
        Vector512<uint> vAlpha = forceOpaqueAlpha ? Vector512.Create(0xFF000000u) : Vector512<uint>.Zero;

        ref uint tile = ref MemoryMarshal.GetReference(tileSpan);
        ref byte sCol = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), stripX * 4);
        ref byte dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstT), stripX * dstStride);
        ref ushort wRef = ref MemoryMarshal.GetReference(weights);

        int proEnd = Math.Min(radius, height);
        int intEnd = height - radius - 1;
        if (intEnd < proEnd) intEnd = proEnd - 1;

        int y = 0;
        for (; y < proEnd; y++)
        {
            Load16Pixels512(ref Unsafe.Add(ref sCol, y * srcStride), out Vector512<ushort> cLo, out Vector512<ushort> cHi);
            Vector512<ushort> accLo = (cLo * vW0) + vBias;
            Vector512<ushort> accHi = (cHi * vW0) + vBias;
            for (int k = 1; k <= radius; k++)
            {
                Vector512<ushort> wk = Vector512.Create(Unsafe.Add(ref wRef, k));
                int ym = y - k; if (ym < 0) ym = 0;
                int yp = y + k; if (yp >= height) yp = height - 1;
                Load16Pixels512(ref Unsafe.Add(ref sCol, ym * srcStride), out Vector512<ushort> mLo, out Vector512<ushort> mHi);
                Load16Pixels512(ref Unsafe.Add(ref sCol, yp * srcStride), out Vector512<ushort> pLo, out Vector512<ushort> pHi);
                accLo += (mLo + pLo) * wk;
                accHi += (mHi + pHi) * wk;
            }
            StoreQ8TileRow512(accLo, accHi, vAlpha, ref tile, ref dBase, dstStride, y);
        }

        for (; y <= intEnd; y++)
        {
            int yOff = y * srcStride;
            Load16Pixels512(ref Unsafe.Add(ref sCol, yOff), out Vector512<ushort> cLo, out Vector512<ushort> cHi);
            Vector512<ushort> accLo = (cLo * vW0) + vBias;
            Vector512<ushort> accHi = (cHi * vW0) + vBias;
            for (int k = 1; k <= radius; k++)
            {
                int dk = k * srcStride;
                Vector512<ushort> wk = Vector512.Create(Unsafe.Add(ref wRef, k));
                Load16Pixels512(ref Unsafe.Add(ref sCol, yOff - dk), out Vector512<ushort> mLo, out Vector512<ushort> mHi);
                Load16Pixels512(ref Unsafe.Add(ref sCol, yOff + dk), out Vector512<ushort> pLo, out Vector512<ushort> pHi);
                accLo += (mLo + pLo) * wk;
                accHi += (mHi + pHi) * wk;
            }
            StoreQ8TileRow512(accLo, accHi, vAlpha, ref tile, ref dBase, dstStride, y);
        }

        for (; y < height; y++)
        {
            Load16Pixels512(ref Unsafe.Add(ref sCol, y * srcStride), out Vector512<ushort> cLo, out Vector512<ushort> cHi);
            Vector512<ushort> accLo = (cLo * vW0) + vBias;
            Vector512<ushort> accHi = (cHi * vW0) + vBias;
            for (int k = 1; k <= radius; k++)
            {
                Vector512<ushort> wk = Vector512.Create(Unsafe.Add(ref wRef, k));
                int ym = y - k; if (ym < 0) ym = 0;
                int yp = y + k; if (yp >= height) yp = height - 1;
                Load16Pixels512(ref Unsafe.Add(ref sCol, ym * srcStride), out Vector512<ushort> mLo, out Vector512<ushort> mHi);
                Load16Pixels512(ref Unsafe.Add(ref sCol, yp * srcStride), out Vector512<ushort> pLo, out Vector512<ushort> pHi);
                accLo += (mLo + pLo) * wk;
                accHi += (mHi + pHi) * wk;
            }
            StoreQ8TileRow512(accLo, accHi, vAlpha, ref tile, ref dBase, dstStride, y);
        }

        FlushTailRows(ref tile, ref dBase, dstStride, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreQ8TileRow512(
        Vector512<ushort> accLo, Vector512<ushort> accHi, Vector512<uint> vAlpha,
        ref uint tile, ref byte dBase, int dstStride, int y)
    {
        Vector512<ushort> qLo = Avx512BW.ShiftRightLogical(accLo, 8);
        Vector512<ushort> qHi = Avx512BW.ShiftRightLogical(accHi, 8);
        Vector512<uint> packed = Vector512.Create(
            Avx512BW.ConvertToVector256Byte(qLo),
            Avx512BW.ConvertToVector256Byte(qHi)).AsUInt32() | vAlpha;
        int rowInTile = y & 15;
        packed.StoreUnsafe(ref tile, (nuint)(rowInTile * 16));
        if (rowInTile == 15)
        {
            TransposeAndStore16x16Avx512(ref tile, ref Unsafe.Add(ref dBase, (y - 15) * 4), dstStride);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SymmetricQ8StripAvx2(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int height, int stripX, ReadOnlySpan<ushort> weights, int radius,
        bool forceOpaqueAlpha, Span<uint> tileSpan)
    {
        Vector256<ushort> vBias = Vector256.Create((ushort)128);
        Vector256<ushort> vW0 = Vector256.Create(weights[0]);
        Vector256<uint> vAlpha = forceOpaqueAlpha ? Vector256.Create(0xFF000000u) : Vector256<uint>.Zero;

        ref uint tile = ref MemoryMarshal.GetReference(tileSpan);
        ref byte sCol = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), stripX * 4);
        ref byte dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstT), stripX * dstStride);
        ref ushort wRef = ref MemoryMarshal.GetReference(weights);

        for (int y = 0; y < height; y++)
        {
            Load16Pixels256(ref Unsafe.Add(ref sCol, y * srcStride), out Vector256<ushort> c0, out Vector256<ushort> c1, out Vector256<ushort> c2, out Vector256<ushort> c3);
            Vector256<ushort> a0 = (c0 * vW0) + vBias;
            Vector256<ushort> a1 = (c1 * vW0) + vBias;
            Vector256<ushort> a2 = (c2 * vW0) + vBias;
            Vector256<ushort> a3 = (c3 * vW0) + vBias;

            for (int k = 1; k <= radius; k++)
            {
                Vector256<ushort> wk = Vector256.Create(Unsafe.Add(ref wRef, k));
                int ym = y - k; if (ym < 0) ym = 0;
                int yp = y + k; if (yp >= height) yp = height - 1;
                Load16Pixels256(ref Unsafe.Add(ref sCol, ym * srcStride), out Vector256<ushort> m0, out Vector256<ushort> m1, out Vector256<ushort> m2, out Vector256<ushort> m3);
                Load16Pixels256(ref Unsafe.Add(ref sCol, yp * srcStride), out Vector256<ushort> p0, out Vector256<ushort> p1, out Vector256<ushort> p2, out Vector256<ushort> p3);
                a0 += (m0 + p0) * wk;
                a1 += (m1 + p1) * wk;
                a2 += (m2 + p2) * wk;
                a3 += (m3 + p3) * wk;
            }

            Vector128<byte> loB = Sse2.PackUnsignedSaturate(Avx2.ShiftRightLogical(a0, 8).GetLower().AsInt16(), Avx2.ShiftRightLogical(a0, 8).GetUpper().AsInt16());
            Vector128<byte> mlB = Sse2.PackUnsignedSaturate(Avx2.ShiftRightLogical(a1, 8).GetLower().AsInt16(), Avx2.ShiftRightLogical(a1, 8).GetUpper().AsInt16());
            Vector128<byte> mhB = Sse2.PackUnsignedSaturate(Avx2.ShiftRightLogical(a2, 8).GetLower().AsInt16(), Avx2.ShiftRightLogical(a2, 8).GetUpper().AsInt16());
            Vector128<byte> hiB = Sse2.PackUnsignedSaturate(Avx2.ShiftRightLogical(a3, 8).GetLower().AsInt16(), Avx2.ShiftRightLogical(a3, 8).GetUpper().AsInt16());
            int rowInTile = y & 15;
            nuint rOff = (nuint)(rowInTile * 16);
            (Vector256.Create(loB, mlB).AsUInt32() | vAlpha).StoreUnsafe(ref tile, rOff);
            (Vector256.Create(mhB, hiB).AsUInt32() | vAlpha).StoreUnsafe(ref tile, rOff + 8);
            if (rowInTile == 15)
            {
                TransposeAndStore16x16Avx2(ref tile, ref Unsafe.Add(ref dBase, (y - 15) * 4), dstStride);
            }
        }

        FlushTailRows(ref tile, ref dBase, dstStride, height);
    }

    // ──────────────────────── Cross-Platform Vector128<T> Q8 Symmetric Gaussian ────────────────────────

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void RunSymmetricQ8PassVector128(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int width, int height, ReadOnlySpan<ushort> weights, int radius, bool forceOpaqueAlpha)
    {
        if (width < 4 || height <= 0 || radius < 0 || weights.Length <= radius) return;
        int fullStrips = width >> 2;
        bool hasTail = (width & 3) != 0;
        int maxWorkers = MorionExecutionOptions.EnableIntraImageMultiThreading
            ? MorionExecutionOptions.ResolveHalfCoreWorkerCount()
            : 1;
        int workers = Math.Min(fullStrips, maxWorkers);

        if (workers <= 1 || width * height < 32768)
        {
            Span<uint> tileSpan = stackalloc uint[16];
            for (int s = 0; s < fullStrips; s++)
                SymmetricQ8StripVector128(src, srcStride, dstT, dstStride, height, s << 2, weights, radius, forceOpaqueAlpha, tileSpan);
            if (hasTail)
                SymmetricQ8StripVector128(src, srcStride, dstT, dstStride, height, width - 4, weights, radius, forceOpaqueAlpha, tileSpan);
            return;
        }

        RunSymmetricQ8PassVector128Parallel(
            src, srcStride, dstT, dstStride, width, height, fullStrips, hasTail,
            weights[..(radius + 1)].ToArray(), radius, forceOpaqueAlpha, workers);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunSymmetricQ8PassVector128Parallel(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int width, int height, int fullStrips, bool hasTail,
        ushort[] wArr, int radius, bool forceOpaqueAlpha, int workers)
    {
        int baseStrips = fullStrips / workers;
        int extra = fullStrips % workers;
        Parallel.For(0, workers, worker =>
        {
            Span<uint> tileSpan = stackalloc uint[16];
            int s0 = (worker * baseStrips) + Math.Min(worker, extra);
            int s1 = s0 + baseStrips + (worker < extra ? 1 : 0);
            for (int s = s0; s < s1; s++)
                SymmetricQ8StripVector128(src, srcStride, dstT, dstStride, height, s << 2, wArr, radius, forceOpaqueAlpha, tileSpan);
            if (hasTail && worker == workers - 1)
                SymmetricQ8StripVector128(src, srcStride, dstT, dstStride, height, width - 4, wArr, radius, forceOpaqueAlpha, tileSpan);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SymmetricQ8StripVector128(
        byte[] src, int srcStride, byte[] dstT, int dstStride,
        int height, int stripX, ReadOnlySpan<ushort> weights, int radius,
        bool forceOpaqueAlpha, Span<uint> tileSpan)
    {
        Vector128<ushort> vBias = Vector128.Create((ushort)128);
        Vector128<ushort> vW0 = Vector128.Create(weights[0]);
        Vector128<uint> vAlpha = forceOpaqueAlpha ? Vector128.Create(0xFF000000u) : Vector128<uint>.Zero;

        ref uint tile = ref MemoryMarshal.GetReference(tileSpan);
        ref byte sCol = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), stripX * 4);
        ref byte dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstT), stripX * dstStride);
        ref ushort wRef = ref MemoryMarshal.GetReference(weights);

        for (int y = 0; y < height; y++)
        {
            Vector128<byte> center = Vector128.LoadUnsafe(ref Unsafe.Add(ref sCol, y * srcStride));
            Vector128<ushort> accLo = (PyrWidenLoU8ToU16(center) * vW0) + vBias;
            Vector128<ushort> accHi = (PyrWidenHiU8ToU16(center) * vW0) + vBias;
            for (int k = 1; k <= radius; k++)
            {
                Vector128<ushort> wk = Vector128.Create(Unsafe.Add(ref wRef, k));
                int ym = y - k; if (ym < 0) ym = 0;
                int yp = y + k; if (yp >= height) yp = height - 1;
                Vector128<byte> pm = Vector128.LoadUnsafe(ref Unsafe.Add(ref sCol, ym * srcStride));
                Vector128<byte> pp = Vector128.LoadUnsafe(ref Unsafe.Add(ref sCol, yp * srcStride));
                accLo += (PyrWidenLoU8ToU16(pm) + PyrWidenLoU8ToU16(pp)) * wk;
                accHi += (PyrWidenHiU8ToU16(pm) + PyrWidenHiU8ToU16(pp)) * wk;
            }
            Vector128<uint> packed = PyrPackU16ToU8Sat(
                Vector128.ShiftRightLogical(accLo, 8),
                Vector128.ShiftRightLogical(accHi, 8)).AsUInt32() | vAlpha;
            int rowInTile = y & 3;
            packed.StoreUnsafe(ref tile, (nuint)(rowInTile * 4));
            if (rowInTile == 3)
            {
                TransposeAndStore4x4Vector128(ref tile, ref Unsafe.Add(ref dBase, (y - 3) * 4), dstStride);
            }
        }

        int rem = height & 3;
        if (rem != 0)
        {
            int yBase = height - rem;
            for (int r = 0; r < rem; r++)
            {
                int dy = yBase + r;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dBase, dy * 4), Unsafe.Add(ref tile, (r * 4)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dBase, dstStride + (dy * 4)), Unsafe.Add(ref tile, (r * 4) + 1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dBase, (2 * dstStride) + (dy * 4)), Unsafe.Add(ref tile, (r * 4) + 2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dBase, (3 * dstStride) + (dy * 4)), Unsafe.Add(ref tile, (r * 4) + 3));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeAndStore4x4Vector128(ref uint tile, ref byte dst, int dstStride)
    {
        Vector128<int> r0 = Vector128.LoadUnsafe(ref tile, 0).AsInt32();
        Vector128<int> r1 = Vector128.LoadUnsafe(ref tile, 4).AsInt32();
        Vector128<int> r2 = Vector128.LoadUnsafe(ref tile, 8).AsInt32();
        Vector128<int> r3 = Vector128.LoadUnsafe(ref tile, 12).AsInt32();
        Vector128<int> t0 = Sse2.IsSupported ? Sse2.UnpackLow(r0, r1) : Vector128.Create(r0.GetElement(0), r1.GetElement(0), r0.GetElement(1), r1.GetElement(1));
        Vector128<int> t1 = Sse2.IsSupported ? Sse2.UnpackHigh(r0, r1) : Vector128.Create(r0.GetElement(2), r1.GetElement(2), r0.GetElement(3), r1.GetElement(3));
        Vector128<int> t2 = Sse2.IsSupported ? Sse2.UnpackLow(r2, r3) : Vector128.Create(r2.GetElement(0), r3.GetElement(0), r2.GetElement(1), r3.GetElement(1));
        Vector128<int> t3 = Sse2.IsSupported ? Sse2.UnpackHigh(r2, r3) : Vector128.Create(r2.GetElement(2), r3.GetElement(2), r2.GetElement(3), r3.GetElement(3));
        Vector128<int> c0 = Sse2.IsSupported ? Sse2.UnpackLow(t0.AsInt64(), t2.AsInt64()).AsInt32() : Vector128.Create(t0.GetElement(0), t0.GetElement(1), t2.GetElement(0), t2.GetElement(1));
        Vector128<int> c1 = Sse2.IsSupported ? Sse2.UnpackHigh(t0.AsInt64(), t2.AsInt64()).AsInt32() : Vector128.Create(t0.GetElement(2), t0.GetElement(3), t2.GetElement(2), t2.GetElement(3));
        Vector128<int> c2 = Sse2.IsSupported ? Sse2.UnpackLow(t1.AsInt64(), t3.AsInt64()).AsInt32() : Vector128.Create(t1.GetElement(0), t1.GetElement(1), t3.GetElement(0), t3.GetElement(1));
        Vector128<int> c3 = Sse2.IsSupported ? Sse2.UnpackHigh(t1.AsInt64(), t3.AsInt64()).AsInt32() : Vector128.Create(t1.GetElement(2), t1.GetElement(3), t3.GetElement(2), t3.GetElement(3));
        c0.AsByte().StoreUnsafe(ref dst);
        c1.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, dstStride));
        c2.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, 2 * dstStride));
        c3.AsByte().StoreUnsafe(ref Unsafe.Add(ref dst, 3 * dstStride));
    }
}

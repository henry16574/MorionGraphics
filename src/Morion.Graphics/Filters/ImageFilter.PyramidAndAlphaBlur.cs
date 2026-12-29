using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private static readonly float[] UnpremulScale255 = BuildUnpremulScale255();

    private static float[] BuildUnpremulScale255()
    {
        float[] lut = new float[256];
        lut[0] = 0f;
        for (int a = 1; a <= 255; a++)
        {
            lut[a] = 255f / a;
        }
        return lut;
    }

    /// <summary>
    /// 可分離 2 層（4×）高斯金字塔模糊（各軸獨立判斷：σ >= 7.5 降兩層、σ >= 3.0 降一層）：
    /// 搭配精確對稱 Q8 高斯捲積（或極大半徑三階段融合 Box Blur），全程 <see cref="ArrayPool{T}"/> 池化零 GC。
    /// </summary>
    internal static bool TryProcessTwoLevelPyramidGaussianBlurInto(
        RgbaImage src, int w, int h, float sigmaX, float sigmaY, byte[] dst, out bool outHasAlpha)
    {
        outHasAlpha = src.HasNonOpaqueAlpha;
        if ((!Avx512BW.IsSupported && !Avx2.IsSupported && !(Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)) ||
            w < 128 || h < 128 || sigmaX > 24f || sigmaY > 24f || dst.Length < w * h * 4)
        {
            return false;
        }

        int lvlX = sigmaX >= 7.5f && w >= 128 ? 2 : (sigmaX >= 3.0f && w >= 64 ? 1 : 0);
        int lvlY = sigmaY >= 7.5f && h >= 128 ? 2 : (sigmaY >= 3.0f && h >= 64 ? 1 : 0);
        if (lvlX < 2 && lvlY < 2) return false;

        bool decX1 = lvlX >= 1;
        bool decY1 = lvlY >= 1;
        int w1 = decX1 ? (w + 1) >> 1 : w;
        int h1 = decY1 ? (h + 1) >> 1 : h;
        float sx1 = decX1 ? MathF.Sqrt(MathF.Max(0.25f, (sigmaX * sigmaX) - 0.5f)) * 0.5f : sigmaX;
        float sy1 = decY1 ? MathF.Sqrt(MathF.Max(0.25f, (sigmaY * sigmaY) - 0.5f)) * 0.5f : sigmaY;

        bool decX2 = lvlX == 2;
        bool decY2 = lvlY == 2;
        int w2 = decX2 ? (w1 + 1) >> 1 : w1;
        int h2 = decY2 ? (h1 + 1) >> 1 : h1;
        if (w2 < 16 || h2 < 16) return false;

        float sx2 = decX2 ? MathF.Sqrt(MathF.Max(0.25f, (sx1 * sx1) - 0.5f)) * 0.5f : sx1;
        float sy2 = decY2 ? MathF.Sqrt(MathF.Max(0.25f, (sy1 * sy1) - 0.5f)) * 0.5f : sy1;

        bool hasAlpha = src.HasNonOpaqueAlpha;
        byte[] bufL1 = ArrayPool<byte>.Shared.Rent(w1 * h1 * 4);
        byte[] bufL2 = ArrayPool<byte>.Shared.Rent(w2 * h2 * 4);
        byte[] blurL2 = ArrayPool<byte>.Shared.Rent(w2 * h2 * 4);

        try
        {
            // L0 -> L1 降採樣（僅於第一層執行預乘）
            if (decX1 && decY1) DownsampleBox2x2(src.RgbaPixels, w, h, bufL1, w1, h1, premultiply: hasAlpha);
            else if (decX1) DownsampleBox2x1(src.RgbaPixels, w, h, bufL1, w1, premultiply: hasAlpha);
            else DownsampleBox1x2(src.RgbaPixels, w, h, bufL1, h1, premultiply: hasAlpha);

            // L1 -> L2 降採樣（已預乘）
            if (decX2 && decY2) DownsampleBox2x2(bufL1, w1, h1, bufL2, w2, h2, premultiply: false);
            else if (decX2) DownsampleBox2x1(bufL1, w1, h1, bufL2, w2, premultiply: false);
            else DownsampleBox1x2(bufL1, w1, h1, bufL2, h2, premultiply: false);

            // L2 模糊
            if (sx2 <= 3.2f && sy2 <= 3.2f)
            {
                Span<ushort> weightsX = stackalloc ushort[MaxQ8GaussianRadius + 1];
                Span<ushort> weightsY = stackalloc ushort[MaxQ8GaussianRadius + 1];
                BuildSymmetricGaussianWeightsQ8(sx2, weightsX, out int radX);
                BuildSymmetricGaussianWeightsQ8(sy2, weightsY, out int radY);

                int midStride = ((h2 & 63) == 0) ? (h2 + 16) * 4 : h2 * 4;
                byte[] midT = ArrayPool<byte>.Shared.Rent(w2 * midStride);
                try
                {
                    bool useAvx512 = Avx512BW.IsSupported && Avx512F.IsSupported;
                    bool useAvx2 = !useAvx512 && Avx2.IsSupported;
                    RunSymmetricQ8Pass(bufL2, w2 * 4, midT, midStride, w2, h2, weightsY, radY, forceOpaqueAlpha: false, useAvx512, useAvx2);
                    RunSymmetricQ8Pass(midT, midStride, blurL2, w2 * 4, h2, w2, weightsX, radX, forceOpaqueAlpha: !hasAlpha, useAvx512, useAvx2);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(midT);
                }
            }
            else
            {
                if ((sx2 > 0.05f && sx2 < 1.5f) || (sy2 > 0.05f && sy2 < 1.5f))
                {
                    return false;
                }
                ComputeBoxRadii3Pass(sx2, out int rx0, out int rx1, out int rx2);
                ComputeBoxRadii3Pass(sy2, out int ry0, out int ry1, out int ry2);
                if (!TryProcessFusedTranspose3PassBoxBlurInto(
                        bufL2, blurL2, w2, h2, rx0, rx1, rx2, ry0, ry1, ry2,
                        forceOpaqueAlpha: !hasAlpha))
                {
                    return false;
                }
            }

            // L2 -> L1 升採樣（重用 bufL1，維持預乘）
            if (decX2 && decY2) UpsampleBilinear2x2(blurL2, w2, h2, bufL1, w1, h1, unpremultiply: false);
            else if (decX2) UpsampleLinearX2(blurL2, w2, h2, bufL1, w1, unpremultiply: false);
            else UpsampleLinearY2(blurL2, w2, h2, bufL1, h1, unpremultiply: false);

            // L1 -> L0 升採樣（僅於最外層執行反預乘）
            if (decX1 && decY1) outHasAlpha = UpsampleBilinear2x2(bufL1, w1, h1, dst, w, h, unpremultiply: hasAlpha);
            else if (decX1) outHasAlpha = UpsampleLinearX2(bufL1, w1, h1, dst, w, unpremultiply: hasAlpha);
            else outHasAlpha = UpsampleLinearY2(bufL1, w1, h1, dst, h, unpremultiply: hasAlpha);

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blurL2);
            ArrayPool<byte>.Shared.Return(bufL2);
            ArrayPool<byte>.Shared.Return(bufL1);
        }
    }

    /// <summary>
    /// 嘗試以可分離 2× 高斯金字塔降採樣（依軸向獨立判斷 σ >= 5.0）搭配融合轉置三階段整數 Box Blur 加速 Clamp 高斯模糊。
    /// 採池化中間緩衝、融合 AVX2 預乘降採樣，與 vpavgb (3/4, 1/4) 16 像素/輪 SIMD 升採樣並融合 AVX2 倒數牛頓法反預乘。
    /// </summary>
    internal static bool TryProcessPyramidGaussianBlur(
        RgbaImage src, int w, int h, float sigmaX, float sigmaY, out RgbaImage result)
    {
        result = null!;
        byte[] dst = GC.AllocateUninitializedArray<byte>(w * h * 4);
        if (!TryProcessPyramidGaussianBlurInto(src, w, h, sigmaX, sigmaY, dst, out bool outHasAlpha))
        {
            return false;
        }
        result = new RgbaImage(w, h, dst, outHasAlpha);
        return true;
    }

    internal static bool TryProcessPyramidGaussianBlurInto(
        RgbaImage src, int w, int h, float sigmaX, float sigmaY, byte[] dst, out bool outHasAlpha)
    {
        outHasAlpha = src.HasNonOpaqueAlpha;
        if (w < 64 || h < 64 || sigmaX > 24f || sigmaY > 24f || dst.Length < w * h * 4) return false;

        bool decX = sigmaX >= 5.0f && w >= 64;
        bool decY = sigmaY >= 5.0f && h >= 64;
        if (!decX && !decY) return false;

        int dw = decX ? (w + 1) >> 1 : w;
        int dh = decY ? (h + 1) >> 1 : h;
        if (dw < 16 || dh < 16) return false;

        float sxPrime = decX ? MathF.Sqrt(MathF.Max(0.25f, (sigmaX * sigmaX) - 0.5f)) * 0.5f : sigmaX;
        float syPrime = decY ? MathF.Sqrt(MathF.Max(0.25f, (sigmaY * sigmaY) - 0.5f)) * 0.5f : sigmaY;
        if (sxPrime < 1.5f || syPrime < 1.5f) return false;

        ComputeBoxRadii3Pass(sxPrime, out int rx0, out int rx1, out int rx2);
        ComputeBoxRadii3Pass(syPrime, out int ry0, out int ry1, out int ry2);
        if (!CanRunFusedTranspose3PassBoxBlur(dw, dh, rx0, rx1, rx2, ry0, ry1, ry2, out _))
        {
            return false;
        }

        int downBytes = dw * dh * 4;
        bool hasAlpha = src.HasNonOpaqueAlpha;
        byte[] downBuf = ArrayPool<byte>.Shared.Rent(downBytes);
        byte[] blurDownBuf = ArrayPool<byte>.Shared.Rent(downBytes);

        try
        {
            if (decX && decY)
            {
                DownsampleBox2x2(src.RgbaPixels, w, h, downBuf, dw, dh, premultiply: hasAlpha);
            }
            else if (decX)
            {
                DownsampleBox2x1(src.RgbaPixels, w, h, downBuf, dw, premultiply: hasAlpha);
            }
            else
            {
                DownsampleBox1x2(src.RgbaPixels, w, h, downBuf, dh, premultiply: hasAlpha);
            }

            if (!TryProcessFusedTranspose3PassBoxBlurInto(
                    downBuf, blurDownBuf, dw, dh, rx0, rx1, rx2, ry0, ry1, ry2,
                    forceOpaqueAlpha: !hasAlpha))
            {
                return false;
            }

            if (decX && decY)
            {
                outHasAlpha = UpsampleBilinear2x2(blurDownBuf, dw, dh, dst, w, h, unpremultiply: hasAlpha);
            }
            else if (decX)
            {
                outHasAlpha = UpsampleLinearX2(blurDownBuf, dw, dh, dst, w, unpremultiply: hasAlpha);
            }
            else
            {
                outHasAlpha = UpsampleLinearY2(blurDownBuf, dw, dh, dst, h, unpremultiply: hasAlpha);
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(downBuf);
            ArrayPool<byte>.Shared.Return(blurDownBuf);
        }
    }

    /// <summary>
    /// 全解析度半透明 Clamp 高斯模糊：預乘 -> 融合轉置三階段整數 Box Blur -> AVX2 反預乘（保留精確 Alpha）。
    /// </summary>
    internal static bool TryProcessTranslucentFusedBoxBlur(
        RgbaImage src, int w, int h, float sigmaX, float sigmaY, out RgbaImage result)
    {
        result = null!;
        byte[] dst = GC.AllocateUninitializedArray<byte>(w * h * 4);
        if (!TryProcessTranslucentFusedBoxBlurInto(src, w, h, sigmaX, sigmaY, dst, out bool outHasAlpha))
        {
            return false;
        }
        result = new RgbaImage(w, h, dst, outHasAlpha);
        return true;
    }

    internal static bool TryProcessTranslucentFusedBoxBlurInto(
        RgbaImage src, int w, int h, float sigmaX, float sigmaY, byte[] dst, out bool outHasAlpha)
    {
        outHasAlpha = true;
        ComputeBoxRadii3Pass(sigmaX, out int rx0, out int rx1, out int rx2);
        ComputeBoxRadii3Pass(sigmaY, out int ry0, out int ry1, out int ry2);
        int totalBytes = w * h * 4;
        if (dst.Length < totalBytes) return false;
        byte[] premul = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            PremultiplyRgbaBytes(src.RgbaPixels, premul, w, h);
            if (!TryProcessFusedTranspose3PassBoxBlurInto(
                    premul, dst, w, h, rx0, rx1, rx2, ry0, ry1, ry2,
                    forceOpaqueAlpha: false))
            {
                return false;
            }
            outHasAlpha = UnpremultiplyRgbaInPlace(dst, w, h);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(premul);
        }
    }

    // ──────────────────────── AVX-512 / AVX2 / Scalar Premultiply & Unpremultiply Helpers ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<byte> Premultiply16Avx512(
        Vector512<byte> px,
        Vector512<byte> shufAlpha,
        Vector512<byte> alphaMask,
        Vector512<byte> rgbMask,
        Vector512<byte> zero,
        Vector512<ushort> v128)
    {
        Vector512<byte> alphaRep = Avx512BW.Shuffle(px, shufAlpha);
        Vector512<ushort> lo = Avx512BW.MultiplyLow(Avx512BW.UnpackLow(px, zero).AsUInt16(), Avx512BW.UnpackLow(alphaRep, zero).AsUInt16());
        Vector512<ushort> hi = Avx512BW.MultiplyLow(Avx512BW.UnpackHigh(px, zero).AsUInt16(), Avx512BW.UnpackHigh(alphaRep, zero).AsUInt16());
        lo = Avx512BW.Add(lo, v128);
        hi = Avx512BW.Add(hi, v128);
        lo = Avx512BW.ShiftRightLogical(Avx512BW.Add(lo, Avx512BW.ShiftRightLogical(lo, 8)), 8);
        hi = Avx512BW.ShiftRightLogical(Avx512BW.Add(hi, Avx512BW.ShiftRightLogical(hi, 8)), 8);
        Vector512<byte> premul = Avx512BW.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
        return Avx512F.Or(Avx512F.And(premul, rgbMask), Avx512F.And(px, alphaMask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<byte> Unpremul16Avx512(
        Vector512<byte> px,
        Vector512<int> maskFF,
        Vector512<float> v255,
        Vector512<float> vHalf,
        Vector512<float> vZero,
        Vector512<float> vOne,
        ref Vector512<uint> opaqueAcc)
    {
        Vector512<uint> u = px.AsUInt32();
        opaqueAcc = Avx512F.And(opaqueAcc, u);

        Vector512<uint> iaU = Avx512F.ShiftRightLogical(u, 24);
        Vector512<float> a = Avx512F.ConvertToVector512Single(iaU.AsInt32());
        Vector512<float> valid = Vector512.GreaterThan(a, vZero);
        Vector512<float> safeA = Avx512F.Max(a, vOne);
        Vector512<float> rcp = Avx512F.Reciprocal14(safeA);
        Vector512<float> scale = Vector512.BitwiseAnd(Avx512F.Multiply(v255, rcp), valid);

        Vector512<float> r = Avx512F.ConvertToVector512Single(Avx512F.And(u.AsInt32(), maskFF));
        Vector512<float> g = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(u, 8).AsInt32(), maskFF));
        Vector512<float> b = Avx512F.ConvertToVector512Single(Avx512F.And(Avx512F.ShiftRightLogical(u, 16).AsInt32(), maskFF));

        Vector512<uint> ir = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.FusedMultiplyAdd(r, scale, vHalf), v255)).AsUInt32();
        Vector512<uint> ig = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.FusedMultiplyAdd(g, scale, vHalf), v255)).AsUInt32();
        Vector512<uint> ib = Avx512F.ConvertToVector512Int32WithTruncation(Avx512F.Min(Avx512F.FusedMultiplyAdd(b, scale, vHalf), v255)).AsUInt32();

        Vector512<uint> packed = Avx512F.Or(
            Avx512F.Or(ir, Avx512F.ShiftLeftLogical(ig, 8)),
            Avx512F.Or(Avx512F.ShiftLeftLogical(ib, 16), Avx512F.ShiftLeftLogical(iaU, 24)));
        return packed.AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Premultiply8Avx2(
        Vector256<byte> px,
        Vector256<byte> shufAlpha,
        Vector256<byte> alphaMask,
        Vector256<byte> rgbMask,
        Vector256<byte> allFF,
        Vector256<byte> zero,
        Vector256<ushort> v128)
    {
        if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(px, rgbMask), allFF)) == -1)
        {
            return px;
        }
        if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(px, alphaMask), zero)) == -1)
        {
            return zero;
        }

        Vector256<byte> alphaRep = Avx2.Shuffle(px, shufAlpha);
        Vector256<ushort> lo = Avx2.MultiplyLow(Avx2.UnpackLow(px, zero).AsUInt16(), Avx2.UnpackLow(alphaRep, zero).AsUInt16());
        Vector256<ushort> hi = Avx2.MultiplyLow(Avx2.UnpackHigh(px, zero).AsUInt16(), Avx2.UnpackHigh(alphaRep, zero).AsUInt16());
        lo = Avx2.Add(lo, v128);
        hi = Avx2.Add(hi, v128);
        lo = Avx2.ShiftRightLogical(Avx2.Add(lo, Avx2.ShiftRightLogical(lo, 8)), 8);
        hi = Avx2.ShiftRightLogical(Avx2.Add(hi, Avx2.ShiftRightLogical(hi, 8)), 8);
        Vector256<byte> premul = Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
        return Avx2.Or(Avx2.And(premul, rgbMask), Avx2.And(px, alphaMask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PremultiplyPixelScalar(ref byte src, out int r, out int g, out int b, out int a)
    {
        a = Unsafe.Add(ref src, 3);
        if (a == 255)
        {
            r = src;
            g = Unsafe.Add(ref src, 1);
            b = Unsafe.Add(ref src, 2);
        }
        else if (a == 0)
        {
            r = 0;
            g = 0;
            b = 0;
        }
        else
        {
            int tr = (src * a) + 128;
            int tg = (Unsafe.Add(ref src, 1) * a) + 128;
            int tb = (Unsafe.Add(ref src, 2) * a) + 128;
            r = (tr + (tr >> 8)) >> 8;
            g = (tg + (tg >> 8)) >> 8;
            b = (tb + (tb >> 8)) >> 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Unpremul8Avx2(
        Vector256<byte> px,
        Vector256<byte> rgbMask,
        Vector256<byte> alphaMask,
        Vector256<byte> allFF,
        Vector256<byte> zero,
        Vector256<int> maskFF,
        Vector256<float> v255,
        Vector256<float> vTwo,
        Vector256<float> vHalf,
        Vector256<float> vZero,
        Vector256<float> vOne,
        ref bool anyNonOpaque)
    {
        if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.Or(px, rgbMask), allFF)) == -1)
        {
            return px;
        }
        anyNonOpaque = true;
        if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(px, alphaMask), zero)) == -1)
        {
            return zero;
        }

        Vector256<uint> u = px.AsUInt32();
        Vector256<uint> iaU = Avx2.ShiftRightLogical(u, 24);
        Vector256<float> a = Avx.ConvertToVector256Single(iaU.AsInt32());
        Vector256<float> valid = Avx.CompareGreaterThan(a, vZero);
        Vector256<float> safeA = Avx.Max(a, vOne);
        Vector256<float> rcp = Avx.Reciprocal(safeA);
        rcp = Avx.Multiply(rcp, Avx.Subtract(vTwo, Avx.Multiply(safeA, rcp)));
        Vector256<float> scale = Avx.BlendVariable(vZero, Avx.Multiply(v255, rcp), valid);

        Vector256<float> r = Avx.ConvertToVector256Single(Avx2.And(u.AsInt32(), maskFF));
        Vector256<float> g = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(u, 8).AsInt32(), maskFF));
        Vector256<float> b = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(u, 16).AsInt32(), maskFF));

        Vector256<uint> ir = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Add(Avx.Multiply(r, scale), vHalf), v255)).AsUInt32();
        Vector256<uint> ig = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Add(Avx.Multiply(g, scale), vHalf), v255)).AsUInt32();
        Vector256<uint> ib = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(Avx.Add(Avx.Multiply(b, scale), vHalf), v255)).AsUInt32();

        Vector256<uint> packed = Avx2.Or(
            Avx2.Or(ir, Avx2.ShiftLeftLogical(ig, 8)),
            Avx2.Or(Avx2.ShiftLeftLogical(ib, 16), Avx2.ShiftLeftLogical(iaU, 24)));
        return packed.AsByte();
    }

    private static void PremultiplyRgbaBytes(byte[] src, byte[] dst, int w, int h)
    {
        int totalPixels = w * h;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && totalPixels >= 65536 && MorionExecutionOptions.MaxDegreeOfParallelism > 1)
        {
            int workers = MorionExecutionOptions.ResolveHalfCoreWorkerCount();
            PremultiplyRgbaBytesParallel(src, dst, totalPixels, workers);
            return;
        }

        PremultiplyRowRange(src, dst, 0, totalPixels);
    }

    private static void PremultiplyRgbaBytesParallel(byte[] src, byte[] dst, int totalPixels, int workers)
    {
        int chunk = (totalPixels + workers - 1) / workers;
        Parallel.For(0, workers, worker =>
        {
            int s = worker * chunk;
            int e = Math.Min(totalPixels, s + chunk);
            if (s < e) PremultiplyRowRange(src, dst, s, e);
        });
    }

    private static void PremultiplyRowRange(byte[] src, byte[] dst, int startPx, int endPx)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int i = startPx;

        if (Avx512BW.IsSupported && Avx512F.IsSupported && endPx - startPx >= 16)
        {
            Vector512<byte> shufAlpha512 = Vector512.Create(
                (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
            Vector512<byte> alphaMask512 = Vector512.Create(0xFF000000u).AsByte();
            Vector512<byte> rgbMask512 = Vector512.Create(0x00FFFFFFu).AsByte();
            Vector512<byte> zero512 = Vector512<byte>.Zero;
            Vector512<ushort> v128_512 = Vector512.Create((ushort)128);
            int simdEnd512 = endPx - 15;

            for (; i < simdEnd512; i += 16)
            {
                Vector512<byte> px = Vector512.LoadUnsafe(ref Unsafe.Add(ref sBase, i << 2));
                Premultiply16Avx512(px, shufAlpha512, alphaMask512, rgbMask512, zero512, v128_512)
                    .StoreUnsafe(ref Unsafe.Add(ref dBase, i << 2));
            }
        }
        else if (Avx2.IsSupported && Ssse3.IsSupported && endPx - startPx >= 8)
        {
            Vector256<byte> shufAlpha = Vector256.Create(
                (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
            Vector256<byte> alphaMask = Vector256.Create(0xFF000000u).AsByte();
            Vector256<byte> rgbMask = Vector256.Create(0x00FFFFFFu).AsByte();
            Vector256<byte> allFF = Vector256.Create((byte)0xFF);
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<ushort> v128 = Vector256.Create((ushort)128);
            int simdEnd = endPx - 7;

            for (; i < simdEnd; i += 8)
            {
                Vector256<byte> px = Vector256.LoadUnsafe(ref Unsafe.Add(ref sBase, i << 2));
                Premultiply8Avx2(px, shufAlpha, alphaMask, rgbMask, allFF, zero, v128)
                    .StoreUnsafe(ref Unsafe.Add(ref dBase, i << 2));
            }
        }
        else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && endPx - startPx >= 4)
        {
            PremultiplyRowRangeVector128(ref sBase, ref dBase, ref i, endPx);
        }

        for (; i < endPx; i++)
        {
            int o = i << 2;
            PremultiplyPixelScalar(ref Unsafe.Add(ref sBase, o), out int r, out int g, out int b, out int a);
            Unsafe.Add(ref dBase, o) = (byte)r;
            Unsafe.Add(ref dBase, o + 1) = (byte)g;
            Unsafe.Add(ref dBase, o + 2) = (byte)b;
            Unsafe.Add(ref dBase, o + 3) = (byte)a;
        }
    }

    private static bool UnpremultiplyRgbaInPlace(byte[] buf, int w, int h)
    {
        int totalPixels = w * h;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && totalPixels >= 65536 && MorionExecutionOptions.MaxDegreeOfParallelism > 1)
        {
            int workers = MorionExecutionOptions.ResolveHalfCoreWorkerCount();
            return UnpremultiplyRgbaInPlaceParallel(buf, totalPixels, workers);
        }

        return UnpremultiplyRange(buf, 0, totalPixels);
    }

    private static bool UnpremultiplyRgbaInPlaceParallel(byte[] buf, int totalPixels, int workers)
    {
        int chunk = (totalPixels + workers - 1) / workers;
        int anyNonOpaque = 0;
        Parallel.For(0, workers, worker =>
        {
            int s = worker * chunk;
            int e = Math.Min(totalPixels, s + chunk);
            if (s < e && UnpremultiplyRange(buf, s, e))
            {
                Interlocked.Exchange(ref anyNonOpaque, 1);
            }
        });
        return anyNonOpaque != 0;
    }

    private static bool UnpremultiplyRange(byte[] buf, int startPx, int endPx)
    {
        ref byte bBase = ref MemoryMarshal.GetArrayDataReference(buf);
        ref float lutRef = ref MemoryMarshal.GetArrayDataReference(UnpremulScale255);
        bool anyNonOpaque = false;
        int i = startPx;

        if (Avx512BW.IsSupported && Avx512F.IsSupported && endPx - startPx >= 16)
        {
            Vector512<int> maskFF512 = Vector512.Create(0xFF);
            Vector512<float> v255_512 = Vector512.Create(255f);
            Vector512<float> vHalf512 = Vector512.Create(0.5f);
            Vector512<float> vZero512 = Vector512<float>.Zero;
            Vector512<float> vOne512 = Vector512.Create(1f);
            Vector512<uint> opaqueMask512 = Vector512.Create(0xFF000000u);
            Vector512<uint> opaqueAcc = opaqueMask512;
            int simdEnd512 = endPx - 15;

            for (; i < simdEnd512; i += 16)
            {
                ref byte p = ref Unsafe.Add(ref bBase, i << 2);
                Vector512<byte> px = Vector512.LoadUnsafe(ref p);
                Unpremul16Avx512(px, maskFF512, v255_512, vHalf512, vZero512, vOne512, ref opaqueAcc)
                    .StoreUnsafe(ref p);
            }
            if ((opaqueAcc & opaqueMask512) != opaqueMask512)
            {
                anyNonOpaque = true;
            }
        }
        else if (Avx2.IsSupported && endPx - startPx >= 8)
        {
            Vector256<byte> rgbMask = Vector256.Create(0x00FFFFFFu).AsByte();
            Vector256<byte> alphaMask = Vector256.Create(0xFF000000u).AsByte();
            Vector256<byte> allFF = Vector256.Create((byte)0xFF);
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<int> maskFF = Vector256.Create(0xFF);
            Vector256<float> v255 = Vector256.Create(255f);
            Vector256<float> vTwo = Vector256.Create(2f);
            Vector256<float> vHalf = Vector256.Create(0.5f);
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vOne = Vector256.Create(1f);
            int simdEnd = endPx - 7;

            for (; i < simdEnd; i += 8)
            {
                ref byte p = ref Unsafe.Add(ref bBase, i << 2);
                Vector256<byte> px = Vector256.LoadUnsafe(ref p);
                Vector256<byte> res = Unpremul8Avx2(
                    px, rgbMask, alphaMask, allFF, zero, maskFF, v255, vTwo, vHalf, vZero, vOne, ref anyNonOpaque);
                res.StoreUnsafe(ref p);
            }
        }
        else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && endPx - startPx >= 4)
        {
            UnpremultiplyRangeVector128(ref bBase, ref i, endPx, ref anyNonOpaque);
        }

        for (; i < endPx; i++)
        {
            ref byte p = ref Unsafe.Add(ref bBase, i << 2);
            if (Unsafe.Add(ref p, 3) < 255)
            {
                anyNonOpaque = true;
                UnpremulPixel(ref p, ref lutRef);
            }
        }
        return anyNonOpaque;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpremulPixel(ref byte p, ref float lutRef)
    {
        byte a = Unsafe.Add(ref p, 3);
        if (a == 255) return;
        if (a == 0)
        {
            Unsafe.WriteUnaligned(ref p, 0u);
            return;
        }
        float inv = Unsafe.Add(ref lutRef, a);
        int r = (int)((p * inv) + 0.5f);
        int g = (int)((Unsafe.Add(ref p, 1) * inv) + 0.5f);
        int b = (int)((Unsafe.Add(ref p, 2) * inv) + 0.5f);
        p = (byte)(r > 255 ? 255 : r);
        Unsafe.Add(ref p, 1) = (byte)(g > 255 ? 255 : g);
        Unsafe.Add(ref p, 2) = (byte)(b > 255 ? 255 : b);
    }

    // ──────────────────────── Cross-Platform Vector128<T> Premultiply / Unpremultiply ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> PyrWidenLoU8ToU16(Vector128<byte> v) =>
        Sse2.IsSupported ? Sse2.UnpackLow(v, Vector128<byte>.Zero).AsUInt16() : Vector128.WidenLower(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> PyrWidenHiU8ToU16(Vector128<byte> v) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(v, Vector128<byte>.Zero).AsUInt16() : Vector128.WidenUpper(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PyrPackU16ToU8Sat(Vector128<ushort> lo, Vector128<ushort> hi)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
        Vector128<ushort> maxB = Vector128.Create((ushort)255);
        return Vector128.Narrow(Vector128.Min(lo, maxB), Vector128.Min(hi, maxB));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> PyrAvgByte128(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.Average(a, b);
        Vector128<byte> halfXor = Vector128.ShiftRightLogical((a ^ b).AsUInt16(), 1).AsByte() & Vector128.Create((byte)0x7F);
        return (a | b) - halfXor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Premultiply4Vector128(
        Vector128<byte> px,
        Vector128<byte> shufAlpha,
        Vector128<byte> alphaMask,
        Vector128<byte> rgbMask,
        Vector128<byte> allFF,
        Vector128<byte> zero,
        Vector128<ushort> v128)
    {
        if (Vector128.EqualsAll(px | rgbMask, allFF)) return px;
        if (Vector128.EqualsAll(px & alphaMask, zero)) return zero;

        Vector128<byte> alphaRep = Ssse3.IsSupported ? Ssse3.Shuffle(px, shufAlpha) : Vector128.Shuffle(px, shufAlpha);
        Vector128<ushort> lo = (PyrWidenLoU8ToU16(px) * PyrWidenLoU8ToU16(alphaRep)) + v128;
        Vector128<ushort> hi = (PyrWidenHiU8ToU16(px) * PyrWidenHiU8ToU16(alphaRep)) + v128;
        lo = Vector128.ShiftRightLogical(lo + Vector128.ShiftRightLogical(lo, 8), 8);
        hi = Vector128.ShiftRightLogical(hi + Vector128.ShiftRightLogical(hi, 8), 8);
        Vector128<byte> premul = PyrPackU16ToU8Sat(lo, hi);
        return (premul & rgbMask) | (px & alphaMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Unpremul4Vector128(
        Vector128<byte> px,
        Vector128<byte> rgbMask,
        Vector128<byte> alphaMask,
        Vector128<byte> allFF,
        Vector128<byte> zero,
        Vector128<int> maskFF,
        Vector128<float> v255,
        Vector128<float> vTwo,
        Vector128<float> vHalf,
        Vector128<float> vZero,
        Vector128<float> vOne,
        ref bool anyNonOpaque)
    {
        if (Vector128.EqualsAll(px | rgbMask, allFF)) return px;
        anyNonOpaque = true;
        if (Vector128.EqualsAll(px & alphaMask, zero)) return zero;

        Vector128<uint> u = px.AsUInt32();
        Vector128<uint> iaU = Vector128.ShiftRightLogical(u, 24);
        Vector128<float> a = Vector128.ConvertToSingle(iaU.AsInt32());
        Vector128<float> valid = Vector128.GreaterThan(a, vZero);
        Vector128<float> safeA = Vector128.Max(a, vOne);
        Vector128<float> rcp = Sse.IsSupported ? Sse.Reciprocal(safeA) : (vOne / safeA);
        if (Sse.IsSupported)
        {
            rcp *= vTwo - (safeA * rcp);
        }
        Vector128<float> scale = Vector128.ConditionalSelect(valid, v255 * rcp, vZero);

        Vector128<float> r = Vector128.ConvertToSingle(u.AsInt32() & maskFF);
        Vector128<float> g = Vector128.ConvertToSingle(Vector128.ShiftRightLogical(u, 8).AsInt32() & maskFF);
        Vector128<float> b = Vector128.ConvertToSingle(Vector128.ShiftRightLogical(u, 16).AsInt32() & maskFF);

        Vector128<uint> ir = Vector128.ConvertToInt32(Vector128.Min((r * scale) + vHalf, v255)).AsUInt32();
        Vector128<uint> ig = Vector128.ConvertToInt32(Vector128.Min((g * scale) + vHalf, v255)).AsUInt32();
        Vector128<uint> ib = Vector128.ConvertToInt32(Vector128.Min((b * scale) + vHalf, v255)).AsUInt32();
        return (ir | (ig << 8) | (ib << 16) | (iaU << 24)).AsByte();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PremultiplyRowRangeVector128(ref byte sBase, ref byte dBase, ref int i, int endPx)
    {
        Vector128<byte> shufAlpha = Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
        Vector128<byte> alphaMask = Vector128.Create(0xFF000000u).AsByte();
        Vector128<byte> rgbMask = Vector128.Create(0x00FFFFFFu).AsByte();
        Vector128<byte> allFF = Vector128.Create((byte)0xFF);
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        int simdEnd = endPx - 3;
        for (; i < simdEnd; i += 4)
        {
            Vector128<byte> px = Vector128.LoadUnsafe(ref Unsafe.Add(ref sBase, i << 2));
            Premultiply4Vector128(px, shufAlpha, alphaMask, rgbMask, allFF, zero, v128)
                .StoreUnsafe(ref Unsafe.Add(ref dBase, i << 2));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnpremultiplyRangeVector128(ref byte bBase, ref int i, int endPx, ref bool anyNonOpaque)
    {
        Vector128<byte> rgbMask = Vector128.Create(0x00FFFFFFu).AsByte();
        Vector128<byte> alphaMask = Vector128.Create(0xFF000000u).AsByte();
        Vector128<byte> allFF = Vector128.Create((byte)0xFF);
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<int> maskFF = Vector128.Create(0xFF);
        Vector128<float> v255 = Vector128.Create(255f);
        Vector128<float> vTwo = Vector128.Create(2f);
        Vector128<float> vHalf = Vector128.Create(0.5f);
        Vector128<float> vZero = Vector128<float>.Zero;
        Vector128<float> vOne = Vector128.Create(1f);
        int simdEnd = endPx - 3;
        for (; i < simdEnd; i += 4)
        {
            ref byte p = ref Unsafe.Add(ref bBase, i << 2);
            Vector128<byte> px = Vector128.LoadUnsafe(ref p);
            Unpremul4Vector128(px, rgbMask, alphaMask, allFF, zero, maskFF, v255, vTwo, vHalf, vZero, vOne, ref anyNonOpaque)
                .StoreUnsafe(ref p);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void PremultiplyRangeVector128ForTest(byte[] src, byte[] dst, int pixelCount)
    {
        if (pixelCount <= 0 || src.Length < (long)pixelCount * 4 || dst.Length < (long)pixelCount * 4) return;
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        int i = 0;
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && pixelCount >= 4)
            PremultiplyRowRangeVector128(ref sBase, ref dBase, ref i, pixelCount);
        for (; i < pixelCount; i++)
        {
            int o = i << 2;
            PremultiplyPixelScalar(ref Unsafe.Add(ref sBase, o), out int r, out int g, out int b, out int a);
            Unsafe.Add(ref dBase, o) = (byte)r;
            Unsafe.Add(ref dBase, o + 1) = (byte)g;
            Unsafe.Add(ref dBase, o + 2) = (byte)b;
            Unsafe.Add(ref dBase, o + 3) = (byte)a;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool UnpremultiplyRangeVector128ForTest(byte[] buf, int pixelCount)
    {
        if (pixelCount <= 0 || buf.Length < (long)pixelCount * 4) return false;
        ref byte bBase = ref MemoryMarshal.GetArrayDataReference(buf);
        ref float lutRef = ref MemoryMarshal.GetArrayDataReference(UnpremulScale255);
        bool anyNonOpaque = false;
        int i = 0;
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && pixelCount >= 4)
            UnpremultiplyRangeVector128(ref bBase, ref i, pixelCount, ref anyNonOpaque);
        for (; i < pixelCount; i++)
        {
            ref byte p = ref Unsafe.Add(ref bBase, i << 2);
            if (Unsafe.Add(ref p, 3) < 255) { anyNonOpaque = true; UnpremulPixel(ref p, ref lutRef); }
        }
        return anyNonOpaque;
    }
}

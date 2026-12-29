using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

internal static partial class VectorPathRasterizer
{
    private const double AffineCoordLimit = 30000.0;
    private const int MaxAffineTileDim = 16384;
    private const int MaxAffinePaddedPixels = 1 << 20;
    private const int MaxAffineSpanWidth = 4096;

    /// <summary>
    /// 仿射變換（縮放／旋轉／傾斜／平移）影像平鋪著色器快速路徑：
    /// 透過池化 1 像素邊框填充 L1 圖磚快取與 16.16 定點數掃描線步進，搭配 AVX-512BW（8 像素/輪）或 AVX2（4 像素/輪）無溢位雙線性取樣。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryRasterizeAffineImagePattern(
        byte[] buffer,
        int bufW,
        int bufH,
        VectorPath transformed,
        Paint paint,
        float opacity,
        RectF clipRect,
        byte[]? clipMask)
    {
        if (paint.Shader is not ImagePatternShader imgShader ||
            paint.MaskFilter is not null || paint.ImageFilter is not null ||
            paint.ColorFilter is not null || paint.Blender is not null ||
            paint.ColorSpace?.IsLinear == true || clipMask is not null ||
            paint.Antialias ||
            paint.BlendMode is not (BlendMode.SrcOver or BlendMode.Src) ||
            transformed.FillType is not (PathFillType.Winding or PathFillType.EvenOdd) ||
            imgShader.Sampling.UseCubic ||
            !imgShader.HasLocalMatrix ||
            imgShader.TileX is not (TileMode.Repeat or TileMode.Clamp) ||
            imgShader.TileY is not (TileMode.Repeat or TileMode.Clamp) ||
            !TryGetAxisAlignedRect(transformed, out RectF aaRect))
        {
            return false;
        }

        RgbaImage img = imgShader.Image;
        if (img.HasNonOpaqueAlpha)
        {
            return false;
        }

        RectF clipped = aaRect.Intersect(clipRect);
        if (clipped.IsEmpty) return true;

        int xStart = Math.Max(0, (int)MathF.Ceiling(clipped.Left - 0.5f));
        int xEnd = Math.Min(bufW, (int)MathF.Ceiling(clipped.Right - 0.5f));
        int yStart = Math.Max(0, (int)MathF.Ceiling(clipped.Top - 0.5f));
        int yEnd = Math.Min(bufH, (int)MathF.Ceiling(clipped.Bottom - 0.5f));
        int spanW = xEnd - xStart;
        if (spanW <= 0 || yStart >= yEnd) return true;

        int imgW = img.Width;
        int imgH = img.Height;
        if (imgW <= 0 || imgH <= 0) return true;
        if (spanW > MaxAffineSpanWidth || imgW > MaxAffineTileDim || imgH > MaxAffineTileDim)
        {
            return false;
        }

        int paddedW = imgW + 1;
        int paddedH = imgH + 1;
        if ((long)paddedW * paddedH > MaxAffinePaddedPixels)
        {
            return false;
        }

        Transform2D inv = imgShader.InverseLocalMatrix;
        bool isBilinear = imgShader.Sampling.Filter == FilterMode.Linear;
        double centerBias = isBilinear ? -0.5 : 0.0;

        // 確認四角座標位於 16.16 signed int 安全範圍內（含步進裕度，避免溢位）
        double x0c = xStart + 0.5, x1c = xEnd - 0.5;
        double y0c = yStart + 0.5, y1c = yEnd - 0.5;
        if (!CheckAffineCornerRange(inv, x0c, y0c, centerBias) ||
            !CheckAffineCornerRange(inv, x1c, y0c, centerBias) ||
            !CheckAffineCornerRange(inv, x0c, y1c, centerBias) ||
            !CheckAffineCornerRange(inv, x1c, y1c, centerBias))
        {
            return false;
        }

        int opacityByte = Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255);
        bool isSrcMode = paint.BlendMode == BlendMode.Src;
        if (opacityByte == 0 && !isSrcMode) return true;
        bool opaqueCopy = opacity >= 0.999f && !img.HasNonOpaqueAlpha;

        int paddedCount = paddedW * paddedH;
        uint[] padded = ArrayPool<uint>.Shared.Rent(paddedCount);
        try
        {
            BuildPaddedTile(img.RgbaPixels, imgW, imgH, imgShader.TileX, imgShader.TileY, padded, paddedW);

            int dudx = (int)Math.Round(inv.M11 * 65536.0);
            int dvdx = (int)Math.Round(inv.M12 * 65536.0);
            bool isPow2Repeat = imgShader.TileX == TileMode.Repeat && imgShader.TileY == TileMode.Repeat &&
                                BitOperations.IsPow2(imgW) && BitOperations.IsPow2(imgH);

            if (isBilinear && opaqueCopy && isPow2Repeat)
            {
                RasterizeAffinePow2RepeatBilinearOpaque(
                    buffer, bufW, xStart, yStart, yEnd, spanW,
                    padded, paddedW, imgW, imgH,
                    inv, centerBias, dudx, dvdx);
            }
            else if (isBilinear)
            {
                RasterizeAffineGeneralBilinear(
                    buffer, bufW, xStart, yStart, yEnd, spanW,
                    padded, paddedW, imgW, imgH,
                    imgShader.TileX, imgShader.TileY,
                    inv, centerBias, dudx, dvdx,
                    opacityByte, isSrcMode, opaqueCopy);
            }
            else
            {
                RasterizeAffineNearest(
                    buffer, bufW, xStart, yStart, yEnd, spanW,
                    padded, paddedW, imgW, imgH,
                    imgShader.TileX, imgShader.TileY,
                    inv, dudx, dvdx,
                    opacityByte, isSrcMode, opaqueCopy);
            }
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(padded);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckAffineCornerRange(in Transform2D inv, double px, double py, double centerBias)
    {
        double u = (px * inv.M11) + (py * inv.M21) + inv.Tx + centerBias;
        double v = (px * inv.M12) + (py * inv.M22) + inv.Ty + centerBias;
        return Math.Abs(u) < AffineCoordLimit && Math.Abs(v) < AffineCoordLimit;
    }

    private static void BuildPaddedTile(
        byte[] srcPx, int imgW, int imgH, TileMode tileX, TileMode tileY, uint[] padded, int paddedW)
    {
        ReadOnlySpan<uint> srcU32 = MemoryMarshal.Cast<byte, uint>(srcPx.AsSpan(0, imgW * imgH * 4));
        Span<uint> padSpan = padded.AsSpan(0, paddedW * (imgH + 1));
        bool repeatX = tileX == TileMode.Repeat;
        bool repeatY = tileY == TileMode.Repeat;

        for (int y = 0; y < imgH; y++)
        {
            ReadOnlySpan<uint> sRow = srcU32.Slice(y * imgW, imgW);
            Span<uint> pRow = padSpan.Slice(y * paddedW, paddedW);
            sRow.CopyTo(pRow);
            pRow[imgW] = repeatX ? sRow[0] : sRow[imgW - 1];
        }

        int srcEdgeRow = repeatY ? 0 : (imgH - 1) * paddedW;
        padSpan.Slice(srcEdgeRow, paddedW).CopyTo(padSpan.Slice(imgH * paddedW, paddedW));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeAffinePow2RepeatBilinearOpaque(
        byte[] buffer,
        int bufW,
        int xStart,
        int yStart,
        int yEnd,
        int spanW,
        uint[] padded,
        int paddedW,
        int imgW,
        int imgH,
        in Transform2D inv,
        double centerBias,
        int dudx,
        int dvdx)
    {
        int maskW = imgW - 1;
        int maskH = imgH - 1;
        int shiftW = BitOperations.TrailingZeroCount(imgW);
        int dstStride = bufW * 4;
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint padBase = ref MemoryMarshal.GetArrayDataReference(padded);

        bool useAvx512 = BitConverter.IsLittleEndian && Avx512BW.IsSupported && Avx512F.IsSupported && spanW >= 8;
        bool useAvx2 = !useAvx512 && BitConverter.IsLittleEndian && Avx2.IsSupported && spanW >= 4;
        bool useVec128 = !useAvx512 && !useAvx2 && BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && spanW >= 4;

        Vector512<uint> idxEvenOdd = useAvx512
            ? Vector512.Create(0u, 2, 4, 6, 8, 10, 12, 14, 1, 3, 5, 7, 9, 11, 13, 15)
            : default;
        Vector512<ushort> wBroadcast512 = useAvx512
            ? Vector512.Create(
                (ushort)0, 0, 0, 0, 2, 2, 2, 2, 4, 4, 4, 4, 6, 6, 6, 6,
                8, 8, 8, 8, 10, 10, 10, 10, 12, 12, 12, 12, 14, 14, 14, 14)
            : default;
        Vector512<ushort> v256_512 = useAvx512 ? Vector512.Create((ushort)256) : default;
        Vector512<ushort> v128_512 = useAvx512 ? Vector512.Create((ushort)128) : default;
        Vector256<int> vStepU8 = useAvx512 ? Vector256.Create(dudx * 8) : default;
        Vector256<int> vStepV8 = useAvx512 ? Vector256.Create(dvdx * 8) : default;
        Vector256<int> vMaskFF8 = useAvx512 ? Vector256.Create(0xFF) : default;
        Vector256<int> vRamp8 = useAvx512 ? Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) : default;
        Vector256<int> vDudx8 = useAvx512 ? Vector256.Create(dudx) : default;
        Vector256<int> vDvdx8 = useAvx512 ? Vector256.Create(dvdx) : default;

        Vector256<ushort> v256_256 = useAvx2 ? Vector256.Create((ushort)256) : default;
        Vector256<ushort> v128_256 = useAvx2 ? Vector256.Create((ushort)128) : default;
        Vector128<int> vMaskFF4 = useAvx2 ? Vector128.Create(0xFF) : default;
        Vector128<int> vStepU4 = useAvx2 ? Vector128.Create(dudx * 4) : default;
        Vector128<int> vStepV4 = useAvx2 ? Vector128.Create(dvdx * 4) : default;
        Vector128<int> vRamp4 = useAvx2 ? Vector128.Create(0, 1, 2, 3) : default;
        Vector128<int> vDudx4 = useAvx2 ? Vector128.Create(dudx) : default;
        Vector128<int> vDvdx4 = useAvx2 ? Vector128.Create(dvdx) : default;
        Vector256<byte> wBroadcast256 = useAvx2
            ? Vector256.Create(
                (byte)0, 1, 0, 1, 0, 1, 0, 1, 4, 5, 4, 5, 4, 5, 4, 5,
                8, 9, 8, 9, 8, 9, 8, 9, 12, 13, 12, 13, 12, 13, 12, 13)
            : default;
        Vector256<uint> idxEvenOdd256 = useAvx2
            ? Vector256.Create(0u, 2, 4, 6, 1, 3, 5, 7)
            : default;

        double startPx = xStart + 0.5;
        double uBaseRow = (startPx * inv.M11) + ((yStart + 0.5) * inv.M21) + inv.Tx + centerBias;
        double vBaseRow = (startPx * inv.M12) + ((yStart + 0.5) * inv.M22) + inv.Ty + centerBias;
        double m21 = inv.M21;
        double m22 = inv.M22;

        for (int py = yStart; py < yEnd; py++)
        {
            int u = (int)Math.Round(uBaseRow * 65536.0);
            int v = (int)Math.Round(vBaseRow * 65536.0);
            uBaseRow += m21;
            vBaseRow += m22;

            ref byte dRow = ref Unsafe.Add(ref dstBase, (py * dstStride) + (xStart << 2));
            int x = 0;

            if (useAvx512)
            {
                Vector256<int> vU = Avx2.Add(Vector256.Create(u), Avx2.MultiplyLow(vRamp8, vDudx8));
                Vector256<int> vV = Avx2.Add(Vector256.Create(v), Avx2.MultiplyLow(vRamp8, vDvdx8));
                int simdEnd = spanW - 7;

                for (; x < simdEnd; x += 8)
                {
                    int y0 = (v >> 16) & maskH;
                    int x0 = (u >> 16) & maskW;
                    int idx = (y0 << shiftW) + y0 + x0;
                    ulong t0 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b0 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t1 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b1 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t2 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b2 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t3 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b3 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t4 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b4 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t5 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b5 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t6 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b6 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t7 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b7 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    Vector512<uint> sepTop = Avx512F.PermuteVar16x32(
                        Vector512.Create(t0, t1, t2, t3, t4, t5, t6, t7).AsUInt32(), idxEvenOdd);
                    Vector512<uint> sepBot = Avx512F.PermuteVar16x32(
                        Vector512.Create(b0, b1, b2, b3, b4, b5, b6, b7).AsUInt32(), idxEvenOdd);

                    Vector512<ushort> s00 = Avx512BW.ConvertToVector512Int16(sepTop.GetLower().AsByte()).AsUInt16();
                    Vector512<ushort> s10 = Avx512BW.ConvertToVector512Int16(sepTop.GetUpper().AsByte()).AsUInt16();
                    Vector512<ushort> s01 = Avx512BW.ConvertToVector512Int16(sepBot.GetLower().AsByte()).AsUInt16();
                    Vector512<ushort> s11 = Avx512BW.ConvertToVector512Int16(sepBot.GetUpper().AsByte()).AsUInt16();

                    Vector256<int> wx8 = Avx2.And(Avx2.ShiftRightLogical(vU, 8), vMaskFF8);
                    Vector256<int> wy8 = Avx2.And(Avx2.ShiftRightLogical(vV, 8), vMaskFF8);
                    vU = Avx2.Add(vU, vStepU8);
                    vV = Avx2.Add(vV, vStepV8);

                    Vector512<ushort> wxW = Avx512BW.PermuteVar32x16(
                        Vector512.Create(wx8.AsUInt16(), Vector256<ushort>.Zero), wBroadcast512);
                    Vector512<ushort> wyW = Avx512BW.PermuteVar32x16(
                        Vector512.Create(wy8.AsUInt16(), Vector256<ushort>.Zero), wBroadcast512);
                    Vector512<ushort> invWxW = Avx512BW.Subtract(v256_512, wxW);
                    Vector512<ushort> invWyW = Avx512BW.Subtract(v256_512, wyW);

                    Vector512<ushort> top = Avx512BW.ShiftRightLogical(
                        Avx512BW.Add(
                            Avx512BW.Add(Avx512BW.MultiplyLow(s00, invWxW), Avx512BW.MultiplyLow(s10, wxW)),
                            v128_512),
                        8);
                    Vector512<ushort> bot = Avx512BW.ShiftRightLogical(
                        Avx512BW.Add(
                            Avx512BW.Add(Avx512BW.MultiplyLow(s01, invWxW), Avx512BW.MultiplyLow(s11, wxW)),
                            v128_512),
                        8);
                    Vector512<ushort> res = Avx512BW.ShiftRightLogical(
                        Avx512BW.Add(
                            Avx512BW.Add(Avx512BW.MultiplyLow(top, invWyW), Avx512BW.MultiplyLow(bot, wyW)),
                            v128_512),
                        8);

                    Vector256<byte> packed = Avx512BW.ConvertToVector256Byte(res.AsInt16());
                    packed.StoreUnsafe(ref dRow, (nuint)(x << 2));
                }
            }
            else if (useAvx2)
            {
                Vector128<int> vU = Sse2.Add(Vector128.Create(u), Sse41.MultiplyLow(vRamp4, vDudx4));
                Vector128<int> vV = Sse2.Add(Vector128.Create(v), Sse41.MultiplyLow(vRamp4, vDvdx4));
                int simdEnd = spanW - 3;

                for (; x < simdEnd; x += 4)
                {
                    int y0 = (v >> 16) & maskH;
                    int x0 = (u >> 16) & maskW;
                    int idx = (y0 << shiftW) + y0 + x0;
                    ulong t0 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b0 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t1 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b1 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t2 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b2 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
                    ulong t3 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
                    ulong b3 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
                    u += dudx; v += dvdx;

                    Vector256<uint> sepTop = Avx2.PermuteVar8x32(
                        Vector256.Create(t0, t1, t2, t3).AsInt32(), idxEvenOdd256.AsInt32()).AsUInt32();
                    Vector256<uint> sepBot = Avx2.PermuteVar8x32(
                        Vector256.Create(b0, b1, b2, b3).AsInt32(), idxEvenOdd256.AsInt32()).AsUInt32();

                    Vector256<ushort> s00 = Avx2.ConvertToVector256Int16(sepTop.GetLower().AsByte()).AsUInt16();
                    Vector256<ushort> s10 = Avx2.ConvertToVector256Int16(sepTop.GetUpper().AsByte()).AsUInt16();
                    Vector256<ushort> s01 = Avx2.ConvertToVector256Int16(sepBot.GetLower().AsByte()).AsUInt16();
                    Vector256<ushort> s11 = Avx2.ConvertToVector256Int16(sepBot.GetUpper().AsByte()).AsUInt16();

                    Vector128<int> wx4 = Sse2.And(Sse2.ShiftRightLogical(vU, 8), vMaskFF4);
                    Vector128<int> wy4 = Sse2.And(Sse2.ShiftRightLogical(vV, 8), vMaskFF4);
                    vU = Sse2.Add(vU, vStepU4);
                    vV = Sse2.Add(vV, vStepV4);

                    Vector256<ushort> wxW = Avx2.Shuffle(
                        Vector256.Create(wx4.AsByte(), wx4.AsByte()), wBroadcast256).AsUInt16();
                    Vector256<ushort> wyW = Avx2.Shuffle(
                        Vector256.Create(wy4.AsByte(), wy4.AsByte()), wBroadcast256).AsUInt16();
                    Vector256<ushort> invWxW = Avx2.Subtract(v256_256, wxW);
                    Vector256<ushort> invWyW = Avx2.Subtract(v256_256, wyW);

                    Vector256<ushort> top = Avx2.ShiftRightLogical(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(s00, invWxW), Avx2.MultiplyLow(s10, wxW)), v128_256), 8);
                    Vector256<ushort> bot = Avx2.ShiftRightLogical(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(s01, invWxW), Avx2.MultiplyLow(s11, wxW)), v128_256), 8);
                    Vector256<ushort> res = Avx2.ShiftRightLogical(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(top, invWyW), Avx2.MultiplyLow(bot, wyW)), v128_256), 8);

                    Vector128<byte> packed = Sse2.PackUnsignedSaturate(res.GetLower().AsInt16(), res.GetUpper().AsInt16());
                    packed.StoreUnsafe(ref dRow, (nuint)(x << 2));
                }
            }

            else if (useVec128)
            {
                x = RasterizeAffinePow2RepeatBilinearOpaqueRowVector128(
                    ref dRow, ref padBase, spanW, paddedW, maskW, maskH, shiftW, ref u, ref v, dudx, dvdx);
            }

            for (; x < spanW; x++)
            {
                int y0 = (v >> 16) & maskH;
                int x0 = (u >> 16) & maskW;
                int wx = (u >> 8) & 0xFF;
                int wy = (v >> 8) & 0xFF;
                int idx = (y0 << shiftW) + y0 + x0;
                uint pixel = BilinearOpaquePacked(
                    Unsafe.Add(ref padBase, idx),
                    Unsafe.Add(ref padBase, idx + 1),
                    Unsafe.Add(ref padBase, idx + paddedW),
                    Unsafe.Add(ref padBase, idx + paddedW + 1),
                    wx, wy);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, x << 2), pixel);
                u += dudx;
                v += dvdx;
            }
        }
    }

    /// <summary>
    /// 跨平台 <see cref="Vector128{T}"/> 4 像素 2 的冪次重複雙線性不透明仿射取樣掃描線核心（回傳已完成像素數）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int RasterizeAffinePow2RepeatBilinearOpaqueRowVector128(
        ref byte dRow,
        ref uint padBase,
        int spanW,
        int paddedW,
        int maskW,
        int maskH,
        int shiftW,
        ref int uRef,
        ref int vRef,
        int dudx,
        int dvdx)
    {
        if (!BitConverter.IsLittleEndian || !Vector128.IsHardwareAccelerated || spanW < 4) return 0;

        int u = uRef;
        int v = vRef;
        Vector128<ushort> v256 = Vector128.Create((ushort)256);
        Vector128<ushort> v128 = Vector128.Create((ushort)128);
        Vector128<byte> vZero = Vector128<byte>.Zero;
        int x = 0;
        int simdEnd = spanW - 3;

        for (; x < simdEnd; x += 4)
        {
            int y0 = (v >> 16) & maskH;
            int x0 = (u >> 16) & maskW;
            int idx = (y0 << shiftW) + y0 + x0;
            ushort wx0 = (ushort)((u >> 8) & 0xFF);
            ushort wy0 = (ushort)((v >> 8) & 0xFF);
            ulong t0 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
            ulong b0 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
            u += dudx; v += dvdx;

            y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
            ushort wx1 = (ushort)((u >> 8) & 0xFF);
            ushort wy1 = (ushort)((v >> 8) & 0xFF);
            ulong t1 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
            ulong b1 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
            u += dudx; v += dvdx;

            y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
            ushort wx2 = (ushort)((u >> 8) & 0xFF);
            ushort wy2 = (ushort)((v >> 8) & 0xFF);
            ulong t2 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
            ulong b2 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
            u += dudx; v += dvdx;

            y0 = (v >> 16) & maskH; x0 = (u >> 16) & maskW; idx = (y0 << shiftW) + y0 + x0;
            ushort wx3 = (ushort)((u >> 8) & 0xFF);
            ushort wy3 = (ushort)((v >> 8) & 0xFF);
            ulong t3 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx));
            ulong b3 = Unsafe.As<uint, ulong>(ref Unsafe.Add(ref padBase, idx + paddedW));
            u += dudx; v += dvdx;

            Vector128<byte> loPairT = Vector128.Create((uint)t0, (uint)t1, (uint)(t0 >> 32), (uint)(t1 >> 32)).AsByte();
            Vector128<byte> loPairB = Vector128.Create((uint)b0, (uint)b1, (uint)(b0 >> 32), (uint)(b1 >> 32)).AsByte();
            Vector128<ushort> wxLo = Vector128.Create(wx0 * 0x0001_0001_0001_0001UL, wx1 * 0x0001_0001_0001_0001UL).AsUInt16();
            Vector128<ushort> wyLo = Vector128.Create(wy0 * 0x0001_0001_0001_0001UL, wy1 * 0x0001_0001_0001_0001UL).AsUInt16();
            Vector128<ushort> resLo = BilinearPairVec128(loPairT, loPairB, wxLo, wyLo, v256, v128, vZero);

            Vector128<byte> hiPairT = Vector128.Create((uint)t2, (uint)t3, (uint)(t2 >> 32), (uint)(t3 >> 32)).AsByte();
            Vector128<byte> hiPairB = Vector128.Create((uint)b2, (uint)b3, (uint)(b2 >> 32), (uint)(b3 >> 32)).AsByte();
            Vector128<ushort> wxHi = Vector128.Create(wx2 * 0x0001_0001_0001_0001UL, wx3 * 0x0001_0001_0001_0001UL).AsUInt16();
            Vector128<ushort> wyHi = Vector128.Create(wy2 * 0x0001_0001_0001_0001UL, wy3 * 0x0001_0001_0001_0001UL).AsUInt16();
            Vector128<ushort> resHi = BilinearPairVec128(hiPairT, hiPairB, wxHi, wyHi, v256, v128, vZero);

            Vector128<byte> packed = Sse2.IsSupported
                ? Sse2.PackUnsignedSaturate(resLo.AsInt16(), resHi.AsInt16())
                : Vector128.Narrow(resLo, resHi);
            packed.StoreUnsafe(ref dRow, (nuint)(x << 2));
        }

        uRef = u;
        vRef = v;
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> BilinearPairVec128(
        Vector128<byte> pairT,
        Vector128<byte> pairB,
        Vector128<ushort> wx,
        Vector128<ushort> wy,
        Vector128<ushort> v256,
        Vector128<ushort> v128,
        Vector128<byte> vZero)
    {
        Vector128<ushort> s00 = Sse2.IsSupported ? Sse2.UnpackLow(pairT, vZero).AsUInt16() : Vector128.WidenLower(pairT);
        Vector128<ushort> s10 = Sse2.IsSupported ? Sse2.UnpackHigh(pairT, vZero).AsUInt16() : Vector128.WidenUpper(pairT);
        Vector128<ushort> s01 = Sse2.IsSupported ? Sse2.UnpackLow(pairB, vZero).AsUInt16() : Vector128.WidenLower(pairB);
        Vector128<ushort> s11 = Sse2.IsSupported ? Sse2.UnpackHigh(pairB, vZero).AsUInt16() : Vector128.WidenUpper(pairB);

        Vector128<ushort> invWx = v256 - wx;
        Vector128<ushort> invWy = v256 - wy;
        Vector128<ushort> top = ((s00 * invWx) + (s10 * wx) + v128) >>> 8;
        Vector128<ushort> bot = ((s01 * invWx) + (s11 * wx) + v128) >>> 8;
        return ((top * invWy) + (bot * wy) + v128) >>> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeAffineGeneralBilinear(
        byte[] buffer,
        int bufW,
        int xStart,
        int yStart,
        int yEnd,
        int spanW,
        uint[] padded,
        int paddedW,
        int imgW,
        int imgH,
        TileMode tileX,
        TileMode tileY,
        in Transform2D inv,
        double centerBias,
        int dudx,
        int dvdx,
        int opacityByte,
        bool isSrcMode,
        bool opaqueCopy)
    {
        int dstStride = bufW * 4;
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint padBase = ref MemoryMarshal.GetArrayDataReference(padded);
        bool clampX = tileX == TileMode.Clamp;
        bool clampY = tileY == TileMode.Clamp;
        int maxX16 = (imgW - 1) << 16;
        int maxY16 = (imgH - 1) << 16;

        double startPx = xStart + 0.5;
        double uBaseRow = (startPx * inv.M11) + ((yStart + 0.5) * inv.M21) + inv.Tx + centerBias;
        double vBaseRow = (startPx * inv.M12) + ((yStart + 0.5) * inv.M22) + inv.Ty + centerBias;
        double m21 = inv.M21;
        double m22 = inv.M22;

        for (int py = yStart; py < yEnd; py++)
        {
            int u = (int)Math.Round(uBaseRow * 65536.0);
            int v = (int)Math.Round(vBaseRow * 65536.0);
            uBaseRow += m21;
            vBaseRow += m22;

            int rowOff = (py * dstStride) + (xStart << 2);
            for (int x = 0; x < spanW; x++)
            {
                int x0, wx;
                if (clampX)
                {
                    if (u <= 0) { x0 = 0; wx = 0; }
                    else if (u >= maxX16) { x0 = imgW - 1; wx = 0; }
                    else { x0 = u >> 16; wx = (u >> 8) & 0xFF; }
                }
                else
                {
                    x0 = (u >> 16) % imgW;
                    if (x0 < 0) x0 += imgW;
                    wx = (u >> 8) & 0xFF;
                }

                int y0, wy;
                if (clampY)
                {
                    if (v <= 0) { y0 = 0; wy = 0; }
                    else if (v >= maxY16) { y0 = imgH - 1; wy = 0; }
                    else { y0 = v >> 16; wy = (v >> 8) & 0xFF; }
                }
                else
                {
                    y0 = (v >> 16) % imgH;
                    if (y0 < 0) y0 += imgH;
                    wy = (v >> 8) & 0xFF;
                }

                int idx = (y0 * paddedW) + x0;
                uint pixel = BilinearOpaquePacked(
                    Unsafe.Add(ref padBase, idx),
                    Unsafe.Add(ref padBase, idx + 1),
                    Unsafe.Add(ref padBase, idx + paddedW),
                    Unsafe.Add(ref padBase, idx + paddedW + 1),
                    wx, wy);

                int di = rowOff + (x << 2);
                if (opaqueCopy)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, di), pixel);
                }
                else if (isSrcMode)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, di), pixel);
                    Unsafe.Add(ref dstBase, di + 3) = (byte)opacityByte;
                }
                else
                {
                    SoftwareGraphicsRasterizer.BlendPixel(
                        buffer, di,
                        new Color((byte)pixel, (byte)(pixel >> 8), (byte)(pixel >> 16), (byte)opacityByte));
                }

                u += dudx;
                v += dvdx;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RasterizeAffineNearest(
        byte[] buffer,
        int bufW,
        int xStart,
        int yStart,
        int yEnd,
        int spanW,
        uint[] padded,
        int paddedW,
        int imgW,
        int imgH,
        TileMode tileX,
        TileMode tileY,
        in Transform2D inv,
        int dudx,
        int dvdx,
        int opacityByte,
        bool isSrcMode,
        bool opaqueCopy)
    {
        int dstStride = bufW * 4;
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint padBase = ref MemoryMarshal.GetArrayDataReference(padded);
        bool clampX = tileX == TileMode.Clamp;
        bool clampY = tileY == TileMode.Clamp;
        int maxX = imgW - 1;
        int maxY = imgH - 1;

        double startPx = xStart + 0.5;
        double uBaseRow = (startPx * inv.M11) + ((yStart + 0.5) * inv.M21) + inv.Tx;
        double vBaseRow = (startPx * inv.M12) + ((yStart + 0.5) * inv.M22) + inv.Ty;
        double m21 = inv.M21;
        double m22 = inv.M22;

        for (int py = yStart; py < yEnd; py++)
        {
            int u = (int)Math.Round(uBaseRow * 65536.0);
            int v = (int)Math.Round(vBaseRow * 65536.0);
            uBaseRow += m21;
            vBaseRow += m22;

            int rowOff = (py * dstStride) + (xStart << 2);
            for (int x = 0; x < spanW; x++)
            {
                int ix = u >> 16;
                int iy = v >> 16;
                int x0 = clampX ? Math.Clamp(ix, 0, maxX) : ((ix % imgW) is int mx && mx < 0 ? mx + imgW : ix % imgW);
                int y0 = clampY ? Math.Clamp(iy, 0, maxY) : ((iy % imgH) is int my && my < 0 ? my + imgH : iy % imgH);
                uint pixel = Unsafe.Add(ref padBase, (y0 * paddedW) + x0);

                int di = rowOff + (x << 2);
                if (opaqueCopy)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, di), pixel);
                }
                else if (isSrcMode)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, di), pixel);
                    Unsafe.Add(ref dstBase, di + 3) = (byte)opacityByte;
                }
                else
                {
                    SoftwareGraphicsRasterizer.BlendPixel(
                        buffer, di,
                        new Color((byte)pixel, (byte)(pixel >> 8), (byte)(pixel >> 16), (byte)opacityByte));
                }

                u += dudx;
                v += dvdx;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BilinearOpaquePacked(uint p00, uint p10, uint p01, uint p11, int wx, int wy)
    {
        int iwx = 256 - wx;
        int iwy = 256 - wy;

        int rTop = (((int)(p00 & 0xFF) * iwx) + ((int)(p10 & 0xFF) * wx) + 128) >> 8;
        int rBot = (((int)(p01 & 0xFF) * iwx) + ((int)(p11 & 0xFF) * wx) + 128) >> 8;
        int r = ((rTop * iwy) + (rBot * wy) + 128) >> 8;

        int gTop = (((int)((p00 >> 8) & 0xFF) * iwx) + ((int)((p10 >> 8) & 0xFF) * wx) + 128) >> 8;
        int gBot = (((int)((p01 >> 8) & 0xFF) * iwx) + ((int)((p11 >> 8) & 0xFF) * wx) + 128) >> 8;
        int g = ((gTop * iwy) + (gBot * wy) + 128) >> 8;

        int bTop = (((int)((p00 >> 16) & 0xFF) * iwx) + ((int)((p10 >> 16) & 0xFF) * wx) + 128) >> 8;
        int bBot = (((int)((p01 >> 16) & 0xFF) * iwx) + ((int)((p11 >> 16) & 0xFF) * wx) + 128) >> 8;
        int b = ((bTop * iwy) + (bBot * wy) + 128) >> 8;

        return (uint)r | ((uint)g << 8) | ((uint)b << 16) | 0xFF000000u;
    }
}

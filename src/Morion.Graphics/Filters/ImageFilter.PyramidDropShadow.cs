using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    /// <summary>
    /// 中大半徑（σ &gt;= 3.0）2× 單通道 Alpha 金字塔陰影管線：
    /// Decal 位移 Alpha 擷取＋2× 降採樣 → 單通道 Q8 對稱高斯（或 3-pass Box）模糊 →
    /// 融合 vpavgb (3/4, 1/4) 2× 升採樣與 AVX-512BW / AVX2 全 SIMD 陰影合成。全程池化零 GC、零 unsafe。
    /// </summary>
    internal static bool TryProcessPyramidDropShadowInto(
        RgbaImage src, byte[] dst, float dx, float dy, float sx, float sy,
        Color color, bool shadowOnly, out bool anyAlpha)
    {
        anyAlpha = true;
        int w = src.Width;
        int h = src.Height;
        if ((!Avx512BW.IsSupported && !Avx2.IsSupported) ||
            w < 64 || h < 64 ||
            (sx < 3.0f && sy < 3.0f) ||
            sx > 24f || sy > 24f ||
            dst.Length < w * h * 4)
        {
            return false;
        }

        bool decX = sx >= 3.0f;
        bool decY = sy >= 3.0f;
        int dw = decX ? (w + 1) >> 1 : w;
        int dh = decY ? (h + 1) >> 1 : h;
        if (dw < 16 || dh < 16) return false;

        float sxPrime = decX ? MathF.Sqrt(MathF.Max(0.25f, (sx * sx) - 0.5f)) * 0.5f : sx;
        float syPrime = decY ? MathF.Sqrt(MathF.Max(0.25f, (sy * sy) - 0.5f)) * 0.5f : sy;
        int idxDx = (int)MathF.Round(dx);
        int idxDy = (int)MathF.Round(dy);
        int planeLen = dw * dh;

        byte[] downA = ArrayPool<byte>.Shared.Rent(planeLen);
        byte[] midA = ArrayPool<byte>.Shared.Rent(planeLen);
        try
        {
            byte[] s = src.RgbaPixels;
            if (decX && decY)
            {
                DownsampleAlpha2x2Decal(s, w, h, idxDx, idxDy, downA, dw, dh);
            }
            else if (decX)
            {
                DownsampleAlpha2x1Decal(s, w, h, idxDx, idxDy, downA, dw, dh);
            }
            else
            {
                DownsampleAlpha1x2Decal(s, w, h, idxDx, idxDy, downA, dw, dh);
            }

            // Stage 2a: vertical single-channel Decal blur (downA -> midA)
            if (syPrime <= 3.2f)
            {
                Span<ushort> weightsY = stackalloc ushort[MaxQ8GaussianRadius + 1];
                BuildSymmetricGaussianWeightsQ8(syPrime, weightsY, out int radY);
                BlurVerticalAlphaQ8Decal(downA, midA, dw, dh, weightsY, radY);
            }
            else
            {
                BlurVerticalAlpha3PassBoxDecal(downA, midA, dw, dh, syPrime);
            }

            // Stage 2b: horizontal single-channel Decal blur + fused color.A scale (midA -> downA)
            if (sxPrime <= 3.2f)
            {
                Span<ushort> weightsX = stackalloc ushort[MaxQ8GaussianRadius + 1];
                BuildSymmetricGaussianWeightsQ8(sxPrime, weightsX, out int radX);
                BlurHorizontalAlphaQ8Decal(midA, downA, dw, dh, weightsX, radX, color.A);
            }
            else
            {
                BlurHorizontalAlpha3PassBoxDecal(midA, downA, dw, dh, sxPrime, color.A);
            }

            // Stage 3: fused 2× bilinear alpha upsample + full-SIMD SrcOver shadow composite
            anyAlpha = UpsampleAndCompositeDropShadow(s, dst, w, h, downA, dw, dh, decX, decY, color, shadowOnly);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(midA);
            ArrayPool<byte>.Shared.Return(downA);
        }
    }

    // ──────────────────────── Stage 1: Decal Shifted Alpha Downsample ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DownsampleAlpha2x2Decal(
        byte[] src, int sw, int sh, int idxDx, int idxDy, byte[] dst, int dw, int dh)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        bool oddW = (sw & 1) != 0;
        bool oddH = (sh & 1) != 0;

        int gxIntStart = Math.Clamp((idxDx + 1) >> 1, 0, dw);
        int gxIntEnd = Math.Min(oddW ? dw - 1 : dw, (sw + idxDx) >> 1);
        if (gxIntEnd < gxIntStart) gxIntEnd = gxIntStart;

        bool useAvx512 = Avx512F.IsSupported && Avx512BW.IsSupported;
        bool useAvx2 = !useAvx512 && Avx2.IsSupported;
        Vector512<uint> vTwo512 = Vector512.Create(2u);
        Vector512<ulong> vMaskFF512 = Vector512.Create(0xFFUL);
        Vector256<uint> vTwo256 = Vector256.Create(2u);
        Vector128<byte> pack4Idx = Vector128.Create(
            (byte)0, 4, 8, 12, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);
        int sStride = sw * 4;

        for (int gy = 0; gy < dh; gy++)
        {
            ref byte dRow = ref Unsafe.Add(ref dBase, gy * dw);
            int sy0 = (gy << 1) - idxDy;
            int sy1 = sy0 + 1;
            if (oddH && gy == dh - 1 && sy0 == sh - 1) sy1 = sy0;

            bool y0Ok = (uint)sy0 < (uint)sh;
            bool y1Ok = (uint)sy1 < (uint)sh;
            if (!y0Ok && !y1Ok)
            {
                dst.AsSpan(gy * dw, dw).Clear();
                continue;
            }

            if (gxIntStart > 0)
            {
                dst.AsSpan(gy * dw, gxIntStart).Clear();
                if ((idxDx & 1) != 0 && gxIntStart - 1 < dw)
                {
                    DownsampleAlpha2x2BorderTail(ref sBase, sw, sh, idxDx, sStride, sy0, sy1, y0Ok, y1Ok, oddW, gxIntStart - 1, gxIntStart, ref dRow);
                }
            }

            if (y0Ok && y1Ok)
            {
                ref byte sRow0 = ref Unsafe.Add(ref sBase, sy0 * sStride);
                ref byte sRow1 = ref Unsafe.Add(ref sBase, sy1 * sStride);
                int gx = gxIntStart;

                if (useAvx512)
                {
                    int simdEnd = gxIntEnd - 7;
                    for (; gx < simdEnd; gx += 8)
                    {
                        nuint sOff = (nuint)(((gx << 1) - idxDx) << 2);
                        Vector512<uint> r0 = Vector512.LoadUnsafe(ref sRow0, sOff).AsUInt32();
                        Vector512<uint> r1 = Vector512.LoadUnsafe(ref sRow1, sOff).AsUInt32();
                        Vector512<uint> sum = Avx512F.Add(
                            Avx512F.ShiftRightLogical(r0, 24),
                            Avx512F.ShiftRightLogical(r1, 24));
                        Vector512<uint> pair = Avx512F.ShiftRightLogical(
                            Avx512F.Add(
                                Avx512F.Add(sum, Avx512F.ShiftRightLogical(sum.AsUInt64(), 32).AsUInt32()),
                                vTwo512),
                            2);
                        Vector512<ulong> masked = Avx512F.And(pair.AsUInt64(), vMaskFF512);
                        ulong packed8 = Avx512F.ConvertToVector128Byte(masked.AsInt64()).AsUInt64().ToScalar();
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, gx), packed8);
                    }
                }
                else if (useAvx2)
                {
                    int simdEnd = gxIntEnd - 3;
                    for (; gx < simdEnd; gx += 4)
                    {
                        nuint sOff = (nuint)(((gx << 1) - idxDx) << 2);
                        Vector256<uint> r0 = Vector256.LoadUnsafe(ref sRow0, sOff).AsUInt32();
                        Vector256<uint> r1 = Vector256.LoadUnsafe(ref sRow1, sOff).AsUInt32();
                        Vector256<uint> sum = Avx2.Add(
                            Avx2.ShiftRightLogical(r0, 24),
                            Avx2.ShiftRightLogical(r1, 24));
                        Vector256<uint> pair = Avx2.ShiftRightLogical(
                            Avx2.Add(
                                Avx2.Add(sum, Avx2.ShiftRightLogical(sum.AsUInt64(), 32).AsUInt32()),
                                vTwo256),
                            2);
                        Vector128<byte> packed = Avx2.PermuteVar8x32(pair.AsInt32(), Vector256.Create(0, 2, 4, 6, 0, 0, 0, 0))
                            .GetLower().AsByte();
                        packed = Ssse3.Shuffle(packed, pack4Idx);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, gx), packed.AsUInt32().ToScalar());
                    }
                }

                for (; gx < gxIntEnd; gx++)
                {
                    int sx0 = (gx << 1) - idxDx;
                    int o0 = sx0 << 2;
                    int a = Unsafe.Add(ref sRow0, o0 + 3) + Unsafe.Add(ref sRow0, o0 + 7)
                          + Unsafe.Add(ref sRow1, o0 + 3) + Unsafe.Add(ref sRow1, o0 + 7);
                    Unsafe.Add(ref dRow, gx) = (byte)((a + 2) >> 2);
                }

                if (gxIntEnd < dw)
                {
                    DownsampleAlpha2x2BorderTail(ref sBase, sw, sh, idxDx, sStride, sy0, sy1, y0Ok, y1Ok, oddW, gxIntEnd, dw, ref dRow);
                }
            }
            else
            {
                DownsampleAlpha2x2BorderTail(ref sBase, sw, sh, idxDx, sStride, sy0, sy1, y0Ok, y1Ok, oddW, gxIntStart, dw, ref dRow);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DownsampleAlpha2x2BorderTail(
        ref byte sBase, int sw, int sh, int idxDx, int sStride,
        int sy0, int sy1, bool y0Ok, bool y1Ok, bool oddW,
        int gxStart, int dw, ref byte dRow)
    {
        for (int gx = gxStart; gx < dw; gx++)
        {
            int sx0 = (gx << 1) - idxDx;
            int sx1 = sx0 + 1;
            if (oddW && gx == dw - 1 && sx0 == sw - 1) sx1 = sx0;

            int a = 0;
            if ((uint)sx0 < (uint)sw)
            {
                if (y0Ok) a += Unsafe.Add(ref sBase, (sy0 * sStride) + (sx0 << 2) + 3);
                if (y1Ok) a += Unsafe.Add(ref sBase, (sy1 * sStride) + (sx0 << 2) + 3);
            }
            if ((uint)sx1 < (uint)sw)
            {
                if (y0Ok) a += Unsafe.Add(ref sBase, (sy0 * sStride) + (sx1 << 2) + 3);
                if (y1Ok) a += Unsafe.Add(ref sBase, (sy1 * sStride) + (sx1 << 2) + 3);
            }
            Unsafe.Add(ref dRow, gx) = (byte)((a + 2) >> 2);
        }
    }

    private static void DownsampleAlpha2x1Decal(
        byte[] src, int sw, int sh, int idxDx, int idxDy, byte[] dst, int dw, int dh)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        bool oddW = (sw & 1) != 0;
        int sStride = sw * 4;

        for (int gy = 0; gy < dh; gy++)
        {
            int sy = gy - idxDy;
            if ((uint)sy >= (uint)sh)
            {
                dst.AsSpan(gy * dw, dw).Clear();
                continue;
            }
            ref byte sRow = ref Unsafe.Add(ref sBase, sy * sStride);
            ref byte dRow = ref Unsafe.Add(ref dBase, gy * dw);
            for (int gx = 0; gx < dw; gx++)
            {
                int sx0 = (gx << 1) - idxDx;
                int sx1 = sx0 + 1;
                if (oddW && gx == dw - 1 && sx0 == sw - 1) sx1 = sx0;
                int a = 0;
                if ((uint)sx0 < (uint)sw) a += Unsafe.Add(ref sRow, (sx0 << 2) + 3);
                if ((uint)sx1 < (uint)sw) a += Unsafe.Add(ref sRow, (sx1 << 2) + 3);
                Unsafe.Add(ref dRow, gx) = (byte)((a + 1) >> 1);
            }
        }
    }

    private static void DownsampleAlpha1x2Decal(
        byte[] src, int sw, int sh, int idxDx, int idxDy, byte[] dst, int dw, int dh)
    {
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        bool oddH = (sh & 1) != 0;
        int sStride = sw * 4;

        for (int gy = 0; gy < dh; gy++)
        {
            int sy0 = (gy << 1) - idxDy;
            int sy1 = sy0 + 1;
            if (oddH && gy == dh - 1 && sy0 == sh - 1) sy1 = sy0;
            bool y0Ok = (uint)sy0 < (uint)sh;
            bool y1Ok = (uint)sy1 < (uint)sh;
            if (!y0Ok && !y1Ok)
            {
                dst.AsSpan(gy * dw, dw).Clear();
                continue;
            }
            ref byte dRow = ref Unsafe.Add(ref dBase, gy * dw);
            for (int gx = 0; gx < dw; gx++)
            {
                int sx = gx - idxDx;
                if ((uint)sx >= (uint)sw)
                {
                    Unsafe.Add(ref dRow, gx) = 0;
                    continue;
                }
                int o = (sx << 2) + 3;
                int a = (y0Ok ? Unsafe.Add(ref sBase, (sy0 * sStride) + o) : 0)
                      + (y1Ok ? Unsafe.Add(ref sBase, (sy1 * sStride) + o) : 0);
                Unsafe.Add(ref dRow, gx) = (byte)((a + 1) >> 1);
            }
        }
    }

    // ──────────────────────── Stage 2: Single-Channel Decal Blur ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurVerticalAlphaQ8Decal(
        byte[] src, byte[] dst, int dw, int dh, ReadOnlySpan<ushort> weights, int rad)
    {
        if (rad <= 0)
        {
            src.AsSpan(0, dw * dh).CopyTo(dst);
            return;
        }

        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ushort w0 = weights[0];
        bool useAvx512 = Avx512BW.IsSupported && dw >= 32;
        int x = 0;

        if (useAvx512)
        {
            Vector512<ushort> vW0 = Vector512.Create(w0);
            Vector512<ushort> v128 = Vector512.Create((ushort)128);
            Span<Vector512<ushort>> vW = stackalloc Vector512<ushort>[rad + 1];
            for (int k = 1; k <= rad; k++) vW[k] = Vector512.Create(weights[k]);

            int intStart = Math.Min(dh, rad);
            int intEnd = Math.Max(intStart, dh - rad);

            for (; x + 32 <= dw; x += 32)
            {
                int y = 0;
                for (; y < intStart; y++)
                {
                    Vector512<ushort> acc = Avx512BW.Add(
                        Avx512BW.MultiplyLow(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)((y * dw) + x))).AsUInt16(), vW0),
                        v128);
                    for (int k = 1; k <= rad; k++)
                    {
                        Vector512<ushort> sum = Vector512<ushort>.Zero;
                        int ym = y - k;
                        int yp = y + k;
                        if (ym >= 0) sum = Avx512BW.Add(sum, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)((ym * dw) + x))).AsUInt16());
                        if (yp < dh) sum = Avx512BW.Add(sum, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)((yp * dw) + x))).AsUInt16());
                        acc = Avx512BW.Add(acc, Avx512BW.MultiplyLow(sum, vW[k]));
                    }
                    Avx512BW.ConvertToVector256Byte(Avx512BW.ShiftRightLogical(acc, 8).AsInt16())
                        .StoreUnsafe(ref dBase, (nuint)((y * dw) + x));
                }

                for (; y < intEnd; y++)
                {
                    int rowOff = (y * dw) + x;
                    Vector512<ushort> acc = Avx512BW.Add(
                        Avx512BW.MultiplyLow(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)rowOff)).AsUInt16(), vW0),
                        v128);
                    for (int k = 1; k <= rad; k++)
                    {
                        int kOff = k * dw;
                        Vector512<ushort> vm = Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)(rowOff - kOff))).AsUInt16();
                        Vector512<ushort> vp = Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)(rowOff + kOff))).AsUInt16();
                        acc = Avx512BW.Add(acc, Avx512BW.MultiplyLow(Avx512BW.Add(vm, vp), vW[k]));
                    }
                    Avx512BW.ConvertToVector256Byte(Avx512BW.ShiftRightLogical(acc, 8).AsInt16())
                        .StoreUnsafe(ref dBase, (nuint)rowOff);
                }

                for (; y < dh; y++)
                {
                    Vector512<ushort> acc = Avx512BW.Add(
                        Avx512BW.MultiplyLow(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)((y * dw) + x))).AsUInt16(), vW0),
                        v128);
                    for (int k = 1; k <= rad; k++)
                    {
                        Vector512<ushort> sum = Vector512<ushort>.Zero;
                        int ym = y - k;
                        int yp = y + k;
                        if (ym >= 0) sum = Avx512BW.Add(sum, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)((ym * dw) + x))).AsUInt16());
                        if (yp < dh) sum = Avx512BW.Add(sum, Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref sBase, (nuint)((yp * dw) + x))).AsUInt16());
                        acc = Avx512BW.Add(acc, Avx512BW.MultiplyLow(sum, vW[k]));
                    }
                    Avx512BW.ConvertToVector256Byte(Avx512BW.ShiftRightLogical(acc, 8).AsInt16())
                        .StoreUnsafe(ref dBase, (nuint)((y * dw) + x));
                }
            }
        }

        if (Avx2.IsSupported && x + 16 <= dw)
        {
            Vector256<ushort> vW0 = Vector256.Create(w0);
            Vector256<ushort> v128 = Vector256.Create((ushort)128);
            Span<Vector256<ushort>> vW = stackalloc Vector256<ushort>[rad + 1];
            for (int k = 1; k <= rad; k++) vW[k] = Vector256.Create(weights[k]);

            for (; x + 16 <= dw; x += 16)
            {
                for (int y = 0; y < dh; y++)
                {
                    int rowOff = (y * dw) + x;
                    Vector256<ushort> acc = Avx2.Add(
                        Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref sBase, (nuint)rowOff)).AsUInt16(), vW0),
                        v128);
                    for (int k = 1; k <= rad; k++)
                    {
                        Vector256<ushort> sum = Vector256<ushort>.Zero;
                        int ym = y - k;
                        int yp = y + k;
                        if (ym >= 0) sum = Avx2.Add(sum, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref sBase, (nuint)((ym * dw) + x))).AsUInt16());
                        if (yp < dh) sum = Avx2.Add(sum, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref sBase, (nuint)((yp * dw) + x))).AsUInt16());
                        acc = Avx2.Add(acc, Avx2.MultiplyLow(sum, vW[k]));
                    }
                    Vector256<ushort> q = Avx2.ShiftRightLogical(acc, 8);
                    Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16())
                        .StoreUnsafe(ref dBase, (nuint)rowOff);
                }
            }
        }

        for (; x < dw; x++)
        {
            for (int y = 0; y < dh; y++)
            {
                int acc = (Unsafe.Add(ref sBase, (y * dw) + x) * w0) + 128;
                for (int k = 1; k <= rad; k++)
                {
                    int ym = y - k;
                    int yp = y + k;
                    int s = (ym >= 0 ? Unsafe.Add(ref sBase, (ym * dw) + x) : 0)
                          + (yp < dh ? Unsafe.Add(ref sBase, (yp * dw) + x) : 0);
                    acc += s * weights[k];
                }
                Unsafe.Add(ref dBase, (y * dw) + x) = (byte)(acc >> 8);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurHorizontalAlphaQ8Decal(
        byte[] src, byte[] dst, int dw, int dh, ReadOnlySpan<ushort> weights, int rad, byte colorA)
    {
        bool scaleA = colorA < 255;
        int padLen = dw + (rad * 2);
        byte[]? rentedPad = padLen > 4096 ? ArrayPool<byte>.Shared.Rent(padLen) : null;
        Span<byte> rowPad = rentedPad is null ? stackalloc byte[padLen] : rentedPad.AsSpan(0, padLen);
        try
        {
            if (rad > 0)
            {
                rowPad[..rad].Clear();
                rowPad.Slice(rad + dw, rad).Clear();
            }

            ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
            ref byte dBase = ref MemoryMarshal.GetArrayDataReference(dst);
            ref byte pBase = ref MemoryMarshal.GetReference(rowPad);
            ushort w0 = weights[0];

            bool useAvx512 = Avx512BW.IsSupported && dw >= 32;
            bool useAvx2 = !useAvx512 && Avx2.IsSupported && dw >= 16;

            Vector512<ushort> vW0_512 = useAvx512 ? Vector512.Create(w0) : default;
            Vector512<ushort> v128_512 = useAvx512 ? Vector512.Create((ushort)128) : default;
            Vector512<ushort> v257_512 = useAvx512 ? Vector512.Create((ushort)257) : default;
            Vector512<ushort> vColorA512 = useAvx512 ? Vector512.Create((ushort)colorA) : default;
            Span<Vector512<ushort>> vW512 = useAvx512 ? stackalloc Vector512<ushort>[rad + 1] : default;
            if (useAvx512)
            {
                for (int k = 1; k <= rad; k++) vW512[k] = Vector512.Create(weights[k]);
            }

            Vector256<ushort> vW0_256 = useAvx2 ? Vector256.Create(w0) : default;
            Vector256<ushort> v128_256 = useAvx2 ? Vector256.Create((ushort)128) : default;
            Vector256<ushort> v257_256 = useAvx2 ? Vector256.Create((ushort)257) : default;
            Vector256<ushort> vColorA256 = useAvx2 ? Vector256.Create((ushort)colorA) : default;
            Span<Vector256<ushort>> vW256 = useAvx2 ? stackalloc Vector256<ushort>[rad + 1] : default;
            if (useAvx2)
            {
                for (int k = 1; k <= rad; k++) vW256[k] = Vector256.Create(weights[k]);
            }

            for (int y = 0; y < dh; y++)
            {
                int rowOff = y * dw;
                src.AsSpan(rowOff, dw).CopyTo(rowPad.Slice(rad, dw));
                ref byte dRow = ref Unsafe.Add(ref dBase, rowOff);
                int x = 0;

                if (useAvx512)
                {
                    for (; x + 32 <= dw; x += 32)
                    {
                        int cOff = x + rad;
                        Vector512<ushort> acc = Avx512BW.Add(
                            Avx512BW.MultiplyLow(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref pBase, (nuint)cOff)).AsUInt16(), vW0_512),
                            v128_512);
                        for (int k = 1; k <= rad; k++)
                        {
                            Vector512<ushort> vl = Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref pBase, (nuint)(cOff - k))).AsUInt16();
                            Vector512<ushort> vr = Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref pBase, (nuint)(cOff + k))).AsUInt16();
                            acc = Avx512BW.Add(acc, Avx512BW.MultiplyLow(Avx512BW.Add(vl, vr), vW512[k]));
                        }
                        Vector512<ushort> q = Avx512BW.ShiftRightLogical(acc, 8);
                        if (scaleA)
                        {
                            q = Avx512BW.MultiplyHigh(Avx512BW.Add(Avx512BW.MultiplyLow(q, vColorA512), v128_512), v257_512);
                        }
                        Avx512BW.ConvertToVector256Byte(q.AsInt16()).StoreUnsafe(ref dRow, (nuint)x);
                    }
                }
                else if (useAvx2)
                {
                    for (; x + 16 <= dw; x += 16)
                    {
                        int cOff = x + rad;
                        Vector256<ushort> acc = Avx2.Add(
                            Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref pBase, (nuint)cOff)).AsUInt16(), vW0_256),
                            v128_256);
                        for (int k = 1; k <= rad; k++)
                        {
                            Vector256<ushort> vl = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref pBase, (nuint)(cOff - k))).AsUInt16();
                            Vector256<ushort> vr = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref pBase, (nuint)(cOff + k))).AsUInt16();
                            acc = Avx2.Add(acc, Avx2.MultiplyLow(Avx2.Add(vl, vr), vW256[k]));
                        }
                        Vector256<ushort> q = Avx2.ShiftRightLogical(acc, 8);
                        if (scaleA)
                        {
                            q = Avx2.MultiplyHigh(Avx2.Add(Avx2.MultiplyLow(q, vColorA256), v128_256), v257_256);
                        }
                        Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16()).StoreUnsafe(ref dRow, (nuint)x);
                    }
                }

                for (; x < dw; x++)
                {
                    int cOff = x + rad;
                    int acc = (Unsafe.Add(ref pBase, cOff) * w0) + 128;
                    for (int k = 1; k <= rad; k++)
                    {
                        acc += (Unsafe.Add(ref pBase, cOff - k) + Unsafe.Add(ref pBase, cOff + k)) * weights[k];
                    }
                    int a = acc >> 8;
                    Unsafe.Add(ref dRow, x) = scaleA ? (byte)((((a * colorA) + 128) * 257) >> 16) : (byte)a;
                }
            }
        }
        finally
        {
            if (rentedPad is not null) ArrayPool<byte>.Shared.Return(rentedPad);
        }
    }

    private static void BlurVerticalAlpha3PassBoxDecal(byte[] src, byte[] dst, int dw, int dh, float syPrime)
    {
        ComputeBoxRadii3Pass(syPrime, out int r0, out int r1, out int r2);
        r0 = Math.Min(r0, dh - 1);
        r1 = Math.Min(r1, dh - 1);
        r2 = Math.Min(r2, dh - 1);

        byte[] tmp = ArrayPool<byte>.Shared.Rent(dw * dh);
        try
        {
            for (int col = 0; col < dw; col += 64)
            {
                int len = Math.Min(64, dw - col);
                BoxBlurVerticalBytesDecal(src, dw, col, dst, dw, col, dh, len, r0);
                BoxBlurVerticalBytesDecal(dst, dw, col, tmp, dw, col, dh, len, r1);
                BoxBlurVerticalBytesDecal(tmp, dw, col, dst, dw, col, dh, len, r2);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    private static void BlurHorizontalAlpha3PassBoxDecal(byte[] src, byte[] dst, int dw, int dh, float sxPrime, byte colorA)
    {
        ComputeBoxRadii3Pass(sxPrime, out int r0, out int r1, out int r2);
        r0 = Math.Min(r0, dw - 1);
        r1 = Math.Min(r1, dw - 1);
        r2 = Math.Min(r2, dw - 1);
        bool scaleA = colorA < 255;

        byte[] tmp = ArrayPool<byte>.Shared.Rent(dw);
        try
        {
            for (int y = 0; y < dh; y++)
            {
                int off = y * dw;
                ReadOnlySpan<byte> sRow = src.AsSpan(off, dw);
                Span<byte> dRow = dst.AsSpan(off, dw);
                BoxBlurHorizontal1ByteRowDecal(sRow, dRow, dw, r0);
                BoxBlurHorizontal1ByteRowDecal(dRow, tmp, dw, r1);
                BoxBlurHorizontal1ByteRowDecal(tmp, dRow, dw, r2);
                if (scaleA)
                {
                    for (int x = 0; x < dw; x++)
                    {
                        dRow[x] = (byte)((((dRow[x] * colorA) + 128) * 257) >> 16);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    // ──────────────────────── Stage 3: Fused Alpha Upsample + Full-SIMD Composite ────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool UpsampleAndCompositeDropShadow(
        byte[] sPixels, byte[] dstPixels, int w, int h,
        byte[] downA, int dw, int dh, bool decX, bool decY,
        Color shadowColor, bool shadowOnly)
    {
        byte[]? rentedV = (decY && dw > 4096) ? ArrayPool<byte>.Shared.Rent(dw) : null;
        byte[]? rentedS = (decX && w > 4096) ? ArrayPool<byte>.Shared.Rent(w) : null;
        Span<byte> vRow = decY ? (rentedV is null ? stackalloc byte[dw] : rentedV.AsSpan(0, dw)) : default;
        Span<byte> shRow = decX ? (rentedS is null ? stackalloc byte[w] : rentedS.AsSpan(0, w)) : default;
        try
        {
            ref byte dAlphaBase = ref MemoryMarshal.GetArrayDataReference(downA);
            ref byte vRowRef = ref MemoryMarshal.GetReference(vRow);
            ref byte shRowRef = ref MemoryMarshal.GetReference(shRow);
            bool oddH = (h & 1) != 0;
            bool hasAlpha = false;
            uint shadowRgb = (uint)shadowColor.R | ((uint)shadowColor.G << 8) | ((uint)shadowColor.B << 16);

            for (int y = 0; y < h; y++)
            {
                if (decY)
                {
                    int sy = y >> 1;
                    int nbr;
                    if (y == 0 || (oddH && y == h - 1)) nbr = sy;
                    else if ((y & 1) == 0) nbr = sy - 1;
                    else nbr = sy + 1 < dh ? sy + 1 : dh - 1;

                    ref byte sCur = ref Unsafe.Add(ref dAlphaBase, sy * dw);
                    if (sy == nbr)
                    {
                        if (decX)
                        {
                            UpsampleAlphaRowX2(ref sCur, dw, ref shRowRef, w);
                            if (CompositeShadowRowSimd(sPixels, dstPixels, w, y, ref shRowRef, shadowRgb, shadowColor, shadowOnly))
                                hasAlpha = true;
                        }
                        else if (CompositeShadowRowSimd(sPixels, dstPixels, w, y, ref sCur, shadowRgb, shadowColor, shadowOnly))
                        {
                            hasAlpha = true;
                        }
                    }
                    else
                    {
                        BlendBytesAvg31(ref sCur, ref Unsafe.Add(ref dAlphaBase, nbr * dw), ref vRowRef, dw);
                        if (decX)
                        {
                            UpsampleAlphaRowX2(ref vRowRef, dw, ref shRowRef, w);
                            if (CompositeShadowRowSimd(sPixels, dstPixels, w, y, ref shRowRef, shadowRgb, shadowColor, shadowOnly))
                                hasAlpha = true;
                        }
                        else if (CompositeShadowRowSimd(sPixels, dstPixels, w, y, ref vRowRef, shadowRgb, shadowColor, shadowOnly))
                        {
                            hasAlpha = true;
                        }
                    }
                }
                else
                {
                    ref byte sCur = ref Unsafe.Add(ref dAlphaBase, y * dw);
                    UpsampleAlphaRowX2(ref sCur, dw, ref shRowRef, w);
                    if (CompositeShadowRowSimd(sPixels, dstPixels, w, y, ref shRowRef, shadowRgb, shadowColor, shadowOnly))
                        hasAlpha = true;
                }
            }
            return hasAlpha;
        }
        finally
        {
            if (rentedS is not null) ArrayPool<byte>.Shared.Return(rentedS);
            if (rentedV is not null) ArrayPool<byte>.Shared.Return(rentedV);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendBytesAvg31(ref byte rCur, ref byte rNbr, ref byte dst, int count)
    {
        int i = 0;
        if (Avx512BW.IsSupported && count >= 64)
        {
            for (; i + 64 <= count; i += 64)
            {
                Vector512<byte> cur = Vector512.LoadUnsafe(ref rCur, (nuint)i);
                Vector512<byte> nbr = Vector512.LoadUnsafe(ref rNbr, (nuint)i);
                Avx512BW.Average(cur, Avx512BW.Average(cur, nbr)).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        if (Avx2.IsSupported)
        {
            for (; i + 32 <= count; i += 32)
            {
                Vector256<byte> cur = Vector256.LoadUnsafe(ref rCur, (nuint)i);
                Vector256<byte> nbr = Vector256.LoadUnsafe(ref rNbr, (nuint)i);
                Avx2.Average(cur, Avx2.Average(cur, nbr)).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        for (; i < count; i++)
        {
            int c = Unsafe.Add(ref rCur, i);
            int n = Unsafe.Add(ref rNbr, i);
            Unsafe.Add(ref dst, i) = (byte)((c + ((c + n + 1) >> 1) + 1) >> 1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UpsampleAlphaRowX2(ref byte sRow, int sw, ref byte dRow, int dw)
    {
        dRow = sRow;
        if (dw > 1)
        {
            int c = sRow;
            int n = sw > 1 ? Unsafe.Add(ref sRow, 1) : c;
            Unsafe.Add(ref dRow, 1) = (byte)((c + ((c + n + 1) >> 1) + 1) >> 1);
        }

        int dx = 1;
        if (Avx512BW.IsSupported && Avx512F.IsSupported && sw >= 34)
        {
            int simdLimit = sw - 33;
            for (; dx <= simdLimit; dx += 32)
            {
                Vector256<byte> prev = Vector256.LoadUnsafe(ref sRow, (nuint)(dx - 1));
                Vector256<byte> cur = Vector256.LoadUnsafe(ref sRow, (nuint)dx);
                Vector256<byte> next = Vector256.LoadUnsafe(ref sRow, (nuint)(dx + 1));
                Vector256<byte> even = Avx2.Average(cur, Avx2.Average(cur, prev));
                Vector256<byte> odd = Avx2.Average(cur, Avx2.Average(cur, next));
                Vector256<byte> lo = Avx2.UnpackLow(even, odd);
                Vector256<byte> hi = Avx2.UnpackHigh(even, odd);
                nuint dOff = (nuint)(dx << 1);
                Avx2.Permute2x128(lo, hi, 0x20).StoreUnsafe(ref dRow, dOff);
                Avx2.Permute2x128(lo, hi, 0x31).StoreUnsafe(ref dRow, dOff + 32);
            }
        }
        else if (Avx2.IsSupported && sw >= 18)
        {
            int simdLimit = sw - 17;
            for (; dx <= simdLimit; dx += 16)
            {
                Vector128<byte> prev = Vector128.LoadUnsafe(ref sRow, (nuint)(dx - 1));
                Vector128<byte> cur = Vector128.LoadUnsafe(ref sRow, (nuint)dx);
                Vector128<byte> next = Vector128.LoadUnsafe(ref sRow, (nuint)(dx + 1));
                Vector128<byte> even = Sse2.Average(cur, Sse2.Average(cur, prev));
                Vector128<byte> odd = Sse2.Average(cur, Sse2.Average(cur, next));
                nuint dOff = (nuint)(dx << 1);
                Sse2.UnpackLow(even, odd).StoreUnsafe(ref dRow, dOff);
                Sse2.UnpackHigh(even, odd).StoreUnsafe(ref dRow, dOff + 16);
            }
        }

        for (; dx < sw; dx++)
        {
            int outX = dx << 1;
            int c = Unsafe.Add(ref sRow, dx);
            if (outX == dw - 1)
            {
                Unsafe.Add(ref dRow, outX) = (byte)c;
            }
            else
            {
                int p = Unsafe.Add(ref sRow, dx - 1);
                Unsafe.Add(ref dRow, outX) = (byte)((c + ((c + p + 1) >> 1) + 1) >> 1);
            }

            if (outX + 1 < dw)
            {
                int n = dx + 1 < sw ? Unsafe.Add(ref sRow, dx + 1) : c;
                Unsafe.Add(ref dRow, outX + 1) = (byte)((c + ((c + n + 1) >> 1) + 1) >> 1);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool CompositeShadowRowSimd(
        byte[] sPixels, byte[] dstPixels, int imgW, int y,
        ref byte shRowRef, uint shadowRgb, Color shadowColor, bool shadowOnly,
        int colStart = 0, int colLen = -1)
    {
        if (colLen < 0) colLen = imgW - colStart;
        bool hasAlpha = false;
        int rowByteBase = ((y * imgW) + colStart) * 4;
        ref byte sRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(sPixels), rowByteBase);
        ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dstPixels), rowByteBase);
        int x = 0;

        if (Avx512F.IsSupported && Avx512BW.IsSupported && colLen >= 16)
        {
            Vector512<uint> vAlphaMask = Vector512.Create(0xFF000000u);
            Vector512<uint> vShadowRgb = Vector512.Create(shadowRgb);
            Vector512<uint> vZero = Vector512<uint>.Zero;
            Vector512<uint> vMinAlpha = Vector512.Create(0xFFu);

            for (; x + 16 <= colLen; x += 16)
            {
                nuint bOff = (nuint)(x << 2);
                if (!shadowOnly)
                {
                    Vector512<uint> fg = Vector512.LoadUnsafe(ref sRow, bOff).AsUInt32();
                    Vector512<uint> fgA = Avx512F.And(fg, vAlphaMask);
                    if (fgA == vAlphaMask)
                    {
                        fg.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }
                    if (fgA == vZero)
                    {
                        Vector512<uint> shA = Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref shRowRef, (nuint)x)).AsUInt32();
                        vMinAlpha = Avx512F.Min(vMinAlpha, shA);
                        Vector512<uint> nonZero = Vector512.GreaterThan(shA, vZero);
                        Vector512<uint> outPx = Avx512F.And(Avx512F.Or(Avx512F.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                        outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }

                    if (CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, 16, ref shRowRef, shadowColor, shadowOnly: false))
                        hasAlpha = true;
                }
                else
                {
                    Vector512<uint> shA = Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref shRowRef, (nuint)x)).AsUInt32();
                    vMinAlpha = Avx512F.Min(vMinAlpha, shA);
                    Vector512<uint> nonZero = Vector512.GreaterThan(shA, vZero);
                    Vector512<uint> outPx = Avx512F.And(Avx512F.Or(Avx512F.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                    outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                }
            }

            if (vMinAlpha != Vector512.Create(0xFFu)) hasAlpha = true;
        }
        else if (Avx2.IsSupported && colLen >= 8)
        {
            Vector256<uint> vAlphaMask = Vector256.Create(0xFF000000u);
            Vector256<uint> vShadowRgb = Vector256.Create(shadowRgb);
            Vector256<uint> vZero = Vector256<uint>.Zero;
            Vector256<uint> vMinAlpha = Vector256.Create(0xFFu);

            for (; x + 8 <= colLen; x += 8)
            {
                nuint bOff = (nuint)(x << 2);
                if (!shadowOnly)
                {
                    Vector256<uint> fg = Vector256.LoadUnsafe(ref sRow, bOff).AsUInt32();
                    Vector256<uint> fgA = Avx2.And(fg, vAlphaMask);
                    if (Avx2.MoveMask(Avx2.CompareEqual(fgA, vAlphaMask).AsByte()) == -1)
                    {
                        fg.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }
                    if (Avx2.TestZ(fgA, fgA))
                    {
                        ulong raw8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref shRowRef, x));
                        Vector256<uint> shA = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(raw8).AsByte()).AsUInt32();
                        vMinAlpha = Avx2.Min(vMinAlpha, shA);
                        Vector256<uint> nonZero = Avx2.CompareGreaterThan(shA.AsInt32(), vZero.AsInt32()).AsUInt32();
                        Vector256<uint> outPx = Avx2.And(Avx2.Or(Avx2.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                        outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                        continue;
                    }

                    if (CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, 8, ref shRowRef, shadowColor, shadowOnly: false))
                        hasAlpha = true;
                }
                else
                {
                    ulong raw8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref shRowRef, x));
                    Vector256<uint> shA = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(raw8).AsByte()).AsUInt32();
                    vMinAlpha = Avx2.Min(vMinAlpha, shA);
                    Vector256<uint> nonZero = Avx2.CompareGreaterThan(shA.AsInt32(), vZero.AsInt32()).AsUInt32();
                    Vector256<uint> outPx = Avx2.And(Avx2.Or(Avx2.ShiftLeftLogical(shA, 24), vShadowRgb), nonZero);
                    outPx.AsByte().StoreUnsafe(ref dRow, bOff);
                }
            }

            if (Avx2.MoveMask(Avx2.CompareEqual(vMinAlpha, Vector256.Create(0xFFu)).AsByte()) != -1) hasAlpha = true;
        }

        if (x < colLen &&
            CompositeShadowSpanScalar(sPixels, dstPixels, rowByteBase, x, colLen - x, ref shRowRef, shadowColor, shadowOnly))
        {
            hasAlpha = true;
        }
        return hasAlpha;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompositeShadowSpanScalar(
        byte[] sPixels, byte[] dstPixels, int rowByteBase, int startX, int count,
        ref byte shRowRef, Color shadowColor, bool shadowOnly)
    {
        bool hasAlpha = false;
        int endX = startX + count;
        for (int c = startX; c < endX; c++)
        {
            int pi = rowByteBase + (c << 2);
            if (!shadowOnly)
            {
                byte srcA = sPixels[pi + 3];
                if (srcA == 255)
                {
                    dstPixels[pi] = sPixels[pi];
                    dstPixels[pi + 1] = sPixels[pi + 1];
                    dstPixels[pi + 2] = sPixels[pi + 2];
                    dstPixels[pi + 3] = 255;
                    continue;
                }
            }

            byte sa = Unsafe.Add(ref shRowRef, c);
            if (sa > 0)
            {
                dstPixels[pi] = shadowColor.R;
                dstPixels[pi + 1] = shadowColor.G;
                dstPixels[pi + 2] = shadowColor.B;
                dstPixels[pi + 3] = sa;
            }
            else
            {
                dstPixels[pi] = 0;
                dstPixels[pi + 1] = 0;
                dstPixels[pi + 2] = 0;
                dstPixels[pi + 3] = 0;
            }
            if (!shadowOnly && sPixels[pi + 3] > 0)
            {
                Surface.SoftwareGraphicsRasterizer.BlendPixel(
                    dstPixels, pi, new Color(sPixels[pi], sPixels[pi + 1], sPixels[pi + 2], sPixels[pi + 3]));
            }
            if (dstPixels[pi + 3] < 255) hasAlpha = true;
        }
        return hasAlpha;
    }
}

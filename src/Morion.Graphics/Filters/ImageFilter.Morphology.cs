using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    /// <summary>可分離 SIMD + 多核形態學膨脹 / 侵蝕濾鏡（與純量版本 100% 位元精確一致）。</summary>
    internal static RgbaImage ProcessMorphologySimd(RgbaImage src, int rx, int ry, bool dilate)
    {
        int w = src.Width, h = src.Height;
        byte[] dst = GC.AllocateUninitializedArray<byte>(w * h * 4);
        bool hasAlpha = ProcessMorphologySimdInto(src, dst, rx, ry, dilate);
        return new RgbaImage(w, h, dst, hasAlpha);
    }

    /// <summary>零 LOH 可分離 SIMD 形態學膨脹 / 侵蝕濾鏡，直接寫入呼叫端緩衝區。</summary>
    internal static bool ProcessMorphologySimdInto(RgbaImage src, byte[] dst, int rx, int ry, bool dilate)
    {
        int w = src.Width, h = src.Height;
        int rX = Math.Clamp(rx, 0, 32), rY = Math.Clamp(ry, 0, 32);
        byte[] s = src.RgbaPixels;
        int rowBytes = w * 4;
        int totalBytes = h * rowBytes;

        if (rX == 0 && rY == 0)
        {
            s.AsSpan(0, totalBytes).CopyTo(dst);
            return src.HasNonOpaqueAlpha;
        }

        byte[] tmp = rX > 0 && rY > 0 ? ArrayPool<byte>.Shared.Rent(totalBytes) : s;
        bool parallel = MorionExecutionOptions.EnableIntraImageMultiThreading && (long)w * h >= 8192 && Environment.ProcessorCount > 1;

        try
        {
            if (rX > 0)
            {
                byte[] hTarget = rY > 0 ? tmp : dst;
                if (parallel)
                {
                    MorphologyHorizontalParallel(s, hTarget, w, h, rowBytes, rX, dilate);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        MorphologyHorizontalRow(s, hTarget, w, y * rowBytes, rX, dilate);
                }
            }

            if (rY > 0)
            {
                byte[] vSource = rX > 0 ? tmp : s;
                if (parallel)
                {
                    MorphologyVerticalParallel(vSource, dst, h, rowBytes, rY, dilate);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        MorphologyVerticalRow(vSource, dst, h, rowBytes, y, rY, dilate);
                }
            }

            return src.HasNonOpaqueAlpha && RgbaImage.HasAnyNonOpaqueAlpha(dst, w, h);
        }
        finally
        {
            if (rX > 0 && rY > 0) ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    private static void MorphologyHorizontalParallel(byte[] s, byte[] hTarget, int w, int h, int rowBytes, int rX, bool dilate)
    {
        int bands = Math.Min(h, Environment.ProcessorCount * 2);
        int rowsPerBand = (h + bands - 1) / bands;
        int numBands = (h + rowsPerBand - 1) / rowsPerBand;
        Parallel.For(0, numBands, b =>
        {
            int y0 = b * rowsPerBand;
            int y1 = Math.Min(h, y0 + rowsPerBand);
            for (int y = y0; y < y1; y++)
                MorphologyHorizontalRow(s, hTarget, w, y * rowBytes, rX, dilate);
        });
    }

    private static void MorphologyVerticalParallel(byte[] vSource, byte[] dst, int h, int rowBytes, int rY, bool dilate)
    {
        int bands = Math.Min(h, Environment.ProcessorCount * 2);
        int rowsPerBand = (h + bands - 1) / bands;
        int numBands = (h + rowsPerBand - 1) / rowsPerBand;
        Parallel.For(0, numBands, b =>
        {
            int y0 = b * rowsPerBand;
            int y1 = Math.Min(h, y0 + rowsPerBand);
            for (int y = y0; y < y1; y++)
                MorphologyVerticalRow(vSource, dst, h, rowBytes, y, rY, dilate);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MorphologyHorizontalRow(byte[] src, byte[] dst, int w, int rowOff, int rX, bool dilate)
    {
        ref byte sRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), rowOff);
        ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), rowOff);

        int intStart = Math.Min(w, rX);
        int intEnd = Math.Max(intStart, w - rX);

        // 左邊界
        for (int x = 0; x < intStart; x++)
            MorphologyHorizontalEdgePixel(ref sRow, ref dRow, w, x, rX, dilate);

        int xCur = intStart;
        if (Avx2.IsSupported && intEnd - xCur >= 8)
        {
            int limit8 = intEnd - 8;
            if (dilate)
            {
                for (; xCur <= limit8; xCur += 8)
                {
                    int off = xCur * 4;
                    Vector256<byte> acc = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off));
                    for (int k = 1; k <= rX; k++)
                    {
                        int dk = k * 4;
                        acc = Avx2.Max(acc, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off - dk)));
                        acc = Avx2.Max(acc, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off + dk)));
                    }
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, off), acc);
                }
            }
            else
            {
                for (; xCur <= limit8; xCur += 8)
                {
                    int off = xCur * 4;
                    Vector256<byte> acc = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off));
                    for (int k = 1; k <= rX; k++)
                    {
                        int dk = k * 4;
                        acc = Avx2.Min(acc, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off - dk)));
                        acc = Avx2.Min(acc, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sRow, off + dk)));
                    }
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, off), acc);
                }
            }
        }
        else if (Sse2.IsSupported && intEnd - xCur >= 4)
        {
            int limit4 = intEnd - 4;
            for (; xCur <= limit4; xCur += 4)
            {
                int off = xCur * 4;
                Vector128<byte> acc = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sRow, off));
                for (int k = 1; k <= rX; k++)
                {
                    int dk = k * 4;
                    Vector128<byte> vl = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sRow, off - dk));
                    Vector128<byte> vr = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sRow, off + dk));
                    acc = dilate ? Sse2.Max(Sse2.Max(acc, vl), vr) : Sse2.Min(Sse2.Min(acc, vl), vr);
                }
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, off), acc);
            }
        }

        // 剩餘內部像素與右邊界
        for (; xCur < w; xCur++)
            MorphologyHorizontalEdgePixel(ref sRow, ref dRow, w, xCur, rX, dilate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MorphologyHorizontalEdgePixel(ref byte sRow, ref byte dRow, int w, int x, int rX, bool dilate)
    {
        int s0 = Math.Max(0, x - rX);
        int s1 = Math.Min(w - 1, x + rX);
        int first = s0 * 4;
        byte br = Unsafe.Add(ref sRow, first);
        byte bg = Unsafe.Add(ref sRow, first + 1);
        byte bb = Unsafe.Add(ref sRow, first + 2);
        byte ba = Unsafe.Add(ref sRow, first + 3);

        if (dilate)
        {
            for (int sx = s0 + 1; sx <= s1; sx++)
            {
                int si = sx * 4;
                byte r = Unsafe.Add(ref sRow, si), g = Unsafe.Add(ref sRow, si + 1);
                byte b = Unsafe.Add(ref sRow, si + 2), a = Unsafe.Add(ref sRow, si + 3);
                if (r > br) br = r;
                if (g > bg) bg = g;
                if (b > bb) bb = b;
                if (a > ba) ba = a;
            }
        }
        else
        {
            for (int sx = s0 + 1; sx <= s1; sx++)
            {
                int si = sx * 4;
                byte r = Unsafe.Add(ref sRow, si), g = Unsafe.Add(ref sRow, si + 1);
                byte b = Unsafe.Add(ref sRow, si + 2), a = Unsafe.Add(ref sRow, si + 3);
                if (r < br) br = r;
                if (g < bg) bg = g;
                if (b < bb) bb = b;
                if (a < ba) ba = a;
            }
        }

        int di = x * 4;
        Unsafe.Add(ref dRow, di) = br;
        Unsafe.Add(ref dRow, di + 1) = bg;
        Unsafe.Add(ref dRow, di + 2) = bb;
        Unsafe.Add(ref dRow, di + 3) = ba;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MorphologyVerticalRow(byte[] src, byte[] dst, int h, int rowBytes, int y, int rY, bool dilate)
    {
        int sy0 = Math.Max(0, y - rY);
        int sy1 = Math.Min(h - 1, y + rY);
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), y * rowBytes);

        int b = 0;
        if (Avx2.IsSupported)
        {
            int limit64 = rowBytes - 64;
            if (dilate)
            {
                for (; b <= limit64; b += 64)
                {
                    int off0 = (sy0 * rowBytes) + b;
                    Vector256<byte> a0 = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off0));
                    Vector256<byte> a1 = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off0 + 32));
                    for (int sy = sy0 + 1; sy <= sy1; sy++)
                    {
                        int off = (sy * rowBytes) + b;
                        a0 = Avx2.Max(a0, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off)));
                        a1 = Avx2.Max(a1, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off + 32)));
                    }
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b), a0);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b + 32), a1);
                }
                for (; b <= rowBytes - 32; b += 32)
                {
                    Vector256<byte> a0 = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, (sy0 * rowBytes) + b));
                    for (int sy = sy0 + 1; sy <= sy1; sy++)
                        a0 = Avx2.Max(a0, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, (sy * rowBytes) + b)));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b), a0);
                }
            }
            else
            {
                for (; b <= limit64; b += 64)
                {
                    int off0 = (sy0 * rowBytes) + b;
                    Vector256<byte> a0 = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off0));
                    Vector256<byte> a1 = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off0 + 32));
                    for (int sy = sy0 + 1; sy <= sy1; sy++)
                    {
                        int off = (sy * rowBytes) + b;
                        a0 = Avx2.Min(a0, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off)));
                        a1 = Avx2.Min(a1, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, off + 32)));
                    }
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b), a0);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b + 32), a1);
                }
                for (; b <= rowBytes - 32; b += 32)
                {
                    Vector256<byte> a0 = Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, (sy0 * rowBytes) + b));
                    for (int sy = sy0 + 1; sy <= sy1; sy++)
                        a0 = Avx2.Min(a0, Unsafe.ReadUnaligned<Vector256<byte>>(ref Unsafe.Add(ref sBase, (sy * rowBytes) + b)));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b), a0);
                }
            }
        }
        else if (Sse2.IsSupported)
        {
            for (; b <= rowBytes - 16; b += 16)
            {
                Vector128<byte> a0 = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sBase, (sy0 * rowBytes) + b));
                for (int sy = sy0 + 1; sy <= sy1; sy++)
                {
                    Vector128<byte> v = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref sBase, (sy * rowBytes) + b));
                    a0 = dilate ? Sse2.Max(a0, v) : Sse2.Min(a0, v);
                }
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRow, b), a0);
            }
        }

        for (; b < rowBytes; b++)
        {
            byte best = Unsafe.Add(ref sBase, (sy0 * rowBytes) + b);
            if (dilate)
            {
                for (int sy = sy0 + 1; sy <= sy1; sy++)
                {
                    byte v = Unsafe.Add(ref sBase, (sy * rowBytes) + b);
                    if (v > best) best = v;
                }
            }
            else
            {
                for (int sy = sy0 + 1; sy <= sy1; sy++)
                {
                    byte v = Unsafe.Add(ref sBase, (sy * rowBytes) + b);
                    if (v < best) best = v;
                }
            }
            Unsafe.Add(ref dRow, b) = best;
        }
    }
}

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
        if (w <= 0 || h <= 0)
            return src.HasNonOpaqueAlpha;
        int rX = Math.Clamp(rx, 0, 32), rY = Math.Clamp(ry, 0, 32);
        byte[] s = src.RgbaPixels;
        int rowBytes = checked(w * 4);
        int totalBytes = checked(h * rowBytes);
        if (dst.Length < totalBytes || s.Length < totalBytes)
            throw new ArgumentOutOfRangeException(nameof(dst), "Morphology buffer length is smaller than image dimensions.");

        if (rX == 0 && rY == 0)
        {
            s.AsSpan(0, totalBytes).CopyTo(dst);
            return src.HasNonOpaqueAlpha;
        }

        bool needTmp = (rX > 0 && rY > 0) || ReferenceEquals(dst, s);
        byte[] tmp = needTmp ? ArrayPool<byte>.Shared.Rent(totalBytes) : s;
        bool parallel = MorionExecutionOptions.EnableIntraImageMultiThreading && !Thread.CurrentThread.IsThreadPoolThread && (long)w * h >= 8192 && Environment.ProcessorCount > 1;

        try
        {
            if (rX > 0)
            {
                byte[] hTarget = rY > 0 ? tmp : (ReferenceEquals(dst, s) ? tmp : dst);
                if (parallel)
                {
                    MorphologyHorizontalParallel(s, hTarget, w, h, rowBytes, rX, dilate);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        MorphologyHorizontalRow(s, hTarget, w, y * rowBytes, rX, dilate);
                }
                if (rY == 0 && ReferenceEquals(dst, s))
                    tmp.AsSpan(0, totalBytes).CopyTo(dst);
            }

            if (rY > 0)
            {
                bool copyAlias = rX == 0 && ReferenceEquals(dst, s);
                byte[] vSource = rX > 0 ? tmp : (copyAlias ? tmp : s);
                if (copyAlias)
                    s.AsSpan(0, totalBytes).CopyTo(tmp);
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
            if (needTmp) ArrayPool<byte>.Shared.Return(tmp);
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
        if (Vector128.IsHardwareAccelerated && intEnd - xCur >= 4)
        {
            xCur = MorphologyHorizontalVector128Core(ref sRow, ref dRow, xCur, intEnd, rX, dilate);
        }

        // 剩餘內部像素與右邊界
        for (; xCur < w; xCur++)
            MorphologyHorizontalEdgePixel(ref sRow, ref dRow, w, xCur, rX, dilate);
    }

    /// <summary>跨平台 4-px <see cref="Vector128{T}"/> 水平形態學濾波列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void MorphologyHorizontalRowVector128(byte[] src, byte[] dst, int w, int rowOff, int rX, bool dilate)
    {
        if (w <= 0 || rX < 0)
            return;
        ref byte sRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), rowOff);
        ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), rowOff);

        int intStart = Math.Min(w, rX);
        int intEnd = Math.Max(intStart, w - rX);
        for (int x = 0; x < intStart; x++)
            MorphologyHorizontalEdgePixel(ref sRow, ref dRow, w, x, rX, dilate);

        int xCur = intStart;
        if (Vector128.IsHardwareAccelerated && intEnd - xCur >= 4)
            xCur = MorphologyHorizontalVector128Core(ref sRow, ref dRow, xCur, intEnd, rX, dilate);

        for (; xCur < w; xCur++)
            MorphologyHorizontalEdgePixel(ref sRow, ref dRow, w, xCur, rX, dilate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MorphologyHorizontalVector128Core(ref byte sRow, ref byte dRow, int xCur, int intEnd, int rX, bool dilate)
    {
        int limit4 = intEnd - 4;
        if (dilate)
        {
            for (; xCur <= limit4; xCur += 4)
            {
                nuint off = (nuint)(xCur * 4);
                Vector128<byte> acc = Vector128.LoadUnsafe(ref sRow, off);
                for (int k = 1; k <= rX; k++)
                {
                    nuint dk = (nuint)(k * 4);
                    acc = Vector128.Max(acc, Vector128.LoadUnsafe(ref sRow, off - dk));
                    acc = Vector128.Max(acc, Vector128.LoadUnsafe(ref sRow, off + dk));
                }
                acc.StoreUnsafe(ref dRow, off);
            }
        }
        else
        {
            for (; xCur <= limit4; xCur += 4)
            {
                nuint off = (nuint)(xCur * 4);
                Vector128<byte> acc = Vector128.LoadUnsafe(ref sRow, off);
                for (int k = 1; k <= rX; k++)
                {
                    nuint dk = (nuint)(k * 4);
                    acc = Vector128.Min(acc, Vector128.LoadUnsafe(ref sRow, off - dk));
                    acc = Vector128.Min(acc, Vector128.LoadUnsafe(ref sRow, off + dk));
                }
                acc.StoreUnsafe(ref dRow, off);
            }
        }
        return xCur;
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
        if (Vector128.IsHardwareAccelerated && rowBytes - b >= 16)
        {
            b = MorphologyVerticalVector128Core(ref sBase, ref dRow, b, rowBytes, sy0, sy1, dilate);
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

    /// <summary>跨平台 16-byte <see cref="Vector128{T}"/> 垂直形態學濾波列核心（供測試與基準量測呼叫）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void MorphologyVerticalRowVector128(byte[] src, byte[] dst, int h, int rowBytes, int y, int rY, bool dilate)
    {
        if (h <= 0 || rowBytes <= 0 || y < 0 || y >= h || rY < 0)
            return;
        int sy0 = Math.Max(0, y - rY);
        int sy1 = Math.Min(h - 1, y + rY);
        ref byte sBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dRow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), y * rowBytes);
        int b = 0;
        if (Vector128.IsHardwareAccelerated && rowBytes >= 16)
            b = MorphologyVerticalVector128Core(ref sBase, ref dRow, 0, rowBytes, sy0, sy1, dilate);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MorphologyVerticalVector128Core(ref byte sBase, ref byte dRow, int b, int rowBytes, int sy0, int sy1, bool dilate)
    {
        int limit16 = rowBytes - 16;
        if (dilate)
        {
            for (; b <= limit16; b += 16)
            {
                Vector128<byte> a0 = Vector128.LoadUnsafe(ref sBase, (nuint)((sy0 * rowBytes) + b));
                for (int sy = sy0 + 1; sy <= sy1; sy++)
                    a0 = Vector128.Max(a0, Vector128.LoadUnsafe(ref sBase, (nuint)((sy * rowBytes) + b)));
                a0.StoreUnsafe(ref dRow, (nuint)b);
            }
        }
        else
        {
            for (; b <= limit16; b += 16)
            {
                Vector128<byte> a0 = Vector128.LoadUnsafe(ref sBase, (nuint)((sy0 * rowBytes) + b));
                for (int sy = sy0 + 1; sy <= sy1; sy++)
                    a0 = Vector128.Min(a0, Vector128.LoadUnsafe(ref sBase, (nuint)((sy * rowBytes) + b)));
                a0.StoreUnsafe(ref dRow, (nuint)b);
            }
        }
        return b;
    }
}

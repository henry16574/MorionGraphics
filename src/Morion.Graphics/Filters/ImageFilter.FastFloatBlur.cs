using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    /// <summary>
    /// 針對單通道浮點遮罩（Decal 邊界）之 O(1) 滑動視窗 3-Pass Box Blur（符合 W3C SVG / Skia 規範）。
    /// 不論 Sigma 大小，每像素僅需固定次數加減法，並以無分支三段式與列優先 SIMD 向量化加速。
    /// </summary>
    internal static void ProcessDecalFloat3PassBoxBlur(float[] data, int w, int h, float sigmaX, float sigmaY)
    {
        int len = w * h;
        if (len <= 0) return;

        float[] tmp = ArrayPool<float>.Shared.Rent(len);
        bool parallel = MorionExecutionOptions.EnableIntraImageMultiThreading && len >= 16384 && Environment.ProcessorCount > 1;

        try
        {
            if (sigmaX > 0.05f)
            {
                ComputeBoxRadii3Pass(sigmaX, out int rx0, out int rx1, out int rx2);
                if (parallel)
                {
                    BoxBlurFloatHorizontalParallel(data, tmp, w, h, rx0, rx1, rx2);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * w;
                        BoxBlurFloat1DDecal(data, row, tmp, row, w, rx0);
                        BoxBlurFloat1DDecal(tmp, row, data, row, w, rx1);
                        BoxBlurFloat1DDecal(data, row, tmp, row, w, rx2);
                    }
                }
            }
            else
            {
                Array.Copy(data, tmp, len);
            }

            if (sigmaY > 0.05f)
            {
                ComputeBoxRadii3Pass(sigmaY, out int ry0, out int ry1, out int ry2);
                if (parallel)
                {
                    BoxBlurFloatVerticalParallel(data, tmp, w, h, ry0, ry1, ry2);
                }
                else
                {
                    BoxBlurFloatVerticalRowMajorBandDecal(tmp, data, w, h, 0, w, ry0);
                    BoxBlurFloatVerticalRowMajorBandDecal(data, tmp, w, h, 0, w, ry1);
                    BoxBlurFloatVerticalRowMajorBandDecal(tmp, data, w, h, 0, w, ry2);
                }
            }
            else
            {
                Array.Copy(tmp, data, len);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmp);
        }
    }

    private static void BoxBlurFloatHorizontalParallel(float[] data, float[] tmp, int w, int h, int rx0, int rx1, int rx2)
    {
        int bands = Math.Min(h, Environment.ProcessorCount * 2);
        int rowsPerBand = (h + bands - 1) / bands;
        int numBands = (h + rowsPerBand - 1) / rowsPerBand;
        Parallel.For(0, numBands, b =>
        {
            int y0 = b * rowsPerBand;
            int y1 = Math.Min(h, y0 + rowsPerBand);
            for (int y = y0; y < y1; y++)
            {
                int row = y * w;
                BoxBlurFloat1DDecal(data, row, tmp, row, w, rx0);
                BoxBlurFloat1DDecal(tmp, row, data, row, w, rx1);
                BoxBlurFloat1DDecal(data, row, tmp, row, w, rx2);
            }
        });
    }

    private static void BoxBlurFloatVerticalParallel(float[] data, float[] tmp, int w, int h, int ry0, int ry1, int ry2)
    {
        int simdW = Math.Max(Vector<float>.Count, 8);
        int colsPerBand = Math.Max(simdW * 4, ((w + Environment.ProcessorCount - 1) / Environment.ProcessorCount + simdW - 1) / simdW * simdW);
        int numBands = (w + colsPerBand - 1) / colsPerBand;
        Parallel.For(0, numBands, b =>
        {
            int x0 = b * colsPerBand;
            int x1 = Math.Min(w, x0 + colsPerBand);
            BoxBlurFloatVerticalRowMajorBandDecal(tmp, data, w, h, x0, x1, ry0);
            BoxBlurFloatVerticalRowMajorBandDecal(data, tmp, w, h, x0, x1, ry1);
            BoxBlurFloatVerticalRowMajorBandDecal(tmp, data, w, h, x0, x1, ry2);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxBlurFloat1DDecal(float[] src, int sOff, float[] dst, int dOff, int len, int r)
    {
        if (r <= 0)
        {
            Array.Copy(src, sOff, dst, dOff, len);
            return;
        }

        ref float s = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), sOff);
        ref float d = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), dOff);
        float inv = 1f / ((2 * r) + 1);

        float sum = 0f;
        int initEnd = Math.Min(len - 1, r);
        for (int i = 0; i <= initEnd; i++) sum += Unsafe.Add(ref s, i);

        if (len > (2 * r) + 1)
        {
            int x = 0;
            for (; x < r; x++)
            {
                Unsafe.Add(ref d, x) = sum * inv;
                sum += Unsafe.Add(ref s, x + r + 1);
            }
            int midEnd = len - r - 1;
            for (; x < midEnd; x++)
            {
                Unsafe.Add(ref d, x) = sum * inv;
                sum += Unsafe.Add(ref s, x + r + 1) - Unsafe.Add(ref s, x - r);
            }
            int last = len - 1;
            for (; x < last; x++)
            {
                Unsafe.Add(ref d, x) = sum * inv;
                sum -= Unsafe.Add(ref s, x - r);
            }
            Unsafe.Add(ref d, last) = sum * inv;
            return;
        }

        for (int x = 0; x < len; x++)
        {
            Unsafe.Add(ref d, x) = sum * inv;
            int outIdx = x - r;
            if (outIdx >= 0) sum -= Unsafe.Add(ref s, outIdx);
            int inIdx = x + r + 1;
            if (inIdx < len) sum += Unsafe.Add(ref s, inIdx);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxBlurFloatVerticalRowMajorBandDecal(float[] src, float[] dst, int w, int h, int x0, int x1, int r)
    {
        int bandW = x1 - x0;
        if (bandW <= 0) return;

        if (r <= 0)
        {
            for (int y = 0; y < h; y++)
                Array.Copy(src, (y * w) + x0, dst, (y * w) + x0, bandW);
            return;
        }

        float[]? rentedSum = null;
        Span<float> sumSpan = bandW <= 1024
            ? stackalloc float[bandW]
            : (rentedSum = ArrayPool<float>.Shared.Rent(bandW)).AsSpan(0, bandW);
        sumSpan.Clear();

        try
        {
            ref float sBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(src), x0);
            ref float dBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(dst), x0);
            ref float sumRef = ref MemoryMarshal.GetReference(sumSpan);

            float inv = 1f / ((2 * r) + 1);
            int simdW = Vector<float>.Count;
            var vInv = new Vector<float>(inv);
            int initEnd = Math.Min(h - 1, r);

            for (int sy = 0; sy <= initEnd; sy++)
            {
                ref float sRow = ref Unsafe.Add(ref sBase, sy * w);
                int x = 0;
                for (; x <= bandW - simdW; x += simdW)
                {
                    Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x)) +
                                        Vector.LoadUnsafe(ref Unsafe.Add(ref sRow, x));
                    Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                }
                for (; x < bandW; x++)
                    Unsafe.Add(ref sumRef, x) += Unsafe.Add(ref sRow, x);
            }

            if (h > (2 * r) + 1)
            {
                int y = 0;
                for (; y < r; y++)
                {
                    ref float dRow = ref Unsafe.Add(ref dBase, y * w);
                    ref float inRow = ref Unsafe.Add(ref sBase, (y + r + 1) * w);
                    int x = 0;
                    for (; x <= bandW - simdW; x += simdW)
                    {
                        Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                        Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                        acc += Vector.LoadUnsafe(ref Unsafe.Add(ref inRow, x));
                        Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                    }
                    for (; x < bandW; x++)
                    {
                        float acc = Unsafe.Add(ref sumRef, x);
                        Unsafe.Add(ref dRow, x) = acc * inv;
                        Unsafe.Add(ref sumRef, x) = acc + Unsafe.Add(ref inRow, x);
                    }
                }

                int midEnd = h - r - 1;
                for (; y < midEnd; y++)
                {
                    ref float dRow = ref Unsafe.Add(ref dBase, y * w);
                    ref float outRow = ref Unsafe.Add(ref sBase, (y - r) * w);
                    ref float inRow = ref Unsafe.Add(ref sBase, (y + r + 1) * w);
                    int x = 0;
                    for (; x <= bandW - simdW; x += simdW)
                    {
                        Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                        Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                        acc += Vector.LoadUnsafe(ref Unsafe.Add(ref inRow, x)) -
                               Vector.LoadUnsafe(ref Unsafe.Add(ref outRow, x));
                        Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                    }
                    for (; x < bandW; x++)
                    {
                        float acc = Unsafe.Add(ref sumRef, x);
                        Unsafe.Add(ref dRow, x) = acc * inv;
                        Unsafe.Add(ref sumRef, x) = acc + Unsafe.Add(ref inRow, x) - Unsafe.Add(ref outRow, x);
                    }
                }

                int lastY = h - 1;
                for (; y < lastY; y++)
                {
                    ref float dRow = ref Unsafe.Add(ref dBase, y * w);
                    ref float outRow = ref Unsafe.Add(ref sBase, (y - r) * w);
                    int x = 0;
                    for (; x <= bandW - simdW; x += simdW)
                    {
                        Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                        Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                        acc -= Vector.LoadUnsafe(ref Unsafe.Add(ref outRow, x));
                        Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                    }
                    for (; x < bandW; x++)
                    {
                        float acc = Unsafe.Add(ref sumRef, x);
                        Unsafe.Add(ref dRow, x) = acc * inv;
                        Unsafe.Add(ref sumRef, x) = acc - Unsafe.Add(ref outRow, x);
                    }
                }

                {
                    ref float dRow = ref Unsafe.Add(ref dBase, lastY * w);
                    int x = 0;
                    for (; x <= bandW - simdW; x += simdW)
                    {
                        Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                        Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                    }
                    for (; x < bandW; x++)
                        Unsafe.Add(ref dRow, x) = Unsafe.Add(ref sumRef, x) * inv;
                }
                return;
            }

            for (int y = 0; y < h; y++)
            {
                ref float dRow = ref Unsafe.Add(ref dBase, y * w);
                int outY = y - r;
                int inY = y + r + 1;
                int x = 0;
                for (; x <= bandW - simdW; x += simdW)
                {
                    Vector<float> acc = Vector.LoadUnsafe(ref Unsafe.Add(ref sumRef, x));
                    Vector.StoreUnsafe(acc * vInv, ref Unsafe.Add(ref dRow, x));
                    if (outY >= 0) acc -= Vector.LoadUnsafe(ref Unsafe.Add(ref sBase, (outY * w) + x));
                    if (inY < h) acc += Vector.LoadUnsafe(ref Unsafe.Add(ref sBase, (inY * w) + x));
                    Vector.StoreUnsafe(acc, ref Unsafe.Add(ref sumRef, x));
                }
                for (; x < bandW; x++)
                {
                    float acc = Unsafe.Add(ref sumRef, x);
                    Unsafe.Add(ref dRow, x) = acc * inv;
                    if (outY >= 0) acc -= Unsafe.Add(ref sBase, (outY * w) + x);
                    if (inY < h) acc += Unsafe.Add(ref sBase, (inY * w) + x);
                    Unsafe.Add(ref sumRef, x) = acc;
                }
            }
        }
        finally
        {
            if (rentedSum is not null) ArrayPool<float>.Shared.Return(rentedSum);
        }
    }
}

using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Filters;

public abstract partial class ImageFilter
{
    private static RgbaImage ProcessGaussianBlur(RgbaImage src, float sigmaX, float sigmaY, TileMode tile)
    {
        if (sigmaX <= 0.05f && sigmaY <= 0.05f) return src;

        int w = src.Width;
        int h = src.Height;
        int n = w * h;

        if (tile == TileMode.Clamp && w >= 128 && h >= 128 && sigmaX <= 24f && sigmaY <= 24f &&
            (sigmaX >= 7.5f || sigmaY >= 7.5f))
        {
            byte[] dstTwo = GC.AllocateUninitializedArray<byte>(n * 4);
            if (TryProcessTwoLevelPyramidGaussianBlurInto(src, w, h, sigmaX, sigmaY, dstTwo, out bool twoAlpha))
            {
                return new RgbaImage(w, h, dstTwo, twoAlpha);
            }
        }

        if (tile == TileMode.Clamp && w >= 64 && h >= 64 && sigmaX <= 24f && sigmaY <= 24f &&
            (sigmaX >= 5.0f || sigmaY >= 5.0f) &&
            TryProcessPyramidGaussianBlur(src, w, h, sigmaX, sigmaY, out RgbaImage pyramidResult))
        {
            return pyramidResult;
        }

        if (tile == TileMode.Clamp && w >= 64 && h >= 64 && sigmaX <= 24f && sigmaY <= 24f &&
            (sigmaX >= 3.0f || sigmaY >= 3.0f) &&
            TryProcessMidSigmaPyramidGaussianBlur(src, w, h, sigmaX, sigmaY, out RgbaImage midPyramidResult))
        {
            return midPyramidResult;
        }

        if (tile == TileMode.Clamp && !src.HasNonOpaqueAlpha && sigmaX >= 1.5f && sigmaY >= 1.5f &&
            sigmaX <= 16f && sigmaY <= 16f && w >= 16 && h >= 16 && n >= 4096)
        {
            return ProcessOpaqueInteger3PassBoxBlur(src, w, h, sigmaX, sigmaY);
        }

        if (tile == TileMode.Clamp && src.HasNonOpaqueAlpha && sigmaX >= 1.5f && sigmaY >= 1.5f &&
            sigmaX <= 16f && sigmaY <= 16f && w >= 16 && h >= 16 && n >= 4096 &&
            TryProcessTranslucentFusedBoxBlur(src, w, h, sigmaX, sigmaY, out RgbaImage alphaFusedResult))
        {
            return alphaFusedResult;
        }

        if (tile == TileMode.Clamp && sigmaX >= 1.5f && sigmaY >= 1.5f && w >= 16 && h >= 16 && n >= 4096)
        {
            return ProcessFused3PassBoxBlur(src, w, h, sigmaX, sigmaY);
        }

        int floatLen = n * 4;
        float[] bufA = ArrayPool<float>.Shared.Rent(floatLen);
        float[] bufB = ArrayPool<float>.Shared.Rent(floatLen);
        try
        {
            ConvertBytesToPremulFloats(src.RgbaPixels, bufA, n, src.HasNonOpaqueAlpha);

            float[] cur = bufA;
            float[] scratch = bufB;

            if (sigmaX > 0.05f)
            {
                if (tile == TileMode.Clamp && sigmaX >= 1.5f && w >= 16)
                {
                    ComputeBoxRadii3Pass(sigmaX, out int r0, out int r1, out int r2);
                    bool deferScale = sigmaX <= 16f;
                    float scale0 = deferScale ? 1f : 1f / ((2 * r0) + 1);
                    float scale1 = deferScale ? 1f : 1f / ((2 * r1) + 1);
                    float scale2 = deferScale
                        ? 1f / (float)(((2 * r0) + 1) * ((2 * r1) + 1) * ((2 * r2) + 1))
                        : 1f / ((2 * r2) + 1);

                    BoxBlurHorizontalRgba(cur, scratch, w, h, r0, scale0);
                    BoxBlurHorizontalRgba(scratch, cur, w, h, r1, scale1);
                    BoxBlurHorizontalRgba(cur, scratch, w, h, r2, scale2);
                    (cur, scratch) = (scratch, cur);
                }
                else
                {
                    GaussianBlurHorizontalRgba(cur, scratch, w, h, sigmaX, tile);
                    (cur, scratch) = (scratch, cur);
                }
            }

            if (sigmaY > 0.05f)
            {
                if (tile == TileMode.Clamp && sigmaY >= 1.5f && h >= 16)
                {
                    ComputeBoxRadii3Pass(sigmaY, out int r0, out int r1, out int r2);
                    bool deferScale = sigmaY <= 16f;
                    float scale0 = deferScale ? 1f : 1f / ((2 * r0) + 1);
                    float scale1 = deferScale ? 1f : 1f / ((2 * r1) + 1);
                    float scale2 = deferScale
                        ? 1f / (float)(((2 * r0) + 1) * ((2 * r1) + 1) * ((2 * r2) + 1))
                        : 1f / ((2 * r2) + 1);

                    BoxBlurVerticalRgba(cur, scratch, w, h, r0, scale0);
                    BoxBlurVerticalRgba(scratch, cur, w, h, r1, scale1);
                    BoxBlurVerticalRgba(cur, scratch, w, h, r2, scale2);
                    (cur, scratch) = (scratch, cur);
                }
                else
                {
                    GaussianBlurVerticalRgba(cur, scratch, w, h, sigmaY, tile);
                    (cur, scratch) = (scratch, cur);
                }
            }

            byte[] dst = new byte[n * 4];
            bool mayHaveAlpha = src.HasNonOpaqueAlpha || tile == TileMode.Decal;
            bool hasAlpha = ConvertPremulFloatsToBytes(cur, dst, n, mayHaveAlpha);
            return new RgbaImage(w, h, dst, hasAlpha);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(bufA);
            ArrayPool<float>.Shared.Return(bufB);
        }
    }

    private static RgbaImage ProcessFused3PassBoxBlur(RgbaImage src, int w, int h, float sigmaX, float sigmaY)
    {
        ComputeBoxRadii3Pass(sigmaX, out int rx0, out int rx1, out int rx2);
        bool deferX = sigmaX <= 16f;
        float sx0 = deferX ? 1f : 1f / ((2 * rx0) + 1);
        float sx1 = deferX ? 1f : 1f / ((2 * rx1) + 1);
        float sx2 = deferX
            ? 1f / (float)(((2 * rx0) + 1) * ((2 * rx1) + 1) * ((2 * rx2) + 1))
            : 1f / ((2 * rx2) + 1);

        ComputeBoxRadii3Pass(sigmaY, out int ry0, out int ry1, out int ry2);
        bool deferY = sigmaY <= 16f;
        float sy0 = deferY ? 1f : 1f / ((2 * ry0) + 1);
        float sy1 = deferY ? 1f : 1f / ((2 * ry1) + 1);
        float sy2 = deferY
            ? 1f / (float)(((2 * ry0) + 1) * ((2 * ry1) + 1) * ((2 * ry2) + 1))
            : 1f / ((2 * ry2) + 1);

        int rowFloats = w * 4;
        float[] mid = ArrayPool<float>.Shared.Rent(h * rowFloats);
        byte[] dst = new byte[h * rowFloats];
        byte[] srcBytes = src.RgbaPixels;
        bool hasNonOpaque = src.HasNonOpaqueAlpha;

        try
        {
            // Barrier 1: Convert RGBA bytes -> Premul float + 3x Horizontal BoxBlur in L1-resident row scratch
            int rx0C = Math.Min(rx0, w - 1);
            int rx1C = Math.Min(rx1, w - 1);
            int rx2C = Math.Min(rx2, w - 1);
            const int rowBatch = 16;
            int rowBatches = (h + rowBatch - 1) / rowBatch;

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && Environment.ProcessorCount > 1)
                RunFusedHorizontalParallel(srcBytes, mid, w, h, rowFloats, rowBatch, rowBatches, rx0C, rx1C, rx2C, sx0, sx1, sx2, hasNonOpaque);
            else
                RunFusedHorizontalSerial(srcBytes, mid, w, h, rowFloats, rx0C, rx1C, rx2C, sx0, sx1, sx2, hasNonOpaque);

            // Barrier 2: 3x Vertical BoxBlur + Writeout in L2-resident vertical strips (128 floats = 32 px/row)
            int ry0C = Math.Min(ry0, h - 1);
            int ry1C = Math.Min(ry1, h - 1);
            int ry2C = Math.Min(ry2, h - 1);
            const int bandFloats = 128;
            int numBands = (rowFloats + bandFloats - 1) / bandFloats;
            int stripSize = h * bandFloats;
            int anyAlpha = MorionExecutionOptions.EnableIntraImageMultiThreading && numBands > 1 && Environment.ProcessorCount > 1
                ? RunFusedVerticalParallel(mid, dst, rowFloats, h, bandFloats, numBands, stripSize, ry0C, ry1C, ry2C, sy0, sy1, sy2, hasNonOpaque)
                : RunFusedVerticalSerial(mid, dst, rowFloats, h, bandFloats, numBands, stripSize, ry0C, ry1C, ry2C, sy0, sy1, sy2, hasNonOpaque);

            return new RgbaImage(w, h, dst, anyAlpha != 0);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(mid);
        }
    }

    private static void RunFusedHorizontalSerial(
        byte[] srcBytes, float[] mid, int w, int h, int rowFloats, int rx0C, int rx1C, int rx2C, float sx0, float sx1, float sx2, bool hasNonOpaque)
    {
        float[] rowA = ArrayPool<float>.Shared.Rent(rowFloats);
        float[] rowB = ArrayPool<float>.Shared.Rent(rowFloats);
        try
        {
            Span<float> spanA = rowA.AsSpan(0, rowFloats);
            Span<float> spanB = rowB.AsSpan(0, rowFloats);
            for (int y = 0; y < h; y++)
            {
                ConvertBytesSpan(srcBytes, y * w, spanA, w, hasNonOpaque);
                BoxBlurHorizontalSpan(spanA, spanB, w, rx0C, sx0);
                BoxBlurHorizontalSpan(spanB, spanA, w, rx1C, sx1);
                BoxBlurHorizontalSpan(spanA, mid.AsSpan(y * rowFloats, rowFloats), w, rx2C, sx2);
            }
        }
        finally { ArrayPool<float>.Shared.Return(rowA); ArrayPool<float>.Shared.Return(rowB); }
    }

    private static void RunFusedHorizontalParallel(
        byte[] srcBytes, float[] mid, int w, int h, int rowFloats, int rowBatch, int rowBatches, int rx0C, int rx1C, int rx2C, float sx0, float sx1, float sx2, bool hasNonOpaque)
    {
        Parallel.For(
            0,
            rowBatches,
            () => (ArrayPool<float>.Shared.Rent(rowFloats), ArrayPool<float>.Shared.Rent(rowFloats)),
            (batchIdx, _, scratch) =>
            {
                (float[] rowA, float[] rowB) = scratch;
                Span<float> spanA = rowA.AsSpan(0, rowFloats);
                Span<float> spanB = rowB.AsSpan(0, rowFloats);
                int yStart = batchIdx * rowBatch;
                int yEnd = Math.Min(h, yStart + rowBatch);
                for (int y = yStart; y < yEnd; y++)
                {
                    ConvertBytesSpan(srcBytes, y * w, spanA, w, hasNonOpaque);
                    BoxBlurHorizontalSpan(spanA, spanB, w, rx0C, sx0);
                    BoxBlurHorizontalSpan(spanB, spanA, w, rx1C, sx1);
                    BoxBlurHorizontalSpan(spanA, mid.AsSpan(y * rowFloats, rowFloats), w, rx2C, sx2);
                }
                return scratch;
            },
            scratch => { ArrayPool<float>.Shared.Return(scratch.Item1); ArrayPool<float>.Shared.Return(scratch.Item2); });
    }

    private static int RunFusedVerticalSerial(
        float[] mid, byte[] dst, int rowFloats, int h, int bandFloats, int numBands, int stripSize, int ry0C, int ry1C, int ry2C, float sy0, float sy1, float sy2, bool hasNonOpaque)
    {
        float[] stripA = ArrayPool<float>.Shared.Rent(stripSize);
        float[] stripB = ArrayPool<float>.Shared.Rent(stripSize);
        float[] accArr = ArrayPool<float>.Shared.Rent(bandFloats);
        try
        {
            int anyAlpha = 0;
            for (int b = 0; b < numBands; b++)
            {
                int colStart = b * bandFloats;
                int colLen = Math.Min(bandFloats, rowFloats - colStart);
                BoxBlurVerticalStripCore(mid, rowFloats, colStart, stripA, colLen, 0, h, colLen, ry0C, sy0, accArr);
                BoxBlurVerticalStripCore(stripA, colLen, 0, stripB, colLen, 0, h, colLen, ry1C, sy1, accArr);
                if (BoxBlurVerticalToBytesStrip(stripB, colLen, dst, rowFloats, colStart, h, colLen, ry2C, sy2, accArr, hasNonOpaque))
                    anyAlpha = 1;
            }
            return anyAlpha;
        }
        finally { ArrayPool<float>.Shared.Return(stripA); ArrayPool<float>.Shared.Return(stripB); ArrayPool<float>.Shared.Return(accArr); }
    }

    private static int RunFusedVerticalParallel(
        float[] mid, byte[] dst, int rowFloats, int h, int bandFloats, int numBands, int stripSize, int ry0C, int ry1C, int ry2C, float sy0, float sy1, float sy2, bool hasNonOpaque)
    {
        int anyAlpha = 0;
        Parallel.For(
            0,
            numBands,
            () => (ArrayPool<float>.Shared.Rent(stripSize), ArrayPool<float>.Shared.Rent(stripSize), ArrayPool<float>.Shared.Rent(bandFloats)),
            (b, _, tls) =>
            {
                (float[] stripA, float[] stripB, float[] accArr) = tls;
                int colStart = b * bandFloats;
                int colLen = Math.Min(bandFloats, rowFloats - colStart);
                BoxBlurVerticalStripCore(mid, rowFloats, colStart, stripA, colLen, 0, h, colLen, ry0C, sy0, accArr);
                BoxBlurVerticalStripCore(stripA, colLen, 0, stripB, colLen, 0, h, colLen, ry1C, sy1, accArr);
                if (BoxBlurVerticalToBytesStrip(stripB, colLen, dst, rowFloats, colStart, h, colLen, ry2C, sy2, accArr, hasNonOpaque))
                    Interlocked.Exchange(ref anyAlpha, 1);
                return tls;
            },
            tls => { ArrayPool<float>.Shared.Return(tls.Item1); ArrayPool<float>.Shared.Return(tls.Item2); ArrayPool<float>.Shared.Return(tls.Item3); });
        return anyAlpha;
    }

    internal static void ComputeBoxRadii3Pass(float sigma, out int r0, out int r1, out int r2)
    {
        if (sigma <= 0.05f)
        {
            r0 = r1 = r2 = 0;
            return;
        }
        float targetVar = sigma * sigma;
        int rLow = Math.Clamp((int)MathF.Floor((-1f + MathF.Sqrt(1f + (4f * targetVar))) * 0.5f), 1, 96);
        int rHigh = rLow + 1;
        float varLow = rLow * (rLow + 1) / 3f;
        float varHigh = rHigh * (rHigh + 1) / 3f;

        int bestHigh = 0;
        float bestErr = float.MaxValue;
        for (int m = 0; m <= 3; m++)
        {
            float v = (m * varHigh) + ((3 - m) * varLow);
            float err = MathF.Abs(v - targetVar);
            if (err < bestErr)
            {
                bestErr = err;
                bestHigh = m;
            }
        }

        r0 = bestHigh >= 1 ? rHigh : rLow;
        r1 = bestHigh >= 2 ? rHigh : rLow;
        r2 = bestHigh >= 3 ? rHigh : rLow;
    }

    private static void ConvertBytesToPremulFloats(byte[] src, float[] dst, int pixelCount, bool hasNonOpaqueAlpha)
    {
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && pixelCount >= 4096 && Environment.ProcessorCount > 1)
            ConvertBytesToPremulFloatsParallel(src, dst, pixelCount, hasNonOpaqueAlpha);
        else
            ConvertBytesRange(src, dst, 0, pixelCount, hasNonOpaqueAlpha);
    }

    private static void ConvertBytesToPremulFloatsParallel(byte[] src, float[] dst, int pixelCount, bool hasNonOpaqueAlpha)
    {
        const int chunk = 4096;
        int chunks = (pixelCount + chunk - 1) / chunk;
        Parallel.For(0, chunks, c =>
        {
            int start = c * chunk;
            ConvertBytesRange(src, dst, start, Math.Min(pixelCount, start + chunk), hasNonOpaqueAlpha);
        });
    }

    private static void ConvertBytesRange(byte[] src, float[] dst, int start, int end, bool hasNonOpaqueAlpha) =>
        ConvertBytesSpan(src, start, dst.AsSpan(start * 4, (end - start) * 4), end - start, hasNonOpaqueAlpha);

    private static void ConvertBytesSpan(byte[] src, int srcPixelStart, Span<float> dst, int pixelCount, bool hasNonOpaqueAlpha)
    {
        if (!hasNonOpaqueAlpha)
        {
            for (int i = 0; i < pixelCount; i++)
            {
                int si = (srcPixelStart + i) * 4;
                int di = i * 4;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = 1f;
            }
            return;
        }

        const float inv255 = 1f / 255f;
        for (int i = 0; i < pixelCount; i++)
        {
            int si = (srcPixelStart + i) * 4;
            int di = i * 4;
            float a = src[si + 3] * inv255;
            dst[di] = src[si] * a;
            dst[di + 1] = src[si + 1] * a;
            dst[di + 2] = src[si + 2] * a;
            dst[di + 3] = a;
        }
    }

    private static bool ConvertPremulFloatsToBytes(float[] src, byte[] dst, int pixelCount, bool mayHaveAlpha)
    {
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && pixelCount >= 4096 && Environment.ProcessorCount > 1)
            return ConvertPremulFloatsToBytesParallel(src, dst, pixelCount, mayHaveAlpha);
        return ConvertFloatsRange(src, dst, 0, pixelCount, mayHaveAlpha);
    }

    private static bool ConvertPremulFloatsToBytesParallel(float[] src, byte[] dst, int pixelCount, bool mayHaveAlpha)
    {
        const int chunk = 4096;
        int chunks = (pixelCount + chunk - 1) / chunk;
        int anyAlpha = 0;
        Parallel.For(0, chunks, c =>
        {
            int start = c * chunk;
            if (ConvertFloatsRange(src, dst, start, Math.Min(pixelCount, start + chunk), mayHaveAlpha))
                Interlocked.Exchange(ref anyAlpha, 1);
        });
        return anyAlpha != 0;
    }

    private static bool ConvertFloatsRange(float[] src, byte[] dst, int start, int end, bool mayHaveAlpha)
    {
        if (!mayHaveAlpha)
        {
            for (int i = start; i < end; i++)
            {
                int pi = i * 4;
                dst[pi] = (byte)Math.Clamp((int)(src[pi] + 0.5f), 0, 255);
                dst[pi + 1] = (byte)Math.Clamp((int)(src[pi + 1] + 0.5f), 0, 255);
                dst[pi + 2] = (byte)Math.Clamp((int)(src[pi + 2] + 0.5f), 0, 255);
                dst[pi + 3] = 255;
            }
            return false;
        }

        bool hasAlpha = false;
        for (int i = start; i < end; i++)
        {
            int pi = i * 4;
            float a = Math.Clamp(src[pi + 3], 0f, 1f);
            byte outA = (byte)Math.Clamp(MathF.Round(a * 255f), 0f, 255f);
            if (outA < 255) hasAlpha = true;
            if (outA == 0 || a <= 1e-5f) continue;

            float invA = 1f / a;
            dst[pi] = (byte)Math.Clamp(MathF.Round(src[pi] * invA), 0f, 255f);
            dst[pi + 1] = (byte)Math.Clamp(MathF.Round(src[pi + 1] * invA), 0f, 255f);
            dst[pi + 2] = (byte)Math.Clamp(MathF.Round(src[pi + 2] * invA), 0f, 255f);
            dst[pi + 3] = outA;
        }
        return hasAlpha;
    }

    private static void BoxBlurHorizontalRgba(float[] src, float[] dst, int w, int h, int radius, float scale)
    {
        int r = Math.Min(radius, w - 1);
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)w * h >= 4096 && Environment.ProcessorCount > 1)
            BoxBlurHorizontalRgbaParallel(src, dst, w, h, r, scale);
        else
            for (int y = 0; y < h; y++) BoxBlurHorizontalRow(src, dst, w, y, r, scale);
    }

    private static void BoxBlurHorizontalRgbaParallel(float[] src, float[] dst, int w, int h, int r, float scale) =>
        Parallel.For(0, h, y => BoxBlurHorizontalRow(src, dst, w, y, r, scale));

    private static void BoxBlurHorizontalRow(float[] src, float[] dst, int w, int y, int r, float scale) =>
        BoxBlurHorizontalSpan(src.AsSpan(y * w * 4, w * 4), dst.AsSpan(y * w * 4, w * 4), w, r, scale);

    private static void BoxBlurHorizontalSpan(
        ReadOnlySpan<float> srcRowFloats, Span<float> dstRowFloats, int w, int r, float scale)
    {
        ReadOnlySpan<Vector128<float>> sRow = MemoryMarshal.Cast<float, Vector128<float>>(srcRowFloats);
        Span<Vector128<float>> dRow = MemoryMarshal.Cast<float, Vector128<float>>(dstRowFloats);
        Vector128<float> vScale = Vector128.Create(scale);

        Vector128<float> first = sRow[0];
        Vector128<float> last = sRow[w - 1];
        Vector128<float> acc = first * (float)(r + 1);
        for (int k = 1; k <= r; k++)
        {
            acc += sRow[Math.Min(k, w - 1)];
        }

        int leftEnd = Math.Min(w, r + 1);
        for (int x = 0; x < leftEnd; x++)
        {
            dRow[x] = acc * vScale;
            Vector128<float> enter = x + r + 1 < w ? sRow[x + r + 1] : last;
            acc += enter - first;
        }

        int midEnd = Math.Max(leftEnd, w - r - 1);
        for (int x = leftEnd; x < midEnd; x++)
        {
            dRow[x] = acc * vScale;
            acc += sRow[x + r + 1] - sRow[x - r];
        }

        for (int x = midEnd; x < w; x++)
        {
            dRow[x] = acc * vScale;
            Vector128<float> leave = x - r >= 0 ? sRow[x - r] : first;
            acc += last - leave;
        }
    }

    private static void BoxBlurVerticalRgba(float[] src, float[] dst, int w, int h, int radius, float scale)
    {
        int r = Math.Min(radius, h - 1);
        int rowFloats = w * 4;
        const int bandFloats = 256; // 64 RGBA pixels per vertical strip fits in L1 cache
        int numBands = (rowFloats + bandFloats - 1) / bandFloats;
        if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)w * h >= 4096 && numBands > 1 && Environment.ProcessorCount > 1)
            BoxBlurVerticalRgbaParallel(src, dst, rowFloats, h, bandFloats, numBands, r, scale);
        else
            BoxBlurVerticalStrip(src, dst, rowFloats, h, 0, rowFloats, r, scale);
    }

    private static void BoxBlurVerticalRgbaParallel(float[] src, float[] dst, int rowFloats, int h, int bandFloats, int numBands, int r, float scale) =>
        Parallel.For(0, numBands, b =>
        {
            int colStart = b * bandFloats;
            BoxBlurVerticalStrip(src, dst, rowFloats, h, colStart, Math.Min(bandFloats, rowFloats - colStart), r, scale);
        });

    private static void BoxBlurVerticalStrip(
        float[] src, float[] dst, int rowFloats, int h, int colStart, int colLen, int r, float scale)
    {
        float[] accArr = ArrayPool<float>.Shared.Rent(colLen);
        try
        {
            BoxBlurVerticalStripCore(src, rowFloats, colStart, dst, rowFloats, colStart, h, colLen, r, scale, accArr);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(accArr);
        }
    }

    private static void InitVerticalAccumulator(
        float[] src, int srcStride, int srcColStart, int h, int colLen, int r, float[] accArr)
    {
        int simdW = Vector<float>.Count;
        var vInitMult = new Vector<float>(r + 1);
        int x = 0;
        while (x + simdW <= colLen)
        {
            (new Vector<float>(src, srcColStart + x) * vInitMult).CopyTo(accArr, x);
            x += simdW;
        }
        for (; x < colLen; x++) accArr[x] = src[srcColStart + x] * (r + 1);

        for (int k = 1; k <= r; k++)
        {
            int srcOff = (Math.Min(k, h - 1) * srcStride) + srcColStart;
            x = 0;
            while (x + simdW <= colLen)
            {
                (new Vector<float>(accArr, x) + new Vector<float>(src, srcOff + x)).CopyTo(accArr, x);
                x += simdW;
            }
            for (; x < colLen; x++) accArr[x] += src[srcOff + x];
        }
    }

    private static void BoxBlurVerticalStripCore(
        float[] src, int srcStride, int srcColStart,
        float[] dst, int dstStride, int dstColStart,
        int h, int colLen, int r, float scale, float[] accArr)
    {
        InitVerticalAccumulator(src, srcStride, srcColStart, h, colLen, r, accArr);
        int simdW = Vector<float>.Count;
        var vScale = new Vector<float>(scale);
        int lastRowOff = ((h - 1) * srcStride) + srcColStart;

        for (int y = 0; y < h; y++)
        {
            int dstOff = (y * dstStride) + dstColStart;
            int enterOff = y + r + 1 < h ? ((y + r + 1) * srcStride) + srcColStart : lastRowOff;
            int leaveOff = y - r >= 0 ? ((y - r) * srcStride) + srcColStart : srcColStart;

            int x = 0;
            while (x + simdW <= colLen)
            {
                var vAcc = new Vector<float>(accArr, x);
                (vAcc * vScale).CopyTo(dst, dstOff + x);
                var vEnter = new Vector<float>(src, enterOff + x);
                var vLeave = new Vector<float>(src, leaveOff + x);
                (vAcc + vEnter - vLeave).CopyTo(accArr, x);
                x += simdW;
            }
            for (; x < colLen; x++)
            {
                float a = accArr[x];
                dst[dstOff + x] = a * scale;
                accArr[x] = a + src[enterOff + x] - src[leaveOff + x];
            }
        }
    }

    private static bool BoxBlurVerticalToBytesStrip(
        float[] src, int srcStride,
        byte[] dstBytes, int dstRowBytes, int dstColStart,
        int h, int colLen, int r, float scale, float[] accArr, bool mayHaveAlpha)
    {
        InitVerticalAccumulator(src, srcStride, 0, h, colLen, r, accArr);
        int simdW = Vector<float>.Count;
        var vScale = new Vector<float>(scale);
        var vHalf = new Vector<float>(0.5f);
        var vZero = Vector<float>.Zero;
        var v255 = new Vector<float>(255f);
        int lastRowOff = (h - 1) * srcStride;
        bool hasAlpha = false;
        Span<int> quantized = stackalloc int[simdW];

        for (int y = 0; y < h; y++)
        {
            int dstOff = (y * dstRowBytes) + dstColStart;
            int enterOff = y + r + 1 < h ? (y + r + 1) * srcStride : lastRowOff;
            int leaveOff = y - r >= 0 ? (y - r) * srcStride : 0;

            if (!mayHaveAlpha)
            {
                int x = 0;
                while (x + simdW <= colLen)
                {
                    var vAcc = new Vector<float>(accArr, x);
                    Vector<float> vScaled = (vAcc * vScale) + vHalf;
                    Vector<int> vInt = Vector.ConvertToInt32(Vector.Min(Vector.Max(vScaled, vZero), v255));
                    vInt.CopyTo(quantized);
                    for (int i = 0; i < simdW; i += 4)
                    {
                        int d = dstOff + x + i;
                        dstBytes[d] = (byte)quantized[i];
                        dstBytes[d + 1] = (byte)quantized[i + 1];
                        dstBytes[d + 2] = (byte)quantized[i + 2];
                        dstBytes[d + 3] = 255;
                    }
                    var vEnter = new Vector<float>(src, enterOff + x);
                    var vLeave = new Vector<float>(src, leaveOff + x);
                    (vAcc + vEnter - vLeave).CopyTo(accArr, x);
                    x += simdW;
                }
                for (; x + 3 < colLen; x += 4)
                {
                    float r0 = accArr[x] * scale;
                    float g0 = accArr[x + 1] * scale;
                    float b0 = accArr[x + 2] * scale;
                    accArr[x] += src[enterOff + x] - src[leaveOff + x];
                    accArr[x + 1] += src[enterOff + x + 1] - src[leaveOff + x + 1];
                    accArr[x + 2] += src[enterOff + x + 2] - src[leaveOff + x + 2];
                    accArr[x + 3] += src[enterOff + x + 3] - src[leaveOff + x + 3];
                    int d = dstOff + x;
                    dstBytes[d] = (byte)Math.Clamp((int)(r0 + 0.5f), 0, 255);
                    dstBytes[d + 1] = (byte)Math.Clamp((int)(g0 + 0.5f), 0, 255);
                    dstBytes[d + 2] = (byte)Math.Clamp((int)(b0 + 0.5f), 0, 255);
                    dstBytes[d + 3] = 255;
                }
            }
            else
            {
                for (int x = 0; x + 3 < colLen; x += 4)
                {
                    float pr = accArr[x] * scale;
                    float pg = accArr[x + 1] * scale;
                    float pb = accArr[x + 2] * scale;
                    float pa = accArr[x + 3] * scale;
                    accArr[x] += src[enterOff + x] - src[leaveOff + x];
                    accArr[x + 1] += src[enterOff + x + 1] - src[leaveOff + x + 1];
                    accArr[x + 2] += src[enterOff + x + 2] - src[leaveOff + x + 2];
                    accArr[x + 3] += src[enterOff + x + 3] - src[leaveOff + x + 3];

                    float a = Math.Clamp(pa, 0f, 1f);
                    byte outA = (byte)Math.Clamp(MathF.Round(a * 255f), 0f, 255f);
                    if (outA < 255) hasAlpha = true;
                    if (outA == 0 || a <= 1e-5f) continue;

                    float invA = 1f / a;
                    int d = dstOff + x;
                    dstBytes[d] = (byte)Math.Clamp(MathF.Round(pr * invA), 0f, 255f);
                    dstBytes[d + 1] = (byte)Math.Clamp(MathF.Round(pg * invA), 0f, 255f);
                    dstBytes[d + 2] = (byte)Math.Clamp(MathF.Round(pb * invA), 0f, 255f);
                    dstBytes[d + 3] = outA;
                }
            }
        }
        return hasAlpha;
    }

    private static void GaussianBlurHorizontalRgba(float[] src, float[] dst, int w, int h, float sigma, TileMode tile)
    {
        int rx = Math.Clamp((int)MathF.Ceiling(sigma * 3f), 1, 128);
        int kLen = (rx * 2) + 1;
        float[] kernel = ArrayPool<float>.Shared.Rent(kLen);
        FillGaussianKernel(sigma, rx, kernel.AsSpan(0, kLen));
        try
        {
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)w * h >= 4096 && Environment.ProcessorCount > 1)
                GaussianBlurHorizontalRgbaParallel(src, dst, w, h, rx, kernel, tile);
            else
                for (int y = 0; y < h; y++) GaussianHorizontalRowRgba(src, dst, w, y, rx, kernel, tile);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(kernel);
        }
    }

    private static void GaussianBlurHorizontalRgbaParallel(float[] src, float[] dst, int w, int h, int rx, float[] kernel, TileMode tile) =>
        Parallel.For(0, h, y => GaussianHorizontalRowRgba(src, dst, w, y, rx, kernel, tile));

    private static void GaussianHorizontalRowRgba(
        float[] src, float[] dst, int w, int y, int rx, float[] kernel, TileMode tile)
    {
        ReadOnlySpan<Vector128<float>> sRow = MemoryMarshal.Cast<float, Vector128<float>>(src.AsSpan(y * w * 4, w * 4));
        Span<Vector128<float>> dRow = MemoryMarshal.Cast<float, Vector128<float>>(dst.AsSpan(y * w * 4, w * 4));
        int fastStart = Math.Min(w, rx);
        int fastEnd = Math.Max(fastStart, w - rx);

        for (int x = 0; x < fastStart; x++)
        {
            Vector128<float> acc = Vector128<float>.Zero;
            for (int k = -rx; k <= rx; k++)
            {
                if (ResolveCoord(x + k, w, tile, out int sx))
                {
                    acc += sRow[sx] * kernel[k + rx];
                }
            }
            dRow[x] = acc;
        }

        int kLen = (rx * 2) + 1;
        for (int x = fastStart; x < fastEnd; x++)
        {
            Vector128<float> acc = Vector128<float>.Zero;
            int baseIdx = x - rx;
            for (int k = 0; k < kLen; k++)
            {
                acc += sRow[baseIdx + k] * kernel[k];
            }
            dRow[x] = acc;
        }

        for (int x = fastEnd; x < w; x++)
        {
            Vector128<float> acc = Vector128<float>.Zero;
            for (int k = -rx; k <= rx; k++)
            {
                if (ResolveCoord(x + k, w, tile, out int sx))
                {
                    acc += sRow[sx] * kernel[k + rx];
                }
            }
            dRow[x] = acc;
        }
    }

    private static void GaussianBlurVerticalRgba(float[] src, float[] dst, int w, int h, float sigma, TileMode tile)
    {
        int ry = Math.Clamp((int)MathF.Ceiling(sigma * 3f), 1, 128);
        int kLen = (ry * 2) + 1;
        float[] kernel = ArrayPool<float>.Shared.Rent(kLen);
        FillGaussianKernel(sigma, ry, kernel.AsSpan(0, kLen));
        try
        {
            int rowFloats = w * 4;
            if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)w * h >= 4096 && Environment.ProcessorCount > 1)
                GaussianBlurVerticalRgbaParallel(src, dst, rowFloats, h, ry, kernel, tile);
            else
                for (int y = 0; y < h; y++) GaussianVerticalRowRgba(src, dst, rowFloats, h, y, ry, kernel, tile);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(kernel);
        }
    }

    private static void GaussianBlurVerticalRgbaParallel(float[] src, float[] dst, int rowFloats, int h, int ry, float[] kernel, TileMode tile) =>
        Parallel.For(0, h, y => GaussianVerticalRowRgba(src, dst, rowFloats, h, y, ry, kernel, tile));

    private static void GaussianVerticalRowRgba(
        float[] src, float[] dst, int rowFloats, int h, int y, int ry, float[] kernel, TileMode tile)
    {
        int dstRow = y * rowFloats;
        dst.AsSpan(dstRow, rowFloats).Clear();
        int simdW = Vector<float>.Count;
        for (int k = -ry; k <= ry; k++)
        {
            if (!ResolveCoord(y + k, h, tile, out int sy)) continue;
            float kw = kernel[k + ry];
            var vW = new Vector<float>(kw);
            int srcRow = sy * rowFloats;
            int xi = 0;
            while (xi + simdW <= rowFloats)
            {
                var vSrc = new Vector<float>(src, srcRow + xi);
                var vDst = new Vector<float>(dst, dstRow + xi);
                (vDst + (vSrc * vW)).CopyTo(dst, dstRow + xi);
                xi += simdW;
            }
            for (; xi < rowFloats; xi++) dst[dstRow + xi] += src[srcRow + xi] * kw;
        }
    }

    internal static void GaussianBlurFloatChannel(float[] data, int w, int h, float sigmaX, float sigmaY, TileMode tileMode)
    {
        int len = w * h;
        if (len <= 0) return;
        if (tileMode == TileMode.Decal && (sigmaX >= 1.25f || sigmaY >= 1.25f))
        {
            ProcessDecalFloat3PassBoxBlur(data, w, h, sigmaX, sigmaY);
            return;
        }
        float[] tmp = ArrayPool<float>.Shared.Rent(len);
        try
        {
            if (sigmaX > 0.05f)
            {
                int rx = Math.Clamp((int)MathF.Ceiling(sigmaX * 3f), 1, 128);
                int kxLen = (rx * 2) + 1;
                float[] kx = ArrayPool<float>.Shared.Rent(kxLen);
                FillGaussianKernel(sigmaX, rx, kx.AsSpan(0, kxLen));
                try
                {
                    if (MorionExecutionOptions.EnableIntraImageMultiThreading && len >= 8192 && Environment.ProcessorCount > 1)
                        BlurHorizontalFloatParallel(data, tmp, w, h, rx, kx, tileMode);
                    else
                        for (int y = 0; y < h; y++) BlurHorizontalFloatRow(data, tmp, w, h, y, rx, kx, tileMode);
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(kx);
                }
            }
            else
            {
                Array.Copy(data, tmp, len);
            }

            if (sigmaY > 0.05f)
            {
                int ry = Math.Clamp((int)MathF.Ceiling(sigmaY * 3f), 1, 128);
                int kyLen = (ry * 2) + 1;
                float[] ky = ArrayPool<float>.Shared.Rent(kyLen);
                FillGaussianKernel(sigmaY, ry, ky.AsSpan(0, kyLen));
                try
                {
                    if (MorionExecutionOptions.EnableIntraImageMultiThreading && len >= 8192 && Environment.ProcessorCount > 1)
                        BlurVerticalFloatParallel(tmp, data, w, h, ry, ky, tileMode);
                    else
                        for (int y = 0; y < h; y++) BlurVerticalFloatRow(tmp, data, w, h, y, ry, ky, tileMode);
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(ky);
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

    private static void BlurHorizontalFloatParallel(float[] data, float[] tmp, int w, int h, int rx, float[] kx, TileMode tileMode) =>
        Parallel.For(0, h, y => BlurHorizontalFloatRow(data, tmp, w, h, y, rx, kx, tileMode));

    private static void BlurVerticalFloatParallel(float[] tmp, float[] data, int w, int h, int ry, float[] ky, TileMode tileMode) =>
        Parallel.For(0, h, y => BlurVerticalFloatRow(tmp, data, w, h, y, ry, ky, tileMode));

    private static void BlurHorizontalFloatRow(
        float[] data, float[] tmp, int w, int h, int y, int rx, float[] kx, TileMode tileMode)
    {
        int row = y * w;
        int fastXStart = Math.Min(w, rx);
        int fastXEnd = Math.Max(fastXStart, w - rx);
        int kxLen = (rx * 2) + 1;

        for (int x = 0; x < fastXStart; x++)
        {
            float acc = 0f;
            for (int k = -rx; k <= rx; k++) acc += SampleFloat(data, w, h, x + k, y, tileMode) * kx[k + rx];
            tmp[row + x] = acc;
        }
        for (int x = fastXStart; x < fastXEnd; x++)
        {
            float acc = 0f;
            int baseIdx = row + x - rx;
            for (int k = 0; k < kxLen; k++) acc += data[baseIdx + k] * kx[k];
            tmp[row + x] = acc;
        }
        for (int x = fastXEnd; x < w; x++)
        {
            float acc = 0f;
            for (int k = -rx; k <= rx; k++) acc += SampleFloat(data, w, h, x + k, y, tileMode) * kx[k + rx];
            tmp[row + x] = acc;
        }
    }

    private static void BlurVerticalFloatRow(
        float[] tmp, float[] data, int w, int h, int y, int ry, float[] ky, TileMode tileMode)
    {
        int dstRow = y * w;
        data.AsSpan(dstRow, w).Clear();
        int simdW = Vector<float>.Count;
        for (int k = -ry; k <= ry; k++)
        {
            if (!ResolveCoord(y + k, h, tileMode, out int sy)) continue;
            float kwgt = ky[k + ry];
            var vWgt = new Vector<float>(kwgt);
            int srcRow = sy * w;
            int xi = 0;
            while (xi + simdW <= w)
            {
                var vSrc = new Vector<float>(tmp, srcRow + xi);
                var vDst = new Vector<float>(data, dstRow + xi);
                (vDst + (vSrc * vWgt)).CopyTo(data, dstRow + xi);
                xi += simdW;
            }
            for (int x = xi; x < w; x++) data[dstRow + x] += tmp[srcRow + x] * kwgt;
        }
    }

    private static void FillGaussianKernel(float sigma, int radius, Span<float> k)
    {
        float inv2Sig2 = 1f / (2f * sigma * sigma);
        float sum = 0f;
        for (int i = -radius; i <= radius; i++)
        {
            float v = MathF.Exp(-(i * i) * inv2Sig2);
            k[i + radius] = v;
            sum += v;
        }
        float invSum = 1f / sum;
        for (int i = 0; i < k.Length; i++) k[i] *= invSum;
    }

    private static float SampleFloat(float[] data, int w, int h, int x, int y, TileMode tile)
    {
        if (!ResolveCoord(x, w, tile, out int sx) || !ResolveCoord(y, h, tile, out int sy)) return 0f;
        return data[(sy * w) + sx];
    }
}

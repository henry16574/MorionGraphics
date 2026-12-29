using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Surface;

internal static partial class SoftwareGraphicsRasterizer
{
    /// <summary>
    /// 最佳化線性漸層填滿：預先烘焙 256 項 RGBA8888 查表，平坦內部列採 16.16 定點數步進 4 像素展開直寫，
    /// 並於大面積區域（&gt;= 65,536 像素）依實體核心平行分段。
    /// </summary>
    public static void FillLinearGradient(
        byte[] buffer, int w, int h, RectF bounds, float radius, float angleDeg,
        ReadOnlySpan<GradientStop> stops, float opacity, RectF clip)
    {
        if (stops.IsEmpty || bounds.IsEmpty || opacity <= 0.001f) return;
        float rad = angleDeg * (MathF.PI / 180f);
        float dx = MathF.Cos(rad), dy = MathF.Sin(rad);
        float r = Math.Clamp(radius, 0f, MathF.Min(bounds.Width, bounds.Height) * 0.5f);
        float halfW = bounds.Width * 0.5f, halfH = bounds.Height * 0.5f, cx = bounds.MidX, cy = bounds.MidY;
        float invW = 1f / MathF.Max(1f, bounds.Width);
        float invH = 1f / MathF.Max(1f, bounds.Height);

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.X, bounds.X)));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Y, bounds.Y)));
        int x1 = Math.Min(w, (int)MathF.Ceiling(MathF.Min(clip.Right, bounds.Right)));
        int y1 = Math.Min(h, (int)MathF.Ceiling(MathF.Min(clip.Bottom, bounds.Bottom)));
        if (x1 <= x0 || y1 <= y0) return;

        Color[] lutColorsArr = ArrayPool<Color>.Shared.Rent(256);
        uint[] lutPackedArr = ArrayPool<uint>.Shared.Rent(256);
        try
        {
            Span<Color> lut = lutColorsArr.AsSpan(0, 256);
            BakeGradientLut(stops, opacity, lut);

            bool allOpaque = true;
            bool allTransparent = true;
            for (int i = 0; i < 256; i++)
            {
                Color c = lut[i];
                lutPackedArr[i] = c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);
                if (c.A != 255) allOpaque = false;
                if (c.A != 0) allTransparent = false;
            }
            if (allTransparent) return;

            int solidX0 = Math.Clamp((int)MathF.Ceiling(bounds.X + 0.5f), x0, x1);
            int solidX1 = Math.Clamp((int)MathF.Floor(bounds.Right - 0.5f), solidX0, x1);
            int flatY0 = Math.Clamp((int)MathF.Ceiling(bounds.Y + r + 0.5f), y0, y1);
            int flatY1 = Math.Clamp((int)MathF.Floor(bounds.Bottom - r - 0.5f), flatY0, y1);
            bool verticalOnly = MathF.Abs(dx) < 1e-4f;
            float stepT = dx * invW;
            int step16 = (int)MathF.Round(stepT * 255f * 65536f);

            int area = (x1 - x0) * (y1 - y0);
            int rows = y1 - y0;
            int workers = (MorionExecutionOptions.EnableIntraImageMultiThreading && area >= 65536 && rows >= 16 && MorionExecutionOptions.MaxDegreeOfParallelism > 1)
                ? MorionExecutionOptions.ResolveHalfCoreWorkerCount()
                : 1;

            if (workers <= 1)
            {
                FillLinearGradientRows(
                    buffer, w, bounds, r, halfW, halfH, cx, cy, invW, invH, dx, dy, stepT, step16,
                    x0, x1, solidX0, solidX1, flatY0, flatY1, verticalOnly, allOpaque,
                    lutColorsArr, lutPackedArr, y0, y1);
                return;
            }

            FillLinearGradientParallel(
                workers, rows, buffer, w, bounds, r, halfW, halfH, cx, cy, invW, invH, dx, dy, stepT, step16,
                x0, x1, y0, y1, solidX0, solidX1, flatY0, flatY1, verticalOnly, allOpaque,
                lutColorsArr, lutPackedArr);
        }
        finally
        {
            ArrayPool<Color>.Shared.Return(lutColorsArr);
            ArrayPool<uint>.Shared.Return(lutPackedArr);
        }
    }

    private static void FillLinearGradientParallel(
        int workers, int rows, byte[] buffer, int w, RectF bounds, float r, float halfW, float halfH, float cx, float cy,
        float invW, float invH, float dx, float dy, float stepT, int step16,
        int x0, int x1, int y0, int y1, int solidX0, int solidX1, int flatY0, int flatY1,
        bool verticalOnly, bool allOpaque, Color[] lutColorsArr, uint[] lutPackedArr)
    {
        int chunk = (rows + workers - 1) / workers;
        Parallel.For(0, workers, worker =>
        {
            int ry0 = y0 + (worker * chunk);
            int ry1 = Math.Min(y1, ry0 + chunk);
            if (ry0 < ry1)
            {
                FillLinearGradientRows(
                    buffer, w, bounds, r, halfW, halfH, cx, cy, invW, invH, dx, dy, stepT, step16,
                    x0, x1, solidX0, solidX1, flatY0, flatY1, verticalOnly, allOpaque,
                    lutColorsArr, lutPackedArr, ry0, ry1);
            }
        });
    }

    private static void FillLinearGradientRows(
        byte[] buffer, int w, RectF bounds, float r, float halfW, float halfH, float cx, float cy,
        float invW, float invH, float dx, float dy, float stepT, int step16,
        int x0, int x1, int solidX0, int solidX1, int flatY0, int flatY1,
        bool verticalOnly, bool allOpaque, Color[] lutColorsArr, uint[] lutPackedArr,
        int yStart, int yEnd)
    {
        ref byte bufBase = ref MemoryMarshal.GetArrayDataReference(buffer);
        ref uint lutPackedRef = ref MemoryMarshal.GetArrayDataReference(lutPackedArr);
        ref Color lutColorRef = ref MemoryMarshal.GetArrayDataReference(lutColorsArr);
        int rowStrideBytes = w * 4;
        float startXTerm = ((((solidX0 + 0.5f - bounds.X) * invW) - 0.5f) * dx);

        for (int py = yStart; py < yEnd; py++)
        {
            float ny = ((py + 0.5f - bounds.Y) * invH) - 0.5f;
            float baseT = (ny * dy) + 0.5f;
            int rowByte = py * rowStrideBytes;

            if (verticalOnly && py >= flatY0 && py < flatY1 && solidX1 > solidX0)
            {
                Color rowClr = Unsafe.Add(ref lutColorRef, Math.Clamp((int)((baseT * 255f) + 0.5f), 0, 255));
                if (rowClr.A > 0) BlendSolidSpan(buffer, rowByte, solidX0, solidX1, rowClr);
                FillEdgeGradientPixels(buffer, rowByte, x0, solidX0, py, bounds, cx, cy, halfW, halfH, r, invW, dx, baseT, ref lutColorRef);
                FillEdgeGradientPixels(buffer, rowByte, solidX1, x1, py, bounds, cx, cy, halfW, halfH, r, invW, dx, baseT, ref lutColorRef);
                continue;
            }

            if (py >= flatY0 && py < flatY1 && solidX1 > solidX0)
            {
                if (x0 < solidX0)
                {
                    FillEdgeGradientPixels(buffer, rowByte, x0, solidX0, py, bounds, cx, cy, halfW, halfH, r, invW, dx, baseT, ref lutColorRef);
                }

                float curTStart = startXTerm + baseT;
                float curTEnd = curTStart + ((solidX1 - solidX0 - 1) * stepT);
                int t16 = (int)MathF.Round((curTStart * 255f + 0.5f) * 65536f);

                if (allOpaque)
                {
                    ref uint dstU32 = ref Unsafe.As<byte, uint>(ref Unsafe.Add(ref bufBase, rowByte + (solidX0 << 2)));
                    int count = solidX1 - solidX0;
                    int px = 0;

                    // Interior guaranteed in-bounds [0..255]: zero clamping branches per pixel!
                    if (curTStart >= 0f && curTStart <= 1f && curTEnd >= 0f && curTEnd <= 1f &&
                        t16 >= 0 && t16 < (255 << 16))
                    {
                        int simdEnd = count - 3;
                        for (; px < simdEnd; px += 4)
                        {
                            uint p0 = Unsafe.Add(ref lutPackedRef, t16 >> 16); t16 += step16;
                            uint p1 = Unsafe.Add(ref lutPackedRef, t16 >> 16); t16 += step16;
                            uint p2 = Unsafe.Add(ref lutPackedRef, t16 >> 16); t16 += step16;
                            uint p3 = Unsafe.Add(ref lutPackedRef, t16 >> 16); t16 += step16;
                            Unsafe.Add(ref dstU32, px) = p0;
                            Unsafe.Add(ref dstU32, px + 1) = p1;
                            Unsafe.Add(ref dstU32, px + 2) = p2;
                            Unsafe.Add(ref dstU32, px + 3) = p3;
                        }
                        for (; px < count; px++, t16 += step16)
                        {
                            int idx = t16 >> 16;
                            if ((uint)idx > 255u) idx = idx < 0 ? 0 : 255;
                            Unsafe.Add(ref dstU32, px) = Unsafe.Add(ref lutPackedRef, idx);
                        }
                    }
                    else
                    {
                        for (; px < count; px++, t16 += step16)
                        {
                            int idx = t16 >> 16;
                            if ((uint)idx > 255u) idx = idx < 0 ? 0 : 255;
                            Unsafe.Add(ref dstU32, px) = Unsafe.Add(ref lutPackedRef, idx);
                        }
                    }
                }
                else
                {
                    for (int px = solidX0; px < solidX1; px++, t16 += step16)
                    {
                        int idx = t16 >> 16;
                        if ((uint)idx > 255u) idx = idx < 0 ? 0 : 255;
                        Color c = Unsafe.Add(ref lutColorRef, idx);
                        if (c.A > 0) BlendPixel(buffer, rowByte + (px << 2), c);
                    }
                }

                if (solidX1 < x1)
                {
                    FillEdgeGradientPixels(buffer, rowByte, solidX1, x1, py, bounds, cx, cy, halfW, halfH, r, invW, dx, baseT, ref lutColorRef);
                }
                continue;
            }

            FillEdgeGradientPixels(buffer, rowByte, x0, x1, py, bounds, cx, cy, halfW, halfH, r, invW, dx, baseT, ref lutColorRef);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillEdgeGradientPixels(
        byte[] buffer, int rowByte, int xStart, int xEnd, int py, RectF bounds,
        float cx, float cy, float halfW, float halfH, float r, float invW, float dx, float baseT, ref Color lutColorRef)
    {
        float pyOff = (py + 0.5f) - cy;
        for (int px = xStart; px < xEnd; px++)
        {
            float d = SdfRoundRect((px + 0.5f) - cx, pyOff, halfW, halfH, r);
            float cov = Math.Clamp(0.5f - d, 0f, 1f);
            if (cov <= 0f) continue;

            float t = Math.Clamp(((((px + 0.5f - bounds.X) * invW) - 0.5f) * dx) + baseT, 0f, 1f);
            Color c = Unsafe.Add(ref lutColorRef, (int)((t * 255f) + 0.5f)).ScaleAlpha(cov);
            if (c.A > 0) BlendPixel(buffer, rowByte + (px << 2), c);
        }
    }
}

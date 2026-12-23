using System.Buffers;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Layers;

/// <summary>筆刷筆跡取樣點（含壓感 0..1）。</summary>
public readonly record struct BrushPoint(float X, float Y, float Pressure = 1f);

/// <summary>點陣筆刷設定。</summary>
public sealed record BrushSettings(
    Color Color,
    float Radius = 8f,
    float Hardness = 0.8f,
    float Opacity = 1f,
    float Flow = 1f,
    float Spacing = 0.25f,
    BlendMode BlendMode = BlendMode.SrcOver);

/// <summary>點陣圖層互動編輯工具集（筆刷、橡皮擦、非遞迴掃描線填色、選區填清、裁切、平移、翻轉、旋轉、仿射變換與吸管取色），所有修改嚴格遵守 Locked / AlphaLocked / SelectionMask。</summary>
public static class RasterLayerEditor
{
    public static RectI DrawBrushStroke(
        RasterLayer layer,
        ReadOnlySpan<BrushPoint> points,
        BrushSettings settings,
        SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(settings);
        EnsureUnlocked(layer);
        if (points.IsEmpty || settings.Radius <= 0f || settings.Opacity <= 0f || settings.Flow <= 0f)
            return RectI.Empty;

        float opacity = Math.Clamp(settings.Opacity, 0f, 1f);
        float flow = Math.Clamp(settings.Flow, 0f, 1f);
        float minPx = float.PositiveInfinity, minPy = float.PositiveInfinity;
        float maxPx = float.NegativeInfinity, maxPy = float.NegativeInfinity;
        for (int i = 0; i < points.Length; i++)
        {
            float pr = Math.Max(0.5f, settings.Radius * Math.Clamp(points[i].Pressure, 0.05f, 1f));
            minPx = MathF.Min(minPx, points[i].X - pr);
            minPy = MathF.Min(minPy, points[i].Y - pr);
            maxPx = MathF.Max(maxPx, points[i].X + pr);
            maxPy = MathF.Max(maxPy, points[i].Y + pr);
        }

        int bx0 = Math.Max(0, (int)MathF.Floor(minPx));
        int by0 = Math.Max(0, (int)MathF.Floor(minPy));
        int bx1 = Math.Min(layer.Width, (int)MathF.Ceiling(maxPx) + 1);
        int by1 = Math.Min(layer.Height, (int)MathF.Ceiling(maxPy) + 1);
        if (bx1 <= bx0 || by1 <= by0) return RectI.Empty;

        int covW = bx1 - bx0;
        int covH = by1 - by0;
        int covLen = checked(covW * covH);
        float[] strokeCov = ArrayPool<float>.Shared.Rent(covLen);
        try
        {
            Array.Clear(strokeCov, 0, covLen);
            float step = MathF.Max(0.5f, settings.Radius * Math.Clamp(settings.Spacing, 0.05f, 4f));
            for (int i = 0; i < points.Length; i++)
            {
                if (i == 0)
                {
                    AccumulateBrushDab(strokeCov, bx0, by0, covW, covH, layer, points[0], settings, flow, selection);
                    continue;
                }

                BrushPoint a = points[i - 1];
                BrushPoint b = points[i];
                float dx = b.X - a.X;
                float dy = b.Y - a.Y;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                int steps = Math.Max(1, (int)MathF.Ceiling(dist / step));
                for (int s = 1; s <= steps; s++)
                {
                    float t = s / (float)steps;
                    var pt = new BrushPoint(
                        a.X + (dx * t),
                        a.Y + (dy * t),
                        a.Pressure + ((b.Pressure - a.Pressure) * t));
                    AccumulateBrushDab(strokeCov, bx0, by0, covW, covH, layer, pt, settings, flow, selection);
                }
            }

            byte[] px = layer.Pixels;
            int minX = layer.Width, minY = layer.Height, maxX = -1, maxY = -1;
            for (int ry = 0; ry < covH; ry++)
            {
                int y = by0 + ry;
                int covRow = ry * covW;
                int pxRow = y * layer.Width;
                for (int rx = 0; rx < covW; rx++)
                {
                    float acc = strokeCov[covRow + rx];
                    if (acc <= 0.001f) continue;

                    float finalCov = Math.Clamp(acc * opacity, 0f, 1f);
                    if (finalCov <= 0.001f) continue;

                    int x = bx0 + rx;
                    int bi = (pxRow + x) * 4;
                    byte savedA = px[bi + 3];
                    if (layer.AlphaLocked && savedA == 0) continue;

                    PixelBlender.BlendRgba8888(px, bi, settings.Color.ScaleAlpha(finalCov), settings.BlendMode);
                    if (layer.AlphaLocked) px[bi + 3] = savedA;

                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            return maxX < minX ? RectI.Empty : RectI.FromLtrb(minX, minY, maxX + 1, maxY + 1);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(strokeCov);
        }
    }

    public static RectI EraseStroke(
        RasterLayer layer,
        ReadOnlySpan<BrushPoint> points,
        float radius,
        float hardness = 0.8f,
        float strength = 1f,
        float spacing = 0.25f,
        SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        if (points.IsEmpty || radius <= 0f || strength <= 0f) return RectI.Empty;

        RectI dirty = RectI.Empty;
        float step = MathF.Max(0.5f, radius * Math.Clamp(spacing, 0.05f, 4f));
        for (int i = 0; i < points.Length; i++)
        {
            if (i == 0)
            {
                dirty = dirty.Union(StampEraseDab(layer, points[0], radius, hardness, strength, selection));
                continue;
            }

            BrushPoint a = points[i - 1];
            BrushPoint b = points[i];
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float dist = MathF.Sqrt((dx * dx) + (dy * dy));
            int steps = Math.Max(1, (int)MathF.Ceiling(dist / step));
            for (int s = 1; s <= steps; s++)
            {
                float t = s / (float)steps;
                var pt = new BrushPoint(a.X + (dx * t), a.Y + (dy * t), a.Pressure + ((b.Pressure - a.Pressure) * t));
                dirty = dirty.Union(StampEraseDab(layer, pt, radius, hardness, strength, selection));
            }
        }
        return dirty;
    }

    public static RectI FloodFill(
        RasterLayer layer,
        int startX,
        int startY,
        Color fillColor,
        int tolerance = 0,
        bool contiguous = true,
        SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        if ((uint)startX >= (uint)layer.Width || (uint)startY >= (uint)layer.Height) return RectI.Empty;

        int tol = Math.Clamp(tolerance, 0, 255);
        int w = layer.Width, h = layer.Height;
        byte[] px = layer.Pixels;
        Color target = layer.GetPixel(startX, startY);

        int minX = w, minY = h, maxX = -1, maxY = -1;
        void ApplyFill(int x, int y)
        {
            float sel = SampleSelection(selection, x + layer.Offset.X, y + layer.Offset.Y);
            if (sel <= 0f) return;
            int bi = ((y * w) + x) * 4;
            if (layer.AlphaLocked)
            {
                px[bi] = LerpChannel(px[bi], fillColor.R, sel);
                px[bi + 1] = LerpChannel(px[bi + 1], fillColor.G, sel);
                px[bi + 2] = LerpChannel(px[bi + 2], fillColor.B, sel);
            }
            else
            {
                px[bi] = LerpChannel(px[bi], fillColor.R, sel);
                px[bi + 1] = LerpChannel(px[bi + 1], fillColor.G, sel);
                px[bi + 2] = LerpChannel(px[bi + 2], fillColor.B, sel);
                px[bi + 3] = LerpChannel(px[bi + 3], fillColor.A, sel);
            }
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        if (!contiguous)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (ColorWithinTolerance(px, ((y * w) + x) * 4, target, tol))
                        ApplyFill(x, y);
                }
            }
            return maxX < minX ? RectI.Empty : RectI.FromLtrb(minX, minY, maxX + 1, maxY + 1);
        }

        // 非遞迴掃描線佇列填充
        bool[] visited = new bool[w * h];
        var queue = new Queue<(int X, int Y)>();
        queue.Enqueue((startX, startY));
        visited[(startY * w) + startX] = true;

        while (queue.Count > 0)
        {
            (int cx, int cy) = queue.Dequeue();
            int row = cy * w;
            int left = cx;
            while (left > 0 && !visited[row + left - 1] && ColorWithinTolerance(px, (row + left - 1) * 4, target, tol))
            {
                left--;
                visited[row + left] = true;
            }
            int right = cx;
            while (right < w - 1 && !visited[row + right + 1] && ColorWithinTolerance(px, (row + right + 1) * 4, target, tol))
            {
                right++;
                visited[row + right] = true;
            }

            for (int x = left; x <= right; x++)
            {
                ApplyFill(x, cy);
                if (cy > 0 && !visited[((cy - 1) * w) + x] && ColorWithinTolerance(px, (((cy - 1) * w) + x) * 4, target, tol))
                {
                    visited[((cy - 1) * w) + x] = true;
                    queue.Enqueue((x, cy - 1));
                }
                if (cy < h - 1 && !visited[((cy + 1) * w) + x] && ColorWithinTolerance(px, (((cy + 1) * w) + x) * 4, target, tol))
                {
                    visited[((cy + 1) * w) + x] = true;
                    queue.Enqueue((x, cy + 1));
                }
            }
        }

        return maxX < minX ? RectI.Empty : RectI.FromLtrb(minX, minY, maxX + 1, maxY + 1);
    }

    public static RectI FillSelection(
        RasterLayer layer,
        Color color,
        SelectionMask? selection = null,
        BlendMode blendMode = BlendMode.SrcOver)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        int w = layer.Width, h = layer.Height;
        byte[] px = layer.Pixels;
        int minX = w, minY = h, maxX = -1, maxY = -1;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float sel = SampleSelection(selection, x + layer.Offset.X, y + layer.Offset.Y);
                if (sel <= 0f) continue;
                int bi = ((y * w) + x) * 4;
                byte savedA = px[bi + 3];
                Color src = color.ScaleAlpha(sel);
                PixelBlender.BlendRgba8888(px, bi, src, blendMode);
                if (layer.AlphaLocked) px[bi + 3] = savedA;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        return maxX < minX ? RectI.Empty : RectI.FromLtrb(minX, minY, maxX + 1, maxY + 1);
    }

    public static RectI ClearSelection(RasterLayer layer, SelectionMask? selection = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        int w = layer.Width, h = layer.Height;
        byte[] px = layer.Pixels;
        int minX = w, minY = h, maxX = -1, maxY = -1;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float sel = SampleSelection(selection, x + layer.Offset.X, y + layer.Offset.Y);
                if (sel <= 0f) continue;
                int bi = ((y * w) + x) * 4;
                if (!layer.AlphaLocked)
                {
                    px[bi + 3] = (byte)Math.Clamp(MathF.Round(px[bi + 3] * (1f - sel)), 0f, 255f);
                    if (px[bi + 3] == 0) px[bi] = px[bi + 1] = px[bi + 2] = 0;
                }
                else
                {
                    px[bi] = (byte)Math.Clamp(MathF.Round(px[bi] * (1f - sel)), 0f, 255f);
                    px[bi + 1] = (byte)Math.Clamp(MathF.Round(px[bi + 1] * (1f - sel)), 0f, 255f);
                    px[bi + 2] = (byte)Math.Clamp(MathF.Round(px[bi + 2] * (1f - sel)), 0f, 255f);
                }
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        return maxX < minX ? RectI.Empty : RectI.FromLtrb(minX, minY, maxX + 1, maxY + 1);
    }

    public static void Crop(RasterLayer layer, RectI rect)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        int nw = Math.Max(1, rect.Width);
        int nh = Math.Max(1, rect.Height);
        byte[] dst = new byte[checked(nw * nh * 4)];

        int sx0 = Math.Max(0, rect.Left);
        int sy0 = Math.Max(0, rect.Top);
        int sx1 = Math.Min(layer.Width, rect.Right);
        int sy1 = Math.Min(layer.Height, rect.Bottom);
        int copyW = sx1 - sx0;
        if (copyW > 0)
        {
            for (int sy = sy0; sy < sy1; sy++)
            {
                int dy = sy - rect.Top;
                int dx = sx0 - rect.Left;
                Buffer.BlockCopy(
                    layer.Pixels, ((sy * layer.Width) + sx0) * 4,
                    dst, ((dy * nw) + dx) * 4,
                    copyW * 4);
            }
        }

        layer.Width = nw;
        layer.Height = nh;
        layer.Pixels = dst;
    }

    public static void TranslatePixels(RasterLayer layer, int dx, int dy)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        if (dx == 0 && dy == 0) return;

        int w = layer.Width, h = layer.Height;
        byte[] dst = new byte[layer.Pixels.Length];
        int sx0 = Math.Max(0, -dx);
        int sy0 = Math.Max(0, -dy);
        int dx0 = Math.Max(0, dx);
        int dy0 = Math.Max(0, dy);
        int copyW = Math.Min(w - sx0, w - dx0);
        int copyH = Math.Min(h - sy0, h - dy0);
        if (copyW > 0 && copyH > 0)
        {
            for (int r = 0; r < copyH; r++)
            {
                Buffer.BlockCopy(
                    layer.Pixels, (((sy0 + r) * w) + sx0) * 4,
                    dst, (((dy0 + r) * w) + dx0) * 4,
                    copyW * 4);
            }
        }
        layer.Pixels = dst;
    }

    public static void FlipHorizontal(RasterLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        int w = layer.Width, h = layer.Height;
        byte[] px = layer.Pixels;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w / 2; x++)
            {
                int a = (row + x) * 4;
                int b = (row + (w - 1 - x)) * 4;
                for (int c = 0; c < 4; c++) (px[a + c], px[b + c]) = (px[b + c], px[a + c]);
            }
        }
    }

    public static void FlipVertical(RasterLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        int w = layer.Width, h = layer.Height;
        int stride = w * 4;
        byte[] px = layer.Pixels;
        byte[] rowBuf = new byte[stride];
        for (int y = 0; y < h / 2; y++)
        {
            int topOff = y * stride;
            int botOff = (h - 1 - y) * stride;
            Buffer.BlockCopy(px, topOff, rowBuf, 0, stride);
            Buffer.BlockCopy(px, botOff, px, topOff, stride);
            Buffer.BlockCopy(rowBuf, 0, px, botOff, stride);
        }
    }

    public static void Rotate90(RasterLayer layer, bool clockwise = true)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        int w = layer.Width, h = layer.Height;
        byte[] src = layer.Pixels;
        byte[] dst = new byte[src.Length];
        int nw = h, nh = w;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int nx = clockwise ? (h - 1 - y) : y;
                int ny = clockwise ? x : (w - 1 - x);
                int si = ((y * w) + x) * 4;
                int di = ((ny * nw) + nx) * 4;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = src[si + 3];
            }
        }
        layer.Width = nw;
        layer.Height = nh;
        layer.Pixels = dst;
    }

    public static void ApplyTransform(RasterLayer layer, Transform2D transform, SamplingOptions? sampling = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        EnsureUnlocked(layer);
        if (transform.IsIdentity) return;

        using var surface = GraphicsSurface.CreateSoftware(layer.Width, layer.Height);
        RgbaImage srcImg = layer.ToRgbaImage();
        SamplingOptions samp = sampling ?? SamplingOptions.Bilinear;
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            using FrameCanvas.TransformScope _ = canvas.Transform(transform);
            canvas.DrawImage(srcImg, new RectF(0f, 0f, layer.Width, layer.Height), null, samp);
        });
        layer.Pixels = surface.Snapshot().RgbaPixels;
    }

    public static Color SampleColor(LayeredDocument doc, int x, int y, RasterLayer? activeLayer = null, bool sampleAllLayers = true)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!sampleAllLayers && activeLayer is not null)
            return activeLayer.GetPixel(x - activeLayer.Offset.X, y - activeLayer.Offset.Y);
        if ((uint)x >= (uint)doc.Width || (uint)y >= (uint)doc.Height) return Color.Transparent;

        RgbaImage comp = doc.Composite(new RectI(x, y, 1, 1));
        int bi = ((y * doc.Width) + x) * 4;
        byte[] px = comp.RgbaPixels;
        return new Color(px[bi], px[bi + 1], px[bi + 2], px[bi + 3]);
    }

    private static void AccumulateBrushDab(
        float[] strokeCov, int bx0, int by0, int covW, int covH,
        RasterLayer layer, BrushPoint pt, BrushSettings settings, float flow, SelectionMask? selection)
    {
        float r = Math.Max(0.5f, settings.Radius * Math.Clamp(pt.Pressure, 0.05f, 1f));
        float hardness = Math.Clamp(settings.Hardness, 0f, 1f);
        int x0 = Math.Max(bx0, (int)MathF.Floor(pt.X - r));
        int y0 = Math.Max(by0, (int)MathF.Floor(pt.Y - r));
        int x1 = Math.Min(bx0 + covW, (int)MathF.Ceiling(pt.X + r) + 1);
        int y1 = Math.Min(by0 + covH, (int)MathF.Ceiling(pt.Y + r) + 1);
        if (x1 <= x0 || y1 <= y0) return;

        for (int y = y0; y < y1; y++)
        {
            float dy = (y + 0.5f) - pt.Y;
            int covRow = (y - by0) * covW;
            for (int x = x0; x < x1; x++)
            {
                float dx = (x + 0.5f) - pt.X;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy)) / r;
                if (dist > 1f) continue;

                float falloff = hardness >= 0.999f
                    ? 1f
                    : (dist <= hardness ? 1f : 1f - ((dist - hardness) / (1f - hardness)));
                float sel = SampleSelection(selection, x + layer.Offset.X, y + layer.Offset.Y);
                float dab = falloff * flow * sel;
                if (dab <= 0.001f) continue;

                int idx = covRow + (x - bx0);
                strokeCov[idx] = MathF.Min(1f, strokeCov[idx] + ((1f - strokeCov[idx]) * dab));
            }
        }
    }

    private static RectI StampEraseDab(RasterLayer layer, BrushPoint pt, float radius, float hardness, float strength, SelectionMask? selection)
    {
        float r = Math.Max(0.5f, radius * Math.Clamp(pt.Pressure, 0.05f, 1f));
        float hard = Math.Clamp(hardness, 0f, 1f);
        float str = Math.Clamp(strength, 0f, 1f);
        int x0 = Math.Max(0, (int)MathF.Floor(pt.X - r));
        int y0 = Math.Max(0, (int)MathF.Floor(pt.Y - r));
        int x1 = Math.Min(layer.Width, (int)MathF.Ceiling(pt.X + r) + 1);
        int y1 = Math.Min(layer.Height, (int)MathF.Ceiling(pt.Y + r) + 1);
        if (x1 <= x0 || y1 <= y0) return RectI.Empty;

        byte[] px = layer.Pixels;
        for (int y = y0; y < y1; y++)
        {
            float dy = (y + 0.5f) - pt.Y;
            for (int x = x0; x < x1; x++)
            {
                float dx = (x + 0.5f) - pt.X;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy)) / r;
                if (dist > 1f) continue;

                float falloff = hard >= 0.999f ? 1f : (dist <= hard ? 1f : 1f - ((dist - hard) / (1f - hard)));
                float eff = falloff * str * SampleSelection(selection, x + layer.Offset.X, y + layer.Offset.Y);
                if (eff <= 0.001f) continue;

                int bi = ((y * layer.Width) + x) * 4;
                if (layer.AlphaLocked) continue;
                px[bi + 3] = (byte)Math.Clamp(MathF.Round(px[bi + 3] * (1f - eff)), 0f, 255f);
                if (px[bi + 3] == 0) px[bi] = px[bi + 1] = px[bi + 2] = 0;
            }
        }
        return RectI.FromLtrb(x0, y0, x1, y1);
    }

    private static void EnsureUnlocked(RasterLayer layer)
    {
        if (layer.Locked) throw new InvalidOperationException($"Layer '{layer.Name}' is locked.");
    }

    private static float SampleSelection(SelectionMask? selection, int x, int y)
    {
        if (selection is null) return 1f;
        if ((uint)x >= (uint)selection.Width || (uint)y >= (uint)selection.Height) return 0f;
        return selection.Coverage[(y * selection.Width) + x] / 255f;
    }

    private static bool ColorWithinTolerance(byte[] px, int bi, Color target, int tolerance) =>
        Math.Abs(px[bi] - target.R) <= tolerance &&
        Math.Abs(px[bi + 1] - target.G) <= tolerance &&
        Math.Abs(px[bi + 2] - target.B) <= tolerance &&
        Math.Abs(px[bi + 3] - target.A) <= tolerance;

    private static byte LerpChannel(byte orig, byte target, float t) =>
        (byte)Math.Clamp(MathF.Round(orig + ((target - orig) * t)), 0f, 255f);
}

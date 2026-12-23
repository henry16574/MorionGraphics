using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

internal readonly record struct RectItem(RectF Rect, SKRect SkRect, Color Color, SKColor SkColor);

internal readonly record struct UiCardItem(
    RectF Rect,
    SKRect SkRect,
    float Radius,
    Color Fill,
    SKColor SkFill,
    Color Border,
    SKColor SkBorder,
    float BorderWidth);

internal readonly record struct EllipseItem(RectF Bounds, SKRect SkBounds, Color Fill, SKColor SkFill);

internal readonly record struct PathPair(VectorPath MorionPath, SKPath SkPath, Color Fill, SKColor SkFill);

internal static class BenchmarkDataFactory
{
    private struct DeterministicRng(uint seed)
    {
        private uint _state = seed == 0 ? 1u : seed;

        public uint NextUInt()
        {
            uint x = _state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _state = x;
            return x;
        }

        public float NextFloat(float min, float max)
        {
            float t = (NextUInt() & 0x00FFFFFFu) / 16777216f;
            return min + (t * (max - min));
        }

        public byte NextByte(byte min, byte maxInclusive)
        {
            uint span = (uint)(maxInclusive - min + 1);
            return (byte)(min + (NextUInt() % span));
        }
    }

    public static RectItem[] CreateRectItems(int count, int canvasWidth, int canvasHeight)
    {
        var rng = new DeterministicRng(42u);
        var items = new RectItem[count];
        for (int i = 0; i < count; i++)
        {
            float w = rng.NextFloat(24f, 160f);
            float h = rng.NextFloat(18f, 120f);
            float x = rng.NextFloat(0f, MathF.Max(1f, canvasWidth - w));
            float y = rng.NextFloat(0f, MathF.Max(1f, canvasHeight - h));
            byte r = rng.NextByte(30, 250);
            byte g = rng.NextByte(30, 250);
            byte b = rng.NextByte(30, 250);
            byte a = (i & 1) == 0 ? (byte)255 : rng.NextByte(90, 210);

            var mr = new RectF(x, y, w, h);
            var sr = SKRect.Create(x, y, w, h);
            items[i] = new RectItem(mr, sr, new Color(r, g, b, a), new SKColor(r, g, b, a));
        }
        return items;
    }

    public static UiCardItem[] CreateUiCards(int count, int canvasWidth, int canvasHeight)
    {
        var rng = new DeterministicRng(1337u);
        var items = new UiCardItem[count];
        int cols = 8;
        int rows = Math.Max(1, (count + cols - 1) / cols);
        float cellW = (canvasWidth - 32f) / cols;
        float cellH = (canvasHeight - 32f) / rows;

        for (int i = 0; i < count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            float x = 16f + (col * cellW) + 4f;
            float y = 16f + (row * cellH) + 4f;
            float w = MathF.Max(20f, cellW - 8f);
            float h = MathF.Max(20f, cellH - 8f);
            float radius = rng.NextFloat(6f, 14f);

            byte r = rng.NextByte(20, 90);
            byte g = rng.NextByte(40, 140);
            byte b = rng.NextByte(80, 220);
            byte a = rng.NextByte(180, 240);

            var mr = new RectF(x, y, w, h);
            var sr = SKRect.Create(x, y, w, h);
            var fill = new Color(r, g, b, a);
            var skFill = new SKColor(r, g, b, a);
            var border = Color.Rgba(140, 210, 255, 190);
            var skBorder = new SKColor(140, 210, 255, 190);
            items[i] = new UiCardItem(mr, sr, radius, fill, skFill, border, skBorder, 1.5f);
        }
        return items;
    }

    public static EllipseItem[] CreateEllipses(int count, int canvasWidth, int canvasHeight)
    {
        var rng = new DeterministicRng(9001u);
        var items = new EllipseItem[count];
        for (int i = 0; i < count; i++)
        {
            float rx = rng.NextFloat(16f, 64f);
            float ry = rng.NextFloat(14f, 56f);
            float x = rng.NextFloat(8f, MathF.Max(9f, canvasWidth - (rx * 2f) - 8f));
            float y = rng.NextFloat(8f, MathF.Max(9f, canvasHeight - (ry * 2f) - 8f));
            byte r = rng.NextByte(60, 255);
            byte g = rng.NextByte(80, 245);
            byte b = rng.NextByte(90, 255);
            byte a = rng.NextByte(120, 220);

            items[i] = new EllipseItem(
                new RectF(x, y, rx * 2f, ry * 2f),
                SKRect.Create(x, y, rx * 2f, ry * 2f),
                new Color(r, g, b, a),
                new SKColor(r, g, b, a));
        }
        return items;
    }

    public static PathPair[] CreateComplexPaths(int count, int canvasWidth, int canvasHeight)
    {
        var rng = new DeterministicRng(2026u);
        var pairs = new PathPair[count];
        for (int i = 0; i < count; i++)
        {
            float cx = rng.NextFloat(80f, canvasWidth - 80f);
            float cy = rng.NextFloat(80f, canvasHeight - 80f);
            float outerR = rng.NextFloat(42f, 76f);
            float innerR = outerR * 0.48f;
            float rot = rng.NextFloat(0f, MathF.PI * 2f);

            var mp = new VectorPath { FillType = PathFillType.EvenOdd };
            using var sb = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };

            const int points = 10;
            for (int p = 0; p < points; p++)
            {
                float a0 = rot + (p * MathF.PI * 2f / points);
                float a1 = rot + ((p + 1) * MathF.PI * 2f / points);
                float r0 = (p & 1) == 0 ? outerR : innerR;
                float r1 = (p & 1) == 0 ? innerR : outerR;
                float x0 = cx + (MathF.Cos(a0) * r0);
                float y0 = cy + (MathF.Sin(a0) * r0);
                float x1 = cx + (MathF.Cos(a1) * r1);
                float y1 = cy + (MathF.Sin(a1) * r1);
                float am = (a0 + a1) * 0.5f;
                float rm = (r0 + r1) * 0.62f;
                float c1x = cx + (MathF.Cos(am - 0.12f) * rm);
                float c1y = cy + (MathF.Sin(am - 0.12f) * rm);
                float c2x = cx + (MathF.Cos(am + 0.12f) * rm);
                float c2y = cy + (MathF.Sin(am + 0.12f) * rm);

                if (p == 0)
                {
                    mp.MoveTo(x0, y0);
                    sb.MoveTo(x0, y0);
                }
                mp.CubicTo(c1x, c1y, c2x, c2y, x1, y1);
                sb.CubicTo(c1x, c1y, c2x, c2y, x1, y1);
            }
            mp.Close();
            sb.Close();

            // Inner diamond cutout to exercise EvenOdd winding hole
            float holeR = innerR * 0.55f;
            mp.MoveTo(cx, cy - holeR);
            mp.LineTo(cx + holeR, cy);
            mp.LineTo(cx, cy + holeR);
            mp.LineTo(cx - holeR, cy);
            mp.Close();

            sb.MoveTo(cx, cy - holeR);
            sb.LineTo(cx + holeR, cy);
            sb.LineTo(cx, cy + holeR);
            sb.LineTo(cx - holeR, cy);
            sb.Close();

            SKPath sp = sb.Detach();

            byte r = rng.NextByte(40, 240);
            byte g = rng.NextByte(70, 240);
            byte b = rng.NextByte(100, 255);
            byte a = rng.NextByte(150, 235);
            pairs[i] = new PathPair(mp, sp, new Color(r, g, b, a), new SKColor(r, g, b, a));
        }
        return pairs;
    }

    public static string[] CreateTextLines(int count)
    {
        string[] samples =
        [
            "Morion Graphics v1.0.0 — Pure .NET 10 NativeAOT 2D Engine",
            "SkiaSharp Baseline Comparison: Canvas, Paths, Text & Codecs",
            "Frame Render Pipeline: 60 FPS Target (16.67 ms budget)",
            "Subpixel Anti-Aliased Glyph Rasterization & Kerning Layout",
            "Hardware Acceleration: Direct2D / D3D11 / WIC / HLSL ps_4_0"
        ];
        var lines = new string[count];
        for (int i = 0; i < count; i++)
        {
            lines[i] = $"{i + 1:D2}. {samples[i % samples.Length]}";
        }
        return lines;
    }

    public static RgbaImage CreateRichTestImage(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        float invW = 1f / Math.Max(1, width - 1);
        float invH = 1f / Math.Max(1, height - 1);

        for (int y = 0; y < height; y++)
        {
            float v = y * invH;
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                float u = x * invW;
                float wave = 0.5f + (0.5f * MathF.Sin((u * 18f) + (v * 12f)));
                float dx = u - 0.5f;
                float dy = v - 0.5f;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                bool inRing = dist is > 0.18f and < 0.32f;
                bool inGrid = ((x & 31) < 2) || ((y & 31) < 2);

                float r = (u * 0.72f) + (wave * 0.24f);
                float g = (v * 0.68f) + ((1f - wave) * 0.26f);
                float b = (0.35f + (0.45f * MathF.Cos(dist * 14f)));

                if (inRing)
                {
                    r = 0.94f;
                    g = 0.76f;
                    b = 0.22f;
                }
                else if (inGrid)
                {
                    r *= 0.65f;
                    g *= 0.65f;
                    b = MathF.Min(1f, b + 0.18f);
                }

                int o = row + (x * 4);
                rgba[o] = (byte)Math.Clamp(r * 255f, 0f, 255f);
                rgba[o + 1] = (byte)Math.Clamp(g * 255f, 0f, 255f);
                rgba[o + 2] = (byte)Math.Clamp(b * 255f, 0f, 255f);
                rgba[o + 3] = 255;
            }
        }

        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
    }

    public static SKBitmap CreateSkBitmapFromRgba(RgbaImage image)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var bmp = new SKBitmap(info);
        Marshal.Copy(image.RgbaPixels, 0, bmp.GetPixels(), image.Width * image.Height * 4);
        return bmp;
    }
}

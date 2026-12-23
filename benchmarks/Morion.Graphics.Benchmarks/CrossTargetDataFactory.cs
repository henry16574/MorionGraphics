using System.Runtime.InteropServices;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

internal readonly record struct PixelDiffStats(
    double PsnrDb,
    double Mae,
    int MaxDiff,
    double WithinTol3Pct,
    long ExactMismatchBytes);

internal readonly record struct PathOpCompareStats(
    double MaskIouPct,
    double GridAgreePct,
    int GridSamples,
    int MorionPoints,
    int SkiaPoints);

internal readonly record struct MultiScriptTextSample(
    string Text,
    string FontFamily,
    float FontSize,
    int Weight,
    TextStyle MorionStyle,
    SKTypeface SkTypeface,
    SKFont SkFont);

internal readonly record struct BlendRectPair(
    VectorPath MorionPath,
    Paint MorionPaint,
    SKRect SkRect,
    SKColor SkColor,
    SKBlendMode SkMode);

internal readonly record struct RotatedCardPair(
    RectF Rect,
    SKRect SkRect,
    float Radius,
    float AngleDeg,
    float Cx,
    float Cy,
    Color Fill,
    SKColor SkFill);

internal readonly record struct DashedPathPair(
    VectorPath MorionPath,
    Paint MorionPaint,
    SKPath SkPath,
    SKPaint SkPaint);

internal sealed class HdMixedSceneData
{
    public const int Width = 1280;
    public const int Height = 720;
    public required RectItem[] Rects { get; init; }
    public required UiCardItem[] Cards { get; init; }
    public required RotatedCardPair[] RotatedCards { get; init; }
    public required GradientStop[] MorionBgStops { get; init; }
    public required SKColor[] SkBgColors { get; init; }
    public required float[] BgPositions { get; init; }
    public required GradientStop[] MorionGlowStops { get; init; }
    public required SKColor[] SkGlowColors { get; init; }
}

internal sealed class OddTransparentSceneData
{
    public const int Width = 643;
    public const int Height = 477;
    public required EllipseItem[] Ellipses { get; init; }
    public required BlendRectPair[] BlendRects { get; init; }
    public required DashedPathPair[] DashedPaths { get; init; }
}

internal static class CrossTargetDataFactory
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

        public float NextFloat(float min, float max) =>
            min + (((NextUInt() & 0x00FFFFFFu) / 16777216f) * (max - min));

        public byte NextByte(byte min, byte maxInclusive) =>
            (byte)(min + (NextUInt() % (uint)(maxInclusive - min + 1)));
    }

    /// <summary>建立全新合成測試影像（輻射光照 + 色彩斜坡 + 斜向頻率條紋 + 銳利幾何色塊，可選 0..255 半透明 Alpha）。</summary>
    public static RgbaImage CreatePhotographicCheckerScene(int width, int height, bool translucent)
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
                float cx = u - 0.5f;
                float cy = v - 0.5f;
                float dist = MathF.Sqrt((cx * cx) + (cy * cy));
                float chirp = 0.5f + (0.5f * MathF.Sin((u * u * 35f) + (v * 27f)));
                bool checker = (((x >> 4) + (y >> 4)) & 1) == 0;

                float r = (0.15f + (0.75f * u)) * (0.7f + (0.3f * chirp));
                float g = (0.10f + (0.78f * (1f - v))) * (checker ? 1.0f : 0.72f);
                float b = 0.25f + (0.65f * MathF.Cos(dist * 10f) * MathF.Cos(dist * 10f));

                if (dist is > 0.14f and < 0.23f)
                {
                    r = 0.96f;
                    g = 0.52f;
                    b = 0.18f;
                }
                else if (x > width / 8 && x < width / 4 && y > height / 6 && y < height / 3)
                {
                    r = 0.12f;
                    g = 0.88f;
                    b = 0.82f;
                }

                byte a = 255;
                if (translucent)
                {
                    float radialA = Math.Clamp(1.08f - (dist * 1.45f), 0f, 1f);
                    float bandA = (y % 48 < 10) ? 0.35f : 1f;
                    a = (byte)Math.Clamp(radialA * bandA * 255f, 0f, 255f);
                }

                int o = row + (x * 4);
                rgba[o] = (byte)Math.Clamp(r * 255f, 0f, 255f);
                rgba[o + 1] = (byte)Math.Clamp(g * 255f, 0f, 255f);
                rgba[o + 2] = (byte)Math.Clamp(b * 255f, 0f, 255f);
                rgba[o + 3] = a;
            }
        }

        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: translucent);
    }

    public static SKBitmap CreateSkBitmap(RgbaImage image, SKAlphaType alphaType)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, alphaType);
        var bmp = new SKBitmap(info);
        Marshal.Copy(image.RgbaPixels, 0, bmp.GetPixels(), image.Width * image.Height * 4);
        return bmp;
    }

    public static byte[] ReadSkSurfacePremulRgba(SKSurface surface, int width, int height)
    {
        byte[] dst = new byte[width * height * 4];
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        GCHandle pin = GCHandle.Alloc(dst, GCHandleType.Pinned);
        try
        {
            if (!surface.ReadPixels(info, pin.AddrOfPinnedObject(), width * 4, 0, 0))
            {
                throw new InvalidOperationException("SKSurface.ReadPixels failed.");
            }
        }
        finally
        {
            pin.Free();
        }
        return dst;
    }

    public static byte[] ReadSkBitmapRgba(SKBitmap bitmap, SKAlphaType alphaType)
    {
        byte[] dst = new byte[bitmap.Width * bitmap.Height * 4];
        var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, alphaType);
        GCHandle pin = GCHandle.Alloc(dst, GCHandleType.Pinned);
        try
        {
            using SKPixmap pix = bitmap.PeekPixels();
            if (!pix.ReadPixels(info, pin.AddrOfPinnedObject(), bitmap.Width * 4, 0, 0))
            {
                throw new InvalidOperationException("SKPixmap.ReadPixels failed.");
            }
        }
        finally
        {
            pin.Free();
        }
        return dst;
    }

    /// <summary>直接透過 SKCodec 解碼為直通未預乘（或 Opaque）RGBA8888，避免 SKBitmap.Decode 預設 Premul 破壞透明像素 RGB 通道。</summary>
    public static bool TryDecodeSkiaRgbaDirect(string filePath, out int width, out int height, out bool hasAlpha, out byte[]? rgba)
    {
        using SKCodec? codec = SKCodec.Create(filePath);
        return TryReadCodecRgba(codec, out width, out height, out hasAlpha, out rgba);
    }

    /// <summary>直接透過 SKCodec 從位元組陣列解碼為直通未預乘（或 Opaque）RGBA8888。</summary>
    public static bool TryDecodeSkiaRgbaDirect(byte[] encodedBytes, out int width, out int height, out bool hasAlpha, out byte[]? rgba)
    {
        using SKData data = SKData.CreateCopy(encodedBytes);
        using SKCodec? codec = SKCodec.Create(data);
        return TryReadCodecRgba(codec, out width, out height, out hasAlpha, out rgba);
    }

    private static bool TryReadCodecRgba(SKCodec? codec, out int width, out int height, out bool hasAlpha, out byte[]? rgba)
    {
        width = 0;
        height = 0;
        hasAlpha = false;
        rgba = null;
        if (codec is null)
        {
            return false;
        }

        SKImageInfo srcInfo = codec.Info;
        width = srcInfo.Width;
        height = srcInfo.Height;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        hasAlpha = srcInfo.AlphaType != SKAlphaType.Opaque;
        var dstInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, hasAlpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque);
        byte[] dst = new byte[width * height * 4];
        GCHandle pin = GCHandle.Alloc(dst, GCHandleType.Pinned);
        try
        {
            SKCodecResult result = codec.GetPixels(dstInfo, pin.AddrOfPinnedObject());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                return false;
            }
        }
        finally
        {
            pin.Free();
        }

        rgba = dst;
        return true;
    }

    public static PixelDiffStats ComputePremulRgbaDiff(
        ReadOnlySpan<byte> skPixels, bool skIsPremul,
        ReadOnlySpan<byte> moStraightRgba,
        int width, int height)
    {
        int totalPixels = width * height;
        int len = totalPixels * 4;
        double sumSq = 0;
        long sumAbs = 0;
        int maxDiff = 0;
        int withinTol3 = 0;
        long exactMismatchBytes = 0;

        for (int i = 0; i < len; i += 4)
        {
            byte sa = skPixels[i + 3];
            byte sr = skIsPremul ? skPixels[i] : Premul(skPixels[i], sa);
            byte sg = skIsPremul ? skPixels[i + 1] : Premul(skPixels[i + 1], sa);
            byte sb = skIsPremul ? skPixels[i + 2] : Premul(skPixels[i + 2], sa);

            byte ma = moStraightRgba[i + 3];
            byte mr = Premul(moStraightRgba[i], ma);
            byte mg = Premul(moStraightRgba[i + 1], ma);
            byte mb = Premul(moStraightRgba[i + 2], ma);

            int dr = Math.Abs(sr - mr);
            int dg = Math.Abs(sg - mg);
            int db = Math.Abs(sb - mb);
            int da = Math.Abs(sa - ma);

            if (dr != 0) exactMismatchBytes++;
            if (dg != 0) exactMismatchBytes++;
            if (db != 0) exactMismatchBytes++;
            if (da != 0) exactMismatchBytes++;

            sumAbs += dr + dg + db + da;
            sumSq += (dr * dr) + (dg * dg) + (db * db) + (da * da);
            int localMax = Math.Max(Math.Max(dr, dg), Math.Max(db, da));
            if (localMax > maxDiff) maxDiff = localMax;
            if (localMax <= 3) withinTol3++;
        }

        double mse = sumSq / (totalPixels * 4.0);
        double psnr = mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        double mae = sumAbs / (totalPixels * 4.0);
        double withinPct = (withinTol3 * 100.0) / totalPixels;
        return new PixelDiffStats(psnr, mae, maxDiff, withinPct, exactMismatchBytes);
    }

    public static PixelDiffStats ComputeRawByteDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = a.Length;
        double sumSq = 0;
        long sumAbs = 0;
        int maxDiff = 0;
        int withinTol3 = 0;
        long exactMismatchBytes = 0;
        int pixels = len / 4;

        for (int i = 0; i < len; i += 4)
        {
            int localMax = 0;
            for (int c = 0; c < 4; c++)
            {
                int d = Math.Abs(a[i + c] - b[i + c]);
                if (d != 0) exactMismatchBytes++;
                sumAbs += d;
                sumSq += d * d;
                if (d > localMax) localMax = d;
            }
            if (localMax > maxDiff) maxDiff = localMax;
            if (localMax <= 3) withinTol3++;
        }

        double mse = sumSq / len;
        double psnr = mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        return new PixelDiffStats(psnr, sumAbs / (double)len, maxDiff, (withinTol3 * 100.0) / pixels, exactMismatchBytes);
    }

    private static byte Premul(byte c, byte a) => (byte)(((c * a) + 127) / 255);

    public static (VectorPath MoA, VectorPath MoB, SKPath SkA, SKPath SkB) CreateUnequalOffAxisCircles()
    {
        var moA = new VectorPath(); moA.AddCircle(113f, 97f, 61f);
        var moB = new VectorPath(); moB.AddCircle(157f, 121f, 43f);
        using var sbA = new SKPathBuilder(); sbA.AddCircle(113f, 97f, 61f);
        using var sbB = new SKPathBuilder(); sbB.AddCircle(157f, 121f, 43f);
        return (moA, moB, sbA.Detach(), sbB.Detach());
    }

    public static (VectorPath MoA, VectorPath MoB, SKPath SkA, SKPath SkB) CreateConcaveStarAndLShape()
    {
        PointF[] star = new PointF[10];
        SKPoint[] skStar = new SKPoint[10];
        const float cx = 128f, cy = 128f, outerR = 96f, innerR = 40f;
        for (int i = 0; i < 10; i++)
        {
            float a = (-MathF.PI * 0.5f) + (i * MathF.PI / 5f);
            float r = (i & 1) == 0 ? outerR : innerR;
            float x = cx + (MathF.Cos(a) * r);
            float y = cy + (MathF.Sin(a) * r);
            star[i] = new PointF(x, y);
            skStar[i] = new SKPoint(x, y);
        }

        PointF[] lShape =
        [
            new(70f, 54f), new(126f, 44f), new(134f, 146f),
            new(212f, 138f), new(218f, 194f), new(84f, 206f)
        ];
        SKPoint[] skL = lShape.Select(p => new SKPoint(p.X, p.Y)).ToArray();

        var moA = new VectorPath(); moA.AddPolygon(star, close: true);
        var moB = new VectorPath(); moB.AddPolygon(lShape, close: true);
        using var sbA = new SKPathBuilder(); sbA.AddPoly(skStar, close: true);
        using var sbB = new SKPathBuilder(); sbB.AddPoly(skL, close: true);
        return (moA, moB, sbA.Detach(), sbB.Detach());
    }

    public static (VectorPath MoA, VectorPath MoB, SKPath SkA, SKPath SkB) CreateCubicBezierBlobs()
    {
        static (VectorPath, SKPath) MakeBlob(float cx, float cy, float baseR, float amp, float phase)
        {
            var mp = new VectorPath { FillType = PathFillType.EvenOdd };
            using var sb = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
            const int lobes = 8;
            for (int i = 0; i < lobes; i++)
            {
                float a0 = phase + (i * MathF.PI * 2f / lobes);
                float a1 = phase + ((i + 1) * MathF.PI * 2f / lobes);
                float r0 = baseR + (amp * MathF.Sin(a0 * 4f));
                float r1 = baseR + (amp * MathF.Sin(a1 * 4f));
                float x0 = cx + (MathF.Cos(a0) * r0);
                float y0 = cy + (MathF.Sin(a0) * r0);
                float x1 = cx + (MathF.Cos(a1) * r1);
                float y1 = cy + (MathF.Sin(a1) * r1);
                float midA = 0.5f * (a0 + a1);
                float midR = (0.5f * (r0 + r1)) + (amp * 0.45f * MathF.Cos(midA * 4f));
                float c1x = cx + (MathF.Cos(midA - 0.14f) * midR);
                float c1y = cy + (MathF.Sin(midA - 0.14f) * midR);
                float c2x = cx + (MathF.Cos(midA + 0.14f) * midR);
                float c2y = cy + (MathF.Sin(midA + 0.14f) * midR);
                if (i == 0) { mp.MoveTo(x0, y0); sb.MoveTo(x0, y0); }
                mp.CubicTo(c1x, c1y, c2x, c2y, x1, y1);
                sb.CubicTo(c1x, c1y, c2x, c2y, x1, y1);
            }
            mp.Close();
            sb.Close();
            return (mp, sb.Detach());
        }

        (VectorPath moA, SKPath skA) = MakeBlob(108f, 124f, 66f, 18f, 0.2f);
        (VectorPath moB, SKPath skB) = MakeBlob(154f, 132f, 62f, 16f, 0.7f);
        return (moA, moB, skA, skB);
    }

    public static PathOpCompareStats ComparePathOpRasterAndGrid(VectorPath moRes, SKPath skRes, int size = 256)
    {
        using var moSurf = GraphicsSurface.CreateSoftware(size, size);
        using (FrameCanvas c = moSurf.BeginFrame())
        {
            c.Clear(Color.Black);
            c.DrawPath(moRes, new Paint { Color = Color.White, Antialias = true });
        }
        byte[] moPx = new byte[size * size * 4];
        moSurf.TryCopyRgba(moPx);

        using var skSurf = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        skSurf.Canvas.Clear(SKColors.Black);
        using (var p = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            skSurf.Canvas.DrawPath(skRes, p);
        }
        byte[] skPx = ReadSkSurfacePremulRgba(skSurf, size, size);

        long inter = 0, union = 0;
        for (int i = 0; i < moPx.Length; i += 4)
        {
            bool moIn = moPx[i] >= 128;
            bool skIn = skPx[i] >= 128;
            if (moIn && skIn) inter++;
            if (moIn || skIn) union++;
        }
        double iou = union == 0 ? 100.0 : (inter * 100.0) / union;

        int agree = 0, total = 0;
        const int steps = 64;
        const float eps = 1.5f;
        for (int iy = 0; iy < steps; iy++)
        {
            float y = ((iy + 0.5f) / steps) * size;
            for (int ix = 0; ix < steps; ix++)
            {
                float x = ((ix + 0.5f) / steps) * size;
                bool skIn = skRes.Contains(x, y);
                if (skRes.Contains(x + eps, y) != skIn || skRes.Contains(x - eps, y) != skIn ||
                    skRes.Contains(x, y + eps) != skIn || skRes.Contains(x, y - eps) != skIn)
                {
                    continue;
                }
                total++;
                if (moRes.Contains(new PointF(x, y)) == skIn) agree++;
            }
        }
        double gridAgree = total == 0 ? 100.0 : (agree * 100.0) / total;
        return new PathOpCompareStats(iou, gridAgree, total, moRes.PointCount, skRes.PointCount);
    }

    public static MultiScriptTextSample[] CreateMultiScriptTextSamples()
    {
        (string Text, string Family, float Size, int Weight)[] defs =
        [
            ("Span<ushort> buf = stackalloc ushort[64]; // 0xFF00AA", "Consolas", 16f, 400),
            ("Café — Naïve «100%» €50.25 ± 0.01", "Arial", 22f, 700),
            ("Efficient offline profile — workflow affinity & final baffle", "Segoe UI", 18f, 400),
            ("Morion 向量繪圖引擎 1:1 跨平台精確度驗證 2026 — 繁體中文測試", "Microsoft JhengHei", 18f, 400)
        ];

        var list = new MultiScriptTextSample[defs.Length];
        for (int i = 0; i < defs.Length; i++)
        {
            (string text, string family, float size, int weight) = defs[i];
            var moStyle = new TextStyle(family, size, Color.White, Weight: weight);
            SKTypeface tf = SKTypeface.FromFamilyName(
                family,
                new SKFontStyle(weight >= 700 ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
            var skFont = new SKFont(tf, size);
            list[i] = new MultiScriptTextSample(text, family, size, weight, moStyle, tf, skFont);
        }
        return list;
    }

    public static HdMixedSceneData CreateHdMixedSceneData()
    {
        var rng = new DeterministicRng(777u);
        RectItem[] rects = BenchmarkDataFactory.CreateRectItems(120, HdMixedSceneData.Width, HdMixedSceneData.Height);
        UiCardItem[] cards = BenchmarkDataFactory.CreateUiCards(32, HdMixedSceneData.Width, HdMixedSceneData.Height);
        var rotated = new RotatedCardPair[24];
        for (int i = 0; i < rotated.Length; i++)
        {
            float w = rng.NextFloat(64f, 128f);
            float h = rng.NextFloat(40f, 84f);
            float x = rng.NextFloat(80f, HdMixedSceneData.Width - w - 80f);
            float y = rng.NextFloat(80f, HdMixedSceneData.Height - h - 80f);
            float angle = rng.NextFloat(-32f, 32f);
            var col = new Color(rng.NextByte(70, 240), rng.NextByte(100, 245), rng.NextByte(130, 255), rng.NextByte(180, 235));
            rotated[i] = new RotatedCardPair(
                new RectF(x, y, w, h),
                SKRect.Create(x, y, w, h),
                10f, angle, x + (w * 0.5f), y + (h * 0.5f),
                col, new SKColor(col.R, col.G, col.B, col.A));
        }

        return new HdMixedSceneData
        {
            Rects = rects,
            Cards = cards,
            RotatedCards = rotated,
            MorionBgStops = [new(0f, Color.Rgb(18, 28, 62)), new(0.55f, Color.Rgb(14, 38, 68)), new(1f, Color.Rgb(8, 12, 24))],
            SkBgColors = [new SKColor(18, 28, 62), new SKColor(14, 38, 68), new SKColor(8, 12, 24)],
            BgPositions = [0f, 0.55f, 1f],
            MorionGlowStops = [new(0f, Color.Rgba(60, 180, 255, 110)), new(1f, Color.Rgba(10, 20, 40, 0))],
            SkGlowColors = [new SKColor(60, 180, 255, 110), new SKColor(10, 20, 40, 0)]
        };
    }

    public static OddTransparentSceneData CreateOddTransparentSceneData()
    {
        var rng = new DeterministicRng(2027u);
        EllipseItem[] ellipses = BenchmarkDataFactory.CreateEllipses(24, OddTransparentSceneData.Width, OddTransparentSceneData.Height);
        var blendRects = new BlendRectPair[18];
        for (int i = 0; i < blendRects.Length; i++)
        {
            float w = rng.NextFloat(50f, 160f);
            float h = rng.NextFloat(40f, 130f);
            float x = rng.NextFloat(12f, OddTransparentSceneData.Width - w - 12f);
            float y = rng.NextFloat(12f, OddTransparentSceneData.Height - h - 12f);
            var col = new Color(rng.NextByte(50, 255), rng.NextByte(50, 255), rng.NextByte(50, 255), 165);
            var vp = new VectorPath(); vp.AddRect(new RectF(x, y, w, h));
            (BlendMode moMode, SKBlendMode skMode) = (i & 1) == 0
                ? (BlendMode.Multiply, SKBlendMode.Multiply)
                : (BlendMode.Screen, SKBlendMode.Screen);
            blendRects[i] = new BlendRectPair(
                vp,
                new Paint { Color = col, BlendMode = moMode, Antialias = false },
                SKRect.Create(x, y, w, h),
                new SKColor(col.R, col.G, col.B, col.A),
                skMode);
        }

        var dashed = new DashedPathPair[8];
        for (int i = 0; i < dashed.Length; i++)
        {
            float y = 40f + (i * 52f);
            var mp = new VectorPath();
            mp.MoveTo(24f, y);
            mp.CubicTo(180f, y - 35f, 440f, y + 35f, OddTransparentSceneData.Width - 24f, y - 8f);
            using var sb = new SKPathBuilder();
            sb.MoveTo(24f, y);
            sb.CubicTo(180f, y - 35f, 440f, y + 35f, OddTransparentSceneData.Width - 24f, y - 8f);
            var col = new Color(rng.NextByte(120, 255), rng.NextByte(150, 255), rng.NextByte(180, 255), 220);
            var moPaint = new Paint
            {
                Color = col,
                IsStroke = true,
                StrokeWidth = 3f,
                Antialias = true,
                PathEffect = new DashPathEffect([14f, 8f], i * 3f)
            };
            var skPaint = new SKPaint
            {
                Color = new SKColor(col.R, col.G, col.B, col.A),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
                IsAntialias = true,
                PathEffect = SKPathEffect.CreateDash([14f, 8f], i * 3f)
            };
            dashed[i] = new DashedPathPair(mp, moPaint, sb.Detach(), skPaint);
        }

        return new OddTransparentSceneData { Ellipses = ellipses, BlendRects = blendRects, DashedPaths = dashed };
    }
}

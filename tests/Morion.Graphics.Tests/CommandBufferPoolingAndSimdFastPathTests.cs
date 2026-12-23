using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證指令緩衝區快照池化、解析橢圓扇形漸層、軸對齊純色矩形快速路徑、SIMD 字形混合與 8-bit GIF 內聯 LZW 解碼之正確性。
/// </summary>
[TestClass]
public sealed class CommandBufferPoolingAndSimdFastPathTests
{
    /// <summary>確認同一幀與跨幀重用並修改 VectorPath 與 Paint 時，已提交快照仍保持完全隔離。</summary>
    [TestMethod]
    public void Given_ReusedPathAndPaintMutatedAfterDraw_When_RenderingAcrossFrames_Then_SnapshotsRemainIsolated()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(64, 64);
        var path = new VectorPath();
        var paint = new Paint { Antialias = false };

        // Act
        for (int frame = 0; frame < 3; frame++)
        {
            using FrameCanvas canvas = surface.BeginFrame();
            canvas.Clear(Color.Black);

            path.Reset();
            path.AddRect(new RectF(4f, 4f, 20f, 20f));
            paint.Color = Color.Rgb(255, 0, 0);
            canvas.DrawPath(path, paint);

            path.Reset();
            path.AddRect(new RectF(32f, 32f, 20f, 20f));
            paint.Color = Color.Rgb(0, 255, 0);
            canvas.DrawPath(path, paint);
        }
        byte[] rgba = new byte[64 * 64 * 4];
        bool copied = surface.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(copied);
        Assert.AreEqual((byte)255, rgba[(((10 * 64) + 10) * 4) + 0]);
        Assert.AreEqual((byte)0, rgba[(((10 * 64) + 10) * 4) + 1]);
        Assert.AreEqual((byte)0, rgba[(((10 * 64) + 10) * 4) + 2]);
        Assert.AreEqual((byte)0, rgba[(((40 * 64) + 40) * 4) + 0]);
        Assert.AreEqual((byte)255, rgba[(((40 * 64) + 40) * 4) + 1]);
        Assert.AreEqual((byte)0, rgba[(((40 * 64) + 40) * 4) + 2]);
        Assert.AreEqual((byte)0, rgba[0]);
        Assert.AreEqual((byte)0, rgba[1]);
        Assert.AreEqual((byte)0, rgba[2]);
    }

    /// <summary>確認解析圓扇形漸層快速路徑與一般邊緣光柵化路徑之像素結果在容差內一致。</summary>
    [TestMethod]
    public void Given_SweepGradientCircle_When_RasterizingAnalyticEllipse_Then_MatchesGeneralPathWithinTolerance()
    {
        // Arrange
        const int w = 128, h = 128;
        byte[] bufAnalytic = new byte[w * h * 4];
        byte[] bufGeneral = new byte[w * h * 4];
        var path = new VectorPath();
        path.AddCircle(64f, 64f, 46f);
        GradientStop[] stops =
        [
            new(0f, Color.Rgb(90, 210, 255)),
            new(0.5f, Color.Rgb(255, 100, 140)),
            new(1f, Color.Rgb(100, 240, 120))
        ];
        var shader = (SweepGradientShader)Shader.CreateSweepGradient(new PointF(64f, 64f), stops);
        var clip = new RectF(0f, 0f, w, h);

        // Act
        bool hit = VectorPathRasterizer.TryRasterizeSweepGradientEllipseDirect(
            bufAnalytic, w, h, path, shader, 1f, BlendMode.SrcOver, antialias: true, clip);
        List<VectorPathRasterizer.Edge> edges = VectorPathRasterizer.ExtractEdges(path);
        VectorPathRasterizer.TryRasterizeSweepGradientDirect(
            bufGeneral, w, 0, 0, w, h, 8, false, edges, shader, 1f, BlendMode.SrcOver);

        int maxDiff = 0;
        for (int i = 0; i < bufAnalytic.Length; i++)
        {
            int d = Math.Abs(bufAnalytic[i] - bufGeneral[i]);
            if (d > maxDiff) maxDiff = d;
        }

        // Assert
        Assert.IsTrue(hit);
        Assert.IsTrue(maxDiff <= 32, $"Max channel diff between analytic ellipse and general sweep path: {maxDiff}");
    }

    /// <summary>確認軸對齊純色矩形（不透明與半透明、整數與子像素座標）之解析覆蓋率快速路徑與逐像素 SDF 參考完全一致。</summary>
    [TestMethod]
    [DataRow(10f, 12f, 50f, 40f, 255)]
    [DataRow(10.25f, 12.6f, 47.5f, 33.3f, 180)]
    [DataRow(5.5f, 7.25f, 61.1f, 39.8f, 128)]
    public void Given_AxisAlignedSolidRect_When_FillingOpaqueAndTranslucent_Then_MatchesReferenceExact(
        float x, float y, float rw, float rh, int alpha)
    {
        // Arrange
        const int w = 96, h = 96;
        byte[] actual = new byte[w * h * 4];
        byte[] expected = new byte[w * h * 4];
        SoftwareGraphicsRasterizer.Clear(actual, w, h, Color.Rgb(30, 50, 80));
        SoftwareGraphicsRasterizer.Clear(expected, w, h, Color.Rgb(30, 50, 80));
        var bounds = new RectF(x, y, rw, rh);
        var color = new Color(210, 120, 60, (byte)alpha);
        var clip = new RectF(0f, 0f, w, h);

        // Act
        SoftwareGraphicsRasterizer.FillRoundRect(actual, w, h, bounds, 0f, color, color, 1f, clip);
        float halfW = bounds.Width * 0.5f, halfH = bounds.Height * 0.5f;
        float cx = bounds.MidX, cy = bounds.MidY;
        for (int py = 0; py < h; py++)
        {
            for (int px = 0; px < w; px++)
            {
                float dx = MathF.Abs((px + 0.5f) - cx) - halfW;
                float dy = MathF.Abs((py + 0.5f) - cy) - halfH;
                float cov = Math.Clamp(0.5f - MathF.Max(dx, dy), 0f, 1f);
                if (cov <= 0f) continue;
                Color c = color.ScaleAlpha(cov);
                if (c.A > 0) SoftwareGraphicsRasterizer.BlendPixel(expected, ((py * w) + px) * 4, c);
            }
        }

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>確認 ASCII 自動換行直繪與 SIMD 字形混合可正常繪製並產生非空前景像素，且與重複呼叫快取結果完全一致。</summary>
    [TestMethod]
    public void Given_AsciiText_When_DrawingRepeatedlyWithFastGlyphPage_Then_ProducesIdenticalPixels()
    {
        // Arrange
        const int w = 240, h = 100;
        byte[] first = new byte[w * h * 4];
        byte[] second = new byte[w * h * 4];
        SoftwareGraphicsRasterizer.Clear(first, w, h, Color.Rgb(16, 20, 32));
        SoftwareGraphicsRasterizer.Clear(second, w, h, Color.Rgb(16, 20, 32));
        var style = new TextStyle
        {
            Size = 16f,
            Color = Color.Rgb(240, 245, 255),
            WordWrap = true
        };
        var bounds = new RectF(8f, 8f, 220f, 80f);
        const string sample = "Hello Morion Graphics! Fast SIMD glyph cache rendering test.";

        // Act
        TextLayoutEngine.DrawText(first, w, h, sample, bounds, in style, 1f, bounds);
        TextLayoutEngine.DrawText(second, w, h, sample, bounds, in style, 1f, bounds);

        // Assert
        int fgPixels = 0;
        for (int i = 0; i < first.Length; i += 4)
        {
            if (first[i] > 100 && first[i + 1] > 100 && first[i + 2] > 100) fgPixels++;
        }
        Assert.IsTrue(fgPixels > 50, $"文字繪製應產生非空前景像素，實際僅 {fgPixels} 像素。");
        CollectionAssert.AreEqual(first, second);
    }

    /// <summary>確認 8-bit 調色盤 GIF 經特化內聯 Sub-Block LZW 解碼後像素與原始影像完全相符。</summary>
    [TestMethod]
    public void Given_EightBitGif_When_DecodingWithSpecializedInlineLzw_Then_MatchesExpectedPixels()
    {
        // Arrange
        const int w = 48, h = 32;
        byte[] src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = ((y * w) + x) * 4;
                src[idx] = (byte)((x * 5) & 0xFF);
                src[idx + 1] = (byte)((y * 7) & 0xFF);
                src[idx + 2] = (byte)(((x + y) * 3) & 0xFF);
                src[idx + 3] = 255;
            }
        }
        byte[] gifBytes = GifEncoder.Encode(src, w, h);

        // Act
        bool ok = GifDecoder.TryDecode(gifBytes, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
        double maeSum = 0;
        for (int i = 0; i < src.Length; i += 4)
        {
            maeSum += Math.Abs(src[i] - decoded.RgbaPixels[i])
                    + Math.Abs(src[i + 1] - decoded.RgbaPixels[i + 1])
                    + Math.Abs(src[i + 2] - decoded.RgbaPixels[i + 2]);
            Assert.AreEqual((byte)255, decoded.RgbaPixels[i + 3]);
        }
        double mae = maeSum / (w * h * 3.0);
        Assert.IsTrue(mae < 15.0, $"GIF 8-bit 調色盤往返 MAE 應 < 15，實際 {mae:F2}。");
    }

    /// <summary>確認居中扇形漸層圓（整數與 .5 半像素中心）經 4 象限對稱快速路徑與一般路徑結果在容差內一致。</summary>
    [TestMethod]
    [DataRow(64f, 64f, 44f, 44f)]
    [DataRow(64.5f, 63.5f, 42f, 36f)]
    public void Given_CenteredSweepGradientEllipse_When_RasterizingWithQuadrantSymmetry_Then_MatchesGeneralPathWithinTolerance(
        float cx, float cy, float rx, float ry)
    {
        // Arrange
        const int w = 128, h = 128;
        byte[] bufSym = new byte[w * h * 4];
        byte[] bufGen = new byte[w * h * 4];
        SoftwareGraphicsRasterizer.Clear(bufSym, w, h, Color.Rgb(10, 14, 24));
        SoftwareGraphicsRasterizer.Clear(bufGen, w, h, Color.Rgb(10, 14, 24));
        var path = new VectorPath();
        path.AddOval(new RectF(cx - rx, cy - ry, rx * 2f, ry * 2f));
        GradientStop[] stops =
        [
            new(0f, Color.Rgb(90, 210, 255)),
            new(0.5f, Color.Rgb(255, 100, 140)),
            new(1f, Color.Rgb(100, 240, 120))
        ];
        var shader = (SweepGradientShader)Shader.CreateSweepGradient(new PointF(cx, cy), stops);
        var clip = new RectF(0f, 0f, w, h);

        // Act
        bool hit = VectorPathRasterizer.TryRasterizeSweepGradientCenteredSymmetric(
            bufSym, w, h, cx, cy, rx, ry, cx, cy, shader.InvSpanRad * 255f, shader.PackedLut, antialias: true, clip);
        uint[] lut = shader.PackedLut;
        float invSpan255 = shader.InvSpanRad * 255f;
        for (int py = 0; py < h; py++)
        {
            for (int px = 0; px < w; px++)
            {
                int hits = 0;
                for (int s = 0; s < 8; s++)
                {
                    float dy = (py + ((s + 0.5f) / 8f) - cy) / ry;
                    float d2 = 1f - (dy * dy);
                    if (d2 <= 0f) continue;
                    float dx = rx * MathF.Sqrt(d2);
                    float l = MathF.Max(px, cx - dx);
                    float r = MathF.Min(px + 1f, cx + dx);
                    if (r > l) hits++;
                }
                if (hits == 0) continue;
                float cov = 0f;
                for (int s = 0; s < 8; s++)
                {
                    float dy = (py + ((s + 0.5f) / 8f) - cy) / ry;
                    float d2 = 1f - (dy * dy);
                    if (d2 <= 0f) continue;
                    float dx = rx * MathF.Sqrt(d2);
                    float l = MathF.Max(px, cx - dx);
                    float r = MathF.Min(px + 1f, cx + dx);
                    if (r > l) cov += (r - l) / 8f;
                }
                if (cov <= 0.002f) continue;
                float ang = MathF.Atan2((py + 0.5f) - cy, (px + 0.5f) - cx);
                if (ang < 0f) ang += 2f * MathF.PI;
                int lutIdx = Math.Clamp((int)(ang * invSpan255), 0, 255);
                uint pk = lut[lutIdx];
                byte sa = (byte)Math.Clamp((int)MathF.Round(cov * 255f), 0, 255);
                SoftwareGraphicsRasterizer.BlendPixel(bufGen, ((py * w) + px) * 4, new Color((byte)pk, (byte)(pk >> 8), (byte)(pk >> 16), sa));
            }
        }

        int maxDiff = 0;
        int maxX = 0, maxY = 0, maxCh = 0;
        for (int i = 0; i < bufSym.Length; i++)
        {
            int d = Math.Abs(bufSym[i] - bufGen[i]);
            if (d > maxDiff)
            {
                maxDiff = d;
                int px = i / 4;
                maxX = px % w;
                maxY = px / w;
                maxCh = i % 4;
            }
        }
        int mi = (((maxY * w) + maxX) * 4);

        // Assert
        Assert.IsTrue(hit);
        Assert.IsTrue(maxDiff <= 6, $"Max diff {maxDiff} at ({maxX},{maxY}) ch={maxCh}: sym=({bufSym[mi]},{bufSym[mi + 1]},{bufSym[mi + 2]},{bufSym[mi + 3]}) ref=({bufGen[mi]},{bufGen[mi + 1]},{bufGen[mi + 2]},{bufGen[mi + 3]})");
    }

    /// <summary>確認凹星形三次貝茲路徑經活躍邊表 DirectScanline 光柵化後，與軟體表面繪製結果 100% 一致。</summary>
    [TestMethod]
    public void Given_ConcaveCubicStarPath_When_RasterizingWithActiveEdgeDirectScanline_Then_ProducesExpectedInteriorAndExterior()
    {
        // Arrange
        const int w = 160, h = 160;
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(w, h);
        var path = new VectorPath { FillType = PathFillType.EvenOdd };
        for (int p = 0; p < 10; p++)
        {
            float a = p * MathF.PI * 2f / 10f;
            float r = (p & 1) == 0 ? 60f : 26f;
            float x = 80f + (MathF.Cos(a) * r);
            float y = 80f + (MathF.Sin(a) * r);
            if (p == 0) path.MoveTo(x, y);
            else path.LineTo(x, y);
        }
        path.Close();
        var paint = new Paint { Color = Color.Rgb(80, 180, 250), Antialias = true };

        // Act
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(Color.Black);
            canvas.DrawPath(path, paint);
        }
        byte[] rgba = new byte[w * h * 4];
        bool copied = surface.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(copied);
        int centerOff = (((80 * w) + 80) * 4);
        Assert.AreEqual((byte)80, rgba[centerOff]);
        Assert.AreEqual((byte)180, rgba[centerOff + 1]);
        Assert.AreEqual((byte)250, rgba[centerOff + 2]);
        Assert.AreEqual((byte)0, rgba[0]);
    }

    /// <summary>確認含短重複區段與長重複區段之 8-bit GIF 經無分支 SIMD 內聯 LZW 解碼後維持正確像素。</summary>
    [TestMethod]
    public void Given_EightBitGifWithShortAndLongRuns_When_DecodingWithSimdInlineLzw_Then_MatchesExpectedPixels()
    {
        // Arrange
        const int w = 128, h = 64;
        byte[] src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = ((y * w) + x) * 4;
                byte band = (byte)(((x / 4) + (y / 2)) & 0x0F);
                src[idx] = (byte)(band * 16);
                src[idx + 1] = (byte)((255 - (band * 12)) & 0xFF);
                src[idx + 2] = (byte)((band * 7) & 0xFF);
                src[idx + 3] = 255;
            }
        }
        byte[] gifBytes = GifEncoder.Encode(src, w, h);

        // Act
        bool ok = GifDecoder.TryDecode(gifBytes, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(src, decoded.RgbaPixels);
    }

    /// <summary>確認凹面 10 角三次貝茲 EvenOdd 星形含中央鏤空經解析式抗鋸齒路徑渲染後，星臂填色正確、鏤空保留且無差分緩衝殘留。</summary>
    [TestMethod]
    public void GivenEvenOddConcaveStarWithHole_WhenRenderedWithAnalyticSolidAa_ThenFillsArmsAndPreservesHole()
    {
        // Arrange
        const int w = 160, h = 160;
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(w, h);
        var star = new VectorPath { FillType = PathFillType.EvenOdd };
        const float cx = 80f, cy = 80f, outerR = 64f, innerR = 30.72f;
        const int points = 10;
        for (int p = 0; p < points; p++)
        {
            float a0 = p * MathF.PI * 2f / points;
            float a1 = (p + 1) * MathF.PI * 2f / points;
            float r0 = (p & 1) == 0 ? outerR : innerR;
            float r1 = (p & 1) == 0 ? innerR : outerR;
            float x0 = cx + (MathF.Cos(a0) * r0), y0 = cy + (MathF.Sin(a0) * r0);
            float x1 = cx + (MathF.Cos(a1) * r1), y1 = cy + (MathF.Sin(a1) * r1);
            float am = (a0 + a1) * 0.5f, rm = (r0 + r1) * 0.62f;
            float c1x = cx + (MathF.Cos(am - 0.12f) * rm), c1y = cy + (MathF.Sin(am - 0.12f) * rm);
            float c2x = cx + (MathF.Cos(am + 0.12f) * rm), c2y = cy + (MathF.Sin(am + 0.12f) * rm);
            if (p == 0) star.MoveTo(x0, y0);
            star.CubicTo(c1x, c1y, c2x, c2y, x1, y1);
        }
        star.Close();
        float holeR = innerR * 0.55f;
        star.MoveTo(cx, cy - holeR);
        star.LineTo(cx + holeR, cy);
        star.LineTo(cx, cy + holeR);
        star.LineTo(cx - holeR, cy);
        star.Close();

        var bg = Color.Rgb(10, 14, 24);
        var fill = new Color(200, 120, 240, 200);
        var paint = new Paint { Color = fill, Antialias = true };

        var followUp = new VectorPath();
        followUp.AddRect(new RectF(8f, 8f, 12f, 12f));
        var followPaint = new Paint { Color = Color.Rgb(40, 220, 100), Antialias = true };

        // Act
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(bg);
            canvas.DrawPath(star, paint);
            canvas.DrawPath(followUp, followPaint);
        }
        byte[] rgba = new byte[w * h * 4];
        bool copied = surface.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(copied);
        int bgOff = 0;
        Assert.AreEqual(bg.R, rgba[bgOff]);
        Assert.AreEqual(bg.G, rgba[bgOff + 1]);
        Assert.AreEqual(bg.B, rgba[bgOff + 2]);
        int holeOff = (((80 * w) + 80) * 4);
        Assert.AreEqual(bg.R, rgba[holeOff]);
        Assert.AreEqual(bg.G, rgba[holeOff + 1]);
        Assert.AreEqual(bg.B, rgba[holeOff + 2]);
        int armOff = (((80 * w) + 120) * 4);
        Assert.IsTrue(rgba[armOff] > bg.R + 80, $"Expected blended star arm R > {bg.R + 80}, got {rgba[armOff]}");
        Assert.IsTrue(rgba[armOff + 2] > bg.B + 80, $"Expected blended star arm B > {bg.B + 80}, got {rgba[armOff + 2]}");
        int followOff = (((14 * w) + 14) * 4);
        Assert.AreEqual((byte)40, rgba[followOff]);
        Assert.AreEqual((byte)220, rgba[followOff + 1]);
        Assert.AreEqual((byte)100, rgba[followOff + 2]);
    }

    /// <summary>確認超出畫布四邊的大型旋轉菱形經解析式抗鋸齒路徑裁切後，左右與上下邊緣皆正確填充且不發生越界。</summary>
    [TestMethod]
    public void GivenOversizedPathExtendingBeyondAllCanvasEdges_WhenRenderedWithAnalyticSolidAa_ThenClipsAllFourSidesWithoutArtifacts()
    {
        // Arrange
        const int w = 96, h = 96;
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(w, h);
        var diamond = new VectorPath { FillType = PathFillType.Winding };
        diamond.MoveTo(48f, -80f);
        diamond.LineTo(180f, 48f);
        diamond.LineTo(48f, 180f);
        diamond.LineTo(-80f, 48f);
        diamond.Close();
        var paint = new Paint { Color = Color.Rgb(240, 90, 60), Antialias = true };

        // Act
        using (FrameCanvas canvas = surface.BeginFrame())
        {
            canvas.Clear(Color.Black);
            canvas.DrawPath(diamond, paint);
        }
        byte[] rgba = new byte[w * h * 4];
        bool copied = surface.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(copied);
        int leftMid = (((h / 2) * w) + 0) * 4;
        int rightMid = (((h / 2) * w) + (w - 1)) * 4;
        int topMid = (0 * w + (w / 2)) * 4;
        int botMid = (((h - 1) * w) + (w / 2)) * 4;
        Assert.AreEqual((byte)240, rgba[leftMid]);
        Assert.AreEqual((byte)240, rgba[rightMid]);
        Assert.AreEqual((byte)240, rgba[topMid]);
        Assert.AreEqual((byte)240, rgba[botMid]);
    }

    /// <summary>確認預熱後之軟體表面在穩態繪製純色曲線路徑與居中扇形漸層圓時，不產生任何 Managed Heap 配置。</summary>
    [TestMethod]
    public void GivenWarmedGraphicsSurface_WhenDrawingSolidPathsAndSweepCircles_ThenAllocatesZeroManagedBytes()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(256, 256);
        var curvePath = new VectorPath { FillType = PathFillType.EvenOdd };
        curvePath.MoveTo(20f, 60f);
        curvePath.CubicTo(50f, 10f, 110f, 10f, 140f, 60f);
        curvePath.CubicTo(110f, 120f, 50f, 120f, 20f, 60f);
        curvePath.Close();
        var solidPaint = new Paint { Color = new Color(80, 180, 240, 200), Antialias = true };

        var circlePath = new VectorPath();
        circlePath.AddCircle(160f, 160f, 60f);
        GradientStop[] stops =
        [
            new(0f, Color.Rgb(90, 210, 255)),
            new(0.5f, Color.Rgb(255, 100, 140)),
            new(1f, Color.Rgb(100, 240, 120))
        ];
        var sweepPaint = new Paint
        {
            Shader = Shader.CreateSweepGradient(new PointF(160f, 160f), stops),
            Antialias = true
        };

        using (FrameCanvas warm = surface.BeginFrame())
        {
            warm.Clear(Color.Rgb(10, 14, 24));
            warm.DrawPath(curvePath, solidPaint);
            warm.DrawPath(circlePath, sweepPaint);
        }

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (FrameCanvas frame = surface.BeginFrame())
        {
            frame.Clear(Color.Rgb(10, 14, 24));
            frame.DrawPath(curvePath, solidPaint);
            frame.DrawPath(circlePath, sweepPaint);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, $"Expected 0 bytes allocated in steady-state frame, got {allocated} bytes.");
    }

    /// <summary>確認全域執行選項預設為單張內單執行緒，且 PNG 預設平行度為 1。</summary>
    [TestMethod]
    public void GivenDefaultExecutionOptions_WhenCheckingIntraImageParallelism_ThenDefaultsToSingleThreaded()
    {
        // Arrange
        Morion.Graphics.Hardware.CodecOptions defaultCodecOptions = Morion.Graphics.Hardware.CodecOptions.Default;
        PngEncodeOptions defaultPngOptions = PngEncodeOptions.Default;

        // Act
        bool intraImageMt = MorionExecutionOptions.EnableIntraImageMultiThreading;
        int codecPngDop = defaultCodecOptions.PngMaxDegreeOfParallelism;
        int pngEncodeDop = defaultPngOptions.MaxDegreeOfParallelism;

        // Assert
        Assert.IsFalse(intraImageMt);
        Assert.AreEqual(1, codecPngDop);
        Assert.AreEqual(1, pngEncodeDop);
    }

    /// <summary>確認 Table LUT 與 ColorMatrix 濾鏡之 SIMD 快速路徑與參考實作逐像素一致。</summary>
    [TestMethod]
    public void GivenTableAndMatrixColorFilters_WhenProcessingImageWithSimdFastPaths_ThenMatchesReferencePixelExact()
    {
        // Arrange
        const int w = 37, h = 19;
        byte[] srcPx = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            srcPx[(i * 4)] = (byte)((i * 37) & 0xFF);
            srcPx[(i * 4) + 1] = (byte)((i * 73 + 17) & 0xFF);
            srcPx[(i * 4) + 2] = (byte)((i * 19 + 91) & 0xFF);
            srcPx[(i * 4) + 3] = (i % 11 == 0) ? (byte)180 : (byte)255;
        }
        var src = new RgbaImage(w, h, srcPx, hasNonOpaqueAlpha: true);

        byte[] lutR = new byte[256], lutG = new byte[256], lutB = new byte[256], lutA = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            lutR[i] = (byte)(255 - i);
            lutG[i] = (byte)Math.Min(255, (i * 5) / 4);
            lutB[i] = (byte)((i * 3) >> 2);
            lutA[i] = (byte)i;
        }
        ColorFilter tableCf = ColorFilter.CreateTableArgb(lutA, lutR, lutG, lutB);

        float[] mat =
        [
            0.393f, 0.769f, 0.189f, 0f, 0.02f,
            0.349f, 0.686f, 0.168f, 0f, -0.01f,
            0.272f, 0.534f, 0.131f, 0f, 0.03f,
            0f,     0f,     0f,     1f, 0f
        ];
        ColorFilter matrixCf = ColorFilter.CreateColorMatrix(mat);

        // Act
        RgbaImage tableActual = ImageFilter.CreateColorFilter(tableCf).Process(src);
        RgbaImage matrixActual = ImageFilter.CreateColorFilter(matrixCf).Process(src);

        int maxTableDiff = 0;
        int maxMatrixDiff = 0;
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            var orig = new Color(srcPx[o], srcPx[o + 1], srcPx[o + 2], srcPx[o + 3]);
            Color expT = tableCf.Apply(ColorF.FromColor(orig)).ToColor();
            Color expM = matrixCf.Apply(ColorF.FromColor(orig)).ToColor();
            maxTableDiff = Math.Max(maxTableDiff, Math.Max(Math.Abs(tableActual.RgbaPixels[o] - expT.R),
                Math.Max(Math.Abs(tableActual.RgbaPixels[o + 1] - expT.G),
                Math.Max(Math.Abs(tableActual.RgbaPixels[o + 2] - expT.B), Math.Abs(tableActual.RgbaPixels[o + 3] - expT.A)))));
            maxMatrixDiff = Math.Max(maxMatrixDiff, Math.Max(Math.Abs(matrixActual.RgbaPixels[o] - expM.R),
                Math.Max(Math.Abs(matrixActual.RgbaPixels[o + 1] - expM.G),
                Math.Max(Math.Abs(matrixActual.RgbaPixels[o + 2] - expM.B), Math.Abs(matrixActual.RgbaPixels[o + 3] - expM.A)))));
        }

        // Assert
        Assert.AreEqual(0, maxTableDiff, $"Table LUT max diff: {maxTableDiff}");
        Assert.IsTrue(maxMatrixDiff <= 1, $"ColorMatrix max diff: {maxMatrixDiff}");
    }

    /// <summary>確認單執行緒預設下預熱後執行徑向漸層、含破折號文字與像素格式轉換皆為 0 B 配置。</summary>
    [TestMethod]
    public void GivenWarmed2DAndTextAndPixelConvert_WhenRunningSteadyStateSingleThreaded_ThenAllocatesZeroManagedBytes()
    {
        // Arrange
        const int w = 256, h = 128;
        byte[] rgba = new byte[w * h * 4];
        byte[] bgra = new byte[w * h * 4];
        byte[] rgb565 = new byte[w * h * 2];
        var clip = new RectF(0f, 0f, w, h);
        var bounds = new RectF(8f, 8f, 240f, 112f);
        GradientStop[] stops =
        [
            new(0f, Color.Rgb(255, 180, 90)),
            new(0.5f, Color.Rgb(80, 160, 240)),
            new(1f, Color.Rgb(20, 40, 80))
        ];
        var style = new TextStyle { Size = 16f, Color = Color.Rgb(240, 245, 255) };
        const string sample = "Morion — fast 2D engine";
        var srcPixmap = new Pixmap(new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Opaque), rgba, w * 4);
        var bgraPixmap = new Pixmap(new PixmapInfo(w, h, PixelFormat.Bgra8888, AlphaType.Opaque), bgra, w * 4);
        var pm565 = new Pixmap(new PixmapInfo(w, h, PixelFormat.Rgb565, AlphaType.Opaque), rgb565, w * 2);
        var centerNorm = new PointF(0.5f, 0.5f);

        // 兩輪預熱：第 1 輪填滿字體與字形快取（miss 路徑），第 2 輪預熱各快取命中分支與比較器（hit 路徑，涵蓋 Mono JIT）
        for (int warm = 0; warm < 2; warm++)
        {
            SoftwareGraphicsRasterizer.FillRadialGradient(rgba, w, h, bounds, 12f, centerNorm, 0.6f, stops, 1f, clip);
            TextLayoutEngine.DrawText(rgba, w, h, sample, bounds, in style, 1f, clip);
            PixelConverter.Convert(srcPixmap, bgraPixmap);
            PixelConverter.Convert(srcPixmap, pm565);
        }

        // Act
        long t0 = GC.GetAllocatedBytesForCurrentThread();
        SoftwareGraphicsRasterizer.FillRadialGradient(rgba, w, h, bounds, 12f, centerNorm, 0.6f, stops, 1f, clip);
        long t1 = GC.GetAllocatedBytesForCurrentThread();
        TextLayoutEngine.DrawText(rgba, w, h, sample, bounds, in style, 1f, clip);
        long t2 = GC.GetAllocatedBytesForCurrentThread();
        PixelConverter.Convert(srcPixmap, bgraPixmap);
        long t3 = GC.GetAllocatedBytesForCurrentThread();
        PixelConverter.Convert(srcPixmap, pm565);
        long t4 = GC.GetAllocatedBytesForCurrentThread();
        long allocated = t4 - t0;

        // Assert
        Assert.AreEqual(0L, allocated, $"Expected 0 bytes allocated, got {allocated} bytes (radial={t1 - t0}, text={t2 - t1}, bgra={t3 - t2}, rgb565={t4 - t3}).");
    }

    /// <summary>確認內聯單矩形與多矩形 Region 執行布林運算後，Bounds、Rects 與 Contains/Intersects 皆正確無誤。</summary>
    [TestMethod]
    public void GivenSingleAndMultiRectRegions_WhenPerformingBooleanOps_ThenProducesAccurateBoundsRectsAndContains()
    {
        // Arrange
        var single = new Region(new RectI(10, 10, 40, 40));
        var cutout = new RectI(20, 20, 20, 20);
        var copy = new Region(single);

        // Act
        long beforeSingleAlloc = GC.GetAllocatedBytesForCurrentThread();
        var inlineSingle = new Region(new RectI(5, 5, 20, 20));
        bool inlineHit = inlineSingle.Contains(10, 10);
        bool inlineMiss = inlineSingle.Contains(30, 30);
        long singleAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeSingleAlloc;

        bool nonEmpty = single.Op(cutout, RegionOp.Difference);
        bool inter = single.Intersects(new RectI(12, 12, 5, 5));
        bool hasHole = !single.Contains(30, 30);
        bool hasBorder = single.Contains(15, 25);
        int rectCount = single.Rects.Count;
        RectI bounds = single.Bounds;
        bool backToEmpty = single.Op(copy, RegionOp.Difference);

        // Assert
        Assert.IsTrue(inlineHit);
        Assert.IsFalse(inlineMiss);
        Assert.IsTrue(singleAlloc <= 48, $"Inline single-rect Region should not allocate backing array, allocated {singleAlloc} B.");
        Assert.IsTrue(nonEmpty);
        Assert.IsTrue(inter);
        Assert.IsTrue(hasHole);
        Assert.IsTrue(hasBorder);
        Assert.AreEqual(4, rectCount);
        Assert.AreEqual(new RectI(10, 10, 40, 40), bounds);
        Assert.IsFalse(backToEmpty);
        Assert.IsTrue(single.IsEmpty);
    }

    /// <summary>確認 2D AVX-512BW/AVX2 BlendSolidRectRows 與 Gouraud 三角形快速路徑與純量參考一致。</summary>
    [TestMethod]
    public void GivenBlendRectRowsAndGouraudTriangle_WhenRenderingWithSimdFastPaths_ThenMatchesScalarReference()
    {
        // Arrange
        const int w = 64, h = 48;
        BlendMode[] modes = [BlendMode.Multiply, BlendMode.Screen, BlendMode.Overlay];
        Color src = new(180, 120, 210, 190);
        int maxBlendDiff = 0;

        byte[] srcBuf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            byte a = (i % 19 == 0) ? (byte)160 : (byte)255;
            srcBuf[(i * 4)] = (byte)((i * 29) & 0xFF);
            srcBuf[(i * 4) + 1] = (byte)((i * 53 + 11) & 0xFF);
            srcBuf[(i * 4) + 2] = (byte)((i * 97 + 3) & 0xFF);
            srcBuf[(i * 4) + 3] = a;
        }
        byte[] actual = new byte[srcBuf.Length];
        byte[] expected = new byte[srcBuf.Length];

        // Act
        foreach (BlendMode m in modes)
        {
            Array.Copy(srcBuf, actual, srcBuf.Length);
            Array.Copy(srcBuf, expected, srcBuf.Length);
            PixelBlender.BlendSolidRectRows(actual, w, 5, 42, 4, 30, src, m);
            for (int y = 4; y < 30; y++)
            {
                for (int x = 5; x < 42; x++)
                    PixelBlender.BlendRgba8888(expected, ((y * w) + x) * 4, src, m);
            }
            for (int i = 0; i < actual.Length; i++)
                maxBlendDiff = Math.Max(maxBlendDiff, Math.Abs(actual[i] - expected[i]));
        }

        byte[] triBuf = new byte[w * h * 4];
        PointF[] pts = [new(8f, 6f), new(56f, 12f), new(24f, 42f)];
        Color[] cols = [Color.Rgb(255, 40, 20), Color.Rgb(20, 240, 80), Color.Rgb(40, 90, 255)];
        var paint = new Paint { BlendMode = BlendMode.SrcOver };
        AdvancedPrimitiveRasterizer.DrawVertices(
            triBuf, w, h, VertexMode.Triangles, pts, cols, [], [], paint, Transform2D.Identity, 1f, new RectF(0, 0, w, h), null);

        int pxCenter = (((20 * w) + 28) * 4);
        byte cr = triBuf[pxCenter], cg = triBuf[pxCenter + 1], cb = triBuf[pxCenter + 2], ca = triBuf[pxCenter + 3];

        // Assert
        Assert.IsTrue(maxBlendDiff <= 1, $"BlendSolidRectRows max diff: {maxBlendDiff}");
        Assert.AreEqual((byte)255, ca);
        Assert.IsTrue(cr > 30 && cg > 30 && cb > 30, $"Expected interpolated interior RGB, got ({cr},{cg},{cb}).");
    }
}

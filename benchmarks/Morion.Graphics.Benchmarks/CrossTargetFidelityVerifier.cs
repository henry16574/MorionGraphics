using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 跨產出目標與跨輸入之嚴格 1:1 保真度與公開標準一致性驗證器（含 SSIM + CIEDE2000 ΔE₀₀、外部 PDF/SVG 渲染、OpenXPS、Lottie、全格式公開標準套件、三聯差異熱圖與 JSON 報告匯出）。
/// </summary>
internal static class CrossTargetFidelityVerifier
{
    public static int Run()
    {
        HardwareAccelerationBootstrap.Register();
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();
        HardwareAcceleration.EnableHardwareRendering = true;
        HardwareAcceleration.EnableHardwareCodecs = true;

        string repoRoot = ResolveRepoRoot();
        string diffDir = Path.Combine(repoRoot, "artifacts", "fidelity-diffs");
        string reportJsonPath = Path.Combine(repoRoot, "artifacts", "benchmarks", "fidelity-report.json");
        var exporter = new VisualDiffExporter(diffDir);
        var fidelityCases = new List<FidelityCaseReport>(20);
        var conformanceSuites = new List<ConformanceSuiteReport>(8);
        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var hwOpt = new CodecOptions(HardwareCodecMode.HardwareOnly);

        FidelityEnvironment env = FidelityReportWriter.CaptureEnvironment();
        Console.WriteLine($"=== Strict Cross-Target, Perceptual (SSIM/CIEDE2000) & Public Standards Fidelity Verification (vs SkiaSharp {env.SkiaSharpVersion}) ===");
        Console.WriteLine();

        // 19 original visual/perceptual hard gates + OpenXPS + Lottie + AffinePattern + DropShadow512 = 22 fidelity cases
        fidelityCases.Add(VerifyCanvasHd1280x720(exporter));
        fidelityCases.Add(VerifyCanvasOdd643x477Transparent(exporter));
        fidelityCases.Add(VerifyImagePatternScaledRotated(exporter));
        fidelityCases.Add(VerifyPixelConvertFhd());
        fidelityCases.Add(VerifyPathOpsSet("PathOps_UnequalCircles", CrossTargetDataFactory.CreateUnequalOffAxisCircles(), allFive: true));
        fidelityCases.Add(VerifyPathOpsSet("PathOps_ConcaveStar_ChainOp", CrossTargetDataFactory.CreateConcaveStarAndLShape(), allFive: true));
        fidelityCases.Add(VerifyPathOpsSet("PathOps_CubicBlobs_ChainOp", CrossTargetDataFactory.CreateCubicBezierBlobs(), allFive: false));
        fidelityCases.Add(VerifyBlurOpaqueOdd(exporter));
        fidelityCases.Add(VerifyBlur512Sigma4(exporter));
        fidelityCases.Add(VerifyBlurAnisoAlphaOdd(exporter));
        fidelityCases.Add(VerifyDropShadow512Translucent(exporter));
        fidelityCases.Add(VerifyResizeDownscale1080pTo360p(exporter));
        fidelityCases.Add(VerifyResizeOddUpscaleMitchell(exporter));
        fidelityCases.Add(VerifyLosslessPngAndVp8lOddAlpha(in swOpt));
        fidelityCases.Add(VerifyWebpLossyOddAndFhd(in swOpt, exporter));
        fidelityCases.Add(VerifyJpegFhdQ80(in swOpt, in hwOpt, exporter));
        fidelityCases.Add(VerifyGifOdd417x313(in swOpt));
        fidelityCases.Add(VerifyMultiScriptTypography(exporter));
        fidelityCases.Add(VerifyPdfExternalRender(exporter));
        fidelityCases.Add(VerifySvgExternalRender(exporter));
        fidelityCases.Add(DocumentAndLottieFidelityVerifier.VerifyXpsOpcStructure());
        fidelityCases.Add(DocumentAndLottieFidelityVerifier.VerifyLottieFidelityAnd3D(exporter));

        // 8 public standards conformance suites (JPEG, WebP, PNG/APNG, AVIF, AV1 Inter, HEVC/HEIF, JXL, DNG)
        conformanceSuites.Add(ConformanceFidelityVerifier.VerifyJpegOfficialSuite(exporter));
        conformanceSuites.Add(ConformanceFidelityVerifier.VerifyWebpOfficialSuite(exporter));
        conformanceSuites.Add(ConformanceFidelityVerifier.VerifyPngStandardSuite(exporter));
        conformanceSuites.Add(NextGenConformanceVerifier.VerifyAvifOfficialSuite(exporter));
        conformanceSuites.Add(NextGenConformanceVerifier.VerifyAv1InterVideoSuite());
        conformanceSuites.Add(NextGenConformanceVerifier.VerifyHevcOfficialSuite(exporter));
        conformanceSuites.Add(NextGenConformanceVerifier.VerifyJxlOfficialSuite(exporter));
        conformanceSuites.Add(NextGenConformanceVerifier.VerifyDngConformanceSuite(exporter));

        string indexPath = exporter.WriteIndexHtml();
        string writtenJson = FidelityReportWriter.WriteJson(reportJsonPath, fidelityCases, conformanceSuites);

        int fails = 0;
        Console.WriteLine($"{"Case",-44} | {"Target",-20} | {"Status",-6} | Metrics");
        Console.WriteLine(new string('-', 160));
        foreach (FidelityCaseReport r in fidelityCases)
        {
            Console.WriteLine($"{r.Name,-44} | {r.Target,-20} | {r.Status,-6} | {r.Metrics}");
            if (r.Status != "PASS") fails++;
        }
        Console.WriteLine(new string('-', 160));
        Console.WriteLine($"{"Conformance Suite",-44} | {"Vectors",-20} | {"Status",-6} | Metrics");
        Console.WriteLine(new string('-', 160));
        foreach (ConformanceSuiteReport s in conformanceSuites)
        {
            string vecTag = $"{s.VectorsPassed}/{s.VectorsTotal} vectors";
            Console.WriteLine($"{s.Name,-44} | {vecTag,-20} | {s.Status,-6} | {s.Metrics}");
            if (s.Status != "PASS") fails++;
        }
        Console.WriteLine(new string('-', 160));
        int totalChecks = fidelityCases.Count + conformanceSuites.Count;
        Console.WriteLine($"Summary: {totalChecks - fails}/{totalChecks} PASS ({fidelityCases.Count} fidelity gates, {conformanceSuites.Count} conformance suites), {fails} FAIL");
        Console.WriteLine($"Visual diff gallery: {indexPath}");
        Console.WriteLine($"Fidelity JSON report: {writtenJson}");
        return fails == 0 ? 0 : 1;
    }

    private static FidelityCaseReport VerifyCanvasHd1280x720(VisualDiffExporter exporter)
    {
        HdMixedSceneData data = CrossTargetDataFactory.CreateHdMixedSceneData();
        const int w = HdMixedSceneData.Width, h = HdMixedSceneData.Height;

        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        RenderHdSceneSkia(skSurf.Canvas, data);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);

        using var moSw = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas c = moSw.BeginFrame()) RenderHdSceneMorion(c, data);
        byte[] moSwPx = new byte[w * h * 4];
        moSw.TryCopyRgba(moSwPx);
        PerceptualDiffStats sw = PerceptualQualityMetrics.Compute(skPx, true, moSwPx, w, h, hasAlpha: true);

        bool swOk = sw.PsnrDb >= 40.0 && sw.Ssim >= 0.990 && sw.MeanDeltaE2000 <= 0.6 && sw.Mae <= 1.0;
        bool hwOk = false;
        string hwNote = "D2D1=FALLBACK(SW)";
        using var moHw = GraphicsSurface.CreateHardware(w, h);
        using (FrameCanvas c = moHw.BeginFrame()) RenderHdSceneMorion(c, data);
        if (moHw.LastStats.UsedGpu)
        {
            byte[] moHwPx = new byte[w * h * 4];
            moHw.TryCopyRgba(moHwPx);
            PerceptualDiffStats hw = PerceptualQualityMetrics.Compute(skPx, true, moHwPx, w, h, hasAlpha: true);
            hwOk = hw.PsnrDb >= 40.0 && hw.Ssim >= 0.990 && hw.MeanDeltaE2000 <= 0.6 && hw.Mae <= 1.0;
            hwNote = string.Create(CultureInfo.InvariantCulture,
                $"D2D1 PSNR={FmtPsnr(hw.PsnrDb)} SSIM={hw.Ssim:F4} dE={hw.MeanDeltaE2000:F3}");
        }
        else if (moHw.BackendName.StartsWith("Software", StringComparison.OrdinalIgnoreCase))
        {
            hwOk = true;
            hwNote = "HW=N/A(Software)";
        }

        string status = (swOk && hwOk) ? "PASS" : "FAIL";
        exporter.ExportTriptych("canvas_hd_mixed_sw", "Canvas_HD1280x720_MixedScene (SW)", skPx, true, moSwPx, w, h, true, sw, status);
        return FidelityReportWriter.CreatePerceptualCase(
            "Canvas_HD1280x720_MixedScene", "rendering", "1280x720 SW+D2D1", status,
            $"SW {FmtPerceptual(sw)} | {hwNote}", in sw);
    }

    private static FidelityCaseReport VerifyCanvasOdd643x477Transparent(VisualDiffExporter exporter)
    {
        OddTransparentSceneData data = CrossTargetDataFactory.CreateOddTransparentSceneData();
        const int w = OddTransparentSceneData.Width, h = OddTransparentSceneData.Height;

        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        RenderOddTransparentSkia(skSurf.Canvas, data);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);

        using var moSw = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas c = moSw.BeginFrame()) RenderOddTransparentMorion(c, data);
        byte[] moPx = new byte[w * h * 4];
        moSw.TryCopyRgba(moPx);

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, moPx, w, h, hasAlpha: true);
        string status = (st.PsnrDb >= 35.0 && st.Ssim >= 0.980 && st.MeanDeltaE2000 <= 0.8 && st.WithinTol3Pct >= 94.0) ? "PASS" : "FAIL";
        exporter.ExportTriptych("canvas_odd_transparent", "Canvas_Odd643x477_Transparent", skPx, true, moPx, w, h, true, st, status);
        return FidelityReportWriter.CreatePerceptualCase(
            "Canvas_Odd643x477_Transparent", "rendering", "643x477 Alpha SW", status,
            $"Premul {FmtPerceptual(st)}", in st);
    }

    private static FidelityCaseReport VerifyPixelConvertFhd()
    {
        const int w = 1920, h = 1080;
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(w, h, translucent: false);
        Pixmap moSrc = Pixmap.FromRgbaImage(src);
        Pixmap moBgra = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.Bgra8888, AlphaType.Opaque));
        Pixmap mo565 = Pixmap.Allocate(new PixmapInfo(w, h, PixelFormat.Rgb565, AlphaType.Opaque));
        PixelConverter.Convert(moSrc, moBgra);
        PixelConverter.Convert(moSrc, mo565);

        using SKBitmap skSrc = CrossTargetDataFactory.CreateSkBitmap(src, SKAlphaType.Opaque);
        using var skBgra = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var sk565 = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgb565, SKAlphaType.Opaque));
        skSrc.PeekPixels().ReadPixels(skBgra.Info, skBgra.GetPixels(), skBgra.RowBytes, 0, 0);
        skSrc.PeekPixels().ReadPixels(sk565.Info, sk565.GetPixels(), sk565.RowBytes, 0, 0);

        byte[] skBgraBytes = new byte[w * h * 4];
        Marshal.Copy(skBgra.GetPixels(), skBgraBytes, 0, skBgraBytes.Length);
        ReadOnlySpan<byte> moBgraBytes = moBgra.ReadOnlySpan;
        long bgraMismatch = 0;
        for (int i = 0; i < skBgraBytes.Length; i++) if (skBgraBytes[i] != moBgraBytes[i]) bgraMismatch++;

        byte[] sk565Bytes = new byte[w * h * 2];
        Marshal.Copy(sk565.GetPixels(), sk565Bytes, 0, sk565Bytes.Length);
        ReadOnlySpan<byte> mo565Bytes = mo565.ReadOnlySpan;
        int totalPx = w * h;
        int exact565 = 0;
        int maxChDiff = 0;
        for (int i = 0; i < totalPx * 2; i += 2)
        {
            ushort a = (ushort)(sk565Bytes[i] | (sk565Bytes[i + 1] << 8));
            ushort b = (ushort)(mo565Bytes[i] | (mo565Bytes[i + 1] << 8));
            if (a == b) exact565++;
            int dr = Math.Abs(((a >> 11) & 0x1F) - ((b >> 11) & 0x1F));
            int dg = Math.Abs(((a >> 5) & 0x3F) - ((b >> 5) & 0x3F));
            int db = Math.Abs((a & 0x1F) - (b & 0x1F));
            maxChDiff = Math.Max(maxChDiff, Math.Max(dr, Math.Max(dg, db)));
        }

        double exactPct = (exact565 * 100.0) / totalPx;
        string status = (bgraMismatch == 0 && maxChDiff <= 1 && exactPct >= 99.0) ? "PASS" : "FAIL";
        return new FidelityCaseReport("PixelConvert_FHD1920x1080_BgraAnd565", "rendering", "1920x1080 BGRA+565", status,
            string.Create(CultureInfo.InvariantCulture, $"BGRA diffBytes={bgraMismatch} | RGB565 exact={exactPct:F2}% maxBitDiff={maxChDiff}"),
            null, null, null);
    }

    private static FidelityCaseReport VerifyPathOpsSet(string name, (VectorPath MoA, VectorPath MoB, SKPath SkA, SKPath SkB) pair, bool allFive)
    {
        using SKPath skA = pair.SkA;
        using SKPath skB = pair.SkB;
        (PathOp Mo, SKPathOp Sk, string Label)[] ops = allFive
            ? [(PathOp.Union, SKPathOp.Union, "U"), (PathOp.Intersect, SKPathOp.Intersect, "I"),
               (PathOp.Difference, SKPathOp.Difference, "D"), (PathOp.ReverseDifference, SKPathOp.ReverseDifference, "RD"),
               (PathOp.Xor, SKPathOp.Xor, "X")]
            : [(PathOp.Union, SKPathOp.Union, "U"), (PathOp.Intersect, SKPathOp.Intersect, "I"), (PathOp.Xor, SKPathOp.Xor, "X")];

        double minIou = 100.0, minGrid = 100.0;
        var sb = new StringBuilder();
        foreach ((PathOp moOp, SKPathOp skOp, string label) in ops)
        {
            VectorPath moRes = PathOps.Op(pair.MoA, pair.MoB, moOp);
            using SKPath? skRes = skA.Op(skB, skOp);
            if (skRes is null) return new FidelityCaseReport(name, "vectors", "256x256 Mask+Grid", "FAIL", $"Skia returned null for {label}", null, null, null);
            PathOpCompareStats st = CrossTargetDataFactory.ComparePathOpRasterAndGrid(moRes, skRes);
            minIou = Math.Min(minIou, st.MaskIouPct);
            minGrid = Math.Min(minGrid, st.GridAgreePct);
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(CultureInfo.InvariantCulture, $"{label}:IoU={st.MaskIouPct:F2}%/G={st.GridAgreePct:F2}%(p={st.MorionPoints}/{st.SkiaPoints})");
        }
        string status = (minIou >= 99.0 && minGrid >= 100.0) ? "PASS" : "FAIL";
        return new FidelityCaseReport(name, "vectors", "256x256 Mask+Grid", status, sb.ToString(), null, null, null);
    }

    private static FidelityCaseReport VerifyBlurOpaqueOdd(VisualDiffExporter exporter)
    {
        const int w = 777, h = 533;
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(w, h, translucent: false);
        RgbaImage mo = ImageFilter.CreateBlur(6f, 6f, TileMode.Clamp).Process(src);

        using SKBitmap skSrc = CrossTargetDataFactory.CreateSkBitmap(src, SKAlphaType.Opaque);
        using SKImage skImg = SKImage.FromBitmap(skSrc);
        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(6f, 6f, SKShaderTileMode.Clamp) };
        skSurf.Canvas.Clear(SKColors.Transparent);
        skSurf.Canvas.DrawImage(skImg, 0f, 0f, SKSamplingOptions.Default, paint);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, mo.RgbaPixels, w, h, hasAlpha: false);
        string status = (st.PsnrDb >= 45.0 && st.Ssim >= 0.990 && st.MeanDeltaE2000 <= 0.8 && st.MaxDiff <= 10) ? "PASS" : "FAIL";
        exporter.ExportTriptych("blur_odd_opaque", "Blur_Odd777x533_Sigma6_Opaque", skPx, true, mo.RgbaPixels, w, h, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Blur_Odd777x533_Sigma6_Opaque", "filters", "777x533 Opaque", status, FmtPerceptual(st), in st);
    }

    private static FidelityCaseReport VerifyBlur512Sigma4(VisualDiffExporter exporter)
    {
        const int w = 512, h = 512;
        RgbaImage src = BenchmarkDataFactory.CreateRichTestImage(w, h);
        ImageFilter filter = ImageFilter.CreateBlur(4f, 4f, TileMode.Clamp);
        RgbaImage mo = filter.Process(src);
        byte[] intoBuf = new byte[w * h * 4];
        bool okInto = filter.TryProcessInto(src, intoBuf, out bool hasAlpha) && !hasAlpha &&
                      intoBuf.AsSpan().SequenceEqual(mo.RgbaPixels);

        using SKBitmap skSrc = BenchmarkDataFactory.CreateSkBitmapFromRgba(src);
        using SKImage skImg = SKImage.FromBitmap(skSrc);
        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(4f, 4f, SKShaderTileMode.Clamp) };
        skSurf.Canvas.Clear(SKColors.Transparent);
        skSurf.Canvas.DrawImage(skImg, 0f, 0f, SKSamplingOptions.Default, paint);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, mo.RgbaPixels, w, h, hasAlpha: false);
        string status = (okInto && st.PsnrDb >= 45.0 && st.Ssim >= 0.997 && st.MeanDeltaE2000 <= 0.5) ? "PASS" : "FAIL";
        exporter.ExportTriptych("blur_512_sigma4", "Blur_512x512_Sigma4_Opaque", skPx, true, mo.RgbaPixels, w, h, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Blur_512x512_Sigma4_Opaque", "filters", "512x512 Opaque", status,
            $"IntoExact={okInto} | {FmtPerceptual(st)}", in st);
    }

    private static FidelityCaseReport VerifyBlurAnisoAlphaOdd(VisualDiffExporter exporter)
    {
        const int w = 513, h = 389;
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(w, h, translucent: true);
        RgbaImage mo = ImageFilter.CreateBlur(8f, 2f, TileMode.Clamp).Process(src);

        using SKBitmap skSrc = CrossTargetDataFactory.CreateSkBitmap(src, SKAlphaType.Unpremul);
        using SKImage skImg = SKImage.FromBitmap(skSrc);
        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(8f, 2f, SKShaderTileMode.Clamp) };
        skSurf.Canvas.Clear(SKColors.Transparent);
        skSurf.Canvas.DrawImage(skImg, 0f, 0f, SKSamplingOptions.Default, paint);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, mo.RgbaPixels, w, h, hasAlpha: true);
        string status = (st.PsnrDb >= 43.0 && st.Ssim >= 0.985 && st.MeanDeltaE2000 <= 1.0 && st.MaxDiff <= 10) ? "PASS" : "FAIL";
        exporter.ExportTriptych("blur_odd_aniso_alpha", "Blur_Odd513x389_Aniso8x2_Alpha", skPx, true, mo.RgbaPixels, w, h, true, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Blur_Odd513x389_Aniso8x2_Alpha", "filters", "513x389 Alpha", status, $"Premul {FmtPerceptual(st)}", in st);
    }

    private static FidelityCaseReport VerifyImagePatternScaledRotated(VisualDiffExporter exporter)
    {
        const int w = 800, h = 600;
        RgbaImage tile = BenchmarkDataFactory.CreateRichTestImage(64, 64);
        Transform2D moScale = Transform2D.CreateScale(1.35f, 1.35f);
        Transform2D moRot = Transform2D.CreateRotationDegrees(18f);
        Transform2D moXf = Transform2D.Multiply(in moScale, in moRot);

        var path = new VectorPath();
        path.AddRect(new RectF(0f, 0f, w, h));
        var paint = new Paint
        {
            Shader = Shader.CreateImage(tile, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, moXf),
            Antialias = false
        };
        using var moSw = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas c = moSw.BeginFrame())
        {
            c.DrawPath(path, paint);
        }
        byte[] moPx = new byte[w * h * 4];
        moSw.TryCopyRgba(moPx);

        using SKBitmap skTileBmp = BenchmarkDataFactory.CreateSkBitmapFromRgba(tile);
        using SKImage skTileImg = SKImage.FromBitmap(skTileBmp);
        SKMatrix skXf = SKMatrix.CreateScale(1.35f, 1.35f).PostConcat(SKMatrix.CreateRotationDegrees(18f));
        using SKShader skShader = skTileImg.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Linear), skXf);
        using var skPaint = new SKPaint { Style = SKPaintStyle.Fill, Shader = skShader, IsAntialias = false };
        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        skSurf.Canvas.Clear(SKColors.Transparent);
        skSurf.Canvas.DrawRect(0f, 0f, w, h, skPaint);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, moPx, w, h, hasAlpha: false);
        string status = (st.PsnrDb >= 45.0 && st.Ssim >= 0.995 && st.MeanDeltaE2000 <= 0.5) ? "PASS" : "FAIL";
        exporter.ExportTriptych("image_pattern_scaled_rotated", "ImagePattern_ScaledRotated_800x600", skPx, true, moPx, w, h, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("ImagePattern_ScaledRotated_800x600", "rendering", "800x600 SW", status, FmtPerceptual(st), in st);
    }

    private static FidelityCaseReport VerifyDropShadow512Translucent(VisualDiffExporter exporter)
    {
        const int size = 512;
        RgbaImage baseImg = BenchmarkDataFactory.CreateRichTestImage(size, size);
        byte[] shadowSrcBytes = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                bool inside = x >= 64 && x < size - 64 && y >= 64 && y < size - 64;
                if (!inside) continue;
                float dx = x - (size * 0.5f);
                float dy = y - (size * 0.5f);
                if (MathF.Abs(dx) > 156f && MathF.Abs(dy) > 156f)
                {
                    float cx = MathF.Abs(dx) - 156f;
                    float cy = MathF.Abs(dy) - 156f;
                    if ((cx * cx) + (cy * cy) > 36f * 36f) continue;
                }
                int o = ((y * size) + x) * 4;
                shadowSrcBytes[o] = baseImg.RgbaPixels[o];
                shadowSrcBytes[o + 1] = baseImg.RgbaPixels[o + 1];
                shadowSrcBytes[o + 2] = baseImg.RgbaPixels[o + 2];
                shadowSrcBytes[o + 3] = 255;
            }
        }
        var moSrc = new RgbaImage(size, size, shadowSrcBytes, hasNonOpaqueAlpha: true);
        ImageFilter filter = ImageFilter.CreateDropShadow(6f, 6f, 4f, 4f, Color.Rgba(0, 0, 0, 180));
        RgbaImage mo = filter.Process(moSrc);
        byte[] intoBuf = new byte[size * size * 4];
        bool okInto = filter.TryProcessInto(moSrc, intoBuf, out bool hasAlpha) && hasAlpha &&
                      intoBuf.AsSpan().SequenceEqual(mo.RgbaPixels);

        using var skSrc = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(shadowSrcBytes, 0, skSrc.GetPixels(), shadowSrcBytes.Length);
        using SKImage skImg = SKImage.FromBitmap(skSrc);
        using var skSurf = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var skPaint = new SKPaint { ImageFilter = SKImageFilter.CreateDropShadow(6f, 6f, 4f, 4f, new SKColor(0, 0, 0, 180)) };
        skSurf.Canvas.Clear(SKColors.Transparent);
        skSurf.Canvas.DrawImage(skImg, 0f, 0f, SKSamplingOptions.Default, skPaint);
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, size, size);

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, mo.RgbaPixels, size, size, hasAlpha: true);
        string status = (okInto && st.PsnrDb >= 45.0 && st.Ssim >= 0.995 && st.MeanDeltaE2000 <= 0.5) ? "PASS" : "FAIL";
        exporter.ExportTriptych("drop_shadow_512_translucent", "DropShadow_512x512_Translucent", skPx, true, mo.RgbaPixels, size, size, true, st, status);
        return FidelityReportWriter.CreatePerceptualCase("DropShadow_512x512_Translucent", "filters", "512x512 Alpha", status,
            $"IntoExact={okInto} | Premul {FmtPerceptual(st)}", in st);
    }

    private static FidelityCaseReport VerifyResizeDownscale1080pTo360p(VisualDiffExporter exporter)
    {
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(1920, 1080, translucent: false);
        RgbaImage mo = ImageResizer.ResizeBilinear(src, 640, 360);
        using SKBitmap skSrc = CrossTargetDataFactory.CreateSkBitmap(src, SKAlphaType.Opaque);
        using var skDst = new SKBitmap(new SKImageInfo(640, 360, SKColorType.Rgba8888, SKAlphaType.Opaque));
        skSrc.ScalePixels(skDst, new SKSamplingOptions(SKFilterMode.Linear));
        byte[] skPx = CrossTargetDataFactory.ReadSkBitmapRgba(skDst, SKAlphaType.Opaque);
        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, false, mo.RgbaPixels, 640, 360, hasAlpha: false);
        string status = (st.PsnrDb >= 60.0 && st.Ssim >= 0.9999 && st.MaxDiff <= 1) ? "PASS" : "FAIL";
        exporter.ExportTriptych("resize_downscale", "Resize_Downscale_1080p_To_360p", skPx, false, mo.RgbaPixels, 640, 360, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Resize_Downscale_1080p_To_360p", "filters", "640x360 Bilinear", status, FmtPerceptual(st), in st);
    }

    private static FidelityCaseReport VerifyResizeOddUpscaleMitchell(VisualDiffExporter exporter)
    {
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(333, 257, translucent: false);
        RgbaImage mo = ImageResizer.Resize(src, 997, 773, SamplingOptions.Mitchell);
        using SKBitmap skSrc = CrossTargetDataFactory.CreateSkBitmap(src, SKAlphaType.Opaque);
        using var skDst = new SKBitmap(new SKImageInfo(997, 773, SKColorType.Rgba8888, SKAlphaType.Opaque));
        skSrc.ScalePixels(skDst, new SKSamplingOptions(SKCubicResampler.Mitchell));
        byte[] skPx = CrossTargetDataFactory.ReadSkBitmapRgba(skDst, SKAlphaType.Opaque);
        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, false, mo.RgbaPixels, 997, 773, hasAlpha: false);
        string status = (st.PsnrDb >= 60.0 && st.Ssim >= 0.9999 && st.MaxDiff <= 2) ? "PASS" : "FAIL";
        exporter.ExportTriptych("resize_odd_mitchell", "Resize_OddUpscale_333_To_997_Mitchell", skPx, false, mo.RgbaPixels, 997, 773, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Resize_OddUpscale_333_To_997_Mitchell", "filters", "997x773 Mitchell", status, FmtPerceptual(st), in st);
    }

    private static FidelityCaseReport VerifyLosslessPngAndVp8lOddAlpha(in CodecOptions swOpt)
    {
        const int w = 643, h = 477;
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(w, h, translucent: true);
        using SKBitmap skBmp = CrossTargetDataFactory.CreateSkBitmap(src, SKAlphaType.Unpremul);
        using SKPixmap skPix = skBmp.PeekPixels();
        using SKData pngData = skPix.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("Skia PNG encode failed.");
        using SKData vp8lData = skPix.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75f)) ?? throw new InvalidOperationException("Skia VP8L encode failed.");

        byte[] skPng = pngData.ToArray();
        byte[] skVp8l = vp8lData.ToArray();
        byte[] moPng = ImageCodec.EncodePng(src.Pixels, w, h);
        byte[] moVp8l = WebPEncoder.EncodeLossless(src.Pixels, w, h);

        bool pngDecOk = ImageCodec.TryDecode(skPng, in swOpt, out RgbaImage? moFromSkPng, out _, out string? e1);
        bool vp8lDecOk = ImageCodec.TryDecode(skVp8l, in swOpt, out RgbaImage? moFromSkVp8l, out _, out string? e2);
        if (!pngDecOk || !vp8lDecOk)
            return new FidelityCaseReport("Codec_Lossless_Png_Vp8l_OddAlpha", "codecs", "643x477 Alpha", "FAIL", $"Decode fail png={e1} vp8l={e2}", null, null, null);

        using SKBitmap skFromMoPng = SKBitmap.Decode(moPng, new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using SKBitmap skFromMoVp8l = SKBitmap.Decode(moVp8l, new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));

        PixelDiffStats dPngMo = CrossTargetDataFactory.ComputePremulRgbaDiff(src.RgbaPixels, false, moFromSkPng!.RgbaPixels, w, h);
        PixelDiffStats dVp8lMo = CrossTargetDataFactory.ComputePremulRgbaDiff(src.RgbaPixels, false, moFromSkVp8l!.RgbaPixels, w, h);
        PixelDiffStats dPngSk = CrossTargetDataFactory.ComputePremulRgbaDiff(CrossTargetDataFactory.ReadSkBitmapRgba(skFromMoPng, SKAlphaType.Unpremul), false, src.RgbaPixels, w, h);
        PixelDiffStats dVp8lSk = CrossTargetDataFactory.ComputePremulRgbaDiff(CrossTargetDataFactory.ReadSkBitmapRgba(skFromMoVp8l, SKAlphaType.Unpremul), false, src.RgbaPixels, w, h);

        long totalMismatch = dPngMo.ExactMismatchBytes + dVp8lMo.ExactMismatchBytes + dPngSk.ExactMismatchBytes + dVp8lSk.ExactMismatchBytes;
        return new FidelityCaseReport("Codec_Lossless_Png_Vp8l_OddAlpha", "codecs", "643x477 Alpha", totalMismatch == 0 ? "PASS" : "FAIL",
            $"Sk->Mo PNG:{dPngMo.ExactMismatchBytes}B VP8L:{dVp8lMo.ExactMismatchBytes}B | Mo->Sk PNG:{dPngSk.ExactMismatchBytes}B VP8L:{dVp8lSk.ExactMismatchBytes}B",
            PsnrDb: null,
            Ssim: totalMismatch == 0 ? 1.0 : null,
            MeanDeltaE2000: totalMismatch == 0 ? 0.0 : null);
    }

    private static FidelityCaseReport VerifyWebpLossyOddAndFhd(in CodecOptions swOpt, VisualDiffExporter exporter)
    {
        RgbaImage oddSrc = CrossTargetDataFactory.CreatePhotographicCheckerScene(643, 477, translucent: false);
        RgbaImage fhdSrc = CrossTargetDataFactory.CreatePhotographicCheckerScene(1920, 1080, translucent: false);
        using SKBitmap skOdd = CrossTargetDataFactory.CreateSkBitmap(oddSrc, SKAlphaType.Opaque);
        using SKBitmap skFhd = CrossTargetDataFactory.CreateSkBitmap(fhdSrc, SKAlphaType.Opaque);
        using SKData oddData = skOdd.Encode(SKEncodedImageFormat.Webp, 55);
        using SKData fhdData = skFhd.Encode(SKEncodedImageFormat.Webp, 80);

        byte[] oddBytes = oddData.ToArray();
        byte[] fhdBytes = fhdData.ToArray();
        using SKBitmap skOddDec = SKBitmap.Decode(oddBytes);
        using SKBitmap skFhdDec = SKBitmap.Decode(fhdBytes);
        bool okOdd = ImageCodec.TryDecode(oddBytes, in swOpt, out RgbaImage? moOddDec, out _, out string? e1);
        bool okFhd = ImageCodec.TryDecode(fhdBytes, in swOpt, out RgbaImage? moFhdDec, out _, out string? e2);
        if (!okOdd || !okFhd)
            return new FidelityCaseReport("Codec_WebP_Lossy_OddQ55_FhdQ80", "codecs", "643x477 + 1080p", "FAIL", $"Decode fail odd={e1} fhd={e2}", null, null, null);

        byte[] skOddPx = CrossTargetDataFactory.ReadSkBitmapRgba(skOddDec, SKAlphaType.Opaque);
        byte[] skFhdPx = CrossTargetDataFactory.ReadSkBitmapRgba(skFhdDec, SKAlphaType.Opaque);
        PerceptualDiffStats sOdd = PerceptualQualityMetrics.Compute(skOddPx, false, moOddDec!.RgbaPixels, 643, 477, hasAlpha: false);
        PerceptualDiffStats sFhd = PerceptualQualityMetrics.Compute(skFhdPx, false, moFhdDec!.RgbaPixels, 1920, 1080, hasAlpha: false);
        bool ok = sOdd.PsnrDb >= 44.0 && sOdd.Ssim >= 0.995 && sOdd.MeanDeltaE2000 <= 0.5 &&
                  sFhd.PsnrDb >= 50.0 && sFhd.Ssim >= 0.995 && sFhd.MeanDeltaE2000 <= 0.5;
        string status = ok ? "PASS" : "FAIL";
        exporter.ExportTriptych("webp_odd_q55", "Codec_WebP_Odd643x477_Q55", skOddPx, false, moOddDec.RgbaPixels, 643, 477, false, sOdd, status);
        return new FidelityCaseReport("Codec_WebP_Lossy_OddQ55_FhdQ80", "codecs", "643x477 + 1080p", status,
            $"OddQ55 {FmtPerceptualShort(sOdd)} | FhdQ80 {FmtPerceptualShort(sFhd)}",
            FidelityReportWriter.FiniteOrNull(Math.Min(sOdd.PsnrDb, sFhd.PsnrDb), 2),
            FidelityReportWriter.FiniteOrNull(Math.Min(sOdd.Ssim, sFhd.Ssim), 5),
            FidelityReportWriter.FiniteOrNull(Math.Max(sOdd.MeanDeltaE2000, sFhd.MeanDeltaE2000), 4));
    }

    private static FidelityCaseReport VerifyJpegFhdQ80(in CodecOptions swOpt, in CodecOptions hwOpt, VisualDiffExporter exporter)
    {
        RgbaImage fhdSrc = CrossTargetDataFactory.CreatePhotographicCheckerScene(1920, 1080, translucent: false);
        using SKBitmap skFhd = CrossTargetDataFactory.CreateSkBitmap(fhdSrc, SKAlphaType.Opaque);
        using SKData fhdData = skFhd.Encode(SKEncodedImageFormat.Jpeg, 80);
        byte[] fhdBytes = fhdData.ToArray();
        using SKBitmap skFhdDec = SKBitmap.Decode(fhdBytes);
        byte[] skRef = CrossTargetDataFactory.ReadSkBitmapRgba(skFhdDec, SKAlphaType.Opaque);

        bool okSw = ImageCodec.TryDecode(fhdBytes, in swOpt, out RgbaImage? moSw, out _, out string? e1);
        bool okHw = ImageCodec.TryDecode(fhdBytes, in hwOpt, out RgbaImage? moHw, out _, out string? e2);
        byte[] moEnc = ImageCodec.EncodeJpeg(fhdSrc.Pixels, 1920, 1080, 80);
        using SKBitmap skFromMo = SKBitmap.Decode(moEnc);
        if (!okSw || !okHw)
            return new FidelityCaseReport("Codec_Jpeg_FHD1080p_Q80", "codecs", "1920x1080 SW+WIC", "FAIL", $"Decode fail sw={e1} hw={e2}", null, null, null);

        PerceptualDiffStats dSw = PerceptualQualityMetrics.Compute(skRef, false, moSw!.RgbaPixels, 1920, 1080, hasAlpha: false);
        PerceptualDiffStats dHw = PerceptualQualityMetrics.Compute(skRef, false, moHw!.RgbaPixels, 1920, 1080, hasAlpha: false);
        PerceptualDiffStats dEnc = PerceptualQualityMetrics.Compute(fhdSrc.RgbaPixels, false, CrossTargetDataFactory.ReadSkBitmapRgba(skFromMo, SKAlphaType.Opaque), 1920, 1080, hasAlpha: false);
        bool ok = dSw.PsnrDb >= 40.0 && dSw.Ssim >= 0.990 && dSw.MeanDeltaE2000 <= 0.6 && dHw.PsnrDb >= 55.0 && dEnc.PsnrDb >= 42.0;
        string status = ok ? "PASS" : "FAIL";
        exporter.ExportTriptych("jpeg_fhd_sw", "Codec_Jpeg_FHD1080p_Q80 (SW)", skRef, false, moSw.RgbaPixels, 1920, 1080, false, dSw, status);
        return FidelityReportWriter.CreatePerceptualCase("Codec_Jpeg_FHD1080p_Q80", "codecs", "1920x1080 SW+WIC", status,
            $"Sk->SW {FmtPerceptualShort(dSw)} | Sk->WIC={FmtPsnr(dHw.PsnrDb)} | MoEnc->Sk={FmtPsnr(dEnc.PsnrDb)}", in dSw);
    }

    private static FidelityCaseReport VerifyGifOdd417x313(in CodecOptions swOpt)
    {
        RgbaImage src = CrossTargetDataFactory.CreatePhotographicCheckerScene(417, 313, translucent: false);
        byte[] gif = GifEncoder.Encode(src.Pixels, 417, 313);
        using SKBitmap skDec = SKBitmap.Decode(gif);
        bool ok = ImageCodec.TryDecode(gif, in swOpt, out RgbaImage? moDec, out _, out string? err);
        if (!ok) return new FidelityCaseReport("Codec_Gif_Odd417x313", "codecs", "417x313 SW", "FAIL", $"Decode fail: {err}", null, null, null);
        PixelDiffStats st = CrossTargetDataFactory.ComputeRawByteDiff(CrossTargetDataFactory.ReadSkBitmapRgba(skDec, SKAlphaType.Opaque), moDec!.RgbaPixels);
        return new FidelityCaseReport("Codec_Gif_Odd417x313", "codecs", "417x313 SW", st.ExactMismatchBytes == 0 ? "PASS" : "FAIL",
            $"diffBytes={st.ExactMismatchBytes} PSNR={FmtPsnr(st.PsnrDb)} Max={st.MaxDiff}",
            FidelityReportWriter.FiniteOrNull(st.PsnrDb, 2),
            st.ExactMismatchBytes == 0 ? 1.0 : null,
            st.ExactMismatchBytes == 0 ? 0.0 : null);
    }

    private static FidelityCaseReport VerifyMultiScriptTypography(VisualDiffExporter exporter)
    {
        MultiScriptTextSample[] samples = CrossTargetDataFactory.CreateMultiScriptTextSamples();
        var sb = new StringBuilder();
        double maxPct = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            MultiScriptTextSample s = samples[i];
            float skW = s.SkFont.MeasureText(s.Text);
            TextStyle moStyle = s.MorionStyle;
            float moW = TextLayoutEngine.MeasureText(s.Text, in moStyle).Width;
            double pct = skW > 0f ? Math.Abs(moW - skW) * 100.0 / skW : 0.0;
            maxPct = Math.Max(maxPct, pct);
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(CultureInfo.InvariantCulture, $"{s.FontFamily.Split(' ')[0]}:{moW:F1}/{skW:F1}({pct:F1}%)");
        }

        const int w = 640, h = 220;
        using var skSurf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        skSurf.Canvas.Clear(SKColors.Black);
        using var skPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var moSurf = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas c = moSurf.BeginFrame())
        {
            c.Clear(Color.Black);
            for (int i = 0; i < samples.Length; i++)
            {
                float y = 20f + (i * 46f);
                TextStyle moStyle = samples[i].MorionStyle;
                float fs = samples[i].FontSize;
                float lh = fs * 1.3f;
                float bh = Math.Max(fs * 1.4f, 16f);
                float baselineY = y + ((bh - lh) * 0.5f) + MathF.Round(MathF.Max(1f, lh) * 0.78f);
                c.DrawText(samples[i].Text, new PointF(16f, y), in moStyle);
                skSurf.Canvas.DrawText(samples[i].Text, 16f, baselineY, SKTextAlign.Left, samples[i].SkFont, skPaint);
            }
        }
        byte[] skPx = CrossTargetDataFactory.ReadSkSurfacePremulRgba(skSurf, w, h);
        byte[] moPx = new byte[w * h * 4];
        moSurf.TryCopyRgba(moPx);
        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skPx, true, moPx, w, h, hasAlpha: false);

        foreach (MultiScriptTextSample s in samples) { s.SkFont.Dispose(); s.SkTypeface.Dispose(); }
        string status = (maxPct <= 1.0 && st.PsnrDb >= 18.0) ? "PASS" : "FAIL";
        exporter.ExportTriptych("typography_multiscript", "Typography_MultiScript_MeasureRender", skPx, true, moPx, w, h, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Typography_MultiScript_MeasureRender", "typography", "4 Fonts + 640x220", status,
            string.Create(CultureInfo.InvariantCulture, $"{sb} | Render PSNR={FmtPsnr(st.PsnrDb)} SSIM={st.Ssim:F4} dE={st.MeanDeltaE2000:F2}"), in st);
    }

    private static FidelityCaseReport VerifyPdfExternalRender(VisualDiffExporter exporter)
    {
        const int w = 1920, h = 1080;
        HdMixedSceneData data = CrossTargetDataFactory.CreateHdMixedSceneData();
        using var skPdfMs = new MemoryStream(16384);
        using (SKDocument doc = SKDocument.CreatePdf(skPdfMs))
        {
            SKCanvas c = doc.BeginPage(w, h);
            RenderFhdDocSkia(c, data);
            doc.EndPage();
            doc.Close();
        }
        using var moPdfMs = new MemoryStream(16384);
        using (var doc = new PdfDocumentWriter(moPdfMs, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas c = doc.BeginPage(w, h)) RenderFhdDocMorion(c, data);
            doc.Close();
        }

        byte[] skPdf = skPdfMs.ToArray();
        byte[] moPdf = moPdfMs.ToArray();
        string moHead = Encoding.ASCII.GetString(moPdf, 0, Math.Min(8, moPdf.Length));
        string moTail = Encoding.ASCII.GetString(moPdf, Math.Max(0, moPdf.Length - 16), Math.Min(16, moPdf.Length));
        bool valid = moHead.StartsWith("%PDF-", StringComparison.Ordinal) && moTail.Contains("%%EOF", StringComparison.Ordinal);
        if (!valid) return new FidelityCaseReport("Document_Pdf_ExternalRender_Ghostscript", "documents", "1920x1080 Ghostscript", "FAIL", "Invalid PDF header/EOF.", null, null, null);

        string? e2 = null;
        if (!ExternalDocumentRenderer.TryRenderPdfViaGhostscript(skPdf, w, h, out byte[] skRgba, out string? e1) ||
            !ExternalDocumentRenderer.TryRenderPdfViaGhostscript(moPdf, w, h, out byte[] moRgba, out e2))
        {
            return new FidelityCaseReport("Document_Pdf_ExternalRender_Ghostscript", "documents", "1920x1080 Ghostscript", "FAIL", $"Render failed: {e1 ?? e2}", null, null, null);
        }

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skRgba, false, moRgba, w, h, hasAlpha: false);
        string status = (st.PsnrDb >= 40.0 && st.Ssim >= 0.990 && st.MeanDeltaE2000 <= 0.5) ? "PASS" : "FAIL";
        exporter.ExportTriptych("document_pdf_ghostscript", "Document_Pdf_ExternalRender_Ghostscript", skRgba, false, moRgba, w, h, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Document_Pdf_ExternalRender_Ghostscript", "documents", "1920x1080 Ghostscript", status,
            $"PDF={moPdf.Length}/{skPdf.Length}B | {FmtPerceptual(st)}", in st);
    }

    private static FidelityCaseReport VerifySvgExternalRender(VisualDiffExporter exporter)
    {
        const int w = 1920, h = 1080;
        HdMixedSceneData data = CrossTargetDataFactory.CreateHdMixedSceneData();
        using var skSvgMs = new MemoryStream(16384);
        using (SKCanvas c = SKSvgCanvas.Create(SKRect.Create(0f, 0f, w, h), skSvgMs))
        {
            RenderFhdDocSkia(c, data);
        }
        using var moSvgMs = new MemoryStream(16384);
        using (var doc = new SvgDocumentWriter(moSvgMs))
        {
            using (FrameCanvas c = doc.BeginPage(w, h)) RenderFhdDocMorion(c, data);
            doc.Close();
        }

        byte[] skSvg = skSvgMs.ToArray();
        byte[] moSvg = moSvgMs.ToArray();
        XDocument skXml = XDocument.Parse(Encoding.UTF8.GetString(skSvg));
        XDocument moXml = XDocument.Parse(Encoding.UTF8.GetString(moSvg));
        bool valid = skXml.Root?.Name.LocalName == "svg" && moXml.Root?.Name.LocalName == "svg";
        if (!valid) return new FidelityCaseReport("Document_Svg_ExternalRender_Edge", "documents", "1920x1080 Edge", "FAIL", "Invalid SVG XML root.", null, null, null);

        string? e2 = null;
        if (!ExternalDocumentRenderer.TryRenderSvgViaEdge(skSvg, w, h, out byte[] skRgba, out string? e1) ||
            !ExternalDocumentRenderer.TryRenderSvgViaEdge(moSvg, w, h, out byte[] moRgba, out e2))
        {
            return new FidelityCaseReport("Document_Svg_ExternalRender_Edge", "documents", "1920x1080 Edge", "FAIL", $"Render failed: {e1 ?? e2}", null, null, null);
        }

        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skRgba, false, moRgba, w, h, hasAlpha: false);
        string status = (st.PsnrDb >= 40.0 && st.Ssim >= 0.990 && st.MeanDeltaE2000 <= 0.5) ? "PASS" : "FAIL";
        exporter.ExportTriptych("document_svg_edge", "Document_Svg_ExternalRender_Edge", skRgba, false, moRgba, w, h, false, st, status);
        return FidelityReportWriter.CreatePerceptualCase("Document_Svg_ExternalRender_Edge", "documents", "1920x1080 Edge", status,
            $"SVG={moSvg.Length}/{skSvg.Length}B(elems={moXml.Descendants().Count()}/{skXml.Descendants().Count()}) | {FmtPerceptual(st)}", in st);
    }

    internal static void RenderHdSceneSkia(SKCanvas canvas, HdMixedSceneData data)
    {
        canvas.Clear(new SKColor(10, 14, 24));
        using (SKShader bg = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(HdMixedSceneData.Width, HdMixedSceneData.Height), data.SkBgColors, data.BgPositions, SKShaderTileMode.Clamp))
        using (var bp = new SKPaint { Shader = bg })
            canvas.DrawRect(0, 0, HdMixedSceneData.Width, HdMixedSceneData.Height, bp);
        using (SKShader glow = SKShader.CreateRadialGradient(new SKPoint(640, 360), 420f, data.SkGlowColors, [0f, 1f], SKShaderTileMode.Clamp))
        using (var gp = new SKPaint { Shader = glow })
            canvas.DrawCircle(640, 360, 420f, gp);
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        for (int i = 0; i < data.Rects.Length; i++)
        {
            fill.Color = data.Rects[i].SkColor;
            canvas.DrawRect(data.Rects[i].SkRect, fill);
        }
        for (int i = 0; i < data.Cards.Length; i++)
        {
            ref readonly UiCardItem card = ref data.Cards[i];
            fill.Color = card.SkFill;
            canvas.DrawRoundRect(card.SkRect, card.Radius, card.Radius, fill);
        }
        for (int i = 0; i < data.RotatedCards.Length; i++)
        {
            ref readonly RotatedCardPair rc = ref data.RotatedCards[i];
            canvas.Save();
            canvas.RotateDegrees(rc.AngleDeg, rc.Cx, rc.Cy);
            fill.Color = rc.SkFill;
            canvas.DrawRoundRect(rc.SkRect, rc.Radius, rc.Radius, fill);
            canvas.Restore();
        }
    }

    internal static void RenderHdSceneMorion(FrameCanvas canvas, HdMixedSceneData data)
    {
        canvas.Clear(Color.Rgb(10, 14, 24));
        canvas.FillLinearGradient(new RectF(0, 0, HdMixedSceneData.Width, HdMixedSceneData.Height), 29.36f, 0f, data.MorionBgStops);
        canvas.FillRadialGradient(new RectF(220, -60, 840, 840), new PointF(0.5f, 0.5f), 0.5f, 420f, data.MorionGlowStops);
        for (int i = 0; i < data.Rects.Length; i++)
            canvas.FillRect(data.Rects[i].Rect, data.Rects[i].Color);
        for (int i = 0; i < data.Cards.Length; i++)
        {
            ref readonly UiCardItem card = ref data.Cards[i];
            canvas.FillRoundRect(card.Rect, card.Radius, card.Fill);
        }
        for (int i = 0; i < data.RotatedCards.Length; i++)
        {
            ref readonly RotatedCardPair rc = ref data.RotatedCards[i];
            using (canvas.RotateDegrees(rc.AngleDeg, rc.Cx, rc.Cy))
                canvas.FillRoundRect(rc.Rect, rc.Radius, rc.Fill);
        }
    }

    internal static void RenderOddTransparentSkia(SKCanvas canvas, OddTransparentSceneData data)
    {
        canvas.Clear(SKColors.Transparent);
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        for (int i = 0; i < data.Ellipses.Length; i++)
        {
            fill.Color = data.Ellipses[i].SkFill;
            canvas.DrawOval(data.Ellipses[i].SkBounds, fill);
        }
        fill.IsAntialias = false;
        for (int i = 0; i < data.BlendRects.Length; i++)
        {
            ref readonly BlendRectPair b = ref data.BlendRects[i];
            fill.Color = b.SkColor;
            fill.BlendMode = b.SkMode;
            canvas.DrawRect(b.SkRect, fill);
        }
        for (int i = 0; i < data.DashedPaths.Length; i++)
            canvas.DrawPath(data.DashedPaths[i].SkPath, data.DashedPaths[i].SkPaint);
    }

    internal static void RenderOddTransparentMorion(FrameCanvas canvas, OddTransparentSceneData data)
    {
        canvas.Clear(Color.Transparent);
        for (int i = 0; i < data.Ellipses.Length; i++)
            canvas.FillEllipse(data.Ellipses[i].Bounds, data.Ellipses[i].Fill);
        for (int i = 0; i < data.BlendRects.Length; i++)
            canvas.DrawPath(data.BlendRects[i].MorionPath, data.BlendRects[i].MorionPaint);
        for (int i = 0; i < data.DashedPaths.Length; i++)
            canvas.DrawPath(data.DashedPaths[i].MorionPath, data.DashedPaths[i].MorionPaint);
    }

    internal static void RenderFhdDocSkia(SKCanvas canvas, HdMixedSceneData data)
    {
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        for (int i = 0; i < data.Cards.Length; i++)
        {
            ref readonly UiCardItem card = ref data.Cards[i];
            fill.Color = card.SkFill;
            canvas.DrawRoundRect(SKRect.Create(card.Rect.X * 1.5f, card.Rect.Y * 1.5f, card.Rect.Width * 1.5f, card.Rect.Height * 1.5f), card.Radius, card.Radius, fill);
        }
    }

    internal static void RenderFhdDocMorion(FrameCanvas canvas, HdMixedSceneData data)
    {
        for (int i = 0; i < data.Cards.Length; i++)
        {
            ref readonly UiCardItem card = ref data.Cards[i];
            canvas.FillRoundRect(new RectF(card.Rect.X * 1.5f, card.Rect.Y * 1.5f, card.Rect.Width * 1.5f, card.Rect.Height * 1.5f), card.Radius, card.Fill);
        }
    }

    private static string ResolveRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MorionGraphics.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Environment.CurrentDirectory;
    }

    private static string FmtPsnr(double db) => double.IsInfinity(db) ? "INF dB" : $"{db:F2} dB";

    private static string FmtPerceptual(PerceptualDiffStats s) => string.Create(
        CultureInfo.InvariantCulture,
        $"PSNR={FmtPsnr(s.PsnrDb)} SSIM={s.Ssim:F4} dE={s.MeanDeltaE2000:F3}(p99={s.P99DeltaE2000:F2}) MAE={s.Mae:F2} Max={s.MaxDiff} <=3:{s.WithinTol3Pct:F2}%");

    private static string FmtPerceptualShort(PerceptualDiffStats s) => string.Create(
        CultureInfo.InvariantCulture,
        $"PSNR={FmtPsnr(s.PsnrDb)} SSIM={s.Ssim:F4} dE={s.MeanDeltaE2000:F3}");
}

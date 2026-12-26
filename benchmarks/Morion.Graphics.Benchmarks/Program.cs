using BenchmarkDotNet.Toolchains.InProcess.Emit;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Exporters.Csv;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using Morion.Graphics.Hardware;

namespace Morion.Graphics.Benchmarks;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--verify", StringComparison.OrdinalIgnoreCase)))
        {
            return RunVerification();
        }
        if (args.Any(a => string.Equals(a, "--fidelity", StringComparison.OrdinalIgnoreCase)))
        {
            return CrossTargetFidelityVerifier.Run();
        }
        if (args.Any(a => string.Equals(a, "--png-2k-50", StringComparison.OrdinalIgnoreCase)))
        {
            return Png2KBatchBenchmark.Run2K50Frames();
        }
        if (args.Any(a => string.Equals(a, "--batch-224-10k", StringComparison.OrdinalIgnoreCase)))
        {
            return Batch224TenThousandBenchmark.Run10000Images();
        }

        string artifactsPath = ResolveArtifactsPath();
        ManualConfig config = ManualConfig.Create(DefaultConfig.Instance)
            .AddJob(Job.Default
                .WithLaunchCount(1)
                .WithWarmupCount(3)
                .WithIterationCount(8).WithToolchain(InProcessEmitToolchain.Instance))
            .AddDiagnoser(MemoryDiagnoser.Default).AddDiagnoser(ThreadingDiagnoser.Default).AddColumn(StatisticColumn.Median, StatisticColumn.P95, StatisticColumn.OperationsPerSecond)
            .AddExporter(MarkdownExporter.GitHub)
            .AddExporter(CsvExporter.Default)
            .AddColumn(RankColumn.Arabic)
            .WithArtifactsPath(artifactsPath);

        string[] effectiveArgs = args.Length == 0 ? ["--filter", "*"] : args;
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(effectiveArgs, config);
        return 0;
    }

    private static string ResolveArtifactsPath()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MorionGraphics.sln")))
            {
                return Path.Combine(dir.FullName, "artifacts", "benchmarks");
            }
            dir = dir.Parent;
        }
        return Path.Combine(Environment.CurrentDirectory, "artifacts", "benchmarks");
    }

    private static int RunVerification()
    {
        HardwareAccelerationBootstrap.Register();
        HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();
        Console.WriteLine($"Capabilities: Platform={caps.Platform}, HwRender={caps.HardwareRenderingAvailable} ({caps.RendererBackendName}), HwCodec={caps.HardwareCodecsAvailable} ({caps.CodecBackendName}), SkslTarget={caps.PreferredSkslTarget}");
        if (OperatingSystem.IsWindows())
        {
            using SkiaGpuContext skGpuProbe = SkiaGpuContext.Create();
            Console.WriteLine($"SkiaSharp GPU: {skGpuProbe.Summary}");
        }

        using (var c2d = new Canvas2DBenchmarks())
        {
            c2d.GlobalSetup();
            c2d.FillRect_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                c2d.FillRect_SkiaSharp_Gpu_Submit();
                if (!c2d.FillRect_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("FillRect SkiaSharp GPU readback failed.");
            }
            c2d.FillRect_Morion_Software();
            c2d.FillRect_Morion_HwD2D1_Submit();
            if (!c2d.FillRect_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("FillRect readback failed.");
            c2d.UiDashboard_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                c2d.UiDashboard_SkiaSharp_Gpu_Submit();
                if (!c2d.UiDashboard_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("UiDashboard SkiaSharp GPU readback failed.");
                if (!c2d.VerifySkiaGpuMatchesCpu(out double c2dMae)) throw new InvalidOperationException($"UiDashboard SkiaSharp GPU vs CPU mismatch (MAE={c2dMae:F3}).");
                Console.WriteLine($"  SkiaSharp GPU UiDashboard vs CPU MAE={c2dMae:F3}");
            }
            c2d.UiDashboard_Morion_Software();
            c2d.UiDashboard_Morion_HwD2D1_Submit();
            if (!c2d.UiDashboard_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("UiDashboard readback failed.");
            Console.WriteLine("[PASS] Canvas2DBenchmarks");
        }

        using (var vec = new VectorAndPathBenchmarks())
        {
            vec.GlobalSetup();
            vec.VectorPath_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                vec.VectorPath_SkiaSharp_Gpu_Submit();
                if (!vec.VectorPath_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("VectorPath SkiaSharp GPU readback failed.");
            }
            vec.VectorPath_Morion_Software();
            vec.VectorPath_Morion_HwD2D1_Submit();
            if (!vec.VectorPath_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("VectorPath readback failed.");
            int skPts = vec.PathOps_Xor_SkiaSharp_Cpu();
            int moPts = vec.PathOps_Xor_Morion_Software();
            if (skPts <= 0 || moPts <= 0) throw new InvalidOperationException($"PathOps_Xor invalid points: Skia={skPts}, Morion={moPts}");
            Console.WriteLine($"[PASS] VectorAndPathBenchmarks (PathOps_Xor points: Skia={skPts}, Morion={moPts})");
        }

        using (var img = new ImagingAndFilterBenchmarks())
        {
            img.GlobalSetup();
            if (img.ResizeBilinear_SkiaSharp_Cpu() != 1024 || img.ResizeBilinear_Morion_Software() != 1024)
                throw new InvalidOperationException("ResizeBilinear verification failed.");
            if (img.ResizeMitchell_SkiaSharp_Cpu() != 768 || img.ResizeMitchell_Morion_Software() != 768)
                throw new InvalidOperationException("ResizeMitchell verification failed.");
            img.GaussianBlur_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                img.GaussianBlur_SkiaSharp_Gpu_Submit();
                if (img.GaussianBlur_SkiaSharp_Gpu_WithReadback() != 512)
                    throw new InvalidOperationException("GaussianBlur_SkiaSharp_Gpu_WithReadback failed.");
                if (!img.VerifySkiaGpuMatchesCpu(out double blurMae)) throw new InvalidOperationException($"GaussianBlur SkiaSharp GPU vs CPU mismatch (MAE={blurMae:F3}).");
                Console.WriteLine($"  SkiaSharp GPU GaussianBlur vs CPU MAE={blurMae:F3}");
            }
            if (img.GaussianBlur_Morion_Software() != 512)
                throw new InvalidOperationException("GaussianBlur_Morion_Software failed.");
            if (img.GaussianBlur_Morion_HwD2D1() != 512)
                throw new InvalidOperationException("GaussianBlur_Morion_HwD2D1 failed.");
            Console.WriteLine("[PASS] ImagingAndFilterBenchmarks");
        }

        using (var cod = new ImageCodecBenchmarks())
        {
            cod.GlobalSetup();
            long pngSk = cod.EncodePng_SkiaSharp_Cpu();
            int pngSw = cod.EncodePng_Morion_Software();
            int pngHw = cod.EncodePng_Morion_HwWic();
            if (pngSk <= 0 || pngSw <= 0 || pngHw <= 0) throw new InvalidOperationException("PNG encode failed.");
            if (cod.DecodePng_SkiaSharp_Cpu() != 1024 || cod.DecodePng_Morion_Software() != 1024 || cod.DecodePng_Morion_HwWic() != 1024)
                throw new InvalidOperationException("PNG decode failed.");

            long jpgSk = cod.EncodeJpeg_SkiaSharp_Cpu();
            int jpgSw = cod.EncodeJpeg_Morion_Software();
            int jpgHw = cod.EncodeJpeg_Morion_HwWic();
            if (jpgSk <= 0 || jpgSw <= 0 || jpgHw <= 0) throw new InvalidOperationException("JPEG encode failed.");
            if (cod.DecodeJpeg_SkiaSharp_Cpu() != 1024 || cod.DecodeJpeg_Morion_Software() != 1024 || cod.DecodeJpeg_Morion_HwWic() != 1024)
                throw new InvalidOperationException("JPEG decode failed.");

            long webpSk = cod.EncodeWebP_SkiaSharp_Cpu();
            int webpSw = cod.EncodeWebP_Morion_Software();
            if (webpSk <= 0 || webpSw <= 0) throw new InvalidOperationException("WebP encode failed.");
            if (cod.DecodeWebP_SkiaSharp_Cpu() != 1024 || cod.DecodeWebP_Morion_Software() != 1024)
                throw new InvalidOperationException("WebP decode failed.");
            Console.WriteLine($"[PASS] ImageCodecBenchmarks (PNG={pngSk}/{pngSw}/{pngHw}B, JPG={jpgSk}/{jpgSw}/{jpgHw}B, WebP={webpSk}/{webpSw}B)");
        }

        Png2KBatchBenchmark.VerifyQuick();
        Console.WriteLine("[PASS] Png2KBatchBenchmark.VerifyQuick");

        using (var txt = new TextAndSkslBenchmarks())
        {
            txt.GlobalSetup();
            txt.DrawText_SkiaSharp_Cpu();
            txt.DrawText_Morion_Software();
            txt.Sksl_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                txt.Sksl_SkiaSharp_Gpu_Submit();
                if (!txt.Sksl_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("Sksl_SkiaSharp_Gpu_WithReadback failed.");
                if (!txt.VerifySkiaGpuMatchesCpu(out double skslMae)) throw new InvalidOperationException($"SkSL SkiaSharp GPU vs CPU mismatch (MAE={skslMae:F3}).");
                Console.WriteLine($"  SkiaSharp GPU SkSL vs CPU MAE={skslMae:F3}");
            }
            if (txt.Sksl_Morion_Software() != 256) throw new InvalidOperationException("Sksl_Morion_Software failed.");
            if (!txt.Sksl_Morion_HwHlsl()) throw new InvalidOperationException("Sksl_Morion_HwHlsl failed.");
            Console.WriteLine("[PASS] TextAndSkslBenchmarks");
        }

        using (var adv = new AdvancedRenderingBenchmarks())
        {
            adv.GlobalSetup();
            adv.RadialGradient_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                adv.RadialGradient_SkiaSharp_Gpu_Submit();
                if (!adv.RadialGradient_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("RadialGradient SkiaSharp GPU readback failed.");
            }
            adv.RadialGradient_Morion_Software();
            adv.RadialGradient_Morion_HwD2D1_Submit();
            if (!adv.RadialGradient_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("RadialGradient readback failed.");
            adv.SpriteBlit_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                adv.SpriteBlit_SkiaSharp_Gpu_Submit();
                if (!adv.SpriteBlit_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("SpriteBlit SkiaSharp GPU readback failed.");
            }
            adv.SpriteBlit_Morion_Software();
            adv.SpriteBlit_Morion_HwD2D1_Submit();
            if (!adv.SpriteBlit_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("SpriteBlit readback failed.");
            adv.DrawVertices_SkiaSharp_Cpu();
            adv.DrawVertices_Morion_Software();
            adv.DashStroke_SkiaSharp_Cpu();
            adv.DashStroke_Morion_Software();
            adv.SaveLayerClip_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                adv.SaveLayerClip_SkiaSharp_Gpu_Submit();
                if (!adv.SaveLayerClip_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("SaveLayerClip SkiaSharp GPU readback failed.");
            }
            adv.SaveLayerClip_Morion_Software();
            adv.SaveLayerClip_Morion_HwD2D1_Submit();
            if (!adv.SaveLayerClip_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("SaveLayerClip readback failed.");
            Console.WriteLine("[PASS] AdvancedRenderingBenchmarks");
        }

        using (var docB = new AdvancedFiltersAndDocsBenchmarks())
        {
            docB.GlobalSetup();
            docB.DropShadow_SkiaSharp_Cpu();
            if (docB.DropShadow_Morion_Software() != 512) throw new InvalidOperationException("DropShadow_Morion_Software failed.");
            docB.Convolution3x3_SkiaSharp_Cpu();
            if (docB.Convolution3x3_Morion_Software() != 512) throw new InvalidOperationException("Convolution3x3_Morion_Software failed.");
            docB.ColorMatrix_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                docB.ColorMatrix_SkiaSharp_Gpu_Submit();
                if (docB.ColorMatrix_SkiaSharp_Gpu_WithReadback() != 512) throw new InvalidOperationException("ColorMatrix_SkiaSharp_Gpu_WithReadback failed.");
                if (!docB.VerifySkiaGpuMatchesCpu(out double cmMae)) throw new InvalidOperationException($"ColorMatrix SkiaSharp GPU vs CPU mismatch (MAE={cmMae:F3}).");
                Console.WriteLine($"  SkiaSharp GPU ColorMatrix vs CPU MAE={cmMae:F3}");
            }
            if (docB.ColorMatrix_Morion_Software() != 512) throw new InvalidOperationException("ColorMatrix_Morion_Software failed.");
            if (docB.ColorMatrix_Morion_HwD2D1() != 512) throw new InvalidOperationException("ColorMatrix_Morion_HwD2D1 failed.");
            if (docB.SvgPathParse_SkiaSharp() <= 0 || docB.SvgPathParse_Morion() <= 0)
                throw new InvalidOperationException("SvgPathParse failed.");
            docB.PicturePlayback_SkiaSharp_Cpu();
            if (docB.PicturePlayback_Morion_Software() <= 0) throw new InvalidOperationException("PicturePlayback_Morion_Software failed.");
            long skPdf = docB.PdfExport_SkiaSharp();
            long moPdf = docB.PdfExport_Morion();
            if (skPdf <= 0 || moPdf <= 0) throw new InvalidOperationException($"PdfExport failed: Skia={skPdf}, Morion={moPdf}");
            Console.WriteLine($"[PASS] AdvancedFiltersAndDocsBenchmarks (PDF={skPdf}/{moPdf}B)");
        }

        var vp8 = new Vp8DeblockingBenchmarks();
        vp8.Setup();
        if (vp8.DecodeNormalDeblock_SkiaSharp() != 64 || vp8.DecodeNormalDeblock_Morion_Software() != 64 ||
            vp8.DecodeSimpleDeblock_SkiaSharp() != 64 || vp8.DecodeSimpleDeblock_Morion_Software() != 64 ||
            vp8.DecodeLargeVp8_SkiaSharp() != 1024 || vp8.DecodeLargeVp8_Morion_Software() != 1024)
            throw new InvalidOperationException("Vp8DeblockingBenchmarks verification failed.");
        Console.WriteLine("[PASS] Vp8DeblockingBenchmarks");

        var ng = new NextGenParsingBenchmarks();
        ng.Setup();
        if (ng.Avif_Decode_420Q60_Morion() != 64 || ng.Avif_Decode_Lossless444_Morion() != 64 || ng.Avif_Decode_10Bit420_Morion() != 64)
            throw new InvalidOperationException("AVIF decode verification failed.");
        int avifQ85 = ng.Avif_Encode_LossyQ85_Morion();
        int avifLl = ng.Avif_Encode_Lossless_Morion();
        if (avifQ85 <= 0 || avifLl <= 0) throw new InvalidOperationException("AVIF encode verification failed.");

        if (ng.Heif_Decode_HevcQ70_Morion() != 64 || ng.Heif_Decode_HevcLossless444_Morion() != 64 || ng.Heif_Decode_Hevc10Bit_Morion() != 64)
            throw new InvalidOperationException("HEIF/HEVC decode verification failed.");
        int heicQ85 = ng.Heif_Encode_HevcLossyQ85_Morion();
        int heicLl = ng.Heif_Encode_HevcLossless_Morion();
        if (heicQ85 <= 0 || heicLl <= 0) throw new InvalidOperationException("HEIF/HEVC encode verification failed.");

        if (ng.Jxl_Decode_ModularLossless_Morion() != 64 || ng.Jxl_Decode_VarDctLossy_Morion() != 64 || ng.Jxl_Decode_VarDctMultiGroup_300x280_Morion() != 300)
            throw new InvalidOperationException("JXL decode verification failed.");
        int jxlMod = ng.Jxl_Encode_ModularLossless_Morion();
        int jxlVar = ng.Jxl_Encode_VarDctLossyQ85_Morion();
        if (jxlMod <= 0 || jxlVar <= 0) throw new InvalidOperationException("JXL encode verification failed.");

        if (ng.Dng_Decode_BayerCfa_Morion() != 64 || ng.Dng_Decode_LinearRawDeflate_Morion() != 64 || ng.Dng_Decode_Pixmap16Bit_Morion() != 64)
            throw new InvalidOperationException("DNG decode verification failed.");
        int dngBay = ng.Dng_Encode_BayerCfa_Morion();
        int dngLin = ng.Dng_Encode_LinearRawDeflate_Morion();
        if (dngBay <= 0 || dngLin <= 0) throw new InvalidOperationException("DNG encode verification failed.");
        int psdEnc = ng.Psd_Encode_Rgba8Rle_Morion();
        int psdDec = ng.Psd_Decode_Rgba8Rle_Morion();
        if (psdEnc <= 0 || psdDec != 64) throw new InvalidOperationException("PSD encode/decode verification failed.");
        Console.WriteLine($"[PASS] NextGenParsingBenchmarks (AVIF={avifQ85}/{avifLl}B, HEIC={heicQ85}/{heicLl}B, JXL={jxlVar}/{jxlMod}B, DNG={dngBay}/{dngLin}B, PSD={psdEnc}B)");

        using (var csb = new CanvasShadersAndBlendBenchmarks())
        {
            csb.GlobalSetup();
            csb.BlendModes_SkiaSharp_Cpu();
            csb.BlendModes_Morion_Software();
            csb.SweepGradient_SkiaSharp_Cpu();
            csb.SweepGradient_Morion_Software();
            csb.ImagePattern_SkiaSharp_Cpu();
            csb.ImagePattern_Morion_Software();
            csb.ImagePatternScaledRotated_SkiaSharp_Cpu();
            csb.ImagePatternScaledRotated_Morion_Software();
            csb.TransformStack_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                csb.TransformStack_SkiaSharp_Gpu_Submit();
                if (!csb.TransformStack_SkiaSharp_Gpu_WithReadback()) throw new InvalidOperationException("TransformStack SkiaSharp GPU readback failed.");
            }
            csb.TransformStack_Morion_Software();
            csb.TransformStack_Morion_HwD2D1_Submit();
            if (!csb.TransformStack_Morion_HwD2D1_WithReadback()) throw new InvalidOperationException("TransformStack readback failed.");
            Console.WriteLine("[PASS] CanvasShadersAndBlendBenchmarks");
        }

        using (var vgr = new VectorGeometryAndRegionBenchmarks())
        {
            vgr.GlobalSetup();
            if (vgr.PathOps_Union_SkiaSharp() <= 0 || vgr.PathOps_Union_Morion() <= 0)
                throw new InvalidOperationException("PathOps_Union failed.");
            if (vgr.PathOps_Difference_SkiaSharp() <= 0 || vgr.PathOps_Difference_Morion() <= 0)
                throw new InvalidOperationException("PathOps_Difference failed.");
            if (vgr.PathMeasure_SkiaSharp() <= 0 || vgr.PathMeasure_Morion() <= 0)
                throw new InvalidOperationException("PathMeasure failed.");
            if (vgr.PathStroker_SkiaSharp() <= 0 || vgr.PathStroker_Morion() <= 0)
                throw new InvalidOperationException("PathStroker failed.");
            vgr.PathEffect_SkiaSharp_Cpu();
            vgr.PathEffect_Morion_Software();
            int skReg = vgr.RegionOps_SkiaSharp();
            int moReg = vgr.RegionOps_Morion();
            if (skReg != moReg)
                throw new InvalidOperationException($"RegionOps mismatch: Skia={skReg}, Morion={moReg}");
            Console.WriteLine($"[PASS] VectorGeometryAndRegionBenchmarks (Region hits={skReg}/{moReg})");
        }

        using (var ecp = new ExtendedCodecsAndPixelsBenchmarks())
        {
            ecp.GlobalSetup();
            if (ecp.DecodeBmp_SkiaSharp_Cpu() != 1024 || ecp.DecodeBmp_Morion_Software() != 1024 || ecp.DecodeBmp_Morion_HwWic() != 1024)
                throw new InvalidOperationException("BMP decode failed.");
            if (ecp.DecodeGif_SkiaSharp_Cpu() != 512 || ecp.DecodeGif_Morion_Software() != 512 || ecp.DecodeGif_Morion_HwWic() != 512)
                throw new InvalidOperationException("GIF decode failed.");
            if (ecp.DecodeIco_SkiaSharp_Cpu() != 256 || ecp.DecodeIco_Morion_Software() != 256)
                throw new InvalidOperationException("ICO decode failed (expected 256px on both engines).");
            if (ecp.DecodeWebPLossless_SkiaSharp_Cpu() != 512 || ecp.DecodeWebPLossless_Morion_Software() != 512)
                throw new InvalidOperationException("WebP Lossless decode failed.");
            if (!ecp.PixelConvert_RgbaToBgra_SkiaSharp() || ecp.PixelConvert_RgbaToBgra_Morion() != 1024)
                throw new InvalidOperationException("PixelConvert BGRA failed.");
            if (!ecp.PixelConvert_RgbaToRgb565_SkiaSharp() || ecp.PixelConvert_RgbaToRgb565_Morion() != 1024)
                throw new InvalidOperationException("PixelConvert RGB565 failed.");
            Console.WriteLine("[PASS] ExtendedCodecsAndPixelsBenchmarks");
        }

        using (var efr = new ExtendedFiltersAndResizingBenchmarks())
        {
            efr.GlobalSetup();
            if (efr.ResizeCatmullRom_SkiaSharp_Cpu() != 768 || efr.ResizeCatmullRom_Morion_Software() != 768)
                throw new InvalidOperationException("ResizeCatmullRom failed.");
            efr.Dilate_SkiaSharp_Cpu();
            if (efr.Dilate_Morion_Software() != 512) throw new InvalidOperationException("Dilate failed.");
            efr.DistantLit_SkiaSharp_Cpu();
            if (efr.DistantLit_Morion_Software() != 512) throw new InvalidOperationException("DistantLit failed.");
            efr.TableLut_SkiaSharp_Cpu();
            if (efr.TableLut_Morion_Software() != 512) throw new InvalidOperationException("TableLut failed.");
            efr.ComposedFilter_SkiaSharp_Cpu();
            if (efr.ComposedFilter_Morion_Software() != 512) throw new InvalidOperationException("ComposedFilter failed.");
            efr.MaskFilterBlur_SkiaSharp_Cpu();
            efr.MaskFilterBlur_Morion_Software();
            Console.WriteLine("[PASS] ExtendedFiltersAndResizingBenchmarks");
        }

        using (var typ = new TypographyBenchmarks())
        {
            typ.GlobalSetup();
            if (typ.MeasureText_SkiaSharp() <= 0f || typ.MeasureText_Morion() <= 0f)
                throw new InvalidOperationException("MeasureText failed.");
            typ.TextBlobDraw_SkiaSharp_Cpu();
            typ.TextBlobDraw_Morion_Software();
            if (typ.GlyphOutline_SkiaSharp() <= 0 || typ.GlyphOutline_Morion() <= 0)
                throw new InvalidOperationException("GlyphOutline failed.");
            if (typ.WordWrapParagraph_SkiaSharp_Cpu() <= 1)
                throw new InvalidOperationException("WordWrap Skia failed.");
            typ.WordWrapParagraph_Morion_Software();
            for (int r = 0; r < 3; r++)
            {
                if (typ.FontParse_SkiaSharp() <= 0 || typ.FontParse_Morion() <= 0)
                    throw new InvalidOperationException("FontParse failed.");
            }
            Console.WriteLine("[PASS] TypographyBenchmarks");
        }

        using (var docS = new DocumentsAndSerializationBenchmarks())
        {
            docS.GlobalSetup();
            if (docS.PictureRecord_SkiaSharp() <= 0 || docS.PictureRecord_Morion() <= 0)
                throw new InvalidOperationException("PictureRecord failed.");
            if (docS.PictureSerialize_SkiaSharp() <= 0 || docS.PictureSerialize_Morion() <= 0)
                throw new InvalidOperationException("PictureSerialize failed.");
            long skSvg = docS.SvgExport_SkiaSharp();
            long moSvg = docS.SvgExport_Morion();
            if (skSvg <= 0 || moSvg <= 0) throw new InvalidOperationException($"SvgExport failed: Skia={skSvg}, Morion={moSvg}");
            long skSvgSolid = docS.SvgExportSolid_SkiaSharp();
            long moSvgSolid = docS.SvgExportSolid_Morion();
            if (skSvgSolid <= 0 || moSvgSolid <= 0) throw new InvalidOperationException($"SvgExportSolid failed: Skia={skSvgSolid}, Morion={moSvgSolid}");
            long skPdf5 = docS.PdfMultiPage_SkiaSharp();
            long moPdf5 = docS.PdfMultiPage_Morion();
            if (skPdf5 <= 0 || moPdf5 <= 0) throw new InvalidOperationException($"PdfMultiPage failed: Skia={skPdf5}, Morion={moPdf5}");
            Console.WriteLine($"[PASS] DocumentsAndSerializationBenchmarks (SVG={skSvg}/{moSvg}B, SolidSVG={skSvgSolid}/{moSvgSolid}B, 5pPDF={skPdf5}/{moPdf5}B)");
        }

        using (var lx = new LottieAndXpsBenchmarks())
        {
            lx.GlobalSetup();
            if (lx.Lottie_Parse_VectorJson_Morion() <= 0 ||
                lx.Lottie_RenderFrame_Vector2D_Morion() != 256 ||
                lx.Lottie_RenderFrame_3DAndExpressions_Morion() != 256 ||
                lx.Lottie_RenderSequence_10Frames_Morion() != 10)
                throw new InvalidOperationException("Lottie benchmarks verification failed.");
            long skPdf1 = lx.PdfExport_SinglePage_SkiaSharp();
            long skSvg1 = lx.SvgExport_SinglePage_SkiaSharp();
            long moPdf1 = lx.PdfExport_SinglePage_Morion();
            long moSvg1 = lx.SvgExport_SinglePage_Morion();
            long moXps1 = lx.XpsExport_SinglePage_Morion();
            long skPdf5 = lx.PdfExport_5Pages_SkiaSharp();
            long moPdf5 = lx.PdfExport_5Pages_Morion();
            long moXps5 = lx.XpsExport_5Pages_Morion();
            if (skPdf1 <= 0 || skSvg1 <= 0 || moPdf1 <= 0 || moSvg1 <= 0 || moXps1 <= 0 || skPdf5 <= 0 || moPdf5 <= 0 || moXps5 <= 0)
                throw new InvalidOperationException("XPS/PDF/SVG document benchmarks verification failed.");
            Console.WriteLine($"[PASS] LottieAndXpsBenchmarks (1p PDF/SVG/XPS={moPdf1}/{moSvg1}/{moXps1}B, 5p PDF/XPS={moPdf5}/{moXps5}B)");
        }

        Batch224TenThousandBenchmark.VerifyQuick();
        Console.WriteLine("[PASS] Batch224TenThousandBenchmark.VerifyQuick");

        using (var ct = new CrossTargetComparisonBenchmarks())
        {
            ct.GlobalSetup();
            ct.CanvasHd_SkiaSharp_Cpu();
            if (OperatingSystem.IsWindows())
            {
                ct.CanvasHd_SkiaSharp_Gpu_Submit();
                if (!ct.CanvasHd_SkiaSharp_Gpu_Readback()) throw new InvalidOperationException("CanvasHd SkiaSharp GPU readback failed.");
            }
            ct.CanvasHd_Morion_Software();
            ct.CanvasHd_Morion_HwD2D1_Submit();
            if (!ct.CanvasHd_Morion_HwD2D1_Readback()) throw new InvalidOperationException("CanvasHd Morion D2D1 readback failed.");
            Console.WriteLine("[PASS] CrossTargetComparisonBenchmarks (CanvasHd GPU)");
        }

        return 0;
    }
}

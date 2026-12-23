using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>公開標準一致性測試套件驗證器（JPEG libjpeg-turbo、WebP libwebp-test-data、PNG/APNG ISO/IEC 15948）。</summary>
internal static class ConformanceFidelityVerifier
{
    public static ConformanceSuiteReport VerifyJpegOfficialSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_Jpeg_OfficialSuite";
        const string std = "ITU-T T.81 / ISO/IEC 10918-1 (JPEG)";
        const string reference = "libjpeg-turbo 2.1.5 (djpeg)";

        string? dir = ResolveFixtureDirectory("Conformance", "Jpeg");
        if (dir is null) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "Missing Fixtures/Conformance/Jpeg directory.");

        string[] files = Directory.GetFiles(dir, "*.jpg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "No JPEG conformance vectors found.");

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var failures = new List<string>();
        double minPsnr = double.PositiveInfinity, minSsim = 1.0, maxDe = 0.0;
        string worstName = "";
        byte[]? worstRef = null, worstMo = null;
        int worstW = 0, worstH = 0;
        PerceptualDiffStats worstStats = default;

        foreach (string file in files)
        {
            string vecName = Path.GetFileNameWithoutExtension(file);
            string refPath = Path.Combine(dir, vecName + ".ref.png");
            if (!File.Exists(refPath))
            {
                failures.Add($"{vecName}(no ref)");
                continue;
            }

            byte[] jpgBytes = File.ReadAllBytes(file);
            if (!ImageCodec.TryDecode(jpgBytes, in swOpt, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{vecName}(dec:{err})");
                continue;
            }

            if (!CrossTargetDataFactory.TryDecodeSkiaRgbaDirect(refPath, out int refW, out int refH, out _, out byte[]? refRgba) ||
                refRgba is null || refW != moImg.Width || refH != moImg.Height)
            {
                failures.Add($"{vecName}(size)");
                continue;
            }

            PerceptualDiffStats st = PerceptualQualityMetrics.Compute(refRgba, false, moImg.RgbaPixels, moImg.Width, moImg.Height, hasAlpha: false);
            bool ok = st.PsnrDb >= 40.0 && st.Ssim >= 0.990 && st.MeanDeltaE2000 <= 0.6;
            minPsnr = Math.Min(minPsnr, st.PsnrDb);
            minSsim = Math.Min(minSsim, st.Ssim);
            maxDe = Math.Max(maxDe, st.MeanDeltaE2000);

            if (!ok)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{vecName}(PSNR={FmtPsnr(st.PsnrDb)},SSIM={st.Ssim:F4},dE={st.MeanDeltaE2000:F3})"));
                exporter.ExportTriptych($"conformance_jpeg_fail_{vecName}", $"JPEG Conformance FAIL: {vecName}", refRgba, false, moImg.RgbaPixels, moImg.Width, moImg.Height, false, st, "FAIL");
            }

            if (worstRef is null || st.PsnrDb < worstStats.PsnrDb)
            {
                worstName = vecName;
                worstRef = refRgba;
                worstMo = moImg.RgbaPixels;
                worstW = moImg.Width;
                worstH = moImg.Height;
                worstStats = st;
            }
        }

        if (worstRef is not null && worstMo is not null)
        {
            string wStatus = failures.Count == 0 ? "PASS" : "FAIL";
            exporter.ExportTriptych("conformance_jpeg_worst", $"JPEG Conformance Worst: {worstName}", worstRef, false, worstMo, worstW, worstH, false, worstStats, wStatus);
        }

        int passed = files.Length - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{files.Length} PASS | minPSNR={FmtPsnr(minPsnr)}({worstName}) minSSIM={minSsim:F4} maxAvgΔE={maxDe:F3}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, files.Length, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    public static ConformanceSuiteReport VerifyWebpOfficialSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_WebP_OfficialSuite";
        const string std = "RFC 6386 (VP8) & RFC 9649 (WebP / VP8L / VP8X+ALPH)";
        const string reference = "Google libwebp 1.3.2 (dwebp)";

        string? dir = ResolveFixtureDirectory("Conformance", "WebP");
        if (dir is null) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "Missing Fixtures/Conformance/WebP directory.");

        string[] files = Directory.GetFiles(dir, "*.webp").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "No WebP conformance vectors found.");

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var failures = new List<string>();
        int losslessCount = 0, losslessExact = 0;
        double minLossyPsnr = double.PositiveInfinity, minSsim = 1.0, maxDe = 0.0;
        string worstLossyName = "", worstAlphaName = "";
        byte[]? worstLossyRef = null, worstLossyMo = null, worstAlphaRef = null, worstAlphaMo = null;
        int wlW = 0, wlH = 0, waW = 0, waH = 0;
        PerceptualDiffStats wlStats = default, waStats = default;

        foreach (string file in files)
        {
            string vecName = Path.GetFileNameWithoutExtension(file);
            string refPath = Path.Combine(dir, vecName + ".ref.png");
            if (!File.Exists(refPath))
            {
                failures.Add($"{vecName}(no ref)");
                continue;
            }

            byte[] webpBytes = File.ReadAllBytes(file);
            bool isPureVp8L = IsPureLosslessVp8L(webpBytes);
            if (!ImageCodec.TryDecode(webpBytes, in swOpt, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{vecName}(dec:{err})");
                continue;
            }

            if (!CrossTargetDataFactory.TryDecodeSkiaRgbaDirect(refPath, out int refW, out int refH, out bool refHasAlpha, out byte[]? refRgba) ||
                refRgba is null || refW != moImg.Width || refH != moImg.Height)
            {
                failures.Add($"{vecName}(size {moImg.Width}x{moImg.Height} vs {refW}x{refH})");
                continue;
            }

            bool hasAlpha = refHasAlpha || moImg.HasNonOpaqueAlpha;
            PerceptualDiffStats st = PerceptualQualityMetrics.Compute(refRgba, false, moImg.RgbaPixels, moImg.Width, moImg.Height, hasAlpha);

            bool ok;
            if (isPureVp8L)
            {
                losslessCount++;
                ok = st.ExactMismatchBytes == 0;
                if (ok) losslessExact++;
            }
            else
            {
                double minReqSsim = (moImg.Width >= 8 && moImg.Height >= 8) ? 0.990 : 0.980;
                ok = st.PsnrDb >= 40.0 && st.Ssim >= minReqSsim && st.MeanDeltaE2000 <= 0.6;
                minLossyPsnr = Math.Min(minLossyPsnr, st.PsnrDb);
                minSsim = Math.Min(minSsim, st.Ssim);
                maxDe = Math.Max(maxDe, st.MeanDeltaE2000);

                if (hasAlpha)
                {
                    if (worstAlphaRef is null || st.PsnrDb < waStats.PsnrDb)
                    {
                        worstAlphaName = vecName; worstAlphaRef = refRgba; worstAlphaMo = moImg.RgbaPixels; waW = moImg.Width; waH = moImg.Height; waStats = st;
                    }
                }
                else
                {
                    if (worstLossyRef is null || st.PsnrDb < wlStats.PsnrDb)
                    {
                        worstLossyName = vecName; worstLossyRef = refRgba; worstLossyMo = moImg.RgbaPixels; wlW = moImg.Width; wlH = moImg.Height; wlStats = st;
                    }
                }
            }

            if (!ok)
            {
                string tag = isPureVp8L
                    ? $"{vecName}(VP8L diff={st.ExactMismatchBytes}B)"
                    : string.Create(CultureInfo.InvariantCulture, $"{vecName}(PSNR={FmtPsnr(st.PsnrDb)},SSIM={st.Ssim:F4},dE={st.MeanDeltaE2000:F3})");
                failures.Add(tag);
                exporter.ExportTriptych($"conformance_webp_fail_{vecName}", $"WebP Conformance FAIL: {vecName}", refRgba, false, moImg.RgbaPixels, moImg.Width, moImg.Height, hasAlpha, st, "FAIL");
            }
        }

        if (worstLossyRef is not null && worstLossyMo is not null)
        {
            exporter.ExportTriptych("conformance_webp_worst_lossy", $"WebP Lossy Worst: {worstLossyName}", worstLossyRef, false, worstLossyMo, wlW, wlH, false, wlStats, wlStats.PsnrDb >= 40.0 ? "PASS" : "FAIL");
        }
        if (worstAlphaRef is not null && worstAlphaMo is not null)
        {
            exporter.ExportTriptych("conformance_webp_worst_alpha", $"WebP Alpha Worst: {worstAlphaName}", worstAlphaRef, false, worstAlphaMo, waW, waH, true, waStats, waStats.PsnrDb >= 40.0 ? "PASS" : "FAIL");
        }

        int passed = files.Length - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{files.Length} PASS | VP8L:{losslessExact}/{losslessCount} exact | lossyMinPSNR={FmtPsnr(minLossyPsnr)} minSSIM={minSsim:F4} maxAvgΔE={maxDe:F3}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, files.Length, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    public static ConformanceSuiteReport VerifyPngStandardSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_Png_StandardSuite";
        const string std = "ISO/IEC 15948 / W3C PNG & APNG";
        const string reference = "SkiaSharp (libpng) & 16-bit/APNG Spec";

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        RgbaImage alphaScene = CrossTargetDataFactory.CreatePhotographicCheckerScene(67, 53, translucent: true);
        RgbaImage opaqueScene = CrossTargetDataFactory.CreatePhotographicCheckerScene(67, 53, translucent: false);

        Pixmap src16 = Pixmap.Allocate(new PixmapInfo(32, 24, PixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        for (int i = 0; i < 32 * 24; i++)
        {
            ushort r = (ushort)((i * 85) & 0xFFFF);
            ushort g = (ushort)((65535 - (i * 71)) & 0xFFFF);
            ushort b = (ushort)(((i * 193) + 1024) & 0xFFFF);
            ushort a = (ushort)((i % 7 == 0) ? 32768 : 65535);
            BinaryPrimitives.WriteUInt16LittleEndian(src16.Span[(i * 8)..], r);
            BinaryPrimitives.WriteUInt16LittleEndian(src16.Span[((i * 8) + 2)..], g);
            BinaryPrimitives.WriteUInt16LittleEndian(src16.Span[((i * 8) + 4)..], b);
            BinaryPrimitives.WriteUInt16LittleEndian(src16.Span[((i * 8) + 6)..], a);
        }

        (string Label, byte[] Data, bool HasAlpha, bool Allow16BitScale1Lsb)[] skiaVectors =
        [
            ("gray_1bit", PngConformanceBuilder.BuildSubByteGrayPng(45, 33, 1, adam7: false), false, false),
            ("gray_2bit", PngConformanceBuilder.BuildSubByteGrayPng(45, 33, 2, adam7: false), false, false),
            ("gray_4bit", PngConformanceBuilder.BuildSubByteGrayPng(45, 33, 4, adam7: false), false, false),
            ("indexed_4bit_trns", PngConformanceBuilder.BuildSubByteIndexedTrnsPng(45, 33, 4, adam7: false), true, false),
            ("gray_8bit", PngCodec.Encode(opaqueScene.Pixels, 67, 53, new PngEncodeOptions(PngColorMode.Gray8, CompressionLevel.Fastest)), false, false),
            ("grayalpha_8bit", PngCodec.Encode(alphaScene.Pixels, 67, 53, new PngEncodeOptions(PngColorMode.GrayAlpha8, CompressionLevel.Fastest)), true, false),
            ("rgb_8bit", PngCodec.Encode(opaqueScene.Pixels, 67, 53, new PngEncodeOptions(PngColorMode.Rgb8, CompressionLevel.Fastest)), false, false),
            ("rgba_8bit_adaptive", PngCodec.Encode(alphaScene.Pixels, 67, 53, new PngEncodeOptions(PngColorMode.Rgba8, CompressionLevel.Fastest, AdaptiveFilter: true)), true, false),
            ("indexed_8bit_trns", PngConformanceBuilder.BuildSubByteIndexedTrnsPng(45, 33, 8, adam7: false), true, false),
            ("adam7_rgba8", PngConformanceBuilder.BuildAdam7Rgba8Png(alphaScene.Pixels, 67, 53), true, false),
            ("adam7_indexed4_trns", PngConformanceBuilder.BuildSubByteIndexedTrnsPng(45, 33, 4, adam7: true), true, false),
            ("adam7_gray1", PngConformanceBuilder.BuildSubByteGrayPng(45, 33, 1, adam7: true), false, false),
            ("rgba_16bit", PngCodec.Encode(src16, new PngEncodeOptions(PngColorMode.Rgba16)), true, true)
        ];

        var failures = new List<string>();
        int exact8BitCount = 0;
        byte[]? adam7Ref = null, adam7Mo = null;
        PerceptualDiffStats adam7Stats = default;

        foreach (var v in skiaVectors)
        {
            if (!ImageCodec.TryDecode(v.Data, in swOpt, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{v.Label}(dec:{err})");
                continue;
            }
            if (!CrossTargetDataFactory.TryDecodeSkiaRgbaDirect(v.Data, out int skW, out int skH, out _, out byte[]? skRgba) ||
                skRgba is null || skW != moImg.Width || skH != moImg.Height)
            {
                failures.Add($"{v.Label}(skia size/null)");
                continue;
            }
            PerceptualDiffStats st = PerceptualQualityMetrics.Compute(skRgba, false, moImg.RgbaPixels, moImg.Width, moImg.Height, v.HasAlpha);
            bool ok = v.Allow16BitScale1Lsb
                ? (st.MaxDiff <= 1 && st.PsnrDb >= 48.0 && st.Ssim >= 0.999)
                : (st.ExactMismatchBytes == 0);
            if (!v.Allow16BitScale1Lsb && ok) exact8BitCount++;
            if (!ok)
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{v.Label}(diff={st.ExactMismatchBytes}B,max={st.MaxDiff},PSNR={FmtPsnr(st.PsnrDb)})"));

            if (v.Label == "adam7_rgba8")
            {
                adam7Ref = skRgba;
                adam7Mo = moImg.RgbaPixels;
                adam7Stats = st;
            }
        }

        // Vector 14: 16-bit RGBA16 Pixmap bit-exact round-trip
        int totalVectors = skiaVectors.Length + 2;
        byte[] png16 = PngCodec.Encode(src16, new PngEncodeOptions(PngColorMode.Rgba16));
        bool okPm16 = ImageCodec.TryDecodePixmap(png16, in swOpt, out Pixmap? dec16, out _, out string? pm16Err) &&
                      dec16 is not null && dec16.Info.Format == PixelFormat.Rgba16161616 &&
                      dec16.ReadOnlySpan.SequenceEqual(src16.ReadOnlySpan);
        if (!okPm16) failures.Add($"pixmap_rgba16({pm16Err ?? "mismatch"})");

        // Vector 15: APNG 3-frame animated PNG lossless round-trip
        byte[] f0 = opaqueScene.RgbaPixels;
        byte[] f1 = (byte[])f0.Clone();
        byte[] f2 = (byte[])f0.Clone();
        for (int y = 8; y < 24; y++)
            for (int x = 10; x < 30; x++)
            {
                int o = ((y * 67) + x) * 4;
                f1[o] = 250; f1[o + 1] = 40; f1[o + 2] = 40;
                f2[o] = 40; f2[o + 1] = 240; f2[o + 2] = 90;
            }
        ImageFrame[] apngFrames =
        [
            new(new RgbaImage(67, 53, f0, false), 80, FrameDisposalMethod.DoNotDispose),
            new(new RgbaImage(67, 53, f1, false), 100, FrameDisposalMethod.DoNotDispose),
            new(new RgbaImage(67, 53, f2, false), 120, FrameDisposalMethod.DoNotDispose)
        ];
        byte[] apngBytes = PngCodec.EncodeAnimated(apngFrames, loopCount: 3);
        bool okApng = ImageCodec.TryDecodeAnimated(apngBytes, out AnimatedImage? anim, out string? apngErr) &&
                      anim is not null && anim.Frames.Count == 3 && anim.LoopCount == 3 &&
                      anim.Frames[0].Image.RgbaPixels.SequenceEqual(f0) &&
                      anim.Frames[1].Image.RgbaPixels.SequenceEqual(f1) &&
                      anim.Frames[2].Image.RgbaPixels.SequenceEqual(f2);
        if (!okApng) failures.Add($"apng_3frames({apngErr ?? "mismatch"})");

        if (adam7Ref is not null && adam7Mo is not null)
        {
            exporter.ExportTriptych("conformance_png_adam7", "PNG ISO/IEC 15948 Adam7 Interlaced RGBA8", adam7Ref, false, adam7Mo, 67, 53, true, adam7Stats, failures.Count == 0 ? "PASS" : "FAIL");
        }

        int passed = totalVectors - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{totalVectors} PASS | 1/2/4/8-bit+Adam7+tRNS:{exact8BitCount}/12 exact vs libpng | 16-bit Pixmap:{(okPm16 ? "exact" : "FAIL")} | APNG 3f:{(okApng ? "exact" : "FAIL")}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, totalVectors, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    private static bool IsPureLosslessVp8L(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return false;
        bool hasVp8L = false;
        bool hasVp8 = false;
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            ReadOnlySpan<byte> tag = data.Slice(pos, 4);
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            if (tag.SequenceEqual("VP8L"u8)) hasVp8L = true;
            else if (tag.SequenceEqual("VP8 "u8)) hasVp8 = true;
            int padded = (int)(len + (len & 1u));
            if ((long)pos + 8 + padded > data.Length) break;
            pos += 8 + padded;
        }
        return hasVp8L && !hasVp8;
    }

    internal static string? ResolveFixtureDirectory(params string[] subFolders)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MorionGraphics.sln")))
            {
                string[] parts = [dir.FullName, "tests", "Morion.Graphics.Tests", "Fixtures", .. subFolders];
                string candidate = Path.Combine(parts);
                return Directory.Exists(candidate) ? candidate : null;
            }
            dir = dir.Parent;
        }
        return null;
    }

    internal static string FmtPsnr(double db) => double.IsInfinity(db) ? "INF" : $"{db:F2}dB";
}

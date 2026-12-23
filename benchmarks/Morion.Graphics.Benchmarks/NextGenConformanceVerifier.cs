using System.Buffers.Binary;
using System.Globalization;
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Video;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// 次世代影像與視訊公開標準一致性驗證器：AVIF/AV1 (dav1d)、AV1 Inter 視訊序列、HEIF/HEVC (libde265/FFmpeg)、JPEG XL (libjxl djxl) 與 Adobe DNG/TIFF-EP。
/// </summary>
internal static class NextGenConformanceVerifier
{
    public static ConformanceSuiteReport VerifyAvifOfficialSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_Avif_AomSuite";
        const string std = "AOMedia AV1 & AVIF (ISO/IEC 23000-22)";
        const string reference = "dav1d 1.4.1 / avifdec 1.0.4";

        string? realDir = ConformanceFidelityVerifier.ResolveFixtureDirectory("RealCodecs");
        if (realDir is null) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "Missing Fixtures/RealCodecs directory.");

        (string RelAvif, string RelRef, bool Lossless, bool ApplyRot90Mirror)[] vectors =
        [
            ("real_lossless_444.avif", "real_lossless_444.ref.png", true, false),
            ("Av1/aom_lossless_odd_33x17.avif", "Av1/aom_lossless_odd_33x17.ref.png", true, false),
            ("Av1/aom_mono_400.avif", "Av1/aom_mono_400.ref.png", true, false),
            ("real_420.avif", "real_420.ref.png", false, false),
            ("real_q60_420.avif", "real_q60_420.ref.png", false, false),
            ("Av1/aom_10bit_420.avif", "Av1/aom_10bit_420.ref.png", false, false),
            ("Av1/aom_10bit_444.avif", "Av1/aom_10bit_444.ref.png", false, false),
            ("Av1/aom_12bit_420.avif", "Av1/aom_12bit_420.ref.png", false, false),
            ("Av1/aom_422.avif", "Av1/aom_422.ref.png", false, false),
            ("Av1/aom_alpha.avif", "Av1/aom_alpha.ref.png", false, false),
            ("Av1/aom_filmgrain.avif", "Av1/aom_filmgrain.ref.png", false, false),
            ("Av1/aom_grid_2x2.avif", "Av1/aom_grid_2x2.ref.png", false, false),
            ("Av1/aom_multitile_sb128.avif", "Av1/aom_multitile_sb128.ref.png", false, false),
            ("Av1/aom_q20_420.avif", "Av1/aom_q20_420.ref.png", false, false),
            ("Av1/aom_q50_420.avif", "Av1/aom_q50_420.ref.png", false, false),
            ("Av1/aom_q75_420.avif", "Av1/aom_q75_420.ref.png", false, false),
            ("Av1/aom_q95_420.avif", "Av1/aom_q95_420.ref.png", false, false),
            ("Av1/aom_rot90_mirror.avif", "Av1/aom_rot90_mirror.ref.png", false, true),
            ("Av1/aom_screen_palette_intrabc.avif", "Av1/aom_screen_palette_intrabc.ref.png", false, false),
            ("Av1/rav1e_q60_420.avif", "Av1/rav1e_q60_420.ref.png", false, false),
            ("Av1/svt_q60_420.avif", "Av1/svt_q60_420.ref.png", false, false)
        ];

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var failures = new List<string>();
        int exactCount = 0;
        double minPsnr = double.PositiveInfinity, minSsim = 1.0, maxDe = 0.0;
        string worstName = "";
        byte[]? worstRef = null, worstMo = null;
        int worstW = 0, worstH = 0;
        bool worstAlpha = false;
        PerceptualDiffStats worstStats = default;

        foreach (var v in vectors)
        {
            string label = Path.GetFileNameWithoutExtension(v.RelAvif);
            string avifPath = Path.Combine(realDir, v.RelAvif);
            string refPath = Path.Combine(realDir, v.RelRef);
            if (!File.Exists(avifPath) || !File.Exists(refPath))
            {
                failures.Add($"{label}(missing)");
                continue;
            }

            if (!ImageCodec.TryDecode(File.ReadAllBytes(avifPath), in swOpt, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{label}(dec:{err})");
                continue;
            }
            if (!TryLoadRefPng(refPath, out RgbaImage? refImg, out string? refErr) || refImg is null)
            {
                failures.Add($"{label}(ref:{refErr})");
                continue;
            }
            if (v.ApplyRot90Mirror)
            {
                // 獨立實作 ISO/IEC 23008-12 irot=1 (90° CCW) → imir=0 (水平軸垂直翻轉) = 轉置 (x,y)->(y,x)，避免呼叫受測程式造成誤差互消
                int sw = refImg.Width, sh = refImg.Height;
                byte[] transposed = new byte[sw * sh * 4];
                for (int y = 0; y < sh; y++)
                {
                    for (int x = 0; x < sw; x++)
                    {
                        refImg.RgbaPixels.AsSpan(((y * sw) + x) * 4, 4)
                            .CopyTo(transposed.AsSpan(((x * sh) + y) * 4, 4));
                    }
                }
                refImg = new RgbaImage(sh, sw, transposed, refImg.HasNonOpaqueAlpha);
            }
            if (refImg.Width != moImg.Width || refImg.Height != moImg.Height)
            {
                failures.Add($"{label}(size)");
                continue;
            }

            bool hasAlpha = refImg.HasNonOpaqueAlpha || moImg.HasNonOpaqueAlpha;
            PerceptualDiffStats st = PerceptualQualityMetrics.Compute(refImg.RgbaPixels, false, moImg.RgbaPixels, moImg.Width, moImg.Height, hasAlpha);
            bool ok = v.Lossless
                ? st.ExactMismatchBytes == 0
                : (st.PsnrDb >= 50.0 && st.MaxDiff <= 2 && st.Ssim >= 0.999);
            if (st.ExactMismatchBytes == 0) exactCount++;
            minPsnr = Math.Min(minPsnr, st.PsnrDb);
            minSsim = Math.Min(minSsim, st.Ssim);
            maxDe = Math.Max(maxDe, st.MeanDeltaE2000);

            if (!ok)
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{label}(PSNR={FmtPsnr(st.PsnrDb)},max={st.MaxDiff})"));

            if (worstRef is null || st.PsnrDb < worstStats.PsnrDb)
            {
                worstName = label; worstRef = refImg.RgbaPixels; worstMo = moImg.RgbaPixels;
                worstW = moImg.Width; worstH = moImg.Height; worstAlpha = hasAlpha; worstStats = st;
            }
        }

        if (worstRef is not null && worstMo is not null)
        {
            exporter.ExportTriptych("conformance_avif_worst", $"AVIF/AV1 Conformance Worst: {worstName}", worstRef, false, worstMo, worstW, worstH, worstAlpha, worstStats, failures.Count == 0 ? "PASS" : "FAIL");
        }

        int passed = vectors.Length - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{vectors.Length} PASS | bitExact:{exactCount} | minPSNR={FmtPsnr(minPsnr)}({worstName}) minSSIM={minSsim:F5} maxAvgΔE={maxDe:F3}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, vectors.Length, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    public static ConformanceSuiteReport VerifyAv1InterVideoSuite()
    {
        const string name = "Conformance_Av1_InterVideoSuite";
        const string std = "AOMedia AV1 Inter-Frame Video & AVIS";
        const string reference = "dav1d 1.4.1 / avifdec 1.0.4";

        string? animDir = ConformanceFidelityVerifier.ResolveFixtureDirectory("RealCodecs", "Av1Anim");
        if (animDir is null) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "Missing Fixtures/RealCodecs/Av1Anim directory.");

        (string FileName, string RefSubDir, bool IsAvis, bool HasAlpha)[] clips =
        [
            ("aom_inter_pframe.ivf", "aom_inter_pframe_ref", false, false),
            ("aom_inter_pframe.mp4", "aom_inter_pframe_ref", false, false),
            ("aom_inter_altref_tools.mp4", "aom_inter_altref_tools_ref", false, false),
            ("aom_inter_10bit.ivf", "aom_inter_10bit_ref", false, false),
            ("svt_inter.mp4", "svt_inter_ref", false, false),
            ("rav1e_inter.ivf", "rav1e_inter_ref", false, false),
            ("aom_inter_pframe.avif", "aom_inter_pframe_avif_ref", true, true),
            ("aom_inter_altref_tools.avif", "aom_inter_altref_tools_avif_ref", true, true),
            ("aom_inter_alpha.avif", "aom_inter_alpha_ref", true, true)
        ];

        var failures = new List<string>();
        int totalFrames = 0, exactFrames = 0;
        double minPsnr = double.PositiveInfinity;

        foreach (var clip in clips)
        {
            string clipPath = Path.Combine(animDir, clip.FileName);
            string refDir = Path.Combine(animDir, clip.RefSubDir);
            if (!File.Exists(clipPath) || !Directory.Exists(refDir))
            {
                failures.Add($"{clip.FileName}(missing)");
                continue;
            }

            string[] refFiles = Directory.GetFiles(refDir, "*.png").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            List<RgbaImage> decoded = [];

            if (clip.IsAvis)
            {
                if (!Av1SoftwareImageCodec.Instance.TryDecodeAnimated(File.ReadAllBytes(clipPath), out AnimatedImage? anim, out string? err) || anim is null)
                {
                    failures.Add($"{clip.FileName}(avis:{err})");
                    continue;
                }
                foreach (ImageFrame f in anim.Frames) decoded.Add(f.Image);
            }
            else
            {
                if (!VideoReader.TryOpen(File.ReadAllBytes(clipPath), out VideoReader? vr, out string? err) || vr is null)
                {
                    failures.Add($"{clip.FileName}(vid:{err})");
                    continue;
                }
                using (vr)
                {
                    while (vr.TryReadNextFrame(out VideoFrame? vf)) decoded.Add(vf.Image);
                }
            }

            if (decoded.Count != refFiles.Length || decoded.Count == 0)
            {
                failures.Add($"{clip.FileName}(frames {decoded.Count}/{refFiles.Length})");
                continue;
            }

            bool clipOk = true;
            for (int i = 0; i < decoded.Count; i++)
            {
                totalFrames++;
                if (!TryLoadRefPng(refFiles[i], out RgbaImage? refImg, out _) || refImg is null) { clipOk = false; break; }
                PerceptualDiffStats st = PerceptualQualityMetrics.Compute(refImg.RgbaPixels, false, decoded[i].RgbaPixels, decoded[i].Width, decoded[i].Height, clip.HasAlpha);
                minPsnr = Math.Min(minPsnr, st.PsnrDb);
                if (st.ExactMismatchBytes == 0) exactFrames++;
                bool fOk = clip.IsAvis ? (st.PsnrDb >= 54.0 && st.MaxDiff <= 1) : (st.ExactMismatchBytes == 0);
                if (!fOk) { clipOk = false; break; }
            }
            if (!clipOk) failures.Add($"{clip.FileName}(diff)");
        }

        int passed = clips.Length - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{clips.Length} clips ({totalFrames} frames) PASS | bitExactFrames:{exactFrames}/{totalFrames} | minPSNR={FmtPsnr(minPsnr)}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, clips.Length, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    public static ConformanceSuiteReport VerifyHevcOfficialSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_Hevc_HeifSuite";
        const string std = "ITU-T H.265 (HEVC) & HEIF (ISO/IEC 23008-12)";
        const string reference = "libheif / libde265 & FFmpeg";

        string? realDir = ConformanceFidelityVerifier.ResolveFixtureDirectory("RealCodecs");
        if (realDir is null) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "Missing Fixtures/RealCodecs directory.");

        (string RelHeic, string RelRef, bool ExpectExact, double MinPsnr)[] staticVectors =
        [
            ("real_q70.heic", "real_q70.heic.ref.png", false, 45.0),
            ("real_lossless_444.heic", "real_lossless_444.heic.ref.png", true, 99.0),
            ("Hevc/hevc_10bit_main10.heic", "Hevc/hevc_10bit_main10.ref.png", false, 50.0),
            ("Hevc/hevc_grid.heic", "Hevc/hevc_grid.ref.png", true, 99.0),
            ("Hevc/hevc_alpha.heic", "Hevc/hevc_alpha.ref.png", true, 99.0)
        ];

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var failures = new List<string>();
        int exactCount = 0;
        double minPsnr = double.PositiveInfinity, minSsim = 1.0, maxDe = 0.0;
        string worstName = "";
        byte[]? worstRef = null, worstMo = null;
        int worstW = 0, worstH = 0;
        PerceptualDiffStats worstStats = default;

        foreach (var v in staticVectors)
        {
            string label = Path.GetFileNameWithoutExtension(v.RelHeic);
            string path = Path.Combine(realDir, v.RelHeic);
            string refPath = Path.Combine(realDir, v.RelRef);
            if (!File.Exists(path) || !File.Exists(refPath)) { failures.Add($"{label}(missing)"); continue; }

            if (!ImageCodec.TryDecode(File.ReadAllBytes(path), in swOpt, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{label}(dec:{err})");
                continue;
            }
            if (!TryLoadRefPng(refPath, out RgbaImage? refImg, out _) || refImg is null || refImg.Width != moImg.Width || refImg.Height != moImg.Height)
            {
                failures.Add($"{label}(ref/size)");
                continue;
            }

            bool hasAlpha = refImg.HasNonOpaqueAlpha || moImg.HasNonOpaqueAlpha;
            PerceptualDiffStats st = PerceptualQualityMetrics.Compute(refImg.RgbaPixels, false, moImg.RgbaPixels, moImg.Width, moImg.Height, hasAlpha);
            bool ok = v.ExpectExact ? st.ExactMismatchBytes == 0 : (st.PsnrDb >= v.MinPsnr && st.Ssim >= 0.995);
            if (st.ExactMismatchBytes == 0) exactCount++;
            minPsnr = Math.Min(minPsnr, st.PsnrDb);
            minSsim = Math.Min(minSsim, st.Ssim);
            maxDe = Math.Max(maxDe, st.MeanDeltaE2000);
            if (!ok) failures.Add(string.Create(CultureInfo.InvariantCulture, $"{label}(PSNR={FmtPsnr(st.PsnrDb)},diff={st.ExactMismatchBytes}B)"));

            if (!hasAlpha && (worstRef is null || st.PsnrDb < worstStats.PsnrDb))
            {
                worstName = label; worstRef = refImg.RgbaPixels; worstMo = moImg.RgbaPixels;
                worstW = moImg.Width; worstH = moImg.Height; worstStats = st;
            }
        }

        // 6-frame I/P/B reordered HEVC MP4 sequence
        int seqFrameCount = 6;
        string mp4Path = Path.Combine(realDir, "Hevc", "hevc_seq.mp4");
        if (File.Exists(mp4Path))
        {
            byte[] mp4Data = File.ReadAllBytes(mp4Path);
            if (IsoBmffTrackParser.TryParse(mp4Data, out IsoBmffMovieInfo? movie) &&
                movie?.PrimaryVisualTrack is { } track &&
                VideoCodecRegistry.TryCreateDecoder(track.CodecFourCc, out IVideoTrackDecoder? dec) &&
                dec is not null)
            {
                using (dec)
                {
                    var cfg = new VideoTrackConfig(track.CodecFourCc, track.Width, track.Height, track.CodecConfig ?? [], track.MatrixCoefficients, track.FullRange, track.HasColr);
                    bool cfgOk = dec.TryConfigure(cfg);
                    var decoded = new RgbaImage?[track.Samples.Count];
                    for (int i = 0; cfgOk && i < track.Samples.Count; i++)
                    {
                        IsoBmffTrackSample s = track.Samples[i];
                        if (dec.TryDecodeFrame(mp4Data.AsSpan((int)s.FileOffset, s.Length), out RgbaImage? fr))
                            decoded[i] = fr;
                    }
                    seqFrameCount = Math.Max(1, track.DisplayOrderIndices.Count);
                    for (int d = 0; d < track.DisplayOrderIndices.Count; d++)
                    {
                        RgbaImage? fr = decoded[track.DisplayOrderIndices[d]];
                        string fRefPath = Path.Combine(realDir, "Hevc", $"hevc_seq_f{d + 1}.ref.png");
                        if (fr is null || !TryLoadRefPng(fRefPath, out RgbaImage? fRef, out _) || fRef is null)
                        {
                            failures.Add($"hevc_seq_f{d + 1}(missing/dec)");
                            continue;
                        }
                        PerceptualDiffStats st = PerceptualQualityMetrics.Compute(fRef.RgbaPixels, false, fr.RgbaPixels, fr.Width, fr.Height, false);
                        minPsnr = Math.Min(minPsnr, st.PsnrDb);
                        minSsim = Math.Min(minSsim, st.Ssim);
                        maxDe = Math.Max(maxDe, st.MeanDeltaE2000);
                        if (st.PsnrDb < 42.0 || st.Ssim < 0.990)
                            failures.Add(string.Create(CultureInfo.InvariantCulture, $"hevc_seq_f{d + 1}(PSNR={FmtPsnr(st.PsnrDb)})"));
                    }
                }
            }
            else
            {
                failures.Add("hevc_seq.mp4(open)");
            }
        }
        else
        {
            failures.Add("hevc_seq.mp4(missing)");
        }

        if (worstRef is not null && worstMo is not null)
        {
            exporter.ExportTriptych("conformance_hevc_worst", $"HEIF/HEVC Conformance Worst: {worstName}", worstRef, false, worstMo, worstW, worstH, false, worstStats, failures.Count == 0 ? "PASS" : "FAIL");
        }

        int total = staticVectors.Length + seqFrameCount;
        int passed = total - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{total} PASS (5 HEIC + 6 I/P/B MP4 frames) | bitExact:{exactCount} | minPSNR={FmtPsnr(minPsnr)} minSSIM={minSsim:F4} maxAvgΔE={maxDe:F3}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, total, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    public static ConformanceSuiteReport VerifyJxlOfficialSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_Jxl_Iso18181Suite";
        const string std = "ISO/IEC 18181-1 (JPEG XL Modular & VarDCT)";
        const string reference = "libjxl 0.7.0 (cjxl / djxl)";

        string? realDir = ConformanceFidelityVerifier.ResolveFixtureDirectory("RealCodecs");
        if (realDir is null) return new ConformanceSuiteReport(name, std, reference, 0, 0, "FAIL", "Missing Fixtures/RealCodecs directory.");

        (string RelJxl, string RelRef, bool ExpectBitExact, double MinPsnr)[] staticVectors =
        [
            ("real_lossless.jxl", "real_lossless.jxl.ref.png", true, 99.0),
            ("Jxl/container_lossless.jxl", "Jxl/container_lossless.ref.png", true, 99.0),
            ("Jxl/grayscale_lossless.jxl", "Jxl/grayscale_lossless.ref.png", true, 99.0),
            ("Jxl/lossless_rgba.jxl", "Jxl/lossless_rgba.ref.png", true, 99.0),
            ("Jxl/modular_rgba_lossless_e1.jxl", "Jxl/modular_rgba_lossless_e1.ref.png", true, 99.0),
            ("Jxl/odd_dims.jxl", "Jxl/odd_dims.ref.png", true, 99.0),
            ("Jxl/modular_lossy.jxl", "Jxl/modular_lossy.ref.png", false, 45.0),
            ("real_lossy.jxl", "real_lossy.jxl.ref.png", false, 90.0),
            ("Jxl/vardct_d05.jxl", "Jxl/vardct_d05.ref.png", false, 90.0),
            ("Jxl/vardct_d10.jxl", "Jxl/vardct_d10.ref.png", false, 90.0),
            ("Jxl/vardct_d30.jxl", "Jxl/vardct_d30.ref.png", false, 90.0),
            ("Jxl/vardct_e7_allstrat.jxl", "Jxl/vardct_e7_allstrat.ref.png", false, 90.0),
            ("Jxl/vardct_epf3.jxl", "Jxl/vardct_epf3.ref.png", false, 90.0),
            ("Jxl/vardct_large.jxl", "Jxl/vardct_large.ref.png", false, 90.0),
            ("Jxl/vardct_multigroup.jxl", "Jxl/vardct_multigroup.ref.png", false, 90.0),
            ("Jxl/vardct_rgba.jxl", "Jxl/vardct_rgba.ref.png", false, 90.0)
        ];

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var failures = new List<string>();
        int exactCount = 0;
        double minVarDctPsnr = double.PositiveInfinity, minModularLossyPsnr = double.PositiveInfinity, minSsim = 1.0, maxDe = 0.0;
        string worstName = "";
        byte[]? worstRef = null, worstMo = null;
        int worstW = 0, worstH = 0;
        bool worstAlpha = false;
        PerceptualDiffStats worstStats = default;

        foreach (var v in staticVectors)
        {
            string label = Path.GetFileNameWithoutExtension(v.RelJxl);
            string path = Path.Combine(realDir, v.RelJxl);
            string refPath = Path.Combine(realDir, v.RelRef);
            if (!File.Exists(path) || !File.Exists(refPath)) { failures.Add($"{label}(missing)"); continue; }

            if (!ImageCodec.TryDecode(File.ReadAllBytes(path), in swOpt, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{label}(dec:{err})");
                continue;
            }
            if (!TryLoadRefPng(refPath, out RgbaImage? refImg, out _) || refImg is null || refImg.Width != moImg.Width || refImg.Height != moImg.Height)
            {
                failures.Add($"{label}(ref/size)");
                continue;
            }

            bool hasAlpha = refImg.HasNonOpaqueAlpha || moImg.HasNonOpaqueAlpha;
            PerceptualDiffStats st = PerceptualQualityMetrics.Compute(refImg.RgbaPixels, false, moImg.RgbaPixels, moImg.Width, moImg.Height, hasAlpha);
            if (st.ExactMismatchBytes == 0) exactCount++;
            bool ok = v.ExpectBitExact ? st.ExactMismatchBytes == 0 : (st.PsnrDb >= v.MinPsnr && st.Ssim >= 0.995);
            if (label == "modular_lossy") minModularLossyPsnr = Math.Min(minModularLossyPsnr, st.PsnrDb);
            else if (!v.ExpectBitExact) minVarDctPsnr = Math.Min(minVarDctPsnr, st.PsnrDb);
            minSsim = Math.Min(minSsim, st.Ssim);
            maxDe = Math.Max(maxDe, st.MeanDeltaE2000);
            if (!ok) failures.Add(string.Create(CultureInfo.InvariantCulture, $"{label}(PSNR={FmtPsnr(st.PsnrDb)},max={st.MaxDiff},diff={st.ExactMismatchBytes}B)"));

            if (label == "vardct_multigroup" || worstRef is null)
            {
                worstName = label; worstRef = refImg.RgbaPixels; worstMo = moImg.RgbaPixels;
                worstW = moImg.Width; worstH = moImg.Height; worstAlpha = hasAlpha; worstStats = st;
            }
        }

        // Animated 3-frame JXL
        int animFramesExpected = 3;
        string animPath = Path.Combine(realDir, "Jxl", "anim_3frames.jxl");
        string? animErr = null;
        if (File.Exists(animPath) && JxlSoftwareImageCodec.Instance.TryDecodeAnimated(File.ReadAllBytes(animPath), out AnimatedImage? anim, out animErr) && anim is not null && anim.Frames.Count == animFramesExpected)
        {
            for (int f = 0; f < animFramesExpected; f++)
            {
                string fRefPath = Path.Combine(realDir, "Jxl", "anim_3frames_ref", $"frame_{f + 1:D2}.png");
                if (!TryLoadRefPng(fRefPath, out RgbaImage? fRef, out _) || fRef is null)
                {
                    failures.Add($"anim_f{f + 1}(ref)");
                    continue;
                }
                PerceptualDiffStats st = PerceptualQualityMetrics.Compute(fRef.RgbaPixels, false, anim.Frames[f].Image.RgbaPixels, fRef.Width, fRef.Height, fRef.HasNonOpaqueAlpha);
                if (st.ExactMismatchBytes == 0) exactCount++;
                else failures.Add($"anim_f{f + 1}(diff={st.ExactMismatchBytes}B)");
            }
        }
        else
        {
            failures.Add($"anim_3frames({animErr ?? "missing"})");
        }

        if (worstRef is not null && worstMo is not null)
        {
            exporter.ExportTriptych("conformance_jxl_vardct_multigroup", $"JPEG XL ISO/IEC 18181-1 VarDCT: {worstName}", worstRef, false, worstMo, worstW, worstH, worstAlpha, worstStats, failures.Count == 0 ? "PASS" : "FAIL");
        }

        int total = staticVectors.Length + animFramesExpected;
        int passed = total - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{total} PASS | bitExact:{exactCount}/{total} | VarDCT minPSNR={FmtPsnr(minVarDctPsnr)} | ModLossy={FmtPsnr(minModularLossyPsnr)} minSSIM={minSsim:F5} maxAvgΔE={maxDe:F3}");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, total, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    public static ConformanceSuiteReport VerifyDngConformanceSuite(VisualDiffExporter exporter)
    {
        const string name = "Conformance_Dng_TiffEpSuite";
        const string std = "Adobe DNG 1.4 / ISO 12234-2 (TIFF-EP)";
        const string reference = "DNG 1.4 Spec & ITU-T T.81 SOF3";

        var swOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly);
        var failures = new List<string>();
        const int totalVectors = 7;

        RgbaImage scene = CreateSmoothPhotographicScene(128, 96);

        // 1. Bayer CFA 16-bit RAW encode -> Malvar-He-Cutler 5x5 demosaic decode
        byte[] bayerDng = NextGenImageCodec.EncodeDng(scene.Pixels, 128, 96, bayerCfa: true, useDeflate: false, bigEndian: false, orientation: 1);
        PerceptualDiffStats bayerStats = default;
        RgbaImage? bayerImg = null;
        string? bayerErr = null;
        bool okBayer = ImageCodec.DetectFormat(bayerDng) == ImageFormat.Dng &&
                       ImageCodec.TryDecode(bayerDng, in swOpt, out bayerImg, out _, out bayerErr) &&
                       bayerImg is not null && bayerImg.Width == 128 && bayerImg.Height == 96;
        if (okBayer)
        {
            bayerStats = PerceptualQualityMetrics.Compute(scene.RgbaPixels, false, bayerImg!.RgbaPixels, 128, 96, false);
            if (bayerStats.PsnrDb < 30.0 || bayerStats.Ssim < 0.920) okBayer = false;
            exporter.ExportTriptych("conformance_dng_bayer", "Adobe DNG 1.4 Bayer CFA Demosaic", scene.RgbaPixels, false, bayerImg.RgbaPixels, 128, 96, false, bayerStats, okBayer ? "PASS" : "FAIL");
        }
        if (!okBayer) failures.Add($"bayer_cfa({bayerErr ?? $"PSNR={FmtPsnr(bayerStats.PsnrDb)}"})");

        // 2. LinearRaw (SamplesPerPixel=3) 16-bit encode -> decode
        byte[] linearDng = NextGenImageCodec.EncodeDng(scene.Pixels, 128, 96, bayerCfa: false, useDeflate: false, bigEndian: false, orientation: 1);
        PerceptualDiffStats linearStats = default;
        RgbaImage? linearImg = null;
        string? linErr = null;
        bool okLinear = ImageCodec.TryDecode(linearDng, in swOpt, out linearImg, out _, out linErr) &&
                        linearImg is not null && linearImg.Width == 128 && linearImg.Height == 96;
        if (okLinear)
        {
            linearStats = PerceptualQualityMetrics.Compute(scene.RgbaPixels, false, linearImg!.RgbaPixels, 128, 96, false);
            if (linearStats.PsnrDb < 48.0 || linearStats.Ssim < 0.999) okLinear = false;
        }
        if (!okLinear) failures.Add($"linear_raw({linErr ?? $"PSNR={FmtPsnr(linearStats.PsnrDb)}"})");

        // 3. Deflate + Big-Endian (MM) TIFF-EP
        byte[] deflateBeDng = NextGenImageCodec.EncodeDng(scene.Pixels, 128, 96, bayerCfa: false, useDeflate: true, bigEndian: true, orientation: 1);
        bool okDeflateBe = ImageCodec.TryDecode(deflateBeDng, in swOpt, out RgbaImage? dbeImg, out _, out string? dbeErr) &&
                           dbeImg is not null &&
                           PerceptualQualityMetrics.Compute(scene.RgbaPixels, false, dbeImg.RgbaPixels, 128, 96, false).PsnrDb >= 48.0;
        if (!okDeflateBe) failures.Add($"deflate_be({dbeErr ?? "psnr"})");

        // 4. EXIF Orientation=6 (90° CW) dimension sniffing + pixel rotation
        byte[] rotDng = NextGenImageCodec.EncodeDng(scene.Pixels, 128, 96, bayerCfa: false, orientation: 6);
        bool okRot = ImageCodec.TryReadHeader(rotDng, out ImageHeaderInfo rotHdr) &&
                     rotHdr.Format == ImageFormat.Dng && rotHdr.Width == 96 && rotHdr.Height == 128 &&
                     ImageCodec.TryDecode(rotDng, in swOpt, out RgbaImage? rotImg, out _, out _) &&
                     rotImg is not null && rotImg.Width == 96 && rotImg.Height == 128;
        if (!okRot) failures.Add("exif_orient6");

        // 5. 16-bit High-Bit-Depth Pixmap (Rgba16161616)
        bool okPm16 = ImageCodec.TryDecodePixmap(linearDng, in swOpt, out Pixmap? pm16, out _, out string? pmErr) &&
                      pm16 is not null && pm16.Info.Format == PixelFormat.Rgba16161616 &&
                      pm16.Width == 128 && pm16.Height == 96;
        if (!okPm16) failures.Add($"pixmap16({pmErr ?? "fmt"})");

        // 6. ITU-T T.81 SOF3 Lossless JPEG (Compression=7) RAW strip decode
        byte[] sof3Dng = BuildMinimalSof3Dng();
        bool okSof3 = ImageCodec.TryDecode(sof3Dng, in swOpt, out RgbaImage? sof3Img, out _, out string? sof3Err) &&
                      sof3Img is not null && sof3Img.Width == 4 && sof3Img.Height == 4 &&
                      sof3Img.RgbaPixels[0] is >= 180 and <= 196;
        if (!okSof3) failures.Add($"sof3_lossless({sof3Err ?? "val"})");

        // 7. ImageCodecReader zero-decode header + subset crop
        bool okSubset = ImageCodecReader.TryCreate(linearDng, out ImageCodecReader? reader) &&
                        reader is not null && reader.Format == ImageFormat.Dng && reader.Width == 128 &&
                        reader.TryGetPixels(out RgbaImage? sub, subset: new RectI(16, 12, 48, 32)) &&
                        sub is not null && sub.Width == 48 && sub.Height == 32;
        if (!okSubset) failures.Add("subset_reader");

        int passed = totalVectors - failures.Count;
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{passed}/{totalVectors} PASS | BayerCFA PSNR={FmtPsnr(bayerStats.PsnrDb)} SSIM={bayerStats.Ssim:F4} | LinearRaw PSNR={FmtPsnr(linearStats.PsnrDb)} | DeflateBE+Orient6+16bitPixmap+SOF3+Subset OK");
        if (failures.Count > 0) summary += " | FAIL: " + string.Join(", ", failures);
        return new ConformanceSuiteReport(name, std, reference, totalVectors, passed, failures.Count == 0 ? "PASS" : "FAIL", summary);
    }

    private static RgbaImage CreateSmoothPhotographicScene(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            double ny = y / (double)Math.Max(1, height - 1);
            for (int x = 0; x < width; x++)
            {
                double nx = x / (double)Math.Max(1, width - 1);
                double dx = nx - 0.5;
                double dy = ny - 0.45;
                double glow = Math.Exp(-((dx * dx) + (dy * dy)) * 6.5);
                double r = 28.0 + (175.0 * nx) + (45.0 * glow);
                double g = 34.0 + (155.0 * ny) + (50.0 * glow) + (20.0 * Math.Sin(nx * Math.PI * 2.0));
                double b = 45.0 + (165.0 * (1.0 - nx)) + (35.0 * Math.Cos(ny * Math.PI * 1.5));
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
                rgba[o + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                rgba[o + 2] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
                rgba[o + 3] = 255;
            }
        }
        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
    }

    private static bool TryLoadRefPng(string path, out RgbaImage? image, out string? error)
    {
        image = null;
        error = null;
        if (!CrossTargetDataFactory.TryDecodeSkiaRgbaDirect(path, out int width, out int height, out bool hasAlpha, out byte[]? rgba) || rgba is null)
        {
            error = "SKCodec decode returned null";
            return false;
        }
        image = new RgbaImage(width, height, rgba, hasAlpha && RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
        return true;
    }

    private static byte[] BuildMinimalSof3Dng()
    {
        byte[] sof3Jpeg =
        [
            0xFF, 0xD8,
            0xFF, 0xC3, 0x00, 0x0A, 0x08, 0x00, 0x04, 0x00, 0x04, 0x01,
            0x01, 0x11,
            0xFF, 0xC4, 0x00, 0x14, 0x00,
            0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00,
            0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x01, 0x00, 0x00,
            0x00, 0x00,
            0xFF, 0xD9
        ];

        const ushort tagCount = 11;
        int ifdOffset = 8;
        int stripOffset = ifdOffset + 2 + (tagCount * 12) + 4;
        using var ms = new MemoryStream(stripOffset + sof3Jpeg.Length);
        ms.Write("II\x2A\x00"u8);
        WriteU32Le(ms, (uint)ifdOffset);
        WriteU16Le(ms, tagCount);

        void WriteTag(ushort tag, ushort type, uint count, uint val)
        {
            WriteU16Le(ms, tag); WriteU16Le(ms, type); WriteU32Le(ms, count); WriteU32Le(ms, val);
        }

        WriteTag(0x0100, 4, 1, 4);
        WriteTag(0x0101, 4, 1, 4);
        WriteTag(0x0102, 3, 1, 8);
        WriteTag(0x0103, 3, 1, 7);
        WriteTag(0x0106, 3, 1, 34892);
        WriteTag(0x0111, 4, 1, (uint)stripOffset);
        WriteTag(0x0115, 3, 1, 1);
        WriteTag(0x0116, 4, 1, 4);
        WriteTag(0x0117, 4, 1, (uint)sof3Jpeg.Length);
        WriteTag(0xC612, 1, 4, 0x00000401);
        WriteTag(0xC61D, 4, 1, 255);
        WriteU32Le(ms, 0);
        ms.Write(sof3Jpeg);
        return ms.ToArray();

        static void WriteU16Le(MemoryStream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
        static void WriteU32Le(MemoryStream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    }

    private static string FmtPsnr(double db) => ConformanceFidelityVerifier.FmtPsnr(db);
}

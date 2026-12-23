using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 以 Linux (WSL2) 官方參考工具（libavif/aom、libheif/x265、libjxl、libwebp）產生的真實檔案驗證解碼器相容性。
/// 參考圖由同一組官方解碼器（avifdec、heif-convert、djxl、dwebp）輸出，PSNR 用以量化差異。
/// Fixture 重新產生方式見 <c>Fixtures/RealCodecs/README.md</c>。
/// </summary>
[TestClass]
public sealed class RealWorldCodecConformanceTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RealCodecs", name);

    private static double Psnr(RgbaImage a, RgbaImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return 0;
        double sum = 0;
        int n = a.Width * a.Height;
        ReadOnlySpan<byte> pa = a.Pixels, pb = b.Pixels;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = pa[(i * 4) + c] - pb[(i * 4) + c];
                sum += d * d;
            }
        }
        double mse = sum / (n * 3.0);
        return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static (bool Ok, double Psnr, string Backend, string? Error) DecodeWithMode(
        string fixture, string reference, HardwareCodecMode mode)
    {
        HardwareAccelerationBootstrap.Register();
        byte[] encoded = File.ReadAllBytes(FixturePath(fixture));
        byte[] refBytes = File.ReadAllBytes(FixturePath(reference));
        if (!ImageCodec.TryDecode(refBytes, out RgbaImage? refImg, out string? refErr) || refImg is null)
            throw new InvalidOperationException($"Reference PNG decode failed: {refErr}");

        var opts = new CodecOptions(mode);
        bool ok = ImageCodec.TryDecode(encoded, in opts, out RgbaImage? img, out CodecExecutionInfo info, out string? err);
        if (!ok || img is null)
            return (false, -1, info.BackendName, err);

        return (true, Psnr(img, refImg), info.BackendName, null);
    }

    /// <summary>在 Linux 原生函式庫路徑（Auto 模式）驗證真實 AVIF/HEIC/JXL/WebP 檔案解碼品質與官方解碼器一致。</summary>
    [TestMethod]
    [DataRow("real_420.avif", "real_420.ref.png")]
    [DataRow("real_q60_420.avif", "real_q60_420.ref.png")]
    [DataRow("real_lossless_444.avif", "real_lossless_444.ref.png")]
    [DataRow("real_q70.heic", "real_q70.heic.ref.png")]
    [DataRow("real_lossless_444.heic", "real_lossless_444.heic.ref.png")]
    [DataRow("real_lossless.jxl", "real_lossless.jxl.ref.png")]
    [DataRow("real_lossy.jxl", "real_lossy.jxl.ref.png")]
    [DataRow("real_lossy_segments.webp", "real_lossy_segments.ref.png")]
    public void Given_RealWorldCodecFile_When_DecodingWithLinuxNativeCodecs_Then_MatchesOfficialDecoder(string fixture, string reference)
    {
        if (!OperatingSystem.IsLinux() || AndroidHostEnvironment.IsAndroidRuntime())
        {
            Assert.Inconclusive("Linux native codec conformance test runs on desktop Linux/WSL2.");
        }

        // Arrange & Act
        var result = DecodeWithMode(fixture, reference, HardwareCodecMode.Auto);

        // Assert
        Assert.IsTrue(result.Ok, $"{fixture} failed on {result.Backend}: {result.Error}");
        Assert.AreEqual("Linux.NativeCodecs", result.Backend);
        Assert.IsTrue(result.Psnr >= 35, $"{fixture}: PSNR={result.Psnr:F2} dB on {result.Backend}");
    }

    /// <summary>驗證純託管 C# NativeAOT VP8 解碼器（SoftwareOnly）可正確解碼 libwebp 含 4 segment 的真實有損 WebP。</summary>
    [TestMethod]
    public void Given_RealLossyWebpWithSegments_When_DecodingSoftwareOnly_Then_MatchesDwebpOutput()
    {
        // Arrange & Act
        var result = DecodeWithMode("real_lossy_segments.webp", "real_lossy_segments.ref.png", HardwareCodecMode.SoftwareOnly);

        // Assert
        Assert.IsTrue(result.Ok, $"real_lossy_segments.webp failed: {result.Error}");
        Assert.AreEqual("Morion.Graphics.Software", result.Backend);
        Assert.IsTrue(result.Psnr >= 35, $"real_lossy_segments.webp: SoftwareOnly PSNR={result.Psnr:F2} dB");
    }

    /// <summary>驗證純託管 C# NativeAOT AV1 解碼器（SoftwareOnly）可正確解碼 libavif 真實 AVIF 檔案。</summary>
    [TestMethod]
    [DataRow("real_420.avif", "real_420.ref.png")]
    [DataRow("real_q60_420.avif", "real_q60_420.ref.png")]
    [DataRow("real_lossless_444.avif", "real_lossless_444.ref.png")]
    public void Given_RealAvifFile_When_DecodingSoftwareOnly_Then_MatchesOfficialDav1dOutput(string fixture, string reference)
    {
        // Arrange & Act
        var result = DecodeWithMode(fixture, reference, HardwareCodecMode.SoftwareOnly);

        // Assert
        Assert.IsTrue(result.Ok, $"{fixture} failed: {result.Error}");
        Assert.AreEqual("Morion.Graphics.Software", result.Backend);
        Assert.IsTrue(result.Psnr >= 50, $"{fixture}: SoftwareOnly PSNR={result.Psnr:F2} dB");
    }

    /// <summary>驗證純託管外掛解碼器（SoftwareOnly）可精準解碼外部真實 HEIC 檔案並與官方 libde265 參考輸出一致。</summary>
    [TestMethod]
    [DataRow("real_q70.heic", "real_q70.heic.ref.png", 45.0)]
    [DataRow("real_lossless_444.heic", "real_lossless_444.heic.ref.png", 55.0)]
    public void Given_RealHeicFile_When_DecodingSoftwareOnly_Then_MatchesOfficialLibde265Output(string fixture, string reference, double minPsnr)
    {
        // Arrange
        HardwareCodecMode mode = HardwareCodecMode.SoftwareOnly;

        // Act
        var result = DecodeWithMode(fixture, reference, mode);

        // Assert
        Assert.IsTrue(result.Ok, $"{fixture} failed: {result.Error}");
        Assert.AreEqual("Morion.Graphics.Software", result.Backend);
        Assert.IsTrue(result.Psnr >= minPsnr, $"{fixture}: SoftwareOnly PSNR={result.Psnr:F2} dB (expected >= {minPsnr:F0} dB)");
    }

    /// <summary>驗證純託管外掛解碼器（SoftwareOnly）可正確解碼外部真實 JXL 檔案並與官方 djxl 參考輸出一致。</summary>
    [TestMethod]
    [DataRow("real_lossless.jxl", "real_lossless.jxl.ref.png", 55.0)]
    [DataRow("real_lossy.jxl", "real_lossy.jxl.ref.png", 40.0)]
    public void Given_RealJxlFile_When_DecodingSoftwareOnly_Then_MatchesOfficialDjxlOutput(string fixture, string reference, double minPsnr)
    {
        // Arrange
        HardwareCodecMode mode = HardwareCodecMode.SoftwareOnly;

        // Act
        var result = DecodeWithMode(fixture, reference, mode);

        // Assert
        Assert.IsTrue(result.Ok, $"{fixture} failed: {result.Error}");
        Assert.AreEqual("Morion.Graphics.Software", result.Backend);
        Assert.IsTrue(result.Psnr >= minPsnr, $"{fixture}: SoftwareOnly PSNR={result.Psnr:F2} dB (expected >= {minPsnr:F0} dB)");
    }
}

using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 公開標準一致性測試套件（libjpeg-turbo / IJG 10 筆 JPEG 與 Google libwebp-test-data 24 筆 WebP 測試向量）。
/// </summary>
[TestClass]
public sealed class CodecConformanceTests
{
    private static readonly CodecOptions SoftwareOnly = new(HardwareCodecMode.SoftwareOnly);

    /// <summary>
    /// 驗證全部 10 筆 IJG / libjpeg-turbo 官方 JPEG 測試向量（4:2:0、4:2:2、4:4:4、灰階、Progressive、Restart）皆能精確解碼且 PSNR 達 55 dB 以上。
    /// </summary>
    [TestMethod]
    public void Given_AllOfficialJpegConformanceVectors_When_DecodeSoftwareOnly_Then_AllPassStrictPsnrAndMae()
    {
        // Arrange
        string dir = ResolveFixtureDirectory("Jpeg");
        string[] files = Directory.GetFiles(dir, "*.jpg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        var failures = new List<string>();

        // Act
        foreach (string file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            byte[] refBytes = File.ReadAllBytes(Path.Combine(dir, name + ".ref.png"));
            byte[] jpgBytes = File.ReadAllBytes(file);
            if (!ImageCodec.TryDecode(refBytes, in SoftwareOnly, out RgbaImage? refImg, out _, out string? refErr) || refImg is null)
            {
                failures.Add($"{name}: ref decode failed ({refErr})");
                continue;
            }
            if (!ImageCodec.TryDecode(jpgBytes, in SoftwareOnly, out RgbaImage? moImg, out _, out string? err) || moImg is null)
            {
                failures.Add($"{name}: decode failed ({err})");
                continue;
            }
            (double psnr, double mae, _) = ComputeRgbDiff(refImg, moImg);
            if (refImg.Width != moImg.Width || refImg.Height != moImg.Height || psnr < 55.0 || mae > 0.5)
            {
                failures.Add($"{name}: PSNR={psnr:F2}dB MAE={mae:F3}");
            }
        }

        // Assert
        Assert.AreEqual(10, files.Length);
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
    }

    /// <summary>
    /// 驗證 4:2:0 色度子採樣測試向量 testorig.jpg 經雙線性 fancy upsampling 解碼後可達 60 dB 以上。
    /// </summary>
    [TestMethod]
    public void Given_OfficialIjg420TestOrigJpeg_When_DecodeSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        (byte[] jpgBytes, RgbaImage refImg) = LoadVectorAndReference("Jpeg", "testorig.jpg");

        // Act
        bool ok = ImageCodec.TryDecode(jpgBytes, in SoftwareOnly, out RgbaImage? decoded, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        (double psnr, double mae, _) = ComputeRgbDiff(refImg, decoded);
        Assert.IsTrue(psnr >= 60.0, $"testorig PSNR too low: {psnr:F2} dB");
        Assert.IsTrue(mae <= 0.25, $"testorig MAE too high: {mae:F3}");
    }

    /// <summary>
    /// 驗證 4:2:2 色度子採樣測試向量 ijg_422_q85.jpg 經 h2v1 fancy upsampling 解碼後可達 60 dB 以上。
    /// </summary>
    [TestMethod]
    public void Given_OfficialIjg422Jpeg_When_DecodeSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        (byte[] jpgBytes, RgbaImage refImg) = LoadVectorAndReference("Jpeg", "ijg_422_q85.jpg");

        // Act
        bool ok = ImageCodec.TryDecode(jpgBytes, in SoftwareOnly, out RgbaImage? decoded, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        (double psnr, double mae, _) = ComputeRgbDiff(refImg, decoded);
        Assert.IsTrue(psnr >= 60.0, $"ijg_422_q85 PSNR too low: {psnr:F2} dB");
        Assert.IsTrue(mae <= 0.25, $"ijg_422_q85 MAE too high: {mae:F3}");
    }

    /// <summary>
    /// 驗證全部 24 筆純 VP8L 無損 WebP 向量（含 5 筆官方向量與 19 筆 cwebp 迴歸語料）解碼後與 dwebp 參考圖維持 0 位元組誤差。
    /// </summary>
    [TestMethod]
    public void Given_AllOfficialVp8lLosslessWebpVectors_When_DecodeSoftwareOnly_Then_ZeroByteMismatch()
    {
        // Arrange
        string dir = ResolveFixtureDirectory("WebP");
        string[] files = Directory.GetFiles(dir, "*.webp")
            .Where(f => IsPureLosslessVp8L(File.ReadAllBytes(f)))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var failures = new List<string>();

        // Act
        foreach (string file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            byte[] refBytes = File.ReadAllBytes(Path.Combine(dir, name + ".ref.png"));
            byte[] webpBytes = File.ReadAllBytes(file);
            _ = ImageCodec.TryDecode(refBytes, in SoftwareOnly, out RgbaImage? refImg, out _, out _);
            bool ok = ImageCodec.TryDecode(webpBytes, in SoftwareOnly, out RgbaImage? moImg, out _, out string? err);
            if (!ok || refImg is null || moImg is null)
            {
                failures.Add($"{name}: decode failed ({err})");
                continue;
            }
            long mismatch = CountMismatchBytes(refImg, moImg);
            if (mismatch != 0)
            {
                failures.Add($"{name}: mismatch={mismatch}B");
            }
        }

        // Assert
        Assert.AreEqual(24, files.Length);
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
    }

    /// <summary>
    /// 驗證全部 19 筆官方有損 VP8 / VP8X+ALPH WebP 測試向量（含 B_VL_PRED、(0,0) 邊界與 ALPH filters 0..3）皆達 50 dB 以上。
    /// </summary>
    [TestMethod]
    public void Given_AllOfficialLossyAndAlphaWebpVectors_When_DecodeSoftwareOnly_Then_AllPassStrictPsnr()
    {
        // Arrange
        string dir = ResolveFixtureDirectory("WebP");
        string[] files = Directory.GetFiles(dir, "*.webp")
            .Where(f => !IsPureLosslessVp8L(File.ReadAllBytes(f)))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var failures = new List<string>();

        // Act
        foreach (string file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            byte[] refBytes = File.ReadAllBytes(Path.Combine(dir, name + ".ref.png"));
            byte[] webpBytes = File.ReadAllBytes(file);
            _ = ImageCodec.TryDecode(refBytes, in SoftwareOnly, out RgbaImage? refImg, out _, out _);
            bool ok = ImageCodec.TryDecode(webpBytes, in SoftwareOnly, out RgbaImage? moImg, out _, out string? err);
            if (!ok || refImg is null || moImg is null)
            {
                failures.Add($"{name}: decode failed ({err})");
                continue;
            }
            (double psnr, _, _) = ComputeRgbaDiff(refImg, moImg);
            if (refImg.Width != moImg.Width || refImg.Height != moImg.Height || psnr < 50.0)
            {
                failures.Add($"{name}: PSNR={psnr:F2}dB");
            }
        }

        // Assert
        Assert.AreEqual(19, files.Length);
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
    }

    /// <summary>
    /// 驗證 RFC 9649 VP8X+ALPH（VP8L 壓縮 + filter 3）官方向量 lossy_alpha1.webp 正確標記透明通道並高保真解碼。
    /// </summary>
    [TestMethod]
    public void Given_OfficialLossyAlphaWebpVector_When_DecodeSoftwareOnly_Then_PreservesNonOpaqueAlphaAndHighPsnr()
    {
        // Arrange
        (byte[] webpBytes, RgbaImage refImg) = LoadVectorAndReference("WebP", "lossy_alpha1.webp");

        // Act
        bool ok = ImageCodec.TryDecode(webpBytes, in SoftwareOnly, out RgbaImage? decoded, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(decoded.HasNonOpaqueAlpha);
        (double psnr, _, _) = ComputeRgbaDiff(refImg, decoded);
        Assert.IsTrue(psnr >= 55.0, $"lossy_alpha1 PSNR too low: {psnr:F2} dB");
    }

    /// <summary>
    /// 驗證 RFC 6386 VP8 基準向量 vp80-01-intra-1400.webp（涵蓋 B_VL_PRED 與複雜 B_PRED）解碼後 PSNR 達 55 dB 以上。
    /// </summary>
    [TestMethod]
    public void Given_OfficialVp8Intra1400Vector_When_DecodeSoftwareOnly_Then_MatchesReferenceWithHighPsnr()
    {
        // Arrange
        (byte[] webpBytes, RgbaImage refImg) = LoadVectorAndReference("WebP", "vp80-01-intra-1400.webp");

        // Act
        bool ok = ImageCodec.TryDecode(webpBytes, in SoftwareOnly, out RgbaImage? decoded, out _, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        (double psnr, double mae, _) = ComputeRgbDiff(refImg, decoded);
        Assert.IsTrue(psnr >= 55.0, $"vp80-01-intra-1400 PSNR too low: {psnr:F2} dB");
        Assert.IsTrue(mae <= 0.2, $"vp80-01-intra-1400 MAE too high: {mae:F3}");
    }

    /// <summary>
    /// 驗證截斷的 JPEG 標頭會安全回傳解碼失敗而非拋出例外（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_TruncatedJpegHeader_When_DecodeSoftwareOnly_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] truncatedJpeg = [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08];

        // Act
        bool ok = ImageCodec.TryDecode(truncatedJpeg, in SoftwareOnly, out RgbaImage? decoded, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// 驗證無效同步碼的 VP8 WebP 位元流會安全回傳解碼失敗而非拋出例外（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_InvalidVp8SyncCodeWebp_When_DecodeSoftwareOnly_Then_ReturnsFalseWithError()
    {
        // Arrange
        byte[] badWebp =
        [
            (byte)'R', (byte)'I', (byte)'F', (byte)'F', 22, 0, 0, 0,
            (byte)'W', (byte)'E', (byte)'B', (byte)'P',
            (byte)'V', (byte)'P', (byte)'8', (byte)' ', 10, 0, 0, 0,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00
        ];

        // Act
        bool ok = ImageCodec.TryDecode(badWebp, in SoftwareOnly, out RgbaImage? decoded, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(decoded);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    private static (byte[] VectorBytes, RgbaImage RefImage) LoadVectorAndReference(string subFolder, string fileName)
    {
        string dir = ResolveFixtureDirectory(subFolder);
        byte[] vectorBytes = File.ReadAllBytes(Path.Combine(dir, fileName));
        string refName = Path.GetFileNameWithoutExtension(fileName) + ".ref.png";
        byte[] refPng = File.ReadAllBytes(Path.Combine(dir, refName));
        bool refOk = ImageCodec.TryDecode(refPng, in SoftwareOnly, out RgbaImage? refImg, out _, out string? err);
        Assert.IsTrue(refOk && refImg is not null, $"Reference decode failed for {refName}: {err}");
        return (vectorBytes, refImg);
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

    private static long CountMismatchBytes(RgbaImage a, RgbaImage b)
    {
        if (a.Width != b.Width || a.Height != b.Height || a.RgbaPixels.Length != b.RgbaPixels.Length)
            return long.MaxValue;
        long diff = 0;
        for (int i = 0; i < a.RgbaPixels.Length; i++)
        {
            if (a.RgbaPixels[i] != b.RgbaPixels[i]) diff++;
        }
        return diff;
    }

    private static (double PsnrDb, double Mae, int MaxDiff) ComputeRgbDiff(RgbaImage a, RgbaImage b) =>
        ComputeDiffCore(a, b, includeAlpha: false);

    private static (double PsnrDb, double Mae, int MaxDiff) ComputeRgbaDiff(RgbaImage a, RgbaImage b) =>
        ComputeDiffCore(a, b, includeAlpha: true);

    private static (double PsnrDb, double Mae, int MaxDiff) ComputeDiffCore(RgbaImage a, RgbaImage b, bool includeAlpha)
    {
        int len = Math.Min(a.RgbaPixels.Length, b.RgbaPixels.Length);
        double sqSum = 0.0;
        long absSum = 0;
        int maxDiff = 0;
        long count = 0;
        for (int i = 0; i < len; i += 4)
        {
            int chCount = includeAlpha ? 4 : 3;
            for (int c = 0; c < chCount; c++)
            {
                int d = Math.Abs(a.RgbaPixels[i + c] - b.RgbaPixels[i + c]);
                sqSum += d * d;
                absSum += d;
                if (d > maxDiff) maxDiff = d;
                count++;
            }
        }
        double mse = count > 0 ? sqSum / count : 0.0;
        double psnr = mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        double mae = count > 0 ? (double)absSum / count : 0.0;
        return (psnr, mae, maxDiff);
    }

    private static string ResolveFixtureDirectory(string subFolder)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "Fixtures", "Conformance", subFolder);
            if (Directory.Exists(candidate)) return candidate;
            string repoCandidate = Path.Combine(dir.FullName, "tests", "Morion.Graphics.Tests", "Fixtures", "Conformance", subFolder);
            if (Directory.Exists(repoCandidate)) return repoCandidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Conformance fixture folder not found: {subFolder}");
    }
}

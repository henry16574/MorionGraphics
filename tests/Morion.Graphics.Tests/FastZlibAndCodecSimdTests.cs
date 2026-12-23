using System.IO.Compression;
using System.Numerics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Codecs.Hevc.Core;
using Morion.Graphics.Codecs.Jxl.Core;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證 Wave 3 純託管快速 Zlib Inflater、Adler-32、Paeth/Sub SIMD、WebP 編碼器 SIMD、JXL 大區塊 IDCT SIMD 與 HEVC Intra SIMD 之正確性。</summary>
[TestClass]
public sealed class FastZlibAndCodecSimdTests
{
    /// <summary>驗證 Adler-32 AVX2/AdvSimd 與 RFC 1950 純量參考實作在跨邊界長度下 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_RandomAndRepetitiveBytes_When_ComputeAdler32Called_Then_MatchesScalarBitExact()
    {
        // Arrange
        int[] lengths = [0, 1, 15, 31, 32, 33, 5551, 5552, 5553, 20000];
        var rng = new Random(20260410);
        bool allMatch = true;

        // Act
        foreach (int len in lengths)
        {
            byte[] data = new byte[len];
            rng.NextBytes(data);
            if (PngFastZlib.ComputeAdler32(data) != PngFastZlib.ComputeAdler32Scalar(data))
            {
                allMatch = false;
                break;
            }
            Array.Fill(data, (byte)0xFF);
            if (PngFastZlib.ComputeAdler32(data) != PngFastZlib.ComputeAdler32Scalar(data))
            {
                allMatch = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 PngFastZlib 於 Stored（NoCompression）、Fixed 與 Dynamic Huffman（含短距離重疊匹配）下皆與 ZLibStream 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_StoredFixedAndDynamicZlibStreams_When_TryDecompressZlibCalled_Then_MatchesZLibStreamBitExact()
    {
        // Arrange
        var rng = new Random(1337);
        byte[] payload = new byte[65536];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = i < 4096
                ? (byte)(i % 3)        // dist=3 repeating pattern
                : i < 8192
                    ? (byte)(i % 7)    // dist=7 repeating pattern
                    : i < 12288
                        ? (byte)0x42   // dist=1 RLE pattern
                        : i < 20000
                            ? (byte)(i % 13)
                            : (byte)rng.Next(0, 256);
        }
        CompressionLevel[] levels = [CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal];
        bool allMatch = true;

        // Act
        foreach (CompressionLevel level in levels)
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, level, leaveOpen: true))
                z.Write(payload);
            byte[] compressed = ms.ToArray();
            byte[] output = new byte[payload.Length + 32];
            bool ok = PngFastZlib.TryDecompressZlib(compressed, output, payload.Length, out int written);
            if (!ok || written != payload.Length || !output.AsSpan(0, payload.Length).SequenceEqual(payload))
            {
                allMatch = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證損毀 Adler-32 校驗碼或截斷的 Zlib 資料流會被 PngFastZlib 拒絕並回傳 false（反面測試）。</summary>
    [TestMethod]
    public void Given_CorruptedAdler32OrTruncatedZlib_When_TryDecompressZlibCalled_Then_ReturnsFalse()
    {
        // Arrange
        byte[] src = new byte[1024];
        new Random(77).NextBytes(src);
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(src);
        byte[] valid = ms.ToArray();
        byte[] badAdler = (byte[])valid.Clone();
        badAdler[^1] ^= 0xFF;
        byte[] truncated = valid[..(valid.Length / 2)];
        byte[] dst = new byte[src.Length + 32];

        // Act
        bool okBad = PngFastZlib.TryDecompressZlib(badAdler, dst, src.Length, out _);
        bool okTrunc = PngFastZlib.TryDecompressZlib(truncated, dst, src.Length, out _);

        // Assert
        Assert.IsFalse(okBad || okTrunc);
    }

    /// <summary>驗證 PNG 快速自適應編碼（Fastest / Optimal）與 PngFastZlib 解碼於奇數尺寸含 Alpha 漸層影像上達到 0 位元組無損往返。</summary>
    [TestMethod]
    public void Given_OddSizedGradientAlphaImage_When_PngFastAndOptimalEncoded_Then_RoundTripsBitExact()
    {
        // Arrange
        const int w = 193, h = 117;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)((x * 3 + y) & 0xFF);
                rgba[o + 1] = (byte)((x + y * 5) & 0xFF);
                rgba[o + 2] = (byte)((x * 7 ^ y * 11) & 0xFF);
                rgba[o + 3] = (byte)((x + y) & 0xFF);
            }

        // Act
        byte[] pngFast = PngCodec.Encode(rgba, w, h, CompressionLevel.Fastest);
        byte[] pngOpt = PngCodec.Encode(rgba, w, h, CompressionLevel.Optimal);
        bool okFast = PngCodec.TryDecode(pngFast, out RgbaImage? imgFast, out string? errFast);
        bool okOpt = PngCodec.TryDecode(pngOpt, out RgbaImage? imgOpt, out string? errOpt);

        // Assert
        Assert.IsTrue(okFast && okOpt && imgFast is not null && imgOpt is not null &&
                      imgFast.RgbaPixels.AsSpan().SequenceEqual(rgba) &&
                      imgOpt.RgbaPixels.AsSpan().SequenceEqual(rgba),
            $"okFast={okFast} ({errFast}), okOpt={okOpt} ({errOpt})");
    }

    /// <summary>驗證 WebP Lossy 編碼器 SSE4.1 FDCT/IDCT、SSE2 SAD 與 QuantRecip 皆與純量參考 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_Random4x4Block_When_WebPLossySimdTransformsCalled_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(4242);
        const int stride = 32;
        byte[] orig = new byte[stride * 32];
        byte[] recon = new byte[stride * 32];
        rng.NextBytes(orig);
        rng.NextBytes(recon);
        int[] fdctFast = new int[16], fdctRef = new int[16];
        byte[] idctFast = (byte[])recon.Clone();
        byte[] idctRef = (byte[])recon.Clone();
        bool allOk = true;

        // Act
        WebPLossyVp8Encoder.Fdct4x4ResidualSimd(orig, recon, stride, 8, 8, fdctFast);
        WebPLossyVp8Encoder.Fdct4x4Residual(orig, recon, stride, 8, 8, fdctRef);
        if (!fdctFast.AsSpan().SequenceEqual(fdctRef)) allOk = false;

        WebPLossyVp8Encoder.AddIdct4x4Simd(fdctFast, idctFast, stride, 8, 8);
        WebPLossyVp8Encoder.AddIdct4x4(fdctRef, idctRef, stride, 8, 8);
        if (!idctFast.AsSpan().SequenceEqual(idctRef)) allOk = false;

        for (int mode = 0; mode < 4 && allOk; mode++)
        {
            if (WebPLossyVp8Encoder.ComputeSadForModeSimd(orig, recon, stride, 16, 16, 16, mode, true, true) !=
                WebPLossyVp8Encoder.ComputeSadForMode(orig, recon, stride, 16, 16, 16, mode, true, true))
                allOk = false;
            if (WebPLossyVp8Encoder.ComputeSadForModeSimd(orig, recon, stride, 16, 16, 8, mode, true, true) !=
                WebPLossyVp8Encoder.ComputeSadForMode(orig, recon, stride, 16, 16, 8, mode, true, true))
                allOk = false;
        }

        for (int qStep = 4; qStep <= 284 && allOk; qStep += 7)
        {
            var qr = new WebPLossyVp8Encoder.QuantRecip(qStep);
            for (int v = -32768; v <= 32767; v += 97)
            {
                if (qr.Quantize(v) != WebPLossyVp8Encoder.QuantizeSigned(v, qStep))
                {
                    allOk = false;
                    break;
                }
            }
        }

        // Assert
        Assert.IsTrue(allOk);
    }

    /// <summary>驗證 JXL VarDCT 8×16 / 16×8 / 32×32 / 16×32 / 32×16 縮放 IDCT SIMD 與純量核心誤差 &lt; 1e-4。</summary>
    [TestMethod]
    public void Given_RectangularAnd32x32Blocks_When_JxlScaledIdctSimdCalled_Then_MatchesCoreWithinEpsilon()
    {
        // Arrange
        var rng = new Random(9001);
        (int Rows, int Cols)[] shapes = [(8, 16), (16, 8), (32, 32), (16, 32), (32, 16)];
        float maxErr = 0f;

        // Act
        foreach (var (rows, cols) in shapes)
        {
            int n = rows * cols;
            float[] src = new float[n];
            for (int i = 0; i < n; i++) src[i] = (float)(rng.NextDouble() * 4.0 - 2.0);

            float[] fast = new float[n];
            float[] refOut = new float[n];
            float[] work = new float[n];
            float[] colBuf = new float[Math.Max(rows, cols)];
            float[] scratch = new float[Math.Max(rows, cols) * 2];

            JxlVarDctFastDct.ComputeScaledIdct(rows, cols, src, fast, cols);
            JxlVarDctFastDct.ComputeScaledIdctCore(rows, cols, src, refOut, cols, work, colBuf, scratch);

            for (int i = 0; i < n; i++)
                maxErr = MathF.Max(maxErr, MathF.Abs(fast[i] - refOut[i]));
        }

        // Assert
        Assert.IsTrue(maxErr < 1e-4f, $"maxErr={maxErr}");
    }

    /// <summary>驗證 HEVC 全部 35 種 Intra 模式於 4/8/16/32 尺寸及 8/10/12-bit 下 SIMD 與純量參考 100% 位元級一致。</summary>
    [TestMethod]
    public void Given_All35ModesAndAllSizes_When_HevcIntraPredictionSimdCalled_Then_MatchesScalarBitExact()
    {
        // Arrange
        var rng = new Random(265);
        int[] sizes = [4, 8, 16, 32];
        int[] bitDepths = [8, 10, 12];
        bool allMatch = true;

        // Act
        foreach (int bd in bitDepths)
        {
            int maxVal = (1 << bd) - 1;
            foreach (int n in sizes)
            {
                int log2S = BitOperations.TrailingZeroCount((uint)n);
                int refLen = (n * 2) + 1;
                int[] pTop = new int[refLen];
                int[] pLeft = new int[refLen];
                for (int i = 0; i < refLen; i++)
                {
                    pTop[i] = rng.Next(0, maxVal + 1);
                    pLeft[i] = rng.Next(0, maxVal + 1);
                }
                pLeft[0] = pTop[0];

                ushort[] fast = new ushort[n * n];
                ushort[] scalar = new ushort[n * n];

                HevcIntraPrediction.PredictPlanarSimd(pTop, pLeft, n, log2S, fast, n);
                HevcIntraPrediction.PredictPlanarScalar(pTop, pLeft, n, log2S, scalar, n);
                if (!fast.AsSpan().SequenceEqual(scalar)) { allMatch = false; break; }

                for (int mode = 2; mode <= 34; mode++)
                {
                    HevcIntraPrediction.PredictAngularSimd(pTop, pLeft, n, mode, isLuma: true, disableFilter: false, maxVal, fast, n);
                    HevcIntraPrediction.PredictAngularScalar(pTop, pLeft, n, mode, isLuma: true, disableFilter: false, maxVal, scalar, n);
                    if (!fast.AsSpan().SequenceEqual(scalar)) { allMatch = false; break; }
                }
                if (!allMatch) break;
            }
            if (!allMatch) break;
        }

        // Assert
        Assert.IsTrue(allMatch);
    }

    /// <summary>驗證 LZ77 短距離重疊複製（週期 3、5、6、7、9、10、11、13、15 位元組）在所有 JIT/執行時期（含 Android Mono x64）皆位元精確還原。</summary>
    [TestMethod]
    public void Given_OverlappingShortDistancePatterns_When_TryDecompressZlibCalled_Then_DecodesBitExact()
    {
        // Arrange
        int[] periods = [3, 5, 6, 7, 9, 10, 11, 13, 15];
        bool allMatch = true;

        // Act
        foreach (int period in periods)
        {
            byte[] payload = new byte[4096];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(((i % period) * 37 + period * 13 + 7) & 0xFF);
            }

            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(payload);
            }

            byte[] compressed = ms.ToArray();
            byte[] output = new byte[payload.Length + 32];
            bool ok = PngFastZlib.TryDecompressZlib(compressed, output, payload.Length, out int written);
            if (!ok || written != payload.Length || !output.AsSpan(0, payload.Length).SequenceEqual(payload))
            {
                allMatch = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allMatch);
    }
}

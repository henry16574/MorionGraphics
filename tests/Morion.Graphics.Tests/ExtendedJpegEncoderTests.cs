using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 擴充 JPEG 編碼器單元測試：Progressive (SOF2)、4:2:2、Grayscale、2-pass Optimal Huffman 與 RestartInterval。
/// </summary>
[TestClass]
public sealed class ExtendedJpegEncoderTests
{
    private static byte[] CreatePhotoLikeRgba(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)Math.Clamp((int)(128 + 100 * MathF.Sin(x * 0.17f) * MathF.Cos(y * 0.13f)), 0, 255);
                rgba[o + 1] = (byte)Math.Clamp((int)(128 + 100 * MathF.Sin((x + y) * 0.11f)), 0, 255);
                rgba[o + 2] = (byte)Math.Clamp((int)(128 + 100 * MathF.Cos((x - y) * 0.19f)), 0, 255);
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }

    private static double ComputePsnr(byte[] a, byte[] b)
    {
        double mse = 0;
        int n = a.Length / 4;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = a[(i * 4) + c] - b[(i * 4) + c];
                mse += d * d;
            }
        }
        mse /= n * 3.0;
        return mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static bool ContainsMarker(byte[] data, byte markerSecondByte)
    {
        for (int i = 0; i < data.Length - 1; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == markerSecondByte) return true;
        }
        return false;
    }

    /// <summary>驗證所有子取樣模式（4:4:4、4:2:2、4:2:0、Grayscale）於 Baseline 模式均正確往返。</summary>
    [TestMethod]
    [DataRow(JpegSubsampling.Yuv444, 30.0)]
    [DataRow(JpegSubsampling.Yuv422, 28.0)]
    [DataRow(JpegSubsampling.Yuv420, 26.0)]
    public void Given_ColorSubsampling_When_EncodingBaselineJpeg_Then_DecodesWithHighPsnr(JpegSubsampling subsampling, double minPsnr)
    {
        // Arrange
        int w = 48, h = 40;
        byte[] src = CreatePhotoLikeRgba(w, h);
        var opts = new JpegEncodeOptions(Quality: 90, Subsampling: subsampling, Progressive: false, OptimizeHuffman: true);

        // Act
        byte[] jpeg = JpegEncoder.Encode(src, w, h, in opts);
        bool ok = JpegDecoder.TryDecode(jpeg, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ContainsMarker(jpeg, 0xC0), "預期包含 SOF0 標記");
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        double psnr = ComputePsnr(src, decoded.RgbaPixels);
        Assert.IsTrue(psnr >= minPsnr, $"{subsampling} PSNR={psnr:F2} dB < {minPsnr}");
    }

    /// <summary>驗證 <see cref="JpegSubsampling.Grayscale"/> 產生單通道 JPEG 並可正確解碼為 R==G==B 影像。</summary>
    [TestMethod]
    public void Given_GrayscaleSubsampling_When_EncodingJpeg_Then_ProducesSingleComponentGrayscaleImage()
    {
        // Arrange
        int w = 32, h = 24;
        byte[] src = CreatePhotoLikeRgba(w, h);
        var opts = new JpegEncodeOptions(Quality: 90, Subsampling: JpegSubsampling.Grayscale);

        // Act
        byte[] jpeg = JpegEncoder.Encode(src, w, h, in opts);
        bool ok = JpegDecoder.TryDecode(jpeg, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(decoded.RgbaPixels[0], decoded.RgbaPixels[1]);
        Assert.AreEqual(decoded.RgbaPixels[1], decoded.RgbaPixels[2]);
    }

    /// <summary>驗證所有子取樣模式於 Progressive (SOF2) 模式下均可產生合法漸進式 JPEG 並高品質還原。</summary>
    [TestMethod]
    [DataRow(JpegSubsampling.Yuv444)]
    [DataRow(JpegSubsampling.Yuv422)]
    [DataRow(JpegSubsampling.Yuv420)]
    [DataRow(JpegSubsampling.Grayscale)]
    public void Given_ProgressiveMode_When_EncodingJpeg_Then_EmitsSof2AndDecodesCleanly(JpegSubsampling subsampling)
    {
        // Arrange
        int w = 48, h = 36;
        byte[] src = CreatePhotoLikeRgba(w, h);
        var opts = new JpegEncodeOptions(Quality: 90, Subsampling: subsampling, Progressive: true);

        // Act
        byte[] jpeg = JpegEncoder.Encode(src, w, h, in opts);
        bool ok = JpegDecoder.TryDecode(jpeg, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.IsTrue(ContainsMarker(jpeg, 0xC2), "預期包含 SOF2 (Progressive) 標記");
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(w, decoded.Width);
        Assert.AreEqual(h, decoded.Height);
    }

    /// <summary>驗證雙遍最佳化 Huffman 編碼可成功運作且產生不劣於標準表的檔案大小。</summary>
    [TestMethod]
    public void Given_OptimizeHuffmanEnabled_When_EncodingBaselineJpeg_Then_ProducesSmallerOrEqualOutput()
    {
        // Arrange
        int w = 64, h = 64;
        byte[] src = CreatePhotoLikeRgba(w, h);
        byte[] stdBytes = JpegEncoder.Encode(src, w, h, new JpegEncodeOptions(Quality: 85, OptimizeHuffman: false));

        // Act
        byte[] optBytes = JpegEncoder.Encode(src, w, h, new JpegEncodeOptions(Quality: 85, OptimizeHuffman: true));

        // Assert
        Assert.IsTrue(JpegDecoder.TryDecode(optBytes, out RgbaImage? decoded, out string? err), err);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(optBytes.Length <= stdBytes.Length, $"Opt={optBytes.Length} > Std={stdBytes.Length}");
    }

    /// <summary>驗證設定 <c>RestartInterval</c> 時輸出 DRI/RSTm 標記並可正確解碼。</summary>
    [TestMethod]
    public void Given_RestartInterval_When_EncodingJpeg_Then_WritesDriMarkerAndDecodes()
    {
        // Arrange
        int w = 48, h = 32;
        byte[] src = CreatePhotoLikeRgba(w, h);
        var opts = new JpegEncodeOptions(Quality: 90, Subsampling: JpegSubsampling.Yuv420, RestartInterval: 2);

        // Act
        byte[] jpeg = JpegEncoder.Encode(src, w, h, in opts);
        bool ok = JpegDecoder.TryDecode(jpeg, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.IsTrue(ContainsMarker(jpeg, 0xDD), "預期包含 DRI 標記");
        Assert.IsTrue(ContainsMarker(jpeg, 0xD0), "預期包含 RST0 標記");
        Assert.IsTrue(ok, err);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(ComputePsnr(src, decoded.RgbaPixels) >= 26.0);
    }

    /// <summary>驗證 <see cref="JpegEncoder.Encode(ReadOnlySpan{byte}, int, int, IBufferWriter{byte}, in JpegEncodeOptions)"/> 與 <see cref="Stream"/> 多載輸出一致。</summary>
    [TestMethod]
    public void Given_BufferWriterAndStream_When_EncodingJpeg_Then_OutputsMatch()
    {
        // Arrange
        byte[] src = CreatePhotoLikeRgba(24, 16);
        var opts = new JpegEncodeOptions(Quality: 85, Subsampling: JpegSubsampling.Yuv422, OptimizeHuffman: true);
        var bw = new ArrayBufferWriter<byte>();
        using var ms = new MemoryStream();

        // Act
        JpegEncoder.Encode(src, 24, 16, bw, in opts);
        JpegEncoder.Encode(src, 24, 16, ms, in opts);

        // Assert
        CollectionAssert.AreEqual(bw.WrittenSpan.ToArray(), ms.ToArray());
    }

    /// <summary>驗證傳入無效寬高時拋出 <see cref="ArgumentOutOfRangeException"/>。</summary>
    [TestMethod]
    public void Given_ZeroWidth_When_EncodingJpeg_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] src = new byte[16];
        var opts = new JpegEncodeOptions();

        // Act
        Action act = () => JpegEncoder.Encode(src, 0, 4, in opts);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }
}

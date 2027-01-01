using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// QR Code（V1–V40）與 DataMatrix（ECC 200）編碼器之正確性、邊界條件與零配置驗證測試。
/// </summary>
[TestClass]
public sealed class QrAndDataMatrixEncoderTests
{
    /// <summary>驗證 QR Code Auto 模式支援數字、英數與位元組資料且 TryEncodeInto 穩態配置為 0 B。</summary>
    [TestMethod]
    [DataRow("1234567890", QrEncodingMode.Numeric)]
    [DataRow("HELLO WORLD 123", QrEncodingMode.Alphanumeric)]
    [DataRow("https://example.com/path?a=1", QrEncodingMode.Byte)]
    [DataRow("12345678901234567890", QrEncodingMode.Auto)]
    public void Given_ValidQrPayload_When_TryEncodeIntoAfterWarmup_Then_AllocatesZeroBytes(string text, QrEncodingMode mode)
    {
        // Arrange
        int reqVer = QrCodeEncoder.GetRequiredVersion(text, QrErrorCorrectionLevel.Medium, mode);
        int dim = 17 + (4 * reqVer);
        byte[] buffer = new byte[dim * dim];
        Assert.IsTrue(QrCodeEncoder.TryEncodeInto(text, buffer, out int warmVer, out int warmDim, QrErrorCorrectionLevel.Medium, mode));
        Assert.AreEqual(reqVer, warmVer);
        Assert.AreEqual(dim, warmDim);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = QrCodeEncoder.TryEncodeInto(text, buffer, out int ver, out int outDim, QrErrorCorrectionLevel.Medium, mode);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(reqVer, ver);
        Assert.AreEqual(dim, outDim);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 QR Code 緩衝區過小時 TryEncodeInto 安全回傳 false 且不拋例外。</summary>
    [TestMethod]
    public void Given_UndersizedBuffer_When_TryEncodeQr_Then_ReturnsFalse()
    {
        // Arrange
        byte[] tiny = new byte[10];

        // Act
        bool ok = QrCodeEncoder.TryEncodeInto("MORION", tiny, out int ver, out int dim);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, ver);
        Assert.AreEqual(0, dim);
    }

    /// <summary>驗證 DataMatrix 編碼器於正方形資料上成功輸出有效矩陣且穩態 TryEncodeInto 零配置。</summary>
    [TestMethod]
    public void Given_ValidDataMatrixPayload_When_TryEncodeIntoAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        const string payload = "MORION-DM-2026";
        DataMatrixResult probe = DataMatrixEncoder.Encode(payload);
        byte[] buffer = new byte[probe.Rows * probe.Columns];
        Assert.IsTrue(DataMatrixEncoder.TryEncodeInto(payload, buffer, out int wWarm, out int hWarm));
        Assert.AreEqual(probe.Columns, wWarm);
        Assert.AreEqual(probe.Rows, hWarm);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = DataMatrixEncoder.TryEncodeInto(payload, buffer, out int w, out int h);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(probe.Columns, w);
        Assert.AreEqual(probe.Rows, h);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 DataMatrix 面對過小緩衝區時回傳 false。</summary>
    [TestMethod]
    public void Given_UndersizedBuffer_When_TryEncodeDataMatrix_Then_ReturnsFalse()
    {
        // Arrange
        byte[] tiny = new byte[4];

        // Act
        bool ok = DataMatrixEncoder.TryEncodeInto("TEST", tiny, out int w, out int h);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, w);
        Assert.AreEqual(0, h);
    }
}

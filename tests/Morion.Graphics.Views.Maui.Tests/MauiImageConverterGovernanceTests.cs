using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views.Maui;

namespace Morion.Graphics.Views.Maui.Tests;

/// <summary>驗證 MauiImageConverter 122-byte BITMAPV4HEADER 零配置編碼與邊界防護。</summary>
[TestClass]
public sealed class MauiImageConverterGovernanceTests
{
    /// <summary>測試 Bgr888 與 RgbF32 於暖機後以 0 B 配置編碼 BMP32（正面測試）</summary>
    [TestMethod]
    [DataRow(PixelFormat.Bgr888)]
    [DataRow(PixelFormat.RgbF32)]
    public void Given_ValidPixmap_When_TryEncodePixmapBmp32Into_Then_WritesZeroAlloc(PixelFormat fmt)
    {
        // Arrange
        var info = new PixmapInfo(4, 4, fmt, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] src = new byte[info.MinimumRowBytes * info.Height];
        byte[] dst = new byte[MauiImageConverter.GetBmp32ByteCount(4, 4)];
        _ = MauiImageConverter.TryEncodePixmapBmp32Into(src, in info, dst, out _);
        long b0 = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = MauiImageConverter.TryEncodePixmapBmp32Into(src, in info, dst, out int n);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - b0;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(dst.Length, n);
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>測試容量不足時以 0 B 配置回傳 false（反面測試）</summary>
    [TestMethod]
    public void Given_ShortBuffer_When_TryEncodeBmp32Into_Then_ReturnsFalseZeroAlloc()
    {
        // Arrange
        byte[] src = new byte[64];
        Span<byte> shortDst = stackalloc byte[32];
        _ = MauiImageConverter.TryEncodeBmp32Into(src, 4, 4, shortDst, out _);
        long b0 = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = MauiImageConverter.TryEncodeBmp32Into(src, 4, 4, shortDst, out int n);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - b0;

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, n);
        Assert.AreEqual(0L, alloc);
    }
}
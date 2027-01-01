using Avalonia.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views.Avalonia;
using MorionPixelFormat = Morion.Graphics.Imaging.PixelFormat;

namespace Morion.Graphics.Views.Avalonia.Tests;

/// <summary>驗證 AvaloniaBitmapConverter 對 Bgr888/RgbF32 原地重用與非法 Span 防護。</summary>
[TestClass]
public sealed class AvaloniaBitmapConverterGovernanceTests
{
    /// <summary>測試 Bgr888 與 RgbF32 像素轉換至可重用 WriteableBitmap 時回傳同一實例（正面測試）</summary>
    [TestMethod]
    [DataRow(MorionPixelFormat.Bgr888)]
    [DataRow(MorionPixelFormat.RgbF32)]
    public void Given_ReusableBitmap_When_ToWriteableBitmapCalled_Then_ReusesSameInstance(MorionPixelFormat fmt)
    {
        // Arrange
        var info = new PixmapInfo(8, 6, fmt, AlphaType.Opaque, ColorSpace.Srgb);
        byte[] src = new byte[info.MinimumRowBytes * info.Height];
        src.AsSpan().Fill(64);
        using WriteableBitmap reusable = AvaloniaBitmapConverter.ToWriteableBitmap(src, in info);

        // Act
        WriteableBitmap actual = AvaloniaBitmapConverter.ToWriteableBitmap(src, in info, 0, reusable);

        // Assert
        Assert.AreSame(reusable, actual);
        Assert.AreEqual(8, actual.PixelSize.Width);
    }

    /// <summary>測試過短像素緩衝區時拋出 ArgumentException（反面測試）</summary>
    [TestMethod]
    public void Given_TooShortSpan_When_ToWriteableBitmapCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(8, 6, MorionPixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() => _ = AvaloniaBitmapConverter.ToWriteableBitmap(new byte[8], in info));
    }
}
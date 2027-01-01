using System.Buffers.Binary;
using System.IO;
using Microsoft.Maui.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Maui;

namespace Morion.Graphics.Views.Maui.Tests;

/// <summary>
/// <see cref="MauiImageConverter"/> 與 <see cref="MorionMauiView"/> 之單元測試。
/// </summary>
[TestClass]
public sealed class MorionMauiViewTests
{
    private static byte[] CreateSampleRgba2x2() =>
    [
        // Row 0: Red (alpha 255), Green (alpha 128)
        255, 0, 0, 255,
        0, 255, 0, 128,
        // Row 1: Blue (alpha 64), Semi-transparent Gray (alpha 0)
        0, 0, 255, 64,
        10, 20, 30, 0
    ];

    /// <summary>
    /// 測試有效尺寸下計算 BMP32 位元組數應等於 122 標頭加上寬高乘以 4。
    /// </summary>
    [TestMethod]
    public void Given_ValidDimensions_When_GetBmp32ByteCount_Then_ReturnsHeaderPlusPixelBytes()
    {
        // Arrange
        int width = 16;
        int height = 8;
        int expected = MauiImageConverter.Bmp32HeaderSize + (width * height * 4);

        // Act
        int actual = MauiImageConverter.GetBmp32ByteCount(width, height);

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試無效寬度（0 或負值）時計算 BMP32 位元組數應拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_ZeroOrNegativeDimensions_When_GetBmp32ByteCount_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        int width = 0;
        int height = 4;

        // Act
        Action act = () => _ = MauiImageConverter.GetBmp32ByteCount(width, height);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試超大寬高導致溢位時計算 BMP32 位元組數應拋出 OverflowException。
    /// </summary>
    [TestMethod]
    public void Given_OverflowingDimensions_When_GetBmp32ByteCount_Then_ThrowsOverflowException()
    {
        // Arrange
        int width = 50_000;
        int height = 50_000;

        // Act
        Action act = () => _ = MauiImageConverter.GetBmp32ByteCount(width, height);

        // Assert
        Assert.ThrowsException<OverflowException>(act);
    }

    /// <summary>
    /// 測試編碼 2x2 RGBA8888 為 BMP32 時，標頭魔數、top-down 負高度、BI_BITFIELDS 遮罩、LCS_sRGB 與 BGRA/Alpha 像素順序皆正確。
    /// </summary>
    [TestMethod]
    public void Given_Rgba2x2_When_TryEncodeBmp32Into_Then_WritesValidTopDownV4HeaderAndBgraPixels()
    {
        // Arrange
        byte[] rgba = CreateSampleRgba2x2();
        byte[] dst = new byte[MauiImageConverter.GetBmp32ByteCount(2, 2)];

        // Act
        bool ok = MauiImageConverter.TryEncodeBmp32Into(rgba, 2, 2, dst, out int bytesWritten);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(dst.Length, bytesWritten);
        Assert.AreEqual((byte)'B', dst[0]);
        Assert.AreEqual((byte)'M', dst[1]);
        Assert.AreEqual((uint)dst.Length, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(2, 4)));
        Assert.AreEqual((uint)122, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(10, 4)));
        Assert.AreEqual((uint)108, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(14, 4)));
        Assert.AreEqual(2, BinaryPrimitives.ReadInt32LittleEndian(dst.AsSpan(18, 4)));
        Assert.AreEqual(-2, BinaryPrimitives.ReadInt32LittleEndian(dst.AsSpan(22, 4)));
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(dst.AsSpan(26, 2)));
        Assert.AreEqual((ushort)32, BinaryPrimitives.ReadUInt16LittleEndian(dst.AsSpan(28, 2)));
        Assert.AreEqual((uint)3, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(30, 4)));
        Assert.AreEqual((uint)16, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(34, 4)));
        Assert.AreEqual(0x00FF0000u, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(54, 4)));
        Assert.AreEqual(0x0000FF00u, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(58, 4)));
        Assert.AreEqual(0x000000FFu, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(62, 4)));
        Assert.AreEqual(0xFF000000u, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(66, 4)));
        Assert.AreEqual(0x73524742u, BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(70, 4)));

        byte[] expectedPixels =
        [
            0, 0, 255, 255,
            0, 255, 0, 128,
            255, 0, 0, 64,
            30, 20, 10, 0
        ];
        CollectionAssert.AreEqual(expectedPixels, dst[122..]);
    }

    /// <summary>
    /// 測試含自訂列跨距之 RGBA 來源編碼為 BMP32 時，輸出像素僅取有效寬度且排列正確。
    /// </summary>
    [TestMethod]
    public void Given_PaddedRowBytes_When_TryEncodeBmp32Into_Then_StripsPaddingAndEncodesBgra()
    {
        // Arrange
        byte[] rgbaPadded =
        [
            // Row 0 (width 2 = 8B + 4B padding)
            10, 20, 30, 200,
            40, 50, 60, 100,
            0xAA, 0xBB, 0xCC, 0xDD,
            // Row 1
            70, 80, 90, 50,
            100, 110, 120, 255,
            0x11, 0x22, 0x33, 0x44
        ];
        byte[] dst = new byte[MauiImageConverter.GetBmp32ByteCount(2, 2)];

        // Act
        bool ok = MauiImageConverter.TryEncodeBmp32Into(rgbaPadded, 2, 2, dst, out int bytesWritten, rowBytes: 12);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(dst.Length, bytesWritten);
        byte[] expectedPixels =
        [
            30, 20, 10, 200,
            60, 50, 40, 100,
            90, 80, 70, 50,
            120, 110, 100, 255
        ];
        CollectionAssert.AreEqual(expectedPixels, dst[122..]);
    }

    /// <summary>
    /// 測試暖機後重複呼叫 TryEncodeBmp32Into 應達到嚴格 0 B 託管堆積配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedEncoder_When_TryEncodeBmp32Into_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 64;
        const int h = 64;
        byte[] rgba = new byte[w * h * 4];
        byte[] dst = new byte[MauiImageConverter.GetBmp32ByteCount(w, h)];
        for (int i = 0; i < rgba.Length; i++)
        {
            rgba[i] = (byte)(i & 0xFF);
        }

        _ = MauiImageConverter.TryEncodeBmp32Into(rgba, w, h, dst, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = MauiImageConverter.TryEncodeBmp32Into(rgba, w, h, dst, out int bytesWritten);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(dst.Length, bytesWritten);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試暖機後重複呼叫 TryEncodePixmapBmp32Into 應達到嚴格 0 B 託管堆積配置。
    /// </summary>
    [TestMethod]
    public void Given_WarmedPixmapEncoder_When_TryEncodePixmapBmp32Into_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int w = 64;
        const int h = 64;
        var info = new PixmapInfo(w, h, PixelFormat.Bgra8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        byte[] bgra = new byte[w * h * 4];
        byte[] dst = new byte[MauiImageConverter.GetBmp32ByteCount(w, h)];
        _ = MauiImageConverter.TryEncodePixmapBmp32Into(bgra, in info, dst, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = MauiImageConverter.TryEncodePixmapBmp32Into(bgra, in info, dst, out int bytesWritten);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(dst.Length, bytesWritten);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試輸出緩衝區過小時 TryEncodeBmp32Into 應回傳 false 且 bytesWritten 為 0。
    /// </summary>
    [TestMethod]
    public void Given_DestinationTooSmall_When_TryEncodeBmp32Into_Then_ReturnsFalseWithZeroBytesWritten()
    {
        // Arrange
        byte[] rgba = CreateSampleRgba2x2();
        byte[] tinyDst = new byte[MauiImageConverter.GetBmp32ByteCount(2, 2) - 1];

        // Act
        bool ok = MauiImageConverter.TryEncodeBmp32Into(rgba, 2, 2, tinyDst, out int bytesWritten);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, bytesWritten);
    }

    /// <summary>
    /// 測試來源與目的緩衝區重疊時 TryEncodeBmp32Into 應安全拒絕並回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_OverlappingBuffers_When_TryEncodeBmp32Into_Then_ReturnsFalseWithZeroBytesWritten()
    {
        // Arrange
        byte[] shared = new byte[MauiImageConverter.GetBmp32ByteCount(2, 2)];

        // Act
        bool ok = MauiImageConverter.TryEncodeBmp32Into(shared.AsSpan(0, 16), 2, 2, shared, out int bytesWritten);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, bytesWritten);
    }

    /// <summary>
    /// 測試 ToImageSource(Pixmap) 產生的 StreamImageSource 可解碼出完整且正確的 BMP32 串流。
    /// </summary>
    [TestMethod]
    public async Task Given_ValidPixmap_When_ToImageSource_Then_StreamContainsValidBmp32Bytes()
    {
        // Arrange
        byte[] rgba = CreateSampleRgba2x2();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        var pixmap = new Pixmap(info, rgba);

        // Act
        ImageSource source = MauiImageConverter.ToImageSource(pixmap);

        // Assert
        Assert.IsInstanceOfType<StreamImageSource>(source);
        var streamSource = (StreamImageSource)source;
        using Stream stream = await streamSource.Stream(CancellationToken.None);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        byte[] bytes = ms.ToArray();
        Assert.AreEqual(MauiImageConverter.GetBmp32ByteCount(2, 2), bytes.Length);
        Assert.AreEqual((byte)'B', bytes[0]);
        Assert.AreEqual((byte)'M', bytes[1]);
        Assert.AreEqual(-2, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22, 4)));
        Assert.AreEqual((byte)255, bytes[124]); // Row 0 col 0 Red in BGRA
        Assert.AreEqual((byte)128, bytes[129]); // Row 0 col 1 Alpha intact
    }

    /// <summary>
    /// 測試 ToImageSource(Pixmap) 傳入 null 時應拋出 ArgumentNullException。
    /// </summary>
    [TestMethod]
    public void Given_NullPixmap_When_ToImageSource_Then_ThrowsArgumentNullException()
    {
        // Arrange
        Pixmap? pixmap = null;

        // Act
        Action act = () => _ = MauiImageConverter.ToImageSource(pixmap!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 UpdateViewportSize 應依邏輯尺寸與 DPI 縮放正確更新實體像素與邏輯尺寸。
    /// </summary>
    [TestMethod]
    public void Given_ValidLogicalSizeAndDpi_When_UpdateViewportSize_Then_UpdatesPixelAndLogicalDimensions()
    {
        // Arrange
        using var view = new MorionMauiView();

        // Act
        view.UpdateViewportSize(100.5, 50.25, dpiScale: 2f);

        // Assert
        Assert.AreEqual(2f, view.DpiScale);
        Assert.AreEqual(201, view.PixelWidth);
        Assert.AreEqual(101, view.PixelHeight);
        Assert.AreEqual(100.5f, view.LogicalWidth, 1e-4f);
        Assert.AreEqual(50.5f, view.LogicalHeight, 1e-4f);
    }

    /// <summary>
    /// 測試 UpdateViewportSize 傳入非正值或 NaN 時應維持原有尺寸不變。
    /// </summary>
    [TestMethod]
    public void Given_InvalidViewportSize_When_UpdateViewportSize_Then_PreservesPreviousDimensions()
    {
        // Arrange
        using var view = new MorionMauiView();
        view.UpdateViewportSize(80, 40, dpiScale: 1f);

        // Act
        view.UpdateViewportSize(double.NaN, -10, dpiScale: 2f);

        // Assert
        Assert.AreEqual(80, view.PixelWidth);
        Assert.AreEqual(40, view.PixelHeight);
        Assert.AreEqual(1f, view.DpiScale);
    }

    /// <summary>
    /// 測試 Present 有效 RGBA 緩衝區時應更新 ImageSource 且內嵌 Image 同步顯示。
    /// </summary>
    [TestMethod]
    public void Given_ValidRgbaBuffer_When_Present_Then_UpdatesImageSourceAndContent()
    {
        // Arrange
        using var view = new MorionMauiView();
        byte[] rgba = CreateSampleRgba2x2();

        // Act
        view.Present(rgba, 2, 2);

        // Assert
        Assert.IsNotNull(view.ImageSource);
        Assert.IsInstanceOfType<Image>(view.Content);
        Assert.AreSame(view.ImageSource, ((Image)view.Content).Source);
    }

    /// <summary>
    /// 測試 Present 傳入空陣列或過小緩衝區時應忽略且不更新 ImageSource。
    /// </summary>
    [TestMethod]
    public void Given_EmptyBuffer_When_Present_Then_LeavesImageSourceNull()
    {
        // Arrange
        using var view = new MorionMauiView();

        // Act
        view.Present([], 2, 2);

        // Assert
        Assert.IsNull(view.ImageSource);
    }

    /// <summary>
    /// 測試 PresentPixmap 成功後應更新 FrameCount、ImageSource 並進入直呈保留模式。
    /// </summary>
    [TestMethod]
    public void Given_ValidPixmap_When_PresentPixmap_Then_UpdatesImageSourceAndFrameCount()
    {
        // Arrange
        using var view = new MorionMauiView();
        byte[] rgba = CreateSampleRgba2x2();
        var info = new PixmapInfo(2, 2, PixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        view.PresentPixmap(rgba, in info);

        // Assert
        Assert.IsNotNull(view.ImageSource);
        Assert.AreEqual(1L, view.FrameCount);
        Assert.IsTrue(view.Controller.IsDirectPixmapActive);
    }

    /// <summary>
    /// 測試 Dispose 後 ImageSource 應清空，且後續呼叫 Present 與 TryDisplayImage 不會拋出例外或重新建立影像。
    /// </summary>
    [TestMethod]
    public void Given_DisposedView_When_PresentAndTryDisplayImage_Then_IgnoresUpdatesAndReturnsFalse()
    {
        // Arrange
        var view = new MorionMauiView();
        byte[] rgba = CreateSampleRgba2x2();
        view.Present(rgba, 2, 2);
        view.Dispose();

        // Act
        view.Present(rgba, 2, 2);
        bool displayed = view.TryDisplayImage(rgba, out _, out string? err);

        // Assert
        Assert.IsNull(view.ImageSource);
        Assert.IsFalse(displayed);
        Assert.AreEqual("VIEW_DISPOSED", err);
    }
}

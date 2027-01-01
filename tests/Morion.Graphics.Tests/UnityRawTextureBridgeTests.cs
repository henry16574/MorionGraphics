using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views.Unity;

namespace Morion.Graphics.Tests;

/// <summary>驗證 <see cref="UnityTextureFormatInfo"/> 與 <see cref="UnityRawTextureBridge"/> 之功能正確性、邊界防禦與零配置特性。</summary>
[TestClass]
public sealed class UnityRawTextureBridgeTests
{
    #region UnityTextureFormatInfo Switch 分支覆蓋

    /// <summary>驗證 <see cref="UnityColor32"/> 記憶體大小與 UnityEngine.Color32 相同為 4 位元組。</summary>
    [TestMethod]
    public void Given_UnityColor32_When_SizeOf_Then_ReturnsFourBytes()
    {
        // Arrange
        const int expectedSize = 4;

        // Act
        int actualSize = Unsafe.SizeOf<UnityColor32>();

        // Assert
        Assert.AreEqual(expectedSize, actualSize);
    }

    /// <summary>驗證 Rgba32 對應之每像素位元組數為 4 且對應像素格式為 Rgba8888。</summary>
    [TestMethod]
    public void Given_Rgba32Format_When_QueryInfo_Then_ReturnsFourBytesAndRgba8888()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.Rgba32;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(4, bpp);
        Assert.AreEqual(PixelFormat.Rgba8888, pixelFormat);
    }

    /// <summary>驗證 Bgra32 對應之每像素位元組數為 4 且對應像素格式為 Bgra8888。</summary>
    [TestMethod]
    public void Given_Bgra32Format_When_QueryInfo_Then_ReturnsFourBytesAndBgra8888()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.Bgra32;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(4, bpp);
        Assert.AreEqual(PixelFormat.Bgra8888, pixelFormat);
    }

    /// <summary>驗證 Rgb24 對應之每像素位元組數為 3 且對應像素格式為 Rgb888。</summary>
    [TestMethod]
    public void Given_Rgb24Format_When_QueryInfo_Then_ReturnsThreeBytesAndRgb888()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.Rgb24;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(3, bpp);
        Assert.AreEqual(PixelFormat.Rgb888, pixelFormat);
    }

    /// <summary>驗證 R8 對應之每像素位元組數為 1 且對應像素格式為 Gray8。</summary>
    [TestMethod]
    public void Given_R8Format_When_QueryInfo_Then_ReturnsOneByteAndGray8()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.R8;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(1, bpp);
        Assert.AreEqual(PixelFormat.Gray8, pixelFormat);
    }

    /// <summary>驗證 R16 對應之每像素位元組數為 2 且對應像素格式為 Gray16。</summary>
    [TestMethod]
    public void Given_R16Format_When_QueryInfo_Then_ReturnsTwoBytesAndGray16()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.R16;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(2, bpp);
        Assert.AreEqual(PixelFormat.Gray16, pixelFormat);
    }

    /// <summary>驗證 RFloat 對應之每像素位元組數為 4 且對應像素格式為 GrayF32。</summary>
    [TestMethod]
    public void Given_RFloatFormat_When_QueryInfo_Then_ReturnsFourBytesAndGrayF32()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.RFloat;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(4, bpp);
        Assert.AreEqual(PixelFormat.GrayF32, pixelFormat);
    }

    /// <summary>驗證 RgbaFloat 對應之每像素位元組數為 16 且對應像素格式為 RgbaF32。</summary>
    [TestMethod]
    public void Given_RgbaFloatFormat_When_QueryInfo_Then_ReturnsSixteenBytesAndRgbaF32()
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.RgbaFloat;

        // Act
        int bpp = UnityTextureFormatInfo.GetBytesPerPixel(format);
        PixelFormat pixelFormat = UnityTextureFormatInfo.ToMorionPixelFormat(format);

        // Assert
        Assert.AreEqual(16, bpp);
        Assert.AreEqual(PixelFormat.RgbaF32, pixelFormat);
    }

    /// <summary>驗證未知格式呼叫 GetBytesPerPixel 時擲出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_UndefinedFormat_When_GetBytesPerPixel_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const UnityTextureFormat invalidFormat = (UnityTextureFormat)99;

        // Act
        Action act = () => UnityTextureFormatInfo.GetBytesPerPixel(invalidFormat);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證未知格式呼叫 ToMorionPixelFormat 時擲出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_UndefinedFormat_When_ToMorionPixelFormat_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const UnityTextureFormat invalidFormat = (UnityTextureFormat)99;

        // Act
        Action act = () => UnityTextureFormatInfo.ToMorionPixelFormat(invalidFormat);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    #endregion

    #region 全 7 格式垂直翻轉與非翻轉來回驗證

    /// <summary>驗證所有 7 種 UnityTextureFormat 在垂直翻轉模式下與對應 Morion 格式可精確來回轉換。</summary>
    [TestMethod]
    [DataRow(UnityTextureFormat.Rgba32, PixelFormat.Rgba8888, 4, true)]
    [DataRow(UnityTextureFormat.Rgba32, PixelFormat.Rgba8888, 4, false)]
    [DataRow(UnityTextureFormat.Bgra32, PixelFormat.Bgra8888, 4, true)]
    [DataRow(UnityTextureFormat.Bgra32, PixelFormat.Bgra8888, 4, false)]
    [DataRow(UnityTextureFormat.Rgb24, PixelFormat.Rgb888, 3, true)]
    [DataRow(UnityTextureFormat.Rgb24, PixelFormat.Rgb888, 3, false)]
    [DataRow(UnityTextureFormat.R8, PixelFormat.Gray8, 1, true)]
    [DataRow(UnityTextureFormat.R8, PixelFormat.Gray8, 1, false)]
    [DataRow(UnityTextureFormat.R16, PixelFormat.Gray16, 2, true)]
    [DataRow(UnityTextureFormat.R16, PixelFormat.Gray16, 2, false)]
    [DataRow(UnityTextureFormat.RFloat, PixelFormat.GrayF32, 4, true)]
    [DataRow(UnityTextureFormat.RFloat, PixelFormat.GrayF32, 4, false)]
    [DataRow(UnityTextureFormat.RgbaFloat, PixelFormat.RgbaF32, 16, true)]
    [DataRow(UnityTextureFormat.RgbaFloat, PixelFormat.RgbaF32, 16, false)]
    public void Given_MatchingFormat_When_RoundTripWithUnityRawTexture_Then_PixelsAndRowOrderMatch(
        UnityTextureFormat unityFormat,
        PixelFormat morionFormat,
        int bpp,
        bool flipVertically)
    {
        // Arrange
        const int width = 5;
        const int height = 4;
        var info = new PixmapInfo(width, height, morionFormat);
        byte[] src = CreatePatternBytes(width * height * bpp, seed: (int)unityFormat + 1);
        byte[] unityBuf = new byte[UnityRawTextureBridge.GetRequiredByteCount(width, height, unityFormat)];
        byte[] roundTripped = new byte[src.Length];
        int rowBytes = width * bpp;

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in info, unityBuf, unityFormat, flipVertically);
        UnityRawTextureBridge.FromUnityRawTextureInto(unityBuf, width, height, unityFormat, roundTripped, in info, flipVertically);

        // Assert
        int expectedRowForTop = flipVertically ? height - 1 : 0;
        CollectionAssert.AreEqual(
            src.AsSpan(0, rowBytes).ToArray(),
            unityBuf.AsSpan(expectedRowForTop * rowBytes, rowBytes).ToArray());
        CollectionAssert.AreEqual(src, roundTripped);
    }

    /// <summary>驗證非緊密排列（padded stride）來源與目標在垂直翻轉時可正確對應且保留填充位元組。</summary>
    [TestMethod]
    public void Given_NonContiguousRowStride_When_RoundTripWithFlip_Then_PixelsMatchAndPaddingPreserved()
    {
        // Arrange
        const int width = 7;
        const int height = 3;
        const int minRow = width * 4;
        const int stride = minRow + 16;
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888);
        byte[] src = new byte[((height - 1) * stride) + minRow];
        FillPattern(src, seed: 42);
        byte[] unityBuf = new byte[UnityRawTextureBridge.GetRequiredByteCount(width, height, UnityTextureFormat.Rgba32)];
        byte[] dst = new byte[src.Length];
        dst.AsSpan().Fill(0xA5);

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in info, unityBuf, UnityTextureFormat.Rgba32, flipVertically: true, srcRowBytes: stride);
        UnityRawTextureBridge.FromUnityRawTextureInto(unityBuf, width, height, UnityTextureFormat.Rgba32, dst, in info, flipVertically: true, dstRowBytes: stride);

        // Assert
        Assert.IsTrue(src.AsSpan(0, minRow).SequenceEqual(dst.AsSpan(0, minRow)));
        Assert.IsTrue(src.AsSpan(stride, minRow).SequenceEqual(dst.AsSpan(stride, minRow)));
        Assert.IsTrue(src.AsSpan(2 * stride, minRow).SequenceEqual(dst.AsSpan(2 * stride, minRow)));
        Assert.AreEqual((byte)0xA5, dst[minRow]);
        Assert.AreEqual((byte)0xA5, dst[stride + minRow + 15]);
    }

    #endregion

    #region SIMD 紅藍通道交換與尾端寬度驗證

    /// <summary>驗證 Rgba8888 與 Bgra32 在各 SIMD 尾端寬度（1, 3, 7, 15, 16, 17, 33）下垂直翻轉轉換正確。</summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(7)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(33)]
    public void Given_SimdTailWidths_When_Rgba8888ToBgra32AndBack_Then_MatchesScalarReference(int width)
    {
        // Arrange
        const int height = 3;
        var rgbaInfo = new PixmapInfo(width, height, PixelFormat.Rgba8888);
        byte[] srcRgba = CreatePatternBytes(width * height * 4, seed: width + 10);
        byte[] expectedBgra = ComputeExpectedSwapRb(srcRgba, width, height, flipVertically: true, forceOpaqueAlpha: false);
        byte[] actualBgra = new byte[srcRgba.Length];
        byte[] actualRoundTrip = new byte[srcRgba.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(srcRgba, in rgbaInfo, actualBgra, UnityTextureFormat.Bgra32, flipVertically: true);
        UnityRawTextureBridge.FromUnityRawTextureInto(actualBgra, width, height, UnityTextureFormat.Bgra32, actualRoundTrip, in rgbaInfo, flipVertically: true);

        // Assert
        CollectionAssert.AreEqual(expectedBgra, actualBgra);
        CollectionAssert.AreEqual(srcRgba, actualRoundTrip);
    }

    /// <summary>驗證 Bgra8888 與 Rgba32 在各 SIMD 尾端寬度（1, 3, 7, 15, 16, 17, 33）下非翻轉轉換正確。</summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(7)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(33)]
    public void Given_SimdTailWidths_When_Bgra8888ToRgba32NoFlip_Then_MatchesScalarReference(int width)
    {
        // Arrange
        const int height = 3;
        var bgraInfo = new PixmapInfo(width, height, PixelFormat.Bgra8888);
        byte[] srcBgra = CreatePatternBytes(width * height * 4, seed: width + 77);
        byte[] expectedRgba = ComputeExpectedSwapRb(srcBgra, width, height, flipVertically: false, forceOpaqueAlpha: false);
        byte[] actualRgba = new byte[srcBgra.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(srcBgra, in bgraInfo, actualRgba, UnityTextureFormat.Rgba32, flipVertically: false);

        // Assert
        CollectionAssert.AreEqual(expectedRgba, actualRgba);
    }

    /// <summary>驗證 Rgb888x 轉 Bgra32 在各 SIMD 尾端寬度下會交換紅藍通道並強制 Alpha 為 255。</summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(7)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(33)]
    public void Given_Rgb888xSource_When_ToUnityBgra32_Then_SwapsRbAndForcesOpaqueAlpha(int width)
    {
        // Arrange
        const int height = 2;
        var srcInfo = new PixmapInfo(width, height, PixelFormat.Rgb888x);
        byte[] src = CreatePatternBytes(width * height * 4, seed: width + 200);
        byte[] expected = ComputeExpectedSwapRb(src, width, height, flipVertically: true, forceOpaqueAlpha: true);
        byte[] actual = new byte[src.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in srcInfo, actual, UnityTextureFormat.Bgra32, flipVertically: true);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證 Rgb888x 轉 Rgba32 在各 SIMD 尾端寬度下保留 RGB 順序並強制 Alpha 為 255。</summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(15)]
    [DataRow(17)]
    public void Given_Rgb888xSource_When_ToUnityRgba32_Then_ForcesOpaqueAlpha(int width)
    {
        // Arrange
        const int height = 2;
        var srcInfo = new PixmapInfo(width, height, PixelFormat.Rgb888x);
        byte[] src = CreatePatternBytes(width * height * 4, seed: width + 300);
        byte[] expected = new byte[src.Length];
        for (int y = 0; y < height; y++)
        {
            int dstY = height - 1 - y;
            for (int x = 0; x < width; x++)
            {
                int si = ((y * width) + x) * 4;
                int di = ((dstY * width) + x) * 4;
                expected[di] = src[si];
                expected[di + 1] = src[si + 1];
                expected[di + 2] = src[si + 2];
                expected[di + 3] = 255;
            }
        }
        byte[] actual = new byte[src.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in srcInfo, actual, UnityTextureFormat.Rgba32, flipVertically: true);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    #endregion

    #region 跨格式轉換與 UnityColor32 來回驗證

    /// <summary>驗證 UnityColor32 在垂直翻轉模式下與 Bgra8888 可正確交換紅藍通道並來回轉換。</summary>
    [TestMethod]
    public void Given_Bgra8888Pixels_When_RoundTripUnityColor32WithFlip_Then_ColorsMatchExpected()
    {
        // Arrange
        const int width = 9;
        const int height = 2;
        var bgraInfo = new PixmapInfo(width, height, PixelFormat.Bgra8888);
        byte[] srcBgra = CreatePatternBytes(width * height * 4, seed: 13);
        var colors = new UnityColor32[width * height];
        byte[] roundTripped = new byte[srcBgra.Length];

        // Act
        UnityRawTextureBridge.ToUnityColor32Into(srcBgra, in bgraInfo, colors, flipVertically: true);
        UnityRawTextureBridge.FromUnityColor32Into(colors, width, height, roundTripped, in bgraInfo, flipVertically: true);

        // Assert
        Assert.AreEqual(srcBgra[2], colors[width].R);
        Assert.AreEqual(srcBgra[1], colors[width].G);
        Assert.AreEqual(srcBgra[0], colors[width].B);
        Assert.AreEqual(srcBgra[3], colors[width].A);
        CollectionAssert.AreEqual(srcBgra, roundTripped);
    }

    /// <summary>驗證 Bgr888 轉 Unity Rgb24 時能交換紅藍通道並正確翻轉列順序。</summary>
    [TestMethod]
    public void Given_Bgr888Source_When_ToUnityRgb24WithFlip_Then_SwapsRbAndFlipsRows()
    {
        // Arrange
        const int width = 2;
        const int height = 2;
        var srcInfo = new PixmapInfo(width, height, PixelFormat.Bgr888);
        byte[] src = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120];
        byte[] expected = [90, 80, 70, 120, 110, 100, 30, 20, 10, 60, 50, 40];
        byte[] actual = new byte[src.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in srcInfo, actual, UnityTextureFormat.Rgb24, flipVertically: true);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證 Rgb888 轉 Unity Rgba32 會補上不透明 Alpha 並保留 RGB 順序。</summary>
    [TestMethod]
    public void Given_Rgb888Source_When_ToUnityRgba32NoFlip_Then_ExpandsWithOpaqueAlpha()
    {
        // Arrange
        const int width = 2;
        const int height = 1;
        var srcInfo = new PixmapInfo(width, height, PixelFormat.Rgb888);
        byte[] src = [11, 22, 33, 44, 55, 66];
        byte[] expected = [11, 22, 33, 255, 44, 55, 66, 255];
        byte[] actual = new byte[expected.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in srcInfo, actual, UnityTextureFormat.Rgba32, flipVertically: false);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證 Unity Bgra32 轉 Morion Rgb888 會正確取出 RGB 並交換紅藍通道。</summary>
    [TestMethod]
    public void Given_UnityBgra32Source_When_FromUnityToRgb888NoFlip_Then_PacksRgbCorrectly()
    {
        // Arrange
        const int width = 2;
        const int height = 1;
        var dstInfo = new PixmapInfo(width, height, PixelFormat.Rgb888);
        byte[] srcUnity = [30, 20, 10, 128, 60, 50, 40, 200];
        byte[] expected = [10, 20, 30, 40, 50, 60];
        byte[] actual = new byte[expected.Length];

        // Act
        UnityRawTextureBridge.FromUnityRawTextureInto(srcUnity, width, height, UnityTextureFormat.Bgra32, actual, in dstInfo, flipVertically: false);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證未走專屬快路之 Rgb565 格式透過 PixelConverter 退回路徑可正確垂直翻轉轉換。</summary>
    [TestMethod]
    public void Given_Rgb565Source_When_ToUnityRgba32WithFlip_Then_ConvertsViaPixelConverter()
    {
        // Arrange
        const int width = 2;
        const int height = 2;
        var srcInfo = new PixmapInfo(width, height, PixelFormat.Rgb565);
        byte[] src = new byte[width * height * 2];
        // Top row: pure red (0xF800), pure green (0x07E0)
        // Bottom row: pure blue (0x001F), white (0xFFFF)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(src.AsSpan(0, 2), 0xF800);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(src.AsSpan(2, 2), 0x07E0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(src.AsSpan(4, 2), 0x001F);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(src.AsSpan(6, 2), 0xFFFF);
        byte[] expected =
        [
            0, 0, 255, 255, 255, 255, 255, 255,
            255, 0, 0, 255, 0, 255, 0, 255
        ];
        byte[] actual = new byte[expected.Length];

        // Act
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in srcInfo, actual, UnityTextureFormat.Rgba32, flipVertically: true);

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    #endregion

    #region 便利配置包裝驗證

    /// <summary>驗證便利版 ToUnityRawTexture 與 FromUnityRawTexture（含填充跨距零初始化）結果正確。</summary>
    [TestMethod]
    public void Given_Rgba8888Source_When_UseAllocatingConvenienceWrappers_Then_OutputAndPaddingMatch()
    {
        // Arrange
        const int width = 4;
        const int height = 2;
        const int minRow = width * 4;
        const int paddedStride = minRow + 8;
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888);
        byte[] src = CreatePatternBytes(width * height * 4, seed: 55);

        // Act
        byte[] unity = UnityRawTextureBridge.ToUnityRawTexture(src, in info, UnityTextureFormat.Bgra32, flipVertically: true);
        byte[] restored = UnityRawTextureBridge.FromUnityRawTexture(unity, width, height, UnityTextureFormat.Bgra32, in info, flipVertically: true, dstRowBytes: paddedStride);

        // Assert
        Assert.AreEqual(src.Length, unity.Length);
        Assert.AreEqual(paddedStride + minRow, restored.Length);
        Assert.IsTrue(src.AsSpan(0, minRow).SequenceEqual(restored.AsSpan(0, minRow)));
        Assert.IsTrue(src.AsSpan(minRow, minRow).SequenceEqual(restored.AsSpan(paddedStride, minRow)));
        Assert.IsTrue(restored.AsSpan(minRow, 8).SequenceEqual(stackalloc byte[8]));
    }

    #endregion

    #region 穩態零配置斷言

    /// <summary>驗證暖機後執行 ToUnityRawTextureInto（SIMD R&lt;-&gt;B 交換）配置位元組為 0。</summary>
    [TestMethod]
    public void Given_WarmedUpBridge_When_ToUnityRawTextureIntoRgbaToBgra_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int width = 33;
        const int height = 16;
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888);
        byte[] src = CreatePatternBytes(width * height * 4, seed: 9);
        byte[] dst = new byte[src.Length];
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in info, dst, UnityTextureFormat.Bgra32, flipVertically: true);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        UnityRawTextureBridge.ToUnityRawTextureInto(src, in info, dst, UnityTextureFormat.Bgra32, flipVertically: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證暖機後執行 FromUnityRawTextureInto 配置位元組為 0。</summary>
    [TestMethod]
    public void Given_WarmedUpBridge_When_FromUnityRawTextureIntoBgraToRgba_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int width = 33;
        const int height = 16;
        var info = new PixmapInfo(width, height, PixelFormat.Rgba8888);
        byte[] src = CreatePatternBytes(width * height * 4, seed: 11);
        byte[] dst = new byte[src.Length];
        UnityRawTextureBridge.FromUnityRawTextureInto(src, width, height, UnityTextureFormat.Bgra32, dst, in info, flipVertically: true);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        UnityRawTextureBridge.FromUnityRawTextureInto(src, width, height, UnityTextureFormat.Bgra32, dst, in info, flipVertically: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證暖機後執行 ToUnityColor32Into 與 FromUnityColor32Into 配置位元組為 0。</summary>
    [TestMethod]
    public void Given_WarmedUpBridge_When_UnityColor32RoundTripInto_Then_AllocatesZeroBytes()
    {
        // Arrange
        const int width = 33;
        const int height = 8;
        var info = new PixmapInfo(width, height, PixelFormat.Bgra8888);
        byte[] src = CreatePatternBytes(width * height * 4, seed: 17);
        var colors = new UnityColor32[width * height];
        byte[] dst = new byte[src.Length];
        UnityRawTextureBridge.ToUnityColor32Into(src, in info, colors, flipVertically: true);
        UnityRawTextureBridge.FromUnityColor32Into(colors, width, height, dst, in info, flipVertically: true);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        UnityRawTextureBridge.ToUnityColor32Into(src, in info, colors, flipVertically: true);
        UnityRawTextureBridge.FromUnityColor32Into(colors, width, height, dst, in info, flipVertically: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region 負面邊界與例外防禦驗證

    /// <summary>驗證 GetRequiredByteCount 遇非正寬高時擲出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    [DataRow(0, 4)]
    [DataRow(-1, 4)]
    [DataRow(4, 0)]
    [DataRow(4, -2)]
    public void Given_InvalidDimensions_When_GetRequiredByteCount_Then_ThrowsArgumentOutOfRangeException(int width, int height)
    {
        // Arrange
        const UnityTextureFormat format = UnityTextureFormat.Rgba32;

        // Act
        Action act = () => UnityRawTextureBridge.GetRequiredByteCount(width, height, format);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 GetRequiredByteCount 發生整數溢位時擲出 OverflowException。</summary>
    [TestMethod]
    public void Given_OverflowingDimensions_When_GetRequiredByteCount_Then_ThrowsOverflowException()
    {
        // Arrange
        const int width = 65536;
        const int height = 65536;

        // Act
        Action act = () => UnityRawTextureBridge.GetRequiredByteCount(width, height, UnityTextureFormat.RgbaFloat);

        // Assert
        Assert.ThrowsException<OverflowException>(act);
    }

    /// <summary>驗證 ToUnityRawTextureInto 遇重疊緩衝區時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_OverlappingSpans_When_ToUnityRawTextureInto_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        byte[] shared = new byte[64];

        // Act
        Action act = () => UnityRawTextureBridge.ToUnityRawTextureInto(shared.AsSpan(0, 32), in info, shared.AsSpan(16, 32), UnityTextureFormat.Bgra32);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 FromUnityRawTextureInto 遇重疊緩衝區時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_OverlappingSpans_When_FromUnityRawTextureInto_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        byte[] shared = new byte[64];

        // Act
        Action act = () => UnityRawTextureBridge.FromUnityRawTextureInto(shared.AsSpan(0, 32), 4, 2, UnityTextureFormat.Bgra32, shared.AsSpan(16, 32), in info);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 ToUnityColor32Into 遇重疊緩衝區時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_OverlappingSpans_When_ToUnityColor32Into_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        var shared = new UnityColor32[8];

        // Act
        Action act = () => UnityRawTextureBridge.ToUnityColor32Into(MemoryMarshal.AsBytes(shared.AsSpan()), in info, shared.AsSpan());

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 ToUnityRawTextureInto 遇目標緩衝區過小時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UndersizedDestination_When_ToUnityRawTextureInto_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        byte[] src = new byte[32];
        byte[] smallDst = new byte[31];

        // Act
        Action act = () => UnityRawTextureBridge.ToUnityRawTextureInto(src, in info, smallDst, UnityTextureFormat.Rgba32);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 ToUnityRawTextureInto 遇來源緩衝區過小時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UndersizedSource_When_ToUnityRawTextureInto_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        byte[] smallSrc = new byte[31];
        byte[] dst = new byte[32];

        // Act
        Action act = () => UnityRawTextureBridge.ToUnityRawTextureInto(smallSrc, in info, dst, UnityTextureFormat.Rgba32);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 FromUnityRawTextureInto 遇寬高不符時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_MismatchedDimensions_When_FromUnityRawTextureInto_Then_ThrowsArgumentException()
    {
        // Arrange
        var dstInfo = new PixmapInfo(4, 3, PixelFormat.Rgba8888);
        byte[] src = new byte[4 * 2 * 4];
        byte[] dst = new byte[4 * 3 * 4];

        // Act
        Action act = () => UnityRawTextureBridge.FromUnityRawTextureInto(src, 4, 2, UnityTextureFormat.Rgba32, dst, in dstInfo);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證負數或小於最小列寬的 rowBytes 會擲出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    [DataRow(-1)]
    [DataRow(15)]
    public void Given_InvalidSrcRowBytes_When_ToUnityRawTextureInto_Then_ThrowsArgumentOutOfRangeException(int invalidStride)
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        byte[] src = new byte[32];
        byte[] dst = new byte[32];

        // Act
        Action act = () => UnityRawTextureBridge.ToUnityRawTextureInto(src, in info, dst, UnityTextureFormat.Rgba32, srcRowBytes: invalidStride);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 ToUnityColor32Into 遇目標陣列元素數不足時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UndersizedColorArray_When_ToUnityColor32Into_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        byte[] src = new byte[32];
        var smallColors = new UnityColor32[7];

        // Act
        Action act = () => UnityRawTextureBridge.ToUnityColor32Into(src, in info, smallColors);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 FromUnityColor32Into 遇來源陣列元素數不足時擲出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UndersizedColorArray_When_FromUnityColor32Into_Then_ThrowsArgumentException()
    {
        // Arrange
        var dstInfo = new PixmapInfo(4, 2, PixelFormat.Rgba8888);
        var smallColors = new UnityColor32[7];
        byte[] dst = new byte[32];

        // Act
        Action act = () => UnityRawTextureBridge.FromUnityColor32Into(smallColors, 4, 2, dst, in dstInfo);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    #endregion

    private static byte[] CreatePatternBytes(int length, int seed)
    {
        byte[] data = new byte[length];
        FillPattern(data, seed);
        return data;
    }

    private static void FillPattern(byte[] buffer, int seed)
    {
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] = (byte)unchecked((i * 37) + (seed * 17) + (i >> 3));
    }

    private static byte[] ComputeExpectedSwapRb(byte[] src, int width, int height, bool flipVertically, bool forceOpaqueAlpha)
    {
        byte[] expected = new byte[src.Length];
        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertically ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int si = ((y * width) + x) * 4;
                int di = ((dstY * width) + x) * 4;
                expected[di] = src[si + 2];
                expected[di + 1] = src[si + 1];
                expected[di + 2] = src[si];
                expected[di + 3] = forceOpaqueAlpha ? (byte)255 : src[si + 3];
            }
        }
        return expected;
    }
}

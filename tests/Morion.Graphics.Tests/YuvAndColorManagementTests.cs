using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>
/// 色彩對照表（ColorMaps）、AdobeRGB/ProPhotoRGB、色彩空間轉換、YUV 轉換與 Bayer 解馬賽克單元測試。
/// </summary>
[TestClass]
public sealed class YuvAndColorManagementTests
{
    /// <summary>驗證全部 20 組 ColorMaps 皆具備 256×3 RGB LUT 且 ApplyInto 穩態零配置。</summary>
    [TestMethod]
    public void Given_AllTwentyColorMaps_When_ApplyIntoAfterWarmup_Then_SucceedsWithZeroAllocation()
    {
        // Arrange
        byte[] gray = new byte[64];
        byte[] rgb = new byte[64 * 3];
        for (int i = 0; i < gray.Length; i++) gray[i] = (byte)(i * 4);
        var dstInfo = new PixmapInfo(64, 1, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb);
        ColorMaps.ApplyInto(gray, 64, 1, 64, rgb, in dstInfo, ColorMapKind.Turbo);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int m = 0; m < 20; m++)
        {
            var kind = (ColorMapKind)m;
            ReadOnlySpan<byte> lut = ColorMaps.GetRgbLut(kind);
            Assert.AreEqual(768, lut.Length);
            ColorMaps.ApplyInto(gray, 64, 1, 64, rgb, in dstInfo, kind);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 AdobeRGB 與 ProPhotoRGB 色彩空間之線性往返轉換誤差小於 1e-4。</summary>
    [TestMethod]
    public void Given_AdobeRgbAndProPhotoRgb_When_RoundTrippingLinear_Then_PreservesValues()
    {
        // Arrange
        const float sample = 0.45f;

        // Act
        float adobeRoundTrip = ColorSpace.AdobeRgb.FromLinearComponent(ColorSpace.AdobeRgb.ToLinearComponent(sample));
        float proPhotoRoundTrip = ColorSpace.ProPhotoRgb.FromLinearComponent(ColorSpace.ProPhotoRgb.ToLinearComponent(sample));

        // Assert
        Assert.AreEqual(sample, adobeRoundTrip, 1e-4f);
        Assert.AreEqual(sample, proPhotoRoundTrip, 1e-4f);
    }

    /// <summary>驗證 sRGB 與 HSV/HSL/Lab/Luv 互轉精度與 NaN 防禦。</summary>
    [TestMethod]
    public void Given_SrgbColor_When_RoundTrippingColorSpacesAndNaN_Then_AccurateAndSafe()
    {
        // Arrange
        var c = new ColorF(0.25f, 0.55f, 0.85f, 1f);

        // Act
        var (h1, s1, v1) = ColorSpaceConversions.SrgbToHsv(c);
        ColorF hsvBack = ColorSpaceConversions.HsvToSrgb(h1, s1, v1);
        var (h2, s2, l2) = ColorSpaceConversions.SrgbToHsl(c);
        ColorF hslBack = ColorSpaceConversions.HslToSrgb(h2, s2, l2);
        var (l3, a3, b3) = ColorSpaceConversions.SrgbToCieLab(c);
        ColorF labBack = ColorSpaceConversions.CieLabToSrgb(l3, a3, b3);
        var (l4, u4, v4) = ColorSpaceConversions.SrgbToCieLuv(c);
        ColorF luvBack = ColorSpaceConversions.CieLuvToSrgb(l4, u4, v4);
        ColorF nanGuard = ColorSpaceConversions.HsvToSrgb(float.NaN, float.PositiveInfinity, 0.5f);

        // Assert
        Assert.AreEqual(c.R, hsvBack.R, 1e-3f);
        Assert.AreEqual(c.G, hslBack.G, 1e-3f);
        Assert.AreEqual(c.B, labBack.B, 2e-3f);
        Assert.AreEqual(c.R, luvBack.R, 2e-3f);
        Assert.AreEqual(0f, nanGuard.R);
        Assert.AreEqual(0f, nanGuard.G);
        Assert.AreEqual(0f, nanGuard.B);
    }

    /// <summary>驗證 YuvPixelConverter 於 NV12/NV21/I420/YV12/YUY2/UYVY 轉換成功且 NV12 穩態零配置。</summary>
    [TestMethod]
    public void Given_YuvFormats_When_ConvertingToRgba_Then_SucceedsAndNv12IsZeroAlloc()
    {
        // Arrange
        const int w = 32, h = 16;
        byte[] y = new byte[w * h];
        byte[] uv = new byte[w * (h / 2)];
        byte[] u = new byte[(w / 2) * (h / 2)];
        byte[] v = new byte[(w / 2) * (h / 2)];
        byte[] packed422 = new byte[w * h * 2];
        byte[] rgba = new byte[w * h * 4];
        Array.Fill(y, (byte)128);
        Array.Fill(uv, (byte)128);
        Array.Fill(u, (byte)128);
        Array.Fill(v, (byte)128);
        Array.Fill(packed422, (byte)128);
        var info = new PixmapInfo(w, h, PixelFormat.Rgba8888, AlphaType.Opaque, ColorSpace.Srgb);

        Assert.IsTrue(YuvPixelConverter.TryConvertToPackedInto(y, w, uv, w, [], 0, YuvPixelFormat.Nv12, rgba, in info));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool nv12Ok = YuvPixelConverter.TryConvertToPackedInto(y, w, uv, w, [], 0, YuvPixelFormat.Nv12, rgba, in info);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;

        bool nv21Ok = YuvPixelConverter.TryConvertToPackedInto(y, w, uv, w, [], 0, YuvPixelFormat.Nv21, rgba, in info);
        bool i420Ok = YuvPixelConverter.TryConvertToPackedInto(y, w, u, w / 2, v, w / 2, YuvPixelFormat.I420, rgba, in info);
        bool yv12Ok = YuvPixelConverter.TryConvertToPackedInto(y, w, u, w / 2, v, w / 2, YuvPixelFormat.Yv12, rgba, in info);
        bool yuy2Ok = YuvPixelConverter.TryConvertToPackedInto(packed422, w * 2, [], 0, [], 0, YuvPixelFormat.Yuy2, rgba, in info);
        bool uyvyOk = YuvPixelConverter.TryConvertToPackedInto(packed422, w * 2, [], 0, [], 0, YuvPixelFormat.Uyvy, rgba, in info);

        // Assert
        Assert.IsTrue(nv12Ok && nv21Ok && i420Ok && yv12Ok && yuy2Ok && uyvyOk);
        Assert.AreEqual(0L, alloc);
    }

    /// <summary>驗證 BayerDemosaic 四種 CFA 排列於雙線性與 Malvar 5x5 下皆能維持常數表面像素一致。</summary>
    [TestMethod]
    [DataRow(BayerCfaPattern.Bggr)]
    [DataRow(BayerCfaPattern.Gbrg)]
    [DataRow(BayerCfaPattern.Rggb)]
    [DataRow(BayerCfaPattern.Grbg)]
    public void Given_ConstantBayerFrame_When_Demosaicing_Then_PreservesConstantValue(BayerCfaPattern pattern)
    {
        // Arrange
        const int w = 16, h = 16;
        byte[] raw = new byte[w * h];
        Array.Fill(raw, (byte)120);
        byte[] dstBilinear = new byte[w * h * 3];
        byte[] dstMalvar = new byte[w * h * 3];

        var rgbInfo = new PixmapInfo(w, h, PixelFormat.Rgb888, AlphaType.Opaque, ColorSpace.Srgb);

        // Act
        BayerDemosaic.DemosaicInto(raw, w, h, w, dstBilinear, in rgbInfo, pattern, BayerDemosaicAlgorithm.Bilinear);
        BayerDemosaic.DemosaicInto(raw, w, h, w, dstMalvar, in rgbInfo, pattern, BayerDemosaicAlgorithm.MalvarHeCutler5x5);

        // Assert
        Assert.AreEqual(120, dstBilinear[(8 * w + 8) * 3]);
        Assert.AreEqual(120, dstMalvar[(8 * w + 8) * 3]);
    }
}

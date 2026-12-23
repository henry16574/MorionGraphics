using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

/// <summary>驗證基礎幾何矩陣、圓角矩形、色彩空間管理與 Pixmap／採樣放大縮小的單元測試。</summary>
[TestClass]
public sealed class PrimitivesColorAndSamplingTests
{
    /// <summary>驗證 3x3 透視矩陣由 2D 仿射轉換建構並能反轉與轉換回 2D 矩陣。</summary>
    [TestMethod]
    public void Given_AffineMatrix3x3_When_TryInvertAndTryToTransform2D_Then_RecoversInverseAndAffine()
    {
        // Arrange
        var xf = Transform2D.CreateTranslation(12f, -8f);
        var m3 = Matrix3x3.FromTransform2D(xf);

        // Act
        bool inverted = m3.TryInvert(out Matrix3x3 inv);
        bool backTo2d = inv.TryToTransform2D(out Transform2D xfInv);
        PointF mapped = xfInv.TransformPoint(new PointF(12f, -8f));

        // Assert
        Assert.IsTrue(inverted);
        Assert.IsTrue(backTo2d);
        Assert.AreEqual(0f, mapped.X, 1e-3f);
        Assert.AreEqual(0f, mapped.Y, 1e-3f);
    }

    /// <summary>驗證 4x4 3D 矩陣套用 Y 軸旋轉與透視投影後可投影為有效 3x3 透視矩陣。</summary>
    [TestMethod]
    public void Given_Matrix4x4RotationY_When_ProjectToMatrix3x3_Then_ProducesNonIdentityPerspectiveMatrix()
    {
        // Arrange
        var rotY = Matrix4x4F.CreateRotationY(30f);
        var proj = Matrix4x4F.CreatePerspective(1f, 500f, 45f);
        var combined = Matrix4x4F.Multiply(proj, rotY);

        // Act
        Matrix3x3 m3 = combined.ProjectToMatrix3x3();
        PointF p = m3.TransformPoint(new PointF(100f, 50f));

        // Assert
        Assert.IsTrue(m3.HasPerspective);
        Assert.AreNotEqual(100f, p.X);
    }

    /// <summary>驗證各角落獨立半徑之圓角矩形可正確產生圓角矩形屬性與縮小內縮。</summary>
    [TestMethod]
    public void Given_RoundRectPerCornerRadii_When_DeflateCalled_Then_RadiiShrinkProportionally()
    {
        // Arrange
        var rr = new RoundRect(
            new RectF(10f, 10f, 100f, 60f),
            new CornerRadius(12f, 10f),
            new CornerRadius(8f, 8f),
            new CornerRadius(6f, 6f),
            new CornerRadius(4f, 4f));

        // Act
        RoundRect inner = rr.Deflate(2f, 2f);

        // Assert
        Assert.AreEqual(96f, inner.Rect.Width, 1e-4f);
        Assert.AreEqual(10f, inner.TopLeft.Rx, 1e-4f);
        Assert.IsFalse(inner.IsRect);
    }

    /// <summary>驗證主要色域色彩空間定義以及無效 ICC Profile 輸入。</summary>
    [DataTestMethod]
    [DataRow(ColorSpaceKind.Srgb)]
    [DataRow(ColorSpaceKind.LinearSrgb)]
    [DataRow(ColorSpaceKind.DisplayP3)]
    [DataRow(ColorSpaceKind.Rec2020)]
    public void Given_SupportedColorSpaceKind_When_RoundTrippingColor_Then_PreservesValidUnitRange(ColorSpaceKind kind)
    {
        // Arrange
        ColorSpace cs = kind switch
        {
            ColorSpaceKind.LinearSrgb => ColorSpace.LinearSrgb,
            ColorSpaceKind.DisplayP3 => ColorSpace.DisplayP3,
            ColorSpaceKind.Rec2020 => ColorSpace.Rec2020,
            _ => ColorSpace.Srgb
        };
        var sample = new ColorF(0.6f, 0.3f, 0.8f, 1f);

        // Act
        ColorF linear = cs.Convert(sample, ColorSpace.LinearSrgb);
        ColorF back = ColorSpace.LinearSrgb.Convert(linear, cs);

        // Assert
        Assert.AreEqual(kind, cs.Kind);
        Assert.AreEqual(0.6f, back.R, 1e-2f);
        Assert.AreEqual(0.3f, back.G, 1e-2f);
    }

    /// <summary>驗證損毀或過短的 ICC Profile 位元組會安全回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidIccProfileBytes_When_TryFromIccProfile_Then_ReturnsFalse()
    {
        // Arrange
        byte[] garbage = [1, 2, 3, 4];

        // Act
        bool ok = ColorSpace.TryFromIccProfile(garbage, out ColorSpace? cs);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(cs);
    }

    /// <summary>驗證支援的每種像素格式都能與 Rgba8888 互相轉換並正確封裝於 Pixmap。</summary>
    [DataTestMethod]
    [DataRow(PixelFormat.Rgba8888)]
    [DataRow(PixelFormat.Bgra8888)]
    [DataRow(PixelFormat.Rgb565)]
    [DataRow(PixelFormat.Rgb888x)]
    [DataRow(PixelFormat.Gray8)]
    [DataRow(PixelFormat.Alpha8)]
    [DataRow(PixelFormat.RgbaF16)]
    [DataRow(PixelFormat.RgbaF32)]
    [DataRow(PixelFormat.Rgba1010102)]
    public void Given_AllPixelFormats_When_ConvertingToAndFromRgba8888_Then_SucceedsWithoutThrow(PixelFormat fmt)
    {
        // Arrange
        var info = new PixmapInfo(4, 4, fmt, AlphaType.Unpremultiplied);
        var src = new RgbaImage(4, 4, Enumerable.Repeat((byte)200, 4 * 4 * 4).ToArray());

        // Act
        Pixmap srcPix = Pixmap.FromRgbaImage(src);
        Pixmap converted = srcPix.ConvertTo(info);
        RgbaImage roundtrip = converted.ToRgbaImage();

        // Assert
        Assert.AreEqual(4, roundtrip.Width);
        Assert.AreEqual(4, roundtrip.Height);
    }

    /// <summary>驗證每種取樣模式與 Mipmap 縮放器在 Resize 時都能輸出預期尺寸。</summary>
    [DataTestMethod]
    [DataRow(FilterMode.Nearest, MipmapMode.None, false)]
    [DataRow(FilterMode.Linear, MipmapMode.None, false)]
    [DataRow(FilterMode.Linear, MipmapMode.Linear, false)]
    [DataRow(FilterMode.Linear, MipmapMode.None, true)]
    public void Given_SamplingOptions_When_ResizingImage_Then_ProducesTargetDimensions(
        FilterMode filter, MipmapMode mipmap, bool useCubic)
    {
        // Arrange
        var src = new RgbaImage(16, 16, Enumerable.Repeat((byte)180, 16 * 16 * 4).ToArray());
        var opts = useCubic
            ? SamplingOptions.Mitchell
            : new SamplingOptions(filter, mipmap);

        // Act
        RgbaImage dst = ImageResizer.Resize(src, 8, 8, opts);

        // Assert
        Assert.AreEqual(8, dst.Width);
        Assert.AreEqual(8, dst.Height);
    }
}

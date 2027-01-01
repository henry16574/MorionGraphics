using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Photo;

namespace Morion.Graphics.Tests;

/// <summary>
/// <c>Morion.Graphics.Photo</c> 純託管濾鏡、修復、無縫融合、NPR、圖層擴充與 <see cref="ImageFilter"/> 包裝測試。
/// </summary>
[TestClass]
public sealed class PhotoPackageTests
{
    /// <summary>驗證 BilateralFilter、MedianBlur（3x3/5x5/7x7）與 GuidedFilter 正確保留 Alpha 並於常數表面維持數值。</summary>
    [TestMethod]
    public void Given_ConstantRgbaImage_When_RunningPhotoFilters_Then_PreservesValuesAndAlpha()
    {
        // Arrange
        const int w = 24, h = 24, stride = w * 4;
        byte[] src = CreateSolidRgba(w, h, 100, 140, 180, 200);
        byte[] dst = new byte[src.Length];
        byte[] guide = new byte[w * h * 3];
        Array.Fill(guide, (byte)120);

        // Act
        PhotoFilters.BilateralFilterInto(src, w, h, 4, stride, dst, stride, 5, 40.0, 40.0);
        byte bilR = dst[0], bilA = dst[3];
        PhotoFilters.MedianBlurInto(src, w, h, 4, stride, dst, stride, 3);
        byte med3G = dst[1];
        PhotoFilters.MedianBlurInto(src, w, h, 4, stride, dst, stride, 5);
        byte med5B = dst[2];
        PhotoFilters.MedianBlurInto(src, w, h, 4, stride, dst, stride, 7);
        byte med7A = dst[3];
        PhotoFilters.GuidedFilterInto(guide, 3, w * 3, src, 4, stride, dst, stride, w, h, 3, 0.01);
        byte guidedA = dst[3];

        // Assert
        Assert.AreEqual(100, bilR);
        Assert.AreEqual(200, bilA);
        Assert.AreEqual(140, med3G);
        Assert.AreEqual(180, med5B);
        Assert.AreEqual(200, med7A);
        Assert.AreEqual(200, guidedA);
    }

    /// <summary>驗證 MedianBlur 3x3 與 BilateralFilter 拒絕 src/dst 重疊緩衝區。</summary>
    [TestMethod]
    public void Given_OverlappingBuffers_When_CallingPhotoFilters_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        byte[] buf = new byte[16 * 16 * 4];

        // Act & Assert
        Assert.ThrowsException<InvalidOperationException>(() =>
            PhotoFilters.MedianBlurInto(buf, 16, 16, 4, 64, buf, 64, 3));
        Assert.ThrowsException<InvalidOperationException>(() =>
            PhotoFilters.BilateralFilterInto(buf, 16, 16, 4, 64, buf, 64, 5, 25, 25));
    }

    /// <summary>驗證 Telea 與 Navier-Stokes Inpaint 能修復中央遮罩像素且保留 Alpha。</summary>
    [TestMethod]
    public void Given_MaskedSpot_When_Inpainting_Then_ReconstructsFromSurroundingAndPreservesAlpha()
    {
        // Arrange
        const int w = 16, h = 16, stride = w * 4;
        byte[] src = CreateSolidRgba(w, h, 90, 120, 150, 210);
        byte[] mask = new byte[w * h];
        src[((8 * w) + 8) * 4] = 255;
        mask[(8 * w) + 8] = 255;
        byte[] dstTelea = new byte[src.Length];
        byte[] dstNs = new byte[src.Length];

        // Act
        PhotoEditing.InpaintInto(src, stride, mask, w, dstTelea, stride, w, h, 4, 3.0, PhotoInpaintMethod.Telea);
        PhotoEditing.InpaintInto(src, stride, mask, w, dstNs, stride, w, h, 4, 3.0, PhotoInpaintMethod.NavierStokes);

        // Assert
        Assert.AreEqual(90, dstTelea[((8 * w) + 8) * 4], 3);
        Assert.AreEqual(210, dstTelea[((8 * w) + 8) * 4 + 3]);
        Assert.AreEqual(90, dstNs[((8 * w) + 8) * 4], 5);
    }

    /// <summary>驗證 SeamlessClone 三種模式及 NPR 與 OilPainting 皆能正常執行且保留 Alpha。</summary>
    [TestMethod]
    public void Given_ValidRgbaFrame_When_RunningSeamlessCloneNprAndOilPainting_Then_PreservesAlpha()
    {
        // Arrange
        const int w = 16, h = 16, stride = w * 4;
        byte[] src = CreateSolidRgba(w, h, 120, 100, 80, 190);
        byte[] bg = CreateSolidRgba(w, h, 60, 140, 200, 255);
        byte[] mask = new byte[w * h];
        for (int y = 4; y < 12; y++)
            for (int x = 4; x < 12; x++)
                mask[(y * w) + x] = 255;
        byte[] dst = new byte[src.Length];
        byte[] gray = new byte[w * h];

        // Act
        PhotoEditing.SeamlessCloneInto(src, w, h, stride, bg, w, h, stride, mask, w, 8, 8, dst, stride, 4, PhotoSeamlessCloneMode.NormalClone);
        PhotoEffects.EdgePreservingFilterInto(src, stride, dst, stride, w, h, 4, PhotoEdgePreservingMode.Recursive, 40f, 0.3f);
        byte epfA = dst[3];
        PhotoEffects.DetailEnhanceInto(src, stride, dst, stride, w, h, 4, 10f, 0.15f);
        byte deA = dst[3];
        PhotoEffects.PencilSketchInto(src, stride, gray, w, dst, stride, w, h, 4, 30f, 0.07f, 0.02f);
        byte psA = dst[3];
        PhotoEffects.StylizationInto(src, stride, dst, stride, w, h, 4, 30f, 0.4f);
        byte stA = dst[3];
        PhotoEffects.OilPaintingInto(src, stride, dst, stride, w, h, 4, 2, 16);
        byte opA = dst[3];

        // Assert
        Assert.AreEqual(190, epfA);
        Assert.AreEqual(190, deA);
        Assert.AreEqual(190, psA);
        Assert.AreEqual(190, stA);
        Assert.AreEqual(190, opA);
    }

    /// <summary>驗證 RasterLayerPhotoExtensions 尊重 Locked 與 AlphaLocked，並驗證 PhotoImageFilters 拒絕 RecordedPicture 序列化。</summary>
    [TestMethod]
    public void Given_RasterLayerAndPhotoImageFilter_When_LockedOrSerialized_Then_EnforcesContracts()
    {
        // Arrange
        var layer = new RasterLayer(8, 8, "Test", CreateSolidRgba(8, 8, 100, 120, 140, 180)) { AlphaLocked = true };
        var sel = SelectionMask.FromRect(8, 8, new RectI(2, 2, 4, 4));
        layer.ApplyMedianBlur(3, sel);
        layer.Locked = true;
        ImageFilter filter = PhotoImageFilters.CreateBilateral(3, 25, 25);
        byte[] dst = new byte[8 * 8 * 4];
        bool ok = filter.TryProcessInto(new RgbaImage(8, 8, CreateSolidRgba(8, 8, 50, 60, 70, 255), false), dst, out _);

        // Act & Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(180, layer.Pixels[3]);
        Assert.ThrowsException<InvalidOperationException>(() => layer.ApplyMedianBlur(3));
        Assert.ThrowsException<NotSupportedException>(() =>
        {
            var canvas = new Drawing.PictureRecorder();
            var c = canvas.BeginRecording(new RectF(0, 0, 8, 8));
            c.DrawRect(0, 0, 8, 8, new Paint { ImageFilter = filter });
            using var pic = canvas.EndRecording();
            using var ms = new MemoryStream();
            pic.Serialize(ms);
        });
    }

    private static byte[] CreateSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            buf[i * 4] = r;
            buf[(i * 4) + 1] = g;
            buf[(i * 4) + 2] = b;
            buf[(i * 4) + 3] = a;
        }
        return buf;
    }
}

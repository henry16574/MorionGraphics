using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Avalonia;
using MorionPixelFormat = Morion.Graphics.Imaging.PixelFormat;

namespace Morion.Graphics.Views.Avalonia.Tests;

/// <summary>
/// 驗證 <see cref="AvaloniaBitmapConverter"/> 與 <see cref="MorionAvaloniaView"/> 在 Avalonia Headless 環境下之轉換、呈現與邊界防護行為。
/// </summary>
[TestClass]
public sealed class MorionAvaloniaViewTests
{
    private Window? _activeWindow;

    /// <summary>
    /// 測試結束時關閉可能仍開啟之無頭視窗以確保資源完整釋放。
    /// </summary>
    [TestCleanup]
    public void TestCleanup()
    {
        _activeWindow?.Close();
        _activeWindow = null;
    }
    /// <summary>
    /// 測試有效 RGBA8888 像素經轉換再轉回 Pixmap 時，能正確保留 RGB 通道並轉為預乘 BGRA8888。
    /// </summary>
    [TestMethod]
    public void Given_Rgba8888Pixels_When_ConvertToWriteableBitmapAndBackToPixmap_Then_PreservesColorChannels()
    {
        // Arrange
        byte[] rgba =
        [
            255, 0, 0, 255,
            0, 255, 0, 255,
            0, 0, 255, 255,
            200, 100, 50, 255
        ];
        var info = new PixmapInfo(2, 2, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        using WriteableBitmap bitmap = AvaloniaBitmapConverter.ToWriteableBitmap(rgba, in info);
        Pixmap roundTrip = AvaloniaBitmapConverter.ToPixmap(bitmap);

        // Assert
        Assert.AreEqual(2, bitmap.PixelSize.Width);
        Assert.AreEqual(2, bitmap.PixelSize.Height);
        Assert.AreEqual(MorionPixelFormat.Bgra8888, roundTrip.Info.Format);
        Assert.AreEqual(AlphaType.Premultiplied, roundTrip.Info.AlphaType);
        Assert.AreEqual((byte)0, roundTrip.Span[0]);
        Assert.AreEqual((byte)0, roundTrip.Span[1]);
        Assert.AreEqual((byte)255, roundTrip.Span[2]);
        Assert.AreEqual((byte)255, roundTrip.Span[3]);
        Assert.AreEqual((byte)50, roundTrip.Span[12]);
        Assert.AreEqual((byte)100, roundTrip.Span[13]);
        Assert.AreEqual((byte)200, roundTrip.Span[14]);
        Assert.AreEqual((byte)255, roundTrip.Span[15]);
    }

    /// <summary>
    /// 測試當傳入相同尺寸與格式的 reusable 點陣圖時，應直接重用同一實例而不配置新物件。
    /// </summary>
    [TestMethod]
    public void Given_MatchingReusableBitmap_When_ToWriteableBitmap_Then_ReusesSameInstance()
    {
        // Arrange
        var info = new PixmapInfo(4, 3, MorionPixelFormat.Bgra8888, AlphaType.Premultiplied, ColorSpace.Srgb);
        byte[] first = new byte[4 * 3 * 4];
        byte[] second = new byte[4 * 3 * 4];
        second[0] = 123;
        second[3] = 255;
        using WriteableBitmap reusable = AvaloniaBitmapConverter.ToWriteableBitmap(first, in info);

        // Act
        WriteableBitmap result = AvaloniaBitmapConverter.ToWriteableBitmap(second, in info, reusable: reusable);

        // Assert
        Assert.AreSame(reusable, result);
        Pixmap check = AvaloniaBitmapConverter.ToPixmap(result);
        Assert.AreEqual((byte)123, check.Span[0]);
        Assert.AreEqual((byte)255, check.Span[3]);
    }

    /// <summary>
    /// 測試當傳入不同尺寸的 reusable 點陣圖時，應建立新實例並回傳目標尺寸。
    /// </summary>
    [TestMethod]
    public void Given_MismatchedReusableBitmap_When_ToWriteableBitmap_Then_CreatesNewBitmapWithRequestedSize()
    {
        // Arrange
        var smallInfo = new PixmapInfo(2, 2, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        var largeInfo = new PixmapInfo(4, 3, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        using WriteableBitmap reusable = AvaloniaBitmapConverter.ToWriteableBitmap(new byte[2 * 2 * 4], in smallInfo);

        // Act
        using WriteableBitmap result = AvaloniaBitmapConverter.ToWriteableBitmap(new byte[4 * 3 * 4], in largeInfo, reusable: reusable);

        // Assert
        Assert.AreNotSame(reusable, result);
        Assert.AreEqual(4, result.PixelSize.Width);
        Assert.AreEqual(3, result.PixelSize.Height);
    }

    /// <summary>
    /// 測試含填充列跨距（padded rowBytes）的 Pixmap 轉換委派能正確跳過列尾填充位元組。
    /// </summary>
    [TestMethod]
    public void Given_PaddedRowBytesPixmap_When_ToWriteableBitmap_Then_IgnoresPaddingBytes()
    {
        // Arrange
        const int width = 2;
        const int height = 2;
        const int rowBytes = 12;
        byte[] buffer = new byte[rowBytes * height];
        // Row 0: pixel(0,0)=red, pixel(1,0)=green, 4 bytes padding
        buffer[0] = 255; buffer[3] = 255;
        buffer[5] = 255; buffer[7] = 255;
        // Row 1: pixel(0,1)=blue, pixel(1,1)=white, 4 bytes padding
        buffer[rowBytes + 2] = 255; buffer[rowBytes + 3] = 255;
        buffer[rowBytes + 4] = 255; buffer[rowBytes + 5] = 255; buffer[rowBytes + 6] = 255; buffer[rowBytes + 7] = 255;
        var pixmap = new Pixmap(new PixmapInfo(width, height, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb), buffer, rowBytes);

        // Act
        using WriteableBitmap bitmap = AvaloniaBitmapConverter.ToWriteableBitmap(pixmap);

        // Assert
        Pixmap roundTrip = AvaloniaBitmapConverter.ToPixmap(bitmap);
        Assert.AreEqual((byte)255, roundTrip.Span[2]); // (0,0) R
        Assert.AreEqual((byte)255, roundTrip.Span[5]); // (1,0) G
        Assert.AreEqual((byte)255, roundTrip.Span[8]); // (0,1) B
        Assert.AreEqual((byte)255, roundTrip.Span[14]); // (1,1) R
    }

    /// <summary>
    /// 測試傳入 null Pixmap 至轉換器時應拋出 ArgumentNullException。
    /// </summary>
    [TestMethod]
    public void Given_NullPixmap_When_ToWriteableBitmap_Then_ThrowsArgumentNullException()
    {
        // Arrange
        Pixmap? nullPixmap = null;

        // Act
        Action act = () => AvaloniaBitmapConverter.ToWriteableBitmap(nullPixmap!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試傳入 null WriteableBitmap 至 ToPixmap 時應拋出 ArgumentNullException。
    /// </summary>
    [TestMethod]
    public void Given_NullWriteableBitmap_When_ToPixmap_Then_ThrowsArgumentNullException()
    {
        // Arrange
        WriteableBitmap? nullBitmap = null;

        // Act
        Action act = () => AvaloniaBitmapConverter.ToPixmap(nullBitmap!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試無效寬高之 PixmapInfo 應拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    public void Given_InvalidDimensions_When_ToWriteableBitmap_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var invalidInfo = new PixmapInfo(0, 4, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        Action act = () => AvaloniaBitmapConverter.ToWriteableBitmap([], in invalidInfo);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試緩衝區長度不足時應拋出 ArgumentException。
    /// </summary>
    [TestMethod]
    public void Given_ShortBuffer_When_ToWriteableBitmap_Then_ThrowsArgumentException()
    {
        // Arrange
        var info = new PixmapInfo(4, 4, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        byte[] shortBuf = new byte[8];

        // Act
        Action act = () => AvaloniaBitmapConverter.ToWriteableBitmap(shortBuf, in info);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>
    /// 測試 MorionAvaloniaView 在有限與無限可用尺寸下之 Measure 與 Arrange 結果。
    /// </summary>
    [TestMethod]
    public void Given_FiniteAvailableSize_When_MeasureAndArrange_Then_DesiredSizeAndBoundsMatch()
    {
        // Arrange
        using var view = new MorionAvaloniaView();

        // Act
        view.Measure(new Size(320, 240));
        view.Arrange(new Rect(0, 0, 320, 240));

        // Assert
        Assert.AreEqual(new Size(320, 240), view.DesiredSize);
        Assert.AreEqual(new Rect(0, 0, 320, 240), view.Bounds);
        Assert.AreEqual(320, view.PixelWidth);
        Assert.AreEqual(240, view.PixelHeight);
    }

    /// <summary>
    /// 測試無限可用尺寸下 Measure 應回傳 (0, 0)。
    /// </summary>
    [TestMethod]
    public void Given_InfiniteAvailableSize_When_Measure_Then_ReturnsZeroSize()
    {
        // Arrange
        using var view = new MorionAvaloniaView();

        // Act
        view.Measure(Size.Infinity);

        // Assert
        Assert.AreEqual(new Size(0, 0), view.DesiredSize);
    }

    /// <summary>
    /// 測試 Present 完整幀與局部髒矩形更新後，CurrentBitmap 像素內容應只更新指定區域。
    /// </summary>
    [TestMethod]
    public void Given_PresentedFrame_When_PresentDirtyRect_Then_UpdatesOnlyDirtyRegion()
    {
        // Arrange
        using var view = new MorionAvaloniaView();
        byte[] baseFrame = new byte[4 * 4 * 4];
        for (int i = 0; i < baseFrame.Length; i += 4)
        {
            baseFrame[i] = 10;
            baseFrame[i + 1] = 20;
            baseFrame[i + 2] = 30;
            baseFrame[i + 3] = 255;
        }
        view.Present(baseFrame, 4, 4);
        byte[] updated = (byte[])baseFrame.Clone();
        // Modify pixel (2, 1) to red
        int targetIdx = ((1 * 4) + 2) * 4;
        updated[targetIdx] = 255;
        updated[targetIdx + 1] = 0;
        updated[targetIdx + 2] = 0;
        updated[targetIdx + 3] = 255;
        // Modify pixel (0, 0) outside dirty rect to green (should NOT be applied)
        updated[0] = 0;
        updated[1] = 255;
        updated[2] = 0;
        updated[3] = 255;

        // Act
        view.Present(updated, 4, 4, new RectI(2, 1, 1, 1));

        // Assert
        Assert.IsNotNull(view.CurrentBitmap);
        Pixmap snapshot = AvaloniaBitmapConverter.ToPixmap(view.CurrentBitmap);
        Assert.AreEqual((byte)30, snapshot.Span[0]); // (0,0) B unchanged
        Assert.AreEqual((byte)20, snapshot.Span[1]); // (0,0) G unchanged
        Assert.AreEqual((byte)10, snapshot.Span[2]); // (0,0) R unchanged
        Assert.AreEqual((byte)0, snapshot.Span[targetIdx]); // (2,1) B updated
        Assert.AreEqual((byte)0, snapshot.Span[targetIdx + 1]); // (2,1) G updated
        Assert.AreEqual((byte)255, snapshot.Span[targetIdx + 2]); // (2,1) R updated
    }

    /// <summary>
    /// 測試 Present 在傳入無效參數（null、零寬高或不足長度）時應安全忽略且不建立點陣圖。
    /// </summary>
    [TestMethod]
    public void Given_InvalidPresentArguments_When_Present_Then_NoBitmapCreated()
    {
        // Arrange
        using var view = new MorionAvaloniaView();

        // Act
        view.Present(null!, 4, 4);
        view.Present(new byte[64], 0, 4);
        view.Present(new byte[4], 4, 4);

        // Assert
        Assert.IsNull(view.CurrentBitmap);
    }

    /// <summary>
    /// 測試 PresentPixmap 在 8U（Rgba8888）、16U（Rgba16161616）與 32F（RgbaF32）格式下皆能正確呈色與建立快照。
    /// </summary>
    [TestMethod]
    public void Given_Rgba8U_When_PresentPixmap_Then_SnapshotMatches()
    {
        // Arrange
        using var view = new MorionAvaloniaView();
        byte[] rgba8 = [255, 64, 32, 255, 0, 128, 255, 255];
        var info = new PixmapInfo(2, 1, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        view.PresentPixmap(rgba8, in info);

        // Assert
        Assert.IsTrue(view.TryCaptureSnapshot(out RgbaImage? img));
        Assert.AreEqual(2, img.Width);
        Assert.AreEqual(1, img.Height);
        Assert.AreEqual((byte)255, img.RgbaPixels[0]);
        Assert.AreEqual((byte)64, img.RgbaPixels[1]);
        Assert.AreEqual((byte)32, img.RgbaPixels[2]);
        Assert.AreEqual(1L, view.FrameCount);
    }

    /// <summary>
    /// 測試 16-bit（Rgba16161616）影像透過 PresentPixmap 呈現時能正確轉換至 8-bit 預乘 BGRA 點陣圖。
    /// </summary>
    [TestMethod]
    public void Given_Rgba16U_When_PresentPixmap_Then_CurrentBitmapContainsConvertedColor()
    {
        // Arrange
        using var view = new MorionAvaloniaView();
        byte[] rgba16 = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(rgba16.AsSpan(0, 2), 65535);
        BinaryPrimitives.WriteUInt16LittleEndian(rgba16.AsSpan(2, 2), 32768);
        BinaryPrimitives.WriteUInt16LittleEndian(rgba16.AsSpan(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rgba16.AsSpan(6, 2), 65535);
        var info = new PixmapInfo(1, 1, MorionPixelFormat.Rgba16161616, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        view.PresentPixmap(rgba16, in info);

        // Assert
        Assert.IsNotNull(view.CurrentBitmap);
        Pixmap pm = AvaloniaBitmapConverter.ToPixmap(view.CurrentBitmap);
        Assert.AreEqual((byte)0, pm.Span[0]);   // B
        Assert.IsTrue(Math.Abs(pm.Span[1] - 128) <= 1); // G
        Assert.AreEqual((byte)255, pm.Span[2]); // R
        Assert.AreEqual((byte)255, pm.Span[3]); // A
    }

    /// <summary>
    /// 測試 32-bit float（RgbaF32）影像透過 PresentPixmap 呈現時能正確轉換至 8-bit 預乘 BGRA 點陣圖。
    /// </summary>
    [TestMethod]
    public void Given_Rgba32F_When_PresentPixmap_Then_CurrentBitmapContainsConvertedColor()
    {
        // Arrange
        using var view = new MorionAvaloniaView();
        byte[] rgba32f = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(rgba32f.AsSpan(0, 4), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(rgba32f.AsSpan(4, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(rgba32f.AsSpan(8, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(rgba32f.AsSpan(12, 4), 1.0f);
        var info = new PixmapInfo(1, 1, MorionPixelFormat.RgbaF32, AlphaType.Unpremultiplied, ColorSpace.Srgb);

        // Act
        view.PresentPixmap(rgba32f, in info);

        // Assert
        Assert.IsNotNull(view.CurrentBitmap);
        Pixmap pm = AvaloniaBitmapConverter.ToPixmap(view.CurrentBitmap);
        Assert.AreEqual((byte)255, pm.Span[0]); // B
        Assert.IsTrue(Math.Abs(pm.Span[1] - 128) <= 1); // G
        Assert.IsTrue(Math.Abs(pm.Span[2] - 64) <= 1);  // R
        Assert.AreEqual((byte)255, pm.Span[3]); // A
    }

    /// <summary>
    /// 測試 DisplayPixmap 遇 null 參數時應拋出 ArgumentNullException。
    /// </summary>
    [TestMethod]
    public void Given_NullPixmap_When_DisplayPixmap_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using var view = new MorionAvaloniaView();

        // Act
        Action act = () => view.DisplayPixmap(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 Dispose 後會釋放 CurrentBitmap 且重複呼叫 Dispose 與後續 Present 皆為安全無操作。
    /// </summary>
    [TestMethod]
    public void Given_PresentedView_When_Disposed_Then_ClearsBitmapAndIgnoresSubsequentPresent()
    {
        // Arrange
        var view = new MorionAvaloniaView();
        view.Present(new byte[2 * 2 * 4], 2, 2);

        // Act
        view.Dispose();
        view.Dispose();
        view.Present(new byte[2 * 2 * 4], 2, 2);

        // Assert
        Assert.IsNull(view.CurrentBitmap);
    }

    /// <summary>
    /// 測試調整 UseHardware 與 AutoReleaseSurfaceOnUnload 屬性時，能正確同步至底層控制器。
    /// </summary>
    [TestMethod]
    public void Given_NewView_When_UseHardwareChanged_Then_UpdatesController()
    {
        // Arrange
        using var view = new MorionAvaloniaView();

        // Act
        view.UseHardware = false;
        view.AutoReleaseSurfaceOnUnload = false;

        // Assert
        Assert.IsFalse(view.UseHardware);
        Assert.IsFalse(view.Controller.UseHardware);
        Assert.IsFalse(view.AutoReleaseSurfaceOnUnload);
    }

    /// <summary>
    /// 測試透過 Window 進行無頭 Render 時會觸發 PaintSurface 並產出有效點陣圖幀。
    /// </summary>
    [TestMethod]
    public void Given_HeadlessWindowWithPaintSurface_When_Rendered_Then_InvokesCallbackAndPresentsFrame()
    {
        // Arrange
        int paintCalls = 0;
        using var view = new MorionAvaloniaView();
        view.PaintSurface += canvas =>
        {
            paintCalls++;
            canvas.Clear(new Color(40, 80, 120, 255));
        };
        _activeWindow = new Window
        {
            Width = 64,
            Height = 64,
            Content = view
        };

        // Act
        _activeWindow.Show();
        view.Measure(new Size(64, 64));
        view.Arrange(new Rect(0, 0, 64, 64));
        using var target = new RenderTargetBitmap(new PixelSize(64, 64));
        target.Render(view);

        // Assert
        Assert.IsTrue(paintCalls >= 1);
        Assert.IsNotNull(view.CurrentBitmap);
        Assert.IsTrue(view.FrameCount >= 1);
    }

    /// <summary>
    /// 測試 AutoReleaseSurfaceOnUnload 為 true 時，視窗關閉卸載視覺樹後會自動釋放 CurrentBitmap。
    /// </summary>
    [TestMethod]
    public void Given_AutoReleaseEnabled_When_WindowDetachesView_Then_ReleasesCurrentBitmap()
    {
        // Arrange
        using var view = new MorionAvaloniaView { AutoReleaseSurfaceOnUnload = true };
        var window = new Window { Width = 32, Height = 32, Content = view };
        window.Show();
        view.Present(new byte[4 * 4 * 4], 4, 4);

        // Act
        window.Close();

        // Assert
        Assert.IsNull(view.CurrentBitmap);
    }

    /// <summary>
    /// 測試 AutoReleaseSurfaceOnUnload 為 false 時，視窗關閉卸載視覺樹後會保留 CurrentBitmap。
    /// </summary>
    [TestMethod]
    public void Given_AutoReleaseDisabled_When_WindowDetachesView_Then_RetainsCurrentBitmap()
    {
        // Arrange
        using var view = new MorionAvaloniaView { AutoReleaseSurfaceOnUnload = false };
        var window = new Window { Width = 32, Height = 32, Content = view };
        window.Show();
        view.Present(new byte[4 * 4 * 4], 4, 4);

        // Act
        window.Close();

        // Assert
        Assert.IsNotNull(view.CurrentBitmap);
    }

    /// <summary>
    /// 測試 DisplayPixmap 成功呈現 Pixmap，且 ResumeCanvasRendering 可結束直呈保留模式。
    /// </summary>
    [TestMethod]
    public void Given_DirectPixmapView_When_ResumeCanvasRendering_Then_ClearsDirectPixmapMode()
    {
        // Arrange
        using var view = new MorionAvaloniaView();
        var pm = Pixmap.Allocate(new PixmapInfo(2, 2, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb));
        view.DisplayPixmap(pm);

        // Act
        view.ResumeCanvasRendering();

        // Assert
        Assert.IsFalse(view.Controller.IsDirectPixmapActive);
        Assert.IsNotNull(view.CurrentBitmap);
    }

    /// <summary>
    /// 測試 InvalidateSurface 與 InvalidateLogical 會結束直呈模式並保持控制項可用。
    /// </summary>
    [TestMethod]
    public void Given_DirectPixmapView_When_InvalidateLogical_Then_ExitsDirectPixmapMode()
    {
        // Arrange
        using var view = new MorionAvaloniaView();
        view.Measure(new Size(16, 16));
        view.Arrange(new Rect(0, 0, 16, 16));
        view.DisplayPixmap(Pixmap.Allocate(new PixmapInfo(16, 16, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb)));

        // Act
        view.InvalidateLogical(new RectF(2f, 2f, 4f, 4f));

        // Assert
        Assert.IsFalse(view.Controller.IsDirectPixmapActive);
    }

    /// <summary>
    /// 測試從來源控制項透過 TryPresentLoupeFrom 實體像素與邏輯座標重載皆能放大呈現至目標視圖。
    /// </summary>
    [TestMethod]
    public void Given_SourceViewWithPixmap_When_TryPresentLoupeFromPixel_Then_PresentsMagnifiedBitmap()
    {
        // Arrange
        using var sourceView = new MorionAvaloniaView();
        using var loupeView = new MorionAvaloniaView();
        sourceView.Measure(new Size(16, 16));
        sourceView.Arrange(new Rect(0, 0, 16, 16));
        loupeView.Measure(new Size(32, 32));
        loupeView.Arrange(new Rect(0, 0, 32, 32));

        byte[] rgba = new byte[16 * 16 * 4];
        int centerIdx = ((8 * 16) + 8) * 4;
        rgba[centerIdx] = 220;
        rgba[centerIdx + 1] = 110;
        rgba[centerIdx + 2] = 55;
        rgba[centerIdx + 3] = 255;
        var info = new PixmapInfo(16, 16, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        sourceView.PresentPixmap(rgba, in info);
        var options = MorionPixelLoupeOptions.Default;

        // Act
        bool ok = loupeView.TryPresentLoupeFrom(sourceView.Controller, new PointI(8, 8), in options, out MorionLoupeSample sample);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual((byte)220, sample.CenterColor.R);
        Assert.AreEqual((byte)110, sample.CenterColor.G);
        Assert.AreEqual((byte)55, sample.CenterColor.B);
        Assert.IsNotNull(loupeView.CurrentBitmap);
        Assert.AreEqual(32, loupeView.CurrentBitmap.PixelSize.Width);
    }

    /// <summary>
    /// 測試透過 TryPresentLoupeFrom 邏輯座標重載也能成功擷取來源像素並呈現至放大視圖。
    /// </summary>
    [TestMethod]
    public void Given_SourceViewWithPixmap_When_TryPresentLoupeFromLogicalPoint_Then_ReturnsTrueAndCapturesSample()
    {
        // Arrange
        using var sourceView = new MorionAvaloniaView();
        using var loupeView = new MorionAvaloniaView();
        sourceView.Measure(new Size(16, 16));
        sourceView.Arrange(new Rect(0, 0, 16, 16));
        loupeView.Measure(new Size(32, 32));
        loupeView.Arrange(new Rect(0, 0, 32, 32));

        byte[] rgba = new byte[16 * 16 * 4];
        int centerIdx = ((8 * 16) + 8) * 4;
        rgba[centerIdx] = 15;
        rgba[centerIdx + 1] = 200;
        rgba[centerIdx + 2] = 90;
        rgba[centerIdx + 3] = 255;
        var info = new PixmapInfo(16, 16, MorionPixelFormat.Rgba8888, AlphaType.Unpremultiplied, ColorSpace.Srgb);
        sourceView.PresentPixmap(rgba, in info);
        var options = MorionPixelLoupeOptions.Default;

        // Act
        bool ok = loupeView.TryPresentLoupeFrom(sourceView.Controller, new PointF(8.5f, 8.5f), in options, out MorionLoupeSample sample);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual((byte)15, sample.CenterColor.R);
        Assert.AreEqual((byte)200, sample.CenterColor.G);
        Assert.AreEqual((byte)90, sample.CenterColor.B);
    }
}

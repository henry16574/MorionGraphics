using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>驗證 API 友善化強化：GraphicsSurface.Draw/Snapshot/ToPng/ToJpeg、FrameCanvas.Commit、雙軌 Save/Restore 與便捷重載。</summary>
[TestClass]
public sealed class CanvasErgonomicsAndStateStackTests
{
    /// <summary>驗證 GraphicsSurface.Draw 會自動提交繪圖並可由 Snapshot 取得預期像素。</summary>
    [TestMethod]
    public void Given_SoftwareSurface_When_DrawAndSnapshotCalled_Then_CommitsExpectedColor()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(32, 32);

        // Act
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Rgb(12, 34, 56));
            canvas.FillCircle(16f, 16f, 8f, Color.Rgb(255, 0, 128));
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int center = ((16 * 32) + 16) * 4;
        int corner = 0;
        Assert.AreEqual(255, snap.RgbaPixels[center]);
        Assert.AreEqual(12, snap.RgbaPixels[corner]);
    }

    /// <summary>驗證 GraphicsSurface.Draw 傳入 null 委派時拋出 ArgumentNullException（反向）。</summary>
    [TestMethod]
    public void Given_NullDrawAction_When_SurfaceDrawCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(16, 16);

        // Act
        Action act = () => surface.Draw(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 ToPngBytes 與 ToJpegBytes 皆可輸出合法影像檔頭。</summary>
    [TestMethod]
    public void Given_RenderedSurface_When_ToPngBytesCalled_Then_ProducesValidPngHeader()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(24, 24);
        surface.Draw(c => c.Clear(Color.Rgb(40, 120, 200)));

        // Act
        byte[] png = surface.ToPngBytes();

        // Assert
        Assert.IsTrue(png.Length > 24);
        Assert.AreEqual(0x89, png[0]);
        Assert.AreEqual((byte)'P', png[1]);
        Assert.AreEqual((byte)'N', png[2]);
        Assert.AreEqual((byte)'G', png[3]);
    }

    /// <summary>驗證 ToJpegBytes 可輸出有效 JPEG 位元組且可被 ImageCodec 解碼回原尺寸。</summary>
    [TestMethod]
    public void Given_RenderedSurface_When_ToJpegBytesCalled_Then_DecodesBackToSameSize()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(24, 24);
        surface.Draw(c => c.Clear(Color.Rgb(180, 90, 40)));

        // Act
        byte[] jpg = surface.ToJpegBytes(90);
        bool ok = ImageCodec.TryDecode(jpg, out RgbaImage? decoded, out _);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(24, decoded!.Width);
        Assert.AreEqual(24, decoded.Height);
    }

    /// <summary>驗證 FrameCanvas.Commit 具備冪等性，重複呼叫與離開 using 不會重複觸發提交回呼。</summary>
    [TestMethod]
    public void Given_FrameCanvasWithCallback_When_CommitCalledTwiceAndDisposed_Then_InvokesCallbackOnce()
    {
        // Arrange
        using var buffer = new CommandBuffer();
        int commitCount = 0;

        // Act
        using (var canvas = new FrameCanvas(buffer, _ => commitCount++))
        {
            canvas.Clear(Color.Black);
            canvas.Commit();
            canvas.Commit();
        }

        // Assert
        Assert.AreEqual(1, commitCount);
    }

    /// <summary>驗證經典 Save/Restore/RestoreToCount 能正確還原變換與裁切，使後續繪圖回到原始座標系。</summary>
    [TestMethod]
    public void Given_ClassicSaveRestoreCalls_When_TranslatedAndRestored_Then_DrawsAtOriginalCoordinates()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(40, 40);

        // Act
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Black);
            int depth = canvas.Save();
            canvas.Translate(20f, 20f);
            canvas.FillRect(new RectF(0f, 0f, 6f, 6f), Color.Rgb(255, 0, 0));
            canvas.RestoreToCount(depth);
            canvas.FillRect(new RectF(0f, 0f, 6f, 6f), Color.Rgb(0, 255, 0));
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        int redIdx = ((22 * 40) + 22) * 4;
        int greenIdx = ((2 * 40) + 2) * 4;
        Assert.AreEqual(255, snap.RgbaPixels[redIdx]);
        Assert.AreEqual(255, snap.RgbaPixels[greenIdx + 1]);
    }

    /// <summary>驗證 Restore 與 RAII using Scope 混用時不會雙重彈出狀態堆疊。</summary>
    [TestMethod]
    public void Given_MixedSaveRestoreAndUsingScopes_When_ScopeDisposedAfterRestore_Then_NoDoublePopOccurs()
    {
        // Arrange
        using var buffer = new CommandBuffer();
        int finalSaveCount;

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            int s = canvas.Save();
            using (canvas.Translate(10f, 0f))
            using (canvas.Opacity(0.5f))
            {
                canvas.FillRect(new RectF(0, 0, 5, 5), Color.White);
                canvas.RestoreToCount(s);
            }
            finalSaveCount = canvas.SaveCount;
        }

        // Assert
        int pushCount = 0;
        int popCount = 0;
        foreach (ref readonly DrawOp op in buffer.Ops)
        {
            if (op.Kind is DrawOpKind.PushTransform or DrawOpKind.PushOpacity) pushCount++;
            if (op.Kind is DrawOpKind.PopTransform or DrawOpKind.PopOpacity) popCount++;
        }
        Assert.AreEqual(1, finalSaveCount);
        Assert.AreEqual(pushCount, popCount);
    }

    /// <summary>驗證空堆疊呼叫 Restore 不會拋出例外且 SaveCount 維持 1（邊界）。</summary>
    [TestMethod]
    public void Given_FreshCanvas_When_RestoreCalledWithoutSave_Then_RemainsAtSaveCountOne()
    {
        // Arrange
        using var buffer = new CommandBuffer();
        int countAfter;

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.Restore();
            canvas.RestoreToCount(0);
            countAfter = canvas.SaveCount;
        }

        // Assert
        Assert.AreEqual(1, countAfter);
    }

    /// <summary>驗證 RectF.FromLtrb 與 RectI.FromLtrb 正確將左右上下轉換為原點與寬高，並夾限反向座標。</summary>
    [TestMethod]
    public void Given_LtrbCoordinates_When_FromLtrbCalled_Then_ConvertsOriginAndSizeCorrectly()
    {
        // Arrange
        float left = 10f, top = 20f, right = 50f, bottom = 70f;

        // Act
        RectF rf = RectF.FromLtrb(left, top, right, bottom);
        RectI ri = RectI.FromLtrb(5, 10, 2, 30);

        // Assert
        Assert.AreEqual(new RectF(10f, 20f, 40f, 50f), rf);
        Assert.AreEqual(new PointF(30f, 45f), rf.Center);
        Assert.AreEqual(0, ri.Width);
        Assert.AreEqual(20, ri.Height);
    }

    /// <summary>驗證 DrawLine(Paint)、DrawRoundRect(rx, ry, Paint) 與 DrawImage(img, x, y) 便捷重載皆能正確繪製。</summary>
    [TestMethod]
    public void Given_ConvenienceOverloads_When_DrawnOnSurface_Then_RendersPixelsProperly()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(64, 64);
        var stamp = new RgbaImage(4, 4, Enumerable.Repeat((byte)255, 64).ToArray(), false);

        // Act
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Black);
            canvas.DrawLine(0f, 10f, 40f, 10f, new Paint { Color = Color.Rgb(0, 255, 0), StrokeWidth = 2f });
            canvas.DrawRoundRect(new RectF(20f, 20f, 20f, 20f), 4f, 6f, new Paint { Color = Color.Rgb(0, 0, 255) });
            canvas.DrawImage(stamp, 50f, 50f);
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        Assert.AreEqual(255, snap.RgbaPixels[(((10 * 64) + 20) * 4) + 1]);
        Assert.AreEqual(255, snap.RgbaPixels[(((30 * 64) + 30) * 4) + 2]);
        Assert.AreEqual(255, snap.RgbaPixels[((52 * 64) + 52) * 4]);
    }

    /// <summary>驗證 IGraphicsDocument.DrawPage 擴充方法可自動完成頁面建立與提交。</summary>
    [TestMethod]
    public void Given_SvgDocumentWriter_When_DrawPageCalled_Then_OutputsValidSvgWithOnePage()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var svg = new SvgDocumentWriter(ms, new DocumentMetadata("Ergonomics"), leaveOpen: true);

        // Act
        svg.DrawPage(100f, 80f, c => c.FillCircle(50f, 40f, 20f, Color.Rgb(56, 189, 248)));
        svg.Close();

        // Assert
        Assert.AreEqual(1, svg.PageCount);
        Assert.IsTrue(ms.Length > 32);
    }
}

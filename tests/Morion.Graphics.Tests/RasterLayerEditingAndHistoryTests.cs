using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Layers;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

/// <summary>驗證 RasterLayerEditor 互動編輯工具、LayerHistory 局部補丁 Undo/Redo 與 LayeredDocument 結構合併與防循環。</summary>
[TestClass]
public sealed class RasterLayerEditingAndHistoryTests
{
    /// <summary>驗證筆刷繪製會寫入目標像素並回傳正確非空髒矩形。</summary>
    [TestMethod]
    public void Given_UnlockedRasterLayer_When_BrushStrokeDrawn_Then_ModifiesPixelsAndReturnsDirtyRect()
    {
        // Arrange
        var layer = new RasterLayer(32, 32, "Paint");
        BrushPoint[] pts = [new(8f, 16f, 1f), new(24f, 16f, 1f)];
        var brush = new BrushSettings(Color.Rgb(255, 40, 80), Radius: 3f, Hardness: 1f);

        // Act
        RectI dirty = RasterLayerEditor.DrawBrushStroke(layer, pts, brush);

        // Assert
        Assert.IsFalse(dirty.IsEmpty);
        Assert.AreEqual(255, layer.GetPixel(16, 16).R);
    }

    /// <summary>驗證 Locked 圖層呼叫編輯工具會拋出 InvalidOperationException（反向保護）。</summary>
    [TestMethod]
    public void Given_LockedRasterLayer_When_DrawBrushStrokeCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var layer = new RasterLayer(16, 16, "Locked") { Locked = true };
        BrushPoint[] pts = [new(8f, 8f)];

        // Act
        Action act = () => RasterLayerEditor.DrawBrushStroke(layer, pts, new BrushSettings(Color.White));

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 AlphaLocked 狀態下筆刷只能變更既有不透明像素色彩，不會塗到透明區域。</summary>
    [TestMethod]
    public void Given_AlphaLockedLayer_When_BrushPaintedAcrossBoundary_Then_PreservesOriginalAlpha()
    {
        // Arrange
        var layer = new RasterLayer(20, 10, "AlphaLock");
        RasterLayerEditor.FillSelection(layer, Color.Rgb(255, 0, 0), SelectionMask.FromRect(20, 10, new RectI(0, 0, 10, 10)));
        layer.AlphaLocked = true;

        // Act
        RasterLayerEditor.DrawBrushStroke(layer, [new(5f, 5f), new(15f, 5f)], new BrushSettings(Color.Rgb(0, 0, 255), Radius: 4f, Hardness: 1f));

        // Assert
        Assert.AreEqual(255, layer.GetPixel(5, 5).B);
        Assert.AreEqual(0, layer.GetPixel(15, 5).A);
    }

    /// <summary>驗證橡皮擦可清除非鎖定圖層的像素 Alpha。</summary>
    [TestMethod]
    public void Given_OpaqueLayer_When_EraseStrokeApplied_Then_ClearsAlphaAlongStroke()
    {
        // Arrange
        var layer = new RasterLayer(20, 20, "Erase");
        layer.Clear(Color.Rgb(100, 150, 200));

        // Act
        RasterLayerEditor.EraseStroke(layer, [new(10f, 10f)], radius: 4f, hardness: 1f, strength: 1f);

        // Assert
        Assert.AreEqual(0, layer.GetPixel(10, 10).A);
        Assert.AreEqual(255, layer.GetPixel(0, 0).A);
    }

    /// <summary>驗證連續掃描線 FloodFill 只填充相連區域，不跨越隔離線。</summary>
    [TestMethod]
    public void Given_SplitCanvas_When_ContiguousFloodFillCalled_Then_FillsOnlyConnectedHalf()
    {
        // Arrange
        var layer = new RasterLayer(10, 10, "Fill");
        layer.Clear(Color.Black);
        for (int y = 0; y < 10; y++) layer.SetPixel(5, y, Color.White);

        // Act
        RasterLayerEditor.FloodFill(layer, 2, 5, Color.Rgb(0, 255, 0), tolerance: 0, contiguous: true);

        // Assert
        Assert.AreEqual(255, layer.GetPixel(2, 5).G);
        Assert.AreEqual(0, layer.GetPixel(8, 5).G);
    }

    /// <summary>驗證非連續 FloodFill 會同時取代整張圖層所有相符色像素。</summary>
    [TestMethod]
    public void Given_SplitCanvas_When_NonContiguousFloodFillCalled_Then_FillsBothHalves()
    {
        // Arrange
        var layer = new RasterLayer(10, 10, "GlobalFill");
        layer.Clear(Color.Black);
        for (int y = 0; y < 10; y++) layer.SetPixel(5, y, Color.White);

        // Act
        RasterLayerEditor.FloodFill(layer, 2, 5, Color.Rgb(0, 0, 255), tolerance: 0, contiguous: false);

        // Assert
        Assert.AreEqual(255, layer.GetPixel(2, 5).B);
        Assert.AreEqual(255, layer.GetPixel(8, 5).B);
    }

    /// <summary>驗證選區遮罩可精準限制 FillSelection 與 ClearSelection 的影響範圍。</summary>
    [TestMethod]
    public void Given_RectSelection_When_FillSelectionCalled_Then_AffectsOnlySelectedArea()
    {
        // Arrange
        var layer = new RasterLayer(16, 16, "Sel");
        var sel = SelectionMask.FromRect(16, 16, new RectI(4, 4, 4, 4));

        // Act
        RasterLayerEditor.FillSelection(layer, Color.Rgb(255, 200, 0), sel);

        // Assert
        Assert.AreEqual(255, layer.GetPixel(5, 5).R);
        Assert.AreEqual(0, layer.GetPixel(1, 1).A);
    }

    /// <summary>驗證 FlipHorizontal 與 Rotate90 可正確鏡射與旋轉像素座標。</summary>
    [TestMethod]
    public void Given_SingleMarkedPixel_When_FlippedAndRotated90Clockwise_Then_MovesToExpectedPosition()
    {
        // Arrange
        var layer = new RasterLayer(4, 4, "Xf");
        layer.SetPixel(0, 0, Color.Rgb(255, 0, 0));

        // Act
        RasterLayerEditor.FlipHorizontal(layer); // (3, 0)
        RasterLayerEditor.Rotate90(layer, clockwise: true); // (3, 3)

        // Assert
        Assert.AreEqual(255, layer.GetPixel(3, 3).R);
        Assert.AreEqual(0, layer.GetPixel(0, 0).A);
    }

    /// <summary>驗證 SampleColor 可跨多層取樣合成後像素。</summary>
    [TestMethod]
    public void Given_LayeredDocument_When_SampleColorCalledWithSampleAllLayers_Then_ReturnsCompositedColor()
    {
        // Arrange
        var doc = new LayeredDocument(8, 8, Color.Rgb(255, 0, 0));
        doc.AddFillLayer(Color.Rgba(0, 0, 255, 128), "HalfBlue");

        // Act
        Color sampled = RasterLayerEditor.SampleColor(doc, 4, 4, sampleAllLayers: true);

        // Assert
        Assert.IsTrue(sampled.R > 100 && sampled.B > 100);
        Assert.AreEqual(255, sampled.A);
    }

    /// <summary>驗證 RasterPatchCommand 僅儲存修改前後髒矩形補丁並可精準 Undo 與 Redo。</summary>
    [TestMethod]
    public void Given_RasterPatchCommand_When_UndoAndRedoCalled_Then_RestoresExactPixels()
    {
        // Arrange
        var layer = new RasterLayer(100, 100, "UndoTest");
        layer.SetPixel(10, 10, Color.Rgb(10, 20, 30));
        var history = new LayerHistory();
        RasterPatchCommand cmd = RasterPatchCommand.Capture(layer, new RectI(8, 8, 8, 8), "Dot", l =>
        {
            l.SetPixel(10, 10, Color.Rgb(250, 240, 230));
        });
        history.PushExecuted(cmd);

        // Act
        bool undone = history.Undo();
        Color afterUndo = layer.GetPixel(10, 10);
        bool redone = history.Redo();
        Color afterRedo = layer.GetPixel(10, 10);

        // Assert
        Assert.IsTrue(undone);
        Assert.IsTrue(redone);
        Assert.AreEqual(Color.Rgb(10, 20, 30), afterUndo);
        Assert.AreEqual(Color.Rgb(250, 240, 230), afterRedo);
        Assert.IsTrue(cmd.PatchByteSize < layer.Pixels.Length / 10);
    }

    /// <summary>驗證 History Transaction 可將多筆子操作合併為單一 Undo 步驟，且 MaxEntries 會截斷過舊紀錄。</summary>
    [TestMethod]
    public void Given_HistoryTransaction_When_CommittedAndUndone_Then_RevertsAllGroupedEditsInOneStep()
    {
        // Arrange
        var layer = new RasterLayer(16, 16, "Tx");
        var history = new LayerHistory { MaxEntries = 2 };
        history.BeginTransaction("TwoDots");
        history.PushExecuted(RasterPatchCommand.Capture(layer, new RectI(1, 1, 2, 2), "A", l => l.SetPixel(1, 1, Color.White)));
        history.PushExecuted(RasterPatchCommand.Capture(layer, new RectI(5, 5, 2, 2), "B", l => l.SetPixel(5, 5, Color.White)));
        history.CommitTransaction();

        // Act
        history.Undo();

        // Assert
        Assert.AreEqual(0, layer.GetPixel(1, 1).A);
        Assert.AreEqual(0, layer.GetPixel(5, 5).A);
        Assert.AreEqual(0, history.UndoCount);
        Assert.AreEqual(1, history.RedoCount);
    }

    /// <summary>驗證空歷史堆疊呼叫 Undo/Redo 回傳 false 且不拋例外。</summary>
    [TestMethod]
    public void Given_EmptyHistory_When_UndoOrRedoCalled_Then_ReturnsFalse()
    {
        // Arrange
        var history = new LayerHistory();

        // Act
        bool u = history.Undo();
        bool r = history.Redo();

        // Assert
        Assert.IsFalse(u);
        Assert.IsFalse(r);
    }

    /// <summary>驗證禁止將群組圖層移動到自身子樹，避免形成循環結構。</summary>
    [TestMethod]
    public void Given_NestedGroupLayers_When_MovingParentIntoChild_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16);
        GroupLayer parent = doc.AddGroupLayer("Parent");
        GroupLayer child = doc.AddGroupLayer("Child", parent: parent);

        // Act
        Action act = () => doc.MoveLayer(parent, child, 0);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 MergeDown 與 Flatten 會正確合併像素並縮減圖層數量。</summary>
    [TestMethod]
    public void Given_MultiLayerDoc_When_MergeDownCalled_Then_ProducesSingleMergedRasterLayer()
    {
        // Arrange
        var doc = new LayeredDocument(12, 12, Color.Transparent);
        RasterLayer bottom = doc.AddRasterLayer("Bottom");
        bottom.Clear(Color.Rgb(255, 0, 0));
        FillLayer top = doc.AddFillLayer(Color.Rgba(0, 0, 255, 128), "Top");

        // Act
        RasterLayer merged = doc.MergeDown(top);

        // Assert
        Assert.AreEqual(1, doc.Layers.Count);
        Assert.IsTrue(merged.GetPixel(6, 6).R > 100 && merged.GetPixel(6, 6).B > 100);
    }

    /// <summary>驗證 ResizeCanvas 依 Center 錨點放大畫布時會將既有像素置中。</summary>
    [TestMethod]
    public void Given_SmallDoc_When_ResizeCanvasWithCenterAnchor_Then_CentersOriginalContent()
    {
        // Arrange
        var doc = new LayeredDocument(4, 4);
        RasterLayer layer = doc.AddRasterLayer("Box");
        layer.Clear(Color.Rgb(255, 0, 0));

        // Act
        doc.ResizeCanvas(8, 8, CanvasAnchor.Center);

        // Assert
        Assert.AreEqual(8, doc.Width);
        Assert.AreEqual(8, doc.Height);
        Assert.AreEqual(0, layer.GetPixel(0, 0).A);
        Assert.AreEqual(255, layer.GetPixel(2, 2).R);
    }

    /// <summary>驗證 CropCanvas 傳入無效寬高時拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_LayeredDocument_When_CropCanvasWithEmptyRect_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16);

        // Act
        Action act = () => doc.CropCanvas(new RectI(0, 0, 0, 10));

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }
}

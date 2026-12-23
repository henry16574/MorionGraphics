using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證原生 .mld 多圖層專案檔二進位序列化之完整 Round-trip 與毀損／惡意輸入安全防禦。</summary>
[TestClass]
public sealed class LayeredDocumentSerializationTests
{
    /// <summary>驗證涵蓋 6 種圖層類型、群組巢狀、點陣/向量遮罩、圖層樣式與調整參數之 .mld 完整 Round-trip 像素一致。</summary>
    [TestMethod]
    public void Given_ComplexLayeredDocument_When_SavedAndLoaded_Then_PreservesAllLayersAndCompositePixels()
    {
        // Arrange
        var doc = new LayeredDocument(32, 32, Color.Rgb(16, 24, 36));
        RasterLayer raster = doc.AddRasterLayer("Raster");
        RasterLayerEditor.FillSelection(raster, Color.Rgb(220, 60, 80), SelectionMask.FromRect(32, 32, new RectI(2, 2, 16, 16)));
        raster.Effects = new LayerEffects
        {
            DropShadow = new LayerDropShadowEffect(2f, 2f, 1f, 0f, Color.Rgba(0, 0, 0, 120)),
            Stroke = new LayerStrokeEffect(1f, Color.White, LayerStrokePosition.Outside)
        };

        GroupLayer grp = doc.AddGroupLayer("Grp", GroupBlendMode.Isolated);
        FillLayer fill = doc.AddFillLayer(Color.Rgb(40, 180, 240), "GradFill", grp);
        fill.Gradient = new FillGradientSpec(45f, [new(0f, Color.Rgb(0, 120, 255)), new(1f, Color.Rgb(0, 255, 200))]);
        var vp = new VectorPath();
        vp.AddCircle(16f, 16f, 10f);
        fill.Mask = new LayerMask { VectorMask = vp, Inverted = false, Density = 0.9f };

        doc.AddVectorLayer("Vec", c => c.FillCircle(20f, 20f, 6f, Color.Rgb(255, 220, 0)), grp);
        doc.AddTextLayer("Hi", new RectF(2, 2, 28, 12), new TextStyle("Segoe UI", 10f, Color.White), "Txt", grp);
        doc.AddAdjustmentLayer(LayerAdjustment.CreateLevels(0.05f, 1.1f, 0.95f, 0f, 1f), "Levels");

        RgbaImage expected = doc.Composite();
        using var ms = new MemoryStream();

        // Act
        doc.Save(ms);
        ms.Position = 0;
        LayeredDocument loaded = LayeredDocument.Load(ms);
        RgbaImage actual = loaded.Composite();

        // Assert
        Assert.AreEqual(doc.Width, loaded.Width);
        Assert.AreEqual(doc.Height, loaded.Height);
        Assert.AreEqual(doc.Layers.Count, loaded.Layers.Count);
        CollectionAssert.AreEqual(expected.RgbaPixels, actual.RgbaPixels);
    }

    /// <summary>驗證錯誤 Magic 標頭會拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_BadMagicBytes_When_LoadCalled_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] bad = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0, 4), 0x12345678u);
        using var ms = new MemoryStream(bad);

        // Act
        Action act = () => _ = LayeredDocument.Load(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證不支援之格式版本號會拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_UnsupportedVersion_When_LoadCalled_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] bad = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0, 4), LayeredDocumentSerializer.FormatMagic);
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4, 4), 99);
        using var ms = new MemoryStream(bad);

        // Act
        Action act = () => _ = LayeredDocument.Load(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證 Payload 任一位元組遭竄改造成 CRC32 不符時會拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_CorruptedPayload_When_LoadCalled_Then_ThrowsInvalidDataException()
    {
        // Arrange
        var doc = new LayeredDocument(8, 8, Color.Black);
        using var ms = new MemoryStream();
        doc.Save(ms);
        byte[] data = ms.ToArray();
        data[^1] ^= 0xFF;
        using var corrupted = new MemoryStream(data);

        // Act
        Action act = () => _ = LayeredDocument.Load(corrupted);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證截斷之串流會拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_TruncatedHeader_When_LoadCalled_Then_ThrowsInvalidDataException()
    {
        // Arrange
        using var ms = new MemoryStream([0x4D, 0x4C, 0x44, 0x31]);

        // Act
        Action act = () => _ = LayeredDocument.Load(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證超限 Payload 長度會被安全拒絕。</summary>
    [TestMethod]
    public void Given_OversizedPayloadLength_When_LoadCalled_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] bad = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0, 4), LayeredDocumentSerializer.FormatMagic);
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4, 4), LayeredDocumentSerializer.FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(8, 4), LayeredDocumentSerializer.MaxPayloadBytes + 1);
        using var ms = new MemoryStream(bad);

        // Act
        Action act = () => _ = LayeredDocument.Load(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }
}

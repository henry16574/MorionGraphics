using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware.CrossPlatform;

namespace Morion.Graphics.Tests;

public sealed partial class MacOsMetalPipelineTests
{
    #region 指令路由 Switch 全分支獨立覆蓋

    /// <summary>驗證 Clear 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_ClearOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.Clear };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 PushClip 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_PushClipOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.PushClip };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 PopClip 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_PopClipOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.PopClip };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 PushTransform 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_PushTransformOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.PushTransform };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 PopTransform 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_PopTransformOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.PopTransform };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 PushOpacity 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_PushOpacityOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.PushOpacity };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 PopOpacity 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_PopOpacityOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.PopOpacity };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 DrawImage 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_DrawImageOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawImage };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證純色 FillRect 指令路由至 GPU。</summary>
    [TestMethod]
    public void Given_SolidFillRectOp_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRect, BrushKind = BrushKind.Solid };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證非純色 Brush 之 FillRect 指令路由至 Overlay。</summary>
    [TestMethod]
    public void Given_GradientBrushFillRectOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRect, BrushKind = BrushKind.LinearGradient };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證無陰影純色 FillRoundRect 路由至 GPU。</summary>
    [TestMethod]
    public void Given_SolidFillRoundRectWithoutShadow_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRoundRect, BrushKind = BrushKind.None };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證含陰影之 FillRoundRect 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_FillRoundRectWithShadow_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRoundRect, BrushKind = BrushKind.Solid, ShadowColor = Color.Black };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 Butt/Miter 且非虛線之 StrokeRect 路由至 GPU。</summary>
    [TestMethod]
    public void Given_SolidButtMiterStrokeRect_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.StrokeRect, StrokeCap = StrokeCap.Butt, StrokeJoin = StrokeJoin.Miter };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證非 Miter 轉角之 StrokeRect 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_RoundJoinStrokeRect_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.StrokeRect, StrokeCap = StrokeCap.Butt, StrokeJoin = StrokeJoin.Round };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證非虛線 Butt 端帽 StrokeRoundRect 路由至 GPU。</summary>
    [TestMethod]
    public void Given_SolidButtStrokeRoundRect_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.StrokeRoundRect, StrokeCap = StrokeCap.Butt };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證圓形端帽 StrokeRoundRect 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_RoundCapStrokeRoundRect_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.StrokeRoundRect, StrokeCap = StrokeCap.Round };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證純色 FillEllipse 路由至 GPU。</summary>
    [TestMethod]
    public void Given_SolidFillEllipse_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillEllipse, BrushKind = BrushKind.Solid };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證虛線 StrokeEllipse 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DashedStrokeEllipse_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.StrokeEllipse, FlagA = true };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證實線 DrawLine 路由至 GPU。</summary>
    [TestMethod]
    public void Given_SolidDrawLine_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawLine, FlagA = false };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 16 色標以內之 FillLinearGradient 路由至 GPU。</summary>
    [TestMethod]
    public void Given_LinearGradientWithin16Stops_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillLinearGradient, DataLength = 16 };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證超過 16 色標之 FillLinearGradient 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_LinearGradientOver16Stops_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillLinearGradient, DataLength = 17 };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 16 色標以內之 FillRadialGradient 路由至 GPU。</summary>
    [TestMethod]
    public void Given_RadialGradientWithin16Stops_When_Routing_Then_ReturnsGpu()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRadialGradient, DataLength = 4 };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Gpu, route);
    }

    /// <summary>驗證 0 色標之 FillRadialGradient 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_RadialGradientWithZeroStops_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillRadialGradient, DataLength = 0 };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 DrawPolyline 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawPolylineOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawPolyline };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 FillPolygon 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_FillPolygonOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillPolygon };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 DrawSvgPath 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawSvgPathOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawSvgPath };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 FillGlass 路由至 Unsupported（整幀軟體回退以正確模糊背景像素）。</summary>
    [TestMethod]
    public void Given_FillGlassOp_When_Routing_Then_ReturnsUnsupported()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.FillGlass };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Unsupported, route);
    }

    /// <summary>驗證 DrawText 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawTextOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawText };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 DrawQrCode 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawQrCodeOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawQrCode };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 DrawPath 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawPathOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawPath };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 DrawTextBlob 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawTextBlobOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawTextBlob };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 DrawImageSampling 路由至 Overlay。</summary>
    [TestMethod]
    public void Given_DrawImageSamplingOp_When_Routing_Then_ReturnsOverlay()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.DrawImageSampling };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Overlay, route);
    }

    /// <summary>驗證 SaveLayer 路由至 Unsupported 觸發整幀軟體回退。</summary>
    [TestMethod]
    public void Given_SaveLayerOp_When_Routing_Then_ReturnsUnsupported()
    {
        // Arrange
        var op = new DrawOp { Kind = DrawOpKind.SaveLayer };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Unsupported, route);
    }

    /// <summary>驗證未知列舉值指令安全路由至 Unsupported。</summary>
    [TestMethod]
    public void Given_UnknownDrawOpKind_When_Routing_Then_ReturnsUnsupported()
    {
        // Arrange
        var op = new DrawOp { Kind = (DrawOpKind)255 };

        // Act
        MacOsMetalOpRoute route = MacOsMetalOpRouting.Route(in op);

        // Assert
        Assert.AreEqual(MacOsMetalOpRoute.Unsupported, route);
    }

    /// <summary>驗證旋轉變換後執行 PushClip 會觸發整幀軟體回退。</summary>
    [TestMethod]
    public void Given_RotatedTransformBeforePushClip_When_CheckingFullSoftwareFrame_Then_ReturnsTrue()
    {
        // Arrange
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = Transform2D.CreateRotationDegrees(30f) });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushClip, Bounds = new RectF(0, 0, 20, 20), IntParamA = (int)ClipOperation.Intersect });

        // Act
        bool fallback = MacOsMetalOpRouting.RequiresFullSoftwareFrame(cb);

        // Assert
        Assert.IsTrue(fallback);
    }

    /// <summary>驗證差集剪裁 PushClip 會觸發整幀軟體回退。</summary>
    [TestMethod]
    public void Given_DifferenceClipOperation_When_CheckingFullSoftwareFrame_Then_ReturnsTrue()
    {
        // Arrange
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushClip, Bounds = new RectF(0, 0, 20, 20), IntParamA = (int)ClipOperation.Difference });

        // Act
        bool fallback = MacOsMetalOpRouting.RequiresFullSoftwareFrame(cb);

        // Assert
        Assert.IsTrue(fallback);
    }

    /// <summary>驗證軸對齊縮放平移 PushClip 可保留在 Metal GPU 管線執行。</summary>
    [TestMethod]
    public void Given_AxisAlignedScaleTranslateClip_When_CheckingFullSoftwareFrame_Then_ReturnsFalse()
    {
        // Arrange
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = Transform2D.CreateTranslation(10, 5) });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushClip, Bounds = new RectF(0, 0, 20, 20), IntParamA = (int)ClipOperation.Intersect });

        // Act
        bool fallback = MacOsMetalOpRouting.RequiresFullSoftwareFrame(cb);

        // Assert
        Assert.IsFalse(fallback);
    }

    #endregion
}

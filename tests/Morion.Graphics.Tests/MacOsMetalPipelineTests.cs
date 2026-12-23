using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>
/// macOS Metal GPU 2D 與 SkSL 離屏管線完整單元測試套件：
/// 透過 <see cref="IMetalNativeBridge"/> 與 Extract-and-Override 測試接縫，
/// 覆蓋 Apple 64 位元 ABI 結構尺寸、剪裁夾限、反預乘運算、Uniform 打包、
/// arm64 Shared / x64 Managed 同步、SkSL RenderPass 正反面路徑及實機條件測試。
/// </summary>
[TestClass]
[SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Cross-platform fallback and Extract-and-Override unit tests intentionally exercise platform backends on any OS.")]
public sealed partial class MacOsMetalPipelineTests
{
    private const nint FakeDevice = 0x1001;
    private const nint FakeQueue = 0x1002;
    private const nint FakeLibrary = 0x1003;
    private const nint FakeVs = 0x1004;
    private const nint FakeFs = 0x1005;
    private const nint FakePipeline = 0x1006;
    private const nint FakeSampler = 0x1007;
    private const nint FakeTexture = 0x1008;
    private const nint FakePool = 0x1009;
    private const nint FakeCmdBuf = 0x100A;
    private const nint FakePass = 0x100B;
    private const nint FakeEncoder = 0x100C;
    private const nint FakeBlit = 0x100D;

    private const string SampleSksl = """
        uniform float4 u_color;
        uniform float u_strength;
        half4 main(float2 coord) {
            return half4(u_color.r * u_strength, u_color.g, u_color.b, 1.0);
        }
        """;

    private sealed class TestableMetalFactory(
        bool isMacOs,
        IMetalNativeBridge bridge,
        bool throwOnCreate = false) : MacOsMetalGraphicsBackendFactory
    {
        protected override bool IsMacOsPlatform() => isMacOs;

        internal override IMetalNativeBridge CreateBridge() => bridge;

        internal override IGraphicsBackend CreateBackendInstance(int width, int height, IMetalNativeBridge b)
        {
            if (throwOnCreate) throw new InvalidOperationException("Simulated Metal init failure.");
            return base.CreateBackendInstance(width, height, b);
        }
    }

    private static IMetalNativeBridge CreateHappyBridge(bool managedStorage = false, byte[]? readbackPixels = null)
    {
        long nextTex = FakeTexture;
        var b = Substitute.For<IMetalNativeBridge>();
        b.IsManagedStorage.Returns(managedStorage);
        b.TryLoadMetalLibrary().Returns(true);
        b.CreateSystemDefaultDevice().Returns(FakeDevice);
        b.NewCommandQueue(FakeDevice).Returns(FakeQueue);
        b.NewLibraryWithSource(FakeDevice, Arg.Any<string>(), out Arg.Any<string?>()).Returns(FakeLibrary);
        b.NewFunctionWithName(FakeLibrary, Arg.Any<string>()).Returns(call =>
            call.Arg<string>().EndsWith("_vs", StringComparison.Ordinal) ? FakeVs : FakeFs);
        b.NewRenderPipelineState(
            FakeDevice, Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<nuint>(), Arg.Any<bool>(), out Arg.Any<string?>())
            .Returns(FakePipeline);
        b.NewSamplerState(FakeDevice, Arg.Any<nuint>(), Arg.Any<nuint>()).Returns(FakeSampler);
        b.NewTexture2D(FakeDevice, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<nuint>(), Arg.Any<nuint>(), Arg.Any<nuint>())
            .Returns(_ => (nint)Interlocked.Increment(ref nextTex));
        b.PushAutoreleasePool().Returns(FakePool);
        b.CreateCommandBuffer(FakeQueue).Returns(FakeCmdBuf);
        b.CreateRenderPassDescriptor(Arg.Any<nint>(), Arg.Any<nuint>(), Arg.Any<nuint>(), Arg.Any<MtlClearColor>()).Returns(FakePass);
        b.CreateRenderCommandEncoder(FakeCmdBuf, FakePass).Returns(FakeEncoder);
        b.CreateBlitCommandEncoder(FakeCmdBuf).Returns(FakeBlit);
        b.GetCommandBufferStatus(FakeCmdBuf).Returns(MetalConstants.CommandBufferStatusCompleted);
        b.When(x => x.GetTextureBytes(Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<int>(), Arg.Any<nuint>(), Arg.Any<MtlRegion>()))
            .Do(call =>
            {
                if (readbackPixels is not null)
                {
                    nint dstPtr = call.ArgAt<nint>(1);
                    int dstLen = call.ArgAt<int>(2);
                    System.Runtime.InteropServices.Marshal.Copy(readbackPixels, 0, dstPtr, Math.Min(readbackPixels.Length, dstLen));
                }
            });
        return b;
    }

    private static MacOsMetalGraphicsBackend CreateBackend(IMetalNativeBridge bridge, int w = 64, int h = 64) =>
        new(w, h, bridge);

    #region ABI 結構尺寸與 Uniform / Scissor / 反預乘驗證

    /// <summary>驗證 MtlOrigin 結構大小符合 Apple 64 位元 ABI（24 bytes）。</summary>
    [TestMethod]
    public void Given_MtlOriginStruct_When_CheckingSize_Then_Equals24Bytes()
    {
        // Arrange
        int expected = 24;

        // Act
        int actual = Unsafe.SizeOf<MtlOrigin>();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 MtlSize 結構大小符合 Apple 64 位元 ABI（24 bytes）。</summary>
    [TestMethod]
    public void Given_MtlSizeStruct_When_CheckingSize_Then_Equals24Bytes()
    {
        // Arrange
        int expected = 24;

        // Act
        int actual = Unsafe.SizeOf<MtlSize>();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 MtlRegion 結構大小符合 Apple 64 位元 ABI（48 bytes）。</summary>
    [TestMethod]
    public void Given_MtlRegionStruct_When_CheckingSize_Then_Equals48Bytes()
    {
        // Arrange
        int expected = 48;

        // Act
        int actual = Unsafe.SizeOf<MtlRegion>();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 MtlViewport 結構大小符合 Apple 64 位元 ABI（48 bytes）。</summary>
    [TestMethod]
    public void Given_MtlViewportStruct_When_CheckingSize_Then_Equals48Bytes()
    {
        // Arrange
        int expected = 48;

        // Act
        int actual = Unsafe.SizeOf<MtlViewport>();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 MtlScissorRect 結構大小符合 Apple 64 位元 ABI（32 bytes）。</summary>
    [TestMethod]
    public void Given_MtlScissorRectStruct_When_CheckingSize_Then_Equals32Bytes()
    {
        // Arrange
        int expected = 32;

        // Act
        int actual = Unsafe.SizeOf<MtlScissorRect>();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 MtlClearColor 結構大小符合 Apple 64 位元 ABI（32 bytes）。</summary>
    [TestMethod]
    public void Given_MtlClearColorStruct_When_CheckingSize_Then_Equals32Bytes()
    {
        // Arrange
        int expected = 32;

        // Act
        int actual = Unsafe.SizeOf<MtlClearColor>();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 2D Vertex 與 Fragment Uniform 結構皆為 16-byte 對齊且尺寸符合 MSL 定義。</summary>
    [TestMethod]
    public void Given_Metal2DUniformStructs_When_CheckingSizes_Then_MatchMsl16ByteLayout()
    {
        // Arrange
        int expectedVertex = 32;
        int expectedFragment = 464;

        // Act
        int actualVertex = Unsafe.SizeOf<MacOsMetalShaderSource.VertexUniforms>();
        int actualFragment = Unsafe.SizeOf<MacOsMetalShaderSource.FragmentUniforms>();

        // Assert
        Assert.AreEqual(expectedVertex, actualVertex);
        Assert.AreEqual(expectedFragment, actualFragment);
    }

    /// <summary>驗證 null 剪裁矩形回傳全畫面尺寸。</summary>
    [TestMethod]
    public void Given_NullClip_When_ClampingScissorRect_Then_ReturnsFullSurface()
    {
        // Arrange
        int w = 100, h = 80;

        // Act
        MtlScissorRect rect = MacOsMetalPipeline.ClampScissorRect(null, w, h);

        // Assert
        Assert.AreEqual(new MtlScissorRect(0, 0, 100, 80), rect);
    }

    /// <summary>驗證負座標與超出邊界之剪裁矩形正確夾限並採 floor/ceil 取整。</summary>
    [TestMethod]
    public void Given_OutOfBoundsFractionalClip_When_ClampingScissorRect_Then_ClampsWithFloorAndCeil()
    {
        // Arrange
        var clip = new RectF(-5.2f, 2.7f, 120f, 10.1f);

        // Act
        MtlScissorRect rect = MacOsMetalPipeline.ClampScissorRect(clip, 100, 50);

        // Assert
        Assert.AreEqual(new MtlScissorRect(0, 2, 100, 11), rect);
    }

    /// <summary>驗證完全在畫布外之剪裁矩形會被夾限為零寬高矩形。</summary>
    [TestMethod]
    public void Given_DisjointClip_When_ClampingScissorRect_Then_ReturnsZeroSizeRect()
    {
        // Arrange
        var clip = new RectF(200f, 10f, 20f, 20f);

        // Act
        MtlScissorRect rect = MacOsMetalPipeline.ClampScissorRect(clip, 100, 50);

        // Assert
        Assert.AreEqual(0u, (uint)rect.Width);
    }

    /// <summary>驗證反預乘將半透明、全透明與不透明像素正確還原為直通 Alpha RGBA。</summary>
    [TestMethod]
    public void Given_PremultipliedPixels_When_Unpremultiplying_Then_RestoresStraightAlpha()
    {
        // Arrange
        byte[] pixels =
        [
            64, 32, 16, 128,   // 半透明
            99, 88, 77, 0,     // 全透明 RGB 歸零
            200, 100, 50, 255  // 不透明維持原值
        ];
        byte[] expected = [128, 64, 32, 128, 0, 0, 0, 0, 200, 100, 50, 255];

        // Act
        MacOsMetalPipeline.UnpremultiplyRgba(pixels);

        // Assert
        CollectionAssert.AreEqual(expected, pixels);
    }

    /// <summary>驗證 PackSkslUniforms 依序正確打包 _morion_rect、Vec4、Float 與未設定 Uniform。</summary>
    [TestMethod]
    public void Given_ShaderWithVecFloatAndMissingUniforms_When_PackingSkslUniforms_Then_MatchesMorionUniformsLayout()
    {
        // Arrange
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);
        shader.SetUniform("u_color", 0.25f, 0.5f, 0.75f, 1f);
        shader.SetUniform("u_strength", 0.6f);
        string[] order = ["u_color", "u_strength", "u_unset"];
        float[] expected = [4f, 8f, 32f, 16f, 0.25f, 0.5f, 0.75f, 1f, 0.6f, 0f, 0f, 0f, 0f, 0f, 0f, 0f];

        // Act
        float[] packed = MacOsMetalGraphicsBackend.PackSkslUniforms(shader, order, 32, 16, 4f, 8f);

        // Assert
        CollectionAssert.AreEqual(expected, packed);
    }

    #endregion

    #region 2D Metal 管線執行、Overlay、回退與生命週期

    /// <summary>驗證 GPU 原生 2D 指令提交會觸發 Metal RenderPass 並誠實回報 UsedGpu = true。</summary>
    [TestMethod]
    public void Given_Native2DOps_When_SubmittingOnMetalBackend_Then_DrawsOnGpuAndReportsUsedGpuTrue()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge(managedStorage: false);
        using var backend = CreateBackend(bridge);
        using var cb = new CommandBuffer();
        var img = new RgbaImage(4, 4, new byte[64]);
        int imgIdx = cb.RegisterImage(img);
        (int sOff, int sLen) = cb.AppendStops([new GradientStop(0f, Color.Rgb(255, 0, 0)), new GradientStop(1f, Color.Rgb(0, 0, 255))]);
        cb.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Rgb(10, 20, 30) });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillRoundRect, Bounds = new RectF(2, 2, 20, 20), CornerRadius = 4, Color = Color.Rgb(255, 0, 0), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.StrokeRoundRect, Bounds = new RectF(2, 2, 20, 20), CornerRadius = 4, StrokeWidth = 2, Color = Color.White, Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillEllipse, Bounds = new RectF(10, 10, 16, 12), Color = Color.Rgb(0, 255, 0), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.StrokeEllipse, Bounds = new RectF(10, 10, 16, 12), StrokeWidth = 1.5f, Color = Color.Rgb(255, 255, 0), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.DrawLine, Bounds = new RectF(0, 0, 30, 30), StrokeWidth = 3, StrokeCap = StrokeCap.Round, Color = Color.Rgb(0, 255, 255), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillLinearGradient, Bounds = new RectF(0, 0, 32, 32), DataOffset = sOff, DataLength = sLen, Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillRadialGradient, Bounds = new RectF(0, 0, 32, 32), ScalarA = 0.5f, ScalarB = 0.5f, ScalarC = 0.5f, DataOffset = sOff, DataLength = sLen, Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.DrawImage, ResourceIndex = imgIdx, Bounds = new RectF(0, 0, 8, 8), SecondaryBounds = new RectF(0, 0, 4, 4), FlagA = true, FlagB = true, Opacity = 1f });

        // Act
        backend.Submit(cb);

        // Assert
        Assert.IsTrue(backend.LastStats.UsedGpu);
        Assert.AreEqual("macOS.Metal.GPU", backend.BackendName);
        bridge.Received(8).DrawPrimitives(FakeEncoder, MetalConstants.PrimitiveTypeTriangleStrip, 0, 4);
        bridge.DidNotReceive().CreateBlitCommandEncoder(Arg.Any<nint>());
    }

    /// <summary>驗證 Intel x86_64 Managed 儲存模式會於 EndFrame 插入 Blit synchronizeResource 同步，且所有紋理皆使用 Managed 模式。</summary>
    [TestMethod]
    public void Given_ManagedStorageBridge_When_SubmittingFrame_Then_SynchronizesRenderTargetViaBlitEncoder()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge(managedStorage: true);
        using var backend = CreateBackend(bridge);
        using var cb = new CommandBuffer();
        var img = new RgbaImage(2, 2, new byte[16]);
        int imgIdx = cb.RegisterImage(img);
        (int tOff, int tLen) = cb.AppendChars("X");
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillRect, Bounds = new RectF(0, 0, 16, 16), Color = Color.Rgb(255, 0, 0), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.DrawImage, ResourceIndex = imgIdx, Bounds = new RectF(0, 0, 4, 4), SecondaryBounds = new RectF(0, 0, 2, 2), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.DrawText, Bounds = new RectF(0, 0, 16, 16), TextOffset = tOff, TextLength = tLen, ScalarA = 10f, Color = Color.White, Opacity = 1f });

        // Act
        backend.Submit(cb);

        // Assert
        bridge.Received(1).CreateBlitCommandEncoder(FakeCmdBuf);
        bridge.Received(1).SynchronizeResource(FakeBlit, Arg.Any<nint>());
        bridge.Received(1).EndEncoding(FakeBlit);
        bridge.DidNotReceive().NewTexture2D(
            FakeDevice, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<nuint>(), Arg.Any<nuint>(),
            Arg.Is<nuint>(m => m == MetalConstants.StorageModeShared));
        bridge.Received(4).NewTexture2D(
            FakeDevice, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<nuint>(), Arg.Any<nuint>(),
            Arg.Is<nuint>(m => m == MetalConstants.StorageModeManaged));
    }

    /// <summary>驗證僅含軟體 Overlay 指令之幀誠實回報 UsedGpu = false 且每個疊加層配置獨立暫存紋理。</summary>
    [TestMethod]
    public void Given_MultipleOverlayOpsOnly_When_SubmittingFrame_Then_ReportsUsedGpuFalseAndDrawsBothOverlays()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        using var backend = CreateBackend(bridge, 32, 32);
        using var cb = new CommandBuffer();
        (int t1Off, int t1Len) = cb.AppendChars("A");
        (int t2Off, int t2Len) = cb.AppendChars("B");
        cb.AddOp(new DrawOp { Kind = DrawOpKind.DrawText, Bounds = new RectF(2, 2, 20, 20), TextOffset = t1Off, TextLength = t1Len, ScalarA = 12f, Color = Color.White, Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.DrawText, Bounds = new RectF(10, 10, 20, 20), TextOffset = t2Off, TextLength = t2Len, ScalarA = 12f, Color = Color.White, Opacity = 1f });

        // Act
        backend.Submit(cb);

        // Assert
        Assert.IsFalse(backend.LastStats.UsedGpu);
        bridge.Received(2).DrawPrimitives(FakeEncoder, MetalConstants.PrimitiveTypeTriangleStrip, 0, 4);
    }

    /// <summary>驗證含 SaveLayer 指令之緩衝區整幀回退軟體光柵器，不啟動 Metal CommandBuffer。</summary>
    [TestMethod]
    public void Given_SaveLayerFrame_When_Submitting_Then_FallsBackToSoftwareWithoutCreatingCommandBuffer()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        using var backend = CreateBackend(bridge, 16, 16);
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Rgb(10, 20, 30) });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.SaveLayer, Bounds = new RectF(0, 0, 16, 16), Opacity = 0.5f, ResourceIndex = -1 });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.RestoreLayer });

        // Act
        backend.Submit(cb);

        // Assert
        Assert.IsFalse(backend.LastStats.UsedGpu);
        bridge.DidNotReceive().CreateCommandBuffer(Arg.Any<nint>());
    }

    /// <summary>驗證狀態堆疊（PushClip/PopClip/PushTransform/PopTransform/PushOpacity/PopOpacity）正確驅動 Metal Scissor。</summary>
    [TestMethod]
    public void Given_StateStackOps_When_Submitting_Then_UpdatesScissorAndDrawsSuccessfully()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        using var backend = CreateBackend(bridge, 64, 64);
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = Transform2D.CreateTranslation(4, 4) });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushClip, Bounds = new RectF(0, 0, 20, 20), IntParamA = (int)ClipOperation.Intersect });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PushOpacity, Opacity = 0.5f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillRect, Bounds = new RectF(0, 0, 10, 10), Color = Color.Rgb(255, 0, 0), Opacity = 1f });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PopOpacity });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PopClip });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.PopTransform });

        // Act
        backend.Submit(cb);

        // Assert
        Assert.IsTrue(backend.LastStats.UsedGpu);
        bridge.Received().SetScissorRect(FakeEncoder, new MtlScissorRect(4, 4, 20, 20));
    }

    /// <summary>驗證讀回緩衝區過小時 TryCopyRgba 回傳 false。</summary>
    [TestMethod]
    public void Given_TooSmallDestinationBuffer_When_TryCopyRgba_Then_ReturnsFalse()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        using var backend = CreateBackend(bridge, 8, 8);
        byte[] small = new byte[16];

        // Act
        bool copied = backend.TryCopyRgba(small);

        // Assert
        Assert.IsFalse(copied);
    }

    /// <summary>驗證 GPU 幀執行 EncodePng 可讀回像素並輸出合法 PNG 檔頭。</summary>
    [TestMethod]
    public void Given_GpuRenderedFrame_When_EncodePng_Then_WritesValidPngSignature()
    {
        // Arrange
        byte[] px = new byte[4 * 4 * 4];
        px[0] = 120; px[1] = 80; px[2] = 40; px[3] = 255;
        IMetalNativeBridge bridge = CreateHappyBridge(readbackPixels: px);
        using var backend = CreateBackend(bridge, 4, 4);
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Rgb(120, 80, 40) });
        backend.Submit(cb);
        var writer = new ArrayBufferWriter<byte>();
        byte[] expectedSignature = [0x89, 0x50, 0x4E, 0x47];

        // Act
        backend.EncodePng(writer);

        // Assert
        CollectionAssert.AreEqual(expectedSignature, writer.WrittenSpan[..4].ToArray());
    }

    /// <summary>驗證 Resize 會釋放舊的離屏紋理並重新配置新尺寸。</summary>
    [TestMethod]
    public void Given_InitializedBackend_When_Resizing_Then_ReallocatesRenderTargetTexture()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        using var backend = CreateBackend(bridge, 32, 32);

        // Act
        backend.Resize(128, 96);

        // Assert
        Assert.AreEqual(128, backend.Width);
        Assert.AreEqual(96, backend.Height);
        bridge.Received(1).NewTexture2D(FakeDevice, 128, 96, MetalConstants.PixelFormatRgba8Unorm, Arg.Any<nuint>(), Arg.Any<nuint>());
    }

    /// <summary>驗證 Dispose 後呼叫 Submit 拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedBackend_When_Submitting_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        var backend = CreateBackend(bridge, 16, 16);
        using var cb = new CommandBuffer();
        backend.Dispose();

        // Act
        Action act = () => backend.Submit(cb);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證重複呼叫 Dispose 具冪等性，不會重複釋放 MTLDevice 與 CommandQueue。</summary>
    [TestMethod]
    public void Given_AlreadyDisposedBackend_When_DisposingAgain_Then_ReleasesDeviceAndQueueOnlyOnce()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        var backend = CreateBackend(bridge, 16, 16);
        backend.Dispose();

        // Act
        backend.Dispose();

        // Assert
        bridge.Received(1).Release(FakeDevice);
        bridge.Received(1).Release(FakeQueue);
    }

    /// <summary>驗證 Submit 傳入 null 指令緩衝區時拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullCommandBuffer_When_Submitting_Then_ThrowsArgumentNullException()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        using var backend = CreateBackend(bridge, 16, 16);

        // Act
        Action act = () => backend.Submit(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證建構子遇到裝置建立失敗時拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_NullMetalDevice_When_ConstructingBackend_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.CreateSystemDefaultDevice().Returns(0);

        // Act
        Action act = () => _ = CreateBackend(bridge, 16, 16);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 CommandBuffer 狀態為 Error 時拋出 InvalidOperationException 且仍正常釋放 Autorelease Pool。</summary>
    [TestMethod]
    public void Given_CommandBufferErrorStatus_When_Submitting_Then_ThrowsAndPopsAutoreleasePool()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.GetCommandBufferStatus(FakeCmdBuf).Returns(MetalConstants.CommandBufferStatusError);
        using var backend = CreateBackend(bridge, 16, 16);
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillRect, Bounds = new RectF(0, 0, 8, 8), Color = Color.Rgb(255, 0, 0), Opacity = 1f });

        // Act
        Action act = () => backend.Submit(cb);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        bridge.Received(1).PopAutoreleasePool(FakePool);
    }

    #endregion

    #region SkSL RenderPass、工廠與實機測試

    /// <summary>驗證 SkSL RenderPass 成功路徑（arm64 Shared）：編譯合併 MSL、繪製 3 頂點並讀回像素。</summary>
    [TestMethod]
    public void Given_ValidSkslShaderAndSharedBridge_When_TryExecuteSkslOnBridge_Then_ReturnsTrueWithRgbaImage()
    {
        // Arrange
        byte[] px = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];
        IMetalNativeBridge bridge = CreateHappyBridge(managedStorage: false, readbackPixels: px);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);
        shader.SetUniform("u_color", 1f, 0.5f, 0.25f, 1f);
        shader.SetUniform("u_strength", 0.8f);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 2, 2, out RgbaImage? img, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNull(error);
        Assert.IsNotNull(img);
        Assert.AreEqual(255, img.RgbaPixels[0]);
        bridge.Received(1).DrawPrimitives(FakeEncoder, MetalConstants.PrimitiveTypeTriangle, 0, 3);
        bridge.DidNotReceive().CreateBlitCommandEncoder(Arg.Any<nint>());
    }

    /// <summary>驗證 SkSL RenderPass 於 x64 Managed 儲存模式會執行 Blit synchronizeResource。</summary>
    [TestMethod]
    public void Given_ValidSkslShaderAndManagedBridge_When_TryExecuteSkslOnBridge_Then_SynchronizesViaBlit()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge(managedStorage: true);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 2, 2, out _, out string? error);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNull(error);
        bridge.Received(1).SynchronizeResource(FakeBlit, Arg.Any<nint>());
    }

    /// <summary>驗證 SkSL 傳入非正整數尺寸回傳 INVALID_ARGS。</summary>
    [TestMethod]
    public void Given_ZeroWidth_When_TryExecuteSkslOnBridge_Then_ReturnsInvalidArgs()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 0, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("INVALID_ARGS", error);
    }

    /// <summary>驗證 Metal Library 無法載入時 SkSL 回傳 METAL_UNAVAILABLE。</summary>
    [TestMethod]
    public void Given_MetalLibraryUnavailable_When_TryExecuteSkslOnBridge_Then_ReturnsMetalUnavailable()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.TryLoadMetalLibrary().Returns(false);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("METAL_UNAVAILABLE", error);
    }

    /// <summary>驗證 MSL 編譯失敗時 SkSL 回傳含診斷訊息的 METAL_LIBRARY_COMPILE_FAILED。</summary>
    [TestMethod]
    public void Given_LibraryCompileFailure_When_TryExecuteSkslOnBridge_Then_ReturnsCompileErrorDetail()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.NewLibraryWithSource(FakeDevice, Arg.Any<string>(), out Arg.Any<string?>())
            .Returns(call => { call[2] = "syntax error line 9"; return 0; });
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        StringAssert.Contains(error!, "METAL_LIBRARY_COMPILE_FAILED");
    }

    /// <summary>驗證找不到頂點或片段函式時 SkSL 回傳 METAL_FUNCTION_NOT_FOUND。</summary>
    [TestMethod]
    public void Given_MissingShaderEntrypoint_When_TryExecuteSkslOnBridge_Then_ReturnsFunctionNotFound()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.NewFunctionWithName(FakeLibrary, MacOsMetalShaderSource.SkslVertexEntryPoint).Returns(0);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("METAL_FUNCTION_NOT_FOUND", error);
    }

    /// <summary>驗證 Pipeline 建立失敗時 SkSL 回傳 METAL_PIPELINE_CREATE_FAILED。</summary>
    [TestMethod]
    public void Given_PipelineCreateFailure_When_TryExecuteSkslOnBridge_Then_ReturnsPipelineError()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.NewRenderPipelineState(
            FakeDevice, Arg.Any<nint>(), Arg.Any<nint>(), Arg.Any<nuint>(), Arg.Any<bool>(), out Arg.Any<string?>())
            .Returns(call => { call[5] = "unsupported pixel format"; return 0; });
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        StringAssert.Contains(error!, "METAL_PIPELINE_CREATE_FAILED");
    }

    /// <summary>驗證離屏紋理配置失敗時 SkSL 回傳 METAL_TEXTURE_CREATE_FAILED。</summary>
    [TestMethod]
    public void Given_TextureAllocationFailure_When_TryExecuteSkslOnBridge_Then_ReturnsTextureError()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.NewTexture2D(FakeDevice, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<nuint>(), Arg.Any<nuint>(), Arg.Any<nuint>())
            .Returns(0);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("METAL_TEXTURE_CREATE_FAILED", error);
    }

    /// <summary>驗證 Metal CommandBuffer 建立失敗時 SkSL 回傳 METAL_COMMAND_BUFFER_FAILED。</summary>
    [TestMethod]
    public void Given_CommandBufferFailure_When_TryExecuteSkslOnBridge_Then_ReturnsCommandBufferError()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.CreateCommandBuffer(FakeQueue).Returns(0);
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("METAL_COMMAND_BUFFER_FAILED", error);
    }

    /// <summary>驗證原生橋接拋出例外時 SkSL 安全捕捉並回傳 METAL_EXECUTION_FAILED。</summary>
    [TestMethod]
    public void Given_BridgeThrows_When_TryExecuteSkslOnBridge_Then_ReturnsExecutionFailed()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        bridge.CreateSystemDefaultDevice().Returns(_ => throw new InvalidOperationException("boom"));
        RuntimeShader shader = RuntimeShader.CompileSksl(SampleSksl);

        // Act
        bool ok = MacOsMetalGraphicsBackend.TryExecuteSkslOnBridge(bridge, shader, 4, 4, out _, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual("METAL_EXECUTION_FAILED", error);
    }

    /// <summary>驗證工廠於非 macOS 平台回報不可用且不建立後端。</summary>
    [TestMethod]
    public void Given_NonMacOsPlatform_When_CheckingFactory_Then_ReportsUnavailable()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        var factory = new TestableMetalFactory(isMacOs: false, bridge);

        // Act
        bool ok = factory.TryCreateBackend(32, 32, out IGraphicsBackend? backend);

        // Assert
        Assert.IsFalse(factory.IsAvailable);
        Assert.IsFalse(ok);
        Assert.IsNull(backend);
    }

    /// <summary>驗證工廠於 macOS 且 Metal 裝置可用時成功建立後端。</summary>
    [TestMethod]
    public void Given_MacOsWithAvailableDevice_When_TryCreateBackend_Then_ReturnsMetalBackend()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        var factory = new TestableMetalFactory(isMacOs: true, bridge);

        // Act
        bool ok = factory.TryCreateBackend(32, 32, out IGraphicsBackend? backend);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsNotNull(backend);
        Assert.AreEqual("macOS.Metal.GPU", backend.BackendName);
        backend.Dispose();
    }

    /// <summary>驗證工廠於建立後端拋出例外時安全捕捉並回傳 false。</summary>
    [TestMethod]
    public void Given_FactoryCreateThrows_When_TryCreateBackend_Then_ReturnsFalseSafely()
    {
        // Arrange
        IMetalNativeBridge bridge = CreateHappyBridge();
        var factory = new TestableMetalFactory(isMacOs: true, bridge, throwOnCreate: true);

        // Act
        bool ok = factory.TryCreateBackend(32, 32, out IGraphicsBackend? backend);

        // Assert
        Assert.IsTrue(factory.IsAvailable);
        Assert.IsFalse(ok);
        Assert.IsNull(backend);
    }

    /// <summary>macOS 實機整合測試：驗證真實 Metal GPU 2D 管線執行（於非 macOS 主機標記為 Inconclusive）。</summary>
    [TestMethod]
    public void Given_MacOsHost_When_Rendering2DOnRealMetal_Then_ProducesGpuPixels()
    {
        // Arrange
        if (!OperatingSystem.IsMacOS())
            Assert.Inconclusive("Real Metal GPU test requires macOS hardware.");
        var factory = new MacOsMetalGraphicsBackendFactory();
        if (!factory.TryCreateBackend(32, 32, out IGraphicsBackend? backend))
            Assert.Inconclusive("No Metal device available on this macOS host.");
        using var _ = backend;
        using var cb = new CommandBuffer();
        cb.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Rgb(20, 40, 80) });
        cb.AddOp(new DrawOp { Kind = DrawOpKind.FillRoundRect, Bounds = new RectF(4, 4, 24, 24), CornerRadius = 4, Color = Color.Rgb(255, 80, 40), Opacity = 1f });
        byte[] rgba = new byte[32 * 32 * 4];

        // Act
        backend.Submit(cb);
        bool copied = backend.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(copied);
        Assert.IsTrue(backend.LastStats.UsedGpu);
        Assert.AreEqual(20, rgba[0]);
    }

    #endregion
}

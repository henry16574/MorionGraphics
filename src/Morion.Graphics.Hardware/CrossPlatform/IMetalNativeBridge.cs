using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Metal 三維紋理原點座標（對應 Apple 64 位元 ABI 之 <c>MTLOrigin</c>，24 bytes）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MtlOrigin(nuint x, nuint y, nuint z)
{
    public readonly nuint X = x;
    public readonly nuint Y = y;
    public readonly nuint Z = z;
}

/// <summary>Metal 三維尺寸（對應 Apple 64 位元 ABI 之 <c>MTLSize</c>，24 bytes）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MtlSize(nuint width, nuint height, nuint depth)
{
    public readonly nuint Width = width;
    public readonly nuint Height = height;
    public readonly nuint Depth = depth;
}

/// <summary>Metal 紋理區域（對應 Apple 64 位元 ABI 之 <c>MTLRegion</c>，48 bytes）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MtlRegion(MtlOrigin origin, MtlSize size)
{
    public readonly MtlOrigin Origin = origin;
    public readonly MtlSize Size = size;

    public static MtlRegion Make2D(nuint x, nuint y, nuint width, nuint height) =>
        new(new MtlOrigin(x, y, 0), new MtlSize(width, height, 1));
}

/// <summary>Metal 視埠（對應 Apple 64 位元 ABI 之 <c>MTLViewport</c>，48 bytes）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MtlViewport(double originX, double originY, double width, double height, double zNear, double zFar)
{
    public readonly double OriginX = originX;
    public readonly double OriginY = originY;
    public readonly double Width = width;
    public readonly double Height = height;
    public readonly double ZNear = zNear;
    public readonly double ZFar = zFar;
}

/// <summary>Metal 剪裁矩形（對應 Apple 64 位元 ABI 之 <c>MTLScissorRect</c>，32 bytes）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MtlScissorRect(nuint x, nuint y, nuint width, nuint height)
{
    public readonly nuint X = x;
    public readonly nuint Y = y;
    public readonly nuint Width = width;
    public readonly nuint Height = height;
}

/// <summary>Metal 清除顏色（對應 Apple 64 位元 ABI 之 <c>MTLClearColor</c>，32 bytes）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MtlClearColor(double red, double green, double blue, double alpha)
{
    public readonly double Red = red;
    public readonly double Green = green;
    public readonly double Blue = blue;
    public readonly double Alpha = alpha;
}

/// <summary>Metal 常用列舉常數（對齊 Apple <c>Metal.framework</c> 標頭檔）。</summary>
internal static class MetalConstants
{
    internal const nuint PixelFormatRgba8Unorm = 70;
    internal const nuint TextureUsageShaderRead = 1;
    internal const nuint TextureUsageRenderTarget = 4;
    internal const nuint StorageModeShared = 0;
    internal const nuint StorageModeManaged = 1;
    internal const nuint LoadActionLoad = 1;
    internal const nuint LoadActionClear = 2;
    internal const nuint StoreActionStore = 1;
    internal const nuint BlendFactorOne = 1;
    internal const nuint BlendFactorOneMinusSourceAlpha = 5;
    internal const nuint BlendOperationAdd = 0;
    internal const nuint SamplerFilterNearest = 0;
    internal const nuint SamplerFilterLinear = 1;
    internal const nuint SamplerAddressClampToEdge = 0;
    internal const nuint PrimitiveTypeTriangle = 3;
    internal const nuint PrimitiveTypeTriangleStrip = 4;
    internal const nuint CommandBufferStatusCompleted = 4;
    internal const nuint CommandBufferStatusError = 5;
}

/// <summary>
/// macOS Metal / Objective-C / CoreFoundation 原生呼叫抽象介面，供離屏 2D 與 SkSL 管線解耦以利跨平台完整單元測試。
/// </summary>
internal interface IMetalNativeBridge
{
    /// <summary>是否需要 Managed 儲存模式與 Blit <c>synchronizeResource:</c>（Intel x86_64 為 true，Apple Silicon arm64 為 false）。</summary>
    bool IsManagedStorage { get; }

    /// <summary>探測 <c>Metal.framework</c> 是否可載入。</summary>
    bool TryLoadMetalLibrary();

    /// <summary>呼叫 <c>MTLCreateSystemDefaultDevice()</c> 取得預設 GPU 裝置。</summary>
    nint CreateSystemDefaultDevice();

    /// <summary>推送 Objective-C Autorelease Pool。</summary>
    nint PushAutoreleasePool();

    /// <summary>彈出 Objective-C Autorelease Pool。</summary>
    void PopAutoreleasePool(nint pool);

    /// <summary>釋放持有之 Objective-C 物件（+1 retain count）。</summary>
    void Release(nint obj);

    /// <summary>建立 <c>MTLCommandQueue</c>。</summary>
    nint NewCommandQueue(nint device);

    /// <summary>編譯 MSL 原始碼並建立 <c>MTLLibrary</c>。</summary>
    nint NewLibraryWithSource(nint device, string source, out string? errorMessage);

    /// <summary>由 <c>MTLLibrary</c> 取得指定名稱之著色器函式。</summary>
    nint NewFunctionWithName(nint library, string name);

    /// <summary>建立離屏 RGBA8 <c>MTLRenderPipelineState</c>。</summary>
    nint NewRenderPipelineState(
        nint device,
        nint vertexFunction,
        nint fragmentFunction,
        nuint pixelFormat,
        bool blendingEnabled,
        out string? errorMessage);

    /// <summary>建立 <c>MTLSamplerState</c>。</summary>
    nint NewSamplerState(nint device, nuint filter, nuint addressMode);

    /// <summary>建立 2D <c>MTLTexture</c>。</summary>
    nint NewTexture2D(nint device, int width, int height, nuint pixelFormat, nuint usage, nuint storageMode);

    /// <summary>上傳直通 RGBA 位元組至 2D <c>MTLTexture</c>。</summary>
    void ReplaceTextureRegion(nint texture, MtlRegion region, nint pixelBytes, int pixelLength, nuint bytesPerRow);

    /// <summary>由 2D <c>MTLTexture</c> 讀回位元組至目的地緩衝區。</summary>
    void GetTextureBytes(nint texture, nint destinationBytes, int destinationLength, nuint bytesPerRow, MtlRegion region);

    /// <summary>從 <c>MTLCommandQueue</c> 取得新的 autoreleased <c>MTLCommandBuffer</c>。</summary>
    nint CreateCommandBuffer(nint commandQueue);

    /// <summary>建立 <c>MTLRenderPassDescriptor</c> 並設定單一 Color Attachment 0。</summary>
    nint CreateRenderPassDescriptor(nint texture, nuint loadAction, nuint storeAction, MtlClearColor clearColor);

    /// <summary>開啟 <c>MTLRenderCommandEncoder</c>。</summary>
    nint CreateRenderCommandEncoder(nint commandBuffer, nint renderPassDescriptor);

    void SetRenderPipelineState(nint encoder, nint pipelineState);
    void SetViewport(nint encoder, MtlViewport viewport);
    void SetScissorRect(nint encoder, MtlScissorRect rect);
    void SetVertexBytes(nint encoder, nint bytes, int length, nuint index);
    void SetFragmentBytes(nint encoder, nint bytes, int length, nuint index);
    void SetFragmentTexture(nint encoder, nint texture, nuint index);
    void SetFragmentSamplerState(nint encoder, nint sampler, nuint index);
    void DrawPrimitives(nint encoder, nuint primitiveType, nuint vertexStart, nuint vertexCount);
    void EndEncoding(nint encoder);

    /// <summary>開啟 <c>MTLBlitCommandEncoder</c>（供 Intel x86_64 Managed 紋理同步用）。</summary>
    nint CreateBlitCommandEncoder(nint commandBuffer);

    /// <summary>呼叫 <c>synchronizeResource:</c> 將 GPU 寫入同步至 CPU 可見記憶體。</summary>
    void SynchronizeResource(nint blitEncoder, nint resource);

    void CommitCommandBuffer(nint commandBuffer);
    void WaitUntilCompleted(nint commandBuffer);
    nuint GetCommandBufferStatus(nint commandBuffer);
}

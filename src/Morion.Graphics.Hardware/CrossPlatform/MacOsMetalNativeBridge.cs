using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// macOS Metal / Objective-C / CoreFoundation 原生 P/Invoke 橋接實作。
/// 透過強型別 <c>objc_msgSend</c> 簽章嚴格對齊 Apple 64 位元 arm64（AAPCS64，無 <c>objc_msgSend_stret</c>）
/// 與 x86_64（System V AMD64，大於 16 bytes 結構走堆疊傳遞）ABI。
/// 於 Intel x86_64 使用 <see cref="MetalConstants.StorageModeManaged"/> 並搭配 Blit 同步，
/// 於 Apple Silicon arm64 使用統一記憶體 <see cref="MetalConstants.StorageModeShared"/>。
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe partial class MacOsMetalNativeBridge : IMetalNativeBridge
{
    internal const string MetalLib = "/System/Library/Frameworks/Metal.framework/Metal";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const uint CfStringEncodingUtf8 = 0x08000100;

    internal static readonly MacOsMetalNativeBridge Instance = new();

    private readonly ConcurrentDictionary<string, nint> _selectorCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, nint> _classCache = new(StringComparer.Ordinal);

    private MacOsMetalNativeBridge()
    {
    }

    public bool IsManagedStorage => RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public bool TryLoadMetalLibrary() => NativeLibrary.TryLoad(MetalLib, out _);

    public nint CreateSystemDefaultDevice() => MTLCreateSystemDefaultDevice();

    public nint PushAutoreleasePool() => ObjcAutoreleasePoolPush();

    public void PopAutoreleasePool(nint pool)
    {
        if (pool != 0) ObjcAutoreleasePoolPop(pool);
    }

    public void Release(nint obj)
    {
        if (obj != 0) MsgSendVoid(obj, Sel("release"));
    }

    public nint NewCommandQueue(nint device) => MsgSendRet(device, Sel("newCommandQueue"));

    public nint NewLibraryWithSource(nint device, string source, out string? errorMessage)
    {
        errorMessage = null;
        nint pool = PushAutoreleasePool();
        nint nsSrc = 0;
        try
        {
            nsSrc = CFStringCreateWithCString(0, source, CfStringEncodingUtf8);
            if (nsSrc == 0)
            {
                errorMessage = "CFStringCreateWithCString failed for MSL source.";
                return 0;
            }
            nint nsErr = 0;
            nint lib = MsgSendNewLibrary(device, Sel("newLibraryWithSource:options:error:"), nsSrc, 0, &nsErr);
            if (lib == 0 && nsErr != 0) errorMessage = ReadNsErrorDescription(nsErr);
            return lib;
        }
        finally
        {
            if (nsSrc != 0) CFRelease(nsSrc);
            PopAutoreleasePool(pool);
        }
    }

    public nint NewFunctionWithName(nint library, string name)
    {
        nint nsName = CFStringCreateWithCString(0, name, CfStringEncodingUtf8);
        if (nsName == 0) return 0;
        try
        {
            return MsgSendRetObj(library, Sel("newFunctionWithName:"), nsName);
        }
        finally
        {
            CFRelease(nsName);
        }
    }

    public nint NewRenderPipelineState(
        nint device,
        nint vertexFunction,
        nint fragmentFunction,
        nuint pixelFormat,
        bool blendingEnabled,
        out string? errorMessage)
    {
        errorMessage = null;
        nint pool = PushAutoreleasePool();
        nint desc = 0;
        try
        {
            desc = MsgSendRet(MsgSendRet(Cls("MTLRenderPipelineDescriptor"), Sel("alloc")), Sel("init"));
            if (desc == 0)
            {
                errorMessage = "Failed to allocate MTLRenderPipelineDescriptor.";
                return 0;
            }
            MsgSendVoidObj(desc, Sel("setVertexFunction:"), vertexFunction);
            MsgSendVoidObj(desc, Sel("setFragmentFunction:"), fragmentFunction);
            nint attachments = MsgSendRet(desc, Sel("colorAttachments"));
            nint att0 = MsgSendRetUInt(attachments, Sel("objectAtIndexedSubscript:"), 0);
            MsgSendVoidUInt(att0, Sel("setPixelFormat:"), pixelFormat);
            MsgSendVoidByte(att0, Sel("setBlendingEnabled:"), blendingEnabled ? (byte)1 : (byte)0);
            if (blendingEnabled)
            {
                MsgSendVoidUInt(att0, Sel("setSourceRGBBlendFactor:"), MetalConstants.BlendFactorOne);
                MsgSendVoidUInt(att0, Sel("setDestinationRGBBlendFactor:"), MetalConstants.BlendFactorOneMinusSourceAlpha);
                MsgSendVoidUInt(att0, Sel("setRgbBlendOperation:"), MetalConstants.BlendOperationAdd);
                MsgSendVoidUInt(att0, Sel("setSourceAlphaBlendFactor:"), MetalConstants.BlendFactorOne);
                MsgSendVoidUInt(att0, Sel("setDestinationAlphaBlendFactor:"), MetalConstants.BlendFactorOneMinusSourceAlpha);
                MsgSendVoidUInt(att0, Sel("setAlphaBlendOperation:"), MetalConstants.BlendOperationAdd);
            }
            nint nsErr = 0;
            nint state = MsgSendNewPipelineState(device, Sel("newRenderPipelineStateWithDescriptor:error:"), desc, &nsErr);
            if (state == 0 && nsErr != 0) errorMessage = ReadNsErrorDescription(nsErr);
            return state;
        }
        finally
        {
            if (desc != 0) Release(desc);
            PopAutoreleasePool(pool);
        }
    }

    public nint NewSamplerState(nint device, nuint filter, nuint addressMode)
    {
        nint desc = MsgSendRet(MsgSendRet(Cls("MTLSamplerDescriptor"), Sel("alloc")), Sel("init"));
        if (desc == 0) return 0;
        try
        {
            MsgSendVoidUInt(desc, Sel("setMinFilter:"), filter);
            MsgSendVoidUInt(desc, Sel("setMagFilter:"), filter);
            MsgSendVoidUInt(desc, Sel("setSAddressMode:"), addressMode);
            MsgSendVoidUInt(desc, Sel("setTAddressMode:"), addressMode);
            return MsgSendRetObj(device, Sel("newSamplerStateWithDescriptor:"), desc);
        }
        finally
        {
            Release(desc);
        }
    }

    public nint NewTexture2D(nint device, int width, int height, nuint pixelFormat, nuint usage, nuint storageMode)
    {
        nint pool = PushAutoreleasePool();
        try
        {
            nint desc = MsgSendTexture2DDesc(
                Cls("MTLTextureDescriptor"),
                Sel("texture2DDescriptorWithPixelFormat:width:height:mipmapped:"),
                pixelFormat,
                (nuint)width,
                (nuint)height,
                0);
            if (desc == 0) return 0;
            MsgSendVoidUInt(desc, Sel("setUsage:"), usage);
            MsgSendVoidUInt(desc, Sel("setStorageMode:"), storageMode);
            return MsgSendRetObj(device, Sel("newTextureWithDescriptor:"), desc);
        }
        finally
        {
            PopAutoreleasePool(pool);
        }
    }

    public void ReplaceTextureRegion(nint texture, MtlRegion region, nint pixelBytes, int pixelLength, nuint bytesPerRow)
    {
        if (pixelBytes == 0 || pixelLength <= 0) return;
        MsgSendReplaceRegion(texture, Sel("replaceRegion:mipmapLevel:withBytes:bytesPerRow:"), region, 0, pixelBytes, bytesPerRow);
    }

    public void GetTextureBytes(nint texture, nint destinationBytes, int destinationLength, nuint bytesPerRow, MtlRegion region)
    {
        if (destinationBytes == 0 || destinationLength <= 0) return;
        MsgSendGetBytes(texture, Sel("getBytes:bytesPerRow:fromRegion:mipmapLevel:"), destinationBytes, bytesPerRow, region, 0);
    }

    public nint CreateCommandBuffer(nint commandQueue) => MsgSendRet(commandQueue, Sel("commandBuffer"));

    public nint CreateRenderPassDescriptor(nint texture, nuint loadAction, nuint storeAction, MtlClearColor clearColor)
    {
        nint pass = MsgSendRet(Cls("MTLRenderPassDescriptor"), Sel("renderPassDescriptor"));
        if (pass == 0) return 0;
        nint attachments = MsgSendRet(pass, Sel("colorAttachments"));
        nint att0 = MsgSendRetUInt(attachments, Sel("objectAtIndexedSubscript:"), 0);
        MsgSendVoidObj(att0, Sel("setTexture:"), texture);
        MsgSendVoidUInt(att0, Sel("setLoadAction:"), loadAction);
        MsgSendVoidUInt(att0, Sel("setStoreAction:"), storeAction);
        MsgSendVoidClearColor(att0, Sel("setClearColor:"), clearColor);
        return pass;
    }

    public nint CreateRenderCommandEncoder(nint commandBuffer, nint renderPassDescriptor) =>
        MsgSendRetObj(commandBuffer, Sel("renderCommandEncoderWithDescriptor:"), renderPassDescriptor);

    public void SetRenderPipelineState(nint encoder, nint pipelineState) =>
        MsgSendVoidObj(encoder, Sel("setRenderPipelineState:"), pipelineState);

    public void SetViewport(nint encoder, MtlViewport viewport) =>
        MsgSendVoidViewport(encoder, Sel("setViewport:"), viewport);

    public void SetScissorRect(nint encoder, MtlScissorRect rect) =>
        MsgSendVoidScissor(encoder, Sel("setScissorRect:"), rect);

    public void SetVertexBytes(nint encoder, nint bytes, int length, nuint index) =>
        MsgSendVoidBytes(encoder, Sel("setVertexBytes:length:atIndex:"), bytes, (nuint)length, index);

    public void SetFragmentBytes(nint encoder, nint bytes, int length, nuint index) =>
        MsgSendVoidBytes(encoder, Sel("setFragmentBytes:length:atIndex:"), bytes, (nuint)length, index);

    public void SetFragmentTexture(nint encoder, nint texture, nuint index) =>
        MsgSendVoidObjUInt(encoder, Sel("setFragmentTexture:atIndex:"), texture, index);

    public void SetFragmentSamplerState(nint encoder, nint sampler, nuint index) =>
        MsgSendVoidObjUInt(encoder, Sel("setFragmentSamplerState:atIndex:"), sampler, index);

    public void DrawPrimitives(nint encoder, nuint primitiveType, nuint vertexStart, nuint vertexCount) =>
        MsgSendVoidDraw(encoder, Sel("drawPrimitives:vertexStart:vertexCount:"), primitiveType, vertexStart, vertexCount);

    public void EndEncoding(nint encoder) => MsgSendVoid(encoder, Sel("endEncoding"));

    public nint CreateBlitCommandEncoder(nint commandBuffer) => MsgSendRet(commandBuffer, Sel("blitCommandEncoder"));

    public void SynchronizeResource(nint blitEncoder, nint resource) =>
        MsgSendVoidObj(blitEncoder, Sel("synchronizeResource:"), resource);

    public void CommitCommandBuffer(nint commandBuffer) => MsgSendVoid(commandBuffer, Sel("commit"));

    public void WaitUntilCompleted(nint commandBuffer) => MsgSendVoid(commandBuffer, Sel("waitUntilCompleted"));

    public nuint GetCommandBufferStatus(nint commandBuffer) => MsgSendRetUIntNoArg(commandBuffer, Sel("status"));

    private nint Sel(string name) => _selectorCache.GetOrAdd(name, static n => SelRegisterName(n));

    private nint Cls(string name) => _classCache.GetOrAdd(name, static n => ObjcGetClass(n));

    private string? ReadNsErrorDescription(nint nsError)
    {
        nint nsDesc = MsgSendRet(nsError, Sel("localizedDescription"));
        if (nsDesc == 0) return null;
        nint utf8 = MsgSendRet(nsDesc, Sel("UTF8String"));
        return utf8 == 0 ? null : Marshal.PtrToStringUTF8(utf8);
    }

    [LibraryImport(MetalLib)]
    private static partial nint MTLCreateSystemDefaultDevice();

    [LibraryImport(CoreFoundationLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint alloc, string cStr, uint encoding);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(nint cf);

    [LibraryImport(ObjCLib, EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint ObjcAutoreleasePoolPush();

    [LibraryImport(ObjCLib, EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void ObjcAutoreleasePoolPop(nint pool);

    [LibraryImport(ObjCLib, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjcGetClass(string name);

    [LibraryImport(ObjCLib, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SelRegisterName(string name);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoid(nint receiver, nint selector);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendRet(nint receiver, nint selector);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nuint MsgSendRetUIntNoArg(nint receiver, nint selector);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendRetObj(nint receiver, nint selector, nint arg0);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendRetUInt(nint receiver, nint selector, nuint arg0);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidObj(nint receiver, nint selector, nint arg0);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidUInt(nint receiver, nint selector, nuint arg0);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidByte(nint receiver, nint selector, byte arg0);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidObjUInt(nint receiver, nint selector, nint arg0, nuint arg1);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidBytes(nint receiver, nint selector, nint bytes, nuint length, nuint index);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidClearColor(nint receiver, nint selector, MtlClearColor color);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidViewport(nint receiver, nint selector, MtlViewport viewport);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidScissor(nint receiver, nint selector, MtlScissorRect rect);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendVoidDraw(nint receiver, nint selector, nuint primitiveType, nuint vertexStart, nuint vertexCount);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendNewLibrary(nint receiver, nint selector, nint source, nint options, nint* error);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendNewPipelineState(nint receiver, nint selector, nint descriptor, nint* error);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendTexture2DDesc(nint cls, nint selector, nuint pixelFormat, nuint width, nuint height, byte mipmapped);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendReplaceRegion(nint receiver, nint selector, MtlRegion region, nuint level, nint pixelBytes, nuint bytesPerRow);

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendGetBytes(nint receiver, nint selector, nint pixelBytes, nuint bytesPerRow, MtlRegion region, nuint level);
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Views.Native;

/// <summary>macOS Cocoa 原生視窗橋接介面（隔離 Objective-C Runtime 呼叫，方便跨平台單元測試注入 Mock）。</summary>
public interface IMacOsWindowNativeBridge
{
    /// <summary>建立原生 <c>NSWindow</c> 並回傳視窗指標。</summary>
    nint CreateWindow(string title, int width, int height);

    /// <summary>將 BGRA8888 像素緩衝區呈現至指定視窗。</summary>
    void PresentBgra(nint windowHandle, byte[] bgraPixels, int width, int height, int rowBytes);

    /// <summary>關閉並釋放指定 <c>NSWindow</c>。</summary>
    void DestroyWindow(nint windowHandle);

    /// <summary>移動視窗至指定螢幕座標。</summary>
    void MoveWindow(nint windowHandle, int x, int y);

    /// <summary>調整視窗內容區尺寸。</summary>
    void ResizeWindow(nint windowHandle, int width, int height);

    /// <summary>設定視窗標題文字。</summary>
    void SetWindowTitle(nint windowHandle, string title);

    /// <summary>讀取視窗屬性值。</summary>
    bool TryGetWindowProperty(nint windowHandle, NativeWindowProperty property, out double value);

    /// <summary>設定視窗屬性值。</summary>
    bool TrySetWindowProperty(nint windowHandle, NativeWindowProperty property, double value);

    /// <summary>輪詢 AppKit 事件佇列並回傳按鍵事件。</summary>
    NativeWindowKeyEvent PollKey(int delayMs);
}

/// <summary>
/// 預設 macOS Cocoa 原生視窗橋接實作（純 <see cref="LibraryImportAttribute"/> 呼叫 <c>/usr/lib/libobjc.A.dylib</c>）。
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed partial class MacOsCocoaNativeBridge : IMacOsWindowNativeBridge
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibCoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string LibFoundation = "/System/Library/Frameworks/Foundation.framework/Foundation";
    private const string LibCoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string LibAppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";
    private const string LibQuartzCore = "/System/Library/Frameworks/QuartzCore.framework/QuartzCore";
    // kCGBitmapByteOrder32Little (2 << 12 = 0x2000) | kCGImageAlphaPremultipliedFirst (2)
    private const uint CgBitmapInfoBgra32 = (2u << 12) | 2u;
    private const int CgRenderingIntentDefault = 0;
    private const nuint NsWindowStyleMaskTitled = 1u << 0;
    private const nuint NsWindowStyleMaskClosable = 1u << 1;
    private const nuint NsWindowStyleMaskMiniaturizable = 1u << 2;
    private const nuint NsWindowStyleMaskResizable = 1u << 3;
    private const nuint NsBackingStoreBuffered = 2u;
    private const nint NsFloatingWindowLevel = 3;
    private const nint NsNormalWindowLevel = 0;

    private static readonly Lock FrameworkLoadLock = new();
    private static int s_frameworksLoaded;

    internal static MacOsCocoaNativeBridge Instance { get; } = new();

    private MacOsCocoaNativeBridge()
    {
    }

    internal static void EnsureFrameworksLoaded()
    {
        if (Volatile.Read(ref s_frameworksLoaded) != 0)
        {
            return;
        }

        lock (FrameworkLoadLock)
        {
            if (s_frameworksLoaded != 0)
            {
                return;
            }

            _ = NativeLibrary.TryLoad(LibCoreFoundation, out _);
            _ = NativeLibrary.TryLoad(LibFoundation, out _);
            _ = NativeLibrary.TryLoad(LibCoreGraphics, out _);
            _ = NativeLibrary.TryLoad(LibAppKit, out _);
            _ = NativeLibrary.TryLoad(LibQuartzCore, out _);
            Volatile.Write(ref s_frameworksLoaded, 1);
        }
    }

    internal static bool CanResolveAppKitClasses()
    {
        EnsureFrameworksLoaded();
        return ObjCGetClass("NSApplication") != 0 && ObjCGetClass("NSWindow") != 0;
    }

    public nint CreateWindow(string title, int width, int height)
    {
        nint pool = ObjCAutoreleasePoolPush();
        try
        {
            EnsureApplicationInitialized();
            nint nsWindowClass = ObjCGetClass("NSWindow");
            if (nsWindowClass == 0)
            {
                throw new InvalidOperationException("Objective-C class 'NSWindow' could not be loaded.");
            }

            nint allocated = ObjCMsgSend(nsWindowClass, SelRegisterName("alloc"));
            if (allocated == 0)
            {
                throw new InvalidOperationException("Failed to allocate NSWindow instance.");
            }

            var rect = new CgRect { X = 0, Y = 0, Width = Math.Max(1, width), Height = Math.Max(1, height) };
            nuint styleMask = NsWindowStyleMaskTitled | NsWindowStyleMaskClosable | NsWindowStyleMaskMiniaturizable | NsWindowStyleMaskResizable;
            // alloc/init returns a +1 retained NSWindow that stays alive across autorelease pool pop.
            nint window = ObjCMsgSendInitWindow(
                allocated,
                SelRegisterName("initWithContentRect:styleMask:backing:defer:"),
                rect,
                styleMask,
                NsBackingStoreBuffered,
                0);
            if (window == 0)
            {
                throw new InvalidOperationException($"Failed to initialize NSWindow for '{title}'.");
            }

            SetWindowTitle(window, title);
            _ = ObjCMsgSendNint(window, SelRegisterName("makeKeyAndOrderFront:"), 0);
            return window;
        }
        finally
        {
            ObjCAutoreleasePoolPop(pool);
        }
    }

    public void PresentBgra(nint windowHandle, byte[] bgraPixels, int width, int height, int rowBytes)
    {
        if (windowHandle == 0 || bgraPixels is null || width <= 0 || height <= 0 || rowBytes <= 0)
        {
            return;
        }

        long minRowBytes = (long)width * 4L;
        long requiredBytes = (long)height * rowBytes;
        if (rowBytes < minRowBytes || requiredBytes <= 0 || requiredBytes > bgraPixels.Length)
        {
            return;
        }

        nint pool = ObjCAutoreleasePoolPush();
        try
        {
            EnsureFrameworksLoaded();
            nint contentView = ObjCMsgSend(windowHandle, SelRegisterName("contentView"));
            if (contentView == 0)
            {
                return;
            }

            _ = ObjCMsgSendNint(contentView, SelRegisterName("setWantsLayer:"), 1);
            nint layer = ObjCMsgSend(contentView, SelRegisterName("layer"));
            if (layer == 0)
            {
                _ = ObjCMsgSendNint(contentView, SelRegisterName("setNeedsDisplay:"), 1);
                return;
            }

            nint colorSpace = 0;
            nint cfData = 0;
            nint dataProvider = 0;
            nint cgImage = 0;
            try
            {
                colorSpace = CgColorSpaceCreateDeviceRgb();
                if (colorSpace == 0)
                {
                    return;
                }

                int byteCount = (int)requiredBytes;
                cfData = CfDataCreate(0, bgraPixels.AsSpan(0, byteCount), byteCount);
                if (cfData == 0)
                {
                    return;
                }

                dataProvider = CgDataProviderCreateWithCfData(cfData);
                if (dataProvider == 0)
                {
                    return;
                }

                cgImage = CgImageCreate(
                    (nuint)width,
                    (nuint)height,
                    bitsPerComponent: 8,
                    bitsPerPixel: 32,
                    bytesPerRow: (nuint)rowBytes,
                    colorSpace,
                    CgBitmapInfoBgra32,
                    dataProvider,
                    decode: 0,
                    shouldInterpolate: 0,
                    CgRenderingIntentDefault);
                if (cgImage == 0)
                {
                    return;
                }

                _ = ObjCMsgSendNint(layer, SelRegisterName("setContents:"), cgImage);
            }
            finally
            {
                if (cgImage != 0)
                {
                    CgImageRelease(cgImage);
                }
                if (dataProvider != 0)
                {
                    CgDataProviderRelease(dataProvider);
                }
                if (cfData != 0)
                {
                    CfRelease(cfData);
                }
                if (colorSpace != 0)
                {
                    CgColorSpaceRelease(colorSpace);
                }
            }
        }
        finally
        {
            ObjCAutoreleasePoolPop(pool);
        }
    }

    public void DestroyWindow(nint windowHandle)
    {
        if (windowHandle != 0)
        {
            _ = ObjCMsgSend(windowHandle, SelRegisterName("close"));
        }
    }

    public void MoveWindow(nint windowHandle, int x, int y)
    {
        if (windowHandle != 0)
        {
            var pt = new CgPoint { X = x, Y = y };
            _ = ObjCMsgSendPoint(windowHandle, SelRegisterName("setFrameOrigin:"), pt);
        }
    }

    public void ResizeWindow(nint windowHandle, int width, int height)
    {
        if (windowHandle != 0)
        {
            var size = new CgSize { Width = Math.Max(1, width), Height = Math.Max(1, height) };
            _ = ObjCMsgSendSize(windowHandle, SelRegisterName("setContentSize:"), size);
        }
    }

    public void SetWindowTitle(nint windowHandle, string title)
    {
        if (windowHandle == 0)
        {
            return;
        }
        nint pool = ObjCAutoreleasePoolPush();
        try
        {
            nint nsTitle = CreateNsString(title);
            if (nsTitle != 0)
            {
                _ = ObjCMsgSendNint(windowHandle, SelRegisterName("setTitle:"), nsTitle);
                _ = ObjCMsgSend(nsTitle, SelRegisterName("release"));
            }
        }
        finally
        {
            ObjCAutoreleasePoolPop(pool);
        }
    }

    public bool TryGetWindowProperty(nint windowHandle, NativeWindowProperty property, out double value)
    {
        value = 0;
        if (windowHandle == 0)
        {
            return false;
        }
        if (property == NativeWindowProperty.Visible)
        {
            value = ObjCMsgSend(windowHandle, SelRegisterName("isVisible")) != 0 ? 1.0 : 0.0;
            return true;
        }
        if (property == NativeWindowProperty.Topmost)
        {
            value = ObjCMsgSend(windowHandle, SelRegisterName("level")) >= NsFloatingWindowLevel ? 1.0 : 0.0;
            return true;
        }
        return false;
    }

    public bool TrySetWindowProperty(nint windowHandle, NativeWindowProperty property, double value)
    {
        if (windowHandle == 0)
        {
            return false;
        }
        switch (property)
        {
            case NativeWindowProperty.Fullscreen:
                _ = ObjCMsgSendNint(windowHandle, SelRegisterName("toggleFullScreen:"), 0);
                return true;
            case NativeWindowProperty.Topmost:
                _ = ObjCMsgSendNint(windowHandle, SelRegisterName("setLevel:"), value >= 0.5 ? NsFloatingWindowLevel : NsNormalWindowLevel);
                return true;
            case NativeWindowProperty.Visible:
                _ = value >= 0.5
                    ? ObjCMsgSendNint(windowHandle, SelRegisterName("makeKeyAndOrderFront:"), 0)
                    : ObjCMsgSendNint(windowHandle, SelRegisterName("orderOut:"), 0);
                return true;
            default:
                return false;
        }
    }

    public NativeWindowKeyEvent PollKey(int delayMs)
    {
        nint pool = ObjCAutoreleasePoolPush();
        try
        {
            EnsureFrameworksLoaded();
            nint nsAppClass = ObjCGetClass("NSApplication");
            if (nsAppClass == 0)
            {
                return NativeWindowKeyEvent.None;
            }
            nint app = ObjCMsgSend(nsAppClass, SelRegisterName("sharedApplication"));
            if (app == 0)
            {
                return NativeWindowKeyEvent.None;
            }

            long deadline = delayMs > 0 ? Environment.TickCount64 + delayMs : long.MaxValue;
            nint defaultMode = CreateNsString("kCFRunLoopDefaultMode");
            try
            {
                while (true)
                {
                    nint ev = ObjCMsgSendNextEvent(app, SelRegisterName("nextEventMatchingMask:untilDate:inMode:dequeue:"), ulong.MaxValue, 0, defaultMode, 1);
                    if (ev != 0)
                    {
                        _ = ObjCMsgSendNint(app, SelRegisterName("sendEvent:"), ev);
                        nuint type = (nuint)ObjCMsgSend(ev, SelRegisterName("type"));
                        // NSEventTypeKeyDown = 10
                        if (type == 10)
                        {
                            int keyCode = (int)ObjCMsgSend(ev, SelRegisterName("keyCode"));
                            nuint flags = (nuint)ObjCMsgSend(ev, SelRegisterName("modifierFlags"));
                            bool shift = (flags & (1u << 17)) != 0;
                            bool ctrl = (flags & (1u << 18)) != 0;
                            bool alt = (flags & (1u << 19)) != 0;
                            return new NativeWindowKeyEvent(keyCode, keyCode, HasKey: true, shift, ctrl, alt);
                        }
                    }
                    if (delayMs <= 0 || Environment.TickCount64 >= deadline)
                    {
                        return NativeWindowKeyEvent.None;
                    }
                    Thread.Sleep(1);
                }
            }
            finally
            {
                if (defaultMode != 0)
                {
                    _ = ObjCMsgSend(defaultMode, SelRegisterName("release"));
                }
            }
        }
        finally
        {
            ObjCAutoreleasePoolPop(pool);
        }
    }

    private static void EnsureApplicationInitialized()
    {
        EnsureFrameworksLoaded();
        nint nsAppClass = ObjCGetClass("NSApplication");
        if (nsAppClass == 0)
        {
            return;
        }
        nint app = ObjCMsgSend(nsAppClass, SelRegisterName("sharedApplication"));
        if (app != 0)
        {
            _ = ObjCMsgSendNint(app, SelRegisterName("setActivationPolicy:"), 0);
        }
    }

    private static nint CreateNsString(string text)
    {
        nint nsStringClass = ObjCGetClass("NSString");
        if (nsStringClass == 0)
        {
            return 0;
        }
        nint allocated = ObjCMsgSend(nsStringClass, SelRegisterName("alloc"));
        if (allocated == 0)
        {
            return 0;
        }
        return ObjCMsgSendUtf8(allocated, SelRegisterName("initWithUTF8String:"), text);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CgPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CgSize
    {
        public double Width;
        public double Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CgRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }

    [LibraryImport(LibObjC, EntryPoint = "objc_autoreleasePoolPush")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCAutoreleasePoolPush();

    [LibraryImport(LibObjC, EntryPoint = "objc_autoreleasePoolPop")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial void ObjCAutoreleasePoolPop(nint pool);

    [LibraryImport(LibObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCGetClass(string className);

    [LibraryImport(LibObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint SelRegisterName(string selectorName);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSend(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSendNint(nint receiver, nint selector, nint arg1);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSendUtf8(nint receiver, nint selector, string utf8);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSendPoint(nint receiver, nint selector, CgPoint point);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSendSize(nint receiver, nint selector, CgSize size);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSendInitWindow(
        nint receiver,
        nint selector,
        CgRect contentRect,
        nuint styleMask,
        nuint backing,
        int defer);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint ObjCMsgSendNextEvent(
        nint receiver,
        nint selector,
        ulong mask,
        nint untilDate,
        nint mode,
        int dequeue);

    [LibraryImport(LibCoreFoundation, EntryPoint = "CFDataCreate")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint CfDataCreate(nint allocator, ReadOnlySpan<byte> bytes, nint length);

    [LibraryImport(LibCoreFoundation, EntryPoint = "CFRelease")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial void CfRelease(nint cfObject);

    [LibraryImport(LibCoreGraphics, EntryPoint = "CGColorSpaceCreateDeviceRGB")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint CgColorSpaceCreateDeviceRgb();

    [LibraryImport(LibCoreGraphics, EntryPoint = "CGColorSpaceRelease")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial void CgColorSpaceRelease(nint colorSpace);

    [LibraryImport(LibCoreGraphics, EntryPoint = "CGDataProviderCreateWithCFData")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint CgDataProviderCreateWithCfData(nint data);

    [LibraryImport(LibCoreGraphics, EntryPoint = "CGDataProviderRelease")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial void CgDataProviderRelease(nint provider);

    [LibraryImport(LibCoreGraphics, EntryPoint = "CGImageCreate")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint CgImageCreate(
        nuint width,
        nuint height,
        nuint bitsPerComponent,
        nuint bitsPerPixel,
        nuint bytesPerRow,
        nint space,
        uint bitmapInfo,
        nint provider,
        nint decode,
        byte shouldInterpolate,
        int intent);

    [LibraryImport(LibCoreGraphics, EntryPoint = "CGImageRelease")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial void CgImageRelease(nint image);
}

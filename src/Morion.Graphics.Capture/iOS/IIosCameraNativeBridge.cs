using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Capture;

/// <summary>iOS AVFoundation 原生橋接介面，供跨平台單元測試透過 NSubstitute 模擬隔離。</summary>
public interface IIosCameraNativeBridge : IDisposable
{
    /// <summary>列舉目前 iOS 裝置可用之視訊擷取裝置。</summary>
    CameraDeviceInfo[] EnumerateDevices();

    /// <summary>嘗試開啟指定索引之 iOS AVFoundation 裝置。</summary>
    bool TryOpen(
        int deviceIndex,
        int desiredWidth,
        int desiredHeight,
        double desiredFps,
        out int actualWidth,
        out int actualHeight,
        out double actualFps,
        out PixelFormat nativeFormat,
        out string deviceName);

    /// <summary>嘗試將原生影格資料寫入 <paramref name="destination"/>。</summary>
    bool TryReadFrame(byte[] destination, int offset, int length, out int bytesWritten);

    /// <summary>嘗試讀取指定攝影機屬性值。</summary>
    bool TryGetProperty(CameraProperty property, out double value);

    /// <summary>嘗試設定指定攝影機屬性值。</summary>
    bool TrySetProperty(CameraProperty property, double value);

    /// <summary>關閉目前開啟之原生擷取裝置與會話。</summary>
    void Close();
}

/// <summary>
/// 零第三方相依 iOS AVFoundation Objective-C 執行期橋接實作（純 <see cref="LibraryImportAttribute"/>
/// 呼叫 <c>/usr/lib/libobjc.A.dylib</c>，NativeAOT 相容）。
/// </summary>
[SupportedOSPlatform("ios")]
internal sealed unsafe partial class IosAvFoundationNativeBridge : IIosCameraNativeBridge
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibFoundation = "/System/Library/Frameworks/Foundation.framework/Foundation";
    private const string LibAvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";
    private const string LibCoreMedia = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    private const string LibCoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";

    private static readonly Lock FrameworkLoadLock = new();
    private static int s_frameworksLoaded;
    private nint _device;
    private int _disposed;

    [LibraryImport(LibObjC, EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint ObjcAutoreleasePoolPush();

    [LibraryImport(LibObjC, EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void ObjcAutoreleasePoolPop(nint pool);

    [LibraryImport(LibObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjcGetClass(string name);

    [LibraryImport(LibObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SelRegisterName(string name);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendRetPtr(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendPtrArgRetPtr(nint receiver, nint selector, nint arg1);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendUtf8ArgRetPtr(nint receiver, nint selector, byte* utf8);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nuint MsgSendRetUInt(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendUIntArgRetPtr(nint receiver, nint selector, nuint arg1);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial byte* MsgSendRetUtf8Ptr(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial double MsgSendRetDouble(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial float MsgSendRetFloat(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendDoubleArg(nint receiver, nint selector, double arg1);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendFloatPtrArg(nint receiver, nint selector, float arg1, nint completionHandler);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint MsgSendRetInt(nint receiver, nint selector);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial void MsgSendIntArg(nint receiver, nint selector, nint arg1);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial byte MsgSendPtrArgRetByte(nint receiver, nint selector, nint* errorOut);

    /// <inheritdoc />
    public CameraDeviceInfo[] EnumerateDevices()
    {
        nint pool = ObjcAutoreleasePoolPush();
        try
        {
            nint array = QueryVideoDevicesArray();
            if (array == 0)
            {
                return [];
            }

            nuint count = MsgSendRetUInt(array, SelRegisterName("count"));
            if (count == 0)
            {
                return [];
            }

            nint selObjectAtIndex = SelRegisterName("objectAtIndex:");
            nint selLocalizedName = SelRegisterName("localizedName");
            nint selUniqueId = SelRegisterName("uniqueID");
            nint selUtf8String = SelRegisterName("UTF8String");

            var list = new CameraDeviceInfo[(int)count];
            for (nuint i = 0; i < count; i++)
            {
                nint dev = MsgSendUIntArgRetPtr(array, selObjectAtIndex, i);
                string name = ReadNsString(MsgSendRetPtr(dev, selLocalizedName), selUtf8String);
                string uid = ReadNsString(MsgSendRetPtr(dev, selUniqueId), selUtf8String);
                list[(int)i] = new CameraDeviceInfo((int)i, name, uid);
            }

            return list;
        }
        finally
        {
            ObjcAutoreleasePoolPop(pool);
        }
    }

    /// <inheritdoc />
    public bool TryOpen(
        int deviceIndex,
        int desiredWidth,
        int desiredHeight,
        double desiredFps,
        out int actualWidth,
        out int actualHeight,
        out double actualFps,
        out PixelFormat nativeFormat,
        out string deviceName)
    {
        actualWidth = 0;
        actualHeight = 0;
        actualFps = 0.0;
        nativeFormat = PixelFormat.Bgra8888;
        deviceName = string.Empty;

        Close();
        if (deviceIndex < 0)
        {
            return false;
        }

        nint pool = ObjcAutoreleasePoolPush();
        try
        {
            nint array = QueryVideoDevicesArray();
            if (array == 0)
            {
                return false;
            }

            nuint count = MsgSendRetUInt(array, SelRegisterName("count"));
            if ((nuint)deviceIndex >= count)
            {
                return false;
            }

            nint dev = MsgSendUIntArgRetPtr(array, SelRegisterName("objectAtIndex:"), (nuint)deviceIndex);
            if (dev == 0)
            {
                return false;
            }

            // Retain strictly before the autorelease pool is drained in finally.
            _ = MsgSendRetPtr(dev, SelRegisterName("retain"));
            _device = dev;
            deviceName = ReadNsString(MsgSendRetPtr(dev, SelRegisterName("localizedName")), SelRegisterName("UTF8String"));
            actualWidth = desiredWidth > 0 ? desiredWidth : 640;
            actualHeight = desiredHeight > 0 ? desiredHeight : 480;
            actualFps = double.IsFinite(desiredFps) && desiredFps > 0.0 ? desiredFps : 30.0;
            return true;
        }
        finally
        {
            ObjcAutoreleasePoolPop(pool);
        }
    }

    /// <inheritdoc />
    public bool TryReadFrame(byte[] destination, int offset, int length, out int bytesWritten)
    {
        // Live AVCaptureVideoDataOutput sample-buffer streaming on iOS requires an Objective-C
        // delegate session subclass paired with CoreMedia CMSampleBuffer / CoreVideo CVPixelBuffer locking.
        bytesWritten = 0;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetProperty(CameraProperty property, out double value)
    {
        value = 0.0;
        if (_device == 0)
        {
            return false;
        }

        nint pool = ObjcAutoreleasePoolPush();
        try
        {
            switch (property)
            {
                case CameraProperty.Zoom:
                    value = MsgSendRetDouble(_device, SelRegisterName("videoZoomFactor"));
                    return true;
                case CameraProperty.AutoFocus:
                    value = MsgSendRetInt(_device, SelRegisterName("focusMode")) == 2 ? 1.0 : 0.0;
                    return true;
                case CameraProperty.AutoExposure:
                    value = MsgSendRetInt(_device, SelRegisterName("exposureMode")) == 2 ? 1.0 : 0.0;
                    return true;
                case CameraProperty.Focus:
                    value = MsgSendRetFloat(_device, SelRegisterName("lensPosition"));
                    return true;
                case CameraProperty.Exposure:
                    value = MsgSendRetFloat(_device, SelRegisterName("exposureTargetBias"));
                    return true;
                case CameraProperty.Gain:
                    value = MsgSendRetFloat(_device, SelRegisterName("ISO"));
                    return true;
                case CameraProperty.WhiteBalance:
                    value = MsgSendRetInt(_device, SelRegisterName("whiteBalanceMode")) == 2 ? 1.0 : 0.0;
                    return true;
                default:
                    return false;
            }
        }
        finally
        {
            ObjcAutoreleasePoolPop(pool);
        }
    }

    /// <inheritdoc />
    public bool TrySetProperty(CameraProperty property, double value)
    {
        if (_device == 0 || !double.IsFinite(value))
        {
            return false;
        }

        nint pool = ObjcAutoreleasePoolPush();
        try
        {
            nint err = 0;
            if (MsgSendPtrArgRetByte(_device, SelRegisterName("lockForConfiguration:"), &err) == 0)
            {
                return false;
            }

            try
            {
                switch (property)
                {
                    case CameraProperty.Zoom:
                        MsgSendDoubleArg(_device, SelRegisterName("setVideoZoomFactor:"), Math.Max(1.0, value));
                        return true;
                    case CameraProperty.AutoFocus:
                        MsgSendIntArg(_device, SelRegisterName("setFocusMode:"), value > 0.5 ? 2 : 0);
                        return true;
                    case CameraProperty.AutoExposure:
                        MsgSendIntArg(_device, SelRegisterName("setExposureMode:"), value > 0.5 ? 2 : 0);
                        return true;
                    case CameraProperty.Focus:
                        MsgSendFloatPtrArg(_device, SelRegisterName("setFocusModeLockedWithLensPosition:completionHandler:"), Math.Clamp((float)value, 0f, 1f), 0);
                        return true;
                    case CameraProperty.Exposure:
                        MsgSendFloatPtrArg(_device, SelRegisterName("setExposureTargetBias:completionHandler:"), (float)value, 0);
                        return true;
                    case CameraProperty.WhiteBalance:
                        MsgSendIntArg(_device, SelRegisterName("setWhiteBalanceMode:"), value > 0.5 ? 2 : 0);
                        return true;
                    default:
                        return false;
                }
            }
            finally
            {
                _ = MsgSendRetPtr(_device, SelRegisterName("unlockForConfiguration"));
            }
        }
        finally
        {
            ObjcAutoreleasePoolPop(pool);
        }
    }

    /// <inheritdoc />
    public void Close()
    {
        nint dev = Interlocked.Exchange(ref _device, 0);
        if (dev != 0)
        {
            nint pool = ObjcAutoreleasePoolPush();
            try
            {
                _ = MsgSendRetPtr(dev, SelRegisterName("release"));
            }
            finally
            {
                ObjcAutoreleasePoolPop(pool);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Close();
    }

    private static void EnsureFrameworksLoaded()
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

            _ = NativeLibrary.TryLoad(LibFoundation, out _);
            _ = NativeLibrary.TryLoad(LibAvFoundation, out _);
            _ = NativeLibrary.TryLoad(LibCoreMedia, out _);
            _ = NativeLibrary.TryLoad(LibCoreVideo, out _);
            Volatile.Write(ref s_frameworksLoaded, 1);
        }
    }

    private static nint QueryVideoDevicesArray()
    {
        EnsureFrameworksLoaded();
        nint avCaptureDevice = ObjcGetClass("AVCaptureDevice");
        nint nsStringClass = ObjcGetClass("NSString");
        if (avCaptureDevice == 0 || nsStringClass == 0)
        {
            return 0;
        }

        ReadOnlySpan<byte> mediaTypeVideo = "vide\0"u8;
        fixed (byte* pMediaType = mediaTypeVideo)
        {
            nint nsVideo = MsgSendUtf8ArgRetPtr(nsStringClass, SelRegisterName("stringWithUTF8String:"), pMediaType);
            if (nsVideo == 0)
            {
                return 0;
            }

            return MsgSendPtrArgRetPtr(avCaptureDevice, SelRegisterName("devicesWithMediaType:"), nsVideo);
        }
    }

    private static string ReadNsString(nint nsString, nint selUtf8String)
    {
        if (nsString == 0)
        {
            return string.Empty;
        }

        byte* utf8 = MsgSendRetUtf8Ptr(nsString, selUtf8String);
        return utf8 is null ? string.Empty : (Marshal.PtrToStringUTF8((nint)utf8) ?? string.Empty);
    }
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Capture;

/// <summary>
/// 零第三方相依 Windows Media Foundation 與 DirectShow 控制介面 COM vtable 互操作封裝（純 <see cref="LibraryImportAttribute"/>，NativeAOT 相容）。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class MediaFoundationNativeInterop
{
    public const uint MfVersion = 0x00020070;
    public const uint MfStartupLite = 0x00000001;
    public const uint MfSourceReaderFirstVideoStream = 0xFFFFFFFC;
    public const uint CoInitMultiThreaded = 0x0;
    public const uint CoInitApartmentThreaded = 0x2;
    public const int SOk = 0;
    public const int SFalse = 1;
    public const int EPointer = unchecked((int)0x80004003);
    public const int RpcEChangedMode = unchecked((int)0x80010106);

    // Verified against Windows SDK 10.0.26100.0\um\unknwnbase.h, mfobjects.h, mfidl.h, mfreadwrite.h
    internal const int VtblQueryInterface = 0;
    internal const int VtblRelease = 2;
    internal const int VtblAttrGetUInt64 = 8;
    internal const int VtblAttrGetAllocatedString = 13;
    internal const int VtblAttrSetUInt32 = 21;
    internal const int VtblAttrSetUInt64 = 22;
    internal const int VtblAttrSetGuid = 24;
    internal const int VtblActivateObject = 33;
    internal const int VtblSampleConvertToContiguousBuffer = 41;
    internal const int VtblReaderGetCurrentMediaType = 6;
    internal const int VtblReaderSetCurrentMediaType = 7;
    internal const int VtblReaderReadSample = 9;
    internal const int VtblBufferLock = 3;
    internal const int VtblBufferUnlock = 4;

    // Verified against Windows SDK 10.0.26100.0\um\strmif.h (IAMVideoProcAmpVtbl & IAMCameraControlVtbl):
    // 0=QueryInterface, 1=AddRef, 2=Release, 3=GetRange, 4=Set, 5=Get.
    internal const int VtblControlGetRange = 3;
    internal const int VtblControlSet = 4;
    internal const int VtblControlGet = 5;

    // VideoProcAmpFlags / CameraControlFlags
    public const int ControlFlagAuto = 0x1;
    public const int ControlFlagManual = 0x2;

    // VideoProcAmpProperty (strmif.h)
    public const int VideoProcAmpBrightness = 0;
    public const int VideoProcAmpContrast = 1;
    public const int VideoProcAmpSaturation = 3;
    public const int VideoProcAmpWhiteBalance = 7;
    public const int VideoProcAmpGain = 9;

    // CameraControlProperty (strmif.h)
    public const int CameraControlZoom = 3;
    public const int CameraControlExposure = 4;
    public const int CameraControlFocus = 6;

    public static readonly Guid MfDevSourceAttrSourceType = new("c60ac5fe-252a-478f-a0ef-bc8fa5f7cad3");
    public static readonly Guid MfDevSourceAttrSourceTypeVidCap = new("8ac3587a-4ae7-42d8-99e0-0a6013eef90f");
    public static readonly Guid MfDevSourceAttrFriendlyName = new("60d0e559-52f8-4fa2-bbce-acdb34a8ec01");
    public static readonly Guid MfDevSourceAttrSymbolicLink = new("58f0aad8-22bf-4f8a-bb3d-d2c4978c6e2f");
    public static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MfMtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid MfVideoFormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    public static readonly Guid MfSourceReaderEnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    public static readonly Guid IidImfMediaSource = new("279a808d-aec7-40c8-9c6b-a6b492c78a66");
    public static readonly Guid IidIamVideoProcAmp = new("C6E13360-30AC-11d0-A18C-00A0C9118956");
    public static readonly Guid IidIamCameraControl = new("C6E13370-30AC-11d0-A18C-00A0C9118956");

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint pv);

    [LibraryImport("mfplat.dll")]
    public static partial int MFStartup(uint version, uint dwFlags);

    [LibraryImport("mfplat.dll")]
    public static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateAttributes(out nint ppMFAttributes, uint cInitialSize);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateMediaType(out nint ppMFType);

    [LibraryImport("mf.dll")]
    public static partial int MFEnumDeviceSources(nint pAttributes, out nint pppSourceActivate, out uint pcSourceActivate);

    [LibraryImport("mfreadwrite.dll")]
    public static partial int MFCreateSourceReaderFromMediaSource(nint pMediaSource, nint pAttributes, out nint ppSourceReader);

    /// <summary>確保目前執行緒已初始化 COM，並回傳是否應於收尾時配對呼叫 <see cref="CoUninitialize"/>。</summary>
    public static bool EnsureComInitialized()
    {
        int hr = CoInitializeEx(0, CoInitMultiThreaded);
        if (hr is SOk or SFalse)
        {
            return true;
        }

        if (hr == RpcEChangedMode)
        {
            int hrSta = CoInitializeEx(0, CoInitApartmentThreaded);
            return hrSta is SOk or SFalse;
        }

        return false;
    }

    public static int QueryInterface(nint ptr, in Guid riid, out nint ppv)
    {
        if (ptr == 0)
        {
            ppv = 0;
            return EPointer;
        }

        nint* vtbl = *(nint**)ptr;
        nint local = 0;
        fixed (Guid* pIid = &riid)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[VtblQueryInterface])(ptr, pIid, &local);
            ppv = local;
            return hr;
        }
    }

    public static void ComRelease(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        nint* vtbl = *(nint**)ptr;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[VtblRelease])(ptr);
    }

    public static int AttrSetGuid(nint attrs, in Guid key, in Guid value)
    {
        nint* vtbl = *(nint**)attrs;
        fixed (Guid* pKey = &key)
        fixed (Guid* pVal = &value)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)vtbl[VtblAttrSetGuid])(attrs, pKey, pVal);
        }
    }

    public static int AttrSetUInt32(nint attrs, in Guid key, uint value)
    {
        nint* vtbl = *(nint**)attrs;
        fixed (Guid* pKey = &key)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)vtbl[VtblAttrSetUInt32])(attrs, pKey, value);
        }
    }

    public static int AttrSetUInt64(nint attrs, in Guid key, ulong value)
    {
        nint* vtbl = *(nint**)attrs;
        fixed (Guid* pKey = &key)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)vtbl[VtblAttrSetUInt64])(attrs, pKey, value);
        }
    }

    public static int AttrGetUInt64(nint attrs, in Guid key, out ulong value)
    {
        nint* vtbl = *(nint**)attrs;
        ulong local = 0;
        fixed (Guid* pKey = &key)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)vtbl[VtblAttrGetUInt64])(attrs, pKey, &local);
            value = local;
            return hr;
        }
    }

    public static string AttrGetString(nint attrs, in Guid key)
    {
        nint* vtbl = *(nint**)attrs;
        nint pStr = 0;
        uint len = 0;
        fixed (Guid* pKey = &key)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, uint*, int>)vtbl[VtblAttrGetAllocatedString])(attrs, pKey, &pStr, &len);
            if (hr < 0 || pStr == 0)
            {
                return string.Empty;
            }

            try
            {
                return Marshal.PtrToStringUni(pStr, (int)len) ?? string.Empty;
            }
            finally
            {
                CoTaskMemFree(pStr);
            }
        }
    }

    public static int ActivateObject(nint activate, in Guid riid, out nint ppv)
    {
        nint* vtbl = *(nint**)activate;
        nint local = 0;
        fixed (Guid* pIid = &riid)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[VtblActivateObject])(activate, pIid, &local);
            ppv = local;
            return hr;
        }
    }

    public static int ReaderGetCurrentMediaType(nint reader, uint streamIndex, out nint mediaType)
    {
        nint* vtbl = *(nint**)reader;
        nint local = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[VtblReaderGetCurrentMediaType])(reader, streamIndex, &local);
        mediaType = local;
        return hr;
    }

    public static int ReaderSetCurrentMediaType(nint reader, uint streamIndex, nint mediaType)
    {
        nint* vtbl = *(nint**)reader;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)vtbl[VtblReaderSetCurrentMediaType])(reader, streamIndex, 0, mediaType);
    }

    public static int ReaderReadSample(nint reader, uint streamIndex, out uint streamFlags, out long timestamp, out nint sample)
    {
        nint* vtbl = *(nint**)reader;
        uint actualStream = 0;
        uint flags = 0;
        long ts = 0;
        nint localSample = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)vtbl[VtblReaderReadSample])(
            reader, streamIndex, 0u, &actualStream, &flags, &ts, &localSample);
        streamFlags = flags;
        timestamp = ts;
        sample = localSample;
        return hr;
    }

    public static int SampleConvertToContiguousBuffer(nint sample, out nint buffer)
    {
        nint* vtbl = *(nint**)sample;
        nint local = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[VtblSampleConvertToContiguousBuffer])(sample, &local);
        buffer = local;
        return hr;
    }

    public static int BufferLock(nint buffer, out nint pData, out uint maxLen, out uint curLen)
    {
        nint* vtbl = *(nint**)buffer;
        nint ptr = 0;
        uint mx = 0;
        uint cur = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, int>)vtbl[VtblBufferLock])(buffer, &ptr, &mx, &cur);
        pData = ptr;
        maxLen = mx;
        curLen = cur;
        return hr;
    }

    public static int BufferUnlock(nint buffer)
    {
        nint* vtbl = *(nint**)buffer;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[VtblBufferUnlock])(buffer);
    }

    public static int ControlGet(nint controlPtr, int property, out int value, out int flags)
    {
        nint* vtbl = *(nint**)controlPtr;
        int localVal = 0;
        int localFlags = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, int*, int*, int>)vtbl[VtblControlGet])(controlPtr, property, &localVal, &localFlags);
        value = localVal;
        flags = localFlags;
        return hr;
    }

    public static int ControlSet(nint controlPtr, int property, int value, int flags)
    {
        nint* vtbl = *(nint**)controlPtr;
        return ((delegate* unmanaged[Stdcall]<nint, int, int, int, int>)vtbl[VtblControlSet])(controlPtr, property, value, flags);
    }
}

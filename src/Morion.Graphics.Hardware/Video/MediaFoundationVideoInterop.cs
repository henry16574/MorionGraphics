using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;

namespace Morion.Graphics.Hardware.Video;

/// <summary>
/// Windows Media Foundation 原生互操作封裝（純 <c>[LibraryImport]</c> + COM vtable 函式指標，零舊式 P/Invoke、零託管委派跨邊界）。
/// 所有 COM vtable 索引均已對齊 Windows SDK <c>10.0.26100.0</c>（<c>mfobjects.h</c>、<c>mftransform.h</c>、<c>icodecapi.h</c>）。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class MediaFoundationVideoInterop
{
    public const uint MF_SDK_VERSION = 0x0002;
    public const uint MF_API_VERSION = 0x0070;
    public const uint MF_VERSION = (MF_SDK_VERSION << 16) | MF_API_VERSION;
    public const uint MFSTARTUP_FULL = 0;

    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_POINTER = unchecked((int)0x80004003);
    public const int MF_E_INVALIDSTREAMNUMBER = unchecked((int)0xC00D36B3);
    public const int MF_E_INVALIDMEDIATYPE = unchecked((int)0xC00D36B4);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);
    public const int MF_E_TRANSFORM_TYPE_NOT_SET = unchecked((int)0xC00D6D60);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_TRANSFORM_INPUT_REMAINING = unchecked((int)0xC00D6D62);
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);

    // MFT_ENUM_FLAG
    public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    public const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
    public const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    public const uint MFT_ENUM_FLAG_LOCALMFT = 0x00000010;
    public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;

    // MFT_MESSAGE_TYPE
    public const uint MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
    public const uint MFT_MESSAGE_COMMAND_DRAIN = 0x00000001;
    public const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const uint MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001;
    public const uint MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    public const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    // MFT_OUTPUT_STREAM_INFO flags
    public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    public const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;

    // MFT_OUTPUT_DATA_BUFFER flags
    public const uint MFT_OUTPUT_DATA_BUFFER_INCOMPLETE = 0x01000000;

    // IMFMediaEventGenerator::GetEvent flags
    public const uint MF_EVENT_FLAG_NO_WAIT = 0x00000001;

    // Media Event types (mfobjects.h)
    public const uint METransformUnknown = 600;
    public const uint METransformNeedInput = 601;
    public const uint METransformHaveOutput = 602;
    public const uint METransformDrainComplete = 603;
    public const uint METransformMarker = 604;

    // Video interlace / nominal range / transfer matrix
    public const uint MFVideoInterlace_Progressive = 2;
    public const uint MFNominalRange_0_255 = 1;
    public const uint MFNominalRange_16_235 = 2;
    public const uint MFVideoTransferMatrix_BT709 = 1;
    public const uint MFVideoTransferMatrix_BT601 = 2;

    // eAVEncCommonRateControlMode
    public const uint eAVEncCommonRateControlMode_CBR = 0;
    public const uint eAVEncCommonRateControlMode_PeakConstrainedVBR = 1;
    public const uint eAVEncCommonRateControlMode_UnconstrainedVBR = 2;
    public const uint eAVEncCommonRateControlMode_Quality = 3;
    public const uint eAVEncCommonRateControlMode_LowDelayVBR = 4;

    // VARIANT types
    public const ushort VT_BOOL = 11;
    public const ushort VT_UI4 = 19;
    public const short VARIANT_TRUE = -1;
    public const short VARIANT_FALSE = 0;

    // Interface IDs (mftransform.h, mfobjects.h, icodecapi.h)
    public static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid IID_IMFMediaEventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    public static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid IID_IMFAttributes = new("2cd2d921-c447-44a7-a13c-4adabfc247e3");

    // Categories (mfapi.h)
    public static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    public static readonly Guid MFT_CATEGORY_VIDEO_DECODER = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");

    // Media types & subtypes (mfapi.h — DEFINE_MEDIATYPE_GUID(name, FCC(...)))
    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid MFVideoFormat_NV12 = MakeVideoSubtype('N', 'V', '1', '2');
    public static readonly Guid MFVideoFormat_H264 = MakeVideoSubtype('H', '2', '6', '4');
    public static readonly Guid MFVideoFormat_HEVC = MakeVideoSubtype('H', 'E', 'V', 'C');
    public static readonly Guid MFVideoFormat_AV1 = MakeVideoSubtype('A', 'V', '0', '1');

    // Attribute GUIDs (mfapi.h, mftransform.h)
    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MF_MT_YUV_MATRIX = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    public static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    public static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    public static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    public static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    // ICodecAPI property GUIDs (codecapi.h)
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    [StructLayout(LayoutKind.Sequential)]
    public struct MftRegisterTypeInfo
    {
        public Guid MajorType;
        public Guid Subtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MftInputStreamInfo
    {
        public long MaxLatency;
        public uint Flags;
        public uint Size;
        public uint MaxLookahead;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MftOutputStreamInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MftOutputDataBuffer
    {
        public uint StreamId;
        public nint Sample;
        public uint Status;
        public nint Events;
    }

    /// <summary>與 Windows COM <c>VARIANT</c> 對齊之固定大小結構（64-bit 24 bytes / 32-bit 16 bytes）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CodecVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public ulong Data1;
        public ulong Data2;

        public static CodecVariant FromUInt32(uint value) => new() { Vt = VT_UI4, Data1 = value };
        public static CodecVariant FromBool(bool value) => new() { Vt = VT_BOOL, Data1 = unchecked((ushort)(value ? VARIANT_TRUE : VARIANT_FALSE)) };
    }

    private static readonly Lock SessionLock = new();
    private static int s_mfRefCount;

    [LibraryImport("mfplat.dll")]
    public static partial int MFStartup(uint version, uint dwFlags);

    [LibraryImport("mfplat.dll")]
    public static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    public static partial int MFTEnumEx(
        Guid guidCategory,
        uint flags,
        MftRegisterTypeInfo* pInputType,
        MftRegisterTypeInfo* pOutputType,
        out nint pppMFTActivate,
        out uint pnumMFTActivate);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateMediaType(out nint ppMFType);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateSample(out nint ppIMFSample);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateMemoryBuffer(uint cbMaxLength, out nint ppBuffer);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateAttributes(out nint ppMFAttributes, uint cInitialSize);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint pv);

    public static Guid MakeVideoSubtype(char a, char b, char c, char d)
    {
        uint fcc = (uint)(byte)a | ((uint)(byte)b << 8) | ((uint)(byte)c << 16) | ((uint)(byte)d << 24);
        return new Guid(fcc, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    }

    public static bool TryAcquireMfSession()
    {
        ComNative.EnsureComInitialized();
        lock (SessionLock)
        {
            if (s_mfRefCount > 0)
            {
                s_mfRefCount++;
                return true;
            }
            int hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
            if (hr < 0)
                return false;
            s_mfRefCount = 1;
            return true;
        }
    }

    public static void ReleaseMfSession()
    {
        lock (SessionLock)
        {
            if (s_mfRefCount <= 0)
                return;
            s_mfRefCount--;
            if (s_mfRefCount == 0)
                _ = MFShutdown();
        }
    }

    public static ulong PackTwoUInt32(uint high, uint low) => ((ulong)high << 32) | low;
    public static void UnpackTwoUInt32(ulong packed, out uint high, out uint low)
    {
        high = (uint)(packed >> 32);
        low = (uint)(packed & 0xFFFFFFFFu);
    }

    public static bool TryMapCodecSubtype(string codecFourCc, out Guid subtype)
    {
        switch (codecFourCc)
        {
            case "avc1": subtype = MFVideoFormat_H264; return true;
            case "hvc1": subtype = MFVideoFormat_HEVC; return true;
            case "av01": subtype = MFVideoFormat_AV1; return true;
            default: subtype = Guid.Empty; return false;
        }
    }

    public static List<(nint Activate, string FriendlyName)> EnumerateMfts(
        Guid category, uint flags, Guid? inputSubtype, Guid? outputSubtype)
    {
        var results = new List<(nint Activate, string FriendlyName)>();
        MftRegisterTypeInfo inInfo = default;
        MftRegisterTypeInfo outInfo = default;
        MftRegisterTypeInfo* pIn = null;
        MftRegisterTypeInfo* pOut = null;
        if (inputSubtype.HasValue)
        {
            inInfo = new MftRegisterTypeInfo { MajorType = MFMediaType_Video, Subtype = inputSubtype.Value };
            pIn = &inInfo;
        }
        if (outputSubtype.HasValue)
        {
            outInfo = new MftRegisterTypeInfo { MajorType = MFMediaType_Video, Subtype = outputSubtype.Value };
            pOut = &outInfo;
        }

        int hr = MFTEnumEx(category, flags, pIn, pOut, out nint ppActivates, out uint count);
        if (hr < 0 || ppActivates == 0 || count == 0)
        {
            if (ppActivates != 0) CoTaskMemFree(ppActivates);
            return results;
        }

        bool committed = false;
        nint* arr = (nint*)ppActivates;
        try
        {
            for (uint i = 0; i < count; i++)
            {
                nint activate = arr[i];
                if (activate == 0) continue;
                string name = AttributesGetString(activate, MFT_FRIENDLY_NAME_Attribute) ?? string.Empty;
                results.Add((activate, name));
            }
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                for (uint i = 0; i < count; i++)
                {
                    if (arr[i] != 0)
                        ComNative.ComRelease(arr[i]);
                }
                results.Clear();
            }
            CoTaskMemFree(ppActivates);
        }
        return results;
    }

    // --- IMFAttributes vtable (slots 7, 8, 10, 11, 12, 14, 15, 21, 22, 24, 26) ---
    public static int AttributesGetUInt32(nint obj, in Guid key, out uint value)
    {
        value = 0;
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
        fixed (uint* pVal = &value)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)vtbl[7])(obj, pKey, pVal);
    }

    public static int AttributesGetUInt64(nint obj, in Guid key, out ulong value)
    {
        value = 0;
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
        fixed (ulong* pVal = &value)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)vtbl[8])(obj, pKey, pVal);
    }

    public static int AttributesGetGuid(nint obj, in Guid key, out Guid value)
    {
        value = Guid.Empty;
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
        fixed (Guid* pVal = &value)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)vtbl[10])(obj, pKey, pVal);
    }

    public static string? AttributesGetString(nint obj, in Guid key)
    {
        if (obj == 0) return null;
        nint* vtbl = *(nint**)obj;
        uint len = 0;
        fixed (Guid* pKey = &key)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)vtbl[11])(obj, pKey, &len);
            if (hr < 0 || len == 0 || len > 1024) return null;
            char* buf = stackalloc char[(int)len + 1];
            uint actual = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, char*, uint, uint*, int>)vtbl[12])(obj, pKey, buf, len + 1, &actual);
            return hr >= 0 ? new string(buf, 0, (int)Math.Min(actual, len)) : null;
        }
    }

    public static byte[]? AttributesGetBlob(nint obj, in Guid key)
    {
        if (obj == 0) return null;
        nint* vtbl = *(nint**)obj;
        uint size = 0;
        fixed (Guid* pKey = &key)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)vtbl[14])(obj, pKey, &size);
            if (hr < 0 || size == 0 || size > 64 * 1024) return null;
            byte[] data = new byte[size];
            uint actual = 0;
            fixed (byte* pData = data)
                hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, uint*, int>)vtbl[15])(obj, pKey, pData, size, &actual);
            if (hr < 0) return null;
            if (actual < size) Array.Resize(ref data, (int)actual);
            return data;
        }
    }

    public static int AttributesSetUInt32(nint obj, in Guid key, uint value)
    {
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)vtbl[21])(obj, pKey, value);
    }

    public static int AttributesSetUInt64(nint obj, in Guid key, ulong value)
    {
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)vtbl[22])(obj, pKey, value);
    }

    public static int AttributesSetGuid(nint obj, in Guid key, in Guid value)
    {
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
        fixed (Guid* pVal = &value)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)vtbl[24])(obj, pKey, pVal);
    }

    public static int AttributesSetBlob(nint obj, in Guid key, ReadOnlySpan<byte> blob)
    {
        if (obj == 0) return E_POINTER;
        nint* vtbl = *(nint**)obj;
        fixed (Guid* pKey = &key)
        fixed (byte* pBlob = blob)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, int>)vtbl[26])(obj, pKey, pBlob, (uint)blob.Length);
    }

    // --- IMFActivate vtable (slots 33, 34) ---
    public static int ActivateObject(nint activate, in Guid iid, out nint ppv)
    {
        ppv = 0;
        if (activate == 0) return E_POINTER;
        nint* vtbl = *(nint**)activate;
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &ppv)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[33])(activate, pIid, pOut);
    }

    public static int ShutdownActivateObject(nint activate)
    {
        if (activate == 0) return E_POINTER;
        nint* vtbl = *(nint**)activate;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[34])(activate);
    }

    // --- IMFMediaBuffer vtable (slots 3..7) ---
    public static int BufferLock(nint buffer, out byte* ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength)
    {
        ppbBuffer = null;
        pcbMaxLength = 0;
        pcbCurrentLength = 0;
        if (buffer == 0) return E_POINTER;
        nint* vtbl = *(nint**)buffer;
        fixed (byte** pp = &ppbBuffer)
        fixed (uint* pMax = &pcbMaxLength)
        fixed (uint* pCur = &pcbCurrentLength)
            return ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)vtbl[3])(buffer, pp, pMax, pCur);
    }

    public static int BufferUnlock(nint buffer)
    {
        if (buffer == 0) return E_POINTER;
        nint* vtbl = *(nint**)buffer;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[4])(buffer);
    }

    public static int BufferGetCurrentLength(nint buffer, out uint length)
    {
        length = 0;
        if (buffer == 0) return E_POINTER;
        nint* vtbl = *(nint**)buffer;
        fixed (uint* pLen = &length)
            return ((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[5])(buffer, pLen);
    }

    public static int BufferSetCurrentLength(nint buffer, uint length)
    {
        if (buffer == 0) return E_POINTER;
        nint* vtbl = *(nint**)buffer;
        return ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[6])(buffer, length);
    }

    // --- IMFSample vtable (slots 35..45) ---
    public static int SampleGetTime(nint sample, out long hnsTime)
    {
        hnsTime = 0;
        if (sample == 0) return E_POINTER;
        nint* vtbl = *(nint**)sample;
        fixed (long* p = &hnsTime)
            return ((delegate* unmanaged[Stdcall]<nint, long*, int>)vtbl[35])(sample, p);
    }

    public static int SampleSetTime(nint sample, long hnsTime)
    {
        if (sample == 0) return E_POINTER;
        nint* vtbl = *(nint**)sample;
        return ((delegate* unmanaged[Stdcall]<nint, long, int>)vtbl[36])(sample, hnsTime);
    }

    public static int SampleSetDuration(nint sample, long hnsDuration)
    {
        if (sample == 0) return E_POINTER;
        nint* vtbl = *(nint**)sample;
        return ((delegate* unmanaged[Stdcall]<nint, long, int>)vtbl[38])(sample, hnsDuration);
    }

    public static int SampleConvertToContiguousBuffer(nint sample, out nint ppBuffer)
    {
        ppBuffer = 0;
        if (sample == 0) return E_POINTER;
        nint* vtbl = *(nint**)sample;
        fixed (nint* p = &ppBuffer)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[41])(sample, p);
    }

    public static int SampleAddBuffer(nint sample, nint buffer)
    {
        if (sample == 0) return E_POINTER;
        nint* vtbl = *(nint**)sample;
        return ((delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[42])(sample, buffer);
    }

    public static int SampleGetTotalLength(nint sample, out uint length)
    {
        length = 0;
        if (sample == 0) return E_POINTER;
        nint* vtbl = *(nint**)sample;
        fixed (uint* p = &length)
            return ((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[45])(sample, p);
    }

    // --- IMFMediaEventGenerator / IMFMediaEvent ---
    public static int EventGeneratorGetEvent(nint generator, uint flags, out nint ppEvent)
    {
        ppEvent = 0;
        if (generator == 0) return E_POINTER;
        nint* vtbl = *(nint**)generator;
        fixed (nint* p = &ppEvent)
            return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[3])(generator, flags, p);
    }

    public static int EventGetType(nint mediaEvent, out uint eventType)
    {
        eventType = 0;
        if (mediaEvent == 0) return E_POINTER;
        nint* vtbl = *(nint**)mediaEvent;
        fixed (uint* p = &eventType)
            return ((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[33])(mediaEvent, p);
    }

    public static int EventGetStatus(nint mediaEvent, out int hrStatus)
    {
        hrStatus = 0;
        if (mediaEvent == 0) return E_POINTER;
        nint* vtbl = *(nint**)mediaEvent;
        fixed (int* p = &hrStatus)
            return ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[35])(mediaEvent, p);
    }

    // --- IMFTransform vtable (slots 4..8, 13..18, 23..25) ---
    public static int TransformGetStreamCount(nint mft, out uint inputStreams, out uint outputStreams)
    {
        inputStreams = 0;
        outputStreams = 0;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (uint* pIn = &inputStreams)
        fixed (uint* pOut = &outputStreams)
            return ((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)vtbl[4])(mft, pIn, pOut);
    }

    public static int TransformGetStreamIDs(nint mft, uint inputCapacity, uint* inputIds, uint outputCapacity, uint* outputIds)
    {
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint*, uint, uint*, int>)vtbl[5])(mft, inputCapacity, inputIds, outputCapacity, outputIds);
    }

    public static int TransformGetInputStreamInfo(nint mft, uint streamId, out MftInputStreamInfo info)
    {
        info = default;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (MftInputStreamInfo* p = &info)
            return ((delegate* unmanaged[Stdcall]<nint, uint, MftInputStreamInfo*, int>)vtbl[6])(mft, streamId, p);
    }

    public static int TransformGetOutputStreamInfo(nint mft, uint streamId, out MftOutputStreamInfo info)
    {
        info = default;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (MftOutputStreamInfo* p = &info)
            return ((delegate* unmanaged[Stdcall]<nint, uint, MftOutputStreamInfo*, int>)vtbl[7])(mft, streamId, p);
    }

    public static int TransformGetAttributes(nint mft, out nint ppAttributes)
    {
        ppAttributes = 0;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (nint* p = &ppAttributes)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[8])(mft, p);
    }

    public static int TransformGetInputAvailableType(nint mft, uint streamId, uint typeIndex, out nint ppType)
    {
        ppType = 0;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (nint* p = &ppType)
            return ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)vtbl[13])(mft, streamId, typeIndex, p);
    }

    public static int TransformGetOutputAvailableType(nint mft, uint streamId, uint typeIndex, out nint ppType)
    {
        ppType = 0;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (nint* p = &ppType)
            return ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)vtbl[14])(mft, streamId, typeIndex, p);
    }

    public static int TransformSetInputType(nint mft, uint streamId, nint mediaType, uint flags)
    {
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[15])(mft, streamId, mediaType, flags);
    }

    public static int TransformSetOutputType(nint mft, uint streamId, nint mediaType, uint flags)
    {
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[16])(mft, streamId, mediaType, flags);
    }

    public static int TransformGetOutputCurrentType(nint mft, uint streamId, out nint ppType)
    {
        ppType = 0;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (nint* p = &ppType)
            return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[18])(mft, streamId, p);
    }

    public static int TransformProcessMessage(nint mft, uint message, nuint param)
    {
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nuint, int>)vtbl[23])(mft, message, param);
    }

    public static int TransformProcessInput(nint mft, uint streamId, nint sample, uint flags)
    {
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[24])(mft, streamId, sample, flags);
    }

    public static int TransformProcessOutput(nint mft, uint flags, uint outputBufferCount, MftOutputDataBuffer* buffers, out uint status)
    {
        status = 0;
        if (mft == 0) return E_POINTER;
        nint* vtbl = *(nint**)mft;
        fixed (uint* pStatus = &status)
            return ((delegate* unmanaged[Stdcall]<nint, uint, uint, MftOutputDataBuffer*, uint*, int>)vtbl[25])(mft, flags, outputBufferCount, buffers, pStatus);
    }

    // --- ICodecAPI vtable (slots 3, 9) ---
    public static int CodecApiIsSupported(nint codecApi, in Guid api)
    {
        if (codecApi == 0) return E_POINTER;
        nint* vtbl = *(nint**)codecApi;
        fixed (Guid* pApi = &api)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, int>)vtbl[3])(codecApi, pApi);
    }

    public static int CodecApiSetValue(nint codecApi, in Guid api, in CodecVariant value)
    {
        if (codecApi == 0) return E_POINTER;
        nint* vtbl = *(nint**)codecApi;
        fixed (Guid* pApi = &api)
        fixed (CodecVariant* pVal = &value)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, CodecVariant*, int>)vtbl[9])(codecApi, pApi, pVal);
    }

    public static void QueryStreamIds(nint mft, out uint inputStreamId, out uint outputStreamId)
    {
        inputStreamId = 0;
        outputStreamId = 0;
        if (TransformGetStreamCount(mft, out uint inCount, out uint outCount) >= 0 && inCount >= 1 && outCount >= 1)
        {
            uint inId = 0, outId = 0;
            if (TransformGetStreamIDs(mft, 1, &inId, 1, &outId) >= 0)
            {
                inputStreamId = inId;
                outputStreamId = outId;
            }
        }
    }
}

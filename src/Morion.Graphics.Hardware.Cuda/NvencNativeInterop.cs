using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>可模擬之 NVENC 原生橋接契約，便於生命週期與錯誤狀態機單元測試。</summary>
internal unsafe interface INvencBridge
{
    bool IsRuntimeAvailable { get; }
    uint ApiVersion { get; }
    bool OpenSession(nint cudaContext, out nint encoder);
    bool QueryEncodeCaps(nint encoder, Guid encodeGuid, int capToQuery, out int capValue);
    bool GetPresetConfigEx(nint encoder, Guid encodeGuid, Guid presetGuid, uint tuningInfo, ref NvEncPresetConfig presetConfig);
    bool InitializeEncoder(nint encoder, ref NvEncInitializeParams initParams);
    bool SetIoCudaStreams(nint encoder, nint inputStream, nint outputStream);
    bool CreateBitstreamBuffer(nint encoder, out nint bitstreamBuffer);
    void DestroyBitstreamBuffer(nint encoder, nint bitstreamBuffer);
    bool RegisterCudaDeviceResource(nint encoder, ulong devicePtr, uint width, uint height, uint pitch, uint bufferFormat, out nint registeredResource);
    void UnregisterResource(nint encoder, nint registeredResource);
    bool MapInputResource(nint encoder, nint registeredResource, out nint mappedResource, out uint mappedBufferFormat);
    void UnmapInputResource(nint encoder, nint mappedResource);
    int EncodePicture(nint encoder, ref NvEncPicParams picParams);
    bool LockBitstream(nint encoder, ref NvEncLockBitstream lockParams);
    void UnlockBitstream(nint encoder, nint bitstreamBuffer);
    void DestroyEncoder(nint encoder);
    string? GetLastErrorString(nint encoder);
}

internal static class NvencConstants
{
    internal const uint ApiMajorVersion = 12u;
    internal const uint ApiMinorVersion = 2u;
    internal const uint ApiVersion = ApiMajorVersion | (ApiMinorVersion << 24);

    internal static uint StructVersion(uint ver, bool isLatest = false) =>
        ApiVersion | (ver << 16) | (0x7u << 28) | (isLatest ? (1u << 31) : 0u);

    internal static readonly uint FunctionListVer = StructVersion(2u);
    internal static readonly uint OpenSessionExParamsVer = StructVersion(1u);
    internal static readonly uint InitializeParamsVer = StructVersion(7u, isLatest: true);
    internal static readonly uint ConfigVer = StructVersion(9u, isLatest: true);
    internal static readonly uint PresetConfigVer = StructVersion(5u, isLatest: true);
    internal static readonly uint RcParamsVer = StructVersion(1u);
    internal static readonly uint CreateBitstreamBufferVer = StructVersion(1u);
    internal static readonly uint RegisterResourceVer = StructVersion(5u);
    internal static readonly uint MapInputResourceVer = StructVersion(4u);
    internal static readonly uint PicParamsVer = StructVersion(7u, isLatest: true);
    internal static readonly uint LockBitstreamVer = StructVersion(2u, isLatest: true);
    internal static readonly uint CapsParamVer = StructVersion(1u);

    internal const int StatusSuccess = 0;
    internal const int StatusNeedMoreInput = 17;

    internal const uint DeviceTypeCuda = 1u;
    internal const uint InputResourceTypeCudaDevicePtr = 1u;
    internal const uint BufferUsageInputImage = 0u;
    internal const uint BufferFormatNv12 = 0x00000001u;

    internal const uint RcModeConstQp = 0u;
    internal const uint RcModeVbr = 1u;
    internal const uint RcModeCbr = 2u;

    internal const uint TuningHighQuality = 1u;
    internal const uint TuningLowLatency = 2u;
    internal const uint TuningUltraLowLatency = 3u;

    internal const uint PicStructFrame = 0x01u;
    internal const uint PicTypeI = 2u;
    internal const uint PicTypeIdr = 3u;

    internal const uint PicFlagForceIdr = 0x2u;
    internal const uint PicFlagOutputSpsPps = 0x4u;
    internal const uint PicFlagEos = 0x8u;

    internal const uint FrameFieldModeFrame = 1u;
    internal const uint BitDepth8 = 8u;
    internal const uint RcZeroReorderDelayBit = 1u << 9;
    internal const uint H264RepeatSpsPpsBit = 1u << 12;
    internal const uint HevcRepeatSpsPpsBit = 1u << 7;
    internal const uint HevcChroma420Bits = 1u << 9;

    internal const int CapWidthMax = 14;
    internal const int CapHeightMax = 15;

    internal static readonly Guid CodecH264Guid = new(0x6bc82762, 0x4e63, 0x4ca4, 0xaa, 0x85, 0x1e, 0x50, 0xf3, 0x21, 0xf6, 0xbf);
    internal static readonly Guid CodecHevcGuid = new(0x790cdc88, 0x4522, 0x4d7b, 0x94, 0x25, 0xbd, 0xa9, 0x97, 0x5f, 0x76, 0x03);
    internal static readonly Guid ProfileAutoselectGuid = new(0xbfd6f8e7, 0x233c, 0x4341, 0x8b, 0x3e, 0x48, 0x18, 0x52, 0x38, 0x03, 0xf4);
    internal static readonly Guid ProfileH264HighGuid = new(0xe7cbc309, 0x4f7a, 0x4b89, 0xaf, 0x2a, 0xd5, 0x37, 0xc9, 0x2b, 0xe3, 0x10);
    internal static readonly Guid ProfileHevcMainGuid = new(0xb514c39a, 0xb55b, 0x40fa, 0x87, 0x8f, 0xf1, 0x25, 0x3b, 0x4d, 0xfd, 0xec);
    internal static readonly Guid PresetP4Guid = new(0x90a7b826, 0xdf06, 0x4862, 0xb9, 0xd2, 0xcd, 0x6d, 0x73, 0xa0, 0x86, 0x81);

    internal static Guid ToCodecGuid(CudaHardwareVideoCodec codec) => codec switch
    {
        CudaHardwareVideoCodec.H264 => CodecH264Guid,
        CudaHardwareVideoCodec.Hevc => CodecHevcGuid,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, "NVENC supports H.264 and HEVC encoding.")
    };
}

[StructLayout(LayoutKind.Explicit, Size = 2552)]
internal unsafe struct NvEncodeApiFunctionList
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint Reserved;
    [FieldOffset(8 + (7 * 8))] public delegate* unmanaged[Cdecl]<nint, Guid, NvEncCapsParam*, int*, int> GetEncodeCaps;
    [FieldOffset(8 + (11 * 8))] public delegate* unmanaged[Cdecl]<nint, NvEncInitializeParams*, int> InitializeEncoder;
    [FieldOffset(8 + (14 * 8))] public delegate* unmanaged[Cdecl]<nint, NvEncCreateBitstreamBuffer*, int> CreateBitstreamBuffer;
    [FieldOffset(8 + (15 * 8))] public delegate* unmanaged[Cdecl]<nint, nint, int> DestroyBitstreamBuffer;
    [FieldOffset(8 + (16 * 8))] public delegate* unmanaged[Cdecl]<nint, NvEncPicParams*, int> EncodePicture;
    [FieldOffset(8 + (17 * 8))] public delegate* unmanaged[Cdecl]<nint, NvEncLockBitstream*, int> LockBitstream;
    [FieldOffset(8 + (18 * 8))] public delegate* unmanaged[Cdecl]<nint, nint, int> UnlockBitstream;
    [FieldOffset(8 + (25 * 8))] public delegate* unmanaged[Cdecl]<nint, NvEncMapInputResource*, int> MapInputResource;
    [FieldOffset(8 + (26 * 8))] public delegate* unmanaged[Cdecl]<nint, nint, int> UnmapInputResource;
    [FieldOffset(8 + (27 * 8))] public delegate* unmanaged[Cdecl]<nint, int> DestroyEncoder;
    [FieldOffset(8 + (29 * 8))] public delegate* unmanaged[Cdecl]<NvEncOpenEncodeSessionExParams*, nint*, int> OpenEncodeSessionEx;
    [FieldOffset(8 + (30 * 8))] public delegate* unmanaged[Cdecl]<nint, NvEncRegisterResource*, int> RegisterResource;
    [FieldOffset(8 + (31 * 8))] public delegate* unmanaged[Cdecl]<nint, nint, int> UnregisterResource;
    [FieldOffset(8 + (37 * 8))] public delegate* unmanaged[Cdecl]<nint, byte*> GetLastErrorString;
    [FieldOffset(8 + (38 * 8))] public delegate* unmanaged[Cdecl]<nint, nint, nint, int> SetIoCudaStreams;
    [FieldOffset(8 + (39 * 8))] public delegate* unmanaged[Cdecl]<nint, Guid, Guid, uint, NvEncPresetConfig*, int> GetEncodePresetConfigEx;
}

[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct NvEncCapsParam
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public int CapsToQuery;
}

[StructLayout(LayoutKind.Explicit, Size = 1552)]
internal struct NvEncOpenEncodeSessionExParams
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint DeviceType;
    [FieldOffset(8)] public nint Device;
    [FieldOffset(16)] public nint Reserved;
    [FieldOffset(24)] public uint ApiVersion;
}

[StructLayout(LayoutKind.Explicit, Size = 776)]
internal struct NvEncCreateBitstreamBuffer
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint Size;
    [FieldOffset(8)] public uint MemoryHeap;
    [FieldOffset(12)] public uint Reserved;
    [FieldOffset(16)] public nint BitstreamBuffer;
    [FieldOffset(24)] public nint BitstreamBufferPtr;
}

[StructLayout(LayoutKind.Explicit, Size = 1536)]
internal struct NvEncRegisterResource
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint ResourceType;
    [FieldOffset(8)] public uint Width;
    [FieldOffset(12)] public uint Height;
    [FieldOffset(16)] public uint Pitch;
    [FieldOffset(20)] public uint SubResourceIndex;
    [FieldOffset(24)] public nint ResourceToRegister;
    [FieldOffset(32)] public nint RegisteredResource;
    [FieldOffset(40)] public uint BufferFormat;
    [FieldOffset(44)] public uint BufferUsage;
}

[StructLayout(LayoutKind.Explicit, Size = 1544)]
internal struct NvEncMapInputResource
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint SubResourceIndex;
    [FieldOffset(8)] public nint InputResource;
    [FieldOffset(16)] public nint RegisteredResource;
    [FieldOffset(24)] public nint MappedResource;
    [FieldOffset(32)] public uint MappedBufferFmt;
}

[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct NvEncRcParams
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint RateControlMode;
    [FieldOffset(8)] public uint ConstQpInterP;
    [FieldOffset(12)] public uint ConstQpInterB;
    [FieldOffset(16)] public uint ConstQpIntra;
    [FieldOffset(20)] public uint AverageBitRate;
    [FieldOffset(24)] public uint MaxBitRate;
    [FieldOffset(28)] public uint VbvBufferSize;
    [FieldOffset(32)] public uint VbvInitialDelay;
    [FieldOffset(36)] public uint BitFields;
}

[StructLayout(LayoutKind.Explicit, Size = 112)]
internal struct NvEncVuiParameters
{
    [FieldOffset(0)] public uint OverscanInfoPresentFlag;
    [FieldOffset(4)] public uint OverscanInfo;
    [FieldOffset(8)] public uint VideoSignalTypePresentFlag;
    [FieldOffset(12)] public uint VideoFormat;
    [FieldOffset(16)] public uint VideoFullRangeFlag;
    [FieldOffset(20)] public uint ColourDescriptionPresentFlag;
    [FieldOffset(24)] public uint ColourPrimaries;
    [FieldOffset(28)] public uint TransferCharacteristics;
    [FieldOffset(32)] public uint ColourMatrix;
}

[StructLayout(LayoutKind.Explicit, Size = 1792)]
internal struct NvEncConfigH264
{
    [FieldOffset(0)] public uint BitFields;
    [FieldOffset(4)] public uint Level;
    [FieldOffset(8)] public uint IdrPeriod;
    [FieldOffset(72)] public NvEncVuiParameters VuiParameters;
    [FieldOffset(192)] public uint ChromaFormatIdc;
    [FieldOffset(212)] public uint OutputBitDepth;
    [FieldOffset(216)] public uint InputBitDepth;
}

[StructLayout(LayoutKind.Explicit, Size = 1560)]
internal struct NvEncConfigHevc
{
    [FieldOffset(0)] public uint Level;
    [FieldOffset(4)] public uint Tier;
    [FieldOffset(16)] public uint BitFields;
    [FieldOffset(20)] public uint IdrPeriod;
    [FieldOffset(64)] public NvEncVuiParameters VuiParameters;
    [FieldOffset(200)] public uint OutputBitDepth;
    [FieldOffset(204)] public uint InputBitDepth;
}

[StructLayout(LayoutKind.Explicit, Size = 3584)]
internal struct NvEncConfig
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public Guid ProfileGuid;
    [FieldOffset(20)] public uint GopLength;
    [FieldOffset(24)] public int FrameIntervalP;
    [FieldOffset(28)] public uint MonoChromeEncoding;
    [FieldOffset(32)] public uint FrameFieldMode;
    [FieldOffset(36)] public uint MvPrecision;
    [FieldOffset(40)] public NvEncRcParams RcParams;
    [FieldOffset(168)] public NvEncConfigH264 H264Config;
    [FieldOffset(168)] public NvEncConfigHevc HevcConfig;
}

[StructLayout(LayoutKind.Explicit, Size = 5128)]
internal struct NvEncPresetConfig
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint Reserved;
    [FieldOffset(8)] public NvEncConfig PresetCfg;
}

[StructLayout(LayoutKind.Explicit, Size = 1800)]
internal unsafe struct NvEncInitializeParams
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public Guid EncodeGuid;
    [FieldOffset(20)] public Guid PresetGuid;
    [FieldOffset(36)] public uint EncodeWidth;
    [FieldOffset(40)] public uint EncodeHeight;
    [FieldOffset(44)] public uint DarWidth;
    [FieldOffset(48)] public uint DarHeight;
    [FieldOffset(52)] public uint FrameRateNum;
    [FieldOffset(56)] public uint FrameRateDen;
    [FieldOffset(60)] public uint EnableEncodeAsync;
    [FieldOffset(64)] public uint EnablePtd;
    [FieldOffset(88)] public NvEncConfig* EncodeConfig;
    [FieldOffset(96)] public uint MaxEncodeWidth;
    [FieldOffset(100)] public uint MaxEncodeHeight;
    [FieldOffset(136)] public uint TuningInfo;
    [FieldOffset(140)] public uint BufferFormat;
}

[StructLayout(LayoutKind.Explicit, Size = 3360)]
internal struct NvEncPicParams
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint InputWidth;
    [FieldOffset(8)] public uint InputHeight;
    [FieldOffset(12)] public uint InputPitch;
    [FieldOffset(16)] public uint EncodePicFlags;
    [FieldOffset(20)] public uint FrameIdx;
    [FieldOffset(24)] public ulong InputTimeStamp;
    [FieldOffset(32)] public ulong InputDuration;
    [FieldOffset(40)] public nint InputBuffer;
    [FieldOffset(48)] public nint OutputBitstream;
    [FieldOffset(56)] public nint CompletionEvent;
    [FieldOffset(64)] public uint BufferFmt;
    [FieldOffset(68)] public uint PictureStruct;
    [FieldOffset(72)] public uint PictureType;
}

[StructLayout(LayoutKind.Explicit, Size = 1544)]
internal unsafe struct NvEncLockBitstream
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint BitFields;
    [FieldOffset(8)] public nint OutputBitstream;
    [FieldOffset(16)] public uint* SliceOffsets;
    [FieldOffset(24)] public uint FrameIdx;
    [FieldOffset(28)] public uint HwEncodeStatus;
    [FieldOffset(32)] public uint NumSlices;
    [FieldOffset(36)] public uint BitstreamSizeInBytes;
    [FieldOffset(40)] public ulong OutputTimeStamp;
    [FieldOffset(48)] public ulong OutputDuration;
    [FieldOffset(56)] public byte* BitstreamBufferPtr;
    [FieldOffset(64)] public uint PictureType;
    [FieldOffset(68)] public uint PictureStruct;
}

/// <summary>動態載入之 NVIDIA <c>nvEncodeAPI64.dll</c> / <c>libnvidia-encode.so.1</c> 函式表（NativeAOT 相容）。</summary>
internal sealed unsafe class NvencApi
{
    private static readonly Lock LoadLock = new();
    private static NvencApi? s_instance;
    private static bool s_loadAttempted;

    internal readonly uint MaxSupportedVersion;
    internal readonly NvEncodeApiFunctionList Functions;

    private NvencApi(uint maxSupportedVersion, NvEncodeApiFunctionList functions)
    {
        MaxSupportedVersion = maxSupportedVersion;
        Functions = functions;
    }

    internal static bool TryLoad([NotNullWhen(true)] out NvencApi? api)
    {
        api = Volatile.Read(ref s_instance);
        if (api is not null) return true;
        if (Volatile.Read(ref s_loadAttempted)) return false;

        lock (LoadLock)
        {
            if (s_instance is not null)
            {
                api = s_instance;
                return true;
            }
            if (s_loadAttempted) return false;
            s_loadAttempted = true;

            if (!CudaVideoFeatureSwitches.EnableCudaVideo || !Environment.Is64BitProcess) return false;
            if (OperatingSystem.IsAndroid()) return false;

            nint lib = 0;
            if (OperatingSystem.IsWindows())
            {
                if (!NativeLibrary.TryLoad("nvEncodeAPI64.dll", out lib)) return false;
            }
            else if (OperatingSystem.IsLinux())
            {
                if (!NativeLibrary.TryLoad("libnvidia-encode.so.1", out lib)
                    && !NativeLibrary.TryLoad("libnvidia-encode.so", out lib))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            if (!NativeLibrary.TryGetExport(lib, "NvEncodeAPIGetMaxSupportedVersion", out nint pMaxVer) || pMaxVer == 0
                || !NativeLibrary.TryGetExport(lib, "NvEncodeAPICreateInstance", out nint pCreate) || pCreate == 0)
            {
                return false;
            }

            var fnMax = (delegate* unmanaged[Cdecl]<uint*, int>)pMaxVer;
            uint maxVer = 0u;
            if (fnMax(&maxVer) != NvencConstants.StatusSuccess) return false;

            uint reqVer = (NvencConstants.ApiMajorVersion << 4) | NvencConstants.ApiMinorVersion;
            if (maxVer < reqVer) return false;

            var fnCreate = (delegate* unmanaged[Cdecl]<NvEncodeApiFunctionList*, int>)pCreate;
            NvEncodeApiFunctionList funcs = default;
            funcs.Version = NvencConstants.FunctionListVer;
            if (fnCreate(&funcs) != NvencConstants.StatusSuccess
                || funcs.OpenEncodeSessionEx == null
                || funcs.InitializeEncoder == null
                || funcs.CreateBitstreamBuffer == null
                || funcs.DestroyBitstreamBuffer == null
                || funcs.RegisterResource == null
                || funcs.UnregisterResource == null
                || funcs.MapInputResource == null
                || funcs.UnmapInputResource == null
                || funcs.EncodePicture == null
                || funcs.LockBitstream == null
                || funcs.UnlockBitstream == null
                || funcs.DestroyEncoder == null)
            {
                return false;
            }

            var loaded = new NvencApi(maxVer, funcs);
            Volatile.Write(ref s_instance, loaded);
            api = loaded;
            return true;
        }
    }
}

internal sealed unsafe class LiveNvencBridge : INvencBridge
{
    private readonly NvencApi? _api;

    internal LiveNvencBridge()
    {
        _ = NvencApi.TryLoad(out _api);
    }

    public bool IsRuntimeAvailable => _api is not null;
    public uint ApiVersion => _api?.MaxSupportedVersion ?? 0u;

    public bool OpenSession(nint cudaContext, out nint encoder)
    {
        encoder = 0;
        if (_api is null || cudaContext == 0) return false;

        NvEncOpenEncodeSessionExParams sessionParams = default;
        sessionParams.Version = NvencConstants.OpenSessionExParamsVer;
        sessionParams.DeviceType = NvencConstants.DeviceTypeCuda;
        sessionParams.Device = cudaContext;
        sessionParams.ApiVersion = NvencConstants.ApiVersion;

        nint enc = 0;
        int rc = _api.Functions.OpenEncodeSessionEx(&sessionParams, &enc);
        if (rc != NvencConstants.StatusSuccess || enc == 0) return false;
        encoder = enc;
        return true;
    }

    public bool QueryEncodeCaps(nint encoder, Guid encodeGuid, int capToQuery, out int capValue)
    {
        capValue = 0;
        if (_api is null || encoder == 0 || _api.Functions.GetEncodeCaps == null) return false;
        NvEncCapsParam p = default;
        p.Version = NvencConstants.CapsParamVer;
        p.CapsToQuery = capToQuery;
        int v = 0;
        if (_api.Functions.GetEncodeCaps(encoder, encodeGuid, &p, &v) != NvencConstants.StatusSuccess) return false;
        capValue = v;
        return true;
    }

    public bool GetPresetConfigEx(nint encoder, Guid encodeGuid, Guid presetGuid, uint tuningInfo, ref NvEncPresetConfig presetConfig)
    {
        if (_api is null || encoder == 0 || _api.Functions.GetEncodePresetConfigEx == null) return false;
        fixed (NvEncPresetConfig* p = &presetConfig)
        {
            return _api.Functions.GetEncodePresetConfigEx(encoder, encodeGuid, presetGuid, tuningInfo, p) == NvencConstants.StatusSuccess;
        }
    }

    public bool InitializeEncoder(nint encoder, ref NvEncInitializeParams initParams)
    {
        if (_api is null || encoder == 0) return false;
        fixed (NvEncInitializeParams* p = &initParams)
        {
            return _api.Functions.InitializeEncoder(encoder, p) == NvencConstants.StatusSuccess;
        }
    }

    public bool SetIoCudaStreams(nint encoder, nint inputStream, nint outputStream)
    {
        if (_api is null || encoder == 0 || _api.Functions.SetIoCudaStreams == null) return false;
        return _api.Functions.SetIoCudaStreams(encoder, (nint)(&inputStream), (nint)(&outputStream)) == NvencConstants.StatusSuccess;
    }

    public bool CreateBitstreamBuffer(nint encoder, out nint bitstreamBuffer)
    {
        bitstreamBuffer = 0;
        if (_api is null || encoder == 0) return false;
        NvEncCreateBitstreamBuffer p = default;
        p.Version = NvencConstants.CreateBitstreamBufferVer;
        if (_api.Functions.CreateBitstreamBuffer(encoder, &p) != NvencConstants.StatusSuccess || p.BitstreamBuffer == 0)
            return false;
        bitstreamBuffer = p.BitstreamBuffer;
        return true;
    }

    public void DestroyBitstreamBuffer(nint encoder, nint bitstreamBuffer)
    {
        if (_api is not null && encoder != 0 && bitstreamBuffer != 0)
            _ = _api.Functions.DestroyBitstreamBuffer(encoder, bitstreamBuffer);
    }

    public bool RegisterCudaDeviceResource(nint encoder, ulong devicePtr, uint width, uint height, uint pitch, uint bufferFormat, out nint registeredResource)
    {
        registeredResource = 0;
        if (_api is null || encoder == 0 || devicePtr == 0UL) return false;

        NvEncRegisterResource p = default;
        p.Version = NvencConstants.RegisterResourceVer;
        p.ResourceType = NvencConstants.InputResourceTypeCudaDevicePtr;
        p.Width = width;
        p.Height = height;
        p.Pitch = pitch;
        p.ResourceToRegister = unchecked((nint)devicePtr);
        p.BufferFormat = bufferFormat;
        p.BufferUsage = NvencConstants.BufferUsageInputImage;

        if (_api.Functions.RegisterResource(encoder, &p) != NvencConstants.StatusSuccess || p.RegisteredResource == 0)
            return false;
        registeredResource = p.RegisteredResource;
        return true;
    }

    public void UnregisterResource(nint encoder, nint registeredResource)
    {
        if (_api is not null && encoder != 0 && registeredResource != 0)
            _ = _api.Functions.UnregisterResource(encoder, registeredResource);
    }

    public bool MapInputResource(nint encoder, nint registeredResource, out nint mappedResource, out uint mappedBufferFormat)
    {
        mappedResource = 0;
        mappedBufferFormat = 0u;
        if (_api is null || encoder == 0 || registeredResource == 0) return false;

        NvEncMapInputResource p = default;
        p.Version = NvencConstants.MapInputResourceVer;
        p.RegisteredResource = registeredResource;
        if (_api.Functions.MapInputResource(encoder, &p) != NvencConstants.StatusSuccess || p.MappedResource == 0)
            return false;
        mappedResource = p.MappedResource;
        mappedBufferFormat = p.MappedBufferFmt;
        return true;
    }

    public void UnmapInputResource(nint encoder, nint mappedResource)
    {
        if (_api is not null && encoder != 0 && mappedResource != 0)
            _ = _api.Functions.UnmapInputResource(encoder, mappedResource);
    }

    public int EncodePicture(nint encoder, ref NvEncPicParams picParams)
    {
        if (_api is null || encoder == 0) return -1;
        fixed (NvEncPicParams* p = &picParams)
        {
            return _api.Functions.EncodePicture(encoder, p);
        }
    }

    public bool LockBitstream(nint encoder, ref NvEncLockBitstream lockParams)
    {
        if (_api is null || encoder == 0) return false;
        fixed (NvEncLockBitstream* p = &lockParams)
        {
            return _api.Functions.LockBitstream(encoder, p) == NvencConstants.StatusSuccess;
        }
    }

    public void UnlockBitstream(nint encoder, nint bitstreamBuffer)
    {
        if (_api is not null && encoder != 0 && bitstreamBuffer != 0)
            _ = _api.Functions.UnlockBitstream(encoder, bitstreamBuffer);
    }

    public void DestroyEncoder(nint encoder)
    {
        if (_api is not null && encoder != 0)
            _ = _api.Functions.DestroyEncoder(encoder);
    }

    public string? GetLastErrorString(nint encoder)
    {
        if (_api is null || encoder == 0 || _api.Functions.GetLastErrorString == null) return null;
        byte* msg = _api.Functions.GetLastErrorString(encoder);
        return msg is null ? null : Marshal.PtrToStringUTF8((nint)msg);
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.Cuda;

/// <summary>可模擬之 NVDEC 原生橋接契約，便於生命週期與錯誤狀態機單元測試。</summary>
internal unsafe interface INvdecBridge
{
    bool IsRuntimeAvailable { get; }
    bool QuerySupported(CudaHardwareVideoCodec codec, out int maxWidth, out int maxHeight);
    bool CreateVideoParser(ref CuvidParserParams parserParams, out nint parser);
    bool ParseVideoData(nint parser, ref CuvidSourceDataPacket packet);
    void DestroyVideoParser(nint parser);
    bool CreateDecoder(ref CuvidDecodeCreateInfo createInfo, out nint decoder);
    bool DecodePicture(nint decoder, nint picParams);
    bool MapVideoFrame64(nint decoder, int picIndex, out ulong devicePtr, out uint pitch, ref CuvidProcParams procParams);
    void UnmapVideoFrame64(nint decoder, ulong devicePtr);
    void DestroyDecoder(nint decoder);
}

internal static class NvdecConstants
{
    internal const int CudaSuccess = 0;

    internal const int CodecH264 = 4;
    internal const int CodecHevc = 8;
    internal const int CodecVp9 = 10;
    internal const int CodecAv1 = 11;

    internal const int Chroma420 = 1;
    internal const int SurfaceNv12 = 0;
    internal const int DeinterlaceWeave = 0;
    internal const uint CreatePreferCuvid = 0x04u;

    internal const uint PktEndOfStream = 0x01u;
    internal const uint PktTimestamp = 0x02u;
    internal const uint PktEndOfPicture = 0x08u;
    internal const uint PktNotifyEos = 0x10u;

    internal static int ToNativeCodec(CudaHardwareVideoCodec codec) => codec switch
    {
        CudaHardwareVideoCodec.H264 => CodecH264,
        CudaHardwareVideoCodec.Hevc => CodecHevc,
        CudaHardwareVideoCodec.Vp9 => CodecVp9,
        CudaHardwareVideoCodec.Av1 => CodecAv1,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, "Unsupported NVDEC video codec.")
    };
}

[StructLayout(LayoutKind.Sequential)]
internal struct CuvidDecodeCaps
{
    public int CodecType;
    public int ChromaFormat;
    public uint BitDepthMinus8;
    public uint Reserved1_0;
    public uint Reserved1_1;
    public uint Reserved1_2;

    public byte IsSupported;
    public byte NumNvdecs;
    public ushort OutputFormatMask;
    public uint MaxWidth;
    public uint MaxHeight;
    public uint MaxMbCount;
    public ushort MinWidth;
    public ushort MinHeight;
    public byte IsHistogramSupported;
    public byte CounterBitDepth;
    public ushort MaxHistogramBins;
    public uint Reserved3_0;
    public uint Reserved3_1;
    public uint Reserved3_2;
    public uint Reserved3_3;
    public uint Reserved3_4;
    public uint Reserved3_5;
    public uint Reserved3_6;
    public uint Reserved3_7;
    public uint Reserved3_8;
    public uint Reserved3_9;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CuvidDecodeCreateInfo
{
    public CULong Width;
    public CULong Height;
    public CULong NumDecodeSurfaces;
    public int CodecType;
    public int ChromaFormat;
    public CULong CreationFlags;
    public CULong BitDepthMinus8;
    public CULong IntraDecodeOnly;
    public CULong MaxWidth;
    public CULong MaxHeight;
    public CULong Reserved1;
    public CudaCodecColorHelper.DisplayRect DisplayArea;
    public int OutputFormat;
    public int DeinterlaceMode;
    public CULong TargetWidth;
    public CULong TargetHeight;
    public CULong NumOutputSurfaces;
    public nint VidLock;
    public CudaCodecColorHelper.DisplayRect TargetRect;
    public CULong EnableHistogram;
    public CULong Reserved2_0;
    public CULong Reserved2_1;
    public CULong Reserved2_2;
    public CULong Reserved2_3;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CuvidProcParams
{
    public int ProgressiveFrame;
    public int SecondField;
    public int TopFieldFirst;
    public int UnpairedField;
    public uint ReservedFlags;
    public uint ReservedZero;
    public ulong RawInputDptr;
    public uint RawInputPitch;
    public uint RawInputFormat;
    public ulong RawOutputDptr;
    public uint RawOutputPitch;
    public uint Reserved1;
    public nint OutputStream;
    public unsafe fixed uint Reserved[46];
    public nint HistogramDptr;
    public nint Reserved2_0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CuvidVideoFormat
{
    public int Codec;
    public uint FrameRateNumerator;
    public uint FrameRateDenominator;
    public byte ProgressiveSequence;
    public byte BitDepthLumaMinus8;
    public byte BitDepthChromaMinus8;
    public byte MinNumDecodeSurfaces;
    public uint CodedWidth;
    public uint CodedHeight;
    public int DisplayLeft;
    public int DisplayTop;
    public int DisplayRight;
    public int DisplayBottom;
    public int ChromaFormat;
    public uint Bitrate;
    public int DisplayAspectRatioX;
    public int DisplayAspectRatioY;
    public byte VideoSignalFlags;
    public byte ColorPrimaries;
    public byte TransferCharacteristics;
    public byte MatrixCoefficients;
    public uint SeqHdrDataLength;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CuvidSourceDataPacket
{
    public CULong Flags;
    public CULong PayloadSize;
    public byte* Payload;
    public long Timestamp;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CuvidParserDispInfo
{
    public int PictureIndex;
    public int ProgressiveFrame;
    public int TopFieldFirst;
    public int RepeatFirstField;
    public long Timestamp;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CuvidParserParams
{
    public int CodecType;
    public uint MaxNumDecodeSurfaces;
    public uint ClockRate;
    public uint ErrorThreshold;
    public uint MaxDisplayDelay;
    public uint BitFlags;
    public uint Reserved1_0;
    public uint Reserved1_1;
    public uint Reserved1_2;
    public uint Reserved1_3;
    public nint UserData;
    public delegate* unmanaged[Cdecl]<nint, CuvidVideoFormat*, int> SequenceCallback;
    public delegate* unmanaged[Cdecl]<nint, nint, int> DecodePictureCallback;
    public delegate* unmanaged[Cdecl]<nint, CuvidParserDispInfo*, int> DisplayPictureCallback;
    public nint GetOperatingPointCallback;
    public nint GetSeiMsgCallback;
    public nint Reserved2_0;
    public nint Reserved2_1;
    public nint Reserved2_2;
    public nint Reserved2_3;
    public nint Reserved2_4;
    public nint ExtVideoInfo;
}

/// <summary>動態載入之 NVIDIA <c>nvcuvid.dll</c> / <c>libnvcuvid.so.1</c> 函式指標表（零反射、NativeAOT 相容）。</summary>
internal sealed unsafe class NvdecApi
{
    private static readonly Lock LoadLock = new();
    private static NvdecApi? s_instance;
    private static bool s_loadAttempted;

    internal readonly delegate* unmanaged[Cdecl]<CuvidDecodeCaps*, int> GetDecoderCaps;
    internal readonly delegate* unmanaged[Cdecl]<nint*, CuvidParserParams*, int> CreateVideoParser;
    internal readonly delegate* unmanaged[Cdecl]<nint, CuvidSourceDataPacket*, int> ParseVideoData;
    internal readonly delegate* unmanaged[Cdecl]<nint, int> DestroyVideoParser;
    internal readonly delegate* unmanaged[Cdecl]<nint*, CuvidDecodeCreateInfo*, int> CreateDecoder;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, int> DecodePicture;
    internal readonly delegate* unmanaged[Cdecl]<nint, int, ulong*, uint*, CuvidProcParams*, int> MapVideoFrame64;
    internal readonly delegate* unmanaged[Cdecl]<nint, ulong, int> UnmapVideoFrame64;
    internal readonly delegate* unmanaged[Cdecl]<nint, int> DestroyDecoder;

    private NvdecApi(
        delegate* unmanaged[Cdecl]<CuvidDecodeCaps*, int> getDecoderCaps,
        delegate* unmanaged[Cdecl]<nint*, CuvidParserParams*, int> createVideoParser,
        delegate* unmanaged[Cdecl]<nint, CuvidSourceDataPacket*, int> parseVideoData,
        delegate* unmanaged[Cdecl]<nint, int> destroyVideoParser,
        delegate* unmanaged[Cdecl]<nint*, CuvidDecodeCreateInfo*, int> createDecoder,
        delegate* unmanaged[Cdecl]<nint, nint, int> decodePicture,
        delegate* unmanaged[Cdecl]<nint, int, ulong*, uint*, CuvidProcParams*, int> mapVideoFrame64,
        delegate* unmanaged[Cdecl]<nint, ulong, int> unmapVideoFrame64,
        delegate* unmanaged[Cdecl]<nint, int> destroyDecoder)
    {
        GetDecoderCaps = getDecoderCaps;
        CreateVideoParser = createVideoParser;
        ParseVideoData = parseVideoData;
        DestroyVideoParser = destroyVideoParser;
        CreateDecoder = createDecoder;
        DecodePicture = decodePicture;
        MapVideoFrame64 = mapVideoFrame64;
        UnmapVideoFrame64 = unmapVideoFrame64;
        DestroyDecoder = destroyDecoder;
    }

    internal static bool TryLoad([NotNullWhen(true)] out NvdecApi? api)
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
                if (!NativeLibrary.TryLoad("nvcuvid.dll", out lib)) return false;
            }
            else if (OperatingSystem.IsLinux())
            {
                if (!NativeLibrary.TryLoad("libnvcuvid.so.1", out lib)
                    && !NativeLibrary.TryLoad("libnvcuvid.so", out lib))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            if (!TryBind(lib, "cuvidGetDecoderCaps", out nint pCaps)
                || !TryBind(lib, "cuvidCreateVideoParser", out nint pCreateParser)
                || !TryBind(lib, "cuvidParseVideoData", out nint pParse)
                || !TryBind(lib, "cuvidDestroyVideoParser", out nint pDestroyParser)
                || !TryBind(lib, "cuvidCreateDecoder", out nint pCreateDec)
                || !TryBind(lib, "cuvidDecodePicture", out nint pDecPic)
                || !TryBind(lib, "cuvidMapVideoFrame64", out nint pMap)
                || !TryBind(lib, "cuvidUnmapVideoFrame64", out nint pUnmap)
                || !TryBind(lib, "cuvidDestroyDecoder", out nint pDestroyDec))
            {
                return false;
            }

            var loaded = new NvdecApi(
                (delegate* unmanaged[Cdecl]<CuvidDecodeCaps*, int>)pCaps,
                (delegate* unmanaged[Cdecl]<nint*, CuvidParserParams*, int>)pCreateParser,
                (delegate* unmanaged[Cdecl]<nint, CuvidSourceDataPacket*, int>)pParse,
                (delegate* unmanaged[Cdecl]<nint, int>)pDestroyParser,
                (delegate* unmanaged[Cdecl]<nint*, CuvidDecodeCreateInfo*, int>)pCreateDec,
                (delegate* unmanaged[Cdecl]<nint, nint, int>)pDecPic,
                (delegate* unmanaged[Cdecl]<nint, int, ulong*, uint*, CuvidProcParams*, int>)pMap,
                (delegate* unmanaged[Cdecl]<nint, ulong, int>)pUnmap,
                (delegate* unmanaged[Cdecl]<nint, int>)pDestroyDec);

            Volatile.Write(ref s_instance, loaded);
            api = loaded;
            return true;
        }
    }

    private static bool TryBind(nint lib, string name, out nint addr) =>
        NativeLibrary.TryGetExport(lib, name, out addr) && addr != 0;
}

internal sealed unsafe class LiveNvdecBridge : INvdecBridge
{
    private readonly NvdecApi? _api;

    internal LiveNvdecBridge()
    {
        _ = NvdecApi.TryLoad(out _api);
    }

    public bool IsRuntimeAvailable => _api is not null;

    public bool QuerySupported(CudaHardwareVideoCodec codec, out int maxWidth, out int maxHeight)
    {
        maxWidth = 0;
        maxHeight = 0;
        if (_api is null) return false;

        CuvidDecodeCaps caps = default;
        caps.CodecType = NvdecConstants.ToNativeCodec(codec);
        caps.ChromaFormat = NvdecConstants.Chroma420;
        caps.BitDepthMinus8 = 0u;

        if (_api.GetDecoderCaps(&caps) != NvdecConstants.CudaSuccess || caps.IsSupported == 0)
            return false;

        maxWidth = (int)caps.MaxWidth;
        maxHeight = (int)caps.MaxHeight;
        return (caps.OutputFormatMask & (1 << NvdecConstants.SurfaceNv12)) != 0;
    }

    public bool CreateVideoParser(ref CuvidParserParams parserParams, out nint parser)
    {
        parser = 0;
        if (_api is null) return false;
        fixed (CuvidParserParams* p = &parserParams)
        fixed (nint* pOut = &parser)
        {
            return _api.CreateVideoParser(pOut, p) == NvdecConstants.CudaSuccess && parser != 0;
        }
    }

    public bool ParseVideoData(nint parser, ref CuvidSourceDataPacket packet)
    {
        if (_api is null || parser == 0) return false;
        fixed (CuvidSourceDataPacket* p = &packet)
        {
            return _api.ParseVideoData(parser, p) == NvdecConstants.CudaSuccess;
        }
    }

    public void DestroyVideoParser(nint parser)
    {
        if (_api is not null && parser != 0)
            _ = _api.DestroyVideoParser(parser);
    }

    public bool CreateDecoder(ref CuvidDecodeCreateInfo createInfo, out nint decoder)
    {
        decoder = 0;
        if (_api is null) return false;
        fixed (CuvidDecodeCreateInfo* p = &createInfo)
        fixed (nint* pOut = &decoder)
        {
            return _api.CreateDecoder(pOut, p) == NvdecConstants.CudaSuccess && decoder != 0;
        }
    }

    public bool DecodePicture(nint decoder, nint picParams) =>
        _api is not null && decoder != 0 && picParams != 0 && _api.DecodePicture(decoder, picParams) == NvdecConstants.CudaSuccess;

    public bool MapVideoFrame64(nint decoder, int picIndex, out ulong devicePtr, out uint pitch, ref CuvidProcParams procParams)
    {
        devicePtr = 0UL;
        pitch = 0u;
        if (_api is null || decoder == 0) return false;
        fixed (ulong* pDev = &devicePtr)
        fixed (uint* pPitch = &pitch)
        fixed (CuvidProcParams* pVpp = &procParams)
        {
            return _api.MapVideoFrame64(decoder, picIndex, pDev, pPitch, pVpp) == NvdecConstants.CudaSuccess && devicePtr != 0UL;
        }
    }

    public void UnmapVideoFrame64(nint decoder, ulong devicePtr)
    {
        if (_api is not null && decoder != 0 && devicePtr != 0UL)
            _ = _api.UnmapVideoFrame64(decoder, devicePtr);
    }

    public void DestroyDecoder(nint decoder)
    {
        if (_api is not null && decoder != 0)
            _ = _api.DestroyDecoder(decoder);
    }
}

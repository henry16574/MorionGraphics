using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.Interop;

/// <summary>
/// Windows SDK <c>dxva.h:1560-1821</c> 之 <c>DXVA_PicEntry_AV1</c>、<c>DXVA_PicParams_AV1</c>、<c>DXVA_Tile_AV1</c> 精確 <c>Pack = 1</c> 定義。
/// 由 D3D11 Video 與 D3D12 Video AV1 硬體解碼器共用。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Av1DxvaStructs
{
    public static readonly Guid Av1VldProfile0Guid = new("b8be4ccb-cf53-46ba-8d59-d6b8a6da5d2a");
    public static readonly Guid DxgiFactory1Iid = new("770aae78-f26f-4dba-a829-253c83d1b387");

    public const uint DXGI_FORMAT_UNKNOWN = 0;
    public const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
    public const uint DXGI_FORMAT_R8_UNORM = 61;
    public const uint DXGI_FORMAT_R8G8_UNORM = 49;
    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    public const uint DXGI_FORMAT_NV12 = 103;
    public const uint DXGI_FORMAT_P010 = 104;

    public const uint DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709 = 0;
    public const uint DXGI_COLOR_SPACE_YCBCR_FULL_G22_NONE_P709_X601 = 5;
    public const uint DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P601 = 6;
    public const uint DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P601 = 7;
    public const uint DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709 = 8;
    public const uint DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P709 = 9;
    public const uint DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P2020 = 10;
    public const uint DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P2020 = 11;

    [LibraryImport("dxgi.dll")]
    public static partial int CreateDXGIFactory1(in Guid riid, out nint ppFactory);

    public static uint SelectNv12ColorSpace(int matrixCoefficients, bool fullRange) => matrixCoefficients switch
    {
        1 => fullRange ? DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P709 : DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709,
        9 or 10 => fullRange ? DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P2020 : DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P2020,
        _ => fullRange ? DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P601 : DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P601
    };

    /// <summary>列舉所有硬體 DXGI Adapter，讓雙 GPU 環境（如 RTX 4090 + iGPU）自動挑選支援 AV1 VLD 之介面卡。</summary>
    public static List<nint> EnumerateAdapters()
    {
        var list = new List<nint>(4);
        if (CreateDXGIFactory1(DxgiFactory1Iid, out nint factory) != 0 || factory == 0)
            return list;
        try
        {
            nint* vtbl = *(nint**)factory;
            // IDXGIFactory1::EnumAdapters1 is slot [12]
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[12];
            for (uint i = 0; i < 16; i++)
            {
                nint adapter = 0;
                if (enumAdapters1(factory, i, &adapter) != 0 || adapter == 0)
                    break;
                list.Add(adapter);
            }
        }
        finally
        {
            ComNative.ComRelease(factory);
        }
        return list;
    }

    public static void ReleaseAdapters(List<nint> adapters)
    {
        for (int i = 0; i < adapters.Count; i++)
            ComNative.ComRelease(adapters[i]);
        adapters.Clear();
    }

    public static bool IsSoftwareAdapter(nint adapter)
    {
        // IDXGIAdapter1::GetDesc1 is slot [10]; DXGI_ADAPTER_DESC1 Flags offset is 304 on x64 (292 on x86); DXGI_ADAPTER_FLAG_SOFTWARE = 2.
        if (adapter == 0) return true;
        byte* desc = stackalloc byte[320];
        Unsafe.InitBlockUnaligned(desc, 0, 320);
        nint* vtbl = *(nint**)adapter;
        int hr = ((delegate* unmanaged[Stdcall]<nint, void*, int>)vtbl[10])(adapter, desc);
        if (hr != 0) return false;
        int flagsOffset = Environment.Is64BitProcess ? 304 : 292;
        uint flags = Unsafe.ReadUnaligned<uint>(desc + flagsOffset);
        return (flags & 2u) != 0;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicEntry_AV1
{
    public uint Width;
    public uint Height;
    public fixed int WmMat[6];
    public byte GlobalMotionFlags; // bit0 = wminvalid, bits1..2 = wmtype
    public byte Index;
    public ushort Reserved16Bits;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_Tile_AV1
{
    public uint DataOffset;
    public uint DataSize;
    public ushort Row;
    public ushort Column;
    public ushort Reserved16Bits;
    public byte AnchorFrame;
    public byte Reserved8Bits;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicParams_AV1_Tiles
{
    public byte Cols;
    public byte Rows;
    public ushort ContextUpdateId;
    public fixed ushort Widths[64];
    public fixed ushort Heights[64];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicParams_AV1_LoopFilter
{
    public fixed byte FilterLevel[2];
    public byte FilterLevelU;
    public byte FilterLevelV;
    public byte SharpnessLevel;
    public byte ControlFlags; // bit0=mode_ref_delta_enabled, bit1=mode_ref_delta_update, bit2=delta_lf_multi, bit3=delta_lf_present
    public fixed sbyte RefDeltas[8];
    public fixed sbyte ModeDeltas[2];
    public byte DeltaLfRes;
    public fixed byte FrameRestorationType[3];
    public fixed ushort Log2RestorationUnitSize[3];
    public ushort Reserved16Bits;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DXVA_PicParams_AV1_Quantization
{
    public byte ControlFlags; // bit0=delta_q_present, bits1..2=delta_q_res
    public byte BaseQIndex;
    public sbyte YDcDeltaQ;
    public sbyte UDcDeltaQ;
    public sbyte VDcDeltaQ;
    public sbyte UAcDeltaQ;
    public sbyte VAcDeltaQ;
    public byte QmY;
    public byte QmU;
    public byte QmV;
    public ushort Reserved16Bits;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicParams_AV1_Cdef
{
    public byte ControlFlags; // bits0..1=damping, bits2..3=bits
    public fixed byte YStrengths[8];
    public fixed byte UvStrengths[8];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicParams_AV1_Segmentation
{
    public byte ControlFlags; // bit0=enabled, bit1=update_map, bit2=update_data, bit3=temporal_update
    public fixed byte Reserved24Bits[3];
    public fixed byte FeatureMask[8];
    public fixed short FeatureData[64]; // [8][8]
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicParams_AV1_FilmGrain
{
    public ushort ControlFlags;
    public ushort GrainSeed;
    public fixed byte ScalingPointsY[28];  // [14][2]
    public byte NumYPoints;
    public fixed byte ScalingPointsCb[20]; // [10][2]
    public byte NumCbPoints;
    public fixed byte ScalingPointsCr[20]; // [10][2]
    public byte NumCrPoints;
    public fixed byte ArCoeffsY[24];
    public fixed byte ArCoeffsCb[25];
    public fixed byte ArCoeffsCr[25];
    public byte CbMult;
    public byte CbLumaMult;
    public byte CrMult;
    public byte CrLumaMult;
    public byte Reserved8Bits;
    public short CbOffset;
    public short CrOffset;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DXVA_PicParams_AV1
{
    public uint Width;
    public uint Height;
    public uint MaxWidth;
    public uint MaxHeight;

    public byte CurrPicTextureIndex;
    public byte SuperresDenom;
    public byte BitDepth;
    public byte SeqProfile;

    public DXVA_PicParams_AV1_Tiles Tiles;
    public uint CodingParamToolFlags;
    public byte FormatAndPictureInfoFlags;

    public byte PrimaryRefFrame;
    public byte OrderHint;
    public byte OrderHintBits;

    public fixed byte FrameRefsRaw[7 * 36]; // 7 * DXVA_PicEntry_AV1 (252 bytes)
    public fixed byte RefFrameMapTextureIndex[8];

    public DXVA_PicParams_AV1_LoopFilter LoopFilter;
    public DXVA_PicParams_AV1_Quantization Quantization;
    public DXVA_PicParams_AV1_Cdef Cdef;
    public byte InterpFilter;
    public DXVA_PicParams_AV1_Segmentation Segmentation;
    public DXVA_PicParams_AV1_FilmGrain FilmGrain;

    public uint Reserved32Bits;
    public uint StatusReportFeedbackNumber;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref DXVA_PicEntry_AV1 GetFrameRef(int index)
    {
        fixed (byte* p = FrameRefsRaw)
            return ref ((DXVA_PicEntry_AV1*)p)[index];
    }
}

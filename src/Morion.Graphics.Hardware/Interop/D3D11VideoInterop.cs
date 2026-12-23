using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.Interop;

/// <summary>Windows Direct3D 11 Video / Compute COM 介面 IID、常數與結構（對齊 <c>d3d11.h</c>）。</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class D3D11VideoInterop
{
    public static readonly Guid VideoDeviceIid = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
    public static readonly Guid VideoContextIid = new("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4");
    public static readonly Guid DxvaNoEncryptGuid = new("1b81beD0-a0c7-11d3-b984-00c04f2e73c5");

    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    public const uint D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800;
    public const uint D3D11_SDK_VERSION = 7;
    public const int D3D_DRIVER_TYPE_UNKNOWN = 0;

    public const uint D3D11_USAGE_DEFAULT = 0;
    public const uint D3D11_USAGE_DYNAMIC = 2;
    public const uint D3D11_USAGE_STAGING = 3;
    public const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
    public const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
    public const uint D3D11_BIND_UNORDERED_ACCESS = 0x80;
    public const uint D3D11_BIND_DECODER = 0x200;
    public const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
    public const uint D3D11_CPU_ACCESS_READ = 0x20000;
    public const uint D3D11_MAP_READ = 1;
    public const uint D3D11_MAP_WRITE_DISCARD = 4;

    public const uint D3D11_VDOV_DIMENSION_TEXTURE2D = 1;
    public const uint D3D11_SRV_DIMENSION_TEXTURE2D = 4;
    public const uint D3D11_SRV_DIMENSION_TEXTURE2DARRAY = 5;
    public const uint D3D11_UAV_DIMENSION_TEXTURE2D = 4;

    public const uint D3D11_VIDEO_DECODER_BUFFER_PICTURE_PARAMETERS = 0;
    public const uint D3D11_VIDEO_DECODER_BUFFER_SLICE_CONTROL = 5;
    public const uint D3D11_VIDEO_DECODER_BUFFER_BITSTREAM = 6;

    [LibraryImport("d3dcompiler_47.dll")]
    public static partial int D3DCompile(
        byte* pSrcData, nuint srcDataSize, byte* pSourceName,
        nint pDefines, nint pInclude, byte* pEntrypoint, byte* pTarget,
        uint flags1, uint flags2, out nint ppCode, out nint ppErrorMsgs);

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public nint pData;
        public uint RowPitch, DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIDEO_DECODER_DESC
    {
        public Guid Guid;
        public uint SampleWidth;
        public uint SampleHeight;
        public uint OutputFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIDEO_DECODER_CONFIG
    {
        public Guid GuidConfigBitstreamEncryption;
        public Guid GuidConfigMBcontrolEncryption;
        public Guid GuidConfigResidDiffEncryption;
        public uint ConfigBitstreamRaw;
        public uint ConfigMBcontrolRasterOrder;
        public uint ConfigResidDiffHost;
        public uint ConfigSpatialResid8;
        public uint ConfigResid8Subtraction;
        public uint ConfigSpatialHost8or9Clipping;
        public uint ConfigSpatialResidInterleaved;
        public uint ConfigIntraResidUnsigned;
        public uint ConfigResidDiffAccelerator;
        public uint ConfigHostInverseScan;
        public uint ConfigSpecificIDCT;
        public uint Config4GroupedCoefs;
        public ushort ConfigMinRenderTargetBuffCount;
        public ushort ConfigDecoderSpecific;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIDEO_DECODER_OUTPUT_VIEW_DESC
    {
        public Guid DecodeProfile;
        public uint ViewDimension;
        public uint ArraySlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_ENCRYPTED_BLOCK_INFO
    {
        public uint NumEncryptedBytesAtBeginning;
        public uint NumBytesInSkipPattern;
        public uint NumBytesInEncryptPattern;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIDEO_DECODER_BUFFER_DESC
    {
        public uint BufferType;
        public uint BufferIndex;
        public uint DataOffset;
        public uint DataSize;
        public uint FirstMBaddress;
        public uint NumMBsInBuffer;
        public uint Width;
        public uint Height;
        public uint Stride;
        public uint ReservedBits;
        public nint pIV;
        public uint IVSize;
        public int PartialEncryption;
        public D3D11_ENCRYPTED_BLOCK_INFO EncryptedBlockInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SHADER_RESOURCE_VIEW_DESC_TEX2DARRAY
    {
        public uint Format;
        public uint ViewDimension;
        public uint MostDetailedMip;
        public uint MipLevels;
        public uint FirstArraySlice;
        public uint ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_UNORDERED_ACCESS_VIEW_DESC_TEX2D
    {
        public uint Format;
        public uint ViewDimension;
        public uint MipSlice;
        public uint Pad0;
        public uint Pad1;
    }
}

using System.Runtime.InteropServices;

namespace Morion.Graphics.Hardware.Interop;

/// <summary>
/// Windows Direct3D 12 Core、Compute 與 Video Decode COM IID、C ABI vtable 索引與結構（對齊 <c>d3d12.h</c> / <c>d3d12video.h</c>）。
/// </summary>
internal static unsafe partial class D3D12VideoInterop
{
    public static readonly Guid DeviceIid = new("189819f1-1db6-4b57-be54-1821339b85f7");
    public static readonly Guid CommandQueueIid = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
    public static readonly Guid CommandAllocatorIid = new("6102dee4-af59-4b09-b999-b44d73f09b24");
    public static readonly Guid GraphicsCommandListIid = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
    public static readonly Guid FenceIid = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
    public static readonly Guid ResourceIid = new("696442be-a72e-4059-bc79-5b5c98040fad");
    public static readonly Guid RootSignatureIid = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
    public static readonly Guid PipelineStateIid = new("765a30f3-f624-4c6f-a828-ace948622445");
    public static readonly Guid DescriptorHeapIid = new("8efb471d-616c-4f49-90f7-127bb763fa51");
    public static readonly Guid VideoDeviceIid = new("1F052807-0B46-4ACC-8A89-364F793718A4");
    public static readonly Guid VideoDecoderIid = new("C59B6BDC-7720-4074-A136-17A156037470");
    public static readonly Guid VideoDecoderHeapIid = new("0946B7C9-EBF6-4047-BB73-8683E27DBB1F");
    public static readonly Guid VideoDecodeCommandListIid = new("3B60536E-AD29-4E64-A269-F853837E5E53");

    public const int D3D_FEATURE_LEVEL_11_0 = 0xb000;
    public const int D3D_FEATURE_LEVEL_12_0 = 0xc000;

    public const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
    public const int D3D12_COMMAND_LIST_TYPE_COPY = 3;
    public const int D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE = 4;

    public const int D3D12_HEAP_TYPE_DEFAULT = 1;
    public const int D3D12_HEAP_TYPE_UPLOAD = 2;
    public const int D3D12_HEAP_TYPE_READBACK = 3;

    public const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
    public const int D3D12_RESOURCE_DIMENSION_TEXTURE2D = 3;
    public const int D3D12_TEXTURE_LAYOUT_UNKNOWN = 0;
    public const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR = 1;

    public const uint D3D12_RESOURCE_FLAG_NONE = 0;
    public const uint D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS = 0x4;
    public const uint D3D12_RESOURCE_FLAG_VIDEO_DECODE_REFERENCE_ONLY = 0x40;

    public const uint D3D12_RESOURCE_STATE_COMMON = 0;
    public const uint D3D12_RESOURCE_STATE_UNORDERED_ACCESS = 0x8;
    public const uint D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE = 0x40;
    public const uint D3D12_RESOURCE_STATE_COPY_DEST = 0x400;
    public const uint D3D12_RESOURCE_STATE_COPY_SOURCE = 0x800;
    public const uint D3D12_RESOURCE_STATE_GENERIC_READ = 0x1 | 0x2 | 0x40 | 0x80 | 0x200 | 0x800;
    public const uint D3D12_RESOURCE_STATE_VIDEO_DECODE_READ = 0x10000;
    public const uint D3D12_RESOURCE_STATE_VIDEO_DECODE_WRITE = 0x20000;
    public const uint D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES = 0xFFFFFFFFu;

    public const int D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV = 0;
    public const uint D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE = 1;
    public const uint D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING = 0x1688u;
    public const uint D3D12_SRV_DIMENSION_TEXTURE2D = 4;
    public const uint D3D12_UAV_DIMENSION_TEXTURE2D = 4;
    public const int D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE = 0;
    public const int D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS = 1;
    public const int D3D12_DESCRIPTOR_RANGE_TYPE_SRV = 0;
    public const int D3D12_DESCRIPTOR_RANGE_TYPE_UAV = 1;
    public const uint D3D_ROOT_SIGNATURE_VERSION_1_0 = 1;

    public const int D3D12_FEATURE_VIDEO_DECODE_SUPPORT = 0;
    public const int D3D12_VIDEO_DECODE_ARGUMENT_TYPE_PICTURE_PARAMETERS = 0;
    public const int D3D12_VIDEO_DECODE_ARGUMENT_TYPE_SLICE_CONTROL = 2;
    public const uint D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED = 0x1;
    public const uint D3D12_VIDEO_DECODE_CONFIG_FLAG_REFERENCE_ONLY = 0x4;

    public const int D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX = 0;
    public const int D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT = 1;
    public const uint WAIT_OBJECT_0 = 0;
    public const uint INFINITE = 0xFFFFFFFFu;

    [LibraryImport("d3d12.dll")]
    public static partial int D3D12CreateDevice(nint pAdapter, int minimumFeatureLevel, in Guid riid, out nint ppDevice);

    [LibraryImport("d3d12.dll")]
    public static partial int D3D12SerializeRootSignature(D3D12_ROOT_SIGNATURE_DESC* pRootSignature, uint version, out nint ppBlob, out nint ppErrorBlob);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint CreateEventW(nint lpEventAttributes, int bManualReset, int bInitialState, nint lpName);

    [LibraryImport("kernel32.dll")]
    public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll")]
    public static partial int CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_RATIONAL { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_COMMAND_QUEUE_DESC
    {
        public int Type;
        public int Priority;
        public uint Flags;
        public uint NodeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_HEAP_PROPERTIES
    {
        public int Type;
        public int CPUPageProperty;
        public int MemoryPoolPreference;
        public uint CreationNodeMask;
        public uint VisibleNodeMask;

        public static D3D12_HEAP_PROPERTIES For(int type) => new() { Type = type, CreationNodeMask = 1, VisibleNodeMask = 1 };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RESOURCE_DESC
    {
        public int Dimension;
        public ulong Alignment;
        public ulong Width;
        public uint Height;
        public ushort DepthOrArraySize;
        public ushort MipLevels;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public int Layout;
        public uint Flags;

        public static D3D12_RESOURCE_DESC Buffer(ulong sizeBytes) => new()
        {
            Dimension = D3D12_RESOURCE_DIMENSION_BUFFER,
            Width = sizeBytes,
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = 0,
            SampleCount = 1,
            Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR
        };

        public static D3D12_RESOURCE_DESC Texture2D(uint width, uint height, uint format, uint flags = 0) => new()
        {
            Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width = width,
            Height = height,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = format,
            SampleCount = 1,
            Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags = flags
        };
    }

    // D3D12_RESOURCE_BARRIER (x64): Type(4) + Flags(4) + pResource(8) + Subresource(4) + StateBefore(4) + StateAfter(4) + Pad(4) = 32 bytes.
    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_RESOURCE_BARRIER
    {
        public int Type;
        public uint Flags;
        public nint pResource;
        public uint Subresource;
        public uint StateBefore;
        public uint StateAfter;
        public uint Padding;

        public static D3D12_RESOURCE_BARRIER Transition(nint resource, uint before, uint after, uint subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES) => new()
        {
            Type = 0,
            Flags = 0,
            pResource = resource,
            Subresource = subresource,
            StateBefore = before,
            StateAfter = after
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_SUBRESOURCE_FOOTPRINT
    {
        public uint Format, Width, Height, Depth, RowPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_PLACED_SUBRESOURCE_FOOTPRINT
    {
        public ulong Offset;
        public D3D12_SUBRESOURCE_FOOTPRINT Footprint;
    }

    // D3D12_TEXTURE_COPY_LOCATION (x64): pResource(8) + Type(4) + pad(4) + union(PlacedFootprint=32 bytes) = 48 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 48)]
    public struct D3D12_TEXTURE_COPY_LOCATION
    {
        [FieldOffset(0)] public nint pResource;
        [FieldOffset(8)] public int Type;
        [FieldOffset(16)] public D3D12_PLACED_SUBRESOURCE_FOOTPRINT PlacedFootprint;
        [FieldOffset(16)] public uint SubresourceIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_DESCRIPTOR_HEAP_DESC
    {
        public int Type;
        public uint NumDescriptors;
        public uint Flags;
        public uint NodeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_DESCRIPTOR_RANGE
    {
        public int RangeType;
        public uint NumDescriptors;
        public uint BaseShaderRegister;
        public uint RegisterSpace;
        public uint OffsetInDescriptorsFromTableStart;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_ROOT_DESCRIPTOR_TABLE
    {
        public uint NumDescriptorRanges;
        public uint Pad0;
        public nint pDescriptorRanges;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_ROOT_CONSTANTS
    {
        public uint ShaderRegister;
        public uint RegisterSpace;
        public uint Num32BitValues;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct D3D12_ROOT_PARAMETER
    {
        [FieldOffset(0)] public int ParameterType;
        [FieldOffset(8)] public D3D12_ROOT_DESCRIPTOR_TABLE DescriptorTable;
        [FieldOffset(8)] public D3D12_ROOT_CONSTANTS Constants;
        [FieldOffset(24)] public int ShaderVisibility;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct D3D12_ROOT_SIGNATURE_DESC
    {
        [FieldOffset(0)] public uint NumParameters;
        [FieldOffset(8)] public nint pParameters;
        [FieldOffset(16)] public uint NumStaticSamplers;
        [FieldOffset(24)] public nint pStaticSamplers;
        [FieldOffset(32)] public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    public struct D3D12_COMPUTE_PIPELINE_STATE_DESC
    {
        [FieldOffset(0)] public nint pRootSignature;
        [FieldOffset(8)] public nint CsBytecode;
        [FieldOffset(16)] public nuint CsBytecodeLength;
        [FieldOffset(24)] public uint NodeMask;
        [FieldOffset(48)] public uint Flags;
    }

    // Union starts at offset 16 (not 12) because D3D12_BUFFER_SRV.FirstElement is UINT64.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct D3D12_SHADER_RESOURCE_VIEW_DESC_TEX2D
    {
        [FieldOffset(0)] public uint Format;
        [FieldOffset(4)] public uint ViewDimension;
        [FieldOffset(8)] public uint Shader4ComponentMapping;
        [FieldOffset(16)] public uint MostDetailedMip;
        [FieldOffset(20)] public uint MipLevels;
        [FieldOffset(24)] public uint PlaneSlice;
        [FieldOffset(28)] public float ResourceMinLODClamp;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct D3D12_UNORDERED_ACCESS_VIEW_DESC_TEX2D
    {
        [FieldOffset(0)] public uint Format;
        [FieldOffset(4)] public uint ViewDimension;
        [FieldOffset(8)] public uint MipSlice;
        [FieldOffset(12)] public uint PlaneSlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODE_CONFIGURATION
    {
        public Guid DecodeProfile;
        public int BitstreamEncryption;
        public int InterlaceType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODER_DESC
    {
        public uint NodeMask;
        public D3D12_VIDEO_DECODE_CONFIGURATION Configuration;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODER_HEAP_DESC
    {
        public uint NodeMask;
        public D3D12_VIDEO_DECODE_CONFIGURATION Configuration;
        public uint DecodeWidth;
        public uint DecodeHeight;
        public uint Format;
        public DXGI_RATIONAL FrameRate;
        public uint BitRate;
        public uint MaxDecodePictureBufferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_FEATURE_DATA_VIDEO_DECODE_SUPPORT
    {
        public uint NodeIndex;
        public D3D12_VIDEO_DECODE_CONFIGURATION Configuration;
        public uint Width;
        public uint Height;
        public uint DecodeFormat;
        public DXGI_RATIONAL FrameRate;
        public uint BitRate;
        public uint SupportFlags;
        public uint ConfigurationFlags;
        public uint DecodeTier;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODE_FRAME_ARGUMENT
    {
        public int Type;
        public uint Size;
        public nint pData;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODE_REFERENCE_FRAMES
    {
        public uint NumTexture2Ds;
        public nint ppTexture2Ds;
        public nint pSubresources;
        public nint ppHeaps;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODE_COMPRESSED_BITSTREAM
    {
        public nint pBuffer;
        public ulong Offset;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODE_CONVERSION_ARGUMENTS
    {
        public int Enable;
        public nint pReferenceTexture2D;
        public uint ReferenceSubresource;
        public uint OutputColorSpace;
        public uint DecodeColorSpace;
    }

    // Unmanaged-blittable version for stackalloc / fixed pointer calls (zero GC alloc).
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct D3D12_VIDEO_DECODE_INPUT_STREAM_ARGUMENTS_RAW
    {
        public uint NumFrameArguments;
        public uint Pad0;
        public fixed byte FrameArgumentsRaw[10 * 16];
        public D3D12_VIDEO_DECODE_REFERENCE_FRAMES ReferenceFrames;
        public D3D12_VIDEO_DECODE_COMPRESSED_BITSTREAM CompressedBitstream;
        public nint pHeap;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D12_VIDEO_DECODE_OUTPUT_STREAM_ARGUMENTS
    {
        public nint pOutputTexture2D;
        public uint OutputSubresource;
        public D3D12_VIDEO_DECODE_CONVERSION_ARGUMENTS ConversionArguments;
    }
}

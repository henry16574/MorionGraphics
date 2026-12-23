using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Morion.Graphics.Hardware.Interop;

/// <summary>
/// Direct3D 11 批次渲染、共享 DXGI 表面、Direct2D 1.2 幾何實例化（Geometry Realization）與 HLSL 編譯之底層 COM vtable 互操作封裝。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class D3D11BatchInterop
{
    public static readonly Guid IID_IDXGISurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
    public static readonly Guid IID_ID2D1DeviceContext1 = new("d37f57e4-6908-459f-a199-e72f24f79987");
    public static readonly Guid IID_ID3D11DeviceContext1 = new("bb2c6faa-b5fb-4082-8e6b-388b8cfa90e1");

    public const uint DXGI_FORMAT_UNKNOWN = 0;
    public const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
    public const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
    public const uint DXGI_FORMAT_R8_UNORM = 61;
    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;

    public const uint D3D11_USAGE_DEFAULT = 0;
    public const uint D3D11_USAGE_IMMUTABLE = 1;
    public const uint D3D11_USAGE_DYNAMIC = 2;
    public const uint D3D11_USAGE_STAGING = 3;

    public const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
    public const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
    public const uint D3D11_BIND_RENDER_TARGET = 0x20;

    public const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
    public const uint D3D11_CPU_ACCESS_READ = 0x20000;
    public const uint D3D11_RESOURCE_MISC_BUFFER_STRUCTURED = 0x40;

    public const uint D3D11_MAP_READ = 1;
    public const uint D3D11_MAP_WRITE_DISCARD = 4;
    public const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

    public const uint D3D_SRV_DIMENSION_BUFFER = 1;
    public const uint D3D_SRV_DIMENSION_TEXTURE2D = 4;

    public const uint D3D11_BLEND_ZERO = 1;
    public const uint D3D11_BLEND_ONE = 2;
    public const uint D3D11_BLEND_INV_SRC_ALPHA = 6;
    public const uint D3D11_BLEND_OP_ADD = 1;
    public const byte D3D11_COLOR_WRITE_ENABLE_ALL = 0x0F;

    public const uint D3D11_FILL_SOLID = 3;
    public const uint D3D11_CULL_NONE = 1;

    public const uint D3D11_FILTER_MIN_MAG_MIP_POINT = 0;
    public const uint D3D11_FILTER_MIN_MAG_MIP_LINEAR = 0x15;
    public const uint D3D11_TEXTURE_ADDRESS_CLAMP = 3;
    public const uint D3D11_COMPARISON_NEVER = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SUBRESOURCE_DATA
    {
        public nint pSysMem;
        public uint SysMemPitch, SysMemSlicePitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SHADER_RESOURCE_VIEW_DESC
    {
        public uint Format;
        public uint ViewDimension;
        public uint Param0;
        public uint Param1;
        public uint Param2;
        public uint Param3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RENDER_TARGET_BLEND_DESC
    {
        public int BlendEnable;
        public uint SrcBlend;
        public uint DestBlend;
        public uint BlendOp;
        public uint SrcBlendAlpha;
        public uint DestBlendAlpha;
        public uint BlendOpAlpha;
        public byte RenderTargetWriteMask;
        private byte _pad0, _pad1, _pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BLEND_DESC
    {
        public int AlphaToCoverageEnable;
        public int IndependentBlendEnable;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget0;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget1;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget2;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget3;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget4;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget5;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget6;
        public D3D11_RENDER_TARGET_BLEND_DESC RenderTarget7;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RASTERIZER_DESC
    {
        public uint FillMode;
        public uint CullMode;
        public int FrontCounterClockwise;
        public int DepthBias;
        public float DepthBiasClamp;
        public float SlopeScaledDepthBias;
        public int DepthClipEnable;
        public int ScissorEnable;
        public int MultisampleEnable;
        public int AntialiasedLineEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_SAMPLER_DESC
    {
        public uint Filter;
        public uint AddressU;
        public uint AddressV;
        public uint AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy;
        public uint ComparisonFunc;
        public float BorderColor0;
        public float BorderColor1;
        public float BorderColor2;
        public float BorderColor3;
        public float MinLOD;
        public float MaxLOD;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIEWPORT
    {
        public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_RECT(int left, int top, int right, int bottom)
    {
        public int Left = left, Top = top, Right = right, Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BOX
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public nint pData;
        public uint RowPitch, DepthPitch;
    }

    [LibraryImport("d3dcompiler_47.dll")]
    private static partial int D3DCompile(
        byte* pSrcData, nuint srcDataSize, byte* pSourceName,
        nint pDefines, nint pInclude, byte* pEntrypoint, byte* pTarget,
        uint flags1, uint flags2, out nint ppCode, out nint ppErrorMsgs);

    /// <summary>將 HLSL 原始碼編譯為位元組陣列（可於行程層級快取，避免重複呼叫 D3DCompiler）。</summary>
    public static bool TryCompileHlslToBytes(string hlsl, string entry, string target, out byte[] bytecode, out string? error)
    {
        bytecode = [];
        error = null;
        byte[] srcBytes = Encoding.UTF8.GetBytes(hlsl);
        byte[] nameBytes = "morion_gpu.hlsl\0"u8.ToArray();
        byte[] entryBytes = Encoding.ASCII.GetBytes(entry + "\0");
        byte[] targetBytes = Encoding.ASCII.GetBytes(target + "\0");

        nint blob = 0, errBlob = 0;
        try
        {
            fixed (byte* pSrc = srcBytes, pName = nameBytes, pEntry = entryBytes, pTarget = targetBytes)
            {
                int hr = D3DCompile(pSrc, (nuint)srcBytes.Length, pName, 0, 0, pEntry, pTarget, 1u << 15 /* D3DCOMPILE_OPTIMIZATION_LEVEL3 */, 0, out blob, out errBlob);
                if (hr < 0 || blob == 0)
                {
                    string msg = errBlob != 0 ? Marshal.PtrToStringAnsi(BlobPtr(errBlob), (int)BlobSize(errBlob)) ?? string.Empty : string.Empty;
                    error = $"D3DCompile({entry}/{target}) failed 0x{hr:X8}: {msg}";
                    return false;
                }
            }

            nuint sz = BlobSize(blob);
            bytecode = GC.AllocateUninitializedArray<byte>((int)sz);
            fixed (byte* pDst = bytecode)
            {
                Buffer.MemoryCopy((void*)BlobPtr(blob), pDst, (long)sz, (long)sz);
            }
            return true;
        }
        finally
        {
            ComNative.ComRelease(errBlob);
            ComNative.ComRelease(blob);
        }
    }

    private static nint BlobPtr(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nint>)(*(nint**)blob)[3])(blob);
    private static nuint BlobSize(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nuint>)(*(nint**)blob)[4])(blob);

    // ID3D11Device vtable helpers
    public static int CreateBuffer(nint dev, in D3D11_BUFFER_DESC desc, D3D11_SUBRESOURCE_DATA* initData, out nint buf)
    {
        fixed (D3D11_BUFFER_DESC* pd = &desc)
        fixed (nint* pb = &buf)
            return ((delegate* unmanaged[Stdcall]<nint, D3D11_BUFFER_DESC*, D3D11_SUBRESOURCE_DATA*, nint*, int>)(*(nint**)dev)[3])(dev, pd, initData, pb);
    }

    public static int CreateTexture2D(nint dev, in D3D11_TEXTURE2D_DESC desc, D3D11_SUBRESOURCE_DATA* initData, out nint tex)
    {
        fixed (D3D11_TEXTURE2D_DESC* pd = &desc)
        fixed (nint* pt = &tex)
            return ((delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, D3D11_SUBRESOURCE_DATA*, nint*, int>)(*(nint**)dev)[5])(dev, pd, initData, pt);
    }

    public static int CreateShaderResourceView(nint dev, nint resource, D3D11_SHADER_RESOURCE_VIEW_DESC* desc, out nint srv)
    {
        fixed (nint* ps = &srv)
            return ((delegate* unmanaged[Stdcall]<nint, nint, D3D11_SHADER_RESOURCE_VIEW_DESC*, nint*, int>)(*(nint**)dev)[7])(dev, resource, desc, ps);
    }

    public static int CreateRenderTargetView(nint dev, nint resource, nint desc, out nint rtv)
    {
        fixed (nint* pr = &rtv)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)(*(nint**)dev)[9])(dev, resource, desc, pr);
    }

    public static int CreateVertexShader(nint dev, byte[] bytecode, out nint vs)
    {
        fixed (byte* p = bytecode)
        fixed (nint* pv = &vs)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)(*(nint**)dev)[12])(dev, (nint)p, (nuint)bytecode.Length, 0, pv);
    }

    public static int CreatePixelShader(nint dev, byte[] bytecode, out nint ps)
    {
        fixed (byte* p = bytecode)
        fixed (nint* pp = &ps)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)(*(nint**)dev)[15])(dev, (nint)p, (nuint)bytecode.Length, 0, pp);
    }

    public static int CreateBlendState(nint dev, in D3D11_BLEND_DESC desc, out nint bs)
    {
        fixed (D3D11_BLEND_DESC* pd = &desc)
        fixed (nint* pb = &bs)
            return ((delegate* unmanaged[Stdcall]<nint, D3D11_BLEND_DESC*, nint*, int>)(*(nint**)dev)[20])(dev, pd, pb);
    }

    public static int CreateRasterizerState(nint dev, in D3D11_RASTERIZER_DESC desc, out nint rs)
    {
        fixed (D3D11_RASTERIZER_DESC* pd = &desc)
        fixed (nint* pr = &rs)
            return ((delegate* unmanaged[Stdcall]<nint, D3D11_RASTERIZER_DESC*, nint*, int>)(*(nint**)dev)[22])(dev, pd, pr);
    }

    public static int CreateSamplerState(nint dev, in D3D11_SAMPLER_DESC desc, out nint ss)
    {
        fixed (D3D11_SAMPLER_DESC* pd = &desc)
        fixed (nint* ps = &ss)
            return ((delegate* unmanaged[Stdcall]<nint, D3D11_SAMPLER_DESC*, nint*, int>)(*(nint**)dev)[23])(dev, pd, ps);
    }

    // ID3D11DeviceContext vtable helpers
    public static void VSSetConstantBuffers(nint ctx, uint slot, uint count, nint* bufs) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)(*(nint**)ctx)[7])(ctx, slot, count, bufs);

    public static void PSSetShaderResources(nint ctx, uint slot, uint count, nint* srvs) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)(*(nint**)ctx)[8])(ctx, slot, count, srvs);

    public static void PSSetShader(nint ctx, nint ps) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)(*(nint**)ctx)[9])(ctx, ps, null, 0);

    public static void PSSetSamplers(nint ctx, uint slot, uint count, nint* samplers) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)(*(nint**)ctx)[10])(ctx, slot, count, samplers);

    public static void VSSetShader(nint ctx, nint vs) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)(*(nint**)ctx)[11])(ctx, vs, null, 0);

    public static void Draw(nint ctx, uint vertexCount, uint startVertex) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)(*(nint**)ctx)[13])(ctx, vertexCount, startVertex);

    public static int Map(nint ctx, nint res, uint subres, uint mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        fixed (D3D11_MAPPED_SUBRESOURCE* pm = &mapped)
            return ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)(*(nint**)ctx)[14])(ctx, res, subres, mapType, flags, pm);
    }

    public static void Unmap(nint ctx, nint res, uint subres) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(nint**)ctx)[15])(ctx, res, subres);

    public static void PSSetConstantBuffers(nint ctx, uint slot, uint count, nint* bufs) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)(*(nint**)ctx)[16])(ctx, slot, count, bufs);

    public static void IASetInputLayout(nint ctx, nint layout) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)(*(nint**)ctx)[17])(ctx, layout);

    public static void DrawInstanced(nint ctx, uint vertexCountPerInst, uint instCount, uint startVertex, uint startInst) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, void>)(*(nint**)ctx)[21])(ctx, vertexCountPerInst, instCount, startVertex, startInst);

    public static void IASetPrimitiveTopology(nint ctx, uint topology) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)(*(nint**)ctx)[24])(ctx, topology);

    public static void VSSetShaderResources(nint ctx, uint slot, uint count, nint* srvs) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)(*(nint**)ctx)[25])(ctx, slot, count, srvs);

    public static void OMSetRenderTargets(nint ctx, uint count, nint* rtvs, nint dsv) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)(*(nint**)ctx)[33])(ctx, count, rtvs, dsv);

    public static void OMSetBlendState(nint ctx, nint blendState, float* blendFactor4, uint sampleMask) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)(*(nint**)ctx)[35])(ctx, blendState, blendFactor4, sampleMask);

    public static void OMSetDepthStencilState(nint ctx, nint dss, uint stencilRef) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(nint**)ctx)[36])(ctx, dss, stencilRef);

    public static void RSSetState(nint ctx, nint rs) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)(*(nint**)ctx)[43])(ctx, rs);

    public static void RSSetViewports(nint ctx, uint count, D3D11_VIEWPORT* vps) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D11_VIEWPORT*, void>)(*(nint**)ctx)[44])(ctx, count, vps);

    public static void CopyResource(nint ctx, nint dst, nint src) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(nint**)ctx)[47])(ctx, dst, src);

    public static void UpdateSubresource(nint ctx, nint dst, uint subres, D3D11_BOX* box, nint srcData, uint srcRowPitch, uint srcDepthPitch) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, D3D11_BOX*, nint, uint, uint, void>)(*(nint**)ctx)[48])(ctx, dst, subres, box, srcData, srcRowPitch, srcDepthPitch);

    public static void ClearRenderTargetView(nint ctx, nint rtv, float* color4) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)(*(nint**)ctx)[50])(ctx, rtv, color4);

    public static void Flush(nint ctx) =>
        ((delegate* unmanaged[Stdcall]<nint, void>)(*(nint**)ctx)[111])(ctx);

    // ID3D11DeviceContext1 vtable[132]
    public static void ClearView(nint ctx1, nint view, float* color4, D3D11_RECT* rects, uint numRects) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, D3D11_RECT*, uint, void>)(*(nint**)ctx1)[132])(ctx1, view, color4, rects, numRects);

    // Direct2D 1.1 / 1.2 helpers
    public static void SolidBrushSetColor(nint brush, in D2D1D3D11Interop.D2D1_COLOR_F color)
    {
        fixed (D2D1D3D11Interop.D2D1_COLOR_F* pc = &color)
            ((delegate* unmanaged[Stdcall]<nint, D2D1D3D11Interop.D2D1_COLOR_F*, void>)(*(nint**)brush)[8])(brush, pc);
    }

    public static int DcCreateBitmapFromDxgiSurface(nint dc, nint dxgiSurface, in D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1 props, out nint bmp1)
    {
        fixed (D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1* pp = &props)
        fixed (nint* pb = &bmp1)
            return ((delegate* unmanaged[Stdcall]<nint, nint, D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1*, nint*, int>)(*(nint**)dc)[62])(dc, dxgiSurface, pp, pb);
    }

    public static int Dc1CreateFilledGeometryRealization(nint dc1, nint geometry, float flatteningTolerance, out nint realization)
    {
        fixed (nint* pr = &realization)
            return ((delegate* unmanaged[Stdcall]<nint, nint, float, nint*, int>)(*(nint**)dc1)[92])(dc1, geometry, flatteningTolerance, pr);
    }

    public static int Dc1CreateStrokedGeometryRealization(nint dc1, nint geometry, float flatteningTolerance, float strokeWidth, nint strokeStyle, out nint realization)
    {
        fixed (nint* pr = &realization)
            return ((delegate* unmanaged[Stdcall]<nint, nint, float, float, nint, nint*, int>)(*(nint**)dc1)[93])(dc1, geometry, flatteningTolerance, strokeWidth, strokeStyle, pr);
    }

    public static void Dc1DrawGeometryRealization(nint dc1, nint realization, nint brush) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(nint**)dc1)[94])(dc1, realization, brush);
}

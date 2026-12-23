using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Hardware;

/// <summary>
/// Windows Direct3D 11 + <c>d3dcompiler_47.dll</c> HLSL GPU SkSL 著色器編譯與執行器：
/// 將 <see cref="RuntimeShader"/> 的 SkSL 轉譯為 HLSL <c>ps_4_0</c>，並直接在 D3D11 硬體 GPU 渲染輸出至 <see cref="RgbaImage"/>。
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe partial class D3D11HlslSkslExecutor
{
    private const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
    private const uint D3D11_BIND_RENDER_TARGET = 0x20;
    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_USAGE_DYNAMIC = 2;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const uint D3D11_MAP_WRITE_DISCARD = 4;
    private const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;
    private const int MaxCachedShaders = 128;

    private sealed record CachedPixelShader(nint PixelShader, string[] UniformOrder);

    private static readonly Lock GpuSync = new();
    private static readonly Dictionary<string, CachedPixelShader> PsCache = new(StringComparer.Ordinal);
    private static nint _sharedDevice;
    private static nint _sharedContext;
    private static nint _sharedVs;
    private static int _cachedWidth;
    private static int _cachedHeight;
    private static nint _cachedRtTex;
    private static nint _cachedStgTex;
    private static nint _cachedRtv;
    private static nint _cachedCb;
    private static int _cachedCbSlots;

    private const string FullscreenVsHlsl = """
        float4 VSMain(uint id : SV_VertexID) : SV_Position
        {
            float2 uv = float2((id << 1) & 2, id & 2);
            return float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SUBRESOURCE_DATA
    {
        public nint pSysMem;
        public uint SysMemPitch, SysMemSlicePitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIEWPORT
    {
        public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public nint pData;
        public uint RowPitch, DepthPitch;
    }

    [LibraryImport("d3dcompiler_47.dll")]
    private static partial int D3DCompile(
        byte* pSrcData, nuint srcDataSize, byte* pSourceName,
        nint pDefines, nint pInclude, byte* pEntrypoint, byte* pTarget,
        uint flags1, uint flags2, out nint ppCode, out nint ppErrorMsgs);

    /// <summary>在共享快取 D3D11 硬體裝置上編譯並執行 <see cref="RuntimeShader"/> SkSL 著色器。</summary>
    public static bool TryExecuteSkslOnGpu(
        RuntimeShader shader,
        int width,
        int height,
        [NotNullWhen(true)] out RgbaImage? result,
        out string? error,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        result = null;
        error = null;
        if (!OperatingSystem.IsWindows()) { error = "WINDOWS_ONLY"; return false; }
        if (shader is null || width <= 0 || height <= 0 || string.IsNullOrWhiteSpace(shader.SkslSource) || shader.ChildShaders.Count > 0)
        {
            error = shader is null || width <= 0 || height <= 0 ? "INVALID_ARGS" : "SKSL_UNSUPPORTED_FOR_HLSL";
            return false;
        }

        lock (GpuSync)
        {
            ComNative.EnsureComInitialized();
            if (!EnsureSharedDeviceAndVs(out error))
            {
                return false;
            }

            if (!TryGetOrCompilePixelShader(shader, out CachedPixelShader? cachedPs, out error))
            {
                return false;
            }

            int slotCount = 1 + cachedPs.UniformOrder.Length;
            if (!EnsureCachedTargetsAndConstantBuffer(width, height, slotCount, out error))
            {
                ResetSharedGpuState();
                return false;
            }

            nint* cv = *(nint**)_sharedContext;
            if (!UpdateDynamicConstantBuffer(_sharedContext, cv, _cachedCb, shader, cachedPs.UniformOrder, width, height, offsetX, offsetY))
            {
                error = "MAP_CB_FAILED";
                ResetSharedGpuState();
                return false;
            }

            bool ok = ExecuteDrawAndReadback(_sharedContext, cv, _sharedVs, cachedPs.PixelShader, _cachedCb, _cachedRtTex, _cachedStgTex, _cachedRtv, width, height, out result, out error);
            if (!ok) ResetSharedGpuState();
            return ok;
        }
    }

    private static bool EnsureSharedDeviceAndVs(out string? error)
    {
        error = null;
        if (_sharedDevice != 0 && _sharedContext != 0 && _sharedVs != 0) return true;

        ResetSharedGpuState();
        if (ComNative.D3D11CreateDevice(0, D2D1D3D11Interop.D3D_DRIVER_TYPE_HARDWARE, 0,
            D2D1D3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT, null, 0,
            D2D1D3D11Interop.D3D11_SDK_VERSION, out _sharedDevice, out _, out _sharedContext) < 0 ||
            _sharedDevice == 0 || _sharedContext == 0)
        {
            error = "D3D11_DEVICE_UNAVAILABLE";
            ResetSharedGpuState();
            return false;
        }

        nint vsBlob = 0, vsErr = 0;
        try
        {
            if (!CompileHlsl(FullscreenVsHlsl, "VSMain", "vs_4_0", out vsBlob, out vsErr, out error))
            {
                ResetSharedGpuState();
                return false;
            }

            nint* dv = *(nint**)_sharedDevice;
            nint vs = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)dv[12])(
                _sharedDevice, BlobPtr(vsBlob), BlobSize(vsBlob), 0, &vs) < 0 || vs == 0)
            {
                error = "CREATE_VS_FAILED";
                ResetSharedGpuState();
                return false;
            }
            _sharedVs = vs;
            return true;
        }
        finally
        {
            ComNative.ComRelease(vsErr);
            ComNative.ComRelease(vsBlob);
        }
    }

    private static bool TryGetOrCompilePixelShader(
        RuntimeShader shader, [NotNullWhen(true)] out CachedPixelShader? cached, out string? error)
    {
        error = null;
        string key = shader.SkslSource!;
        if (PsCache.TryGetValue(key, out cached))
        {
            return true;
        }

        if (!SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Hlsl, out string psHlsl, out List<string> uniformOrder, out error))
            return false;

        nint psBlob = 0, psErr = 0;
        try
        {
            if (!CompileHlsl(psHlsl, "PSMain", "ps_4_0", out psBlob, out psErr, out error)) return false;

            nint* dv = *(nint**)_sharedDevice;
            nint ps = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)dv[15])(
                _sharedDevice, BlobPtr(psBlob), BlobSize(psBlob), 0, &ps) < 0 || ps == 0)
            {
                error = "CREATE_PS_FAILED";
                return false;
            }

            if (PsCache.Count >= MaxCachedShaders)
            {
                foreach (CachedPixelShader entry in PsCache.Values) ComNative.ComRelease(entry.PixelShader);
                PsCache.Clear();
            }

            cached = new CachedPixelShader(ps, [.. uniformOrder]);
            PsCache[key] = cached;
            return true;
        }
        finally
        {
            ComNative.ComRelease(psErr);
            ComNative.ComRelease(psBlob);
        }
    }

    private static bool EnsureCachedTargetsAndConstantBuffer(int width, int height, int slotCount, out string? error)
    {
        error = null;
        nint* dv = *(nint**)_sharedDevice;

        if (_cachedRtTex == 0 || _cachedStgTex == 0 || _cachedRtv == 0 || _cachedWidth != width || _cachedHeight != height)
        {
            ComNative.ComRelease(_cachedRtv); _cachedRtv = 0;
            ComNative.ComRelease(_cachedStgTex); _cachedStgTex = 0;
            ComNative.ComRelease(_cachedRtTex); _cachedRtTex = 0;
            _cachedWidth = 0;
            _cachedHeight = 0;

            var rtDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = D2D1D3D11Interop.DXGI_FORMAT_R8G8B8A8_UNORM, SampleCount = 1,
                Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_RENDER_TARGET
            };
            nint rtTex = 0, stgTex = 0, rtv = 0;
            if (((delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_sharedDevice, &rtDesc, 0, &rtTex) < 0)
            { error = "CREATE_RT_FAILED"; return false; }
            _cachedRtTex = rtTex;

            var stgDesc = rtDesc;
            stgDesc.Usage = D3D11_USAGE_STAGING;
            stgDesc.BindFlags = 0;
            stgDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (((delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(_sharedDevice, &stgDesc, 0, &stgTex) < 0)
            { error = "CREATE_STAGING_FAILED"; return false; }
            _cachedStgTex = stgTex;

            if (((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)dv[9])(_sharedDevice, _cachedRtTex, 0, &rtv) < 0)
            { error = "CREATE_RTV_FAILED"; return false; }
            _cachedRtv = rtv;

            _cachedWidth = width;
            _cachedHeight = height;
        }

        if (_cachedCb == 0 || _cachedCbSlots < slotCount)
        {
            ComNative.ComRelease(_cachedCb); _cachedCb = 0;
            _cachedCbSlots = Math.Max(4, slotCount);
            var cbDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(_cachedCbSlots * 16),
                Usage = D3D11_USAGE_DYNAMIC,
                BindFlags = D3D11_BIND_CONSTANT_BUFFER,
                CPUAccessFlags = D3D11_CPU_ACCESS_WRITE
            };
            nint cb = 0;
            if (((delegate* unmanaged[Stdcall]<nint, D3D11_BUFFER_DESC*, nint, nint*, int>)dv[3])(_sharedDevice, &cbDesc, 0, &cb) < 0)
            { error = "CREATE_CB_FAILED"; _cachedCbSlots = 0; return false; }
            _cachedCb = cb;
        }

        return true;
    }

    private static bool UpdateDynamicConstantBuffer(
        nint d3dContext, nint* cv, nint cb, RuntimeShader shader, ReadOnlySpan<string> uniformOrder,
        int width, int height, float offsetX, float offsetY)
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)cv[14])(
            d3dContext, cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped) < 0)
        {
            return false;
        }

        try
        {
            float* dst = (float*)mapped.pData;
            dst[0] = offsetX; dst[1] = offsetY; dst[2] = width; dst[3] = height;
            for (int i = 0; i < uniformOrder.Length; i++)
            {
                string uName = uniformOrder[i];
                int baseIdx = (i + 1) * 4;
                if (shader.VecUniforms.TryGetValue(uName, out ColorF vec))
                {
                    dst[baseIdx] = vec.R; dst[baseIdx + 1] = vec.G; dst[baseIdx + 2] = vec.B; dst[baseIdx + 3] = vec.A;
                }
                else if (shader.FloatUniforms.TryGetValue(uName, out float flt))
                {
                    dst[baseIdx] = flt; dst[baseIdx + 1] = 0f; dst[baseIdx + 2] = 0f; dst[baseIdx + 3] = 0f;
                }
                else
                {
                    dst[baseIdx] = 0f; dst[baseIdx + 1] = 0f; dst[baseIdx + 2] = 0f; dst[baseIdx + 3] = 0f;
                }
            }
            return true;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)cv[15])(d3dContext, cb, 0);
        }
    }

    private static bool ExecuteDrawAndReadback(
        nint d3dContext, nint* cv, nint vs, nint ps, nint cb, nint rtTex, nint stgTex, nint rtv,
        int width, int height, [NotNullWhen(true)] out RgbaImage? result, out string? error)
    {
        result = null;
        error = null;

        // 全螢幕覆寫（Blend 關閉），無需預先 ClearRenderTargetView
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)cv[33])(d3dContext, 1, &rtv, 0);

        var vp = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D11_VIEWPORT*, void>)cv[44])(d3dContext, 1, &vp);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)cv[17])(d3dContext, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)cv[24])(d3dContext, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)cv[11])(d3dContext, vs, null, 0);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)cv[9])(d3dContext, ps, null, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)cv[16])(d3dContext, 0, 1, &cb);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)cv[13])(d3dContext, 3, 0);

        nint nullRtv = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)cv[33])(d3dContext, 1, &nullRtv, 0);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)cv[47])(d3dContext, stgTex, rtTex);

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)cv[14])(
            d3dContext, stgTex, 0, D3D11_MAP_READ, 0, &mapped) < 0)
        { error = "MAP_FAILED"; return false; }

        try
        {
            byte[] rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
            byte* srcBase = (byte*)mapped.pData;
            fixed (byte* pDstBase = rgba)
            {
                int rowBytes = width * 4;
                if (mapped.RowPitch == (uint)rowBytes)
                {
                    long total = (long)rowBytes * height;
                    Buffer.MemoryCopy(srcBase, pDstBase, total, total);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(srcBase + (y * mapped.RowPitch), pDstBase + (y * rowBytes), rowBytes, rowBytes);
                    }
                }
            }
            result = new RgbaImage(width, height, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
            return true;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)cv[15])(d3dContext, stgTex, 0);
        }
    }

    private static void ResetSharedGpuState()
    {
        foreach (CachedPixelShader entry in PsCache.Values) ComNative.ComRelease(entry.PixelShader);
        PsCache.Clear();
        ComNative.ComRelease(_cachedCb); _cachedCb = 0; _cachedCbSlots = 0;
        ComNative.ComRelease(_cachedRtv); _cachedRtv = 0;
        ComNative.ComRelease(_cachedStgTex); _cachedStgTex = 0;
        ComNative.ComRelease(_cachedRtTex); _cachedRtTex = 0;
        _cachedWidth = 0;
        _cachedHeight = 0;
        ComNative.ComRelease(_sharedVs); _sharedVs = 0;
        ComNative.ComRelease(_sharedContext); _sharedContext = 0;
        ComNative.ComRelease(_sharedDevice); _sharedDevice = 0;
    }

    internal static bool TryExecuteOnDevice(
        nint d3dDevice, nint d3dContext, RuntimeShader shader,
        int width, int height, float offsetX, float offsetY,
        [NotNullWhen(true)] out RgbaImage? result, out string? error)
    {
        result = null;
        error = null;
        if (d3dDevice == 0 || d3dContext == 0 || string.IsNullOrWhiteSpace(shader.SkslSource) || shader.ChildShaders.Count > 0)
        {
            error = "SKSL_UNSUPPORTED_FOR_HLSL";
            return false;
        }

        if (!SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Hlsl, out string psHlsl, out List<string> uniformOrder, out error))
            return false;

        _ = d3dDevice; _ = d3dContext;

        nint vsBlob = 0, psBlob = 0, vsErr = 0, psErr = 0;
        nint vs = 0, ps = 0, cb = 0, rtTex = 0, stgTex = 0, rtv = 0;
        try
        {
            if (!CompileHlsl(FullscreenVsHlsl, "VSMain", "vs_4_0", out vsBlob, out vsErr, out error)) return false;
            if (!CompileHlsl(psHlsl, "PSMain", "ps_4_0", out psBlob, out psErr, out error)) return false;

            nint* dv = *(nint**)d3dDevice;
            nint* cv = *(nint**)d3dContext;

            nint vsPtr = BlobPtr(vsBlob), psPtr = BlobPtr(psBlob);
            nuint vsSz = BlobSize(vsBlob), psSz = BlobSize(psBlob);

            if (((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)dv[12])(d3dDevice, vsPtr, vsSz, 0, &vs) < 0)
            { error = "CREATE_VS_FAILED"; return false; }
            if (((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)dv[15])(d3dDevice, psPtr, psSz, 0, &ps) < 0)
            { error = "CREATE_PS_FAILED"; return false; }

            // Pack constant buffer: _morion_rect + uniformOrder (1 float4 slot each)
            int slotCount = 1 + uniformOrder.Count;
            float[] cbData = new float[slotCount * 4];
            cbData[0] = offsetX; cbData[1] = offsetY; cbData[2] = width; cbData[3] = height;
            for (int i = 0; i < uniformOrder.Count; i++)
            {
                string uName = uniformOrder[i];
                int baseIdx = (i + 1) * 4;
                if (shader.VecUniforms.TryGetValue(uName, out ColorF vec))
                {
                    cbData[baseIdx] = vec.R; cbData[baseIdx + 1] = vec.G; cbData[baseIdx + 2] = vec.B; cbData[baseIdx + 3] = vec.A;
                }
                else if (shader.FloatUniforms.TryGetValue(uName, out float flt))
                {
                    cbData[baseIdx] = flt;
                }
            }

            fixed (float* pCb = cbData)
            {
                var cbDesc = new D3D11_BUFFER_DESC
                {
                    ByteWidth = (uint)(cbData.Length * 4), Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_CONSTANT_BUFFER
                };
                var cbInit = new D3D11_SUBRESOURCE_DATA { pSysMem = (nint)pCb };
                if (((delegate* unmanaged[Stdcall]<nint, D3D11_BUFFER_DESC*, D3D11_SUBRESOURCE_DATA*, nint*, int>)dv[3])(d3dDevice, &cbDesc, &cbInit, &cb) < 0)
                { error = "CREATE_CB_FAILED"; return false; }
            }

            var rtDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = D2D1D3D11Interop.DXGI_FORMAT_R8G8B8A8_UNORM, SampleCount = 1,
                Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_RENDER_TARGET
            };
            if (((delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(d3dDevice, &rtDesc, 0, &rtTex) < 0)
            { error = "CREATE_RT_FAILED"; return false; }

            var stgDesc = rtDesc;
            stgDesc.Usage = D3D11_USAGE_STAGING;
            stgDesc.BindFlags = 0;
            stgDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (((delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)dv[5])(d3dDevice, &stgDesc, 0, &stgTex) < 0)
            { error = "CREATE_STAGING_FAILED"; return false; }

            if (((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)dv[9])(d3dDevice, rtTex, 0, &rtv) < 0)
            { error = "CREATE_RTV_FAILED"; return false; }

            // 全螢幕覆寫（Blend 關閉），無需預先 ClearRenderTargetView
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)cv[33])(d3dContext, 1, &rtv, 0);

            var vp = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
            ((delegate* unmanaged[Stdcall]<nint, uint, D3D11_VIEWPORT*, void>)cv[44])(d3dContext, 1, &vp);
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)cv[17])(d3dContext, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)cv[24])(d3dContext, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)cv[11])(d3dContext, vs, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)cv[9])(d3dContext, ps, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)cv[16])(d3dContext, 0, 1, &cb);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)cv[13])(d3dContext, 3, 0);

            // Unbind RTV and readback staging
            nint nullRtv = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)cv[33])(d3dContext, 1, &nullRtv, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)cv[47])(d3dContext, stgTex, rtTex);

            D3D11_MAPPED_SUBRESOURCE mapped;
            if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)cv[14])(
                d3dContext, stgTex, 0, D3D11_MAP_READ, 0, &mapped) < 0)
            { error = "MAP_FAILED"; return false; }

            try
            {
                byte[] rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
                byte* srcBase = (byte*)mapped.pData;
                fixed (byte* pDstBase = rgba)
                {
                    int rowBytes = width * 4;
                    if (mapped.RowPitch == (uint)rowBytes)
                    {
                        long total = (long)rowBytes * height;
                        Buffer.MemoryCopy(srcBase, pDstBase, total, total);
                    }
                    else
                    {
                        for (int y = 0; y < height; y++)
                        {
                            Buffer.MemoryCopy(srcBase + (y * mapped.RowPitch), pDstBase + (y * rowBytes), rowBytes, rowBytes);
                        }
                    }
                }
                result = new RgbaImage(width, height, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
                return true;
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)cv[15])(d3dContext, stgTex, 0);
            }
        }
        finally
        {
            ComNative.ComRelease(rtv);
            ComNative.ComRelease(stgTex);
            ComNative.ComRelease(rtTex);
            ComNative.ComRelease(cb);
            ComNative.ComRelease(ps);
            ComNative.ComRelease(vs);
            ComNative.ComRelease(psErr);
            ComNative.ComRelease(vsErr);
            ComNative.ComRelease(psBlob);
            ComNative.ComRelease(vsBlob);
        }
    }

    private static bool CompileHlsl(string hlsl, string entry, string target, out nint blob, out nint errBlob, out string? error)
    {
        error = null;
        byte[] srcBytes = Encoding.UTF8.GetBytes(hlsl);
        byte[] nameBytes = "sksl_shader.hlsl\0"u8.ToArray();
        byte[] entryBytes = Encoding.ASCII.GetBytes(entry + "\0");
        byte[] targetBytes = Encoding.ASCII.GetBytes(target + "\0");

        fixed (byte* pSrc = srcBytes, pName = nameBytes, pEntry = entryBytes, pTarget = targetBytes)
        {
            int hr = D3DCompile(pSrc, (nuint)srcBytes.Length, pName, 0, 0, pEntry, pTarget, 1 << 15 /* OptimizationLevel3 */, 0, out blob, out errBlob);
            if (hr < 0 || blob == 0)
            {
                string msg = errBlob != 0 ? Marshal.PtrToStringAnsi(BlobPtr(errBlob), (int)BlobSize(errBlob)) ?? "" : "";
                error = $"HLSL_COMPILE_FAILED(0x{hr:X8}): {msg}";
                return false;
            }
            return true;
        }
    }

    private static nint BlobPtr(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nint>)(*(nint**)blob)[3])(blob);
    private static nuint BlobSize(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nuint>)(*(nint**)blob)[4])(blob);
}

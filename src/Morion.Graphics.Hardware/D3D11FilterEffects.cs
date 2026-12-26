using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Hardware;

/// <summary>
/// Direct3D 11 HLSL GPU 影像濾鏡管線（零 CPU BGRA/RGBA 轉置與零 LOH 配置）：
/// 支援硬體 4×5 色彩矩陣（<c>PSColorMatrix</c>）與分離式線性取樣高斯模糊（<c>PSBlurH</c> + <c>PSBlurV</c>），
/// 直接以 <c>R8G8B8A8_UNORM</c> 上傳與 Staging Readback 回傳至呼叫端緩衝區。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class D3D11FilterEffects : IDisposable
{
    public const float MaxSupportedBlurSigma = 16f;
    private const int MaxBlurRadius = 48;
    private const int MaxBilinearPairs = 24;

    private static readonly Lock CompileLock = new();
    private static byte[]? _vsBytecode;
    private static byte[]? _psColorMatrixBytecode;
    private static byte[]? _psBlurHLinearBytecode;
    private static byte[]? _psBlurHExactPremulBytecode;
    private static byte[]? _psBlurVLinearBytecode;

    private const string FilterHlsl = """
        float4 VSMain(uint id : SV_VertexID) : SV_Position
        {
            float2 uv = float2((id << 1) & 2, id & 2);
            return float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
        }

        cbuffer ColorMatrixCB : register(b0)
        {
            float4 Row0;
            float4 Row1;
            float4 Row2;
            float4 Row3;
            float4 Bias;
        };

        cbuffer BlurCB : register(b0)
        {
            float4 Params;
            uint4 Counts;
            float4 Center;
            float4 Pairs[24];
            float4 DiscreteWeights[12];
        };

        Texture2D<float4> SrcTex : register(t0);
        SamplerState LinearClamp : register(s0);

        float4 PSColorMatrix(float4 pos : SV_Position) : SV_Target
        {
            float4 c = SrcTex.Load(int3((int2)pos.xy, 0));
            float4 o = float4(
                dot(c, Row0) + Bias.x,
                dot(c, Row1) + Bias.y,
                dot(c, Row2) + Bias.z,
                dot(c, Row3) + Bias.w);
            return saturate(o);
        }

        float4 PSBlurHLinear(float4 pos : SV_Position) : SV_Target
        {
            float2 uv = pos.xy * Params.xy;
            float4 acc = SrcTex.SampleLevel(LinearClamp, uv, 0) * Center.x;
            uint count = Counts.x;
            [loop]
            for (uint i = 0; i < count; i++)
            {
                float2 p = Pairs[i].xy;
                float du = p.x * Params.x;
                acc += (SrcTex.SampleLevel(LinearClamp, float2(uv.x + du, uv.y), 0)
                      + SrcTex.SampleLevel(LinearClamp, float2(uv.x - du, uv.y), 0)) * p.y;
            }
            return float4(acc.rgb, 1.0);
        }

        float4 PSBlurHExactPremul(float4 pos : SV_Position) : SV_Target
        {
            int2 xy = (int2)pos.xy;
            int maxX = (int)Params.z;
            float4 c0 = SrcTex.Load(int3(xy, 0));
            float4 acc = float4(c0.rgb * c0.a, c0.a) * Center.x;
            uint radius = Counts.y;
            [loop]
            for (uint k = 1; k <= radius; k++)
            {
                uint idx = k - 1;
                float4 w4 = DiscreteWeights[idx >> 2];
                float w = ((idx & 2) == 0)
                    ? (((idx & 1) == 0) ? w4.x : w4.y)
                    : (((idx & 1) == 0) ? w4.z : w4.w);
                float4 cp = SrcTex.Load(int3(min(xy.x + (int)k, maxX), xy.y, 0));
                float4 cm = SrcTex.Load(int3(max(xy.x - (int)k, 0), xy.y, 0));
                acc += (float4(cp.rgb * cp.a, cp.a) + float4(cm.rgb * cm.a, cm.a)) * w;
            }
            return acc;
        }

        float4 PSBlurVLinear(float4 pos : SV_Position) : SV_Target
        {
            float2 uv = pos.xy * Params.xy;
            float4 acc = SrcTex.SampleLevel(LinearClamp, uv, 0) * Center.x;
            uint count = Counts.x;
            [loop]
            for (uint i = 0; i < count; i++)
            {
                float2 p = Pairs[i].xy;
                float dv = p.x * Params.y;
                acc += (SrcTex.SampleLevel(LinearClamp, float2(uv.x, uv.y + dv), 0)
                      + SrcTex.SampleLevel(LinearClamp, float2(uv.x, uv.y - dv), 0)) * p.y;
            }
            float a = saturate(acc.a);
            float3 rgb = a > 1e-5 ? saturate(acc.rgb / a) : float3(0.0, 0.0, 0.0);
            return float4(rgb, a);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurCbData
    {
        public float InvW, InvH, MaxX, MaxY;
        public uint PairCount, Radius, Pad0, Pad1;
        public float CenterWeight, CPad0, CPad1, CPad2;
        public fixed float Pairs[MaxBilinearPairs * 4];
        public fixed float DiscreteWeights[MaxBlurRadius];
    }

    private readonly nint _device;
    private readonly nint _context;
    private readonly NativeMemoryPressureTracker _memoryPressure = new();

    private nint _vs;
    private nint _psColorMatrix;
    private nint _psBlurHLinear;
    private nint _psBlurHExactPremul;
    private nint _psBlurVLinear;
    private nint _rsNoCull;
    private nint _samplerLinearClamp;
    private nint _colorMatrixCb;
    private nint _blurCb;

    private int _texW;
    private int _texH;
    private nint _srcTex;
    private nint _srcSrv;
    private nint _outTex;
    private nint _outRtv;
    private nint _stgTex;
    private nint _midTex;
    private nint _midRtv;
    private nint _midSrv;

    private float _cachedSigma = -1f;
    private BlurCbData _cachedBlurCb;
    private bool _disposed;

    private D3D11FilterEffects(nint device, nint context)
    {
        _device = device;
        _context = context;
    }

    /// <summary>於指定 D3D11 裝置建立硬體影像濾鏡管線。</summary>
    public static D3D11FilterEffects? TryCreate(nint d3dDevice, nint d3dContext)
    {
        if (d3dDevice == 0 || d3dContext == 0) return null;
        if (!EnsureCompiledShaders()) return null;

        var fx = new D3D11FilterEffects(d3dDevice, d3dContext);
        if (!fx.Initialize())
        {
            fx.Dispose();
            return null;
        }
        return fx;
    }

    private static bool EnsureCompiledShaders()
    {
        if (_vsBytecode is not null &&
            _psColorMatrixBytecode is not null &&
            _psBlurHLinearBytecode is not null &&
            _psBlurHExactPremulBytecode is not null &&
            _psBlurVLinearBytecode is not null)
            return true;

        lock (CompileLock)
        {
            if (_vsBytecode is not null &&
                _psColorMatrixBytecode is not null &&
                _psBlurHLinearBytecode is not null &&
                _psBlurHExactPremulBytecode is not null &&
                _psBlurVLinearBytecode is not null)
                return true;

            if (!D3D11BatchInterop.TryCompileHlslToBytes(FilterHlsl, "VSMain", "vs_5_0", out byte[] vs, out _)) return false;
            if (!D3D11BatchInterop.TryCompileHlslToBytes(FilterHlsl, "PSColorMatrix", "ps_5_0", out byte[] cm, out _)) return false;
            if (!D3D11BatchInterop.TryCompileHlslToBytes(FilterHlsl, "PSBlurHLinear", "ps_5_0", out byte[] bhLin, out _)) return false;
            if (!D3D11BatchInterop.TryCompileHlslToBytes(FilterHlsl, "PSBlurHExactPremul", "ps_5_0", out byte[] bhEx, out _)) return false;
            if (!D3D11BatchInterop.TryCompileHlslToBytes(FilterHlsl, "PSBlurVLinear", "ps_5_0", out byte[] bvLin, out _)) return false;

            _vsBytecode = vs;
            _psColorMatrixBytecode = cm;
            _psBlurHLinearBytecode = bhLin;
            _psBlurHExactPremulBytecode = bhEx;
            _psBlurVLinearBytecode = bvLin;
            return true;
        }
    }

    private bool Initialize()
    {
        if (D3D11BatchInterop.CreateVertexShader(_device, _vsBytecode!, out _vs) < 0) return false;
        if (D3D11BatchInterop.CreatePixelShader(_device, _psColorMatrixBytecode!, out _psColorMatrix) < 0) return false;
        if (D3D11BatchInterop.CreatePixelShader(_device, _psBlurHLinearBytecode!, out _psBlurHLinear) < 0) return false;
        if (D3D11BatchInterop.CreatePixelShader(_device, _psBlurHExactPremulBytecode!, out _psBlurHExactPremul) < 0) return false;
        if (D3D11BatchInterop.CreatePixelShader(_device, _psBlurVLinearBytecode!, out _psBlurVLinear) < 0) return false;

        var rsDesc = new D3D11BatchInterop.D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11BatchInterop.D3D11_FILL_SOLID,
            CullMode = D3D11BatchInterop.D3D11_CULL_NONE,
            DepthClipEnable = 1
        };
        if (D3D11BatchInterop.CreateRasterizerState(_device, in rsDesc, out _rsNoCull) < 0) return false;

        var sampDesc = new D3D11BatchInterop.D3D11_SAMPLER_DESC
        {
            Filter = D3D11BatchInterop.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11BatchInterop.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11BatchInterop.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11BatchInterop.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11BatchInterop.D3D11_COMPARISON_NEVER,
            MaxLOD = float.MaxValue
        };
        if (D3D11BatchInterop.CreateSamplerState(_device, in sampDesc, out _samplerLinearClamp) < 0) return false;

        var cmCbDesc = new D3D11BatchInterop.D3D11_BUFFER_DESC
        {
            ByteWidth = 80,
            Usage = D3D11BatchInterop.D3D11_USAGE_DYNAMIC,
            BindFlags = D3D11BatchInterop.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = D3D11BatchInterop.D3D11_CPU_ACCESS_WRITE
        };
        if (D3D11BatchInterop.CreateBuffer(_device, in cmCbDesc, null, out _colorMatrixCb) < 0) return false;

        var blurCbDesc = new D3D11BatchInterop.D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(BlurCbData),
            Usage = D3D11BatchInterop.D3D11_USAGE_DYNAMIC,
            BindFlags = D3D11BatchInterop.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = D3D11BatchInterop.D3D11_CPU_ACCESS_WRITE
        };
        if (D3D11BatchInterop.CreateBuffer(_device, in blurCbDesc, null, out _blurCb) < 0) return false;

        return true;
    }

    private bool EnsureTextures(int w, int h, bool needIntermediate)
    {
        if (_texW != w || _texH != h || _srcTex == 0 || _outTex == 0 || _stgTex == 0)
        {
            ReleaseTextures();

            var srcDesc = new D3D11BatchInterop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = D3D11BatchInterop.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleCount = 1,
                Usage = D3D11BatchInterop.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11BatchInterop.D3D11_BIND_SHADER_RESOURCE
            };
            if (D3D11BatchInterop.CreateTexture2D(_device, in srcDesc, null, out _srcTex) < 0 ||
                D3D11BatchInterop.CreateShaderResourceView(_device, _srcTex, null, out _srcSrv) < 0)
            {
                ReleaseTextures();
                return false;
            }

            var outDesc = srcDesc;
            outDesc.BindFlags = D3D11BatchInterop.D3D11_BIND_RENDER_TARGET;
            if (D3D11BatchInterop.CreateTexture2D(_device, in outDesc, null, out _outTex) < 0 ||
                D3D11BatchInterop.CreateRenderTargetView(_device, _outTex, 0, out _outRtv) < 0)
            {
                ReleaseTextures();
                return false;
            }

            var stgDesc = srcDesc;
            stgDesc.Usage = D3D11BatchInterop.D3D11_USAGE_STAGING;
            stgDesc.BindFlags = 0;
            stgDesc.CPUAccessFlags = D3D11BatchInterop.D3D11_CPU_ACCESS_READ;
            if (D3D11BatchInterop.CreateTexture2D(_device, in stgDesc, null, out _stgTex) < 0)
            {
                ReleaseTextures();
                return false;
            }

            _texW = w;
            _texH = h;
            _memoryPressure.Update((long)w * h * 12);
        }

        if (needIntermediate && _midTex == 0)
        {
            var midDesc = new D3D11BatchInterop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = D3D11BatchInterop.DXGI_FORMAT_R16G16B16A16_FLOAT,
                SampleCount = 1,
                Usage = D3D11BatchInterop.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11BatchInterop.D3D11_BIND_RENDER_TARGET | D3D11BatchInterop.D3D11_BIND_SHADER_RESOURCE
            };
            if (D3D11BatchInterop.CreateTexture2D(_device, in midDesc, null, out _midTex) < 0 ||
                D3D11BatchInterop.CreateRenderTargetView(_device, _midTex, 0, out _midRtv) < 0 ||
                D3D11BatchInterop.CreateShaderResourceView(_device, _midTex, null, out _midSrv) < 0)
            {
                ComNative.ComRelease(_midSrv); _midSrv = 0;
                ComNative.ComRelease(_midRtv); _midRtv = 0;
                ComNative.ComRelease(_midTex); _midTex = 0;
                return false;
            }
            _memoryPressure.Update((long)w * h * 20);
        }

        return true;
    }

    /// <summary>在 D3D11 GPU 上套用 4×5 色彩矩陣並直接將結果讀回 <paramref name="destinationRgba"/>。</summary>
    public bool TryApplyColorMatrixInto(RgbaImage source, ReadOnlySpan<float> matrix20, byte[] destinationRgba)
    {
        if (_disposed || matrix20.Length != 20) return false;
        int w = source.Width, h = source.Height;
        int byteLen = checked(w * h * 4);
        if (destinationRgba.Length < byteLen) return false;
        if (!EnsureTextures(w, h, needIntermediate: false)) return false;

        // 每次皆忠實上傳來源像素（無跨幀快取捷徑）
        fixed (byte* pSrc = source.RgbaPixels)
        {
            D3D11BatchInterop.UpdateSubresource(_context, _srcTex, 0, null, (nint)pSrc, (uint)(w * 4), 0);
        }

        if (D3D11BatchInterop.Map(_context, _colorMatrixCb, 0, D3D11BatchInterop.D3D11_MAP_WRITE_DISCARD, 0, out D3D11BatchInterop.D3D11_MAPPED_SUBRESOURCE cbMap) < 0)
            return false;
        try
        {
            float* d = (float*)cbMap.pData;
            d[0] = matrix20[0]; d[1] = matrix20[1]; d[2] = matrix20[2]; d[3] = matrix20[3];
            d[4] = matrix20[5]; d[5] = matrix20[6]; d[6] = matrix20[7]; d[7] = matrix20[8];
            d[8] = matrix20[10]; d[9] = matrix20[11]; d[10] = matrix20[12]; d[11] = matrix20[13];
            d[12] = matrix20[15]; d[13] = matrix20[16]; d[14] = matrix20[17]; d[15] = matrix20[18];
            d[16] = matrix20[4]; d[17] = matrix20[9]; d[18] = matrix20[14]; d[19] = matrix20[19];
        }
        finally
        {
            D3D11BatchInterop.Unmap(_context, _colorMatrixCb, 0);
        }

        BindFullscreenState(w, h);
        nint rtv = _outRtv;
        nint srv = _srcSrv;
        nint cb = _colorMatrixCb;
        D3D11BatchInterop.OMSetRenderTargets(_context, 1, &rtv, 0);
        D3D11BatchInterop.PSSetShader(_context, _psColorMatrix);
        D3D11BatchInterop.PSSetConstantBuffers(_context, 0, 1, &cb);
        D3D11BatchInterop.PSSetShaderResources(_context, 0, 1, &srv);
        D3D11BatchInterop.Draw(_context, 3, 0);

        UnbindFilterResources();
        return ReadbackInto(destinationRgba, w, h);
    }

    /// <summary>在 D3D11 GPU 上執行分離式高斯模糊並直接將結果讀回 <paramref name="destinationRgba"/>。</summary>
    public bool TryApplyGaussianBlurInto(RgbaImage source, float sigma, byte[] destinationRgba)
    {
        if (_disposed) return false;
        int w = source.Width, h = source.Height;
        int byteLen = checked(w * h * 4);
        if (destinationRgba.Length < byteLen) return false;

        if (sigma <= 0.01f)
        {
            source.RgbaPixels.AsSpan(0, byteLen).CopyTo(destinationRgba);
            return true;
        }
        if (sigma > MaxSupportedBlurSigma) return false;
        if (!EnsureTextures(w, h, needIntermediate: true)) return false;

        // 每次皆忠實上傳來源像素（無跨幀快取捷徑）
        fixed (byte* pSrc = source.RgbaPixels)
        {
            D3D11BatchInterop.UpdateSubresource(_context, _srcTex, 0, null, (nint)pSrc, (uint)(w * 4), 0);
        }

        UpdateCachedBlurKernel(sigma, w, h);
        if (D3D11BatchInterop.Map(_context, _blurCb, 0, D3D11BatchInterop.D3D11_MAP_WRITE_DISCARD, 0, out D3D11BatchInterop.D3D11_MAPPED_SUBRESOURCE cbMap) < 0)
            return false;
        try
        {
            *(BlurCbData*)cbMap.pData = _cachedBlurCb;
        }
        finally
        {
            D3D11BatchInterop.Unmap(_context, _blurCb, 0);
        }

        BindFullscreenState(w, h);
        nint cb = _blurCb;
        nint samp = _samplerLinearClamp;
        D3D11BatchInterop.PSSetConstantBuffers(_context, 0, 1, &cb);
        D3D11BatchInterop.PSSetSamplers(_context, 0, 1, &samp);

        // Pass 1: Horizontal Gaussian Blur -> _midTex (R16G16B16A16_FLOAT premul)
        nint midRtv = _midRtv;
        nint srcSrv = _srcSrv;
        D3D11BatchInterop.OMSetRenderTargets(_context, 1, &midRtv, 0);
        D3D11BatchInterop.PSSetShader(_context, source.HasNonOpaqueAlpha ? _psBlurHExactPremul : _psBlurHLinear);
        D3D11BatchInterop.PSSetShaderResources(_context, 0, 1, &srcSrv);
        D3D11BatchInterop.Draw(_context, 3, 0);

        // Pass 2: Vertical Gaussian Blur -> _outTex (R8G8B8A8_UNORM straight RGBA)
        nint nullSrv = 0;
        D3D11BatchInterop.PSSetShaderResources(_context, 0, 1, &nullSrv);
        nint outRtv = _outRtv;
        nint midSrv = _midSrv;
        D3D11BatchInterop.OMSetRenderTargets(_context, 1, &outRtv, 0);
        D3D11BatchInterop.PSSetShader(_context, _psBlurVLinear);
        D3D11BatchInterop.PSSetShaderResources(_context, 0, 1, &midSrv);
        D3D11BatchInterop.Draw(_context, 3, 0);

        UnbindFilterResources();
        return ReadbackInto(destinationRgba, w, h);
    }

    private void UpdateCachedBlurKernel(float sigma, int w, int h)
    {
        if (_cachedSigma != sigma)
        {
            _cachedSigma = sigma;
            int radius = Math.Clamp((int)MathF.Ceiling(sigma * 3f), 1, MaxBlurRadius);
            float* weights = stackalloc float[MaxBlurRadius + 1];
            float inv2Sigma2 = -0.5f / (sigma * sigma);
            float sum = 1f;
            weights[0] = 1f;
            for (int k = 1; k <= radius; k++)
            {
                float wk = MathF.Exp((k * k) * inv2Sigma2);
                weights[k] = wk;
                sum += 2f * wk;
            }
            float invSum = 1f / sum;
            for (int k = 0; k <= radius; k++) weights[k] *= invSum;

            BlurCbData data = default;
            data.CenterWeight = weights[0];
            data.Radius = (uint)radius;
            for (int k = 1; k <= radius; k++)
            {
                data.DiscreteWeights[k - 1] = weights[k];
            }

            uint pairCount = 0;
            for (int k = 1; k <= radius; k += 2)
            {
                int slot = (int)(pairCount * 4);
                if (k + 1 <= radius)
                {
                    float w0 = weights[k];
                    float w1 = weights[k + 1];
                    float wPair = w0 + w1;
                    float off = wPair > 1e-8f ? ((k * w0) + ((k + 1) * w1)) / wPair : k;
                    data.Pairs[slot] = off;
                    data.Pairs[slot + 1] = wPair;
                }
                else
                {
                    data.Pairs[slot] = k;
                    data.Pairs[slot + 1] = weights[k];
                }
                pairCount++;
            }
            data.PairCount = pairCount;
            _cachedBlurCb = data;
        }

        _cachedBlurCb.InvW = 1f / w;
        _cachedBlurCb.InvH = 1f / h;
        _cachedBlurCb.MaxX = w - 1;
        _cachedBlurCb.MaxY = h - 1;
    }

    private void BindFullscreenState(int w, int h)
    {
        var vp = new D3D11BatchInterop.D3D11_VIEWPORT { Width = w, Height = h, MaxDepth = 1f };
        D3D11BatchInterop.RSSetViewports(_context, 1, &vp);
        D3D11BatchInterop.RSSetState(_context, _rsNoCull);
        D3D11BatchInterop.OMSetBlendState(_context, 0, null, 0xFFFFFFFFu);
        D3D11BatchInterop.OMSetDepthStencilState(_context, 0, 0);
        D3D11BatchInterop.IASetInputLayout(_context, 0);
        D3D11BatchInterop.IASetPrimitiveTopology(_context, D3D11BatchInterop.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        D3D11BatchInterop.VSSetShader(_context, _vs);
    }

    private void UnbindFilterResources()
    {
        nint nullSrv = 0;
        nint nullRtv = 0;
        D3D11BatchInterop.PSSetShaderResources(_context, 0, 1, &nullSrv);
        D3D11BatchInterop.OMSetRenderTargets(_context, 1, &nullRtv, 0);
    }

    private bool ReadbackInto(byte[] destinationRgba, int w, int h)
    {
        D3D11BatchInterop.CopyResource(_context, _stgTex, _outTex);
        if (D3D11BatchInterop.Map(_context, _stgTex, 0, D3D11BatchInterop.D3D11_MAP_READ, 0, out D3D11BatchInterop.D3D11_MAPPED_SUBRESOURCE mapped) < 0)
            return false;

        try
        {
            int rowBytes = w * 4;
            byte* src = (byte*)mapped.pData;
            fixed (byte* dst = destinationRgba)
            {
                if (mapped.RowPitch == (uint)rowBytes)
                {
                    long total = (long)rowBytes * h;
                    Buffer.MemoryCopy(src, dst, total, total);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                    {
                        Buffer.MemoryCopy(src + (y * mapped.RowPitch), dst + (y * rowBytes), rowBytes, rowBytes);
                    }
                }
            }
            return true;
        }
        finally
        {
            D3D11BatchInterop.Unmap(_context, _stgTex, 0);
        }
    }

    private void ReleaseTextures()
    {
        ComNative.ComRelease(_midSrv); _midSrv = 0;
        ComNative.ComRelease(_midRtv); _midRtv = 0;
        ComNative.ComRelease(_midTex); _midTex = 0;
        ComNative.ComRelease(_stgTex); _stgTex = 0;
        ComNative.ComRelease(_outRtv); _outRtv = 0;
        ComNative.ComRelease(_outTex); _outTex = 0;
        ComNative.ComRelease(_srcSrv); _srcSrv = 0;
        ComNative.ComRelease(_srcTex); _srcTex = 0;
        _texW = 0;
        _texH = 0;
        _memoryPressure.Update(0);
    }

    ~D3D11FilterEffects() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ComNative.ComRelease(Interlocked.Exchange(ref _midSrv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _midRtv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _midTex, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _stgTex, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _outRtv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _outTex, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _srcSrv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _srcTex, 0));
            _texW = 0;
            _texH = 0;
            ComNative.ComRelease(Interlocked.Exchange(ref _blurCb, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _colorMatrixCb, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _samplerLinearClamp, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _rsNoCull, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _psBlurVLinear, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _psBlurHExactPremul, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _psBlurHLinear, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _psColorMatrix, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _vs, 0));
        }
        catch when (!disposing) { }
        _memoryPressure.Release();
    }
}

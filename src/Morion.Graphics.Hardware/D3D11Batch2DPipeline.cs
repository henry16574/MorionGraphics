using System.Runtime.Versioning;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.D3D11Batch2DShaders;
using static Morion.Graphics.Hardware.Interop.D3D11BatchInterop;

namespace Morion.Graphics.Hardware;

/// <summary>
/// 解析式圓角矩形剪裁狀態（螢幕座標系），直接內嵌於批次實例由 GPU 片段著色器單通解析計算。
/// </summary>
internal readonly record struct AnalyticClipRoundRect(RectF Bounds, float Radius, bool Antialias);

/// <summary>
/// Direct3D 11 實例化 2D 批次渲染管線：將同紋理／無紋理之矩形、圓角矩形、橢圓、線段、漸層、貼圖與圓角剪裁合併為單一 <c>DrawInstanced</c> 呼叫，
/// 並管理 LRU 貼圖快取與池化離屏 <c>SaveLayer</c> 渲染目標（穩態 0 B GC 配置）。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class D3D11Batch2DPipeline : IDisposable
{
    private const int InitialInstanceCapacity = 512;
    private const int InitialStopCapacity = 256;
    private const int MaxCachedTextures = 64;

    private struct CachedTexture
    {
        public nint Texture;
        public nint Srv;
        public bool IsPremul;
        public long Stamp;
        public long ByteSize;
    }

    private struct ScratchLayerTarget
    {
        public nint Texture;
        public nint Rtv;
        public nint Srv;
        public nint D2dBitmap;
        public int Width;
        public int Height;
        public uint Format;
    }

    private readonly struct ActiveLayer(
        int scratchIndex,
        nint parentRtv,
        RectF surfaceBounds,
        float opacity,
        RectF outerClipRect,
        bool hasOuterClipRect,
        AnalyticClipRoundRect? outerClipRR)
    {
        public readonly int ScratchIndex = scratchIndex;
        public readonly nint ParentRtv = parentRtv;
        public readonly RectF SurfaceBounds = surfaceBounds;
        public readonly float Opacity = opacity;
        public readonly RectF OuterClipRect = outerClipRect;
        public readonly bool HasOuterClipRect = hasOuterClipRect;
        public readonly AnalyticClipRoundRect? OuterClipRR = outerClipRR;
    }

    private readonly nint _d3dDevice;
    private readonly nint _d3dContext;
    private readonly nint _d2dContext;
    private nint _d3dContext1;

    private nint _vs;
    private nint _ps;
    private nint _blendPremul;
    private nint _rasterizer;
    private nint _samplerLinear;
    private nint _cbView;

    private nint _instBuf;
    private nint _instSrv;
    private int _instGpuCapacity;

    private nint _stopBuf;
    private nint _stopSrv;
    private int _stopGpuCapacity;

    private DrawInstance[] _instances = new DrawInstance[InitialInstanceCapacity];
    private int _instanceCount;
    private GradientStopGpu[] _stops = new GradientStopGpu[InitialStopCapacity];
    private int _stopCount;

    private readonly Dictionary<RgbaImage, CachedTexture> _texCache = new(ReferenceEqualityComparer.Instance);
    private long _texStamp;
    private long _texCacheBytes;

    private readonly List<ScratchLayerTarget> _scratchPool = new(4);
    private readonly Stack<ActiveLayer> _layerStack = new(4);
    private long _scratchBytes;
    private readonly NativeMemoryPressureTracker _memoryPressure = new();

    private nint _mainRtv;
    private nint _activeRtv;
    private int _targetW;
    private int _targetH;
    private uint _targetFormat;
    private int _cbW;
    private int _cbH;

    private nint _pendingTexSrv;
    private bool _pipelineStateDirty = true;
    private bool _rtvDirty = true;
    private bool _instSrvDirty = true;
    private bool _stopSrvDirty = true;

    private Transform2D _cachedXf = Transform2D.Identity;
    private Transform2D _cachedInv = Transform2D.Identity;
    private float _cachedAaScale = 1f;
    private bool _cachedXfValid = true;
    private bool _disposed;

    private D3D11Batch2DPipeline(nint d3dDevice, nint d3dContext, nint d2dContext)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _d2dContext = d2dContext;
    }

    internal static D3D11Batch2DPipeline? TryCreate(nint d3dDevice, nint d3dContext, nint d2dContext)
    {
        if (d3dDevice == 0 || d3dContext == 0) return null;
        if (!TryGetCompiledBytecode(out byte[] vsBytes, out byte[] psBytes)) return null;

        var pipe = new D3D11Batch2DPipeline(d3dDevice, d3dContext, d2dContext);
        if (!pipe.Initialize(vsBytes, psBytes))
        {
            pipe.Dispose();
            return null;
        }
        return pipe;
    }

    internal int ActiveLayerDepth => _layerStack.Count;
    internal nint ActiveRtv => _activeRtv;

    private bool Initialize(byte[] vsBytes, byte[] psBytes)
    {
        _ = ComNative.ComQueryInterface(_d3dContext, IID_ID3D11DeviceContext1, out _d3dContext1);

        if (CreateVertexShader(_d3dDevice, vsBytes, out _vs) < 0 || _vs == 0) return false;
        if (CreatePixelShader(_d3dDevice, psBytes, out _ps) < 0 || _ps == 0) return false;

        var blendDesc = new D3D11_BLEND_DESC
        {
            RenderTarget0 = new D3D11_RENDER_TARGET_BLEND_DESC
            {
                BlendEnable = 1,
                SrcBlend = D3D11_BLEND_ONE,
                DestBlend = D3D11_BLEND_INV_SRC_ALPHA,
                BlendOp = D3D11_BLEND_OP_ADD,
                SrcBlendAlpha = D3D11_BLEND_ONE,
                DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA,
                BlendOpAlpha = D3D11_BLEND_OP_ADD,
                RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL
            }
        };
        if (CreateBlendState(_d3dDevice, in blendDesc, out _blendPremul) < 0 || _blendPremul == 0) return false;

        var rastDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_NONE,
            DepthClipEnable = 0
        };
        if (CreateRasterizerState(_d3dDevice, in rastDesc, out _rasterizer) < 0 || _rasterizer == 0) return false;

        var sampDesc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_CLAMP,
            MaxAnisotropy = 1,
            ComparisonFunc = D3D11_COMPARISON_NEVER,
            MinLOD = 0f,
            MaxLOD = float.MaxValue
        };
        if (CreateSamplerState(_d3dDevice, in sampDesc, out _samplerLinear) < 0 || _samplerLinear == 0) return false;

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(BatchConstants),
            Usage = D3D11_USAGE_DYNAMIC,
            BindFlags = D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = D3D11_CPU_ACCESS_WRITE
        };
        if (CreateBuffer(_d3dDevice, in cbDesc, null, out _cbView) < 0 || _cbView == 0) return false;

        if (!EnsureInstanceBuffer(InitialInstanceCapacity)) return false;
        if (!EnsureStopBuffer(InitialStopCapacity)) return false;
        return true;
    }

    internal void SetMainTarget(nint rtv, int width, int height, uint format)
    {
        if (_targetW != width || _targetH != height || _targetFormat != format)
        {
            ReleaseScratchPool();
        }
        _mainRtv = rtv;
        _activeRtv = rtv;
        _targetW = width;
        _targetH = height;
        _targetFormat = format;
        _rtvDirty = true;
        _pipelineStateDirty = true;
    }

    internal void MarkStateDirty()
    {
        _pipelineStateDirty = true;
        _rtvDirty = true;
        _instSrvDirty = true;
        _stopSrvDirty = true;
    }

    internal void UnbindForExternalContext()
    {
        nint nullRtv = 0;
        OMSetRenderTargets(_d3dContext, 1, &nullRtv, 0);
        nint* nullSrvs = stackalloc nint[3];
        nullSrvs[0] = 0; nullSrvs[1] = 0; nullSrvs[2] = 0;
        PSSetShaderResources(_d3dContext, 0, 3, nullSrvs);
        VSSetShaderResources(_d3dContext, 0, 1, nullSrvs);
        MarkStateDirty();
    }

    /// <summary>取得目前離屏圖層之 DXGI-backed Direct2D 位圖（僅在 SaveLayer 內出現 D2D1 指令時延遲建立）。</summary>
    internal nint GetActiveLayerD2dBitmap()
    {
        if (_layerStack.Count == 0 || _d2dContext == 0) return 0;
        int idx = _layerStack.Peek().ScratchIndex;
        ScratchLayerTarget s = _scratchPool[idx];
        if (s.D2dBitmap != 0) return s.D2dBitmap;

        if (ComNative.ComQueryInterface(s.Texture, IID_IDXGISurface, out nint dxgiSurf) < 0 || dxgiSurf == 0)
            return 0;
        try
        {
            var props = new D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1(
                new D2D1D3D11Interop.D2D1_PIXEL_FORMAT(s.Format, D2D1D3D11Interop.D2D1_ALPHA_MODE_PREMULTIPLIED),
                96f, 96f, D2D1D3D11Interop.D2D1_BITMAP_OPTIONS_TARGET, 0);
            if (DcCreateBitmapFromDxgiSurface(_d2dContext, dxgiSurf, in props, out nint bmp) >= 0 && bmp != 0)
            {
                s.D2dBitmap = bmp;
                _scratchPool[idx] = s;
                return bmp;
            }
            return 0;
        }
        finally
        {
            ComNative.ComRelease(dxgiSurf);
        }
    }

    internal void ClearActiveTarget(Color color)
    {
        _instanceCount = 0;
        _stopCount = 0;
        _pendingTexSrv = 0;

        float a = color.A * (1f / 255f);
        float* c4 = stackalloc float[4];
        c4[0] = (color.R * (1f / 255f)) * a;
        c4[1] = (color.G * (1f / 255f)) * a;
        c4[2] = (color.B * (1f / 255f)) * a;
        c4[3] = a;
        ClearRenderTargetView(_d3dContext, _activeRtv, c4);
    }

    internal bool BeginSaveLayer(RectF surfaceBounds, float opacity, RectF outerClipRect, bool hasOuterClipRect, AnalyticClipRoundRect? outerClipRR)
    {
        Flush();
        int scratchIdx = _layerStack.Count;
        if (!EnsureScratchSlot(scratchIdx)) return false;

        ScratchLayerTarget scratch = _scratchPool[scratchIdx];
        nint parentRtv = _activeRtv;

        // 確保 scratch.Srv 不再綁定於 PS t2，避免 D3D11 RTV+SRV 同時綁定衝突
        nint nullSrv = 0;
        PSSetShaderResources(_d3dContext, 2, 1, &nullSrv);

        float* zero4 = stackalloc float[4];
        zero4[0] = 0f; zero4[1] = 0f; zero4[2] = 0f; zero4[3] = 0f;
        if (_d3dContext1 != 0)
        {
            int x0 = Math.Clamp((int)MathF.Floor(surfaceBounds.Left), 0, _targetW);
            int y0 = Math.Clamp((int)MathF.Floor(surfaceBounds.Top), 0, _targetH);
            int x1 = Math.Clamp((int)MathF.Ceiling(surfaceBounds.Right), x0, _targetW);
            int y1 = Math.Clamp((int)MathF.Ceiling(surfaceBounds.Bottom), y0, _targetH);
            if (x1 > x0 && y1 > y0)
            {
                var rect = new D3D11_RECT(x0, y0, x1, y1);
                ClearView(_d3dContext1, scratch.Rtv, zero4, &rect, 1);
            }
        }
        else
        {
            ClearRenderTargetView(_d3dContext, scratch.Rtv, zero4);
        }

        _layerStack.Push(new ActiveLayer(scratchIdx, parentRtv, surfaceBounds, opacity, outerClipRect, hasOuterClipRect, outerClipRR));
        _activeRtv = scratch.Rtv;
        _rtvDirty = true;
        return true;
    }

    internal void EndSaveLayer()
    {
        if (_layerStack.Count == 0) return;
        Flush();

        ActiveLayer layer = _layerStack.Pop();
        ScratchLayerTarget scratch = _scratchPool[layer.ScratchIndex];
        _activeRtv = layer.ParentRtv;
        _rtvDirty = true;

        float x0 = Math.Clamp(MathF.Floor(layer.SurfaceBounds.Left), 0f, _targetW);
        float y0 = Math.Clamp(MathF.Floor(layer.SurfaceBounds.Top), 0f, _targetH);
        float x1 = Math.Clamp(MathF.Ceiling(layer.SurfaceBounds.Right), x0, _targetW);
        float y1 = Math.Clamp(MathF.Ceiling(layer.SurfaceBounds.Bottom), y0, _targetH);
        if (x1 > x0 && y1 > y0 && layer.Opacity > 0.0001f)
        {
            var dst = new RectF(x0, y0, x1 - x0, y1 - y0);
            float invW = 1f / _targetW;
            float invH = 1f / _targetH;
            Transform2D id = Transform2D.Identity;
            EnqueueTexturedQuad(
                in id, dst,
                x0 * invW, y0 * invH, (x1 - x0) * invW, (y1 - y0) * invH,
                scratch.Srv, isPremul: true, layer.Opacity,
                layer.OuterClipRect, layer.HasOuterClipRect, layer.OuterClipRR);
            Flush();

            nint nullSrv = 0;
            PSSetShaderResources(_d3dContext, 2, 1, &nullSrv);
        }
    }

    internal void Flush()
    {
        int count = _instanceCount;
        if (count == 0) return;

        if (!EnsureInstanceBuffer(count))
        {
            _instanceCount = 0;
            _stopCount = 0;
            _pendingTexSrv = 0;
            return;
        }

        if (_stopCount > 0 && !EnsureStopBuffer(_stopCount))
        {
            _instanceCount = 0;
            _stopCount = 0;
            _pendingTexSrv = 0;
            return;
        }

        // 上傳實例緩衝區（單次 DISCARD）
        if (Map(_d3dContext, _instBuf, 0, D3D11_MAP_WRITE_DISCARD, 0, out D3D11_MAPPED_SUBRESOURCE mapped) >= 0)
        {
            long bytes = (long)count * sizeof(DrawInstance);
            fixed (DrawInstance* pSrc = _instances)
            {
                Buffer.MemoryCopy(pSrc, (void*)mapped.pData, bytes, bytes);
            }
            Unmap(_d3dContext, _instBuf, 0);
        }

        if (_stopCount > 0 && Map(_d3dContext, _stopBuf, 0, D3D11_MAP_WRITE_DISCARD, 0, out D3D11_MAPPED_SUBRESOURCE sMapped) >= 0)
        {
            long sBytes = (long)_stopCount * sizeof(GradientStopGpu);
            fixed (GradientStopGpu* pStop = _stops)
            {
                Buffer.MemoryCopy(pStop, (void*)sMapped.pData, sBytes, sBytes);
            }
            Unmap(_d3dContext, _stopBuf, 0);
        }

        if (_cbW != _targetW || _cbH != _targetH)
        {
            if (Map(_d3dContext, _cbView, 0, D3D11_MAP_WRITE_DISCARD, 0, out D3D11_MAPPED_SUBRESOURCE cbMap) >= 0)
            {
                *(BatchConstants*)cbMap.pData = new BatchConstants
                {
                    InvWidth = 1f / _targetW,
                    InvHeight = 1f / _targetH,
                    Width = _targetW,
                    Height = _targetH
                };
                Unmap(_d3dContext, _cbView, 0);
                _cbW = _targetW;
                _cbH = _targetH;
            }
        }

        if (_pipelineStateDirty)
        {
            IASetInputLayout(_d3dContext, 0);
            IASetPrimitiveTopology(_d3dContext, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            VSSetShader(_d3dContext, _vs);
            PSSetShader(_d3dContext, _ps);
            nint cb = _cbView;
            VSSetConstantBuffers(_d3dContext, 0, 1, &cb);
            nint samp = _samplerLinear;
            PSSetSamplers(_d3dContext, 0, 1, &samp);
            RSSetState(_d3dContext, _rasterizer);
            var vp = new D3D11_VIEWPORT { Width = _targetW, Height = _targetH, MaxDepth = 1f };
            RSSetViewports(_d3dContext, 1, &vp);
            OMSetDepthStencilState(_d3dContext, 0, 0);
            OMSetBlendState(_d3dContext, _blendPremul, null, 0xFFFFFFFFu);
            _pipelineStateDirty = false;
            _rtvDirty = true;
            _instSrvDirty = true;
            _stopSrvDirty = true;
        }

        if (_rtvDirty)
        {
            nint rtv = _activeRtv;
            OMSetRenderTargets(_d3dContext, 1, &rtv, 0);
            _rtvDirty = false;
        }

        if (_instSrvDirty || _stopSrvDirty)
        {
            nint* srvs = stackalloc nint[2];
            srvs[0] = _instSrv;
            srvs[1] = _stopSrv;
            VSSetShaderResources(_d3dContext, 0, 1, srvs);
            PSSetShaderResources(_d3dContext, 0, 2, srvs);
            _instSrvDirty = false;
            _stopSrvDirty = false;
        }

        if (_pendingTexSrv != 0)
        {
            nint texSrv = _pendingTexSrv;
            PSSetShaderResources(_d3dContext, 2, 1, &texSrv);
        }

        DrawInstanced(_d3dContext, 6, (uint)count, 0, 0);

        _instanceCount = 0;
        _stopCount = 0;
        _pendingTexSrv = 0;
    }

    ~D3D11Batch2DPipeline() => Dispose(disposing: false);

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
            if (disposing)
            {
                ReleaseScratchPool();
                foreach (CachedTexture t in _texCache.Values)
                {
                    ComNative.ComRelease(t.Srv);
                    ComNative.ComRelease(t.Texture);
                }
                _texCache.Clear();
                _texCacheBytes = 0;
            }
            ComNative.ComRelease(Interlocked.Exchange(ref _stopSrv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _stopBuf, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _instSrv, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _instBuf, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _cbView, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _samplerLinear, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _rasterizer, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _blendPremul, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _ps, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _vs, 0));
            ComNative.ComRelease(Interlocked.Exchange(ref _d3dContext1, 0));
        }
        catch when (!disposing) { }
        _memoryPressure.Release();
    }
}

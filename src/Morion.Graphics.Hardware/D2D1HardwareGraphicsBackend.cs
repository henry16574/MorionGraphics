using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Hardware;

[SupportedOSPlatform("windows")]
public sealed class D2D1HardwareGraphicsBackendFactory : IHardwareGraphicsBackendFactory
{
    private string? _cachedAdapterName;
    private bool? _cachedAvailable;

    public string BackendName => _cachedAdapterName ?? "Direct2D.D3D11.Hardware";

    public bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            if (_cachedAvailable.HasValue) return _cachedAvailable.Value;
            if (D2D1HardwareGraphicsBackend.TryProbeHardwareGpu(out string name))
            {
                _cachedAdapterName = $"Direct2D.D3D11 ({name})";
                _cachedAvailable = true;
                return true;
            }
            _cachedAvailable = false;
            return false;
        }
    }

    public bool TryCreateBackend(int width, int height, [NotNullWhen(true)] out IGraphicsBackend? backend)
    {
        backend = null;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var d2d = new D2D1HardwareGraphicsBackend(width, height);
            _cachedAdapterName = d2d.BackendName;
            _cachedAvailable = true;
            backend = d2d;
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Direct3D 11 實例化批次 2D 管線 + Direct2D 1.2 幾何實例化（Geometry Realization）硬體加速渲染後端（實作 <see cref="IGraphicsBackend"/>）。
/// 共享同一張 DXGI 紋理目標，2D 圖元／漸層／貼圖／圓角剪裁／圖層以單一 D3D11 <c>DrawInstanced</c> 批次提交，
/// 複雜向量路徑透過 D2D1.2 快取實例直接繪製，並於 Readback 階段零中繼複製直接回傳至呼叫端緩衝區。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class D2D1HardwareGraphicsBackend : IGraphicsBackend
{
    private readonly record struct GpuClipState(RectF Rect, bool HasClipRect, AnalyticClipRoundRect? AnalyticRR, int LayerDepth);

    private Transform2D[] _xfArr = new Transform2D[16];
    private int _xfTop;
    private float[] _opacityArr = new float[16];
    private int _opacityTop;
    private GpuClipState[] _clipArr = new GpuClipState[16];
    private int _clipTop;
    private readonly Stack<Transform2D> _scanTransformStack = new(16);
    private readonly Stack<bool> _scanClipWasRR = new(16);
    private readonly Stack<bool> _scanLayerHasRR = new(8);
    private readonly Dictionary<RgbaImage, nint> _frameBitmapCache = new(ReferenceEqualityComparer.Instance);
    private readonly SoftwareGraphicsBackend _softwareFallback;

    private nint _d3dDevice;
    private nint _d3dContext;
    private nint _d2dFactory;
    private nint _d2dDevice;
    private nint _d2dContext;
    private nint _rtTexture;
    private nint _rtv;
    private nint _stagingTexture;
    private nint _targetBitmap;
    private nint _currentD2dTarget;
    private uint _targetFormat;
    private bool _isRgbaTarget;

    private D3D11Batch2DPipeline? _batchPipeline;
    private D3D11PathMaskAtlas? _pathMaskAtlas;
    private D2D1GeometryCache? _geometryCache;
    private D3D11FilterEffects? _filterEffects;

    private bool _d2dDrawing;
    private bool _d2dHasPushedClip;
    private bool _d2dHasPushedRRClipLayer;
    private RectF _cachedRrClipBounds;
    private float _cachedRrClipRadius;
    private nint _cachedRrClipGeo;
    private SoftwareGraphicsBackend? _overlayTileBackend;
    private nint _overlayBitmap;
    private int _overlayBitmapW;
    private int _overlayBitmapH;
    private bool _overlayDirtyInFrame;
    private byte[] _overlayScratch = [];
    private byte[] _overlayBgra = [];
    private nint _effectSrcBitmap;
    private int _effectSrcW;
    private int _effectSrcH;
    private nint _colorMatrixEffect;
    private nint _colorMatrixOutput;
    private nint _gaussianBlurEffect;
    private nint _gaussianBlurOutput;
    private byte[] _rgbaCache = [];
    private bool _cacheValid;
    private bool _gpuHasFrame;
    private bool _softwareHoldsFrame;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;
    private readonly NativeMemoryPressureTracker _memoryPressure = new();

    public D2D1HardwareGraphicsBackend(int width, int height)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Direct2D hardware backend is only supported on Windows.");

        try
        {
            ComNative.EnsureComInitialized();
            InitHardwareDevice(out string gpuName);
            BackendName = $"Direct2D.D3D11 ({gpuName})";
            _softwareFallback = new SoftwareGraphicsBackend(width, height);
            _batchPipeline = D3D11Batch2DPipeline.TryCreate(_d3dDevice, _d3dContext, _d2dContext);
            _pathMaskAtlas = _batchPipeline is not null ? new D3D11PathMaskAtlas(_d3dDevice, _d3dContext) : null;
            _geometryCache = new D2D1GeometryCache(_d2dFactory, _d2dContext);
            Resize(width, height);
            LastStats = new GraphicsFrameStats(BackendName, 0, 0, UsedGpu: true);
        }
        catch
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
            throw;
        }
    }

    public string BackendName { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public GraphicsFrameStats LastStats { get; private set; }

    internal static bool TryProbeHardwareGpu(out string gpuName)
    {
        gpuName = string.Empty;
        nint dev = 0, ctx = 0, dxgi = 0;
        try
        {
            ComNative.EnsureComInitialized();
            if (ComNative.D3D11CreateDevice(0, D2D1D3D11Interop.D3D_DRIVER_TYPE_HARDWARE, 0,
                D2D1D3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT, null, 0,
                D2D1D3D11Interop.D3D11_SDK_VERSION, out dev, out _, out ctx) < 0 || dev == 0)
                return false;

            if (ComNative.ComQueryInterface(dev, D2D1D3D11Interop.IID_IDXGIDevice, out dxgi) >= 0 && dxgi != 0)
            {
                gpuName = D2D1D3D11Interop.ReadAdapterDescription(dxgi);
            }
            return true;
        }
        finally
        {
            ComNative.ComRelease(dxgi);
            ComNative.ComRelease(ctx);
            ComNative.ComRelease(dev);
        }
    }

    private void InitHardwareDevice(out string gpuName)
    {
        int hr = ComNative.D3D11CreateDevice(
            0, D2D1D3D11Interop.D3D_DRIVER_TYPE_HARDWARE, 0,
            D2D1D3D11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT, null, 0,
            D2D1D3D11Interop.D3D11_SDK_VERSION, out _d3dDevice, out _, out _d3dContext);
        if (hr < 0 || _d3dDevice == 0)
            throw new InvalidOperationException($"D3D11CreateDevice failed with HRESULT 0x{hr:X8}.");

        nint dxgiDev = 0;
        try
        {
            if (ComNative.ComQueryInterface(_d3dDevice, D2D1D3D11Interop.IID_IDXGIDevice, out dxgiDev) < 0)
                throw new InvalidOperationException("Failed to query IDXGIDevice.");

            gpuName = D2D1D3D11Interop.ReadAdapterDescription(dxgiDev);

            if (ComNative.D2D1CreateFactory(D2D1D3D11Interop.D2D1_FACTORY_TYPE_MULTI_THREADED, D2D1D3D11Interop.IID_ID2D1Factory1, 0, out _d2dFactory) < 0)
                throw new InvalidOperationException("D2D1CreateFactory failed.");

            if (D2D1D3D11Interop.Factory1CreateDevice(_d2dFactory, dxgiDev, out _d2dDevice) < 0)
                throw new InvalidOperationException("ID2D1Factory1::CreateDevice failed.");

            if (D2D1D3D11Interop.DeviceCreateDeviceContext(_d2dDevice, 0, out _d2dContext) < 0)
                throw new InvalidOperationException("ID2D1Device::CreateDeviceContext failed.");
        }
        finally
        {
            ComNative.ComRelease(dxgiDev);
        }
    }

    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _softwareFallback.Resize(Width, Height);
        _cacheValid = false;
        _gpuHasFrame = false;
        _softwareHoldsFrame = false;

        D2D1D3D11Interop.DcSetTarget(_d2dContext, 0);
        _currentD2dTarget = 0;
        ComNative.ComRelease(_targetBitmap); _targetBitmap = 0;
        ComNative.ComRelease(_rtv); _rtv = 0;
        ComNative.ComRelease(_stagingTexture); _stagingTexture = 0;
        ComNative.ComRelease(_rtTexture); _rtTexture = 0;
        ComNative.ComRelease(_cachedRrClipGeo); _cachedRrClipGeo = 0;
        ComNative.ComRelease(_overlayBitmap); _overlayBitmap = 0;
        _overlayBitmapW = 0;
        _overlayBitmapH = 0;

        if (!TryCreateSharedTarget(D3D11BatchInterop.DXGI_FORMAT_R8G8B8A8_UNORM) &&
            !TryCreateSharedTarget(D3D11BatchInterop.DXGI_FORMAT_B8G8R8A8_UNORM))
        {
            throw new InvalidOperationException("Failed to create shared D3D11/D2D1 GPU render target.");
        }

        _isRgbaTarget = _targetFormat == D3D11BatchInterop.DXGI_FORMAT_R8G8B8A8_UNORM;
        D2D1D3D11Interop.DcSetTarget(_d2dContext, _targetBitmap);
        _currentD2dTarget = _targetBitmap;
        _batchPipeline?.SetMainTarget(_rtv, Width, Height, _targetFormat);
        _memoryPressure.Update((long)Width * Height * 8L);
    }

    private bool TryCreateSharedTarget(uint dxgiFormat)
    {
        nint rtTex = 0, stgTex = 0, rtv = 0, dxgiSurf = 0, d2dBmp = 0;
        try
        {
            var rtDesc = new D3D11BatchInterop.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)Width,
                Height = (uint)Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = dxgiFormat,
                SampleCount = 1,
                Usage = D3D11BatchInterop.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11BatchInterop.D3D11_BIND_RENDER_TARGET | D3D11BatchInterop.D3D11_BIND_SHADER_RESOURCE
            };
            if (D3D11BatchInterop.CreateTexture2D(_d3dDevice, in rtDesc, null, out rtTex) < 0 || rtTex == 0)
                return false;

            if (D3D11BatchInterop.CreateRenderTargetView(_d3dDevice, rtTex, 0, out rtv) < 0 || rtv == 0)
                return false;

            if (ComNative.ComQueryInterface(rtTex, D3D11BatchInterop.IID_IDXGISurface, out dxgiSurf) < 0 || dxgiSurf == 0)
                return false;

            var pxFmt = new D2D1D3D11Interop.D2D1_PIXEL_FORMAT(dxgiFormat, D2D1D3D11Interop.D2D1_ALPHA_MODE_PREMULTIPLIED);
            var targetProps = new D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1(pxFmt, 96f, 96f, D2D1D3D11Interop.D2D1_BITMAP_OPTIONS_TARGET, 0);
            if (D3D11BatchInterop.DcCreateBitmapFromDxgiSurface(_d2dContext, dxgiSurf, in targetProps, out d2dBmp) < 0 || d2dBmp == 0)
                return false;

            var stgDesc = rtDesc;
            stgDesc.Usage = D3D11BatchInterop.D3D11_USAGE_STAGING;
            stgDesc.BindFlags = 0;
            stgDesc.CPUAccessFlags = D3D11BatchInterop.D3D11_CPU_ACCESS_READ;
            if (D3D11BatchInterop.CreateTexture2D(_d3dDevice, in stgDesc, null, out stgTex) < 0 || stgTex == 0)
                return false;

            _rtTexture = rtTex; rtTex = 0;
            _rtv = rtv; rtv = 0;
            _stagingTexture = stgTex; stgTex = 0;
            _targetBitmap = d2dBmp; d2dBmp = 0;
            _targetFormat = dxgiFormat;
            return true;
        }
        finally
        {
            ComNative.ComRelease(dxgiSurf);
            ComNative.ComRelease(d2dBmp);
            ComNative.ComRelease(stgTex);
            ComNative.ComRelease(rtv);
            ComNative.ComRelease(rtTex);
        }
    }

    private bool RequiresFullSoftwareFallback(CommandBuffer buffer)
    {
        if (_batchPipeline is not null && buffer.IsUnconditionallyBatchGpuSafe)
        {
            return false;
        }

        _scanTransformStack.Clear();
        _scanClipWasRR.Clear();
        _scanLayerHasRR.Clear();
        bool hasBatch = _batchPipeline is not null;
        bool curLayerHasRR = false;
        Transform2D cur = Transform2D.Identity;
        ReadOnlySpan<DrawOp> ops = buffer.Ops;

        for (int i = 0; i < ops.Length; i++)
        {
            ref readonly DrawOp op = ref ops[i];
            switch (op.Kind)
            {
                case DrawOpKind.PushTransform:
                    _scanTransformStack.Push(cur);
                    cur = Transform2D.Multiply(op.Transform, in cur);
                    break;
                case DrawOpKind.PopTransform:
                    if (_scanTransformStack.Count > 0) cur = _scanTransformStack.Pop();
                    break;
                case DrawOpKind.SaveLayer:
                {
                    if (!hasBatch) return true;
                    if (!op.FlagA && !cur.IsIdentity) return true;
                    LayerPaint? lp = buffer.GetLayerPaint(op.ResourceIndex);
                    if (lp is not null &&
                        (lp.BlendMode != BlendMode.SrcOver ||
                         lp.Blender is not null ||
                         lp.ColorFilter is not null ||
                         lp.ImageFilter is not null ||
                         lp.BackdropFilter is not null ||
                         lp.Mask is not null ||
                         lp.ClipToDestinationAlpha))
                    {
                        return true;
                    }
                    _scanLayerHasRR.Push(curLayerHasRR);
                    curLayerHasRR = false;
                    break;
                }
                case DrawOpKind.RestoreLayer:
                    if (_scanLayerHasRR.Count > 0) curLayerHasRR = _scanLayerHasRR.Pop();
                    break;
                case DrawOpKind.PushClip:
                    if ((ClipOperation)op.IntParamA != ClipOperation.Intersect || !cur.IsScaleTranslationOnly)
                        return true;
                    _scanClipWasRR.Push(false);
                    break;
                case DrawOpKind.PushClipRoundRect:
                {
                    if (!hasBatch || (ClipOperation)op.IntParamA != ClipOperation.Intersect || !cur.IsScaleTranslationOnly)
                        return true;
                    if (MathF.Abs(MathF.Abs(cur.M11) - MathF.Abs(cur.M22)) >= 1e-3f)
                        return true;

                    var pair = buffer.GetRoundRectPair(op.ResourceIndex);
                    float rx = pair.Outer.TopLeft.Rx;
                    bool uniform = MathF.Abs(rx - pair.Outer.TopLeft.Ry) < 1e-3f &&
                                   MathF.Abs(rx - pair.Outer.TopRight.Rx) < 1e-3f &&
                                   MathF.Abs(rx - pair.Outer.TopRight.Ry) < 1e-3f &&
                                   MathF.Abs(rx - pair.Outer.BottomRight.Rx) < 1e-3f &&
                                   MathF.Abs(rx - pair.Outer.BottomRight.Ry) < 1e-3f &&
                                   MathF.Abs(rx - pair.Outer.BottomLeft.Rx) < 1e-3f &&
                                   MathF.Abs(rx - pair.Outer.BottomLeft.Ry) < 1e-3f;
                    if (!uniform) return true;
                    if (rx > 0f) { if (curLayerHasRR) return true; curLayerHasRR = true;
                        _scanClipWasRR.Push(true);
                    }
                    else
                    {
                        _scanClipWasRR.Push(false);
                    }
                    break;
                }
                case DrawOpKind.PopClip:
                    if (_scanClipWasRR.Count > 0 && _scanClipWasRR.Pop())
                        curLayerHasRR = false;
                    break;
                case DrawOpKind.FillGlass:
                case DrawOpKind.DrawRoundRect:
                case DrawOpKind.DrawDRRect:
                case DrawOpKind.DrawArc:
                case DrawOpKind.DrawPoints:
                case DrawOpKind.DrawVertices:
                case DrawOpKind.DrawPatch:
                case DrawOpKind.DrawAtlas:
                case DrawOpKind.DrawImageLattice:
                case DrawOpKind.DrawRegion:
                case DrawOpKind.DrawImageSampling:
                case DrawOpKind.PushClipPath:
                case DrawOpKind.PushClipRegion:
                case DrawOpKind.PushPerspectiveMatrix:
                    return true;
                case DrawOpKind.DrawPath:
                {
                    
                    VectorPath vp = buffer.GetPath(op.ResourceIndex);
                    Paint paint = buffer.GetPaint(op.SecondaryResourceIndex);
                    if (paint.BlendMode != BlendMode.SrcOver || paint.Blender is not null ||
                        vp.FillType is PathFillType.InverseEvenOdd or PathFillType.InverseWinding)
                        return true;
                    break;
                }
                case DrawOpKind.DrawTextBlob:
                {
                    
                    Paint paint = buffer.GetPaint(op.SecondaryResourceIndex);
                    if (paint.BlendMode != BlendMode.SrcOver || paint.Blender is not null)
                        return true;
                    break;
                }
                case DrawOpKind.FillPolygon:
                case DrawOpKind.DrawSvgPath:
                case DrawOpKind.DrawText:
                case DrawOpKind.DrawQrCode:
                    
                    break;
                case DrawOpKind.FillRect:
                case DrawOpKind.FillEllipse:
                    if (op.BrushKind is not (BrushKind.None or BrushKind.Solid))
                        return true;
                    break;
                case DrawOpKind.FillRoundRect:
                    if (op.BrushKind is not (BrushKind.None or BrushKind.Solid) ||
                        (op.ShadowColor.A > 0 && (op.ScalarC > 0.1f || op.ScalarD > 0.1f)))
                        return true;
                    break;
                case DrawOpKind.StrokeRect:
                    if (op.FlagA || op.StrokeCap != StrokeCap.Butt || op.StrokeJoin != StrokeJoin.Miter)
                        return true;
                    break;
                case DrawOpKind.StrokeRoundRect:
                case DrawOpKind.StrokeEllipse:
                    if (op.FlagA || op.StrokeCap != StrokeCap.Butt)
                        return true;
                    break;
                case DrawOpKind.DrawLine:
                    if (op.FlagA || (!hasBatch && op.StrokeCap != StrokeCap.Butt))
                        return true;
                    break;
                case DrawOpKind.DrawPolyline:
                    if (op.FlagA || (!hasBatch && op.StrokeCap != StrokeCap.Butt) || op.StrokeJoin != StrokeJoin.Miter ||
                        (op.Color.A < 255 && op.DataLength > 2))
                        return true;
                    break;
                case DrawOpKind.FillLinearGradient:
                case DrawOpKind.FillRadialGradient:
                    if (!hasBatch && op.DataLength > 16)
                        return true;
                    break;
            }
        }
        return false;
    }

    public void Submit(CommandBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ObjectDisposedException.ThrowIf(_disposed, this);

        long t0 = Stopwatch.GetTimestamp();
        ReadOnlySpan<DrawOp> ops = buffer.Ops;
        bool startsWithClear = ops.Length > 0 && ops[0].Kind == DrawOpKind.Clear;

        if (RequiresFullSoftwareFallback(buffer))
        {
            EnsureRgbaCacheAllocated();
            if (!_softwareHoldsFrame && !startsWithClear)
            {
                if (!_cacheValid)
                {
                    _ = ReadbackGpuTargetInto(_rgbaCache);
                }
                _softwareFallback.LoadRgba(_rgbaCache);
            }

            _softwareFallback.Submit(buffer);
            _ = _softwareFallback.TryCopyRgba(_rgbaCache);
            _cacheValid = true;
            _softwareHoldsFrame = true;

            long swUs = ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency);
            LastStats = new GraphicsFrameStats(BackendName, ops.Length, swUs, UsedGpu: false);
            return;
        }

        _xfArr[0] = Transform2D.Identity;
        _xfTop = 0;
        _opacityArr[0] = 1f;
        _opacityTop = 0;
        _clipArr[0] = new GpuClipState(new RectF(0f, 0f, Width, Height), HasClipRect: false, AnalyticRR: null, LayerDepth: 0);
        _clipTop = 0;
        _overlayDirtyInFrame = false;
        _d2dDrawing = false;
        _d2dHasPushedClip = false;

        try
        {
            if (_batchPipeline is not null)
            {
                if (_softwareHoldsFrame && !startsWithClear && _rgbaCache.Length >= Width * Height * 4)
                {
                    _batchPipeline.ClearActiveTarget(Color.Transparent);
                    var full = new RectF(0f, 0f, Width, Height);
                    Transform2D id = Transform2D.Identity;
                    AnalyticClipRoundRect? noClip = null;
                    _batchPipeline.EnqueueImage(in id, new RgbaImage(Width, Height, _rgbaCache, true), full, full, false, false, 1f, full, false, in noClip);
                }
                else if (!startsWithClear && !_gpuHasFrame)
                {
                    _batchPipeline.ClearActiveTarget(Color.Transparent);
                }
            }
            else
            {
                BeginD2dDrawing();
                if (startsWithClear || _softwareHoldsFrame || !_gpuHasFrame)
                {
                    D2D1D3D11Interop.Clear(_d2dContext, new D2D1D3D11Interop.D2D1_COLOR_F(0f, 0f, 0f, 0f));
                }
                if (_softwareHoldsFrame && !startsWithClear && _rgbaCache.Length >= Width * Height * 4)
                {
                    var full = new RectF(0f, 0f, Width, Height);
                    DrawImageD2d(new RgbaImage(Width, Height, _rgbaCache, true), full, full, 1f);
                }
            }

            for (int i = 0; i < ops.Length; i++)
            {
                ref readonly DrawOp op = ref ops[i];
                if (!_d2dDrawing)
                {
                    if (op.Kind == DrawOpKind.PushTransform)
                    {
                        ref readonly Transform2D cur = ref _xfArr[_xfTop];
                        Transform2D next = cur.IsIdentity ? op.Transform : Transform2D.Multiply(op.Transform, in cur);
                        PushTransformState(in next);
                        continue;
                    }
                    if (op.Kind == DrawOpKind.PopTransform)
                    {
                        if (_xfTop > 0) _xfTop--;
                        continue;
                    }
                }
                ExecuteGpuOp(in op, buffer);
            }

            // 補收未關閉的 SaveLayer
            if (_batchPipeline is not null)
            {
                while (_batchPipeline.ActiveLayerDepth > 0)
                {
                    EndD2dDrawingIfActive();
                    _batchPipeline.EndSaveLayer();
                }
                _batchPipeline.Flush();
            }

            EndD2dDrawingIfActive();
            D3D11BatchInterop.Flush(_d3dContext);

            _cacheValid = false;
            _softwareHoldsFrame = false;
            _gpuHasFrame = true;

            long elapsedUs = ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency);
            LastStats = new GraphicsFrameStats(BackendName, ops.Length, elapsedUs, UsedGpu: true);
        }
        finally
        {
            if (_d2dDrawing)
            {
                try { EndD2dDrawingIfActive(); } catch { _d2dDrawing = false; }
            }
            ReleaseFrameBitmapCache();
        }
    }

    private void ReleaseFrameBitmapCache()
    {
        if (_frameBitmapCache.Count == 0) return;
        foreach (nint bmp in _frameBitmapCache.Values)
        {
            ComNative.ComRelease(bmp);
        }
        _frameBitmapCache.Clear();
    }

    private void EnsureRgbaCacheAllocated()
    {
        int needed = Width * Height * 4;
        if (_rgbaCache.Length != needed)
        {
            _rgbaCache = GC.AllocateUninitializedArray<byte>(needed);
        }
    }

    public bool TryCopyRgba(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = Width * Height * 4;
        if (destination.Length < needed) return false;

        if (_cacheValid)
        {
            _rgbaCache.AsSpan(0, needed).CopyTo(destination);
            return true;
        }
        return ReadbackGpuTargetInto(destination);
    }

    public void EncodePng(IBufferWriter<byte> writer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureRgbaCacheAllocated();
        if (!_cacheValid && ReadbackGpuTargetInto(_rgbaCache)) _cacheValid = true;
        PngCodec.Encode(_rgbaCache.AsSpan(0, Width * Height * 4), Width, Height, writer);
    }

    private bool ReadbackGpuTargetInto(Span<byte> destination)
    {
        if (_stagingTexture == 0 || _rtTexture == 0) return false;
        D3D11BatchInterop.CopyResource(_d3dContext, _stagingTexture, _rtTexture);
        if (D3D11BatchInterop.Map(_d3dContext, _stagingTexture, 0, D3D11BatchInterop.D3D11_MAP_READ, 0, out D3D11BatchInterop.D3D11_MAPPED_SUBRESOURCE mapped) < 0)
            return false;

        try
        {
            byte* basePtr = (byte*)mapped.pData;
            fixed (byte* dstBase = destination)
            {
                if (_isRgbaTarget)
                {
                    ReadbackPremulRgbaRows(basePtr, dstBase, Width, Height, (int)mapped.RowPitch);
                }
                else
                {
                    ReadbackPremulBgraRows(basePtr, dstBase, Width, Height, (int)mapped.RowPitch);
                }
            }
            return true;
        }
        finally
        {
            D3D11BatchInterop.Unmap(_d3dContext, _stagingTexture, 0);
        }
    }

    private static void ReadbackPremulRgbaRows(byte* basePtr, byte* dstBase, int width, int height, int pitch)
    {
        Vector512<uint> alphaMask512 = Vector512.Create(0xFF000000u);
        Vector256<uint> alphaMask256 = Vector256.Create(0xFF000000u);
        int rowBytes = width * 4;

        for (int y = 0; y < height; y++)
        {
            byte* srcRowBytes = basePtr + (y * pitch);
            byte* dstRowBytes = dstBase + (y * rowBytes);
            int x = 0;

            if (Avx512F.IsSupported && width >= 16)
            {
                int lim16 = width - 15;
                for (; x < lim16; x += 16)
                {
                    Vector512<uint> v = Vector512.Load((uint*)(srcRowBytes + (x * 4)));
                    if (Vector512.EqualsAll(Avx512F.And(v, alphaMask512), alphaMask512))
                    {
                        v.Store((uint*)(dstRowBytes + (x * 4)));
                    }
                    else
                    {
                        UnpremulRgbaScalar((uint*)(srcRowBytes + (x * 4)), (uint*)(dstRowBytes + (x * 4)), 16);
                    }
                }
            }

            if (Avx2.IsSupported && x + 8 <= width)
            {
                int lim8 = width - 7;
                for (; x < lim8; x += 8)
                {
                    Vector256<uint> v = Vector256.Load((uint*)(srcRowBytes + (x * 4)));
                    int opaqueMask = Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(v, alphaMask256), alphaMask256).AsByte());
                    if (opaqueMask == -1)
                    {
                        v.Store((uint*)(dstRowBytes + (x * 4)));
                    }
                    else
                    {
                        UnpremulRgbaScalar((uint*)(srcRowBytes + (x * 4)), (uint*)(dstRowBytes + (x * 4)), 8);
                    }
                }
            }

            if (x < width)
            {
                UnpremulRgbaScalar((uint*)(srcRowBytes + (x * 4)), (uint*)(dstRowBytes + (x * 4)), width - x);
            }
        }
    }

    private static void ReadbackPremulBgraRows(byte* basePtr, byte* dstBase, int width, int height, int pitch)
    {
        Vector256<byte> shuf256 = Vector256.Create(
            (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
            2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
        Vector512<byte> shuf512 = Avx512BW.IsSupported ? Vector512.Create(shuf256, shuf256) : default;
        Vector512<uint> alphaMask512 = Vector512.Create(0xFF000000u);
        Vector256<uint> alphaMask256 = Vector256.Create(0xFF000000u);
        int rowBytes = width * 4;

        for (int y = 0; y < height; y++)
        {
            byte* srcRowBytes = basePtr + (y * pitch);
            byte* dstRowBytes = dstBase + (y * rowBytes);
            int x = 0;

            if (Avx512BW.IsSupported && width >= 16)
            {
                int lim16 = width - 15;
                for (; x < lim16; x += 16)
                {
                    Vector512<byte> v = Vector512.Load(srcRowBytes + (x * 4));
                    if (Vector512.EqualsAll(Avx512F.And(v.AsUInt32(), alphaMask512), alphaMask512))
                    {
                        Avx512BW.Shuffle(v, shuf512).Store(dstRowBytes + (x * 4));
                    }
                    else
                    {
                        UnpremulBgraToRgbaScalar((uint*)(srcRowBytes + (x * 4)), (uint*)(dstRowBytes + (x * 4)), 16);
                    }
                }
            }

            if (Avx2.IsSupported && x + 8 <= width)
            {
                int lim8 = width - 7;
                for (; x < lim8; x += 8)
                {
                    Vector256<byte> v = Vector256.Load(srcRowBytes + (x * 4));
                    int opaqueMask = Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(v.AsUInt32(), alphaMask256), alphaMask256).AsByte());
                    if (opaqueMask == -1)
                    {
                        Avx2.Shuffle(v, shuf256).Store(dstRowBytes + (x * 4));
                    }
                    else
                    {
                        UnpremulBgraToRgbaScalar((uint*)(srcRowBytes + (x * 4)), (uint*)(dstRowBytes + (x * 4)), 8);
                    }
                }
            }

            if (x < width)
            {
                UnpremulBgraToRgbaScalar((uint*)(srcRowBytes + (x * 4)), (uint*)(dstRowBytes + (x * 4)), width - x);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpremulRgbaScalar(uint* srcRow, uint* dstRow, int count)
    {
        for (int i = 0; i < count; i++)
        {
            uint px = srcRow[i];
            uint a = px >> 24;
            if (a == 255u)
            {
                dstRow[i] = px;
            }
            else if (a == 0u)
            {
                dstRow[i] = 0u;
            }
            else
            {
                uint r = px & 0xFFu;
                uint g = (px >> 8) & 0xFFu;
                uint b = (px >> 16) & 0xFFu;
                uint halfA = a >> 1;
                uint ur = Math.Min(255u, ((r * 255u) + halfA) / a);
                uint ug = Math.Min(255u, ((g * 255u) + halfA) / a);
                uint ub = Math.Min(255u, ((b * 255u) + halfA) / a);
                dstRow[i] = ur | (ug << 8) | (ub << 16) | (a << 24);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpremulBgraToRgbaScalar(uint* srcRow, uint* dstRow, int count)
    {
        for (int i = 0; i < count; i++)
        {
            uint px = srcRow[i];
            uint a = px >> 24;
            if (a == 255u)
            {
                dstRow[i] = (px & 0xFF00FF00u) | ((px & 0x00FF0000u) >> 16) | ((px & 0x000000FFu) << 16);
            }
            else if (a == 0u)
            {
                dstRow[i] = 0u;
            }
            else
            {
                uint b = px & 0xFFu;
                uint g = (px >> 8) & 0xFFu;
                uint r = (px >> 16) & 0xFFu;
                uint halfA = a >> 1;
                uint ur = Math.Min(255u, ((r * 255u) + halfA) / a);
                uint ug = Math.Min(255u, ((g * 255u) + halfA) / a);
                uint ub = Math.Min(255u, ((b * 255u) + halfA) / a);
                dstRow[i] = ur | (ug << 8) | (ub << 16) | (a << 24);
            }
        }
    }

    ~D2D1HardwareGraphicsBackend() => Dispose(disposing: false);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        if (disposing)
        {
            _filterEffects?.Dispose(); _filterEffects = null;
            _pathMaskAtlas?.Dispose(); _pathMaskAtlas = null;
            _batchPipeline?.Dispose(); _batchPipeline = null;
            _geometryCache?.Dispose(); _geometryCache = null;
        }

        nint d2dContext = Interlocked.Exchange(ref _d2dContext, 0);
        nint gaussianBlurOutput = Interlocked.Exchange(ref _gaussianBlurOutput, 0);
        nint gaussianBlurEffect = Interlocked.Exchange(ref _gaussianBlurEffect, 0);
        nint colorMatrixOutput = Interlocked.Exchange(ref _colorMatrixOutput, 0);
        nint colorMatrixEffect = Interlocked.Exchange(ref _colorMatrixEffect, 0);
        nint effectSrcBitmap = Interlocked.Exchange(ref _effectSrcBitmap, 0);
        nint cachedRrClipGeo = Interlocked.Exchange(ref _cachedRrClipGeo, 0);
        nint overlayBitmap = Interlocked.Exchange(ref _overlayBitmap, 0);
        nint targetBitmap = Interlocked.Exchange(ref _targetBitmap, 0);
        nint rtv = Interlocked.Exchange(ref _rtv, 0);
        nint stagingTexture = Interlocked.Exchange(ref _stagingTexture, 0);
        nint rtTexture = Interlocked.Exchange(ref _rtTexture, 0);
        nint d2dDevice = Interlocked.Exchange(ref _d2dDevice, 0);
        nint d2dFactory = Interlocked.Exchange(ref _d2dFactory, 0);
        nint d3dContext = Interlocked.Exchange(ref _d3dContext, 0);
        nint d3dDevice = Interlocked.Exchange(ref _d3dDevice, 0);

        try
        {
            if (d2dContext != 0) D2D1D3D11Interop.DcSetTarget(d2dContext, 0);
            ComNative.ComRelease(gaussianBlurOutput);
            ComNative.ComRelease(gaussianBlurEffect);
            ComNative.ComRelease(colorMatrixOutput);
            ComNative.ComRelease(colorMatrixEffect);
            ComNative.ComRelease(effectSrcBitmap);
            ComNative.ComRelease(cachedRrClipGeo);
            ComNative.ComRelease(overlayBitmap);
            ComNative.ComRelease(targetBitmap);
            ComNative.ComRelease(rtv);
            ComNative.ComRelease(stagingTexture);
            ComNative.ComRelease(rtTexture);
            ComNative.ComRelease(d2dContext);
            ComNative.ComRelease(d2dDevice);
            ComNative.ComRelease(d2dFactory);
            ComNative.ComRelease(d3dContext);
            ComNative.ComRelease(d3dDevice);
        }
        catch when (!disposing)
        {
            // Finalizer 路徑禁止拋出例外。
        }

        _memoryPressure.Release();
        if (disposing)
        {
            ReleaseFrameBitmapCache();
            _overlayTileBackend?.Dispose();
            _overlayTileBackend = null;
            _softwareFallback?.Dispose();
        }
    }
}

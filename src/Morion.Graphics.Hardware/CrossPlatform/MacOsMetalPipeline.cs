using System.Runtime.InteropServices;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// macOS Metal 離屏 2D 渲染管線：持有持久 <c>RGBA8Unorm</c> 離屏紋理、預乘 Alpha 混合 <c>MTLRenderPipelineState</c>、
/// 線性／最近鄰取樣器，以及單幀資源生命週期管理（避免同幀多重覆寫競態）。
/// 框架緩衝區儲存預乘 Alpha，讀回時反預乘為直通 Alpha RGBA。
/// </summary>
internal sealed unsafe class MacOsMetalPipeline : IDisposable
{
    private readonly IMetalNativeBridge _bridge;
    private readonly nint _device;
    private readonly nint _commandQueue;
    private readonly Dictionary<RgbaImage, nint> _frameImageTextures = new(ReferenceEqualityComparer.Instance);
    private readonly List<nint> _frameTransientTextures = [];

    private nint _library;
    private nint _vertexFn;
    private nint _fragmentFn;
    private nint _pipelineState;
    private nint _linearSampler;
    private nint _nearestSampler;
    private nint _renderTarget;
    private nint _dummyTexture;

    private nint _framePool;
    private nint _commandBuffer;
    private nint _encoder;
    private MtlScissorRect _activeScissor;
    private bool _inFrame;
    private bool _disposed;

    internal MacOsMetalPipeline(IMetalNativeBridge bridge, nint device, nint commandQueue, int width, int height)
    {
        _bridge = bridge;
        _device = device;
        _commandQueue = commandQueue;

        try
        {
            _library = _bridge.NewLibraryWithSource(_device, MacOsMetalShaderSource.Pipeline2D, out string? libErr);
            if (_library == 0)
                throw new InvalidOperationException($"Metal 2D MSL library compile failed: {libErr ?? "unknown"}");

            _vertexFn = _bridge.NewFunctionWithName(_library, MacOsMetalShaderSource.VertexEntryPoint);
            _fragmentFn = _bridge.NewFunctionWithName(_library, MacOsMetalShaderSource.FragmentEntryPoint);
            if (_vertexFn == 0 || _fragmentFn == 0)
                throw new InvalidOperationException("Metal 2D shader entrypoints not found.");

            _pipelineState = _bridge.NewRenderPipelineState(
                _device, _vertexFn, _fragmentFn, MetalConstants.PixelFormatRgba8Unorm, blendingEnabled: true, out string? pipeErr);
            if (_pipelineState == 0)
                throw new InvalidOperationException($"Metal 2D render pipeline creation failed: {pipeErr ?? "unknown"}");

            _linearSampler = _bridge.NewSamplerState(_device, MetalConstants.SamplerFilterLinear, MetalConstants.SamplerAddressClampToEdge);
            _nearestSampler = _bridge.NewSamplerState(_device, MetalConstants.SamplerFilterNearest, MetalConstants.SamplerAddressClampToEdge);
            if (_linearSampler == 0 || _nearestSampler == 0)
                throw new InvalidOperationException("Metal sampler state creation failed.");

            _dummyTexture = _bridge.NewTexture2D(
                _device, 1, 1, MetalConstants.PixelFormatRgba8Unorm, MetalConstants.TextureUsageShaderRead, TextureStorageMode);
            if (_dummyTexture == 0)
                throw new InvalidOperationException("Metal placeholder texture creation failed.");
            byte* zeroPixel = stackalloc byte[4] { 0, 0, 0, 0 };
            _bridge.ReplaceTextureRegion(_dummyTexture, MtlRegion.Make2D(0, 0, 1, 1), (nint)zeroPixel, 4, 4);

            Resize(width, height);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal int Width { get; private set; }
    internal int Height { get; private set; }
    private nuint TextureStorageMode => _bridge.IsManagedStorage ? MetalConstants.StorageModeManaged : MetalConstants.StorageModeShared;

    /// <summary>（重新）配置與表面同尺寸之離屏 <c>RGBA8Unorm</c> 紋理。</summary>
    internal void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        if (_renderTarget != 0)
        {
            _bridge.Release(_renderTarget);
            _renderTarget = 0;
        }
        nuint usage = MetalConstants.TextureUsageShaderRead | MetalConstants.TextureUsageRenderTarget;
        _renderTarget = _bridge.NewTexture2D(_device, Width, Height, MetalConstants.PixelFormatRgba8Unorm, usage, TextureStorageMode);
        if (_renderTarget == 0)
            throw new InvalidOperationException($"Metal render target allocation failed for {Width}x{Height}.");
    }

    /// <summary>開啟新幀的 CommandBuffer，並依 <paramref name="clearTarget"/> 決定清空或保留目標紋理內容。</summary>
    internal void BeginFrame(bool clearTarget = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _framePool = _bridge.PushAutoreleasePool();
        _commandBuffer = _bridge.CreateCommandBuffer(_commandQueue);
        if (_commandBuffer == 0)
        {
            _bridge.PopAutoreleasePool(_framePool);
            _framePool = 0;
            throw new InvalidOperationException("Metal command buffer creation failed.");
        }
        _inFrame = true;
        _activeScissor = new MtlScissorRect(0, 0, (nuint)Width, (nuint)Height);
        BeginRenderPass(
            clearTarget ? MetalConstants.LoadActionClear : MetalConstants.LoadActionLoad,
            new MtlClearColor(0.0, 0.0, 0.0, 0.0));
    }

    /// <summary>結束單幀：必要時於 Managed 儲存模式執行 Blit 同步，提交並等待完成後釋放該幀暫存紋理。</summary>
    internal void EndFrame()
    {
        if (!_inFrame) return;
        try
        {
            if (_encoder != 0)
            {
                _bridge.EndEncoding(_encoder);
                _encoder = 0;
            }
            if (_bridge.IsManagedStorage)
            {
                nint blit = _bridge.CreateBlitCommandEncoder(_commandBuffer);
                if (blit != 0)
                {
                    _bridge.SynchronizeResource(blit, _renderTarget);
                    _bridge.EndEncoding(blit);
                }
            }
            _bridge.CommitCommandBuffer(_commandBuffer);
            _bridge.WaitUntilCompleted(_commandBuffer);
            nuint status = _bridge.GetCommandBufferStatus(_commandBuffer);
            if (status == MetalConstants.CommandBufferStatusError)
                throw new InvalidOperationException("Metal command buffer execution failed.");
        }
        finally
        {
            foreach (nint tex in _frameImageTextures.Values) _bridge.Release(tex);
            _frameImageTextures.Clear();
            foreach (nint tex in _frameTransientTextures) _bridge.Release(tex);
            _frameTransientTextures.Clear();
            _commandBuffer = 0;
            _encoder = 0;
            _inFrame = false;
            if (_framePool != 0)
            {
                _bridge.PopAutoreleasePool(_framePool);
                _framePool = 0;
            }
        }
    }

    /// <summary>設定並夾限整數像素剪裁矩形（<c>floor</c>/<c>ceil</c> 與軟體後端一致）；<c>null</c> 代表全畫面。</summary>
    internal void SetScissor(RectF? clip)
    {
        MtlScissorRect rect = ClampScissorRect(clip, Width, Height);
        _activeScissor = rect;
        if (_encoder != 0) _bridge.SetScissorRect(_encoder, rect);
    }

    /// <summary>以指定色整面清除（忽略剪裁，與軟體後端 <c>Clear</c> 語意一致）。</summary>
    internal void Clear(Color color)
    {
        float a = color.A / 255f;
        var clear = new MtlClearColor((color.R / 255f) * a, (color.G / 255f) * a, (color.B / 255f) * a, a);
        MtlScissorRect savedScissor = _activeScissor;
        if (_encoder != 0)
        {
            _bridge.EndEncoding(_encoder);
            _encoder = 0;
        }
        BeginRenderPass(MetalConstants.LoadActionClear, clear);
        _activeScissor = savedScissor;
    }

    internal void FillRoundRect(in Transform2D xf, RectF bounds, float radius, Color color, float alpha) =>
        DrawShape(MacOsMetalShaderSource.KindRoundRectFill, in xf, bounds, radius, 0f, color, alpha, 0f, _dummyTexture, _linearSampler);

    internal void StrokeRoundRect(in Transform2D xf, RectF bounds, float radius, float strokeWidth, Color color, float alpha) =>
        DrawShape(MacOsMetalShaderSource.KindRoundRectStroke, in xf, bounds, radius, strokeWidth * 0.5f, color, alpha, 0f, _dummyTexture, _linearSampler);

    internal void FillEllipse(in Transform2D xf, RectF bounds, Color color, float alpha) =>
        DrawShape(MacOsMetalShaderSource.KindEllipseFill, in xf, bounds, 0f, 0f, color, alpha, 0f, _dummyTexture, _linearSampler);

    internal void StrokeEllipse(in Transform2D xf, RectF bounds, float strokeWidth, Color color, float alpha) =>
        DrawShape(MacOsMetalShaderSource.KindEllipseStroke, in xf, bounds, 0f, strokeWidth * 0.5f, color, alpha, 0f, _dummyTexture, _linearSampler);

    internal void DrawLine(in Transform2D xf, PointF a, PointF b, float strokeWidth, StrokeCap cap, Color color, float alpha)
    {
        float hs = strokeWidth * 0.5f;
        float minX = MathF.Min(a.X, b.X) - hs, minY = MathF.Min(a.Y, b.Y) - hs;
        float maxX = MathF.Max(a.X, b.X) + hs, maxY = MathF.Max(a.Y, b.Y) + hs;
        var box = new RectF(minX, minY, maxX - minX, maxY - minY);
        MacOsMetalShaderSource.FragmentUniforms u = default;
        u.LineAx = a.X; u.LineAy = a.Y; u.LineBx = b.X; u.LineBy = b.Y;
        DrawShapeCore(MacOsMetalShaderSource.KindLine, in xf, box, 0f, hs, color, alpha, (float)(int)cap, ref u, _dummyTexture, _linearSampler);
    }

    internal void FillLinearGradient(in Transform2D xf, RectF bounds, float radius, float angleDegrees, ReadOnlySpan<GradientStop> stops, float alpha)
    {
        int n = Math.Min(stops.Length, MacOsMetalShaderSource.MaxGradientStops);
        if (n == 0) return;
        MacOsMetalShaderSource.FragmentUniforms u = default;
        PackStops(ref u, stops, n);
        float rad = angleDegrees * (MathF.PI / 180f);
        u.GradX = bounds.X;
        u.GradY = bounds.Y;
        u.GradW = MathF.Max(1f, bounds.Width);
        u.GradH = MathF.Max(1f, bounds.Height);
        u.GradP0 = MathF.Cos(rad);
        u.GradP1 = MathF.Sin(rad);
        DrawShapeCore(MacOsMetalShaderSource.KindLinearGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0f, ref u, _dummyTexture, _linearSampler);
    }

    internal void FillRadialGradient(
        in Transform2D xf,
        RectF bounds,
        float radius,
        PointF centerNorm,
        float radiusNorm,
        ReadOnlySpan<GradientStop> stops,
        float alpha)
    {
        int n = Math.Min(stops.Length, MacOsMetalShaderSource.MaxGradientStops);
        if (n == 0) return;
        MacOsMetalShaderSource.FragmentUniforms u = default;
        PackStops(ref u, stops, n);
        u.GradX = bounds.X;
        u.GradY = bounds.Y;
        u.GradW = MathF.Max(1f, bounds.Width);
        u.GradH = MathF.Max(1f, bounds.Height);
        u.GradP0 = centerNorm.X;
        u.GradP1 = centerNorm.Y;
        u.GradP2 = MathF.Max(0.05f, radiusNorm);
        DrawShapeCore(MacOsMetalShaderSource.KindRadialGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0f, ref u, _dummyTexture, _linearSampler);
    }

    internal void DrawImage(in Transform2D xf, RgbaImage image, RectF dest, RectF src, bool flipH, bool flipV, float alpha)
    {
        if (dest.IsEmpty || src.IsEmpty) return;
        nint tex = GetFrameImageTexture(image);
        if (tex == 0) return;
        float iw = MathF.Max(1f, image.Width), ih = MathF.Max(1f, image.Height);
        float du = src.Width / iw, dv = src.Height / ih;
        float u0 = src.X / iw, v0 = src.Y / ih;
        if (flipH) { u0 += du; du = -du; }
        if (flipV) { v0 += dv; dv = -dv; }
        MacOsMetalShaderSource.FragmentUniforms u = default;
        u.UvU0 = u0; u.UvV0 = v0; u.UvDu = du; u.UvDv = dv;
        DrawShapeCore(MacOsMetalShaderSource.KindImage, in xf, dest, 0f, 0f, Color.White, alpha, 0f, ref u, tex, _linearSampler);
    }

    /// <summary>將軟體光柵產生之透明全畫面直通 Alpha RGBA 疊加層，以獨立單幀紋理與最近鄰取樣合成至目標紋理。</summary>
    internal void DrawOverlay(ReadOnlySpan<byte> rgba)
    {
        if (rgba.Length < Width * Height * 4) return;
        nint tex = _bridge.NewTexture2D(
            _device, Width, Height, MetalConstants.PixelFormatRgba8Unorm, MetalConstants.TextureUsageShaderRead, TextureStorageMode);
        if (tex == 0) return;
        _frameTransientTextures.Add(tex);
        fixed (byte* p = rgba)
        {
            _bridge.ReplaceTextureRegion(tex, MtlRegion.Make2D(0, 0, (nuint)Width, (nuint)Height), (nint)p, rgba.Length, (nuint)(Width * 4));
        }

        MacOsMetalShaderSource.FragmentUniforms u = default;
        u.UvU0 = 0f; u.UvV0 = 0f; u.UvDu = 1f; u.UvDv = 1f;
        Transform2D identity = Transform2D.Identity;
        DrawShapeCore(
            MacOsMetalShaderSource.KindImage, in identity, new RectF(0f, 0f, Width, Height),
            0f, 0f, Color.White, 1f, 0f, ref u, tex, _nearestSampler);
    }

    /// <summary>由離屏紋理讀回預乘 RGBA8 像素並反預乘為直通 Alpha RGBA。</summary>
    internal void ReadPixels(byte[] destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int needed = Width * Height * 4;
        if (destination.Length < needed)
            throw new ArgumentException($"Destination buffer must hold at least {needed} bytes.", nameof(destination));
        fixed (byte* p = destination)
        {
            _bridge.GetTextureBytes(
                _renderTarget,
                (nint)p,
                needed,
                (nuint)(Width * 4),
                MtlRegion.Make2D(0, 0, (nuint)Width, (nuint)Height));
        }
        UnpremultiplyRgba(destination.AsSpan(0, needed));
    }

    /// <summary>計算並夾限至目標尺寸範圍之 Metal 剪裁矩形（<c>width/height</c> 至少為 0）。</summary>
    internal static MtlScissorRect ClampScissorRect(RectF? clip, int width, int height)
    {
        if (clip is null) return new MtlScissorRect(0, 0, (nuint)width, (nuint)height);
        RectF c = clip.Value;
        int x0 = Math.Clamp((int)MathF.Floor(c.Left), 0, width);
        int y0 = Math.Clamp((int)MathF.Floor(c.Top), 0, height);
        int x1 = Math.Clamp((int)MathF.Ceiling(c.Right), x0, width);
        int y1 = Math.Clamp((int)MathF.Ceiling(c.Bottom), y0, height);
        return new MtlScissorRect((nuint)x0, (nuint)y0, (nuint)(x1 - x0), (nuint)(y1 - y0));
    }

    /// <summary>就地將預乘 Alpha RGBA 轉換為直通 Alpha RGBA。</summary>
    internal static void UnpremultiplyRgba(Span<byte> rgba)
    {
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            uint a = rgba[i + 3];
            if (a == 255u) continue;
            if (a == 0u)
            {
                rgba[i] = 0; rgba[i + 1] = 0; rgba[i + 2] = 0;
                continue;
            }
            uint half = a >> 1;
            rgba[i] = (byte)Math.Min(255u, ((rgba[i] * 255u) + half) / a);
            rgba[i + 1] = (byte)Math.Min(255u, ((rgba[i + 1] * 255u) + half) / a);
            rgba[i + 2] = (byte)Math.Min(255u, ((rgba[i + 2] * 255u) + half) / a);
        }
    }

    private void BeginRenderPass(nuint loadAction, MtlClearColor clearColor)
    {
        nint pass = _bridge.CreateRenderPassDescriptor(_renderTarget, loadAction, MetalConstants.StoreActionStore, clearColor);
        if (pass == 0) throw new InvalidOperationException("Metal render pass descriptor creation failed.");
        _encoder = _bridge.CreateRenderCommandEncoder(_commandBuffer, pass);
        if (_encoder == 0) throw new InvalidOperationException("Metal render command encoder creation failed.");
        _bridge.SetRenderPipelineState(_encoder, _pipelineState);
        _bridge.SetViewport(_encoder, new MtlViewport(0.0, 0.0, Width, Height, 0.0, 1.0));
        _bridge.SetScissorRect(_encoder, _activeScissor);
    }

    private void DrawShape(
        int kind, in Transform2D xf, RectF localBounds, float radius, float strokeHalf,
        Color color, float alpha, float cap, nint texture, nint sampler)
    {
        MacOsMetalShaderSource.FragmentUniforms u = default;
        DrawShapeCore(kind, in xf, localBounds, radius, strokeHalf, color, alpha, cap, ref u, texture, sampler);
    }

    private void DrawShapeCore(
        int kind, in Transform2D xf, RectF localBounds, float radius, float strokeHalf,
        Color color, float alpha, float cap, ref MacOsMetalShaderSource.FragmentUniforms u, nint texture, nint sampler)
    {
        if (!xf.TryInvert(out Transform2D inv)) return;
        float detScale = MathF.Sqrt(MathF.Abs(xf.Determinant));
        float margin = strokeHalf + (1.5f / MathF.Max(1e-3f, detScale));
        float x0 = localBounds.Left - margin, y0 = localBounds.Top - margin;
        float x1 = localBounds.Right + margin, y1 = localBounds.Bottom + margin;
        PointF c0 = xf.TransformPoint(new PointF(x0, y0));
        PointF c1 = xf.TransformPoint(new PointF(x1, y0));
        PointF c2 = xf.TransformPoint(new PointF(x1, y1));
        PointF c3 = xf.TransformPoint(new PointF(x0, y1));
        float bx0 = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
        float by0 = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
        float bx1 = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
        float by1 = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));
        if (bx1 <= 0f || by1 <= 0f || bx0 >= Width || by0 >= Height) return;

        // Metal setScissorRect 支援 width=0/height=0，空剪裁時直接略過繪製。
        if (_activeScissor.Width == 0 || _activeScissor.Height == 0) return;

        float hx = localBounds.Width * 0.5f, hy = localBounds.Height * 0.5f;
        var vu = new MacOsMetalShaderSource.VertexUniforms
        {
            BoxX0 = bx0, BoxY0 = by0, BoxX1 = bx1, BoxY1 = by1,
            ViewW = Width, ViewH = Height
        };

        u.InvM11 = inv.M11; u.InvM12 = inv.M12; u.InvM21 = inv.M21; u.InvM22 = inv.M22;
        u.InvTx = inv.Tx; u.InvTy = inv.Ty; u.Kind = kind;
        u.RectMidX = localBounds.MidX; u.RectMidY = localBounds.MidY; u.RectHalfW = hx; u.RectHalfH = hy;
        u.Radius = Math.Clamp(radius, 0f, MathF.Min(hx, hy));
        u.StrokeHalf = strokeHalf;
        u.Scale = detScale;
        u.Cap = cap;
        u.ColorR = color.R / 255f; u.ColorG = color.G / 255f; u.ColorB = color.B / 255f;
        u.ColorA = (color.A / 255f) * alpha;

        _bridge.SetVertexBytes(_encoder, (nint)(&vu), sizeof(MacOsMetalShaderSource.VertexUniforms), 0);
        fixed (MacOsMetalShaderSource.FragmentUniforms* pf = &u)
        {
            _bridge.SetFragmentBytes(_encoder, (nint)pf, sizeof(MacOsMetalShaderSource.FragmentUniforms), 0);
        }
        _bridge.SetFragmentTexture(_encoder, texture, 0);
        _bridge.SetFragmentSamplerState(_encoder, sampler, 0);
        _bridge.DrawPrimitives(_encoder, MetalConstants.PrimitiveTypeTriangleStrip, 0, 4);
    }

    private static void PackStops(ref MacOsMetalShaderSource.FragmentUniforms u, ReadOnlySpan<GradientStop> stops, int count)
    {
        u.StopCount = count;
        for (int i = 0; i < count; i++)
        {
            Color sc = stops[i].Color;
            u.StopOffsets[i] = stops[i].Offset;
            u.StopColors[(i * 4) + 0] = sc.R / 255f;
            u.StopColors[(i * 4) + 1] = sc.G / 255f;
            u.StopColors[(i * 4) + 2] = sc.B / 255f;
            u.StopColors[(i * 4) + 3] = sc.A / 255f;
        }
    }

    private nint GetFrameImageTexture(RgbaImage image)
    {
        if (_frameImageTextures.TryGetValue(image, out nint existing)) return existing;
        nint tex = _bridge.NewTexture2D(
            _device, image.Width, image.Height, MetalConstants.PixelFormatRgba8Unorm, MetalConstants.TextureUsageShaderRead, TextureStorageMode);
        if (tex == 0) return 0;
        fixed (byte* p = image.RgbaPixels)
        {
            _bridge.ReplaceTextureRegion(
                tex, MtlRegion.Make2D(0, 0, (nuint)image.Width, (nuint)image.Height), (nint)p, image.RgbaPixels.Length, (nuint)(image.Width * 4));
        }
        _frameImageTextures[image] = tex;
        return tex;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (nint tex in _frameImageTextures.Values) _bridge.Release(tex);
        _frameImageTextures.Clear();
        foreach (nint tex in _frameTransientTextures) _bridge.Release(tex);
        _frameTransientTextures.Clear();
        if (_renderTarget != 0) { _bridge.Release(_renderTarget); _renderTarget = 0; }
        if (_dummyTexture != 0) { _bridge.Release(_dummyTexture); _dummyTexture = 0; }
        if (_linearSampler != 0) { _bridge.Release(_linearSampler); _linearSampler = 0; }
        if (_nearestSampler != 0) { _bridge.Release(_nearestSampler); _nearestSampler = 0; }
        if (_pipelineState != 0) { _bridge.Release(_pipelineState); _pipelineState = 0; }
        if (_fragmentFn != 0) { _bridge.Release(_fragmentFn); _fragmentFn = 0; }
        if (_vertexFn != 0) { _bridge.Release(_vertexFn); _vertexFn = 0; }
        if (_library != 0) { _bridge.Release(_library); _library = 0; }
    }
}

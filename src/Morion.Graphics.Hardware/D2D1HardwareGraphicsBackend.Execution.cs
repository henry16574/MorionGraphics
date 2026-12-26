using Morion.Graphics.Typography;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Hardware;

public sealed unsafe partial class D2D1HardwareGraphicsBackend
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushTransformState(in Transform2D xf)
    {
        int nextTop = ++_xfTop;
        if (nextTop == _xfArr.Length)
        {
            Array.Resize(ref _xfArr, nextTop * 2);
        }
        _xfArr[nextTop] = xf;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushOpacityState(float opacity)
    {
        int nextTop = ++_opacityTop;
        if (nextTop == _opacityArr.Length)
        {
            Array.Resize(ref _opacityArr, nextTop * 2);
        }
        _opacityArr[nextTop] = opacity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushClipState(in GpuClipState clip)
    {
        int nextTop = ++_clipTop;
        if (nextTop == _clipArr.Length)
        {
            Array.Resize(ref _clipArr, nextTop * 2);
        }
        _clipArr[nextTop] = clip;
    }

    private void BeginD2dDrawing()
    {
        if (_d2dDrawing) return;

        if (_batchPipeline is not null)
        {
            _batchPipeline.Flush();
            _batchPipeline.UnbindForExternalContext();

            nint desiredTarget = _batchPipeline.ActiveLayerDepth > 0
                ? _batchPipeline.GetActiveLayerD2dBitmap()
                : _targetBitmap;
            if (desiredTarget != 0 && desiredTarget != _currentD2dTarget)
            {
                D2D1D3D11Interop.DcSetTarget(_d2dContext, desiredTarget);
                _currentD2dTarget = desiredTarget;
            }
        }

        D2D1D3D11Interop.BeginDraw(_d2dContext);
        _d2dDrawing = true;
        _d2dHasPushedClip = false; _d2dHasPushedRRClipLayer = false;

        var id = D2D1D3D11Interop.D2D1_MATRIX_3X2_F.Identity;
        D2D1D3D11Interop.SetTransform(_d2dContext, in id);

        ref readonly GpuClipState clip = ref _clipArr[_clipTop];
        if (clip.HasClipRect)
        {
            D2D1D3D11Interop.PushAxisAlignedClip(_d2dContext, ToD2DRect(clip.Rect));
            _d2dHasPushedClip = true;
        }
        if (clip.AnalyticRR is { } arr && _geometryCache is not null)
        {
            if (_cachedRrClipGeo == 0 ||
                _cachedRrClipBounds != arr.Bounds ||
                _cachedRrClipRadius != arr.Radius)
            {
                ComNative.ComRelease(_cachedRrClipGeo);
                _cachedRrClipGeo = 0;
                var rrPath = new VectorPath();
                rrPath.AddRoundRect(new RoundRect(arr.Bounds, arr.Radius));
                _cachedRrClipGeo = _geometryCache.GetOrBuildFillPathGeometry(rrPath);
                if (_cachedRrClipGeo != 0)
                {
                    _cachedRrClipBounds = arr.Bounds;
                    _cachedRrClipRadius = arr.Radius;
                }
            }
            if (_cachedRrClipGeo != 0)
            {
                var rrLp = new D2D1D3D11Interop.D2D1_LAYER_PARAMETERS
                {
                    ContentBounds = ToD2DRect(arr.Bounds),
                    GeometricMask = _cachedRrClipGeo,
                    MaskTransform = D2D1D3D11Interop.D2D1_MATRIX_3X2_F.Identity,
                    Opacity = 1f
                };
                D2D1D3D11Interop.PushLayer(_d2dContext, in rrLp);
                _d2dHasPushedRRClipLayer = true;
            }
        }

        ref readonly Transform2D xf = ref _xfArr[_xfTop];
        if (!xf.IsIdentity)
        {
            var m = new D2D1D3D11Interop.D2D1_MATRIX_3X2_F(xf.M11, xf.M12, xf.M21, xf.M22, xf.Tx, xf.Ty);
            D2D1D3D11Interop.SetTransform(_d2dContext, in m);
        }
    }

    private void EndD2dDrawingIfActive()
    {
        if (!_d2dDrawing) return;

        if (_d2dHasPushedRRClipLayer) { D2D1D3D11Interop.PopLayer(_d2dContext); _d2dHasPushedRRClipLayer = false; } if (_d2dHasPushedClip)
        {
            D2D1D3D11Interop.PopAxisAlignedClip(_d2dContext);
            _d2dHasPushedClip = false; _d2dHasPushedRRClipLayer = false;
        }

        int hr = D2D1D3D11Interop.EndDraw(_d2dContext);
        _d2dDrawing = false;
        _batchPipeline?.MarkStateDirty();
        if (hr < 0)
        {
            throw new InvalidOperationException($"ID2D1DeviceContext::EndDraw failed with HRESULT 0x{hr:X8}.");
        }
    }

    private void ExecuteGpuOp(in DrawOp op, CommandBuffer buffer)
    {
        float alpha = _opacityArr[_opacityTop] * op.Opacity;
        ref readonly Transform2D curXf = ref _xfArr[_xfTop];
        D3D11Batch2DPipeline? batch = _batchPipeline;

        switch (op.Kind)
        {
            case DrawOpKind.Clear:
                if (batch is not null && !_d2dDrawing)
                {
                    batch.ClearActiveTarget(op.Color);
                }
                else
                {
                    BeginD2dDrawing();
                    D2D1D3D11Interop.Clear(_d2dContext, ToD2DColor(op.Color, 1f));
                }
                break;

            case DrawOpKind.PushClip:
            {
                EndD2dDrawingIfActive();
                ref readonly GpuClipState curClip = ref _clipArr[_clipTop];
                RectF nextRect = curClip.Rect.Intersect(curXf.MapRect(op.Bounds));
                PushClipState(new GpuClipState(nextRect, HasClipRect: true, curClip.AnalyticRR, curClip.LayerDepth));
                break;
            }

            case DrawOpKind.PushClipRoundRect:
            {
                EndD2dDrawingIfActive();
                ref readonly GpuClipState curClip = ref _clipArr[_clipTop];
                var pair = buffer.GetRoundRectPair(op.ResourceIndex);
                RectF mapped = curXf.MapRect(pair.Outer.Rect);
                RectF tight = curClip.Rect.Intersect(mapped);
                float scaledR = pair.Outer.TopLeft.Rx * MathF.Abs(curXf.M11);
                AnalyticClipRoundRect? rr = scaledR > 0f
                    ? new AnalyticClipRoundRect(mapped, scaledR, op.FlagA)
                    : curClip.AnalyticRR;
                PushClipState(new GpuClipState(tight, HasClipRect: true, rr, curClip.LayerDepth));
                break;
            }

            case DrawOpKind.PopClip:
                EndD2dDrawingIfActive();
                if (_clipTop > 0)
                {
                    int curDepth = batch?.ActiveLayerDepth ?? 0;
                    if (_clipArr[_clipTop].LayerDepth == curDepth)
                    {
                        _clipTop--;
                    }
                }
                break;

            case DrawOpKind.PushTransform:
            {
                Transform2D next = curXf.IsIdentity ? op.Transform : Transform2D.Multiply(op.Transform, in curXf);
                PushTransformState(in next);
                if (_d2dDrawing)
                {
                    var m = new D2D1D3D11Interop.D2D1_MATRIX_3X2_F(next.M11, next.M12, next.M21, next.M22, next.Tx, next.Ty);
                    D2D1D3D11Interop.SetTransform(_d2dContext, in m);
                }
                break;
            }

            case DrawOpKind.PopTransform:
                if (_xfTop > 0)
                {
                    _xfTop--;
                    if (_d2dDrawing)
                    {
                        ref readonly Transform2D prev = ref _xfArr[_xfTop];
                        var m = new D2D1D3D11Interop.D2D1_MATRIX_3X2_F(prev.M11, prev.M12, prev.M21, prev.M22, prev.Tx, prev.Ty);
                        D2D1D3D11Interop.SetTransform(_d2dContext, in m);
                    }
                }
                break;

            case DrawOpKind.PushOpacity:
                PushOpacityState(_opacityArr[_opacityTop] * Math.Clamp(op.Opacity, 0f, 1f));
                break;

            case DrawOpKind.PopOpacity:
                if (_opacityTop > 0) _opacityTop--;
                break;

            case DrawOpKind.SaveLayer:
            {
                EndD2dDrawingIfActive();
                LayerPaint? lp = buffer.GetLayerPaint(op.ResourceIndex);
                float layerOpacity = lp is not null ? Math.Clamp(lp.Opacity, 0f, 1f) : 1f;
                ref readonly GpuClipState outerClip = ref _clipArr[_clipTop];
                RectF mappedBounds = op.FlagA ? curXf.MapRect(op.Bounds) : new RectF(0f, 0f, Width, Height);
                RectF surfaceBounds = outerClip.Rect.Intersect(mappedBounds);
                if (batch is not null && batch.BeginSaveLayer(surfaceBounds, layerOpacity, outerClip.Rect, outerClip.HasClipRect, outerClip.AnalyticRR))
                {
                    PushClipState(new GpuClipState(surfaceBounds, HasClipRect: true, AnalyticRR: null, LayerDepth: batch.ActiveLayerDepth));
                }
                break;
            }

            case DrawOpKind.RestoreLayer:
                EndD2dDrawingIfActive();
                if (batch is not null && batch.ActiveLayerDepth > 0)
                {
                    int closingDepth = batch.ActiveLayerDepth;
                    while (_clipTop > 0 && _clipArr[_clipTop].LayerDepth >= closingDepth)
                    {
                        _clipTop--;
                    }
                    batch.EndSaveLayer();
                }
                break;

            case DrawOpKind.FillRect:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueFillRoundRect(in curXf, op.Bounds, 0f, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0) D2D1D3D11Interop.FillRectangle(_d2dContext, ToD2DRect(op.Bounds), brush);
                }
                break;

            case DrawOpKind.StrokeRect:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueStrokeRoundRect(in curXf, op.Bounds, 0f, op.StrokeWidth, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0) D2D1D3D11Interop.DrawRectangle(_d2dContext, ToD2DRect(op.Bounds), brush, op.StrokeWidth);
                }
                break;

            case DrawOpKind.FillRoundRect:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    if (op.ShadowColor.A > 0)
                    {
                        var shRect = new RectF(op.Bounds.X + op.ScalarA, op.Bounds.Y + op.ScalarB, op.Bounds.Width, op.Bounds.Height);
                        batch.EnqueueFillRoundRect(in curXf, shRect, op.CornerRadius, op.ShadowColor, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                    }
                    if (op.BrushKind != BrushKind.None || op.Color.A > 0)
                    {
                        batch.EnqueueFillRoundRect(in curXf, op.Bounds, op.CornerRadius, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                    }
                }
                else
                {
                    BeginD2dDrawing();
                    if (op.ShadowColor.A > 0)
                    {
                        var shRect = new RectF(op.Bounds.X + op.ScalarA, op.Bounds.Y + op.ScalarB, op.Bounds.Width, op.Bounds.Height);
                        nint shBrush = _geometryCache!.GetSolidBrush(op.ShadowColor, alpha);
                        if (shBrush != 0) D2D1D3D11Interop.FillRoundedRectangle(_d2dContext, new D2D1D3D11Interop.D2D1_ROUNDED_RECT(ToD2DRect(shRect), op.CornerRadius, op.CornerRadius), shBrush);
                    }
                    if (op.BrushKind != BrushKind.None || op.Color.A > 0)
                    {
                        nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                        if (brush != 0) D2D1D3D11Interop.FillRoundedRectangle(_d2dContext, new D2D1D3D11Interop.D2D1_ROUNDED_RECT(ToD2DRect(op.Bounds), op.CornerRadius, op.CornerRadius), brush);
                    }
                }
                break;

            case DrawOpKind.StrokeRoundRect:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueStrokeRoundRect(in curXf, op.Bounds, op.CornerRadius, op.StrokeWidth, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0) D2D1D3D11Interop.DrawRoundedRectangle(_d2dContext, new D2D1D3D11Interop.D2D1_ROUNDED_RECT(ToD2DRect(op.Bounds), op.CornerRadius, op.CornerRadius), brush, op.StrokeWidth);
                }
                break;

            case DrawOpKind.FillEllipse:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueFillEllipse(in curXf, op.Bounds, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0) D2D1D3D11Interop.FillEllipse(_d2dContext, new D2D1D3D11Interop.D2D1_ELLIPSE(new D2D1D3D11Interop.D2D1_POINT_2F(op.Bounds.MidX, op.Bounds.MidY), op.Bounds.Width * 0.5f, op.Bounds.Height * 0.5f), brush);
                }
                break;

            case DrawOpKind.StrokeEllipse:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueStrokeEllipse(in curXf, op.Bounds, op.StrokeWidth, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0) D2D1D3D11Interop.DrawEllipse(_d2dContext, new D2D1D3D11Interop.D2D1_ELLIPSE(new D2D1D3D11Interop.D2D1_POINT_2F(op.Bounds.MidX, op.Bounds.MidY), op.Bounds.Width * 0.5f, op.Bounds.Height * 0.5f), brush, op.StrokeWidth);
                }
                break;

            case DrawOpKind.DrawLine:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueLine(in curXf, new PointF(op.Bounds.X, op.Bounds.Y), new PointF(op.Bounds.Right, op.Bounds.Bottom),
                        op.StrokeWidth, op.StrokeCap, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0) D2D1D3D11Interop.DrawLine(_d2dContext, new D2D1D3D11Interop.D2D1_POINT_2F(op.Bounds.X, op.Bounds.Y), new D2D1D3D11Interop.D2D1_POINT_2F(op.Bounds.Right, op.Bounds.Bottom), brush, op.StrokeWidth);
                }
                break;

            case DrawOpKind.DrawPolyline:
            {
                ReadOnlySpan<PointF> pts = buffer.GetPoints(op.DataOffset, op.DataLength);
                if (pts.Length < 2) break;
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    for (int k = 1; k < pts.Length; k++)
                    {
                        batch.EnqueueLine(in curXf, pts[k - 1], pts[k], op.StrokeWidth, op.StrokeCap, op.Color, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                    }
                }
                else
                {
                    BeginD2dDrawing();
                    nint brush = _geometryCache!.GetSolidBrush(op.Color, alpha);
                    if (brush != 0)
                    {
                        for (int k = 1; k < pts.Length; k++)
                        {
                            D2D1D3D11Interop.DrawLine(_d2dContext,
                                new D2D1D3D11Interop.D2D1_POINT_2F(pts[k - 1].X, pts[k - 1].Y),
                                new D2D1D3D11Interop.D2D1_POINT_2F(pts[k].X, pts[k].Y), brush, op.StrokeWidth);
                        }
                    }
                }
                break;
            }

            case DrawOpKind.FillLinearGradient:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueLinearGradient(in curXf, op.Bounds, op.CornerRadius, op.ScalarA,
                        buffer.GetStops(op.DataOffset, op.DataLength), alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    DrawLinearGradientD2d(in op, buffer.GetStops(op.DataOffset, op.DataLength), alpha);
                }
                break;

            case DrawOpKind.FillRadialGradient:
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueRadialGradient(in curXf, op.Bounds, op.CornerRadius, op.ScalarA, op.ScalarB, op.ScalarC,
                        buffer.GetStops(op.DataOffset, op.DataLength), alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    DrawRadialGradientD2d(in op, buffer.GetStops(op.DataOffset, op.DataLength), alpha);
                }
                break;

            case DrawOpKind.DrawImage:
            {
                RgbaImage img = buffer.GetImage(op.ResourceIndex);
                if (batch is not null)
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    batch.EnqueueImage(in curXf, img, op.Bounds, op.SecondaryBounds, op.FlagA, op.FlagB, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR);
                }
                else
                {
                    BeginD2dDrawing();
                    DrawImageD2dWithFlip(img, op.Bounds, op.SecondaryBounds, op.FlagA, op.FlagB, alpha, in curXf);
                }
                break;
            }

            case DrawOpKind.FillPolygon:
            {
                ReadOnlySpan<PointF> pts = buffer.GetPoints(op.DataOffset, op.DataLength);
                if (pts.Length >= 3)
                {
                    BeginD2dDrawing();
                    var vp = new VectorPath { FillType = PathFillType.EvenOdd };
                    vp.AddPolygon(pts, close: true);
                    _geometryCache!.DrawPath(vp, op.Color, alpha, isStroke: false, 0f, cacheGeometry: false);
                }
                break;
            }

            case DrawOpKind.DrawSvgPath:
            {
                BeginD2dDrawing();
                float sx = op.Bounds.Width / MathF.Max(1f, op.ScalarA);
                float sy = op.Bounds.Height / MathF.Max(1f, op.ScalarB);
                VectorPath vp = SvgPathParser.ParsePath(buffer.GetChars(op.TextOffset, op.TextLength), sx, sy, op.Bounds.X, op.Bounds.Y);
                _geometryCache!.DrawPath(vp, op.Color, alpha, op.FlagA, op.StrokeWidth, cacheGeometry: false);
                break;
            }

            case DrawOpKind.DrawPath:
            {
                VectorPath vp = buffer.GetPath(op.ResourceIndex);
                Paint paint = buffer.GetPaint(op.SecondaryResourceIndex);
                if (batch is not null && _pathMaskAtlas is not null && D3D11PathMaskAtlas.IsEligibleSolidPath(vp, paint))
                {
                    EndD2dDrawingIfActive();
                    ref readonly GpuClipState cl = ref _clipArr[_clipTop];
                    if (_pathMaskAtlas.TryEnqueuePath(batch, vp, paint, in curXf, alpha, cl.Rect, cl.HasClipRect, cl.AnalyticRR))
                    {
                        break;
                    }
                }
                BeginD2dDrawing();
                if (paint.Shader is null && paint.MaskFilter is null && paint.ImageFilter is null && paint.ColorFilter is null &&
                    paint.PathEffect is null && paint.BlendMode == BlendMode.SrcOver && paint.Blender is null)
                {
                    _geometryCache!.DrawPath(vp, paint.Color, alpha, paint.IsStroke, paint.StrokeWidth, cacheGeometry: true);
                }
                else if (paint.Shader is RuntimeShader sksl && !paint.IsStroke &&
                         paint.MaskFilter is null && paint.ImageFilter is null && paint.ColorFilter is null &&
                         paint.PathEffect is null && paint.BlendMode == BlendMode.SrcOver && paint.Blender is null &&
                         TryRenderSkslPathGpu(vp, sksl, alpha))
                {
                    break;
                }
                else
                {
                    BlitSoftwareSingleOpOverlay(in op, buffer);
                }
                break;
            }

            default:
                BeginD2dDrawing();
                BlitSoftwareSingleOpOverlay(in op, buffer);
                break;
        }
    }

    private void DrawLinearGradientD2d(in DrawOp op, ReadOnlySpan<GradientStop> stops, float alpha)
    {
        if (stops.IsEmpty) return;
        int count = Math.Min(16, stops.Length);
        var d2dStops = stackalloc D2D1D3D11Interop.D2D1_GRADIENT_STOP[count];
        for (int i = 0; i < count; i++) d2dStops[i] = new D2D1D3D11Interop.D2D1_GRADIENT_STOP(stops[i].Offset, ToD2DColor(stops[i].Color, alpha));

        nint col = 0, brush = 0;
        try
        {
            if (D2D1D3D11Interop.CreateGradientStopCollection(_d2dContext, d2dStops, (uint)count, out col) < 0) return;
            float rad = op.ScalarA * (MathF.PI / 180f);
            float dx = MathF.Cos(rad) * op.Bounds.Width * 0.5f, dy = MathF.Sin(rad) * op.Bounds.Height * 0.5f;
            var props = new D2D1D3D11Interop.D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES(
                new D2D1D3D11Interop.D2D1_POINT_2F(op.Bounds.MidX - dx, op.Bounds.MidY - dy),
                new D2D1D3D11Interop.D2D1_POINT_2F(op.Bounds.MidX + dx, op.Bounds.MidY + dy));
            if (D2D1D3D11Interop.CreateLinearGradientBrush(_d2dContext, in props, col, out brush) < 0) return;
            D2D1D3D11Interop.FillRoundedRectangle(_d2dContext, new D2D1D3D11Interop.D2D1_ROUNDED_RECT(ToD2DRect(op.Bounds), op.CornerRadius, op.CornerRadius), brush);
        }
        finally
        {
            ComNative.ComRelease(brush);
            ComNative.ComRelease(col);
        }
    }

    private void DrawRadialGradientD2d(in DrawOp op, ReadOnlySpan<GradientStop> stops, float alpha)
    {
        if (stops.IsEmpty) return;
        int count = Math.Min(16, stops.Length);
        var d2dStops = stackalloc D2D1D3D11Interop.D2D1_GRADIENT_STOP[count];
        for (int i = 0; i < count; i++) d2dStops[i] = new D2D1D3D11Interop.D2D1_GRADIENT_STOP(stops[i].Offset, ToD2DColor(stops[i].Color, alpha));

        nint col = 0, brush = 0;
        try
        {
            if (D2D1D3D11Interop.CreateGradientStopCollection(_d2dContext, d2dStops, (uint)count, out col) < 0) return;
            float cx = op.Bounds.X + (op.Bounds.Width * op.ScalarA);
            float cy = op.Bounds.Y + (op.Bounds.Height * op.ScalarB);
            float r = MathF.Max(1f, MathF.Max(op.Bounds.Width, op.Bounds.Height) * op.ScalarC);
            var props = new D2D1D3D11Interop.D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES(
                new D2D1D3D11Interop.D2D1_POINT_2F(cx, cy), new D2D1D3D11Interop.D2D1_POINT_2F(0f, 0f), r, r);
            if (D2D1D3D11Interop.CreateRadialGradientBrush(_d2dContext, in props, col, out brush) < 0) return;
            D2D1D3D11Interop.FillRoundedRectangle(_d2dContext, new D2D1D3D11Interop.D2D1_ROUNDED_RECT(ToD2DRect(op.Bounds), op.CornerRadius, op.CornerRadius), brush);
        }
        finally
        {
            ComNative.ComRelease(brush);
            ComNative.ComRelease(col);
        }
    }

    private bool TryRenderSkslPathGpu(VectorPath vp, RuntimeShader shader, float alpha)
    {
        if (vp.IsEmpty || string.IsNullOrWhiteSpace(shader.SkslSource)) return false;
        RectF bounds = vp.ComputeBounds();
        if (bounds.IsEmpty || bounds.Width < 1f || bounds.Height < 1f) return false;
        int w = Math.Clamp((int)MathF.Ceiling(bounds.Width), 1, 4096);
        int h = Math.Clamp((int)MathF.Ceiling(bounds.Height), 1, 4096);
        if (!D3D11HlslSkslExecutor.TryExecuteSkslOnGpu(shader, w, h, out RgbaImage? img, out _, bounds.Left, bounds.Top))
            return false;

        nint geo = _geometryCache!.GetOrBuildFillPathGeometry(vp);
        if (geo == 0) return false;

        var lp = new D2D1D3D11Interop.D2D1_LAYER_PARAMETERS
        {
            ContentBounds = ToD2DRect(bounds),
            GeometricMask = geo,
            MaskTransform = D2D1D3D11Interop.D2D1_MATRIX_3X2_F.Identity,
            Opacity = alpha
        };
        D2D1D3D11Interop.PushLayer(_d2dContext, in lp);
        try
        {
            var dstRect = new RectF(bounds.Left, bounds.Top, w, h);
            var srcRect = new RectF(0f, 0f, w, h);
            DrawImageD2d(img, dstRect, srcRect, 1f);
        }
        finally
        {
            D2D1D3D11Interop.PopLayer(_d2dContext);
        }
        return true;
    }

    private void DrawImageD2dWithFlip(RgbaImage img, RectF dst, RectF src, bool flipH, bool flipV, float alpha, in Transform2D curXf)
    {
        if (flipH || flipV)
        {
            float sx = flipH ? -1f : 1f;
            float sy = flipV ? -1f : 1f;
            float cx = dst.MidX;
            float cy = dst.MidY;
            Transform2D flip = new(sx, 0f, 0f, sy, cx * (1f - sx), cy * (1f - sy));
            Transform2D m = Transform2D.Multiply(flip, in curXf);
            var d2dFlip = new D2D1D3D11Interop.D2D1_MATRIX_3X2_F(m.M11, m.M12, m.M21, m.M22, m.Tx, m.Ty);
            D2D1D3D11Interop.SetTransform(_d2dContext, in d2dFlip);
            DrawImageD2d(img, dst, src, alpha);
            var d2dRestore = new D2D1D3D11Interop.D2D1_MATRIX_3X2_F(curXf.M11, curXf.M12, curXf.M21, curXf.M22, curXf.Tx, curXf.Ty);
            D2D1D3D11Interop.SetTransform(_d2dContext, in d2dRestore);
        }
        else
        {
            DrawImageD2d(img, dst, src, alpha);
        }
    }

    private void DrawImageD2d(RgbaImage img, RectF dst, RectF src, float alpha)
    {
        if (!_frameBitmapCache.TryGetValue(img, out nint bmp) || bmp == 0)
        {
            int needed = img.Width * img.Height * 4;
            byte[] pBgra = ArrayPool<byte>.Shared.Rent(needed);
            try
            {
                ConvertStraightRgbaToPremulBgra(img.RgbaPixels, pBgra, img.Width, img.Height);
                var props = new D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1(
                    new D2D1D3D11Interop.D2D1_PIXEL_FORMAT(D2D1D3D11Interop.DXGI_FORMAT_B8G8R8A8_UNORM, D2D1D3D11Interop.D2D1_ALPHA_MODE_PREMULTIPLIED),
                    96f, 96f, D2D1D3D11Interop.D2D1_BITMAP_OPTIONS_NONE, 0);

                fixed (byte* pData = pBgra)
                {
                    if (D2D1D3D11Interop.DcCreateBitmap(_d2dContext, new D2D1D3D11Interop.D2D1_SIZE_U((uint)img.Width, (uint)img.Height),
                        (nint)pData, (uint)(img.Width * 4), in props, out bmp) < 0 || bmp == 0)
                        return;
                }
                _frameBitmapCache[img] = bmp;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pBgra);
            }
        }

        D2D1D3D11Interop.DrawBitmap(_d2dContext, bmp, ToD2DRect(dst), alpha, 1u, ToD2DRect(src));
    }

    private void BlitSoftwareSingleOpOverlay(in DrawOp op, CommandBuffer srcBuffer)
    {
        using var single = new CommandBuffer(8);
        RectI sub = ComputeOverlayDeviceBounds(in op, srcBuffer); if (sub.IsEmpty) return; single.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Transparent }); single.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = new Transform2D(1f, 0f, 0f, 1f, -sub.Left, -sub.Top) });
        single.AddOp(new DrawOp { Kind = DrawOpKind.PushTransform, Transform = _xfArr[_xfTop] });
        single.AddOp(new DrawOp { Kind = DrawOpKind.PushOpacity, Opacity = _opacityArr[_opacityTop] });

        if (op.Kind == DrawOpKind.DrawText)
        {
            (int off, int len) = single.AppendChars(srcBuffer.GetChars(op.TextOffset, op.TextLength));
            single.AddOp(new DrawOp
            {
                Kind = op.Kind, Bounds = op.Bounds, SecondaryBounds = op.SecondaryBounds,
                Color = op.Color, SecondaryColor = op.SecondaryColor, ShadowColor = op.ShadowColor,
                StrokeWidth = op.StrokeWidth, FontFamily = op.FontFamily,
                ScalarA = op.ScalarA, ScalarB = op.ScalarB, ScalarC = op.ScalarC,
                IntParamA = op.IntParamA, IntParamB = op.IntParamB, TextAlign = op.TextAlign,
                FlagA = op.FlagA, FlagB = op.FlagB, TextOffset = off, TextLength = len, Opacity = op.Opacity
            });
        }
        else if (op.Kind == DrawOpKind.DrawQrCode)
        {
            int idx = single.RegisterQrCode(srcBuffer.GetQrCode(op.ResourceIndex));
            single.AddOp(new DrawOp
            {
                Kind = DrawOpKind.DrawQrCode, Bounds = op.Bounds, Color = op.Color, SecondaryColor = op.SecondaryColor,
                IntParamA = op.IntParamA, ResourceIndex = idx, Opacity = op.Opacity
            });
        }
        else if (op.Kind == DrawOpKind.FillGlass)
        {
            single.AddOp(op);
        }
        else if (op.Kind == DrawOpKind.DrawPath)
        {
            int pIdx = single.RegisterPath(srcBuffer.GetPath(op.ResourceIndex));
            int paintIdx = single.RegisterPaint(srcBuffer.GetPaint(op.SecondaryResourceIndex));
            single.AddOp(new DrawOp { Kind = DrawOpKind.DrawPath, ResourceIndex = pIdx, SecondaryResourceIndex = paintIdx, Opacity = op.Opacity });
        }
        else if (op.Kind == DrawOpKind.DrawTextBlob)
        {
            int bIdx = single.RegisterTextBlob(srcBuffer.GetTextBlob(op.ResourceIndex));
            int paintIdx = single.RegisterPaint(srcBuffer.GetPaint(op.SecondaryResourceIndex));
            single.AddOp(new DrawOp { Kind = DrawOpKind.DrawTextBlob, Bounds = op.Bounds, ResourceIndex = bIdx, SecondaryResourceIndex = paintIdx, Opacity = op.Opacity });
        }
        else
        {
            return;
        }

        _overlayTileBackend ??= new SoftwareGraphicsBackend(sub.Width, sub.Height);
        if (_overlayTileBackend.Width != sub.Width || _overlayTileBackend.Height != sub.Height)
            _overlayTileBackend.Resize(sub.Width, sub.Height);
        _overlayTileBackend.Submit(single);
        int subW = sub.Width, subH = sub.Height;
        int needed = checked(subW * subH * 4);
        if (_overlayScratch.Length < needed) _overlayScratch = new byte[needed];
        if (_overlayBgra.Length < needed) _overlayBgra = new byte[needed];
        if (!_overlayTileBackend.TryCopyRgba(_overlayScratch.AsSpan(0, needed))) return;
        if (_overlayDirtyInFrame)
        {
            _ = D2D1D3D11Interop.Flush(_d2dContext);
            _overlayDirtyInFrame = false;
        }
        ConvertStraightRgbaToPremulBgra(_overlayScratch, _overlayBgra, subW, subH);
        fixed (byte* pData = _overlayBgra)
        {
            if (_overlayBitmap == 0 || _overlayBitmapW != Width || _overlayBitmapH != Height)
            {
                ComNative.ComRelease(_overlayBitmap);
                _overlayBitmap = 0;
                var props = new D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1(
                    new D2D1D3D11Interop.D2D1_PIXEL_FORMAT(D2D1D3D11Interop.DXGI_FORMAT_B8G8R8A8_UNORM, D2D1D3D11Interop.D2D1_ALPHA_MODE_PREMULTIPLIED),
                    96f, 96f, D2D1D3D11Interop.D2D1_BITMAP_OPTIONS_NONE, 0);
                if (D2D1D3D11Interop.DcCreateBitmap(_d2dContext, new D2D1D3D11Interop.D2D1_SIZE_U((uint)Width, (uint)Height), 0, 0, in props, out _overlayBitmap) < 0 || _overlayBitmap == 0)
                    return;
                _overlayBitmapW = Width;
                _overlayBitmapH = Height;
            }
            uint* dstU = stackalloc uint[4] { 0u, 0u, (uint)subW, (uint)subH };
            if (D2D1D3D11Interop.BitmapCopyFromMemory(_overlayBitmap, (nint)dstU, (nint)pData, (uint)(subW * 4)) < 0)
                return;
        }
        var identity = D2D1D3D11Interop.D2D1_MATRIX_3X2_F.Identity;
        ref readonly Transform2D cur = ref _xfArr[_xfTop];
        D2D1D3D11Interop.SetTransform(_d2dContext, in identity);
        var dstR = ToD2DRect(new RectF(sub.Left, sub.Top, subW, subH));
        var srcR = ToD2DRect(new RectF(0f, 0f, subW, subH));
        D2D1D3D11Interop.DrawBitmap(_d2dContext, _overlayBitmap, dstR, 1f, 1u, srcR);
        _overlayDirtyInFrame = true;
        var restore = new D2D1D3D11Interop.D2D1_MATRIX_3X2_F(cur.M11, cur.M12, cur.M21, cur.M22, cur.Tx, cur.Ty);
        D2D1D3D11Interop.SetTransform(_d2dContext, in restore);
    }

    private RectI ComputeOverlayDeviceBounds(in DrawOp op, CommandBuffer srcBuffer)
    {
        ref readonly GpuClipState clip = ref _clipArr[_clipTop];
        RectF surface = new(0f, 0f, Width, Height);
        if (clip.HasClipRect) surface = surface.Intersect(clip.Rect);
        if (surface.IsEmpty) return default;
        ref readonly Transform2D xf = ref _xfArr[_xfTop];
        RectF dev = surface;
        switch (op.Kind)
        {
            case DrawOpKind.DrawQrCode:
            case DrawOpKind.FillGlass:
                dev = surface.Intersect(xf.MapRect(op.Bounds));
                break;
            case DrawOpKind.DrawPath:
            {
                VectorPath vp = srcBuffer.GetPath(op.ResourceIndex);
                Paint paint = srcBuffer.GetPaint(op.SecondaryResourceIndex);
                if (paint.ImageFilter is null && paint.MaskFilter is null)
                {
                    RectF pb = vp.ComputeBounds();
                    float pad = (paint.IsStroke ? Math.Max(4f, paint.StrokeWidth * 4f) : 2f) + 4f;
                    dev = surface.Intersect(xf.MapRect(new RectF(pb.X - pad, pb.Y - pad, pb.Width + (pad * 2f), pb.Height + (pad * 2f))));
                }
                break;
            }
            case DrawOpKind.DrawText:
            {
                float fs = op.ScalarA > 0f ? op.ScalarA : 14f;
                int lines = 1;
                foreach (char ch in srcBuffer.GetChars(op.TextOffset, op.TextLength))
                    if (ch == '\n') lines++;
                float estW = Math.Max(op.Bounds.Width, fs * (op.TextLength + 2) * 1.6f);
                float estH = Math.Max(op.Bounds.Height, fs * (lines + 1) * 2.0f);
                float x0 = op.TextAlign == TextAlign.Right
                    ? op.Bounds.Right - estW
                    : (op.TextAlign == TextAlign.Center ? op.Bounds.MidX - (estW * 0.5f) : op.Bounds.X - fs);
                dev = surface.Intersect(xf.MapRect(new RectF(x0 - 8f, op.Bounds.Y - fs - 8f, estW + fs + 16f, estH + fs + 16f)));
                break;
            }
            case DrawOpKind.DrawTextBlob:
            {
                Paint paint = srcBuffer.GetPaint(op.SecondaryResourceIndex);
                if (paint.ImageFilter is null && paint.MaskFilter is null)
                {
                    TextBlob tb = srcBuffer.GetTextBlob(op.ResourceIndex);
                    float strokePad = paint.IsStroke ? Math.Max(4f, paint.StrokeWidth * 4f) : 0f;
                    float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                    foreach (TextBlobRun run in tb.Runs)
                    {
                        float pad = Math.Max(8f, run.FontSize * 2f) + strokePad;
                        foreach (PointF pt in run.Positions)
                        {
                            if (pt.X - pad < minX) minX = pt.X - pad;
                            if (pt.Y - pad < minY) minY = pt.Y - pad;
                            if (pt.X + pad > maxX) maxX = pt.X + pad;
                            if (pt.Y + pad > maxY) maxY = pt.Y + pad;
                        }
                    }
                    if (minX <= maxX)
                        dev = surface.Intersect(xf.MapRect(new RectF(op.Bounds.X + minX, op.Bounds.Y + minY, maxX - minX, maxY - minY)));
                }
                break;
            }
        }
        if (dev.IsEmpty) return default;
        int x1 = Math.Clamp((int)MathF.Floor(dev.Left) - 2, 0, Width);
        int y1 = Math.Clamp((int)MathF.Floor(dev.Top) - 2, 0, Height);
        int x2 = Math.Clamp((int)MathF.Ceiling(dev.Right) + 2, 0, Width);
        int y2 = Math.Clamp((int)MathF.Ceiling(dev.Bottom) + 2, 0, Height);
        return x2 > x1 && y2 > y1 ? new RectI(x1, y1, x2 - x1, y2 - y1) : default;
    }

    private static D2D1D3D11Interop.D2D1_COLOR_F ToD2DColor(Color c, float alpha) =>
        new(c.R * (1f / 255f), c.G * (1f / 255f), c.B * (1f / 255f), (c.A * (1f / 255f)) * alpha);

    private static D2D1D3D11Interop.D2D1_RECT_F ToD2DRect(RectF r) =>
        new(r.Left, r.Top, r.Right, r.Bottom);

    private static void ConvertStraightRgbaToPremulBgra(byte[] rgba, byte[] bgra, int w, int h)
    {
        int pixels = w * h;
        int i = 0;
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(rgba);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(bgra);

        if (Avx512BW.IsSupported && pixels >= 16)
        {
            Vector256<byte> s256 = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector512<byte> shuf = Vector512.Create(s256, s256);
            Vector512<uint> alphaMask = Vector512.Create(0xFF000000u);
            int lim = pixels - 15;
            for (; i < lim; i += 16)
            {
                int off = i << 2;
                Vector512<byte> v = Vector512.LoadUnsafe(ref srcRef, (nuint)off);
                if (Vector512.EqualsAll(Avx512F.And(v.AsUInt32(), alphaMask), alphaMask))
                {
                    Avx512BW.Shuffle(v, shuf).StoreUnsafe(ref dstRef, (nuint)off);
                }
                else
                {
                    ConvertStraightRgbaToPremulBgraScalar(rgba, bgra, off, off + 64);
                }
            }
        }
        else if (Avx2.IsSupported && pixels >= 8)
        {
            Vector256<byte> shuf = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<uint> alphaMask = Vector256.Create(0xFF000000u);
            int lim = pixels - 7;
            for (; i < lim; i += 8)
            {
                int off = i << 2;
                Vector256<byte> v = Vector256.LoadUnsafe(ref srcRef, (nuint)off);
                int opaqueMask = Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(v.AsUInt32(), alphaMask), alphaMask).AsByte());
                if (opaqueMask == -1)
                {
                    Avx2.Shuffle(v, shuf).StoreUnsafe(ref dstRef, (nuint)off);
                }
                else
                {
                    ConvertStraightRgbaToPremulBgraScalar(rgba, bgra, off, off + 32);
                }
            }
        }

        if (i < pixels)
        {
            ConvertStraightRgbaToPremulBgraScalar(rgba, bgra, i << 2, pixels << 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConvertStraightRgbaToPremulBgraScalar(byte[] rgba, byte[] bgra, int start, int end)
    {
        for (int i = start; i < end; i += 4)
        {
            byte a = rgba[i + 3];
            if (a == 255)
            {
                bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = 255;
            }
            else if (a > 0)
            {
                bgra[i] = (byte)((rgba[i + 2] * a + 127) / 255);
                bgra[i + 1] = (byte)((rgba[i + 1] * a + 127) / 255);
                bgra[i + 2] = (byte)((rgba[i] * a + 127) / 255);
                bgra[i + 3] = a;
            }
            else
            {
                bgra[i] = 0; bgra[i + 1] = 0; bgra[i + 2] = 0; bgra[i + 3] = 0;
            }
        }
    }
}

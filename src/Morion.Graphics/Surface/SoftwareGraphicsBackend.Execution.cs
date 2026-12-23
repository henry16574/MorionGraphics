using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Surface;

public sealed partial class SoftwareGraphicsBackend
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ExecuteOp(in DrawOp op, CommandBuffer buffer)
    {
        switch (op.Kind)
        {
            case DrawOpKind.Clear:
                SoftwareGraphicsRasterizer.Clear(_activeBuffer, _bufW, _bufH, op.Color);
                return;

            case DrawOpKind.PushTransform:
            {
                ref readonly TransformFrame top = ref _xfArr[_xfCount - 1];
                if (!top.HasPerspective)
                {
                    PushTransformFrame(new TransformFrame(Transform2D.Multiply(op.Transform, top.Affine), default, HasPerspective: false));
                    return;
                }
                ExecutePushTransformPerspective(in top, op.Transform);
                return;
            }

            case DrawOpKind.PopTransform:
                if (_xfCount > 1) _xfCount--;
                return;

            case DrawOpKind.PushOpacity:
                PushOpacityValue(_opacityArr[_opacityCount - 1] * Math.Clamp(op.Opacity, 0f, 1f));
                return;

            case DrawOpKind.PopOpacity:
                if (_opacityCount > 1) _opacityCount--;
                return;

            case DrawOpKind.PopClip:
                if (_clipCount > 1)
                {
                    ClipState popped = _clipArr[--_clipCount];
                    _clipArr[_clipCount] = default;
                    if (popped.Mask is not null) ArrayPool<byte>.Shared.Return(popped.Mask);
                }
                return;

            case DrawOpKind.FillRect:
            {
                if (op.BrushKind == BrushKind.None) return;
                ref readonly ClipState cs = ref _clipArr[_clipCount - 1];
                ref readonly TransformFrame xfFrame = ref _xfArr[_xfCount - 1];
                if ((_bufOriginX | _bufOriginY | _layerStack.Count) == 0 && !xfFrame.HasPerspective &&
                    cs.Mask is null && cs.AnalyticRRect is null && op.BrushKind == BrushKind.Solid)
                {
                    float alpha = _opacityArr[_opacityCount - 1] * op.Opacity;
                    Transform2D xf = xfFrame.Affine;
                    if (xf.IsScaleTranslationOnly)
                        SoftwareGraphicsRasterizer.FillRoundRect(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), 0f, op.Color, op.Color, alpha, cs.Rect, null);
                    else
                        SoftwareGraphicsRasterizer.FillTransformedRoundRect(_activeBuffer, _bufW, _bufH, op.Bounds, 0f, in xf, op.Color, alpha, cs.Rect);
                    return;
                }
                break;
            }

            case DrawOpKind.FillRoundRect:
            {
                if (op.ShadowColor.A == 0)
                {
                    if (op.BrushKind == BrushKind.None) return;
                    ref readonly ClipState cs = ref _clipArr[_clipCount - 1];
                    ref readonly TransformFrame xfFrame = ref _xfArr[_xfCount - 1];
                    if ((_bufOriginX | _bufOriginY | _layerStack.Count) == 0 && !xfFrame.HasPerspective &&
                        cs.Mask is null && cs.AnalyticRRect is null && op.BrushKind == BrushKind.Solid)
                    {
                        float alpha = _opacityArr[_opacityCount - 1] * op.Opacity;
                        Transform2D xf = xfFrame.Affine;
                        if (xf.IsScaleTranslationOnly)
                        {
                            float sx = MathF.Abs(xf.M11);
                            float sy = MathF.Abs(xf.M22);
                            if (MathF.Abs(sx - sy) < 1e-3f)
                            {
                                SoftwareGraphicsRasterizer.FillRoundRect(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.CornerRadius * ((sx + sy) * 0.5f), op.Color, op.Color, alpha, cs.Rect, null);
                                return;
                            }
                        }
                        SoftwareGraphicsRasterizer.FillTransformedRoundRect(_activeBuffer, _bufW, _bufH, op.Bounds, op.CornerRadius, in xf, op.Color, alpha, cs.Rect);
                        return;
                    }
                }
                break;
            }

            case DrawOpKind.FillEllipse:
            {
                if (op.BrushKind == BrushKind.None) return;
                ref readonly ClipState cs = ref _clipArr[_clipCount - 1];
                ref readonly TransformFrame xfFrame = ref _xfArr[_xfCount - 1];
                if ((_bufOriginX | _bufOriginY | _layerStack.Count) == 0 && !xfFrame.HasPerspective &&
                    cs.Mask is null && cs.AnalyticRRect is null && op.BrushKind == BrushKind.Solid)
                {
                    float alpha = _opacityArr[_opacityCount - 1] * op.Opacity;
                    Transform2D xf = xfFrame.Affine;
                    if (xf.IsScaleTranslationOnly)
                    {
                        SoftwareGraphicsRasterizer.FillEllipse(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.Color, alpha, cs.Rect);
                        return;
                    }
                    if (MathF.Abs(op.Bounds.Width - op.Bounds.Height) <= 1e-4f)
                    {
                        float lenSqX = (xf.M11 * xf.M11) + (xf.M12 * xf.M12);
                        float lenSqY = (xf.M21 * xf.M21) + (xf.M22 * xf.M22);
                        float dot = (xf.M11 * xf.M21) + (xf.M12 * xf.M22);
                        float tol = 1e-4f * MathF.Max(1f, lenSqX);
                        if (MathF.Abs(lenSqX - lenSqY) <= tol && MathF.Abs(dot) <= tol)
                        {
                            PointF c = xf.TransformPoint(new PointF(op.Bounds.MidX, op.Bounds.MidY));
                            float r = (op.Bounds.Width * 0.5f) * MathF.Sqrt(lenSqX);
                            SoftwareGraphicsRasterizer.FillCircle(_activeBuffer, _bufW, _bufH, c.X, c.Y, r, op.Color, alpha, cs.Rect);
                            return;
                        }
                    }
                }
                break;
            }
        }

        ExecuteComplexOp(in op, buffer);
    }

    private void ExecutePushTransformPerspective(in TransformFrame top, Transform2D transform)
    {
        Matrix3x3 next = Matrix3x3.Multiply(top.PerspectiveMatrix, Matrix3x3.FromTransform2D(transform));
        bool isPersp = next.HasPerspective;
        next.TryToTransform2D(out Transform2D aff);
        PushTransformFrame(new TransformFrame(aff, next, isPersp));
    }

    private void ExecuteComplexOp(in DrawOp op, CommandBuffer buffer)
    {
        switch (op.Kind)
        {
            case DrawOpKind.PushPerspectiveMatrix:
            {
                ref readonly TransformFrame top = ref _xfArr[_xfCount - 1];
                Matrix3x3 rawTop = top.HasPerspective ? top.PerspectiveMatrix : Matrix3x3.FromTransform2D(top.Affine);
                Matrix3x3 next = Matrix3x3.Multiply(rawTop, buffer.GetMatrix3x3(op.ResourceIndex));
                bool isPersp = next.HasPerspective;
                next.TryToTransform2D(out Transform2D aff);
                PushTransformFrame(new TransformFrame(aff, next, isPersp));
                return;
            }

            case DrawOpKind.SaveLayer:
                PushLayer(in op, buffer);
                return;

            case DrawOpKind.RestoreLayer:
                PopAndCompositeLayer();
                return;
        }

        ClipState clipState = _clipArr[_clipCount - 1];
        bool inDeferredSubLayer = _layerStack.Count > 0 && _layerStack.Peek().DeferOuterClip && clipState.LayerDepth < _layerStack.Count;
        bool isDrawOp = op.Kind >= DrawOpKind.FillRect &&
                        op.Kind is not (DrawOpKind.PushClipRoundRect or DrawOpKind.PushClipPath or DrawOpKind.PushClipRegion);
        if (isDrawOp && !inDeferredSubLayer && clipState.AnalyticRRect is { } pendingArc && clipState.Mask is null)
        {
            byte[] materialized = MaterializeAnalyticRoundRectMask(in pendingArc, clipState.Rect, _bufW, _bufH, _bufOriginX, _bufOriginY);
            clipState = clipState with { Mask = materialized, AnalyticRRect = null };
            _clipArr[_clipCount - 1] = clipState;
        }

        RectF rawClip = clipState.Rect;
        RectF clip = (_bufOriginX == 0 && _bufOriginY == 0)
            ? rawClip
            : new RectF(rawClip.X - _bufOriginX, rawClip.Y - _bufOriginY, rawClip.Width, rawClip.Height).Intersect(new RectF(0f, 0f, _bufW, _bufH));
        byte[]? clipMask = inDeferredSubLayer ? null : clipState.Mask;

        ref readonly TransformFrame xfFrame = ref _xfArr[_xfCount - 1];
        bool hasPersp = xfFrame.HasPerspective;
        Transform2D rawXf = xfFrame.Affine;
        Transform2D xf = !hasPersp
            ? ((_bufOriginX == 0 && _bufOriginY == 0)
                ? rawXf
                : new Transform2D(rawXf.M11, rawXf.M12, rawXf.M21, rawXf.M22, rawXf.Tx - _bufOriginX, rawXf.Ty - _bufOriginY))
            : default;
        Matrix3x3 m3 = default;
        if (hasPersp)
        {
            m3 = (_bufOriginX == 0 && _bufOriginY == 0)
                ? xfFrame.PerspectiveMatrix
                : Matrix3x3.Multiply(Matrix3x3.FromTransform2D(Transform2D.CreateTranslation(-_bufOriginX, -_bufOriginY)), xfFrame.PerspectiveMatrix);
        }

        bool isAxisAligned = !hasPersp && xf.IsScaleTranslationOnly;
        float scaleX = isAxisAligned ? MathF.Abs(xf.M11) : 1f;
        float scaleY = isAxisAligned ? MathF.Abs(xf.M22) : 1f;
        float avgScale = (scaleX + scaleY) * 0.5f;
        bool isUniformScale = isAxisAligned && MathF.Abs(scaleX - scaleY) < 1e-3f;
        float alpha = _opacityArr[_opacityCount - 1] * op.Opacity;

        switch (op.Kind)
        {
            case DrawOpKind.PushClip:
            {
                bool rawAxisAligned = !hasPersp && rawXf.IsScaleTranslationOnly;
                var clipOp = (ClipOperation)op.IntParamA;
                if (clipOp == ClipOperation.Intersect && rawAxisAligned)
                {
                    bool deferMask = _layerStack.Count > 0 && _layerStack.Peek().DeferOuterClip && clipState.LayerDepth < _layerStack.Count;
                    byte[]? inheritedMask = !deferMask ? CloneMaskIfPresent(clipState.Mask, _bufW, _bufH) : null;
                    AnalyticRoundRectClip? inheritedArc = !deferMask ? clipState.AnalyticRRect : null;
                    PushClipState(new ClipState(rawClip.Intersect(rawXf.MapRect(op.Bounds)), inheritedMask, inheritedArc, _layerStack.Count));
                }
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    var p = new VectorPath();
                    p.AddRect(op.Bounds);
                    byte[] mask = MaterializeOrCloneMask(clipState, rawClip);
                    VectorPathRasterizer.RasterizeClipMask(mask, _bufW, _bufH, p, in m3, clipOp, op.FlagA);
                    PushClipState(new ClipState(rawClip, mask, null, _layerStack.Count));
                }
                break;
            }

            case DrawOpKind.PushClipRoundRect:
            {
                var pair = buffer.GetRoundRectPair(op.ResourceIndex);
                var clipOp = (ClipOperation)op.IntParamA;
                bool rawAxisAligned = !hasPersp && rawXf.IsScaleTranslationOnly;
                float tlRx = pair.Outer.TopLeft.Rx;
                bool isUniformR = tlRx > 0f &&
                                  MathF.Abs(tlRx - pair.Outer.TopLeft.Ry) < 1e-3f &&
                                  MathF.Abs(tlRx - pair.Outer.TopRight.Rx) < 1e-3f &&
                                  MathF.Abs(tlRx - pair.Outer.TopRight.Ry) < 1e-3f &&
                                  MathF.Abs(tlRx - pair.Outer.BottomRight.Rx) < 1e-3f &&
                                  MathF.Abs(tlRx - pair.Outer.BottomRight.Ry) < 1e-3f &&
                                  MathF.Abs(tlRx - pair.Outer.BottomLeft.Rx) < 1e-3f &&
                                  MathF.Abs(tlRx - pair.Outer.BottomLeft.Ry) < 1e-3f &&
                                  MathF.Abs(MathF.Abs(rawXf.M11) - MathF.Abs(rawXf.M22)) < 1e-3f;

                if (clipOp == ClipOperation.Intersect && rawAxisAligned)
                {
                    RectF mappedRect = rawXf.MapRect(pair.Outer.Rect);
                    RectF tightRect = rawClip.Intersect(mappedRect);
                    bool deferMask = _layerStack.Count > 0 && _layerStack.Peek().DeferOuterClip && clipState.LayerDepth < _layerStack.Count;
                    bool noPriorInnerMask = deferMask || (clipState.Mask is null && clipState.AnalyticRRect is null);
                    if (isUniformR && noPriorInnerMask)
                    {
                        float scaledR = tlRx * MathF.Abs(rawXf.M11);
                        PushClipState(new ClipState(tightRect, null, new AnalyticRoundRectClip(mappedRect, scaledR, op.FlagA), _layerStack.Count));
                        break;
                    }
                    if (!isUniformR && noPriorInnerMask && tlRx == 0f &&
                        pair.Outer.TopRight.Rx == 0f && pair.Outer.BottomLeft.Rx == 0f && pair.Outer.BottomRight.Rx == 0f)
                    {
                        PushClipState(new ClipState(tightRect, null, null, _layerStack.Count));
                        break;
                    }
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    var pTight = new VectorPath();
                    pTight.AddRoundRect(pair.Outer);
                    byte[] maskTight = MaterializeOrCloneMask(clipState, rawClip);
                    VectorPathRasterizer.RasterizeClipMask(maskTight, _bufW, _bufH, pTight, in m3, clipOp, op.FlagA);
                    PushClipState(new ClipState(tightRect, maskTight, null, _layerStack.Count));
                    break;
                }

                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var p = new VectorPath();
                p.AddRoundRect(pair.Outer);
                byte[] mask = MaterializeOrCloneMask(clipState, rawClip);
                VectorPathRasterizer.RasterizeClipMask(mask, _bufW, _bufH, p, in m3, clipOp, op.FlagA);
                PushClipState(new ClipState(rawClip, mask, null, _layerStack.Count));
                break;
            }

            case DrawOpKind.PushClipPath:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                VectorPath p = buffer.GetPath(op.ResourceIndex);
                byte[] mask = MaterializeOrCloneMask(clipState, rawClip);
                VectorPathRasterizer.RasterizeClipMask(mask, _bufW, _bufH, p, in m3, (ClipOperation)op.IntParamA, op.FlagA);
                PushClipState(new ClipState(rawClip, mask, null, _layerStack.Count));
                break;
            }

            case DrawOpKind.PushClipRegion:
            {
                Region reg = buffer.GetRegion(op.ResourceIndex);
                byte[] mask = MaterializeOrCloneMask(clipState, rawClip);
                VectorPathRasterizer.RasterizeClipMask(mask, _bufW, _bufH, reg.ToPath(), Transform2D.CreateTranslation(-_bufOriginX, -_bufOriginY), (ClipOperation)op.IntParamA, antialias: false);
                PushClipState(new ClipState(rawClip, mask, null, _layerStack.Count));
                break;
            }

            case DrawOpKind.FillRect:
                if (op.BrushKind == BrushKind.None) break;
                if (isAxisAligned && op.BrushKind == BrushKind.Solid)
                    SoftwareGraphicsRasterizer.FillRoundRect(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), 0f, op.Color, op.Color, alpha, clip, clipMask);
                else if (!hasPersp && clipMask is null && op.BrushKind == BrushKind.Solid)
                    SoftwareGraphicsRasterizer.FillTransformedRoundRect(_activeBuffer, _bufW, _bufH, op.Bounds, 0f, in xf, op.Color, alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeRectPath(op.Bounds, 0f, isStroke: false, in op, in m3, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.StrokeRect:
                if (isUniformScale && clipMask is null && !op.FlagA && op.StrokeCap == StrokeCap.Butt && op.StrokeJoin == StrokeJoin.Miter)
                    SoftwareGraphicsRasterizer.StrokeRoundRect(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), 0f, op.Color, op.StrokeWidth * avgScale, alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeRectPath(op.Bounds, 0f, isStroke: true, in op, in m3, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.FillRoundRect:
            {
                if (op.ShadowColor.A > 0)
                {
                    if (isUniformScale)
                    {
                        SoftwareGraphicsRasterizer.FillRoundRectShadow(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.CornerRadius * avgScale, op.ScalarA * scaleX, op.ScalarB * scaleY, op.ScalarC * avgScale, op.ScalarD * avgScale, op.ShadowColor, alpha, clip, clipMask);
                    }
                    else
                    {
                        if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                        VectorPath shPath = AcquireScratchShapePath();
                        var shRect = new RectF(op.Bounds.X + op.ScalarA, op.Bounds.Y + op.ScalarB, op.Bounds.Width, op.Bounds.Height).Inflate(op.ScalarD, op.ScalarD);
                        float shR = MathF.Max(0f, op.CornerRadius + op.ScalarD);
                        if (shR > 0f) shPath.AddRoundRect(shRect, shR);
                        else shPath.AddRect(shRect);
                        var shPaint = new Paint
                        {
                            Color = op.ShadowColor,
                            MaskFilter = op.ScalarC > 0.5f ? new Filters.BlurMaskFilter(Filters.BlurStyle.Normal, op.ScalarC * 0.5f) : null,
                            Antialias = true
                        };
                        VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, shPath, shPaint, in m3, alpha, clip, clipMask);
                    }
                }
                if (op.BrushKind == BrushKind.None) break;
                if (isUniformScale && op.BrushKind == BrushKind.Solid)
                    SoftwareGraphicsRasterizer.FillRoundRect(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.CornerRadius * avgScale, op.Color, op.Color, alpha, clip, clipMask);
                else if (!hasPersp && clipMask is null && op.BrushKind == BrushKind.Solid)
                    SoftwareGraphicsRasterizer.FillTransformedRoundRect(_activeBuffer, _bufW, _bufH, op.Bounds, op.CornerRadius, in xf, op.Color, alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeRectPath(op.Bounds, op.CornerRadius, isStroke: false, in op, in m3, alpha, clip, clipMask);
                }
                break;
            }

            case DrawOpKind.StrokeRoundRect:
                if (isUniformScale && clipMask is null && !op.FlagA && op.StrokeCap == StrokeCap.Butt)
                    SoftwareGraphicsRasterizer.StrokeRoundRect(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.CornerRadius * avgScale, op.Color, op.StrokeWidth * avgScale, alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeRectPath(op.Bounds, op.CornerRadius, isStroke: true, in op, in m3, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.FillEllipse:
                if (op.BrushKind == BrushKind.None) break;
                if (!hasPersp && clipMask is null && op.BrushKind == BrushKind.Solid)
                {
                    if (isAxisAligned)
                    {
                        SoftwareGraphicsRasterizer.FillEllipse(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.Color, alpha, clip);
                        break;
                    }
                    if (MathF.Abs(op.Bounds.Width - op.Bounds.Height) <= 1e-4f)
                    {
                        float lenSqX = (xf.M11 * xf.M11) + (xf.M12 * xf.M12);
                        float lenSqY = (xf.M21 * xf.M21) + (xf.M22 * xf.M22);
                        float dot = (xf.M11 * xf.M21) + (xf.M12 * xf.M22);
                        float tol = 1e-4f * MathF.Max(1f, lenSqX);
                        if (MathF.Abs(lenSqX - lenSqY) <= tol && MathF.Abs(dot) <= tol)
                        {
                            PointF c = xf.TransformPoint(new PointF(op.Bounds.MidX, op.Bounds.MidY));
                            float r = (op.Bounds.Width * 0.5f) * MathF.Sqrt(lenSqX);
                            SoftwareGraphicsRasterizer.FillCircle(_activeBuffer, _bufW, _bufH, c.X, c.Y, r, op.Color, alpha, clip);
                            break;
                        }
                    }
                }
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                RasterizeEllipsePath(op.Bounds, isStroke: false, in op, in m3, alpha, clip, clipMask);
                break;

            case DrawOpKind.StrokeEllipse:
                if (isUniformScale && clipMask is null && !op.FlagA)
                    SoftwareGraphicsRasterizer.StrokeEllipse(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.Color, op.StrokeWidth * avgScale, alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeEllipsePath(op.Bounds, isStroke: true, in op, in m3, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.DrawLine:
            {
                PointF a = new(op.Bounds.X, op.Bounds.Y), b = new(op.Bounds.Right, op.Bounds.Bottom);
                if (isUniformScale && !op.FlagA && op.StrokeCap == StrokeCap.Round && clipMask is null)
                {
                    SoftwareGraphicsRasterizer.DrawLine(_activeBuffer, _bufW, _bufH, xf.TransformPoint(a), xf.TransformPoint(b), op.Color, op.StrokeWidth * avgScale, false, 0f, 0f, alpha, clip);
                }
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    var lp = new VectorPath();
                    lp.MoveTo(a);
                    lp.LineTo(b);
                    VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, lp, PaintFromStrokeOp(in op), in m3, alpha, clip, clipMask);
                }
                break;
            }

            case DrawOpKind.DrawPolyline:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                ReadOnlySpan<PointF> pts = buffer.GetPoints(op.DataOffset, op.DataLength);
                var lp = new VectorPath();
                lp.AddPolygon(pts, close: false);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, lp, PaintFromStrokeOp(in op), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.FillPolygon:
            {
                if (op.BrushKind == BrushKind.None) break;
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                ReadOnlySpan<PointF> pts = buffer.GetPoints(op.DataOffset, op.DataLength);
                var poly = new VectorPath { FillType = PathFillType.EvenOdd };
                poly.AddPolygon(pts, close: true);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, poly, PaintFromFillOp(in op), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.FillLinearGradient:
                if (isUniformScale && clipMask is null)
                    SoftwareGraphicsRasterizer.FillLinearGradient(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.CornerRadius * avgScale, op.ScalarA, buffer.GetStops(op.DataOffset, op.DataLength), alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeGradientRect(in op, buffer.GetStops(op.DataOffset, op.DataLength), isLinear: true, in m3, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.FillRadialGradient:
                if (isUniformScale && clipMask is null)
                    SoftwareGraphicsRasterizer.FillRadialGradient(_activeBuffer, _bufW, _bufH, xf.MapRect(op.Bounds), op.CornerRadius * avgScale, new PointF(op.ScalarA, op.ScalarB), op.ScalarC, buffer.GetStops(op.DataOffset, op.DataLength), alpha, clip);
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    RasterizeGradientRect(in op, buffer.GetStops(op.DataOffset, op.DataLength), isLinear: false, in m3, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.FillGlass:
            {
                RectF r = hasPersp ? m3.MapRect(op.Bounds) : xf.MapRect(op.Bounds);
                float gScale = isAxisAligned ? avgScale : 1f;
                float gRadius = op.CornerRadius * gScale;
                if (op.ScalarA > 0.5f)
                    SoftwareGraphicsRasterizer.BlurRegion(_activeBuffer, _bufW, _bufH, r, gRadius, Math.Clamp(op.ScalarA * gScale * 0.55f, 1f, 12f), clip);
                SoftwareGraphicsRasterizer.FillRoundRect(_activeBuffer, _bufW, _bufH, r, gRadius, op.Color, op.SecondaryColor, alpha, clip, clipMask);
                if (op.ScalarB > 0.01f)
                {
                    RectF glossRect = new(r.X + gScale, r.Y + gScale, MathF.Max(0f, r.Width - (2f * gScale)), r.Height * Math.Clamp(op.ScalarC, 0.1f, 0.9f));
                    Color gloss = Color.White.ScaleAlpha(op.ScalarB * 0.25f);
                    SoftwareGraphicsRasterizer.FillRoundRect(_activeBuffer, _bufW, _bufH, glossRect, MathF.Max(0f, gRadius - gScale), gloss, gloss.ScaleAlpha(0.12f), alpha, clip, clipMask);
                }
                if (op.BorderOuter.A > 0)
                    SoftwareGraphicsRasterizer.StrokeRoundRect(_activeBuffer, _bufW, _bufH, r, gRadius, op.BorderOuter, gScale, alpha, clip, clipMask);
                if (op.BorderInner.A > 0 && r.Width > 4f * gScale && r.Height > 4f * gScale)
                    SoftwareGraphicsRasterizer.StrokeRoundRect(_activeBuffer, _bufW, _bufH, r.Inflate(-gScale, -gScale), MathF.Max(0f, gRadius - gScale), op.BorderInner, gScale, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawSvgPath:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                float sx = op.Bounds.Width / MathF.Max(1f, op.ScalarA);
                float sy = op.Bounds.Height / MathF.Max(1f, op.ScalarB);
                VectorPath svgPath = SvgPathParser.ParsePath(buffer.GetChars(op.TextOffset, op.TextLength), sx, sy, op.Bounds.X, op.Bounds.Y);
                var paint = new Paint
                {
                    Color = op.Color,
                    IsStroke = op.FlagA,
                    StrokeWidth = op.StrokeWidth,
                    StrokeCap = StrokeCap.Round,
                    StrokeJoin = StrokeJoin.Round,
                    Antialias = true
                };
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, svgPath, paint, in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawImage:
                if (isAxisAligned && clipMask is null)
                {
                    SoftwareGraphicsRasterizer.DrawImage(_activeBuffer, _bufW, _bufH, buffer.GetImage(op.ResourceIndex), xf.MapRect(op.Bounds), op.SecondaryBounds, alpha, op.FlagA, op.FlagB, clip);
                }
                else
                {
                    if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                    Matrix3x3 imgM3 = m3;
                    if (op.FlagA || op.FlagB)
                    {
                        float cx = op.Bounds.MidX, cy = op.Bounds.MidY;
                        Transform2D flipXf = Transform2D.Multiply(
                            Transform2D.CreateTranslation(cx, cy),
                            Transform2D.Multiply(
                                Transform2D.CreateScale(op.FlagA ? -1f : 1f, op.FlagB ? -1f : 1f),
                                Transform2D.CreateTranslation(-cx, -cy)));
                        imgM3 = Matrix3x3.Multiply(m3, Matrix3x3.FromTransform2D(flipXf));
                    }
                    AdvancedPrimitiveRasterizer.DrawImageTransformed(_activeBuffer, _bufW, _bufH, buffer.GetImage(op.ResourceIndex), op.Bounds, op.SecondaryBounds, in imgM3, SamplingOptions.Bilinear, null, alpha, clip, clipMask);
                }
                break;

            case DrawOpKind.DrawImageSampling:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                Paint? p = op.SecondaryResourceIndex >= 0 ? buffer.GetPaint(op.SecondaryResourceIndex) : null;
                AdvancedPrimitiveRasterizer.DrawImageTransformed(_activeBuffer, _bufW, _bufH, buffer.GetImage(op.ResourceIndex), op.Bounds, op.SecondaryBounds, in m3, buffer.GetSampling(op.IntParamA), p, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawText:
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                ExecuteDrawText(in op, buffer, in xf, in m3, isAxisAligned, alpha, clip, clipMask);
                break;

            case DrawOpKind.DrawQrCode:
                if (!hasPersp)
                    SoftwareGraphicsRasterizer.DrawQrCode(_activeBuffer, _bufW, _bufH, buffer.GetQrCode(op.ResourceIndex), xf.MapRect(op.Bounds), op.Color, op.SecondaryColor, op.IntParamA, alpha, clip, clipMask);
                else
                    SoftwareGraphicsRasterizer.DrawQrCode(_activeBuffer, _bufW, _bufH, buffer.GetQrCode(op.ResourceIndex), m3.MapRect(op.Bounds), op.Color, op.SecondaryColor, op.IntParamA, alpha, clip, clipMask);
                break;

            case DrawOpKind.DrawPath:
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, buffer.GetPath(op.ResourceIndex), buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                break;

            case DrawOpKind.DrawRoundRect:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var pair = buffer.GetRoundRectPair(op.ResourceIndex);
                var p = new VectorPath();
                p.AddRoundRect(pair.Outer);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawDRRect:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var pair = buffer.GetRoundRectPair(op.ResourceIndex);
                var p = new VectorPath { FillType = PathFillType.EvenOdd };
                p.AddRoundRect(pair.Outer);
                p.AddRoundRect(pair.Inner);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawArc:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var p = new VectorPath();
                p.AddArc(op.Bounds, op.ScalarA, op.ScalarB, op.FlagA);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawPoints:
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                ExecuteDrawPoints(in op, buffer, in m3, alpha, clip, clipMask);
                break;

            case DrawOpKind.DrawVertices:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                if (op.FlagB)
                {
                    CommandBuffer.VerticesSlice vs = buffer.GetVerticesSlice(op.ResourceIndex);
                    AdvancedPrimitiveRasterizer.DrawVertices(
                        _activeBuffer, _bufW, _bufH,
                        vs.Mode,
                        buffer.GetPoints(vs.PosOff, vs.PosLen),
                        buffer.GetColors(vs.ColorOff, vs.ColorLen),
                        buffer.GetPoints(vs.TexOff, vs.TexLen),
                        buffer.GetIndices(vs.IdxOff, vs.IdxLen),
                        buffer.GetPaint(op.SecondaryResourceIndex),
                        in m3, alpha, clip, clipMask);
                }
                else
                {
                    var v = buffer.GetVertices(op.ResourceIndex);
                    AdvancedPrimitiveRasterizer.DrawVertices(_activeBuffer, _bufW, _bufH, v.Mode, v.Positions, v.Colors, v.TexCoords, v.Indices, buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                }
                break;
            }

            case DrawOpKind.DrawPatch:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var patch = buffer.GetPatch(op.ResourceIndex);
                AdvancedPrimitiveRasterizer.DrawPatch(_activeBuffer, _bufW, _bufH, patch.Cubics12, patch.CornerColors4, patch.TexCoords4, buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawAtlas:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var atlas = buffer.GetAtlas(op.ResourceIndex);
                Paint? p = op.SecondaryResourceIndex >= 0 ? buffer.GetPaint(op.SecondaryResourceIndex) : null;
                for (int s = 0; s < atlas.Sprites.Length; s++)
                {
                    AtlasSprite sp = atlas.Sprites[s];
                    Matrix3x3 spriteMat = Matrix3x3.Multiply(m3, Matrix3x3.FromTransform2D(sp.Transform));
                    var dst = new RectF(0f, 0f, sp.SourceRect.Width, sp.SourceRect.Height);
                    Paint? spPaint = p;
                    if (sp.Tint.R != 255 || sp.Tint.G != 255 || sp.Tint.B != 255)
                    {
                        Filters.ColorFilter tintFilter = Filters.ColorFilter.CreateBlendMode(sp.Tint.WithAlpha(255), BlendMode.Modulate);
                        spPaint = p is not null ? p.Clone() : new Paint();
                        spPaint.ColorFilter = spPaint.ColorFilter is not null
                            ? Filters.ColorFilter.CreateCompose(spPaint.ColorFilter, tintFilter)
                            : tintFilter;
                    }
                    AdvancedPrimitiveRasterizer.DrawImageTransformed(_activeBuffer, _bufW, _bufH, atlas.Atlas, dst, sp.SourceRect, in spriteMat, atlas.Sampling, spPaint, alpha * (sp.Tint.A / 255f), clip, clipMask);
                }
                break;
            }

            case DrawOpKind.DrawImageLattice:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                var lat = buffer.GetLattice(op.ResourceIndex);
                Paint? p = op.SecondaryResourceIndex >= 0 ? buffer.GetPaint(op.SecondaryResourceIndex) : null;
                AdvancedPrimitiveRasterizer.DrawImageLattice(_activeBuffer, _bufW, _bufH, lat.Image, lat.Lattice, op.Bounds, in m3, lat.Sampling, p, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawRegion:
            {
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                Region reg = buffer.GetRegion(op.ResourceIndex);
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, reg.ToPath(), buffer.GetPaint(op.SecondaryResourceIndex), in m3, alpha, clip, clipMask);
                break;
            }

            case DrawOpKind.DrawTextBlob:
                if (!hasPersp) m3 = Matrix3x3.FromTransform2D(xf);
                ExecuteDrawTextBlob(in op, buffer, in m3, alpha, clip, clipMask);
                break;
        }
    }

    private byte[] MaterializeOrCloneMask(in ClipState clipState, RectF rectLimit)
    {
        bool deferOuter = _layerStack.Count > 0 && _layerStack.Peek().DeferOuterClip && clipState.LayerDepth < _layerStack.Count;
        if (deferOuter)
        {
            return CloneOrCreateClipMask(null, rectLimit, _bufW, _bufH, _bufOriginX, _bufOriginY);
        }
        if (clipState.Mask is null && clipState.AnalyticRRect is { } arc)
        {
            return MaterializeAnalyticRoundRectMask(in arc, rectLimit, _bufW, _bufH, _bufOriginX, _bufOriginY);
        }
        return CloneOrCreateClipMask(clipState.Mask, rectLimit, _bufW, _bufH, _bufOriginX, _bufOriginY);
    }

    private static byte[]? CloneMaskIfPresent(byte[]? mask, int maskW, int maskH)
    {
        if (mask is null) return null;
        int n = maskW * maskH;
        byte[] copy = ArrayPool<byte>.Shared.Rent(n);
        mask.AsSpan(0, n).CopyTo(copy);
        return copy;
    }

    [ThreadStatic]
    private static VectorPath? t_scratchShapePath;

    private static VectorPath AcquireScratchShapePath()
    {
        VectorPath p = t_scratchShapePath ??= new VectorPath(24, 48);
        p.Reset();
        return p;
    }

    private void RasterizeRectPath(RectF rect, float cornerRadius, bool isStroke, in DrawOp op, in Matrix3x3 ctm, float alpha, RectF clip, byte[]? clipMask)
    {
        VectorPath p = AcquireScratchShapePath();
        if (cornerRadius > 0f) p.AddRoundRect(rect, cornerRadius);
        else p.AddRect(rect);
        Paint paint = isStroke ? PaintFromStrokeOp(in op) : PaintFromFillOp(in op);
        VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, paint, in ctm, alpha, clip, clipMask);
    }

    private void RasterizeEllipsePath(RectF bounds, bool isStroke, in DrawOp op, in Matrix3x3 ctm, float alpha, RectF clip, byte[]? clipMask)
    {
        VectorPath p = AcquireScratchShapePath();
        p.AddOval(bounds);
        Paint paint = isStroke ? PaintFromStrokeOp(in op) : PaintFromFillOp(in op);
        VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, paint, in ctm, alpha, clip, clipMask);
    }

    private static Paint PaintFromFillOp(in DrawOp op)
    {
        if (op.BrushKind == BrushKind.LinearGradient)
        {
            float rad = op.ScalarA * (MathF.PI / 180f);
            float dx = MathF.Cos(rad) * op.Bounds.Width * 0.5f;
            float dy = MathF.Sin(rad) * op.Bounds.Height * 0.5f;
            PointF mid = new(op.Bounds.MidX, op.Bounds.MidY);
            GradientStop[] stops = [new(0f, op.Color), new(1f, op.Color.ScaleAlpha(0.25f))];
            return new Paint { Shader = Shader.CreateLinearGradient(new PointF(mid.X - dx, mid.Y - dy), new PointF(mid.X + dx, mid.Y + dy), stops), Antialias = true };
        }
        if (op.BrushKind == BrushKind.RadialGradient)
        {
            PointF center = new(op.Bounds.X + (op.Bounds.Width * op.ScalarB), op.Bounds.Y + (op.Bounds.Height * op.ScalarC));
            float radius = MathF.Max(1f, MathF.Max(op.Bounds.Width, op.Bounds.Height) * MathF.Max(0.05f, op.ScalarD));
            GradientStop[] stops = [new(0f, op.Color), new(1f, op.Color.ScaleAlpha(0.25f))];
            return new Paint { Shader = Shader.CreateRadialGradient(center, radius, stops), Antialias = true };
        }
        return new Paint { Color = op.Color, Antialias = true };
    }

    private void RasterizeGradientRect(in DrawOp op, ReadOnlySpan<GradientStop> stops, bool isLinear, in Matrix3x3 ctm, float alpha, RectF clip, byte[]? clipMask)
    {
        var p = new VectorPath();
        if (op.CornerRadius > 0f) p.AddRoundRect(op.Bounds, op.CornerRadius);
        else p.AddRect(op.Bounds);

        Shader shader;
        if (isLinear)
        {
            float rad = op.ScalarA * (MathF.PI / 180f);
            float dx = MathF.Cos(rad) * op.Bounds.Width * 0.5f;
            float dy = MathF.Sin(rad) * op.Bounds.Height * 0.5f;
            PointF mid = new(op.Bounds.MidX, op.Bounds.MidY);
            shader = Shader.CreateLinearGradient(new PointF(mid.X - dx, mid.Y - dy), new PointF(mid.X + dx, mid.Y + dy), stops);
        }
        else
        {
            PointF center = new(op.Bounds.X + (op.Bounds.Width * op.ScalarA), op.Bounds.Y + (op.Bounds.Height * op.ScalarB));
            float radius = MathF.Max(1f, MathF.Max(op.Bounds.Width, op.Bounds.Height) * op.ScalarC);
            shader = Shader.CreateRadialGradient(center, radius, stops);
        }

        var paint = new Paint { Shader = shader, Antialias = true };
        VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, paint, in ctm, alpha, clip, clipMask);
    }

    private static Paint PaintFromStrokeOp(in DrawOp op) => new()
    {
        Color = op.Color,
        IsStroke = true,
        StrokeWidth = op.StrokeWidth,
        StrokeCap = op.StrokeCap,
        StrokeJoin = op.StrokeJoin,
        MiterLimit = op.ScalarD > 0f ? op.ScalarD : 4f,
        PathEffect = op.FlagA ? new DashPathEffect([MathF.Max(0.5f, op.ScalarA), MathF.Max(0.5f, op.ScalarB)], op.ScalarC) : null,
        Antialias = true
    };

    private void ExecuteDrawPoints(in DrawOp op, CommandBuffer buffer, in Matrix3x3 ctm, float alpha, RectF clip, byte[]? clipMask)
    {
        ReadOnlySpan<PointF> pts = buffer.GetPoints(op.DataOffset, op.DataLength);
        Paint paint = buffer.GetPaint(op.SecondaryResourceIndex);
        var mode = (PointMode)op.IntParamA;
        if (mode == PointMode.Points)
        {
            float r = MathF.Max(0.5f, paint.StrokeWidth * 0.5f);
            var fillPaint = paint.Clone();
            fillPaint.IsStroke = false;
            var p = new VectorPath();
            for (int i = 0; i < pts.Length; i++)
            {
                if (paint.StrokeCap == StrokeCap.Round) p.AddCircle(pts[i].X, pts[i].Y, r);
                else p.AddRect(new RectF(pts[i].X - r, pts[i].Y - r, r * 2f, r * 2f));
            }
            VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, p, fillPaint, in ctm, alpha, clip, clipMask);
            return;
        }

        var lp = new VectorPath();
        if (mode == PointMode.Lines)
        {
            for (int i = 0; i + 1 < pts.Length; i += 2)
            {
                lp.MoveTo(pts[i]);
                lp.LineTo(pts[i + 1]);
            }
        }
        else
        {
            lp.AddPolygon(pts, close: false);
        }
        var strokePaint = paint.Clone();
        strokePaint.IsStroke = true;
        VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, lp, strokePaint, in ctm, alpha, clip, clipMask);
    }

    private void ExecuteDrawText(in DrawOp op, CommandBuffer buffer, in Transform2D xf, in Matrix3x3 m3, bool isAxisAligned, float alpha, RectF clip, byte[]? clipMask)
    {
        ReadOnlySpan<char> chars = buffer.GetChars(op.TextOffset, op.TextLength);
        var style = new TextStyle(
            op.FontFamily ?? "Segoe UI",
            op.ScalarA > 0f ? op.ScalarA : 14f,
            op.Color,
            Weight: op.IntParamA > 0 ? op.IntParamA : 400,
            Italic: (op.IntParamB & 0x08) != 0,
            Underline: (op.IntParamB & 0x10) != 0,
            Strikethrough: (op.IntParamB & 0x20) != 0,
            Align: op.TextAlign,
            Direction: (TextDirection)(op.IntParamB & 0x07),
            WordWrap: op.FlagA,
            Ellipsis: op.FlagB,
            LineHeight: op.ScalarB > 0.5f ? op.ScalarB : 1.3f,
            LetterSpacing: op.ScalarC,
            Features: (OpenTypeFeatures)((op.IntParamB >> 8) & 0xFF),
            ShadowColor: op.ShadowColor,
            ShadowOffsetX: op.SecondaryBounds.X,
            ShadowOffsetY: op.SecondaryBounds.Y,
            OutlineColor: op.SecondaryColor,
            OutlineWidth: op.StrokeWidth);

        if (isAxisAligned && clipMask is null && MathF.Abs(MathF.Abs(xf.M11) - MathF.Abs(xf.M22)) < 1e-3f)
        {
            float sx = MathF.Abs(xf.M11);
            float sy = MathF.Abs(xf.M22);
            float avg = (sx + sy) * 0.5f;
            TextStyle scaledStyle = style with
            {
                Size = style.Size * avg,
                LetterSpacing = style.LetterSpacing * avg,
                ShadowOffsetX = style.ShadowOffsetX * sx,
                ShadowOffsetY = style.ShadowOffsetY * sy,
                OutlineWidth = style.OutlineWidth * avg
            };
            TextLayoutEngine.DrawText(_activeBuffer, _bufW, _bufH, chars, xf.MapRect(op.Bounds), in scaledStyle, alpha, clip);
            return;
        }

        // 旋轉、斜切、透視或具裁切遮罩文字：透過字形向量路徑套用變換矩陣並保留陰影與外框
        VectorPath textPath = TextLayoutEngine.GetTextPath(chars, in style, op.Bounds);
        if (!textPath.IsEmpty)
        {
            if (style.ShadowColor.A > 0)
            {
                Matrix3x3 shM3 = Matrix3x3.Multiply(m3, Matrix3x3.FromTransform2D(Transform2D.CreateTranslation(style.ShadowOffsetX, style.ShadowOffsetY)));
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, textPath, new Paint { Color = style.ShadowColor, Antialias = true }, in shM3, alpha, clip, clipMask);
            }
            if (style.OutlineWidth > 0f && style.OutlineColor.A > 0)
            {
                VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, textPath, new Paint { Color = style.OutlineColor, IsStroke = true, StrokeWidth = style.OutlineWidth * 2f, StrokeJoin = StrokeJoin.Round, Antialias = true }, in m3, alpha, clip, clipMask);
            }
            VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, textPath, new Paint { Color = style.Color, Antialias = true }, in m3, alpha, clip, clipMask);
        }
    }

    private void ExecuteDrawTextBlob(in DrawOp op, CommandBuffer buffer, in Matrix3x3 m3, float alpha, RectF clip, byte[]? clipMask)
    {
        TextBlob blob = buffer.GetTextBlob(op.ResourceIndex);
        Paint paint = buffer.GetPaint(op.SecondaryResourceIndex);
        m3.TryToTransform2D(out Transform2D xf);

        bool isPureTranslation = !m3.HasPerspective &&
            MathF.Abs(xf.M11 - 1f) < 1e-4f && MathF.Abs(xf.M12) < 1e-4f &&
            MathF.Abs(xf.M21) < 1e-4f && MathF.Abs(xf.M22 - 1f) < 1e-4f;
        if (isPureTranslation && clipMask is null &&
            !paint.IsStroke && paint.Shader is null && paint.MaskFilter is null &&
            paint.ImageFilter is null && paint.ColorFilter is null && paint.Blender is null &&
            paint.ColorF is null && (paint.ColorSpace is null || paint.ColorSpace.Kind == ColorSpaceKind.Srgb) &&
            paint.PathEffect is null && paint.BlendMode == BlendMode.SrcOver)
        {
            Color effectiveColor = paint.Color.ScaleAlpha(alpha);
            if (effectiveColor.A > 0)
            {
                FontEdging edging = paint.Antialias ? FontEdging.Antialias : FontEdging.Alias;
                TextLayoutEngine.DrawTextBlobCached(
                    _activeBuffer, _bufW, _bufH, blob,
                    op.Bounds.X + xf.Tx, op.Bounds.Y + xf.Ty,
                    effectiveColor, clip, edging);
            }
            return;
        }

        var combined = new VectorPath { FillType = PathFillType.Winding };
        Transform2D? nullableXf = m3.HasPerspective ? null : xf;
        foreach (TextBlobRun run in blob.Runs)
        {
            for (int i = 0; i < run.GlyphIds.Length; i++)
            {
                float gx = op.Bounds.X + run.Positions[i].X;
                float gy = op.Bounds.Y + run.Positions[i].Y;
                if (!m3.HasPerspective && ColorFontRenderer.TryDrawColorGlyph(_activeBuffer, _bufW, _bufH, run.Face.Font, run.GlyphIds[i],
                        run.FontSize, gx, gy, paint.Color.ScaleAlpha(alpha), clip, in nullableXf))
                {
                    continue;
                }
                VectorPath gp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(
                    run.Face.Font, run.GlyphIds[i], run.FontSize, gx, gy, run.SynthItalic, run.NormalizedVarCoords);
                if (!gp.IsEmpty) combined.AddPath(gp);
            }
        }
        if (!combined.IsEmpty)
        {
            VectorPathRasterizer.RasterizePath(_activeBuffer, _bufW, _bufH, combined, paint, in m3, alpha, clip, clipMask);
        }
    }
}

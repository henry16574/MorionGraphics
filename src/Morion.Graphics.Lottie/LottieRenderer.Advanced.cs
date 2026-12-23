using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Lottie;

public static partial class LottieRenderer
{
    private static void RenderSingleLayerContent(
        ref FrameCanvas canvas,
        LottieAnimation anim,
        LottieLayer layer,
        Dictionary<int, LottieLayer> byIndex,
        float frame,
        in Transform2D parentXf)
    {
        if (layer.Hidden || frame < layer.InPoint || frame >= layer.OutPoint) return;

        Transform2D worldMat = ComputeLayerWorldTransform(layer, byIndex, anim, frame);
        Transform2D totalXf = Transform2D.Multiply(in worldMat, in parentXf);
        float op = Math.Clamp(layer.Transform.Opacity.EvaluateScalar(frame, anim, layer, byIndex, 100f) * 0.01f, 0f, 1f);
        if (op <= 0.001f) return;

        using FrameCanvas.TransformScope tScope = canvas.Transform(worldMat);
        using FrameCanvas.OpacityScope oScope = op < 0.999f ? canvas.Opacity(op) : default;

        // 套用 masksProperties 向量遮罩
        RenderLayerWithMasksRecursive(ref canvas, anim, layer, byIndex, 0, frame, in totalXf);
    }

    private static void RenderSingleLayerContent3D(
        ref FrameCanvas canvas,
        LottieAnimation anim,
        LottieLayer layer,
        Dictionary<int, LottieLayer> byIndex,
        float frame,
        in Matrix3x3 projectedMat,
        in Transform2D parentXf)
    {
        if (layer.Hidden || frame < layer.InPoint || frame >= layer.OutPoint) return;
        float op = Math.Clamp(layer.Transform.Opacity.EvaluateScalar(frame, anim, layer, byIndex, 100f) * 0.01f, 0f, 1f);
        if (op <= 0.001f) return;

        using FrameCanvas.TransformScope tScope = canvas.Transform(in projectedMat);
        using FrameCanvas.OpacityScope oScope = op < 0.999f ? canvas.Opacity(op) : default;

        RenderLayerWithMasksRecursive(ref canvas, anim, layer, byIndex, 0, frame, in parentXf);
    }

    private static void RenderLayerWithMasksRecursive(
        ref FrameCanvas canvas, LottieAnimation anim, LottieLayer layer, Dictionary<int, LottieLayer> byIndex, int maskIdx, float frame, in Transform2D totalXf)
    {
        if (maskIdx < layer.Masks.Count)
        {
            LottieMask mask = layer.Masks[maskIdx];
            if (mask.Mode != "n" && mask.Path is not null)
            {
                // Combine consecutive additive non-inverted masks via union so disjoint additive masks are all visible
                if (mask.Mode == "a" && !mask.Inverted)
                {
                    VectorPath? unionPath = BuildBezierVectorPath(mask.Path, frame);
                    int nextIdx = maskIdx + 1;
                    while (nextIdx < layer.Masks.Count && layer.Masks[nextIdx].Mode == "a" && !layer.Masks[nextIdx].Inverted && layer.Masks[nextIdx].Path is not null)
                    {
                        VectorPath? extra = BuildBezierVectorPath(layer.Masks[nextIdx].Path!, frame);
                        if (extra is not null && !extra.IsEmpty)
                            unionPath = unionPath is null || unionPath.IsEmpty ? extra : PathOps.Op(unionPath, extra, PathOp.Union);
                        nextIdx++;
                    }
                    if (unionPath is not null && !unionPath.IsEmpty)
                    {
                        using FrameCanvas.ClipScope cs = canvas.ClipPath(unionPath, antialias: true);
                        RenderLayerWithMasksRecursive(ref canvas, anim, layer, byIndex, nextIdx, frame, in totalXf);
                        return;
                    }
                    RenderLayerWithMasksRecursive(ref canvas, anim, layer, byIndex, nextIdx, frame, in totalXf);
                    return;
                }

                VectorPath? vp = BuildBezierVectorPath(mask.Path, frame);
                if (vp is not null && !vp.IsEmpty)
                {
                    // XOR rule: inverted subtract behaves as Add (no invert), non-inverted subtract subtracts
                    bool shouldInvert = (mask.Mode == "s") ^ mask.Inverted;
                    if (mask.Mode == "f")
                    {
                        vp.FillType = PathFillType.EvenOdd;
                    }
                    else if (shouldInvert)
                    {
                        var full = new VectorPath();
                        full.AddRect(new RectF(-anim.Width * 2f, -anim.Height * 2f, anim.Width * 5f, anim.Height * 5f));
                        vp = PathOps.Op(full, vp, PathOp.Difference);
                    }
                    using FrameCanvas.ClipScope cs = canvas.ClipPath(vp, antialias: true);
                    RenderLayerWithMasksRecursive(ref canvas, anim, layer, byIndex, maskIdx + 1, frame, in totalXf);
                    return;
                }
            }
            RenderLayerWithMasksRecursive(ref canvas, anim, layer, byIndex, maskIdx + 1, frame, in totalXf);
            return;
        }

        if (layer.LayerType == LottieLayerType.Solid && layer.SolidColor.A > 0)
        {
            canvas.FillRect(new RectF(0f, 0f, layer.SolidWidth, layer.SolidHeight), layer.SolidColor);
        }
        else if (layer.LayerType == LottieLayerType.Image &&
                 !string.IsNullOrEmpty(layer.RefId) &&
                 anim.ImageAssets.TryGetValue(layer.RefId, out RgbaImage? img))
        {
            canvas.DrawImage(img, new RectF(0f, 0f, img.Width, img.Height));
        }
        else if (layer.LayerType == LottieLayerType.Precomp &&
                 !string.IsNullOrEmpty(layer.RefId) &&
                 anim.PrecompAssets.TryGetValue(layer.RefId, out IReadOnlyList<LottieLayer>? subLayers))
        {
            float subFrame = layer.TimeRemap is not null
                ? layer.TimeRemap.EvaluateScalar(frame, anim, layer, byIndex, 0f) * MathF.Max(1f, anim.FrameRate)
                : (frame - layer.StartTime) / layer.TimeStretch;
            if (layer.CompWidth > 0 && layer.CompHeight > 0)
            {
                using FrameCanvas.ClipScope pc = canvas.Clip(new RectF(0f, 0f, layer.CompWidth, layer.CompHeight));
                RenderLayerList(ref canvas, anim, subLayers, subFrame, in totalXf);
            }
            else
            {
                RenderLayerList(ref canvas, anim, subLayers, subFrame, in totalXf);
            }
        }
        else if (layer.LayerType == LottieLayerType.Shape)
        {
            RenderShapeList(ref canvas, anim, layer, byIndex, layer.Shapes, frame, in totalXf);
        }
        else if (layer.LayerType == LottieLayerType.Text && layer.TextDocument is { } doc && !string.IsNullOrEmpty(doc.Text))
        {
            float layoutW = MathF.Max(anim.Width * 2f, doc.FontSize * doc.Text.Length * 1.2f);
            float startX = doc.Justify == TextAlign.Center ? -layoutW * 0.5f : doc.Justify == TextAlign.Right ? -layoutW : 0f;
            var rect = new RectF(startX, -doc.FontSize * 0.9f, layoutW, doc.LineHeight > 0 ? doc.LineHeight * 2f : doc.FontSize * 2f);
            var style = new TextStyle(
                doc.FontFamily, doc.FontSize, doc.FillColor, Align: doc.Justify,
                OutlineColor: doc.StrokeColor ?? default, OutlineWidth: doc.StrokeWidth);
            canvas.DrawText(doc.Text, rect, style);
        }
    }

    private static void RenderLayerWithTrackMatte(
        ref FrameCanvas canvas,
        LottieAnimation anim,
        LottieLayer layer,
        LottieLayer matteLayer,
        Dictionary<int, LottieLayer> byIndex,
        float frame)
    {
        int w = Math.Clamp(anim.Width, 1, 4096);
        int h = Math.Clamp(anim.Height, 1, 4096);
        byte[] contentPx = RenderLayerIsolatedRgba(anim, layer, byIndex, frame, w, h);
        byte[] mattePx = RenderLayerIsolatedRgba(anim, matteLayer, byIndex, frame, w, h);

        int pxCount = w * h;
        for (int p = 0; p < pxCount; p++)
        {
            int o = p * 4;
            byte srcA = contentPx[o + 3];
            if (srcA == 0) continue;

            byte mR = mattePx[o], mG = mattePx[o + 1], mB = mattePx[o + 2], mA = mattePx[o + 3];
            int factor = layer.TrackMatteType switch
            {
                LottieTrackMatteType.Alpha => mA,
                LottieTrackMatteType.AlphaInverted => 255 - mA,
                LottieTrackMatteType.Luma => ((((77 * mR) + (150 * mG) + (29 * mB)) >> 8) * mA + 127) / 255,
                LottieTrackMatteType.LumaInverted => 255 - (((((77 * mR) + (150 * mG) + (29 * mB)) >> 8) * mA + 127) / 255),
                _ => 255
            };
            contentPx[o + 3] = (byte)((srcA * factor + 127) / 255);
        }

        var composed = new RgbaImage(w, h, contentPx, hasNonOpaqueAlpha: true);
        canvas.DrawImage(composed, new RectF(0f, 0f, anim.Width, anim.Height));
    }

    private static byte[] RenderLayerIsolatedRgba(
        LottieAnimation anim,
        LottieLayer layer,
        Dictionary<int, LottieLayer> byIndex,
        float frame,
        int w,
        int h)
    {
        using GraphicsSurface surf = GraphicsSurface.Create(w, h, useHardware: false);
        FrameCanvas c = surf.BeginFrame();
        try
        {
            c.Clear(Color.Transparent);
            Transform2D id = Transform2D.Identity;
            RenderSingleLayerContent(ref c, anim, layer, byIndex, frame, in id);
        }
        finally
        {
            c.Dispose();
        }
        byte[] rgba = new byte[w * h * 4];
        surf.TryCopyRgba(rgba);
        return rgba;
    }

    private static void DrawGradientFillShape(
        ref FrameCanvas canvas, LottieAnimation anim, LottieLayer? layer, IReadOnlyDictionary<int, LottieLayer> byIndex,
        List<VectorPath> geometryList, LottieTrimShape? trim, LottieGradientFillShape gf, float frame, in Transform2D canvasXf)
    {
        Shader shader = BuildGradientShader(anim, layer, byIndex, gf.GradientType, gf.StartPoint, gf.EndPoint, gf.StopCount, gf.GradientColors, gf.Opacity, frame, in canvasXf);
        VectorPath combined = MergeGeometries(geometryList, trim, anim, layer, byIndex, frame);
        combined.FillType = gf.FillRule == 2 ? PathFillType.EvenOdd : PathFillType.Winding;
        canvas.DrawPath(combined, new Paint { Shader = shader, Antialias = true });
    }

    private static void DrawGradientStrokeShape(
        ref FrameCanvas canvas, LottieAnimation anim, LottieLayer? layer, IReadOnlyDictionary<int, LottieLayer> byIndex,
        List<VectorPath> geometryList, LottieTrimShape? trim, LottieGradientStrokeShape gs, float frame, in Transform2D canvasXf)
    {
        float width = MathF.Max(0f, gs.Width.EvaluateScalar(frame, anim, layer, byIndex, 1f));
        if (width <= 0f) return;
        Shader shader = BuildGradientShader(anim, layer, byIndex, gs.GradientType, gs.StartPoint, gs.EndPoint, gs.StopCount, gs.GradientColors, gs.Opacity, frame, in canvasXf);
        VectorPath combined = MergeGeometries(geometryList, trim, anim, layer, byIndex, frame);
        canvas.DrawPath(combined, new Paint
        {
            Shader = shader,
            IsStroke = true,
            StrokeWidth = width,
            StrokeCap = gs.LineCap,
            StrokeJoin = gs.LineJoin,
            Antialias = true
        });
    }

    private static Shader BuildGradientShader(
        LottieAnimation anim,
        LottieLayer? layer,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        int gradType,
        LottieAnimatedProperty startProp,
        LottieAnimatedProperty endProp,
        int stopCountHint,
        LottieAnimatedProperty colorsProp,
        LottieAnimatedProperty opacityProp,
        float frame,
        in Transform2D canvasXf)
    {
        _ = canvasXf;
        PointF start = startProp.EvaluatePoint(frame, anim, layer, byIndex);
        PointF end = endProp.EvaluatePoint(frame, anim, layer, byIndex, new PointF(100f, 0f));
        float layerAlpha = Math.Clamp(opacityProp.EvaluateScalar(frame, anim, layer, byIndex, 100f) * 0.01f, 0f, 1f);
        var cCtx = new LottieExpressionContext(anim, layer, colorsProp, frame, byIndex);
        float[] raw = colorsProp.EvaluateArray(frame, in cCtx);
        if (raw.Length < 4)
        {
            return new SolidColorShader(Morion.Graphics.ColorManagement.ColorF.Transparent);
        }

        int count = stopCountHint > 0 ? stopCountHint : raw.Length / 4;
        count = Math.Clamp(count, 1, Math.Max(1, raw.Length / 4));

        int alphaOffset = count * 4;
        int alphaCount = raw.Length >= alphaOffset + 2 ? (raw.Length - alphaOffset) / 2 : 0;

        static float SampleOpacityAt(float[] data, int off, int n, float t)
        {
            if (n <= 0) return 1f;
            float firstOff = data[off];
            if (t <= firstOff || n == 1) return Math.Clamp(data[off + 1], 0f, 1f);
            for (int k = 0; k < n - 1; k++)
            {
                float o0 = data[off + (k * 2)];
                float a0 = data[off + (k * 2) + 1];
                float o1 = data[off + ((k + 1) * 2)];
                float a1 = data[off + ((k + 1) * 2) + 1];
                if (t <= o1)
                {
                    float u = MathF.Abs(o1 - o0) < 1e-5f ? 0f : (t - o0) / (o1 - o0);
                    return Math.Clamp(a0 + ((a1 - a0) * u), 0f, 1f);
                }
            }
            return Math.Clamp(data[off + ((n - 1) * 2) + 1], 0f, 1f);
        }

        var stops = new GradientStop[count];
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            float pos = Math.Clamp(raw[o], 0f, 1f);
            float r = raw[o + 1], g = raw[o + 2], b = raw[o + 3];
            float scale = MathF.Max(r, MathF.Max(g, b)) > 1.001f ? 1f : 255f;
            float stopAlpha = alphaCount > 0 ? SampleOpacityAt(raw, alphaOffset, alphaCount, pos) : 1f;
            stops[i] = new GradientStop(pos, Color.Rgba(
                (byte)Math.Clamp(MathF.Round(r * scale), 0, 255),
                (byte)Math.Clamp(MathF.Round(g * scale), 0, 255),
                (byte)Math.Clamp(MathF.Round(b * scale), 0, 255),
                (byte)Math.Clamp(MathF.Round(255f * stopAlpha * layerAlpha), 0, 255)));
        }

        if (gradType == 2)
        {
            float dx = end.X - start.X, dy = end.Y - start.Y;
            float radius = MathF.Max(1f, MathF.Sqrt((dx * dx) + (dy * dy)));
            return new RadialGradientShader(start, radius, stops);
        }
        return new LinearGradientShader(start, end, stops);
    }
}

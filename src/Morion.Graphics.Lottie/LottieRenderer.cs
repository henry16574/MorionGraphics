using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Lottie;

/// <summary>將已解析的 <see cref="LottieAnimation"/> 依據指定幀數即時向量光柵化至 <see cref="FrameCanvas"/> 或 <see cref="RgbaImage"/>。</summary>
public static partial class LottieRenderer
{
    public static RgbaImage RenderFrameToImage(LottieAnimation animation, float frame, int width = 0, int height = 0)
    {
        ArgumentNullException.ThrowIfNull(animation);
        int w = width > 0 ? width : Math.Clamp(animation.Width, 1, 4096);
        int h = height > 0 ? height : Math.Clamp(animation.Height, 1, 4096);
        using GraphicsSurface surface = GraphicsSurface.Create(w, h, useHardware: false);
        FrameCanvas canvas = surface.BeginFrame();
        try
        {
            canvas.Clear(Color.Transparent);
            RenderFrame(ref canvas, animation, frame, new RectF(0f, 0f, w, h));
        }
        finally
        {
            canvas.Dispose();
        }
        byte[] rgba = new byte[w * h * 4];
        surface.TryCopyRgba(rgba);
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: true);
    }

    public static void RenderFrame(ref FrameCanvas canvas, LottieAnimation animation, float frame, RectF? dstBounds = null)
    {
        ArgumentNullException.ThrowIfNull(animation);
        RectF dst = dstBounds ?? new RectF(0f, 0f, animation.Width, animation.Height);
        float sx = dst.Width / MathF.Max(1f, animation.Width);
        float sy = dst.Height / MathF.Max(1f, animation.Height);
        float scale = MathF.Min(sx, sy);
        float ox = dst.X + ((dst.Width - (animation.Width * scale)) * 0.5f);
        float oy = dst.Y + ((dst.Height - (animation.Height * scale)) * 0.5f);

        using FrameCanvas.TransformScope _ = canvas.Transform(new Transform2D(scale, 0f, 0f, scale, ox, oy));
        Transform2D rootXf = new(scale, 0f, 0f, scale, ox, oy);
        RenderLayerList(ref canvas, animation, animation.Layers, frame, in rootXf);
    }

    private static void RenderLayerList(
        ref FrameCanvas canvas, LottieAnimation anim, IReadOnlyList<LottieLayer> layers, float frame, in Transform2D parentXf)
    {
        var byIndex = new Dictionary<int, LottieLayer>(layers.Count);
        foreach (LottieLayer l in layers) byIndex[l.Index] = l;

        bool hasAnyCameraOr3D = false;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Is3D || layers[i].LayerType == LottieLayerType.Camera)
            {
                hasAnyCameraOr3D = true;
                break;
            }
        }

        LottieCameraState camera = hasAnyCameraOr3D
            ? LottieCameraState.ResolveActiveCamera(anim, layers, byIndex, frame)
            : default;

        // Lottie layers render bottom-to-top (reverse of array order); contiguous 3D runs are Z-sorted back-to-front
        int iIdx = layers.Count - 1;
        while (iIdx >= 0)
        {
            LottieLayer layer = layers[iIdx];
            if (layer.LayerType == LottieLayerType.Camera || layer.IsTrackMatteSource ||
                layer.Hidden || frame < layer.InPoint || frame >= layer.OutPoint)
            {
                iIdx--;
                continue;
            }

            if (hasAnyCameraOr3D && layer.Is3D && layer.TrackMatteType == LottieTrackMatteType.None)
            {
                var run3D = new List<(LottieLayer Layer, Matrix3x3 Proj2D, float DepthZ)>();
                while (iIdx >= 0)
                {
                    LottieLayer cur = layers[iIdx];
                    if (cur.LayerType == LottieLayerType.Camera) { iIdx--; continue; }
                    if (!cur.Is3D || cur.TrackMatteType != LottieTrackMatteType.None) break;
                    iIdx--;
                    if (cur.IsTrackMatteSource || cur.Hidden || frame < cur.InPoint || frame >= cur.OutPoint) continue;

                    Matrix4x4F world4 = LottieCameraState.ComputeLayerWorldMatrix4x4(anim, cur, byIndex, frame);
                    if (camera.TryProjectLayer(in world4, out Matrix3x3 proj2D, out float depthZ))
                    {
                        run3D.Add((cur, proj2D, depthZ));
                    }
                }

                // Painter's algorithm: farthest depthZ renders first
                run3D.Sort(static (a, b) => b.DepthZ.CompareTo(a.DepthZ));
                for (int r = 0; r < run3D.Count; r++)
                {
                    Matrix3x3 proj2D = run3D[r].Proj2D;
                    RenderSingleLayerContent3D(ref canvas, anim, run3D[r].Layer, byIndex, frame, in proj2D, in parentXf);
                }
                continue;
            }

            if (layer.TrackMatteType != LottieTrackMatteType.None && (layer.MatteParentIndex.HasValue || iIdx > 0))
            {
                LottieLayer? matteLayer = layer.MatteParentIndex.HasValue && byIndex.TryGetValue(layer.MatteParentIndex.Value, out LottieLayer? explicitMatte)
                    ? explicitMatte
                    : (iIdx > 0 ? layers[iIdx - 1] : null);
                if (matteLayer is not null)
                    RenderLayerWithTrackMatte(ref canvas, anim, layer, matteLayer, byIndex, frame);
                else
                    RenderSingleLayerContent(ref canvas, anim, layer, byIndex, frame, in parentXf);
            }
            else
            {
                RenderSingleLayerContent(ref canvas, anim, layer, byIndex, frame, in parentXf);
            }
            iIdx--;
        }
    }

    private static void RenderShapeList(
        ref FrameCanvas canvas,
        LottieAnimation anim,
        LottieLayer? layer,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        List<LottieShapeItem> items,
        float frame,
        in Transform2D canvasXf)
    {
        var geometryList = new List<VectorPath>();
        LottieTrimShape? trim = null;

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is LottieTrimShape tm && !tm.Hidden) trim = tm;
        }

        // First collect geometries and snapshot the active geometry count for each paint item
        var paintActions = new List<(LottieShapeItem Item, int GeomCount)>();
        for (int i = 0; i < items.Count; i++)
        {
            LottieShapeItem item = items[i];
            if (item.Hidden) continue;

            switch (item)
            {
                case LottieGroupShape grp:
                {
                    Transform2D grpXf = EvaluateTransform2D(grp.Transform, anim, layer, byIndex, frame);
                    float gOp = Math.Clamp(grp.Transform.Opacity.EvaluateScalar(frame, anim, layer, byIndex, 100f) * 0.01f, 0f, 1f);
                    Transform2D combinedXf = Transform2D.Multiply(in grpXf, in canvasXf);
                    using FrameCanvas.TransformScope ts = canvas.Transform(grpXf);
                    using FrameCanvas.OpacityScope os = gOp < 0.999f ? canvas.Opacity(gOp) : default;
                    RenderShapeList(ref canvas, anim, layer, byIndex, grp.Items, frame, in combinedXf);
                    break;
                }
                case LottieRectShape rc:
                {
                    PointF c = rc.Position.EvaluatePoint(frame, anim, layer, byIndex);
                    PointF s = rc.Size.EvaluatePoint(frame, anim, layer, byIndex, new PointF(100f, 100f));
                    float r = rc.Roundness.EvaluateScalar(frame, anim, layer, byIndex, 0f);
                    var vp = new VectorPath();
                    var rect = new RectF(c.X - (s.X * 0.5f), c.Y - (s.Y * 0.5f), s.X, s.Y);
                    if (r > 0.1f) vp.AddRoundRect(new RoundRect(rect, MathF.Min(r, MathF.Min(s.X, s.Y) * 0.5f)));
                    else vp.AddRect(rect);
                    geometryList.Add(vp);
                    break;
                }
                case LottieEllipseShape el:
                {
                    PointF c = el.Position.EvaluatePoint(frame, anim, layer, byIndex);
                    PointF s = el.Size.EvaluatePoint(frame, anim, layer, byIndex, new PointF(100f, 100f));
                    var vp = new VectorPath();
                    vp.AddOval(new RectF(c.X - (s.X * 0.5f), c.Y - (s.Y * 0.5f), s.X, s.Y));
                    geometryList.Add(vp);
                    break;
                }
                case LottiePolystarShape sr:
                    geometryList.Add(BuildPolystar(sr, anim, layer, byIndex, frame));
                    break;
                case LottiePathShape sh:
                {
                    VectorPath? vp = BuildBezierVectorPath(sh, frame);
                    if (vp is not null && !vp.IsEmpty) geometryList.Add(vp);
                    break;
                }
                case LottieFillShape or LottieGradientFillShape or LottieStrokeShape or LottieGradientStrokeShape:
                    if (geometryList.Count > 0) paintActions.Add((item, geometryList.Count));
                    break;
            }
        }

        // Paint in AE reverse stack order: later items draw underneath earlier items
        for (int p = paintActions.Count - 1; p >= 0; p--)
        {
            (LottieShapeItem item, int geomCount) = paintActions[p];
            var slice = geometryList.GetRange(0, geomCount);
            switch (item)
            {
                case LottieFillShape fl:
                {
                    Color clr = EvaluateLottieColor(fl.Color, fl.Opacity, anim, layer, byIndex, frame);
                    var combined = MergeGeometries(slice, trim, anim, layer, byIndex, frame);
                    combined.FillType = fl.FillRule == 2 ? PathFillType.EvenOdd : PathFillType.Winding;
                    canvas.DrawPath(combined, new Paint { Color = clr, Antialias = true });
                    break;
                }
                case LottieGradientFillShape gf:
                    DrawGradientFillShape(ref canvas, anim, layer, byIndex, slice, trim, gf, frame, in canvasXf);
                    break;
                case LottieStrokeShape st:
                {
                    Color clr = EvaluateLottieColor(st.Color, st.Opacity, anim, layer, byIndex, frame);
                    float width = MathF.Max(0f, st.Width.EvaluateScalar(frame, anim, layer, byIndex, 1f));
                    if (width > 0f && clr.A > 0)
                    {
                        var combined = MergeGeometries(slice, trim, anim, layer, byIndex, frame);
                        canvas.DrawPath(combined, new Paint
                        {
                            Color = clr, IsStroke = true, StrokeWidth = width,
                            StrokeCap = st.LineCap, StrokeJoin = st.LineJoin, Antialias = true
                        });
                    }
                    break;
                }
                case LottieGradientStrokeShape gs:
                    DrawGradientStrokeShape(ref canvas, anim, layer, byIndex, slice, trim, gs, frame, in canvasXf);
                    break;
            }
        }
    }

    private static VectorPath MergeGeometries(
        List<VectorPath> geometries,
        LottieTrimShape? trim,
        LottieAnimation anim,
        LottieLayer? layer,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        float frame)
    {
        if (trim is null)
        {
            var plain = new VectorPath();
            foreach (VectorPath g in geometries) plain.AddPath(g);
            return plain;
        }

        float sPct = Math.Clamp(trim.Start.EvaluateScalar(frame, anim, layer, byIndex, 0f) / 100f, 0f, 1f);
        float ePct = Math.Clamp(trim.End.EvaluateScalar(frame, anim, layer, byIndex, 100f) / 100f, 0f, 1f);
        float span = MathF.Abs(ePct - sPct);
        if (span >= 0.999f)
        {
            var full = new VectorPath();
            foreach (VectorPath g in geometries) full.AddPath(g);
            return full;
        }
        if (span <= 0.0001f) return new VectorPath();

        float offPct = (trim.Offset.EvaluateScalar(frame, anim, layer, byIndex, 0f) / 360f) % 1f;
        if (offPct < 0f) offPct += 1f;
        float lo = (Math.Min(sPct, ePct) + offPct) % 1f;
        float hi = (Math.Max(sPct, ePct) + offPct) % 1f;
        var fx = hi >= lo
            ? new TrimPathEffect(lo, hi, inverted: false)
            : new TrimPathEffect(hi, lo, inverted: true);

        if (trim.TrimMode == 2)
        {
            var individual = new VectorPath();
            foreach (VectorPath g in geometries) individual.AddPath(fx.Apply(g));
            return individual;
        }

        var combined = new VectorPath();
        foreach (VectorPath g in geometries) combined.AddPath(g);
        return fx.Apply(combined);
    }

    private static VectorPath BuildPolystar(
        LottiePolystarShape sr, LottieAnimation anim, LottieLayer? layer, IReadOnlyDictionary<int, LottieLayer> byIndex, float frame)
    {
        PointF c = sr.Position.EvaluatePoint(frame, anim, layer, byIndex);
        int pts = Math.Clamp((int)MathF.Round(sr.Points.EvaluateScalar(frame, anim, layer, byIndex, 5f)), 3, 64);
        float or = sr.OuterRadius.EvaluateScalar(frame, anim, layer, byIndex, 50f);
        float ir = sr.InnerRadius.EvaluateScalar(frame, anim, layer, byIndex, 25f);
        float rot = (sr.Rotation.EvaluateScalar(frame, anim, layer, byIndex, 0f) - 90f) * (MathF.PI / 180f);
        bool isStar = sr.StarType == 1;
        int total = isStar ? pts * 2 : pts;

        var poly = new PointF[total];
        for (int i = 0; i < total; i++)
        {
            float ang = rot + ((i * 2f * MathF.PI) / total);
            float rad = isStar && (i % 2 == 1) ? ir : or;
            poly[i] = new PointF(c.X + (MathF.Cos(ang) * rad), c.Y + (MathF.Sin(ang) * rad));
        }
        var vp = new VectorPath();
        vp.AddPolygon(poly, close: true);
        return vp;
    }

    private static VectorPath? BuildBezierVectorPath(LottiePathShape sh, float frame)
    {
        LottieBezierPath? b = sh.StaticPath;
        if (b is null && sh.PathKeyframes.Count > 0)
        {
            List<LottiePathKeyframe> kfs = sh.PathKeyframes;
            if (frame <= kfs[0].Time) b = kfs[0].Path;
            else if (frame >= kfs[^1].Time) b = kfs[^1].Path;
            else
            {
                b = kfs[0].Path;
                for (int i = 0; i < kfs.Count - 1; i++)
                {
                    LottiePathKeyframe k0 = kfs[i];
                    LottiePathKeyframe k1 = kfs[i + 1];
                    if (frame < k0.Time || frame > k1.Time) continue;
                    LottieBezierPath target = k0.EndPath ?? k1.Path;
                    if (k0.Hold || k1.Time <= k0.Time || k0.Path.Vertices.Length != target.Vertices.Length)
                    {
                        b = k0.Path;
                    }
                    else
                    {
                        float t = (frame - k0.Time) / (k1.Time - k0.Time);
                        float u = LottieAnimatedProperty.SolveCubicBezierY(t, k0.OutTangent, k0.InTangent);
                        b = InterpolateBezierPath(k0.Path, target, u);
                    }
                    break;
                }
            }
        }
        if (b is null || b.Vertices.Length == 0) return null;

        var vp = new VectorPath();
        vp.MoveTo(b.Vertices[0]);
        for (int i = 0; i < b.Vertices.Length - 1; i++)
        {
            PointF p0 = b.Vertices[i], p1 = b.Vertices[i + 1];
            PointF c1 = i < b.OutTangents.Length ? new(p0.X + b.OutTangents[i].X, p0.Y + b.OutTangents[i].Y) : p0;
            PointF c2 = (i + 1) < b.InTangents.Length ? new(p1.X + b.InTangents[i + 1].X, p1.Y + b.InTangents[i + 1].Y) : p1;
            vp.CubicTo(c1, c2, p1);
        }
        if (b.Closed && b.Vertices.Length >= 2)
        {
            int last = b.Vertices.Length - 1;
            PointF pLast = b.Vertices[last], p0 = b.Vertices[0];
            PointF c1 = last < b.OutTangents.Length ? new(pLast.X + b.OutTangents[last].X, pLast.Y + b.OutTangents[last].Y) : pLast;
            PointF c2 = 0 < b.InTangents.Length ? new(p0.X + b.InTangents[0].X, p0.Y + b.InTangents[0].Y) : p0;
            vp.CubicTo(c1, c2, p0);
            vp.Close();
        }
        return vp;
    }

    private static LottieBezierPath InterpolateBezierPath(LottieBezierPath a, LottieBezierPath b, float u)
    {
        int n = a.Vertices.Length;
        var v = new PointF[n];
        var ti = new PointF[n];
        var to = new PointF[n];
        for (int i = 0; i < n; i++)
        {
            v[i] = new PointF(a.Vertices[i].X + ((b.Vertices[i].X - a.Vertices[i].X) * u),
                              a.Vertices[i].Y + ((b.Vertices[i].Y - a.Vertices[i].Y) * u));
            PointF ia = i < a.InTangents.Length ? a.InTangents[i] : default;
            PointF ib = i < b.InTangents.Length ? b.InTangents[i] : default;
            ti[i] = new PointF(ia.X + ((ib.X - ia.X) * u), ia.Y + ((ib.Y - ia.Y) * u));
            PointF oa = i < a.OutTangents.Length ? a.OutTangents[i] : default;
            PointF ob = i < b.OutTangents.Length ? b.OutTangents[i] : default;
            to[i] = new PointF(oa.X + ((ob.X - oa.X) * u), oa.Y + ((ob.Y - oa.Y) * u));
        }
        return new LottieBezierPath(v, ti, to, a.Closed);
    }

    private static Transform2D ComputeLayerWorldTransform(
        LottieLayer layer, Dictionary<int, LottieLayer> byIndex, LottieAnimation anim, float frame)
    {
        Transform2D result = EvaluateTransform2D(layer.Transform, anim, layer, byIndex, frame);
        int guard = 0;
        int? parentIdx = layer.ParentIndex;
        while (parentIdx.HasValue && byIndex.TryGetValue(parentIdx.Value, out LottieLayer? parent) && guard++ < 16)
        {
            Transform2D pXf = EvaluateTransform2D(parent.Transform, anim, parent, byIndex, frame);
            result = Transform2D.Multiply(in result, in pXf);
            parentIdx = parent.ParentIndex;
        }
        return result;
    }

    private static Transform2D EvaluateTransform2D(
        LottieTransform tr, LottieAnimation anim, LottieLayer? layer, IReadOnlyDictionary<int, LottieLayer> byIndex, float frame)
    {
        PointF anc = tr.AnchorPoint.EvaluatePoint(frame, anim, layer, byIndex);
        PointF pos = tr.Position.EvaluatePoint(frame, anim, layer, byIndex);
        PointF scl = tr.Scale.EvaluatePoint(frame, anim, layer, byIndex, new PointF(100f, 100f));
        float rot = tr.Rotation.EvaluateScalar(frame, anim, layer, byIndex, 0f);

        Transform2D m = Transform2D.CreateTranslation(-anc.X, -anc.Y);
        m = Transform2D.Multiply(in m, Transform2D.CreateScale(scl.X * 0.01f, scl.Y * 0.01f));
        m = Transform2D.Multiply(in m, Transform2D.CreateRotationDegrees(rot));
        m = Transform2D.Multiply(in m, Transform2D.CreateTranslation(pos.X, pos.Y));
        return m;
    }

    private static Color EvaluateLottieColor(
        LottieAnimatedProperty colProp,
        LottieAnimatedProperty opProp,
        LottieAnimation anim,
        LottieLayer? layer,
        IReadOnlyDictionary<int, LottieLayer> byIndex,
        float frame)
    {
        var colCtx = new LottieExpressionContext(anim, layer, colProp, frame, byIndex);
        float[] rgba = colProp.EvaluateArray(frame, in colCtx);
        float maxC = rgba.Length >= 3 ? MathF.Max(rgba[0], MathF.Max(rgba[1], rgba[2])) : 1f;
        float scale = maxC > 1.001f ? 1f : 255f;
        byte r = rgba.Length > 0 ? (byte)Math.Clamp(MathF.Round(rgba[0] * scale), 0, 255) : (byte)255;
        byte g = rgba.Length > 1 ? (byte)Math.Clamp(MathF.Round(rgba[1] * scale), 0, 255) : (byte)255;
        byte b = rgba.Length > 2 ? (byte)Math.Clamp(MathF.Round(rgba[2] * scale), 0, 255) : (byte)255;
        float op = Math.Clamp(opProp.EvaluateScalar(frame, anim, layer, byIndex, 100f) * 0.01f, 0f, 1f);
        byte a = rgba.Length > 3 ? (byte)Math.Clamp(MathF.Round(rgba[3] * scale * op), 0, 255) : (byte)Math.Clamp(MathF.Round(255f * op), 0, 255);
        return new Color(r, g, b, a);
    }
}

using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

public ref partial struct FrameCanvas
{
    public void DrawPath(VectorPath path, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(paint);
        if (path.IsEmpty) return;

        int pIdx = _buffer.RegisterPath(path);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawPath,
            ResourceIndex = pIdx,
            SecondaryResourceIndex = paintIdx,
            Color = paint.Color,
            Opacity = 1f
        });
    }

    public void DrawRect(RectF rect, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        var path = new VectorPath();
        path.AddRect(rect);
        DrawPath(path, paint);
    }

    public void DrawOval(RectF oval, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        var path = new VectorPath();
        path.AddOval(oval);
        DrawPath(path, paint);
    }

    public void DrawRoundRect(in RoundRect rrect, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        int rIdx = _buffer.RegisterRoundRectPair(rrect);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawRoundRect,
            ResourceIndex = rIdx,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawDRRect(in RoundRect outer, in RoundRect inner, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        int rIdx = _buffer.RegisterRoundRectPair(outer, inner);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawDRRect,
            ResourceIndex = rIdx,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawArc(RectF oval, float startAngleDegrees, float sweepAngleDegrees, bool useCenter, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawArc,
            Bounds = oval,
            ScalarA = startAngleDegrees,
            ScalarB = sweepAngleDegrees,
            FlagA = useCenter,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawPoints(PointMode mode, ReadOnlySpan<PointF> points, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        if (points.IsEmpty) return;
        (int off, int len) = _buffer.AppendPoints(points);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawPoints,
            IntParamA = (int)mode,
            DataOffset = off,
            DataLength = len,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawVertices(
        VertexMode mode,
        ReadOnlySpan<PointF> positions,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<PointF> texCoords,
        ReadOnlySpan<ushort> indices,
        Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        if (positions.Length < 3) return;
        int vIdx = _buffer.RegisterVerticesSlice(mode, positions, colors, texCoords, indices);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawVertices,
            ResourceIndex = vIdx,
            SecondaryResourceIndex = paintIdx,
            FlagB = true,
            Opacity = 1f
        });
    }

    public void DrawPatch(
        ReadOnlySpan<PointF> cubics12,
        ReadOnlySpan<Color> cornerColors4,
        ReadOnlySpan<PointF> texCoords4,
        Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        if (cubics12.Length < 12) throw new ArgumentException("Coons patch requires 12 control points.", nameof(cubics12));
        var payload = new CommandBuffer.PatchPayload(
            cubics12[..12].ToArray(),
            cornerColors4.IsEmpty ? null : cornerColors4.ToArray(),
            texCoords4.IsEmpty ? null : texCoords4.ToArray());
        int idx = _buffer.RegisterPatch(payload);
        int paintIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawPatch,
            ResourceIndex = idx,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawAtlas(RgbaImage atlas, ReadOnlySpan<AtlasSprite> sprites, SamplingOptions? sampling = null, Paint? paint = null)
    {
        ArgumentNullException.ThrowIfNull(atlas);
        if (sprites.IsEmpty) return;
        int idx = _buffer.RegisterAtlas(new CommandBuffer.AtlasPayload(atlas, sprites.ToArray(), sampling ?? SamplingOptions.Bilinear));
        int paintIdx = paint is not null ? _buffer.RegisterPaint(paint) : -1;
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawAtlas,
            ResourceIndex = idx,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawImageNine(RgbaImage image, RectI center, RectF dst, SamplingOptions? sampling = null, Paint? paint = null)
    {
        var lattice = new ImageLattice(
            [center.Left, center.Right],
            [center.Top, center.Bottom]);
        DrawImageLattice(image, lattice, dst, sampling, paint);
    }

    public void DrawImageLattice(RgbaImage image, in ImageLattice lattice, RectF dst, SamplingOptions? sampling = null, Paint? paint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        int idx = _buffer.RegisterLattice(new CommandBuffer.LatticePayload(image, lattice, sampling ?? SamplingOptions.Bilinear));
        int paintIdx = paint is not null ? _buffer.RegisterPaint(paint) : -1;
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawImageLattice,
            Bounds = dst,
            ResourceIndex = idx,
            SecondaryResourceIndex = paintIdx,
            Opacity = 1f
        });
    }

    public void DrawRegion(Region region, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(paint);
        int rIdx = _buffer.RegisterRegion(region);
        int pIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawRegion,
            ResourceIndex = rIdx,
            SecondaryResourceIndex = pIdx,
            Opacity = 1f
        });
    }

    public void DrawImage(RgbaImage image, RectF destRect, RectF? sourceRect, in SamplingOptions sampling, Paint? paint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        int idx = _buffer.RegisterImage(image);
        int sIdx = _buffer.RegisterSampling(in sampling);
        int pIdx = paint is not null ? _buffer.RegisterPaint(paint) : -1;
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawImageSampling,
            Bounds = destRect,
            SecondaryBounds = sourceRect ?? new RectF(0f, 0f, image.Width, image.Height),
            ResourceIndex = idx,
            SecondaryResourceIndex = pIdx,
            IntParamA = sIdx,
            Opacity = 1f
        });
    }

    public void DrawTextBlob(TextBlob blob, PointF origin, Paint paint)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(paint);
        if (blob.IsEmpty) return;
        int bIdx = _buffer.RegisterTextBlob(blob);
        int pIdx = _buffer.RegisterPaint(paint);
        _buffer.AddOp(new DrawOp
        {
            Kind = DrawOpKind.DrawTextBlob,
            Bounds = new RectF(origin.X, origin.Y, blob.Bounds.Width, blob.Bounds.Height),
            ResourceIndex = bIdx,
            SecondaryResourceIndex = pIdx,
            Opacity = 1f
        });
    }

    public void DrawTextOnPath(
        ReadOnlySpan<char> text,
        VectorPath path,
        in TextStyle style,
        float hOffset = 0f,
        float vOffset = 0f,
        FontRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (text.IsEmpty || path.IsEmpty) return;
        VectorPath combined = TextLayoutEngine.BuildTextOnPathVectorPath(text, path, in style, hOffset, vOffset, registry);
        if (combined.IsEmpty) return;
        var paint = new Paint { Color = style.Color, Antialias = true };
        DrawPath(combined, paint);
    }

    public int DrawPicture(RecordedPicture picture, Transform2D? matrix = null, RectF? cullRect = null)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (matrix.HasValue)
        {
            using TransformScope _ = Transform(matrix.Value);
            return picture.Playback(ref this, cullRect);
        }
        return picture.Playback(ref this, cullRect);
    }
}

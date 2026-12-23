namespace Morion.Graphics;

/// <summary>橢圓圓角半徑 (X, Y)。</summary>
public readonly record struct CornerRadius(float Rx, float Ry)
{
    public static CornerRadius Zero => new(0f, 0f);
    public bool IsZero => Rx <= 0f || Ry <= 0f;

    public static CornerRadius Uniform(float radius) =>
        radius <= 0f ? Zero : new(radius, radius);

    public CornerRadius Clamped(float maxRx, float maxRy) =>
        new(Math.Clamp(Rx, 0f, maxRx), Math.Clamp(Ry, 0f, maxRy));
}

/// <summary>支援四角獨立 X/Y 半徑的圓角矩形（對應 Skia <c>SKRoundRect</c>）。</summary>
public readonly record struct RoundRect
{
    public RectF Rect { get; }
    public CornerRadius TopLeft { get; }
    public CornerRadius TopRight { get; }
    public CornerRadius BottomRight { get; }
    public CornerRadius BottomLeft { get; }

    public RoundRect(RectF rect, float radius)
        : this(rect, CornerRadius.Uniform(radius), CornerRadius.Uniform(radius), CornerRadius.Uniform(radius), CornerRadius.Uniform(radius))
    {
    }

    public RoundRect(RectF rect, float rx, float ry)
        : this(rect, new CornerRadius(rx, ry), new CornerRadius(rx, ry), new CornerRadius(rx, ry), new CornerRadius(rx, ry))
    {
    }

    public RoundRect(
        RectF rect,
        CornerRadius topLeft,
        CornerRadius topRight,
        CornerRadius bottomRight,
        CornerRadius bottomLeft)
    {
        Rect = rect;
        if (rect.IsEmpty)
        {
            TopLeft = TopRight = BottomRight = BottomLeft = CornerRadius.Zero;
            return;
        }

        // 依 Skia/CSS 規範等比例縮放超出邊長的相鄰半徑總和
        float tlX = MathF.Max(0f, topLeft.Rx), tlY = MathF.Max(0f, topLeft.Ry);
        float trX = MathF.Max(0f, topRight.Rx), trY = MathF.Max(0f, topRight.Ry);
        float brX = MathF.Max(0f, bottomRight.Rx), brY = MathF.Max(0f, bottomRight.Ry);
        float blX = MathF.Max(0f, bottomLeft.Rx), blY = MathF.Max(0f, bottomLeft.Ry);

        float scale = 1f;
        scale = MinScale(scale, tlX + trX, rect.Width);
        scale = MinScale(scale, blX + brX, rect.Width);
        scale = MinScale(scale, tlY + blY, rect.Height);
        scale = MinScale(scale, trY + brY, rect.Height);

        TopLeft = tlX <= 0f || tlY <= 0f ? CornerRadius.Zero : new(tlX * scale, tlY * scale);
        TopRight = trX <= 0f || trY <= 0f ? CornerRadius.Zero : new(trX * scale, trY * scale);
        BottomRight = brX <= 0f || brY <= 0f ? CornerRadius.Zero : new(brX * scale, brY * scale);
        BottomLeft = blX <= 0f || blY <= 0f ? CornerRadius.Zero : new(blX * scale, blY * scale);
    }

    public bool IsRect => TopLeft.IsZero && TopRight.IsZero && BottomRight.IsZero && BottomLeft.IsZero;

    public RoundRect Deflate(float dx, float dy)
    {
        RectF inner = Rect.Inflate(-dx, -dy);
        if (inner.IsEmpty) return new RoundRect(RectF.Empty, 0f);
        return new RoundRect(
            inner,
            Shrink(TopLeft, dx, dy),
            Shrink(TopRight, dx, dy),
            Shrink(BottomRight, dx, dy),
            Shrink(BottomLeft, dx, dy));
    }

    public bool Contains(PointF pt)
    {
        if (!Rect.Contains(pt)) return false;
        if (IsRect) return true;

        return CheckCorner(pt, Rect.Left + TopLeft.Rx, Rect.Top + TopLeft.Ry, TopLeft, -1f, -1f) &&
               CheckCorner(pt, Rect.Right - TopRight.Rx, Rect.Top + TopRight.Ry, TopRight, 1f, -1f) &&
               CheckCorner(pt, Rect.Right - BottomRight.Rx, Rect.Bottom - BottomRight.Ry, BottomRight, 1f, 1f) &&
               CheckCorner(pt, Rect.Left + BottomLeft.Rx, Rect.Bottom - BottomLeft.Ry, BottomLeft, -1f, 1f);
    }

    private static bool CheckCorner(PointF pt, float cx, float cy, CornerRadius r, float sx, float sy)
    {
        if (r.IsZero) return true;
        float dx = (pt.X - cx) * sx;
        float dy = (pt.Y - cy) * sy;
        if (dx <= 0f || dy <= 0f) return true;
        float nx = dx / r.Rx;
        float ny = dy / r.Ry;
        return (nx * nx) + (ny * ny) <= 1.0001f;
    }

    private static CornerRadius Shrink(CornerRadius r, float dx, float dy) =>
        r.IsZero ? CornerRadius.Zero : new(MathF.Max(0f, r.Rx - dx), MathF.Max(0f, r.Ry - dy));

    private static float MinScale(float cur, float sum, float limit) =>
        sum > limit && sum > 1e-6f ? MathF.Min(cur, limit / sum) : cur;
}

namespace Morion.Graphics.Vectors;

/// <summary>
/// 二維矩陣平鋪幾何圖章路徑效果（對應 Skia <c>SKPathEffect.Create2DPath</c>），
/// 於來源路徑包圍盒內依照晶格矩陣平鋪印章路徑並裁切／篩選落點。
/// </summary>
public sealed class Path2DPathEffect : PathEffect
{
    public Transform2D Matrix { get; }
    public VectorPath StampPath { get; }

    public Path2DPathEffect(in Transform2D matrix, VectorPath stampPath)
    {
        ArgumentNullException.ThrowIfNull(stampPath);
        Matrix = matrix;
        StampPath = stampPath.Clone();
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dst = new VectorPath { FillType = PathFillType.Winding };
        if (source.IsEmpty || StampPath.IsEmpty) return dst;
        if (!Matrix.TryInvert(out Transform2D inv)) return dst;

        RectF stampBounds = StampPath.ComputeTightBounds(tolerance);
        if (stampBounds.IsEmpty) return dst;

        RectF srcBounds = source.ComputeTightBounds(tolerance);
        RectF latBounds = inv.MapRect(srcBounds);
        int i0 = (int)MathF.Floor(latBounds.Left - stampBounds.Right) - 1;
        int i1 = (int)MathF.Ceiling(latBounds.Right - stampBounds.Left) + 1;
        int j0 = (int)MathF.Floor(latBounds.Top - stampBounds.Bottom) - 1;
        int j1 = (int)MathF.Ceiling(latBounds.Bottom - stampBounds.Top) + 1;
        if ((i1 - i0 + 1L) * (j1 - j0 + 1L) > 16384L) return dst;

        var tiles = new List<VectorPath>();
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                Transform2D xf = Transform2D.Multiply(Transform2D.CreateTranslation(i, j), Matrix);
                RectF cellBounds = xf.MapRect(stampBounds);
                if (cellBounds.Right < srcBounds.Left || cellBounds.Left > srcBounds.Right ||
                    cellBounds.Bottom < srcBounds.Top || cellBounds.Top > srcBounds.Bottom)
                {
                    continue;
                }
                tiles.Add(StampPath.Transformed(in xf));
            }
        }
        if (tiles.Count == 0) return dst;

        if (tiles.Count <= 32)
        {
            var rawTile = new VectorPath { FillType = PathFillType.Winding };
            foreach (VectorPath tile in tiles)
                rawTile.AddPath(tile);
            return PathOps.Op(rawTile, source, PathOp.Intersect, tolerance);
        }

        // 大量重疊圖章時逐塊與來源路徑求交，避免單次 PathOps.Op 因 O(K^2) 線段兩兩相交而退化卡死。
        foreach (VectorPath tile in tiles)
        {
            VectorPath clipped = PathOps.Op(tile, source, PathOp.Intersect, tolerance);
            if (!clipped.IsEmpty)
                dst.AddPath(clipped);
        }
        return dst;
    }
}

/// <summary>
/// 二維平鋪平行線路徑效果（對應 Skia <c>SKPathEffect.Create2DLine</c>），
/// 依矩陣間距與方向生成固定線寬條紋並與來源路徑交集。
/// </summary>
public sealed class Line2DPathEffect : PathEffect
{
    public float Width { get; }
    public Transform2D Matrix { get; }

    public Line2DPathEffect(float width, in Transform2D matrix)
    {
        Width = MathF.Max(0.1f, width);
        Matrix = matrix;
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dst = new VectorPath { FillType = PathFillType.Winding };
        if (source.IsEmpty || Width <= 0f) return dst;
        if (!Matrix.TryInvert(out Transform2D inv)) return dst;

        RectF srcBounds = source.ComputeTightBounds(tolerance);
        RectF latBounds = inv.MapRect(srcBounds);
        int j0 = (int)MathF.Floor(latBounds.Top) - 1;
        int j1 = (int)MathF.Ceiling(latBounds.Bottom) + 1;
        if (j1 - j0 > 2048) return dst;

        float xMin = latBounds.Left - 2f;
        float xMax = latBounds.Right + 2f;
        float det = MathF.Abs((Matrix.M11 * Matrix.M22) - (Matrix.M12 * Matrix.M21));
        float xLen = MathF.Sqrt((Matrix.M11 * Matrix.M11) + (Matrix.M12 * Matrix.M12));
        float perpScale = xLen > 1e-6f ? det / xLen : 1e-3f;
        float halfH = Width * 0.5f / MathF.Max(1e-3f, perpScale);

        var stripes = new VectorPath { FillType = PathFillType.Winding };
        for (int j = j0; j <= j1; j++)
        {
            var bar = new VectorPath();
            bar.AddRect(new RectF(xMin, j - halfH, xMax - xMin, halfH * 2f));
            stripes.AddPath(bar.Transformed(Matrix));
        }
        return stripes.IsEmpty ? dst : PathOps.Op(stripes, source, PathOp.Intersect, tolerance);
    }
}

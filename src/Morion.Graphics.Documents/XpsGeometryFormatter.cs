using System.Globalization;
using System.Text;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Documents;

/// <summary>將 Morion 向量幾何型別序列化為 OpenXPS Path Mini-Language 與筆刷／屬性字串。</summary>
internal static class XpsGeometryFormatter
{
    private const float InvSqrt2 = 0.70710678f; [ThreadStatic] private static VectorPath? t_scratchPath; public static void AppendColor(StringBuilder sb, Color c) { const string H = "0123456789ABCDEF"; Span<char> b=['#',H[c.A>>4],H[c.A&15],H[c.R>>4],H[c.R&15],H[c.G>>4],H[c.G&15],H[c.B>>4],H[c.B&15]]; sb.Append(b); } public static void AppendRect(StringBuilder sb, RectF r) { if (!r.IsEmpty) sb.Append(CultureInfo.InvariantCulture, $"M{r.Left:0.###},{r.Top:0.###} L{r.Right:0.###},{r.Top:0.###} L{r.Right:0.###},{r.Bottom:0.###} L{r.Left:0.###},{r.Bottom:0.###} Z"); } public static void AppendRoundRect(StringBuilder sb, in RoundRect rr) { if (rr.Rect.IsEmpty) return; if (rr.IsRect) { AppendRect(sb, rr.Rect); return; } var p = t_scratchPath ??= new(); p.Reset(); p.AddRoundRect(in rr); AppendPathCommands(sb, p); } public static void AppendVectorPath(StringBuilder sb, VectorPath path) { if (path.IsEmpty) return; sb.Append(path.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd ? "F0 " : "F1 "); AppendPathCommands(sb, path); }

    public static string FormatVectorPath(VectorPath path, bool includeFillRule = true)
    {
        if (path.IsEmpty) return string.Empty;

        var sb = new StringBuilder(path.VerbCount * 18 + 4);
        if (includeFillRule)
        {
            bool evenOdd = path.FillType is PathFillType.EvenOdd or PathFillType.InverseEvenOdd;
            sb.Append(evenOdd ? "F0 " : "F1 ");
        }

        AppendPathCommands(sb, path);
        return sb.ToString();
    }

    public static string FormatRect(RectF rect)
    {
        if (rect.IsEmpty) return string.Empty;
        return string.Create(CultureInfo.InvariantCulture,
            $"M{rect.Left:0.###},{rect.Top:0.###} L{rect.Right:0.###},{rect.Top:0.###} L{rect.Right:0.###},{rect.Bottom:0.###} L{rect.Left:0.###},{rect.Bottom:0.###} Z");
    }

    public static string FormatRoundRect(in RoundRect rrect)
    {
        if (rrect.Rect.IsEmpty) return string.Empty;
        if (rrect.IsRect) return FormatRect(rrect.Rect);

        var path = t_scratchPath ??= new(); path.Reset();
        path.AddRoundRect(in rrect);
        return FormatVectorPath(path, includeFillRule: false);
    }

    public static string FormatDRRect(in RoundRect outer, in RoundRect inner)
    {
        if (outer.Rect.IsEmpty) return string.Empty;
        if (inner.Rect.IsEmpty) return FormatRoundRect(in outer);

        var sb = new StringBuilder(256);
        sb.Append("F0 ");
        var outerPath = new VectorPath();
        outerPath.AddRoundRect(in outer);
        AppendPathCommands(sb, outerPath);

        sb.Append(' ');
        var innerPath = new VectorPath();
        innerPath.AddRoundRect(in inner);
        AppendPathCommands(sb, innerPath);
        return sb.ToString();
    }

    public static string FormatEllipse(RectF bounds)
    {
        if (bounds.IsEmpty) return string.Empty;
        var path = t_scratchPath ??= new(); path.Reset();
        path.AddOval(bounds);
        return FormatVectorPath(path, includeFillRule: false);
    }

    public static string FormatArc(RectF oval, float startAngleDegrees, float sweepAngleDegrees, bool useCenter)
    {
        if (oval.IsEmpty || MathF.Abs(sweepAngleDegrees) < 1e-4f) return string.Empty;
        var path = t_scratchPath ??= new(); path.Reset();
        path.AddArc(oval, startAngleDegrees, sweepAngleDegrees, useCenter);
        return FormatVectorPath(path, includeFillRule: false);
    }

    public static string FormatLine(PointF a, PointF b) =>
        string.Create(CultureInfo.InvariantCulture, $"M{a.X:0.###},{a.Y:0.###} L{b.X:0.###},{b.Y:0.###}");

    public static string FormatPolygon(ReadOnlySpan<PointF> points, bool close)
    {
        if (points.IsEmpty) return string.Empty;
        var sb = new StringBuilder(points.Length * 14 + 2);
        sb.Append(CultureInfo.InvariantCulture, $"M{points[0].X:0.###},{points[0].Y:0.###}");
        for (int i = 1; i < points.Length; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $" L{points[i].X:0.###},{points[i].Y:0.###}");
        }
        if (close) sb.Append(" Z");
        return sb.ToString();
    }

    public static string FormatRegion(Region region)
    {
        if (region.IsEmpty) return string.Empty;
        var sb = new StringBuilder(region.Rects.Count * 40 + 4);
        sb.Append("F1");
        foreach (RectI rect in region.Rects)
        {
            if (rect.IsEmpty) continue;
            sb.Append(CultureInfo.InvariantCulture,
                $" M{rect.Left},{rect.Top} L{rect.Right},{rect.Top} L{rect.Right},{rect.Bottom} L{rect.Left},{rect.Bottom} Z");
        }
        return sb.ToString();
    }

    public static string FormatQrCode(QrCodeMatrix matrix, RectF bounds, int quietZoneModules)
    {
        if (matrix.Size <= 0 || bounds.IsEmpty) return string.Empty;
        int totalModules = matrix.Size + (quietZoneModules * 2);
        float modW = bounds.Width / totalModules;
        float modH = bounds.Height / totalModules;
        var sb = new StringBuilder(matrix.Size * 32 + 4);
        sb.Append("F1");

        for (int row = 0; row < matrix.Size; row++)
        {
            float y0 = bounds.Top + ((row + quietZoneModules) * modH);
            float y1 = y0 + modH;
            int col = 0;
            while (col < matrix.Size)
            {
                if (!matrix.GetModule(row, col))
                {
                    col++;
                    continue;
                }
                int runStart = col;
                while (col < matrix.Size && matrix.GetModule(row, col)) col++;
                float x0 = bounds.Left + ((runStart + quietZoneModules) * modW);
                float x1 = bounds.Left + ((col + quietZoneModules) * modW);
                sb.Append(CultureInfo.InvariantCulture,
                    $" M{x0:0.###},{y0:0.###} L{x1:0.###},{y0:0.###} L{x1:0.###},{y1:0.###} L{x0:0.###},{y1:0.###} Z");
            }
        }
        return sb.ToString();
    }

    public static string FormatClipGeometry(string geometryData, float pageWidth, float pageHeight, ClipOperation op, Transform2D? activeTransform = null)
    {
        if (string.IsNullOrEmpty(geometryData)) return string.Empty;
        if (op != ClipOperation.Difference) return geometryData;

        ReadOnlySpan<char> stripped = geometryData.AsSpan().TrimStart();
        if (stripped.StartsWith("F0 ") || stripped.StartsWith("F1 "))
            stripped = stripped[3..];

        if (activeTransform is Transform2D xf && !xf.IsIdentity && xf.TryInvert(out Transform2D inv))
        {
            PointF p0 = inv.TransformPoint(new PointF(0f, 0f));
            PointF p1 = inv.TransformPoint(new PointF(pageWidth, 0f));
            PointF p2 = inv.TransformPoint(new PointF(pageWidth, pageHeight));
            PointF p3 = inv.TransformPoint(new PointF(0f, pageHeight));
            return string.Create(CultureInfo.InvariantCulture,
                $"F0 M{p0.X:0.###},{p0.Y:0.###} L{p1.X:0.###},{p1.Y:0.###} L{p2.X:0.###},{p2.Y:0.###} L{p3.X:0.###},{p3.Y:0.###} Z {stripped}");
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"F0 M0,0 L{pageWidth:0.###},0 L{pageWidth:0.###},{pageHeight:0.###} L0,{pageHeight:0.###} Z {stripped}");
    }

    public static string FormatMatrix(in Transform2D t) =>
        string.Create(CultureInfo.InvariantCulture, $"{t.M11:0.####},{t.M12:0.####},{t.M21:0.####},{t.M22:0.####},{t.Tx:0.###},{t.Ty:0.###}");

    public static string FormatColor(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    public static string FormatLineCap(StrokeCap cap) => cap switch
    {
        StrokeCap.Round => "Round",
        StrokeCap.Square => "Square",
        _ => "Flat"
    };

    public static string FormatLineJoin(StrokeJoin join) => join switch
    {
        StrokeJoin.Round => "Round",
        StrokeJoin.Bevel => "Bevel",
        _ => "Miter"
    };

    public static string FormatSpreadMethod(TileMode tileMode) => tileMode switch
    {
        TileMode.Repeat => "Repeat",
        TileMode.Mirror => "Reflect",
        _ => "Pad"
    };

    public static string? FormatDashArray(ReadOnlySpan<float> intervals, float strokeWidth)
    {
        if (intervals.IsEmpty) return null;
        float denom = MathF.Max(0.01f, strokeWidth);
        var sb = new StringBuilder(intervals.Length * 8);
        for (int i = 0; i < intervals.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append((MathF.Max(0f, intervals[i]) / denom).ToString("0.###", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public static string? FormatSimpleDashArray(bool isDashed, float dashLength, float gapLength, float strokeWidth)
    {
        if (!isDashed) return null;
        Span<float> intervals = [MathF.Max(0.1f, dashLength), MathF.Max(0.1f, gapLength)];
        return FormatDashArray(intervals, strokeWidth);
    }

    public static (PointF Start, PointF End) GetLinearGradientEndpoints(RectF bounds, float angleDegrees)
    {
        double rad = angleDegrees * (Math.PI / 180.0);
        double cx = bounds.MidX;
        double cy = bounds.MidY;
        double halfLen = Math.Max(0.5, (Math.Abs(bounds.Width * Math.Cos(rad)) + Math.Abs(bounds.Height * Math.Sin(rad))) * 0.5);
        double dx = Math.Cos(rad) * halfLen;
        double dy = Math.Sin(rad) * halfLen;
        return (new PointF((float)(cx - dx), (float)(cy - dy)), new PointF((float)(cx + dx), (float)(cy + dy)));
    }

    public static (PointF Center, float Radius) GetRadialGradientGeometry(RectF bounds, PointF centerNormalized, float radiusNormalized)
    {
        float cx = bounds.X + (bounds.Width * centerNormalized.X);
        float cy = bounds.Y + (bounds.Height * centerNormalized.Y);
        float r = MathF.Max(0.5f, MathF.Max(bounds.Width, bounds.Height) * radiusNormalized);
        return (new PointF(cx, cy), r);
    }

    private static void AppendPathCommands(StringBuilder sb, VectorPath path)
    {
        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        ReadOnlySpan<PointF> pts = path.PointsSpan;
        ReadOnlySpan<float> conicWeights = path.ConicWeightsSpan;

        int ptIdx = 0;
        int conicIdx = 0;
        PointF cur = default;
        PointF contourStart = default;

        for (int v = 0; v < verbs.Length; v++)
        {
            if (v > 0) sb.Append(' ');
            switch (verbs[v])
            {
                case PathVerb.MoveTo:
                    cur = pts[ptIdx++];
                    contourStart = cur;
                    sb.Append(CultureInfo.InvariantCulture, $"M{cur.X:0.###},{cur.Y:0.###}");
                    break;

                case PathVerb.LineTo:
                    cur = pts[ptIdx++];
                    sb.Append(CultureInfo.InvariantCulture, $"L{cur.X:0.###},{cur.Y:0.###}");
                    break;

                case PathVerb.QuadTo:
                {
                    PointF ctrl = pts[ptIdx++];
                    PointF end = pts[ptIdx++];
                    sb.Append(CultureInfo.InvariantCulture, $"Q{ctrl.X:0.###},{ctrl.Y:0.###} {end.X:0.###},{end.Y:0.###}");
                    cur = end;
                    break;
                }

                case PathVerb.ConicTo:
                {
                    PointF ctrl = pts[ptIdx++];
                    PointF end = pts[ptIdx++];
                    float w = conicIdx < conicWeights.Length ? conicWeights[conicIdx++] : InvSqrt2;
                    float k = (4f * w) / (3f * (1f + w));
                    PointF c1 = new(cur.X + ((ctrl.X - cur.X) * k), cur.Y + ((ctrl.Y - cur.Y) * k));
                    PointF c2 = new(end.X + ((ctrl.X - end.X) * k), end.Y + ((ctrl.Y - end.Y) * k));
                    sb.Append(CultureInfo.InvariantCulture,
                        $"C{c1.X:0.###},{c1.Y:0.###} {c2.X:0.###},{c2.Y:0.###} {end.X:0.###},{end.Y:0.###}");
                    cur = end;
                    break;
                }

                case PathVerb.CubicTo:
                {
                    PointF c1 = pts[ptIdx++];
                    PointF c2 = pts[ptIdx++];
                    PointF end = pts[ptIdx++];
                    sb.Append(CultureInfo.InvariantCulture,
                        $"C{c1.X:0.###},{c1.Y:0.###} {c2.X:0.###},{c2.Y:0.###} {end.X:0.###},{end.Y:0.###}");
                    cur = end;
                    break;
                }

                case PathVerb.Close:
                    sb.Append('Z');
                    cur = contourStart;
                    break;
            }
        }
    }
}

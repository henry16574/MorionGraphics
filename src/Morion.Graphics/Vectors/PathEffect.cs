namespace Morion.Graphics.Vectors;

public enum Path1DStyle : byte
{
    Translate = 0,
    Rotate = 1,
    Morph = 2
}

/// <summary>幾何路徑特效基底（對標 <c>SKPathEffect</c>），支援虛線、圓角化、離散抖動、裁剪、1D 印章與複合效果。</summary>
public abstract class PathEffect
{
    public abstract VectorPath Apply(VectorPath source, float tolerance = 0.25f);

    public static DashPathEffect CreateDash(float[] intervals, float phase = 0f) => new(intervals, phase);
    public static CornerPathEffect CreateCorner(float radius) => new(radius);
    public static DiscretePathEffect CreateDiscrete(float segLength, float deviation, uint seed = 0) => new(segLength, deviation, seed);
    public static TrimPathEffect CreateTrim(float start, float stop, bool inverted = false) => new(start, stop, inverted);
    public static Path1DPathEffect CreatePath1D(VectorPath stamp, float advance, float phase, Path1DStyle style) => new(stamp, advance, phase, style);
    public static Path2DPathEffect Create2DPath(in Transform2D matrix, VectorPath path) => new(in matrix, path);
    public static Line2DPathEffect Create2DLine(float width, in Transform2D matrix) => new(width, in matrix);
    public static ComposePathEffect CreateCompose(PathEffect outer, PathEffect inner) => new(outer, inner);
    public static SumPathEffect CreateSum(PathEffect first, PathEffect second) => new(first, second);
}

public sealed class DashPathEffect : PathEffect
{
    public float[] Intervals { get; }
    public float Phase { get; }

    public DashPathEffect(float[] intervals, float phase = 0f)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        if (intervals.Length < 2 || (intervals.Length & 1) != 0)
            throw new ArgumentException("Dash intervals must have an even length >= 2.", nameof(intervals));
        Intervals = (float[])intervals.Clone();
        Phase = phase;
    }

    [ThreadStatic]
    private static List<PointF>? t_dashFlatPts;
    [ThreadStatic]
    private static List<(int Start, int Count, bool IsClosed)>? t_dashFlatContours;

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dst = new VectorPath { FillType = source.FillType };
        ApplyInto(source, dst, tolerance);
        return dst;
    }

    internal void ApplyInto(VectorPath source, VectorPath dst, float tolerance = 0.25f) => ApplyDashSpanInto(Intervals, Phase, source, dst, tolerance);

    internal static void ApplyDashSpanInto(ReadOnlySpan<float> Intervals, float Phase, VectorPath source, VectorPath dst, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        dst.Reset();
        dst.FillType = source.FillType;

        float totalPattern = 0f;
        for (int i = 0; i < Intervals.Length; i++) totalPattern += MathF.Max(0.1f, Intervals[i]);
        if (totalPattern <= 1e-4f)
        {
            dst.CopyFrom(source);
            return;
        }

        float startPhase = ((Phase % totalPattern) + totalPattern) % totalPattern;
        List<PointF> flatPts = t_dashFlatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> flatContours = t_dashFlatContours ??= new List<(int, int, bool)>(8);
        source.FlattenInto(tolerance, flatPts, flatContours);

        for (int c = 0; c < flatContours.Count; c++)
        {
            (int start, int count, _) = flatContours[c];
            if (count < 2) continue;

            float totalLen = 0f;
            for (int i = 1; i < count; i++)
            {
                PointF a = flatPts[start + i - 1], b = flatPts[start + i];
                float dx = b.X - a.X, dy = b.Y - a.Y;
                totalLen += MathF.Sqrt((dx * dx) + (dy * dy));
            }
            if (totalLen <= 1e-4f) continue;

            float patPos = startPhase;
            int segIdx = 0;
            while (patPos >= MathF.Max(0.1f, Intervals[segIdx]))
            {
                patPos -= MathF.Max(0.1f, Intervals[segIdx]);
                segIdx = (segIdx + 1) % Intervals.Length;
            }

            bool isOn = (segIdx & 1) == 0;
            float rem = MathF.Max(0.1f, Intervals[segIdx]) - patPos;
            bool emittedMove = false;

            for (int i = 1; i < count; i++)
            {
                PointF a = flatPts[start + i - 1];
                PointF b = flatPts[start + i];
                float dx = b.X - a.X;
                float dy = b.Y - a.Y;
                float segLen = MathF.Sqrt((dx * dx) + (dy * dy));
                if (segLen <= 1e-6f) continue;

                float invLen = 1f / segLen;
                float s = 0f;
                while (s < segLen - 1e-5f)
                {
                    float avail = segLen - s;
                    float take = MathF.Min(rem, avail);
                    if (isOn && take > 1e-5f)
                    {
                        if (!emittedMove)
                        {
                            float t0 = s * invLen;
                            dst.MoveTo(a.X + (dx * t0), a.Y + (dy * t0));
                            emittedMove = true;
                        }
                        float t1 = MathF.Min(1f, (s + take) * invLen);
                        dst.LineTo(a.X + (dx * t1), a.Y + (dy * t1));
                    }

                    s += take;
                    rem -= take;
                    if (rem <= 1e-5f)
                    {
                        segIdx = (segIdx + 1) % Intervals.Length;
                        isOn = (segIdx & 1) == 0;
                        rem = MathF.Max(0.1f, Intervals[segIdx]);
                        emittedMove = false;
                    }
                }
            }
        }
    }
}

public sealed class CornerPathEffect : PathEffect
{
    public float Radius { get; }
    public CornerPathEffect(float radius) => Radius = MathF.Max(0f, radius);

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Radius <= 1e-4f) return source.Clone();

        var dst = new VectorPath { FillType = source.FillType };
        List<VectorPath.FlattenedContour> contours = source.Flatten(tolerance);
        for (int c = 0; c < contours.Count; c++)
        {
            IReadOnlyList<PointF> pts = contours[c].Points;
            bool closed = contours[c].IsClosed;
            int n = pts.Count;
            if (closed && n > 1 && DistSq(pts[0], pts[^1]) < 1e-6f) n--;
            if (n < 3)
            {
                dst.AddPolygon(pts is PointF[] arr ? arr : [.. pts], closed);
                continue;
            }

            if (closed)
            {
                for (int i = 0; i < n; i++)
                {
                    PointF prev = pts[(i - 1 + n) % n];
                    PointF curr = pts[i];
                    PointF next = pts[(i + 1) % n];
                    (PointF enter, PointF exit) = CornerAnchors(prev, curr, next, Radius);
                    if (i == 0) dst.MoveTo(enter);
                    else dst.LineTo(enter);
                    dst.QuadTo(curr, exit);
                }
                dst.Close();
            }
            else
            {
                dst.MoveTo(pts[0]);
                for (int i = 1; i < n - 1; i++)
                {
                    (PointF enter, PointF exit) = CornerAnchors(pts[i - 1], pts[i], pts[i + 1], Radius);
                    dst.LineTo(enter);
                    dst.QuadTo(pts[i], exit);
                }
                dst.LineTo(pts[n - 1]);
            }
        }
        return dst;
    }

    private static (PointF Enter, PointF Exit) CornerAnchors(PointF prev, PointF curr, PointF next, float r)
    {
        float d1 = MathF.Sqrt(DistSq(prev, curr));
        float d2 = MathF.Sqrt(DistSq(curr, next));
        float r1 = MathF.Min(r, d1 * 0.45f);
        float r2 = MathF.Min(r, d2 * 0.45f);
        PointF enter = d1 > 1e-5f
            ? new PointF(curr.X + ((prev.X - curr.X) * r1 / d1), curr.Y + ((prev.Y - curr.Y) * r1 / d1))
            : curr;
        PointF exit = d2 > 1e-5f
            ? new PointF(curr.X + ((next.X - curr.X) * r2 / d2), curr.Y + ((next.Y - curr.Y) * r2 / d2))
            : curr;
        return (enter, exit);
    }

    private static float DistSq(PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        return (dx * dx) + (dy * dy);
    }
}

public sealed class DiscretePathEffect : PathEffect
{
    public float SegmentLength { get; }
    public float Deviation { get; }
    public uint Seed { get; }

    public DiscretePathEffect(float segLength, float deviation, uint seed = 0)
    {
        SegmentLength = MathF.Max(1f, segLength);
        Deviation = deviation;
        Seed = seed;
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dst = new VectorPath { FillType = source.FillType };
        var pm = new PathMeasure(source, forceClosed: false, tolerance);
        uint state = Seed == 0 ? 0x12345678u : Seed;

        while (pm.HasContour)
        {
            float len = pm.Length;
            if (len > 1e-4f)
            {
                int steps = Math.Max(1, (int)MathF.Ceiling(len / SegmentLength));
                for (int i = 0; i <= steps; i++)
                {
                    float d = (len * i) / steps;
                    if (!pm.GetPositionAndTangent(d, out PointF p, out PointF t)) continue;
                    PointF n = new(-t.Y, t.X);
                    float jitter = (i == 0 || i == steps) && !pm.IsClosed ? 0f : (NextSignedFloat(ref state) * Deviation);
                    PointF displaced = new(p.X + (n.X * jitter), p.Y + (n.Y * jitter));
                    if (i == 0) dst.MoveTo(displaced);
                    else dst.LineTo(displaced);
                }
                if (pm.IsClosed) dst.Close();
            }
            if (!pm.NextContour()) break;
        }
        return dst;
    }

    private static float NextSignedFloat(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return ((state & 0xFFFFu) / 32767.5f) - 1f;
    }
}

public sealed class TrimPathEffect : PathEffect
{
    public float Start { get; }
    public float Stop { get; }
    public bool Inverted { get; }

    public TrimPathEffect(float start, float stop, bool inverted = false)
    {
        Start = Math.Clamp(start, 0f, 1f);
        Stop = Math.Clamp(stop, 0f, 1f);
        Inverted = inverted;
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dst = new VectorPath { FillType = source.FillType };
        float lo = MathF.Min(Start, Stop);
        float hi = MathF.Max(Start, Stop);
        var pm = new PathMeasure(source, forceClosed: false, tolerance);

        while (pm.HasContour)
        {
            float len = pm.Length;
            if (len > 1e-4f)
            {
                if (!Inverted)
                {
                    if (hi > lo) pm.GetSegment(len * lo, len * hi, dst, startWithMoveTo: true);
                }
                else
                {
                    if (lo > 0f) pm.GetSegment(0f, len * lo, dst, startWithMoveTo: true);
                    if (hi < 1f) pm.GetSegment(len * hi, len, dst, startWithMoveTo: true);
                }
            }
            if (!pm.NextContour()) break;
        }
        return dst;
    }
}

public sealed class Path1DPathEffect : PathEffect
{
    public VectorPath Stamp { get; }
    public float Advance { get; }
    public float Phase { get; }
    public Path1DStyle Style { get; }

    public Path1DPathEffect(VectorPath stamp, float advance, float phase, Path1DStyle style)
    {
        Stamp = stamp ?? throw new ArgumentNullException(nameof(stamp));
        Advance = MathF.Max(1f, advance);
        Phase = phase;
        Style = style;
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dst = new VectorPath { FillType = Stamp.FillType };
        var pm = new PathMeasure(source, forceClosed: false, tolerance);
        float startOffset = ((Phase % Advance) + Advance) % Advance;

        List<VectorPath.FlattenedContour>? morphStamp = Style == Path1DStyle.Morph ? Stamp.Flatten(tolerance) : null;

        while (pm.HasContour)
        {
            float len = pm.Length;
            for (float d = startOffset; d <= len; d += Advance)
            {
                if (morphStamp is not null)
                {
                    AppendMorphedStamp(dst, morphStamp, pm, d, len);
                }
                else
                {
                    if (!pm.GetPositionAndTangent(d, out PointF pos, out PointF tan)) continue;
                    Transform2D xf = Style == Path1DStyle.Translate
                        ? Transform2D.CreateTranslation(pos.X, pos.Y)
                        : new Transform2D(tan.X, tan.Y, -tan.Y, tan.X, pos.X, pos.Y);
                    dst.AddPath(Stamp, xf);
                }
            }
            if (!pm.NextContour()) break;
        }
        return dst;
    }

    private static void AppendMorphedStamp(
        VectorPath dst,
        List<VectorPath.FlattenedContour> stampContours,
        PathMeasure pm,
        float offset,
        float contourLen)
    {
        for (int c = 0; c < stampContours.Count; c++)
        {
            IReadOnlyList<PointF> pts = stampContours[c].Points;
            if (pts.Count == 0) continue;
            for (int i = 0; i < pts.Count; i++)
            {
                PointF p = pts[i];
                float s = offset + p.X;
                float clampedS = Math.Clamp(s, 0f, contourLen);
                if (!pm.GetPositionAndTangent(clampedS, out PointF pos, out PointF tan)) continue;
                float extra = s - clampedS;
                float mx = pos.X + (tan.X * extra) - (tan.Y * p.Y);
                float my = pos.Y + (tan.Y * extra) + (tan.X * p.Y);
                if (i == 0) dst.MoveTo(mx, my);
                else dst.LineTo(mx, my);
            }
            if (stampContours[c].IsClosed) dst.Close();
        }
    }
}

public sealed class ComposePathEffect : PathEffect
{
    public PathEffect Outer { get; }
    public PathEffect Inner { get; }

    public ComposePathEffect(PathEffect outer, PathEffect inner)
    {
        Outer = outer ?? throw new ArgumentNullException(nameof(outer));
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f) =>
        Outer.Apply(Inner.Apply(source, tolerance), tolerance);
}

public sealed class SumPathEffect : PathEffect
{
    public PathEffect First { get; }
    public PathEffect Second { get; }

    public SumPathEffect(PathEffect first, PathEffect second)
    {
        First = first ?? throw new ArgumentNullException(nameof(first));
        Second = second ?? throw new ArgumentNullException(nameof(second));
    }

    public override VectorPath Apply(VectorPath source, float tolerance = 0.25f)
    {
        VectorPath p1 = First.Apply(source, tolerance);
        VectorPath p2 = Second.Apply(source, tolerance);
        p1.AddPath(p2);
        return p1;
    }
}

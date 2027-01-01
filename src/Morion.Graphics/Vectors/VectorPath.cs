using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Morion.Graphics.Vectors;

public enum PathFillType : byte
{
    Winding = 0,
    EvenOdd = 1,
    InverseWinding = 2,
    InverseEvenOdd = 3
}

public enum PathVerb : byte
{
    MoveTo = 0,
    LineTo = 1,
    QuadTo = 2,
    ConicTo = 3,
    CubicTo = 4,
    Close = 5
}

/// <summary>保留型向量路徑（對標 Skia <c>SKPath</c>），支援直線、二次/三次貝茲、有理圓錐曲線、橢圓弧與自適應扁平化。</summary>
public sealed partial class VectorPath
{
    internal static readonly VectorPath EmptySingleton = new();
    private static long s_nextContentId;

    private readonly long _selfId = Interlocked.Increment(ref s_nextContentId);
    private int _selfVersion = 1;
    private long _contentId;
    private int _contentVersion;
    private PathFillType _fillType = PathFillType.Winding;
    private PathVerb[] _verbs;
    private int _verbCount;
    private PointF[] _points;
    private int _pointCount;
    private float[] _conicWeights;
    private int _conicWeightCount;
    private PointF _lastMoveTo;
    private bool _hasCurrentPoint;

    public VectorPath()
    {
        _contentId = _selfId;
        _contentVersion = 1;
        _verbs = [];
        _points = [];
        _conicWeights = [];
    }

    internal VectorPath(int verbCapacity, int pointCapacity, PathFillType fillType = PathFillType.Winding)
    {
        _contentId = _selfId;
        _contentVersion = 1;
        _verbs = verbCapacity > 0 ? new PathVerb[verbCapacity] : [];
        _points = pointCapacity > 0 ? new PointF[pointCapacity] : [];
        _conicWeights = [];
        _fillType = fillType;
    }

    internal VectorPath(PathVerb[] verbs, PointF[] points, PathFillType fillType)
    {
        _contentId = _selfId;
        _contentVersion = 1;
        _verbs = verbs;
        _verbCount = verbs.Length;
        _points = points;
        _pointCount = points.Length;
        _conicWeights = [];
        _conicWeightCount = 0;
        _fillType = fillType;
    }

    public PathFillType FillType
    {
        get => _fillType;
        set
        {
            if (_fillType != value)
            {
                _fillType = value;
                MarkMutated();
            }
        }
    }

    internal long ContentId => _contentId;
    internal int ContentVersion => _contentVersion;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkMutated()
    {
        _selfVersion++;
        _contentId = _selfId;
        _contentVersion = _selfVersion;
    }
    public int VerbCount => _verbCount;
    public int PointCount => _pointCount;
    public bool IsEmpty => _verbCount == 0;
    public IReadOnlyList<PathVerb> Verbs => _verbCount == 0 ? [] : (_verbCount == _verbs.Length ? _verbs : new ArraySegment<PathVerb>(_verbs, 0, _verbCount));
    public IReadOnlyList<PointF> Points => _pointCount == 0 ? [] : (_pointCount == _points.Length ? _points : new ArraySegment<PointF>(_points, 0, _pointCount));
    public IReadOnlyList<float> ConicWeights => _conicWeightCount == 0 ? [] : (_conicWeightCount == _conicWeights.Length ? _conicWeights : new ArraySegment<float>(_conicWeights, 0, _conicWeightCount));
    internal ReadOnlySpan<PathVerb> VerbsSpan => _verbs.AsSpan(0, _verbCount);
    internal ReadOnlySpan<PointF> PointsSpan => _points.AsSpan(0, _pointCount);
    internal ReadOnlySpan<float> ConicWeightsSpan => _conicWeights.AsSpan(0, _conicWeightCount);

    internal void EnsureCapacity(int verbCapacity, int pointCapacity)
    {
        if (verbCapacity > _verbs.Length) GrowVerbs(verbCapacity);
        if (pointCapacity > _points.Length) GrowPoints(pointCapacity);
    }

    private void GrowVerbs(int minCapacity)
    {
        int next = _verbs.Length == 0 ? Math.Max(8, minCapacity) : Math.Max(minCapacity, _verbs.Length * 2);
        var arr = new PathVerb[next];
        if (_verbCount > 0) Array.Copy(_verbs, arr, _verbCount);
        _verbs = arr;
    }

    private void GrowPoints(int minCapacity)
    {
        int next = _points.Length == 0 ? Math.Max(8, minCapacity) : Math.Max(minCapacity, _points.Length * 2);
        var arr = new PointF[next];
        if (_pointCount > 0) Array.Copy(_points, arr, _pointCount);
        _points = arr;
    }

    private void GrowConicWeights(int minCapacity)
    {
        int next = _conicWeights.Length == 0 ? Math.Max(4, minCapacity) : Math.Max(minCapacity, _conicWeights.Length * 2);
        var arr = new float[next];
        if (_conicWeightCount > 0) Array.Copy(_conicWeights, arr, _conicWeightCount);
        _conicWeights = arr;
    }

    internal static VectorPath CreateFromSerialized(
        PathFillType fillType,
        ReadOnlySpan<PathVerb> verbs,
        ReadOnlySpan<PointF> points,
        ReadOnlySpan<float> conicWeights)
    {
        var vp = new VectorPath(verbs.Length, points.Length, fillType);
        if (!verbs.IsEmpty)
        {
            verbs.CopyTo(vp._verbs);
            vp._verbCount = verbs.Length;
        }
        if (!points.IsEmpty)
        {
            points.CopyTo(vp._points);
            vp._pointCount = points.Length;
            vp._hasCurrentPoint = true;
            int pi = 0;
            for (int i = 0; i < verbs.Length && pi < points.Length; i++)
            {
                switch (verbs[i])
                {
                    case PathVerb.MoveTo: vp._lastMoveTo = points[pi++]; break;
                    case PathVerb.LineTo: pi++; break;
                    case PathVerb.QuadTo:
                    case PathVerb.ConicTo: pi += 2; break;
                    case PathVerb.CubicTo: pi += 3; break;
                }
            }
        }
        if (!conicWeights.IsEmpty)
        {
            vp._conicWeights = conicWeights.ToArray();
            vp._conicWeightCount = conicWeights.Length;
        }
        return vp;
    }

    public void Reset()
    {
        bool hadData = _verbCount != 0 || _pointCount != 0 || _conicWeightCount != 0 || _hasCurrentPoint;
        _verbCount = 0;
        _pointCount = 0;
        _conicWeightCount = 0;
        _lastMoveTo = default;
        _hasCurrentPoint = false;
        if (hadData) MarkMutated();
    }

    internal void CopyFrom(VectorPath source)
    {
        if (ReferenceEquals(this, source)) return;
        if (_contentId == source._contentId && _contentVersion == source._contentVersion && _fillType == source._fillType)
            return;

        _verbCount = 0;
        _pointCount = 0;
        _conicWeightCount = 0;
        _fillType = source._fillType;
        if (source._verbCount > 0)
        {
            if (_verbs.Length < source._verbCount) _verbs = new PathVerb[source._verbCount];
            Array.Copy(source._verbs, _verbs, source._verbCount);
            _verbCount = source._verbCount;
        }
        if (source._pointCount > 0)
        {
            if (_points.Length < source._pointCount) _points = new PointF[source._pointCount];
            Array.Copy(source._points, _points, source._pointCount);
            _pointCount = source._pointCount;
        }
        if (source._conicWeightCount > 0)
        {
            if (_conicWeights.Length < source._conicWeightCount) _conicWeights = new float[source._conicWeightCount];
            Array.Copy(source._conicWeights, _conicWeights, source._conicWeightCount);
            _conicWeightCount = source._conicWeightCount;
        }
        _lastMoveTo = source._lastMoveTo;
        _hasCurrentPoint = source._hasCurrentPoint;
        _contentId = source._contentId;
        _contentVersion = source._contentVersion;
    }

    public VectorPath Clone()
    {
        var copy = new VectorPath(_verbCount, _pointCount, _fillType);
        if (_verbCount > 0)
        {
            Array.Copy(_verbs, copy._verbs, _verbCount);
            copy._verbCount = _verbCount;
        }
        if (_pointCount > 0)
        {
            Array.Copy(_points, copy._points, _pointCount);
            copy._pointCount = _pointCount;
        }
        if (_conicWeightCount > 0)
        {
            copy._conicWeights = new float[_conicWeightCount];
            Array.Copy(_conicWeights, copy._conicWeights, _conicWeightCount);
            copy._conicWeightCount = _conicWeightCount;
        }
        copy._lastMoveTo = _lastMoveTo;
        copy._hasCurrentPoint = _hasCurrentPoint;
        copy._contentId = _contentId;
        copy._contentVersion = _contentVersion;
        return copy;
    }

    public void MoveTo(float x, float y) => MoveTo(new PointF(x, y));

    public void MoveTo(PointF p)
    {
        if (_verbCount == _verbs.Length) GrowVerbs(_verbCount + 1);
        if (_pointCount == _points.Length) GrowPoints(_pointCount + 1);
        _verbs[_verbCount++] = PathVerb.MoveTo;
        _points[_pointCount++] = p;
        _lastMoveTo = p;
        _hasCurrentPoint = true;
        MarkMutated();
    }

    public void LineTo(float x, float y) => LineTo(new PointF(x, y));

    public void LineTo(PointF p)
    {
        if (!_hasCurrentPoint) MoveTo(0f, 0f);
        if (_verbCount == _verbs.Length) GrowVerbs(_verbCount + 1);
        if (_pointCount == _points.Length) GrowPoints(_pointCount + 1);
        _verbs[_verbCount++] = PathVerb.LineTo;
        _points[_pointCount++] = p;
        MarkMutated();
    }

    internal void LineToBatch(ReadOnlySpan<PointF> pts) { int n = pts.Length; if (n <= 0) return; if (!_hasCurrentPoint) MoveTo(0f, 0f); EnsureCapacity(_verbCount + n, _pointCount + n); _verbs.AsSpan(_verbCount, n).Fill(PathVerb.LineTo); pts.CopyTo(_points.AsSpan(_pointCount, n)); _verbCount += n; _pointCount += n; MarkMutated(); }
    internal void LineToBatchReversed(ReadOnlySpan<PointF> pts) { int n = pts.Length; if (n <= 0) return; if (!_hasCurrentPoint) MoveTo(0f, 0f); EnsureCapacity(_verbCount + n, _pointCount + n); _verbs.AsSpan(_verbCount, n).Fill(PathVerb.LineTo); Span<PointF> d = _points.AsSpan(_pointCount, n); for (int i = 0; i < n; i++) d[i] = pts[n - 1 - i]; _verbCount += n; _pointCount += n; MarkMutated(); }
    public void QuadTo(float cx, float cy, float x, float y) =>
        QuadTo(new PointF(cx, cy), new PointF(x, y));

    public void QuadTo(PointF control, PointF end)
    {
        if (!_hasCurrentPoint) MoveTo(0f, 0f);
        if (_verbCount == _verbs.Length) GrowVerbs(_verbCount + 1);
        if (_pointCount + 2 > _points.Length) GrowPoints(_pointCount + 2);
        _verbs[_verbCount++] = PathVerb.QuadTo;
        _points[_pointCount++] = control;
        _points[_pointCount++] = end;
        MarkMutated();
    }

    public void ConicTo(float cx, float cy, float x, float y, float weight) =>
        ConicTo(new PointF(cx, cy), new PointF(x, y), weight);

    public void ConicTo(PointF control, PointF end, float weight)
    {
        if (MathF.Abs(weight - 1f) < 1e-5f)
        {
            QuadTo(control, end);
            return;
        }
        if (!_hasCurrentPoint) MoveTo(0f, 0f);
        if (_verbCount == _verbs.Length) GrowVerbs(_verbCount + 1);
        if (_pointCount + 2 > _points.Length) GrowPoints(_pointCount + 2);
        if (_conicWeightCount == _conicWeights.Length) GrowConicWeights(_conicWeightCount + 1);
        _verbs[_verbCount++] = PathVerb.ConicTo;
        _points[_pointCount++] = control;
        _points[_pointCount++] = end;
        _conicWeights[_conicWeightCount++] = MathF.Max(1e-4f, weight);
        MarkMutated();
    }

    public void CubicTo(float c1x, float c1y, float c2x, float c2y, float x, float y) =>
        CubicTo(new PointF(c1x, c1y), new PointF(c2x, c2y), new PointF(x, y));

    public void CubicTo(PointF c1, PointF c2, PointF end)
    {
        if (!_hasCurrentPoint) MoveTo(0f, 0f);
        if (_verbCount == _verbs.Length) GrowVerbs(_verbCount + 1);
        if (_pointCount + 3 > _points.Length) GrowPoints(_pointCount + 3);
        _verbs[_verbCount++] = PathVerb.CubicTo;
        _points[_pointCount++] = c1;
        _points[_pointCount++] = c2;
        _points[_pointCount++] = end;
        MarkMutated();
    }

    public void Close()
    {
        if (_verbCount == 0 || _verbs[_verbCount - 1] == PathVerb.Close) return;
        if (_verbCount == _verbs.Length) GrowVerbs(_verbCount + 1);
        _verbs[_verbCount++] = PathVerb.Close;
        MarkMutated();
    }

    public void Transform(in Transform2D matrix)
    {
        if (matrix.IsIdentity || _pointCount == 0) return;
        PointF[] pts = _points;
        int n = _pointCount;
        for (int i = 0; i < n; i++)
        {
            pts[i] = matrix.TransformPoint(pts[i]);
        }
        _lastMoveTo = matrix.TransformPoint(_lastMoveTo);
        MarkMutated();
    }

    public void Transform(in Matrix3x3 matrix)
    {
        if (matrix.IsIdentity || _pointCount == 0) return;
        if (matrix.HasPerspective)
        {
            var projected = new VectorPath();
            TransformInto(in matrix, projected);
            CopyFrom(projected);
            return;
        }
        PointF[] pts = _points;
        int n = _pointCount;
        for (int i = 0; i < n; i++)
        {
            pts[i] = matrix.TransformPoint(pts[i]);
        }
        _lastMoveTo = matrix.TransformPoint(_lastMoveTo);
        MarkMutated();
    }

    public VectorPath Transformed(in Transform2D matrix)
    {
        VectorPath copy = Clone();
        copy.Transform(in matrix);
        return copy;
    }

    /// <summary>套用完整 3×3 齊次透視矩陣並回傳投影後的新路徑（透視模式下先依曲線曲率自適應扁平化再透視投影）。</summary>
    public VectorPath Transformed(in Matrix3x3 matrix, float flattenTolerance = 0.25f)
    {
        var projected = new VectorPath();
        TransformInto(in matrix, projected, flattenTolerance);
        return projected;
    }

    internal void TransformInto(in Transform2D matrix, VectorPath dst)
    {
        dst.CopyFrom(this);
        dst.Transform(in matrix);
    }

    internal void TransformInto(in Matrix3x3 matrix, VectorPath dst, float flattenTolerance = 0.25f)
    {
        if (!matrix.HasPerspective)
        {
            dst.CopyFrom(this);
            dst.Transform(in matrix);
            return;
        }

        List<PointF> flatPts = t_perspFlatPts ??= new List<PointF>(64);
        List<(int Start, int Count, bool IsClosed)> flatContours = t_perspFlatContours ??= new List<(int, int, bool)>(8);
        FlattenInto(flattenTolerance, flatPts, flatContours);

        dst.Reset();
        dst.FillType = FillType;
        for (int c = 0; c < flatContours.Count; c++)
        {
            (int start, int count, bool isClosed) = flatContours[c];
            bool started = false;
            for (int i = 0; i < count; i++)
            {
                if (!matrix.TryProjectPoint(flatPts[start + i], out PointF proj)) continue;
                if (!started)
                {
                    dst.MoveTo(proj);
                    started = true;
                }
                else
                {
                    dst.LineTo(proj);
                }
            }
            if (started && isClosed) dst.Close();
        }
    }

    [ThreadStatic]
    private static List<PointF>? t_perspFlatPts;
    [ThreadStatic]
    private static List<(int Start, int Count, bool IsClosed)>? t_perspFlatContours;

    public RectF ComputeBounds()
    {
        if (_pointCount == 0) return RectF.Empty;
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        PointF[] pts = _points;
        int n = _pointCount;
        for (int i = 0; i < n; i++)
        {
            PointF p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new RectF(minX, minY, maxX - minX, maxY - minY);
    }

    public RectF ComputeTightBounds(float tolerance = 0.25f)
    {
        List<FlattenedContour> contours = Flatten(tolerance);
        if (contours.Count == 0) return RectF.Empty;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        bool any = false;
        for (int c = 0; c < contours.Count; c++)
        {
            IReadOnlyList<PointF> pts = contours[c].Points;
            for (int i = 0; i < pts.Count; i++)
            {
                any = true;
                PointF p = pts[i];
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }
        return any ? new RectF(minX, minY, maxX - minX, maxY - minY) : RectF.Empty;
    }

    public bool Contains(PointF point, float tolerance = 0.25f)
    {
        List<FlattenedContour> contours = Flatten(tolerance);
        int winding = 0;
        for (int c = 0; c < contours.Count; c++)
        {
            IReadOnlyList<PointF> pts = contours[c].Points;
            if (pts.Count < 2) continue;
            for (int i = 0; i < pts.Count; i++)
            {
                PointF a = pts[i];
                PointF b = i + 1 < pts.Count ? pts[i + 1] : pts[0];
                if (a.Y <= point.Y)
                {
                    if (b.Y > point.Y && Cross(a, b, point) > 0f) winding++;
                }
                else
                {
                    if (b.Y <= point.Y && Cross(a, b, point) < 0f) winding--;
                }
            }
        }

        return FillType switch
        {
            PathFillType.Winding => winding != 0,
            PathFillType.EvenOdd => (winding & 1) != 0,
            PathFillType.InverseWinding => winding == 0,
            PathFillType.InverseEvenOdd => (winding & 1) == 0,
            _ => winding != 0
        };
    }

    public readonly record struct FlattenedContour(IReadOnlyList<PointF> Points, bool IsClosed);

    /// <summary>依幾何曲率誤差進行自適應遞迴扁平化，將曲線展開為高精度折線輪廓。</summary>
    public List<FlattenedContour> Flatten(float tolerance = 0.25f)
    {
        float tol = Math.Clamp(tolerance, 0.02f, 4f);
        var result = new List<FlattenedContour>();
        List<PointF>? curPts = null;
        bool curClosed = false;
        PointF cur = default;
        PointF start = default;
        int ptIdx = 0;
        int conicIdx = 0;

        void FlushContour()
        {
            if (curPts is not null && curPts.Count > 0)
            {
                result.Add(new FlattenedContour(curPts, curClosed));
                curPts = null;
                curClosed = false;
            }
        }

        for (int v = 0; v < _verbCount; v++)
        {
            switch (_verbs[v])
            {
                case PathVerb.MoveTo:
                    FlushContour();
                    cur = _points[ptIdx++];
                    start = cur;
                    curPts = [cur];
                    curClosed = false;
                    break;

                case PathVerb.LineTo:
                {
                    PointF next = _points[ptIdx++];
                    curPts ??= [cur];
                    curPts.Add(next);
                    cur = next;
                    break;
                }

                case PathVerb.QuadTo:
                {
                    PointF c = _points[ptIdx++];
                    PointF e = _points[ptIdx++];
                    curPts ??= [cur];
                    FlattenQuadRecursive(cur, c, e, tol, 0, curPts);
                    cur = e;
                    break;
                }

                case PathVerb.ConicTo:
                {
                    PointF c = _points[ptIdx++];
                    PointF e = _points[ptIdx++];
                    float w = _conicWeights[conicIdx++];
                    curPts ??= [cur];
                    FlattenConicRecursive(cur, c, e, w, tol, 0, curPts);
                    cur = e;
                    break;
                }

                case PathVerb.CubicTo:
                {
                    PointF c1 = _points[ptIdx++];
                    PointF c2 = _points[ptIdx++];
                    PointF e = _points[ptIdx++];
                    curPts ??= [cur];
                    FlattenCubicRecursive(cur, c1, c2, e, tol, 0, curPts);
                    cur = e;
                    break;
                }

                case PathVerb.Close:
                    if (curPts is not null)
                    {
                        curClosed = true;
                        if (curPts.Count > 0 && DistSq(curPts[^1], start) > 1e-6f)
                        {
                            curPts.Add(start);
                        }
                        cur = start;
                        FlushContour();
                    }
                    break;
            }
        }

        FlushContour();
        return result;
    }

    public string ToSvgPathData()
    {
        if (_verbCount == 0) return string.Empty;
        var sb = new StringBuilder(_verbCount * 12);
        int ptIdx = 0;
        int conicIdx = 0;
        PointF cur = default;
        PointF contourStart = default;
        for (int v = 0; v < _verbCount; v++)
        {
            if (v > 0) sb.Append(' ');
            switch (_verbs[v])
            {
                case PathVerb.MoveTo:
                    cur = _points[ptIdx++];
                    contourStart = cur;
                    AppendPt(sb, 'M', cur);
                    break;
                case PathVerb.LineTo:
                    cur = _points[ptIdx++];
                    AppendPt(sb, 'L', cur);
                    break;
                case PathVerb.QuadTo:
                    sb.Append('Q').Append(Fmt(_points[ptIdx].X)).Append(' ').Append(Fmt(_points[ptIdx].Y)).Append(' ')
                      .Append(Fmt(_points[ptIdx + 1].X)).Append(' ').Append(Fmt(_points[ptIdx + 1].Y));
                    cur = _points[ptIdx + 1];
                    ptIdx += 2;
                    break;
                case PathVerb.ConicTo:
                {
                    PointF c = _points[ptIdx++];
                    PointF e = _points[ptIdx++];
                    float w = _conicWeights[conicIdx++];
                    int depth = MathF.Abs(w - 1f) < 0.02f ? 0 : (w >= 0.5f ? 1 : 2);
                    AppendConicAsQuads(sb, cur, c, e, w, depth);
                    cur = e;
                    break;
                }
                case PathVerb.CubicTo:
                    sb.Append('C').Append(Fmt(_points[ptIdx].X)).Append(' ').Append(Fmt(_points[ptIdx].Y)).Append(' ')
                      .Append(Fmt(_points[ptIdx + 1].X)).Append(' ').Append(Fmt(_points[ptIdx + 1].Y)).Append(' ')
                      .Append(Fmt(_points[ptIdx + 2].X)).Append(' ').Append(Fmt(_points[ptIdx + 2].Y));
                    cur = _points[ptIdx + 2];
                    ptIdx += 3;
                    break;
                case PathVerb.Close:
                    sb.Append('Z');
                    cur = contourStart;
                    break;
            }
        }
        return sb.ToString();
    }

    private static void AppendConicAsQuads(StringBuilder sb, PointF p0, PointF p1, PointF p2, float w, int depth)
    {
        if (depth <= 0 || MathF.Abs(w - 1f) < 0.02f)
        {
            sb.Append('Q').Append(Fmt(p1.X)).Append(' ').Append(Fmt(p1.Y)).Append(' ')
              .Append(Fmt(p2.X)).Append(' ').Append(Fmt(p2.Y));
            return;
        }
        float denom = 1f + w;
        if (denom <= 1e-6f)
        {
            sb.Append('L').Append(Fmt(p2.X)).Append(' ').Append(Fmt(p2.Y));
            return;
        }
        PointF q0 = new((p0.X + (w * p1.X)) / denom, (p0.Y + (w * p1.Y)) / denom);
        PointF q1 = new(((w * p1.X) + p2.X) / denom, ((w * p1.Y) + p2.Y) / denom);
        PointF mid = new((q0.X + q1.X) * 0.5f, (q0.Y + q1.Y) * 0.5f);
        float wSub = MathF.Sqrt(MathF.Max(0f, (1f + w) * 0.5f));
        AppendConicAsQuads(sb, p0, q0, mid, wSub, depth - 1);
        sb.Append(' ');
        AppendConicAsQuads(sb, mid, q1, p2, wSub, depth - 1);
    }

    public static VectorPath FromSvgPathData(ReadOnlySpan<char> pathData) =>
        SvgPathParser.ParsePath(pathData);

    private void EnsureMoveTo()
    {
        if (!_hasCurrentPoint) MoveTo(0f, 0f);
    }

    private static void AppendPt(StringBuilder sb, char cmd, PointF p) =>
        sb.Append(cmd).Append(Fmt(p.X)).Append(' ').Append(Fmt(p.Y));

    private static string Fmt(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static float Cross(PointF a, PointF b, PointF p) =>
        ((b.X - a.X) * (p.Y - a.Y)) - ((b.Y - a.Y) * (p.X - a.X));

    private static float DistSq(PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        return (dx * dx) + (dy * dy);
    }

    private static void FlattenQuadRecursive(PointF p0, PointF p1, PointF p2, float tol, int depth, List<PointF> dst)
    {
        _ = depth; float dx = p1.X - ((p0.X + p2.X) * 0.5f), dy = p1.Y - ((p0.Y + p2.Y) * 0.5f);
        float dSq = (dx * dx) + (dy * dy), fourTolSq = 4f * tol * tol;
        if (!(dSq > fourTolSq)) { dst.Add(p2); return; }
        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(MathF.Sqrt(dSq / fourTolSq))), 2, 1024);
        int bIdx = dst.Count; dst.EnsureCapacity(bIdx + n); CollectionsMarshal.SetCount(dst, bIdx + n);
        Span<PointF> o = CollectionsMarshal.AsSpan(dst).Slice(bIdx, n); float h = 1f / n;
        float ax = p0.X - (2f * p1.X) + p2.X, ay = p0.Y - (2f * p1.Y) + p2.Y, bx = 2f * (p1.X - p0.X), by = 2f * (p1.Y - p0.Y);
        for (int i = 1; i < n; i++) { float t = i * h; o[i - 1] = new PointF((((ax * t) + bx) * t) + p0.X, (((ay * t) + by) * t) + p0.Y); }
        o[n - 1] = p2;
    }
    private static void FlattenCubicRecursive(PointF p0, PointF p1, PointF p2, PointF p3, float tol, int depth, List<PointF> dst)
    {
        _ = depth; float v1x = p0.X - (2f * p1.X) + p2.X, v1y = p0.Y - (2f * p1.Y) + p2.Y;
        float v2x = p1.X - (2f * p2.X) + p3.X, v2y = p1.Y - (2f * p2.Y) + p3.Y;
        float k = (0.5625f * MathF.Max((v1x * v1x) + (v1y * v1y), (v2x * v2x) + (v2y * v2y))) / (tol * tol);
        if (!(k > 1f)) { dst.Add(p3); return; }
        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(MathF.Sqrt(k))), 2, 1024);
        int bIdx = dst.Count; dst.EnsureCapacity(bIdx + n); CollectionsMarshal.SetCount(dst, bIdx + n);
        Span<PointF> o = CollectionsMarshal.AsSpan(dst).Slice(bIdx, n); float h = 1f / n;
        float cx = 3f * (p1.X - p0.X), cy = 3f * (p1.Y - p0.Y);
        float bx = 3f * (p2.X - (2f * p1.X) + p0.X), by = 3f * (p2.Y - (2f * p1.Y) + p0.Y);
        float ax = p3.X - p0.X - cx - bx, ay = p3.Y - p0.Y - cy - by; int i = 1;
        if ((Sse.IsSupported || AdvSimd.Arm64.IsSupported) && n >= 5)
        {
            Vector128<float> vt = Vector128.Create(h, 2f * h, 3f * h, 4f * h), vSt = Vector128.Create(4f * h);
            Vector128<float> vax = Vector128.Create(ax), vbx = Vector128.Create(bx), vcx = Vector128.Create(cx), vx0 = Vector128.Create(p0.X);
            Vector128<float> vay = Vector128.Create(ay), vby = Vector128.Create(by), vcy = Vector128.Create(cy), vy0 = Vector128.Create(p0.Y);
            ref float df = ref Unsafe.As<PointF, float>(ref MemoryMarshal.GetReference(o));
            for (; i <= n - 4; i += 4) {
                Vector128<float> vx = (((((vax * vt) + vbx) * vt) + vcx) * vt) + vx0, vy = (((((vay * vt) + vby) * vt) + vcy) * vt) + vy0;
                int off = (i - 1) * 2;
                if (Sse.IsSupported) { Sse.UnpackLow(vx, vy).StoreUnsafe(ref df, (nuint)off); Sse.UnpackHigh(vx, vy).StoreUnsafe(ref df, (nuint)(off + 4)); }
                else { AdvSimd.Arm64.ZipLow(vx, vy).StoreUnsafe(ref df, (nuint)off); AdvSimd.Arm64.ZipHigh(vx, vy).StoreUnsafe(ref df, (nuint)(off + 4)); }
                vt += vSt;
            }
        }
        for (; i < n; i++) { float t = i * h; o[i - 1] = new PointF((((((ax * t) + bx) * t) + cx) * t) + p0.X, (((((ay * t) + by) * t) + cy) * t) + p0.Y); }
        o[n - 1] = p3;
    }

    private static void FlattenConicRecursive(PointF p0, PointF p1, PointF p2, float w, float tol, int depth, List<PointF> dst)
    {
        float invDenom = 1f / (2f * (1f + w));
        PointF mid = new((p0.X + (2f * w * p1.X) + p2.X) * invDenom, (p0.Y + (2f * w * p1.Y) + p2.Y) * invDenom);
        float dSq = PointToSegmentDistSq(mid, p0, p2);
        if (depth >= 10 || dSq <= tol * tol)
        {
            dst.Add(p2);
            return;
        }

        // De Casteljau 齊次細分
        float w1 = MathF.Sqrt((1f + w) * 0.5f);
        float denomSub = 1f + w;
        PointF q0 = new((p0.X + (w * p1.X)) / denomSub, (p0.Y + (w * p1.Y)) / denomSub);
        PointF q1 = new(((w * p1.X) + p2.X) / denomSub, ((w * p1.Y) + p2.Y) / denomSub);
        FlattenConicRecursive(p0, q0, mid, w1, tol, depth + 1, dst);
        FlattenConicRecursive(mid, q1, p2, w1, tol, depth + 1, dst);
    }

    /// <summary>判斷點到線段最短距離平方是否不超過容差平方（以乘法取代除法，與 <see cref="PointToSegmentDistSq"/> 的夾持語意等價）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WithinSegmentTolerance(PointF p, PointF a, PointF b, float tolSq)
    {
        float vx = b.X - a.X, vy = b.Y - a.Y;
        float lenSq = (vx * vx) + (vy * vy);
        float wx = p.X - a.X, wy = p.Y - a.Y;
        if (lenSq < 1e-8f) return ((wx * wx) + (wy * wy)) <= tolSq;
        float dot = (wx * vx) + (wy * vy);
        if (dot <= 0f) return ((wx * wx) + (wy * wy)) <= tolSq;
        if (dot >= lenSq)
        {
            float ex = p.X - b.X, ey = p.Y - b.Y;
            return ((ex * ex) + (ey * ey)) <= tolSq;
        }
        float cross = (wx * vy) - (wy * vx);
        return cross * cross <= tolSq * lenSq;
    }
    private static PointF Mid(PointF a, PointF b) => new((a.X + b.X) * 0.5f, (a.Y + b.Y) * 0.5f);

    private static float PointToSegmentDistSq(PointF p, PointF a, PointF b)
    {
        float vx = b.X - a.X, vy = b.Y - a.Y;
        float lenSq = (vx * vx) + (vy * vy);
        if (lenSq < 1e-8f) return DistSq(p, a);
        float t = Math.Clamp((((p.X - a.X) * vx) + ((p.Y - a.Y) * vy)) / lenSq, 0f, 1f);
        float dx = p.X - (a.X + (t * vx));
        float dy = p.Y - (a.Y + (t * vy));
        return (dx * dx) + (dy * dy);
    }

    /// <summary>將扁平化後的輪廓點資料直接寫入既有緩衝列表，避免配置暫存列表與垃圾回收。</summary>
    public void FlattenInto(
        float tolerance,
        List<PointF> pointsOut,
        List<(int Start, int Count, bool IsClosed)> contoursOut)
    {
        pointsOut.Clear();
        contoursOut.Clear();
        if (_verbCount == 0) return;

        float tol = Math.Clamp(tolerance, 0.02f, 4f);
        int curStart = 0;
        bool hasContour = false;
        PointF cur = default;
        PointF start = default;
        int ptIdx = 0;
        int conicIdx = 0;

        PathVerb[] verbs = _verbs;
        PointF[] pts = _points;
        float[] conicWeights = _conicWeights;
        int verbCount = _verbCount;

        for (int v = 0; v < verbCount; v++)
        {
            switch (verbs[v])
            {
                case PathVerb.MoveTo:
                    if (hasContour && pointsOut.Count > curStart)
                    {
                        contoursOut.Add((curStart, pointsOut.Count - curStart, false));
                    }
                    cur = pts[ptIdx++];
                    start = cur;
                    curStart = pointsOut.Count;
                    pointsOut.Add(cur);
                    hasContour = true;
                    break;

                case PathVerb.LineTo:
                {
                    PointF next = pts[ptIdx++];
                    if (!hasContour)
                    {
                        curStart = pointsOut.Count;
                        pointsOut.Add(cur);
                        hasContour = true;
                    }
                    pointsOut.Add(next);
                    cur = next;
                    break;
                }

                case PathVerb.QuadTo:
                {
                    PointF c = pts[ptIdx++];
                    PointF e = pts[ptIdx++];
                    if (!hasContour)
                    {
                        curStart = pointsOut.Count;
                        pointsOut.Add(cur);
                        hasContour = true;
                    }
                    FlattenQuadRecursive(cur, c, e, tol, 0, pointsOut);
                    cur = e;
                    break;
                }

                case PathVerb.ConicTo:
                {
                    PointF c = pts[ptIdx++];
                    PointF e = pts[ptIdx++];
                    float w = conicWeights[conicIdx++];
                    if (!hasContour)
                    {
                        curStart = pointsOut.Count;
                        pointsOut.Add(cur);
                        hasContour = true;
                    }
                    FlattenConicRecursive(cur, c, e, w, tol, 0, pointsOut);
                    cur = e;
                    break;
                }

                case PathVerb.CubicTo:
                {
                    PointF c1 = pts[ptIdx++];
                    PointF c2 = pts[ptIdx++];
                    PointF e = pts[ptIdx++];
                    if (!hasContour)
                    {
                        curStart = pointsOut.Count;
                        pointsOut.Add(cur);
                        hasContour = true;
                    }
                    FlattenCubicRecursive(cur, c1, c2, e, tol, 0, pointsOut);
                    cur = e;
                    break;
                }

                case PathVerb.Close:
                    if (hasContour && pointsOut.Count > curStart)
                    {
                        if (DistSq(pointsOut[^1], start) > 1e-6f)
                        {
                            pointsOut.Add(start);
                        }
                        contoursOut.Add((curStart, pointsOut.Count - curStart, true));
                        cur = start;
                        curStart = pointsOut.Count;
                        hasContour = false;
                    }
                    break;
            }
        }

        if (hasContour && pointsOut.Count > curStart)
        {
            contoursOut.Add((curStart, pointsOut.Count - curStart, false));
        }
    }
}

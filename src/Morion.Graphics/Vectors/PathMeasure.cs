using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Vectors;

/// <summary>向量路徑弧長量測與子路徑擷取器（對標 <c>SKPathMeasure</c>）。</summary>
public sealed class PathMeasure
{
    private readonly record struct ContourSpan(int Start, int Count, float TotalLength, bool IsClosed);

    [ThreadStatic]
    private static List<PointF>? t_flatPts;
    [ThreadStatic]
    private static List<(int Start, int Count, bool IsClosed)>? t_flatContours;

    private PointF[] _points = [];
    private float[] _cumLengths = [];
    private ContourSpan[] _contours = [];
    private int _contourCount;
    private int _contourIndex;
    private int _segmentHint;

    public PathMeasure() { }

    public PathMeasure(VectorPath path, bool forceClosed = false, float tolerance = 0.25f) =>
        Reset(path, forceClosed, tolerance);

    /// <summary>重設並重用內部陣列緩衝量測新路徑（免除重複建立 <see cref="PathMeasure"/> 與陣列配置）。</summary>
    public void Reset(VectorPath path, bool forceClosed = false, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(path);
        _contourIndex = 0;
        _segmentHint = 0;
        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> flatContours = t_flatContours ??= new List<(int, int, bool)>(8);
        path.FlattenInto(tolerance, flatPts, flatContours);

        int contourCount = flatContours.Count;
        if (contourCount == 0)
        {
            _contourCount = 0;
            return;
        }

        ReadOnlySpan<PointF> flat = CollectionsMarshal.AsSpan(flatPts);
        ReadOnlySpan<(int Start, int Count, bool IsClosed)> flatSpans = CollectionsMarshal.AsSpan(flatContours);

        int totalPts = 0;
        for (int c = 0; c < flatSpans.Length; c++)
        {
            (int start, int count, bool isClosed) = flatSpans[c];
            bool closed = isClosed || forceClosed;
            bool needClosePt = closed && count >= 2 && DistSq(flat[start], flat[start + count - 1]) > 1e-6f;
            totalPts += count + (needClosePt ? 1 : 0);
        }

        if (_points.Length < totalPts) _points = GC.AllocateUninitializedArray<PointF>(totalPts);
        if (_cumLengths.Length < totalPts) _cumLengths = GC.AllocateUninitializedArray<float>(totalPts);
        if (_contours.Length < contourCount) _contours = new ContourSpan[contourCount];
        PointF[] points = _points;
        float[] cumLengths = _cumLengths;
        ContourSpan[] contours = _contours;
        int dstOffset = 0;

        for (int c = 0; c < flatSpans.Length; c++)
        {
            (int start, int count, bool isClosed) = flatSpans[c];
            bool closed = isClosed || forceClosed;
            bool needClosePt = closed && count >= 2 && DistSq(flat[start], flat[start + count - 1]) > 1e-6f;

            int cStart = dstOffset;
            flat.Slice(start, count).CopyTo(points.AsSpan(cStart, count));
            int cCount = count;
            if (needClosePt)
            {
                points[cStart + count] = flat[start];
                cCount++;
            }

            cumLengths[cStart] = 0f;
            float acc = 0f;
            PointF prev = points[cStart];
            for (int i = 1; i < cCount; i++)
            {
                PointF cur = points[cStart + i];
                float dx = cur.X - prev.X, dy = cur.Y - prev.Y;
                acc += MathF.Sqrt((dx * dx) + (dy * dy));
                cumLengths[cStart + i] = acc;
                prev = cur;
            }

            contours[c] = new ContourSpan(cStart, cCount, acc, closed);
            dstOffset += cCount;
        }

        _contourCount = contourCount;
    }

    public bool HasContour => _contourIndex < _contourCount;
    public float Length => HasContour ? _contours[_contourIndex].TotalLength : 0f;
    public bool IsClosed => HasContour && _contours[_contourIndex].IsClosed;

    public bool NextContour()
    {
        if (_contourIndex + 1 < _contourCount)
        {
            _contourIndex++;
            _segmentHint = 0;
            return true;
        }
        _contourIndex = _contourCount;
        return false;
    }

    public bool GetPositionAndTangent(float distance, out PointF position, out PointF tangent)
    {
        if (!HasContour)
        {
            position = default;
            tangent = new PointF(1f, 0f);
            return false;
        }

        ContourSpan c = _contours[_contourIndex];
        if (c.Count == 0)
        {
            position = default;
            tangent = new PointF(1f, 0f);
            return false;
        }

        if (c.Count == 1 || c.TotalLength <= 1e-6f)
        {
            position = _points[c.Start];
            tangent = new PointF(1f, 0f);
            return true;
        }

        float d = Math.Clamp(distance, 0f, c.TotalLength);
        int localIdx = FindSegmentIndexHinted(c.Start, c.Count, d);
        int absIdx = c.Start + localIdx;
        float segStart = _cumLengths[absIdx];
        float segEnd = _cumLengths[absIdx + 1];
        float segLen = segEnd - segStart;

        PointF p0 = _points[absIdx];
        PointF p1 = _points[absIdx + 1];
        if (segLen > 1e-6f)
        {
            float invLen = 1f / segLen;
            float t = Math.Clamp((d - segStart) * invLen, 0f, 1f);
            float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
            position = new PointF(p0.X + (dx * t), p0.Y + (dy * t));
            tangent = new PointF(dx * invLen, dy * invLen);
        }
        else
        {
            position = p0;
            tangent = new PointF(1f, 0f);
        }
        return true;
    }

    public bool GetSegment(float startD, float stopD, VectorPath dst, bool startWithMoveTo = true)
    {
        ArgumentNullException.ThrowIfNull(dst);
        if (!HasContour) return false;

        ContourSpan c = _contours[_contourIndex];
        if (c.Count < 2 || c.TotalLength <= 1e-6f || stopD <= startD) return false;

        float s = Math.Clamp(startD, 0f, c.TotalLength);
        float e = Math.Clamp(stopD, 0f, c.TotalLength);
        if (e <= s) return false;

        int startSeg = FindSegmentIndex(_cumLengths, c.Start, c.Count, s);
        int endSeg = FindSegmentIndex(_cumLengths, c.Start, c.Count, e);

        int estimatedPts = (endSeg - startSeg) + 2;
        dst.EnsureCapacity(dst.VerbCount + estimatedPts, dst.PointCount + estimatedPts);

        PointF startPt = EvaluatePointAt(c.Start + startSeg, s);
        if (startWithMoveTo) dst.MoveTo(startPt);
        else dst.LineTo(startPt);

        int absStart = c.Start + startSeg + 1;
        int absEnd = c.Start + endSeg;
        for (int i = absStart; i <= absEnd; i++)
        {
            dst.LineTo(_points[i]);
        }

        PointF endPt = EvaluatePointAt(c.Start + endSeg, e);
        dst.LineTo(endPt);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PointF EvaluatePointAt(int absIdx, float d)
    {
        float segStart = _cumLengths[absIdx];
        float segLen = _cumLengths[absIdx + 1] - segStart;
        PointF p0 = _points[absIdx];
        if (segLen <= 1e-6f) return p0;
        PointF p1 = _points[absIdx + 1];
        float t = Math.Clamp((d - segStart) / segLen, 0f, 1f);
        return new PointF(p0.X + ((p1.X - p0.X) * t), p0.Y + ((p1.Y - p0.Y) * t));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindSegmentIndexHinted(int offset, int count, float d)
    {
        float[] cum = _cumLengths;
        int last = count - 2;
        int h = _segmentHint;
        if ((uint)h <= (uint)last && cum[offset + h] <= d && (h == last || d < cum[offset + h + 1]))
        {
            return h;
        }

        int n = h + 1;
        if ((uint)n <= (uint)last && cum[offset + n] <= d && (n == last || d < cum[offset + n + 1]))
        {
            _segmentHint = n;
            return n;
        }

        int idx = FindSegmentIndex(cum, offset, count, d);
        _segmentHint = idx;
        return idx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindSegmentIndex(float[] cum, int offset, int count, float d)
    {
        int lo = 0, hi = count - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (cum[offset + mid] <= d) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DistSq(PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        return (dx * dx) + (dy * dy);
    }
}

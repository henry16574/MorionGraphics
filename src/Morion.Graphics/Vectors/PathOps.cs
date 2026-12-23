using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Vectors;

public enum PathOp : byte
{
    Union = 0,
    Intersect = 1,
    Difference = 2,
    ReverseDifference = 3,
    Xor = 4,
    Simplify = 5
}

/// <summary>純託管向量路徑布林運算（對標 Skia <c>SKPathOp</c>）：結合曲線空間解析代數、通用輪廓鏈傳播與線段回退引擎。</summary>
public static partial class PathOps
{
    private readonly record struct Seg(PointF A, PointF B, float MinX, float MinY, float MaxX, float MaxY);
    private readonly record struct SplitEvent(int SegIndex, float T);

    private readonly struct SegMinXComparer : IComparer<Seg>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(Seg a, Seg b) => a.MinX.CompareTo(b.MinX);
    }

    private readonly struct SplitEventComparer : IComparer<SplitEvent>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(SplitEvent a, SplitEvent b)
        {
            int c = a.SegIndex.CompareTo(b.SegIndex);
            return c != 0 ? c : a.T.CompareTo(b.T);
        }
    }

    [ThreadStatic] private static List<PointF>? t_flatPts;
    [ThreadStatic] private static List<(int Start, int Count, bool IsClosed)>? t_flatContours;
    [ThreadStatic] private static List<Seg>? t_segsA;
    [ThreadStatic] private static List<Seg>? t_segsB;
    [ThreadStatic] private static List<Seg>? t_allSegs;
    [ThreadStatic] private static List<SplitEvent>? t_splitEvents;
    [ThreadStatic] private static List<(PointF A, PointF B)>? t_keptEdges;
    [ThreadStatic] private static EdgeKeySet? t_edgeSet;
    [ThreadStatic] private static Dictionary<long, int>? t_startBuckets;

    /// <summary>以線性探測開放定址實作的邊鍵去重集合（避免 ValueTuple 雜湊與 HashSet 節點開銷），可跨呼叫重複使用。</summary>
    private sealed class EdgeKeySet
    {
        private long[] _a = new long[512];
        private long[] _b = new long[512];
        private byte[] _used = new byte[512];
        private int _count;

        public void Clear()
        {
            if (_count == 0) return;
            Array.Clear(_used);
            _count = 0;
        }

        public bool Add(long a, long b)
        {
            if ((_count + 1) * 2 > _used.Length) Grow();
            int mask = _used.Length - 1;
            int i = Hash(a, b) & mask;
            while (_used[i] != 0)
            {
                if (_a[i] == a && _b[i] == b) return false;
                i = (i + 1) & mask;
            }
            _used[i] = 1;
            _a[i] = a;
            _b[i] = b;
            _count++;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Hash(long a, long b)
        {
            ulong h = ((ulong)a * 0x9E3779B97F4A7C15UL) ^ (((ulong)b + 0x7F4A7C15UL) * 0xC2B2AE3D27D4EB4FUL);
            return (int)(h >> 33);
        }

        private void Grow()
        {
            long[] oa = _a, ob = _b;
            byte[] ou = _used;
            int newLen = ou.Length * 2;
            _a = new long[newLen];
            _b = new long[newLen];
            _used = new byte[newLen];
            int mask = newLen - 1;
            for (int k = 0; k < ou.Length; k++)
            {
                if (ou[k] == 0) continue;
                int i = Hash(oa[k], ob[k]) & mask;
                while (_used[i] != 0) i = (i + 1) & mask;
                _used[i] = 1;
                _a[i] = oa[k];
                _b[i] = ob[k];
            }
        }
    }
    private readonly struct YStripIndex : IDisposable
    {
        private const int StripCount = 16;
        private readonly List<Seg> _segs;
        private readonly RectF _bounds;
        private readonly float _invStripH;
        private readonly int[]? _offsets;
        private readonly int[]? _indices;

        public YStripIndex(List<Seg> segs, RectF bounds)
        {
            _segs = segs;
            _bounds = bounds;
            int count = segs.Count;
            if (count < 16 || bounds.Height <= 1e-4f)
            {
                _invStripH = 0f;
                _offsets = null;
                _indices = null;
                return;
            }

            float invH = StripCount / bounds.Height;
            _invStripH = invH;
            int[] offsets = ArrayPool<int>.Shared.Rent(StripCount + 1);
            Array.Clear(offsets, 0, StripCount + 1);

            ReadOnlySpan<Seg> segSpan = CollectionsMarshal.AsSpan(segs);
            float top = bounds.Top;
            for (int i = 0; i < count; i++)
            {
                ref readonly Seg s = ref segSpan[i];
                int s0 = Math.Clamp((int)((s.MinY - top) * invH), 0, StripCount - 1);
                int s1 = Math.Clamp((int)((s.MaxY - top) * invH), 0, StripCount - 1);
                for (int st = s0; st <= s1; st++) offsets[st + 1]++;
            }

            for (int st = 1; st <= StripCount; st++) offsets[st] += offsets[st - 1];
            int total = offsets[StripCount];
            int[] indices = ArrayPool<int>.Shared.Rent(Math.Max(1, total));
            Span<int> cursors = stackalloc int[StripCount];
            offsets.AsSpan(0, StripCount).CopyTo(cursors);

            for (int i = 0; i < count; i++)
            {
                ref readonly Seg s = ref segSpan[i];
                int s0 = Math.Clamp((int)((s.MinY - top) * invH), 0, StripCount - 1);
                int s1 = Math.Clamp((int)((s.MaxY - top) * invH), 0, StripCount - 1);
                for (int st = s0; st <= s1; st++) indices[cursors[st]++] = i;
            }

            _offsets = offsets;
            _indices = indices;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsPoint(PointF point, PathFillType fillType)
        {
            int winding = 0;
            if (point.X >= _bounds.Left && point.X <= _bounds.Right && point.Y >= _bounds.Top && point.Y <= _bounds.Bottom)
            {
                ReadOnlySpan<Seg> segSpan = CollectionsMarshal.AsSpan(_segs);
                if (_offsets is null || _indices is null)
                {
                    for (int i = 0; i < segSpan.Length; i++)
                        AccumulateWinding(in segSpan[i], point, ref winding);
                }
                else
                {
                    int strip = Math.Clamp((int)((point.Y - _bounds.Top) * _invStripH), 0, StripCount - 1);
                    int start = _offsets[strip];
                    int end = _offsets[strip + 1];
                    int[] idxArr = _indices;
                    for (int k = start; k < end; k++)
                        AccumulateWinding(in segSpan[idxArr[k]], point, ref winding);
                }
            }

            return ResolveFill(winding, fillType);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ResolveFill(int winding, PathFillType fillType) => fillType switch
        {
            PathFillType.Winding => winding != 0,
            PathFillType.EvenOdd => (winding & 1) != 0,
            PathFillType.InverseWinding => winding == 0,
            PathFillType.InverseEvenOdd => (winding & 1) == 0,
            _ => winding != 0
        };

        /// <summary>同時判定相鄰兩點是否落於填色區，單次遍歷線段以共用記憶體載入。</summary>
        public void ContainsPointPair(PointF p, PointF q, PathFillType fillType, out bool inP, out bool inQ)
        {
            bool pIn = p.X >= _bounds.Left && p.X <= _bounds.Right && p.Y >= _bounds.Top && p.Y <= _bounds.Bottom;
            bool qIn = q.X >= _bounds.Left && q.X <= _bounds.Right && q.Y >= _bounds.Top && q.Y <= _bounds.Bottom;
            int wp = 0, wq = 0;
            if (pIn || qIn)
            {
                ReadOnlySpan<Seg> segSpan = CollectionsMarshal.AsSpan(_segs);
                if (_offsets is null || _indices is null)
                {
                    for (int i = 0; i < segSpan.Length; i++)
                    {
                        ref readonly Seg s = ref segSpan[i];
                        if (pIn) AccumulateWinding(in s, p, ref wp);
                        if (qIn) AccumulateWinding(in s, q, ref wq);
                    }
                }
                else
                {
                    int[] idxArr = _indices;
                    int stripP = pIn ? Math.Clamp((int)((p.Y - _bounds.Top) * _invStripH), 0, StripCount - 1) : -1;
                    int stripQ = qIn ? Math.Clamp((int)((q.Y - _bounds.Top) * _invStripH), 0, StripCount - 1) : -1;
                    if (stripP == stripQ)
                    {
                        for (int k = _offsets[stripP]; k < _offsets[stripP + 1]; k++)
                        {
                            ref readonly Seg s = ref segSpan[idxArr[k]];
                            AccumulateWinding(in s, p, ref wp);
                            AccumulateWinding(in s, q, ref wq);
                        }
                    }
                    else
                    {
                        if (stripP >= 0)
                        {
                            for (int k = _offsets[stripP]; k < _offsets[stripP + 1]; k++)
                                AccumulateWinding(in segSpan[idxArr[k]], p, ref wp);
                        }
                        if (stripQ >= 0)
                        {
                            for (int k = _offsets[stripQ]; k < _offsets[stripQ + 1]; k++)
                                AccumulateWinding(in segSpan[idxArr[k]], q, ref wq);
                        }
                    }
                }
            }

            inP = ResolveFill(wp, fillType);
            inQ = ResolveFill(wq, fillType);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AccumulateWinding(in Seg s, PointF point, ref int winding)
        {
            if (s.MaxY < point.Y || s.MinY > point.Y || s.MaxX < point.X) return;
            PointF a = s.A;
            PointF b = s.B;
            if (a.Y <= point.Y)
            {
                if (b.Y > point.Y)
                {
                    if (s.MinX > point.X || (((b.X - a.X) * (point.Y - a.Y)) - ((b.Y - a.Y) * (point.X - a.X))) > 0f)
                        winding++;
                }
            }
            else
            {
                if (b.Y <= point.Y)
                {
                    if (s.MinX > point.X || (((b.X - a.X) * (point.Y - a.Y)) - ((b.Y - a.Y) * (point.X - a.X))) < 0f)
                        winding--;
                }
            }
        }

        public void Dispose()
        {
            if (_offsets is not null) ArrayPool<int>.Shared.Return(_offsets);
            if (_indices is not null) ArrayPool<int>.Shared.Return(_indices);
        }
    }

    public static bool TryOp(VectorPath pathA, VectorPath pathB, PathOp op, out VectorPath result, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(pathA);
        ArgumentNullException.ThrowIfNull(pathB);
        result = Op(pathA, pathB, op, tolerance);
        return true;
    }

    private static PathFillType ResolveResultFillType(PathFillType fillA, PathFillType fillB, PathOp op)
    {
        bool invA = fillA is PathFillType.InverseWinding or PathFillType.InverseEvenOdd;
        bool invB = fillB is PathFillType.InverseWinding or PathFillType.InverseEvenOdd;
        bool resInv = op switch
        {
            PathOp.Union => invA || invB,
            PathOp.Intersect => invA && invB,
            PathOp.Difference => invA && !invB,
            PathOp.ReverseDifference => invB && !invA,
            PathOp.Xor => invA ^ invB,
            PathOp.Simplify => invA,
            _ => false
        };
        return resInv ? PathFillType.InverseEvenOdd : PathFillType.EvenOdd;
    }

    private static float ComputeNormalProbeOffset(PointF p0, PointF p1, float segLen)
    {
        float maxCoord = MathF.Max(
            MathF.Max(MathF.Abs(p0.X), MathF.Abs(p0.Y)),
            MathF.Max(MathF.Abs(p1.X), MathF.Abs(p1.Y)));
        return MathF.Max(maxCoord * 2e-6f, MathF.Min(1e-3f, segLen * 0.05f));
    }

    public static VectorPath Op(VectorPath pathA, VectorPath pathB, PathOp op, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(pathA);
        ArgumentNullException.ThrowIfNull(pathB);

        bool hasInverseFill =
            pathA.FillType is PathFillType.InverseWinding or PathFillType.InverseEvenOdd ||
            pathB.FillType is PathFillType.InverseWinding or PathFillType.InverseEvenOdd;
        if (!hasInverseFill && TryOpAnalytic(pathA, pathB, op, out VectorPath analyticResult))
        {
            return analyticResult;
        }

        return OpContourChains(pathA, pathB, op, tolerance);
    }

    private static VectorPath OpSegmentFallback(
        List<Seg> segsA,
        RectF boundsA,
        List<Seg> segsB,
        RectF boundsB,
        PathFillType fillA,
        PathFillType fillB,
        PathOp op)
    {
        List<Seg> allSegs = t_allSegs ??= new List<Seg>(256);
        allSegs.Clear();
        allSegs.AddRange(segsA);
        allSegs.AddRange(segsB);

        PathFillType resultFill = ResolveResultFillType(fillA, fillB, op);
        int segCount = allSegs.Count;
        if (segCount == 0) return new VectorPath { FillType = resultFill };

        // 依 MinX 排序並執行 X 掃描早期終止交點計算
        Span<Seg> allSpan = CollectionsMarshal.AsSpan(allSegs);
        allSpan.Sort(default(SegMinXComparer));

        List<SplitEvent> splitEvents = t_splitEvents ??= new List<SplitEvent>(32);
        splitEvents.Clear();

        for (int i = 0; i < segCount; i++)
        {
            ref readonly Seg s1 = ref allSpan[i];
            float s1MaxX = s1.MaxX;
            float s1MinY = s1.MinY;
            float s1MaxY = s1.MaxY;
            PointF s1A = s1.A, s1B = s1.B;
            for (int j = i + 1; j < segCount; j++)
            {
                ref readonly Seg s2 = ref allSpan[j];
                if (s2.MinX > s1MaxX) break;
                if (s1MaxY < s2.MinY || s2.MaxY < s1MinY) continue;

                PointF s2A = s2.A, s2B = s2.B;
                if (IsCollinearOverlap(in s1, in s2))
                {
                    float r1X = s1B.X - s1A.X, r1Y = s1B.Y - s1A.Y;
                    float lenSq1 = (r1X * r1X) + (r1Y * r1Y);
                    if (lenSq1 > 1e-10f)
                    {
                        float tA = (((s2A.X - s1A.X) * r1X) + ((s2A.Y - s1A.Y) * r1Y)) / lenSq1;
                        float tB = (((s2B.X - s1A.X) * r1X) + ((s2B.Y - s1A.Y) * r1Y)) / lenSq1;
                        if (tA > 1e-4f && tA < 1f - 1e-4f) splitEvents.Add(new SplitEvent(i, tA));
                        if (tB > 1e-4f && tB < 1f - 1e-4f) splitEvents.Add(new SplitEvent(i, tB));
                    }
                    float r2X = s2B.X - s2A.X, r2Y = s2B.Y - s2A.Y;
                    float lenSq2 = (r2X * r2X) + (r2Y * r2Y);
                    if (lenSq2 > 1e-10f)
                    {
                        float uA = (((s1A.X - s2A.X) * r2X) + ((s1A.Y - s2A.Y) * r2Y)) / lenSq2;
                        float uB = (((s1B.X - s2A.X) * r2X) + ((s1B.Y - s2A.Y) * r2Y)) / lenSq2;
                        if (uA > 1e-4f && uA < 1f - 1e-4f) splitEvents.Add(new SplitEvent(j, uA));
                        if (uB > 1e-4f && uB < 1f - 1e-4f) splitEvents.Add(new SplitEvent(j, uB));
                    }
                    continue;
                }

                if ((s1A.X == s2A.X && s1A.Y == s2A.Y) || (s1A.X == s2B.X && s1A.Y == s2B.Y) ||
                    (s1B.X == s2A.X && s1B.Y == s2A.Y) || (s1B.X == s2B.X && s1B.Y == s2B.Y))
                {
                    continue;
                }

                if (TrySegmentIntersection(s1A, s1B, s2A, s2B, out float t1, out float t2))
                {
                    if (t1 > 1e-4f && t1 < 1f - 1e-4f)
                    {
                        splitEvents.Add(new SplitEvent(i, t1));
                    }
                    if (t2 > 1e-4f && t2 < 1f - 1e-4f)
                    {
                        splitEvents.Add(new SplitEvent(j, t2));
                    }
                }
            }
        }

        if (splitEvents.Count > 1)
        {
            CollectionsMarshal.AsSpan(splitEvents).Sort(default(SplitEventComparer));
        }

        using var indexA = new YStripIndex(segsA, boundsA);
        using var indexB = new YStripIndex(segsB, boundsB);

        List<(PointF A, PointF B)> keptEdges = t_keptEdges ??= new List<(PointF, PointF)>(256);
        keptEdges.Clear();
        EdgeKeySet edgeSet = t_edgeSet ??= new EdgeKeySet();
        edgeSet.Clear();

        ReadOnlySpan<SplitEvent> evSpan = CollectionsMarshal.AsSpan(splitEvents);
        int evIdx = 0;
        int evCount = evSpan.Length;

        for (int i = 0; i < segCount; i++)
        {
            ref readonly Seg s = ref allSpan[i];
            float dx = s.B.X - s.A.X, dy = s.B.Y - s.A.Y;
            float lenSq = (dx * dx) + (dy * dy);
            if (lenSq < 1e-10f)
            {
                while (evIdx < evCount && evSpan[evIdx].SegIndex == i) evIdx++;
                continue;
            }

            if (evIdx >= evCount || evSpan[evIdx].SegIndex != i)
            {
                ClassifyAndAddEdge(s.A, s.B, in indexA, fillA, in indexB, fillB, op, edgeSet, keptEdges);
                continue;
            }

            float prevT = 0f;
            PointF prevPt = s.A;
            while (evIdx < evCount && evSpan[evIdx].SegIndex == i)
            {
                float curT = evSpan[evIdx++].T;
                if (curT - prevT >= 1e-5f)
                {
                    PointF curPt = new(s.A.X + (dx * curT), s.A.Y + (dy * curT));
                    ClassifyAndAddEdge(prevPt, curPt, in indexA, fillA, in indexB, fillB, op, edgeSet, keptEdges);
                    prevT = curT;
                    prevPt = curPt;
                }
            }
            if (1f - prevT >= 1e-5f)
            {
                ClassifyAndAddEdge(prevPt, s.B, in indexA, fillA, in indexB, fillB, op, edgeSet, keptEdges);
            }
        }

        return StitchContours(keptEdges, resultFill);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClassifyAndAddEdge(
        PointF p0,
        PointF p1,
        in YStripIndex indexA,
        PathFillType fillA,
        in YStripIndex indexB,
        PathFillType fillB,
        PathOp op,
        EdgeKeySet edgeSet,
        List<(PointF A, PointF B)> keptEdges)
    {
        float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
        float lenSq = (dx * dx) + (dy * dy);
        if (lenSq < 1e-10f) return;
        float segLen = MathF.Sqrt(lenSq);
        float invLenScaled = ComputeNormalProbeOffset(p0, p1, segLen) / segLen;
        float nx = -dy * invLenScaled;
        float ny = dx * invLenScaled;
        float mx = (p0.X + p1.X) * 0.5f;
        float my = (p0.Y + p1.Y) * 0.5f;
        PointF left = new(mx + nx, my + ny);
        PointF right = new(mx - nx, my - ny);
        bool inLeft, inRight;

        if (op == PathOp.Simplify)
        {
            indexA.ContainsPointPair(left, right, fillA, out inLeft, out inRight);
        }
        else if (op == PathOp.ReverseDifference)
        {
            indexB.ContainsPointPair(left, right, fillB, out bool bL, out bool bR);
            if (!bL && !bR) return;
            indexA.ContainsPointPair(left, right, fillA, out bool aL, out bool aR);
            inLeft = bL && !aL;
            inRight = bR && !aR;
        }
        else
        {
            indexA.ContainsPointPair(left, right, fillA, out bool aL, out bool aR);
            switch (op)
            {
                case PathOp.Union:
                    if (aL && aR) return;
                    break;
                case PathOp.Intersect:
                case PathOp.Difference:
                    if (!aL && !aR) return;
                    break;
                case PathOp.Xor:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported PathOp.");
            }

            indexB.ContainsPointPair(left, right, fillB, out bool bL, out bool bR);
            switch (op)
            {
                case PathOp.Union:
                    inLeft = aL || bL;
                    inRight = aR || bR;
                    break;
                case PathOp.Intersect:
                    inLeft = aL && bL;
                    inRight = aR && bR;
                    break;
                case PathOp.Difference:
                    inLeft = aL && !bL;
                    inRight = aR && !bR;
                    break;
                default:
                    inLeft = aL ^ bL;
                    inRight = aR ^ bR;
                    break;
            }
        }

        if (inLeft == inRight) return;

        PointF ea = inLeft ? p0 : p1;
        PointF eb = inLeft ? p1 : p0;
        if (edgeSet.Add(QuantizePointKey(ea), QuantizePointKey(eb)))
        {
            keptEdges.Add((ea, eb));
        }
    }
    private static VectorPath StitchContours(List<(PointF A, PointF B)> edges, PathFillType resultFill)
    {
        int count = edges.Count;
        if (count == 0) return new VectorPath { FillType = resultFill };

        var path = new VectorPath(count + 8, count + 8, resultFill);
        Dictionary<long, int> startBuckets = t_startBuckets ??= new Dictionary<long, int>(256);
        startBuckets.Clear();

        int[]? rentedNext = null;
        bool[]? rentedUsed = null;
        Span<int> nextInBucket = count <= 512
            ? stackalloc int[count]
            : (rentedNext = ArrayPool<int>.Shared.Rent(count)).AsSpan(0, count);
        Span<bool> used = count <= 512
            ? stackalloc bool[count]
            : (rentedUsed = ArrayPool<bool>.Shared.Rent(count)).AsSpan(0, count);
        nextInBucket.Fill(-1);
        used.Clear();

        try
        {
            ReadOnlySpan<(PointF A, PointF B)> edgeSpan = CollectionsMarshal.AsSpan(edges);
            for (int i = count - 1; i >= 0; i--)
            {
                long key = QuantizePointKey(edgeSpan[i].A);
                if (startBuckets.TryGetValue(key, out int prevHead))
                {
                    nextInBucket[i] = prevHead;
                }
                startBuckets[key] = i;
            }

            for (int i = 0; i < count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                PointF start = edgeSpan[i].A;
                PointF cur = edgeSpan[i].B;
                path.MoveTo(start);
                path.LineTo(cur);

                int guard = 0;
                while (guard++ < count && DistSq(cur, start) > 1e-4f)
                {
                    int bestIdx = -1;
                    float bestDist = 1e-2f;
                    if (startBuckets.TryGetValue(QuantizePointKey(cur), out int candIdx))
                    {
                        for (int j = candIdx; j >= 0; j = nextInBucket[j])
                        {
                            if (used[j]) continue;
                            float d = DistSq(cur, edgeSpan[j].A);
                            if (d < bestDist)
                            {
                                bestDist = d;
                                bestIdx = j;
                                if (d < 1e-7f) break;
                            }
                        }
                    }
                    if (bestIdx < 0)
                    {
                        for (int j = 0; j < count; j++)
                        {
                            if (used[j]) continue;
                            float d = DistSq(cur, edgeSpan[j].A);
                            if (d < bestDist)
                            {
                                bestDist = d;
                                bestIdx = j;
                                if (d < 1e-7f) break;
                            }
                        }
                    }
                    if (bestIdx < 0) break;
                    used[bestIdx] = true;
                    cur = edgeSpan[bestIdx].B;
                    if (DistSq(cur, start) <= 1e-4f) break;
                    path.LineTo(cur);
                }
                path.Close();
            }
            return path;
        }
        finally
        {
            if (rentedNext is not null) ArrayPool<int>.Shared.Return(rentedNext);
            if (rentedUsed is not null) ArrayPool<bool>.Shared.Return(rentedUsed);
        }
    }

    private static void ExtractClosedSegmentsInto(VectorPath path, float tolerance, List<Seg> segs, out RectF bounds)
    {
        segs.Clear();
        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> contours = t_flatContours ??= new List<(int, int, bool)>(8);
        path.FlattenInto(tolerance, flatPts, contours);

        ReadOnlySpan<PointF> ptSpan = CollectionsMarshal.AsSpan(flatPts);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int c = 0; c < contours.Count; c++)
        {
            (int start, int count, _) = contours[c];
            if (count < 2) continue;
            int end = start + count - 1;
            for (int i = start; i < end; i++)
            {
                PointF a = ptSpan[i], b = ptSpan[i + 1];
                if (DistSq(a, b) > 1e-6f)
                {
                    AddSeg(segs, a, b, ref minX, ref minY, ref maxX, ref maxY);
                }
            }
            PointF last = ptSpan[end], first = ptSpan[start];
            if (DistSq(last, first) > 1e-6f)
            {
                AddSeg(segs, last, first, ref minX, ref minY, ref maxX, ref maxY);
            }
        }
        bounds = segs.Count > 0 ? new RectF(minX, minY, maxX - minX, maxY - minY) : RectF.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddSeg(List<Seg> segs, PointF a, PointF b, ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        float sMinX = MathF.Min(a.X, b.X);
        float sMaxX = MathF.Max(a.X, b.X);
        float sMinY = MathF.Min(a.Y, b.Y);
        float sMaxY = MathF.Max(a.Y, b.Y);
        if (sMinX < minX) minX = sMinX;
        if (sMaxX > maxX) maxX = sMaxX;
        if (sMinY < minY) minY = sMinY;
        if (sMaxY > maxY) maxY = sMaxY;
        segs.Add(new Seg(a, b, sMinX, sMinY, sMaxX, sMaxY));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long QuantizePointKey(PointF p) =>
        ((long)Math.Round(p.X * 100.0) << 32) | (uint)(int)Math.Clamp((long)Math.Round(p.Y * 100.0), int.MinValue, int.MaxValue);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TrySegmentIntersection(PointF p1, PointF p2, PointF p3, PointF p4, out float t, out float u)
    {
        float rX = p2.X - p1.X, rY = p2.Y - p1.Y;
        float sX = p4.X - p3.X, sY = p4.Y - p3.Y;
        float denom = (rX * sY) - (rY * sX);
        if (MathF.Abs(denom) < 1e-8f)
        {
            t = u = 0f;
            return false;
        }
        float qpx = p3.X - p1.X, qpy = p3.Y - p1.Y;
        float numT = (qpx * sY) - (qpy * sX);
        if (denom > 0f)
        {
            if (numT < 0f || numT > denom) { t = u = 0f; return false; }
        }
        else
        {
            if (numT > 0f || numT < denom) { t = u = 0f; return false; }
        }
        float numU = (qpx * rY) - (qpy * rX);
        if (denom > 0f)
        {
            if (numU < 0f || numU > denom) { t = u = 0f; return false; }
        }
        else
        {
            if (numU > 0f || numU < denom) { t = u = 0f; return false; }
        }
        float invDenom = 1f / denom;
        t = numT * invDenom;
        u = numU * invDenom;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DistSq(PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        return (dx * dx) + (dy * dy);
    }
}

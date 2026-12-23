using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Vectors;

public static partial class PathOps
{
    private readonly record struct ContourInfo(int SegStart, int SegCount, RectF Bounds, bool IsConvex, bool IsPathB);
    private readonly record struct ContourSplit(int ContourIndex, int LocalSeg, float T, PointF Pt);
    private readonly record struct KeptChain(PointF Start, PointF End, int PoolStart, int PoolCount);

    private readonly struct ContourSplitComparer : IComparer<ContourSplit>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(ContourSplit a, ContourSplit b)
        {
            int c = a.ContourIndex.CompareTo(b.ContourIndex);
            if (c != 0) return c;
            c = a.LocalSeg.CompareTo(b.LocalSeg);
            return c != 0 ? c : a.T.CompareTo(b.T);
        }
    }

    private readonly struct SweepEntryComparer : IComparer<(float MinX, int ContourIdx, int LocalSeg)>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare((float MinX, int ContourIdx, int LocalSeg) a, (float MinX, int ContourIdx, int LocalSeg) b) =>
            a.MinX.CompareTo(b.MinX);
    }

    [ThreadStatic] private static List<ContourInfo>? t_contours;
    [ThreadStatic] private static List<ContourSplit>? t_contourSplits;
    [ThreadStatic] private static List<PointF>? t_chainPool;
    [ThreadStatic] private static List<KeptChain>? t_keptChains;
    [ThreadStatic] private static List<(float MinX, int ContourIdx, int LocalSeg)>? t_sweepA;
    [ThreadStatic] private static List<(float MinX, int ContourIdx, int LocalSeg)>? t_sweepB;

    /// <summary>
    /// 通用輪廓鏈傳播布林演算法（Contour-Chain Propagation）：
    /// 保持輪廓拓撲完整、僅於 AABB 重疊區求交點、每條連續邊界鏈僅執行一次纏繞測試（而非每條線段），
    /// 最後於 O(K) 鏈級別直接拼接成閉合輪廓。遇共線重疊邊則自動退回精確線段法。
    /// </summary>
    private static VectorPath OpContourChains(VectorPath pathA, VectorPath pathB, PathOp op, float tolerance)
    {
        List<Seg> segsA = t_segsA ??= new List<Seg>(128);
        List<Seg> segsB = t_segsB ??= new List<Seg>(128);
        List<ContourInfo> contours = t_contours ??= new List<ContourInfo>(16);
        contours.Clear();

        ExtractContoursWithBounds(pathA, tolerance, isPathB: false, segsA, contours, out RectF boundsA);
        RectF boundsB = default;
        if (op == PathOp.Simplify)
        {
            segsB.Clear();
        }
        else
        {
            ExtractContoursWithBounds(pathB, tolerance, isPathB: true, segsB, contours, out boundsB);
        }

        PathFillType resultFill = ResolveResultFillType(pathA.FillType, pathB.FillType, op);
        if (segsA.Count == 0 && segsB.Count == 0)
        {
            return new VectorPath { FillType = resultFill };
        }

        int contourCount = contours.Count;
        ReadOnlySpan<Seg> spanA = CollectionsMarshal.AsSpan(segsA);
        ReadOnlySpan<Seg> spanB = CollectionsMarshal.AsSpan(segsB);
        ReadOnlySpan<ContourInfo> cSpan = CollectionsMarshal.AsSpan(contours);

        List<ContourSplit> splits = t_contourSplits ??= new List<ContourSplit>(32);
        splits.Clear();

        // 1. 僅於重疊 AABB 之輪廓對收集交點；凸輪廓免自交檢測
        bool hasCollinearOverlap = false;
        for (int i = 0; i < contourCount && !hasCollinearOverlap; i++)
        {
            ContourInfo ci = cSpan[i];
            if (!ci.IsConvex)
            {
                ReadOnlySpan<Seg> cSegs = (ci.IsPathB ? spanB : spanA).Slice(ci.SegStart, ci.SegCount);
                if (!CollectIntraContourSplits(i, cSegs, splits))
                {
                    hasCollinearOverlap = true;
                    break;
                }
            }

            for (int j = i + 1; j < contourCount; j++)
            {
                ContourInfo cj = cSpan[j];
                if (!BoundsOverlap(ci.Bounds, cj.Bounds)) continue;

                float ovMinX = MathF.Max(ci.Bounds.Left, cj.Bounds.Left);
                float ovMinY = MathF.Max(ci.Bounds.Top, cj.Bounds.Top);
                float ovMaxX = MathF.Min(ci.Bounds.Right, cj.Bounds.Right);
                float ovMaxY = MathF.Min(ci.Bounds.Bottom, cj.Bounds.Bottom);

                ReadOnlySpan<Seg> sI = (ci.IsPathB ? spanB : spanA).Slice(ci.SegStart, ci.SegCount);
                ReadOnlySpan<Seg> sJ = (cj.IsPathB ? spanB : spanA).Slice(cj.SegStart, cj.SegCount);

                if (!CollectCrossContourSplits(i, sI, j, sJ, ovMinX, ovMinY, ovMaxX, ovMaxY, splits))
                {
                    hasCollinearOverlap = true;
                    break;
                }
            }
        }

        if (hasCollinearOverlap)
        {
            return OpSegmentFallback(segsA, boundsA, segsB, boundsB, pathA.FillType, pathB.FillType, op);
        }

        if (splits.Count > 1)
        {
            CollectionsMarshal.AsSpan(splits).Sort(default(ContourSplitComparer));
            int writeIdx = 1;
            for (int r = 1; r < splits.Count; r++)
            {
                ContourSplit prev = splits[writeIdx - 1];
                ContourSplit cur = splits[r];
                if (cur.ContourIndex == prev.ContourIndex &&
                    cur.LocalSeg == prev.LocalSeg &&
                    MathF.Abs(cur.T - prev.T) <= 1e-5f)
                {
                    continue;
                }
                splits[writeIdx++] = cur;
            }
            if (writeIdx < splits.Count) splits.RemoveRange(writeIdx, splits.Count - writeIdx);
        }

        using var indexA = new YStripIndex(segsA, boundsA);
        using var indexB = new YStripIndex(segsB, boundsB);

        List<PointF> pool = t_chainPool ??= new List<PointF>(256);
        List<KeptChain> keptChains = t_keptChains ??= new List<KeptChain>(32);
        pool.Clear();
        keptChains.Clear();

        PathFillType fillA = pathA.FillType;
        PathFillType fillB = pathB.FillType;
        ReadOnlySpan<ContourSplit> splitSpan = CollectionsMarshal.AsSpan(splits);
        int spIdx = 0;
        int spCount = splitSpan.Length;
        VectorPath? directResult = null;
        int totalOpenVerts = 0;

        // 2. 將每個輪廓依交點切為連續邊界鏈，每條鏈僅執行一次纏繞分類
        for (int ciIdx = 0; ciIdx < contourCount; ciIdx++)
        {
            ContourInfo ci = cSpan[ciIdx];
            ReadOnlySpan<Seg> cSegs = (ci.IsPathB ? spanB : spanA).Slice(ci.SegStart, ci.SegCount);
            int cStart = spIdx;
            while (spIdx < spCount && splitSpan[spIdx].ContourIndex == ciIdx) spIdx++;
            int k = spIdx - cStart;

            if (k == 0)
            {
                // 整圈無交點：選最長邊測試一次，若保留直接輸出閉合輪廓（免拼接）
                int rep = FindLongestSeg(cSegs);
                if (rep < 0) continue;
                int dir = ClassifyEdgeOrientation(cSegs[rep].A, cSegs[rep].B, in indexA, fillA, in indexB, fillB, op);
                if (dir == 0) continue;

                directResult ??= new VectorPath(segsA.Count + segsB.Count + 8, segsA.Count + segsB.Count + 8, resultFill);
                EmitWholeContour(directResult, cSegs, reverse: dir < 0);
                continue;
            }

            // 沿輪廓環切出 k 條連續鏈
            for (int s = 0; s < k; s++)
            {
                ContourSplit s0 = splitSpan[cStart + s];
                ContourSplit s1 = splitSpan[cStart + ((s + 1) % k)];
                int poolStart = pool.Count;
                float bestLenSq = -1f;
                PointF repA = default, repB = default;

                pool.Add(s0.Pt);
                if (s0.LocalSeg == s1.LocalSeg && MathF.Abs(s1.T - s0.T) <= 1e-5f && k > 1)
                {
                    pool.RemoveRange(poolStart, pool.Count - poolStart);
                    continue;
                }
                if (s0.LocalSeg == s1.LocalSeg && s0.T < s1.T)
                {
                    float dSq = DistSq(s0.Pt, s1.Pt);
                    if (dSq > 1e-8f)
                    {
                        repA = s0.Pt;
                        repB = s1.Pt;
                        bestLenSq = dSq;
                        pool.Add(s1.Pt);
                    }
                }
                else
                {
                    PointF prev = s0.Pt;
                    PointF end0 = cSegs[s0.LocalSeg].B;
                    if (DistSq(prev, end0) > 1e-8f)
                    {
                        UpdateRep(prev, end0, ref repA, ref repB, ref bestLenSq);
                        pool.Add(end0);
                        prev = end0;
                    }

                    int idx = (s0.LocalSeg + 1) % ci.SegCount;
                    int guard = 0;
                    while (idx != s1.LocalSeg && guard++ < ci.SegCount)
                    {
                        PointF nxt = cSegs[idx].B;
                        if (DistSq(prev, nxt) > 1e-8f)
                        {
                            UpdateRep(prev, nxt, ref repA, ref repB, ref bestLenSq);
                            pool.Add(nxt);
                            prev = nxt;
                        }
                        idx = (idx + 1) % ci.SegCount;
                    }

                    if (DistSq(prev, s1.Pt) > 1e-8f)
                    {
                        UpdateRep(prev, s1.Pt, ref repA, ref repB, ref bestLenSq);
                        pool.Add(s1.Pt);
                    }
                }

                int poolCount = pool.Count - poolStart;
                if (poolCount < 2 || bestLenSq < 1e-10f)
                {
                    pool.RemoveRange(poolStart, poolCount);
                    continue;
                }

                int dir = ClassifyEdgeOrientation(repA, repB, in indexA, fillA, in indexB, fillB, op);
                if (dir == 0)
                {
                    pool.RemoveRange(poolStart, poolCount);
                    continue;
                }

                if (dir < 0)
                {
                    ReverseSlice(CollectionsMarshal.AsSpan(pool).Slice(poolStart, poolCount));
                }

                PointF startPt = pool[poolStart];
                PointF endPt = pool[poolStart + poolCount - 1];
                keptChains.Add(new KeptChain(startPt, endPt, poolStart, poolCount));
                totalOpenVerts += poolCount;
            }
        }

        if (keptChains.Count == 0)
        {
            return directResult ?? new VectorPath { FillType = resultFill };
        }

        // 3. O(K) 鏈級別拼接（K 通常為 2..16）
        VectorPath result = directResult ?? new VectorPath(totalOpenVerts + 8, totalOpenVerts + 8, resultFill);
        result.EnsureCapacity(result.VerbCount + totalOpenVerts + keptChains.Count * 2, result.PointCount + totalOpenVerts);

        int kc = keptChains.Count;
        Span<bool> used = kc <= 256 ? stackalloc bool[kc] : new bool[kc];
        used.Clear();
        ReadOnlySpan<KeptChain> kcSpan = CollectionsMarshal.AsSpan(keptChains);
        ReadOnlySpan<PointF> pSpan = CollectionsMarshal.AsSpan(pool);

        for (int i = 0; i < kc; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            KeptChain first = kcSpan[i];
            PointF loopStart = first.Start;
            PointF curEnd = first.End;

            result.MoveTo(loopStart);
            for (int v = 1; v < first.PoolCount; v++)
            {
                result.LineTo(pSpan[first.PoolStart + v]);
            }

            int guard = 0;
            while (guard++ < kc && DistSq(curEnd, loopStart) > 1e-4f)
            {
                int best = -1;
                float bestDist = 1e-2f;
                for (int j = 0; j < kc; j++)
                {
                    if (used[j]) continue;
                    float d = DistSq(curEnd, kcSpan[j].Start);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = j;
                        if (d < 1e-7f) break;
                    }
                }
                if (best < 0) break;
                used[best] = true;
                KeptChain next = kcSpan[best];
                for (int v = 1; v < next.PoolCount; v++)
                {
                    PointF pt = pSpan[next.PoolStart + v];
                    if (v == next.PoolCount - 1 && DistSq(pt, loopStart) <= 1e-4f) break;
                    result.LineTo(pt);
                }
                curEnd = next.End;
            }
            result.Close();
        }

        return result;
    }

    private static bool CollectIntraContourSplits(int cIdx, ReadOnlySpan<Seg> segs, List<ContourSplit> splits)
    {
        int n = segs.Length;
        for (int i = 0; i < n; i++)
        {
            ref readonly Seg s1 = ref segs[i];
            for (int j = i + 2; j < n; j++)
            {
                if (i == 0 && j == n - 1) continue;
                ref readonly Seg s2 = ref segs[j];
                if (s1.MaxX < s2.MinX || s2.MaxX < s1.MinX || s1.MaxY < s2.MinY || s2.MaxY < s1.MinY) continue;
                if (ShareEndpoint(s1.A, s1.B, s2.A, s2.B)) continue;

                if (IsCollinearOverlap(s1, s2)) return false;
                if (TrySegmentIntersection(s1.A, s1.B, s2.A, s2.B, out float t1, out float t2))
                {
                    if (t1 > 1e-4f && t1 < 1f - 1e-4f && t2 > 1e-4f && t2 < 1f - 1e-4f)
                    {
                        PointF ip = new(s1.A.X + ((s1.B.X - s1.A.X) * t1), s1.A.Y + ((s1.B.Y - s1.A.Y) * t1));
                        splits.Add(new ContourSplit(cIdx, i, t1, ip));
                        splits.Add(new ContourSplit(cIdx, j, t2, ip));
                    }
                }
            }
        }
        return true;
    }

    private static bool CollectCrossContourSplits(
        int ciIdx, ReadOnlySpan<Seg> sI,
        int cjIdx, ReadOnlySpan<Seg> sJ,
        float ovMinX, float ovMinY, float ovMaxX, float ovMaxY,
        List<ContourSplit> splits)
    {
        List<(float MinX, int ContourIdx, int LocalSeg)> sweepA = t_sweepA ??= new List<(float, int, int)>(64);
        List<(float MinX, int ContourIdx, int LocalSeg)> sweepB = t_sweepB ??= new List<(float, int, int)>(64);
        sweepA.Clear();
        sweepB.Clear();

        for (int i = 0; i < sI.Length; i++)
        {
            ref readonly Seg s = ref sI[i];
            if (s.MaxX >= ovMinX && s.MinX <= ovMaxX && s.MaxY >= ovMinY && s.MinY <= ovMaxY)
                sweepA.Add((s.MinX, ciIdx, i));
        }
        if (sweepA.Count == 0) return true;

        for (int j = 0; j < sJ.Length; j++)
        {
            ref readonly Seg s = ref sJ[j];
            if (s.MaxX >= ovMinX && s.MinX <= ovMaxX && s.MaxY >= ovMinY && s.MinY <= ovMaxY)
                sweepB.Add((s.MinX, cjIdx, j));
        }
        if (sweepB.Count == 0) return true;

        Span<(float MinX, int ContourIdx, int LocalSeg)> sa = CollectionsMarshal.AsSpan(sweepA);
        Span<(float MinX, int ContourIdx, int LocalSeg)> sb = CollectionsMarshal.AsSpan(sweepB);
        sa.Sort(default(SweepEntryComparer));
        sb.Sort(default(SweepEntryComparer));

        int startB = 0;
        for (int ia = 0; ia < sa.Length; ia++)
        {
            int idxA = sa[ia].LocalSeg;
            ref readonly Seg a = ref sI[idxA];
            float aMinX = a.MinX;
            float aMaxX = a.MaxX;
            float aMinY = a.MinY;
            float aMaxY = a.MaxY;

            for (int ib = startB; ib < sb.Length; ib++)
            {
                if (sb[ib].MinX > aMaxX) break;
                int idxB = sb[ib].LocalSeg;
                ref readonly Seg b = ref sJ[idxB];
                if (b.MaxX < aMinX)
                {
                    if (ib == startB) startB++;
                    continue;
                }
                if (aMaxY < b.MinY || b.MaxY < aMinY) continue;
                if (IsCollinearOverlap(a, b)) return false;
                if (ShareEndpoint(a.A, a.B, b.A, b.B)) return false;

                if (TrySegmentIntersection(a.A, a.B, b.A, b.B, out float t1, out float t2))
                {
                    if (t1 <= 1e-4f || t1 >= 1f - 1e-4f || t2 <= 1e-4f || t2 >= 1f - 1e-4f)
                    {
                        // 交點恰落於頂點時退回精確線段切分處理
                        return false;
                    }
                    PointF ip = new(a.A.X + ((a.B.X - a.A.X) * t1), a.A.Y + ((a.B.Y - a.A.Y) * t1));
                    splits.Add(new ContourSplit(ciIdx, idxA, t1, ip));
                    splits.Add(new ContourSplit(cjIdx, idxB, t2, ip));
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCollinearOverlap(in Seg a, in Seg b)
    {
        float rX = a.B.X - a.A.X, rY = a.B.Y - a.A.Y;
        float sX = b.B.X - b.A.X, sY = b.B.Y - b.A.Y;
        float denom = (rX * sY) - (rY * sX);
        if (MathF.Abs(denom) >= 1e-6f) return false;
        float cross = ((b.A.X - a.A.X) * rY) - ((b.A.Y - a.A.Y) * rX);
        float lenSq = (rX * rX) + (rY * rY);
        return (cross * cross) <= 1e-6f * lenSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShareEndpoint(PointF a0, PointF a1, PointF b0, PointF b1) =>
        DistSq(a0, b0) <= 1e-7f || DistSq(a0, b1) <= 1e-7f ||
        DistSq(a1, b0) <= 1e-7f || DistSq(a1, b1) <= 1e-7f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BoundsOverlap(RectF a, RectF b) =>
        a.Right >= b.Left && b.Right >= a.Left && a.Bottom >= b.Top && b.Bottom >= a.Top;

    private static int ClassifyEdgeOrientation(
        PointF p0, PointF p1,
        in YStripIndex indexA, PathFillType fillA,
        in YStripIndex indexB, PathFillType fillB,
        PathOp op)
    {
        float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
        float lenSq = (dx * dx) + (dy * dy);
        if (lenSq < 1e-10f) return 0;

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
            if (!bL && !bR) return 0;
            indexA.ContainsPointPair(left, right, fillA, out bool aL, out bool aR);
            inLeft = bL && !aL;
            inRight = bR && !aR;
        }
        else
        {
            indexA.ContainsPointPair(left, right, fillA, out bool aL, out bool aR);
            if (op == PathOp.Union && aL && aR) return 0;
            if (op is PathOp.Intersect or PathOp.Difference && !aL && !aR) return 0;
            indexB.ContainsPointPair(left, right, fillB, out bool bL, out bool bR);
            switch (op)
            {
                case PathOp.Union: inLeft = aL || bL; inRight = aR || bR; break;
                case PathOp.Intersect: inLeft = aL && bL; inRight = aR && bR; break;
                case PathOp.Difference: inLeft = aL && !bL; inRight = aR && !bR; break;
                default: inLeft = aL ^ bL; inRight = aR ^ bR; break;
            }
        }

        if (inLeft == inRight) return 0;
        return inLeft ? 1 : -1;
    }

    private static void ExtractContoursWithBounds(
        VectorPath path,
        float tolerance,
        bool isPathB,
        List<Seg> segs,
        List<ContourInfo> contours,
        out RectF totalBounds)
    {
        segs.Clear();
        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> flatContours = t_flatContours ??= new List<(int, int, bool)>(8);
        path.FlattenInto(tolerance, flatPts, flatContours);

        ReadOnlySpan<PointF> ptSpan = CollectionsMarshal.AsSpan(flatPts);
        float totMinX = float.MaxValue, totMinY = float.MaxValue, totMaxX = float.MinValue, totMaxY = float.MinValue;

        for (int c = 0; c < flatContours.Count; c++)
        {
            (int start, int count, _) = flatContours[c];
            if (count < 2) continue;
            int segStart = segs.Count;
            float cMinX = float.MaxValue, cMinY = float.MaxValue, cMaxX = float.MinValue, cMaxY = float.MinValue;

            int end = start + count - 1;
            for (int i = start; i < end; i++)
            {
                PointF a = ptSpan[i], b = ptSpan[i + 1];
                if (DistSq(a, b) > 1e-6f) AddSeg(segs, a, b, ref cMinX, ref cMinY, ref cMaxX, ref cMaxY);
            }
            PointF last = ptSpan[end], first = ptSpan[start];
            if (DistSq(last, first) > 1e-6f) AddSeg(segs, last, first, ref cMinX, ref cMinY, ref cMaxX, ref cMaxY);

            int segCount = segs.Count - segStart;
            if (segCount < 3)
            {
                segs.RemoveRange(segStart, segCount);
                continue;
            }

            if (cMinX < totMinX) totMinX = cMinX;
            if (cMaxX > totMaxX) totMaxX = cMaxX;
            if (cMinY < totMinY) totMinY = cMinY;
            if (cMaxY > totMaxY) totMaxY = cMaxY;

            bool convex = CheckContourConvex(CollectionsMarshal.AsSpan(segs).Slice(segStart, segCount));
            contours.Add(new ContourInfo(segStart, segCount, new RectF(cMinX, cMinY, cMaxX - cMinX, cMaxY - cMinY), convex, isPathB));
        }

        totalBounds = segs.Count > 0 ? new RectF(totMinX, totMinY, totMaxX - totMinX, totMaxY - totMinY) : RectF.Empty;
    }

    /// <summary>O(N) 凸性檢測：同時檢查外積同號與 X 方向反轉次數 ≤ 2（排除五角星等自交輪廓）。</summary>
    private static bool CheckContourConvex(ReadOnlySpan<Seg> segs)
    {
        int n = segs.Length;
        if (n < 3) return false;
        int sign = 0;
        int xDir = 0;
        int xFlips = 0;
        int firstXDir = 0;

        for (int i = 0; i < n; i++)
        {
            ref readonly Seg s0 = ref segs[i];
            ref readonly Seg s1 = ref segs[(i + 1) % n];
            float d0x = s0.B.X - s0.A.X, d0y = s0.B.Y - s0.A.Y;
            float d1x = s1.B.X - s1.A.X, d1y = s1.B.Y - s1.A.Y;
            float cross = (d0x * d1y) - (d0y * d1x);
            if (MathF.Abs(cross) > 1e-5f)
            {
                int curSign = cross > 0f ? 1 : -1;
                if (sign == 0) sign = curSign;
                else if (sign != curSign) return false;
            }

            if (MathF.Abs(d0x) > 1e-5f)
            {
                int curX = d0x > 0f ? 1 : -1;
                if (firstXDir == 0) firstXDir = curX;
                else if (xDir != curX) xFlips++;
                xDir = curX;
                if (xFlips > 2) return false;
            }
        }
        if (firstXDir != 0 && xDir != firstXDir) xFlips++;
        return sign != 0 && xFlips <= 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateRep(PointF a, PointF b, ref PointF repA, ref PointF repB, ref float bestLenSq)
    {
        float dSq = DistSq(a, b);
        if (dSq > bestLenSq)
        {
            bestLenSq = dSq;
            repA = a;
            repB = b;
        }
    }

    private static int FindLongestSeg(ReadOnlySpan<Seg> segs)
    {
        int best = -1;
        float bestSq = 1e-10f;
        for (int i = 0; i < segs.Length; i++)
        {
            float dSq = DistSq(segs[i].A, segs[i].B);
            if (dSq > bestSq) { bestSq = dSq; best = i; }
        }
        return best;
    }

    private static void EmitWholeContour(VectorPath dst, ReadOnlySpan<Seg> segs, bool reverse)
    {
        int n = segs.Length;
        dst.EnsureCapacity(dst.VerbCount + n + 1, dst.PointCount + n);
        if (!reverse)
        {
            dst.MoveTo(segs[0].A);
            for (int i = 0; i < n - 1; i++) dst.LineTo(segs[i].B);
        }
        else
        {
            dst.MoveTo(segs[n - 1].B);
            for (int i = n - 1; i > 0; i--) dst.LineTo(segs[i].A);
        }
        dst.Close();
    }

    private static void ReverseSlice(Span<PointF> span)
    {
        int i = 0, j = span.Length - 1;
        while (i < j)
        {
            (span[i], span[j]) = (span[j], span[i]);
            i++;
            j--;
        }
    }
}

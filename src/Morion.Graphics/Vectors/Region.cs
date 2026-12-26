using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Vectors;

public enum RegionOp : byte
{
    Difference = 0,
    Intersect = 1,
    Union = 2,
    Xor = 3,
    ReverseDifference = 4,
    Replace = 5
}

/// <summary>
/// 整數矩形區域集合與布林運算（對標 <c>SKRegion</c>），以正規化 Y-Band 水平區間列表示，
/// 實現 <c>O(N + M)</c> 雙指標線性掃描合併與 <c>O(log N)</c> 二分包含檢測。
/// 單一矩形直接內聯於 <see cref="Bounds"/>（零陣列配置）。
/// </summary>
public sealed class Region : IDisposable
{
    [ThreadStatic]
    private static RectI[]? t_scratchBuf;

    private RectI[] _rects = [];
    private int _count;
    private RectI _bounds = RectI.Empty;
    private bool _pooled;

    public Region() { }

    public Region(RectI rect) => SetRect(rect);

    public Region(Region other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int count = other._count;
        _count = count;
        _bounds = other._bounds;
        if (count > 1)
        {
            EnsureCapacity(count);
            other._rects.AsSpan(0, count).CopyTo(_rects);
        }
    }

    public void Dispose()
    {
        if (_pooled && _rects.Length > 0)
        {
            ArrayPool<RectI>.Shared.Return(_rects);
            _rects = [];
            _pooled = false;
        }
        _count = 0;
        _bounds = RectI.Empty;
    }

    public bool IsEmpty => _count == 0;
    public RectI Bounds => _bounds;

    public IReadOnlyList<RectI> Rects
    {
        get
        {
            if (_count == 0) return [];
            if (_count == 1) return [_bounds];
            return _rects.AsSpan(0, _count).ToArray();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<RectI> AsRectsSpan() => GetRectsSpan();

    internal static Region FromSerializedRects(ReadOnlySpan<RectI> rects)
    {
        var reg = new Region();
        if (rects.IsEmpty) return reg;
        if (rects.Length == 1)
        {
            reg.SetRect(rects[0]);
            return reg;
        }

        bool canonical = true;
        int prevTop = int.MinValue, prevBot = int.MinValue, prevRight = int.MinValue;
        int minL = int.MaxValue, minT = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
        for (int i = 0; i < rects.Length; i++)
        {
            RectI r = rects[i];
            if (r.IsEmpty) { canonical = false; break; }
            if (i > 0)
            {
                if (r.Top == prevTop)
                {
                    if (r.Bottom != prevBot || r.Left <= prevRight) { canonical = false; break; }
                }
                else if (r.Top < prevBot)
                {
                    canonical = false;
                    break;
                }
            }
            prevTop = r.Top;
            prevBot = r.Bottom;
            prevRight = r.Right;
            if (r.Left < minL) minL = r.Left;
            if (r.Top < minT) minT = r.Top;
            if (r.Right > maxR) maxR = r.Right;
            if (r.Bottom > maxB) maxB = r.Bottom;
        }

        if (canonical)
        {
            reg.EnsureCapacity(rects.Length);
            rects.CopyTo(reg._rects);
            reg._count = rects.Length;
            reg._bounds = new RectI(minL, minT, maxR - minL, maxB - minT);
            return reg;
        }

        for (int i = 0; i < rects.Length; i++)
        {
            reg.Op(rects[i], RegionOp.Union);
        }
        return reg;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<RectI> GetRectsSpan()
    {
        if (_count == 0) return [];
        if (_count == 1) return MemoryMarshal.CreateReadOnlySpan(ref _bounds, 1);
        return _rects.AsSpan(0, _count);
    }

    public void SetEmpty()
    {
        _count = 0;
        _bounds = RectI.Empty;
    }

    public void SetRect(RectI rect)
    {
        if (!rect.IsEmpty)
        {
            _count = 1;
            _bounds = rect;
        }
        else
        {
            _count = 0;
            _bounds = RectI.Empty;
        }
    }

    public bool Contains(int x, int y)
    {
        if (_count == 0 || !_bounds.Contains(x, y)) return false;
        if (_count == 1) return true;

        ReadOnlySpan<RectI> span = _rects.AsSpan(0, _count);
        // 二分搜尋找到最後一個滿足 Top <= y 的位置，再在該水平帶中檢索 X
        int lo = 0, hi = span.Length - 1, bandLast = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (span[mid].Top <= y)
            {
                bandLast = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (bandLast < 0 || y >= span[bandLast].Bottom) return false;

        int bandTop = span[bandLast].Top;
        int i = bandLast;
        while (i >= 0 && span[i].Top == bandTop)
        {
            RectI r = span[i];
            if (x >= r.Right) return false;
            if (x >= r.Left) return true;
            i--;
        }
        return false;
    }

    public bool Intersects(RectI rect)
    {
        if (_count == 0 || rect.IsEmpty || _bounds.Intersect(rect).IsEmpty) return false;
        if (_count == 1) return true;

        ReadOnlySpan<RectI> span = _rects.AsSpan(0, _count);
        int rTop = rect.Top, rBot = rect.Bottom, rLeft = rect.Left, rRight = rect.Right;
        for (int i = 0; i < span.Length; i++)
        {
            RectI cur = span[i];
            if (cur.Top >= rBot) break;
            if (cur.Bottom <= rTop) continue;
            if (cur.Right > rLeft && cur.Left < rRight) return true;
        }
        return false;
    }

    public bool Op(RectI rect, RegionOp op)
    {
        if (rect.IsEmpty)
            return OpCore([], RectI.Empty, op);
        return OpCore(MemoryMarshal.CreateReadOnlySpan(ref rect, 1), rect, op);
    }

    public bool Op(Region other, RegionOp op)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other))
        {
            switch (op)
            {
                case RegionOp.Difference:
                case RegionOp.ReverseDifference:
                case RegionOp.Xor:
                    SetEmpty();
                    return false;
                default:
                    return !IsEmpty;
            }
        }
        return OpCore(other.GetRectsSpan(), other._bounds, op);
    }

    public VectorPath ToPath()
    {
        var path = new VectorPath { FillType = PathFillType.Winding };
        ReadOnlySpan<RectI> span = GetRectsSpan();
        for (int i = 0; i < span.Length; i++)
            path.AddRect(span[i].ToRectF());
        return path;
    }

    private bool OpCore(ReadOnlySpan<RectI> b, RectI bBounds, RegionOp op)
    {
        if (op == RegionOp.Replace)
        {
            CopyIntoRects(b, bBounds);
            return !IsEmpty;
        }

        if (b.IsEmpty)
        {
            if (op is RegionOp.Intersect or RegionOp.ReverseDifference)
                SetEmpty();
            return !IsEmpty;
        }

        if (_count == 0)
        {
            if (op is RegionOp.Union or RegionOp.Xor or RegionOp.ReverseDifference)
                CopyIntoRects(b, bBounds);
            return !IsEmpty;
        }

        // 外框完全不相交的 O(1) 快速路徑
        bool boundsOverlap = _bounds.Left < bBounds.Right && _bounds.Right > bBounds.Left &&
                             _bounds.Top < bBounds.Bottom && _bounds.Bottom > bBounds.Top;
        if (!boundsOverlap)
        {
            switch (op)
            {
                case RegionOp.Intersect:
                    SetEmpty();
                    return false;
                case RegionOp.Difference:
                    return true;
                case RegionOp.ReverseDifference:
                    CopyIntoRects(b, bBounds);
                    return true;
            }
        }

        ReadOnlySpan<RectI> a = GetRectsSpan();
        RectI[] dst = t_scratchBuf ??= new RectI[64];
        int dstCount = 0;

        int iA = 0, iB = 0;
        int prevBandStart = -1;
        int prevBandBot = int.MinValue;

        bool keepAOnly = op is RegionOp.Union or RegionOp.Difference or RegionOp.Xor;
        bool keepBOnly = op is RegionOp.Union or RegionOp.ReverseDifference or RegionOp.Xor;

        int curY;
        if (b.Length == 1)
        {
            int bTop = b[0].Top;
            int prefixEnd = 0;
            while (prefixEnd < a.Length && a[prefixEnd].Bottom <= bTop) prefixEnd++;
            if (prefixEnd > 0)
            {
                if (keepAOnly)
                {
                    EnsureScratch(ref dst, prefixEnd);
                    a[..prefixEnd].CopyTo(dst.AsSpan(0, prefixEnd));
                    dstCount = prefixEnd;
                    int lastTop = a[prefixEnd - 1].Top;
                    prevBandBot = a[prefixEnd - 1].Bottom;
                    prevBandStart = prefixEnd - 1;
                    while (prevBandStart > 0 && a[prevBandStart - 1].Top == lastTop) prevBandStart--;
                }
                iA = prefixEnd;
            }
            curY = iA < a.Length ? Math.Min(a[iA].Top, bTop) : bTop;
        }
        else
        {
            curY = Math.Min(a[0].Top, b[0].Top);
        }

        int endA = FindBandEnd(a, iA);
        int endB = FindBandEnd(b, iB);

        while (iA < a.Length || iB < b.Length)
        {
            while (iA < a.Length && a[iA].Bottom <= curY)
            {
                iA = endA;
                if (iA < a.Length) endA = FindBandEnd(a, iA);
            }
            while (iB < b.Length && b[iB].Bottom <= curY)
            {
                iB = endB;
                if (iB < b.Length) endB = FindBandEnd(b, iB);
            }

            if (iA >= a.Length && iB >= b.Length) break;

            if (iB >= b.Length)
            {
                if (!keepAOnly) break;
                if (a[iA].Top >= curY)
                {
                    int bandTop = a[iA].Top;
                    int bandBot = a[iA].Bottom;
                    int sufBandStart = dstCount;
                    int bandHeight = bandBot - bandTop;
                    for (int k = iA; k < endA; k++)
                        AddScratch(ref dst, ref dstCount, new RectI(a[k].Left, bandTop, a[k].Width, bandHeight));
                    if (dstCount > sufBandStart)
                        CoalesceWithPreviousBand(dst, ref dstCount, ref prevBandStart, ref prevBandBot, sufBandStart, bandTop, bandBot);
                    if (endA < a.Length)
                    {
                        int rem = a.Length - endA;
                        EnsureScratch(ref dst, dstCount + rem);
                        a[endA..].CopyTo(dst.AsSpan(dstCount, rem));
                        dstCount += rem;
                    }
                    break;
                }
            }

            bool hasA = iA < a.Length && a[iA].Top <= curY;
            bool hasB = iB < b.Length && b[iB].Top <= curY;

            if (!hasA && !hasB)
            {
                int nextA = iA < a.Length ? a[iA].Top : int.MaxValue;
                int nextB = iB < b.Length ? b[iB].Top : int.MaxValue;
                curY = Math.Min(nextA, nextB);
                continue;
            }

            int nextY = int.MaxValue;
            if (hasA) nextY = Math.Min(nextY, a[iA].Bottom);
            else if (iA < a.Length) nextY = Math.Min(nextY, a[iA].Top);

            if (hasB) nextY = Math.Min(nextY, b[iB].Bottom);
            else if (iB < b.Length) nextY = Math.Min(nextY, b[iB].Top);

            int bandStart = dstCount;
            int height = nextY - curY;

            if (hasA && !hasB)
            {
                if (keepAOnly)
                {
                    for (int k = iA; k < endA; k++)
                        AddScratch(ref dst, ref dstCount, new RectI(a[k].Left, curY, a[k].Width, height));
                }
            }
            else if (!hasA && hasB)
            {
                if (keepBOnly)
                {
                    for (int k = iB; k < endB; k++)
                        AddScratch(ref dst, ref dstCount, new RectI(b[k].Left, curY, b[k].Width, height));
                }
            }
            else
            {
                MergeBandX(a[iA..endA], b[iB..endB], curY, height, op, ref dst, ref dstCount);
            }

            if (dstCount > bandStart)
                CoalesceWithPreviousBand(dst, ref dstCount, ref prevBandStart, ref prevBandBot, bandStart, curY, nextY);

            curY = nextY;
        }

        if (dst.Length <= 16_384)
            t_scratchBuf = dst;
        CopyScratchToRectsAndRecomputeBounds(dst, dstCount);
        return !IsEmpty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureScratch(ref RectI[] buf, int needed)
    {
        if (needed <= buf.Length) return;
        if (needed > (1 << 30)) throw new InvalidOperationException("Region scratch buffer exceeds maximum supported size.");
        int newCap = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)needed));
        Array.Resize(ref buf, newCap);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddScratch(ref RectI[] buf, ref int count, RectI item)
    {
        if ((uint)count >= (uint)buf.Length)
            Array.Resize(ref buf, Math.Max(64, buf.Length * 2));
        buf[count++] = item;
    }

    private static int FindBandEnd(ReadOnlySpan<RectI> rects, int start)
    {
        if (start >= rects.Length) return rects.Length;
        int top = rects[start].Top;
        int i = start + 1;
        while (i < rects.Length && rects[i].Top == top) i++;
        return i;
    }

    private static void MergeBandX(
        ReadOnlySpan<RectI> bandA,
        ReadOnlySpan<RectI> bandB,
        int y,
        int height,
        RegionOp op,
        ref RectI[] dst,
        ref int dstCount)
    {
        int pa = 0, pb = 0;
        bool inA = false, inB = false;
        int prevX = Math.Min(bandA[0].Left, bandB[0].Left);
        bool hasRun = false;
        int runStart = 0;

        while (pa < bandA.Length || pb < bandB.Length)
        {
            int xA = pa < bandA.Length ? (inA ? bandA[pa].Right : bandA[pa].Left) : int.MaxValue;
            int xB = pb < bandB.Length ? (inB ? bandB[pb].Right : bandB[pb].Left) : int.MaxValue;
            int nextX = Math.Min(xA, xB);

            if (nextX > prevX)
            {
                bool keep = op switch
                {
                    RegionOp.Union => inA || inB,
                    RegionOp.Intersect => inA && inB,
                    RegionOp.Difference => inA && !inB,
                    RegionOp.ReverseDifference => !inA && inB,
                    RegionOp.Xor => inA ^ inB,
                    _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported RegionOp.")
                };

                if (keep)
                {
                    if (!hasRun)
                    {
                        hasRun = true;
                        runStart = prevX;
                    }
                }
                else if (hasRun)
                {
                    AddScratch(ref dst, ref dstCount, new RectI(runStart, y, prevX - runStart, height));
                    hasRun = false;
                }
            }

            if (xA == nextX)
            {
                if (inA) { inA = false; pa++; }
                else { inA = true; }
            }
            if (xB == nextX)
            {
                if (inB) { inB = false; pb++; }
                else { inB = true; }
            }
            prevX = nextX;
        }

        if (hasRun)
            AddScratch(ref dst, ref dstCount, new RectI(runStart, y, prevX - runStart, height));
    }

    private static void CoalesceWithPreviousBand(
        RectI[] dst,
        ref int dstCount,
        ref int prevBandStart,
        ref int prevBandBot,
        int bandStart,
        int curY,
        int nextY)
    {
        int curCount = dstCount - bandStart;
        if (prevBandStart >= 0 && prevBandBot == curY && (bandStart - prevBandStart) == curCount)
        {
            bool identical = true;
            for (int i = 0; i < curCount; i++)
            {
                if (dst[prevBandStart + i].Left != dst[bandStart + i].Left ||
                    dst[prevBandStart + i].Width != dst[bandStart + i].Width)
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                int prevTop = dst[prevBandStart].Top;
                int mergedHeight = nextY - prevTop;
                for (int i = 0; i < curCount; i++)
                {
                    RectI r = dst[prevBandStart + i];
                    dst[prevBandStart + i] = new RectI(r.Left, prevTop, r.Width, mergedHeight);
                }
                dstCount = bandStart;
                prevBandBot = nextY;
                return;
            }
        }

        prevBandStart = bandStart;
        prevBandBot = nextY;
    }

    private void EnsureCapacity(int count)
    {
        if (_rects.Length >= count) return;
        int newCap = Math.Max(32, (int)BitOperations.RoundUpToPowerOf2((uint)count));
        RectI[] newBuf = ArrayPool<RectI>.Shared.Rent(newCap);
        if (_pooled && _rects.Length > 0)
        {
            ArrayPool<RectI>.Shared.Return(_rects);
        }
        _rects = newBuf;
        _pooled = true;
    }

    private void CopyIntoRects(ReadOnlySpan<RectI> src, RectI srcBounds)
    {
        int count = src.Length;
        if (count == 0)
        {
            _count = 0;
            _bounds = RectI.Empty;
            return;
        }
        if (count == 1)
        {
            _count = 1;
            _bounds = src[0];
            return;
        }
        EnsureCapacity(count);
        src.CopyTo(_rects.AsSpan(0, count));
        _count = count;
        _bounds = srcBounds;
    }

    private void CopyScratchToRectsAndRecomputeBounds(RectI[] scratch, int count)
    {
        if (count == 0)
        {
            _count = 0;
            _bounds = RectI.Empty;
            return;
        }
        if (count == 1)
        {
            _count = 1;
            _bounds = scratch[0];
            return;
        }

        EnsureCapacity(count);
        scratch.AsSpan(0, count).CopyTo(_rects.AsSpan(0, count));
        _count = count;

        int minX = int.MaxValue, maxX = int.MinValue;
        int minY = scratch[0].Top;
        int maxY = scratch[count - 1].Bottom;
        for (int i = 0; i < count; i++)
        {
            RectI r = scratch[i];
            if (r.Left < minX) minX = r.Left;
            if (r.Right > maxX) maxX = r.Right;
        }
        _bounds = new RectI(minX, minY, maxX - minX, maxY - minY);
    }
}

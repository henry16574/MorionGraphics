using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Vectors;

/// <summary>將向量路徑依筆畫寬度、端點帽蓋 (<see cref="StrokeCap"/>)、轉角接頭 (<see cref="StrokeJoin"/>) 與虛線樣式展開為實心幾何輪廓（對應 <c>SKPaint.GetFillPath</c>）。</summary>
public static class PathStroker
{
    private static readonly float[] RoundCapCos =
    [
        0.92387953f, 0.70710678f, 0.38268343f, 0f, -0.38268343f, -0.70710678f, -0.92387953f, -1f
    ];
    private static readonly float[] RoundCapSin =
    [
        0.38268343f, 0.70710678f, 0.92387953f, 1f, 0.92387953f, 0.70710678f, 0.38268343f, 0f
    ];
    [ThreadStatic]
    private static List<PointF>? t_flatPts;
    [ThreadStatic]
    private static List<(int Start, int Count, bool IsClosed)>? t_flatContours;
    [ThreadStatic]
    private static List<PointF>? t_cleanPts;
    [ThreadStatic]
    private static List<PointF>? t_leftSide;
    [ThreadStatic]
    private static List<PointF>? t_rightSide;
    [ThreadStatic]
    private static VectorPath? t_dashScratch;

    public static VectorPath StrokeToFillPath(VectorPath source, in Stroke stroke, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = new VectorPath { FillType = PathFillType.Winding };
        StrokeToFillPathInto(source, in stroke, result, tolerance);
        return result;
    }

    public static void StrokeToFillPathInto(VectorPath source, in Stroke stroke, VectorPath result, float tolerance = 0.25f)
    {
        ArgumentNullException.ThrowIfNull(source);
        result.Reset();
        result.FillType = PathFillType.Winding;
        if (source.IsEmpty || stroke.Width <= 0f) return;
        VectorPath working = (stroke.DashPattern is { Length: > 0 } || stroke.IsDashed) ? ApplyDashToScratch(source, in stroke, tolerance) : source;
        float halfW = stroke.Width * 0.5f;
        float miterLimit = MathF.Max(1f, stroke.MiterLimit);
        List<PointF> flatPts = t_flatPts ??= new List<PointF>(256);
        List<(int Start, int Count, bool IsClosed)> contours = t_flatContours ??= new List<(int, int, bool)>(16);
        working.FlattenInto(tolerance, flatPts, contours);

        for (int c = 0; c < contours.Count; c++)
        {
            (int start, int count, bool isClosed) = contours[c];
            StrokeContourRange(flatPts, start, count, isClosed, halfW, stroke.Cap, stroke.Join, miterLimit, result);
        }
    }

    private static void StrokeContourRange(
        List<PointF> raw,
        int start,
        int count,
        bool isClosed,
        float halfW,
        StrokeCap cap,
        StrokeJoin join,
        float miterLimit,
        VectorPath dst)
    {
        if (count == 0) return;

        // 移除連續重複點（重用執行緒本地暫存列表避免 Heap 配置）
        ReadOnlySpan<PointF> rawSpan = CollectionsMarshal.AsSpan(raw).Slice(start, count);
        bool clean = true;
        for (int i = 1; i < rawSpan.Length; i++) { if (DistSq(rawSpan[i - 1], rawSpan[i]) <= 1e-6f) { clean = false; break; } }
        ReadOnlySpan<PointF> ptSpan;
        if (clean) { ptSpan = (isClosed && rawSpan.Length > 1 && DistSq(rawSpan[0], rawSpan[^1]) <= 1e-6f) ? rawSpan.Slice(0, rawSpan.Length - 1) : rawSpan; }
        else { List<PointF> pts = t_cleanPts ??= new List<PointF>(128); pts.Clear(); for (int i = 0; i < rawSpan.Length; i++) { PointF rp = rawSpan[i]; if (pts.Count == 0 || DistSq(pts[^1], rp) > 1e-6f) pts.Add(rp); } if (isClosed && pts.Count > 1 && DistSq(pts[0], pts[^1]) <= 1e-6f) pts.RemoveAt(pts.Count - 1); ptSpan = CollectionsMarshal.AsSpan(pts); }
        if (ptSpan.IsEmpty) return;
        if (ptSpan.Length == 1) { AddPointCap(ptSpan[0], halfW, cap, dst); return; }
        int ptCount = ptSpan.Length; int segCount = isClosed ? ptCount : ptCount - 1;
        List<PointF> leftSide = t_leftSide ??= new List<PointF>(256); List<PointF> rightSide = t_rightSide ??= new List<PointF>(256);
        leftSide.Clear(); rightSide.Clear();
        PointF firstT = default, firstN = default;
        PointF prevT = default, prevN = default;

        for (int i = 0; i < segCount; i++)
        {
            PointF a = ptSpan[i];
            int nextIdx = i + 1;
            if (nextIdx == ptCount) nextIdx = 0;
            PointF b = ptSpan[nextIdx];
            (PointF tx, PointF nx) = DirAndNormal(a, b);
            float ox = nx.X * halfW;
            float oy = nx.Y * halfW;
            PointF l1 = new(b.X + ox, b.Y + oy);
            PointF r1 = new(b.X - ox, b.Y - oy);

            if (i == 0)
            {
                firstT = tx;
                firstN = nx;
                leftSide.Add(new PointF(a.X + ox, a.Y + oy));
                rightSide.Add(new PointF(a.X - ox, a.Y - oy));
            }
            else
            {
                AddJoin(a, prevT, prevN, tx, nx, halfW, join, miterLimit, leftSide, rightSide);
            }

            leftSide.Add(l1);
            rightSide.Add(r1);
            prevT = tx;
            prevN = nx;
        }

        if (isClosed)
        {
            AddJoin(ptSpan[0], prevT, prevN, firstT, firstN, halfW, join, miterLimit, leftSide, rightSide);

            int totalEmit = leftSide.Count + rightSide.Count;
            dst.EnsureCapacity(dst.VerbCount + totalEmit + 4, dst.PointCount + totalEmit);
            EmitClosedRing(leftSide, reverse: false, dst);
            EmitClosedRing(rightSide, reverse: true, dst);
            return;
        }

        // 開放路徑：左緣前進 -> 終點端帽 -> 右緣反向 -> 起點端帽
        int capPts = cap == StrokeCap.Round ? 16 : (cap == StrokeCap.Square ? 4 : 2);
        int openTotal = leftSide.Count + rightSide.Count + capPts;
        dst.EnsureCapacity(dst.VerbCount + openTotal + 2, dst.PointCount + openTotal);

        ReadOnlySpan<PointF> leftSpan = CollectionsMarshal.AsSpan(leftSide);
        ReadOnlySpan<PointF> rightSpan = CollectionsMarshal.AsSpan(rightSide);

        dst.MoveTo(leftSpan[0]);
        dst.LineToBatch(leftSpan.Slice(1));

        AppendCapArc(ptSpan[^1], prevT, prevN, halfW, cap, dst);

        dst.LineToBatchReversed(rightSpan);

        AppendCapArc(ptSpan[0], new PointF(-firstT.X, -firstT.Y), new PointF(-firstN.X, -firstN.Y), halfW, cap, dst);
        dst.Close();
    }

    private static void AddJoin(
        PointF corner,
        PointF t0, PointF n0,
        PointF t1, PointF n1,
        float halfW,
        StrokeJoin join,
        float miterLimit,
        List<PointF> leftSide,
        List<PointF> rightSide)
    {
        float cross = (t0.X * t1.Y) - (t0.Y * t1.X);
        float dot = Math.Clamp((t0.X * t1.X) + (t0.Y * t1.Y), -1f, 1f);
        if (MathF.Abs(cross) < 1e-4f && dot > 0.999f) return;

        bool outerIsRight = cross > 0f;
        List<PointF> outerList = outerIsRight ? rightSide : leftSide;
        List<PointF> innerList = outerIsRight ? leftSide : rightSide;
        float sign = outerIsRight ? -1f : 1f;

        float outN0x = n0.X * sign, outN0y = n0.Y * sign;
        float outN1x = n1.X * sign, outN1y = n1.Y * sign;
        PointF p1 = new(corner.X + (outN1x * halfW), corner.Y + (outN1y * halfW));

        innerList.Add(new PointF(corner.X - (outN1x * halfW), corner.Y - (outN1y * halfW)));

        if (join == StrokeJoin.Round)
        {
            // 微小曲率折線點（< 5°）：直接接續外緣點，誤差 < 0.004 * halfW 且省去所有三角函數運算
            if (dot >= 0.996f)
            {
                outerList.Add(p1);
                return;
            }

            // 小角度轉彎（5°..15°）：單一中點正規化向量免去 Atan2/Sin/Cos
            if (dot >= 0.965f)
            {
                float mx = outN0x + outN1x;
                float my = outN0y + outN1y;
                float mLen = MathF.Sqrt((mx * mx) + (my * my));
                if (mLen > 1e-5f)
                {
                    float invM = halfW / mLen;
                    outerList.Add(new PointF(corner.X + (mx * invM), corner.Y + (my * invM)));
                }
                outerList.Add(p1);
                return;
            }

            // 一般角度圓角：以單次 Acos + 增量旋轉矩陣取代每步 Sin/Cos
            float absDa = MathF.Acos(dot);
            float da = outerIsRight ? absDa : -absDa;
            int steps = Math.Max(2, (int)MathF.Ceiling(absDa / (MathF.PI / 8f)));
            (float sinS, float cosS) = MathF.SinCos(da / steps);
            float rx = outN0x * halfW;
            float ry = outN0y * halfW;
            for (int s = 1; s < steps; s++)
            {
                float nrx = (rx * cosS) - (ry * sinS);
                float nry = (rx * sinS) + (ry * cosS);
                rx = nrx;
                ry = nry;
                outerList.Add(new PointF(corner.X + rx, corner.Y + ry));
            }
            outerList.Add(p1);
            return;
        }

        if (join == StrokeJoin.Miter)
        {
            float halfAngleCos = MathF.Sqrt(MathF.Max(0f, (1f + dot) * 0.5f));
            float miterRatio = halfAngleCos > 1e-4f ? 1f / halfAngleCos : float.MaxValue;
            if (miterRatio <= miterLimit)
            {
                float avgX = outN0x + outN1x, avgY = outN0y + outN1y;
                float avgLen = MathF.Sqrt((avgX * avgX) + (avgY * avgY));
                if (avgLen > 1e-5f)
                {
                    float scale = (halfW * miterRatio) / avgLen;
                    outerList.Add(new PointF(corner.X + (avgX * scale), corner.Y + (avgY * scale)));
                    outerList.Add(p1);
                    return;
                }
            }
        }

        // Bevel 或 Miter 超出限制退化為 Bevel
        outerList.Add(new PointF(corner.X + (outN0x * halfW), corner.Y + (outN0y * halfW)));
        outerList.Add(p1);
    }

    private static void AppendCapArc(PointF center, PointF tangent, PointF normal, float halfW, StrokeCap cap, VectorPath dst)
    {
        if (cap == StrokeCap.Butt)
        {
            dst.LineTo(center.X - (normal.X * halfW), center.Y - (normal.Y * halfW));
            return;
        }

        if (cap == StrokeCap.Square)
        {
            dst.LineTo(center.X + (normal.X * halfW) + (tangent.X * halfW), center.Y + (normal.Y * halfW) + (tangent.Y * halfW));
            dst.LineTo(center.X - (normal.X * halfW) + (tangent.X * halfW), center.Y - (normal.Y * halfW) + (tangent.Y * halfW));
            return;
        }

        // Round cap: normal 與 tangent 正交，直接使用預先計算之單位圓表從 +normal 經 +tangent 繞至 -normal（0 次三角函數）
        float nx = normal.X * halfW, ny = normal.Y * halfW;
        float tx = tangent.X * halfW, ty = tangent.Y * halfW;
        for (int s = 0; s < 8; s++)
        {
            float c = RoundCapCos[s];
            float sn = RoundCapSin[s];
            dst.LineTo(center.X + (nx * c) + (tx * sn), center.Y + (ny * c) + (ty * sn));
        }
    }

    private static void AddPointCap(PointF center, float halfW, StrokeCap cap, VectorPath dst)
    {
        if (cap == StrokeCap.Round)
        {
            dst.AddCircle(center.X, center.Y, halfW);
        }
        else if (cap == StrokeCap.Square)
        {
            dst.AddRect(new RectF(center.X - halfW, center.Y - halfW, halfW * 2f, halfW * 2f));
        }
    }

    private static void EmitClosedRing(List<PointF> pts, bool reverse, VectorPath dst)
    {
        if (pts.Count < 3) return;
        if (!reverse)
        {
            dst.MoveTo(pts[0]);
            for (int i = 1; i < pts.Count; i++) dst.LineTo(pts[i]);
        }
        else
        {
            dst.MoveTo(pts[^1]);
            for (int i = pts.Count - 2; i >= 0; i--) dst.LineTo(pts[i]);
        }
        dst.Close();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (PointF Tangent, PointF Normal) DirAndNormal(PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float lenSq = (dx * dx) + (dy * dy);
        if (lenSq < 1e-12f) return (new PointF(1f, 0f), new PointF(0f, -1f));
        float invLen = 1f / MathF.Sqrt(lenSq);
        float tx = dx * invLen, ty = dy * invLen;
        return (new PointF(tx, ty), new PointF(-ty, tx));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DistSq(PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        return (dx * dx) + (dy * dy);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static VectorPath ApplyDashToScratch(VectorPath source, in Stroke stroke, float tolerance)
    {
        VectorPath dashScratch = t_dashScratch ??= new VectorPath();
        if (stroke.DashPattern is { Length: > 0 } dash)
        {
            if ((dash.Length & 1) == 1)
            {
                int expLen = dash.Length * 2;
                float[]? rented = expLen > 64 ? System.Buffers.ArrayPool<float>.Shared.Rent(expLen) : null;
                Span<float> even = expLen <= 64 ? stackalloc float[64].Slice(0, expLen) : rented!.AsSpan(0, expLen);
                try { dash.AsSpan().CopyTo(even); dash.AsSpan().CopyTo(even.Slice(dash.Length)); DashPathEffect.ApplyDashSpanInto(even, stroke.DashPhase, source, dashScratch, tolerance); }
                finally { if (rented is not null) System.Buffers.ArrayPool<float>.Shared.Return(rented); }
            }
            else { DashPathEffect.ApplyDashSpanInto(dash, stroke.DashPhase, source, dashScratch, tolerance); }
        }
        else
        {
            Span<float> dg = [MathF.Max(0.5f, stroke.DashLength), MathF.Max(0.5f, stroke.GapLength)];
            DashPathEffect.ApplyDashSpanInto(dg, stroke.DashPhase, source, dashScratch, tolerance);
        }
        return dashScratch;
    }
}

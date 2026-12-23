using System.Runtime.CompilerServices;

namespace Morion.Graphics.Vectors;

public static partial class PathOps
{
    private const float QuarterCircleWeight = 0.70710678f; // sqrt(2) / 2
    private const float CircleCubicKappa = 0.55228475f;  // 4*(sqrt(2)-1)/3

    /// <summary>
    /// 嘗試以精確曲線空間解析代數執行布林運算（圓–圓與軸對齊矩形–矩形，使用有理圓錐弧與精確頂點）。
    /// </summary>
    private static bool TryOpAnalytic(VectorPath pathA, VectorPath pathB, PathOp op, out VectorPath result)
    {
        result = null!;
        if (pathA.FillType is not (PathFillType.Winding or PathFillType.EvenOdd))
        {
            return false;
        }

        if (op == PathOp.Simplify)
        {
            if (TryExtractCircle(pathA, out float cx, out float cy, out float r))
            {
                result = new VectorPath(6, 10, PathFillType.EvenOdd);
                AppendCircleConics(result, cx, cy, r, reverse: false);
                return true;
            }
            if (TryExtractAxisAlignedRect(pathA, out RectF rect))
            {
                result = new VectorPath(5, 4, PathFillType.EvenOdd);
                AppendRectContour(result, rect);
                return true;
            }
            return false;
        }

        if (pathB.FillType is not (PathFillType.Winding or PathFillType.EvenOdd))
        {
            return false;
        }

        if (TryExtractCircle(pathA, out float cxA, out float cyA, out float rA) &&
            TryExtractCircle(pathB, out float cxB, out float cyB, out float rB))
        {
            result = OpCircleCircle(cxA, cyA, rA, cxB, cyB, rB, op);
            return true;
        }

        if (TryExtractAxisAlignedRect(pathA, out RectF rectA) &&
            TryExtractAxisAlignedRect(pathB, out RectF rectB))
        {
            result = OpRectRect(rectA, rectB, op);
            return true;
        }

        return false;
    }

    /// <summary>辨識 <c>AddCircle</c>/<c>AddOval</c> 產生的 4 段三次貝茲精確圓（零配置檢查）。</summary>
    private static bool TryExtractCircle(VectorPath path, out float cx, out float cy, out float r)
    {
        cx = cy = r = 0f;
        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        ReadOnlySpan<PointF> pts = path.PointsSpan;
        if (verbs.Length != 6 || pts.Length != 13) return false;
        if (verbs[0] != PathVerb.MoveTo ||
            verbs[1] != PathVerb.CubicTo ||
            verbs[2] != PathVerb.CubicTo ||
            verbs[3] != PathVerb.CubicTo ||
            verbs[4] != PathVerb.CubicTo ||
            verbs[5] != PathVerb.Close)
        {
            return false;
        }

        PointF p0 = pts[0];
        PointF p3 = pts[3];
        PointF p6 = pts[6];
        PointF p9 = pts[9];
        PointF p12 = pts[12];

        // 支援標準起點 (cx+r, cy)（或任意軸上起點）且兼顧 CW / CCW 方向
        float midX = 0.5f * (p0.X + p6.X);
        float midY = 0.5f * (p3.Y + p9.Y);
        float rx = MathF.Abs(p0.X - midX);
        float ry = MathF.Abs(p3.Y - midY);
        if (rx <= 1e-4f || MathF.Abs(rx - ry) > 1e-3f * rx) return false;

        float tol = 2e-3f * rx;
        // 驗證四個象限端點落於 (midX ± rx, midY) 與 (midX, midY ± rx)
        if (MathF.Abs(p0.Y - midY) > tol ||
            MathF.Abs(p6.Y - midY) > tol ||
            MathF.Abs(p3.X - midX) > tol ||
            MathF.Abs(p9.X - midX) > tol ||
            MathF.Abs(p12.X - p0.X) > tol ||
            MathF.Abs(p12.Y - p0.Y) > tol)
        {
            return false;
        }

        // 判斷旋轉方向與水平/垂直軸符號以驗證 8 個控制點
        float sx = p0.X >= midX ? rx : -rx;
        float sy = p3.Y >= midY ? rx : -rx;
        float kx = sx * CircleCubicKappa;
        float ky = sy * CircleCubicKappa;

        if (MathF.Abs(pts[1].X - (midX + sx)) > tol || MathF.Abs(pts[1].Y - (midY + ky)) > tol ||
            MathF.Abs(pts[2].X - (midX + kx)) > tol || MathF.Abs(pts[2].Y - (midY + sy)) > tol ||
            MathF.Abs(pts[4].X - (midX - kx)) > tol || MathF.Abs(pts[4].Y - (midY + sy)) > tol ||
            MathF.Abs(pts[5].X - (midX - sx)) > tol || MathF.Abs(pts[5].Y - (midY + ky)) > tol ||
            MathF.Abs(pts[7].X - (midX - sx)) > tol || MathF.Abs(pts[7].Y - (midY - ky)) > tol ||
            MathF.Abs(pts[8].X - (midX - kx)) > tol || MathF.Abs(pts[8].Y - (midY - sy)) > tol ||
            MathF.Abs(pts[10].X - (midX + kx)) > tol || MathF.Abs(pts[10].Y - (midY - sy)) > tol ||
            MathF.Abs(pts[11].X - (midX + sx)) > tol || MathF.Abs(pts[11].Y - (midY - ky)) > tol)
        {
            return false;
        }

        cx = midX;
        cy = midY;
        r = rx;
        return true;
    }

    private static VectorPath OpCircleCircle(
        float cxA, float cyA, float rA,
        float cxB, float cyB, float rB,
        PathOp op)
    {
        double dx = (double)cxB - cxA;
        double dy = (double)cyB - cyA;
        double d = Math.Sqrt((dx * dx) + (dy * dy));
        double eps = 1e-4 * Math.Max(1.0, Math.Max(rA, rB));

        // 情況 1：完全分離或外切
        if (d >= (double)rA + rB - eps)
        {
            switch (op)
            {
                case PathOp.Intersect:
                    return new VectorPath { FillType = PathFillType.EvenOdd };
                case PathOp.Difference:
                {
                    var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxA, cyA, rA, reverse: false);
                    return p;
                }
                case PathOp.ReverseDifference:
                {
                    var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxB, cyB, rB, reverse: false);
                    return p;
                }
                default: // Union, Xor
                {
                    var p = new VectorPath(12, 20, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxA, cyA, rA, reverse: false);
                    AppendCircleConics(p, cxB, cyB, rB, reverse: false);
                    return p;
                }
            }
        }

        // 情況 2：完全重合
        if (d <= eps && Math.Abs((double)rA - rB) <= eps)
        {
            if (op is PathOp.Union or PathOp.Intersect)
            {
                var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                AppendCircleConics(p, cxA, cyA, rA, reverse: false);
                return p;
            }
            return new VectorPath { FillType = PathFillType.EvenOdd };
        }

        // 情況 3：B 內含於 A（含內切）
        if (d + rB <= rA + eps)
        {
            switch (op)
            {
                case PathOp.Union:
                {
                    var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxA, cyA, rA, reverse: false);
                    return p;
                }
                case PathOp.Intersect:
                {
                    var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxB, cyB, rB, reverse: false);
                    return p;
                }
                case PathOp.ReverseDifference:
                    return new VectorPath { FillType = PathFillType.EvenOdd };
                default: // Difference, Xor -> 環形
                {
                    var p = new VectorPath(12, 20, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxA, cyA, rA, reverse: false);
                    AppendCircleConics(p, cxB, cyB, rB, reverse: true);
                    return p;
                }
            }
        }

        // 情況 4：A 內含於 B（含內切）
        if (d + rA <= rB + eps)
        {
            switch (op)
            {
                case PathOp.Union:
                {
                    var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxB, cyB, rB, reverse: false);
                    return p;
                }
                case PathOp.Intersect:
                {
                    var p = new VectorPath(6, 10, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxA, cyA, rA, reverse: false);
                    return p;
                }
                case PathOp.Difference:
                    return new VectorPath { FillType = PathFillType.EvenOdd };
                default: // ReverseDifference, Xor -> 環形
                {
                    var p = new VectorPath(12, 20, PathFillType.EvenOdd);
                    AppendCircleConics(p, cxB, cyB, rB, reverse: false);
                    AppendCircleConics(p, cxA, cyA, rA, reverse: true);
                    return p;
                }
            }
        }

        // 情況 5：一般兩點相交 — 以 double 精確計算圓錐弧端點與張角
        double drA = rA;
        double drB = rB;
        double dSq = d * d;
        double rASq = drA * drA;
        double rBSq = drB * drB;
        double aDist = (rASq - rBSq + dSq) / (2.0 * d);
        double bDist = (rBSq - rASq + dSq) / (2.0 * d);

        double baseAngle = Math.Atan2(dy, dx);
        double halfA = Math.Acos(Math.Clamp(aDist / drA, -1.0, 1.0));
        double halfB = Math.Acos(Math.Clamp(bDist / drB, -1.0, 1.0));

        double a1 = baseAngle + halfA;
        double a2 = baseAngle - halfA;
        double b1 = baseAngle + Math.PI - halfB;
        double b2 = baseAngle + Math.PI + halfB;

        double twoPi = Math.PI * 2.0;
        double sweepAIn = 2.0 * halfA;
        double sweepAOut = twoPi - sweepAIn;
        double sweepBIn = 2.0 * halfB;
        double sweepBOut = twoPi - sweepBIn;

        PointF p1 = new((float)(cxA + (drA * Math.Cos(a1))), (float)(cyA + (drA * Math.Sin(a1))));
        PointF p2 = new((float)(cxA + (drA * Math.Cos(a2))), (float)(cyA + (drA * Math.Sin(a2))));

        switch (op)
        {
            case PathOp.Union:
            {
                var p = new VectorPath(10, 18, PathFillType.EvenOdd);
                p.MoveTo(p1);
                AppendCircularArcConics(p, cxA, cyA, drA, a1, sweepAOut, p2);
                AppendCircularArcConics(p, cxB, cyB, drB, b2, sweepBOut, p1);
                p.Close();
                return p;
            }
            case PathOp.Intersect:
            {
                var p = new VectorPath(8, 12, PathFillType.EvenOdd);
                p.MoveTo(p2);
                AppendCircularArcConics(p, cxA, cyA, drA, a2, sweepAIn, p1);
                AppendCircularArcConics(p, cxB, cyB, drB, b1, sweepBIn, p2);
                p.Close();
                return p;
            }
            case PathOp.Difference:
            {
                var p = new VectorPath(10, 16, PathFillType.EvenOdd);
                p.MoveTo(p1);
                AppendCircularArcConics(p, cxA, cyA, drA, a1, sweepAOut, p2);
                AppendCircularArcConics(p, cxB, cyB, drB, b2, -sweepBIn, p1);
                p.Close();
                return p;
            }
            case PathOp.ReverseDifference:
            {
                var p = new VectorPath(10, 16, PathFillType.EvenOdd);
                p.MoveTo(p2);
                AppendCircularArcConics(p, cxB, cyB, drB, b2, sweepBOut, p1);
                AppendCircularArcConics(p, cxA, cyA, drA, a1, -sweepAIn, p2);
                p.Close();
                return p;
            }
            default: // Xor — 兩個獨立月牙閉合輪廓（EvenOdd）
            {
                var p = new VectorPath(18, 28, PathFillType.EvenOdd);
                p.MoveTo(p1);
                AppendCircularArcConics(p, cxA, cyA, drA, a1, sweepAOut, p2);
                AppendCircularArcConics(p, cxB, cyB, drB, b2, -sweepBIn, p1);
                p.Close();
                p.MoveTo(p2);
                AppendCircularArcConics(p, cxB, cyB, drB, b2, sweepBOut, p1);
                AppendCircularArcConics(p, cxA, cyA, drA, a1, -sweepAIn, p2);
                p.Close();
                return p;
            }
        }
    }

    private static void AppendCircleConics(VectorPath dst, float cx, float cy, float r, bool reverse)
    {
        float x0 = cx - r, x1 = cx + r;
        float y0 = cy - r, y1 = cy + r;
        dst.MoveTo(x1, cy);
        if (!reverse)
        {
            dst.ConicTo(x1, y1, cx, y1, QuarterCircleWeight);
            dst.ConicTo(x0, y1, x0, cy, QuarterCircleWeight);
            dst.ConicTo(x0, y0, cx, y0, QuarterCircleWeight);
            dst.ConicTo(x1, y0, x1, cy, QuarterCircleWeight);
        }
        else
        {
            dst.ConicTo(x1, y0, cx, y0, QuarterCircleWeight);
            dst.ConicTo(x0, y0, x0, cy, QuarterCircleWeight);
            dst.ConicTo(x0, y1, cx, y1, QuarterCircleWeight);
            dst.ConicTo(x1, y1, x1, cy, QuarterCircleWeight);
        }
        dst.Close();
    }

    /// <summary>將圓弧細分為 ≤ 90° 的有理二次貝茲（Conic）段，精確表示任意圓弧幾何。</summary>
    private static void AppendCircularArcConics(
        VectorPath dst, double cx, double cy, double r,
        double startRad, double sweepRad, PointF exactEnd)
    {
        double absSweep = Math.Abs(sweepRad);
        if (absSweep < 1e-6)
        {
            dst.LineTo(exactEnd);
            return;
        }

        int segs = Math.Max(1, (int)Math.Ceiling(absSweep / (Math.PI * 0.5)));
        double step = sweepRad / segs;
        double half = step * 0.5;
        double cosH = Math.Cos(half);
        double rCtrl = r / cosH;
        float w = (float)cosH;

        for (int i = 0; i < segs; i++)
        {
            double midRad = startRad + ((i + 0.5) * step);
            PointF ctrl = new((float)(cx + (rCtrl * Math.Cos(midRad))), (float)(cy + (rCtrl * Math.Sin(midRad))));
            PointF end;
            if (i == segs - 1)
            {
                end = exactEnd;
            }
            else
            {
                double endRad = startRad + ((i + 1) * step);
                end = new PointF((float)(cx + (r * Math.Cos(endRad))), (float)(cy + (r * Math.Sin(endRad))));
            }
            dst.ConicTo(ctrl, end, w);
        }
    }

    /// <summary>辨識單一封閉軸對齊矩形（MoveTo + 3×LineTo + Close，或含顯式閉合第 4 條 LineTo）。</summary>
    private static bool TryExtractAxisAlignedRect(VectorPath path, out RectF rect)
    {
        rect = RectF.Empty;
        ReadOnlySpan<PathVerb> verbs = path.VerbsSpan;
        ReadOnlySpan<PointF> pts = path.PointsSpan;
        bool fiveVerb = verbs.Length == 5 && pts.Length == 4 &&
                        verbs[0] == PathVerb.MoveTo && verbs[1] == PathVerb.LineTo &&
                        verbs[2] == PathVerb.LineTo && verbs[3] == PathVerb.LineTo &&
                        verbs[4] == PathVerb.Close;
        bool sixVerb = verbs.Length == 6 && pts.Length == 5 &&
                       verbs[0] == PathVerb.MoveTo && verbs[1] == PathVerb.LineTo &&
                       verbs[2] == PathVerb.LineTo && verbs[3] == PathVerb.LineTo &&
                       verbs[4] == PathVerb.LineTo && verbs[5] == PathVerb.Close &&
                       DistSq(pts[0], pts[4]) <= 1e-8f;
        if (!fiveVerb && !sixVerb) return false;

        PointF p0 = pts[0], p1 = pts[1], p2 = pts[2], p3 = pts[3];
        bool hFirst = MathF.Abs(p0.Y - p1.Y) <= 1e-5f && MathF.Abs(p1.X - p2.X) <= 1e-5f &&
                      MathF.Abs(p2.Y - p3.Y) <= 1e-5f && MathF.Abs(p3.X - p0.X) <= 1e-5f;
        bool vFirst = MathF.Abs(p0.X - p1.X) <= 1e-5f && MathF.Abs(p1.Y - p2.Y) <= 1e-5f &&
                      MathF.Abs(p2.X - p3.X) <= 1e-5f && MathF.Abs(p3.Y - p0.Y) <= 1e-5f;
        if (!hFirst && !vFirst) return false;

        float left = MathF.Min(p0.X, p2.X);
        float right = MathF.Max(p0.X, p2.X);
        float top = MathF.Min(p0.Y, p2.Y);
        float bottom = MathF.Max(p0.Y, p2.Y);
        if (right - left <= 1e-5f || bottom - top <= 1e-5f) return false;

        rect = new RectF(left, top, right - left, bottom - top);
        return true;
    }

    private static VectorPath OpRectRect(RectF a, RectF b, PathOp op)
    {
        if (op == PathOp.Intersect)
        {
            float l = MathF.Max(a.Left, b.Left);
            float t = MathF.Max(a.Top, b.Top);
            float r = MathF.Min(a.Right, b.Right);
            float bt = MathF.Min(a.Bottom, b.Bottom);
            var p = new VectorPath(5, 4, PathFillType.EvenOdd);
            if (r > l + 1e-5f && bt > t + 1e-5f) AppendRectContour(p, new RectF(l, t, r - l, bt - t));
            return p;
        }

        Span<float> xsRaw = [a.Left, a.Right, b.Left, b.Right];
        Span<float> ysRaw = [a.Top, a.Bottom, b.Top, b.Bottom];
        xsRaw.Sort();
        ysRaw.Sort();

        Span<float> xs = stackalloc float[4];
        Span<float> ys = stackalloc float[4];
        int nx = DeduplicateSorted(xsRaw, xs);
        int ny = DeduplicateSorted(ysRaw, ys);

        // 2D 座標壓縮（最多 3×3 = 9 格），直接輸出精確格線邊界迴圈
        int cw = nx - 1;
        int ch = ny - 1;
        Span<bool> cells = stackalloc bool[9];
        bool anyKeep = false;
        for (int iy = 0; iy < ch; iy++)
        {
            float my = 0.5f * (ys[iy] + ys[iy + 1]);
            for (int ix = 0; ix < cw; ix++)
            {
                float mx = 0.5f * (xs[ix] + xs[ix + 1]);
                bool inA = mx >= a.Left && mx <= a.Right && my >= a.Top && my <= a.Bottom;
                bool inB = mx >= b.Left && mx <= b.Right && my >= b.Top && my <= b.Bottom;
                bool keep = op switch
                {
                    PathOp.Union => inA || inB,
                    PathOp.Difference => inA && !inB,
                    PathOp.ReverseDifference => inB && !inA,
                    PathOp.Xor => inA ^ inB,
                    _ => inA
                };
                cells[(iy * cw) + ix] = keep;
                anyKeep |= keep;
            }
        }

        if (!anyKeep) return new VectorPath { FillType = PathFillType.EvenOdd };

        // 收集有向格線邊（內部在右側：順時針外輪廓）
        Span<int> edgeX0 = stackalloc int[24];
        Span<int> edgeY0 = stackalloc int[24];
        Span<int> edgeX1 = stackalloc int[24];
        Span<int> edgeY1 = stackalloc int[24];
        Span<int> edgeDir = stackalloc int[24]; // 0=R, 1=D, 2=L, 3=U
        int eCount = 0;

        for (int iy = 0; iy < ch; iy++)
        {
            for (int ix = 0; ix < cw; ix++)
            {
                if (!cells[(iy * cw) + ix]) continue;
                if (iy == 0 || !cells[((iy - 1) * cw) + ix]) { edgeX0[eCount] = ix; edgeY0[eCount] = iy; edgeX1[eCount] = ix + 1; edgeY1[eCount] = iy; edgeDir[eCount++] = 0; }
                if (ix == cw - 1 || !cells[(iy * cw) + ix + 1]) { edgeX0[eCount] = ix + 1; edgeY0[eCount] = iy; edgeX1[eCount] = ix + 1; edgeY1[eCount] = iy + 1; edgeDir[eCount++] = 1; }
                if (iy == ch - 1 || !cells[((iy + 1) * cw) + ix]) { edgeX0[eCount] = ix + 1; edgeY0[eCount] = iy + 1; edgeX1[eCount] = ix; edgeY1[eCount] = iy + 1; edgeDir[eCount++] = 2; }
                if (ix == 0 || !cells[(iy * cw) + ix - 1]) { edgeX0[eCount] = ix; edgeY0[eCount] = iy + 1; edgeX1[eCount] = ix; edgeY1[eCount] = iy; edgeDir[eCount++] = 3; }
            }
        }

        Span<bool> used = stackalloc bool[24];
        var result = new VectorPath(eCount + 4, eCount + 4, PathFillType.EvenOdd);
        for (int i = 0; i < eCount; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            int sx = edgeX0[i], sy = edgeY0[i];
            int cx = edgeX1[i], cy = edgeY1[i];
            int curDir = edgeDir[i];
            result.MoveTo(xs[sx], ys[sy]);

            int guard = 0;
            while ((cx != sx || cy != sy) && guard++ < eCount)
            {
                // 遇 4 向鞍點優先右轉（緊貼當前保留格子），其次直行，再左轉
                int best = -1;
                int bestPref = 99;
                for (int j = 0; j < eCount; j++)
                {
                    if (used[j] || edgeX0[j] != cx || edgeY0[j] != cy) continue;
                    int turn = (edgeDir[j] - curDir + 4) & 3;
                    int pref = turn switch { 1 => 0, 0 => 1, 3 => 2, _ => 3 };
                    if (pref < bestPref)
                    {
                        bestPref = pref;
                        best = j;
                    }
                }
                if (best < 0) break;
                used[best] = true;
                // 僅於轉彎處輸出頂點（自動合併共線邊）
                if (edgeDir[best] != curDir)
                {
                    result.LineTo(xs[cx], ys[cy]);
                    curDir = edgeDir[best];
                }
                cx = edgeX1[best];
                cy = edgeY1[best];
            }
            result.Close();
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DeduplicateSorted(ReadOnlySpan<float> src, Span<float> dst)
    {
        int n = 0;
        for (int i = 0; i < src.Length; i++)
        {
            if (n == 0 || src[i] - dst[n - 1] > 1e-5f)
            {
                dst[n++] = src[i];
            }
        }
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendRectContour(VectorPath dst, RectF rect)
    {
        dst.MoveTo(rect.Left, rect.Top);
        dst.LineTo(rect.Right, rect.Top);
        dst.LineTo(rect.Right, rect.Bottom);
        dst.LineTo(rect.Left, rect.Bottom);
        dst.Close();
    }
}

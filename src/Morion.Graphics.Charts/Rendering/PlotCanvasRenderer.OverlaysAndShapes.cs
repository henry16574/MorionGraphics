using System.Buffers;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotCanvasRenderer
{
    private static void RenderAxisLine(ref FrameCanvas canvas, AxisLinePlot al, CoordinateSystem coords, RectF dr, ref int totalSegments)
    {
        Stroke stroke = BuildStroke(al.Color, al.LineWidth, al.LinePattern);
        if (al.IsHorizontal)
        {
            float py = coords.GetPixelY(al.Position);
            if (float.IsFinite(py) && py >= dr.Y && py <= dr.Bottom) { canvas.DrawLine(new PointF(dr.X, py), new PointF(dr.Right, py), stroke); totalSegments++; }
        }
        else
        {
            float px = coords.GetPixelX(al.Position);
            if (float.IsFinite(px) && px >= dr.X && px <= dr.Right) { canvas.DrawLine(new PointF(px, dr.Y), new PointF(px, dr.Bottom), stroke); totalSegments++; }
        }
    }

    private static void RenderAxisSpan(ref FrameCanvas canvas, AxisSpanPlot sp, CoordinateSystem coords, RectF dr, ref int totalSegments)
    {
        if (!double.IsFinite(sp.Start) || !double.IsFinite(sp.End)) return;
        RectF r;
        if (sp.IsHorizontal)
        {
            float y0 = coords.GetPixelY(sp.End), y1 = coords.GetPixelY(sp.Start);
            if (!float.IsFinite(y0) || !float.IsFinite(y1)) return;
            r = new RectF(dr.X, MathF.Min(y0, y1), dr.Width, MathF.Max(1f, MathF.Abs(y1 - y0)));
        }
        else
        {
            float x0 = coords.GetPixelX(sp.Start), x1 = coords.GetPixelX(sp.End);
            if (!float.IsFinite(x0) || !float.IsFinite(x1)) return;
            r = new RectF(MathF.Min(x0, x1), dr.Y, MathF.Max(1f, MathF.Abs(x1 - x0)), dr.Height);
        }
        canvas.FillRect(r, sp.FillColor);
        if (sp.BorderColor is { A: > 0 } bc) canvas.StrokeRect(r, new Stroke(bc, 1f));
        totalSegments++;
    }

    private static void RenderCrosshair(ref FrameCanvas canvas, CrosshairPlot ch, CoordinateSystem coords, RectF dr, ref int totalSegments)
    {
        Stroke stroke = BuildStroke(ch.Color, ch.LineWidth, ch.LinePattern);
        if (double.IsFinite(ch.X))
        {
            float px = coords.GetPixelX(ch.X);
            if (float.IsFinite(px) && px >= dr.X && px <= dr.Right) { canvas.DrawLine(new PointF(px, dr.Y), new PointF(px, dr.Bottom), stroke); totalSegments++; }
        }
        if (double.IsFinite(ch.Y))
        {
            float py = coords.GetPixelY(ch.Y);
            if (float.IsFinite(py) && py >= dr.Y && py <= dr.Bottom) { canvas.DrawLine(new PointF(dr.X, py), new PointF(dr.Right, py), stroke); totalSegments++; }
        }
    }

    private static void RenderAnnotation(ref FrameCanvas canvas, AnnotationPlot ann, CoordinateSystem coords, RectF dr, ref int totalSegments)
    {
        RectF r = ann.ComputePixelRect(coords, dr);
        if (r.IsEmpty) return;
        canvas.FillRoundRect(r, 3f, ann.BackgroundColor);
        canvas.StrokeRoundRect(r, 3f, new Stroke(ann.BorderColor, 1f));
        var ts = new TextStyle(DefaultFont, ann.FontSize, ann.TextColor, Align: TextAlign.Left);
        canvas.DrawText(ann.Text, new RectF(r.X + 6f, r.Y + 4f, r.Width - 10f, r.Height - 6f), in ts);
        totalSegments++;
    }

    private static Stroke BuildStroke(Color color, float width, LinePattern pattern)
    {
        float w = MathF.Max(0.75f, width);
        return pattern switch
        {
            LinePattern.Dashed => new Stroke(color, w, IsDashed: true, DashLength: 6f, GapLength: 4f),
            LinePattern.Dotted => new Stroke(color, w, IsDashed: true, DashLength: 2f, GapLength: 3f),
            LinePattern.DashDot => new Stroke(color, w, DashPattern: [6f, 3f, 2f, 3f]),
            _ => new Stroke(color, w)
        };
    }

    private static void DrawMarker(ref FrameCanvas canvas, MarkerShape shape, float cx, float cy, float size, Color color)
    {
        float r = MathF.Max(2f, size * 0.5f);
        var stroke = new Stroke(color, 1.4f);
        switch (shape)
        {
            case MarkerShape.FilledCircle: canvas.FillCircle(cx, cy, r, color); break;
            case MarkerShape.OpenCircle: canvas.StrokeCircle(cx, cy, r, stroke); break;
            case MarkerShape.FilledSquare: canvas.FillRect(new RectF(cx - r, cy - r, r * 2f, r * 2f), color); break;
            case MarkerShape.OpenSquare: canvas.StrokeRect(new RectF(cx - r, cy - r, r * 2f, r * 2f), stroke); break;
            case MarkerShape.Diamond:
                canvas.FillPolygon(color, [new(cx, cy - r), new(cx + r, cy), new(cx, cy + r), new(cx - r, cy)]);
                break;
            case MarkerShape.TriangleUp:
                canvas.FillPolygon(color, [new(cx, cy - r), new(cx + r, cy + r), new(cx - r, cy + r)]);
                break;
            case MarkerShape.TriangleDown:
                canvas.FillPolygon(color, [new(cx - r, cy - r), new(cx + r, cy - r), new(cx, cy + r)]);
                break;
            case MarkerShape.Cross:
                canvas.DrawLine(new PointF(cx - r, cy - r), new PointF(cx + r, cy + r), stroke);
                canvas.DrawLine(new PointF(cx + r, cy - r), new PointF(cx - r, cy + r), stroke);
                break;
            case MarkerShape.Plus:
                canvas.DrawLine(new PointF(cx - r, cy), new PointF(cx + r, cy), stroke);
                canvas.DrawLine(new PointF(cx, cy - r), new PointF(cx, cy + r), stroke);
                break;
        }
    }

    private static void DrawDonutArc(ref FrameCanvas canvas, float cx, float cy, float outerR, float innerR, float startRad, float sweepRad, Color color)
    {
        if (MathF.Abs(sweepRad) < 1e-4f || outerR <= 1f || color.A == 0) return;
        float clampedSweep = Math.Clamp(sweepRad, -MathF.PI * 2f, MathF.PI * 2f);
        float startDeg = startRad * (180f / MathF.PI);
        float sweepDeg = clampedSweep * (180f / MathF.PI);
        if (MathF.Abs(sweepDeg) >= 359.95f) sweepDeg = sweepDeg >= 0f ? 360f : -360f;
        bool hasHole = innerR > 0.5f && innerR < outerR - 0.5f;

        if (!hasHole)
        {
            var oval = new RectF(cx - outerR, cy - outerR, outerR * 2f, outerR * 2f);
            var fillPaint = new Paint { Color = color, IsStroke = false, Antialias = true };
            canvas.DrawArc(oval, startDeg, sweepDeg, useCenter: true, fillPaint);
        }
        else
        {
            float midR = (outerR + innerR) * 0.5f;
            float thickness = outerR - innerR;
            var oval = new RectF(cx - midR, cy - midR, midR * 2f, midR * 2f);
            var strokePaint = new Paint
            {
                Color = color,
                IsStroke = true,
                StrokeWidth = thickness,
                StrokeCap = StrokeCap.Butt,
                Antialias = true
            };
            canvas.DrawArc(oval, startDeg, sweepDeg, useCenter: false, strokePaint);
        }
    }

    private static void DrawPolylineWithGaps(ref FrameCanvas canvas, scoped ReadOnlySpan<PointF> pts, Color color, float width, LinePattern pattern, bool smooth, ref int totalSegments)
    {
        if (pts.Length < 2) return;
        Stroke stroke = BuildStroke(color, width, pattern);
        int runStart = -1;
        for (int i = 0; i <= pts.Length; i++)
        {
            bool valid = i < pts.Length && float.IsFinite(pts[i].X) && float.IsFinite(pts[i].Y);
            if (valid)
            {
                if (runStart < 0) runStart = i;
            }
            else if (runStart >= 0)
            {
                int len = i - runStart;
                if (len >= 2)
                {
                    canvas.DrawPolyline(stroke, pts.Slice(runStart, len));
                    totalSegments += len - 1;
                }
                runStart = -1;
            }
        }
    }

    private static void DrawAreaUnderCurve(ref FrameCanvas canvas, scoped ReadOnlySpan<PointF> pts, CoordinateSystem coords, RectF dr, Color fill)
    {
        if (pts.Length < 2 || fill.A == 0) return;
        float rawBase = coords.GetPixelY(0.0);
        float baseY = float.IsFinite(rawBase) ? Math.Clamp(rawBase, dr.Y, dr.Bottom) : (coords.IsYInverted ? dr.Y : dr.Bottom);
        Span<PointF> quad = stackalloc PointF[4];
        for (int i = 0; i < pts.Length - 1; i++)
        {
            PointF a = pts[i], b = pts[i + 1];
            if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y)) continue;
            quad[0] = a; quad[1] = b; quad[2] = new PointF(b.X, baseY); quad[3] = new PointF(a.X, baseY);
            canvas.FillPolygon(fill, quad);
        }
    }

    private static void DrawBandPolygons(ref FrameCanvas canvas, ReadOnlySpan<PointF> up, ReadOnlySpan<PointF> lo, Color fill, ref int totalSegments)
    {
        Span<PointF> quad = stackalloc PointF[4];
        int n = Math.Min(up.Length, lo.Length);
        for (int i = 0; i < n - 1; i++)
        {
            if (!float.IsFinite(up[i].X) || !float.IsFinite(up[i + 1].X) || !float.IsFinite(lo[i].X) || !float.IsFinite(lo[i + 1].X)) continue;
            quad[0] = up[i]; quad[1] = up[i + 1]; quad[2] = lo[i + 1]; quad[3] = lo[i];
            canvas.FillPolygon(fill, quad);
            totalSegments++;
        }
    }

    private static void RenderDecimatedXY(ref FrameCanvas canvas, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, int start, int count, int maxPts, CoordinateSystem coords, Color color, float lineWidth, LinePattern pattern, bool smooth, ref int totalSegments, ref bool usedDecimation)
    {
        if (count < 2) return;
        if (count <= maxPts)
        {
            PointF[] rented = ArrayPool<PointF>.Shared.Rent(count);
            try
            {
                Span<PointF> pts = rented.AsSpan(0, count);
                for (int i = 0; i < count; i++)
                {
                    int idx = start + i;
                    pts[i] = double.IsFinite(xs[idx]) && double.IsFinite(ys[idx])
                        ? new PointF(coords.GetPixelX(xs[idx]), coords.GetPixelY(ys[idx]))
                        : new PointF(float.NaN, float.NaN);
                }
                DrawPolylineWithGaps(ref canvas, pts, color, lineWidth, pattern, smooth, ref totalSegments);
            }
            finally { ArrayPool<PointF>.Shared.Return(rented); }
            return;
        }

        usedDecimation = true;
        int cap = maxPts + 64;
        int[] idxBuf = ArrayPool<int>.Shared.Rent(cap);
        PointF[] ptsBuf = ArrayPool<PointF>.Shared.Rent(cap);
        try
        {
            int dec = PlotDecimation.DecimateLttbIndices(xs, ys, start, count, maxPts, idxBuf.AsSpan(0, cap));
            if (dec < 2) return;
            Span<PointF> pts = ptsBuf.AsSpan(0, dec);
            for (int i = 0; i < dec; i++)
            {
                int idx = idxBuf[i];
                pts[i] = idx >= 0 ? new PointF(coords.GetPixelX(xs[idx]), coords.GetPixelY(ys[idx])) : new PointF(float.NaN, float.NaN);
            }
            DrawPolylineWithGaps(ref canvas, pts, color, lineWidth, pattern, smooth, ref totalSegments);
        }
        finally { ArrayPool<int>.Shared.Return(idxBuf); ArrayPool<PointF>.Shared.Return(ptsBuf); }
    }

    private static void RenderUniformRun(ref FrameCanvas canvas, ReadOnlySpan<double> ys, int start, int len, double period, int maxPts, CoordinateSystem coords, Color color, float lineWidth, bool smooth, ref int totalSegments, ref bool usedDecimation)
    {
        if (len < 2) return;
        if (len <= maxPts)
        {
            PointF[] rented = ArrayPool<PointF>.Shared.Rent(len);
            try
            {
                Span<PointF> pts = rented.AsSpan(0, len);
                for (int i = 0; i < len; i++)
                {
                    int idx = start + i;
                    pts[i] = double.IsFinite(ys[idx]) ? new PointF(coords.GetPixelX(idx * period), coords.GetPixelY(ys[idx])) : new PointF(float.NaN, float.NaN);
                }
                DrawPolylineWithGaps(ref canvas, pts, color, lineWidth, LinePattern.Solid, smooth, ref totalSegments);
            }
            finally { ArrayPool<PointF>.Shared.Return(rented); }
            return;
        }
        usedDecimation = true;
        int cap = maxPts + 64;
        int[] idxBuf = ArrayPool<int>.Shared.Rent(cap);
        PointF[] ptsBuf = ArrayPool<PointF>.Shared.Rent(cap);
        try
        {
            int dec = PlotDecimation.DecimateLttbUniformIndices(ys, 0.0, period, start, len, maxPts, idxBuf.AsSpan(0, cap));
            if (dec < 2) return;
            Span<PointF> pts = ptsBuf.AsSpan(0, dec);
            for (int i = 0; i < dec; i++)
            {
                int idx = idxBuf[i];
                pts[i] = idx >= 0 ? new PointF(coords.GetPixelX(idx * period), coords.GetPixelY(ys[idx])) : new PointF(float.NaN, float.NaN);
            }
            DrawPolylineWithGaps(ref canvas, pts, color, lineWidth, LinePattern.Solid, smooth, ref totalSegments);
        }
        finally { ArrayPool<int>.Shared.Return(idxBuf); ArrayPool<PointF>.Shared.Return(ptsBuf); }
    }

    private static void RenderStepSpan(ref FrameCanvas canvas, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, int start, int count, StepMode mode, CoordinateSystem coords, Color color, float lineWidth, LinePattern pattern, bool fill, byte fillAlpha, ref int totalSegments)
    {
        if (count < 2) return;
        Stroke stroke = BuildStroke(color, lineWidth, pattern);
        Color areaCol = color.WithAlpha(fillAlpha);
        float baseY = coords.GetPixelY(0.0);
        for (int i = 1; i < count; i++)
        {
            int i0 = start + i - 1, i1 = start + i;
            if (!double.IsFinite(xs[i0]) || !double.IsFinite(ys[i0]) || !double.IsFinite(xs[i1]) || !double.IsFinite(ys[i1])) continue;
            float x0 = coords.GetPixelX(xs[i0]), y0 = coords.GetPixelY(ys[i0]);
            float x1 = coords.GetPixelX(xs[i1]), y1 = coords.GetPixelY(ys[i1]);
            if (mode == StepMode.StepBefore)
            {
                canvas.DrawLine(new PointF(x0, y0), new PointF(x0, y1), stroke);
                canvas.DrawLine(new PointF(x0, y1), new PointF(x1, y1), stroke);
                if (fill && fillAlpha > 0) canvas.FillRect(new RectF(MathF.Min(x0, x1), MathF.Min(y1, baseY), MathF.Abs(x1 - x0), MathF.Abs(baseY - y1)), areaCol);
            }
            else if (mode == StepMode.StepMid)
            {
                float xm = (x0 + x1) * 0.5f;
                canvas.DrawLine(new PointF(x0, y0), new PointF(xm, y0), stroke);
                canvas.DrawLine(new PointF(xm, y0), new PointF(xm, y1), stroke);
                canvas.DrawLine(new PointF(xm, y1), new PointF(x1, y1), stroke);
            }
            else
            {
                canvas.DrawLine(new PointF(x0, y0), new PointF(x1, y0), stroke);
                canvas.DrawLine(new PointF(x1, y0), new PointF(x1, y1), stroke);
                if (fill && fillAlpha > 0) canvas.FillRect(new RectF(MathF.Min(x0, x1), MathF.Min(y0, baseY), MathF.Abs(x1 - x0), MathF.Abs(baseY - y0)), areaCol);
            }
            totalSegments += 2;
        }
    }
}

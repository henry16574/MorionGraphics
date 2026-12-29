using System.Globalization;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotCanvasRenderer
{
    private static void RenderPie(ref FrameCanvas canvas, PiePlot pie, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        if (pie.Slices.Count == 0) return;
        double total = pie.ComputeVisibleTotal();
        if (total <= 1e-12) return;
        totalInput += pie.Slices.Count;

        float cx = dr.MidX, cy = dr.MidY;
        float radiusFactor = pie.ShowPercentLabels ? 0.40f : 0.465f;
        float outerR = MathF.Max(16f, MathF.Min(dr.Width, dr.Height) * radiusFactor);
        float innerR = outerR * pie.InnerFraction;
        if (pie.TrackColor is { A: > 0 } tc && innerR > 1f)
            DrawDonutArc(ref canvas, cx, cy, outerR, innerR, 0f, MathF.PI * 2f, tc);

        float angle = pie.StartAngleDegrees * (MathF.PI / 180f);
        var pctStyle = new TextStyle(DefaultFont, 10f, Color.White, Weight: 600, Align: TextAlign.Center);
        for (int i = 0; i < pie.Slices.Count; i++)
        {
            PieSlice s = pie.Slices[i];
            double val = pie.GetSliceValue(i);
            if (!pie.IsSliceVisible(i) || !double.IsFinite(val) || val <= 0.0) continue;
            float sweep = (float)((val / total) * Math.PI * 2.0);
            float mid = angle + (sweep * 0.5f);
            float explode = pie.EffectiveExplode(i);
            float ex = cx + (MathF.Cos(mid) * outerR * explode);
            float ey = cy + (MathF.Sin(mid) * outerR * explode);
            DrawDonutArc(ref canvas, ex, ey, outerR, innerR, angle, sweep, s.Color);

            if (pie.ShowPercentLabels && sweep >= 0.28f)
            {
                float midR = innerR > 1f ? (outerR + innerR) * 0.5f : outerR * 0.62f;
                string pct = pie.GetSlicePercentageLabel(i, total);
                canvas.DrawText(pct, new RectF(ex + (MathF.Cos(mid) * midR) - 22f, ey + (MathF.Sin(mid) * midR) - 7f, 44f, 14f), in pctStyle);
            }
            angle += sweep;
            totalSegments++;
        }

        if (innerR > 18f && (!string.IsNullOrEmpty(pie.CenterTitle) || !string.IsNullOrEmpty(pie.CenterSubtitle)))
        {
            var titleStyle = new TextStyle(DefaultFont, Math.Clamp(innerR * 0.36f, 11f, 22f), style.TitleText, Weight: 700, Align: TextAlign.Center);
            var subStyle = new TextStyle(DefaultFont, Math.Clamp(innerR * 0.22f, 9f, 12.5f), style.TickText.ScaleAlpha(0.8f), Align: TextAlign.Center);
            if (!string.IsNullOrEmpty(pie.CenterTitle))
                canvas.DrawText(pie.CenterTitle, new RectF(cx - innerR, cy - (string.IsNullOrEmpty(pie.CenterSubtitle) ? 10f : 15f), innerR * 2f, 22f), in titleStyle);
            if (!string.IsNullOrEmpty(pie.CenterSubtitle))
                canvas.DrawText(pie.CenterSubtitle, new RectF(cx - innerR, cy + 5f, innerR * 2f, 16f), in subStyle);
        }
    }

    private static void RenderRadialGauge(ref FrameCanvas canvas, RadialGaugePlot rg, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        totalInput++;
        float cx = dr.MidX, cy = dr.MidY;
        float outerR = MathF.Max(18f, MathF.Min(dr.Width, dr.Height) * 0.44f);
        float innerR = outerR * (1f - Math.Clamp(rg.ThicknessFraction, 0.05f, 0.45f));
        float startRad = rg.StartAngleDegrees * (MathF.PI / 180f);
        float sweepRad = rg.SweepAngleDegrees * (MathF.PI / 180f);
        double frac = double.IsFinite(rg.Value) ? Math.Clamp((rg.Value - rg.Min) / Math.Max(1e-9, rg.Max - rg.Min), 0.0, 1.0) : 0.0;

        DrawDonutArc(ref canvas, cx, cy, outerR, innerR, startRad, sweepRad, rg.TrackColor);
        if (frac > 0.001) DrawDonutArc(ref canvas, cx, cy, outerR, innerR, startRad, (float)(sweepRad * frac), rg.FillColor);

        if (rg.TargetValue is { } tgt && double.IsFinite(tgt))
        {
            double tf = Math.Clamp((tgt - rg.Min) / Math.Max(1e-9, rg.Max - rg.Min), 0.0, 1.0);
            float ta = startRad + (float)(sweepRad * tf);
            var p0 = new PointF(cx + (MathF.Cos(ta) * (innerR - 3f)), cy + (MathF.Sin(ta) * (innerR - 3f)));
            var p1 = new PointF(cx + (MathF.Cos(ta) * (outerR + 3f)), cy + (MathF.Sin(ta) * (outerR + 3f)));
            canvas.DrawLine(p0, p1, new Stroke(rg.TargetColor, 2.5f));
        }

        Color tc = rg.TextColor ?? style.TitleText;
        string valText = double.IsFinite(rg.Value)
            ? string.Create(CultureInfo.InvariantCulture, $"{rg.Value.ToString(rg.ValueFormat ?? "0.#", CultureInfo.InvariantCulture)}{rg.UnitText}")
            : "--";
        var vStyle = new TextStyle(DefaultFont, Math.Clamp(outerR * 0.34f, 12f, 28f), tc, Weight: 700, Align: TextAlign.Center);
        canvas.DrawText(valText, new RectF(cx - outerR, cy - 14f, outerR * 2f, 28f), in vStyle);
        if (!string.IsNullOrEmpty(rg.CenterSubtitle))
        {
            var sStyle = new TextStyle(DefaultFont, Math.Clamp(outerR * 0.16f, 9f, 13f), style.TickText.ScaleAlpha(0.8f), Align: TextAlign.Center);
            canvas.DrawText(rg.CenterSubtitle, new RectF(cx - outerR, cy + 14f, outerR * 2f, 16f), in sStyle);
        }
        totalSegments++;
    }

    private static void RenderRadar(ref FrameCanvas canvas, RadarPlot rd, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        int axesCount = rd.AxesLabels.Count;
        if (axesCount < 3) return;
        float cx = dr.MidX, cy = dr.MidY;
        float radius = MathF.Max(18f, MathF.Min(dr.Width, dr.Height) * 0.38f);
        double maxV = Math.Max(1e-9, rd.MaxValue);
        var ring = new PointF[axesCount + 1];
        var gridStroke = new Stroke(style.MajorGrid, 1f);
        var lblStyle = new TextStyle(DefaultFont, 10f, style.TickText, Align: TextAlign.Center);

        int rings = Math.Clamp(rd.RingCount, 1, 8);
        for (int r = 1; r <= rings; r++)
        {
            float rr = radius * (r / (float)rings);
            for (int a = 0; a < axesCount; a++)
            {
                float ang = (-MathF.PI * 0.5f) + ((MathF.PI * 2f * a) / axesCount);
                ring[a] = new PointF(cx + (MathF.Cos(ang) * rr), cy + (MathF.Sin(ang) * rr));
            }
            ring[axesCount] = ring[0];
            canvas.DrawPolyline(gridStroke, ring);
        }
        for (int a = 0; a < axesCount; a++)
        {
            float ang = (-MathF.PI * 0.5f) + ((MathF.PI * 2f * a) / axesCount);
            float ex = cx + (MathF.Cos(ang) * radius), ey = cy + (MathF.Sin(ang) * radius);
            canvas.DrawLine(new PointF(cx, cy), new PointF(ex, ey), gridStroke);
            if (rd.ShowAxisLabels)
                canvas.DrawText(rd.AxesLabels[a], new RectF(cx + (MathF.Cos(ang) * (radius + 16f)) - 34f, cy + (MathF.Sin(ang) * (radius + 16f)) - 7f, 68f, 14f), in lblStyle);
        }

        var poly = new PointF[axesCount];
        var closed = new PointF[axesCount + 1];
        for (int s = 0; s < rd.Series.Count; s++)
        {
            RadarSeries ser = rd.Series[s];
            totalInput += ser.Values.Length;
            for (int a = 0; a < axesCount; a++)
            {
                double val = a < ser.Values.Length && double.IsFinite(ser.Values[a]) ? Math.Clamp(ser.Values[a] / maxV, 0.0, 1.0) : 0.0;
                float ang = (-MathF.PI * 0.5f) + ((MathF.PI * 2f * a) / axesCount);
                float rr = (float)(radius * val);
                poly[a] = new PointF(cx + (MathF.Cos(ang) * rr), cy + (MathF.Sin(ang) * rr));
                closed[a] = poly[a];
            }
            closed[axesCount] = poly[0];
            if (ser.FillAlpha > 0) canvas.FillPolygon(ser.Color.WithAlpha(ser.FillAlpha), poly);
            canvas.DrawPolyline(new Stroke(ser.Color, ser.LineWidth), closed);
            if (rd.ShowMarkers)
                for (int a = 0; a < axesCount; a++) canvas.FillCircle(poly[a], 3f, ser.Color);
            totalSegments += axesCount;
        }
    }

    private static void RenderPolar(ref FrameCanvas canvas, PolarPlot pl, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        int n = Math.Min(pl.Angles.Length, pl.Radii.Length);
        float cx = dr.MidX, cy = dr.MidY;
        float maxPxR = MathF.Max(18f, MathF.Min(dr.Width, dr.Height) * 0.40f);
        var gridStroke = new Stroke(style.MajorGrid, 1f);
        for (int r = 1; r <= 4; r++) canvas.StrokeCircle(cx, cy, maxPxR * (r * 0.25f), gridStroke);
        for (int a = 0; a < 8; a++)
        {
            float ang = a * (MathF.PI * 0.25f);
            canvas.DrawLine(new PointF(cx, cy), new PointF(cx + (MathF.Cos(ang) * maxPxR), cy - (MathF.Sin(ang) * maxPxR)), gridStroke);
        }
        if (n == 0) return;
        totalInput += n;
        double maxR = pl.EffectiveMaxRadius();
        int polyLen = pl.CloseLoop && n >= 3 ? n + 1 : n;
        var pts = new PointF[polyLen];
        for (int i = 0; i < n; i++)
        {
            double rad = pl.AnglesInDegrees ? pl.Angles[i] * (Math.PI / 180.0) : pl.Angles[i];
            double rv = pl.Radii[i];
            if (!double.IsFinite(rad) || !double.IsFinite(rv)) { pts[i] = new PointF(float.NaN, float.NaN); continue; }
            float rr = (float)((rv / maxR) * maxPxR);
            pts[i] = new PointF(cx + (MathF.Cos((float)rad) * rr), cy - (MathF.Sin((float)rad) * rr));
        }
        if (pl.CloseLoop && n >= 3) pts[n] = pts[0];
        if (pl.FillArea && n >= 3 && pl.FillAlpha > 0) canvas.FillPolygon(pl.Color.WithAlpha(pl.FillAlpha), pts.AsSpan(0, n));
        DrawPolylineWithGaps(ref canvas, pts, pl.Color, pl.LineWidth, LinePattern.Solid, false, ref totalSegments);
        if (pl.MarkerShape != MarkerShape.None)
            for (int i = 0; i < n; i++)
                if (float.IsFinite(pts[i].X) && float.IsFinite(pts[i].Y)) DrawMarker(ref canvas, pl.MarkerShape, pts[i].X, pts[i].Y, pl.MarkerSize, pl.Color);
    }

    private static void RenderFunnel(ref FrameCanvas canvas, FunnelPlot fn, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        int n = fn.Stages.Count;
        if (n == 0) return;
        totalInput += n;
        double maxV = 0.0;
        for (int i = 0; i < n; i++) if (double.IsFinite(fn.Stages[i].Value) && fn.Stages[i].Value > maxV) maxV = fn.Stages[i].Value;
        if (maxV <= 1e-12) return;

        float totalGap = fn.StageGap * Math.Max(0, n - 1);
        float sh = MathF.Max(8f, (dr.Height - totalGap) / n);
        float maxW = dr.Width * 0.90f;
        float cx = dr.MidX;
        var lblStyle = new TextStyle(DefaultFont, 10.5f, Color.White, Weight: 600, Align: TextAlign.Center);

        for (int i = 0; i < n; i++)
        {
            FunnelStage s = fn.Stages[i];
            double curFrac = double.IsFinite(s.Value) && s.Value > 0.0 ? Math.Clamp(s.Value / maxV, 0.05, 1.0) : 0.05;
            double nextFrac = i + 1 < n && double.IsFinite(fn.Stages[i + 1].Value) && fn.Stages[i + 1].Value > 0.0
                ? Math.Clamp(fn.Stages[i + 1].Value / maxV, 0.05, 1.0)
                : curFrac * 0.85;
            float y0 = dr.Y + (i * (sh + fn.StageGap)), y1 = y0 + sh;
            float w0 = (float)(maxW * curFrac) * 0.5f, w1 = (float)(maxW * nextFrac) * 0.5f;
            Span<PointF> quad = [new(cx - w0, y0), new(cx + w0, y0), new(cx + w1, y1), new(cx - w1, y1)];
            Color col = s.Color ?? ChartPalettes.GetSeriesColor(ChartPalettes.VistaAero, i);
            canvas.FillPolygon(col, quad);
            string txt = fn.ShowPercentages
                ? string.Create(CultureInfo.InvariantCulture, $"{s.Label} ({(s.Value / maxV) * 100.0:0.#}%)")
                : s.Label;
            canvas.DrawText(txt, new RectF(cx - w0, y0 + ((sh - 14f) * 0.5f), w0 * 2f, 14f), in lblStyle);
            totalSegments++;
        }
    }

    private static void RenderTreemap(ref FrameCanvas canvas, TreemapPlot tm, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        if (tm.Items.Count == 0) return;
        totalInput += tm.Items.Count;
        double[] vals = new double[tm.Items.Count];
        for (int i = 0; i < tm.Items.Count; i++) vals[i] = tm.Items[i].Value;
        TreemapLayoutRect[] rects = ChartStatistics.ComputeSquarifiedTreemap(vals, dr);
        var lblStyle = new TextStyle(DefaultFont, 10f, Color.White, Weight: 600, Align: TextAlign.Left);

        for (int i = 0; i < rects.Length; i++)
        {
            TreemapLayoutRect lr = rects[i];
            TreemapItem item = tm.Items[lr.SourceIndex];
            float pad = tm.Padding * 0.5f;
            var r = new RectF(lr.Bounds.X + pad, lr.Bounds.Y + pad, MathF.Max(1f, lr.Bounds.Width - tm.Padding), MathF.Max(1f, lr.Bounds.Height - tm.Padding));
            Color fill = item.Color ?? ChartPalettes.GetSeriesColor(ChartPalettes.ObsidianDark, lr.SourceIndex);
            canvas.FillRoundRect(r, tm.CornerRadius, fill);
            if (tm.ShowLabels && r.Width > 36f && r.Height > 18f)
                canvas.DrawText(item.Label, new RectF(r.X + 5f, r.Y + 4f, r.Width - 10f, 16f), in lblStyle);
            totalSegments++;
        }
    }
}

using System.Globalization;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotCanvasRenderer
{
    private static void RenderSparkline(ref FrameCanvas canvas, SparklinePlot sk, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments)
    {
        double[] vals = sk.Values;
        if (vals.Length == 0) return;
        totalInput += vals.Length;
        var pts = vals.Length <= 256 ? stackalloc PointF[vals.Length] : new PointF[vals.Length];
        int minIdx = -1, maxIdx = -1, lastIdx = -1;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;

        for (int i = 0; i < vals.Length; i++)
        {
            double v = vals[i];
            if (!double.IsFinite(v)) { pts[i] = new PointF(float.NaN, float.NaN); continue; }
            pts[i] = new PointF(coords.GetPixelX(i), coords.GetPixelY(v));
            if (v < minY) { minY = v; minIdx = i; }
            if (v > maxY) { maxY = v; maxIdx = i; }
            lastIdx = i;
        }
        if (sk.ShowAreaFill && sk.FillColor.A > 0) DrawAreaUnderCurve(ref canvas, pts, coords, dr, sk.FillColor);
        DrawPolylineWithGaps(ref canvas, pts, sk.LineColor, sk.LineWidth, LinePattern.Solid, sk.SmoothCurve, ref totalSegments);
        if (sk.ShowExtremaMarkers)
        {
            if (minIdx >= 0) canvas.FillCircle(pts[minIdx], 3.5f, sk.MinMarkerColor);
            if (maxIdx >= 0) canvas.FillCircle(pts[maxIdx], 3.5f, sk.MaxMarkerColor);
        }
        if (sk.ShowLastMarker && lastIdx >= 0) canvas.FillCircle(pts[lastIdx], 3.5f, sk.LastMarkerColor);
    }

    private static void RenderProgressBar(ref FrameCanvas canvas, ProgressBarPlot pb, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        int n = pb.Items.Count;
        if (n == 0) return;
        totalInput += n;
        double span = Math.Max(1e-9, pb.Max - pb.Min);
        bool horiz = pb.Orientation == BarOrientation.Horizontal;
        float slot = horiz ? (dr.Height / n) : (dr.Width / n);
        float thick = MathF.Max(4f, slot * Math.Clamp(pb.BarThicknessFraction, 0.15f, 0.9f));
        var lblStyle = new TextStyle(DefaultFont, 11f, pb.TextColor == default ? style.TickText : pb.TextColor, Weight: 600, Align: TextAlign.Left);
        var pctStyle = lblStyle with { Align = TextAlign.Right };

        for (int i = 0; i < n; i++)
        {
            ProgressItem item = pb.Items[i];
            double frac = double.IsFinite(item.Value) ? Math.Clamp((item.Value - pb.Min) / span, 0.0, 1.0) : 0.0;
            Color fill = item.Color ?? pb.FillColor;
            if (horiz)
            {
                float sy = dr.Y + (i * slot);
                float trackY = sy + ((slot - thick) * 0.5f);
                var track = new RectF(dr.X + 4f, trackY, MathF.Max(8f, dr.Width - 8f), thick);
                float r = MathF.Min(pb.CornerRadius, thick * 0.5f);
                canvas.FillRoundRect(track, r, pb.TrackColor);
                float fillW = (float)(track.Width * frac);
                if (fillW > 1f) canvas.FillRoundRect(new RectF(track.X, track.Y, MathF.Max(r * 2f, MathF.Min(track.Width, fillW)), track.Height), r, fill);
                if (pb.ShowLabels && !string.IsNullOrEmpty(item.Label))
                    canvas.DrawText(item.Label, new RectF(track.X, track.Y - 15f, track.Width * 0.7f, 14f), in lblStyle);
                if (pb.ShowPercentages)
                    canvas.DrawText(string.Create(CultureInfo.InvariantCulture, $"{frac * 100.0:0.#}%"), new RectF(track.Right - 56f, track.Y - 15f, 56f, 14f), in pctStyle);
            }
            else
            {
                float sx = dr.X + (i * slot);
                float trackX = sx + ((slot - thick) * 0.5f);
                var track = new RectF(trackX, dr.Y + 4f, thick, MathF.Max(8f, dr.Height - 8f));
                float r = MathF.Min(pb.CornerRadius, thick * 0.5f);
                canvas.FillRoundRect(track, r, pb.TrackColor);
                float fillH = (float)(track.Height * frac);
                if (fillH > 1f) canvas.FillRoundRect(new RectF(track.X, track.Bottom - fillH, track.Width, fillH), r, fill);
            }
            totalSegments++;
        }
    }

    private static void RenderBullet(ref FrameCanvas canvas, BulletPlot bl, CoordinateSystem coords, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        int n = bl.Items.Count;
        if (n == 0) return;
        totalInput += n;
        bool horiz = bl.Orientation == BarOrientation.Horizontal;
        float bandHalf = horiz ? (dr.Height / Math.Max(1, n)) * 0.34f : (dr.Width / Math.Max(1, n)) * 0.34f;
        var lblStyle = new TextStyle(DefaultFont, 10f, style.TickText, Align: TextAlign.Left);

        for (int i = 0; i < n; i++)
        {
            BulletItem b = bl.Items[i];
            if (horiz)
            {
                float x0 = coords.GetPixelX(0.0);
                float xPoor = coords.GetPixelX(b.PoorEnd), xSat = coords.GetPixelX(b.SatisfactoryEnd), xMax = coords.GetPixelX(b.MaxValue);
                float xAct = coords.GetPixelX(b.Actual), xTgt = coords.GetPixelX(b.Target);
                float cy, itemBandHalf;
                if (bl.ShowLabels && !string.IsNullOrEmpty(b.Label))
                {
                    float slotH = dr.Height / Math.Max(1, n);
                    float slotTop = dr.Y + (i * slotH);
                    canvas.DrawText(b.Label, new RectF(MathF.Min(x0, xMax) + 2f, slotTop, MathF.Max(12f, dr.Width - 6f), 13f), in lblStyle);
                    float barTop = slotTop + 14f;
                    float barH = MathF.Max(8f, slotH - 16f);
                    cy = barTop + (barH * 0.5f);
                    itemBandHalf = barH * 0.46f;
                }
                else
                {
                    cy = coords.GetPixelY(i);
                    itemBandHalf = bandHalf;
                }
                canvas.FillRect(new RectF(MathF.Min(x0, xMax), cy - itemBandHalf, MathF.Abs(xMax - x0), itemBandHalf * 2f), bl.GoodRangeColor);
                canvas.FillRect(new RectF(MathF.Min(x0, xSat), cy - itemBandHalf, MathF.Abs(xSat - x0), itemBandHalf * 2f), bl.SatisfactoryRangeColor);
                canvas.FillRect(new RectF(MathF.Min(x0, xPoor), cy - itemBandHalf, MathF.Abs(xPoor - x0), itemBandHalf * 2f), bl.PoorRangeColor);
                canvas.FillRect(new RectF(MathF.Min(x0, xAct), cy - (itemBandHalf * 0.42f), MathF.Max(2f, MathF.Abs(xAct - x0)), itemBandHalf * 0.84f), b.ActualColor ?? bl.ActualColor);
                canvas.DrawLine(new PointF(xTgt, cy - (itemBandHalf * 0.8f)), new PointF(xTgt, cy + (itemBandHalf * 0.8f)), new Stroke(bl.TargetColor, 2.5f));
            }
            else
            {
                float cx = coords.GetPixelX(i);
                float y0 = coords.GetPixelY(0.0);
                float yPoor = coords.GetPixelY(b.PoorEnd), ySat = coords.GetPixelY(b.SatisfactoryEnd), yMax = coords.GetPixelY(b.MaxValue);
                float yAct = coords.GetPixelY(b.Actual), yTgt = coords.GetPixelY(b.Target);
                canvas.FillRect(new RectF(cx - bandHalf, MathF.Min(y0, yMax), bandHalf * 2f, MathF.Abs(y0 - yMax)), bl.GoodRangeColor);
                canvas.FillRect(new RectF(cx - bandHalf, MathF.Min(y0, ySat), bandHalf * 2f, MathF.Abs(y0 - ySat)), bl.SatisfactoryRangeColor);
                canvas.FillRect(new RectF(cx - bandHalf, MathF.Min(y0, yPoor), bandHalf * 2f, MathF.Abs(y0 - yPoor)), bl.PoorRangeColor);
                canvas.FillRect(new RectF(cx - (bandHalf * 0.42f), MathF.Min(y0, yAct), bandHalf * 0.84f, MathF.Max(2f, MathF.Abs(y0 - yAct))), b.ActualColor ?? bl.ActualColor);
                canvas.DrawLine(new PointF(cx - (bandHalf * 0.8f), yTgt), new PointF(cx + (bandHalf * 0.8f), yTgt), new Stroke(bl.TargetColor, 2.5f));
            }
            totalSegments++;
        }
    }

    private static void RenderBox(ref FrameCanvas canvas, BoxPlot bx, CoordinateSystem coords, ref int totalInput, ref int totalSegments)
    {
        if (bx.Boxes.Count == 0) return;
        totalInput += bx.Boxes.Count;
        double half = bx.BoxWidth * 0.5;
        for (int i = 0; i < bx.Boxes.Count; i++)
        {
            BoxGroupItem b = bx.Boxes[i];
            if (!b.Summary.IsValid) continue;
            float cx = coords.GetPixelX(b.Position);
            float xl = coords.GetPixelX(b.Position - half), xr = coords.GetPixelX(b.Position + half);
            float yQ1 = coords.GetPixelY(b.Summary.Q1), yQ3 = coords.GetPixelY(b.Summary.Q3);
            float yMed = coords.GetPixelY(b.Summary.Median);
            float yWL = coords.GetPixelY(b.Summary.WhiskerLow), yWH = coords.GetPixelY(b.Summary.WhiskerHigh);
            Color strokeCol = b.Color ?? bx.StrokeColor;
            Color fillCol = b.Color?.WithAlpha(bx.FillColor.A) ?? bx.FillColor;
            var s = new Stroke(strokeCol, 1.5f);
            float capW = MathF.Max(4f, MathF.Abs(xr - xl) * 0.35f);

            canvas.DrawLine(new PointF(cx, yWH), new PointF(cx, MathF.Min(yQ1, yQ3)), s);
            canvas.DrawLine(new PointF(cx, MathF.Max(yQ1, yQ3)), new PointF(cx, yWL), s);
            canvas.DrawLine(new PointF(cx - capW, yWH), new PointF(cx + capW, yWH), s);
            canvas.DrawLine(new PointF(cx - capW, yWL), new PointF(cx + capW, yWL), s);

            var rect = new RectF(MathF.Min(xl, xr), MathF.Min(yQ1, yQ3), MathF.Max(4f, MathF.Abs(xr - xl)), MathF.Max(2f, MathF.Abs(yQ1 - yQ3)));
            canvas.FillRoundRect(rect, 2f, fillCol);
            canvas.StrokeRoundRect(rect, 2f, s);
            canvas.DrawLine(new PointF(rect.Left, yMed), new PointF(rect.Right, yMed), new Stroke(bx.MedianColor, 2f));
            if (bx.ShowMean && double.IsFinite(b.Summary.Mean)) DrawMarker(ref canvas, MarkerShape.Diamond, cx, coords.GetPixelY(b.Summary.Mean), 6f, bx.MedianColor);
            if (bx.ShowOutliers)
            {
                for (int o = 0; o < b.Summary.Outliers.Length; o++)
                    DrawMarker(ref canvas, MarkerShape.OpenCircle, cx, coords.GetPixelY(b.Summary.Outliers[o]), 4.5f, strokeCol);
            }
            totalSegments++;
        }
    }

    private static void RenderViolin(ref FrameCanvas canvas, ViolinPlot vp, CoordinateSystem coords, ref int totalInput, ref int totalSegments)
    {
        if (vp.Violins.Count == 0) return;
        totalInput += vp.Violins.Count;
        double half = vp.MaxWidth * 0.5;
        for (int i = 0; i < vp.Violins.Count; i++)
        {
            ViolinGroupItem v = vp.Violins[i];
            int m = Math.Min(v.Positions.Length, v.Densities.Length);
            if (m < 3) continue;
            double maxD = 0.0;
            for (int k = 0; k < m; k++) if (double.IsFinite(v.Densities[k]) && v.Densities[k] > maxD) maxD = v.Densities[k];
            if (maxD <= 1e-12) continue;

            var poly = new PointF[m * 2];
            for (int k = 0; k < m; k++)
            {
                double offset = (v.Densities[k] / maxD) * half;
                float py = coords.GetPixelY(v.Positions[k]);
                poly[k] = new PointF(coords.GetPixelX(v.Position + offset), py);
                poly[(m * 2) - 1 - k] = new PointF(coords.GetPixelX(v.Position - offset), py);
            }
            Color fill = v.Color?.WithAlpha(vp.FillColor.A) ?? vp.FillColor;
            Color stroke = v.Color ?? vp.StrokeColor;
            canvas.FillPolygon(fill, poly);
            canvas.DrawPolyline(new Stroke(stroke, 1.4f), poly);
            if (poly.Length >= 2) canvas.DrawLine(poly[^1], poly[0], new Stroke(stroke, 1.4f));

            if (vp.ShowInnerBox && v.Summary.IsValid)
            {
                float cx = coords.GetPixelX(v.Position);
                canvas.DrawLine(new PointF(cx, coords.GetPixelY(v.Summary.WhiskerHigh)), new PointF(cx, coords.GetPixelY(v.Summary.WhiskerLow)), new Stroke(stroke, 1.2f));
                float yQ1 = coords.GetPixelY(v.Summary.Q1), yQ3 = coords.GetPixelY(v.Summary.Q3);
                canvas.FillRect(new RectF(cx - 3.5f, MathF.Min(yQ1, yQ3), 7f, MathF.Max(2f, MathF.Abs(yQ1 - yQ3))), stroke);
                canvas.FillCircle(cx, coords.GetPixelY(v.Summary.Median), 2.5f, Color.White);
            }
            totalSegments++;
        }
    }

    private static void RenderWaterfall(ref FrameCanvas canvas, WaterfallPlot wf, CoordinateSystem coords, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        if (wf.Steps.Count == 0) return;
        totalInput += wf.Steps.Count;
        double half = wf.BarWidth * 0.5;
        double running = 0.0, prevEnd = 0.0;
        var connStroke = BuildStroke(wf.ConnectorColor, 1f, LinePattern.Dashed);
        var lblStyle = new TextStyle(DefaultFont, 9.5f, style.TickText, Align: TextAlign.Center);

        for (int i = 0; i < wf.Steps.Count; i++)
        {
            WaterfallStep s = wf.Steps[i];
            if (!double.IsFinite(s.Delta)) continue;
            double v0, v1;
            if (s.IsTotal) { v0 = 0.0; v1 = s.Delta; running = s.Delta; }
            else { v0 = running; v1 = running + s.Delta; running = v1; }

            float x0 = coords.GetPixelX(i - half), x1 = coords.GetPixelX(i + half);
            float y0 = coords.GetPixelY(Math.Max(v0, v1)), y1 = coords.GetPixelY(Math.Min(v0, v1));
            var rect = new RectF(MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(2f, MathF.Abs(x1 - x0)), MathF.Max(2f, MathF.Abs(y1 - y0)));
            Color fill = s.Color ?? (s.IsTotal ? wf.TotalColor : (s.Delta >= 0.0 ? wf.PositiveColor : wf.NegativeColor));
            canvas.FillRoundRect(rect, 2f, fill);

            if (wf.ShowConnectors && i > 0)
            {
                float pyConn = coords.GetPixelY(prevEnd);
                canvas.DrawLine(new PointF(coords.GetPixelX(i - 1 + half), pyConn), new PointF(rect.Left, pyConn), connStroke);
            }
            if (wf.ShowValueLabels)
            {
                string txt = s.IsTotal ? TickGenerator.FormatNumber(s.Delta) : (s.Delta >= 0 ? "+" : "") + TickGenerator.FormatNumber(s.Delta);
                canvas.DrawText(txt, new RectF(rect.MidX - 28f, rect.Top - 15f, 56f, 14f), in lblStyle);
            }
            prevEnd = running;
            totalSegments++;
        }
    }
}

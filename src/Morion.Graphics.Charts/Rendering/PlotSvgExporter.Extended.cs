using System.Globalization;
using System.Text;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Statistics;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotSvgExporter
{
    private static void EmitSvgExtended(StringBuilder sb, IPlottable p, CoordinateSystem coords, RectF dr, PlotStyleColors style)
    {
        switch (p)
        {
            case SparklinePlot sk:
                EmitSvgUniformPolyline(sb, sk.Values, 0.0, 1.0, coords, sk.LineColor, sk.LineWidth, LinePattern.Solid);
                break;
            case ProgressBarPlot pb:
                double span = Math.Max(1e-9, pb.Max - pb.Min);
                float slot = dr.Height / Math.Max(1, pb.Items.Count);
                for (int i = 0; i < pb.Items.Count; i++)
                {
                    double frac = double.IsFinite(pb.Items[i].Value) ? Math.Clamp((pb.Items[i].Value - pb.Min) / span, 0.0, 1.0) : 0.0;
                    float y = dr.Y + (i * slot) + (slot * 0.25f), h = MathF.Max(4f, slot * 0.5f);
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(dr.X)}\" y=\"{F(y)}\" width=\"{F(dr.Width)}\" height=\"{F(h)}\" rx=\"{F(pb.CornerRadius)}\" {FillAttr(pb.TrackColor)} />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(dr.X)}\" y=\"{F(y)}\" width=\"{F((float)(dr.Width * frac))}\" height=\"{F(h)}\" rx=\"{F(pb.CornerRadius)}\" {FillAttr(pb.Items[i].Color ?? pb.FillColor)} />\n");
                }
                break;
            case BulletPlot bl:
                for (int i = 0; i < bl.Items.Count; i++)
                {
                    BulletItem b = bl.Items[i];
                    float cy = coords.GetPixelY(i), x0 = coords.GetPixelX(0.0);
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(x0)}\" y=\"{F(cy - 10f)}\" width=\"{F(MathF.Abs(coords.GetPixelX(b.MaxValue) - x0))}\" height=\"20\" {FillAttr(bl.GoodRangeColor)} />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(x0)}\" y=\"{F(cy - 4f)}\" width=\"{F(MathF.Abs(coords.GetPixelX(b.Actual) - x0))}\" height=\"8\" {FillAttr(b.ActualColor ?? bl.ActualColor)} />\n");
                    float tx = coords.GetPixelX(b.Target);
                    sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(tx)}\" y1=\"{F(cy - 9f)}\" x2=\"{F(tx)}\" y2=\"{F(cy + 9f)}\" {StrokeAttr(bl.TargetColor)} stroke-width=\"2\" />\n");
                }
                break;
            case BoxPlot bx:
                for (int i = 0; i < bx.Boxes.Count; i++)
                {
                    BoxGroupItem b = bx.Boxes[i];
                    if (!b.Summary.IsValid) continue;
                    float cx = coords.GetPixelX(b.Position), hw = MathF.Abs(coords.GetPixelX(b.Position + (bx.BoxWidth * 0.5)) - cx);
                    float y1 = coords.GetPixelY(b.Summary.Q3), y2 = coords.GetPixelY(b.Summary.Q1), ym = coords.GetPixelY(b.Summary.Median);
                    sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(cx)}\" y1=\"{F(coords.GetPixelY(b.Summary.WhiskerHigh))}\" x2=\"{F(cx)}\" y2=\"{F(coords.GetPixelY(b.Summary.WhiskerLow))}\" {StrokeAttr(b.Color ?? bx.StrokeColor)} stroke-width=\"1.4\" />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(cx - hw)}\" y=\"{F(MathF.Min(y1, y2))}\" width=\"{F(hw * 2f)}\" height=\"{F(MathF.Max(2f, MathF.Abs(y2 - y1)))}\" {FillAttr(b.Color ?? bx.FillColor)} {StrokeAttr(b.Color ?? bx.StrokeColor)} stroke-width=\"1.2\" />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(cx - hw)}\" y1=\"{F(ym)}\" x2=\"{F(cx + hw)}\" y2=\"{F(ym)}\" {StrokeAttr(bx.MedianColor)} stroke-width=\"2\" />\n");
                }
                break;
            case ViolinPlot vp:
                for (int i = 0; i < vp.Violins.Count; i++)
                {
                    ViolinGroupItem v = vp.Violins[i];
                    int m = Math.Min(v.Positions.Length, v.Densities.Length);
                    if (m < 3) continue;
                    double maxD = 0.0;
                    for (int k = 0; k < m; k++) if (double.IsFinite(v.Densities[k]) && v.Densities[k] > maxD) maxD = v.Densities[k];
                    if (maxD <= 1e-12) continue;
                    sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(v.Color?.WithAlpha(vp.FillColor.A) ?? vp.FillColor)} {StrokeAttr(v.Color ?? vp.StrokeColor)} points=\"");
                    for (int k = 0; k < m; k++) sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(v.Position + ((v.Densities[k] / maxD) * vp.MaxWidth * 0.5)))},{F(coords.GetPixelY(v.Positions[k]))} ");
                    for (int k = m - 1; k >= 0; k--) sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(v.Position - ((v.Densities[k] / maxD) * vp.MaxWidth * 0.5)))},{F(coords.GetPixelY(v.Positions[k]))} ");
                    sb.Append("\" />\n");
                }
                break;
            case WaterfallPlot wf:
                double run = 0.0;
                for (int i = 0; i < wf.Steps.Count; i++)
                {
                    WaterfallStep s = wf.Steps[i];
                    double v0 = s.IsTotal ? 0.0 : run;
                    double v1 = s.IsTotal ? s.Delta : run + s.Delta;
                    run = v1;
                    float x0 = coords.GetPixelX(i - (wf.BarWidth * 0.5)), x1 = coords.GetPixelX(i + (wf.BarWidth * 0.5));
                    float y0 = coords.GetPixelY(Math.Max(v0, v1)), y1 = coords.GetPixelY(Math.Min(v0, v1));
                    Color col = s.Color ?? (s.IsTotal ? wf.TotalColor : (s.Delta >= 0 ? wf.PositiveColor : wf.NegativeColor));
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(MathF.Min(x0, x1))}\" y=\"{F(MathF.Min(y0, y1))}\" width=\"{F(MathF.Max(2f, MathF.Abs(x1 - x0)))}\" height=\"{F(MathF.Max(2f, MathF.Abs(y1 - y0)))}\" {FillAttr(col)} />\n");
                }
                break;
            case PiePlot pie: EmitSvgPie(sb, pie, dr, style); break;
            case RadialGaugePlot rg:
                float r = MathF.Max(16f, MathF.Min(dr.Width, dr.Height) * 0.42f);
                sb.Append(CultureInfo.InvariantCulture, $"    <circle cx=\"{F(dr.MidX)}\" cy=\"{F(dr.MidY)}\" r=\"{F(r)}\" fill=\"none\" {StrokeAttr(rg.TrackColor)} stroke-width=\"{F(r * rg.ThicknessFraction)}\" />\n");
                sb.Append(CultureInfo.InvariantCulture, $"    <text x=\"{F(dr.MidX)}\" y=\"{F(dr.MidY + 5f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"16\" font-weight=\"700\" {FillAttr(rg.TextColor ?? style.TitleText)}>{Esc(string.Create(CultureInfo.InvariantCulture, $"{rg.Value:0.#}{rg.UnitText}"))}</text>\n");
                break;
            case RadarPlot rd: EmitSvgRadar(sb, rd, dr); break;
            case PolarPlot pl: EmitSvgPolar(sb, pl, dr); break;
            case FunnelPlot fn: EmitSvgFunnel(sb, fn, dr); break;
            case TreemapPlot tm: EmitSvgTreemap(sb, tm, dr); break;
            case AxisLinePlot al:
                if (al.IsHorizontal) sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(dr.X)}\" y1=\"{F(coords.GetPixelY(al.Position))}\" x2=\"{F(dr.Right)}\" y2=\"{F(coords.GetPixelY(al.Position))}\" {StrokeAttr(al.Color)} stroke-width=\"{F(al.LineWidth)}\"{DashAttr(al.LinePattern)} />\n");
                else sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(coords.GetPixelX(al.Position))}\" y1=\"{F(dr.Y)}\" x2=\"{F(coords.GetPixelX(al.Position))}\" y2=\"{F(dr.Bottom)}\" {StrokeAttr(al.Color)} stroke-width=\"{F(al.LineWidth)}\"{DashAttr(al.LinePattern)} />\n");
                break;
            case AxisSpanPlot spn:
                if (spn.IsHorizontal)
                {
                    float y0 = coords.GetPixelY(spn.End), y1 = coords.GetPixelY(spn.Start);
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(dr.X)}\" y=\"{F(MathF.Min(y0, y1))}\" width=\"{F(dr.Width)}\" height=\"{F(MathF.Max(1f, MathF.Abs(y1 - y0)))}\" {FillAttr(spn.FillColor)} />\n");
                }
                else
                {
                    float x0 = coords.GetPixelX(spn.Start), x1 = coords.GetPixelX(spn.End);
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(MathF.Min(x0, x1))}\" y=\"{F(dr.Y)}\" width=\"{F(MathF.Max(1f, MathF.Abs(x1 - x0)))}\" height=\"{F(dr.Height)}\" {FillAttr(spn.FillColor)} />\n");
                }
                break;
            case CrosshairPlot ch:
                if (double.IsFinite(ch.X)) sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(coords.GetPixelX(ch.X))}\" y1=\"{F(dr.Y)}\" x2=\"{F(coords.GetPixelX(ch.X))}\" y2=\"{F(dr.Bottom)}\" {StrokeAttr(ch.Color)} stroke-width=\"{F(ch.LineWidth)}\"{DashAttr(ch.LinePattern)} />\n");
                if (double.IsFinite(ch.Y)) sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(dr.X)}\" y1=\"{F(coords.GetPixelY(ch.Y))}\" x2=\"{F(dr.Right)}\" y2=\"{F(coords.GetPixelY(ch.Y))}\" {StrokeAttr(ch.Color)} stroke-width=\"{F(ch.LineWidth)}\"{DashAttr(ch.LinePattern)} />\n");
                break;
            case AnnotationPlot ann:
                RectF rAnn = ann.ComputePixelRect(coords, dr);
                if (!rAnn.IsEmpty)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(rAnn.X)}\" y=\"{F(rAnn.Y)}\" width=\"{F(rAnn.Width)}\" height=\"{F(rAnn.Height)}\" rx=\"3\" {FillAttr(ann.BackgroundColor)} {StrokeAttr(ann.BorderColor)} />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <text x=\"{F(rAnn.X + 6f)}\" y=\"{F(rAnn.MidY + 4f)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"{F(ann.FontSize)}\" {FillAttr(ann.TextColor)}>{Esc(ann.Text)}</text>\n");
                }
                break;
        }
    }

    private static void EmitSvgPie(StringBuilder sb, PiePlot pie, RectF dr, PlotStyleColors style)
    {
        double total = pie.ComputeVisibleTotal();
        if (total <= 1e-12) return;
        float cx = dr.MidX, cy = dr.MidY, outerR = MathF.Max(16f, MathF.Min(dr.Width, dr.Height) * 0.40f), innerR = outerR * pie.InnerFraction;
        float ang = pie.StartAngleDegrees * (MathF.PI / 180f);
        for (int i = 0; i < pie.Slices.Count; i++)
        {
            double v = pie.GetSliceValue(i);
            if (!pie.IsSliceVisible(i) || !double.IsFinite(v) || v <= 0.0) continue;
            float sweep = (float)((v / total) * Math.PI * 2.0);
            float mid = ang + (sweep * 0.5f), ex = cx + (MathF.Cos(mid) * outerR * pie.EffectiveExplode(i)), ey = cy + (MathF.Sin(mid) * outerR * pie.EffectiveExplode(i));
            int segs = Math.Clamp((int)MathF.Ceiling(sweep * 14f), 6, 48);
            sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(pie.Slices[i].Color)} points=\"");
            if (innerR <= 0.5f) sb.Append(CultureInfo.InvariantCulture, $"{F(ex)},{F(ey)} ");
            for (int s = 0; s <= segs; s++) { float a = ang + (sweep * (s / (float)segs)); sb.Append(CultureInfo.InvariantCulture, $"{F(ex + (MathF.Cos(a) * outerR))},{F(ey + (MathF.Sin(a) * outerR))} "); }
            if (innerR > 0.5f) for (int s = segs; s >= 0; s--) { float a = ang + (sweep * (s / (float)segs)); sb.Append(CultureInfo.InvariantCulture, $"{F(ex + (MathF.Cos(a) * innerR))},{F(ey + (MathF.Sin(a) * innerR))} "); }
            sb.Append("\" />\n");
            ang += sweep;
        }
        if (!string.IsNullOrEmpty(pie.CenterTitle) && innerR > 12f)
            sb.Append(CultureInfo.InvariantCulture, $"    <text x=\"{F(cx)}\" y=\"{F(cy + 4f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"14\" font-weight=\"700\" {FillAttr(style.TitleText)}>{Esc(pie.CenterTitle)}</text>\n");
    }

    private static void EmitSvgRadar(StringBuilder sb, RadarPlot rd, RectF dr)
    {
        int n = rd.AxesLabels.Count;
        if (n < 3) return;
        float cx = dr.MidX, cy = dr.MidY, r = MathF.Max(18f, MathF.Min(dr.Width, dr.Height) * 0.38f);
        double maxV = Math.Max(1e-9, rd.MaxValue);
        for (int s = 0; s < rd.Series.Count; s++)
        {
            RadarSeries ser = rd.Series[s];
            sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(ser.Color.WithAlpha(ser.FillAlpha))} {StrokeAttr(ser.Color)} stroke-width=\"{F(ser.LineWidth)}\" points=\"");
            for (int a = 0; a < n; a++)
            {
                double val = a < ser.Values.Length && double.IsFinite(ser.Values[a]) ? Math.Clamp(ser.Values[a] / maxV, 0.0, 1.0) : 0.0;
                float ang = (-MathF.PI * 0.5f) + ((MathF.PI * 2f * a) / n);
                sb.Append(CultureInfo.InvariantCulture, $"{F(cx + (float)(MathF.Cos(ang) * r * val))},{F(cy + (float)(MathF.Sin(ang) * r * val))} ");
            }
            sb.Append("\" />\n");
        }
    }

    private static void EmitSvgPolar(StringBuilder sb, PolarPlot pl, RectF dr)
    {
        int n = Math.Min(pl.Angles.Length, pl.Radii.Length);
        if (n < 2) return;
        float cx = dr.MidX, cy = dr.MidY, maxPxR = MathF.Max(18f, MathF.Min(dr.Width, dr.Height) * 0.40f);
        double maxR = pl.EffectiveMaxRadius();
        sb.Append(CultureInfo.InvariantCulture, $"    <polyline fill=\"none\" {StrokeAttr(pl.Color)} stroke-width=\"{F(pl.LineWidth)}\" points=\"");
        for (int i = 0; i < n; i++)
        {
            double rad = pl.AnglesInDegrees ? pl.Angles[i] * (Math.PI / 180.0) : pl.Angles[i];
            float rr = (float)((pl.Radii[i] / maxR) * maxPxR);
            sb.Append(CultureInfo.InvariantCulture, $"{F(cx + (MathF.Cos((float)rad) * rr))},{F(cy - (MathF.Sin((float)rad) * rr))} ");
        }
        sb.Append("\" />\n");
    }

    private static void EmitSvgFunnel(StringBuilder sb, FunnelPlot fn, RectF dr)
    {
        int n = fn.Stages.Count;
        if (n == 0) return;
        double maxV = 0.0;
        for (int i = 0; i < n; i++) maxV = Math.Max(maxV, fn.Stages[i].Value);
        if (maxV <= 1e-12) return;
        float sh = MathF.Max(8f, (dr.Height - (fn.StageGap * Math.Max(0, n - 1))) / n), maxW = dr.Width * 0.9f, cx = dr.MidX;
        for (int i = 0; i < n; i++)
        {
            double f0 = Math.Clamp(fn.Stages[i].Value / maxV, 0.05, 1.0);
            double f1 = i + 1 < n ? Math.Clamp(fn.Stages[i + 1].Value / maxV, 0.05, 1.0) : f0 * 0.85;
            float y0 = dr.Y + (i * (sh + fn.StageGap)), y1 = y0 + sh;
            float w0 = (float)(maxW * f0) * 0.5f, w1 = (float)(maxW * f1) * 0.5f;
            sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(fn.Stages[i].Color ?? fn.DefaultColor)} points=\"{F(cx - w0)},{F(y0)} {F(cx + w0)},{F(y0)} {F(cx + w1)},{F(y1)} {F(cx - w1)},{F(y1)}\" />\n");
        }
    }

    private static void EmitSvgTreemap(StringBuilder sb, TreemapPlot tm, RectF dr)
    {
        if (tm.Items.Count == 0) return;
        double[] vals = new double[tm.Items.Count];
        for (int i = 0; i < tm.Items.Count; i++) vals[i] = tm.Items[i].Value;
        TreemapLayoutRect[] rects = ChartStatistics.ComputeSquarifiedTreemap(vals, dr);
        for (int i = 0; i < rects.Length; i++)
        {
            TreemapLayoutRect lr = rects[i];
            TreemapItem item = tm.Items[lr.SourceIndex];
            sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(lr.Bounds.X)}\" y=\"{F(lr.Bounds.Y)}\" width=\"{F(lr.Bounds.Width)}\" height=\"{F(lr.Bounds.Height)}\" rx=\"{F(tm.CornerRadius)}\" {FillAttr(item.Color ?? tm.DefaultColor)} />\n");
        }
    }
}

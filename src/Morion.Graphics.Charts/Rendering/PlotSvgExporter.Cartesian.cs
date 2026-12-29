using System.Buffers;
using System.Globalization;
using System.Text;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotSvgExporter
{
    private static void EmitSvgPlottable(StringBuilder sb, IPlottable p, CoordinateSystem coords, RectF dr, PlotStyleColors style)
    {
        switch (p)
        {
            case SignalPlot sp: EmitSvgSignal(sb, sp, coords, dr); break;
            case SignalXYPlot sxy: EmitSvgPolyline(sb, sxy.Xs, sxy.Ys, coords, sxy.Color, sxy.LineWidth, sxy.LinePattern); break;
            case DataStreamerPlot ds:
                if (ds.Count >= 2)
                {
                    double[] vals = ArrayPool<double>.Shared.Rent(ds.Count);
                    try
                    {
                        int n = ds.CopyOrderedSamples(vals.AsSpan(0, ds.Count));
                        EmitSvgUniformPolyline(sb, vals.AsSpan(0, n), 0.0, ds.SamplePeriod, coords, ds.Color, ds.LineWidth, LinePattern.Solid);
                    }
                    finally { ArrayPool<double>.Shared.Return(vals); }
                }
                break;
            case ScatterPlot sc:
                if (sc.ConnectPoints) EmitSvgPolyline(sb, sc.Xs, sc.Ys, coords, sc.Color, sc.LineWidth, sc.LinePattern);
                if (sc.MarkerShape != MarkerShape.None)
                {
                    int n = Math.Min(sc.Xs.Length, sc.Ys.Length);
                    int step = n > 600 ? Math.Max(1, n / 300) : 1;
                    for (int i = 0; i < n; i += step)
                    {
                        if (!double.IsFinite(sc.Xs[i]) || !double.IsFinite(sc.Ys[i])) continue;
                        sb.Append(CultureInfo.InvariantCulture, $"    <circle cx=\"{F(coords.GetPixelX(sc.Xs[i]))}\" cy=\"{F(coords.GetPixelY(sc.Ys[i]))}\" r=\"{F(sc.MarkerSize * 0.5f)}\" {FillAttr(sc.Color)} />\n");
                    }
                }
                break;
            case BarPlot bp: EmitSvgBars(sb, bp, coords); break;
            case HistogramPlot hp: EmitSvgBars(sb, hp.InnerBars, coords); break;
            case CandlestickPlot cs: EmitSvgCandlestick(sb, cs, coords); break;
            case HeatmapPlot hm: EmitSvgHeatmap(sb, hm, coords); break;
            case FillYPlot fy: EmitSvgFillY(sb, fy, coords); break;
            case ErrorBarsPlot eb: EmitSvgErrorBars(sb, eb, coords); break;
            case StepLinePlot sl: EmitSvgStepLine(sb, sl, coords); break;
            case BubblePlot bb: EmitSvgBubble(sb, bb, coords); break;
            case LollipopPlot lp: EmitSvgLollipop(sb, lp, coords); break;
            case StackedAreaPlot sa: EmitSvgStackedArea(sb, sa, coords); break;
            default: EmitSvgExtended(sb, p, coords, dr, style); break;
        }
    }

    private static void EmitSvgSignal(StringBuilder sb, SignalPlot sp, CoordinateSystem coords, RectF dr)
    {
        if (sp.Values.Length == 0) return;
        if (sp.FillUnderCurve && sp.FillAlpha > 0)
        {
            float rawBase = coords.GetPixelY(0.0);
            float basePy = float.IsFinite(rawBase) ? Math.Clamp(rawBase, dr.Y, dr.Bottom) : (coords.IsYInverted ? dr.Y : dr.Bottom);
            Color fillCol = sp.Color.WithAlpha(sp.FillAlpha);
            int n = sp.Values.Length;
            int step = n > 1000 ? Math.Max(1, n / 500) : 1;
            int runStartIdx = -1;
            float lastX = 0f;
            bool open = false;
            for (int i = 0; i < n; i += step)
            {
                double v = sp.Values[i];
                if (!double.IsFinite(v))
                {
                    if (open)
                    {
                        float startX = coords.GetPixelX(sp.XOffset + (runStartIdx * sp.Period));
                        sb.Append(CultureInfo.InvariantCulture, $"{F(lastX)},{F(basePy)} {F(startX)},{F(basePy)}\" />\n");
                        open = false;
                    }
                    continue;
                }
                float px = coords.GetPixelX(sp.XOffset + (i * sp.Period));
                float py = coords.GetPixelY(v);
                if (!float.IsFinite(px) || !float.IsFinite(py)) continue;
                if (!open)
                {
                    runStartIdx = i;
                    sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(fillCol)} points=\"");
                    open = true;
                }
                sb.Append(CultureInfo.InvariantCulture, $"{F(px)},{F(py)} ");
                lastX = px;
            }
            if (open)
            {
                float startX = coords.GetPixelX(sp.XOffset + (runStartIdx * sp.Period));
                sb.Append(CultureInfo.InvariantCulture, $"{F(lastX)},{F(basePy)} {F(startX)},{F(basePy)}\" />\n");
            }
        }
        EmitSvgUniformPolyline(sb, sp.Values, sp.XOffset, sp.Period, coords, sp.Color, sp.LineWidth, sp.LinePattern);
    }

    private static void EmitSvgUniformPolyline(StringBuilder sb, ReadOnlySpan<double> ys, double xOffset, double period, CoordinateSystem coords, Color color, float lw, LinePattern pat)
    {
        int n = ys.Length;
        int step = n > 1000 ? Math.Max(1, n / 500) : 1;
        bool open = false;
        for (int i = 0; i < n; i += step)
        {
            double v = ys[i];
            if (!double.IsFinite(v)) { if (open) { sb.Append("\" />\n"); open = false; } continue; }
            if (!open) { sb.Append(CultureInfo.InvariantCulture, $"    <polyline fill=\"none\" {StrokeAttr(color)} stroke-width=\"{F(lw)}\"{DashAttr(pat)} points=\""); open = true; }
            sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(xOffset + (i * period)))},{F(coords.GetPixelY(v))} ");
        }
        if (open) sb.Append("\" />\n");
    }

    private static void EmitSvgPolyline(StringBuilder sb, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, CoordinateSystem coords, Color color, float lw, LinePattern pat)
    {
        int n = Math.Min(xs.Length, ys.Length);
        int step = n > 1000 ? Math.Max(1, n / 500) : 1;
        bool open = false;
        for (int i = 0; i < n; i += step)
        {
            if (!double.IsFinite(xs[i]) || !double.IsFinite(ys[i])) { if (open) { sb.Append("\" />\n"); open = false; } continue; }
            if (!open) { sb.Append(CultureInfo.InvariantCulture, $"    <polyline fill=\"none\" {StrokeAttr(color)} stroke-width=\"{F(lw)}\"{DashAttr(pat)} points=\""); open = true; }
            sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(xs[i]))},{F(coords.GetPixelY(ys[i]))} ");
        }
        if (open) sb.Append("\" />\n");
    }

    private static void EmitSvgBars(StringBuilder sb, BarPlot bp, CoordinateSystem coords)
    {
        double half = bp.BarWidth * 0.5;
        bool horiz = bp.Orientation == BarOrientation.Horizontal;
        for (int i = 0; i < bp.Bars.Count; i++)
        {
            BarItem? b = bp.Bars[i];
            if (b is null || !double.IsFinite(b.Position) || !double.IsFinite(b.Value) || !double.IsFinite(b.ValueBase)) continue;
            float x0 = horiz ? coords.GetPixelX(Math.Min(b.ValueBase, b.Value)) : coords.GetPixelX(b.Position - half);
            float x1 = horiz ? coords.GetPixelX(Math.Max(b.ValueBase, b.Value)) : coords.GetPixelX(b.Position + half);
            float y0 = horiz ? coords.GetPixelY(b.Position + half) : coords.GetPixelY(Math.Max(b.ValueBase, b.Value));
            float y1 = horiz ? coords.GetPixelY(b.Position - half) : coords.GetPixelY(Math.Min(b.ValueBase, b.Value));
            Color fill = b.FillColor ?? bp.FillColor;
            sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(MathF.Min(x0, x1))}\" y=\"{F(MathF.Min(y0, y1))}\" width=\"{F(MathF.Max(1f, MathF.Abs(x1 - x0)))}\" height=\"{F(MathF.Max(1f, MathF.Abs(y1 - y0)))}\" rx=\"{F(bp.CornerRadius)}\" {FillAttr(fill)} />\n");
        }
    }

    private static void EmitSvgCandlestick(StringBuilder sb, CandlestickPlot cs, CoordinateSystem coords)
    {
        for (int i = 0; i < cs.Bars.Count; i++)
        {
            OhlcBar b = cs.Bars[i];
            if (!CandlestickPlot.IsFiniteBar(in b)) continue;
            Color col = b.IsBullish ? cs.BullishColor : cs.BearishColor;
            float cx = coords.GetPixelX(b.Position), yH = coords.GetPixelY(b.High), yL = coords.GetPixelY(b.Low);
            float yO = coords.GetPixelY(b.Open), yC = coords.GetPixelY(b.Close);
            float hw = Math.Clamp(MathF.Abs(coords.GetPixelX(b.Position + (b.Span * 0.5)) - cx) * 0.85f, 1.5f, 18f);
            sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(cx)}\" y1=\"{F(yH)}\" x2=\"{F(cx)}\" y2=\"{F(yL)}\" {StrokeAttr(col)} stroke-width=\"1.4\" />\n");
            if (cs.IsOhlcMode)
            {
                sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(cx - hw)}\" y1=\"{F(yO)}\" x2=\"{F(cx)}\" y2=\"{F(yO)}\" {StrokeAttr(col)} stroke-width=\"1.8\" />\n");
                sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(cx)}\" y1=\"{F(yC)}\" x2=\"{F(cx + hw)}\" y2=\"{F(yC)}\" {StrokeAttr(col)} stroke-width=\"1.8\" />\n");
            }
            else sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(cx - hw)}\" y=\"{F(MathF.Min(yO, yC))}\" width=\"{F(hw * 2f)}\" height=\"{F(MathF.Max(2f, MathF.Abs(yC - yO)))}\" {FillAttr(col)} />\n");
        }
    }

    private static void EmitSvgHeatmap(StringBuilder sb, HeatmapPlot hm, CoordinateSystem coords)
    {
        if (hm.Rows <= 0 || hm.Cols <= 0) return;
        float x0 = coords.GetPixelX(hm.XMin), x1 = coords.GetPixelX(hm.XMax);
        float yTop = coords.GetPixelY(hm.YMax), yBot = coords.GetPixelY(hm.YMin);
        float cw = MathF.Abs(x1 - x0) / hm.Cols, ch = MathF.Abs(yBot - yTop) / hm.Rows;
        double inv = 1.0 / Math.Max(1e-12, hm.MaxValue - hm.MinValue);
        for (int r = 0; r < hm.Rows; r++)
        {
            for (int c = 0; c < hm.Cols; c++)
            {
                double v = hm.FlatValues[(r * hm.Cols) + c];
                if (!double.IsFinite(v)) continue;
                Color col = ChartPalettes.SampleColormap(hm.Colormap, (v - hm.MinValue) * inv);
                sb.Append(CultureInfo.InvariantCulture, $"    <rect x=\"{F(MathF.Min(x0, x1) + (c * cw))}\" y=\"{F(MathF.Max(yTop, yBot) - ((r + 1) * ch))}\" width=\"{F(cw + 0.3f)}\" height=\"{F(ch + 0.3f)}\" {FillAttr(col)} />\n");
            }
        }
    }

    private static void EmitSvgFillY(StringBuilder sb, FillYPlot fy, CoordinateSystem coords)
    {
        int n = Math.Min(fy.Xs.Length, Math.Min(fy.Y1.Length, fy.Y2.Length));
        if (n < 2) return;
        sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(fy.FillColor)} points=\"");
        for (int i = 0; i < n; i++)
            if (double.IsFinite(fy.Xs[i]) && double.IsFinite(fy.Y1[i]))
                sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(fy.Xs[i]))},{F(coords.GetPixelY(fy.Y1[i]))} ");
        for (int i = n - 1; i >= 0; i--)
            if (double.IsFinite(fy.Xs[i]) && double.IsFinite(fy.Y2[i]))
                sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(fy.Xs[i]))},{F(coords.GetPixelY(fy.Y2[i]))} ");
        sb.Append("\" />\n");
    }

    private static void EmitSvgErrorBars(StringBuilder sb, ErrorBarsPlot eb, CoordinateSystem coords)
    {
        int n = Math.Min(eb.Xs.Length, Math.Min(eb.Ys.Length, Math.Min(eb.YErrorsPositive.Length, eb.YErrorsNegative.Length)));
        float hc = eb.CapWidth * 0.5f;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(eb.Xs[i]) || !double.IsFinite(eb.Ys[i])) continue;
            float px = coords.GetPixelX(eb.Xs[i]), yt = coords.GetPixelY(eb.Ys[i] + eb.YErrorsPositive[i]), yb = coords.GetPixelY(eb.Ys[i] - eb.YErrorsNegative[i]);
            sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(px)}\" y1=\"{F(yt)}\" x2=\"{F(px)}\" y2=\"{F(yb)}\" {StrokeAttr(eb.Color)} stroke-width=\"{F(eb.LineWidth)}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(px - hc)}\" y1=\"{F(yt)}\" x2=\"{F(px + hc)}\" y2=\"{F(yt)}\" {StrokeAttr(eb.Color)} stroke-width=\"{F(eb.LineWidth)}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(px - hc)}\" y1=\"{F(yb)}\" x2=\"{F(px + hc)}\" y2=\"{F(yb)}\" {StrokeAttr(eb.Color)} stroke-width=\"{F(eb.LineWidth)}\" />\n");
        }
    }

    private static void EmitSvgStepLine(StringBuilder sb, StepLinePlot sl, CoordinateSystem coords)
    {
        int n = Math.Min(sl.Xs.Length, sl.Ys.Length);
        if (n < 2) return;
        sb.Append(CultureInfo.InvariantCulture, $"    <polyline fill=\"none\" {StrokeAttr(sl.Color)} stroke-width=\"{F(sl.LineWidth)}\"{DashAttr(sl.LinePattern)} points=\"");
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(sl.Xs[i]) || !double.IsFinite(sl.Ys[i])) continue;
            float x = coords.GetPixelX(sl.Xs[i]), y = coords.GetPixelY(sl.Ys[i]);
            if (i > 0 && double.IsFinite(sl.Xs[i - 1]) && double.IsFinite(sl.Ys[i - 1]))
            {
                float px = coords.GetPixelX(sl.Xs[i - 1]), py = coords.GetPixelY(sl.Ys[i - 1]);
                if (sl.Mode == StepMode.StepBefore) sb.Append(CultureInfo.InvariantCulture, $"{F(px)},{F(y)} ");
                else if (sl.Mode == StepMode.StepMid) { float xm = (px + x) * 0.5f; sb.Append(CultureInfo.InvariantCulture, $"{F(xm)},{F(py)} {F(xm)},{F(y)} "); }
                else sb.Append(CultureInfo.InvariantCulture, $"{F(x)},{F(py)} ");
            }
            sb.Append(CultureInfo.InvariantCulture, $"{F(x)},{F(y)} ");
        }
        sb.Append("\" />\n");
    }

    private static void EmitSvgBubble(StringBuilder sb, BubblePlot bb, CoordinateSystem coords)
    {
        int n = Math.Min(bb.Xs.Length, Math.Min(bb.Ys.Length, bb.Sizes.Length));
        double minS = double.PositiveInfinity, maxS = double.NegativeInfinity;
        for (int i = 0; i < n; i++) if (double.IsFinite(bb.Sizes[i]) && bb.Sizes[i] >= 0.0) { minS = Math.Min(minS, bb.Sizes[i]); maxS = Math.Max(maxS, bb.Sizes[i]); }
        double span = double.IsFinite(minS) && maxS > minS ? maxS - minS : 1.0;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(bb.Xs[i]) || !double.IsFinite(bb.Ys[i]) || !double.IsFinite(bb.Sizes[i])) continue;
            float r = bb.MinRadius + ((float)Math.Sqrt(Math.Clamp((bb.Sizes[i] - minS) / span, 0.0, 1.0)) * (bb.MaxRadius - bb.MinRadius));
            sb.Append(CultureInfo.InvariantCulture, $"    <circle cx=\"{F(coords.GetPixelX(bb.Xs[i]))}\" cy=\"{F(coords.GetPixelY(bb.Ys[i]))}\" r=\"{F(r)}\" {FillAttr(bb.FillColor)} {StrokeAttr(bb.BorderColor)} stroke-width=\"{F(bb.BorderWidth)}\" />\n");
        }
    }

    private static void EmitSvgLollipop(StringBuilder sb, LollipopPlot lp, CoordinateSystem coords)
    {
        int n = Math.Min(lp.Positions.Length, lp.Values.Length);
        bool horiz = lp.Orientation == BarOrientation.Horizontal;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(lp.Positions[i]) || !double.IsFinite(lp.Values[i])) continue;
            float x0 = horiz ? coords.GetPixelX(lp.Baseline) : coords.GetPixelX(lp.Positions[i]);
            float y0 = horiz ? coords.GetPixelY(lp.Positions[i]) : coords.GetPixelY(lp.Baseline);
            float x1 = horiz ? coords.GetPixelX(lp.Values[i]) : x0;
            float y1 = horiz ? y0 : coords.GetPixelY(lp.Values[i]);
            sb.Append(CultureInfo.InvariantCulture, $"    <line x1=\"{F(x0)}\" y1=\"{F(y0)}\" x2=\"{F(x1)}\" y2=\"{F(y1)}\" {StrokeAttr(lp.Color)} stroke-width=\"{F(lp.StemWidth)}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <circle cx=\"{F(x1)}\" cy=\"{F(y1)}\" r=\"{F(lp.HeadSize * 0.5f)}\" {FillAttr(lp.Color)} />\n");
        }
    }

    private static void EmitSvgStackedArea(StringBuilder sb, StackedAreaPlot sa, CoordinateSystem coords)
    {
        int n = sa.Xs.Length;
        if (n < 2 || sa.Series.Count == 0) return;
        double[] prev = new double[n], cur = new double[n];
        for (int s = 0; s < sa.Series.Count; s++)
        {
            StackedAreaSeries ser = sa.Series[s];
            sb.Append(CultureInfo.InvariantCulture, $"    <polygon {FillAttr(ser.Color.WithAlpha(ser.FillAlpha))} points=\"");
            for (int i = 0; i < n; i++)
            {
                double d = i < ser.Values.Length && double.IsFinite(ser.Values[i]) && ser.Values[i] > 0.0 ? ser.Values[i] : 0.0;
                cur[i] = prev[i] + d;
                if (double.IsFinite(sa.Xs[i])) sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(sa.Xs[i]))},{F(coords.GetPixelY(cur[i]))} ");
            }
            for (int i = n - 1; i >= 0; i--)
                if (double.IsFinite(sa.Xs[i])) sb.Append(CultureInfo.InvariantCulture, $"{F(coords.GetPixelX(sa.Xs[i]))},{F(coords.GetPixelY(prev[i]))} ");
            sb.Append("\" />\n");
            Array.Copy(cur, prev, n);
        }
    }
}

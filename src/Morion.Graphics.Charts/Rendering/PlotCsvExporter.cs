using System.Buffers;
using System.Globalization;
using System.Text;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;

namespace Morion.Graphics.Charts.Rendering;

/// <summary>純託管 RFC 4180 CSV 圖表資料匯出引擎（零外部依賴、InvariantCulture 格式化）。</summary>
public static class PlotCsvExporter
{
    private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");
    public static string ExportCsv(PlotModel plot, bool includeHidden = false)
    {
        ArgumentNullException.ThrowIfNull(plot);
        var sb = new StringBuilder(4096);
        sb.Append("Series,Index,X,Y,Extra1,Extra2,ItemLabel\r\n");

        Span<char> num = stackalloc char[48];
        IReadOnlyList<IPlottable> plottables = plot.Plottables;
        for (int i = 0; i < plottables.Count; i++)
        {
            IPlottable p = plottables[i];
            if (!includeHidden && !p.IsVisible) continue;
            EmitRows(sb, p, includeHidden, num);
        }
        return sb.ToString();
    }

    public static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.AsSpan().IndexOfAny(CsvSpecialChars) < 0) return value;
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        for (int i = 0; i < value.Length; i++) sb.Append(value[i] == '"' ? "\"\"" : value[i]);
        sb.Append('"');
        return sb.ToString();
    }

    private static void EmitRows(StringBuilder sb, IPlottable p, bool includeHidden, Span<char> num)
    {
        switch (p)
        {
            case SignalPlot sig:
                string sName = EscapeCsvField(string.IsNullOrEmpty(sig.Label) ? "Signal" : sig.Label);
                for (int i = 0; i < sig.Values.Length; i++) AppendRow(sb, sName, i, sig.XOffset + (i * sig.Period), sig.Values[i], null, null, null, num);
                break;
            case SignalXYPlot sxy:
                sName = EscapeCsvField(string.IsNullOrEmpty(sxy.Label) ? "SignalXY" : sxy.Label);
                for (int i = 0; i < Math.Min(sxy.Xs.Length, sxy.Ys.Length); i++) AppendRow(sb, sName, i, sxy.Xs[i], sxy.Ys[i], null, null, null, num);
                break;
            case ScatterPlot sc:
                sName = EscapeCsvField(string.IsNullOrEmpty(sc.Label) ? "Scatter" : sc.Label);
                for (int i = 0; i < Math.Min(sc.Xs.Length, sc.Ys.Length); i++) AppendRow(sb, sName, i, sc.Xs[i], sc.Ys[i], null, null, null, num);
                break;
            case BarPlot bar:
                sName = EscapeCsvField(string.IsNullOrEmpty(bar.Label) ? "Bar" : bar.Label);
                for (int i = 0; i < bar.Bars.Count; i++)
                {
                    BarItem? b = bar.Bars[i];
                    if (b is null) continue;
                    AppendRow(sb, sName, i, b.Position, b.Value, b.ValueBase, null, b.Label, num);
                }
                break;
            case HistogramPlot hp:
                sName = EscapeCsvField(string.IsNullOrEmpty(hp.Label) ? "Histogram" : hp.Label);
                for (int i = 0; i < Math.Min(hp.BinCenters.Length, hp.Counts.Length); i++) AppendRow(sb, sName, i, hp.BinCenters[i], hp.Counts[i], null, null, null, num);
                break;
            case CandlestickPlot cs:
                sName = EscapeCsvField(string.IsNullOrEmpty(cs.Label) ? "OHLC" : cs.Label);
                for (int i = 0; i < cs.Bars.Count; i++)
                {
                    OhlcBar b = cs.Bars[i];
                    AppendRow(sb, sName, i, b.Position, b.Close, b.Open, b.High, string.Create(CultureInfo.InvariantCulture, $"L={b.Low:G}"), num);
                }
                break;
            case HeatmapPlot hm:
                sName = EscapeCsvField(string.IsNullOrEmpty(hm.Label) ? "Heatmap" : hm.Label);
                for (int r = 0; r < hm.Rows; r++)
                    for (int c = 0; c < hm.Cols; c++)
                        AppendRow(sb, sName, (r * hm.Cols) + c, c, r, hm.FlatValues[(r * hm.Cols) + c], null, null, num);
                break;
            case PiePlot pie:
                sName = EscapeCsvField(string.IsNullOrEmpty(pie.Label) ? "Pie" : pie.Label);
                for (int i = 0; i < pie.Slices.Count; i++)
                    if (includeHidden || pie.IsSliceVisible(i))
                        AppendRow(sb, sName, i, i, pie.GetSliceValue(i), null, null, pie.Slices[i].Label, num);
                break;
            case FillYPlot fy:
                sName = EscapeCsvField(string.IsNullOrEmpty(fy.Label) ? "FillY" : fy.Label);
                for (int i = 0; i < Math.Min(fy.Xs.Length, Math.Min(fy.Y1.Length, fy.Y2.Length)); i++)
                    AppendRow(sb, sName, i, fy.Xs[i], fy.Y1[i], fy.Y2[i], null, null, num);
                break;
            case ErrorBarsPlot eb:
                sName = EscapeCsvField(string.IsNullOrEmpty(eb.Label) ? "ErrorBars" : eb.Label);
                for (int i = 0; i < Math.Min(eb.Xs.Length, eb.Ys.Length); i++)
                    AppendRow(sb, sName, i, eb.Xs[i], eb.Ys[i], i < eb.YErrorsPositive.Length ? eb.YErrorsPositive[i] : 0.0, i < eb.YErrorsNegative.Length ? eb.YErrorsNegative[i] : 0.0, null, num);
                break;
            case DataStreamerPlot ds when ds.Count > 0:
                sName = EscapeCsvField(string.IsNullOrEmpty(ds.Label) ? "Stream" : ds.Label);
                double[] rented = ArrayPool<double>.Shared.Rent(ds.Count);
                try
                {
                    int n = ds.CopyOrderedSamples(rented.AsSpan(0, ds.Count));
                    for (int i = 0; i < n; i++) AppendRow(sb, sName, i, i * ds.SamplePeriod, rented[i], null, null, null, num);
                }
                finally { ArrayPool<double>.Shared.Return(rented); }
                break;
            case SparklinePlot sk:
                sName = EscapeCsvField(string.IsNullOrEmpty(sk.Label) ? "Sparkline" : sk.Label);
                for (int i = 0; i < sk.Values.Length; i++) AppendRow(sb, sName, i, i, sk.Values[i], null, null, null, num);
                break;
            case StepLinePlot sl:
                sName = EscapeCsvField(string.IsNullOrEmpty(sl.Label) ? "StepLine" : sl.Label);
                for (int i = 0; i < Math.Min(sl.Xs.Length, sl.Ys.Length); i++) AppendRow(sb, sName, i, sl.Xs[i], sl.Ys[i], null, null, null, num);
                break;
            case BubblePlot bb:
                sName = EscapeCsvField(string.IsNullOrEmpty(bb.Label) ? "Bubble" : bb.Label);
                for (int i = 0; i < Math.Min(bb.Xs.Length, Math.Min(bb.Ys.Length, bb.Sizes.Length)); i++)
                    AppendRow(sb, sName, i, bb.Xs[i], bb.Ys[i], bb.Sizes[i], null, null, num);
                break;
            case LollipopPlot lp:
                sName = EscapeCsvField(string.IsNullOrEmpty(lp.Label) ? "Lollipop" : lp.Label);
                for (int i = 0; i < Math.Min(lp.Positions.Length, lp.Values.Length); i++)
                    AppendRow(sb, sName, i, lp.Positions[i], lp.Values[i], null, null, null, num);
                break;
            case WaterfallPlot wf:
                sName = EscapeCsvField(string.IsNullOrEmpty(wf.Label) ? "Waterfall" : wf.Label);
                for (int i = 0; i < wf.Steps.Count; i++)
                    AppendRow(sb, sName, i, i, wf.Steps[i].Delta, wf.Steps[i].IsTotal ? 1.0 : 0.0, null, wf.Steps[i].Label, num);
                break;
            case FunnelPlot fn:
                sName = EscapeCsvField(string.IsNullOrEmpty(fn.Label) ? "Funnel" : fn.Label);
                for (int i = 0; i < fn.Stages.Count; i++)
                    AppendRow(sb, sName, i, i, fn.Stages[i].Value, null, null, fn.Stages[i].Label, num);
                break;
            case TreemapPlot tm:
                sName = EscapeCsvField(string.IsNullOrEmpty(tm.Label) ? "Treemap" : tm.Label);
                for (int i = 0; i < tm.Items.Count; i++)
                    AppendRow(sb, sName, i, i, tm.Items[i].Value, null, null, tm.Items[i].Label, num);
                break;
            case ProgressBarPlot pb:
                sName = EscapeCsvField(string.IsNullOrEmpty(pb.Label) ? "Progress" : pb.Label);
                for (int i = 0; i < pb.Items.Count; i++)
                    AppendRow(sb, sName, i, i, pb.Items[i].Value, pb.Min, pb.Max, pb.Items[i].Label, num);
                break;
            case RadialGaugePlot rg:
                sName = EscapeCsvField(string.IsNullOrEmpty(rg.Label) ? "Gauge" : rg.Label);
                AppendRow(sb, sName, 0, rg.Min, rg.Value, rg.Max, rg.TargetValue, rg.UnitText, num);
                break;
            case PolarPlot pl:
                sName = EscapeCsvField(string.IsNullOrEmpty(pl.Label) ? "Polar" : pl.Label);
                for (int i = 0; i < Math.Min(pl.Angles.Length, pl.Radii.Length); i++)
                    AppendRow(sb, sName, i, pl.Angles[i], pl.Radii[i], null, null, null, num);
                break;
            case BoxPlot bx:
                sName = EscapeCsvField(string.IsNullOrEmpty(bx.Label) ? "Box" : bx.Label);
                for (int i = 0; i < bx.Boxes.Count; i++)
                    AppendRow(sb, sName, i, bx.Boxes[i].Position, bx.Boxes[i].Summary.Median, bx.Boxes[i].Summary.Q1, bx.Boxes[i].Summary.Q3, bx.Boxes[i].Label, num);
                break;
            case ViolinPlot vp:
                sName = EscapeCsvField(string.IsNullOrEmpty(vp.Label) ? "Violin" : vp.Label);
                for (int i = 0; i < vp.Violins.Count; i++)
                    AppendRow(sb, sName, i, vp.Violins[i].Position, vp.Violins[i].Summary.Median, vp.Violins[i].Summary.Q1, vp.Violins[i].Summary.Q3, vp.Violins[i].Label, num);
                break;
            case BulletPlot bl:
                sName = EscapeCsvField(string.IsNullOrEmpty(bl.Label) ? "Bullet" : bl.Label);
                for (int i = 0; i < bl.Items.Count; i++)
                    AppendRow(sb, sName, i, i, bl.Items[i].Actual, bl.Items[i].Target, bl.Items[i].MaxValue, bl.Items[i].Label, num);
                break;
            case RadarPlot rd:
                sName = EscapeCsvField(string.IsNullOrEmpty(rd.Label) ? "Radar" : rd.Label);
                for (int s = 0; s < rd.Series.Count; s++)
                    for (int a = 0; a < Math.Min(rd.AxesLabels.Count, rd.Series[s].Values.Length); a++)
                        AppendRow(sb, sName, a, a, rd.Series[s].Values[a], s, null, rd.AxesLabels[a], num);
                break;
            case StackedAreaPlot sa:
                sName = EscapeCsvField(string.IsNullOrEmpty(sa.Label) ? "StackedArea" : sa.Label);
                for (int s = 0; s < sa.Series.Count; s++)
                    for (int i = 0; i < Math.Min(sa.Xs.Length, sa.Series[s].Values.Length); i++)
                        AppendRow(sb, sName, i, sa.Xs[i], sa.Series[s].Values[i], s, null, sa.Series[s].Label, num);
                break;
        }
    }

    private static void AppendRow(StringBuilder sb, string series, int idx, double x, double y, double? e1, double? e2, string? label, Span<char> num)
    {
        sb.Append(series).Append(',');
        if (idx.TryFormat(num, out int len, provider: CultureInfo.InvariantCulture)) sb.Append(num[..len]);
        sb.Append(','); AppendDouble(sb, x, num);
        sb.Append(','); AppendDouble(sb, y, num);
        sb.Append(','); if (e1 is { } v1) AppendDouble(sb, v1, num);
        sb.Append(','); if (e2 is { } v2) AppendDouble(sb, v2, num);
        sb.Append(','); if (!string.IsNullOrEmpty(label)) sb.Append(EscapeCsvField(label));
        sb.Append("\r\n");
    }

    private static void AppendDouble(StringBuilder sb, double v, Span<char> num)
    {
        if (double.IsFinite(v) && v.TryFormat(num, out int w, "G", CultureInfo.InvariantCulture)) sb.Append(num[..w]);
    }
}

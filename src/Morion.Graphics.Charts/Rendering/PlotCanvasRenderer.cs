using System.Diagnostics;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Charts.Rendering;

/// <summary>純 <see cref="FrameCanvas"/> 統一圖表算繪引擎（支援全部 30 種可繪物件、零配置熱路徑派發、WASM/NativeAOT 相容）。</summary>
public static partial class PlotCanvasRenderer
{
    public static void Render(
        ref FrameCanvas canvas,
        PlotModel plot,
        RectF bounds,
        PlotStyleColors? styleOverride = null,
        PlotInteractionController? interaction = null)
    {
        ArgumentNullException.ThrowIfNull(plot);
        if (bounds.IsEmpty) return;

        long t0 = Stopwatch.GetTimestamp();
        PlotStyleColors style = styleOverride ?? PlotStyleResolver.Resolve(plot.Theme);
        PlotLayoutGeometry g = plot.ComputeLayoutGeometry(bounds);
        RectF dr = g.DataRect;
        interaction?.UpdateViewport(bounds);

        DrawFigureBackdropAndHeader(ref canvas, plot, g, style);

        if (!g.IsNonCartesianOnly)
        {
            DrawAxesGridAndTicks(ref canvas, plot, g, style);
        }

        int totalInput = 0;
        int totalSegments = 0;
        bool usedDecimation = false;

        using (canvas.Clip(dr))
        {
            IReadOnlyList<IPlottable> plottables = plot.Plottables;
            for (int i = 0; i < plottables.Count; i++)
            {
                IPlottable p = plottables[i];
                if (!p.IsVisible) continue;
                CoordinateSystem coords = plot.Axes.CreateCoordinateSystem(dr, p.XAxisEdge, p.YAxisEdge);
                DispatchPlottable(ref canvas, p, coords, dr, style, ref totalInput, ref totalSegments, ref usedDecimation);
            }
        }

        if (!g.IsNonCartesianOnly && style.ShowFrame)
        {
            canvas.StrokeRect(dr, new Stroke(style.DataBorder, 1f));
        }

        if (g.ColorbarRect is { } cb && g.ColorbarSource is { } hm)
        {
            DrawColorbar(ref canvas, g, cb, hm, style);
        }

        if (interaction is not null)
        {
            DrawInteractionOverlay(ref canvas, dr, interaction, style);
        }

        DrawLegend(ref canvas, plot, g, style);

        int elapsedUs = (int)Math.Max(1, ((Stopwatch.GetTimestamp() - t0) * 1_000_000L) / Math.Max(1L, Stopwatch.Frequency));
        plot.LastRenderMetrics = new ChartRenderMetrics(
            plot.Plottables.Count,
            totalInput,
            totalSegments,
            elapsedUs,
            usedDecimation,
            PlotModel.NormalizeMetricsLimits(plot.Axes.GetLimits()));
    }

    private static void DispatchPlottable(
        ref FrameCanvas canvas,
        IPlottable p,
        CoordinateSystem coords,
        RectF dr,
        PlotStyleColors style,
        ref int totalInput,
        ref int totalSegments,
        ref bool usedDecimation)
    {
        switch (p)
        {
            case SignalPlot sp: RenderSignal(ref canvas, sp, coords, dr, ref totalInput, ref totalSegments, ref usedDecimation); break;
            case SignalXYPlot sxy: RenderSignalXY(ref canvas, sxy, coords, dr, ref totalInput, ref totalSegments, ref usedDecimation); break;
            case DataStreamerPlot ds: RenderDataStreamer(ref canvas, ds, coords, dr, ref totalInput, ref totalSegments, ref usedDecimation); break;
            case ScatterPlot sc: RenderScatter(ref canvas, sc, coords, dr, ref totalInput, ref totalSegments, ref usedDecimation); break;
            case FillYPlot fy: RenderFillY(ref canvas, fy, coords, dr, ref totalInput, ref totalSegments, ref usedDecimation); break;
            case ErrorBarsPlot eb: RenderErrorBars(ref canvas, eb, coords, dr, ref totalInput, ref totalSegments); break;
            case BarPlot bp: RenderBar(ref canvas, bp, coords, dr, style, ref totalInput, ref totalSegments); break;
            case HistogramPlot hp: RenderBar(ref canvas, hp.InnerBars, coords, dr, style, ref totalInput, ref totalSegments); break;
            case CandlestickPlot cs: RenderCandlestick(ref canvas, cs, coords, ref totalInput, ref totalSegments); break;
            case HeatmapPlot hm: RenderHeatmap(ref canvas, hm, coords, ref totalInput, ref totalSegments); break;
            case StepLinePlot sl: RenderStepLine(ref canvas, sl, coords, dr, ref totalInput, ref totalSegments); break;
            case StackedAreaPlot sa: RenderStackedArea(ref canvas, sa, coords, dr, ref totalInput, ref totalSegments); break;
            case BubblePlot bb: RenderBubble(ref canvas, bb, coords, ref totalInput, ref totalSegments); break;
            case LollipopPlot lp: RenderLollipop(ref canvas, lp, coords, ref totalInput, ref totalSegments); break;
            case SparklinePlot sk: RenderSparkline(ref canvas, sk, coords, dr, ref totalInput, ref totalSegments); break;
            case ProgressBarPlot pb: RenderProgressBar(ref canvas, pb, dr, style, ref totalInput, ref totalSegments); break;
            case BulletPlot bl: RenderBullet(ref canvas, bl, coords, dr, style, ref totalInput, ref totalSegments); break;
            case BoxPlot bx: RenderBox(ref canvas, bx, coords, ref totalInput, ref totalSegments); break;
            case ViolinPlot vp: RenderViolin(ref canvas, vp, coords, ref totalInput, ref totalSegments); break;
            case WaterfallPlot wf: RenderWaterfall(ref canvas, wf, coords, style, ref totalInput, ref totalSegments); break;
            case PiePlot pie: RenderPie(ref canvas, pie, dr, style, ref totalInput, ref totalSegments); break;
            case RadialGaugePlot rg: RenderRadialGauge(ref canvas, rg, dr, style, ref totalInput, ref totalSegments); break;
            case RadarPlot rd: RenderRadar(ref canvas, rd, dr, style, ref totalInput, ref totalSegments); break;
            case PolarPlot pl: RenderPolar(ref canvas, pl, dr, style, ref totalInput, ref totalSegments); break;
            case FunnelPlot fn: RenderFunnel(ref canvas, fn, dr, style, ref totalInput, ref totalSegments); break;
            case TreemapPlot tm: RenderTreemap(ref canvas, tm, dr, style, ref totalInput, ref totalSegments); break;
            case AxisLinePlot al: RenderAxisLine(ref canvas, al, coords, dr, ref totalSegments); break;
            case AxisSpanPlot spn: RenderAxisSpan(ref canvas, spn, coords, dr, ref totalSegments); break;
            case CrosshairPlot ch: RenderCrosshair(ref canvas, ch, coords, dr, ref totalSegments); break;
            case AnnotationPlot ann: RenderAnnotation(ref canvas, ann, coords, dr, ref totalSegments); break;
        }
    }
}

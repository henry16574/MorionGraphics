using System.Globalization;
using System.Net;
using System.Text;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Charts.Rendering;

/// <summary>純託管 SVG 1.1 向量匯出引擎（零外部套件，完整支援全部 30 種可繪物件）。</summary>
public static partial class PlotSvgExporter
{
    public static string ExportSvg(PlotModel plot, int width, int height, PlotStyleColors? styleOverride = null)
    {
        ArgumentNullException.ThrowIfNull(plot);
        int w = Math.Max(64, width);
        int h = Math.Max(64, height);
        PlotStyleColors style = styleOverride ?? PlotStyleResolver.Resolve(plot.Theme);
        PlotLayoutGeometry g = plot.ComputeLayoutGeometry(w, h);
        RectF dr = g.DataRect;

        var sb = new StringBuilder(16384);
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{w}\" height=\"{h}\" viewBox=\"0 0 {w} {h}\">\n");
        sb.Append(CultureInfo.InvariantCulture,
            $"  <defs><clipPath id=\"plot-clip\"><rect x=\"{F(dr.X)}\" y=\"{F(dr.Y)}\" width=\"{F(dr.Width)}\" height=\"{F(dr.Height)}\" /></clipPath></defs>\n");
        if (!style.TransparentBackground)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  <rect width=\"{w}\" height=\"{h}\" {FillAttr(style.FigureBackground)} />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"  <rect x=\"{F(dr.X)}\" y=\"{F(dr.Y)}\" width=\"{F(dr.Width)}\" height=\"{F(dr.Height)}\" {FillAttr(style.DataBackground)}{(style.ShowFrame ? " " + StrokeAttr(style.DataBorder) + " stroke-width=\"1\"" : string.Empty)} />\n");
        }

        if (!string.IsNullOrEmpty(plot.Title))
            sb.Append(CultureInfo.InvariantCulture,
                $"  <text x=\"{F(dr.MidX)}\" y=\"20\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"15\" font-weight=\"600\" {FillAttr(style.TitleText)}>{Esc(plot.Title)}</text>\n");

        if (!string.IsNullOrEmpty(plot.Subtitle))
            sb.Append(CultureInfo.InvariantCulture,
                $"  <text x=\"{F(dr.MidX)}\" y=\"{F(string.IsNullOrEmpty(plot.Title) ? 18f : 36f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"11.5\" {FillAttr(style.TickText)}>{Esc(plot.Subtitle)}</text>\n");

        if (!g.IsNonCartesianOnly) EmitSvgAxesAndGrid(sb, plot, g, style);

        sb.Append("  <g clip-path=\"url(#plot-clip)\">\n");
        for (int i = 0; i < plot.Plottables.Count; i++)
        {
            IPlottable p = plot.Plottables[i];
            if (!p.IsVisible) continue;
            CoordinateSystem coords = plot.Axes.CreateCoordinateSystem(dr, p.XAxisEdge, p.YAxisEdge);
            EmitSvgPlottable(sb, p, coords, dr, style);
        }
        sb.Append("  </g>\n");

        if (g.ColorbarRect is { } cb && g.ColorbarSource is { } hm) EmitSvgColorbar(sb, g.FigureRect, cb, hm, style);
        EmitSvgLegend(sb, plot, g, style);
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    private static void EmitSvgAxesAndGrid(StringBuilder sb, PlotModel plot, PlotLayoutGeometry g, PlotStyleColors style)
    {
        CoordinateSystem coords = plot.Axes.CreateCoordinateSystem(g.DataRect, AxisEdge.Bottom, AxisEdge.Left);
        for (int i = 0; i < g.BottomTicks.Count; i++)
        {
            AxisTick t = g.BottomTicks[i];
            float px = coords.GetPixelX(t.Position);
            if (!float.IsFinite(px)) continue;
            if (t.IsMajor)
            {
                if (plot.Axes.Bottom.ShowGridLines)
                    sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(px)}\" y1=\"{F(g.DataRect.Y)}\" x2=\"{F(px)}\" y2=\"{F(g.DataRect.Bottom)}\" {StrokeAttr(style.MajorGrid)} stroke-width=\"1\" />\n");
                sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(px)}\" y=\"{F(g.DataRect.Bottom + 16f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"11\" {FillAttr(style.TickText)}>{Esc(t.Label)}</text>\n");
            }
            else if (plot.Axes.Bottom.ShowGridLines && plot.Axes.Bottom.ShowMinorGridLines)
                sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(px)}\" y1=\"{F(g.DataRect.Y)}\" x2=\"{F(px)}\" y2=\"{F(g.DataRect.Bottom)}\" {StrokeAttr(style.MinorGrid)} stroke-width=\"0.75\" />\n");
        }
        if (!string.IsNullOrEmpty(plot.Axes.Bottom.Label))
            sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(g.DataRect.MidX)}\" y=\"{F(g.DataRect.Bottom + 34f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"11.5\" font-weight=\"600\" {FillAttr(style.TickText)}>{Esc(plot.Axes.Bottom.Label)}</text>\n");

        for (int i = 0; i < g.LeftTicks.Count; i++)
        {
            AxisTick t = g.LeftTicks[i];
            float py = coords.GetPixelY(t.Position);
            if (!float.IsFinite(py)) continue;
            if (t.IsMajor)
            {
                if (plot.Axes.Left.ShowGridLines)
                    sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(g.DataRect.X)}\" y1=\"{F(py)}\" x2=\"{F(g.DataRect.Right)}\" y2=\"{F(py)}\" {StrokeAttr(style.MajorGrid)} stroke-width=\"1\" />\n");
                sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(g.DataRect.X - 8f)}\" y=\"{F(py + 4f)}\" text-anchor=\"end\" font-family=\"Segoe UI, sans-serif\" font-size=\"11\" {FillAttr(style.TickText)}>{Esc(t.Label)}</text>\n");
            }
            else if (plot.Axes.Left.ShowGridLines && plot.Axes.Left.ShowMinorGridLines)
                sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(g.DataRect.X)}\" y1=\"{F(py)}\" x2=\"{F(g.DataRect.Right)}\" y2=\"{F(py)}\" {StrokeAttr(style.MinorGrid)} stroke-width=\"0.75\" />\n");
        }
        if (!string.IsNullOrEmpty(plot.Axes.Left.Label))
            sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"16\" y=\"{F(g.DataRect.MidY)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"11.5\" font-weight=\"600\" {FillAttr(style.TickText)} transform=\"rotate(-90 16 {F(g.DataRect.MidY)})\">{Esc(plot.Axes.Left.Label)}</text>\n");

        if (g.RightTicks.Count > 0 && plot.Axes.Right.IsVisible)
        {
            CoordinateSystem rCoords = plot.Axes.CreateCoordinateSystem(g.DataRect, AxisEdge.Bottom, AxisEdge.Right);
            for (int i = 0; i < g.RightTicks.Count; i++)
            {
                AxisTick t = g.RightTicks[i];
                float py = rCoords.GetPixelY(t.Position);
                if (!float.IsFinite(py)) continue;
                if (t.IsMajor)
                {
                    if (plot.Axes.Right.ShowGridLines)
                        sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(g.DataRect.X)}\" y1=\"{F(py)}\" x2=\"{F(g.DataRect.Right)}\" y2=\"{F(py)}\" {StrokeAttr(style.MajorGrid)} stroke-width=\"1\" />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(g.DataRect.Right)}\" y1=\"{F(py)}\" x2=\"{F(g.DataRect.Right + 5f)}\" y2=\"{F(py)}\" {StrokeAttr(style.AxisLine)} stroke-width=\"1\" />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(g.DataRect.Right + 8f)}\" y=\"{F(py + 4f)}\" text-anchor=\"start\" font-family=\"Segoe UI, sans-serif\" font-size=\"11\" {FillAttr(style.TickText)}>{Esc(t.Label)}</text>\n");
                }
                else if (plot.Axes.Right.ShowGridLines && plot.Axes.Right.ShowMinorGridLines)
                    sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(g.DataRect.X)}\" y1=\"{F(py)}\" x2=\"{F(g.DataRect.Right)}\" y2=\"{F(py)}\" {StrokeAttr(style.MinorGrid)} stroke-width=\"0.75\" />\n");
            }
            if (!string.IsNullOrEmpty(plot.Axes.Right.Label))
            {
                float rx = g.FigureRect.Width - 14f;
                sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(rx)}\" y=\"{F(g.DataRect.MidY)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"11.5\" font-weight=\"600\" {FillAttr(style.TickText)} transform=\"rotate(90 {F(rx)} {F(g.DataRect.MidY)})\">{Esc(plot.Axes.Right.Label)}</text>\n");
            }
        }

        if (g.TopTicks is { Count: > 0 } topTicks && plot.Axes.Top.IsVisible)
        {
            CoordinateSystem tCoords = plot.Axes.CreateCoordinateSystem(g.DataRect, AxisEdge.Top, AxisEdge.Left);
            for (int i = 0; i < topTicks.Count; i++)
            {
                AxisTick t = topTicks[i];
                float px = tCoords.GetPixelX(t.Position);
                if (!float.IsFinite(px)) continue;
                if (t.IsMajor)
                {
                    if (plot.Axes.Top.ShowGridLines)
                        sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(px)}\" y1=\"{F(g.DataRect.Y)}\" x2=\"{F(px)}\" y2=\"{F(g.DataRect.Bottom)}\" {StrokeAttr(style.MajorGrid)} stroke-width=\"1\" />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(px)}\" y1=\"{F(g.DataRect.Y - 5f)}\" x2=\"{F(px)}\" y2=\"{F(g.DataRect.Y)}\" {StrokeAttr(style.AxisLine)} stroke-width=\"1\" />\n");
                    sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(px)}\" y=\"{F(g.DataRect.Y - 8f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"10.5\" {FillAttr(style.TickText)}>{Esc(t.Label)}</text>\n");
                }
                else if (plot.Axes.Top.ShowGridLines && plot.Axes.Top.ShowMinorGridLines)
                    sb.Append(CultureInfo.InvariantCulture, $"  <line x1=\"{F(px)}\" y1=\"{F(g.DataRect.Y)}\" x2=\"{F(px)}\" y2=\"{F(g.DataRect.Bottom)}\" {StrokeAttr(style.MinorGrid)} stroke-width=\"0.75\" />\n");
            }
            if (!string.IsNullOrEmpty(plot.Axes.Top.Label))
                sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(g.DataRect.MidX)}\" y=\"{F(g.DataRect.Y - 22f)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"11\" font-weight=\"600\" {FillAttr(style.TickText)}>{Esc(plot.Axes.Top.Label)}</text>\n");
        }
    }

    private static void EmitSvgColorbar(StringBuilder sb, RectF figureRect, RectF cb, HeatmapPlot hm, PlotStyleColors style)
    {
        const int steps = 24;
        float sh = cb.Height / steps;
        for (int i = 0; i < steps; i++)
        {
            Color c = ChartPalettes.SampleColormap(hm.Colormap, 1.0 - (i / (double)Math.Max(1, steps - 1)));
            sb.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{F(cb.X)}\" y=\"{F(cb.Y + (i * sh))}\" width=\"{F(cb.Width)}\" height=\"{F(sh + 0.5f)}\" {FillAttr(c)} />\n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{F(cb.X)}\" y=\"{F(cb.Y)}\" width=\"{F(cb.Width)}\" height=\"{F(cb.Height)}\" fill=\"none\" {StrokeAttr(style.DataBorder)} stroke-width=\"1\" />\n");
        sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(cb.Right + 6f)}\" y=\"{F(cb.Y + 9f)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"10\" {FillAttr(style.TickText)}>{Esc(TickGenerator.FormatNumber(hm.MaxValue))}</text>\n");
        sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(cb.Right + 6f)}\" y=\"{F(cb.MidY + 3f)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"10\" {FillAttr(style.TickText)}>{Esc(TickGenerator.FormatNumber((hm.MinValue + hm.MaxValue) * 0.5))}</text>\n");
        sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(cb.Right + 6f)}\" y=\"{F(cb.Bottom)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"10\" {FillAttr(style.TickText)}>{Esc(TickGenerator.FormatNumber(hm.MinValue))}</text>\n");
    }

    private static void EmitSvgLegend(StringBuilder sb, PlotModel plot, PlotLayoutGeometry g, PlotStyleColors style)
    {
        if (!plot.Legend.IsVisible || plot.Legend.Location == LegendLocation.None) return;
        IReadOnlyList<LegendItem> items = plot.GetLegendItems();
        if (items.Count == 0) return;
        float maxW = 96f;
        for (int i = 0; i < items.Count; i++) maxW = MathF.Max(maxW, (items[i].Label.Length * 7.2f) + 38f);
        float lw = MathF.Min(g.DataRect.Width - 16f, maxW);
        float lh = (items.Count * 18f) + 12f;
        float lx = plot.Legend.Location is LegendLocation.UpperLeft or LegendLocation.LowerLeft ? g.DataRect.X + 10f : g.DataRect.Right - lw - 10f;
        float ly = plot.Legend.Location is LegendLocation.LowerLeft or LegendLocation.LowerRight ? g.DataRect.Bottom - lh - 10f : g.DataRect.Y + 10f;
        sb.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{F(lx)}\" y=\"{F(ly)}\" width=\"{F(lw)}\" height=\"{F(lh)}\" rx=\"4\" {FillAttr(style.LegendBackground)} {StrokeAttr(style.LegendBorder)} />\n");
        for (int i = 0; i < items.Count; i++)
        {
            float iy = ly + 10f + (i * 18f);
            Color swatch = items[i].IsVisible ? items[i].Color : style.AxisLine;
            sb.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{F(lx + 10f)}\" y=\"{F(iy)}\" width=\"12\" height=\"8\" {FillAttr(swatch)} />\n");
            sb.Append(CultureInfo.InvariantCulture, $"  <text x=\"{F(lx + 28f)}\" y=\"{F(iy + 8f)}\" font-family=\"Segoe UI, sans-serif\" font-size=\"11\" {FillAttr(items[i].IsVisible ? style.TickText : style.AxisLine)}>{Esc(items[i].Label)}</text>\n");
        }
    }

    private static string F(float v) => float.IsFinite(v) ? v.ToString("0.##", CultureInfo.InvariantCulture) : "0";
    private static string Hex(Color c) => string.Create(CultureInfo.InvariantCulture, $"#{c.R:X2}{c.G:X2}{c.B:X2}");
    private static string FillAttr(Color c) => c.A >= 255 ? $"fill=\"{Hex(c)}\"" : string.Create(CultureInfo.InvariantCulture, $"fill=\"{Hex(c)}\" fill-opacity=\"{c.A / 255f:0.###}\"");
    private static string StrokeAttr(Color c) => c.A >= 255 ? $"stroke=\"{Hex(c)}\"" : string.Create(CultureInfo.InvariantCulture, $"stroke=\"{Hex(c)}\" stroke-opacity=\"{c.A / 255f:0.###}\"");
    private static string DashAttr(LinePattern pattern) => pattern switch
    {
        LinePattern.Dashed => " stroke-dasharray=\"6,4\"",
        LinePattern.Dotted => " stroke-dasharray=\"2,3\"",
        LinePattern.DashDot => " stroke-dasharray=\"6,3,2,3\"",
        _ => string.Empty
    };
    private static string Esc(string s) => WebUtility.HtmlEncode(s);
}

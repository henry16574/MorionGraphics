using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotCanvasRenderer
{
    private const string DefaultFont = "Segoe UI";

    private static void DrawFigureBackdropAndHeader(ref FrameCanvas canvas, PlotModel plot, PlotLayoutGeometry g, PlotStyleColors style)
    {
        if (!style.TransparentBackground)
        {
            if (style.FigureBackground.A > 0) canvas.FillRect(g.FigureRect, style.FigureBackground);
            if (style.DataBackground.A > 0) canvas.FillRect(g.DataRect, style.DataBackground);
        }

        if (!string.IsNullOrEmpty(plot.Title))
        {
            var titleStyle = new TextStyle(DefaultFont, 14f, style.TitleText, Weight: 600, Align: TextAlign.Center);
            canvas.DrawText(plot.Title, new RectF(g.DataRect.X, g.FigureRect.Y + 6f, g.DataRect.Width, 20f), in titleStyle);
        }

        if (!string.IsNullOrEmpty(plot.Subtitle))
        {
            float sy = string.IsNullOrEmpty(plot.Title) ? g.FigureRect.Y + 4f : g.FigureRect.Y + 25f;
            var subStyle = new TextStyle(DefaultFont, 10.5f, style.TickText.ScaleAlpha(0.85f), Align: TextAlign.Center);
            canvas.DrawText(plot.Subtitle, new RectF(g.DataRect.X, sy, g.DataRect.Width, 16f), in subStyle);
        }
    }

    private static void DrawAxesGridAndTicks(ref FrameCanvas canvas, PlotModel plot, PlotLayoutGeometry g, PlotStyleColors style)
    {
        RectF dr = g.DataRect;
        CoordinateSystem coords = plot.Axes.CreateCoordinateSystem(dr, AxisEdge.Bottom, AxisEdge.Left);
        var tickStyleLeft = new TextStyle(DefaultFont, 10.5f, style.TickText, Align: TextAlign.Right);
        var tickStyleRight = new TextStyle(DefaultFont, 10.5f, style.TickText, Align: TextAlign.Left);
        var tickStyleCenter = new TextStyle(DefaultFont, 10.5f, style.TickText, Align: TextAlign.Center);
        var axisLabelStyle = new TextStyle(DefaultFont, 11f, style.TitleText, Weight: 600, Align: TextAlign.Center);

        if (plot.Axes.Bottom.IsVisible)
        {
            for (int i = 0; i < g.BottomTicks.Count; i++)
            {
                AxisTick t = g.BottomTicks[i];
                float px = coords.GetPixelX(t.Position);
                if (!float.IsFinite(px)) continue;
                if (plot.Axes.Bottom.ShowGridLines && (t.IsMajor || plot.Axes.Bottom.ShowMinorGridLines) && px > dr.X + 1f && px < dr.Right - 1f)
                    canvas.DrawLine(new PointF(px, dr.Y), new PointF(px, dr.Bottom), new Stroke(t.IsMajor ? style.MajorGrid : style.MinorGrid, t.IsMajor ? 1f : 0.7f));
                canvas.DrawLine(new PointF(px, dr.Bottom), new PointF(px, dr.Bottom + (t.IsMajor ? 5f : 3f)), new Stroke(style.AxisLine, 1f));
                if (t.IsMajor && !string.IsNullOrEmpty(t.Label))
                    canvas.DrawText(t.Label, new RectF(px - 38f, dr.Bottom + 6f, 76f, 16f), in tickStyleCenter);
            }
            if (!string.IsNullOrEmpty(plot.Axes.Bottom.Label))
                canvas.DrawText(plot.Axes.Bottom.Label, new RectF(dr.X, dr.Bottom + 24f, dr.Width, 18f), in axisLabelStyle);
        }

        if (plot.Axes.Left.IsVisible)
        {
            for (int i = 0; i < g.LeftTicks.Count; i++)
            {
                AxisTick t = g.LeftTicks[i];
                float py = coords.GetPixelY(t.Position);
                if (!float.IsFinite(py)) continue;
                if (plot.Axes.Left.ShowGridLines && (t.IsMajor || plot.Axes.Left.ShowMinorGridLines) && py > dr.Y + 1f && py < dr.Bottom - 1f)
                    canvas.DrawLine(new PointF(dr.X, py), new PointF(dr.Right, py), new Stroke(t.IsMajor ? style.MajorGrid : style.MinorGrid, t.IsMajor ? 1f : 0.7f));
                canvas.DrawLine(new PointF(dr.X - (t.IsMajor ? 5f : 3f), py), new PointF(dr.X, py), new Stroke(style.AxisLine, 1f));
                if (t.IsMajor && !string.IsNullOrEmpty(t.Label))
                    canvas.DrawText(t.Label, new RectF(dr.X - 56f, py - 7f, 48f, 14f), in tickStyleLeft);
            }
            if (!string.IsNullOrEmpty(plot.Axes.Left.Label))
            {
                float lx = g.FigureRect.X + 12f;
                float ly = dr.MidY;
                using (canvas.RotateDegrees(-90f, lx, ly))
                    canvas.DrawText(plot.Axes.Left.Label, new RectF(lx - (dr.Height * 0.5f), ly - 9f, dr.Height, 18f), in axisLabelStyle);
            }
        }

        if (plot.Axes.Right.IsVisible && g.RightTicks.Count > 0)
        {
            CoordinateSystem rc = plot.Axes.CreateCoordinateSystem(dr, AxisEdge.Bottom, AxisEdge.Right);
            for (int i = 0; i < g.RightTicks.Count; i++)
            {
                AxisTick t = g.RightTicks[i];
                float py = rc.GetPixelY(t.Position);
                if (!float.IsFinite(py)) continue;
                if (plot.Axes.Right.ShowGridLines && (t.IsMajor || plot.Axes.Right.ShowMinorGridLines) && py > dr.Y + 1f && py < dr.Bottom - 1f)
                    canvas.DrawLine(new PointF(dr.X, py), new PointF(dr.Right, py), new Stroke(t.IsMajor ? style.MajorGrid : style.MinorGrid, 0.8f));
                canvas.DrawLine(new PointF(dr.Right, py), new PointF(dr.Right + (t.IsMajor ? 5f : 3f), py), new Stroke(style.AxisLine, 1f));
                if (t.IsMajor && !string.IsNullOrEmpty(t.Label))
                    canvas.DrawText(t.Label, new RectF(dr.Right + 8f, py - 7f, 52f, 14f), in tickStyleRight);
            }
            if (!string.IsNullOrEmpty(plot.Axes.Right.Label))
            {
                float rx = g.FigureRect.Right - 14f;
                float ry = dr.MidY;
                using (canvas.RotateDegrees(90f, rx, ry))
                    canvas.DrawText(plot.Axes.Right.Label, new RectF(rx - (dr.Height * 0.5f), ry - 9f, dr.Height, 18f), in axisLabelStyle);
            }
        }

        if (plot.Axes.Top.IsVisible && g.TopTicks is { Count: > 0 } topTicks)
        {
            CoordinateSystem tc = plot.Axes.CreateCoordinateSystem(dr, AxisEdge.Top, AxisEdge.Left);
            for (int i = 0; i < topTicks.Count; i++)
            {
                AxisTick t = topTicks[i];
                float px = tc.GetPixelX(t.Position);
                if (!float.IsFinite(px)) continue;
                canvas.DrawLine(new PointF(px, dr.Y - (t.IsMajor ? 5f : 3f)), new PointF(px, dr.Y), new Stroke(style.AxisLine, 1f));
                if (t.IsMajor && !string.IsNullOrEmpty(t.Label))
                    canvas.DrawText(t.Label, new RectF(px - 38f, dr.Y - 21f, 76f, 14f), in tickStyleCenter);
            }
            if (!string.IsNullOrEmpty(plot.Axes.Top.Label))
                canvas.DrawText(plot.Axes.Top.Label, new RectF(dr.X, dr.Y - 36f, dr.Width, 16f), in axisLabelStyle);
        }
    }

    private static void DrawColorbar(ref FrameCanvas canvas, PlotLayoutGeometry g, RectF cb, HeatmapPlot hm, PlotStyleColors style)
    {
        const int bands = 32;
        float bh = cb.Height / bands;
        for (int i = 0; i < bands; i++)
        {
            double t = 1.0 - (i / (double)Math.Max(1, bands - 1));
            Color c = ChartPalettes.SampleColormap(hm.Colormap, t);
            canvas.FillRect(new RectF(cb.X, cb.Y + (i * bh), cb.Width, bh + 0.6f), c);
        }
        canvas.StrokeRect(cb, new Stroke(style.DataBorder, 1f));

        var lblStyle = new TextStyle(DefaultFont, 9.5f, style.TickText, Align: TextAlign.Left);
        canvas.DrawText(g.ColorbarMaxText ?? string.Empty, new RectF(cb.Right + 5f, cb.Y - 2f, 52f, 14f), in lblStyle);
        canvas.DrawText(g.ColorbarMidText ?? string.Empty, new RectF(cb.Right + 5f, cb.MidY - 7f, 52f, 14f), in lblStyle);
        canvas.DrawText(g.ColorbarMinText ?? string.Empty, new RectF(cb.Right + 5f, cb.Bottom - 12f, 52f, 14f), in lblStyle);

        if (!string.IsNullOrEmpty(hm.ColorbarLabel))
        {
            float rx = g.FigureRect.Right - 12f;
            float ry = cb.MidY;
            var cbLabelStyle = new TextStyle(DefaultFont, 10.5f, style.TitleText, Weight: 600, Align: TextAlign.Center);
            using (canvas.RotateDegrees(90f, rx, ry))
                canvas.DrawText(hm.ColorbarLabel, new RectF(rx - (cb.Height * 0.5f), ry - 8f, cb.Height, 16f), in cbLabelStyle);
        }
    }

    private static void DrawLegend(ref FrameCanvas canvas, PlotModel plot, PlotLayoutGeometry g, PlotStyleColors style)
    {
        if (!plot.Legend.IsVisible || plot.Legend.Location == LegendLocation.None) return;
        IReadOnlyList<LegendItem> items = plot.GetLegendItems();
        if (items.Count == 0) return;

        float maxW = 88f;
        for (int i = 0; i < items.Count; i++) maxW = MathF.Max(maxW, (items[i].Label.Length * 6.4f) + 34f);
        float lw = MathF.Min(MathF.Max(60f, g.DataRect.Width - 12f), maxW);
        float lh = (items.Count * 17f) + 10f;
        float lx = plot.Legend.Location is LegendLocation.UpperLeft or LegendLocation.LowerLeft
            ? g.DataRect.X + 8f
            : g.DataRect.Right - lw - 8f;
        float ly = plot.Legend.Location is LegendLocation.LowerLeft or LegendLocation.LowerRight
            ? g.DataRect.Bottom - lh - 8f
            : g.DataRect.Y + 8f;

        var box = new RectF(lx, ly, lw, lh);
        canvas.FillRoundRect(box, 4f, style.LegendBackground);
        canvas.StrokeRoundRect(box, 4f, new Stroke(style.LegendBorder, 1f));

        var txtStyle = new TextStyle(DefaultFont, 10.5f, style.TickText, Align: TextAlign.Left);
        for (int i = 0; i < items.Count; i++)
        {
            LegendItem item = items[i];
            float iy = ly + 7f + (i * 17f);
            Color swatch = item.IsVisible ? item.Color : style.AxisLine;
            canvas.FillRoundRect(new RectF(lx + 8f, iy + 2f, 11f, 8f), 2f, swatch);
            TextStyle ts = item.IsVisible ? txtStyle : txtStyle with { Color = style.AxisLine };
            canvas.DrawText(item.Label, new RectF(lx + 24f, iy - 1f, lw - 30f, 15f), in ts);
        }
    }

    private static void DrawInteractionOverlay(ref FrameCanvas canvas, RectF dr, PlotInteractionController interaction, PlotStyleColors style)
    {
        if (interaction.CrosshairPixel is { } cp && dr.Contains(cp))
        {
            Stroke stroke = BuildStroke(style.CrosshairLine, 1f, LinePattern.Dashed);
            canvas.DrawLine(new PointF(cp.X, dr.Y), new PointF(cp.X, dr.Bottom), stroke);
            canvas.DrawLine(new PointF(dr.X, cp.Y), new PointF(dr.Right, cp.Y), stroke);
        }

        if (interaction.SelectionBox is { Width: > 1f, Height: > 1f } box)
        {
            canvas.FillRect(box, style.SelectionBoxFill);
            canvas.StrokeRect(box, new Stroke(style.SelectionBoxBorder, 1.2f));
        }
    }
}

using System.Buffers;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Charts.Rendering;

public static partial class PlotCanvasRenderer
{
    private static void RenderSignal(ref FrameCanvas canvas, SignalPlot sp, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments, ref bool usedDecimation)
    {
        double[] vals = sp.Values;
        if (vals.Length == 0 || dr.Width < 2f) return;
        totalInput += vals.Length;

        int iStart = SignalPlot.SafeFloorIndex(((coords.DataXMin - sp.XOffset) / sp.Period) - 1.0, 0, vals.Length - 1);
        int iEnd = SignalPlot.SafeCeilingIndex(((coords.DataXMax - sp.XOffset) / sp.Period) + 1.0, 0, vals.Length - 1);
        if (iEnd < iStart) return;

        int visCount = (iEnd - iStart) + 1;
        int pixelCols = Math.Max(2, (int)MathF.Ceiling(dr.Width));
        if (visCount <= pixelCols * 2)
        {
            PointF[] rented = ArrayPool<PointF>.Shared.Rent(visCount);
            try
            {
                Span<PointF> pts = rented.AsSpan(0, visCount);
                for (int i = 0; i < visCount; i++)
                {
                    int idx = iStart + i;
                    double v = vals[idx];
                    pts[i] = double.IsFinite(v)
                        ? new PointF(coords.GetPixelX(sp.XOffset + (idx * sp.Period)), coords.GetPixelY(v))
                        : new PointF(float.NaN, float.NaN);
                }
                if (sp.FillUnderCurve && sp.FillAlpha > 0)
                    DrawAreaUnderCurve(ref canvas, pts, coords, dr, sp.Color.WithAlpha(sp.FillAlpha));
                DrawPolylineWithGaps(ref canvas, pts, sp.Color, sp.LineWidth, sp.LinePattern, sp.SmoothCurve, ref totalSegments);
            }
            finally { ArrayPool<PointF>.Shared.Return(rented); }
            return;
        }

        usedDecimation = true;
        int startPx = (int)MathF.Floor(dr.X);
        int endPx = (int)MathF.Ceiling(dr.Right) - 1;
        int colCount = Math.Max(0, (endPx - startPx) + 1);
        if (colCount <= 0) return;

        double signalMaxX = sp.XOffset + ((vals.Length - 1) * sp.Period);
        float rawBase = coords.GetPixelY(0.0);
        float basePy = float.IsFinite(rawBase) ? Math.Clamp(rawBase, dr.Y, dr.Bottom) : (coords.IsYInverted ? dr.Y : dr.Bottom);
        Color areaCol = sp.Color.WithAlpha(sp.FillAlpha);
        Stroke lineStroke = BuildStroke(sp.Color, sp.LineWidth, LinePattern.Solid);

        float prevLastY = float.NaN;
        int prevPx = int.MinValue;
        for (int px = startPx; px <= endPx; px++)
        {
            double raw0 = coords.GetDataX(px), raw1 = coords.GetDataX(px + 1);
            double d0 = Math.Min(raw0, raw1), d1 = Math.Max(raw0, raw1);
            if (d1 < sp.XOffset || d0 > signalMaxX) { prevLastY = float.NaN; prevPx = int.MinValue; continue; }

            int k0 = SignalPlot.SafeCeilingIndex((d0 - sp.XOffset) / sp.Period, iStart, iEnd);
            int k1 = SignalPlot.SafeFloorIndex((d1 - sp.XOffset) / sp.Period, iStart, iEnd);
            if (k0 > k1) continue;

            SignalPlot.ScanColumnEnvelope(vals, k0, k1, coords.IsXInverted,
                out bool any, out bool startGap, out bool endGap,
                out double firstY, out double minY, out double maxY, out double lastY);
            if (!any) { prevLastY = float.NaN; prevPx = int.MinValue; continue; }

            float pyTop = coords.GetPixelY(maxY), pyBot = coords.GetPixelY(minY);
            float pyFirst = coords.GetPixelY(firstY), pyLast = coords.GetPixelY(lastY);
            if (!float.IsFinite(pyTop) || !float.IsFinite(pyBot)) { prevLastY = float.NaN; prevPx = int.MinValue; continue; }

            if (sp.FillUnderCurve && sp.FillAlpha > 0)
            {
                float fillTop = (pyTop + pyBot) * 0.5f;
                canvas.FillRect(new RectF(px, MathF.Min(fillTop, basePy), 1f, MathF.Max(1f, MathF.Abs(basePy - fillTop))), areaCol);
            }

            float yLo = MathF.Min(pyTop, pyBot), yHi = MathF.Max(pyTop, pyBot);
            if (float.IsFinite(prevLastY) && !startGap && float.IsFinite(pyFirst))
            {
                if (prevPx == px - 1) { yLo = MathF.Min(yLo, MathF.Min(prevLastY, pyFirst)); yHi = MathF.Max(yHi, MathF.Max(prevLastY, pyFirst)); }
                else if (prevPx != int.MinValue) canvas.DrawLine(new PointF(prevPx, prevLastY), new PointF(px, pyFirst), lineStroke);
            }
            canvas.DrawLine(new PointF(px, yLo), new PointF(px, MathF.Max(yLo + 0.75f, yHi)), lineStroke);
            prevLastY = endGap || !float.IsFinite(pyLast) ? float.NaN : pyLast;
            prevPx = endGap || !float.IsFinite(pyLast) ? int.MinValue : px;
            totalSegments++;
        }
    }

    private static void RenderSignalXY(ref FrameCanvas canvas, SignalXYPlot sxy, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments, ref bool usedDecimation)
    {
        int n = Math.Min(sxy.Xs.Length, sxy.Ys.Length);
        if (n < 2 || dr.Width < 2f) return;
        totalInput += n;
        ReadOnlySpan<double> xs = sxy.Xs.AsSpan(0, n), ys = sxy.Ys.AsSpan(0, n);
        int maxPts = Math.Clamp((int)MathF.Ceiling(dr.Width * 2f), 256, PlotDecimation.DefaultMaxSegments);

        if (PlotDecimation.TryComputeMonotonicViewportSlice(xs, coords.DataXMin, coords.DataXMax, out int s0, out int sc))
        {
            if (sc < 2) return;
            RenderDecimatedXY(ref canvas, xs, ys, s0, sc, maxPts, coords, sxy.Color, sxy.LineWidth, sxy.LinePattern, sxy.SmoothCurve, ref totalSegments, ref usedDecimation);
        }
        else
        {
            RenderDecimatedXY(ref canvas, xs, ys, 0, n, maxPts, coords, sxy.Color, sxy.LineWidth, sxy.LinePattern, sxy.SmoothCurve, ref totalSegments, ref usedDecimation);
        }
    }

    private static void RenderDataStreamer(ref FrameCanvas canvas, DataStreamerPlot ds, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments, ref bool usedDecimation)
    {
        if (ds.Count < 2) return;
        totalInput += ds.Count;
        double[] rented = ArrayPool<double>.Shared.Rent(ds.Count);
        try
        {
            int copied = ds.CopyOrderedSamples(rented.AsSpan(0, ds.Count));
            if (copied < 2) return;
            int maxPts = Math.Clamp((int)MathF.Ceiling(dr.Width * 2f), 256, PlotDecimation.DefaultMaxSegments);
            if (ds.ScrollLeft || copied < ds.Capacity || ds.WriteCursor == 0 || ds.WriteCursor >= copied)
                RenderUniformRun(ref canvas, rented.AsSpan(0, copied), 0, copied, ds.SamplePeriod, maxPts, coords, ds.Color, ds.LineWidth, ds.SmoothCurve, ref totalSegments, ref usedDecimation);
            else
            {
                int split = Math.Clamp(ds.WriteCursor, 0, copied);
                if (split >= 2) RenderUniformRun(ref canvas, rented.AsSpan(0, copied), 0, split, ds.SamplePeriod, maxPts / 2, coords, ds.Color, ds.LineWidth, ds.SmoothCurve, ref totalSegments, ref usedDecimation);
                if (copied - split >= 2) RenderUniformRun(ref canvas, rented.AsSpan(0, copied), split, copied - split, ds.SamplePeriod, maxPts / 2, coords, ds.Color, ds.LineWidth, ds.SmoothCurve, ref totalSegments, ref usedDecimation);
            }
        }
        finally { ArrayPool<double>.Shared.Return(rented); }
    }

    private static void RenderScatter(ref FrameCanvas canvas, ScatterPlot sc, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments, ref bool usedDecimation)
    {
        int n = Math.Min(sc.Xs.Length, sc.Ys.Length);
        if (n == 0) return;
        totalInput += n;
        ReadOnlySpan<double> xs = sc.Xs.AsSpan(0, n), ys = sc.Ys.AsSpan(0, n);
        int maxPts = Math.Clamp((int)MathF.Ceiling(dr.Width * 2f), 256, PlotDecimation.DefaultMaxSegments);
        bool mono = PlotDecimation.TryComputeMonotonicViewportSlice(xs, coords.DataXMin, coords.DataXMax, out int s0, out int sCount);

        if (sc.ConnectPoints && sc.LineWidth > 0f && n >= 2)
        {
            if (sc.StepDisplay)
                RenderStepSpan(ref canvas, xs, ys, mono ? s0 : 0, mono ? sCount : n, StepMode.StepAfter, coords, sc.Color, sc.LineWidth, sc.LinePattern, false, 0, ref totalSegments);
            else if (mono && sCount >= 2)
                RenderDecimatedXY(ref canvas, xs, ys, s0, sCount, maxPts, coords, sc.Color, sc.LineWidth, sc.LinePattern, sc.SmoothCurve, ref totalSegments, ref usedDecimation);
            else if (!mono)
                RenderDecimatedXY(ref canvas, xs, ys, 0, n, maxPts, coords, sc.Color, sc.LineWidth, sc.LinePattern, sc.SmoothCurve, ref totalSegments, ref usedDecimation);
        }

        if (sc.MarkerShape != MarkerShape.None && sc.MarkerSize > 0.5f)
        {
            int mStart = mono ? s0 : 0, mCount = mono ? sCount : n;
            int step = mCount > 1200 ? Math.Max(1, mCount / 600) : 1;
            for (int i = mStart; i < mStart + mCount; i += step)
            {
                if (!double.IsFinite(xs[i]) || !double.IsFinite(ys[i])) continue;
                float px = coords.GetPixelX(xs[i]), py = coords.GetPixelY(ys[i]);
                if (float.IsFinite(px) && float.IsFinite(py) && dr.Contains(px, py))
                    DrawMarker(ref canvas, sc.MarkerShape, px, py, sc.MarkerSize, sc.Color);
            }
        }
    }

    private static void RenderFillY(ref FrameCanvas canvas, FillYPlot fy, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments, ref bool usedDecimation)
    {
        int n = Math.Min(fy.Xs.Length, Math.Min(fy.Y1.Length, fy.Y2.Length));
        if (n < 2) return;
        totalInput += n * 2;
        ReadOnlySpan<double> xs = fy.Xs.AsSpan(0, n), y1 = fy.Y1.AsSpan(0, n), y2 = fy.Y2.AsSpan(0, n);
        int s0 = 0, sc = n;
        if (PlotDecimation.TryComputeMonotonicViewportSlice(xs, coords.DataXMin, coords.DataXMax, out int ms0, out int msc))
        {
            if (msc < 2) return;
            s0 = ms0; sc = msc;
        }
        int maxPts = Math.Clamp((int)MathF.Ceiling(dr.Width * 2f), 256, PlotDecimation.DefaultMaxSegments);
        int cap = Math.Min(sc * 2, Math.Max(sc, maxPts + 64));
        int[] idxBuf = ArrayPool<int>.Shared.Rent(cap);
        try
        {
            int count;
            if (sc > maxPts) { usedDecimation = true; count = PlotDecimation.DecimateBandIndices(xs, y1, y2, s0, sc, maxPts, idxBuf.AsSpan(0, cap)); }
            else
            {
                count = 0; bool prev = false;
                for (int i = s0; i < s0 + sc && count < cap; i++)
                {
                    if (double.IsFinite(xs[i]) && double.IsFinite(y1[i]) && double.IsFinite(y2[i])) { idxBuf[count++] = i; prev = true; }
                    else if (prev && count < cap) { idxBuf[count++] = PlotDecimation.GapSentinel; prev = false; }
                }
            }
            if (count < 2) return;
            PointF[] rented = ArrayPool<PointF>.Shared.Rent(count * 2);
            try
            {
                Span<PointF> up = rented.AsSpan(0, count), lo = rented.AsSpan(count, count);
                for (int i = 0; i < count; i++)
                {
                    int idx = idxBuf[i];
                    if (idx >= 0) { float px = coords.GetPixelX(xs[idx]); up[i] = new PointF(px, coords.GetPixelY(y1[idx])); lo[i] = new PointF(px, coords.GetPixelY(y2[idx])); }
                    else { up[i] = new PointF(float.NaN, float.NaN); lo[i] = new PointF(float.NaN, float.NaN); }
                }
                if (fy.FillColor.A > 0) DrawBandPolygons(ref canvas, up, lo, fy.FillColor, ref totalSegments);
                if (fy.LineWidth > 0f && fy.LineColor.A > 0)
                {
                    int dummy = 0;
                    DrawPolylineWithGaps(ref canvas, up, fy.LineColor, fy.LineWidth, LinePattern.Solid, false, ref dummy);
                    DrawPolylineWithGaps(ref canvas, lo, fy.LineColor, fy.LineWidth, LinePattern.Solid, false, ref dummy);
                }
            }
            finally { ArrayPool<PointF>.Shared.Return(rented); }
        }
        finally { ArrayPool<int>.Shared.Return(idxBuf); }
    }

    private static void RenderErrorBars(ref FrameCanvas canvas, ErrorBarsPlot eb, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments)
    {
        int n = Math.Min(eb.Xs.Length, Math.Min(eb.Ys.Length, Math.Min(eb.YErrorsPositive.Length, eb.YErrorsNegative.Length)));
        if (n == 0) return;
        totalInput += n;
        float halfCap = MathF.Max(0f, eb.CapWidth * 0.5f);
        var stroke = new Stroke(eb.Color, MathF.Max(0.8f, eb.LineWidth));
        for (int i = 0; i < n; i++)
        {
            double x = eb.Xs[i], y = eb.Ys[i], pos = eb.YErrorsPositive[i], neg = eb.YErrorsNegative[i];
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(pos) || !double.IsFinite(neg)) continue;
            float px = coords.GetPixelX(x);
            if (!float.IsFinite(px) || px < dr.X - halfCap || px > dr.Right + halfCap) continue;
            float pyTop = coords.GetPixelY(y + pos), pyBot = coords.GetPixelY(y - neg);
            if (!float.IsFinite(pyTop) || !float.IsFinite(pyBot)) continue;
            canvas.DrawLine(new PointF(px, pyTop), new PointF(px, pyBot), stroke);
            canvas.DrawLine(new PointF(px - halfCap, pyTop), new PointF(px + halfCap, pyTop), stroke);
            canvas.DrawLine(new PointF(px - halfCap, pyBot), new PointF(px + halfCap, pyBot), stroke);
            totalSegments++;
        }
    }

    private static void RenderBar(ref FrameCanvas canvas, BarPlot bp, CoordinateSystem coords, RectF dr, PlotStyleColors style, ref int totalInput, ref int totalSegments)
    {
        if (bp.Bars.Count == 0) return;
        totalInput += bp.Bars.Count;
        double half = bp.BarWidth * 0.5;
        bool horiz = bp.Orientation == BarOrientation.Horizontal;
        var valStyle = new TextStyle(DefaultFont, 9.5f, style.TickText, Align: horiz ? TextAlign.Left : TextAlign.Center);

        for (int i = 0; i < bp.Bars.Count; i++)
        {
            BarItem? b = bp.Bars[i];
            if (b is null || !double.IsFinite(b.Position) || !double.IsFinite(b.Value) || !double.IsFinite(b.ValueBase)) continue;
            float x0 = horiz ? coords.GetPixelX(Math.Min(b.ValueBase, b.Value)) : coords.GetPixelX(b.Position - half);
            float x1 = horiz ? coords.GetPixelX(Math.Max(b.ValueBase, b.Value)) : coords.GetPixelX(b.Position + half);
            float y0 = horiz ? coords.GetPixelY(b.Position + half) : coords.GetPixelY(Math.Max(b.ValueBase, b.Value));
            float y1 = horiz ? coords.GetPixelY(b.Position - half) : coords.GetPixelY(Math.Min(b.ValueBase, b.Value));
            if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(x1) || !float.IsFinite(y1)) continue;

            var rect = new RectF(MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(1.5f, MathF.Abs(x1 - x0)), MathF.Max(1.5f, MathF.Abs(y1 - y0)));
            Color fill = b.FillColor ?? bp.FillColor;
            Color border = b.BorderColor ?? bp.BorderColor;
            float r = MathF.Min(bp.CornerRadius, MathF.Min(rect.Width, rect.Height) * 0.5f);
            if (r > 0.5f)
            {
                canvas.FillRoundRect(rect, r, fill);
                if (bp.BorderWidth > 0f && rect.Width > 3f && rect.Height > 3f) canvas.StrokeRoundRect(rect, r, new Stroke(border, bp.BorderWidth));
            }
            else
            {
                canvas.FillRect(rect, fill);
                if (bp.BorderWidth > 0f && rect.Width > 3f && rect.Height > 3f) canvas.StrokeRect(rect, new Stroke(border, bp.BorderWidth));
            }
            if (bp.ShowValueLabels)
            {
                string txt = TickGenerator.FormatNumber(b.Value - b.ValueBase);
                RectF lblRect = horiz ? new RectF(rect.Right + 4f, rect.MidY - 7f, 48f, 14f) : new RectF(rect.MidX - 24f, MathF.Max(dr.Y + 1f, rect.Y - 15f), 48f, 14f);
                canvas.DrawText(txt, lblRect, in valStyle);
            }
            totalSegments++;
        }
    }

    private static void RenderCandlestick(ref FrameCanvas canvas, CandlestickPlot cs, CoordinateSystem coords, ref int totalInput, ref int totalSegments)
    {
        if (cs.Bars.Count == 0) return;
        totalInput += cs.Bars.Count;
        double xMinLim = coords.DataXMin, xMaxLim = coords.DataXMax;
        for (int i = 0; i < cs.Bars.Count; i++)
        {
            OhlcBar b = cs.Bars[i];
            if (!CandlestickPlot.IsFiniteBar(in b) || b.Position + b.Span < xMinLim || b.Position - b.Span > xMaxLim) continue;
            Color col = b.IsBullish ? cs.BullishColor : cs.BearishColor;
            float cx = coords.GetPixelX(b.Position), yH = coords.GetPixelY(b.High), yL = coords.GetPixelY(b.Low);
            float yO = coords.GetPixelY(b.Open), yC = coords.GetPixelY(b.Close);
            if (!float.IsFinite(cx) || !float.IsFinite(yH) || !float.IsFinite(yL) || !float.IsFinite(yO) || !float.IsFinite(yC)) continue;
            float halfW = Math.Clamp(MathF.Abs(coords.GetPixelX(b.Position + (b.Span * 0.5)) - cx) * 0.85f, 1.5f, 18f);
            canvas.DrawLine(new PointF(cx, yH), new PointF(cx, yL), new Stroke(col, 1.4f));
            if (cs.IsOhlcMode)
            {
                canvas.DrawLine(new PointF(cx - halfW, yO), new PointF(cx, yO), new Stroke(col, 1.8f));
                canvas.DrawLine(new PointF(cx, yC), new PointF(cx + halfW, yC), new Stroke(col, 1.8f));
            }
            else
            {
                canvas.FillRect(new RectF(cx - halfW, MathF.Min(yO, yC), halfW * 2f, MathF.Max(2f, MathF.Abs(yC - yO))), col);
            }
            totalSegments++;
        }
    }

    private static void RenderHeatmap(ref FrameCanvas canvas, HeatmapPlot hm, CoordinateSystem coords, ref int totalInput, ref int totalSegments)
    {
        if (hm.Rows <= 0 || hm.Cols <= 0) return;
        totalInput += hm.Rows * hm.Cols;
        float x0 = coords.GetPixelX(hm.XMin), x1 = coords.GetPixelX(hm.XMax);
        float yTop = coords.GetPixelY(hm.YMax), yBot = coords.GetPixelY(hm.YMin);
        if (!float.IsFinite(x0) || !float.IsFinite(x1) || !float.IsFinite(yTop) || !float.IsFinite(yBot)) return;

        var dst = new RectF(MathF.Min(x0, x1), MathF.Min(yTop, yBot), MathF.Abs(x1 - x0), MathF.Abs(yBot - yTop));
        if (dst.IsEmpty) return;

        byte[] rgba = GC.AllocateUninitializedArray<byte>(checked(hm.Rows * hm.Cols * 4));
        double invSpan = 1.0 / Math.Max(1e-12, hm.MaxValue - hm.MinValue);
        bool flipX = x1 < x0, flipY = yBot < yTop;
        for (int r = 0; r < hm.Rows; r++)
        {
            int dstRow = flipY ? r : (hm.Rows - 1 - r);
            int srcOff = r * hm.Cols;
            int dstOff = dstRow * hm.Cols * 4;
            for (int c = 0; c < hm.Cols; c++)
            {
                int dstCol = flipX ? (hm.Cols - 1 - c) : c;
                double v = hm.FlatValues[srcOff + c];
                Color col = double.IsFinite(v) ? ChartPalettes.SampleColormap(hm.Colormap, (v - hm.MinValue) * invSpan) : Color.Transparent;
                int p = dstOff + (dstCol * 4);
                rgba[p] = col.R; rgba[p + 1] = col.G; rgba[p + 2] = col.B; rgba[p + 3] = col.A;
            }
        }
        var img = new RgbaImage(hm.Cols, hm.Rows, rgba, hasNonOpaqueAlpha: false);
        canvas.DrawImage(img, dst);
        totalSegments += hm.Rows * hm.Cols;
    }

    private static void RenderStepLine(ref FrameCanvas canvas, StepLinePlot sl, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments)
    {
        int n = Math.Min(sl.Xs.Length, sl.Ys.Length);
        if (n < 2) return;
        totalInput += n;
        RenderStepSpan(ref canvas, sl.Xs.AsSpan(0, n), sl.Ys.AsSpan(0, n), 0, n, sl.Mode, coords, sl.Color, sl.LineWidth, sl.LinePattern, sl.FillUnderCurve, sl.FillAlpha, ref totalSegments);
        if (sl.MarkerShape != MarkerShape.None && sl.MarkerSize > 0.5f)
        {
            for (int i = 0; i < n; i++)
            {
                if (!double.IsFinite(sl.Xs[i]) || !double.IsFinite(sl.Ys[i])) continue;
                float px = coords.GetPixelX(sl.Xs[i]), py = coords.GetPixelY(sl.Ys[i]);
                if (dr.Contains(px, py)) DrawMarker(ref canvas, sl.MarkerShape, px, py, sl.MarkerSize, sl.Color);
            }
        }
    }

    private static void RenderStackedArea(ref FrameCanvas canvas, StackedAreaPlot sa, CoordinateSystem coords, RectF dr, ref int totalInput, ref int totalSegments)
    {
        int n = sa.Xs.Length;
        if (n == 0 || sa.Series.Count == 0) return;
        totalInput += n * sa.Series.Count;

        if (n == 1)
        {
            if (!double.IsFinite(sa.Xs[0])) return;
            float px = coords.GetPixelX(sa.Xs[0]);
            if (!float.IsFinite(px)) return;
            float halfW = Math.Clamp(dr.Width * 0.14f, 18f, 56f);
            double prev = 0.0;
            for (int s = 0; s < sa.Series.Count; s++)
            {
                StackedAreaSeries ser = sa.Series[s];
                double delta = ser.Values.Length > 0 && double.IsFinite(ser.Values[0]) && ser.Values[0] > 0.0 ? ser.Values[0] : 0.0;
                double cur = prev + delta;
                float pyBot = coords.GetPixelY(prev), pyTop = coords.GetPixelY(cur);
                if (float.IsFinite(pyBot) && float.IsFinite(pyTop))
                {
                    var band = new RectF(px - halfW, MathF.Min(pyTop, pyBot), halfW * 2f, MathF.Max(2f, MathF.Abs(pyBot - pyTop)));
                    canvas.FillRect(band, ser.Color.WithAlpha(ser.FillAlpha));
                    if (sa.BorderLineWidth > 0f)
                        canvas.DrawLine(new PointF(px - halfW, pyTop), new PointF(px + halfW, pyTop), new Stroke(ser.Color, sa.BorderLineWidth));
                    canvas.FillCircle(px, pyTop, 3f, ser.Color);
                    totalSegments++;
                }
                prev = cur;
            }
            return;
        }

        double[] prevBuf = ArrayPool<double>.Shared.Rent(n);
        double[] curBuf = ArrayPool<double>.Shared.Rent(n);
        PointF[] ptsBuf = ArrayPool<PointF>.Shared.Rent(n * 2);
        try
        {
            prevBuf.AsSpan(0, n).Clear();
            Span<PointF> up = ptsBuf.AsSpan(0, n), lo = ptsBuf.AsSpan(n, n);
            for (int s = 0; s < sa.Series.Count; s++)
            {
                StackedAreaSeries ser = sa.Series[s];
                for (int i = 0; i < n; i++)
                {
                    double delta = i < ser.Values.Length && double.IsFinite(ser.Values[i]) && ser.Values[i] > 0.0 ? ser.Values[i] : 0.0;
                    curBuf[i] = prevBuf[i] + delta;
                    if (double.IsFinite(sa.Xs[i]))
                    {
                        float px = coords.GetPixelX(sa.Xs[i]);
                        lo[i] = new PointF(px, coords.GetPixelY(prevBuf[i]));
                        up[i] = new PointF(px, coords.GetPixelY(curBuf[i]));
                    }
                    else { lo[i] = new PointF(float.NaN, float.NaN); up[i] = new PointF(float.NaN, float.NaN); }
                }
                DrawBandPolygons(ref canvas, up, lo, ser.Color.WithAlpha(ser.FillAlpha), ref totalSegments);
                if (sa.BorderLineWidth > 0f) { int d = 0; DrawPolylineWithGaps(ref canvas, up, ser.Color, sa.BorderLineWidth, LinePattern.Solid, false, ref d); }
                curBuf.AsSpan(0, n).CopyTo(prevBuf.AsSpan(0, n));
            }
        }
        finally { ArrayPool<double>.Shared.Return(prevBuf); ArrayPool<double>.Shared.Return(curBuf); ArrayPool<PointF>.Shared.Return(ptsBuf); }
    }

    private static void RenderBubble(ref FrameCanvas canvas, BubblePlot bb, CoordinateSystem coords, ref int totalInput, ref int totalSegments)
    {
        int n = Math.Min(bb.Xs.Length, Math.Min(bb.Ys.Length, bb.Sizes.Length));
        if (n == 0) return;
        totalInput += n;
        double minS = double.PositiveInfinity, maxS = double.NegativeInfinity;
        double minC = double.PositiveInfinity, maxC = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            double sv = bb.Sizes[i];
            if (double.IsFinite(sv) && sv >= 0.0) { if (sv < minS) minS = sv; if (sv > maxS) maxS = sv; }
            if (bb.ColorValues is { } cv && i < cv.Length && double.IsFinite(cv[i])) { if (cv[i] < minC) minC = cv[i]; if (cv[i] > maxC) maxC = cv[i]; }
        }
        double sSpan = double.IsFinite(minS) && maxS > minS ? maxS - minS : 1.0;
        double cSpan = double.IsFinite(minC) && maxC > minC ? maxC - minC : 1.0;

        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(bb.Xs[i]) || !double.IsFinite(bb.Ys[i]) || !double.IsFinite(bb.Sizes[i]) || bb.Sizes[i] < 0.0) continue;
            float px = coords.GetPixelX(bb.Xs[i]), py = coords.GetPixelY(bb.Ys[i]);
            if (!float.IsFinite(px) || !float.IsFinite(py)) continue;
            float t = double.IsFinite(minS) ? (float)Math.Sqrt(Math.Clamp((bb.Sizes[i] - minS) / sSpan, 0.0, 1.0)) : 0.5f;
            float r = bb.MinRadius + (t * (bb.MaxRadius - bb.MinRadius));
            Color fill = bb.FillColor, border = bb.BorderColor;
            if (bb.ColorValues is { } cv && i < cv.Length && double.IsFinite(cv[i]))
            {
                Color mc = ChartPalettes.SampleColormap(bb.Colormap, (cv[i] - minC) / cSpan);
                fill = mc.WithAlpha(bb.FillColor.A);
                border = mc;
            }
            canvas.FillCircle(px, py, r, fill);
            if (bb.BorderWidth > 0f) canvas.StrokeCircle(px, py, r, new Stroke(border, bb.BorderWidth));
            totalSegments++;
        }
    }

    private static void RenderLollipop(ref FrameCanvas canvas, LollipopPlot lp, CoordinateSystem coords, ref int totalInput, ref int totalSegments)
    {
        int n = Math.Min(lp.Positions.Length, lp.Values.Length);
        if (n == 0) return;
        totalInput += n;
        bool horiz = lp.Orientation == BarOrientation.Horizontal;
        var stroke = new Stroke(lp.Color, MathF.Max(1f, lp.StemWidth));
        for (int i = 0; i < n; i++)
        {
            double p = lp.Positions[i], v = lp.Values[i];
            if (!double.IsFinite(p) || !double.IsFinite(v)) continue;
            PointF a = horiz ? new PointF(coords.GetPixelX(lp.Baseline), coords.GetPixelY(p)) : new PointF(coords.GetPixelX(p), coords.GetPixelY(lp.Baseline));
            PointF b = horiz ? new PointF(coords.GetPixelX(v), coords.GetPixelY(p)) : new PointF(coords.GetPixelX(p), coords.GetPixelY(v));
            canvas.DrawLine(a, b, stroke);
            DrawMarker(ref canvas, lp.HeadShape, b.X, b.Y, lp.HeadSize, lp.Color);
            totalSegments++;
        }
    }
}

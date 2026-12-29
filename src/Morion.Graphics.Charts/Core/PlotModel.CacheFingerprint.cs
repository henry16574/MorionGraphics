using System.Runtime.CompilerServices;
using Morion.Graphics.Charts.Plottables;
using Morion.Graphics.Charts.Styling;

namespace Morion.Graphics.Charts.Core;

public sealed partial class PlotModel
{
    private const ulong FnvOffset = 14695981039346656037ul;
    private const ulong FnvPrime = 1099511628211ul;

    /// <summary>計算包含全部座標軸組態、主題色票與全部 30 種可繪物件狀態之零堆積指紋。</summary>
    public ulong ComputeRenderStateFingerprint(PlotStyleColors style)
    {
        ulong h = FnvOffset;
        Mix(ref h, (ulong)_revision);
        Mix(ref h, (ulong)Theme);
        MixString(ref h, Title);
        MixString(ref h, Subtitle);
        MixColor(ref h, style.FigureBackground);
        MixColor(ref h, style.DataBackground);
        MixColor(ref h, style.DataBorder);
        MixColor(ref h, style.MajorGrid);
        MixColor(ref h, style.MinorGrid);
        MixColor(ref h, style.AxisLine);
        MixColor(ref h, style.TickText);
        MixColor(ref h, style.TitleText);
        Mix(ref h, (style.TransparentBackground ? 1ul : 0ul) | (style.ShowFrame ? 2ul : 0ul));

        MixAxis(ref h, Axes.Bottom);
        MixAxis(ref h, Axes.Left);
        MixAxis(ref h, Axes.Top);
        MixAxis(ref h, Axes.Right);

        Mix(ref h, (ulong)_plottables.Count);
        for (int i = 0; i < _plottables.Count; i++) MixPlottable(ref h, _plottables[i]);
        return h;
    }

    internal ulong ComputeCustomTicksAndFormattersHash()
    {
        ulong h = FnvOffset;
        MixAxisTicksConfig(ref h, Axes.Bottom);
        MixAxisTicksConfig(ref h, Axes.Left);
        MixAxisTicksConfig(ref h, Axes.Top);
        MixAxisTicksConfig(ref h, Axes.Right);
        return h;
    }

    private static void MixAxis(ref ulong h, PlotAxis axis)
    {
        Mix(ref h, (ulong)BitConverter.DoubleToInt64Bits(axis.Min));
        Mix(ref h, (ulong)BitConverter.DoubleToInt64Bits(axis.Max));
        Mix(ref h, (ulong)axis.Scale);
        Mix(ref h, (axis.IsVisible ? 1ul : 0ul) | (axis.IsInverted ? 2ul : 0ul) | (axis.ShowGridLines ? 4ul : 0ul) | (axis.ShowMinorGridLines ? 8ul : 0ul));
        MixString(ref h, axis.Label);
        MixAxisTicksConfig(ref h, axis);
    }

    private static void MixAxisTicksConfig(ref ulong h, PlotAxis axis)
    {
        if (axis.CustomTicks is { Count: > 0 } ct)
        {
            Mix(ref h, (ulong)ct.Count);
            for (int i = 0; i < ct.Count; i++) { Mix(ref h, (ulong)BitConverter.DoubleToInt64Bits(ct[i].Position)); MixString(ref h, ct[i].Label); }
        }
        else Mix(ref h, 0x5A5Aul);
        Mix(ref h, axis.TickFormatter is not null ? (ulong)(uint)RuntimeHelpers.GetHashCode(axis.TickFormatter) : 0ul);
    }

    private static void MixPlottable(ref ulong h, IPlottable p)
    {
        Mix(ref h, (ulong)(uint)RuntimeHelpers.GetHashCode(p));
        Mix(ref h, p.IsVisible ? 1ul : 0ul);
        Mix(ref h, ((ulong)p.XAxisEdge << 4) | (ulong)p.YAxisEdge);
        MixString(ref h, p.Label);

        switch (p)
        {
            case SignalPlot sp:
                Mix(ref h, 101ul); MixDoubleArray(ref h, sp.Values);
                MixDouble(ref h, sp.Period); MixDouble(ref h, sp.XOffset); MixColor(ref h, sp.Color);
                MixFloat(ref h, sp.LineWidth); Mix(ref h, (ulong)sp.LinePattern);
                Mix(ref h, (sp.SmoothCurve ? 1ul : 0ul) | (sp.FillUnderCurve ? 2ul : 0ul) | ((ulong)sp.FillAlpha << 4));
                break;
            case SignalXYPlot sxy:
                Mix(ref h, 102ul); MixDoubleArray(ref h, sxy.Xs); MixDoubleArray(ref h, sxy.Ys);
                MixColor(ref h, sxy.Color); MixFloat(ref h, sxy.LineWidth); Mix(ref h, sxy.SmoothCurve ? 1ul : 0ul);
                break;
            case ScatterPlot sc:
                Mix(ref h, 103ul); MixDoubleArray(ref h, sc.Xs); MixDoubleArray(ref h, sc.Ys);
                MixColor(ref h, sc.Color); MixFloat(ref h, sc.LineWidth); Mix(ref h, (ulong)sc.MarkerShape);
                MixFloat(ref h, sc.MarkerSize); Mix(ref h, (sc.ConnectPoints ? 1ul : 0ul) | (sc.StepDisplay ? 2ul : 0ul) | (sc.SmoothCurve ? 4ul : 0ul));
                break;
            case FillYPlot fy:
                Mix(ref h, 104ul); MixDoubleArray(ref h, fy.Xs); MixDoubleArray(ref h, fy.Y1); MixDoubleArray(ref h, fy.Y2);
                MixColor(ref h, fy.FillColor); MixColor(ref h, fy.LineColor); MixFloat(ref h, fy.LineWidth);
                break;
            case ErrorBarsPlot eb:
                Mix(ref h, 105ul); MixDoubleArray(ref h, eb.Xs); MixDoubleArray(ref h, eb.Ys);
                MixDoubleArray(ref h, eb.YErrorsPositive); MixDoubleArray(ref h, eb.YErrorsNegative); MixColor(ref h, eb.Color);
                break;
            case BarPlot bp:
                Mix(ref h, 106ul); Mix(ref h, (ulong)bp.Bars.Count); MixDouble(ref h, bp.BarWidth);
                Mix(ref h, (ulong)bp.Orientation | (bp.ShowValueLabels ? 4ul : 0ul));
                MixFloat(ref h, bp.CornerRadius); MixColor(ref h, bp.FillColor); MixColor(ref h, bp.BorderColor);
                break;
            case HistogramPlot hp:
                Mix(ref h, 107ul); MixDoubleArray(ref h, hp.BinCenters); MixDoubleArray(ref h, hp.Counts); MixColor(ref h, hp.FillColor);
                break;
            case CandlestickPlot cs:
                Mix(ref h, 108ul); Mix(ref h, (ulong)cs.Bars.Count); Mix(ref h, cs.IsOhlcMode ? 1ul : 0ul);
                MixColor(ref h, cs.BullishColor); MixColor(ref h, cs.BearishColor);
                break;
            case HeatmapPlot hm:
                Mix(ref h, 109ul); Mix(ref h, (ulong)hm.Colormap); Mix(ref h, (ulong)hm.Rows); Mix(ref h, (ulong)hm.Cols);
                MixDouble(ref h, hm.MinValue); MixDouble(ref h, hm.MaxValue); MixDoubleArray(ref h, hm.FlatValues);
                break;
            case PiePlot pie:
                Mix(ref h, 110ul); Mix(ref h, (ulong)pie.Slices.Count); MixFloat(ref h, pie.InnerFraction);
                MixFloat(ref h, pie.StartAngleDegrees); MixFloat(ref h, pie.ExplodeFraction);
                MixString(ref h, pie.CenterTitle); MixString(ref h, pie.CenterSubtitle);
                for (int k = 0; k < pie.Slices.Count; k++) { Mix(ref h, pie.IsSliceVisible(k) ? 1ul : 0ul); MixDouble(ref h, pie.GetSliceValue(k)); }
                break;
            case AxisLinePlot al:
                Mix(ref h, 111ul); Mix(ref h, al.IsHorizontal ? 1ul : 0ul); MixDouble(ref h, al.Position); MixColor(ref h, al.Color);
                break;
            case AxisSpanPlot sp:
                Mix(ref h, 112ul); Mix(ref h, sp.IsHorizontal ? 1ul : 0ul); MixDouble(ref h, sp.Start); MixDouble(ref h, sp.End); MixColor(ref h, sp.FillColor);
                break;
            case CrosshairPlot ch:
                Mix(ref h, 113ul); MixDouble(ref h, ch.X); MixDouble(ref h, ch.Y); MixColor(ref h, ch.Color);
                break;
            case AnnotationPlot ann:
                Mix(ref h, 114ul); MixString(ref h, ann.Text); MixDouble(ref h, ann.X); MixDouble(ref h, ann.Y);
                break;
            case DataStreamerPlot ds:
                Mix(ref h, 115ul); Mix(ref h, unchecked((ulong)ds.DataVersion)); Mix(ref h, (ulong)ds.Count); Mix(ref h, (ulong)ds.WriteCursor);
                break;
            case SparklinePlot sk:
                Mix(ref h, 116ul); MixDoubleArray(ref h, sk.Values); MixColor(ref h, sk.LineColor);
                break;
            case ProgressBarPlot pb:
                Mix(ref h, 117ul); Mix(ref h, (ulong)pb.Items.Count); MixDouble(ref h, pb.Min); MixDouble(ref h, pb.Max);
                for (int k = 0; k < pb.Items.Count; k++) MixDouble(ref h, pb.Items[k].Value);
                break;
            case RadialGaugePlot rg:
                Mix(ref h, 118ul); MixDouble(ref h, rg.Value); MixDouble(ref h, rg.Min); MixDouble(ref h, rg.Max); MixColor(ref h, rg.FillColor);
                break;
            case BoxPlot bx:
                Mix(ref h, 119ul); Mix(ref h, (ulong)bx.Boxes.Count); MixColor(ref h, bx.FillColor);
                break;
            case ViolinPlot vp:
                Mix(ref h, 120ul); Mix(ref h, (ulong)vp.Violins.Count); MixColor(ref h, vp.FillColor);
                break;
            case RadarPlot rd:
                Mix(ref h, 121ul); Mix(ref h, (ulong)rd.AxesLabels.Count); Mix(ref h, (ulong)rd.Series.Count); MixDouble(ref h, rd.MaxValue);
                break;
            case WaterfallPlot wf:
                Mix(ref h, 122ul); Mix(ref h, (ulong)wf.Steps.Count);
                break;
            case FunnelPlot fn:
                Mix(ref h, 123ul); Mix(ref h, (ulong)fn.Stages.Count);
                break;
            case TreemapPlot tm:
                Mix(ref h, 124ul); Mix(ref h, (ulong)tm.Items.Count);
                break;
            case BubblePlot bb:
                Mix(ref h, 125ul); MixDoubleArray(ref h, bb.Xs); MixDoubleArray(ref h, bb.Ys); MixDoubleArray(ref h, bb.Sizes);
                break;
            case StackedAreaPlot sa:
                Mix(ref h, 126ul); MixDoubleArray(ref h, sa.Xs); Mix(ref h, (ulong)sa.Series.Count);
                break;
            case StepLinePlot sl:
                Mix(ref h, 127ul); MixDoubleArray(ref h, sl.Xs); MixDoubleArray(ref h, sl.Ys); Mix(ref h, (ulong)sl.Mode);
                break;
            case LollipopPlot lp:
                Mix(ref h, 128ul); MixDoubleArray(ref h, lp.Positions); MixDoubleArray(ref h, lp.Values); Mix(ref h, (ulong)lp.Orientation);
                break;
            case BulletPlot bl:
                Mix(ref h, 129ul); Mix(ref h, (ulong)bl.Items.Count); Mix(ref h, (ulong)bl.Orientation);
                break;
            case PolarPlot pl:
                Mix(ref h, 130ul); MixDoubleArray(ref h, pl.Angles); MixDoubleArray(ref h, pl.Radii); MixDouble(ref h, pl.MaxRadius);
                break;
        }
    }

    private static void MixDoubleArray(ref ulong h, double[] arr)
    {
        Mix(ref h, (ulong)(uint)RuntimeHelpers.GetHashCode(arr));
        int len = arr.Length;
        Mix(ref h, (ulong)len);
        if (len == 0) return;
        int step = len <= 256 ? 1 : Math.Max(1, len / 64);
        for (int i = 0; i < len; i += step) MixDouble(ref h, arr[i]);
        MixDouble(ref h, arr[len - 1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mix(ref ulong h, ulong value) { h ^= value; h *= FnvPrime; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixDouble(ref ulong h, double v) => Mix(ref h, (ulong)BitConverter.DoubleToInt64Bits(v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixFloat(ref ulong h, float v) => Mix(ref h, (uint)BitConverter.SingleToInt32Bits(v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MixColor(ref ulong h, Color c) => Mix(ref h, (uint)(c.R | (c.G << 8) | (c.B << 16) | (c.A << 24)));

    private static void MixString(ref ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) { Mix(ref h, 0ul); return; }
        Mix(ref h, (ulong)s.Length);
        for (int i = 0; i < s.Length; i++) Mix(ref h, s[i]);
    }
}

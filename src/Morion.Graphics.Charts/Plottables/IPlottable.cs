using Morion.Graphics.Charts.Core;

namespace Morion.Graphics.Charts.Plottables;

public sealed record LegendItem(
    string Label,
    Color Color,
    MarkerShape Marker,
    bool IsVisible,
    IPlottable Source,
    int ItemIndex = -1);

internal static class LegendItemCacheHelper
{
    public static IReadOnlyList<LegendItem> GetOrUpdateSingle(
        ref LegendItem[]? cache,
        string label,
        Color color,
        MarkerShape marker,
        bool isVisible,
        IPlottable source)
    {
        if (string.IsNullOrEmpty(label)) return [];
        if (cache is { Length: 1 } arr)
        {
            LegendItem cur = arr[0];
            if (ReferenceEquals(cur.Source, source) &&
                cur.IsVisible == isVisible &&
                cur.Marker == marker &&
                cur.Color == color &&
                string.Equals(cur.Label, label, StringComparison.Ordinal))
            {
                return arr;
            }
            arr[0] = new LegendItem(label, color, marker, isVisible, source);
            return arr;
        }

        cache = [new LegendItem(label, color, marker, isVisible, source)];
        return cache;
    }
}

/// <summary>所有科學／金融／商業統計可繪物件契約介面（實際渲染由 <c>PlotCanvasRenderer</c> 以零配置 <c>ref FrameCanvas</c> 派發）。</summary>
public interface IPlottable
{
    string Label { get; set; }
    bool IsVisible { get; set; }
    AxisEdge XAxisEdge { get; set; }
    AxisEdge YAxisEdge { get; set; }

    AxisLimits? GetDataLimits();
    IReadOnlyList<LegendItem> GetLegendItems();
    bool TryGetNearest(double dataX, double dataY, CoordinateSystem coords, out NearestDataPoint nearest);
}

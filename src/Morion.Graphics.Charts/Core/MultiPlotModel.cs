using Morion.Graphics.Charts.Styling;
using Morion.Graphics.Drawing;

namespace Morion.Graphics.Charts.Core;

/// <summary>多圖網格排版模型（<c>rows x cols</c> 子圖矩陣，單一 <see cref="FrameCanvas"/> 零配置渲染）。</summary>
public sealed class MultiPlotModel
{
    private readonly PlotModel[] _plots;

    public MultiPlotModel(int rows, int cols, float gutter = 8f)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(cols, 1);
        Rows = rows;
        Cols = cols;
        Gutter = float.IsFinite(gutter) ? Math.Max(0f, gutter) : 8f;
        _plots = new PlotModel[checked(rows * cols)];
        for (int i = 0; i < _plots.Length; i++) _plots[i] = new PlotModel();
    }

    public int Rows { get; }
    public int Cols { get; }
    public int Count => _plots.Length;
    public float Gutter { get; set; }

    public PlotModel GetPlot(int row, int col)
    {
        if ((uint)row >= (uint)Rows) throw new ArgumentOutOfRangeException(nameof(row));
        if ((uint)col >= (uint)Cols) throw new ArgumentOutOfRangeException(nameof(col));
        return _plots[(row * Cols) + col];
    }

    public PlotModel this[int row, int col] => GetPlot(row, col);

    public void SetPlot(int row, int col, PlotModel plot)
    {
        ArgumentNullException.ThrowIfNull(plot);
        if ((uint)row >= (uint)Rows) throw new ArgumentOutOfRangeException(nameof(row));
        if ((uint)col >= (uint)Cols) throw new ArgumentOutOfRangeException(nameof(col));
        _plots[(row * Cols) + col] = plot;
    }

    public RectF GetCellBounds(int row, int col, RectF totalBounds)
    {
        if ((uint)row >= (uint)Rows || (uint)col >= (uint)Cols || totalBounds.IsEmpty) return RectF.Empty;
        float cellW = MathF.Max(1f, (totalBounds.Width - (Gutter * (Cols - 1))) / Cols);
        float cellH = MathF.Max(1f, (totalBounds.Height - (Gutter * (Rows - 1))) / Rows);
        return new RectF(
            totalBounds.X + (col * (cellW + Gutter)),
            totalBounds.Y + (row * (cellH + Gutter)),
            cellW,
            cellH);
    }

    public void LinkAllX()
    {
        for (int i = 1; i < _plots.Length; i++) _plots[0].Axes.LinkX(_plots[i].Axes);
    }

    public void LinkAllY()
    {
        for (int i = 1; i < _plots.Length; i++) _plots[0].Axes.LinkY(_plots[i].Axes);
    }

    public void Render(ref FrameCanvas canvas, RectF bounds, PlotStyleColors? style = null)
    {
        if (bounds.IsEmpty) return;
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                RectF cell = GetCellBounds(r, c, bounds);
                _plots[(r * Cols) + c].Render(ref canvas, cell, style);
            }
        }
    }
}

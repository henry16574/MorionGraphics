using Morion.Graphics.Charts.Plottables;

namespace Morion.Graphics.Charts.Core;

/// <summary>UI 無關圖表互動控制器：提供平移、框選縮放、游標滾輪縮放、雙擊 AutoScale、Undo/Redo、即時十字準線、命中測試與可拖曳線／區間／註解。</summary>
public sealed class PlotInteractionController
{
    private enum DragMode : byte { None, Pan, BoxZoom, AxisLine, AxisSpan, Annotation }

    private PlotModel _plot;
    private readonly PlotViewHistory _history = new();
    private DragMode _dragMode;
    private ChartPointerButton _activeButton;
    private PointF _dragStartPx;
    private PointF _dragLastPx;
    private PlotAxisSnapshot _dragStartSnapshot;
    private AxisLinePlot? _draggingLine;
    private AxisSpanPlot? _draggingSpan;
    private int _draggingSpanEdge;
    private double _spanGrabOffset;
    private AnnotationPlot? _draggingAnnotation;
    private double _annGrabOffsetX, _annGrabOffsetY;
    private RectF _lastBounds;
    private RectF _lastDataRect;

    public PlotInteractionController(PlotModel plot, int historyCapacity = 64)
    {
        ArgumentNullException.ThrowIfNull(plot);
        _plot = plot;
        if (historyCapacity != 64) _history = new PlotViewHistory(historyCapacity);
    }

    public PlotModel Plot => _plot;

    /// <summary>重新綁定互動控制器所操作之 <see cref="PlotModel"/> 並重置歷史與拖曳狀態。</summary>
    public void SetPlot(PlotModel plot)
    {
        ArgumentNullException.ThrowIfNull(plot);
        if (ReferenceEquals(_plot, plot)) return;
        _plot = plot;
        _history.Clear();
        _dragMode = DragMode.None;
        _draggingLine = null;
        _draggingSpan = null;
        _draggingAnnotation = null;
        SelectionBox = null;
        HoverHit = PlotHitResult.None;
        if (_lastBounds.Width > 0f && _lastBounds.Height > 0f) _lastDataRect = _plot.ComputeLayoutGeometry(_lastBounds).DataRect;
        ViewChanged?.Invoke();
    }
    public PlotViewHistory History => _history;
    public bool EnableLiveCrosshair { get; set; } = true;
    public bool IsDragging => _dragMode != DragMode.None;
    public RectF? SelectionBox { get; private set; }
    public PointF? CrosshairPixel { get; private set; }
    public PlotHitResult HoverHit { get; private set; } = PlotHitResult.None;

    public event Action? ViewChanged;
    public event Action<PlotHitResult>? HoverChanged;

    public void UpdateViewport(RectF figureBounds)
    {
        _lastBounds = figureBounds;
        _lastDataRect = _plot.ComputeLayoutGeometry(figureBounds).DataRect;
    }

    public PlotAxisSnapshot CaptureSnapshot()
    {
        AxisManager a = _plot.Axes;
        return new PlotAxisSnapshot(
            a.GetLimits(AxisEdge.Bottom, AxisEdge.Left),
            a.GetLimits(AxisEdge.Bottom, AxisEdge.Right),
            a.Right.IsVisible,
            a.GetLimits(AxisEdge.Top, AxisEdge.Left),
            a.IsTopAxisIndependent,
            a.Top.IsVisible,
            a.Bottom.IsInverted,
            a.Left.IsInverted,
            a.Right.IsInverted,
            a.Top.IsInverted,
            a.HasIndependentTopLimits);
    }

    public void ApplySnapshot(in PlotAxisSnapshot snapshot)
    {
        AxisManager a = _plot.Axes;
        a.Bottom.IsInverted = snapshot.BottomInverted;
        a.Left.IsInverted = snapshot.LeftInverted;
        a.Right.IsInverted = snapshot.RightInverted;
        a.Top.IsInverted = snapshot.TopInverted;
        a.Right.IsVisible = snapshot.RightVisible;
        if (snapshot.RightVisible) a.SetRightLimitsY(snapshot.RightLimits.Bottom, snapshot.RightLimits.Top);
        a.Top.IsVisible = snapshot.TopVisible;
        a.HasIndependentTopLimits = snapshot.HasIndependentTopLimits;
        if (snapshot.TopIndependent && snapshot.TopLimits is { } tl) a.SetTopLimitsX(tl.Left, tl.Right);
        else a.ResetIndependentTopAxis();
        a.SetLimits(snapshot.PrimaryLimits.Left, snapshot.PrimaryLimits.Right, snapshot.PrimaryLimits.Bottom, snapshot.PrimaryLimits.Top);
        ViewChanged?.Invoke();
    }

    public bool Undo()
    {
        if (!_history.TryUndo(CaptureSnapshot(), out PlotAxisSnapshot prev)) return false;
        ApplySnapshot(in prev);
        return true;
    }

    public bool Redo()
    {
        if (!_history.TryRedo(CaptureSnapshot(), out PlotAxisSnapshot next)) return false;
        ApplySnapshot(in next);
        return true;
    }

    public void AutoScale()
    {
        _history.PushUndo(CaptureSnapshot());
        _plot.AutoScale();
        ViewChanged?.Invoke();
    }

    public PlotHitResult HitTest(PointF pixel)
    {
        if (_lastDataRect.IsEmpty || !_lastDataRect.Contains(pixel)) return PlotHitResult.None;
        if (_plot.TryFindNearestPoint(_lastDataRect, pixel.X, pixel.Y, out NearestDataPoint best))
            return new PlotHitResult(true, best.SeriesLabel, best.X, best.Y, best.PixelX, best.PixelY, best.DistancePixels, best.Color, best.PointIndex, best.TooltipText, best.XAxisEdge, best.YAxisEdge);
        return PlotHitResult.None;
    }

    public bool OnPointerDown(PointF pixel, ChartPointerButton button, ChartKeyModifiers modifiers = ChartKeyModifiers.None)
    {
        if (_lastDataRect.IsEmpty && !_lastBounds.IsEmpty) UpdateViewport(_lastBounds);
        if (!_lastDataRect.Contains(pixel)) return false;

        _activeButton = button;
        _dragStartPx = pixel;
        _dragLastPx = pixel;

        if (button == ChartPointerButton.Left)
        {
            // Check draggable overlays from top to bottom.
            for (int i = _plot.Plottables.Count - 1; i >= 0; i--)
            {
                IPlottable p = _plot.Plottables[i];
                if (!p.IsVisible) continue;
                CoordinateSystem coords = _plot.Axes.CreateCoordinateSystem(_lastDataRect, p.XAxisEdge, p.YAxisEdge);

                if (p is AnnotationPlot { IsDraggable: true } ann && ann.HitTestPixel(coords, _lastDataRect, pixel.X, pixel.Y))
                {
                    _dragMode = DragMode.Annotation;
                    _draggingAnnotation = ann;
                    _annGrabOffsetX = ann.InDataCoordinates ? coords.GetDataX(pixel.X) - ann.X : (pixel.X - _lastDataRect.X) - ann.X;
                    _annGrabOffsetY = ann.InDataCoordinates ? coords.GetDataY(pixel.Y) - ann.Y : (pixel.Y - _lastDataRect.Y) - ann.Y;
                    return true;
                }
                if (p is AxisLinePlot { IsDraggable: true } line && line.HitTestPixel(coords, _lastDataRect, pixel.X, pixel.Y))
                {
                    _dragMode = DragMode.AxisLine;
                    _draggingLine = line;
                    return true;
                }
                if (p is AxisSpanPlot { IsDraggable: true } span && span.HitTestPixel(coords, _lastDataRect, pixel.X, pixel.Y, out int edgeMode))
                {
                    _dragMode = DragMode.AxisSpan;
                    _draggingSpan = span;
                    _draggingSpanEdge = edgeMode;
                    double cursorData = span.IsHorizontal ? coords.GetDataY(pixel.Y) : coords.GetDataX(pixel.X);
                    _spanGrabOffset = cursorData - span.Start;
                    return true;
                }
            }

            if ((modifiers & ChartKeyModifiers.Shift) != 0)
            {
                _dragMode = DragMode.BoxZoom;
                SelectionBox = new RectF(pixel.X, pixel.Y, 0f, 0f);
                return true;
            }

            _dragMode = DragMode.Pan;
            _dragStartSnapshot = CaptureSnapshot();
            return true;
        }

        if (button == ChartPointerButton.Right || button == ChartPointerButton.Middle)
        {
            _dragMode = button == ChartPointerButton.Right ? DragMode.BoxZoom : DragMode.Pan;
            if (_dragMode == DragMode.BoxZoom) SelectionBox = new RectF(pixel.X, pixel.Y, 0f, 0f);
            else _dragStartSnapshot = CaptureSnapshot();
            return true;
        }

        return false;
    }

    public bool OnPointerMove(PointF pixel)
    {
        if (_dragMode == DragMode.Annotation && _draggingAnnotation is { } ann)
        {
            CoordinateSystem coords = _plot.Axes.CreateCoordinateSystem(_lastDataRect, ann.XAxisEdge, ann.YAxisEdge);
            double nx = ann.InDataCoordinates ? coords.GetDataX(pixel.X) - _annGrabOffsetX : (pixel.X - _lastDataRect.X) - _annGrabOffsetX;
            double ny = ann.InDataCoordinates ? coords.GetDataY(pixel.Y) - _annGrabOffsetY : (pixel.Y - _lastDataRect.Y) - _annGrabOffsetY;
            ann.SetPositionFromInteraction(nx, ny);
            _plot.TouchRevision();
            ViewChanged?.Invoke();
            return true;
        }
        if (_dragMode == DragMode.AxisLine && _draggingLine is { } line)
        {
            CoordinateSystem coords = _plot.Axes.CreateCoordinateSystem(_lastDataRect, line.XAxisEdge, line.YAxisEdge);
            line.SetPositionFromInteraction(line.IsHorizontal ? coords.GetDataY(pixel.Y) : coords.GetDataX(pixel.X));
            _plot.TouchRevision();
            ViewChanged?.Invoke();
            return true;
        }
        if (_dragMode == DragMode.AxisSpan && _draggingSpan is { } span)
        {
            CoordinateSystem coords = _plot.Axes.CreateCoordinateSystem(_lastDataRect, span.XAxisEdge, span.YAxisEdge);
            double cur = span.IsHorizontal ? coords.GetDataY(pixel.Y) : coords.GetDataX(pixel.X);
            double width = span.End - span.Start;
            if (_draggingSpanEdge < 0) span.SetRangeFromInteraction(cur, span.End);
            else if (_draggingSpanEdge > 0) span.SetRangeFromInteraction(span.Start, cur);
            else span.SetRangeFromInteraction(cur - _spanGrabOffset, cur - _spanGrabOffset + width);
            _plot.TouchRevision();
            ViewChanged?.Invoke();
            return true;
        }
        if (_dragMode == DragMode.BoxZoom)
        {
            float left = MathF.Min(_dragStartPx.X, pixel.X), top = MathF.Min(_dragStartPx.Y, pixel.Y);
            SelectionBox = new RectF(left, top, MathF.Abs(pixel.X - _dragStartPx.X), MathF.Abs(pixel.Y - _dragStartPx.Y));
            ViewChanged?.Invoke();
            return true;
        }
        if (_dragMode == DragMode.Pan && !_lastDataRect.IsEmpty)
        {
            CoordinateSystem coords = _plot.Axes.CreateCoordinateSystem(_lastDataRect, AxisEdge.Bottom, AxisEdge.Left);
            double dx = coords.GetDataX(_dragLastPx.X) - coords.GetDataX(pixel.X);
            double dy = coords.GetDataY(_dragLastPx.Y) - coords.GetDataY(pixel.Y);
            _plot.Axes.Pan(dx, dy);
            _dragLastPx = pixel;
            ViewChanged?.Invoke();
            return true;
        }

        if (_lastDataRect.Contains(pixel))
        {
            if (EnableLiveCrosshair) CrosshairPixel = pixel;
            PlotHitResult hit = HitTest(pixel);
            if (hit != HoverHit) { HoverHit = hit; HoverChanged?.Invoke(hit); }
            return true;
        }
        if (CrosshairPixel.HasValue || HoverHit.HasHit)
        {
            CrosshairPixel = null;
            HoverHit = PlotHitResult.None;
        if (_lastBounds.Width > 0f && _lastBounds.Height > 0f) _lastDataRect = _plot.ComputeLayoutGeometry(_lastBounds).DataRect;
            HoverChanged?.Invoke(PlotHitResult.None);
        }
        return false;
    }

    public bool OnPointerUp(PointF pixel, ChartPointerButton button)
    {
        if (_dragMode == DragMode.None || (_activeButton != ChartPointerButton.None && button != _activeButton)) return false;

        DragMode completed = _dragMode;
        _dragMode = DragMode.None;
        _activeButton = ChartPointerButton.None;
        _draggingLine = null;
        _draggingSpan = null;
        _draggingAnnotation = null;

        if (completed == DragMode.BoxZoom && SelectionBox is { } box)
        {
            SelectionBox = null;
            if (box.Width >= 6f && box.Height >= 6f)
            {
                _history.PushUndo(CaptureSnapshot());
                _plot.Axes.ZoomToPixelBox(_lastDataRect, box);
                ViewChanged?.Invoke();
            }
            return true;
        }
        if (completed == DragMode.Pan)
        {
            PlotAxisSnapshot current = CaptureSnapshot();
            if (current != _dragStartSnapshot) _history.PushUndo(_dragStartSnapshot);
            return true;
        }
        return true;
    }

    public bool OnWheel(PointF pixel, float wheelDelta)
    {
        if (!_lastDataRect.Contains(pixel) || !float.IsFinite(wheelDelta) || MathF.Abs(wheelDelta) < 1e-4f) return false;
        _history.PushUndo(CaptureSnapshot());
        double factor = wheelDelta > 0f ? 1.15 : (1.0 / 1.15);
        CoordinateSystem coords = _plot.Axes.CreateCoordinateSystem(_lastDataRect, AxisEdge.Bottom, AxisEdge.Left);
        double? topAnchor = null;
        if (_plot.Axes.Top.IsVisible && _plot.Axes.IsTopAxisIndependent)
            topAnchor = _plot.Axes.CreateCoordinateSystem(_lastDataRect, AxisEdge.Top, AxisEdge.Left).GetDataX(pixel.X);
        _plot.Axes.Zoom(factor, factor, coords.GetDataX(pixel.X), coords.GetDataY(pixel.Y), topAnchor);
        ViewChanged?.Invoke();
        return true;
    }

    public bool OnDoubleClick(PointF pixel)
    {
        if (!_lastDataRect.Contains(pixel)) return false;
        AutoScale();
        return true;
    }
}

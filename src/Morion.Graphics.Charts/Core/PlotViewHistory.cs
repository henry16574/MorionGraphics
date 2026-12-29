namespace Morion.Graphics.Charts.Core;

/// <summary>單次圖表座標視界快照（含四向主副軸界限、獨立頂部 X 軸狀態與四軸反轉狀態）。</summary>
public readonly record struct PlotAxisSnapshot(
    AxisLimits PrimaryLimits,
    AxisLimits RightLimits,
    bool RightVisible,
    AxisLimits? TopLimits = null,
    bool TopIndependent = false,
    bool TopVisible = false,
    bool BottomInverted = false,
    bool LeftInverted = false,
    bool RightInverted = false,
    bool TopInverted = false,
    bool HasIndependentTopLimits = false)
{
    public double TopMin => TopLimits?.Left ?? PrimaryLimits.Left;
    public double TopMax => TopLimits?.Right ?? PrimaryLimits.Right;
}

/// <summary>有界容量的圖表縮放／平移歷史堆疊（支援 Undo / Redo 與拖曳取消）。</summary>
public sealed class PlotViewHistory
{
    private readonly List<PlotAxisSnapshot> _undo = [];
    private readonly List<PlotAxisSnapshot> _redo = [];
    private readonly int _capacity;

    public PlotViewHistory(int capacity = 64)
    {
        _capacity = Math.Max(4, capacity);
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    public void PushUndo(PlotAxisSnapshot snapshot)
    {
        if (_undo.Count > 0 && _undo[^1] == snapshot) { _redo.Clear(); return; }
        if (_undo.Count >= _capacity) _undo.RemoveAt(0);
        _undo.Add(snapshot);
        _redo.Clear();
    }

    public bool TryUndo(PlotAxisSnapshot current, out PlotAxisSnapshot previous)
    {
        if (_undo.Count == 0) { previous = default; return false; }
        previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        if (_redo.Count >= _capacity) _redo.RemoveAt(0);
        _redo.Add(current);
        return true;
    }

    public bool TryRedo(PlotAxisSnapshot current, out PlotAxisSnapshot next)
    {
        if (_redo.Count == 0) { next = default; return false; }
        next = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        if (_undo.Count >= _capacity) _undo.RemoveAt(0);
        _undo.Add(current);
        return true;
    }

    public bool TryCancelLatestUndo(out PlotAxisSnapshot previous)
    {
        if (_undo.Count == 0) { previous = default; return false; }
        previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}

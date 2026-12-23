namespace Morion.Graphics.Layers;

/// <summary>可撤銷與重做之圖層操作指令介面。</summary>
public interface ILayerCommand
{
    string Description { get; }
    void Execute();
    void Undo();
}

/// <summary>
/// 局部髒矩形（Dirty-Rect）點陣圖層補丁指令：僅保存修改區域前後之像素切片，
/// 大幅降低大型畫布連續筆刷與局部填色的 Undo/Redo 記憶體占用。
/// </summary>
public sealed class RasterPatchCommand : ILayerCommand
{
    private readonly LayeredDocument? _document;
    private readonly Guid _layerId;
    private readonly RasterLayer _layer;
    private readonly RectI _region;
    private readonly byte[] _beforePatch;
    private readonly byte[] _afterPatch;

    public RasterPatchCommand(RasterLayer layer, RectI region, byte[] beforePatch, byte[] afterPatch, string description = "Raster Edit")
        : this(document: null, layer, region, beforePatch, afterPatch, description)
    {
    }

    public RasterPatchCommand(LayeredDocument? document, RasterLayer layer, RectI region, byte[] beforePatch, byte[] afterPatch, string description = "Raster Edit")
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(beforePatch);
        ArgumentNullException.ThrowIfNull(afterPatch);
        _document = document;
        _layerId = layer.Id;
        _layer = layer;
        _region = region;
        _beforePatch = beforePatch;
        _afterPatch = afterPatch;
        Description = description ?? "Raster Edit";
    }

    public string Description { get; }
    public RectI Region => _region;
    public int PatchByteSize => _beforePatch.Length + _afterPatch.Length;

    /// <summary>捕獲指定區域修改前後之像素切片並回傳已執行完成之 <see cref="RasterPatchCommand"/>。</summary>
    public static RasterPatchCommand Capture(RasterLayer layer, RectI region, string description, Action<RasterLayer> editAction) =>
        Capture(document: null, layer, region, description, editAction);

    /// <summary>捕獲綁定於指定文件之圖層局部修改前後像素切片；Undo/Redo 時將優先依圖層 Id 重新解析目標圖層。</summary>
    public static RasterPatchCommand Capture(LayeredDocument? document, RasterLayer layer, RectI region, string description, Action<RasterLayer> editAction)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(editAction);
        RectI clipped = region.Intersect(new RectI(0, 0, layer.Width, layer.Height));
        byte[] before = ExtractPatch(layer, clipped);
        editAction(layer);
        byte[] after = ExtractPatch(layer, clipped);
        return new RasterPatchCommand(document, layer, clipped, before, after, description);
    }

    public void Execute() => ApplyPatch(ResolveLayer(), _region, _afterPatch);

    public void Undo() => ApplyPatch(ResolveLayer(), _region, _beforePatch);

    private RasterLayer ResolveLayer() => _document?.FindLayer(_layerId) as RasterLayer ?? _layer;

    private static byte[] ExtractPatch(RasterLayer layer, RectI rect)
    {
        if (rect.IsEmpty) return [];
        int rowBytes = rect.Width * 4;
        byte[] buf = new byte[checked(rowBytes * rect.Height)];
        for (int row = 0; row < rect.Height; row++)
        {
            Buffer.BlockCopy(
                layer.Pixels, (((rect.Top + row) * layer.Width) + rect.Left) * 4,
                buf, row * rowBytes,
                rowBytes);
        }
        return buf;
    }

    private static void ApplyPatch(RasterLayer layer, RectI rect, byte[] patch)
    {
        if (rect.IsEmpty || patch.Length == 0 || rect.Left < 0 || rect.Top < 0) return;
        int copyW = Math.Min(rect.Width, layer.Width - rect.Left);
        int copyH = Math.Min(rect.Height, layer.Height - rect.Top);
        if (copyW <= 0 || copyH <= 0) return;

        int srcRowBytes = rect.Width * 4;
        int copyRowBytes = copyW * 4;
        for (int row = 0; row < copyH; row++)
        {
            int srcOff = row * srcRowBytes;
            if (srcOff + copyRowBytes > patch.Length) break;
            int dstOff = (((rect.Top + row) * layer.Width) + rect.Left) * 4;
            if (dstOff + copyRowBytes > layer.Pixels.Length) break;
            Buffer.BlockCopy(patch, srcOff, layer.Pixels, dstOff, copyRowBytes);
        }
    }
}

/// <summary>結構變更（增刪圖層、排序、合併、壓平、裁切）之文件快照指令。</summary>
public sealed class DocumentSnapshotCommand : ILayerCommand
{
    private readonly LayeredDocument _document;
    private readonly int _beforeW, _beforeH, _afterW, _afterH;
    private readonly Color _beforeBg, _afterBg;
    private readonly List<LayerNode> _beforeNodes;
    private readonly List<LayerNode> _afterNodes;
    private readonly SelectionMask? _beforeSelection;
    private readonly SelectionMask? _afterSelection;

    private DocumentSnapshotCommand(
        LayeredDocument document,
        string description,
        int beforeW, int beforeH, Color beforeBg, List<LayerNode> beforeNodes, SelectionMask? beforeSelection,
        int afterW, int afterH, Color afterBg, List<LayerNode> afterNodes, SelectionMask? afterSelection)
    {
        _document = document;
        Description = description;
        _beforeW = beforeW;
        _beforeH = beforeH;
        _beforeBg = beforeBg;
        _beforeNodes = beforeNodes;
        _beforeSelection = beforeSelection;
        _afterW = afterW;
        _afterH = afterH;
        _afterBg = afterBg;
        _afterNodes = afterNodes;
        _afterSelection = afterSelection;
    }

    public string Description { get; }

    public static DocumentSnapshotCommand Capture(LayeredDocument document, string description, Action<LayeredDocument> action)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(action);
        int bw = document.Width, bh = document.Height;
        Color bbg = document.BackgroundColor;
        List<LayerNode> bNodes = document.CloneRootChildren();
        SelectionMask? bSel = document.Selection?.Clone();
        action(document);
        return new DocumentSnapshotCommand(
            document, description,
            bw, bh, bbg, bNodes, bSel,
            document.Width, document.Height, document.BackgroundColor, document.CloneRootChildren(), document.Selection?.Clone());
    }

    public void Execute() => _document.RestoreState(_afterW, _afterH, _afterBg, _afterNodes, _afterSelection);

    public void Undo() => _document.RestoreState(_beforeW, _beforeH, _beforeBg, _beforeNodes, _beforeSelection);
}

/// <summary>群組批次指令（將多筆連續操作合併為單一 Undo/Redo 步驟）。</summary>
public sealed class CompositeLayerCommand : ILayerCommand
{
    private readonly List<ILayerCommand> _commands;

    public CompositeLayerCommand(string description, IReadOnlyList<ILayerCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        Description = description ?? "Composite Edit";
        _commands = [.. commands];
    }

    public string Description { get; }
    public int Count => _commands.Count;

    public void Execute()
    {
        for (int i = 0; i < _commands.Count; i++) _commands[i].Execute();
    }

    public void Undo()
    {
        for (int i = _commands.Count - 1; i >= 0; i--) _commands[i].Undo();
    }
}

/// <summary>多圖層文件歷史堆疊管理器（支援 Undo/Redo、Transaction 批次合併與上限控制）。</summary>
public sealed class LayerHistory
{
    private readonly LinkedList<ILayerCommand> _undo = new();
    private readonly Stack<ILayerCommand> _redo = new();
    private string? _activeTxDescription;
    private List<ILayerCommand>? _activeTxCommands;
    private int _maxEntries = 50;

    public int MaxEntries
    {
        get => _maxEntries;
        set
        {
            _maxEntries = Math.Max(1, value);
            TrimUndo();
        }
    }

    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool IsInTransaction => _activeTxCommands is not null;

    public void Execute(ILayerCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        command.Execute();
        PushExecuted(command);
    }

    public void PushExecuted(ILayerCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_activeTxCommands is not null)
        {
            _activeTxCommands.Add(command);
            return;
        }
        _undo.AddLast(command);
        _redo.Clear();
        TrimUndo();
    }

    public bool Undo()
    {
        if (_undo.Last is null) return false;
        ILayerCommand cmd = _undo.Last.Value;
        _undo.RemoveLast();
        cmd.Undo();
        _redo.Push(cmd);
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        ILayerCommand cmd = _redo.Pop();
        cmd.Execute();
        _undo.AddLast(cmd);
        TrimUndo();
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _activeTxDescription = null;
        _activeTxCommands = null;
    }

    public void BeginTransaction(string description)
    {
        if (_activeTxCommands is not null)
            throw new InvalidOperationException("A history transaction is already active.");
        _activeTxDescription = description ?? "Transaction";
        _activeTxCommands = [];
    }

    public void CommitTransaction()
    {
        if (_activeTxCommands is null)
            throw new InvalidOperationException("No active history transaction to commit.");
        List<ILayerCommand> list = _activeTxCommands;
        string desc = _activeTxDescription ?? "Transaction";
        _activeTxCommands = null;
        _activeTxDescription = null;
        if (list.Count == 0) return;
        if (list.Count == 1) PushExecuted(list[0]);
        else PushExecuted(new CompositeLayerCommand(desc, list));
    }

    public void CancelTransaction()
    {
        if (_activeTxCommands is null) return;
        List<ILayerCommand> list = _activeTxCommands;
        _activeTxCommands = null;
        _activeTxDescription = null;
        for (int i = list.Count - 1; i >= 0; i--) list[i].Undo();
    }

    private void TrimUndo()
    {
        while (_undo.Count > _maxEntries) _undo.RemoveFirst();
    }
}

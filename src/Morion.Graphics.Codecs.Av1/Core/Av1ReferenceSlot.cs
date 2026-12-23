namespace Morion.Graphics.Codecs.Av1;

/// <summary>幀級管線參考相依通知契約（由等待中之後續影格工作實作，零閉包配置）。</summary>
internal interface IAv1FrameDependency
{
    void OnDependencyReady(bool succeeded);
}

/// <summary>
/// 8 槽位 DPB（Decoded Picture Buffer）引用計數參考影格槽位。
/// <para>
/// 支援幀級並行管線的「先佔位、後完成（Pending → Ready/Failed）」生命週期：
/// 邏輯 DPB 槽位可於解碼開始前立即建立並發布，後續影格透過 <see cref="TryRegisterDependent"/> 註冊非阻塞喚醒，
/// 並以 <see cref="Retain"/> / <see cref="Release"/> 確保 Film Grain 前重建影格與 POH 池化陣列絕不提前釋放。
/// </para>
/// </summary>
internal sealed class Av1ReferenceSlot
{
    private int _refCount = 1;
    private int _readyState; // 0 = pending, 1 = ready, -1 = failed
    private readonly Lock _depLock = new();
    private List<IAv1FrameDependency>? _dependents;
    private bool _pooledSegMap;
    private bool _pooledMvs;
    private bool _pooledRefOh;

    /// <summary>建立尚未完成解碼之 Pending 槽位（供幀級 DAG 管線使用）。</summary>
    public Av1ReferenceSlot(
        Av1SequenceHeader sequenceHeader,
        Av1FrameHeader frameHeader,
        int mvCols8,
        int mvRows8)
    {
        SequenceHeader = sequenceHeader;
        FrameHeader = frameHeader;
        FrameBuffer = null!;
        SavedRefOrderHint = [];
        MvCols8 = mvCols8;
        MvRows8 = mvRows8;
        _readyState = 0;
    }

    /// <summary>建立已完成解碼之 Ready 槽位（供循序路徑使用）。</summary>
    public Av1ReferenceSlot(
        Av1SequenceHeader sequenceHeader,
        Av1FrameHeader frameHeader,
        object frameBuffer,
        Av1CdfContext? savedCdf,
        byte[]? savedSegMap,
        Av1TemporalMv[]? savedMvs,
        int[] savedRefOrderHint,
        int mvCols8,
        int mvRows8,
        bool pooledSegMap = false,
        bool pooledMvs = false,
        bool pooledRefOh = false)
    {
        SequenceHeader = sequenceHeader;
        FrameHeader = frameHeader;
        FrameBuffer = frameBuffer;
        SavedCdf = savedCdf;
        SavedSegMap = savedSegMap;
        SavedMvs = savedMvs;
        SavedRefOrderHint = savedRefOrderHint;
        MvCols8 = mvCols8;
        MvRows8 = mvRows8;
        _pooledSegMap = pooledSegMap;
        _pooledMvs = pooledMvs;
        _pooledRefOh = pooledRefOh;
        _readyState = 1;
    }

    public Av1SequenceHeader SequenceHeader { get; }
    public Av1FrameHeader FrameHeader { get; }
    public object FrameBuffer { get; private set; }
    public Av1CdfContext? SavedCdf { get; private set; }
    public byte[]? SavedSegMap { get; private set; }
    public Av1TemporalMv[]? SavedMvs { get; private set; }
    public int[] SavedRefOrderHint { get; private set; }
    public int MvCols8 { get; }
    public int MvRows8 { get; }

    public int Width => FrameHeader.UpscaledWidth;
    public int Height => FrameHeader.FrameHeight;
    public int OrderHint => FrameHeader.OrderHint;
    public bool IsReady => Volatile.Read(ref _readyState) != 0;
    public bool Succeeded => Volatile.Read(ref _readyState) == 1;

    /// <summary>將 Pending 槽位標記為完成並喚醒所有相依之後續影格工作。</summary>
    public void Complete(
        object frameBuffer,
        Av1CdfContext? savedCdf,
        byte[]? savedSegMap,
        Av1TemporalMv[]? savedMvs,
        int[] savedRefOrderHint,
        bool pooledSegMap,
        bool pooledMvs,
        bool pooledRefOh)
    {
        List<IAv1FrameDependency>? toNotify;
        lock (_depLock)
        {
            if (_readyState != 0) return;
            FrameBuffer = frameBuffer;
            SavedCdf = savedCdf;
            SavedSegMap = savedSegMap;
            SavedMvs = savedMvs;
            SavedRefOrderHint = savedRefOrderHint;
            _pooledSegMap = pooledSegMap;
            _pooledMvs = pooledMvs;
            _pooledRefOh = pooledRefOh;
            Volatile.Write(ref _readyState, 1);
            toNotify = _dependents;
            _dependents = null;
        }

        if (toNotify is not null)
        {
            for (int i = 0; i < toNotify.Count; i++)
                toNotify[i].OnDependencyReady(succeeded: true);
        }
    }

    /// <summary>將 Pending 槽位標記為失敗並通知所有相依之後續影格工作。</summary>
    public void Fail()
    {
        List<IAv1FrameDependency>? toNotify;
        lock (_depLock)
        {
            if (_readyState != 0) return;
            Volatile.Write(ref _readyState, -1);
            toNotify = _dependents;
            _dependents = null;
        }

        if (toNotify is not null)
        {
            for (int i = 0; i < toNotify.Count; i++)
                toNotify[i].OnDependencyReady(succeeded: false);
        }
    }

    /// <summary>
    /// 嘗試註冊完整相依工作；若槽位已完成或失敗，回傳 <c>false</c> 並由 <paramref name="alreadySucceeded"/> 回報結果。
    /// </summary>
    public bool TryRegisterDependent(IAv1FrameDependency dependent, out bool alreadySucceeded)
    {
        lock (_depLock)
        {
            int state = _readyState;
            if (state != 0)
            {
                alreadySucceeded = state == 1;
                return false;
            }
            (_dependents ??= new List<IAv1FrameDependency>(4)).Add(dependent);
            alreadySucceeded = false;
            return true;
        }
    }

    public void Retain() => Interlocked.Increment(ref _refCount);

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            SavedCdf?.Dispose();
            SavedCdf = null;
            (FrameBuffer as IDisposable)?.Dispose();
            FrameBuffer = null!;
            if (_pooledSegMap && SavedSegMap is not null)
            {
                Av1PinnedPool<byte>.Return(SavedSegMap);
                SavedSegMap = null;
            }
            if (_pooledMvs && SavedMvs is not null)
            {
                Av1PinnedPool<Av1TemporalMv>.Return(SavedMvs);
                SavedMvs = null;
            }
            if (_pooledRefOh && SavedRefOrderHint.Length > 0)
            {
                Av1PinnedPool<int>.Return(SavedRefOrderHint);
                SavedRefOrderHint = [];
            }
        }
    }
}

using System.Buffers;
using System.Runtime.CompilerServices;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

/// <summary>
/// 跨幀重用之連續記憶體指令緩衝區（透過 <see cref="ArrayPool{T}"/> 租借陣列），
/// 於穩態繪圖迴圈執行 <see cref="Reset"/> 僅歸零計數器而不釋放容量，達成每幀 0 bytes Heap 配置。
/// </summary>
public sealed class CommandBuffer : IDisposable
{
    public sealed record VerticesPayload(
        VertexMode Mode,
        PointF[] Positions,
        Color[]? Colors,
        PointF[]? TexCoords,
        ushort[]? Indices);

    public sealed record PatchPayload(
        PointF[] Cubics12,
        Color[]? CornerColors4,
        PointF[]? TexCoords4);

    public sealed record AtlasPayload(
        RgbaImage Atlas,
        AtlasSprite[] Sprites,
        SamplingOptions Sampling);

    public sealed record LatticePayload(
        RgbaImage Image,
        ImageLattice Lattice,
        SamplingOptions Sampling);

    public readonly record struct RoundRectPairPayload(RoundRect Outer, RoundRect Inner);
    public readonly record struct VerticesSlice(
        VertexMode Mode,
        int PosOff,
        int PosLen,
        int ColorOff,
        int ColorLen,
        int TexOff,
        int TexLen,
        int IdxOff,
        int IdxLen);

    private DrawOp[] _ops;
    private int _opCount;
    private bool _hasFontFamilyRef;
    private bool _hasNonSimpleBatchOp;

    private GradientStop[] _stops = [];
    private int _stopCount;

    private PointF[] _points = [];
    private int _pointCount;

    private char[] _chars = [];
    private int _charCount;

    private Color[] _colors = [];
    private int _colorCount;

    private ushort[] _indices = [];
    private int _indexCount;

    private const int MaxRetainedSnapshotSlots = 256;

    private List<RgbaImage>? _images;
    private List<QrCodeMatrix>? _qrMatrices;
    private List<VectorPath>? _paths;
    private int _pathCount;
    private List<Paint>? _paints;
    private int _paintCount;
    private List<LayerPaint>? _layerPaints;
    private List<Region>? _regions;
    private List<RoundRectPairPayload>? _roundRects;
    private List<Matrix3x3>? _matrices;
    private List<SamplingOptions>? _samplings;
    private List<VerticesPayload>? _vertices;
    private List<VerticesSlice>? _vertexSlices;
    private List<PatchPayload>? _patches;
    private List<AtlasPayload>? _atlases;
    private List<LatticePayload>? _lattices;
    private List<TextBlob>? _textBlobs;
    private readonly List<StatePushEntry> _stateEntries = [];
    private readonly List<int> _saveCheckpoints = [];
    private int _nextStateToken = 1;
    private bool _disposed;

    internal enum StatePushKind : byte
    {
        Clip = 1,
        Transform = 2,
        Opacity = 3,
        Layer = 4
    }

    internal readonly record struct StatePushEntry(int Token, StatePushKind Kind);

    internal int SaveCount => _saveCheckpoints.Count + 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PushSaveCheckpoint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int before = SaveCount;
        _saveCheckpoints.Add(_stateEntries.Count);
        return before;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int RecordStatePush(StatePushKind kind)
    {
        int token = _nextStateToken++;
        _stateEntries.Add(new StatePushEntry(token, kind));
        return token;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PopStateByToken(int token, StatePushKind expectedKind)
    {
        if (_disposed || token <= 0) return;
        int last = _stateEntries.Count - 1;
        if (last >= 0 && _stateEntries[last].Token == token && _saveCheckpoints.Count == 0)
        {
            _stateEntries.RemoveAt(last);
            AddOp(new DrawOp { Kind = GetPopOpKind(expectedKind) });
            return;
        }
        PopStateByTokenSlow(token, expectedKind);
    }

    private void PopStateByTokenSlow(int token, StatePushKind expectedKind)
    {
        for (int i = _stateEntries.Count - 1; i >= 0; i--)
        {
            if (_stateEntries[i].Token == token)
            {
                _stateEntries.RemoveAt(i);
                for (int c = 0; c < _saveCheckpoints.Count; c++)
                {
                    if (_saveCheckpoints[c] > i) _saveCheckpoints[c]--;
                }
                AddOp(new DrawOp { Kind = GetPopOpKind(expectedKind) });
                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RestoreSaveCheckpoint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_saveCheckpoints.Count == 0) return;
        int target = _saveCheckpoints[^1];
        _saveCheckpoints.RemoveAt(_saveCheckpoints.Count - 1);
        while (_stateEntries.Count > target)
        {
            StatePushEntry entry = _stateEntries[^1];
            _stateEntries.RemoveAt(_stateEntries.Count - 1);
            AddOp(new DrawOp { Kind = GetPopOpKind(entry.Kind) });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RestoreToSaveCount(int saveCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int target = Math.Max(1, saveCount);
        while (SaveCount > target)
        {
            RestoreSaveCheckpoint();
        }
    }

    private static DrawOpKind GetPopOpKind(StatePushKind kind) => kind switch
    {
        StatePushKind.Clip => DrawOpKind.PopClip,
        StatePushKind.Transform => DrawOpKind.PopTransform,
        StatePushKind.Opacity => DrawOpKind.PopOpacity,
        StatePushKind.Layer => DrawOpKind.RestoreLayer,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported StatePushKind.")
    };

    public CommandBuffer(int initialOpCapacity = 128)
    {
        int opCap = Math.Max(32, initialOpCapacity);
        _ops = ArrayPool<DrawOp>.Shared.Rent(opCap);
    }

    public int OpCount => _opCount;
    internal int OpCapacity => _ops.Length;
    internal int StopCount => _stopCount;
    internal int PointCount => _pointCount;
    internal int CharCount => _charCount;
    internal bool IsUnconditionallyBatchGpuSafe => !_hasNonSimpleBatchOp;
    public ReadOnlySpan<DrawOp> Ops => _ops.AsSpan(0, _opCount);

    public ReadOnlySpan<GradientStop> GetStops(int offset, int length) =>
        length <= 0 ? [] : _stops.AsSpan(offset, length);

    public ReadOnlySpan<PointF> GetPoints(int offset, int length) =>
        length <= 0 ? [] : _points.AsSpan(offset, length);

    public ReadOnlySpan<char> GetChars(int offset, int length) =>
        length <= 0 ? [] : _chars.AsSpan(offset, length);

    public ReadOnlySpan<Color> GetColors(int offset, int length) =>
        length <= 0 ? [] : _colors.AsSpan(offset, length);

    public ReadOnlySpan<ushort> GetIndices(int offset, int length) =>
        length <= 0 ? [] : _indices.AsSpan(offset, length);

    public RgbaImage GetImage(int index) => _images![index];
    public QrCodeMatrix GetQrCode(int index) => _qrMatrices![index];
    public VectorPath GetPath(int index) => _paths![index];
    public Paint GetPaint(int index) => _paints![index];
    public LayerPaint? GetLayerPaint(int index) => index < 0 ? null : _layerPaints![index];
    public Region GetRegion(int index) => _regions![index];
    public RoundRectPairPayload GetRoundRectPair(int index) => _roundRects![index];
    public Matrix3x3 GetMatrix3x3(int index) => _matrices![index];
    public SamplingOptions GetSampling(int index) => index < 0 ? SamplingOptions.Bilinear : _samplings![index];
    public VerticesPayload GetVertices(int index) => _vertices![index];
    public VerticesSlice GetVerticesSlice(int index) => _vertexSlices![index];
    public PatchPayload GetPatch(int index) => _patches![index];
    public AtlasPayload GetAtlas(int index) => _atlases![index];
    public LatticePayload GetLattice(int index) => _lattices![index];
    public TextBlob GetTextBlob(int index) => _textBlobs![index];

    internal RgbaImage[] CopyImages() => _images is { Count: > 0 } ? [.. _images] : [];
    internal VectorPath[] CopyClonedPaths()
    {
        if (_pathCount <= 0 || _paths is null) return [];
        var arr = new VectorPath[_pathCount];
        for (int i = 0; i < arr.Length; i++) arr[i] = _paths[i].Clone();
        return arr;
    }
    internal Paint[] CopyClonedPaints()
    {
        if (_paintCount <= 0 || _paints is null) return [];
        var arr = new Paint[_paintCount];
        for (int i = 0; i < arr.Length; i++) arr[i] = _paints[i].Clone();
        return arr;
    }
    internal LayerPaint[] CopyLayerPaints() => _layerPaints is { Count: > 0 } ? [.. _layerPaints] : [];
    internal Region[] CopyClonedRegions()
    {
        if (_regions is not { Count: > 0 }) return [];
        var arr = new Region[_regions.Count];
        for (int i = 0; i < arr.Length; i++) arr[i] = new Region(_regions[i]);
        return arr;
    }
    internal RoundRectPairPayload[] CopyRoundRectPairs() => _roundRects is { Count: > 0 } ? [.. _roundRects] : [];
    internal Matrix3x3[] CopyMatrices() => _matrices is { Count: > 0 } ? [.. _matrices] : [];
    internal SamplingOptions[] CopySamplings() => _samplings is { Count: > 0 } ? [.. _samplings] : [];
    internal VerticesPayload[] CopyVertices() => _vertices is { Count: > 0 } ? [.. _vertices] : [];
    internal PatchPayload[] CopyPatches() => _patches is { Count: > 0 } ? [.. _patches] : [];
    internal AtlasPayload[] CopyAtlases() => _atlases is { Count: > 0 } ? [.. _atlases] : [];
    internal LatticePayload[] CopyLattices() => _lattices is { Count: > 0 } ? [.. _lattices] : [];
    internal TextBlob[] CopyTextBlobs() => _textBlobs is { Count: > 0 } ? [.. _textBlobs] : [];
    internal QrCodeMatrix[] CopyQrMatrices() => _qrMatrices is { Count: > 0 } ? [.. _qrMatrices] : [];
    internal VerticesSlice[] CopyVertexSlices() => _vertexSlices is { Count: > 0 } ? [.. _vertexSlices] : [];
    internal Color[] CopyColors() => _colorCount > 0 ? _colors.AsSpan(0, _colorCount).ToArray() : [];
    internal ushort[] CopyIndices() => _indexCount > 0 ? _indices.AsSpan(0, _indexCount).ToArray() : [];

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hasFontFamilyRef && _opCount > 0)
        {
            Array.Clear(_ops, 0, _opCount);
            _hasFontFamilyRef = false;
        }
        _opCount = 0;
        _hasNonSimpleBatchOp = false;
        _stopCount = 0;
        _pointCount = 0;
        _charCount = 0;
        _colorCount = 0;
        _indexCount = 0;
        _images?.Clear();
        _qrMatrices?.Clear();
        if (_paints is not null)
        {
            for (int i = 0; i < _paintCount; i++)
                _paints[i].ClearReferences();
            if (_paints.Count > MaxRetainedSnapshotSlots)
                _paints.RemoveRange(MaxRetainedSnapshotSlots, _paints.Count - MaxRetainedSnapshotSlots);
        }
        if (_paths is not null && _paths.Count > MaxRetainedSnapshotSlots)
            _paths.RemoveRange(MaxRetainedSnapshotSlots, _paths.Count - MaxRetainedSnapshotSlots);
        _pathCount = 0;
        _paintCount = 0;
        _layerPaints?.Clear();
        _regions?.Clear();
        _roundRects?.Clear();
        _matrices?.Clear();
        _samplings?.Clear();
        _vertices?.Clear();
        _vertexSlices?.Clear();
        _patches?.Clear();
        _atlases?.Clear();
        _lattices?.Clear();
        _textBlobs?.Clear();
        _stateEntries.Clear();
        _saveCheckpoints.Clear();
        _nextStateToken = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddOp(in DrawOp op)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_opCount == _ops.Length)
        {
            GrowPoolArray(ref _ops, _opCount + 1, clearOnReturn: _hasFontFamilyRef);
        }
        if (op.FontFamily is not null) _hasFontFamilyRef = true;
        if (!_hasNonSimpleBatchOp && !IsSimpleBatchGpuOp(in op))
        {
            _hasNonSimpleBatchOp = true;
        }
        _ops[_opCount++] = op;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSimpleBatchGpuOp(in DrawOp op) => op.Kind switch
    {
        DrawOpKind.Clear or
        DrawOpKind.PushTransform or
        DrawOpKind.PopTransform or
        DrawOpKind.PushOpacity or
        DrawOpKind.PopOpacity or
        DrawOpKind.FillLinearGradient or
        DrawOpKind.FillRadialGradient or
        DrawOpKind.DrawImage => true,
        DrawOpKind.FillRect or DrawOpKind.FillEllipse =>
            op.BrushKind is BrushKind.None or BrushKind.Solid,
        DrawOpKind.FillRoundRect =>
            op.BrushKind is BrushKind.None or BrushKind.Solid &&
            !(op.ShadowColor.A > 0 && (op.ScalarC > 0.1f || op.ScalarD > 0.1f)),
        DrawOpKind.StrokeRect =>
            !op.FlagA && op.StrokeCap == StrokeCap.Butt && op.StrokeJoin == StrokeJoin.Miter,
        DrawOpKind.StrokeRoundRect or DrawOpKind.StrokeEllipse =>
            !op.FlagA && op.StrokeCap == StrokeCap.Butt,
        DrawOpKind.DrawLine =>
            !op.FlagA,
        DrawOpKind.DrawPolyline =>
            !op.FlagA && op.StrokeJoin == StrokeJoin.Miter && !(op.Color.A < 255 && op.DataLength > 2),
        _ => false
    };

    public (int Offset, int Length) AppendStops(ReadOnlySpan<GradientStop> stops)
    {
        if (stops.IsEmpty) return (0, 0);
        int needed = _stopCount + stops.Length;
        if (needed > _stops.Length) GrowPoolArray(ref _stops, needed);
        int start = _stopCount;
        stops.CopyTo(_stops.AsSpan(start));
        _stopCount += stops.Length;
        return (start, stops.Length);
    }

    public (int Offset, int Length) AppendPoints(ReadOnlySpan<PointF> points)
    {
        if (points.IsEmpty) return (0, 0);
        int needed = _pointCount + points.Length;
        if (needed > _points.Length) GrowPoolArray(ref _points, needed);
        int start = _pointCount;
        points.CopyTo(_points.AsSpan(start));
        _pointCount += points.Length;
        return (start, points.Length);
    }

    public (int Offset, int Length) AppendChars(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty) return (0, 0);
        int needed = _charCount + chars.Length;
        if (needed > _chars.Length) GrowPoolArray(ref _chars, needed);
        int start = _charCount;
        chars.CopyTo(_chars.AsSpan(start));
        _charCount += chars.Length;
        return (start, chars.Length);
    }

    public (int Offset, int Length) AppendColors(ReadOnlySpan<Color> colors)
    {
        if (colors.IsEmpty) return (0, 0);
        int needed = _colorCount + colors.Length;
        if (needed > _colors.Length) GrowPoolArray(ref _colors, needed);
        int start = _colorCount;
        colors.CopyTo(_colors.AsSpan(start));
        _colorCount += colors.Length;
        return (start, colors.Length);
    }

    public (int Offset, int Length) AppendIndices(ReadOnlySpan<ushort> indices)
    {
        if (indices.IsEmpty) return (0, 0);
        int needed = _indexCount + indices.Length;
        if (needed > _indices.Length) GrowPoolArray(ref _indices, needed);
        int start = _indexCount;
        indices.CopyTo(_indices.AsSpan(start));
        _indexCount += indices.Length;
        return (start, indices.Length);
    }

    public int RegisterImage(RgbaImage image) { ArgumentNullException.ThrowIfNull(image); (_images ??= []).Add(image); return _images.Count - 1; }
    public int RegisterQrCode(QrCodeMatrix matrix) { (_qrMatrices ??= []).Add(matrix); return _qrMatrices.Count - 1; }
    public int RegisterPath(VectorPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        List<VectorPath> paths = _paths ??= [];
        int idx = _pathCount++;
        if (idx < paths.Count)
            paths[idx].CopyFrom(path);
        else
            paths.Add(path.Clone());
        return idx;
    }

    public int RegisterPaint(Paint paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        List<Paint> paints = _paints ??= [];
        int idx = _paintCount++;
        if (idx < paints.Count)
            paints[idx].CopyFrom(paint);
        else
            paints.Add(paint.Clone());
        return idx;
    }
    public int RegisterLayerPaint(LayerPaint? paint) { if (paint is null) return -1; (_layerPaints ??= []).Add(paint); return _layerPaints.Count - 1; }
    public int RegisterRegion(Region region) { ArgumentNullException.ThrowIfNull(region); (_regions ??= []).Add(new Region(region)); return _regions.Count - 1; }
    public int RegisterRoundRectPair(RoundRect outer, RoundRect inner = default) { (_roundRects ??= []).Add(new(outer, inner)); return _roundRects.Count - 1; }
    public int RegisterMatrix3x3(in Matrix3x3 m) { (_matrices ??= []).Add(m); return _matrices.Count - 1; }
    public int RegisterSampling(in SamplingOptions s) { (_samplings ??= []).Add(s); return _samplings.Count - 1; }
    public int RegisterVertices(VerticesPayload payload) { (_vertices ??= []).Add(payload); return _vertices.Count - 1; }
    public int RegisterVerticesSlice(
        VertexMode mode,
        ReadOnlySpan<PointF> positions,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<PointF> texCoords,
        ReadOnlySpan<ushort> indices)
    {
        (int pOff, int pLen) = AppendPoints(positions);
        (int cOff, int cLen) = AppendColors(colors);
        (int tOff, int tLen) = AppendPoints(texCoords);
        (int iOff, int iLen) = AppendIndices(indices);
        (_vertexSlices ??= []).Add(new VerticesSlice(mode, pOff, pLen, cOff, cLen, tOff, tLen, iOff, iLen));
        return _vertexSlices.Count - 1;
    }
    public int RegisterPatch(PatchPayload payload) { (_patches ??= []).Add(payload); return _patches.Count - 1; }
    public int RegisterAtlas(AtlasPayload payload) { (_atlases ??= []).Add(payload); return _atlases.Count - 1; }
    public int RegisterLattice(LatticePayload payload) { (_lattices ??= []).Add(payload); return _lattices.Count - 1; }
    public int RegisterTextBlob(TextBlob blob) { ArgumentNullException.ThrowIfNull(blob); (_textBlobs ??= []).Add(blob); return _textBlobs.Count - 1; }

    private static void GrowPoolArray<T>(ref T[] array, int minCapacity, bool? clearOnReturn = null)
    {
        int nextCap = array.Length == 0 ? Math.Max(64, minCapacity) : Math.Max(minCapacity, array.Length * 2);
        T[] grown = ArrayPool<T>.Shared.Rent(nextCap);
        if (array.Length > 0)
        {
            array.AsSpan().CopyTo(grown);
            ArrayPool<T>.Shared.Return(array, clearArray: clearOnReturn ?? RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }
        array = grown;
    }

    public void Dispose()
    {
        if (_disposed) return;
        bool clearOps = _hasFontFamilyRef;
        Reset();
        _paths?.Clear();
        _paints?.Clear();
        _disposed = true;
        if (_ops.Length > 0) ArrayPool<DrawOp>.Shared.Return(_ops, clearArray: clearOps);
        if (_stops.Length > 0) ArrayPool<GradientStop>.Shared.Return(_stops);
        if (_points.Length > 0) ArrayPool<PointF>.Shared.Return(_points);
        if (_chars.Length > 0) ArrayPool<char>.Shared.Return(_chars);
        if (_colors.Length > 0) ArrayPool<Color>.Shared.Return(_colors);
        if (_indices.Length > 0) ArrayPool<ushort>.Shared.Return(_indices);
        _ops = [];
        _stops = [];
        _points = [];
        _chars = [];
        _colors = [];
        _indices = [];
    }
}

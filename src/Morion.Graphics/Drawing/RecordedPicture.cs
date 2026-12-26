using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Drawing;

/// <summary>命令錄製器（對標 Skia <c>SKPictureRecorder</c>），將單幀繪製錄製為不可變重播與 BVH 空間剔除物件。</summary>
public sealed class PictureRecorder : IDisposable
{
    [ThreadStatic]
    private static CommandBuffer? t_pooledBuffer;

    private CommandBuffer? _buffer;
    private RectF _cullRect;
    private bool _disposed;

    public FrameCanvas BeginRecording(RectF cullRect)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReleaseBuffer();
        CommandBuffer? cached = t_pooledBuffer;
        if (cached is not null)
        {
            t_pooledBuffer = null;
            cached.Reset();
            _buffer = cached;
        }
        else
        {
            _buffer = new CommandBuffer(128);
        }
        _cullRect = cullRect;
        return new FrameCanvas(_buffer);
    }

    public FrameCanvas BeginRecording(float width, float height) =>
        BeginRecording(new RectF(0f, 0f, MathF.Max(1f, width), MathF.Max(1f, height)));

    public RecordedPicture EndRecording()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_buffer is null)
            throw new InvalidOperationException("BeginRecording must be called before EndRecording.");

        var picture = RecordedPicture.FromCommandBuffer(_buffer, _cullRect);
        ReleaseBuffer();
        return picture;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBuffer();
    }

    private void ReleaseBuffer()
    {
        CommandBuffer? buf = _buffer;
        if (buf is null) return;
        _buffer = null;
        if (t_pooledBuffer is null && buf.OpCapacity <= 4096)
        {
            buf.Reset();
            t_pooledBuffer = buf;
        }
        else
        {
            buf.Dispose();
        }
    }
}

/// <summary>不可變錄製繪圖指令快照（對標 Skia <c>SKPicture</c>），內建 2D BVH 空間剔除樹與完整二進位序列化。</summary>
public sealed partial class RecordedPicture : IDisposable
{
    private readonly record struct BvhNode(RectF Bounds, int Left, int Right, int StartOp, int Count)
    {
        public bool IsLeaf => Count > 0;
    }

    private sealed class SpatialIndex
    {
        public static readonly SpatialIndex Empty = new()
        {
            OpWorldBounds = [],
            OpIsDraw = [],
            BvhNodes = []
        };

        public required RectF[] OpWorldBounds { get; init; }
        public required bool[] OpIsDraw { get; init; }
        public required BvhNode[] BvhNodes { get; init; }
    }

    private DrawOp[] _ops;
    private int _opCount;
    private bool _opsPooled;
    private readonly GradientStop[] _stops;
    private readonly PointF[] _points;
    private readonly char[] _chars;
    private readonly RgbaImage[] _images;
    private readonly VectorPath[] _paths;
    private readonly Paint[] _paints;
    private readonly LayerPaint[] _layerPaints;
    private readonly Region[] _regions;
    private readonly CommandBuffer.RoundRectPairPayload[] _roundRects;
    private readonly Matrix3x3[] _matrices;
    private readonly SamplingOptions[] _samplings;
    private readonly CommandBuffer.VerticesPayload[] _vertices;
    private readonly CommandBuffer.PatchPayload[] _patches;
    private readonly CommandBuffer.AtlasPayload[] _atlases;
    private readonly CommandBuffer.LatticePayload[] _lattices;
    private readonly TextBlob[] _textBlobs;
    private readonly QrCodeMatrix[] _qrMatrices;
    private readonly CommandBuffer.VerticesSlice[] _vertexSlices;
    private readonly Color[] _colors;
    private readonly ushort[] _indices;
    private SpatialIndex? _spatialIndex;

    private RecordedPicture(
        RectF cullRect,
        DrawOp[] ops,
        GradientStop[] stops,
        PointF[] points,
        char[] chars,
        RgbaImage[] images,
        VectorPath[] paths,
        Paint[] paints,
        LayerPaint[] layerPaints,
        Region[] regions,
        CommandBuffer.RoundRectPairPayload[] roundRects,
        Matrix3x3[] matrices,
        SamplingOptions[] samplings,
        CommandBuffer.VerticesPayload[] vertices,
        CommandBuffer.PatchPayload[] patches,
        CommandBuffer.AtlasPayload[] atlases,
        CommandBuffer.LatticePayload[] lattices,
        TextBlob[] textBlobs,
        QrCodeMatrix[]? qrMatrices = null,
        CommandBuffer.VerticesSlice[]? vertexSlices = null,
        Color[]? colors = null,
        ushort[]? indices = null, int opCount = -1, bool opsPooled = false)
    {
        CullRect = cullRect;
        _ops = ops; _opCount = opCount >= 0 ? opCount : ops.Length; _opsPooled = opsPooled;
        _stops = stops;
        _points = points;
        _chars = chars;
        _images = images;
        _paths = paths;
        _paints = paints;
        _layerPaints = layerPaints;
        _regions = regions;
        _roundRects = roundRects;
        _matrices = matrices;
        _samplings = samplings;
        _vertices = vertices;
        _patches = patches;
        _atlases = atlases;
        _lattices = lattices;
        _textBlobs = textBlobs;
        _qrMatrices = qrMatrices ?? [];
        _vertexSlices = vertexSlices ?? [];
        _colors = colors ?? [];
        _indices = indices ?? [];
    }

    public RectF CullRect { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _opsPooledFlag, 1) == 0 && _opsPooled)
        {
            DrawOp[] a = _ops;
            _ops = [];
            _opCount = 0;
            _opsPooled = false;
            if (a.Length > 0)
                ArrayPool<DrawOp>.Shared.Return(a, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<DrawOp>());
        }
        else
        {
            _opCount = 0;
        }
        for (int i = 0; i < _regions.Length; i++)
        {
            _regions[i]?.Dispose();
        }
    }

    private int _opsPooledFlag;
    public int OpCount => _opCount;
    public int BvhNodeCount => GetOrBuildSpatialIndex().BvhNodes.Length;

    internal static RecordedPicture FromCommandBuffer(CommandBuffer buf, RectF cullRect)
    {
        ReadOnlySpan<DrawOp> opsSpan = buf.Ops;
        DrawOp[] ops = opsSpan.IsEmpty ? [] : opsSpan.ToArray();
        GradientStop[] stops = buf.StopCount > 0 ? buf.GetStops(0, buf.StopCount).ToArray() : [];
        PointF[] points = buf.PointCount > 0 ? buf.GetPoints(0, buf.PointCount).ToArray() : [];
        char[] chars = buf.CharCount > 0 ? buf.GetChars(0, buf.CharCount).ToArray() : [];

        return new RecordedPicture(
            cullRect,
            ops,
            stops,
            points,
            chars,
            buf.CopyImages(),
            buf.CopyClonedPaths(),
            buf.CopyClonedPaints(),
            buf.CopyLayerPaints(),
            buf.CopyClonedRegions(),
            buf.CopyRoundRectPairs(),
            buf.CopyMatrices(),
            buf.CopySamplings(),
            buf.CopyVertices(),
            buf.CopyPatches(),
            buf.CopyAtlases(),
            buf.CopyLattices(),
            buf.CopyTextBlobs(),
            buf.CopyQrMatrices(),
            buf.CopyVertexSlices(),
            buf.CopyColors(),
            buf.CopyIndices());
    }

    private SpatialIndex GetOrBuildSpatialIndex() =>
        Volatile.Read(ref _spatialIndex) ?? BuildAndCacheSpatialIndex();

    private SpatialIndex BuildAndCacheSpatialIndex()
    {
        int opCount = _opCount;
        if (opCount == 0)
        {
            return Interlocked.CompareExchange(ref _spatialIndex, SpatialIndex.Empty, null) ?? SpatialIndex.Empty;
        }

        var worldBounds = new RectF[opCount];
        var isDraw = new bool[opCount];
        Matrix3x3 curM3 = Matrix3x3.Identity;
        bool hasTransform = false;
        Stack<Matrix3x3>? mStack = null;

        for (int i = 0; i < opCount; i++)
        {
            ref readonly DrawOp op = ref _ops[i];
            if (op.Kind == DrawOpKind.PushTransform)
            {
                if (mStack is null)
                {
                    mStack = new Stack<Matrix3x3>(8);
                    mStack.Push(Matrix3x3.Identity);
                }
                curM3 = Matrix3x3.Multiply(curM3, Matrix3x3.FromTransform2D(op.Transform));
                mStack.Push(curM3);
                hasTransform = !curM3.IsIdentity;
            }
            else if (op.Kind == DrawOpKind.PushPerspectiveMatrix && (uint)op.ResourceIndex < (uint)_matrices.Length)
            {
                if (mStack is null)
                {
                    mStack = new Stack<Matrix3x3>(8);
                    mStack.Push(Matrix3x3.Identity);
                }
                curM3 = Matrix3x3.Multiply(curM3, _matrices[op.ResourceIndex]);
                mStack.Push(curM3);
                hasTransform = !curM3.IsIdentity;
            }
            else if (op.Kind == DrawOpKind.PopTransform)
            {
                if (mStack is not null && mStack.Count > 1)
                {
                    mStack.Pop();
                    curM3 = mStack.Peek();
                    hasTransform = !curM3.IsIdentity;
                }
            }
            else if (IsDrawingOp(op.Kind))
            {
                isDraw[i] = true;
                RectF local = EstimateOpBounds(in op);
                worldBounds[i] = hasTransform ? curM3.MapRect(local) : local;
            }
        }

        BvhNode[] bvhNodes = BuildBvh(worldBounds, isDraw);
        var built = new SpatialIndex
        {
            OpWorldBounds = worldBounds,
            OpIsDraw = isDraw,
            BvhNodes = bvhNodes
        };
        return Interlocked.CompareExchange(ref _spatialIndex, built, null) ?? built;
    }

    public int Playback(ref FrameCanvas canvas, RectF? cullRect = null)
    {
        if (_opCount == 0) return 0;
        SpatialIndex spatial = GetOrBuildSpatialIndex();
        RectF cull = cullRect ?? CullRect;
        bool useCull = !cull.IsEmpty && !float.IsInfinity(cull.Width);
        bool[]? visibleMask = useCull && spatial.BvhNodes.Length > 0 ? QueryVisibleDrawOps(spatial, cull) : null;
        int replayedDraws = 0;

        CommandBuffer target = canvas.UnderlyingBuffer;
        bool[] opIsDraw = spatial.OpIsDraw;
        for (int i = 0; i < _opCount; i++)
        {
            if (visibleMask is not null && opIsDraw[i] && !visibleMask[i])
                continue;

            ref readonly DrawOp src = ref _ops[i];
            if (opIsDraw[i]) replayedDraws++;
            EmitRemappedOp(in src, target);
        }
        return replayedDraws;
    }

    private void EmitRemappedOp(in DrawOp src, CommandBuffer dst)
    {
        int dataOff = src.DataOffset, dataLen = src.DataLength;
        int txtOff = src.TextOffset, txtLen = src.TextLength;
        int resIdx = src.ResourceIndex, secResIdx = src.SecondaryResourceIndex;
        int intA = src.IntParamA;

        if (src.Kind is DrawOpKind.FillLinearGradient or DrawOpKind.FillRadialGradient && dataLen > 0)
            (dataOff, dataLen) = dst.AppendStops(_stops.AsSpan(src.DataOffset, src.DataLength));
        else if (src.Kind is DrawOpKind.DrawPolyline or DrawOpKind.FillPolygon or DrawOpKind.DrawPoints && dataLen > 0)
            (dataOff, dataLen) = dst.AppendPoints(_points.AsSpan(src.DataOffset, src.DataLength));
        if (txtLen > 0)
            (txtOff, txtLen) = dst.AppendChars(_chars.AsSpan(src.TextOffset, src.TextLength));

        switch (src.Kind)
        {
            case DrawOpKind.DrawImage: resIdx = dst.RegisterImage(_images[resIdx]); break;
            case DrawOpKind.DrawImageSampling:
                resIdx = dst.RegisterImage(_images[resIdx]);
                intA = dst.RegisterSampling(_samplings[intA]);
                secResIdx = secResIdx >= 0 ? dst.RegisterPaint(_paints[secResIdx]) : -1;
                break;
            case DrawOpKind.PushClipPath: resIdx = dst.RegisterPath(_paths[resIdx]); break;
            case DrawOpKind.DrawPath:
                resIdx = dst.RegisterPath(_paths[resIdx]);
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
            case DrawOpKind.PushClipRoundRect: resIdx = dst.RegisterRoundRectPair(_roundRects[resIdx].Outer, _roundRects[resIdx].Inner); break;
            case DrawOpKind.DrawRoundRect:
            case DrawOpKind.DrawDRRect:
                resIdx = dst.RegisterRoundRectPair(_roundRects[resIdx].Outer, _roundRects[resIdx].Inner);
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
            case DrawOpKind.DrawArc:
            case DrawOpKind.DrawPoints:
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
            case DrawOpKind.PushClipRegion: resIdx = dst.RegisterRegion(_regions[resIdx]); break;
            case DrawOpKind.DrawRegion:
                resIdx = dst.RegisterRegion(_regions[resIdx]);
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
            case DrawOpKind.SaveLayer:
                resIdx = resIdx >= 0 ? dst.RegisterLayerPaint(_layerPaints[resIdx]) : -1;
                break;
            case DrawOpKind.PushPerspectiveMatrix: resIdx = dst.RegisterMatrix3x3(_matrices[resIdx]); break;
            case DrawOpKind.DrawQrCode: resIdx = dst.RegisterQrCode(_qrMatrices[resIdx]); break;
            case DrawOpKind.DrawVertices:
                if (src.FlagB)
                {
                    CommandBuffer.VerticesSlice vs = _vertexSlices[resIdx];
                    ReadOnlySpan<PointF> pSpan = vs.PosLen > 0 ? _points.AsSpan(vs.PosOff, vs.PosLen) : [];
                    ReadOnlySpan<Color> cSpan = vs.ColorLen > 0 ? _colors.AsSpan(vs.ColorOff, vs.ColorLen) : [];
                    ReadOnlySpan<PointF> tSpan = vs.TexLen > 0 ? _points.AsSpan(vs.TexOff, vs.TexLen) : [];
                    ReadOnlySpan<ushort> iSpan = vs.IdxLen > 0 ? _indices.AsSpan(vs.IdxOff, vs.IdxLen) : [];
                    resIdx = dst.RegisterVerticesSlice(vs.Mode, pSpan, cSpan, tSpan, iSpan);
                }
                else
                {
                    resIdx = dst.RegisterVertices(_vertices[resIdx]);
                }
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
            case DrawOpKind.DrawPatch:
                resIdx = dst.RegisterPatch(_patches[resIdx]);
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
            case DrawOpKind.DrawAtlas:
                resIdx = dst.RegisterAtlas(_atlases[resIdx]);
                secResIdx = secResIdx >= 0 ? dst.RegisterPaint(_paints[secResIdx]) : -1;
                break;
            case DrawOpKind.DrawImageLattice:
                resIdx = dst.RegisterLattice(_lattices[resIdx]);
                secResIdx = secResIdx >= 0 ? dst.RegisterPaint(_paints[secResIdx]) : -1;
                break;
            case DrawOpKind.DrawTextBlob:
                resIdx = dst.RegisterTextBlob(_textBlobs[resIdx]);
                secResIdx = dst.RegisterPaint(_paints[secResIdx]);
                break;
        }

        dst.AddOp(src with
        {
            DataOffset = dataOff, DataLength = dataLen,
            TextOffset = txtOff, TextLength = txtLen,
            ResourceIndex = resIdx, SecondaryResourceIndex = secResIdx,
            IntParamA = intA
        });
    }

    private bool[] QueryVisibleDrawOps(SpatialIndex spatial, RectF cull)
    {
        bool[] vis = new bool[_opCount];
        BvhNode[] bvhNodes = spatial.BvhNodes;
        bool[] opIsDraw = spatial.OpIsDraw;
        RectF[] opWorldBounds = spatial.OpWorldBounds;
        Span<int> stack = stackalloc int[64];
        int sp = 0;
        stack[sp++] = 0;
        while (sp > 0)
        {
            int nIdx = stack[--sp];
            if ((uint)nIdx >= (uint)bvhNodes.Length) continue;
            BvhNode n = bvhNodes[nIdx];
            if (n.Bounds.Intersect(cull).IsEmpty) continue;
            if (n.IsLeaf)
            {
                int end = n.StartOp + n.Count;
                for (int i = n.StartOp; i < end; i++)
                {
                    if (opIsDraw[i] && !opWorldBounds[i].Intersect(cull).IsEmpty)
                        vis[i] = true;
                }
            }
            else
            {
                if (n.Left >= 0 && sp < stack.Length) stack[sp++] = n.Left;
                if (n.Right >= 0 && sp < stack.Length) stack[sp++] = n.Right;
            }
        }
        return vis;
    }

    private static BvhNode[] BuildBvh(RectF[] bounds, bool[] isDraw)
    {
        if (bounds.Length == 0) return [];
        int estNodes = Math.Max(4, ((bounds.Length + 7) / 8) * 2);
        var nodes = new List<BvhNode>(estNodes);
        BuildBvhNode(bounds, isDraw, 0, bounds.Length - 1, nodes);
        return nodes.Count == 0 ? [] : [.. nodes];
    }

    private static int BuildBvhNode(RectF[] bounds, bool[] isDraw, int lo, int hi, List<BvhNode> nodes)
    {
        if (lo > hi) return -1;
        if (hi - lo < 8)
        {
            RectF union = RectF.Empty;
            bool hasDraw = false;
            for (int i = lo; i <= hi; i++)
            {
                if (!isDraw[i]) continue;
                union = hasDraw ? union.Union(bounds[i]) : bounds[i];
                hasDraw = true;
            }
            if (!hasDraw) return -1;
            int leafIdx = nodes.Count;
            nodes.Add(new BvhNode(union, -1, -1, lo, hi - lo + 1));
            return leafIdx;
        }

        int idx = nodes.Count;
        nodes.Add(default);
        int mid = (lo + hi) >> 1;
        int left = BuildBvhNode(bounds, isDraw, lo, mid, nodes);
        int right = BuildBvhNode(bounds, isDraw, mid + 1, hi, nodes);
        if (left < 0 && right < 0)
        {
            nodes.RemoveAt(idx);
            return -1;
        }

        RectF nodeBounds = left >= 0 && right >= 0
            ? nodes[left].Bounds.Union(nodes[right].Bounds)
            : (left >= 0 ? nodes[left].Bounds : nodes[right].Bounds);
        nodes[idx] = new BvhNode(nodeBounds, left, right, 0, 0);
        return idx;
    }

    private static bool IsDrawingOp(DrawOpKind k) => k is not (
        DrawOpKind.Clear or DrawOpKind.PushClip or DrawOpKind.PopClip or
        DrawOpKind.PushTransform or DrawOpKind.PopTransform or DrawOpKind.PushOpacity or DrawOpKind.PopOpacity or
        DrawOpKind.SaveLayer or DrawOpKind.RestoreLayer or DrawOpKind.PushClipRoundRect or DrawOpKind.PushClipPath or
        DrawOpKind.PushClipRegion or DrawOpKind.PushPerspectiveMatrix);

    private RectF EstimateOpBounds(in DrawOp op)
    {
        if (op.Kind == DrawOpKind.DrawLine)
        {
            float x0 = MathF.Min(op.Bounds.X, op.Bounds.X + op.Bounds.Width);
            float y0 = MathF.Min(op.Bounds.Y, op.Bounds.Y + op.Bounds.Height);
            float x1 = MathF.Max(op.Bounds.X, op.Bounds.X + op.Bounds.Width);
            float y1 = MathF.Max(op.Bounds.Y, op.Bounds.Y + op.Bounds.Height);
            float pad = MathF.Max(1f, op.StrokeWidth * 0.5f + 2f);
            return new RectF(x0 - pad, y0 - pad, (x1 - x0) + (pad * 2f), (y1 - y0) + (pad * 2f));
        }
        if (!op.Bounds.IsEmpty) return op.Bounds;
        if (op.Kind == DrawOpKind.DrawPath && (uint)op.ResourceIndex < (uint)_paths.Length)
            return _paths[op.ResourceIndex].ComputeTightBounds().Inflate(8f, 8f);
        if (op.Kind == DrawOpKind.DrawTextBlob && (uint)op.ResourceIndex < (uint)_textBlobs.Length)
            return _textBlobs[op.ResourceIndex].Bounds.Inflate(4f, 4f);
        if (op.Kind is DrawOpKind.DrawRoundRect or DrawOpKind.DrawDRRect && (uint)op.ResourceIndex < (uint)_roundRects.Length)
            return _roundRects[op.ResourceIndex].Outer.Rect.Inflate(8f, 8f);
        if (op.Kind is DrawOpKind.DrawPolyline or DrawOpKind.FillPolygon or DrawOpKind.DrawPoints && op.DataOffset >= 0 && op.DataLength > 0 && (long)op.DataOffset + op.DataLength <= _points.Length)
        {
            ReadOnlySpan<PointF> pts = _points.AsSpan(op.DataOffset, op.DataLength);
            float x0 = pts[0].X, y0 = pts[0].Y, x1 = x0, y1 = y0;
            foreach (PointF p in pts) { x0 = MathF.Min(x0, p.X); y0 = MathF.Min(y0, p.Y); x1 = MathF.Max(x1, p.X); y1 = MathF.Max(y1, p.Y); }
            return new RectF(x0 - 8f, y0 - 8f, x1 - x0 + 16f, y1 - y0 + 16f);
        }
        return !CullRect.IsEmpty ? CullRect : new RectF(-1e6f, -1e6f, 2e6f, 2e6f);
    }

    private static void ReplayVerbsIntoPath(VectorPath vp, PathVerb[] verbs, PointF[] pts, float[] weights)
    {
        int pi = 0, wi = 0;
        foreach (PathVerb v in verbs)
        {
            switch (v)
            {
                case PathVerb.MoveTo: vp.MoveTo(pts[pi++]); break;
                case PathVerb.LineTo: vp.LineTo(pts[pi++]); break;
                case PathVerb.QuadTo: vp.QuadTo(pts[pi++], pts[pi++]); break;
                case PathVerb.ConicTo: vp.ConicTo(pts[pi++], pts[pi++], weights[wi++]); break;
                case PathVerb.CubicTo: vp.CubicTo(pts[pi++], pts[pi++], pts[pi++]); break;
                case PathVerb.Close: vp.Close(); break;
            }
        }
    }
}

using System.Buffers;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal sealed class JxlModularChannel
{
    [ThreadStatic]
    private static JxlModularChannel?[]? t_pool;
    [ThreadStatic]
    private static int t_poolCount;

    public int W;
    public int H;
    public int HShift;
    public int VShift;
    public int[] Plane = [];
    private bool _isPooled;
    private bool _isInstancePooled;

    private JxlModularChannel() { }

    public JxlModularChannel(int w, int h, int hShift = 0, int vShift = 0, bool pooled = false)
    {
        Init(w, h, hShift, vShift, pooled, instancePooled: false);
    }

    public static JxlModularChannel RentOrCreate(int w, int h, int hShift = 0, int vShift = 0, bool pooled = false)
    {
        if (pooled && t_poolCount > 0 && t_pool is { } pool)
        {
            JxlModularChannel ch = pool[--t_poolCount]!;
            pool[t_poolCount] = null;
            ch.Init(w, h, hShift, vShift, pooled: true, instancePooled: true);
            return ch;
        }
        var created = new JxlModularChannel();
        created.Init(w, h, hShift, vShift, pooled, instancePooled: pooled);
        return created;
    }

    private void Init(int w, int h, int hShift, int vShift, bool pooled, bool instancePooled)
    {
        W = w;
        H = h;
        HShift = hShift;
        VShift = vShift;
        _isInstancePooled = instancePooled;
        int len = w * h;
        if (pooled && len > 0)
        {
            Plane = ArrayPool<int>.Shared.Rent(len);
            Array.Clear(Plane, 0, len);
            _isPooled = true;
        }
        else
        {
            Plane = len == 0 ? [] : new int[len];
            _isPooled = false;
        }
    }

    public void ReleaseIfPooled()
    {
        if (_isPooled)
        {
            ArrayPool<int>.Shared.Return(Plane);
            Plane = [];
            _isPooled = false;
        }
        if (_isInstancePooled)
        {
            _isInstancePooled = false;
            t_pool ??= new JxlModularChannel?[32];
            if (t_poolCount < t_pool.Length)
                t_pool[t_poolCount++] = this;
        }
    }

    public int Get(int x, int y) => Plane[(y * W) + x];
    public void Set(int x, int y, int v) => Plane[(y * W) + x] = v;
}

internal sealed class JxlWeightedParams
{
    public static readonly JxlWeightedParams DefaultInstance = new();

    public int P1 = 16;
    public int P2 = 10;
    public int P3a = 7;
    public int P3b = 7;
    public int P3c = 7;
    public int P3d;
    public int P3e;
    public int[] Weight = [13, 12, 12, 12];

    public static bool TryRead(ref JxlBitReader br, out JxlWeightedParams wp)
    {
        if (br.ReadBool()) // default_wp
        {
            wp = DefaultInstance;
            return !br.HasError;
        }
        wp = new JxlWeightedParams();
        wp.P1 = (int)br.ReadBits(5);
        wp.P2 = (int)br.ReadBits(5);
        wp.P3a = (int)br.ReadBits(5);
        wp.P3b = (int)br.ReadBits(5);
        wp.P3c = (int)br.ReadBits(5);
        wp.P3d = (int)br.ReadBits(5);
        wp.P3e = (int)br.ReadBits(5);
        for (int i = 0; i < 4; i++) wp.Weight[i] = (int)br.ReadBits(4);
        return !br.HasError;
    }
}

internal enum JxlTransformId : uint
{
    Rct = 0,
    Palette = 1,
    Squeeze = 2
}

internal sealed class JxlSqueezeParam
{
    public bool Horizontal;
    public bool InPlace;
    public int BeginC;
    public int NumC;
}

internal sealed class JxlModularTransform
{
    public JxlTransformId Id;
    public int BeginC;
    public int RctType;
    public int NumC;
    public int NbColors;
    public int NbDeltas;
    public int DPred;
    public JxlSqueezeParam[] Squeezes = [];

    public static bool TryRead(ref JxlBitReader br, out JxlModularTransform tr)
    {
        tr = new JxlModularTransform();
        tr.Id = (JxlTransformId)br.ReadBits(2);
        if (tr.Id == JxlTransformId.Rct)
        {
            tr.BeginC = (int)br.ReadU32(0, 3, 8, 3, 72, 10, 1096, 13);
            tr.RctType = (int)br.ReadU32(6, 0, 0, 2, 2, 4, 10, 6);
            if (tr.RctType >= 42) return false;
        }
        else if (tr.Id == JxlTransformId.Palette)
        {
            tr.BeginC = (int)br.ReadU32(0, 3, 8, 3, 72, 10, 1096, 13);
            tr.NumC = (int)br.ReadU32(1, 0, 3, 0, 4, 0, 1, 13);
            tr.NbColors = (int)br.ReadU32(0, 8, 256, 10, 1280, 12, 5376, 16);
            tr.NbDeltas = (int)br.ReadU32(0, 0, 1, 8, 257, 10, 1281, 16);
            tr.DPred = (int)br.ReadBits(4);
            if (tr.DPred >= 14) return false;
        }
        else if (tr.Id == JxlTransformId.Squeeze)
        {
            uint numSq = br.ReadU32(0, 0, 1, 4, 9, 6, 41, 8);
            tr.Squeezes = new JxlSqueezeParam[numSq];
            for (uint i = 0; i < numSq; i++)
            {
                tr.Squeezes[i] = new JxlSqueezeParam
                {
                    Horizontal = br.ReadBool(),
                    InPlace = br.ReadBool(),
                    BeginC = (int)br.ReadU32(0, 3, 8, 3, 72, 10, 1096, 13),
                    NumC = (int)br.ReadU32(1, 0, 2, 0, 3, 0, 4, 4)
                };
            }
        }
        else
        {
            return false;
        }
        return !br.HasError;
    }
}

internal readonly struct JxlPropertyDecisionNode
{
    public readonly int Property; // -1 for leaf
    public readonly int SplitVal;
    public readonly uint LeftChild;
    public readonly uint RightChild;
    public readonly int Predictor; // for leaf
    public readonly int PredictorOffset;
    public readonly int Multiplier;
    public readonly int ContextId;

    public JxlPropertyDecisionNode(
        int property, int splitVal, uint left, uint right,
        int predictor, int offset, int multiplier, int ctxId)
    {
        Property = property;
        SplitVal = splitVal;
        LeftChild = left;
        RightChild = right;
        Predictor = predictor;
        PredictorOffset = offset;
        Multiplier = multiplier;
        ContextId = ctxId;
    }

    public bool IsLeaf => Property < 0;
}

internal sealed class JxlMaTree
{
    [ThreadStatic]
    private static JxlMaTree? t_pooled;

    public JxlPropertyDecisionNode[] Nodes = [];
    public int NodeCount;
    public JxlEntropyCode Code = null!;
    public int MaxLeafContext;
    private bool _pooledNodes;
    private bool _isPooled;

    public ReadOnlySpan<JxlPropertyDecisionNode> NodesSpan => Nodes.AsSpan(0, NodeCount);

    public void ReleasePooled()
    {
        if (_isPooled) return;
        Code?.ReleasePooled();
        Code = null!;
        if (_pooledNodes)
        {
            ArrayPool<JxlPropertyDecisionNode>.Shared.Return(Nodes);
            Nodes = [];
            _pooledNodes = false;
        }
        NodeCount = 0;
        if (t_pooled is null)
        {
            _isPooled = true;
            t_pooled = this;
        }
    }

    public static bool TryDecode(ref JxlBitReader br, out JxlMaTree tree, int maxNodes = 1 << 20)
    {
        tree = Interlocked.Exchange(ref t_pooled, null) ?? new JxlMaTree();
        tree._isPooled = false;
        if (!JxlEntropyCode.TryDecode(6, ref br, out JxlEntropyCode treeCode))
        {
            tree.ReleasePooled();
            tree = null!;
            return false;
        }

        int leafCount = 0;
        JxlPropertyDecisionNode[] nodes = ArrayPool<JxlPropertyDecisionNode>.Shared.Rent(256);
        int count = 0;
        bool adoptedNodes = false;
        try
        {
            using var reader = JxlSymbolReader.Rent(treeCode, ref br);
            int toDecode = 1;
            while (toDecode > 0)
            {
                if (count >= maxNodes) { tree.ReleasePooled(); tree = null!; return false; }
                if (count == nodes.Length)
                {
                    JxlPropertyDecisionNode[] grown = ArrayPool<JxlPropertyDecisionNode>.Shared.Rent(nodes.Length * 2);
                    Array.Copy(nodes, 0, grown, 0, count);
                    ArrayPool<JxlPropertyDecisionNode>.Shared.Return(nodes);
                    nodes = grown;
                }
                toDecode--;
                int prop = (int)reader.ReadHybridUint(1, ref br);
                if (prop == 0)
                {
                    int pred = (int)reader.ReadHybridUint(2, ref br);
                    if (pred >= 14) { tree.ReleasePooled(); tree = null!; return false; }
                    int offset = JxlMath.UnpackSigned(reader.ReadHybridUint(3, ref br));
                    int mulLog = (int)reader.ReadHybridUint(4, ref br);
                    if (mulLog > 30) { tree.ReleasePooled(); tree = null!; return false; }
                    int mulBits = (int)reader.ReadHybridUint(5, ref br);
                    int mul = (mulBits + 1) << mulLog;
                    nodes[count++] = new JxlPropertyDecisionNode(-1, 0, 0, 0, pred, offset, mul, leafCount++);
                }
                else
                {
                    int splitVal = JxlMath.UnpackSigned(reader.ReadHybridUint(0, ref br));
                    uint left = (uint)(count + toDecode + 1);
                    nodes[count++] = new JxlPropertyDecisionNode(prop - 1, splitVal, left, left + 1, 0, 0, 1, 0);
                    toDecode += 2;
                }
                if (br.HasError) { tree.ReleasePooled(); tree = null!; return false; }
            }
            if (!reader.CheckFinalState()) { tree.ReleasePooled(); tree = null!; return false; }
            tree.Nodes = nodes;
            tree.NodeCount = count;
            tree._pooledNodes = true;
            adoptedNodes = true;
            tree.MaxLeafContext = leafCount;
        }
        finally
        {
            if (!adoptedNodes)
                ArrayPool<JxlPropertyDecisionNode>.Shared.Return(nodes);
            treeCode.ReleasePooled();
        }

        if (!JxlEntropyCode.TryDecode(Math.Max(1, leafCount), ref br, out tree.Code) || br.HasError)
        {
            tree.ReleasePooled();
            tree = null!;
            return false;
        }
        return true;
    }

    public JxlPropertyDecisionNode Lookup(ReadOnlySpan<int> properties)
    {
        uint pos = 0;
        while (true)
        {
            ref readonly JxlPropertyDecisionNode n = ref Nodes[pos];
            if (n.IsLeaf) return n;
            int pv = n.Property < properties.Length ? properties[n.Property] : 0;
            pos = pv > n.SplitVal ? n.LeftChild : n.RightChild;
        }
    }
}

internal struct JxlModularGroupHeader
{
    public bool UseGlobalTree;
    public JxlWeightedParams WpParams;
    public JxlModularTransform[] Transforms;

    public static bool TryRead(ref JxlBitReader br, out JxlModularGroupHeader gh)
    {
        gh = default;
        gh.UseGlobalTree = br.ReadBool();
        if (!JxlWeightedParams.TryRead(ref br, out gh.WpParams))
            return false;
        uint numTr = br.ReadU32(0, 0, 1, 0, 2, 4, 18, 8);
        if (numTr > 512) return false;
        if (numTr == 0)
        {
            gh.Transforms = [];
            return !br.HasError;
        }
        gh.Transforms = new JxlModularTransform[numTr];
        for (uint i = 0; i < numTr; i++)
        {
            if (!JxlModularTransform.TryRead(ref br, out gh.Transforms[i]))
                return false;
        }
        return !br.HasError;
    }
}

internal sealed class JxlModularImage
{
    [ThreadStatic]
    private static JxlModularImage? t_pooled;

    public int BitDepth = 8;
    public int NbMetaChannels;
    public bool IsPooled;
    public List<JxlModularChannel> Channels = new(8);
    public JxlModularTransform[] Transforms = [];
    public JxlWeightedParams WpParams = JxlWeightedParams.DefaultInstance;

    public static JxlModularImage Create(int w, int h, int bitDepth, int numChannels, bool pooled = false)
    {
        JxlModularImage img;
        if (pooled && Interlocked.Exchange(ref t_pooled, null) is { } cached)
        {
            img = cached;
            img.BitDepth = bitDepth;
            img.NbMetaChannels = 0;
            img.IsPooled = true;
            img.Channels.Clear();
            img.Transforms = [];
            img.WpParams = JxlWeightedParams.DefaultInstance;
        }
        else
        {
            img = new JxlModularImage { BitDepth = bitDepth, IsPooled = pooled };
        }
        for (int i = 0; i < numChannels; i++)
            img.Channels.Add(JxlModularChannel.RentOrCreate(w, h, 0, 0, pooled));
        return img;
    }

    public void ReleasePooledBuffers()
    {
        for (int i = 0; i < Channels.Count; i++)
            Channels[i].ReleaseIfPooled();
        if (IsPooled)
        {
            Channels.Clear();
            Transforms = [];
            WpParams = JxlWeightedParams.DefaultInstance;
            t_pooled ??= this;
        }
    }
}

/// <summary>ISO/IEC 18181-1 §H Modular decoder (MA tree, 14 predictors incl. Weighted #6, 42 RCT, Palette, Squeeze).</summary>
internal static partial class JxlModularDecoder
{
    public static bool TryDecodeStream(
        ref JxlBitReader br,
        JxlModularImage image,
        int groupId,
        JxlMaTree? globalTree,
        bool decodeGroupHeader,
        bool decodeGlobalOnly,
        int maxPixelsPerGroup = int.MaxValue)
    {
        JxlWeightedParams wp = image.WpParams;
        JxlMaTree? tree = globalTree;
        JxlMaTree? localTree = null;

        if (decodeGroupHeader)
        {
            if (!JxlModularGroupHeader.TryRead(ref br, out JxlModularGroupHeader gh))
                return false;
            wp = gh.WpParams;
            image.WpParams = wp;
            image.Transforms = gh.Transforms;
            ApplyMetaTransformsForward(image);
            if (!gh.UseGlobalTree)
            {
                if (!JxlMaTree.TryDecode(ref br, out localTree))
                    return false;
                tree = localTree;
            }
        }
        else if (tree is null)
        {
            return false;
        }

        if (tree is null) return false;
        try
        {

        int distMultiplier = 0;
        for (int i = 0; i < image.Channels.Count; i++)
        {
            JxlModularChannel ch = image.Channels[i];
            if (decodeGlobalOnly && i >= image.NbMetaChannels && (ch.W > maxPixelsPerGroup || ch.H > maxPixelsPerGroup))
                continue;
            if (ch.W > distMultiplier) distMultiplier = ch.W;
        }

        using var reader = JxlSymbolReader.Rent(tree.Code, ref br);
        int numExtraProps = Math.Min(image.Channels.Count, 8);
        Span<int> props = stackalloc int[16 + (numExtraProps * 4)];
        JxlPropertyDecisionNode[] nodes = tree.Nodes;
        bool useLz77 = tree.Code.Lz77Enabled;

        for (int c = 0; c < image.Channels.Count; c++)
        {
            JxlModularChannel ch = image.Channels[c];
            if (ch.W == 0 || ch.H == 0) continue;
            if (decodeGlobalOnly && c >= image.NbMetaChannels && (ch.W > maxPixelsPerGroup || ch.H > maxPixelsPerGroup))
                continue;

            int w = ch.W;
            int h = ch.H;
            int[] plane = ch.Plane;
            ChannelTreeProfile profile = AnalyzeChannelTree(tree.NodesSpan, c, groupId);

            if (nodes[profile.Root].IsLeaf && !profile.NeedsWp && !useLz77)
            {
                DecodeSingleLeafChannel(plane, w, h, in nodes[profile.Root], reader, ref br, distMultiplier);
                continue;
            }

            using JxlWeightedPredictor? wpState = profile.NeedsWp ? JxlWeightedPredictor.Rent(w, wp) : null;
            int[]? trueErr = profile.NeedsTrueErr ? System.Buffers.ArrayPool<int>.Shared.Rent(w * h) : null;
            try
            {
                uint usedMask = profile.UsedPropsMask;
                bool needPrev = profile.MaxPrevChannels > 0;
                bool needLeftLeft = (usedMask & (1u << 14)) != 0 || profile.NeedsWp;
                bool needTopTop = (usedMask & (1u << 13)) != 0 || profile.NeedsWp;
                bool needTopRightRight = (usedMask & (1u << 12)) != 0 || profile.NeedsWp;
                bool needTrueErrProp = (usedMask & (1u << 8)) != 0;

                props[0] = c;
                props[1] = groupId;
                for (int y = 0; y < h; y++)
                {
                    if (y > 0) wpState?.AdvanceRow();
                    int rowOff = y * w;
                    props[2] = y;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = rowOff + x;
                        int left = x > 0 ? plane[idx - 1] : (y > 0 ? plane[idx - w] : 0);
                        int top = y > 0 ? plane[idx - w] : left;
                        int topleft = (x > 0 && y > 0) ? plane[idx - w - 1] : left;
                        int topright = (x + 1 < w && y > 0) ? plane[idx - w + 1] : top;
                        int leftleft = needLeftLeft ? (x > 1 ? plane[idx - 2] : left) : left;
                        int toptop = needTopTop ? (y > 1 ? plane[idx - (2 * w)] : top) : top;
                        int toprightright = needTopRightRight ? ((x + 2 < w && y > 0) ? plane[idx - w + 2] : topright) : topright;

                        int wpPred = 0;
                        int wpMaxErr = 0;
                        if (wpState is not null)
                        {
                            wpPred = wpState.Predict(
                                x, y, left, top, topleft, topright, leftleft, toptop, toprightright,
                                out wpMaxErr);
                        }

                        if ((usedMask & (1u << 3)) != 0) props[3] = x;
                        if ((usedMask & (1u << 4)) != 0) props[4] = Math.Abs(top);
                        if ((usedMask & (1u << 5)) != 0) props[5] = Math.Abs(left);
                        if ((usedMask & (1u << 6)) != 0) props[6] = top;
                        if ((usedMask & (1u << 7)) != 0) props[7] = left;
                        if (needTrueErrProp) props[8] = trueErr is not null ? (x > 0 ? trueErr[idx - 1] : 0) : 0;
                        if ((usedMask & (1u << 9)) != 0) props[9] = left + top - topleft;
                        if ((usedMask & (1u << 10)) != 0) props[10] = left - topleft;
                        if ((usedMask & (1u << 11)) != 0) props[11] = topleft - top;
                        if ((usedMask & (1u << 12)) != 0) props[12] = top - topright;
                        if ((usedMask & (1u << 13)) != 0) props[13] = top - toptop;
                        if ((usedMask & (1u << 14)) != 0) props[14] = left - leftleft;
                        if ((usedMask & (1u << 15)) != 0) props[15] = wpMaxErr;

                        if (needPrev)
                        {
                            int pIdx = 16;
                            int remPrev = profile.MaxPrevChannels;
                            for (int pc = c - 1; pc >= 0 && remPrev > 0 && pIdx + 3 < props.Length; pc--, remPrev--)
                            {
                                JxlModularChannel prevCh = image.Channels[pc];
                                if (prevCh.W == w && prevCh.H == h)
                                {
                                    int[] pp = prevCh.Plane;
                                    int pv = pp[idx];
                                    int pLeft = x > 0 ? pp[idx - 1] : (y > 0 ? pp[idx - w] : 0);
                                    int pTop = y > 0 ? pp[idx - w] : pLeft;
                                    int pTl = (x > 0 && y > 0) ? pp[idx - w - 1] : pLeft;
                                    int pGrad = ClampGradient(pLeft + pTop - pTl, pLeft, pTop, pTl);
                                    int pDiff = pv - pGrad;
                                    props[pIdx++] = Math.Abs(pv);
                                    props[pIdx++] = pv;
                                    props[pIdx++] = Math.Abs(pDiff);
                                    props[pIdx++] = pDiff;
                                }
                                else
                                {
                                    props[pIdx++] = 0;
                                    props[pIdx++] = 0;
                                    props[pIdx++] = 0;
                                    props[pIdx++] = 0;
                                }
                            }
                        }

                        uint pos = (uint)profile.Root;
                        while (true)
                        {
                            ref readonly JxlPropertyDecisionNode node = ref nodes[pos];
                            if (node.IsLeaf)
                            {
                                int predVal = node.Predictor == 6 && wpState is not null
                                    ? wpPred
                                    : Predict(node.Predictor, left, top, topleft, topright, leftleft, toptop, toprightright);
                                uint raw = reader.ReadHybridUint(node.ContextId, ref br, distMultiplier);
                                int res = JxlMath.UnpackSigned(raw) * node.Multiplier;
                                int val = predVal + node.PredictorOffset + res;
                                plane[idx] = val;
                                wpState?.UpdateErrors(x, val);
                                if (trueErr is not null)
                                    trueErr[idx] = node.Predictor == 6 ? (val - predVal) : res;
                                break;
                            }
                            int pv = node.Property < props.Length ? props[node.Property] : 0;
                            pos = pv > node.SplitVal ? node.LeftChild : node.RightChild;
                        }
                    }
                }
            }
            finally
            {
                if (trueErr is not null) System.Buffers.ArrayPool<int>.Shared.Return(trueErr);
            }
        }

        if (!reader.CheckFinalState())
            return false;
        return !br.HasError;
        }
        finally
        {
            localTree?.ReleasePooled();
        }
    }

    private static int Predict(int pred, int w, int n, int nw, int ne, int ww, int nn, int nee)
    {
        return pred switch
        {
            0 => 0,
            1 => w,
            2 => n,
            3 => (w + n) >> 1,
            4 => Math.Abs(n - nw) < Math.Abs(w - nw) ? w : n,
            5 => ClampGradient(w + n - nw, w, n, nw),
            7 => ne,
            8 => nw,
            9 => ww,
            10 => (w + nw) >> 1,
            11 => (n + nw) >> 1,
            12 => (n + ne) >> 1,
            13 => (6 * n - 2 * nn + 7 * w + ww + nee + 3 * ne + 8) >> 4,
            _ => w
        };
    }

    private static int ClampGradient(int grad, int a, int b, int c)
    {
        int m = Math.Min(a, b);
        int M = Math.Max(a, b);
        int outVal = grad;
        if (c >= M && outVal < m) return m;
        if (c <= m && outVal > M) return M;
        return JxlMath.Clamp(outVal, m, M);
    }

    /// <summary>Updates channel list/dimensions to match forward metadata transforms before decoding.</summary>
    public static void ApplyMetaTransformsForward(JxlModularImage image)
    {
        bool pooled = image.IsPooled;
        for (int i = 0; i < image.Transforms.Length; i++)
        {
            JxlModularTransform tr = image.Transforms[i];
            if (tr.Id == JxlTransformId.Palette)
            {
                int w = tr.NbColors + tr.NbDeltas;
                int h = tr.NumC;
                var palCh = JxlModularChannel.RentOrCreate(w, h, -1, -1, pooled);
                for (int c = 1; c < tr.NumC && tr.BeginC + 1 < image.Channels.Count; c++)
                {
                    image.Channels[tr.BeginC + 1].ReleaseIfPooled();
                    image.Channels.RemoveAt(tr.BeginC + 1);
                }
                image.Channels.Insert(0, palCh);
                image.NbMetaChannels++;
            }
            else if (tr.Id == JxlTransformId.Squeeze)
            {
                if (tr.Squeezes.Length == 0)
                    tr.Squeezes = BuildDefaultSqueezes(image);
                ApplySqueezeMetaForward(image, tr.Squeezes);
            }
        }
    }

    private static void ApplySqueezeMetaForward(JxlModularImage image, JxlSqueezeParam[] squeezes)
    {
        bool pooled = image.IsPooled;
        if (squeezes.Length == 0)
            squeezes = BuildDefaultSqueezes(image);

        for (int i = 0; i < squeezes.Length; i++)
        {
            JxlSqueezeParam sq = squeezes[i];
            int begin = sq.BeginC;
            int end = Math.Min(image.Channels.Count, begin + sq.NumC);
            int offset = sq.InPlace ? end : image.Channels.Count;
            for (int c = begin; c < end; c++)
            {
                JxlModularChannel ch = image.Channels[c];
                int w = ch.W, h = ch.H, hs = ch.HShift, vs = ch.VShift;
                ch.ReleaseIfPooled();
                if (sq.Horizontal)
                {
                    int w1 = (w + 1) >> 1;
                    int w2 = w - w1;
                    image.Channels[c] = JxlModularChannel.RentOrCreate(w1, h, hs + 1, vs, pooled);
                    image.Channels.Insert(offset++, JxlModularChannel.RentOrCreate(w2, h, hs + 1, vs, pooled));
                }
                else
                {
                    int h1 = (h + 1) >> 1;
                    int h2 = h - h1;
                    image.Channels[c] = JxlModularChannel.RentOrCreate(w, h1, hs, vs + 1, pooled);
                    image.Channels.Insert(offset++, JxlModularChannel.RentOrCreate(w, h2, hs, vs + 1, pooled));
                }
            }
        }
    }

    private static JxlSqueezeParam[] BuildDefaultSqueezes(JxlModularImage image)
    {
        var list = new List<JxlSqueezeParam>();
        int first = image.NbMetaChannels;
        if (first >= image.Channels.Count) return [];
        int w = image.Channels[first].W;
        int h = image.Channels[first].H;
        int nc = image.Channels.Count - first;

        // ISO/IEC 18181-1 §H.6.3 default squeeze: 4:2:0 chroma subsampling then pyramid down to <= 8x8.
        if (nc > 2 && w > 8 && h > 8)
        {
            list.Add(new JxlSqueezeParam { Horizontal = true, InPlace = false, BeginC = first + 1, NumC = 2 });
            list.Add(new JxlSqueezeParam { Horizontal = false, InPlace = false, BeginC = first + 1, NumC = 2 });
        }

        while (w > 8 || h > 8)
        {
            if (w >= h && w > 8)
            {
                list.Add(new JxlSqueezeParam { Horizontal = true, InPlace = true, BeginC = first, NumC = nc });
                w = (w + 1) >> 1;
            }
            else if (h > 8)
            {
                list.Add(new JxlSqueezeParam { Horizontal = false, InPlace = true, BeginC = first, NumC = nc });
                h = (h + 1) >> 1;
            }
        }
        return [.. list];
    }

    /// <summary>Applies all inverse transforms (RCT, Palette, Squeeze) in reverse order.</summary>
    public static void ApplyInverseTransforms(JxlModularImage image)
    {
        for (int i = image.Transforms.Length - 1; i >= 0; i--)
        {
            JxlModularTransform tr = image.Transforms[i];
            switch (tr.Id)
            {
                case JxlTransformId.Rct:
                    ApplyInverseRct(image, tr.BeginC, tr.RctType);
                    break;
                case JxlTransformId.Palette:
                    ApplyInversePalette(image, tr);
                    break;
                case JxlTransformId.Squeeze:
                    ApplyInverseSqueeze(image, tr.Squeezes);
                    break;
            }
        }
    }

    /// <summary>ISO/IEC 18181-1 §H.6.2 exact 42 reversible colour transforms (permutation = type/7, op = type%7).</summary>
    public static void ApplyInverseRct(JxlModularImage image, int beginC, int rctType)
    {
        if (beginC + 2 >= image.Channels.Count || rctType == 0) return;
        JxlModularChannel c0Ch = image.Channels[beginC];
        JxlModularChannel c1Ch = image.Channels[beginC + 1];
        JxlModularChannel c2Ch = image.Channels[beginC + 2];
        int n = Math.Min(c0Ch.Plane.Length, Math.Min(c1Ch.Plane.Length, c2Ch.Plane.Length));

        int perm = rctType / 7;
        int op = rctType % 7;

        if (TryApplyInverseRctSimd(c0Ch.Plane, c1Ch.Plane, c2Ch.Plane, n, perm, op))
            return;

        for (int i = 0; i < n; i++)
        {
            int a = c0Ch.Plane[i];
            int b = c1Ch.Plane[i];
            int c = c2Ch.Plane[i];

            int v0, v1, v2;
            switch (op)
            {
                case 0: // First, Second, Third
                    v0 = a; v1 = b; v2 = c;
                    break;
                case 1: // First, Second, Third - First
                    v0 = a; v1 = b; v2 = c + a;
                    break;
                case 2: // First, Second - First, Third
                    v0 = a; v1 = b + a; v2 = c;
                    break;
                case 3: // First, Second - First, Third - First (SubtractGreen)
                    v0 = a; v1 = b + a; v2 = c + a;
                    break;
                case 4: // First, Second - (First + Third) / 2, Third
                    v0 = a; v2 = c; v1 = b + ((a + c) >> 1);
                    break;
                case 5: // First, Second - First - (Third - First) / 2, Third - First
                    v0 = a; v2 = c + a; v1 = b + a + (c >> 1);
                    break;
                default: // 6: YCoCg
                {
                    int tmp = a - (c >> 1);
                    v1 = c + tmp;
                    v2 = tmp - (b >> 1);
                    v0 = v2 + b;
                    break;
                }
            }

            // ISO/IEC 18181-1 §H.6.2 channel permutation (0=RGB, 1=GBR, 2=BRG, 3=RBG, 4=GRB, 5=BGR)
            switch (perm)
            {
                case 0: c0Ch.Plane[i] = v0; c1Ch.Plane[i] = v1; c2Ch.Plane[i] = v2; break;
                case 1: c1Ch.Plane[i] = v0; c2Ch.Plane[i] = v1; c0Ch.Plane[i] = v2; break;
                case 2: c2Ch.Plane[i] = v0; c0Ch.Plane[i] = v1; c1Ch.Plane[i] = v2; break;
                case 3: c0Ch.Plane[i] = v0; c2Ch.Plane[i] = v1; c1Ch.Plane[i] = v2; break;
                case 4: c1Ch.Plane[i] = v0; c0Ch.Plane[i] = v1; c2Ch.Plane[i] = v2; break;
                default: c2Ch.Plane[i] = v0; c1Ch.Plane[i] = v1; c0Ch.Plane[i] = v2; break;
            }
        }
    }

    private static void ApplyInversePalette(JxlModularImage image, JxlModularTransform tr)
    {
        if (image.Channels.Count == 0 || image.NbMetaChannels <= 0) return;
        JxlModularChannel palette = image.Channels[0];
        image.Channels.RemoveAt(0);
        image.NbMetaChannels--;

        if (tr.BeginC >= image.Channels.Count) { palette.ReleaseIfPooled(); return; }
        JxlModularChannel indexCh = image.Channels[tr.BeginC];
        int w = indexCh.W, h = indexCh.H;

        var outChannels = new JxlModularChannel[tr.NumC];
        for (int c = 0; c < tr.NumC; c++)
            outChannels[c] = JxlModularChannel.RentOrCreate(w, h, indexCh.HShift, indexCh.VShift, image.IsPooled);

        int maxPalIdx = palette.W - 1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int pi = indexCh.Get(x, y);
                int deltaOffset = tr.NbDeltas;
                if (pi >= deltaOffset)
                {
                    int entry = JxlMath.Clamp(pi - deltaOffset, 0, maxPalIdx);
                    for (int c = 0; c < tr.NumC; c++)
                    {
                        int pv = c < palette.H ? palette.Get(entry, c) : 0;
                        outChannels[c].Set(x, y, pv);
                    }
                }
                else
                {
                    // Delta palette entry (pi in [0..nbDeltas-1]) + neighbor prediction
                    int entry = JxlMath.Clamp(pi, 0, maxPalIdx);
                    for (int c = 0; c < tr.NumC; c++)
                    {
                        int delta = c < palette.H ? palette.Get(entry, c) : 0;
                        int left = x > 0 ? outChannels[c].Get(x - 1, y) : 0;
                        int top = y > 0 ? outChannels[c].Get(x, y - 1) : left;
                        int tl = (x > 0 && y > 0) ? outChannels[c].Get(x - 1, y - 1) : left;
                        int trp = (x + 1 < w && y > 0) ? outChannels[c].Get(x + 1, y - 1) : top;
                        int pred = Predict(tr.DPred, left, top, tl, trp, left, top, trp);
                        outChannels[c].Set(x, y, pred + delta);
                    }
                }
            }
        }

        palette.ReleaseIfPooled();
        indexCh.ReleaseIfPooled();
        image.Channels[tr.BeginC] = outChannels[0];
        for (int c = 1; c < tr.NumC; c++)
            image.Channels.Insert(tr.BeginC + c, outChannels[c]);
    }

    private static void ApplyInverseSqueeze(JxlModularImage image, JxlSqueezeParam[] squeezes)
    {
        bool pooled = image.IsPooled;
        for (int i = squeezes.Length - 1; i >= 0; i--)
        {
            JxlSqueezeParam sq = squeezes[i];
            int begin = sq.BeginC;
            int end = begin + sq.NumC;
            if (end > image.Channels.Count) continue;
            int resStart = sq.InPlace ? end : image.Channels.Count - sq.NumC;
            for (int k = 0; k < sq.NumC; k++)
            {
                int c = begin + k;
                int rc = resStart + k;
                if (rc >= image.Channels.Count) continue;
                JxlModularChannel avg = image.Channels[c];
                JxlModularChannel res = image.Channels[rc];
                image.Channels[c] = sq.Horizontal ? UnsqueezeHorizontal(avg, res, pooled) : UnsqueezeVertical(avg, res, pooled);
                avg.ReleaseIfPooled();
                res.ReleaseIfPooled();
            }
            image.Channels.RemoveRange(resStart, Math.Min(sq.NumC, image.Channels.Count - resStart));
        }
    }

    private static JxlModularChannel UnsqueezeHorizontal(JxlModularChannel avg, JxlModularChannel res, bool pooled)
    {
        int w = avg.W + res.W;
        int h = avg.H;
        var dst = JxlModularChannel.RentOrCreate(w, h, Math.Max(0, avg.HShift - 1), avg.VShift, pooled);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < res.W; x++)
            {
                int a = avg.Get(x, y);
                int d = res.Get(x, y);
                int prev = x > 0 ? dst.Get((2 * x) - 1, y) : a;
                int next = x + 1 < avg.W ? avg.Get(x + 1, y) : a;
                int t = SqueezeTendency(prev, a, next);
                int diff = d + t;
                int first = (diff + (a << 1) + (diff & 1)) >> 1;
                int second = first - diff;
                dst.Set(2 * x, y, first);
                dst.Set((2 * x) + 1, y, second);
            }
            if (avg.W > res.W)
                dst.Set(w - 1, y, avg.Get(avg.W - 1, y));
        }
        return dst;
    }

    private static JxlModularChannel UnsqueezeVertical(JxlModularChannel avg, JxlModularChannel res, bool pooled)
    {
        int w = avg.W;
        int h = avg.H + res.H;
        var dst = JxlModularChannel.RentOrCreate(w, h, avg.HShift, Math.Max(0, avg.VShift - 1), pooled);
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < res.H; y++)
            {
                int a = avg.Get(x, y);
                int d = res.Get(x, y);
                int prev = y > 0 ? dst.Get(x, (2 * y) - 1) : a;
                int next = y + 1 < avg.H ? avg.Get(x, y + 1) : a;
                int t = SqueezeTendency(prev, a, next);
                int diff = d + t;
                int first = (diff + (a << 1) + (diff & 1)) >> 1;
                int second = first - diff;
                dst.Set(x, 2 * y, first);
                dst.Set(x, (2 * y) + 1, second);
            }
            if (avg.H > res.H)
                dst.Set(x, h - 1, avg.Get(x, avg.H - 1));
        }
        return dst;
    }

    /// <summary>ISO/IEC 18181-1 §H.6.3 Smooth tendency function.</summary>
    private static int SqueezeTendency(int b, int a, int n)
    {
        if (b >= a && a >= n)
        {
            long diff = ((4L * b) - (3L * n) - a + 6) / 12;
            if (diff - (diff & 1) > 2L * (b - a)) diff = (2L * (b - a)) + 1;
            if (diff + (diff & 1) > 2L * (a - n)) diff = 2L * (a - n);
            return (int)diff;
        }
        if (b <= a && a <= n)
        {
            long diff = ((4L * b) - (3L * n) - a - 6) / 12;
            if (diff + (diff & 1) < 2L * (b - a)) diff = (2L * (b - a)) - 1;
            if (diff - (diff & 1) < 2L * (a - n)) diff = 2L * (a - n);
            return (int)diff;
        }
        return 0;
    }
}

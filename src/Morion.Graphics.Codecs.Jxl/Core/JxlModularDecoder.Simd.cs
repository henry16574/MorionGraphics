using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal static partial class JxlModularDecoder
{
    private readonly record struct ChannelTreeProfile(
        int Root,
        uint UsedPropsMask,
        bool NeedsWp,
        bool NeedsTrueErr,
        int MaxPrevChannels);

    /// <summary>
    /// 針對單一通道與群組剪枝 MA-tree（常數折疊 property 0/1），並回傳可達節點實際使用的屬性遮罩。
    /// </summary>
    private static ChannelTreeProfile AnalyzeChannelTree(ReadOnlySpan<JxlPropertyDecisionNode> nodes, int channel, int groupId)
    {
        if (nodes.IsEmpty) return new(0, 0u, false, false, 0);

        int root = 0;
        int safety = 0;
        while (safety++ < nodes.Length)
        {
            ref readonly JxlPropertyDecisionNode n = ref nodes[root];
            if (n.IsLeaf) break;
            if (n.Property == 0) root = (int)(channel > n.SplitVal ? n.LeftChild : n.RightChild);
            else if (n.Property == 1) root = (int)(groupId > n.SplitVal ? n.LeftChild : n.RightChild);
            else break;
        }

        if (nodes[root].IsLeaf)
        {
            bool leafWp = nodes[root].Predictor == 6;
            return new(root, 0u, leafWp, false, 0);
        }

        uint mask = 0u;
        bool needsWp = false;
        bool needsTrueErr = false;
        int maxPrevCh = 0;

        int stackCap = Math.Min(nodes.Length, 256);
        int[]? rented = null;
        Span<int> stack = nodes.Length <= 256
            ? stackalloc int[256]
            : (rented = System.Buffers.ArrayPool<int>.Shared.Rent(nodes.Length));
        try
        {
            int sp = 0;
            stack[sp++] = root;
            while (sp > 0)
            {
                int idx = stack[--sp];
                ref readonly JxlPropertyDecisionNode n = ref nodes[idx];
                if (n.IsLeaf)
                {
                    if (n.Predictor == 6) needsWp = true;
                    continue;
                }
                int p = n.Property;
                if ((uint)p < 32u) mask |= 1u << p;
                if (p == 15) needsWp = true;
                else if (p == 8) needsTrueErr = true;
                else if (p >= 16)
                {
                    int neededPrev = ((p - 16) >> 2) + 1;
                    if (neededPrev > maxPrevCh) maxPrevCh = neededPrev;
                }
                if (sp + 2 <= stack.Length)
                {
                    stack[sp++] = (int)n.LeftChild;
                    stack[sp++] = (int)n.RightChild;
                }
                else
                {
                    // Rare ultra-deep tree: conservatively enable everything.
                    return new(root, uint.MaxValue, true, true, 8);
                }
            }
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<int>.Shared.Return(rented);
        }

        return new(root, mask, needsWp, needsTrueErr, maxPrevCh);
    }

    /// <summary>單葉子無 LZ77／無 WP 快速通道解碼（省略屬性組裝與 MA-tree 走訪）。</summary>
    private static void DecodeSingleLeafChannel(
        int[] plane, int w, int h,
        in JxlPropertyDecisionNode leaf,
        JxlSymbolReader reader, ref JxlBitReader br, int distMultiplier)
    {
        int ctx = leaf.ContextId;
        int offset = leaf.PredictorOffset;
        int mul = leaf.Multiplier;
        int predId = leaf.Predictor;
        ref int pRef = ref MemoryMarshal.GetArrayDataReference(plane);

        for (int y = 0; y < h; y++)
        {
            int rowOff = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = rowOff + x;
                int left = x > 0 ? Unsafe.Add(ref pRef, idx - 1) : (y > 0 ? Unsafe.Add(ref pRef, idx - w) : 0);
                int top = y > 0 ? Unsafe.Add(ref pRef, idx - w) : left;
                int predVal = predId switch
                {
                    0 => 0,
                    1 => left,
                    2 => top,
                    5 => ClampGradient(left + top - ((x > 0 && y > 0) ? Unsafe.Add(ref pRef, idx - w - 1) : left), left, top, (x > 0 && y > 0) ? Unsafe.Add(ref pRef, idx - w - 1) : left),
                    _ => Predict(
                        predId, left, top,
                        (x > 0 && y > 0) ? Unsafe.Add(ref pRef, idx - w - 1) : left,
                        (x + 1 < w && y > 0) ? Unsafe.Add(ref pRef, idx - w + 1) : top,
                        x > 1 ? Unsafe.Add(ref pRef, idx - 2) : left,
                        y > 1 ? Unsafe.Add(ref pRef, idx - (2 * w)) : top,
                        (x + 2 < w && y > 0) ? Unsafe.Add(ref pRef, idx - w + 2) : ((x + 1 < w && y > 0) ? Unsafe.Add(ref pRef, idx - w + 1) : top))
                };
                uint raw = reader.ReadHybridUint(ctx, ref br, distMultiplier);
                Unsafe.Add(ref pRef, idx) = predVal + offset + (JxlMath.UnpackSigned(raw) * mul);
            }
        }
    }

    /// <summary>向量化逆 RCT（支援最常見之 SubtractGreen <c>op==3</c> 與 YCoCg <c>op==6</c> 全 6 種通道排列）。</summary>
    internal static bool TryApplyInverseRctSimd(int[] p0, int[] p1, int[] p2, int n, int perm, int op)
    {
        if (op is not (3 or 6) || p0.Length < n || p1.Length < n || p2.Length < n) return false;
        if (Avx2.IsSupported)
        {
            if (n < 8) return false;
            ref int r0 = ref MemoryMarshal.GetArrayDataReference(p0);
            ref int r1 = ref MemoryMarshal.GetArrayDataReference(p1);
            ref int r2 = ref MemoryMarshal.GetArrayDataReference(p2);
            int i = 0;
            for (; i + 8 <= n; i += 8)
            {
                nuint off = (nuint)i;
                Vector256<int> a = Vector256.LoadUnsafe(ref r0, off);
                Vector256<int> b = Vector256.LoadUnsafe(ref r1, off);
                Vector256<int> c = Vector256.LoadUnsafe(ref r2, off);
                Vector256<int> v0, v1, v2;
                if (op == 3)
                {
                    v0 = a;
                    v1 = Avx2.Add(b, a);
                    v2 = Avx2.Add(c, a);
                }
                else
                {
                    Vector256<int> tmp = Avx2.Subtract(a, Avx2.ShiftRightArithmetic(c, 1));
                    v1 = Avx2.Add(c, tmp);
                    v2 = Avx2.Subtract(tmp, Avx2.ShiftRightArithmetic(b, 1));
                    v0 = Avx2.Add(v2, b);
                }
                StorePermuted256(perm, ref r0, ref r1, ref r2, off, v0, v1, v2);
            }
            return i > 0 && FinishRctTail(p0, p1, p2, i, n, perm, op);
        }

        if (Vector128.IsHardwareAccelerated && n >= 4)
        {
            int i = ApplyInverseRctVector128(p0, p1, p2, n, perm, op);
            return i > 0 && FinishRctTail(p0, p1, p2, i, n, perm, op);
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int ApplyInverseRctVector128(int[] p0, int[] p1, int[] p2, int n, int perm, int op)
    {
        ref int r0 = ref MemoryMarshal.GetArrayDataReference(p0);
        ref int r1 = ref MemoryMarshal.GetArrayDataReference(p1);
        ref int r2 = ref MemoryMarshal.GetArrayDataReference(p2);
        int i = 0;
        for (; i + 4 <= n; i += 4)
        {
            nuint off = (nuint)i;
            Vector128<int> a = Vector128.LoadUnsafe(ref r0, off);
            Vector128<int> b = Vector128.LoadUnsafe(ref r1, off);
            Vector128<int> c = Vector128.LoadUnsafe(ref r2, off);
            Vector128<int> v0, v1, v2;
            if (op == 3)
            {
                v0 = a;
                v1 = b + a;
                v2 = c + a;
            }
            else
            {
                Vector128<int> tmp = a - (c >> 1);
                v1 = c + tmp;
                v2 = tmp - (b >> 1);
                v0 = v2 + b;
            }
            StorePermuted128(perm, ref r0, ref r1, ref r2, off, v0, v1, v2);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePermuted256(int perm, ref int r0, ref int r1, ref int r2, nuint off, Vector256<int> v0, Vector256<int> v1, Vector256<int> v2)
    {
        switch (perm)
        {
            case 0: v0.StoreUnsafe(ref r0, off); v1.StoreUnsafe(ref r1, off); v2.StoreUnsafe(ref r2, off); break;
            case 1: v0.StoreUnsafe(ref r1, off); v1.StoreUnsafe(ref r2, off); v2.StoreUnsafe(ref r0, off); break;
            case 2: v0.StoreUnsafe(ref r2, off); v1.StoreUnsafe(ref r0, off); v2.StoreUnsafe(ref r1, off); break;
            case 3: v0.StoreUnsafe(ref r0, off); v1.StoreUnsafe(ref r2, off); v2.StoreUnsafe(ref r1, off); break;
            case 4: v0.StoreUnsafe(ref r1, off); v1.StoreUnsafe(ref r0, off); v2.StoreUnsafe(ref r2, off); break;
            default: v0.StoreUnsafe(ref r2, off); v1.StoreUnsafe(ref r1, off); v2.StoreUnsafe(ref r0, off); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePermuted128(int perm, ref int r0, ref int r1, ref int r2, nuint off, Vector128<int> v0, Vector128<int> v1, Vector128<int> v2)
    {
        switch (perm)
        {
            case 0: v0.StoreUnsafe(ref r0, off); v1.StoreUnsafe(ref r1, off); v2.StoreUnsafe(ref r2, off); break;
            case 1: v0.StoreUnsafe(ref r1, off); v1.StoreUnsafe(ref r2, off); v2.StoreUnsafe(ref r0, off); break;
            case 2: v0.StoreUnsafe(ref r2, off); v1.StoreUnsafe(ref r0, off); v2.StoreUnsafe(ref r1, off); break;
            case 3: v0.StoreUnsafe(ref r0, off); v1.StoreUnsafe(ref r2, off); v2.StoreUnsafe(ref r1, off); break;
            case 4: v0.StoreUnsafe(ref r1, off); v1.StoreUnsafe(ref r0, off); v2.StoreUnsafe(ref r2, off); break;
            default: v0.StoreUnsafe(ref r2, off); v1.StoreUnsafe(ref r1, off); v2.StoreUnsafe(ref r0, off); break;
        }
    }

    private static bool FinishRctTail(int[] p0, int[] p1, int[] p2, int start, int n, int perm, int op)
    {
        for (int i = start; i < n; i++)
        {
            int a = p0[i], b = p1[i], c = p2[i];
            int v0, v1, v2;
            if (op == 3) { v0 = a; v1 = b + a; v2 = c + a; }
            else { int tmp = a - (c >> 1); v1 = c + tmp; v2 = tmp - (b >> 1); v0 = v2 + b; }
            switch (perm)
            {
                case 0: p0[i] = v0; p1[i] = v1; p2[i] = v2; break;
                case 1: p1[i] = v0; p2[i] = v1; p0[i] = v2; break;
                case 2: p2[i] = v0; p0[i] = v1; p1[i] = v2; break;
                case 3: p0[i] = v0; p2[i] = v1; p1[i] = v2; break;
                case 4: p1[i] = v0; p0[i] = v1; p2[i] = v2; break;
                default: p2[i] = v0; p1[i] = v1; p0[i] = v2; break;
            }
        }
        return true;
    }
}

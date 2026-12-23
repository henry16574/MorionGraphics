// Ported from dav1d 1.4.1 src/intra_edge.c & src/intra_edge.h (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
namespace Morion.Graphics.Codecs.Av1;

/// <summary>AV1 區塊邊界可用性旗標（對標 <c>dav1d/src/intra_edge.h</c>）。</summary>
[Flags]
internal enum Av1EdgeFlags : byte
{
    None = 0,
    I444TopHasRight = 1 << 0,
    I422TopHasRight = 1 << 1,
    I420TopHasRight = 1 << 2,
    I444LeftHasBottom = 1 << 3,
    I422LeftHasBottom = 1 << 4,
    I420LeftHasBottom = 1 << 5,
    AllTopHasRight = I444TopHasRight | I422TopHasRight | I420TopHasRight,
    AllLeftHasBottom = I444LeftHasBottom | I422LeftHasBottom | I420LeftHasBottom,
    AllTrAndBl = AllTopHasRight | AllLeftHasBottom
}

/// <summary>AV1 超級區塊遞迴分割之邊界可用性樹節點（對標 <c>dav1d_intra_edge_tree</c>）。</summary>
internal sealed class Av1EdgeNode
{
    public Av1EdgeFlags O;
    public Av1EdgeFlags H0;
    public Av1EdgeFlags H1;
    public Av1EdgeFlags V0;
    public Av1EdgeFlags V1;
    public Av1EdgeFlags H4;
    public Av1EdgeFlags V4;
    public Av1EdgeFlags Split0;
    public Av1EdgeFlags Split1;
    public Av1EdgeFlags Split2;
    public Av1EdgeNode[]? Children;
}

internal static class Av1IntraEdgeTree
{
    public static readonly Av1EdgeNode Sb128Root = BuildTree(Av1BlockLevel.Level128, topHasRight: true, leftHasBottom: false);
    public static readonly Av1EdgeNode Sb64Root = BuildTree(Av1BlockLevel.Level64, topHasRight: true, leftHasBottom: false);

    private static Av1EdgeNode BuildTree(Av1BlockLevel bl, bool topHasRight, bool leftHasBottom)
    {
        Av1EdgeFlags edgeFlags =
            (topHasRight ? Av1EdgeFlags.AllTopHasRight : Av1EdgeFlags.None) |
            (leftHasBottom ? Av1EdgeFlags.AllLeftHasBottom : Av1EdgeFlags.None);

        var node = new Av1EdgeNode
        {
            O = edgeFlags,
            H0 = edgeFlags | Av1EdgeFlags.AllLeftHasBottom,
            V0 = edgeFlags | Av1EdgeFlags.AllTopHasRight
        };

        if (bl == Av1BlockLevel.Level8)
        {
            node.H1 = edgeFlags & (Av1EdgeFlags.AllLeftHasBottom | Av1EdgeFlags.I420TopHasRight);
            node.V1 = edgeFlags & (Av1EdgeFlags.AllTopHasRight | Av1EdgeFlags.I420LeftHasBottom | Av1EdgeFlags.I422LeftHasBottom);
            node.Split0 = (edgeFlags & Av1EdgeFlags.AllTopHasRight) | Av1EdgeFlags.I422LeftHasBottom;
            node.Split1 = edgeFlags | Av1EdgeFlags.I444TopHasRight;
            node.Split2 = edgeFlags & (Av1EdgeFlags.I420TopHasRight | Av1EdgeFlags.I420LeftHasBottom | Av1EdgeFlags.I422LeftHasBottom);
        }
        else
        {
            node.H1 = edgeFlags & Av1EdgeFlags.AllLeftHasBottom;
            node.V1 = edgeFlags & Av1EdgeFlags.AllTopHasRight;
            node.H4 = Av1EdgeFlags.AllLeftHasBottom;
            node.V4 = Av1EdgeFlags.AllTopHasRight;
            if (bl == Av1BlockLevel.Level16)
            {
                node.H4 |= edgeFlags & Av1EdgeFlags.I420TopHasRight;
                node.V4 |= edgeFlags & (Av1EdgeFlags.I420LeftHasBottom | Av1EdgeFlags.I422LeftHasBottom);
            }

            node.Children = new Av1EdgeNode[4];
            for (int n = 0; n < 4; n++)
            {
                bool childTr = !(n == 3 || (n == 1 && !topHasRight));
                bool childBl = n == 0 || (n == 2 && leftHasBottom);
                node.Children[n] = BuildTree(bl + 1, childTr, childBl);
            }
        }

        return node;
    }
}

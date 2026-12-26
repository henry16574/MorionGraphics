using System.Buffers;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Jxl.Core;

internal sealed partial class JxlVarDctFrameDecoder
{
    private static bool DecodeVarDctExtraChannelSubGroup(
        ref JxlBitReader gBr, JxlFrameHeader fh, JxlImageMetadata meta, JxlLfGlobal lfGlobal,
        int gIdx, int gx, int gy)
    {
        var globalMod = lfGlobal.GlobalModular;
        var subImg = new JxlModularImage { BitDepth = meta.BitsPerSample, WpParams = globalMod.WpParams };
        var channelMap = new List<(int GlobalIdx, int X0, int Y0, int Gw, int Gh)>();
        int x0Base = gx * fh.GroupDim;
        int y0Base = gy * fh.GroupDim;
        for (int c = 0; c < globalMod.Channels.Count; c++)
        {
            JxlModularChannel fc = globalMod.Channels[c];
            if (fc.W <= fh.GroupDim && fc.H <= fh.GroupDim) continue;
            int x0 = x0Base >> fc.HShift;
            int y0 = y0Base >> fc.VShift;
            int gw = Math.Min(fh.GroupDim >> fc.HShift, fc.W - x0);
            int gh = Math.Min(fh.GroupDim >> fc.VShift, fc.H - y0);
            if (gw <= 0 || gh <= 0) continue;
            subImg.Channels.Add(new JxlModularChannel(gw, gh, fc.HShift, fc.VShift));
            channelMap.Add((c, x0, y0, gw, gh));
        }

        if (subImg.Channels.Count == 0) return true;
        int streamId = 1 + (3 * fh.NumLfGroups) + gIdx;
        if (!JxlModularDecoder.TryDecodeStream(
            ref gBr, subImg, streamId, lfGlobal.GlobalTree, decodeGroupHeader: true, decodeGlobalOnly: false))
            return false;
        JxlModularDecoder.ApplyInverseTransforms(subImg);

        for (int i = 0; i < channelMap.Count; i++)
        {
            var (gc, x0, y0, gw, gh) = channelMap[i];
            JxlModularChannel dst = globalMod.Channels[gc];
            JxlModularChannel src = subImg.Channels[i];
            for (int y = 0; y < gh; y++)
                for (int x = 0; x < gw; x++)
                    dst.Set(x0 + x, y0 + y, src.Get(x, y));
        }
        return true;
    }

    private static int PredictNonZeros(int[] nonZeros, int streamCh, int bx, int by, int bw, int bh)
    {
        if (bx == 0 && by == 0) return 32;
        int baseOff = streamCh * bw * bh;
        if (bx == 0) return nonZeros[baseOff + ((by - 1) * bw) + bx];
        if (by == 0) return nonZeros[baseOff + (by * bw) + bx - 1];
        return (nonZeros[baseOff + (by * bw) + bx - 1] + nonZeros[baseOff + ((by - 1) * bw) + bx] + 1) >> 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AdjustQuantBias(int quant, int c, float[] biases)
    {
        if (quant == 0) return 0f;
        if (quant == 1) return biases[c];
        if (quant == -1) return -biases[c];
        float q = quant;
        return MathF.FusedMultiplyAdd(-biases[3], JxlFastMath.ApproximateReciprocal(q), q);
    }

    /// <summary>Exact libjxl <c>AdaptiveDCSmoothing</c> (<c>compressed_dc.cc</c>).</summary>
    private static void AdaptiveDcSmoothing(float[][] dc, int xSize, int ySize, float f0, float f1, float f2)
    {
        if (xSize <= 2 || ySize <= 2) return;
        int n = xSize * ySize;
        float[] s0 = ArrayPool<float>.Shared.Rent(n);
        float[] s1 = ArrayPool<float>.Shared.Rent(n);
        float[] s2 = ArrayPool<float>.Shared.Rent(n);
        try
        {
            Array.Copy(dc[0], 0, s0, 0, n);
            Array.Copy(dc[1], 0, s1, 0, n);
            Array.Copy(dc[2], 0, s2, 0, n);

            float invF0 = 1f / f0, invF1 = 1f / f1, invF2 = 1f / f2;
            float[] d0 = dc[0], d1 = dc[1], d2 = dc[2];

            for (int y = 1; y < ySize - 1; y++)
            {
                int rowT = (y - 1) * xSize;
                int row = y * xSize;
                int rowB = (y + 1) * xSize;
                for (int x = 1; x < xSize - 1; x++)
                {
                    float sm0 = SmoothVal(d0, rowT, row, rowB, x, out float mc0);
                    float sm1 = SmoothVal(d1, rowT, row, rowB, x, out float mc1);
                    float sm2 = SmoothVal(d2, rowT, row, rowB, x, out float mc2);

                    float gap = 0.5f;
                    gap = MathF.Max(gap, MathF.Abs((mc0 - sm0) * invF0));
                    gap = MathF.Max(gap, MathF.Abs((mc1 - sm1) * invF1));
                    gap = MathF.Max(gap, MathF.Abs((mc2 - sm2) * invF2));
                    float factor = MathF.Max(0f, MathF.FusedMultiplyAdd(-4.0f, gap, 3.0f));

                    s0[row + x] = MathF.FusedMultiplyAdd(sm0 - mc0, factor, mc0);
                    s1[row + x] = MathF.FusedMultiplyAdd(sm1 - mc1, factor, mc1);
                    s2[row + x] = MathF.FusedMultiplyAdd(sm2 - mc2, factor, mc2);
                }
            }

            Array.Copy(s0, 0, dc[0], 0, n);
            Array.Copy(s1, 0, dc[1], 0, n);
            Array.Copy(s2, 0, dc[2], 0, n);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(s2);
            ArrayPool<float>.Shared.Return(s1);
            ArrayPool<float>.Shared.Return(s0);
        }
    }

    private static float SmoothVal(float[] p, int rowT, int row, int rowB, int x, out float mc)
    {
        mc = p[row + x];
        float side = (p[row + x - 1] + p[row + x + 1]) + (p[rowT + x] + p[rowB + x]);
        float corner = (p[rowT + x - 1] + p[rowT + x + 1]) + (p[rowB + x - 1] + p[rowB + x + 1]);
        return MathF.FusedMultiplyAdd(corner, DcSmoothW2, MathF.FusedMultiplyAdd(side, DcSmoothW1, mc * DcSmoothW0));
    }
}

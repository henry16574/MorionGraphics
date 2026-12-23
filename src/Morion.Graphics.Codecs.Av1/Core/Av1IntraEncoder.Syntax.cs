using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Codecs.Av1;

internal static partial class Av1IntraEncoder
{
    private sealed class EncoderTileState : IDisposable
    {
        public readonly byte[] OrigY;
        public readonly byte[]? OrigU;
        public readonly byte[]? OrigV;
        public readonly byte[] ReconY;
        public readonly byte[]? ReconU;
        public readonly byte[]? ReconV;
        public readonly int StrideY;
        public readonly int StrideUv;
        public readonly int HeightY;
        public readonly int HeightUv;
        public readonly int Bw4;
        public readonly int Bh4;
        public readonly int SubX;
        public readonly int SubY;
        public readonly bool IsMono;
        public readonly int BaseQIdx;
        public readonly bool Lossless;
        public readonly int DcDqY, AcDqY, DcDqUv, AcDqUv;

        public readonly Av1CdfContext Cdf;
        public readonly Av1MsacEncoder Msac = new(allowUpdateCdf: true);
        public readonly Av1BlockContext Left = new();
        public readonly Av1BlockContext[] Above;
        public Av1BlockContext A = null!;

        public readonly int[] EdgeBuf = ArrayPool<int>.Shared.Rent(257);
        public readonly int[] Residual = ArrayPool<int>.Shared.Rent(256);
        public readonly int[] FwdCoeff = ArrayPool<int>.Shared.Rent(256);
        public readonly int[] QCoeff = ArrayPool<int>.Shared.Rent(256);
        public readonly int[] DqCoeff = ArrayPool<int>.Shared.Rent(256);
        public readonly byte[] Levels = ArrayPool<byte>.Shared.Rent(34 * 32);
        public readonly byte[] PredScratch = ArrayPool<byte>.Shared.Rent(256);

        public int Bx;
        public int By;

        public EncoderTileState(
            byte[] origY, byte[]? origU, byte[]? origV,
            int strideY, int strideUv, int heightY, int heightUv,
            int bw4, int bh4, int subX, int subY, bool isMono, int baseQIdx, bool lossless)
        {
            OrigY = origY; OrigU = origU; OrigV = origV;
            int yLen = strideY * heightY;
            int uvLen = strideUv * heightUv;
            ReconY = ArrayPool<byte>.Shared.Rent(yLen);
            ReconU = isMono || origU is null ? null : ArrayPool<byte>.Shared.Rent(uvLen);
            ReconV = isMono || origV is null ? null : ArrayPool<byte>.Shared.Rent(uvLen);
            Array.Clear(ReconY, 0, yLen);
            if (ReconU is not null) Array.Clear(ReconU, 0, uvLen);
            if (ReconV is not null) Array.Clear(ReconV, 0, uvLen);
            StrideY = strideY; StrideUv = strideUv;
            HeightY = heightY; HeightUv = heightUv;
            Bw4 = bw4; Bh4 = bh4;
            SubX = subX; SubY = subY;
            IsMono = isMono;
            BaseQIdx = baseQIdx;
            Lossless = lossless;

            ReadOnlySpan<ushort> dqTbl = Av1Tables.DequantTable;
            DcDqY = dqTbl[baseQIdx * 2];
            AcDqY = dqTbl[(baseQIdx * 2) + 1];
            DcDqUv = DcDqY;
            AcDqUv = AcDqY;

            Cdf = Av1CdfContext.Rent(baseQIdx, initialize: false);
            Cdf.Reset(baseQIdx, intraOnly: true, allowIntraBc: false);
            int sbCols = (bw4 + 15) >> 4;
            int nSb128 = Math.Max(1, ((sbCols - 1) >> 1) + 1);
            Above = new Av1BlockContext[nSb128];
            for (int i = 0; i < nSb128; i++)
            {
                Above[i] = new Av1BlockContext();
                Above[i].Reset();
            }
            A = Above[0];
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(PredScratch);
            ArrayPool<byte>.Shared.Return(Levels);
            ArrayPool<int>.Shared.Return(DqCoeff);
            ArrayPool<int>.Shared.Return(QCoeff);
            ArrayPool<int>.Shared.Return(FwdCoeff);
            ArrayPool<int>.Shared.Return(Residual);
            ArrayPool<int>.Shared.Return(EdgeBuf);
            if (ReconV is not null) ArrayPool<byte>.Shared.Return(ReconV);
            if (ReconU is not null) ArrayPool<byte>.Shared.Return(ReconU);
            ArrayPool<byte>.Shared.Return(ReconY);
            Cdf.Dispose();
        }
    }

    private static byte[] EncodeSingleTile(
        byte[] origY, byte[]? origU, byte[]? origV,
        int strideY, int strideUv, int heightY, int heightUv,
        int bw4, int bh4, int subX, int subY, bool isMono, int baseQIdx, bool lossless)
    {
        using var enc = new EncoderTileState(
            origY, origU, origV, strideY, strideUv, heightY, heightUv,
            bw4, bh4, subX, subY, isMono, baseQIdx, lossless);

        for (enc.By = 0; enc.By < bh4; enc.By += 16)
        {
            enc.Left.Reset();
            int aIdx = 0;
            for (enc.Bx = 0; enc.Bx < bw4; enc.Bx += 16)
            {
                enc.A = enc.Above[aIdx];
                EncodeSb(enc, Av1BlockLevel.Level64, Av1IntraEdgeTree.Sb64Root);
                if ((enc.Bx & 16) != 0) aIdx++;
            }
        }

        return enc.Msac.Flush();
    }

    private static void EncodeSb(EncoderTileState e, Av1BlockLevel bl, Av1EdgeNode node)
    {
        int hsz = 16 >> (int)bl;
        bool haveH = e.Bw4 > e.Bx + hsz;
        bool haveV = e.Bh4 > e.By + hsz;

        if (!haveH && !haveV)
        {
            EncodeSb(e, bl + 1, node.Children![0]);
            return;
        }

        int bx8 = (e.Bx & 31) >> 1;
        int by8 = (e.By & 31) >> 1;
        int shift = 4 - (int)bl;
        int ctx = ((e.A.Partition[bx8] >> shift) & 1) + (((e.Left.Partition[by8] >> shift) & 1) << 1);
        Span<ushort> pc = e.Cdf.Partition((int)bl, ctx);
        Av1Partition bp;

        if (haveH && haveV)
        {
            bool split = bl < Av1BlockLevel.Level8 && (e.Lossless || bl < Av1BlockLevel.Level16);
            bp = split ? Av1Partition.Split : Av1Partition.None;
            e.Msac.WriteSymbolAdapt(pc, (int)bp, Av1Tables.PartitionTypeCount[(int)bl]);
            if (split)
            {
                EncodeSb(e, bl + 1, node.Children![0]);
                e.Bx += hsz;
                EncodeSb(e, bl + 1, node.Children![1]);
                e.Bx -= hsz; e.By += hsz;
                EncodeSb(e, bl + 1, node.Children![2]);
                e.Bx += hsz;
                EncodeSb(e, bl + 1, node.Children![3]);
                e.Bx -= hsz; e.By -= hsz;
            }
            else
            {
                var bs = (Av1BlockSize)Av1Tables.BlockSizes[(((int)bl * 10) + (int)bp) * 2];
                EncodeBlock(e, bs, node.O);
            }
        }
        else if (haveH)
        {
            bool split = bl < Av1BlockLevel.Level8;
            e.Msac.WriteBool(split ? 1 : 0, GatherTopPartitionProb(pc, bl));
            if (split)
            {
                bp = Av1Partition.Split;
                EncodeSb(e, bl + 1, node.Children![0]);
                e.Bx += hsz;
                EncodeSb(e, bl + 1, node.Children![1]);
                e.Bx -= hsz;
            }
            else
            {
                bp = Av1Partition.Horz;
                var bsH = (Av1BlockSize)Av1Tables.BlockSizes[(((int)bl * 10) + (int)bp) * 2];
                EncodeBlock(e, bsH, node.H0);
            }
        }
        else
        {
            bool split = bl < Av1BlockLevel.Level8;
            e.Msac.WriteBool(split ? 1 : 0, GatherLeftPartitionProb(pc, bl));
            if (split)
            {
                bp = Av1Partition.Split;
                EncodeSb(e, bl + 1, node.Children![0]);
                e.By += hsz;
                EncodeSb(e, bl + 1, node.Children![2]);
                e.By -= hsz;
            }
            else
            {
                bp = Av1Partition.Vert;
                var bsV = (Av1BlockSize)Av1Tables.BlockSizes[(((int)bl * 10) + (int)bp) * 2];
                EncodeBlock(e, bsV, node.V0);
            }
        }

        if (bp != Av1Partition.Split || bl == Av1BlockLevel.Level8)
        {
            byte pa = Av1Tables.AlPartCtx[((int)bl * 10) + (int)bp];
            byte pl = Av1Tables.AlPartCtx[50 + ((int)bl * 10) + (int)bp];
            e.A.Partition.AsSpan(bx8, hsz).Fill(pa);
            e.Left.Partition.AsSpan(by8, hsz).Fill(pl);
        }
    }

    private static void EncodeBlock(EncoderTileState e, Av1BlockSize bs, Av1EdgeFlags intraEdgeFlags)
    {
        ReadOnlySpan<byte> bDim = Av1Tables.BlockDimensions.Slice((int)bs * 4, 4);
        int bw4 = bDim[0], bh4 = bDim[1], bwLog = bDim[2], bhLog = bDim[3];
        int bx4 = e.Bx & 31, by4 = e.By & 31;
        int ssX = e.IsMono ? 1 : e.SubX;
        int ssY = e.IsMono ? 1 : e.SubY;
        int cbx4 = bx4 >> ssX, cby4 = by4 >> ssY;
        int w4 = Math.Min(bw4, e.Bw4 - e.Bx), h4 = Math.Min(bh4, e.Bh4 - e.By);
        int cw4 = (w4 + ssX) >> ssX, ch4 = (h4 + ssY) >> ssY;
        int cbw4 = (bw4 + ssX) >> ssX, cbh4 = (bh4 + ssY) >> ssY;
        bool hasChroma = !e.IsMono && (bw4 > ssX || (e.Bx & 1) != 0) && (bh4 > ssY || (e.By & 1) != 0);

        // Skip = 0 (always code block so we never drop lossless/lossy content)
        e.Msac.WriteBoolAdapt(e.Cdf.Skip(e.A.Skip[bx4] + e.Left.Skip[by4]), 0);

        // Choose best simple intra mode for Y (Dc, Vert, Horz, Paeth)
        int yMode = ChooseBestMode(e.OrigY, e.ReconY, e.StrideY, e.Bx, e.By, w4, h4, e.Bw4, e.Bh4, e.EdgeBuf);
        e.Msac.WriteSymbolAdapt(
            e.Cdf.KfYMode(Av1Tables.IntraModeContext[e.A.Mode[bx4]], Av1Tables.IntraModeContext[e.Left.Mode[by4]]),
            yMode, 12);
        if (bwLog + bhLog >= 2 && yMode is >= (int)Av1IntraMode.Vert and <= (int)Av1IntraMode.D67)
            e.Msac.WriteSymbolAdapt(e.Cdf.AngleDelta(yMode - (int)Av1IntraMode.Vert), 3, 6); // delta = 0

        int uvMode = (int)Av1IntraMode.Dc;
        if (hasChroma)
        {
            bool cflAllowed = e.Lossless
                ? (cbw4 == 1 && cbh4 == 1)
                : ((Av1Constants.CflAllowedMask & (1u << (int)bs)) != 0);
            uvMode = e.Lossless
                ? ChooseBestMode(e.OrigU!, e.ReconU!, e.StrideUv, e.Bx >> ssX, e.By >> ssY, cw4, ch4, e.Bw4 >> ssX, e.Bh4 >> ssY, e.EdgeBuf)
                : (int)Av1IntraMode.Dc;
            e.Msac.WriteSymbolAdapt(e.Cdf.UvMode(cflAllowed ? 1 : 0, yMode), uvMode, cflAllowed ? 13 : 12);
            if (bwLog + bhLog >= 2 && uvMode is >= (int)Av1IntraMode.Vert and <= (int)Av1IntraMode.D67)
                e.Msac.WriteSymbolAdapt(e.Cdf.AngleDelta(uvMode - (int)Av1IntraMode.Vert), 3, 6);
        }

        // Transform sizes (match decoder logic for TxMode.Largest / Lossless)
        Av1TxSize tx, uvTx;
        if (e.Lossless)
        {
            tx = uvTx = Av1TxSize.Tx4x4;
        }
        else
        {
            int layout = e.IsMono ? 0 : (e.SubY == 1 ? 1 : (e.SubX == 1 ? 2 : 3));
            tx = (Av1TxSize)Av1Tables.MaxTxfmSizeForBs[((int)bs * 4) + 0];
            uvTx = (Av1TxSize)Av1Tables.MaxTxfmSizeForBs[((int)bs * 4) + layout];
        }

        Av1TxDim tDim = Av1Tables.TxfmDimensions[(int)tx];
        Av1TxDim uvDim = Av1Tables.TxfmDimensions[(int)uvTx];
        bool sbTr = (intraEdgeFlags & Av1EdgeFlags.I444TopHasRight) != 0;
        bool sbBl = (intraEdgeFlags & Av1EdgeFlags.I444LeftHasBottom) != 0;

        // Luma TUs
        for (int y = 0; y < h4; y += tDim.H)
        {
            int curBy = e.By + y;
            for (int x = 0; x < w4; x += tDim.W)
            {
                int curBx = e.Bx + x;
                bool hasTr = !(x + tDim.W >= w4 && (y > 0 || !sbTr));
                bool hasBl = !(x > 0 || (!sbBl && y + tDim.H >= h4));
                EncodeTransformUnit(
                    e, e.OrigY, e.ReconY, e.StrideY, curBx, curBy, 0, 0, e.Bw4, e.Bh4,
                    hasTr, hasBl, yMode, uvMode, plane: 0, bs, tx, tDim,
                    e.A.LCoef, bx4 + x, e.Left.LCoef, by4 + y, e.DcDqY, e.AcDqY);
            }
        }

        // Chroma TUs
        if (hasChroma && e.OrigU is not null && e.OrigV is not null && e.ReconU is not null && e.ReconV is not null)
        {
            Av1EdgeFlags trFlag = (ssX, ssY) switch
            {
                (1, 1) => Av1EdgeFlags.I420TopHasRight,
                (1, 0) => Av1EdgeFlags.I422TopHasRight,
                _ => Av1EdgeFlags.I444TopHasRight
            };
            Av1EdgeFlags blFlag = (ssX, ssY) switch
            {
                (1, 1) => Av1EdgeFlags.I420LeftHasBottom,
                (1, 0) => Av1EdgeFlags.I422LeftHasBottom,
                _ => Av1EdgeFlags.I444LeftHasBottom
            };
            bool uvSbTr = (intraEdgeFlags & trFlag) != 0;
            bool uvSbBl = (intraEdgeFlags & blFlag) != 0;

            for (int pl = 0; pl < 2; pl++)
            {
                byte[] origC = pl == 0 ? e.OrigU : e.OrigV;
                byte[] reconC = pl == 0 ? e.ReconU : e.ReconV;
                byte[] aCc = pl == 0 ? e.A.CCoefU : e.A.CCoefV;
                byte[] lCc = pl == 0 ? e.Left.CCoefU : e.Left.CCoefV;
                for (int y = 0; y < ch4; y += uvDim.H)
                {
                    int curBy = e.By + (y << ssY);
                    int ypos = curBy >> ssY;
                    for (int x = 0; x < cw4; x += uvDim.W)
                    {
                        int curBx = e.Bx + (x << ssX);
                        int xpos = curBx >> ssX;
                        bool hasTr = !(x + uvDim.W >= cw4 && (y > 0 || !uvSbTr));
                        bool hasBl = !(x > 0 || (!uvSbBl && y + uvDim.H >= ch4));
                        EncodeTransformUnit(
                            e, origC, reconC, e.StrideUv, xpos, ypos, 0, 0, e.Bw4 >> ssX, e.Bh4 >> ssY,
                            hasTr, hasBl, yMode, uvMode, plane: 1 + pl, bs, uvTx, uvDim,
                            aCc, cbx4 + x, lCc, cby4 + y, e.DcDqUv, e.AcDqUv);
                    }
                }
            }
        }

        // Update block contexts
        e.Left.TxIntra.AsSpan(by4, bh4).Fill((sbyte)tDim.LogH);
        e.Left.Tx.AsSpan(by4, bh4).Fill((sbyte)tDim.LogH);
        e.Left.Mode.AsSpan(by4, bh4).Fill((byte)yMode);
        e.Left.Skip.AsSpan(by4, bh4).Clear();
        e.A.TxIntra.AsSpan(bx4, bw4).Fill((sbyte)tDim.LogW);
        e.A.Tx.AsSpan(bx4, bw4).Fill((sbyte)tDim.LogW);
        e.A.Mode.AsSpan(bx4, bw4).Fill((byte)yMode);
        e.A.Skip.AsSpan(bx4, bw4).Clear();
        if (hasChroma)
        {
            e.Left.UvMode.AsSpan(cby4, cbh4).Fill((byte)uvMode);
            e.A.UvMode.AsSpan(cbx4, cbw4).Fill((byte)uvMode);
        }
    }

    private static int ChooseBestMode(
        byte[] orig, byte[] recon, int stride, int bx, int by, int w4, int h4, int colEnd, int rowEnd, int[] edgeBuf)
    {
        ReadOnlySpan<int> candidates = [(int)Av1IntraMode.Dc, (int)Av1IntraMode.Vert, (int)Av1IntraMode.Horz, (int)Av1IntraMode.Paeth];
        int w = w4 * 4, h = h4 * 4;
        int dstOff = (by * 4 * stride) + (bx * 4);
        int bestMode = (int)Av1IntraMode.Dc;
        long bestSad = long.MaxValue;
        Span<byte> pred = stackalloc byte[w * h];

        foreach (int mode in candidates)
        {
            int angle = 0;
            int impl = Av1IntraPrediction.PrepareEdges(
                bx, bx > 0, by, by > 0, colEnd, rowEnd, false, false,
                recon.AsSpan(), dstOff, stride, mode, ref angle, w4, h4, false, edgeBuf, 128, 8);
            Av1IntraPrediction.Predict(
                pred, 0, w, edgeBuf, 128, w, h, impl, angle, w, h, 8, false, false);

            long sad = 0;
            if (Sse2.IsSupported && (w == 8 || w == 16))
            {
                ref byte oBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(orig), dstOff);
                ref byte pBase = ref MemoryMarshal.GetReference(pred);
                Vector128<ulong> acc = Vector128<ulong>.Zero;
                if (w == 16)
                {
                    for (int y = 0; y < h; y++)
                    {
                        acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(
                            Vector128.LoadUnsafe(ref Unsafe.Add(ref oBase, y * stride)),
                            Vector128.LoadUnsafe(ref Unsafe.Add(ref pBase, y * 16))).AsUInt64());
                    }
                    sad = (long)(acc.GetElement(0) + acc.GetElement(1));
                }
                else
                {
                    for (int y = 0; y < h; y++)
                    {
                        Vector128<byte> vo = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref oBase, y * stride))).AsByte();
                        Vector128<byte> vp = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pBase, y * 8))).AsByte();
                        acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(vo, vp).AsUInt64());
                    }
                    sad = (long)acc.GetElement(0);
                }
            }
            else if (Sse2.IsSupported && w == 4)
            {
                ref byte oBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(orig), dstOff);
                ref byte pBase = ref MemoryMarshal.GetReference(pred);
                Vector128<ulong> acc = Vector128<ulong>.Zero;
                for (int y = 0; y < h; y++)
                {
                    Vector128<byte> vo = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref oBase, y * stride))).AsByte();
                    Vector128<byte> vp = Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pBase, y * 4))).AsByte();
                    acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(vo, vp).AsUInt64());
                }
                sad = (long)acc.GetElement(0);
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int oRow = dstOff + (y * stride);
                    int pRow = y * w;
                    for (int x = 0; x < w; x++)
                        sad += Math.Abs(orig[oRow + x] - pred[pRow + x]);
                    if (sad >= bestSad) break;
                }
            }
            if (sad < bestSad) { bestSad = sad; bestMode = mode; }
        }
        return bestMode;
    }

    private static void EncodeTransformUnit(
        EncoderTileState e, byte[] orig, byte[] recon, int stride,
        int curBx, int curBy, int colStart, int rowStart, int colEnd, int rowEnd,
        bool hasTr, bool hasBl, int yMode, int uvMode, int plane, Av1BlockSize bs,
        Av1TxSize tx, Av1TxDim tDim, byte[] aboveCtx, int aOff, byte[] leftCtx, int lOff,
        int dcDq, int acDq)
    {
        int w = tDim.W * 4, h = tDim.H * 4;
        int dstOff = (curBy * 4 * stride) + (curBx * 4);
        int angle = 0;
        int mode = plane == 0 ? yMode : uvMode;
        int impl = Av1IntraPrediction.PrepareEdges(
            curBx, curBx > colStart, curBy, curBy > rowStart, colEnd, rowEnd,
            hasTr, hasBl, recon.AsSpan(), dstOff, stride, mode, ref angle,
            tDim.W, tDim.H, false, e.EdgeBuf, 128, 8);
        Av1IntraPrediction.Predict(
            recon.AsSpan(), dstOff, stride, e.EdgeBuf, 128, w, h, impl, angle,
            (colEnd - curBx) * 4, (rowEnd - curBy) * 4, 8, false, false);

        Span<int> res = e.Residual.AsSpan(0, w * h);
        if (Sse41.IsSupported && w >= 8)
        {
            ref byte oBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(orig), dstOff);
            ref byte rcBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(recon), dstOff);
            ref int resBase = ref MemoryMarshal.GetReference(res);
            for (int y = 0; y < h; y++)
            {
                int rRow = y * w;
                int sRow = y * stride;
                for (int x = 0; x < w; x += 4)
                {
                    Vector128<int> vo = Sse41.ConvertToVector128Int32(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref oBase, sRow + x))).AsByte());
                    Vector128<int> vr = Sse41.ConvertToVector128Int32(Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rcBase, sRow + x))).AsByte());
                    Sse2.Subtract(vo, vr).StoreUnsafe(ref resBase, (nuint)(rRow + x));
                }
            }
        }
        else
        {
            for (int y = 0; y < h; y++)
            {
                int oRow = dstOff + (y * stride);
                int rRow = y * w;
                for (int x = 0; x < w; x++)
                    res[rRow + x] = orig[oRow + x] - recon[oRow + x];
            }
        }

        int eob;
        if (e.Lossless)
        {
            Av1ForwardTransform.ForwardWht4x4(res, e.QCoeff);
            eob = Av1ForwardTransform.FindEobLossless4x4(e.QCoeff);
        }
        else
        {
            Av1ForwardTransform.ForwardDct(res, w, h, e.FwdCoeff);
            eob = Av1ForwardTransform.QuantizeBlock(e.FwdCoeff, e.QCoeff, tx, dcDq, acDq);
        }

        bool isChroma = plane != 0;
        int chroma = isChroma ? 1 : 0;
        int sctx = Av1CoeffDecoder.GetSkipCtx(tDim, bs, aboveCtx, aOff, leftCtx, lOff, isChroma, e.SubX, e.SubY);
        int allSkip = eob < 0 ? 1 : 0;
        e.Msac.WriteBoolAdapt(e.Cdf.CoefSkip(tDim.Ctx, sctx), allSkip);

        if (allSkip != 0)
        {
            leftCtx.AsSpan(lOff, Math.Min((int)tDim.H, rowEnd - curBy)).Fill(0x40);
            aboveCtx.AsSpan(aOff, Math.Min((int)tDim.W, colEnd - curBx)).Fill(0x40);
            return;
        }

        // Write transform type (only for luma lossy reduced_tx_set where DctDct is index 1)
        Av1TxType txType = e.Lossless ? Av1TxType.WhtWht : Av1TxType.DctDct;
        if (!e.Lossless && !isChroma && tDim.MaxLog + 1 < (int)Av1TxSize.Tx64x64 && e.BaseQIdx != 0)
            e.Msac.WriteSymbolAdapt(e.Cdf.TxtpIntra2(tDim.MinLog, yMode), 1, 4);

        byte resCtx = EncodeCoeffTokens(e, tx, tDim, eob, chroma, aboveCtx, aOff, leftCtx, lOff);
        leftCtx.AsSpan(lOff, Math.Min((int)tDim.H, rowEnd - curBy)).Fill(resCtx);
        aboveCtx.AsSpan(aOff, Math.Min((int)tDim.W, colEnd - curBx)).Fill(resCtx);

        // Closed-loop dequantize + inverse transform into recon buffer
        int n = w * h;
        e.DqCoeff.AsSpan(0, n).Clear();
        for (int i = 0; i < n; i++)
        {
            int q = e.QCoeff[i];
            if (q == 0) continue;
            int dq = i == 0 ? dcDq : acDq;
            int mag = Math.Min((int)(((long)dq * Math.Abs(q)) & 0xFFFFFFL), 32767);
            e.DqCoeff[i] = q < 0 ? -mag : mag;
        }
        Av1InverseTransform.AddInverseTransform(recon.AsSpan(), dstOff, stride, e.DqCoeff, eob, tx, txType, 8);
    }

    private static byte EncodeCoeffTokens(
        EncoderTileState e, Av1TxSize tx, Av1TxDim tDim, int eob, int chroma,
        ReadOnlySpan<byte> aboveCtx, int aOff, ReadOnlySpan<byte> leftCtx, int lOff)
    {
        int tx2dSzCtx = Math.Min((int)tDim.LogW, 3) + Math.Min((int)tDim.LogH, 3);
        int eobBin = eob < 2 ? eob : Av1Constants.FloorLog2(eob) + 1;
        WriteEobBin(e.Msac, e.Cdf, tx2dSzCtx, chroma, eobBin);
        if (eobBin > 1)
        {
            int hiBit = (eob >> (eobBin - 2)) & 1;
            int extra = eob & ((1 << (eobBin - 2)) - 1);
            e.Msac.WriteBoolAdapt(e.Cdf.EobHiBit(tDim.Ctx, chroma, eobBin), hiBit);
            e.Msac.WriteBools((uint)extra, eobBin - 2);
        }

        int sw = Math.Min((int)tDim.W, 8);
        int sh = Math.Min((int)tDim.H, 8);
        int txCtx = tDim.Ctx;
        int brTxCtx = Math.Min(txCtx, 3);
        ReadOnlySpan<ushort> scan = Av1ScanTables.GetDefaultScan(tx);

        if (eob > 0)
        {
            int eobCtx = 1 + (eob > sw * sh * 2 ? 1 : 0) + (eob > sw * sh * 4 ? 1 : 0);
            int nonSquare = tx >= Av1TxSize.Tx4x8 ? 1 : 0;
            int loCtxBase = (nonSquare + ((int)tx & nonSquare)) * 25;
            int lvStride = 4 * sh;
            int shift = tDim.LogH < 4 ? tDim.LogH + 2 : 5;
            int mask = (4 * sh) - 1;
            e.Levels.AsSpan(0, lvStride * ((4 * sw) + 2)).Clear();

            int rcEob = scan[eob];
            int x = rcEob >> shift, y = rcEob & mask;
            int absEob = Math.Abs(e.QCoeff[rcEob]);
            int eobTok = Math.Min(absEob - 1, 2);
            e.Msac.WriteSymbolAdapt(e.Cdf.EobBaseTok(txCtx, chroma, eobCtx), eobTok, 2);
            if (eobTok == 2)
            {
                int brCtx = (x | y) > 1 ? 14 : 7;
                int hi = Math.Min(absEob, 15);
                e.Msac.WriteHiTok(e.Cdf.BrTok(brTxCtx, chroma, brCtx), hi);
                e.Levels[(x * lvStride) + y] = (byte)(hi + (3 << 6));
            }
            else
            {
                e.Levels[(x * lvStride) + y] = (byte)(absEob * 0x41);
            }

            for (int i = eob - 1; i > 0; i--)
            {
                int rcI = scan[i];
                x = rcI >> shift; y = rcI & mask;
                int lvOff = (x * lvStride) + y;
                int loCtx = GetLoCtx2d(e.Levels, lvOff, lvStride, loCtxBase, x, y, out int mag);
                int absC = Math.Abs(e.QCoeff[rcI]);
                int tok = Math.Min(absC, 3);
                e.Msac.WriteSymbolAdapt(e.Cdf.BaseTok(txCtx, chroma, loCtx), tok, 3);
                if (tok == 3)
                {
                    mag &= 63;
                    int brCtx = ((x | y) > 1 ? 14 : 7) + (mag > 12 ? 6 : (mag + 1) >> 1);
                    int hi = Math.Min(absC, 15);
                    e.Msac.WriteHiTok(e.Cdf.BrTok(brTxCtx, chroma, brCtx), hi);
                    e.Levels[lvOff] = (byte)(hi + (3 << 6));
                }
                else
                {
                    e.Levels[lvOff] = (byte)(tok * 0x41);
                }
            }

            int absDc = Math.Abs(e.QCoeff[0]);
            int dcTok = Math.Min(absDc, 3);
            e.Msac.WriteSymbolAdapt(e.Cdf.BaseTok(txCtx, chroma, 0), dcTok, 3);
            if (dcTok == 3)
            {
                int dcMag = (e.Levels[1] + e.Levels[lvStride] + e.Levels[lvStride + 1]) & 63;
                int brCtx = dcMag > 12 ? 6 : (dcMag + 1) >> 1;
                e.Msac.WriteHiTok(e.Cdf.BrTok(brTxCtx, chroma, brCtx), Math.Min(absDc, 15));
            }
        }
        else
        {
            int absDc = Math.Abs(e.QCoeff[0]);
            int tokBr = Math.Min(absDc - 1, 2);
            e.Msac.WriteSymbolAdapt(e.Cdf.EobBaseTok(txCtx, chroma, 0), tokBr, 2);
            if (tokBr == 2)
                e.Msac.WriteHiTok(e.Cdf.BrTok(brTxCtx, chroma, 0), Math.Min(absDc, 15));
        }

        // Signs & Exp-Golomb remainders (DC first, then AC in reverse scan order matching decoder linked list)
        int culLevel = 0;
        int dcSignLevel;
        int dcQ = e.QCoeff[0];
        if (dcQ == 0)
        {
            dcSignLevel = 1 << 6;
        }
        else
        {
            int dcSign = dcQ < 0 ? 1 : 0;
            dcSignLevel = dcSign != 0 ? 0 : (2 << 6);
            int dcSignCtx = Av1CoeffDecoder.GetDcSignCtx(tDim, aboveCtx, aOff, leftCtx, lOff);
            e.Msac.WriteBoolAdapt(e.Cdf.DcSign(chroma, dcSignCtx), dcSign);
            int absDc = Math.Abs(dcQ);
            if (absDc >= 15) e.Msac.WriteExpGolomb(absDc - 15);
            culLevel += absDc;
        }

        for (int i = 1; i <= eob; i++)
        {
            int q = e.QCoeff[scan[i]];
            if (q == 0) continue;
            e.Msac.WriteBoolEqui(q < 0 ? 1 : 0);
            int absC = Math.Abs(q);
            if (absC >= 15) e.Msac.WriteExpGolomb(absC - 15);
            culLevel += absC;
        }

        return (byte)(Math.Min(culLevel, 63) | dcSignLevel);
    }

    private static int GetLoCtx2d(ReadOnlySpan<byte> levels, int lvOff, int lvStride, int loCtxBase, int x, int y, out int hiMag)
    {
        int mag = levels[lvOff + 1] + levels[lvOff + lvStride] + levels[lvOff + lvStride + 1];
        hiMag = mag;
        mag += levels[lvOff + 2] + levels[lvOff + (2 * lvStride)];
        int offset = Av1Tables.LoCtxOffsets[loCtxBase + (Math.Min(y, 4) * 5) + Math.Min(x, 4)];
        return offset + (mag > 512 ? 4 : (mag + 64) >> 7);
    }

    private static void WriteEobBin(Av1MsacEncoder msac, Av1CdfContext cdf, int tx2dSzCtx, int chroma, int eobBin)
    {
        switch (tx2dSzCtx)
        {
            case 0: msac.WriteSymbolAdapt(cdf.EobBin16(chroma, 0), eobBin, 4); break;
            case 1: msac.WriteSymbolAdapt(cdf.EobBin32(chroma, 0), eobBin, 5); break;
            case 2: msac.WriteSymbolAdapt(cdf.EobBin64(chroma, 0), eobBin, 6); break;
            case 3: msac.WriteSymbolAdapt(cdf.EobBin128(chroma, 0), eobBin, 7); break;
            case 4: msac.WriteSymbolAdapt(cdf.EobBin256(chroma, 0), eobBin, 8); break;
            case 5: msac.WriteSymbolAdapt(cdf.EobBin512(chroma), eobBin, 9); break;
            default: msac.WriteSymbolAdapt(cdf.EobBin1024(chroma), eobBin, 10); break;
        }
    }

    private static uint GatherLeftPartitionProb(ReadOnlySpan<ushort> c, Av1BlockLevel bl)
    {
        uint outP = (uint)(c[(int)Av1Partition.Horz - 1] - c[(int)Av1Partition.Horz]);
        outP += (uint)(c[(int)Av1Partition.Split - 1] - c[(int)Av1Partition.VertA]);
        if (bl != Av1BlockLevel.Level128)
            outP += (uint)(c[(int)Av1Partition.Horz4 - 1] - c[(int)Av1Partition.Horz4]);
        return outP;
    }

    private static uint GatherTopPartitionProb(ReadOnlySpan<ushort> c, Av1BlockLevel bl)
    {
        uint outP = (uint)(c[(int)Av1Partition.Vert - 1] - c[(int)Av1Partition.HorzA]);
        outP += c[(int)Av1Partition.VertA - 1];
        if (bl != Av1BlockLevel.Level128)
            outP += (uint)(c[(int)Av1Partition.Vert4 - 1] - c[(int)Av1Partition.VertB]);
        return outP;
    }
}

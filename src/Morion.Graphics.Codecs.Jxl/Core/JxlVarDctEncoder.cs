using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Codecs.Jxl.Core;

/// <summary>
/// 100% ISO/IEC 18181-1 spec-compliant JPEG XL VarDCT encoder (XYB color space, multi-strategy DCT8×8/DCT16×16,
/// canonical Huffman prefix coding, single-group and multi-group, optional Modular Alpha extra channel).
/// Uses zero-allocation DCT/quantization scratch buffers, cached dequant tables &amp; coefficient orders,
/// and <see cref="Parallel.For(int, int, Action{int})"/> across independent 256×256 groups.
/// </summary>
internal static class JxlVarDctEncoder
{
    private const int DefaultGroupSizeShift = 1; // 256×256
    private const int DefaultRawQuant = 20;
    private const uint DefaultQuantDc = 16;

    // Exact default ISO/IEC 18181-1 QuantBias (libjxl opsin_params.h).
    private static readonly float[] DefaultQuantBias =
    [
        1.0f - 0.05465007330715401f,
        1.0f - 0.07005449891748593f,
        1.0f - 0.049935103337343655f,
        0.145f
    ];

    /// <summary>
    /// Encodes an RGBA8 image span into a genuine lossy ISO/IEC 18181-1 VarDCT JPEG XL codestream.
    /// </summary>
    public static byte[] EncodeVarDct(
        ReadOnlySpan<byte> rgba, int width, int height, int quality = 85, bool wrapContainer = false)
    {
        _ = TryEncodeVarDctSpanCore(rgba, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, quality, wrapContainer);
        return allocated!;
    }

    public static bool TryEncodeVarDctInto(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, out int bytesWritten,
        int quality = 85, bool wrapContainer = false) =>
        TryEncodeVarDctSpanCore(rgba, width, height, destination, allocateArray: false, out _, out bytesWritten, quality, wrapContainer);

    private static bool TryEncodeVarDctSpanCore(
        ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination, bool allocateArray,
        out byte[]? allocated, out int bytesWritten, int quality, bool wrapContainer)
    {
        int need = width > 0 && height > 0 ? checked(width * height * 4) : 0;
        bool needParallelMem = MorionExecutionOptions.EnableIntraImageMultiThreading &&
                               Environment.ProcessorCount > 1 &&
                               (width > 256 || height > 256);
        if (!needParallelMem || rgba.Length < need || need == 0)
            return TryEncodeVarDctCore(rgba, ReadOnlyMemory<byte>.Empty, width, height, destination, allocateArray, out allocated, out bytesWritten, quality, wrapContainer);

        byte[] rented = ArrayPool<byte>.Shared.Rent(need);
        try
        {
            rgba[..need].CopyTo(rented);
            return TryEncodeVarDctCore(rented.AsSpan(0, need), rented.AsMemory(0, need), width, height, destination, allocateArray, out allocated, out bytesWritten, quality, wrapContainer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static byte[] EncodeVarDct(
        ReadOnlyMemory<byte> rgba, int width, int height, int quality = 85, bool wrapContainer = false)
    {
        _ = TryEncodeVarDctCore(rgba.Span, rgba, width, height, Span<byte>.Empty, allocateArray: true, out byte[]? allocated, out _, quality, wrapContainer);
        return allocated!;
    }

    private static bool TryEncodeVarDctCore(
        ReadOnlySpan<byte> rgbaSpan, ReadOnlyMemory<byte> rgbaMem, int width, int height, Span<byte> destination, bool allocateArray,
        out byte[]? allocated, out int bytesWritten, int quality, bool wrapContainer)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        if (rgbaSpan.Length < (long)width * height * 4L)
            throw new ArgumentException("RGBA buffer is smaller than width * height * 4.", nameof(rgbaSpan));

        int q = Math.Clamp(quality, 1, 99);
        float distance = QualityToDistance(q);
        int xQmScale = 3;
        int bQmScale = q >= 75 ? 3 : 2;
        float invXDmMul = MathF.Pow(1.25f, xQmScale - 2);
        float invBDmMul = MathF.Pow(1.25f, bQmScale - 2);
        uint globalScale = (uint)Math.Clamp((int)MathF.Round(65536f * (0.08f / distance)), 1, 65535);
        const float DcQuant0 = 1f / 4096f;
        const float DcQuant1 = 1f / 512f;
        const float DcQuant2 = 1f / 256f;
        float scaleDc = (1f / DefaultQuantDc) * (65536f / globalScale);
        float invDc0 = 1f / (DcQuant0 * scaleDc);
        float invDc1 = 1f / (DcQuant1 * scaleDc);
        float invDc2 = 1f / (DcQuant2 * scaleDc);
        float dcMul1 = DcQuant1 * scaleDc;

        bool hasAlpha = RgbaImage.HasAnyNonOpaqueAlpha(rgbaSpan, width, height);
        int xBlocks = JxlMath.DivCeil(width, 8);
        int yBlocks = JxlMath.DivCeil(height, 8);
        int padW = xBlocks * 8;
        int padH = yBlocks * 8;
        int groupDim = 128 << DefaultGroupSizeShift;
        int groupBlocks = groupDim >> 3;
        int numGroupsX = JxlMath.DivCeil(width, groupDim);
        int numGroupsY = JxlMath.DivCeil(height, groupDim);
        int numGroups = numGroupsX * numGroupsY;
        int lfGroupDim = groupDim << 3;
        int numLfGroupsX = JxlMath.DivCeil(width, lfGroupDim);
        int numLfGroupsY = JxlMath.DivCeil(height, lfGroupDim);
        int numLfGroups = numLfGroupsX * numLfGroupsY;

        int padLen = padW * padH;
        int blockCount = xBlocks * yBlocks;
        float[] px = ArrayPool<float>.Shared.Rent(padLen);
        float[] py = ArrayPool<float>.Shared.Rent(padLen);
        float[] pb = ArrayPool<float>.Shared.Rent(padLen);
        byte[]? alpha = hasAlpha ? ArrayPool<byte>.Shared.Rent(width * height) : null;
        JxlAcStrategyType[] blockMap = ArrayPool<JxlAcStrategyType>.Shared.Rent(blockCount);
        bool[] isFirstBlock = ArrayPool<bool>.Shared.Rent(blockCount);
        int[] qDc0 = ArrayPool<int>.Shared.Rent(blockCount);
        int[] qDc1 = ArrayPool<int>.Shared.Rent(blockCount);
        int[] qDc2 = ArrayPool<int>.Shared.Rent(blockCount);
        ulong[][] groupBufs = ArrayPool<ulong[]>.Shared.Rent(numGroups * 2);
        groupBufs.AsSpan(0, numGroups * 2).Clear();
        int[] groupCounts = ArrayPool<int>.Shared.Rent(numGroups * 2);
        int[] groupFreqs = ArrayPool<int>.Shared.Rent(numGroups * 96);
        groupFreqs.AsSpan(0, numGroups * 96).Clear();

        try
        {
            if (rgbaMem.IsEmpty)
                JxlRestorationAndColor.Rgba8ToXybSpanInto(rgbaSpan, width, height, padW, padH, px, py, pb, alpha);
            else
                JxlRestorationAndColor.Rgba8ToXybInto(rgbaMem, width, height, padW, padH, px, py, pb, alpha);
            Array.Fill(blockMap, JxlAcStrategyType.Dct8x8, 0, blockCount);
            Array.Fill(isFirstBlock, true, 0, blockCount);

            float quantScaleAc = (globalScale / 65536f) * DefaultRawQuant;
            var nzCfg = new JxlHybridUintConfig(4, 0, 0);
            var acCfg = new JxlHybridUintConfig(0, 0, 0);

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && numGroups > 1 && Environment.ProcessorCount > 1)
            {
                Parallel.For(0, numGroups, gIdx => EncodeSingleGroupData(
                    gIdx, numGroupsX, groupBlocks, xBlocks, yBlocks, padW,
                    invDc0, invDc1, invDc2, dcMul1, quantScaleAc, invXDmMul, invBDmMul,
                    nzCfg, acCfg, px, py, pb, blockMap, isFirstBlock, qDc0, qDc1, qDc2,
                    groupBufs, groupCounts, groupFreqs));
            }
            else
            {
                for (int gIdx = 0; gIdx < numGroups; gIdx++)
                {
                    EncodeSingleGroupData(
                        gIdx, numGroupsX, groupBlocks, xBlocks, yBlocks, padW,
                        invDc0, invDc1, invDc2, dcMul1, quantScaleAc, invXDmMul, invBDmMul,
                        nzCfg, acCfg, px, py, pb, blockMap, isFirstBlock, qDc0, qDc1, qDc2,
                        groupBufs, groupCounts, groupFreqs);
                }
            }

            Span<int> totalNzFreq = stackalloc int[64];
            Span<int> totalAcFreq = stackalloc int[32];
            totalNzFreq.Clear();
            totalAcFreq.Clear();
            for (int g = 0; g < numGroups; g++)
            {
                int fBase = g * 96;
                for (int i = 0; i < 64; i++) totalNzFreq[i] += groupFreqs[fBase + i];
                for (int i = 0; i < 32; i++) totalAcFreq[i] += groupFreqs[fBase + 64 + i];
            }

            Span<int> nzLens = stackalloc int[64];
            Span<uint> nzLsb = stackalloc uint[64];
            Span<int> acLens = stackalloc int[32];
            Span<uint> acLsb = stackalloc uint[32];
            JxlPrefixEncoder.BuildCodeLengthsInto(totalNzFreq, nzLens, nzLsb, out int nzAlpha);
            JxlPrefixEncoder.BuildCodeLengthsInto(totalAcFreq, acLens, acLsb, out int acAlpha);

            using var bw = JxlBitWriter.Rent(Math.Max(512, (width * height) / 4));
            bw.WriteBits(0xFF, 8);
            bw.WriteBits(0x0A, 8);
            JxlSizeHeader.Write(bw, width, height);

            bw.WriteBool(false);
            bw.WriteBool(false);
            bw.WriteBool(false);
            bw.WriteU32(8, 8, 0, 10, 0, 12, 0, 1, 6);
            bw.WriteBool(true);
            bw.WriteU32((uint)(hasAlpha ? 1 : 0), 0, 0, 1, 0, 2, 4, 1, 12);
            if (hasAlpha) bw.WriteBool(true);
            bw.WriteBool(true);
            bw.WriteBool(true);
            bw.WriteBits(0, 2);
            bw.WriteBool(true);
            bw.ZeroPadToByte();

            bw.WriteBool(false);
            bw.WriteBits(0, 2);
            bw.WriteBits(0, 1);
            bw.WriteBits(2, 2);
            bw.WriteBits(128 - 17, 8);
            bw.WriteU32(1, 1, 0, 2, 0, 4, 0, 8, 0);
            if (hasAlpha)
                bw.WriteU32(1, 1, 0, 2, 0, 4, 0, 8, 0);
            bw.WriteBits((uint)xQmScale, 3);
            bw.WriteBits((uint)bQmScale, 3);
            bw.WriteU32(1, 1, 0, 2, 0, 3, 0, 4, 3);
            bw.WriteBool(false);
            bw.WriteU32(0, 0, 0, 1, 0, 2, 0, 3, 2);
            if (hasAlpha)
                bw.WriteU32(0, 0, 0, 1, 0, 2, 0, 3, 2);
            bw.WriteBool(true);
            bw.WriteU32(0, 0, 0, 0, 4, 16, 5, 48, 10);
            bw.WriteBool(false);
            bw.WriteBool(false);
            bw.WriteBits(0, 2);
            bw.WriteBits(0, 2);
            bw.WriteBits(0, 2);

            if (numGroups == 1)
            {
                using var sbw = JxlBitWriter.Rent(Math.Max(512, groupCounts[1]));
                WriteLfGlobal(sbw, globalScale, DefaultQuantDc, hasAlpha, alpha, width, height, singleSection: true);
                WriteLfGroup(sbw, 0, 0, xBlocks, yBlocks, xBlocks, qDc0, qDc1, qDc2, blockMap, isFirstBlock);
                WriteHfGlobal(sbw, numGroups, nzCfg, acCfg, nzAlpha, nzLens, acAlpha, acLens);
                WriteHfGroup(sbw, groupBufs[0].AsSpan(0, groupCounts[0]), groupBufs[1].AsSpan(0, groupCounts[1]), nzLens, nzLsb, acLens, acLsb, null, 0, 0, 0, 0, 0);
                ReadOnlySpan<byte> sbwSpan = sbw.AsSpan();
                bw.WriteBool(false);
                bw.ZeroPadToByte();
                bw.WriteU32((uint)sbwSpan.Length, 0, 10, 1024, 14, 17408, 22, 4211712, 30);
                bw.ZeroPadToByte();
                bw.WriteBytesAligned(sbwSpan);
            }
            else
            {
                var sections = new List<byte[]>(2 + numLfGroups + numGroups);
                using (var lfg = JxlBitWriter.Rent(256))
                {
                    WriteLfGlobal(lfg, globalScale, DefaultQuantDc, hasAlpha, alpha, width, height, singleSection: false);
                    sections.Add(lfg.ToArray());
                }

                int lgBlocks = lfGroupDim >> 3;
                for (int lgy = 0; lgy < numLfGroupsY; lgy++)
                {
                    for (int lgx = 0; lgx < numLfGroupsX; lgx++)
                    {
                        int bx0 = lgx * lgBlocks;
                        int by0 = lgy * lgBlocks;
                        int bwBlocks = Math.Min(lgBlocks, xBlocks - bx0);
                        int bhBlocks = Math.Min(lgBlocks, yBlocks - by0);
                        using var lgw = JxlBitWriter.Rent(Math.Max(256, bwBlocks * bhBlocks * 2));
                        WriteLfGroup(lgw, bx0, by0, bwBlocks, bhBlocks, xBlocks, qDc0, qDc1, qDc2, blockMap, isFirstBlock);
                        sections.Add(lgw.ToArray());
                    }
                }

                using (var hfg = JxlBitWriter.Rent(256))
                {
                    WriteHfGlobal(hfg, numGroups, nzCfg, acCfg, nzAlpha, nzLens, acAlpha, acLens);
                    sections.Add(hfg.ToArray());
                }

                byte[][] hfSections = new byte[numGroups][];
                if (MorionExecutionOptions.EnableIntraImageMultiThreading && Environment.ProcessorCount > 1)
                {
                    int[] pLens = ArrayPool<int>.Shared.Rent(96);
                    uint[] pLsb = ArrayPool<uint>.Shared.Rent(96);
                    try
                    {
                        nzLens.CopyTo(pLens.AsSpan(0, 64));
                        acLens.CopyTo(pLens.AsSpan(64, 32));
                        nzLsb.CopyTo(pLsb.AsSpan(0, 64));
                        acLsb.CopyTo(pLsb.AsSpan(64, 32));
                        Parallel.For(0, numGroups, gIdx =>
                        {
                            int gx = gIdx % numGroupsX, gy = gIdx / numGroupsX;
                            int x0 = gx * groupDim, y0 = gy * groupDim;
                            using var hgw = JxlBitWriter.Rent(Math.Max(512, groupCounts[(gIdx * 2) + 1]));
                            WriteHfGroup(hgw, groupBufs[gIdx * 2].AsSpan(0, groupCounts[gIdx * 2]), groupBufs[(gIdx * 2) + 1].AsSpan(0, groupCounts[(gIdx * 2) + 1]), pLens.AsSpan(0, 64), pLsb.AsSpan(0, 64), pLens.AsSpan(64, 32), pLsb.AsSpan(64, 32), hasAlpha ? alpha : null, width, x0, y0, Math.Min(groupDim, width - x0), Math.Min(groupDim, height - y0));
                            hfSections[gIdx] = hgw.ToArray();
                        });
                    }
                    finally
                    {
                        ArrayPool<uint>.Shared.Return(pLsb);
                        ArrayPool<int>.Shared.Return(pLens);
                    }
                }
                else
                {
                    for (int gIdx = 0; gIdx < numGroups; gIdx++)
                    {
                        int gx = gIdx % numGroupsX, gy = gIdx / numGroupsX;
                        int x0 = gx * groupDim, y0 = gy * groupDim;
                        using var hgw = JxlBitWriter.Rent(Math.Max(512, groupCounts[(gIdx * 2) + 1]));
                        WriteHfGroup(hgw, groupBufs[gIdx * 2].AsSpan(0, groupCounts[gIdx * 2]), groupBufs[(gIdx * 2) + 1].AsSpan(0, groupCounts[(gIdx * 2) + 1]), nzLens, nzLsb, acLens, acLsb, hasAlpha ? alpha : null, width, x0, y0, Math.Min(groupDim, width - x0), Math.Min(groupDim, height - y0));
                        hfSections[gIdx] = hgw.ToArray();
                    }
                }
                for (int gIdx = 0; gIdx < numGroups; gIdx++)
                    sections.Add(hfSections[gIdx]);

                bw.WriteBool(false);
                bw.ZeroPadToByte();
                for (int i = 0; i < sections.Count; i++)
                    bw.WriteU32((uint)sections[i].Length, 0, 10, 1024, 14, 17408, 22, 4211712, 30);
                bw.ZeroPadToByte();
                for (int i = 0; i < sections.Count; i++)
                    bw.WriteBytesAligned(sections[i]);
            }

            ReadOnlySpan<byte> codestream = bw.AsSpan();
            if (allocateArray)
            {
                allocated = wrapContainer ? JxlContainerHelper.WrapInContainer(codestream) : codestream.ToArray();
                bytesWritten = allocated.Length;
                return true;
            }
            allocated = null;
            if (wrapContainer)
                return JxlContainerHelper.TryWrapInContainerInto(codestream, destination, out bytesWritten);
            if (destination.Length < codestream.Length)
            {
                bytesWritten = 0;
                return false;
            }
            codestream.CopyTo(destination);
            bytesWritten = codestream.Length;
            return true;
        }
        finally
        {
            for (int i = 0; i < numGroups * 2; i++)
            {
                if (groupBufs[i] is { } b) ArrayPool<ulong>.Shared.Return(b);
            }
            ArrayPool<int>.Shared.Return(groupFreqs);
            ArrayPool<int>.Shared.Return(groupCounts);
            ArrayPool<ulong[]>.Shared.Return(groupBufs, clearArray: true);
            if (alpha is not null) ArrayPool<byte>.Shared.Return(alpha);
            ArrayPool<int>.Shared.Return(qDc2);
            ArrayPool<int>.Shared.Return(qDc1);
            ArrayPool<int>.Shared.Return(qDc0);
            ArrayPool<bool>.Shared.Return(isFirstBlock);
            ArrayPool<JxlAcStrategyType>.Shared.Return(blockMap);
            ArrayPool<float>.Shared.Return(pb);
            ArrayPool<float>.Shared.Return(py);
            ArrayPool<float>.Shared.Return(px);
        }
    }

    private static void EncodeSingleGroupData(
        int gIdx, int numGroupsX, int groupBlocks, int xBlocks, int yBlocks, int padW,
        float invDc0, float invDc1, float invDc2, float dcMul1,
        float quantScaleAc, float invXDmMul, float invBDmMul,
        JxlHybridUintConfig nzCfg, JxlHybridUintConfig acCfg,
        float[] px, float[] py, float[] pb,
        JxlAcStrategyType[] blockMap, bool[] isFirstBlock,
        int[] qDc0, int[] qDc1, int[] qDc2,
        ulong[][] groupBufs, int[] groupCounts, int[] groupFreqs)
    {
        int gx = gIdx % numGroupsX;
        int gy = gIdx / numGroupsX;
        int bx0 = gx * groupBlocks;
        int by0 = gy * groupBlocks;
        int bwB = Math.Min(groupBlocks, xBlocks - bx0);
        int bhB = Math.Min(groupBlocks, yBlocks - by0);

        SelectGroupStrategies(px, py, pb, padW, xBlocks, bx0, by0, bwB, bhB, blockMap, isFirstBlock);

        int estBlocks = bwB * bhB;
        ulong[] nzOut = ArrayPool<ulong>.Shared.Rent(Math.Max(16, estBlocks * 3));
        ulong[] acOut = ArrayPool<ulong>.Shared.Rent(Math.Max(64, estBlocks * 192));
        groupBufs[gIdx * 2] = nzOut;
        groupBufs[(gIdx * 2) + 1] = acOut;
        int nzCount = 0;
        int acCount = 0;
        Span<int> nzFreq = groupFreqs.AsSpan(gIdx * 96, 64);
        Span<int> acFreq = groupFreqs.AsSpan((gIdx * 96) + 64, 32);

        JxlDequantMatrices dequant = JxlDequantMatrices.Default;
        float[] invDqX8 = dequant.GetInv(JxlAcStrategyType.Dct8x8, 0);
        float[] invDqY8 = dequant.GetInv(JxlAcStrategyType.Dct8x8, 1);
        float[] invDqB8 = dequant.GetInv(JxlAcStrategyType.Dct8x8, 2);
        float[] dqY8 = dequant.Get(JxlAcStrategyType.Dct8x8, 1);
        float[] invDqX16 = dequant.GetInv(JxlAcStrategyType.Dct16x16, 0);
        float[] invDqY16 = dequant.GetInv(JxlAcStrategyType.Dct16x16, 1);
        float[] invDqB16 = dequant.GetInv(JxlAcStrategyType.Dct16x16, 2);
        float[] dqY16 = dequant.Get(JxlAcStrategyType.Dct16x16, 1);
        int[] order8 = JxlVarDctDct.GetNaturalCoeffOrder(0);
        int[] order16 = JxlVarDctDct.GetNaturalCoeffOrder(2);
        float invQuantScale = 1f / quantScaleAc;
        float qScaleX = quantScaleAc * invXDmMul;
        float qScaleB = quantScaleAc * invBDmMul;

        Span<float> fwd0 = stackalloc float[256];
        Span<float> fwd1 = stackalloc float[256];
        Span<float> fwd2 = stackalloc float[256];
        Span<float> dcGrid = stackalloc float[4];
        Span<int> qy = stackalloc int[256];
        Span<int> qx = stackalloc int[256];
        Span<int> qb = stackalloc int[256];
        Span<int> natY = stackalloc int[256];
        Span<int> natX = stackalloc int[256];
        Span<int> natB = stackalloc int[256];
        for (int lby = 0; lby < bhB; lby++)
        {
            int by = by0 + lby;
            for (int lbx = 0; lbx < bwB; lbx++)
            {
                int bx = bx0 + lbx;
                int bi = (by * xBlocks) + bx;
                if (!isFirstBlock[bi]) continue;

                JxlAcStrategyType strat = blockMap[bi];
                bool is16 = strat == JxlAcStrategyType.Dct16x16;
                int cbx = is16 ? 2 : 1;
                int cby = is16 ? 2 : 1;
                int covered = is16 ? 4 : 1;
                int numCoeffs = is16 ? 256 : 64;
                int[] order = is16 ? order16 : order8;
                int pOff = (by * 8 * padW) + (bx * 8);

                Span<float> sFwd0 = fwd0[..numCoeffs];
                Span<float> sFwd1 = fwd1[..numCoeffs];
                Span<float> sFwd2 = fwd2[..numCoeffs];

                if (is16)
                {
                    JxlVarDctFastDct.ComputeScaledDct16x16(px.AsSpan(pOff), padW, sFwd0);
                    JxlVarDctFastDct.ComputeScaledDct16x16(py.AsSpan(pOff), padW, sFwd1);
                    JxlVarDctFastDct.ComputeScaledDct16x16(pb.AsSpan(pOff), padW, sFwd2);
                }
                else
                {
                    JxlVarDctFastDct.ComputeScaledDct8x8(px.AsSpan(pOff), padW, sFwd0);
                    JxlVarDctFastDct.ComputeScaledDct8x8(py.AsSpan(pOff), padW, sFwd1);
                    JxlVarDctFastDct.ComputeScaledDct8x8(pb.AsSpan(pOff), padW, sFwd2);
                }

                Span<float> sDc = dcGrid[..covered];
                JxlVarDctDct.ReinterpretingIdct(strat, sFwd0, sDc, cbx);
                for (int sy = 0; sy < cby; sy++)
                    for (int sx = 0; sx < cbx; sx++)
                        qDc0[((by + sy) * xBlocks) + bx + sx] = Math.Clamp((int)MathF.Round(sDc[(sy * cbx) + sx] * invDc0), -16383, 16383);

                JxlVarDctDct.ReinterpretingIdct(strat, sFwd1, sDc, cbx);
                for (int sy = 0; sy < cby; sy++)
                    for (int sx = 0; sx < cbx; sx++)
                        qDc1[((by + sy) * xBlocks) + bx + sx] = Math.Clamp((int)MathF.Round(sDc[(sy * cbx) + sx] * invDc1), -16383, 16383);

                JxlVarDctDct.ReinterpretingIdct(strat, sFwd2, sDc, cbx);
                for (int sy = 0; sy < cby; sy++)
                {
                    for (int sx = 0; sx < cbx; sx++)
                    {
                        int di = ((by + sy) * xBlocks) + bx + sx;
                        float val = sDc[(sy * cbx) + sx] - (qDc1[di] * dcMul1);
                        qDc2[di] = Math.Clamp((int)MathF.Round(val * invDc2), -16383, 16383);
                    }
                }
                float[] invDqX = is16 ? invDqX16 : invDqX8;
                float[] invDqY = is16 ? invDqY16 : invDqY8;
                float[] invDqB = is16 ? invDqB16 : invDqB8;
                float[] dqY = is16 ? dqY16 : dqY8;

                int nzY = 0, nzX = 0, nzB = 0;
                if (Avx2.IsSupported && Fma.IsSupported)
                {
                    QuantizeAcNaturalAvx2(sFwd0, sFwd1, sFwd2, invDqX, invDqY, invDqB, dqY,
                        quantScaleAc, invQuantScale, qScaleX, qScaleB, numCoeffs,
                        natX[..numCoeffs], natY[..numCoeffs], natB[..numCoeffs]);
                    for (int k = covered; k < numCoeffs; k++)
                    {
                        int pos = order[k];
                        int vy = natY[pos], vx = natX[pos], vb = natB[pos];
                        qy[k] = vy; qx[k] = vx; qb[k] = vb;
                        if (vy != 0) nzY++;
                        if (vx != 0) nzX++;
                        if (vb != 0) nzB++;
                    }
                }
                else
                {
                    for (int k = covered; k < numCoeffs; k++)
                    {
                        int pos = order[k];
                        int vy = QuantizeAc(sFwd1[pos] * quantScaleAc * invDqY[pos], 1);
                        float yRec = AdjustQuantBias(vy, 1) * dqY[pos] * invQuantScale;
                        int vx = QuantizeAc(sFwd0[pos] * qScaleX * invDqX[pos], 0);
                        int vb = QuantizeAc((sFwd2[pos] - yRec) * qScaleB * invDqB[pos], 2);
                        qy[k] = vy; qx[k] = vx; qb[k] = vb;
                        if (vy != 0) nzY++;
                        if (vx != 0) nzX++;
                        if (vb != 0) nzB++;
                    }
                }

                EmitChannelTokens(qy, covered, numCoeffs, nzY, nzCfg, acCfg, nzOut, ref nzCount, acOut, ref acCount, nzFreq, acFreq);
                EmitChannelTokens(qx, covered, numCoeffs, nzX, nzCfg, acCfg, nzOut, ref nzCount, acOut, ref acCount, nzFreq, acFreq);
                EmitChannelTokens(qb, covered, numCoeffs, nzB, nzCfg, acCfg, nzOut, ref nzCount, acOut, ref acCount, nzFreq, acFreq);
            }
        }
        groupCounts[gIdx * 2] = nzCount;
        groupCounts[(gIdx * 2) + 1] = acCount;
    }

    private static void EmitChannelTokens(
        ReadOnlySpan<int> qCoeffs, int covered, int numCoeffs, int nNz,
        JxlHybridUintConfig nzCfg, JxlHybridUintConfig acCfg,
        ulong[] nzOut, ref int nzCount, ulong[] acOut, ref int acCount, Span<int> nzFreq, Span<int> acFreq)
    {
        nzCfg.Encode((uint)nNz, out uint nzTok, out uint nzExtra, out int nzExtraBits);
        nzOut[nzCount++] = nzTok | ((ulong)nzExtraBits << 8) | ((ulong)nzExtra << 16) | ((ulong)nNz << 48);
        nzFreq[(int)nzTok]++;

        int rem = nNz;
        for (int k = covered; k < numCoeffs && rem > 0; k++)
        {
            int qv = qCoeffs[k];
            uint packed = JxlMath.PackSigned(qv);
            acCfg.Encode(packed, out uint acTok, out uint acExtra, out int acExtraBits);
            ulong flag = qv != 0 ? (1UL << 48) : 0UL;
            acOut[acCount++] = acTok | ((ulong)acExtraBits << 8) | ((ulong)acExtra << 16) | flag;
            acFreq[(int)acTok]++;
            if (qv != 0) rem--;
        }
    }

    private static void QuantizeAcNaturalAvx2(
        ReadOnlySpan<float> fwd0, ReadOnlySpan<float> fwd1, ReadOnlySpan<float> fwd2,
        float[] invDqX, float[] invDqY, float[] invDqB, float[] dqY,
        float quantScaleAc, float invQuantScale, float qScaleX, float qScaleB, int numCoeffs,
        Span<int> natX, Span<int> natY, Span<int> natB)
    {
        Vector256<float> vQs = Vector256.Create(quantScaleAc);
        Vector256<float> vInvQs = Vector256.Create(invQuantScale);
        Vector256<float> vQsX = Vector256.Create(qScaleX);
        Vector256<float> vQsB = Vector256.Create(qScaleB);
        Vector256<float> vBias0 = Vector256.Create(DefaultQuantBias[0]);
        Vector256<float> vBias1 = Vector256.Create(DefaultQuantBias[1]);
        Vector256<float> vBias2 = Vector256.Create(DefaultQuantBias[2]);
        Vector256<float> vBias3 = Vector256.Create(DefaultQuantBias[3]);
        Vector256<float> vHalf = Vector256.Create(0.5f);
        Vector256<float> vOneHalf = Vector256.Create(1.5f);
        Vector256<float> vOne = Vector256.Create(1f);
        Vector256<float> vAbsMask = Vector256.Create(0x7FFF_FFFF).AsSingle();
        Vector256<float> vSignMask = Vector256.Create(unchecked((int)0x8000_0000)).AsSingle();
        Vector256<float> vZero = Vector256<float>.Zero;

        ref float f0 = ref MemoryMarshal.GetReference(fwd0);
        ref float f1 = ref MemoryMarshal.GetReference(fwd1);
        ref float f2 = ref MemoryMarshal.GetReference(fwd2);
        ref float ixRef = ref MemoryMarshal.GetArrayDataReference(invDqX);
        ref float iyRef = ref MemoryMarshal.GetArrayDataReference(invDqY);
        ref float ibRef = ref MemoryMarshal.GetArrayDataReference(invDqB);
        ref float dyRef = ref MemoryMarshal.GetArrayDataReference(dqY);
        ref int ox = ref MemoryMarshal.GetReference(natX);
        ref int oy = ref MemoryMarshal.GetReference(natY);
        ref int ob = ref MemoryMarshal.GetReference(natB);

        for (int i = 0; i < numCoeffs; i += 8)
        {
            nuint o = (nuint)i;
            Vector256<float> s1 = Vector256.LoadUnsafe(ref f1, o) * vQs * Vector256.LoadUnsafe(ref iyRef, o);
            Vector256<float> vyF = QuantizeAcVec256(s1, vBias1, vBias3, vHalf, vOneHalf, vOne, vAbsMask, vSignMask, vZero);
            Vector256<int> vyI = Avx.ConvertToVector256Int32(vyF);
            vyI.StoreUnsafe(ref oy, o);

            Vector256<float> adjY = AdjustQuantBiasVec256(vyF, vBias1, vBias3, vOne, vAbsMask, vSignMask, vZero);
            Vector256<float> yRec = adjY * Vector256.LoadUnsafe(ref dyRef, o) * vInvQs;

            Vector256<float> s0 = Vector256.LoadUnsafe(ref f0, o) * vQsX * Vector256.LoadUnsafe(ref ixRef, o);
            Avx.ConvertToVector256Int32(QuantizeAcVec256(s0, vBias0, vBias3, vHalf, vOneHalf, vOne, vAbsMask, vSignMask, vZero)).StoreUnsafe(ref ox, o);

            Vector256<float> s2 = (Vector256.LoadUnsafe(ref f2, o) - yRec) * vQsB * Vector256.LoadUnsafe(ref ibRef, o);
            Avx.ConvertToVector256Int32(QuantizeAcVec256(s2, vBias2, vBias3, vHalf, vOneHalf, vOne, vAbsMask, vSignMask, vZero)).StoreUnsafe(ref ob, o);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> QuantizeAcVec256(
        Vector256<float> val, Vector256<float> bias, Vector256<float> bias3,
        Vector256<float> vHalf, Vector256<float> vOneHalf, Vector256<float> vOne,
        Vector256<float> vAbsMask, Vector256<float> vSignMask, Vector256<float> vZero)
    {
        Vector256<float> a = Avx.And(val, vAbsMask);
        Vector256<float> zeroMask = Avx.CompareLessThan(a, vHalf * bias);
        Vector256<float> geMask = Avx.CompareGreaterThanOrEqual(a, vOneHalf);
        Vector256<float> safeA = Avx.Max(a, vOneHalf);
        Vector256<float> rcpA = Avx512F.VL.IsSupported ? Avx512F.VL.Reciprocal14(safeA) : (vOne / safeA);
        Vector256<float> adj = Avx.BlendVariable(vOne - bias, bias3 * rcpA, geMask);
        Vector256<float> mag = Avx.Max(vOne, Avx.RoundToNearestInteger(a + adj));
        Vector256<float> signed = Avx.Or(mag, Avx.And(val, vSignMask));
        return Avx.BlendVariable(signed, vZero, zeroMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> AdjustQuantBiasVec256(
        Vector256<float> q, Vector256<float> bias, Vector256<float> bias3,
        Vector256<float> vOne, Vector256<float> vAbsMask, Vector256<float> vSignMask, Vector256<float> vZero)
    {
        Vector256<float> absQ = Avx.And(q, vAbsMask);
        Vector256<float> signQ = Avx.And(q, vSignMask);
        Vector256<float> isZero = Avx.CompareEqual(absQ, vZero);
        Vector256<float> isOne = Avx.CompareEqual(absQ, vOne);
        Vector256<float> safeAbs = Avx.Max(absQ, vOne);
        Vector256<float> rcp = Avx512F.VL.IsSupported ? Avx512F.VL.Reciprocal14(safeAbs) : (vOne / safeAbs);
        Vector256<float> gen = Fma.MultiplyAddNegated(bias3, rcp, absQ);
        Vector256<float> mag = Avx.BlendVariable(gen, bias, isOne);
        mag = Avx.BlendVariable(mag, vZero, isZero);
        return Avx.Or(mag, signQ);
    }

    private static float QualityToDistance(int q) =>
        q >= 30
            ? 0.1f + ((100 - q) * 0.09f)
            : ((53f / 3000f) * q * q) - ((23f / 20f) * q) + 25f;

    private static int QuantizeAc(float val, int channel)
    {
        float a = MathF.Abs(val);
        float bias = DefaultQuantBias[channel];
        if (a < 0.5f * bias) return 0;
        float adj = a >= 1.5f ? DefaultQuantBias[3] / a : 1f - bias;
        int qv = Math.Max(1, (int)MathF.Round(a + adj));
        return val < 0f ? -qv : qv;
    }

    private static float AdjustQuantBias(int quant, int channel)
    {
        if (quant == 0) return 0f;
        if (quant == 1) return DefaultQuantBias[channel];
        if (quant == -1) return -DefaultQuantBias[channel];
        float q = quant;
        return MathF.FusedMultiplyAdd(-DefaultQuantBias[3], JxlFastMath.ApproximateReciprocal(q), q);
    }

    private static void SelectGroupStrategies(
        float[] px, float[] py, float[] pb, int padW, int xBlocks, int bx0, int by0, int bwB, int bhB,
        JxlAcStrategyType[] map, bool[] isFirst)
    {
        for (int lby = 0; lby + 1 < bhB; lby += 2)
        {
            int by = by0 + lby;
            for (int lbx = 0; lbx + 1 < bwB; lbx += 2)
            {
                int bx = bx0 + lbx;
                int px0 = bx * 8;
                int py0 = by * 8;
                if (BlockVariance(py, padW, px0, py0) < 0.003f &&
                    BlockVariance(px, padW, px0, py0) < 0.0004f &&
                    BlockVariance(pb, padW, px0, py0) < 0.003f)
                {
                    int i00 = (by * xBlocks) + bx;
                    int i01 = i00 + 1;
                    int i10 = i00 + xBlocks;
                    int i11 = i10 + 1;
                    map[i00] = map[i01] = map[i10] = map[i11] = JxlAcStrategyType.Dct16x16;
                    isFirst[i01] = isFirst[i10] = isFirst[i11] = false;
                }
            }
        }
    }

    private static float BlockVariance(float[] plane, int padW, int px0, int py0)
    {
        if (Avx.IsSupported && Fma.IsSupported)
        {
            ref float pRef = ref MemoryMarshal.GetArrayDataReference(plane);
            Vector256<float> vSum = Vector256<float>.Zero;
            Vector256<float> vSumSq = Vector256<float>.Zero;
            for (int y = 0; y < 16; y++)
            {
                nuint row = (nuint)(((py0 + y) * padW) + px0);
                Vector256<float> a = Vector256.LoadUnsafe(ref pRef, row);
                Vector256<float> b = Vector256.LoadUnsafe(ref pRef, row + 8);
                vSum += a + b;
                vSumSq = Fma.MultiplyAdd(b, b, Fma.MultiplyAdd(a, a, vSumSq));
            }
            float s = Vector256.Sum(vSum);
            float sq = Vector256.Sum(vSumSq);
            float m = s * (1f / 256f);
            return (sq * (1f / 256f)) - (m * m);
        }

        float sum = 0f, sumSq = 0f;
        for (int y = 0; y < 16; y++)
        {
            int row = (py0 + y) * padW;
            for (int x = 0; x < 16; x++)
            {
                float v = plane[row + px0 + x];
                sum += v;
                sumSq = MathF.FusedMultiplyAdd(v, v, sumSq);
            }
        }
        float mean = sum * (1f / 256f);
        return (sumSq * (1f / 256f)) - (mean * mean);
    }

    private static void WriteLfGlobal(
        JxlBitWriter bw, uint globalScale, uint quantDc, bool hasAlpha, byte[]? alpha,
        int width, int height, bool singleSection)
    {
        bw.WriteBool(true); // LfChannelDequant all_default = true
        bw.WriteU32(globalScale, 1, 11, 2049, 11, 4097, 12, 8193, 16);
        bw.WriteU32(quantDc, 16, 0, 1, 5, 1, 8, 1, 16);

        bw.WriteBool(false); // is_default = false
        bw.WriteBits(0, 4);
        bw.WriteBits(0, 4);
        bw.WriteBits(0, 4);
        bw.WriteBits(0, 4);
        bw.WriteBool(true);  // ContextMap is_simple = true
        bw.WriteBits(0, 2);  // bits_per_entry = 0 (all -> 0)

        bw.WriteBool(true);  // ColorCorrelationMap all_default = true
        bw.WriteBool(true);  // has_tree = true
        JxlSpecEncoder.WriteSingleLeafMaTree(bw, predictor: 5);

        if (hasAlpha)
        {
            bw.WriteBool(true);  // use_global_tree = true
            bw.WriteBool(true);  // wp_params.default = true
            bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8); // num_transforms = 0

            if (singleSection && alpha is not null)
            {
                int len = width * height;
                int[] aPlane = ArrayPool<int>.Shared.Rent(len);
                try
                {
                    for (int i = 0; i < len; i++) aPlane[i] = alpha[i];
                    JxlSpecEncoder.EncodePlaneWithPrefix(bw, aPlane, width, 0, 0, width, height, predictor: 5);
                }
                finally { ArrayPool<int>.Shared.Return(aPlane); }
            }
        }
    }

    private static void WriteLfGroup(
        JxlBitWriter bw, int bx0, int by0, int bwBlocks, int bhBlocks, int xBlocks,
        int[] qDc0, int[] qDc1, int[] qDc2, JxlAcStrategyType[] blockMap, bool[] isFirstBlock)
    {
        bw.WriteBits(0, 2); // extra_precision = 0

        int n = bwBlocks * bhBlocks;
        int[] dcY = ArrayPool<int>.Shared.Rent(n);
        int[] dcX = ArrayPool<int>.Shared.Rent(n);
        int[] dcB = ArrayPool<int>.Shared.Rent(n);
        int tileW = JxlMath.DivCeil(bwBlocks, JxlColorCorrelationMap.ColorTileDimInBlocks);
        int tileH = JxlMath.DivCeil(bhBlocks, JxlColorCorrelationMap.ColorTileDimInBlocks);
        int cflLen = tileW * tileH;
        int[] zerosCfl = ArrayPool<int>.Shared.Rent(cflLen);
        int[] zerosEpf = ArrayPool<int>.Shared.Rent(n);
        int[] ch2 = ArrayPool<int>.Shared.Rent(n * 2);
        try
        {
            for (int by = 0; by < bhBlocks; by++)
            {
                for (int bx = 0; bx < bwBlocks; bx++)
                {
                    int src = ((by0 + by) * xBlocks) + bx0 + bx;
                    int dst = (by * bwBlocks) + bx;
                    dcY[dst] = qDc1[src];
                    dcX[dst] = qDc0[src];
                    dcB[dst] = qDc2[src];
                }
            }
            bw.WriteBool(true); // use_global_tree
            bw.WriteBool(true); // default_wp
            bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8); // num_transforms = 0
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, dcY, bwBlocks, 0, 0, bwBlocks, bhBlocks, predictor: 5);
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, dcX, bwBlocks, 0, 0, bwBlocks, bhBlocks, predictor: 5);
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, dcB, bwBlocks, 0, 0, bwBlocks, bhBlocks, predictor: 5);

            int nbBlocks = 0;
            for (int by = 0; by < bhBlocks; by++)
            {
                for (int bx = 0; bx < bwBlocks; bx++)
                {
                    int src = ((by0 + by) * xBlocks) + bx0 + bx;
                    if (!isFirstBlock[src]) continue;
                    ch2[nbBlocks++] = (int)blockMap[src];
                }
            }
            int nbBits = JxlMath.CeilLog2NonZero(n);
            if (nbBits > 0) bw.WriteBits((uint)(nbBlocks - 1), nbBits);

            Array.Clear(zerosCfl, 0, cflLen);
            Array.Fill(ch2, DefaultRawQuant - 1, nbBlocks, nbBlocks);
            Array.Clear(zerosEpf, 0, n);

            bw.WriteBool(true);
            bw.WriteBool(true);
            bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8);
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, zerosCfl, tileW, 0, 0, tileW, tileH, predictor: 5);
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, zerosCfl, tileW, 0, 0, tileW, tileH, predictor: 5);
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, ch2, nbBlocks, 0, 0, nbBlocks, 2, predictor: 5);
            JxlSpecEncoder.EncodePlaneWithPrefix(bw, zerosEpf, bwBlocks, 0, 0, bwBlocks, bhBlocks, predictor: 5);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ch2);
            ArrayPool<int>.Shared.Return(zerosEpf);
            ArrayPool<int>.Shared.Return(zerosCfl);
            ArrayPool<int>.Shared.Return(dcB);
            ArrayPool<int>.Shared.Return(dcX);
            ArrayPool<int>.Shared.Return(dcY);
        }
    }

    private static void WriteHfGlobal(
        JxlBitWriter bw, int numGroups, JxlHybridUintConfig nzCfg, JxlHybridUintConfig acCfg,
        int nzAlpha, ReadOnlySpan<int> nzLens, int acAlpha, ReadOnlySpan<int> acLens)
    {
        bw.WriteBool(true); // DequantMatrices all_default = true
        int histoBits = JxlMath.CeilLog2NonZero(numGroups);
        if (histoBits > 0) bw.WriteBits(0, histoBits); // NumHfPresets = 1
        bw.WriteU32(0, 0x5F, 0, 0x13, 0, 0, 0, 0, 13); // used_orders = 0

        bw.WriteBool(false); // lz77_enabled = false
        bw.WriteBool(true);  // ContextMap is_simple = true
        bw.WriteBits(1, 2);  // bits_per_entry = 1
        for (int i = 0; i < 495; i++)
            bw.WriteBit(i < 37 ? 0 : 1);
        bw.WriteBool(true);  // use_prefix_code = true

        WriteHybridUintConfig(bw, 15, nzCfg);
        WriteHybridUintConfig(bw, 15, acCfg);

        JxlPrefixEncoder.WriteAlphabetSize(bw, nzAlpha);
        JxlPrefixEncoder.WriteAlphabetSize(bw, acAlpha);
        JxlPrefixEncoder.WritePrefixCode(bw, nzAlpha, nzLens);
        JxlPrefixEncoder.WritePrefixCode(bw, acAlpha, acLens);
    }

    private static void WriteHybridUintConfig(JxlBitWriter bw, int logAlphaSize, JxlHybridUintConfig cfg)
    {
        int splitBits = JxlMath.CeilLog2NonZero(logAlphaSize + 1);
        bw.WriteBits((uint)cfg.SplitExponent, splitBits);
        if (cfg.SplitExponent != logAlphaSize)
        {
            int msbBits = JxlMath.CeilLog2NonZero(cfg.SplitExponent + 1);
            bw.WriteBits((uint)cfg.MsbInToken, msbBits);
            int lsbBits = JxlMath.CeilLog2NonZero(cfg.SplitExponent - cfg.MsbInToken + 1);
            bw.WriteBits((uint)cfg.LsbInToken, lsbBits);
        }
    }

    private static void WriteHfGroup(
        JxlBitWriter bw, ReadOnlySpan<ulong> nzVals, ReadOnlySpan<ulong> acVals,
        ReadOnlySpan<int> nzLens, ReadOnlySpan<uint> nzLsb, ReadOnlySpan<int> acLens, ReadOnlySpan<uint> acLsb,
        byte[]? alpha, int fullW, int x0, int y0, int gw, int gh)
    {
        int acIdx = 0;
        for (int i = 0; i < nzVals.Length; i++)
        {
            ulong nzP = nzVals[i];
            int nNz = (int)(nzP >> 48);
            WritePackedHybridUint(bw, nzP, nzLens, nzLsb);
            int rem = nNz;
            while (rem > 0)
            {
                ulong acP = acVals[acIdx++];
                WritePackedHybridUint(bw, acP, acLens, acLsb);
                if ((acP & (1UL << 48)) != 0) rem--;
            }
        }

        if (alpha is not null && gw > 0 && gh > 0)
        {
            int[] subAlpha = ArrayPool<int>.Shared.Rent(gw * gh);
            try
            {
                for (int y = 0; y < gh; y++)
                    for (int x = 0; x < gw; x++)
                        subAlpha[(y * gw) + x] = alpha[((y0 + y) * fullW) + x0 + x];

                bw.WriteBool(true);
                bw.WriteBool(true);
                bw.WriteU32(0, 0, 0, 1, 0, 2, 4, 18, 8);
                JxlSpecEncoder.EncodePlaneWithPrefix(bw, subAlpha, gw, 0, 0, gw, gh, predictor: 5);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(subAlpha);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePackedHybridUint(
        JxlBitWriter bw, ulong packed, ReadOnlySpan<int> lens, ReadOnlySpan<uint> lsbCodes)
    {
        int tok = (int)(packed & 0xFFUL);
        int extraBits = (int)((packed >> 8) & 0xFFUL);
        uint extra = (uint)((packed >> 16) & 0xFFFF_FFFFUL);
        int len = lens[tok];
        if (len > 0) bw.WriteBits(lsbCodes[tok], len);
        if (extraBits > 0) bw.WriteBits(extra, extraBits);
    }
}

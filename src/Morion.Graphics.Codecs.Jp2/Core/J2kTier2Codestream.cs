using System.Buffers.Binary;
using static Morion.Graphics.Codecs.Jp2.Core.J2kTier2Packets;

namespace Morion.Graphics.Codecs.Jp2.Core;

/// <summary>ISO/IEC 15444-1 解碼後之原始平面影格資料（支援 8-bit 與 16-bit、1/3/4 通道）。</summary>
internal sealed class J2kDecodedImage
{
    public int Width { get; }
    public int Height { get; }
    public int NumComponents { get; }
    public int BitDepth { get; }
    public int[][] Components { get; }

    public J2kDecodedImage(int width, int height, int numComponents, int bitDepth, int[][] components)
    {
        Width = width;
        Height = height;
        NumComponents = numComponents;
        BitDepth = bitDepth;
        Components = components;
    }
}

/// <summary>
/// ISO/IEC 15444-1 Tier-2 Codestream 主編解碼器：
/// 支援 <c>SOC</c>、<c>SIZ</c>、<c>COD</c>、<c>QCD</c>、<c>QCC</c>、<c>SOT</c>、<c>SOD</c>、<c>EOC</c> 與無損 5/3 / 有損 9/7 管線。
/// </summary>
internal static class J2kTier2Codestream
{
    private const int DefaultCodeBlockSize = 64;
    internal const int DefaultGuardBits = 2;

    /// <summary>將整數平面元件編碼為符合 ISO/IEC 15444-1 規範之原始 <c>.j2k</c> codestream。</summary>
    public static byte[] Encode(
        int[][] components,
        int width,
        int height,
        int bitDepth,
        bool lossless,
        int quality)
    {
        int numComp = components.Length;
        int minDim = Math.Min(width, height);
        int numLevels = minDim <= 1 ? 0 : Math.Clamp(int.Log2(minDim) - 1, 1, 5);
        int numSubbands = 1 + (numLevels * 3);
        int cbWMax = DefaultCodeBlockSize;
        int cbHMax = DefaultCodeBlockSize;
        int dcOffset = 1 << (bitDepth - 1);
        bool useMct = numComp >= 3;

        int pxCount = checked(width * height);
        int[][] qCoeffs = new int[numComp][];
        int[][] epsTable = new int[numComp][];
        int[][] muTable = new int[numComp][];
        try
        {
            for (int c = 0; c < numComp; c++)
            {
                qCoeffs[c] = System.Buffers.ArrayPool<int>.Shared.Rent(pxCount);
                epsTable[c] = new int[numSubbands];
                muTable[c] = new int[numSubbands];
            }

            if (lossless)
                TransformAndQuantizeLossless(components, width, height, bitDepth, numLevels, dcOffset, useMct, qCoeffs, epsTable);
            else
                TransformAndQuantizeLossy(components, width, height, bitDepth, numLevels, dcOffset, useMct, quality, qCoeffs, epsTable, muTable);

            var mainHdr = new List<byte>(256);
            WriteMarker(mainHdr, 0xFF4F);
            WriteSiz(mainHdr, width, height, numComp, bitDepth);
            WriteCod(mainHdr, useMct, numLevels, cbWMax, cbHMax, lossless);
            WriteQcd(mainHdr, epsTable[0], muTable[0], lossless);
            for (int c = 1; c < numComp; c++)
            {
                if (!epsTable[c].AsSpan().SequenceEqual(epsTable[0]) || !muTable[c].AsSpan().SequenceEqual(muTable[0]))
                    WriteQcc(mainHdr, c, numComp, epsTable[c], muTable[c], lossless);
            }

            var tileData = EncodePackets(qCoeffs, epsTable, width, height, numLevels, cbWMax, cbHMax);
            int psot = 12 + 2 + tileData.Count;
            var output = new List<byte>(mainHdr.Count + psot + 2);
            output.AddRange(mainHdr);
            WriteSot(output, (uint)psot);
            WriteMarker(output, 0xFF93);
            output.AddRange(tileData);
            WriteMarker(output, 0xFFD9);
            return output.ToArray();
        }
        finally
        {
            for (int c = 0; c < numComp; c++)
            {
                if (qCoeffs[c] is not null) System.Buffers.ArrayPool<int>.Shared.Return(qCoeffs[c]);
            }
        }
    }

    /// <summary>解碼符合 ISO/IEC 15444-1 規範之原始 <c>.j2k</c> codestream。</summary>
    public static bool TryDecode(ReadOnlySpan<byte> codestream, out J2kDecodedImage? image, out string? error)
    {
        image = null;
        if (!Jp2BoxContainer.IsJ2kCodestream(codestream))
        {
            error = "J2K_INVALID_SIGNATURE: Codestream does not start with SOC/SIZ.";
            return false;
        }

        int pos = 2;
        int width = 0, height = 0, numComp = 0, bitDepth = 8;
        int numLevels = 0, cbWMax = 64, cbHMax = 64, mct = 0;
        bool lossless = true, hasSiz = false, hasCod = false, hasQcd = false, foundSod = false;
        int qStyle = 0, guardBits = 2;
        int[] defaultEps = [];
        int[] defaultMu = [];
        Dictionary<int, (int Style, int Guard, int[] Eps, int[] Mu)>? qccOverrides = null;
        ReadOnlySpan<byte> tileData = default;

        while (pos <= codestream.Length - 2)
        {
            ushort marker = BinaryPrimitives.ReadUInt16BigEndian(codestream.Slice(pos, 2));
            pos += 2;
            if (marker == 0xFFD9) break; // EOC
            if (marker == 0xFF93) // SOD
            {
                int dataEnd = codestream.Length;
                if (dataEnd >= pos + 2 && codestream[dataEnd - 2] == 0xFF && codestream[dataEnd - 1] == 0xD9)
                    dataEnd -= 2;
                tileData = codestream.Slice(pos, dataEnd - pos);
                foundSod = true;
                break;
            }

            if (pos > codestream.Length - 2)
            {
                error = "J2K_TRUNCATED_MARKER: Marker length field truncated.";
                return false;
            }
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(codestream.Slice(pos, 2));
            if (segLen < 2 || segLen > codestream.Length - pos)
            {
                error = "J2K_INVALID_MARKER_LENGTH: Marker segment exceeds codestream bounds.";
                return false;
            }
            ReadOnlySpan<byte> seg = codestream.Slice(pos + 2, segLen - 2);
            pos += segLen;

            switch (marker)
            {
                case 0xFF51:
                    if (!ParseSiz(seg, out width, out height, out numComp, out bitDepth, out error)) return false;
                    hasSiz = true;
                    break;
                case 0xFF52:
                    if (!ParseCod(seg, out mct, out numLevels, out cbWMax, out cbHMax, out lossless, out error)) return false;
                    hasCod = true;
                    break;
                case 0xFF5C:
                    if (!ParseQcd(seg, out qStyle, out guardBits, out defaultEps, out defaultMu, out error)) return false;
                    hasQcd = true;
                    break;
                case 0xFF5D:
                    if (seg.Length < 3)
                    {
                        error = "J2K_INVALID_QCC: Segment too short.";
                        return false;
                    }
                    int compIdx = numComp >= 257 ? BinaryPrimitives.ReadUInt16BigEndian(seg[..2]) : seg[0];
                    int hdrOff = numComp >= 257 ? 2 : 1;
                    if (!ParseQcd(seg[hdrOff..], out int qs, out int gb, out int[] ceps, out int[] cmu, out error))
                        return false;
                    qccOverrides ??= [];
                    qccOverrides[compIdx] = (qs, gb, ceps, cmu);
                    break;
            }
        }

        if (!hasSiz || !hasCod || !hasQcd || !foundSod)
        {
            error = "J2K_MISSING_REQUIRED_MARKER: Codestream missing SIZ, COD, QCD, or SOD.";
            return false;
        }

        int[][] qCoeffs = new int[numComp][];
        for (int c = 0; c < numComp; c++)
            qCoeffs[c] = new int[width * height];

        if (!DecodePackets(tileData, qCoeffs, width, height, numComp, bitDepth, numLevels, cbWMax, cbHMax, guardBits, defaultEps, qccOverrides, out error))
            return false;

        ReconstructComponents(qCoeffs, width, height, numComp, bitDepth, numLevels, mct != 0, lossless, qStyle, defaultEps, defaultMu, qccOverrides);
        image = new J2kDecodedImage(width, height, numComp, bitDepth, qCoeffs);
        error = null;
        return true;
    }

    private static void TransformAndQuantizeLossless(
        int[][] components, int width, int height, int bitDepth, int numLevels, int dcOffset, bool useMct,
        int[][] qCoeffs, int[][] epsTable)
    {
        int numComp = components.Length;
        int pxCount = checked(width * height);
        for (int c = 0; c < numComp; c++)
        {
            int[] src = components[c];
            int[] dst = qCoeffs[c];
            for (int i = 0; i < pxCount; i++)
                dst[i] = src[i] - dcOffset;
        }
        if (useMct)
            J2kWavelet.ForwardRct(qCoeffs[0].AsSpan(0, pxCount), qCoeffs[1].AsSpan(0, pxCount), qCoeffs[2].AsSpan(0, pxCount));

        for (int c = 0; c < numComp; c++)
        {
            J2kWavelet.ForwardDwt53(qCoeffs[c], width, height, numLevels);
            bool isRctChroma = useMct && c is 1 or 2;
            int compRange = bitDepth + (isRctChroma ? 1 : 0);
            int sbIdx = 0;
            for (int r = 0; r <= numLevels; r++)
            {
                int bStart = r == 0 ? 0 : 1;
                int bEnd = r == 0 ? 0 : 3;
                for (int b = bStart; b <= bEnd; b++, sbIdx++)
                {
                    int gain = b == 0 ? 0 : (b == 3 ? 2 : 1);
                    J2kWavelet.GetSubbandRect(width, height, numLevels, r, b, out int sx, out int sy, out int sw, out int sh);
                    int maxBp = sw > 0 && sh > 0 ? FindSubbandMaxBp(qCoeffs[c], width, sx, sy, sw, sh) : -1;
                    int neededEps = maxBp + 2 - DefaultGuardBits;
                    epsTable[c][sbIdx] = Math.Clamp(Math.Max(compRange + gain, neededEps), 0, 31);
                }
            }
        }
    }

    private static void TransformAndQuantizeLossy(
        int[][] components, int width, int height, int bitDepth, int numLevels, int dcOffset, bool useMct, int quality,
        int[][] qCoeffs, int[][] epsTable, int[][] muTable)
    {
        int numComp = components.Length;
        int pxCount = checked(width * height);
        double[][] fComp = new double[numComp][];
        try
        {
        for (int c = 0; c < numComp; c++)
        {
            fComp[c] = System.Buffers.ArrayPool<double>.Shared.Rent(pxCount);
            int[] src = components[c];
            for (int i = 0; i < pxCount; i++)
                fComp[c][i] = src[i] - dcOffset;
        }
        if (useMct)
            J2kWavelet.ForwardIct(fComp[0].AsSpan(0, pxCount), fComp[1].AsSpan(0, pxCount), fComp[2].AsSpan(0, pxCount));

        double baseStep = ComputeBaseStep(bitDepth, quality);
        for (int c = 0; c < numComp; c++)
        {
            J2kWavelet.ForwardDwt97(fComp[c], width, height, numLevels);
            int sbIdx = 0;
            for (int r = 0; r <= numLevels; r++)
            {
                int bStart = r == 0 ? 0 : 1;
                int bEnd = r == 0 ? 0 : 3;
                for (int b = bStart; b <= bEnd; b++, sbIdx++)
                {
                    int gain = b == 0 ? 0 : (b == 3 ? 2 : 1);
                    int rb = bitDepth + gain;
                    int levelScale = r == 0 ? numLevels : numLevels - r + 1;
                    double bandWeight = b == 0 ? Math.Pow(0.65, Math.Max(0, levelScale)) : (b == 3 ? 2.2 : 1.35) * Math.Pow(0.75, Math.Max(0, levelScale - 1));
                    double desiredStep = Math.Max(baseStep * bandWeight, 0.25);
                    EncodeQuantStep(desiredStep, rb, out int eps, out int mu);

                    J2kWavelet.GetSubbandRect(width, height, numLevels, r, b, out int sx, out int sy, out int sw, out int sh);
                    if (sw > 0 && sh > 0)
                    {
                        QuantizeSubband(fComp[c], qCoeffs[c], width, sx, sy, sw, sh, DecodeQuantStep(rb, eps, mu));
                        int maxBp = FindSubbandMaxBp(qCoeffs[c], width, sx, sy, sw, sh);
                        while (maxBp >= DefaultGuardBits + eps - 1 && eps > 0)
                        {
                            eps--;
                            QuantizeSubband(fComp[c], qCoeffs[c], width, sx, sy, sw, sh, DecodeQuantStep(rb, eps, mu));
                            maxBp = FindSubbandMaxBp(qCoeffs[c], width, sx, sy, sw, sh);
                        }
                    }
                    epsTable[c][sbIdx] = Math.Clamp(eps, 0, 31);
                    muTable[c][sbIdx] = Math.Clamp(mu, 0, 2047);
                }
            }
        }
        }
        finally
        {
            for (int c = 0; c < numComp; c++)
            {
                if (fComp[c] is not null) System.Buffers.ArrayPool<double>.Shared.Return(fComp[c]);
            }
        }
    }

    private static void QuantizeSubband(double[] src, int[] dst, int stride, int sx, int sy, int sw, int sh, double step)
    {
        double invStep = 1.0 / step;
        for (int y = 0; y < sh; y++)
        {
            int rowOff = ((sy + y) * stride) + sx;
            for (int x = 0; x < sw; x++)
            {
                double v = src[rowOff + x];
                int q = (int)Math.Truncate(Math.Abs(v) * invStep);
                dst[rowOff + x] = v < 0 ? -q : q;
            }
        }
    }

    private static List<byte> EncodePackets(
        int[][] qCoeffs, int[][] epsTable, int width, int height, int numLevels, int cbWMax, int cbHMax)
    {
        int numComp = qCoeffs.Length;
        var tileData = new List<byte>(Math.Max(256, width * height * numComp / 2));
        for (int r = 0; r <= numLevels; r++)
        {
            int bStart = r == 0 ? 0 : 1;
            int bEnd = r == 0 ? 0 : 3;
            int sbBase = r == 0 ? 0 : 1 + ((r - 1) * 3);

            for (int c = 0; c < numComp; c++)
            {
                var pktBody = new List<byte>(256);
                var hdrBits = new PacketBitWriter();
                var bandResults = new List<CodeBlockPacketEntry[]>(bEnd - bStart + 1);
                bool anyNonEmpty = false;

                for (int b = bStart; b <= bEnd; b++)
                {
                    int sbIdx = r == 0 ? 0 : sbBase + (b - 1);
                    J2kWavelet.GetSubbandRect(width, height, numLevels, r, b, out int sx, out int sy, out int sw, out int sh);
                    if (sw <= 0 || sh <= 0)
                    {
                        bandResults.Add([]);
                        continue;
                    }

                    int nx = (sw + cbWMax - 1) / cbWMax;
                    int ny = (sh + cbHMax - 1) / cbHMax;
                    int mb = Math.Max(1, DefaultGuardBits + epsTable[c][sbIdx] - 1);
                    var entries = new CodeBlockPacketEntry[nx * ny];

                    for (int cy = 0; cy < ny; cy++)
                    {
                        int by = cy * cbHMax;
                        int bh = Math.Min(cbHMax, sh - by);
                        for (int cx = 0; cx < nx; cx++)
                        {
                            int bx = cx * cbWMax;
                            int bw = Math.Min(cbWMax, sw - bx);
                            ReadOnlySpan<int> blockOrigin = qCoeffs[c].AsSpan(((sy + by) * width) + sx + bx);
                            int maxBp = J2kTier1Ebcot.FindMaxBitPlane(blockOrigin, bw, bh, width);
                            if (maxBp >= 0)
                            {
                                int effMaxBp = Math.Min(maxBp, mb - 1);
                                byte[] encoded = J2kTier1Ebcot.EncodeCodeBlock(
                                    blockOrigin, bw, bh, width, (J2kSubbandType)b, effMaxBp,
                                    out int passes, out int usedBps);
                                entries[(cy * nx) + cx] = new CodeBlockPacketEntry(true, Math.Max(0, mb - usedBps), passes, encoded);
                                anyNonEmpty = true;
                            }
                        }
                    }
                    bandResults.Add(entries);
                }

                if (!anyNonEmpty)
                {
                    hdrBits.WriteBit(0);
                    hdrBits.FlushTo(tileData);
                    continue;
                }

                hdrBits.WriteBit(1);
                for (int bi = 0; bi < bandResults.Count; bi++)
                {
                    int b = bStart + bi;
                    J2kWavelet.GetSubbandRect(width, height, numLevels, r, b, out _, out _, out int sw, out int sh);
                    if (sw <= 0 || sh <= 0) continue;

                    int nx = (sw + cbWMax - 1) / cbWMax;
                    int ny = (sh + cbHMax - 1) / cbHMax;
                    CodeBlockPacketEntry[] entries = bandResults[bi];
                    var incTree = new J2kTagTree(nx, ny);
                    var zbpTree = new J2kTagTree(nx, ny);
                    for (int cy = 0; cy < ny; cy++)
                    {
                        for (int cx = 0; cx < nx; cx++)
                        {
                            CodeBlockPacketEntry e = entries[(cy * nx) + cx];
                            incTree.SetValue(cx, cy, e.Included ? 0 : 1);
                            if (e.Included) zbpTree.SetValue(cx, cy, e.ZeroBitPlanes);
                        }
                    }

                    for (int cy = 0; cy < ny; cy++)
                    {
                        for (int cx = 0; cx < nx; cx++)
                        {
                            CodeBlockPacketEntry e = entries[(cy * nx) + cx];
                            incTree.Encode(cx, cy, 1, ref hdrBits);
                            if (!e.Included) continue;
                            zbpTree.Encode(cx, cy, 99, ref hdrBits);
                            WriteNumPasses(ref hdrBits, e.NumPasses);
                            WriteDataLength(ref hdrBits, e.Data.Length, e.NumPasses);
                            pktBody.AddRange(e.Data);
                        }
                    }
                }

                hdrBits.FlushTo(tileData);
                tileData.AddRange(pktBody);
            }
        }
        return tileData;
    }

    private static bool DecodePackets(
        ReadOnlySpan<byte> tileData, int[][] qCoeffs, int width, int height, int numComp, int bitDepth,
        int numLevels, int cbWMax, int cbHMax, int guardBits, int[] defaultEps,
        Dictionary<int, (int Style, int Guard, int[] Eps, int[] Mu)>? qccOverrides, out string? error)
    {
        var pktReader = new PacketBitReader(tileData);
        for (int r = 0; r <= numLevels; r++)
        {
            int bStart = r == 0 ? 0 : 1;
            int bEnd = r == 0 ? 0 : 3;
            int sbBase = r == 0 ? 0 : 1 + ((r - 1) * 3);

            for (int c = 0; c < numComp; c++)
            {
                if (!pktReader.TryReadBit(out int nonEmpty))
                {
                    error = "J2K_TRUNCATED_PACKET_HEADER: Packet header ended unexpectedly.";
                    return false;
                }
                if (nonEmpty == 0)
                {
                    pktReader.AlignToByte();
                    continue;
                }

                int[] cEps = defaultEps;
                int cGuard = guardBits;
                if (qccOverrides is not null && qccOverrides.TryGetValue(c, out var ov))
                {
                    cEps = ov.Eps;
                    cGuard = ov.Guard;
                }

                var pending = new List<(int Sx, int Sy, int Bw, int Bh, J2kSubbandType Sb, int MaxBp, int Passes, int Len)>();
                for (int b = bStart; b <= bEnd; b++)
                {
                    int sbIdx = r == 0 ? 0 : sbBase + (b - 1);
                    J2kWavelet.GetSubbandRect(width, height, numLevels, r, b, out int sx, out int sy, out int sw, out int sh);
                    if (sw <= 0 || sh <= 0) continue;

                    int nx = (sw + cbWMax - 1) / cbWMax;
                    int ny = (sh + cbHMax - 1) / cbHMax;
                    int eps = sbIdx < cEps.Length ? cEps[sbIdx] : (cEps.Length > 0 ? cEps[0] : bitDepth);
                    int mb = Math.Max(1, cGuard + eps - 1);
                    var incTree = new J2kTagTree(nx, ny);
                    var zbpTree = new J2kTagTree(nx, ny);

                    for (int cy = 0; cy < ny; cy++)
                    {
                        for (int cx = 0; cx < nx; cx++)
                        {
                            if (!incTree.TryDecode(cx, cy, 1, ref pktReader, out bool included))
                            {
                                error = "J2K_TRUNCATED_PACKET_HEADER: Inclusion tag-tree truncated.";
                                return false;
                            }
                            if (!included) continue;
                            if (!zbpTree.TryDecodeValue(cx, cy, ref pktReader, out int zbp, maxValue: 64))
                            {
                                error = "J2K_CORRUPT_PACKET_HEADER: Invalid or truncated zero bit-plane tag-tree.";
                                return false;
                            }
                            if (!TryReadNumPasses(ref pktReader, out int passes) ||
                                !TryReadDataLength(ref pktReader, passes, out int dataLen))
                            {
                                error = "J2K_TRUNCATED_PACKET_HEADER: Coding passes or length field truncated.";
                                return false;
                            }
                            int maxBp = mb - zbp - 1;
                            if (passes <= 0 || dataLen < 0 || maxBp is < -1 or > 30)
                            {
                                error = "J2K_CORRUPT_PACKET_HEADER: Invalid codeblock header values.";
                                return false;
                            }
                            pending.Add((sx + (cx * cbWMax), sy + (cy * cbHMax), Math.Min(cbWMax, sw - (cx * cbWMax)), Math.Min(cbHMax, sh - (cy * cbHMax)), (J2kSubbandType)b, maxBp, passes, dataLen));
                        }
                    }
                }

                pktReader.AlignToByte();
                foreach (var cb in pending)
                {
                    if (!pktReader.TryReadBytes(cb.Len, out ReadOnlySpan<byte> cbBytes))
                    {
                        error = "J2K_TRUNCATED_CODEBLOCK: Packet body shorter than codeblock length.";
                        return false;
                    }
                    if (cb.MaxBp >= 0)
                        J2kTier1Ebcot.DecodeCodeBlock(cbBytes, qCoeffs[c].AsSpan((cb.Sy * width) + cb.Sx), cb.Bw, cb.Bh, width, cb.Sb, cb.MaxBp, cb.Passes);
                }
            }
        }
        error = null;
        return true;
    }

    private static void ReconstructComponents(
        int[][] qCoeffs, int width, int height, int numComp, int bitDepth, int numLevels, bool useMct,
        bool lossless, int qStyle, int[] defaultEps, int[] defaultMu,
        Dictionary<int, (int Style, int Guard, int[] Eps, int[] Mu)>? qccOverrides)
    {
        int dcOffset = 1 << (bitDepth - 1);
        int maxVal = (1 << bitDepth) - 1;

        if (lossless)
        {
            for (int c = 0; c < numComp; c++)
                J2kWavelet.InverseDwt53(qCoeffs[c], width, height, numLevels);
            if (useMct && numComp >= 3)
                J2kWavelet.InverseRct(qCoeffs[0], qCoeffs[1], qCoeffs[2]);

            for (int c = 0; c < numComp; c++)
            {
                int[] comp = qCoeffs[c];
                for (int i = 0; i < comp.Length; i++)
                    comp[i] = Math.Clamp(comp[i] + dcOffset, 0, maxVal);
            }
            return;
        }

        double[][] fComp = new double[numComp][];
        for (int c = 0; c < numComp; c++)
        {
            fComp[c] = new double[width * height];
            int[] cEps = defaultEps;
            int[] cMu = defaultMu;
            int cStyle = qStyle;
            if (qccOverrides is not null && qccOverrides.TryGetValue(c, out var ov))
            {
                cEps = ov.Eps;
                cMu = ov.Mu;
                cStyle = ov.Style;
            }

            int sbIdx = 0;
            for (int r = 0; r <= numLevels; r++)
            {
                int bStart = r == 0 ? 0 : 1;
                int bEnd = r == 0 ? 0 : 3;
                for (int b = bStart; b <= bEnd; b++, sbIdx++)
                {
                    int rb = bitDepth + (b == 0 ? 0 : (b == 3 ? 2 : 1));
                    int eps = cStyle == 1 ? (cEps[0] - (numLevels - (r == 0 ? numLevels : numLevels - r + 1))) : (sbIdx < cEps.Length ? cEps[sbIdx] : cEps[0]);
                    int mu = cStyle == 1 ? cMu[0] : (sbIdx < cMu.Length ? cMu[sbIdx] : 0);
                    double step = DecodeQuantStep(rb, eps, mu);
                    J2kWavelet.GetSubbandRect(width, height, numLevels, r, b, out int sx, out int sy, out int sw, out int sh);
                    for (int y = 0; y < sh; y++)
                    {
                        int rowOff = ((sy + y) * width) + sx;
                        for (int x = 0; x < sw; x++)
                        {
                            int q = qCoeffs[c][rowOff + x];
                            if (q == 0) continue;
                            double recon = (Math.Abs(q) + 0.5) * step;
                            fComp[c][rowOff + x] = q < 0 ? -recon : recon;
                        }
                    }
                }
            }
            J2kWavelet.InverseDwt97(fComp[c], width, height, numLevels);
        }

        if (useMct && numComp >= 3)
            J2kWavelet.InverseIct(fComp[0], fComp[1], fComp[2]);

        for (int c = 0; c < numComp; c++)
        {
            double[] src = fComp[c];
            int[] dst = qCoeffs[c];
            for (int i = 0; i < src.Length; i++)
                dst[i] = Math.Clamp((int)Math.Round(src[i] + dcOffset), 0, maxVal);
        }
    }

    private static double ComputeBaseStep(int bitDepth, int quality)
    {
        int q = Math.Clamp(quality, 1, 99);
        double scale = bitDepth > 8 ? (1 << (bitDepth - 8)) : 1.0;
        return scale * Math.Pow(10.0, (100 - q) / 38.0) * 0.25;
    }

    private static void EncodeQuantStep(double step, int rb, out int eps, out int mu)
    {
        int exp = (int)Math.Floor(Math.Log2(step));
        eps = Math.Clamp(rb - exp, 0, 31);
        double baseVal = Math.Pow(2.0, rb - eps);
        mu = Math.Clamp((int)Math.Round(((step / baseVal) - 1.0) * 2048.0), 0, 2047);
    }

    private static double DecodeQuantStep(int rb, int eps, int mu) =>
        Math.Pow(2.0, rb - eps) * (1.0 + (mu / 2048.0));

    private static int FindSubbandMaxBp(int[] data, int stride, int sx, int sy, int sw, int sh)
    {
        int orAll = 0;
        for (int y = 0; y < sh; y++)
        {
            int row = ((sy + y) * stride) + sx;
            for (int x = 0; x < sw; x++)
            {
                int v = data[row + x];
                orAll |= v < 0 ? -v : v;
            }
        }
        return orAll == 0 ? -1 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)orAll);
    }
}

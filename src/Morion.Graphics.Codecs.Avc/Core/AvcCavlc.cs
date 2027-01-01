namespace Morion.Graphics.Codecs.Avc.Core;

/// <summary>單一 VLC 編碼項目（<paramref name="Code"/> 僅使用低 <paramref name="Length"/> 位元）。</summary>
internal readonly record struct AvcVlcCode(ushort Code, byte Length);

/// <summary>
/// ITU-T H.264 標準 CAVLC（Table 9-5 / 9-7 / 9-9 / 9-10）、CBP（Table 9-4）、
/// 4×4 整數 DCT/IDCT、4×4/2×2 Hadamard 與量化／反量化。
/// </summary>
internal static class AvcCavlc
{
    /// <summary>4×4 係數 Zig-Zag 掃描順序（ITU-T H.264 Table 8-13）。</summary>
    public static ReadOnlySpan<byte> ZigZag4x4 =>
    [
        0, 1, 4, 8,
        5, 2, 3, 6,
        9, 12, 13, 10,
        7, 11, 14, 15
    ];

    /// <summary>Chroma QP 映射表（ITU-T H.264 Table 8-15，輸入 qPI ∈ [0..51]）。</summary>
    public static ReadOnlySpan<byte> ChromaQpTable =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29,
        29, 30, 31, 32, 32, 33, 34, 34, 35, 35, 36, 36, 37, 37,
        37, 38, 38, 38, 39, 39, 39, 39
    ];

    /// <summary>4×4 量化因子 MF[qp%6][posClass]（0=偶偶角, 1=奇奇中, 2=其他）。</summary>
    private static readonly int[,] QuantMf =
    {
        { 13107, 5243, 8066 },
        { 11916, 4660, 7490 },
        { 10082, 4194, 6554 },
        {  9362, 3647, 5825 },
        {  8192, 3355, 5243 },
        {  7282, 2893, 4559 }
    };

    /// <summary>4×4 反量化因子 V[qp%6][posClass]。</summary>
    private static readonly int[,] DequantV =
    {
        { 10, 16, 13 },
        { 11, 18, 14 },
        { 13, 20, 16 },
        { 14, 23, 18 },
        { 16, 25, 20 },
        { 18, 29, 23 }
    };

    private static readonly byte[] PosClass4x4 =
    [
        0, 2, 0, 2,
        2, 1, 2, 1,
        0, 2, 0, 2,
        2, 1, 2, 1
    ];

    /// <summary>Table 9-4：Inter CBP CodeNum -> CBP（bits 0..3 = luma 8×8, bits 4..5 = chroma 0..2）。</summary>
    public static ReadOnlySpan<byte> CodeNumToCbpInter =>
    [
        0, 16, 1, 2, 4, 8, 32, 3, 5, 10, 12, 15, 47, 7, 11, 13,
        14, 6, 9, 31, 35, 37, 42, 44, 33, 34, 36, 40, 39, 43, 45, 46,
        17, 18, 20, 24, 19, 21, 26, 28, 23, 27, 29, 30, 22, 25, 38, 41
    ];

    /// <summary>Table 9-4：Intra4x4 CBP CodeNum -> CBP。</summary>
    public static ReadOnlySpan<byte> CodeNumToCbpIntra =>
    [
        47, 31, 15, 0, 23, 27, 29, 30, 7, 11, 13, 14, 39, 43, 45, 46,
        16, 3, 5, 10, 12, 19, 21, 26, 28, 35, 37, 42, 44, 1, 2, 4,
        8, 17, 18, 20, 24, 6, 9, 22, 25, 32, 33, 34, 36, 40, 38, 41
    ];

    private static readonly byte[] CbpInterToCodeNum = InvertTable(CodeNumToCbpInter);

    // Table 9-5: coeff_token [tableIdx][totalCoeff][trailingOnes], tableIdx: 0=(0<=nC<2), 1=(2<=nC<4), 2=(4<=nC<8)
    internal static readonly AvcVlcCode[,,] CoeffTokenTable = BuildCoeffTokenTables();
    // Table 9-5: Chroma DC 2x2 (nC == -1) [totalCoeff 0..4][trailingOnes 0..3]
    internal static readonly AvcVlcCode[,] CoeffTokenChromaDc =
    {
        { new(1, 2), default, default, default },
        { new(7, 6), new(1, 1), default, default },
        { new(4, 6), new(6, 6), new(1, 3), default },
        { new(3, 6), new(3, 8), new(2, 8), new(5, 6) },
        { new(2, 6), new(1, 8), new(0, 8), new(1, 6) }
    };

    // Table 9-7: total_zeros for maxNumCoeff=16/15 [totalCoeff-1 (0..14)][totalZeros (0..15)]
    internal static readonly AvcVlcCode[,] TotalZerosTable = BuildTotalZerosTable();

    // Table 9-9: total_zeros for Chroma DC 2x2 [totalCoeff-1 (0..2)][totalZeros (0..3)]
    internal static readonly AvcVlcCode[,] TotalZerosChromaDc =
    {
        { new(1, 1), new(1, 2), new(1, 3), new(0, 3) }, // totalCoeff = 1
        { new(1, 1), new(1, 2), new(0, 2), default },   // totalCoeff = 2
        { new(1, 1), new(0, 1), default, default }      // totalCoeff = 3
    };

    // Table 9-10: run_before [min(zerosLeft, 7)-1][runBefore]
    internal static readonly AvcVlcCode[][] RunBeforeTable =
    [
        [new(1, 1), new(0, 1)], // zerosLeft = 1
        [new(1, 1), new(1, 2), new(0, 2)], // zerosLeft = 2
        [new(3, 2), new(2, 2), new(1, 2), new(0, 2)], // zerosLeft = 3
        [new(3, 2), new(2, 2), new(1, 2), new(1, 3), new(0, 3)], // zerosLeft = 4
        [new(3, 2), new(2, 2), new(3, 3), new(2, 3), new(1, 3), new(0, 3)], // zerosLeft = 5
        [new(3, 2), new(0, 3), new(1, 3), new(3, 3), new(2, 3), new(5, 3), new(4, 3)], // zerosLeft = 6
        [new(7, 3), new(6, 3), new(5, 3), new(4, 3), new(3, 3), new(2, 3), new(1, 3),
         new(1, 4), new(1, 5), new(1, 6), new(1, 7), new(1, 8), new(1, 9), new(1, 10), new(1, 11)] // zerosLeft >= 7
    ];

    public static int GetCbpInterCodeNum(int cbp) => (uint)cbp < 48u ? CbpInterToCodeNum[cbp] : 0;

    /// <summary>將 4×4 殘差區塊做前向整數變換（無右移）。</summary>
    public static void ForwardTransform4x4(ReadOnlySpan<int> src, Span<int> dst)
    {
        Span<int> tmp = stackalloc int[16];
        for (int r = 0; r < 4; r++)
        {
            int o = r * 4;
            int s0 = src[o] + src[o + 3];
            int s1 = src[o + 1] + src[o + 2];
            int d0 = src[o] - src[o + 3];
            int d1 = src[o + 1] - src[o + 2];
            tmp[o] = s0 + s1;
            tmp[o + 1] = d1 + (d0 << 1);
            tmp[o + 2] = s0 - s1;
            tmp[o + 3] = d0 - (d1 << 1);
        }
        for (int c = 0; c < 4; c++)
        {
            int s0 = tmp[c] + tmp[c + 12];
            int s1 = tmp[c + 4] + tmp[c + 8];
            int d0 = tmp[c] - tmp[c + 12];
            int d1 = tmp[c + 4] - tmp[c + 8];
            dst[c] = s0 + s1;
            dst[c + 4] = d1 + (d0 << 1);
            dst[c + 8] = s0 - s1;
            dst[c + 12] = d0 - (d1 << 1);
        }
    }

    /// <summary>ITU-T H.264 §8.5.12.2 逆向 4×4 整數變換（含 <c>(v + 32) &gt;&gt; 6</c>）。</summary>
    public static void InverseTransform4x4(ReadOnlySpan<int> coeff, Span<int> residual)
    {
        Span<int> tmp = stackalloc int[16];
        for (int r = 0; r < 4; r++)
        {
            int o = r * 4;
            int e0 = coeff[o] + coeff[o + 2];
            int e1 = coeff[o] - coeff[o + 2];
            int e2 = (coeff[o + 1] >> 1) - coeff[o + 3];
            int e3 = coeff[o + 1] + (coeff[o + 3] >> 1);
            tmp[o] = e0 + e3;
            tmp[o + 1] = e1 + e2;
            tmp[o + 2] = e1 - e2;
            tmp[o + 3] = e0 - e3;
        }
        for (int c = 0; c < 4; c++)
        {
            int e0 = tmp[c] + tmp[c + 8];
            int e1 = tmp[c] - tmp[c + 8];
            int e2 = (tmp[c + 4] >> 1) - tmp[c + 12];
            int e3 = tmp[c + 4] + (tmp[c + 12] >> 1);
            residual[c] = (e0 + e3 + 32) >> 6;
            residual[c + 4] = (e1 + e2 + 32) >> 6;
            residual[c + 8] = (e1 - e2 + 32) >> 6;
            residual[c + 12] = (e0 - e3 + 32) >> 6;
        }
    }

    /// <summary>I_16x16 Luma DC 4×4 前向 Hadamard 變換（含 <c>&gt;&gt; 1</c>，ITU-T H.264 §8.5.10）。</summary>
    public static void ForwardHadamard4x4(ReadOnlySpan<int> src, Span<int> dst)
    {
        Span<int> tmp = stackalloc int[16];
        for (int r = 0; r < 4; r++)
        {
            int o = r * 4;
            int s0 = src[o] + src[o + 3];
            int s1 = src[o + 1] + src[o + 2];
            int d0 = src[o] - src[o + 3];
            int d1 = src[o + 1] - src[o + 2];
            tmp[o] = s0 + s1;
            tmp[o + 1] = d0 + d1;
            tmp[o + 2] = s0 - s1;
            tmp[o + 3] = d0 - d1;
        }
        for (int c = 0; c < 4; c++)
        {
            int s0 = tmp[c] + tmp[c + 12];
            int s1 = tmp[c + 4] + tmp[c + 8];
            int d0 = tmp[c] - tmp[c + 12];
            int d1 = tmp[c + 4] - tmp[c + 8];
            dst[c] = (s0 + s1) >> 1;
            dst[c + 4] = (d0 + d1) >> 1;
            dst[c + 8] = (s0 - s1) >> 1;
            dst[c + 12] = (d0 - d1) >> 1;
        }
    }

    /// <summary>I_16x16 Luma DC 4×4 逆向 Hadamard 變換（ITU-T H.264 §8.5.10，對稱矩陣）。</summary>
    public static void InverseHadamard4x4(ReadOnlySpan<int> src, Span<int> dst)
    {
        Span<int> tmp = stackalloc int[16];
        for (int r = 0; r < 4; r++)
        {
            int o = r * 4;
            int s0 = src[o] + src[o + 3];
            int s1 = src[o + 1] + src[o + 2];
            int d0 = src[o] - src[o + 3];
            int d1 = src[o + 1] - src[o + 2];
            tmp[o] = s0 + s1;
            tmp[o + 1] = d0 + d1;
            tmp[o + 2] = s0 - s1;
            tmp[o + 3] = d0 - d1;
        }
        for (int c = 0; c < 4; c++)
        {
            int s0 = tmp[c] + tmp[c + 12];
            int s1 = tmp[c + 4] + tmp[c + 8];
            int d0 = tmp[c] - tmp[c + 12];
            int d1 = tmp[c + 4] - tmp[c + 8];
            dst[c] = s0 + s1;
            dst[c + 4] = d0 + d1;
            dst[c + 8] = s0 - s1;
            dst[c + 12] = d0 - d1;
        }
    }

    /// <summary>Chroma DC 2×2 前向／逆向 Hadamard 變換。</summary>
    public static void Hadamard2x2(ReadOnlySpan<int> src, Span<int> dst)
    {
        int a = src[0] + src[1];
        int b = src[0] - src[1];
        int c = src[2] + src[3];
        int d = src[2] - src[3];
        dst[0] = a + c;
        dst[1] = b + d;
        dst[2] = a - c;
        dst[3] = b - d;
    }

    /// <summary>量化 4×4 區塊（<paramref name="skipDc"/>=true 時保留 DC 為 0）。</summary>
    public static void Quantize4x4(ReadOnlySpan<int> transformed, Span<int> quantized, int qp, bool isIntra, bool skipDc)
    {
        int qm = qp % 6;
        int qbits = 15 + qp / 6;
        int f = (1 << qbits) / (isIntra ? 3 : 6);
        for (int i = 0; i < 16; i++)
        {
            if (i == 0 && skipDc)
            {
                quantized[0] = 0;
                continue;
            }
            int w = transformed[i];
            int mf = QuantMf[qm, PosClass4x4[i]];
            int mag = (int)(((long)Math.Abs(w) * mf + f) >> qbits);
            quantized[i] = w < 0 ? -mag : mag;
        }
    }

    /// <summary>反量化 4×4 AC/完整區塊（ITU-T H.264 §8.5.12.1）。</summary>
    public static void Dequantize4x4(ReadOnlySpan<int> quantized, Span<int> dequantized, int qp, bool skipDc)
    {
        int qm = qp % 6;
        int qd = qp / 6;
        for (int i = 0; i < 16; i++)
        {
            if (i == 0 && skipDc)
                continue;
            dequantized[i] = (quantized[i] * DequantV[qm, PosClass4x4[i]]) << qd;
        }
    }

    /// <summary>量化 Luma 4×4 DC Hadamard 係數。</summary>
    public static void QuantizeLumaDc(ReadOnlySpan<int> hadamard, Span<int> quantized, int qp)
    {
        int mf = QuantMf[qp % 6, 0];
        int qbits = 16 + qp / 6;
        int f = (1 << qbits) / 3;
        for (int i = 0; i < 16; i++)
        {
            int w = hadamard[i];
            int mag = (int)(((long)Math.Abs(w) * mf + f) >> qbits);
            quantized[i] = w < 0 ? -mag : mag;
        }
    }

    /// <summary>反量化並逆變換 I_16x16 Luma DC（ITU-T H.264 §8.5.10）。</summary>
    public static void DequantizeLumaDc(ReadOnlySpan<int> quantized, Span<int> dcOut, int qp)
    {
        Span<int> inv = stackalloc int[16];
        InverseHadamard4x4(quantized, inv);
        int ls = DequantV[qp % 6, 0] * 16;
        int qd = qp / 6;
        if (qp >= 36)
        {
            int shift = qd - 6;
            for (int i = 0; i < 16; i++)
                dcOut[i] = (inv[i] * ls) << shift;
        }
        else
        {
            int shift = 6 - qd;
            int round = 1 << (shift - 1);
            for (int i = 0; i < 16; i++)
                dcOut[i] = (inv[i] * ls + round) >> shift;
        }
    }

    /// <summary>量化 Chroma 2×2 DC Hadamard 係數。</summary>
    public static void QuantizeChromaDc(ReadOnlySpan<int> hadamard, Span<int> quantized, int qpc)
    {
        int mf = QuantMf[qpc % 6, 0];
        int qbits = 16 + qpc / 6;
        int f = (1 << qbits) / 3;
        for (int i = 0; i < 4; i++)
        {
            int w = hadamard[i];
            int mag = (int)(((long)Math.Abs(w) * mf + f) >> qbits);
            quantized[i] = w < 0 ? -mag : mag;
        }
    }

    /// <summary>反量化並逆變換 Chroma 2×2 DC（ITU-T H.264 §8.5.11）。</summary>
    public static void DequantizeChromaDc(ReadOnlySpan<int> quantized, Span<int> dcOut, int qpc)
    {
        Span<int> inv = stackalloc int[4];
        Hadamard2x2(quantized, inv);
        int ls = DequantV[qpc % 6, 0] * 16;
        int qd = qpc / 6;
        for (int i = 0; i < 4; i++)
            dcOut[i] = ((inv[i] * ls) << qd) >> 5;
    }

    /// <summary>以 CAVLC 編碼單一殘差區塊（<paramref name="coeffs"/> 已依掃描順序排列，長度 = <paramref name="maxNumCoeff"/>）。</summary>
    public static int WriteResidualBlock(AvcBitWriter bw, ReadOnlySpan<int> coeffs, int maxNumCoeff, int nC)
    {
        int totalCoeff = 0;
        int lastNonZero = -1;
        Span<int> levels = stackalloc int[16];
        Span<int> runs = stackalloc int[16];

        for (int i = 0; i < maxNumCoeff; i++)
        {
            if (coeffs[i] != 0)
            {
                totalCoeff++;
                lastNonZero = i;
            }
        }

        int totalZeros = 0;
        int trailingOnes = 0;
        int idx = 0;
        int zeroRun = 0;
        for (int i = lastNonZero; i >= 0; i--)
        {
            int c = coeffs[i];
            if (c != 0)
            {
                if (idx > 0)
                    runs[idx - 1] = zeroRun;
                levels[idx++] = c;
                zeroRun = 0;
                if (trailingOnes < 3 && idx == trailingOnes + 1 && (c == 1 || c == -1))
                    trailingOnes++;
            }
            else
            {
                zeroRun++;
                totalZeros++;
            }
        }

        WriteCoeffToken(bw, totalCoeff, trailingOnes, nC);
        if (totalCoeff == 0)
            return 0;

        for (int i = 0; i < trailingOnes; i++)
            bw.WriteBit(levels[i] < 0 ? 1 : 0);

        int suffixLength = (totalCoeff > 10 && trailingOnes < 3) ? 1 : 0;
        for (int i = trailingOnes; i < totalCoeff; i++)
        {
            int level = levels[i];
            int levelCode = level > 0 ? (level - 1) * 2 : (-level * 2 - 1);
            if (i == trailingOnes && trailingOnes < 3)
                levelCode -= 2;

            WriteLevel(bw, levelCode, suffixLength);

            if (suffixLength == 0)
                suffixLength = 1;
            if (Math.Abs(level) > (3 << (suffixLength - 1)) && suffixLength < 6)
                suffixLength++;
        }

        if (totalCoeff < maxNumCoeff)
        {
            AvcVlcCode tz = maxNumCoeff == 4
                ? TotalZerosChromaDc[totalCoeff - 1, totalZeros]
                : TotalZerosTable[totalCoeff - 1, totalZeros];
            bw.WriteBits(tz.Code, tz.Length);
        }

        int zerosLeft = totalZeros;
        for (int i = 0; i < totalCoeff - 1 && zerosLeft > 0; i++)
        {
            int run = runs[i];
            int tblIdx = Math.Min(zerosLeft, 7) - 1;
            AvcVlcCode rb = RunBeforeTable[tblIdx][run];
            bw.WriteBits(rb.Code, rb.Length);
            zerosLeft -= run;
        }

        return totalCoeff;
    }

    /// <summary>以 CAVLC 解碼單一殘差區塊至 <paramref name="coeffs"/>（依掃描順序寫入）。</summary>
    public static bool TryReadResidualBlock(
        scoped ref AvcBitReader br,
        scoped Span<int> coeffs,
        int maxNumCoeff,
        int nC,
        out int totalCoeff)
    {
        coeffs.Slice(0, maxNumCoeff).Clear();
        totalCoeff = 0;
        if (!TryReadCoeffToken(ref br, nC, out totalCoeff, out int trailingOnes))
            return false;
        if (totalCoeff == 0)
            return true;
        if (totalCoeff > maxNumCoeff || trailingOnes > totalCoeff)
            return false;

        Span<int> levels = stackalloc int[16];
        for (int i = 0; i < trailingOnes; i++)
        {
            uint sign = br.ReadBit();
            levels[i] = sign == 0 ? 1 : -1;
        }

        int suffixLength = (totalCoeff > 10 && trailingOnes < 3) ? 1 : 0;
        for (int i = trailingOnes; i < totalCoeff; i++)
        {
            int levelPrefix = 0;
            while (!br.HasError && br.ReadBit() == 0)
            {
                levelPrefix++;
                if (levelPrefix > 32)
                    return false;
            }
            if (br.HasError)
                return false;

            int levelSuffixSize;
            if (levelPrefix == 14 && suffixLength == 0)
                levelSuffixSize = 4;
            else if (levelPrefix >= 15)
                levelSuffixSize = levelPrefix - 3;
            else
                levelSuffixSize = suffixLength;

            uint levelSuffix = levelSuffixSize > 0 ? br.ReadBits(levelSuffixSize) : 0;
            if (br.HasError)
                return false;

            int levelCode = (Math.Min(15, levelPrefix) << suffixLength) + (int)levelSuffix;
            if (levelPrefix >= 15 && suffixLength == 0)
                levelCode += 15;
            if (levelPrefix >= 16)
                levelCode += (1 << (levelPrefix - 3)) - 4096;
            if (i == trailingOnes && trailingOnes < 3)
                levelCode += 2;

            int levelVal = (levelCode & 1) == 0
                ? (levelCode + 2) >> 1
                : -(levelCode + 1) >> 1;
            levels[i] = levelVal;

            if (suffixLength == 0)
                suffixLength = 1;
            if (Math.Abs(levelVal) > (3 << (suffixLength - 1)) && suffixLength < 6)
                suffixLength++;
        }

        int zerosLeft = 0;
        if (totalCoeff < maxNumCoeff)
        {
            if (maxNumCoeff == 4)
            {
                if (!TryReadTotalZerosChromaDc(ref br, totalCoeff, out zerosLeft))
                    return false;
            }
            else if (!TryReadTotalZeros(ref br, totalCoeff, out zerosLeft))
            {
                return false;
            }
        }

        if (zerosLeft > maxNumCoeff - totalCoeff)
            return false;

        Span<int> runs = stackalloc int[16];
        for (int i = 0; i < totalCoeff - 1; i++)
        {
            if (zerosLeft > 0)
            {
                if (!TryReadRunBefore(ref br, zerosLeft, out int run) || run > zerosLeft)
                    return false;
                runs[i] = run;
                zerosLeft -= run;
            }
            else
            {
                runs[i] = 0;
            }
        }
        runs[totalCoeff - 1] = zerosLeft;

        int coeffIdx = -1;
        for (int i = totalCoeff - 1; i >= 0; i--)
        {
            coeffIdx += runs[i] + 1;
            if ((uint)coeffIdx >= (uint)maxNumCoeff)
                return false;
            coeffs[coeffIdx] = levels[i];
        }
        return !br.HasError;
    }

    private static void WriteCoeffToken(AvcBitWriter bw, int totalCoeff, int trailingOnes, int nC)
    {
        if (nC == -1)
        {
            AvcVlcCode c = CoeffTokenChromaDc[totalCoeff, trailingOnes];
            bw.WriteBits(c.Code, c.Length);
            return;
        }
        if (nC >= 8)
        {
            if (totalCoeff == 0)
                bw.WriteBits(0x03, 6);
            else
                bw.WriteBits((uint)(((totalCoeff - 1) << 2) | trailingOnes), 6);
            return;
        }
        int tbl = nC < 2 ? 0 : (nC < 4 ? 1 : 2);
        AvcVlcCode code = CoeffTokenTable[tbl, totalCoeff, trailingOnes];
        bw.WriteBits(code.Code, code.Length);
    }

    private static void WriteLevel(AvcBitWriter bw, int levelCode, int suffixLength)
    {
        int prefix;
        int suffix;
        int suffixBits;

        if (suffixLength == 0)
        {
            if (levelCode < 14)
            {
                prefix = levelCode;
                suffix = 0;
                suffixBits = 0;
            }
            else if (levelCode < 30)
            {
                prefix = 14;
                suffix = levelCode - 14;
                suffixBits = 4;
            }
            else if (levelCode < 4096 + 30)
            {
                prefix = 15;
                suffix = levelCode - 30;
                suffixBits = 12;
            }
            else
            {
                int rem = levelCode - 30;
                prefix = 16;
                while (prefix < 31 && rem - 4096 >= (1 << (prefix - 3)))
                    prefix++;
                suffix = rem - (1 << (prefix - 3)) + 4096;
                suffixBits = prefix - 3;
            }
        }
        else
        {
            int shift = suffixLength;
            int mask = (1 << shift) - 1;
            int q = levelCode >> shift;
            if (q < 15)
            {
                prefix = q;
                suffix = levelCode & mask;
                suffixBits = shift;
            }
            else
            {
                int baseVal = 15 << shift;
                int rem = levelCode - baseVal;
                if (rem < 4096)
                {
                    prefix = 15;
                    suffix = rem;
                    suffixBits = 12;
                }
                else
                {
                    prefix = 16;
                    while (prefix < 31 && rem - 4096 >= (1 << (prefix - 3)))
                        prefix++;
                    suffix = rem - (1 << (prefix - 3)) + 4096;
                    suffixBits = prefix - 3;
                }
            }
        }

        for (int i = 0; i < prefix; i++)
            bw.WriteBit(0);
        bw.WriteBit(1);
        if (suffixBits > 0)
            bw.WriteBits((uint)suffix, suffixBits);
    }

    private static bool TryReadCoeffToken(ref AvcBitReader br, int nC, out int totalCoeff, out int trailingOnes)
    {
        totalCoeff = 0;
        trailingOnes = 0;
        if (nC >= 8)
        {
            uint v = br.ReadBits(6);
            if (br.HasError) return false;
            if (v == 3)
            {
                totalCoeff = 0;
                trailingOnes = 0;
                return true;
            }
            totalCoeff = (int)(v >> 2) + 1;
            trailingOnes = (int)(v & 3);
            return true;
        }
        if (nC == -1)
        {
            for (int tc = 0; tc <= 4; tc++)
            {
                int maxT1 = Math.Min(3, tc);
                for (int t1 = 0; t1 <= maxT1; t1++)
                {
                    AvcVlcCode c = CoeffTokenChromaDc[tc, t1];
                    if (c.Length == 0 || c.Length > br.BitsRemaining) continue;
                    if (br.PeekBits(c.Length) == c.Code)
                    {
                        _ = br.ReadBits(c.Length);
                        totalCoeff = tc;
                        trailingOnes = t1;
                        return true;
                    }
                }
            }
            return false;
        }

        int tbl = nC < 2 ? 0 : (nC < 4 ? 1 : 2);
        for (int tc = 0; tc <= 16; tc++)
        {
            int maxT1 = Math.Min(3, tc);
            for (int t1 = 0; t1 <= maxT1; t1++)
            {
                AvcVlcCode c = CoeffTokenTable[tbl, tc, t1];
                if (c.Length == 0 || c.Length > br.BitsRemaining) continue;
                if (br.PeekBits(c.Length) == c.Code)
                {
                    _ = br.ReadBits(c.Length);
                    totalCoeff = tc;
                    trailingOnes = t1;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryReadTotalZeros(ref AvcBitReader br, int totalCoeff, out int totalZeros)
    {
        totalZeros = 0;
        int row = totalCoeff - 1;
        int maxZeros = 16 - totalCoeff;
        for (int z = 0; z <= maxZeros; z++)
        {
            AvcVlcCode c = TotalZerosTable[row, z];
            if (c.Length == 0 || c.Length > br.BitsRemaining) continue;
            if (br.PeekBits(c.Length) == c.Code)
            {
                _ = br.ReadBits(c.Length);
                totalZeros = z;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadTotalZerosChromaDc(ref AvcBitReader br, int totalCoeff, out int totalZeros)
    {
        totalZeros = 0;
        int row = totalCoeff - 1;
        int maxZeros = 4 - totalCoeff;
        for (int z = 0; z <= maxZeros; z++)
        {
            AvcVlcCode c = TotalZerosChromaDc[row, z];
            if (c.Length == 0 || c.Length > br.BitsRemaining) continue;
            if (br.PeekBits(c.Length) == c.Code)
            {
                _ = br.ReadBits(c.Length);
                totalZeros = z;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadRunBefore(ref AvcBitReader br, int zerosLeft, out int runBefore)
    {
        runBefore = 0;
        AvcVlcCode[] row = RunBeforeTable[Math.Min(zerosLeft, 7) - 1];
        for (int r = 0; r < row.Length; r++)
        {
            AvcVlcCode c = row[r];
            if (c.Length > br.BitsRemaining) continue;
            if (br.PeekBits(c.Length) == c.Code)
            {
                _ = br.ReadBits(c.Length);
                runBefore = r;
                return true;
            }
        }
        return false;
    }

    private static byte[] InvertTable(ReadOnlySpan<byte> table)
    {
        byte[] inv = new byte[table.Length];
        for (int i = 0; i < table.Length; i++)
            inv[table[i]] = (byte)i;
        return inv;
    }

    private static AvcVlcCode[,,] BuildCoeffTokenTables()
    {
        var t = new AvcVlcCode[3, 17, 4];

        // Table 0: 0 <= nC < 2 (ITU-T H.264 Table 9-5)
        Set4(t, 0, 0,  1, 1,   0, 0,   0, 0,   0, 0);
        Set4(t, 0, 1,  5, 6,   1, 2,   0, 0,   0, 0);
        Set4(t, 0, 2,  7, 8,   4, 6,   1, 3,   0, 0);
        Set4(t, 0, 3,  7, 9,   6, 8,   5, 7,   3, 5);
        Set4(t, 0, 4,  7, 10,  6, 9,   5, 8,   3, 6);
        Set4(t, 0, 5,  7, 11,  6, 10,  5, 9,   4, 7);
        Set4(t, 0, 6,  15, 13, 6, 11,  5, 10,  4, 9);
        Set4(t, 0, 7,  11, 13, 14, 13, 5, 11,  4, 10);
        Set4(t, 0, 8,  8, 13,  10, 13, 13, 13, 4, 11);
        Set4(t, 0, 9,  15, 14, 14, 14, 9, 13,  12, 13);
        Set4(t, 0, 10, 11, 14, 10, 14, 13, 14, 12, 14);
        Set4(t, 0, 11, 15, 15, 14, 15, 9, 14,  8, 14);
        Set4(t, 0, 12, 11, 15, 10, 15, 13, 15, 12, 15);
        Set4(t, 0, 13, 15, 16, 1, 15,  9, 15,  8, 15);
        Set4(t, 0, 14, 11, 16, 14, 16, 13, 16, 12, 16);
        Set4(t, 0, 15, 7, 16,  10, 16, 9, 16,  8, 16);
        Set4(t, 0, 16, 4, 16,  6, 16,  5, 16,  1, 16);

        // Table 1: 2 <= nC < 4 (ITU-T H.264 Table 9-5)
        Set4(t, 1, 0,  3, 2,   0, 0,   0, 0,   0, 0);
        Set4(t, 1, 1,  11, 6,  2, 2,   0, 0,   0, 0);
        Set4(t, 1, 2,  7, 6,   7, 5,   3, 3,   0, 0);
        Set4(t, 1, 3,  7, 7,   10, 6,  9, 6,   5, 4);
        Set4(t, 1, 4,  7, 8,   6, 6,   5, 6,   4, 4);
        Set4(t, 1, 5,  4, 8,   6, 7,   5, 7,   6, 5);
        Set4(t, 1, 6,  7, 9,   6, 8,   5, 8,   8, 6);
        Set4(t, 1, 7,  15, 11, 6, 9,   5, 9,   4, 6);
        Set4(t, 1, 8,  11, 11, 14, 11, 13, 11, 4, 7);
        Set4(t, 1, 9,  15, 12, 10, 11, 9, 11,  12, 11);
        Set4(t, 1, 10, 11, 12, 14, 12, 13, 12, 8, 11);
        Set4(t, 1, 11, 8, 12,  10, 12, 9, 12,  12, 12);
        Set4(t, 1, 12, 15, 13, 14, 13, 13, 13, 12, 13);
        Set4(t, 1, 13, 11, 13, 10, 13, 9, 13,  8, 13);
        Set4(t, 1, 14, 7, 13,  11, 14, 6, 13,  1, 13);
        Set4(t, 1, 15, 9, 14,  8, 14,  10, 14, 1, 14);
        Set4(t, 1, 16, 7, 14,  6, 14,  5, 14,  4, 14);

        // Table 2: 4 <= nC < 8 (ITU-T H.264 Table 9-5)
        Set4(t, 2, 0,  15, 4,  0, 0,   0, 0,   0, 0);
        Set4(t, 2, 1,  15, 6,  14, 4,  0, 0,   0, 0);
        Set4(t, 2, 2,  11, 6,  15, 5,  13, 4,  0, 0);
        Set4(t, 2, 3,  8, 6,   12, 5,  14, 5,  12, 4);
        Set4(t, 2, 4,  15, 7,  10, 5,  11, 5,  11, 4);
        Set4(t, 2, 5,  11, 7,  8, 5,   9, 5,   10, 4);
        Set4(t, 2, 6,  9, 7,   14, 6,  13, 6,  9, 4);
        Set4(t, 2, 7,  8, 7,   10, 6,  9, 6,   8, 4);
        Set4(t, 2, 8,  15, 8,  14, 7,  13, 7,  13, 5);
        Set4(t, 2, 9,  11, 8,  14, 8,  10, 7,  12, 6);
        Set4(t, 2, 10, 15, 9,  10, 8,  13, 8,  12, 7);
        Set4(t, 2, 11, 11, 9,  14, 9,  9, 8,   12, 8);
        Set4(t, 2, 12, 8, 9,   10, 9,  13, 9,  8, 8);
        Set4(t, 2, 13, 13, 10, 7, 9,   9, 9,   12, 9);
        Set4(t, 2, 14, 9, 10,  12, 10, 11, 10, 10, 10);
        Set4(t, 2, 15, 5, 10,  8, 10,  7, 10,  6, 10);
        Set4(t, 2, 16, 1, 10,  4, 10,  3, 10,  2, 10);

        return t;
    }

    private static void Set4(AvcVlcCode[,,] t, int tbl, int tc,
        int c0, int l0, int c1, int l1, int c2, int l2, int c3, int l3)
    {
        t[tbl, tc, 0] = new((ushort)c0, (byte)l0);
        t[tbl, tc, 1] = new((ushort)c1, (byte)l1);
        t[tbl, tc, 2] = new((ushort)c2, (byte)l2);
        t[tbl, tc, 3] = new((ushort)c3, (byte)l3);
    }

    private static AvcVlcCode[,] BuildTotalZerosTable()
    {
        // ITU-T H.264 Table 9-7: total_zeros for TotalCoeff 1..15
        var z = new AvcVlcCode[15, 16];
        SetRow(z, 0, [new(1,1), new(3,3), new(2,3), new(3,4), new(2,4), new(3,5), new(2,5), new(3,6), new(2,6), new(3,7), new(2,7), new(3,8), new(2,8), new(3,9), new(2,9), new(1,9)]);
        SetRow(z, 1, [new(7,3), new(6,3), new(5,3), new(4,3), new(3,3), new(5,4), new(4,4), new(3,4), new(2,4), new(3,5), new(2,5), new(3,6), new(2,6), new(1,6), new(0,6)]);
        SetRow(z, 2, [new(5,4), new(7,3), new(6,3), new(5,3), new(4,4), new(3,4), new(4,3), new(3,3), new(2,4), new(3,5), new(2,5), new(1,6), new(1,5), new(0,6)]);
        SetRow(z, 3, [new(3,5), new(7,3), new(5,4), new(4,4), new(6,3), new(5,3), new(4,3), new(3,4), new(3,3), new(2,4), new(2,5), new(0,5), new(1,5)]);
        SetRow(z, 4, [new(5,4), new(4,4), new(3,4), new(7,3), new(6,3), new(5,3), new(4,3), new(3,3), new(2,4), new(1,5), new(1,4), new(0,5)]);
        SetRow(z, 5, [new(1,6), new(1,5), new(7,3), new(6,3), new(5,3), new(4,3), new(3,3), new(2,3), new(1,4), new(1,3), new(0,6)]);
        SetRow(z, 6, [new(1,6), new(1,5), new(5,3), new(4,3), new(3,3), new(3,2), new(2,3), new(1,4), new(1,3), new(0,6)]);
        SetRow(z, 7, [new(1,6), new(1,4), new(1,5), new(3,3), new(3,2), new(2,2), new(2,3), new(1,3), new(0,6)]);
        SetRow(z, 8, [new(1,6), new(0,6), new(1,4), new(3,2), new(2,2), new(1,3), new(1,2), new(1,5)]);
        SetRow(z, 9, [new(1,5), new(0,5), new(1,3), new(3,2), new(2,2), new(1,2), new(1,4)]);
        SetRow(z, 10, [new(0,4), new(1,4), new(1,3), new(2,3), new(1,1), new(3,3)]);
        SetRow(z, 11, [new(0,4), new(1,4), new(1,2), new(1,1), new(1,3)]);
        SetRow(z, 12, [new(0,3), new(1,3), new(1,2), new(1,1)]);
        SetRow(z, 13, [new(0,2), new(1,2), new(1,1)]);
        SetRow(z, 14, [new(0,1), new(1,1)]);
        return z;
    }

    private static void SetRow(AvcVlcCode[,] table, int row, AvcVlcCode[] codes)
    {
        for (int i = 0; i < codes.Length; i++)
            table[row, i] = codes[i];
    }
}

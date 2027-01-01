using System.Runtime.CompilerServices;

namespace Morion.Graphics.Vectors;

/// <summary>QR Code 編碼模式（ISO/IEC 18004）。</summary>
public enum QrEncodingMode : byte
{
    /// <summary>依輸入內容自動挑選最小容量模式（Numeric → Alphanumeric → Byte UTF-8）。</summary>
    Auto = 0,

    /// <summary>純數字模式（0–9）。</summary>
    Numeric = 1,

    /// <summary>英數字模式（0–9、A–Z、空白與 $%*+-./:）。</summary>
    Alphanumeric = 2,

    /// <summary>位元組模式（UTF-8）。</summary>
    Byte = 3
}

/// <summary>
/// ISO/IEC 18004 QR Code Version 1–40 編譯期 RVA 常數表（格式資訊 BCH(15,5)、版本資訊 BCH(18,6)、
/// 全 40 版本 × 4 級別 Reed-Solomon 區塊配置與對齊圖樣中心座標）。
/// </summary>
internal static class QrCodeTables
{
    internal const int MinVersion = 1;
    internal const int MaxVersion = 40;

    // 32 個經 0x5412 遮罩之合法 BCH(15,5) QR 格式資訊碼字（索引 = (ecBits << 3) | maskPattern）
    private static readonly ushort[] s_formatBchTable =
    [
        0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0,
        0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976,
        0x1689, 0x13BE, 0x1CE7, 0x19D0, 0x0762, 0x0255, 0x0D0C, 0x083B,
        0x355F, 0x3068, 0x3F31, 0x3A06, 0x24B4, 0x2183, 0x2EDA, 0x2BED
    ];

    internal static ReadOnlySpan<ushort> FormatBchTable => s_formatBchTable;

    // 34 個 Version 7–40 之 BCH(18,6) 版本資訊碼字（索引 = version - 7，生成多項式 0x1F25）
    private static readonly uint[] s_versionBchTable =
    [
        0x07C94u, 0x085BCu, 0x09A99u, 0x0A4D3u, 0x0BBF6u, 0x0C762u,
        0x0D847u, 0x0E60Du, 0x0F928u, 0x10B78u, 0x1145Du, 0x12A17u,
        0x13532u, 0x149A6u, 0x15683u, 0x168C9u, 0x177ECu, 0x18EC4u,
        0x191E1u, 0x1AFABu, 0x1B08Eu, 0x1CC1Au, 0x1D33Fu, 0x1ED75u,
        0x1F250u, 0x209D5u, 0x216F0u, 0x228BAu, 0x2379Fu, 0x24B0Bu,
        0x2542Eu, 0x26A64u, 0x27541u, 0x28C69u
    ];

    internal static ReadOnlySpan<uint> VersionBchTable => s_versionBchTable;

    internal readonly record struct QrEcSpec(
        byte EcPerBlock,
        byte Group1Blocks,
        byte Group1Data,
        byte Group2Blocks,
        byte Group2Data)
    {
        internal int TotalBlocks => Group1Blocks + Group2Blocks;
        internal int TotalDataCodewords => (Group1Blocks * Group1Data) + (Group2Blocks * Group2Data);
        internal int TotalEcCodewords => TotalBlocks * EcPerBlock;
        internal int TotalCodewords => TotalDataCodewords + TotalEcCodewords;
    }

    // ISO/IEC 18004 Table 9：Version 1..40 × EC Level (L=0, M=1, Q=2, H=3)，每筆 5 bytes
    // (EcPerBlock, Group1Blocks, Group1Data, Group2Blocks, Group2Data)
    private static ReadOnlySpan<byte> EcSpecBytes =>
    [
        // Version  1 (L, M, Q, H)
         7,  1,  19,  0,   0,  10,  1,  16,  0,   0,  13,  1,  13,  0,   0,  17,  1,   9,  0,   0,
        // Version  2 (L, M, Q, H)
        10,  1,  34,  0,   0,  16,  1,  28,  0,   0,  22,  1,  22,  0,   0,  28,  1,  16,  0,   0,
        // Version  3 (L, M, Q, H)
        15,  1,  55,  0,   0,  26,  1,  44,  0,   0,  18,  2,  17,  0,   0,  22,  2,  13,  0,   0,
        // Version  4 (L, M, Q, H)
        20,  1,  80,  0,   0,  18,  2,  32,  0,   0,  26,  2,  24,  0,   0,  16,  4,   9,  0,   0,
        // Version  5 (L, M, Q, H)
        26,  1, 108,  0,   0,  24,  2,  43,  0,   0,  18,  2,  15,  2,  16,  22,  2,  11,  2,  12,
        // Version  6 (L, M, Q, H)
        18,  2,  68,  0,   0,  16,  4,  27,  0,   0,  24,  4,  19,  0,   0,  28,  4,  15,  0,   0,
        // Version  7 (L, M, Q, H)
        20,  2,  78,  0,   0,  18,  4,  31,  0,   0,  18,  2,  14,  4,  15,  26,  4,  13,  1,  14,
        // Version  8 (L, M, Q, H)
        24,  2,  97,  0,   0,  22,  2,  38,  2,  39,  22,  4,  18,  2,  19,  26,  4,  14,  2,  15,
        // Version  9 (L, M, Q, H)
        30,  2, 116,  0,   0,  22,  3,  36,  2,  37,  20,  4,  16,  4,  17,  24,  4,  12,  4,  13,
        // Version 10 (L, M, Q, H)
        18,  2,  68,  2,  69,  26,  4,  43,  1,  44,  24,  6,  19,  2,  20,  28,  6,  15,  2,  16,
        // Version 11 (L, M, Q, H)
        20,  4,  81,  0,   0,  30,  1,  50,  4,  51,  28,  4,  22,  4,  23,  24,  3,  12,  8,  13,
        // Version 12 (L, M, Q, H)
        24,  2,  92,  2,  93,  22,  6,  36,  2,  37,  26,  4,  20,  6,  21,  28,  7,  14,  4,  15,
        // Version 13 (L, M, Q, H)
        26,  4, 107,  0,   0,  22,  8,  37,  1,  38,  24,  8,  20,  4,  21,  22, 12,  11,  4,  12,
        // Version 14 (L, M, Q, H)
        30,  3, 115,  1, 116,  24,  4,  40,  5,  41,  20, 11,  16,  5,  17,  24, 11,  12,  5,  13,
        // Version 15 (L, M, Q, H)
        22,  5,  87,  1,  88,  24,  5,  41,  5,  42,  30,  5,  24,  7,  25,  24, 11,  12,  7,  13,
        // Version 16 (L, M, Q, H)
        24,  5,  98,  1,  99,  28,  7,  45,  3,  46,  24, 15,  19,  2,  20,  30,  3,  15, 13,  16,
        // Version 17 (L, M, Q, H)
        28,  1, 107,  5, 108,  28, 10,  46,  1,  47,  28,  1,  22, 15,  23,  28,  2,  14, 17,  15,
        // Version 18 (L, M, Q, H)
        30,  5, 120,  1, 121,  26,  9,  43,  4,  44,  28, 17,  22,  1,  23,  28,  2,  14, 19,  15,
        // Version 19 (L, M, Q, H)
        28,  3, 113,  4, 114,  26,  3,  44, 11,  45,  26, 17,  21,  4,  22,  26,  9,  13, 16,  14,
        // Version 20 (L, M, Q, H)
        28,  3, 107,  5, 108,  26,  3,  41, 13,  42,  30, 15,  24,  5,  25,  28, 15,  15, 10,  16,
        // Version 21 (L, M, Q, H)
        28,  4, 116,  4, 117,  26, 17,  42,  0,   0,  28, 17,  22,  6,  23,  30, 19,  16,  6,  17,
        // Version 22 (L, M, Q, H)
        28,  2, 111,  7, 112,  28, 17,  46,  0,   0,  30,  7,  24, 16,  25,  24, 34,  13,  0,   0,
        // Version 23 (L, M, Q, H)
        30,  4, 121,  5, 122,  28,  4,  47, 14,  48,  30, 11,  24, 14,  25,  30, 16,  15, 14,  16,
        // Version 24 (L, M, Q, H)
        30,  6, 117,  4, 118,  28,  6,  45, 14,  46,  30, 11,  24, 16,  25,  30, 30,  16,  2,  17,
        // Version 25 (L, M, Q, H)
        26,  8, 106,  4, 107,  28,  8,  47, 13,  48,  30,  7,  24, 22,  25,  30, 22,  15, 13,  16,
        // Version 26 (L, M, Q, H)
        28, 10, 114,  2, 115,  28, 19,  46,  4,  47,  28, 28,  22,  6,  23,  30, 33,  16,  4,  17,
        // Version 27 (L, M, Q, H)
        30,  8, 122,  4, 123,  28, 22,  45,  3,  46,  30,  8,  23, 26,  24,  30, 12,  15, 28,  16,
        // Version 28 (L, M, Q, H)
        30,  3, 117, 10, 118,  28,  3,  45, 23,  46,  30,  4,  24, 31,  25,  30, 11,  15, 31,  16,
        // Version 29 (L, M, Q, H)
        30,  7, 116,  7, 117,  28, 21,  45,  7,  46,  30,  1,  23, 37,  24,  30, 19,  15, 26,  16,
        // Version 30 (L, M, Q, H)
        30,  5, 115, 10, 116,  28, 19,  47, 10,  48,  30, 15,  24, 25,  25,  30, 23,  15, 25,  16,
        // Version 31 (L, M, Q, H)
        30, 13, 115,  3, 116,  28,  2,  46, 29,  47,  30, 42,  24,  1,  25,  30, 23,  15, 28,  16,
        // Version 32 (L, M, Q, H)
        30, 17, 115,  0,   0,  28, 10,  46, 23,  47,  30, 10,  24, 35,  25,  30, 19,  15, 35,  16,
        // Version 33 (L, M, Q, H)
        30, 17, 115,  1, 116,  28, 14,  46, 21,  47,  30, 29,  24, 19,  25,  30, 11,  15, 46,  16,
        // Version 34 (L, M, Q, H)
        30, 13, 115,  6, 116,  28, 14,  46, 23,  47,  30, 44,  24,  7,  25,  30, 59,  16,  1,  17,
        // Version 35 (L, M, Q, H)
        30, 12, 121,  7, 122,  28, 12,  47, 26,  48,  30, 39,  24, 14,  25,  30, 22,  15, 41,  16,
        // Version 36 (L, M, Q, H)
        30,  6, 121, 14, 122,  28,  6,  47, 34,  48,  30, 46,  24, 10,  25,  30,  2,  15, 64,  16,
        // Version 37 (L, M, Q, H)
        30, 17, 122,  4, 123,  28, 29,  46, 14,  47,  30, 49,  24, 10,  25,  30, 24,  15, 46,  16,
        // Version 38 (L, M, Q, H)
        30,  4, 122, 18, 123,  28, 13,  46, 32,  47,  30, 48,  24, 14,  25,  30, 42,  15, 32,  16,
        // Version 39 (L, M, Q, H)
        30, 20, 117,  4, 118,  28, 40,  47,  7,  48,  30, 43,  24, 22,  25,  30, 10,  15, 67,  16,
        // Version 40 (L, M, Q, H)
        30, 19, 118,  6, 119,  28, 18,  47, 31,  48,  30, 34,  24, 34,  25,  30, 20,  15, 61,  16
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static QrEcSpec GetEcSpec(int version, int ecIdx)
    {
        if ((uint)(version - 1) >= MaxVersion || (uint)ecIdx >= 4u)
            return default;
        int off = (((version - 1) * 4) + ecIdx) * 5;
        ReadOnlySpan<byte> t = EcSpecBytes;
        return new QrEcSpec(t[off], t[off + 1], t[off + 2], t[off + 3], t[off + 4]);
    }

    internal static ReadOnlySpan<byte> GetAlignmentCenters(int version) => version switch
    {
        1 => [],
        2 => [6, 18],
        3 => [6, 22],
        4 => [6, 26],
        5 => [6, 30],
        6 => [6, 34],
        7 => [6, 22, 38],
        8 => [6, 24, 42],
        9 => [6, 26, 46],
        10 => [6, 28, 50],
        11 => [6, 30, 54],
        12 => [6, 32, 58],
        13 => [6, 34, 62],
        14 => [6, 26, 46, 66],
        15 => [6, 26, 48, 70],
        16 => [6, 26, 50, 74],
        17 => [6, 30, 54, 78],
        18 => [6, 30, 56, 82],
        19 => [6, 30, 58, 86],
        20 => [6, 34, 62, 90],
        21 => [6, 28, 50, 72, 94],
        22 => [6, 26, 50, 74, 98],
        23 => [6, 30, 54, 78, 102],
        24 => [6, 28, 54, 80, 106],
        25 => [6, 32, 58, 84, 110],
        26 => [6, 30, 58, 86, 114],
        27 => [6, 34, 62, 90, 118],
        28 => [6, 26, 50, 74, 98, 122],
        29 => [6, 30, 54, 78, 102, 126],
        30 => [6, 26, 52, 78, 104, 130],
        31 => [6, 30, 56, 82, 108, 134],
        32 => [6, 34, 60, 86, 110, 138],
        33 => [6, 30, 58, 86, 114, 142],
        34 => [6, 34, 62, 90, 118, 146],
        35 => [6, 30, 54, 78, 102, 126, 150],
        36 => [6, 24, 50, 76, 102, 128, 154],
        37 => [6, 28, 54, 80, 106, 132, 158],
        38 => [6, 32, 58, 84, 110, 136, 162],
        39 => [6, 26, 54, 82, 110, 138, 166],
        40 => [6, 30, 58, 86, 114, 142, 170],
        _ => []
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetDimension(int version) => 17 + (4 * version);

    /// <summary>ISO/IEC 18004 表 3：取得指定版本與編碼模式（1=Numeric, 2=Alphanumeric, 4=Byte）之字元計數欄位元數。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetCharCountBits(int version, int mode) => mode switch
    {
        1 => version <= 9 ? 10 : (version <= 26 ? 12 : 14),
        2 => version <= 9 ? 9 : (version <= 26 ? 11 : 13),
        4 => version <= 9 ? 8 : 16,
        _ => 0
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int EcIndexToFormatBits(int ecIdx) => ecIdx switch
    {
        0 => 1, // L -> 01
        1 => 0, // M -> 00
        2 => 3, // Q -> 11
        _ => 2  // H -> 10
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool EvaluateMask(int pattern, int r, int c) => pattern switch
    {
        0 => ((r + c) & 1) == 0,
        1 => (r & 1) == 0,
        2 => (c % 3) == 0,
        3 => ((r + c) % 3) == 0,
        4 => (((r / 2) + (c / 3)) & 1) == 0,
        5 => (((r * c) & 1) + ((r * c) % 3)) == 0,
        6 => ((((r * c) & 1) + ((r * c) % 3)) & 1) == 0,
        7 => ((((r + c) & 1) + ((r * c) % 3)) & 1) == 0,
        _ => false
    };

    internal static void MarkFunctionPatterns(Span<byte> isFunc, int version, int dim)
    {
        MarkRect(isFunc, dim, 0, 0, 9, 9);
        MarkRect(isFunc, dim, dim - 8, 0, 8, 9);
        MarkRect(isFunc, dim, 0, dim - 8, 9, 8);

        for (int i = 0; i < dim; i++)
        {
            isFunc[(6 * dim) + i] = 1;
            isFunc[(i * dim) + 6] = 1;
        }

        ReadOnlySpan<byte> centers = GetAlignmentCenters(version);
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                int cy = centers[i];
                int cx = centers[j];
                if ((cy <= 8 && cx <= 8) || (cy <= 8 && cx >= dim - 8) || (cy >= dim - 8 && cx <= 8))
                    continue;
                MarkRect(isFunc, dim, cx - 2, cy - 2, 5, 5);
            }
        }

        if (version >= 7)
        {
            MarkRect(isFunc, dim, dim - 11, 0, 3, 6);
            MarkRect(isFunc, dim, 0, dim - 11, 6, 3);
        }
    }

    private static void MarkRect(Span<byte> grid, int dim, int x0, int y0, int w, int h)
    {
        int yStart = Math.Max(0, y0);
        int yEnd = Math.Min(dim, y0 + h);
        int xStart = Math.Max(0, x0);
        int xEnd = Math.Min(dim, x0 + w);
        for (int y = yStart; y < yEnd; y++)
        {
            int off = y * dim;
            for (int x = xStart; x < xEnd; x++)
            {
                grid[off + x] = 1;
            }
        }
    }

    /// <summary>查找英數字模式索引；不屬於 Alphanumeric 字元集時回傳 -1。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetAlphanumericIndex(char ch)
    {
        if ((uint)(ch - '0') <= 9u) return ch - '0';
        if ((uint)(ch - 'A') <= 25u) return 10 + (ch - 'A');
        return ch switch
        {
            ' ' => 36,
            '$' => 37,
            '%' => 38,
            '*' => 39,
            '+' => 40,
            '-' => 41,
            '.' => 42,
            '/' => 43,
            ':' => 44,
            _ => -1
        };
    }

    /// <summary>QR Code GF(256)（本原多項式 0x11D，生成根始於 α^0）Reed-Solomon 糾錯編碼器。</summary>
    internal static class ReedSolomon
    {
        private static readonly byte[] s_exp = BuildExp();
        private static readonly byte[] s_log = BuildLog(s_exp);

        private static byte[] BuildExp()
        {
            byte[] e = new byte[512];
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                e[i] = (byte)x;
                e[i + 255] = (byte)x;
                x <<= 1;
                if ((x & 0x100) != 0) x ^= 0x11D;
            }
            e[510] = e[0];
            e[511] = e[1];
            return e;
        }

        private static byte[] BuildLog(byte[] e)
        {
            byte[] l = new byte[256];
            for (int i = 0; i < 255; i++) l[e[i]] = (byte)i;
            return l;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte Mul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : s_exp[s_log[a] + s_log[b]];

        internal static void ComputeEcBytes(ReadOnlySpan<byte> data, Span<byte> dstEc)
        {
            int ecLen = dstEc.Length;
            Span<byte> gen = stackalloc byte[ecLen + 1];
            gen.Clear();
            gen[0] = 1;

            for (int i = 0; i < ecLen; i++)
            {
                byte root = s_exp[i];
                for (int j = i + 1; j >= 1; j--)
                {
                    gen[j] ^= Mul(gen[j - 1], root);
                }
            }

            dstEc.Clear();
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ dstEc[0]);
                for (int j = 0; j < ecLen - 1; j++) dstEc[j] = dstEc[j + 1];
                dstEc[ecLen - 1] = 0;
                if (factor != 0)
                {
                    for (int j = 0; j < ecLen; j++)
                    {
                        dstEc[j] ^= Mul(gen[j + 1], factor);
                    }
                }
            }
        }
    }
}

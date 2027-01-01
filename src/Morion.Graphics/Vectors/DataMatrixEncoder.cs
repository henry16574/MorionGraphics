using System.Buffers;
using System.Text;

namespace Morion.Graphics.Vectors;

/// <summary>DataMatrix ECC 200 編碼模式（ISO/IEC 16022）。</summary>
public enum DataMatrixEncodingMode : byte
{
    /// <summary>依輸入內容自動選擇最佳編碼模式（C40 → ASCII → Base256）。</summary>
    Auto = 0,

    /// <summary>標準 ASCII 模式。</summary>
    Ascii = 1,

    /// <summary>Base256 位元組（UTF-8）模式。</summary>
    Base256 = 2,

    /// <summary>C40 大寫英數字壓縮模式。</summary>
    C40 = 3
}

/// <summary>DataMatrix ECC 200 編碼結果模組矩陣。</summary>
public readonly record struct DataMatrixResult(int Rows, int Columns, bool[] Modules)
{
    /// <summary>查詢指定座標是否為深色模組。</summary>
    public bool GetModule(int row, int col)
    {
        if ((uint)row >= (uint)Rows || (uint)col >= (uint)Columns) return false;
        return Modules[(row * Columns) + col];
    }
}

/// <summary>
/// 純託管、零外部相依、NativeAOT 相容之 ISO/IEC 16022 DataMatrix ECC 200 編碼器
/// （支援 10×10 至 48×48 正方形符號、ASCII / C40 / Base256 模式與 GF(256) <c>0x12D</c> Reed-Solomon 糾錯）。
/// </summary>
public static class DataMatrixEncoder
{
    private static ReadOnlySpan<byte> SymbolSpecs =>
    [
        10, 1,   3,  5,
        12, 1,   5,  7,
        14, 1,   8, 10,
        16, 1,  12, 12,
        18, 1,  18, 14,
        20, 1,  22, 18,
        22, 1,  30, 20,
        24, 1,  36, 24,
        26, 1,  44, 28,
        32, 2,  62, 36,
        36, 2,  86, 42,
        40, 2, 114, 48,
        44, 2, 144, 56,
        48, 2, 174, 68
    ];

    /// <summary>將文字編碼為不可變 <see cref="DataMatrixResult"/> 模組矩陣。</summary>
    public static DataMatrixResult Encode(
        ReadOnlySpan<char> payload,
        DataMatrixEncodingMode mode = DataMatrixEncodingMode.Auto)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Invalid DataMatrix encoding mode.");

        byte[] tmp = ArrayPool<byte>.Shared.Rent(48 * 48);
        try
        {
            if (!TryEncodeInto(payload, tmp, out int rows, out int cols, mode))
            {
                throw new ArgumentException("Payload exceeds supported DataMatrix ECC 200 symbol capacity (48x48).", nameof(payload));
            }

            int total = rows * cols;
            bool[] modules = new bool[total];
            for (int i = 0; i < total; i++)
            {
                modules[i] = tmp[i] == 0;
            }
            return new DataMatrixResult(rows, cols, modules);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp, clearArray: false);
        }
    }

    /// <summary>
    /// 將文字零堆積編碼至呼叫端緩衝區 <paramref name="destinationModules"/>（列優先，<c>0</c> = 深色模組、<c>255</c> = 淺色模組）。
    /// 超出 48×48 容量或目標緩衝區不足時回傳 <see langword="false"/>。
    /// </summary>
    public static bool TryEncodeInto(
        ReadOnlySpan<char> payload,
        Span<byte> destinationModules,
        out int rows,
        out int columns,
        DataMatrixEncodingMode mode = DataMatrixEncodingMode.Auto)
    {
        rows = 0;
        columns = 0;
        if (!Enum.IsDefined(mode))
            return false;

        DataMatrixEncodingMode effective = mode == DataMatrixEncodingMode.Auto ? SelectAutoMode(payload) : mode;
        Span<byte> encBuf = stackalloc byte[200];
        if (!TryBuildPayloadCodewords(payload, effective, encBuf, out int pLen))
            return false;

        ReadOnlySpan<byte> specs = SymbolSpecs;
        int symSize = 0, regions = 0, dataCw = 0, ecCw = 0;
        for (int si = 0; si < specs.Length; si += 4)
        {
            if (specs[si + 2] >= pLen)
            {
                symSize = specs[si];
                regions = specs[si + 1];
                dataCw = specs[si + 2];
                ecCw = specs[si + 3];
                break;
            }
        }
        if (symSize == 0)
            return false;

        int totalModules = symSize * symSize;
        if (destinationModules.Length < totalModules)
            return false;

        Span<byte> codewords = stackalloc byte[dataCw + ecCw];
        encBuf.Slice(0, pLen).CopyTo(codewords);
        for (int i = pLen; i < dataCw; i++)
        {
            codewords[i] = i == pLen
                ? (byte)129
                : (byte)(((129 + (((149 * (i + 1)) % 253) + 1)) % 254) + 1);
        }
        DmReedSolomon.ComputeEc(codewords.Slice(0, dataCw), codewords.Slice(dataCw, ecCw));

        int regSize = symSize / regions;
        int regData = regSize - 2;
        int dataN = regData * regions;
        Span<byte> dataGrid = stackalloc byte[dataN * dataN];
        dataGrid.Clear();
        UtahWrite(dataGrid, dataN, dataN, codewords);

        Span<byte> dst = destinationModules.Slice(0, totalModules);
        dst.Fill(255);

        for (int ry = 0; ry < regions; ry++)
        {
            for (int rx = 0; rx < regions; rx++)
            {
                int oy = ry * regSize;
                int ox = rx * regSize;
                for (int i = 0; i < regSize; i++)
                {
                    dst[((oy + i) * symSize) + ox] = 0;
                    dst[((oy + regSize - 1) * symSize) + ox + i] = 0;
                    if ((i & 1) == 0) dst[(oy * symSize) + ox + i] = 0;
                    if ((i & 1) == 1) dst[((oy + i) * symSize) + ox + regSize - 1] = 0;
                }
                for (int y = 0; y < regData; y++)
                {
                    int srcOff = ((ry * regData) + y) * dataN + (rx * regData);
                    int dstOff = ((oy + 1 + y) * symSize) + ox + 1;
                    for (int x = 0; x < regData; x++)
                    {
                        if (dataGrid[srcOff + x] != 0)
                            dst[dstOff + x] = 0;
                    }
                }
            }
        }

        rows = symSize;
        columns = symSize;
        return true;
    }

    private static DataMatrixEncodingMode SelectAutoMode(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] > 127) return DataMatrixEncodingMode.Base256;
        }
        return DataMatrixEncodingMode.Ascii;
    }

    private static bool TryBuildPayloadCodewords(
        ReadOnlySpan<char> text,
        DataMatrixEncodingMode mode,
        Span<byte> payload,
        out int pLen)
    {
        pLen = 0;
        if (mode == DataMatrixEncodingMode.Base256)
        {
            int utf8Len = Encoding.UTF8.GetByteCount(text);
            if (utf8Len > 172 || utf8Len + 2 > payload.Length) return false;
            byte[] utf8Arr = ArrayPool<byte>.Shared.Rent(Math.Max(1, utf8Len));
            try
            {
                Span<byte> utf8 = utf8Arr.AsSpan(0, utf8Len);
                if (utf8Len > 0) Encoding.UTF8.GetBytes(text, utf8);
                payload[pLen++] = 231;
                int lenPos = pLen + 1;
                payload[pLen++] = (byte)((utf8Len + ((149 * lenPos) % 255) + 1) & 0xFF);
                for (int i = 0; i < utf8Len; i++)
                {
                    int pos1 = pLen + 1;
                    payload[pLen++] = (byte)((utf8[i] + ((149 * pos1) % 255) + 1) & 0xFF);
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(utf8Arr, clearArray: false);
            }
        }

        if (mode == DataMatrixEncodingMode.C40)
        {
            int needed = 2 + (((text.Length + 2) / 3) * 2);
            if (needed > payload.Length) return false;
            payload[pLen++] = 230;
            for (int i = 0; i < text.Length; i += 3)
            {
                int c0 = MapC40Char(text[i]);
                int c1 = i + 1 < text.Length ? MapC40Char(text[i + 1]) : 3;
                int c2 = i + 2 < text.Length ? MapC40Char(text[i + 2]) : 3;
                int full = (1600 * c0) + (40 * c1) + c2 + 1;
                payload[pLen++] = (byte)(full >> 8);
                payload[pLen++] = (byte)(full & 0xFF);
            }
            payload[pLen++] = 254;
            return true;
        }

        // ASCII mode
        if (text.Length > payload.Length) return false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] > 127) return false;
            payload[pLen++] = (byte)(text[i] + 1);
        }
        return true;
    }

    private static int MapC40Char(char c) => c switch
    {
        ' ' => 3,
        >= '0' and <= '9' => 4 + (c - '0'),
        >= 'A' and <= 'Z' => 14 + (c - 'A'),
        _ => 3
    };

    private static void UtahWrite(Span<byte> grid, int nrow, int ncol, ReadOnlySpan<byte> codewords)
    {
        Span<byte> visited = stackalloc byte[nrow * ncol];
        visited.Clear();
        int row = 4, col = 0, cwIdx = 0;

        while (true)
        {
            if (row == nrow && col == 0)
                UtahCorner1(grid, visited, nrow, ncol, codewords, cwIdx++);
            else if (row == nrow - 2 && col == 0 && (ncol % 4 != 0))
                UtahCorner2(grid, visited, nrow, ncol, codewords, cwIdx++);
            else if (row == nrow - 2 && col == 0 && (ncol % 8 == 4))
                UtahCorner3(grid, visited, nrow, ncol, codewords, cwIdx++);
            else if (row == nrow + 4 && col == 2 && (ncol % 8 == 0))
                UtahCorner4(grid, visited, nrow, ncol, codewords, cwIdx++);

            do
            {
                if (row < nrow && col >= 0 && visited[(row * ncol) + col] == 0)
                    UtahBlock(grid, visited, nrow, ncol, row, col, codewords, cwIdx++);
                row -= 2; col += 2;
            } while (row >= 0 && col < ncol);
            row += 1; col += 3;

            do
            {
                if (row >= 0 && col < ncol && visited[(row * ncol) + col] == 0)
                    UtahBlock(grid, visited, nrow, ncol, row, col, codewords, cwIdx++);
                row += 2; col -= 2;
            } while (row < nrow && col >= 0);
            row += 3; col += 1;

            if (row >= nrow && col >= ncol) break;
        }

        if (visited[((nrow - 1) * ncol) + (ncol - 1)] == 0)
        {
            grid[((nrow - 1) * ncol) + (ncol - 1)] = 1;
            grid[((nrow - 2) * ncol) + (ncol - 2)] = 1;
        }
    }

    private static void TouchModule(Span<byte> grid, Span<byte> visited, int nrow, int ncol, int r, int c, ReadOnlySpan<byte> cw, int cwIdx, int bit)
    {
        if (r < 0) { r += nrow; c += 4 - ((nrow + 4) & 7); }
        if (c < 0) { c += ncol; r += 4 - ((ncol + 4) & 7); }
        int pos = (r * ncol) + c;
        visited[pos] = 1;
        if ((uint)cwIdx >= (uint)cw.Length) return;
        grid[pos] = (byte)((cw[cwIdx] >> (8 - bit)) & 1);
    }

    private static void UtahBlock(Span<byte> g, Span<byte> v, int nr, int nc, int r, int c, ReadOnlySpan<byte> cw, int idx)
    {
        TouchModule(g, v, nr, nc, r - 2, c - 2, cw, idx, 1);
        TouchModule(g, v, nr, nc, r - 2, c - 1, cw, idx, 2);
        TouchModule(g, v, nr, nc, r - 1, c - 2, cw, idx, 3);
        TouchModule(g, v, nr, nc, r - 1, c - 1, cw, idx, 4);
        TouchModule(g, v, nr, nc, r - 1, c, cw, idx, 5);
        TouchModule(g, v, nr, nc, r, c - 2, cw, idx, 6);
        TouchModule(g, v, nr, nc, r, c - 1, cw, idx, 7);
        TouchModule(g, v, nr, nc, r, c, cw, idx, 8);
    }

    private static void UtahCorner1(Span<byte> g, Span<byte> v, int nr, int nc, ReadOnlySpan<byte> cw, int idx)
    {
        TouchModule(g, v, nr, nc, nr - 1, 0, cw, idx, 1);
        TouchModule(g, v, nr, nc, nr - 1, 1, cw, idx, 2);
        TouchModule(g, v, nr, nc, nr - 1, 2, cw, idx, 3);
        TouchModule(g, v, nr, nc, 0, nc - 2, cw, idx, 4);
        TouchModule(g, v, nr, nc, 0, nc - 1, cw, idx, 5);
        TouchModule(g, v, nr, nc, 1, nc - 1, cw, idx, 6);
        TouchModule(g, v, nr, nc, 2, nc - 1, cw, idx, 7);
        TouchModule(g, v, nr, nc, 3, nc - 1, cw, idx, 8);
    }

    private static void UtahCorner2(Span<byte> g, Span<byte> v, int nr, int nc, ReadOnlySpan<byte> cw, int idx)
    {
        TouchModule(g, v, nr, nc, nr - 3, 0, cw, idx, 1);
        TouchModule(g, v, nr, nc, nr - 2, 0, cw, idx, 2);
        TouchModule(g, v, nr, nc, nr - 1, 0, cw, idx, 3);
        TouchModule(g, v, nr, nc, 0, nc - 4, cw, idx, 4);
        TouchModule(g, v, nr, nc, 0, nc - 3, cw, idx, 5);
        TouchModule(g, v, nr, nc, 0, nc - 2, cw, idx, 6);
        TouchModule(g, v, nr, nc, 0, nc - 1, cw, idx, 7);
        TouchModule(g, v, nr, nc, 1, nc - 1, cw, idx, 8);
    }

    private static void UtahCorner3(Span<byte> g, Span<byte> v, int nr, int nc, ReadOnlySpan<byte> cw, int idx)
    {
        TouchModule(g, v, nr, nc, nr - 3, 0, cw, idx, 1);
        TouchModule(g, v, nr, nc, nr - 2, 0, cw, idx, 2);
        TouchModule(g, v, nr, nc, nr - 1, 0, cw, idx, 3);
        TouchModule(g, v, nr, nc, 0, nc - 2, cw, idx, 4);
        TouchModule(g, v, nr, nc, 0, nc - 1, cw, idx, 5);
        TouchModule(g, v, nr, nc, 1, nc - 1, cw, idx, 6);
        TouchModule(g, v, nr, nc, 2, nc - 1, cw, idx, 7);
        TouchModule(g, v, nr, nc, 3, nc - 1, cw, idx, 8);
    }

    private static void UtahCorner4(Span<byte> g, Span<byte> v, int nr, int nc, ReadOnlySpan<byte> cw, int idx)
    {
        TouchModule(g, v, nr, nc, nr - 1, 0, cw, idx, 1);
        TouchModule(g, v, nr, nc, nr - 1, nc - 1, cw, idx, 2);
        TouchModule(g, v, nr, nc, 0, nc - 3, cw, idx, 3);
        TouchModule(g, v, nr, nc, 0, nc - 2, cw, idx, 4);
        TouchModule(g, v, nr, nc, 0, nc - 1, cw, idx, 5);
        TouchModule(g, v, nr, nc, 1, nc - 3, cw, idx, 6);
        TouchModule(g, v, nr, nc, 1, nc - 2, cw, idx, 7);
        TouchModule(g, v, nr, nc, 1, nc - 1, cw, idx, 8);
    }

    private static class DmReedSolomon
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
                if ((x & 0x100) != 0) x ^= 0x12D;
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

        private static byte Mul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : s_exp[s_log[a] + s_log[b]];

        internal static void ComputeEc(ReadOnlySpan<byte> data, Span<byte> dstEc)
        {
            int ecLen = dstEc.Length;
            Span<byte> g = stackalloc byte[ecLen + 1];
            g.Clear();
            g[0] = 1;
            for (int i = 1; i <= ecLen; i++)
            {
                byte root = s_exp[i];
                for (int j = i; j >= 1; j--) g[j] ^= Mul(g[j - 1], root);
            }

            dstEc.Clear();
            for (int i = 0; i < data.Length; i++)
            {
                byte f = (byte)(data[i] ^ dstEc[0]);
                for (int j = 0; j < ecLen - 1; j++) dstEc[j] = dstEc[j + 1];
                dstEc[ecLen - 1] = 0;
                if (f != 0)
                {
                    for (int j = 0; j < ecLen; j++) dstEc[j] ^= Mul(g[j + 1], f);
                }
            }
        }
    }
}

// Ported from dav1d 1.4.1 src/qm.c (BSD-2-Clause, VideoLAN & Two Orioles, LLC).
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Codecs.Av1;

/// <summary>
/// AV1 §7.12.3 量化矩陣（Quantization Matrices，<c>using_qmatrix</c> / <c>qm_y/qm_u/qm_v</c> 階層 0..14；15 為平坦矩陣）。
/// 依 <c>dav1d</c> 轉置係數布局預先展開全部 19 種變換尺寸（熱路徑零配置查表）。
/// </summary>
internal static partial class Av1QuantMatrices
{
    private const int NonFlatLevels = 15;
    private const int TxSizeCount = (int)Av1TxSize.Count; // 19

    // 預先展開索引：((qmLevel * 2) + chroma) * 19 + (int)txSize
    private static readonly byte[][] s_tables = BuildAllTables();

    /// <summary>依幀標頭設定與平面／變換尺寸取得對應量化矩陣；未啟用或為平坦階層（15）時回傳空 Span。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetTable(Av1FrameHeader fh, int plane, Av1TxSize tx)
    {
        if (!fh.UsingQMatrix)
            return ReadOnlySpan<byte>.Empty;

        int qmLevel = plane == 0 ? fh.QmY : (plane == 1 ? fh.QmU : fh.QmV);
        if ((uint)qmLevel >= NonFlatLevels)
            return ReadOnlySpan<byte>.Empty;

        return GetMatrix(qmLevel, isChroma: plane != 0, tx);
    }

    /// <summary>依量化階層（0..14）、色度旗標與變換尺寸取得轉置後量化矩陣；15 或越界回傳空 Span。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> GetMatrix(int qmLevel, bool isChroma, Av1TxSize tx)
    {
        if ((uint)qmLevel >= NonFlatLevels || (uint)tx >= TxSizeCount)
            return ReadOnlySpan<byte>.Empty;

        int idx = (((qmLevel * 2) + (isChroma ? 1 : 0)) * TxSizeCount) + (int)tx;
        return s_tables[idx];
    }

    private static byte[][] BuildAllTables()
    {
        var tables = new byte[NonFlatLevels * 2 * TxSizeCount][];
        ReadOnlySpan<byte> rectData = Qm32x16Data;
        ReadOnlySpan<byte> sqTriData = Qm32x32TriData;

        for (int level = 0; level < NonFlatLevels; level++)
        {
            for (int chroma = 0; chroma < 2; chroma++)
            {
                int pairIdx = (level * 2) + chroma;
                ReadOnlySpan<byte> tbl32x16Src = rectData.Slice(pairIdx * 512, 512);
                ReadOnlySpan<byte> tbl32x32Tri = sqTriData.Slice(pairIdx * 528, 528);

                byte[] qm32x16 = tbl32x16Src.ToArray();
                byte[] qm32x32 = new byte[1024];
                byte[] qm4x4 = new byte[16];
                byte[] qm4x8 = new byte[32];
                byte[] qm4x16 = new byte[64];
                byte[] qm8x4 = new byte[32];
                byte[] qm8x8 = new byte[64];
                byte[] qm8x16 = new byte[128];
                byte[] qm8x32 = new byte[256];
                byte[] qm16x4 = new byte[64];
                byte[] qm16x8 = new byte[128];
                byte[] qm16x16 = new byte[256];
                byte[] qm16x32 = new byte[512];
                byte[] qm32x8 = new byte[256];

                Untriangle(qm32x32, tbl32x32Tri, 32);
                Subsample(qm4x4, qm32x32.AsSpan((32 * 3) + 3), 32, 8, 8);
                Subsample(qm8x4, qm32x16.AsSpan((32 * 1) + 1), 16, 4, 4);
                Subsample(qm8x8, qm32x32.AsSpan((32 * 1) + 1), 32, 4, 4);
                Subsample(qm16x4, qm32x16.AsSpan(32 * 1), 16, 2, 4);
                Subsample(qm16x8, qm32x16, 16, 2, 2);
                Subsample(qm16x16, qm32x32, 32, 2, 2);
                Subsample(qm32x8, qm32x16, 16, 1, 2);

                Transpose(qm4x8, qm8x4, 8, 4);
                Transpose(qm4x16, qm16x4, 16, 4);
                Transpose(qm8x16, qm16x8, 16, 8);
                Transpose(qm8x32, qm32x8, 32, 8);
                Transpose(qm16x32, qm32x16, 32, 16);

                int b = pairIdx * TxSizeCount;

                // 係數於 Av1CoeffDecoder 採行主序轉置（rc = x * stride + y），
                // 故矩形尺寸 w/h 依 dav1d 規格刻意互換對應。
                tables[b + (int)Av1TxSize.Tx4x8] = qm8x4;
                tables[b + (int)Av1TxSize.Tx8x4] = qm4x8;
                tables[b + (int)Av1TxSize.Tx4x16] = qm16x4;
                tables[b + (int)Av1TxSize.Tx16x4] = qm4x16;
                tables[b + (int)Av1TxSize.Tx8x16] = qm16x8;
                tables[b + (int)Av1TxSize.Tx16x8] = qm8x16;
                tables[b + (int)Av1TxSize.Tx8x32] = qm32x8;
                tables[b + (int)Av1TxSize.Tx32x8] = qm8x32;
                tables[b + (int)Av1TxSize.Tx16x32] = qm32x16;
                tables[b + (int)Av1TxSize.Tx32x16] = qm16x32;

                tables[b + (int)Av1TxSize.Tx4x4] = qm4x4;
                tables[b + (int)Av1TxSize.Tx8x8] = qm8x8;
                tables[b + (int)Av1TxSize.Tx16x16] = qm16x16;
                tables[b + (int)Av1TxSize.Tx32x32] = qm32x32;

                tables[b + (int)Av1TxSize.Tx64x64] = qm32x32;
                tables[b + (int)Av1TxSize.Tx64x32] = qm32x32;
                tables[b + (int)Av1TxSize.Tx64x16] = qm16x32;
                tables[b + (int)Av1TxSize.Tx32x64] = qm32x32;
                tables[b + (int)Av1TxSize.Tx16x64] = qm32x16;
            }
        }

        return tables;
    }

    private static void Subsample(Span<byte> dst, ReadOnlySpan<byte> src, int h, int hstep, int vstep)
    {
        int outIdx = 0;
        for (int y = 0; y < h; y += vstep)
        {
            int rowOff = y * 32;
            for (int x = 0; x < 32; x += hstep)
                dst[outIdx++] = src[rowOff + x];
        }
    }

    private static void Transpose(Span<byte> dst, ReadOnlySpan<byte> src, int w, int h)
    {
        for (int y = 0, yOff = 0; y < h; y++, yOff += w)
        {
            for (int x = 0, xOff = 0; x < w; x++, xOff += h)
                dst[xOff + y] = src[yOff + x];
        }
    }

    private static void Untriangle(Span<byte> dst, ReadOnlySpan<byte> src, int sz)
    {
        int dstOff = 0;
        int srcOff = 0;
        for (int y = 0; y < sz; y++)
        {
            src.Slice(srcOff, y + 1).CopyTo(dst.Slice(dstOff, y + 1));
            int ptr = srcOff + y;
            for (int x = y + 1; x < sz; x++)
            {
                ptr += x;
                dst[dstOff + x] = src[ptr];
            }
            dstOff += sz;
            srcOff += y + 1;
        }
    }
}

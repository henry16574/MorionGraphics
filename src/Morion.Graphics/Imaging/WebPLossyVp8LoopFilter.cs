using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Morion.Graphics.Imaging;

[InlineArray(4)]
internal struct InlineInt4
{
    private int _e0;
}

/// <summary>
/// RFC 6386 §9.4 / §15 迴圈濾波參數（來自 VP8 frame header，零堆積配置）。
/// </summary>
internal readonly struct WebPLossyVp8LoopFilterParams
{
    /// <summary>0 = 一般 (normal) 濾波；1 = 簡易 (simple) 濾波（僅亮度）。</summary>
    public int FilterType { get; init; }

    /// <summary>frame 層級 loop_filter_level (0..63)；為 0 時整張影像停用濾波。</summary>
    public int Level { get; init; }

    /// <summary>sharpness_level (0..7)。</summary>
    public int Sharpness { get; init; }

    /// <summary>loop_filter_adj_enable。</summary>
    public bool LfDeltaEnabled { get; init; }

    /// <summary>ref_frame[0] 調整量（Keyframe 僅使用 index 0 = intra frame）。</summary>
    public int RefLfDelta0 { get; init; }

    /// <summary>mode[0] 調整量（Keyframe 僅使用 index 0 = B_PRED）。</summary>
    public int ModeLfDelta0 { get; init; }

    /// <summary>是否啟用 segmentation。</summary>
    public bool SegEnabled { get; init; }

    /// <summary>segment 數值是否為絕對值（否則為相對 frame level 的差值）。</summary>
    public bool SegAbsDelta { get; init; }

    /// <summary>每個 segment (0..3) 的 loop filter 強度或差值。</summary>
    public InlineInt4 SegLfDeltas { get; init; }
}

/// <summary>
/// 單一巨集區塊的濾波中繼資料。
/// </summary>
internal struct WebPLossyVp8MacroblockFilterInfo
{
    /// <summary>巨集區塊所屬 segment (0..3)。</summary>
    public byte SegId;

    /// <summary>Y 預測模式（4 = B_PRED，其餘為 16×16 模式）。</summary>
    public byte YMode;

    /// <summary>此巨集區塊是否含任何非零 Y/U/V 係數（否則且非 B_PRED 時略過內部子區塊邊界濾波）。</summary>
    public bool HasNonZeroCoeffs;
}

/// <summary>
/// 純託管 RFC 6386 §15 VP8 迴圈濾波器（一般與簡易），於整張 frame 重建完成後原地套用於 Y/U/V 平面；
/// 支援 AVX2 / 跨平台 Vector128 向量化邊界濾波與無邊界檢查標量退回。
/// </summary>
internal static partial class WebPLossyVp8LoopFilter
{
    private const int BPredMode = 4;

    internal readonly record struct Strength(int Limit, int InteriorLimit, int HevThreshold, bool Inner);

    [InlineArray(8)]
    internal struct StrengthTable
    {
        private Strength _e0;
    }

    internal struct PreparedLoopFilter
    {
        public bool Enabled;
        public bool Simple;
        public StrengthTable Strengths;
    }

    /// <summary>預先計算 4×2 段強度表，供單列管線化濾波 (<see cref="ApplyRow"/>) 重複使用。</summary>
    public static PreparedLoopFilter Prepare(in WebPLossyVp8LoopFilterParams filter)
    {
        PreparedLoopFilter prepared = default;
        if (filter.Level == 0) return prepared;
        prepared.Enabled = true;
        prepared.Simple = filter.FilterType == 1;
        ComputeStrengths(in filter, prepared.Strengths);
        return prepared;
    }

    /// <summary>依 RFC 6386 §15 對整張 frame 套用迴圈濾波。</summary>
    public static void Apply(
        in WebPLossyVp8LoopFilterParams filter,
        ReadOnlySpan<WebPLossyVp8MacroblockFilterInfo> mbInfos,
        int mbW, int mbH,
        Span<byte> yPlane, int yStride,
        Span<byte> uPlane, Span<byte> vPlane, int cStride)
    {
        if (filter.Level == 0 || mbW <= 0 || mbH <= 0 || mbInfos.Length < mbW * mbH) return;
        if (yPlane.Length < mbH * 16 * yStride || yStride < mbW * 16) return;

        bool simple = filter.FilterType == 1;
        if (!simple && (uPlane.Length < mbH * 8 * cStride || vPlane.Length < mbH * 8 * cStride || cStride < mbW * 8)) return;

        PreparedLoopFilter prepared = Prepare(in filter);
        for (int mby = 0; mby < mbH; mby++)
        {
            ApplyRow(in prepared, mbInfos.Slice(mby * mbW, mbW), mbW, mby, yPlane, yStride, uPlane, vPlane, cStride);
        }
    }

    /// <summary>依 RFC 6386 §15 對單一巨集區塊列 <paramref name="mby"/> 套用迴圈濾波，保持像素熱於 L1/L2 快取。</summary>
    public static void ApplyRow(
        in PreparedLoopFilter prepared,
        ReadOnlySpan<WebPLossyVp8MacroblockFilterInfo> rowInfos,
        int mbW, int mby,
        Span<byte> yPlane, int yStride,
        Span<byte> uPlane, Span<byte> vPlane, int cStride)
    {
        if (!prepared.Enabled) return;

        ref byte yBase = ref MemoryMarshal.GetReference(yPlane);
        ref byte uBase = ref MemoryMarshal.GetReference(uPlane);
        ref byte vBase = ref MemoryMarshal.GetReference(vPlane);
        ref WebPLossyVp8MacroblockFilterInfo infoBase = ref MemoryMarshal.GetReference(rowInfos);
        bool simple = prepared.Simple;
        bool useAvx2 = Avx2.IsSupported && Sse41.IsSupported;
        bool useVector128 = Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;

        int yRowBase = mby * 16 * yStride;
        int cRowBase = mby * 8 * cStride;
        bool top = mby > 0;

        if (simple)
        {
            for (int mbx = 0; mbx < mbW; mbx++)
            {
                WebPLossyVp8MacroblockFilterInfo info = Unsafe.Add(ref infoBase, mbx);
                bool bPred = info.YMode == BPredMode;
                Strength s = prepared.Strengths[((info.SegId & 3) * 2) + (bPred ? 1 : 0)];
                if (s.Limit == 0) continue;

                bool inner = s.Inner || info.HasNonZeroCoeffs;
                FilterSimple(ref yBase, yRowBase + (mbx * 16), yStride, mbx > 0, top, inner, s.Limit, useAvx2, useVector128);
            }
        }
        else
        {
            for (int mbx = 0; mbx < mbW; mbx++)
            {
                WebPLossyVp8MacroblockFilterInfo info = Unsafe.Add(ref infoBase, mbx);
                bool bPred = info.YMode == BPredMode;
                Strength s = prepared.Strengths[((info.SegId & 3) * 2) + (bPred ? 1 : 0)];
                if (s.Limit == 0) continue;

                bool inner = s.Inner || info.HasNonZeroCoeffs;
                FilterNormal(ref yBase, yRowBase + (mbx * 16), yStride, ref uBase, ref vBase, cRowBase + (mbx * 8), cStride, mbx > 0, top, inner, s, useAvx2, useVector128);
            }
        }
    }

    private static void ComputeStrengths(in WebPLossyVp8LoopFilterParams f, Span<Strength> result)
    {
        for (int seg = 0; seg < 4; seg++)
        {
            int baseLevel = f.Level;
            if (f.SegEnabled)
            {
                int segVal = f.SegLfDeltas[seg];
                baseLevel = f.SegAbsDelta ? segVal : f.Level + segVal;
            }

            for (int bPred = 0; bPred < 2; bPred++)
            {
                int level = baseLevel;
                if (f.LfDeltaEnabled)
                {
                    level += f.RefLfDelta0;
                    if (bPred == 1) level += f.ModeLfDelta0;
                }

                level = Math.Clamp(level, 0, 63);
                if (level == 0)
                {
                    result[(seg * 2) + bPred] = new Strength(0, 0, 0, bPred == 1);
                    continue;
                }

                int interior = level;
                if (f.Sharpness > 0)
                {
                    interior >>= f.Sharpness > 4 ? 2 : 1;
                    if (interior > 9 - f.Sharpness) interior = 9 - f.Sharpness;
                }

                if (interior < 1) interior = 1;
                int hev = level >= 40 ? 2 : level >= 15 ? 1 : 0;
                result[(seg * 2) + bPred] = new Strength((2 * level) + interior, interior, hev, bPred == 1);
            }
        }
    }

    private static void FilterSimple(ref byte yBase, int pos, int stride, bool left, bool top, bool inner, int limit, bool useAvx2, bool useVector128)
    {
        if (useAvx2)
        {
            if (left) SimpleEdgeVert16Avx2(ref Unsafe.Add(ref yBase, pos), stride, limit + 4);
            if (inner)
            {
                for (int k = 1; k <= 3; k++) SimpleEdgeVert16Avx2(ref Unsafe.Add(ref yBase, pos + (4 * k)), stride, limit);
            }
            if (top) SimpleEdgeHoriz16Avx2(ref Unsafe.Add(ref yBase, pos), stride, limit + 4);
            if (inner)
            {
                for (int k = 1; k <= 3; k++) SimpleEdgeHoriz16Avx2(ref Unsafe.Add(ref yBase, pos + (4 * k * stride)), stride, limit);
            }
            return;
        }

        if (useVector128)
        {
            if (left)
            {
                SimpleEdgeVert8Sse(ref Unsafe.Add(ref yBase, pos), stride, limit + 4);
                SimpleEdgeVert8Sse(ref Unsafe.Add(ref yBase, pos + (8 * stride)), stride, limit + 4);
            }
            if (inner)
            {
                for (int k = 1; k <= 3; k++)
                {
                    int p = pos + (4 * k);
                    SimpleEdgeVert8Sse(ref Unsafe.Add(ref yBase, p), stride, limit);
                    SimpleEdgeVert8Sse(ref Unsafe.Add(ref yBase, p + (8 * stride)), stride, limit);
                }
            }
        }
        else
        {
            if (left) SimpleLoopScalar(ref yBase, pos, 1, stride, limit + 4);
            if (inner)
            {
                for (int k = 1; k <= 3; k++) SimpleLoopScalar(ref yBase, pos + (4 * k), 1, stride, limit);
            }
        }

        if (top) SimpleLoopScalar(ref yBase, pos, stride, 1, limit + 4);
        if (inner)
        {
            for (int k = 1; k <= 3; k++) SimpleLoopScalar(ref yBase, pos + (4 * k * stride), stride, 1, limit);
        }
    }

    private static void FilterNormal(
        ref byte yBase, int yPos, int yStride, ref byte uBase, ref byte vBase, int cPos, int cStride,
        bool left, bool top, bool inner, Strength s, bool useAvx2, bool useVector128)
    {
        int limit = s.Limit, il = s.InteriorLimit, hev = s.HevThreshold;
        if (useAvx2)
        {
            if (left)
            {
                MacroblockEdgeVert16Avx2(ref Unsafe.Add(ref yBase, yPos), yStride, limit + 4, il, hev);
                MacroblockEdgeVertUv16(ref Unsafe.Add(ref uBase, cPos), ref Unsafe.Add(ref vBase, cPos), cStride, limit + 4, il, hev);
            }
            if (inner)
            {
                for (int k = 1; k <= 3; k++) SubblockEdgeVert16Avx2(ref Unsafe.Add(ref yBase, yPos + (4 * k)), yStride, limit, il, hev);
                SubblockEdgeVertUv16(ref Unsafe.Add(ref uBase, cPos + 4), ref Unsafe.Add(ref vBase, cPos + 4), cStride, limit, il, hev);
            }
            if (top)
            {
                MacroblockEdgeHoriz16Avx2(ref Unsafe.Add(ref yBase, yPos), yStride, limit + 4, il, hev);
                MacroblockEdgeHorizUv16(ref Unsafe.Add(ref uBase, cPos), ref Unsafe.Add(ref vBase, cPos), cStride, limit + 4, il, hev);
            }
            if (inner)
            {
                for (int k = 1; k <= 3; k++) SubblockEdgeHoriz16Avx2(ref Unsafe.Add(ref yBase, yPos + (4 * k * yStride)), yStride, limit, il, hev);
                SubblockEdgeHorizUv16(ref Unsafe.Add(ref uBase, cPos + (4 * cStride)), ref Unsafe.Add(ref vBase, cPos + (4 * cStride)), cStride, limit, il, hev);
            }
            return;
        }

        if (useVector128)
        {
            if (left)
            {
                MacroblockEdgeVert8Sse(ref Unsafe.Add(ref yBase, yPos), yStride, limit + 4, il, hev);
                MacroblockEdgeVert8Sse(ref Unsafe.Add(ref yBase, yPos + (8 * yStride)), yStride, limit + 4, il, hev);
                MacroblockEdgeVert8Sse(ref Unsafe.Add(ref uBase, cPos), cStride, limit + 4, il, hev);
                MacroblockEdgeVert8Sse(ref Unsafe.Add(ref vBase, cPos), cStride, limit + 4, il, hev);
            }
            if (inner)
            {
                for (int k = 1; k <= 3; k++)
                {
                    int yp = yPos + (4 * k);
                    SubblockEdgeVert8Sse(ref Unsafe.Add(ref yBase, yp), yStride, limit, il, hev);
                    SubblockEdgeVert8Sse(ref Unsafe.Add(ref yBase, yp + (8 * yStride)), yStride, limit, il, hev);
                }
                SubblockEdgeVert8Sse(ref Unsafe.Add(ref uBase, cPos + 4), cStride, limit, il, hev);
                SubblockEdgeVert8Sse(ref Unsafe.Add(ref vBase, cPos + 4), cStride, limit, il, hev);
            }

            if (top)
            {
                MacroblockEdgeHoriz8Sse(ref Unsafe.Add(ref yBase, yPos), yStride, limit + 4, il, hev);
                MacroblockEdgeHoriz8Sse(ref Unsafe.Add(ref yBase, yPos + 8), yStride, limit + 4, il, hev);
                MacroblockEdgeHoriz8Sse(ref Unsafe.Add(ref uBase, cPos), cStride, limit + 4, il, hev);
                MacroblockEdgeHoriz8Sse(ref Unsafe.Add(ref vBase, cPos), cStride, limit + 4, il, hev);
            }
            if (inner)
            {
                for (int k = 1; k <= 3; k++)
                {
                    int yp = yPos + (4 * k * yStride);
                    SubblockEdgeHoriz8Sse(ref Unsafe.Add(ref yBase, yp), yStride, limit, il, hev);
                    SubblockEdgeHoriz8Sse(ref Unsafe.Add(ref yBase, yp + 8), yStride, limit, il, hev);
                }
                SubblockEdgeHoriz8Sse(ref Unsafe.Add(ref uBase, cPos + (4 * cStride)), cStride, limit, il, hev);
                SubblockEdgeHoriz8Sse(ref Unsafe.Add(ref vBase, cPos + (4 * cStride)), cStride, limit, il, hev);
            }
            return;
        }

        if (left)
        {
            MacroblockEdgeLoopScalar(ref yBase, yPos, 1, yStride, 16, limit + 4, il, hev);
            MacroblockEdgeLoopScalar(ref uBase, cPos, 1, cStride, 8, limit + 4, il, hev);
            MacroblockEdgeLoopScalar(ref vBase, cPos, 1, cStride, 8, limit + 4, il, hev);
        }
        if (inner)
        {
            for (int k = 1; k <= 3; k++) SubblockEdgeLoopScalar(ref yBase, yPos + (4 * k), 1, yStride, 16, limit, il, hev);
            SubblockEdgeLoopScalar(ref uBase, cPos + 4, 1, cStride, 8, limit, il, hev);
            SubblockEdgeLoopScalar(ref vBase, cPos + 4, 1, cStride, 8, limit, il, hev);
        }
        if (top)
        {
            MacroblockEdgeLoopScalar(ref yBase, yPos, yStride, 1, 16, limit + 4, il, hev);
            MacroblockEdgeLoopScalar(ref uBase, cPos, cStride, 1, 8, limit + 4, il, hev);
            MacroblockEdgeLoopScalar(ref vBase, cPos, cStride, 1, 8, limit + 4, il, hev);
        }
        if (inner)
        {
            for (int k = 1; k <= 3; k++) SubblockEdgeLoopScalar(ref yBase, yPos + (4 * k * yStride), yStride, 1, 16, limit, il, hev);
            SubblockEdgeLoopScalar(ref uBase, cPos + (4 * cStride), cStride, 1, 8, limit, il, hev);
            SubblockEdgeLoopScalar(ref vBase, cPos + (4 * cStride), cStride, 1, 8, limit, il, hev);
        }
    }

    // ──────────────────────── 標量單次載入退回路徑（非 SSE4.1 平台） ────────────────────────

    private static void SimpleLoopScalar(ref byte d, int pos, int across, int along, int thresh)
    {
        int t2 = (2 * thresh) + 1;
        for (int i = 0; i < 16; i++, pos += along)
        {
            int p1 = Unsafe.Add(ref d, pos - (2 * across));
            int p0 = Unsafe.Add(ref d, pos - across);
            int q0 = Unsafe.Add(ref d, pos);
            int q1 = Unsafe.Add(ref d, pos + across);
            if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > t2) continue;

            int a = (3 * (q0 - p0)) + SignedClamp7(p1 - q1);
            int a1 = SignedClamp5((a + 4) >> 3);
            int a2 = SignedClamp5((a + 3) >> 3);
            Unsafe.Add(ref d, pos - across) = (byte)ClampPixel(p0 + a2);
            Unsafe.Add(ref d, pos) = (byte)ClampPixel(q0 - a1);
        }
    }

    private static void MacroblockEdgeLoopScalar(ref byte d, int pos, int across, int along, int size, int thresh, int ithresh, int hevThresh)
    {
        int t2 = (2 * thresh) + 1;
        for (int i = 0; i < size; i++, pos += along)
        {
            int p3 = Unsafe.Add(ref d, pos - (4 * across));
            int p2 = Unsafe.Add(ref d, pos - (3 * across));
            int p1 = Unsafe.Add(ref d, pos - (2 * across));
            int p0 = Unsafe.Add(ref d, pos - across);
            int q0 = Unsafe.Add(ref d, pos);
            int q1 = Unsafe.Add(ref d, pos + across);
            int q2 = Unsafe.Add(ref d, pos + (2 * across));
            int q3 = Unsafe.Add(ref d, pos + (3 * across));

            if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > t2) continue;
            if (Math.Abs(p3 - p2) > ithresh || Math.Abs(p2 - p1) > ithresh || Math.Abs(p1 - p0) > ithresh
                || Math.Abs(q3 - q2) > ithresh || Math.Abs(q2 - q1) > ithresh || Math.Abs(q1 - q0) > ithresh) continue;

            if (Math.Abs(p1 - p0) > hevThresh || Math.Abs(q1 - q0) > hevThresh)
            {
                int a = (3 * (q0 - p0)) + SignedClamp7(p1 - q1);
                int a1 = SignedClamp5((a + 4) >> 3);
                int a2 = SignedClamp5((a + 3) >> 3);
                Unsafe.Add(ref d, pos - across) = (byte)ClampPixel(p0 + a2);
                Unsafe.Add(ref d, pos) = (byte)ClampPixel(q0 - a1);
            }
            else
            {
                int a = SignedClamp7((3 * (q0 - p0)) + SignedClamp7(p1 - q1));
                int a1 = ((27 * a) + 63) >> 7;
                int a2 = ((18 * a) + 63) >> 7;
                int a3 = ((9 * a) + 63) >> 7;
                Unsafe.Add(ref d, pos - (3 * across)) = (byte)ClampPixel(p2 + a3);
                Unsafe.Add(ref d, pos - (2 * across)) = (byte)ClampPixel(p1 + a2);
                Unsafe.Add(ref d, pos - across) = (byte)ClampPixel(p0 + a1);
                Unsafe.Add(ref d, pos) = (byte)ClampPixel(q0 - a1);
                Unsafe.Add(ref d, pos + across) = (byte)ClampPixel(q1 - a2);
                Unsafe.Add(ref d, pos + (2 * across)) = (byte)ClampPixel(q2 - a3);
            }
        }
    }

    private static void SubblockEdgeLoopScalar(ref byte d, int pos, int across, int along, int size, int thresh, int ithresh, int hevThresh)
    {
        int t2 = (2 * thresh) + 1;
        for (int i = 0; i < size; i++, pos += along)
        {
            int p3 = Unsafe.Add(ref d, pos - (4 * across));
            int p2 = Unsafe.Add(ref d, pos - (3 * across));
            int p1 = Unsafe.Add(ref d, pos - (2 * across));
            int p0 = Unsafe.Add(ref d, pos - across);
            int q0 = Unsafe.Add(ref d, pos);
            int q1 = Unsafe.Add(ref d, pos + across);
            int q2 = Unsafe.Add(ref d, pos + (2 * across));
            int q3 = Unsafe.Add(ref d, pos + (3 * across));

            if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > t2) continue;
            if (Math.Abs(p3 - p2) > ithresh || Math.Abs(p2 - p1) > ithresh || Math.Abs(p1 - p0) > ithresh
                || Math.Abs(q3 - q2) > ithresh || Math.Abs(q2 - q1) > ithresh || Math.Abs(q1 - q0) > ithresh) continue;

            if (Math.Abs(p1 - p0) > hevThresh || Math.Abs(q1 - q0) > hevThresh)
            {
                int a = (3 * (q0 - p0)) + SignedClamp7(p1 - q1);
                int a1 = SignedClamp5((a + 4) >> 3);
                int a2 = SignedClamp5((a + 3) >> 3);
                Unsafe.Add(ref d, pos - across) = (byte)ClampPixel(p0 + a2);
                Unsafe.Add(ref d, pos) = (byte)ClampPixel(q0 - a1);
            }
            else
            {
                int a = 3 * (q0 - p0);
                int a1 = SignedClamp5((a + 4) >> 3);
                int a2 = SignedClamp5((a + 3) >> 3);
                int a3 = (a1 + 1) >> 1;
                Unsafe.Add(ref d, pos - (2 * across)) = (byte)ClampPixel(p1 + a3);
                Unsafe.Add(ref d, pos - across) = (byte)ClampPixel(p0 + a2);
                Unsafe.Add(ref d, pos) = (byte)ClampPixel(q0 - a1);
                Unsafe.Add(ref d, pos + across) = (byte)ClampPixel(q1 - a3);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampPixel(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SignedClamp7(int v) => v < -128 ? -128 : v > 127 ? 127 : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SignedClamp5(int v) => v < -16 ? -16 : v > 15 ? 15 : v;
}

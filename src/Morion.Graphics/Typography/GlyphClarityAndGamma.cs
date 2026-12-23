using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Typography;

/// <summary>
/// 跨平台純託管文字清晰度模組：
/// 提供前景亮度感知 Gamma 混色查表、小字號光學筆劃微增（Stem Darkening），
/// 以及拓撲連續之水平筆劃像素網格對齊（Vertical Stem Grid-Fitting）。
/// </summary>
public static class GlyphClarityAndGamma
{
    private const int LuminanceBuckets = 16;
    private static readonly byte[] LuminanceGammaLuts = BuildLuminanceGammaLuts();

    private readonly record struct HorizontalCluster(float Y, float Weight, float XMin, float XMax, int Dir);
    private readonly record struct YAnchor(float SrcY, float DstY);

    /// <summary>取得依前景 RGB 感知亮度選擇的 256-entry Gamma 覆蓋率查表起點參考（L1 快取常駐 4 KB）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref byte GetCoverageLutRef(int colorR, int colorG, int colorB)
    {
        int bucket = (((colorR * 54) + (colorG * 183) + (colorB * 19)) >> 12) & 0x0F;
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(LuminanceGammaLuts), bucket << 8);
    }

    /// <summary>判斷指定字號（px）是否應預設啟用跨平台垂直筆劃網格對齊。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldAutoHint(float fontSizePx) => fontSizePx is >= 7f and <= 24f;

    /// <summary>計算小字號水平方向光學筆劃微增（半寬，px），避免細筆劃於 Gamma 校正後顯得過細。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeHorizontalStemDarkenHalfPx(float fontSizePx)
    {
        if (fontSizePx <= 0f || fontSizePx >= 28f) return 0f;
        if (fontSizePx <= 14f) return 0.08f;
        return 0.08f * ((28f - fontSizePx) / 14f);
    }

    /// <summary>
    /// 拓撲連續之垂直筆劃像素網格對齊：偵測近水平邊緣並配對成橫畫，
    /// 以嚴格單調遞增之分段線性 Y 座標映射對齊整數像素列，避免細橫畫拆裂發灰且絕不沾黏重疊。
    /// </summary>
    public static List<GlyphEdge> ApplyVerticalStemGridFitting(List<GlyphEdge> edges, float fontSizePx)
        => ApplyVerticalStemGridFitting(edges, fontSizePx, null);

    /// <summary>
    /// 拓撲連續之垂直筆劃像素網格對齊：同時檢查額外保留之水平筆劃邊與近水平邊緣並配對成橫畫，
    /// 以嚴格單調遞增之分段線性 Y 座標映射對齊整數像素列，避免細橫畫拆裂發灰且絕不沾黏重疊。
    /// </summary>
    public static List<GlyphEdge> ApplyVerticalStemGridFitting(
        List<GlyphEdge> edges,
        float fontSizePx,
        IReadOnlyList<GlyphEdge>? horizontalStems)
    {
        if (edges is null || edges.Count < 2 || fontSizePx < 7f || fontSizePx > 28f)
        {
            return edges ?? [];
        }

        List<HorizontalCluster> clusters = CollectHorizontalClusters(edges, horizontalStems);
        if (clusters.Count == 0) return edges;

        clusters.Sort(static (a, b) => a.Y.CompareTo(b.Y));
        List<YAnchor> anchors = BuildMonotonicAnchors(clusters, fontSizePx);
        if (anchors.Count == 0) return edges;

        var remapped = new List<GlyphEdge>(edges.Count);
        for (int i = 0; i < edges.Count; i++)
        {
            GlyphEdge e = edges[i];
            remapped.Add(new GlyphEdge(e.X0, MapY(e.Y0, anchors), e.X1, MapY(e.Y1, anchors)));
        }
        return remapped;
    }

    private static byte[] BuildLuminanceGammaLuts()
    {
        byte[] table = new byte[LuminanceBuckets * 256];
        for (int b = 0; b < LuminanceBuckets; b++)
        {
            double lf = b / (double)(LuminanceBuckets - 1);
            int row = b << 8;
            table[row] = 0;
            table[row + 255] = 255;

            for (int i = 1; i < 255; i++)
            {
                double c = i / 255.0;
                // 亮字暗底（如黑底白字）：拉升線性覆蓋率以呈現正確物理亮度
                double aLight = Math.Pow(c, 1.0 / 2.0);
                // 暗字亮底（如白底黑字）：低覆蓋率邊緣抑制灰邊，中高覆蓋率適度拉濃筆劃內核，保持銳利又不致過濃
                double aPhysDark = 1.0 - Math.Pow(1.0 - c, 1.0 / 1.8);
                double aDark = ((1.0 - c) * ((0.25 * aPhysDark) + (0.75 * c))) + (c * Math.Pow(c, 0.74));
                double blended = ((1.0 - lf) * aDark) + (lf * aLight);
                table[row + i] = (byte)Math.Clamp((int)Math.Round(blended * 255.0), 1, 254);
            }
        }
        return table;
    }

    private static List<HorizontalCluster> CollectHorizontalClusters(
        List<GlyphEdge> edges,
        IReadOnlyList<GlyphEdge>? horizontalStems)
    {
        var clusters = new List<HorizontalCluster>(16);
        if (horizontalStems is not null)
        {
            for (int i = 0; i < horizontalStems.Count; i++)
            {
                TryAddHorizontalEdge(horizontalStems[i], clusters);
            }
        }
        for (int i = 0; i < edges.Count; i++)
        {
            TryAddHorizontalEdge(edges[i], clusters);
        }
        return clusters;
    }

    private static void TryAddHorizontalEdge(GlyphEdge e, List<HorizontalCluster> clusters)
    {
        if (MathF.Abs(e.Y1 - e.Y0) > 0.12f) return;

        float len = MathF.Abs(e.X1 - e.X0);
        if (len < 0.45f) return;

        float y = 0.5f * (e.Y0 + e.Y1);
        float xMin = MathF.Min(e.X0, e.X1);
        float xMax = MathF.Max(e.X0, e.X1);
        int dir = e.X1 > e.X0 ? 1 : -1;

        int match = -1;
        for (int c = 0; c < clusters.Count; c++)
        {
            HorizontalCluster existing = clusters[c];
            if (existing.Dir == dir && MathF.Abs(y - existing.Y) <= 0.18f)
            {
                match = c;
                break;
            }
        }

        if (match >= 0)
        {
            HorizontalCluster ex = clusters[match];
            float totalW = ex.Weight + len;
            float avgY = ((ex.Y * ex.Weight) + (y * len)) / totalW;
            clusters[match] = new HorizontalCluster(avgY, totalW, MathF.Min(ex.XMin, xMin), MathF.Max(ex.XMax, xMax), dir);
        }
        else
        {
            clusters.Add(new HorizontalCluster(y, len, xMin, xMax, dir));
        }
    }

    private static List<YAnchor> BuildMonotonicAnchors(List<HorizontalCluster> clusters, float fontSizePx)
    {
        float maxStemThick = Math.Clamp(fontSizePx * 0.19f, 1.8f, 3.4f);
        float strongWeight = fontSizePx * 0.25f;
        var anchors = new List<YAnchor>(clusters.Count);

        for (int i = 0; i < clusters.Count; i++)
        {
            HorizontalCluster top = clusters[i];
            if (i + 1 < clusters.Count)
            {
                HorizontalCluster bot = clusters[i + 1];
                float dy = bot.Y - top.Y;
                float overlap = MathF.Min(top.XMax, bot.XMax) - MathF.Max(top.XMin, bot.XMin);
                if (top.Dir != bot.Dir && overlap >= 0.30f && dy >= 0.38f && dy <= maxStemThick)
                {
                    float thick = MathF.Max(1.0f, MathF.Round(dy));
                    float dstBot;
                    float dstTop;
                    if (MathF.Abs(bot.Y) <= 0.35f)
                    {
                        dstBot = 0f;
                        dstTop = -thick;
                    }
                    else
                    {
                        dstBot = MathF.Round(bot.Y);
                        dstTop = dstBot - thick;
                        float baseErr = MathF.Abs(dstTop - top.Y) + MathF.Abs(dstBot - bot.Y);

                        float errMinus = MathF.Abs((dstTop - 1f) - top.Y) + MathF.Abs((dstBot - 1f) - bot.Y);
                        float errPlus = MathF.Abs((dstTop + 1f) - top.Y) + MathF.Abs((dstBot + 1f) - bot.Y);
                        if (errMinus < baseErr && errMinus <= errPlus)
                        {
                            dstBot -= 1f;
                            dstTop -= 1f;
                        }
                        else if (errPlus < baseErr)
                        {
                            dstBot += 1f;
                            dstTop += 1f;
                        }
                    }

                    bool dispOk = MathF.Abs(dstTop - top.Y) <= 0.65f && MathF.Abs(dstBot - bot.Y) <= 0.65f;
                    if (dispOk && CanAppendAnchor(anchors, top.Y, dstTop))
                    {
                        anchors.Add(new YAnchor(top.Y, dstTop));
                        anchors.Add(new YAnchor(bot.Y, dstBot));
                        i++;
                        continue;
                    }
                }
            }

            if (top.Weight >= strongWeight)
            {
                float dstY = MathF.Round(top.Y);
                if (MathF.Abs(dstY - top.Y) <= 0.5f && CanAppendAnchor(anchors, top.Y, dstY))
                {
                    anchors.Add(new YAnchor(top.Y, dstY));
                }
            }
        }

        return anchors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanAppendAnchor(List<YAnchor> anchors, float srcY, float dstY)
    {
        if (anchors.Count == 0) return true;
        YAnchor last = anchors[^1];
        if (srcY <= last.SrcY + 0.12f) return false;
        float minGap = MathF.Min(1.0f, MathF.Max(0.5f, srcY - last.SrcY));
        return dstY >= last.DstY + minGap;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float MapY(float y, List<YAnchor> anchors)
    {
        int count = anchors.Count;
        YAnchor first = anchors[0];
        if (y <= first.SrcY) return y + (first.DstY - first.SrcY);

        YAnchor last = anchors[count - 1];
        if (y >= last.SrcY) return y + (last.DstY - last.SrcY);

        for (int i = 0; i < count - 1; i++)
        {
            YAnchor a = anchors[i];
            YAnchor b = anchors[i + 1];
            if (y <= b.SrcY)
            {
                float t = (y - a.SrcY) / (b.SrcY - a.SrcY);
                return a.DstY + (t * (b.DstY - a.DstY));
            }
        }
        return y;
    }
}

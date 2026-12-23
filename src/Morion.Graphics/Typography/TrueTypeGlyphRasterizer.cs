using System.Buffers;
using System.Collections.Concurrent;

namespace Morion.Graphics.Typography;

/// <summary>字形邊緣光柵化模式。</summary>
public enum FontEdging
{
    /// <summary>二值化無抗鋸齒邊緣。</summary>
    Alias = 0,
    /// <summary>標準 8× 子掃描線灰階抗鋸齒。</summary>
    Antialias = 1,
    /// <summary>次像素 LCD RGB（3× 水平取樣 + FIR 濾波）。</summary>
    SubpixelAntialias = 2
}

/// <summary>已完成抗鋸齒光柵化的單一字形 Alpha／RGB 次像素遮罩。</summary>
public sealed class RasterizedGlyph
{
    public static readonly RasterizedGlyph Empty = new(0, 0, 0, 0, []);

    public RasterizedGlyph(int width, int height, int bearingX, int bearingY, byte[] alphaMask, byte[]? subpixelRgbMask = null)
    {
        Width = width;
        Height = height;
        BearingX = bearingX;
        BearingY = bearingY;
        AlphaMask = alphaMask;
        SubpixelRgbMask = subpixelRgbMask;
    }

    public int Width { get; }
    public int Height { get; }
    public int BearingX { get; }
    public int BearingY { get; }
    public byte[] AlphaMask { get; }
    public byte[]? SubpixelRgbMask { get; }
    public bool IsSubpixel => SubpixelRgbMask is { Length: > 0 };
    public bool IsEmpty => Width <= 0 || Height <= 0 || AlphaMask.Length == 0;
}

/// <summary>
/// 純託管 8× 子掃描線非零纏繞規則（Non-Zero Winding Rule）抗鋸齒字形光柵化器，含次像素 LCD、微調與有界 LRU 快取。
/// </summary>
public static class TrueTypeGlyphRasterizer
{
    private const int SubScanlines = 8;
    private const int MaxCacheEntries = 4096;

    private readonly struct GlyphCacheKey(
        int fontId,
        ushort glyphId,
        int sizeTenthsPx,
        bool synthBold,
        bool synthItalic,
        FontEdging edging,
        byte subpixelPhase,
        bool hinting,
        int variationWeight = 400,
        ulong variationCoordsHash = 0UL) : IEquatable<GlyphCacheKey>
    {
        public readonly int FontId = fontId;
        public readonly ushort GlyphId = glyphId;
        public readonly int SizeTenthsPx = sizeTenthsPx;
        public readonly int VariationWeight = variationWeight;
        public readonly ulong VariationCoordsHash = variationCoordsHash;
        public readonly int PackedFlags =
            ((int)edging) |
            ((subpixelPhase & 3) << 4) |
            (synthBold ? 64 : 0) |
            (synthItalic ? 128 : 0) |
            (hinting ? 256 : 0);

        public bool Equals(GlyphCacheKey other) =>
            FontId == other.FontId &&
            GlyphId == other.GlyphId &&
            SizeTenthsPx == other.SizeTenthsPx &&
            PackedFlags == other.PackedFlags &&
            VariationWeight == other.VariationWeight &&
            VariationCoordsHash == other.VariationCoordsHash;

        public override bool Equals(object? obj) => obj is GlyphCacheKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(FontId, GlyphId, SizeTenthsPx, PackedFlags, VariationWeight, VariationCoordsHash);
    }

    private readonly record struct Crossing(float X, int Dir);
    private readonly record struct PreparedGlyphEdge(float YMin, float YMax, float XAtYMin, float InvSlope, int Dir);

    private static readonly IComparer<PreparedGlyphEdge> PreparedEdgeComparer =
        Comparer<PreparedGlyphEdge>.Create(static (a, b) => a.YMin.CompareTo(b.YMin));

    private static readonly Lock CacheSync = new();
    private static readonly ConcurrentDictionary<GlyphCacheKey, RasterizedGlyph> CacheMap = new();
    private static int s_cacheEpoch;
    private const int FastGlyphPageSlots = 1024; // 256 glyphIds * 4 subpixel phases
    private const int MruPageCount = 8;

    [ThreadStatic]
    private static FastGlyphPage?[]? t_mruPages;

    /// <summary>單一字體與字號樣式之扁平快取頁（前 256 個字形 × 4 個次像素相位），零鎖與零雜湊直查。</summary>
    internal sealed class FastGlyphPage
    {
        public readonly int FontId;
        public readonly int SizeTenthsPx;
        public readonly bool SynthBold;
        public readonly bool SynthItalic;
        public readonly FontEdging Edging;
        public readonly bool Hinting;
        public readonly int VarWeightKey;
        public readonly ulong VarCoordsHash;
        public readonly int Epoch;
        private readonly RasterizedGlyph?[] _slots = new RasterizedGlyph?[FastGlyphPageSlots];

        public FastGlyphPage(
            int fontId, int sizeTenthsPx, bool synthBold, bool synthItalic,
            FontEdging edging, bool hinting, int varWeightKey, ulong varCoordsHash, int epoch)
        {
            FontId = fontId;
            SizeTenthsPx = sizeTenthsPx;
            SynthBold = synthBold;
            SynthItalic = synthItalic;
            Edging = edging;
            Hinting = hinting;
            VarWeightKey = varWeightKey;
            VarCoordsHash = varCoordsHash;
            Epoch = epoch;
        }

        public bool Matches(
            int fontId, int sizeTenthsPx, bool synthBold, bool synthItalic,
            FontEdging edging, bool hinting, int varWeightKey, ulong varCoordsHash, int epoch) =>
            Epoch == epoch &&
            FontId == fontId &&
            SizeTenthsPx == sizeTenthsPx &&
            VarWeightKey == varWeightKey &&
            VarCoordsHash == varCoordsHash &&
            Edging == edging &&
            SynthBold == synthBold &&
            SynthItalic == synthItalic &&
            Hinting == hinting;

        public RasterizedGlyph GetOrRasterizeFast(
            ParsedFont font, ushort glyphId, byte phase, float[]? normalizedVarCoords = null)
        {
            if (glyphId < 256)
            {
                int slot = (glyphId << 2) | (phase & 3);
                RasterizedGlyph? hit = _slots[slot];
                if (hit is not null) return hit;

                RasterizedGlyph glyph = GetOrRasterizeSlow(
                    FontId, font, glyphId, SizeTenthsPx, SynthBold, SynthItalic,
                    Edging, (byte)(phase & 3), Hinting, VarWeightKey, VarCoordsHash, normalizedVarCoords);
                _slots[slot] = glyph;
                return glyph;
            }

            return GetOrRasterizeSlow(
                FontId, font, glyphId, SizeTenthsPx, SynthBold, SynthItalic,
                Edging, (byte)(phase & 3), Hinting, VarWeightKey, VarCoordsHash, normalizedVarCoords);
        }
    }

    internal static ulong ComputeVariationCoordsHash(float[]? normalizedVarCoords, int variationWeight)
    {
        if (normalizedVarCoords is not { Length: > 0 }) return 0UL;
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffset;
        hash = (hash ^ (ulong)normalizedVarCoords.Length) * fnvPrime;
        hash = (hash ^ (ulong)(uint)Math.Clamp(variationWeight, 100, 950)) * fnvPrime;
        for (int i = 0; i < normalizedVarCoords.Length; i++)
        {
            float c = Math.Clamp(normalizedVarCoords[i], -2f, 2f);
            int q = (int)MathF.Round(c * 16384f);
            hash = (hash ^ (uint)q) * fnvPrime;
        }
        return hash == 0UL ? 1UL : hash;
    }

    internal static FastGlyphPage GetFastPage(
        int fontId,
        float fontSizePx,
        bool synthBold = false,
        bool synthItalic = false,
        FontEdging edging = FontEdging.Antialias,
        bool hinting = false,
        float[]? normalizedVarCoords = null,
        int variationWeight = 400)
    {
        int quantizedTenths = Math.Clamp((int)MathF.Round(fontSizePx * 10f), 10, 4000);
        int varWeightKey = normalizedVarCoords is { Length: > 0 } ? Math.Clamp(variationWeight, 100, 950) : 400;
        ulong varCoordsHash = ComputeVariationCoordsHash(normalizedVarCoords, varWeightKey);
        int epoch = Volatile.Read(ref s_cacheEpoch);

        FastGlyphPage?[] pages = t_mruPages ??= new FastGlyphPage?[MruPageCount];
        for (int i = 0; i < MruPageCount; i++)
        {
            FastGlyphPage? p = pages[i];
            if (p is not null && p.Matches(fontId, quantizedTenths, synthBold, synthItalic, edging, hinting, varWeightKey, varCoordsHash, epoch))
            {
                if (i > 0)
                {
                    pages[i] = pages[0];
                    pages[0] = p;
                }
                return p;
            }
        }

        var created = new FastGlyphPage(fontId, quantizedTenths, synthBold, synthItalic, edging, hinting, varWeightKey, varCoordsHash, epoch);
        for (int i = MruPageCount - 1; i > 0; i--)
            pages[i] = pages[i - 1];
        pages[0] = created;
        return created;
    }

    public static RasterizedGlyph GetOrRasterize(
        int fontId,
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        bool synthBold = false,
        bool synthItalic = false,
        FontEdging edging = FontEdging.Antialias,
        float subpixelXOffset = 0f,
        bool hinting = false,
        float[]? normalizedVarCoords = null,
        int variationWeight = 400)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (fontSizePx <= 0f || glyphId >= font.NumGlyphs) return RasterizedGlyph.Empty;

        float fracX = subpixelXOffset - MathF.Floor(subpixelXOffset);
        byte phase = (byte)Math.Clamp((int)MathF.Floor(fracX * 4f), 0, 3);
        if (glyphId < 256)
        {
            FastGlyphPage page = GetFastPage(fontId, fontSizePx, synthBold, synthItalic, edging, hinting, normalizedVarCoords, variationWeight);
            return page.GetOrRasterizeFast(font, glyphId, phase, normalizedVarCoords);
        }

        int quantizedTenths = Math.Clamp((int)MathF.Round(fontSizePx * 10f), 10, 4000);
        int varWeightKey = normalizedVarCoords is { Length: > 0 } ? Math.Clamp(variationWeight, 100, 950) : 400;
        ulong varCoordsHash = ComputeVariationCoordsHash(normalizedVarCoords, varWeightKey);
        return GetOrRasterizeSlow(fontId, font, glyphId, quantizedTenths, synthBold, synthItalic, edging, phase, hinting, varWeightKey, varCoordsHash, normalizedVarCoords);
    }

    private static RasterizedGlyph GetOrRasterizeSlow(
        int fontId,
        ParsedFont font,
        ushort glyphId,
        int quantizedTenths,
        bool synthBold,
        bool synthItalic,
        FontEdging edging,
        byte phase,
        bool hinting,
        int varWeightKey,
        ulong varCoordsHash,
        float[]? normalizedVarCoords)
    {
        var key = new GlyphCacheKey(fontId, glyphId, quantizedTenths, synthBold, synthItalic, edging, phase, hinting, varWeightKey, varCoordsHash);
        if (CacheMap.TryGetValue(key, out RasterizedGlyph? cached))
            return cached;

        RasterizedGlyph glyph = Rasterize(font, glyphId, quantizedTenths / 10f, synthBold, synthItalic, edging, phase * 0.25f, hinting, normalizedVarCoords);

        if (CacheMap.Count >= MaxCacheEntries)
        {
            lock (CacheSync)
            {
                if (CacheMap.Count >= MaxCacheEntries)
                {
                    CacheMap.Clear();
                    Interlocked.Increment(ref s_cacheEpoch);
                }
            }
        }
        CacheMap.TryAdd(key, glyph);
        return glyph;
    }

    public static RasterizedGlyph Rasterize(
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        bool synthBold = false,
        bool synthItalic = false,
        FontEdging edging = FontEdging.Antialias,
        float subpixelXOffset = 0f,
        bool hinting = false,
        float[]? normalizedVarCoords = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (fontSizePx <= 0f || glyphId >= font.NumGlyphs) return RasterizedGlyph.Empty;

        DecodedGlyphOutline outline = TrueTypeGlyphOutlineDecoder.Decode(font, glyphId, fontSizePx, synthItalic, normalizedVarCoords);
        if (outline.IsEmpty) return RasterizedGlyph.Empty;

        List<GlyphEdge> edges = outline.Edges;
        float outlineMinY = outline.MinY;
        float outlineMaxY = outline.MaxY;
        if (hinting && fontSizePx <= 28f)
        {
            List<GlyphEdge> fitted = GlyphClarityAndGamma.ApplyVerticalStemGridFitting(edges, fontSizePx, outline.HorizontalStems);
            if (!ReferenceEquals(fitted, edges))
            {
                edges = fitted;
                outlineMinY = float.PositiveInfinity;
                outlineMaxY = float.NegativeInfinity;
                for (int i = 0; i < edges.Count; i++)
                {
                    GlyphEdge e = edges[i];
                    if (e.Y0 < outlineMinY) outlineMinY = e.Y0;
                    if (e.Y1 < outlineMinY) outlineMinY = e.Y1;
                    if (e.Y0 > outlineMaxY) outlineMaxY = e.Y0;
                    if (e.Y1 > outlineMaxY) outlineMaxY = e.Y1;
                }
            }
        }

        float fracShift = subpixelXOffset - MathF.Floor(subpixelXOffset);
        float darkenHalf = edging == FontEdging.Alias ? 0f : GlyphClarityAndGamma.ComputeHorizontalStemDarkenHalfPx(fontSizePx);
        int synthPad = synthBold ? ComputeSyntheticBoldRadius(fontSizePx) + 1 : 1;
        int minX = (int)MathF.Floor(outline.MinX + fracShift - darkenHalf) - 1;
        int minY = (int)MathF.Floor(outlineMinY) - 1;
        int maxX = (int)MathF.Ceiling(outline.MaxX + fracShift + darkenHalf) + synthPad;
        int maxY = (int)MathF.Ceiling(outlineMaxY) + 1;
        int w = maxX - minX;
        int h = maxY - minY;
        if (w <= 0 || h <= 0 || w > 1024 || h > 1024) return RasterizedGlyph.Empty;

        if (edging == FontEdging.SubpixelAntialias)
        {
            return RasterizeSubpixelRgb(edges, w, h, minX, minY, fracShift, fontSizePx, synthBold, darkenHalf);
        }

        byte[] alpha = new byte[w * h];
        float[] rowCov = ArrayPool<float>.Shared.Rent(w);
        Crossing[] crossings = ArrayPool<Crossing>.Shared.Rent(Math.Max(64, edges.Count));
        PreparedGlyphEdge[] prepEdges = ArrayPool<PreparedGlyphEdge>.Shared.Rent(Math.Max(16, edges.Count));
        int prepCount = PrepareGlyphEdges(edges, fracShift, prepEdges);
        try
        {
            const float invSub = 1f / SubScanlines;
            for (int py = 0; py < h; py++)
            {
                Array.Clear(rowCov, 0, w);
                float baseY = minY + py;

                for (int s = 0; s < SubScanlines; s++)
                {
                    float sy = baseY + ((s + 0.5f) * invSub);
                    int crossCount = CollectCrossingsPrepared(prepEdges, prepCount, sy, ref crossings);
                    if (crossCount < 2) continue;

                    SortCrossings(crossings, crossCount);
                    AccumulateScanlineCoverage(crossings, crossCount, minX, w, invSub, rowCov, darkenHalf);
                }

                int rowOffset = py * w;
                for (int px = 0; px < w; px++)
                {
                    float c = Math.Clamp(rowCov[px], 0f, 1f);
                    if (edging == FontEdging.Alias)
                    {
                        alpha[rowOffset + px] = c >= 0.5f ? (byte)255 : (byte)0;
                    }
                    else if (c > 0.002f)
                    {
                        alpha[rowOffset + px] = (byte)Math.Clamp(MathF.Round(c * 255f), 0, 255);
                    }
                }
            }

            if (synthBold) ApplySyntheticBold(alpha, w, h, fontSizePx);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rowCov);
            ArrayPool<Crossing>.Shared.Return(crossings);
            ArrayPool<PreparedGlyphEdge>.Shared.Return(prepEdges);
        }

        return new RasterizedGlyph(w, h, minX, minY, alpha);
    }

    private static int PrepareGlyphEdges(List<GlyphEdge> edges, float fracShift, PreparedGlyphEdge[] output)
    {
        int count = 0;
        for (int i = 0; i < edges.Count; i++)
        {
            GlyphEdge e = edges[i];
            float dy = e.Y1 - e.Y0;
            if (MathF.Abs(dy) <= 1e-6f) continue;
            bool downward = dy > 0f;
            float yMin = downward ? e.Y0 : e.Y1;
            float yMax = downward ? e.Y1 : e.Y0;
            float xAtYMin = (downward ? e.X0 : e.X1) + fracShift;
            float invSlope = (e.X1 - e.X0) / dy;
            output[count++] = new PreparedGlyphEdge(yMin, yMax, xAtYMin, invSlope, downward ? 1 : -1);
        }
        Array.Sort(output, 0, count, PreparedEdgeComparer);
        return count;
    }

    private static int CollectCrossingsPrepared(PreparedGlyphEdge[] edges, int edgeCount, float sy, ref Crossing[] crossings)
    {
        int count = 0;
        for (int i = 0; i < edgeCount; i++)
        {
            PreparedGlyphEdge e = edges[i];
            if (e.YMin > sy) break;
            if (sy >= e.YMax) continue;

            float ix = e.XAtYMin + ((sy - e.YMin) * e.InvSlope);
            if (count >= crossings.Length)
            {
                Crossing[] expanded = ArrayPool<Crossing>.Shared.Rent(crossings.Length * 2);
                crossings.AsSpan(0, count).CopyTo(expanded);
                ArrayPool<Crossing>.Shared.Return(crossings);
                crossings = expanded;
            }
            crossings[count++] = new Crossing(ix, e.Dir);
        }
        return count;
    }

    private static RasterizedGlyph RasterizeSubpixelRgb(
        List<GlyphEdge> edges,
        int w,
        int h,
        int minX,
        int minY,
        float fracShift,
        float fontSizePx,
        bool synthBold,
        float darkenHalf)
    {
        int subW = w * 3;
        float subDarkenHalf = darkenHalf * 3f;
        byte[] alpha = new byte[w * h];
        byte[] rgb = new byte[w * h * 3];
        float[] subRow = ArrayPool<float>.Shared.Rent(subW + 2);
        Crossing[] crossings = ArrayPool<Crossing>.Shared.Rent(Math.Max(64, edges.Count));
        PreparedGlyphEdge[] prepEdges = ArrayPool<PreparedGlyphEdge>.Shared.Rent(Math.Max(16, edges.Count));
        int prepCount = PrepareGlyphEdges(edges, fracShift, prepEdges);
        try
        {
            const float invSub = 1f / SubScanlines;
            for (int py = 0; py < h; py++)
            {
                Array.Clear(subRow, 0, subW + 2);
                float baseY = minY + py;
                for (int s = 0; s < SubScanlines; s++)
                {
                    float sy = baseY + ((s + 0.5f) * invSub);
                    int crossCount = CollectCrossingsPrepared(prepEdges, prepCount, sy, ref crossings);
                    if (crossCount < 2) continue;
                    SortCrossings(crossings, crossCount);
                    int winding = 0;
                    float spanStart = 0f;
                    for (int i = 0; i < crossCount; i++)
                    {
                        int prevW = winding;
                        winding += crossings[i].Dir;
                        if (prevW == 0 && winding != 0) spanStart = (crossings[i].X - minX) * 3f;
                        else if (prevW != 0 && winding == 0)
                        {
                            float spanEnd = (crossings[i].X - minX) * 3f;
                            FillHorizontalSpan(spanStart, spanEnd, 0, subW, invSub, subRow, subDarkenHalf);
                        }
                    }
                }

                // 3-tap FIR 低通濾波減少 LCD 彩邊（權重 [0.25, 0.5, 0.25]）
                int rowA = py * w;
                int rowRgb = py * w * 3;
                for (int px = 0; px < w; px++)
                {
                    int b = px * 3;
                    float cR = ((b > 0 ? subRow[b - 1] : 0f) * 0.25f) + (subRow[b] * 0.5f) + (subRow[b + 1] * 0.25f);
                    float cG = (subRow[b] * 0.25f) + (subRow[b + 1] * 0.5f) + (subRow[b + 2] * 0.25f);
                    float cB = (subRow[b + 1] * 0.25f) + (subRow[b + 2] * 0.5f) + ((b + 3 < subW ? subRow[b + 3] : 0f) * 0.25f);
                    byte r8 = (byte)Math.Clamp(MathF.Round(cR * 255f), 0, 255);
                    byte g8 = (byte)Math.Clamp(MathF.Round(cG * 255f), 0, 255);
                    byte b8 = (byte)Math.Clamp(MathF.Round(cB * 255f), 0, 255);
                    rgb[rowRgb + (px * 3)] = r8;
                    rgb[rowRgb + (px * 3) + 1] = g8;
                    rgb[rowRgb + (px * 3) + 2] = b8;
                    alpha[rowA + px] = Math.Max(r8, Math.Max(g8, b8));
                }
            }
            if (synthBold) ApplySyntheticBoldSubpixel(rgb, alpha, w, h, fontSizePx);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(subRow);
            ArrayPool<Crossing>.Shared.Return(crossings);
            ArrayPool<PreparedGlyphEdge>.Shared.Return(prepEdges);
        }
        return new RasterizedGlyph(w, h, minX, minY, alpha, rgb);
    }

    private static void SortCrossings(Crossing[] crossings, int count)
    {
        for (int i = 1; i < count; i++)
        {
            Crossing key = crossings[i];
            int j = i - 1;
            while (j >= 0 && crossings[j].X > key.X)
            {
                crossings[j + 1] = crossings[j];
                j--;
            }
            crossings[j + 1] = key;
        }
    }

    private static void AccumulateScanlineCoverage(
        Crossing[] crossings,
        int count,
        int minX,
        int width,
        float weight,
        float[] rowCov,
        float darkenHalf)
    {
        int winding = 0;
        float spanStart = 0f;
        for (int i = 0; i < count; i++)
        {
            int prevWinding = winding;
            winding += crossings[i].Dir;
            if (prevWinding == 0 && winding != 0)
            {
                spanStart = crossings[i].X;
            }
            else if (prevWinding != 0 && winding == 0)
            {
                FillHorizontalSpan(spanStart, crossings[i].X, minX, width, weight, rowCov, darkenHalf);
            }
        }
    }

    private static void FillHorizontalSpan(float x0, float x1, int minX, int width, float weight, float[] rowCov, float darkenHalf)
    {
        float localStart = MathF.Max(0f, (x0 - darkenHalf) - minX);
        float localEnd = MathF.Min(width, (x1 + darkenHalf) - minX);
        if (localEnd <= localStart) return;

        int px0 = Math.Clamp((int)MathF.Floor(localStart), 0, width - 1);
        int px1 = Math.Clamp((int)MathF.Floor(localEnd - 1e-5f), 0, width - 1);

        if (px0 == px1)
        {
            rowCov[px0] += (localEnd - localStart) * weight;
            return;
        }

        rowCov[px0] += ((px0 + 1f) - localStart) * weight;
        for (int px = px0 + 1; px < px1; px++)
        {
            rowCov[px] += weight;
        }
        rowCov[px1] += (localEnd - px1) * weight;
    }

    private static int ComputeSyntheticBoldRadius(float fontSizePx)
        => Math.Clamp((int)MathF.Round(fontSizePx * 0.045f), 1, 6);

    private static void ApplySyntheticBold(byte[] alpha, int width, int height, float fontSizePx)
    {
        int radius = ComputeSyntheticBoldRadius(fontSizePx);
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = width - 1; x >= 1; x--)
            {
                int best = alpha[row + x];
                int maxShift = Math.Min(radius, x);
                for (int dx = 1; dx <= maxShift; dx++)
                {
                    float atten = 0.85f - ((dx - 1) * 0.12f);
                    int boosted = (int)MathF.Round(alpha[row + x - dx] * MathF.Max(0.35f, atten));
                    if (boosted > best)
                    {
                        best = boosted;
                    }
                }
                alpha[row + x] = (byte)Math.Min(255, best);
            }
        }
    }

    private static void ApplySyntheticBoldSubpixel(byte[] rgb, byte[] alpha, int width, int height, float fontSizePx)
    {
        int subW = width * 3;
        int subRadius = ComputeSyntheticBoldRadius(fontSizePx) * 3;
        for (int y = 0; y < height; y++)
        {
            int rowRgb = y * subW;
            for (int sx = subW - 1; sx >= 1; sx--)
            {
                int best = rgb[rowRgb + sx];
                int maxShift = Math.Min(subRadius, sx);
                for (int dx = 1; dx <= maxShift; dx++)
                {
                    float atten = 0.85f - ((dx - 1) * (0.12f / 3f));
                    int boosted = (int)MathF.Round(rgb[rowRgb + sx - dx] * MathF.Max(0.35f, atten));
                    if (boosted > best)
                    {
                        best = boosted;
                    }
                }
                rgb[rowRgb + sx] = (byte)Math.Min(255, best);
            }

            int rowA = y * width;
            for (int px = 0; px < width; px++)
            {
                int i = rowRgb + (px * 3);
                alpha[rowA + px] = Math.Max(rgb[i], Math.Max(rgb[i + 1], rgb[i + 2]));
            }
        }
    }
}

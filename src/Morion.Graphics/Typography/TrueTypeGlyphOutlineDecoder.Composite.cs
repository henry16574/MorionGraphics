using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Typography;

public static partial class TrueTypeGlyphOutlineDecoder
{
    private readonly record struct OutlineTransform(float M00, float M01, float M10, float M11, float Dx, float Dy)
    {
        public static OutlineTransform Identity => new(1f, 0f, 0f, 1f, 0f, 0f);
        public bool IsIdentity => M00 == 1f && M01 == 0f && M10 == 0f && M11 == 1f && Dx == 0f && Dy == 0f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public PointF Apply(float x, float y) => new((x * M00) + (y * M10) + Dx, (x * M01) + (y * M11) + Dy);

        public static OutlineTransform Combine(in OutlineTransform parent, in OutlineTransform child) => new(
            (child.M00 * parent.M00) + (child.M01 * parent.M10),
            (child.M00 * parent.M01) + (child.M01 * parent.M11),
            (child.M10 * parent.M00) + (child.M11 * parent.M10),
            (child.M10 * parent.M01) + (child.M11 * parent.M11),
            (child.Dx * parent.M00) + (child.Dy * parent.M10) + parent.Dx,
            (child.Dx * parent.M01) + (child.Dy * parent.M11) + parent.Dy);
    }

    private static void DecodeInto(
        ParsedFont font,
        ReadOnlySpan<byte> glyf,
        ushort glyphId,
        float scale,
        bool synthItalic,
        in OutlineTransform xf,
        int depth,
        List<GlyphEdge> edges,
        List<GlyphEdge>? horizontalStems,
        float[]? normalizedVarCoords)
    {
        if (depth > 8 || glyphId >= font.NumGlyphs || glyphId + 1 >= font.LocaOffsets.Length) return;

        int start = font.LocaOffsets[glyphId];
        int end = font.LocaOffsets[glyphId + 1];
        if (end <= start || end - start < 10 || end > glyf.Length) return;

        ReadOnlySpan<byte> g = glyf.Slice(start, end - start);
        short contourCount = BinaryPrimitives.ReadInt16BigEndian(g.Slice(0, 2));
        if (contourCount > 0)
        {
            DecodeSimpleGlyph(font, glyphId, g, contourCount, scale, synthItalic, in xf, edges, horizontalStems, normalizedVarCoords);
        }
        else if (contourCount < 0)
        {
            DecodeCompositeGlyph(font, glyphId, glyf, g[10..], scale, synthItalic, in xf, depth, edges, horizontalStems, normalizedVarCoords);
        }
    }

    private static void DecodeSimpleGlyph(
        ParsedFont font,
        ushort glyphId,
        ReadOnlySpan<byte> g,
        int contourCount,
        float scale,
        bool synthItalic,
        in OutlineTransform xf,
        List<GlyphEdge> edges,
        List<GlyphEdge>? horizontalStems,
        float[]? normalizedVarCoords)
    {
        int headerBytes = 10 + (contourCount * 2);
        if (g.Length < headerBytes + 2) return;

        int lastPtIndex = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + ((contourCount - 1) * 2), 2));
        int pointCount = lastPtIndex + 1;
        if (pointCount <= 0 || pointCount > 16384) return;

        int instrLen = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(headerBytes, 2));
        int pos = headerBytes + 2 + instrLen;
        if (pos > g.Length) return;

        byte[]? rentedFlags = null;
        short[]? rentedXs = null;
        short[]? rentedYs = null;
        PointF[]? rentedPts = null;
        try
        {
            Span<byte> flags = pointCount <= 256
                ? stackalloc byte[pointCount]
                : (rentedFlags = ArrayPool<byte>.Shared.Rent(pointCount)).AsSpan(0, pointCount);
            for (int i = 0; i < pointCount; i++)
            {
                if (pos >= g.Length) return;
                byte flag = g[pos++];
                flags[i] = flag;
                if ((flag & FlagRepeat) != 0)
                {
                    if (pos >= g.Length) return;
                    int rep = g[pos++];
                    int stop = Math.Min(pointCount, i + 1 + rep);
                    flags.Slice(i + 1, stop - (i + 1)).Fill(flag);
                    i = stop - 1;
                }
            }

            Span<short> xs = pointCount <= 256
                ? stackalloc short[pointCount]
                : (rentedXs = ArrayPool<short>.Shared.Rent(pointCount)).AsSpan(0, pointCount);
            Span<short> ys = pointCount <= 256
                ? stackalloc short[pointCount]
                : (rentedYs = ArrayPool<short>.Shared.Rent(pointCount)).AsSpan(0, pointCount);

            ReadCoordsInto(g, ref pos, flags, FlagXShort, FlagXSameOrPos, xs);
            ReadCoordsInto(g, ref pos, flags, FlagYShort, FlagYSameOrPos, ys);

            if (normalizedVarCoords is { Length: > 0 })
            {
                ushort[] endPts = new ushort[contourCount];
                for (int c = 0; c < contourCount; c++)
                {
                    endPts[c] = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + (c * 2), 2));
                }
                short[] varXs = xs.ToArray();
                short[] varYs = ys.ToArray();
                VariableFontSupport.ApplyGlyphVariationDeltas(font, glyphId, normalizedVarCoords, varXs, varYs, endPts);
                varXs.AsSpan().CopyTo(xs);
                varYs.AsSpan().CopyTo(ys);
            }

            Span<PointF> projectedPts = pointCount <= 256
                ? stackalloc PointF[pointCount]
                : (rentedPts = ArrayPool<PointF>.Shared.Rent(pointCount)).AsSpan(0, pointCount);
            float negScale = -scale;
            if (xf.IsIdentity && !synthItalic)
            {
                for (int i = 0; i < pointCount; i++)
                {
                    projectedPts[i] = new PointF(xs[i] * scale, ys[i] * negScale);
                }
            }
            else
            {
                float italicFactor = synthItalic ? scale * 0.21f : 0f;
                for (int i = 0; i < pointCount; i++)
                {
                    PointF t = xf.Apply(xs[i], ys[i]);
                    projectedPts[i] = new PointF((t.X * scale) + (t.Y * italicFactor), t.Y * negScale);
                }
            }

            int cStart = 0;
            for (int c = 0; c < contourCount; c++)
            {
                int cEnd = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + (c * 2), 2));
                if (cEnd < cStart || cEnd >= pointCount) break;
                FlattenContour(projectedPts, flags, cStart, cEnd, edges, horizontalStems);
                cStart = cEnd + 1;
            }
        }
        finally
        {
            if (rentedFlags is not null) ArrayPool<byte>.Shared.Return(rentedFlags);
            if (rentedXs is not null) ArrayPool<short>.Shared.Return(rentedXs);
            if (rentedYs is not null) ArrayPool<short>.Shared.Return(rentedYs);
            if (rentedPts is not null) ArrayPool<PointF>.Shared.Return(rentedPts);
        }
    }

    private static void DecodeCompositeGlyph(
        ParsedFont font,
        ushort parentGlyphId,
        ReadOnlySpan<byte> glyf,
        ReadOnlySpan<byte> compData,
        float scale,
        bool synthItalic,
        in OutlineTransform parentXf,
        int depth,
        List<GlyphEdge> edges,
        List<GlyphEdge>? horizontalStems,
        float[]? normalizedVarCoords)
    {
        List<(ushort SubGid, OutlineTransform ChildXf)> components =
            ReadCompositeComponents(font, glyf, parentGlyphId, compData, normalizedVarCoords, depth);
        for (int i = 0; i < components.Count; i++)
        {
            OutlineTransform combined = OutlineTransform.Combine(in parentXf, components[i].ChildXf);
            DecodeInto(font, glyf, components[i].SubGid, scale, synthItalic, in combined, depth + 1, edges, horizontalStems, normalizedVarCoords);
        }
    }

    private static List<(ushort SubGid, OutlineTransform ChildXf)> ReadCompositeComponents(
        ParsedFont font,
        ReadOnlySpan<byte> glyf,
        ushort parentGlyphId,
        ReadOnlySpan<byte> compData,
        float[]? normalizedVarCoords,
        int depth)
    {
        var list = new List<(ushort SubGid, OutlineTransform ChildXf)>(4);
        List<PointF>? accumulatedParentPts = null;
        int pos = 0;
        bool more = true;
        while (more && pos + 4 <= compData.Length)
        {
            ushort compFlags = BinaryPrimitives.ReadUInt16BigEndian(compData.Slice(pos, 2));
            ushort subGid = BinaryPrimitives.ReadUInt16BigEndian(compData.Slice(pos + 2, 2));
            pos += 4;

            bool argsAreXy = (compFlags & CompArgsAreXyValues) != 0;
            float dx = 0f, dy = 0f;
            int parentPtIdx = -1, childPtIdx = -1;
            if ((compFlags & CompArgsAreWords) != 0)
            {
                if (pos + 4 > compData.Length) break;
                if (argsAreXy)
                {
                    dx = BinaryPrimitives.ReadInt16BigEndian(compData.Slice(pos, 2));
                    dy = BinaryPrimitives.ReadInt16BigEndian(compData.Slice(pos + 2, 2));
                }
                else
                {
                    parentPtIdx = BinaryPrimitives.ReadUInt16BigEndian(compData.Slice(pos, 2));
                    childPtIdx = BinaryPrimitives.ReadUInt16BigEndian(compData.Slice(pos + 2, 2));
                }
                pos += 4;
            }
            else
            {
                if (pos + 2 > compData.Length) break;
                if (argsAreXy)
                {
                    dx = unchecked((sbyte)compData[pos]);
                    dy = unchecked((sbyte)compData[pos + 1]);
                }
                else
                {
                    parentPtIdx = compData[pos];
                    childPtIdx = compData[pos + 1];
                }
                pos += 2;
            }

            float m00 = 1f, m01 = 0f, m10 = 0f, m11 = 1f;
            if ((compFlags & CompWeHaveScale) != 0)
            {
                if (pos + 2 > compData.Length) break;
                m00 = m11 = ReadF2Dot14(compData.Slice(pos, 2));
                pos += 2;
            }
            else if ((compFlags & CompWeHaveXyScale) != 0)
            {
                if (pos + 4 > compData.Length) break;
                m00 = ReadF2Dot14(compData.Slice(pos, 2));
                m11 = ReadF2Dot14(compData.Slice(pos + 2, 2));
                pos += 4;
            }
            else if ((compFlags & CompWeHaveTwoByTwo) != 0)
            {
                if (pos + 8 > compData.Length) break;
                m00 = ReadF2Dot14(compData.Slice(pos, 2));
                m01 = ReadF2Dot14(compData.Slice(pos + 2, 2));
                m10 = ReadF2Dot14(compData.Slice(pos + 4, 2));
                m11 = ReadF2Dot14(compData.Slice(pos + 6, 2));
                pos += 8;
            }

            if (!argsAreXy && depth < 8)
            {
                if (accumulatedParentPts is null)
                {
                    accumulatedParentPts = [];
                    for (int prev = 0; prev < list.Count; prev++)
                    {
                        TryCollectGlyphFontUnitPoints(font, glyf, list[prev].SubGid, list[prev].ChildXf, normalizedVarCoords, depth + 1, accumulatedParentPts);
                    }
                }

                var childPts = new List<PointF>();
                var childScaleXf = new OutlineTransform(m00, m01, m10, m11, 0f, 0f);
                TryCollectGlyphFontUnitPoints(font, glyf, subGid, in childScaleXf, normalizedVarCoords, depth + 1, childPts);
                if ((uint)parentPtIdx < (uint)accumulatedParentPts.Count && (uint)childPtIdx < (uint)childPts.Count)
                {
                    dx = accumulatedParentPts[parentPtIdx].X - childPts[childPtIdx].X;
                    dy = accumulatedParentPts[parentPtIdx].Y - childPts[childPtIdx].Y;
                }
                for (int k = 0; k < childPts.Count; k++)
                {
                    accumulatedParentPts.Add(new PointF(childPts[k].X + dx, childPts[k].Y + dy));
                }
            }
            else if (accumulatedParentPts is not null && depth < 8)
            {
                var curXf = new OutlineTransform(m00, m01, m10, m11, dx, dy);
                TryCollectGlyphFontUnitPoints(font, glyf, subGid, in curXf, normalizedVarCoords, depth + 1, accumulatedParentPts);
            }

            list.Add((subGid, new OutlineTransform(m00, m01, m10, m11, dx, dy)));
            more = (compFlags & CompMoreComponents) != 0;
        }

        if (list.Count > 0 && normalizedVarCoords is { Length: > 0 })
        {
            float[] compDx = new float[list.Count];
            float[] compDy = new float[list.Count];
            VariableFontSupport.ApplyCompositeVariationDeltas(font, parentGlyphId, normalizedVarCoords, compDx, compDy);
            for (int i = 0; i < list.Count; i++)
            {
                OutlineTransform xf = list[i].ChildXf;
                if (compDx[i] != 0f || compDy[i] != 0f)
                {
                    list[i] = (list[i].SubGid, xf with { Dx = xf.Dx + compDx[i], Dy = xf.Dy + compDy[i] });
                }
            }
        }

        return list;
    }

    private static void TryCollectGlyphFontUnitPoints(
        ParsedFont font,
        ReadOnlySpan<byte> glyf,
        ushort glyphId,
        in OutlineTransform xf,
        float[]? normalizedVarCoords,
        int depth,
        List<PointF> output)
    {
        if (depth > 8 || glyphId >= font.NumGlyphs || glyphId + 1 >= font.LocaOffsets.Length) return;
        int start = font.LocaOffsets[glyphId];
        int end = font.LocaOffsets[glyphId + 1];
        if (end <= start || end - start < 10 || end > glyf.Length) return;

        ReadOnlySpan<byte> g = glyf.Slice(start, end - start);
        short contourCount = BinaryPrimitives.ReadInt16BigEndian(g.Slice(0, 2));
        if (contourCount > 0)
        {
            int headerBytes = 10 + (contourCount * 2);
            if (g.Length < headerBytes + 2) return;

            int lastPtIndex = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + ((contourCount - 1) * 2), 2));
            int pointCount = lastPtIndex + 1;
            if (pointCount <= 0 || pointCount > 16384) return;

            int instrLen = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(headerBytes, 2));
            int pos = headerBytes + 2 + instrLen;
            if (pos >= g.Length) return;

            byte[]? rentedFlags = null;
            short[]? rentedXs = null;
            short[]? rentedYs = null;
            try
            {
                Span<byte> flags = pointCount <= 256
                    ? stackalloc byte[pointCount]
                    : (rentedFlags = ArrayPool<byte>.Shared.Rent(pointCount)).AsSpan(0, pointCount);
                int flagIdx = 0;
                while (flagIdx < pointCount && pos < g.Length)
                {
                    byte fl = g[pos++];
                    flags[flagIdx++] = fl;
                    if ((fl & FlagRepeat) != 0 && pos < g.Length)
                    {
                        byte rep = g[pos++];
                        int stop = Math.Min(pointCount, flagIdx + rep);
                        flags.Slice(flagIdx, stop - flagIdx).Fill(fl);
                        flagIdx = stop;
                    }
                }
                if (flagIdx < pointCount) flags.Slice(flagIdx).Clear();

                Span<short> xs = pointCount <= 256
                    ? stackalloc short[pointCount]
                    : (rentedXs = ArrayPool<short>.Shared.Rent(pointCount)).AsSpan(0, pointCount);
                Span<short> ys = pointCount <= 256
                    ? stackalloc short[pointCount]
                    : (rentedYs = ArrayPool<short>.Shared.Rent(pointCount)).AsSpan(0, pointCount);

                ReadCoordsInto(g, ref pos, flags, FlagXShort, FlagXSameOrPos, xs);
                ReadCoordsInto(g, ref pos, flags, FlagYShort, FlagYSameOrPos, ys);

                if (normalizedVarCoords is { Length: > 0 })
                {
                    ushort[] endPts = new ushort[contourCount];
                    for (int c = 0; c < contourCount; c++)
                    {
                        endPts[c] = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + (c * 2), 2));
                    }
                    short[] varXs = xs.ToArray();
                    short[] varYs = ys.ToArray();
                    VariableFontSupport.ApplyGlyphVariationDeltas(font, glyphId, normalizedVarCoords, varXs, varYs, endPts);
                    varXs.AsSpan().CopyTo(xs);
                    varYs.AsSpan().CopyTo(ys);
                }

                for (int i = 0; i < pointCount; i++)
                {
                    output.Add(xf.Apply(xs[i], ys[i]));
                }
            }
            finally
            {
                if (rentedFlags is not null) ArrayPool<byte>.Shared.Return(rentedFlags);
                if (rentedXs is not null) ArrayPool<short>.Shared.Return(rentedXs);
                if (rentedYs is not null) ArrayPool<short>.Shared.Return(rentedYs);
            }
        }
        else if (contourCount < 0)
        {
            List<(ushort SubGid, OutlineTransform ChildXf)> components =
                ReadCompositeComponents(font, glyf, glyphId, g[10..], normalizedVarCoords, depth);
            for (int i = 0; i < components.Count; i++)
            {
                OutlineTransform combined = OutlineTransform.Combine(in xf, components[i].ChildXf);
                TryCollectGlyphFontUnitPoints(font, glyf, components[i].SubGid, in combined, normalizedVarCoords, depth + 1, output);
            }
        }
    }

    private static void FlattenContour(
        ReadOnlySpan<PointF> projectedPts,
        ReadOnlySpan<byte> flags,
        int cStart,
        int cEnd,
        List<GlyphEdge> edges,
        List<GlyphEdge>? horizontalStems)
    {
        int len = cEnd - cStart + 1;
        if (len < 2) return;

        ReadOnlySpan<PointF> cPts = projectedPts.Slice(cStart, len);
        ReadOnlySpan<byte> cFlags = flags.Slice(cStart, len);

        PointF startPt;
        int startIdx;
        if ((cFlags[0] & FlagOnCurve) != 0)
        {
            startPt = cPts[0];
            startIdx = 1;
        }
        else if ((cFlags[len - 1] & FlagOnCurve) != 0)
        {
            startPt = cPts[len - 1];
            startIdx = 0;
        }
        else
        {
            PointF last = cPts[len - 1];
            PointF first = cPts[0];
            startPt = new PointF((last.X + first.X) * 0.5f, (last.Y + first.Y) * 0.5f);
            startIdx = 0;
        }

        PointF cur = startPt;
        int processed = 0;
        int idx = startIdx == len ? 0 : startIdx;
        while (processed < len)
        {
            PointF pt = cPts[idx];
            if ((cFlags[idx] & FlagOnCurve) != 0)
            {
                AddEdgeIfNonZero(cur, pt, edges, horizontalStems);
                cur = pt;
                processed++;
                if (++idx == len) idx = 0;
            }
            else
            {
                int nextIdx = idx + 1;
                if (nextIdx == len) nextIdx = 0;
                PointF next = cPts[nextIdx];
                if ((cFlags[nextIdx] & FlagOnCurve) != 0)
                {
                    EmitQuadratic(cur, pt, next, edges, horizontalStems);
                    cur = next;
                    processed += 2;
                    idx = nextIdx + 1;
                    if (idx == len) idx = 0;
                }
                else
                {
                    PointF mid = new((pt.X + next.X) * 0.5f, (pt.Y + next.Y) * 0.5f);
                    EmitQuadratic(cur, pt, mid, edges, horizontalStems);
                    cur = mid;
                    processed++;
                    idx = nextIdx;
                }
            }
        }

        if (MathF.Abs(cur.X - startPt.X) > 1e-4f || MathF.Abs(cur.Y - startPt.Y) > 1e-4f)
        {
            AddEdgeIfNonZero(cur, startPt, edges, horizontalStems);
        }
    }

    private static void EmitQuadratic(PointF p0, PointF p1, PointF p2, List<GlyphEdge> edges, List<GlyphEdge>? horizontalStems)
    {
        float flatness = MathF.Abs((p0.X + p2.X - (2f * p1.X))) + MathF.Abs((p0.Y + p2.Y - (2f * p1.Y)));
        int steps = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(flatness * 3.5f)), 2, 12);
        PointF prev = p0;
        for (int s = 1; s <= steps; s++)
        {
            float t = s / (float)steps;
            float inv = 1f - t;
            PointF next = new(
                (inv * inv * p0.X) + (2f * inv * t * p1.X) + (t * t * p2.X),
                (inv * inv * p0.Y) + (2f * inv * t * p1.Y) + (t * t * p2.Y));
            AddEdgeIfNonZero(prev, next, edges, horizontalStems);
            prev = next;
        }
    }

    private static void AddEdgeIfNonZero(PointF a, PointF b, List<GlyphEdge> edges, List<GlyphEdge>? horizontalStems)
    {
        if (MathF.Abs(a.Y - b.Y) < 1e-5f)
        {
            if (horizontalStems is not null && MathF.Abs(a.X - b.X) >= 0.45f)
            {
                horizontalStems.Add(new GlyphEdge(a.X, a.Y, b.X, b.Y));
            }
            return; // 水平邊對掃描線交叉沒有貢獻
        }
        edges.Add(new GlyphEdge(a.X, a.Y, b.X, b.Y));
    }

    private static void ReadCoordsInto(
        ReadOnlySpan<byte> g,
        ref int pos,
        ReadOnlySpan<byte> flags,
        byte shortFlag,
        byte sameOrPosFlag,
        Span<short> dst)
    {
        int cur = 0;
        int gLen = g.Length;
        int count = dst.Length;
        for (int i = 0; i < count; i++)
        {
            byte fl = flags[i];
            if ((fl & shortFlag) != 0)
            {
                if (pos >= gLen) { dst.Slice(i).Clear(); return; }
                int mag = g[pos++];
                cur += (fl & sameOrPosFlag) != 0 ? mag : -mag;
            }
            else if ((fl & sameOrPosFlag) == 0)
            {
                if (pos + 2 > gLen) { dst.Slice(i).Clear(); return; }
                cur += BinaryPrimitives.ReadInt16BigEndian(g.Slice(pos, 2));
                pos += 2;
            }
            dst[i] = (short)cur;
        }
    }

    private static float ReadF2Dot14(ReadOnlySpan<byte> bytes) =>
        BinaryPrimitives.ReadInt16BigEndian(bytes) / 16384f;
}

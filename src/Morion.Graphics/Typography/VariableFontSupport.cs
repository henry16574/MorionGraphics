using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Morion.Graphics.Typography;

public readonly record struct FontVariationAxis(string Tag, float Value);

public readonly record struct VariableFontAxisInfo(string Tag, float MinValue, float DefaultValue, float MaxValue);

/// <summary>純託管 OpenType Variable Fonts (<c>fvar</c>/<c>avar</c>/<c>gvar</c>) 變異軸解析、IUP 內插與座標偏移支援。</summary>
public static class VariableFontSupport
{
    public static IReadOnlyList<VariableFontAxisInfo> GetAxes(ParsedFont font)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (!font.TryGetTableSpan("fvar", out ReadOnlySpan<byte> fvar) || fvar.Length < 16)
            return [];

        ushort axisArrayOff = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(4, 2));
        ushort axisCount = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(8, 2));
        ushort axisSize = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(10, 2));
        if (axisSize < 20 || axisArrayOff + (axisCount * axisSize) > fvar.Length) return [];

        var list = new List<VariableFontAxisInfo>(axisCount);
        for (int i = 0; i < axisCount; i++)
        {
            int o = axisArrayOff + (i * axisSize);
            string tag = Encoding.ASCII.GetString(fvar.Slice(o, 4));
            float min = ReadFixed(fvar.Slice(o + 4, 4));
            float def = ReadFixed(fvar.Slice(o + 8, 4));
            float max = ReadFixed(fvar.Slice(o + 12, 4));
            list.Add(new VariableFontAxisInfo(tag, min, def, max));
        }
        return list;
    }

    public static float[] NormalizeCoordinates(ParsedFont font, ReadOnlySpan<FontVariationAxis> userAxes)
    {
        IReadOnlyList<VariableFontAxisInfo> axes = GetAxes(font);
        if (axes.Count == 0) return [];

        float[] norm = new float[axes.Count];
        for (int i = 0; i < axes.Count; i++)
        {
            VariableFontAxisInfo ax = axes[i];
            float val = ax.DefaultValue;
            for (int u = 0; u < userAxes.Length; u++)
            {
                if (string.Equals(userAxes[u].Tag, ax.Tag, StringComparison.OrdinalIgnoreCase))
                {
                    val = Math.Clamp(userAxes[u].Value, ax.MinValue, ax.MaxValue);
                    break;
                }
            }

            float n = val < ax.DefaultValue
                ? (ax.DefaultValue - ax.MinValue > 1e-5f ? (val - ax.DefaultValue) / (ax.DefaultValue - ax.MinValue) : 0f)
                : (ax.MaxValue - ax.DefaultValue > 1e-5f ? (val - ax.DefaultValue) / (ax.MaxValue - ax.DefaultValue) : 0f);
            norm[i] = Math.Clamp(n, -1f, 1f);
        }

        if (font.TryGetTableSpan("avar", out ReadOnlySpan<byte> avar) && avar.Length >= 8)
        {
            ApplyAvarMapping(avar, norm);
        }
        return norm;
    }

    internal static float EvaluateAxisTentScalar(float coord, float start, float peak, float end)
    {
        if (MathF.Abs(peak) < 1e-5f)
        {
            return 1f;
        }

        if (start > peak || peak > end || (start < 0f && end > 0f))
        {
            return 0f;
        }

        if (coord < start || coord > end)
        {
            return 0f;
        }

        if (MathF.Abs(coord - peak) < 1e-6f)
        {
            return 1f;
        }

        if (coord < peak)
        {
            float denom = peak - start;
            return denom > 1e-6f ? Math.Clamp((coord - start) / denom, 0f, 1f) : 1f;
        }
        else
        {
            float denom = end - peak;
            return denom > 1e-6f ? Math.Clamp((end - coord) / denom, 0f, 1f) : 1f;
        }
    }

    /// <summary>套用 <c>gvar</c> 變異偏移至 <c>glyf</c> 輪廓點座標陣列（含 4 個 phantom points）。</summary>
    public static void ApplyGlyphVariationDeltas(
        ParsedFont font,
        ushort glyphId,
        float[] normalizedCoords,
        short[] xs,
        short[] ys)
        => ApplyGlyphVariationDeltas(font, glyphId, normalizedCoords, xs, ys, ReadOnlySpan<ushort>.Empty);

    /// <summary>套用 <c>gvar</c> 變異偏移至 <c>glyf</c> 輪廓點座標陣列，並在稀疏點定義時依 OpenType IUP 規則內插未參照點。</summary>
    public static void ApplyGlyphVariationDeltas(
        ParsedFont font,
        ushort glyphId,
        float[] normalizedCoords,
        short[] xs,
        short[] ys,
        ReadOnlySpan<ushort> contourEndPts)
    {
        if (normalizedCoords.Length == 0 || xs.Length == 0 || xs.Length != ys.Length ||
            !TryLocateGlyphVarData(font, glyphId, normalizedCoords.Length, out ReadOnlySpan<byte> gvar, out ReadOnlySpan<byte> glyphVar,
                out ushort axisCount, out ushort sharedTupleCount, out uint sharedTuplesOff))
        {
            return;
        }

        ushort tupleCountRaw = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(0, 2));
        int tupleCount = tupleCountRaw & 0x0FFF;
        bool hasSharedPts = (tupleCountRaw & 0x8000) != 0;
        ushort serialOff = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(2, 2));
        if (tupleCount == 0 || serialOff > glyphVar.Length)
        {
            return;
        }

        int n = xs.Length;
        int totalPts = n + 4;
        int hdrPos = 4;
        int dataPos = serialOff;
        int[]? sharedPts = null;
        if (hasSharedPts && dataPos < glyphVar.Length)
        {
            sharedPts = ReadPackedPointNumbers(glyphVar, ref dataPos, totalPts);
        }

        float[] accumDx = ArrayPool<float>.Shared.Rent(n);
        float[] accumDy = ArrayPool<float>.Shared.Rent(n);
        float[] tupleDx = ArrayPool<float>.Shared.Rent(n);
        float[] tupleDy = ArrayPool<float>.Shared.Rent(n);
        bool[] touched = ArrayPool<bool>.Shared.Rent(n);
        Span<float> peak = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        Span<float> start = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        Span<float> end = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        try
        {
            Array.Clear(accumDx, 0, n);
            Array.Clear(accumDy, 0, n);

            for (int t = 0; t < tupleCount && hdrPos + 4 <= glyphVar.Length; t++)
            {
                ushort varDataSize = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(hdrPos, 2));
                ushort tupleIdx = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(hdrPos + 2, 2));
                hdrPos += 4;

                ReadTupleHeader(gvar, glyphVar, ref hdrPos, tupleIdx, axisCount, sharedTupleCount, sharedTuplesOff, peak, start, end);
                float scalar = ComputeTupleScalar(normalizedCoords, peak, start, end, axisCount);

                if (dataPos + varDataSize > glyphVar.Length)
                {
                    break;
                }

                if (scalar > 1e-4f)
                {
                    int pPos = dataPos;
                    bool hasPrivatePts = (tupleIdx & 0x2000) != 0;
                    int[]? pts = hasPrivatePts
                        ? ReadPackedPointNumbers(glyphVar, ref pPos, totalPts)
                        : (hasSharedPts ? sharedPts : null);

                    int ptCount = pts is null ? totalPts : pts.Length;
                    short[] dx = ReadPackedDeltas(glyphVar, ref pPos, ptCount);
                    short[] dy = ReadPackedDeltas(glyphVar, ref pPos, ptCount);

                    if (pts is null)
                    {
                        int limit = Math.Min(n, ptCount);
                        for (int k = 0; k < limit; k++)
                        {
                            accumDx[k] += dx[k] * scalar;
                            accumDy[k] += dy[k] * scalar;
                        }
                    }
                    else
                    {
                        Array.Clear(tupleDx, 0, n);
                        Array.Clear(tupleDy, 0, n);
                        Array.Clear(touched, 0, n);
                        for (int k = 0; k < ptCount; k++)
                        {
                            int targetIdx = pts[k];
                            if ((uint)targetIdx < (uint)n)
                            {
                                tupleDx[targetIdx] = dx[k];
                                tupleDy[targetIdx] = dy[k];
                                touched[targetIdx] = true;
                            }
                        }

                        if (!contourEndPts.IsEmpty)
                        {
                            InterpolateUnreferencedPoints(xs, tupleDx, touched, contourEndPts);
                            InterpolateUnreferencedPoints(ys, tupleDy, touched, contourEndPts);
                        }

                        for (int k = 0; k < n; k++)
                        {
                            accumDx[k] += tupleDx[k] * scalar;
                            accumDy[k] += tupleDy[k] * scalar;
                        }
                    }
                }

                dataPos += varDataSize;
            }

            for (int k = 0; k < n; k++)
            {
                xs[k] = (short)MathF.Round(xs[k] + accumDx[k]);
                ys[k] = (short)MathF.Round(ys[k] + accumDy[k]);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(accumDx);
            ArrayPool<float>.Shared.Return(accumDy);
            ArrayPool<float>.Shared.Return(tupleDx);
            ArrayPool<float>.Shared.Return(tupleDy);
            ArrayPool<bool>.Shared.Return(touched);
        }
    }

    internal static void ApplyCompositeVariationDeltas(
        ParsedFont font,
        ushort glyphId,
        float[] normalizedCoords,
        float[] compDx,
        float[] compDy)
    {
        if (normalizedCoords.Length == 0 || compDx.Length == 0 || compDx.Length != compDy.Length ||
            !TryLocateGlyphVarData(font, glyphId, normalizedCoords.Length, out ReadOnlySpan<byte> gvar, out ReadOnlySpan<byte> glyphVar,
                out ushort axisCount, out ushort sharedTupleCount, out uint sharedTuplesOff))
        {
            return;
        }

        ushort tupleCountRaw = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(0, 2));
        int tupleCount = tupleCountRaw & 0x0FFF;
        bool hasSharedPts = (tupleCountRaw & 0x8000) != 0;
        ushort serialOff = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(2, 2));
        if (tupleCount == 0 || serialOff > glyphVar.Length)
        {
            return;
        }

        int n = compDx.Length;
        int totalPts = n + 4;
        int hdrPos = 4;
        int dataPos = serialOff;
        int[]? sharedPts = hasSharedPts && dataPos < glyphVar.Length
            ? ReadPackedPointNumbers(glyphVar, ref dataPos, totalPts)
            : null;

        Span<float> peak = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        Span<float> start = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        Span<float> end = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];

        for (int t = 0; t < tupleCount && hdrPos + 4 <= glyphVar.Length; t++)
        {
            ushort varDataSize = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(hdrPos, 2));
            ushort tupleIdx = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(hdrPos + 2, 2));
            hdrPos += 4;

            ReadTupleHeader(gvar, glyphVar, ref hdrPos, tupleIdx, axisCount, sharedTupleCount, sharedTuplesOff, peak, start, end);
            float scalar = ComputeTupleScalar(normalizedCoords, peak, start, end, axisCount);
            if (dataPos + varDataSize > glyphVar.Length)
            {
                break;
            }

            if (scalar > 1e-4f)
            {
                int pPos = dataPos;
                int[]? pts = (tupleIdx & 0x2000) != 0
                    ? ReadPackedPointNumbers(glyphVar, ref pPos, totalPts)
                    : (hasSharedPts ? sharedPts : null);
                int ptCount = pts is null ? totalPts : pts.Length;
                short[] dx = ReadPackedDeltas(glyphVar, ref pPos, ptCount);
                short[] dy = ReadPackedDeltas(glyphVar, ref pPos, ptCount);
                for (int k = 0; k < ptCount; k++)
                {
                    int targetIdx = pts is null ? k : pts[k];
                    if ((uint)targetIdx < (uint)n)
                    {
                        compDx[targetIdx] += dx[k] * scalar;
                        compDy[targetIdx] += dy[k] * scalar;
                    }
                }
            }

            dataPos += varDataSize;
        }
    }

    internal static int ComputePhantomAdvanceDelta(ParsedFont font, ushort glyphId, float[] normalizedCoords)
    {
        if (normalizedCoords.Length == 0 ||
            !TryGetGlyphPointCount(font, glyphId, out int pointCount) ||
            !TryLocateGlyphVarData(font, glyphId, normalizedCoords.Length, out ReadOnlySpan<byte> gvar, out ReadOnlySpan<byte> glyphVar,
                out ushort axisCount, out ushort sharedTupleCount, out uint sharedTuplesOff))
        {
            return 0;
        }

        ushort tupleCountRaw = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(0, 2));
        int tupleCount = tupleCountRaw & 0x0FFF;
        bool hasSharedPts = (tupleCountRaw & 0x8000) != 0;
        ushort serialOff = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(2, 2));
        if (tupleCount == 0 || serialOff > glyphVar.Length)
        {
            return 0;
        }

        int totalPts = pointCount + 4;
        int phantomOriginIdx = pointCount;
        int phantomAdvanceIdx = pointCount + 1;
        int hdrPos = 4;
        int dataPos = serialOff;
        int[]? sharedPts = hasSharedPts && dataPos < glyphVar.Length
            ? ReadPackedPointNumbers(glyphVar, ref dataPos, totalPts)
            : null;

        Span<float> peak = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        Span<float> start = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        Span<float> end = axisCount <= 16 ? stackalloc float[axisCount] : new float[axisCount];
        double originDx = 0.0;
        double advDx = 0.0;

        for (int t = 0; t < tupleCount && hdrPos + 4 <= glyphVar.Length; t++)
        {
            ushort varDataSize = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(hdrPos, 2));
            ushort tupleIdx = BinaryPrimitives.ReadUInt16BigEndian(glyphVar.Slice(hdrPos + 2, 2));
            hdrPos += 4;

            ReadTupleHeader(gvar, glyphVar, ref hdrPos, tupleIdx, axisCount, sharedTupleCount, sharedTuplesOff, peak, start, end);
            float scalar = ComputeTupleScalar(normalizedCoords, peak, start, end, axisCount);
            if (dataPos + varDataSize > glyphVar.Length)
            {
                break;
            }

            if (scalar > 1e-4f)
            {
                int pPos = dataPos;
                int[]? pts = (tupleIdx & 0x2000) != 0
                    ? ReadPackedPointNumbers(glyphVar, ref pPos, totalPts)
                    : (hasSharedPts ? sharedPts : null);
                int ptCount = pts is null ? totalPts : pts.Length;
                short[] dx = ReadPackedDeltas(glyphVar, ref pPos, ptCount);
                _ = ReadPackedDeltas(glyphVar, ref pPos, ptCount);
                for (int k = 0; k < ptCount; k++)
                {
                    int targetIdx = pts is null ? k : pts[k];
                    if (targetIdx == phantomOriginIdx)
                    {
                        originDx += dx[k] * scalar;
                    }
                    else if (targetIdx == phantomAdvanceIdx)
                    {
                        advDx += dx[k] * scalar;
                    }
                }
            }

            dataPos += varDataSize;
        }

        return (int)Math.Round(advDx - originDx);
    }

    private static bool TryGetGlyphPointCount(ParsedFont font, ushort glyphId, out int pointCount)
    {
        pointCount = 0;
        if (glyphId >= font.NumGlyphs || glyphId + 1 >= font.LocaOffsets.Length ||
            !font.TryGetTableSpan("glyf", out ReadOnlySpan<byte> glyf))
        {
            return false;
        }

        int start = font.LocaOffsets[glyphId];
        int end = font.LocaOffsets[glyphId + 1];
        if (end <= start)
        {
            pointCount = 0;
            return true;
        }

        if (end - start < 10 || end > glyf.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> g = glyf.Slice(start, end - start);
        short contourCount = BinaryPrimitives.ReadInt16BigEndian(g.Slice(0, 2));
        if (contourCount > 0)
        {
            if (g.Length < 10 + (contourCount * 2))
            {
                return false;
            }
            pointCount = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + ((contourCount - 1) * 2), 2)) + 1;
            return true;
        }

        if (contourCount < 0)
        {
            ReadOnlySpan<byte> comp = g[10..];
            int pos = 0;
            int count = 0;
            bool more = true;
            while (more && pos + 4 <= comp.Length)
            {
                ushort flags = BinaryPrimitives.ReadUInt16BigEndian(comp.Slice(pos, 2));
                pos += 4;
                pos += (flags & 0x0001) != 0 ? 4 : 2;
                if ((flags & 0x0008) != 0) pos += 2;
                else if ((flags & 0x0040) != 0) pos += 4;
                else if ((flags & 0x0080) != 0) pos += 8;
                count++;
                more = (flags & 0x0020) != 0;
            }

            pointCount = count;
            return true;
        }

        return true;
    }

    private static bool TryLocateGlyphVarData(
        ParsedFont font,
        ushort glyphId,
        int normalizedLength,
        out ReadOnlySpan<byte> gvar,
        out ReadOnlySpan<byte> glyphVar,
        out ushort axisCount,
        out ushort sharedTupleCount,
        out uint sharedTuplesOff)
    {
        glyphVar = default;
        axisCount = 0;
        sharedTupleCount = 0;
        sharedTuplesOff = 0;
        if (!font.TryGetTableSpan("gvar", out gvar) || gvar.Length < 20)
        {
            return false;
        }

        axisCount = BinaryPrimitives.ReadUInt16BigEndian(gvar.Slice(4, 2));
        sharedTupleCount = BinaryPrimitives.ReadUInt16BigEndian(gvar.Slice(6, 2));
        sharedTuplesOff = BinaryPrimitives.ReadUInt32BigEndian(gvar.Slice(8, 4));
        ushort glyphCount = BinaryPrimitives.ReadUInt16BigEndian(gvar.Slice(12, 2));
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(gvar.Slice(14, 2));
        uint dataArrOff = BinaryPrimitives.ReadUInt32BigEndian(gvar.Slice(16, 4));
        if (glyphId >= glyphCount || axisCount != normalizedLength)
        {
            return false;
        }

        bool longOff = (flags & 1) != 0;
        int offTablePos = 20;
        uint gStart, gEnd;
        if (longOff)
        {
            if (offTablePos + ((glyphId + 2) * 4) > gvar.Length) return false;
            gStart = BinaryPrimitives.ReadUInt32BigEndian(gvar.Slice(offTablePos + (glyphId * 4), 4));
            gEnd = BinaryPrimitives.ReadUInt32BigEndian(gvar.Slice(offTablePos + ((glyphId + 1) * 4), 4));
        }
        else
        {
            if (offTablePos + ((glyphId + 2) * 2) > gvar.Length) return false;
            gStart = BinaryPrimitives.ReadUInt16BigEndian(gvar.Slice(offTablePos + (glyphId * 2), 2)) * 2u;
            gEnd = BinaryPrimitives.ReadUInt16BigEndian(gvar.Slice(offTablePos + ((glyphId + 1) * 2), 2)) * 2u;
        }

        if (gEnd <= gStart || (long)dataArrOff + gEnd > gvar.Length)
        {
            return false;
        }

        glyphVar = gvar.Slice((int)(dataArrOff + gStart), (int)(gEnd - gStart));
        return glyphVar.Length >= 4;
    }

    private static void ReadTupleHeader(
        ReadOnlySpan<byte> gvar,
        ReadOnlySpan<byte> glyphVar,
        ref int hdrPos,
        ushort tupleIdx,
        ushort axisCount,
        ushort sharedTupleCount,
        uint sharedTuplesOff,
        Span<float> peak,
        Span<float> start,
        Span<float> end)
    {
        if ((tupleIdx & 0x8000) != 0)
        {
            for (int a = 0; a < axisCount && hdrPos + 2 <= glyphVar.Length; a++)
            {
                peak[a] = BinaryPrimitives.ReadInt16BigEndian(glyphVar.Slice(hdrPos, 2)) / 16384f;
                hdrPos += 2;
            }
        }
        else
        {
            int stIdx = tupleIdx & 0x0FFF;
            if (stIdx < sharedTupleCount && (long)sharedTuplesOff + ((stIdx + 1L) * axisCount * 2L) <= gvar.Length)
            {
                for (int a = 0; a < axisCount; a++)
                {
                    long soLong = (long)sharedTuplesOff + ((((long)stIdx * axisCount) + a) * 2L);
                    peak[a] = BinaryPrimitives.ReadInt16BigEndian(gvar.Slice((int)soLong, 2)) / 16384f;
                }
            }
            else
            {
                peak.Clear();
            }
        }

        if ((tupleIdx & 0x4000) != 0)
        {
            for (int a = 0; a < axisCount && hdrPos + 2 <= glyphVar.Length; a++)
            {
                start[a] = BinaryPrimitives.ReadInt16BigEndian(glyphVar.Slice(hdrPos, 2)) / 16384f;
                hdrPos += 2;
            }
            for (int a = 0; a < axisCount && hdrPos + 2 <= glyphVar.Length; a++)
            {
                end[a] = BinaryPrimitives.ReadInt16BigEndian(glyphVar.Slice(hdrPos, 2)) / 16384f;
                hdrPos += 2;
            }
        }
        else
        {
            for (int a = 0; a < axisCount; a++)
            {
                start[a] = MathF.Min(0f, peak[a]);
                end[a] = MathF.Max(0f, peak[a]);
            }
        }
    }

    private static float ComputeTupleScalar(
        float[] normalizedCoords,
        ReadOnlySpan<float> peak,
        ReadOnlySpan<float> start,
        ReadOnlySpan<float> end,
        int axisCount)
    {
        float scalar = 1f;
        for (int a = 0; a < axisCount; a++)
        {
            float axisScalar = EvaluateAxisTentScalar(normalizedCoords[a], start[a], peak[a], end[a]);
            if (axisScalar <= 0f)
            {
                return 0f;
            }
            scalar *= axisScalar;
        }
        return scalar;
    }

    private static void InterpolateUnreferencedPoints(
        short[] origCoords,
        float[] deltas,
        bool[] touched,
        ReadOnlySpan<ushort> contourEndPts)
    {
        int cStart = 0;
        for (int c = 0; c < contourEndPts.Length; c++)
        {
            int cEnd = contourEndPts[c];
            if (cEnd < cStart || cEnd >= origCoords.Length)
            {
                cStart = cEnd + 1;
                continue;
            }

            int contourLen = cEnd - cStart + 1;
            int firstTouched = -1;
            int touchedCount = 0;
            for (int p = cStart; p <= cEnd; p++)
            {
                if (touched[p])
                {
                    if (firstTouched < 0) firstTouched = p;
                    touchedCount++;
                }
            }

            if (touchedCount == 0 || touchedCount == contourLen)
            {
                cStart = cEnd + 1;
                continue;
            }

            if (touchedCount == 1)
            {
                float d = deltas[firstTouched];
                for (int p = cStart; p <= cEnd; p++)
                {
                    if (!touched[p]) deltas[p] = d;
                }
                cStart = cEnd + 1;
                continue;
            }

            int prevTouched = firstTouched;
            int offset = (firstTouched - cStart + 1) % contourLen;
            for (int step = 0; step < contourLen; step++)
            {
                int cur = cStart + ((offset + step) % contourLen);
                if (!touched[cur])
                {
                    continue;
                }

                InterpolateIupSpan(origCoords, deltas, cStart, contourLen, prevTouched, cur);
                prevTouched = cur;
            }

            cStart = cEnd + 1;
        }
    }

    private static void InterpolateIupSpan(
        short[] origCoords,
        float[] deltas,
        int cStart,
        int contourLen,
        int pA,
        int pB)
    {
        short cA = origCoords[pA];
        short cB = origCoords[pB];
        float dA = deltas[pA];
        float dB = deltas[pB];

        int idx = cStart + ((pA - cStart + 1) % contourLen);
        while (idx != pB)
        {
            short cP = origCoords[idx];
            if (cA == cB)
            {
                deltas[idx] = MathF.Abs(dA - dB) < 1e-4f ? dA : 0f;
            }
            else if (cA < cB)
            {
                if (cP <= cA) deltas[idx] = dA;
                else if (cP >= cB) deltas[idx] = dB;
                else deltas[idx] = dA + ((dB - dA) * ((cP - cA) / (float)(cB - cA)));
            }
            else
            {
                if (cP >= cA) deltas[idx] = dA;
                else if (cP <= cB) deltas[idx] = dB;
                else deltas[idx] = dB + ((dA - dB) * ((cP - cB) / (float)(cA - cB)));
            }

            idx = cStart + ((idx - cStart + 1) % contourLen);
        }
    }

    private static void ApplyAvarMapping(ReadOnlySpan<byte> avar, float[] coords)
    {
        ushort axisCount = BinaryPrimitives.ReadUInt16BigEndian(avar.Slice(6, 2));
        int pos = 8;
        for (int a = 0; a < axisCount && a < coords.Length && pos + 2 <= avar.Length; a++)
        {
            ushort pairCount = BinaryPrimitives.ReadUInt16BigEndian(avar.Slice(pos, 2));
            pos += 2;
            if (pos + (pairCount * 4) > avar.Length) break;
            float x = coords[a];
            for (int i = 0; i + 1 < pairCount; i++)
            {
                float f0 = BinaryPrimitives.ReadInt16BigEndian(avar.Slice(pos + (i * 4), 2)) / 16384f;
                float t0 = BinaryPrimitives.ReadInt16BigEndian(avar.Slice(pos + (i * 4) + 2, 2)) / 16384f;
                float f1 = BinaryPrimitives.ReadInt16BigEndian(avar.Slice(pos + ((i + 1) * 4), 2)) / 16384f;
                float t1 = BinaryPrimitives.ReadInt16BigEndian(avar.Slice(pos + ((i + 1) * 4) + 2, 2)) / 16384f;
                if (x >= f0 && x <= f1 && f1 > f0)
                {
                    coords[a] = t0 + ((t1 - t0) * ((x - f0) / (f1 - f0)));
                    break;
                }
            }
            pos += pairCount * 4;
        }
    }

    private static int[]? ReadPackedPointNumbers(ReadOnlySpan<byte> data, ref int pos, int maxPoints)
    {
        if (pos >= data.Length) return null;
        int count = data[pos++];
        if (count == 0) return null; // all points
        if ((count & 0x80) != 0 && pos < data.Length) count = ((count & 0x7F) << 8) | data[pos++];
        count = Math.Min(count, maxPoints);

        var pts = new List<int>(count);
        int cur = 0;
        while (pts.Count < count && pos < data.Length)
        {
            byte ctrl = data[pos++];
            bool words = (ctrl & 0x80) != 0;
            int run = (ctrl & 0x7F) + 1;
            for (int r = 0; r < run && pts.Count < count; r++)
            {
                if (words && pos + 2 <= data.Length) { cur += BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2)); pos += 2; }
                else if (!words && pos < data.Length) { cur += data[pos++]; }
                pts.Add(cur);
            }
        }
        return [.. pts];
    }

    private static short[] ReadPackedDeltas(ReadOnlySpan<byte> data, ref int pos, int count)
    {
        short[] deltas = new short[count];
        int idx = 0;
        while (idx < count && pos < data.Length)
        {
            byte ctrl = data[pos++];
            int run = (ctrl & 0x3F) + 1;
            if ((ctrl & 0x80) != 0)
            {
                idx += run; // zero run
            }
            else if ((ctrl & 0x40) != 0)
            {
                for (int r = 0; r < run && idx < count && pos + 2 <= data.Length; r++)
                {
                    deltas[idx++] = BinaryPrimitives.ReadInt16BigEndian(data.Slice(pos, 2));
                    pos += 2;
                }
            }
            else
            {
                for (int r = 0; r < run && idx < count && pos < data.Length; r++)
                {
                    deltas[idx++] = unchecked((sbyte)data[pos++]);
                }
            }
        }
        return deltas;
    }

    private static float ReadFixed(ReadOnlySpan<byte> bytes) =>
        BinaryPrimitives.ReadInt32BigEndian(bytes) / 65536f;
}

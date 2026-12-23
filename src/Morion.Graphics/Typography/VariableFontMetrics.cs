using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Morion.Graphics.Typography;

/// <summary>
/// OpenType Variable Font 軸資訊快取與 <c>HVAR</c> / <c>gvar</c> 動態字寬變異計算器（支援 <c>fvar</c>/<c>avar</c>/<c>HVAR</c>）。
/// </summary>
internal static class VariableFontMetrics
{
    private readonly record struct RegionAxis(float Start, float Peak, float End);

    private sealed class ItemVariationSubtable
    {
        public required int ItemCount { get; init; }
        public required int WordCount { get; init; }
        public required bool LongWords { get; init; }
        public required ushort[] RegionIndexes { get; init; }
        public required int RowStrideBytes { get; init; }
        public required int DeltaDataOffset { get; init; }
    }

    private sealed class DeltaSetIndexMapData
    {
        public required int Format { get; init; }
        public required int InnerBits { get; init; }
        public required int EntrySize { get; init; }
        public required int MapCount { get; init; }
        public required int DataOffset { get; init; }
    }

    private sealed class ParsedHvar
    {
        public required int AxisCount { get; init; }
        public required RegionAxis[] Regions { get; init; } // [regionIndex * AxisCount + axis]
        public required int RegionCount { get; init; }
        public required ItemVariationSubtable?[] Subtables { get; init; }
        public required DeltaSetIndexMapData? AdvanceMap { get; init; }
    }

    private sealed class CachedVarInfo
    {
        public bool HasWeightAxis;
        public int WeightAxisIndex = -1;
        public float WeightMin = 400f;
        public float WeightDefault = 400f;
        public float WeightMax = 400f;
        public int AxisCount;
        public ParsedHvar? Hvar;
        public readonly ConcurrentDictionary<int, float[]?> WeightCoordsCache = new();
    }

    private static readonly ConditionalWeakTable<ParsedFont, CachedVarInfo> InfoCache = new();

    internal static bool HasVariableWeightAxis(ParsedFont font)
    {
        ArgumentNullException.ThrowIfNull(font);
        return font.HasVariableFontTables && GetOrCreateInfo(font).HasWeightAxis;
    }

    internal static bool CanSatisfyWeight(ParsedFont font, int requestedWeight)
    {
        if (!font.HasVariableFontTables)
        {
            return false;
        }

        CachedVarInfo info = GetOrCreateInfo(font);
        if (!info.HasWeightAxis)
        {
            return false;
        }

        int clamped = Math.Clamp(requestedWeight, 100, 950);
        if (clamped >= 600)
        {
            return info.WeightMax >= 599.5f;
        }

        return clamped >= info.WeightMin - 0.5f && clamped <= info.WeightMax + 0.5f;
    }

    internal static int EstimateWeightFromNormalizedCoords(ParsedFont font, float[]? normalizedCoords)
    {
        if (normalizedCoords is not { Length: > 0 } || !font.HasVariableFontTables) return 400;
        CachedVarInfo info = GetOrCreateInfo(font);
        if (!info.HasWeightAxis || (uint)info.WeightAxisIndex >= (uint)normalizedCoords.Length)
            return 400;
        float n = Math.Clamp(normalizedCoords[info.WeightAxisIndex], -1f, 1f);
        float w = n >= 0f
            ? info.WeightDefault + (n * (info.WeightMax - info.WeightDefault))
            : info.WeightDefault + (n * (info.WeightDefault - info.WeightMin));
        return Math.Clamp((int)MathF.Round(w), 100, 950);
    }

    internal static float[]? ResolveWeightNormalizedCoords(ParsedFont font, int requestedWeight)
    {
        if (!font.HasVariableFontTables)
        {
            return null;
        }

        CachedVarInfo info = GetOrCreateInfo(font);
        if (!info.HasWeightAxis)
        {
            return null;
        }

        int clamped = Math.Clamp(requestedWeight, 100, 950);
        return info.WeightCoordsCache.GetOrAdd(clamped, static (w, state) =>
        {
            (ParsedFont f, CachedVarInfo ci) = state;
            float target = Math.Clamp((float)w, ci.WeightMin, ci.WeightMax);
            if (MathF.Abs(target - ci.WeightDefault) < 0.5f)
            {
                return null;
            }

            return VariableFontSupport.NormalizeCoordinates(f, [new FontVariationAxis("wght", target)]);
        }, (font, info));
    }

    internal static int GetAdvanceWidthDeltaDesignUnits(ParsedFont font, ushort glyphId, float[]? normalizedCoords)
    {
        if (normalizedCoords is not { Length: > 0 })
        {
            return 0;
        }

        CachedVarInfo info = GetOrCreateInfo(font);
        if (info.Hvar is { } hvar && font.TryGetTableSpan("HVAR", out ReadOnlySpan<byte> hvarSpan))
        {
            return EvaluateHvarAdvanceDelta(hvar, hvarSpan, glyphId, normalizedCoords);
        }

        return VariableFontSupport.ComputePhantomAdvanceDelta(font, glyphId, normalizedCoords);
    }

    private static CachedVarInfo GetOrCreateInfo(ParsedFont font)
        => InfoCache.GetValue(font, static f => BuildInfo(f));

    private static CachedVarInfo BuildInfo(ParsedFont font)
    {
        IReadOnlyList<VariableFontAxisInfo> axes = VariableFontSupport.GetAxes(font);
        var info = new CachedVarInfo { AxisCount = axes.Count };

        for (int i = 0; i < axes.Count; i++)
        {
            VariableFontAxisInfo ax = axes[i];
            if (string.Equals(ax.Tag, "wght", StringComparison.OrdinalIgnoreCase))
            {
                info.HasWeightAxis = ax.MaxValue > ax.MinValue + 0.5f;
                info.WeightAxisIndex = i;
                info.WeightMin = ax.MinValue;
                info.WeightDefault = ax.DefaultValue;
                info.WeightMax = ax.MaxValue;
                break;
            }
        }

        if (axes.Count > 0 && font.TryGetTableSpan("HVAR", out ReadOnlySpan<byte> hvarSpan))
        {
            info.Hvar = TryParseHvar(hvarSpan, axes.Count);
        }

        return info;
    }

    private static ParsedHvar? TryParseHvar(ReadOnlySpan<byte> hvar, int fvarAxisCount)
    {
        if (hvar.Length < 20)
        {
            return null;
        }

        ushort major = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(0, 2));
        if (major != 1)
        {
            return null;
        }

        uint ivsOff = BinaryPrimitives.ReadUInt32BigEndian(hvar.Slice(4, 4));
        uint advMapOff = BinaryPrimitives.ReadUInt32BigEndian(hvar.Slice(8, 4));
        if (ivsOff == 0 || (long)ivsOff + 8L > hvar.Length)
        {
            return null;
        }

        int ivsBase = (int)ivsOff;
        ushort ivsFormat = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(ivsBase, 2));
        if (ivsFormat != 1)
        {
            return null;
        }

        uint regListRelOff = BinaryPrimitives.ReadUInt32BigEndian(hvar.Slice(ivsBase + 2, 4));
        ushort ivdCount = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(ivsBase + 6, 2));
        if ((long)ivsBase + 8L + ((long)ivdCount * 4L) > hvar.Length)
        {
            return null;
        }

        long regListPosLong = (long)ivsBase + regListRelOff;
        if (regListRelOff == 0 || regListPosLong + 4L > hvar.Length)
        {
            return null;
        }
        int regListPos = (int)regListPosLong;

        ushort axisCount = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(regListPos, 2));
        ushort regionCount = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(regListPos + 2, 2));
        if (axisCount == 0 || axisCount != fvarAxisCount)
        {
            return null;
        }

        long expectedRegBytes = 4L + ((long)regionCount * axisCount * 6L);
        if (regListPos + expectedRegBytes > hvar.Length)
        {
            return null;
        }

        var regions = new RegionAxis[regionCount * axisCount];
        int rp = regListPos + 4;
        for (int i = 0; i < regions.Length; i++)
        {
            float start = BinaryPrimitives.ReadInt16BigEndian(hvar.Slice(rp, 2)) / 16384f;
            float peak = BinaryPrimitives.ReadInt16BigEndian(hvar.Slice(rp + 2, 2)) / 16384f;
            float end = BinaryPrimitives.ReadInt16BigEndian(hvar.Slice(rp + 4, 2)) / 16384f;
            regions[i] = new RegionAxis(start, peak, end);
            rp += 6;
        }

        var subtables = new ItemVariationSubtable?[ivdCount];
        for (int i = 0; i < ivdCount; i++)
        {
            uint subRelOff = BinaryPrimitives.ReadUInt32BigEndian(hvar.Slice(ivsBase + 8 + (i * 4), 4));
            if (subRelOff == 0)
            {
                continue;
            }

            long subPosLong = (long)ivsBase + subRelOff;
            if (subPosLong + 6L > hvar.Length)
            {
                continue;
            }
            int subPos = (int)subPosLong;

            ushort itemCount = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(subPos, 2));
            ushort wordDeltaRaw = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(subPos + 2, 2));
            ushort regionIdxCount = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(subPos + 4, 2));
            bool longWords = (wordDeltaRaw & 0x8000) != 0;
            int wordCount = wordDeltaRaw & 0x7FFF;
            if (wordCount > regionIdxCount || subPos + 6 + (regionIdxCount * 2) > hvar.Length)
            {
                continue;
            }

            var regionIndexes = new ushort[regionIdxCount];
            for (int r = 0; r < regionIdxCount; r++)
            {
                regionIndexes[r] = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(subPos + 6 + (r * 2), 2));
            }

            int shortCount = regionIdxCount - wordCount;
            int rowStride = longWords
                ? (wordCount * 4) + (shortCount * 2)
                : (wordCount * 2) + shortCount;
            int dataOff = subPos + 6 + (regionIdxCount * 2);
            if ((long)dataOff + ((long)itemCount * rowStride) > hvar.Length)
            {
                continue;
            }

            subtables[i] = new ItemVariationSubtable
            {
                ItemCount = itemCount,
                WordCount = wordCount,
                LongWords = longWords,
                RegionIndexes = regionIndexes,
                RowStrideBytes = rowStride,
                DeltaDataOffset = dataOff
            };
        }

        DeltaSetIndexMapData? advMap = advMapOff > 0 && advMapOff < (uint)hvar.Length
            ? TryParseDeltaSetIndexMap(hvar, (int)advMapOff)
            : null;
        return new ParsedHvar
        {
            AxisCount = axisCount,
            Regions = regions,
            RegionCount = regionCount,
            Subtables = subtables,
            AdvanceMap = advMap
        };
    }

    private static DeltaSetIndexMapData? TryParseDeltaSetIndexMap(ReadOnlySpan<byte> hvar, int offset)
    {
        if (offset < 0 || offset + 4 > hvar.Length)
        {
            return null;
        }

        byte format = hvar[offset];
        byte entryFormat = hvar[offset + 1];
        int innerBits = (entryFormat & 0x0F) + 1;
        int entrySize = ((entryFormat & 0x30) >> 4) + 1;
        int mapCount;
        int dataOff;
        if (format == 0)
        {
            mapCount = BinaryPrimitives.ReadUInt16BigEndian(hvar.Slice(offset + 2, 2));
            dataOff = offset + 4;
        }
        else if (format == 1)
        {
            if (offset + 6 > hvar.Length)
            {
                return null;
            }
            mapCount = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(hvar.Slice(offset + 2, 4)));
            dataOff = offset + 6;
        }
        else
        {
            return null;
        }

        if (mapCount <= 0 || (long)dataOff + ((long)mapCount * entrySize) > hvar.Length)
        {
            return null;
        }

        return new DeltaSetIndexMapData
        {
            Format = format,
            InnerBits = innerBits,
            EntrySize = entrySize,
            MapCount = mapCount,
            DataOffset = dataOff
        };
    }

    private static int EvaluateHvarAdvanceDelta(
        ParsedHvar hvar,
        ReadOnlySpan<byte> hvarSpan,
        ushort glyphId,
        float[] normalizedCoords)
    {
        if (normalizedCoords.Length != hvar.AxisCount)
        {
            return 0;
        }

        int outer = 0;
        int inner = glyphId;
        if (hvar.AdvanceMap is { } map)
        {
            int clampedIdx = Math.Min((int)glyphId, map.MapCount - 1);
            int entryPos = map.DataOffset + (clampedIdx * map.EntrySize);
            uint entry = 0;
            for (int b = 0; b < map.EntrySize; b++)
            {
                entry = (entry << 8) | hvarSpan[entryPos + b];
            }

            outer = (int)(entry >> map.InnerBits);
            inner = (int)(entry & ((1u << map.InnerBits) - 1u));
        }

        if ((uint)outer >= (uint)hvar.Subtables.Length)
        {
            return 0;
        }

        ItemVariationSubtable? sub = hvar.Subtables[outer];
        if (sub is null || (uint)inner >= (uint)sub.ItemCount)
        {
            return 0;
        }

        int rowPos = sub.DeltaDataOffset + (inner * sub.RowStrideBytes);
        if (rowPos + sub.RowStrideBytes > hvarSpan.Length)
        {
            return 0;
        }

        double totalDelta = 0.0;
        int p = rowPos;
        for (int r = 0; r < sub.RegionIndexes.Length; r++)
        {
            int delta;
            if (sub.LongWords)
            {
                if (r < sub.WordCount)
                {
                    delta = BinaryPrimitives.ReadInt32BigEndian(hvarSpan.Slice(p, 4));
                    p += 4;
                }
                else
                {
                    delta = BinaryPrimitives.ReadInt16BigEndian(hvarSpan.Slice(p, 2));
                    p += 2;
                }
            }
            else
            {
                if (r < sub.WordCount)
                {
                    delta = BinaryPrimitives.ReadInt16BigEndian(hvarSpan.Slice(p, 2));
                    p += 2;
                }
                else
                {
                    delta = unchecked((sbyte)hvarSpan[p++]);
                }
            }

            if (delta == 0)
            {
                continue;
            }

            ushort regionIdx = sub.RegionIndexes[r];
            if (regionIdx >= hvar.RegionCount)
            {
                continue;
            }

            float scalar = EvaluateRegionScalar(hvar, regionIdx, normalizedCoords);
            if (scalar > 0f)
            {
                totalDelta += delta * scalar;
            }
        }

        return (int)Math.Round(totalDelta);
    }

    private static float EvaluateRegionScalar(ParsedHvar hvar, int regionIdx, float[] normalizedCoords)
    {
        float scalar = 1f;
        int baseIdx = regionIdx * hvar.AxisCount;
        for (int a = 0; a < hvar.AxisCount; a++)
        {
            RegionAxis reg = hvar.Regions[baseIdx + a];
            float axisScalar = VariableFontSupport.EvaluateAxisTentScalar(normalizedCoords[a], reg.Start, reg.Peak, reg.End);
            if (axisScalar <= 0f)
            {
                return 0f;
            }

            scalar *= axisScalar;
        }

        return scalar;
    }
}

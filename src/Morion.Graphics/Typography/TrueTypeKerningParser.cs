using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Morion.Graphics.Typography;

/// <summary>
/// Pure-managed TrueType <c>kern</c> (Format 0) and OpenType <c>GPOS</c> PairPos (LookupType 2, Format 1 &amp; Format 2)
/// kerning pair extractor yielding horizontal advance adjustments in FUnits.
/// </summary>
public static class TrueTypeKerningParser
{
    public static Dictionary<uint, short> ParseKerningPairs(
        ReadOnlySpan<byte> fontData,
        IReadOnlyDictionary<string, TrueTypeTableRecord> tables)
    {
        var pairs = new Dictionary<uint, short>();

        if (tables.TryGetValue("kern", out TrueTypeTableRecord kernRec) &&
            (long)kernRec.Offset + kernRec.Length <= fontData.Length &&
            kernRec.Length >= 4)
        {
            ParseKernTable(fontData.Slice((int)kernRec.Offset, (int)kernRec.Length), pairs);
        }

        if (tables.TryGetValue("GPOS", out TrueTypeTableRecord gposRec) &&
            (long)gposRec.Offset + gposRec.Length <= fontData.Length &&
            gposRec.Length >= 10)
        {
            ParseGposPairPos(fontData.Slice((int)gposRec.Offset, (int)gposRec.Length), pairs);
        }

        return pairs;
    }

    public static uint MakePairKey(ushort leftGid, ushort rightGid) => ((uint)leftGid << 16) | rightGid;

    private static void ParseKernTable(ReadOnlySpan<byte> kern, Dictionary<uint, short> pairs)
    {
        ushort version = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(0, 2));
        if (version == 0)
        {
            // OpenType Microsoft version 0 kern header (uint16 version, uint16 nTables)
            ushort nTables = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(2, 2));
            int pos = 4;
            for (int t = 0; t < nTables && pos + 6 <= kern.Length; t++)
            {
                ushort length = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(pos + 2, 2));
                ushort coverage = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(pos + 4, 2));
                bool horizontal = (coverage & 0x0001) != 0;
                bool crossStream = (coverage & 0x0004) != 0;
                int format = coverage >> 8;
                int subEnd = Math.Min(kern.Length, pos + Math.Max(6, (int)length));
                if (horizontal && !crossStream && format == 0 && pos + 14 <= subEnd)
                {
                    ReadKernFormat0(kern.Slice(pos + 6, subEnd - (pos + 6)), pairs);
                }
                pos = subEnd;
            }
        }
        else if (version == 1 && kern.Length >= 8)
        {
            // Apple AAT version 1.0 kern header (fixed32 version, uint32 nTables)
            uint nTables = BinaryPrimitives.ReadUInt32BigEndian(kern.Slice(4, 4));
            int pos = 8;
            for (uint t = 0; t < nTables && pos + 8 <= kern.Length; t++)
            {
                uint length = BinaryPrimitives.ReadUInt32BigEndian(kern.Slice(pos, 4));
                ushort coverage = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(pos + 4, 2));
                int format = coverage & 0xFF;
                bool vertical = (coverage & 0x8000) != 0;
                bool crossStream = (coverage & 0x4000) != 0;
                long subEndLong = (long)pos + Math.Max(8u, length);
                int subEnd = subEndLong > kern.Length ? kern.Length : (int)subEndLong;
                if (subEnd <= pos) break;
                if (!vertical && !crossStream && format == 0 && pos + 16 <= subEnd)
                {
                    ReadKernFormat0(kern.Slice(pos + 8, subEnd - (pos + 8)), pairs);
                }
                pos = subEnd;
            }
        }
    }

    private static void ReadKernFormat0(ReadOnlySpan<byte> sub, Dictionary<uint, short> pairs)
    {
        if (sub.Length < 8) return;
        ushort nPairs = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        int maxPairs = Math.Min(nPairs, (sub.Length - 8) / 6);
        for (int i = 0; i < maxPairs; i++)
        {
            int off = 8 + i * 6;
            ushort left = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(off, 2));
            ushort right = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(off + 2, 2));
            short val = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(off + 4, 2));
            if (val != 0)
                pairs[MakePairKey(left, right)] = val;
        }
    }

    private static void ParseGposPairPos(ReadOnlySpan<byte> gpos, Dictionary<uint, short> pairs)
    {
        // GPOS header: majorVersion(2), minorVersion(2), scriptListOff(2), featureListOff(2), lookupListOff(2)
        ushort lookupListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(8, 2));
        if (lookupListOff + 2 > gpos.Length) return;

        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupListOff, 2));
        int maxLookups = Math.Min((int)lookupCount, (gpos.Length - lookupListOff - 2) / 2);
        for (int i = 0; i < maxLookups; i++)
        {
            ushort relLookupOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupListOff + 2 + i * 2, 2));
            int lookupOff = lookupListOff + relLookupOff;
            if (lookupOff + 6 > gpos.Length) continue;

            ushort lookupType = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOff, 2));
            if (lookupType is not (2 or 9)) continue; // LookupType 2 = Pair Adjustment, 9 = ExtensionPos

            ushort subTableCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOff + 4, 2));
            int maxSubs = Math.Min((int)subTableCount, (gpos.Length - lookupOff - 6) / 2);
            for (int s = 0; s < maxSubs; s++)
            {
                ushort relSub = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(lookupOff + 6 + s * 2, 2));
                int subOff = lookupOff + relSub;
                if (subOff + 8 > gpos.Length) continue;

                if (lookupType == 9)
                {
                    ushort extFormat = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff, 2));
                    ushort extType = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 2, 2));
                    uint extRel = BinaryPrimitives.ReadUInt32BigEndian(gpos.Slice(subOff + 4, 4));
                    if (extFormat != 1 || extType != 2) continue;
                    long target = (long)subOff + extRel;
                    if (target < 0 || target + 8 > gpos.Length) continue;
                    subOff = (int)target;
                }

                ushort posFormat = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff, 2));
                if (posFormat == 1)
                    ReadGposPairPosFormat1(gpos, subOff, pairs);
                else if (posFormat == 2)
                    ReadGposPairPosFormat2(gpos, subOff, pairs);
            }
        }
    }

    private static void ReadGposPairPosFormat1(ReadOnlySpan<byte> gpos, int subOff, Dictionary<uint, short> pairs)
    {
        if (subOff + 10 > gpos.Length) return;
        ushort coverageRel = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 2, 2));
        ushort vf1 = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 4, 2));
        ushort vf2 = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 6, 2));
        ushort pairSetCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 8, 2));

        int vr1Size = GetValueRecordByteSize(vf1);
        int vr2Size = GetValueRecordByteSize(vf2);
        int vr1XAdvOff = GetXAdvanceOffsetInValueRecord(vf1);
        if (vr1XAdvOff < 0) return;

        ushort[] covered = ReadCoverageGlyphs(gpos, subOff + coverageRel);
        int count = Math.Min(covered.Length, (int)pairSetCount);
        int recSize = 2 + vr1Size + vr2Size;

        for (int i = 0; i < count && subOff + 10 + i * 2 + 2 <= gpos.Length; i++)
        {
            ushort pairSetRel = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 10 + i * 2, 2));
            int psOff = subOff + pairSetRel;
            if (psOff + 2 > gpos.Length) continue;

            ushort pairValueCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(psOff, 2));
            ushort firstGid = covered[i];
            int cursor = psOff + 2;
            for (int p = 0; p < pairValueCount && cursor + recSize <= gpos.Length; p++, cursor += recSize)
            {
                ushort secondGid = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(cursor, 2));
                short xAdv = BinaryPrimitives.ReadInt16BigEndian(gpos.Slice(cursor + 2 + vr1XAdvOff, 2));
                if (xAdv != 0)
                    pairs[MakePairKey(firstGid, secondGid)] = xAdv;
            }
        }
    }

    private static void ReadGposPairPosFormat2(ReadOnlySpan<byte> gpos, int subOff, Dictionary<uint, short> pairs)
    {
        if (subOff + 16 > gpos.Length) return;
        ushort coverageRel = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 2, 2));
        ushort vf1 = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 4, 2));
        ushort vf2 = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 6, 2));
        ushort cd1Rel = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 8, 2));
        ushort cd2Rel = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 10, 2));
        ushort c1Count = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 12, 2));
        ushort c2Count = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(subOff + 14, 2));

        int vr1XAdvOff = GetXAdvanceOffsetInValueRecord(vf1);
        if (vr1XAdvOff < 0 || c1Count == 0 || c2Count == 0) return;

        int vr1Size = GetValueRecordByteSize(vf1);
        int vr2Size = GetValueRecordByteSize(vf2);
        int cellSize = vr1Size + vr2Size;
        int matrixBase = subOff + 16;
        if (matrixBase + (long)c1Count * c2Count * cellSize > gpos.Length) return;

        ushort[] covered = ReadCoverageGlyphs(gpos, subOff + coverageRel);
        if (covered.Length == 0) return;

        Dictionary<ushort, int> class1 = ReadClassDef(gpos, subOff + cd1Rel);
        var class2ExplicitZero = new List<ushort>();
        Dictionary<ushort, int> class2 = ReadClassDef(gpos, subOff + cd2Rel, class2ExplicitZero);
        Dictionary<ushort, List<ushort>> class2Glyphs = InvertClassDef(class2);

        List<ushort>? class2ZeroGlyphs = null;
        for (int c1 = 0; c1 < c1Count && class2ZeroGlyphs is null; c1++)
        {
            int cellOff = matrixBase + (c1 * c2Count) * cellSize;
            if (BinaryPrimitives.ReadInt16BigEndian(gpos.Slice(cellOff + vr1XAdvOff, 2)) != 0)
            {
                var zeroSet = new HashSet<ushort>(class2ExplicitZero);
                foreach (ushort g2 in covered)
                {
                    if (!class2.ContainsKey(g2)) zeroSet.Add(g2);
                }
                class2ZeroGlyphs = [.. zeroSet];
            }
        }

        foreach (ushort g1 in covered)
        {
            int c1 = class1.TryGetValue(g1, out int mapped1) ? mapped1 : 0;
            if ((uint)c1 >= c1Count) continue;

            for (int c2 = 0; c2 < c2Count; c2++)
            {
                List<ushort>? rightGlyphs = c2 == 0
                    ? class2ZeroGlyphs
                    : (class2Glyphs.TryGetValue((ushort)c2, out List<ushort>? mapped) ? mapped : null);
                if (rightGlyphs is null || rightGlyphs.Count == 0) continue;
                int cellOff = matrixBase + (c1 * c2Count + c2) * cellSize;
                short xAdv = BinaryPrimitives.ReadInt16BigEndian(gpos.Slice(cellOff + vr1XAdvOff, 2));
                if (xAdv == 0) continue;

                foreach (ushort g2 in rightGlyphs)
                {
                    // Guard against huge class expansion in very large CJK fonts
                    if (pairs.Count >= 65536) return;
                    pairs.TryAdd(MakePairKey(g1, g2), xAdv);
                }
            }
        }
    }

    private static ushort[] ReadCoverageGlyphs(ReadOnlySpan<byte> gpos, int covOff)
    {
        if (covOff < 0 || covOff + 4 > gpos.Length) return [];
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(covOff, 2));
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(covOff + 2, 2));
        if (format == 1)
        {
            int max = Math.Min((int)count, (gpos.Length - covOff - 4) / 2);
            var list = new ushort[max];
            for (int i = 0; i < max; i++)
                list[i] = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(covOff + 4 + i * 2, 2));
            return list;
        }
        if (format == 2)
        {
            var glyphs = new List<ushort>();
            int maxRanges = Math.Min((int)count, (gpos.Length - covOff - 4) / 6);
            for (int i = 0; i < maxRanges; i++)
            {
                int off = covOff + 4 + i * 6;
                ushort start = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(off, 2));
                ushort end = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(off + 2, 2));
                for (int g = start; g <= end && glyphs.Count < 65536; g++)
                    glyphs.Add((ushort)g);
            }
            return [.. glyphs];
        }
        return [];
    }

    private static Dictionary<ushort, int> ReadClassDef(ReadOnlySpan<byte> gpos, int cdOff, List<ushort>? explicitZeroGlyphs = null)
    {
        var map = new Dictionary<ushort, int>();
        if (cdOff < 0 || cdOff + 4 > gpos.Length) return map;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(cdOff, 2));
        if (format == 1 && cdOff + 6 <= gpos.Length)
        {
            ushort startGid = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(cdOff + 2, 2));
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(cdOff + 4, 2));
            int max = Math.Min((int)count, (gpos.Length - cdOff - 6) / 2);
            for (int i = 0; i < max; i++)
            {
                ushort gid = (ushort)(startGid + i);
                int cls = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(cdOff + 6 + i * 2, 2));
                if (cls > 0) map[gid] = cls;
                else if (explicitZeroGlyphs is not null && explicitZeroGlyphs.Count < 65536) explicitZeroGlyphs.Add(gid);
            }
        }
        else if (format == 2)
        {
            ushort rangeCount = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(cdOff + 2, 2));
            int max = Math.Min((int)rangeCount, (gpos.Length - cdOff - 4) / 6);
            for (int i = 0; i < max; i++)
            {
                int off = cdOff + 4 + i * 6;
                ushort start = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(off, 2));
                ushort end = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(off + 2, 2));
                ushort cls = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(off + 4, 2));
                if (cls > 0)
                {
                    for (int g = start; g <= end && map.Count < 65536; g++)
                        map[(ushort)g] = cls;
                }
                else if (explicitZeroGlyphs is not null)
                {
                    for (int g = start; g <= end && explicitZeroGlyphs.Count < 65536; g++)
                        explicitZeroGlyphs.Add((ushort)g);
                }
            }
        }
        return map;
    }

    private static Dictionary<ushort, List<ushort>> InvertClassDef(Dictionary<ushort, int> map)
    {
        var inv = new Dictionary<ushort, List<ushort>>();
        foreach (KeyValuePair<ushort, int> kvp in map)
        {
            ushort c = (ushort)kvp.Value;
            if (!inv.TryGetValue(c, out List<ushort>? list))
            {
                list = [];
                inv[c] = list;
            }
            list.Add(kvp.Key);
        }
        return inv;
    }

    private static int GetValueRecordByteSize(ushort valueFormat) =>
        int.PopCount(valueFormat & 0x00FF) * 2;

    private static int GetXAdvanceOffsetInValueRecord(ushort valueFormat)
    {
        if ((valueFormat & 0x0004) == 0) return -1;
        return int.PopCount(valueFormat & 0x0003) * 2;
    }
}

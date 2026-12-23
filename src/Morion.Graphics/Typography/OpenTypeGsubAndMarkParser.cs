using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Morion.Graphics.Typography;

/// <summary>
/// Pure-managed SFNT <c>GSUB</c> SingleSubst (LookupType 1 for <c>tnum</c>, <c>smcp</c>, <c>onum</c>, <c>zero</c>)
/// and <c>GPOS</c> Mark-to-Base attachment (LookupType 4 for <c>mark</c>) parser using <see cref="BinaryPrimitives"/>.
/// </summary>
public static class OpenTypeGsubAndMarkParser
{
    private static readonly HashSet<string> SupportedGsubTags = new(StringComparer.Ordinal)
    {
        "tnum", "smcp", "onum", "zero", "liga", "clig", "dlig", "rlig", "ccmp", "salt", "ss01",
        "abvs", "blws", "akhn", "half", "cjct", "rphf", "vert", "vrt2", "isol", "init", "medi", "fina"
    };

    public static OpenTypeFeatureTable Parse(
        ReadOnlySpan<byte> fontData,
        IReadOnlyDictionary<string, TrueTypeTableRecord> tables)
    {
        var gsubSingle = new Dictionary<string, Dictionary<ushort, ushort>>(StringComparer.OrdinalIgnoreCase);
        var gsubMultiple = new Dictionary<string, Dictionary<ushort, ushort[]>>(StringComparer.OrdinalIgnoreCase);
        var gsubAlternate = new Dictionary<string, Dictionary<ushort, ushort[]>>(StringComparer.OrdinalIgnoreCase);
        var gsubLigatures = new Dictionary<string, Dictionary<ushort, List<LigatureSubstitutionRule>>>(StringComparer.OrdinalIgnoreCase);
        var pairKern = new Dictionary<uint, short>();
        var markOffsets = new Dictionary<uint, (short Dx, short Dy)>();
        var mkmkOffsets = new Dictionary<uint, (short Dx, short Dy)>();

        OpenTypeGdefTable gdefTable = tables.TryGetValue("GDEF", out TrueTypeTableRecord gdefRec) &&
            (long)gdefRec.Offset + gdefRec.Length <= fontData.Length &&
            gdefRec.Length >= 12
            ? OpenTypeContextualParser.ParseGdef(fontData.Slice((int)gdefRec.Offset, (int)gdefRec.Length))
            : OpenTypeGdefTable.Empty;

        GsubLookup[] fullGsubLookups = [];
        Dictionary<string, ushort[]> fullGsubFeatures = new(StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, ushort[]>> fullGsubScriptFeatures = new(StringComparer.Ordinal);
        if (tables.TryGetValue("GSUB", out TrueTypeTableRecord gsubRec) &&
            (long)gsubRec.Offset + gsubRec.Length <= fontData.Length &&
            gsubRec.Length >= 10)
        {
            ReadOnlySpan<byte> gsubSpan = fontData.Slice((int)gsubRec.Offset, (int)gsubRec.Length);
            ParseGsubTable(gsubSpan, gsubSingle, gsubMultiple, gsubAlternate, gsubLigatures);
            (fullGsubLookups, fullGsubFeatures, fullGsubScriptFeatures) = OpenTypeContextualParser.ParseFullGsubWithScripts(gsubSpan);
        }

        GposLookup[] fullGposLookups = [];
        Dictionary<string, ushort[]> fullGposFeatures = new(StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, ushort[]>> fullGposScriptFeatures = new(StringComparer.Ordinal);
        if (tables.TryGetValue("GPOS", out TrueTypeTableRecord gposRec) &&
            (long)gposRec.Offset + gposRec.Length <= fontData.Length &&
            gposRec.Length >= 10)
        {
            ReadOnlySpan<byte> gposSpan = fontData.Slice((int)gposRec.Offset, (int)gposRec.Length);
            ParseGposTable(gposSpan, pairKern, markOffsets, mkmkOffsets);
            (fullGposLookups, fullGposFeatures, fullGposScriptFeatures) = OpenTypeContextualParser.ParseFullGposWithScripts(gposSpan);
        }

        return gsubSingle.Count == 0 && gsubMultiple.Count == 0 && gsubAlternate.Count == 0 &&
               gsubLigatures.Count == 0 && pairKern.Count == 0 && markOffsets.Count == 0 &&
               mkmkOffsets.Count == 0 && fullGsubLookups.Length == 0 && fullGposLookups.Length == 0
            ? OpenTypeFeatureTable.Empty
            : new OpenTypeFeatureTable(
                gsubSingle, markOffsets, gsubMultiple, gsubAlternate, gsubLigatures, pairKern, mkmkOffsets,
                gdefTable, fullGsubLookups, fullGsubFeatures, fullGposLookups, fullGposFeatures,
                fullGsubScriptFeatures, fullGposScriptFeatures);
    }

    private static void ParseGsubTable(
        ReadOnlySpan<byte> gsub,
        Dictionary<string, Dictionary<ushort, ushort>> singleOut,
        Dictionary<string, Dictionary<ushort, ushort[]>> multipleOut,
        Dictionary<string, Dictionary<ushort, ushort[]>> alternateOut,
        Dictionary<string, Dictionary<ushort, List<LigatureSubstitutionRule>>> ligatureOut)
    {
        if (gsub.Length < 10) return;
        ushort scriptListOff = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(4, 2));
        ushort featureListOff = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(6, 2));
        ushort lookupListOff = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(8, 2));
        if (featureListOff + 2 > gsub.Length || lookupListOff + 2 > gsub.Length) return;

        HashSet<ushort>? allowedFeatures = OpenTypeContextualParser.CollectDefaultLangSysFeatureIndices(gsub, scriptListOff);
        ReadOnlySpan<byte> featList = gsub[featureListOff..];
        ReadOnlySpan<byte> lookupList = gsub[lookupListOff..];
        ushort featCount = BinaryPrimitives.ReadUInt16BigEndian(featList.Slice(0, 2));
        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(0, 2));

        for (int f = 0; f < featCount && 2 + (f + 1) * 6 <= featList.Length; f++)
        {
            if (allowedFeatures is { Count: > 0 } && !allowedFeatures.Contains((ushort)f)) continue;
            int recOff = 2 + f * 6;
            string tag = Encoding.ASCII.GetString(featList.Slice(recOff, 4));
            if (!SupportedGsubTags.Contains(tag)) continue;

            ushort featOff = BinaryPrimitives.ReadUInt16BigEndian(featList.Slice(recOff + 4, 2));
            if (featOff + 4 > featList.Length) continue;
            ReadOnlySpan<byte> feat = featList[featOff..];
            ushort lCount = BinaryPrimitives.ReadUInt16BigEndian(feat.Slice(2, 2));

            for (int li = 0; li < lCount && 4 + (li + 1) * 2 <= feat.Length; li++)
            {
                ushort lookupIdx = BinaryPrimitives.ReadUInt16BigEndian(feat.Slice(4 + li * 2, 2));
                if (lookupIdx >= lookupCount || 2 + (lookupIdx + 1) * 2 > lookupList.Length) continue;

                ushort lookupOff = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(2 + lookupIdx * 2, 2));
                if (lookupOff + 6 > lookupList.Length) continue;
                ReadOnlySpan<byte> lookup = lookupList[lookupOff..];
                ushort lookupType = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(0, 2));
                ushort subCount = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(4, 2));

                for (int si = 0; si < subCount && 6 + (si + 1) * 2 <= lookup.Length; si++)
                {
                    ushort subOff = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(6 + si * 2, 2));
                    if (subOff + 6 > lookup.Length) continue;
                    ReadOnlySpan<byte> sub = lookup[subOff..];
                    ushort effectiveType = lookupType;
                    if (lookupType == 7 && sub.Length >= 8)
                    {
                        effectiveType = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
                        uint extOff = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(4, 4));
                        if (extOff >= sub.Length) continue;
                        sub = sub[(int)extOff..];
                    }
                    if (effectiveType == 1)
                    {
                        if (!singleOut.TryGetValue(tag, out Dictionary<ushort, ushort>? map))
                            singleOut[tag] = map = [];
                        ParseSingleSubstSubtable(sub, map);
                    }
                    else if (effectiveType is 2 or 3)
                    {
                        var targetDict = effectiveType == 2 ? multipleOut : alternateOut;
                        if (!targetDict.TryGetValue(tag, out Dictionary<ushort, ushort[]>? seqMap))
                            targetDict[tag] = seqMap = [];
                        ParseSequenceOrAlternateSubtable(sub, seqMap);
                    }
                    else if (effectiveType == 4)
                    {
                        if (!ligatureOut.TryGetValue(tag, out Dictionary<ushort, List<LigatureSubstitutionRule>>? ligMap))
                            ligatureOut[tag] = ligMap = [];
                        ParseLigatureSubstSubtable(sub, ligMap);
                    }
                }
            }
        }
    }

    private static void ParseSingleSubstSubtable(ReadOnlySpan<byte> sub, Dictionary<ushort, ushort> map)
    {
        if (sub.Length < 6) return;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        if (covOff >= sub.Length) return;
        List<ushort> cov = ReadCoverageGlyphs(sub[covOff..]);

        if (format == 1)
        {
            short delta = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(4, 2));
            foreach (ushort gid in cov)
                map[gid] = (ushort)(gid + delta);
        }
        else if (format == 2)
        {
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            int n = Math.Min(cov.Count, (int)count);
            for (int i = 0; i < n && 6 + (i + 1) * 2 <= sub.Length; i++)
                map[cov[i]] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + i * 2, 2));
        }
    }

    private static void ParseSequenceOrAlternateSubtable(ReadOnlySpan<byte> sub, Dictionary<ushort, ushort[]> map)
    {
        if (sub.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return;
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        if (covOff >= sub.Length) return;
        List<ushort> cov = ReadCoverageGlyphs(sub[covOff..]);
        int n = Math.Min(cov.Count, (int)count);
        for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
        {
            ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
            if (setOff + 2 > sub.Length) continue;
            ushort gCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(setOff, 2));
            if (gCount == 0 || setOff + 2 + (gCount * 2) > sub.Length) continue;
            ushort[] seq = new ushort[gCount];
            for (int k = 0; k < gCount; k++)
                seq[k] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(setOff + 2 + (k * 2), 2));
            map[cov[i]] = seq;
        }
    }

    private static void ParseLigatureSubstSubtable(ReadOnlySpan<byte> sub, Dictionary<ushort, List<LigatureSubstitutionRule>> map)
    {
        if (sub.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return;
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort setCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        if (covOff >= sub.Length) return;
        List<ushort> firstGlyphs = ReadCoverageGlyphs(sub[covOff..]);
        int n = Math.Min(firstGlyphs.Count, (int)setCount);
        for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
        {
            ushort ligSetOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
            if (ligSetOff + 2 > sub.Length) continue;
            ReadOnlySpan<byte> ligSet = sub[ligSetOff..];
            ushort ligCount = BinaryPrimitives.ReadUInt16BigEndian(ligSet.Slice(0, 2));
            if (!map.TryGetValue(firstGlyphs[i], out List<LigatureSubstitutionRule>? list))
                map[firstGlyphs[i]] = list = [];

            for (int l = 0; l < ligCount && 2 + ((l + 1) * 2) <= ligSet.Length; l++)
            {
                ushort ligOff = BinaryPrimitives.ReadUInt16BigEndian(ligSet.Slice(2 + (l * 2), 2));
                if (ligOff + 4 > ligSet.Length) continue;
                ushort ligGid = BinaryPrimitives.ReadUInt16BigEndian(ligSet.Slice(ligOff, 2));
                ushort compCount = BinaryPrimitives.ReadUInt16BigEndian(ligSet.Slice(ligOff + 2, 2));
                if (compCount < 2 || ligOff + 4 + ((compCount - 1) * 2) > ligSet.Length) continue;
                ushort[] comps = new ushort[compCount - 1];
                for (int c = 0; c < comps.Length; c++)
                    comps[c] = BinaryPrimitives.ReadUInt16BigEndian(ligSet.Slice(ligOff + 4 + (c * 2), 2));
                list.Add(new LigatureSubstitutionRule(comps, ligGid));
            }
            OpenTypeContextualParser.StableSortLigaturesByLengthDesc(list);
        }
    }

    private static void ParseGposTable(
        ReadOnlySpan<byte> gpos,
        Dictionary<uint, short> pairKernOut,
        Dictionary<uint, (short Dx, short Dy)> markBaseOut,
        Dictionary<uint, (short Dx, short Dy)> markMarkOut)
    {
        if (gpos.Length < 10) return;
        ushort scriptListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(4, 2));
        ushort featureListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(6, 2));
        ushort lookupListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(8, 2));
        if (featureListOff + 2 > gpos.Length || lookupListOff + 2 > gpos.Length) return;

        HashSet<ushort>? allowedFeatures = OpenTypeContextualParser.CollectDefaultLangSysFeatureIndices(gpos, scriptListOff);
        ReadOnlySpan<byte> featList = gpos[featureListOff..];
        ReadOnlySpan<byte> lookupList = gpos[lookupListOff..];
        ushort featCount = BinaryPrimitives.ReadUInt16BigEndian(featList.Slice(0, 2));
        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(0, 2));

        var visitedLookups = new HashSet<ushort>();
        for (int f = 0; f < featCount && 2 + (f + 1) * 6 <= featList.Length; f++)
        {
            if (allowedFeatures is { Count: > 0 } && !allowedFeatures.Contains((ushort)f)) continue;
            int recOff = 2 + f * 6;
            string tag = Encoding.ASCII.GetString(featList.Slice(recOff, 4));
            if (tag is not ("mark" or "mkmk" or "kern")) continue;

            ushort featOff = BinaryPrimitives.ReadUInt16BigEndian(featList.Slice(recOff + 4, 2));
            if (featOff + 4 > featList.Length) continue;
            ReadOnlySpan<byte> feat = featList[featOff..];
            ushort lCount = BinaryPrimitives.ReadUInt16BigEndian(feat.Slice(2, 2));

            for (int li = 0; li < lCount && 4 + (li + 1) * 2 <= feat.Length; li++)
            {
                ushort idx = BinaryPrimitives.ReadUInt16BigEndian(feat.Slice(4 + li * 2, 2));
                if (!visitedLookups.Add(idx) || idx >= lookupCount || 2 + (idx + 1) * 2 > lookupList.Length) continue;

                ushort lookupOff = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(2 + idx * 2, 2));
                if (lookupOff + 6 > lookupList.Length) continue;
                ReadOnlySpan<byte> lookup = lookupList[lookupOff..];
                ushort lookupType = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(0, 2));
                ushort subCount = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(4, 2));

                for (int si = 0; si < subCount && 6 + (si + 1) * 2 <= lookup.Length; si++)
                {
                    ushort subOff = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(6 + si * 2, 2));
                    if (subOff + 8 > lookup.Length) continue;
                    ReadOnlySpan<byte> sub = lookup[subOff..];
                    ushort effType = lookupType;
                    if (lookupType == 9 && sub.Length >= 8)
                    {
                        effType = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
                        uint extOff = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(4, 4));
                        if (extOff >= sub.Length) continue;
                        sub = sub[(int)extOff..];
                    }
                    if (effType == 2 && tag == "kern")
                        ParsePairPosSubtable(sub, pairKernOut);
                    else if (effType == 4 && tag == "mark")
                        ParseMarkBasePosFormat1(sub, markBaseOut);
                    else if (effType == 6 && tag == "mkmk")
                        ParseMarkBasePosFormat1(sub, markMarkOut);
                }
            }
        }
    }

    private static void ParsePairPosSubtable(ReadOnlySpan<byte> sub, Dictionary<uint, short> pairKernOut)
    {
        if (sub.Length < 10) return;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort vf1 = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        ushort vf2 = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        if (covOff >= sub.Length || format != 1) return; // 僅解析 Format 1 精確對組 (XAdvance bit 0x0004)
        int rec1Size = CountBits(vf1) * 2;
        int rec2Size = CountBits(vf2) * 2;
        int xAdv1Offset = (vf1 & 0x0004) != 0 ? CountBits((ushort)(vf1 & 0x0003)) * 2 : -1;
        if (xAdv1Offset < 0) return;

        List<ushort> firstCov = ReadCoverageGlyphs(sub[covOff..]);
        ushort pairSetCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
        int n = Math.Min(firstCov.Count, (int)pairSetCount);
        int pairValueSize = 2 + rec1Size + rec2Size;
        for (int i = 0; i < n && 10 + ((i + 1) * 2) <= sub.Length; i++)
        {
            ushort psOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10 + (i * 2), 2));
            if (psOff + 2 > sub.Length) continue;
            ushort pairCnt = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(psOff, 2));
            for (int p = 0; p < pairCnt && psOff + 2 + ((p + 1) * pairValueSize) <= sub.Length; p++)
            {
                int recOff = psOff + 2 + (p * pairValueSize);
                ushort second = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(recOff, 2));
                short dx = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(recOff + 2 + xAdv1Offset, 2));
                if (dx != 0) pairKernOut[((uint)firstCov[i] << 16) | second] = dx;
            }
        }
    }

    private static int CountBits(ushort v) => System.Numerics.BitOperations.PopCount(v);

    private static void ParseMarkBasePosFormat1(ReadOnlySpan<byte> sub, Dictionary<uint, (short Dx, short Dy)> output)
    {
        if (sub.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return;

        ushort markCovOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort baseCovOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        ushort markClassCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        ushort markArrayOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
        ushort baseArrayOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10, 2));

        if (markClassCount == 0 || markCovOff >= sub.Length || baseCovOff >= sub.Length ||
            markArrayOff + 2 > sub.Length || baseArrayOff + 2 > sub.Length)
            return;

        List<ushort> markGids = ReadCoverageGlyphs(sub[markCovOff..]);
        List<ushort> baseGids = ReadCoverageGlyphs(sub[baseCovOff..]);

        ReadOnlySpan<byte> markArr = sub[markArrayOff..];
        ushort markCount = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(0, 2));
        ReadOnlySpan<byte> baseArr = sub[baseArrayOff..];
        ushort baseCount = BinaryPrimitives.ReadUInt16BigEndian(baseArr.Slice(0, 2));

        int usableMarks = Math.Min(markGids.Count, (int)markCount);
        int usableBases = Math.Min(baseGids.Count, (int)baseCount);

        for (int mi = 0; mi < usableMarks && 2 + (mi + 1) * 4 <= markArr.Length; mi++)
        {
            ushort markClass = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(2 + mi * 4, 2));
            ushort mAnchorOff = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(2 + mi * 4 + 2, 2));
            if (markClass >= markClassCount || mAnchorOff + 6 > markArr.Length) continue;
            short mX = BinaryPrimitives.ReadInt16BigEndian(markArr.Slice(mAnchorOff + 2, 2));
            short mY = BinaryPrimitives.ReadInt16BigEndian(markArr.Slice(mAnchorOff + 4, 2));
            ushort mGid = markGids[mi];

            for (int bi = 0; bi < usableBases; bi++)
            {
                int cellOff = 2 + (bi * markClassCount + markClass) * 2;
                if (cellOff + 2 > baseArr.Length) break;
                ushort bAnchorOff = BinaryPrimitives.ReadUInt16BigEndian(baseArr.Slice(cellOff, 2));
                if (bAnchorOff == 0 || bAnchorOff + 6 > baseArr.Length) continue;

                short bX = BinaryPrimitives.ReadInt16BigEndian(baseArr.Slice(bAnchorOff + 2, 2));
                short bY = BinaryPrimitives.ReadInt16BigEndian(baseArr.Slice(bAnchorOff + 4, 2));
                uint key = ((uint)baseGids[bi] << 16) | mGid;
                output[key] = ((short)(bX - mX), (short)(bY - mY));
            }
        }
    }

    private static List<ushort> ReadCoverageGlyphs(ReadOnlySpan<byte> cov)
    {
        var gids = new List<ushort>();
        if (cov.Length < 4) return gids;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(0, 2));
        if (format == 1)
        {
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(2, 2));
            for (int i = 0; i < count && 4 + (i + 1) * 2 <= cov.Length; i++)
                gids.Add(BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + i * 2, 2)));
        }
        else if (format == 2)
        {
            ushort rangeCount = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(2, 2));
            for (int i = 0; i < rangeCount && 4 + (i + 1) * 6 <= cov.Length; i++)
            {
                ushort start = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + i * 6, 2));
                ushort end = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + i * 6 + 2, 2));
                for (int g = start; g <= end && gids.Count < 65536; g++)
                    gids.Add((ushort)g);
            }
        }
        return gids;
    }
}

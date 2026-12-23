using System.Buffers.Binary;
using System.Text;

namespace Morion.Graphics.Typography;

/// <summary>
/// 純託管 OpenType <c>GDEF</c> 與完整 <c>GSUB</c> LookupType 1–8（包含 Type 5/6/8 語境連鎖替換）二進位解析器。
/// </summary>
public static partial class OpenTypeContextualParser
{
    public static OpenTypeGdefTable ParseGdef(ReadOnlySpan<byte> gdef)
    {
        if (gdef.Length < 12) return OpenTypeGdefTable.Empty;
        ushort glyphClassOff = BinaryPrimitives.ReadUInt16BigEndian(gdef.Slice(4, 2));
        ushort markAttachOff = BinaryPrimitives.ReadUInt16BigEndian(gdef.Slice(10, 2));
        OpenTypeClassDef? glyphCls = glyphClassOff > 0 && glyphClassOff < gdef.Length ? ParseClassDef(gdef[glyphClassOff..]) : null;
        OpenTypeClassDef? markCls = markAttachOff > 0 && markAttachOff < gdef.Length ? ParseClassDef(gdef[markAttachOff..]) : null;
        return new OpenTypeGdefTable(glyphCls, markCls);
    }

    public static (GsubLookup[] Lookups, Dictionary<string, ushort[]> FeatureLookups) ParseFullGsub(ReadOnlySpan<byte> gsub)
    {
        (GsubLookup[] lookups, Dictionary<string, ushort[]> featLookups, _) = ParseFullGsubWithScripts(gsub);
        return (lookups, featLookups);
    }

    internal static (GsubLookup[] Lookups, Dictionary<string, ushort[]> FeatureLookups, Dictionary<string, Dictionary<string, ushort[]>> ScriptFeatureLookups) ParseFullGsubWithScripts(ReadOnlySpan<byte> gsub)
    {
        var featureLookups = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        var scriptFeatureLookups = new Dictionary<string, Dictionary<string, ushort[]>>(StringComparer.Ordinal);
        if (gsub.Length < 10) return ([], featureLookups, scriptFeatureLookups);

        ushort scriptListOff = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(4, 2));
        ushort featureListOff = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(6, 2));
        ushort lookupListOff = BinaryPrimitives.ReadUInt16BigEndian(gsub.Slice(8, 2));
        if (featureListOff + 2 > gsub.Length || lookupListOff + 2 > gsub.Length) return ([], featureLookups, scriptFeatureLookups);

        Dictionary<string, HashSet<ushort>> scriptFeatures = CollectScriptFeatureIndices(gsub, scriptListOff);
        HashSet<ushort>? defaultAllowed = BuildDefaultScriptAllowedFeatures(scriptFeatures);
        ReadFeatureList(gsub[featureListOff..], featureLookups, defaultAllowed);
        foreach (KeyValuePair<string, HashSet<ushort>> kv in scriptFeatures)
        {
            var perScript = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
            ReadFeatureList(gsub[featureListOff..], perScript, kv.Value);
            scriptFeatureLookups[kv.Key] = perScript;
        }

        ReadOnlySpan<byte> lookupList = gsub[lookupListOff..];
        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(0, 2));
        var lookups = new GsubLookup[lookupCount];

        for (int li = 0; li < lookupCount; li++)
        {
            if (2 + ((li + 1) * 2) > lookupList.Length)
            {
                lookups[li] = new GsubLookup(0, 0, []);
                continue;
            }
            ushort lookupOff = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(2 + (li * 2), 2));
            if (lookupOff + 6 > lookupList.Length)
            {
                lookups[li] = new GsubLookup(0, 0, []);
                continue;
            }
            ReadOnlySpan<byte> lookup = lookupList[lookupOff..];
            ushort lType = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(0, 2));
            ushort lFlag = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(2, 2));
            ushort subCount = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(4, 2));
            var subtables = new List<GsubSubtable>(subCount);
            ushort resolvedType = lType;

            for (int si = 0; si < subCount && 6 + ((si + 1) * 2) <= lookup.Length; si++)
            {
                ushort subOff = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(6 + (si * 2), 2));
                if (subOff + 4 > lookup.Length) continue;
                ReadOnlySpan<byte> sub = lookup[subOff..];
                ushort effType = lType;
                if (lType == 7 && sub.Length >= 8)
                {
                    effType = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
                    uint extOff = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(4, 4));
                    if (extOff >= sub.Length) continue;
                    sub = sub[(int)extOff..];
                    resolvedType = effType;
                }
                GsubSubtable? parsed = ParseGsubSubtable(effType, sub);
                if (parsed is not null) subtables.Add(parsed);
            }
            lookups[li] = new GsubLookup(resolvedType, lFlag, subtables);
        }

        return (lookups, featureLookups, scriptFeatureLookups);
    }

    private static GsubSubtable? ParseGsubSubtable(ushort type, ReadOnlySpan<byte> sub) => type switch
    {
        1 => ParseGsubSingle(sub),
        2 => ParseGsubMultiple(sub),
        3 => ParseGsubAlternate(sub),
        4 => ParseGsubLigature(sub),
        5 => ParseContextCore(sub),
        6 => ParseChainContextCore(sub),
        8 => ParseGsubReverseChain(sub),
        _ => null
    };

    private static GsubSingleSubtable? ParseGsubSingle(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6) return null;
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        if (covOff >= sub.Length) return null;
        List<ushort> cov = ReadCoverageGlyphs(sub[covOff..]);
        var map = new Dictionary<ushort, ushort>(cov.Count);
        if (fmt == 1)
        {
            short delta = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(4, 2));
            foreach (ushort g in cov) map[g] = (ushort)(g + delta);
        }
        else if (fmt == 2)
        {
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            int n = Math.Min(cov.Count, (int)count);
            for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
                map[cov[i]] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
        }
        return new GsubSingleSubtable(map);
    }

    private static GsubMultipleSubtable? ParseGsubMultiple(ReadOnlySpan<byte> sub)
    {
        Dictionary<ushort, ushort[]>? d = ParseSeqOrAlt(sub);
        return d is not null ? new GsubMultipleSubtable(d) : null;
    }

    private static GsubAlternateSubtable? ParseGsubAlternate(ReadOnlySpan<byte> sub)
    {
        Dictionary<ushort, ushort[]>? d = ParseSeqOrAlt(sub);
        return d is not null ? new GsubAlternateSubtable(d) : null;
    }

    private static Dictionary<ushort, ushort[]>? ParseSeqOrAlt(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return null;
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        if (covOff >= sub.Length) return null;
        List<ushort> cov = ReadCoverageGlyphs(sub[covOff..]);
        int n = Math.Min(cov.Count, (int)count);
        var map = new Dictionary<ushort, ushort[]>(n);
        for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
        {
            ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
            if (setOff + 2 > sub.Length) continue;
            ushort gc = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(setOff, 2));
            if (gc == 0 || setOff + 2 + (gc * 2) > sub.Length) continue;
            ushort[] arr = new ushort[gc];
            for (int k = 0; k < gc; k++) arr[k] = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(setOff + 2 + (k * 2), 2));
            map[cov[i]] = arr;
        }
        return map;
    }

    private static GsubLigatureSubtable? ParseGsubLigature(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return null;
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort setCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        if (covOff >= sub.Length) return null;
        List<ushort> firsts = ReadCoverageGlyphs(sub[covOff..]);
        int n = Math.Min(firsts.Count, (int)setCount);
        var map = new Dictionary<ushort, List<LigatureSubstitutionRule>>(n);
        for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
        {
            ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
            if (setOff + 2 > sub.Length) continue;
            ReadOnlySpan<byte> setSpan = sub[setOff..];
            ushort ligCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(0, 2));
            if (!map.TryGetValue(firsts[i], out List<LigatureSubstitutionRule>? list))
                map[firsts[i]] = list = [];

            for (int l = 0; l < ligCount && 2 + ((l + 1) * 2) <= setSpan.Length; l++)
            {
                ushort ligOff = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(2 + (l * 2), 2));
                if (ligOff + 4 > setSpan.Length) continue;
                ushort ligGid = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(ligOff, 2));
                ushort compCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(ligOff + 2, 2));
                if (compCount < 2 || ligOff + 4 + ((compCount - 1) * 2) > setSpan.Length) continue;
                ushort[] comps = new ushort[compCount - 1];
                for (int c = 0; c < comps.Length; c++)
                    comps[c] = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(ligOff + 4 + (c * 2), 2));
                list.Add(new LigatureSubstitutionRule(comps, ligGid));
            }
            StableSortLigaturesByLengthDesc(list);
        }
        return new GsubLigatureSubtable(map);
    }

    internal static void StableSortLigaturesByLengthDesc(List<LigatureSubstitutionRule> list)
    {
        for (int i = 1; i < list.Count; i++)
        {
            LigatureSubstitutionRule key = list[i];
            int keyLen = key.Components.Length;
            int j = i - 1;
            while (j >= 0 && list[j].Components.Length < keyLen)
            {
                list[j + 1] = list[j];
                j--;
            }
            list[j + 1] = key;
        }
    }

    internal static GsubContextSubtable? ParseContextCore(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6) return null;
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        if (fmt == 1)
        {
            ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
            ushort setCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            if (covOff >= sub.Length) return null;
            List<ushort> covGids = ReadCoverageGlyphs(sub[covOff..]);
            var rules = new Dictionary<ushort, List<GsubContextRule>>();
            int n = Math.Min(covGids.Count, (int)setCount);
            for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
            {
                ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
                if (setOff + 2 > sub.Length) continue;
                rules[covGids[i]] = ParseSubRuleSet(sub[setOff..]);
            }
            return new GsubContextSubtable { Format = 1, Coverage = ParseCoverage(sub[covOff..]), GlyphRules = rules };
        }
        if (fmt == 2 && sub.Length >= 8)
        {
            ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
            ushort clsOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            ushort setCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
            if (covOff >= sub.Length || clsOff >= sub.Length) return null;
            var classRules = new List<GsubContextRule>?[setCount];
            for (int i = 0; i < setCount && 8 + ((i + 1) * 2) <= sub.Length; i++)
            {
                ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8 + (i * 2), 2));
                if (setOff > 0 && setOff + 2 <= sub.Length) classRules[i] = ParseSubRuleSet(sub[setOff..]);
            }
            return new GsubContextSubtable
            {
                Format = 2, Coverage = ParseCoverage(sub[covOff..]), ClassDef = ParseClassDef(sub[clsOff..]), ClassRules = classRules
            };
        }
        if (fmt == 3 && sub.Length >= 6)
        {
            ushort glyphCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
            ushort substCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            int need = 6 + (glyphCount * 2) + (substCount * 4);
            if (glyphCount == 0 || need > sub.Length) return null;
            var covs = new OpenTypeCoverage[glyphCount];
            for (int i = 0; i < glyphCount; i++)
            {
                ushort cOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
                if (cOff >= sub.Length) return null;
                covs[i] = ParseCoverage(sub[cOff..]);
            }
            SequenceLookupRecord[] recs = ReadSeqLookupRecords(sub, 6 + (glyphCount * 2), substCount);
            return new GsubContextSubtable
            {
                Format = 3, Coverage = covs[0], InputCoverages = covs, Format3Lookups = recs
            };
        }
        return null;
    }

    private static List<GsubContextRule> ParseSubRuleSet(ReadOnlySpan<byte> setSpan)
    {
        ushort ruleCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(0, 2));
        var list = new List<GsubContextRule>(ruleCount);
        for (int r = 0; r < ruleCount && 2 + ((r + 1) * 2) <= setSpan.Length; r++)
        {
            ushort rOff = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(2 + (r * 2), 2));
            if (rOff + 4 > setSpan.Length) continue;
            ushort gCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(rOff, 2));
            ushort sCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(rOff + 2, 2));
            if (gCount == 0) continue;
            int inLen = gCount - 1;
            int seqOff = rOff + 4 + (inLen * 2);
            if (seqOff + (sCount * 4) > setSpan.Length) continue;
            ushort[] inSeq = ReadU16Array(setSpan, rOff + 4, inLen);
            SequenceLookupRecord[] recs = ReadSeqLookupRecords(setSpan, seqOff, sCount);
            list.Add(new GsubContextRule(inSeq, recs));
        }
        return list;
    }

    internal static GsubChainingContextSubtable? ParseChainContextCore(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6) return null;
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        if (fmt == 1)
        {
            ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
            ushort setCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            if (covOff >= sub.Length) return null;
            List<ushort> covGids = ReadCoverageGlyphs(sub[covOff..]);
            var rules = new Dictionary<ushort, List<GsubChainRule>>();
            int n = Math.Min(covGids.Count, (int)setCount);
            for (int i = 0; i < n && 6 + ((i + 1) * 2) <= sub.Length; i++)
            {
                ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 2), 2));
                if (setOff + 2 <= sub.Length) rules[covGids[i]] = ParseChainRuleSet(sub[setOff..]);
            }
            return new GsubChainingContextSubtable { Format = 1, Coverage = ParseCoverage(sub[covOff..]), GlyphRules = rules };
        }
        if (fmt == 2 && sub.Length >= 12)
        {
            ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
            ushort btClsOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
            ushort inClsOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
            ushort laClsOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
            ushort setCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10, 2));
            if (covOff >= sub.Length) return null;
            var classRules = new List<GsubChainRule>?[setCount];
            for (int i = 0; i < setCount && 12 + ((i + 1) * 2) <= sub.Length; i++)
            {
                ushort setOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(12 + (i * 2), 2));
                if (setOff > 0 && setOff + 2 <= sub.Length) classRules[i] = ParseChainRuleSet(sub[setOff..]);
            }
            return new GsubChainingContextSubtable
            {
                Format = 2,
                Coverage = ParseCoverage(sub[covOff..]),
                BacktrackClassDef = btClsOff > 0 && btClsOff < sub.Length ? ParseClassDef(sub[btClsOff..]) : null,
                InputClassDef = inClsOff > 0 && inClsOff < sub.Length ? ParseClassDef(sub[inClsOff..]) : null,
                LookaheadClassDef = laClsOff > 0 && laClsOff < sub.Length ? ParseClassDef(sub[laClsOff..]) : null,
                ClassRules = classRules
            };
        }
        if (fmt == 3)
        {
            int pos = 2;
            OpenTypeCoverage[]? bt = ReadCoverageOffsetArray(sub, ref pos);
            OpenTypeCoverage[]? inc = ReadCoverageOffsetArray(sub, ref pos);
            OpenTypeCoverage[]? la = ReadCoverageOffsetArray(sub, ref pos);
            if (bt is null || inc is null || la is null || inc.Length == 0 || pos + 2 > sub.Length) return null;
            ushort sCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(pos, 2));
            pos += 2;
            if (pos + (sCount * 4) > sub.Length) return null;
            SequenceLookupRecord[] recs = ReadSeqLookupRecords(sub, pos, sCount);
            return new GsubChainingContextSubtable
            {
                Format = 3,
                Coverage = inc[0],
                BacktrackCoverages = bt,
                InputCoverages = inc,
                LookaheadCoverages = la,
                Format3Lookups = recs
            };
        }
        return null;
    }

    private static List<GsubChainRule> ParseChainRuleSet(ReadOnlySpan<byte> setSpan)
    {
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(0, 2));
        var list = new List<GsubChainRule>(count);
        for (int r = 0; r < count && 2 + ((r + 1) * 2) <= setSpan.Length; r++)
        {
            ushort rOff = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(2 + (r * 2), 2));
            if (rOff + 6 > setSpan.Length) continue;
            int pos = rOff;
            ushort btCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(pos, 2)); pos += 2;
            if (pos + (btCount * 2) + 2 > setSpan.Length) continue;
            ushort[] bt = ReadU16Array(setSpan, pos, btCount); pos += btCount * 2;
            ushort inCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(pos, 2)); pos += 2;
            int inRestLen = Math.Max(0, inCount - 1);
            if (pos + (inRestLen * 2) + 2 > setSpan.Length) continue;
            ushort[] inRest = ReadU16Array(setSpan, pos, inRestLen); pos += inRestLen * 2;
            ushort laCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(pos, 2)); pos += 2;
            if (pos + (laCount * 2) + 2 > setSpan.Length) continue;
            ushort[] la = ReadU16Array(setSpan, pos, laCount); pos += laCount * 2;
            ushort sCount = BinaryPrimitives.ReadUInt16BigEndian(setSpan.Slice(pos, 2)); pos += 2;
            if (pos + (sCount * 4) > setSpan.Length) continue;
            list.Add(new GsubChainRule(bt, inRest, la, ReadSeqLookupRecords(setSpan, pos, sCount)));
        }
        return list;
    }

    private static GsubReverseChainSingleSubtable? ParseGsubReverseChain(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return null;
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        if (covOff >= sub.Length) return null;
        int pos = 4;
        OpenTypeCoverage[]? bt = ReadCoverageOffsetArray(sub, ref pos);
        OpenTypeCoverage[]? la = ReadCoverageOffsetArray(sub, ref pos);
        if (bt is null || la is null || pos + 2 > sub.Length) return null;
        ushort gCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(pos, 2)); pos += 2;
        if (pos + (gCount * 2) > sub.Length) return null;
        ushort[] substs = ReadU16Array(sub, pos, gCount);
        return new GsubReverseChainSingleSubtable
        {
            Coverage = ParseCoverage(sub[covOff..]),
            BacktrackCoverages = bt,
            LookaheadCoverages = la,
            Substitutes = substs
        };
    }

    private static OpenTypeCoverage[]? ReadCoverageOffsetArray(ReadOnlySpan<byte> sub, ref int pos)
    {
        if (pos + 2 > sub.Length) return null;
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(pos, 2));
        pos += 2;
        if (pos + (count * 2) > sub.Length) return null;
        var covs = new OpenTypeCoverage[count];
        for (int i = 0; i < count; i++)
        {
            ushort off = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(pos + (i * 2), 2));
            if (off >= sub.Length) return null;
            covs[i] = ParseCoverage(sub[off..]);
        }
        pos += count * 2;
        return covs;
    }

    internal static Dictionary<string, HashSet<ushort>> CollectScriptFeatureIndices(ReadOnlySpan<byte> table, ushort scriptListOff)
    {
        var result = new Dictionary<string, HashSet<ushort>>(StringComparer.Ordinal);
        if (scriptListOff == 0 || scriptListOff + 2 > table.Length) return result;
        ReadOnlySpan<byte> scriptList = table[scriptListOff..];
        ushort scriptCount = BinaryPrimitives.ReadUInt16BigEndian(scriptList.Slice(0, 2));
        if (scriptCount == 0) return result;

        for (int i = 0; i < scriptCount && 2 + ((i + 1) * 6) <= scriptList.Length; i++)
        {
            int recOff = 2 + (i * 6);
            string scriptTag = Encoding.ASCII.GetString(scriptList.Slice(recOff, 4));
            ushort scriptOff = BinaryPrimitives.ReadUInt16BigEndian(scriptList.Slice(recOff + 4, 2));
            if (scriptOff + 4 > scriptList.Length) continue;
            ReadOnlySpan<byte> script = scriptList[scriptOff..];
            ushort defaultLangOff = BinaryPrimitives.ReadUInt16BigEndian(script.Slice(0, 2));
            if (defaultLangOff == 0 || defaultLangOff + 6 > script.Length) continue;

            ReadOnlySpan<byte> langSys = script[defaultLangOff..];
            ushort reqFeatureIdx = BinaryPrimitives.ReadUInt16BigEndian(langSys.Slice(2, 2));
            ushort featCount = BinaryPrimitives.ReadUInt16BigEndian(langSys.Slice(4, 2));
            if (!result.TryGetValue(scriptTag, out HashSet<ushort>? set))
                result[scriptTag] = set = [];
            if (reqFeatureIdx != 0xFFFF) set.Add(reqFeatureIdx);

            for (int f = 0; f < featCount && 6 + ((f + 1) * 2) <= langSys.Length; f++)
            {
                set.Add(BinaryPrimitives.ReadUInt16BigEndian(langSys.Slice(6 + (f * 2), 2)));
            }
        }
        return result;
    }

    internal static HashSet<ushort>? BuildDefaultScriptAllowedFeatures(Dictionary<string, HashSet<ushort>> scriptFeatures)
    {
        if (scriptFeatures.Count == 0) return null;
        var allowed = new HashSet<ushort>();
        bool hasDefaultOrLatin = scriptFeatures.ContainsKey("DFLT") || scriptFeatures.ContainsKey("latn");
        if (hasDefaultOrLatin)
        {
            if (scriptFeatures.TryGetValue("DFLT", out HashSet<ushort>? dflt)) allowed.UnionWith(dflt);
            if (scriptFeatures.TryGetValue("latn", out HashSet<ushort>? latn)) allowed.UnionWith(latn);
            return allowed;
        }

        foreach (HashSet<ushort> set in scriptFeatures.Values) allowed.UnionWith(set);
        return allowed;
    }

    internal static HashSet<ushort>? CollectDefaultLangSysFeatureIndices(ReadOnlySpan<byte> table, ushort scriptListOff)
        => BuildDefaultScriptAllowedFeatures(CollectScriptFeatureIndices(table, scriptListOff));

    private static void ReadFeatureList(
        ReadOnlySpan<byte> featList,
        Dictionary<string, ushort[]> outDict,
        HashSet<ushort>? allowedFeatureIndices = null)
    {
        ushort featCount = BinaryPrimitives.ReadUInt16BigEndian(featList.Slice(0, 2));
        for (int f = 0; f < featCount && 2 + ((f + 1) * 6) <= featList.Length; f++)
        {
            if (allowedFeatureIndices is { Count: > 0 } && !allowedFeatureIndices.Contains((ushort)f)) continue;
            int recOff = 2 + (f * 6);
            string tag = Encoding.ASCII.GetString(featList.Slice(recOff, 4));
            ushort featOff = BinaryPrimitives.ReadUInt16BigEndian(featList.Slice(recOff + 4, 2));
            if (featOff + 4 > featList.Length) continue;
            ReadOnlySpan<byte> feat = featList[featOff..];
            ushort lCount = BinaryPrimitives.ReadUInt16BigEndian(feat.Slice(2, 2));
            if (4 + (lCount * 2) > feat.Length) lCount = (ushort)Math.Max(0, (feat.Length - 4) / 2);

            ushort[] idxs = new ushort[lCount];
            for (int li = 0; li < lCount; li++)
                idxs[li] = BinaryPrimitives.ReadUInt16BigEndian(feat.Slice(4 + (li * 2), 2));

            if (outDict.TryGetValue(tag, out ushort[]? existing))
            {
                var merged = new ushort[existing.Length + idxs.Length];
                existing.CopyTo(merged, 0);
                idxs.CopyTo(merged, existing.Length);
                outDict[tag] = merged;
            }
            else
            {
                outDict[tag] = idxs;
            }
        }
    }

    private static ushort[] ReadU16Array(ReadOnlySpan<byte> s, int offset, int count)
    {
        ushort[] arr = new ushort[count];
        for (int i = 0; i < count; i++) arr[i] = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(offset + (i * 2), 2));
        return arr;
    }

    private static SequenceLookupRecord[] ReadSeqLookupRecords(ReadOnlySpan<byte> s, int offset, int count)
    {
        var recs = new SequenceLookupRecord[count];
        for (int i = 0; i < count; i++)
        {
            recs[i] = new SequenceLookupRecord(
                BinaryPrimitives.ReadUInt16BigEndian(s.Slice(offset + (i * 4), 2)),
                BinaryPrimitives.ReadUInt16BigEndian(s.Slice(offset + (i * 4) + 2, 2)));
        }
        return recs;
    }

    internal static OpenTypeCoverage ParseCoverage(ReadOnlySpan<byte> cov)
    {
        if (cov.Length < 4) return new OpenTypeCoverage(Array.Empty<ushort>());
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(0, 2));
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(2, 2));
        if (fmt == 1)
        {
            int n = Math.Min((int)count, Math.Max(0, (cov.Length - 4) / 2));
            return new OpenTypeCoverage(ReadU16Array(cov, 4, n));
        }
        if (fmt == 2)
        {
            int n = Math.Min((int)count, Math.Max(0, (cov.Length - 4) / 6));
            var ranges = new (ushort, ushort, ushort)[n];
            for (int i = 0; i < n; i++)
            {
                ranges[i] = (
                    BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + (i * 6), 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + (i * 6) + 2, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + (i * 6) + 4, 2)));
            }
            return new OpenTypeCoverage(ranges);
        }
        return new OpenTypeCoverage(Array.Empty<ushort>());
    }

    internal static OpenTypeClassDef ParseClassDef(ReadOnlySpan<byte> cls)
    {
        if (cls.Length < 4) return new OpenTypeClassDef(0, []);
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(0, 2));
        if (fmt == 1 && cls.Length >= 6)
        {
            ushort startGid = BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(2, 2));
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(4, 2));
            int n = Math.Min((int)count, Math.Max(0, (cls.Length - 6) / 2));
            return new OpenTypeClassDef(startGid, ReadU16Array(cls, 6, n));
        }
        if (fmt == 2)
        {
            ushort rangeCount = BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(2, 2));
            int n = Math.Min((int)rangeCount, Math.Max(0, (cls.Length - 4) / 6));
            var ranges = new (ushort, ushort, ushort)[n];
            for (int i = 0; i < n; i++)
            {
                ranges[i] = (
                    BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(4 + (i * 6), 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(4 + (i * 6) + 2, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(cls.Slice(4 + (i * 6) + 4, 2)));
            }
            return new OpenTypeClassDef(ranges);
        }
        return new OpenTypeClassDef(0, []);
    }

    internal static List<ushort> ReadCoverageGlyphs(ReadOnlySpan<byte> cov)
    {
        var gids = new List<ushort>();
        if (cov.Length < 4) return gids;
        ushort format = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(0, 2));
        if (format == 1)
        {
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(2, 2));
            for (int i = 0; i < count && 4 + ((i + 1) * 2) <= cov.Length; i++)
                gids.Add(BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + (i * 2), 2)));
        }
        else if (format == 2)
        {
            ushort rangeCount = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(2, 2));
            for (int i = 0; i < rangeCount && 4 + ((i + 1) * 6) <= cov.Length; i++)
            {
                ushort start = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + (i * 6), 2));
                ushort end = BinaryPrimitives.ReadUInt16BigEndian(cov.Slice(4 + (i * 6) + 2, 2));
                for (int g = start; g <= end && gids.Count < 65536; g++) gids.Add((ushort)g);
            }
        }
        return gids;
    }
}

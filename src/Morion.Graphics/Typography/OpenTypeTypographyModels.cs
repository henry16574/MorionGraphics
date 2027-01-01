using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Morion.Graphics.Typography;

/// <summary>
/// Typographic OpenType feature flags supported for glyph substitution (<c>GSUB</c>)
/// and combining mark attachment positioning (<c>GPOS</c>) in PDF text spans.
/// </summary>
[Flags]
public enum OpenTypeFeatures
{
    /// <summary>No extra OpenType substitution or mark-positioning features requested.</summary>
    None = 0,
    /// <summary>Enables tabular (fixed-width) numerals via OpenType <c>tnum</c>.</summary>
    TabularNumbers = 1 << 0,
    /// <summary>Enables typographic small capitals via OpenType <c>smcp</c> (with deterministic 0.78× uppercase fallback).</summary>
    SmallCaps = 1 << 1,
    /// <summary>Enables oldstyle (text) figures via OpenType <c>onum</c>.</summary>
    OldstyleFigures = 1 << 2,
    /// <summary>Enables slashed zero glyphs via OpenType <c>zero</c>.</summary>
    SlashedZero = 1 << 3,
    /// <summary>Enables <c>GPOS</c> Mark-to-Base (<c>mark</c>) diacritic anchor positioning.</summary>
    MarkPositioning = 1 << 4,
    /// <summary>Enables standard/contextual/discretionary ligatures (<c>liga</c>, <c>clig</c>, <c>dlig</c>, <c>rlig</c>).</summary>
    Ligatures = 1 << 5,
    /// <summary>Enables <c>GPOS</c> PairPos kerning (<c>kern</c>).</summary>
    PairKerning = 1 << 6,
    /// <summary>Enables discretionary <c>GSUB</c> ligatures (<c>dlig</c>).</summary>
    DiscretionaryLigatures = 1 << 7,
    /// <summary>Enables <c>GPOS</c> Mark-to-Mark (<c>mkmk</c>) stacked diacritic/tone positioning.</summary>
    MarkToMark = 1 << 8,
    /// <summary>Enables complex-script <c>GSUB</c> contextual decomposition/conjunct ligatures (<c>ccmp</c>, <c>abvs</c>, <c>blws</c>, <c>rlig</c>, <c>akhn</c>, <c>half</c>, <c>cjct</c>).</summary>
    ComplexScriptShaping = 1 << 9,
    /// <summary>Enables all supported OpenType typography features.</summary>
    All = TabularNumbers | SmallCaps | OldstyleFigures | SlashedZero | MarkPositioning |
          Ligatures | PairKerning | DiscretionaryLigatures | MarkToMark | ComplexScriptShaping
}

public readonly record struct SubstitutedGlyphEntry(ushort GlyphId, int SourceCodePoint, byte LigatureComponent = 0);

public readonly record struct LigatureSubstitutionRule(ushort[] Components, ushort LigatureGlyphId);

/// <summary>
/// Immutable lookup table containing parsed OpenType <c>GSUB</c> rules
/// (LookupType 1 Single, 2 Multiple, 3 Alternate, 4 Ligature) and <c>GPOS</c> rules
/// (LookupType 2 PairKerning, 4 Mark-to-Base, 6 Mark-to-Mark).
/// </summary>
public sealed class OpenTypeFeatureTable
{
    public static readonly OpenTypeFeatureTable Empty = new(
        new Dictionary<string, Dictionary<ushort, ushort>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<uint, (short Dx, short Dy)>());

    private readonly IReadOnlyDictionary<string, Dictionary<ushort, ushort>> _gsubSingle;
    private readonly IReadOnlyDictionary<uint, (short Dx, short Dy)> _markToBaseOffsets;
    private readonly IReadOnlyDictionary<string, Dictionary<ushort, ushort[]>> _gsubMultiple;
    private readonly IReadOnlyDictionary<string, Dictionary<ushort, ushort[]>> _gsubAlternate;
    private readonly IReadOnlyDictionary<string, Dictionary<ushort, List<LigatureSubstitutionRule>>> _gsubLigatures;
    private readonly IReadOnlyDictionary<uint, short> _pairKerning;
    private readonly IReadOnlyDictionary<uint, (short Dx, short Dy)> _markToMarkOffsets;
    private readonly GsubLookup[] _gsubLookups;
    private readonly IReadOnlyDictionary<string, ushort[]> _gsubFeatureLookups;
    private readonly IReadOnlyDictionary<string, Dictionary<string, ushort[]>> _gsubScriptFeatures;
    private readonly GposLookup[] _gposLookups;
    private readonly IReadOnlyDictionary<string, ushort[]> _gposFeatureLookups;
    private readonly IReadOnlyDictionary<string, Dictionary<string, ushort[]>> _gposScriptFeatures;
    private readonly ConcurrentDictionary<(string Script, int Key), ushort[]> _gsubActiveLookupCache = new();
    private readonly ConcurrentDictionary<(string Script, int Key), ushort[]> _gposActiveLookupCache = new();

    public OpenTypeFeatureTable(
        IReadOnlyDictionary<string, Dictionary<ushort, ushort>> gsubSingle,
        IReadOnlyDictionary<uint, (short Dx, short Dy)> markToBaseOffsets,
        IReadOnlyDictionary<string, Dictionary<ushort, ushort[]>>? gsubMultiple = null,
        IReadOnlyDictionary<string, Dictionary<ushort, ushort[]>>? gsubAlternate = null,
        IReadOnlyDictionary<string, Dictionary<ushort, List<LigatureSubstitutionRule>>>? gsubLigatures = null,
        IReadOnlyDictionary<uint, short>? pairKerning = null,
        IReadOnlyDictionary<uint, (short Dx, short Dy)>? markToMarkOffsets = null,
        OpenTypeGdefTable? gdef = null,
        GsubLookup[]? gsubLookups = null,
        IReadOnlyDictionary<string, ushort[]>? gsubFeatureLookups = null,
        GposLookup[]? gposLookups = null,
        IReadOnlyDictionary<string, ushort[]>? gposFeatureLookups = null,
        IReadOnlyDictionary<string, Dictionary<string, ushort[]>>? gsubScriptFeatures = null,
        IReadOnlyDictionary<string, Dictionary<string, ushort[]>>? gposScriptFeatures = null)
    {
        _gsubSingle = gsubSingle;
        _markToBaseOffsets = markToBaseOffsets;
        _gsubMultiple = gsubMultiple ?? new Dictionary<string, Dictionary<ushort, ushort[]>>(StringComparer.OrdinalIgnoreCase);
        _gsubAlternate = gsubAlternate ?? new Dictionary<string, Dictionary<ushort, ushort[]>>(StringComparer.OrdinalIgnoreCase);
        _gsubLigatures = gsubLigatures ?? new Dictionary<string, Dictionary<ushort, List<LigatureSubstitutionRule>>>(StringComparer.OrdinalIgnoreCase);
        _pairKerning = pairKerning ?? new Dictionary<uint, short>();
        _markToMarkOffsets = markToMarkOffsets ?? new Dictionary<uint, (short Dx, short Dy)>();
        Gdef = gdef ?? OpenTypeGdefTable.Empty;
        _gsubLookups = gsubLookups ?? [];
        _gsubFeatureLookups = gsubFeatureLookups ?? new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        _gsubScriptFeatures = gsubScriptFeatures ?? new Dictionary<string, Dictionary<string, ushort[]>>(StringComparer.Ordinal);
        _gposLookups = gposLookups ?? [];
        _gposFeatureLookups = gposFeatureLookups ?? new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        _gposScriptFeatures = gposScriptFeatures ?? new Dictionary<string, Dictionary<string, ushort[]>>(StringComparer.Ordinal);
        HasContextualGsubLookups = Array.Exists(_gsubLookups, static l => l.LookupType is 5 or 6 or 8);
        HasContextualGposLookups = Array.Exists(_gposLookups, static l => l.LookupType is 7 or 8);
        HasGposKernLookups = _gposLookups.Length > 0 && (_gposFeatureLookups.ContainsKey("kern") || AnyScriptHasFeature(_gposScriptFeatures, "kern"));
        HasArabicGsubJoining = _gsubLookups.Length > 0 &&
                               TryGetScriptMap(_gsubScriptFeatures, "arab", out Dictionary<string, ushort[]>? arabMap) &&
                               (arabMap.ContainsKey("init") || arabMap.ContainsKey("medi") || arabMap.ContainsKey("fina") || arabMap.ContainsKey("isol"));
    }

    public OpenTypeGdefTable Gdef { get; }
    public int GsubLookupCount => _gsubLookups.Length;
    public int GposLookupCount => _gposLookups.Length;
    public bool HasContextualGsubLookups { get; }
    public bool HasContextualGposLookups { get; }
    internal bool HasGposKernLookups { get; }
    internal bool HasArabicGsubJoining { get; }

    internal bool HasGsubFeature(string tag)
        => _gsubFeatureLookups.ContainsKey(tag) || AnyScriptHasFeature(_gsubScriptFeatures, tag);

    private static bool AnyScriptHasFeature(IReadOnlyDictionary<string, Dictionary<string, ushort[]>> scriptFeatures, string tag)
    {
        foreach (Dictionary<string, ushort[]> map in scriptFeatures.Values)
        {
            if (map.ContainsKey(tag)) return true;
        }
        return false;
    }

    private static bool TryGetScriptMap(
        IReadOnlyDictionary<string, Dictionary<string, ushort[]>> scriptFeatures,
        string scriptTag,
        out Dictionary<string, ushort[]> map)
    {
        if (scriptFeatures.TryGetValue(scriptTag, out Dictionary<string, ushort[]>? exact))
        {
            map = exact;
            return true;
        }
        map = null!;
        return false;
    }

    internal static string DetectOpenTypeScriptTag(ReadOnlySpan<int> codePoints)
    {
        for (int i = 0; i < codePoints.Length; i++)
        {
            int cp = codePoints[i];
            if (cp < 0x0370) continue;
            if (cp is (>= 0x0600 and <= 0x06FF) or (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF)) return "arab";
            if (cp is >= 0x0590 and <= 0x05FF) return "hebr";
            if (cp is >= 0x0900 and <= 0x097F) return "deva";
            if (cp is >= 0x0980 and <= 0x09FF) return "beng";
            if (cp is >= 0x0B80 and <= 0x0BFF) return "taml";
            if (cp is >= 0x0E00 and <= 0x0E7F) return "thai";
            if (cp is >= 0x0E80 and <= 0x0EFF) return "lao ";
            if (cp is >= 0x1780 and <= 0x17FF) return "khmr";
            if (cp is >= 0x1000 and <= 0x109F) return "mymr";
            if (cp is >= 0x0400 and <= 0x052F) return "cyrl";
            if (cp is (>= 0x0370 and <= 0x03FF) or (>= 0x1F00 and <= 0x1FFF)) return "grek";
            if (cp is (>= 0x2E80 and <= 0x9FFF) or (>= 0xAC00 and <= 0xD7AF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x3FFFF)) return "hani";
        }
        return "latn";
    }

    public bool HasAnyGsubSubstitutions =>
        _gsubSingle.Count > 0 || _gsubMultiple.Count > 0 || _gsubAlternate.Count > 0 || _gsubLigatures.Count > 0;
    public bool HasAnyMultipleSubstitutions => _gsubMultiple.Count > 0;
    public bool HasAnyLigatureSubstitutions => _gsubLigatures.Count > 0;
    public bool HasAnyMarkOffsets => _markToBaseOffsets.Count > 0 || _markToMarkOffsets.Count > 0;
    public bool HasAnyMarkToMarkOffsets => _markToMarkOffsets.Count > 0;
    public bool HasPairKerning => _pairKerning.Count > 0;

    public bool TrySubstituteGid(string featureTag, ushort glyphId, out ushort substitutedGlyphId)
    {
        if (_gsubSingle.TryGetValue(featureTag, out Dictionary<ushort, ushort>? map) &&
            map.TryGetValue(glyphId, out substitutedGlyphId))
        {
            return true;
        }
        substitutedGlyphId = glyphId;
        return false;
    }

    public bool TrySubstituteMultiple(string featureTag, ushort glyphId, out ushort[] decomposedGlyphIds)
    {
        if (_gsubMultiple.TryGetValue(featureTag, out Dictionary<ushort, ushort[]>? map) &&
            map.TryGetValue(glyphId, out ushort[]? seq) && seq.Length > 0)
        {
            decomposedGlyphIds = seq;
            return true;
        }
        decomposedGlyphIds = [];
        return false;
    }

    public bool TrySubstituteAlternate(string featureTag, ushort glyphId, int alternateIndex, out ushort substitutedGlyphId)
    {
        if (_gsubAlternate.TryGetValue(featureTag, out Dictionary<ushort, ushort[]>? map) &&
            map.TryGetValue(glyphId, out ushort[]? alts) && alts.Length > 0)
        {
            int idx = Math.Clamp(alternateIndex, 0, alts.Length - 1);
            substitutedGlyphId = alts[idx];
            return true;
        }
        substitutedGlyphId = glyphId;
        return false;
    }

    public bool TryMatchLigature(string featureTag, ReadOnlySpan<ushort> remainingGlyphs, out ushort ligatureGlyphId, out int consumedCount)
    {
        if (!remainingGlyphs.IsEmpty &&
            _gsubLigatures.TryGetValue(featureTag, out Dictionary<ushort, List<LigatureSubstitutionRule>>? byFirst) &&
            byFirst.TryGetValue(remainingGlyphs[0], out List<LigatureSubstitutionRule>? rules))
        {
            foreach (LigatureSubstitutionRule rule in rules)
            {
                int need = 1 + rule.Components.Length;
                if (remainingGlyphs.Length < need) continue;
                bool matched = true;
                for (int i = 0; i < rule.Components.Length; i++)
                {
                    if (remainingGlyphs[i + 1] != rule.Components[i]) { matched = false; break; }
                }
                if (matched)
                {
                    ligatureGlyphId = rule.LigatureGlyphId;
                    consumedCount = need;
                    return true;
                }
            }
        }
        ligatureGlyphId = 0;
        consumedCount = 0;
        return false;
    }

    public ushort ApplyFeatureChain(ushort glyphId, OpenTypeFeatures features)
    {
        ushort cur = glyphId;
        if ((features & OpenTypeFeatures.TabularNumbers) == OpenTypeFeatures.TabularNumbers && TrySubstituteGid("tnum", cur, out ushort tnum))
            cur = tnum;
        if ((features & OpenTypeFeatures.OldstyleFigures) == OpenTypeFeatures.OldstyleFigures && TrySubstituteGid("onum", cur, out ushort onum))
            cur = onum;
        if ((features & OpenTypeFeatures.SlashedZero) == OpenTypeFeatures.SlashedZero && TrySubstituteGid("zero", cur, out ushort zero))
            cur = zero;
        if ((features & OpenTypeFeatures.SmallCaps) == OpenTypeFeatures.SmallCaps && TrySubstituteGid("smcp", cur, out ushort smcp))
            cur = smcp;
        if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping)
        {
            if (TrySubstituteGid("ccmp", cur, out ushort ccmp)) cur = ccmp;
            if (TrySubstituteGid("abvs", cur, out ushort abvs)) cur = abvs;
            if (TrySubstituteGid("blws", cur, out ushort blws)) cur = blws;
        }
        return cur;
    }

    public List<SubstitutedGlyphEntry> ApplySequenceSubstitutions(
        IReadOnlyList<int> codePoints,
        IReadOnlyList<ushort> rawGids,
        OpenTypeFeatures features,
        bool enableStandardLigatures = true)
    {
        if (_gsubLookups.Length > 0 && (_gsubFeatureLookups.Count > 0 || _gsubScriptFeatures.Count > 0))
        {
            var buf = new List<SubstitutedGlyphEntry>(rawGids.Count);
            int[] cpsArr = new int[codePoints.Count];
            for (int i = 0; i < codePoints.Count; i++) cpsArr[i] = codePoints[i];
            for (int i = 0; i < rawGids.Count; i++)
                buf.Add(new SubstitutedGlyphEntry(rawGids[i], i < codePoints.Count ? codePoints[i] : 0));
            string scriptTag = DetectOpenTypeScriptTag(cpsArr);
            ApplyArabicGsubPositionalIfNeeded(buf, scriptTag);
            ushort[] active = GetOrComputeGsubLookups(scriptTag, features, enableStandardLigatures);
            OpenTypeContextualEngine.ApplyGsubLookups(buf, _gsubLookups, active, Gdef);
            return buf;
        }

        var seq = new List<SubstitutedGlyphEntry>(rawGids.Count);
        for (int i = 0; i < rawGids.Count; i++)
        {
            ushort gid = features != OpenTypeFeatures.None ? ApplyFeatureChain(rawGids[i], features) : rawGids[i];
            if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping &&
                (TrySubstituteMultiple("ccmp", gid, out ushort[] mult) ||
                 TrySubstituteMultiple("abvs", gid, out mult) ||
                 TrySubstituteMultiple("blws", gid, out mult)) &&
                mult.Length > 0)
            {
                for (int m = 0; m < mult.Length; m++)
                    seq.Add(new SubstitutedGlyphEntry(mult[m], m == 0 ? codePoints[i] : 0));
            }
            else
            {
                seq.Add(new SubstitutedGlyphEntry(gid, codePoints[i]));
            }
        }

        if (_gsubLigatures.Count == 0 || seq.Count <= 1) return seq;
        if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping)
        {
            ApplyLigatureTag(seq, "rlig");
            ApplyLigatureTag(seq, "akhn");
            ApplyLigatureTag(seq, "half");
            ApplyLigatureTag(seq, "cjct");
        }
        if (enableStandardLigatures || (features & OpenTypeFeatures.Ligatures) == OpenTypeFeatures.Ligatures)
        {
            ApplyLigatureTag(seq, "liga");
            ApplyLigatureTag(seq, "clig");
        }
        if ((features & OpenTypeFeatures.DiscretionaryLigatures) == OpenTypeFeatures.DiscretionaryLigatures)
        {
            ApplyLigatureTag(seq, "dlig");
        }
        return seq;
    }

    /// <summary>執行完整 GSUB (1–8) 語境替換與 GPOS (1–8) 語境定位，輸出已整形之字形座標串。</summary>
    public List<ShapedGlyph> ShapeGlyphRun(
        IReadOnlyList<int> codePoints,
        IReadOnlyList<ushort> rawGids,
        OpenTypeFeatures features,
        bool enableStandardLigatures = true)
    {
        List<SubstitutedGlyphEntry> sub = ApplySequenceSubstitutions(codePoints, rawGids, features, enableStandardLigatures);
        var shaped = new List<ShapedGlyph>(sub.Count);
        for (int i = 0; i < sub.Count; i++)
            shaped.Add(new ShapedGlyph(sub[i].GlyphId, sub[i].SourceCodePoint, i, 0, 0, 0, 0, 0, sub[i].LigatureComponent));

        if (_gposLookups.Length > 0 && (_gposFeatureLookups.Count > 0 || _gposScriptFeatures.Count > 0))
        {
            int[] cpsArr = new int[codePoints.Count];
            for (int i = 0; i < codePoints.Count; i++) cpsArr[i] = codePoints[i];
            string scriptTag = DetectOpenTypeScriptTag(cpsArr);
            ushort[] activePos = GetOrComputeGposLookups(scriptTag, features);
            OpenTypeContextualEngine.ApplyGposLookups(shaped, _gposLookups, activePos, Gdef);
        }
        return shaped;
    }

    internal void ShapeGlyphRunInto(
        ReadOnlySpan<int> codePoints,
        ReadOnlySpan<ushort> rawGids,
        OpenTypeFeatures features,
        List<SubstitutedGlyphEntry> subScratch,
        List<ShapedGlyph> shapedOut,
        bool enableStandardLigatures = true,
        ushort[]? advanceWidthsDesignUnits = null)
    {
        subScratch.Clear();
        shapedOut.Clear();
        string scriptTag = DetectOpenTypeScriptTag(codePoints);

        if (_gsubLookups.Length > 0 && (_gsubFeatureLookups.Count > 0 || _gsubScriptFeatures.Count > 0))
        {
            for (int i = 0; i < rawGids.Length; i++)
                subScratch.Add(new SubstitutedGlyphEntry(rawGids[i], i < codePoints.Length ? codePoints[i] : 0));
            ApplyArabicGsubPositionalIfNeeded(subScratch, scriptTag);
            ushort[] active = GetOrComputeGsubLookups(scriptTag, features, enableStandardLigatures);
            if (active.Length > 0)
            {
                OpenTypeContextualEngine.ApplyGsubLookups(subScratch, _gsubLookups, active, Gdef);
            }
        }
        else
        {
            for (int i = 0; i < rawGids.Length; i++)
            {
                ushort gid = features != OpenTypeFeatures.None ? ApplyFeatureChain(rawGids[i], features) : rawGids[i];
                if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping &&
                    (TrySubstituteMultiple("ccmp", gid, out ushort[] mult) ||
                     TrySubstituteMultiple("abvs", gid, out mult) ||
                     TrySubstituteMultiple("blws", gid, out mult)) &&
                    mult.Length > 0)
                {
                    for (int m = 0; m < mult.Length; m++)
                        subScratch.Add(new SubstitutedGlyphEntry(mult[m], m == 0 ? codePoints[i] : 0));
                }
                else
                {
                    subScratch.Add(new SubstitutedGlyphEntry(gid, codePoints[i]));
                }
            }

            if (_gsubLigatures.Count > 0 && subScratch.Count > 1)
            {
                if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping)
                {
                    ApplyLigatureTag(subScratch, "rlig");
                    ApplyLigatureTag(subScratch, "akhn");
                    ApplyLigatureTag(subScratch, "half");
                    ApplyLigatureTag(subScratch, "cjct");
                }
                if (enableStandardLigatures || (features & OpenTypeFeatures.Ligatures) == OpenTypeFeatures.Ligatures)
                {
                    ApplyLigatureTag(subScratch, "liga");
                    ApplyLigatureTag(subScratch, "clig");
                }
                if ((features & OpenTypeFeatures.DiscretionaryLigatures) == OpenTypeFeatures.DiscretionaryLigatures)
                {
                    ApplyLigatureTag(subScratch, "dlig");
                }
            }
        }

        for (int i = 0; i < subScratch.Count; i++)
            shapedOut.Add(new ShapedGlyph(subScratch[i].GlyphId, subScratch[i].SourceCodePoint, i, 0, 0, 0, 0, 0, subScratch[i].LigatureComponent));

        if (_gposLookups.Length > 0 && (_gposFeatureLookups.Count > 0 || _gposScriptFeatures.Count > 0))
        {
            ushort[] activePos = GetOrComputeGposLookups(scriptTag, features);
            if (activePos.Length > 0)
            {
                OpenTypeContextualEngine.ApplyGposLookups(shapedOut, _gposLookups, activePos, Gdef, advanceWidthsDesignUnits);
            }
        }
    }

    private void ApplyArabicGsubPositionalIfNeeded(List<SubstitutedGlyphEntry> buf, string scriptTag)
    {
        if (!HasArabicGsubJoining || !string.Equals(scriptTag, "arab", StringComparison.Ordinal) || buf.Count == 0)
            return;
        if (!TryGetScriptMap(_gsubScriptFeatures, "arab", out Dictionary<string, ushort[]>? arabMap))
            return;

        for (int i = 0; i < buf.Count; i++)
        {
            int cp = buf[i].SourceCodePoint;
            if (!BiDiShapingEngine.TryGetArabicJoining(cp, out bool selfJoinsLeft, out bool selfJoinsRight))
                continue;

            bool prevJoinsRight = false;
            if (selfJoinsLeft)
            {
                for (int p = i - 1; p >= 0; p--)
                {
                    int pcp = buf[p].SourceCodePoint;
                    if (BiDiShapingEngine.IsArabicTransparent(pcp)) continue;
                    if (BiDiShapingEngine.TryGetArabicJoining(pcp, out _, out bool pRight) && pRight)
                        prevJoinsRight = true;
                    break;
                }
            }

            bool nextJoinsLeft = false;
            if (selfJoinsRight)
            {
                for (int n = i + 1; n < buf.Count; n++)
                {
                    int ncp = buf[n].SourceCodePoint;
                    if (BiDiShapingEngine.IsArabicTransparent(ncp)) continue;
                    if (BiDiShapingEngine.TryGetArabicJoining(ncp, out bool nLeft, out _) && nLeft)
                        nextJoinsLeft = true;
                    break;
                }
            }

            string formTag = (prevJoinsRight, nextJoinsLeft) switch
            {
                (true, true) => "medi",
                (true, false) => "fina",
                (false, true) => "init",
                (false, false) => "isol"
            };
            if (!arabMap.TryGetValue(formTag, out ushort[]? formLookups)) continue;

            for (int li = 0; li < formLookups.Length; li++)
            {
                ushort lIdx = formLookups[li];
                if (lIdx >= _gsubLookups.Length) continue;
                GsubLookup lookup = _gsubLookups[lIdx];
                for (int si = 0; si < lookup.Subtables.Count; si++)
                {
                    if (lookup.Subtables[si] is GsubSingleSubtable single &&
                        single.Map.TryGetValue(buf[i].GlyphId, out ushort subGid))
                    {
                        buf[i] = buf[i] with { GlyphId = subGid };
                        goto NextGlyph;
                    }
                }
            }
        NextGlyph:;
        }
    }

    private IReadOnlyDictionary<string, ushort[]> ResolveScriptFeatureMap(
        IReadOnlyDictionary<string, Dictionary<string, ushort[]>> scriptFeatures,
        IReadOnlyDictionary<string, ushort[]> defaultFeatures,
        string scriptTag)
    {
        if (scriptFeatures.Count == 0) return defaultFeatures;
        string? v2Tag = scriptTag switch
        {
            "deva" => "dev2",
            "beng" => "bng2",
            "taml" => "tml2",
            "mymr" => "mym2",
            _ => null
        };
        if (v2Tag is not null && scriptFeatures.TryGetValue(v2Tag, out Dictionary<string, ushort[]>? v2Map))
            return v2Map;
        if (scriptFeatures.TryGetValue(scriptTag, out Dictionary<string, ushort[]>? exactMap))
            return exactMap;
        if (scriptFeatures.TryGetValue("DFLT", out Dictionary<string, ushort[]>? dfltMap))
            return dfltMap;
        return defaultFeatures;
    }

    private ushort[] GetOrComputeGsubLookups(string scriptTag, OpenTypeFeatures features, bool enableStandardLigatures)
    {
        int key = ((int)features << 1) | (enableStandardLigatures ? 1 : 0);
        var cacheKey = (scriptTag, key);
        if (_gsubActiveLookupCache.TryGetValue(cacheKey, out ushort[]? cached))
            return cached;
        return _gsubActiveLookupCache.GetOrAdd(cacheKey, static (ck, self) =>
        {
            var f = (OpenTypeFeatures)(ck.Key >> 1);
            bool stdLiga = (ck.Key & 1) != 0;
            IReadOnlyDictionary<string, ushort[]> featMap = self.ResolveScriptFeatureMap(self._gsubScriptFeatures, self._gsubFeatureLookups, ck.Script);
            return [.. CollectSortedLookupIndices(featMap, CollectGsubFeatureTags(f, stdLiga))];
        }, this);
    }

    private ushort[] GetOrComputeGposLookups(string scriptTag, OpenTypeFeatures features)
    {
        var cacheKey = (scriptTag, (int)features);
        if (_gposActiveLookupCache.TryGetValue(cacheKey, out ushort[]? cached))
            return cached;
        return _gposActiveLookupCache.GetOrAdd(cacheKey, static (ck, self) =>
        {
            IReadOnlyDictionary<string, ushort[]> featMap = self.ResolveScriptFeatureMap(self._gposScriptFeatures, self._gposFeatureLookups, ck.Script);
            return [.. CollectSortedLookupIndices(featMap, CollectGposFeatureTags((OpenTypeFeatures)ck.Key))];
        }, this);
    }

    private static string[] CollectGsubFeatureTags(OpenTypeFeatures features, bool enableStandardLigatures)
    {
        var tags = new List<string>(24) { "locl", "ccmp", "rclt" };
        if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping)
        {
            tags.AddRange(["nukt", "akhn", "rphf", "rkrf", "pref", "blwf", "abvf", "half", "pstf", "vatu", "cjct", "cfar", "pres", "abvs", "blws", "psts", "haln", "rlig"]);
        }
        if (enableStandardLigatures || (features & OpenTypeFeatures.Ligatures) == OpenTypeFeatures.Ligatures)
        {
            tags.AddRange(["calt", "liga", "clig"]);
        }
        if ((features & OpenTypeFeatures.DiscretionaryLigatures) == OpenTypeFeatures.DiscretionaryLigatures) tags.Add("dlig");
        if ((features & OpenTypeFeatures.TabularNumbers) == OpenTypeFeatures.TabularNumbers) tags.Add("tnum");
        if ((features & OpenTypeFeatures.SmallCaps) == OpenTypeFeatures.SmallCaps) tags.Add("smcp");
        if ((features & OpenTypeFeatures.OldstyleFigures) == OpenTypeFeatures.OldstyleFigures) tags.Add("onum");
        if ((features & OpenTypeFeatures.SlashedZero) == OpenTypeFeatures.SlashedZero) tags.Add("zero");
        return [.. tags];
    }

    private static string[] CollectGposFeatureTags(OpenTypeFeatures features)
    {
        var tags = new List<string>(8);
        if ((features & OpenTypeFeatures.PairKerning) == OpenTypeFeatures.PairKerning) tags.Add("kern");
        if ((features & OpenTypeFeatures.ComplexScriptShaping) == OpenTypeFeatures.ComplexScriptShaping) tags.AddRange(["dist", "abvm", "blwm", "curs"]);
        if ((features & OpenTypeFeatures.MarkPositioning) == OpenTypeFeatures.MarkPositioning) tags.Add("mark");
        if ((features & OpenTypeFeatures.MarkToMark) == OpenTypeFeatures.MarkToMark) tags.Add("mkmk");
        return [.. tags];
    }

    private static List<ushort> CollectSortedLookupIndices(IReadOnlyDictionary<string, ushort[]> featureMap, string[] tags)
    {
        var set = new SortedSet<ushort>();
        foreach (string tag in tags)
        {
            if (featureMap.TryGetValue(tag, out ushort[]? idxs))
                foreach (ushort idx in idxs) set.Add(idx);
        }
        return [.. set];
    }

    private void ApplyLigatureTag(List<SubstitutedGlyphEntry> seq, string tag)
    {
        if (!_gsubLigatures.TryGetValue(tag, out Dictionary<ushort, List<LigatureSubstitutionRule>>? byFirst))
            return;

        for (int i = 0; i < seq.Count - 1;)
        {
            if (!byFirst.TryGetValue(seq[i].GlyphId, out List<LigatureSubstitutionRule>? candidates)) { i++; continue; }
            bool matched = false;
            foreach (LigatureSubstitutionRule rule in candidates)
            {
                if (i + rule.Components.Length >= seq.Count) continue;
                bool ok = true;
                for (int t = 0; t < rule.Components.Length; t++)
                {
                    if (seq[i + 1 + t].GlyphId != rule.Components[t]) { ok = false; break; }
                }
                if (ok)
                {
                    int cp = seq[i].SourceCodePoint;
                    seq.RemoveRange(i + 1, rule.Components.Length);
                    seq[i] = new SubstitutedGlyphEntry(rule.LigatureGlyphId, cp);
                    matched = true;
                    break;
                }
            }
            if (!matched) i++;
        }
    }

    public bool TryGetPairKerning(ushort leftGlyphId, ushort rightGlyphId, out short xAdvanceDeltaDesignUnits)
    {
        uint key = ((uint)leftGlyphId << 16) | rightGlyphId;
        return _pairKerning.TryGetValue(key, out xAdvanceDeltaDesignUnits);
    }

    public bool TryGetMarkOffset(ushort baseGlyphId, ushort markGlyphId, out short dxDesignUnits, out short dyDesignUnits)
    {
        uint key = ((uint)baseGlyphId << 16) | markGlyphId;
        if (_markToBaseOffsets.TryGetValue(key, out (short Dx, short Dy) delta))
        {
            dxDesignUnits = delta.Dx;
            dyDesignUnits = delta.Dy;
            return true;
        }
        dxDesignUnits = 0;
        dyDesignUnits = 0;
        return false;
    }

    public bool TryGetMarkToMarkOffset(ushort baseMarkGlyphId, ushort attachedMarkGlyphId, out short dxDesignUnits, out short dyDesignUnits)
    {
        uint key = ((uint)baseMarkGlyphId << 16) | attachedMarkGlyphId;
        if (_markToMarkOffsets.TryGetValue(key, out (short Dx, short Dy) delta))
        {
            dxDesignUnits = delta.Dx;
            dyDesignUnits = delta.Dy;
            return true;
        }
        dxDesignUnits = 0;
        dyDesignUnits = 0;
        return false;
    }

    internal void PopulateDefaultAsciiGsubMasks(
        ushort[] asciiGlyphIds,
        int numGlyphs,
        ref ulong uncondLo,
        ref ulong uncondHi,
        ref ulong ligaFirstLo,
        ref ulong ligaFirstHi,
        ref ulong ligaSecondLo,
        ref ulong ligaSecondHi,
        out ulong[]? defaultGsubGlyphBitset,
        out bool defaultGsubMatchAll)
    {
        ulong[] bitset = numGlyphs > 0 ? new ulong[(numGlyphs + 63) >> 6] : [];
        defaultGsubGlyphBitset = bitset;
        defaultGsubMatchAll = false;

        static void SetBit(ref ulong lo, ref ulong hi, int cp)
        {
            if (cp < 64) lo |= 1UL << cp;
            else hi |= 1UL << (cp - 64);
        }

        static void SetGid(ulong[] bs, ushort g)
        {
            int word = g >> 6;
            if ((uint)word < (uint)bs.Length)
            {
                bs[word] |= 1UL << (g & 63);
            }
        }

        static void AddCoveragesToBitset(OpenTypeCoverage[]? covs, ulong[] bs)
        {
            if (covs is null) return;
            for (int i = 0; i < covs.Length; i++) covs[i].AddToBitset(bs);
        }

        static bool CoverageHasAnyAscii(OpenTypeCoverage cov, ushort[] asciiGids)
        {
            for (int cp = 0x20; cp < 0x7F; cp++)
            {
                ushort g = asciiGids[cp];
                if (g != 0 && cov.Contains(g)) return true;
            }
            return false;
        }

        static bool AllCoveragesHaveAnyAscii(OpenTypeCoverage[]? covs, ushort[] asciiGids)
        {
            if (covs is null) return true;
            for (int i = 0; i < covs.Length; i++)
            {
                if (!CoverageHasAnyAscii(covs[i], asciiGids)) return false;
            }
            return true;
        }

        static bool ContainsAsciiGid(ushort[] asciiGids, ushort gid)
        {
            if (gid == 0) return false;
            for (int cp = 0x20; cp < 0x7F; cp++)
            {
                if (asciiGids[cp] == gid) return true;
            }
            return false;
        }

        static bool AllGlyphsInAscii(ushort[]? glyphs, ushort[] asciiGids)
        {
            if (glyphs is null) return true;
            for (int i = 0; i < glyphs.Length; i++)
            {
                if (!ContainsAsciiGid(asciiGids, glyphs[i])) return false;
            }
            return true;
        }

        // Mark-classified ASCII glyphs must go through full shaping
        for (int cp = 0x20; cp < 0x7F; cp++)
        {
            ushort gid = asciiGlyphIds[cp];
            if (gid != 0 && Gdef.GetGlyphClass(gid) == GdefGlyphClass.Mark)
            {
                SetBit(ref uncondLo, ref uncondHi, cp);
            }
        }

        if (_gsubLookups.Length > 0 && (_gsubFeatureLookups.Count > 0 || _gsubScriptFeatures.Count > 0))
        {
            ushort[] active = GetOrComputeGsubLookups("latn", OpenTypeFeatures.None, enableStandardLigatures: true);
            for (int a = 0; a < active.Length; a++)
            {
                ushort idx = active[a];
                if (idx >= _gsubLookups.Length) continue;
                GsubLookup lookup = _gsubLookups[idx];
                ref readonly GlyphDigest digest = ref lookup.GetDigest();
                for (int si = 0; si < lookup.Subtables.Count; si++)
                {
                    switch (lookup.Subtables[si])
                    {
                        case GsubLigatureSubtable lig:
                            foreach (KeyValuePair<ushort, List<LigatureSubstitutionRule>> kv in lig.Map)
                            {
                                SetGid(bitset, kv.Key);
                                List<LigatureSubstitutionRule> rules = kv.Value;
                                for (int r = 0; r < rules.Count; r++)
                                {
                                    ushort[] comps = rules[r].Components;
                                    for (int c = 0; c < comps.Length; c++) SetGid(bitset, comps[c]);
                                }
                            }
                            for (int cp = 0x20; cp < 0x7F; cp++)
                            {
                                ushort g1 = asciiGlyphIds[cp];
                                if (g1 != 0 && lig.Map.TryGetValue(g1, out List<LigatureSubstitutionRule>? rules))
                                {
                                    SetBit(ref ligaFirstLo, ref ligaFirstHi, cp);
                                    for (int r = 0; r < rules.Count; r++)
                                    {
                                        if (rules[r].Components.Length == 0) continue;
                                        ushort secondGid = rules[r].Components[0];
                                        for (int cp2 = 0x20; cp2 < 0x7F; cp2++)
                                        {
                                            if (asciiGlyphIds[cp2] == secondGid)
                                            {
                                                SetBit(ref ligaSecondLo, ref ligaSecondHi, cp2);
                                            }
                                        }
                                    }
                                }
                            }
                            break;

                        case GsubSingleSubtable single:
                            foreach (ushort k in single.Map.Keys) SetGid(bitset, k);
                            for (int cp = 0x20; cp < 0x7F; cp++)
                            {
                                ushort g = asciiGlyphIds[cp];
                                if (g != 0 && single.Map.ContainsKey(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                            }
                            break;

                        case GsubMultipleSubtable mult:
                            foreach (ushort k in mult.Map.Keys) SetGid(bitset, k);
                            for (int cp = 0x20; cp < 0x7F; cp++)
                            {
                                ushort g = asciiGlyphIds[cp];
                                if (g != 0 && mult.Map.ContainsKey(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                            }
                            break;

                        case GsubAlternateSubtable alt:
                            foreach (ushort k in alt.Map.Keys) SetGid(bitset, k);
                            for (int cp = 0x20; cp < 0x7F; cp++)
                            {
                                ushort g = asciiGlyphIds[cp];
                                if (g != 0 && alt.Map.ContainsKey(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                            }
                            break;

                        case GsubChainingContextSubtable chain:
                            if (chain.Format == 3 && chain.InputCoverages is { Length: > 0 } inCovs)
                            {
                                AddCoveragesToBitset(chain.BacktrackCoverages, bitset);
                                AddCoveragesToBitset(inCovs, bitset);
                                AddCoveragesToBitset(chain.LookaheadCoverages, bitset);
                                if (AllCoveragesHaveAnyAscii(chain.BacktrackCoverages, asciiGlyphIds) &&
                                    AllCoveragesHaveAnyAscii(inCovs, asciiGlyphIds) &&
                                    AllCoveragesHaveAnyAscii(chain.LookaheadCoverages, asciiGlyphIds))
                                {
                                    for (int cp = 0x20; cp < 0x7F; cp++)
                                    {
                                        ushort g = asciiGlyphIds[cp];
                                        if (g != 0 && inCovs[0].Contains(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                                    }
                                }
                            }
                            else if (chain.Format == 1 && chain.GlyphRules is not null)
                            {
                                foreach (KeyValuePair<ushort, List<GsubChainRule>> kv in chain.GlyphRules)
                                {
                                    SetGid(bitset, kv.Key);
                                    bool anyAllAscii = false;
                                    for (int r = 0; r < kv.Value.Count; r++)
                                    {
                                        GsubChainRule rule = kv.Value[r];
                                        for (int j = 0; j < rule.Backtrack.Length; j++) SetGid(bitset, rule.Backtrack[j]);
                                        for (int j = 0; j < rule.InputRest.Length; j++) SetGid(bitset, rule.InputRest[j]);
                                        for (int j = 0; j < rule.Lookahead.Length; j++) SetGid(bitset, rule.Lookahead[j]);
                                        if (!anyAllAscii &&
                                            AllGlyphsInAscii(rule.Backtrack, asciiGlyphIds) &&
                                            AllGlyphsInAscii(rule.InputRest, asciiGlyphIds) &&
                                            AllGlyphsInAscii(rule.Lookahead, asciiGlyphIds))
                                        {
                                            anyAllAscii = true;
                                        }
                                    }
                                    if (anyAllAscii)
                                    {
                                        for (int cp = 0x20; cp < 0x7F; cp++)
                                        {
                                            if (asciiGlyphIds[cp] == kv.Key) SetBit(ref uncondLo, ref uncondHi, cp);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                defaultGsubMatchAll = true;
                                for (int cp = 0x20; cp < 0x7F; cp++)
                                {
                                    ushort g = asciiGlyphIds[cp];
                                    if (g != 0 && digest.MightMatchGlyph(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                                }
                            }
                            break;

                        case GsubContextSubtable ctx:
                            if (ctx.Format == 3 && ctx.InputCoverages is { Length: > 0 } ctxInCovs)
                            {
                                AddCoveragesToBitset(ctxInCovs, bitset);
                                if (AllCoveragesHaveAnyAscii(ctxInCovs, asciiGlyphIds))
                                {
                                    for (int cp = 0x20; cp < 0x7F; cp++)
                                    {
                                        ushort g = asciiGlyphIds[cp];
                                        if (g != 0 && ctxInCovs[0].Contains(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                                    }
                                }
                            }
                            else if (ctx.Format == 1 && ctx.GlyphRules is not null)
                            {
                                foreach (KeyValuePair<ushort, List<GsubContextRule>> kv in ctx.GlyphRules)
                                {
                                    SetGid(bitset, kv.Key);
                                    bool anyAllAscii = false;
                                    for (int r = 0; r < kv.Value.Count; r++)
                                    {
                                        ushort[] seq = kv.Value[r].InputSequence;
                                        for (int j = 0; j < seq.Length; j++) SetGid(bitset, seq[j]);
                                        if (!anyAllAscii && AllGlyphsInAscii(seq, asciiGlyphIds)) anyAllAscii = true;
                                    }
                                    if (anyAllAscii)
                                    {
                                        for (int cp = 0x20; cp < 0x7F; cp++)
                                        {
                                            if (asciiGlyphIds[cp] == kv.Key) SetBit(ref uncondLo, ref uncondHi, cp);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                defaultGsubMatchAll = true;
                                for (int cp = 0x20; cp < 0x7F; cp++)
                                {
                                    ushort g = asciiGlyphIds[cp];
                                    if (g != 0 && digest.MightMatchGlyph(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                                }
                            }
                            break;

                        case GsubReverseChainSingleSubtable rev:
                            rev.Coverage.AddToBitset(bitset);
                            AddCoveragesToBitset(rev.BacktrackCoverages, bitset);
                            AddCoveragesToBitset(rev.LookaheadCoverages, bitset);
                            if (CoverageHasAnyAscii(rev.Coverage, asciiGlyphIds) &&
                                AllCoveragesHaveAnyAscii(rev.BacktrackCoverages, asciiGlyphIds) &&
                                AllCoveragesHaveAnyAscii(rev.LookaheadCoverages, asciiGlyphIds))
                            {
                                for (int cp = 0x20; cp < 0x7F; cp++)
                                {
                                    ushort g = asciiGlyphIds[cp];
                                    if (g != 0 && rev.Coverage.Contains(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                                }
                            }
                            break;

                        default:
                            defaultGsubMatchAll = true;
                            for (int cp = 0x20; cp < 0x7F; cp++)
                            {
                                ushort g = asciiGlyphIds[cp];
                                if (g != 0 && digest.MightMatchGlyph(g)) SetBit(ref uncondLo, ref uncondHi, cp);
                            }
                            break;
                    }
                }
            }
            if (defaultGsubMatchAll)
            {
                defaultGsubGlyphBitset = null;
            }
            return;
        }

        // Legacy ligature map fallback (when full GSUB lookups are absent)
        foreach (string tag in new[] { "liga", "clig" })
        {
            if (!_gsubLigatures.TryGetValue(tag, out Dictionary<ushort, List<LigatureSubstitutionRule>>? byFirst)) continue;
            foreach (KeyValuePair<ushort, List<LigatureSubstitutionRule>> kv in byFirst)
            {
                SetGid(bitset, kv.Key);
                for (int r = 0; r < kv.Value.Count; r++)
                {
                    ushort[] comps = kv.Value[r].Components;
                    for (int c = 0; c < comps.Length; c++) SetGid(bitset, comps[c]);
                }
            }
            for (int cp = 0x20; cp < 0x7F; cp++)
            {
                ushort g1 = asciiGlyphIds[cp];
                if (g1 != 0 && byFirst.TryGetValue(g1, out List<LigatureSubstitutionRule>? rules))
                {
                    SetBit(ref ligaFirstLo, ref ligaFirstHi, cp);
                    for (int r = 0; r < rules.Count; r++)
                    {
                        if (rules[r].Components.Length == 0) continue;
                        ushort secondGid = rules[r].Components[0];
                        for (int cp2 = 0x20; cp2 < 0x7F; cp2++)
                        {
                            if (asciiGlyphIds[cp2] == secondGid) SetBit(ref ligaSecondLo, ref ligaSecondHi, cp2);
                        }
                    }
                }
            }
        }
    }
}

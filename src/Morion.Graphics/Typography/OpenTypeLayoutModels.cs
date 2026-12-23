using System.Threading;

namespace Morion.Graphics.Typography;

public enum GdefGlyphClass : byte
{
    Unclassified = 0,
    Base = 1,
    Ligature = 2,
    Mark = 3,
    Component = 4
}

public readonly record struct SequenceLookupRecord(ushort SequenceIndex, ushort LookupListIndex);

public readonly record struct GposValueRecord(short XPlacement, short YPlacement, short XAdvance, short YAdvance)
{
    public static GposValueRecord Zero => default;
    public bool IsZero => XPlacement == 0 && YPlacement == 0 && XAdvance == 0 && YAdvance == 0;
}

public readonly record struct ShapedGlyph(
    ushort GlyphId,
    int SourceCodePoint,
    int Cluster,
    short XPlacement,
    short YPlacement,
    short XAdvance,
    short YAdvance,
    short AttachOffset = 0,
    byte LigatureComponent = 0);

public struct GlyphDigest
{
    public ulong D0, D1, D2, D3;
    public ushort MinGid, MaxGid;
    public bool HasAny;
    public bool MatchAll;

    public void AddGlyph(ushort gid)
    {
        if (!HasAny)
        {
            MinGid = MaxGid = gid;
            HasAny = true;
        }
        else
        {
            if (gid < MinGid) MinGid = gid;
            if (gid > MaxGid) MaxGid = gid;
        }

        int bit = gid & 255;
        ulong mask = 1UL << (bit & 63);
        switch (bit >> 6)
        {
            case 0: D0 |= mask; break;
            case 1: D1 |= mask; break;
            case 2: D2 |= mask; break;
            default: D3 |= mask; break;
        }
    }

    public void AddRange(ushort startGid, ushort endGid)
    {
        if (endGid < startGid) return;
        if (!HasAny)
        {
            MinGid = startGid;
            MaxGid = endGid;
            HasAny = true;
        }
        else
        {
            if (startGid < MinGid) MinGid = startGid;
            if (endGid > MaxGid) MaxGid = endGid;
        }

        int span = endGid - startGid;
        if (span >= 255)
        {
            D0 = D1 = D2 = D3 = ulong.MaxValue;
            return;
        }

        for (int g = startGid; g <= endGid; g++)
        {
            int bit = g & 255;
            ulong mask = 1UL << (bit & 63);
            switch (bit >> 6)
            {
                case 0: D0 |= mask; break;
                case 1: D1 |= mask; break;
                case 2: D2 |= mask; break;
                default: D3 |= mask; break;
            }
        }
    }

    public readonly bool MightMatchGlyph(ushort gid)
    {
        if (MatchAll) return true;
        if (!HasAny || gid < MinGid || gid > MaxGid) return false;
        int bit = gid & 255;
        ulong word = (bit >> 6) switch
        {
            0 => D0,
            1 => D1,
            2 => D2,
            _ => D3
        };
        return (word & (1UL << (bit & 63))) != 0;
    }

    public readonly bool MightMatchBuffer(in GlyphDigest buf)
    {
        if (MatchAll) return true;
        if (!HasAny || !buf.HasAny) return false;
        if (MaxGid < buf.MinGid || MinGid > buf.MaxGid) return false;
        return ((D0 & buf.D0) | (D1 & buf.D1) | (D2 & buf.D2) | (D3 & buf.D3)) != 0;
    }

    internal void AddContextSubtable(GsubContextSubtable sub)
    {
        if (sub.Format == 1 && sub.GlyphRules is not null)
        {
            foreach (ushort k in sub.GlyphRules.Keys) AddGlyph(k);
        }
        else if (sub.Format == 2 && sub.Coverage is not null)
        {
            sub.Coverage.AddToDigest(ref this);
        }
        else if (sub.Format == 3 && sub.InputCoverages is { Length: > 0 })
        {
            sub.InputCoverages[0].AddToDigest(ref this);
        }
        else
        {
            MatchAll = true;
        }
    }

    internal void AddChainingContextSubtable(GsubChainingContextSubtable sub)
    {
        if (sub.Format == 1 && sub.GlyphRules is not null)
        {
            foreach (ushort k in sub.GlyphRules.Keys) AddGlyph(k);
        }
        else if (sub.Format == 2 && sub.Coverage is not null)
        {
            sub.Coverage.AddToDigest(ref this);
        }
        else if (sub.Format == 3 && sub.InputCoverages is { Length: > 0 })
        {
            sub.InputCoverages[0].AddToDigest(ref this);
        }
        else
        {
            MatchAll = true;
        }
    }
}

public sealed class OpenTypeCoverage
{
    private readonly ushort[] _singleGlyphs;
    private readonly (ushort Start, ushort End, ushort StartIndex)[] _ranges;
    private readonly bool _isFormat2;
    private readonly bool _isSorted;
    private readonly ushort _minGid;
    private readonly ushort _maxGid;

    public OpenTypeCoverage(ushort[] singleGlyphs)
    {
        _singleGlyphs = singleGlyphs;
        _ranges = [];
        _isFormat2 = false;
        if (singleGlyphs.Length == 0)
        {
            _isSorted = true;
            _minGid = ushort.MaxValue;
            _maxGid = 0;
            return;
        }

        ushort min = singleGlyphs[0];
        ushort max = singleGlyphs[0];
        bool sorted = true;
        for (int i = 1; i < singleGlyphs.Length; i++)
        {
            ushort g = singleGlyphs[i];
            if (g < singleGlyphs[i - 1]) sorted = false;
            if (g < min) min = g;
            if (g > max) max = g;
        }
        _isSorted = sorted;
        _minGid = min;
        _maxGid = max;
    }

    public OpenTypeCoverage((ushort Start, ushort End, ushort StartIndex)[] ranges)
    {
        _singleGlyphs = [];
        _ranges = ranges;
        _isFormat2 = true;
        _isSorted = true;
        if (ranges.Length == 0)
        {
            _minGid = ushort.MaxValue;
            _maxGid = 0;
            return;
        }

        ushort min = ushort.MaxValue;
        ushort max = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            if (ranges[i].Start < min) min = ranges[i].Start;
            if (ranges[i].End > max) max = ranges[i].End;
        }
        _minGid = min;
        _maxGid = max;
    }

    public bool IsEmpty => !_isFormat2 ? _singleGlyphs.Length == 0 : _ranges.Length == 0;

    public int GetIndex(ushort gid)
    {
        if (gid < _minGid || gid > _maxGid) return -1;

        if (!_isFormat2)
        {
            if (_isSorted)
            {
                int idx = Array.BinarySearch(_singleGlyphs, gid);
                return idx >= 0 ? idx : -1;
            }
            for (int i = 0; i < _singleGlyphs.Length; i++)
            {
                if (_singleGlyphs[i] == gid) return i;
            }
            return -1;
        }

        int lo = 0, hi = _ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            (ushort s, ushort e, ushort sIdx) = _ranges[mid];
            if (gid < s) hi = mid - 1;
            else if (gid > e) lo = mid + 1;
            else return sIdx + (gid - s);
        }
        return -1;
    }

    public bool Contains(ushort gid) => GetIndex(gid) >= 0;

    internal void AddToDigest(ref GlyphDigest digest)
    {
        if (!_isFormat2)
        {
            for (int i = 0; i < _singleGlyphs.Length; i++) digest.AddGlyph(_singleGlyphs[i]);
            return;
        }

        for (int i = 0; i < _ranges.Length; i++)
        {
            digest.AddRange(_ranges[i].Start, _ranges[i].End);
        }
    }

    internal void AddToBitset(ulong[] bitset)
    {
        if (bitset.Length == 0) return;
        if (!_isFormat2)
        {
            for (int i = 0; i < _singleGlyphs.Length; i++)
            {
                ushort g = _singleGlyphs[i];
                int word = g >> 6;
                if ((uint)word < (uint)bitset.Length)
                {
                    bitset[word] |= 1UL << (g & 63);
                }
            }
            return;
        }

        int maxGid = (bitset.Length << 6) - 1;
        for (int i = 0; i < _ranges.Length; i++)
        {
            int g = _ranges[i].Start;
            int end = Math.Min(_ranges[i].End, maxGid);
            for (; g <= end; g++)
            {
                bitset[g >> 6] |= 1UL << (g & 63);
            }
        }
    }
}

public sealed class OpenTypeClassDef
{
    private readonly ushort _startGlyph;
    private readonly ushort[] _arrayValues;
    private readonly (ushort Start, ushort End, ushort Class)[] _ranges;
    private readonly bool _isFormat2;

    public OpenTypeClassDef(ushort startGlyph, ushort[] arrayValues)
    {
        _startGlyph = startGlyph;
        _arrayValues = arrayValues;
        _ranges = [];
        _isFormat2 = false;
    }

    public OpenTypeClassDef((ushort Start, ushort End, ushort Class)[] ranges)
    {
        _startGlyph = 0;
        _arrayValues = [];
        _ranges = ranges;
        _isFormat2 = true;
    }

    public ushort GetClass(ushort gid)
    {
        if (!_isFormat2)
        {
            int idx = gid - _startGlyph;
            return (uint)idx < (uint)_arrayValues.Length ? _arrayValues[idx] : (ushort)0;
        }

        int lo = 0, hi = _ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            (ushort s, ushort e, ushort cls) = _ranges[mid];
            if (gid < s) hi = mid - 1;
            else if (gid > e) lo = mid + 1;
            else return cls;
        }
        return 0;
    }
}

public sealed class OpenTypeGdefTable
{
    public static readonly OpenTypeGdefTable Empty = new(null, null);

    public OpenTypeGdefTable(OpenTypeClassDef? glyphClassDef, OpenTypeClassDef? markAttachClassDef)
    {
        GlyphClassDef = glyphClassDef;
        MarkAttachClassDef = markAttachClassDef;
    }

    public OpenTypeClassDef? GlyphClassDef { get; }
    public OpenTypeClassDef? MarkAttachClassDef { get; }

    public GdefGlyphClass GetGlyphClass(ushort gid) =>
        GlyphClassDef is not null ? (GdefGlyphClass)Math.Clamp(GlyphClassDef.GetClass(gid), (ushort)0, (ushort)4) : GdefGlyphClass.Unclassified;

    public ushort GetMarkAttachClass(ushort gid) =>
        MarkAttachClassDef is not null ? MarkAttachClassDef.GetClass(gid) : (ushort)0;
}

public abstract class GsubSubtable;

public sealed class GsubSingleSubtable(Dictionary<ushort, ushort> map) : GsubSubtable
{
    public IReadOnlyDictionary<ushort, ushort> Map { get; } = map;
}

public sealed class GsubMultipleSubtable(Dictionary<ushort, ushort[]> map) : GsubSubtable
{
    public IReadOnlyDictionary<ushort, ushort[]> Map { get; } = map;
}

public sealed class GsubAlternateSubtable(Dictionary<ushort, ushort[]> map) : GsubSubtable
{
    public IReadOnlyDictionary<ushort, ushort[]> Map { get; } = map;
}

public sealed class GsubLigatureSubtable(Dictionary<ushort, List<LigatureSubstitutionRule>> map) : GsubSubtable
{
    public IReadOnlyDictionary<ushort, List<LigatureSubstitutionRule>> Map { get; } = map;
}

public sealed record GsubContextRule(ushort[] InputSequence, SequenceLookupRecord[] Lookups);

public sealed class GsubContextSubtable : GsubSubtable
{
    public int Format { get; init; }
    public OpenTypeCoverage? Coverage { get; init; }
    public OpenTypeClassDef? ClassDef { get; init; }
    public Dictionary<ushort, List<GsubContextRule>>? GlyphRules { get; init; }
    public List<GsubContextRule>?[]? ClassRules { get; init; }
    public OpenTypeCoverage[]? InputCoverages { get; init; }
    public SequenceLookupRecord[]? Format3Lookups { get; init; }
}

public sealed record GsubChainRule(ushort[] Backtrack, ushort[] InputRest, ushort[] Lookahead, SequenceLookupRecord[] Lookups);

public sealed class GsubChainingContextSubtable : GsubSubtable
{
    public int Format { get; init; }
    public OpenTypeCoverage? Coverage { get; init; }
    public OpenTypeClassDef? BacktrackClassDef { get; init; }
    public OpenTypeClassDef? InputClassDef { get; init; }
    public OpenTypeClassDef? LookaheadClassDef { get; init; }
    public Dictionary<ushort, List<GsubChainRule>>? GlyphRules { get; init; }
    public List<GsubChainRule>?[]? ClassRules { get; init; }
    public OpenTypeCoverage[]? BacktrackCoverages { get; init; }
    public OpenTypeCoverage[]? InputCoverages { get; init; }
    public OpenTypeCoverage[]? LookaheadCoverages { get; init; }
    public SequenceLookupRecord[]? Format3Lookups { get; init; }
}

public sealed class GsubReverseChainSingleSubtable : GsubSubtable
{
    public required OpenTypeCoverage Coverage { get; init; }
    public required OpenTypeCoverage[] BacktrackCoverages { get; init; }
    public required OpenTypeCoverage[] LookaheadCoverages { get; init; }
    public required ushort[] Substitutes { get; init; }
}

public sealed class GsubLookup(ushort lookupType, ushort lookupFlag, List<GsubSubtable> subtables)
{
    private sealed class GsubDigestCache(GlyphDigest digest, GlyphDigest requiredAuxDigest, bool hasRequiredAuxDigest)
    {
        public readonly GlyphDigest Digest = digest;
        public readonly GlyphDigest RequiredAuxDigest = requiredAuxDigest;
        public readonly bool HasRequiredAuxDigest = hasRequiredAuxDigest;
    }

    private GsubDigestCache? _digestCache;

    public ushort LookupType { get; } = lookupType;
    public ushort LookupFlag { get; } = lookupFlag;
    public IReadOnlyList<GsubSubtable> Subtables { get; } = subtables;

    internal bool MightMatchBuffer(in GlyphDigest buf)
    {
        GsubDigestCache cache = GetOrBuildDigestCache();
        if (!cache.Digest.MightMatchBuffer(in buf)) return false;
        return !cache.HasRequiredAuxDigest || cache.RequiredAuxDigest.MightMatchBuffer(in buf);
    }

    internal ref readonly GlyphDigest GetDigest() => ref GetOrBuildDigestCache().Digest;

    private GsubDigestCache GetOrBuildDigestCache()
    {
        GsubDigestCache? cached = Volatile.Read(ref _digestCache);
        if (cached is not null) return cached;

        GlyphDigest d = default;
        for (int i = 0; i < Subtables.Count; i++)
        {
            switch (Subtables[i])
            {
                case GsubSingleSubtable single:
                    foreach (ushort k in single.Map.Keys) d.AddGlyph(k);
                    break;
                case GsubMultipleSubtable mult:
                    foreach (ushort k in mult.Map.Keys) d.AddGlyph(k);
                    break;
                case GsubAlternateSubtable alt:
                    foreach (ushort k in alt.Map.Keys) d.AddGlyph(k);
                    break;
                case GsubLigatureSubtable lig:
                    foreach (ushort k in lig.Map.Keys) d.AddGlyph(k);
                    break;
                case GsubContextSubtable ctx:
                    d.AddContextSubtable(ctx);
                    break;
                case GsubChainingContextSubtable chain:
                    d.AddChainingContextSubtable(chain);
                    break;
                case GsubReverseChainSingleSubtable rev:
                    rev.Coverage.AddToDigest(ref d);
                    break;
                default:
                    d.MatchAll = true;
                    break;
            }
        }

        GlyphDigest aux = default;
        bool hasAux = false;
        if (Subtables.Count == 1)
        {
            OpenTypeCoverage? auxCov = Subtables[0] switch
            {
                GsubChainingContextSubtable { Format: 3, LookaheadCoverages: { Length: > 0 } la } => la[0],
                GsubChainingContextSubtable { Format: 3, BacktrackCoverages: { Length: > 0 } bt } => bt[0],
                GsubReverseChainSingleSubtable { LookaheadCoverages.Length: > 0 } rev => rev.LookaheadCoverages[0],
                GsubReverseChainSingleSubtable { BacktrackCoverages.Length: > 0 } rev => rev.BacktrackCoverages[0],
                _ => null
            };
            if (auxCov is not null)
            {
                auxCov.AddToDigest(ref aux);
                hasAux = true;
            }
        }

        var built = new GsubDigestCache(d, aux, hasAux);
        return Interlocked.CompareExchange(ref _digestCache, built, null) ?? built;
    }
}

public abstract class GposSubtable;

public sealed class GposSingleSubtable(Dictionary<ushort, GposValueRecord> values) : GposSubtable
{
    public IReadOnlyDictionary<ushort, GposValueRecord> Values { get; } = values;
}

public sealed class GposPairSubtable : GposSubtable
{
    public int Format { get; init; }
    public Dictionary<uint, (GposValueRecord First, GposValueRecord Second)>? GlyphPairs { get; init; }
    public OpenTypeCoverage? Coverage { get; init; }
    public OpenTypeClassDef? ClassDef1 { get; init; }
    public OpenTypeClassDef? ClassDef2 { get; init; }
    public (GposValueRecord First, GposValueRecord Second)[]? ClassMatrix { get; init; }
    public int Class2Count { get; init; }
}

public sealed class GposCursiveSubtable(Dictionary<ushort, ((short X, short Y)? Entry, (short X, short Y)? Exit)> anchors) : GposSubtable
{
    public IReadOnlyDictionary<ushort, ((short X, short Y)? Entry, (short X, short Y)? Exit)> Anchors { get; } = anchors;
}

public sealed class GposMarkAttachmentSubtable(
    Dictionary<uint, (short Dx, short Dy)> directOffsets,
    Dictionary<uint, List<(short Dx, short Dy)>>? ligatureComponentOffsets = null) : GposSubtable
{
    public IReadOnlyDictionary<uint, (short Dx, short Dy)> DirectOffsets { get; } = directOffsets;
    public IReadOnlyDictionary<uint, List<(short Dx, short Dy)>>? LigatureComponentOffsets { get; } = ligatureComponentOffsets;
}

public sealed class GposContextSubtable(GsubContextSubtable core) : GposSubtable
{
    public GsubContextSubtable Core { get; } = core;
}

public sealed class GposChainingContextSubtable(GsubChainingContextSubtable core) : GposSubtable
{
    public GsubChainingContextSubtable Core { get; } = core;
}

public sealed class GposLookup(ushort lookupType, ushort lookupFlag, List<GposSubtable> subtables)
{
    private sealed class GposDigestCache(GlyphDigest digest)
    {
        public readonly GlyphDigest Digest = digest;
    }

    private GposDigestCache? _digestCache;

    public ushort LookupType { get; } = lookupType;
    public ushort LookupFlag { get; } = lookupFlag;
    public IReadOnlyList<GposSubtable> Subtables { get; } = subtables;

    internal ref readonly GlyphDigest GetDigest() => ref GetOrBuildDigestCache().Digest;

    private GposDigestCache GetOrBuildDigestCache()
    {
        GposDigestCache? cached = Volatile.Read(ref _digestCache);
        if (cached is not null) return cached;

        GlyphDigest d = default;
        for (int i = 0; i < Subtables.Count; i++)
        {
            switch (Subtables[i])
            {
                case GposSingleSubtable single:
                    foreach (ushort k in single.Values.Keys) d.AddGlyph(k);
                    break;
                case GposPairSubtable pair:
                    if (pair.Coverage is not null)
                    {
                        pair.Coverage.AddToDigest(ref d);
                    }
                    if (pair.Format == 1 && pair.GlyphPairs is not null)
                    {
                        foreach (uint key in pair.GlyphPairs.Keys) d.AddGlyph((ushort)(key >> 16));
                    }
                    else if (pair.Coverage is null)
                    {
                        d.MatchAll = true;
                    }
                    break;
                case GposCursiveSubtable cursive:
                    foreach (ushort k in cursive.Anchors.Keys) d.AddGlyph(k);
                    break;
                case GposMarkAttachmentSubtable markSub:
                    foreach (uint key in markSub.DirectOffsets.Keys) d.AddGlyph((ushort)(key & 0xFFFF));
                    if (markSub.LigatureComponentOffsets is not null)
                    {
                        foreach (uint key in markSub.LigatureComponentOffsets.Keys) d.AddGlyph((ushort)(key & 0xFFFF));
                    }
                    break;
                case GposContextSubtable gCtx:
                    d.AddContextSubtable(gCtx.Core);
                    break;
                case GposChainingContextSubtable gChain:
                    d.AddChainingContextSubtable(gChain.Core);
                    break;
                default:
                    d.MatchAll = true;
                    break;
            }
        }
        var built = new GposDigestCache(d);
        return Interlocked.CompareExchange(ref _digestCache, built, null) ?? built;
    }
}

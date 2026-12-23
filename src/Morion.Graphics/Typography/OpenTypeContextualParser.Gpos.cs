using System.Buffers.Binary;

namespace Morion.Graphics.Typography;

public static partial class OpenTypeContextualParser
{
    public static (GposLookup[] Lookups, Dictionary<string, ushort[]> FeatureLookups) ParseFullGpos(ReadOnlySpan<byte> gpos)
    {
        (GposLookup[] lookups, Dictionary<string, ushort[]> featLookups, _) = ParseFullGposWithScripts(gpos);
        return (lookups, featLookups);
    }

    internal static (GposLookup[] Lookups, Dictionary<string, ushort[]> FeatureLookups, Dictionary<string, Dictionary<string, ushort[]>> ScriptFeatureLookups) ParseFullGposWithScripts(ReadOnlySpan<byte> gpos)
    {
        var featureLookups = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        var scriptFeatureLookups = new Dictionary<string, Dictionary<string, ushort[]>>(StringComparer.Ordinal);
        if (gpos.Length < 10) return ([], featureLookups, scriptFeatureLookups);

        ushort scriptListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(4, 2));
        ushort featureListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(6, 2));
        ushort lookupListOff = BinaryPrimitives.ReadUInt16BigEndian(gpos.Slice(8, 2));
        if (featureListOff + 2 > gpos.Length || lookupListOff + 2 > gpos.Length) return ([], featureLookups, scriptFeatureLookups);

        Dictionary<string, HashSet<ushort>> scriptFeatures = CollectScriptFeatureIndices(gpos, scriptListOff);
        HashSet<ushort>? defaultAllowed = BuildDefaultScriptAllowedFeatures(scriptFeatures);
        ReadFeatureList(gpos[featureListOff..], featureLookups, defaultAllowed);
        foreach (KeyValuePair<string, HashSet<ushort>> kv in scriptFeatures)
        {
            var perScript = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
            ReadFeatureList(gpos[featureListOff..], perScript, kv.Value);
            scriptFeatureLookups[kv.Key] = perScript;
        }

        ReadOnlySpan<byte> lookupList = gpos[lookupListOff..];
        ushort lookupCount = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(0, 2));
        var lookups = new GposLookup[lookupCount];

        for (int li = 0; li < lookupCount; li++)
        {
            if (2 + ((li + 1) * 2) > lookupList.Length)
            {
                lookups[li] = new GposLookup(0, 0, []);
                continue;
            }
            ushort lookupOff = BinaryPrimitives.ReadUInt16BigEndian(lookupList.Slice(2 + (li * 2), 2));
            if (lookupOff + 6 > lookupList.Length)
            {
                lookups[li] = new GposLookup(0, 0, []);
                continue;
            }
            ReadOnlySpan<byte> lookup = lookupList[lookupOff..];
            ushort lType = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(0, 2));
            ushort lFlag = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(2, 2));
            ushort subCount = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(4, 2));
            var subtables = new List<GposSubtable>(subCount);
            ushort resolvedType = lType;

            for (int si = 0; si < subCount && 6 + ((si + 1) * 2) <= lookup.Length; si++)
            {
                ushort subOff = BinaryPrimitives.ReadUInt16BigEndian(lookup.Slice(6 + (si * 2), 2));
                if (subOff + 4 > lookup.Length) continue;
                ReadOnlySpan<byte> sub = lookup[subOff..];
                ushort effType = lType;
                if (lType == 9 && sub.Length >= 8)
                {
                    effType = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
                    uint extOff = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(4, 4));
                    if (extOff >= sub.Length) continue;
                    sub = sub[(int)extOff..];
                    resolvedType = effType;
                }
                GposSubtable? parsed = ParseGposSubtable(effType, sub);
                if (parsed is not null) subtables.Add(parsed);
            }
            lookups[li] = new GposLookup(resolvedType, lFlag, subtables);
        }

        return (lookups, featureLookups, scriptFeatureLookups);
    }

    private static GposSubtable? ParseGposSubtable(ushort type, ReadOnlySpan<byte> sub) => type switch
    {
        1 => ParseGposSingle(sub),
        2 => ParseGposPair(sub),
        3 => ParseGposCursive(sub),
        4 or 6 => ParseGposMarkBaseOrMark(sub),
        5 => ParseGposMarkLigature(sub),
        7 => ParseContextCore(sub) is { } ctx ? new GposContextSubtable(ctx) : null,
        8 => ParseChainContextCore(sub) is { } ch ? new GposChainingContextSubtable(ch) : null,
        _ => null
    };

    private static GposSingleSubtable? ParseGposSingle(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6) return null;
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort vf = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        if (covOff >= sub.Length) return null;

        List<ushort> cov = ReadCoverageGlyphs(sub[covOff..]);
        var vals = new Dictionary<ushort, GposValueRecord>(cov.Count);
        int vrSize = ValueRecordSize(vf);
        if (fmt == 1 && 6 + vrSize <= sub.Length)
        {
            GposValueRecord rec = ReadValueRecord(sub, 6, vf);
            if (!rec.IsZero) foreach (ushort g in cov) vals[g] = rec;
        }
        else if (fmt == 2 && sub.Length >= 8)
        {
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
            int n = Math.Min(cov.Count, (int)count);
            for (int i = 0; i < n && 8 + ((i + 1) * vrSize) <= sub.Length; i++)
            {
                GposValueRecord rec = ReadValueRecord(sub, 8 + (i * vrSize), vf);
                if (!rec.IsZero) vals[cov[i]] = rec;
            }
        }
        return new GposSingleSubtable(vals);
    }

    private static GposPairSubtable? ParseGposPair(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 10) return null;
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2));
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort vf1 = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        ushort vf2 = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        if (covOff >= sub.Length) return null;
        int sz1 = ValueRecordSize(vf1);
        int sz2 = ValueRecordSize(vf2);

        if (fmt == 1)
        {
            List<ushort> firstCov = ReadCoverageGlyphs(sub[covOff..]);
            ushort psCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
            var dict = new Dictionary<uint, (GposValueRecord, GposValueRecord)>();
            int recSz = 2 + sz1 + sz2;
            int n = Math.Min(firstCov.Count, (int)psCount);
            for (int i = 0; i < n && 10 + ((i + 1) * 2) <= sub.Length; i++)
            {
                ushort psOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10 + (i * 2), 2));
                if (psOff + 2 > sub.Length) continue;
                ushort pCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(psOff, 2));
                for (int p = 0; p < pCount && psOff + 2 + ((p + 1) * recSz) <= sub.Length; p++)
                {
                    int off = psOff + 2 + (p * recSz);
                    ushort second = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(off, 2));
                    GposValueRecord r1 = ReadValueRecord(sub, off + 2, vf1);
                    GposValueRecord r2 = ReadValueRecord(sub, off + 2 + sz1, vf2);
                    if (!r1.IsZero || !r2.IsZero) dict[((uint)firstCov[i] << 16) | second] = (r1, r2);
                }
            }
            return new GposPairSubtable { Format = 1, GlyphPairs = dict };
        }

        if (fmt == 2 && sub.Length >= 16)
        {
            ushort cls1Off = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
            ushort cls2Off = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10, 2));
            ushort c1Count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(12, 2));
            ushort c2Count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(14, 2));
            if (cls1Off >= sub.Length || cls2Off >= sub.Length || c1Count == 0 || c2Count == 0) return null;

            int pairSz = sz1 + sz2;
            long totalCells = (long)c1Count * c2Count;
            if (totalCells > 524288L || 16L + (totalCells * pairSz) > sub.Length) return null;
            var matrix = new (GposValueRecord First, GposValueRecord Second)[(int)totalCells];
            for (int c1 = 0; c1 < c1Count; c1++)
            {
                for (int c2 = 0; c2 < c2Count; c2++)
                {
                    int idx = (c1 * c2Count) + c2;
                    int off = 16 + (idx * pairSz);
                    matrix[idx] = (ReadValueRecord(sub, off, vf1), ReadValueRecord(sub, off + sz1, vf2));
                }
            }
            return new GposPairSubtable
            {
                Format = 2,
                Coverage = ParseCoverage(sub[covOff..]),
                ClassDef1 = ParseClassDef(sub[cls1Off..]),
                ClassDef2 = ParseClassDef(sub[cls2Off..]),
                ClassMatrix = matrix,
                Class2Count = c2Count
            };
        }
        return null;
    }

    private static GposCursiveSubtable? ParseGposCursive(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return null;
        ushort covOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        if (covOff >= sub.Length) return null;
        List<ushort> cov = ReadCoverageGlyphs(sub[covOff..]);
        int n = Math.Min(cov.Count, (int)count);
        var anchors = new Dictionary<ushort, ((short, short)?, (short, short)?)>(n);
        for (int i = 0; i < n && 6 + ((i + 1) * 4) <= sub.Length; i++)
        {
            ushort entryOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 4), 2));
            ushort exitOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6 + (i * 4) + 2, 2));
            (short, short)? en = entryOff > 0 && entryOff + 6 <= sub.Length
                ? (BinaryPrimitives.ReadInt16BigEndian(sub.Slice(entryOff + 2, 2)), BinaryPrimitives.ReadInt16BigEndian(sub.Slice(entryOff + 4, 2)))
                : null;
            (short, short)? ex = exitOff > 0 && exitOff + 6 <= sub.Length
                ? (BinaryPrimitives.ReadInt16BigEndian(sub.Slice(exitOff + 2, 2)), BinaryPrimitives.ReadInt16BigEndian(sub.Slice(exitOff + 4, 2)))
                : null;
            if (en.HasValue || ex.HasValue) anchors[cov[i]] = (en, ex);
        }
        return new GposCursiveSubtable(anchors);
    }

    private static GposMarkAttachmentSubtable? ParseGposMarkBaseOrMark(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return null;
        ushort markCovOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort baseCovOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        ushort clsCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        ushort markArrOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
        ushort baseArrOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10, 2));
        if (clsCount == 0 || markCovOff >= sub.Length || baseCovOff >= sub.Length ||
            markArrOff + 2 > sub.Length || baseArrOff + 2 > sub.Length) return null;

        List<ushort> markGids = ReadCoverageGlyphs(sub[markCovOff..]);
        List<ushort> baseGids = ReadCoverageGlyphs(sub[baseCovOff..]);
        ReadOnlySpan<byte> markArr = sub[markArrOff..];
        ReadOnlySpan<byte> baseArr = sub[baseArrOff..];
        int usableMarks = Math.Min(markGids.Count, (int)BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(0, 2)));
        int usableBases = Math.Min(baseGids.Count, (int)BinaryPrimitives.ReadUInt16BigEndian(baseArr.Slice(0, 2)));
        var dict = new Dictionary<uint, (short, short)>();

        for (int mi = 0; mi < usableMarks && 2 + ((mi + 1) * 4) <= markArr.Length; mi++)
        {
            ushort cls = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(2 + (mi * 4), 2));
            ushort mAnc = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(4 + (mi * 4), 2));
            if (cls >= clsCount || mAnc + 6 > markArr.Length) continue;
            short mX = BinaryPrimitives.ReadInt16BigEndian(markArr.Slice(mAnc + 2, 2));
            short mY = BinaryPrimitives.ReadInt16BigEndian(markArr.Slice(mAnc + 4, 2));

            for (int bi = 0; bi < usableBases; bi++)
            {
                int cellOff = 2 + ((bi * clsCount + cls) * 2);
                if (cellOff + 2 > baseArr.Length) break;
                ushort bAnc = BinaryPrimitives.ReadUInt16BigEndian(baseArr.Slice(cellOff, 2));
                if (bAnc == 0 || bAnc + 6 > baseArr.Length) continue;
                short bX = BinaryPrimitives.ReadInt16BigEndian(baseArr.Slice(bAnc + 2, 2));
                short bY = BinaryPrimitives.ReadInt16BigEndian(baseArr.Slice(bAnc + 4, 2));
                dict[((uint)baseGids[bi] << 16) | markGids[mi]] = ((short)(bX - mX), (short)(bY - mY));
            }
        }
        return new GposMarkAttachmentSubtable(dict);
    }

    private static GposMarkAttachmentSubtable? ParseGposMarkLigature(ReadOnlySpan<byte> sub)
    {
        if (sub.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(0, 2)) != 1) return null;
        ushort markCovOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        ushort ligCovOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(4, 2));
        ushort clsCount = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        ushort markArrOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(8, 2));
        ushort ligArrOff = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(10, 2));
        if (clsCount == 0 || markCovOff >= sub.Length || ligCovOff >= sub.Length ||
            markArrOff + 2 > sub.Length || ligArrOff + 2 > sub.Length) return null;

        List<ushort> markGids = ReadCoverageGlyphs(sub[markCovOff..]);
        List<ushort> ligGids = ReadCoverageGlyphs(sub[ligCovOff..]);
        ReadOnlySpan<byte> markArr = sub[markArrOff..];
        ReadOnlySpan<byte> ligArr = sub[ligArrOff..];
        int usableMarks = Math.Min(markGids.Count, (int)BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(0, 2)));
        int usableLigs = Math.Min(ligGids.Count, (int)BinaryPrimitives.ReadUInt16BigEndian(ligArr.Slice(0, 2)));
        var compDict = new Dictionary<uint, List<(short, short)>>();

        for (int mi = 0; mi < usableMarks && 2 + ((mi + 1) * 4) <= markArr.Length; mi++)
        {
            ushort cls = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(2 + (mi * 4), 2));
            ushort mAnc = BinaryPrimitives.ReadUInt16BigEndian(markArr.Slice(4 + (mi * 4), 2));
            if (cls >= clsCount || mAnc + 6 > markArr.Length) continue;
            short mX = BinaryPrimitives.ReadInt16BigEndian(markArr.Slice(mAnc + 2, 2));
            short mY = BinaryPrimitives.ReadInt16BigEndian(markArr.Slice(mAnc + 4, 2));

            for (int li = 0; li < usableLigs && 2 + ((li + 1) * 2) <= ligArr.Length; li++)
            {
                ushort attachOff = BinaryPrimitives.ReadUInt16BigEndian(ligArr.Slice(2 + (li * 2), 2));
                if (attachOff + 2 > ligArr.Length) continue;
                ReadOnlySpan<byte> attach = ligArr[attachOff..];
                ushort compCount = BinaryPrimitives.ReadUInt16BigEndian(attach.Slice(0, 2));
                uint key = ((uint)ligGids[li] << 16) | markGids[mi];
                var list = new List<(short, short)>(compCount);
                for (int ci = 0; ci < compCount; ci++)
                {
                    int cellOff = 2 + ((ci * clsCount + cls) * 2);
                    if (cellOff + 2 > attach.Length) { list.Add((0, 0)); continue; }
                    ushort bAnc = BinaryPrimitives.ReadUInt16BigEndian(attach.Slice(cellOff, 2));
                    if (bAnc == 0 || bAnc + 6 > attach.Length) { list.Add((0, 0)); continue; }
                    short bX = BinaryPrimitives.ReadInt16BigEndian(attach.Slice(bAnc + 2, 2));
                    short bY = BinaryPrimitives.ReadInt16BigEndian(attach.Slice(bAnc + 4, 2));
                    list.Add(((short)(bX - mX), (short)(bY - mY)));
                }
                if (list.Count > 0) compDict[key] = list;
            }
        }
        return new GposMarkAttachmentSubtable(new Dictionary<uint, (short, short)>(0), compDict);
    }

    private static int ValueRecordSize(ushort format) => CountBits(format) * 2;

    private static GposValueRecord ReadValueRecord(ReadOnlySpan<byte> s, int offset, ushort format)
    {
        if (format == 0 || offset + ValueRecordSize(format) > s.Length) return GposValueRecord.Zero;
        int pos = offset;
        short xp = (format & 0x0001) != 0 ? ReadS16Advance(s, ref pos) : (short)0;
        short yp = (format & 0x0002) != 0 ? ReadS16Advance(s, ref pos) : (short)0;
        short xa = (format & 0x0004) != 0 ? ReadS16Advance(s, ref pos) : (short)0;
        short ya = (format & 0x0008) != 0 ? ReadS16Advance(s, ref pos) : (short)0;
        return new GposValueRecord(xp, yp, xa, ya);
    }

    private static short ReadS16Advance(ReadOnlySpan<byte> s, ref int pos)
    {
        short v = BinaryPrimitives.ReadInt16BigEndian(s.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static int CountBits(ushort v) => System.Numerics.BitOperations.PopCount(v);
}

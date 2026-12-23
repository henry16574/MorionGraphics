namespace Morion.Graphics.Typography;

/// <summary>
/// HarfBuzz 級純託管 OpenType <c>GSUB</c> (LookupType 1–8) 與 <c>GPOS</c> (LookupType 1–8) 語境連鎖整形引擎：
/// 支援 GDEF 字形分類跳躍（IgnoreMarks / IgnoreBaseGlyphs / IgnoreLigatures / MarkAttachType）、
/// 前後文回溯/前瞻匹配、遞迴巢狀查找表及反向連鎖替換。
/// </summary>
public static class OpenTypeContextualEngine
{
    private const ushort FlagIgnoreBaseGlyphs = 0x0002;
    private const ushort FlagIgnoreLigatures = 0x0004;
    private const ushort FlagIgnoreMarks = 0x0008;
    private const ushort FlagMarkAttachmentTypeMask = 0xFF00;
    private const int MaxRecursionDepth = 16;

    [ThreadStatic]
    private static List<SubstitutedGlyphEntry>? t_gposTempBuf;

    public static bool IsGlyphIgnored(ushort gid, ushort lookupFlag, OpenTypeGdefTable? gdef)
    {
        if (gdef is null || (lookupFlag & (FlagIgnoreBaseGlyphs | FlagIgnoreLigatures | FlagIgnoreMarks | FlagMarkAttachmentTypeMask)) == 0)
            return false;

        GdefGlyphClass cls = gdef.GetGlyphClass(gid);
        if ((lookupFlag & FlagIgnoreBaseGlyphs) != 0 && cls == GdefGlyphClass.Base) return true;
        if ((lookupFlag & FlagIgnoreLigatures) != 0 && cls == GdefGlyphClass.Ligature) return true;
        if ((lookupFlag & FlagIgnoreMarks) != 0 && cls == GdefGlyphClass.Mark) return true;

        int attachType = (lookupFlag & FlagMarkAttachmentTypeMask) >> 8;
        if (attachType != 0 && cls == GdefGlyphClass.Mark && gdef.GetMarkAttachClass(gid) != attachType)
            return true;

        return false;
    }

    public static void ApplyGsubLookups(
        List<SubstitutedGlyphEntry> buffer,
        GsubLookup[] allLookups,
        IReadOnlyList<ushort> activeLookupIndices,
        OpenTypeGdefTable? gdef)
    {
        if (buffer.Count == 0 || allLookups.Length == 0 || activeLookupIndices.Count == 0) return;

        GlyphDigest bufDigest = BuildDigest(buffer);
        bool digestDirty = false;

        for (int li = 0; li < activeLookupIndices.Count; li++)
        {
            ushort lookupIdx = activeLookupIndices[li];
            if (lookupIdx >= allLookups.Length) continue;
            GsubLookup lookup = allLookups[lookupIdx];
            if (lookup.Subtables.Count == 0) continue;

            if (digestDirty)
            {
                bufDigest = BuildDigest(buffer);
                digestDirty = false;
            }

            if (!lookup.MightMatchBuffer(in bufDigest)) continue;
            ref readonly GlyphDigest ld = ref lookup.GetDigest();

            if (lookup.LookupType == 8)
            {
                for (int pos = buffer.Count - 1; pos >= 0; pos--)
                {
                    ushort g = buffer[pos].GlyphId;
                    if (!ld.MightMatchGlyph(g) || IsGlyphIgnored(g, lookup.LookupFlag, gdef)) continue;
                    if (ApplyGsubAt(buffer, pos, lookup, allLookups, gdef, depth: 0, out bool mutated) >= 1 && mutated)
                    {
                        digestDirty = true;
                    }
                }
            }
            else
            {
                int pos = 0;
                int guard = 0;
                while (pos < buffer.Count && guard++ < 65536)
                {
                    ushort g = buffer[pos].GlyphId;
                    if (!ld.MightMatchGlyph(g) || IsGlyphIgnored(g, lookup.LookupFlag, gdef)) { pos++; continue; }
                    int adv = ApplyGsubAt(buffer, pos, lookup, allLookups, gdef, depth: 0, out bool mutated);
                    if (mutated) digestDirty = true;
                    pos += Math.Max(1, adv);
                }
            }
        }
    }

    private static GlyphDigest BuildDigest(List<SubstitutedGlyphEntry> buffer)
    {
        GlyphDigest d = default;
        for (int i = 0; i < buffer.Count; i++) d.AddGlyph(buffer[i].GlyphId);
        return d;
    }

    private static GlyphDigest BuildDigest(List<ShapedGlyph> buffer)
    {
        GlyphDigest d = default;
        for (int i = 0; i < buffer.Count; i++) d.AddGlyph(buffer[i].GlyphId);
        return d;
    }

    private static int ApplyGsubAt(
        List<SubstitutedGlyphEntry> buf, int pos, GsubLookup lookup, GsubLookup[] allLookups, OpenTypeGdefTable? gdef, int depth, out bool mutated)
    {
        mutated = false;
        if (depth >= MaxRecursionDepth || pos < 0 || pos >= buf.Count) return 1;
        ushort gid = buf[pos].GlyphId;
        Span<int> indices = stackalloc int[32];

        for (int si = 0; si < lookup.Subtables.Count; si++)
        {
            switch (lookup.Subtables[si])
            {
                case GsubSingleSubtable single:
                    if (single.Map.TryGetValue(gid, out ushort rep))
                    {
                        buf[pos] = buf[pos] with { GlyphId = rep };
                        mutated = true;
                        return 1;
                    }
                    break;

                case GsubMultipleSubtable mult:
                    if (mult.Map.TryGetValue(gid, out ushort[]? exp) && exp.Length > 0)
                    {
                        int srcCp = buf[pos].SourceCodePoint;
                        buf[pos] = new SubstitutedGlyphEntry(exp[0], srcCp);
                        for (int k = 1; k < exp.Length; k++)
                            buf.Insert(pos + k, new SubstitutedGlyphEntry(exp[k], 0));
                        mutated = true;
                        return exp.Length;
                    }
                    break;

                case GsubAlternateSubtable alt:
                    if (alt.Map.TryGetValue(gid, out ushort[]? alts) && alts.Length > 0)
                    {
                        buf[pos] = buf[pos] with { GlyphId = alts[0] };
                        mutated = true;
                        return 1;
                    }
                    break;

                case GsubLigatureSubtable lig:
                    if (lig.Map.TryGetValue(gid, out List<LigatureSubstitutionRule>? rules))
                    {
                        foreach (LigatureSubstitutionRule rule in rules)
                        {
                            int nComp = rule.Components.Length;
                            if (nComp >= 32) continue;
                            bool match = true;
                            int collected = CollectForwardCount(buf, pos + 1, lookup.LookupFlag, gdef, indices, nComp);
                            if (collected < nComp) continue;
                            for (int c = 0; c < nComp; c++)
                            {
                                if (buf[indices[c]].GlyphId != rule.Components[c]) { match = false; break; }
                            }
                            if (match)
                            {
                                int srcCp = buf[pos].SourceCodePoint;
                                if (gdef is not null && gdef.GlyphClassDef is not null)
                                {
                                    for (int m = pos + 1; m < indices[0]; m++)
                                    {
                                        if (gdef.GetGlyphClass(buf[m].GlyphId) == GdefGlyphClass.Mark)
                                            buf[m] = buf[m] with { LigatureComponent = 0 };
                                    }
                                    for (int c = 0; c < nComp - 1; c++)
                                    {
                                        byte compIdx = (byte)Math.Min(c + 1, 255);
                                        for (int m = indices[c] + 1; m < indices[c + 1]; m++)
                                        {
                                            if (gdef.GetGlyphClass(buf[m].GlyphId) == GdefGlyphClass.Mark)
                                                buf[m] = buf[m] with { LigatureComponent = compIdx };
                                        }
                                    }
                                    byte lastCompIdx = (byte)Math.Min(nComp, 255);
                                    for (int m = indices[nComp - 1] + 1; m < buf.Count && gdef.GetGlyphClass(buf[m].GlyphId) == GdefGlyphClass.Mark; m++)
                                    {
                                        buf[m] = buf[m] with { LigatureComponent = lastCompIdx };
                                    }
                                }
                                buf[pos] = new SubstitutedGlyphEntry(rule.LigatureGlyphId, srcCp);
                                for (int c = nComp - 1; c >= 0; c--) buf.RemoveAt(indices[c]);
                                mutated = true;
                                return 1;
                            }
                        }
                    }
                    break;

                case GsubContextSubtable ctx:
                {
                    Span<int> cand = stackalloc int[64];
                    if (TryMatchContextGsub(buf, pos, ctx, lookup.LookupFlag, gdef, cand, out int candLen, out SequenceLookupRecord[]? seqRecs))
                    {
                        int adv = ExecuteGsubSequenceLookups(buf, cand[..candLen], seqRecs!, allLookups, gdef, depth + 1, out bool innerMutated);
                        if (innerMutated) mutated = true;
                        return Math.Max(1, adv);
                    }
                    break;
                }

                case GsubChainingContextSubtable chain:
                {
                    Span<int> cand = stackalloc int[64];
                    if (TryMatchChainGsub(buf, pos, chain, lookup.LookupFlag, gdef, cand, out int candLen, out SequenceLookupRecord[]? cSeqRecs))
                    {
                        int adv = ExecuteGsubSequenceLookups(buf, cand[..candLen], cSeqRecs!, allLookups, gdef, depth + 1, out bool innerMutated);
                        if (innerMutated) mutated = true;
                        return Math.Max(1, adv);
                    }
                    break;
                }

                case GsubReverseChainSingleSubtable rev:
                {
                    int covIdx = rev.Coverage.GetIndex(gid);
                    if (covIdx >= 0 && covIdx < rev.Substitutes.Length &&
                        MatchCoverageBacktrack(buf, pos, rev.BacktrackCoverages, lookup.LookupFlag, gdef) &&
                        MatchCoverageLookahead(buf, pos, rev.LookaheadCoverages, lookup.LookupFlag, gdef))
                    {
                        buf[pos] = buf[pos] with { GlyphId = rev.Substitutes[covIdx] };
                        mutated = true;
                        return 1;
                    }
                    break;
                }
            }
        }
        return 1;
    }

    private static int ExecuteGsubSequenceLookups(
        List<SubstitutedGlyphEntry> buf, ReadOnlySpan<int> matchedPositions, SequenceLookupRecord[] recs,
        GsubLookup[] allLookups, OpenTypeGdefTable? gdef, int depth, out bool mutated)
    {
        mutated = false;
        if (matchedPositions.Length == 0 || recs.Length == 0) return Math.Max(1, matchedPositions.Length);
        Span<int> positions = matchedPositions.Length <= 64 ? stackalloc int[matchedPositions.Length] : new int[matchedPositions.Length];
        matchedPositions.CopyTo(positions);
        int endPos = positions[^1] + 1;

        for (int r = 0; r < recs.Length; r++)
        {
            SequenceLookupRecord rec = recs[r];
            if (rec.SequenceIndex >= positions.Length || rec.LookupListIndex >= allLookups.Length) continue;
            int targetIdx = positions[rec.SequenceIndex];
            if (targetIdx < 0 || targetIdx >= buf.Count) continue;

            int beforeCount = buf.Count;
            _ = ApplyGsubAt(buf, targetIdx, allLookups[rec.LookupListIndex], allLookups, gdef, depth, out bool stepMut);
            if (stepMut) mutated = true;
            int delta = buf.Count - beforeCount;
            if (delta != 0)
            {
                endPos = Math.Max(positions[0] + 1, endPos + delta);
                for (int p = 0; p < positions.Length; p++)
                {
                    if (positions[p] > targetIdx) positions[p] += delta;
                }
            }
        }
        return Math.Max(1, endPos - positions[0]);
    }

    private static bool TryMatchContextGsub(
        List<SubstitutedGlyphEntry> buf, int pos, GsubContextSubtable sub, ushort flag, OpenTypeGdefTable? gdef,
        Span<int> candBuf, out int candLen, out SequenceLookupRecord[]? seqRecs)
    {
        candLen = 0;
        seqRecs = null;
        ushort gid = buf[pos].GlyphId;

        if (sub.Format == 1 && sub.GlyphRules is not null && sub.GlyphRules.TryGetValue(gid, out List<GsubContextRule>? gRules))
        {
            foreach (GsubContextRule rule in gRules)
            {
                int need = 1 + rule.InputSequence.Length;
                if (need <= candBuf.Length &&
                    TryCollectInputSequence(buf, pos, need, flag, gdef, candBuf) &&
                    MatchesExactGlyphs(buf, candBuf, 1, rule.InputSequence))
                {
                    candLen = need; seqRecs = rule.Lookups; return true;
                }
            }
        }
        else if (sub.Format == 2 && sub.Coverage is not null && sub.Coverage.Contains(gid) && sub.ClassDef is not null && sub.ClassRules is not null)
        {
            ushort cls0 = sub.ClassDef.GetClass(gid);
            List<GsubContextRule>? cRules = cls0 < sub.ClassRules.Length ? sub.ClassRules[cls0] : null;
            if (cRules is not null)
            {
                foreach (GsubContextRule rule in cRules)
                {
                    int need = 1 + rule.InputSequence.Length;
                    if (need <= candBuf.Length &&
                        TryCollectInputSequence(buf, pos, need, flag, gdef, candBuf) &&
                        MatchesClasses(buf, candBuf, 1, rule.InputSequence, sub.ClassDef))
                    {
                        candLen = need; seqRecs = rule.Lookups; return true;
                    }
                }
            }
        }
        else if (sub.Format == 3 && sub.InputCoverages is { Length: > 0 } covs && covs[0].Contains(gid))
        {
            int need = covs.Length;
            if (need <= candBuf.Length && TryCollectInputSequence(buf, pos, need, flag, gdef, candBuf))
            {
                bool ok = true;
                for (int i = 1; i < covs.Length; i++)
                {
                    if (!covs[i].Contains(buf[candBuf[i]].GlyphId)) { ok = false; break; }
                }
                if (ok) { candLen = need; seqRecs = sub.Format3Lookups; return true; }
            }
        }
        return false;
    }

    private static bool TryMatchChainGsub(
        List<SubstitutedGlyphEntry> buf, int pos, GsubChainingContextSubtable sub, ushort flag, OpenTypeGdefTable? gdef,
        Span<int> candBuf, out int candLen, out SequenceLookupRecord[]? seqRecs)
    {
        candLen = 0;
        seqRecs = null;
        ushort gid = buf[pos].GlyphId;

        if (sub.Format == 1 && sub.GlyphRules is not null && sub.GlyphRules.TryGetValue(gid, out List<GsubChainRule>? gRules))
        {
            foreach (GsubChainRule rule in gRules)
            {
                int need = 1 + rule.InputRest.Length;
                if (need <= candBuf.Length &&
                    TryCollectInputSequence(buf, pos, need, flag, gdef, candBuf) &&
                    MatchesExactGlyphs(buf, candBuf, 1, rule.InputRest) &&
                    MatchExactBacktrack(buf, pos, rule.Backtrack, flag, gdef) &&
                    MatchExactLookahead(buf, candBuf[need - 1], rule.Lookahead, flag, gdef))
                {
                    candLen = need; seqRecs = rule.Lookups; return true;
                }
            }
        }
        else if (sub.Format == 2 && sub.Coverage is not null && sub.Coverage.Contains(gid) && sub.ClassRules is not null)
        {
            ushort cls0 = sub.InputClassDef?.GetClass(gid) ?? 0;
            List<GsubChainRule>? cRules = cls0 < sub.ClassRules.Length ? sub.ClassRules[cls0] : null;
            if (cRules is not null)
            {
                foreach (GsubChainRule rule in cRules)
                {
                    int need = 1 + rule.InputRest.Length;
                    if (need <= candBuf.Length &&
                        TryCollectInputSequence(buf, pos, need, flag, gdef, candBuf) &&
                        MatchesClasses(buf, candBuf, 1, rule.InputRest, sub.InputClassDef) &&
                        MatchClassBacktrack(buf, pos, rule.Backtrack, sub.BacktrackClassDef, flag, gdef) &&
                        MatchClassLookahead(buf, candBuf[need - 1], rule.Lookahead, sub.LookaheadClassDef, flag, gdef))
                    {
                        candLen = need; seqRecs = rule.Lookups; return true;
                    }
                }
            }
        }
        else if (sub.Format == 3 && sub.InputCoverages is { Length: > 0 } inCovs && inCovs[0].Contains(gid))
        {
            int need = inCovs.Length;
            if (need <= candBuf.Length && TryCollectInputSequence(buf, pos, need, flag, gdef, candBuf))
            {
                bool ok = true;
                for (int i = 1; i < inCovs.Length; i++)
                {
                    if (!inCovs[i].Contains(buf[candBuf[i]].GlyphId)) { ok = false; break; }
                }
                if (ok &&
                    MatchCoverageBacktrack(buf, pos, sub.BacktrackCoverages ?? [], flag, gdef) &&
                    MatchCoverageLookahead(buf, candBuf[need - 1], sub.LookaheadCoverages ?? [], flag, gdef))
                {
                    candLen = need; seqRecs = sub.Format3Lookups; return true;
                }
            }
        }
        return false;
    }

    public static void ApplyGposLookups(
        List<ShapedGlyph> buffer,
        GposLookup[] allLookups,
        IReadOnlyList<ushort> activeLookupIndices,
        OpenTypeGdefTable? gdef,
        ushort[]? advanceWidthsDesignUnits = null)
    {
        if (buffer.Count == 0 || allLookups.Length == 0 || activeLookupIndices.Count == 0) return;

        GlyphDigest bufDigest = BuildDigest(buffer);
        List<SubstitutedGlyphEntry>? syncedTemp = null;

        for (int li = 0; li < activeLookupIndices.Count; li++)
        {
            ushort lookupIdx = activeLookupIndices[li];
            if (lookupIdx >= allLookups.Length) continue;
            GposLookup lookup = allLookups[lookupIdx];
            if (lookup.Subtables.Count == 0) continue;

            ref readonly GlyphDigest ld = ref lookup.GetDigest();
            if (!ld.MightMatchBuffer(in bufDigest)) continue;

            for (int pos = 0; pos < buffer.Count;)
            {
                ushort g = buffer[pos].GlyphId;
                if (!ld.MightMatchGlyph(g) || IsGlyphIgnored(g, lookup.LookupFlag, gdef)) { pos++; continue; }
                int adv = ApplyGposAt(buffer, pos, lookup, allLookups, gdef, depth: 0, ref syncedTemp, advanceWidthsDesignUnits);
                pos += Math.Max(1, adv);
            }
        }
    }

    private static int ApplyGposAt(
        List<ShapedGlyph> buf, int pos, GposLookup lookup, GposLookup[] allLookups, OpenTypeGdefTable? gdef, int depth,
        ref List<SubstitutedGlyphEntry>? syncedTemp, ushort[]? advanceWidthsDesignUnits = null)
    {
        if (depth >= MaxRecursionDepth || pos < 0 || pos >= buf.Count) return 1;
        ushort gid = buf[pos].GlyphId;
        Span<int> indices = stackalloc int[32];

        for (int si = 0; si < lookup.Subtables.Count; si++)
        {
            switch (lookup.Subtables[si])
            {
                case GposSingleSubtable single:
                    if (single.Values.TryGetValue(gid, out GposValueRecord sv))
                    {
                        buf[pos] = AddValue(buf[pos], sv);
                        return 1;
                    }
                    break;

                case GposPairSubtable pair:
                {
                    int next = FindNextNonIgnored(buf, pos + 1, lookup.LookupFlag, gdef);
                    if (next < 0) break;
                    ushort g2 = buf[next].GlyphId;
                    if (pair.Format == 1 && pair.GlyphPairs is not null && pair.GlyphPairs.TryGetValue(((uint)gid << 16) | g2, out var gp))
                    {
                        buf[pos] = AddValue(buf[pos], gp.First);
                        buf[next] = AddValue(buf[next], gp.Second);
                        return gp.Second.IsZero ? 1 : Math.Max(2, (next - pos) + 1);
                    }
                    if (pair.Format == 2 && pair.Coverage is not null && pair.Coverage.Contains(gid) &&
                        pair.ClassDef1 is not null && pair.ClassDef2 is not null && pair.ClassMatrix is not null)
                    {
                        ushort c1 = pair.ClassDef1.GetClass(gid);
                        ushort c2 = pair.ClassDef2.GetClass(g2);
                        int cell = (c1 * pair.Class2Count) + c2;
                        if ((uint)cell < (uint)pair.ClassMatrix.Length)
                        {
                            (GposValueRecord r1, GposValueRecord r2) = pair.ClassMatrix[cell];
                            if (!r1.IsZero || !r2.IsZero)
                            {
                                buf[pos] = AddValue(buf[pos], r1);
                                buf[next] = AddValue(buf[next], r2);
                                return r2.IsZero ? 1 : Math.Max(2, (next - pos) + 1);
                            }
                        }
                    }
                    break;
                }

                case GposCursiveSubtable cursive:
                {
                    int next = FindNextNonIgnored(buf, pos + 1, lookup.LookupFlag, gdef);
                    if (next >= 0 && cursive.Anchors.TryGetValue(gid, out var a1) && cursive.Anchors.TryGetValue(buf[next].GlyphId, out var a2) &&
                        a1.Exit.HasValue && a2.Entry.HasValue)
                    {
                        short nextY = (short)(buf[pos].YPlacement + a1.Exit.Value.Y - a2.Entry.Value.Y);
                        if (advanceWidthsDesignUnits is { Length: > 0 })
                        {
                            short baseAdv = (short)Math.Clamp(advanceWidthsDesignUnits[Math.Min((int)gid, advanceWidthsDesignUnits.Length - 1)], 0, short.MaxValue);
                            short advDelta = (short)(a1.Exit.Value.X - baseAdv - a2.Entry.Value.X);
                            buf[pos] = buf[pos] with { XAdvance = (short)(buf[pos].XAdvance + advDelta) };
                            buf[next] = buf[next] with
                            {
                                XPlacement = (short)(buf[next].XPlacement - a2.Entry.Value.X),
                                YPlacement = nextY
                            };
                        }
                        else
                        {
                            buf[next] = buf[next] with
                            {
                                XPlacement = (short)(buf[next].XPlacement - a2.Entry.Value.X),
                                YPlacement = nextY
                            };
                        }
                        return 1;
                    }
                    break;
                }

                case GposMarkAttachmentSubtable markSub:
                {
                    int baseIdx = FindPrevBaseOrMark(buf, pos - 1, lookup.LookupFlag, gdef, isMarkToMark: lookup.LookupType == 6);
                    if (baseIdx >= 0)
                    {
                        uint key = ((uint)buf[baseIdx].GlyphId << 16) | gid;
                        if (markSub.DirectOffsets.TryGetValue(key, out (short Dx, short Dy) off))
                        {
                            buf[pos] = buf[pos] with
                            {
                                XPlacement = (short)(buf[pos].XPlacement + off.Dx),
                                YPlacement = (short)(buf[pos].YPlacement + off.Dy),
                                AttachOffset = (short)(baseIdx - pos)
                            };
                            return 1;
                        }
                        if (markSub.LigatureComponentOffsets is not null &&
                            markSub.LigatureComponentOffsets.TryGetValue(key, out List<(short Dx, short Dy)>? compOffs) && compOffs.Count > 0)
                        {
                            int compIdx = Math.Clamp((int)buf[pos].LigatureComponent, 0, compOffs.Count - 1);
                            (short dx, short dy) = compOffs[compIdx];
                            buf[pos] = buf[pos] with
                            {
                                XPlacement = (short)(buf[pos].XPlacement + dx),
                                YPlacement = (short)(buf[pos].YPlacement + dy),
                                AttachOffset = (short)(baseIdx - pos)
                            };
                            return 1;
                        }
                    }
                    break;
                }

                case GposContextSubtable gCtx:
                {
                    List<SubstitutedGlyphEntry> tmp = syncedTemp ??= SyncTempBuffer(buf);
                    Span<int> cand = stackalloc int[64];
                    if (TryMatchContextGsub(tmp, pos, gCtx.Core, lookup.LookupFlag, gdef, cand, out int candLen, out SequenceLookupRecord[]? seqRecs))
                    {
                        return ExecuteGposSequenceLookups(buf, cand[..candLen], seqRecs!, allLookups, gdef, depth + 1, ref syncedTemp, advanceWidthsDesignUnits);
                    }
                    break;
                }

                case GposChainingContextSubtable gChain:
                {
                    List<SubstitutedGlyphEntry> tmp = syncedTemp ??= SyncTempBuffer(buf);
                    Span<int> cand = stackalloc int[64];
                    if (TryMatchChainGsub(tmp, pos, gChain.Core, lookup.LookupFlag, gdef, cand, out int candLen, out SequenceLookupRecord[]? seqRecs))
                    {
                        return ExecuteGposSequenceLookups(buf, cand[..candLen], seqRecs!, allLookups, gdef, depth + 1, ref syncedTemp, advanceWidthsDesignUnits);
                    }
                    break;
                }
            }
        }
        return 1;
    }

    private static int ExecuteGposSequenceLookups(
        List<ShapedGlyph> buf, ReadOnlySpan<int> matchedPositions, SequenceLookupRecord[] recs,
        GposLookup[] allLookups, OpenTypeGdefTable? gdef, int depth, ref List<SubstitutedGlyphEntry>? syncedTemp,
        ushort[]? advanceWidthsDesignUnits = null)
    {
        if (matchedPositions.Length == 0 || recs.Length == 0) return Math.Max(1, matchedPositions.Length);
        foreach (SequenceLookupRecord rec in recs)
        {
            if (rec.SequenceIndex < matchedPositions.Length && rec.LookupListIndex < allLookups.Length)
                _ = ApplyGposAt(buf, matchedPositions[rec.SequenceIndex], allLookups[rec.LookupListIndex], allLookups, gdef, depth, ref syncedTemp, advanceWidthsDesignUnits);
        }
        return Math.Max(1, (matchedPositions[^1] - matchedPositions[0]) + 1);
    }

    private static List<SubstitutedGlyphEntry> SyncTempBuffer(List<ShapedGlyph> buf)
    {
        List<SubstitutedGlyphEntry> list = t_gposTempBuf ??= new List<SubstitutedGlyphEntry>(64);
        list.Clear();
        for (int i = 0; i < buf.Count; i++) list.Add(new SubstitutedGlyphEntry(buf[i].GlyphId, buf[i].SourceCodePoint));
        return list;
    }

    private static ShapedGlyph AddValue(ShapedGlyph g, GposValueRecord v) => g with
    {
        XPlacement = (short)(g.XPlacement + v.XPlacement),
        YPlacement = (short)(g.YPlacement + v.YPlacement),
        XAdvance = (short)(g.XAdvance + v.XAdvance),
        YAdvance = (short)(g.YAdvance + v.YAdvance)
    };

    private static int CollectForwardCount(List<SubstitutedGlyphEntry> buf, int start, ushort flag, OpenTypeGdefTable? gdef, Span<int> dst, int need)
    {
        int found = 0;
        for (int i = start; i < buf.Count && found < need; i++)
        {
            if (!IsGlyphIgnored(buf[i].GlyphId, flag, gdef)) dst[found++] = i;
        }
        return found;
    }

    private static bool TryCollectInputSequence(List<SubstitutedGlyphEntry> buf, int start, int length, ushort flag, OpenTypeGdefTable? gdef, Span<int> dst)
    {
        if (length <= 0 || length > dst.Length || start < 0 || start >= buf.Count) return false;
        dst[0] = start;
        int found = 1;
        for (int i = start + 1; i < buf.Count && found < length; i++)
        {
            if (!IsGlyphIgnored(buf[i].GlyphId, flag, gdef)) dst[found++] = i;
        }
        return found == length;
    }

    private static bool MatchesExactGlyphs(List<SubstitutedGlyphEntry> buf, ReadOnlySpan<int> positions, int startOffset, ushort[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
            if (buf[positions[startOffset + i]].GlyphId != expected[i]) return false;
        return true;
    }

    private static bool MatchesClasses(List<SubstitutedGlyphEntry> buf, ReadOnlySpan<int> positions, int startOffset, ushort[] expected, OpenTypeClassDef? cls)
    {
        if (cls is null) return false;
        for (int i = 0; i < expected.Length; i++)
            if (cls.GetClass(buf[positions[startOffset + i]].GlyphId) != expected[i]) return false;
        return true;
    }

    private static bool MatchExactBacktrack(List<SubstitutedGlyphEntry> buf, int inputStart, ushort[] bt, ushort flag, OpenTypeGdefTable? gdef)
    {
        int idx = inputStart - 1;
        for (int b = 0; b < bt.Length; b++)
        {
            while (idx >= 0 && IsGlyphIgnored(buf[idx].GlyphId, flag, gdef)) idx--;
            if (idx < 0 || buf[idx].GlyphId != bt[b]) return false;
            idx--;
        }
        return true;
    }

    private static bool MatchExactLookahead(List<SubstitutedGlyphEntry> buf, int inputLast, ushort[] la, ushort flag, OpenTypeGdefTable? gdef)
    {
        int idx = inputLast + 1;
        for (int l = 0; l < la.Length; l++)
        {
            while (idx < buf.Count && IsGlyphIgnored(buf[idx].GlyphId, flag, gdef)) idx++;
            if (idx >= buf.Count || buf[idx].GlyphId != la[l]) return false;
            idx++;
        }
        return true;
    }

    private static bool MatchClassBacktrack(List<SubstitutedGlyphEntry> buf, int inputStart, ushort[] bt, OpenTypeClassDef? cls, ushort flag, OpenTypeGdefTable? gdef)
    {
        if (bt.Length == 0) return true;
        if (cls is null) return false;
        int idx = inputStart - 1;
        for (int b = 0; b < bt.Length; b++)
        {
            while (idx >= 0 && IsGlyphIgnored(buf[idx].GlyphId, flag, gdef)) idx--;
            if (idx < 0 || cls.GetClass(buf[idx].GlyphId) != bt[b]) return false;
            idx--;
        }
        return true;
    }

    private static bool MatchClassLookahead(List<SubstitutedGlyphEntry> buf, int inputLast, ushort[] la, OpenTypeClassDef? cls, ushort flag, OpenTypeGdefTable? gdef)
    {
        if (la.Length == 0) return true;
        if (cls is null) return false;
        int idx = inputLast + 1;
        for (int l = 0; l < la.Length; l++)
        {
            while (idx < buf.Count && IsGlyphIgnored(buf[idx].GlyphId, flag, gdef)) idx++;
            if (idx >= buf.Count || cls.GetClass(buf[idx].GlyphId) != la[l]) return false;
            idx++;
        }
        return true;
    }

    private static bool MatchCoverageBacktrack(List<SubstitutedGlyphEntry> buf, int inputStart, OpenTypeCoverage[] covs, ushort flag, OpenTypeGdefTable? gdef)
    {
        int idx = inputStart - 1;
        for (int b = 0; b < covs.Length; b++)
        {
            while (idx >= 0 && IsGlyphIgnored(buf[idx].GlyphId, flag, gdef)) idx--;
            if (idx < 0 || !covs[b].Contains(buf[idx].GlyphId)) return false;
            idx--;
        }
        return true;
    }

    private static bool MatchCoverageLookahead(List<SubstitutedGlyphEntry> buf, int inputLast, OpenTypeCoverage[] covs, ushort flag, OpenTypeGdefTable? gdef)
    {
        int idx = inputLast + 1;
        for (int l = 0; l < covs.Length; l++)
        {
            while (idx < buf.Count && IsGlyphIgnored(buf[idx].GlyphId, flag, gdef)) idx++;
            if (idx >= buf.Count || !covs[l].Contains(buf[idx].GlyphId)) return false;
            idx++;
        }
        return true;
    }

    private static int FindNextNonIgnored(List<ShapedGlyph> buf, int start, ushort flag, OpenTypeGdefTable? gdef)
    {
        for (int i = start; i < buf.Count; i++)
            if (!IsGlyphIgnored(buf[i].GlyphId, flag, gdef)) return i;
        return -1;
    }

    private static int FindPrevBaseOrMark(List<ShapedGlyph> buf, int start, ushort lookupFlag, OpenTypeGdefTable? gdef, bool isMarkToMark)
    {
        int attachType = (lookupFlag & FlagMarkAttachmentTypeMask) >> 8;
        for (int i = start; i >= 0; i--)
        {
            if (gdef is null || gdef.GlyphClassDef is null) return i;
            ushort g = buf[i].GlyphId;
            GdefGlyphClass cls = gdef.GetGlyphClass(g);
            if (isMarkToMark)
            {
                if (cls == GdefGlyphClass.Mark)
                {
                    if (attachType == 0 || gdef.GetMarkAttachClass(g) == attachType)
                        return i;
                    continue;
                }
                if (cls is GdefGlyphClass.Base or GdefGlyphClass.Ligature)
                {
                    return -1;
                }
            }
            else if (cls is GdefGlyphClass.Base or GdefGlyphClass.Ligature or GdefGlyphClass.Unclassified)
            {
                return i;
            }
        }
        return -1;
    }
}

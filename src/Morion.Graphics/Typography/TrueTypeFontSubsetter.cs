using System.Buffers.Binary;
using System.Text;

namespace Morion.Graphics.Typography;

/// <summary>TrueType 字型子集化結果，包含最小獨立 SFNT 二進位檔與舊/新 GID 對照表。</summary>
public sealed record TrueTypeSubsetResult(
    byte[] FontBytes,
    IReadOnlyDictionary<int, ushort> CodePointToNewGid,
    IReadOnlyDictionary<ushort, ushort> OldGidToNewGid,
    IReadOnlyList<ushort> NewGidToOldGid,
    IReadOnlyDictionary<ushort, int> NewGidToAdvanceWidth1000);

/// <summary>純託管 TrueType 字型子集化器：解析複合字形閉包、壓實 GID、重寫複合索引並輸出含檢查碼之標準 SFNT 二進位檔。</summary>
public static class TrueTypeFontSubsetter
{
    private const ushort FlagArg1And2AreWords = 0x0001;
    private const ushort FlagWeHaveAScale = 0x0008;
    private const ushort FlagMoreComponents = 0x0020;
    private const ushort FlagWeHaveAnXAndYScale = 0x0040;
    private const ushort FlagWeHaveATwoByTwo = 0x0080;

    public static TrueTypeSubsetResult CreateSubset(ParsedFont font, IEnumerable<int> usedCodePoints)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(usedCodePoints);

        var oldGidSet = new SortedSet<ushort> { 0 };
        var codePointToOldGid = new Dictionary<int, ushort>();
        foreach (int cp in usedCodePoints)
        {
            ushort oldGid = font.GetGlyphId(cp);
            oldGidSet.Add(oldGid);
            codePointToOldGid[cp] = oldGid;
        }

        var orderedOldGids = new List<ushort>(oldGidSet);
        var oldToNew = new Dictionary<ushort, ushort>(orderedOldGids.Count);
        for (int i = 0; i < orderedOldGids.Count; i++) oldToNew[orderedOldGids[i]] = (ushort)i;

        var codePointToNewGid = new Dictionary<int, ushort>(codePointToOldGid.Count);
        foreach (KeyValuePair<int, ushort> kvp in codePointToOldGid) codePointToNewGid[kvp.Key] = oldToNew[kvp.Value];

        return BuildSubsetCore(font, orderedOldGids, codePointToNewGid);
    }

    public static TrueTypeSubsetResult CreateSubsetWithGlyphOrder(
        ParsedFont font,
        IReadOnlyList<ushort> orderedOldGids,
        IReadOnlyDictionary<int, ushort> codePointToNewGid)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(orderedOldGids);
        ArgumentNullException.ThrowIfNull(codePointToNewGid);

        var list = new List<ushort>(orderedOldGids.Count + 8);
        var seen = new HashSet<ushort>();
        if (orderedOldGids.Count == 0 || orderedOldGids[0] != 0) { list.Add(0); seen.Add(0); }
        foreach (ushort gid in orderedOldGids)
            if (gid < font.NumGlyphs && seen.Add(gid)) list.Add(gid);

        var oldToFinalNew = new Dictionary<ushort, ushort>(list.Count);
        for (int i = 0; i < list.Count; i++) oldToFinalNew[list[i]] = (ushort)i;

        var remappedCp = new Dictionary<int, ushort>(codePointToNewGid.Count);
        foreach (KeyValuePair<int, ushort> kvp in codePointToNewGid)
        {
            if (kvp.Value < orderedOldGids.Count && oldToFinalNew.TryGetValue(orderedOldGids[kvp.Value], out ushort finalNewGid))
                remappedCp[kvp.Key] = finalNewGid;
            else if (kvp.Value < list.Count)
                remappedCp[kvp.Key] = kvp.Value;
        }

        return BuildSubsetCore(font, list, remappedCp);
    }

    private static TrueTypeSubsetResult BuildSubsetCore(
        ParsedFont font, List<ushort> orderedOldGids, Dictionary<int, ushort> codePointToNewGid)
    {
        ReadOnlySpan<byte> srcGlyf = font.GetTableSpan("glyf");
        ExpandCompositeGlyphClosure(font, srcGlyf, orderedOldGids);

        int newCount = orderedOldGids.Count;
        var oldToNew = new Dictionary<ushort, ushort>(newCount);
        var newGidToWidth1000 = new Dictionary<ushort, int>(newCount);
        for (int i = 0; i < newCount; i++)
        {
            ushort oldGid = orderedOldGids[i];
            oldToNew[oldGid] = (ushort)i;
            newGidToWidth1000[(ushort)i] = font.GetAdvanceWidth1000(oldGid);
        }

        (byte[] glyfBytes, byte[] locaBytes) = BuildGlyfAndLoca(font, srcGlyf, orderedOldGids, oldToNew);
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OS/2"] = BuildOs2(font),
            ["cmap"] = BuildMinimalCmapTable(codePointToNewGid),
            ["glyf"] = glyfBytes,
            ["head"] = BuildHead(font),
            ["hhea"] = BuildHhea(font, (ushort)newCount),
            ["hmtx"] = BuildHmtx(font, orderedOldGids),
            ["loca"] = locaBytes,
            ["maxp"] = BuildMaxp(font, (ushort)newCount),
            ["name"] = BuildMinimalNameTable(font.PostScriptName),
            ["post"] = BuildMinimalPostTable(font)
        };
        if (font.TryGetTableSpan("cvt ", out ReadOnlySpan<byte> cvt) && !cvt.IsEmpty) tables["cvt "] = cvt.ToArray();
        if (font.TryGetTableSpan("fpgm", out ReadOnlySpan<byte> fpgm) && !fpgm.IsEmpty) tables["fpgm"] = fpgm.ToArray();
        if (font.TryGetTableSpan("prep", out ReadOnlySpan<byte> prep) && !prep.IsEmpty) tables["prep"] = prep.ToArray();

        return new TrueTypeSubsetResult(AssembleSfntBinary(tables), codePointToNewGid, oldToNew, orderedOldGids, newGidToWidth1000);
    }

    private static void ExpandCompositeGlyphClosure(ParsedFont font, ReadOnlySpan<byte> srcGlyf, List<ushort> orderedOldGids)
    {
        var seen = new HashSet<ushort>(orderedOldGids);
        for (int idx = 0; idx < orderedOldGids.Count; idx++)
        {
            ushort gid = orderedOldGids[idx];
            if (gid >= font.NumGlyphs || gid + 1 >= font.LocaOffsets.Length) continue;
            int start = font.LocaOffsets[gid], end = font.LocaOffsets[gid + 1], len = end - start;
            if (len < 10 || end > srcGlyf.Length) continue;

            ReadOnlySpan<byte> glyph = srcGlyf.Slice(start, len);
            if (BinaryPrimitives.ReadInt16BigEndian(glyph.Slice(0, 2)) >= 0) continue;

            int pos = 10;
            while (pos + 4 <= glyph.Length)
            {
                ushort flags = BinaryPrimitives.ReadUInt16BigEndian(glyph.Slice(pos, 2));
                ushort compGid = BinaryPrimitives.ReadUInt16BigEndian(glyph.Slice(pos + 2, 2));
                if (compGid < font.NumGlyphs && seen.Add(compGid)) orderedOldGids.Add(compGid);
                pos = AdvanceCompositeComponent(pos, flags);
                if ((flags & FlagMoreComponents) == 0) break;
            }
        }
    }

    private static (byte[] Glyf, byte[] Loca) BuildGlyfAndLoca(
        ParsedFont font, ReadOnlySpan<byte> srcGlyf, List<ushort> orderedOldGids, Dictionary<ushort, ushort> oldToNew)
    {
        int n = orderedOldGids.Count;
        byte[] loca = new byte[(n + 1) * 4];
        using var glyfStream = new MemoryStream(Math.Max(256, n * 64));

        for (int newGid = 0; newGid < n; newGid++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(newGid * 4, 4), (uint)glyfStream.Position);
            ushort oldGid = orderedOldGids[newGid];
            if (oldGid + 1 >= font.LocaOffsets.Length) continue;
            int start = font.LocaOffsets[oldGid], end = font.LocaOffsets[oldGid + 1], len = Math.Max(0, end - start);
            if (len == 0 || end > srcGlyf.Length) continue;

            byte[] glyphCopy = srcGlyf.Slice(start, len).ToArray();
            if (glyphCopy.Length >= 10 && BinaryPrimitives.ReadInt16BigEndian(glyphCopy.AsSpan(0, 2)) < 0)
                RewriteCompositeGlyphIds(glyphCopy, oldToNew);

            glyfStream.Write(glyphCopy);
            int pad = (4 - (glyphCopy.Length & 3)) & 3;
            for (int p = 0; p < pad; p++) glyfStream.WriteByte(0);
        }

        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(n * 4, 4), (uint)glyfStream.Position);
        if (glyfStream.Length == 0) glyfStream.Write([0, 0, 0, 0]);
        return (glyfStream.ToArray(), loca);
    }

    private static void RewriteCompositeGlyphIds(byte[] glyphBytes, Dictionary<ushort, ushort> oldToNew)
    {
        int pos = 10;
        while (pos + 4 <= glyphBytes.Length)
        {
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(glyphBytes.AsSpan(pos, 2));
            ushort oldCompGid = BinaryPrimitives.ReadUInt16BigEndian(glyphBytes.AsSpan(pos + 2, 2));
            ushort newCompGid = oldToNew.TryGetValue(oldCompGid, out ushort mapped) ? mapped : (ushort)0;
            BinaryPrimitives.WriteUInt16BigEndian(glyphBytes.AsSpan(pos + 2, 2), newCompGid);
            pos = AdvanceCompositeComponent(pos, flags);
            if ((flags & FlagMoreComponents) == 0) break;
        }
    }

    private static int AdvanceCompositeComponent(int pos, ushort flags)
    {
        pos += 4 + ((flags & FlagArg1And2AreWords) != 0 ? 4 : 2);
        if ((flags & FlagWeHaveAScale) != 0) pos += 2;
        else if ((flags & FlagWeHaveAnXAndYScale) != 0) pos += 4;
        else if ((flags & FlagWeHaveATwoByTwo) != 0) pos += 8;
        return pos;
    }

    private static byte[] BuildHead(ParsedFont font)
    {
        byte[] head = font.GetTableSpan("head").ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8, 4), 0u);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 1);
        return head;
    }

    private static byte[] BuildHhea(ParsedFont font, ushort newGlyphCount)
    {
        byte[] hhea = font.GetTableSpan("hhea").ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), newGlyphCount);
        return hhea;
    }

    private static byte[] BuildMaxp(ParsedFont font, ushort newGlyphCount)
    {
        byte[] maxp = font.GetTableSpan("maxp").ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), newGlyphCount);
        return maxp;
    }

    private static byte[] BuildHmtx(ParsedFont font, List<ushort> orderedOldGids)
    {
        byte[] hmtx = new byte[orderedOldGids.Count * 4];
        for (int i = 0; i < orderedOldGids.Count; i++)
        {
            ushort oldGid = orderedOldGids[i];
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(i * 4, 2), oldGid < font.AdvanceWidths.Length ? font.AdvanceWidths[oldGid] : (ushort)0);
            BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan(i * 4 + 2, 2), oldGid < font.LeftSideBearings.Length ? font.LeftSideBearings[oldGid] : (short)0);
        }
        return hmtx;
    }

    private static byte[] BuildOs2(ParsedFont font)
    {
        if (font.TryGetTableSpan("OS/2", out ReadOnlySpan<byte> os2) && os2.Length >= 78) return os2.ToArray();
        byte[] minimal = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(minimal.AsSpan(4, 2), 400);
        BinaryPrimitives.WriteUInt16BigEndian(minimal.AsSpan(6, 2), 5);
        BinaryPrimitives.WriteInt16BigEndian(minimal.AsSpan(68, 2), font.Ascender);
        BinaryPrimitives.WriteInt16BigEndian(minimal.AsSpan(70, 2), font.Descender);
        BinaryPrimitives.WriteUInt16BigEndian(minimal.AsSpan(74, 2), (ushort)Math.Max(0, (int)font.Ascender));
        BinaryPrimitives.WriteUInt16BigEndian(minimal.AsSpan(76, 2), (ushort)Math.Max(0, -font.Descender));
        return minimal;
    }

    private static byte[] BuildMinimalNameTable(string postScriptName)
    {
        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(postScriptName);
        ushort[] nameIds = [1, 4, 6];
        int headerLen = 6 + nameIds.Length * 12;
        byte[] table = new byte[headerLen + utf16.Length];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2, 2), (ushort)nameIds.Length);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), (ushort)headerLen);
        for (int i = 0; i < nameIds.Length; i++)
        {
            int off = 6 + i * 12;
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(off, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(off + 2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(off + 4, 2), 0x0409);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(off + 6, 2), nameIds[i]);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(off + 8, 2), (ushort)utf16.Length);
        }
        utf16.CopyTo(table.AsSpan(headerLen));
        return table;
    }

    private static byte[] BuildMinimalPostTable(ParsedFont font)
    {
        byte[] post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post.AsSpan(0, 4), 0x00030000u);
        if (font.TryGetTableSpan("post", out ReadOnlySpan<byte> srcPost) && srcPost.Length >= 32)
            srcPost.Slice(4, 28).CopyTo(post.AsSpan(4));
        return post;
    }

    private static byte[] BuildMinimalCmapTable(Dictionary<int, ushort> codePointToNewGid)
    {
        var bmpEntries = new List<(ushort Cp, ushort Gid)>();
        var allEntries = new List<(int Cp, ushort Gid)>();
        bool hasNonBmp = false;

        foreach (KeyValuePair<int, ushort> kvp in codePointToNewGid)
        {
            if (kvp.Key < 0 || kvp.Value == 0) continue;
            allEntries.Add((kvp.Key, kvp.Value));
            if (kvp.Key <= 0xFFFE) bmpEntries.Add(((ushort)kvp.Key, kvp.Value));
            else if (kvp.Key > 0xFFFF) hasNonBmp = true;
        }

        bmpEntries.Sort(static (a, b) => a.Cp.CompareTo(b.Cp));
        byte[]? fmt4 = BuildCmapFormat4Subtable(bmpEntries);
        if (!hasNonBmp && fmt4 is not null)
        {
            byte[] cmap = new byte[12 + fmt4.Length];
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12u);
            fmt4.CopyTo(cmap.AsSpan(12));
            return cmap;
        }

        allEntries.Sort(static (a, b) => a.Cp.CompareTo(b.Cp));
        byte[] fmt12 = BuildCmapFormat12Subtable(allEntries);
        if (fmt4 is null)
        {
            byte[] fmt12Only = new byte[12 + fmt12.Length];
            BinaryPrimitives.WriteUInt16BigEndian(fmt12Only.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(fmt12Only.AsSpan(4, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(fmt12Only.AsSpan(6, 2), 10);
            BinaryPrimitives.WriteUInt32BigEndian(fmt12Only.AsSpan(8, 4), 12u);
            fmt12.CopyTo(fmt12Only.AsSpan(12));
            return fmt12Only;
        }

        int fmt4Offset = 20, fmt12Offset = fmt4Offset + fmt4.Length;
        byte[] dualCmap = new byte[fmt12Offset + fmt12.Length];
        BinaryPrimitives.WriteUInt16BigEndian(dualCmap.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(dualCmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(dualCmap.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(dualCmap.AsSpan(8, 4), (uint)fmt4Offset);
        BinaryPrimitives.WriteUInt16BigEndian(dualCmap.AsSpan(12, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(dualCmap.AsSpan(14, 2), 10);
        BinaryPrimitives.WriteUInt32BigEndian(dualCmap.AsSpan(16, 4), (uint)fmt12Offset);
        fmt4.CopyTo(dualCmap.AsSpan(fmt4Offset));
        fmt12.CopyTo(dualCmap.AsSpan(fmt12Offset));
        return dualCmap;
    }

    private static byte[]? BuildCmapFormat4Subtable(List<(ushort Cp, ushort Gid)> sortedBmp)
    {
        var segs = new List<(ushort Start, ushort End, short Delta)>();
        for (int i = 0; i < sortedBmp.Count;)
        {
            ushort startCp = sortedBmp[i].Cp, startGid = sortedBmp[i].Gid, endCp = startCp;
            int expectedGid = startGid;
            i++;
            while (i < sortedBmp.Count && sortedBmp[i].Cp == endCp + 1 && sortedBmp[i].Gid == expectedGid + 1)
            {
                endCp = sortedBmp[i].Cp; expectedGid++; i++;
            }
            segs.Add((startCp, endCp, unchecked((short)(startGid - startCp))));
        }

        segs.Add((0xFFFF, 0xFFFF, 1));
        int segCount = segs.Count, segCountX2 = segCount * 2;
        long lengthLong = 16L + (segCountX2 * 4L);
        if (lengthLong > 65535L) return null;
        int length = (int)lengthLong;
        (ushort searchRange, ushort entrySelector, ushort rangeShift) = ComputeBinarySearchHeader(segCount, 2);
        byte[] buf = new byte[length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)length);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), (ushort)segCountX2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), rangeShift);

        int endBase = 14, startBase = endBase + segCountX2 + 2, deltaBase = startBase + segCountX2;
        for (int s = 0; s < segCount; s++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(endBase + s * 2, 2), segs[s].End);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(startBase + s * 2, 2), segs[s].Start);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(deltaBase + s * 2, 2), segs[s].Delta);
        }
        return buf;
    }

    private static byte[] BuildCmapFormat12Subtable(List<(int Cp, ushort Gid)> sortedAll)
    {
        var groups = new List<CmapFormat12Group>();
        for (int i = 0; i < sortedAll.Count;)
        {
            int startCp = sortedAll[i].Cp, startGid = sortedAll[i].Gid, endCp = startCp, expectedGid = startGid;
            i++;
            while (i < sortedAll.Count && sortedAll[i].Cp == endCp + 1 && sortedAll[i].Gid == expectedGid + 1)
            {
                endCp = sortedAll[i].Cp; expectedGid++; i++;
            }
            groups.Add(new CmapFormat12Group(startCp, endCp, startGid));
        }

        int length = 16 + groups.Count * 12;
        byte[] buf = new byte[length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), (uint)length);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), (uint)groups.Count);
        for (int g = 0; g < groups.Count; g++)
        {
            int off = 16 + g * 12;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off, 4), (uint)groups[g].StartCharCode);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 4, 4), (uint)groups[g].EndCharCode);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(off + 8, 4), (uint)groups[g].StartGlyphId);
        }
        return buf;
    }

    private static byte[] AssembleSfntBinary(SortedDictionary<string, byte[]> tables)
    {
        int numTables = tables.Count;
        (ushort searchRange, ushort entrySelector, ushort rangeShift) = ComputeBinarySearchHeader(numTables, 16);
        int headerSize = 12 + numTables * 16, totalSize = headerSize;
        foreach (byte[] t in tables.Values) totalSize += (t.Length + 3) & ~3;

        byte[] sfnt = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)numTables);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(6, 2), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(8, 2), entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(10, 2), rangeShift);

        int dirPos = 12, dataPos = headerSize, headOffset = -1;
        foreach (KeyValuePair<string, byte[]> kvp in tables)
        {
            byte[] payload = kvp.Value;
            Encoding.ASCII.GetBytes(kvp.Key).AsSpan(0, 4).CopyTo(sfnt.AsSpan(dirPos, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(dirPos + 4, 4), ComputeTableChecksum(payload));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(dirPos + 8, 4), (uint)dataPos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(dirPos + 12, 4), (uint)payload.Length);
            dirPos += 16;

            if (kvp.Key.Equals("head", StringComparison.Ordinal)) headOffset = dataPos;
            payload.CopyTo(sfnt.AsSpan(dataPos));
            dataPos += (payload.Length + 3) & ~3;
        }

        if (headOffset >= 0)
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(headOffset + 8, 4), unchecked(0xB1B0AFBAu - ComputeTableChecksum(sfnt)));

        return sfnt;
    }

    internal static uint ComputeTableChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int fullWords = data.Length & ~3;
        for (int i = 0; i < fullWords; i += 4)
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4)));

        int rem = data.Length - fullWords;
        if (rem > 0)
        {
            uint tail = 0;
            for (int r = 0; r < rem; r++) tail |= (uint)data[fullWords + r] << (24 - r * 8);
            sum = unchecked(sum + tail);
        }
        return sum;
    }

    private static (ushort SearchRange, ushort EntrySelector, ushort RangeShift) ComputeBinarySearchHeader(int count, int unitSize)
    {
        int maxPow2 = 1, selector = 0;
        while ((maxPow2 << 1) <= count) { maxPow2 <<= 1; selector++; }
        int searchRange = maxPow2 * unitSize;
        return ((ushort)searchRange, (ushort)selector, (ushort)(count * unitSize - searchRange));
    }
}

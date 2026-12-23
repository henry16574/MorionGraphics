using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Morion.Graphics.Typography;

/// <summary>純託管 WOFF 1.0 (<c>wOFF</c>) 與 WOFF2 (<c>wOF2</c>) 容器解碼器，還原為標準 SFNT 位元組供字型引擎使用。</summary>
public static class WoffFontDecoder
{
    private const uint Woff1Signature = 0x774F4646u; // "wOFF"
    private const uint Woff2Signature = 0x774F4632u; // "wOF2"
    private const uint HeadTag = 0x68656164u;        // "head"
    private const uint HheaTag = 0x68686561u;        // "hhea"
    private const uint MaxpTag = 0x6D617870u;        // "maxp"
    private const uint HmtxTag = 0x686D7478u;        // "hmtx"
    private const uint GlyfTag = 0x676C7966u;        // "glyf"
    private const uint LocaTag = 0x6C6F6361u;        // "loca"
    private const uint MaxUncompressedTableBytes = 64_000_000u;

    private static readonly string[] Woff2KnownTags =
    [
        "cmap", "head", "hhea", "hmtx", "maxp", "name", "OS/2", "post",
        "cvt ", "fpgm", "glyf", "loca", "prep", "CFF ", "VORG", "EBDT",
        "EBLC", "gasp", "hdmx", "kern", "LTSH", "PCLT", "VDMX", "vhea",
        "vmtx", "BASE", "GDEF", "GPOS", "GSUB", "EBSC", "JSTF", "MATH",
        "CBDT", "CBLC", "COLR", "CPAL", "SVG ", "sbix", "acnt", "avar",
        "bdat", "bloc", "bsln", "cvar", "fdsc", "feat", "fmtx", "fvar",
        "gvar", "hsty", "just", "lcar", "mort", "morx", "opbd", "prop",
        "trak", "Zapf", "Silf", "Glat", "Gloc", "Feat", "Sill"
    ];

    public static bool IsWoff(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return false;
        uint sig = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
        return sig is Woff1Signature or Woff2Signature;
    }

    public static byte[] UnwrapToSfntIfNeeded(byte[] fontBytes)
    {
        ArgumentNullException.ThrowIfNull(fontBytes);
        if (fontBytes.Length < 12) return fontBytes;
        uint sig = BinaryPrimitives.ReadUInt32BigEndian(fontBytes.AsSpan(0, 4));
        if (sig == Woff1Signature) return DecodeWoff1(fontBytes);
        if (sig == Woff2Signature) return DecodeWoff2(fontBytes);
        return fontBytes;
    }

    public static byte[] DecodeWoff1(ReadOnlySpan<byte> woff)
    {
        if (woff.Length < 44 || BinaryPrimitives.ReadUInt32BigEndian(woff[..4]) != Woff1Signature)
            throw new InvalidDataException("Invalid WOFF 1.0 signature.");

        uint flavor = BinaryPrimitives.ReadUInt32BigEndian(woff.Slice(4, 4));
        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(woff.Slice(12, 2));
        if (numTables == 0 || 44L + ((long)numTables * 20L) > woff.Length)
            throw new InvalidDataException("Truncated WOFF 1.0 directory.");

        var entries = new (uint Tag, byte[] Data, uint OrigSum)[numTables];
        for (int i = 0; i < numTables; i++)
        {
            int dir = 44 + (i * 20);
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(woff.Slice(dir, 4));
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(woff.Slice(dir + 4, 4));
            uint compLen = BinaryPrimitives.ReadUInt32BigEndian(woff.Slice(dir + 8, 4));
            uint origLen = BinaryPrimitives.ReadUInt32BigEndian(woff.Slice(dir + 12, 4));
            uint origSum = BinaryPrimitives.ReadUInt32BigEndian(woff.Slice(dir + 16, 4));

            if ((long)offset + compLen > woff.Length)
                throw new InvalidDataException("Truncated WOFF 1.0 table payload.");
            if (origLen > MaxUncompressedTableBytes || compLen > origLen)
                throw new InvalidDataException("Invalid WOFF 1.0 table lengths.");

            ReadOnlySpan<byte> raw = woff.Slice((int)offset, (int)compLen);
            byte[] tableData;
            if (compLen == origLen)
            {
                tableData = raw.ToArray();
            }
            else
            {
                try
                {
                    using var ms = new MemoryStream(raw.ToArray());
                    using var z = new ZLibStream(ms, CompressionMode.Decompress);
                    tableData = new byte[origLen];
                    z.ReadExactly(tableData);
                }
                catch (EndOfStreamException ex)
                {
                    throw new InvalidDataException("Truncated WOFF 1.0 compressed table.", ex);
                }
            }
            entries[i] = (tag, tableData, origSum);
        }

        return BuildSfnt(flavor, entries);
    }

    public static byte[] DecodeWoff2(ReadOnlySpan<byte> woff2)
    {
        if (woff2.Length < 48 || BinaryPrimitives.ReadUInt32BigEndian(woff2[..4]) != Woff2Signature)
            throw new InvalidDataException("Invalid WOFF2 signature.");

        uint flavor = BinaryPrimitives.ReadUInt32BigEndian(woff2.Slice(4, 4));
        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(woff2.Slice(12, 2));
        uint totalSfntSize = BinaryPrimitives.ReadUInt32BigEndian(woff2.Slice(16, 4));
        uint totalCompressedSize = BinaryPrimitives.ReadUInt32BigEndian(woff2.Slice(20, 4));
        if (numTables == 0 || totalSfntSize > MaxUncompressedTableBytes)
            throw new InvalidDataException("Invalid WOFF2 header.");

        int pos = 48;
        var tableMeta = new (uint Tag, uint OrigLen, int Transform)[numTables];
        long rawTotal = 0;
        for (int i = 0; i < numTables; i++)
        {
            if (pos >= woff2.Length) throw new InvalidDataException("Truncated WOFF2 table directory.");
            byte flags = woff2[pos++];
            int knownIdx = flags & 0x3F;
            int transform = (flags >> 6) & 0x03;

            uint tag;
            if (knownIdx == 63)
            {
                if (pos + 4 > woff2.Length) throw new InvalidDataException("Truncated WOFF2 custom tag.");
                tag = BinaryPrimitives.ReadUInt32BigEndian(woff2.Slice(pos, 4));
                pos += 4;
            }
            else
            {
                tag = BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes(Woff2KnownTags[knownIdx]));
            }

            uint origLen = ReadUIntBase128(woff2, ref pos);
            uint transformLen = origLen;
            bool isTransformed = tag is GlyfTag or LocaTag ? transform != 3 : transform != 0;
            if (isTransformed)
            {
                transformLen = ReadUIntBase128(woff2, ref pos);
            }

            rawTotal += transformLen;
            if (rawTotal < 0 || rawTotal > MaxUncompressedTableBytes)
                throw new InvalidDataException("WOFF2 uncompressed table stream exceeds limit.");

            tableMeta[i] = (tag, transformLen, transform);
        }

        if (totalCompressedSize > (uint)woff2.Length || (long)pos + totalCompressedSize > woff2.Length)
            throw new InvalidDataException("Truncated WOFF2 Brotli stream.");

        byte[] decompressed = new byte[rawTotal];
        if (!BrotliDecoder.TryDecompress(woff2.Slice(pos, (int)totalCompressedSize), decompressed, out int bytesWritten) || bytesWritten < rawTotal)
        {
            throw new InvalidDataException("WOFF2 Brotli decompression failed.");
        }

        var entries = new (uint Tag, byte[] Data, uint OrigSum)[numTables];
        int dataPos = 0;
        int headIdx = -1, hheaIdx = -1, maxpIdx = -1, hmtxIdx = -1, glyfIdx = -1, locaIdx = -1;
        for (int i = 0; i < numTables; i++)
        {
            int len = (int)tableMeta[i].OrigLen;
            byte[] slice = decompressed.AsSpan(dataPos, len).ToArray();
            dataPos += len;
            uint tag = tableMeta[i].Tag;
            entries[i] = (tag, slice, ComputeTableChecksum(slice));
            if (tag == HeadTag) headIdx = i;
            else if (tag == HheaTag) hheaIdx = i;
            else if (tag == MaxpTag) maxpIdx = i;
            else if (tag == HmtxTag) hmtxIdx = i;
            else if (tag == GlyfTag) glyfIdx = i;
            else if (tag == LocaTag) locaIdx = i;
        }

        short[]? xMinByGlyph = null;
        if (glyfIdx >= 0 && tableMeta[glyfIdx].Transform == 0 && locaIdx >= 0)
        {
            (byte[] glyf, byte[] loca, bool usedLongLoca, short[] xMins) =
                Woff2GlyfReconstructor.ReconstructGlyfAndLoca(entries[glyfIdx].Data);
            xMinByGlyph = xMins;
            entries[glyfIdx] = (entries[glyfIdx].Tag, glyf, ComputeTableChecksum(glyf));
            entries[locaIdx] = (entries[locaIdx].Tag, loca, ComputeTableChecksum(loca));
            if (usedLongLoca && headIdx >= 0 && entries[headIdx].Data.Length >= 54)
            {
                BinaryPrimitives.WriteInt16BigEndian(entries[headIdx].Data.AsSpan(50, 2), 1);
                entries[headIdx] = (entries[headIdx].Tag, entries[headIdx].Data, ComputeTableChecksum(entries[headIdx].Data));
            }
        }

        if (hmtxIdx >= 0 && tableMeta[hmtxIdx].Transform == 1)
        {
            if (hheaIdx < 0 || entries[hheaIdx].Data.Length < 36 || maxpIdx < 0 || entries[maxpIdx].Data.Length < 6)
                throw new InvalidDataException("WOFF2 transformed hmtx requires valid hhea and maxp tables.");

            ushort numHMetrics = BinaryPrimitives.ReadUInt16BigEndian(entries[hheaIdx].Data.AsSpan(34, 2));
            ushort numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(entries[maxpIdx].Data.AsSpan(4, 2));
            if (xMinByGlyph is null)
            {
                if (glyfIdx < 0 || locaIdx < 0 || headIdx < 0 || entries[headIdx].Data.Length < 54)
                    throw new InvalidDataException("WOFF2 transformed hmtx requires glyf, loca, and head tables.");
                short indexToLocFormat = BinaryPrimitives.ReadInt16BigEndian(entries[headIdx].Data.AsSpan(50, 2));
                xMinByGlyph = ExtractXMinByGlyph(entries[glyfIdx].Data, entries[locaIdx].Data, numGlyphs, indexToLocFormat);
            }

            byte[] hmtx = ReconstructTransformedHmtx(entries[hmtxIdx].Data, numHMetrics, numGlyphs, xMinByGlyph);
            entries[hmtxIdx] = (entries[hmtxIdx].Tag, hmtx, ComputeTableChecksum(hmtx));
        }

        return BuildSfnt(flavor, entries);
    }

    private static byte[] ReconstructTransformedHmtx(
        ReadOnlySpan<byte> txHmtx,
        ushort numHMetrics,
        ushort numGlyphs,
        short[] xMinByGlyph)
    {
        if (txHmtx.Length < 1)
            throw new InvalidDataException("Truncated WOFF2 transformed hmtx table.");
        byte flags = txHmtx[0];
        if ((flags & 0xFC) != 0 || (flags & 0x03) == 0)
            throw new InvalidDataException("Invalid WOFF2 transformed hmtx flags.");
        if (numHMetrics == 0 || numHMetrics > numGlyphs || xMinByGlyph.Length < numGlyphs)
            throw new InvalidDataException("Invalid WOFF2 hmtx glyph metric counts.");

        bool omitProportionalLsb = (flags & 0x01) != 0;
        bool omitMonospaceLsb = (flags & 0x02) != 0;
        int monoCount = numGlyphs - numHMetrics;

        long expectedLen = 1L + (numHMetrics * 2L) +
                           (omitProportionalLsb ? 0L : numHMetrics * 2L) +
                           (omitMonospaceLsb ? 0L : monoCount * 2L);
        if (expectedLen > txHmtx.Length)
            throw new InvalidDataException("Truncated WOFF2 transformed hmtx payload.");

        int pos = 1;
        ushort[] advances = new ushort[numHMetrics];
        for (int i = 0; i < numHMetrics; i++)
        {
            advances[i] = BinaryPrimitives.ReadUInt16BigEndian(txHmtx.Slice(pos, 2));
            pos += 2;
        }

        byte[] hmtx = new byte[(numHMetrics * 4) + (monoCount * 2)];
        for (int i = 0; i < numHMetrics; i++)
        {
            short lsb;
            if (omitProportionalLsb)
            {
                lsb = xMinByGlyph[i];
            }
            else
            {
                lsb = BinaryPrimitives.ReadInt16BigEndian(txHmtx.Slice(pos, 2));
                pos += 2;
            }
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(i * 4, 2), advances[i]);
            BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan((i * 4) + 2, 2), lsb);
        }

        int tailOff = numHMetrics * 4;
        for (int i = 0; i < monoCount; i++)
        {
            short lsb;
            if (omitMonospaceLsb)
            {
                lsb = xMinByGlyph[numHMetrics + i];
            }
            else
            {
                lsb = BinaryPrimitives.ReadInt16BigEndian(txHmtx.Slice(pos, 2));
                pos += 2;
            }
            BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan(tailOff + (i * 2), 2), lsb);
        }

        return hmtx;
    }

    private static short[] ExtractXMinByGlyph(
        ReadOnlySpan<byte> glyf,
        ReadOnlySpan<byte> loca,
        ushort numGlyphs,
        short indexToLocFormat)
    {
        short[] xMins = new short[numGlyphs];
        int entrySize = indexToLocFormat == 0 ? 2 : 4;
        if (loca.Length < ((long)numGlyphs + 1) * entrySize)
            throw new InvalidDataException("Truncated loca table while reconstructing WOFF2 hmtx.");

        for (int g = 0; g < numGlyphs; g++)
        {
            uint start = indexToLocFormat == 0
                ? (uint)(BinaryPrimitives.ReadUInt16BigEndian(loca.Slice(g * 2, 2)) * 2)
                : BinaryPrimitives.ReadUInt32BigEndian(loca.Slice(g * 4, 4));
            uint end = indexToLocFormat == 0
                ? (uint)(BinaryPrimitives.ReadUInt16BigEndian(loca.Slice((g + 1) * 2, 2)) * 2)
                : BinaryPrimitives.ReadUInt32BigEndian(loca.Slice((g + 1) * 4, 4));

            if (end > start && end - start >= 4 && end <= (uint)glyf.Length)
            {
                xMins[g] = BinaryPrimitives.ReadInt16BigEndian(glyf.Slice((int)start + 2, 2));
            }
        }
        return xMins;
    }

    private static byte[] BuildSfnt(uint flavor, (uint Tag, byte[] Data, uint Sum)[] entries)
    {
        Array.Sort(entries, static (a, b) => a.Tag.CompareTo(b.Tag));

        int numTables = entries.Length;
        int dirSize = 12 + (numTables * 16);
        int totalSize = dirSize;
        for (int i = 0; i < numTables; i++)
        {
            totalSize += (entries[i].Data.Length + 3) & ~3;
        }

        byte[] sfnt = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), flavor);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)numTables);

        ushort entrySel = 0, searchRange = 16;
        while (searchRange * 2 <= numTables * 16) { searchRange *= 2; entrySel++; }
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(6, 2), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(8, 2), entrySel);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(10, 2), (ushort)((numTables * 16) - searchRange));

        int dataOff = dirSize;
        int headDataOff = -1;
        for (int i = 0; i < numTables; i++)
        {
            uint tag = entries[i].Tag;
            byte[] data = entries[i].Data;
            uint sum = entries[i].Sum;
            if (tag == HeadTag && data.Length >= 12)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 0u);
                sum = ComputeTableChecksum(data);
                headDataOff = dataOff;
            }

            int rec = 12 + (i * 16);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec, 4), tag);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 4, 4), sum);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 8, 4), (uint)dataOff);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 12, 4), (uint)data.Length);
            data.CopyTo(sfnt, dataOff);
            dataOff += (data.Length + 3) & ~3;
        }

        if (headDataOff >= 0 && headDataOff + 12 <= sfnt.Length)
        {
            uint adj = unchecked(0xB1B0AFBAu - ComputeTableChecksum(sfnt));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(headDataOff + 8, 4), adj);
        }
        return sfnt;
    }

    private static uint ReadUIntBase128(ReadOnlySpan<byte> data, ref int pos)
    {
        uint accum = 0;
        for (int i = 0; i < 5; i++)
        {
            if (pos >= data.Length)
                throw new InvalidDataException("Truncated WOFF2 UIntBase128 value.");
            byte b = data[pos++];
            if (i == 0 && b == 0x80)
                throw new InvalidDataException("Invalid WOFF2 UIntBase128 leading zero.");
            if ((accum & 0xFE000000u) != 0)
                throw new InvalidDataException("WOFF2 UIntBase128 overflow.");
            accum = (accum << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) return accum;
        }
        throw new InvalidDataException("WOFF2 UIntBase128 exceeds 5 bytes.");
    }

    private static uint ComputeTableChecksum(ReadOnlySpan<byte> table)
    {
        uint sum = 0;
        int i = 0;
        while (i + 4 <= table.Length)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(table.Slice(i, 4)));
            i += 4;
        }
        if (i < table.Length)
        {
            uint tail = 0;
            for (int b = 0; i + b < table.Length; b++) tail |= (uint)table[i + b] << (24 - (b * 8));
            sum = unchecked(sum + tail);
        }
        return sum;
    }
}

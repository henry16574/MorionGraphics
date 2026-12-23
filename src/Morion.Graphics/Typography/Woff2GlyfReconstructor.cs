using System.Buffers.Binary;

namespace Morion.Graphics.Typography;

/// <summary>
/// 純託管 WOFF2 (Section 5.1) 轉換後 <c>glyf</c> 與 <c>loca</c> 表重建器，
/// 將 WOFF2 變長位元組串流還原為標準 OpenType <c>glyf</c> + <c>loca</c> 二進位結構。
/// </summary>
internal static class Woff2GlyfReconstructor
{
    private const int HeaderSize = 36;
    private const int MaxGlyfBytes = 64_000_000;
    private const int MaxGlyphPoints = 65535;
    private const long MaxShortLocaOffset = 0x1FFFE;

    public static (byte[] Glyf, byte[] Loca, bool UsedLongLoca, short[] XMinByGlyph) ReconstructGlyfAndLoca(
        ReadOnlySpan<byte> transformedGlyf,
        int indexFormatHint = 1)
    {
        if (transformedGlyf.Length < HeaderSize)
            throw new InvalidDataException("Truncated WOFF2 transformed glyf header.");

        _ = indexFormatHint;
        ushort optionFlags = BinaryPrimitives.ReadUInt16BigEndian(transformedGlyf.Slice(2, 2));
        bool hasOverlapSimpleBitmap = (optionFlags & 0x0001) != 0;
        ushort numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(transformedGlyf.Slice(4, 2));
        ushort indexFormat = BinaryPrimitives.ReadUInt16BigEndian(transformedGlyf.Slice(6, 2));

        uint nContourStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(8, 4));
        uint nPointsStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(12, 4));
        uint flagStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(16, 4));
        uint glyphStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(20, 4));
        uint compositeStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(24, 4));
        uint bboxStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(28, 4));
        uint instructionStreamSize = BinaryPrimitives.ReadUInt32BigEndian(transformedGlyf.Slice(32, 4));

        int pos = HeaderSize;
        long totalStreamBytes = (long)pos + nContourStreamSize + nPointsStreamSize + flagStreamSize +
                                glyphStreamSize + compositeStreamSize + bboxStreamSize + instructionStreamSize;
        if (totalStreamBytes > transformedGlyf.Length)
            throw new InvalidDataException("Invalid WOFF2 transformed glyf stream sizes.");

        ReadOnlySpan<byte> nContourS = transformedGlyf.Slice(pos, (int)nContourStreamSize); pos += (int)nContourStreamSize;
        ReadOnlySpan<byte> nPointsS = transformedGlyf.Slice(pos, (int)nPointsStreamSize); pos += (int)nPointsStreamSize;
        ReadOnlySpan<byte> flagS = transformedGlyf.Slice(pos, (int)flagStreamSize); pos += (int)flagStreamSize;
        ReadOnlySpan<byte> glyphS = transformedGlyf.Slice(pos, (int)glyphStreamSize); pos += (int)glyphStreamSize;
        ReadOnlySpan<byte> compS = transformedGlyf.Slice(pos, (int)compositeStreamSize); pos += (int)compositeStreamSize;
        ReadOnlySpan<byte> bboxS = transformedGlyf.Slice(pos, (int)bboxStreamSize); pos += (int)bboxStreamSize;
        ReadOnlySpan<byte> instrS = transformedGlyf.Slice(pos, (int)instructionStreamSize); pos += (int)instructionStreamSize;

        ReadOnlySpan<byte> overlapBitmap = default;
        if (hasOverlapSimpleBitmap)
        {
            int overlapBitmapLen = (numGlyphs + 7) >> 3;
            if (pos + overlapBitmapLen <= transformedGlyf.Length)
            {
                overlapBitmap = transformedGlyf.Slice(pos, overlapBitmapLen);
            }
        }

        if (nContourS.Length < (long)numGlyphs * 2)
            throw new InvalidDataException("Truncated WOFF2 nContour stream.");

        int bitmapBytes = ((numGlyphs + 31) >> 5) << 2;
        if (bboxS.Length < bitmapBytes)
            throw new InvalidDataException("Truncated WOFF2 bbox bitmap.");

        ReadOnlySpan<byte> bboxBitmap = bboxS[..bitmapBytes];
        ReadOnlySpan<byte> bboxVals = bboxS[bitmapBytes..];

        int npPos = 0, flPos = 0, glPos = 0, cmPos = 0, bbPos = 0, inPos = 0;
        uint[] glyphOffsets = new uint[numGlyphs + 1];
        short[] xMinByGlyph = new short[numGlyphs];

        using var glyfMs = new MemoryStream(Math.Min(MaxGlyfBytes, numGlyphs * 32));
        Span<byte> hdr = stackalloc byte[10];
        Span<byte> ilBuf = stackalloc byte[2];

        for (int gid = 0; gid < numGlyphs; gid++)
        {
            if (glyfMs.Position > MaxGlyfBytes)
                throw new InvalidDataException("WOFF2 reconstructed glyf table exceeds size limit.");

            glyphOffsets[gid] = (uint)glyfMs.Position;
            short nContours = BinaryPrimitives.ReadInt16BigEndian(nContourS.Slice(gid * 2, 2));
            bool hasExplicitBbox = (bboxBitmap[gid >> 3] & (0x80 >> (gid & 7))) != 0;

            if (nContours == 0)
            {
                if (hasExplicitBbox)
                    throw new InvalidDataException("WOFF2 empty glyph must not specify explicit bbox.");
                xMinByGlyph[gid] = 0;
                continue;
            }

            if (nContours > 0)
            {
                var endPts = new ushort[nContours];
                int totalPts = 0;
                for (int c = 0; c < nContours; c++)
                {
                    int ptCnt = Read255UInt16(nPointsS, ref npPos);
                    if (ptCnt < 0 || totalPts + ptCnt > MaxGlyphPoints)
                        throw new InvalidDataException("WOFF2 simple glyph point count out of bounds.");
                    totalPts += ptCnt;
                    endPts[c] = totalPts > 0 ? (ushort)(totalPts - 1) : (ushort)0;
                }

                if (totalPts > flagS.Length - flPos)
                    throw new InvalidDataException("Truncated WOFF2 flag stream.");

                byte[] flags = flagS.Slice(flPos, totalPts).ToArray();
                flPos += totalPts;

                short[] xs = new short[totalPts];
                short[] ys = new short[totalPts];
                DecodeTriplets(flags, glyphS, ref glPos, xs, ys);

                short xMin = short.MaxValue, yMin = short.MaxValue, xMax = short.MinValue, yMax = short.MinValue;
                if (hasExplicitBbox)
                {
                    if (bbPos + 8 > bboxVals.Length)
                        throw new InvalidDataException("Truncated WOFF2 bbox stream for simple glyph.");
                    xMin = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos, 2));
                    yMin = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos + 2, 2));
                    xMax = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos + 4, 2));
                    yMax = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos + 6, 2));
                    bbPos += 8;
                }
                else
                {
                    for (int p = 0; p < totalPts; p++)
                    {
                        if (xs[p] < xMin) xMin = xs[p];
                        if (xs[p] > xMax) xMax = xs[p];
                        if (ys[p] < yMin) yMin = ys[p];
                        if (ys[p] > yMax) yMax = ys[p];
                    }
                    if (totalPts == 0) { xMin = yMin = xMax = yMax = 0; }
                }

                xMinByGlyph[gid] = xMin;

                int instrLen = Read255UInt16(glyphS, ref glPos);
                if (instrLen < 0 || instrLen > instrS.Length - inPos)
                    throw new InvalidDataException("Truncated WOFF2 instruction stream for simple glyph.");
                ReadOnlySpan<byte> instr = instrLen > 0 ? instrS.Slice(inPos, instrLen) : [];
                inPos += instrLen;

                bool overlapSimple = !overlapBitmap.IsEmpty &&
                                     (overlapBitmap[gid >> 3] & (0x80 >> (gid & 7))) != 0;
                if (overlapSimple && flags.Length > 0)
                    flags[0] |= 0x40;

                WriteSimpleGlyph(glyfMs, nContours, xMin, yMin, xMax, yMax, endPts, instr, flags, xs, ys);
            }
            else
            {
                if (!hasExplicitBbox || bbPos + 8 > bboxVals.Length)
                    throw new InvalidDataException("WOFF2 composite glyph missing explicit bbox.");

                short xMin = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos, 2));
                short yMin = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos + 2, 2));
                short xMax = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos + 4, 2));
                short yMax = BinaryPrimitives.ReadInt16BigEndian(bboxVals.Slice(bbPos + 6, 2));
                bbPos += 8;
                xMinByGlyph[gid] = xMin;

                int compStart = cmPos;
                int componentCount = 0;
                bool hasInstr = false;
                bool terminated = false;
                while (true)
                {
                    if (cmPos + 4 > compS.Length)
                        throw new InvalidDataException("Truncated WOFF2 composite glyph header.");
                    ushort cFlags = BinaryPrimitives.ReadUInt16BigEndian(compS.Slice(cmPos, 2));
                    int compSize = 4 + ((cFlags & 0x0001) != 0 ? 4 : 2);
                    if ((cFlags & 0x0008) != 0) compSize += 2;
                    else if ((cFlags & 0x0040) != 0) compSize += 4;
                    else if ((cFlags & 0x0080) != 0) compSize += 8;
                    if (compSize > compS.Length - cmPos)
                        throw new InvalidDataException("Truncated WOFF2 composite glyph component.");

                    cmPos += compSize;
                    componentCount++;
                    if ((cFlags & 0x0100) != 0) hasInstr = true;
                    if ((cFlags & 0x0020) == 0)
                    {
                        terminated = true;
                        break;
                    }
                }

                if (componentCount == 0 || !terminated)
                    throw new InvalidDataException("Invalid WOFF2 composite glyph component termination.");

                BinaryPrimitives.WriteInt16BigEndian(hdr[0..2], -1);
                BinaryPrimitives.WriteInt16BigEndian(hdr[2..4], xMin);
                BinaryPrimitives.WriteInt16BigEndian(hdr[4..6], yMin);
                BinaryPrimitives.WriteInt16BigEndian(hdr[6..8], xMax);
                BinaryPrimitives.WriteInt16BigEndian(hdr[8..10], yMax);
                glyfMs.Write(hdr);
                glyfMs.Write(compS[compStart..cmPos]);
                if (hasInstr)
                {
                    int il = Read255UInt16(glyphS, ref glPos);
                    if (il < 0 || il > instrS.Length - inPos)
                        throw new InvalidDataException("Truncated WOFF2 instruction stream for composite glyph.");
                    BinaryPrimitives.WriteUInt16BigEndian(ilBuf, (ushort)il);
                    glyfMs.Write(ilBuf);
                    if (il > 0) glyfMs.Write(instrS.Slice(inPos, il));
                    inPos += il;
                }
            }

            while ((glyfMs.Position & 3) != 0) glyfMs.WriteByte(0);
        }

        if (glyfMs.Position > MaxGlyfBytes)
            throw new InvalidDataException("WOFF2 reconstructed glyf table exceeds size limit.");

        glyphOffsets[numGlyphs] = (uint)glyfMs.Position;
        bool longLoca = indexFormat != 0 || glyfMs.Position > MaxShortLocaOffset;
        byte[] loca = new byte[(numGlyphs + 1) * (longLoca ? 4 : 2)];
        for (int i = 0; i <= numGlyphs; i++)
        {
            if (longLoca)
                BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(i * 4, 4), glyphOffsets[i]);
            else
                BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(i * 2, 2), (ushort)(glyphOffsets[i] >> 1));
        }

        if (glyfMs.Length == 0) glyfMs.Write([0, 0, 0, 0]);
        return (glyfMs.ToArray(), loca, longLoca, xMinByGlyph);
    }

    private static void DecodeTriplets(byte[] flags, ReadOnlySpan<byte> glyphS, ref int pos, short[] xs, short[] ys)
    {
        int cx = 0, cy = 0;
        for (int i = 0; i < flags.Length; i++)
        {
            byte fl = flags[i];
            flags[i] = (fl & 0x80) == 0 ? (byte)1 : (byte)0; // WOFF2 bit7 inverted OnCurve
            int f = fl & 0x7F;
            int dx = 0, dy = 0;

            if (f < 10)
            {
                if (pos + 1 > glyphS.Length)
                    throw new InvalidDataException("Truncated WOFF2 triplet stream (form 0..9).");
                int b0 = glyphS[pos++];
                int mag = ((f >> 1) << 8) + b0;
                dy = (f & 1) != 0 ? mag : -mag;
                dx = 0;
            }
            else if (f < 20)
            {
                if (pos + 1 > glyphS.Length)
                    throw new InvalidDataException("Truncated WOFF2 triplet stream (form 10..19).");
                int b0 = glyphS[pos++];
                int mag = (((f - 10) >> 1) << 8) + b0;
                dx = ((f & 1) != 0) ? mag : -mag;
            }
            else if (f < 84)
            {
                if (pos + 1 > glyphS.Length)
                    throw new InvalidDataException("Truncated WOFF2 triplet stream (form 20..83).");
                int b0 = glyphS[pos++];
                int m = f - 20;
                int xMag = 1 + ((m & 0x30) + (b0 >> 4));
                int yMag = 1 + (((m & 0x0C) << 2) + (b0 & 0x0F));
                dx = (f & 1) != 0 ? xMag : -xMag;
                dy = (f & 2) != 0 ? yMag : -yMag;
            }
            else if (f < 120)
            {
                if (pos + 2 > glyphS.Length)
                    throw new InvalidDataException("Truncated WOFF2 triplet stream (form 84..119).");
                int b0 = glyphS[pos++], b1 = glyphS[pos++];
                int m = f - 84;
                int xMag = 1 + ((m / 12) << 8) + b0;
                int yMag = 1 + (((m % 12) >> 2) << 8) + b1;
                dx = (f & 1) != 0 ? xMag : -xMag;
                dy = (f & 2) != 0 ? yMag : -yMag;
            }
            else if (f < 124)
            {
                if (pos + 3 > glyphS.Length)
                    throw new InvalidDataException("Truncated WOFF2 triplet stream (form 120..123).");
                int b0 = glyphS[pos++], b1 = glyphS[pos++], b2 = glyphS[pos++];
                int xMag = (b0 << 4) | (b1 >> 4);
                int yMag = ((b1 & 0x0F) << 8) | b2;
                dx = (f & 1) != 0 ? xMag : -xMag;
                dy = (f & 2) != 0 ? yMag : -yMag;
            }
            else
            {
                if (pos + 4 > glyphS.Length)
                    throw new InvalidDataException("Truncated WOFF2 triplet stream (form 124..127).");
                int xMag = BinaryPrimitives.ReadUInt16BigEndian(glyphS.Slice(pos, 2));
                int yMag = BinaryPrimitives.ReadUInt16BigEndian(glyphS.Slice(pos + 2, 2));
                pos += 4;
                dx = (f & 1) != 0 ? xMag : -xMag;
                dy = (f & 2) != 0 ? yMag : -yMag;
            }

            cx += dx; cy += dy;
            xs[i] = (short)cx; ys[i] = (short)cy;
        }
    }

    private static void WriteSimpleGlyph(
        MemoryStream ms, short nContours, short xMin, short yMin, short xMax, short yMax,
        ushort[] endPts, ReadOnlySpan<byte> instr, byte[] flags, short[] xs, short[] ys)
    {
        Span<byte> buf = stackalloc byte[10];
        BinaryPrimitives.WriteInt16BigEndian(buf[0..2], nContours);
        BinaryPrimitives.WriteInt16BigEndian(buf[2..4], xMin);
        BinaryPrimitives.WriteInt16BigEndian(buf[4..6], yMin);
        BinaryPrimitives.WriteInt16BigEndian(buf[6..8], xMax);
        BinaryPrimitives.WriteInt16BigEndian(buf[8..10], yMax);
        ms.Write(buf);

        Span<byte> u2 = stackalloc byte[2];
        foreach (ushort ep in endPts) { BinaryPrimitives.WriteUInt16BigEndian(u2, ep); ms.Write(u2); }
        BinaryPrimitives.WriteUInt16BigEndian(u2, (ushort)instr.Length);
        ms.Write(u2);
        if (!instr.IsEmpty) ms.Write(instr);

        for (int i = 0; i < flags.Length; i++)
            ms.WriteByte(i == 0 ? (byte)(flags[0] & 0x41) : (byte)(flags[i] & 1));
        int px = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            short dx = (short)(xs[i] - px); px = xs[i];
            BinaryPrimitives.WriteInt16BigEndian(u2, dx);
            ms.Write(u2);
        }
        int py = 0;
        for (int i = 0; i < ys.Length; i++)
        {
            short dy = (short)(ys[i] - py); py = ys[i];
            BinaryPrimitives.WriteInt16BigEndian(u2, dy);
            ms.Write(u2);
        }
    }

    private static int Read255UInt16(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos >= s.Length)
            throw new InvalidDataException("Truncated WOFF2 255UInt16 value.");
        byte code = s[pos++];
        if (code == 253)
        {
            if (pos + 2 > s.Length)
                throw new InvalidDataException("Truncated WOFF2 255UInt16 uint16 payload.");
            int v = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(pos, 2));
            pos += 2;
            return v;
        }
        if (code == 255)
        {
            if (pos >= s.Length)
                throw new InvalidDataException("Truncated WOFF2 255UInt16 +253 payload.");
            return s[pos++] + 253;
        }
        if (code == 254)
        {
            if (pos >= s.Length)
                throw new InvalidDataException("Truncated WOFF2 255UInt16 +506 payload.");
            return s[pos++] + (253 * 2);
        }
        return code;
    }
}

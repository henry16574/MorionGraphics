using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Typography;

/// <summary>純託管 OpenType CFF (<c>.otf</c>) Type 2 CharString 向量輪廓解碼器。</summary>
public static class CffGlyphOutlineDecoder
{
    public static VectorPath DecodeToVectorPath(
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        float offsetX = 0f,
        float offsetY = 0f,
        bool synthItalic = false)
    {
        var path = new VectorPath { FillType = PathFillType.Winding };
        ArgumentNullException.ThrowIfNull(font);
        if (!font.IsCffOpenType || fontSizePx <= 0f || glyphId >= font.NumGlyphs ||
            !font.TryGetTableSpan("CFF ", out ReadOnlySpan<byte> cff))
        {
            return path;
        }

        if (!TryGetCffInfo(font, cff, out CffInfo? info) || glyphId >= info.CharStrings.Count)
            return path;

        (float m00, float m01, float m10, float m11, float m20, float m21) =
            info.GetEffectiveMatrix(glyphId, font.UnitsPerEm, fontSizePx);
        ReadOnlySpan<byte> cs = cff.Slice(info.CharStrings[glyphId].Offset, info.CharStrings[glyphId].Length);
        List<IndexSlice> localSubrs = info.GetLocalSubrsForGlyph(glyphId);
        var ctx = new CharStringContext(cff, info.GlobalSubrs, localSubrs, m00, m01, m10, m11, m20, m21, offsetX, offsetY, synthItalic, path);
        ctx.Execute(cs);
        return path;
    }

    internal static List<GlyphEdge> DecodeEdges(ParsedFont font, ushort glyphId, float fontSizePx, bool synthItalic = false)
        => DecodeEdgesWithStems(font, glyphId, fontSizePx, synthItalic).Edges;

    internal static (List<GlyphEdge> Edges, List<GlyphEdge> HorizontalStems) DecodeEdgesWithStems(
        ParsedFont font, ushort glyphId, float fontSizePx, bool synthItalic = false)
    {
        VectorPath path = DecodeToVectorPath(font, glyphId, fontSizePx, 0f, 0f, synthItalic);
        if (path.IsEmpty) return ([], []);
        List<VectorPath.FlattenedContour> contours = path.Flatten(0.25f);
        var edges = new List<GlyphEdge>(contours.Count * 16);
        var horizontalStems = new List<GlyphEdge>(16);
        for (int c = 0; c < contours.Count; c++)
        {
            IReadOnlyList<PointF> pts = contours[c].Points;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                AddFlattenedEdge(pts[i], pts[i + 1], edges, horizontalStems);
            }
            if (pts.Count >= 2)
                AddFlattenedEdge(pts[^1], pts[0], edges, horizontalStems);
        }
        return (edges, horizontalStems);
    }

    private static void AddFlattenedEdge(PointF a, PointF b, List<GlyphEdge> edges, List<GlyphEdge> horizontalStems)
    {
        if (MathF.Abs(a.Y - b.Y) <= 1e-5f)
        {
            if (MathF.Abs(a.X - b.X) >= 0.45f)
                horizontalStems.Add(new GlyphEdge(a.X, a.Y, b.X, b.Y));
            return;
        }
        edges.Add(new GlyphEdge(a.X, a.Y, b.X, b.Y));
    }

    private static readonly ConditionalWeakTable<ParsedFont, CffInfo?> CffCache = new();

    private readonly record struct IndexSlice(int Offset, int Length);

    private sealed class CffInfo(
        List<IndexSlice> charStrings,
        List<IndexSlice> globalSubrs,
        List<IndexSlice> localSubrs,
        List<IndexSlice>[]? fdLocalSubrs,
        byte[]? fdByGlyph,
        double[]? fontMatrix,
        double[]?[]? fdFontMatrices)
    {
        public List<IndexSlice> CharStrings { get; } = charStrings;
        public List<IndexSlice> GlobalSubrs { get; } = globalSubrs;

        public List<IndexSlice> GetLocalSubrsForGlyph(ushort glyphId)
        {
            if (fdLocalSubrs is not null && fdByGlyph is not null && glyphId < fdByGlyph.Length)
            {
                byte fd = fdByGlyph[glyphId];
                if (fd < fdLocalSubrs.Length) return fdLocalSubrs[fd];
            }
            return localSubrs;
        }

        public (float M00, float M01, float M10, float M11, float M20, float M21) GetEffectiveMatrix(
            ushort glyphId, int unitsPerEm, float fontSizePx)
        {
            double[]? fdMat = null;
            if (fdFontMatrices is not null && fdByGlyph is not null && glyphId < fdByGlyph.Length)
            {
                byte fd = fdByGlyph[glyphId];
                if (fd < fdFontMatrices.Length) fdMat = fdFontMatrices[fd];
            }

            if (fontMatrix is null && fdMat is null)
            {
                float s = fontSizePx / Math.Max(1, unitsPerEm);
                return (s, 0f, 0f, s, 0f, 0f);
            }

            double[] m;
            if (fdMat is not null && fontMatrix is not null)
            {
                // Compose FD FontMatrix * Top FontMatrix
                m =
                [
                    (fdMat[0] * fontMatrix[0]) + (fdMat[1] * fontMatrix[2]),
                    (fdMat[0] * fontMatrix[1]) + (fdMat[1] * fontMatrix[3]),
                    (fdMat[2] * fontMatrix[0]) + (fdMat[3] * fontMatrix[2]),
                    (fdMat[2] * fontMatrix[1]) + (fdMat[3] * fontMatrix[3]),
                    (fdMat[4] * fontMatrix[0]) + (fdMat[5] * fontMatrix[2]) + fontMatrix[4],
                    (fdMat[4] * fontMatrix[1]) + (fdMat[5] * fontMatrix[3]) + fontMatrix[5]
                ];
            }
            else
            {
                m = fdMat ?? fontMatrix!;
            }

            return (
                (float)(m[0] * fontSizePx),
                (float)(m[1] * fontSizePx),
                (float)(m[2] * fontSizePx),
                (float)(m[3] * fontSizePx),
                (float)(m[4] * fontSizePx),
                (float)(m[5] * fontSizePx));
        }
    }

    private static bool TryGetCffInfo(ParsedFont font, ReadOnlySpan<byte> cff, out CffInfo info)
    {
        if (CffCache.TryGetValue(font, out CffInfo? cached))
        {
            info = cached!;
            return cached is not null;
        }

        CffInfo? parsed = TryParseCffData(cff);
        CffCache.AddOrUpdate(font, parsed);
        info = parsed!;
        return parsed is not null;
    }

    private static CffInfo? TryParseCffData(ReadOnlySpan<byte> cff)
    {
        if (cff.Length < 4) return null;
        int pos = cff[2]; // hdrSize

        if (!TryReadIndex(cff, ref pos, out _)) return null; // Name INDEX
        if (!TryReadIndex(cff, ref pos, out List<IndexSlice> topDictIdx) || topDictIdx.Count == 0) return null;
        if (!TryReadIndex(cff, ref pos, out _)) return null; // String INDEX
        if (!TryReadIndex(cff, ref pos, out List<IndexSlice> globalSubrs)) return null;

        ReadOnlySpan<byte> topDict = cff.Slice(topDictIdx[0].Offset, topDictIdx[0].Length);
        int charStringsOff = 0, privateSize = 0, privateOff = 0, fdArrayOff = 0, fdSelectOff = 0;
        double[]? topFontMatrix = null;
        ParseDict(topDict, (op, args) =>
        {
            if (op == 17 && args.Count >= 1) charStringsOff = (int)args[0];
            else if (op == 18 && args.Count >= 2) { privateSize = (int)args[0]; privateOff = (int)args[1]; }
            else if (op == 1207 && args.Count >= 6) topFontMatrix = [args[0], args[1], args[2], args[3], args[4], args[5]];
            else if (op == 1236 && args.Count >= 1) fdArrayOff = (int)args[0];
            else if (op == 1237 && args.Count >= 1) fdSelectOff = (int)args[0];
        });

        if (charStringsOff <= 0 || charStringsOff >= cff.Length) return null;
        int csPos = charStringsOff;
        if (!TryReadIndex(cff, ref csPos, out List<IndexSlice> charStrings)) return null;

        List<IndexSlice> localSubrs = ReadLocalSubrs(cff, privateOff, privateSize);
        List<IndexSlice>[]? fdLocalSubrs = null;
        double[]?[]? fdFontMatrices = null;
        byte[]? fdByGlyph = null;

        if (fdArrayOff > 0 && fdArrayOff < cff.Length)
        {
            int fdPos = fdArrayOff;
            if (TryReadIndex(cff, ref fdPos, out List<IndexSlice> fdDicts) && fdDicts.Count > 0)
            {
                fdLocalSubrs = new List<IndexSlice>[fdDicts.Count];
                fdFontMatrices = new double[]?[fdDicts.Count];
                for (int f = 0; f < fdDicts.Count; f++)
                {
                    int pSize = 0, pOff = 0;
                    double[]? fm = null;
                    ParseDict(cff.Slice(fdDicts[f].Offset, fdDicts[f].Length), (op, args) =>
                    {
                        if (op == 18 && args.Count >= 2) { pSize = (int)args[0]; pOff = (int)args[1]; }
                        else if (op == 1207 && args.Count >= 6) fm = [args[0], args[1], args[2], args[3], args[4], args[5]];
                    });
                    fdLocalSubrs[f] = ReadLocalSubrs(cff, pOff, pSize);
                    fdFontMatrices[f] = fm;
                }
            }
        }

        if (fdSelectOff > 0 && fdSelectOff < cff.Length && fdLocalSubrs is not null)
        {
            fdByGlyph = ParseFdSelect(cff, fdSelectOff, charStrings.Count);
        }

        return new CffInfo(charStrings, globalSubrs, localSubrs, fdLocalSubrs, fdByGlyph, topFontMatrix, fdFontMatrices);
    }

    private static List<IndexSlice> ReadLocalSubrs(ReadOnlySpan<byte> cff, int privateOff, int privateSize)
    {
        if (privateSize <= 0 || privateOff <= 0 || privateOff + privateSize > cff.Length) return [];
        int localSubrRel = 0;
        ParseDict(cff.Slice(privateOff, privateSize), (op, args) =>
        {
            if (op == 19 && args.Count >= 1) localSubrRel = (int)args[0];
        });
        if (localSubrRel > 0 && privateOff + localSubrRel < cff.Length)
        {
            int lPos = privateOff + localSubrRel;
            if (TryReadIndex(cff, ref lPos, out List<IndexSlice> subrs)) return subrs;
        }
        return [];
    }

    private static byte[]? ParseFdSelect(ReadOnlySpan<byte> cff, int off, int glyphCount)
    {
        if (off >= cff.Length || glyphCount <= 0) return null;
        byte format = cff[off];
        if (format == 0)
        {
            if (off + 1 + glyphCount > cff.Length) return null;
            return cff.Slice(off + 1, glyphCount).ToArray();
        }

        var result = new byte[glyphCount];
        if (format == 3)
        {
            if (off + 3 > cff.Length) return null;
            ushort nRanges = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(off + 1, 2));
            if (off + 3 + (nRanges * 3) + 2 > cff.Length) return null;
            int cur = off + 3;
            for (int r = 0; r < nRanges; r++)
            {
                ushort first = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(cur, 2));
                byte fd = cff[cur + 2];
                ushort sentinelOrNext = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(cur + 3, 2));
                cur += 3;
                int start = Math.Clamp((int)first, 0, glyphCount);
                int end = Math.Clamp((int)sentinelOrNext, start, glyphCount);
                result.AsSpan(start, end - start).Fill(fd);
            }
            return result;
        }

        if (format == 4)
        {
            if (off + 5 > cff.Length) return null;
            uint nRanges = BinaryPrimitives.ReadUInt32BigEndian(cff.Slice(off + 1, 4));
            if (nRanges > int.MaxValue / 6 || off + 5L + (nRanges * 6L) + 4L > cff.Length) return null;
            int cur = off + 5;
            for (uint r = 0; r < nRanges; r++)
            {
                uint first = BinaryPrimitives.ReadUInt32BigEndian(cff.Slice(cur, 4));
                ushort fd = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(cur + 4, 2));
                uint sentinelOrNext = BinaryPrimitives.ReadUInt32BigEndian(cff.Slice(cur + 6, 4));
                cur += 6;
                int start = (int)Math.Min(first, (uint)glyphCount);
                int end = (int)Math.Clamp(sentinelOrNext, (uint)start, (uint)glyphCount);
                result.AsSpan(start, end - start).Fill((byte)Math.Min(fd, (ushort)255));
            }
            return result;
        }

        return null;
    }

    private static bool TryReadIndex(ReadOnlySpan<byte> cff, ref int pos, out List<IndexSlice> slices)
    {
        slices = [];
        if (pos + 2 > cff.Length) return false;
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(pos, 2));
        pos += 2;
        if (count == 0) return true;
        if (pos >= cff.Length) return false;

        byte offSize = cff[pos++];
        long offArrayBytes = ((long)count + 1L) * offSize;
        if (offSize is < 1 or > 4 || pos + offArrayBytes > cff.Length) return false;

        uint[] offsets = new uint[count + 1];
        for (int i = 0; i <= count; i++)
        {
            uint val = 0;
            for (int b = 0; b < offSize; b++) val = (val << 8) | cff[pos++];
            offsets[i] = val;
        }

        long dataBase = pos - 1L;
        for (int i = 0; i < count; i++)
        {
            if (offsets[i] < 1 || offsets[i + 1] < offsets[i]) return false;
            long start = dataBase + offsets[i];
            long end = dataBase + offsets[i + 1];
            if (start < 0 || end > cff.Length || end - start > int.MaxValue) return false;
            slices.Add(new IndexSlice((int)start, (int)(end - start)));
        }
        long endPos = dataBase + offsets[count];
        if (endPos < 0 || endPos > cff.Length) return false;
        pos = (int)endPos;
        return true;
    }

    private static void ParseDict(ReadOnlySpan<byte> dict, Action<int, List<double>> onOp)
    {
        var stack = new List<double>(8);
        int i = 0;
        while (i < dict.Length)
        {
            byte b0 = dict[i++];
            if (b0 <= 21)
            {
                int op = b0 == 12 && i < dict.Length ? (1200 + dict[i++]) : b0;
                onOp(op, stack);
                stack.Clear();
            }
            else if (b0 == 28 && i + 2 <= dict.Length)
            {
                stack.Add(BinaryPrimitives.ReadInt16BigEndian(dict.Slice(i, 2)));
                i += 2;
            }
            else if (b0 == 29 && i + 4 <= dict.Length)
            {
                stack.Add(BinaryPrimitives.ReadInt32BigEndian(dict.Slice(i, 4)));
                i += 4;
            }
            else if (b0 == 30)
            {
                stack.Add(DecodeBcdFloat(dict, ref i));
            }
            else if (b0 is >= 32 and <= 246)
            {
                stack.Add(b0 - 139);
            }
            else if (b0 is >= 247 and <= 250 && i < dict.Length)
            {
                stack.Add(((b0 - 247) * 256) + dict[i++] + 108);
            }
            else if (b0 is >= 251 and <= 254 && i < dict.Length)
            {
                stack.Add(-((b0 - 251) * 256) - dict[i++] - 108);
            }
        }
    }

    private static double DecodeBcdFloat(ReadOnlySpan<byte> dict, ref int i)
    {
        Span<char> buf = stackalloc char[64];
        int len = 0;
        bool done = false;
        while (i < dict.Length && !done)
        {
            byte b = dict[i++];
            for (int shift = 4; shift >= 0; shift -= 4)
            {
                int nib = (b >> shift) & 0x0F;
                if (nib == 0x0F) { done = true; break; }
                if (len + 2 >= buf.Length) continue;
                switch (nib)
                {
                    case <= 9: buf[len++] = (char)('0' + nib); break;
                    case 0x0A: buf[len++] = '.'; break;
                    case 0x0B: buf[len++] = 'E'; break;
                    case 0x0C: buf[len++] = 'E'; buf[len++] = '-'; break;
                    case 0x0E: buf[len++] = '-'; break;
                }
            }
        }
        return len > 0 && double.TryParse(buf[..len], NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            ? val
            : 0.0;
    }

    private ref struct CharStringContext(
        ReadOnlySpan<byte> cff, List<IndexSlice> globalSubrs, List<IndexSlice> localSubrs,
        float m00, float m01, float m10, float m11, float m20, float m21,
        float ox, float oy, bool synthItalic, VectorPath path)
    {
        private readonly ReadOnlySpan<byte> _cff = cff;
        private readonly List<IndexSlice> _globalSubrs = globalSubrs;
        private readonly List<IndexSlice> _localSubrs = localSubrs;
        private readonly float _m00 = m00;
        private readonly float _m01 = m01;
        private readonly float _m10 = m10;
        private readonly float _m11 = m11;
        private readonly float _m20 = m20;
        private readonly float _m21 = m21;
        private readonly float _ox = ox;
        private readonly float _oy = oy;
        private readonly bool _synthItalic = synthItalic;
        private readonly VectorPath _path = path;
        private readonly List<float> _stack = new(48);
        private float _cx, _cy;
        private bool _inContour;
        private bool _hasWidth;
        private bool _ended;
        private int _stemCount;

        public void Execute(ReadOnlySpan<byte> cs, int depth = 0)
        {
            if (depth > 16 || _ended) return;
            int i = 0;
            while (i < cs.Length && !_ended)
            {
                byte b0 = cs[i++];
                if (b0 == 28 && i + 2 <= cs.Length)
                {
                    _stack.Add(BinaryPrimitives.ReadInt16BigEndian(cs.Slice(i, 2)));
                    i += 2;
                    continue;
                }
                if (b0 == 255 && i + 4 <= cs.Length)
                {
                    _stack.Add(BinaryPrimitives.ReadInt32BigEndian(cs.Slice(i, 4)) / 65536f);
                    i += 4;
                    continue;
                }
                if (b0 >= 32)
                {
                    _stack.Add(DecodeNumber(cs, ref i, b0));
                    continue;
                }

                switch (b0)
                {
                    case 1: case 3: case 18: case 23: // stems
                        ConsumeWidthIfOdd(0);
                        _stemCount += _stack.Count / 2;
                        _stack.Clear();
                        break;
                    case 19: case 20: // hintmask / cntrmask
                        ConsumeWidthIfOdd(0);
                        _stemCount += _stack.Count / 2;
                        _stack.Clear();
                        i += (_stemCount + 7) >> 3;
                        break;
                    case 4: // vmoveto
                        ConsumeWidthIfOdd(1);
                        if (_stack.Count >= 1) MoveRel(0f, _stack[^1]);
                        _stack.Clear();
                        break;
                    case 22: // hmoveto
                        ConsumeWidthIfOdd(1);
                        if (_stack.Count >= 1) MoveRel(_stack[^1], 0f);
                        _stack.Clear();
                        break;
                    case 21: // rmoveto
                        ConsumeWidthIfOdd(2);
                        if (_stack.Count >= 2) MoveRel(_stack[0], _stack[1]);
                        _stack.Clear();
                        break;
                    case 5: // rlineto
                        for (int k = 0; k + 1 < _stack.Count; k += 2) LineRel(_stack[k], _stack[k + 1]);
                        _stack.Clear();
                        break;
                    case 6: // hlineto
                        for (int k = 0; k < _stack.Count; k++)
                            if ((k & 1) == 0) LineRel(_stack[k], 0f); else LineRel(0f, _stack[k]);
                        _stack.Clear();
                        break;
                    case 7: // vlineto
                        for (int k = 0; k < _stack.Count; k++)
                            if ((k & 1) == 0) LineRel(0f, _stack[k]); else LineRel(_stack[k], 0f);
                        _stack.Clear();
                        break;
                    case 8: // rrcurveto
                        for (int k = 0; k + 5 < _stack.Count; k += 6)
                            CubicRel(_stack[k], _stack[k + 1], _stack[k + 2], _stack[k + 3], _stack[k + 4], _stack[k + 5]);
                        _stack.Clear();
                        break;
                    case 27: // hhcurveto
                    {
                        int k = (_stack.Count & 1) != 0 ? 1 : 0;
                        float dy1 = k == 1 ? _stack[0] : 0f;
                        for (; k + 3 < _stack.Count; k += 4)
                        {
                            CubicRel(_stack[k], dy1, _stack[k + 1], _stack[k + 2], _stack[k + 3], 0f);
                            dy1 = 0f;
                        }
                        _stack.Clear();
                        break;
                    }
                    case 26: // vvcurveto
                    {
                        int k = (_stack.Count & 1) != 0 ? 1 : 0;
                        float dx1 = k == 1 ? _stack[0] : 0f;
                        for (; k + 3 < _stack.Count; k += 4)
                        {
                            CubicRel(dx1, _stack[k], _stack[k + 1], _stack[k + 2], 0f, _stack[k + 3]);
                            dx1 = 0f;
                        }
                        _stack.Clear();
                        break;
                    }
                    case 30: // vhcurveto
                    case 31: // hvcurveto
                    {
                        bool vertFirst = b0 == 30;
                        int k = 0;
                        while (k + 3 < _stack.Count)
                        {
                            bool lastExtra = k + 5 == _stack.Count;
                            float extra = lastExtra ? _stack[k + 4] : 0f;
                            if (vertFirst) CubicRel(0f, _stack[k], _stack[k + 1], _stack[k + 2], _stack[k + 3], extra);
                            else CubicRel(_stack[k], 0f, _stack[k + 1], _stack[k + 2], extra, _stack[k + 3]);
                            k += lastExtra ? 5 : 4;
                            vertFirst = !vertFirst;
                        }
                        _stack.Clear();
                        break;
                    }
                    case 24: // rcurveline
                    {
                        int k = 0;
                        for (; k + 7 < _stack.Count; k += 6)
                            CubicRel(_stack[k], _stack[k + 1], _stack[k + 2], _stack[k + 3], _stack[k + 4], _stack[k + 5]);
                        if (k + 1 < _stack.Count) LineRel(_stack[k], _stack[k + 1]);
                        _stack.Clear();
                        break;
                    }
                    case 25: // rlinecurve
                    {
                        int k = 0;
                        for (; k + 7 < _stack.Count; k += 2)
                            LineRel(_stack[k], _stack[k + 1]);
                        if (k + 5 < _stack.Count)
                            CubicRel(_stack[k], _stack[k + 1], _stack[k + 2], _stack[k + 3], _stack[k + 4], _stack[k + 5]);
                        _stack.Clear();
                        break;
                    }
                    case 10: // callsubr
                        InvokeSubr(_localSubrs, depth);
                        if (_ended) return;
                        break;
                    case 29: // callgsubr
                        InvokeSubr(_globalSubrs, depth);
                        if (_ended) return;
                        break;
                    case 11: // return
                        return;
                    case 14: // endchar
                        if (_inContour)
                        {
                            _path.Close();
                            _inContour = false;
                        }
                        _stack.Clear();
                        _ended = true;
                        return;
                    case 12 when i < cs.Length:
                        byte ext = cs[i++];
                        if (ext == 34 && _stack.Count >= 7) // hflex
                        {
                            CubicRel(_stack[0], 0f, _stack[1], _stack[2], _stack[3], 0f);
                            CubicRel(_stack[4], 0f, _stack[5], -_stack[2], _stack[6], 0f);
                        }
                        else if (ext == 35 && _stack.Count >= 13) // flex
                        {
                            CubicRel(_stack[0], _stack[1], _stack[2], _stack[3], _stack[4], _stack[5]);
                            CubicRel(_stack[6], _stack[7], _stack[8], _stack[9], _stack[10], _stack[11]);
                        }
                        else if (ext == 36 && _stack.Count >= 9) // hflex1
                        {
                            CubicRel(_stack[0], _stack[1], _stack[2], _stack[3], _stack[4], 0f);
                            CubicRel(_stack[5], 0f, _stack[6], _stack[7], _stack[8], -(_stack[1] + _stack[3] + _stack[7]));
                        }
                        else if (ext == 37 && _stack.Count >= 11) // flex1
                        {
                            float sumDx = _stack[0] + _stack[2] + _stack[4] + _stack[6] + _stack[8];
                            float sumDy = _stack[1] + _stack[3] + _stack[5] + _stack[7] + _stack[9];
                            bool horiz = MathF.Abs(sumDx) > MathF.Abs(sumDy);
                            float dx6 = horiz ? _stack[10] : -sumDx;
                            float dy6 = horiz ? -sumDy : _stack[10];
                            CubicRel(_stack[0], _stack[1], _stack[2], _stack[3], _stack[4], _stack[5]);
                            CubicRel(_stack[6], _stack[7], _stack[8], _stack[9], dx6, dy6);
                        }
                        _stack.Clear();
                        break;
                }
            }
        }

        private void InvokeSubr(List<IndexSlice> subrs, int depth)
        {
            if (_stack.Count == 0) return;
            int rawIdx = (int)_stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            if (subrs.Count == 0) return;
            int bias = subrs.Count < 1240 ? 107 : (subrs.Count < 33900 ? 1131 : 32768);
            int idx = rawIdx + bias;
            if ((uint)idx < (uint)subrs.Count)
            {
                IndexSlice s = subrs[idx];
                Execute(_cff.Slice(s.Offset, s.Length), depth + 1);
            }
        }

        private void ConsumeWidthIfOdd(int minArgs)
        {
            if (!_hasWidth && (_stack.Count & 1) != (minArgs & 1) && _stack.Count > minArgs)
            {
                _stack.RemoveAt(0);
                _hasWidth = true;
            }
            _hasWidth = true;
        }

        private void MoveRel(float dx, float dy)
        {
            if (_inContour) _path.Close();
            _cx += dx; _cy += dy;
            _path.MoveTo(Map(_cx, _cy));
            _inContour = true;
        }

        private void LineRel(float dx, float dy)
        {
            _cx += dx; _cy += dy;
            _path.LineTo(Map(_cx, _cy));
        }

        private void CubicRel(float dx1, float dy1, float dx2, float dy2, float dx3, float dy3)
        {
            PointF p1 = Map(_cx + dx1, _cy + dy1);
            PointF p2 = Map(_cx + dx1 + dx2, _cy + dy1 + dy2);
            _cx += dx1 + dx2 + dx3;
            _cy += dy1 + dy2 + dy3;
            _path.CubicTo(p1, p2, Map(_cx, _cy));
        }

        private PointF Map(float fx, float fy)
        {
            float mx = (fx * _m00) + (fy * _m10) + _m20;
            float my = (fx * _m01) + (fy * _m11) + _m21;
            return new(_ox + mx + (_synthItalic ? my * 0.21f : 0f), _oy - my);
        }

        private static float DecodeNumber(ReadOnlySpan<byte> cs, ref int i, byte b0)
        {
            if (b0 is >= 32 and <= 246) return b0 - 139;
            if (b0 is >= 247 and <= 250 && i < cs.Length) return ((b0 - 247) * 256) + cs[i++] + 108;
            if (b0 is >= 251 and <= 254 && i < cs.Length) return -((b0 - 251) * 256) - cs[i++] - 108;
            return 0f;
        }
    }
}

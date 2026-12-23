using System.Text;

namespace Morion.Graphics.Typography;

public static partial class TextLayoutEngine
{
    private static List<MeasuredLine> LayoutParagraphs(
        string text,
        in TextStyle style,
        float fontSize,
        float maxWidth,
        FontRegistry registry)
    {
        if (!text.Contains('\n'))
        {
            var singleResult = new List<MeasuredLine>(1);
            string raw = text.TrimEnd('\r');
            TextDirection paraDir = BiDiShapingEngine.ResolveBaseDirection(raw, style.Direction);
            string logicalShaped = ShapeLogicalText(raw, in style, registry);
            if (!style.WordWrap || maxWidth <= 8f || string.IsNullOrEmpty(logicalShaped))
            {
                string visual = ReorderVisualLineIfNeeded(logicalShaped, paraDir, style.Direction);
                singleResult.Add(MeasureSingleLine(visual, in style, fontSize, registry));
            }
            else
            {
                WrapParagraph(logicalShaped, paraDir, in style, fontSize, maxWidth, registry, singleResult);
            }
            return singleResult;
        }

        string[] rawParagraphs = text.Split('\n');
        var result = new List<MeasuredLine>(rawParagraphs.Length);

        for (int p = 0; p < rawParagraphs.Length; p++)
        {
            string raw = rawParagraphs[p].TrimEnd('\r');
            TextDirection paraDir = BiDiShapingEngine.ResolveBaseDirection(raw, style.Direction);
            string logicalShaped = ShapeLogicalText(raw, in style, registry);
            if (!style.WordWrap || maxWidth <= 8f || string.IsNullOrEmpty(logicalShaped))
            {
                string visual = ReorderVisualLineIfNeeded(logicalShaped, paraDir, style.Direction);
                result.Add(MeasureSingleLine(visual, in style, fontSize, registry));
                continue;
            }

            WrapParagraph(logicalShaped, paraDir, in style, fontSize, maxWidth, registry, result);
        }

        return result;
    }

    private static void WrapParagraph(
        string text,
        TextDirection paraDir,
        in TextStyle style,
        float fontSize,
        float maxWidth,
        FontRegistry registry,
        List<MeasuredLine> output)
    {
        var meter = new RuneWidthMeter(in style, fontSize, registry);
        int start = 0;
        while (start < text.Length)
        {
            int bestEnd = start;
            int lastSpaceEnd = -1;
            int lastTrimEnd = start;
            float width = 0f;
            float lastTrimWidth = 0f;
            float widthBeforeWs = 0f;
            int trimEnd = start;
            RegisteredFontFace? prevFace = null;
            ushort prevGid = 0;

            int i = start;
            while (i < text.Length)
            {
                Rune rune = ReadRuneAtSafe(text, i, out int charLen);
                float stepW = meter.Measure(rune.Value, in style, fontSize, registry, ref prevFace, ref prevGid);

                if (i > start && width + stepW > maxWidth)
                {
                    break;
                }

                width += stepW;
                i += charLen;
                bestEnd = i;
                bool isWs = char.IsWhiteSpace(text[i - 1]);
                if (!isWs)
                {
                    trimEnd = i;
                    widthBeforeWs = width;
                }
                if (isWs || rune.Value >= 0x2E80)
                {
                    lastSpaceEnd = i;
                    lastTrimEnd = trimEnd;
                    lastTrimWidth = widthBeforeWs;
                }
            }

            if (bestEnd == start)
            {
                _ = ReadRuneAtSafe(text, start, out int firstLen);
                bestEnd = start + firstLen;
                string slice = ReorderVisualLineIfNeeded(text[start..bestEnd].TrimEnd(), paraDir, style.Direction);
                output.Add(MeasureSingleLine(slice, in style, fontSize, registry));
            }
            else if (i < text.Length && lastSpaceEnd > start)
            {
                bestEnd = lastSpaceEnd;
                string slice = ReorderVisualLineIfNeeded(text[start..lastTrimEnd], paraDir, style.Direction);
                _ = lastTrimWidth;
                output.Add(MeasureSingleLine(slice, in style, fontSize, registry));
            }
            else
            {
                string slice = ReorderVisualLineIfNeeded(text[start..trimEnd], paraDir, style.Direction);
                output.Add(MeasureSingleLine(slice, in style, fontSize, registry));
            }

            start = bestEnd;
            while (start < text.Length && text[start] == ' ') start++;
        }
    }

    private static MeasuredLine TruncateWithEllipsis(
        string text,
        in TextStyle style,
        float fontSize,
        float maxWidth,
        FontRegistry registry)
    {
        const string ellipsis = "...";
        float ellW = MeasureSingleLine(ellipsis, in style, fontSize, registry).Width;
        float limit = Math.Max(0f, maxWidth - ellW);

        int cut = 0;
        float w = 0f;
        RegisteredFontFace? prevFace = null;
        ushort prevGid = 0;
        while (cut < text.Length)
        {
            Rune r = ReadRuneAtSafe(text, cut, out int rLen);
            float step = MeasureNextRuneWidth(r.Value, in style, fontSize, registry, ref prevFace, ref prevGid);
            if (w + step > limit) break;
            w += step;
            cut += rLen;
        }

        string candidate = string.Concat(text.AsSpan(0, cut).TrimEnd(), ellipsis);
        return MeasureSingleLine(candidate, in style, fontSize, registry);
    }

    internal static Rune ReadRuneAtSafe(string text, int index, out int charLen)
    {
        if (Rune.TryGetRuneAt(text, index, out Rune rune))
        {
            charLen = rune.Utf16SequenceLength;
            return rune;
        }
        charLen = 1;
        return Rune.ReplacementChar;
    }

    private static float MeasureNextRuneWidth(
        int codePoint,
        in TextStyle style,
        float fontSize,
        FontRegistry registry,
        ref RegisteredFontFace? prevFace,
        ref ushort prevGid)
    {
        if (!registry.TryResolveGlyph(style.FontFamily, style.Weight, style.Italic, codePoint,
            out RegisteredFontFace? face, out ushort gid, out bool synthBold, out _))
        {
            return 0f;
        }

        float[]? varCoords = VariableFontMetrics.ResolveWeightNormalizedCoords(face.Font, style.Weight);
        float faceScale = FontMetricCalibrator.GetFaceScale(style.FontFamily, face, style.Weight);
        float scaledSize = fontSize * faceScale;
        float scale = scaledSize / 1000f;
        float kern = prevFace is not null && ReferenceEquals(prevFace, face)
            ? face.Font.GetKerningAdjustment1000(prevGid, gid) * scale
            : 0f;
        float adv = (face.Font.GetAdvanceWidth1000(gid, varCoords) * scale) + style.LetterSpacing + (synthBold ? Math.Max(0.4f, scaledSize * 0.03f) : 0f);
        prevFace = face;
        prevGid = gid;
        return kern + adv;
    }

    private readonly struct RuneWidthMeter
    {
        private readonly RegisteredFontFace? _primary;
        private readonly float[]? _varCoords;
        private readonly float _scale;
        private readonly float _scaledSize;
        private readonly float _letterSpacing;
        private readonly bool _synthBold;

        public RuneWidthMeter(in TextStyle style, float fontSize, FontRegistry registry)
        {
            _letterSpacing = style.LetterSpacing;
            if (registry.TryResolvePrimaryFont(style.FontFamily, style.Weight, style.Italic, out RegisteredFontFace? primary))
            {
                _primary = primary;
                _varCoords = VariableFontMetrics.ResolveWeightNormalizedCoords(primary.Font, style.Weight);
                float faceScale = FontMetricCalibrator.GetFaceScale(style.FontFamily, primary, style.Weight);
                _scaledSize = fontSize * faceScale;
                _scale = _scaledSize / 1000f;
                _synthBold = style.Weight >= 600 && primary.Weight < 550 &&
                             !VariableFontMetrics.CanSatisfyWeight(primary.Font, style.Weight);
            }
        }

        public float Measure(
            int codePoint, in TextStyle style, float fontSize, FontRegistry registry,
            ref RegisteredFontFace? prevFace, ref ushort prevGid)
        {
            RegisteredFontFace? primary = _primary;
            if (primary is not null && primary.Font.TryGetGlyphId(codePoint, out ushort gid))
            {
                float kern = ReferenceEquals(prevFace, primary)
                    ? primary.Font.GetKerningAdjustment1000(prevGid, gid) * _scale
                    : 0f;
                float adv = (primary.Font.GetAdvanceWidth1000(gid, _varCoords) * _scale) + _letterSpacing +
                            (_synthBold ? Math.Max(0.4f, _scaledSize * 0.03f) : 0f);
                prevFace = primary;
                prevGid = gid;
                return kern + adv;
            }

            return MeasureNextRuneWidth(codePoint, in style, fontSize, registry, ref prevFace, ref prevGid);
        }
    }

    [Flags]
    private enum TextShapingFlags : byte
    {
        None = 0,
        LatinLigature = 1 << 0,
        RtlOrBidiControl = 1 << 1,
        ArabicScript = 1 << 2,
        IndicOrSeaComplex = 1 << 3
    }

    private static TextShapingFlags ClassifyShapingNeeds(ReadOnlySpan<char> text, TextDirection direction)
    {
        TextShapingFlags flags = direction == TextDirection.RightToLeft
            ? TextShapingFlags.RtlOrBidiControl
            : TextShapingFlags.None;

        int len = text.Length;
        for (int i = 0; i < len; i++)
        {
            char ch = text[i];
            if (ch < 0x80)
            {
                if (ch == 'f' && i + 1 < len && text[i + 1] is 'i' or 'l' or 'f')
                {
                    flags |= TextShapingFlags.LatinLigature;
                }
                continue;
            }

            if (ch <= '\u17FF')
            {
                if (ch >= '\u0590')
                {
                    if (ch <= '\u08FF')
                    {
                        flags |= TextShapingFlags.RtlOrBidiControl;
                        if (ch is >= '\u0600' and <= '\u06FF')
                        {
                            flags |= TextShapingFlags.ArabicScript;
                        }
                    }
                    else if (ch is (<= '\u09FF')
                        or (>= '\u0B80' and <= '\u0BFF')
                        or (>= '\u0E00' and <= '\u0EFF')
                        or (>= '\u1000' and <= '\u109F')
                        or (>= '\u1780' and <= '\u17FF'))
                    {
                        flags |= TextShapingFlags.IndicOrSeaComplex;
                    }
                }
            }
            else if (ch is '\u200E' or '\u200F'
                or (>= '\u202A' and <= '\u202E')
                or (>= '\u2066' and <= '\u2069')
                or (>= '\uFB1D' and <= '\uFDFF')
                or (>= '\uFE70' and <= '\uFEFC'))
            {
                flags |= TextShapingFlags.RtlOrBidiControl;
            }
        }
        return flags;
    }

    private static string ShapeLogicalText(string text, in TextStyle style, FontRegistry registry)
        => ShapeLogicalText(text, in style, registry, ClassifyShapingNeeds(text.AsSpan(), style.Direction));

    private static string ShapeLogicalText(string text, in TextStyle style, FontRegistry registry, TextShapingFlags flags)
    {
        if (string.IsNullOrEmpty(text)) return text;

        bool needIndicOrSea = (flags & TextShapingFlags.IndicOrSeaComplex) != 0;
        bool needLatinLigature = (flags & TextShapingFlags.LatinLigature) != 0;
        bool needArabic = (flags & TextShapingFlags.ArabicScript) != 0;
        if (!needIndicOrSea && !needLatinLigature && !needArabic)
        {
            return text;
        }

        registry.TryResolvePrimaryFont(style.FontFamily, style.Weight, style.Italic, out RegisteredFontFace? primary);

        string shaped = text;
        if (needIndicOrSea)
        {
            bool reorderReph = primary is null || primary.Font.FeatureTable.HasGsubFeature("rphf");
            shaped = ComplexScriptShaper.ShapeAllComplexScripts(shaped, reorderReph);
        }

        if (needLatinLigature && primary is not null)
        {
            byte ligMask = primary.Font.GetAsciiMetricsCache().LatinLigaturePresentMask;
            if (ligMask != 0)
            {
                shaped = BiDiShapingEngine.ApplyLatinLigaturesWithMask(shaped, ligMask);
            }
        }

        if (needArabic && (primary is null || !primary.Font.FeatureTable.HasArabicGsubJoining))
        {
            shaped = BiDiShapingEngine.ShapeArabic(shaped);
        }

        return shaped;
    }

    private static string ReorderVisualLineIfNeeded(string logicalLine, TextDirection paraDir, TextDirection styleDir)
    {
        if (string.IsNullOrEmpty(logicalLine)) return logicalLine;
        if (paraDir == TextDirection.RightToLeft || styleDir == TextDirection.RightToLeft ||
            BiDiShapingEngine.ContainsRtlCharacters(logicalLine) ||
            NeedsBidiControlPass(logicalLine))
        {
            return BiDiShapingEngine.ReorderVisualLine(logicalLine, paraDir);
        }
        return logicalLine;
    }

    private static bool NeedsBidiControlPass(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u200E' or '\u200F' or '\u061C')
                return true;
        }
        return false;
    }

    private static string ShapeText(string text, in TextStyle style, FontRegistry registry)
        => ShapeText(text, in style, registry, ClassifyShapingNeeds(text.AsSpan(), style.Direction));

    private static string ShapeText(string text, in TextStyle style, FontRegistry registry, TextShapingFlags flags)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string logical = ShapeLogicalText(text, in style, registry, flags);
        if ((flags & TextShapingFlags.RtlOrBidiControl) == 0)
        {
            return logical;
        }

        TextDirection paraDir = BiDiShapingEngine.ResolveBaseDirection(text, style.Direction);
        return ReorderVisualLineIfNeeded(logical, paraDir, style.Direction);
    }
}

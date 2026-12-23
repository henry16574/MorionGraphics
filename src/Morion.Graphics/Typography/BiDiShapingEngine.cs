using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text;

namespace Morion.Graphics.Typography;

/// <summary>
/// Text base directionality options for BiDi reordering and RTL container mirroring.
/// </summary>
public enum TextDirection
{
    /// <summary>Infers base direction from the active container or first strong directional character.</summary>
    Auto = 0,
    /// <summary>Forces left-to-right text progression.</summary>
    LeftToRight = 1,
    /// <summary>Forces right-to-left text progression with BiDi run reordering and glyph mirroring.</summary>
    RightToLeft = 2
}

/// <summary>
/// Pure-managed text shaping and UAX #9 BiDi engine supporting standard Latin ligatures (<c>liga</c>),
/// Arabic/Persian/Urdu contextual joining + mandatory Lam-Alef ligatures, embedding/isolate levels, and Rule L2 visual reordering.
/// </summary>
public static class BiDiShapingEngine
{
    private enum JoinType { None, Transparent, Right, Dual }

    private enum BidiClass : byte
    {
        L = 0,   // Strong Left-to-Right
        R = 1,   // Strong Right-to-Left (R / AL)
        EN = 2,  // European Number
        AN = 3,  // Arabic Number
        N = 4,   // Neutral (punctuation, symbols, whitespace, brackets)
        NSM = 5  // Non-spacing mark
    }

    private readonly record struct ArabicForm(int Isolated, int Final, int Initial, int Medial, JoinType Joining);

    private readonly record struct BidiScope(int Level, int OverrideDir, bool IsIsolate);

    private struct BidiItem
    {
        public int CodePoint;
        public BidiClass Class;
        public int Level;
        public int ScopeId;
        public bool IsFormatControl;
    }

    private static readonly FrozenDictionary<int, ArabicForm> ArabicForms = new Dictionary<int, ArabicForm>
    {
        [0x0621] = new(0xFE80, 0xFE80, 0xFE80, 0xFE80, JoinType.None),
        [0x0622] = new(0xFE81, 0xFE82, 0xFE81, 0xFE82, JoinType.Right),
        [0x0623] = new(0xFE83, 0xFE84, 0xFE83, 0xFE84, JoinType.Right),
        [0x0624] = new(0xFE85, 0xFE86, 0xFE85, 0xFE86, JoinType.Right),
        [0x0625] = new(0xFE87, 0xFE88, 0xFE87, 0xFE88, JoinType.Right),
        [0x0626] = new(0xFE89, 0xFE8A, 0xFE8B, 0xFE8C, JoinType.Dual),
        [0x0627] = new(0xFE8D, 0xFE8E, 0xFE8D, 0xFE8E, JoinType.Right),
        [0x0628] = new(0xFE8F, 0xFE90, 0xFE91, 0xFE92, JoinType.Dual),
        [0x0629] = new(0xFE93, 0xFE94, 0xFE93, 0xFE94, JoinType.Right),
        [0x062A] = new(0xFE95, 0xFE96, 0xFE97, 0xFE98, JoinType.Dual),
        [0x062B] = new(0xFE99, 0xFE9A, 0xFE9B, 0xFE9C, JoinType.Dual),
        [0x062C] = new(0xFE9D, 0xFE9E, 0xFE9F, 0xFEA0, JoinType.Dual),
        [0x062D] = new(0xFEA1, 0xFEA2, 0xFEA3, 0xFEA4, JoinType.Dual),
        [0x062E] = new(0xFEA5, 0xFEA6, 0xFEA7, 0xFEA8, JoinType.Dual),
        [0x062F] = new(0xFEA9, 0xFEAA, 0xFEA9, 0xFEAA, JoinType.Right),
        [0x0630] = new(0xFEAB, 0xFEAC, 0xFEAB, 0xFEAC, JoinType.Right),
        [0x0631] = new(0xFEAD, 0xFEAE, 0xFEAD, 0xFEAE, JoinType.Right),
        [0x0632] = new(0xFEAF, 0xFEB0, 0xFEAF, 0xFEB0, JoinType.Right),
        [0x0633] = new(0xFEB1, 0xFEB2, 0xFEB3, 0xFEB4, JoinType.Dual),
        [0x0634] = new(0xFEB5, 0xFEB6, 0xFEB7, 0xFEB8, JoinType.Dual),
        [0x0635] = new(0xFEB9, 0xFEBA, 0xFEBB, 0xFEBC, JoinType.Dual),
        [0x0636] = new(0xFEBD, 0xFEBE, 0xFEBF, 0xFEC0, JoinType.Dual),
        [0x0637] = new(0xFEC1, 0xFEC2, 0xFEC3, 0xFEC4, JoinType.Dual),
        [0x0638] = new(0xFEC5, 0xFEC6, 0xFEC7, 0xFEC8, JoinType.Dual),
        [0x0639] = new(0xFEC9, 0xFECA, 0xFECB, 0xFECC, JoinType.Dual),
        [0x063A] = new(0xFECD, 0xFECE, 0xFECF, 0xFED0, JoinType.Dual),
        [0x0640] = new(0x0640, 0x0640, 0x0640, 0x0640, JoinType.Dual), // Tatweel
        [0x0641] = new(0xFED1, 0xFED2, 0xFED3, 0xFED4, JoinType.Dual),
        [0x0642] = new(0xFED5, 0xFED6, 0xFED7, 0xFED8, JoinType.Dual),
        [0x0643] = new(0xFED9, 0xFEDA, 0xFEDB, 0xFEDC, JoinType.Dual),
        [0x0644] = new(0xFEDD, 0xFEDE, 0xFEDF, 0xFEE0, JoinType.Dual),
        [0x0645] = new(0xFEE1, 0xFEE2, 0xFEE3, 0xFEE4, JoinType.Dual),
        [0x0646] = new(0xFEE5, 0xFEE6, 0xFEE7, 0xFEE8, JoinType.Dual),
        [0x0647] = new(0xFEE9, 0xFEEA, 0xFEEB, 0xFEEC, JoinType.Dual),
        [0x0648] = new(0xFEED, 0xFEEE, 0xFEED, 0xFEEE, JoinType.Right),
        [0x0649] = new(0xFEEF, 0xFEF0, 0xFEEF, 0xFEF0, JoinType.Right),
        [0x064A] = new(0xFEF1, 0xFEF2, 0xFEF3, 0xFEF4, JoinType.Dual),
        [0x0671] = new(0xFB50, 0xFB51, 0xFB50, 0xFB51, JoinType.Right),
        // Persian / Urdu / Pashto extensions
        [0x0679] = new(0xFB66, 0xFB67, 0xFB68, 0xFB69, JoinType.Dual),  // Tteh ٹ
        [0x067E] = new(0xFB56, 0xFB57, 0xFB58, 0xFB59, JoinType.Dual),  // Peh پ
        [0x0686] = new(0xFB7A, 0xFB7B, 0xFB7C, 0xFB7D, JoinType.Dual),  // Tcheh چ
        [0x0688] = new(0xFB88, 0xFB89, 0xFB88, 0xFB89, JoinType.Right), // Ddal ڈ
        [0x0691] = new(0xFB8C, 0xFB8D, 0xFB8C, 0xFB8D, JoinType.Right), // Rreh ڑ
        [0x0698] = new(0xFB8A, 0xFB8B, 0xFB8A, 0xFB8B, JoinType.Right), // Jeh ژ
        [0x06A9] = new(0xFB8E, 0xFB8F, 0xFB90, 0xFB91, JoinType.Dual),  // Keheh ک
        [0x06AF] = new(0xFB92, 0xFB93, 0xFB94, 0xFB95, JoinType.Dual),  // Gaf گ
        [0x06BA] = new(0xFB9E, 0xFB9F, 0xFB9E, 0xFB9F, JoinType.Right), // Noon Ghunna ں
        [0x06C1] = new(0xFBA6, 0xFBA7, 0xFBA8, 0xFBA9, JoinType.Dual),  // Heh Goal ہ
        [0x06CC] = new(0xFBFC, 0xFBFD, 0xFBFE, 0xFBFF, JoinType.Dual),  // Farsi Yeh ی
        [0x06D2] = new(0xFBAE, 0xFBAF, 0xFBAE, 0xFBAF, JoinType.Right), // Yeh Barree ے
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<int, (int Isolated, int Final)> LamAlefLigatures = new Dictionary<int, (int, int)>
    {
        [0x0622] = (0xFEF5, 0xFEF6),
        [0x0623] = (0xFEF7, 0xFEF8),
        [0x0625] = (0xFEF9, 0xFEFA),
        [0x0627] = (0xFEFB, 0xFEFC),
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<char, char> MirrorBrackets = new Dictionary<char, char>
    {
        ['('] = ')',
        [')'] = '(',
        ['['] = ']',
        [']'] = '[',
        ['{'] = '}',
        ['}'] = '{',
        ['<'] = '>',
        ['>'] = '<',
        ['\u00AB'] = '\u00BB',
        ['\u00BB'] = '\u00AB',
    }.ToFrozenDictionary();

    public static bool ContainsRtlCharacters(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (Rune r in text.EnumerateRunes())
            if (IsStrongRtl(r.Value)) return true;
        return false;
    }

    public static TextDirection ResolveBaseDirection(string text, TextDirection hint = TextDirection.Auto)
    {
        if (hint != TextDirection.Auto) return hint;
        if (string.IsNullOrEmpty(text)) return TextDirection.LeftToRight;
        foreach (Rune r in text.EnumerateRunes())
        {
            if (IsStrongRtl(r.Value)) return TextDirection.RightToLeft;
            if (IsStrongLtr(r.Value)) return TextDirection.LeftToRight;
        }
        return TextDirection.LeftToRight;
    }

    internal static bool TryGetArabicJoining(int cp, out bool joinsLeft, out bool joinsRight)
    {
        if (ArabicForms.TryGetValue(cp, out ArabicForm form))
        {
            joinsLeft = form.Joining is JoinType.Right or JoinType.Dual;
            joinsRight = form.Joining == JoinType.Dual;
            return true;
        }
        joinsLeft = false;
        joinsRight = false;
        return false;
    }

    internal static bool IsArabicTransparent(int cp) =>
        cp is (>= 0x064B and <= 0x065F) or 0x0670 or (>= 0x06D6 and <= 0x06ED);

    /// <summary>
    /// Shapes standard Latin typographic ligatures (<c>ffi</c>, <c>ffl</c>, <c>fi</c>, <c>fl</c>, <c>ff</c>)
    /// when <paramref name="canEncodeCodePoint"/> confirms glyph availability in the target typeface.
    /// </summary>
    public static string ApplyLatinLigatures(string text, Func<int, bool>? canEncodeCodePoint)
    {
        if (string.IsNullOrEmpty(text) || canEncodeCodePoint is null || text.Length < 2)
            return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == 'f' && i + 1 < text.Length)
            {
                if (i + 2 < text.Length && text[i + 1] == 'f')
                {
                    if (text[i + 2] == 'i' && canEncodeCodePoint(0xFB03))
                    {
                        sb.Append('\uFB03');
                        i += 3;
                        continue;
                    }
                    if (text[i + 2] == 'l' && canEncodeCodePoint(0xFB04))
                    {
                        sb.Append('\uFB04');
                        i += 3;
                        continue;
                    }
                }

                if (text[i + 1] == 'i' && canEncodeCodePoint(0xFB01))
                {
                    sb.Append('\uFB01');
                    i += 2;
                    continue;
                }
                if (text[i + 1] == 'l' && canEncodeCodePoint(0xFB02))
                {
                    sb.Append('\uFB02');
                    i += 2;
                    continue;
                }
                if (text[i + 1] == 'f' && canEncodeCodePoint(0xFB00))
                {
                    sb.Append('\uFB00');
                    i += 2;
                    continue;
                }
            }

            sb.Append(text[i]);
            i++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// 依字型預快取之拉丁連字碼點位元遮罩（bit0=<c>ff</c>、bit1=<c>fi</c>、bit2=<c>fl</c>、bit3=<c>ffi</c>、bit4=<c>ffl</c>）
    /// 免委派配置地套用標準拉丁連字替換；若未命中任何連字則原樣回傳輸入字串。
    /// </summary>
    internal static string ApplyLatinLigaturesWithMask(string text, byte presentMask)
    {
        if (string.IsNullOrEmpty(text) || presentMask == 0 || text.Length < 2)
            return text;

        StringBuilder? sb = null;
        int len = text.Length;
        for (int i = 0; i < len;)
        {
            if (text[i] == 'f' && i + 1 < len)
            {
                char next = text[i + 1];
                if (next == 'f' && i + 2 < len)
                {
                    char third = text[i + 2];
                    if (third == 'i' && (presentMask & (1 << 3)) != 0)
                    {
                        sb ??= CreatePrefixBuilder(text, i);
                        sb.Append('\uFB03');
                        i += 3;
                        continue;
                    }
                    if (third == 'l' && (presentMask & (1 << 4)) != 0)
                    {
                        sb ??= CreatePrefixBuilder(text, i);
                        sb.Append('\uFB04');
                        i += 3;
                        continue;
                    }
                }

                if (next == 'i' && (presentMask & (1 << 1)) != 0)
                {
                    sb ??= CreatePrefixBuilder(text, i);
                    sb.Append('\uFB01');
                    i += 2;
                    continue;
                }
                if (next == 'l' && (presentMask & (1 << 2)) != 0)
                {
                    sb ??= CreatePrefixBuilder(text, i);
                    sb.Append('\uFB02');
                    i += 2;
                    continue;
                }
                if (next == 'f' && (presentMask & (1 << 0)) != 0)
                {
                    sb ??= CreatePrefixBuilder(text, i);
                    sb.Append('\uFB00');
                    i += 2;
                    continue;
                }
            }

            sb?.Append(text[i]);
            i++;
        }

        return sb is not null ? sb.ToString() : text;
    }

    private static StringBuilder CreatePrefixBuilder(string text, int prefixLen)
    {
        var sb = new StringBuilder(text.Length);
        if (prefixLen > 0) sb.Append(text, 0, prefixLen);
        return sb;
    }

    /// <summary>
    /// 零配置將標準拉丁連字替換直接寫入呼叫端提供的 <paramref name="destination"/>（長度必小於或等於來源字串）。
    /// </summary>
    internal static int ApplyLatinLigaturesInto(ReadOnlySpan<char> text, byte presentMask, Span<char> destination)
    {
        int len = text.Length;
        if (len == 0) return 0;
        if (presentMask == 0 || len < 2)
        {
            text.CopyTo(destination);
            return len;
        }

        int outIdx = 0;
        for (int i = 0; i < len;)
        {
            if (text[i] == 'f' && i + 1 < len)
            {
                char next = text[i + 1];
                if (next == 'f' && i + 2 < len)
                {
                    char third = text[i + 2];
                    if (third == 'i' && (presentMask & (1 << 3)) != 0)
                    {
                        destination[outIdx++] = '\uFB03';
                        i += 3;
                        continue;
                    }
                    if (third == 'l' && (presentMask & (1 << 4)) != 0)
                    {
                        destination[outIdx++] = '\uFB04';
                        i += 3;
                        continue;
                    }
                }

                if (next == 'i' && (presentMask & (1 << 1)) != 0)
                {
                    destination[outIdx++] = '\uFB01';
                    i += 2;
                    continue;
                }
                if (next == 'l' && (presentMask & (1 << 2)) != 0)
                {
                    destination[outIdx++] = '\uFB02';
                    i += 2;
                    continue;
                }
                if (next == 'f' && (presentMask & (1 << 0)) != 0)
                {
                    destination[outIdx++] = '\uFB00';
                    i += 2;
                    continue;
                }
            }

            destination[outIdx++] = text[i++];
        }

        return outIdx;
    }

    /// <summary>
    /// Performs Arabic/Persian/Urdu contextual joining + mandatory Lam-Alef ligature substitution (including intervening diacritics).
    /// </summary>
    public static string ShapeArabic(string text, Func<int, bool>? canEncodeCodePoint = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        bool hasArabic = false;
        foreach (Rune r in text.EnumerateRunes())
        {
            if (r.Value is >= 0x0600 and <= 0x06FF) { hasArabic = true; break; }
        }
        if (!hasArabic) return text;

        var runes = new List<int>(text.Length);
        foreach (Rune r in text.EnumerateRunes()) runes.Add(r.Value);

        var sb = new StringBuilder(runes.Count);
        for (int i = 0; i < runes.Count; i++)
        {
            int cp = runes[i];
            if (!ArabicForms.TryGetValue(cp, out ArabicForm form))
            {
                sb.Append(char.ConvertFromUtf32(cp));
                continue;
            }

            bool prevJoinsRight = false;
            for (int p = i - 1; p >= 0; p--)
            {
                if (IsArabicTransparent(runes[p])) continue;
                if (ArabicForms.TryGetValue(runes[p], out ArabicForm prevForm) && prevForm.Joining == JoinType.Dual)
                    prevJoinsRight = true;
                break;
            }

            // Lam + optional transparent diacritics + Alef mandatory ligatures
            if (cp == 0x0644)
            {
                int look = i + 1;
                while (look < runes.Count && IsArabicTransparent(runes[look])) look++;
                if (look < runes.Count && LamAlefLigatures.TryGetValue(runes[look], out (int Isolated, int Final) lamAlef))
                {
                    int lig = prevJoinsRight ? lamAlef.Final : lamAlef.Isolated;
                    if (canEncodeCodePoint is null || canEncodeCodePoint(lig))
                    {
                        sb.Append(char.ConvertFromUtf32(lig));
                        for (int m = i + 1; m < look; m++) sb.Append(char.ConvertFromUtf32(runes[m]));
                        i = look;
                        continue;
                    }
                }
            }

            bool nextJoinsLeft = false;
            if (form.Joining == JoinType.Dual)
            {
                for (int n = i + 1; n < runes.Count; n++)
                {
                    if (IsArabicTransparent(runes[n])) continue;
                    if (ArabicForms.TryGetValue(runes[n], out ArabicForm nextForm) && nextForm.Joining is JoinType.Right or JoinType.Dual)
                        nextJoinsLeft = true;
                    break;
                }
            }

            int shaped = (prevJoinsRight, nextJoinsLeft) switch
            {
                (true, true) => form.Medial,
                (true, false) => form.Final,
                (false, true) => form.Initial,
                (false, false) => form.Isolated
            };

            if (canEncodeCodePoint is not null && !canEncodeCodePoint(shaped))
                shaped = cp;

            sb.Append(char.ConvertFromUtf32(shaped));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Applies UAX #9 BiDi visual reordering with embedding/isolate levels, first-strong <c>FSI</c>,
    /// neutral resolution, atomic cluster preservation, Rule L2 reversal, and odd-level bracket mirroring.
    /// </summary>
    public static string ReorderVisualLine(string logicalLine, TextDirection baseDirection)
    {
        if (string.IsNullOrEmpty(logicalLine) || logicalLine.Length <= 1)
            return logicalLine;

        TextDirection effective = ResolveBaseDirection(logicalLine, baseDirection);
        if (effective == TextDirection.LeftToRight && !ContainsRtlCharacters(logicalLine) && !ContainsBidiFormatControls(logicalLine))
            return logicalLine;

        var rawRunes = new List<int>(logicalLine.Length);
        foreach (Rune r in logicalLine.EnumerateRunes()) rawRunes.Add(r.Value);

        List<(int SourceIndex, bool Mirror)> order = ComputeVisualRuneOrder(rawRunes, effective);
        var sb = new StringBuilder(logicalLine.Length);
        for (int i = 0; i < order.Count; i++)
        {
            (int srcIdx, bool mirror) = order[i];
            int cp = rawRunes[srcIdx];
            if (mirror && TryMirrorBracket(cp, out int mirrored))
                cp = mirrored;
            sb.Append(char.ConvertFromUtf32(cp));
        }
        return sb.ToString();
    }

    internal static bool TryMirrorBracket(int codePoint, out int mirrored)
    {
        if (codePoint <= 0xFFFF && MirrorBrackets.TryGetValue((char)codePoint, out char ch))
        {
            mirrored = ch;
            return true;
        }
        mirrored = codePoint;
        return false;
    }

    internal static bool ContainsRtlOrBidiControls(ReadOnlySpan<int> codePoints)
    {
        for (int i = 0; i < codePoints.Length; i++)
        {
            int cp = codePoints[i];
            if (IsStrongRtl(cp) || cp is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0x200E or 0x200F or 0x061C)
                return true;
        }
        return false;
    }

    internal static List<(int SourceIndex, bool Mirror)> ComputeVisualRuneOrder(
        IReadOnlyList<int> rawRunes,
        TextDirection effectiveBaseDirection)
    {
        int baseLevel = effectiveBaseDirection == TextDirection.RightToLeft ? 1 : 0;
        var items = new List<(int SourceIndex, BidiItem Item)>(rawRunes.Count);
        var scopeStack = new Stack<BidiScope>();
        var scopeIdStack = new Stack<int>();
        int nextScopeId = 1;
        scopeStack.Push(new BidiScope(baseLevel, OverrideDir: -1, IsIsolate: false));
        scopeIdStack.Push(0);

        for (int ri = 0; ri < rawRunes.Count; ri++)
        {
            int cp = rawRunes[ri];
            BidiScope cur = scopeStack.Peek();
            switch (cp)
            {
                case 0x2066: // LRI
                case 0x202A: // LRE
                    scopeStack.Push(new BidiScope((cur.Level + 2) & ~1, -1, cp == 0x2066));
                    scopeIdStack.Push(nextScopeId++);
                    continue;
                case 0x2067: // RLI
                case 0x202B: // RLE
                    scopeStack.Push(new BidiScope((cur.Level + 1) | 1, -1, cp == 0x2067));
                    scopeIdStack.Push(nextScopeId++);
                    continue;
                case 0x2068: // FSI
                {
                    int firstStrong = FindFirstStrongInIsolate(rawRunes, ri + 1);
                    int targetLevel = firstStrong == 1 ? (cur.Level + 1) | 1 : (cur.Level + 2) & ~1;
                    scopeStack.Push(new BidiScope(targetLevel, -1, IsIsolate: true));
                    scopeIdStack.Push(nextScopeId++);
                    continue;
                }
                case 0x202D: // LRO
                    scopeStack.Push(new BidiScope((cur.Level + 2) & ~1, 0, IsIsolate: false));
                    scopeIdStack.Push(nextScopeId++);
                    continue;
                case 0x202E: // RLO
                    scopeStack.Push(new BidiScope((cur.Level + 1) | 1, 1, IsIsolate: false));
                    scopeIdStack.Push(nextScopeId++);
                    continue;
                case 0x2069: // PDI
                    if (scopeStack.Count > 1 && scopeStack.Peek().IsIsolate)
                    {
                        scopeStack.Pop();
                        scopeIdStack.Pop();
                    }
                    continue;
                case 0x202C: // PDF
                    if (scopeStack.Count > 1 && !scopeStack.Peek().IsIsolate)
                    {
                        scopeStack.Pop();
                        scopeIdStack.Pop();
                    }
                    continue;
            }

            bool isMarkControl = cp is 0x200E or 0x200F or 0x061C;
            BidiClass cls = cur.OverrideDir >= 0
                ? (cur.OverrideDir == 1 ? BidiClass.R : BidiClass.L)
                : ClassifyBidiClass(cp);
            if (cls == BidiClass.NSM && items.Count > 0)
            {
                cls = items[^1].Item.Class;
            }

            items.Add((ri, new BidiItem
            {
                CodePoint = cp,
                Class = cls,
                Level = cur.Level,
                ScopeId = scopeIdStack.Peek(),
                IsFormatControl = isMarkControl
            }));
        }

        if (items.Count == 0) return [];

        // Resolve weak numbers and neutrals within each active embedding/isolate scope (UAX #9 W/N approximation)
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Item.Class is BidiClass.L or BidiClass.R or BidiClass.EN or BidiClass.AN) continue;

            int scope = items[i].Item.ScopeId;
            int embedDir = items[i].Item.Level & 1;

            int prevDir = embedDir;
            for (int p = i - 1; p >= 0; p--)
            {
                if (items[p].Item.ScopeId != scope) break;
                BidiClass pc = items[p].Item.Class;
                if (pc == BidiClass.L) { prevDir = 0; break; }
                if (pc is BidiClass.R or BidiClass.EN or BidiClass.AN) { prevDir = 1; break; }
            }

            int nextDir = embedDir;
            for (int n = i + 1; n < items.Count; n++)
            {
                if (items[n].Item.ScopeId != scope) break;
                BidiClass nc = items[n].Item.Class;
                if (nc == BidiClass.L) { nextDir = 0; break; }
                if (nc is BidiClass.R or BidiClass.EN or BidiClass.AN) { nextDir = 1; break; }
            }

            int resolvedDir = prevDir == nextDir ? prevDir : embedDir;
            BidiItem it = items[i].Item;
            it.Class = resolvedDir == 1 ? BidiClass.R : BidiClass.L;
            items[i] = (items[i].SourceIndex, it);
        }

        // Assign final UAX #9 embedding levels (Rule I1 / I2)
        int maxLevel = 0;
        for (int i = 0; i < items.Count; i++)
        {
            BidiItem it = items[i].Item;
            bool embedOdd = (it.Level & 1) != 0;
            if (!embedOdd)
            {
                if (it.Class == BidiClass.R) it.Level += 1;
                else if (it.Class is BidiClass.EN or BidiClass.AN) it.Level += 2;
            }
            else
            {
                if (it.Class is BidiClass.L or BidiClass.EN or BidiClass.AN) it.Level += 1;
            }
            if (it.Level > maxLevel) maxLevel = it.Level;
            items[i] = (items[i].SourceIndex, it);
        }

        // Group atomic base + combining mark clusters while dropping LRM/RLM/ALM marks
        var clusters = new List<(int Start, int Length, int Level)>(items.Count);
        for (int i = 0; i < items.Count;)
        {
            if (items[i].Item.IsFormatControl) { i++; continue; }
            int start = i++;
            int lvl = items[start].Item.Level;
            while (i < items.Count && !items[i].Item.IsFormatControl && ComplexScriptShaper.IsCombiningClusterMark(items[i].Item.CodePoint))
                i++;
            clusters.Add((start, i - start, lvl));
        }

        // Rule L2: Reverse contiguous runs from maxLevel down to 1
        for (int level = maxLevel; level >= 1; level--)
        {
            int c = 0;
            while (c < clusters.Count)
            {
                if (clusters[c].Level < level) { c++; continue; }
                int runStart = c;
                while (c < clusters.Count && clusters[c].Level >= level) c++;
                clusters.Reverse(runStart, c - runStart);
            }
        }

        var result = new List<(int SourceIndex, bool Mirror)>(items.Count);
        for (int c = 0; c < clusters.Count; c++)
        {
            (int start, int len, int lvl) = clusters[c];
            bool mirror = (lvl & 1) != 0;
            result.Add((items[start].SourceIndex, mirror));
            for (int k = 1; k < len; k++)
                result.Add((items[start + k].SourceIndex, false));
        }
        return result;
    }

    private static int FindFirstStrongInIsolate(IReadOnlyList<int> rawRunes, int start)
    {
        int depth = 0;
        for (int i = start; i < rawRunes.Count; i++)
        {
            int cp = rawRunes[i];
            if (cp is 0x2066 or 0x2067 or 0x2068) { depth++; continue; }
            if (cp == 0x2069)
            {
                if (depth == 0) break;
                depth--;
                continue;
            }
            if (depth > 0) continue;
            if (IsStrongRtl(cp)) return 1;
            if (IsStrongLtr(cp)) return 0;
        }
        return 0;
    }

    private static BidiClass ClassifyBidiClass(int cp)
    {
        if (IsStrongRtl(cp)) return BidiClass.R;
        if (IsStrongLtr(cp)) return BidiClass.L;
        if (cp is >= '0' and <= '9') return BidiClass.EN;
        if (cp is (>= 0x0660 and <= 0x0669) or (>= 0x06F0 and <= 0x06F9)) return BidiClass.AN;
        if (ComplexScriptShaper.IsCombiningClusterMark(cp)) return BidiClass.NSM;
        return BidiClass.N;
    }

    private static bool IsStrongRtl(int cp) =>
        cp is (>= 0x0590 and <= 0x08FF)
           or 0x061C
           or 0x200F
           or (>= 0xFB1D and <= 0xFDFF)
           or (>= 0xFE70 and <= 0xFEFC);

    private static bool ContainsBidiFormatControls(string text)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            if (r.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0x200E or 0x200F or 0x061C)
                return true;
        }
        return false;
    }

    private static bool IsStrongLtr(int cp) =>
        cp is (>= 'A' and <= 'Z')
           or (>= 'a' and <= 'z')
           or (>= 0x00C0 and <= 0x02AF)
           or (>= 0x0370 and <= 0x058F)   // Greek, Cyrillic, Armenian
           or (>= 0x0900 and <= 0x10FF)   // Indic, Thai, Lao, Tibetan, Myanmar, Georgian
           or (>= 0x1700 and <= 0x17FF)   // Tagalog..Khmer
           or (>= 0x1900 and <= 0x1A9F)   // Limbu..Lanna
           or (>= 0x1E00 and <= 0x1FFF)   // Latin Extended Additional, Greek Extended
           or 0x200E                      // LRM
           or (>= 0x3040 and <= 0x318F)   // Hiragana, Katakana, Bopomofo, Hangul Compat
           or (>= 0x3400 and <= 0x9FFF)   // CJK Unified Ideographs
           or (>= 0xAC00 and <= 0xD7AF)   // Hangul Syllables
           or (>= 0xF900 and <= 0xFAFF)   // CJK Compatibility Ideographs
           or (>= 0x20000 and <= 0x3FFFF); // CJK Extensions
}

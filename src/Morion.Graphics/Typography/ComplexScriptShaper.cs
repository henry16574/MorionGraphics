using System.Globalization;
using System.Text;

namespace Morion.Graphics.Typography;

/// <summary>
/// 複雜書寫系統（希伯來語、泰語、天城文/印地語）字形簇與視覺重排整形器。
/// </summary>
public static partial class ComplexScriptShaper
{
    private const int DevanagariVirama = 0x094D;
    private const int DevanagariRa = 0x0930;
    private const int DevanagariShortIMatra = 0x093F;
    private const int DevanagariNukta = 0x093C;

    public static bool IsCombiningClusterMark(int cp)
    {
        if (IsThaiCombiningMark(cp) || IsDevanagariClusterTail(cp) || IsHebrewDiacritic(cp) || IsSoutheastAsianCombiningMark(cp))
            return true;

        UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(cp);
        return cat is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;
    }

    public static bool IsHebrewDiacritic(int cp) => cp is >= 0x0591 and <= 0x05C7;

    public static bool IsThaiAboveVowel(int cp) =>
        cp is 0x0E31 or 0x0E34 or 0x0E35 or 0x0E36 or 0x0E37 or 0x0E47;

    public static bool IsThaiToneMark(int cp) => cp is >= 0x0E48 and <= 0x0E4E;

    public static bool IsThaiCombiningMark(int cp) =>
        cp is 0x0E31 or (>= 0x0E34 and <= 0x0E3A) or (>= 0x0E47 and <= 0x0E4E);

    /// <summary>
    /// 將 RTL 邏輯字碼點序列反轉為視覺順序，同時將基字元與其後附組合標記保留為不可分割的字形簇。
    /// </summary>
    public static void ReverseRtlPreservingClusters(
        IReadOnlyList<int> cps,
        Func<int, int> mapMirrored,
        StringBuilder destination)
    {
        ArgumentNullException.ThrowIfNull(cps);
        ArgumentNullException.ThrowIfNull(mapMirrored);
        ArgumentNullException.ThrowIfNull(destination);
        if (cps.Count == 0) return;

        var clusters = new List<(int Start, int Length)>(cps.Count);
        int i = 0;
        while (i < cps.Count)
        {
            int start = i++;
            while (i < cps.Count && IsCombiningClusterMark(cps[i])) i++;
            clusters.Add((start, i - start));
        }

        for (int c = clusters.Count - 1; c >= 0; c--)
        {
            (int start, int length) = clusters[c];
            destination.Append(char.ConvertFromUtf32(mapMirrored(cps[start])));
            for (int k = 1; k < length; k++)
                destination.Append(char.ConvertFromUtf32(cps[start + k]));
        }
    }

    /// <summary>對泰語文本進行規範化整形（上位母音優先於聲調符號，利於 OpenType <c>mkmk</c>）。</summary>
    public static string ShapeThai(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        bool hasThai = false;
        foreach (Rune r in text.EnumerateRunes())
            if (r.Value is >= 0x0E00 and <= 0x0E7F) { hasThai = true; break; }
        if (!hasThai) return text;

        var runes = new List<int>(text.Length);
        foreach (Rune r in text.EnumerateRunes()) runes.Add(r.Value);

        for (int i = 0; i + 1 < runes.Count; i++)
        {
            if (IsThaiToneMark(runes[i]) && runes[i + 1] == 0x0E33) // tone + SARA AM -> Nikhahit + tone + SARA AA
            {
                runes[i + 1] = 0x0E32;
                runes.Insert(i, 0x0E4D);
                i++;
                continue;
            }
            if (IsThaiToneMark(runes[i]) && IsThaiAboveVowel(runes[i + 1]))
                (runes[i], runes[i + 1]) = (runes[i + 1], runes[i]);
        }

        var sb = new StringBuilder(text.Length);
        foreach (int cp in runes) sb.Append(char.ConvertFromUtf32(cp));
        return sb.ToString();
    }

    /// <summary>對天城文（Devanagari / Hindi）執行音節重排：前置 short-i matra (U+093F) 並後移 Reph (र्)。</summary>
    public static string ShapeDevanagari(string text) => ShapeDevanagari(text, reorderReph: true);

    internal static string ShapeDevanagari(string text, bool reorderReph)
    {
        if (string.IsNullOrEmpty(text)) return text;

        bool hasDevanagari = false;
        foreach (Rune r in text.EnumerateRunes())
            if (r.Value is >= 0x0900 and <= 0x097F) { hasDevanagari = true; break; }
        if (!hasDevanagari) return text;

        var runes = new List<int>(text.Length);
        foreach (Rune r in text.EnumerateRunes()) runes.Add(r.Value);

        var sb = new StringBuilder(runes.Count);
        int i = 0;
        while (i < runes.Count)
        {
            int cp = runes[i];
            if (!IsDevanagariConsonant(cp))
            {
                sb.Append(char.ConvertFromUtf32(cp));
                i++;
                continue;
            }

            int sylStart = i;
            i = AdvancePastConsonantCore(runes, i);
            while (i < runes.Count && IsDevanagariPostCoreMark(runes[i])) i++;
            EmitReorderedDevanagariSyllable(runes, sylStart, i, sb, reorderReph);
        }
        return sb.ToString();
    }

    private static int AdvancePastConsonantCore(List<int> runes, int start)
    {
        int idx = start + 1;
        if (idx < runes.Count && runes[idx] == DevanagariNukta) idx++;
        while (idx + 1 < runes.Count && runes[idx] == DevanagariVirama && IsDevanagariConsonant(runes[idx + 1]))
        {
            idx += 2;
            if (idx < runes.Count && runes[idx] == DevanagariNukta) idx++;
        }
        if (idx < runes.Count && runes[idx] == DevanagariVirama) idx++;
        return idx;
    }

    private static void EmitReorderedDevanagariSyllable(List<int> runes, int start, int end, StringBuilder sb, bool reorderReph)
    {
        int cursor = start;
        bool eyelashRa = end - start >= 3 && runes[start] == DevanagariRa && runes[start + 1] == DevanagariVirama &&
                         runes[start + 2] is 0x200C or 0x200D;
        bool hasReph = reorderReph && !eyelashRa &&
                       end - start >= 3 && runes[start] == DevanagariRa && runes[start + 1] == DevanagariVirama &&
                       IsDevanagariConsonant(runes[start + 2]);
        if (hasReph) cursor += 2;

        int iMatraIndex = -1;
        for (int k = cursor; k < end; k++)
        {
            if (runes[k] == DevanagariShortIMatra) { iMatraIndex = k; break; }
        }
        if (iMatraIndex >= 0) sb.Append(char.ConvertFromUtf32(DevanagariShortIMatra));

        bool insertedReph = false;
        for (int k = cursor; k < end; k++)
        {
            if (k == iMatraIndex) continue;
            int cp = runes[k];
            if (hasReph && !insertedReph && cp is 0x0901 or 0x0902 or 0x0903)
            {
                sb.Append(char.ConvertFromUtf32(DevanagariRa)).Append(char.ConvertFromUtf32(DevanagariVirama));
                insertedReph = true;
            }
            sb.Append(char.ConvertFromUtf32(cp));
        }

        if (hasReph && !insertedReph)
            sb.Append(char.ConvertFromUtf32(DevanagariRa)).Append(char.ConvertFromUtf32(DevanagariVirama));
    }

    private static bool IsDevanagariConsonant(int cp) =>
        cp is (>= 0x0915 and <= 0x0939) or (>= 0x0958 and <= 0x095F) or 0x0979 or 0x097A;

    private static bool IsDevanagariPostCoreMark(int cp) =>
        cp is (>= 0x0900 and <= 0x0903) or 0x093A or 0x093B or (>= 0x093E and <= 0x094C)
           or 0x094E or 0x094F or (>= 0x0951 and <= 0x0957) or 0x0962 or 0x0963;

    private static bool IsDevanagariClusterTail(int cp) =>
        cp is DevanagariNukta or DevanagariVirama || IsDevanagariPostCoreMark(cp);
}

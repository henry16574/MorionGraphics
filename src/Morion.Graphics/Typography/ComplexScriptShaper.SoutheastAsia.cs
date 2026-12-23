using System.Text;

namespace Morion.Graphics.Typography;

public static partial class ComplexScriptShaper
{
    private const int KhmerCoeng = 0x17D2;
    private const int KhmerRo = 0x179A;
    private const int MyanmarVirama = 0x1039;
    private const int MyanmarAsat = 0x103A;
    private const int MyanmarMedialRa = 0x103C;
    private const int MyanmarVowelE = 0x1031;

    /// <summary>對東南亞與印度系所有支援複雜書寫系統依序套用音節整形（Devanagari / Bengali / Tamil / Thai / Lao / Khmer / Myanmar）。</summary>
    public static string ShapeAllComplexScripts(string text)
        => ShapeAllComplexScripts(text, reorderDevanagariReph: true);

    internal static string ShapeAllComplexScripts(string text, bool reorderDevanagariReph)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string s = ShapeDevanagari(text, reorderDevanagariReph);
        s = ShapeBengaliAndTamil(s);
        s = ShapeThai(s);
        s = ShapeLao(s);
        s = ShapeKhmer(s);
        s = ShapeMyanmar(s);
        return s;
    }

    /// <summary>對高棉文（Khmer）執行音節識別：前置母音 (U+17C1..U+17C3) 與 Coeng-Ro (្រ) 前移至輔音核心之前。</summary>
    public static string ShapeKhmer(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsRange(text, 0x1780, 0x17FF)) return text;
        var runes = ToRunes(text);
        var sb = new StringBuilder(runes.Count);
        int i = 0;
        while (i < runes.Count)
        {
            if (!IsKhmerBaseConsonant(runes[i]))
            {
                sb.Append(char.ConvertFromUtf32(runes[i++]));
                continue;
            }
            int sylStart = i++;
            while (i + 1 < runes.Count && runes[i] == KhmerCoeng && IsKhmerBaseConsonant(runes[i + 1])) i += 2;
            while (i < runes.Count && IsKhmerDependentMark(runes[i])) i++;

            int preVowel = -1;
            int roEngIndex = -1;
            for (int k = sylStart + 1; k < i; k++)
            {
                if (runes[k] is 0x17C1 or 0x17C2 or 0x17C3 && preVowel < 0) preVowel = k;
                if (k + 1 < i && runes[k] == KhmerCoeng && runes[k + 1] == KhmerRo && roEngIndex < 0) roEngIndex = k;
            }

            if (preVowel >= 0) sb.Append(char.ConvertFromUtf32(runes[preVowel]));
            if (roEngIndex >= 0) sb.Append(char.ConvertFromUtf32(KhmerCoeng)).Append(char.ConvertFromUtf32(KhmerRo));
            for (int k = sylStart; k < i; k++)
            {
                if (k == preVowel || k == roEngIndex || (roEngIndex >= 0 && k == roEngIndex + 1)) continue;
                sb.Append(char.ConvertFromUtf32(runes[k]));
            }
        }
        return sb.ToString();
    }

    /// <summary>對緬甸文（Myanmar）執行音節聚簇與前置 E 母音 (U+1031) / Medial Ra (U+103C) 重排。</summary>
    public static string ShapeMyanmar(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsRange(text, 0x1000, 0x109F)) return text;
        var runes = ToRunes(text);
        var sb = new StringBuilder(runes.Count);
        int i = 0;
        while (i < runes.Count)
        {
            if (!IsMyanmarConsonant(runes[i]))
            {
                sb.Append(char.ConvertFromUtf32(runes[i++]));
                continue;
            }
            int sylStart = i++;
            while (i + 1 < runes.Count && runes[i] == MyanmarVirama && IsMyanmarConsonant(runes[i + 1])) i += 2;
            while (i < runes.Count && IsMyanmarPostCoreMark(runes[i])) i++;

            int eIdx = -1, raIdx = -1;
            for (int k = sylStart + 1; k < i; k++)
            {
                if (runes[k] == MyanmarVowelE && eIdx < 0) eIdx = k;
                if (runes[k] == MyanmarMedialRa && raIdx < 0) raIdx = k;
            }
            if (eIdx >= 0) sb.Append(char.ConvertFromUtf32(MyanmarVowelE));
            if (raIdx >= 0) sb.Append(char.ConvertFromUtf32(MyanmarMedialRa));
            for (int k = sylStart; k < i; k++)
            {
                if (k == eIdx || k == raIdx) continue;
                sb.Append(char.ConvertFromUtf32(runes[k]));
            }
        }
        return sb.ToString();
    }

    /// <summary>對寮國文（Lao）執行上位母音優先於聲調符號規範化。</summary>
    public static string ShapeLao(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsRange(text, 0x0E80, 0x0EFF)) return text;
        var runes = ToRunes(text);
        for (int i = 0; i + 1 < runes.Count; i++)
        {
            if (IsLaoToneMark(runes[i]) && runes[i + 1] == 0x0EB3) // tone + LAO AM -> 0x0ECD + tone + 0x0EB2
            {
                runes[i + 1] = 0x0EB2;
                runes.Insert(i, 0x0ECD);
                i++;
                continue;
            }
            if (IsLaoToneMark(runes[i]) && IsLaoAboveVowel(runes[i + 1]))
                (runes[i], runes[i + 1]) = (runes[i + 1], runes[i]);
        }
        var sb = new StringBuilder(runes.Count);
        foreach (int cp in runes) sb.Append(char.ConvertFromUtf32(cp));
        return sb.ToString();
    }

    /// <summary>對孟加拉文（Bengali）與泰米爾文（Tamil）執行雙元母音拆解與前置母音重排。</summary>
    public static string ShapeBengaliAndTamil(string text)
    {
        if (string.IsNullOrEmpty(text) || (!ContainsRange(text, 0x0980, 0x09FF) && !ContainsRange(text, 0x0B80, 0x0BFF)))
            return text;

        var runes = ToRunes(text);
        // Split two-part vowels
        var split = new List<int>(runes.Count + 4);
        foreach (int cp in runes)
        {
            switch (cp)
            {
                case 0x09CB: split.Add(0x09C7); split.Add(0x09BE); break; // Bengali O -> E + AA
                case 0x09CC: split.Add(0x09C7); split.Add(0x09D7); break; // Bengali AU
                case 0x0BCA: split.Add(0x0BC6); split.Add(0x0BBE); break; // Tamil O
                case 0x0BCB: split.Add(0x0BC7); split.Add(0x0BBE); break; // Tamil OO
                case 0x0BCC: split.Add(0x0BC6); split.Add(0x0BD7); break; // Tamil AU
                default: split.Add(cp); break;
            }
        }

        // Reorder pre-base matras before the full consonant conjunct (C + Virama)* + C
        for (int i = 1; i < split.Count; i++)
        {
            if (!IsBengaliOrTamilPreBaseMatra(split[i])) continue;
            int target = i;
            if (target > 0 && split[target - 1] == 0x09BC) target--; // Bengali Nukta
            if (target > 0 && IsBengaliOrTamilConsonant(split[target - 1]))
            {
                target--;
                while (target >= 2 && IsBengaliOrTamilVirama(split[target - 1]))
                {
                    int prevCons = target - 2;
                    if (prevCons > 0 && split[prevCons] == 0x09BC) prevCons--;
                    if (prevCons >= 0 && IsBengaliOrTamilConsonant(split[prevCons]))
                        target = prevCons;
                    else
                        break;
                }
                int matra = split[i];
                split.RemoveAt(i);
                split.Insert(target, matra);
            }
        }

        var sb = new StringBuilder(split.Count);
        foreach (int cp in split) sb.Append(char.ConvertFromUtf32(cp));
        return sb.ToString();
    }

    internal static bool IsSoutheastAsianCombiningMark(int cp) =>
        IsKhmerDependentMark(cp) || cp == KhmerCoeng ||
        IsMyanmarPostCoreMark(cp) || cp == MyanmarVirama ||
        IsLaoAboveVowel(cp) || IsLaoToneMark(cp) ||
        IsBengaliOrTamilPreBaseMatra(cp);

    private static bool ContainsRange(string s, int min, int max)
    {
        foreach (Rune r in s.EnumerateRunes())
            if (r.Value >= min && r.Value <= max) return true;
        return false;
    }

    private static List<int> ToRunes(string s)
    {
        var list = new List<int>(s.Length);
        foreach (Rune r in s.EnumerateRunes()) list.Add(r.Value);
        return list;
    }

    private static bool IsKhmerBaseConsonant(int cp) => cp is >= 0x1780 and <= 0x17A2;
    private static bool IsKhmerDependentMark(int cp) => cp is (>= 0x17B6 and <= 0x17D1) or 0x17D3 or 0x17DD;
    private static bool IsMyanmarConsonant(int cp) => cp is >= 0x1000 and <= 0x1021 or 0x103F;
    private static bool IsMyanmarPostCoreMark(int cp) => cp is (>= 0x102B and <= 0x1038) or (>= 0x103A and <= 0x103E) or 0x1056 or 0x1057;
    private static bool IsLaoAboveVowel(int cp) => cp is 0x0EB1 or (>= 0x0EB4 and <= 0x0EB7) or 0x0EBB or 0x0ECD;
    private static bool IsLaoToneMark(int cp) => cp is >= 0x0EC8 and <= 0x0ECB;
    private static bool IsBengaliOrTamilConsonant(int cp) => cp is (>= 0x0995 and <= 0x09B9) or (>= 0x0B95 and <= 0x0BB9);
    private static bool IsBengaliOrTamilVirama(int cp) => cp is 0x09CD or 0x0BCD;
    private static bool IsBengaliOrTamilPreBaseMatra(int cp) => cp is 0x09BF or 0x09C7 or 0x09C8 or 0x0BC6 or 0x0BC7 or 0x0BC8;
}

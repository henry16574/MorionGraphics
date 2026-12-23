using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Morion.Graphics.Typography;

/// <summary>OpenType 字寬等級（對應 OS/2 <c>usWidthClass</c>）。</summary>
public enum FontWidth
{
    UltraCondensed = 1,
    ExtraCondensed = 2,
    Condensed = 3,
    SemiCondensed = 4,
    Normal = 5,
    SemiExpanded = 6,
    Expanded = 7,
    ExtraExpanded = 8,
    UltraExpanded = 9
}

/// <summary>已註冊且解析完成之 TrueType/OpenType 字體面（含權重、斜體與字寬資訊）。</summary>
public sealed class RegisteredFontFace
{
    internal RegisteredFontFace(int fontId, string familyName, int weight, bool italic, ParsedFont font, FontWidth width = FontWidth.Normal)
    {
        FontId = fontId;
        FamilyName = familyName;
        Weight = weight;
        Italic = italic;
        Font = font;
        Width = width;
    }

    public int FontId { get; }
    public string FamilyName { get; }
    public int Weight { get; }
    public bool Italic { get; }
    public FontWidth Width { get; }
    public ParsedFont Font { get; }
}

/// <summary>
/// 純託管跨平台字型登錄與延遲載入回退鏈管理員（支援 Windows / macOS / Linux 系統字型與自訂字型記憶體註冊）。
/// </summary>
public sealed partial class FontRegistry
{
    public static FontRegistry Default { get; } = new(discoverSystemFonts: true);

    private static int s_nextFontId;

    private readonly Lock _sync = new();
    private readonly List<RegisteredFontFace> _faces = [];
    private readonly List<LazyFontCandidate> _lazyCandidates = [];
    private readonly Dictionary<string, ParsedFont> _loadedFontsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _attemptedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Canonical, int Weight, bool Italic), RegisteredFontFace> _primaryFontCache = new();
    private int _cacheEpoch;

    /// <summary>字型登錄變動時遞增，供執行緒區域量測快取判斷是否失效。</summary>
    internal int CacheEpoch => Volatile.Read(ref _cacheEpoch);
    private readonly bool _discoverSystemFonts;
    private int _systemDiscoveryDone;
    private int _hasAnyFont;

    private enum FallbackScriptKind
    {
        NonCjk = 0,
        Cjk = 1,
        EmojiOrSymbol = 2
    }

    private readonly record struct LazyFontCandidate(
        string CanonicalFamily,
        int Weight,
        bool Italic,
        string FilePath,
        int FaceIndex,
        FontWidth Width = FontWidth.Normal);

    public IReadOnlyList<string> GetInstalledFamilies()
    {
        EnsureSystemCatalogDiscovered();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_sync)
        {
            foreach (RegisteredFontFace f in _faces) set.Add(f.FamilyName);
            foreach (LazyFontCandidate c in _lazyCandidates) set.Add(c.CanonicalFamily);
        }
        return [.. set.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)];
    }

    public bool MatchCharacter(
        int codePoint,
        out RegisteredFontFace? face,
        out ushort glyphId,
        string? preferredFamily = null,
        int weight = 400,
        bool italic = false,
        FontWidth width = FontWidth.Normal)
    {
        if (TryResolvePrimaryFont(preferredFamily, weight, italic, out _))
        {
            return TryResolveGlyph(preferredFamily, weight, italic, codePoint, out face, out glyphId, out _, out _);
        }

        EnsureSystemCatalogDiscovered();
        LoadNextFallbackCandidateForCodePoint(codePoint, weight);
        lock (_sync)
        {
            RegisteredFontFace? best = null;
            ushort bestGid = 0;
            int bestScore = int.MaxValue;
            foreach (RegisteredFontFace cand in _faces)
            {
                if (!cand.Font.TryGetGlyphId(codePoint, out ushort gid)) continue;
                int score = ComputeWeightPenalty(cand, weight) +
                            (cand.Italic == italic ? 0 : 120) +
                            (Math.Abs((int)cand.Width - (int)width) * 40);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = cand;
                    bestGid = gid;
                }
            }
            face = best;
            glyphId = bestGid;
            return best is not null;
        }
    }

    public FontRegistry(bool discoverSystemFonts = false)
    {
        _discoverSystemFonts = discoverSystemFonts;
    }

    public bool HasAnySystemOrRegisteredFont
    {
        get
        {
            if (Volatile.Read(ref _hasAnyFont) != 0)
            {
                return true;
            }

            EnsureSystemCatalogDiscovered();
            return Volatile.Read(ref _hasAnyFont) != 0;
        }
    }

    public RegisteredFontFace RegisterFont(string familyName, byte[] fontBytes, int weight = 400, bool italic = false, int faceIndex = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        ArgumentNullException.ThrowIfNull(fontBytes);

        ParsedFont parsed = TrueTypeFontParser.Parse(fontBytes, faceIndex);
        FontWidth width = ReadFontWidth(parsed);
        lock (_sync)
        {
            var face = new RegisteredFontFace(Interlocked.Increment(ref s_nextFontId), familyName.Trim(), weight, italic, parsed, width);
            _faces.Add(face);
            Volatile.Write(ref _hasAnyFont, 1);
            _primaryFontCache.Clear();
            Interlocked.Increment(ref _cacheEpoch);
            return face;
        }
    }

    public bool TryRegisterFontFile(string familyName, string filePath, int weight = 400, bool italic = false, int faceIndex = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        string fullPath = Path.GetFullPath(filePath);
        string loadKey = $"{fullPath}#{faceIndex}";
        string trimmedFamily = familyName.Trim();
        lock (_sync)
        {
            if (_loadedFontsByKey.TryGetValue(loadKey, out ParsedFont? cachedParsed))
            {
                if (!TryFindLoadedExactLocked(trimmedFamily, weight, italic, out _))
                {
                    var aliasFace = new RegisteredFontFace(Interlocked.Increment(ref s_nextFontId), trimmedFamily, weight, italic, cachedParsed, ReadFontWidth(cachedParsed));
                    _faces.Add(aliasFace);
                    Volatile.Write(ref _hasAnyFont, 1);
                    _primaryFontCache.Clear();
                    Interlocked.Increment(ref _cacheEpoch);
                }
                return true;
            }
            if (_attemptedPaths.Contains(loadKey))
            {
                return false;
            }
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(fullPath);
        }
        catch (IOException)
        {
            lock (_sync) { _attemptedPaths.Add(loadKey); }
            return false;
        }

        if (!TrueTypeFontParser.TryParse(bytes, faceIndex, out ParsedFont? parsed) || parsed is null)
        {
            lock (_sync) { _attemptedPaths.Add(loadKey); }
            return false;
        }

        FontWidth width = ReadFontWidth(parsed);
        lock (_sync)
        {
            _attemptedPaths.Add(loadKey);
            if (_loadedFontsByKey.TryGetValue(loadKey, out ParsedFont? existing))
            {
                parsed = existing;
            }
            else
            {
                _loadedFontsByKey[loadKey] = parsed;
            }

            if (!TryFindLoadedExactLocked(trimmedFamily, weight, italic, out _))
            {
                var face = new RegisteredFontFace(Interlocked.Increment(ref s_nextFontId), trimmedFamily, weight, italic, parsed, width);
                _faces.Add(face);
                Volatile.Write(ref _hasAnyFont, 1);
                _primaryFontCache.Clear();
                Interlocked.Increment(ref _cacheEpoch);
            }
            return true;
        }
    }

    public bool TryResolvePrimaryFont(
        string? familyName,
        int weight,
        bool italic,
        [NotNullWhen(true)] out RegisteredFontFace? face)
    {
        EnsureSystemCatalogDiscovered();
        var cacheKey = (familyName ?? string.Empty, weight, italic);
        if (_primaryFontCache.TryGetValue(cacheKey, out face))
        {
            return true;
        }

        List<string> familyStack = FontFamilyFallbackCatalog.ParseNormalizedFamilyStack(familyName);

        for (int i = 0; i < familyStack.Count; i++)
        {
            EnsureMatchingLazyLoaded(familyStack[i], weight, italic, allowAliasFallback: false);
        }

        lock (_sync)
        {
            for (int i = 0; i < familyStack.Count; i++)
            {
                face = SelectBestFaceLocked(familyStack[i], weight, italic);
                if (face is not null)
                {
                    _primaryFontCache.TryAdd(cacheKey, face);
                    return true;
                }
            }
        }

        for (int i = 0; i < familyStack.Count; i++)
        {
            EnsureMatchingLazyLoaded(familyStack[i], weight, italic, allowAliasFallback: true);
        }

        lock (_sync)
        {
            for (int i = 0; i < familyStack.Count; i++)
            {
                face = SelectBestFaceOrAliasLocked(familyStack[i], weight, italic);
                if (face is not null)
                {
                    _primaryFontCache.TryAdd(cacheKey, face);
                    return true;
                }
            }

            face = SelectBestFaceLocked(null, weight, italic);
            if (face is not null)
            {
                _primaryFontCache.TryAdd(cacheKey, face);
                return true;
            }
            return false;
        }
    }

    public bool TryResolveGlyph(
        string? familyName,
        int weight,
        bool italic,
        int codePoint,
        [NotNullWhen(true)] out RegisteredFontFace? face,
        out ushort glyphId,
        out bool synthBold,
        out bool synthItalic)
    {
        face = null;
        glyphId = 0;
        synthBold = false;
        synthItalic = false;

        if (!TryResolvePrimaryFont(familyName, weight, italic, out RegisteredFontFace? primary))
        {
            return false;
        }

        if (primary.Font.TryGetGlyphId(codePoint, out glyphId))
        {
            face = primary;
            synthBold = weight >= 600 && primary.Weight < 550 && !VariableFontMetrics.CanSatisfyWeight(primary.Font, weight);
            synthItalic = italic && !primary.Italic;
            return true;
        }

        FallbackScriptKind scriptKind = ClassifyFallbackScript(codePoint);

        // 依序搜尋已載入的回退字型
        bool shouldTryLazyLoad = false;
        lock (_sync)
        {
            if (TryFindFallbackLocked(primary, codePoint, weight, italic, out face, out glyphId))
            {
                if (IsFallbackPreferredForCodePointAndWeight(face, scriptKind, weight) ||
                    !HasUnloadedTier0CandidateLocked(scriptKind, weight >= 600))
                {
                    synthBold = weight >= 600 && face.Weight < 550 && !VariableFontMetrics.CanSatisfyWeight(face.Font, weight);
                    synthItalic = italic && !face.Italic;
                    return true;
                }
                shouldTryLazyLoad = true;
            }
            else
            {
                shouldTryLazyLoad = true;
            }
        }

        // 延遲載入系統 CJK / Emoji / 符號字型後再尋找一次
        if (shouldTryLazyLoad)
        {
            LoadNextFallbackCandidateForCodePoint(codePoint, weight);
            lock (_sync)
            {
                if (TryFindFallbackLocked(primary, codePoint, weight, italic, out face, out glyphId))
                {
                    synthBold = weight >= 600 && face.Weight < 550 && !VariableFontMetrics.CanSatisfyWeight(face.Font, weight);
                    synthItalic = italic && !face.Italic;
                    return true;
                }
            }
        }

        // 若完全找不到字形，回傳主字型 .notdef (gid = 0)
        face = primary;
        glyphId = 0;
        return true;
    }

    private static FontWidth ReadFontWidth(ParsedFont font)
    {
        if (font.TryGetTableSpan("OS/2", out ReadOnlySpan<byte> os2) && os2.Length >= 8)
        {
            int w = BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(6, 2));
            if (w is >= 1 and <= 9) return (FontWidth)w;
        }
        return FontWidth.Normal;
    }

    private static ReadOnlySpan<string> GetAliasFallbacks(string canonicalFamily)
        => FontFamilyFallbackCatalog.GetAliasFallbacks(canonicalFamily);

    private void EnsureMatchingLazyLoaded(string family, int weight, bool italic, bool allowAliasFallback = true)
    {
        List<LazyFontCandidate>? toLoad = null;
        string? resolvedFamily = family;
        lock (_sync)
        {
            if (TryFindLoadedExactLocked(family, weight, italic, out _)) return;
            for (int i = 0; i < _lazyCandidates.Count; i++)
            {
                LazyFontCandidate cand = _lazyCandidates[i];
                if (string.Equals(cand.CanonicalFamily, family, StringComparison.OrdinalIgnoreCase))
                {
                    string key = $"{cand.FilePath}#{cand.FaceIndex}";
                    if (!_loadedFontsByKey.ContainsKey(key) && !_attemptedPaths.Contains(key))
                    {
                        toLoad ??= [];
                        toLoad.Add(cand);
                    }
                }
            }

            if (allowAliasFallback && toLoad is null && SelectBestFaceLocked(family, weight, italic) is null)
            {
                ReadOnlySpan<string> fallbacks = GetAliasFallbacks(family);
                for (int f = 0; f < fallbacks.Length; f++)
                {
                    string fb = fallbacks[f];
                    bool hasLoadedOrLazy = SelectBestFaceLocked(fb, weight, italic) is not null;
                    for (int i = 0; i < _lazyCandidates.Count; i++)
                    {
                        LazyFontCandidate cand = _lazyCandidates[i];
                        if (string.Equals(cand.CanonicalFamily, fb, StringComparison.OrdinalIgnoreCase))
                        {
                            hasLoadedOrLazy = true;
                            string key = $"{cand.FilePath}#{cand.FaceIndex}";
                            if (!_loadedFontsByKey.ContainsKey(key) && !_attemptedPaths.Contains(key))
                            {
                                toLoad ??= [];
                                toLoad.Add(cand);
                            }
                        }
                    }
                    if (hasLoadedOrLazy)
                    {
                        resolvedFamily = fb;
                        break;
                    }
                }
            }

            if (allowAliasFallback && toLoad is null && _faces.Count == 0 && _lazyCandidates.Count > 0)
            {
                toLoad = [_lazyCandidates[0]];
            }
        }

        if (toLoad is null) return;
        foreach (LazyFontCandidate cand in toLoad)
        {
            if ((cand.Weight >= 600) == (weight >= 600) && cand.Italic == italic)
            {
                TryRegisterFontFile(cand.CanonicalFamily, cand.FilePath, cand.Weight, cand.Italic, cand.FaceIndex);
            }
        }

        // 若目標粗斜體檔不存在，補載該家族常規字重以便合成粗/斜體
        lock (_sync)
        {
            if (resolvedFamily is not null && TryFindLoadedExactLocked(resolvedFamily, weight, italic, out _)) return;
        }
        foreach (LazyFontCandidate cand in toLoad)
        {
            TryRegisterFontFile(cand.CanonicalFamily, cand.FilePath, cand.Weight, cand.Italic, cand.FaceIndex);
        }
    }

    internal static bool IsCjkCodePoint(int cp)
        => cp is (>= 0x2E80 and <= 0x9FFF)
            or (>= 0xAC00 and <= 0xD7AF)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE30 and <= 0xFE4F)
            or (>= 0xFF00 and <= 0xFFEF)
            or (>= 0x20000 and <= 0x3FFFF);

    internal static bool IsEmojiOrSymbolCodePoint(int cp)
        => cp is (>= 0x1F000 and <= 0x1FAFF)
            or (>= 0x2600 and <= 0x27BF)
            or (>= 0x2300 and <= 0x23FF)
            or 0xFE0F;

    internal static bool IsEmojiOrSymbolFamily(string fam)
        => fam.Contains("Emoji", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Symbol", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Segoe UI Symbol", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Segoe UI Emoji", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Color Emoji", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Apple Color Emoji", StringComparison.OrdinalIgnoreCase);

    private static FallbackScriptKind ClassifyFallbackScript(int codePoint)
    {
        if (IsEmojiOrSymbolCodePoint(codePoint)) return FallbackScriptKind.EmojiOrSymbol;
        if (IsCjkCodePoint(codePoint)) return FallbackScriptKind.Cjk;
        return FallbackScriptKind.NonCjk;
    }

    internal static bool IsCjkFamily(string fam)
        => fam.Contains("CJK", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Sans TC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Serif TC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Sans SC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Serif SC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Sans JP", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Serif JP", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Sans KR", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("JhengHei", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("YaHei", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Yu Gothic", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Yu Mincho", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("BIZ UD", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Meiryo", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("MS Gothic", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("MS PGothic", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("MS Mincho", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("MS PMincho", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("MingLiU", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("DFKai", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("KaiTi", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("SimSun", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("SimHei", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("FangSong", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Malgun", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Batang", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Gulim", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Dotum", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("PingFang", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Heiti", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Songti", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Hiragino", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("UD Digi", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("WenQuanYi", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Source Han", StringComparison.OrdinalIgnoreCase);

    private static bool IsTraditionalChineseFamily(string fam)
        => fam.Contains("CJK TC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Sans TC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("Noto Serif TC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("JhengHei", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("PingFang TC", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("MingLiU", StringComparison.OrdinalIgnoreCase) ||
           fam.Contains("DFKai", StringComparison.OrdinalIgnoreCase);

    private static bool IsFallbackPreferredForCodePointAndWeight(RegisteredFontFace cand, FallbackScriptKind scriptKind, int desiredWeight)
    {
        bool weightSatisfied = (cand.Weight >= 600) == (desiredWeight >= 600) ||
                               VariableFontMetrics.CanSatisfyWeight(cand.Font, desiredWeight);
        if (!weightSatisfied)
        {
            return false;
        }

        return scriptKind switch
        {
            FallbackScriptKind.EmojiOrSymbol => IsEmojiOrSymbolFamily(cand.FamilyName),
            FallbackScriptKind.Cjk => IsTraditionalChineseFamily(cand.FamilyName),
            _ => !IsCjkFamily(cand.FamilyName)
        };
    }

    private bool HasUnloadedTier0CandidateLocked(FallbackScriptKind scriptKind, bool wantBold)
    {
        for (int i = 0; i < _lazyCandidates.Count; i++)
        {
            LazyFontCandidate cand = _lazyCandidates[i];
            if (GetFallbackTier(in cand, scriptKind, wantBold) != 0) continue;
            string key = $"{cand.FilePath}#{cand.FaceIndex}";
            if (!_loadedFontsByKey.ContainsKey(key) && !_attemptedPaths.Contains(key))
            {
                return true;
            }
        }
        return false;
    }

    private static int GetFallbackTier(in LazyFontCandidate cand, FallbackScriptKind scriptKind, bool wantBold)
    {
        bool isCjk = IsCjkFamily(cand.CanonicalFamily);
        bool weightMatch = (cand.Weight >= 600) == wantBold && !cand.Italic;
        if (scriptKind == FallbackScriptKind.EmojiOrSymbol)
        {
            if (IsEmojiOrSymbolFamily(cand.CanonicalFamily)) return 0;
            return isCjk ? 2 : 1;
        }
        if (scriptKind == FallbackScriptKind.Cjk)
        {
            if (!isCjk) return 3;
            bool isTc = IsTraditionalChineseFamily(cand.CanonicalFamily);
            if (isTc && weightMatch) return 0;
            if (isTc) return 1;
            return 2;
        }
        if (isCjk) return 2;
        return weightMatch ? 0 : 1;
    }

    private void LoadNextFallbackCandidateForCodePoint(int codePoint, int desiredWeight = 400)
    {
        FallbackScriptKind scriptKind = ClassifyFallbackScript(codePoint);
        bool wantBold = desiredWeight >= 600;
        List<LazyFontCandidate> snapshot;
        lock (_sync)
        {
            snapshot = new List<LazyFontCandidate>(_lazyCandidates.Count);
            for (int i = 0; i < _lazyCandidates.Count; i++)
            {
                LazyFontCandidate cand = _lazyCandidates[i];
                string key = $"{cand.FilePath}#{cand.FaceIndex}";
                if (!_loadedFontsByKey.ContainsKey(key) && !_attemptedPaths.Contains(key))
                {
                    snapshot.Add(cand);
                }
            }
        }

        for (int tier = 0; tier <= 3; tier++)
        {
            foreach (LazyFontCandidate cand in snapshot)
            {
                if (GetFallbackTier(in cand, scriptKind, wantBold) != tier) continue;

                int countBefore;
                lock (_sync)
                {
                    countBefore = _faces.Count;
                }
                if (!TryRegisterFontFile(cand.CanonicalFamily, cand.FilePath, cand.Weight, cand.Italic, cand.FaceIndex))
                {
                    continue;
                }

                lock (_sync)
                {
                    for (int i = _faces.Count - 1; i >= countBefore; i--)
                    {
                        if (_faces[i].Font.TryGetGlyphId(codePoint, out _)) return;
                    }
                }
            }
        }
    }

    private bool TryFindFallbackLocked(
        RegisteredFontFace exclude,
        int codePoint,
        int desiredWeight,
        bool desiredItalic,
        [NotNullWhen(true)] out RegisteredFontFace? match,
        out ushort glyphId)
    {
        RegisteredFontFace? best = null;
        ushort bestGid = 0;
        int bestScore = int.MaxValue;
        FallbackScriptKind scriptKind = ClassifyFallbackScript(codePoint);

        for (int i = 0; i < _faces.Count; i++)
        {
            RegisteredFontFace cand = _faces[i];
            if (ReferenceEquals(cand, exclude)) continue;
            if (!cand.Font.TryGetGlyphId(codePoint, out ushort gid)) continue;

            int scriptPenalty = scriptKind switch
            {
                FallbackScriptKind.EmojiOrSymbol => IsEmojiOrSymbolFamily(cand.FamilyName)
                    ? 0
                    : (IsCjkFamily(cand.FamilyName) ? 600 : 300),
                FallbackScriptKind.Cjk => IsTraditionalChineseFamily(cand.FamilyName)
                    ? 0
                    : (IsCjkFamily(cand.FamilyName) ? 400 : 800),
                _ => IsCjkFamily(cand.FamilyName) ? 400 : 0
            };

            int score = scriptPenalty + ComputeWeightPenalty(cand, desiredWeight) + (cand.Italic == desiredItalic ? 0 : 100);
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
                bestGid = gid;
            }
        }

        match = best;
        glyphId = bestGid;
        return best is not null;
    }

    private RegisteredFontFace? SelectBestFaceOrAliasLocked(string? family, int desiredWeight, bool desiredItalic)
    {
        if (SelectBestFaceLocked(family, desiredWeight, desiredItalic) is { } exact) return exact;
        if (!string.IsNullOrEmpty(family))
        {
            ReadOnlySpan<string> fallbacks = GetAliasFallbacks(family);
            for (int i = 0; i < fallbacks.Length; i++)
            {
                if (SelectBestFaceLocked(fallbacks[i], desiredWeight, desiredItalic) is { } fb) return fb;
            }
        }
        return null;
    }

    private RegisteredFontFace? SelectBestFaceLocked(string? family, int desiredWeight, bool desiredItalic)
    {
        RegisteredFontFace? best = null;
        int bestScore = int.MaxValue;
        for (int i = 0; i < _faces.Count; i++)
        {
            RegisteredFontFace cand = _faces[i];
            if (family is not null && !string.Equals(cand.FamilyName, family, StringComparison.OrdinalIgnoreCase)) continue;

            int score = ComputeWeightPenalty(cand, desiredWeight) + (cand.Italic == desiredItalic ? 0 : 120);
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }

    private static int ComputeWeightPenalty(RegisteredFontFace cand, int desiredWeight)
        => VariableFontMetrics.CanSatisfyWeight(cand.Font, desiredWeight)
            ? 0
            : Math.Abs(cand.Weight - desiredWeight);

    private bool TryFindLoadedExactLocked(string family, int weight, bool italic, [NotNullWhen(true)] out RegisteredFontFace? face)
    {
        for (int i = 0; i < _faces.Count; i++)
        {
            RegisteredFontFace f = _faces[i];
            if (string.Equals(f.FamilyName, family, StringComparison.OrdinalIgnoreCase) &&
                f.Italic == italic &&
                (Math.Abs(f.Weight - weight) <= 50 || VariableFontMetrics.CanSatisfyWeight(f.Font, weight)))
            {
                face = f;
                return true;
            }
        }
        face = null;
        return false;
    }

    private static string NormalizeFamilyAlias(string? familyName)
        => FontFamilyFallbackCatalog.NormalizePrimaryAlias(familyName);
}

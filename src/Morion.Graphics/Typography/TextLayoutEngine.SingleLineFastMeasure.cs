using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Morion.Graphics.Typography;

public static partial class TextLayoutEngine
{
    private sealed class AsciiMeasureContext
    {
        public required FontRegistry Registry { get; init; }
        public required int Epoch { get; init; }
        public required string? Family { get; init; }
        public required int Weight { get; init; }
        public required bool Italic { get; init; }
        public required bool Calibration { get; init; }
        public required bool Usable { get; init; }
        public RegisteredFontFace? Primary { get; init; }
        public ParsedFont.AsciiMetricsCache? Cache { get; init; }
        public float FaceScale { get; init; }
        public bool SynthBold { get; init; }
    }

    private const int MeasureCtxSlotCount = 8;

    [ThreadStatic]
    private static AsciiMeasureContext?[]? t_measureCtxSlots;

    private static AsciiMeasureContext GetAsciiMeasureContext(in TextStyle style, FontRegistry registry)
    {
        AsciiMeasureContext?[] slots = t_measureCtxSlots ??= new AsciiMeasureContext?[MeasureCtxSlotCount];
        int epoch = registry.CacheEpoch;
        bool calibration = FontMetricCalibrator.EnableCrossPlatformMetricCalibration;

        for (int i = 0; i < MeasureCtxSlotCount; i++)
        {
            AsciiMeasureContext? existing = slots[i];
            if (existing is null) break;
            if (ReferenceEquals(existing.Registry, registry) &&
                existing.Epoch == epoch &&
                existing.Weight == style.Weight &&
                existing.Italic == style.Italic &&
                existing.Calibration == calibration &&
                string.Equals(existing.Family, style.FontFamily, StringComparison.Ordinal))
            {
                if (i > 0)
                {
                    slots[i] = slots[i - 1];
                    slots[i - 1] = existing;
                }
                return existing;
            }
        }

        AsciiMeasureContext ctx;
        if (!registry.TryResolvePrimaryFont(style.FontFamily, style.Weight, style.Italic, out RegisteredFontFace? primary) ||
            VariableFontMetrics.ResolveWeightNormalizedCoords(primary.Font, style.Weight) is { Length: > 0 })
        {
            ctx = new AsciiMeasureContext
            {
                Registry = registry, Epoch = epoch, Family = style.FontFamily, Weight = style.Weight,
                Italic = style.Italic, Calibration = calibration, Usable = false
            };
        }
        else
        {
            ctx = new AsciiMeasureContext
            {
                Registry = registry, Epoch = epoch, Family = style.FontFamily, Weight = style.Weight,
                Italic = style.Italic, Calibration = calibration, Usable = true,
                Primary = primary,
                Cache = primary.Font.GetAsciiMetricsCache(),
                FaceScale = FontMetricCalibrator.GetFaceScale(style.FontFamily, primary, style.Weight),
                SynthBold = style.Weight >= 600 && primary.Weight < 550 &&
                            !VariableFontMetrics.CanSatisfyWeight(primary.Font, style.Weight)
            };
        }

        for (int i = MeasureCtxSlotCount - 1; i > 0; i--)
        {
            slots[i] = slots[i - 1];
        }
        slots[0] = ctx;
        return ctx;
    }

    private static bool TryMeasureSingleLineAsciiFast(
        ReadOnlySpan<char> text,
        in TextStyle style,
        float fontSize,
        FontRegistry registry,
        out float width)
    {
        width = 0f;
        if (style.Features != OpenTypeFeatures.None ||
            style.Direction == TextDirection.RightToLeft ||
            style.LetterSpacing < 0f)
        {
            return false;
        }

        AsciiMeasureContext ctx = GetAsciiMeasureContext(in style, registry);
        if (!ctx.Usable)
        {
            return false;
        }

        RegisteredFontFace primary = ctx.Primary!;
        ParsedFont font = primary.Font;

        ParsedFont.AsciiMetricsCache cache = ctx.Cache!;
        int[] adv1000 = cache.Advance1000;
        int[]? kernRowOffsets = cache.AsciiKernRowOffsets;
        short[]? kern1000 = cache.CompactKern1000;
        ushort[] asciiGids = cache.AsciiGlyphIds;

        ref int advRef = ref MemoryMarshal.GetArrayDataReference(adv1000);
        ref ushort gidRef = ref MemoryMarshal.GetArrayDataReference(asciiGids);
        ref int kernRowRef = ref (kernRowOffsets is not null
            ? ref MemoryMarshal.GetArrayDataReference(kernRowOffsets)
            : ref Unsafe.NullRef<int>());
        ref short kernRef = ref (kern1000 is not null
            ? ref MemoryMarshal.GetArrayDataReference(kern1000)
            : ref Unsafe.NullRef<short>());
        bool hasAsciiKern = kernRowOffsets is not null && kern1000 is not null;
        bool hasAnyKern = cache.HasAnyKerning;
        bool hasLatinLigatures = cache.LatinLigaturePresentMask != 0;

        int len = text.Length;
        int sum1000 = 0;
        int prevAscii = -1;
        int prevKernRow = -1;
        ushort prevGid = 0;
        int ligCharsSaved = 0;

        if (cache.AllPrintableAsciiSafe)
        {
            for (int i = 0; i < len; i++)
            {
                uint c = text[i];
                if (c - 0x20u < 0x5Fu)
                {
                    if (hasLatinLigatures && c == 'f' && i + 1 < len && (text[i + 1] is 'i' or 'l' or 'f'))
                    {
                        if (!TryConsumeLatinLigatureFast(text, ref i, font, cache, hasAnyKern, ref gidRef,
                                ref prevAscii, ref prevKernRow, ref prevGid, ref sum1000, ref ligCharsSaved, out bool substituted))
                        {
                            return false;
                        }
                        if (substituted) continue;
                    }

                    if (prevKernRow >= 0)
                    {
                        sum1000 += Unsafe.Add(ref kernRef, prevKernRow | (int)c);
                    }
                    else if (hasAnyKern && prevGid != 0 && prevAscii < 0)
                    {
                        sum1000 += font.GetKerningAdjustment1000(prevGid, Unsafe.Add(ref gidRef, (int)c));
                    }

                    sum1000 += Unsafe.Add(ref advRef, (int)c);
                    prevAscii = (int)c;
                    prevKernRow = hasAsciiKern ? Unsafe.Add(ref kernRowRef, (int)c) : -1;
                }
                else
                {
                    if (!TryMeasurePlainNonAsciiChar(c, font, cache, hasAnyKern, ref gidRef, ref prevAscii, ref prevKernRow, ref prevGid, ref sum1000))
                    {
                        return false;
                    }
                }
            }
        }
        else
        {
            ulong uncondLo = cache.UnconditionalGsubMaskLo;
            ulong uncondHi = cache.UnconditionalGsubMaskHi;
            ulong ligaFirstLo = cache.LigaFirstMaskLo;
            ulong ligaFirstHi = cache.LigaFirstMaskHi;
            ulong ligaSecondLo = cache.LigaSecondMaskLo;
            ulong ligaSecondHi = cache.LigaSecondMaskHi;
            bool prevLigaFirst = false;

            for (int i = 0; i < len; i++)
            {
                uint c = text[i];
                if (c < 128u)
                {
                    if (hasLatinLigatures && c == 'f' && i + 1 < len && (text[i + 1] is 'i' or 'l' or 'f'))
                    {
                        if (!TryConsumeLatinLigatureFast(text, ref i, font, cache, hasAnyKern, ref gidRef,
                                ref prevAscii, ref prevKernRow, ref prevGid, ref sum1000, ref ligCharsSaved, out bool substituted))
                        {
                            return false;
                        }
                        if (substituted)
                        {
                            prevLigaFirst = false;
                            continue;
                        }
                    }

                    ulong bit;
                    if (c < 64u)
                    {
                        bit = 1UL << (int)c;
                        if ((uncondLo & bit) != 0) return false;
                        if (prevLigaFirst && (ligaSecondLo & bit) != 0) return false;
                        prevLigaFirst = (ligaFirstLo & bit) != 0;
                    }
                    else
                    {
                        bit = 1UL << (int)(c - 64u);
                        if ((uncondHi & bit) != 0) return false;
                        if (prevLigaFirst && (ligaSecondHi & bit) != 0) return false;
                        prevLigaFirst = (ligaFirstHi & bit) != 0;
                    }

                    if (prevKernRow >= 0)
                    {
                        sum1000 += Unsafe.Add(ref kernRef, prevKernRow | (int)c);
                    }
                    else if (hasAnyKern && prevGid != 0 && prevAscii < 0)
                    {
                        sum1000 += font.GetKerningAdjustment1000(prevGid, Unsafe.Add(ref gidRef, (int)c));
                    }

                    sum1000 += Unsafe.Add(ref advRef, (int)c);
                    prevAscii = (int)c;
                    prevKernRow = hasAsciiKern ? Unsafe.Add(ref kernRowRef, (int)c) : -1;
                }
                else
                {
                    if (!TryMeasurePlainNonAsciiChar(c, font, cache, hasAnyKern, ref gidRef, ref prevAscii, ref prevKernRow, ref prevGid, ref sum1000))
                    {
                        return false;
                    }
                    prevLigaFirst = false;
                }
            }
        }

        int glyphCount = len - ligCharsSaved;
        bool synthBold = ctx.SynthBold;
        float faceScale = ctx.FaceScale;
        float scaledFontSize = fontSize * faceScale;
        float runScale = scaledFontSize / 1000f;

        float total = sum1000 * runScale;
        if (style.LetterSpacing > 0f && glyphCount > 1)
        {
            total += (glyphCount - 1) * style.LetterSpacing;
        }
        if (synthBold)
        {
            total += glyphCount * MathF.Max(0.4f, scaledFontSize * 0.03f);
        }

        width = MathF.Max(0f, total);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryConsumeLatinLigatureFast(
        ReadOnlySpan<char> text,
        ref int index,
        ParsedFont font,
        ParsedFont.AsciiMetricsCache cache,
        bool hasAnyKern,
        ref ushort asciiGidRef,
        ref int prevAscii,
        ref int prevKernRow,
        ref ushort prevGid,
        ref int sum1000,
        ref int ligCharsSaved,
        out bool substituted)
    {
        substituted = false;
        int i = index;
        int len = text.Length;
        byte presentMask = cache.LatinLigaturePresentMask;
        char next = text[i + 1];

        int ligIdx = -1;
        int ligLen = 0;
        if (next == 'f' && i + 2 < len)
        {
            char third = text[i + 2];
            if (third == 'i' && (presentMask & (1 << 3)) != 0)
            {
                ligIdx = 3;
                ligLen = 3;
            }
            else if (third == 'l' && (presentMask & (1 << 4)) != 0)
            {
                ligIdx = 4;
                ligLen = 3;
            }
        }

        if (ligIdx < 0)
        {
            if (next == 'i' && (presentMask & (1 << 1)) != 0)
            {
                ligIdx = 1;
                ligLen = 2;
            }
            else if (next == 'l' && (presentMask & (1 << 2)) != 0)
            {
                ligIdx = 2;
                ligLen = 2;
            }
            else if (next == 'f' && (presentMask & (1 << 0)) != 0)
            {
                ligIdx = 0;
                ligLen = 2;
            }
            else
            {
                return true;
            }
        }

        if ((cache.LatinLigatureSafeMask & (1 << ligIdx)) == 0)
        {
            return false;
        }

        ushort ligGid = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cache.LatinLigatureGids), ligIdx);
        int ligAdv = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cache.LatinLigatureAdvance1000), ligIdx);

        if (hasAnyKern)
        {
            ushort leftGid = prevAscii >= 0 ? Unsafe.Add(ref asciiGidRef, prevAscii) : prevGid;
            if (leftGid != 0)
            {
                sum1000 += font.GetKerningAdjustment1000(leftGid, ligGid);
            }
        }

        sum1000 += ligAdv;
        prevAscii = -1;
        prevKernRow = -1;
        prevGid = ligGid;
        ligCharsSaved += ligLen - 1;
        index = i + ligLen - 1;
        substituted = true;
        return true;
    }

    private static float MeasureSingleLineLatinLigatureFallback(
        ReadOnlySpan<char> text,
        in TextStyle style,
        float fontSize,
        FontRegistry registry)
    {
        AsciiMeasureContext ctx = GetAsciiMeasureContext(in style, registry);
        byte presentMask = 0;
        if (ctx.Usable)
        {
            presentMask = ctx.Cache!.LatinLigaturePresentMask;
        }
        else if (registry.TryResolvePrimaryFont(style.FontFamily, style.Weight, style.Italic, out RegisteredFontFace? primary))
        {
            presentMask = primary.Font.GetAsciiMetricsCache().LatinLigaturePresentMask;
        }

        if (presentMask == 0)
        {
            if (TryMeasureSingleLineWidthWithContext(text, in style, fontSize, registry, allowAlreadyReorderedRtl: false, out float plainFast))
            {
                return plainFast;
            }

            List<PositionedGlyph> plainScratch = t_directGlyphScratch ??= new(64);
            return MeasureSingleLineInto(text, in style, fontSize, registry, plainScratch);
        }

        Span<char> stackBuf = stackalloc char[256];
        char[]? rented = text.Length > 256 ? ArrayPool<char>.Shared.Rent(text.Length) : null;
        try
        {
            Span<char> dst = rented is not null ? rented.AsSpan(0, text.Length) : stackBuf;
            int outLen = BiDiShapingEngine.ApplyLatinLigaturesInto(text, presentMask, dst);
            ReadOnlySpan<char> shapedSpan = dst.Slice(0, outLen);

            if (TryMeasureSingleLineWidthWithContext(shapedSpan, in style, fontSize, registry, allowAlreadyReorderedRtl: false, out float shapedFast))
            {
                return shapedFast;
            }

            List<PositionedGlyph> shapedScratch = t_directGlyphScratch ??= new(64);
            return MeasureSingleLineInto(shapedSpan, in style, fontSize, registry, shapedScratch);
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool TryMeasureSingleLineWidthWithContext(
        ReadOnlySpan<char> text,
        in TextStyle style,
        float fontSize,
        FontRegistry registry,
        bool allowAlreadyReorderedRtl,
        out float width)
    {
        width = 0f;
        if ((!allowAlreadyReorderedRtl && style.Direction == TextDirection.RightToLeft) || text.IsEmpty)
        {
            return false;
        }

        AsciiMeasureContext ctx = GetAsciiMeasureContext(in style, registry);
        if (!ctx.Usable) return false;

        RegisteredFontFace primary = ctx.Primary!;
        ParsedFont font = primary.Font;
        ParsedFont.AsciiMetricsCache cache = ctx.Cache!;
        int count = text.Length;

        Span<int> stackCps = stackalloc int[256];
        Span<ushort> stackGids = stackalloc ushort[256];
        int[]? rentedCps = count > 256 ? ArrayPool<int>.Shared.Rent(count) : null;
        ushort[]? rentedGids = count > 256 ? ArrayPool<ushort>.Shared.Rent(count) : null;
        Span<int> runCps = rentedCps is not null ? rentedCps.AsSpan(0, count) : stackCps.Slice(0, count);
        Span<ushort> runGids = rentedGids is not null ? rentedGids.AsSpan(0, count) : stackGids.Slice(0, count);

        try
        {
            ref ushort asciiGidRef = ref MemoryMarshal.GetArrayDataReference(cache.AsciiGlyphIds);
            ref ulong metricCacheRef = ref MemoryMarshal.GetArrayDataReference(cache.NonAsciiMetricCache);
            bool hasComplex = false;

            for (int i = 0; i < count; i++)
            {
                char ch = text[i];
                if (char.IsSurrogate(ch)) return false;

                uint c = ch;
                ushort gid;
                if (c < 128u)
                {
                    gid = Unsafe.Add(ref asciiGidRef, (int)c);
                    if (gid == 0 && c >= 0x20u) return false;
                }
                else
                {
                    ref ulong slotRef = ref Unsafe.Add(ref metricCacheRef, (int)((c * 0x9E3779B1u) >> 22));
                    ulong packed = Volatile.Read(ref slotRef);
                    if ((packed & 0xFFFFUL) == c && (packed >> 56) is 1 or 3)
                    {
                        gid = (ushort)(packed >> 16);
                    }
                    else
                    {
                        if (!font.TryGetGlyphId((int)c, out gid) || gid == 0)
                        {
                            return false;
                        }
                        if (cache.IsDefaultGsubSafeGlyph(gid) && font.FeatureTable.Gdef.GetGlyphClass(gid) != GdefGlyphClass.Mark)
                        {
                            int adv = font.GetAdvanceWidth1000(gid);
                            if ((uint)(adv + 0x800000) <= 0xFFFFFFu)
                            {
                                Volatile.Write(ref slotRef, (1UL << 56) | (((ulong)(uint)adv & 0xFFFFFFUL) << 32) | ((ulong)gid << 16) | c);
                            }
                        }
                        else
                        {
                            Volatile.Write(ref slotRef, (3UL << 56) | ((ulong)gid << 16) | c);
                        }
                    }
                }

                runCps[i] = (int)c;
                runGids[i] = gid;
                if (IsComplexScriptCodePoint((int)c)) hasComplex = true;
            }

            float faceScale = ctx.FaceScale;
            float scaledFontSize = fontSize * faceScale;
            float runScale = scaledFontSize / 1000f;
            bool sb = ctx.SynthBold;
            float sbAdd = sb ? MathF.Max(0.4f, scaledFontSize * 0.03f) : 0f;
            float penX = 0f;

            OpenTypeFeatures effFeatures = style.Features;
            if (hasComplex)
            {
                effFeatures |= OpenTypeFeatures.ComplexScriptShaping | OpenTypeFeatures.MarkPositioning | OpenTypeFeatures.MarkToMark;
            }

            if (font.FeatureTable.HasContextualGsubLookups || font.FeatureTable.HasAnyGsubSubstitutions ||
                font.FeatureTable.HasContextualGposLookups || font.FeatureTable.HasAnyMarkOffsets)
            {
                List<SubstitutedGlyphEntry> subScratch = t_subScratch ??= new(64);
                List<ShapedGlyph> shapedScratch = t_shapedScratch ??= new(64);
                font.FeatureTable.ShapeGlyphRunInto(runCps, runGids, effFeatures, subScratch, shapedScratch,
                    advanceWidthsDesignUnits: font.AdvanceWidths);
                bool gposAppliedKern = (effFeatures & OpenTypeFeatures.PairKerning) == OpenTypeFeatures.PairKerning && font.FeatureTable.HasGposKernLookups;

                ushort prevGid = 0;
                bool anyOut = false;
                for (int k = 0; k < shapedScratch.Count; k++)
                {
                    ShapedGlyph sg = shapedScratch[k];
                    bool isMark = IsCombiningMark(sg.SourceCodePoint) ||
                                  font.FeatureTable.Gdef.GetGlyphClass(sg.GlyphId) == GdefGlyphClass.Mark;
                    if (!isMark && k > 0 && cache.HasAnyKerning && !gposAppliedKern)
                    {
                        penX += font.GetKerningAdjustment1000(prevGid, sg.GlyphId) * runScale;
                    }

                    float advBase = font.GetAdvanceWidth1000(sg.GlyphId);
                    float advDelta = font.ScaleTo1000(sg.XAdvance);
                    float adv = isMark
                        ? Math.Max(0f, advDelta * runScale)
                        : Math.Max(0f, ((advBase + advDelta) * runScale) + style.LetterSpacing);
                    if (sb && !isMark) adv += sbAdd;

                    penX += adv;
                    if (!isMark) prevGid = sg.GlyphId;
                    anyOut = true;
                }
                width = MathF.Max(0f, penX - (anyOut ? style.LetterSpacing : 0f));
                return true;
            }

            ushort pGid = 0;
            for (int k = 0; k < count; k++)
            {
                ushort gid = style.Features != OpenTypeFeatures.None
                    ? font.FeatureTable.ApplyFeatureChain(runGids[k], style.Features)
                    : runGids[k];
                bool isMark = IsCombiningMark(runCps[k]);
                if (!isMark && k > 0 && cache.HasAnyKerning)
                {
                    penX += font.GetKerningAdjustment1000(pGid, gid) * runScale;
                }
                float adv = isMark ? 0f : (font.GetAdvanceWidth1000(gid) * runScale) + style.LetterSpacing;
                if (sb && !isMark) adv += sbAdd;
                penX += adv;
                if (!isMark) pGid = gid;
            }
            width = MathF.Max(0f, penX - (count > 0 ? style.LetterSpacing : 0f));
            return true;
        }
        finally
        {
            if (rentedCps is not null) ArrayPool<int>.Shared.Return(rentedCps);
            if (rentedGids is not null) ArrayPool<ushort>.Shared.Return(rentedGids);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMeasurePlainNonAsciiChar(
        uint c,
        ParsedFont font,
        ParsedFont.AsciiMetricsCache cache,
        bool hasAnyKern,
        ref ushort asciiGidRef,
        ref int prevAscii,
        ref int prevKernRow,
        ref ushort prevGid,
        ref int sum1000)
    {
        bool isPlainBmp =
            (c >= 0x00A0u && c < 0x0300u) ||
            (c >= 0x0370u && c <= 0x052Fu) ||
            (c >= 0x2010u && c <= 0x2027u) ||
            (c >= 0x2030u && c <= 0x205Eu) ||
            (c >= 0x20A0u && c <= 0x20CFu) ||
            (c >= 0x3000u && c <= 0x9FFFu) ||
            (c >= 0xAC00u && c <= 0xD7A3u) ||
            (c >= 0xF900u && c <= 0xFAFFu) ||
            (c >= 0xFB00u && c <= 0xFB06u) ||
            (c >= 0xFF01u && c <= 0xFF60u);
        if (!isPlainBmp)
        {
            return false;
        }

        ref ulong slotRef = ref Unsafe.Add(
            ref MemoryMarshal.GetArrayDataReference(cache.NonAsciiMetricCache),
            (int)((c * 0x9E3779B1u) >> 22));
        ulong packed = Volatile.Read(ref slotRef);
        ushort gid;
        int adv;

        if ((packed & 0xFFFFUL) == c && (packed >> 56) != 0)
        {
            if ((packed >> 56) != 1)
            {
                return false;
            }
            gid = (ushort)(packed >> 16);
            adv = (int)(((long)packed << 8) >> 40);
        }
        else
        {
            if (!font.TryGetGlyphId((int)c, out gid) || gid == 0 ||
                !cache.IsDefaultGsubSafeGlyph(gid) ||
                font.FeatureTable.Gdef.GetGlyphClass(gid) == GdefGlyphClass.Mark)
            {
                ulong tag = gid != 0 ? (3UL << 56) | ((ulong)gid << 16) | c : (2UL << 56) | c;
                Volatile.Write(ref slotRef, tag);
                return false;
            }

            adv = font.GetAdvanceWidth1000(gid);
            if ((uint)(adv + 0x800000) <= 0xFFFFFFu)
            {
                ulong entry = (1UL << 56) | (((ulong)(uint)adv & 0xFFFFFFUL) << 32) | ((ulong)gid << 16) | c;
                Volatile.Write(ref slotRef, entry);
            }
        }

        if (hasAnyKern)
        {
            ushort leftGid = prevAscii >= 0 ? Unsafe.Add(ref asciiGidRef, prevAscii) : prevGid;
            if (leftGid != 0)
            {
                sum1000 += font.GetKerningAdjustment1000(leftGid, gid);
            }
        }

        sum1000 += adv;
        prevAscii = -1;
        prevKernRow = -1;
        prevGid = gid;
        return true;
    }
}

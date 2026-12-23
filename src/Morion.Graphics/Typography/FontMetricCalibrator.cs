using System;
using System.Collections.Concurrent;

namespace Morion.Graphics.Typography;

/// <summary>
/// 跨平台替代字型動態尺度校準器（對等 CSS <c>size-adjust</c>）：
/// 當系統缺少 <c>Segoe UI</c> / <c>Consolas</c> 而回退至較寬或較窄之替代字型（例如 <c>DejaVu Sans</c>）時，
/// 依實測平均字寬計算安全縮放係數以維持跨平台寬度與折行點一致，同時保留 CJK 全形字型 1:1 比例不縮放。
/// </summary>
public static class FontMetricCalibrator
{
    private const string LatinProbe = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 ";

    private const float SegoeUiRegularAvg1000 = 546.2627f;
    private const float SegoeUiBoldAvg1000 = 588.1464f;
    private const float ConsolasRegularAvg1000 = 549.8047f;
    private const float ConsolasBoldAvg1000 = 549.8047f;
    private const float ArialRegularAvg1000 = 574.2885f;
    private const float ArialBoldAvg1000 = 598.9041f;

    private static readonly ConcurrentDictionary<(string CanonicalReq, int FontId, int WeightBucket), float> ScaleCache = new();

    /// <summary>是否啟用跨平台替代字型自動寬度校準（預設為 <c>true</c>）。</summary>
    public static bool EnableCrossPlatformMetricCalibration { get; set; } = true;

    public static float GetFaceScale(string? requestedFamily, RegisteredFontFace face, int desiredWeight)
    {
        if (!EnableCrossPlatformMetricCalibration)
        {
            return 1.0f;
        }

        ArgumentNullException.ThrowIfNull(face);
        if (requestedFamily is not null &&
            string.Equals(face.FamilyName, requestedFamily, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0f;
        }

        string canonicalReq = FontFamilyFallbackCatalog.NormalizePrimaryAlias(requestedFamily);
        int weightBucket = desiredWeight >= 600 ? 700 : 400;
        var key = (canonicalReq, face.FontId, weightBucket);
        if (ScaleCache.TryGetValue(key, out float cached))
        {
            return cached;
        }

        float scale = ComputeFaceScale(canonicalReq, face, desiredWeight);
        ScaleCache.TryAdd(key, scale);
        return scale;
    }

    public static float ComputeCalibrationFactor(string canonicalRequested, int desiredWeight, float actualAvg1000, string resolvedFamily, bool isExactMatch, bool coversLatin)
    {
        if (!EnableCrossPlatformMetricCalibration || isExactMatch || !coversLatin || FontRegistry.IsCjkFamily(resolvedFamily))
        {
            return 1.0f;
        }

        if (actualAvg1000 <= 10f)
        {
            return 1.0f;
        }

        bool isBold = desiredWeight >= 600;
        float refAvg1000 = canonicalRequested.ToUpperInvariant() switch
        {
            "CONSOLAS" => isBold ? ConsolasBoldAvg1000 : ConsolasRegularAvg1000,
            "ARIAL" => isBold ? ArialBoldAvg1000 : ArialRegularAvg1000,
            _ => isBold ? SegoeUiBoldAvg1000 : SegoeUiRegularAvg1000
        };

        float ratio = refAvg1000 / actualAvg1000;
        if (MathF.Abs(ratio - 1.0f) < 0.01f)
        {
            return 1.0f;
        }

        return Math.Clamp(ratio, 0.82f, 1.10f);
    }

    private static bool IsStandardCanonicalTarget(string canonicalReq)
        => string.Equals(canonicalReq, "Segoe UI", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(canonicalReq, "Consolas", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(canonicalReq, "Arial", StringComparison.OrdinalIgnoreCase);

    private static float ComputeFaceScale(string canonicalReq, RegisteredFontFace face, int desiredWeight)
    {
        if (!IsStandardCanonicalTarget(canonicalReq))
        {
            return 1.0f;
        }

        bool isExactMatch = string.Equals(face.FamilyName, canonicalReq, StringComparison.OrdinalIgnoreCase);
        if (isExactMatch || FontRegistry.IsCjkFamily(face.FamilyName))
        {
            return 1.0f;
        }

        float[]? varCoords = VariableFontMetrics.ResolveWeightNormalizedCoords(face.Font, desiredWeight);
        bool synthBold = desiredWeight >= 600 && face.Weight < 550 && !VariableFontMetrics.CanSatisfyWeight(face.Font, desiredWeight);
        float sum = 0f;
        int covered = 0;
        for (int i = 0; i < LatinProbe.Length; i++)
        {
            if (face.Font.TryGetGlyphId(LatinProbe[i], out ushort gid))
            {
                float adv = face.Font.GetAdvanceWidth1000(gid, varCoords);
                if (synthBold)
                {
                    adv += 30f;
                }

                sum += adv;
                covered++;
            }
        }

        bool coversLatin = covered == LatinProbe.Length;
        float actualAvg = covered > 0 ? sum / covered : 0f;
        return ComputeCalibrationFactor(canonicalReq, desiredWeight, actualAvg, face.FamilyName, isExactMatch, coversLatin);
    }
}

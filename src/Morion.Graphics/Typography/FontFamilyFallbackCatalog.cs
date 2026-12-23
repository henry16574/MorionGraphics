using System;
using System.Collections.Generic;

namespace Morion.Graphics.Typography;

/// <summary>
/// 跨平台 CSS 字型堆疊正規化與度量化對齊回退目錄（保留明確指定之開源字型家族，僅正規化通用關鍵字並為系統替代字型提供回退順序）。
/// </summary>
internal static class FontFamilyFallbackCatalog
{
    internal static readonly string[] UiSansFallbacks =
        ["Ubuntu Sans", "Ubuntu", "Liberation Sans", "Noto Sans", "Roboto", "Droid Sans", "SF Pro Text", "Helvetica Neue", "Arial", "DejaVu Sans"];

    internal static readonly string[] UiSansFallbacksWithSegoe =
        ["Segoe UI", ..UiSansFallbacks];

    internal static readonly string[] MonoFallbacks =
        ["Ubuntu Sans Mono", "Ubuntu Mono", "Liberation Mono", "Noto Sans Mono", "Droid Sans Mono", "SF Mono", "Menlo", "Courier New", "DejaVu Sans Mono"];

    internal static readonly string[] MonoFallbacksWithConsolas =
        ["Consolas", "Cascadia Mono", "Cascadia Code", ..MonoFallbacks];

    internal static readonly string[] SerifFallbacks =
        ["Cambria", "Times New Roman", "Liberation Serif", "Noto Serif", "DejaVu Serif"];

    internal static readonly string[] SerifFallbacksWithCambria =
        ["Cambria", "Noto Serif TC", "Noto Serif CJK TC", ..SerifFallbacks[1..]];

    internal static readonly string[] CjkFallbacks =
        ["Noto Sans TC", "Noto Sans CJK TC", "Microsoft JhengHei", "PingFang TC", "Noto Sans CJK SC"];

    internal static string NormalizeSingleFamilyAlias(string? familyToken)
    {
        if (string.IsNullOrWhiteSpace(familyToken)) return "Segoe UI";
        string trimmed = familyToken.Trim().Trim('"', '\'', ' ');
        if (trimmed.Length == 0) return "Segoe UI";

        if (string.Equals(trimmed, "system-ui", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "sans-serif", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Segoe UI", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Segoe UI Variable", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Segoe UI Semibold", StringComparison.OrdinalIgnoreCase))
            return "Segoe UI";
        if (string.Equals(trimmed, "Microsoft JhengHei", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Microsoft JhengHei UI", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "微軟正黑體", StringComparison.Ordinal))
            return "Microsoft JhengHei";
        if (string.Equals(trimmed, "monospace", StringComparison.OrdinalIgnoreCase))
            return "Consolas";
        if (string.Equals(trimmed, "serif", StringComparison.OrdinalIgnoreCase))
            return "Cambria";
        return trimmed;
    }

    internal static string NormalizePrimaryAlias(string? familyList)
    {
        if (string.IsNullOrWhiteSpace(familyList)) return "Segoe UI";
        int comma = familyList.IndexOf(',');
        string first = comma >= 0 ? familyList[..comma] : familyList;
        return NormalizeSingleFamilyAlias(first);
    }

    internal static List<string> ParseNormalizedFamilyStack(string? familyList)
    {
        if (string.IsNullOrWhiteSpace(familyList))
        {
            return ["Segoe UI"];
        }

        string[] parts = familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            string norm = NormalizeSingleFamilyAlias(parts[i]);
            if (!result.Contains(norm, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(norm);
            }
        }

        if (result.Count == 0)
        {
            result.Add("Segoe UI");
        }

        return result;
    }

    internal static ReadOnlySpan<string> GetAliasFallbacks(string canonicalFamily)
    {
        string upper = canonicalFamily.ToUpperInvariant();
        if (upper is "CONSOLAS" or "CASCADIA MONO" or "CASCADIA CODE" or "JETBRAINS MONO"
            or "FIRA CODE" or "SF MONO" or "MENLO" or "COURIER NEW" or "COURIER"
            || upper.Contains("MONO", StringComparison.Ordinal))
        {
            return MonoFallbacksWithConsolas;
        }

        if (FontRegistry.IsCjkFamily(canonicalFamily))
        {
            return CjkFallbacks;
        }

        if (upper is "CAMBRIA" or "GEORGIA" or "TIMES NEW ROMAN"
            || upper.Contains("SERIF", StringComparison.Ordinal))
        {
            return SerifFallbacksWithCambria;
        }

        if (upper is "SEGOE UI" or "INTER" or "ROBOTO" or "SF PRO" or "SF PRO TEXT" or "SF PRO DISPLAY"
            or "CALIBRI" or "APTOS" or "ARIAL" or "HELVETICA" or "TAHOMA"
            or "UBUNTU SANS" or "UBUNTU" or "LIBERATION SANS" or "NOTO SANS" or "DEJAVU SANS")
        {
            return UiSansFallbacksWithSegoe;
        }

        return [];
    }
}

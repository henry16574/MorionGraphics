using System.Globalization;

namespace Morion.Graphics.Charts.Core;

public readonly record struct AxisTick(double Position, string Label, bool IsMajor);

/// <summary>決定性座標軸刻度生成器（支援 Linear Nice-Interval、Log10、Unix DateTime 與 Categorical）。</summary>
public static class TickGenerator
{
    private static readonly double[] NiceDateTimeIntervals =
    [
        0.001, 0.005, 0.01, 0.05, 0.1, 0.25, 0.5,
        1.0, 5.0, 10.0, 30.0, 60.0, 300.0, 900.0,
        3600.0, 14400.0, 43200.0, 86400.0,
        86400.0 * 7.0, 86400.0 * 30.0, 86400.0 * 90.0, 86400.0 * 365.0
    ];

    public static IReadOnlyList<AxisTick> GenerateLinearTicks(
        double min,
        double max,
        float pixelSpan,
        float minSpacingPx = 72f,
        Func<double, string>? formatter = null)
    {
        var ticks = new List<AxisTick>();
        if (!double.IsFinite(min) || !double.IsFinite(max) || Math.Abs(max - min) < 1e-15 || !float.IsFinite(pixelSpan) || pixelSpan < 8f)
            return ticks;

        bool reversed = min > max;
        double lo = reversed ? max : min;
        double hi = reversed ? min : max;
        double span = hi - lo;
        int maxTickCount = Math.Clamp((int)Math.Floor(pixelSpan / Math.Max(24f, minSpacingPx)), 2, 16);
        double rawStep = span / maxTickCount;
        double mag = Math.Pow(10.0, Math.Floor(Math.Log10(Math.Max(1e-15, rawStep))));
        double norm = rawStep / mag;
        double niceMult = norm switch { <= 1.2 => 1.0, <= 2.2 => 2.0, <= 3.5 => 2.5, <= 6.5 => 5.0, _ => 10.0 };
        double step = niceMult * mag;
        if (step <= 0 || !double.IsFinite(step)) return ticks;

        double first = Math.Ceiling(lo / step) * step;
        for (int i = 0; i < 64; i++)
        {
            double v = first + (i * step);
            if (v > hi + (step * 1e-6)) break;
            double cleanV = Math.Abs(v) < step * 1e-9 ? 0.0 : v;
            ticks.Add(new AxisTick(cleanV, formatter is not null ? formatter(cleanV) : FormatNumber(cleanV, step), IsMajor: true));

            double minor = cleanV + (step * 0.5);
            if (minor > lo && minor < hi) ticks.Add(new AxisTick(minor, string.Empty, IsMajor: false));
        }

        if (reversed && ticks.Count > 1) ticks.Reverse();
        return ticks;
    }

    public static IReadOnlyList<AxisTick> GenerateLog10Ticks(double min, double max, Func<double, string>? formatter = null)
    {
        var ticks = new List<AxisTick>();
        if (!double.IsFinite(min) || !double.IsFinite(max) || Math.Abs(max - min) < 1e-15) return ticks;

        bool reversed = min > max;
        double lo = reversed ? max : min;
        double hi = reversed ? min : max;
        double safeMin = Math.Max(1e-12, lo);
        double minSpanMax = safeMin * 1.001;
        double safeMax = Math.Max(double.IsFinite(minSpanMax) ? minSpanMax : safeMin, hi);
        double logMin = Math.Log10(safeMin);
        double logMax = Math.Log10(safeMax);
        if (!double.IsFinite(logMin) || !double.IsFinite(logMax)) return ticks;

        int expStart = (int)Math.Clamp(Math.Floor(logMin), -12.0, 300.0);
        int expEnd = (int)Math.Clamp(Math.Ceiling(logMax), expStart, 300.0);
        int expSpan = expEnd - expStart;
        int expStep = expSpan > 16 ? Math.Max(1, (expSpan + 11) / 12) : 1;
        int majorCount = 0;

        for (int e = expStart; e <= expEnd; e += expStep)
        {
            double decade = Math.Pow(10.0, e);
            if (!double.IsFinite(decade) || decade <= 0.0) continue;

            if (decade >= safeMin * 0.999 && decade <= safeMax * 1.001)
            {
                string label = formatter is not null
                    ? formatter(decade)
                    : (e is >= -2 and <= 3
                        ? decade.ToString("0.##", CultureInfo.InvariantCulture)
                        : string.Create(CultureInfo.InvariantCulture, $"10^{e}"));
                ticks.Add(new AxisTick(decade, label, IsMajor: true));
                majorCount++;
            }

            if (expStep == 1 && expSpan <= 6)
            {
                for (int m = 2; m <= 9; m++)
                {
                    double sub = m * decade;
                    if (double.IsFinite(sub) && sub > safeMin && sub < safeMax)
                        ticks.Add(new AxisTick(sub, string.Empty, IsMajor: false));
                }
            }
        }

        if (majorCount == 0) return GenerateLinearTicks(min, max, 360f, 72f, formatter);
        if (reversed && ticks.Count > 1) ticks.Reverse();
        return ticks;
    }

    public static IReadOnlyList<AxisTick> GenerateDateTimeTicks(
        double minUnixSeconds,
        double maxUnixSeconds,
        float pixelSpan,
        float minSpacingPx = 92f,
        Func<double, string>? formatter = null)
    {
        var ticks = new List<AxisTick>();
        if (!double.IsFinite(minUnixSeconds) || !double.IsFinite(maxUnixSeconds) ||
            Math.Abs(maxUnixSeconds - minUnixSeconds) < 1e-12 || !float.IsFinite(pixelSpan) || pixelSpan < 8f)
            return ticks;

        bool reversed = minUnixSeconds > maxUnixSeconds;
        double lo = reversed ? maxUnixSeconds : minUnixSeconds;
        double hi = reversed ? minUnixSeconds : maxUnixSeconds;
        double spanSec = hi - lo;
        int maxTicks = Math.Clamp((int)Math.Floor(pixelSpan / Math.Max(36f, minSpacingPx)), 2, 12);
        double target = spanSec / maxTicks;
        double step = NiceDateTimeIntervals[^1];
        for (int i = 0; i < NiceDateTimeIntervals.Length; i++)
        {
            if (NiceDateTimeIntervals[i] >= target) { step = NiceDateTimeIntervals[i]; break; }
        }
        if (target > step) step = Math.Pow(10.0, Math.Floor(Math.Log10(target))) * 2.0;

        bool subSecond = step < 1.0;
        string fmt = subSecond
            ? "HH:mm:ss.fff"
            : spanSec switch { <= 3600 * 4 => "HH:mm:ss", <= 86400 * 3 => "MM-dd HH:mm", <= 86400 * 180 => "MM-dd", _ => "yyyy-MM-dd" };

        double first = Math.Ceiling(lo / step) * step;
        for (int i = 0; i < 48; i++)
        {
            double s = first + (i * step);
            if (s > hi + (step * 1e-6)) break;

            string label;
            if (formatter is not null) label = formatter(s);
            else if (subSecond)
            {
                long wholeSec = (long)Math.Clamp(Math.Floor(s + 1e-9), -62135596800L, 253402300799L);
                int millis = (int)Math.Round((s - wholeSec) * 1000.0);
                if (millis >= 1000 && wholeSec < 253402300799L) { wholeSec++; millis -= 1000; }
                millis = Math.Clamp(millis, 0, 999);
                string hms = DateTimeOffset.FromUnixTimeSeconds(wholeSec).UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                label = string.Create(CultureInfo.InvariantCulture, $"{hms}.{millis:000}");
            }
            else
            {
                long secLong = (long)Math.Clamp(Math.Round(s), -62135596800L, 253402300799L);
                label = DateTimeOffset.FromUnixTimeSeconds(secLong).UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture);
            }
            ticks.Add(new AxisTick(s, label, IsMajor: true));
        }

        if (reversed && ticks.Count > 1) ticks.Reverse();
        return ticks;
    }

    public static IReadOnlyList<AxisTick> GenerateCategoricalTicks(
        IReadOnlyList<(double Position, string Label)> customTicks,
        double min,
        double max)
    {
        ArgumentNullException.ThrowIfNull(customTicks);
        var ticks = new List<AxisTick>(customTicks.Count);
        if (!double.IsFinite(min) || !double.IsFinite(max)) return ticks;

        bool reversed = min > max;
        double lo = reversed ? max : min;
        double hi = reversed ? min : max;
        double tol = Math.Max(1e-9, (hi - lo) * 1e-6);
        for (int i = 0; i < customTicks.Count; i++)
        {
            (double pos, string label) = customTicks[i];
            if (double.IsFinite(pos) && pos >= lo - tol && pos <= hi + tol)
                ticks.Add(new AxisTick(pos, label, IsMajor: true));
        }

        if (reversed && ticks.Count > 1) ticks.Reverse();
        return ticks;
    }

    public static string FormatNumber(double value, double stepHint = 1.0)
    {
        if (!double.IsFinite(value)) return "NaN";
        double abs = Math.Abs(value);
        if (abs < 1e-12) return "0";
        if (abs >= 1_000_000.0) return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000.0:0.##}M");
        if (abs >= 10_000.0) return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000.0:0.##}K");
        if (abs < 0.001) return value.ToString("0.#e+0", CultureInfo.InvariantCulture);

        int decimals = stepHint < 0.01 ? 3 : (stepHint < 0.2 ? 2 : (stepHint < 1.0 ? 1 : 0));
        if (abs < 10.0 && Math.Abs(value - Math.Round(value)) > 1e-4) decimals = Math.Max(decimals, 2);

        return value.ToString(decimals switch { 0 => "0", 1 => "0.#", 2 => "0.##", _ => "0.###" }, CultureInfo.InvariantCulture);
    }
}

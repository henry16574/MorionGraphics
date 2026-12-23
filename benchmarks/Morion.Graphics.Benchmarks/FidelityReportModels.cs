using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

internal sealed record FidelityReport(
    string GeneratedAt,
    FidelityEnvironment Environment,
    FidelitySummary Summary,
    IReadOnlyList<FidelityCaseReport> FidelityCases,
    IReadOnlyList<ConformanceSuiteReport> ConformanceSuites);

internal sealed record FidelityEnvironment(
    string Os,
    string Runtime,
    string SkiaSharpVersion);

internal sealed record FidelitySummary(
    int Total,
    int Passed,
    int Failed);

internal sealed record FidelityCaseReport(
    string Name,
    string Category,
    string Target,
    string Status,
    string Metrics,
    double? PsnrDb,
    double? Ssim,
    double? MeanDeltaE2000);

internal sealed record ConformanceSuiteReport(
    string Name,
    string Standard,
    string Reference,
    int VectorsTotal,
    int VectorsPassed,
    string Status,
    string Metrics);

internal static class FidelityReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static FidelityEnvironment CaptureEnvironment() =>
        new(
            RuntimeInformation.OSDescription.Trim(),
            RuntimeInformation.FrameworkDescription.Trim(),
            ResolveSkiaSharpVersion());

    public static double? FiniteOrNull(double value, int decimals) =>
        double.IsFinite(value) ? Math.Round(value, decimals, MidpointRounding.AwayFromZero) : null;

    public static FidelityCaseReport CreatePerceptualCase(
        string name,
        string category,
        string target,
        string status,
        string metrics,
        in PerceptualDiffStats stats) =>
        new(
            name,
            category,
            target,
            status,
            metrics,
            FiniteOrNull(stats.PsnrDb, 2),
            FiniteOrNull(stats.Ssim, 5),
            FiniteOrNull(stats.MeanDeltaE2000, 4));

    public static string WriteJson(string path, IReadOnlyList<FidelityCaseReport> fidelityCases, IReadOnlyList<ConformanceSuiteReport> conformanceSuites)
    {
        int total = fidelityCases.Count + conformanceSuites.Count;
        int passed = fidelityCases.Count(c => c.Status == "PASS") + conformanceSuites.Count(s => s.Status == "PASS");
        int failed = total - passed;

        var report = new FidelityReport(
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            CaptureEnvironment(),
            new FidelitySummary(total, passed, failed),
            fidelityCases,
            conformanceSuites);

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(report, JsonOptions);
        File.WriteAllText(path, json + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static string ResolveSkiaSharpVersion()
    {
        Assembly asm = typeof(SKSurface).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString() ?? "unknown";
    }
}

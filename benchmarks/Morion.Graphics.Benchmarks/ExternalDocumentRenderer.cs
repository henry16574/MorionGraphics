using System.Diagnostics;
using System.Globalization;
using SkiaSharp;

namespace Morion.Graphics.Benchmarks;

/// <summary>透過外部獨立渲染器（WSL2 Ghostscript / Microsoft Edge Headless）回繪 PDF 與 SVG 以供像素級比對。</summary>
internal static class ExternalDocumentRenderer
{
    public static bool TryRenderPdfViaGhostscript(
        byte[] pdfBytes,
        int expectedWidth,
        int expectedHeight,
        out byte[] rgbaPixels,
        out string? error)
    {
        rgbaPixels = [];
        error = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "morion_doc_fidelity", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string pdfPath = Path.Combine(tempDir, "doc.pdf");
        string pngPath = Path.Combine(tempDir, "doc.png");
        try
        {
            File.WriteAllBytes(pdfPath, pdfBytes);
            string wslPdf = ToWslPath(pdfPath);
            string wslPng = ToWslPath(pngPath);

            var psi = new ProcessStartInfo("wsl")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("Ubuntu-24.04");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("gs");
            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add("-dSAFER");
            psi.ArgumentList.Add("-dBATCH");
            psi.ArgumentList.Add("-dNOPAUSE");
            psi.ArgumentList.Add("-sDEVICE=png16m");
            psi.ArgumentList.Add("-r72");
            psi.ArgumentList.Add("-dGraphicsAlphaBits=4");
            psi.ArgumentList.Add("-dTextAlphaBits=4");
            psi.ArgumentList.Add($"-sOutputFile={wslPng}");
            psi.ArgumentList.Add(wslPdf);

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start wsl gs.");
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(30000))
            {
                proc.Kill(entireProcessTree: true);
                error = "Ghostscript timed out (30s).";
                return false;
            }
            if (proc.ExitCode != 0 || !File.Exists(pngPath))
            {
                error = $"Ghostscript exit={proc.ExitCode}: {stderr.Trim()}";
                return false;
            }

            return DecodePngExactSize(pngPath, expectedWidth, expectedHeight, out rgbaPixels, out error);
        }
        catch (Exception ex)
        {
            error = $"Ghostscript failed: {ex.Message}";
            return false;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public static bool TryRenderSvgViaEdge(
        byte[] svgBytes,
        int expectedWidth,
        int expectedHeight,
        out byte[] rgbaPixels,
        out string? error)
    {
        rgbaPixels = [];
        error = null;
        string? edgePath = FindEdgeExecutable();
        if (edgePath is null)
        {
            error = "Microsoft Edge executable not found.";
            return false;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "morion_doc_fidelity", Guid.NewGuid().ToString("N"));
        string profileDir = Path.Combine(tempDir, "profile");
        Directory.CreateDirectory(profileDir);
        string svgPath = Path.Combine(tempDir, "doc.svg");
        string pngPath = Path.Combine(tempDir, "doc.png");
        try
        {
            File.WriteAllBytes(svgPath, svgBytes);
            string uri = new Uri(svgPath).AbsoluteUri;

            var psi = new ProcessStartInfo(edgePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--headless=new");
            psi.ArgumentList.Add("--disable-gpu");
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add($"--user-data-dir={profileDir}");
            psi.ArgumentList.Add("--hide-scrollbars");
            psi.ArgumentList.Add("--force-device-scale-factor=1");
            psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"--window-size={expectedWidth},{expectedHeight}"));
            psi.ArgumentList.Add($"--screenshot={pngPath}");
            psi.ArgumentList.Add(uri);

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start msedge.");
            if (!proc.WaitForExit(30000))
            {
                proc.Kill(entireProcessTree: true);
                error = "Edge headless timed out (30s).";
                return false;
            }
            if (!File.Exists(pngPath))
            {
                error = $"Edge screenshot not produced (exit={proc.ExitCode}).";
                return false;
            }

            return DecodePngExactSize(pngPath, expectedWidth, expectedHeight, out rgbaPixels, out error);
        }
        catch (Exception ex)
        {
            error = $"Edge SVG render failed: {ex.Message}";
            return false;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static bool DecodePngExactSize(
        string pngPath,
        int expectedWidth,
        int expectedHeight,
        out byte[] rgbaPixels,
        out string? error)
    {
        rgbaPixels = [];
        error = null;
        using SKBitmap? bmp = SKBitmap.Decode(pngPath);
        if (bmp is null)
        {
            error = $"Failed to decode rendered PNG: {pngPath}";
            return false;
        }
        if (bmp.Width != expectedWidth || bmp.Height != expectedHeight)
        {
            error = $"Rendered size mismatch: got {bmp.Width}x{bmp.Height}, expected {expectedWidth}x{expectedHeight}.";
            return false;
        }
        rgbaPixels = CrossTargetDataFactory.ReadSkBitmapRgba(bmp, SKAlphaType.Opaque);
        return true;
    }

    private static string? FindEdgeExecutable()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ToWslPath(string winPath)
    {
        string full = Path.GetFullPath(winPath);
        char drive = char.ToLowerInvariant(full[0]);
        string rest = full[2..].Replace('\\', '/');
        return $"/mnt/{drive}{rest}";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp folder
        }
    }
}

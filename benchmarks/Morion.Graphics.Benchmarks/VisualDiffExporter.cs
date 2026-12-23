using System.Globalization;
using System.Net;
using System.Text;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Benchmarks;

internal readonly record struct VisualDiffEntry(
    string CaseKey,
    string FileName,
    string Title,
    string Status,
    int Width,
    int Height,
    PerceptualDiffStats Stats);

/// <summary>自動匯出「Reference | Morion | 10× 差異熱圖」三聯並排 PNG 與 HTML 檢視頁。</summary>
internal sealed class VisualDiffExporter
{
    private readonly List<VisualDiffEntry> _entries = [];
    public string OutputDirectory { get; }

    public VisualDiffExporter(string outputDirectory)
    {
        OutputDirectory = outputDirectory;
        Directory.CreateDirectory(OutputDirectory);
    }

    public IReadOnlyList<VisualDiffEntry> Entries => _entries;

    public void ExportTriptych(
        string caseKey,
        string title,
        ReadOnlySpan<byte> refRgba,
        bool refIsPremul,
        ReadOnlySpan<byte> moStraightRgba,
        int width,
        int height,
        bool hasAlpha,
        PerceptualDiffStats stats,
        string status)
    {
        if (width <= 0 || height <= 0) return;
        const int divider = 2;
        int outW = (width * 3) + (divider * 2);
        int outH = height;
        byte[] pixels = new byte[outW * outH * 4];

        // Fill dark divider background
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 48;
            pixels[i + 1] = 54;
            pixels[i + 2] = 68;
            pixels[i + 3] = 255;
        }

        int midOffsetX = width + divider;
        int heatOffsetX = (width * 2) + (divider * 2);

        for (int y = 0; y < height; y++)
        {
            int srcRow = y * width * 4;
            int dstRow = y * outW * 4;
            for (int x = 0; x < width; x++)
            {
                int si = srcRow + (x * 4);
                byte sa = refRgba[si + 3];
                byte sr = refIsPremul ? refRgba[si] : Premul(refRgba[si], sa);
                byte sg = refIsPremul ? refRgba[si + 1] : Premul(refRgba[si + 1], sa);
                byte sb = refIsPremul ? refRgba[si + 2] : Premul(refRgba[si + 2], sa);

                byte ma = moStraightRgba[si + 3];
                byte mr = Premul(moStraightRgba[si], ma);
                byte mg = Premul(moStraightRgba[si + 1], ma);
                byte mb = Premul(moStraightRgba[si + 2], ma);

                int err = Math.Max(Math.Max(Math.Abs(sr - mr), Math.Abs(sg - mg)), Math.Max(Math.Abs(sb - mb), Math.Abs(sa - ma)));
                if (!hasAlpha)
                {
                    err = Math.Max(Math.Max(Math.Abs(refRgba[si] - moStraightRgba[si]), Math.Abs(refRgba[si + 1] - moStraightRgba[si + 1])),
                                   Math.Abs(refRgba[si + 2] - moStraightRgba[si + 2]));
                }

                // Left: reference composited on checkerboard if alpha
                WritePanelPixel(pixels, dstRow + (x * 4), sr, sg, sb, sa, refRgba[si], refRgba[si + 1], refRgba[si + 2], hasAlpha, x, y);
                // Middle: Morion composited on checkerboard if alpha
                WritePanelPixel(pixels, dstRow + ((midOffsetX + x) * 4), mr, mg, mb, ma, moStraightRgba[si], moStraightRgba[si + 1], moStraightRgba[si + 2], hasAlpha, x, y);
                // Right: 10x amplified perceptual diff heatmap
                int amp = Math.Min(255, err * 10);
                MapHeatmap(amp, out byte hr, out byte hg, out byte hb);
                int hi = dstRow + ((heatOffsetX + x) * 4);
                pixels[hi] = hr;
                pixels[hi + 1] = hg;
                pixels[hi + 2] = hb;
                pixels[hi + 3] = 255;
            }
        }

        string safeKey = SanitizeFileName(caseKey);
        string fileName = $"{safeKey}_compare.png";
        byte[] png = ImageCodec.EncodePng(pixels, outW, outH);
        File.WriteAllBytes(Path.Combine(OutputDirectory, fileName), png);
        _entries.Add(new VisualDiffEntry(safeKey, fileName, title, status, width, height, stats));
    }

    public string WriteIndexHtml()
    {
        int pass = _entries.Count(e => e.Status == "PASS");
        int fail = _entries.Count - pass;
        var sb = new StringBuilder(4096);
        sb.Append("""
<!doctype html>
<html lang="zh-Hant">
<head>
<meta charset="utf-8"/>
<title>Morion.Graphics 視覺保真度差異報告（Reference | Morion | 10× 熱圖）</title>
<style>
  body { font-family: system-ui, "Segoe UI", sans-serif; background: #0d1117; color: #e6edf3; margin: 24px; }
  h1 { font-size: 20px; margin-bottom: 6px; }
  .meta { color: #8b949e; margin-bottom: 18px; font-size: 13px; }
  .badge { display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 12px; font-weight: 600; }
  .pass { background: #1a4731; color: #3fb950; }
  .fail { background: #5a1e1e; color: #f85149; }
  .card { background: #161b22; border: 1px solid #30363d; border-radius: 8px; padding: 14px; margin-bottom: 18px; }
  .card-hdr { display: flex; justify-content: space-between; align-items: center; margin-bottom: 8px; }
  .metrics { color: #8b949e; font-size: 12px; font-family: Consolas, monospace; margin-bottom: 10px; }
  img { max-width: 100%; height: auto; image-rendering: pixelated; border: 1px solid #30363d; border-radius: 4px; background: #0b1020; }
  .legend { display: flex; gap: 10px; align-items: center; font-size: 12px; color: #8b949e; margin-bottom: 16px; }
  .ramp { width: 220px; height: 10px; border-radius: 4px; background: linear-gradient(90deg, #0b1020 0%, #1d6fa5 12%, #29c7ac 35%, #f9d423 70%, #ff2e63 100%); }
</style>
</head>
<body>
<h1>Morion.Graphics 視覺保真度差異檢視器</h1>
""");
        sb.Append(CultureInfo.InvariantCulture,
            $"<div class=\"meta\">匯出項目：{_entries.Count} ｜ <span class=\"badge pass\">{pass} PASS</span> <span class=\"badge {(fail > 0 ? "fail" : "pass")}\">{fail} FAIL</span> ｜ 順序：<b>左 = 參考基準</b> ｜ <b>中 = Morion.Graphics</b> ｜ <b>右 = 10× 差異熱圖</b></div>\n");
        sb.Append("<div class=\"legend\"><span>熱圖刻度：0 LSB</span><span class=\"ramp\"></span><span>≥25 LSB（×10 放大飽和）</span></div>\n");

        foreach (VisualDiffEntry e in _entries)
        {
            string psnr = double.IsInfinity(e.Stats.PsnrDb) ? "INF" : $"{e.Stats.PsnrDb:F2} dB";
            string cls = e.Status == "PASS" ? "pass" : "fail";
            sb.Append("<div class=\"card\">\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"  <div class=\"card-hdr\"><span><b>{WebUtility.HtmlEncode(e.Title)}</b> <small>({e.Width}×{e.Height})</small></span><span class=\"badge {cls}\">{e.Status}</span></div>\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"  <div class=\"metrics\">PSNR={psnr} | SSIM={e.Stats.Ssim:F5} | ΔE₀₀ avg={e.Stats.MeanDeltaE2000:F3} p99={e.Stats.P99DeltaE2000:F3} max={e.Stats.MaxDeltaE2000:F2} | MAE={e.Stats.Mae:F2} | Max={e.Stats.MaxDiff} | ≤3:{e.Stats.WithinTol3Pct:F2}%</div>\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"  <a href=\"{WebUtility.UrlEncode(e.FileName)}\"><img src=\"{WebUtility.UrlEncode(e.FileName)}\" alt=\"{WebUtility.HtmlEncode(e.Title)}\"/></a>\n");
            sb.Append("</div>\n");
        }

        sb.Append("</body>\n</html>\n");
        string indexPath = Path.Combine(OutputDirectory, "index.html");
        File.WriteAllText(indexPath, sb.ToString(), new UTF8Encoding(false));
        return indexPath;
    }

    private static void WritePanelPixel(
        byte[] dst, int di,
        byte pr, byte pg, byte pb, byte a,
        byte sr, byte sg, byte sb,
        bool hasAlpha, int x, int y)
    {
        if (!hasAlpha)
        {
            dst[di] = sr;
            dst[di + 1] = sg;
            dst[di + 2] = sb;
            dst[di + 3] = 255;
            return;
        }
        int bg = (((x >> 3) + (y >> 3)) & 1) == 0 ? 226 : 196;
        int inv = 255 - a;
        dst[di] = (byte)Math.Min(255, pr + (((bg * inv) + 127) / 255));
        dst[di + 1] = (byte)Math.Min(255, pg + (((bg * inv) + 127) / 255));
        dst[di + 2] = (byte)Math.Min(255, pb + (((bg * inv) + 127) / 255));
        dst[di + 3] = 255;
    }

    private static void MapHeatmap(int v, out byte r, out byte g, out byte b)
    {
        if (v <= 0) { r = 11; g = 16; b = 32; return; }
        if (v <= 30)
        {
            float t = v / 30f;
            r = Lerp(11, 29, t); g = Lerp(16, 111, t); b = Lerp(32, 165, t);
            return;
        }
        if (v <= 90)
        {
            float t = (v - 30) / 60f;
            r = Lerp(29, 41, t); g = Lerp(111, 199, t); b = Lerp(165, 172, t);
            return;
        }
        if (v <= 180)
        {
            float t = (v - 90) / 90f;
            r = Lerp(41, 249, t); g = Lerp(199, 212, t); b = Lerp(172, 35, t);
            return;
        }
        float th = (v - 180) / 75f;
        r = Lerp(249, 255, th); g = Lerp(212, 46, th); b = Lerp(35, 99, th);
    }

    private static byte Lerp(int a, int b, float t) => (byte)Math.Clamp((int)(a + ((b - a) * t) + 0.5f), 0, 255);
    private static byte Premul(byte c, byte a) => (byte)(((c * a) + 127) / 255);

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name)
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }
        return sb.ToString();
    }
}

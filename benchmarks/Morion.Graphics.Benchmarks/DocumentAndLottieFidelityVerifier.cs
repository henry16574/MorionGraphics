using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Shaders;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Benchmarks;

/// <summary>
/// OpenXPS 文件封裝（ECMA-388 OPC / FixedPage 結構）與 Lottie 向量／JS 表達式／3D 相機保真度與決定性驗證器。
/// </summary>
internal static class DocumentAndLottieFidelityVerifier
{
    private static readonly XNamespace XpsNs = "http://schemas.microsoft.com/xps/2005/06";
    private static readonly XNamespace CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace RelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly string[] RequiredExtensions = ["png", "ttf", "rels", "xml", "fdseq", "fdoc", "fpage"];

    public static FidelityCaseReport VerifyXpsOpcStructure()
    {
        var meta = new DocumentMetadata("Morion & <XPS> Fidelity", "Morion Graphics", "OpenXPS ECMA-388", "Morion.Graphics.Documents");
        var clipPath = new VectorPath();
        clipPath.AddOval(new RectF(0f, 0f, 180f, 180f));
        GradientStop[] stops = [new(0f, Color.Rgb(30, 80, 180)), new(1f, Color.Rgb(15, 30, 75))];

        using var ms = new MemoryStream(16384);
        using (var xps = new XpsDocumentWriter(ms, meta, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            using (FrameCanvas p1 = xps.BeginPage(595f, 842f))
            {
                p1.FillLinearGradient(new RectF(40f, 40f, 515f, 80f), 0f, 12f, stops);
                using FrameCanvas.TransformScope _ = p1.Translate(20f, 140f);
                using FrameCanvas.OpacityScope __ = p1.Opacity(0.85f);
                using FrameCanvas.ClipScope ___ = p1.ClipPath(clipPath);
                p1.FillRoundRect(new RectF(10f, 10f, 140f, 90f), 14f, Brush.Solid(Color.Rgb(240, 180, 40)));
                p1.StrokeEllipse(new RectF(30f, 20f, 100f, 60f), new Stroke(Color.Rgb(20, 30, 50), 2f, StrokeCap.Round));
            }
            using (FrameCanvas p2 = xps.BeginPage(595f, 842f))
            {
                p2.DrawLine(new PointF(40f, 40f), new PointF(555f, 40f), new Stroke(Color.Black, 2f, StrokeCap.Butt));
                p2.FillRoundRect(new RectF(40f, 80f, 515f, 120f), 10f, Brush.Solid(Color.Rgb(40, 140, 220)));
            }
            xps.Close();
        }

        byte[] xpsBytes = ms.ToArray();
        var xmlParts = new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        using (var zip = new ZipArchive(new MemoryStream(xpsBytes), ZipArchiveMode.Read))
        {
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".fdseq", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".fdoc", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".fpage", StringComparison.OrdinalIgnoreCase))
                {
                    using Stream s = entry.Open();
                    xmlParts[entry.FullName] = XDocument.Load(s);
                }
            }
        }

        bool hasRequiredParts =
            xmlParts.ContainsKey("[Content_Types].xml") &&
            xmlParts.ContainsKey("_rels/.rels") &&
            xmlParts.ContainsKey("FixedDocumentSequence.fdseq") &&
            xmlParts.ContainsKey("Documents/1/FixedDocument.fdoc") &&
            xmlParts.ContainsKey("Documents/1/Pages/1.fpage") &&
            xmlParts.ContainsKey("Documents/1/Pages/2.fpage") &&
            xmlParts.ContainsKey("docProps/core.xml");

        int pageRefs = hasRequiredParts ? xmlParts["Documents/1/FixedDocument.fdoc"].Descendants(XpsNs + "PageContent").Count() : 0;
        int canvasCount = hasRequiredParts ? xmlParts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Canvas").Count() : 0;
        int pathCount = hasRequiredParts ? xmlParts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Count() : 0;
        bool hasBezier = hasRequiredParts && xmlParts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path")
            .Any(p => ((string?)p.Attribute("Data") ?? string.Empty).Contains('C', StringComparison.Ordinal));
        bool hasGradient = hasRequiredParts && xmlParts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "LinearGradientBrush").Any();
        bool hasCoreTitle = hasRequiredParts && string.Equals(xmlParts["docProps/core.xml"].Descendants(DcNs + "title").SingleOrDefault()?.Value, "Morion & <XPS> Fidelity", StringComparison.Ordinal);
        bool hasRootRel = hasRequiredParts && xmlParts["_rels/.rels"].Descendants(RelsNs + "Relationship").Any();
        HashSet<string> ctExts = hasRequiredParts
            ? xmlParts["[Content_Types].xml"].Descendants(CtNs + "Default").Select(e => (string)e.Attribute("Extension")!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        bool allExts = RequiredExtensions.All(ctExts.Contains);

        bool pass = hasRequiredParts && pageRefs == 2 && canvasCount == 3 && pathCount >= 3 && hasBezier && hasGradient && hasCoreTitle && hasRootRel && allExts;
        string metrics = string.Create(CultureInfo.InvariantCulture,
            $"XPS={xpsBytes.Length}B | OPC parts={xmlParts.Count} pages={pageRefs} canvases={canvasCount} paths={pathCount} Bezier={hasBezier} Grad={hasGradient} CoreXml={hasCoreTitle}");

        return new FidelityCaseReport(
            "Document_Xps_OpcFixedPageStructure",
            "documents",
            "OpenXPS ECMA-388 2p",
            pass ? "PASS" : "FAIL",
            metrics,
            PsnrDb: null,
            Ssim: null,
            MeanDeltaE2000: null);
    }

    public static FidelityCaseReport VerifyLottieFidelityAnd3D(VisualDiffExporter exporter)
    {
        var failures = new List<string>();

        // 1. Complex 3D + JS Expressions render determinism (bit-exact across two independent passes)
        LottieAnimation complex3D = LottieAnimation.Parse(LottieAndXpsBenchmarks.Build3DExpressionLottieJson());
        RgbaImage pass1 = LottieRenderer.RenderFrameToImage(complex3D, 18f, 256, 256);
        RgbaImage pass2 = LottieRenderer.RenderFrameToImage(complex3D, 18f, 256, 256);
        PerceptualDiffStats detStats = PerceptualQualityMetrics.Compute(pass1.RgbaPixels, false, pass2.RgbaPixels, 256, 256, hasAlpha: true);
        int litPixels = CountLitPixels(pass1);
        if (detStats.ExactMismatchBytes != 0 || litPixels < 5000)
            failures.Add($"determinism(diff={detStats.ExactMismatchBytes}B,lit={litPixels})");

        // 2. Expression kinematics check ($bm_rt + time displacement)
        const string exprJson = """
        {
          "v": "5.7.0", "fr": 30, "ip": 0, "op": 60, "w": 120, "h": 80,
          "layers": [{
            "ind": 1, "ty": 4, "ip": 0, "op": 60,
            "ks": {
              "a": { "a": 0, "k": [0, 0] },
              "p": { "a": 0, "k": [20, 40], "x": "$bm_rt = [value[0] + time * 60, value[1]];" },
              "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 }
            },
            "shapes": [{ "ty": "gr", "it": [
              { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [20, 20] }, "r": { "a": 0, "k": 0 } },
              { "ty": "fl", "c": { "a": 0, "k": [0.95, 0.15, 0.15, 1] }, "o": { "a": 0, "k": 100 } },
              { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
            ]}]
          }]
        }
        """;
        LottieAnimation exprAnim = LottieAnimation.Parse(exprJson);
        int cx0 = FindRedCentroidX(LottieRenderer.RenderFrameToImage(exprAnim, 0f), 40);
        int cx30 = FindRedCentroidX(LottieRenderer.RenderFrameToImage(exprAnim, 30f), 40);
        if (cx0 is < 18 or > 22 || cx30 is < 78 or > 82)
            failures.Add($"expr_shift(cx0={cx0},cx30={cx30})");

        // 3. 3D camera Painter's Z-sort check (closer Blue z=-80 occludes farther Red z=+120 even though Red is index 1)
        const string zSortJson = """
        {
          "v": "5.7.0", "fr": 30, "ip": 0, "op": 30, "w": 160, "h": 120,
          "layers": [
            {
              "ind": 1, "ty": 4, "ddd": 1, "ip": 0, "op": 30,
              "ks": { "a": { "a": 0, "k": [0, 0, 0] }, "p": { "a": 0, "k": [80, 60, 120] }, "s": { "a": 0, "k": [100, 100, 100] } },
              "shapes": [{ "ty": "gr", "it": [
                { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [80, 80] }, "r": { "a": 0, "k": 0 } },
                { "ty": "fl", "c": { "a": 0, "k": [0.95, 0.1, 0.1, 1] }, "o": { "a": 0, "k": 100 } },
                { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
              ]}]
            },
            {
              "ind": 2, "ty": 4, "ddd": 1, "ip": 0, "op": 30,
              "ks": { "a": { "a": 0, "k": [0, 0, 0] }, "p": { "a": 0, "k": [80, 60, -80] }, "s": { "a": 0, "k": [100, 100, 100] } },
              "shapes": [{ "ty": "gr", "it": [
                { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [50, 50] }, "r": { "a": 0, "k": 0 } },
                { "ty": "fl", "c": { "a": 0, "k": [0.1, 0.25, 0.95, 1] }, "o": { "a": 0, "k": 100 } },
                { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
              ]}]
            },
            { "ind": 3, "ty": 13, "ip": 0, "op": 30, "pe": 400, "ks": { "a": { "a": 0, "k": [80, 60, 0] }, "p": { "a": 0, "k": [80, 60, -400] } } }
          ]
        }
        """;
        RgbaImage zImg = LottieRenderer.RenderFrameToImage(LottieAnimation.Parse(zSortJson), 0f);
        int center = ((60 * 160) + 80) * 4;
        bool zOrderOk = zImg.RgbaPixels[center + 3] == 255 && zImg.RgbaPixels[center + 2] > zImg.RgbaPixels[center] + 120;
        if (!zOrderOk) failures.Add($"3d_zsort(R={zImg.RgbaPixels[center]},B={zImg.RgbaPixels[center + 2]})");

        // 4. Temporal progression check (frame 0 != frame 24)
        RgbaImage f0 = LottieRenderer.RenderFrameToImage(complex3D, 0f, 256, 256);
        RgbaImage f24 = LottieRenderer.RenderFrameToImage(complex3D, 24f, 256, 256);
        long motionDiff = PerceptualQualityMetrics.Compute(f0.RgbaPixels, false, f24.RgbaPixels, 256, 256, true).ExactMismatchBytes;
        if (motionDiff < 1000) failures.Add($"motion(diff={motionDiff}B)");

        string status = failures.Count == 0 ? "PASS" : "FAIL";
        exporter.ExportTriptych("animation_lottie_3d_det", "Lottie 3D + Expressions Determinism (256x256)", pass1.RgbaPixels, false, pass2.RgbaPixels, 256, 256, true, detStats, status);

        string metrics = string.Create(CultureInfo.InvariantCulture,
            $"Determinism diff={detStats.ExactMismatchBytes}B SSIM={detStats.Ssim:F4} | ExprShift={cx0}->{cx30}px | 3D Z-Sort={zOrderOk} | LitPx={litPixels} MotionDiff={motionDiff}B");
        if (failures.Count > 0) metrics += " | FAIL: " + string.Join(", ", failures);

        return FidelityReportWriter.CreatePerceptualCase(
            "Animation_Lottie_Expressions3DAndDeterminism",
            "animation",
            "256x256 3D+JS Expr",
            status,
            metrics,
            in detStats);
    }

    private static int CountLitPixels(RgbaImage img)
    {
        int lit = 0;
        for (int i = 3; i < img.RgbaPixels.Length; i += 4)
            if (img.RgbaPixels[i] > 16) lit++;
        return lit;
    }

    private static int FindRedCentroidX(RgbaImage img, int y)
    {
        long sumX = 0, count = 0;
        for (int x = 0; x < img.Width; x++)
        {
            int o = ((y * img.Width) + x) * 4;
            if (img.RgbaPixels[o] > 180 && img.RgbaPixels[o + 3] > 200)
            {
                sumX += x;
                count++;
            }
        }
        return count > 0 ? (int)(sumX / count) : -1;
    }
}

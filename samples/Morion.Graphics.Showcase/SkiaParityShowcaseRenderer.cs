using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Showcase;

internal static class SkiaParityShowcaseRenderer
{
    public static void RenderAll(string outDir)
    {
        HardwareAccelerationBootstrap.Register();
        Av1CodecBootstrap.Register();
        HevcCodecBootstrap.Register();
        JxlCodecBootstrap.Register();
        DngCodecBootstrap.Register();

        RenderFeaturesBoard(Path.Combine(outDir, "morion_features_showcase.png"));
        RenderGpuAndCodecShowcase(outDir);
        ExportDocuments(outDir);
    }

    private static void RenderFeaturesBoard(string outputPath)
    {
        const int w = 1280;
        const int h = 800;
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(w, h);
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Rgb(10, 14, 24));
            c.FillLinearGradient(new RectF(0f, 0f, w, 72f), 0f, 90f,
                [new(0f, Color.Rgb(18, 32, 68)), new(1f, Color.Rgb(12, 18, 34))]);
            c.DrawText("MORION.GRAPHICS — SKIASHARP FEATURE PARITY & HARDWARE ENGINE",
                new RectF(24f, 18f, w - 48f, 36f),
                new TextStyle("Segoe UI", 22f, Color.White, Weight: 700));

            // 1. Full SkSL RuntimeShader (loops + if/else + mat2)
            RuntimeShader sksl = RuntimeShader.CompileSksl("""
                uniform float2 u_res;
                half4 main(float2 coord) {
                    mat2 rot = mat2(0.866, -0.5, 0.5, 0.866);
                    float2 uv = (rot * (coord / u_res));
                    float bands = 0.0;
                    for (int i = 0; i < 3; i++) {
                        bands += 0.25 * sin((uv.x + float(i) * 0.2) * 8.0);
                    }
                    if (uv.y > 0.35) {
                        return half4(clamp(uv.x, 0.0, 1.0), clamp(0.45 + bands, 0.0, 1.0), 0.92, 1.0);
                    }
                    return half4(clamp(0.5 + bands, 0.0, 1.0), 0.35, 0.85, 1.0);
                }
                """);
            sksl.SetUniform("u_res", 360f, 220f);
            DrawPanel(c, new RectF(24f, 90f, 380f, 320f), "01. FULL SkSL (LOOPS / MAT2 / HLSL)");
            c.DrawRoundRect(new RoundRect(new RectF(40f, 138f, 348f, 220f), 14f),
                new Paint { Shader = sksl, Antialias = true });

            // 2. PathOps & PathEffects
            DrawPanel(c, new RectF(428f, 90f, 400f, 320f), "02. PATHOPS BOOLEANS & PATHEFFECTS");
            var rA = new VectorPath(); rA.AddCircle(540f, 225f, 52f);
            var rB = new VectorPath(); rB.AddCircle(592f, 225f, 52f);
            VectorPath xorPath = PathOps.Op(rA, rB, PathOp.Xor);
            c.DrawPath(xorPath, new Paint { Color = Color.Rgb(80, 210, 255), Antialias = true });

            var wave = new VectorPath();
            wave.MoveTo(455f, 330f);
            wave.CubicTo(525f, 270f, 615f, 385f, 795f, 325f);
            var dashed = new DashPathEffect([14f, 7f], 0f);
            c.DrawPath(wave, new Paint
            {
                Color = Color.Rgb(255, 195, 70),
                IsStroke = true,
                StrokeWidth = 5f,
                StrokeCap = StrokeCap.Round,
                PathEffect = dashed,
                Antialias = true
            });

            // 3. DrawVertices + Coons DrawPatch + SaveLayer BackdropFilter
            DrawPanel(c, new RectF(852f, 90f, 404f, 320f), "03. VERTICES / COONS PATCH / SAVELAYER");
            PointF[] vPts = [new(880f, 260f), new(1020f, 150f), new(1040f, 290f)];
            Color[] vClr = [Color.Rgb(255, 70, 120), Color.Rgb(90, 220, 255), Color.Rgb(120, 255, 160)];
            c.DrawVertices(VertexMode.Triangles, vPts, vClr, [], [], new Paint { Antialias = true });

            PointF[] patchPts =
            [
                new(1070f, 150f), new(1120f, 130f), new(1180f, 130f), new(1225f, 150f),
                new(1240f, 195f), new(1240f, 245f), new(1225f, 290f),
                new(1180f, 305f), new(1120f, 305f), new(1070f, 290f),
                new(1055f, 245f), new(1055f, 195f)
            ];
            Color[] patchClr = [Color.Rgb(255, 140, 60), Color.Rgb(90, 160, 255), Color.Rgb(190, 90, 255), Color.Rgb(70, 235, 175)];
            c.DrawPatch(patchPts, patchClr, [], new Paint());

            using (c.ClipRoundRect(new RoundRect(new RectF(876f, 250f, 356f, 110f), 12f)))
            using (c.SaveLayer(paint: new LayerPaint { Opacity = 0.85f, BackdropFilter = ImageFilter.CreateBlur(3f, 3f) }))
            {
                c.FillRoundRect(new RectF(876f, 250f, 356f, 110f), 12f, Color.Rgba(24, 42, 78, 170));
                c.DrawText("SaveLayer BackdropFilter Blur", new RectF(896f, 290f, 316f, 30f),
                    new TextStyle("Segoe UI", 16f, Color.White, Weight: 600, Align: TextAlign.Center));
            }

            // 4. Full SVG DOM Renderer (<style> + <filter> + <pattern>)
            DrawPanel(c, new RectF(24f, 434f, 400f, 342f), "04. SVG CSS + DROP-SHADOW + PATTERN");
            SvgDocument svg = SvgDocument.Parse("""
                <svg xmlns="http://www.w3.org/2000/svg" width="320" height="240" viewBox="0 0 320 240">
                  <style>
                    .card { stroke: #ffffff; stroke-width: 4; }
                  </style>
                  <defs>
                    <linearGradient id="sg" x1="0%" y1="0%" x2="100%" y2="100%">
                      <stop offset="0%" stop-color="#00d2ff"/>
                      <stop offset="100%" stop-color="#ff4b8b"/>
                    </linearGradient>
                    <pattern id="dots" width="16" height="16" patternUnits="userSpaceOnUse">
                      <circle cx="8" cy="8" r="2.5" fill="#ffffff" fill-opacity="0.25"/>
                    </pattern>
                    <filter id="ds">
                      <feDropShadow dx="6" dy="8" stdDeviation="4" flood-color="#000000" flood-opacity="0.55"/>
                    </filter>
                  </defs>
                  <rect class="card" x="20" y="20" width="280" height="200" rx="22" fill="url(#sg)" filter="url(#ds)"/>
                  <rect x="20" y="20" width="280" height="200" rx="22" fill="url(#dots)"/>
                  <path d="M 60 140 C 110 50, 210 210, 260 90" fill="none" stroke="#ffffff" stroke-width="8" stroke-linecap="round"/>
                </svg>
                """);
            RgbaImage svgImg = SvgDocumentRenderer.RenderToImage(svg, 360, 260);
            c.DrawImage(svgImg, new RectF(44f, 488f, 360f, 260f));

            // 5. Lottie Keyframe Vector Animation (Gradient Fill + Text Layer)
            DrawPanel(c, new RectF(448f, 434f, 380f, 342f), "05. LOTTIE GRADIENT + TEXT (FRAME 18)");
            LottieAnimation lottie = LottieAnimation.Parse("""
                {
                  "fr":30,"ip":0,"op":60,"w":240,"h":240,"nm":"Badge",
                  "layers":[
                    {
                      "ind":2,"ty":5,"ip":0,"op":60,
                      "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[120,222]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}},
                      "t":{"d":{"k":[{"t":0,"s":{"t":"MORION LOTTIE","f":"Segoe UI","s":18,"j":2,"fc":[0.85,0.94,1,1]}}]}}
                    },
                    {
                      "ind":1,"ty":4,"ip":0,"op":60,
                      "ks":{"o":{"a":0,"k":100},"r":{"a":1,"k":[{"t":0,"s":[0],"e":[45]},{"t":30,"s":[45]}]},"p":{"a":0,"k":[120,108]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}},
                      "shapes":[
                        {"ty":"sr","sy":1,"p":{"a":0,"k":[0,0]},"pt":{"a":0,"k":6},"or":{"a":0,"k":80},"ir":{"a":0,"k":40},"r":{"a":0,"k":0}},
                        {"ty":"gf","t":1,"s":{"a":0,"k":[-75,-40]},"e":{"a":0,"k":[75,40]},"g":{"p":2,"k":{"a":0,"k":[0,1,0.85,0.2,1,1,0.35,0.65]}},"o":{"a":0,"k":100}},
                        {"ty":"st","c":{"a":0,"k":[1.0,1.0,1.0,1.0]},"o":{"a":0,"k":100},"w":{"a":0,"k":5}}
                      ]
                    }
                  ]
                }
                """);
            RgbaImage lotImg = LottieRenderer.RenderFrameToImage(lottie, 18f, 320, 250);
            c.DrawImage(lotImg, new RectF(478f, 490f, 320f, 250f));

            // 6. TextOnPath, Southeast Asian Contextual Shaping & RecordedPicture
            DrawPanel(c, new RectF(852f, 434f, 404f, 342f), "06. CURVED TEXT & GSUB 5/6/8 CONTEXTUAL");
            var arc = new VectorPath();
            arc.AddArc(new RectF(905f, 488f, 300f, 170f), 195f, 150f, false);
            c.DrawTextOnPath("MORION CURVED TEXT", arc, new TextStyle("Segoe UI", 22f, Color.Rgb(120, 230, 255), Weight: 700));
            c.DrawText("Khmer: ក្រេ  |  Myanmar: ကြေး", new RectF(876f, 608f, 356f, 32f),
                new TextStyle("Leelawadee UI", 16f, Color.Rgb(255, 215, 130), Align: TextAlign.Center));

            using var rec = new PictureRecorder();
            using (FrameCanvas pCanvas = rec.BeginRecording(400f, 120f))
            {
                pCanvas.FillRoundRect(new RectF(880f, 650f, 348f, 96f), 10f, Color.Rgb(22, 34, 62));
                pCanvas.StrokeRoundRect(new RectF(880f, 650f, 348f, 96f), 10f, new Stroke(Color.Rgb(90, 175, 255), 1.5f));
                pCanvas.DrawText("RecordedPicture BVH Replay + Culling",
                    new RectF(894f, 684f, 320f, 28f),
                    new TextStyle("Segoe UI", 14f, Color.White, Align: TextAlign.Center));
            }
            c.DrawPicture(rec.EndRecording());
        }

        byte[] rgba = new byte[w * h * 4];
        surface.TryCopyRgba(rgba);
        byte[] png = ImageCodec.EncodePng(rgba, w, h);
        File.WriteAllBytes(outputPath, png);
        Console.WriteLine($"Generated: {outputPath}");
    }

    private static void RenderGpuAndCodecShowcase(string outDir)
    {
        // Hardware rendering surface (falls back gracefully to software on non-GPU hosts)
        using GraphicsSurface gpuSurface = GraphicsSurface.Create(800, 450, useHardware: true);
        using (FrameCanvas c = gpuSurface.BeginFrame())
        {
            c.Clear(Color.Rgb(14, 22, 40));
            c.FillLinearGradient(new RectF(20f, 20f, 760f, 410f), 18f, 35f,
                [new(0f, Color.Rgb(24, 58, 128)), new(1f, Color.Rgb(16, 26, 52))]);
            c.FillRoundRect(new RectF(60f, 90f, 680f, 270f), 18f, Color.Rgba(255, 255, 255, 22));
            c.StrokeRoundRect(new RectF(60f, 90f, 680f, 270f), 18f, new Stroke(Color.Rgb(110, 210, 255), 2.5f));
            c.DrawText($"Backend: {gpuSurface.BackendName}", new RectF(90f, 150f, 620f, 40f),
                new TextStyle("Segoe UI", 22f, Color.White, Weight: 700, Align: TextAlign.Center));
            c.DrawText("Hardware-Accelerated Direct2D/D3D11 + WIC Codecs (Toggleable)",
                new RectF(90f, 220f, 620f, 36f),
                new TextStyle("Segoe UI", 16f, Color.Rgb(185, 225, 255), Align: TextAlign.Center));
        }

        byte[] rgba = new byte[800 * 450 * 4];
        gpuSurface.TryCopyRgba(rgba);
        var gpuImg = new RgbaImage(800, 450, rgba, hasNonOpaqueAlpha: false);

        // Toggle demonstration: Hardware vs Software codec
        HardwareAcceleration.EnableHardwareCodecs = true;
        byte[] hwPng = ImageCodec.Encode(gpuImg, ImageFormat.Png, new CodecOptions(HardwareCodecMode.PreferHardware), out CodecExecutionInfo hwInfo);

        HardwareAcceleration.EnableHardwareCodecs = false;
        byte[] swPng = ImageCodec.Encode(gpuImg, ImageFormat.Png, new CodecOptions(HardwareCodecMode.Auto), out CodecExecutionInfo swInfo);
        HardwareAcceleration.EnableHardwareCodecs = true;

        string gpuPath = Path.Combine(outDir, "morion_gpu_showcase.png");
        File.WriteAllBytes(gpuPath, hwPng);

        byte[] lossyWebp = ImageCodec.EncodeWebP(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu_lossy.webp"), lossyWebp);
        byte[] wbmp = ImageCodec.EncodeWbmp(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu.wbmp"), wbmp);

        // Next-Gen spec-compliant pure-managed plugin codecs (AVIF, HEIF, JXL) round-trip
        byte[] avif = ImageCodec.EncodeAvif(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 90), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu.avif"), avif);
        bool avifDecOk = ImageCodec.TryDecode(avif, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _, out _, out _);

        byte[] heif = ImageCodec.EncodeHeif(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 90), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu.heic"), heif);
        bool heifDecOk = ImageCodec.TryDecode(heif, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _, out _, out _);

        byte[] jxl = ImageCodec.EncodeJxl(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu.jxl"), jxl);
        bool jxlDecOk = ImageCodec.TryDecode(jxl, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _, out _, out _);

        // JxlSpecEncoder encodes ISO/IEC 18181-1 lossless Modular at Q=100 and genuine XYB VarDCT at Q<100.
        byte[] jxlVarDctQ85 = ImageCodec.EncodeJxl(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu_vardct_q85.jxl"), jxlVarDctQ85);
        bool jxlVarDctQ85DecOk = ImageCodec.TryDecode(jxlVarDctQ85, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _, out _, out _);

        byte[] dng = ImageCodec.EncodeDng(gpuImg, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _);
        File.WriteAllBytes(Path.Combine(outDir, "morion_gpu.dng"), dng);
        bool dngDecOk = ImageCodec.TryDecode(dng, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _, out _, out _);

        RuntimeShader gpuSksl = RuntimeShader.CompileSksl("""
            uniform float2 u_res;
            half4 main(float2 coord) {
                float2 uv = coord / u_res;
                return half4(uv.x, 0.25, uv.y, 1.0);
            }
            """).SetUniform("u_res", 256f, 256f);
        HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();
        bool skslOk = GpuSkslExecutor.TryExecuteSksl(gpuSksl, 256, 256, out RgbaImage? skslImg, out string skslBackend, out bool skslUsedGpu, out _);
        if (skslOk && skslImg is not null)
        {
            File.WriteAllBytes(Path.Combine(outDir, "morion_hlsl_gpu.png"), ImageCodec.EncodePng(skslImg.Pixels, skslImg.Width, skslImg.Height));
        }

        Console.WriteLine($"Capabilities: Platform={caps.Platform}, Target={caps.PreferredSkslTarget}, SwFallback={caps.SoftwareFallbackReady}");
        Console.WriteLine($"Surface: {gpuSurface.BackendName}, UsedGpu={gpuSurface.LastStats.UsedGpu}, SkSL_Backend={skslBackend}(UsedGpu={skslUsedGpu})");
        Console.WriteLine($"HW Codec: UsedHardware={hwInfo.UsedHardware}, Backend={hwInfo.BackendName}, PNG={hwPng.Length}B, VP8WebP={lossyWebp.Length}B, WBMP={wbmp.Length}B");
        Console.WriteLine($"NextGen SW Roundtrip: AVIF={avif.Length}B(ok={avifDecOk}), HEIF={heif.Length}B(ok={heifDecOk}), JXL={jxl.Length}B(ok={jxlDecOk}), JXL_VarDCT_Q85={jxlVarDctQ85.Length}B(ok={jxlVarDctQ85DecOk}), DNG={dng.Length}B(ok={dngDecOk})");
        Console.WriteLine($"SW Codec: UsedHardware={swInfo.UsedHardware}, Backend={swInfo.BackendName}, Bytes={swPng.Length}");
        Console.WriteLine($"Generated: {gpuPath}");
    }

    private static void ExportDocuments(string outDir)
    {
        static void DrawSamplePage(IGraphicsDocument doc)
        {
            using FrameCanvas c = doc.BeginPage(600f, 400f);
            c.Clear(Color.White);
            using (canvasOpacityScope(c))
            {
                c.FillLinearGradient(new RectF(24f, 24f, 552f, 80f), 10f, 0f,
                    [new(0f, Color.Rgb(25, 95, 195)), new(1f, Color.Rgb(65, 175, 245))]);
            }
            c.DrawText("Morion.Graphics 向量與繁體中文匯出", new RectF(42f, 46f, 516f, 36f),
                new TextStyle("Microsoft JhengHei", 20f, Color.White, Weight: 700));
            c.FillRadialGradient(new RectF(24f, 130f, 260f, 220f), new PointF(0.5f, 0.5f), 0.5f, 12f,
                [new(0f, Color.Rgb(235, 245, 255)), new(1f, Color.Rgb(185, 215, 250))]);
            c.StrokeRoundRect(new RectF(24f, 130f, 260f, 220f), 12f, new Stroke(Color.Rgb(40, 120, 220), 2f));
            var star = SvgPathParser.ParsePath("M 430 155 L 455 215 L 520 220 L 470 262 L 485 325 L 430 290 L 375 325 L 390 262 L 340 220 L 405 215 Z");
            c.DrawPath(star, new Paint { Color = Color.Rgb(255, 165, 45), Antialias = true });
            static FrameCanvas.OpacityScope canvasOpacityScope(FrameCanvas fc) => fc.Opacity(0.95f);
        }

        string pdfPath = Path.Combine(outDir, "morion_document.pdf");
        using (FileStream fs = File.Create(pdfPath))
        using (var pdf = new PdfDocumentWriter(fs, new DocumentMetadata("Morion Vector Export", "Morion.Graphics"), leaveOpen: false))
            DrawSamplePage(pdf);

        string svgPath = Path.Combine(outDir, "morion_document.svg");
        using (FileStream fs = File.Create(svgPath))
        using (var svg = new SvgDocumentWriter(fs, new DocumentMetadata("Morion Vector Export"), leaveOpen: false))
            DrawSamplePage(svg);

        string xpsPath = Path.Combine(outDir, "morion_document.xps");
        using (FileStream fs = File.Create(xpsPath))
        using (var xps = new XpsDocumentWriter(fs, new DocumentMetadata("Morion Vector Export"), leaveOpen: false))
            DrawSamplePage(xps);

        Console.WriteLine($"Exported PDF/SVG/XPS documents to {outDir}");
    }

    private static void DrawPanel(FrameCanvas c, RectF bounds, string title)
    {
        c.FillRoundRect(bounds, 12f, Color.Rgba(20, 28, 48, 235));
        c.StrokeRoundRect(bounds, 12f, new Stroke(Color.Rgba(100, 165, 255, 90), 1.5f));
        c.DrawText(title, new RectF(bounds.X + 16f, bounds.Y + 12f, bounds.Width - 32f, 22f),
            new TextStyle("Segoe UI", 12f, Color.Rgb(150, 205, 255), Weight: 700));
    }
}

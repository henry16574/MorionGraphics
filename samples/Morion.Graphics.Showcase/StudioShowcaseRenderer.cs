using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Effects;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Showcase;

internal static class StudioShowcaseRenderer
{
    public static void RenderAll(string outputDirectory)
    {
        RgbaImage alpine = ShowcaseArtwork.CreateAlpineAuroraArtwork(260, 160);
        RgbaImage neonCity = ShowcaseArtwork.CreateNeonCityArtwork(280, 180);
        RenderStudioShowcase(alpine, Path.Combine(outputDirectory, "studio.png"));
        RenderEffectsGallery(neonCity, Path.Combine(outputDirectory, "effects_wall.png"));
    }

    private static void RenderStudioShowcase(RgbaImage artwork, string pngPath)
    {
        const int width = 1600;
        const int height = 960;

        long zeroGcBytes = ShowcaseArtwork.MeasureSteadyStateCommandBufferBytes();
        bool xxeSafe = ShowcaseArtwork.VerifyXxeProtection();
        List<ShowcaseArtwork.CodecRoundTripEntry> codecs = ShowcaseArtwork.RunCodecRoundTrips(artwork);

        // Precompute 6 real ImageEffectProcessor variants
        (string Title, RgbaImage Image)[] fxItems =
        [
            ("ROUNDED CARD", ImageEffectProcessor.Apply(artwork, ImageEffectOptions.FromPreset(ImageBlendPreset.RoundedCard))),
            ("DECKLED PAPER", ImageEffectProcessor.Apply(artwork, ImageEffectOptions.FromPreset(ImageBlendPreset.DeckledPaper))),
            ("TORN PAPER", ImageEffectProcessor.Apply(artwork, ImageEffectOptions.FromPreset(ImageBlendPreset.TornPaper))),
            ("CIRCLE + GLOW", ImageEffectProcessor.Apply(artwork, new ImageEffectOptions { ShapeMask = ImageShapeMask.Circle, GlowColorHex = "#38BDF8", GlowRadiusPt = 8.0, SoftEdgePx = 2.0 })),
            ("SEPIA VIGNETTE", ImageEffectProcessor.Apply(artwork, new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Sepia, FadeDirection = ImageEdgeFadeDirection.RadialVignette, FadeDepth = 0.45 })),
            ("WATERCOLOR", ImageEffectProcessor.Apply(artwork, ImageEffectOptions.FromPreset(ImageBlendPreset.WatercolorBleed)))
        ];

        QrCodeMatrix qr = QrCodeEncoder.Encode("https://morion.graphics/nativeaot", QrErrorCorrectionLevel.Quartile);
        string rtlShaped = BiDiShapingEngine.ShapeArabic("\u0633\u0644\u0627\u0645");
        bool rtlOk = rtlShaped.Length == 3;

        using var surface = GraphicsSurface.CreateSoftware(width, height);
        using (FrameCanvas c = surface.BeginFrame())
        {
            DrawStudioBackdrop(c, width, height);

            // Header glass bar
            c.FillGlass(new RectF(24f, 20f, width - 48f, 68f), 14f, GlassStyle.VistaDefault);
            c.DrawSvgPath(
                "M 16 2 L 30 16 L 16 30 L 2 16 Z",
                new RectF(42f, 36f, 36f, 36f), 32f, 32f, Color.Rgb(72, 224, 255), strokeWidth: 2.5f);
            c.DrawSvgPath(
                "M 16 8 L 24 16 L 16 24 L 8 16 Z",
                new RectF(42f, 36f, 36f, 36f), 32f, 32f, Color.Rgb(150, 245, 255));
            c.DrawText("MORION.GRAPHICS  //  純託管 .NET 10 NATIVEAOT 引擎",
                new RectF(92f, 28f, 860f, 28f), new TextStyle("Segoe UI", 20f, Color.White, Weight: 700));
            c.DrawText("Zero NuGet  |  AllowUnsafe=false  |  TrueType Anti-Aliased Text  |  Swappable CPU/GPU Backends",
                new RectF(92f, 58f, 860f, 20f), new TextStyle("Segoe UI", 12f, Color.Rgb(176, 216, 255)));

            // Live metric pills on header right
            DrawPill(c, 980f, 36f, 145f, 36f, $"ZERO-GC: {zeroGcBytes}B", Color.Rgb(16, 128, 92));
            DrawPill(c, 1137f, 36f, 138f, 36f, "6 CODECS + FX", Color.Rgb(28, 96, 178));
            DrawPill(c, 1287f, 36f, 140f, 36f, xxeSafe ? "SVG-XXE: SAFE" : "SVG: WARN", Color.Rgb(98, 72, 175));
            DrawPill(c, 1439f, 36f, 118f, 36f, $"QR V{qr.Version} EC:Q", Color.Rgb(168, 84, 34));

            // Row 1: Top-Left Card (SDF Vectors, Transforms & Telemetry Chart)
            RectF card1 = new(24f, 106f, 756f, 412f);
            DrawSectionCard(c, card1, "01. SDF VECTORS, MATRIX TRANSFORMS & TELEMETRY");

            // Sub-panel A: Rotated Starbursts + SVG + Vista Orb
            c.FillRoundRect(new RectF(44f, 160f, 320f, 336f), 10f, Color.Rgba(10, 18, 36, 195));
            DrawRotatedStarburst(c, 138f, 262f, 64f, Color.Rgb(56, 189, 248), Color.Rgba(255, 255, 255, 190));
            DrawVistaOrb(c, 272f, 262f, 44f);
            c.DrawSvgPath(
                "M 10 35 C 45 5, 85 65, 120 25 S 190 5, 240 32",
                new RectF(64f, 348f, 280f, 72f), 250f, 70f, Color.Rgb(110, 250, 210), strokeWidth: 3.5f);
            c.DrawText("ROTATED POLYGON + VISTA ORB + SVG PATH",
                new RectF(56f, 456f, 296f, 22f), new TextStyle("Segoe UI", 9.5f, Color.Rgb(176, 208, 244), Align: TextAlign.Center));

            // Sub-panel B: Glow Telemetry Chart
            DrawTelemetryChart(c, new RectF(382f, 160f, 378f, 336f));

            // Row 1: Top-Right Card (6 Live ImageEffectProcessor Gallery)
            RectF card2 = new(800f, 106f, 776f, 412f);
            DrawSectionCard(c, card2, "02. LIVE IMAGE EFFECT PROCESSOR (6 FILTERS ON ALPINE SCENE)");

            for (int i = 0; i < fxItems.Length; i++)
            {
                int col = i % 3;
                int row = i / 3;
                float cellX = 820f + (col * 250f);
                float cellY = 160f + (row * 172f);
                RectF cellRect = new(cellX, cellY, 236f, 158f);
                c.FillRoundRect(cellRect, 10f, Color.Rgba(14, 22, 42, 210));
                c.StrokeRoundRect(cellRect, 10f, new Stroke(Color.Rgba(125, 185, 255, 95), 1f));
                c.DrawImage(fxItems[i].Image, new RectF(cellX + 10f, cellY + 8f, 216f, 118f));
                c.DrawText(fxItems[i].Title, new RectF(cellX + 8f, cellY + 130f, 220f, 20f),
                    new TextStyle("Segoe UI", 10f, Color.Rgb(220, 236, 255), Align: TextAlign.Center));
            }

            // Row 2 Left: Frosted Glass Blur & BoxBorders Lab
            RectF card3 = new(24f, 536f, 540f, 400f);
            DrawSectionCard(c, card3, "03. FROSTED GLASS BLUR & BOX BORDERS");

            // Vivid stripe pattern underneath to prove real backdrop blur
            RectF stripeArea = new(44f, 592f, 500f, 178f);
            c.FillRoundRect(stripeArea, 10f, Color.Rgb(16, 24, 48));
            using (c.Clip(stripeArea))
            {
                Color[] stripes = [Color.Rgb(255, 72, 118), Color.Rgb(255, 178, 56), Color.Rgb(52, 218, 165), Color.Rgb(56, 172, 255), Color.Rgb(168, 96, 255)];
                for (int s = 0; s < 14; s++)
                {
                    c.FillRect(new RectF(44f + (s * 36f), 592f, 18f, 178f), stripes[s % stripes.Length]);
                }
            }

            GlassStyle emeraldGlass = new(Color.Rgba(16, 92, 82, 175), Color.Rgba(10, 56, 52, 205), Color.Rgba(130, 255, 225, 200), Color.Rgba(255, 255, 255, 80), BlurRadius: 16f, GlossIntensity: 0.7f);
            GlassStyle amberGlass = new(Color.Rgba(128, 72, 20, 175), Color.Rgba(82, 42, 12, 205), Color.Rgba(255, 215, 130, 200), Color.Rgba(255, 255, 255, 80), BlurRadius: 16f, GlossIntensity: 0.65f);
            DrawGlassSwatch(c, new RectF(58f, 616f, 108f, 130f), GlassStyle.VistaDefault, "VISTA BLUR");
            DrawGlassSwatch(c, new RectF(180f, 616f, 108f, 130f), GlassStyle.FluentAcrylic, "ACRYLIC");
            DrawGlassSwatch(c, new RectF(302f, 616f, 108f, 130f), emeraldGlass, "EMERALD");
            DrawGlassSwatch(c, new RectF(424f, 616f, 108f, 130f), amberGlass, "AMBER");

            // 4 BoxBorderStyle showcases
            (string Name, BoxBorderStyle Style, Color Clr)[] borderSamples =
            [
                ("SINGLE", BoxBorderStyle.Single, Color.Rgb(90, 200, 255)),
                ("DASHED", BoxBorderStyle.Dashed, Color.Rgb(120, 245, 180)),
                ("DOTTED", BoxBorderStyle.Dotted, Color.Rgb(255, 205, 95)),
                ("DOUBLE", BoxBorderStyle.Double, Color.Rgb(255, 120, 165))
            ];
            for (int b = 0; b < borderSamples.Length; b++)
            {
                RectF br = new(44f + (b * 128f), 792f, 114f, 120f);
                c.FillRoundRect(br, 6f, Color.Rgba(18, 28, 52, 220));
                c.DrawBoxBorders(br.Inflate(-8f, -8f), BoxBorders.Uniform(borderSamples[b].Style, 3f, borderSamples[b].Clr));
                c.DrawText(borderSamples[b].Name, new RectF(br.X, br.Y + 48f, br.Width, 24f),
                    new TextStyle("Segoe UI", 10f, Color.White, Align: TextAlign.Center));
            }

            // Row 2 Center: 6 Pure-Managed Codecs & Resizer
            RectF card4 = new(584f, 536f, 560f, 400f);
            DrawSectionCard(c, card4, "04. PURE-MANAGED CODECS (PNG / JPEG / BMP / GIF / WEBP)");

            for (int i = 0; i < codecs.Count; i++)
            {
                int col = i % 3;
                int row = i / 3;
                float cx = 604f + (col * 176f);
                float cy = 592f + (row * 166f);
                RectF box = new(cx, cy, 164f, 152f);
                c.FillRoundRect(box, 8f, Color.Rgba(14, 22, 42, 220));
                c.StrokeRoundRect(box, 8f, new Stroke(Color.Rgba(110, 165, 235, 90), 1f));
                c.DrawImage(codecs[i].Image, new RectF(cx + 10f, cy + 10f, 144f, 108f));
                c.DrawText(codecs[i].Label, new RectF(cx + 6f, cy + 124f, 152f, 20f),
                    new TextStyle("Segoe UI", 9.5f, Color.Rgb(205, 235, 255), Align: TextAlign.Center));
            }

            // Row 2 Right: QR Code + Typography & Shaping Diagnostics
            RectF card5 = new(1164f, 536f, 412f, 400f);
            DrawSectionCard(c, card5, "05. VECTOR QR & BIDI / OPENTYPE");

            RectF qrShell = new(1245f, 594f, 250f, 250f);
            c.FillRoundRect(qrShell, 14f, Color.Rgb(246, 250, 255), new Shadow(0f, 8f, 16f, Color.Rgba(0, 0, 0, 140)));
            c.DrawQrCode(qr, new RectF(1261f, 610f, 218f, 218f), Color.Rgb(12, 22, 46), Color.Rgb(246, 250, 255), 2);
            c.StrokeRoundRect(qrShell.Inflate(4f, 4f), 16f, new Stroke(Color.Rgb(64, 215, 255), 2f));

            c.DrawText($"ARABIC LAM-ALEF: {(rtlOk ? "OK" : "ERR")}  |  TNUM/SMCP/MARK",
                new RectF(1184f, 862f, 372f, 20f), new TextStyle("Segoe UI", 9.5f, Color.Rgb(180, 224, 255), Align: TextAlign.Center));
            c.DrawText("HTTPS://MORION.GRAPHICS/NATIVEAOT",
                new RectF(1184f, 892f, 372f, 20f), new TextStyle("Segoe UI", 9.5f, Color.Rgb(120, 245, 210), Align: TextAlign.Center));
        }

        surface.SavePng(pngPath);
    }

    private static void RenderEffectsGallery(RgbaImage neonCity, string pngPath)
    {
        const int width = 1600;
        const int height = 900;

        (string Label, RgbaImage Image)[] wall =
        [
            ("01. ORIGINAL ARTWORK", neonCity),
            ("02. SOFT FRAME", ImageEffectProcessor.Apply(neonCity, ImageEffectOptions.FromPreset(ImageBlendPreset.SoftFrame))),
            ("03. ROUNDED CARD + SHADOW", ImageEffectProcessor.Apply(neonCity, ImageEffectOptions.FromPreset(ImageBlendPreset.RoundedCard))),
            ("04. CIRCLE + CYAN GLOW", ImageEffectProcessor.Apply(neonCity, new ImageEffectOptions { ShapeMask = ImageShapeMask.Circle, GlowColorHex = "#38BDF8", GlowRadiusPt = 10.0 })),
            ("05. DECKLED PAPER", ImageEffectProcessor.Apply(neonCity, ImageEffectOptions.FromPreset(ImageBlendPreset.DeckledPaper))),
            ("06. TORN PAPER", ImageEffectProcessor.Apply(neonCity, ImageEffectOptions.FromPreset(ImageBlendPreset.TornPaper))),
            ("07. WATERCOLOR BLEED", ImageEffectProcessor.Apply(neonCity, ImageEffectOptions.FromPreset(ImageBlendPreset.WatercolorBleed))),
            ("08. DREAMY SOFT FOCUS", ImageEffectProcessor.Apply(neonCity, ImageEffectOptions.FromPreset(ImageBlendPreset.DreamySoft))),
            ("09. REC.709 GRAYSCALE", ImageEffectProcessor.Apply(neonCity, new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Grayscale })),
            ("10. SEPIA + FADE BOTTOM", ImageEffectProcessor.Apply(neonCity, new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Sepia, FadeDirection = ImageEdgeFadeDirection.Bottom, FadeDepth = 0.55 })),
            ("11. COOL + LINEAR GRADIENT", ImageEffectProcessor.Apply(neonCity, new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Cool, GradientOverlayStyle = ImageGradientOverlayStyle.Linear, GradientStartColorHex = "#38BDF8", GradientEndColorHex = "#A855F7", GradientOpacity = 0.45 })),
            ("12. WARM + RADIAL GLOW", ImageEffectProcessor.Apply(neonCity, new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Warm, GradientOverlayStyle = ImageGradientOverlayStyle.Radial, GradientStartColorHex = "#FDE047", GradientEndColorHex = "#E11D48", GradientOpacity = 0.42 }))
        ];

        using var surface = GraphicsSurface.CreateSoftware(width, height);
        using (FrameCanvas c = surface.BeginFrame())
        {
            DrawStudioBackdrop(c, width, height);
            c.FillGlass(new RectF(24f, 18f, width - 48f, 60f), 12f, GlassStyle.FluentAcrylic);
            c.DrawText("IMAGE EFFECT PROCESSOR WALL  //  12 PURE-MANAGED FILTERS & MASKS",
                new RectF(44f, 34f, 1180f, 28f), new TextStyle("Segoe UI", 15f, Color.White));
            DrawPill(c, 1340f, 30f, 214f, 36f, "280X180 BASE + RGBA", Color.Rgb(58, 72, 168));

            for (int i = 0; i < wall.Length; i++)
            {
                int col = i % 4;
                int row = i / 4;
                float x = 24f + (col * 392f);
                float y = 94f + (row * 262f);
                RectF card = new(x, y, 376f, 246f);
                c.FillGlass(card, 12f, GlassStyle.FluentAcrylic);
                c.DrawImage(wall[i].Image, new RectF(x + 28f, y + 14f, 320f, 192f));
                c.DrawText(wall[i].Label, new RectF(x + 12f, y + 214f, 352f, 20f),
                    new TextStyle("Segoe UI", 10f, Color.Rgb(220, 238, 255), Align: TextAlign.Center));
            }
        }

        surface.SavePng(pngPath);
    }

    internal static void DrawStudioBackdrop(FrameCanvas c, int width, int height)
    {
        c.FillLinearGradient(
            new RectF(0f, 0f, width, height),
            125f,
            0f,
            new GradientStop(0f, Color.Rgb(6, 12, 26)),
            new GradientStop(0.5f, Color.Rgb(12, 24, 52)),
            new GradientStop(1f, Color.Rgb(8, 14, 34)));

        c.FillRadialGradient(new RectF(-80f, -60f, 760f, 620f), new PointF(0.4f, 0.4f), 0.8f, 0f,
            new GradientStop(0f, Color.Rgba(45, 170, 255, 85)),
            new GradientStop(1f, Color.Rgba(45, 170, 255, 0)));

        c.FillRadialGradient(new RectF(width - 680f, 60f, 760f, 640f), new PointF(0.55f, 0.45f), 0.8f, 0f,
            new GradientStop(0f, Color.Rgba(165, 85, 255, 72)),
            new GradientStop(1f, Color.Rgba(165, 85, 255, 0)));

        c.FillRadialGradient(new RectF(width * 0.25f, height - 460f, 880f, 540f), new PointF(0.5f, 0.6f), 0.75f, 0f,
            new GradientStop(0f, Color.Rgba(30, 215, 185, 58)),
            new GradientStop(1f, Color.Rgba(30, 215, 185, 0)));

        Color grid = Color.Rgba(120, 170, 245, 16);
        for (float x = 0f; x < width; x += 64f) c.DrawLine(new PointF(x, 0f), new PointF(x, height), new Stroke(grid, 1f));
        for (float y = 0f; y < height; y += 64f) c.DrawLine(new PointF(0f, y), new PointF(width, y), new Stroke(grid, 1f));
    }

    internal static void DrawSectionCard(FrameCanvas c, RectF bounds, string title)
    {
        c.FillGlass(bounds, 14f, GlassStyle.FluentAcrylic);
        c.FillRoundRect(new RectF(bounds.X + 12f, bounds.Y + 10f, bounds.Width - 24f, 34f), 8f, Color.Rgba(24, 44, 82, 190));
        c.DrawText(title, new RectF(bounds.X + 24f, bounds.Y + 17f, bounds.Width - 48f, 20f),
            new TextStyle("Segoe UI", 11.5f, Color.Rgb(196, 232, 255)));
    }

    internal static void DrawPill(FrameCanvas c, float x, float y, float w, float h, string text, Color fill)
    {
        RectF r = new(x, y, w, h);
        c.FillRoundRect(r, h * 0.5f, fill, new Shadow(0f, 3f, 6f, Color.Rgba(0, 0, 0, 110)));
        c.StrokeRoundRect(r, h * 0.5f, new Stroke(Color.Rgba(255, 255, 255, 115), 1f));
        c.DrawText(text, r, new TextStyle("Segoe UI", 9.5f, Color.White, Align: TextAlign.Center));
    }

    private static void DrawGlassSwatch(FrameCanvas c, RectF r, GlassStyle style, string label)
    {
        c.FillGlass(r, 12f, style);
        c.DrawText(label, new RectF(r.X + 4f, r.Bottom - 30f, r.Width - 8f, 18f),
            new TextStyle("Segoe UI", 9f, Color.White, Align: TextAlign.Center));
    }

    private static void DrawRotatedStarburst(FrameCanvas c, float cx, float cy, float outerR, Color fill, Color strokeClr)
    {
        const int spikes = 8;
        PointF[] pts = new PointF[spikes * 2];
        for (int i = 0; i < pts.Length; i++)
        {
            float angle = i * MathF.PI / spikes;
            float r = (i & 1) == 0 ? outerR : outerR * 0.44f;
            pts[i] = new PointF(MathF.Cos(angle) * r, MathF.Sin(angle) * r);
        }

        using (c.Transform(Transform2D.CreateTranslation(cx, cy)))
        {
            using (c.RotateDegrees(18f))
            {
                c.FillPolygon(fill.ScaleAlpha(0.78f), pts);
                for (int i = 0; i < pts.Length; i++)
                {
                    c.DrawLine(pts[i], pts[(i + 1) % pts.Length], new Stroke(strokeClr, 1.5f));
                }
            }
        }
    }

    private static void DrawVistaOrb(FrameCanvas c, float cx, float cy, float r)
    {
        RectF box = new(cx - r, cy - r, r * 2f, r * 2f);
        c.FillRadialGradient(box, new PointF(0.38f, 0.34f), 0.72f, r,
            new GradientStop(0f, Color.Rgb(165, 238, 255)),
            new GradientStop(0.5f, Color.Rgb(36, 138, 232)),
            new GradientStop(1f, Color.Rgb(14, 48, 108)));
        c.FillEllipse(new RectF(cx - (r * 0.56f), cy - (r * 0.74f), r * 1.12f, r * 0.56f), Color.Rgba(255, 255, 255, 135));
        c.StrokeEllipse(box, new Stroke(Color.Rgba(210, 240, 255, 225), 2f));
    }

    private static void DrawTelemetryChart(FrameCanvas c, RectF area)
    {
        c.FillRoundRect(area, 10f, Color.Rgba(10, 18, 36, 205));
        c.DrawText("FRAME TELEMETRY (ZERO-GC)", new RectF(area.X + 16f, area.Y + 12f, area.Width - 32f, 20f),
            new TextStyle("Segoe UI", 10.5f, Color.Rgb(160, 225, 255)));

        float gx0 = area.X + 24f, gy0 = area.Y + 46f, gw = area.Width - 48f, gh = area.Height - 92f;
        Stroke gridStroke = new(Color.Rgba(120, 175, 240, 65), 1f, IsDashed: true, DashLength: 5f, GapLength: 5f);
        for (int g = 0; g <= 4; g++)
        {
            float y = gy0 + ((gh * g) / 4f);
            c.DrawLine(new PointF(gx0, y), new PointF(gx0 + gw, y), gridStroke);
        }

        ReadOnlySpan<float> seriesA = [0.22f, 0.38f, 0.31f, 0.58f, 0.52f, 0.78f, 0.70f, 0.88f, 0.84f, 0.94f];
        ReadOnlySpan<float> seriesB = [0.15f, 0.24f, 0.42f, 0.36f, 0.48f, 0.44f, 0.62f, 0.59f, 0.71f, 0.66f];

        PointF[] lineA = new PointF[seriesA.Length];
        PointF[] lineB = new PointF[seriesB.Length];
        PointF[] polyA = new PointF[seriesA.Length + 2];
        for (int i = 0; i < seriesA.Length; i++)
        {
            float px = gx0 + ((gw * i) / (seriesA.Length - 1));
            lineA[i] = new PointF(px, gy0 + ((1f - seriesA[i]) * gh));
            lineB[i] = new PointF(px, gy0 + ((1f - seriesB[i]) * gh));
            polyA[i] = lineA[i];
        }
        polyA[seriesA.Length] = new PointF(gx0 + gw, gy0 + gh);
        polyA[seriesA.Length + 1] = new PointF(gx0, gy0 + gh);

        c.FillPolygon(Color.Rgba(56, 189, 248, 52), polyA);
        c.DrawPolyline(new Stroke(Color.Rgb(250, 175, 70), 2.5f), lineB);
        c.DrawPolyline(new Stroke(Color.Rgb(64, 224, 255), 3f), lineA);

        for (int i = 0; i < lineA.Length; i++)
        {
            c.FillEllipse(new RectF(lineA[i].X - 4.5f, lineA[i].Y - 4.5f, 9f, 9f), Color.Rgb(235, 250, 255));
            c.StrokeEllipse(new RectF(lineA[i].X - 4.5f, lineA[i].Y - 4.5f, 9f, 9f), new Stroke(Color.Rgb(30, 175, 245), 1.5f));
        }

        c.DrawText("CYAN: THROUGHPUT  |  AMBER: CACHE HIT", new RectF(area.X + 16f, area.Bottom - 32f, area.Width - 32f, 20f),
            new TextStyle("Segoe UI", 9.5f, Color.Rgb(180, 210, 245), Align: TextAlign.Center));
    }
}

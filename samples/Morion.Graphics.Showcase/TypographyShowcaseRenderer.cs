using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Showcase;

internal static class TypographyShowcaseRenderer
{
    public static void Render(string pngPath)
    {
        const int width = 1600;
        const int height = 960;

        using var surface = GraphicsSurface.CreateSoftware(width, height);
        using (FrameCanvas c = surface.BeginFrame())
        {
            StudioShowcaseRenderer.DrawStudioBackdrop(c, width, height);

            // Header bar
            c.FillGlass(new RectF(24f, 18f, width - 48f, 68f), 14f, GlassStyle.VistaDefault);
            c.DrawText(
                "Morion.Graphics Typography  //  純託管 TrueType 向量字體引擎",
                new RectF(44f, 26f, 1100f, 30f),
                new TextStyle("Segoe UI", 22f, Color.White, Weight: 700, ShadowColor: Color.Rgba(0, 140, 255, 160), ShadowOffsetY: 2f));
            c.DrawText(
                "Anti-Aliased 8x Scanline Rasterizer  |  Auto Font Fallback  |  WordWrap & Ellipsis  |  Shadow & Outline",
                new RectF(44f, 56f, 1100f, 20f),
                new TextStyle("Segoe UI", 12.5f, Color.Rgb(180, 224, 255)));

            StudioShowcaseRenderer.DrawPill(c, 1210f, 34f, 168f, 36f, "8x Sub-Scanline AA", Color.Rgb(24, 118, 178));
            StudioShowcaseRenderer.DrawPill(c, 1390f, 34f, 164f, 36f, "繁中/EN/JP/RTL", Color.Rgb(18, 132, 96));

            // Card 1 (Top-Left): Hero Display Type Ramp
            RectF card1 = new(24f, 102f, 764f, 408f);
            StudioShowcaseRenderer.DrawSectionCard(c, card1, "01. Display & UI Type Scale Ramp (中英混排 TrueType 反鋸齒階調)");
            DrawTypeRampRow(c, 48f, 158f, "44px Hero", "AeroUI 向量文字渲染 2.0", 44f, 700, Color.White);
            DrawTypeRampRow(c, 48f, 226f, "30px Title", "純託管 TrueType 曲線平滑化", 30f, 600, Color.Rgb(165, 228, 255));
            DrawTypeRampRow(c, 48f, 280f, "20px Sub", "Crisp typography without native GDI/FreeType", 20f, 400, Color.Rgb(220, 236, 252));
            DrawTypeRampRow(c, 48f, 326f, "15px Body", "支援 Windows / macOS / Linux 系統字型自動回退與自訂載入", 15f, 400, Color.Rgb(198, 218, 244));
            DrawTypeRampRow(c, 48f, 366f, "12px Caption", "Kernel-free glyph cache, kerning pairs, GSUB/GPOS & BiDi RTL", 12f, 400, Color.Rgb(150, 190, 228));

            c.FillRoundRect(new RectF(48f, 412f, 716f, 78f), 10f, Color.Rgba(12, 22, 44, 210));
            c.StrokeRoundRect(new RectF(48f, 412f, 716f, 78f), 10f, new Stroke(Color.Rgba(90, 185, 255, 110), 1f));
            c.DrawText("Multi-Script Same-Line Fallback  (同列自動多語字型回退)",
                new RectF(64f, 420f, 680f, 20f), new TextStyle("Segoe UI", 12.5f, Color.Rgb(135, 215, 255), Weight: 600));
            c.DrawText("English + 繁體中文 + 日本語テスト + Arrows →★✓•— + مرحبا",
                new RectF(64f, 446f, 684f, 34f), new TextStyle("Segoe UI", 19f, Color.Rgb(240, 248, 255), Weight: 400));

            // Card 2 (Top-Right): Font Families, Weights & Effects
            RectF card2 = new(812f, 102f, 764f, 408f);
            StudioShowcaseRenderer.DrawSectionCard(c, card2, "02. Families, Weights, Outline Stroke, Shadow Halo & Decorations");

            DrawWeightSample(c, 836f, 162f, "Segoe UI Light (300)", "Fluent & Aero Typography Clarity", "Segoe UI", 300, false, Color.Rgb(205, 225, 248));
            DrawWeightSample(c, 836f, 206f, "Segoe UI Bold (700)", "Sharp Geometry & Balanced Counter Holes", "Segoe UI", 700, false, Color.White);
            DrawWeightSample(c, 836f, 250f, "Segoe UI Italic", "Italicized Vector Slant & Kerning AV Wa", "Segoe UI", 400, true, Color.Rgb(165, 225, 255));
            DrawWeightSample(c, 836f, 294f, "微軟正黑體 (Regular/Bold)", "高解析繁體中文向量字型：字體清晰銳利", "Microsoft JhengHei", 700, false, Color.Rgb(255, 232, 175));
            DrawWeightSample(c, 836f, 338f, "Consolas Monospace", "public readonly record struct GlyphEdge(float X0);", "Consolas", 400, false, Color.Rgb(120, 245, 205));

            // Bottom strip in Card 2: Decorations & Outline/Shadow
            c.FillRoundRect(new RectF(832f, 388f, 226f, 102f), 10f, Color.Rgba(12, 22, 46, 220));
            c.DrawText("OUTLINE + GLOW", new RectF(842f, 400f, 206f, 36f),
                new TextStyle("Segoe UI", 21f, Color.White, Weight: 700, Align: TextAlign.Center,
                    OutlineColor: Color.Rgb(20, 130, 255), OutlineWidth: 2f,
                    ShadowColor: Color.Rgba(56, 210, 255, 210), ShadowOffsetY: 3f));
            c.DrawText("Stroke Outline + Shadow", new RectF(842f, 448f, 206f, 24f),
                new TextStyle("Segoe UI", 12f, Color.Rgb(170, 205, 240), Align: TextAlign.Center));

            c.FillRoundRect(new RectF(1072f, 388f, 236f, 102f), 10f, Color.Rgba(12, 22, 46, 220));
            c.DrawText("Underline 底線", new RectF(1082f, 400f, 216f, 32f),
                new TextStyle("Segoe UI", 18f, Color.Rgb(125, 245, 210), Weight: 600, Underline: true, Align: TextAlign.Center));
            c.DrawText("Strikethrough 刪除線", new RectF(1082f, 442f, 216f, 32f),
                new TextStyle("Segoe UI", 17f, Color.Rgb(255, 165, 180), Weight: 600, Strikethrough: true, Align: TextAlign.Center));

            c.FillRoundRect(new RectF(1322f, 388f, 232f, 102f), 10f, Color.Rgba(12, 22, 46, 220));
            c.DrawText("TRACKING +4px", new RectF(1332f, 404f, 212f, 34f),
                new TextStyle("Segoe UI", 16f, Color.Rgb(255, 216, 125), Weight: 700, Align: TextAlign.Center, LetterSpacing: 4f));
            c.DrawText("Expanded Letter Spacing", new RectF(1332f, 448f, 212f, 24f),
                new TextStyle("Segoe UI", 12f, Color.Rgb(175, 210, 245), Align: TextAlign.Center));

            // Row 2: 3 WordWrap & Alignment Cards + 1 Ellipsis Card
            RectF wrapLeft = new(24f, 528f, 500f, 408f);
            StudioShowcaseRenderer.DrawSectionCard(c, wrapLeft, "03. WordWrap (Left) + 中英自動折行與段落排版");
            c.FillRoundRect(new RectF(44f, 586f, 460f, 326f), 10f, Color.Rgba(10, 18, 38, 215));
            c.DrawBoxBorders(new RectF(44f, 586f, 460f, 326f), BoxBorders.Uniform(BoxBorderStyle.Single, 1.5f, Color.Rgba(80, 175, 255, 110)));
            c.DrawText(
                "Morion.Graphics uses pure-managed TrueType glyf contour decoding and 8x vertical sub-scanline non-zero-winding anti-aliasing.\n\n支援繁體中文與英文自動斷行、字體權重與回退鏈查找，在完全無 Native 依賴且不開啟 unsafe 的條件下提供清晰的 UI 文字排版效果。",
                new RectF(64f, 606f, 420f, 286f),
                new TextStyle("Segoe UI", 16.5f, Color.Rgb(226, 238, 255), Align: TextAlign.Left, WordWrap: true, LineHeight: 1.42f));

            RectF wrapCenter = new(548f, 528f, 504f, 408f);
            StudioShowcaseRenderer.DrawSectionCard(c, wrapCenter, "04. WordWrap (Center & Right) 對齊展示");
            c.FillRoundRect(new RectF(568f, 586f, 464f, 152f), 10f, Color.Rgba(10, 18, 38, 215));
            c.DrawBoxBorders(new RectF(568f, 586f, 464f, 152f), BoxBorders.Uniform(BoxBorderStyle.Dashed, 1.5f, Color.Rgba(100, 235, 195, 140)));
            c.DrawText(
                "Center Aligned Heading\n置中對齊多行標題與說明段落，每一行文字會依據實際向量寬度動態置中。",
                new RectF(586f, 602f, 428f, 120f),
                new TextStyle("Segoe UI", 16f, Color.Rgb(185, 245, 225), Weight: 600, Align: TextAlign.Center, WordWrap: true, LineHeight: 1.45f));

            c.FillRoundRect(new RectF(568f, 756f, 464f, 156f), 10f, Color.Rgba(10, 18, 38, 215));
            c.DrawBoxBorders(new RectF(568f, 756f, 464f, 156f), BoxBorders.Uniform(BoxBorderStyle.Dotted, 2f, Color.Rgba(255, 200, 95, 150)));
            c.DrawText(
                "Right Aligned Telemetry\n靠右對齊摘要：Zero-GC CommandBuffer\n每幀重用記憶體、穩態零配置 0 Bytes",
                new RectF(586f, 774f, 428f, 120f),
                new TextStyle("Segoe UI", 16f, Color.Rgb(255, 230, 175), Align: TextAlign.Right, WordWrap: true, LineHeight: 1.45f));

            RectF wrapRight = new(1076f, 528f, 500f, 408f);
            StudioShowcaseRenderer.DrawSectionCard(c, wrapRight, "05. Ellipsis 省略號裁切 & Vista Title Halo");
            c.FillGlass(new RectF(1096f, 586f, 460f, 84f), 12f, GlassStyle.VistaDefault);
            c.DrawText(
                "Vista Aero 標題光暈 Title Halo 清晰顯示於玻璃框之上",
                new RectF(1112f, 604f, 428f, 46f),
                new TextStyle("Segoe UI", 17.5f, Color.Rgb(245, 250, 255), Weight: 600, Align: TextAlign.Center,
                    ShadowColor: Color.Rgba(255, 255, 255, 165), ShadowOffsetX: 0f, ShadowOffsetY: 1f));

            c.FillRoundRect(new RectF(1096f, 688f, 460f, 224f), 10f, Color.Rgba(10, 18, 38, 215));
            c.DrawText("Single-Line Ellipsis Truncation:", new RectF(1114f, 704f, 424f, 24f),
                new TextStyle("Segoe UI", 13f, Color.Rgb(145, 210, 255), Weight: 600));
            c.FillRoundRect(new RectF(1114f, 738f, 260f, 36f), 6f, Color.Rgba(30, 48, 86, 220));
            c.DrawText("這是一段故意超過寬度限制的繁體中文與英文混合長字串",
                new RectF(1124f, 742f, 240f, 28f),
                new TextStyle("Segoe UI", 15f, Color.White, Ellipsis: true));
            c.DrawText("Width: 240px", new RectF(1386f, 744f, 150f, 24f),
                new TextStyle("Segoe UI", 13f, Color.Rgb(165, 200, 240)));

            c.FillRoundRect(new RectF(1114f, 790f, 424f, 36f), 6f, Color.Rgba(30, 48, 86, 220));
            c.DrawText("Pure-managed OpenType GSUB (tnum/smcp/onum/zero) & GPOS mark anchoring support",
                new RectF(1124f, 794f, 404f, 28f),
                new TextStyle("Segoe UI", 15f, Color.Rgb(180, 245, 215), Ellipsis: true));

            c.DrawText("Kerning Pairs: AVATAR  Wave  To  Typography",
                new RectF(1114f, 846f, 424f, 36f),
                new TextStyle("Segoe UI", 16f, Color.Rgb(255, 215, 145), Weight: 600, Ellipsis: true));
        }

        surface.SavePng(pngPath);
    }

    private static void DrawTypeRampRow(FrameCanvas c, float x, float y, string tag, string sample, float size, int weight, Color color)
    {
        c.DrawText(tag, new RectF(x, y + (size * 0.2f), 116f, 24f),
            new TextStyle("Consolas", 12f, Color.Rgb(110, 195, 255), Weight: 700));
        c.DrawText(sample, new RectF(x + 124f, y, 592f, MathF.Max(size * 1.25f, 24f)),
            new TextStyle("Segoe UI", size, color, Weight: weight, Ellipsis: true));
    }

    private static void DrawWeightSample(
        FrameCanvas c, float x, float y, string label, string sample, string family, int weight, bool italic, Color color)
    {
        c.DrawText(label, new RectF(x, y + 4f, 210f, 26f),
            new TextStyle("Segoe UI", 13f, Color.Rgb(145, 192, 238), Weight: 600));
        c.DrawText(sample, new RectF(x + 216f, y, 504f, 34f),
            new TextStyle(family, 18f, color, Weight: weight, Italic: italic, Ellipsis: true));
    }
}

(() => {
  "use strict";

  const I18N = {
    en: {
      pageTitle: "Tutorials & SkiaSharp Migration — Morion Graphics v1.1.1",
      "nav.overview": "Overview",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiDocs": "API Docs",
      "nav.searchPlaceholder": "Search SKCanvas, SKPaint...",
      "hero.eyebrow": "CODE-FIRST TUTORIALS · SKIASHARP MIGRATION GUIDE",
      "hero.title": "Tutorials & SkiaSharp Migration Guide",
      "hero.subtitle": "Concise, verified C# examples across all 15 Morion Graphics v1.1.1 packages, plus a searchable SkiaSharp API map and side-by-side migration recipes.",
      "jump.quickstart": "Quick-Start Tutorials (6)",
      "jump.mapping": "SkiaSharp API Map",
      "jump.recipes": "Before / After Recipes (6)",
      "jump.checklist": "Checklist & Key Differences",
      "qs.title": "A. Quick-Start Tutorials",
      "qs.subtitle": "Six concise, code-first lessons verified against Morion Graphics v1.1.1 public APIs.",
      "map.title": "B1. SkiaSharp → Morion Graphics API Mapping",
      "map.subtitle": "Search any SkiaSharp type or filter by category to find the exact Morion Graphics equivalent.",
      "map.searchPlaceholder": "Filter SKCanvas, SKPaint, SKPath...",
      "map.colCategory": "Category",
      "map.colSkia": "SkiaSharp API",
      "map.colMorion": "Morion Graphics Equivalent",
      "map.colPkg": "Package",
      "map.colNote": "Migration Note",
      "map.empty": "No matching SkiaSharp APIs found.",
      "recipes.title": "B2. Side-by-Side Migration Recipes",
      "recipes.subtitle": "Compare real SkiaSharp code against idiomatic Morion Graphics C# equivalents.",
      "recipes.beforeLabel": "BEFORE · SkiaSharp",
      "recipes.afterLabel": "AFTER · Morion Graphics",
      "check.title": "B3. Migration Checklist & Key Differences",
      "check.subtitle": "Five concise architectural differences to check when migrating from SkiaSharp.",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "common.copyCode": "Copy C#",
      "pkgTbl.pkg": "Package",
      "pkgTbl.size": "DLL Size",
      "pkgTbl.role": "Concise Role",
      "pkgTbl.bootstrap": "Bootstrap / Entry",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.overview": "Overview",
      "footer.benchmarks": "Benchmarks",
      "footer.api": "API Reference",
      "footer.readmeEn": "README (English)",
      "footer.readmeZh": "README (繁體中文)"
    },
    "zh-TW": {
      pageTitle: "教學與 SkiaSharp 遷移指南 — Morion Graphics v1.1.1",
      "nav.overview": "總覽首頁",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiDocs": "API 文件",
      "nav.searchPlaceholder": "搜尋 SKCanvas、SKPaint...",
      "hero.eyebrow": "程式碼優先教學 · SKIASHARP 遷移指南",
      "hero.title": "開發教學與 SkiaSharp 遷移指南",
      "hero.subtitle": "涵蓋全部 15 個 Morion Graphics v1.1.1 套件的精簡實戰範例，以及可即時搜尋的 SkiaSharp API 對照表與前後對比範例。",
      "jump.quickstart": "快速入門教學（6 篇）",
      "jump.mapping": "SkiaSharp API 對照表",
      "jump.recipes": "前後遷移範例（6 組）",
      "jump.checklist": "遷移檢查表與核心差異",
      "qs.title": "A. 快速入門教學",
      "qs.subtitle": "六個精簡、程式碼優先的實作單元，皆對應 Morion Graphics v1.1.1 真實公開 API。",
      "map.title": "B1. SkiaSharp → Morion Graphics API 對照表",
      "map.subtitle": "依分類篩選或直接搜尋 SkiaSharp 型別名稱，立即查得 Morion Graphics 對應項目。",
      "map.searchPlaceholder": "篩選 SKCanvas、SKPaint、SKPath...",
      "map.colCategory": "分類",
      "map.colSkia": "SkiaSharp API",
      "map.colMorion": "Morion Graphics 對應項目",
      "map.colPkg": "所屬套件",
      "map.colNote": "遷移簡註",
      "map.empty": "找不到符合條件的 SkiaSharp API 項目。",
      "recipes.title": "B2. Before / After 遷移實戰對比",
      "recipes.subtitle": "左右對照 SkiaSharp 與 Morion Graphics 慣用寫法，支援一鍵複製。",
      "recipes.beforeLabel": "遷移前 · SkiaSharp",
      "recipes.afterLabel": "遷移後 · Morion Graphics",
      "check.title": "B3. 遷移檢查表與關鍵差異",
      "check.subtitle": "從 SkiaSharp 轉換時必須確認的五項架構差異。",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "common.copyCode": "複製 C# 碼",
      "pkgTbl.pkg": "NuGet 套件",
      "pkgTbl.size": "DLL 大小",
      "pkgTbl.role": "簡述職責",
      "pkgTbl.bootstrap": "註冊／入口",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.overview": "總覽首頁",
      "footer.benchmarks": "效能基準",
      "footer.api": "API 參考文件",
      "footer.readmeEn": "README（英文版）",
      "footer.readmeZh": "README（繁體中文）"
    }
  };

  const PACKAGE_MATRIX = [
    { pkg: "Morion.Graphics", size: "2.20 MB", en: "Core 2D engine, Layers, SkSL VM, classic codecs, OpenType, SVG DOM, UI host abstractions, MorionPixelLoupe & SourceGen auto-init", zh: "2D 核心、Layers、SkSL、傳統編解碼、OpenType、SVG DOM、UI 畫布抽象層、MorionPixelLoupe 局部放大鏡與 SourceGen 自動註冊產生器", entry: "GraphicsSurface / MorionPixelLoupe" },
    { pkg: "Morion.Graphics.Codecs.Av1", size: "663.5 KB", en: "Pure-managed AVIF & AV1 Intra/Inter (8/10/12-bit, multi-tile) zero-allocation video codec", zh: "純託管 AVIF 與 AV1 Intra/Inter（8/10/12-bit 多 Tile）零配置視訊編解碼", entry: "Auto (RegisterIfUnset)" },
    { pkg: "Morion.Graphics.Codecs.Hevc", size: "238.5 KB", en: "Pure-managed HEIF / H.265 still & zero-allocation video codec", zh: "純託管 HEIF / H.265 靜態與零配置視訊編解碼", entry: "Auto (RegisterIfUnset)" },
    { pkg: "Morion.Graphics.Codecs.Jxl", size: "256.0 KB", en: "Pure-managed JPEG XL Modular & XYB VarDCT (8/16-bit, FP16/FP32) codec", zh: "純託管 JPEG XL Modular 與 VarDCT（8/16-bit、FP16/FP32）編解碼", entry: "Auto (RegisterIfUnset)" },
    { pkg: "Morion.Graphics.Codecs.Dng", size: "63.5 KB", en: "Pure-managed Adobe DNG / TIFF-EP 12/14/16-bit RAW codec", zh: "純託管 Adobe DNG / TIFF-EP 12/14/16-bit RAW 編解碼", entry: "Auto (RegisterIfUnset)" },
    { pkg: "Morion.Graphics.Codecs.Psd", size: "79.0 KB", en: "Pure-managed Adobe Photoshop PSD v1 / PSB v2 1/8/16/32-bit codec, Unicode layer inspector/extractor & layered encoder", zh: "純託管 Adobe Photoshop PSD v1 / PSB v2 1/8/16/32-bit 編解碼、Unicode 多圖層抽離合成與多圖層編碼", entry: "Auto (RegisterIfUnset) / PsdCodec" },
    { pkg: "Morion.Graphics.Lottie", size: "95.5 KB", en: "Lottie 2D/3D camera & AE JS expression renderer", zh: "Lottie 2D/3D 相機與 AE JS 表達式渲染", entry: "LottieAnimation / LottieRenderer" },
    { pkg: "Morion.Graphics.Documents", size: "131.0 KB", en: "Vector PDF 1.7, SVG, and XPS document writers", zh: "PDF 1.7、SVG 與 XPS 向量文件匯出", entry: "Pdf/Svg/XpsDocumentWriter" },
    { pkg: "Morion.Graphics.Video", size: "50.0 KB", en: "IVF / MP4 / AVIS demuxer & zero-allocation streaming VideoReader", zh: "IVF / MP4 / AVIS 解封裝與零配置串流 VideoReader", entry: "VideoReader.TryReadNextFramePixmapInto(...)" },
    { pkg: "Morion.Graphics.Hardware", size: "490.0 KB", en: "Toggleable Windows/Linux/Android/macOS GPU & codec backends", zh: "可開關跨平台 GPU 與原生編解碼加速（含 Android Vulkan/EGL/NDK）", entry: "Auto (RegisterIfUnset)" },
    { pkg: "Morion.Graphics.Views.Native", size: "36.0 KB", en: "NativeAOT-ready MorionWinUiView (SwapChainPanel), Win32 HWND & Android ANativeWindow presenters", zh: "NativeAOT 即插即用 MorionWinUiView（WinUI 3 SwapChainPanel）、Win32 HWND 與 Android ANativeWindow", entry: "MorionWinUiView.Attach(...)" },
    { pkg: "Morion.Graphics.Views.WindowsDesktop", size: "25.0 KB", en: "Full-featured WPF & WinForms multi-window/multi-control canvases (net10.0-windows)", zh: "全功能 WPF 與 WinForms 多視窗／多控件軟硬體畫布控制項（net10.0-windows）", entry: "MorionWpfView / MorionWinFormsView" },
    { pkg: "Morion.Graphics.Charts", size: "320.5 KB", en: "NativeAOT/WASM-ready charting library on FrameCanvas (30 plottables, LTTB, 8 colormaps, PNG/JPEG/SVG/CSV)", zh: "NativeAOT/WASM 圖表核心（30 種圖表、LTTB、8 種色帶、PNG/JPEG/SVG/CSV 匯出）", entry: "PlotModel / MultiPlotModel" },
    { pkg: "Morion.Graphics.Charts.Native", size: "13.0 KB", en: "NativeAOT chart views & presenters: WinUI 3, Win32 HWND & Android ANativeWindow", zh: "NativeAOT 原生視窗圖表控制項與呈現器：WinUI 3、Win32 HWND 與 Android ANativeWindow", entry: "MorionWinUiChartView" },
    { pkg: "Morion.Graphics.Charts.WindowsDesktop", size: "12.0 KB", en: "Interactive WPF & WinForms chart controls (net10.0-windows)", zh: "互動式 WPF 與 WinForms 圖表控制項（net10.0-windows）", entry: "MorionWpfChartView / MorionWinFormsChartView" }
  ];

  const LESSONS = [
    {
      id: "setup",
      step: "01",
      tabEn: "Setup & Packages",
      tabZh: "安裝與套件註冊",
      titleEn: "1. Package Selection & Compile-Time Auto-Registration",
      titleZh: "1. 套件選型與編譯期自動註冊（SourceGen）",
      summaryEn: "Install Morion.Graphics plus only the plugins you need. Morion.Graphics.SourceGen discovers [assembly: MorionPluginInitializer] plugins at compile time and calls RegisterIfUnset() once — zero boilerplate, zero reflection, NativeAOT-safe.",
      summaryZh: "安裝核心 Morion.Graphics 與所需外掛套件。內附的 Morion.Graphics.SourceGen 會於編譯期自動探索 [assembly: MorionPluginInitializer] 外掛並呼叫不覆寫既有實作的 RegisterIfUnset()——免寫樣板碼、零反射、NativeAOT 安全。",
      pkgs: ["Morion.Graphics", "Morion.Graphics.Hardware", "Morion.Graphics.Codecs.*"],
      showPkgTable: true,
      code: `using Morion.Graphics;
using Morion.Graphics.Hardware;

// 1. Zero boilerplate (works with Release & PublishTrimmed=true):
//    Installing Morion.Graphics.Hardware, Codecs.{Av1,Hevc,Jxl,Dng,Psd}, or Documents
//    auto-registers them at compile time via Morion.Graphics.SourceGen + RegisterIfUnset().
//    Custom providers registered manually are NEVER overwritten.

// 2. Inspect active platform capabilities & toggle acceleration anytime
HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();
Console.WriteLine($"{caps.Platform} | GPU={caps.RendererBackendName} | SkSL={caps.PreferredSkslTarget}");

HardwareAcceleration.EnableHardwareRendering = true;
HardwareAcceleration.EnableHardwareCodecs = true;

// 3. Author your own auto-discovered plugin (no reflection, NativeAOT-safe):
//    [assembly: MorionPluginInitializer(typeof(MyPlugin), nameof(MyPlugin.RegisterIfUnset))]
//    public static class MyPlugin { public static void RegisterIfUnset() { /* fill if null */ } }

// 4. Opt out completely in your .csproj if you want manual-only initialization:
//    <PropertyGroup><MorionAutoRegister>false</MorionAutoRegister></PropertyGroup>`,
      notesEn: [
        { title: "Compact Managed Footprint", text: "Core <code>Morion.Graphics.dll</code> is <strong>2.20 MB</strong>; all 15 pure-managed Release DLLs total <strong>4.61 MB</strong> with zero native binaries." },
        { title: "Zero-Boilerplate SourceGen", text: "Bundled <code>Morion.Graphics.SourceGen</code> emits one deterministic <code>[ModuleInitializer]</code> calling <code>RegisterIfUnset()</code> (no reflection, NativeAOT-safe). Disable via <code>&lt;MorionAutoRegister&gt;false&lt;/MorionAutoRegister&gt;</code>." },
        { title: "Guaranteed Fallback", text: "Disabling hardware or running headless falls back cleanly to <code>Morion.Graphics.Software</code>." }
      ],
      notesZh: [
        { title: "精簡純託管體積", text: "核心 <code>Morion.Graphics.dll</code> 僅 <strong>2.20 MB</strong>，全部 15 個 Release DLL 合計 <strong>4.61 MB</strong>，零原生動態庫。" },
        { title: "免樣板碼 SourceGen", text: "內附 <code>Morion.Graphics.SourceGen</code> 產生單一 <code>[ModuleInitializer]</code> 呼叫 <code>RegisterIfUnset()</code>（零反射、NativeAOT 安全、絕不覆寫自訂實作）；可用 <code>&lt;MorionAutoRegister&gt;false&lt;/MorionAutoRegister&gt;</code> 關閉。" },
        { title: "保證軟體回退", text: "停用硬體或在無 GPU 主機執行時皆自動回退 <code>Morion.Graphics.Software</code>。" }
      ]
    },
    {
      id: "drawing",
      step: "02",
      tabEn: "2D Drawing & RAII",
      tabZh: "2D 繪圖與 RAII",
      titleEn: "2. 2D Surface, RAII Scopes & Reusable CommandBuffer",
      titleZh: "2. 2D 表面繪圖、RAII 狀態作用域與重用指令緩衝",
      summaryEn: "Draw shapes, gradients, and backdrop-filtered layers using ref struct FrameCanvas with automatic using scope restoration.",
      summaryZh: "透過 ref struct FrameCanvas 與 using RAII 作用域安全管理裁切、變換、透明度與離屏圖層，並可重用 CommandBuffer。",
      pkgs: ["Morion.Graphics"],
      code: `using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

using GraphicsSurface surface = GraphicsSurface.Create(800, 450, useHardware: true);
using (FrameCanvas c = surface.BeginFrame())
{
    c.Clear(Color.Rgb(11, 14, 20));
    c.FillLinearGradient(new RectF(24f, 24f, 752f, 402f), 25f, 16f,
        [new(0f, Color.Rgb(14, 116, 144)), new(1f, Color.Rgb(15, 23, 42))]);

    // RAII scopes auto-pop clip, transform, and opacity on block exit
    using (c.ClipRoundRect(new RoundRect(new RectF(48f, 48f, 320f, 200f), 14f)))
    using (c.Transform(Transform2D.CreateTranslation(208f, 148f)))
    using (c.RotateDegrees(12f))
    using (c.Opacity(0.9f))
    {
        c.FillRoundRect(new RectF(-110f, -40f, 220f, 80f), 12f, Color.Rgb(56, 189, 248));
        c.StrokeRoundRect(new RectF(-110f, -40f, 220f, 80f), 12f, new Stroke(Color.White, 2f));
    }

    // Offscreen SaveLayer with live BackdropFilter blur
    using (c.SaveLayer(paint: new LayerPaint { Opacity = 0.88f, BackdropFilter = ImageFilter.CreateBlur(4f, 4f) }))
    {
        c.FillRoundRect(new RectF(420f, 120f, 320f, 120f), 12f, Color.Rgba(24, 42, 78, 170));
        c.DrawText("RAII Backdrop Blur", new RectF(420f, 162f, 320f, 34f),
            new TextStyle("Segoe UI", 20f, Color.White, Weight: 700, Align: TextAlign.Center));
    }
}

surface.SavePng("scene.png");

// Optional: record into a pooled CommandBuffer directly across frames
using var buffer = new CommandBuffer(256);
buffer.Reset();
using (var rc = new FrameCanvas(buffer))
{
    rc.FillRect(new RectF(0f, 0f, 100f, 100f), Color.Rgb(6, 182, 212));
}`,
      notesEn: [
        { title: "Auto-Commit on Dispose", text: "Disposing <code>FrameCanvas</code> (or calling <code>canvas.Commit()</code>) submits the pooled <code>CommandBuffer</code>. You can also use <code>surface.Draw(c => ...)</code>, <code>Snapshot()</code>, <code>ToPngBytes()</code>, and dual-mode <code>Save()</code>/<code>Restore()</code>." },
        { title: "No Unbalanced Restore", text: "<code>Clip</code>, <code>Transform</code>, <code>Opacity</code>, and <code>SaveLayer</code> are stack-only RAII scopes that interoperate safely with <code>Save()</code>/<code>RestoreToCount()</code>." }
      ],
      notesZh: [
        { title: "Dispose / Commit 自動提交", text: "離開 <code>using (FrameCanvas)</code> 或呼叫 <code>canvas.Commit()</code> 即提交指令緩衝；亦可直接用 <code>surface.Draw(c => ...)</code>、<code>Snapshot()</code>、<code>ToPngBytes()</code> 與 <code>Save()</code>/<code>Restore()</code>。" },
        { title: "雙軌狀態還原", text: "<code>Clip</code>、<code>Transform</code>、<code>Opacity</code> 與 <code>SaveLayer</code> 可同時與經典 <code>Save()</code>/<code>RestoreToCount()</code> 安全混用且零漏還原風險。" }
      ]
    },
    {
      id: "imaging",
      step: "03",
      tabEn: "Imaging, Pixmap & Video",
      tabZh: "影像、Pixmap 與視訊",
      titleEn: "3. Codecs, Streaming ImageCodecReader, Pixmap & VideoReader",
      titleZh: "3. 影像編解碼、串流讀取、高位深 Pixmap 與視訊解碼",
      summaryEn: "Inspect headers without decoding pixels, stream scanlines/subsets, preserve 16-bit/F16 precision via Pixmap, and decode AV1/HEVC video.",
      summaryZh: "零解碼讀取標頭、串流掃描線與局部裁切、透過 Pixmap 保留 16-bit/F16 位深，並以 VideoReader 串流解碼影片。",
      pkgs: ["Morion.Graphics", "Morion.Graphics.Video", "Morion.Graphics.Codecs.*"],
      code: `using Morion.Graphics;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Video;

byte[] fileBytes = File.ReadAllBytes("photo.jpg");

// 1. Zero-pixel-decode header inspection across all 13 formats
if (ImageCodec.TryReadHeader(fileBytes, out ImageHeaderInfo header))
    Console.WriteLine($"{header.Format} {header.Width}x{header.Height} ({header.BitsPerChannel}-bit)");

// 2. Streaming subset, JPEG DCT scaled decode & scanlines (SKCodec equivalent)
using (var fs = File.OpenRead("photo.jpg"))
if (ImageCodecReader.TryCreate(fs, out ImageCodecReader? reader))
{
    using (reader)
    {
        PointI half = reader.GetScaledDimensions(0.5f);
        reader.TryGetPixels(out RgbaImage? tile, subset: new RectI(0, 0, 256, 256), targetSize: half);
    }
}

// 3. High-bit-depth Pixmap decode & ColorSpace conversion
if (ImageCodec.TryDecodePixmap(fileBytes, out Pixmap? pm, out _, PixelFormat.Rgba16161616))
{
    Pixmap p3 = pm.ConvertTo(new PixmapInfo(pm.Width, pm.Height, PixelFormat.RgbaF16, AlphaType.Premultiplied, ColorSpace.DisplayP3));
    byte[] jxl = ImageCodec.Encode(p3, ImageFormat.Jxl, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85), out _);
    File.WriteAllBytes("out.jxl", jxl);
}

// 4. Streaming AV1 / HEVC video decoding with exact keyframe seeking
if (VideoReader.TryOpenFile("clip.mp4", out VideoReader? video, out _))
{
    using (video)
    {
        video.TrySeekToFrame(30);
        if (video.TryReadNextFrame(out VideoFrame? frame))
            File.WriteAllBytes("frame30.png", ImageCodec.EncodePng(frame.Image.Pixels, frame.Image.Width, frame.Image.Height));
    }
}`,
      notesEn: [
        { title: "13 Pixel Formats", text: "<code>Pixmap</code> & <code>PixelConverter</code> support 8/10/16-bit, F16, F32, Gray8/16, and ICC/P3/Rec.2020." },
        { title: "Large-File Streaming", text: "<code>ImageCodecReader</code> and <code>VideoReader.TryOpenFile</code> stream &gt;2GB files without loading everything into RAM." }
      ],
      notesZh: [
        { title: "13 種像素格式", text: "<code>Pixmap</code> 與 <code>PixelConverter</code> 支援 8/10/16-bit、F16/F32 與 sRGB/Display P3/Rec.2020 色彩空間。" },
        { title: "大檔串流 I/O", text: "<code>ImageCodecReader</code> 與 <code>VideoReader.TryOpenFile</code> 支援超過 2GB 檔案的串流讀取與定位。" }
      ]
    },
    {
      id: "typography-docs",
      step: "04",
      tabEn: "Text, SVG, Lottie & Docs",
      tabZh: "排版、SVG、Lottie 與文件",
      titleEn: "4. OpenType TextBlob, SVG DOM, Lottie & PDF / SVG / XPS Export",
      titleZh: "4. OpenType 字型、SVG DOM、Lottie 動畫與 PDF / SVG / XPS 匯出",
      summaryEn: "Cache shaped runs in TextBlob, render SVG DOM & Lottie frames, and export multi-page PDF, SVG, or XPS from one drawing method.",
      summaryZh: "以 TextBlob 快取字形定位、渲染 SVG DOM 與 Lottie 動畫，並共用同一繪圖函式匯出 PDF 1.7、SVG 與 XPS 文件。",
      pkgs: ["Morion.Graphics", "Morion.Graphics.Lottie", "Morion.Graphics.Documents"],
      code: `using Morion.Graphics;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

// 1. Register custom font & pre-build a cached TextBlob
FontRegistry.Default.TryRegisterFontFile("BrandSans", "BrandSans-Bold.ttf", weight: 700);
var heading = new TextStyle("BrandSans", 22f, Color.Rgb(15, 23, 42), Weight: 700);
TextBlob blob = new TextBlobBuilder().AddString("Vector Report", in heading).Build();

// 2. Parse SVG DOM (XXE-safe) & Lottie animation (2D/3D + AE JS expressions)
SvgDocument svg = SvgDocument.Parse(File.ReadAllText("logo.svg"));
LottieAnimation anim = LottieAnimation.Parse(File.ReadAllText("badge.json"));
RgbaImage lottieFrame = LottieRenderer.RenderFrameToImage(anim, frame: 18f, width: 200, height: 200);

// 3. Share one drawing routine across PDF 1.7, SVG, and XPS
void DrawPage(IGraphicsDocument doc)
{
    using FrameCanvas c = doc.BeginPage(600f, 400f);
    c.Clear(Color.White);
    c.DrawTextBlob(blob, new PointF(28f, 48f), new Paint { Color = Color.Rgb(15, 23, 42) });
    SvgDocumentRenderer.Render(svg, ref c, new RectF(28f, 90f, 180f, 140f));
    c.DrawImage(lottieFrame, new RectF(240f, 90f, 180f, 180f));
}

using (var fs = File.Create("report.pdf"))
using (var pdf = new PdfDocumentWriter(fs, new DocumentMetadata("Report", "Morion"), leaveOpen: false))
    DrawPage(pdf);

using (var fs = File.Create("report.xps"))
using (var xps = new XpsDocumentWriter(fs, new DocumentMetadata("Report", "Morion"), leaveOpen: false))
    DrawPage(xps);`,
      notesEn: [
        { title: "One Canvas Everywhere", text: "<code>PdfDocumentWriter</code>, <code>SvgDocumentWriter</code>, and <code>XpsDocumentWriter</code> all expose <code>BeginPage() → FrameCanvas</code>." },
        { title: "Embedded CJK Subsets", text: "PDF & XPS automatically subset and embed TrueType/CJK glyphs for portable output." }
      ],
      notesZh: [
        { title: "統一繪圖介面", text: "<code>PdfDocumentWriter</code>、<code>SvgDocumentWriter</code> 與 <code>XpsDocumentWriter</code> 皆統一輸出 <code>FrameCanvas</code>。" },
        { title: "自動嵌入 CJK 子集", text: "PDF 與 XPS 自動裁剪並嵌入 TrueType/CJK 字型子集，確保跨裝置顯示一致。" }
      ]
    },
    {
      id: "shaders-views",
      step: "05",
      tabEn: "SkSL & Desktop Views",
      tabZh: "SkSL 與桌面視圖",
      titleEn: "5. SkSL GPU Shaders & WPF / WinForms Controls",
      titleZh: "5. SkSL 跨平台著色器與 WPF / WinForms 畫布控制項",
      summaryEn: "Compile SkSL once for GPU execution (HLSL/MSL/GLES) with automatic CPU fallback, and host live canvases in WPF or WinForms.",
      summaryZh: "一次撰寫 SkSL 即可跨平台於 GPU 執行並自動回退 CPU，同時透過零相依控制項直接嵌入 WPF 或 WinForms 視窗。",
      pkgs: ["Morion.Graphics", "Morion.Graphics.Hardware", "Morion.Graphics.Views.Native", "Morion.Graphics.Views.WindowsDesktop"],
      code: `using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Views;
using Morion.Graphics.Views.Native;
using Morion.Graphics.Views.WindowsDesktop;

// Auto-registered via Morion.Graphics.SourceGen + RegisterIfUnset().

// 1. Compile SkSL, inspect transpiled GPU code, and execute with CPU fallback
RuntimeShader shader = RuntimeShader.CompileSksl("""
    uniform float2 u_res;
    half4 main(float2 coord) {
        float2 uv = coord / u_res;
        return half4(uv.x, 0.72, uv.y, 1.0);
    }
    """).SetUniform("u_res", 256f, 256f);

HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();
SkslCrossCompiler.TryTranspile(shader, caps.PreferredSkslTarget, out string gpuSource, out _, out _);

if (GpuSkslExecutor.TryExecuteSksl(shader, 256, 256, out RgbaImage? img,
    out string backend, out bool usedGpu, out _, allowSoftwareFallback: true))
{
    Console.WriteLine($"SkSL executed on {backend} (UsedGpu={usedGpu})");
}

// 2. Host live hardware/software canvas in WPF or Windows Forms
var wpfView = new MorionWpfView { UseHardware = true };
wpfView.PaintSurface += canvas =>
{
    canvas.Clear(Color.Rgb(11, 14, 20));
    canvas.DrawRoundRect(new RoundRect(new RectF(20f, 20f, 260f, 160f), 14f),
        new Paint { Shader = shader, Antialias = true });
};

var winFormsView = new MorionWinFormsView { UseHardware = true };
winFormsView.PaintSurface += canvas =>
{
    canvas.Clear(Color.Rgb(11, 14, 20));
    canvas.FillRoundRect(new RectF(20f, 20f, 260f, 120f), 12f, Color.Rgb(6, 182, 212));
};`,
      notesEn: [
        { title: "Live Hardware Toggle & Safe Unload", text: "Set <code>UseHardware = false</code> anytime to switch to software. <code>MorionWpfView.AutoReleaseSurfaceOnUnload</code> (default <code>true</code>) frees GPU surfaces on <code>Unloaded</code> and rebuilds seamlessly on <code>Loaded</code>/<code>OnRender</code>." },
        { title: "60 FPS Render Loop & Layers Engine", text: "Use <code>MorionRenderLoop</code> with <code>WinUiSwapChainPanelPresenter</code> for WinUI 3, and <code>Morion.Graphics.Layers.LayeredDocument</code> for non-destructive multi-layer editing (masks, clipping chains, adjustments, styles, undo/redo, <code>.mld</code> save/load)." }
      ],
      notesZh: [
        { title: "即時切換與 Unloaded 自動釋放", text: "隨時修改 <code>UseHardware</code> 熱切換軟硬體；<code>MorionWpfView.AutoReleaseSurfaceOnUnload</code>（預設 <code>true</code>）會在卸載時自動釋放 GPU 表面並於重新載入時無縫重建。" },
        { title: "固定幀率迴圈與非破壞圖層引擎", text: "搭配 <code>MorionRenderLoop</code> 與 <code>WinUiSwapChainPanelPresenter</code> 驅動 WinUI 3；核心 <code>Morion.Graphics.Layers</code> 內建多圖層樹、遮罩/剪裁遮罩、調整圖層、圖層樣式、Undo/Redo 與 <code>.mld</code> 原生專案檔。" }
      ]
    },
    {
      id: "charts",
      step: "06",
      tabEn: "Interactive Charts",
      tabZh: "互動式圖表",
      titleEn: "6. 30 Plottables, MultiPlotModel & PNG / JPEG / SVG / CSV Export",
      titleZh: "6. 30 種圖表、多子圖排版與 PNG / JPEG / SVG / CSV 匯出",
      summaryEn: "Build high-density scientific, financial, and dashboard charts directly on FrameCanvas with LTTB decimation, linked axes, and turnkey WPF/WinForms/WinUI 3 views.",
      summaryZh: "直接於 FrameCanvas 繪製科學、金融與儀表板圖表，支援百萬點 LTTB 降採樣、多子圖軸連動與 WPF/WinForms/WinUI 3 互動控件。",
      pkgs: ["Morion.Graphics.Charts", "Morion.Graphics.Charts.Native", "Morion.Graphics.Charts.WindowsDesktop"],
      code: `using Morion.Graphics.Charts;
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.Native;
using Morion.Graphics.Charts.WindowsDesktop;

// 1. Single chart with 30 PlotModel.Add.* helpers
var plot = new PlotModel { Title = "Telemetry & Heatmap" };
double[] wave = Enumerable.Range(0, 2000).Select(i => Math.Sin(i * 0.04)).ToArray();
plot.Add.Signal(wave, period: 0.01, label: "Signal");
plot.AutoScale();

// 2. Multi-format export (PNG / JPEG / SVG / CSV)
plot.SavePng("chart.png", 800, 480);
string svg = plot.GetSvgText(800, 480);
string csv = plot.GetCsvText();

// 3. Linked multi-plot grid
var multi = new MultiPlotModel(rows: 1, cols: 2);
multi[0, 0].Add.Signal(wave, label: "Raw");
multi[0, 1].Add.Histogram(wave, binCount: 24, label: "Dist");
multi.LinkAllX();

// 4. UI-agnostic interaction & turnkey desktop/native views
var interaction = new PlotInteractionController(plot);
var wpfChart = new MorionWpfChartView(plot);`,
      notesEn: [
        { title: "Pure Managed & NativeAOT Ready", text: "All three <code>Morion.Graphics.Charts*</code> packages compile with <code>unsafe = false</code> and zero third-party dependencies." },
        { title: "Cross-Platform Hosts", text: "Use <code>MorionWinUiChartView</code>, <code>MorionWin32ChartPresenter</code>, or <code>MorionAndroidChartPresenter</code> for native windows, or <code>MorionWpfChartView</code> / <code>MorionWinFormsChartView</code> on desktop." }
      ],
      notesZh: [
        { title: "純託管且相容 NativeAOT", text: "全部 3 個 <code>Morion.Graphics.Charts*</code> 套件皆為 <code>unsafe = false</code> 且零第三方套件相依。" },
        { title: "跨平台圖表視圖", text: "原生視窗可使用 <code>MorionWinUiChartView</code>、<code>MorionWin32ChartPresenter</code> 或 <code>MorionAndroidChartPresenter</code>，桌面可使用 WPF 與 WinForms 控制項。" }
      ]
    }
  ];

  const MAP_CATEGORIES = [
    { key: "all", en: "All", zh: "全部" },
    { key: "canvas", en: "Surface & Canvas", zh: "表面與畫布" },
    { key: "paint", en: "Paint & Geometry", zh: "畫筆與幾何" },
    { key: "paths", en: "Paths & Regions", zh: "路徑與區域" },
    { key: "imaging", en: "Images & Codecs", zh: "影像與編解碼" },
    { key: "shaders", en: "Shaders & Filters", zh: "著色器與濾鏡" },
    { key: "text", en: "Typography & Lottie", zh: "文字與動畫" },
    { key: "docs", en: "Documents & Views", zh: "文件與 UI 視圖" }
  ];

  const API_MAPPINGS = [
    { cat: "canvas", skia: "SKSurface", morion: "GraphicsSurface", pkg: "Morion.Graphics", noteEn: "Use Create(w, h, useHardware) or CreateSoftware(w, h) + BeginFrame().", noteZh: "改用 Create(w, h, useHardware) 或 CreateSoftware(w, h) 搭配 BeginFrame()。" },
    { cat: "canvas", skia: "SKCanvas", morion: "FrameCanvas", pkg: "Morion.Graphics", noteEn: "Zero-alloc ref struct supporting both using RAII scopes and classic Save()/Restore() checkpoints.", noteZh: "零配置 ref struct，同時支援 using RAII 作用域與經典 Save()/Restore() 檢查點。" },
    { cat: "canvas", skia: "SKCanvas.Save / Restore", morion: "FrameCanvas.Save() / Restore() / using", pkg: "Morion.Graphics", noteEn: "Use RAII scopes for automatic unwinding, or Save()/Restore()/RestoreToCount() for direct Skia ports.", noteZh: "推薦 RAII using 自動還原；亦提供 Save()/Restore()/RestoreToCount() 方便直接移植。" },
    { cat: "canvas", skia: "SKCanvas.DrawCircle", morion: "FillCircle / StrokeCircle / DrawCircle", pkg: "Morion.Graphics", noteEn: "Direct circle convenience helpers alongside FillEllipse/StrokeEllipse.", noteZh: "提供 FillCircle / StrokeCircle / DrawCircle 便利方法，無需手動建立 RectF。" },
    { cat: "canvas", skia: "SKPictureRecorder / SKPicture", morion: "PictureRecorder / RecordedPicture", pkg: "Morion.Graphics", noteEn: "BeginRecording() → EndRecording(); replayed via DrawPicture() with 2D BVH culling.", noteZh: "BeginRecording() → EndRecording()，透過 DrawPicture() 搭配 2D BVH 剔除重播。" },
    { cat: "canvas", skia: "(Multi-Layer Document)", morion: "LayeredDocument / LayerCompositor", pkg: "Morion.Graphics", noteEn: "Morion.Graphics.Layers: masks, effects, adjustments, brush editing, undo history & .mld files.", noteZh: "Morion.Graphics.Layers：非破壞多圖層、遮罩、特效、調整圖層、筆刷、復原歷史與 .mld 存檔。" },
    { cat: "paint", skia: "SKPaint", morion: "Brush / Stroke / TextStyle / Paint", pkg: "Morion.Graphics", noteEn: "Value types for fast primitives; use Paint when attaching Shader, Filter, or BlendMode.", noteZh: "基礎繪圖拆為零配置值型別；需要 Shader、濾鏡或 BlendMode 時使用 Paint。" },
    { cat: "paint", skia: "SKColor / SKColorF", morion: "Color / ColorF", pkg: "Morion.Graphics", noteEn: "Color.Rgb(r, g, b), Color.Rgba(r, g, b, a), Color.FromHex(\"#06B6D4\").", noteZh: "提供 Color.Rgb / Color.Rgba / Color.FromHex，且可隱式轉為純色 Brush。" },
    { cat: "paint", skia: "SKRect / SKRectI / SKRoundRect", morion: "RectF / RectI / RoundRect", pkg: "Morion.Graphics", noteEn: "Constructor takes (x, y, width, height) instead of (left, top, right, bottom).", noteZh: "建構參數為 (x, y, width, height)，而非 Skia 的 (left, top, right, bottom)。" },
    { cat: "paint", skia: "SKPoint / SKPointI / SKSize", morion: "PointF / PointI / SizeF", pkg: "Morion.Graphics", noteEn: "Immutable readonly record structs with identical X/Y and Width/Height properties.", noteZh: "不可變 readonly record struct，屬性名稱一致。" },
    { cat: "paint", skia: "SKMatrix / SKMatrix44", morion: "Transform2D / Matrix3x3 / Matrix4x4F", pkg: "Morion.Graphics", noteEn: "Transform2D for 2D affine; Matrix3x3 for perspective; Matrix4x4F for 3D.", noteZh: "2D 仿射用 Transform2D，透視變換用 Matrix3x3，3D 投影用 Matrix4x4F。" },
    { cat: "paint", skia: "SKBlendMode / SKBlender", morion: "BlendMode / IBlender", pkg: "Morion.Graphics", noteEn: "All 29 Porter-Duff & W3C modes plus custom IBlender on Paint and LayerPaint.", noteZh: "支援全 29 種 Porter-Duff/W3C 混合模式與自訂 IBlender。" },
    { cat: "paths", skia: "SKPath", morion: "VectorPath", pkg: "Morion.Graphics", noteEn: "MoveTo, LineTo, QuadTo, ConicTo, CubicTo, AddArc, Close; SvgPathParser.ParsePath().", noteZh: "支援完整貝茲/圓錐/弧線方法，並可以 SvgPathParser.ParsePath() 解析 SVG 路徑。" },
    { cat: "paths", skia: "SKPathOp / SKPath.Op", morion: "PathOps.Op(a, b, PathOp)", pkg: "Morion.Graphics", noteEn: "Static boolean ops: Union, Intersect, Difference, ReverseDifference, Xor, Simplify.", noteZh: "靜態呼叫 PathOps.Op，支援聯集、交集、差集、互斥或與簡化。" },
    { cat: "paths", skia: "SKPathEffect", morion: "PathEffect", pkg: "Morion.Graphics", noteEn: "CreateDash, CreateCorner, CreateDiscrete, CreateTrim, CreatePath1D, CreateCompose, CreateSum.", noteZh: "內建 9 種路徑特效，直接指定於 Paint.PathEffect。" },
    { cat: "paths", skia: "SKRegion", morion: "Region", pkg: "Morion.Graphics", noteEn: "Y-band integer rect region with RegionOp booleans and canvas.ClipRegion(region).", noteZh: "Y-Band 整數矩形區域集合，搭配 canvas.ClipRegion(region) 裁切。" },
    { cat: "imaging", skia: "SKBitmap / SKImage", morion: "RgbaImage", pkg: "Morion.Graphics", noteEn: "Unpremultiplied RGBA8888 buffer; decode/encode via static ImageCodec.", noteZh: "採用未預乘 Straight RGBA8888；統一由 ImageCodec 靜態編解碼。" },
    { cat: "imaging", skia: "SKPixmap / SKImageInfo", morion: "Pixmap / PixmapInfo + PixelConverter", pkg: "Morion.Graphics", noteEn: "Zero-copy view across 13 formats (incl. Rgba16161616, RgbaF16/F32) & ColorSpace.", noteZh: "零拷貝像素視圖，支援 13 種格式（含 16-bit/F16/F32）與色彩空間轉換。" },
    { cat: "imaging", skia: "SKCodec", morion: "ImageCodecReader", pkg: "Morion.Graphics", noteEn: "Zero-decode header, JPEG DCT scaling, subset TryGetPixels, streaming ReadScanlines.", noteZh: "零解碼標頭、JPEG DCT 縮放、局部裁切與真・逐掃描線串流讀取。" },
    { cat: "imaging", skia: "SKSamplingOptions", morion: "SamplingOptions / CubicResampler", pkg: "Morion.Graphics", noteEn: "Nearest, Bilinear, LinearMipmap, Mitchell, CatmullRom in ImageResizer & DrawImage.", noteZh: "提供 Nearest/Bilinear/LinearMipmap/Mitchell/CatmullRom 供縮放與繪圖使用。" },
    { cat: "imaging", skia: "SKBitmap.ScalePixels / Decode", morion: "ImageResizer.ResizeInto / ImageCodec.TryDecodeInto", pkg: "Morion.Graphics", noteEn: "Zero-GC buffer-reuse paths for high-throughput batch pipelines.", noteZh: "零 GC 緩衝區重用路徑，適合高吞吐批次影像處理。" },
    { cat: "shaders", skia: "SKShader", morion: "Shader", pkg: "Morion.Graphics", noteEn: "CreateLinearGradient, CreateRadialGradient, CreateSweepGradient, CreateImage, CreatePerlinNoise*.", noteZh: "預烘焙 LUT 漸層、影像樣式、Perlin 雜訊與複合混合著色器。" },
    { cat: "shaders", skia: "SKRuntimeEffect", morion: "RuntimeShader + GpuSkslExecutor", pkg: "Core + Hardware", noteEn: "RuntimeShader.CompileSksl(src).SetUniform(...); GPU HLSL/MSL/GLES with CPU VM fallback.", noteZh: "CompileSksl 編譯並設定 Uniform，透過 GpuSkslExecutor 優先 GPU 執行並自動回退 CPU。" },
    { cat: "shaders", skia: "SKImageFilter", morion: "ImageFilter", pkg: "Morion.Graphics", noteEn: "CreateBlur, CreateDropShadow, CreateMatrixConvolution, CreateDilate/Erode, CreateCompose.", noteZh: "高斯模糊、陰影、2D 卷積、形態學、位移與光照濾鏡，可直接 .Process(img) 或掛於 Paint。" },
    { cat: "shaders", skia: "SKColorFilter", morion: "ColorFilter", pkg: "Morion.Graphics", noteEn: "CreateColorMatrix, CreateBlendMode, CreateTable, CreateLighting, CreateHighContrast.", noteZh: "4×5 色彩矩陣、HSLA、LUT 查表、著色混合與高對比濾鏡。" },
    { cat: "shaders", skia: "SKMaskFilter", morion: "MaskFilter", pkg: "Morion.Graphics", noteEn: "MaskFilter.CreateBlur(BlurStyle, sigma) and MaskFilter.CreateShader(shader).", noteZh: "Normal/Solid/Outer/Inner 遮罩模糊與著色器遮罩。" },
    { cat: "text", skia: "SKTypeface / SKFont", morion: "FontRegistry / TextStyle", pkg: "Morion.Graphics", noteEn: "Auto-discovers system fonts; register custom TTF/OTF via FontRegistry.Default.", noteZh: "自動探索系統字型並支援多語回退，自訂字型透過 FontRegistry.Default 註冊。" },
    { cat: "text", skia: "SKTextBlob / SKTextBlobBuilder", morion: "TextBlob / TextBlobBuilder", pkg: "Morion.Graphics", noteEn: "Build cached positioned glyph runs once, draw repeatedly via canvas.DrawTextBlob().", noteZh: "預先組裝字形定位並以 canvas.DrawTextBlob() 高效重複繪製。" },
    { cat: "text", skia: "SkiaSharp.Skottie.Animation", morion: "LottieAnimation + LottieRenderer", pkg: "Morion.Graphics.Lottie", noteEn: "LottieAnimation.Parse(json) + RenderFrame(ref canvas, anim, frame) or RenderFrameToImage().", noteZh: "支援 3D 相機與 AE JS 表達式，可繪製至 FrameCanvas 或直接產出 RgbaImage。" },
    { cat: "text", skia: "Svg.Skia / SkSVGDOM", morion: "SvgDocument + SvgDocumentRenderer", pkg: "Morion.Graphics", noteEn: "Built-in XXE-safe SVG 1.1 DOM parser & renderer with zero extra packages.", noteZh: "核心套件內建 XXE 安全 SVG 1.1 DOM 解析與渲染器，免額外套件。" },
    { cat: "docs", skia: "SKDocument / SKSvgCanvas", morion: "Pdf / Svg / XpsDocumentWriter", pkg: "Morion.Graphics.Documents", noteEn: "All three implement IGraphicsDocument with BeginPage(w, h) returning FrameCanvas.", noteZh: "三者皆實作統一介面 IGraphicsDocument，BeginPage 直接回傳 FrameCanvas。" },
    { cat: "docs", skia: "SKElement / SKControl", morion: "MorionWpfView / MorionWinFormsView", pkg: "Morion.Graphics.Views.WindowsDesktop", noteEn: "Subscribe to PaintSurface += canvas => ...; toggle UseHardware live without native DLLs.", noteZh: "訂閱 PaintSurface 委派並可即時切換 UseHardware，免部署原生 DLL。" },
    { cat: "docs", skia: "SKSwapChainPanel (WinUI 3)", morion: "WinUiSwapChainPanelPresenter", pkg: "Morion.Graphics.Views.Native", noteEn: "NativeAOT D3D11/DXGI Composition presenter via ISwapChainPanelNative; pair with MorionSurfaceController.", noteZh: "NativeAOT D3D11/DXGI 交換鏈呈現器（ISwapChainPanelNative），搭配 MorionSurfaceController 使用。" },
    { cat: "docs", skia: "(Built-in Charting)", morion: "PlotModel / MultiPlotModel / MorionWpfChartView", pkg: "Morion.Graphics.Charts*", noteEn: "30 plottables on FrameCanvas, LTTB decimation, PlotInteractionController, PNG/JPEG/SVG/CSV export & native/desktop views.", noteZh: "30 種圖表、LTTB 降採樣、互動控制器、PNG/JPEG/SVG/CSV 匯出與原生／桌面控制項。" }
  ];

  const RECIPES = [
    {
      id: "surface",
      tabEn: "1. Offscreen + PNG",
      tabZh: "1. 離屏繪圖與 PNG",
      titleEn: "Offscreen Canvas Rendering & PNG Export",
      titleZh: "離屏表面建立、繪製與 PNG 匯出",
      summaryEn: "Replace SKSurface + SKImageInfo + SKImage.Encode with GraphicsSurface.Create + FrameCanvas + SavePng.",
      summaryZh: "以 GraphicsSurface.Create 搭配 FrameCanvas 與 SavePng 取代繁瑣的 SKImageInfo、Snapshot 與編碼流。",
      before: `using SkiaSharp;

var info = new SKImageInfo(800, 450);
using var surface = SKSurface.Create(info);
SKCanvas canvas = surface.Canvas;

canvas.Clear(new SKColor(11, 14, 20));
using var paint = new SKPaint
{
    Color = new SKColor(6, 182, 212),
    IsAntialias = true
};
canvas.DrawRoundRect(
    new SKRect(40, 40, 760, 410), 16, 16, paint);

using SKImage snapshot = surface.Snapshot();
using SKData png = snapshot.Encode(SKEncodedImageFormat.Png, 100);
using FileStream fs = File.OpenWrite("out.png");
png.SaveTo(fs);`,
      after: `using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;

using var surface = GraphicsSurface.Create(800, 450, useHardware: true);
using (FrameCanvas canvas = surface.BeginFrame())
{
    canvas.Clear(Color.Rgb(11, 14, 20));
    canvas.FillRoundRect(
        new RectF(40f, 40f, 720f, 370f),
        radius: 16f,
        Color.Rgb(6, 182, 212));
}

surface.SavePng("out.png");`
    },
    {
      id: "scopes",
      tabEn: "2. Save/Restore → RAII",
      tabZh: "2. 狀態堆疊 → RAII",
      titleEn: "Save / Restore & Clipping → RAII using Scopes",
      titleZh: "Save / Restore 與裁切 → RAII using 作用域",
      summaryEn: "State restoration is compiler-enforced with zero heap allocations—no leaked Save() counts.",
      summaryZh: "由編譯器強制成對還原裁切、變換、透明度與離屏圖層，完全消除漏寫 Restore() 的錯誤。",
      before: `using SkiaSharp;

canvas.Save();
canvas.ClipRoundRect(new SKRoundRect(new SKRect(20, 20, 320, 220), 12, 12), antialias: true);
canvas.Translate(170, 120);
canvas.RotateDegrees(15);

using var layerPaint = new SKPaint { Color = SKColors.White.WithAlpha(200) };
canvas.SaveLayer(layerPaint);
using var fill = new SKPaint { Color = SKColors.DeepSkyBlue, IsAntialias = true };
canvas.DrawRect(new SKRect(-80, -40, 80, 40), fill);
canvas.Restore(); // restore layer
canvas.Restore(); // restore clip & matrix`,
      after: `using Morion.Graphics;
using Morion.Graphics.Drawing;

using (canvas.ClipRoundRect(new RoundRect(new RectF(20f, 20f, 300f, 200f), 12f)))
using (canvas.Translate(170f, 120f))
using (canvas.RotateDegrees(15f))
using (canvas.SaveLayer(paint: new LayerPaint { Opacity = 0.78f }))
{
    canvas.FillRect(
        new RectF(-80f, -40f, 160f, 80f),
        Color.Rgb(0, 191, 255));
} // auto-restores layer, rotation, translation, and clip`
    },
    {
      id: "paint",
      tabEn: "3. SKPaint Split",
      tabZh: "3. SKPaint 拆分",
      titleEn: "SKPaint Split into Brush, Stroke, TextStyle & Paint",
      titleZh: "將 SKPaint 拆分為 Brush、Stroke、TextStyle 與 Paint",
      summaryEn: "Use lightweight structs for fills, strokes, and text; reserve Paint for shaders, path effects, and filters.",
      summaryZh: "純色填滿、描邊與文字改用輕量值型別，僅於需要漸層 Shader、路徑特效或濾鏡時配置 Paint。",
      before: `using SkiaSharp;

using var fill = new SKPaint { Color = new SKColor(30, 41, 59), IsAntialias = true };
using var stroke = new SKPaint
{
    Color = new SKColor(56, 189, 248),
    Style = SKPaintStyle.Stroke,
    StrokeWidth = 3f,
    PathEffect = SKPathEffect.CreateDash([10f, 6f], 0f),
    IsAntialias = true
};
using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), 20f);
using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };

canvas.DrawRoundRect(new SKRect(20, 20, 320, 120), 10, 10, fill);
canvas.DrawRoundRect(new SKRect(20, 20, 320, 120), 10, 10, stroke);
canvas.DrawText("Hello", 40, 78, font, textPaint);`,
      after: `using Morion.Graphics;
using Morion.Graphics.Vectors;

var rect = new RectF(20f, 20f, 300f, 100f);
canvas.FillRoundRect(rect, 10f, Color.Rgb(30, 41, 59));

var path = new VectorPath();
path.AddRoundRect(rect, 10f);
canvas.DrawPath(path, new Paint
{
    Color = Color.Rgb(56, 189, 248),
    IsStroke = true,
    StrokeWidth = 3f,
    PathEffect = PathEffect.CreateDash([10f, 6f], 0f)
});

canvas.DrawText("Hello", new PointF(40f, 58f),
    new TextStyle("Segoe UI", 20f, Color.White));`
    },
    {
      id: "imaging",
      tabEn: "4. Decode, Resize & Blur",
      tabZh: "4. 解碼、縮放與模糊",
      titleEn: "Image Decode, Bicubic Resize & Gaussian Blur",
      titleZh: "影像解碼、雙三次縮放與高斯模糊濾鏡",
      summaryEn: "Use ImageCodec.TryDecode, ImageResizer.Resize with SamplingOptions, and ImageFilter.CreateBlur().Process().",
      summaryZh: "以 ImageCodec.TryDecode、ImageResizer.Resize（Catmull-Rom）與 ImageFilter.CreateBlur().Process() 一氣呵成。",
      before: `using SkiaSharp;

using SKBitmap bmp = SKBitmap.Decode("input.png");
using SKBitmap resized = bmp.Resize(
    new SKImageInfo(512, 512),
    new SKSamplingOptions(SKCubicResampler.CatmullRom));

using var surface = SKSurface.Create(new SKImageInfo(512, 512));
using var paint = new SKPaint
{
    ImageFilter = SKImageFilter.CreateBlur(6f, 6f)
};
surface.Canvas.DrawBitmap(resized, 0, 0, paint);

using SKData outData = surface.Snapshot().Encode(SKEncodedImageFormat.Webp, 85);
File.WriteAllBytes("blurred.webp", outData.ToArray());`,
      after: `using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

byte[] raw = File.ReadAllBytes("input.png");
if (ImageCodec.TryDecode(raw, out RgbaImage? img, out _))
{
    RgbaImage resized = ImageResizer.Resize(
        img, 512, 512, SamplingOptions.CatmullRom);

    RgbaImage blurred = ImageFilter.CreateBlur(6f, 6f).Process(resized);

    byte[] webp = ImageCodec.EncodeWebP(
        blurred, new CodecOptions(HardwareCodecMode.Auto, Quality: 85), out _);
    File.WriteAllBytes("blurred.webp", webp);
}`
    },
    {
      id: "sksl",
      tabEn: "5. SkSL Shader",
      tabZh: "5. SkSL 著色器",
      titleEn: "SKRuntimeEffect → RuntimeShader + GpuSkslExecutor",
      titleZh: "SKRuntimeEffect → RuntimeShader 與跨平台 GPU 執行",
      summaryEn: "Compile identical SkSL source and run on Windows HLSL, Linux/Android GLES3, or macOS Metal with automatic managed CPU fallback.",
      summaryZh: "沿用相同的 SkSL 原始碼，透過 GpuSkslExecutor 自動優先於 GPU 執行並在無硬體環境安全回退純託管 VM。",
      before: `using SkiaSharp;

const string sksl = """
    uniform float2 u_res;
    half4 main(float2 coord) {
        float2 uv = coord / u_res;
        return half4(uv.x, 0.72, uv.y, 1.0);
    }
    """;

using SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(sksl, out string? err);
var uniforms = new SKRuntimeEffectUniforms(effect) { ["u_res"] = new[] { 256f, 256f } };
using SKShader shader = effect.ToShader(uniforms);

using var surface = SKSurface.Create(new SKImageInfo(256, 256));
using var paint = new SKPaint { Shader = shader };
surface.Canvas.DrawRect(new SKRect(0, 0, 256, 256), paint);`,
      after: `using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

// Auto-registered via Morion.Graphics.SourceGen + RegisterIfUnset().

RuntimeShader shader = RuntimeShader.CompileSksl("""
    uniform float2 u_res;
    half4 main(float2 coord) {
        float2 uv = coord / u_res;
        return half4(uv.x, 0.72, uv.y, 1.0);
    }
    """).SetUniform("u_res", 256f, 256f);

GpuSkslExecutor.TryExecuteSksl(
    shader, 256, 256,
    out RgbaImage? img, out string backend, out bool usedGpu, out _,
    allowSoftwareFallback: true);`
    },
    {
      id: "pdf-wpf",
      tabEn: "6. PDF & WPF Control",
      tabZh: "6. PDF 與 WPF 控制項",
      titleEn: "PDF Document Export & WPF Control Migration",
      titleZh: "PDF 文件匯出與 WPF 控制項遷移",
      summaryEn: "Swap SKDocument.CreatePdf for PdfDocumentWriter and SkiaSharp SKElement for zero-dep MorionWpfView.",
      summaryZh: "以 PdfDocumentWriter 取代 SKDocument.CreatePdf，並以零相依 MorionWpfView 取代 SKElement。",
      before: `using SkiaSharp;
using SkiaSharp.Views.WPF;

// 1. PDF Export
using (var doc = SKDocument.CreatePdf("report.pdf"))
{
    SKCanvas page = doc.BeginPage(600, 400);
    page.Clear(SKColors.White);
    using var p = new SKPaint { Color = SKColors.SteelBlue };
    page.DrawRect(new SKRect(24, 24, 576, 104), p);
    doc.EndPage();
    doc.Close();
}

// 2. WPF Control
var view = new SKElement();
view.PaintSurface += (s, e) =>
{
    e.Surface.Canvas.Clear(SKColors.Black);
};`,
      after: `using Morion.Graphics;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Views.WindowsDesktop;

// 1. PDF Export (auto-commits page & closes on dispose)
using (var fs = File.Create("report.pdf"))
using (var pdf = new PdfDocumentWriter(fs, new DocumentMetadata("Report"), leaveOpen: false))
using (FrameCanvas page = pdf.BeginPage(600f, 400f))
{
    page.Clear(Color.White);
    page.FillRect(new RectF(24f, 24f, 552f, 80f), Color.Rgb(70, 130, 180));
}

// 2. WPF Control (live hardware/software switch)
var view = new MorionWpfView { UseHardware = true };
view.PaintSurface += canvas =>
{
    canvas.Clear(Color.Black);
};`
    }
  ];

  const CHECKLIST = [
    {
      num: "01",
      titleEn: "RAII using Scopes & Classic Save() / Restore()",
      titleZh: "RAII using 作用域與經典 Save() / Restore()",
      descEn: "Prefer <code>using (...)</code> scopes for <code>Clip</code>, <code>Transform</code>, <code>Opacity</code>, and <code>SaveLayer</code>; classic <code>Save()</code>/<code>Restore()</code>/<code>RestoreToCount()</code> checkpoints are also supported and interoperate safely.",
      descZh: "推薦將 <code>Clip</code>、<code>Transform</code>、<code>Opacity</code> 與 <code>SaveLayer</code> 放入 <code>using (...)</code> 自動還原；亦相容經典 <code>Save()</code>／<code>Restore()</code>／<code>RestoreToCount()</code> 檢查點並可安全混用。"
    },
    {
      num: "02",
      titleEn: "RectF(x, y, width, height) Coordinates",
      titleZh: "RectF 採 (x, y, width, height) 建構",
      descEn: "Unlike <code>SKRect(left, top, right, bottom)</code>, Morion <code>RectF</code> and <code>RectI</code> always take origin + size. Use <code>RectF.FromLtrb(l, t, r, b)</code> when migrating SkiaSharp coordinates directly.",
      descZh: "不同於 <code>SKRect(left, top, right, bottom)</code>，Morion <code>RectF</code>／<code>RectI</code> 統一使用起點與寬高；遷移時可直接改用 <code>RectF.FromLtrb(l, t, r, b)</code>。"
    },
    {
      num: "03",
      titleEn: "RgbaImage is Straight RGBA (Unpremultiplied)",
      titleZh: "RgbaImage 為未預乘 Straight RGBA",
      descEn: "<code>RgbaImage</code> stores straight RGBA8888; use <code>Pixmap</code> + <code>PixelConverter</code> when premultiplied or 16-bit/F16 buffers are needed.",
      descZh: "<code>RgbaImage</code> 預設儲存未預乘 RGBA8888；若需預乘、BGRA 或 16-bit/F16 緩衝請使用 <code>Pixmap</code>。"
    },
    {
      num: "04",
      titleEn: "Compile-Time Plugin Auto-Registration (RegisterIfUnset)",
      titleZh: "編譯期自動註冊外掛（RegisterIfUnset）",
      descEn: "PNG/JPEG/BMP/GIF/WebP/ICO/WBMP are built in; referencing <code>Codecs.{Av1,Hevc,Jxl,Dng,Psd}</code> or <code>Hardware</code> auto-registers via bundled <code>Morion.Graphics.SourceGen</code> without overwriting custom providers. Disable via <code>&lt;MorionAutoRegister&gt;false&lt;/MorionAutoRegister&gt;</code>.",
      descZh: "經典格式內建即用；參考 <code>Codecs.{Av1,Hevc,Jxl,Dng,Psd}</code> 或 <code>Hardware</code> 即透過內附 <code>Morion.Graphics.SourceGen</code> 以 <code>RegisterIfUnset()</code> 自動註冊（絕不覆寫自訂實作，可設 <code>&lt;MorionAutoRegister&gt;false&lt;/MorionAutoRegister&gt;</code> 關閉）。"
    },
    {
      num: "05",
      titleEn: "Zero Native DLLs (4.61 MB Total) & Live GPU Toggle",
      titleZh: "零原生 DLL（全套 4.61 MB）與即時 GPU 切換",
      descEn: "No <code>libSkiaSharp</code> native binaries to bundle—core DLL is <strong>2.20 MB</strong> (4.61 MB across all 15 pure-managed Release DLLs). Toggle <code>HardwareAcceleration.EnableHardwareRendering</code> / <code>EnableHardwareCodecs</code> anytime with CPU fallback.",
      descZh: "免打包任何 <code>libSkiaSharp</code> 原生動態庫，核心 DLL 僅 <strong>2.20 MB</strong>（全 15 套件共 4.61 MB）。執行期可隨時開關硬體渲染與編解碼並安全回退純軟體。"
    }
  ];

  // State
  let lang = resolveInitialLang();
  let activeLessonId = LESSONS[0].id;
  let activeMapCat = "all";
  let mapQuery = "";
  let activeRecipeId = RECIPES[0].id;

  function resolveInitialLang() {
    const params = new URLSearchParams(window.location.search);
    const q = params.get("lang");
    if (q === "zh-TW" || q === "en") return q;
    const saved = safeGetStorage("morion.lang");
    if (saved === "zh-TW" || saved === "en") return saved;
    return "en";
  }

  function safeGetStorage(key) {
    try { return window.localStorage.getItem(key); } catch { return null; }
  }

  function safeSetStorage(key, val) {
    try { window.localStorage.setItem(key, val); } catch { /* ignore file:// restrictions */ }
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const ico = document.getElementById("themeIcon");
    if (ico) ico.textContent = theme === "dark" ? "☀" : "☾";
    safeSetStorage("morion.theme", theme);
  }

  function t(key) {
    return (I18N[lang] && I18N[lang][key]) || I18N.en[key] || key;
  }

  function escapeHtml(str) {
    return str
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;");
  }

  function highlightCSharp(code) {
    const escaped = escapeHtml(code);
    const tokenRe = /(\/\/[^\n]*|"""[\s\S]*?"""|"(?:[^"\\]|\\.)*"|\b(?:using|var|new|true|false|out|in|ref|const|static|void|if|else|bool|byte|int|float|double|string|Console|File|Math|Enumerable|GraphicsSurface|FrameCanvas|CommandBuffer|PictureRecorder|RecordedPicture|HardwareAccelerationBootstrap|HardwareAcceleration|HardwareCapabilities|GpuSkslExecutor|SkslCrossCompiler|RuntimeShader|Shader|ImageCodec|ImageCodecReader|ImageHeaderInfo|ImageResizer|SamplingOptions|RgbaImage|Pixmap|PixmapInfo|PixelFormat|AlphaType|ColorSpace|CodecOptions|CodecExecutionInfo|HardwareCodecMode|ImageFormat|ImageFilter|ColorFilter|MaskFilter|Av1CodecBootstrap|HevcCodecBootstrap|JxlCodecBootstrap|DngCodecBootstrap|VideoReader|VideoFrame|VideoPixmapFrame|LottieAnimation|LottieRenderer|SvgDocument|SvgDocumentRenderer|PdfDocumentWriter|SvgDocumentWriter|XpsDocumentWriter|DocumentMetadata|IGraphicsDocument|FontRegistry|TextStyle|TextBlob|TextBlobBuilder|TextAlign|VectorPath|PathEffect|PathOps|PathOp|MorionWpfView|MorionWinFormsView|PlotModel|MultiPlotModel|PlotInteractionController|MorionWpfChartView|MorionWinFormsChartView|MorionWinUiChartView|PlotThemeKind|ColormapKind|Color|RectF|RectI|PointF|PointI|RoundRect|Transform2D|Brush|Stroke|Paint|LayerPaint|SKSurface|SKCanvas|SKPaint|SKColor|SKColors|SKRect|SKRoundRect|SKImageInfo|SKImage|SKData|SKBitmap|SKSamplingOptions|SKCubicResampler|SKImageFilter|SKPathEffect|SKFont|SKTypeface|SKRuntimeEffect|SKRuntimeEffectUniforms|SKShader|SKDocument|SKElement|SKEncodedImageFormat|SKPaintStyle|FileStream)\b|\b\d+(?:\.\d+)?f?\b)/g;

    const kwSet = new Set(["using", "var", "new", "true", "false", "out", "in", "ref", "const", "static", "void", "if", "else", "bool", "byte", "int", "float", "double", "string"]);
    return escaped.replace(tokenRe, (m) => {
      if (m.startsWith("//")) return `<span class="tok-cmt">${m}</span>`;
      if (m.startsWith('"')) return `<span class="tok-str">${m}</span>`;
      if (/^\d/.test(m)) return `<span class="tok-num">${m}</span>`;
      if (kwSet.has(m)) return `<span class="tok-kw">${m}</span>`;
      return `<span class="tok-type">${m}</span>`;
    });
  }

  function applyTranslations() {
    document.documentElement.lang = lang === "zh-TW" ? "zh-Hant" : "en";
    document.title = t("pageTitle");

    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const key = el.getAttribute("data-i18n");
      if (key) el.textContent = t(key);
    });

    document.querySelectorAll("[data-i18n-placeholder]").forEach((el) => {
      const key = el.getAttribute("data-i18n-placeholder");
      if (key) el.setAttribute("placeholder", t(key));
    });

    const langLabel = document.getElementById("langLabel");
    if (langLabel) langLabel.textContent = lang === "zh-TW" ? "English" : "繁體中文";

    const q = `?lang=${lang}`;
    const links = [
      ["brandHomeLink", `index.html${q}`],
      ["navOverview", `index.html${q}`],
      ["navTutorials", `tutorials.html${q}`],
      ["navBenchmarks", `benchmarks.html${q}`],
      ["navApi", `api.html${q}`],
      ["footerOverview", `index.html${q}`],
      ["footerBenchmarks", `benchmarks.html${q}`],
      ["footerApi", `api.html${q}`]
    ];
    links.forEach(([id, href]) => {
      const el = document.getElementById(id);
      if (el) el.setAttribute("href", href);
    });
  }

  function renderLessons() {
    const tabsEl = document.getElementById("lessonTabs");
    tabsEl.innerHTML = LESSONS.map((l) => {
      const label = lang === "zh-TW" ? l.tabZh : l.tabEn;
      const act = l.id === activeLessonId ? "active" : "";
      return `<button type="button" role="tab" aria-selected="${l.id === activeLessonId}" class="lesson-tab ${act}" data-lesson="${l.id}"><span class="lesson-step-num">${l.step}</span>${escapeHtml(label)}</button>`;
    }).join("");

    tabsEl.querySelectorAll(".lesson-tab").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeLessonId = btn.getAttribute("data-lesson") || LESSONS[0].id;
        renderLessons();
      });
    });

    const cur = LESSONS.find((l) => l.id === activeLessonId) || LESSONS[0];
    document.getElementById("lessonTitle").textContent = lang === "zh-TW" ? cur.titleZh : cur.titleEn;
    document.getElementById("lessonSummary").textContent = lang === "zh-TW" ? cur.summaryZh : cur.summaryEn;
    document.getElementById("lessonPkgs").innerHTML = cur.pkgs
      .map((p) => `<span class="pkg-pill-chip">${escapeHtml(p)}</span>`)
      .join("");

    const extraEl = document.getElementById("lessonExtra");
    if (cur.showPkgTable) {
      extraEl.innerHTML = `
        <div class="pkg-mini-wrap">
          <table class="pkg-mini-table">
            <thead>
              <tr>
                <th>${escapeHtml(t("pkgTbl.pkg"))}</th>
                <th>${escapeHtml(t("pkgTbl.size"))}</th>
                <th>${escapeHtml(t("pkgTbl.role"))}</th>
                <th>${escapeHtml(t("pkgTbl.bootstrap"))}</th>
              </tr>
            </thead>
            <tbody>
              ${PACKAGE_MATRIX.map((r) => `
                <tr>
                  <td><code>${escapeHtml(r.pkg)}</code></td>
                  <td><span class="pkg-tag-sm">${escapeHtml(r.size)}</span></td>
                  <td>${escapeHtml(lang === "zh-TW" ? r.zh : r.en)}</td>
                  <td><code>${escapeHtml(r.entry)}</code></td>
                </tr>`).join("")}
            </tbody>
          </table>
        </div>`;
    } else {
      extraEl.innerHTML = "";
    }

    document.getElementById("lessonCode").innerHTML = highlightCSharp(cur.code);

    const notes = lang === "zh-TW" ? cur.notesZh : cur.notesEn;
    document.getElementById("lessonNotes").innerHTML = notes
      .map((n) => `<div class="note-tile"><strong>${escapeHtml(n.title)}</strong><span>${n.text}</span></div>`)
      .join("");
  }

  function renderMapPills() {
    const host = document.getElementById("mapCategoryPills");
    host.innerHTML = MAP_CATEGORIES.map((c) => {
      const label = lang === "zh-TW" ? c.zh : c.en;
      const act = c.key === activeMapCat ? "active" : "";
      return `<button type="button" class="filter-pill ${act}" data-cat="${c.key}">${escapeHtml(label)}</button>`;
    }).join("");

    host.querySelectorAll(".filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeMapCat = btn.getAttribute("data-cat") || "all";
        renderMapPills();
        renderMapTable();
      });
    });
  }

  function renderMapTable() {
    const q = mapQuery.trim().toLowerCase();
    const catMap = Object.fromEntries(MAP_CATEGORIES.map((c) => [c.key, lang === "zh-TW" ? c.zh : c.en]));
    const rows = API_MAPPINGS.filter((r) => {
      if (activeMapCat !== "all" && r.cat !== activeMapCat) return false;
      if (!q) return true;
      const hay = [catMap[r.cat], r.skia, r.morion, r.pkg, r.noteEn, r.noteZh].join(" ").toLowerCase();
      return hay.includes(q);
    });

    document.getElementById("mapCount").textContent = `${rows.length} / ${API_MAPPINGS.length}`;
    const tbody = document.getElementById("mapTableBody");
    const empty = document.getElementById("mapEmpty");

    if (rows.length === 0) {
      tbody.innerHTML = "";
      empty.classList.remove("hidden");
      return;
    }

    empty.classList.add("hidden");
    tbody.innerHTML = rows.map((r) => `
      <tr>
        <td><span class="cat-badge">${escapeHtml(catMap[r.cat] || r.cat)}</span></td>
        <td><code class="skia-type">${escapeHtml(r.skia)}</code></td>
        <td><code class="morion-type">${escapeHtml(r.morion)}</code></td>
        <td><span class="pkg-tag-sm">${escapeHtml(r.pkg)}</span></td>
        <td>${escapeHtml(lang === "zh-TW" ? r.noteZh : r.noteEn)}</td>
      </tr>`).join("");
  }

  function renderRecipes() {
    const tabsEl = document.getElementById("recipeTabs");
    tabsEl.innerHTML = RECIPES.map((r) => {
      const label = lang === "zh-TW" ? r.tabZh : r.tabEn;
      const act = r.id === activeRecipeId ? "active" : "";
      return `<button type="button" role="tab" aria-selected="${r.id === activeRecipeId}" class="recipe-tab ${act}" data-recipe="${r.id}">${escapeHtml(label)}</button>`;
    }).join("");

    tabsEl.querySelectorAll(".recipe-tab").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeRecipeId = btn.getAttribute("data-recipe") || RECIPES[0].id;
        renderRecipes();
      });
    });

    const cur = RECIPES.find((r) => r.id === activeRecipeId) || RECIPES[0];
    document.getElementById("recipeTitle").textContent = lang === "zh-TW" ? cur.titleZh : cur.titleEn;
    document.getElementById("recipeSummary").textContent = lang === "zh-TW" ? cur.summaryZh : cur.summaryEn;
    document.getElementById("recipeBeforeCode").innerHTML = highlightCSharp(cur.before);
    document.getElementById("recipeAfterCode").innerHTML = highlightCSharp(cur.after);
  }

  function renderChecklist() {
    const grid = document.getElementById("checklistGrid");
    grid.innerHTML = CHECKLIST.map((item) => `
      <article class="glass-card check-card">
        <div class="check-head">
          <span class="check-num">${item.num}</span>
          <h3>${escapeHtml(lang === "zh-TW" ? item.titleZh : item.titleEn)}</h3>
        </div>
        <p>${lang === "zh-TW" ? item.descZh : item.descEn}</p>
      </article>`).join("");
  }

  function copyText(text, btn) {
    const done = () => {
      if (!btn) return;
      const orig = btn.textContent;
      btn.textContent = t("common.copied");
      window.setTimeout(() => { btn.textContent = orig; }, 1400);
    };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(done).catch(() => fallbackCopy(text, done));
    } else {
      fallbackCopy(text, done);
    }
  }

  function fallbackCopy(text, done) {
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand("copy"); } catch { /* ignore */ }
    document.body.removeChild(ta);
    done();
  }

  function renderAll() {
    applyTranslations();
    renderLessons();
    renderMapPills();
    renderMapTable();
    renderRecipes();
    renderChecklist();
  }

  // Event bindings
  applyTheme(safeGetStorage("morion.theme") || "dark");

  document.getElementById("langToggle").addEventListener("click", () => {
    lang = lang === "zh-TW" ? "en" : "zh-TW";
    safeSetStorage("morion.lang", lang);
    try {
      const url = new URL(window.location.href);
      url.searchParams.set("lang", lang);
      window.history.replaceState({}, "", url.toString());
    } catch { /* ignore opaque file:// origin */ }
    renderAll();
  });

  document.getElementById("themeToggle").addEventListener("click", () => {
    const cur = document.documentElement.getAttribute("data-theme") || "dark";
    applyTheme(cur === "dark" ? "light" : "dark");
  });

  document.getElementById("copyLessonBtn").addEventListener("click", (e) => {
    const cur = LESSONS.find((l) => l.id === activeLessonId) || LESSONS[0];
    copyText(cur.code, e.currentTarget);
  });

  document.getElementById("copyBeforeBtn").addEventListener("click", (e) => {
    const cur = RECIPES.find((r) => r.id === activeRecipeId) || RECIPES[0];
    copyText(cur.before, e.currentTarget);
  });

  document.getElementById("copyAfterBtn").addEventListener("click", (e) => {
    const cur = RECIPES.find((r) => r.id === activeRecipeId) || RECIPES[0];
    copyText(cur.after, e.currentTarget);
  });

  const topMapSearch = document.getElementById("topMapSearch");
  const mapSearch = document.getElementById("mapSearch");
  function syncMapSearch(val) {
    mapQuery = val;
    if (topMapSearch.value !== val) topMapSearch.value = val;
    if (mapSearch.value !== val) mapSearch.value = val;
    renderMapTable();
  }
  topMapSearch.addEventListener("input", (e) => syncMapSearch(e.target.value));
  mapSearch.addEventListener("input", (e) => syncMapSearch(e.target.value));

  renderAll();
})();

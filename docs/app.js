(() => {
  "use strict";

  const I18N = {
    en: {
      pageTitle: "Morion Graphics v1.2.0 — Pure .NET 10 NativeAOT 2D Graphics Engine",
      "nav.packages": "Packages",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiDocs": "API Docs",
      "nav.gallery": "Showcase",
      "nav.searchPlaceholder": "Search codecs, SkSL, Charts...",
      "hero.eyebrow": "PURE .NET 10 NATIVEAOT · ZERO EXTERNAL DEPENDENCIES · BUILT WITH GEMINI NEON",
      "hero.title": "Pure .NET 10 2D Graphics Engine, Engineered from Silicon Up to Managed C#.",
      "hero.subtitle": "Modular 25-package SkiaSharp-class 2D engine: FrameCanvas, SkSL, next-gen codecs (AVIF/HEIF/JXL/DNG/PSD), OpenType, SVG, Lottie, PDF/SVG/XPS, Video, Charts (30 plottables), and toggleable GPU backends—all with pure-managed software fallbacks.",
      "hero.kpiVersion": "v1.2.0 · 5.44 MB DLLs",
      "hero.kpiDeps": "Zero Native/NuGet Deps",
      "hero.kpiTests": "Win 2,700+ · Linux 1,466/1,496 · Android 1,384/1,471 · 0 Fail",
      "hero.kpiAot": "Pure .NET 10 Ready",
      "hero.ctaTutorials": "Tutorials & Migration",
      "hero.ctaBenchmarks": "Benchmarks",
      "hero.ctaApi": "API Reference",
      "hero.ctaCookbook": "C# Quick Start",
      "hero.ctaReadme": "Open README",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "common.copyCode": "Copy C#",
      "whatsNew.title": "What's New in v1.2.0 (v1.1.1 → v1.2.0)",
      "whatsNew.subtitle": "Coordinated release with Morion.Graphics.CV expanding to 25 NuGet packages (5.44 MB total DLLs), improving zero-allocation SIMD performance, and fixing codec & edge-case bugs.",
      "packages.title": "Modular NuGet Architecture (25 Packages · v1.2.0)",
      "packages.subtitle": "All 25 pure-managed Release DLLs total 5.44 MB (core 2.36 MB) with zero native runtime binaries required.",
      "features.title": "SkiaSharp Feature Parity & Fallbacks",
      "features.subtitle": "Filter by subsystem or search codecs, charts, shaders, typography, video, or hardware backends.",
      "features.searchPlaceholder": "Filter rows...",
      "features.colCategory": "Category",
      "features.colCapability": "Capability",
      "features.colImpl": "Morion Graphics Implementation",
      "features.colFallback": "Fallback / Optimization",
      "features.noResults": "No matching capabilities found for the current filter.",
      "cookbook.title": "C# Developer Cookbook",
      "cookbook.subtitle": "Concise examples verified against Morion Graphics v1.2.0. See Tutorials for full guides & SkiaSharp migration.",
      "gallery.title": "Live Showcase Renderings",
      "gallery.subtitle": "Generated directly by Morion.Graphics.Showcase. Click any image to inspect full size.",
      "pack.title": "Build, Test & NuGet v1.2.0 Packaging",
      "pack.subtitle": "Build all 32 solution projects, run 2,700+ passing Windows tests (Linux 1,466 · Android 1,384, 0 failed), and pack all 25 v1.2.0 .nupkg / .snupkg artifacts.",
      "pack.commandsHeading": "CLI Workflow",
      "pack.outputsHeading": "Generated v1.2.0 Artifacts (25 Packages · artifacts/nupkg/)",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.tutorials": "Tutorials & Migration",
      "footer.benchmarks": "Benchmarks",
      "footer.api": "API Reference",
      "footer.readmeEn": "README (English)",
      "footer.readmeZh": "README (繁體中文)",
      "footer.license": "MITNC-1.0 License"
    },
    "zh-TW": {
      pageTitle: "Morion Graphics v1.2.0 — 純 .NET 10 NativeAOT 2D 圖形引擎",
      "nav.packages": "套件架構",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiDocs": "API 文件",
      "nav.gallery": "實機展示",
      "nav.searchPlaceholder": "搜尋解碼器、SkSL、圖表...",
      "hero.eyebrow": "純 .NET 10 NATIVEAOT · 零外部 NUGET 相依 · BUILT WITH GEMINI NEON",
      "hero.title": "從底層光柵至硬體著色器，全純託管打造的現代 2D 圖形引擎。",
      "hero.subtitle": "模組化 25 套件對標 SkiaSharp：2D 畫布、SkSL、次世代影像編解碼（AVIF/HEIF/JXL/DNG/PSD）、OpenType、SVG、Lottie、PDF/SVG/XPS、視訊串流、30 種互動式圖表與可開關跨平台 GPU 加速，皆內建純軟體回退。",
      "hero.kpiVersion": "v1.2.0 · 總計 5.44 MB DLL",
      "hero.kpiDeps": "零原生與第三方相依",
      "hero.kpiTests": "Win 2,700+ · Linux 1,466/1,496 · Android 1,384/1,471 · 0 失敗",
      "hero.kpiAot": "純 .NET 10 原生編譯",
      "hero.ctaTutorials": "教學與遷移指南",
      "hero.ctaBenchmarks": "效能與標準基準",
      "hero.ctaApi": "API 參考文件",
      "hero.ctaCookbook": "C# 快速範例",
      "hero.ctaReadme": "閱讀 README",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "common.copyCode": "複製 C# 碼",
      "whatsNew.title": "v1.2.0 更新項目說明（v1.1.1 → v1.2.0）",
      "whatsNew.subtitle": "配合 Morion.Graphics.CV 同步擴充至 25 個 NuGet 套件（Release DLL 總計 5.44 MB）、改進零配置 SIMD 效能並修復編解碼與邊緣 Bug。",
      "packages.title": "模組化 NuGet 套件架構（25 套件 · v1.2.0）",
      "packages.subtitle": "全部 25 個純託管 Release DLL 合計僅 5.44 MB（核心 2.36 MB），無需附帶任何原生動態庫。",
      "features.title": "SkiaSharp 功能對標與回退機制",
      "features.subtitle": "依分類篩選或搜尋渲染、圖表、編解碼、排版、視訊與硬體後端項目。",
      "features.searchPlaceholder": "篩選項目...",
      "features.colCategory": "分類",
      "features.colCapability": "功能項目",
      "features.colImpl": "Morion Graphics 實作",
      "features.colFallback": "回退／最佳化",
      "features.noResults": "找不到符合目前篩選條件的項目。",
      "cookbook.title": "C# 開發者實戰範例",
      "cookbook.subtitle": "精簡可執行範例，完整教學與 SkiaSharp 遷移對照請見「教學與遷移」頁面。",
      "gallery.title": "Showcase 實機渲染展示",
      "gallery.subtitle": "由 Morion.Graphics.Showcase 直接產出之 PNG 展示圖，點擊卡片可檢視原圖。",
      "pack.title": "建置、測試與 NuGet v1.2.0 打包指南",
      "pack.subtitle": "建置全部 32 個專案、執行跨平台測試（Win 2,700+ · Linux 1,466 · Android 1,384 通過，0 失敗），並打包 25 個 v1.2.0 .nupkg / .snupkg。",
      "pack.commandsHeading": "CLI 建置與打包指令",
      "pack.outputsHeading": "產出之 v1.2.0 套件檔案（25 套件 · artifacts/nupkg/）",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.tutorials": "教學與遷移",
      "footer.benchmarks": "效能基準",
      "footer.api": "API 參考文件",
      "footer.readmeEn": "README（英文版）",
      "footer.readmeZh": "README（繁體中文）",
      "footer.license": "MITNC-1.0 授權條款"
    }
  };

  const WHATS_NEW = [
    {
      titleEn: "1. Morion.Graphics.Charts (30 Plottables)",
      titleZh: "1. 新增 Morion.Graphics.Charts 圖表核心",
      badge: "NEW · 320.5 KB",
      descEn: "Pure-managed NativeAOT/WASM-ready charting library on FrameCanvas (unsafe=false): 30 plottables, LTTB/Min-Max envelope decimation for 1M+ points, MultiPlotModel linked grids, 6 palettes & 8 perceptual colormaps, UI-agnostic PlotInteractionController, and PNG/JPEG/SVG/CSV exporters.",
      descZh: "建構於 FrameCanvas 之純託管 NativeAOT/WASM 圖表核心（unsafe=false）：支援 30 種可繪圖表、百萬點 LTTB / Envelope 降採樣、MultiPlotModel 軸連動網格、6 組色票與 8 種感知色帶、UI 無關互動控制器與 PNG/JPEG/SVG/CSV 匯出。",
      tags: ["30 Plottables", "LTTB / 8 Colormaps", "unsafe=false"]
    },
    {
      titleEn: "2. Charts.Native & Charts.WindowsDesktop",
      titleZh: "2. Charts.Native 與 Charts.WindowsDesktop",
      badge: "NEW · UI Views",
      descEn: "Turnkey native & desktop chart controls built on Morion Views: WinUI 3 MorionWinUiChartView, Win32 HWND MorionWin32ChartPresenter, Android ANativeWindow MorionAndroidChartPresenter (13.0 KB, NativeAOT), plus WPF MorionWpfChartView & WinForms MorionWinFormsChartView (12.0 KB).",
      descZh: "原生與桌面圖表控制項：WinUI 3 MorionWinUiChartView、Win32 HWND MorionWin32ChartPresenter、Android ANativeWindow MorionAndroidChartPresenter（13.0 KB，NativeAOT），以及 WPF MorionWpfChartView 與 WinForms MorionWinFormsChartView（12.0 KB）。",
      tags: ["WinUI 3 / HWND / Android", "WPF / WinForms", "unsafe=false"]
    },
    {
      titleEn: "3. Portable Vector128<T> SIMD Pipeline",
      titleZh: "3. 全管線跨平台 Vector128<T> SIMD 加速",
      badge: "Cross-ISA SIMD",
      descEn: "Full-pipeline portable Vector128<T> hot paths (ARM64 NEON / WASM SIMD128 / SSE2–SSSE3) verified across 28 new cross-ISA test suites covering 2D rasterization, blending, gradients, typography, filters, resizers, PNG/JPEG/WebP/BMP/GIF, AV1/HEVC/JXL/DNG, and D2D1/D3D11 readback swizzle.",
      descZh: "針對 ARM64 NEON / WASM SIMD128 / SSE2–SSSE3 補齊全管線 Vector128<T> 熱路徑，並通過 28 份全新跨 ISA 測試套件驗證，涵蓋 2D 光柵、混合、漸層、字型、濾鏡、縮放器、經典與次世代編解碼及 D2D1/D3D11 回讀重排。",
      tags: ["ARM64 / WASM / SSE", "28 Test Suites", "Scalar Parity"]
    },
    {
      titleEn: "4. MorionExecutionOptions.MaxDegreeOfParallelism",
      titleZh: "4. 執行期單張影像平行度控制",
      badge: "Core API",
      descEn: "Added MorionExecutionOptions.MaxDegreeOfParallelism (defaults to Environment.ProcessorCount when unset or <= 0) with zero-allocation cached ParallelOptions for deterministic intra-image parallelism tuning.",
      descZh: "新增 MorionExecutionOptions.MaxDegreeOfParallelism 公開屬性（預設自動讀取 Environment.ProcessorCount），並快取 ParallelOptions 達成穩態零配置之平行度控制。",
      tags: ["Zero-Alloc Cache", "Auto Cores", "Deterministic"]
    }
  ];

  function renderWhatsNew() {
    const grid = document.getElementById("whatsNewGrid");
    if (!grid) return;
    grid.innerHTML = WHATS_NEW.map((item) => {
      const title = lang === "zh-TW" ? item.titleZh : item.titleEn;
      const desc = lang === "zh-TW" ? item.descZh : item.descEn;
      return '<article class="glass-card pkg-card"><div class="pkg-card-top"><h3 class="pkg-name">' + escapeHtml(title) + '</h3><span class="pkg-badge">' + escapeHtml(item.badge) + '</span></div><p class="pkg-summary">' + escapeHtml(desc) + '</p><div class="pkg-tags">' + item.tags.map((tag) => '<span class="tag-chip">' + escapeHtml(tag) + '</span>').join("") + '</div></article>';
    }).join("");
  }

  const PACKAGES = [
    {
      id: "Morion.Graphics",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "2.36 MB",
      dllBytes: 2305536,
      badge: "Core · AOT",
      descEn: "Core 2D rasterizer, FrameCanvas, Morion.Graphics.Layers, SkSL VM/transpiler, classic codecs, OpenType shaping, SVG DOM, UI host abstractions, and bundled Morion.Graphics.SourceGen compile-time auto-registration.",
      descZh: "2D 光柵核心、FrameCanvas、Morion.Graphics.Layers 多圖層引擎、SkSL、傳統編解碼、OpenType、SVG DOM、UI 畫布抽象層與內附 Morion.Graphics.SourceGen 編譯期外掛自動註冊產生器。",
      tagsEn: ["unsafe=false", "2.36 MB DLL", "NativeAOT"],
      tagsZh: ["unsafe=false", "2.36 MB DLL", "NativeAOT"]
    },
    {
      id: "Morion.Graphics.Codecs.Av1",
      tfm: "net10.0",
      unsafe: true,
      dllSize: "663.5 KB",
      dllBytes: 679424,
      badge: "Codec · AVIF",
      descEn: "Pure-managed AV1 Intra/Inter (8/10/12-bit, multi-tile parallel) AVIF still codec and av01 video track decoder (auto-registered via SourceGen + RegisterIfUnset).",
      descZh: "純託管 AV1 Intra/Inter（8/10/12-bit、多 Tile 平行）AVIF 靜態與 av01 視訊軌編解碼外掛（SourceGen + RegisterIfUnset 自動註冊）。",
      tagsEn: ["AVIF + av01", "663.5 KB DLL", "8/10/12-bit"],
      tagsZh: ["AVIF + av01", "663.5 KB DLL", "8/10/12-bit"]
    },
    {
      id: "Morion.Graphics.Codecs.Hevc",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "238.5 KB",
      dllBytes: 244224,
      badge: "Codec · HEIF",
      descEn: "Pure-managed H.265 / HEIF codec (8/10-bit Intra/Inter, grid/alpha, hvc1/hev1 tracks; auto-registered via SourceGen + RegisterIfUnset).",
      descZh: "純託管 H.265 / HEIF 外掛（8/10-bit、grid/alpha、hvc1/hev1 視訊軌，SourceGen + RegisterIfUnset 自動註冊）。",
      tagsEn: ["HEIC + hvc1", "238.5 KB DLL", "unsafe=false"],
      tagsZh: ["HEIC + hvc1", "238.5 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Codecs.Jxl",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "256.0 KB",
      dllBytes: 262144,
      badge: "Codec · JXL",
      descEn: "Pure-managed ISO/IEC 18181-1 JPEG XL Modular lossless & full VarDCT codec (auto-registered via SourceGen + RegisterIfUnset).",
      descZh: "純託管 ISO/IEC 18181-1 JPEG XL Modular 無損與多策略 VarDCT 編解碼（SourceGen + RegisterIfUnset 自動註冊）。",
      tagsEn: ["Modular + VarDCT", "256.0 KB DLL", "unsafe=false"],
      tagsZh: ["Modular + VarDCT", "256.0 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Codecs.Dng",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "63.5 KB",
      dllBytes: 65024,
      badge: "Codec · RAW",
      descEn: "Pure-managed Adobe DNG / TIFF-EP RAW codec (8–16bit, SOF3 Lossless JPEG, Bayer demosaic; auto-registered via SourceGen + RegisterIfUnset).",
      descZh: "純託管 Adobe DNG / TIFF-EP RAW 外掛（8–16bit、SOF3 無損 JPEG、Bayer 去馬賽克，SourceGen + RegisterIfUnset 自動註冊）。",
      tagsEn: ["DNG 1.4 RAW", "63.5 KB DLL", "unsafe=false"],
      tagsZh: ["DNG 1.4 RAW", "63.5 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Codecs.Psd",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "79.0 KB",
      dllBytes: 80896,
      badge: "Codec · PSD/PSB",
      descEn: "Pure-managed Adobe Photoshop PSD v1 / PSB v2 codec (1/8/16/32-bit float, CMYK/Lab/Indexed, 4 compressions, Unicode luni layers & layered encoder; auto-registered).",
      descZh: "純託管 Adobe Photoshop PSD v1 / PSB v2 編解碼外掛（1/8/16/32-bit Float、CMYK/Lab/Indexed、四種壓縮、Unicode 多圖層抽離合成與多圖層編碼，自動註冊）。",
      tagsEn: ["PSD v1 + PSB v2", "79.0 KB DLL", "unsafe=false"],
      tagsZh: ["PSD v1 + PSB v2", "79.0 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Lottie",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "95.5 KB",
      dllBytes: 97792,
      badge: "Animation",
      descEn: "Pure-managed Lottie vector animation engine with masks, track mattes, 3D camera/layers, and AE JS expressions.",
      descZh: "純託管 Lottie 動畫外掛：向量形狀、遮罩、Track Matte、3D 相機圖層與 AE JS 表達式。",
      tagsEn: ["3D + Expressions", "95.5 KB DLL", "unsafe=false"],
      tagsZh: ["3D + 表達式", "95.5 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Documents",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "131.0 KB",
      dllBytes: 134144,
      badge: "PDF/SVG/XPS",
      descEn: "Unified IGraphicsDocument vector export for PDF 1.7 (CJK font subsetting + native shading), SVG, and OpenXPS.",
      descZh: "統一 IGraphicsDocument 向量文件匯出：PDF 1.7（CJK 字型子集內嵌）、SVG 與功能對齊之 XPS。",
      tagsEn: ["PDF 1.7 / SVG / XPS", "131.0 KB DLL", "unsafe=false"],
      tagsZh: ["PDF 1.7 / SVG / XPS", "131.0 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Video",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "50.0 KB",
      dllBytes: 51200,
      badge: "Video I/O",
      descEn: "Pure-managed IVF / MP4 / AVIS container demuxers (>2GB streaming), keyframe seeking, and VideoReader.",
      descZh: "純託管 IVF / MP4 / AVIS 視訊解封裝（支援 >2GB 串流）、精確關鍵影格定位與 VideoReader。",
      tagsEn: ["IVF / MP4 / AVIS", "50.0 KB DLL", "unsafe=false"],
      tagsZh: ["IVF / MP4 / AVIS", "50.0 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Hardware",
      tfm: "net10.0",
      unsafe: true,
      dllSize: "490.0 KB",
      dllBytes: 501760,
      badge: "GPU · Codecs",
      descEn: "Toggleable GPU/codec acceleration (Windows D2D1/D3D11/WIC, Linux EGL/Vulkan/native libs, Android Vulkan 1.0 SDF/EGL/GLES3/NDK codecs, macOS Metal unverified on hardware) with CPU fallback (auto-registered via SourceGen + RegisterIfUnset).",
      descZh: "可即時開關 GPU／原生編解碼：Windows D2D1/D3D11/WIC、Linux EGL/Vulkan、Android Vulkan 1.0 SDF/EGL/GLES3/NDK、macOS Metal（未經實機驗證），皆自動軟體回退（SourceGen + RegisterIfUnset 自動註冊）。",
      tagsEn: ["D2D1 / Vulkan / GLES3", "490.0 KB DLL", "Live Toggle"],
      tagsZh: ["D2D1 / Vulkan / GLES3", "490.0 KB DLL", "即時切換"]
    },
    {
      id: "Morion.Graphics.Views.Native",
      tfm: "net10.0",
      unsafe: true,
      dllSize: "36.0 KB",
      dllBytes: 36864,
      badge: "Native · AOT",
      descEn: "NativeAOT-ready native window presenters (zero UI framework deps): WinUI 3 SwapChainPanel (D3D11/DXGI), Win32 HWND (GDI), and Android ANativeWindow.",
      descZh: "NativeAOT 原生視窗呈現器（零 UI 框架相依）：WinUI 3 SwapChainPanel（D3D11/DXGI）、Win32 HWND 與 Android ANativeWindow。",
      tagsEn: ["WinUI 3 / HWND / NDK", "36.0 KB DLL", "NativeAOT"],
      tagsZh: ["WinUI 3 / HWND / NDK", "36.0 KB DLL", "NativeAOT"]
    },
    {
      id: "Morion.Graphics.Views.WindowsDesktop",
      tfm: "net10.0-windows",
      unsafe: false,
      dllSize: "25.0 KB",
      dllBytes: 25600,
      badge: "WPF + WinForms",
      descEn: "Zero-dependency MorionWpfView (WPF) and MorionWinFormsView (WinForms) controls with live UseHardware switching.",
      descZh: "零第三方相依 WPF（MorionWpfView）與 WinForms（MorionWinFormsView）畫布控制項，支援即時軟硬體切換。",
      tagsEn: ["net10.0-windows", "25.0 KB DLL", "unsafe=false"],
      tagsZh: ["net10.0-windows", "25.0 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Charts",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "320.5 KB",
      dllBytes: 328192,
      badge: "Charts · AOT",
      descEn: "Pure-managed NativeAOT/WASM-ready charting library on FrameCanvas: 30 plottables, 8 perceptual colormaps, LTTB/envelope decimation, MultiPlotModel, UI-agnostic PlotInteractionController, and PNG/JPEG/SVG/CSV exporters.",
      descZh: "NativeAOT/WASM 相容之純託管圖表核心（建構於 FrameCanvas）：30 種可繪圖表、8 種感知色帶、LTTB/Envelope 降採樣、MultiPlotModel、互動控制器與 PNG/JPEG/SVG/CSV 匯出。",
      tagsEn: ["30 Plottables", "320.5 KB DLL", "unsafe=false"],
      tagsZh: ["30 種圖表", "320.5 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Charts.Native",
      tfm: "net10.0",
      unsafe: false,
      dllSize: "13.0 KB",
      dllBytes: 13312,
      badge: "Charts · Native",
      descEn: "NativeAOT-ready native window chart controls & presenters: WinUI 3 MorionWinUiChartView, Win32 HWND MorionWin32ChartPresenter, and Android ANativeWindow MorionAndroidChartPresenter.",
      descZh: "NativeAOT 原生視窗圖表控制項與呈現器：WinUI 3 MorionWinUiChartView、Win32 HWND MorionWin32ChartPresenter 與 Android ANativeWindow MorionAndroidChartPresenter。",
      tagsEn: ["WinUI 3 / HWND / NDK", "13.0 KB DLL", "unsafe=false"],
      tagsZh: ["WinUI 3 / HWND / NDK", "13.0 KB DLL", "unsafe=false"]
    },
    {
      id: "Morion.Graphics.Charts.WindowsDesktop",
      tfm: "net10.0-windows",
      unsafe: false,
      dllSize: "12.0 KB",
      dllBytes: 12288,
      badge: "Charts · Desktop",
      descEn: "Interactive WPF (MorionWpfChartView) and Windows Forms (MorionWinFormsChartView) chart controls built on Morion.Graphics.Charts.",
      descZh: "互動式 WPF（MorionWpfChartView）與 Windows Forms（MorionWinFormsChartView）圖表控制項。",
      tagsEn: ["net10.0-windows", "12.0 KB DLL", "unsafe=false"],
      tagsZh: ["net10.0-windows", "12.0 KB DLL", "unsafe=false"]
    }
  ];

  const CATEGORIES = [
    { key: "all", en: "All", zh: "全部" },
    { key: "rendering", en: "Rendering & Shaders", zh: "渲染與著色器" },
    { key: "imaging", en: "Imaging & Video", zh: "影像與視訊" },
    { key: "typography", en: "Typography", zh: "文字排版" },
    { key: "vectors", en: "Vectors, Lottie & Docs", zh: "向量、動畫與文件" },
    { key: "charts", en: "Charts & DataViz", zh: "圖表視覺化" },
    { key: "hardware", en: "Hardware & Fallbacks", zh: "硬體與回退" }
  ];

  const MATRIX_ROWS = [
    {
      cat: "rendering",
      capEn: "2D Canvas & RAII Scopes",
      capZh: "2D 畫布與 RAII 作用域",
      implEn: "<code>GraphicsSurface</code> + <code>FrameCanvas</code> (RAII scopes, classic <code>Save</code>/<code>Restore</code>, circle helpers, <code>SaveLayer</code>) &amp; <code>PictureRecorder</code> (2D BVH).",
      implZh: "<code>GraphicsSurface</code> 與 <code>FrameCanvas</code>（RAII 作用域、經典 <code>Save</code>/<code>Restore</code>、圓形便利方法、<code>SaveLayer</code>）及 <code>PictureRecorder</code>（2D BVH）。",
      fbEn: "Pooled <code>CommandBuffer</code>; fixed-point SrcOver fast paths.",
      fbZh: "池化 <code>CommandBuffer</code> 與定點 SrcOver 快速路徑。"
    },
    {
      cat: "rendering",
      capEn: "Multi-Layer Compositing (Layers)",
      capZh: "非破壞多圖層合成（Layers）",
      implEn: "<code>Morion.Graphics.Layers</code>: <code>LayeredDocument</code>, Raster/Vector/Text/Fill/Adjustment/Group layers, masks, effects, brush editing, undo history &amp; <code>.mld</code> serialization.",
      implZh: "<code>Morion.Graphics.Layers</code>：<code>LayeredDocument</code>、6 種圖層型別、遮罩、特效、調整圖層、筆刷編輯、復原歷史與 <code>.mld</code> 序列化。",
      fbEn: "Zero-GC <code>LayerCompositor.CompositeInto</code> fast blend paths.",
      fbZh: "零 GC <code>LayerCompositor.CompositeInto</code> 快速混合路徑。"
    },
    {
      cat: "rendering",
      capEn: "SkSL Shaders & Filters",
      capZh: "SkSL 著色器與濾鏡",
      implEn: "<code>RuntimeShader</code>, <code>SkslCrossCompiler</code> (HLSL/MSL/GLES/Vulkan), 29 <code>BlendMode</code>s, <code>ImageFilter</code>, <code>ColorFilter</code>, <code>MaskFilter</code>.",
      implZh: "<code>RuntimeShader</code>、跨平台 <code>SkslCrossCompiler</code>、29 種 <code>BlendMode</code> 與完整影像/色彩/遮罩濾鏡。",
      fbEn: "<code>GpuSkslExecutor</code> auto-falls back to pooled CPU VM.",
      fbZh: "無 GPU 或含 <code>child.eval</code> 時自動回退純託管 SkSL VM。"
    },
    {
      cat: "imaging",
      capEn: "Classic Codecs & Streaming I/O",
      capZh: "傳統影像格式與串流讀取",
      implEn: "PNG/APNG (8/16-bit), JPEG (SOF2/CMYK), WebP (VP8+VP8L+ANIM), BMP, GIF, ICO, WBMP, <code>ImageCodecReader</code> &amp; <code>Pixmap</code> (13 formats).",
      implZh: "PNG/APNG、JPEG、WebP（VP8+VP8L+動畫）、BMP/GIF/ICO/WBMP、<code>ImageCodecReader</code> 與 13 格式 <code>Pixmap</code>。",
      fbEn: "Zero-GC <code>ResizeInto</code> / <code>TryDecodeInto</code>, <code>TryReadHeader</code>, JPEG DCT scaling, SIMD alpha scan.",
      fbZh: "零 GC <code>ResizeInto</code>／<code>TryDecodeInto</code>、零解碼標頭查詢、JPEG DCT 縮放與 SIMD Alpha 加速。"
    },
    {
      cat: "imaging",
      capEn: "Next-Gen, RAW & Layered Codecs",
      capZh: "次世代、RAW 與多圖層編解碼外掛",
      implEn: "Pluggable <code>Codecs.Av1</code> (AVIF), <code>Codecs.Hevc</code> (HEIF/H.265), <code>Codecs.Jxl</code> (Modular+VarDCT), <code>Codecs.Dng</code> (RAW), <code>Codecs.Psd</code> (PSD/PSB), <code>VideoReader</code>.",
      implZh: "獨立外掛 <code>Av1</code>、<code>Hevc</code>、<code>Jxl</code>、<code>Dng</code>、<code>Psd</code>（Photoshop 多圖層）與 <code>VideoReader</code>（零配置串流）。",
      fbEn: "Compile-time <code>SourceGen</code> + <code>RegisterIfUnset()</code>; zero native codec deps.",
      fbZh: "編譯期 <code>SourceGen</code> + <code>RegisterIfUnset()</code> 自動註冊，零原生編解碼相依。"
    },
    {
      cat: "typography",
      capEn: "OpenType Shaping & Color Fonts",
      capZh: "OpenType 全語系排版與彩色字型",
      implEn: "TrueType/CFF/WOFF2/Variable Fonts, <code>GSUB</code>/<code>GPOS</code>, UAX #9 BiDi, Arabic/Indic/SEA shaping, <code>COLR</code> v0/v1, <code>TextBlob</code>.",
      implZh: "TrueType/CFF/WOFF2/可變字型、<code>GSUB</code>/<code>GPOS</code>、BiDi、複雜語系、彩色字型與 <code>TextBlob</code>。",
      fbEn: "Pure-managed 8× sub-scanline AA rasterizer &amp; CJK PDF/XPS subsetting.",
      fbZh: "純託管 8× 子掃描線反鋸齒與自動 CJK PDF/XPS 字型子集嵌入。"
    },
    {
      cat: "vectors",
      capEn: "Vectors, SVG DOM & Lottie 3D",
      capZh: "向量路徑、SVG DOM 與 Lottie 3D",
      implEn: "<code>VectorPath</code>, <code>PathOps</code> booleans, 9 <code>PathEffect</code>s, <code>Region</code>, <code>QrCodeEncoder</code>, XXE-safe <code>SvgDocument</code>, <code>LottieAnimation</code>.",
      implZh: "<code>VectorPath</code>、<code>PathOps</code> 布林、9 種路徑特效、<code>Region</code>、QR、XXE 安全 <code>SvgDocument</code> 與 <code>LottieAnimation</code>。",
      fbEn: "Lottie expression step guard (<code>MaxSteps</code>) falls back to keyframes.",
      fbZh: "Lottie 內建步數保護（<code>MaxSteps</code>），無窮迴圈安全降級。"
    },
    {
      cat: "vectors",
      capEn: "PDF 1.7 / SVG / XPS Export",
      capZh: "PDF 1.7 / SVG / XPS 文件匯出",
      implEn: "<code>PdfDocumentWriter</code>, <code>SvgDocumentWriter</code>, and <code>XpsDocumentWriter</code> sharing <code>IGraphicsDocument</code>.",
      implZh: "<code>PdfDocumentWriter</code>、<code>SvgDocumentWriter</code> 與 <code>XpsDocumentWriter</code> 共用 <code>IGraphicsDocument</code>。",
      fbEn: "Reuse one <code>FrameCanvas</code> routine for screen &amp; vector documents.",
      fbZh: "同一份 <code>FrameCanvas</code> 繪圖碼即可同時輸出畫面與向量文件。"
    },
    {
      cat: "charts",
      capEn: "Scientific, Financial & Dashboard Charts",
      capZh: "科學、金融與儀表板圖表",
      implEn: "<code>Morion.Graphics.Charts</code>: 30 plottables on <code>FrameCanvas</code>, <code>MultiPlotModel</code>, 6 palettes &amp; 8 colormaps, <code>PlotInteractionController</code>, PNG/JPEG/SVG/CSV export; plus <code>Charts.Native</code> &amp; <code>Charts.WindowsDesktop</code>.",
      implZh: "<code>Morion.Graphics.Charts</code>：30 種圖表（繪製於 <code>FrameCanvas</code>）、<code>MultiPlotModel</code>、6 組色票與 8 種色帶、互動控制器與 PNG/JPEG/SVG/CSV 匯出；並附 <code>Charts.Native</code> 與 <code>Charts.WindowsDesktop</code>。",
      fbEn: "LTTB &amp; Min/Max envelope decimation for 1M+ points; pure managed <code>unsafe = false</code>.",
      fbZh: "百萬點 LTTB 與 Min/Max Envelope 降採樣；純託管 <code>unsafe = false</code>。"
    },
    {
      cat: "hardware",
      capEn: "Cross-Platform GPU & Desktop Views",
      capZh: "跨平台 GPU 加速與桌面控制項",
      implEn: "Windows D2D1/D3D11/WIC, Linux EGL/Vulkan 1.0 SDF, Android Vulkan 1.0 SDF/EGL/GLES3/NDK (verified API 35 &amp; 36 emulators), macOS Metal (unverified on hardware), <code>MorionWpfView</code> &amp; <code>MorionWinFormsView</code>.",
      implZh: "Windows D2D1/D3D11/WIC、Linux EGL/Vulkan 1.0 SDF、Android Vulkan 1.0 SDF/EGL/GLES3/NDK（已驗證 API 35／36 模擬器）、macOS Metal（未經實機驗證）與 WPF/WinForms 控制項。",
      fbEn: "Honest <code>UsedGpu</code> reporting; automatic fallback to <code>Morion.Graphics.Software</code>.",
      fbZh: "誠實回報 <code>UsedGpu</code>，硬體不可用或關閉時自動回退純軟體。"
    }
  ];

  const COOKBOOK = [
    {
      id: "canvas",
      labelEn: "FrameCanvas",
      labelZh: "FrameCanvas 繪圖",
      titleEn: "2D Surface & Toggleable Hardware Acceleration",
      titleZh: "2D 繪圖表面與安全軟硬體切換",
      captionEn: "Auto-registered via SourceGen + RegisterIfUnset(); falls back safely to SoftwareGraphicsBackend when GPU is disabled or unavailable.",
      captionZh: "透過 SourceGen + RegisterIfUnset() 編譯期自動註冊，無 GPU 環境或停用時自動回退純軟體光柵引擎。",
      code: `using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

// Auto-registered at compile time via Morion.Graphics.SourceGen + RegisterIfUnset()

using GraphicsSurface surface = GraphicsSurface.Create(800, 450, useHardware: true);
using (FrameCanvas canvas = surface.BeginFrame())
{
    canvas.Clear(Color.Rgb(11, 14, 20));
    canvas.FillLinearGradient(
        new RectF(24f, 24f, 752f, 402f), 25f, 16f,
        [new(0f, Color.Rgb(14, 116, 144)), new(1f, Color.Rgb(15, 23, 42))]);
    canvas.StrokeRoundRect(new RectF(24f, 24f, 752f, 402f), 16f,
        new Stroke(Color.Rgb(56, 189, 248), 2f));
    canvas.DrawText("Morion Graphics v1.2.0", new RectF(48f, 185f, 704f, 48f),
        new TextStyle("Segoe UI", 28f, Color.White, Weight: 700, Align: TextAlign.Center));
}

surface.SavePng("hello.png");`
    },
    {
      id: "sksl",
      labelEn: "SkSL & GPU",
      labelZh: "SkSL 與 GPU",
      titleEn: "Cross-Platform SkSL Execution & Target Transpilation",
      titleZh: "跨平台 SkSL GPU 執行與 HLSL / MSL / GLSL 轉譯",
      captionEn: "Transpile SkSL and execute on GPU via GpuSkslExecutor with automatic CPU fallback.",
      captionZh: "轉譯 SkSL 並由 GpuSkslExecutor 優先於 GPU 執行，不支援時自動回退軟體 VM。",
      code: `using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();
RuntimeShader shader = RuntimeShader.CompileSksl("""
    uniform float2 u_res;
    half4 main(float2 coord) {
        float2 uv = coord / u_res;
        return half4(uv.x * 0.2, 0.72, uv.y, 1.0);
    }
    """).SetUniform("u_res", 256f, 256f);

SkslCrossCompiler.TryTranspile(shader, caps.PreferredSkslTarget, out string targetSrc, out _, out _);

if (GpuSkslExecutor.TryExecuteSksl(shader, 256, 256, out RgbaImage? img,
    out string backend, out bool usedGpu, out _, allowSoftwareFallback: true))
{
    Console.WriteLine($"Platform={caps.Platform}, Backend={backend}, UsedGpu={usedGpu}");
    File.WriteAllBytes("sksl.png", ImageCodec.EncodePng(img.Pixels, img.Width, img.Height));
}`
    },
    {
      id: "codecs",
      labelEn: "AVIF / HEIF / JXL / DNG",
      labelZh: "次世代影像外掛",
      titleEn: "Pure-Managed Next-Gen Codec Plugins & Subset Reading",
      titleZh: "純託管次世代編解碼外掛與局部裁切讀取",
      captionEn: "Referenced codec plugins auto-register at compile time via SourceGen + RegisterIfUnset() (zero reflection, NativeAOT-safe).",
      captionZh: "引用之編解碼外掛由 SourceGen + RegisterIfUnset() 於編譯期自動註冊，即可於 SoftwareOnly 模式純託管編解碼。",
      code: `using Morion.Graphics;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;

// Auto-registered at compile time via Morion.Graphics.SourceGen + RegisterIfUnset()

var swOnly = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 85);
byte[] dngBytes = ImageCodec.EncodeDng(sourceImage, swOnly, out _);
byte[] jxlBytes = ImageCodec.EncodeJxl(sourceImage, swOnly, out _);
byte[] avifBytes = ImageCodec.EncodeAvif(sourceImage, swOnly, out _);
byte[] heifBytes = ImageCodec.EncodeHeif(sourceImage, swOnly, out _);

if (ImageCodecReader.TryCreate(dngBytes, out ImageCodecReader? reader))
{
    using (reader)
        reader.TryGetPixels(out RgbaImage? tile, subset: new RectI(0, 0, 128, 128));
}`
    },
    {
      id: "lottie",
      labelEn: "Lottie 3D",
      labelZh: "Lottie 3D 動畫",
      titleEn: "Lottie 3D Camera Layers & After Effects JS Expressions",
      titleZh: "Lottie 3D 相機透視與 AE 表達式渲染",
      captionEn: "Evaluates $bm_rt expressions and 3D perspective camera projection in pure C#.",
      captionZh: "純託管直譯 $bm_rt 表達式並支援 3D 相機透視與畫家深度排序。",
      code: `using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;

LottieAnimation anim = LottieAnimation.Parse(File.ReadAllText("scene3d.json"));
RgbaImage frame30 = LottieRenderer.RenderFrameToImage(anim, frame: 30f, width: 320, height: 240);
File.WriteAllBytes("frame30.png", ImageCodec.EncodePng(frame30.Pixels, frame30.Width, frame30.Height));`
    },
    {
      id: "docs",
      labelEn: "PDF / SVG / XPS",
      labelZh: "PDF / SVG / XPS",
      titleEn: "Unified Vector Document Export",
      titleZh: "統一向量文件匯出",
      captionEn: "Reuse one FrameCanvas routine across PDF 1.7, SVG, and XPS.",
      captionZh: "共用同一份 FrameCanvas 繪圖程式碼即可輸出 PDF 1.7、SVG 與 XPS。",
      code: `using Morion.Graphics;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Typography;

static void DrawReportPage(IGraphicsDocument doc)
{
    using FrameCanvas c = doc.BeginPage(600f, 400f);
    c.Clear(Color.White);
    c.FillLinearGradient(new RectF(24f, 24f, 552f, 80f), 10f, 0f,
        [new(0f, Color.Rgb(14, 116, 144)), new(1f, Color.Rgb(56, 189, 248))]);
    c.DrawText("Morion Graphics Vector Export", new RectF(42f, 46f, 516f, 36f),
        new TextStyle("Microsoft JhengHei", 20f, Color.White, Weight: 700));
}

using (FileStream fs = File.Create("report.pdf"))
using (var pdf = new PdfDocumentWriter(fs, new DocumentMetadata("Report", "Morion.Graphics"), leaveOpen: false))
    DrawReportPage(pdf);`
    },
    {
      id: "charts",
      labelEn: "Charts (30)",
      labelZh: "圖表視覺化",
      titleEn: "Interactive Charting & Multi-Format Export",
      titleZh: "互動式圖表繪製與多格式匯出",
      captionEn: "Render 30 plottables directly on FrameCanvas, export PNG/JPEG/SVG/CSV, and host in WPF/WinForms/WinUI 3.",
      captionZh: "直接於 FrameCanvas 繪製 30 種圖表、匯出 PNG/JPEG/SVG/CSV，並內嵌至 WPF/WinForms/WinUI 3。",
      code: `using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.WindowsDesktop;

var plot = new PlotModel { Title = "Signal Telemetry" };
plot.Add.Signal(Enumerable.Range(0, 1000).Select(i => Math.Sin(i * 0.05)).ToArray(), label: "Ch 1");
plot.AutoScale();

plot.SavePng("chart.png", 800, 480);
string svg = plot.GetSvgText(800, 480);

// Host interactively in WPF (or MorionWinFormsChartView / MorionWinUiChartView)
var wpfChart = new MorionWpfChartView(plot);`
    },
    {
      id: "views",
      labelEn: "WPF / WinForms",
      labelZh: "WPF / WinForms",
      titleEn: "Zero-Dependency Desktop Canvas Controls",
      titleZh: "零相依 WPF 與 WinForms 畫布控制項",
      captionEn: "Host hardware/software canvases directly with live UseHardware switching.",
      captionZh: "於桌面專案直接使用 MorionWpfView 或 MorionWinFormsView 並即時切換軟硬體。",
      code: `using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Views.WindowsDesktop;

// Auto-registered at compile time via Morion.Graphics.SourceGen + RegisterIfUnset()

var wpfCanvas = new MorionWpfView { UseHardware = true };
wpfCanvas.PaintSurface += canvas =>
{
    canvas.Clear(Color.Rgb(14, 19, 28));
    canvas.FillRoundRect(new RectF(20f, 20f, 320f, 160f), 14f, Color.Rgb(6, 182, 212));
};`
    }
  ];

  const GALLERY_ITEMS = [
    {
      src: "assets/showcase/morion_features_showcase.png",
      titleEn: "SkiaSharp Feature Parity Board",
      titleZh: "SkiaSharp 功能對標看板",
      descEn: "SkSL loops/mat2, PathOps XOR, DrawVertices, Coons patch, SaveLayer blur, SVG DOM & Lottie.",
      descZh: "SkSL、PathOps 布林、頂點網格、Coons 曲面、SaveLayer 背景模糊、SVG 與 Lottie。"
    },
    {
      src: "assets/showcase/morion_gpu_showcase.png",
      titleEn: "GPU Acceleration & Codec Toggle",
      titleZh: "GPU 硬體繪圖與編解碼切換",
      descEn: "Direct2D/D3D11 surface paired with pure-managed AVIF, HEIF, JXL VarDCT, WebP & DNG.",
      descZh: "Direct2D/D3D11 GPU 表面結合純託管 AVIF、HEIF、JXL VarDCT、WebP 與 DNG 往返。"
    },
    {
      src: "assets/showcase/morion_hlsl_gpu.png",
      titleEn: "SkSL Cross-Compiled to HLSL",
      titleZh: "SkSL 轉譯至 D3D11 HLSL GPU",
      descEn: "Procedural SkSL transpiled via SkslCrossCompiler and executed on GPU with CPU fallback.",
      descZh: "SkSL 經 SkslCrossCompiler 轉譯為 HLSL 並於 GPU 執行，自動支援軟體回退。"
    },
    {
      src: "assets/showcase/studio.png",
      titleEn: "Studio Vector & Glass Pipeline",
      titleZh: "Studio 向量與毛玻璃管線",
      descEn: "Anti-aliased geometry, GlassStyle backdrop blur, dashed paths & multi-stop gradients.",
      descZh: "高精度向量幾何、GlassStyle 毛玻璃、虛線路徑與多階漸層。"
    },
    {
      src: "assets/showcase/typography.png",
      titleEn: "OpenType & BiDi Typography",
      titleZh: "OpenType 與 BiDi 雙向排版",
      descEn: "UAX #9 BiDi, CJK/Indic/Arabic shaping, COLR color glyphs, word-wrap & ellipsis.",
      descZh: "UAX #9 BiDi、多語字型回退、COLR 彩色字型、自動折行與省略號裁切。"
    },
    {
      src: "assets/showcase/effects_wall.png",
      titleEn: "ImageFilter & BlendMode Wall",
      titleZh: "濾鏡與混合模式特效牆",
      descEn: "Gaussian blur, drop shadows, convolution, morphology, displacement & 29 blend modes.",
      descZh: "高斯模糊、陰影、卷積、形態學、位移貼圖與 29 種混合模式。"
    }
  ];

  const PACK_COMMANDS = [
    { labelEn: "Build Solution (20 Projects, 0 Warnings)", labelZh: "建置解決方案（20 專案，0 警告）", cmd: "dotnet build .\\MorionGraphics.sln -c Release --nologo" },
    { labelEn: "Run Full Unit Tests (Win 2,700+ · Linux 1,466/1,496 · 0 Failed)", labelZh: "執行完整單元測試（Win 2,700+ · Linux 1,466/1,496 · 0 失敗）", cmd: "dotnet test .\\MorionGraphics.sln -c Release --no-build --nologo" },
    { labelEn: "Run Android Emulator Tests (API 35: 1,384/1,471 · API 36: 19/19 Integration)", labelZh: "執行 Android 模擬器測試（API 35：1,384/1,471 · API 36：19/19 整合）", cmd: "powershell -ExecutionPolicy Bypass -File .\\scripts\\Run-AndroidTests.ps1 -AvdName Morion_API35_Phone -GpuMode host" },
    { labelEn: "Run Fidelity & Conformance Gates (30/30 PASS · 135/135 Vectors)", labelZh: "執行保真度與公開標準閘門（30/30 通過 · 135/135 向量）", cmd: "dotnet run --project .\\benchmarks\\Morion.Graphics.Benchmarks\\Morion.Graphics.Benchmarks.csproj -c Release -- --fidelity" },
    { labelEn: "Generate Showcase Outputs", labelZh: "產生 Showcase 示範輸出", cmd: "dotnet run --project .\\samples\\Morion.Graphics.Showcase\\Morion.Graphics.Showcase.csproj -c Release -- .\\artifacts\\showcase" },
    { labelEn: "Pack All 25 NuGet Packages (v1.2.0)", labelZh: "打包全部 25 個 NuGet 套件（v1.2.0）", cmd: "dotnet pack .\\MorionGraphics.sln -c Release --no-build -o .\\artifacts\\nupkg --nologo" }
  ];

  // State
  let lang = resolveInitialLang();
  let activePkgId = "Morion.Graphics";
  let activeCategory = "all";
  let searchQuery = "";
  let activeTabId = "canvas";
  let lightboxIndex = -1;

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
    try { window.localStorage.setItem(key, val); } catch { /* ignore file:// storage restrictions */ }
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
    const tokenRe = /(\/\/[^\n]*|"""[\s\S]*?"""|"(?:[^"\\]|\\.)*"|\b(?:using|var|new|true|false|out|in|ref|const|static|void|if|else|bool|byte|int|float|string|Console|File|Math|GraphicsSurface|FrameCanvas|HardwareAccelerationBootstrap|HardwareAcceleration|HardwareCapabilities|GpuSkslExecutor|SkslCrossCompiler|RuntimeShader|ImageCodec|ImageCodecReader|RgbaImage|CodecOptions|HardwareCodecMode|Av1CodecBootstrap|HevcCodecBootstrap|JxlCodecBootstrap|DngCodecBootstrap|LottieAnimation|LottieRenderer|PdfDocumentWriter|DocumentMetadata|IGraphicsDocument|MorionWpfView|MorionWinFormsView|PlotModel|MultiPlotModel|PlotInteractionController|MorionWpfChartView|MorionWinFormsChartView|MorionWinUiChartView|PlotThemeKind|ColormapKind|Color|RectF|RectI|Stroke|TextStyle|TextAlign|FileStream)\b|\b\d+(?:\.\d+)?f?\b)/g;

    const kwSet = new Set(["using", "var", "new", "true", "false", "out", "in", "ref", "const", "static", "void", "if", "else", "bool", "byte", "int", "float", "string"]);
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

    const readmeLink = document.getElementById("readmeLink");
    if (readmeLink) readmeLink.setAttribute("href", lang === "zh-TW" ? "https://github.com/henry16574/MorionGraphics/blob/master/README.zh-TW.md" : "https://github.com/henry16574/MorionGraphics/blob/master/README.md");

    const q = `?lang=${lang}`;
    const pageLinks = [
      ["navTutorialsLink", `tutorials.html${q}`],
      ["heroTutorialsLink", `tutorials.html${q}`],
      ["footerTutorialsLink", `tutorials.html${q}`],
      ["navBenchmarksLink", `benchmarks.html${q}`],
      ["heroBenchmarksLink", `benchmarks.html${q}`],
      ["footerBenchmarksLink", `benchmarks.html${q}`],
      ["navApiLink", `api.html${q}`],
      ["heroApiLink", `api.html${q}`],
      ["footerApiLink", `api.html${q}`]
    ];
    pageLinks.forEach(([id, href]) => {
      const el = document.getElementById(id);
      if (el) el.setAttribute("href", href);
    });
  }

  function renderInstallWidget() {
    const pkg = PACKAGES.find((p) => p.id === activePkgId) || PACKAGES[0];
    document.querySelectorAll("#installTabs .install-tab").forEach((btn) => {
      const isAct = btn.getAttribute("data-pkg") === pkg.id;
      btn.classList.toggle("active", isAct);
      btn.setAttribute("aria-selected", String(isAct));
    });

    document.getElementById("pkgTfmChip").textContent = `TFM: ${pkg.tfm}`;
    document.getElementById("pkgUnsafeChip").textContent = `unsafe: ${pkg.unsafe}`;
    const sizeChip = document.getElementById("pkgSizeChip");
    if (sizeChip) sizeChip.textContent = `DLL: ${pkg.dllSize}`;
    document.getElementById("pkgInstallDesc").textContent = lang === "zh-TW" ? pkg.descZh : pkg.descEn;
    document.getElementById("cliCmdText").textContent = `dotnet add package ${pkg.id} --version 1.2.0`;
    document.getElementById("xmlCmdText").textContent = `<PackageReference Include="${pkg.id}" Version="1.2.0" />`;
  }

  function renderPackagesGrid() {
    const grid = document.getElementById("pkgCardsGrid");
    grid.innerHTML = PACKAGES.map((p) => {
      const desc = lang === "zh-TW" ? p.descZh : p.descEn;
      const tags = lang === "zh-TW" ? p.tagsZh : p.tagsEn;
      return `
        <article class="glass-card pkg-card">
          <div class="pkg-card-top">
            <h3 class="pkg-name">${escapeHtml(p.id)}</h3>
            <span class="pkg-badge">${escapeHtml(p.badge)}</span>
          </div>
          <p class="pkg-summary">${escapeHtml(desc)}</p>
          <div class="pkg-tags">
            ${tags.map((tag) => `<span class="tag-chip">${escapeHtml(tag)}</span>`).join("")}
          </div>
        </article>`;
    }).join("");
  }

  function renderCategoryPills() {
    const host = document.getElementById("categoryPills");
    host.innerHTML = CATEGORIES.map((c) => {
      const label = lang === "zh-TW" ? c.zh : c.en;
      const act = c.key === activeCategory ? "active" : "";
      return `<button type="button" class="filter-pill ${act}" data-cat="${c.key}">${escapeHtml(label)}</button>`;
    }).join("");

    host.querySelectorAll(".filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeCategory = btn.getAttribute("data-cat") || "all";
        renderCategoryPills();
        renderParityMatrix();
      });
    });
  }

  function renderParityMatrix() {
    const q = searchQuery.trim().toLowerCase();
    const catMap = Object.fromEntries(CATEGORIES.map((c) => [c.key, lang === "zh-TW" ? c.zh : c.en]));
    const filtered = MATRIX_ROWS.filter((row) => {
      if (activeCategory !== "all" && row.cat !== activeCategory) return false;
      if (!q) return true;
      const hay = [
        catMap[row.cat],
        row.capEn, row.capZh,
        row.implEn, row.implZh,
        row.fbEn, row.fbZh
      ].join(" ").toLowerCase();
      return hay.includes(q);
    });

    const tbody = document.getElementById("parityBody");
    const empty = document.getElementById("matrixEmpty");
    const count = document.getElementById("matrixCount");
    count.textContent = `${filtered.length} / ${MATRIX_ROWS.length}`;

    if (filtered.length === 0) {
      tbody.innerHTML = "";
      empty.classList.remove("hidden");
      return;
    }

    empty.classList.add("hidden");
    tbody.innerHTML = filtered.map((row) => {
      const cap = lang === "zh-TW" ? row.capZh : row.capEn;
      const impl = lang === "zh-TW" ? row.implZh : row.implEn;
      const fb = lang === "zh-TW" ? row.fbZh : row.fbEn;
      return `
        <tr>
          <td><span class="cat-badge">${escapeHtml(catMap[row.cat] || row.cat)}</span></td>
          <td><strong>${escapeHtml(cap)}</strong></td>
          <td>${impl}</td>
          <td>${fb}</td>
        </tr>`;
    }).join("");
  }

  function renderCookbook() {
    const tabsEl = document.getElementById("cookbookTabs");
    tabsEl.innerHTML = COOKBOOK.map((item) => {
      const label = lang === "zh-TW" ? item.labelZh : item.labelEn;
      const act = item.id === activeTabId ? "active" : "";
      return `<button type="button" role="tab" aria-selected="${item.id === activeTabId}" class="cookbook-tab ${act}" data-tab="${item.id}">${escapeHtml(label)}</button>`;
    }).join("");

    tabsEl.querySelectorAll(".cookbook-tab").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeTabId = btn.getAttribute("data-tab") || COOKBOOK[0].id;
        renderCookbook();
      });
    });

    const current = COOKBOOK.find((c) => c.id === activeTabId) || COOKBOOK[0];
    document.getElementById("cookbookTitle").textContent = lang === "zh-TW" ? current.titleZh : current.titleEn;
    document.getElementById("cookbookCaption").textContent = lang === "zh-TW" ? current.captionZh : current.captionEn;
    document.getElementById("cookbookCode").innerHTML = highlightCSharp(current.code);
  }

  function renderGallery() {
    const grid = document.getElementById("galleryGrid");
    grid.innerHTML = GALLERY_ITEMS.map((item, idx) => {
      const title = lang === "zh-TW" ? item.titleZh : item.titleEn;
      const desc = lang === "zh-TW" ? item.descZh : item.descEn;
      return `
        <article class="glass-card gallery-card" tabindex="0" data-gallery-idx="${idx}">
          <img src="${item.src}" alt="${escapeHtml(title)}" class="gallery-thumb" loading="lazy" />
          <div class="gallery-meta">
            <h3>${escapeHtml(title)}</h3>
            <p>${escapeHtml(desc)}</p>
          </div>
        </article>`;
    }).join("");

    grid.querySelectorAll(".gallery-card").forEach((card) => {
      const idx = Number(card.getAttribute("data-gallery-idx"));
      card.addEventListener("click", () => openLightbox(idx));
      card.addEventListener("keydown", (e) => {
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          openLightbox(idx);
        }
      });
    });
  }

  function renderPackSection() {
    const cmds = document.getElementById("packCommands");
    cmds.innerHTML = PACK_COMMANDS.map((c, idx) => `
      <div class="cmd-box">
        <div class="cmd-label">${escapeHtml(lang === "zh-TW" ? c.labelZh : c.labelEn)}</div>
        <div class="cmd-row">
          <code id="packCmd_${idx}">${escapeHtml(c.cmd)}</code>
          <button class="copy-btn" type="button" data-copy-target="packCmd_${idx}">${escapeHtml(t("common.copy"))}</button>
        </div>
      </div>`).join("");

    const list = document.getElementById("packArtifacts");
    list.innerHTML = PACKAGES.map((p) => `
      <li>
        <span>${escapeHtml(p.id)}.1.2.0.nupkg</span>
        <span class="artifact-tag">DLL ${escapeHtml(p.dllSize)} · .snupkg</span>
      </li>`).join("");
  }

  function openLightbox(idx) {
    lightboxIndex = (idx + GALLERY_ITEMS.length) % GALLERY_ITEMS.length;
    const item = GALLERY_ITEMS[lightboxIndex];
    document.getElementById("lbImg").src = item.src;
    document.getElementById("lbImg").alt = lang === "zh-TW" ? item.titleZh : item.titleEn;
    document.getElementById("lightboxTitle").textContent = lang === "zh-TW" ? item.titleZh : item.titleEn;
    document.getElementById("lightboxDesc").textContent = lang === "zh-TW" ? item.descZh : item.descEn;
    document.getElementById("lightbox").classList.remove("hidden");
  }

  function closeLightbox() {
    lightboxIndex = -1;
    document.getElementById("lightbox").classList.add("hidden");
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
    renderInstallWidget();
    renderWhatsNew();
    renderPackagesGrid();
    renderCategoryPills();
    renderParityMatrix();
    renderCookbook();
    renderGallery();
    renderPackSection();
    if (lightboxIndex >= 0) openLightbox(lightboxIndex);
  }

  // Event Bindings
  applyTheme(safeGetStorage("morion.theme") || "dark");

  document.getElementById("langToggle").addEventListener("click", () => {
    lang = lang === "zh-TW" ? "en" : "zh-TW";
    safeSetStorage("morion.lang", lang);
    try {
      const url = new URL(window.location.href);
      url.searchParams.set("lang", lang);
      window.history.replaceState({}, "", url.toString());
    } catch { /* ignore opaque file:// origin edge cases */ }
    renderAll();
  });

  document.getElementById("themeToggle").addEventListener("click", () => {
    const cur = document.documentElement.getAttribute("data-theme") || "dark";
    applyTheme(cur === "dark" ? "light" : "dark");
  });

  document.querySelectorAll("#installTabs .install-tab").forEach((btn) => {
    btn.addEventListener("click", () => {
      activePkgId = btn.getAttribute("data-pkg") || "Morion.Graphics";
      renderInstallWidget();
    });
  });

  document.body.addEventListener("click", (e) => {
    const btn = e.target.closest(".copy-btn");
    if (!btn) return;
    const targetId = btn.getAttribute("data-copy-target");
    const target = targetId ? document.getElementById(targetId) : null;
    if (target) copyText(target.textContent || "", btn);
  });

  document.getElementById("copyCodeBtn").addEventListener("click", (e) => {
    const cur = COOKBOOK.find((c) => c.id === activeTabId) || COOKBOOK[0];
    copyText(cur.code, e.currentTarget);
  });

  const globalSearch = document.getElementById("globalSearch");
  const matrixSearch = document.getElementById("matrixSearch");
  function syncSearch(val) {
    searchQuery = val;
    if (globalSearch.value !== val) globalSearch.value = val;
    if (matrixSearch.value !== val) matrixSearch.value = val;
    renderParityMatrix();
  }
  globalSearch.addEventListener("input", (e) => syncSearch(e.target.value));
  matrixSearch.addEventListener("input", (e) => syncSearch(e.target.value));

  document.getElementById("lbClose").addEventListener("click", closeLightbox);
  document.getElementById("lbPrev").addEventListener("click", () => openLightbox(lightboxIndex - 1));
  document.getElementById("lbNext").addEventListener("click", () => openLightbox(lightboxIndex + 1));
  document.getElementById("lightbox").addEventListener("click", (e) => {
    if (e.target.id === "lightbox") closeLightbox();
  });
  document.addEventListener("keydown", (e) => {
    if (lightboxIndex < 0) return;
    if (e.key === "Escape") closeLightbox();
    else if (e.key === "ArrowLeft") openLightbox(lightboxIndex - 1);
    else if (e.key === "ArrowRight") openLightbox(lightboxIndex + 1);
  });

  renderAll();
})();

(() => {
  "use strict";

  const DATA = window.MORION_API_DATA;
  if (!DATA) return;

  const NS_INFO = {
    "Morion.Graphics": {
      en: "Core geometry primitives, Color, Matrix3x3/Matrix4x4F, RoundRect, Brush, Stroke, and Paint.",
      zh: "核心幾何結構、Color、3×3/4×4 矩陣、圓角矩形、筆刷與 Paint 樣式。"
    },
    "Morion.Graphics.Charts": {
      en: "Chart enums, contracts, axis/marker/colormap options, and golden validation samples.",
      zh: "圖表列舉、契約定義、座標軸／標記／色帶選項與驗證樣本。"
    },
    "Morion.Graphics.Charts.Core": {
      en: "PlotModel, MultiPlotModel, axis manager & linking, LTTB/envelope decimation, PlottableAdder, and PlotInteractionController.",
      zh: "PlotModel、MultiPlotModel、座標軸與連動管理、LTTB/Envelope 降採樣、PlottableAdder 與互動控制器。"
    },
    "Morion.Graphics.Charts.Native": {
      en: "NativeAOT chart views & presenters: WinUI 3 MorionWinUiChartView, Win32 HWND, and Android ANativeWindow.",
      zh: "NativeAOT 原生視窗圖表控制項與呈現器：WinUI 3、Win32 HWND 與 Android ANativeWindow。"
    },
    "Morion.Graphics.Charts.Plottables": {
      en: "All 30 plottable types (Signal, Scatter, Bars, Candlestick, Heatmap, Pie, BoxPlot, Violin, Radar, Treemap, etc.).",
      zh: "全部 30 種可繪圖表型別（折線、散佈、長條、K 線、熱圖、圓餅、箱型、小提琴、雷達、矩形樹狀圖等）。"
    },
    "Morion.Graphics.Charts.Rendering": {
      en: "FrameCanvas chart renderer plus PNG/JPEG/SVG/CSV exporters.",
      zh: "FrameCanvas 圖表渲染器以及 PNG／JPEG／SVG／CSV 匯出器。"
    },
    "Morion.Graphics.Charts.Statistics": {
      en: "Statistical helpers & data generators (Histogram, BoxSummary, Gaussian KDE, Squarified Treemap).",
      zh: "統計分析與資料產生工具（直方圖、箱型摘要、高斯 KDE 與矩形樹狀佈局）。"
    },
    "Morion.Graphics.Charts.Styling": {
      en: "6 discrete series palettes, 8 continuous perceptual colormaps, and plot theme presets.",
      zh: "6 組離散系列色票、8 種連續感知色帶與圖表主題預設。"
    },
    "Morion.Graphics.Charts.WindowsDesktop": {
      en: "Zero-dependency interactive WPF (MorionWpfChartView) and WinForms (MorionWinFormsChartView) chart controls.",
      zh: "零相依 WPF（MorionWpfChartView）與 WinForms（MorionWinFormsChartView）互動圖表控制項。"
    },
    "Morion.Graphics.Codecs.Av1": {
      en: "Pure-managed AV1 / AVIF / AVIS image and video codec plugin with NativeAOT bootstrap.",
      zh: "純託管 AV1 / AVIF / AVIS 影像與視訊編解碼外掛及 NativeAOT 啟動註冊。"
    },
    "Morion.Graphics.Codecs.Dng": {
      en: "Pure-managed Adobe DNG / TIFF-EP RAW codec plugin and bootstrap registration.",
      zh: "純託管 Adobe DNG / TIFF-EP RAW 編解碼外掛與啟動註冊入口。"
    },
    "Morion.Graphics.Codecs.Dng.Core": {
      en: "Adobe DNG 1.4 Bayer CFA / LinearRaw encoder core.",
      zh: "Adobe DNG 1.4 Bayer CFA / LinearRaw 編碼核心。"
    },
    "Morion.Graphics.Codecs.Hevc": {
      en: "Pure-managed ITU-T H.265 / HEVC / HEIF image and video codec plugin.",
      zh: "純託管 ITU-T H.265 / HEVC / HEIF 影像與視訊編解碼外掛。"
    },
    "Morion.Graphics.Codecs.Jxl": {
      en: "Pure-managed ISO/IEC 18181-1 JPEG XL (Modular & VarDCT) codec plugin.",
      zh: "純託管 ISO/IEC 18181-1 JPEG XL（Modular 與 VarDCT）編解碼外掛。"
    },
    "Morion.Graphics.Codecs.Psd": {
      en: "Pure-managed Adobe Photoshop PSD v1 / PSB v2 1/8/16/32-bit codec, Unicode layer inspector/extractor, and layered encoder.",
      zh: "純託管 Adobe Photoshop PSD v1 / PSB v2 1/8/16/32-bit 編解碼外掛、Unicode 多圖層檢視抽離與多圖層編碼器。"
    },
    "Morion.Graphics.ColorManagement": {
      en: "HDR ColorF, wide-gamut ColorSpace (sRGB, Linear, Display P3, Rec.2020), and color matrices.",
      zh: "HDR ColorF、廣色域色彩空間（sRGB / Linear / Display P3 / Rec.2020）與色彩矩陣。"
    },
    "Morion.Graphics.Documents": {
      en: "Unified IGraphicsDocument vector writers for PDF 1.7, SVG, and OpenXPS.",
      zh: "統一 IGraphicsDocument 向量文件寫入器，支援 PDF 1.7、SVG 與 OpenXPS 輸出。"
    },
    "Morion.Graphics.Drawing": {
      en: "Reusable CommandBuffer, RAII FrameCanvas scopes, PictureRecorder, and BVH-culled RecordedPicture.",
      zh: "可重用 CommandBuffer、RAII FrameCanvas 作用域、繪圖錄製與 2D BVH 剔除。"
    },
    "Morion.Graphics.Effects": {
      en: "High-level raster image effect presets, masks, and compositing options.",
      zh: "高階點陣影像特效預設、形狀遮罩與合成處理選項。"
    },
    "Morion.Graphics.Filters": {
      en: "ColorFilter, BlurMaskFilter, and ImageFilter (blur, shadow, convolution, morphology).",
      zh: "色彩濾鏡、遮罩模糊與 ImageFilter（模糊、陰影、卷積、形態學）。"
    },
    "Morion.Graphics.Hardware": {
      en: "Runtime hardware toggles, capabilities detection, and Windows D2D1/D3D11/WIC providers.",
      zh: "全域硬體加速即時開關、能力探測與 Windows D2D1 / D3D11 / WIC 後端提供者。"
    },
    "Morion.Graphics.Hardware.CrossPlatform": {
      en: "Unified GpuSkslExecutor with CPU fallback plus Linux Vulkan/EGL/VA-API, Android Vulkan/EGL/GLES3/NDK, and macOS Metal (unverified on hardware) backends.",
      zh: "統一 GpuSkslExecutor（含軟體回退），以及 Linux Vulkan/EGL/VA-API、Android Vulkan/EGL/GLES3/NDK 與 macOS Metal（未經實機驗證）後端。"
    },
    "Morion.Graphics.Hardware.Video": {
      en: "Windows Direct3D 11 and Direct3D 12 hardware-accelerated AV1 video decoders.",
      zh: "Windows Direct3D 11 與 Direct3D 12 硬體加速 AV1 視訊解碼器。"
    },
    "Morion.Graphics.Imaging": {
      en: "ImageCodec facade, pure-managed classic codecs, ImageCodecReader, Pixmap, PixelConverter, and resizers.",
      zh: "ImageCodec 編解碼門面、純託管經典影像格式、漸進讀取、Pixmap 與影像縮放。"
    },
    "Morion.Graphics.Imaging.NextGen": {
      en: "ISO/IEC 14496-12 / 23008-12 ISOBMFF container parser/builder and grid helpers for AVIF/HEIF.",
      zh: "ISO/IEC 14496-12 / 23008-12 ISOBMFF 容器解析與封裝工具，支援 AVIF / HEIF 格狀拼貼。"
    },
    "Morion.Graphics.Layers": {
      en: "Non-destructive multi-layer document (LayeredDocument), masks, effects, adjustments, brush editing, undo history, .mld serialization, and zero-GC LayerCompositor.",
      zh: "非破壞多圖層文件（LayeredDocument）、遮罩、圖層特效、調整圖層、筆刷編輯、復原歷史、.mld 序列化與零 GC 合成器。"
    },
    "Morion.Graphics.Lottie": {
      en: "Pure-managed Lottie JSON parser, 3D camera/layer renderer, and After Effects JS expression engine.",
      zh: "純託管 Lottie JSON 動畫解析器、3D 相機與圖層渲染器及 AE JS 表達式引擎。"
    },
    "Morion.Graphics.Shaders": {
      en: "Gradient/noise/pattern shaders, RuntimeShader SkSL VM, and cross-platform SkslCrossCompiler.",
      zh: "漸層／噪點／貼圖著色器、RuntimeShader SkSL 引擎與跨平台 SkslCrossCompiler。"
    },
    "Morion.Graphics.Surface": {
      en: "GraphicsSurface facade, IGraphicsBackend abstraction, BlendMode, and SoftwareGraphicsBackend.",
      zh: "GraphicsSurface 繪圖表面門面、可抽換後端介面、混合模式與純軟體光柵核心。"
    },
    "Morion.Graphics.Typography": {
      en: "OpenType GDEF/GSUB/GPOS shaping, BiDi, WOFF2, font subsetting, and COLR/SVG color fonts.",
      zh: "OpenType 語境排版、BiDi 雙向排字、WOFF2、字型子集壓縮與彩色字型渲染。"
    },
    "Morion.Graphics.Vectors": {
      en: "VectorPath, PathOps booleans, PathEffects, Region, QrCodeEncoder, and XXE-safe SVG 1.1 DOM renderer.",
      zh: "VectorPath 向量路徑、PathOps 布林運算、路徑特效、Region、QR 編碼與 SVG 1.1 渲染。"
    },
    "Morion.Graphics.Video": {
      en: "Streaming VideoReader, IVF/MP4 demuxers, IvfWriter, and codec-decoupled playback pipeline.",
      zh: "串流 VideoReader、IVF/MP4 解封裝器、IvfWriter 與解耦式視訊播放管線。"
    },
    "Morion.Graphics.Views": {
      en: "Core UI surface host interface (IMorionSurfaceHost), DPI-aware MorionSurfaceController, MorionPixelLoupe regional magnifier, and MorionRenderLoop.",
      zh: "核心表面宿主介面（IMorionSurfaceHost）、DPI 感知控制器、MorionPixelLoupe 局部像素放大鏡與渲染迴圈。"
    },
    "Morion.Graphics.Views.Native": {
      en: "NativeAOT-ready turnkey MorionWinUiView and native presenters: WinUI 3 SwapChainPanel, Win32 HWND, and Android ANativeWindow.",
      zh: "NativeAOT 即插即用 MorionWinUiView 控制項與原生呈現器：WinUI 3 SwapChainPanel、Win32 HWND 與 Android ANativeWindow。"
    },
    "Morion.Graphics.Views.WindowsDesktop": {
      en: "Zero-dependency WPF (MorionWpfView) and Windows Forms (MorionWinFormsView) canvas controls.",
      zh: "零第三方相依 WPF（MorionWpfView）與 WinForms（MorionWinFormsView）畫布控制項。"
    }
  };

  const PKG_SHORT_LABELS = {
    "Morion.Graphics": "Core",
    "Morion.Graphics.Codecs.Av1": "Av1",
    "Morion.Graphics.Codecs.Hevc": "Hevc",
    "Morion.Graphics.Codecs.Jxl": "Jxl",
    "Morion.Graphics.Codecs.Dng": "Dng",
    "Morion.Graphics.Codecs.Psd": "Psd",
    "Morion.Graphics.Lottie": "Lottie",
    "Morion.Graphics.Documents": "Docs",
    "Morion.Graphics.Video": "Video",
    "Morion.Graphics.Hardware": "Hardware",
    "Morion.Graphics.Views.Native": "Native",
    "Morion.Graphics.Views.WindowsDesktop": "WinDesktop",
    "Morion.Graphics.Charts": "Charts",
    "Morion.Graphics.Charts.Native": "Charts.Native",
    "Morion.Graphics.Charts.WindowsDesktop": "Charts.Desktop"
  };

  const CORE_ENTRY_IDS = [
    "Morion.Graphics.Surface.GraphicsSurface",
    "Morion.Graphics.Drawing.FrameCanvas",
    "Morion.Graphics.Drawing.CommandBuffer",
    "Morion.Graphics.Layers.LayeredDocument",
    "Morion.Graphics.Layers.LayerCompositor",
    "Morion.Graphics.Shaders.RuntimeShader",
    "Morion.Graphics.Shaders.SkslCrossCompiler",
    "Morion.Graphics.Hardware.CrossPlatform.GpuSkslExecutor",
    "Morion.Graphics.Imaging.ImageCodec",
    "Morion.Graphics.Imaging.ImageCodecReader",
    "Morion.Graphics.Codecs.Av1.Av1CodecBootstrap",
    "Morion.Graphics.Codecs.Hevc.HevcCodecBootstrap",
    "Morion.Graphics.Codecs.Jxl.JxlCodecBootstrap",
    "Morion.Graphics.Codecs.Dng.DngCodecBootstrap",
    "Morion.Graphics.Codecs.Psd.PsdCodecBootstrap",
    "Morion.Graphics.Codecs.Psd.PsdCodec",
    "Morion.Graphics.Lottie.LottieAnimation",
    "Morion.Graphics.Lottie.LottieRenderer",
    "Morion.Graphics.Documents.PdfDocumentWriter",
    "Morion.Graphics.Documents.SvgDocumentWriter",
    "Morion.Graphics.Documents.XpsDocumentWriter",
    "Morion.Graphics.Video.VideoReader",
    "Morion.Graphics.Hardware.HardwareAcceleration",
    "Morion.Graphics.Hardware.HardwareAccelerationBootstrap",
    "Morion.Graphics.Views.MorionPixelLoupe",
    "Morion.Graphics.Views.Native.MorionWinUiView",
    "Morion.Graphics.Views.Native.WinUiSwapChainPanelPresenter",
    "Morion.Graphics.Views.WindowsDesktop.MorionWpfView",
    "Morion.Graphics.Views.WindowsDesktop.MorionWinFormsView",
    "Morion.Graphics.Charts.Core.PlotModel",
    "Morion.Graphics.Charts.Core.MultiPlotModel",
    "Morion.Graphics.Charts.Core.PlotInteractionController",
    "Morion.Graphics.Charts.Native.MorionWinUiChartView",
    "Morion.Graphics.Charts.WindowsDesktop.MorionWpfChartView",
    "Morion.Graphics.Charts.WindowsDesktop.MorionWinFormsChartView"
  ];

  const I18N = {
    en: {
      pageTitle: "API Reference — Morion Graphics v1.1.1",
      "nav.overview": "Overview",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiRef": "API Reference",
      "search.placeholder": "Search types, methods... (/)",
      "sidebar.filterPlaceholder": "Filter namespaces or types...",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.readmeEn": "README (EN)",
      "footer.readmeZh": "README (繁中)",
      "overview.title": "Morion Graphics API Reference",
      "overview.subtitle": "Auto-generated from compiled v1.1.1 Release assemblies and XML docs across all 15 pure-managed NuGet packages (zero native binaries required).",
      "overview.kpiPkg": "NuGet Packages",
      "overview.kpiNs": "Namespaces",
      "overview.kpiTypes": "Public Types",
      "overview.kpiMembers": "Public Members",
      "overview.kpiDll": "Total Release DLL",
      "overview.pkgHeading": "15 NuGet Packages & Release DLL Sizes",
      "overview.pkgNote": "Pure-managed Release DLL sizes on disk (zero native runtime binaries required). Click any package to filter the sidebar.",
      "overview.coreHeading": "Core & Plugin Entry Points",
      "overview.nsHeading": "Namespaces",
      "ns.types": "Types",
      "ns.typeCol": "Type",
      "ns.kindCol": "Kind",
      "ns.summaryCol": "Summary",
      "type.inherits": "Inherits:",
      "type.implements": "Implements:",
      "type.copyUsing": "Copy using",
      "type.copyDecl": "Copy Declaration",
      "type.memberFilter": "Filter members...",
      "sec.ctors": "Constructors",
      "sec.props": "Properties",
      "sec.methods": "Methods",
      "sec.events": "Events",
      "sec.fields": "Fields & Constants",
      "sec.enumValues": "Enum Members",
      "sec.all": "All",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "common.noSummary": "No XML summary provided.",
      "common.noMembers": "No matching members in this type.",
      "pkg.all": "All"
    },
    "zh-TW": {
      pageTitle: "API 文件 — Morion Graphics v1.1.1",
      "nav.overview": "總覽首頁",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiRef": "API 文件",
      "search.placeholder": "搜尋型別、方法、屬性... (/)",
      "sidebar.filterPlaceholder": "篩選命名空間或型別...",
      "footer.copy": "Copyright (c) 2026 Morion · MITNC-1.0 License",
      "footer.readmeEn": "README（英文）",
      "footer.readmeZh": "README（繁中）",
      "overview.title": "Morion Graphics API 參考文件",
      "overview.subtitle": "自 v1.1.1 Release 編譯組件與 XML 註解自動產生，涵蓋全 15 個純託管 NuGet 套件的公開型別、成員與 DLL 大小（零原生相依）。",
      "overview.kpiPkg": "NuGet 套件數",
      "overview.kpiNs": "命名空間數",
      "overview.kpiTypes": "公開型別數",
      "overview.kpiMembers": "公開成員總數",
      "overview.kpiDll": "Release DLL 總大小",
      "overview.pkgHeading": "15 個 NuGet 套件與 Release DLL 大小",
      "overview.pkgNote": "純託管 Release DLL 實際檔案大小（無須額外原生執行階段二進位檔）。點擊套件可篩選左側導覽。",
      "overview.coreHeading": "核心與外掛入口型別",
      "overview.nsHeading": "命名空間目錄",
      "ns.types": "個型別",
      "ns.typeCol": "型別名稱",
      "ns.kindCol": "類型",
      "ns.summaryCol": "說明摘要",
      "type.inherits": "繼承自：",
      "type.implements": "實作介面：",
      "type.copyUsing": "複製 using",
      "type.copyDecl": "複製宣告",
      "type.memberFilter": "篩選成員...",
      "sec.ctors": "建構函式",
      "sec.props": "屬性",
      "sec.methods": "方法",
      "sec.events": "事件",
      "sec.fields": "欄位與常數",
      "sec.enumValues": "列舉成員",
      "sec.all": "全部",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "common.noSummary": "（此項目沿用清楚命名簽章，尚無額外 XML 摘要。）",
      "common.noMembers": "目前篩選條件下沒有符合的成員。",
      "pkg.all": "全部"
    }
  };

  // Indexes
  const pkgMap = new Map();
  const typeMap = new Map();
  const nsMap = new Map();
  const pkgTypeGroups = new Map();
  let totalMembers = 0;
  let totalDllBytes = 0;

  for (const pkgObj of DATA.packages) {
    pkgMap.set(pkgObj.id, pkgObj);
    if (typeof pkgObj.dllBytes === "number" && Number.isFinite(pkgObj.dllBytes)) {
      totalDllBytes += pkgObj.dllBytes;
    }
  }

  for (const ty of DATA.types) {
    typeMap.set(ty.id, ty);
    if (!nsMap.has(ty.ns)) nsMap.set(ty.ns, []);
    nsMap.get(ty.ns).push(ty);

    if (!pkgTypeGroups.has(ty.pkg)) pkgTypeGroups.set(ty.pkg, new Map());
    const nsBucket = pkgTypeGroups.get(ty.pkg);
    if (!nsBucket.has(ty.ns)) nsBucket.set(ty.ns, []);
    nsBucket.get(ty.ns).push(ty);

    totalMembers += ty.ctors.length + ty.props.length + ty.methods.length + ty.events.length + ty.fields.length + ty.enumValues.length;
  }

  const searchIndex = [];
  for (const ty of DATA.types) {
    searchIndex.push({
      kindLabel: ty.kind,
      name: ty.name,
      sub: `${ty.ns} · ${ty.pkg}`,
      hash: `#${encodeURIComponent(ty.id)}`,
      hay: `${ty.name} ${ty.id} ${ty.ns} ${ty.pkg}`.toLowerCase()
    });

    const addMembers = (arr, label) => {
      for (const m of arr) {
        searchIndex.push({
          kindLabel: label,
          name: `${ty.name}.${m.name}`,
          sub: m.sig || `${ty.ns}`,
          hash: `#${encodeURIComponent(ty.id)}::${encodeURIComponent(m.name)}`,
          hay: `${ty.name}.${m.name} ${m.name}`.toLowerCase()
        });
      }
    };
    addMembers(ty.props, "Prop");
    addMembers(ty.methods, "Method");
    addMembers(ty.events, "Event");
    addMembers(ty.fields, "Field");
    addMembers(ty.enumValues, "Enum");
  }

  // State
  let lang = resolveInitialLang();
  let activePkgFilter = "all";
  let sidebarFilterText = "";
  let memberTab = "all";
  let memberSearchText = "";
  const openNamespaces = new Set([
    "Morion.Graphics::Morion.Graphics.Surface",
    "Morion.Graphics::Morion.Graphics.Drawing",
    "Morion.Graphics::Morion.Graphics.Imaging"
  ]);

  function resolveInitialLang() {
    const q = new URLSearchParams(window.location.search).get("lang");
    if (q === "zh-TW" || q === "en") return q;
    const saved = safeGetStorage("morion.lang");
    if (saved === "zh-TW" || saved === "en") return saved;
    return "en";
  }

  function safeGetStorage(key) {
    try { return window.localStorage.getItem(key); } catch { return null; }
  }

  function safeSetStorage(key, val) {
    try { window.localStorage.setItem(key, val); } catch { /* ignore */ }
  }

  function t(key) {
    return (I18N[lang] && I18N[lang][key]) || I18N.en[key] || key;
  }

  function formatBytes(bytes) {
    if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "—";
    if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
    if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${bytes} B`;
  }

  function formatExactBytes(bytes) {
    if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "";
    return `${bytes.toLocaleString("en-US")} bytes`;
  }

  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function getKindChar(kind) {
    if (kind === "interface") return { ch: "I", cls: "kind-i" };
    if (kind === "enum") return { ch: "E", cls: "kind-e" };
    if (kind === "delegate") return { ch: "D", cls: "kind-d" };
    if (kind.includes("struct")) return { ch: "S", cls: "kind-s" };
    return { ch: "C", cls: "kind-c" };
  }

  function formatXmlSummary(raw) {
    if (!raw) return `<span class="footer-muted">${escapeHtml(t("common.noSummary"))}</span>`;
    let out = escapeHtml(raw);
    out = out.replace(/\[\[([^|\]]+)\|([^\]]+)\]\]/g, (_, cref, label) => {
      const cleanCref = cref.includes(":") ? cref.slice(cref.indexOf(":") + 1) : cref;
      const paren = cleanCref.indexOf("(");
      const baseRef = paren >= 0 ? cleanCref.slice(0, paren) : cleanCref;
      if (typeMap.has(baseRef)) {
        return `<a class="cref-link" href="#${encodeURIComponent(baseRef)}">${escapeHtml(label)}</a>`;
      }
      const lastDot = baseRef.lastIndexOf(".");
      if (lastDot > 0) {
        const ownerType = baseRef.slice(0, lastDot);
        const memName = baseRef.slice(lastDot + 1);
        if (typeMap.has(ownerType)) {
          return `<a class="cref-link" href="#${encodeURIComponent(ownerType)}::${encodeURIComponent(memName)}">${escapeHtml(label)}</a>`;
        }
      }
      return `<code>${escapeHtml(label)}</code>`;
    });
    out = out.replace(/`([^`]+)`/g, (_, code) => `<code>${code}</code>`);
    return out;
  }

  // Build simple lookup from short type name -> full Morion type ID for signature cross-linking
  const shortNameToId = new Map();
  for (const ty of DATA.types) {
    const simple = ty.name.split("<")[0];
    if (!shortNameToId.has(simple)) shortNameToId.set(simple, ty.id);
    else shortNameToId.set(simple, null); // ambiguous short name
  }

  function formatSignatureHtml(sig) {
    const escaped = escapeHtml(sig);
    const kwSet = new Set(["public", "static", "sealed", "abstract", "readonly", "ref", "record", "class", "struct", "interface", "enum", "delegate", "event", "const", "virtual", "override", "in", "out", "params", "this", "get", "set", "init", "void", "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double", "decimal", "char", "string", "object", "nint", "nuint", "true", "false", "null", "default"]);
    const tokenRe = /("(?:[^"\\]|\\.)*"|\b[A-Za-z_][A-Za-z0-9_.]*\b|\b\d+(?:\.\d+)?f?\b)/g;
    return escaped.replace(tokenRe, (tok) => {
      if (tok.startsWith('"')) return `<span class="tok-str">${tok}</span>`;
      if (/^\d/.test(tok)) return `<span class="tok-num">${tok}</span>`;
      if (kwSet.has(tok)) return `<span class="tok-kw">${tok}</span>`;
      const id = shortNameToId.get(tok) || (typeMap.has(tok) ? tok : null);
      if (id) {
        return `<a class="sig-link" href="#${encodeURIComponent(id)}">${tok}</a>`;
      }
      return tok;
    });
  }

  function parseRoute() {
    const raw = (window.location.hash || "").replace(/^#/, "");
    if (!raw) return { view: "overview" };
    if (raw.startsWith("ns:")) {
      return { view: "ns", ns: decodeURIComponent(raw.slice(3)) };
    }
    const sep = raw.indexOf("::");
    if (sep >= 0) {
      return {
        view: "type",
        typeId: decodeURIComponent(raw.slice(0, sep)),
        member: decodeURIComponent(raw.slice(sep + 2))
      };
    }
    return { view: "type", typeId: decodeURIComponent(raw), member: null };
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const ico = document.getElementById("themeIcon");
    if (ico) ico.textContent = theme === "dark" ? "☀" : "☾";
    safeSetStorage("morion.theme", theme);
  }

  function setHref(id, href) {
    const el = document.getElementById(id);
    if (el) el.href = href;
  }

  function applyTranslations() {
    document.documentElement.lang = lang === "zh-TW" ? "zh-Hant" : "en";
    document.title = t("pageTitle");

    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const k = el.getAttribute("data-i18n");
      if (k) el.textContent = t(k);
    });
    document.querySelectorAll("[data-i18n-placeholder]").forEach((el) => {
      const k = el.getAttribute("data-i18n-placeholder");
      if (k) el.setAttribute("placeholder", t(k));
    });

    const langLabel = document.getElementById("langLabel");
    if (langLabel) langLabel.textContent = lang === "zh-TW" ? "English" : "繁體中文";

    const qSuffix = `?lang=${lang}`;
    setHref("overviewBrandLink", `index.html${qSuffix}`);
    setHref("navOverview", `index.html${qSuffix}`);
    setHref("navTutorials", `tutorials.html${qSuffix}`);
    setHref("navBenchmarks", `benchmarks.html${qSuffix}`);
    setHref("navApi", `api.html${qSuffix}`);
    setHref("footerOverview", `index.html${qSuffix}`);
    setHref("footerTutorials", `tutorials.html${qSuffix}`);
    setHref("footerBenchmarks", `benchmarks.html${qSuffix}`);
  }

  function getPkgShortLabel(pkgId) {
    if (PKG_SHORT_LABELS[pkgId]) return PKG_SHORT_LABELS[pkgId];
    return pkgId.replace(/^Morion\.Graphics\./, "");
  }

  function renderSidebarPills() {
    const host = document.getElementById("sidebarPkgPills");
    const pills = [
      {
        id: "all",
        label: t("pkg.all"),
        title: `${DATA.packages.length} packages · ${DATA.types.length} types · ${formatBytes(totalDllBytes)}`
      },
      ...DATA.packages.map((p) => ({
        id: p.id,
        label: getPkgShortLabel(p.id),
        title: `${p.id} · ${p.typeCount} ${t("ns.types")} · ${formatBytes(p.dllBytes)} (${formatExactBytes(p.dllBytes)})`
      }))
    ];

    host.innerHTML = pills.map((p) => {
      const act = activePkgFilter === p.id ? "active" : "";
      return `<button type="button" class="pkg-pill ${act}" data-pkg="${escapeHtml(p.id)}" title="${escapeHtml(p.title)}">${escapeHtml(p.label)}</button>`;
    }).join("");

    host.querySelectorAll(".pkg-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activePkgFilter = btn.getAttribute("data-pkg") || "all";
        renderSidebarPills();
        renderSidebarTree();
      });
    });
  }

  function renderSidebarTree() {
    const tree = document.getElementById("apiTree");
    const route = parseRoute();
    const filter = sidebarFilterText.trim().toLowerCase();

    if (route.view === "type" && typeMap.has(route.typeId)) {
      const ty = typeMap.get(route.typeId);
      openNamespaces.add(`${ty.pkg}::${ty.ns}`);
    } else if (route.view === "ns" && route.ns) {
      for (const pkgObj of DATA.packages) {
        const nsBucket = pkgTypeGroups.get(pkgObj.id);
        if (nsBucket && nsBucket.has(route.ns)) {
          openNamespaces.add(`${pkgObj.id}::${route.ns}`);
        }
      }
    }

    let html = "";
    for (const pkgObj of DATA.packages) {
      if (activePkgFilter !== "all" && pkgObj.id !== activePkgFilter) continue;
      const nsBucket = pkgTypeGroups.get(pkgObj.id);
      if (!nsBucket) continue;

      let pkgHtml = "";
      for (const [ns, types] of nsBucket.entries()) {
        const matchingTypes = filter
          ? types.filter((ty) => ty.name.toLowerCase().includes(filter) || ns.toLowerCase().includes(filter) || pkgObj.id.toLowerCase().includes(filter))
          : types;
        if (matchingTypes.length === 0) continue;

        const nsKey = `${pkgObj.id}::${ns}`;
        const isOpen = filter.length > 0 || activePkgFilter !== "all" || openNamespaces.has(nsKey);
        const isNsAct = route.view === "ns" && route.ns === ns;
        pkgHtml += `
          <div class="ns-group ${isOpen ? "open" : ""}" data-ns-key="${escapeHtml(nsKey)}">
            <button type="button" class="ns-toggle ${isNsAct ? "active" : ""}" data-ns-key-btn="${escapeHtml(nsKey)}">
              <span class="ns-toggle-left">
                <span class="ns-caret">▸</span>
                <span class="ns-name-txt" title="${escapeHtml(ns)}">${escapeHtml(ns)}</span>
              </span>
              <span class="ns-count">${matchingTypes.length}</span>
            </button>
            <div class="ns-types">
              ${matchingTypes.map((ty) => {
                const kb = getKindChar(ty.kind);
                const act = route.view === "type" && route.typeId === ty.id ? "active" : "";
                return `
                  <a class="type-link ${act}" href="#${encodeURIComponent(ty.id)}" title="${escapeHtml(ty.fullName)}">
                    <span class="kind-badge ${kb.cls}">${kb.ch}</span>
                    <span class="type-link-name">${escapeHtml(ty.name)}</span>
                  </a>`;
              }).join("")}
            </div>
          </div>`;
      }

      if (pkgHtml) {
        const sizeLabel = formatBytes(pkgObj.dllBytes);
        const sizeTitle = pkgObj.dllBytes ? `Release DLL: ${formatExactBytes(pkgObj.dllBytes)}` : pkgObj.id;
        html += `
          <div class="tree-pkg-header" title="${escapeHtml(sizeTitle)}">
            <span class="tree-pkg-name">${escapeHtml(pkgObj.id)}</span>
            <span class="tree-pkg-size">${escapeHtml(sizeLabel)}</span>
          </div>${pkgHtml}`;
      }
    }

    tree.innerHTML = html || `<div class="footer-muted" style="padding:12px;">${escapeHtml(t("common.noMembers"))}</div>`;

    tree.querySelectorAll(".ns-toggle").forEach((btn) => {
      btn.addEventListener("click", () => {
        const nsKey = btn.getAttribute("data-ns-key-btn");
        if (!nsKey) return;
        if (openNamespaces.has(nsKey)) openNamespaces.delete(nsKey);
        else openNamespaces.add(nsKey);
        const grp = btn.closest(".ns-group");
        if (grp) grp.classList.toggle("open", openNamespaces.has(nsKey));
      });
    });

    tree.querySelectorAll(".type-link").forEach((a) => {
      a.addEventListener("click", () => closeMobileSidebar());
    });
  }

  function renderOverview() {
    const content = document.getElementById("apiContent");

    const pkgCards = DATA.packages.map((p) => {
      const sizeStr = formatBytes(p.dllBytes);
      const exactStr = formatExactBytes(p.dllBytes);
      const isAct = activePkgFilter === p.id ? "active" : "";
      return `
        <button type="button" class="glass-card pkg-footprint-card ${isAct}" data-select-pkg="${escapeHtml(p.id)}" title="${escapeHtml(`${p.id} · ${exactStr}`)}">
          <div class="pkg-fp-top">
            <strong>${escapeHtml(p.id)}</strong>
            <span class="dll-size-pill">${escapeHtml(sizeStr)}</span>
          </div>
          <div class="pkg-fp-meta">
            <span>${p.typeCount} ${escapeHtml(t("ns.types"))}</span>
            <span class="pkg-fp-bytes">${escapeHtml(exactStr)}</span>
          </div>
        </button>`;
    }).join("");

    const coreCards = CORE_ENTRY_IDS.filter((id) => typeMap.has(id)).map((id) => {
      const ty = typeMap.get(id);
      const kb = getKindChar(ty.kind);
      return `
        <a class="glass-card quick-card" href="#${encodeURIComponent(ty.id)}">
          <div class="quick-card-top">
            <span class="kind-badge ${kb.cls}">${kb.ch}</span>
            <span>${escapeHtml(ty.name)}</span>
          </div>
          <p>${ty.summary ? escapeHtml(ty.summary.replace(/\[\[[^|\]]+\|([^\]]+)\]\]/g, "$1").replace(/`/g, "")) : escapeHtml(ty.ns)}</p>
        </a>`;
    }).join("");

    const nsCards = DATA.namespaces.map((ns) => {
      const count = (nsMap.get(ns) || []).length;
      const desc = NS_INFO[ns] ? (lang === "zh-TW" ? NS_INFO[ns].zh : NS_INFO[ns].en) : "";
      return `
        <a class="glass-card ns-card" href="#ns:${encodeURIComponent(ns)}">
          <div class="ns-card-head">
            <strong>${escapeHtml(ns)}</strong>
            <span class="api-pill">${count} ${escapeHtml(t("ns.types"))}</span>
          </div>
          <p>${escapeHtml(desc)}</p>
        </a>`;
    }).join("");

    content.innerHTML = `
      <div class="glass-card api-header-card">
        <div class="api-title-row">
          <div class="api-title-left">
            <h1 class="api-h1">${escapeHtml(t("overview.title"))}</h1>
            <span class="api-pill">v${escapeHtml(DATA.version || "1.1.1")} · Pure .NET 10</span>
          </div>
        </div>
        <p class="api-summary">${escapeHtml(t("overview.subtitle"))}</p>
      </div>

      <div class="api-kpi-grid">
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${DATA.packages.length}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiPkg"))}</span>
        </div>
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${DATA.namespaces.length}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiNs"))}</span>
        </div>
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${DATA.types.length}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiTypes"))}</span>
        </div>
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${totalMembers.toLocaleString("en-US")}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiMembers"))}</span>
        </div>
        <div class="kpi-card glass-subtle" title="${escapeHtml(`Total Release DLL size across all ${DATA.packages.length} packages: ${formatExactBytes(totalDllBytes)}`)}">
          <strong class="kpi-val">${escapeHtml(formatBytes(totalDllBytes))}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiDll"))}</span>
        </div>
      </div>

      <h2 class="api-section-h2">${escapeHtml(t("overview.pkgHeading"))}</h2>
      <p class="api-section-note">${escapeHtml(t("overview.pkgNote"))}</p>
      <div class="pkg-footprint-grid">${pkgCards}</div>

      <h2 class="api-section-h2">${escapeHtml(t("overview.coreHeading"))}</h2>
      <div class="quick-grid">${coreCards}</div>

      <h2 class="api-section-h2">${escapeHtml(t("overview.nsHeading"))}</h2>
      <div class="ns-grid">${nsCards}</div>
    `;

    content.querySelectorAll("[data-select-pkg]").forEach((btn) => {
      btn.addEventListener("click", () => {
        const pkgId = btn.getAttribute("data-select-pkg") || "all";
        activePkgFilter = activePkgFilter === pkgId ? "all" : pkgId;
        renderSidebarPills();
        renderSidebarTree();
        renderOverview();
      });
    });
  }

  function renderNamespaceView(ns) {
    const types = nsMap.get(ns) || [];
    const desc = NS_INFO[ns] ? (lang === "zh-TW" ? NS_INFO[ns].zh : NS_INFO[ns].en) : "";
    const pkgs = [...new Set(types.map((ty) => ty.pkg))];
    const pkgLabel = pkgs.length > 0 ? pkgs.join(", ") : "Morion.Graphics";
    const pkgBadgesHtml = pkgs.map((pkgId) => {
      const pObj = pkgMap.get(pkgId);
      const sz = pObj && pObj.dllBytes ? ` · ${formatBytes(pObj.dllBytes)}` : "";
      const title = pObj && pObj.dllBytes ? `Release DLL: ${formatExactBytes(pObj.dllBytes)}` : pkgId;
      return `<span class="meta-chip" title="${escapeHtml(title)}">${escapeHtml(pkgId)}${escapeHtml(sz)}</span>`;
    }).join("");
    const content = document.getElementById("apiContent");

    content.innerHTML = `
      <div class="breadcrumb">
        <a href="#">${escapeHtml(t("nav.apiRef"))}</a>
        <span>›</span>
        <span>${escapeHtml(pkgLabel)}</span>
        <span>›</span>
        <strong>${escapeHtml(ns)}</strong>
      </div>

      <div class="glass-card api-header-card">
        <div class="api-title-row">
          <div class="api-title-left">
            <h1 class="api-h1 api-mono-h1">${escapeHtml(ns)}</h1>
            <span class="api-pill">${types.length} ${escapeHtml(t("ns.types"))}</span>
            ${pkgBadgesHtml}
          </div>
          <button type="button" class="copy-btn" data-copy-raw="using ${escapeHtml(ns)};">${escapeHtml(t("type.copyUsing"))}</button>
        </div>
        <p class="api-summary">${escapeHtml(desc)}</p>
      </div>

      <div class="glass-card table-wrap">
        <table class="type-table">
          <thead>
            <tr>
              <th>${escapeHtml(t("ns.typeCol"))}</th>
              <th>${escapeHtml(t("ns.kindCol"))}</th>
              <th>${escapeHtml(t("ns.summaryCol"))}</th>
            </tr>
          </thead>
          <tbody>
            ${types.map((ty) => {
              const kb = getKindChar(ty.kind);
              return `
                <tr>
                  <td>
                    <a class="type-cell-link" href="#${encodeURIComponent(ty.id)}">
                      <span class="kind-badge ${kb.cls}">${kb.ch}</span>
                      <span>${escapeHtml(ty.name)}</span>
                    </a>
                  </td>
                  <td><span class="api-pill">${escapeHtml(ty.kind)}</span></td>
                  <td>${formatXmlSummary(ty.summary)}</td>
                </tr>`;
            }).join("")}
          </tbody>
        </table>
      </div>
    `;
  }

  function renderTypeView(typeId, focusMember) {
    const ty = typeMap.get(typeId);
    if (!ty) {
      renderOverview();
      return;
    }

    const content = document.getElementById("apiContent");
    const kb = getKindChar(ty.kind);
    const pkgObj = pkgMap.get(ty.pkg);
    const pkgSizeSuffix = pkgObj && pkgObj.dllBytes ? ` · ${formatBytes(pkgObj.dllBytes)}` : "";
    const pkgTitle = pkgObj && pkgObj.dllBytes ? `Release DLL: ${formatExactBytes(pkgObj.dllBytes)}` : ty.pkg;

    const sections = [
      { key: "ctors", label: t("sec.ctors"), items: ty.ctors },
      { key: "props", label: t("sec.props"), items: ty.props },
      { key: "methods", label: t("sec.methods"), items: ty.methods },
      { key: "events", label: t("sec.events"), items: ty.events },
      { key: "fields", label: t("sec.fields"), items: ty.fields },
      { key: "enumValues", label: t("sec.enumValues"), items: ty.enumValues }
    ].filter((s) => s.items.length > 0);

    const availableTabs = new Set(sections.map((s) => s.key));
    if (memberTab !== "all" && !availableTabs.has(memberTab)) memberTab = "all";

    let inheritHtml = "";
    if (ty.baseType || (ty.interfaces && ty.interfaces.length > 0)) {
      const basePart = ty.baseType
        ? `<span>${escapeHtml(t("type.inherits"))} ${ty.baseTypeId ? `<a class="cref-link" href="#${encodeURIComponent(ty.baseTypeId)}">${escapeHtml(ty.baseType)}</a>` : `<code>${escapeHtml(ty.baseType)}</code>`}</span>`
        : "";
      const ifacePart = ty.interfaces.length > 0
        ? `<span>${escapeHtml(t("type.implements"))} ${ty.interfaces.map((i) => i.id ? `<a class="cref-link" href="#${encodeURIComponent(i.id)}">${escapeHtml(i.name)}</a>` : `<code>${escapeHtml(i.name)}</code>`).join(", ")}</span>`
        : "";
      inheritHtml = `<div class="inherit-row">${basePart}${ifacePart}</div>`;
    }

    const memberPillsHtml = sections.length > 1
      ? `<div class="member-pills">
           <button type="button" class="filter-pill ${memberTab === "all" ? "active" : ""}" data-mtab="all">${escapeHtml(t("sec.all"))}</button>
           ${sections.map((s) => `<button type="button" class="filter-pill ${memberTab === s.key ? "active" : ""}" data-mtab="${s.key}">${escapeHtml(s.label)} (${s.items.length})</button>`).join("")}
         </div>`
      : `<div></div>`;

    const q = memberSearchText.trim().toLowerCase();
    let sectionsHtml = "";
    for (const sec of sections) {
      if (memberTab !== "all" && memberTab !== sec.key) continue;
      const items = q
        ? sec.items.filter((m) => (m.name || "").toLowerCase().includes(q) || (m.sig || "").toLowerCase().includes(q) || (m.summary || "").toLowerCase().includes(q))
        : sec.items;
      if (items.length === 0) continue;

      sectionsHtml += `<h2 class="api-section-h2">${escapeHtml(sec.label)}</h2>`;
      for (const m of items) {
        if (sec.key === "enumValues") {
          const isFocus = focusMember && focusMember.toLowerCase() === m.name.toLowerCase();
          sectionsHtml += `
            <div class="glass-card member-card ${isFocus ? "member-focus" : ""}" data-member="${escapeHtml(m.name)}">
              <div class="member-head">
                <span class="member-name">${escapeHtml(m.name)} = <span class="tok-num">${escapeHtml(m.value)}</span></span>
                <button type="button" class="copy-btn" data-copy-raw="${escapeHtml(`${ty.name}.${m.name}`)}">${escapeHtml(t("common.copy"))}</button>
              </div>
              <p class="member-summary">${formatXmlSummary(m.summary)}</p>
            </div>`;
          continue;
        }

        const mName = m.name || ty.name;
        const cleanFocus = focusMember ? focusMember.split("<")[0].toLowerCase() : null;
        const isFocus = cleanFocus && mName.split("<")[0].toLowerCase() === cleanFocus;
        const paramsHtml = m.params && m.params.length > 0
          ? `<div class="member-params">${m.params.map((p) => {
              const typeHtml = p.typeId
                ? `<a class="cref-link" href="#${encodeURIComponent(p.typeId)}">${escapeHtml(p.type)}</a>`
                : escapeHtml(p.type);
              const defStr = p.defaultVal ? ` = ${escapeHtml(p.defaultVal)}` : "";
              return `<span class="param-chip">${p.modifier ? `<span class="tok-kw">${escapeHtml(p.modifier)}</span> ` : ""}${typeHtml} <strong>${escapeHtml(p.name)}</strong>${defStr}</span>`;
            }).join("")}</div>`
          : "";

        sectionsHtml += `
          <div class="glass-card member-card ${isFocus ? "member-focus" : ""}" data-member="${escapeHtml(mName)}">
            <div class="member-head">
              <span class="member-name">${escapeHtml(mName)}</span>
              <div class="member-tags">
                ${m.isStatic ? `<span class="static-tag">static</span>` : ""}
                <button type="button" class="copy-btn" data-copy-raw="${escapeHtml(m.sig)}">${escapeHtml(t("common.copy"))}</button>
              </div>
            </div>
            <div class="member-sig">${formatSignatureHtml(m.sig)}</div>
            ${paramsHtml}
            <p class="member-summary">${formatXmlSummary(m.summary)}</p>
          </div>`;
      }
    }

    if (!sectionsHtml) {
      sectionsHtml = `<div class="glass-subtle" style="padding:20px; text-align:center; color:var(--text-muted);">${escapeHtml(t("common.noMembers"))}</div>`;
    }

    content.innerHTML = `
      <div class="breadcrumb">
        <a href="#">${escapeHtml(t("nav.apiRef"))}</a>
        <span>›</span>
        <span>${escapeHtml(ty.pkg)}</span>
        <span>›</span>
        <a href="#ns:${encodeURIComponent(ty.ns)}">${escapeHtml(ty.ns)}</a>
        <span>›</span>
        <strong>${escapeHtml(ty.name)}</strong>
      </div>

      <div class="glass-card api-header-card">
        <div class="api-title-row">
          <div class="api-title-left">
            <span class="kind-badge ${kb.cls}">${kb.ch}</span>
            <h1 class="api-h1 api-mono-h1">${escapeHtml(ty.name)}</h1>
            <span class="api-pill">${escapeHtml(ty.kind)}</span>
            <span class="meta-chip" title="${escapeHtml(pkgTitle)}">${escapeHtml(ty.pkg)}${escapeHtml(pkgSizeSuffix)}</span>
          </div>
          <button type="button" class="copy-btn" data-copy-raw="using ${escapeHtml(ty.ns)};">${escapeHtml(t("type.copyUsing"))}</button>
        </div>

        <p class="api-summary">${formatXmlSummary(ty.summary)}</p>
        ${inheritHtml}

        <div class="decl-box">
          <code>${formatSignatureHtml(ty.decl)}</code>
          <button type="button" class="copy-btn" data-copy-raw="${escapeHtml(ty.decl)}">${escapeHtml(t("type.copyDecl"))}</button>
        </div>
      </div>

      <div class="member-filter-bar glass-subtle">
        ${memberPillsHtml}
        <input id="memberSearchInput" type="search" class="matrix-search" value="${escapeHtml(memberSearchText)}" placeholder="${escapeHtml(t("type.memberFilter"))}" />
      </div>

      <div id="memberSectionsHost">${sectionsHtml}</div>
    `;

    content.querySelectorAll("[data-mtab]").forEach((btn) => {
      btn.addEventListener("click", () => {
        memberTab = btn.getAttribute("data-mtab") || "all";
        renderTypeView(typeId, null);
      });
    });

    const mInput = document.getElementById("memberSearchInput");
    if (mInput) {
      mInput.addEventListener("input", (e) => {
        memberSearchText = e.target.value;
        const caret = e.target.selectionStart;
        renderTypeView(typeId, null);
        const again = document.getElementById("memberSearchInput");
        if (again) {
          again.focus();
          again.setSelectionRange(caret, caret);
        }
      });
    }

    if (focusMember) {
      const targetEl = content.querySelector(".member-focus");
      if (targetEl) targetEl.scrollIntoView({ behavior: "smooth", block: "center" });
    }
  }

  function renderMain() {
    const route = parseRoute();
    if (route.view === "ns") {
      renderNamespaceView(route.ns);
    } else if (route.view === "type") {
      renderTypeView(route.typeId, route.member);
    } else {
      renderOverview();
    }
    renderSidebarTree();
  }

  // Global Instant Search Popover
  const searchInput = document.getElementById("apiGlobalSearch");
  const searchPop = document.getElementById("searchResultsPop");
  function updateSearchPop(q) {
    const clean = q.trim().toLowerCase();
    if (!clean) {
      searchPop.classList.add("hidden");
      searchPop.innerHTML = "";
      return;
    }

    const hits = [];
    for (let i = 0; i < searchIndex.length; i++) {
      if (searchIndex[i].hay.includes(clean)) hits.push(searchIndex[i]);
    }
    // Prefer exact/prefix type hits first
    hits.sort((a, b) => {
      const aExact = a.name.toLowerCase().startsWith(clean) ? 0 : 1;
      const bExact = b.name.toLowerCase().startsWith(clean) ? 0 : 1;
      if (aExact !== bExact) return aExact - bExact;
      const aIsType = !a.hash.includes("::") ? 0 : 1;
      const bIsType = !b.hash.includes("::") ? 0 : 1;
      return aIsType - bIsType;
    });

    if (hits.length === 0) {
      searchPop.innerHTML = `<div class="footer-muted" style="padding:10px;">${escapeHtml(t("common.noMembers"))}</div>`;
      searchPop.classList.remove("hidden");
      return;
    }

    searchPop.innerHTML = hits.slice(0, 18).map((h) => `
      <button type="button" class="search-hit" data-hash="${h.hash}">
        <span class="search-hit-main">
          <span class="search-hit-title">${escapeHtml(h.name)}</span>
          <span class="search-hit-sub">${escapeHtml(h.sub)}</span>
        </span>
        <span class="search-hit-kind">${escapeHtml(h.kindLabel)}</span>
      </button>`).join("");
    searchPop.classList.remove("hidden");

    searchPop.querySelectorAll(".search-hit").forEach((btn) => {
      btn.addEventListener("click", () => {
        const h = btn.getAttribute("data-hash");
        searchPop.classList.add("hidden");
        if (h) window.location.hash = h;
      });
    });
  }

  function closeMobileSidebar() {
    document.getElementById("apiSidebar").classList.remove("open");
    document.getElementById("sidebarBackdrop").classList.add("hidden");
  }

  function copyRaw(text, btn) {
    const done = () => {
      if (!btn) return;
      const orig = btn.textContent;
      btn.textContent = t("common.copied");
      window.setTimeout(() => { btn.textContent = orig; }, 1200);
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

  // Event Wiring
  applyTheme(safeGetStorage("morion.theme") || "dark");
  applyTranslations();
  renderSidebarPills();
  renderMain();

  window.addEventListener("hashchange", () => {
    memberTab = "all";
    memberSearchText = "";
    renderMain();
    window.scrollTo({ top: 0, behavior: "instant" });
  });

  document.getElementById("langToggle").addEventListener("click", () => {
    lang = lang === "zh-TW" ? "en" : "zh-TW";
    safeSetStorage("morion.lang", lang);
    try {
      const url = new URL(window.location.href);
      url.searchParams.set("lang", lang);
      window.history.replaceState({}, "", url.toString());
    } catch { /* ignore */ }
    applyTranslations();
    renderSidebarPills();
    renderMain();
  });

  document.getElementById("themeToggle").addEventListener("click", () => {
    const cur = document.documentElement.getAttribute("data-theme") || "dark";
    applyTheme(cur === "dark" ? "light" : "dark");
  });

  document.getElementById("sidebarFilter").addEventListener("input", (e) => {
    sidebarFilterText = e.target.value;
    renderSidebarTree();
  });

  document.getElementById("sidebarToggle").addEventListener("click", () => {
    const sb = document.getElementById("apiSidebar");
    const bd = document.getElementById("sidebarBackdrop");
    const open = sb.classList.toggle("open");
    bd.classList.toggle("hidden", !open);
  });
  document.getElementById("sidebarBackdrop").addEventListener("click", closeMobileSidebar);

  searchInput.addEventListener("input", (e) => updateSearchPop(e.target.value));
  searchInput.addEventListener("focus", (e) => { if (e.target.value.trim()) updateSearchPop(e.target.value); });

  document.addEventListener("click", (e) => {
    if (!e.target.closest(".api-search-box")) searchPop.classList.add("hidden");
  });

  document.addEventListener("keydown", (e) => {
    if (e.key === "/" && document.activeElement !== searchInput && document.activeElement?.tagName !== "INPUT") {
      e.preventDefault();
      searchInput.focus();
    } else if (e.key === "Escape") {
      searchPop.classList.add("hidden");
      closeMobileSidebar();
    }
  });

  document.body.addEventListener("click", (e) => {
    const btn = e.target.closest("[data-copy-raw]");
    if (!btn) return;
    copyRaw(btn.getAttribute("data-copy-raw") || "", btn);
  });
})();

<p align="center">
  <img src="docs/assets/morion_graphics_banner.png" alt="Morion Graphics 橫幅" width="100%" />
</p>

<p align="center">
  <a href="README.md">English</a> | <strong>繁體中文</strong> | <a href="CHANGELOG.zh-TW.md">版本更新日誌 (v1.2.1)</a> | <a href="BENCHMARKS.zh-TW.md">完整效能基準 (Markdown)</a> | <a href="https://henry16574.github.io/MorionGraphics/">互動式說明網頁</a> | <a href="https://henry16574.github.io/MorionGraphics/tutorials.html">教學與 SkiaSharp 遷移</a> | <a href="https://henry16574.github.io/MorionGraphics/benchmarks.html">互動式基準網頁</a> | <a href="https://henry16574.github.io/MorionGraphics/api.html">API 參考文件</a>
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/Morion.Graphics"><img alt="NuGet 版本" src="https://flat.badgen.net/nuget/v/Morion.Graphics?color=004880&label=NuGet&icon=nuget" /></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" />
  <img alt="NativeAOT" src="https://img.shields.io/badge/NativeAOT-相容-2DD4BF?style=flat-square" />
  <img alt="零外部相依" src="https://img.shields.io/badge/相依套件-0%20外部相依-0EA5E9?style=flat-square" />
  <img alt="MITNC-1.0 授權" src="https://img.shields.io/badge/license-MITNC--1.0-38BDF8?style=flat-square" />
  <img alt="Gemini Neon" src="https://img.shields.io/badge/Built%20with-Gemini%20Neon-8E75B2?style=flat-square&logo=googlegemini&logoColor=white" />
  <a href="https://ko-fi.com/morionl"><img alt="Support .Morion. ❤️" src="https://img.shields.io/badge/Support%20.Morion.%20%E2%9D%A4%EF%B8%8F-FF5E5B?style=flat-square&logo=ko-fi&logoColor=white" /></a>
</p>

# Morion Graphics

**Morion Graphics**（套件識別名 `Morion.Graphics`）是一套獨立、零外部 NuGet 相依的純 .NET 10 **NativeAOT** 2D 圖形引擎，完整涵蓋向量光柵化、即時影像濾鏡與著色器、多格式影像編解碼、OpenType 排版、SVG DOM、PDF/SVG/XPS 文件匯出、Lottie 3D／表達式動畫、互動式圖表視覺化、UI 視圖控制項與跨平台可開關硬體加速管線。

全專案維持 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`，且所有硬體加速路徑皆內建純託管軟體自動回退。

> [!NOTE]
> **已於 Windows、WSL2 Ubuntu-24.04 與 Android 15／16 模擬器（API 35／36）實測驗證；macOS 路徑（Metal、ImageIO）僅通過編譯與 Mock 單元測試，尚未在實機執行。**

---

## 版本更新說明（`v1.1.1` → `v1.2.1`）

配合 **Morion.Graphics.CV** 同步擴充至 **25 個 NuGet 套件**（Release DLL 總計 **5.44 MB**）、改進零配置 SIMD 效能並修復編解碼與邊緣防護 Bug（詳見 **[CHANGELOG.zh-TW.md](CHANGELOG.zh-TW.md)**）：

- **功能擴充（配合 `Morion.Graphics.CV`）**：新增 10 個套件（`Codecs.Avc`、`Codecs.Tiff`、`Codecs.Exr`、`Codecs.Jp2`、`Photo`、`Capture`、`Hardware.Cuda`、`Views.Avalonia`、`Views.Maui`、`Views.Unity`），以及 `BayerDemosaic`、`YuvPixelConverter`、`HdrTonemapper`、`AutoWhiteBalance`、`ColorMaps`、`PnmCodec`、`RadianceHdrCodec`、`DataMatrixEncoder`、`MP4`/`IVF`/`AVI` 串流封裝與 `INativeWindowHost`。
- **效能改進**：Wang's Theorem + 4 通道 SIMD Horner `PathStroker`（**`3.727 μs`**，較 SkiaSharp CPU 快 `4.37×`；`*Into` `0 B`）、`Jxl` VarDCT `TryEncodePixmapInto`（`26.47 μs`、**`0 B`**）與 `ImageResizer.ResizeInto`（**`0 B`**）閉包隔離、五層級 SIMD `VideoAlphaPlaneHelper.ScatterAlpha`（**`22.86×`**、`0 B`）與 `AutoWhiteBalance`（`0 B`），以及 `Jp2` `ArrayPool` 池化消除 LOH 配置。
- **Bug 修復**：補齊 `TiffSoftwareImageCodec` 與 `ExrSoftwareImageCodec` 對 `CodecOptions` 之套用、修正 `ExrSoftwareImageCodec.TryEncodeRgba*` Straight RGBA（`AlphaType.Unpremultiplied`）保留、補上 `GuidedFilterInto` 與 `AutoWhiteBalance` 重疊及 `NaN` 檢查、`x86-64-v1` SSE2 `ShuffleNative` 防護，以及 Android/Linux 平台判斷順序與圖表 `Plot` 動態重綁定。

- **`v1.2.1` 修正項目**：收緊 `VectorPathRasterizer` 8xAA 貝茲平坦化容差（`0.25f` → `0.0625f`）以對齊解析式 SDF／橢圓邊緣覆蓋率，並修正 Ubuntu 26.04 CI 相依套件（`v4l-utils`、`xauth`、`libfontconfig1`）與跨平台建置矩陣。

---
## NuGet 套件列表（`v1.2.1`）

25 個正式發行套件統一採用 **`1.2.1`** 版本與 **MIT + NO CLAUDE 授權條款（`MITNC-1.0`）**。

| 套件名稱 | 目標框架 (TFM) | `unsafe` | DLL 大小 | 核心職責簡述 | 安裝指令 (`v1.2.1`) |
| :--- | :--- | :--- | ---: | :--- | :--- |
| **`Morion.Graphics`** | `net10.0` | `false` | `2.36 MB` | 2D 核心、`Layers`、SkSL、經典／HDR／PNM 編解碼、Bayer/HDR/YUV SIMD、OpenType 排版、SVG DOM、DataMatrix、`MorionPixelLoupe` 與內附 `Morion.Graphics.SourceGen` | `dotnet add package Morion.Graphics --version 1.2.1` |
| **`Morion.Graphics.Codecs.Av1`** | `net10.0` | `true` | `666.0 KB` | 純託管 AV1 Intra/Inter（8/10/12-bit、多 Tile 平行）AVIF 與 `av01` 視訊零配置編解碼外掛（`RegisterIfUnset()` 自動註冊） | `dotnet add package Morion.Graphics.Codecs.Av1 --version 1.2.1` |
| **`Morion.Graphics.Codecs.Avc`** | `net10.0` | `false` | `98.0 KB` | 純託管 ITU-T H.264 / AVC（`avc1`）Constrained-Baseline I/P 幀與 `I_PCM` 無損編解碼器，含獨立 Alpha DPB（`RegisterIfUnset()`） | `dotnet add package Morion.Graphics.Codecs.Avc --version 1.2.1` |
| **`Morion.Graphics.Codecs.Hevc`** | `net10.0` | `false` | `242.5 KB` | 純託管 H.265 / HEIF 編解碼外掛（8/10-bit、`grid`/`auxl`、`hvc1`/`hev1` 零配置直寫，`RegisterIfUnset()` 自動註冊） | `dotnet add package Morion.Graphics.Codecs.Hevc --version 1.2.1` |
| **`Morion.Graphics.Codecs.Jxl`** | `net10.0` | `false` | `256.0 KB` | 純託管 ISO/IEC 18181-1 JPEG XL Modular 無損與 VarDCT（8/16-bit、FP16/FP32、`*Into` 編碼 `0 B`）編解碼（`RegisterIfUnset()`） | `dotnet add package Morion.Graphics.Codecs.Jxl --version 1.2.1` |
| **`Morion.Graphics.Codecs.Dng`** | `net10.0` | `false` | `56.0 KB` | 純託管 Adobe DNG / TIFF-EP 8–16-bit RAW 編解碼、SOF3 無損 JPEG、Malvar 5×5 去馬賽克與 DNG 1.4 編碼器（`RegisterIfUnset()`） | `dotnet add package Morion.Graphics.Codecs.Dng --version 1.2.1` |
| **`Morion.Graphics.Codecs.Psd`** | `net10.0` | `false` | `79.0 KB` | 純託管 Adobe Photoshop PSD v1 / PSB v2 編解碼外掛（1/8/16/32-bit Float、CMYK/Lab/Indexed、Unicode 多圖層與分層編碼，`RegisterIfUnset()`） | `dotnet add package Morion.Graphics.Codecs.Psd --version 1.2.1` |
| **`Morion.Graphics.Codecs.Tiff`** | `net10.0` | `false` | `68.0 KB` | 純託管 TIFF 6.0 與 BigTIFF 編解碼外掛（單／多頁、Strip/Tile、1/8/16/32-bit UInt & Float、LZW/Deflate/PackBits、Predictors 1–3） | `dotnet add package Morion.Graphics.Codecs.Tiff --version 1.2.1` |
| **`Morion.Graphics.Codecs.Exr`** | `net10.0` | `false` | `56.5 KB` | 純託管 OpenEXR 2.0 Scanline 編解碼外掛（`UINT`/`HALF`/`FLOAT`、`None`/`RLE`/`ZIPS`/`ZIP`、HDR 線性浮點與 Straight Alpha 保留） | `dotnet add package Morion.Graphics.Codecs.Exr --version 1.2.1` |
| **`Morion.Graphics.Codecs.Jp2`** | `net10.0` | `false` | `57.0 KB` | 純託管 ISO/IEC 15444-1 JPEG 2000（`.jp2`/`.j2k`）無損 `5/3` 與有損 `9/7` EBCOT/MQ 編解碼外掛（8/16-bit、1/3/4 通道） | `dotnet add package Morion.Graphics.Codecs.Jp2 --version 1.2.1` |
| **`Morion.Graphics.Photo`** | `net10.0` | `false` | `62.0 KB` | 純託管計算攝影與邊緣保留濾鏡（雙邊、中值、導向濾波、影像修補、泊松無縫融合、域變換 NPR 與油畫濾鏡） | `dotnet add package Morion.Graphics.Photo --version 1.2.1` |
| **`Morion.Graphics.Capture`** | `net10.0` | `true` | `64.5 KB` | 零相依 NativeAOT 跨平台相機擷取（Windows Media Foundation、Linux V4L2、macOS AVFoundation 與行動端橋接合約） | `dotnet add package Morion.Graphics.Capture --version 1.2.1` |
| **`Morion.Graphics.Lottie`** | `net10.0` | `false` | `95.5 KB` | 純託管 Lottie 動畫外掛：向量形狀、遮罩、Track Matte、3D 相機圖層與 AE JS 表達式 | `dotnet add package Morion.Graphics.Lottie --version 1.2.1` |
| **`Morion.Graphics.Documents`** | `net10.0` | `false` | `131.0 KB` | 統一 `IGraphicsDocument` 向量匯出：PDF 1.7（CJK 字型子集內嵌）、SVG 與 XPS | `dotnet add package Morion.Graphics.Documents --version 1.2.1` |
| **`Morion.Graphics.Video`** | `net10.0` | `false` | `77.5 KB` | 純託管 IVF / MP4 / AVIS / MJPEG-AVI 解封裝與串流封裝器（>2GB）、時間軸定位與零配置 `VideoReader.TryReadNextFramePixmapInto` | `dotnet add package Morion.Graphics.Video --version 1.2.1` |
| **`Morion.Graphics.Hardware`** | `net10.0` | `true` | `546.5 KB` | 可開關 GPU／視訊／編解碼加速：Windows D2D1/D3D11/WIC/Media Foundation、Linux EGL/Vulkan/VA-API、Android Vulkan/EGL/GLES3/NDK、macOS Metal | `dotnet add package Morion.Graphics.Hardware --version 1.2.1` |
| **`Morion.Graphics.Hardware.Cuda`** | `net10.0` | `true` | `53.5 KB` | 選用 NativeAOT NVIDIA CUDA 硬體視訊後端（`NVDEC` H.264/HEVC/AV1 解碼與 `NVENC` H.264/HEVC 編碼，含 RID 裁剪開關與 PTX NV12 核心） | `dotnet add package Morion.Graphics.Hardware.Cuda --version 1.2.1` |
| **`Morion.Graphics.Views.Native`** | `net10.0` | `true` | `103.5 KB` | NativeAOT 視窗控制項、呈現器與 `INativeWindowHost`：WinUI 3 `SwapChainPanel`（`ComWrappers`+DXGI）、Win32 HWND、Linux X11、macOS Cocoa 與 Android | `dotnet add package Morion.Graphics.Views.Native --version 1.2.1` |
| **`Morion.Graphics.Views.WindowsDesktop`** | `net10.0-windows` | `false` | `29.5 KB` | 全功能 WPF（`MorionWpfView`）、WinForms（`MorionWinFormsView`）與 `MorionWinFormsImageViewer` 多視窗畫布控制項 | `dotnet add package Morion.Graphics.Views.WindowsDesktop --version 1.2.1` |
| **`Morion.Graphics.Views.Avalonia`** | `net10.0` | `false` | `23.0 KB` | 零 `unsafe` 之 Avalonia UI 畫布控制項與 `WriteableBitmap` 橋接器 | `dotnet add package Morion.Graphics.Views.Avalonia --version 1.2.1` |
| **`Morion.Graphics.Views.Maui`** | `net10.0` | `false` | `21.5 KB` | 跨平台 .NET MAUI 畫布視圖與零相依 `ImageSource` 轉換器 | `dotnet add package Morion.Graphics.Views.Maui --version 1.2.1` |
| **`Morion.Graphics.Views.Unity`** | `net10.0` | `false` | `17.5 KB` | 零相依 NativeAOT SIMD 原始紋理橋接器，直通 Unity `Texture2D` / `NativeArray` 緩衝區 | `dotnet add package Morion.Graphics.Views.Unity --version 1.2.1` |
| **`Morion.Graphics.Charts`** | `net10.0` | `false` | `320.5 KB` | NativeAOT / WASM 相容純託管圖表核心（建構於 `FrameCanvas`）：30 種圖表、8 種感知色帶、LTTB/Envelope 降採樣、`MultiPlotModel` 與匯出 | `dotnet add package Morion.Graphics.Charts --version 1.2.1` |
| **`Morion.Graphics.Charts.Native`** | `net10.0` | `false` | `13.0 KB` | NativeAOT 原生視窗圖表控制項與呈現器：WinUI 3 `MorionWinUiChartView`、Win32 `MorionWin32ChartPresenter` 與 Android `MorionAndroidChartPresenter` | `dotnet add package Morion.Graphics.Charts.Native --version 1.2.1` |
| **`Morion.Graphics.Charts.WindowsDesktop`** | `net10.0-windows` | `false` | `12.0 KB` | 互動式 WPF（`MorionWpfChartView`）與 Windows Forms（`MorionWinFormsChartView`）圖表控制項 | `dotnet add package Morion.Graphics.Charts.WindowsDesktop --version 1.2.1` |

> **全部 25 個套件 Release DLL 總計大小**：**5.44 MB**（`5,563.5 KB` / `5,697,024 bytes`；核心 `Morion.Graphics.dll` 為 `2.36 MB` / `2,413.5 KB`；共 `46` 個命名空間、`626` 個公開型別、`5,353` 個公開成員）— 全為純託管 Release DLL，無需附帶任何原生執行期動態庫。

---

## 系統架構與核心能力

- **核心基元與色彩管理（`Morion.Graphics`）**：實值型別 `Color`/`ColorF`、`RectF`/`RoundRect`、`Transform2D`/`Matrix3x3`/`Matrix4x4F`、`Brush`/`Stroke`/`Paint`/`TextStyle`、`ColorSpace`（sRGB/P3/Rec.2020/ICC、`ColorMaps`、`ColorSpaceConversions`）、SIMD `YuvPixelConverter`、五層級 SIMD `BayerDemosaic`、`HdrTonemapper`、`AutoWhiteBalance` 與多格式 `Pixmap`/`PixelConverter`（單通連續 AVX-512/AVX2/SSSE3/SSE2/NEON SIMD 快路）。
- **繪圖指令層與錄製重播（`Drawing`）**：`ArrayPool<T>` 重用 `CommandBuffer`、`ref struct FrameCanvas` RAII `using` 作用域、經典 `Save()`／`Restore()`、圓形便利方法與 2D BVH 剔除之 `PictureRecorder`/`RecordedPicture`。
- **非破壞多圖層合成（`Morion.Graphics.Layers`）**：`LayeredDocument`（`Raster`/`Vector`/`Text`/`Fill`/`Adjustment`/`Group`）、遮罩、圖層特效、筆刷編輯、復原歷史、`.mld` 序列化與零 GC `LayerCompositor.CompositeInto`。
- **著色器、混合模式、濾鏡與計算攝影（`Shaders`, `Filters`, `Photo`）**：全 29 種 Porter-Duff/W3C `BlendMode` 與 `IBlender`、LUT 漸層、`RuntimeShader` SkSL VM、`SkslCrossCompiler`（HLSL/MSL/GLES/Vulkan）、`GpuSkslExecutor`、`ColorFilter`、`MaskFilter`、`ImageFilter` 與 `Morion.Graphics.Photo`（雙邊、中值、導向濾波、影像修補、泊松無縫融合、域變換與油畫濾鏡）。
- **影像編解碼、視訊串流與相機擷取（`Imaging`, `Codecs.*`, `Video`, `Capture`）**：內建 PNG/APNG、JPEG（SOF2/CMYK）、WebP（VP8+VP8L+ANIM）、BMP/GIF/ICO/WBMP/PNM/Radiance HDR；獨立 NativeAOT 外掛 AVIF/AV1（`Av1`）、H.264/AVC（`Avc`）、HEIF/HEVC（`Hevc`）、JXL（Modular + `*Into` `0 B` VarDCT）、DNG RAW、Photoshop PSD/PSB（`Psd`）、TIFF/BigTIFF（`Tiff`）、OpenEXR（`Exr`）與 JPEG 2000（`Jp2`）；串流 `VideoReader` + `StreamingMp4Muxer`/`StreamingIvfWriter`/`MjpegAviMuxer` + 五層級 SIMD `VideoAlphaPlaneHelper` + 跨平台 `Morion.Graphics.Capture`。
- **向量、排版、Lottie 與文件匯出**：`VectorPath`（Wang's Theorem + 4 通道 SIMD Horner `FlattenInto`）、`PathStroker`（`3.727 μs`）、`PathOps`、9 種 `PathEffect`、`Region`、QR 與 ECC 200 DataMatrix、XXE 安全 `SvgDocument`；完整 OpenType（`GSUB`/`GPOS`、BiDi、複雜語系、WOFF2、可變／彩色字型、`TextBlob`）；`LottieAnimation`（3D 相機與 AE JS 表達式）；統一 `PdfDocumentWriter`/`SvgDocumentWriter`/`XpsDocumentWriter`。
- **科學、金融與儀表板圖表（`Charts*`）**：純託管 `Morion.Graphics.Charts` 直接於 `FrameCanvas` 繪製 **30 種可繪圖表**（百萬點 LTTB / Min-Max Envelope 降採樣、`MultiPlotModel` 多子圖軸連動、6 組離散色票與 8 種連續感知色帶、`ChartStatistics` / `ChartDataGen`、支援動態重綁定之 `PlotInteractionController` 與 PNG/JPEG/SVG/CSV 匯出），搭配 `Charts.Native` 與 `Charts.WindowsDesktop`。
- **硬體加速、CUDA 與多框架視圖（`Hardware*`, `Views*`）**：執行期可切換 Windows（`D2D1`/`D3D11`/`WIC`/Media Foundation）、NVIDIA CUDA（`NVDEC`/`NVENC`）、Linux（`EGL`/`Vulkan 1.0 SDF`/`VA-API`）、Android（`Vulkan 1.0 SDF`/`EGL`/`GLES3`/NDK、`ANativeWindow`）與 macOS（`Metal`/`ImageIO`，**未於實機驗證**），並提供 WPF、WinForms、WinUI 3、Avalonia UI、.NET MAUI、Unity 原始紋理與 Win32/X11/Cocoa `INativeWindowHost` 全平台視圖。詳見[教學與 SkiaSharp 遷移](https://henry16574.github.io/MorionGraphics/tutorials.html)與[效能基準](https://henry16574.github.io/MorionGraphics/benchmarks.html)。

---

## 驗證狀態與已知限制

| 環境 | 狀態 |
| :--- | :--- |
| **Windows (x64)** | 已於 `v1.2.1` 驗證（全 32 個方案專案 Release 建置 0 警告；跨 `Morion.Graphics.Tests`、`Views.Avalonia.Tests` `30/30` 與 `Views.Maui.Tests` `22/22` 累計 `2,700+` 項測試，`0` 失敗；含五層級跨 ISA 矩陣 `Default` / `No-AVX512` / `x86-64-v2` / `x86-64-v1` / `Scalar`、熱路徑 `0 B` 配置斷言、ILLink 裁剪測試、SourceGen 自動註冊測試與 D3D11/CUDA/WIC 測試）。 |
| **WSL2 Ubuntu-24.04 (Linux x64)** | 已於 `v1.1.0` 驗證（Release 建置 0 警告；`1,466` 通過、`0` 失敗、`30` 跳過，總計 `1,496` 項；含 Linux EGL／Vulkan 與外部編解碼交叉驗證）。 |
| **Android 15 & 16 模擬器** | 已於 `v1.1.0` 驗證於 `Morion_API35_Phone`（API 35，RTX 4090 `-gpu host`：`1,384` 通過、`0` 失敗、`87` 跳過，總計 `1,471` 項）與 `Morion_API36_Phone`（API 36，RTX 4090 `-gpu host`，`AndroidHardwareIntegrationTests`：`19/19` 通過）。 |
| **macOS** | 未於實機驗證（僅通過編譯與 Mock 單元測試，開發環境無 macOS 主機）。 |

### 最新效能基準重點摘要（`2026-12-23`）

測試環境：**AMD Ryzen 7 9800X3D**（8C/16T）＋ **NVIDIA GeForce RTX 4090**（Windows 11、`.NET 10.0.16`、`BenchmarkDotNet v0.15.8`、`SkiaSharp 4.156.1` CPU 光柵 + OpenGL 4.6 GPU Ganesh）。完整 **18 組 BenchmarkDotNet 套件**（`96` 個場景、`254` 項實測、`0 NA`）、GPU vs GPU（非同步 Submit 與 CPU 回讀）明細、保真度閘門與公開標準報表提供 Markdown 版（**[BENCHMARKS.zh-TW.md](BENCHMARKS.zh-TW.md)**）與互動網頁版（**[Interactive Benchmarks](https://henry16574.github.io/MorionGraphics/benchmarks.html)**）。

- **純 C# 軟體對比 SkiaSharp CPU 與 Windows WIC**：在全部 **`80 / 80`**（**100%**）個 BenchmarkDotNet 對比場景中均快於 SkiaSharp CPU —— 整體幾何平均 **`4.20×`**；在全部 **`8 / 8`** 個 BenchmarkDotNet WIC 對照場景（以及 2K PNG 編解碼）中均全數快於 Windows WIC（純軟幾何平均較 WIC 快 **`1.97×`**，包含純託管 RFC 1950/1951 區塊級 DEFLATE 壓縮器於 PNG 編碼達 **`5.97×`** vs SkiaSharp / **`1.60×`** vs WIC 且檔案小 **`11.2%`**）。
- **GPU 非同步提交（Morion D3D11/D2D1 vs SkiaSharp OpenGL 4.6 · 同張 RTX 4090 相同 `8` 個 2D 場景）**：Morion 零 GC 之 D3D11 Instanced Analytic-SDF 批次著色器＋`2048×2048 R8` 向量覆蓋率圖集＋D2D1.2 Geometry Realization 快取較 SkiaSharp CPU 幾何平均快 **`50.26×`**（最高達 **`134.58×`** `HD 720p`、**`110.74×`** `SpriteBlit`、**`82.36×`** `RadialGradient`、**`75.06×`** `UiDashboard`、**`53.41×`** `FillRect`）。直接對比 SkiaSharp OpenGL 4.6 GPU Submit（**`23.26×`** vs CPU），Morion **`8 / 8` 場景全數勝出**，幾何平均快 **`2.16×`**（最高達 **`3.83×`** `FillRect_500`、**`3.03×`** `VectorPath_24Paths`、**`2.76×`** `RadialGradient_32Circles`、**`2.40×`** `HD 720p`、**`1.96×`** `SaveLayer`、**`1.81×`** `UiDashboard`、**`1.60×`** `SpriteBlit`、**`1.09×`** `TransformStack`，且穩態繪製皆 **`0 B` GC**）。
- **GPU 渲染＋CPU 回讀（Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · 全部 `11` 個 GPU 場景）**：當像素須回讀至 CPU 記憶體（離屏產圖、縮圖、SkSL 著色、影像濾鏡）時，Morion **`11 / 11` 場景全數快於 SkiaSharp OpenGL+Readback**，幾何平均快 **`3.13×`**（最高達 **`3.73×`** `VectorPath_24Paths`、**`3.63×`** `UiDashboard`、**`3.55×`** `FillRect_500`、**`3.54×`** `RadialGradient`、**`3.46×`** `GaussianBlur`、**`3.43×`** `HD 720p`、**`3.25×`** `SpriteBlit`、**`3.24×`** `ColorMatrix`、**`3.05×`** `TransformStack`、**`2.80×`** `SaveLayer` 與 **`1.58×`** `SkSL HLSL`）。
- **視覺保真度與公開標準（`--fidelity`）**：**`30 / 30 PASS`** — **`22 / 22`** 視覺／感知硬閘門（PSNR／SSIM／ΔE₀₀／IoU）＋ **`8 / 8`** 公開標準測試集共 **`135 / 135`** 組官方向量（`libjpeg-turbo`、`libwebp`、`dav1d`、`libde265`、`libjxl`、`Ghostscript`、`Edge`）。

<p align="center">
  <img src="docs/assets/benchmark_speedup_zh_tw.svg" alt="Morion Graphics 純軟體與 GPU 硬體對比 SkiaSharp CPU 與 OpenGL GPU 三面板柱狀圖" width="100%" />
</p>

- **高吞吐批次壓力與獨立工作負載**：
  - **批次 224×224 × 10,000（`--batch-224-10k`）**：Canvas 2D 繪製 **`3.45×`**（單核 `62.9 ms`、`158,865 img/s`；平行 **`1,448,310 img/s`**）、縮放 Bilinear **`3.88×`** ／ CatmullRom **`10.66×`**（單執行緒；平行零 GC 達 **`108,579 img/s`**）、PNG 編碼 **`4.59×`**（平行 **`6,890 img/s`、`51.99×`**）、JPEG／PNG 解碼 **`1.74×` / `1.63×`**（平行 **`108,836` / `42,411 img/s`**）、多圖層合成 **`25,338 img/s`**（平行、`0/0/0` GC）。
  - **PNG 2K × 50（`--png-2k-50`）**：單緒編碼 **`5.29×`**（`65.94 ms/img`，快於 Windows WIC `97.79 ms/img` 達 **`1.48×`** 且平均檔案小 **`14.1%`**，0/0/0 GC；Opt-In 平行 **`48.12×`** `7.25 ms/img`；批次平行 **`55.22×`** **`158 img/s`**）／ 解碼 **`1.64×`**（平行 **`787 img/s`**）。
  - **AV1 視訊解碼（`av01`，對標 `dav1d` 100% Bit-Exact）**：1080p 30f **`344 fps`**（`87.18 ms`）· 4K 15f **`173 fps`**（`86.51 ms`），零 GC `ReusedBuffer`。

<details>
<summary>展開各大項目無稀釋加速倍數與 GPU vs GPU 明細（完整報表見 BENCHMARKS.zh-TW.md）</summary>

| 大項目分類（場景數） | 純 C# 軟體幾何平均 | 純軟體區間 | 同基準 GPU / 硬體子集（含 Skia GPU 對照） | 代表性工作負載 |
| :--- | :---: | :---: | :---: | :--- |
| **SkSL 著色器** (`1`) | **`12.1×`** | `12.1×` | `1/1`：**`24.9×`** HLSL（**`1.58×`** vs Skia GL 回讀） | `SkSL 256×256`（純軟 `145.1 μs`、`0 B` vs Skia CPU `1,750 μs`；HLSL `70.3 μs` vs Skia GL 回讀 `110.7 μs`） |
| **影像縮放** (`5`) | **`11.2×`** | `4.0–30.8×` | 純軟體 | `CatmullRom 512→768` (`18.7×`)、`Mitchell 333→997` (`30.8×`)、`Bilinear 512→1024` (`4.0×`) |
| **向量文件 PDF/SVG** (`10`) | **`7.2×`** | `1.3–156×` | 純軟體 | `PDF 5p` (`1.61×`)、`PDF+SVG FHD` (`33.5×`)、`SVG VectorPage` (`147.5×`) |
| **向量路徑與 PathOps** (`12`) | **`7.1×`** | `1.4–84.8×` | `1/12`：**`30.0×`** GPU Sub（**`3.03×`** Sub / **`3.73×`** 回讀 vs Skia GL） | `PathOps Union/Diff/Xor` (`50.4–84.8×`)、`VectorPath 24` (`2.57×` SW / **`30.0×`** D3D11 圖集 vs `9.92×` Skia GL Sub) |
| **文字排版 OpenType** (`7`) | **`4.7×`** | `1.5–77.2×` | 純軟體 | `MixedScripts 100` (`5.54×`, `0 B`)、`MeasureText 100` (`8.97×`, `0 B`)、`TextBlob 30L` (`2.18×`) |
| **Canvas 2D 畫布繪製** (`14`) | **`4.4×`** | `1.8–55.4×` | `7/14`：**`54.1×`** GPU Sub（**`2.06×`** Sub / **`3.31×`** 回讀 vs Skia GL） | `HD 720p` (**`134.6×`** vs `56.0×`)、`SpriteBlit` (**`110.7×`** vs `69.3×`)、`RadialGradient` (**`82.4×`** vs `29.8×`)、`FillRect` (**`53.4×`** vs `14.0×`) |
| **影像編解碼與像素** (`20`) | **`2.3×`** | `1.1–13.3×` | `8/20`：**`3.24×`** 純軟 → `1.64×` (WIC CPU，`8/8` 純軟全勝) | JPEG/PNG/WebP 解碼 (`2.66×`/`1.74×`/`1.13×`) 與編碼 (`3.42×`/`5.97×`/`6.31×`)、`PixelConvert` (`1.75–4.14×`) |
| **濾鏡與模糊陰影** (`11`) | **`2.2×`** | `1.0–5.8×` | `2/11`：**`3.35×`** vs Skia GL 回讀（D3D11 HLSL 上傳+回讀） | `GaussianBlur 512² σ=4`（純軟 `104 μs`；HLSL+回讀 `202 μs` vs Skia GL 回讀 `698 μs`）、`ColorMatrix` (`199 μs` vs `645 μs`) |

</details>

### 影像編解碼

- **內建核心格式（`Morion.Graphics`）**：PNG（含 APNG）、JPEG（Baseline / Progressive SOF2 / CMYK）、WebP（VP8L 無損、VP8 有損、Alpha 與動畫）、BMP、GIF、ICO、WBMP。
- **可插拔次世代外掛**（零反射、NativeAOT；由 `Morion.Graphics` 內附的 `Morion.Graphics.SourceGen` 在編譯期自動探索 `[assembly: MorionPluginInitializer]` 並以不覆寫既有實作的 `RegisterIfUnset()` 註冊；可隨時於 `.csproj` 設定 `<MorionAutoRegister>false</MorionAutoRegister>` 關閉）：
  - **AVIF / AV1**（`Morion.Graphics.Codecs.Av1`）：靜態影像無損／有損編解碼與 Bit-Exact Intra/Inter（8/10/12-bit、多 Tile 平行）`av01` 視訊軌解碼。
  - **HEIF / H.265**（`Morion.Graphics.Codecs.Hevc`）：8/10-bit 靜態／動畫編解碼、`grid`/`auxl` 與 `hvc1`/`hev1` 視訊軌。
  - **JPEG XL**（`Morion.Graphics.Codecs.Jxl`）：Modular 無損／有損（8/16-bit、FP16/FP32）、動畫與 XYB VarDCT 編解碼。
  - **Adobe DNG / TIFF-EP**（`Morion.Graphics.Codecs.Dng`）：12/14/16-bit RAW 解碼（Deflate / SOF3 / Bayer 去馬賽克）與 DNG 1.4 編碼。
  - **Adobe Photoshop PSD / PSB**（`Morion.Graphics.Codecs.Psd`）：1/8/16/32-bit Float、Bitmap / Grayscale / Indexed / RGB / CMYK / Lab、Raw / PackBits / ZIP / ZIP 水平預測、UTF-16BE Unicode (`luni`) 多圖層檢視與單獨抽離、無合併預覽自動合成，以及單圖／多圖層 PSD v1 與 PSB v2 編碼。
- **原生編解碼委派（`Morion.Graphics.Hardware`）**：支援 Windows WIC、Linux 原生函式庫、Android NDK `libjnigraphics.so`（`AImageDecoder` / `AndroidBitmap_compress`，針對 AVIF 主動回退純託管以避免 Android 15 色彩矩陣失真）與 macOS ImageIO（未實機驗證），不可用或關閉時自動回退純託管實作。

### GPU／硬體加速

| 後端 | 支援範圍 | 狀態／備註 |
| :--- | :--- | :--- |
| **Windows**（`D3D11` / `D2D1` / `HLSL`） | D3D11 Instanced Analytic-SDF 批次著色、R8 向量覆蓋率圖集、D2D1.2 Geometry Realization、HLSL 分離濾鏡與 SkSL→HLSL 著色器 | Windows 已驗證（對比 SkiaSharp OpenGL 4.6 GPU `19/19` 全勝，穩態 `0 B` GC） |
| **Linux**（`EGL / GLES3`、`Vulkan 1.0`） | 2D 基本圖元、漸層、影像與軟體覆蓋層合成 | WSL2 已驗證（不支援操作自動回退軟體） |
| **Linux**（`VA-API`） | 僅探測裝置能力，編解碼由原生函式庫或軟體執行 | 尚未啟用硬體位元流解碼 |
| **Android**（`Vulkan 1.0`、`EGL / GLES3`、`SkSL→GLES3`） | 2D SDF 繪圖、SkSL GLES3 執行與 `ANativeWindow` 呈現器 | 已驗證於 API 35／36 模擬器（`-gpu host`，RTX 4090；不支援操作自動回退軟體） |
| **macOS**（`Metal`） | 2D SDF 與 SkSL RenderPass 管線 | 未於實機驗證（僅編譯與 Mock 測試） |

---

## 快速上手範例

### 1. 2D 表面繪圖（含安全硬體／軟體切換）

```csharp
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

// 安裝 Morion.Graphics.Hardware 後即透過 SourceGen + RegisterIfUnset() 自動註冊，無需手動初始化
// 僅在需要強制覆寫既有提供者時才呼叫 HardwareAccelerationBootstrap.Register()；欲關閉可設 <MorionAutoRegister>false</MorionAutoRegister>

// 依平台選用 Direct2D/D3D11（Windows）、EGL/GLES3／Vulkan 1.0 SDF（Linux／Android）或 Metal SDF（macOS，未經實機驗證）；失敗或停用時自動安全回退純軟體
using GraphicsSurface surface = GraphicsSurface.Create(800, 450, useHardware: true);
using (FrameCanvas canvas = surface.BeginFrame())
{
    canvas.Clear(Color.Rgb(10, 14, 24));
    canvas.FillLinearGradient(
        new RectF(24f, 24f, 752f, 402f), 25f, 16f,
        [new(0f, Color.Rgb(14, 116, 144)), new(1f, Color.Rgb(15, 23, 42))]);
    canvas.StrokeRoundRect(new RectF(24f, 24f, 752f, 402f), 16f, new Stroke(Color.Rgb(56, 189, 248), 2f));
    canvas.DrawText("Morion Graphics v1.2.1", new RectF(48f, 180f, 704f, 48f),
        new TextStyle("Microsoft JhengHei", 28f, Color.White, Weight: 700, Align: TextAlign.Center));
}

byte[] rgba = new byte[surface.Width * surface.Height * 4];
surface.TryCopyRgba(rgba);
File.WriteAllBytes("hello.png", ImageCodec.EncodePng(rgba, surface.Width, surface.Height));
```

### 2. 跨平台 SkSL 著色器執行與硬體能力探測

```csharp
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;

HardwareCapabilities caps = HardwareAcceleration.GetCapabilities();
RuntimeShader shader = RuntimeShader.CompileSksl("""
    uniform float2 u_res;
    half4 main(float2 coord) {
        float2 uv = coord / u_res;
        return half4(uv.x, 0.72, uv.y, 1.0);
    }
    """).SetUniform("u_res", 256f, 256f);

if (GpuSkslExecutor.TryExecuteSksl(shader, 256, 256, out RgbaImage? img, out string backend, out bool usedGpu, out _, allowSoftwareFallback: true))
{
    Console.WriteLine($"Platform={caps.Platform}, Backend={backend}, UsedGpu={usedGpu}");
    File.WriteAllBytes("shader.png", ImageCodec.EncodePng(img.Pixels, img.Width, img.Height));
}
```

### 3. 純託管 Adobe PSD/PSB、DNG RAW、次世代外掛與桌面多視窗局部放大鏡

```csharp
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;

// 安裝 Morion.Graphics.Codecs.* 後即透過 Morion.Graphics.SourceGen + RegisterIfUnset() 編譯期自動註冊，絕不覆寫自訂實作
// 純託管 Adobe Photoshop PSD/PSB（含 16/32-bit 與 Unicode 多圖層）、DNG RAW、HEIF 與 JXL 編解碼
byte[] psdBytes = ImageCodec.EncodePsd(img, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _);
byte[] dngBytes = ImageCodec.EncodeDng(img, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _);
byte[] heicBytes = ImageCodec.EncodeHeif(img, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100), out _);
byte[] jxlBytes = ImageCodec.EncodeJxl(img, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100), out _);
ImageCodec.TryDecodePixmapInto(psdBytes, bgraSpan, out PixmapInfo psdInfo, out _, PixelFormat.Bgra8888, destinationRowBytes: alignedStride);
PsdCodec.TryReadDocumentInfo(psdBytes, out PsdDocumentInfo? psdDoc, out _);

// Lottie 動畫（含 AE JS 表達式與 3D 相機透視投影）
LottieAnimation anim = LottieAnimation.Parse(File.ReadAllText("scene3d.json"));
RgbaImage frame30 = LottieRenderer.RenderFrameToImage(anim, frame: 30f);
```

### 4. 互動式圖表與多格式匯出（`Morion.Graphics.Charts`）

```csharp
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.WindowsDesktop;

var plot = new PlotModel { Title = "Signal Telemetry" };
plot.Add.Signal(Enumerable.Range(0, 1000).Select(i => Math.Sin(i * 0.05)).ToArray(), label: "Ch 1");
plot.AutoScale();

plot.SavePng("chart.png", 800, 480);
string svg = plot.GetSvgText(800, 480);

// 直接內嵌至 WPF 互動視窗（亦提供 MorionWinFormsChartView / MorionWinUiChartView）
var wpfChart = new MorionWpfChartView(plot);
```

---

## 實機渲染成果展示

由 `samples/Morion.Graphics.Showcase` 直接輸出渲染：

| SkiaSharp 對標功能總覽 | 硬體 GPU 與次世代編解碼切換展示 |
| :---: | :---: |
| ![功能總覽](docs/assets/showcase/morion_features_showcase.png) | ![GPU 展示](docs/assets/showcase/morion_gpu_showcase.png) |

| Studio 向量與毛玻璃管線 | 複雜語系與 BiDi 排版 | 影像濾鏡特效牆 |
| :---: | :---: | :---: |
| ![Studio](docs/assets/showcase/studio.png) | ![排版](docs/assets/showcase/typography.png) | ![特效牆](docs/assets/showcase/effects_wall.png) |

---

## 使用說明與指令指南（建置、測試、基準與文件生成）

### 建置、測試與 Showcase

```powershell
# 建置全解決方案 32 個專案（Release，警告視為錯誤）
dotnet build .\MorionGraphics.sln -c Release --nologo

# 執行 Windows / Linux 完整單元測試（MSTest + NSubstitute）
dotnet test .\MorionGraphics.sln -c Release --no-build --nologo

# 啟動互動式桌面多視窗／多控件／局部像素放大鏡範例（WPF / WinForms / 無頭 STA 自動驗證，詳見 samples/Morion.Graphics.DesktopSample/TUTORIAL.zh-TW.md）
dotnet run --project .\samples\Morion.Graphics.DesktopSample\Morion.Graphics.DesktopSample.csproj -c Release
dotnet run --project .\samples\Morion.Graphics.DesktopSample\Morion.Graphics.DesktopSample.csproj -c Release -- --winforms
dotnet run --project .\samples\Morion.Graphics.DesktopSample\Morion.Graphics.DesktopSample.csproj -c Release -- --verify

# 執行 Android 模擬器測試（透過獨立 .NET 10 linux-bionic-x64 執行器，支援 API 35 / API 36）
powershell -ExecutionPolicy Bypass -File .\scripts\Run-AndroidTests.ps1 -AvdName Morion_API35_Phone -GpuMode host

# 執行 Showcase 產生示範圖檔與文件
dotnet run --project .\samples\Morion.Graphics.Showcase\Morion.Graphics.Showcase.csproj -c Release -- .\artifacts\showcase

# 打包全部 25 個 NuGet 套件（v1.2.1 .nupkg 與 .snupkg）
dotnet pack .\MorionGraphics.sln -c Release --no-build -o .\artifacts\nupkg --nologo
```

### 效能基準、保真度閘門與互動網頁資料更新

```powershell
# 1. 建置基準測試專案（Release）
dotnet build .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --nologo

# 2. 執行全基準套件功能正確性快速驗證
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --verify

# 3. 執行視覺保真度（22 項硬閘門）與公開標準一致性（8 套 / 135 組向量）
#    產出：artifacts/benchmarks/fidelity-report.json 與 artifacts/fidelity-diffs/index.html
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --fidelity

# 4. 執行全 18 組 BenchmarkDotNet 速度基準（或以 --filter *Canvas2D* 單獨執行特定套件）
#    選配：設定 $env:MORION_AV1_BENCH_DIR 指向 1080p/4K AV1 MP4 資料夾以納入高畫質 AV1 基準
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --filter *

# 5. 執行吞吐量壓力基準：PNG 2K（2560×1440）× 50 幀 與 批次 224×224 × 10,000 張
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --png-2k-50
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --batch-224-10k

# 6. 依最新 Release 實測產物重新產生 docs/benchmarks-data.js、三面板柱狀圖（含 SkiaSharp GPU）、BENCHMARKS.md／BENCHMARKS.zh-TW.md 與 docs/api-data.js
powershell -ExecutionPolicy Bypass -File .\docs\generate-benchmarks-data.ps1
powershell -ExecutionPolicy Bypass -File .\docs\generate-api-data.ps1
```

### 零 GC 熱路徑 API 與 MSBuild 編譯開關

- **零 GC 批次／高色深與串流熱路徑**：於高頻迴圈、GPU 紋理上傳或批次處理中優先使用緩衝區重用 API —— `ImageCodec.TryDecodePixmapInto(...)` / `TryEncodePixmapInto(...)`（支援全部 13 種 `PixelFormat` 與自訂 `rowBytes` 列跨距）、`IAnimatedImageDecoder.TryReadNextFramePixmapInto(...)`、`VideoReader.TryReadNextFramePixmapInto(...)`、`ImageResizer.ResizeInto(...)` 與 `LayerCompositor.CompositeInto(...)`，可消除每幀 LOH 配置與 8-bit 截斷並達成 `0/0/0` GC。
- **SourceGen 編譯期自動註冊**：引用 `Morion.Graphics.Hardware` 或 `Morion.Graphics.Codecs.*` 時，內附 `Morion.Graphics.SourceGen` 會以 `[assembly: MorionPluginInitializer]` 與 `RegisterIfUnset()` 自動註冊一次（零反射、NativeAOT 安全、絕不覆寫自訂提供者）；欲改為純手動初始化可於 `.csproj` 加入 `<MorionAutoRegister>false</MorionAutoRegister>`。
- **Android 硬體裁剪開關**（適用 `PublishTrimmed=true`／NativeAOT）：可透過 MSBuild 屬性 `<MorionEnableAndroidHardware>`、`<MorionEnableAndroidVulkan>`、`<MorionEnableAndroidEgl>`（`true`/`false`）精準控制保留之 Android GPU 後端，讓 ILLink 裁剪未使用之程式碼。

---

## 功能支援度對比（Morion Graphics vs SkiaSharp vs ImageSharp）

圖例：`◯` 完整／內建支援 · `△` 部分支援／需額外套件或受平台限制 · `✕` 不支援

| 功能項目 | Morion Graphics | SkiaSharp | ImageSharp |
| :--- | :---: | :---: | :---: |
| 純託管 C#（零原生動態庫） | ◯ | ✕ | ◯ |
| 2D 向量畫布、PathOps 布林與 Region | ◯ | ◯ | △（`ImageSharp.Drawing`；無 PathOps／Region） |
| 非破壞多圖層文件（遮罩／特效／Undo／`.mld`） | ◯ | ✕ | ✕ |
| GPU 硬體加速 | △（Win／Linux／Android；macOS 未驗證） | ◯ | ✕ |
| 執行期 CPU／GPU 即時切換與自動回退 | ◯ | ✕ | ✕ |
| SkSL 自訂著色器（CPU + GPU） | ◯ | ◯ | ✕ |
| 影像濾鏡與 29 種混合模式 | ◯ | ◯ | △（點陣濾鏡；無 Backdrop／MaskFilter） |
| 經典影像編解碼（PNG、JPEG、WebP、GIF、BMP） | ◯ | ◯ | ◯ |
| 次世代、RAW 與專業圖層編解碼（AVIF、HEIF/H.265、JXL、DNG、PSD/PSB） | ◯（純託管外掛） | △（支援有限／無多圖層 PSD） | ✕ |
| OpenType 複雜排版、BiDi 與彩色／可變字型 | ◯ | △（需搭 `HarfBuzz`） | △（`SixLabors.Fonts`；排版有限） |
| SVG 1.1 DOM 與 Lottie 動畫（3D + 表達式） | ◯ | △（`Skottie`；SVG 需第三方） | ✕ |
| 向量文件匯出（PDF 1.7、SVG、XPS） | ◯ | ◯ | ✕ |
| 視訊解封裝與解碼（IVF / MP4 / AVIS 零配置串流） | ◯ | ✕ | ✕ |
| UI 控制項、多視窗局部放大鏡與原生呈現器 | ◯（WPF／WinForms／WinUI 3／HWND／Android + `MorionPixelLoupe`） | ◯（桌面／行動／MAUI） | ✕ |
| 科學、金融與儀表板圖表（30 種圖表 + PNG/SVG/CSV） | ◯ | ✕ | ✕ |

---

## 贊助支持

如果 Morion Graphics 對你有幫助，歡迎贊助支持持續開發：[Support .Morion. ❤️](https://ko-fi.com/morionl)

---

## 授權條款

採用 [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE)（`LicenseRef-MITNC-1.0`）授權釋出。Copyright (c) 2026 Morion.

`Morion.Graphics.Codecs.Av1`（`dav1d 1.4.1`，BSD-2-Clause）與 `Morion.Graphics.Codecs.Jxl`（`libjxl v0.7.0`，BSD-3-Clause）部分程式碼／係數保留上游版權聲明與授權條款；詳見 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。

**專利聲明：** `Morion.Graphics.Codecs.Hevc` 為獨立實作 ITU-T H.265 / HEVC 規格之純託管編解碼器；商業使用者須自行評估所在地區是否需要 HEVC 相關專利授權。

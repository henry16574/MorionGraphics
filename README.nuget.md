![Morion Graphics Banner](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/morion_graphics_banner.png)

**English** | [繁體中文](https://github.com/henry16574/MorionGraphics/blob/master/README.zh-TW.md) | [Changelog](https://github.com/henry16574/MorionGraphics/blob/master/CHANGELOG.md) | [Benchmarks (Markdown)](https://github.com/henry16574/MorionGraphics/blob/master/BENCHMARKS.md) | [Documentation Website](https://henry16574.github.io/MorionGraphics/) | [Tutorials & Migration](https://henry16574.github.io/MorionGraphics/tutorials.html) | [Interactive Benchmarks](https://henry16574.github.io/MorionGraphics/benchmarks.html) | [API Reference](https://henry16574.github.io/MorionGraphics/api.html)

![Version 1.1.1](https://img.shields.io/badge/version-1.1.1-06B6D4?style=flat-square) ![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square) ![NativeAOT](https://img.shields.io/badge/NativeAOT-ready-2DD4BF?style=flat-square) ![Zero External Deps](https://img.shields.io/badge/deps-0%20external-0EA5E9?style=flat-square) ![License MITNC-1.0](https://img.shields.io/badge/license-MITNC--1.0-38BDF8?style=flat-square) ![Built with Gemini Neon](https://img.shields.io/badge/Built%20with-Gemini%20Neon-8E75B2?style=flat-square&logo=googlegemini&logoColor=white) [![Support .Morion. ❤️](https://img.shields.io/badge/Support%20.Morion.%20%E2%9D%A4%EF%B8%8F-FF5E5B?style=flat-square&logo=ko-fi&logoColor=white)](https://ko-fi.com/morionl)

# Morion Graphics

**Morion Graphics** (`Morion.Graphics` NuGet ecosystem) is a standalone, zero-dependency, pure .NET 10 **NativeAOT** 2D graphics, imaging, filter, typography, vector DOM, Lottie 3D/expression animation, document export, interactive charting / data visualization, and cross-platform hardware acceleration engine.

Built with `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` across the solution, with automatic pure-managed software fallbacks on every hardware path.

> **Note:** **Verified on Windows, WSL2 Ubuntu-24.04, and Android 15/16 emulators (API 35 & 36); macOS code paths (Metal, ImageIO) compile and pass mock unit tests, but have never been run on macOS hardware.**

---

## What's New in `v1.1.1` (`v1.1.0` → `v1.1.1`)

`v1.1.1` is a backward-compatible feature and performance release expanding the ecosystem from 12 to **15 NuGet packages**:

- **New Pure-Managed Charting Suite (`Morion.Graphics.Charts`, `Morion.Graphics.Charts.Native`, `Morion.Graphics.Charts.WindowsDesktop`)**: Three zero-dependency (`unsafe = false`) packages delivering **30 plottables** rendered directly onto `FrameCanvas`, LTTB / Min-Max envelope decimation for 1M+ points, `MultiPlotModel` linked subplot grids, 6 palettes & 8 perceptual colormaps, UI-agnostic `PlotInteractionController` (pan, box zoom, wheel zoom, AutoScale, Undo/Redo, crosshair, hit-testing, draggable overlays), PNG / JPEG / SVG / CSV export, NativeAOT WinUI 3 / Win32 HWND / Android `ANativeWindow` views, and WPF / WinForms interactive controls.
- **Full-Pipeline Cross-Platform Portable `Vector128<T>` SIMD Acceleration**: Added portable `Vector128<T>` hot paths (ARM64 NEON / WASM SIMD128 / SSE2–SSSE3) with `Scalar` equivalence verified across **28 new cross-ISA test suites** covering 2D rasterization, pixel blending, translucent image blit, gradients, typography, filters, resizers, classic codecs (PNG/JPEG/WebP/BMP/GIF), next-gen codecs (AV1/HEVC/JXL/DNG), and D2D1/D3D11 hardware readback swizzle (`HardwareSwizzleVector128`).
- **Runtime Intra-Image Parallelism Control**: Added `MorionExecutionOptions.MaxDegreeOfParallelism` (defaults to `Environment.ProcessorCount` when unset or `<= 0`) with zero-allocation cached `ParallelOptions`.

---

## NuGet Packages (`v1.1.1`)

All 15 distributable libraries share version **`1.1.1`** under the **MIT + NO CLAUDE License (`MITNC-1.0`)**.

| Package | TFM | `unsafe` | DLL Size | Description | Install (`v1.1.1`) |
| :--- | :--- | :--- | ---: | :--- | :--- |
| **`Morion.Graphics`** | `net10.0` | `false` | `2.20 MB` | Core 2D engine, `Layers`, SkSL VM/compiler, classic codecs, OpenType shaping, SVG DOM, UI host abstractions, `MorionPixelLoupe` regional magnifier, and bundled `Morion.Graphics.SourceGen` compile-time plugin auto-registration | `dotnet add package Morion.Graphics --version 1.1.1` |
| **`Morion.Graphics.Codecs.Av1`** | `net10.0` | `true` | `663.5 KB` | Pure-managed AV1 Intra/Inter (8/10/12-bit, multi-tile parallel) AVIF & `av01` zero-allocation video codec (auto-registered via `RegisterIfUnset()`) | `dotnet add package Morion.Graphics.Codecs.Av1 --version 1.1.1` |
| **`Morion.Graphics.Codecs.Hevc`** | `net10.0` | `false` | `238.5 KB` | Pure-managed H.265 / HEIF codec (8/10-bit, `grid`/`auxl`, `hvc1`/`hev1` zero-allocation span decode; auto-registered via `RegisterIfUnset()`) | `dotnet add package Morion.Graphics.Codecs.Hevc --version 1.1.1` |
| **`Morion.Graphics.Codecs.Jxl`** | `net10.0` | `false` | `256.0 KB` | Pure-managed ISO/IEC 18181-1 JPEG XL Modular lossless & VarDCT (8/16-bit, FP16/FP32) codec (auto-registered via `RegisterIfUnset()`) | `dotnet add package Morion.Graphics.Codecs.Jxl --version 1.1.1` |
| **`Morion.Graphics.Codecs.Dng`** | `net10.0` | `false` | `63.5 KB` | Pure-managed Adobe DNG / TIFF-EP 12/14/16-bit RAW codec & DNG 1.4 encoder (auto-registered via `RegisterIfUnset()`) | `dotnet add package Morion.Graphics.Codecs.Dng --version 1.1.1` |
| **`Morion.Graphics.Codecs.Psd`** | `net10.0` | `false` | `79.0 KB` | Pure-managed Adobe Photoshop PSD v1 / PSB v2 codec (1/8/16/32-bit float, CMYK/Lab/Indexed, 4 compressions, Unicode `luni` layer inspection/extraction/compositing & layered encoder; auto-registered via `RegisterIfUnset()`) | `dotnet add package Morion.Graphics.Codecs.Psd --version 1.1.1` |
| **`Morion.Graphics.Lottie`** | `net10.0` | `false` | `95.5 KB` | Pure-managed Lottie animation engine with masks, track mattes, 3D camera/layers & AE JS expressions | `dotnet add package Morion.Graphics.Lottie --version 1.1.1` |
| **`Morion.Graphics.Documents`** | `net10.0` | `false` | `131.0 KB` | Unified `IGraphicsDocument` vector export: PDF 1.7 (CJK font subsetting), SVG & XPS | `dotnet add package Morion.Graphics.Documents --version 1.1.1` |
| **`Morion.Graphics.Video`** | `net10.0` | `false` | `50.0 KB` | Pure-managed IVF / MP4 / AVIS container demuxers (>2GB streaming), seeking & zero-allocation `VideoReader.TryReadNextFramePixmapInto` | `dotnet add package Morion.Graphics.Video --version 1.1.1` |
| **`Morion.Graphics.Hardware`** | `net10.0` | `true` | `490.0 KB` | Toggleable GPU/codec acceleration: Windows D2D1/D3D11/WIC, Linux EGL/Vulkan/native libs, Android Vulkan 1.0 SDF/EGL/GLES3/NDK codecs (`MorionEnableAndroid*` trimming switches), macOS Metal (**unverified on hardware**), with CPU fallback | `dotnet add package Morion.Graphics.Hardware --version 1.1.1` |
| **`Morion.Graphics.Views.Native`** | `net10.0` | `true` | `36.0 KB` | NativeAOT-ready controls & presenters (zero UI framework deps): WinUI 3 `MorionWinUiView` / `SwapChainPanel` (`ComWrappers` + DXGI), Win32 HWND (GDI), and Android `ANativeWindow` | `dotnet add package Morion.Graphics.Views.Native --version 1.1.1` |
| **`Morion.Graphics.Views.WindowsDesktop`** | `net10.0-windows` | `false` | `25.0 KB` | Full-featured `MorionWpfView` (WPF, MVVM `DependencyProperty`s & VSync loop) and `MorionWinFormsView` (WinForms) multi-window/multi-control canvases | `dotnet add package Morion.Graphics.Views.WindowsDesktop --version 1.1.1` |
| **`Morion.Graphics.Charts`** | `net10.0` | `false` | `320.5 KB` | NativeAOT/WASM-ready charting library on `FrameCanvas`: 30 plottables, 8 perceptual colormaps, LTTB/envelope decimation, `MultiPlotModel`, UI-agnostic `PlotInteractionController`, and PNG/JPEG/SVG/CSV exporters | `dotnet add package Morion.Graphics.Charts --version 1.1.1` |
| **`Morion.Graphics.Charts.Native`** | `net10.0` | `false` | `13.0 KB` | NativeAOT-ready native window chart controls & presenters: WinUI 3 `MorionWinUiChartView`, Win32 HWND `MorionWin32ChartPresenter`, and Android `ANativeWindow` `MorionAndroidChartPresenter` | `dotnet add package Morion.Graphics.Charts.Native --version 1.1.1` |
| **`Morion.Graphics.Charts.WindowsDesktop`** | `net10.0-windows` | `false` | `12.0 KB` | Interactive WPF (`MorionWpfChartView`) and Windows Forms (`MorionWinFormsChartView`) chart controls built on `Morion.Graphics.Charts` | `dotnet add package Morion.Graphics.Charts.WindowsDesktop --version 1.1.1` |

> **Total Release DLL footprint (all 15 packages):** **4.61 MB** (`4,725.0 KB` / `4,838,400 bytes`; core `Morion.Graphics.dll` = `2.20 MB` / `2,251.5 KB`; `35` namespaces, `500` public types, `4,367` public members) — pure managed Release DLLs, zero native runtime binaries required.

---

## Architecture & Core Capabilities

- **Core Primitives & Color (`Morion.Graphics`)**: Value-type `Color`/`ColorF`, `RectF`/`RoundRect`, `Transform2D`/`Matrix3x3`/`Matrix4x4F`, `Brush`/`Stroke`/`Paint`/`TextStyle`, `ColorSpace` (sRGB/P3/Rec.2020/ICC), and 13-format `Pixmap` / `PixelConverter` (with flat `w * h` single-pass AVX-512/AVX2/SSSE3/NEON SIMD fast-paths on tight `rowBytes == width * BytesPerPixel` buffers).
- **Drawing IR & Pictures (`Morion.Graphics.Drawing`)**: Reusable `ArrayPool<T>` `CommandBuffer`, `ref struct FrameCanvas` with RAII `using` scopes, classic `Save()`/`Restore()`, circle helpers, and `PictureRecorder` / `RecordedPicture` with 2D BVH culling.
- **Multi-Layer Compositing (`Morion.Graphics.Layers`)**: Non-destructive `LayeredDocument` (`Raster`/`Vector`/`Text`/`Fill`/`Adjustment`/`Group` layers), masks, effects, brush editing, undo history, `.mld` serialization, and zero-GC `LayerCompositor.CompositeInto`.
- **Shaders, Blending & Filters (`Shaders`, `Filters`)**: All 29 Porter-Duff/W3C `BlendMode`s + `IBlender`, LUT gradients, `RuntimeShader` SkSL VM, `SkslCrossCompiler` (HLSL/MSL/GLES/Vulkan), `GpuSkslExecutor`, `ColorFilter`, `MaskFilter`, and `ImageFilter` (blur, shadow, convolution, morphology, displacement, lighting).
- **Imaging & Video (`Imaging`, `Codecs.*`, `Video`)**: Built-in PNG/APNG, JPEG (SOF2/CMYK), WebP (VP8+VP8L+ANIM), BMP, GIF, ICO, WBMP; pluggable NativeAOT AVIF (`Av1`), HEIF (`Hevc`), JXL (Modular + full VarDCT), and DNG RAW; zero-decode `TryReadHeader`, zero-GC `ResizeInto`/`TryDecodeInto`, streaming `ImageCodecReader`, high-bit-depth `Pixmap`, `ImageResizer`, and `VideoReader` (IVF/MP4/AVIS).
- **Vectors, Typography, Lottie & Documents**: `VectorPath`, `PathOps`, 9 `PathEffect`s, `Region`, QR, XXE-safe `SvgDocument`; full OpenType (`GSUB`/`GPOS`, BiDi, complex scripts, WOFF2, Variable/Color fonts, `TextBlob`); `LottieAnimation` (3D camera + AE JS expressions); unified `PdfDocumentWriter` / `SvgDocumentWriter` / `XpsDocumentWriter`.
- **Scientific, Financial & Dashboard Charting (`Charts*`)**: Pure-managed `Morion.Graphics.Charts` renders **30 plottables** directly onto `FrameCanvas` (LTTB / Min-Max envelope decimation, `MultiPlotModel` linked subplot grids, 6 palettes & 8 perceptual colormaps, `ChartStatistics` / `ChartDataGen`, UI-agnostic `PlotInteractionController`, and PNG/JPEG/SVG/CSV exporters), paired with `Morion.Graphics.Charts.Native` (`MorionWinUiChartView`, `MorionWin32ChartPresenter`, `MorionAndroidChartPresenter`) and `Morion.Graphics.Charts.WindowsDesktop` (`MorionWpfChartView`, `MorionWinFormsChartView`).
- **Hardware Acceleration & Cross-Platform Views (`Hardware`, `Views*`)**: Runtime-toggleable Windows (`D2D1`/`D3D11`/`WIC`), Linux (`EGL`/`Vulkan 1.0 SDF`/native libs), Android (`Vulkan 1.0 SDF`/`EGL`/`GLES3`/NDK `AImageDecoder` & `AndroidBitmap_compress`, `AndroidNativeWindowSurfacePresenter`, `/system/fonts`, `MorionEnableAndroidHardware`/`Vulkan`/`Egl` trimming switches), and macOS (`Metal`/`ImageIO`, **unverified on hardware**) backends with automatic CPU fallback, plus `MorionWpfView` and `MorionWinFormsView`. See [Tutorials & SkiaSharp Migration](https://henry16574.github.io/MorionGraphics/tutorials.html) and [Benchmarks](https://henry16574.github.io/MorionGraphics/benchmarks.html).

---

## Verification Status & Known Limitations

| Environment | Status |
| :--- | :--- |
| **Windows (x64)** | Verified on `v1.1.1` (0 warnings Release build across 20 projects; `2,075` passed, `0` failed, `70` skipped, `2,145` total; includes Charts & 28 cross-ISA `Vector128<T>` suites, ILLink trimming tests, SourceGen auto-init tests, ZLib/DEFLATE interop tests, and D3D11 GPU tests). |
| **WSL2 Ubuntu-24.04 (Linux x64)** | Verified on `v1.1.0` (0 warnings Release build; `1,466` passed, `0` failed, `30` skipped, `1,496` total; Linux EGL/Vulkan & external codec cross-checks). |
| **Android 15 & 16 Emulators** | Verified on `v1.1.0` with `Morion_API35_Phone` (API 35, RTX 4090 `-gpu host`: `1,384` passed, `0` failed, `87` skipped, `1,471` total) & `Morion_API36_Phone` (API 36, RTX 4090 `-gpu host`, `AndroidHardwareIntegrationTests`: `19/19` passed). |
| **macOS** | Unverified on hardware (compiles and passes mock unit tests only; no macOS host available). |

### Latest Benchmark Highlights (`2026-12-23`)

Measured on **AMD Ryzen 7 9800X3D** (8C/16T) + **NVIDIA GeForce RTX 4090** (Windows 11, `.NET 10.0.16`, `BenchmarkDotNet v0.15.8`, `SkiaSharp 4.156.1` CPU Raster + OpenGL 4.6 GPU Ganesh). Full tables covering all **18 BenchmarkDotNet suites** (`96` scenarios, `254` measurements, `0 NA`), GPU-vs-GPU Submit & Readback breakdowns, fidelity gates, and public standards are available in Markdown (**[BENCHMARKS.md](https://github.com/henry16574/MorionGraphics/blob/master/BENCHMARKS.md)**) and interactively in **[Interactive Benchmarks](https://henry16574.github.io/MorionGraphics/benchmarks.html)**.

- **Pure C# Software vs SkiaSharp CPU & Windows WIC**: Faster on **`80 / 80`** (**100%**) compared BenchmarkDotNet scenarios — **`4.20×` geometric mean** across all 80 workloads; sweeps **`8 / 8`** BenchmarkDotNet WIC comparisons (plus 2K PNG encode/decode) at **`1.97×`** faster than WIC geometrically, powered by a pure-managed RFC 1950/1951 block-level DEFLATE encoder (`5.97×` vs SkiaSharp / `1.60×` vs WIC on 1024×768 PNG encode while `11.2%` smaller than WIC).
- **GPU Async Submit (Morion D3D11/D2D1 vs SkiaSharp OpenGL 4.6 · Same `8` 2D Scenes on RTX 4090)**: Morion's zero-GC D3D11 Instanced Analytic-SDF Batcher + `2048×2048 R8` Path Mask Atlas + D2D1.2 Geometry Realization Cache averages **`50.26×`** vs SkiaSharp CPU (peaking at **`134.58×`** `HD 720p`, **`110.74×`** `SpriteBlit`, **`82.36×`** `RadialGradient`, **`75.06×`** `UiDashboard`, **`53.41×`** `FillRect`). Head-to-head against SkiaSharp OpenGL 4.6 GPU Submit (**`23.26×`** vs CPU), Morion sweeps **`8 / 8` scenes** with a **`2.16×`** geometric mean speedup (peaking at **`3.83×`** `FillRect_500`, **`3.03×`** `VectorPath_24Paths`, **`2.76×`** `RadialGradient_32Circles`, **`2.40×`** `HD 720p`, **`1.96×`** `SaveLayer`, **`1.81×`** `UiDashboard`, **`1.60×`** `SpriteBlit`, **`1.09×`** `TransformStack`, all at **`0 B` GC**).
- **GPU + CPU Readback End-to-End (Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · All `11` GPU Scenes)**: When rendered pixels return to CPU RAM (headless export, thumbnails, SkSL generation, filters), Morion sweeps **`11 / 11` scenes** with a **`3.13×`** geometric mean speedup over SkiaSharp OpenGL+Readback (peaking at **`3.73×`** `VectorPath_24Paths`, **`3.63×`** `UiDashboard`, **`3.55×`** `FillRect_500`, **`3.54×`** `RadialGradient`, **`3.46×`** `GaussianBlur`, **`3.43×`** `HD 720p`, **`3.25×`** `SpriteBlit`, **`3.24×`** `ColorMatrix`, **`3.05×`** `TransformStack`, **`2.80×`** `SaveLayer`, and **`1.58×`** `SkSL HLSL`).
- **Fidelity & Standards (`--fidelity`)**: **`30 / 30 PASS`** — **`22 / 22`** visual/perceptual fidelity gates (PSNR/SSIM/ΔE₀₀/IoU) + **`8 / 8`** public standards suites covering **`135 / 135`** official vectors (`libjpeg-turbo`, `libwebp`, `dav1d`, `libde265`, `libjxl`, `Ghostscript`, `Edge`).

![Morion Graphics Pure C# Software and GPU Hardware vs SkiaSharp CPU and OpenGL GPU 3-Panel Bar Chart](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/benchmark_speedup_en.svg)

- **High-Throughput Batch & Standalone Workloads**:
  - **Batch 224×224 × 10,000 (`--batch-224-10k`)**: Canvas 2D Render **`3.45×`** (1T `62.9 ms`, `158,865 img/s`; parallel **`1,448,310 img/s`**), Resize Bilinear **`3.88×`** / CatmullRom **`10.66×`** (1T; parallel zero-GC up to **`108,579 img/s`**), PNG Encode **`4.59×`** (parallel **`6,890 img/s`**, `51.99×`), JPEG/PNG decode **`1.74×` / `1.63×`** (1T; parallel **`108,836` / `42,411 img/s`**), Multi-Layer Composite **`25,338 img/s`** (parallel, `0/0/0` GC).
  - **PNG 2K × 50 (`--png-2k-50`)**: 1T Encode **`5.29×`** (`65.94 ms/img`, **`1.48×` faster** and **`14.1%` smaller** than Windows WIC `97.79 ms/img`, `0/0/0` GC; Opt-In Parallel **`48.12×`** `7.25 ms/img`; `Parallel.For` **`55.22×`** **`158 img/s`**) / Decode **`1.64×`** (parallel **`787 img/s`**).
  - **AV1 Video (`av01`, bit-exact vs `dav1d`)**: 1080p 30f **`344 fps`** (`87.18 ms`) · 4K 15f **`173 fps`** (`86.51 ms`) with zero-GC `ReusedBuffer`.

#### Per-Category & GPU-vs-GPU Speedup Breakdown (Full Tables in [BENCHMARKS.md](https://github.com/henry16574/MorionGraphics/blob/master/BENCHMARKS.md))

| Major Category (`n`) | Pure C# SW GeoMean | SW Range | Apples-to-Apples GPU / HW Subset | Representative Workloads |
| :--- | :---: | :---: | :---: | :--- |
| **SkSL Shaders** (`1`) | **`12.1×`** | `12.1×` | `1/1`: **`24.9×`** HLSL (**`1.58×`** vs Skia GL RB) | `SkSL 256×256` (SW `145.1 μs`, `0 B` vs Skia CPU `1,750 μs`; HLSL `70.3 μs` vs Skia GL RB `110.7 μs`) |
| **Image Resizing** (`5`) | **`11.2×`** | `4.0–30.8×` | SW-only | `CatmullRom 512→768` (`18.7×`), `Mitchell 333→997` (`30.8×`), `Bilinear 512→1024` (`4.0×`) |
| **Documents & PDF/SVG** (`10`) | **`7.2×`** | `1.3–156×` | SW-only | `PDF 5p` (`1.61×`), `PDF+SVG FHD` (`33.5×`), `SVG VectorPage` (`147.5×`) |
| **Vectors & PathOps** (`12`) | **`7.1×`** | `1.4–84.8×` | `1/12`: **`30.0×`** GPU Sub (**`3.03×`** Sub / **`3.73×`** RB vs Skia GL) | `PathOps Union/Diff/Xor` (`50.4–84.8×`), `VectorPath 24` (`2.57×` SW / **`30.0×`** D3D11 Atlas vs `9.92×` Skia GL Sub) |
| **Typography** (`7`) | **`4.7×`** | `1.5–77.2×` | SW-only | `MixedScripts 100` (`5.54×`, `0 B`), `MeasureText 100` (`8.97×`, `0 B`), `TextBlob 30L` (`2.18×`) |
| **Canvas 2D** (`14`) | **`4.4×`** | `1.8–55.4×` | `7/14`: **`54.1×`** GPU Sub (**`2.06×`** Sub / **`3.31×`** RB vs Skia GL) | `HD 720p` (**`134.6×`** vs `56.0×`), `SpriteBlit` (**`110.7×`** vs `69.3×`), `RadialGradient` (**`82.4×`** vs `29.8×`), `FillRect` (**`53.4×`** vs `14.0×`) |
| **Codecs & Pixels** (`20`) | **`2.3×`** | `1.1–13.3×` | `8/20`: **`3.24×`** SW → `1.64×` (WIC CPU, `8/8` SW sweep) | JPEG/PNG/WebP Dec (`2.66×`/`1.74×`/`1.13×`) & Enc (`3.42×`/`5.97×`/`6.31×`), `PixelConvert` (`1.75–4.14×`) |
| **Filters & Blur** (`11`) | **`2.2×`** | `1.0–5.8×` | `2/11`: **`3.35×`** vs Skia GL RB (D3D11 HLSL Upload+RB) | `GaussianBlur 512² σ=4` (SW `104 μs`; HLSL+RB `202 μs` vs Skia GL RB `698 μs`), `ColorMatrix` (`199 μs` vs `645 μs`) |

### Image Codecs

- **Built-in core formats (`Morion.Graphics`)**: PNG (incl. APNG), JPEG (Baseline / Progressive SOF2 / CMYK), WebP (VP8L lossless, VP8 lossy, Alpha & animation), BMP, GIF, ICO, WBMP.
- **Pluggable next-gen plugins** (zero-reflection, NativeAOT; **automatically discovered at compile time** by `Morion.Graphics.SourceGen` bundled in `Morion.Graphics` and registered via non-overwriting `RegisterIfUnset()` — custom providers registered manually are never overwritten; opt out via `<MorionAutoRegister>false</MorionAutoRegister>`):
  - **AVIF / AV1** (`Morion.Graphics.Codecs.Av1`): Still-image lossless/lossy codec & bit-exact Intra/Inter (8/10/12-bit, multi-tile parallel) `av01` video track decoder.
  - **HEIF / H.265** (`Morion.Graphics.Codecs.Hevc`): 8/10-bit still/animated codec, `grid`/`auxl` & `hvc1`/`hev1` video tracks.
  - **JPEG XL** (`Morion.Graphics.Codecs.Jxl`): Modular lossless/lossy (8/16-bit, FP16/FP32), animation & XYB VarDCT codec.
  - **Adobe DNG / TIFF-EP** (`Morion.Graphics.Codecs.Dng`): 12/14/16-bit RAW decoding (Deflate / SOF3 / Bayer demosaic) & DNG 1.4 encoder.
  - **Adobe Photoshop PSD / PSB** (`Morion.Graphics.Codecs.Psd`): 1/8/16/32-bit float, Bitmap / Grayscale / Indexed / RGB / CMYK / Lab, Raw / PackBits / ZIP / ZIP horizontal prediction, UTF-16BE Unicode (`luni`) layer inspection & per-layer extraction, automatic merged-less layer compositing, and single/multi-layer PSD v1 & PSB v2 encoding.
- **Native codec delegation (`Morion.Graphics.Hardware`)**: Supports Windows WIC, Linux native libraries, Android NDK `libjnigraphics.so` (`AImageDecoder` / `AndroidBitmap_compress`, with managed AVIF fallback to avoid Android 15 color-matrix distortion), & macOS ImageIO (unverified on hardware), falling back to pure-managed codecs when disabled or unavailable.

### GPU / Hardware Acceleration

| Backend | Scope | Status / Notes |
| :--- | :--- | :--- |
| **Windows** (`D3D11` / `D2D1` / `HLSL`) | D3D11 Instanced Analytic-SDF batching, R8 Path Mask Atlas, D2D1.2 Geometry Realization, HLSL separable filters & SkSL→HLSL shaders | Verified on Windows (`19/19` GPU sweep vs SkiaSharp OpenGL 4.6, `0 B` steady-state GC) |
| **Linux** (`EGL / GLES3`, `Vulkan 1.0`) | 2D primitives, gradients, images & software overlay compositing | Verified on WSL2 (unsupported ops fall back to software) |
| **Linux** (`VA-API`) | Device capability probe only; codecs run via native libs or software | Hardware bitstream decode not enabled |
| **Android** (`Vulkan 1.0`, `EGL / GLES3`, `SkSL→GLES3`) | 2D SDF rendering, SkSL GLES3 execution & `ANativeWindow` presenter | Verified on API 35 & 36 emulators (`-gpu host`, RTX 4090; unsupported ops fall back to software) |
| **macOS** (`Metal`) | 2D SDF & SkSL RenderPass pipeline | Unverified on hardware (compile & mock tests only) |

---

## Quick Start

### 1. 2D Surface Rendering (with Safe Hardware Fallback)

```csharp
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

// No boilerplate needed: referencing Morion.Graphics.Hardware auto-registers via SourceGen + RegisterIfUnset().
// Call HardwareAccelerationBootstrap.Register() only if you want to explicitly override an existing provider.
// Set <MorionAutoRegister>false</MorionAutoRegister> in your .csproj to opt out.

// Uses Direct2D/D3D11 (Windows), EGL/GLES3 or Vulkan 1.0 SDF (Linux/Android), or Metal SDF (macOS, unverified on hardware); falls back to Software safely
using GraphicsSurface surface = GraphicsSurface.Create(800, 450, useHardware: true);
using (FrameCanvas canvas = surface.BeginFrame())
{
    canvas.Clear(Color.Rgb(10, 14, 24));
    canvas.FillLinearGradient(
        new RectF(24f, 24f, 752f, 402f), 25f, 16f,
        [new(0f, Color.Rgb(14, 116, 144)), new(1f, Color.Rgb(15, 23, 42))]);
    canvas.StrokeRoundRect(new RectF(24f, 24f, 752f, 402f), 16f, new Stroke(Color.Rgb(56, 189, 248), 2f));
    canvas.DrawText("Morion Graphics v1.1.1", new RectF(48f, 180f, 704f, 48f),
        new TextStyle("Segoe UI", 28f, Color.White, Weight: 700, Align: TextAlign.Center));
}

byte[] rgba = new byte[surface.Width * surface.Height * 4];
surface.TryCopyRgba(rgba);
File.WriteAllBytes("hello.png", ImageCodec.EncodePng(rgba, surface.Width, surface.Height));
```

### 2. Cross-Platform SkSL Execution & Capability Inspection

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

### 3. Pure-Managed Adobe PSD/PSB, DNG RAW, Pluggable Next-Gen Codecs & Lottie 3D

```csharp
using Morion.Graphics.Codecs.Av1;
using Morion.Graphics.Codecs.Dng;
using Morion.Graphics.Codecs.Hevc;
using Morion.Graphics.Codecs.Jxl;
using Morion.Graphics.Codecs.Psd;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;

// Zero boilerplate: referencing Morion.Graphics.Codecs.* auto-registers via Morion.Graphics.SourceGen + RegisterIfUnset()
// Pure-managed Adobe Photoshop PSD/PSB (8/16/32-bit & Unicode layers), DNG RAW, HEIF (H.265), and JXL encode/decode
byte[] psdBytes = ImageCodec.EncodePsd(img, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _);
byte[] dngBytes = ImageCodec.EncodeDng(img, new CodecOptions(HardwareCodecMode.SoftwareOnly), out _);
byte[] heicBytes = ImageCodec.EncodeHeif(img, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100), out _);
byte[] jxlBytes = ImageCodec.EncodeJxl(img, new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 100), out _);
ImageCodec.TryDecodePixmapInto(psdBytes, bgraSpan, out PixmapInfo psdInfo, out _, PixelFormat.Bgra8888, destinationRowBytes: alignedStride);
PsdCodec.TryReadDocumentInfo(psdBytes, out PsdDocumentInfo? psdDoc, out _);

// Lottie with AE JS expressions & 3D Camera projection
LottieAnimation anim = LottieAnimation.Parse(File.ReadAllText("scene3d.json"));
RgbaImage frame30 = LottieRenderer.RenderFrameToImage(anim, frame: 30f);
```

### 4. Interactive Charting & Export (`Morion.Graphics.Charts`)

```csharp
using Morion.Graphics.Charts.Core;
using Morion.Graphics.Charts.WindowsDesktop;

var plot = new PlotModel { Title = "Signal Telemetry" };
plot.Add.Signal(Enumerable.Range(0, 1000).Select(i => Math.Sin(i * 0.05)).ToArray(), label: "Ch 1");
plot.AutoScale();

plot.SavePng("chart.png", 800, 480);
string svg = plot.GetSvgText(800, 480);

// Host interactively in WPF (or MorionWinFormsChartView / MorionWinUiChartView)
var wpfChart = new MorionWpfChartView(plot);
```

---

## Showcase Gallery

Generated directly by `samples/Morion.Graphics.Showcase`:

| Feature Parity Board | Hardware GPU & Codec Switch |
| :---: | :---: |
| ![Features Showcase](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/showcase/morion_features_showcase.png) | ![GPU Showcase](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/showcase/morion_gpu_showcase.png) |

| Studio Vector & Glass Pipeline | Complex Typography & BiDi | Image Effects Wall |
| :---: | :---: | :---: |
| ![Studio](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/showcase/studio.png) | ![Typography](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/showcase/typography.png) | ![Effects Wall](https://raw.githubusercontent.com/henry16574/MorionGraphics/master/docs/assets/showcase/effects_wall.png) |

---

## Commands & Usage Guide (Build, Test, Benchmarks & Docs)

### Build, Test & Showcase

```powershell
# Build all 20 solution projects (Release, Warnings as Errors)
dotnet build .\MorionGraphics.sln -c Release --nologo

# Run the full unit test suite on Windows / Linux (MSTest + NSubstitute)
dotnet test .\MorionGraphics.sln -c Release --no-build --nologo

# Run interactive Desktop Multi-Window / Multi-Control / Pixel Loupe sample (WPF / WinForms / headless STA --verify)
dotnet run --project .\samples\Morion.Graphics.DesktopSample\Morion.Graphics.DesktopSample.csproj -c Release
dotnet run --project .\samples\Morion.Graphics.DesktopSample\Morion.Graphics.DesktopSample.csproj -c Release -- --winforms
dotnet run --project .\samples\Morion.Graphics.DesktopSample\Morion.Graphics.DesktopSample.csproj -c Release -- --verify

# Run Android emulator tests via standalone .NET 10 linux-bionic-x64 runner (API 35 / API 36)
powershell -ExecutionPolicy Bypass -File .\scripts\Run-AndroidTests.ps1 -AvdName Morion_API35_Phone -GpuMode host

# Run Showcase app and regenerate sample outputs
dotnet run --project .\samples\Morion.Graphics.Showcase\Morion.Graphics.Showcase.csproj -c Release -- .\artifacts\showcase

# Pack all 15 NuGet packages (v1.1.1 .nupkg + .snupkg)
dotnet pack .\MorionGraphics.sln -c Release --no-build -o .\artifacts\nupkg --nologo
```

### Benchmarks, Fidelity Gates & Website Data Generation

```powershell
# 1. Build benchmark runner (Release)
dotnet build .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --nologo

# 2. Functional correctness verification across all benchmark suites
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --verify

# 3. Visual fidelity (22 gates) & public standards conformance (8 suites / 135 vectors)
#    Outputs: artifacts/benchmarks/fidelity-report.json & artifacts/fidelity-diffs/index.html
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --fidelity

# 4. Run all 18 BenchmarkDotNet speed suites (or pass --filter *Canvas2D* for a subset)
#    Optional: set $env:MORION_AV1_BENCH_DIR to a folder containing 1080p/4K AV1 MP4 clips
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --filter *

# 5. Throughput stress benchmarks: PNG 2K (2560×1440) × 50 frames & Batch 224×224 × 10,000 images
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --png-2k-50
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --batch-224-10k

# 6. Regenerate docs/benchmarks-data.js, 3-panel SVG charts (incl. SkiaSharp GPU), BENCHMARKS.md / BENCHMARKS.zh-TW.md, and docs/api-data.js
powershell -ExecutionPolicy Bypass -File .\docs\generate-benchmarks-data.ps1
powershell -ExecutionPolicy Bypass -File .\docs\generate-api-data.ps1
```

### Zero-GC Hot-Path APIs & MSBuild Configuration Switches

- **Zero-GC High-Bit-Depth & Streaming Hot Paths**: Reuse pre-allocated buffers in loops and GPU texture uploads with `ImageCodec.TryDecodePixmapInto(...)` / `TryEncodePixmapInto(...)` (all 13 `PixelFormat`s + custom `rowBytes` stride), `IAnimatedImageDecoder.TryReadNextFramePixmapInto(...)`, `VideoReader.TryReadNextFramePixmapInto(...)`, `ImageResizer.ResizeInto(...)`, and `LayerCompositor.CompositeInto(...)` (`0/0/0` GC, zero 8-bit truncation).
- **SourceGen Auto-Registration**: Referencing `Morion.Graphics.Hardware` or `Morion.Graphics.Codecs.*` automatically registers each plugin once via `[assembly: MorionPluginInitializer]` + `RegisterIfUnset()` (zero reflection, NativeAOT-safe, never overwrites custom providers). Opt out in your `.csproj` with `<MorionAutoRegister>false</MorionAutoRegister>`.
- **Android Hardware Trimming Switches** (for `PublishTrimmed=true` / NativeAOT): Control which Android hardware paths are retained via MSBuild properties `<MorionEnableAndroidHardware>`, `<MorionEnableAndroidVulkan>`, and `<MorionEnableAndroidEgl>` (`true`/`false`), keeping unused GPU backends trimmable by ILLink.

---

## Feature Support Comparison (Morion Graphics vs SkiaSharp vs ImageSharp)

Legend: `◯` Full / Built-in support · `△` Partial / Extra package or platform-limited · `✕` Not supported

| Feature | Morion Graphics | SkiaSharp | ImageSharp |
| :--- | :---: | :---: | :---: |
| Pure Managed C# (Zero Native Binaries) | ◯ | ✕ | ◯ |
| 2D Vector Canvas, PathOps & Regions | ◯ | ◯ | △ (`ImageSharp.Drawing`; no PathOps/Region) |
| Non-Destructive Multi-Layer Document (Masks/Effects/Undo/`.mld`) | ◯ | ✕ | ✕ |
| GPU Hardware Acceleration | △ (Win/Linux/Android; macOS unverified) | ◯ | ✕ |
| Runtime CPU/GPU Live Toggle & Auto Fallback | ◯ | ✕ | ✕ |
| SkSL Custom Shaders (CPU + GPU) | ◯ | ◯ | ✕ |
| Image Filters & 29 Blend Modes | ◯ | ◯ | △ (Raster filters; no Backdrop/MaskFilter) |
| Classic Codecs (PNG, JPEG, WebP, GIF, BMP) | ◯ | ◯ | ◯ |
| Next-Gen, RAW & Layered Codecs (AVIF, HEIF/H.265, JXL, DNG, PSD/PSB) | ◯ (Pure-managed plugins) | △ (Limited / no layered PSD) | ✕ |
| OpenType Shaping, BiDi & Color/Variable Fonts | ◯ | △ (Needs `HarfBuzz`) | △ (`SixLabors.Fonts`; limited shaping) |
| SVG 1.1 DOM & Lottie Animation (3D + Expressions) | ◯ | △ (`Skottie`; 3rd-party SVG) | ✕ |
| Vector Document Export (PDF 1.7, SVG, XPS) | ◯ | ◯ | ✕ |
| Video Demux & Decode (IVF / MP4 / AVIS Zero-Alloc Streaming) | ◯ | ✕ | ✕ |
| UI Controls, Multi-Window Pixel Loupe & Presenters | ◯ (WPF/WinForms/WinUI 3/HWND/Android + `MorionPixelLoupe`) | ◯ (Desktop/Mobile/MAUI) | ✕ |
| Scientific, Financial & Dashboard Charting (30 Plottables + PNG/SVG/CSV) | ◯ | ✕ | ✕ |

---

## Support

If you find Morion Graphics useful, consider supporting its development: [Support .Morion. ❤️](https://ko-fi.com/morionl)

---

## License

Licensed under the [MIT + NO CLAUDE License (MITNC-1.0)](https://github.com/henry16574/MorionGraphics/blob/master/LICENSE) (`LicenseRef-MITNC-1.0`). Copyright (c) 2026 Morion.

Portions of `Morion.Graphics.Codecs.Av1` (`dav1d 1.4.1`, BSD-2-Clause) and `Morion.Graphics.Codecs.Jxl` (`libjxl v0.7.0`, BSD-3-Clause) retain their upstream copyright notices and license terms; see [THIRD-PARTY-NOTICES.txt](https://github.com/henry16574/MorionGraphics/blob/master/THIRD-PARTY-NOTICES.txt).

**Patent Notice:** `Morion.Graphics.Codecs.Hevc` implements the ITU-T H.265 / HEVC specification independently; commercial users are responsible for assessing applicable HEVC patent licensing in their jurisdiction.

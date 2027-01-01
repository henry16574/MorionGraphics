# Changelog

**English** | [繁體中文](CHANGELOG.zh-TW.md)

All notable package additions, architectural upgrades, and release changes across the **Morion Graphics** ecosystem are documented in this file.

## `v1.2.1` (2027-01-02) — Patch Release from `v1.2.0` to `v1.2.1`

`v1.2.1` is a backward-compatible patch release resolving 8xAA rasterization flatten tolerance and Ubuntu 26.04 CI dependencies.

- **8xAA SweepGradient / Bezier Flatten Tolerance**: Tightened `VectorPathRasterizer` edge flattening tolerance (`ExtractEdges`, `AnalyticSolid`, `CoverageTile`) from `0.25f` to `0.0625f` (half an 8xAA sub-scanline) so non-recursive Wang's Theorem Bezier flattening matches analytic SDF/ellipse fringe coverage without Straight-RGBA 1-pixel misses.
- **Ubuntu 26.04 CI & Cross-Platform Matrix**: Fixed Ubuntu apt package name (`v4l2-utils` → `v4l-utils`), added `xauth` and `libfontconfig1` for `--no-install-recommends xvfb-run` / `Avalonia.Skia` on Ubuntu 26.04, and added `Morion.Graphics.Photo` and `Morion.Graphics.Hardware.Cuda` to cross-platform CI build matrices.

## `v1.2.0` (2027-01-01) — What's New from `v1.1.1` to `v1.2.0`

`v1.2.0` is a backward-compatible release coordinated with **Morion.Graphics.CV**, focusing on ecosystem capability expansion (15 → **25 NuGet packages**, **5.44 MB** / `5,702,144 bytes` total Release DLLs across `46` namespaces, `626` public types, and `5,353` public members), zero-allocation SIMD performance improvements, and bug fixes.

### 1. Capability Expansion (Coordinated with `Morion.Graphics.CV`)
- **10 New Distributable Packages**: Added `Morion.Graphics.Codecs.Avc` (H.264 / `avc1` + isolated alpha DPB), `Codecs.Tiff` (TIFF 6.0 / BigTIFF), `Codecs.Exr` (OpenEXR 2.0 HDR), `Codecs.Jp2` (JPEG 2000), `Morion.Graphics.Photo` (edge-preserving & computational photography filters with 5 border modes), `Morion.Graphics.Capture` (Media Foundation / V4L2 / AVFoundation camera capture), `Morion.Graphics.Hardware.Cuda` (`NVDEC` / `NVENC`), and cross-platform `Views.Avalonia`, `Views.Maui`, and `Views.Unity` bridges.
- **Core Imaging, Video Muxers & Native Hosts**: Added `PnmCodec`, `RadianceHdrCodec`, 5-tier SIMD `BayerDemosaic`, `HdrTonemapper`, `AutoWhiteBalance`, `ColorMaps`, `ColorSpaceConversions`, `YuvPixelConverter` (`Bgr888` / `Nv12` / `I420`), ECC 200 `DataMatrixEncoder`, `IVideoFrameEncoder`, `StreamingMp4Muxer` / `StreamingIvfWriter` / `MjpegAviMuxer`, and `INativeWindowHost` (Win32 / X11 / Cocoa / ROI selector).

### 2. Performance Improvements
- **Vector, Resizing & Next-Gen Codec Zero-Allocation**: Non-recursive Wang's Theorem + 4-wide `Vector128<float>` Horner `VectorPath.FlattenInto` accelerates `PathStroker_Morion` to **`3.727 μs`** (**`2.03×` faster** than prior record, **`4.37×`** vs SkiaSharp CPU; `0 B` odd-dash `*Into`); `[NoInlining]` `Parallel.For` closure isolation brings `Jxl_Encode_VarDctLossyQ85_Morion_Into` (`26.47 μs`) and `ImageResizer.ResizeInto` to **`0 B`**; `ArrayPool`-backed `Jp2` Tier-2 plane buffers eliminate multi-MB LOH allocations.
- **5-Tier SIMD Video & Color Operators**: Added 5-tier SIMD `VideoAlphaPlaneHelper.ScatterAlpha` (**`22.86×`** faster 1080p limited-range decode at `92.66 μs`, `0 B`), SIMD `AutoWhiteBalance.GrayWorldInto` & unrolled `SimpleInto` (`0 B`), and converted 97 hot `static readonly Vector*` fields into `[AggressiveInlining]` properties.

### 3. Bug Fixes & Edge-Case Hardening
- **Codec Options & Alpha Preservation**: Wired `CodecOptions` compression settings across `TiffSoftwareImageCodec` and `ExrSoftwareImageCodec`, and fixed `ExrSoftwareImageCodec.TryEncodeRgba` / `TryEncodeRgbaInto` to preserve Straight RGBA (`AlphaType.Unpremultiplied`) without double-premultiplication.
- **Buffer Overlap, Cross-ISA & UI Fixes**: Added self-aliasing / partial-overlap and `NaN` guards to `PhotoFilters.GuidedFilterInto` and `AutoWhiteBalance`, guarded all `Vector128.ShuffleNative` sites for `x86-64-v1` SSE2-only CPUs (verified across all 5 Cross-ISA tiers), fixed `!OperatingSystem.IsAndroid() && OperatingSystem.IsLinux()` check order, and fixed live `Plot` setter rebinding in `PlotInteractionController` and desktop chart views.
## `v1.1.1` (2026-12-30) — What's New from `v1.1.0` to `v1.1.1`

`v1.1.1` is a backward-compatible feature and performance release expanding the ecosystem from 12 to **15 NuGet packages** (**4.61 MB** / `4,838,400 bytes` total pure-managed Release DLLs across `35` namespaces, `500` public types, and `4,367` public members) with zero breaking API changes.

### 1. New Pure-Managed Charting Suite (`Morion.Graphics.Charts`, `Morion.Graphics.Charts.Native`, `Morion.Graphics.Charts.WindowsDesktop`)
- **`Morion.Graphics.Charts` (`320.5 KB`, `unsafe = false`, NativeAOT/WASM-ready)**: Renders directly onto `FrameCanvas` with zero external dependencies.
  - **30 Plottables via `PlotModel.Add`**: `Signal`, `SignalXY`, `Scatter`/`ScatterLine`, `Bars`/`HorizontalBars`/`StackedBars`, `Histogram`, `Candlestick`/`Ohlc`, `Heatmap`, `Pie`/`Donut`, `FillY`, `ErrorBars`, `AxisLine` (`HorizontalLine`/`VerticalLine`), `AxisSpan` (`HorizontalSpan`/`VerticalSpan`), `Crosshair`, `Annotation`, `DataStreamer`, `Sparkline`, `ProgressBar`/`ProgressBars`, `RadialGauge`, `BoxPlot`, `ViolinPlot`, `Radar`, `Waterfall`, `Funnel`, `Treemap`, `Bubble`, `StackedArea`, `StepLine`, `Lollipop`, `Bullet`, and `Polar`.
  - **High-Density Decimation, Multi-Plot Layouts & Scales**: LTTB and Min/Max envelope decimation for 1M+ point series (`PlotDecimation`), `MultiPlotModel` subplot grids with linked X/Y axes, `Linear` / `Log10` / `DateTime` / `Categorical` axis scales, and 6 discrete palettes plus 8 perceptual colormaps (`Viridis`, `Plasma`, `Inferno`, `Turbo`, `Coolwarm`, `Grayscale`, `Magma`, `Cividis`).
  - **Statistics, Interaction & Multi-Format Export**: `ChartStatistics` / `ChartDataGen` (Histogram, BoxSummary, Gaussian KDE, Squarified Treemap); UI-agnostic `PlotInteractionController` (pan, box zoom, cursor wheel zoom, AutoScale, Undo/Redo history, live crosshair, nearest-point hit-testing, and draggable axis lines/spans/annotations); and PNG / JPEG / SVG / CSV export (`RenderToImage`, `GetPngBytes`, `GetJpegBytes`, `GetSvgText`, `GetCsvText`, `SavePng`, `SaveJpeg`, `SaveSvg`, `SaveCsv`).
- **`Morion.Graphics.Charts.Native` (`13.0 KB`, `unsafe = false`, NativeAOT)**: Native window chart controls and presenters built on `Morion.Graphics.Views.Native` — WinUI 3 `MorionWinUiChartView`, Win32 HWND `MorionWin32ChartPresenter`, and Android `ANativeWindow` `MorionAndroidChartPresenter`.
- **`Morion.Graphics.Charts.WindowsDesktop` (`12.0 KB`, `unsafe = false`, `net10.0-windows`)**: Zero-dependency interactive WPF (`MorionWpfChartView`) and Windows Forms (`MorionWinFormsChartView`) chart controls built on `Morion.Graphics.Views.WindowsDesktop`.

### 2. Full-Pipeline Cross-Platform Portable `Vector128<T>` SIMD Acceleration
- Added portable `Vector128<T>` hot paths targeting ARM64 NEON, WASM SIMD128, and SSE2/SSSE3 (with `Scalar` reference paths verified bit-exact / `<= 1 LSB` across 28 new cross-ISA test suites):
  - **2D Software Rasterization & Typography**: Pixel blending, translucent image blit, linear/radial/sweep gradients, analytic vector path coverage, glyph blit, and TrueType glyph outline decoding.
  - **Image Filters, Resizers & Pixel Conversion**: Fast integer blur, fused transpose blur, pyramid blur/downsample/upsample, fast & pyramid drop shadow, convolution, color filter, lighting, morphology, pixel format conversion, and bilinear/bicubic image resizing.
  - **Classic & Next-Gen Codecs**: PNG (incl. RGB24 unfilter & Adler32), JPEG (incl. forward/inverse DCT), WebP (Lossless & VP8 Lossy YUV/transform/loop filter), BMP, GIF, AV1 (CDEF, color conversion, forward/inverse transform, intra prediction/encoder, loop filter/restoration, motion compensation, warp, MSAC), HEVC (color, intra prediction, loop filters, transform/quant), JPEG XL (EPF, fast math, modular, restoration/color, VarDCT), and DNG (demosaic/color & pixel decode).
  - **Hardware Readback Swizzle (`Morion.Graphics.Hardware`)**: Extracted `HardwareSwizzleVector128` for portable premultiplied RGBA/BGRA readback unpremultiplication across D2D1 and D3D11 pipelines.

### 3. Runtime Intra-Image Parallelism Control (`MorionExecutionOptions.MaxDegreeOfParallelism`)
- Added `MorionExecutionOptions.MaxDegreeOfParallelism` (defaults to `Environment.ProcessorCount` when unset or `<= 0`) with zero-allocation cached `ParallelOptions` and worker-count resolvers for deterministic intra-image parallelism control.

## `v1.1.0` (2026-12-27) — What's New from `v1.0.0` to `v1.1.0`

`v1.1.0` is a backward-compatible feature release expanding the ecosystem from 11 to **12 NuGet packages** (**3.98 MB** total pure-managed Release DLLs across `27` namespaces, `406` public types, and `3,309` public members) with zero breaking API changes.

### 1. New Standalone Package: `Morion.Graphics.Codecs.Psd` (`79.0 KB`, `unsafe = false`)
- **Pure-Managed Adobe Photoshop PSD v1 & PSB v2 (Large Document Format) Plugin**: Ships with compile-time `SourceGen` (`[assembly: MorionPluginInitializer]`) + `PsdCodecBootstrap.RegisterIfUnset()` zero-reflection auto-registration and full NativeAOT / ILLink trimming compatibility.
- **Full Bit Depths, Color Modes & Compressions**: Decodes `1 / 8 / 16 / 32-bit float` depths across `Bitmap / Grayscale / Indexed / RGB / CMYK / Lab` color modes and all four Photoshop compression schemes (`Raw`, `PackBits RLE`, `ZIP`, and `ZIP Horizontal Prediction`).
- **Unicode Multi-Layer Inspection, High-Bit-Depth Extraction & Fallback Compositor**: `PsdCodec.TryReadDocumentInfo` enumerates layer bounds, opacity, blend modes, visibility, and UTF-16BE `luni` Unicode layer names; `PsdCodec.TryDecodeLayerPixmap` extracts individual layers natively into `Rgba8888`, `Rgba16161616`, or `RgbaF32` `Pixmap`s (preserving layer masks and `Lr16` / `Lr32` global high-bit-depth blocks); automatically composites 15 Photoshop blend modes when files lack a pre-merged compatibility image (`Maximize Compatibility` disabled).
- **Single & Multi-Layer PSD / PSB Encoder**: `PsdCodec.Encode` and `PsdCodec.EncodeLayered` write standards-compliant PSD v1 / PSB v2 files with per-layer offsets, blend modes, UTF-16BE `luni` Unicode names, merged compatibility previews, and `Lr16` / `Lr32` blocks.
- **Core Zero-Decode Header Probing**: Core `Morion.Graphics` natively detects `ImageFormat.Psd` dimensions, channel count, and bit depth via `ImageCodec.TryReadHeader` with zero pixel allocation even when the PSD plugin is not referenced.

### 2. Zero-Allocation Multi-`PixelFormat` & Streaming `*PixmapInto` Pipeline
- **Zero LOH Allocation & Zero 8-Bit Truncation**: Added caller-buffer `Span<byte>` APIs — `ImageCodec.TryDecodePixmapInto`, `ImageCodec.TryEncodePixmapInto`, `PixelConverter.Convert`, `IAnimatedImageDecoder.TryReadNextFramePixmapInto`, `IVideoTrackDecoder.TryReceiveFramePixmapInto`, and `VideoReader.TryReadNextFramePixmapInto`.
- **All 13 `PixelFormat`s & Custom Row Strides**: Supports direct decode, encode, and conversion across all **13 `PixelFormat`s** (`Rgba8888`, `Bgra8888`, `Rgb565`, `Rgb888x`, `Rgba1010102`, `RgbaF16`, `RgbaF32`, `Gray8`, `Alpha8`, `Rgba16161616`, `Gray16`, `Rgb888`, `Rgb161616`) with custom `rowBytes` alignment for direct GPU staging texture uploads.
- **13-Format Tight Contiguous (`rowBytes == width * BytesPerPixel`) Single-Pass SIMD Fast-Paths & Thread-Local Caching**: Bypasses per-row `Slice` loops on contiguous buffers to run flat `w * h` AVX-512 / AVX2 / SSSE3 / NEON kernels (division-free `((v + 128) * 65281) >> 24` `Rgba16161616 → 8888`, zero-multiply `UnpackLow/High` `8888 → Rgba16161616`, bidirectional integer `Rgb565`, 24-bit `Rgb888` `vpshufb`, `Gray8`/`Alpha8`, and exact IEEE-754 `RgbaF32` `Avx.Divide`, verified 0 ULP bit-exact across 338 odd-dimension format/alpha pairs), paired with `[ThreadStatic]` 1-slot codec/video scratch caching and cache-line staggering (**1.62×** faster 10-bit HEIF `Rgba16` decode at `93.49 μs`, **1.43×** faster JXL `RgbaF16` decode at `103.93 μs`, and faster-than-`v1.0.0` AVIF lossless encode `122.20 μs` & HEIF decode `67.82 μs` at `0` Gen0 GC).
- **High-Bit-Depth Next-Gen SIMD & Video B-Frame PTS Reordering**: Added native high-bit-depth `Span<byte>` paths across AV1 / AVIF (10/12-bit SIMD), HEVC / HEIF (10-bit), JPEG XL (16-bit & FP16/FP32 SIMD), DNG (12/14/16-bit RAW), and PSD / PSB (16-bit & 32-bit float), plus deterministic PTS presentation-order reordering for out-of-order B-frame streams in `VideoReader`.

### 3. Full-Featured WPF, WinForms & WinUI 3 Controls, Multi-Window Sync & `MorionPixelLoupe`
- **Production-Ready WPF & WinForms Controls (`Morion.Graphics.Views.WindowsDesktop`)**: Upgraded `MorionWpfView` (MVVM `DependencyProperty` bindings, Per-Monitor v2 DPI logical pointer/wheel input, `CompositionTarget.Rendering` VSync render loop, direct still/animated `Pixmap` presentation) and `MorionWinFormsView` (designer serialization attributes, high-resolution animation timer, logical DPI input).
- **Turnkey NativeAOT WinUI 3 Control (`Morion.Graphics.Views.Native`)**: Added `MorionWinUiView` and high-bit-depth `WinUiSwapChainPanelPresenter` built purely on `ComWrappers` + `ISwapChainPanelNative` DXGI SwapChain with zero WinRT reflection.
- **Direct High-Bit-Depth Retention & `MorionPixelLoupe` (`Morion.Graphics`)**: `MorionSurfaceController` retains source 10/16/32-bit `Pixmap` buffers (`IsDirectPixmapActive`) alongside display presentation; added zero-allocation `MorionPixelLoupe` (`TryPresentFromLogicalPoint`, `TryPresentFromController`, `TryPresentFromPixmap`, `DrawCanvasOverlay`, plus `TryPresentLoupeFrom` convenience methods on the View controls) for real-time `2x–64x` cross-window / multi-control pixel-grid magnification.
- **Desktop Sample App & Step-by-Step Tutorial**: Added `samples/Morion.Graphics.DesktopSample` (interactive multi-window WPF mode, `--winforms` mode, and `--verify` headless STA verification) plus `TUTORIAL.zh-TW.md`.

### 4. Next-Gen Codec Compression, `RecordedPicture` v4 Serialization & `SkslCrossCompiler`
- **Lossless `RecordedPicture` v4 Binary Serialization**: Preserves `SaveLayer` (`LayerPaint`), `Region`, full `ImageFilter` / `ColorFilter` graphs, `PathEffect`s, gradient/image shaders, `ColorSpace`, and `TextBlob`s with bit-exact replay parity.
- **Next-Gen Encoder Edge Cases**: Odd-dimension lossy HEIC encoding now compresses via true 4:4:4 CABAC quantization instead of uncompressed `I_PCM`; ultra-wide (`> 4096 px`) AVIF encoding automatically partitions into multi-tile grids.
- **Zero-Regex Lexical `SkslCrossCompiler`**: Replaced regex transpilation with a deterministic lexer handling block/line comments, `int` / `mat4` uniforms, and local variable shadowing safely.

## `v1.0.0` (2026-12-24) — Initial Release

- Initial public release of 11 pure .NET 10 NativeAOT zero-dependency NuGet packages (`Morion.Graphics`, `Codecs.Av1`, `Codecs.Hevc`, `Codecs.Jxl`, `Codecs.Dng`, `Lottie`, `Documents`, `Video`, `Hardware`, `Views.Native`, `Views.WindowsDesktop`).

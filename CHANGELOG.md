# Changelog

**English** | [繁體中文](CHANGELOG.zh-TW.md)

All notable package additions, architectural upgrades, and release changes across the **Morion Graphics** ecosystem are documented in this file.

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

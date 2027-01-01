# 版本更新日誌（Changelog）

[English](CHANGELOG.md) | **繁體中文**

本文件記錄 **Morion Graphics** 各正式發行版本的新增套件、核心架構升級與相容性變更。

## `v1.2.1`（2027-01-02）— `v1.2.0` → `v1.2.1` 修正版本說明

`v1.2.1` 為向下相容之修正版本，修復 8xAA 光柵化平坦化容差與 Ubuntu 26.04 CI 相依套件。

- **8xAA SweepGradient／貝茲平坦化容差**：將 `VectorPathRasterizer`（`ExtractEdges`、`AnalyticSolid`、`CoverageTile`）的 8xAA 邊緣平坦化容差由 `0.25f` 收緊至 `0.0625f`（半條 8xAA 子掃描線），使非遞迴 Wang's Theorem 貝茲平坦化與解析式 SDF／橢圓邊緣覆蓋率一致，避免 Straight-RGBA 1 像素漏點。
- **Ubuntu 26.04 CI 與跨平台建置矩陣**：修正 Ubuntu apt 套件名稱（`v4l2-utils` → `v4l-utils`）、補齊 `--no-install-recommends xvfb-run` 與 `Avalonia.Skia` 所需之 `xauth` 與 `libfontconfig1`，並將 `Morion.Graphics.Photo` 與 `Morion.Graphics.Hardware.Cuda` 納入跨平台 CI 建置矩陣。

## `v1.2.0`（2027-01-01）— `v1.1.1` → `v1.2.0` 更新項目說明

`v1.2.0` 為配合 **Morion.Graphics.CV** 生態系之向下相容更新版本，聚焦於功能擴充（正式發行套件由 15 個擴增至 **25 個**，純託管 Release DLL 總計 **5.44 MB** / `5,702,144 bytes`，涵蓋 `46` 個命名空間、`626` 個公開型別與 `5,353` 個公開成員）、零配置 SIMD 效能改進與 Bug 修復。

### 1. 功能擴充（配合 `Morion.Graphics.CV`）
- **新增 10 個正式發行套件**：新增 `Morion.Graphics.Codecs.Avc`（H.264 / `avc1` 與獨立 Alpha DPB）、`Codecs.Tiff`（TIFF 6.0 / BigTIFF）、`Codecs.Exr`（OpenEXR 2.0 HDR）、`Codecs.Jp2`（JPEG 2000）、`Morion.Graphics.Photo`（邊緣保留與計算攝影濾鏡，支援 5 種邊界模式）、`Morion.Graphics.Capture`（Media Foundation / V4L2 / AVFoundation 跨平台相機擷取）、`Morion.Graphics.Hardware.Cuda`（`NVDEC` / `NVENC`），以及 `Views.Avalonia`、`Views.Maui` 與 `Views.Unity` 跨平台視圖橋接套件。
- **核心影像、串流封裝與原生視窗宿主**：新增 `PnmCodec`、`RadianceHdrCodec`、五層級 SIMD `BayerDemosaic`、`HdrTonemapper`、`AutoWhiteBalance`、`ColorMaps`、`ColorSpaceConversions`、`YuvPixelConverter`（擴充 `Bgr888` / `Nv12` / `I420`）、ECC 200 `DataMatrixEncoder`、`IVideoFrameEncoder`、`StreamingMp4Muxer` / `StreamingIvfWriter` / `MjpegAviMuxer` 與 `INativeWindowHost`（Win32 / X11 / Cocoa / ROI 選取器）。

### 2. 效能改進
- **向量、縮放與次世代編解碼零配置化**：以非遞迴 Wang's Theorem + 4 通道 `Vector128<float>` Horner 升級 `VectorPath.FlattenInto`，使 `PathStroker_Morion` 加速至 **`3.727 μs`**（較前版快 **`2.03×`**、較 SkiaSharp CPU 快 **`4.37×`**；奇數虛線 `*Into` `0 B`）；隔離 `Parallel.For` 閉包使 `Jxl_Encode_VarDctLossyQ85_Morion_Into`（`26.47 μs`）與 `ImageResizer.ResizeInto` 達成 **`0 B`** 配置；`Jp2` 編碼平面暫存改用 `ArrayPool` 池化消除 LOH 配置。
- **五層級 SIMD 影音與色彩算子**：導入五層級 SIMD `VideoAlphaPlaneHelper.ScatterAlpha`（1080p Limited Range 加速 **`22.86×`** 至 `92.66 μs`、`0 B`）、SIMD `AutoWhiteBalance.GrayWorldInto` 與通道展開 `SimpleInto`（`0 B`），並將 97 處熱路徑 `static readonly Vector*` 欄位改為 `[AggressiveInlining]` 屬性。

### 3. Bug 修復與邊緣防護
- **編解碼選項與 Straight Alpha 保留**：修正 `TiffSoftwareImageCodec` 與 `ExrSoftwareImageCodec` 未套用 `CodecOptions` 壓縮選項之問題，並修正 `ExrSoftwareImageCodec.TryEncodeRgba` / `TryEncodeRgbaInto` 對 Straight RGBA（`AlphaType.Unpremultiplied`）之透明度標記。
- **緩衝區重疊、跨 ISA 與圖表重綁定修正**：補齊 `PhotoFilters.GuidedFilterInto` 與 `AutoWhiteBalance` 緩衝區重疊及 `NaN` 邊緣檢查、`x86-64-v1` 純 SSE2 `Vector128.ShuffleNative` 防護（通過五層級跨 ISA 測試）、`!OperatingSystem.IsAndroid() && OperatingSystem.IsLinux()` 判斷順序，以及 `PlotInteractionController` 與桌面圖表控件之 `Plot` 動態重綁定。
## `v1.1.1`（2026-12-30）— `v1.1.0` → `v1.1.1` 更新項目說明

`v1.1.1` 為完全向下相容的功能與效能擴充版本，正式發行套件由 12 個擴增至 **15 個**（純託管 Release DLL 總計 **4.61 MB** / `4,838,400 bytes`，涵蓋 `35` 個命名空間、`500` 個公開型別與 `4,367` 個公開成員），無任何破壞性 API 變更。

### 1. 全新純託管圖表套件家族（`Morion.Graphics.Charts`、`Morion.Graphics.Charts.Native`、`Morion.Graphics.Charts.WindowsDesktop`）
- **`Morion.Graphics.Charts`（`320.5 KB`、`unsafe = false`、支援 NativeAOT / WASM）**：零外部相依，直接繪製於 `FrameCanvas`。
  - **透過 `PlotModel.Add` 提供 30 種可繪圖表物件**：`Signal`、`SignalXY`、`Scatter`／`ScatterLine`、`Bars`／`HorizontalBars`／`StackedBars`、`Histogram`、`Candlestick`／`Ohlc`、`Heatmap`、`Pie`／`Donut`、`FillY`、`ErrorBars`、`AxisLine`（`HorizontalLine`／`VerticalLine`）、`AxisSpan`（`HorizontalSpan`／`VerticalSpan`）、`Crosshair`、`Annotation`、`DataStreamer`、`Sparkline`、`ProgressBar`／`ProgressBars`、`RadialGauge`、`BoxPlot`、`ViolinPlot`、`Radar`、`Waterfall`、`Funnel`、`Treemap`、`Bubble`、`StackedArea`、`StepLine`、`Lollipop`、`Bullet` 與 `Polar`。
  - **百萬點降採樣、多圖排版與座標尺規**：支援百萬點級 LTTB 與 Min/Max Envelope 降採樣（`PlotDecimation`）、`MultiPlotModel` 多子圖網格與 X/Y 軸連動、`Linear` / `Log10` / `DateTime` / `Categorical` 座標軸，以及 6 組離散色票與 8 種連續感知色帶（`Viridis`、`Plasma`、`Inferno`、`Turbo`、`Coolwarm`、`Grayscale`、`Magma`、`Cividis`）。
  - **統計分析、互動控制器與多格式匯出**：內建 `ChartStatistics` / `ChartDataGen`（Histogram、BoxSummary、Gaussian KDE、Squarified Treemap）；UI 無關之 `PlotInteractionController`（平移、框選縮放、游標滾輪縮放、AutoScale、Undo/Redo 歷史、即時十字準線、最近點命中測試，以及可拖曳軸線／區間／註解）；支援 PNG / JPEG / SVG / CSV 匯出（`RenderToImage`、`GetPngBytes`、`GetJpegBytes`、`GetSvgText`、`GetCsvText`、`SavePng`、`SaveJpeg`、`SaveSvg`、`SaveCsv`）。
- **`Morion.Graphics.Charts.Native`（`13.0 KB`、`unsafe = false`、支援 NativeAOT）**：建構於 `Morion.Graphics.Views.Native` 之原生視窗圖表控件與呈現器 —— WinUI 3 `MorionWinUiChartView`、Win32 HWND `MorionWin32ChartPresenter` 與 Android `ANativeWindow` `MorionAndroidChartPresenter`。
- **`Morion.Graphics.Charts.WindowsDesktop`（`12.0 KB`、`unsafe = false`、`net10.0-windows`）**：建構於 `Morion.Graphics.Views.WindowsDesktop` 之零第三方相依 WPF（`MorionWpfChartView`）與 Windows Forms（`MorionWinFormsChartView`）互動圖表控件。

### 2. 全管線跨平台可攜式 `Vector128<T>` SIMD 加速
- 針對 ARM64 NEON、WASM SIMD128 與 SSE2/SSSE3 補齊全管線可攜式 `Vector128<T>` 熱路徑（保留 `Scalar` 參考基準，並通過 28 份全新跨 ISA 測試套件驗證位元級／`<= 1 LSB` 一致性）：
  - **2D 軟體光柵化與字型**：像素混合、半透明影像 Blit、線性／徑向／掃描漸層、解析向量路徑覆蓋率、字形 Blit 與 TrueType 外框解碼。
  - **影像濾鏡、縮放器與像素轉換**：快速整數模糊、融合轉置模糊、金字塔模糊／降採樣／升採樣、快速與金字塔陰影、卷積、色彩濾鏡、光照、形態學、像素格式轉換與雙線性／雙三次縮放。
  - **經典與次世代編解碼器**：PNG（含 RGB24 反濾鏡與 Adler32）、JPEG（含正反 DCT）、WebP（Lossless 與 VP8 Lossy YUV／變換／環路濾波）、BMP、GIF、AV1（CDEF、色彩轉換、正反變換、幀內預測與編碼、環路濾波與修復、運動補償、Warp、MSAC）、HEVC（色彩、幀內預測、環路濾波、變換量化）、JPEG XL（EPF、快速數學、Modular、修復與色彩、VarDCT）與 DNG（去馬賽克色彩與像素解碼）。
  - **硬體回讀通道重排（`Morion.Graphics.Hardware`）**：抽離 `HardwareSwizzleVector128` 供 D2D1 與 D3D11 管線執行跨平台預乘 RGBA/BGRA 解預乘回讀。

### 3. 執行期單張影像內部平行度控制（`MorionExecutionOptions.MaxDegreeOfParallelism`）
- 新增 `MorionExecutionOptions.MaxDegreeOfParallelism` 公開屬性（未設定或設為 `<= 0` 時自動讀取 `Environment.ProcessorCount`），並快取 `ParallelOptions` 以維持穩態零配置之平行度控制。

## `v1.1.0`（2026-12-27）— `v1.0.0` → `v1.1.0` 更新項目說明

`v1.1.0` 為向下相容的功能擴充版本，正式發行套件由 11 個擴增至 **12 個**（純託管 Release DLL 總計 **3.98 MB**，`27` 個命名空間、`406` 個公開型別、`3,309` 個公開成員），無任何破壞性 API 變更。

### 1. 新增獨立套件：`Morion.Graphics.Codecs.Psd`（`79.0 KB`、`unsafe = false`）
- **Adobe Photoshop PSD v1 與 PSB v2（大型文件格式）純託管編解碼外掛**：支援 `SourceGen` 編譯期 `[assembly: MorionPluginInitializer]` + `PsdCodecBootstrap.RegisterIfUnset()` 零反射自動註冊，相容 NativeAOT 裁剪。
- **完整色深、色彩模式與壓縮演算法**：支援 `1 / 8 / 16 / 32-bit Float` 色深、`Bitmap / Grayscale / Indexed / RGB / CMYK / Lab` 六大色彩模式，以及 `Raw`、`PackBits RLE`、`ZIP` 與 `ZIP 水平差分預測（Prediction）` 四種壓縮格式。
- **多圖層檢視、高色深抽離與無預覽自動合成**：提供 `PsdCodec.TryReadDocumentInfo` 讀取圖層邊界、透明度、混合模式與 UTF-16BE `luni` Unicode 圖層名稱；提供 `PsdCodec.TryDecodeLayerPixmap` 單獨抽離指定圖層（原生保留 `Rgba8888`、`Rgba16161616`、`RgbaF32` 高色深像素、圖層遮罩與 `Lr16` / `Lr32` 全域高色深圖層區塊）；遇到未附合併預覽圖（`Maximize Compatibility` 關閉）之檔案時，自動以 15 種 Photoshop 混合模式合成完整畫面。
- **單圖與多圖層 PSD / PSB 編碼器**：提供 `PsdCodec.Encode` 與 `PsdCodec.EncodeLayered`，支援自訂圖層偏移、混合模式、繁體中文 `luni` 圖層名稱、相容預覽圖與 `Lr16` / `Lr32` 高色深規範區塊。
- **核心零解碼標頭探測**：於核心 `Morion.Graphics` 內建 `ImageCodec.TryReadHeader` 對 `ImageFormat.Psd`（PSD v1 / PSB v2 尺寸、通道數與色深）之零配置探測，未安裝外掛時亦可高速識別檔案規格。

### 2. 全 13 種 `PixelFormat` 零配置直寫與串流管線（`*PixmapInto`）
- **消除 8-bit 中繼截斷與 LOH 配置**：新增呼叫端 `Span<byte>` 緩衝區直寫 API —— `ImageCodec.TryDecodePixmapInto`、`ImageCodec.TryEncodePixmapInto`、`PixelConverter.Convert`、`IAnimatedImageDecoder.TryReadNextFramePixmapInto`、`IVideoTrackDecoder.TryReceiveFramePixmapInto` 與 `VideoReader.TryReadNextFramePixmapInto`。
- **全格式與自訂列跨距支援**：完整涵蓋全部 **13 種 `PixelFormat`**（`Rgba8888`、`Bgra8888`、`Rgb565`、`Rgb888x`、`Rgba1010102`、`RgbaF16`、`RgbaF32`、`Gray8`、`Alpha8`、`Rgba16161616`、`Gray16`、`Rgb888`、`Rgb161616`）與自訂 `rowBytes` 對齊跨距，可直接寫入 GPU 映射紋理或重用緩衝池。
- **全 13 格式緊密連續記憶體（`rowBytes == width * BytesPerPixel`）單通 SIMD 快路與單槽快取加速**：當跨距緊密時自動跳過逐列 `Slice` 迴圈，直接以 `w * h` 總像素進入 AVX-512 / AVX2 / SSSE3 / NEON 連續核心（含無除法 `((v + 128) * 65281) >> 24` `Rgba16161616 → 8888`、零乘法 `UnpackLow/High` `8888 → Rgba16161616`、`Rgb565` 雙向整數解打包、`Rgb888` 24-bit `vpshufb`、`Gray8`/`Alpha8` 與 `RgbaF32` IEEE-754 精確除法轉換，奇數尺寸 338 組配對 0 ULP 位元一致）；結合 `[ThreadStatic]` 單槽快取與快取列錯開消除共享池租還、重複清零與 1 MB L1D 同組衝突（10-bit HEIF `Rgba16` 直解加速 **1.62×** 至 `93.49 μs`、JXL `RgbaF16` 直解加速 **1.43×** 至 `103.93 μs`，AVIF 無損編碼 `122.20 μs` 與 HEIF 解碼 `67.82 μs` 皆於 `0` Gen0 GC 下反超 `v1.0.0`）。
- **次世代高色深 SIMD 直出與視訊 B-Frame 排序**：補齊 AV1 / AVIF（10/12-bit SIMD）、HEVC / HEIF（10-bit）、JPEG XL（16-bit 與 FP16/FP32 SIMD）、DNG（12/14/16-bit RAW）及 PSD / PSB（16-bit 與 32-bit Float）之高色深直解路徑，並於 `VideoReader` 支援 B-Frame 亂序封包依 PTS 顯示時序穩定重排輸出。

### 3. WPF、WinForms、WinUI 3 全功能桌面控件、多視窗協同與局部放大鏡
- **WPF 與 WinForms 控件實戰能力補齊（`Morion.Graphics.Views.WindowsDesktop`）**：升級 `MorionWpfView`（完整 MVVM `DependencyProperty` 綁定、Per-Monitor v2 DPI 邏輯座標指標／滾輪輸入、`CompositionTarget.Rendering` VSync 動畫迴圈、靜態／動畫 `Pixmap` 直呈）與 `MorionWinFormsView`（設計工具序列化標註、高解析度動畫計時器與邏輯 DPI 輸入）。
- **NativeAOT WinUI 3 即插即用視圖（`Morion.Graphics.Views.Native`）**：新增 `MorionWinUiView` 控制器與高色深 `WinUiSwapChainPanelPresenter`（純 `ComWrappers` + `ISwapChainPanelNative` DXGI SwapChain，零 WinRT 反射）。
- **高色深 `Pixmap` 直出保留與 `MorionPixelLoupe` 局部像素放大鏡（`Morion.Graphics`）**：`MorionSurfaceController` 新增 `IsDirectPixmapActive` 原生保留 10/16/32-bit 影像資料供跨控件取樣；新增零配置 `MorionPixelLoupe`（`TryPresentFromLogicalPoint`、`TryPresentFromController`、`TryPresentFromPixmap`、`DrawCanvasOverlay`，以及各 View 控件上的 `TryPresentLoupeFrom` 便利方法），支援 `2x–64x` 跨視窗／多控件即時像素網格檢視與中心色值回饋。
- **互動桌面範例與繁體中文實戰教學**：新增可執行範例專案 `samples/Morion.Graphics.DesktopSample`（支援預設 WPF 多視窗模式、`--winforms` 模式與 `--verify` 無頭 STA 自動化驗證）及完整教學 `TUTORIAL.zh-TW.md`。

### 4. 次世代編碼壓縮、`RecordedPicture` v4 無損序列化與 `SkslCrossCompiler` 強化
- **`RecordedPicture` v4 完整二進位序列化**：無損保存 `SaveLayer`（`LayerPaint`）、`Region`、完整 `ImageFilter` / `ColorFilter` 濾鏡樹、`PathEffect`、漸層／影像著色器、`ColorSpace` 與 `TextBlob`，序列化前後重播像素 100% 一致。
- **次世代編碼器邊界強化**：奇數尺寸有損 HEIC 編碼改走真實 4:4:4 CABAC 量化壓縮（取代未壓縮 `I_PCM` 回退）；超寬影像（`> 4096 px`）AVIF 編碼支援自動多 Tile 分割網格編解碼。
- **零 Regex 詞法 `SkslCrossCompiler`**：改為純詞法掃描器，完整支援區塊／單行註解、`int` / `mat4` Uniform 型別對應與區域變數同名遮蔽保護。

## `v1.0.0`（2026-12-24）— 初始正式版

- 首次發佈 11 個純 .NET 10 NativeAOT 零外部相依套件（`Morion.Graphics`、`Codecs.Av1`、`Codecs.Hevc`、`Codecs.Jxl`、`Codecs.Dng`、`Lottie`、`Documents`、`Video`、`Hardware`、`Views.Native`、`Views.WindowsDesktop`）。

<p align="center">
  <a href="BENCHMARKS.md">English</a> | <strong>繁體中文</strong> | <a href="README.zh-TW.md">README（繁體中文）</a> | <a href="https://henry16574.github.io/MorionGraphics/benchmarks.html">互動式效能基準網頁</a>
</p>

# Morion Graphics 效能基準、視覺保真度與公開標準報告

> 本報告由 [`docs/generate-benchmarks-data.ps1`](docs/generate-benchmarks-data.ps1) 依據實測 BenchmarkDotNet CSV 報表、`fidelity-report.json` 與吞吐量壓力報表自動產生，**不經人工修改**。

## 1. 測試環境與核心摘要

| 項目 | 實測規格 |
| :--- | :--- |
| **處理器 (CPU)** | AMD Ryzen 7 9800X3D 4.70GHz, 1 CPU, 16 logical and 8 physical cores |
| **顯示卡 (GPU)** | NVIDIA GeForce RTX 4090（Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · 驅動 `617.42`） |
| **作業系統 (OS)** | Windows 11 (10.0.26300.10253) |
| **執行階段 (.NET)** | .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v4 (`.NET SDK 11.0.101`) |
| **基準框架與設定** | BenchmarkDotNet v0.15.8 · `IterationCount=8 · LaunchCount=1 · WarmupCount=3` |
| **對比基準函式庫** | `SkiaSharp 4.156.1`（CPU 光柵 + OpenGL 4.6 GPU Ganesh）與官方參考解碼器 |
| **最新實測日期** | `2026-12-23`（全 18 套完整基準）· `2027-01-01`（`v1.2.0` v2.2 零配置與 SIMD 增量實測） |

- **純 C# 軟體 vs SkiaSharp CPU（全部 80 個對比場景）**：**`80 / 80`（100%）** 全數快於 SkiaSharp CPU，幾何平均 **`4.20×+`**（共 `18` 套 BenchmarkDotNet 套件、`96` 個場景、`254` 項實測；`PathStroker_Morion` 於 `v1.2.0` 由 `2.15×` 進一步提升至 **`4.37×`**）。
- **GPU 非同步提交（Async Submit · 相同 `8` 個 2D 場景 · 同張 RTX 4090）**：Morion D3D11/D2D1 Submit 較 SkiaSharp CPU 幾何平均快 **`50.26×`**（純軟為 `3.42×`）；直接對比 SkiaSharp OpenGL 4.6 GPU Submit（幾何平均 **`23.26×`** vs CPU），Morion **`8 / 8` 場景全數勝出**，幾何平均快 **`2.16×`**（領先場景含 **`3.83×`** `FillRect_500`、**`3.03×`** `VectorPath_24Paths`、**`2.76×`** `RadialGradient_32Circles`，且穩態繪製皆為 **`0 B` GC**）。
- **GPU 渲染＋CPU 回讀（端到端 · 全部 `11` 個 GPU 場景 · 同張 RTX 4090）**：當像素須回讀至 CPU 記憶體（伺服器離屏渲染、縮圖、SkSL 產圖、影像濾鏡）時，Morion D3D11/D2D1/HLSL **`11 / 11` 場景全數快於 SkiaSharp OpenGL+Readback**，幾何平均快 **`3.13×`**（最高達 **`3.73×`** `VectorPath_24Paths`、**`3.63×`** `UiDashboard_800x600`、**`3.55×`** `FillRect_500`、**`3.54×`** `RadialGradient_32Circles`，以及 **`1.58×`** `SkSL HLSL`）。
- **視覺保真度與公開標準（`--fidelity` 與 `--verify`）**：**`30 / 30 PASS`**（`22/22` 視覺保真度閘門 + `8/8` 公開標準套件共 `135/135` 組官方向量），且 `Benchmarks --verify` `19 / 19 PASS` 與五層級跨 ISA 測試矩陣（`Default`、`AVX512F=0`、`x86-64-v2`、`x86-64-v1`、`Scalar`）全數通過。

### 1.1 `v1.2.0`（`2027-01-01`）— v2.2 零配置與 SIMD 核心增量實測

於同一 RTX 4090 / `.NET 10.0.16` `x86-64-v4` 主機採用 BenchmarkDotNet `v0.15.8`（`MemoryDiagnoser` + `InProcessEmitToolchain`）實測：透過消除 Roslyn `<>c__DisplayClass` 熱路徑入口閉包、97 處靜態向量欄位 `.cctor` 檢查與遞迴貝茲曲線細分，達成以下突破：

| 算子 / 基準場景 | 先前基準耗時 | `v1.2.0` 中位數 | 加速倍數 | 先前配置 → `v1.2.0` 配置 | 關鍵最佳化機制 |
| :--- | ---: | ---: | :---: | :---: | :--- |
| `PathStroker_Morion`（`12` 條曲線） | `7.560 μs`（Skia `16.29 μs`） | **`3.727 μs`** | **`2.03×`**（對比 Skia **`4.37×`**） | `11.9 KB` → `12.7 KB`（`*Into` 為 `0 B`） | 非遞迴 Wang's Theorem + 4 通道 `Vector128<float>` Horner 求值與 `LineToBatch` |
| `PathStroker_OddDashInto` | `7.680 μs` | **`5.410 μs`** | **`1.42×`** | **`0 B`** | `[NoInlining] ApplyDashToScratch` 奇數虛線展開穩態零配置 |
| `Jxl_Encode_VarDctLossyQ85_Morion_Into` | `90.095 μs`（`208 B` 閉包） | **`26.470 μs`** | **`3.40×`** | `208 B` → **`0 B`** | `[NoInlining]` `EncodeGroupsParallel` 與 `WriteHfGroupsParallel` 閉包隔離 |
| `Jxl_Encode_VarDctLossyQ85_Morion` | `90.095 μs` | **`29.180 μs`** | **`3.09×`** | `62.7 KB` → **`1.46 KB`（`1,496 B`）** | 池化區段緩衝區 + `[NoInlining]` 平行閉包隔離 |
| `Jxl_Decode_VarDctLossy_Morion_Into` | `79.200 μs` | **`80.540 μs`** | `~1.00×` | `1.92 KB` → **`1.70 KB`（`1,745 B`、`0` Gen0）** | `[NoInlining]` `DecodeHfGroupsParallel` 與靜態 `ProcessOpsinToRgba8Strip` |
| `Jxl_Decode_VarDctLossy_Morion` | `77.750 μs` | **`78.520 μs`** | `~1.00×` | `64.4 KB` → **`14.10 KB`（`14,440 B`）** | `[AggressiveInlining]` 向量屬性（`0` `.cctor`）+ 閉包隔離 |
| `VideoAlphaPlaneHelper.ScatterAlpha`（1080p Lim） | `2,118.49 μs` | **`92.660 μs`** | **`22.86×`** | **`0 B`** | 五層級 SIMD + 定點無分支 `((y * 152618u + 65255u) >> 17)` |
| `VideoAlphaPlaneHelper.ScatterAlpha`（1080p Full） | `511.15 μs` | **`78.230 μs`** | **`6.53×`** | **`0 B`** | 五層級 SIMD 平面 Alpha 直寫 |
| `AvcVideoTrackDecoder.TryDecodeAlphaPlane`（`256²`） | `577.42 μs` | **`271.95 μs`** | **`2.12×`** | **`0 B`** | 獨立 `_alphaCore` DPB + `LastFrame.Y` 平面直寫 |
| `ImageResizer.ResizeInto`（`512² → 256²` 雙線性） | 含入口閉包配置 | **`93.73 μs`** | `1.00×+` | **`0 B`** | 靜態 `RenderBilinearRow` + `[NoInlining] RenderBilinearParallel` |

<p align="center">
  <img src="docs/assets/benchmark_speedup_zh_tw.svg" alt="Morion Graphics 純軟體與 GPU 硬體加速對照柱狀圖（含 SkiaSharp GPU）" width="100%" />
</p>

## 2. 各大項目加速倍數總覽（無稀釋分開統計）

> 純 C# 軟體幾何平均涵蓋各類別全部場景（對比 SkiaSharp CPU = `1.00×`）；硬體子集僅針對實際具備硬體實測之路徑進行同基準統計，絕不混入純軟場景稀釋。

| 大項目分類 | 場景數 (`n`) | 純 C# 軟體幾何平均 | 純 C# 軟體加速區間 | 含硬體實測場景 | 同基準硬體子集（純軟 → Morion 硬體） |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **SkSL 著色器** | `1` | **12.07×** | `12.07×` | `1 / 1` | 12.07× → **24.93×** (HLSL GPU) |
| **影像縮放** | `5` | **11.18×** | `3.97–30.83×` | - | 純軟體項目 |
| **向量文件 (PDF/SVG)** | `10` | **7.23×** | `1.29–155.99×` | - | 純軟體項目 |
| **向量路徑與 PathOps** | `12` | **7.09×** | `1.40–84.84×` | `1 / 12` | 2.57× → **30.04×** (D3D11/D2D1 GPU) |
| **文字排版 (OpenType)** | `7` | **4.68×** | `1.50–77.16×` | - | 純軟體項目 |
| **Canvas 2D 畫布繪製** | `14` | **4.38×** | `1.79–55.42×` | `7 / 14` | 3.57× → **54.10×** (D3D11/D2D1 GPU) |
| **影像編解碼與像素** | `20` | **2.33×** | `1.13–13.28×` | `8 / 20` | 3.24× → **1.64×** (WIC OS CPU 編解碼) |
| **濾鏡與模糊陰影** | `11` | **2.17×** | `1.02–5.76×` | `2 / 11` | 3.57× → **1.89×** (D3D11 HLSL 上傳+回讀) |
| **整體純軟體平均（全部場景）** | **`80`** | **4.20×** | `80/80 全勝` | `11` GPU + `8` WIC | GPU+回讀對比 Skia GPU：**3.13×**（`11/11` 勝出） |

## 3. GPU vs GPU 誠實對照（Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · RTX 4090）與 WIC 明細

### 3.1 GPU 非同步指令提交（Async Submit · 8 個 2D 場景 · 不含 CPU 回讀）

同基準比較 Morion `D3D11 Instanced SDF Batch + Path Atlas + D2D1 Flush`（`ID3D11DeviceContext::Flush()`）與 `SKSurface.Flush(submit: true, synchronous: false)`（兩邊皆於同一張 RTX 4090 非同步提交指令）：

| 場景 | SkiaSharp CPU | Morion 純軟體 (SW) | Morion GPU (D3D11/D2D1 Submit) | SkiaSharp GPU (GL Submit) | Morion GPU / Skia GPU |
| :--- | ---: | ---: | ---: | ---: | :---: |
| `FillRect_500` | 2.95 ms | 1.14 ms (2.60×) | 55.28 μs (**53.41×**) | 211.52 μs (**13.96×**) | **3.83×** |
| `VectorPath_24Paths` | 1.06 ms | 411.88 μs (2.57×) | 35.19 μs (**30.04×**) | 106.53 μs (**9.92×**) | **3.03×** |
| `RadialGradient_32Circles` | 2.28 ms | 599.87 μs (3.79×) | 27.63 μs (**82.36×**) | 76.30 μs (**29.83×**) | **2.76×** |
| `Canvas_HD1280x720_MixedScene` | 5.77 ms | 1.79 ms (3.23×) | 42.87 μs (**134.58×**) | 103.05 μs (**55.99×**) | **2.40×** |
| `SaveLayer_ClipRoundRect` | 886.54 μs | 228.48 μs (3.88×) | 69.48 μs (**12.76×**) | 136.38 μs (**6.50×**) | **1.96×** |
| `UiDashboard_800x600` | 2.60 ms | 1.07 ms (2.43×) | 34.61 μs (**75.06×**) | 62.64 μs (**41.47×**) | **1.81×** |
| `SpriteBlit_100Images` | 4.62 ms | 543.08 μs (8.51×) | 41.72 μs (**110.74×**) | 66.66 μs (**69.31×**) | **1.60×** |
| `TransformStack_64RotatedCards` | 861.45 μs | 300.01 μs (2.87×) | 39.88 μs (**21.60×**) | 43.49 μs (**19.81×**) | **1.09×** |
| **幾何平均（全部 8 場景）** | `1.00×` | 3.42× | **50.26×** | **23.26×** | **2.16×** (`8/8`) |

> **架構解析**：Morion Windows GPU 管線採用零 GC 之 **D3D11 Instanced Analytic-SDF 批次著色器**（`D3D11Batch2DPipeline`，單一無頂點實例緩衝一次繪製矩形、圓角矩形、橢圓、線段、純色／線性／放射漸層與貼圖精靈）、延遲建立之 **`2048×2048 R8` 向量解析覆蓋率圖集**（`D3D11PathMaskAtlas`）搭配 **D2D1.2 `ID2D1GeometryRealization` 快取**（`D2D1GeometryCache`）、`O(1)` 批次安全判定與緊湊型陣列狀態堆疊，消除每幀 COM 資源建置與 GC 配置（**`0 B`**），在全部 `8 / 8` 個非同步 Submit 場景中均快於 SkiaSharp OpenGL 4.6 Ganesh（幾何平均 **`2.16×`**；領先項目：**`3.83×`** `FillRect_500`、**`3.03×`** `VectorPath_24Paths`、**`2.76×`** `RadialGradient_32Circles`）。

### 3.2 GPU 渲染＋CPU 記憶體回讀（端到端 · 全部 11 個 GPU 場景：8×2D + SkSL + 2×濾鏡）

同基準比較 GPU 渲染並同步回讀像素至 CPU 記憶體（`D3D11 Staging Map + AVX-512` / `D3D11 HLSL` vs `SkiaSharp OpenGL ReadPixels`；其中 `GaussianBlur` 與 `ColorMatrix` 雙方皆包含單次 CPU→GPU 上傳與 GPU→CPU 回讀）：

| 場景 | SkiaSharp CPU | Morion 純軟體 (SW) | Morion GPU+回讀 | SkiaSharp GPU+回讀 | Morion GPU / Skia GPU | Skia GPU 純提交 (VRAM-only) |
| :--- | ---: | ---: | ---: | ---: | :---: | ---: |
| `VectorPath_24Paths` | 1.06 ms | 411.88 μs (2.57×) | 213.05 μs (**4.96×**) | 793.63 μs (1.33×) | **3.73×** | 106.53 μs (9.92×) |
| `UiDashboard_800x600` | 2.60 ms | 1.07 ms (2.43×) | 212.93 μs (**12.20×**) | 772.87 μs (3.36×) | **3.63×** | 62.64 μs (41.47×) |
| `FillRect_500` | 2.95 ms | 1.14 ms (2.60×) | 260.60 μs (**11.33×**) | 926.38 μs (3.19×) | **3.55×** | 211.52 μs (13.96×) |
| `RadialGradient_32Circles` | 2.28 ms | 599.87 μs (3.79×) | 203.02 μs (**11.21×**) | 719.45 μs (3.16×) | **3.54×** | 76.30 μs (29.83×) |
| `GaussianBlur_512x512_Sigma4` | 228.56 μs | 103.51 μs (2.21×) | 201.90 μs (**1.13×**) | 697.85 μs (0.33×) | **3.46×** | 48.77 μs (4.69×) |
| `Canvas_HD1280x720_MixedScene` | 5.77 ms | 1.79 ms (3.23×) | 358.86 μs (**16.08×**) | 1.23 ms (4.69×) | **3.43×** | 103.05 μs (55.99×) |
| `SpriteBlit_100Images` | 4.62 ms | 543.08 μs (8.51×) | 222.60 μs (**20.76×**) | 723.39 μs (6.39×) | **3.25×** | 66.66 μs (69.31×) |
| `ColorMatrix_512x512` | 629.207 μs | 109.244 μs (5.76×) | 198.925 μs (**3.16×**) | 644.852 μs (0.98×) | **3.24×** | 9.397 μs (66.96×) |
| `TransformStack_64RotatedCards` | 861.45 μs | 300.01 μs (2.87×) | 222.39 μs (**3.87×**) | 677.89 μs (1.27×) | **3.05×** | 43.49 μs (19.81×) |
| `SaveLayer_ClipRoundRect` | 886.54 μs | 228.48 μs (3.88×) | 316.62 μs (**2.80×**) | 887.17 μs (1.00×) | **2.80×** | 136.38 μs (6.50×) |
| `Sksl_Shader_256x256` | 1.75 ms | 145.09 μs (12.07×) | 70.28 μs (**24.93×**) | 110.72 μs (15.82×) | **1.58×** | 12.53 μs (139.81×) |
| **幾何平均（全部 11 場景）** | `1.00×` | — | **7.14×** | 2.28× | **3.13×** (`11/11`) | — |

> **重點觀察**：在全部 `11` 個端到端 GPU+回讀場景中，Morion D3D11 Direct Staging Readback（搭配 AVX-512 swizzle 與直跑 D3D11 HLSL 分離式濾鏡）在 **`11 / 11`** 場景中顯著快於 SkiaSharp OpenGL `glReadPixels`（幾何平均 **`3.13×`**，其中 `GaussianBlur` 快 **`3.46×`**、`ColorMatrix` 快 **`3.24×`**、`SkSL HLSL` 快 **`1.58×`**，且 D3D11 2D 與濾鏡路徑皆維持 **`0 B` GC**）。另注意：針對 `512×512` 單次離屏濾鏡，雙方 GPU 上傳＋回讀皆慢於 Morion 純 C# AVX-512 記憶體內運算（`103.51 μs`–`109.244 μs`），除非資料全程常駐 VRAM（如右欄 Skia GPU 純提交 `9.397 μs`–`48.77 μs`）。

### 3.3 Windows WIC 原生作業系統編解碼（CPU COM 封裝，非 GPU · 8 場景）

Windows Imaging Component (WIC) 為作業系統原生 CPU 編解碼委派介面（非 GPU 加速）；Morion 純託管 SIMD 編解碼（含純託管 RFC 1950/1951 區塊級 DEFLATE 壓縮器）在全部 `8 / 8` 場景中**全數快於 WIC**（純軟幾何平均較 WIC 快 **`1.97×`**）：

| 場景 | SkiaSharp CPU | Morion 純軟體 (SW) | Morion WIC (OS 原生) | WIC vs 純軟 |
| :--- | ---: | ---: | ---: | :---: |
| `Decode_Jpeg_1024x768_Q85` | 2.64 ms | 993.1 μs (**2.66×**) | 1.35 ms (1.96×) | 0.74× |
| `Decode_Png_1024x768` | 5.51 ms | 3.17 ms (**1.74×**) | 4.94 ms (1.11×) | 0.64× |
| `Encode_Jpeg_1024x768_Q85` | 6.27 ms | 1.83 ms (**3.42×**) | 2.61 ms (2.40×) | 0.70× |
| `Encode_Png_1024x768` | 107.46 ms | 18.01 ms (**5.97×**) | 28.84 ms (3.73×) | 0.62× |
| `Decode_Bmp_1024x768` | 686.36 μs | 51.70 μs (**13.28×**) | 446.51 μs (1.54×) | 0.12× |
| `Decode_Gif_512x512` | 420.69 μs | 233.99 μs (**1.80×**) | 483.06 μs (0.87×) | 0.48× |
| `Codec_Jpeg_FHD1920x1080_Q80_Decode` | 5.81 ms | 1.98 ms (**2.94×**) | 3.25 ms (1.79×) | 0.61× |
| `Codec_Png_Odd643x477_Alpha_Decode` | 2.81 ms | 1.55 ms (**1.81×**) | 2.48 ms (1.13×) | 0.62× |
| **幾何平均** | `1.00×` | **3.24×** | 1.64× | 0.51× |

## 4. 完整 BenchmarkDotNet 速度基準明細（全部 18 套件 · 96 場景 · 254 項實測）

### Canvas 2D 繪圖 (`12` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| Canvas2D | `FillRect_500` | `FillRect_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.95 ms | 28.651 μs | 1.00 | 基準 (1.00×) | 0 B |
| Canvas2D | `FillRect_500` | `FillRect_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 211.52 μs | 5.393 μs | 0.07 | **13.96×** | 0 B |
| Canvas2D | `FillRect_500` | `FillRect_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 926.38 μs | 62.927 μs | 0.31 | **3.19×** | 0 B |
| Canvas2D | `FillRect_500` | `FillRect_Morion_Software` (Morion SW) | 1.14 ms | 21.925 μs | 0.38 | **2.60×** | 0 B |
| Canvas2D | `FillRect_500` | `FillRect_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 55.28 μs | 3.028 μs | 0.02 | **53.41×** | 0 B |
| Canvas2D | `FillRect_500` | `FillRect_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 260.60 μs | 37.945 μs | 0.09 | **11.33×** | 0 B |
| Canvas2D | `UiDashboard_800x600` | `UiDashboard_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.60 ms | 44.753 μs | 1.00 | 基準 (1.00×) | 0 B |
| Canvas2D | `UiDashboard_800x600` | `UiDashboard_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 62.64 μs | 3.700 μs | 0.02 | **41.47×** | 0 B |
| Canvas2D | `UiDashboard_800x600` | `UiDashboard_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 772.87 μs | 37.200 μs | 0.30 | **3.36×** | 0 B |
| Canvas2D | `UiDashboard_800x600` | `UiDashboard_Morion_Software` (Morion SW) | 1.07 ms | 18.436 μs | 0.41 | **2.43×** | 0 B |
| Canvas2D | `UiDashboard_800x600` | `UiDashboard_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 34.61 μs | 3.738 μs | 0.01 | **75.06×** | 0 B |
| Canvas2D | `UiDashboard_800x600` | `UiDashboard_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 212.93 μs | 5.626 μs | 0.08 | **12.20×** | 0 B |
| AdvancedRendering | `DashStroke_24Curves` | `DashStroke_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.46 ms | 75.662 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedRendering | `DashStroke_24Curves` | `DashStroke_Morion_Software` (Morion SW) | 396.02 μs | 34.669 μs | 0.27 | **3.67×** | 0 B |
| AdvancedRendering | `DrawVertices_200Triangles` | `DrawVertices_SkiaSharp_Cpu` (SkiaSharp CPU) | 415.36 μs | 8.206 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedRendering | `DrawVertices_200Triangles` | `DrawVertices_Morion_Software` (Morion SW) | 188.94 μs | 8.234 μs | 0.45 | **2.20×** | 0 B |
| AdvancedRendering | `RadialGradient_32Circles` | `RadialGradient_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.28 ms | 45.685 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedRendering | `RadialGradient_32Circles` | `RadialGradient_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 76.30 μs | 3.219 μs | 0.03 | **29.83×** | 0 B |
| AdvancedRendering | `RadialGradient_32Circles` | `RadialGradient_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 719.45 μs | 37.664 μs | 0.32 | **3.16×** | 0 B |
| AdvancedRendering | `RadialGradient_32Circles` | `RadialGradient_Morion_Software` (Morion SW) | 599.87 μs | 29.972 μs | 0.26 | **3.79×** | 0 B |
| AdvancedRendering | `RadialGradient_32Circles` | `RadialGradient_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 27.63 μs | 2.675 μs | 0.01 | **82.36×** | 0 B |
| AdvancedRendering | `RadialGradient_32Circles` | `RadialGradient_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 203.02 μs | 10.522 μs | 0.09 | **11.21×** | 0 B |
| AdvancedRendering | `SaveLayer_ClipRoundRect` | `SaveLayerClip_SkiaSharp_Cpu` (SkiaSharp CPU) | 886.54 μs | 25.035 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedRendering | `SaveLayer_ClipRoundRect` | `SaveLayerClip_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 136.38 μs | 8.238 μs | 0.15 | **6.50×** | 0 B |
| AdvancedRendering | `SaveLayer_ClipRoundRect` | `SaveLayerClip_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 887.17 μs | 39.802 μs | 1.00 | **1.00×** | 0 B |
| AdvancedRendering | `SaveLayer_ClipRoundRect` | `SaveLayerClip_Morion_Software` (Morion SW) | 228.48 μs | 14.248 μs | 0.26 | **3.88×** | 0 B |
| AdvancedRendering | `SaveLayer_ClipRoundRect` | `SaveLayerClip_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 69.48 μs | 2.530 μs | 0.08 | **12.76×** | 0 B |
| AdvancedRendering | `SaveLayer_ClipRoundRect` | `SaveLayerClip_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 316.62 μs | 47.370 μs | 0.36 | **2.80×** | 0 B |
| AdvancedRendering | `SpriteBlit_100Images` | `SpriteBlit_SkiaSharp_Cpu` (SkiaSharp CPU) | 4.62 ms | 57.196 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedRendering | `SpriteBlit_100Images` | `SpriteBlit_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 66.66 μs | 2.088 μs | 0.01 | **69.31×** | 0 B |
| AdvancedRendering | `SpriteBlit_100Images` | `SpriteBlit_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 723.39 μs | 57.841 μs | 0.16 | **6.39×** | 0 B |
| AdvancedRendering | `SpriteBlit_100Images` | `SpriteBlit_Morion_Software` (Morion SW) | 543.08 μs | 6.813 μs | 0.12 | **8.51×** | 0 B |
| AdvancedRendering | `SpriteBlit_100Images` | `SpriteBlit_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 41.72 μs | 3.333 μs | 0.01 | **110.74×** | 0 B |
| AdvancedRendering | `SpriteBlit_100Images` | `SpriteBlit_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 222.60 μs | 33.129 μs | 0.05 | **20.76×** | 0 B |
| CanvasShadersAndBlend | `BlendModes_60Rects` | `BlendModes_SkiaSharp_Cpu` (SkiaSharp CPU) | 565.24 μs | 10.653 μs | 1.00 | 基準 (1.00×) | 0 B |
| CanvasShadersAndBlend | `BlendModes_60Rects` | `BlendModes_Morion_Software` (Morion SW) | 243.75 μs | 16.946 μs | 0.43 | **2.32×** | 0 B |
| CanvasShadersAndBlend | `ImagePattern_ScaledRotated_800x600` | `ImagePatternScaledRotated_SkiaSharp_Cpu` (SkiaSharp CPU) | 5.42 ms | 68.060 μs | 1.00 | 基準 (1.00×) | 0 B |
| CanvasShadersAndBlend | `ImagePattern_ScaledRotated_800x600` | `ImagePatternScaledRotated_Morion_Software` (Morion SW) | 497.10 μs | 6.454 μs | 0.09 | **10.90×** | 0 B |
| CanvasShadersAndBlend | `ImagePattern_Tiled_800x600` | `ImagePattern_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.47 ms | 24.492 μs | 1.00 | 基準 (1.00×) | 0 B |
| CanvasShadersAndBlend | `ImagePattern_Tiled_800x600` | `ImagePattern_Morion_Software` (Morion SW) | 26.52 μs | 1.070 μs | 0.02 | **55.42×** | 0 B |
| CanvasShadersAndBlend | `SweepGradient_32Circles` | `SweepGradient_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.34 ms | 27.122 μs | 1.00 | 基準 (1.00×) | 0 B |
| CanvasShadersAndBlend | `SweepGradient_32Circles` | `SweepGradient_Morion_Software` (Morion SW) | 367.81 μs | 3.877 μs | 0.16 | **6.36×** | 0 B |
| CanvasShadersAndBlend | `TransformStack_64RotatedCards` | `TransformStack_SkiaSharp_Cpu` (SkiaSharp CPU) | 861.45 μs | 13.200 μs | 1.00 | 基準 (1.00×) | 0 B |
| CanvasShadersAndBlend | `TransformStack_64RotatedCards` | `TransformStack_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 43.49 μs | 681.0 ns | 0.05 | **19.81×** | 0 B |
| CanvasShadersAndBlend | `TransformStack_64RotatedCards` | `TransformStack_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 677.89 μs | 15.526 μs | 0.79 | **1.27×** | 0 B |
| CanvasShadersAndBlend | `TransformStack_64RotatedCards` | `TransformStack_Morion_Software` (Morion SW) | 300.01 μs | 3.312 μs | 0.35 | **2.87×** | 0 B |
| CanvasShadersAndBlend | `TransformStack_64RotatedCards` | `TransformStack_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 39.88 μs | 1.571 μs | 0.05 | **21.60×** | 0 B |
| CanvasShadersAndBlend | `TransformStack_64RotatedCards` | `TransformStack_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 222.39 μs | 28.605 μs | 0.26 | **3.87×** | 0 B |

### 向量與路徑運算 (`9` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| VectorAndPath | `PathOps_Xor` | `PathOps_Xor_SkiaSharp_Cpu` (SkiaSharp CPU) | 14.52 μs | 1.38 μs | 1.00 | 基準 (1.00×) | 88 B |
| VectorAndPath | `PathOps_Xor` | `PathOps_Xor_Morion_Software` (Morion SW) | 288.0 ns | 16.31 ns | 0.02 | **50.41×** | 568 B |
| VectorAndPath | `VectorPath_24Paths` | `VectorPath_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.06 ms | 107.73 μs | 1.00 | 基準 (1.00×) | 0 B |
| VectorAndPath | `VectorPath_24Paths` | `VectorPath_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 106.53 μs | 8.15 μs | 0.10 | **9.92×** | 0 B |
| VectorAndPath | `VectorPath_24Paths` | `VectorPath_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 793.63 μs | 68.74 μs | 0.75 | **1.33×** | 0 B |
| VectorAndPath | `VectorPath_24Paths` | `VectorPath_Morion_Software` (Morion SW) | 411.88 μs | 6.57 μs | 0.39 | **2.57×** | 0 B |
| VectorAndPath | `VectorPath_24Paths` | `VectorPath_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 35.19 μs | 3.02 μs | 0.03 | **30.04×** | 0 B |
| VectorAndPath | `VectorPath_24Paths` | `VectorPath_Morion_HwD2D1_WithReadback` (Morion HW (D2D1+Readback)) | 213.05 μs | 25.39 μs | 0.20 | **4.96×** | 0 B |
| AdvancedFiltersAndDocs | `SvgPathParse_20Paths` | `SvgPathParse_SkiaSharp` (SkiaSharp CPU) | 21.745 μs | 834.8 ns | 1.00 | 基準 (1.00×) | 1.7 KB |
| AdvancedFiltersAndDocs | `SvgPathParse_20Paths` | `SvgPathParse_Morion` (Morion SW) | 15.571 μs | 690.4 ns | 0.72 | **1.40×** | 14.1 KB |
| VectorGeometryAndRegion | `PathEffect_CornerAndDiscrete` | `PathEffect_SkiaSharp_Cpu` (SkiaSharp CPU) | 482.06 μs | 20.88 μs | 1.00 | 基準 (1.00×) | 0 B |
| VectorGeometryAndRegion | `PathEffect_CornerAndDiscrete` | `PathEffect_Morion_Software` (Morion SW) | 140.67 μs | 3.42 μs | 0.29 | **3.43×** | 16.5 KB |
| VectorGeometryAndRegion | `PathMeasure_PosTan_Segments` | `PathMeasure_SkiaSharp` (SkiaSharp CPU) | 3.94 μs | 87.96 ns | 1.00 | 基準 (1.00×) | 248 B |
| VectorGeometryAndRegion | `PathMeasure_PosTan_Segments` | `PathMeasure_Morion` (Morion SW) | 2.70 μs | 139.95 ns | 0.68 | **1.46×** | 5.3 KB |
| VectorGeometryAndRegion | `PathOps_Difference` | `PathOps_Difference_SkiaSharp` (SkiaSharp CPU) | 14.69 μs | 655.04 ns | 1.00 | 基準 (1.00×) | 88 B |
| VectorGeometryAndRegion | `PathOps_Difference` | `PathOps_Difference_Morion` (Morion SW) | 173.2 ns | 7.23 ns | 0.01 | **84.84×** | 352 B |
| VectorGeometryAndRegion | `PathOps_Union` | `PathOps_Union_SkiaSharp` (SkiaSharp CPU) | 14.66 μs | 350.17 ns | 1.00 | 基準 (1.00×) | 88 B |
| VectorGeometryAndRegion | `PathOps_Union` | `PathOps_Union_Morion` (Morion SW) | 186.6 ns | 5.31 ns | 0.01 | **78.56×** | 368 B |
| VectorGeometryAndRegion | `PathStroker_12Curves` | `PathStroker_SkiaSharp` (SkiaSharp CPU) | 16.29 μs | 529.47 ns | 1.00 | 基準 (1.00×) | 2.0 KB |
| VectorGeometryAndRegion | `PathStroker_12Curves` | `PathStroker_Morion` (Morion SW · `v1.2.0`) | 3.73 μs | 43.70 ns | 0.23 | **4.37×** | 12.7 KB (`*Into` `0 B`) |
| VectorGeometryAndRegion | `Region_BooleanOps_32Rects` | `RegionOps_SkiaSharp` (SkiaSharp CPU) | 9.91 μs | 353.13 ns | 1.00 | 基準 (1.00×) | 80 B |
| VectorGeometryAndRegion | `Region_BooleanOps_32Rects` | `RegionOps_Morion` (Morion SW) | 6.37 μs | 216.01 ns | 0.64 | **1.56×** | 48 B |

### 濾鏡與影像縮放 (`12` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| ImagingAndFilter | `GaussianBlur_512x512_Sigma4` | `GaussianBlur_SkiaSharp_Cpu` (SkiaSharp CPU) | 228.56 μs | 9.034 μs | 1.00 | 基準 (1.00×) | 0 B |
| ImagingAndFilter | `GaussianBlur_512x512_Sigma4` | `GaussianBlur_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 48.77 μs | 3.269 μs | 0.21 | **4.69×** | 0 B |
| ImagingAndFilter | `GaussianBlur_512x512_Sigma4` | `GaussianBlur_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 697.85 μs | 37.281 μs | 3.05 | **0.33×** | 248 B |
| ImagingAndFilter | `GaussianBlur_512x512_Sigma4` | `GaussianBlur_Morion_Software` (Morion SW) | 103.51 μs | 900.0 ns | 0.45 | **2.21×** | 160 B |
| ImagingAndFilter | `GaussianBlur_512x512_Sigma4` | `GaussianBlur_Morion_HwD2D1` (Morion HW (D2D1)) | 201.90 μs | 9.015 μs | 0.88 | **1.13×** | 0 B |
| ImagingAndFilter | `Resize_Bilinear_512_To_1024` | `ResizeBilinear_SkiaSharp_Cpu` (SkiaSharp CPU) | 5.82 ms | 250.280 μs | 1.00 | 基準 (1.00×) | 224 B |
| ImagingAndFilter | `Resize_Bilinear_512_To_1024` | `ResizeBilinear_Morion_Software` (Morion SW) | 1.47 ms | 56.618 μs | 0.25 | **3.97×** | 80 B |
| ImagingAndFilter | `Resize_Mitchell_512_To_768` | `ResizeMitchell_SkiaSharp_Cpu` (SkiaSharp CPU) | 9.87 ms | 94.402 μs | 1.00 | 基準 (1.00×) | 224 B |
| ImagingAndFilter | `Resize_Mitchell_512_To_768` | `ResizeMitchell_Morion_Software` (Morion SW) | 527.87 μs | 8.154 μs | 0.05 | **18.69×** | 120 B |
| AdvancedFiltersAndDocs | `ColorMatrix_512x512` | `ColorMatrix_SkiaSharp_Cpu` (SkiaSharp CPU) | 629.207 μs | 7.7945 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedFiltersAndDocs | `ColorMatrix_512x512` | `ColorMatrix_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 9.397 μs | 988.5 ns | 0.01 | **66.96×** | 0 B |
| AdvancedFiltersAndDocs | `ColorMatrix_512x512` | `ColorMatrix_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 644.852 μs | 97.4823 μs | 1.02 | **0.98×** | 248 B |
| AdvancedFiltersAndDocs | `ColorMatrix_512x512` | `ColorMatrix_Morion_Software` (Morion SW) | 109.244 μs | 10.6001 μs | 0.17 | **5.76×** | 0 B |
| AdvancedFiltersAndDocs | `ColorMatrix_512x512` | `ColorMatrix_Morion_HwD2D1` (Morion HW (D2D1)) | 198.925 μs | 26.4756 μs | 0.32 | **3.16×** | 0 B |
| AdvancedFiltersAndDocs | `Convolution3x3_512x512` | `Convolution3x3_SkiaSharp_Cpu` (SkiaSharp CPU) | 230.437 μs | 18.8919 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedFiltersAndDocs | `Convolution3x3_512x512` | `Convolution3x3_Morion_Software` (Morion SW) | 163.335 μs | 10.8049 μs | 0.71 | **1.41×** | 0 B |
| AdvancedFiltersAndDocs | `DropShadow_512x512` | `DropShadow_SkiaSharp_Cpu` (SkiaSharp CPU) | 237.391 μs | 17.8342 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedFiltersAndDocs | `DropShadow_512x512` | `DropShadow_Morion_Software` (Morion SW) | 74.285 μs | 2.6957 μs | 0.31 | **3.20×** | 0 B |
| ExtendedFiltersAndResizing | `ColorFilter_TableLut_512x512` | `TableLut_SkiaSharp_Cpu` (SkiaSharp CPU) | 881.6 μs | 53.24 μs | 1.00 | 基準 (1.00×) | 0 B |
| ExtendedFiltersAndResizing | `ColorFilter_TableLut_512x512` | `TableLut_Morion_Software` (Morion SW) | 381.6 μs | 18.22 μs | 0.43 | **2.31×** | 0 B |
| ExtendedFiltersAndResizing | `ComposedFilter_BlurAndColorMatrix` | `ComposedFilter_SkiaSharp_Cpu` (SkiaSharp CPU) | 839.2 μs | 52.78 μs | 1.00 | 基準 (1.00×) | 0 B |
| ExtendedFiltersAndResizing | `ComposedFilter_BlurAndColorMatrix` | `ComposedFilter_Morion_Software` (Morion SW) | 201.9 μs | 1.92 μs | 0.24 | **4.16×** | 160 B |
| ExtendedFiltersAndResizing | `Lighting_DistantDiffuse_512x512` | `DistantLit_SkiaSharp_Cpu` (SkiaSharp CPU) | 223.4 μs | 6.98 μs | 1.00 | 基準 (1.00×) | 0 B |
| ExtendedFiltersAndResizing | `Lighting_DistantDiffuse_512x512` | `DistantLit_Morion_Software` (Morion SW) | 155.9 μs | 2.32 μs | 0.70 | **1.43×** | 0 B |
| ExtendedFiltersAndResizing | `MaskFilter_BlurNormal_16Shapes` | `MaskFilterBlur_SkiaSharp_Cpu` (SkiaSharp CPU) | 353.0 μs | 14.29 μs | 1.00 | 基準 (1.00×) | 0 B |
| ExtendedFiltersAndResizing | `MaskFilter_BlurNormal_16Shapes` | `MaskFilterBlur_Morion_Software` (Morion SW) | 242.1 μs | 17.60 μs | 0.69 | **1.46×** | 0 B |
| ExtendedFiltersAndResizing | `Morphology_Dilate_512x512_R3` | `Dilate_SkiaSharp_Cpu` (SkiaSharp CPU) | 231.3 μs | 11.65 μs | 1.00 | 基準 (1.00×) | 0 B |
| ExtendedFiltersAndResizing | `Morphology_Dilate_512x512_R3` | `Dilate_Morion_Software` (Morion SW) | 129.3 μs | 10.32 μs | 0.56 | **1.79×** | 0 B |
| ExtendedFiltersAndResizing | `Resize_CatmullRom_512_To_768` | `ResizeCatmullRom_SkiaSharp_Cpu` (SkiaSharp CPU) | 9.82 ms | 53.06 μs | 1.00 | 基準 (1.00×) | 224 B |
| ExtendedFiltersAndResizing | `Resize_CatmullRom_512_To_768` | `ResizeCatmullRom_Morion_Software` (Morion SW) | 525.5 μs | 8.58 μs | 0.05 | **18.69×** | 120 B |

### 經典影像編解碼 (`15` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| ImageCodec | `Decode_Jpeg_1024x768_Q85` | `DecodeJpeg_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.64 ms | 128.27 μs | 1.00 | 基準 (1.00×) | 296 B |
| ImageCodec | `Decode_Jpeg_1024x768_Q85` | `DecodeJpeg_Morion_Software` (Morion SW) | 993.1 μs | 48.39 μs | 0.38 | **2.66×** | 19.0 KB |
| ImageCodec | `Decode_Jpeg_1024x768_Q85` | `DecodeJpeg_Morion_HwWic` (Morion HW (WIC)) | 1.35 ms | 26.49 μs | 0.51 | **1.96×** | 3.00 MB |
| ImageCodec | `Decode_Png_1024x768` | `DecodePng_SkiaSharp_Cpu` (SkiaSharp CPU) | 5.51 ms | 243.71 μs | 1.00 | 基準 (1.00×) | 297 B |
| ImageCodec | `Decode_Png_1024x768` | `DecodePng_Morion_Software` (Morion SW) | 3.17 ms | 254.95 μs | 0.58 | **1.74×** | 312 B |
| ImageCodec | `Decode_Png_1024x768` | `DecodePng_Morion_HwWic` (Morion HW (WIC)) | 4.94 ms | 119.37 μs | 0.90 | **1.11×** | 3.00 MB |
| ImageCodec | `Decode_WebP_1024x768_Q85` | `DecodeWebP_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.36 ms | 30.73 μs | 1.00 | 基準 (1.00×) | 296 B |
| ImageCodec | `Decode_WebP_1024x768_Q85` | `DecodeWebP_Morion_Software` (Morion SW) | 2.08 ms | 6.78 μs | 0.88 | **1.13×** | 0 B |
| ImageCodec | `Encode_Jpeg_1024x768_Q85` | `EncodeJpeg_SkiaSharp_Cpu` (SkiaSharp CPU) | 6.27 ms | 284.84 μs | 1.00 | 基準 (1.00×) | 320 B |
| ImageCodec | `Encode_Jpeg_1024x768_Q85` | `EncodeJpeg_Morion_Software` (Morion SW) | 1.83 ms | 32.92 μs | 0.29 | **3.42×** | 99.2 KB |
| ImageCodec | `Encode_Jpeg_1024x768_Q85` | `EncodeJpeg_Morion_HwWic` (Morion HW (WIC)) | 2.61 ms | 142.86 μs | 0.42 | **2.40×** | 99.2 KB |
| ImageCodec | `Encode_Png_1024x768` | `EncodePng_SkiaSharp_Cpu` (SkiaSharp CPU) | 107.46 ms | 1.59 ms | 1.00 | 基準 (1.00×) | 325 B |
| ImageCodec | `Encode_Png_1024x768` | `EncodePng_Morion_Software` (Morion SW) | 18.01 ms | 913.75 μs | 0.17 | **5.97×** | 330.0 KB |
| ImageCodec | `Encode_Png_1024x768` | `EncodePng_Morion_HwWic` (Morion HW (WIC)) | 28.84 ms | 1.61 ms | 0.27 | **3.73×** | 371.7 KB |
| ImageCodec | `Encode_WebP_1024x768_Q85` | `EncodeWebP_SkiaSharp_Cpu` (SkiaSharp CPU) | 31.19 ms | 2.05 ms | 1.00 | 基準 (1.00×) | 320 B |
| ImageCodec | `Encode_WebP_1024x768_Q85` | `EncodeWebP_Morion_Software` (Morion SW) | 4.95 ms | 88.62 μs | 0.16 | **6.31×** | 94.1 KB |
| ExtendedCodecsAndPixels | `Decode_Bmp_1024x768` | `DecodeBmp_SkiaSharp_Cpu` (SkiaSharp CPU) | 686.36 μs | 41.600 μs | 1.00 | 基準 (1.00×) | 296 B |
| ExtendedCodecsAndPixels | `Decode_Bmp_1024x768` | `DecodeBmp_Morion_Software` (Morion SW) | 51.70 μs | 1.337 μs | 0.08 | **13.28×** | 0 B |
| ExtendedCodecsAndPixels | `Decode_Bmp_1024x768` | `DecodeBmp_Morion_HwWic` (Morion HW (WIC)) | 446.51 μs | 5.827 μs | 0.65 | **1.54×** | 3.00 MB |
| ExtendedCodecsAndPixels | `Decode_Gif_512x512` | `DecodeGif_SkiaSharp_Cpu` (SkiaSharp CPU) | 420.69 μs | 15.975 μs | 1.00 | 基準 (1.00×) | 296 B |
| ExtendedCodecsAndPixels | `Decode_Gif_512x512` | `DecodeGif_Morion_Software` (Morion SW) | 233.99 μs | 11.049 μs | 0.56 | **1.80×** | 0 B |
| ExtendedCodecsAndPixels | `Decode_Gif_512x512` | `DecodeGif_Morion_HwWic` (Morion HW (WIC)) | 483.06 μs | 8.589 μs | 1.15 | **0.87×** | 1.00 MB |
| ExtendedCodecsAndPixels | `Decode_Ico_MultiSize` | `DecodeIco_SkiaSharp_Cpu` (SkiaSharp CPU) | 515.52 μs | 28.502 μs | 1.00 | 基準 (1.00×) | 296 B |
| ExtendedCodecsAndPixels | `Decode_Ico_MultiSize` | `DecodeIco_Morion_Software` (Morion SW) | 257.07 μs | 433.0 ns | 0.50 | **2.01×** | 312 B |
| ExtendedCodecsAndPixels | `Decode_WebP_Lossless_512x512` | `DecodeWebPLossless_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.47 ms | 40.901 μs | 1.00 | 基準 (1.00×) | 296 B |
| ExtendedCodecsAndPixels | `Decode_WebP_Lossless_512x512` | `DecodeWebPLossless_Morion_Software` (Morion SW) | 1.49 ms | 108.794 μs | 0.60 | **1.66×** | 120 B |
| ExtendedCodecsAndPixels | `PixelConvert_RgbaToBgra_1024x768` | `PixelConvert_RgbaToBgra_SkiaSharp` (SkiaSharp CPU) | 79.17 μs | 2.092 μs | 1.00 | 基準 (1.00×) | 224 B |
| ExtendedCodecsAndPixels | `PixelConvert_RgbaToBgra_1024x768` | `PixelConvert_RgbaToBgra_Morion` (Morion SW) | 45.20 μs | 758.0 ns | 0.57 | **1.75×** | 0 B |
| ExtendedCodecsAndPixels | `PixelConvert_RgbaToRgb565_1024x768` | `PixelConvert_RgbaToRgb565_SkiaSharp` (SkiaSharp CPU) | 476.50 μs | 21.058 μs | 1.00 | 基準 (1.00×) | 224 B |
| ExtendedCodecsAndPixels | `PixelConvert_RgbaToRgb565_1024x768` | `PixelConvert_RgbaToRgb565_Morion` (Morion SW) | 114.98 μs | 7.713 μs | 0.24 | **4.14×** | 0 B |
| Vp8Deblocking | `VP8_LossyQ85_1024x768` | `DecodeLargeVp8_SkiaSharp` (SkiaSharp CPU) | 2.43 ms | 53.2837 μs | 1.00 | 基準 (1.00×) | 296 B |
| Vp8Deblocking | `VP8_LossyQ85_1024x768` | `DecodeLargeVp8_Morion_Software` (Morion SW) | 2.16 ms | 34.4393 μs | 0.89 | **1.13×** | 0 B |
| Vp8Deblocking | `VP8_NormalDeblock_64x48` | `DecodeNormalDeblock_SkiaSharp` (SkiaSharp CPU) | 14.022 μs | 183.0 ns | 1.00 | 基準 (1.00×) | 296 B |
| Vp8Deblocking | `VP8_NormalDeblock_64x48` | `DecodeNormalDeblock_Morion_Software` (Morion SW) | 11.031 μs | 109.3 ns | 0.79 | **1.27×** | 0 B |
| Vp8Deblocking | `VP8_SimpleDeblock_64x48` | `DecodeSimpleDeblock_SkiaSharp` (SkiaSharp CPU) | 12.875 μs | 138.2 ns | 1.00 | 基準 (1.00×) | 296 B |
| Vp8Deblocking | `VP8_SimpleDeblock_64x48` | `DecodeSimpleDeblock_Morion_Software` (Morion SW) | 9.726 μs | 262.3 ns | 0.76 | **1.32×** | 0 B |

### 次世代編解碼 (`8` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| NextGenParsing | `NextGen_AVIF_Decode` | `Avif_Decode_420Q60_Morion` (Morion SW) | 43.594 μs | 1.8194 μs | - | - | 19.5 KB |
| NextGenParsing | `NextGen_AVIF_Decode` | `Avif_Decode_10Bit420_Morion` (Morion SW) | 83.831 μs | 7.0996 μs | - | - | 19.7 KB |
| NextGenParsing | `NextGen_AVIF_Decode` | `Avif_Decode_Lossless444_Morion` (Morion SW) | 110.012 μs | 5.8258 μs | - | - | 20.5 KB |
| NextGenParsing | `NextGen_AVIF_Encode` | `Avif_Encode_LossyQ85_Morion` (Morion SW) | 75.354 μs | 3.3766 μs | - | - | 20.4 KB |
| NextGenParsing | `NextGen_AVIF_Encode` | `Avif_Encode_Lossless_Morion` (Morion SW) | 128.439 μs | 5.9505 μs | - | - | 26.1 KB |
| NextGenParsing | `NextGen_DNG_Decode` | `Dng_Decode_LinearRawDeflate_Morion` (Morion SW) | 20.796 μs | 861.6 ns | - | - | 13.6 KB |
| NextGenParsing | `NextGen_DNG_Decode` | `Dng_Decode_BayerCfa_Morion` (Morion SW) | 24.650 μs | 2.2112 μs | - | - | 13.3 KB |
| NextGenParsing | `NextGen_DNG_Decode` | `Dng_Decode_Pixmap16Bit_Morion` (Morion SW) | 38.516 μs | 1.4430 μs | - | - | 25.5 KB |
| NextGenParsing | `NextGen_DNG_Encode` | `Dng_Encode_BayerCfa_Morion` (Morion SW) | 2.459 μs | 91.1 ns | - | - | 12.4 KB |
| NextGenParsing | `NextGen_DNG_Encode` | `Dng_Encode_LinearRawDeflate_Morion` (Morion SW) | 39.338 μs | 1.7040 μs | - | - | 10.7 KB |
| NextGenParsing | `NextGen_HEIF_Decode` | `Heif_Decode_HevcQ70_Morion` (Morion SW) | 71.819 μs | 6.4637 μs | - | - | 88.1 KB |
| NextGenParsing | `NextGen_HEIF_Decode` | `Heif_Decode_Hevc10Bit_Morion` (Morion SW) | 84.447 μs | 4.6015 μs | - | - | 88.2 KB |
| NextGenParsing | `NextGen_HEIF_Decode` | `Heif_Decode_HevcLossless444_Morion` (Morion SW) | 121.039 μs | 4.3631 μs | - | - | 103.1 KB |
| NextGenParsing | `NextGen_HEIF_Encode` | `Heif_Encode_HevcLossless_Morion` (Morion SW) | 11.273 μs | 490.1 ns | - | - | 94.0 KB |
| NextGenParsing | `NextGen_HEIF_Encode` | `Heif_Encode_HevcLossyQ85_Morion` (Morion SW) | 72.661 μs | 2.2628 μs | - | - | 25.3 KB |
| NextGenParsing | `NextGen_JXL_Decode` | `Jxl_Decode_VarDctLossy_Morion` (Morion SW · `v1.2.0`) | 78.520 μs | 1.0030 μs | - | - | 14.1 KB |
| NextGenParsing | `NextGen_JXL_Decode` | `Jxl_Decode_VarDctLossy_Morion_Into` (Morion SW · `v1.2.0`) | 80.540 μs | 0.9990 μs | - | - | 1.7 KB |
| NextGenParsing | `NextGen_JXL_Decode` | `Jxl_Decode_ModularLossless_Morion` (Morion SW) | 357.344 μs | 6.3662 μs | - | - | 105.9 KB |
| NextGenParsing | `NextGen_JXL_Decode` | `Jxl_Decode_VarDctMultiGroup_300x280_Morion` (Morion SW) | 1.92 ms | 33.8149 μs | - | - | 447.2 KB |
| NextGenParsing | `NextGen_JXL_Encode` | `Jxl_Encode_ModularLossless_Morion` (Morion SW) | 20.577 μs | 1.8136 μs | - | - | 28.0 KB |
| NextGenParsing | `NextGen_JXL_Encode` | `Jxl_Encode_VarDctLossyQ85_Morion` (Morion SW · `v1.2.0`) | 29.180 μs | 1.6780 μs | - | - | 1.46 KB |
| NextGenParsing | `NextGen_JXL_Encode` | `Jxl_Encode_VarDctLossyQ85_Morion_Into` (Morion SW · `v1.2.0`) | 26.470 μs | 0.6920 μs | - | - | **0 B** |

### 文字排版與 SkSL (`7` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| TextAndSksl | `DrawText_30Lines_800x600` | `DrawText_SkiaSharp_Cpu` (SkiaSharp CPU) | 413.58 μs | 39.924 μs | 1.00 | 基準 (1.00×) | 4.7 KB |
| TextAndSksl | `DrawText_30Lines_800x600` | `DrawText_Morion_Software` (Morion SW) | 251.58 μs | 17.096 μs | 0.61 | **1.64×** | 0 B |
| TextAndSksl | `Sksl_Shader_256x256` | `Sksl_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.75 ms | 73.380 μs | 1.00 | 基準 (1.00×) | 208 B |
| TextAndSksl | `Sksl_Shader_256x256` | `Sksl_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 12.53 μs | 528.0 ns | 0.01 | **139.81×** | 208 B |
| TextAndSksl | `Sksl_Shader_256x256` | `Sksl_SkiaSharp_Gpu_WithReadback` (SkiaSharp GPU (GL+Readback)) | 110.72 μs | 26.399 μs | 0.06 | **15.82×** | 208 B |
| TextAndSksl | `Sksl_Shader_256x256` | `Sksl_Morion_Software` (Morion SW) | 145.09 μs | 2.435 μs | 0.08 | **12.07×** | 0 B |
| TextAndSksl | `Sksl_Shader_256x256` | `Sksl_Morion_HwHlsl` (Morion HW (HLSL)) | 70.28 μs | 15.626 μs | 0.04 | **24.93×** | 256.7 KB |
| Typography | `FontParse_TrueType_Bytes` | `FontParse_SkiaSharp` (SkiaSharp CPU) | 811.689 μs | 12.0647 μs | 1.00 | 基準 (1.00×) | 112 B |
| Typography | `FontParse_TrueType_Bytes` | `FontParse_Morion` (Morion SW) | 10.519 μs | 170.4 ns | 0.01 | **77.16×** | 46.7 KB |
| Typography | `GlyphOutline_ExtractPaths` | `GlyphOutline_SkiaSharp` (SkiaSharp CPU) | 6.074 μs | 55.8 ns | 1.00 | 基準 (1.00×) | 88 B |
| Typography | `GlyphOutline_ExtractPaths` | `GlyphOutline_Morion` (Morion SW) | 4.046 μs | 159.7 ns | 0.67 | **1.50×** | 36.4 KB |
| Typography | `MeasureText_100Strings` | `MeasureText_SkiaSharp` (SkiaSharp CPU) | 59.422 μs | 445.0 ns | 1.00 | 基準 (1.00×) | 0 B |
| Typography | `MeasureText_100Strings` | `MeasureText_Morion` (Morion SW) | 6.621 μs | 54.0 ns | 0.11 | **8.97×** | 0 B |
| Typography | `TextBlob_Draw_30Lines` | `TextBlobDraw_SkiaSharp_Cpu` (SkiaSharp CPU) | 360.747 μs | 8.1228 μs | 1.00 | 基準 (1.00×) | 0 B |
| Typography | `TextBlob_Draw_30Lines` | `TextBlobDraw_Morion_Software` (Morion SW) | 165.778 μs | 2.8305 μs | 0.46 | **2.18×** | 0 B |
| Typography | `WordWrap_Paragraph_Draw` | `WordWrapParagraph_SkiaSharp_Cpu` (SkiaSharp CPU) | 105.682 μs | 1.9236 μs | 1.00 | 基準 (1.00×) | 1.6 KB |
| Typography | `WordWrap_Paragraph_Draw` | `WordWrapParagraph_Morion_Software` (Morion SW) | 43.888 μs | 599.2 ns | 0.42 | **2.41×** | 0 B |

### 文件匯出與 Lottie (`11` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| DocumentsAndSerialization | `PdfExport_MultiPage_5Pages` | `PdfMultiPage_SkiaSharp` (SkiaSharp CPU) | 381.683 μs | 24.8873 μs | 1.00 | 基準 (1.00×) | 19.7 KB |
| DocumentsAndSerialization | `PdfExport_MultiPage_5Pages` | `PdfMultiPage_Morion` (Morion SW) | 236.678 μs | 13.0734 μs | 0.62 | **1.61×** | 56.2 KB |
| DocumentsAndSerialization | `Picture_Record_120Ops` | `PictureRecord_SkiaSharp` (SkiaSharp CPU) | 3.531 μs | 204.3 ns | 1.00 | 基準 (1.00×) | 2.0 KB |
| DocumentsAndSerialization | `Picture_Record_120Ops` | `PictureRecord_Morion` (Morion SW) | 1.250 μs | 36.2 ns | 0.35 | **2.82×** | 18.2 KB |
| DocumentsAndSerialization | `Picture_Serialize_Roundtrip` | `PictureSerialize_SkiaSharp` (SkiaSharp CPU) | 10.589 μs | 501.0 ns | 1.00 | 基準 (1.00×) | 208 B |
| DocumentsAndSerialization | `Picture_Serialize_Roundtrip` | `PictureSerialize_Morion` (Morion SW) | 8.205 μs | 172.5 ns | 0.77 | **1.29×** | 39.4 KB |
| DocumentsAndSerialization | `SvgExport_SolidVectorPage` | `SvgExportSolid_SkiaSharp` (SkiaSharp CPU) | 1.28 ms | 20.5290 μs | 1.00 | 基準 (1.00×) | 123.6 KB |
| DocumentsAndSerialization | `SvgExport_SolidVectorPage` | `SvgExportSolid_Morion` (Morion SW) | 8.204 μs | 588.4 ns | 0.01 | **155.99×** | 9.6 KB |
| DocumentsAndSerialization | `SvgExport_VectorPage` | `SvgExport_SkiaSharp` (SkiaSharp CPU) | 1.29 ms | 42.4809 μs | 1.00 | 基準 (1.00×) | 123.8 KB |
| DocumentsAndSerialization | `SvgExport_VectorPage` | `SvgExport_Morion` (Morion SW) | 8.744 μs | 195.8 ns | 0.01 | **147.52×** | 9.6 KB |
| LottieAndXps | `Document_Export_5Pages` | `PdfExport_5Pages_SkiaSharp` (SkiaSharp CPU) | 472.626 μs | 57.0360 μs | 1.00 | 基準 (1.00×) | 20.5 KB |
| LottieAndXps | `Document_Export_5Pages` | `PdfExport_5Pages_Morion` (Morion SW) | 292.687 μs | 8.0048 μs | 0.62 | **1.61×** | 59.7 KB |
| LottieAndXps | `Document_Export_5Pages` | `XpsExport_5Pages_Morion` (Morion SW) | 340.132 μs | 18.3752 μs | 0.72 | **1.39×** | 296.2 KB |
| LottieAndXps | `Document_Export_SinglePage` | `PdfExport_SinglePage_SkiaSharp` (SkiaSharp CPU) | 99.982 μs | 5.1219 μs | 1.00 | 基準 (1.00×) | 11.7 KB |
| LottieAndXps | `Document_Export_SinglePage` | `SvgExport_SinglePage_Morion` (Morion SW) | 7.477 μs | 351.4 ns | 0.07 | **13.37×** | 9.6 KB |
| LottieAndXps | `Document_Export_SinglePage` | `PdfExport_SinglePage_Morion` (Morion SW) | 59.769 μs | 3.5821 μs | 0.60 | **1.67×** | 20.2 KB |
| LottieAndXps | `Document_Export_SinglePage` | `XpsExport_SinglePage_Morion` (Morion SW) | 92.640 μs | 1.6694 μs | 0.93 | **1.08×** | 71.3 KB |
| LottieAndXps | `Document_Export_SinglePage` | `SvgExport_SinglePage_SkiaSharp` (SkiaSharp CPU) | 1.05 ms | 29.1626 μs | 10.51 | **0.10×** | 123.8 KB |
| LottieAndXps | `Lottie_3D_Expressions_256x256` | `Lottie_RenderFrame_3DAndExpressions_Morion` (Morion SW) | 43.496 μs | 143.8 ns | - | - | 7.6 KB |
| LottieAndXps | `Lottie_3D_Expressions_256x256` | `Lottie_RenderSequence_10Frames_Morion` (Morion SW) | 492.672 μs | 8.1639 μs | - | - | 76.3 KB |
| LottieAndXps | `Lottie_Vector2D_256x256` | `Lottie_Parse_VectorJson_Morion` (Morion SW) | 19.728 μs | 841.1 ns | - | - | 25.4 KB |
| LottieAndXps | `Lottie_Vector2D_256x256` | `Lottie_RenderFrame_Vector2D_Morion` (Morion SW) | 36.844 μs | 1.7067 μs | - | - | 4.5 KB |
| AdvancedFiltersAndDocs | `PdfExport_VectorPage` | `PdfExport_SkiaSharp` (SkiaSharp CPU) | 115.666 μs | 4.3699 μs | 1.00 | 基準 (1.00×) | 11.7 KB |
| AdvancedFiltersAndDocs | `PdfExport_VectorPage` | `PdfExport_Morion` (Morion SW) | 69.621 μs | 2.7384 μs | 0.60 | **1.66×** | 20.3 KB |
| AdvancedFiltersAndDocs | `RecordedPicture_Playback` | `PicturePlayback_SkiaSharp_Cpu` (SkiaSharp CPU) | 725.881 μs | 40.2251 μs | 1.00 | 基準 (1.00×) | 0 B |
| AdvancedFiltersAndDocs | `RecordedPicture_Playback` | `PicturePlayback_Morion_Software` (Morion SW) | 304.344 μs | 34.0753 μs | 0.42 | **2.39×** | 152 B |

### AV1 視訊與容器 (`6` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| Av1VideoAndAnimation | `AV1_Decode_1080p_30f` | `Decode_1080p_Svt_4Tile_VideoReader_ReusedBuffer` (Morion SW) | 87.18 ms | 1.63 ms | - | - | 8.62 MB |
| Av1VideoAndAnimation | `AV1_Decode_1080p_30f` | `Decode_1080p_Svt_4Tile_VideoReader_Rgba` (Morion SW) | 99.84 ms | 3.07 ms | - | - | 238.03 MB |
| Av1VideoAndAnimation | `AV1_Decode_320x240_30f` | `Decode_320x240_Svt_VideoReader_Rgba` (Morion SW) | 17.16 ms | 551.46 μs | - | - | 8.93 MB |
| Av1VideoAndAnimation | `AV1_Decode_4K_15f` | `Decode_4K_Svt_16Tile_VideoReader_ReusedBuffer` (Morion SW) | 86.51 ms | 3.68 ms | - | - | 32.30 MB |
| Av1VideoAndAnimation | `AV1_Decode_4K_15f` | `Decode_4K_Svt_16Tile_VideoReader_Rgba` (Morion SW) | 100.13 ms | 1.91 ms | - | - | 475.30 MB |
| Av1VideoAndAnimation | `AV1_Decode_640x360_30f` | `Decode_640x360_4Tile_VideoReader_ReusedBuffer` (Morion SW) | 26.86 ms | 635.28 μs | - | - | 1.05 MB |
| Av1VideoAndAnimation | `AV1_Decode_640x360_30f` | `Decode_640x360_4Tile_VideoReader_Rgba_Parallel` (Morion SW) | 28.01 ms | 579.83 μs | - | - | 26.54 MB |
| Av1VideoAndAnimation | `AV1_Decode_640x360_30f` | `Decode_640x360_1Tile_VideoReader_Rgba` (Morion SW) | 39.81 ms | 1.90 ms | - | - | 26.51 MB |
| Av1VideoAndAnimation | `AV1_Decode_Fixtures_8f` | `Decode_Rav1eSeg_Ivf_8f` (Morion SW) | 536.31 μs | 35.96 μs | - | - | 134.1 KB |
| Av1VideoAndAnimation | `AV1_Decode_Fixtures_8f` | `Decode_SvtPyramid_Mp4_8f` (Morion SW) | 736.93 μs | 62.00 μs | - | - | 167.4 KB |
| Av1VideoAndAnimation | `AV1_Decode_Fixtures_8f` | `Decode_AomAltRef_Mp4_8f` (Morion SW) | 834.67 μs | 79.89 μs | - | - | 130.4 KB |
| Av1VideoAndAnimation | `AV1_Decode_Fixtures_8f` | `Decode_AomPFrame_Ivf_8f` (Morion SW) | 853.87 μs | 86.18 μs | - | - | 128.8 KB |
| Av1VideoAndAnimation | `AV1_Decode_Fixtures_8f` | `Decode_AomAlpha_Avis_8f` (Morion SW) | 1.06 ms | 70.70 μs | - | - | 166.8 KB |
| Av1VideoAndAnimation | `AV1_Decode_Fixtures_8f` | `Decode_Aom10Bit_Ivf_8f` (Morion SW) | 2.86 ms | 186.01 μs | - | - | 128.8 KB |
| Av1VideoAndAnimation | `AV1_Demux_64x48_8f` | `Demux_Ivf_8f` (Morion SW) | 203.5 ns | 14.57 ns | - | - | 1.1 KB |
| Av1VideoAndAnimation | `AV1_Demux_64x48_8f` | `Demux_Mp4_8f` (Morion SW) | 430.0 ns | 32.30 ns | - | - | 2.4 KB |
| Av1VideoAndAnimation | `AV1_Demux_64x48_8f` | `Demux_Avis_8f` (Morion SW) | 580.6 ns | 43.28 ns | - | - | 3.1 KB |

### 跨目標對比 (`16` 場景)

| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |
| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |
| CrossTargetComparison | `Blur_Odd513x389_Aniso8x2_Alpha` | `BlurAniso513_SkiaSharp_Cpu` (SkiaSharp CPU) | 183.91 μs | 9.97 μs | 1.00 | 基準 (1.00×) | 0 B |
| CrossTargetComparison | `Blur_Odd513x389_Aniso8x2_Alpha` | `BlurAniso513_Morion_Software` (Morion SW) | 180.36 μs | 4.77 μs | 0.98 | **1.02×** | 160 B |
| CrossTargetComparison | `Blur_Odd777x533_Sigma6_Opaque` | `BlurOpaque777_SkiaSharp_Cpu` (SkiaSharp CPU) | 366.34 μs | 3.05 μs | 1.00 | 基準 (1.00×) | 0 B |
| CrossTargetComparison | `Blur_Odd777x533_Sigma6_Opaque` | `BlurOpaque777_Morion_Software` (Morion SW) | 151.66 μs | 2.18 μs | 0.41 | **2.42×** | 0 B |
| CrossTargetComparison | `Canvas_HD1280x720_MixedScene` | `CanvasHd_SkiaSharp_Cpu` (SkiaSharp CPU) | 5.77 ms | 91.41 μs | 1.00 | 基準 (1.00×) | 504 B |
| CrossTargetComparison | `Canvas_HD1280x720_MixedScene` | `CanvasHd_SkiaSharp_Gpu_Submit` (SkiaSharp GPU (GL Submit)) | 103.05 μs | 3.77 μs | 0.02 | **55.99×** | 504 B |
| CrossTargetComparison | `Canvas_HD1280x720_MixedScene` | `CanvasHd_SkiaSharp_Gpu_Readback` (SkiaSharp GPU (GL+Readback)) | 1.23 ms | 68.46 μs | 0.21 | **4.69×** | 504 B |
| CrossTargetComparison | `Canvas_HD1280x720_MixedScene` | `CanvasHd_Morion_Software` (Morion SW) | 1.79 ms | 44.39 μs | 0.31 | **3.23×** | 0 B |
| CrossTargetComparison | `Canvas_HD1280x720_MixedScene` | `CanvasHd_Morion_HwD2D1_Submit` (Morion HW (D2D1 Submit)) | 42.87 μs | 1.09 μs | 0.01 | **134.58×** | 0 B |
| CrossTargetComparison | `Canvas_HD1280x720_MixedScene` | `CanvasHd_Morion_HwD2D1_Readback` (Morion HW (D2D1+Readback)) | 358.86 μs | 25.91 μs | 0.06 | **16.08×** | 0 B |
| CrossTargetComparison | `Canvas_Odd643x477_Transparent` | `CanvasOddAlpha_SkiaSharp_Cpu` (SkiaSharp CPU) | 949.64 μs | 16.20 μs | 1.00 | 基準 (1.00×) | 88 B |
| CrossTargetComparison | `Canvas_Odd643x477_Transparent` | `CanvasOddAlpha_Morion_Software` (Morion SW) | 529.91 μs | 17.28 μs | 0.56 | **1.79×** | 0 B |
| CrossTargetComparison | `Codec_Jpeg_FHD1920x1080_Q80_Decode` | `DecodeJpegFhd_SkiaSharp_Cpu` (SkiaSharp CPU) | 5.81 ms | 40.39 μs | 1.00 | 基準 (1.00×) | 297 B |
| CrossTargetComparison | `Codec_Jpeg_FHD1920x1080_Q80_Decode` | `DecodeJpegFhd_Morion_Software` (Morion SW) | 1.98 ms | 29.62 μs | 0.34 | **2.94×** | 18.9 KB |
| CrossTargetComparison | `Codec_Jpeg_FHD1920x1080_Q80_Decode` | `DecodeJpegFhd_Morion_HwWic` (Morion HW (WIC)) | 3.25 ms | 122.73 μs | 0.56 | **1.79×** | 7.91 MB |
| CrossTargetComparison | `Codec_Png_Odd643x477_Alpha_Decode` | `DecodePngOdd_SkiaSharp_Cpu` (SkiaSharp CPU) | 2.81 ms | 27.98 μs | 1.00 | 基準 (1.00×) | 296 B |
| CrossTargetComparison | `Codec_Png_Odd643x477_Alpha_Decode` | `DecodePngOdd_Morion_Software` (Morion SW) | 1.55 ms | 4.38 μs | 0.55 | **1.81×** | 312 B |
| CrossTargetComparison | `Codec_Png_Odd643x477_Alpha_Decode` | `DecodePngOdd_Morion_HwWic` (Morion HW (WIC)) | 2.48 ms | 126.00 μs | 0.88 | **1.13×** | 1.17 MB |
| CrossTargetComparison | `Codec_WebP_FHD1920x1080_Q80_Decode` | `DecodeWebpFhd_SkiaSharp_Cpu` (SkiaSharp CPU) | 6.76 ms | 368.90 μs | 1.00 | 基準 (1.00×) | 297 B |
| CrossTargetComparison | `Codec_WebP_FHD1920x1080_Q80_Decode` | `DecodeWebpFhd_Morion_Software` (Morion SW) | 5.47 ms | 547.07 μs | 0.81 | **1.24×** | 0 B |
| CrossTargetComparison | `Codec_WebP_Odd643x477_Q55_Decode` | `DecodeWebpOdd_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.03 ms | 23.06 μs | 1.00 | 基準 (1.00×) | 296 B |
| CrossTargetComparison | `Codec_WebP_Odd643x477_Q55_Decode` | `DecodeWebpOdd_Morion_Software` (Morion SW) | 848.69 μs | 24.64 μs | 0.82 | **1.22×** | 0 B |
| CrossTargetComparison | `Document_Export_PdfAndSvg_FHD` | `DocumentFhd_SkiaSharp_Cpu` (SkiaSharp CPU) | 4.68 ms | 366.17 μs | 1.00 | 基準 (1.00×) | 535.2 KB |
| CrossTargetComparison | `Document_Export_PdfAndSvg_FHD` | `DocumentFhd_Morion_Software` (Morion SW) | 137.63 μs | 5.35 μs | 0.03 | **33.99×** | 40.3 KB |
| CrossTargetComparison | `PathOps_ConcaveStar_Xor` | `PathOpsStar_SkiaSharp_Cpu` (SkiaSharp CPU) | 7.59 μs | 260.12 ns | 1.00 | 基準 (1.00×) | 88 B |
| CrossTargetComparison | `PathOps_ConcaveStar_Xor` | `PathOpsStar_Morion_Software` (Morion SW) | 1.78 μs | 65.52 ns | 0.23 | **4.26×** | 1.0 KB |
| CrossTargetComparison | `PathOps_CurvedBlobs_Union` | `PathOpsBlobs_SkiaSharp_Cpu` (SkiaSharp CPU) | 18.80 μs | 733.22 ns | 1.00 | 基準 (1.00×) | 88 B |
| CrossTargetComparison | `PathOps_CurvedBlobs_Union` | `PathOpsBlobs_Morion_Software` (Morion SW) | 6.76 μs | 272.98 ns | 0.36 | **2.78×** | 1.1 KB |
| CrossTargetComparison | `PathOps_UnequalCircles_Diff` | `PathOpsCircles_SkiaSharp_Cpu` (SkiaSharp CPU) | 13.13 μs | 1.39 μs | 1.00 | 基準 (1.00×) | 88 B |
| CrossTargetComparison | `PathOps_UnequalCircles_Diff` | `PathOpsCircles_Morion_Software` (Morion SW) | 196.4 ns | 14.67 ns | 0.01 | **66.87×** | 376 B |
| CrossTargetComparison | `PixelConvert_FHD1920x1080_BgraAnd565` | `PixelConvertFhd_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.66 ms | 160.96 μs | 1.00 | 基準 (1.00×) | 112 B |
| CrossTargetComparison | `PixelConvert_FHD1920x1080_BgraAnd565` | `PixelConvertFhd_Morion_Software` (Morion SW) | 438.32 μs | 11.67 μs | 0.26 | **3.79×** | 0 B |
| CrossTargetComparison | `Resize_Downscale_1080p_To_360p` | `ResizeDown_SkiaSharp_Cpu` (SkiaSharp CPU) | 1.32 ms | 39.68 μs | 1.00 | 基準 (1.00×) | 224 B |
| CrossTargetComparison | `Resize_Downscale_1080p_To_360p` | `ResizeDown_Morion_Software` (Morion SW) | 322.63 μs | 8.92 μs | 0.24 | **4.08×** | 80 B |
| CrossTargetComparison | `Resize_OddUpscale_333_To_997_Mitchell` | `ResizeOddMitchell_SkiaSharp_Cpu` (SkiaSharp CPU) | 12.90 ms | 148.64 μs | 1.00 | 基準 (1.00×) | 224 B |
| CrossTargetComparison | `Resize_OddUpscale_333_To_997_Mitchell` | `ResizeOddMitchell_Morion_Software` (Morion SW) | 418.49 μs | 21.02 μs | 0.03 | **30.83×** | 120 B |
| CrossTargetComparison | `Typography_MixedScripts_100Strings` | `TypographyMixed_SkiaSharp_Cpu` (SkiaSharp CPU) | 51.88 μs | 2.90 μs | 1.00 | 基準 (1.00×) | 0 B |
| CrossTargetComparison | `Typography_MixedScripts_100Strings` | `TypographyMixed_Morion_Software` (Morion SW) | 9.45 μs | 271.80 ns | 0.18 | **5.49×** | 0 B |

## 5. 高吞吐批次壓力測試與跨平台參考

### 5.1 批次 224×224 × 10,000 張影像吞吐量（`--batch-224-10k`）

- Windows · .NET 10.0.16 (X64) · 16 logical cores · 10,000 images (pool 64)

| 工作項目 | 測試場景 | 總耗時 (ms) | ms/張 | 吞吐量 (img/s) | 加速比 | 配置 (MB) | GC (0/1/2) |
| :--- | :--- | ---: | ---: | ---: | ---: | ---: | :---: |
| Resize 512→224 Bilinear | Seq 1T: SkiaSharp CPU | 3185.1 | 0.3185 | 3,140.0 | **1.00×** | 2.9 | `0/0/0` |
| Resize 512→224 Bilinear | Seq 1T: Morion SW | 1220.8 | 0.1221 | 8,191.0 | **2.61×** | 1915.5 | `10/10/10` |
| Resize 512→224 Bilinear | Seq 1T: Morion SW (ResizeInto Zero-GC) | 820.2 | 0.0820 | 12,192.0 | **3.88×** | 1.0 | `0/0/0` |
| Resize 512→224 Bilinear | Par All: SkiaSharp CPU | 344.6 | 0.0345 | 29,015.0 | **9.24×** | 2.9 | `0/0/0` |
| Resize 512→224 Bilinear | Par All: Morion SW | 167.5 | 0.0168 | 59,685.0 | **19.01×** | 1916.7 | `14/14/14` |
| Resize 512→224 Bilinear | Par All: Morion SW (ResizeInto Zero-GC) | 92.1 | 0.0092 | 108,579.0 | **34.58×** | 4.0 | `0/0/0` |
| Resize 512→224 CatmullRom | Seq 1T: SkiaSharp CPU | 9917.4 | 0.9917 | 1,008.0 | **1.00×** | 2.9 | `0/0/0` |
| Resize 512→224 CatmullRom | Seq 1T: Morion SW | 1131.5 | 0.1131 | 8,838.0 | **8.77×** | 1915.9 | `10/10/10` |
| Resize 512→224 CatmullRom | Seq 1T: Morion SW (ResizeInto Zero-GC) | 930.6 | 0.0931 | 10,745.0 | **10.66×** | 1.3 | `0/0/0` |
| Resize 512→224 CatmullRom | Par All: SkiaSharp CPU | 899.5 | 0.0900 | 11,117.0 | **11.03×** | 2.9 | `0/0/0` |
| Resize 512→224 CatmullRom | Par All: Morion SW | 188.9 | 0.0189 | 52,939.0 | **52.50×** | 1917.1 | `16/16/16` |
| Resize 512→224 CatmullRom | Par All: Morion SW (ResizeInto Zero-GC) | 127.8 | 0.0128 | 78,234.0 | **77.59×** | 4.6 | `0/0/0` |
| JPEG Decode 224×224 | Seq 1T: SkiaSharp CPU | 1725.0 | 0.1725 | 5,797.0 | **1.00×** | 2.8 | `0/0/0` |
| JPEG Decode 224×224 | Seq 1T: Morion SW (TryDecode) | 1252.6 | 0.1253 | 7,983.0 | **1.38×** | 2098.8 | `18/15/15` |
| JPEG Decode 224×224 | Seq 1T: Morion SW (TryDecodeInto) | 992.4 | 0.0992 | 10,077.0 | **1.74×** | 184.2 | `3/0/0` |
| JPEG Decode 224×224 | Seq 1T: Morion HwWic | 1283.6 | 0.1284 | 7,791.0 | **1.34×** | 1914.7 | `10/10/10` |
| JPEG Decode 224×224 | Par All: SkiaSharp CPU | 183.3 | 0.0183 | 54,563.0 | **9.41×** | 2.8 | `0/0/0` |
| JPEG Decode 224×224 | Par All: Morion SW (TryDecodeInto) | 91.9 | 0.0092 | 108,836.0 | **18.77×** | 189.1 | `4/1/0` |
| PNG Encode 224×224 | Seq 1T: SkiaSharp CPU | 75458.2 | 7.5458 | 133.0 | **1.00×** | 3.1 | `0/0/0` |
| PNG Encode 224×224 | Seq 1T: Morion SW | 16437.0 | 1.6437 | 608.0 | **4.59×** | 349.9 | `7/0/0` |
| PNG Encode 224×224 | Par All: SkiaSharp CPU | 6339.8 | 0.6340 | 1,577.0 | **11.90×** | 3.1 | `0/0/0` |
| PNG Encode 224×224 | Par All: Morion SW | 1451.4 | 0.1451 | 6,890.0 | **51.99×** | 365.7 | `8/1/0` |
| PNG Decode 224×224 | Seq 1T: SkiaSharp CPU | 4898.2 | 0.4898 | 2,042.0 | **1.00×** | 2.8 | `0/0/0` |
| PNG Decode 224×224 | Seq 1T: Morion SW (TryDecodeInto) | 3001.2 | 0.3001 | 3,332.0 | **1.63×** | 3.2 | `0/0/0` |
| PNG Decode 224×224 | Seq 1T: Morion HwWic | 4906.1 | 0.4906 | 2,038.0 | **1.00×** | 1914.7 | `8/8/8` |
| PNG Decode 224×224 | Par All: SkiaSharp CPU | 386.7 | 0.0387 | 25,858.0 | **12.67×** | 2.8 | `0/0/0` |
| PNG Decode 224×224 | Par All: Morion SW (TryDecodeInto) | 235.8 | 0.0236 | 42,411.0 | **20.77×** | 7.7 | `0/0/0` |
| Canvas 2D Render 224×224 | Seq 1T: SkiaSharp CPU | 216.9 | 0.0217 | 46,097.0 | **1.00×** | 1.7 | `0/0/0` |
| Canvas 2D Render 224×224 | Seq 1T: Morion SW (Draw+Save/Restore) | 62.9 | 0.0063 | 158,865.0 | **3.45×** | 0.5 | `0/0/0` |
| Canvas 2D Render 224×224 | Par All: SkiaSharp CPU | 24.3 | 0.0024 | 412,330.0 | **8.94×** | 1.7 | `0/0/0` |
| Canvas 2D Render 224×224 | Par All: Morion SW (Draw+Save/Restore) | 6.9 | 0.0007 | 1,448,310.0 | **31.42×** | 3.9 | `0/0/0` |
| Multi-Layer Composite 224×224 | Seq 1T: Morion Layers (4 layers+mask+adj) | 3466.1 | 0.3466 | 2,885.0 | **1.00×** | 1915.0 | `8/8/8` |
| Multi-Layer Composite 224×224 | Seq 1T: Morion Layers (CompositeInto Zero-GC) | 3248.2 | 0.3248 | 3,079.0 | **1.07×** | 0.4 | `0/0/0` |
| Multi-Layer Composite 224×224 | Par All: Morion Layers (4 layers+mask+adj) | 441.2 | 0.0441 | 22,668.0 | **7.86×** | 1915.8 | `11/11/11` |
| Multi-Layer Composite 224×224 | Par All: Morion Layers (CompositeInto Zero-GC) | 394.7 | 0.0395 | 25,338.0 | **8.78×** | 4.4 | `0/0/0` |

### 5.2 PNG 2K（2560×1440）× 50 幀連續吞吐量（`--png-2k-50`）

- Logical cores: `16` | Raw frame: `14.06 MB` | Total raw (50 frames): `703.1 MB`
- Runtime: `.NET 10.0.16` (X64)

| Scenario | Wall Time (ms) | ms/img | Throughput (img/s) | Speedup | CPU Time (ms) | CPU Eff vs Skia | Avg CPU % | Active Cores | Avg Size (KB) | Size Ratio | Alloc (MB) | GC (0/1/2) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Enc Seq: SkiaSharp CPU (libpng L6+5F) | 17454.9 | 349.10 | 2.86 | 1.00× | 17406.2 | 1.00× | 6.2% | 1.00 | 1104.6 | 1.000× | 0.0 | 0/0/0 |
| Enc Seq: Morion SW (Opt+5F, Opt-In Par) | 362.7 | 7.25 | 137.85 | 48.12× | 4343.8 | 4.01× | 74.9% | 11.98 | 1186.9 | 1.075× | 60.9 | 0/0/0 |
| Enc Seq: Morion SW (Default Opt+5F, 1T) | 3296.9 | 65.94 | 15.17 | 5.29× | 3359.4 | 5.18× | 6.4% | 1.02 | 1186.4 | 1.074× | 57.9 | 0/0/0 |
| Enc Seq: Morion HwWic | 4889.6 | 97.79 | 10.23 | 3.57× | 4921.9 | 3.54× | 6.3% | 1.01 | 1381.8 | 1.251× | 67.5 | 0/0/0 |
| Enc Seq: Morion SW (Fastest ref, Par) | 289.5 | 5.79 | 172.70 | 60.29× | 3671.9 | 4.74× | 79.3% | 12.68 | 2958.4 | 2.678× | 145.4 | 0/0/0 |
| Enc Par: SkiaSharp CPU (Parallel.For) | 1509.6 | 30.19 | 33.12 | 11.56× | 21453.1 | 0.81× | 88.8% | 14.21 | 1104.6 | 1.000× | 0.0 | 0/0/0 |
| Enc Par: Morion SW (Parallel.For, Default 1T) | 316.1 | 6.32 | 158.18 | 55.22× | 4171.9 | 4.17× | 82.5% | 13.20 | 1186.4 | 1.074× | 91.4 | 0/0/0 |
| Dec Seq: SkiaSharp CPU (SKBitmap.Decode) | 1163.7 | 23.27 | 42.97 | 1.00× | 1187.5 | 1.00× | 6.4% | 1.02 | 1104.6 | 1.000× | 0.0 | 0/0/0 |
| Dec Seq: Morion SW (TryDecode) | 726.3 | 14.53 | 68.84 | 1.60× | 734.4 | 1.62× | 6.3% | 1.01 | 1104.6 | 1.000× | 703.1 | 0/0/0 |
| Dec Seq: Morion SW (Zero-LOH TryDecodeInto) | 708.5 | 14.17 | 70.57 | 1.64× | 734.4 | 1.62× | 6.5% | 1.04 | 1104.6 | 1.000× | 14.1 | 0/0/0 |
| Dec Seq: Morion HwWic | 1077.6 | 21.55 | 46.40 | 1.08× | 1078.1 | 1.10× | 6.3% | 1.00 | 1104.6 | 1.000× | 703.1 | 0/0/0 |
| Dec Par: SkiaSharp CPU (Parallel.For) | 109.1 | 2.18 | 458.50 | 10.67× | 1250.0 | 0.95× | 71.6% | 11.46 | 1104.6 | 1.000× | 0.0 | 0/0/0 |
| Dec Par: Morion SW (Parallel.For, Default 1T) | 63.5 | 1.27 | 787.30 | 18.32× | 750.0 | 1.58× | 73.8% | 11.81 | 1104.6 | 1.000× | 703.1 | 0/0/0 |
| Dec Par: Morion SW (Par, Default + TryDecodeInto) | 65.2 | 1.30 | 767.29 | 17.86× | 765.6 | 1.55× | 73.4% | 11.75 | 1104.6 | 1.000× | 239.1 | 0/0/0 |

### 5.3 跨作業系統參考：WSL2 Ubuntu-24.04 JPEG XL VarDCT vs `libjxl v0.7.0`

- WSL2 Ubuntu-24.04 · Morion .NET 10 Release (AllowUnsafeBlocks=false) vs libjxl v0.7.0 / cjxl v0.7.0

| 工作項目 | 解析度 | Morion (ms) | Morion (MP/s) | libjxl 1T (ms) | libjxl 多執行緒 (ms) | 對比 1T | 每幀配置 |
| :--- | :---: | ---: | ---: | ---: | ---: | :---: | ---: |
| DEC vardct_e7_allstrat | 128×128 | 0.67 | 24.49 | 0.39 | 0.94 (8T) | 1.72× | 533 → 191 KB |
| DEC vardct_epf3 (EPF0+1+2) | 128×128 | 0.66 | 24.73 | 0.59 | 1.26 (8T) | 1.12× | 513 → 189 KB |
| DEC vardct_multigroup (EPF2) | 300×280 | 2.87 | 29.30 | 1.69 | 2.16 (8T) | 1.70× | 7,597 → 584 KB |
| DEC showcase_vardct_q85 | 800×450 | 1.45 | 248.07 | 2.19 | 1.08 (8T) | 0.66× | 10,419 → 1,667 KB |
| ENC showcase_vardct_q85 (Q85) | 800×450 | 3.32 | 108.50 | 98.09 | 50.14 (16T) | 0.03× | 2,454 KB |
| ENC multigroup_vardct_q85 (Q85) | 300×280 | 3.32 | 25.28 | 16.90 | 12.05 (16T) | 0.20× | 3,088 → 2,068 KB |

## 6. 視覺與感知保真度硬閘門（22/22 PASS）

| 驗證項目 | 類別 | 目標規格 | 狀態 | PSNR | SSIM | ΔE₀₀ | 實測指標明細 |
| :--- | :---: | :--- | :---: | ---: | ---: | ---: | :--- |
| `Canvas_HD1280x720_MixedScene` | rendering | 1280x720 SW+D2D1 | **PASS** | 45.71 dB | 0.9990 | 0.455 | SW PSNR=45.71 dB SSIM=0.9990 dE=0.455(p99=3.14) MAE=0.57 Max=53 <=3:95.71% \| D2D1 PSNR=45.54 dB SSIM=0.9990 dE=0.467 |
| `Canvas_Odd643x477_Transparent` | rendering | 643x477 Alpha SW | **PASS** | 38.08 dB | 0.9940 | 0.199 | Premul PSNR=38.08 dB SSIM=0.9940 dE=0.199(p99=3.69) MAE=0.55 Max=109 <=3:96.27% |
| `ImagePattern_ScaledRotated_800x600` | rendering | 800x600 SW | **PASS** | 55.98 dB | 0.9997 | 0.116 | PSNR=55.98 dB SSIM=0.9997 dE=0.116(p99=0.68) MAE=0.16 Max=2 <=3:100.00% |
| `PixelConvert_FHD1920x1080_BgraAnd565` | rendering | 1920x1080 BGRA+565 | **PASS** | - | - | - | BGRA diffBytes=0 \| RGB565 exact=99.19% maxBitDiff=1 |
| `PathOps_UnequalCircles` | vectors | 256x256 Mask+Grid | **PASS** | - | - | - | U:IoU=99.78%/G=100.00%(p=15/15), I:IoU=99.61%/G=100.00%(p=7/11), D:IoU=99.64%/G=100.00%(p=13/15), RD:IoU=99.47%/G=100.00%(p=9/11), X:IoU=99.60%/G=100.00%(p=22/26) |
| `PathOps_ConcaveStar_ChainOp` | vectors | 256x256 Mask+Grid | **PASS** | - | - | - | U:IoU=99.88%/G=100.00%(p=19/20), I:IoU=99.93%/G=100.00%(p=13/14), D:IoU=99.66%/G=100.00%(p=17/21), RD:IoU=99.84%/G=100.00%(p=15/19), X:IoU=99.76%/G=100.00%(p=32/34) |
| `PathOps_CubicBlobs_ChainOp` | vectors | 256x256 Mask+Grid | **PASS** | - | - | - | U:IoU=99.83%/G=100.00%(p=74/37), I:IoU=99.78%/G=100.00%(p=46/25), X:IoU=99.63%/G=100.00%(p=120/62) |
| `Blur_Odd777x533_Sigma6_Opaque` | filters | 777x533 Opaque | **PASS** | 46.18 dB | 0.9978 | 0.444 | PSNR=46.18 dB SSIM=0.9978 dE=0.444(p99=1.28) MAE=1.01 Max=5 <=3:99.72% |
| `Blur_512x512_Sigma4_Opaque` | filters | 512x512 Opaque | **PASS** | 45.57 dB | 0.9977 | 0.458 | IntoExact=True \| PSNR=45.57 dB SSIM=0.9977 dE=0.458(p99=1.21) MAE=1.06 Max=5 <=3:99.71% |
| `Blur_Odd513x389_Aniso8x2_Alpha` | filters | 513x389 Alpha | **PASS** | 45.01 dB | 0.9974 | 0.455 | Premul PSNR=45.01 dB SSIM=0.9974 dE=0.455(p99=1.30) MAE=1.15 Max=6 <=3:96.53% |
| `DropShadow_512x512_Translucent` | filters | 512x512 Alpha | **PASS** | 60.51 dB | 0.9999 | 0.018 | IntoExact=True \| Premul PSNR=60.51 dB SSIM=0.9999 dE=0.018(p99=0.39) MAE=0.02 Max=5 <=3:99.94% |
| `Resize_Downscale_1080p_To_360p` | filters | 640x360 Bilinear | **PASS** | ∞ dB | 1.0000 | 0.000 | PSNR=INF dB SSIM=1.0000 dE=0.000(p99=0.00) MAE=0.00 Max=0 <=3:100.00% |
| `Resize_OddUpscale_333_To_997_Mitchell` | filters | 997x773 Mitchell | **PASS** | 79.39 dB | 1.0000 | 0.000 | PSNR=79.39 dB SSIM=1.0000 dE=0.000(p99=0.00) MAE=0.00 Max=1 <=3:100.00% |
| `Codec_Lossless_Png_Vp8l_OddAlpha` | codecs | 643x477 Alpha | **PASS** | - | 1.0000 | 0.000 | Sk->Mo PNG:0B VP8L:0B \| Mo->Sk PNG:0B VP8L:0B |
| `Codec_WebP_Lossy_OddQ55_FhdQ80` | codecs | 643x477 + 1080p | **PASS** | 71.34 dB | 1.0000 | 0.004 | OddQ55 PSNR=71.34 dB SSIM=1.0000 dE=0.004 \| FhdQ80 PSNR=72.02 dB SSIM=1.0000 dE=0.003 |
| `Codec_Jpeg_FHD1080p_Q80` | codecs | 1920x1080 SW+WIC | **PASS** | 61.82 dB | 0.9998 | 0.022 | Sk->SW PSNR=61.82 dB SSIM=0.9997 dE=0.022 \| Sk->WIC=INF dB \| MoEnc->Sk=44.26 dB |
| `Codec_Gif_Odd417x313` | codecs | 417x313 SW | **PASS** | ∞ dB | 1.0000 | 0.000 | diffBytes=0 PSNR=INF dB Max=0 |
| `Typography_MultiScript_MeasureRender` | typography | 4 Fonts + 640x220 | **PASS** | 18.47 dB | 0.9388 | 2.009 | Consolas:466.4/466.2(0.0%), Arial:368.0/368.0(0.0%), Segoe:442.0/441.2(0.2%), Microsoft:535.6/535.6(0.0%) \| Render PSNR=18.47 dB SSIM=0.9388 dE=2.01 |
| `Document_Pdf_ExternalRender_Ghostscript` | documents | 1920x1080 Ghostscript | **PASS** | 66.91 dB | 1.0000 | 0.000 | PDF=4540/14066B \| PSNR=66.91 dB SSIM=1.0000 dE=0.000(p99=0.00) MAE=0.00 Max=18 <=3:99.98% |
| `Document_Svg_ExternalRender_Edge` | documents | 1920x1080 Edge | **PASS** | 55.79 dB | 0.9999 | 0.003 | SVG=3281/163835B(elems=34/33) \| PSNR=55.79 dB SSIM=0.9999 dE=0.003(p99=0.00) MAE=0.01 Max=68 <=3:99.92% |
| `Document_Xps_OpcFixedPageStructure` | documents | OpenXPS ECMA-388 2p | **PASS** | - | - | - | XPS=3070B \| OPC parts=7 pages=2 canvases=3 paths=3 Bezier=True Grad=True CoreXml=True |
| `Animation_Lottie_Expressions3DAndDeterminism` | animation | 256x256 3D+JS Expr | **PASS** | - | 1.0000 | 0.000 | Determinism diff=0B SSIM=1.0000 \| ExprShift=19->79px \| 3D Z-Sort=True \| LitPx=9699 MotionDiff=30976B |

## 7. 公開標準一致性測試（8/8 套件 · 135/135 組向量 PASS）

| 測試套件 | 標準規格 | 官方參考實作 | 向量通過率 | 狀態 | 實測指標明細 |
| :--- | :--- | :--- | :---: | :---: | :--- |
| `Conformance_Jpeg_OfficialSuite` | ITU-T T.81 / ISO/IEC 10918-1 (JPEG) | libjpeg-turbo 2.1.5 (djpeg) | **10/10** | **PASS** | 10/10 PASS \| minPSNR=60.42dB(ijg_422_q85) minSSIM=0.9998 maxAvgΔE=0.041 |
| `Conformance_WebP_OfficialSuite` | RFC 6386 (VP8) & RFC 9649 (WebP / VP8L / VP8X+ALPH) | Google libwebp 1.3.2 (dwebp) | **43/43** | **PASS** | 43/43 PASS \| VP8L:24/24 exact \| lossyMinPSNR=52.90dB minSSIM=1.0000 maxAvgΔE=0.357 |
| `Conformance_Png_StandardSuite` | ISO/IEC 15948 / W3C PNG & APNG | SkiaSharp (libpng) & 16-bit/APNG Spec | **15/15** | **PASS** | 15/15 PASS \| 1/2/4/8-bit+Adam7+tRNS:12/12 exact vs libpng \| 16-bit Pixmap:exact \| APNG 3f:exact |
| `Conformance_Avif_AomSuite` | AOMedia AV1 & AVIF (ISO/IEC 23000-22) | dav1d 1.4.1 / avifdec 1.0.4 | **21/21** | **PASS** | 21/21 PASS \| bitExact:3 \| minPSNR=52.61dB(aom_12bit_420) minSSIM=0.99936 maxAvgΔE=0.220 |
| `Conformance_Av1_InterVideoSuite` | AOMedia AV1 Inter-Frame Video & AVIS | dav1d 1.4.1 / avifdec 1.0.4 | **9/9** | **PASS** | 9/9 clips (72 frames) PASS \| bitExactFrames:48/72 \| minPSNR=56.24dB |
| `Conformance_Hevc_HeifSuite` | ITU-T H.265 (HEVC) & HEIF (ISO/IEC 23008-12) | libheif / libde265 & FFmpeg | **11/11** | **PASS** | 11/11 PASS (5 HEIC + 6 I/P/B MP4 frames) \| bitExact:4 \| minPSNR=45.70dB minSSIM=0.9986 maxAvgΔE=0.444 |
| `Conformance_Jxl_Iso18181Suite` | ISO/IEC 18181-1 (JPEG XL Modular & VarDCT) | libjxl 0.7.0 (cjxl / djxl) | **19/19** | **PASS** | 19/19 PASS \| bitExact:15/19 \| VarDCT minPSNR=91.35dB \| ModLossy=48.21dB minSSIM=0.99903 maxAvgΔE=0.234 |
| `Conformance_Dng_TiffEpSuite` | Adobe DNG 1.4 / ISO 12234-2 (TIFF-EP) | DNG 1.4 Spec & ITU-T T.81 SOF3 | **7/7** | **PASS** | 7/7 PASS \| BayerCFA PSNR=30.14dB SSIM=0.9359 \| LinearRaw PSNR=INF \| DeflateBE+Orient6+16bitPixmap+SOF3+Subset OK |

## 8. 本地一鍵重現與更新報表指令

```powershell
# Build benchmark runner (Release)
dotnet build .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --nologo

# Functional correctness verification (including SkiaSharp OpenGL GPU fidelity check) & --fidelity gates
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --verify
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --fidelity

# Run BenchmarkDotNet speed suites & throughput stress tests
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --filter *
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --png-2k-50
dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --batch-224-10k

# Regenerate docs/benchmarks-data.js, 3-panel SVG charts, BENCHMARKS.md & BENCHMARKS.zh-TW.md
powershell -ExecutionPolicy Bypass -File .\docs\generate-benchmarks-data.ps1
```

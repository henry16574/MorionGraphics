# RealCodecs fixtures

以 Linux (WSL2 Ubuntu 24.04) 官方工具產生的真實編碼檔，與其官方解碼器輸出（*.ref.png）。
來源 source.png 為 64x48 漸層加圓形與矩形。

| 檔案 | 產生指令 |
|---|---|
| real_420.avif | avifenc -s 6 -q 60 source.png（早期文件誤標為 `-y 420`；以 AV1 序列標頭實際解析為 profile 1 / **4:4:4**、matrix_coefficients=6，**並非 4:2:0**） |
| real_q60_420.avif | avifenc -s 6 -q 60 -y 420 source.png（AV1 序列標頭解析為 4:2:0） |
| real_lossless_444.avif | avifenc -s 6 --lossless source.png（4:4:4、identity matrix） |
| real_q70.heic / real_lossless_444.heic | heif-enc -q 70 / heif-enc -L -p chroma=444（需 libheif-plugin-x265） |
| real_lossless.jxl / real_lossy.jxl | cjxl source.png out.jxl -d 0 -e 3 / -d 1.0 |
| real_lossy_segments.webp / real_lossless.webp | cwebp -q 70 -segments 4 / cwebp -lossless |
| real_lossy_deblock_normal.webp / real_lossy_deblock_simple.webp | cwebp -q 40 -f 60 -sharpness 3 -segments 4（normal 濾波）/ cwebp -nostrong（simple 濾波） |
| *.ref.png | avifdec / heif-convert / djxl / dwebp |
| real_lossy_deblock_*.nofilter.png | dwebp -nofilter（關閉迴圈內去區塊濾波之參考輸出） |

## `Av1/` 擴充一致性測試集（18 組 AVIF + `*.ref.png`）

由 WSL2 Ubuntu 24.04 `avifenc 1.0.4`（`aom 3.8.2`、`rav1e 0.7.1`、`svt 1.7.0`）產生，參考圖由 `avifdec -c dav1d`（`dav1d 1.4.1`）輸出：

| 檔案 | 涵蓋特性 |
|---|---|
| `aom_q95_420.avif` / `aom_q75_420.avif` / `aom_q50_420.avif` / `aom_q20_420.avif` | 8-bit 4:2:0 多品質階梯（Deblock / CDEF / Intra 預測） |
| `rav1e_q60_420.avif` | rav1e 編碼器、Switchable Loop Restoration（Wiener / SGR）、非對稱 LF |
| `svt_q60_420.avif` | SVT-AV1 編碼器、Limited Range、容器 `colr nclx` 色彩描述回退 |
| `aom_422.avif` | Profile 2 8-bit 4:2:2（含置中雙線性色度上取樣） |
| `aom_mono_400.avif` | Monochrome 4:0:0 單色 |
| `aom_10bit_420.avif` / `aom_10bit_444.avif` / `aom_12bit_420.avif` | 10-bit / 12-bit 高位元深度（Profile 0/1/2） |
| `aom_alpha.avif` | `auxl` Alpha 輔助圖層 |
| `aom_grid_2x2.avif` | ISOBMFF `grid`/`dimg` 2×2 拼貼（YUV 空間無縫接合） |
| `aom_rot90_mirror.avif` | `irot=1`（90°）+ `imir=0`（垂直翻轉）；註：`avifdec 1.0.4` 不將 `irot`/`imir` 套用至 PNG 輸出 |
| `aom_multitile_sb128.avif` | 128×128 Superblock + 2×2 Multi-Tile（驗證序列／平行位元一致） |
| `aom_screen_palette_intrabc.avif` | 螢幕內容工具（Palette Mode） |
| `aom_filmgrain.avif` | Film Grain 參數合成（驗證不覆寫重建參考幀） |
| `aom_lossless_odd_33x17.avif` | 奇數尺寸 33×17 無損 Identity RGB 4×4 WHT |

註：`avifenc 1.0.4` 無法產生 `aom_superres.avif`，Superres 端對端驗證改由 Morion 編碼器內部 `superresDenom=12` 輸出並與 WSL2 `avifdec -c dav1d` / `aom` 交叉比對。

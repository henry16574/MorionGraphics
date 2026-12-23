# Official Public Codec Conformance Fixtures

These fixtures are downloaded verbatim from official upstream repositories (and standard feature variants generated from `testorig.ppm` via official tools), together with ground-truth lossless `*.ref.png` reference decodes.

## JPEG (`Jpeg/`, 10 vectors)
- **Upstream Source:** `https://github.com/libjpeg-turbo/libjpeg-turbo/tree/main/testimages`
- **Reference Decoder / Encoder:** WSL2 Ubuntu 24.04 `libjpeg-turbo 2.1.5` (`cjpeg` / `djpeg`)
- **Vectors:**
  - `testorig.jpg` — canonical IJG odd 227×149 baseline 4:2:0
  - `testimgint.jpg` — canonical IJG progressive scan
  - `ijg_420_q80.jpg` (`cjpeg -quality 80 -sample 2x2`)
  - `ijg_422_q85.jpg` (`cjpeg -quality 85 -sample 2x1`)
  - `ijg_444_q90.jpg` (`cjpeg -quality 90 -sample 1x1`)
  - `ijg_gray_q85.jpg` (`cjpeg -grayscale -quality 85`)
  - `ijg_prog_420_q80.jpg` (`cjpeg -progressive -quality 80 -sample 2x2`)
  - `ijg_prog_444_q85.jpg` (`cjpeg -progressive -quality 85 -sample 1x1`)
  - `ijg_restart_420_q80.jpg` (`cjpeg -restart 2 -quality 80`)
  - `ijg_odd_q50_opt.jpg` (`cjpeg -quality 50 -optimize`)

## WebP (`WebP/`, 24 vectors)
- **Upstream Source:** `https://github.com/webmproject/libwebp-test-data`
- **Reference Decoder:** WSL2 Ubuntu 24.04 `libwebp 1.3.2` (`dwebp`)
- **VP8 Lossy (RFC 6386):** `vp80-00-comprehensive-001/002/007/016`, `vp80-01-intra-1400`, `vp80-03-segmentation-1401`, `vp80-04-partitions-1404`, `vp80-05-sharpness-1428`, `test-nostrong`
- **VP8L Lossless (RFC 9649):** `lossless1`, `lossless4`, `dual_transform`, `alpha_color_cache`, `color_cache_bits_11`, `one_color_no_palette`
- **VP8X + ALPH & Tiny Odd Dimensions:** `lossy_alpha1`, `alpha_filter_1/2/3`, `alpha_no_compression`, `small_1x1`, `small_13x1`, `small_1x13`, `small_31x13`

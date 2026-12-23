param(
    [string]$DataJsPath = "",
    [string]$AssetsDir = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($DataJsPath)) {
    $DataJsPath = Join-Path $PSScriptRoot "benchmarks-data.js"
}
if ([string]::IsNullOrWhiteSpace($AssetsDir)) {
    $AssetsDir = Join-Path $PSScriptRoot "assets"
}

if (-not (Test-Path $DataJsPath)) {
    throw "Benchmark data JS not found: $DataJsPath"
}
if (-not (Test-Path $AssetsDir)) {
    New-Item -ItemType Directory -Path $AssetsDir -Force | Out-Null
}

Add-Type -AssemblyName System.Web.Extensions
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$raw = [System.IO.File]::ReadAllText($DataJsPath, [System.Text.Encoding]::UTF8)
$idx = $raw.IndexOf('{')
$end = $raw.LastIndexOf('}')
if ($idx -lt 0 -or $end -le $idx) {
    throw "Invalid JSON payload inside $DataJsPath"
}

$ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$ser.MaxJsonLength = 64MB
$data = $ser.DeserializeObject($raw.Substring($idx, $end - $idx + 1))
$compared = @($data['speed']['scenarios'] | Where-Object { $_['hasBaseline'] -eq $true })
$totalCompared = $compared.Count
$swFasterCount = @($compared | Where-Object { [double]$_['bestMorionSwSpeedup'] -ge 1.0 }).Count

function Get-DomainId {
    param([hashtable]$Scenario)
    $g = [string]$Scenario['group']
    $n = [string]$Scenario['scenario']
    if ($n -like 'Resize_*') { return 'resizing' }
    if ($n -eq 'Sksl_Shader_256x256') { return 'sksl' }
    if ($g -eq 'canvas' -or $n -like 'Canvas_*') { return 'canvas' }
    if ($g -eq 'vectors' -or $n -like 'PathOps_*') { return 'vectors' }
    if ($g -eq 'filters' -or $n -like 'Blur_*') { return 'filters' }
    if ($g -eq 'codecs-classic' -or $n -like 'Codec_*' -or $n -like 'PixelConvert_*') { return 'codecs' }
    if ($g -eq 'typography' -or $n -like 'Typography_*') { return 'typography' }
    if ($g -eq 'documents' -or $n -like 'Document_*') { return 'documents' }
    return 'other'
}

function Get-GeoMean {
    param([double[]]$Values)
    $sumLog = 0.0
    foreach ($v in $Values) {
        $sumLog += [Math]::Log([Math]::Max(0.001, $v))
    }
    return [Math]::Exp($sumLog / $Values.Length)
}

function Format-SpeedupLabel {
    param([double]$Value)
    if ($Value -lt 1.0) {
        return [string]::Format($inv, "{0:0.00}×", $Value)
    }
    return [string]::Format($inv, "{0:0.0}×", $Value)
}

function Format-RatioShort {
    param([double]$Value)
    return [string]::Format($inv, "{0:0.00}×", $Value)
}

function Format-RangeShort {
    param([double]$MinVal, [double]$MaxVal)
    $minStr = if ($MinVal -lt 1.0) { [string]::Format($inv, "{0:0.00}", $MinVal) } elseif ($MinVal -lt 10.0) { [string]::Format($inv, "{0:0.0}", $MinVal) } else { [string]::Format($inv, "{0:0}", $MinVal) }
    $maxStr = if ($MaxVal -lt 10.0) { [string]::Format($inv, "{0:0.0}", $MaxVal) } else { [string]::Format($inv, "{0:0}", $MaxVal) }
    if ($minStr -eq $maxStr) {
        return "${minStr}×"
    }
    return "${minStr}–${maxStr}×"
}

function Format-UsCompact {
    param([double]$Us)
    if ($Us -ge 1000.0) {
        return [string]::Format($inv, "{0:0.00} ms", $Us / 1000.0)
    }
    if ($Us -ge 100.0) {
        return [string]::Format($inv, "{0:0} μs", $Us)
    }
    return [string]::Format($inv, "{0:0.0} μs", $Us)
}

function Escape-Xml {
    param([string]$Text)
    return $Text.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('"', '&quot;')
}

function Get-RowMatch {
    param([hashtable]$Scenario, [string]$EngineId, [string]$Pattern = "")
    $rows = @($Scenario['rows'] | Where-Object { $_['engine'] -eq $EngineId })
    if (-not [string]::IsNullOrWhiteSpace($Pattern)) {
        $rows = @($rows | Where-Object { $_['method'] -match $Pattern })
    }
    if ($rows.Count -eq 0) { return $null }
    return ($rows | Sort-Object { [double]$_['meanUs'] } | Select-Object -First 1)
}

# --- Panel 1 Data: Pure C# SW across ALL 80 compared scenarios (zero HW dilution) ---
$domainDefs = @(
    @{ id = 'sksl';       en1 = 'SkSL';       en2 = 'Shaders';    zh1 = 'SkSL';         zh2 = '著色器' }
    @{ id = 'resizing';   en1 = 'Image';      en2 = 'Resizing';   zh1 = '影像縮放';     zh2 = 'Resizing' }
    @{ id = 'documents';  en1 = 'Documents';  en2 = 'PDF / SVG';  zh1 = '向量文件';     zh2 = 'PDF / SVG' }
    @{ id = 'vectors';    en1 = 'Vectors &';  en2 = 'PathOps';    zh1 = '向量路徑';     zh2 = 'PathOps' }
    @{ id = 'typography'; en1 = 'Typography'; en2 = 'OpenType';   zh1 = '文字排版';     zh2 = 'OpenType' }
    @{ id = 'canvas';     en1 = 'Canvas 2D';  en2 = 'Rendering';  zh1 = 'Canvas 2D';    zh2 = '畫布繪製' }
    @{ id = 'codecs';     en1 = 'Codecs &';   en2 = 'Pixels';     zh1 = '影像編解碼';   zh2 = '與像素轉換' }
    @{ id = 'filters';    en1 = 'Filters &';  en2 = 'Blur';       zh1 = '濾鏡模糊';     zh2 = '與陰影' }
)

$swCategories = New-Object System.Collections.Generic.List[hashtable]
foreach ($def in $domainDefs) {
    $items = @($compared | Where-Object { (Get-DomainId $_) -eq $def.id })
    if ($items.Count -eq 0) { continue }
    $swVals = [double[]]@($items | ForEach-Object { [double]$_['bestMorionSwSpeedup'] })
    $geoSw = Get-GeoMean $swVals
    $minSw = ($swVals | Measure-Object -Minimum).Minimum
    $maxSw = ($swVals | Measure-Object -Maximum).Maximum
    $swCategories.Add(@{
        id        = $def.id
        en1       = $def.en1
        en2       = $def.en2
        zh1       = $def.zh1
        zh2       = $def.zh2
        count     = $items.Count
        geoSw     = $geoSw
        rangeStr  = Format-RangeShort -MinVal $minSw -MaxVal $maxSw
        isOverall = $false
    })
}

$sortedSw = @($swCategories | Sort-Object -Property { [double]$_['geoSw'] } -Descending)
$swCategories = New-Object System.Collections.Generic.List[hashtable]
foreach ($c in $sortedSw) { $swCategories.Add($c) }

$allSwVals = [double[]]@($compared | ForEach-Object { [double]$_['bestMorionSwSpeedup'] })
$overallSw = Get-GeoMean $allSwVals
$swCategories.Add(@{
    id        = 'overall'
    en1       = 'Overall SW'
    en2       = "($totalCompared tests)"
    zh1       = '純軟總平均'
    zh2       = "($totalCompared 場景)"
    count     = $totalCompared
    geoSw     = $overallSw
    rangeStr  = "$swFasterCount/$totalCompared"
    isOverall = $true
})

# --- Shared GPU Scenario Display Labels ---
$gpuLabelMap = @{
    'SpriteBlit_100Images'          = @{ en = 'SpriteBlit 100 Images';      zh = 'SpriteBlit 100 張' }
    'Canvas_HD1280x720_MixedScene'  = @{ en = 'HD 720p Mixed Scene';        zh = 'HD 720p 複合場景' }
    'FillRect_500'                  = @{ en = 'FillRect 500 Rects';         zh = 'FillRect 500 矩形' }
    'TransformStack_64RotatedCards' = @{ en = 'TransformStack 64 Cards';    zh = '旋轉卡片 64 張' }
    'UiDashboard_800x600'           = @{ en = 'UI Dashboard 800×600';       zh = 'UI 儀表板 800×600' }
    'VectorPath_24Paths'            = @{ en = 'VectorPath 24 Paths';        zh = '向量路徑 24 組' }
    'SaveLayer_ClipRoundRect'       = @{ en = 'SaveLayer ClipRoundRect';    zh = 'SaveLayer 圓角裁切' }
    'RadialGradient_32Circles'      = @{ en = 'RadialGradient 32 Circles';  zh = '放射漸層 32 圓' }
    'Sksl_Shader_256x256'           = @{ en = 'SkSL Shader 256² (HLSL)';    zh = 'SkSL 著色器 256² (HLSL)' }
    'GaussianBlur_512x512_Sigma4'   = @{ en = 'GaussianBlur 512² (σ=4)';    zh = '高斯模糊 512² (σ=4)' }
    'ColorMatrix_512x512'           = @{ en = 'ColorMatrix 512² (Sepia)';   zh = '色彩矩陣 512² (Sepia)' }
}

# --- Panel 2 Data: GPU Async Submit (8 D2D1 2D scenes — Morion D2D1 Submit vs SkiaSharp GL Submit vs Morion SW) ---
$submitRows = New-Object System.Collections.Generic.List[hashtable]
foreach ($sc in $compared) {
    $moSub = Get-RowMatch $sc 'morion-hw' 'Submit'
    $skSub = Get-RowMatch $sc 'skia-gpu'  'Submit'
    $swRow = Get-RowMatch $sc 'morion-sw' ''
    if ($null -eq $moSub -or $null -eq $skSub -or $null -eq $swRow) { continue }
    $name = [string]$sc['scenario']
    $lbl = if ($gpuLabelMap.ContainsKey($name)) { $gpuLabelMap[$name] } else { @{ en = $name; zh = $name } }
    $moSp = [double]$moSub['speedup']
    $skSp = [double]$skSub['speedup']
    $swSp = [double]$swRow['speedup']
    $moVsSk = [double]$skSub['meanUs'] / [Math]::Max(0.001, [double]$moSub['meanUs'])
    $submitRows.Add(@{
        scenario    = $name
        en          = $lbl.en
        zh          = $lbl.zh
        moSpeedup   = $moSp
        skSpeedup   = $skSp
        swSpeedup   = $swSp
        moVsSkGpu   = $moVsSk
        isSummary   = $false
    })
}
$sortedSub = @($submitRows | Sort-Object -Property { [double]$_['moVsSkGpu'] } -Descending)
$submitRows = New-Object System.Collections.Generic.List[hashtable]
foreach ($r in $sortedSub) { $submitRows.Add($r) }

$subCount = $submitRows.Count
$subWinCount = @($submitRows | Where-Object { [double]$_['moVsSkGpu'] -ge 1.0 }).Count
$subGeoMo = Get-GeoMean ([double[]]@($submitRows | ForEach-Object { [double]$_['moSpeedup'] }))
$subGeoSk = Get-GeoMean ([double[]]@($submitRows | ForEach-Object { [double]$_['skSpeedup'] }))
$subGeoSw = Get-GeoMean ([double[]]@($submitRows | ForEach-Object { [double]$_['swSpeedup'] }))
$subGeoRatio = Get-GeoMean ([double[]]@($submitRows | ForEach-Object { [double]$_['moVsSkGpu'] }))
$submitRows.Add(@{
    scenario  = 'Submit_GeoMean'
    en        = "2D Submit GeoMean ($subCount scenes)"
    zh        = "2D Submit 幾何平均 ($subCount 場景)"
    moSpeedup = $subGeoMo
    skSpeedup = $subGeoSk
    swSpeedup = $subGeoSw
    moVsSkGpu = $subGeoRatio
    isSummary = $true
})

# --- Panel 3 Data: GPU + CPU Readback End-to-End (ALL 11 GPU scenes — Morion GPU vs SkiaSharp GPU) ---
$readbackRows = New-Object System.Collections.Generic.List[hashtable]
foreach ($sc in $compared) {
    $skRb = Get-RowMatch $sc 'skia-gpu' 'Readback'
    if ($null -eq $skRb) { continue }
    # Morion Readback row: explicit *Readback*, or single-shot HLSL / D2D1 filter (which always reads back to CPU)
    $moRb = Get-RowMatch $sc 'morion-hw' 'Readback'
    if ($null -eq $moRb) {
        $moRb = Get-RowMatch $sc 'morion-hw' 'HwHlsl|GaussianBlur_Morion_HwD2D1|ColorMatrix_Morion_HwD2D1'
    }
    if ($null -eq $moRb) { continue }

    $name = [string]$sc['scenario']
    $lbl = if ($gpuLabelMap.ContainsKey($name)) { $gpuLabelMap[$name] } else { @{ en = $name; zh = $name } }
    $moUs = [double]$moRb['meanUs']
    $skUs = [double]$skRb['meanUs']
    $ratio = $skUs / [Math]::Max(0.001, $moUs)
    $readbackRows.Add(@{
        scenario  = $name
        en        = $lbl.en
        zh        = $lbl.zh
        moUs      = $moUs
        skUs      = $skUs
        moVsSkGpu = $ratio
        isSummary = $false
    })
}
$sortedRb = @($readbackRows | Sort-Object -Property { [double]$_['moVsSkGpu'] } -Descending)
$readbackRows = New-Object System.Collections.Generic.List[hashtable]
foreach ($r in $sortedRb) { $readbackRows.Add($r) }

$rbCount = $readbackRows.Count
$rbWinCount = @($readbackRows | Where-Object { [double]$_['moVsSkGpu'] -ge 1.0 }).Count
$rbGeoRatio = Get-GeoMean ([double[]]@($readbackRows | ForEach-Object { [double]$_['moVsSkGpu'] }))
$readbackRows.Add(@{
    scenario  = 'Readback_GeoMean'
    en        = "GPU+Readback GeoMean ($rbWinCount/$rbCount)"
    zh        = "GPU+回讀 幾何平均 ($rbWinCount/$rbCount 勝出)"
    moUs      = 0.0
    skUs      = 0.0
    moVsSkGpu = $rbGeoRatio
    isSummary = $true
})

function Build-SpeedupSvg {
    param([string]$Lang)

    $isZh = ($Lang -eq 'zh-TW')
    $W = 980
    $H = 1228

    # Panel 1 (Top): Pure C# SW vertical bar chart (log2 scale 0.5x..16x)
    $p1Left = 74.0
    $p1Right = 950.0
    $p1Top = 122.0
    $p1Bottom = 310.0
    $p1Height = $p1Bottom - $p1Top

    function ValToY1 {
        param([double]$v)
        $clamped = [Math]::Max(0.5, [Math]::Min(16.0, $v))
        $norm = ([Math]::Log($clamped, 2.0) - (-1.0)) / 5.0
        return $p1Bottom - ($norm * $p1Height)
    }

    # Panel 2 (Middle): GPU Async Submit (8 2D scenes + GeoMean) — 3 bars per row (0x..150x linear)
    $p2HeaderY = 398.0
    $p2BarLeft = 224.0
    $p2BarRight = 784.0
    $p2BarW = $p2BarRight - $p2BarLeft
    $p2MaxVal = 150.0
    $p2RowsStartY = 464.0
    $p2RowPitch = 30.0

    function ValToX2 {
        param([double]$v)
        $clamped = [Math]::Max(0.0, [Math]::Min($p2MaxVal, $v))
        return $p2BarLeft + (($clamped / $p2MaxVal) * $p2BarW)
    }

    # Panel 3 (Bottom): GPU + CPU Readback End-to-End (11 GPU scenes + GeoMean) — direct Morion GPU vs SkiaSharp GPU ratio (0x..4.0x linear)
    $p3HeaderY = 780.0
    $p3BarLeft = 224.0
    $p3BarRight = 720.0
    $p3BarW = $p3BarRight - $p3BarLeft
    $p3MaxVal = 4.0
    $p3RowsStartY = 844.0
    $p3RowPitch = 27.0

    function ValToX3 {
        param([double]$v)
        $clamped = [Math]::Max(0.0, [Math]::Min($p3MaxVal, $v))
        return $p3BarLeft + (($clamped / $p3MaxVal) * $p3BarW)
    }

    $gpuSubTagZh = if ($subWinCount -eq $subCount) { "Submit $subWinCount/$subCount 全勝" } else { "Submit $subWinCount/$subCount 勝出" }
    $gpuRbTagZh  = if ($rbWinCount -eq $rbCount) { "回讀 $rbWinCount/$rbCount 全勝" } else { "回讀 $rbWinCount/$rbCount 勝出" }
    $subRatioStr = Format-RatioShort $subGeoRatio
    $rbRatioStr  = Format-RatioShort $rbGeoRatio

    $title = if ($isZh) {
        "Morion Graphics 效能基準 — 純 C# 軟體與 GPU 硬體對比 SkiaSharp (CPU & OpenGL GPU)"
    } else {
        "Morion Graphics Benchmarks — Pure C# Software & GPU Hardware vs SkiaSharp (CPU & OpenGL GPU)"
    }
    $subtitle = if ($isZh) {
        "Ryzen 7 9800X3D · NVIDIA RTX 4090 · .NET 10 · BenchmarkDotNet（純軟 $swFasterCount/$totalCompared 全勝 · 同張 GPU $gpuSubTagZh · $gpuRbTagZh）"
    } else {
        "Ryzen 7 9800X3D · NVIDIA RTX 4090 · .NET 10 · BenchmarkDotNet (Pure C# SW $swFasterCount/$totalCompared · GPU Submit $subWinCount/$subCount & Readback $rbWinCount/$rbCount faster)"
    }

    $p1Title = if ($isZh) {
        "1. 純 C# 軟體 vs SkiaSharp CPU（全部 $totalCompared 個對比場景 · 各大項目幾何平均 · log₂ 刻度）"
    } else {
        "1. Pure C# Software vs SkiaSharp CPU (All $totalCompared Compared Scenarios · Category GeoMean · log₂ scale)"
    }
    $p2Title = if ($isZh) {
        "2. GPU 非同步提交 (Async Submit)：Morion D3D11/D2D1 vs SkiaSharp OpenGL（相同 $subCount 個 2D 場景 · 線性刻度 · 對比 CPU = 1×）"
    } else {
        "2. GPU Async Submit: Morion D3D11/D2D1 vs SkiaSharp OpenGL (Same $subCount 2D Scenes · Linear Scale · vs CPU = 1×)"
    }
    $p3Title = if ($isZh) {
        "3. GPU 渲染＋CPU 回讀（端到端）：Morion (D3D11/D2D1/HLSL) 對比 SkiaSharp (OpenGL)（全部 $rbCount 場景 · 1.0× = Skia GPU）"
    } else {
        "3. GPU + CPU Readback (End-to-End): Morion (D3D11/D2D1/HLSL) vs SkiaSharp (OpenGL) (All $rbCount Scenes · 1.0× = Skia GPU)"
    }

    $legSw = if ($isZh) { "Morion 純軟體 (Pure C#)" } else { "Morion SW (Pure C#)" }
    $legMoGpu = if ($isZh) { "Morion GPU (D3D11/D2D1)" } else { "Morion GPU (D3D11/D2D1)" }
    $legSkGpu = if ($isZh) { "SkiaSharp GPU (OpenGL 4.6)" } else { "SkiaSharp GPU (OpenGL 4.6)" }
    $legBase = if ($isZh) { "SkiaSharp CPU (1.0× 基準)" } else { "SkiaSharp CPU (1.0× Base)" }
    $legSkGpuBase = if ($isZh) { "SkiaSharp GPU (OpenGL+Readback = 1.0×)" } else { "SkiaSharp GPU (OpenGL+Readback = 1.0×)" }
    $legMoFaster = if ($isZh) { "Morion GPU 較快 (≥ 1.0×)" } else { "Morion GPU faster (≥ 1.0×)" }
    $legSkFaster = if ($isZh) { "SkiaSharp GPU 較快 (< 1.0×)" } else { "SkiaSharp GPU faster (< 1.0×)" }

    $colP2Hdr = if ($isZh) { "Morion / Skia GPU" } else { "Morion / Skia GPU" }
    $colP3Hdr = if ($isZh) { "Morion vs Skia GPU 耗時" } else { "Morion vs Skia GPU Time" }

    $footer1 = if ($isZh) {
        "註：Panel 2 比較非同步 GPU 提交（Morion D3D11 Instanced SDF＋Path Atlas $gpuSubTagZh，幾何平均 $subRatioStr）；Panel 3 比較 CPU 回讀端到端（Morion $gpuRbTagZh，幾何平均 $rbRatioStr）。"
    } else {
        "Note: Panel 2 compares async GPU Submit (Morion D3D11 Instanced SDF + Path Atlas faster on $subWinCount/$subCount, $subRatioStr GeoMean); Panel 3 compares GPU+Readback ($rbWinCount/$rbCount faster, $rbRatioStr GeoMean)."
    }
    $footer2 = if ($isZh) {
        "完整 18 套件 / 96 場景（含 SkSL / 濾鏡 VRAM-only Submit 數據與 WIC OS 編解碼明細）請見 BENCHMARKS.zh-TW.md 與 docs/benchmarks.html。"
    } else {
        "Full 18-suite / 96-scenario tables (including VRAM-only SkiaSharp GPU filter/SkSL submit numbers & WIC OS codecs) are in BENCHMARKS.md & docs/benchmarks.html."
    }

    $fontStack = if ($isZh) {
        "'Segoe UI', 'Microsoft JhengHei UI', 'PingFang TC', 'Noto Sans TC', system-ui, -apple-system, sans-serif"
    } else {
        "'Segoe UI', -apple-system, BlinkMacSystemFont, 'Inter', 'Helvetica Neue', Arial, sans-serif"
    }

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 $W $H"" width=""$W"" height=""$H"" role=""img"" aria-label=""$(Escape-Xml $title)"">")
    [void]$sb.AppendLine("  <defs>")
    [void]$sb.AppendLine("    <linearGradient id=""bgGrad"" x1=""0"" y1=""0"" x2=""1"" y2=""1"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#090F1C"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#0F172A"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""swGradV"" x1=""0"" y1=""0"" x2=""0"" y2=""1"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#22D3EE"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#0284C7"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""swGradH"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#0284C7"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#22D3EE"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""hwGradH"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#7C3AED"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#C084FC"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""skGpuGradH"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#EA580C"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#FBBF24"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""rbWinGradH"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#059669"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#34D399"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""rbLoseGradH"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#B45309"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#F59E0B"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""overallBg"" x1=""0"" y1=""0"" x2=""0"" y2=""1"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#22D3EE"" stop-opacity=""0.12"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#0284C7"" stop-opacity=""0.06"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""gpuSummaryBg"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#7C3AED"" stop-opacity=""0.14"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#22D3EE"" stop-opacity=""0.08"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""rbSummaryBg"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#059669"" stop-opacity=""0.16"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#34D399"" stop-opacity=""0.08"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("  </defs>")
    [void]$sb.AppendLine("  <style>")
    [void]$sb.AppendLine("    text { font-family: $fontStack; }")
    [void]$sb.AppendLine("    .title { font-size: 17.5px; font-weight: 700; fill: #F8FAFC; letter-spacing: -0.2px; }")
    [void]$sb.AppendLine("    .subtitle { font-size: 11.5px; fill: #94A3B8; }")
    [void]$sb.AppendLine("    .sec-title { font-size: 12.5px; font-weight: 700; fill: #E2E8F0; }")
    [void]$sb.AppendLine("    .legend { font-size: 11px; font-weight: 600; fill: #CBD5E1; }")
    [void]$sb.AppendLine("    .axis-lbl { font-size: 10.5px; fill: #64748B; font-weight: 600; }")
    [void]$sb.AppendLine("    .cat-main { font-size: 11.5px; font-weight: 700; fill: #E2E8F0; }")
    [void]$sb.AppendLine("    .cat-sub { font-size: 10.5px; fill: #94A3B8; }")
    [void]$sb.AppendLine("    .cat-range { font-size: 10px; fill: #64748B; }")
    [void]$sb.AppendLine("    .val-sw { font-size: 11.5px; font-weight: 700; fill: #67E8F9; }")
    [void]$sb.AppendLine("    .val-sw-xs { font-size: 9.5px; font-weight: 700; fill: #67E8F9; }")
    [void]$sb.AppendLine("    .val-hw-xs { font-size: 9.5px; font-weight: 700; fill: #D8B4FE; }")
    [void]$sb.AppendLine("    .val-skg-xs { font-size: 9.5px; font-weight: 700; fill: #FCD34D; }")
    [void]$sb.AppendLine("    .val-win { font-size: 11px; font-weight: 700; fill: #6EE7B7; }")
    [void]$sb.AppendLine("    .val-lose { font-size: 11px; font-weight: 700; fill: #FCD34D; }")
    [void]$sb.AppendLine("    .row-lbl { font-size: 11px; font-weight: 600; fill: #E2E8F0; }")
    [void]$sb.AppendLine("    .row-lbl-sum { font-size: 11px; font-weight: 700; fill: #F8FAFC; }")
    [void]$sb.AppendLine("    .pill-win { font-size: 10.5px; font-weight: 700; fill: #6EE7B7; }")
    [void]$sb.AppendLine("    .pill-sk { font-size: 10.5px; font-weight: 700; fill: #FCD34D; }")
    [void]$sb.AppendLine("    .time-col { font-size: 10.5px; font-weight: 600; fill: #94A3B8; }")
    [void]$sb.AppendLine("    .time-col-sum { font-size: 10.5px; font-weight: 700; fill: #6EE7B7; }")
    [void]$sb.AppendLine("    .base-tag { font-size: 10.5px; font-weight: 700; fill: #FBBF24; }")
    [void]$sb.AppendLine("    .footer { font-size: 10px; fill: #64748B; }")
    [void]$sb.AppendLine("  </style>")

    # Outer card
    [void]$sb.AppendLine("  <rect x=""1"" y=""1"" width=""$($W - 2)"" height=""$($H - 2)"" rx=""16"" fill=""url(#bgGrad)"" stroke=""#1E293B"" stroke-width=""1.5"" />")

    # Main Header
    [void]$sb.AppendLine("  <text x=""28"" y=""34"" class=""title"">$(Escape-Xml $title)</text>")
    [void]$sb.AppendLine("  <text x=""28"" y=""54"" class=""subtitle"">$(Escape-Xml $subtitle)</text>")

    # ================= PANEL 1: PURE C# SW (ALL 80 SCENARIOS) =================
    [void]$sb.AppendLine("  <text x=""28"" y=""80"" class=""sec-title"">$(Escape-Xml $p1Title)</text>")

    $p1LegY = 100.0
    $p1LegBaseX = if ($isZh) { 214 } else { 196 }
    [void]$sb.AppendLine("  <rect x=""28"" y=""$([string]::Format($inv, '{0:0.0}', $p1LegY - 8.5))"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#swGradV)"" />")
    [void]$sb.AppendLine("  <text x=""47"" y=""$([string]::Format($inv, '{0:0.0}', $p1LegY))"" class=""legend"">$(Escape-Xml $legSw)</text>")
    [void]$sb.AppendLine("  <line x1=""$p1LegBaseX"" y1=""$([string]::Format($inv, '{0:0.0}', $p1LegY - 4.0))"" x2=""$($p1LegBaseX + 16)"" y2=""$([string]::Format($inv, '{0:0.0}', $p1LegY - 4.0))"" stroke=""#F59E0B"" stroke-width=""2"" stroke-dasharray=""4,3"" />")
    [void]$sb.AppendLine("  <text x=""$($p1LegBaseX + 22)"" y=""$([string]::Format($inv, '{0:0.0}', $p1LegY))"" class=""legend"">$(Escape-Xml $legBase)</text>")

    foreach ($t in @(0.5, 1.0, 2.0, 4.0, 8.0, 16.0)) {
        $ty = ValToY1 $t
        $tyStr = [string]::Format($inv, "{0:0.0}", $ty)
        $lbl = if ($t -lt 1.0) { "0.5×" } else { [string]::Format($inv, "{0:0}×", $t) }
        if ($t -eq 1.0) {
            [void]$sb.AppendLine("  <line x1=""$p1Left"" y1=""$tyStr"" x2=""$p1Right"" y2=""$tyStr"" stroke=""#F59E0B"" stroke-width=""1.5"" stroke-dasharray=""6,4"" opacity=""0.9"" />")
            [void]$sb.AppendLine("  <text x=""$($p1Left - 10)"" y=""$([string]::Format($inv, '{0:0.0}', $ty + 3.5))"" text-anchor=""end"" class=""base-tag"">1.0×</text>")
        } elseif ($t -eq 0.5) {
            [void]$sb.AppendLine("  <line x1=""$p1Left"" y1=""$tyStr"" x2=""$p1Right"" y2=""$tyStr"" stroke=""#334155"" stroke-width=""1.2"" />")
            [void]$sb.AppendLine("  <text x=""$($p1Left - 10)"" y=""$([string]::Format($inv, '{0:0.0}', $ty + 3.5))"" text-anchor=""end"" class=""axis-lbl"">$lbl</text>")
        } else {
            [void]$sb.AppendLine("  <line x1=""$p1Left"" y1=""$tyStr"" x2=""$p1Right"" y2=""$tyStr"" stroke=""#1E293B"" stroke-width=""1"" />")
            [void]$sb.AppendLine("  <text x=""$($p1Left - 10)"" y=""$([string]::Format($inv, '{0:0.0}', $ty + 3.5))"" text-anchor=""end"" class=""axis-lbl"">$lbl</text>")
        }
    }

    $catCount = 8
    $catSlotW = 92.5
    $dividerX = $p1Left + ($catCount * $catSlotW) + 12.0
    $overallLeft = $dividerX + 12.0
    $overallW = $p1Right - $overallLeft

    [void]$sb.AppendLine("  <line x1=""$([string]::Format($inv, '{0:0.0}', $dividerX))"" y1=""$($p1Top - 4)"" x2=""$([string]::Format($inv, '{0:0.0}', $dividerX))"" y2=""$($p1Bottom + 56)"" stroke=""#334155"" stroke-width=""1"" stroke-dasharray=""4,4"" />")
    [void]$sb.AppendLine("  <rect x=""$([string]::Format($inv, '{0:0.0}', $overallLeft))"" y=""$($p1Top - 4)"" width=""$([string]::Format($inv, '{0:0.0}', $overallW))"" height=""$([string]::Format($inv, '{0:0.0}', $p1Height + 60))"" rx=""10"" fill=""url(#overallBg)"" stroke=""#1E3A5F"" stroke-width=""1"" />")

    for ($i = 0; $i -lt $swCategories.Count; $i++) {
        $cat = $swCategories[$i]
        $cx = if ($cat.isOverall) { $overallLeft + ($overallW / 2.0) } else { $p1Left + (($i + 0.5) * $catSlotW) }
        $cxStr = [string]::Format($inv, "{0:0.0}", $cx)
        $swVal = [double]$cat.geoSw
        $swY = ValToY1 $swVal
        $swH = [Math]::Max(4.0, $p1Bottom - $swY)
        $bw = if ($cat.isOverall) { 42.0 } else { 36.0 }
        $swX = $cx - ($bw / 2.0)
        $swLbl = Format-SpeedupLabel $swVal

        [void]$sb.AppendLine("  <rect x=""$([string]::Format($inv, '{0:0.0}', $swX))"" y=""$([string]::Format($inv, '{0:0.0}', $swY))"" width=""$([string]::Format($inv, '{0:0.0}', $bw))"" height=""$([string]::Format($inv, '{0:0.0}', $swH))"" rx=""5"" fill=""url(#swGradV)"" />")
        [void]$sb.AppendLine("  <text x=""$cxStr"" y=""$([string]::Format($inv, '{0:0.0}', $swY - 6.5))"" text-anchor=""middle"" class=""val-sw"">$swLbl</text>")

        $l1 = if ($isZh) { $cat.zh1 } else { $cat.en1 }
        $l2 = if ($isZh) { $cat.zh2 } else { $cat.en2 }
        $rangeLine = if ($cat.isOverall) {
            if ($isZh) { "$swFasterCount/$totalCompared 全勝" } else { "$swFasterCount/$totalCompared faster" }
        } elseif ($cat.count -eq 1) {
            if ($isZh) { "(1 場景)" } else { "(1 test)" }
        } else {
            "($($cat.rangeStr))"
        }
        [void]$sb.AppendLine("  <text x=""$cxStr"" y=""328"" text-anchor=""middle"" class=""cat-main"">$(Escape-Xml $l1)</text>")
        [void]$sb.AppendLine("  <text x=""$cxStr"" y=""343"" text-anchor=""middle"" class=""cat-sub"">$(Escape-Xml $l2)</text>")
        [void]$sb.AppendLine("  <text x=""$cxStr"" y=""358"" text-anchor=""middle"" class=""cat-range"">$(Escape-Xml $rangeLine)</text>")
    }

    $yBase1Str = [string]::Format($inv, "{0:0.0}", (ValToY1 1.0))
    [void]$sb.AppendLine("  <line x1=""$p1Left"" y1=""$yBase1Str"" x2=""$p1Right"" y2=""$yBase1Str"" stroke=""#F59E0B"" stroke-width=""1.5"" stroke-dasharray=""6,4"" opacity=""0.80"" />")

    # Divider 1 -> 2
    [void]$sb.AppendLine("  <line x1=""28"" y1=""378"" x2=""952"" y2=""378"" stroke=""#1E293B"" stroke-width=""1.2"" />")

    # ================= PANEL 2: GPU ASYNC SUBMIT (8 2D SCENES, MORION D2D1 vs SKIA OPENGL vs MORION SW) =================
    [void]$sb.AppendLine("  <text x=""28"" y=""$([string]::Format($inv, '{0:0.0}', $p2HeaderY))"" class=""sec-title"">$(Escape-Xml $p2Title)</text>")

    $p2LegY = 418.0
    [void]$sb.AppendLine("  <rect x=""28"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY - 8.5))"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#hwGradH)"" />")
    [void]$sb.AppendLine("  <text x=""47"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY))"" class=""legend"">$(Escape-Xml $legMoGpu)</text>")
    [void]$sb.AppendLine("  <rect x=""228"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY - 8.5))"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#skGpuGradH)"" />")
    [void]$sb.AppendLine("  <text x=""247"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY))"" class=""legend"">$(Escape-Xml $legSkGpu)</text>")
    [void]$sb.AppendLine("  <rect x=""454"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY - 8.5))"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#swGradH)"" />")
    [void]$sb.AppendLine("  <text x=""473"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY))"" class=""legend"">$(Escape-Xml $legSw)</text>")
    [void]$sb.AppendLine("  <line x1=""652"" y1=""$([string]::Format($inv, '{0:0.0}', $p2LegY - 4.0))"" x2=""668"" y2=""$([string]::Format($inv, '{0:0.0}', $p2LegY - 4.0))"" stroke=""#F59E0B"" stroke-width=""2"" stroke-dasharray=""4,3"" />")
    [void]$sb.AppendLine("  <text x=""674"" y=""$([string]::Format($inv, '{0:0.0}', $p2LegY))"" class=""legend"">$(Escape-Xml $legBase)</text>")

    $p2GridTop = $p2RowsStartY - 8.0
    $p2GridBottom = $p2RowsStartY + ($submitRows.Count * $p2RowPitch) + 12.0
    foreach ($xt in @(0, 30, 60, 90, 120, 150)) {
        $xx = ValToX2 $xt
        $xxStr = [string]::Format($inv, "{0:0.0}", $xx)
        $strokeCol = if ($xt -eq 0) { "#334155" } else { "#1E293B" }
        [void]$sb.AppendLine("  <line x1=""$xxStr"" y1=""$([string]::Format($inv, '{0:0.0}', $p2GridTop))"" x2=""$xxStr"" y2=""$([string]::Format($inv, '{0:0.0}', $p2GridBottom))"" stroke=""$strokeCol"" stroke-width=""1"" />")
        [void]$sb.AppendLine("  <text x=""$xxStr"" y=""$([string]::Format($inv, '{0:0.0}', $p2GridTop - 7.0))"" text-anchor=""middle"" class=""axis-lbl"">${xt}×</text>")
    }
    [void]$sb.AppendLine("  <text x=""900"" y=""$([string]::Format($inv, '{0:0.0}', $p2GridTop - 7.0))"" text-anchor=""middle"" class=""axis-lbl"">$(Escape-Xml $colP2Hdr)</text>")

    $xBase2Str = [string]::Format($inv, "{0:0.0}", (ValToX2 1.0))
    [void]$sb.AppendLine("  <line x1=""$xBase2Str"" y1=""$([string]::Format($inv, '{0:0.0}', $p2GridTop))"" x2=""$xBase2Str"" y2=""$([string]::Format($inv, '{0:0.0}', $p2GridBottom))"" stroke=""#F59E0B"" stroke-width=""1.3"" stroke-dasharray=""4,3"" opacity=""0.80"" />")

    for ($j = 0; $j -lt $submitRows.Count; $j++) {
        $row = $submitRows[$j]
        $ry = $p2RowsStartY + ($j * $p2RowPitch)
        if ($row.isSummary) {
            $ry += 8.0
            [void]$sb.AppendLine("  <line x1=""28"" y1=""$([string]::Format($inv, '{0:0.0}', $ry - 6.0))"" x2=""952"" y2=""$([string]::Format($inv, '{0:0.0}', $ry - 6.0))"" stroke=""#334155"" stroke-width=""1"" stroke-dasharray=""4,4"" />")
            [void]$sb.AppendLine("  <rect x=""24"" y=""$([string]::Format($inv, '{0:0.0}', $ry - 2.0))"" width=""932"" height=""30"" rx=""8"" fill=""url(#gpuSummaryBg)"" stroke=""#312E81"" stroke-width=""1"" />")
        }

        $label = if ($isZh) { $row.zh } else { $row.en }
        $lblCls = if ($row.isSummary) { "row-lbl-sum" } else { "row-lbl" }
        [void]$sb.AppendLine("  <text x=""214"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 16.5))"" text-anchor=""end"" class=""$lblCls"">$(Escape-Xml $label)</text>")

        $barH = 6.5
        $moW = [Math]::Max(3.0, (ValToX2 $row.moSpeedup) - $p2BarLeft)
        $skW = [Math]::Max(3.0, (ValToX2 $row.skSpeedup) - $p2BarLeft)
        $swW = [Math]::Max(3.0, (ValToX2 $row.swSpeedup) - $p2BarLeft)

        $y1 = $ry + 1.5
        $y2 = $ry + 9.5
        $y3 = $ry + 17.5

        $moLbl = if ($row.isSummary) { Format-RatioShort $row.moSpeedup } else { Format-SpeedupLabel $row.moSpeedup }
        $skLbl = if ($row.isSummary) { Format-RatioShort $row.skSpeedup } else { Format-SpeedupLabel $row.skSpeedup }
        $swLbl = if ($row.isSummary) { Format-RatioShort $row.swSpeedup } else { Format-SpeedupLabel $row.swSpeedup }

        [void]$sb.AppendLine("  <rect x=""$p2BarLeft"" y=""$([string]::Format($inv, '{0:0.0}', $y1))"" width=""$([string]::Format($inv, '{0:0.0}', $moW))"" height=""$barH"" rx=""2"" fill=""url(#hwGradH)"" />")
        [void]$sb.AppendLine("  <text x=""$([string]::Format($inv, '{0:0.0}', $p2BarLeft + $moW + 5.0))"" y=""$([string]::Format($inv, '{0:0.0}', $y1 + 6.2))"" class=""val-hw-xs"">$moLbl</text>")

        [void]$sb.AppendLine("  <rect x=""$p2BarLeft"" y=""$([string]::Format($inv, '{0:0.0}', $y2))"" width=""$([string]::Format($inv, '{0:0.0}', $skW))"" height=""$barH"" rx=""2"" fill=""url(#skGpuGradH)"" />")
        [void]$sb.AppendLine("  <text x=""$([string]::Format($inv, '{0:0.0}', $p2BarLeft + $skW + 5.0))"" y=""$([string]::Format($inv, '{0:0.0}', $y2 + 6.2))"" class=""val-skg-xs"">$skLbl</text>")

        [void]$sb.AppendLine("  <rect x=""$p2BarLeft"" y=""$([string]::Format($inv, '{0:0.0}', $y3))"" width=""$([string]::Format($inv, '{0:0.0}', $swW))"" height=""$barH"" rx=""2"" fill=""url(#swGradH)"" />")
        [void]$sb.AppendLine("  <text x=""$([string]::Format($inv, '{0:0.0}', $p2BarLeft + $swW + 5.0))"" y=""$([string]::Format($inv, '{0:0.0}', $y3 + 6.2))"" class=""val-sw-xs"">$swLbl</text>")

        $rVal = [double]$row.moVsSkGpu
        $rTxt = Format-RatioShort $rVal
        $pFill = if ($rVal -ge 1.0) { "#064E3B" } else { "#451A03" }
        $pStroke = if ($rVal -ge 1.0) { "#10B981" } else { "#D97706" }
        $pCls = if ($rVal -ge 1.0) { "pill-win" } else { "pill-sk" }
        [void]$sb.AppendLine("  <rect x=""858"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 3.5))"" width=""84"" height=""19"" rx=""9.5"" fill=""$pFill"" stroke=""$pStroke"" stroke-width=""1"" />")
        [void]$sb.AppendLine("  <text x=""900"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 16.5))"" text-anchor=""middle"" class=""$pCls"">$rTxt</text>")
    }

    # Divider 2 -> 3
    [void]$sb.AppendLine("  <line x1=""28"" y1=""758"" x2=""952"" y2=""758"" stroke=""#1E293B"" stroke-width=""1.2"" />")

    # ================= PANEL 3: GPU + CPU READBACK (ALL 11 GPU SCENES, DIRECT MORION GPU vs SKIA GPU) =================
    [void]$sb.AppendLine("  <text x=""28"" y=""$([string]::Format($inv, '{0:0.0}', $p3HeaderY))"" class=""sec-title"">$(Escape-Xml $p3Title)</text>")

    $p3LegY = 800.0
    [void]$sb.AppendLine("  <rect x=""28"" y=""$([string]::Format($inv, '{0:0.0}', $p3LegY - 8.5))"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#rbWinGradH)"" />")
    [void]$sb.AppendLine("  <text x=""47"" y=""$([string]::Format($inv, '{0:0.0}', $p3LegY))"" class=""legend"">$(Escape-Xml $legMoFaster)</text>")
    $p3Leg2X = if ($isZh) { 246 } else { 244 }
    [void]$sb.AppendLine("  <rect x=""$p3Leg2X"" y=""$([string]::Format($inv, '{0:0.0}', $p3LegY - 8.5))"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#rbLoseGradH)"" />")
    [void]$sb.AppendLine("  <text x=""$($p3Leg2X + 19)"" y=""$([string]::Format($inv, '{0:0.0}', $p3LegY))"" class=""legend"">$(Escape-Xml $legSkFaster)</text>")
    $p3Leg3X = if ($isZh) { 484 } else { 482 }
    [void]$sb.AppendLine("  <line x1=""$p3Leg3X"" y1=""$([string]::Format($inv, '{0:0.0}', $p3LegY - 4.0))"" x2=""$($p3Leg3X + 16)"" y2=""$([string]::Format($inv, '{0:0.0}', $p3LegY - 4.0))"" stroke=""#F59E0B"" stroke-width=""2"" stroke-dasharray=""4,3"" />")
    [void]$sb.AppendLine("  <text x=""$($p3Leg3X + 22)"" y=""$([string]::Format($inv, '{0:0.0}', $p3LegY))"" class=""legend"">$(Escape-Xml $legSkGpuBase)</text>")

    $p3GridTop = $p3RowsStartY - 8.0
    $p3GridBottom = $p3RowsStartY + ($readbackRows.Count * $p3RowPitch) + 10.0
    foreach ($xt in @(0.0, 0.5, 1.0, 1.5, 2.0, 2.5, 3.0, 3.5, 4.0)) {
        $xx = ValToX3 $xt
        $xxStr = [string]::Format($inv, "{0:0.0}", $xx)
        $xtLbl = [string]::Format($inv, "{0:0.0}×", $xt)
        if ($xt -eq 1.0) {
            [void]$sb.AppendLine("  <line x1=""$xxStr"" y1=""$([string]::Format($inv, '{0:0.0}', $p3GridTop))"" x2=""$xxStr"" y2=""$([string]::Format($inv, '{0:0.0}', $p3GridBottom))"" stroke=""#F59E0B"" stroke-width=""1.6"" stroke-dasharray=""5,3"" opacity=""0.95"" />")
            [void]$sb.AppendLine("  <text x=""$xxStr"" y=""$([string]::Format($inv, '{0:0.0}', $p3GridTop - 7.0))"" text-anchor=""middle"" class=""base-tag"">1.0×</text>")
        } else {
            $strokeCol = if ($xt -eq 0.0) { "#334155" } else { "#1E293B" }
            [void]$sb.AppendLine("  <line x1=""$xxStr"" y1=""$([string]::Format($inv, '{0:0.0}', $p3GridTop))"" x2=""$xxStr"" y2=""$([string]::Format($inv, '{0:0.0}', $p3GridBottom))"" stroke=""$strokeCol"" stroke-width=""1"" />")
            [void]$sb.AppendLine("  <text x=""$xxStr"" y=""$([string]::Format($inv, '{0:0.0}', $p3GridTop - 7.0))"" text-anchor=""middle"" class=""axis-lbl"">$xtLbl</text>")
        }
    }
    [void]$sb.AppendLine("  <text x=""868"" y=""$([string]::Format($inv, '{0:0.0}', $p3GridTop - 7.0))"" text-anchor=""middle"" class=""axis-lbl"">$(Escape-Xml $colP3Hdr)</text>")

    $p3ValLabels = New-Object System.Collections.Generic.List[string]
    for ($k = 0; $k -lt $readbackRows.Count; $k++) {
        $row = $readbackRows[$k]
        $ry = $p3RowsStartY + ($k * $p3RowPitch)
        if ($row.isSummary) {
            $ry += 7.0
            [void]$sb.AppendLine("  <line x1=""28"" y1=""$([string]::Format($inv, '{0:0.0}', $ry - 5.0))"" x2=""952"" y2=""$([string]::Format($inv, '{0:0.0}', $ry - 5.0))"" stroke=""#334155"" stroke-width=""1"" stroke-dasharray=""4,4"" />")
            [void]$sb.AppendLine("  <rect x=""24"" y=""$([string]::Format($inv, '{0:0.0}', $ry - 1.5))"" width=""932"" height=""26"" rx=""7"" fill=""url(#rbSummaryBg)"" stroke=""#047857"" stroke-width=""1"" />")
        }

        $label = if ($isZh) { $row.zh } else { $row.en }
        $lblCls = if ($row.isSummary) { "row-lbl-sum" } else { "row-lbl" }
        [void]$sb.AppendLine("  <text x=""214"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 15.0))"" text-anchor=""end"" class=""$lblCls"">$(Escape-Xml $label)</text>")

        $rVal = [double]$row.moVsSkGpu
        $bw = [Math]::Max(4.0, (ValToX3 $rVal) - $p3BarLeft)
        $barFill = if ($rVal -ge 1.0) { "url(#rbWinGradH)" } else { "url(#rbLoseGradH)" }
        $valCls = if ($rVal -ge 1.0) { "val-win" } else { "val-lose" }
        [void]$sb.AppendLine("  <rect x=""$p3BarLeft"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 4.0))"" width=""$([string]::Format($inv, '{0:0.0}', $bw))"" height=""14"" rx=""3.5"" fill=""$barFill"" />")
        $p3ValLabels.Add("  <text x=""$([string]::Format($inv, '{0:0.0}', $p3BarLeft + $bw + 7.0))"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 15.0))"" paint-order=""stroke"" stroke=""#0B1120"" stroke-width=""4"" stroke-linejoin=""round"" class=""$valCls"">$(Format-RatioShort $rVal)</text>")

        if ($row.isSummary) {
            $sumRight = if ($isZh) { "$rbWinCount / $rbCount 場景 Morion 勝出" } else { "Morion faster on $rbWinCount / $rbCount" }
            [void]$sb.AppendLine("  <text x=""946"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 15.0))"" text-anchor=""end"" class=""time-col-sum"">$(Escape-Xml $sumRight)</text>")
        } else {
            $tStr = "$(Format-UsCompact $row.moUs) vs $(Format-UsCompact $row.skUs)"
            [void]$sb.AppendLine("  <text x=""946"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 15.0))"" text-anchor=""end"" class=""time-col"">$(Escape-Xml $tStr)</text>")
        }
    }

    # Re-draw crisp 1.0x reference line over bars in Panel 3, then render value labels cleanly on top
    $xBase3Str = [string]::Format($inv, "{0:0.0}", (ValToX3 1.0))
    [void]$sb.AppendLine("  <line x1=""$xBase3Str"" y1=""$([string]::Format($inv, '{0:0.0}', $p3GridTop))"" x2=""$xBase3Str"" y2=""$([string]::Format($inv, '{0:0.0}', $p3GridBottom))"" stroke=""#F59E0B"" stroke-width=""1.5"" stroke-dasharray=""5,3"" opacity=""0.85"" />")
    foreach ($vl in $p3ValLabels) {
        [void]$sb.AppendLine($vl)
    }

    # Footer notes
    [void]$sb.AppendLine("  <text x=""28"" y=""1194"" class=""footer"">$(Escape-Xml $footer1)</text>")
    [void]$sb.AppendLine("  <text x=""28"" y=""1211"" class=""footer"">$(Escape-Xml $footer2)</text>")
    [void]$sb.AppendLine("</svg>")
    return $sb.ToString()
}

$enPath = Join-Path $AssetsDir "benchmark_speedup_en.svg"
$zhPath = Join-Path $AssetsDir "benchmark_speedup_zh_tw.svg"

[System.IO.File]::WriteAllText($enPath, (Build-SpeedupSvg -Lang 'en'), $utf8NoBom)
[System.IO.File]::WriteAllText($zhPath, (Build-SpeedupSvg -Lang 'zh-TW'), $utf8NoBom)

Write-Host "Generated 3-panel README benchmark bar charts (with SkiaSharp GPU):"
Write-Host "  EN:    $enPath"
Write-Host "  zh-TW: $zhPath"
Write-Host ("  Panel 1 (Pure C# SW vs Skia CPU, {0} scenes): GeoMean = {1:F2}x ({2}/{0} faster)" -f $totalCompared, $overallSw, $swFasterCount)
Write-Host ("  Panel 2 (GPU Submit, {0} scenes): Morion D2D1 = {1:F2}x vs Skia GL = {2:F2}x (Morion/Skia = {3:F2}x, {4}/{0} faster)" -f $subCount, $subGeoMo, $subGeoSk, $subGeoRatio, $subWinCount)
Write-Host ("  Panel 3 (GPU+Readback, {0} scenes): Morion GPU/Skia GPU GeoMean = {1:F2}x ({2}/{0} faster)" -f $rbCount, $rbGeoRatio, $rbWinCount)

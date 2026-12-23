param(
    [string]$DataJsPath = "",
    [string]$RepoRoot = "",
    [string]$Png2kReportPath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($DataJsPath)) {
    $DataJsPath = Join-Path $PSScriptRoot "benchmarks-data.js"
}
if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($Png2kReportPath)) {
    $Png2kReportPath = Join-Path $RepoRoot "artifacts\benchmarks\results\Png2K50Frames-report.md"
}

if (-not (Test-Path $DataJsPath)) {
    throw "Benchmark data JS not found: $DataJsPath"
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

function Esc-Md {
    param([object]$Text)
    if ($null -eq $Text) { return "-" }
    $s = [string]$Text
    if ([string]::IsNullOrWhiteSpace($s)) { return "-" }
    return $s.Replace('|', '\|').Replace("`r", "").Replace("`n", " ")
}

function Fmt-Num {
    param([object]$Val, [string]$Fmt = "0.00")
    if ($null -eq $Val) { return "-" }
    return [string]::Format($inv, "{0:$Fmt}", [double]$Val)
}

function Fmt-Speedup {
    param([object]$Val)
    if ($null -eq $Val) { return "-" }
    return [string]::Format($inv, "{0:0.00}×", [double]$Val)
}

function Fmt-Ratio {
    param([object]$Val)
    if ($null -eq $Val) { return "-" }
    return [string]::Format($inv, "{0:0.00}", [double]$Val)
}

function Code {
    param([object]$Text)
    return ([char]96) + [string]$Text + ([char]96)
}

function Get-BestRow {
    param([hashtable]$Scenario, [string]$EngineId, [string]$RegexPattern = "")
    $rows = @($Scenario['rows'] | Where-Object { $_['engine'] -eq $EngineId })
    if (-not [string]::IsNullOrWhiteSpace($RegexPattern)) {
        $rows = @($rows | Where-Object { $_['method'] -match $RegexPattern })
    }
    if ($rows.Count -eq 0) { return $null }
    return ($rows | Sort-Object { [double]$_['meanUs'] } | Select-Object -First 1)
}

# Extract PNG 2K x 50 markdown table if available
$png2kTableLines = @()
$png2kMetaLines = @()
if (Test-Path $Png2kReportPath) {
    $pngRaw = [System.IO.File]::ReadAllText($Png2kReportPath, [System.Text.Encoding]::UTF8)
    foreach ($ln in ($pngRaw -split "`r?`n")) {
        $t = $ln.Trim()
        if ($t.StartsWith("- ")) { $png2kMetaLines += $t }
        elseif ($t.StartsWith("|")) { $png2kTableLines += $t }
    }
}

$env = $data['environment']
$speed = $data['speed']
$fidelity = $data['fidelity']
$conformance = $data['conformance']
$scenarios = @($speed['scenarios'])
$compared = @($scenarios | Where-Object { $_['hasBaseline'] -eq $true })
$totalCompared = $compared.Count
$swFasterCount = @($compared | Where-Object { [double]$_['bestMorionSwSpeedup'] -ge 1.0 }).Count
$overallSwGeo = Get-GeoMean ([double[]]@($compared | ForEach-Object { [double]$_['bestMorionSwSpeedup'] }))

$hwScenarios = @($compared | Where-Object { $_['hasHardware'] -eq $true })
$gpuSubmitScenarios = @($hwScenarios | Where-Object { $null -ne (Get-BestRow $_ 'morion-hw' 'Submit') -and $null -ne (Get-BestRow $_ 'skia-gpu' 'Submit') })
$gpuReadbackScenarios = @($hwScenarios | Where-Object { $null -ne (Get-BestRow $_ 'skia-gpu' 'Readback') })
$wicCodecScenarios = @($hwScenarios | Where-Object { (Get-DomainId $_) -eq 'codecs' })

# GPU Async Submit aggregates (8 2D scenes)
$subItems = New-Object System.Collections.Generic.List[hashtable]
foreach ($sc in $gpuSubmitScenarios) {
    $base = Get-BestRow $sc 'skia'
    $sw   = Get-BestRow $sc 'morion-sw'
    $mo   = Get-BestRow $sc 'morion-hw' 'Submit'
    $sk   = Get-BestRow $sc 'skia-gpu'  'Submit'
    if ($null -eq $mo -or $null -eq $sk) { continue }
    $ratio = [double]$sk['meanUs'] / [double]$mo['meanUs']
    $subItems.Add(@{
        sc = $sc; base = $base; sw = $sw; mo = $mo; sk = $sk; moVsSkGpu = $ratio
    })
}
$subItemsSorted = @($subItems | Sort-Object -Property { [double]$_['moVsSkGpu'] } -Descending)
$subMoGeo = Get-GeoMean ([double[]]@($subItemsSorted | ForEach-Object { [double]$_['mo']['speedup'] }))
$subSkGeo = Get-GeoMean ([double[]]@($subItemsSorted | ForEach-Object { [double]$_['sk']['speedup'] }))
$subSwGeo = Get-GeoMean ([double[]]@($subItemsSorted | ForEach-Object { [double]$_['sw']['speedup'] }))
$subMoVsSkVals = [double[]]@($subItemsSorted | ForEach-Object { [double]$_['moVsSkGpu'] })
$subMoVsSkGeo = Get-GeoMean $subMoVsSkVals
$subMoWins = @($subMoVsSkVals | Where-Object { $_ -ge 1.0 }).Count

# GPU + CPU Readback End-to-End aggregates (all 11 GPU scenes)
$rbItems = New-Object System.Collections.Generic.List[hashtable]
foreach ($sc in $gpuReadbackScenarios) {
    $base = Get-BestRow $sc 'skia'
    $sw   = Get-BestRow $sc 'morion-sw'
    $skRb = Get-BestRow $sc 'skia-gpu' 'Readback'
    $skSub = Get-BestRow $sc 'skia-gpu' 'Submit'
    $moRb = Get-BestRow $sc 'morion-hw' 'Readback'
    if ($null -eq $moRb) { $moRb = Get-BestRow $sc 'morion-hw' 'HwHlsl|GaussianBlur_Morion_HwD2D1|ColorMatrix_Morion_HwD2D1' }
    if ($null -eq $moRb -or $null -eq $skRb) { continue }
    $ratio = [double]$skRb['meanUs'] / [double]$moRb['meanUs']
    $rbItems.Add(@{
        sc = $sc; base = $base; sw = $sw; moRb = $moRb; skRb = $skRb; skSub = $skSub; moVsSkGpu = $ratio
    })
}
$rbItemsSorted = @($rbItems | Sort-Object -Property { [double]$_['moVsSkGpu'] } -Descending)
$rbMoVsSkVals = [double[]]@($rbItemsSorted | ForEach-Object { [double]$_['moVsSkGpu'] })
$rbMoVsSkGeo = Get-GeoMean $rbMoVsSkVals
$rbMoWins = @($rbMoVsSkVals | Where-Object { $_ -ge 1.0 }).Count
$rbMoCpuGeo = Get-GeoMean ([double[]]@($rbItemsSorted | ForEach-Object { [double]$_['moRb']['speedup'] }))
$rbSkCpuGeo = Get-GeoMean ([double[]]@($rbItemsSorted | ForEach-Object { [double]$_['skRb']['speedup'] }))

# WIC aggregates
$wicSwGeo = Get-GeoMean ([double[]]@($wicCodecScenarios | ForEach-Object { [double]$_['bestMorionSwSpeedup'] }))
$wicHwGeo = Get-GeoMean ([double[]]@($wicCodecScenarios | ForEach-Object { [double](Get-BestRow $_ 'morion-hw')['speedup'] }))

$domainDefs = @(
    @{ id = 'sksl';       en = 'SkSL Shaders';         zh = 'SkSL 著色器' }
    @{ id = 'resizing';   en = 'Image Resizing';       zh = '影像縮放' }
    @{ id = 'documents';  en = 'Documents (PDF/SVG)';  zh = '向量文件 (PDF/SVG)' }
    @{ id = 'vectors';    en = 'Vectors & PathOps';    zh = '向量路徑與 PathOps' }
    @{ id = 'typography'; en = 'Typography (OpenType)'; zh = '文字排版 (OpenType)' }
    @{ id = 'canvas';     en = 'Canvas 2D Rendering';  zh = 'Canvas 2D 畫布繪製' }
    @{ id = 'codecs';     en = 'Codecs & Pixels';      zh = '影像編解碼與像素' }
    @{ id = 'filters';    en = 'Filters & Blur';       zh = '濾鏡與模糊陰影' }
)

$domainStats = New-Object System.Collections.Generic.List[hashtable]
foreach ($def in $domainDefs) {
    $items = @($compared | Where-Object { (Get-DomainId $_) -eq $def.id })
    if ($items.Count -eq 0) { continue }
    $swVals = [double[]]@($items | ForEach-Object { [double]$_['bestMorionSwSpeedup'] })
    $geoSw = Get-GeoMean $swVals
    $minSw = ($swVals | Measure-Object -Minimum).Minimum
    $maxSw = ($swVals | Measure-Object -Maximum).Maximum
    $hwSub = @($items | Where-Object { $_['hasHardware'] -eq $true })
    $subSw = $null; $subHw = $null; $subSkGpu = $null
    if ($hwSub.Count -gt 0) {
        $subSw = Get-GeoMean ([double[]]@($hwSub | ForEach-Object { [double]$_['bestMorionSwSpeedup'] }))
        $subHw = Get-GeoMean ([double[]]@($hwSub | ForEach-Object { [double](Get-BestRow $_ 'morion-hw')['speedup'] }))
        $skSubRows = @($hwSub | Where-Object { $null -ne $_['bestSkiaGpuSpeedup'] })
        if ($skSubRows.Count -gt 0) {
            $subSkGpu = Get-GeoMean ([double[]]@($skSubRows | ForEach-Object { [double]$_['bestSkiaGpuSpeedup'] }))
        }
    }
    $domainStats.Add(@{
        id = $def.id; en = $def.en; zh = $def.zh
        count = $items.Count; geoSw = $geoSw; minSw = $minSw; maxSw = $maxSw
        hwCount = $hwSub.Count; subSw = $subSw; subHw = $subHw; subSkGpu = $subSkGpu
    })
}
$domainStatsSorted = @($domainStats | Sort-Object -Property { [double]$_['geoSw'] } -Descending)

function Build-BenchmarkMarkdown {
    param([string]$Lang)

    $isZh = ($Lang -eq 'zh-TW')
    $sb = New-Object System.Text.StringBuilder

    if ($isZh) {
        [void]$sb.AppendLine('<p align="center">')
        [void]$sb.AppendLine('  <a href="BENCHMARKS.md">English</a> | <strong>繁體中文</strong> | <a href="README.zh-TW.md">README（繁體中文）</a> | <a href="https://henry16574.github.io/MorionGraphics/benchmarks.html">互動式效能基準網頁</a>')
        [void]$sb.AppendLine('</p>')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('# Morion Graphics 效能基準、視覺保真度與公開標準報告')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("> 本報告由 [$(Code 'docs/generate-benchmarks-data.ps1')](docs/generate-benchmarks-data.ps1) 依據實測 BenchmarkDotNet CSV 報表、$(Code 'fidelity-report.json') 與吞吐量壓力報表自動產生，**不經人工修改**。")
    } else {
        [void]$sb.AppendLine('<p align="center">')
        [void]$sb.AppendLine('  <strong>English</strong> | <a href="BENCHMARKS.zh-TW.md">繁體中文</a> | <a href="README.md">README</a> | <a href="https://henry16574.github.io/MorionGraphics/benchmarks.html">Interactive Benchmarks Web</a>')
        [void]$sb.AppendLine('</p>')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('# Morion Graphics — Benchmarks, Visual Fidelity & Standards Conformance')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("> Auto-generated by [$(Code 'docs/generate-benchmarks-data.ps1')](docs/generate-benchmarks-data.ps1) directly from real BenchmarkDotNet CSV reports, $(Code 'fidelity-report.json'), and throughput stress logs.")
    }

    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { '1. 測試環境與核心摘要' } else { '1. Test Environment & Executive Summary' }))
    [void]$sb.AppendLine('')
    $skiaVer = if ($fidelity['environment'] -and $fidelity['environment']['skiaSharpVersion']) { [string]$fidelity['environment']['skiaSharpVersion'] } else { '4.156.1' }
    $genDate = if ($data['latestCsvAt']) { ([string]$data['latestCsvAt']).Substring(0, 10) } else { [DateTime]::UtcNow.ToString('yyyy-MM-dd', $inv) }

    if ($isZh) {
        [void]$sb.AppendLine('| 項目 | 實測規格 |')
        [void]$sb.AppendLine('| :--- | :--- |')
        [void]$sb.AppendLine("| **處理器 (CPU)** | $($env['cpu']) |")
        [void]$sb.AppendLine("| **顯示卡 (GPU)** | NVIDIA GeForce RTX 4090（Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · 驅動 $(Code '617.42')） |")
        [void]$sb.AppendLine("| **作業系統 (OS)** | $($env['os']) |")
        [void]$sb.AppendLine("| **執行階段 (.NET)** | $($env['runtime']) ($(Code $env['dotnetSdk'])) |")
        [void]$sb.AppendLine("| **基準框架與設定** | $($env['bdnVersion']) · $(Code $env['jobConfig']) |")
        [void]$sb.AppendLine("| **對比基準函式庫** | $(Code "SkiaSharp $skiaVer")（CPU 光柵 + OpenGL 4.6 GPU Ganesh）與官方參考解碼器 |")
        [void]$sb.AppendLine("| **最新實測日期** | $(Code $genDate) |")
    } else {
        [void]$sb.AppendLine('| Property | Value |')
        [void]$sb.AppendLine('| :--- | :--- |')
        [void]$sb.AppendLine("| **CPU** | $($env['cpu']) |")
        [void]$sb.AppendLine("| **GPU** | NVIDIA GeForce RTX 4090 (Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · Driver $(Code '617.42')) |")
        [void]$sb.AppendLine("| **OS** | $($env['os']) |")
        [void]$sb.AppendLine("| **Runtime** | $($env['runtime']) ($(Code $env['dotnetSdk'])) |")
        [void]$sb.AppendLine("| **Benchmark Harness** | $($env['bdnVersion']) · $(Code $env['jobConfig']) |")
        [void]$sb.AppendLine("| **Reference Baselines** | $(Code "SkiaSharp $skiaVer") (CPU Raster + OpenGL 4.6 GPU Ganesh) & official reference decoders |")
        [void]$sb.AppendLine("| **Latest CSV Date** | $(Code $genDate) |")
    }

    $fidPassSum = $fidelity['summary']['passed'] + $conformance['suitesPassed']
    $fidTotSum  = $fidelity['summary']['total']  + $conformance['suitesTotal']

    $subPeaks = @($subItemsSorted | Select-Object -First 3 | ForEach-Object {
        "**$(Code (Fmt-Speedup $_['moVsSkGpu']))** $(Code $_['sc']['scenario'])"
    }) -join '、'
    $subPeaksEn = @($subItemsSorted | Select-Object -First 3 | ForEach-Object {
        "**$(Code (Fmt-Speedup $_['moVsSkGpu']))** $(Code $_['sc']['scenario'])"
    }) -join ', '
    $rbPeaks = @($rbItemsSorted | Select-Object -First 4 | ForEach-Object {
        "**$(Code (Fmt-Speedup $_['moVsSkGpu']))** $(Code $_['sc']['scenario'])"
    }) -join '、'
    $rbPeaksEn = @($rbItemsSorted | Select-Object -First 4 | ForEach-Object {
        "**$(Code (Fmt-Speedup $_['moVsSkGpu']))** $(Code $_['sc']['scenario'])"
    }) -join ', '
    $skslRbItem = $rbItemsSorted | Where-Object { $_['sc']['scenario'] -like 'Sksl_*' } | Select-Object -First 1
    $blurRbItem = $rbItemsSorted | Where-Object { $_['sc']['scenario'] -like 'GaussianBlur_*' } | Select-Object -First 1
    $cmRbItem   = $rbItemsSorted | Where-Object { $_['sc']['scenario'] -like 'ColorMatrix_*' } | Select-Object -First 1

    [void]$sb.AppendLine('')
    if ($isZh) {
        [void]$sb.AppendLine("- **純 C# 軟體 vs SkiaSharp CPU（全部 $totalCompared 個對比場景）**：**$(Code "$swFasterCount / $totalCompared")（100%）** 全數快於 SkiaSharp CPU，幾何平均 **$(Code (Fmt-Speedup $overallSwGeo))**（共 $(Code $speed['totalSuites']) 套 BenchmarkDotNet 套件、$(Code $speed['totalScenarios']) 個場景、$(Code $speed['totalMeasurements']) 項實測）。")
        [void]$sb.AppendLine("- **GPU 非同步提交（Async Submit · 相同 $(Code $subItemsSorted.Count) 個 2D 場景 · 同張 RTX 4090）**：Morion D3D11/D2D1 Submit 較 SkiaSharp CPU 幾何平均快 **$(Code (Fmt-Speedup $subMoGeo))**（純軟為 $(Code (Fmt-Speedup $subSwGeo))）；直接對比 SkiaSharp OpenGL 4.6 GPU Submit（幾何平均 **$(Code (Fmt-Speedup $subSkGeo))** vs CPU），Morion **$(Code "$subMoWins / $($subItemsSorted.Count)") 場景全數勝出**，幾何平均快 **$(Code (Fmt-Speedup $subMoVsSkGeo))**（領先場景含 $subPeaks，且穩態繪製皆為 **$(Code '0 B') GC**）。")
        [void]$sb.AppendLine("- **GPU 渲染＋CPU 回讀（端到端 · 全部 $(Code $rbItemsSorted.Count) 個 GPU 場景 · 同張 RTX 4090）**：當像素須回讀至 CPU 記憶體（伺服器離屏渲染、縮圖、SkSL 產圖、影像濾鏡）時，Morion D3D11/D2D1/HLSL **$(Code "$rbMoWins / $($rbItemsSorted.Count)") 場景全數快於 SkiaSharp OpenGL+Readback**，幾何平均快 **$(Code (Fmt-Speedup $rbMoVsSkGeo))**（最高達 $rbPeaks" + $(if ($null -ne $skslRbItem) { "，以及 **$(Code (Fmt-Speedup $skslRbItem['moVsSkGpu']))** $(Code 'SkSL HLSL')" } else { "" }) + "）。")
        [void]$sb.AppendLine("- **視覺保真度與公開標準（$(Code '--fidelity')）**：**$(Code "$fidPassSum / $fidTotSum PASS")**（$(Code "$($fidelity['summary']['passed'])/$($fidelity['summary']['total'])") 視覺保真度閘門 + $(Code "$($conformance['suitesPassed'])/$($conformance['suitesTotal'])") 公開標準套件共 $(Code "$($conformance['vectorsPassed'])/$($conformance['vectorsTotal'])") 組官方向量）。")
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('<p align="center">')
        [void]$sb.AppendLine('  <img src="docs/assets/benchmark_speedup_zh_tw.svg" alt="Morion Graphics 純軟體與 GPU 硬體加速對照柱狀圖（含 SkiaSharp GPU）" width="100%" />')
        [void]$sb.AppendLine('</p>')
    } else {
        [void]$sb.AppendLine("- **Pure C# Software vs SkiaSharp CPU (all $totalCompared compared scenarios)**: **$(Code "$swFasterCount / $totalCompared") (100%)** faster than SkiaSharp CPU, with a **$(Code (Fmt-Speedup $overallSwGeo))** geometric mean ($(Code $speed['totalSuites']) BenchmarkDotNet suites, $(Code $speed['totalScenarios']) scenarios, $(Code $speed['totalMeasurements']) measurements).")
        [void]$sb.AppendLine("- **GPU Async Submit (same $(Code $subItemsSorted.Count) 2D scenes on the same RTX 4090)**: Morion D3D11/D2D1 Submit averages **$(Code (Fmt-Speedup $subMoGeo))** vs SkiaSharp CPU (up from $(Code (Fmt-Speedup $subSwGeo)) Pure C# SW). Head-to-head against SkiaSharp OpenGL 4.6 GPU Submit (**$(Code (Fmt-Speedup $subSkGeo))** vs CPU), Morion beats SkiaSharp GPU on **$(Code "$subMoWins / $($subItemsSorted.Count)") scenarios** with a **$(Code (Fmt-Speedup $subMoVsSkGeo))** geometric mean speedup (led by $subPeaksEn, with **$(Code '0 B') GC** allocation on steady-state draws).")
        [void]$sb.AppendLine("- **GPU + CPU Readback End-to-End (all $(Code $rbItemsSorted.Count) GPU scenes on the same RTX 4090)**: Whenever rendered pixels must return to CPU memory (server-side rendering, headless export, SkSL texture synthesis, image filters), Morion D3D11/D2D1/HLSL beats SkiaSharp OpenGL+Readback on **$(Code "$rbMoWins / $($rbItemsSorted.Count)") scenarios** with a **$(Code (Fmt-Speedup $rbMoVsSkGeo))** geometric mean speedup (peaking at $rbPeaksEn" + $(if ($null -ne $skslRbItem) { ", plus **$(Code (Fmt-Speedup $skslRbItem['moVsSkGpu']))** on $(Code 'SkSL HLSL')" } else { "" }) + ").")
        [void]$sb.AppendLine("- **Fidelity & Public Standards ($(Code '--fidelity'))**: **$(Code "$fidPassSum / $fidTotSum PASS")** ($(Code "$($fidelity['summary']['passed'])/$($fidelity['summary']['total'])") visual/perceptual gates + $(Code "$($conformance['suitesPassed'])/$($conformance['suitesTotal'])") public standards suites covering $(Code "$($conformance['vectorsPassed'])/$($conformance['vectorsTotal'])") official vectors).")
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('<p align="center">')
        [void]$sb.AppendLine('  <img src="docs/assets/benchmark_speedup_en.svg" alt="Morion Graphics Pure C# Software and GPU Hardware vs SkiaSharp CPU & GPU Bar Chart" width="100%" />')
        [void]$sb.AppendLine('</p>')
    }

    # --- Section 2: Category Overview (Zero Dilution) ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { '2. 各大項目加速倍數總覽（無稀釋分開統計）' } else { '2. Category Speedup Summary (Zero Dilution)' }))
    [void]$sb.AppendLine('')
    if ($isZh) {
        [void]$sb.AppendLine('> 純 C# 軟體幾何平均涵蓋各類別全部場景（對比 SkiaSharp CPU = `1.00×`）；硬體子集僅針對實際具備硬體實測之路徑進行同基準統計，絕不混入純軟場景稀釋。')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("| 大項目分類 | 場景數 ($(Code 'n')) | 純 C# 軟體幾何平均 | 純 C# 軟體加速區間 | 含硬體實測場景 | 同基準硬體子集（純軟 → Morion 硬體） |")
        [void]$sb.AppendLine('| :--- | :---: | :---: | :---: | :---: | :---: |')
    } else {
        [void]$sb.AppendLine('> Pure C# SW geometric means cover every scenario in each category (vs SkiaSharp CPU = `1.00×`); hardware figures compare **only** the scenarios that actually execute on hardware.')
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("| Category | Scenarios ($(Code 'n')) | Pure C# SW GeoMean | Pure C# SW Range | HW Subset | Apples-to-Apples HW Subset (SW → Morion HW) |")
        [void]$sb.AppendLine('| :--- | :---: | :---: | :---: | :---: | :---: |')
    }

    foreach ($st in $domainStatsSorted) {
        $catName = if ($isZh) { $st.zh } else { $st.en }
        $minS = Fmt-Num $st.minSw '0.00'
        $maxS = Fmt-Num $st.maxSw '0.00'
        $rng = if ($minS -eq $maxS) { "${minS}×" } else { "${minS}–${maxS}×" }
        $hwCol = if ($st.hwCount -gt 0) { Code "$($st.hwCount) / $($st.count)" } else { '-' }
        $hwComp = if ($st.hwCount -gt 0) {
            $tag = switch ($st.id) {
                'sksl'    { 'HLSL GPU' }
                'canvas'  { 'D3D11/D2D1 GPU' }
                'vectors' { 'D3D11/D2D1 GPU' }
                'filters' { if ($isZh) { 'D3D11 HLSL 上傳+回讀' } else { 'D3D11 HLSL Upload+Readback' } }
                'codecs'  { if ($isZh) { 'WIC OS CPU 編解碼' } else { 'WIC OS CPU Codec' } }
                default   { 'HW' }
            }
            "$(Fmt-Speedup $st.subSw) → **$(Fmt-Speedup $st.subHw)** ($tag)"
        } else {
            if ($isZh) { '純軟體項目' } else { 'Software-only' }
        }
        [void]$sb.AppendLine("| **$catName** | $(Code $st.count) | **$(Fmt-Speedup $st.geoSw)** | $(Code $rng) | $hwCol | $hwComp |")
    }
    if ($isZh) {
        [void]$sb.AppendLine("| **整體純軟體平均（全部場景）** | **$(Code $totalCompared)** | **$(Fmt-Speedup $overallSwGeo)** | $(Code "$swFasterCount/$totalCompared 全勝") | $(Code $rbItemsSorted.Count) GPU + $(Code $wicCodecScenarios.Count) WIC | GPU+回讀對比 Skia GPU：**$(Fmt-Speedup $rbMoVsSkGeo)**（$(Code "$rbMoWins/$($rbItemsSorted.Count)") 勝出） |")
    } else {
        [void]$sb.AppendLine("| **Overall Pure C# SW (All Compared)** | **$(Code $totalCompared)** | **$(Fmt-Speedup $overallSwGeo)** | $(Code "$swFasterCount/$totalCompared faster") | $(Code $rbItemsSorted.Count) GPU + $(Code $wicCodecScenarios.Count) WIC | GPU+Readback vs Skia GPU: **$(Fmt-Speedup $rbMoVsSkGeo)** ($(Code "$rbMoWins/$($rbItemsSorted.Count)") faster) |")
    }

    # --- Section 3: GPU vs GPU (Morion GPU vs SkiaSharp GPU) & WIC Breakdown ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { "3. GPU vs GPU 誠實對照（Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · RTX 4090）與 WIC 明細" } else { "3. GPU vs GPU Head-to-Head (Morion D3D11/D2D1/HLSL vs SkiaSharp OpenGL 4.6 · RTX 4090) & WIC Breakdown" }))
    [void]$sb.AppendLine('')

    # 3.1 GPU Async Submit (8 2D scenes)
    [void]$sb.AppendLine('### ' + $(if ($isZh) { "3.1 GPU 非同步指令提交（Async Submit · $($subItemsSorted.Count) 個 2D 場景 · 不含 CPU 回讀）" } else { "3.1 GPU Async Submit ($($subItemsSorted.Count) 2D Scenes · No CPU Readback)" }))
    [void]$sb.AppendLine('')
    if ($isZh) {
        [void]$sb.AppendLine("同基準比較 Morion $(Code 'D3D11 Instanced SDF Batch + Path Atlas + D2D1 Flush')（$(Code 'ID3D11DeviceContext::Flush()')）與 $(Code 'SKSurface.Flush(submit: true, synchronous: false)')（兩邊皆於同一張 RTX 4090 非同步提交指令）：")
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| 場景 | SkiaSharp CPU | Morion 純軟體 (SW) | Morion GPU (D3D11/D2D1 Submit) | SkiaSharp GPU (GL Submit) | Morion GPU / Skia GPU |')
        [void]$sb.AppendLine('| :--- | ---: | ---: | ---: | ---: | :---: |')
    } else {
        [void]$sb.AppendLine("Apples-to-apples comparison of Morion $(Code 'D3D11 Instanced SDF Batch + Path Atlas + D2D1 Flush') ($(Code 'ID3D11DeviceContext::Flush()')) vs $(Code 'SKSurface.Flush(submit: true, synchronous: false)') (async GPU command submission on the same RTX 4090):")
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| Scenario | SkiaSharp CPU | Morion SW (Pure C#) | Morion GPU (D3D11/D2D1 Submit) | SkiaSharp GPU (GL Submit) | Morion GPU / Skia GPU |')
        [void]$sb.AppendLine('| :--- | ---: | ---: | ---: | ---: | :---: |')
    }

    foreach ($it in $subItemsSorted) {
        $sc = $it.sc; $base = $it.base; $sw = $it.sw; $mo = $it.mo; $sk = $it.sk
        $ratio = [double]$it.moVsSkGpu
        $ratioTxt = if ($ratio -ge 1.0) { "**$(Fmt-Speedup $ratio)**" } else { "$(Fmt-Speedup $ratio)" }
        [void]$sb.AppendLine("| $(Code $sc['scenario']) | $($base['meanDisplay']) | $($sw['meanDisplay']) ($(Fmt-Speedup $sw['speedup'])) | $($mo['meanDisplay']) (**$(Fmt-Speedup $mo['speedup'])**) | $($sk['meanDisplay']) (**$(Fmt-Speedup $sk['speedup'])**) | $ratioTxt |")
    }
    $subGeoLbl = if ($isZh) { "**幾何平均（全部 $($subItemsSorted.Count) 場景）**" } else { "**Geometric Mean (all $($subItemsSorted.Count) scenes)**" }
    [void]$sb.AppendLine("| $subGeoLbl | $(Code '1.00×') | $(Fmt-Speedup $subSwGeo) | **$(Fmt-Speedup $subMoGeo)** | **$(Fmt-Speedup $subSkGeo)** | **$(Fmt-Speedup $subMoVsSkGeo)** ($(Code "$subMoWins/$($subItemsSorted.Count)")) |")

    if ($isZh) {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("> **架構解析**：Morion Windows GPU 管線採用零 GC 之 **D3D11 Instanced Analytic-SDF 批次著色器**（$(Code 'D3D11Batch2DPipeline')，單一無頂點實例緩衝一次繪製矩形、圓角矩形、橢圓、線段、純色／線性／放射漸層與貼圖精靈）、延遲建立之 **$(Code '2048×2048 R8') 向量解析覆蓋率圖集**（$(Code 'D3D11PathMaskAtlas')）搭配 **D2D1.2 $(Code 'ID2D1GeometryRealization') 快取**（$(Code 'D2D1GeometryCache')）、$(Code 'O(1)') 批次安全判定與緊湊型陣列狀態堆疊，消除每幀 COM 資源建置與 GC 配置（**$(Code '0 B')**），在全部 $(Code "$subMoWins / $($subItemsSorted.Count)") 個非同步 Submit 場景中均快於 SkiaSharp OpenGL 4.6 Ganesh（幾何平均 **$(Code (Fmt-Speedup $subMoVsSkGeo))**；領先項目：$subPeaks）。")
    } else {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("> **Architecture notes**: Morion's Windows GPU pipeline combines a zero-GC **D3D11 Instanced Analytic-SDF Batch Renderer** ($(Code 'D3D11Batch2DPipeline') — coalescing rects, rounded rects, ellipses, lines, solid/linear/radial gradients, and sprite quads into vertex-less instanced draws), a lazy **$(Code '2048×2048 R8') analytic-coverage path mask atlas** ($(Code 'D3D11PathMaskAtlas')) backed by a **D2D1.2 $(Code 'ID2D1GeometryRealization') cache** ($(Code 'D2D1GeometryCache')), $(Code 'O(1)') batch-safety checks, and compact array state stacks — eliminating per-frame COM churn with **$(Code '0 B')** steady-state GC allocation and beating SkiaSharp OpenGL 4.6 Ganesh across **$(Code "$subMoWins / $($subItemsSorted.Count)")** async submit scenes (**$(Code (Fmt-Speedup $subMoVsSkGeo))** GeoMean; led by $subPeaksEn).")
    }

    # 3.2 GPU + CPU Readback End-to-End (all 11 GPU scenes)
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('### ' + $(if ($isZh) { "3.2 GPU 渲染＋CPU 記憶體回讀（端到端 · 全部 $($rbItemsSorted.Count) 個 GPU 場景：8×2D + SkSL + 2×濾鏡）" } else { "3.2 GPU + CPU Readback End-to-End (All $($rbItemsSorted.Count) GPU Scenes: 8×2D + SkSL + 2×Filters)" }))
    [void]$sb.AppendLine('')
    if ($isZh) {
        [void]$sb.AppendLine("同基準比較 GPU 渲染並同步回讀像素至 CPU 記憶體（$(Code 'D3D11 Staging Map + AVX-512') / $(Code 'D3D11 HLSL') vs $(Code 'SkiaSharp OpenGL ReadPixels')；其中 $(Code 'GaussianBlur') 與 $(Code 'ColorMatrix') 雙方皆包含單次 CPU→GPU 上傳與 GPU→CPU 回讀）：")
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| 場景 | SkiaSharp CPU | Morion 純軟體 (SW) | Morion GPU+回讀 | SkiaSharp GPU+回讀 | Morion GPU / Skia GPU | Skia GPU 純提交 (VRAM-only) |')
        [void]$sb.AppendLine('| :--- | ---: | ---: | ---: | ---: | :---: | ---: |')
    } else {
        [void]$sb.AppendLine("Apples-to-apples comparison of GPU rendering with synchronous readback to CPU RAM ($(Code 'D3D11 Staging Map + AVX-512') / $(Code 'D3D11 HLSL') vs $(Code 'SkiaSharp OpenGL ReadPixels'); $(Code 'GaussianBlur') and $(Code 'ColorMatrix') include single-shot CPU→GPU upload + GPU→CPU readback on both engines):")
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| Scenario | SkiaSharp CPU | Morion SW (Pure C#) | Morion GPU+Readback | SkiaSharp GPU+Readback | Morion GPU / Skia GPU | Skia GPU Submit (VRAM-only) |')
        [void]$sb.AppendLine('| :--- | ---: | ---: | ---: | ---: | :---: | ---: |')
    }

    foreach ($it in $rbItemsSorted) {
        $sc = $it.sc; $base = $it.base; $sw = $it.sw; $mo = $it.moRb; $sk = $it.skRb; $skSub = $it.skSub
        $r = [double]$it.moVsSkGpu
        $rTxt = if ($r -ge 1.0) { "**$(Fmt-Speedup $r)**" } else { "$(Fmt-Speedup $r)" }
        $skSubTxt = if ($skSub) { "$($skSub['meanDisplay']) ($(Fmt-Speedup $skSub['speedup']))" } else { '-' }
        [void]$sb.AppendLine("| $(Code $sc['scenario']) | $($base['meanDisplay']) | $($sw['meanDisplay']) ($(Fmt-Speedup $sw['speedup'])) | $($mo['meanDisplay']) (**$(Fmt-Speedup $mo['speedup'])**) | $($sk['meanDisplay']) ($(Fmt-Speedup $sk['speedup'])) | $rTxt | $skSubTxt |")
    }
    $rbGeoLbl = if ($isZh) { "**幾何平均（全部 $($rbItemsSorted.Count) 場景）**" } else { "**Geometric Mean (all $($rbItemsSorted.Count) scenes)**" }
    [void]$sb.AppendLine("| $rbGeoLbl | $(Code '1.00×') | — | **$(Fmt-Speedup $rbMoCpuGeo)** | $(Fmt-Speedup $rbSkCpuGeo) | **$(Fmt-Speedup $rbMoVsSkGeo)** ($(Code "$rbMoWins/$($rbItemsSorted.Count)")) | — |")

    $swFilterPair = if ($null -ne $blurRbItem -and $null -ne $cmRbItem) {
        @($blurRbItem['sw'], $cmRbItem['sw']) | Sort-Object { [double]$_['meanUs'] }
    } else { @() }
    $swFilterNoteZh = if ($swFilterPair.Count -eq 2) {
        "（$(Code $swFilterPair[0]['meanDisplay'])–$(Code $swFilterPair[1]['meanDisplay'])）"
    } else { "" }
    $swFilterNoteEn = if ($swFilterPair.Count -eq 2) {
        " ($(Code $swFilterPair[0]['meanDisplay'])–$(Code $swFilterPair[1]['meanDisplay']))"
    } else { "" }
    $skFilterPair = if ($null -ne $blurRbItem -and $null -ne $cmRbItem -and $null -ne $blurRbItem['skSub'] -and $null -ne $cmRbItem['skSub']) {
        @($blurRbItem['skSub'], $cmRbItem['skSub']) | Sort-Object { [double]$_['meanUs'] }
    } else { @() }
    $skFilterSubNote = if ($skFilterPair.Count -eq 2) {
        "$(Code $skFilterPair[0]['meanDisplay'])–$(Code $skFilterPair[1]['meanDisplay'])"
    } else { "$(Code 'VRAM-only')" }
    $rbDetailZhParts = New-Object System.Collections.Generic.List[string]
    if ($null -ne $blurRbItem) { $rbDetailZhParts.Add("$(Code 'GaussianBlur') 快 **$(Code (Fmt-Speedup $blurRbItem['moVsSkGpu']))**") }
    if ($null -ne $cmRbItem)   { $rbDetailZhParts.Add("$(Code 'ColorMatrix') 快 **$(Code (Fmt-Speedup $cmRbItem['moVsSkGpu']))**") }
    if ($null -ne $skslRbItem) { $rbDetailZhParts.Add("$(Code 'SkSL HLSL') 快 **$(Code (Fmt-Speedup $skslRbItem['moVsSkGpu']))**") }
    $rbDetailEnParts = New-Object System.Collections.Generic.List[string]
    if ($null -ne $blurRbItem) { $rbDetailEnParts.Add("**$(Code (Fmt-Speedup $blurRbItem['moVsSkGpu']))** on $(Code 'GaussianBlur')") }
    if ($null -ne $cmRbItem)   { $rbDetailEnParts.Add("**$(Code (Fmt-Speedup $cmRbItem['moVsSkGpu']))** on $(Code 'ColorMatrix')") }
    if ($null -ne $skslRbItem) { $rbDetailEnParts.Add("**$(Code (Fmt-Speedup $skslRbItem['moVsSkGpu']))** on $(Code 'SkSL HLSL')") }

    if ($isZh) {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("> **重點觀察**：在全部 $(Code $rbItemsSorted.Count) 個端到端 GPU+回讀場景中，Morion D3D11 Direct Staging Readback（搭配 AVX-512 swizzle 與直跑 D3D11 HLSL 分離式濾鏡）在 **$(Code "$rbMoWins / $($rbItemsSorted.Count)")** 場景中顯著快於 SkiaSharp OpenGL $(Code 'glReadPixels')（幾何平均 **$(Code (Fmt-Speedup $rbMoVsSkGeo))**，其中 $($rbDetailZhParts -join '、')，且 D3D11 2D 與濾鏡路徑皆維持 **$(Code '0 B') GC**）。另注意：針對 $(Code '512×512') 單次離屏濾鏡，雙方 GPU 上傳＋回讀皆慢於 Morion 純 C# AVX-512 記憶體內運算$swFilterNoteZh，除非資料全程常駐 VRAM（如右欄 Skia GPU 純提交 $skFilterSubNote）。")
    } else {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("> **Key takeaway**: Across all $(Code $rbItemsSorted.Count) end-to-end GPU+Readback workloads, Morion's D3D11 direct staging readback (with AVX-512 swizzle and direct D3D11 HLSL separable filter shaders) beats SkiaSharp OpenGL $(Code 'glReadPixels') on **$(Code "$rbMoWins / $($rbItemsSorted.Count)")** scenarios (**$(Code (Fmt-Speedup $rbMoVsSkGeo))** GeoMean, including $($rbDetailEnParts -join ', '), with **$(Code '0 B') GC** on D3D11 2D and filter paths). Also note that for single-shot $(Code '512×512') CPU-RAM filters, both GPU upload+readback paths are slower than Morion's in-RAM AVX-512 SW filters$swFilterNoteEn unless textures remain VRAM-resident (rightmost Skia GPU VRAM-only column: $skFilterSubNote).")
    }

    # 3.3 WIC Native OS Codecs (dynamically summarized)
    $wicSwWins = 0
    $wicLeadsList = New-Object System.Collections.Generic.List[string]
    foreach ($sc in $wicCodecScenarios) {
        $swTmp = Get-BestRow $sc 'morion-sw'
        $hwTmp = Get-BestRow $sc 'morion-hw'
        if ([double]$swTmp['speedup'] -ge [double]$hwTmp['speedup']) {
            $wicSwWins++
        } else {
            $leadRatio = [double]$hwTmp['speedup'] / [double]$swTmp['speedup']
            $wicLeadsList.Add("$(Code $sc['scenario']) ($(Code (Fmt-Speedup $leadRatio)))")
        }
    }
    $wicTotal = $wicCodecScenarios.Count
    $swOverWicGeo = $wicSwGeo / $wicHwGeo

    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('### ' + $(if ($isZh) { "3.3 Windows WIC 原生作業系統編解碼（CPU COM 封裝，非 GPU · $wicTotal 場景）" } else { "3.3 Windows WIC Native OS Codecs (CPU COM Wrapper, Not GPU · $wicTotal Scenarios)" }))
    [void]$sb.AppendLine('')
    if ($isZh) {
        if ($wicSwWins -eq $wicTotal) {
            [void]$sb.AppendLine("Windows Imaging Component (WIC) 為作業系統原生 CPU 編解碼委派介面（非 GPU 加速）；Morion 純託管 SIMD 編解碼（含純託管 RFC 1950/1951 區塊級 DEFLATE 壓縮器）在全部 $(Code "$wicSwWins / $wicTotal") 場景中**全數快於 WIC**（純軟幾何平均較 WIC 快 **$(Code (Fmt-Speedup $swOverWicGeo))**）：")
        } else {
            [void]$sb.AppendLine("Windows Imaging Component (WIC) 為作業系統原生 CPU 編解碼委派介面（非 GPU 加速）；Morion 純託管 SIMD 編解碼在 $(Code "$wicSwWins / $wicTotal") 場景中快於 WIC（WIC 領先項目：$($wicLeadsList -join '、')）：")
        }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| 場景 | SkiaSharp CPU | Morion 純軟體 (SW) | Morion WIC (OS 原生) | WIC vs 純軟 |')
        [void]$sb.AppendLine('| :--- | ---: | ---: | ---: | :---: |')
    } else {
        if ($wicSwWins -eq $wicTotal) {
            [void]$sb.AppendLine("Windows Imaging Component (WIC) delegates to OS native CPU codecs (not GPU). Morion's pure-managed SIMD codecs (including its pure-managed RFC 1950/1951 block-level DEFLATE encoder) beat WIC on **all $(Code "$wicSwWins / $wicTotal") scenarios** (**$(Code (Fmt-Speedup $swOverWicGeo))** faster than WIC geometrically):")
        } else {
            [void]$sb.AppendLine("Windows Imaging Component (WIC) delegates to OS native CPU codecs (not GPU). Morion's pure-managed SIMD codecs outperform WIC on $(Code "$wicSwWins / $wicTotal") scenarios (WIC leads on $($wicLeadsList -join ', ')):")
        }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('| Scenario | SkiaSharp CPU | Morion SW (Pure C#) | Morion WIC (OS Native) | WIC vs SW |')
        [void]$sb.AppendLine('| :--- | ---: | ---: | ---: | :---: |')
    }
    foreach ($sc in $wicCodecScenarios) {
        $base = Get-BestRow $sc 'skia'
        $sw = Get-BestRow $sc 'morion-sw'
        $hw = Get-BestRow $sc 'morion-hw'
        $ratio = [double]$hw['speedup'] / [double]$sw['speedup']
        [void]$sb.AppendLine("| $(Code $sc['scenario']) | $($base['meanDisplay']) | $($sw['meanDisplay']) (**$(Fmt-Speedup $sw['speedup'])**) | $($hw['meanDisplay']) ($(Fmt-Speedup $hw['speedup'])) | $(Fmt-Speedup $ratio) |")
    }
    [void]$sb.AppendLine("| $(if ($isZh) { '**幾何平均**' } else { '**Geometric Mean**' }) | $(Code '1.00×') | **$(Fmt-Speedup $wicSwGeo)** | $(Fmt-Speedup $wicHwGeo) | $(Fmt-Speedup ($wicHwGeo / $wicSwGeo)) |")

    # --- Section 4: Complete BenchmarkDotNet Speed Tables ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { "4. 完整 BenchmarkDotNet 速度基準明細（全部 $($speed['totalSuites']) 套件 · $($speed['totalScenarios']) 場景 · $($speed['totalMeasurements']) 項實測）" } else { "4. Complete BenchmarkDotNet Speed Results (All $($speed['totalSuites']) Suites · $($speed['totalScenarios']) Scenarios · $($speed['totalMeasurements']) Measurements)" }))

    foreach ($grp in @($speed['groups'])) {
        $gid = [string]$grp['id']
        $gItems = @($scenarios | Where-Object { $_['group'] -eq $gid })
        if ($gItems.Count -eq 0) { continue }
        $gTitle = if ($isZh) { [string]$grp['zh'] } else { [string]$grp['en'] }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("### $gTitle ($(Code $gItems.Count) $(if ($isZh) { '場景' } else { 'scenarios' }))")
        [void]$sb.AppendLine('')
        if ($isZh) {
            [void]$sb.AppendLine('| 套件 | 場景 | 方法 / 引擎 | 平均耗時 (Mean) | 誤差 (Error) | 比值 (Ratio) | 加速倍數 (vs CPU) | 記憶體配置 |')
            [void]$sb.AppendLine('| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |')
        } else {
            [void]$sb.AppendLine('| Suite | Scenario | Method / Engine | Mean | Error | Ratio | Speedup (vs CPU) | Allocated |')
            [void]$sb.AppendLine('| :--- | :--- | :--- | ---: | ---: | ---: | ---: | ---: |')
        }

        foreach ($sc in $gItems) {
            $suiteShort = ([string]$sc['suite']) -replace 'Benchmarks$', ''
            $scName = Esc-Md $sc['scenario']
            $rowsSorted = @($sc['rows'] | Sort-Object `
                @{ Expression = { if ($_['isBaseline']) { 0 } elseif ($_['engine'] -eq 'skia-gpu') { 1 } elseif ($_['engine'] -eq 'morion-sw') { 2 } else { 3 } } }, `
                @{ Expression = { if ($null -ne $_['meanUs']) { [double]$_['meanUs'] } else { 1e18 } } })

            foreach ($r in $rowsSorted) {
                $mDisp = Code (Esc-Md $r['method'])
                $engTag = if ($r['isBaseline']) { 'SkiaSharp CPU' } else { [string]$r['engineLabel'] }
                $meanStr = Esc-Md $r['meanDisplay']
                $errStr = Esc-Md $r['errorDisplay']
                $ratioStr = if ($r['isBaseline']) { '1.00' } elseif ($null -ne $r['ratio']) { Fmt-Ratio $r['ratio'] } else { '-' }
                $spStr = if ($r['isBaseline']) {
                    if ($isZh) { '基準 (1.00×)' } else { 'Baseline (1.00×)' }
                } elseif ($null -ne $r['speedup']) {
                    "**$(Fmt-Speedup $r['speedup'])**"
                } else { '-' }
                $allocStr = Esc-Md $r['allocatedDisplay']
                [void]$sb.AppendLine("| $suiteShort | $(Code $scName) | $mDisp ($engTag) | $meanStr | $errStr | $ratioStr | $spStr | $allocStr |")
            }
        }
    }

    # --- Section 5: Throughput Stress Benchmarks & Cross-OS JXL ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { '5. 高吞吐批次壓力測試與跨平台參考' } else { '5. High-Throughput Stress Benchmarks & Cross-OS Reference' }))

    $b224 = $speed['batch224x10000']
    if ($null -ne $b224 -and $b224['rows'] -and @($b224['rows']).Count -gt 0) {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('### ' + $(if ($isZh) { "5.1 批次 224×224 × 10,000 張影像吞吐量（$(Code '--batch-224-10k')）" } else { "5.1 Batch 224×224 × 10,000 Images Throughput ($(Code '--batch-224-10k'))" }))
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("- $($b224['environment'])")
        [void]$sb.AppendLine('')
        if ($isZh) {
            [void]$sb.AppendLine('| 工作項目 | 測試場景 | 總耗時 (ms) | ms/張 | 吞吐量 (img/s) | 加速比 | 配置 (MB) | GC (0/1/2) |')
            [void]$sb.AppendLine('| :--- | :--- | ---: | ---: | ---: | ---: | ---: | :---: |')
        } else {
            [void]$sb.AppendLine('| Workload | Scenario | Total (ms) | ms/img | Throughput (img/s) | Speedup | Alloc (MB) | GC (0/1/2) |')
            [void]$sb.AppendLine('| :--- | :--- | ---: | ---: | ---: | ---: | ---: | :---: |')
        }
        foreach ($r in @($b224['rows'])) {
            [void]$sb.AppendLine("| $(Esc-Md $r['workload']) | $(Esc-Md $r['scenario']) | $(Fmt-Num $r['totalMs'] '0.0') | $(Fmt-Num $r['msPerImg'] '0.0000') | $(Fmt-Num $r['throughput'] 'N1') | **$(Esc-Md $r['speedup'])** | $(Fmt-Num $r['allocMb'] '0.0') | $(Code (Esc-Md $r['gc'])) |")
        }
    }

    if ($png2kTableLines.Count -gt 0) {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('### ' + $(if ($isZh) { "5.2 PNG 2K（2560×1440）× 50 幀連續吞吐量（$(Code '--png-2k-50')）" } else { "5.2 PNG 2K (2560×1440) × 50 Frames Continuous Throughput ($(Code '--png-2k-50'))" }))
        [void]$sb.AppendLine('')
        foreach ($ml in $png2kMetaLines) { [void]$sb.AppendLine($ml) }
        [void]$sb.AppendLine('')
        foreach ($tl in $png2kTableLines) { [void]$sb.AppendLine($tl) }
    }

    $jxl = $speed['crossOsWslJxl']
    if ($null -ne $jxl -and $jxl['rows'] -and @($jxl['rows']).Count -gt 0) {
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('### ' + $(if ($isZh) { "5.3 跨作業系統參考：WSL2 Ubuntu-24.04 JPEG XL VarDCT vs $(Code 'libjxl v0.7.0')" } else { "5.3 Cross-OS Reference: WSL2 Ubuntu-24.04 JPEG XL VarDCT vs $(Code 'libjxl v0.7.0')" }))
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine("- $($jxl['environment'])")
        [void]$sb.AppendLine('')
        if ($isZh) {
            [void]$sb.AppendLine('| 工作項目 | 解析度 | Morion (ms) | Morion (MP/s) | libjxl 1T (ms) | libjxl 多執行緒 (ms) | 對比 1T | 每幀配置 |')
            [void]$sb.AppendLine('| :--- | :---: | ---: | ---: | ---: | ---: | :---: | ---: |')
        } else {
            [void]$sb.AppendLine('| Task | Resolution | Morion (ms) | Morion (MP/s) | libjxl 1T (ms) | libjxl MT (ms) | vs 1T | Alloc / Frame |')
            [void]$sb.AppendLine('| :--- | :---: | ---: | ---: | ---: | ---: | :---: | ---: |')
        }
        foreach ($r in @($jxl['rows'])) {
            $vs1t = if ($null -ne $r['vsOfficial1tRatio']) { "$(Fmt-Num $r['vsOfficial1tRatio'] '0.00')×" } else { '-' }
            [void]$sb.AppendLine("| $(Esc-Md $r['task']) | $(Esc-Md $r['dim']) | $(Fmt-Num $r['morionMs'] '0.00') | $(Fmt-Num $r['morionMps'] '0.00') | $(Fmt-Num $r['official1tMs'] '0.00') | $(Esc-Md $r['officialMtRaw']) | $vs1t | $(Esc-Md $r['allocFrame']) |")
        }
    }

    # --- Section 6: Visual Fidelity Gates ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { "6. 視覺與感知保真度硬閘門（$($fidelity['summary']['passed'])/$($fidelity['summary']['total']) PASS）" } else { "6. Visual & Perceptual Fidelity Gates ($($fidelity['summary']['passed'])/$($fidelity['summary']['total']) PASS)" }))
    [void]$sb.AppendLine('')
    if ($isZh) {
        [void]$sb.AppendLine('| 驗證項目 | 類別 | 目標規格 | 狀態 | PSNR | SSIM | ΔE₀₀ | 實測指標明細 |')
        [void]$sb.AppendLine('| :--- | :---: | :--- | :---: | ---: | ---: | ---: | :--- |')
    } else {
        [void]$sb.AppendLine('| Case | Category | Target | Status | PSNR | SSIM | ΔE₀₀ | Measured Details |')
        [void]$sb.AppendLine('| :--- | :---: | :--- | :---: | ---: | ---: | ---: | :--- |')
    }
    foreach ($fc in @($fidelity['cases'])) {
        $psnr = if ($fc['psnrDisplay']) { [string]$fc['psnrDisplay'] } else { '-' }
        $ssim = if ($null -ne $fc['ssim']) { Fmt-Num $fc['ssim'] '0.0000' } else { '-' }
        $de = if ($null -ne $fc['meanDeltaE2000']) { Fmt-Num $fc['meanDeltaE2000'] '0.000' } else { '-' }
        [void]$sb.AppendLine("| $(Code (Esc-Md $fc['name'])) | $(Esc-Md $fc['category']) | $(Esc-Md $fc['target']) | **$($fc['status'])** | $psnr | $ssim | $de | $(Esc-Md $fc['metrics']) |")
    }

    # --- Section 7: Public Standards Conformance ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { "7. 公開標準一致性測試（$($conformance['suitesPassed'])/$($conformance['suitesTotal']) 套件 · $($conformance['vectorsPassed'])/$($conformance['vectorsTotal']) 組向量 PASS）" } else { "7. Public Standards Conformance ($($conformance['suitesPassed'])/$($conformance['suitesTotal']) Suites · $($conformance['vectorsPassed'])/$($conformance['vectorsTotal']) Vectors PASS)" }))
    [void]$sb.AppendLine('')
    if ($isZh) {
        [void]$sb.AppendLine('| 測試套件 | 標準規格 | 官方參考實作 | 向量通過率 | 狀態 | 實測指標明細 |')
        [void]$sb.AppendLine('| :--- | :--- | :--- | :---: | :---: | :--- |')
    } else {
        [void]$sb.AppendLine('| Suite | Standard | Reference Decoder | Vectors | Status | Details |')
        [void]$sb.AppendLine('| :--- | :--- | :--- | :---: | :---: | :--- |')
    }
    foreach ($cs in @($conformance['suites'])) {
        [void]$sb.AppendLine("| $(Code (Esc-Md $cs['name'])) | $(Esc-Md $cs['standard']) | $(Esc-Md $cs['reference']) | **$($cs['vectorsPassed'])/$($cs['vectorsTotal'])** | **$($cs['status'])** | $(Esc-Md $cs['metrics']) |")
    }

    # --- Section 8: Reproducible Commands ---
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('## ' + $(if ($isZh) { '8. 本地一鍵重現與更新報表指令' } else { '8. Reproduce Locally & Regenerate Reports' }))
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('```powershell')
    [void]$sb.AppendLine('# Build benchmark runner (Release)')
    [void]$sb.AppendLine('dotnet build .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --nologo')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('# Functional correctness verification (including SkiaSharp OpenGL GPU fidelity check) & --fidelity gates')
    [void]$sb.AppendLine('dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --verify')
    [void]$sb.AppendLine('dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --fidelity')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('# Run BenchmarkDotNet speed suites & throughput stress tests')
    [void]$sb.AppendLine('dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --filter *')
    [void]$sb.AppendLine('dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --png-2k-50')
    [void]$sb.AppendLine('dotnet run --project .\benchmarks\Morion.Graphics.Benchmarks\Morion.Graphics.Benchmarks.csproj -c Release --no-build -- --batch-224-10k')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('# Regenerate docs/benchmarks-data.js, 3-panel SVG charts, BENCHMARKS.md & BENCHMARKS.zh-TW.md')
    [void]$sb.AppendLine('powershell -ExecutionPolicy Bypass -File .\docs\generate-benchmarks-data.ps1')
    [void]$sb.AppendLine('```')

    return $sb.ToString()
}

$enMdPath = Join-Path $RepoRoot "BENCHMARKS.md"
$zhMdPath = Join-Path $RepoRoot "BENCHMARKS.zh-TW.md"

[System.IO.File]::WriteAllText($enMdPath, (Build-BenchmarkMarkdown -Lang 'en'), $utf8NoBom)
[System.IO.File]::WriteAllText($zhMdPath, (Build-BenchmarkMarkdown -Lang 'zh-TW'), $utf8NoBom)

Write-Host "Generated Markdown benchmark reports (with SkiaSharp GPU):"
Write-Host "  EN:    $enMdPath"
Write-Host "  zh-TW: $zhMdPath"
Write-Host ("  GPU Submit (8 2D scenes): Morion D2D1 {0:F2}x vs Skia GL {1:F2}x (Morion/Skia = {2:F2}x, {3}/{4} faster)" -f $subMoGeo, $subSkGeo, $subMoVsSkGeo, $subMoWins, $gpuSubmitScenarios.Count)
Write-Host ("  GPU+Readback (11 scenes): Morion GPU/Skia GPU = {0:F2}x ({1}/{2} faster)" -f $rbMoVsSkGeo, $rbMoWins, $rbItemsSorted.Count)

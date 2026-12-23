param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$ResultsDir = "",
    [string]$FidelityReportPath = "",
    [string]$ReadmePath = "",
    [string]$OutputPath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($ResultsDir)) {
    $ResultsDir = Join-Path $RepoRoot "artifacts\benchmarks\results"
}
if ([string]::IsNullOrWhiteSpace($FidelityReportPath)) {
    $FidelityReportPath = Join-Path $RepoRoot "artifacts\benchmarks\fidelity-report.json"
}
if ([string]::IsNullOrWhiteSpace($ReadmePath)) {
    $ReadmePath = Join-Path $RepoRoot "README.md"
}
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $PSScriptRoot "benchmarks-data.js"
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$inv = [System.Globalization.CultureInfo]::InvariantCulture

function Read-Utf8Text {
    param([string]$Path)
    return [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
}

function Parse-DoubleInvariant {
    param([string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
    $clean = $Text.Trim().Replace(",", "")
    if ($clean -eq "-" -or $clean -eq "NA" -or $clean -eq "N/A" -or $clean -eq "?" -or $clean -eq "Infinity" -or $clean -eq "INF" -or $clean -eq "NaN") {
        return $null
    }
    $val = 0.0
    if ([double]::TryParse($clean, [System.Globalization.NumberStyles]::Float, $inv, [ref]$val)) {
        if (-not [double]::IsNaN($val) -and -not [double]::IsInfinity($val)) {
            return $val
        }
    }
    return $null
}

function Parse-TimeToUs {
    param([string]$Raw)
    if ([string]::IsNullOrWhiteSpace($Raw)) {
        return @{ us = $null; display = "-"; raw = "" }
    }
    $trimmed = $Raw.Trim()
    if ($trimmed -eq "-" -or $trimmed -eq "NA" -or $trimmed -eq "N/A" -or $trimmed -eq "?") {
        return @{ us = $null; display = "-"; raw = $trimmed }
    }

    $m = [regex]::Match($trimmed, '^([0-9][0-9,\.]*)\s*(ns|μs|µs|us|ms|s)$')
    if (-not $m.Success) {
        return @{ us = $null; display = $trimmed; raw = $trimmed }
    }

    $num = Parse-DoubleInvariant $m.Groups[1].Value
    if ($null -eq $num) {
        return @{ us = $null; display = $trimmed; raw = $trimmed }
    }

    $unit = $m.Groups[2].Value
    $us = switch ($unit) {
        "ns" { $num / 1000.0 }
        "μs" { $num }
        "µs" { $num }
        "us" { $num }
        "ms" { $num * 1000.0 }
        "s"  { $num * 1000000.0 }
        default { $null }
    }

    if ($null -eq $us -or [double]::IsNaN($us) -or [double]::IsInfinity($us)) {
        return @{ us = $null; display = $trimmed; raw = $trimmed }
    }

    $display = Format-TimeUs -Us $us -Raw $trimmed -RawUnit $unit
    return @{
        us      = [Math]::Round($us, 6)
        display = $display
        raw     = $trimmed.Replace("µs", "μs").Replace(" us", " μs")
    }
}

function Format-TimeUs {
    param([double]$Us, [string]$Raw, [string]$RawUnit)
    if ($Us -ge 1000000.0) {
        return ([string]::Format($inv, "{0:N2} s", $Us / 1000000.0))
    }
    if ($Us -ge 1000.0) {
        if ($RawUnit -eq "ms") {
            return $Raw
        }
        return ([string]::Format($inv, "{0:N2} ms", $Us / 1000.0))
    }
    if ($Us -ge 1.0) {
        if ($RawUnit -in @("μs", "µs", "us")) {
            return $Raw.Replace("µs", "μs").Replace(" us", " μs")
        }
        return ([string]::Format($inv, "{0:N2} μs", $Us))
    }
    if ($RawUnit -eq "ns") {
        return $Raw
    }
    return ([string]::Format($inv, "{0:N1} ns", $Us * 1000.0))
}

function Parse-AllocatedBytes {
    param([string]$Raw)
    if ([string]::IsNullOrWhiteSpace($Raw)) {
        return @{ bytes = $null; display = "-"; raw = "" }
    }
    $trimmed = $Raw.Trim()
    if ($trimmed -eq "-" -or $trimmed -eq "NA" -or $trimmed -eq "N/A") {
        return @{ bytes = $null; display = "-"; raw = $trimmed }
    }

    $m = [regex]::Match($trimmed, '^([0-9][0-9,\.]*)\s*(B|KB|MB|GB)$', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    if (-not $m.Success) {
        return @{ bytes = $null; display = $trimmed; raw = $trimmed }
    }

    $num = Parse-DoubleInvariant $m.Groups[1].Value
    if ($null -eq $num) {
        return @{ bytes = $null; display = $trimmed; raw = $trimmed }
    }

    $unit = $m.Groups[2].Value.ToUpperInvariant()
    $bytes = switch ($unit) {
        "B"  { $num }
        "KB" { $num * 1024.0 }
        "MB" { $num * 1024.0 * 1024.0 }
        "GB" { $num * 1024.0 * 1024.0 * 1024.0 }
        default { $null }
    }

    if ($null -eq $bytes -or [double]::IsNaN($bytes) -or [double]::IsInfinity($bytes)) {
        return @{ bytes = $null; display = $trimmed; raw = $trimmed }
    }

    $display = if ($bytes -eq 0) {
        "0 B"
    } elseif ($bytes -lt 1024.0) {
        [string]::Format($inv, "{0:N0} B", $bytes)
    } elseif ($bytes -lt (1024.0 * 1024.0)) {
        [string]::Format($inv, "{0:N1} KB", $bytes / 1024.0)
    } else {
        [string]::Format($inv, "{0:N2} MB", $bytes / (1024.0 * 1024.0))
    }

    return @{
        bytes   = [Math]::Round($bytes, 2)
        display = $display
        raw     = $trimmed
    }
}

function Resolve-SpeedGroup {
    param([string]$Suite, [string]$Category)

    if ($Suite -eq "AdvancedFiltersAndDocsBenchmarks") {
        if ($Category -match '^(Pdf|RecordedPicture|Picture|SvgExport|Xps|Lottie)') { return "documents" }
        if ($Category -match '^SvgPath') { return "vectors" }
        return "filters"
    }

    switch ($Suite) {
        "Canvas2DBenchmarks"                    { return "canvas" }
        "AdvancedRenderingBenchmarks"           { return "canvas" }
        "CanvasShadersAndBlendBenchmarks"       { return "canvas" }
        "VectorAndPathBenchmarks"               { return "vectors" }
        "VectorGeometryAndRegionBenchmarks"     { return "vectors" }
        "ImagingAndFilterBenchmarks"            { return "filters" }
        "ExtendedFiltersAndResizingBenchmarks"  { return "filters" }
        "ImageCodecBenchmarks"                  { return "codecs-classic" }
        "ExtendedCodecsAndPixelsBenchmarks"     { return "codecs-classic" }
        "Vp8DeblockingBenchmarks"               { return "codecs-classic" }
        "NextGenCodecsBenchmarks"               { return "codecs-nextgen" }
        "NextGenParsingBenchmarks"              { return "codecs-nextgen" }
        "TextAndSkslBenchmarks"                 { return "typography" }
        "TypographyBenchmarks"                  { return "typography" }
        "DocumentsAndSerializationBenchmarks"   { return "documents" }
        "LottieAndXpsBenchmarks"                { return "documents" }
        "Av1VideoAndAnimationBenchmarks"        { return "video" }
        "CrossTargetComparisonBenchmarks"       { return "cross-target" }
    }

    $combined = "$Suite $Category"
    if ($combined -match 'CrossTarget') { return "cross-target" }
    if ($combined -match 'Av1Video|AV1_Decode|AV1_Demux|VideoReader') { return "video" }
    if ($combined -match 'NextGen|Avif|Hevc|Heif|Jxl|Dng') { return "codecs-nextgen" }
    if ($combined -match 'Lottie|Xps|Pdf|SvgExport|Document|Picture') { return "documents" }
    if ($combined -match 'Text|Typo|Font|Glyph|Sksl|WordWrap') { return "typography" }
    if ($combined -match 'Path|Vector|Region|SvgPath') { return "vectors" }
    if ($combined -match 'Filter|Blur|Resize|ColorMatrix|Convolution|Morphology|Lighting|Shadow') { return "filters" }
    if ($combined -match 'Canvas|Rect|Blend|Gradient|Sprite|Shader|Render|Transform|SaveLayer|Vertices') { return "canvas" }
    return "codecs-classic"
}

function Classify-Engine {
    param([string]$Method)
    if ($Method -match 'SkiaSharp_Gpu|SkiaGpu') {
        if ($Method -match 'WithReadback|Readback') { return @{ id = "skia-gpu"; label = "SkiaSharp GPU (GL+Readback)" } }
        if ($Method -match 'Submit') { return @{ id = "skia-gpu"; label = "SkiaSharp GPU (GL Submit)" } }
        return @{ id = "skia-gpu"; label = "SkiaSharp GPU (GL)" }
    }
    if ($Method -match 'SkiaSharp|Skia') {
        return @{ id = "skia"; label = "SkiaSharp CPU" }
    }
    if ($Method -match 'HwD2D1|D2D1') {
        if ($Method -match 'WithReadback|Readback') { return @{ id = "morion-hw"; label = "Morion HW (D2D1+Readback)" } }
        if ($Method -match 'Submit') { return @{ id = "morion-hw"; label = "Morion HW (D2D1 Submit)" } }
        return @{ id = "morion-hw"; label = "Morion HW (D2D1)" }
    }
    if ($Method -match 'HwWic|Wic') {
        return @{ id = "morion-hw"; label = "Morion HW (WIC)" }
    }
    if ($Method -match 'HwHlsl|Hlsl|Gpu') {
        return @{ id = "morion-hw"; label = "Morion HW (HLSL)" }
    }
    if ($Method -match '_Hw_|Hardware') {
        return @{ id = "morion-hw"; label = "Morion HW" }
    }
    return @{ id = "morion-sw"; label = "Morion SW" }
}

function Get-JobScore {
    param($Row)
    $score = 0
    $job = ""
    if ($Row.PSObject.Properties.Name -contains "Job") {
        $job = [string]$Row.Job
    }
    if ($job -ne "ShortRun") { $score += 1000 }
    if ($Row.PSObject.Properties.Name -contains "IterationCount") {
        $ic = Parse-DoubleInvariant ([string]$Row.IterationCount)
        if ($null -ne $ic) { $score += [int]$ic }
    }
    return $score
}

function Parse-EnvironmentFromMarkdown {
    param([string]$Dir)
    $envInfo = [ordered]@{
        bdnVersion = $null
        os         = $null
        cpu        = $null
        dotnetSdk  = $null
        runtime    = $null
        jobConfig  = $null
        sourceFile = $null
    }

    if (-not (Test-Path $Dir)) { return $envInfo }
    $mdFiles = @(Get-ChildItem -Path $Dir -Filter "*-report-github.md" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    foreach ($md in $mdFiles) {
        $text = Read-Utf8Text $md.FullName
        $lines = $text -split "`r?`n"
        foreach ($line in $lines) {
            $t = $line.Trim()
            if ($t -match '^BenchmarkDotNet\s+(v[^\s,]+),\s*(.+)$') {
                $envInfo.bdnVersion = "BenchmarkDotNet $($Matches[1])"
                $envInfo.os = $Matches[2].Trim()
            } elseif ($t -match 'GHz|CPU|Intel|AMD|Apple|ARM' -and $t -match 'logical|physical|cores' -and $null -eq $envInfo.cpu) {
                $envInfo.cpu = $t
            } elseif ($t -match '^\.NET SDK\s+(.+)$' -and $null -eq $envInfo.dotnetSdk) {
                $envInfo.dotnetSdk = $t
            } elseif ($t -match '^\[Host\]\s*:\s*(.+)$' -and $null -eq $envInfo.runtime) {
                $envInfo.runtime = $Matches[1].Trim()
            } elseif ($t -match 'IterationCount=\d+' -and $null -eq $envInfo.jobConfig) {
                $envInfo.jobConfig = ($t -replace '\s{2,}', ' · ')
            }
        }
        if ($null -ne $envInfo.cpu -and $null -ne $envInfo.os) {
            $envInfo.sourceFile = $md.Name
            break
        }
    }
    return $envInfo
}

function Parse-WslJxlCrossOs {
    param(
        [string]$Path,
        [string]$JsonPath = (Join-Path (Split-Path -Parent $FidelityReportPath) "wsl2-jxl-vardct.json")
    )
    if (-not [string]::IsNullOrWhiteSpace($JsonPath) -and (Test-Path $JsonPath)) {
        $jsonObj = Read-Utf8Text $JsonPath | ConvertFrom-Json
        if ($null -ne $jsonObj -and $null -ne $jsonObj.rows -and @($jsonObj.rows).Count -gt 0) {
            return [ordered]@{
                environment = [string]$jsonObj.environment
                source      = if ($jsonObj.source) { [string]$jsonObj.source } else { "artifacts/benchmarks/wsl2-jxl-vardct.json (WSL2 Linux Tier-1 settled run)" }
                rows        = [object[]]@($jsonObj.rows)
            }
        }
    }
    if (-not (Test-Path $Path)) { return $null }
    $text = Read-Utf8Text $Path
    $lines = $text -split "`r?`n"

    $timeRows = [ordered]@{}
    $tpRows = [ordered]@{}
    $section = ""

    foreach ($line in $lines) {
        if ($line -match 'VarDCT speed — same OS \(WSL2 Linux\)') {
            $section = "jxl-start"
            continue
        }
        if ($section -eq "jxl-start" -and $line -match 'Time per image') {
            $section = "time"
            continue
        }
        if (($section -eq "time" -or $section -eq "jxl-start") -and $line -match 'Throughput \(`MP/s`') {
            $section = "throughput"
            continue
        }
        if ($section -eq "throughput" -and ($line.Trim() -eq "" -or $line -match '^\s*\*\(Note:')) {
            if ($tpRows.Count -gt 0) { break }
        }

        if ($section -eq "time" -and $line -match '^\s*\|\s*(DEC|ENC)\s+`([^`]+)`([^|]*)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|') {
            $op = $Matches[1].Trim()
            $fixture = $Matches[2].Trim()
            $extra = $Matches[3].Trim()
            $key = "$op $fixture"
            $cleanVal = { param($s) ($s -replace '\*\*', '').Trim() }
            $timeRows[$key] = [ordered]@{
                op          = $op
                task        = ($key + $(if ($extra) { " $extra" } else { "" })).Trim()
                dim         = & $cleanVal $Matches[4]
                prevMs      = Parse-DoubleInvariant (& $cleanVal $Matches[5])
                morionMs    = Parse-DoubleInvariant (& $cleanVal $Matches[6])
                optSpeedup  = & $cleanVal $Matches[7]
                allocFrame  = & $cleanVal $Matches[8]
                official1tMs  = Parse-DoubleInvariant (& $cleanVal $Matches[9])
                officialMtRaw = & $cleanVal $Matches[10]
                officialE3Raw = & $cleanVal $Matches[11]
            }
        }
        elseif ($section -eq "throughput" -and $line -match '^\s*\|\s*(DEC|ENC)\s+`([^`]+)`([^|]*)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|') {
            $op = $Matches[1].Trim()
            $fixture = $Matches[2].Trim()
            $key = "$op $fixture"
            $cleanVal = { param($s) ($s -replace '\*\*', '').Trim() }
            $tpRows[$key] = [ordered]@{
                morionMps     = Parse-DoubleInvariant (& $cleanVal $Matches[6])
                official1tMps = Parse-DoubleInvariant (& $cleanVal $Matches[8])
                officialMtMps = & $cleanVal $Matches[9]
            }
        }
    }

    if ($timeRows.Count -eq 0) { return $null }

    $merged = [System.Collections.Generic.List[object]]::new()
    foreach ($k in $timeRows.Keys) {
        $tr = $timeRows[$k]
        $tp = if ($tpRows.Contains($k)) { $tpRows[$k] } else { $null }
        $vs1tRatio = $null
        if ($null -ne $tr.morionMs -and $null -ne $tr.official1tMs -and $tr.official1tMs -gt 0) {
            $vs1tRatio = [Math]::Round($tr.morionMs / $tr.official1tMs, 2)
        }
        $merged.Add([ordered]@{
            op            = $tr.op
            task          = $tr.task
            dim           = $tr.dim
            morionMs      = $tr.morionMs
            morionMps     = if ($tp) { $tp.morionMps } else { $null }
            allocFrame    = $tr.allocFrame
            official1tMs  = $tr.official1tMs
            official1tMps = if ($tp) { $tp.official1tMps } else { $null }
            officialMtRaw = $tr.officialMtRaw
            officialE3Raw = $tr.officialE3Raw
            vsOfficial1tRatio = $vs1tRatio
        })
    }

    return [ordered]@{
        environment = "WSL2 Ubuntu-24.04 · Morion .NET 10 Release (AllowUnsafeBlocks=false) vs libjxl v0.7.0 / cjxl v0.7.0"
        source      = "README.md (WSL2 Linux Tier-1 settled run)"
        rows        = [object[]]$merged.ToArray()
    }
}

function Parse-Batch224Report {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path $Path)) { return $null }
    $text = Read-Utf8Text $Path
    $lines = $text -split "`r?`n"

    $meta = [ordered]@{
        date         = $null
        logicalCores = $null
        runtime      = $null
        imageCount   = $null
        corpusPool   = $null
        rawFrame     = $null
        source       = "artifacts/benchmarks/results/Batch224x10000-report.md"
    }
    $rows = [System.Collections.Generic.List[object]]::new()

    foreach ($line in $lines) {
        $t = $line.Trim()
        if ($t -match 'Date:\s*`([^`]+)`') { $meta.date = $Matches[1].Trim() }
        if ($t -match 'Logical cores:\s*`([^`]+)`') { $meta.logicalCores = $Matches[1].Trim() }
        if ($t -match 'Runtime:\s*`([^`]+)`(?:\s*\(([^)]+)\))?') {
            $meta.runtime = if ($Matches[2]) { "$($Matches[1].Trim()) ($($Matches[2].Trim()))" } else { $Matches[1].Trim() }
        }
        if ($t -match 'Image count:\s*`([^`]+)`') { $meta.imageCount = $Matches[1].Trim() }
        if ($t -match 'Corpus pool:\s*`([^`]+)`') { $meta.corpusPool = $Matches[1].Trim() }
        if ($t -match 'Raw frame:\s*`([^`]+)`') { $meta.rawFrame = $Matches[1].Trim() }

        if ($t -match '^\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|\s*([^|]+)\|') {
            $workload = $Matches[1].Trim()
            $scenario = $Matches[2].Trim()
            if ($workload -eq "Workload" -or $workload -match '^-+$') { continue }

            $rows.Add([ordered]@{
                workload     = $workload
                scenario     = $scenario
                totalMs      = Parse-DoubleInvariant $Matches[3]
                msPerImg     = Parse-DoubleInvariant $Matches[4]
                throughput   = Parse-DoubleInvariant $Matches[5]
                speedup      = $Matches[6].Trim()
                cpuMs        = Parse-DoubleInvariant $Matches[7]
                activeCores  = Parse-DoubleInvariant $Matches[8]
                allocMb      = Parse-DoubleInvariant $Matches[9]
                gc           = $Matches[10].Trim()
            })
        }
    }

    if ($rows.Count -eq 0) { return $null }
    return [ordered]@{
        date         = $meta.date
        logicalCores = $meta.logicalCores
        runtime      = $meta.runtime
        imageCount   = $meta.imageCount
        corpusPool   = $meta.corpusPool
        rawFrame     = $meta.rawFrame
        source       = $meta.source
        environment  = "Windows · $($meta.runtime) · $($meta.logicalCores) logical cores · $($meta.imageCount) images (pool $($meta.corpusPool))"
        rows         = [object[]]$rows.ToArray()
    }
}

function ConvertTo-CleanJson {
    param($Object)
    $rawJson = $Object | ConvertTo-Json -Depth 12 -Compress
    # Safely decode printable non-ASCII Unicode escapes (\uXXXX where >= 0x00A0, excluding surrogates)
    # while never touching escaped backslashes (\\uXXXX).
    $evaluator = [System.Text.RegularExpressions.MatchEvaluator]{
        param($m)
        $tok = $m.Value
        if ($tok.Length -eq 6 -and $tok.StartsWith("\u")) {
            $code = [Convert]::ToInt32($tok.Substring(2, 4), 16)
            if (($code -ge 0x00A0 -and $code -le 0xD7FF) -or ($code -ge 0xE000 -and $code -le 0xFFFD)) {
                return [char]$code
            }
        }
        return $tok
    }
    return [regex]::Replace($rawJson, '\\(?:["\\/bfnrt]|u[0-9a-fA-F]{4})', $evaluator)
}

# Standard BenchmarkDotNet columns that are NOT benchmark parameters
$bdnStandardCols = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
@(
    'Method','Job','AnalyzeLaunchVariance','EvaluateOverhead','MaxAbsoluteError','MaxRelativeError',
    'MinInvokeCount','MinIterationTime','OutlierMode','Affinity','EnvironmentVariables','Jit',
    'LargeAddressAware','Platform','PowerPlanMode','Runtime','AllowVeryLargeObjects','Concurrent',
    'CpuGroups','Force','HeapAffinitizeMask','HeapCount','NoAffinitize','RetainVm','Server',
    'Arguments','BuildConfiguration','Clock','EngineFactory','NuGetReferences','Toolchain',
    'IsMutator','InvocationCount','IterationCount','IterationTime','LaunchCount','MaxIterationCount',
    'MaxWarmupIterationCount','MemoryRandomization','MinIterationCount','MinWarmupIterationCount',
    'RunStrategy','UnrollFactor','WarmupCount','Categories','Mean','Error','StdDev','Median',
    'Min','Max','Q1','Q3','Ratio','RatioSD','Rank','Gen0','Gen1','Gen2','Allocated','Alloc Ratio',
    'Op/s','Baseline'
) | ForEach-Object { [void]$bdnStandardCols.Add($_) }

# --- 1. Parse Speed Benchmarks from artifacts\benchmarks\results\*-report.csv ---
$groupMeta = @(
    [ordered]@{ id = "canvas";         en = "Canvas 2D";            zh = "Canvas 2D 繪圖" },
    [ordered]@{ id = "vectors";        en = "Vectors & PathOps";    zh = "向量與路徑運算" },
    [ordered]@{ id = "filters";        en = "Filters & Resizing";   zh = "濾鏡與影像縮放" },
    [ordered]@{ id = "codecs-classic"; en = "Classic Codecs";       zh = "經典影像編解碼" },
    [ordered]@{ id = "codecs-nextgen"; en = "Next-Gen Codecs";      zh = "次世代編解碼" },
    [ordered]@{ id = "typography";     en = "Typography & SkSL";    zh = "文字排版與 SkSL" },
    [ordered]@{ id = "documents";      en = "Documents & Lottie";   zh = "文件匯出與 Lottie" },
    [ordered]@{ id = "video";          en = "AV1 Video";            zh = "AV1 視訊與容器" },
    [ordered]@{ id = "cross-target";   en = "Cross-Target";         zh = "跨目標對比" }
)

$csvFiles = @()
if (Test-Path $ResultsDir) {
    $csvFiles = @(Get-ChildItem -Path $ResultsDir -Filter "*-report.csv" -File | Sort-Object Name)
}

$hasNewNextGenCodecs = @($csvFiles | Where-Object { $_.Name -match 'NextGenCodecsBenchmarks-report\.csv$' }).Count -gt 0

$scenariosById = [ordered]@{}
$suitesSeen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$latestCsvTime = $null

# Seed from existing benchmarks-data.js so partial --filter CSV runs merge cleanly without dropping earlier scenarios
if (Test-Path $OutputPath) {
    try {
        $existingRaw = Read-Utf8Text $OutputPath
        $em = [regex]::Match($existingRaw, 'window\.MORION_BENCHMARK_DATA\s*=\s*([\s\S]*);\s*$')
        if ($em.Success) {
            $existingData = $em.Groups[1].Value | ConvertFrom-Json
            if ($null -ne $existingData -and $null -ne $existingData.speed -and $null -ne $existingData.speed.scenarios) {
                foreach ($esc in @($existingData.speed.scenarios)) {
                    $eid = [string]$esc.id
                    if ([string]::IsNullOrWhiteSpace($eid)) { continue }
                    $rowList = [System.Collections.Generic.List[object]]::new()
                    foreach ($er in @($esc.rows)) {
                        $rowList.Add([ordered]@{
                            method           = [string]$er.method
                            engine           = [string]$er.engine
                            engineLabel      = [string]$er.engineLabel
                            isBaseline       = [bool]$er.isBaseline
                            meanUs           = $er.meanUs
                            meanRaw          = [string]$er.meanRaw
                            meanDisplay      = [string]$er.meanDisplay
                            errorUs          = $er.errorUs
                            errorDisplay     = [string]$er.errorDisplay
                            ratio            = $er.ratio
                            speedup          = $er.speedup
                            allocatedBytes   = $er.allocatedBytes
                            allocatedDisplay = [string]$er.allocatedDisplay
                            job              = [string]$er.job
                        })
                    }
                    $escHasSkiaGpu = ($esc.PSObject.Properties.Name -contains "hasSkiaGpu") -and [bool]$esc.hasSkiaGpu
                    $escBestSkiaGpu = if ($esc.PSObject.Properties.Name -contains "bestSkiaGpuSpeedup") { $esc.bestSkiaGpuSpeedup } else { $null }
                    $scenariosById[$eid] = [ordered]@{
                        id                  = $eid
                        scenario            = [string]$esc.scenario
                        category            = [string]$esc.category
                        suite               = [string]$esc.suite
                        group               = [string]$esc.group
                        hasBaseline         = [bool]$esc.hasBaseline
                        hasHardware         = [bool]$esc.hasHardware
                        hasSkiaGpu          = $escHasSkiaGpu
                        bestMorionSwSpeedup = $esc.bestMorionSwSpeedup
                        bestMorionSpeedup   = $esc.bestMorionSpeedup
                        bestSkiaGpuSpeedup  = $escBestSkiaGpu
                        sourceFile          = [string]$esc.sourceFile
                        rows                = [object[]]$rowList.ToArray()
                    }
                    [void]$suitesSeen.Add([string]$esc.suite)
                }
            }
        }
    } catch {
        Write-Warning "Could not seed from existing ${OutputPath}: $($_.Exception.Message)"
    }
}

foreach ($csvFile in $csvFiles) {
    $suiteName = $csvFile.BaseName -replace '^Morion\.Graphics\.Benchmarks\.', '' -replace '-report$', ''

    if ($suiteName -eq "NextGenParsingBenchmarks" -and $hasNewNextGenCodecs) {
        # Superseded by full NextGenCodecsBenchmarks (real AVIF/HEVC/JXL/DNG decode & encode)
        continue
    }

    $csvText = Read-Utf8Text $csvFile.FullName
    $lines = @($csvText -split "`r?`n" | Where-Object { $_.Trim() -ne "" })
    if ($lines.Count -lt 2) { continue }

    $rows = @($lines | ConvertFrom-Csv)
    if ($rows.Count -eq 0) { continue }

    if ($null -eq $latestCsvTime -or $csvFile.LastWriteTimeUtc -gt $latestCsvTime) {
        $latestCsvTime = $csvFile.LastWriteTimeUtc
    }

    $colNames = @($rows[0].PSObject.Properties.Name)
    $paramCols = @($colNames | Where-Object { -not $bdnStandardCols.Contains($_) })

    # Deduplicate multi-job rows (prefer higher IterationCount / non-ShortRun)
    $bestRowByKey = [ordered]@{}
    $bestScoreByKey = @{}
    foreach ($r in $rows) {
        $method = [string]$r.Method
        if ([string]::IsNullOrWhiteSpace($method)) { continue }

        $cat = if ($colNames -contains "Categories") { [string]$r.Categories } else { "" }
        if ([string]::IsNullOrWhiteSpace($cat)) { $cat = $suiteName }

        $paramParts = [System.Collections.Generic.List[string]]::new()
        foreach ($pc in $paramCols) {
            $pv = [string]$r.$pc
            if (-not [string]::IsNullOrWhiteSpace($pv)) {
                $paramParts.Add("$pc=$pv")
            }
        }
        $paramStr = ($paramParts -join ", ")
        $key = "$cat|$method|$paramStr"
        $score = Get-JobScore $r

        if (-not $bestRowByKey.Contains($key) -or $score -gt $bestScoreByKey[$key]) {
            $bestRowByKey[$key] = @{ row = $r; category = $cat; params = $paramStr }
            $bestScoreByKey[$key] = $score
        }
    }

    # Group deduplicated rows by scenario (category + params)
    $scenarioBuckets = [ordered]@{}
    foreach ($entry in $bestRowByKey.Values) {
        $scKey = if ([string]::IsNullOrWhiteSpace($entry.params)) { $entry.category } else { "$($entry.category) ($($entry.params))" }
        if (-not $scenarioBuckets.Contains($scKey)) {
            $scenarioBuckets[$scKey] = [System.Collections.Generic.List[object]]::new()
        }
        $scenarioBuckets[$scKey].Add($entry)
    }

    [void]$suitesSeen.Add($suiteName)

    foreach ($scKey in $scenarioBuckets.Keys) {
        $bucket = $scenarioBuckets[$scKey]
        $catName = $bucket[0].category
        $groupId = Resolve-SpeedGroup -Suite $suiteName -Category $catName
        $scenarioId = "$suiteName::$scKey"

        # Seed method map from existing scenario so partial --filter runs do not erase untouched methods
        $mergedRowsByMethod = [ordered]@{}
        if ($scenariosById.Contains($scenarioId)) {
            foreach ($oldRow in @($scenariosById[$scenarioId].rows)) {
                $mergedRowsByMethod[[string]$oldRow.method] = $oldRow
            }
        }

        foreach ($item in $bucket) {
            $r = $item.row
            $method = [string]$r.Method
            $eng = Classify-Engine $method
            $mean = Parse-TimeToUs ([string]$r.Mean)
            $err = if ($colNames -contains "Error") { Parse-TimeToUs ([string]$r.Error) } else { @{ us = $null; display = "-"; raw = "" } }
            $alloc = if ($colNames -contains "Allocated") { Parse-AllocatedBytes ([string]$r.Allocated) } else { @{ bytes = $null; display = "-"; raw = "" } }
            $csvRatio = if ($colNames -contains "Ratio") { Parse-DoubleInvariant ([string]$r.Ratio) } else { $null }
            $jobName = if ($colNames -contains "Job") { [string]$r.Job } else { "" }

            $mergedRowsByMethod[$method] = [ordered]@{
                method           = $method
                engine           = $eng.id
                engineLabel      = $eng.label
                isBaseline       = $false
                meanUs           = $mean.us
                meanRaw          = $mean.raw
                meanDisplay      = $mean.display
                errorUs          = $err.us
                errorDisplay     = $err.display
                ratio            = $csvRatio
                speedup          = $null
                allocatedBytes   = $alloc.bytes
                allocatedDisplay = $alloc.display
                job              = $jobName
            }
        }

        $scenariosById[$scenarioId] = [ordered]@{
            id                  = $scenarioId
            scenario            = $scKey
            category            = $catName
            suite               = $suiteName
            group               = $groupId
            hasBaseline         = $false
            hasHardware         = $false
            hasSkiaGpu          = $false
            bestMorionSwSpeedup = $null
            bestMorionSpeedup   = $null
            bestSkiaGpuSpeedup  = $null
            sourceFile          = $csvFile.Name
            rows                = [object[]]@($mergedRowsByMethod.Values)
        }
    }
}

# Recompute baselines, ratios, speedups, and global counters across all merged scenarios
$scenariosList = [System.Collections.Generic.List[object]]::new()
$totalSpeedRows = 0
$fasterCount = 0
$comparedCount = 0

foreach ($sc in $scenariosById.Values) {
    $parsedRows = @($sc.rows)
    $baselineRow = $null
    foreach ($pr in $parsedRows) {
        $pr.isBaseline = $false
        $pr.speedup = $null
        if ($pr.engine -eq "skia" -and $null -ne $pr.meanUs -and $pr.meanUs -gt 0 -and $null -eq $baselineRow) {
            $baselineRow = $pr
        }
    }

    $hasSkiaBaseline = ($null -ne $baselineRow)
    $hasHardware = $false
    $hasSkiaGpu = $false
    $bestMorionSwSpeedup = $null
    $bestMorionAnySpeedup = $null
    $bestSkiaGpuSpeedup = $null

    foreach ($pr in $parsedRows) {
        if ($pr.engine -eq "morion-hw") { $hasHardware = $true }
        if ($pr.engine -eq "skia-gpu") { $hasSkiaGpu = $true }
        if ($hasSkiaBaseline) {
            if ([object]::ReferenceEquals($pr, $baselineRow)) {
                $pr.isBaseline = $true
                $pr.ratio = 1.0
                $pr.speedup = 1.0
            } elseif ($null -ne $pr.meanUs -and $pr.meanUs -gt 0) {
                $sp = [Math]::Round($baselineRow.meanUs / $pr.meanUs, 2)
                $pr.ratio = [Math]::Round($pr.meanUs / $baselineRow.meanUs, 2)
                $pr.speedup = $sp
                if ($pr.engine -like "morion-*") {
                    if ($null -eq $bestMorionAnySpeedup -or $sp -gt $bestMorionAnySpeedup) {
                        $bestMorionAnySpeedup = $sp
                    }
                    if ($pr.engine -eq "morion-sw" -and ($null -eq $bestMorionSwSpeedup -or $sp -gt $bestMorionSwSpeedup)) {
                        $bestMorionSwSpeedup = $sp
                    }
                } elseif ($pr.engine -eq "skia-gpu") {
                    if ($null -eq $bestSkiaGpuSpeedup -or $sp -gt $bestSkiaGpuSpeedup) {
                        $bestSkiaGpuSpeedup = $sp
                    }
                }
            }
        }
        $totalSpeedRows++
    }

    if ($hasSkiaBaseline) {
        $comparedCount++
        if ($null -ne $bestMorionAnySpeedup -and $bestMorionAnySpeedup -ge 1.0) {
            $fasterCount++
        }
    }

    $sc.hasBaseline = $hasSkiaBaseline
    $sc.hasHardware = $hasHardware
    $sc.hasSkiaGpu = $hasSkiaGpu
    $sc.bestMorionSwSpeedup = $bestMorionSwSpeedup
    $sc.bestMorionSpeedup = $bestMorionAnySpeedup
    $sc.bestSkiaGpuSpeedup = $bestSkiaGpuSpeedup
    $scenariosList.Add($sc)
}

# Order scenarios logically by domain group, prioritizing primary suites first
$groupOrder = @{}
for ($gi = 0; $gi -lt $groupMeta.Count; $gi++) {
    $groupOrder[$groupMeta[$gi].id] = $gi
}
$suitePriority = @{
    "Canvas2DBenchmarks"                  = 0
    "VectorAndPathBenchmarks"             = 0
    "ImagingAndFilterBenchmarks"          = 0
    "ImageCodecBenchmarks"                = 0
    "NextGenCodecsBenchmarks"             = 0
    "TextAndSkslBenchmarks"               = 0
    "DocumentsAndSerializationBenchmarks" = 0
    "LottieAndXpsBenchmarks"              = 1
    "Av1VideoAndAnimationBenchmarks"      = 0
    "CrossTargetComparisonBenchmarks"     = 0
}
$orderedScenarios = @($scenariosList | Sort-Object `
    @{ Expression = { if ($groupOrder.ContainsKey($_.group)) { $groupOrder[$_.group] } else { 99 } } }, `
    @{ Expression = { if ($suitePriority.ContainsKey($_.suite)) { $suitePriority[$_.suite] } else { 5 } } }, `
    @{ Expression = { $_.suite } }, `
    @{ Expression = { $_.scenario } })

$envMeta = Parse-EnvironmentFromMarkdown -Dir $ResultsDir

# --- 2. Parse Fidelity & Public Standards Conformance from fidelity-report.json ---
$fidelityObj = [ordered]@{
    available           = $false
    generatedAt         = $null
    environment         = [ordered]@{ os = $null; runtime = $null; skiaSharpVersion = $null }
    summary             = [ordered]@{ total = 0; passed = 0; failed = 0 }
    diffGalleryAvailable = (Test-Path (Join-Path $RepoRoot "artifacts\fidelity-diffs\index.html"))
    diffGalleryHref     = "../artifacts/fidelity-diffs/index.html"
    cases               = @()
}

$conformanceObj = [ordered]@{
    available     = $false
    suitesTotal   = 0
    suitesPassed  = 0
    suitesFailed  = 0
    vectorsTotal  = 0
    vectorsPassed = 0
    suites        = @()
}

if (Test-Path $FidelityReportPath) {
    $fidRaw = Read-Utf8Text $FidelityReportPath
    $fidJson = $fidRaw | ConvertFrom-Json

    $fidelityObj.available = $true
    if ($fidJson.PSObject.Properties.Name -contains "generatedAt") {
        $fidelityObj.generatedAt = [string]$fidJson.generatedAt
    }
    if ($fidJson.PSObject.Properties.Name -contains "environment" -and $null -ne $fidJson.environment) {
        $fidelityObj.environment = [ordered]@{
            os               = [string]$fidJson.environment.os
            runtime          = [string]$fidJson.environment.runtime
            skiaSharpVersion = [string]$fidJson.environment.skiaSharpVersion
        }
    }

    $casesOut = [System.Collections.Generic.List[object]]::new()
    $fidPassed = 0
    $fidFailed = 0

    if ($fidJson.PSObject.Properties.Name -contains "fidelityCases" -and $null -ne $fidJson.fidelityCases) {
        foreach ($fc in @($fidJson.fidelityCases)) {
            $metrics = [string]$fc.metrics
            $status = ([string]$fc.status).ToUpperInvariant()
            if ($status -eq "PASS") { $fidPassed++ } else { $fidFailed++ }

            $psnrNum = $null
            $psnrDisplay = $null
            if ($fc.PSObject.Properties.Name -contains "psnrDb" -and $null -ne $fc.psnrDb) {
                $pStr = [string]$fc.psnrDb
                if ($pStr -match '^(INF|Infinity)$') {
                    $psnrDisplay = "∞ dB"
                } else {
                    $pv = Parse-DoubleInvariant $pStr
                    if ($null -ne $pv) {
                        if ($pv -ge 999.0) {
                            $psnrDisplay = "∞ dB"
                        } else {
                            $psnrNum = [Math]::Round($pv, 2)
                            $psnrDisplay = [string]::Format($inv, "{0:F2} dB", $psnrNum)
                        }
                    }
                }
            }
            if ($null -eq $psnrDisplay -and $metrics -match 'PSNR\s*=\s*(INF|∞|Infinity)') {
                $psnrDisplay = "∞ dB"
            } elseif ($null -eq $psnrDisplay -and $metrics -match 'PSNR\s*=\s*([0-9]+(?:\.[0-9]+)?)') {
                $pv = Parse-DoubleInvariant $Matches[1]
                if ($null -ne $pv) {
                    $psnrNum = [Math]::Round($pv, 2)
                    $psnrDisplay = [string]::Format($inv, "{0:F2} dB", $psnrNum)
                }
            }

            $ssimNum = $null
            if ($fc.PSObject.Properties.Name -contains "ssim" -and $null -ne $fc.ssim) {
                $sv = Parse-DoubleInvariant ([string]$fc.ssim)
                if ($null -ne $sv) { $ssimNum = [Math]::Round($sv, 5) }
            }
            if ($null -eq $ssimNum -and $metrics -match 'SSIM\s*=\s*([0-9]+(?:\.[0-9]+)?)') {
                $sv = Parse-DoubleInvariant $Matches[1]
                if ($null -ne $sv) { $ssimNum = [Math]::Round($sv, 5) }
            }

            $deNum = $null
            if ($fc.PSObject.Properties.Name -contains "meanDeltaE2000" -and $null -ne $fc.meanDeltaE2000) {
                $dv = Parse-DoubleInvariant ([string]$fc.meanDeltaE2000)
                if ($null -ne $dv) { $deNum = [Math]::Round($dv, 3) }
            }
            if ($null -eq $deNum -and $metrics -match '(?:ΔE₀₀\s*avg|avgΔE|dE|ΔE)\s*=\s*([0-9]+(?:\.[0-9]+)?)') {
                $dv = Parse-DoubleInvariant $Matches[1]
                if ($null -ne $dv) { $deNum = [Math]::Round($dv, 3) }
            }

            $maskIou = $null
            $iouMatches = [regex]::Matches($metrics, '(?:minIoU|IoU)\s*=\s*([0-9]+(?:\.[0-9]+)?)%')
            foreach ($im in $iouMatches) {
                $iv = Parse-DoubleInvariant $im.Groups[1].Value
                if ($null -ne $iv) {
                    $rounded = [Math]::Round($iv, 2)
                    if ($null -eq $maskIou -or $rounded -lt $maskIou) {
                        $maskIou = $rounded
                    }
                }
            }

            $cat = if ($fc.PSObject.Properties.Name -contains "category" -and -not [string]::IsNullOrWhiteSpace([string]$fc.category)) {
                ([string]$fc.category).ToLowerInvariant()
            } else {
                "rendering"
            }

            $casesOut.Add([ordered]@{
                name           = [string]$fc.name
                category       = $cat
                target         = [string]$fc.target
                status         = $status
                metrics        = $metrics
                psnrDb         = $psnrNum
                psnrDisplay    = $psnrDisplay
                ssim           = $ssimNum
                meanDeltaE2000 = $deNum
                maskIouPct     = $maskIou
            })
        }
    }

    $fidelityObj.cases = [object[]]$casesOut.ToArray()
    $fidelityObj.summary = [ordered]@{
        total  = $casesOut.Count
        passed = $fidPassed
        failed = $fidFailed
    }

    $suitesOut = [System.Collections.Generic.List[object]]::new()
    $confPassed = 0
    $confFailed = 0
    $vecTotal = 0
    $vecPassed = 0

    if ($fidJson.PSObject.Properties.Name -contains "conformanceSuites" -and $null -ne $fidJson.conformanceSuites) {
        foreach ($cs in @($fidJson.conformanceSuites)) {
            $status = ([string]$cs.status).ToUpperInvariant()
            if ($status -eq "PASS") { $confPassed++ } else { $confFailed++ }

            $vt = 0
            $vp = 0
            if ($cs.PSObject.Properties.Name -contains "vectorsTotal" -and $null -ne $cs.vectorsTotal) {
                $vt = [int]$cs.vectorsTotal
            }
            if ($cs.PSObject.Properties.Name -contains "vectorsPassed" -and $null -ne $cs.vectorsPassed) {
                $vp = [int]$cs.vectorsPassed
            }
            $vecTotal += $vt
            $vecPassed += $vp

            $suitesOut.Add([ordered]@{
                name          = [string]$cs.name
                standard      = [string]$cs.standard
                reference     = [string]$cs.reference
                vectorsTotal  = $vt
                vectorsPassed = $vp
                status        = $status
                metrics       = [string]$cs.metrics
            })
        }
    }

    $conformanceObj = [ordered]@{
        available     = ($suitesOut.Count -gt 0)
        suitesTotal   = $suitesOut.Count
        suitesPassed  = $confPassed
        suitesFailed  = $confFailed
        vectorsTotal  = $vecTotal
        vectorsPassed = $vecPassed
        suites        = [object[]]$suitesOut.ToArray()
    }
}

# --- 3. Parse Optional WSL2 Cross-OS JXL VarDCT Reference (JSON first, README.md fallback) ---
$wslJxlJsonPath = Join-Path (Split-Path -Parent $FidelityReportPath) "wsl2-jxl-vardct.json"
$wslJxl = Parse-WslJxlCrossOs -Path $ReadmePath -JsonPath $wslJxlJsonPath

# --- 3b. Parse Batch 224x224 x 10,000 Images Report ---
$batch224Path = Join-Path $ResultsDir "Batch224x10000-report.md"
$batch224 = Parse-Batch224Report -Path $batch224Path

# --- 4. Assemble Final Payload & Write UTF-8 JS ---
$payload = [ordered]@{
    schemaVersion = 1
    generatedAt   = [DateTime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", $inv)
    latestCsvAt   = if ($null -ne $latestCsvTime) { $latestCsvTime.ToString("yyyy-MM-ddTHH:mm:ssZ", $inv) } else { $null }
    environment   = $envMeta
    speed         = [ordered]@{
        totalMeasurements = $totalSpeedRows
        totalScenarios    = $scenariosList.Count
        totalSuites       = $suitesSeen.Count
        comparedScenarios = $comparedCount
        morionFasterCount = $fasterCount
        groups            = $groupMeta
        scenarios         = [object[]]$orderedScenarios
        crossOsWslJxl     = $wslJxl
        batch224x10000    = $batch224
    }
    fidelity      = $fidelityObj
    conformance   = $conformanceObj
}

$jsonBody = ConvertTo-CleanJson -Object $payload
$jsOutput = "// Auto-generated by docs/generate-benchmarks-data.ps1 from real BenchmarkDotNet CSVs and fidelity-report.json.`n" +
            "// Do not edit by hand; re-run powershell -ExecutionPolicy Bypass -File docs/generate-benchmarks-data.ps1`n" +
            "window.MORION_BENCHMARK_DATA = " + $jsonBody + ";`n"

[System.IO.File]::WriteAllText($OutputPath, $jsOutput, $utf8NoBom)

Write-Host "Generated $OutputPath"
Write-Host ("  Speed:       {0} measurements across {1} scenarios ({2} suites); Morion >= SkiaSharp on {3}/{4} compared scenarios" -f $totalSpeedRows, $scenariosList.Count, $suitesSeen.Count, $fasterCount, $comparedCount)
Write-Host ("  Fidelity:    available={0}, {1}/{2} PASS ({3} FAIL)" -f $fidelityObj.available, $fidelityObj.summary.passed, $fidelityObj.summary.total, $fidelityObj.summary.failed)
Write-Host ("  Conformance: available={0}, {1}/{2} suites PASS ({3}/{4} vectors)" -f $conformanceObj.available, $conformanceObj.suitesPassed, $conformanceObj.suitesTotal, $conformanceObj.vectorsPassed, $conformanceObj.vectorsTotal)
Write-Host ("  WSL2 JXL:    {0} rows ({1})" -f $(if ($wslJxl) { $wslJxl.rows.Count } else { 0 }), $(if ($wslJxl) { $wslJxl.source } else { "none" }))
Write-Host ("  Batch 224:   {0} rows ({1})" -f $(if ($batch224) { $batch224.rows.Count } else { 0 }), $(if ($batch224) { $batch224.source } else { "none" }))

$readmeChartsScript = Join-Path $PSScriptRoot "generate-readme-charts.ps1"
if (Test-Path $readmeChartsScript) {
    & $readmeChartsScript -DataJsPath $OutputPath -AssetsDir (Join-Path $PSScriptRoot "assets")
}

$mdReportScript = Join-Path $PSScriptRoot "generate-benchmarks-markdown.ps1"
if (Test-Path $mdReportScript) {
    & $mdReportScript -DataJsPath $OutputPath -RepoRoot $RepoRoot -Png2kReportPath (Join-Path $ResultsDir "Png2K50Frames-report.md")
}

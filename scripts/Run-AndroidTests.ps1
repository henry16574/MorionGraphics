#requires -Version 5.1
<#
.SYNOPSIS
  在 Android 模擬器或實機上發佈並執行 Morion.Graphics.Tests（使用 .NET 10 linux-bionic-* 獨立執行檔，免系統管理員安裝 workload）。
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\Run-AndroidTests.ps1 -AvdName Morion_API35_Phone -GpuMode host
#>
param(
    [string]$AvdName = 'Morion_API35_Phone',
    [ValidateSet('host', 'swiftshader_indirect', 'auto')]
    [string]$GpuMode = 'host',
    [string]$Rid = 'linux-bionic-x64',
    [string]$Configuration = 'Release',
    [string]$Filter = '',
    [switch]$VerboseOutput,
    [switch]$Headless = $true,
    [switch]$KeepRunning,
    [switch]$SkipPublish,
    [int]$BootTimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'

function Resolve-EnvOrDefault {
    param([string]$Name, [string]$Fallback)
    $val = [Environment]::GetEnvironmentVariable($Name, 'Process')
    if (-not $val) { $val = [Environment]::GetEnvironmentVariable($Name, 'User') }
    if (-not $val) { $val = $Fallback }
    if ($val) { [Environment]::SetEnvironmentVariable($Name, $val, 'Process') }
    return $val
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$testProj = Join-Path $repoRoot 'tests\Morion.Graphics.AndroidTestRunner\Morion.Graphics.AndroidTestRunner.csproj'
$runnerName = 'Morion.Graphics.AndroidTestRunner'
$publishDir = Join-Path $repoRoot "artifacts\android-tests\$Rid"
$remoteDir = '/data/local/tmp/morion_tests'
$remoteTmp = '/data/local/tmp/morion_tmp'
$remoteHome = '/data/local/tmp/morion_home'

$androidHome = Resolve-EnvOrDefault -Name 'ANDROID_HOME' -Fallback 'D:\Android\Sdk'
[void](Resolve-EnvOrDefault -Name 'ANDROID_SDK_ROOT' -Fallback $androidHome)
$avdHome = Resolve-EnvOrDefault -Name 'ANDROID_AVD_HOME' -Fallback 'D:\Android\avd'
$adbExe = Join-Path $androidHome 'platform-tools\adb.exe'
$emulatorExe = Join-Path $androidHome 'emulator\emulator.exe'

foreach ($tool in @($adbExe, $emulatorExe)) {
    if (-not (Test-Path $tool)) {
        throw "找不到必要 Android 工具：$tool"
    }
}

Write-Host "=== Morion.Graphics Android 測試執行器 ===" -ForegroundColor Cyan
Write-Host "AVD=$AvdName | GPU=$GpuMode | RID=$Rid | Config=$Configuration | Filter='$Filter'"

if (-not $SkipPublish) {
    Write-Host "`n[1/4] 發佈 $runnerName ($Rid, $Configuration)..." -ForegroundColor Cyan
    if (Test-Path $publishDir) {
        Remove-Item -Recurse -Force $publishDir
    }
    New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
    & dotnet publish $testProj -c $Configuration -r $Rid --self-contained true -o $publishDir --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($Rid) 失敗（ExitCode=$LASTEXITCODE）。"
    }
} else {
    Write-Host "`n[1/4] 略過發佈，重用：$publishDir" -ForegroundColor Yellow
}

if (-not (Test-Path (Join-Path $publishDir $runnerName))) {
    throw "找不到發佈產物執行檔：$publishDir\$runnerName"
}

$startedEmulator = $false
$emuProc = $null
$serial = $null
$testExitCode = 1

try {
    Write-Host "`n[2/4] 檢查或啟動 Android 裝置..." -ForegroundColor Cyan
    $prevEA = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & $adbExe start-server | Out-Null
    $devLines = & $adbExe devices 2>&1
    $ErrorActionPreference = $prevEA

    foreach ($line in $devLines) {
        if ("$line".Trim() -match '^(\S+)\s+device$') {
            $serial = $matches[1]
            break
        }
    }

    if ($serial) {
        Write-Host "  [OK] 重用已連線裝置：$serial" -ForegroundColor Green
    } else {
        $emuArgs = @('-avd', $AvdName, '-gpu', $GpuMode, '-no-boot-anim')
        if ($Headless) {
            $emuArgs += @('-no-window', '-no-audio')
        }
        Write-Host "  啟動模擬器：$emulatorExe $($emuArgs -join ' ')"
        $emuProc = Start-Process -FilePath $emulatorExe -ArgumentList $emuArgs -PassThru -WindowStyle Hidden
        $startedEmulator = $true

        $deadline = (Get-Date).AddSeconds($BootTimeoutSeconds)
        while ((Get-Date) -lt $deadline) {
            if ($emuProc.HasExited) {
                throw "模擬器提早結束（ExitCode=$($emuProc.ExitCode)）。"
            }
            $ErrorActionPreference = 'Continue'
            $lines = & $adbExe devices 2>&1
            $ErrorActionPreference = $prevEA
            foreach ($l in $lines) {
                if ("$l".Trim() -match '^(emulator-\d+)\s+device$') {
                    $serial = $matches[1]
                    break
                }
            }
            if ($serial) { break }
            Start-Sleep -Seconds 2
        }

        if (-not $serial) {
            throw "逾時（${BootTimeoutSeconds}s）內未偵測到模擬器裝置。"
        }

        $booted = $false
        while ((Get-Date) -lt $deadline) {
            if ($emuProc.HasExited) {
                throw "模擬器於開機期間結束（ExitCode=$($emuProc.ExitCode)）。"
            }
            $ErrorActionPreference = 'Continue'
            $bc = (& $adbExe -s $serial shell getprop sys.boot_completed 2>&1 | Out-String).Trim()
            $ErrorActionPreference = $prevEA
            if ($bc -eq '1') {
                $booted = $true
                break
            }
            Start-Sleep -Seconds 2
        }

        if (-not $booted) {
            throw "模擬器 $serial 開機逾時（超過 ${BootTimeoutSeconds}s）。"
        }
        Write-Host "  [OK] $serial 已完成開機。" -ForegroundColor Green
    }

    Write-Host "`n[3/4] 推送測試二進位檔與 Fixtures 至 ${serial}:$remoteDir ..." -ForegroundColor Cyan
    $ErrorActionPreference = 'Continue'
    & $adbExe -s $serial shell "rm -rf $remoteDir $remoteTmp $remoteHome && mkdir -p $remoteDir $remoteTmp $remoteHome" | Out-Null
    & $adbExe -s $serial push "$publishDir\." "$remoteDir/" | Out-Null
    $pushCode = $LASTEXITCODE
    $ErrorActionPreference = $prevEA
    if ($pushCode -ne 0) {
        throw "adb push 失敗（ExitCode=$pushCode）。"
    }

    Write-Host "`n[4/4] 於 $serial 執行 $runnerName..." -ForegroundColor Cyan
    $extraArgs = ''
    if (-not [string]::IsNullOrWhiteSpace($Filter)) {
        $extraArgs += " --filter `"$Filter`""
    }
    if ($VerboseOutput) {
        $extraArgs += ' --verbose'
    }
    $shellCmd = "chmod +x $remoteDir/$runnerName && cd $remoteDir && TMPDIR=$remoteTmp HOME=$remoteHome ./$runnerName$extraArgs"
    $ErrorActionPreference = 'Continue'
    & $adbExe -s $serial shell $shellCmd
    $testExitCode = $LASTEXITCODE
    & $adbExe -s $serial shell "rm -rf $remoteDir $remoteTmp $remoteHome" | Out-Null
    $ErrorActionPreference = $prevEA
}
finally {
    if ($startedEmulator -and -not $KeepRunning) {
        Write-Host "`n[清理] 關閉由本腳本啟動的模擬器 $serial..." -ForegroundColor Cyan
        $ErrorActionPreference = 'Continue'
        if ($serial) {
            & $adbExe -s $serial emu kill | Out-Null
        }
        if ($emuProc -and -not $emuProc.HasExited) {
            Start-Sleep -Seconds 2
            Stop-Process -Id $emuProc.Id -Force -ErrorAction SilentlyContinue
        }
        $ErrorActionPreference = 'Stop'
    }
}

Write-Host "`n=== Android 測試結束（ExitCode=$testExitCode）===" -ForegroundColor $(if ($testExitCode -eq 0) { 'Green' } else { 'Red' })
exit $testExitCode

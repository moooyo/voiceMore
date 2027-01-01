<#
.SYNOPSIS
    Runs all headless native C++ and managed xUnit test suites for Voice More Windows.
    Never launches any visible GUI window.

.PARAMETER Configuration
    Build/test configuration: Debug or Release (default: Release).

.PARAMETER NoBuild
    Skips invoking build_all.ps1 before running tests.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$windowsRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $windowsRoot
$resourcesDir = Join-Path $repoRoot 'Resources'
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source

if (-not $NoBuild) {
    & (Join-Path $PSScriptRoot 'build_all.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) {
        throw "build_all.ps1 failed with exit code $LASTEXITCODE."
    }
}

$results = [System.Collections.Generic.List[pscustomobject]]::new()

function Run-TestSuite {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Command
    )

    Write-Host "`n============================================================" -ForegroundColor DarkCyan
    Write-Host " Running Suite: $Name ($Configuration | x64)" -ForegroundColor DarkCyan
    Write-Host "============================================================" -ForegroundColor DarkCyan

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $exitCode = 0
    try {
        & $Command
        $exitCode = $LASTEXITCODE
    }
    catch {
        Write-Host $_ -ForegroundColor Red
        $exitCode = 1
    }
    finally {
        $sw.Stop()
    }

    $passed = ($exitCode -eq 0)
    $results.Add([pscustomobject]@{
        Suite    = $Name
        Status   = if ($passed) { 'PASS' } else { 'FAIL' }
        ExitCode = $exitCode
        Seconds  = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    })

    if ($passed) {
        Write-Host "  [PASS] $Name ($($sw.Elapsed.TotalSeconds.ToString('F2'))s)" -ForegroundColor Green
    }
    else {
        Write-Host "  [FAIL] $Name (exit code $exitCode)" -ForegroundColor Red
    }
}

# 1. Native C++17 DSP tests (SileroVAD, DTLN-128, Hybrid AEC, Resampler, WAV, SoundFeedback)
$dspTestExe = Join-Path $windowsRoot "VoiceMore.NativeDSP.Tests\bin\x64\$Configuration\VoiceMore.NativeDSP.Tests.exe"
Run-TestSuite 'VoiceMore.NativeDSP.Tests' {
    if (-not (Test-Path -LiteralPath $dspTestExe)) {
        throw "Missing test executable: $dspTestExe"
    }
    & $dspTestExe $resourcesDir
}

# 2. Native C++20 TSF IME tests (JSON protocol, named pipe, session core, LiveDraftGuard)
$imeTestExe = Join-Path $windowsRoot "VoiceMore.Ime.Tests\bin\x64\$Configuration\VoiceMore.Ime.Tests.exe"
Run-TestSuite 'VoiceMore.Ime.Tests' {
    if (-not (Test-Path -LiteralPath $imeTestExe)) {
        throw "Missing test executable: $imeTestExe"
    }
    & $imeTestExe
}

# 3. Managed VoiceMore.Core xUnit tests (parity with Swift, SQLite, workflow, personalization)
$coreTestsProj = Join-Path $windowsRoot 'VoiceMore.Tests\VoiceMore.Tests.csproj'
Run-TestSuite 'VoiceMore.Tests' {
    & $dotnet test $coreTestsProj '-c' $Configuration '-p:Platform=x64' '--no-build' '--nologo' '--verbosity' 'normal'
}

# 4. Managed VoiceMore.Platform xUnit integration tests (WASAPI, NativeDSP P/Invoke, UIA, Win32, TSF pipe)
$platformTestsProj = Join-Path $windowsRoot 'VoiceMore.Platform.Tests\VoiceMore.Platform.Tests.csproj'
Run-TestSuite 'VoiceMore.Platform.Tests' {
    & $dotnet test $platformTestsProj '-c' $Configuration '-p:Platform=x64' '--no-build' '--nologo' '--verbosity' 'normal'
}

$stopwatch.Stop()

Write-Host "`n============================================================" -ForegroundColor Cyan
Write-Host (" Headless Test Summary ({0} | {1:F1}s)" -f $Configuration, $stopwatch.Elapsed.TotalSeconds) -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
$results | Format-Table -AutoSize | Out-String | Write-Host

$failedCount = @($results | Where-Object { $_.Status -ne 'PASS' }).Count
if ($failedCount -gt 0) {
    Write-Host "$failedCount test suite(s) failed." -ForegroundColor Red
    exit 1
}

Write-Host 'All 4 headless test suites passed!' -ForegroundColor Green
exit 0

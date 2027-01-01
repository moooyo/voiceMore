<#
.SYNOPSIS
    Builds the entire Voice More Windows solution (native C++ DSP & TSF IME DLLs
    for x64 + WOW64 Win32, plus all .NET 10 / WinUI 3 managed libraries, app, and test suites).

.PARAMETER Configuration
    Build configuration: Debug, Release, or Both (default: Release).

.PARAMETER Rebuild
    Forces a clean rebuild of native and managed targets.

.PARAMETER SkipWin32Ime
    Skips building the 32-bit (Win32 / WOW64) VoiceMore.Ime.dll.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release', 'Both')]
    [string]$Configuration = 'Release',

    [switch]$Rebuild,

    [switch]$SkipWin32Ime
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-MSBuildPath {
    $vswherePaths = @(
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\Installer\vswhere.exe"
    )

    foreach ($vswhere in $vswherePaths) {
        if ($vswhere -and (Test-Path -LiteralPath $vswhere)) {
            $found = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null | Select-Object -First 1
            if ($found -and (Test-Path -LiteralPath $found)) {
                return $found
            }
        }
    }

    $cmd = Get-Command MSBuild.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    throw 'Unable to locate MSBuild.exe. Install Visual Studio with the Desktop development with C++ workload.'
}

function Invoke-Step {
    param(
        [Parameter(Mandatory)][string]$Title,
        [Parameter(Mandatory)][scriptblock]$Action
    )

    Write-Host "`n==> $Title" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed (exit code $LASTEXITCODE): $Title"
    }
}

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$windowsRoot = Split-Path -Parent $PSScriptRoot
$msbuild = Resolve-MSBuildPath
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source

$nativeTarget = if ($Rebuild) { 'Rebuild' } else { 'Build' }
$configs = if ($Configuration -eq 'Both') { @('Debug', 'Release') } else { @($Configuration) }

Write-Host "Voice More Windows Build" -ForegroundColor Green
Write-Host "  Root:    $windowsRoot"
Write-Host "  MSBuild: $msbuild"
Write-Host "  dotnet:  $dotnet"
Write-Host "  Configs: $($configs -join ', ')"

foreach ($cfg in $configs) {
    Write-Host "`n============================================================" -ForegroundColor DarkCyan
    Write-Host " Building Configuration: $cfg" -ForegroundColor DarkCyan
    Write-Host "============================================================" -ForegroundColor DarkCyan

    # Stage 1: Native C++17 DSP & C++20 TSF IME projects FIRST so VoiceMore.Platform
    # always stages freshly built native DLLs (including WOW64 Win32 IME) into output.
    Invoke-Step "NativeDSP (x64 | $cfg)" {
        & $msbuild (Join-Path $windowsRoot 'VoiceMore.NativeDSP\VoiceMore.NativeDSP.vcxproj') `
            "-t:$nativeTarget" "-p:Configuration=$cfg" '-p:Platform=x64' '-m' '-nologo' '-v:minimal'
    }

    Invoke-Step "NativeDSP.Tests (x64 | $cfg)" {
        & $msbuild (Join-Path $windowsRoot 'VoiceMore.NativeDSP.Tests\VoiceMore.NativeDSP.Tests.vcxproj') `
            "-t:$nativeTarget" "-p:Configuration=$cfg" '-p:Platform=x64' '-m' '-nologo' '-v:minimal'
    }

    Invoke-Step "VoiceMore.Ime (x64 | $cfg)" {
        & $msbuild (Join-Path $windowsRoot 'VoiceMore.Ime\VoiceMore.Ime.vcxproj') `
            "-t:$nativeTarget" "-p:Configuration=$cfg" '-p:Platform=x64' '-m' '-nologo' '-v:minimal'
    }

    if (-not $SkipWin32Ime) {
        Invoke-Step "VoiceMore.Ime (Win32 / WOW64 | $cfg)" {
            & $msbuild (Join-Path $windowsRoot 'VoiceMore.Ime\VoiceMore.Ime.vcxproj') `
                "-t:$nativeTarget" "-p:Configuration=$cfg" '-p:Platform=Win32' '-m' '-nologo' '-v:minimal'
        }
    }

    Invoke-Step "VoiceMore.Ime.Tests (x64 | $cfg)" {
        & $msbuild (Join-Path $windowsRoot 'VoiceMore.Ime.Tests\VoiceMore.Ime.Tests.vcxproj') `
            "-t:$nativeTarget" "-p:Configuration=$cfg" '-p:Platform=x64' '-m' '-nologo' '-v:minimal'
    }

    # Stage 2: Managed .NET 10 libraries, WinUI 3 application, and xUnit test suites.
    $dotnetExtra = @()
    if ($Rebuild) {
        $dotnetExtra += '--no-incremental'
    }

    Invoke-Step "VoiceMore.App (x64 | $cfg)" {
        & $dotnet build (Join-Path $windowsRoot 'VoiceMore.App\VoiceMore.App.csproj') `
            '-p:Platform=x64' '-c' $cfg '--nologo' @dotnetExtra
    }

    Invoke-Step "VoiceMore.Tests (x64 | $cfg)" {
        & $dotnet build (Join-Path $windowsRoot 'VoiceMore.Tests\VoiceMore.Tests.csproj') `
            '-p:Platform=x64' '-c' $cfg '--nologo' @dotnetExtra
    }

    Invoke-Step "VoiceMore.Platform.Tests (x64 | $cfg)" {
        & $dotnet build (Join-Path $windowsRoot 'VoiceMore.Platform.Tests\VoiceMore.Platform.Tests.csproj') `
            '-p:Platform=x64' '-c' $cfg '--nologo' @dotnetExtra
    }

    # Stage 3: Verify expected build artifacts exist.
    $appOutDir = Join-Path $windowsRoot "VoiceMore.App\bin\x64\$cfg\net10.0-windows10.0.26100.0\win-x64"
    $expectedArtifacts = @(
        (Join-Path $windowsRoot "VoiceMore.NativeDSP\bin\x64\$cfg\voicemore_dsp.dll"),
        (Join-Path $windowsRoot "VoiceMore.NativeDSP.Tests\bin\x64\$cfg\VoiceMore.NativeDSP.Tests.exe"),
        (Join-Path $windowsRoot "VoiceMore.Ime\bin\x64\$cfg\VoiceMore.Ime.dll"),
        (Join-Path $windowsRoot "VoiceMore.Ime.Tests\bin\x64\$cfg\VoiceMore.Ime.Tests.exe"),
        (Join-Path $appOutDir 'VoiceMore.App.exe'),
        (Join-Path $appOutDir 'voicemore_dsp.dll'),
        (Join-Path $appOutDir 'ime\x64\VoiceMore.Ime.dll')
    )
    if (-not $SkipWin32Ime) {
        $expectedArtifacts += (Join-Path $windowsRoot "VoiceMore.Ime\bin\Win32\$cfg\VoiceMore.Ime.dll")
        $expectedArtifacts += (Join-Path $appOutDir 'ime\x86\VoiceMore.Ime.dll')
    }

    foreach ($artifact in $expectedArtifacts) {
        if (-not (Test-Path -LiteralPath $artifact)) {
            throw "Expected build artifact missing: $artifact"
        }
    }

    Write-Host "  [OK] All $cfg artifacts verified under $appOutDir" -ForegroundColor Green
}

$stopwatch.Stop()
Write-Host ("`nBuild succeeded in {0:F1}s." -f $stopwatch.Elapsed.TotalSeconds) -ForegroundColor Green
exit 0

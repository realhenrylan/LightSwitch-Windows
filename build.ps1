#Requires -Version 5.1
<#
.SYNOPSIS
    Builds, tests and publishes LightSwitch for Windows.

.DESCRIPTION
    Publishing is self-contained by default: LightSwitch.exe is compiled with
    Native AOT (zero runtime dependencies), and LightSwitch.Settings.exe bundles
    the Windows App SDK and a private copy of the .NET runtime, so the target
    machine does not need any runtime installed.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Test
    .\build.ps1 -Publish
    .\build.ps1 -Publish -FrameworkDependent
    .\build.ps1 -Publish -Installer
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [switch] $Test,

    [switch] $Publish,

    # Produce a smaller folder where LightSwitch.Settings.exe requires the .NET 10 Desktop Runtime.
    [switch] $FrameworkDependent,

    # Also compile artifacts\LightSwitch-<version>-setup.exe with Inno Setup.
    [switch] $Installer,

    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root

if ($Installer -and $FrameworkDependent) {
    throw '-Installer requires the self-contained build; remove -FrameworkDependent.'
}

if ($Installer) {
    $Publish = $true
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Resolve-Dotnet {
    $candidates = @()
    if ($env:DOTNET_ROOT) {
        $fromRoot = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
        if (Test-Path -LiteralPath $fromRoot) {
            $candidates += $fromRoot
        }
    }

    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command) {
        $candidates += $command.Source
    }

    $local = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet10\dotnet.exe'
    if (Test-Path -LiteralPath $local) {
        $candidates += $local
    }

    $seen = @{}
    foreach ($candidate in $candidates) {
        if (-not $candidate -or $seen.ContainsKey($candidate.ToLowerInvariant())) {
            continue
        }
        $seen[$candidate.ToLowerInvariant()] = $true

        try {
            $sdks = & $candidate --list-sdks 2>$null
            if ($LASTEXITCODE -eq 0 -and ($sdks | Where-Object { $_ -match '^10\.' })) {
                return $candidate
            }

            $version = & $candidate --version 2>$null
            if ($LASTEXITCODE -eq 0 -and $version -match '^1[0-9]\.') {
                return $candidate
            }
        }
        catch {
            # Try the next candidate.
        }
    }

    throw 'Cannot find .NET SDK 10. Install it from https://dotnet.microsoft.com/download/dotnet/10.0'
}

$dotnet = Resolve-Dotnet
Write-Host "dotnet: $dotnet" -ForegroundColor DarkGray
Write-Host "Building LightSwitch ($Configuration) ..." -ForegroundColor Cyan

& $dotnet build (Join-Path $root 'LightSwitch.slnx') -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Build failed (exit $LASTEXITCODE)."
}

$daemonOutput = Join-Path $root "src\LightSwitch.Daemon\bin\$Configuration\net10.0-windows"
$appOutput = Join-Path $root "src\LightSwitch.App\bin\$Configuration\net10.0-windows10.0.19041.0\win-x64"
Write-Host "Daemon output:   $daemonOutput" -ForegroundColor Green
Write-Host "Settings output: $appOutput" -ForegroundColor Green

if ($Test) {
    Write-Host 'Running tests ...' -ForegroundColor Cyan
    & $dotnet run --project (Join-Path $root 'tests\LightSwitch.Tests\LightSwitch.Tests.csproj') `
        -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) {
        throw "Tests failed (exit $LASTEXITCODE)."
    }
}

if ($Publish) {
    $output = if ($OutputDirectory) {
        $OutputDirectory
    }
    else {
        Join-Path $root 'artifacts\LightSwitch-win-x64'
    }

    if (Test-Path -LiteralPath $output) {
        Remove-Item -LiteralPath $output -Recurse -Force
    }

    $mode = if ($FrameworkDependent) { 'framework-dependent' } else { 'self-contained' }
    Write-Host "Publishing to $output ($mode) ..." -ForegroundColor Cyan

    & $dotnet publish (Join-Path $root 'src\LightSwitch.App\LightSwitch.App.csproj') `
        -c $Configuration `
        -r win-x64 `
        --self-contained false `
        -p:WindowsAppSDKSelfContained=true `
        -o $output
    if ($LASTEXITCODE -ne 0) {
        throw "Settings app publish failed (exit $LASTEXITCODE)."
    }

    if (-not $FrameworkDependent) {
        $bundler = Join-Path $root 'tools\bundle-dotnet-runtime.ps1'
        if (-not (Test-Path -LiteralPath $bundler)) {
            throw "Missing bundler: $bundler"
        }
        $dotnetRoot = Split-Path -Parent $dotnet
        & $bundler -PublishDirectory $output -DotnetRoot $dotnetRoot -AppName 'LightSwitch.Settings'
        if ($LASTEXITCODE -ne 0) {
            throw "Bundling .NET failed (exit $LASTEXITCODE)."
        }
    }

    Write-Host 'Publishing LightSwitch daemon (Native AOT) ...' -ForegroundColor Cyan
    # Visual Studio 2026 Build Tools' vcvarsall.bat invokes vswhere.exe without a
    # full path; ensure the VS Installer directory is on PATH so ILCompiler's
    # findvcvarsall.bat does not capture a stderr error into the linker path.
    $vsInstaller = if (${env:ProgramFiles(x86)}) {
        Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    }
    else {
        $null
    }
    if ($vsInstaller -and (Test-Path -LiteralPath (Join-Path $vsInstaller 'vswhere.exe')) -and
        -not ($env:PATH -split ';' | Where-Object { $_.TrimEnd('\') -ieq $vsInstaller.TrimEnd('\') })) {
        $env:PATH = "$vsInstaller;$env:PATH"
    }

    $daemonStage = Join-Path $root 'artifacts\.daemon-publish-tmp'
    if (Test-Path -LiteralPath $daemonStage) {
        Remove-Item -LiteralPath $daemonStage -Recurse -Force
    }

    try {
        & $dotnet publish (Join-Path $root 'src\LightSwitch.Daemon\LightSwitch.Daemon.csproj') `
            -c $Configuration `
            -r win-x64 `
            -p:PublishAot=true `
            -o $daemonStage
        if ($LASTEXITCODE -ne 0) {
            throw "Daemon AOT publish failed (exit $LASTEXITCODE)."
        }

        $daemonExe = Join-Path $daemonStage 'LightSwitch.exe'
        if (-not (Test-Path -LiteralPath $daemonExe)) {
            throw "Daemon publish did not produce $daemonExe"
        }

        Copy-Item -LiteralPath $daemonExe -Destination (Join-Path $output 'LightSwitch.exe') -Force
    }
    finally {
        if (Test-Path -LiteralPath $daemonStage) {
            Remove-Item -LiteralPath $daemonStage -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # Prune unused Windows App SDK locale folders (keep Chinese and English resources).
    $keepLocales = @('zh-CN', 'zh-TW', 'zh-Hans', 'zh-Hant', 'en-US', 'en-GB')
    $prunedLocales = 0
    Get-ChildItem -LiteralPath $output -Directory | ForEach-Object {
        $name = $_.Name
        if ($name -in $keepLocales) {
            return
        }

        if ($name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and
            (Get-ChildItem -LiteralPath $_.FullName -Filter '*.mui' -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force
            $prunedLocales++
        }
    }
    if ($prunedLocales -gt 0) {
        Write-Host "Pruned $prunedLocales unused WinAppSDK locale folders." -ForegroundColor DarkGray
    }

    foreach ($required in @('LightSwitch.exe', 'LightSwitch.Settings.exe')) {
        $requiredPath = Join-Path $output $required
        if (-not (Test-Path -LiteralPath $requiredPath)) {
            throw "Publish output is missing required executable: $requiredPath"
        }
    }

    $files = Get-ChildItem -LiteralPath $output -Recurse -File
    $size = ($files | Measure-Object -Property Length -Sum).Sum
    Write-Host ("Publish complete: {0} files, {1:N1} MB" -f $files.Count, ($size / 1MB)) -ForegroundColor Green

    if ($FrameworkDependent) {
        Write-Host 'This build requires the .NET 10 Desktop Runtime for the settings window on the target machine.' -ForegroundColor Yellow
    }
    else {
        Write-Host 'This build is portable: no .NET runtime installation is required.' -ForegroundColor Green
    }

    if ($Installer) {
        Write-Host 'Building the setup executable ...' -ForegroundColor Cyan
        $installerScript = Join-Path $root 'tools\build-installer.ps1'
        & $installerScript -SkipPublish -Configuration $Configuration `
            -PublishDirectory $output `
            -OutputDirectory (Join-Path $root 'artifacts')
        if ($LASTEXITCODE -ne 0) {
            throw "Installer build failed (exit $LASTEXITCODE)."
        }
    }
}

# Build and package the standalone OCR / element-detection CLI and its model pack.
# Default output:
#   publish\lingo-cli-<version>.zip      (+ .sha256)
#   publish\lingo-models-<version>.zip   (+ .sha256)
# The CLI zip contains the .NET CLI, native ONNX Runtime libraries and SKILL.md but NEVER
# the large model file; the model files are shipped in the separate models zip.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -Version 1.4.0
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -CpuOnly
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -SkipModels
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -SkipCli
#
# NOTE: keep this file ASCII-only; Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param(
    [string]$Version = "",
    [ValidateSet("Release", "Debug")]
    [string]$Config = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SelfContained,
    [switch]$CpuOnly,
    [switch]$DirectML,
    [switch]$SkipCli,
    [switch]$SkipModels,
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$project = Join-Path $root "src\Lingo.csproj"
$skillFile = Join-Path $root "src\SKILL.md"
$modelSourceDir = Join-Path $root "models"
$modelFiles = @("icon_detect_v3.onnx", "icon_detect_v3.json", "LICENSE-icon_detect_v3.txt", "README.md")

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments, [string]$What)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

if ($SkipCli -and $SkipModels) {
    throw "Nothing to publish: both -SkipCli and -SkipModels were specified."
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $m = Select-String -Path $project -Pattern "<Version>\s*([^<]+?)\s*</Version>" | Select-Object -First 1
    if (-not $m) { throw "Could not read <Version> from $project; pass -Version explicitly." }
    $Version = $m.Matches[0].Groups[1].Value
}
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version' (expected e.g. 1.0.0 or 1.3.9)."
}
$numericVersion = ($Version -split '-', 2)[0]

if (-not (Test-Path $skillFile)) { throw "SKILL.md is missing: $skillFile" }
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $root "publish" }

if (-not $SkipModels) {
    foreach ($name in $modelFiles) {
        $modelFile = Join-Path $modelSourceDir $name
        if (-not (Test-Path $modelFile)) {
            throw "Model package file missing: $modelFile"
        }
    }
}

$packageName = "lingo-cli-$Version"
$modelPackageName = "lingo-models-$Version"
$stageRoot = Join-Path $root "build\publish-stage-cli"
$stageDir = Join-Path $stageRoot $packageName
$modelStageDir = Join-Path $stageRoot $modelPackageName
$zipPath = Join-Path $OutputDir "$packageName.zip"
$hashPath = "$zipPath.sha256"
$modelZipPath = Join-Path $OutputDir "$modelPackageName.zip"
$modelHashPath = "$modelZipPath.sha256"

Write-Host "=============================================================="
Write-Host " LINGO CLI - publish $Version ($Config, $Runtime)"
Write-Host "=============================================================="

if (Test-Path $stageRoot) { Remove-Item -Recurse -Force $stageRoot }
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$zipHash = $null
$zipInfo = $null
$entryCount = 0
if (-not $SkipCli) {
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    Write-Host "[cli] publishing lingo-cli $Version..."
    $publishArgs = @(
        "publish", $project,
        "-c", $Config,
        "-r", $Runtime,
        "--nologo",
        "-o", $stageDir,
        "-p:Version=$Version",
        "-p:AssemblyVersion=$numericVersion",
        "-p:FileVersion=$numericVersion",
        "-p:InformationalVersion=$Version",
        "-p:DebugType=embedded",
        "-p:DebugSymbols=false"
    )
    if ($SelfContained) {
        $publishArgs += "--self-contained"; $publishArgs += "true"
    } else {
        $publishArgs += "--self-contained"; $publishArgs += "false"
    }
    if ($CpuOnly) {
        $publishArgs += "-p:UseDirectML=false"
    } else {
        $publishArgs += "-p:UseDirectML=true"
    }
    Invoke-Native -Exe "dotnet" -Arguments $publishArgs -What "dotnet publish CLI"

    # Remove files that belong to model packaging rather than the CLI zip.
    $removeDirs = @("Models")
    foreach ($dir in $removeDirs) {
        $p = Join-Path $stageDir $dir
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }
    Get-ChildItem -Path $stageDir -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -ieq ".pdb" -or $_.Extension -ieq ".lib" -or $_.Name -ieq "DirectML.Debug.dll" } |
        ForEach-Object { Remove-Item -Force $_.FullName }

    # Always ship the skill document at the zip root next to the executable.
    Copy-Item -Path $skillFile -Destination (Join-Path $stageDir "SKILL.md") -Force

    $required = @(
        "lingo-cli.exe", "lingo-cli.dll", "SKILL.md",
        "Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll",
        "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll"
    )
    foreach ($name in $required) {
        $p = Join-Path $stageDir $name
        if (-not (Test-Path $p)) { throw "CLI publish is missing $name ($p)" }
    }
    if (Test-Path (Join-Path $stageDir "Models")) {
        throw "CLI publish unexpectedly contains a Models folder."
    }

    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Write-Host "[zip] creating $zipPath ..."
    Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal -Force
    if (-not (Test-Path $zipPath)) { throw "CLI zip was not created: $zipPath" }

    $zipHash = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash
    [System.IO.File]::WriteAllText(
        $hashPath,
        ("{0}  {1}`n" -f $zipHash.ToLowerInvariant(), (Split-Path $zipPath -Leaf)),
        [System.Text.Encoding]::ASCII)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entryCount = $archive.Entries.Count
        $skillEntry = $archive.Entries | Where-Object { $_.FullName -match '(^|[\\/])SKILL\.md$' }
        if (-not $skillEntry) { throw "CLI zip is missing SKILL.md" }
        $modelEntry = $archive.Entries | Where-Object { $_.FullName -match 'icon_detect_v3\.onnx$' }
        if ($modelEntry) { throw "CLI zip must not contain model files: $($modelEntry.FullName)" }
    } finally {
        $archive.Dispose()
    }
    $zipInfo = Get-Item $zipPath
}

$modelZipHash = $null
$modelZipInfo = $null
$modelEntryCount = 0
if (-not $SkipModels) {
    New-Item -ItemType Directory -Path (Join-Path $modelStageDir "Models") -Force | Out-Null
    foreach ($name in $modelFiles) {
        Copy-Item -Path (Join-Path $modelSourceDir $name) -Destination (Join-Path $modelStageDir "Models\$name") -Force
    }

    if (Test-Path $modelZipPath) { Remove-Item -Force $modelZipPath }
    Write-Host "[zip] creating $modelZipPath ..."
    Compress-Archive -Path (Join-Path $modelStageDir "Models") -DestinationPath $modelZipPath -CompressionLevel Optimal -Force
    if (-not (Test-Path $modelZipPath)) { throw "Model zip was not created: $modelZipPath" }

    $modelZipHash = (Get-FileHash -Algorithm SHA256 -Path $modelZipPath).Hash
    [System.IO.File]::WriteAllText(
        $modelHashPath,
        ("{0}  {1}`n" -f $modelZipHash.ToLowerInvariant(), (Split-Path $modelZipPath -Leaf)),
        [System.Text.Encoding]::ASCII)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $modelArchive = [System.IO.Compression.ZipFile]::OpenRead($modelZipPath)
    try {
        $modelEntryCount = $modelArchive.Entries.Count
        $modelEntry = $modelArchive.Entries | Where-Object { $_.FullName -match '(^|[\\/])Models[\\/]icon_detect_v3\.onnx$' }
        if (-not $modelEntry) {
            throw "Model zip is missing Models/icon_detect_v3.onnx"
        }
    } finally {
        $modelArchive.Dispose()
    }
    $modelZipInfo = Get-Item $modelZipPath
}

Write-Host ""
Write-Host "CLI publish completed."
Write-Host ("  Version        : {0}" -f $Version)
Write-Host ("  Runtime        : {0}, {1}" -f $(if ($SelfContained) { "self-contained" } else { "framework-dependent (.NET 10 Desktop + ASP.NET Core runtime)" }), $(if ($CpuOnly) { "CPU-only ONNX Runtime" } else { "DirectML + CPU fallback ONNX Runtime" }))
if (-not $SkipCli) {
    Write-Host ("  CLI zip        : {0}" -f $zipInfo.FullName)
    Write-Host ("  CLI zip size   : {0:N0} bytes, {1} entries" -f $zipInfo.Length, $entryCount)
    Write-Host ("  CLI SHA256     : {0}" -f $zipHash.ToLowerInvariant())
    Write-Host ("  CLI checksum   : {0}" -f $hashPath)
} else {
    Write-Host "  CLI zip        : skipped (-SkipCli)"
}
if (-not $SkipModels) {
    Write-Host ("  Model zip      : {0}" -f $modelZipInfo.FullName)
    Write-Host ("  Model zip size : {0:N0} bytes, {1} entries" -f $modelZipInfo.Length, $modelEntryCount)
    Write-Host ("  Model SHA256   : {0}" -f $modelZipHash.ToLowerInvariant())
    Write-Host ("  Model checksum : {0}" -f $modelHashPath)
} else {
    Write-Host "  Model zip      : skipped (-SkipModels)"
}
if (-not $SkipCli) {
    Write-Host ("  Staging dir    : {0}" -f $stageDir)
}

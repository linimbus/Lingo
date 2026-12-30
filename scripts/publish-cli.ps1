# Build and package the standalone OCR / element-detection CLI, MCP server, desktop Agent and model pack.
# Default output:
#   publish\lingo-cli-<version>.zip              (+ .sha256)
#   publish\lingo-mcp-<version>.zip              (+ .sha256)
#   publish\lingo-agent-<version>.zip            (+ .sha256)
#   publish\lingo-models-<version>.zip           (+ .sha256)
#   publish\lingo-models-<version>.sha256.json   (per-file SHA256 manifest for auto-update)
# The CLI, MCP and Agent zips contain the .NET runtime dependencies but NEVER the large model file;
# the model files are shipped in the separate models zip.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -Version 1.7.0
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
    [switch]$SkipMcp,
    [switch]$SkipAgent,
    [switch]$SkipModels,
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$project = Join-Path $root "src\Lingo.csproj"
$mcpProject = Join-Path $root "src\Mcp\Lingo.Mcp.csproj"
$agentProject = Join-Path $root "agent\Lingo.Agent.csproj"
$skillFile = Join-Path $root "src\SKILL.md"
$modelSourceDir = Join-Path $root "models"
$modelFiles = @(
    "icon_detect_v3.onnx",
    "icon_detect_v3.json",
    "LICENSE-icon_detect_v3.txt",
    "README.md",
    "ocr\PP-OCRv6_det_small.onnx",
    "ocr\PP-OCRv6_rec_small.onnx",
    "ocr\ch_PP-OCRv5_det_mobile.onnx",
    "ocr\ch_PP-OCRv5_rec_mobile.onnx",
    "ocr\ch_PP-OCRv5_det_server.onnx",
    "ocr\ch_PP-OCRv5_rec_server.onnx",
    "ocr\ch_ppocr_mobile_v2.0_cls_infer.onnx",
    "ocr\ppocrv5_dict.txt",
    "ocr\ppocrv6_dict.txt",
    "ocr\LICENSE-PaddleOCR.txt",
    "ocr\LICENSE-RapidOCR.txt",
    "ocr\README.md"
)

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments, [string]$What)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

if ($SkipCli -and $SkipMcp -and $SkipAgent -and $SkipModels) {
    throw "Nothing to publish: -SkipCli, -SkipMcp, -SkipAgent and -SkipModels were all specified."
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
$mcpPackageName = "lingo-mcp-$Version"
$agentPackageName = "lingo-agent-$Version"
$modelPackageName = "lingo-models-$Version"
$stageRoot = Join-Path $root "build\publish-stage-cli"
$stageDir = Join-Path $stageRoot $packageName
$mcpStageDir = Join-Path $stageRoot $mcpPackageName
$agentStageDir = Join-Path $stageRoot $agentPackageName
$modelStageDir = Join-Path $stageRoot $modelPackageName
$zipPath = Join-Path $OutputDir "$packageName.zip"
$hashPath = "$zipPath.sha256"
$mcpZipPath = Join-Path $OutputDir "$mcpPackageName.zip"
$mcpHashPath = "$mcpZipPath.sha256"
$agentZipPath = Join-Path $OutputDir "$agentPackageName.zip"
$agentHashPath = "$agentZipPath.sha256"
$modelZipPath = Join-Path $OutputDir "$modelPackageName.zip"
$modelHashPath = "$modelZipPath.sha256"
$modelManifestPath = Join-Path $OutputDir "$modelPackageName.sha256.json"

Write-Host "=============================================================="
Write-Host " LINGO CLI, MCP & AGENT - publish $Version ($Config, $Runtime)"
Write-Host "=============================================================="

# Remove only the staging folders that will be rebuilt, so another running component
# (for example lingo-mcp.exe launched from its staging folder) does not block an unrelated build.
foreach ($stage in @($stageDir, $mcpStageDir, $agentStageDir, $modelStageDir)) {
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
}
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
        $modelEntry = $archive.Entries | Where-Object { $_.FullName -match '\.onnx$' }
        if ($modelEntry) { throw "CLI zip must not contain model files: $($modelEntry.FullName)" }
    } finally {
        $archive.Dispose()
    }
    $zipInfo = Get-Item $zipPath
}

$mcpZipHash = $null
$mcpZipInfo = $null
$mcpEntryCount = 0
if (-not $SkipMcp) {
    if (-not (Test-Path $mcpProject)) { throw "MCP project is missing: $mcpProject" }
    New-Item -ItemType Directory -Path $mcpStageDir -Force | Out-Null

    Write-Host "[mcp] publishing lingo-mcp $Version..."
    $mcpPublishArgs = @(
        "publish", $mcpProject,
        "-c", $Config,
        "-r", $Runtime,
        "--nologo",
        "-o", $mcpStageDir,
        "-p:Version=$Version",
        "-p:AssemblyVersion=$numericVersion",
        "-p:FileVersion=$numericVersion",
        "-p:InformationalVersion=$Version",
        "-p:DebugType=embedded",
        "-p:DebugSymbols=false"
    )
    if ($SelfContained) {
        $mcpPublishArgs += "--self-contained"; $mcpPublishArgs += "true"
    } else {
        $mcpPublishArgs += "--self-contained"; $mcpPublishArgs += "false"
    }
    if ($CpuOnly) {
        $mcpPublishArgs += "-p:UseDirectML=false"
    } else {
        $mcpPublishArgs += "-p:UseDirectML=true"
    }
    Invoke-Native -Exe "dotnet" -Arguments $mcpPublishArgs -What "dotnet publish MCP"

    # Model files stay in the model pack; MCP auto-update manages them separately.
    $mcpRemoveDirs = @("Models")
    foreach ($dir in $mcpRemoveDirs) {
        $p = Join-Path $mcpStageDir $dir
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }
    Get-ChildItem -Path $mcpStageDir -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -ieq ".pdb" -or $_.Extension -ieq ".lib" -or $_.Name -ieq "DirectML.Debug.dll" } |
        ForEach-Object { Remove-Item -Force $_.FullName }

    # Keep the MCP zip self-contained with its own apphost; the CLI shim is not needed here.
    foreach ($optional in @("lingo-cli.exe", "lingo-cli.runtimeconfig.json")) {
        $p = Join-Path $mcpStageDir $optional
        if (Test-Path $p) { Remove-Item -Force $p }
    }
    Copy-Item -Path $skillFile -Destination (Join-Path $mcpStageDir "SKILL.md") -Force

    $mcpRequired = @(
        "lingo-mcp.exe", "lingo-mcp.dll", "lingo-cli.dll", "SKILL.md",
        "app.ico", "app.png", "app-update.ico", "app-update.png",
        "Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll",
        "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll"
    )
    foreach ($name in $mcpRequired) {
        $p = Join-Path $mcpStageDir $name
        if (-not (Test-Path $p)) { throw "MCP publish is missing $name ($p)" }
    }
    if (Test-Path (Join-Path $mcpStageDir "Models")) {
        throw "MCP publish unexpectedly contains a Models folder."
    }

    if (Test-Path $mcpZipPath) { Remove-Item -Force $mcpZipPath }
    Write-Host "[zip] creating $mcpZipPath ..."
    Compress-Archive -Path $mcpStageDir -DestinationPath $mcpZipPath -CompressionLevel Optimal -Force
    if (-not (Test-Path $mcpZipPath)) { throw "MCP zip was not created: $mcpZipPath" }

    $mcpZipHash = (Get-FileHash -Algorithm SHA256 -Path $mcpZipPath).Hash
    [System.IO.File]::WriteAllText(
        $mcpHashPath,
        ("{0}  {1}`n" -f $mcpZipHash.ToLowerInvariant(), (Split-Path $mcpZipPath -Leaf)),
        [System.Text.Encoding]::ASCII)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $mcpArchive = [System.IO.Compression.ZipFile]::OpenRead($mcpZipPath)
    try {
        $mcpEntryCount = $mcpArchive.Entries.Count
        $exeEntry = $mcpArchive.Entries | Where-Object { $_.FullName -match '(^|[\\/])lingo-mcp\.exe$' }
        if (-not $exeEntry) { throw "MCP zip is missing lingo-mcp.exe" }
        $modelEntry = $mcpArchive.Entries | Where-Object { $_.FullName -match '\.onnx$' }
        if ($modelEntry) { throw "MCP zip must not contain model files: $($modelEntry.FullName)" }
    } finally {
        $mcpArchive.Dispose()
    }
    $mcpZipInfo = Get-Item $mcpZipPath
}

$agentZipHash = $null
$agentZipInfo = $null
$agentEntryCount = 0
if (-not $SkipAgent) {
    if (-not (Test-Path $agentProject)) { throw "Agent project is missing: $agentProject" }
    New-Item -ItemType Directory -Path $agentStageDir -Force | Out-Null

    Write-Host "[agent] publishing lingo-agent $Version..."
    $agentPublishArgs = @(
        "publish", $agentProject,
        "-c", $Config,
        "-r", $Runtime,
        "--nologo",
        "-o", $agentStageDir,
        "-p:Version=$Version",
        "-p:AssemblyVersion=$numericVersion",
        "-p:FileVersion=$numericVersion",
        "-p:InformationalVersion=$Version",
        "-p:DebugType=embedded",
        "-p:DebugSymbols=false"
    )
    if ($SelfContained) {
        $agentPublishArgs += "--self-contained"; $agentPublishArgs += "true"
    } else {
        $agentPublishArgs += "--self-contained"; $agentPublishArgs += "false"
    }
    Invoke-Native -Exe "dotnet" -Arguments $agentPublishArgs -What "dotnet publish Agent"

    Get-ChildItem -Path $agentStageDir -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -ieq ".pdb" -or $_.Extension -ieq ".lib" } |
        ForEach-Object { Remove-Item -Force $_.FullName }
    if (Test-Path (Join-Path $agentStageDir "Models")) {
        Remove-Item -Recurse -Force (Join-Path $agentStageDir "Models")
    }

    $agentRequired = @("lingo-agent.exe", "lingo-agent.dll", "README.md", "app.ico", "app.png")
    foreach ($name in $agentRequired) {
        $p = Join-Path $agentStageDir $name
        if (-not (Test-Path $p)) { throw "Agent publish is missing $name ($p)" }
    }

    if (Test-Path $agentZipPath) { Remove-Item -Force $agentZipPath }
    Write-Host "[zip] creating $agentZipPath ..."
    Compress-Archive -Path $agentStageDir -DestinationPath $agentZipPath -CompressionLevel Optimal -Force
    if (-not (Test-Path $agentZipPath)) { throw "Agent zip was not created: $agentZipPath" }

    $agentZipHash = (Get-FileHash -Algorithm SHA256 -Path $agentZipPath).Hash
    [System.IO.File]::WriteAllText(
        $agentHashPath,
        ("{0}  {1}`n" -f $agentZipHash.ToLowerInvariant(), (Split-Path $agentZipPath -Leaf)),
        [System.Text.Encoding]::ASCII)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $agentArchive = [System.IO.Compression.ZipFile]::OpenRead($agentZipPath)
    try {
        $agentEntryCount = $agentArchive.Entries.Count
        $exeEntry = $agentArchive.Entries | Where-Object { $_.FullName -match '(^|[\\/])lingo-agent\.exe$' }
        if (-not $exeEntry) { throw "Agent zip is missing lingo-agent.exe" }
        $modelEntry = $agentArchive.Entries | Where-Object { $_.FullName -match '\.onnx$' }
        if ($modelEntry) { throw "Agent zip must not contain model files: $($modelEntry.FullName)" }
    } finally {
        $agentArchive.Dispose()
    }
    $agentZipInfo = Get-Item $agentZipPath
}

$modelZipHash = $null
$modelZipInfo = $null
$modelEntryCount = 0
if (-not $SkipModels) {
    New-Item -ItemType Directory -Path (Join-Path $modelStageDir "Models") -Force | Out-Null
    foreach ($name in $modelFiles) {
        $destination = Join-Path $modelStageDir "Models\$name"
        $parent = Split-Path -Parent $destination
        if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        Copy-Item -Path (Join-Path $modelSourceDir $name) -Destination $destination -Force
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

    $manifestLines = @(
        "{",
        ("  `"version`": `"{0}`"," -f $Version),
        ("  `"archive`": `"{0}`"," -f (Split-Path $modelZipPath -Leaf)),
        ("  `"archiveSha256`": `"{0}`"," -f $modelZipHash.ToLowerInvariant()),
        "  `"files`": {"
    )
    $fileIndex = 0
    foreach ($name in $modelFiles) {
        $fileHash = (Get-FileHash -Algorithm SHA256 -Path (Join-Path $modelSourceDir $name)).Hash.ToLowerInvariant()
        $comma = if ($fileIndex -lt ($modelFiles.Count - 1)) { "," } else { "" }
        $manifestName = $name.Replace('\', '/')
        $manifestLines += ("    `"Models/{0}`": `"{1}`"{2}" -f $manifestName, $fileHash, $comma)
        $fileIndex++
    }
    $manifestLines += @("  }", "}")
    [System.IO.File]::WriteAllText(
        $modelManifestPath,
        (($manifestLines -join "`n") + "`n"),
        [System.Text.Encoding]::ASCII)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $modelArchive = [System.IO.Compression.ZipFile]::OpenRead($modelZipPath)
    try {
        $modelEntryCount = $modelArchive.Entries.Count
        foreach ($requiredModel in @("icon_detect_v3.onnx", "ocr/PP-OCRv6_det_small.onnx", "ocr/PP-OCRv6_rec_small.onnx", "ocr/ch_PP-OCRv5_det_mobile.onnx", "ocr/ch_PP-OCRv5_rec_mobile.onnx", "ocr/ch_PP-OCRv5_det_server.onnx", "ocr/ch_PP-OCRv5_rec_server.onnx", "ocr/ch_ppocr_mobile_v2.0_cls_infer.onnx")) {
            $requiredPattern = '(^|[\\/])Models[\\/]' + (($requiredModel -replace '/', '[\\/]') -replace '\.', '\.') + '$'
            $requiredEntry = $modelArchive.Entries | Where-Object { $_.FullName -match $requiredPattern }
            if (-not $requiredEntry) {
                throw "Model zip is missing Models/$requiredModel"
            }
        }
    } finally {
        $modelArchive.Dispose()
    }
    $modelZipInfo = Get-Item $modelZipPath
}

Write-Host ""
Write-Host "Publish completed."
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
if (-not $SkipMcp) {
    Write-Host ("  MCP zip        : {0}" -f $mcpZipInfo.FullName)
    Write-Host ("  MCP zip size   : {0:N0} bytes, {1} entries" -f $mcpZipInfo.Length, $mcpEntryCount)
    Write-Host ("  MCP SHA256     : {0}" -f $mcpZipHash.ToLowerInvariant())
    Write-Host ("  MCP checksum   : {0}" -f $mcpHashPath)
} else {
    Write-Host "  MCP zip        : skipped (-SkipMcp)"
}
if (-not $SkipAgent) {
    Write-Host ("  Agent zip      : {0}" -f $agentZipInfo.FullName)
    Write-Host ("  Agent zip size : {0:N0} bytes, {1} entries" -f $agentZipInfo.Length, $agentEntryCount)
    Write-Host ("  Agent SHA256   : {0}" -f $agentZipHash.ToLowerInvariant())
    Write-Host ("  Agent checksum : {0}" -f $agentHashPath)
} else {
    Write-Host "  Agent zip      : skipped (-SkipAgent)"
}
if (-not $SkipModels) {
    Write-Host ("  Model zip      : {0}" -f $modelZipInfo.FullName)
    Write-Host ("  Model zip size : {0:N0} bytes, {1} entries" -f $modelZipInfo.Length, $modelEntryCount)
    Write-Host ("  Model SHA256   : {0}" -f $modelZipHash.ToLowerInvariant())
    Write-Host ("  Model checksum : {0}" -f $modelHashPath)
    Write-Host ("  Model manifest : {0}" -f $modelManifestPath)
} else {
    Write-Host "  Model zip      : skipped (-SkipModels)"
}
if (-not $SkipCli) {
    Write-Host ("  Staging dir    : {0}" -f $stageDir)
}
if (-not $SkipMcp) {
    Write-Host ("  MCP staging    : {0}" -f $mcpStageDir)
}
if (-not $SkipAgent) {
    Write-Host ("  Agent staging  : {0}" -f $agentStageDir)
}

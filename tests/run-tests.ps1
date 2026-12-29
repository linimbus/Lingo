# Black-box CLI contract and capability tests for lingo-cli.
# Checks command-line validation, OCR, element detection, screenshot and JSON output contracts.
# Keep this file ASCII-only; Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param(
    [string]$Exe = "",
    [string]$Model = "",
    [switch]$KeepTemp,
    [switch]$SkipScreenshot
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($env:LINGO_OCR_MODEL_DIR)) {
    $defaultOcrDir = Join-Path $repoRoot "models\ocr"
    if (Test-Path $defaultOcrDir) { $env:LINGO_OCR_MODEL_DIR = $defaultOcrDir }
}
$script:TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("lingo-cli-tests-" + [Guid]::NewGuid().ToString("N"))
$script:Passed = 0
$script:Failed = 0
$script:Skipped = 0
$script:SkipRequested = $false
$script:SkipReason = ""

function Write-Info([string]$Message) {
    Write-Host "[info] $Message"
}

function Quote-Arg([string]$Arg) {
    if ($null -eq $Arg) { return '""' }
    if ($Arg.Length -eq 0) { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    $escaped = $Arg -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Invoke-Cli {
    param([string[]]$Arguments, [string]$StdinText = $null)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $script:ExePath
    $psi.Arguments = (($Arguments | ForEach-Object { Quote-Arg $_ }) -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardErrorEncoding = New-Object System.Text.UTF8Encoding($false)

    $proc = [System.Diagnostics.Process]::Start($psi)
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if ($null -ne $StdinText) {
        $proc.StandardInput.Write($StdinText)
    }
    $proc.StandardInput.Close()
    if (-not $proc.WaitForExit(180000)) {
        try { $proc.Kill() } catch { }
        throw "CLI command timed out: $($Arguments -join ' ')"
    }

    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        Stdout   = $outTask.Result
        Stderr   = $errTask.Result
    }
}

function Get-CliJson {
    param([string[]]$Arguments)
    $res = Invoke-Cli -Arguments $Arguments
    if ($res.ExitCode -ne 0) {
        throw "Expected exit code 0 but got $($res.ExitCode) for [$($Arguments -join ' ')]. stderr=$($res.Stderr.Trim())"
    }
    if ([string]::IsNullOrWhiteSpace($res.Stdout)) {
        throw "Expected JSON on stdout for [$($Arguments -join ' ')]"
    }
    try {
        return ($res.Stdout | ConvertFrom-Json)
    }
    catch {
        throw "Invalid JSON output for [$($Arguments -join ' ')]: $($_.Exception.Message)"
    }
}

function Invoke-Chain {
    param($Chain, [switch]$ViaStdin)
    $jsonText = $Chain | ConvertTo-Json -Depth 30 -Compress
    if ($ViaStdin) {
        return Invoke-Cli -Arguments @() -StdinText $jsonText
    }
    $path = Join-Path $script:TempDir ("chain-" + [Guid]::NewGuid().ToString("N") + ".json")
    [System.IO.File]::WriteAllText($path, $jsonText, [System.Text.Encoding]::UTF8)
    return Invoke-Cli -Arguments @($path)
}

function Invoke-ChainText {
    param([string]$JsonText, [switch]$ViaStdin)
    if ($ViaStdin) {
        return Invoke-Cli -Arguments @() -StdinText $JsonText
    }
    $path = Join-Path $script:TempDir ("chain-" + [Guid]::NewGuid().ToString("N") + ".json")
    [System.IO.File]::WriteAllText($path, $JsonText, [System.Text.Encoding]::UTF8)
    return Invoke-Cli -Arguments @($path)
}

function Get-ChainJson {
    param($Chain, [switch]$ViaStdin)
    $res = Invoke-Chain -Chain $Chain -ViaStdin:$ViaStdin
    if ($res.ExitCode -ne 0) {
        throw "Expected exit code 0 but got $($res.ExitCode). stderr=$($res.Stderr.Trim()) stdout=$($res.Stdout.Trim())"
    }
    if ([string]::IsNullOrWhiteSpace($res.Stdout)) {
        throw "Expected JSON on stdout"
    }
    try {
        return ($res.Stdout | ConvertFrom-Json)
    }
    catch {
        throw "Invalid JSON output: $($_.Exception.Message)"
    }
}

function Get-StepJson {
    param($Json, [int]$Index = 0)
    $steps = @($Json.steps)
    if ($steps.Count -le $Index) {
        throw "Missing step index $Index (steps=$($steps.Count))"
    }
    $step = $steps[$Index]
    if (-not $step.ok) {
        throw "Step $Index ($($step.action)) failed: $($step.error)"
    }
    return $step
}

function Get-ActionJson {
    param($Chain, [int]$Index = 0)
    $json = Get-ChainJson -Chain $Chain
    return (Get-StepJson -Json $json -Index $Index)
}

function Assert-StepFails {
    param($Step, [string]$Context)
    $res = Invoke-Chain -Chain @{ steps = @($Step) }
    Assert-ExitCode $res 1 $Context
    $json = $res.Stdout | ConvertFrom-Json
    Assert-Equal $json.ok $false "$Context ok"
    Assert-Equal @($json.steps).Count 1 "$Context steps count"
    Assert-Equal $json.steps[0].ok $false "$Context step ok"
    Assert-True (-not [string]::IsNullOrWhiteSpace($json.steps[0].error)) "$Context error message"
    return $json.steps[0]
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function Assert-Equal {
    param($Actual, $Expected, [string]$Message)
    if ($Actual -ne $Expected) {
        throw "$Message (expected=$Expected, actual=$Actual)"
    }
}

function Assert-ExitCode {
    param($Result, [int]$Expected, [string]$Context)
    if ($Result.ExitCode -ne $Expected) {
        throw "$Context expected exit code $Expected but got $($Result.ExitCode). stderr=$($Result.Stderr.Trim())"
    }
}

function Assert-HasProperty {
    param($Object, [string]$Name, [string]$Context)
    if ($null -eq $Object.PSObject.Properties[$Name]) {
        throw "$Context missing property '$Name'"
    }
}

function Assert-NoProperty {
    param($Object, [string]$Name, [string]$Context)
    if ($null -ne $Object.PSObject.Properties[$Name]) {
        throw "$Context should not contain property '$Name'"
    }
}

function Assert-ValidBox {
    param($Box, [int]$MaxWidth, [int]$MaxHeight, [string]$Context)
    Assert-HasProperty $Box "x" $Context
    Assert-HasProperty $Box "y" $Context
    Assert-HasProperty $Box "width" $Context
    Assert-HasProperty $Box "height" $Context
    Assert-HasProperty $Box "centerX" $Context
    Assert-HasProperty $Box "centerY" $Context
    Assert-True ($Box.width -gt 0 -and $Box.height -gt 0) "$Context width/height must be positive"
    Assert-True ($Box.x -ge 0 -and $Box.y -ge 0) "$Context x/y must be non-negative"
    Assert-True ($Box.right -le $MaxWidth -and $Box.bottom -le $MaxHeight) "$Context box exceeds bounds ${MaxWidth}x${MaxHeight}"
    Assert-True ($Box.centerX -ge $Box.x -and $Box.centerX -le $Box.right) "$Context centerX out of box"
    Assert-True ($Box.centerY -ge $Box.y -and $Box.centerY -le $Box.bottom) "$Context centerY out of box"
}

function Assert-OcrShape {
    param($Json, [int]$FullWidth, [int]$FullHeight, [string]$Context)
    Assert-HasProperty $Json "text" $Context
    Assert-HasProperty $Json "hasText" $Context
    Assert-HasProperty $Json "lines" $Context
    Assert-HasProperty $Json "words" $Context
    Assert-HasProperty $Json "region" $Context
    Assert-Equal $Json.fullWidth $FullWidth "$Context fullWidth"
    Assert-Equal $Json.fullHeight $FullHeight "$Context fullHeight"
    Assert-Equal $Json.lineCount (@($Json.lines).Count) "$Context lineCount"
    Assert-Equal $Json.wordCount (@($Json.words).Count) "$Context wordCount"
    Assert-True ([string]$Json.engine -match '^PP-OCRv[56]$') "$Context engine unexpected: $($Json.engine)"
    Assert-HasProperty $Json.processing "backend" "$Context processing.backend"
    Assert-True (@("directml", "cpu") -contains [string]$Json.processing.backend) "$Context processing.backend unexpected value $($Json.processing.backend)"
    foreach ($word in @($Json.words)) {
        Assert-ValidBox $word $FullWidth $FullHeight "$Context word"
    }
    foreach ($line in @($Json.lines)) {
        Assert-ValidBox $line $FullWidth $FullHeight "$Context line"
    }
}

function Assert-ElementShape {
    param($Elements, [int]$FullWidth, [int]$FullHeight, [bool]$ExpectNoLabels, [string]$Context)
    $list = @($Elements)
    foreach ($element in $list) {
        Assert-HasProperty $element "type" $Context
        Assert-HasProperty $element "label" $Context
        Assert-HasProperty $element "text" $Context
        Assert-HasProperty $element "confidence" $Context
        Assert-True ($element.type -eq "button" -or $element.type -eq "icon") "$Context unexpected element type '$($element.type)'"
        Assert-True ($element.confidence -ge 0 -and $element.confidence -le 1) "$Context confidence out of range"
        Assert-ValidBox $element $FullWidth $FullHeight "$Context element"
        if ($ExpectNoLabels) {
            Assert-Equal $element.label "" "$Context label should be empty with --no-fusion"
            Assert-Equal $element.text "" "$Context text should be empty with --no-fusion"
        }
    }
}

function Assert-ScreenshotShape {
    param($Json, [string]$Selection, [int]$Width, [int]$Height, [string]$Context)
    Assert-HasProperty $Json "screenshot" $Context
    $shot = $Json.screenshot
    Assert-Equal $shot.selection $Selection "$Context screenshot.selection"
    Assert-True ($shot.width -ge $Width -and $shot.height -ge $Height) "$Context screenshot dimensions smaller than requested region"
    Assert-True ($shot.width -gt 0 -and $shot.height -gt 0) "$Context screenshot dimensions must be positive"
    Assert-Equal $Json.fullWidth $shot.width "$Context fullWidth matches screenshot.width"
    Assert-Equal $Json.fullHeight $shot.height "$Context fullHeight matches screenshot.height"
}

function Normalize-Text([string]$Text) {
    if ($null -eq $Text) { return "" }
    return (($Text -replace '\s+', '')).ToLowerInvariant()
}

function Test-OcrLanguageAvailable([string]$LanguageTag) {
    if ([string]::IsNullOrWhiteSpace($LanguageTag) -or $LanguageTag -ieq "auto") {
        return $true
    }
    foreach ($installed in @($script:OcrLanguages)) {
        if ([string]$installed -ieq $LanguageTag) { return $true }
    }
    return $false
}

function Assert-ContainsExpected {
    param([string]$Text, $MustContain, [string]$Context)
    $normalized = Normalize-Text $Text
    foreach ($needle in @($MustContain)) {
        $expected = Normalize-Text ([string]$needle)
        if (-not $normalized.Contains($expected)) {
            throw "$Context missing expected text '$needle'. actual text: $Text"
        }
    }
}

function Assert-FixtureElementExpectations {
    param($Json, $Case, [string]$Context)
    Assert-HasProperty $Json "elements" $Context
    Assert-HasProperty $Json.elements "elements" "$Context elements object"
    Assert-HasProperty $Json.elements "processing" "$Context elements object"
    $list = @($Json.elements.elements)
    $count = $list.Count
    Assert-Equal $Json.elements.elementCount $count "$Context elementCount"
    Assert-True ($count -ge [int]$Case.elements.minCount) "$Context elementCount $count below expected minimum $($Case.elements.minCount)"
    Assert-True ($count -le [int]$Case.elements.maxCount) "$Context elementCount $count above expected maximum $($Case.elements.maxCount)"
    Assert-ElementShape $list ([int]$Case.width) ([int]$Case.height) $false "$Context"

    $labelsProp = $Case.elements.PSObject.Properties["mustContainLabels"]
    if ($null -ne $labelsProp -and $null -ne $labelsProp.Value) {
        $labelText = Normalize-Text ((@($list | ForEach-Object { [string]$_.label })) -join "`n")
        foreach ($expectedLabel in @($labelsProp.Value)) {
            $needle = Normalize-Text ([string]$expectedLabel)
            if (-not $labelText.Contains($needle)) {
                throw "$Context missing expected element label '$expectedLabel'. labels: $labelText"
            }
        }
    }

    $typesProp = $Case.elements.PSObject.Properties["mustContainTypes"]
    if ($null -ne $typesProp -and $null -ne $typesProp.Value) {
        $types = @($list | ForEach-Object { [string]$_.type })
        foreach ($expectedType in @($typesProp.Value)) {
            if ($types -notcontains [string]$expectedType) {
                throw "$Context missing expected element type '$expectedType'. types found: $($types -join ',')"
            }
        }
    }

    $processing = $Json.elements.processing
    Assert-Equal $processing.engine "Microsoft.ML.OnnxRuntime" "$Context processing.engine"
    Assert-Equal $processing.backend "cpu" "$Context processing.backend"
    Assert-Equal $processing.requestedBackend "cpu" "$Context processing.requestedBackend"
    Assert-Equal $processing.modelName "icon_detect_v3.onnx" "$Context processing.modelName"
    Assert-Equal $processing.inputWidth ([int]$Case.inputSize) "$Context processing.inputWidth"
    Assert-Equal $processing.inputHeight ([int]$Case.inputSize) "$Context processing.inputHeight"
}

function Skip([string]$Reason) {
    $script:SkipRequested = $true
    $script:SkipReason = $Reason
}

function Run-Test {
    param([string]$Name, [scriptblock]$Body)
    $script:SkipRequested = $false
    $script:SkipReason = ""
    try {
        & $Body | Out-Null
        if ($script:SkipRequested) {
            $script:Skipped++
            Write-Host "[SKIP] $Name - $($script:SkipReason)"
        }
        else {
            $script:Passed++
            Write-Host "[PASS] $Name"
        }
    }
    catch {
        $script:Failed++
        Write-Host "[FAIL] $Name - $($_.Exception.Message)"
    }
}

function Resolve-CliExe {
    if (-not [string]::IsNullOrWhiteSpace($Exe)) {
        if (-not (Test-Path $Exe)) { throw "Specified CLI executable does not exist: $Exe" }
        return (Resolve-Path $Exe).Path
    }

    $candidates = @(
        (Join-Path $repoRoot "src\bin\Debug\net10.0-windows10.0.19041.0\lingo-cli.exe"),
        (Join-Path $repoRoot "src\bin\Release\net10.0-windows10.0.19041.0\win-x64\lingo-cli.exe"),
        (Join-Path $repoRoot "src\bin\Release\net10.0-windows10.0.19041.0\lingo-cli.exe")
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return (Resolve-Path $candidate).Path }
    }

    Write-Info "lingo-cli.exe not found; building Debug..."
    $project = Join-Path $repoRoot "src\Lingo.csproj"
    & dotnet build $project -c Debug --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
    $built = Join-Path $repoRoot "src\bin\Debug\net10.0-windows10.0.19041.0\lingo-cli.exe"
    if (-not (Test-Path $built)) { throw "CLI executable not found after build: $built" }
    return (Resolve-Path $built).Path
}

function Resolve-ModelPath {
    if (-not [string]::IsNullOrWhiteSpace($Model)) {
        if (Test-Path $Model) { return (Resolve-Path $Model).Path }
        Write-Info "Specified model does not exist; element tests will be skipped: $Model"
        return $null
    }

    $envModel = $env:LINGO_ICON_MODEL
    if (-not [string]::IsNullOrWhiteSpace($envModel) -and (Test-Path $envModel)) {
        return (Resolve-Path $envModel).Path
    }

    $candidates = @(
        (Join-Path $repoRoot "models\icon_detect_v3.onnx"),
        (Join-Path (Split-Path -Parent $script:ExePath) "Models\icon_detect_v3.onnx")
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return (Resolve-Path $candidate).Path }
    }

    return $null
}

function New-FixtureImages {
    Add-Type -AssemblyName System.Drawing

    $ocrPath = Join-Path $script:TempDir "ocr-sample.png"
    $bitmap = New-Object System.Drawing.Bitmap 1000, 420
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([System.Drawing.Color]::White)
        $graphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $font = New-Object System.Drawing.Font("Arial", 64, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel))
        $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::Black)
        try {
            $graphics.DrawString("LINGO CLI", $font, $brush, 60, 60)
            $graphics.DrawString("OCR TEST 12345", $font, $brush, 60, 190)
        }
        finally {
            $brush.Dispose()
            $font.Dispose()
        }
    }
    finally {
        $graphics.Dispose()
    }
    $bitmap.Save($ocrPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()

    $elementsPath = Join-Path $script:TempDir "elements-sample.png"
    $bitmap = New-Object System.Drawing.Bitmap 640, 400
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([System.Drawing.Color]::FromArgb(32, 32, 36))
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $colors = @(
            [System.Drawing.Color]::FromArgb(64, 140, 255),
            [System.Drawing.Color]::FromArgb(255, 120, 70),
            [System.Drawing.Color]::FromArgb(80, 200, 120),
            [System.Drawing.Color]::FromArgb(230, 200, 60)
        )
        for ($i = 0; $i -lt 4; $i++) {
            $x = 40 + ($i * 150)
            $brush = New-Object System.Drawing.SolidBrush($colors[$i])
            try {
                $graphics.FillRectangle($brush, $x, 50, 100, 100)
                $graphics.FillEllipse($brush, $x + 25, 190, 50, 50)
            }
            finally {
                $brush.Dispose()
            }
        }
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 4)
        try {
            $graphics.DrawRectangle($pen, 40, 280, 240, 70)
            $graphics.DrawRectangle($pen, 360, 280, 240, 70)
        }
        finally {
            $pen.Dispose()
        }
    }
    finally {
        $graphics.Dispose()
    }
    $bitmap.Save($elementsPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()

    return [pscustomobject]@{
        OcrImage      = $ocrPath
        ElementsImage = $elementsPath
    }
}

try {
    New-Item -ItemType Directory -Path $script:TempDir -Force | Out-Null

    $script:ExePath = Resolve-CliExe
    $script:ModelPath = Resolve-ModelPath
    Write-Info "CLI executable: $($script:ExePath)"
    if ($script:ModelPath) {
        Write-Info "Icon model: $($script:ModelPath)"
    }
    else {
        Write-Info "Icon model not found; element/screenshot-element positive tests will be skipped."
    }

    $fixtures = New-FixtureImages
    $ocrImage = $fixtures.OcrImage
    $elementsImage = $fixtures.ElementsImage

    $script:InfoJson = Get-ActionJson -Chain @{
        compact = $true
        steps = @(@{ action = "info" })
    }

    $ocrLanguages = @($script:InfoJson.ocrLanguages)
    $script:OcrLanguages = $ocrLanguages
    $script:OcrLanguage = $null
    if ($ocrLanguages -contains "en-US") {
        $script:OcrLanguage = "en-US"
    }
    elseif ($ocrLanguages.Count -gt 0) {
        $script:OcrLanguage = [string]$ocrLanguages[0]
    }
    if ($script:OcrLanguage) {
        Write-Info "OCR language for tests: $($script:OcrLanguage)"
    }
    else {
        Write-Info "No OCR language installed; OCR positive tests will be skipped."
    }

    # ---------------------------------------------------------------------
    # CLI contract and input validation
    # ---------------------------------------------------------------------

    Run-Test "help_describes_unified_json_interface" {
        $res = Invoke-Cli -Arguments @("--help")
        Assert-ExitCode $res 0 "--help"
        Assert-True ($res.Stdout -match "steps") "--help missing steps"
        Assert-True ($res.Stdout -match "analyze") "--help missing analyze action"
        Assert-True ($res.Stdout -match "screenshot") "--help missing screenshot action"
        Assert-True ($res.Stdout -match "ocr") "--help missing ocr action"
        Assert-True ($res.Stdout -match "elements") "--help missing elements action"
        Assert-True ($res.Stdout -match "info") "--help missing info action"
        Assert-True ($res.Stdout -notmatch "lingo-cli analyze") "--help still documents analyze subcommand"
        Assert-True ($res.Stdout -notmatch "--window-process") "--help still documents old CLI options"
    }

    Run-Test "version_output" {
        $res = Invoke-Cli -Arguments @("--version")
        Assert-ExitCode $res 0 "--version"
        Assert-True ($res.Stdout.Trim() -match '^lingo-cli \d+\.\d+\.\d+') "Unexpected version output: $($res.Stdout.Trim())"
    }

    Run-Test "single_json_input_only" {
        $cases = @(
            @("--json", "{}"),
            @("--dry-run"),
            @("--file", "actions.json"),
            @("gui", "actions.json"),
            @("analyze", $ocrImage),
            @("screenshot", "--ocr"),
            @("info", "--compact")
        )
        foreach ($case in $cases) {
            $res = Invoke-Cli -Arguments $case
            Assert-ExitCode $res 2 ($case -join " ")
            Assert-True (-not [string]::IsNullOrWhiteSpace($res.Stderr)) "Expected stderr for $($case -join ' ')"
        }
    }

    Run-Test "json_file_and_stdin_input" {
        $chain = @{
            compact = $true
            dryRun = $true
            steps = @(@{ action = "cursor" })
        }
        $fileRes = Invoke-Chain -Chain $chain
        Assert-ExitCode $fileRes 0 "json file input"
        $fileJson = $fileRes.Stdout | ConvertFrom-Json
        Assert-Equal $fileJson.ok $true "json file ok"
        Assert-Equal $fileJson.dryRun $true "json file dryRun"

        $stdinRes = Invoke-Chain -Chain $chain -ViaStdin
        Assert-ExitCode $stdinRes 0 "stdin input"
        $stdinJson = $stdinRes.Stdout | ConvertFrom-Json
        Assert-Equal $stdinJson.ok $true "stdin ok"
        Assert-Equal $stdinJson.dryRun $true "stdin dryRun"
    }

    Run-Test "json_input_validation" {
        $missingFile = Invoke-Cli -Arguments @((Join-Path $script:TempDir "missing-chain.json"))
        Assert-ExitCode $missingFile 1 "missing JSON file"

        $invalidPath = Join-Path $script:TempDir "chain-invalid.json"
        [System.IO.File]::WriteAllText($invalidPath, "{ not valid json", [System.Text.Encoding]::UTF8)
        $invalid = Invoke-Cli -Arguments @($invalidPath)
        Assert-ExitCode $invalid 2 "invalid JSON"

        $emptyStdin = Invoke-Cli -Arguments @() -StdinText ""
        Assert-ExitCode $emptyStdin 2 "empty stdin"

        $notObject = Invoke-ChainText -JsonText '[]'
        Assert-ExitCode $notObject 2 "non-object root"

        $missingSteps = Invoke-ChainText -JsonText '{"dryRun":true}'
        Assert-ExitCode $missingSteps 2 "missing steps"

        $emptySteps = Invoke-ChainText -JsonText '{"steps":[]}'
        Assert-ExitCode $emptySteps 2 "empty steps"

        $unknownRoot = Invoke-ChainText -JsonText '{"steps":[{"action":"cursor"}],"unknownRoot":1}'
        Assert-ExitCode $unknownRoot 2 "unknown root field"

        $oldOptionRoot = Invoke-ChainText -JsonText '{"steps":[{"action":"cursor"}],"no-cache":true}'
        Assert-ExitCode $oldOptionRoot 2 "old option name in root"
    }

    Run-Test "invalid_action_option_values_rejected" {
        $cases = @(
            @{ action = "analyze"; image = $ocrImage; ocr = $true; backend = "gpu" },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; confidence = 1.5 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; confidence = 0.001 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; iou = 0.99 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; maxDetections = 0 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; maxDetections = 301 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; inputSize = 650 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; inputSize = 100 },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; region = "1,2,3" },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; region = "-1,0,10,10" },
            @{ action = "analyze"; image = $ocrImage; ocr = $true; region = "900,0,200,200" }
        )
        $i = 0
        foreach ($step in $cases) {
            $failed = Assert-StepFails -Step $step -Context ("invalid option case #" + $i)
            Assert-HasProperty $failed "error" ("invalid option case #" + $i)
            $i++
        }
    }

    Run-Test "output_selection_validation" {
        $failed = Assert-StepFails -Step @{ action = "analyze"; image = $ocrImage; ocr = $true; elements = $true; fusion = $false } -Context "fusion false with ocr"
        Assert-True ($failed.error -match "fusion|noFusion") "fusion false error message"
        $failedNoFusion = Assert-StepFails -Step @{ action = "analyze"; image = $ocrImage; ocr = $true; noFusion = $true } -Context "noFusion with ocr"
        Assert-True ($failedNoFusion.error -match "fusion|noFusion") "noFusion error message"
    }

    Run-Test "gui_chain_dry_run" {
        $chain = @{
            compact = $true
            dryRun = $true
            stopOnError = $true
            delayBetweenMs = @{ min = 1; max = 3 }
            steps = @(
                @{ action = "cursor" },
                @{ action = "windows"; process = "LingoNoSuchProcess" },
                @{ action = "clipboard"; operation = "get" },
                @{ action = "click"; x = 5; y = 5; modifiers = @("Ctrl"); delayBeforeMs = @{ min = 1; max = 5 } },
                @{ action = "wait-for"; process = "Weixin"; timeout = 100 },
                @{ action = "wait"; ms = 20 }
            )
        }
        $json = Get-ChainJson -Chain $chain
        Assert-Equal $json.action "chain" "gui_chain_dry_run action"
        Assert-Equal $json.ok $true "gui_chain_dry_run ok"
        Assert-Equal $json.dryRun $true "gui_chain_dry_run dryRun"
        Assert-Equal $json.stepCount 6 "gui_chain_dry_run stepCount"
        Assert-Equal $json.completed 6 "gui_chain_dry_run completed"
        Assert-Equal $json.failed 0 "gui_chain_dry_run failed"
        $steps = @($json.steps)
        Assert-Equal $steps.Count 6 "gui_chain_dry_run steps count"
        Assert-True ($steps[3].delayBeforeMs -ge 1 -and $steps[3].delayBeforeMs -le 5) "gui_chain delayBefore range"
        Assert-True ($steps[3].delayAfterMs -ge 1 -and $steps[3].delayAfterMs -le 3) "gui_chain delayAfter range"
        Assert-Equal $steps[4].evaluated $false "gui_chain wait-for dryRun not evaluated"
    }

    Run-Test "launch_dry_run_has_no_side_effects" {
        $step = Get-ActionJson -Chain @{
            compact = $true
            dryRun = $true
            steps = @(@{ action = "launch"; target = "nonexistent-lingo-test.exe"; args = @("--demo"); waitProcess = "nonexistent-lingo-test"; focus = $true })
        }
        Assert-Equal $step.evaluated $false "launch dryRun evaluated"
        Assert-Equal $step.target "nonexistent-lingo-test.exe" "launch dryRun target"
        Assert-Equal $step.focus $true "launch dryRun focus"
        Assert-Equal $step.pid $null "launch dryRun pid"
        Assert-Equal $step.window $null "launch dryRun window"
    }

    Run-Test "gui_chain_validation_and_safety" {
        $unknownRes = Invoke-ChainText -JsonText '{"dryRun":true,"compact":true,"steps":[{"action":"no-such-action"},{"action":"cursor"}]}'
        Assert-ExitCode $unknownRes 1 "unknown action"
        $unknownJson = $unknownRes.Stdout | ConvertFrom-Json
        Assert-Equal $unknownJson.ok $false "unknown action ok"
        Assert-Equal $unknownJson.failed 1 "unknown action failed"
        Assert-Equal $unknownJson.stoppedEarly $true "unknown action stoppedEarly"
        Assert-True (-not [string]::IsNullOrWhiteSpace($unknownJson.steps[0].error)) "unknown action error message"

        $deniedChain = @{
            compact = $true
            dryRun = $true
            stopOnError = $false
            denyActions = @("cursor")
            steps = @(
                @{ action = "no-such-action" },
                @{ action = "cursor" }
            )
        }
        $deniedRes = Invoke-Chain -Chain $deniedChain
        Assert-ExitCode $deniedRes 1 "deny actions"
        $deniedJson = $deniedRes.Stdout | ConvertFrom-Json
        Assert-Equal @($deniedJson.steps).Count 2 "deny actions continue after unknown action"
        Assert-Equal $deniedJson.failed 2 "deny actions failed count"

        $allowChain = @{
            compact = $true
            dryRun = $true
            stopOnError = $false
            allowActions = @("cursor")
            steps = @(
                @{ action = "cursor" },
                @{ action = "click"; x = 5; y = 5 }
            )
        }
        $allowRes = Invoke-Chain -Chain $allowChain
        Assert-ExitCode $allowRes 1 "allow actions"
        $allowJson = $allowRes.Stdout | ConvertFrom-Json
        Assert-Equal $allowJson.completed 1 "allow actions completed"
        Assert-Equal $allowJson.failed 1 "allow actions failed"

        $dangerChain = @{
            compact = $true
            dryRun = $true
            blockDangerousKeys = $true
            steps = @(@{ action = "key"; keys = "Alt+F4" })
        }
        $dangerRes = Invoke-Chain -Chain $dangerChain
        Assert-ExitCode $dangerRes 1 "block dangerous keys"
        $dangerJson = $dangerRes.Stdout | ConvertFrom-Json
        Assert-True ($dangerJson.steps[0].error -match "Alt\+F4") "dangerous key error message"
    }

    Run-Test "gui_visual_action_dry_run" {
        $shotPath = Join-Path $script:TempDir "visual-dryrun.png"
        $chain = @{
            compact = $true
            dryRun = $true
            steps = @(
                @{ action = "screenshot"; savePath = $shotPath; region = @{ x = 0; y = 0; width = 100; height = 80 } },
                @{ action = "ocr"; language = "en-US"; noCache = $true },
                @{ action = "find-text"; query = "LINGO"; matchMode = "regex"; ignoreCase = $false; maxResults = 5 },
                @{ action = "elements"; fusion = $true; inputSize = 640 },
                @{ action = "find-element"; label = "send"; type = "button" },
                @{ action = "screenshot"; process = "LingoNoSuchProcess"; fullscreen = $true }
            )
        }
        $json = Get-ChainJson -Chain $chain
        Assert-Equal $json.ok $true "gui_visual_dryrun ok"
        Assert-Equal $json.stepCount 6 "gui_visual_dryrun stepCount"
        Assert-Equal $json.completed 6 "gui_visual_dryrun completed"
        $steps = @($json.steps)
        Assert-Equal $steps.Count 6 "gui_visual_dryrun steps count"
        foreach ($step in $steps) {
            Assert-Equal $step.evaluated $false "gui_visual_dryrun $($step.action) evaluated"
        }
        Assert-Equal $steps[0].saved $false "gui_visual_dryrun screenshot saved"
        Assert-Equal $steps[0].savePath $shotPath "gui_visual_dryrun savePath"
        Assert-True (-not (Test-Path $shotPath)) "gui_visual_dryrun should not create image"
        Assert-Equal @($steps[2].matches).Count 0 "gui_visual_dryrun find-text matches"
        Assert-Equal @($steps[3].elements).Count 0 "gui_visual_dryrun elements"
        Assert-Equal @($steps[4].matches).Count 0 "gui_visual_dryrun find-element matches"
    }

    Run-Test "gui_visual_action_validation" {
        $chain = @{
            compact = $true
            dryRun = $true
            stopOnError = $false
            steps = @(
                @{ action = "find-text" },
                @{ action = "find-text"; query = "x"; matchMode = "bad" },
                @{ action = "find-element" },
                @{ action = "screenshot"; fullscreen = $true; region = "0,0,10,10" },
                @{ action = "ocr"; windowCapture = "bad" }
            )
        }
        $res = Invoke-Chain -Chain $chain
        Assert-ExitCode $res 1 "gui_visual_validation exit"
        $json = $res.Stdout | ConvertFrom-Json
        Assert-Equal $json.failed 5 "gui_visual_validation failed count"
        Assert-Equal @($json.steps).Count 5 "gui_visual_validation steps count"
        foreach ($step in @($json.steps)) {
            Assert-True (-not [string]::IsNullOrWhiteSpace($step.error)) "gui_visual_validation error for $($step.action)"
        }

        $denyChain = @{
            compact = $true
            dryRun = $true
            denyActions = @("ocr")
            steps = @(@{ action = "ocr" })
        }
        $denied = Invoke-Chain -Chain $denyChain
        Assert-ExitCode $denied 1 "gui_visual deny actions"
        $deniedJson = $denied.Stdout | ConvertFrom-Json
        Assert-True (-not [string]::IsNullOrWhiteSpace($deniedJson.steps[0].error)) "gui_visual deny action error"
    }

    Run-Test "gui_visual_actions_ocr" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $region = @{ x = 0; y = 0; width = 200; height = 120 }
        $chain = @{
            compact = $true
            steps = @(
                @{ action = "screenshot"; region = $region },
                @{ action = "ocr"; language = $script:OcrLanguage; region = $region; noCache = $true },
                @{ action = "find-text"; query = "^.*$"; matchMode = "regex"; ignoreCase = $true; maxResults = 3; language = $script:OcrLanguage; region = $region; noCache = $true }
            )
        }
        $json = Get-ChainJson -Chain $chain
        Assert-Equal $json.ok $true "gui_visual_ocr ok"
        Assert-Equal $json.completed 3 "gui_visual_ocr completed"
        $steps = @($json.steps)
        Assert-Equal $steps[0].evaluated $true "gui_visual_ocr screenshot evaluated"
        Assert-Equal $steps[0].width 200 "gui_visual_ocr screenshot width"
        Assert-Equal $steps[0].height 120 "gui_visual_ocr screenshot height"
        Assert-Equal $steps[1].evaluated $true "gui_visual_ocr evaluated"
        Assert-HasProperty $steps[1] "hasText" "gui_visual_ocr hasText"
        Assert-Equal $steps[1].region.width 200 "gui_visual_ocr region width"
        Assert-Equal $steps[1].region.height 120 "gui_visual_ocr region height"
        Assert-Equal $steps[2].evaluated $true "gui_visual_find_text evaluated"
        Assert-HasProperty $steps[2] "matches" "gui_visual_find_text matches"
        Assert-HasProperty $steps[2] "originX" "gui_visual_find_text originX"
    }

    Run-Test "gui_visual_actions_elements" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        $region = @{ x = 0; y = 0; width = 300; height = 200 }
        $chain = @{
            compact = $true
            steps = @(
                @{ action = "elements"; model = $script:ModelPath; backend = "cpu"; inputSize = 320; region = $region; noCache = $true },
                @{ action = "find-element"; model = $script:ModelPath; backend = "cpu"; inputSize = 320; type = "icon"; region = $region; noCache = $true }
            )
        }
        $json = Get-ChainJson -Chain $chain
        Assert-Equal $json.ok $true "gui_visual_elements ok"
        Assert-Equal $json.completed 2 "gui_visual_elements completed"
        $steps = @($json.steps)
        Assert-Equal $steps[0].evaluated $true "gui_visual_elements evaluated"
        Assert-HasProperty $steps[0] "elements" "gui_visual_elements elements"
        Assert-HasProperty $steps[0] "processing" "gui_visual_elements processing"
        Assert-Equal $steps[0].region.width 300 "gui_visual_elements region width"
        Assert-Equal $steps[1].evaluated $true "gui_visual_find_element evaluated"
        Assert-HasProperty $steps[1] "matches" "gui_visual_find_element matches"
        Assert-HasProperty $steps[1] "count" "gui_visual_find_element count"
    }

    Run-Test "screenshot_option_validation" {
        Assert-StepFails -Step @{ action = "screenshot"; screen = "display-x" } -Context "screenshot invalid screen" | Out-Null
        Assert-StepFails -Step @{ action = "screenshot"; screen = 999 } -Context "screenshot out-of-range screen index" | Out-Null
        Assert-StepFails -Step @{ action = "screenshot"; fullscreen = $true; region = "0,0,10,10" } -Context "screenshot fullscreen with region" | Out-Null
        Assert-StepFails -Step @{ action = "screenshot"; region = "0,0,0,10" } -Context "screenshot invalid region" | Out-Null
    }

    Run-Test "info_reports_environment" {
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "info" })
        }
        Assert-HasProperty $json "version" "info"
        Assert-HasProperty $json "ocrLanguages" "info"
        Assert-HasProperty $json "ocrEngine" "info"
        Assert-Equal $json.ocrEngine "PP-OCRv6" "info ocrEngine"
        Assert-HasProperty $json "ocrModelVersion" "info"
        Assert-Equal $json.ocrModelVersion "PP-OCRv6" "info ocrModelVersion"
        Assert-HasProperty $json "ocrModelTier" "info"
        Assert-Equal $json.ocrModelTier "small" "info ocrModelTier"
        Assert-HasProperty $json "ocrModelTiers" "info"
        Assert-True (@($json.ocrModelTiers) -contains "small") "info ocrModelTiers missing small"
        Assert-True (@($json.ocrModelTiers) -contains "mobile") "info ocrModelTiers missing mobile"
        Assert-True (@($json.ocrModelTiers) -contains "server") "info ocrModelTiers missing server"
        Assert-HasProperty $json "ocrModelAvailable" "info"
        Assert-HasProperty $json "ocrModelDirectory" "info"
        Assert-HasProperty $json "inferenceCacheIdleMinutes" "info"
        Assert-Equal $json.inferenceCacheIdleMinutes 60 "info inferenceCacheIdleMinutes"
        Assert-HasProperty $json "screens" "info"
        Assert-HasProperty $json "virtualScreen" "info"
        Assert-HasProperty $json "modelAvailable" "info"
        Assert-HasProperty $json "dataDirectory" "info"
        Assert-HasProperty $json "secureDesktop" "info"
        Assert-HasProperty $json "foregroundWindow" "info"
        Assert-True (@($json.screens).Count -ge 1) "info should report at least one screen"
    }

    # ---------------------------------------------------------------------
    # OCR capability
    # ---------------------------------------------------------------------

    Run-Test "ocr_basic_image" {
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "ocr"; image = $ocrImage; language = $script:OcrLanguage; noCache = $true })
        }
        Assert-OcrShape $json 1000 420 "ocr_basic_image"
        Assert-True $json.hasText "OCR result should contain text"
        Assert-True ($json.text -match "LINGO") "OCR text should contain LINGO; actual: $($json.text)"
        Assert-True ($json.text -match "12345") "OCR text should contain 12345; actual: $($json.text)"
        Assert-NoProperty $json "elements" "ocr_basic_image"
        Assert-NoProperty $json "screenshot" "ocr_basic_image"
        Assert-Equal $json.cacheHit $false "ocr_basic_image cacheHit"
        Assert-Equal $json.region.x 0 "ocr_basic_image region.x"
        Assert-Equal $json.region.y 0 "ocr_basic_image region.y"
        Assert-Equal $json.region.width 1000 "ocr_basic_image region.width"
        Assert-Equal $json.region.height 420 "ocr_basic_image region.height"
    }

    Run-Test "ocr_region_absolute_coordinates" {
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "ocr"; image = $ocrImage; language = $script:OcrLanguage; region = "40,40,900,300"; noCache = $true })
        }
        Assert-OcrShape $json 1000 420 "ocr_region"
        Assert-Equal $json.region.x 40 "ocr_region region.x"
        Assert-Equal $json.region.y 40 "ocr_region region.y"
        Assert-Equal $json.region.width 900 "ocr_region region.width"
        Assert-Equal $json.region.height 300 "ocr_region region.height"
        Assert-True ($json.text -match "LINGO") "OCR region text should contain LINGO; actual: $($json.text)"
        Assert-True (@($json.lines).Count -ge 1) "OCR region should contain at least one line"
        foreach ($line in @($json.lines)) {
            Assert-True ($line.x -ge 40 -and $line.y -ge 40) "region line starts outside requested region"
            Assert-True ($line.right -le 940 -and $line.bottom -le 340) "region line extends outside requested region"
        }
    }

    Run-Test "ocr_output_file_and_compact" {
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $outputPath = Join-Path $script:TempDir "ocr-output.json"
        $res = Invoke-Chain -Chain @{
            compact = $true
            output = $outputPath
            steps = @(@{ action = "ocr"; image = $ocrImage; language = $script:OcrLanguage; noCache = $true })
        }
        Assert-ExitCode $res 0 "ocr output"
        Assert-True ([string]::IsNullOrWhiteSpace($res.Stdout)) "ocr output should not write JSON to stdout"
        Assert-True (Test-Path $outputPath) "ocr output file was not created"
        $raw = [System.IO.File]::ReadAllText($outputPath, [System.Text.Encoding]::UTF8)
        Assert-True (-not [string]::IsNullOrWhiteSpace($raw)) "ocr output file is empty"
        $json = $raw | ConvertFrom-Json
        $step = Get-StepJson -Json $json
        Assert-OcrShape $step 1000 420 "ocr_output_file"
        Assert-True ($step.text -match "LINGO") "ocr output file text should contain LINGO"
    }

    Run-Test "ocr_disk_cache_hit" {
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $cacheDir = Join-Path $script:TempDir "ocr-cache"
        $chain = @{
            compact = $true
            cacheDir = $cacheDir
            steps = @(@{ action = "ocr"; image = $ocrImage; language = $script:OcrLanguage })
        }
        $first = Get-ActionJson -Chain $chain
        $second = Get-ActionJson -Chain $chain
        Assert-Equal $first.cacheHit $false "first OCR run should miss cache"
        Assert-Equal $second.cacheHit $true "second OCR run should hit cache"
        Assert-Equal $second.text $first.text "cached OCR text should match"
    }

    Run-Test "ocr_model_tiers_small_mobile_server" {
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $tiers = @(
            @{ Tier = "small"; Version = "PP-OCRv6"; Det = "PP-OCRv6_det_small.onnx"; Rec = "PP-OCRv6_rec_small.onnx" },
            @{ Tier = "mobile"; Version = "PP-OCRv5"; Det = "ch_PP-OCRv5_det_mobile.onnx"; Rec = "ch_PP-OCRv5_rec_mobile.onnx" },
            @{ Tier = "server"; Version = "PP-OCRv5"; Det = "ch_PP-OCRv5_det_server.onnx"; Rec = "ch_PP-OCRv5_rec_server.onnx" }
        )
        foreach ($case in $tiers) {
            $json = Get-ActionJson -Chain @{
                compact = $true
                steps = @(@{
                    action = "ocr"
                    image = $ocrImage
                    language = $script:OcrLanguage
                    noCache = $true
                    vision = @{ ocrModelTier = $case.Tier; backend = "cpu" }
                })
            }
            Assert-OcrShape $json 1000 420 ("ocr_tier_" + $case.Tier)
            Assert-True ($json.text -match "LINGO") "$($case.Tier) tier OCR text should contain LINGO; actual: $($json.text)"
            Assert-Equal $json.engine $case.Version "$($case.Tier) tier engine"
            Assert-Equal $json.processing.modelTier $case.Tier "$($case.Tier) tier modelTier"
            Assert-Equal $json.processing.modelVersion $case.Version "$($case.Tier) tier modelVersion"
            Assert-Equal $json.processing.backend "cpu" "$($case.Tier) tier backend"
            Assert-Equal $json.processing.detModel $case.Det "$($case.Tier) tier detModel"
            Assert-Equal $json.processing.recModel $case.Rec "$($case.Tier) tier recModel"
        }
    }

    # ---------------------------------------------------------------------
    # Element detection capability
    # ---------------------------------------------------------------------

    Run-Test "elements_only_no_fusion" {
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; image = $elementsImage; elements = $true; fusion = $false; model = $script:ModelPath; backend = "cpu"; inputSize = 320; noCache = $true })
        }
        Assert-HasProperty $json "elements" "elements_only"
        Assert-HasProperty $json "processing" "elements_only"
        Assert-NoProperty $json "text" "elements_only"
        Assert-Equal $json.elementCount (@($json.elements).Count) "elements_only elementCount"
        Assert-ElementShape $json.elements 640 400 $true "elements_only"
        Assert-Equal $json.processing.engine "Microsoft.ML.OnnxRuntime" "elements_only engine"
        Assert-Equal $json.processing.backend "cpu" "elements_only backend"
        Assert-Equal $json.processing.requestedBackend "cpu" "elements_only requestedBackend"
        Assert-Equal $json.cacheHit $false "elements_only cacheHit"
        Assert-Equal $json.region.width 640 "elements_only region.width"
        Assert-Equal $json.region.height 400 "elements_only region.height"
    }

    Run-Test "analyze_default_returns_ocr_and_elements" {
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; image = $ocrImage; language = $script:OcrLanguage; model = $script:ModelPath; backend = "cpu"; inputSize = 320; noCache = $true })
        }
        Assert-OcrShape $json 1000 420 "analyze_default"
        Assert-HasProperty $json "elements" "analyze_default"
        Assert-HasProperty $json.elements "elements" "analyze_default elements object"
        Assert-HasProperty $json.elements "processing" "analyze_default elements object"
        Assert-Equal $json.elements.elementCount (@($json.elements.elements).Count) "analyze_default nested elementCount"
        Assert-ElementShape $json.elements.elements 1000 420 $false "analyze_default"
        Assert-Equal $json.elements.processing.backend "cpu" "analyze_default elements backend"
        Assert-True ($json.text -match "LINGO") "analyze_default OCR text should contain LINGO"
    }

    Run-Test "analyze_elements_region" {
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; image = $elementsImage; elements = $true; fusion = $false; region = "20,20,400,260"; model = $script:ModelPath; backend = "cpu"; inputSize = 320; noCache = $true })
        }
        Assert-HasProperty $json "elements" "elements_region"
        Assert-Equal $json.region.x 20 "elements_region region.x"
        Assert-Equal $json.region.y 20 "elements_region region.y"
        Assert-Equal $json.region.width 400 "elements_region region.width"
        Assert-Equal $json.region.height 260 "elements_region region.height"
        Assert-Equal $json.fullWidth 640 "elements_region fullWidth"
        Assert-Equal $json.fullHeight 400 "elements_region fullHeight"
        Assert-Equal $json.elementCount (@($json.elements).Count) "elements_region elementCount"
        foreach ($element in @($json.elements)) {
            Assert-True ($element.x -ge 20 -and $element.y -ge 20) "elements_region element starts outside requested region"
            Assert-True ($element.right -le 420 -and $element.bottom -le 280) "elements_region element extends outside requested region"
        }
    }

    Run-Test "root_defaults_apply_to_steps" {
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $chain = @{
            compact = $true
            language = $script:OcrLanguage
            model = $script:ModelPath
            backend = "cpu"
            inputSize = 320
            noCache = $true
            steps = @(
                @{ action = "info" },
                @{ action = "analyze"; image = $elementsImage; elements = $true; fusion = $false }
            )
        }
        $json = Get-ChainJson -Chain $chain
        Assert-Equal $json.completed 2 "root defaults completed"
        $steps = @($json.steps)
        Assert-Equal $steps[0].modelAvailable $true "root defaults info modelAvailable"
        Assert-Equal $steps[0].configuredBackend "cpu" "root defaults info backend"
        Assert-HasProperty $steps[1] "elements" "root defaults analyze elements"
        Assert-Equal $steps[1].processing.backend "cpu" "root defaults analyze backend"
        Assert-Equal $steps[1].processing.inputWidth 320 "root defaults analyze inputWidth"
        Assert-Equal $steps[1].cacheHit $false "root defaults analyze cacheHit"
    }

    # ---------------------------------------------------------------------
    # Screenshot capability
    # ---------------------------------------------------------------------

    Run-Test "screenshot_region_ocr" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; ocr = $true; region = @{ x = 0; y = 0; width = 320; height = 240 }; language = $script:OcrLanguage; noCache = $true })
        }
        Assert-ScreenshotShape $json "primary" 320 240 "screenshot_region_ocr"
        Assert-OcrShape $json $json.screenshot.width $json.screenshot.height "screenshot_region_ocr"
        Assert-Equal $json.region.x 0 "screenshot_region_ocr region.x"
        Assert-Equal $json.region.y 0 "screenshot_region_ocr region.y"
        Assert-Equal $json.region.width 320 "screenshot_region_ocr region.width"
        Assert-Equal $json.region.height 240 "screenshot_region_ocr region.height"
        Assert-NoProperty $json "elements" "screenshot_region_ocr"
    }

    Run-Test "screenshot_all_screens_metadata" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; screen = "all"; region = @{ x = 0; y = 0; width = 160; height = 120 }; ocr = $true; language = $script:OcrLanguage; noCache = $true })
        }
        Assert-ScreenshotShape $json "all" 160 120 "screenshot_all"
        Assert-Equal $json.screenshot.screenIndex -1 "screenshot_all screenIndex"
        Assert-Equal $json.screenshot.deviceName "all" "screenshot_all deviceName"
        Assert-OcrShape $json $json.screenshot.width $json.screenshot.height "screenshot_all"
    }

    Run-Test "screenshot_fullscreen_ocr" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; fullscreen = $true; ocr = $true; language = $script:OcrLanguage; noCache = $true })
        }
        Assert-ScreenshotShape $json "primary" 1 1 "screenshot_fullscreen"
        Assert-Equal $json.region.x 0 "screenshot_fullscreen region.x"
        Assert-Equal $json.region.y 0 "screenshot_fullscreen region.y"
        Assert-Equal $json.region.width $json.screenshot.width "screenshot_fullscreen region.width"
        Assert-Equal $json.region.height $json.screenshot.height "screenshot_fullscreen region.height"
        Assert-OcrShape $json $json.screenshot.width $json.screenshot.height "screenshot_fullscreen"
    }

    Run-Test "screenshot_elements_only" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; elements = $true; fusion = $false; region = @{ x = 0; y = 0; width = 320; height = 240 }; model = $script:ModelPath; backend = "cpu"; inputSize = 320; noCache = $true })
        }
        Assert-ScreenshotShape $json "primary" 320 240 "screenshot_elements"
        Assert-HasProperty $json "elements" "screenshot_elements"
        Assert-NoProperty $json "text" "screenshot_elements"
        Assert-Equal $json.elementCount (@($json.elements).Count) "screenshot_elements elementCount"
        Assert-ElementShape $json.elements $json.screenshot.width $json.screenshot.height $true "screenshot_elements"
        Assert-Equal $json.processing.backend "cpu" "screenshot_elements backend"
    }

    Run-Test "screenshot_default_returns_ocr_and_elements" {
        if ($SkipScreenshot) { Skip "screenshot tests skipped"; return }
        if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
        if (-not $script:OcrLanguage) { Skip "no OCR language installed"; return }
        $json = Get-ActionJson -Chain @{
            compact = $true
            steps = @(@{ action = "analyze"; region = @{ x = 0; y = 0; width = 160; height = 120 }; language = $script:OcrLanguage; model = $script:ModelPath; backend = "cpu"; inputSize = 320; noCache = $true })
        }
        Assert-ScreenshotShape $json "primary" 160 120 "screenshot_default"
        Assert-OcrShape $json $json.screenshot.width $json.screenshot.height "screenshot_default"
        Assert-HasProperty $json "elements" "screenshot_default"
        Assert-HasProperty $json.elements "elements" "screenshot_default elements object"
        Assert-Equal $json.elements.elementCount (@($json.elements.elements).Count) "screenshot_default nested elementCount"
        Assert-ElementShape $json.elements.elements $json.screenshot.width $json.screenshot.height $false "screenshot_default"
    }

    # ---------------------------------------------------------------------
    # Rich screenshot fixtures compared against expected JSON
    # ---------------------------------------------------------------------

    $fixturesRoot = Join-Path $PSScriptRoot "fixtures"
    $expectedDir = Join-Path $fixturesRoot "expected"
    $expectedFiles = @(Get-ChildItem -Path $expectedDir -Filter "*.json" | Sort-Object Name)
    Assert-True ($expectedFiles.Count -ge 1) "No expected screenshot fixture files found under $expectedDir"

    foreach ($expectedFile in $expectedFiles) {
        $case = [System.IO.File]::ReadAllText($expectedFile.FullName, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        $caseName = [string]$case.name
        $caseImage = Join-Path $fixturesRoot ([string]$case.image)
        $caseLanguage = [string]$case.language

        Run-Test ("fixture_" + $caseName + "_ocr") {
            if (-not (Test-Path $caseImage)) { throw "Missing fixture image: $caseImage" }
            if (-not (Test-OcrLanguageAvailable $caseLanguage)) {
                Skip "OCR language not installed: $caseLanguage"; return
            }

            $step = @{ action = "ocr"; image = $caseImage; noCache = $true }
            if (-not [string]::IsNullOrWhiteSpace($caseLanguage) -and $caseLanguage -ine "auto") {
                $step["language"] = $caseLanguage
            }
            $json = Get-ActionJson -Chain @{ compact = $true; steps = @($step) }
            Assert-OcrShape $json ([int]$case.width) ([int]$case.height) ("fixture_" + $caseName)
            Assert-True $json.hasText "fixture $caseName should contain OCR text"
            Assert-True (@($json.lines).Count -ge [int]$case.ocr.minLines) "fixture $caseName lineCount below expected minimum $($case.ocr.minLines)"
            Assert-True (@($json.words).Count -ge [int]$case.ocr.minWords) "fixture $caseName wordCount below expected minimum $($case.ocr.minWords)"
            Assert-ContainsExpected $json.text $case.ocr.mustContain ("fixture_" + $caseName)
            Assert-Equal $json.region.x 0 ("fixture_" + $caseName + " region.x")
            Assert-Equal $json.region.y 0 ("fixture_" + $caseName + " region.y")
            Assert-Equal $json.region.width ([int]$case.width) ("fixture_" + $caseName + " region.width")
            Assert-Equal $json.region.height ([int]$case.height) ("fixture_" + $caseName + " region.height")
            Assert-NoProperty $json "elements" ("fixture_" + $caseName)
            Assert-NoProperty $json "screenshot" ("fixture_" + $caseName)
        }

        Run-Test ("fixture_" + $caseName + "_ocr_elements") {
            if (-not $script:ModelPath) { Skip "icon_detect_v3.onnx not available"; return }
            if (-not (Test-Path $caseImage)) { throw "Missing fixture image: $caseImage" }
            if (-not (Test-OcrLanguageAvailable $caseLanguage)) {
                Skip "OCR language not installed: $caseLanguage"; return
            }

            $step = @{
                action = "analyze"
                image = $caseImage
                ocr = $true
                elements = $true
                model = $script:ModelPath
                backend = "cpu"
                inputSize = [int]$case.inputSize
                noCache = $true
            }
            if (-not [string]::IsNullOrWhiteSpace($caseLanguage) -and $caseLanguage -ine "auto") {
                $step["language"] = $caseLanguage
            }
            $json = Get-ActionJson -Chain @{ compact = $true; steps = @($step) }
            Assert-OcrShape $json ([int]$case.width) ([int]$case.height) ("fixture_" + $caseName + "_combined")
            Assert-True $json.hasText "fixture $caseName combined result should contain OCR text"
            Assert-True (@($json.lines).Count -ge [int]$case.ocr.minLines) "fixture $caseName lineCount below expected minimum $($case.ocr.minLines)"
            Assert-True (@($json.words).Count -ge [int]$case.ocr.minWords) "fixture $caseName wordCount below expected minimum $($case.ocr.minWords)"
            Assert-ContainsExpected $json.text $case.ocr.mustContain ("fixture_" + $caseName + "_combined")
            Assert-FixtureElementExpectations $json $case ("fixture_" + $caseName + "_combined")
            Assert-NoProperty $json "screenshot" ("fixture_" + $caseName + "_combined")
        }
    }
}
finally {
    if (-not $KeepTemp -and (Test-Path $script:TempDir)) {
        try { Remove-Item -Recurse -Force $script:TempDir } catch { }
    }
    elseif ($KeepTemp) {
        Write-Info "Temporary test directory kept: $($script:TempDir)"
    }
}

Write-Host ""
Write-Host "Test summary: passed=$($script:Passed), failed=$($script:Failed), skipped=$($script:Skipped)"
if ($script:Failed -gt 0) { exit 1 }
exit 0

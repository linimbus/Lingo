# Black-box contract tests for lingo-mcp (headless HTTP MCP endpoint).
# Keep this file ASCII-only; Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param(
    [string]$Exe = "",
    [switch]$KeepTemp
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($env:LINGO_OCR_MODEL_DIR)) {
    $defaultOcrDir = Join-Path $repoRoot "models\ocr"
    if (Test-Path $defaultOcrDir) { $env:LINGO_OCR_MODEL_DIR = $defaultOcrDir }
}
$script:TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("lingo-mcp-tests-" + [Guid]::NewGuid().ToString("N"))
$script:Passed = 0
$script:Failed = 0
$script:Skipped = 0
$script:Process = $null

function Write-Info([string]$Message) { Write-Host "[info] $Message" }

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-Equal($Actual, $Expected, [string]$Message) {
    if ($Actual -ne $Expected) {
        throw "$Message (expected [$Expected], got [$Actual])"
    }
}

function Run-Test([string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        $script:Passed++
        Write-Host "[PASS] $Name" -ForegroundColor Green
    }
    catch {
        $script:Failed++
        Write-Host "[FAIL] $Name - $($_.Exception.Message)" -ForegroundColor Red
    }
}

function Quote-Arg([string]$Arg) {
    if ($null -eq $Arg -or $Arg.Length -eq 0) { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    return '"' + ($Arg -replace '"', '\"') + '"'
}

function Resolve-McpExe {
    if (-not [string]::IsNullOrWhiteSpace($Exe)) {
        if (-not (Test-Path $Exe)) { throw "MCP executable not found: $Exe" }
        return (Resolve-Path $Exe).Path
    }

    $candidates = @(
        (Join-Path $repoRoot "src\Mcp\bin\Debug\net10.0-windows10.0.19041.0\lingo-mcp.exe"),
        (Join-Path $repoRoot "src\Mcp\bin\Release\net10.0-windows10.0.19041.0\win-x64\lingo-mcp.exe"),
        (Join-Path $repoRoot "src\Mcp\bin\Release\net10.0-windows10.0.19041.0\lingo-mcp.exe")
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return $candidate }
    }

    Write-Info "lingo-mcp.exe not found; building Debug..."
    & dotnet build (Join-Path $repoRoot "src\Mcp\Lingo.Mcp.csproj") -c Debug --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet build MCP failed" }
    $built = $candidates[0]
    if (-not (Test-Path $built)) { throw "Built MCP executable not found: $built" }
    return $built
}

function Get-FreePort {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        return ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    }
    finally {
        $listener.Stop()
    }
}

function Invoke-Http {
    param(
        [string]$Url,
        [string]$Method = "GET",
        [hashtable]$Headers = @{},
        [string]$Body = ""
    )
    $request = [System.Net.HttpWebRequest]::Create($Url)
    $request.Method = $Method
    $request.Timeout = 30000
    $request.ReadWriteTimeout = 30000
    foreach ($key in $Headers.Keys) {
        $request.Headers[$key] = [string]$Headers[$key]
    }
    if ($Body.Length -gt 0) {
        $request.ContentType = "application/json"
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Body)
        $request.ContentLength = $bytes.Length
        $stream = $request.GetRequestStream()
        try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Close() }
    }

    $response = $null
    try {
        $response = $request.GetResponse()
    }
    catch [System.Net.WebException] {
        $response = $_.Exception.Response
        if ($null -eq $response) { throw }
    }

    try {
        $status = [int]$response.StatusCode
        $reader = New-Object System.IO.StreamReader($response.GetResponseStream(), [System.Text.Encoding]::UTF8)
        try { $text = $reader.ReadToEnd() } finally { $reader.Close() }
        $json = $null
        if (-not [string]::IsNullOrWhiteSpace($text)) {
            try { $json = $text | ConvertFrom-Json } catch { }
        }
        return [pscustomobject]@{ Status = $status; Body = $text; Json = $json }
    }
    finally {
        $response.Close()
    }
}

function Invoke-Rpc {
    param([string]$Method, $Params, $Id = 1, [string]$Token)
    $payload = [ordered]@{
        jsonrpc = "2.0"
        id = $Id
        method = $Method
    }
    if ($null -ne $Params) { $payload["params"] = $Params }
    $body = $payload | ConvertTo-Json -Depth 30 -Compress
    $headers = @{}
    if (-not [string]::IsNullOrWhiteSpace($Token)) {
        $encoded = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes("lingo:$Token"))
        $headers["Authorization"] = "Basic $encoded"
    }
    return Invoke-Http -Url "$script:BaseUrl/mcp" -Method "POST" -Headers $headers -Body $body
}

function Invoke-ToolCall {
    param($Arguments, [string]$Token, $Id = 10)
    $rp = Invoke-Rpc -Method "tools/call" -Id $Id -Token $Token -Params ([ordered]@{
        name = "lingo_run_chain"
        arguments = $Arguments
    })
    Assert-Equal $rp.Status 200 "tools/call HTTP status"
    Assert-True ($null -ne $rp.Json.result) "tools/call missing result"
    $toolResult = $rp.Json.result
    $text = [string]$toolResult.content[0].text
    Assert-True (-not [string]::IsNullOrWhiteSpace($text)) "tools/call missing content text"
    $inner = $text | ConvertFrom-Json
    return [pscustomobject]@{ Tool = $toolResult; Inner = $inner }
}

function Wait-Health {
    param([int]$TimeoutMs = 15000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($script:Process.HasExited) {
            throw "lingo-mcp exited early with code $($script:Process.ExitCode)"
        }
        try {
            $res = Invoke-Http -Url "$script:BaseUrl/health"
            if ($res.Status -eq 200) { return $res }
        }
        catch { }
        Start-Sleep -Milliseconds 200
    }
    throw "lingo-mcp health check timed out"
}

try {
    $exePath = Resolve-McpExe
    Write-Info "MCP executable: $exePath"
    New-Item -ItemType Directory -Path $script:TempDir -Force | Out-Null
    $script:BaseUrl = "http://127.0.0.1:$(Get-FreePort)"
    $configPath = Join-Path $script:TempDir "mcp.json"
    $dataDir = Join-Path $script:TempDir "data"
    $config = [ordered]@{
        bindAddress = "127.0.0.1"
        port = ([Uri]$script:BaseUrl).Port
        authEnabled = $true
        authUsername = "lingo"
        authToken = ""
        dataDirectory = $dataDir
        ocrCacheEnabled = $true
        elementCacheEnabled = $true
        ocrModelTier = "small"
        ocrModelDirectory = ""
        elementModelPath = ""
        inferenceBackend = "auto"
        inferenceCacheIdleMinutes = 60
        autoStart = $false
        autoUpdate = $false
        startServerOnLaunch = $true
        minimizeToTray = $true
    }
    [System.IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8)

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.Arguments = "--headless --config $(Quote-Arg $configPath)"
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $script:Process = [System.Diagnostics.Process]::Start($psi)

    $health = Wait-Health
    $loadedConfig = Get-Content -Path $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $script:Token = [string]$loadedConfig.authToken

    Run-Test "health_endpoint" {
        Assert-Equal $health.Json.ok $true "health ok"
        Assert-Equal $health.Json.service "lingo-mcp" "health service"
        Assert-Equal $health.Json.authRequired $true "health authRequired"
    }

    Run-Test "random_token_generated_on_load" {
        Assert-True ($script:Token.Length -ge 20) "token should be generated and persisted"
    }

    Run-Test "unauthorized_rejected" {
        $res = Invoke-Rpc -Method "ping" -Params $null -Id 1 -Token ""
        Assert-Equal $res.Status 401 "unauthorized status"
        Assert-Equal $res.Json.error "unauthorized" "unauthorized error"
    }

    Run-Test "bearer_token_auth" {
        $body = @{ jsonrpc = "2.0"; id = 2; method = "ping" } | ConvertTo-Json -Compress
        $res = Invoke-Http -Url "$script:BaseUrl/mcp" -Method "POST" -Headers @{ Authorization = "Bearer $($script:Token)" } -Body $body
        Assert-Equal $res.Status 200 "bearer status"
        Assert-True ($null -ne $res.Json.result) "bearer missing result"
    }

    Run-Test "initialize_and_notification" {
        $res = Invoke-Rpc -Method "initialize" -Id 1 -Token $script:Token -Params ([ordered]@{
            protocolVersion = "2025-03-26"
            capabilities = @{}
            clientInfo = @{ name = "lingo-mcp-tests"; version = "1.0.0" }
        })
        Assert-Equal $res.Status 200 "initialize status"
        Assert-Equal $res.Json.result.protocolVersion "2025-03-26" "protocolVersion"
        Assert-Equal $res.Json.result.serverInfo.name "lingo-mcp" "serverInfo.name"
        Assert-True ($null -ne $res.Json.result.capabilities.tools) "tools capability"

        $notify = Invoke-Rpc -Method "notifications/initialized" -Params $null -Id $null -Token $script:Token
        Assert-Equal $notify.Status 202 "notification status"
        Assert-Equal $notify.Body "" "notification empty body"
    }

    Run-Test "tools_list_contract" {
        $res = Invoke-Rpc -Method "tools/list" -Params @{} -Id 2 -Token $script:Token
        Assert-Equal $res.Status 200 "tools/list status"
        $tools = @($res.Json.result.tools)
        Assert-Equal $tools.Count 1 "tool count"
        Assert-Equal $tools[0].name "lingo_run_chain" "tool name"
        Assert-True (@($tools[0].inputSchema.required) -contains "steps") "schema requires steps"
        Assert-True ($null -ne $tools[0].inputSchema.properties.steps) "schema has steps"
        Assert-True ($null -ne $tools[0].inputSchema.properties.vision) "schema has compact vision options"
        Assert-True ($null -ne $tools[0].inputSchema.properties.window) "schema has shared window selector"
        $schemaJson = $tools[0].inputSchema | ConvertTo-Json -Depth 40 -Compress
        Assert-True ($schemaJson -notmatch '"screenshot"') "schema still exposes screenshot action"
        Assert-True ($schemaJson -notmatch '"savePath"') "schema still exposes savePath option"
    }

    Run-Test "screenshot_action_removed_via_mcp" {
        $call = Invoke-ToolCall -Token $script:Token -Id 8 -Arguments ([ordered]@{
            compact = $true
            dryRun = $true
            steps = @(@{ action = "screenshot"; region = @{ x = 0; y = 0; width = 100; height = 80 } })
        })
        Assert-Equal $call.Tool.isError $true "screenshot removed isError"
        Assert-Equal $call.Inner.ok $false "screenshot removed ok"
        Assert-True ([string]$call.Inner.steps[0].error -match "screenshot") "screenshot removed error should mention action"
    }

    Run-Test "call_info_chain" {
        $call = Invoke-ToolCall -Token $script:Token -Id 3 -Arguments ([ordered]@{
            compact = $true
            steps = @(@{ action = "info" })
        })
        Assert-Equal $call.Tool.isError $false "info isError"
        Assert-Equal $call.Inner.ok $true "info ok"
        Assert-Equal $call.Inner.action "chain" "info action"
        Assert-Equal $call.Inner.steps[0].action "info" "info step action"
        Assert-Equal $call.Inner.steps[0].ok $true "info step ok"
        Assert-Equal $call.Inner.steps[0].dataDirectory $dataDir "info dataDirectory"
        Assert-Equal $call.Inner.steps[0].ocrModelTier "small" "info ocrModelTier"
        Assert-Equal $call.Inner.steps[0].ocrEngine "PP-OCRv6" "info ocrEngine"
        Assert-True (@($call.Inner.steps[0].ocrModelTiers) -contains "small") "info ocrModelTiers small"
        Assert-True (@($call.Inner.steps[0].ocrModelTiers) -contains "mobile") "info ocrModelTiers mobile"
        Assert-True (@($call.Inner.steps[0].ocrModelTiers) -contains "server") "info ocrModelTiers server"
        Assert-True ($null -ne $call.Tool.structuredContent) "structuredContent present"
        Assert-Equal $call.Tool.structuredContent.ok $true "structuredContent ok"
    }

    Run-Test "default_cache_settings_written" {
        $settingsPath = Join-Path $dataDir "settings.json"
        Assert-True (Test-Path $settingsPath) "settings.json should be created"
        $settings = Get-Content -Path $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-Equal $settings.ocrCacheEnabled $true "ocrCacheEnabled"
        Assert-Equal $settings.elementCacheEnabled $true "elementCacheEnabled"
        Assert-Equal $settings.ocrModelTier "small" "ocrModelTier"
        Assert-Equal $settings.elementDetectionBackend "auto" "elementDetectionBackend"
        Assert-Equal $settings.useDirectML $true "useDirectML"
        Assert-Equal $settings.inferenceCacheIdleMinutes 60 "inferenceCacheIdleMinutes"
        Assert-Equal $settings.elementModelPath "" "elementModelPath"
    }

    Run-Test "shared_ppocr_chain_works" {
        $fixture = Join-Path $repoRoot "tests\fixtures\screenshots\login-en.png"
        if (-not (Test-Path $fixture)) { return }
        if (-not (Test-Path (Join-Path $repoRoot "models\ocr\PP-OCRv6_det_small.onnx"))) { return }
        $call = Invoke-ToolCall -Token $script:Token -Id 6 -Arguments ([ordered]@{
            compact = $true
            steps = @(@{
                action = "ocr"
                image = $fixture
                language = "en-US"
                noCache = $true
            })
        })
        Assert-Equal $call.Tool.isError $false "OCR isError"
        Assert-Equal $call.Inner.ok $true "OCR ok"
        Assert-Equal $call.Inner.steps[0].engine "PP-OCRv6" "OCR engine"
        Assert-Equal $call.Inner.steps[0].processing.modelTier "small" "OCR modelTier"
        Assert-True ([string]$call.Inner.steps[0].text -match "LINGO") "OCR text should contain LINGO"

        $optionCall = Invoke-ToolCall -Token $script:Token -Id 7 -Arguments ([ordered]@{
            compact = $true
            steps = @(@{
                action = "info"
                vision = @{ ocrModelTier = "server" }
            })
        })
        Assert-Equal $optionCall.Inner.ok $true "OCR option info ok"
        Assert-Equal $optionCall.Inner.steps[0].ocrModelTier "server" "OCR option tier"
        Assert-Equal $optionCall.Inner.steps[0].ocrEngine "PP-OCRv5" "OCR option engine"
    }

    Run-Test "dry_run_visual_chain" {
        $call = Invoke-ToolCall -Token $script:Token -Id 4 -Arguments ([ordered]@{
            compact = $true
            steps = @(@{ action = "analyze"; ocr = $true; elements = $true; dryRun = $true })
        })
        Assert-Equal $call.Tool.isError $false "dry-run isError"
        Assert-Equal $call.Inner.ok $true "dry-run ok"
        Assert-Equal $call.Inner.steps[0].dryRun $true "dry-run flag"
    }

    Run-Test "invalid_chain_returns_json_error" {
        $call = Invoke-ToolCall -Token $script:Token -Id 5 -Arguments ([ordered]@{
            compact = $true
            steps = @()
        })
        Assert-Equal $call.Tool.isError $true "invalid chain isError"
        Assert-Equal $call.Inner.ok $false "invalid chain ok"
        Assert-Equal $call.Inner.usageError $true "invalid chain usageError"
        Assert-Equal $call.Inner.exitCode 2 "invalid chain exitCode"
    }

    Run-Test "jsonrpc_parse_error" {
        $encoded = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes("lingo:$($script:Token)"))
        $res = Invoke-Http -Url "$script:BaseUrl/mcp" -Method "POST" -Headers @{ Authorization = "Basic $encoded" } -Body "{bad json"
        Assert-Equal $res.Status 200 "parse error HTTP status"
        Assert-Equal $res.Json.error.code -32700 "parse error code"
    }
}
finally {
    if ($null -ne $script:Process) {
        try {
            if (-not $script:Process.HasExited) {
                $script:Process.Kill()
                $script:Process.WaitForExit(5000) | Out-Null
            }
        }
        catch { }
        try { $script:Process.Dispose() } catch { }
    }
    if (-not $KeepTemp) {
        try { Remove-Item -Recurse -Force $script:TempDir -ErrorAction SilentlyContinue } catch { }
    } else {
        Write-Info "Kept temp directory: $script:TempDir"
    }
}

Write-Host ""
Write-Host ("MCP tests: {0} passed, {1} failed, {2} skipped" -f $script:Passed, $script:Failed, $script:Skipped)
if ($script:Failed -gt 0 -or $script:Passed -eq 0) { exit 1 }
exit 0

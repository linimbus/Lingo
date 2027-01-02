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

function Resolve-DbTool {
    $candidates = @(
        (Join-Path $repoRoot "tests\McpDbTool\bin\Debug\net10.0\lingo-mcp-dbtool.exe"),
        (Join-Path $repoRoot "tests\McpDbTool\bin\Release\net10.0\lingo-mcp-dbtool.exe")
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return $candidate }
    }

    Write-Info "lingo-mcp-dbtool.exe not found; building Debug..."
    & dotnet build (Join-Path $repoRoot "tests\McpDbTool\McpDbTool.csproj") -c Debug --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet build McpDbTool failed" }
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return $candidate }
    }
    throw "Built McpDbTool executable not found"
}

function Get-DbScalar([string]$DatabasePath, [string]$Sql) {
    $output = & $script:DbTool get $DatabasePath $Sql
    if ($LASTEXITCODE -ne 0) { throw "DB query failed: $output" }
    return ($output -join "")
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

function Invoke-McpTool {
    param([string]$Name, $Arguments = $null, [string]$Token, [int]$Id = 20)
    $params = [ordered]@{ name = $Name }
    if ($null -ne $Arguments) { $params["arguments"] = $Arguments }
    $rp = Invoke-Rpc -Method "tools/call" -Id $Id -Token $Token -Params $params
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
    $script:DbTool = Resolve-DbTool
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
    $configDbPath = Join-Path $script:TempDir "lingo.db"
    $loadedConfig = (Get-DbScalar $configDbPath "SELECT json FROM mcp_config WHERE id = 1") | ConvertFrom-Json
    $script:Token = [string]$loadedConfig.authToken

    Run-Test "health_endpoint" {
        Assert-Equal $health.Json.ok $true "health ok"
        Assert-Equal $health.Json.service "lingo-mcp" "health service"
        Assert-Equal $health.Json.authRequired $true "health authRequired"
    }

    Run-Test "random_token_generated_on_load" {
        Assert-True ($script:Token.Length -ge 20) "token should be generated and persisted in SQLite"
        Assert-True (Test-Path $configDbPath) "config database should be created"
        $legacyJson = Get-Content -Path $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-True ([string]::IsNullOrEmpty([string]$legacyJson.authToken)) "legacy mcp.json should not be rewritten"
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
        Assert-Equal $tools.Count 5 "tool count"
        $names = @($tools | ForEach-Object { [string]$_.name })
        foreach ($expected in @(
            "lingo_run_chain",
            "lingo_chain_save",
            "lingo_chain_list",
            "lingo_record_list",
            "lingo_record_get")) {
            Assert-True ($names -contains $expected) "missing tool $expected"
        }
        foreach ($removed in @("lingo_record_start", "lingo_record_stop", "lingo_record_status", "lingo_record_download")) {
            Assert-True (-not ($names -contains $removed)) "removed tool still listed: $removed"
        }
        $chainTool = @($tools | Where-Object { $_.name -eq "lingo_run_chain" })[0]
        Assert-True (@($chainTool.inputSchema.required) -contains "steps") "schema requires steps"
        Assert-True ($null -ne $chainTool.inputSchema.properties.steps) "schema has steps"
        Assert-True ($null -ne $chainTool.inputSchema.properties.vision) "schema has compact vision options"
        Assert-True ($null -ne $chainTool.inputSchema.properties.window) "schema has shared window selector"
        Assert-True ($null -ne $chainTool.inputSchema.properties.description) "schema has description metadata field"
        $schemaJson = $chainTool.inputSchema | ConvertTo-Json -Depth 40 -Compress
        Assert-True ($schemaJson -notmatch '"screenshot"') "schema still exposes screenshot action"
        Assert-True ($schemaJson -notmatch '"savePath"') "schema still exposes savePath option"
        $getTool = @($tools | Where-Object { $_.name -eq "lingo_record_get" })[0]
        Assert-True ($null -ne $getTool.inputSchema.properties.includeEvents) "get schema has includeEvents"
        $saveTool = @($tools | Where-Object { $_.name -eq "lingo_chain_save" })[0]
        Assert-True (@($saveTool.inputSchema.required) -contains "steps") "chain save schema requires steps"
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

    Run-Test "default_cache_settings_in_database" {
        $dataDbPath = Join-Path $dataDir "lingo.db"
        Assert-True (Test-Path $dataDbPath) "data database should be created"
        Assert-True (-not (Test-Path (Join-Path $dataDir "settings.json"))) "legacy settings.json should not be created"
        $settingsJson = Get-DbScalar $dataDbPath "SELECT json FROM app_settings WHERE id = 1"
        Assert-True (-not [string]::IsNullOrWhiteSpace($settingsJson)) "app_settings row should exist"
        $settings = $settingsJson | ConvertFrom-Json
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

    Run-Test "action_chain_store" {
        # Save a chain whose JSON carries name/description metadata; expect a unique persistent id.
        $save1 = Invoke-McpTool -Name "lingo_chain_save" -Arguments ([ordered]@{
            name = "open-notepad-and-type"
            description = "launch notepad, type hello and press Enter"
            steps = @(
                @{ action = "launch"; target = "notepad.exe" },
                @{ action = "type"; text = "hello"; submit = "Enter" }
            )
        }) -Token $script:Token -Id 40
        Assert-Equal $save1.Tool.isError $false "chain save isError"
        Assert-Equal $save1.Inner.ok $true "chain save ok"
        $chainId1 = [string]$save1.Inner.chainId
        Assert-True ($chainId1 -match "^chain_") "chain id prefix"
        Assert-Equal ([string]$save1.Inner.name) "open-notepad-and-type" "chain save name"
        Assert-Equal ([string]$save1.Inner.description) "launch notepad, type hello and press Enter" "chain save description"
        Assert-Equal $save1.Inner.stepCount 2 "chain save step count"

        # Save a second chain without name (default name generated); ids must be unique.
        $save2 = Invoke-McpTool -Name "lingo_chain_save" -Arguments ([ordered]@{
            description = "minimal chain for tests"
            steps = @(@{ action = "wait"; ms = 10 })
        }) -Token $script:Token -Id 41
        Assert-Equal $save2.Tool.isError $false "chain save 2 isError"
        $chainId2 = [string]$save2.Inner.chainId
        Assert-True ($chainId2 -match "^chain_") "chain id 2 prefix"
        Assert-True ($chainId2 -ne $chainId1) "chain ids are unique"
        Assert-True (-not [string]::IsNullOrWhiteSpace([string]$save2.Inner.name)) "default chain name generated"

        # Invalid uploads must fail with invalid_arguments.
        $missingSteps = Invoke-McpTool -Name "lingo_chain_save" -Arguments ([ordered]@{
            description = "no steps"
        }) -Token $script:Token -Id 42
        Assert-Equal $missingSteps.Tool.isError $true "chain save missing steps isError"
        Assert-Equal $missingSteps.Inner.error "invalid_arguments" "chain save missing steps error"

        $emptySteps = Invoke-McpTool -Name "lingo_chain_save" -Arguments ([ordered]@{
            description = "empty steps"
            steps = @()
        }) -Token $script:Token -Id 43
        Assert-Equal $emptySteps.Tool.isError $true "chain save empty steps isError"
        Assert-Equal $emptySteps.Inner.error "invalid_arguments" "chain save empty steps error"

        # Query interface returns ids and descriptions.
        $list = Invoke-McpTool -Name "lingo_chain_list" -Arguments ([ordered]@{ limit = 20; offset = 0 }) -Token $script:Token -Id 44
        Assert-Equal $list.Tool.isError $false "chain list isError"
        Assert-Equal $list.Inner.ok $true "chain list ok"
        Assert-True ([int]$list.Inner.total -ge 2) "chain list total"
        $ids = @($list.Inner.chains | ForEach-Object { [string]$_.chainId })
        Assert-True ($ids -contains $chainId1) "chain list contains id 1"
        Assert-True ($ids -contains $chainId2) "chain list contains id 2"
        $listed1 = @($list.Inner.chains | Where-Object { $_.chainId -eq $chainId1 })[0]
        Assert-Equal ([string]$listed1.description) "launch notepad, type hello and press Enter" "chain list description"
        Assert-Equal ([string]$listed1.name) "open-notepad-and-type" "chain list name"
        Assert-Equal $listed1.stepCount 2 "chain list step count"

        $limited = Invoke-McpTool -Name "lingo_chain_list" -Arguments ([ordered]@{ limit = 1; offset = 0 }) -Token $script:Token -Id 45
        Assert-Equal $limited.Inner.limit 1 "chain list limit echo"
        Assert-True (@($limited.Inner.chains).Count -le 1) "chain list respects limit"

        # A chain with name/description metadata must still execute via lingo_run_chain.
        $run = Invoke-ToolCall -Token $script:Token -Id 46 -Arguments ([ordered]@{
            name = "metadata-chain"
            description = "chain with metadata fields executes normally"
            compact = $true
            dryRun = $true
            steps = @(@{ action = "info" })
        })
        Assert-Equal $run.Tool.isError $false "chain with metadata isError"
        Assert-Equal $run.Inner.ok $true "chain with metadata ok"

        # Overwrite an existing chain when chainId matches: same id, no new row, fields updated.
        $overwrite = Invoke-McpTool -Name "lingo_chain_save" -Arguments ([ordered]@{
            chainId = $chainId1
            name = "renamed-chain"
            description = "updated by overwrite test"
            steps = @(
                @{ action = "wait"; ms = 5 },
                @{ action = "info" }
            )
        }) -Token $script:Token -Id 47
        Assert-Equal $overwrite.Tool.isError $false "overwrite isError"
        Assert-Equal ([string]$overwrite.Inner.chainId) $chainId1 "overwrite keeps id"
        Assert-Equal $overwrite.Inner.overwritten $true "overwritten flag"
        Assert-Equal ([string]$overwrite.Inner.description) "updated by overwrite test" "overwrite description"
        Assert-Equal $overwrite.Inner.stepCount 2 "overwrite step count"

        $listAfter = Invoke-McpTool -Name "lingo_chain_list" -Arguments ([ordered]@{ limit = 50 }) -Token $script:Token -Id 48
        $stillThere = @($listAfter.Inner.chains | Where-Object { $_.chainId -eq $chainId1 })[0]
        Assert-Equal ([string]$stillThere.description) "updated by overwrite test" "overwritten description listed"
        Assert-Equal ([string]$stillThere.name) "renamed-chain" "overwritten name listed"
        Assert-Equal $stillThere.stepCount 2 "overwritten step count listed"

        # A chainId that does not exist must fail with not_found instead of creating a new chain.
        $missingId = Invoke-McpTool -Name "lingo_chain_save" -Arguments ([ordered]@{
            chainId = "chain_missing"
            steps = @(@{ action = "wait"; ms = 5 })
        }) -Token $script:Token -Id 49
        Assert-Equal $missingId.Tool.isError $true "missing chainId isError"
        Assert-Equal $missingId.Inner.error "not_found" "missing chainId error code"
    }

    Run-Test "scheduled_tasks_and_app_logs" {
        $dataDbPath = Join-Path $dataDir "lingo.db"

        # New tables exist in the data database.
        $tableCount = Get-DbScalar $dataDbPath "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('scheduled_tasks','app_logs')"
        Assert-Equal $tableCount 2 "scheduled_tasks and app_logs tables exist"

        # A scheduled task row persists with its schedule fields.
        $insertSql = "INSERT INTO scheduled_tasks (task_id, name, chain_id, chain_name, schedule_type, day_of_week, day_of_month, time_of_day, enabled, last_run_at, last_run_status, next_run_at, created_at, updated_at) VALUES ('task_test_sched', 'weekly-test', 'chain_none', 'chain', 'weekly', 1, NULL, '08:30', 1, NULL, NULL, NULL, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')"
        $null = & $script:DbTool exec $dataDbPath $insertSql
        if ($LASTEXITCODE -ne 0) { throw "insert scheduled task failed" }
        $enabled = Get-DbScalar $dataDbPath "SELECT enabled FROM scheduled_tasks WHERE task_id = 'task_test_sched'"
        Assert-Equal $enabled 1 "scheduled task row persisted"
        $dow = Get-DbScalar $dataDbPath "SELECT day_of_week FROM scheduled_tasks WHERE task_id = 'task_test_sched'"
        Assert-Equal $dow 1 "scheduled task day_of_week persisted"
        $null = & $script:DbTool exec $dataDbPath "DELETE FROM scheduled_tasks WHERE task_id = 'task_test_sched'"
        if ($LASTEXITCODE -ne 0) { throw "delete scheduled task failed" }

        # App history logs: chain execution and service lifecycle are recorded.
        $chainLogs = Get-DbScalar $dataDbPath "SELECT COUNT(*) FROM app_logs WHERE category = 'chain'"
        Assert-True ([int]$chainLogs -ge 1) "chain execution log exists"
        $systemLogs = Get-DbScalar $dataDbPath "SELECT COUNT(*) FROM app_logs WHERE category = 'system'"
        Assert-True ([int]$systemLogs -ge 1) "service lifecycle log exists"
        $levelOk = Get-DbScalar $dataDbPath "SELECT COUNT(*) FROM app_logs WHERE level NOT IN ('INFO','WARN','ERROR')"
        Assert-Equal $levelOk 0 "log levels are constrained"
        $hasTimestamp = Get-DbScalar $dataDbPath "SELECT COUNT(*) FROM app_logs WHERE timestamp_ms IS NULL OR timestamp_ms <= 0"
        Assert-Equal $hasTimestamp 0 "every log row carries a timestamp"
    }

    Run-Test "operation_recording_query_contract" {
        # Recording start/stop is local-only (settings window); MCP exposes query tools only.
        $list = Invoke-McpTool -Name "lingo_record_list" -Arguments ([ordered]@{ limit = 10; offset = 0 }) -Token $script:Token -Id 30
        Assert-Equal $list.Tool.isError $false "record list isError"
        Assert-Equal $list.Inner.ok $true "record list ok"
        Assert-True ($null -ne $list.Inner.total) "record list total"
        Assert-Equal $list.Inner.limit 10 "record list limit"
        Assert-Equal $list.Inner.offset 0 "record list offset"
        Assert-True ($null -ne $list.Inner.records) "record list records array"

        $get = Invoke-McpTool -Name "lingo_record_get" -Arguments ([ordered]@{ id = "rec_does_not_exist"; includeEvents = $true }) -Token $script:Token -Id 31
        Assert-Equal $get.Tool.isError $true "record get missing isError"
        Assert-Equal $get.Inner.ok $false "record get missing ok"
        Assert-Equal $get.Inner.error "not_found" "record get missing error code"

        $latest = Invoke-McpTool -Name "lingo_record_get" -Arguments ([ordered]@{}) -Token $script:Token -Id 32
        Assert-Equal $latest.Tool.isError $true "record get latest isError on empty db"
        Assert-Equal $latest.Inner.error "not_found" "record get latest error code"

        # Removed tools must no longer be callable through MCP.
        foreach ($removedTool in @("lingo_record_start", "lingo_record_stop", "lingo_record_status", "lingo_record_download")) {
            $removed = Invoke-Rpc -Method "tools/call" -Params (@{
                name = $removedTool
                arguments = @{}
            }) -Id 33 -Token $script:Token
            Assert-Equal $removed.Json.error.code -32602 "removed tool jsonrpc error: $removedTool"
        }

        # The HTTP download route is removed as well.
        $encoded = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes("lingo:$($script:Token)"))
        $download = Invoke-Http -Url "$script:BaseUrl/recordings/rec_x/download?format=json" -Method "GET" -Headers @{ Authorization = "Basic $encoded" }
        Assert-Equal $download.Status 404 "record download route removed"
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

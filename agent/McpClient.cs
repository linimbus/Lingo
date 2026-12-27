using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LingoAgent;

public sealed class McpException : Exception
{
    public McpException(string message, bool uncertain = false) : base(message)
    {
        IsUncertain = uncertain;
    }

    public McpException(string message, Exception inner) : base(message, inner)
    {
        IsUncertain = false;
    }

    public McpException(string message, bool uncertain, Exception inner) : base(message, inner)
    {
        IsUncertain = uncertain;
    }

    /// <summary>True when the request may have reached the server and retrying blindly could duplicate side effects.</summary>
    public bool IsUncertain { get; }
}

public sealed record McpToolResult(bool IsError, JsonNode? Result, string RawJson, string? ErrorMessage);

public sealed record McpTestResult(bool Ok, string Message);

public sealed class McpClient
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly McpServerProfile _profile;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private int _nextId;
    private bool _initialized;

    public McpClient(McpServerProfile profile)
    {
        _profile = profile.Clone();
        McpUrl = NormalizeMcpUrl(_profile.Url);
        HealthUrl = BuildHealthUrl(McpUrl);
    }

    public string McpUrl { get; }

    public string HealthUrl { get; }

    /// <summary>True when the MCP server runs in the same local desktop context as this Agent.</summary>
    public bool IsLocalEndpoint => IsLocalUrl(McpUrl);

    public static bool IsLocalUrl(string? url)
    {
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.IsLoopback)
        {
            return true;
        }

        return string.Equals(uri.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeMcpUrl(string url)
    {
        string trimmed = (url ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return "http://127.0.0.1:8765/mcp";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return trimmed;
        }

        if (uri.AbsolutePath is "" or "/")
        {
            return trimmed + "/mcp";
        }

        return trimmed;
    }

    private static string BuildHealthUrl(string mcpUrl)
    {
        if (!Uri.TryCreate(mcpUrl, UriKind.Absolute, out Uri? uri))
        {
            return mcpUrl;
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        return uri.GetLeftPart(UriPartial.Authority) + path + "/health";
    }

    public async Task<McpTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Math.Clamp(_profile.TimeoutMs, 1000, 60000));
            using HttpResponseMessage health = await Http.GetAsync(HealthUrl, cts.Token).ConfigureAwait(false);
            string healthText = await health.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!health.IsSuccessStatusCode)
            {
                return new McpTestResult(false, $"健康检查失败：HTTP {(int)health.StatusCode} {Truncate(healthText, 200)}");
            }

            _initialized = false;
            await EnsureInitializedAsync(cts.Token).ConfigureAwait(false);
            JsonNode? tools = await SendRpcAsync("tools/list", new JsonObject(), false, cts.Token).ConfigureAwait(false);
            bool hasTool = tools?["tools"] is JsonArray array &&
                           array.Any(t => string.Equals(t?["name"]?.GetValue<string>(), "lingo_run_chain", StringComparison.Ordinal));
            string version = string.Empty;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(healthText);
                if (doc.RootElement.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String)
                {
                    version = v.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // health response shape is informational only
            }

            return hasTool
                ? new McpTestResult(true, $"连接成功：{McpUrl}（服务版本 {version}，工具 lingo_run_chain 可用）")
                : new McpTestResult(false, "服务已连接，但 tools/list 中未找到 lingo_run_chain 工具。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new McpTestResult(false, "连接超时，请检查地址、端口和 MCP 服务状态。");
        }
        catch (Exception ex)
        {
            return new McpTestResult(false, "连接失败：" + ex.Message);
        }
    }

    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Math.Clamp(_profile.TimeoutMs, 1000, 10000));
            using HttpResponseMessage response = await Http.GetAsync(HealthUrl, cts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<McpToolResult> RunChainAsync(JsonNode chain, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["name"] = "lingo_run_chain",
            ["arguments"] = chain.DeepClone(),
        };
        JsonNode? result = await SendRpcAsync("tools/call", parameters, false, cancellationToken).ConfigureAwait(false);
        bool toolIsError = false;
        if (result is JsonObject resultObject &&
            resultObject["isError"] is JsonValue isErrorValue &&
            isErrorValue.TryGetValue(out bool parsedIsError))
        {
            toolIsError = parsedIsError;
        }

        string rawJson = string.Empty;
        JsonNode? inner = null;
        if (result?["content"] is JsonArray content && content.Count > 0 &&
            content[0] is JsonObject first &&
            first["text"] is JsonValue textValue &&
            textValue.TryGetValue(out string? text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            rawJson = text;
            try
            {
                inner = JsonNode.Parse(text);
            }
            catch
            {
                // raw text kept below
            }
        }

        if (inner is null && result?["structuredContent"] is JsonNode structured)
        {
            inner = structured.DeepClone();
            rawJson = inner.ToJsonString(AgentJson.Compact);
        }

        string? error = null;
        if (inner is JsonObject innerObject)
        {
            bool ok = innerObject["ok"] is JsonValue okValue &&
                      okValue.TryGetValue(out bool parsedOk) && parsedOk;
            if (!ok)
            {
                error = innerObject["error"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(error) && innerObject["steps"] is JsonArray steps)
                {
                    foreach (JsonNode? step in steps)
                    {
                        if (step is JsonObject stepObject &&
                            stepObject["ok"] is JsonValue stepOk &&
                            stepOk.TryGetValue(out bool parsedStepOk) && !parsedStepOk)
                        {
                            error = stepObject["error"]?.GetValue<string>() ?? "动作执行失败";
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(error))
                {
                    error = "动作链执行失败";
                }

                toolIsError = true;
            }
        }
        else if (toolIsError && string.IsNullOrWhiteSpace(error))
        {
            error = string.IsNullOrWhiteSpace(rawJson) ? "MCP 工具返回错误" : Truncate(rawJson, 500);
        }

        if (string.IsNullOrWhiteSpace(rawJson) && inner is not null)
        {
            rawJson = inner.ToJsonString(AgentJson.Compact);
        }

        return new McpToolResult(toolIsError, inner, rawJson, error);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var initParams = new JsonObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "lingo-agent",
                    ["version"] = "1.3.2",
                },
            };
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await SendRpcAsync("initialize", initParams, false, cancellationToken).ConfigureAwait(false);
                    await SendRpcAsync("notifications/initialized", null, true, cancellationToken).ConfigureAwait(false);
                    _initialized = true;
                    return;
                }
                catch (McpException) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
                {
                    _initialized = false;
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<JsonNode?> SendRpcAsync(
        string method, JsonObject? parameters, bool notification, CancellationToken cancellationToken)
    {
        int id = Interlocked.Increment(ref _nextId);
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (!notification)
        {
            payload["id"] = id;
        }

        if (parameters is not null)
        {
            payload["params"] = parameters;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, McpUrl);
        AddAuth(request);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new StringContent(payload.ToJsonString(AgentJson.Compact), Encoding.UTF8, "application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Math.Clamp(_profile.TimeoutMs, 1000, 3600000));
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _initialized = false;
            throw new McpException("MCP 请求超时。", uncertain: true);
        }
        catch (HttpRequestException ex)
        {
            _initialized = false;
            throw new McpException("无法连接 MCP 服务：" + ex.Message, uncertain: true, inner: ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 401)
            {
                _initialized = false;
                throw new McpException("MCP 认证失败（HTTP 401），请检查用户名和 Token。");
            }

            if (status < 200 || status >= 300)
            {
                if (status >= 500)
                {
                    _initialized = false;
                }

                throw new McpException($"MCP 请求失败：HTTP {status} {Truncate(body, 300)}", uncertain: status >= 500);
            }

            if (notification)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                throw new McpException("MCP 服务返回了空响应。");
            }

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new McpException("MCP 响应不是有效 JSON：" + ex.Message, ex);
            }

            if (root is not JsonObject rootObject)
            {
                throw new McpException("MCP 响应格式无效。");
            }

            if (rootObject["error"] is JsonObject errorObject)
            {
                string code = errorObject["code"]?.ToString() ?? "?";
                string message = errorObject["message"]?.GetValue<string>() ?? "未知错误";
                throw new McpException($"MCP 协议错误 {code}：{message}");
            }

            return rootObject["result"]?.DeepClone();
        }
    }

    private void AddAuth(HttpRequestMessage request)
    {
        string mode = (_profile.AuthMode ?? "none").Trim().ToLowerInvariant();
        if (mode == "basic")
        {
            string raw = $"{_profile.Username}:{_profile.Token}";
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        }
        else if (mode == "bearer")
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _profile.Token);
        }
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
        {
            return text ?? string.Empty;
        }

        return text[..max] + "…";
    }
}

/// <summary>Reuses initialized MCP clients across tasks/sessions; client resets initialization on reconnect.</summary>
public static class McpClientPool
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, McpClient> Clients = new();

    public static McpClient Get(McpServerProfile profile)
    {
        string key = string.Join("|",
            McpClient.NormalizeMcpUrl(profile.Url), profile.AuthMode, profile.Username,
            profile.Token, profile.TimeoutMs);
        return Clients.GetOrAdd(key, _ => new McpClient(profile));
    }

    public static void Clear()
    {
        Clients.Clear();
    }
}

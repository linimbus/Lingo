using System.Net;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LingoCli;
using LingoControl.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LingoMcp;

/// <summary>Kestrel-based Streamable HTTP MCP endpoint (JSON-RPC 2.0) with Basic/Bearer auth.</summary>
public sealed class McpServerHost : IAsyncDisposable
{
    private static readonly string[] SupportedProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };
    private static readonly Lazy<string> ActionChainSchemaJson = new(LoadActionChainSchema);

    private readonly McpSettingsStore _store;
    private readonly McpChainBridge _bridge;
    private WebApplication? _app;
    private McpSettings? _activeSettings;

    public McpServerHost(McpSettingsStore store, McpChainBridge bridge)
    {
        _store = store;
        _bridge = bridge;
    }

    public bool IsRunning => _app is not null;

    public string? Endpoint =>
        _activeSettings is null ? null : McpNetwork.BuildEndpoint(_activeSettings.BindAddress, _activeSettings.Port);

    public async Task StartAsync(McpSettings settings, CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            throw new InvalidOperationException("MCP 服务已经在运行。");
        }

        IPAddress address;
        try
        {
            address = McpNetwork.ResolveBindAddress(settings.BindAddress);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"绑定地址无效：{settings.BindAddress}");
        }

        if (settings.Port is < 1 or > 65535)
        {
            throw new InvalidOperationException($"端口无效：{settings.Port}");
        }

        _bridge.UpdateSettings(settings);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
            options.Listen(address, settings.Port);
        });

        WebApplication app = builder.Build();
        app.Run(context => HandleRequestAsync(context, settings));
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _app = app;
        _activeSettings = settings.Clone();
        McpLog.Info($"服务已启动：{Endpoint}（认证：{(_activeSettings.AuthEnabled ? "Basic" : "关闭")}）");

        // Preload fixed-shape OCR sessions in the background to hide DirectML cold start.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150).ConfigureAwait(false);
                await _bridge.WarmupAsync().ConfigureAwait(false);
                McpLog.Info("OCR 模型预热完成。");
            }
            catch (Exception ex)
            {
                McpLog.Warn("OCR 模型预热失败（不影响服务）：" + ex.Message);
            }
        });
    }

    public async Task StopAsync()
    {
        WebApplication? app = _app;
        _app = null;
        if (app is null)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Stopping a server that already faulted is fine.
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }

        McpLog.Info("服务已停止。");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private async Task HandleRequestAsync(HttpContext context, McpSettings settings)
    {
        string path = (context.Request.Path.Value ?? "/").TrimEnd('/');
        if (path.Length == 0)
        {
            path = "/";
        }

        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(context.Request.Method))
        {
            var health = new JsonObject
            {
                ["ok"] = true,
                ["service"] = "lingo-mcp",
                ["status"] = "running",
                ["version"] = McpVersion.Current,
                ["authRequired"] = settings.AuthEnabled,
                ["endpoint"] = McpNetwork.BuildEndpoint(settings.BindAddress, settings.Port),
            };
            await WriteJsonAsync(context, StatusCodes.Status200OK, health).ConfigureAwait(false);
            return;
        }

        if (!path.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(context, StatusCodes.Status404NotFound, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "not_found",
                ["message"] = "Use POST /mcp for MCP JSON-RPC requests.",
            }).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            context.Response.Headers.Allow = "POST, OPTIONS";
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow = "POST, OPTIONS";
            await WriteJsonAsync(context, StatusCodes.Status405MethodNotAllowed, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "method_not_allowed",
                ["message"] = "Use POST /mcp with JSON-RPC 2.0 payload.",
            }).ConfigureAwait(false);
            return;
        }

        if (!IsAuthorized(context.Request, settings))
        {
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"lingo-mcp\", charset=\"UTF-8\"";
            await WriteJsonAsync(context, StatusCodes.Status401Unauthorized, new JsonObject
            {
                ["ok"] = false,
                ["error"] = "unauthorized",
                ["message"] = "Basic or Bearer token authentication is required.",
            }).ConfigureAwait(false);
            return;
        }

        string body;
        try
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            await WriteJsonRpcAsync(context, StatusCodes.Status200OK, BuildError(null, -32700, "Parse error: empty request body"))
                .ConfigureAwait(false);
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            await WriteJsonRpcAsync(context, StatusCodes.Status200OK, BuildError(null, -32700, "Parse error: " + ex.Message))
                .ConfigureAwait(false);
            return;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonRpcAsync(context, StatusCodes.Status200OK, BuildError(null, -32600, "Invalid Request: JSON-RPC payload must be an object"))
                    .ConfigureAwait(false);
                return;
            }

            JsonObject? response = await ProcessJsonRpcAsync(root, context.RequestAborted).ConfigureAwait(false);
            if (response is null)
            {
                context.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            await WriteJsonRpcAsync(context, StatusCodes.Status200OK, response).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject?> ProcessJsonRpcAsync(JsonElement root, CancellationToken cancellationToken)
    {
        bool hasId = root.TryGetProperty("id", out JsonElement idElement);
        JsonNode? idNode = null;
        if (hasId && idElement.ValueKind != JsonValueKind.Null)
        {
            idNode = JsonNode.Parse(idElement.GetRawText());
        }

        if (!root.TryGetProperty("method", out JsonElement methodElement) ||
            methodElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(methodElement.GetString()))
        {
            return BuildError(idNode, -32600, "Invalid Request: missing method");
        }

        string method = methodElement.GetString()!;
        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            // JSON-RPC notifications (including notifications/initialized) have no response.
            return null;
        }

        root.TryGetProperty("params", out JsonElement parameters);
        try
        {
            switch (method)
            {
                case "initialize":
                    return BuildResult(idNode, BuildInitializeResult(parameters));
                case "ping":
                    return BuildResult(idNode, new JsonObject());
                case "tools/list":
                    return BuildResult(idNode, BuildToolsList());
                case "tools/call":
                    return BuildResult(idNode, await HandleToolCallAsync(parameters, cancellationToken).ConfigureAwait(false));
                default:
                    return BuildError(idNode, -32601, $"Method not found: {method}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonRpcException ex)
        {
            return BuildError(idNode, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            McpLog.Error("MCP 请求处理失败：" + ex);
            return BuildError(idNode, -32603, "Internal error: " + ex.Message);
        }
    }

    private static JsonObject BuildInitializeResult(JsonElement parameters)
    {
        string? requested = null;
        if (parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("protocolVersion", out JsonElement versionElement) &&
            versionElement.ValueKind == JsonValueKind.String)
        {
            requested = versionElement.GetString();
        }

        string negotiated = !string.IsNullOrWhiteSpace(requested) &&
                            SupportedProtocolVersions.Contains(requested, StringComparer.Ordinal)
            ? requested!
            : "2025-03-26";

        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false,
                },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "lingo-mcp",
                ["version"] = McpVersion.Current,
            },
            ["instructions"] =
                "lingo-mcp runs Windows local visual GUI automation action chains. " +
                "Call lingo_run_chain with the same JSON object accepted by lingo-cli (steps is required). " +
                "The tool returns the same UTF-8 JSON chain result as lingo-cli, including step status, OCR/element coordinates and errors.",
        };
    }

    private static JsonObject BuildToolsList()
    {
        JsonNode schema = JsonNode.Parse(ActionChainSchemaJson.Value) ?? new JsonObject { ["type"] = "object" };
        if (schema is JsonObject schemaObject)
        {
            schemaObject.Remove("$schema");
            schemaObject.Remove("$id");
        }

        var tool = new JsonObject
        {
            ["name"] = "lingo_run_chain",
            ["description"] =
                "Run a lingo-cli unified JSON action chain on this Windows desktop. " +
                "Arguments are exactly the same object accepted by lingo-cli (steps is required; " +
                "root fields include dryRun, compact, dataDir, language, model, backend, timeoutMs and more). " +
                "Returns the same JSON result as lingo-cli stdout.",
            ["inputSchema"] = schema,
        };

        return new JsonObject
        {
            ["tools"] = new JsonArray(tool),
        };
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            throw new JsonRpcException(-32602, "Invalid params: expected an object.");
        }

        string? name = parameters.TryGetProperty("name", out JsonElement nameElement) &&
                       nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()
            : null;
        if (!string.Equals(name, "lingo_run_chain", StringComparison.Ordinal))
        {
            throw new JsonRpcException(-32602, $"Unknown tool: {name ?? "(missing)"}");
        }

        if (!parameters.TryGetProperty("arguments", out JsonElement arguments) ||
            arguments.ValueKind != JsonValueKind.Object)
        {
            throw new JsonRpcException(-32602, "Invalid params: arguments must be a JSON object matching the lingo-cli action chain schema.");
        }

        ChainJsonResult result = await _bridge.RunAsync(arguments.GetRawText(), cancellationToken).ConfigureAwait(false);
        JsonNode? structured = null;
        try
        {
            structured = JsonNode.Parse(result.Json);
        }
        catch
        {
            // Defensive: result.Json is always produced by System.Text.Json.
        }

        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = result.Json,
            },
        };

        var toolResult = new JsonObject
        {
            ["content"] = content,
            ["isError"] = !result.Ok,
        };
        if (structured is JsonObject structuredObject)
        {
            toolResult["structuredContent"] = structuredObject;
        }

        return toolResult;
    }

    private static JsonObject BuildResult(JsonNode? id, JsonObject result)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result,
        };
    }

    private static JsonObject BuildError(JsonNode? id, int code, string message)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
    }

    private static bool IsAuthorized(HttpRequest request, McpSettings settings)
    {
        if (!settings.AuthEnabled)
        {
            return true;
        }

        string header = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
                int separator = decoded.IndexOf(':');
                if (separator <= 0)
                {
                    return false;
                }

                string username = decoded[..separator];
                string password = decoded[(separator + 1)..];
                return FixedTimeEquals(username, settings.AuthUsername) &&
                       FixedTimeEquals(password, settings.AuthToken);
            }
            catch
            {
                return false;
            }
        }

        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return FixedTimeEquals(header[7..].Trim(), settings.AuthToken);
        }

        return false;
    }

    private static bool FixedTimeEquals(string actual, string expected)
    {
        byte[] a = Encoding.UTF8.GetBytes(actual ?? string.Empty);
        byte[] b = Encoding.UTF8.GetBytes(expected ?? string.Empty);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task WriteJsonRpcAsync(HttpContext context, int statusCode, JsonObject payload)
    {
        await WriteJsonAsync(context, statusCode, payload).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpContext context, int statusCode, JsonObject payload)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        string json = payload.ToJsonString(JsonDefaults.Compact);
        await context.Response.WriteAsync(json, Encoding.UTF8).ConfigureAwait(false);
    }

    private static string LoadActionChainSchema()
    {
        using Stream? stream = typeof(McpServerHost).Assembly
            .GetManifestResourceStream("LingoMcp.action-chain.schema.json");
        if (stream is null)
        {
            return "{\"type\":\"object\",\"properties\":{\"steps\":{\"type\":\"array\"}},\"required\":[\"steps\"]}";
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class JsonRpcException : Exception
    {
        public JsonRpcException(int code, string message) : base(message)
        {
            Code = code;
        }

        public int Code { get; }
    }
}

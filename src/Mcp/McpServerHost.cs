using System.Net;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private readonly OperationRecorder _recorder;
    private WebApplication? _app;
    private McpSettings? _activeSettings;

    public McpServerHost(McpSettingsStore store, McpChainBridge bridge)
    {
        _store = store;
        _bridge = bridge;
        _recorder = new OperationRecorder(store);
    }

    public OperationRecorder Recorder => _recorder;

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
        _recorder.UpdateSettings(settings);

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
            await _recorder.ShutdownAsync().ConfigureAwait(false);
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

        await _recorder.ShutdownAsync().ConfigureAwait(false);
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
                "Call lingo_run_chain with a Lingo JSON action chain object (steps is required). " +
                "The tool returns a UTF-8 JSON chain result including step status, OCR/element coordinates and errors. " +
                "Action chains that include name/description metadata can be stored with lingo_chain_save " +
                "(returns a unique chainId persisted in the local SQLite database) and queried with lingo_chain_list. " +
                "Operation recording is started/stopped locally from the lingo-mcp settings window (tray app), " +
                "not through MCP tools; agents can only query existing records with lingo_record_list " +
                "and lingo_record_get.",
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

        var chainTool = new JsonObject
        {
            ["name"] = "lingo_run_chain",
            ["description"] =
                "Run a Lingo JSON action chain on this Windows desktop. " +
                "Arguments are the action chain object itself (steps is required; " +
                "root fields include dryRun, compact, dataDir, language, model, backend, timeoutMs and more). " +
                "Returns the JSON chain result with per-step status, OCR/element data and errors.",
            ["inputSchema"] = schema,
        };

        return new JsonObject
        {
            ["tools"] = new JsonArray(
                chainTool,
                BuildChainSaveTool(),
                BuildChainListTool(),
                BuildRecordListTool(),
                BuildRecordGetTool()),
        };
    }

    private static JsonObject BuildChainSaveTool()
    {
        return new JsonObject
        {
            ["name"] = "lingo_chain_save",
            ["description"] =
                "Save an action chain into the local MCP action chain library (SQLite). " +
                "Arguments are the action chain JSON object itself (steps is required) and it may include " +
                "optional name/description metadata fields describing the chain. Returns a unique chainId " +
                "that identifies the stored chain. Provide an existing chainId to overwrite that stored " +
                "chain with the new JSON while keeping the same id; a missing chainId fails with not_found.",
            ["inputSchema"] = JsonNode.Parse("""
                {
                  "type": "object",
                  "required": ["steps"],
                  "properties": {
                    "chainId": { "type": "string", "description": "Optional existing chain id; when found, the stored chain is overwritten (same id returned with overwritten=true)." },
                    "name": { "type": "string", "maxLength": 200, "description": "Optional chain name; defaults to a timestamp-based name." },
                    "description": { "type": "string", "maxLength": 2000, "description": "Optional human-readable description of what the chain does." },
                    "steps": { "type": "array", "minItems": 1, "maxItems": 1000, "description": "Action chain steps (same schema as lingo_run_chain)." }
                  },
                  "additionalProperties": true
                }
                """)!,
        };
    }

    private static JsonObject BuildChainListTool()
    {
        return new JsonObject
        {
            ["name"] = "lingo_chain_list",
            ["description"] =
                "List the action chains currently stored in the MCP action chain library (SQLite), newest first, " +
                "with their unique ids, names, descriptions and step counts.",
            ["inputSchema"] = JsonNode.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100, "default": 20 },
                    "offset": { "type": "integer", "minimum": 0, "default": 0 }
                  },
                  "additionalProperties": false
                }
                """)!,
        };
    }

    private static JsonObject BuildRecordListTool()
    {
        return new JsonObject
        {
            ["name"] = "lingo_record_list",
            ["description"] =
                "List operation recording sessions stored in the local SQLite database, newest first, " +
                "with status, counts and summary (typed text, windows, key regions/errors).",
            ["inputSchema"] = JsonNode.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100, "default": 20 },
                    "offset": { "type": "integer", "minimum": 0, "default": 0 }
                  },
                  "additionalProperties": false
                }
                """)!,
        };
    }

    private static JsonObject BuildRecordGetTool()
    {
        return new JsonObject
        {
            ["name"] = "lingo_record_get",
            ["description"] =
                "Get one structured operation record (default: latest completed record). The record contains " +
                "the timeline of actions, key regions with OCR lines/elements, target element for each action, " +
                "screenshots metadata and analysis summary. Set includeEvents=true to also return raw input events.",
            ["inputSchema"] = JsonNode.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string", "description": "Recording session id; omit for the latest completed record." },
                    "includeEvents": { "type": "boolean", "default": false, "description": "Include raw mouse/keyboard events." }
                  },
                  "additionalProperties": false
                }
                """)!,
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
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new JsonRpcException(-32602, "Invalid params: missing tool name.");
        }

        JsonElement arguments = default;
        bool hasArguments = parameters.TryGetProperty("arguments", out arguments) &&
                            arguments.ValueKind != JsonValueKind.Null &&
                            arguments.ValueKind != JsonValueKind.Undefined;
        if (hasArguments && arguments.ValueKind != JsonValueKind.Object)
        {
            throw new JsonRpcException(-32602, "Invalid params: arguments must be a JSON object.");
        }

        if (string.Equals(name, "lingo_run_chain", StringComparison.Ordinal))
        {
            if (!hasArguments)
            {
                throw new JsonRpcException(
                    -32602, "Invalid params: arguments must be a JSON object matching the Lingo action chain schema.");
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

        return name switch
        {
            "lingo_chain_save" => HandleChainSave(arguments),
            "lingo_chain_list" => HandleChainList(arguments),
            "lingo_record_list" => HandleRecordList(arguments),
            "lingo_record_get" => HandleRecordGet(arguments),
            _ => throw new JsonRpcException(-32602, $"Unknown tool: {name}"),
        };
    }

    private JsonObject HandleChainSave(JsonElement args)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("lingo_chain_save 的参数就是动作链 JSON 根对象，必须是一个 JSON 对象。");
            }

            if (!args.TryGetProperty("steps", out JsonElement steps) || steps.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("动作链缺少 steps 数组。");
            }

            int stepCount = steps.GetArrayLength();
            if (stepCount < 1 || stepCount > 1000)
            {
                throw new ArgumentException("steps 必须包含 1 到 1000 个步骤。");
            }

            string? name = GetOptionalString(args, "name")?.Trim();
            string? description = GetOptionalString(args, "description")?.Trim();
            if (name is { Length: > 200 })
            {
                throw new ArgumentException("name 长度不能超过 200 个字符。");
            }

            if (description is { Length: > 2000 })
            {
                throw new ArgumentException("description 长度不能超过 2000 个字符。");
            }

            name = string.IsNullOrWhiteSpace(name)
                ? "动作链 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                : name;
            description ??= string.Empty;

            string? chainId = GetOptionalString(args, "chainId")?.Trim();
            var storage = SnapshotStorage();
            if (!string.IsNullOrWhiteSpace(chainId) &&
                ActionChainStore.GetChain(storage.DatabasePath, chainId) is null)
            {
                throw new RecordingException("not_found", "指定的 chainId 不存在，无法覆盖：" + chainId);
            }

            JsonObject chainNode = JsonNode.Parse(args.GetRawText()) as JsonObject
                ?? throw new ArgumentException("动作链 JSON 必须是对象。");
            chainNode["name"] = name;
            chainNode["description"] = description;
            string chainJson = chainNode.ToJsonString(JsonDefaults.Compact);

            bool overwritten = false;
            ActionChainRow row;
            if (string.IsNullOrWhiteSpace(chainId))
            {
                row = ActionChainStore.SaveChain(
                    storage.DatabasePath, chainJson, name, description, stepCount);
                McpLog.Info($"已保存动作链：{row.Id}（{row.Name}）");
            }
            else
            {
                if (!ActionChainStore.UpdateChain(
                        storage.DatabasePath, chainId, chainJson, name, description, stepCount))
                {
                    throw new RecordingException("not_found", "指定的 chainId 不存在，无法覆盖：" + chainId);
                }

                row = ActionChainStore.GetChain(storage.DatabasePath, chainId)!;
                overwritten = true;
                McpLog.Info($"已覆盖动作链：{row.Id}（{row.Name}）");
                AppDbLog.Info("chain", "动作链已覆盖更新：" + row.Id + "（" + row.Name + "）");
            }

            var payload = new JsonObject
            {
                ["ok"] = true,
                ["chainId"] = row.Id,
                ["name"] = row.Name,
                ["description"] = row.Description,
                ["stepCount"] = row.StepCount,
                ["createdAt"] = row.CreatedAt,
                ["updatedAt"] = row.UpdatedAt,
            };
            if (overwritten)
            {
                payload["overwritten"] = true;
            }

            return BuildToolResult(payload, isError: false);
        }
        catch (RecordingException ex)
        {
            return BuildToolResult(ErrorPayload(ex.Code, ex.Message), isError: true);
        }
        catch (ArgumentException ex)
        {
            return BuildToolResult(ErrorPayload("invalid_arguments", ex.Message), isError: true);
        }
        catch (JsonException ex)
        {
            return BuildToolResult(ErrorPayload("invalid_arguments", "动作链 JSON 解析失败：" + ex.Message), isError: true);
        }
        catch (Exception ex)
        {
            McpLog.Error("保存动作链失败：" + ex);
            return BuildToolResult(ErrorPayload("internal_error", ex.Message), isError: true);
        }
    }

    private JsonObject HandleChainList(JsonElement args)
    {
        try
        {
            int limit = GetOptionalInt(args, "limit") ?? 20;
            int offset = GetOptionalInt(args, "offset") ?? 0;
            if (limit < 1 || limit > 100)
            {
                throw new ArgumentException("limit 必须在 1 到 100 之间。");
            }

            if (offset < 0)
            {
                throw new ArgumentException("offset 不能小于 0。");
            }

            var storage = SnapshotStorage();
            (int total, List<ActionChainRow> rows) = ActionChainStore.ListChains(storage.DatabasePath, limit, offset);
            var chains = new JsonArray();
            foreach (ActionChainRow row in rows)
            {
                chains.Add(new JsonObject
                {
                    ["chainId"] = row.Id,
                    ["name"] = row.Name,
                    ["description"] = row.Description,
                    ["stepCount"] = row.StepCount,
                    ["createdAt"] = row.CreatedAt,
                    ["updatedAt"] = row.UpdatedAt,
                });
            }

            return BuildToolResult(new JsonObject
            {
                ["ok"] = true,
                ["total"] = total,
                ["limit"] = Math.Clamp(limit, 1, 100),
                ["offset"] = Math.Max(0, offset),
                ["chains"] = chains,
            }, isError: false);
        }
        catch (ArgumentException ex)
        {
            return BuildToolResult(ErrorPayload("invalid_arguments", ex.Message), isError: true);
        }
        catch (Exception ex)
        {
            McpLog.Error("查询动作链列表失败：" + ex);
            return BuildToolResult(ErrorPayload("internal_error", ex.Message), isError: true);
        }
    }

    private (McpSettings Settings, string DataDirectory, string DatabasePath) SnapshotStorage()
    {
        McpSettings settings = _activeSettings?.Clone() ?? new McpSettings();
        string dataDirectory = McpSettingsStore.EffectiveDataDirectory(settings);
        return (settings, dataDirectory, LingoDatabase.GetDatabasePath(dataDirectory));
    }

    private JsonObject HandleRecordList(JsonElement args)
    {
        try
        {
            int limit = GetOptionalInt(args, "limit") ?? 20;
            int offset = GetOptionalInt(args, "offset") ?? 0;
            if (limit < 1 || limit > 100)
            {
                throw new ArgumentException("limit 必须在 1 到 100 之间。");
            }

            if (offset < 0)
            {
                throw new ArgumentException("offset 不能小于 0。");
            }

            return BuildToolResult(_recorder.ListRecords(limit, offset), isError: false);
        }
        catch (ArgumentException ex)
        {
            return BuildToolResult(ErrorPayload("invalid_arguments", ex.Message), isError: true);
        }
        catch (Exception ex)
        {
            McpLog.Error("查询操作记录列表失败：" + ex);
            return BuildToolResult(ErrorPayload("internal_error", ex.Message), isError: true);
        }
    }

    private JsonObject HandleRecordGet(JsonElement args)
    {
        try
        {
            string? id = GetOptionalString(args, "id");
            bool includeEvents = GetOptionalBool(args, "includeEvents") ?? false;
            return BuildToolResult(_recorder.GetRecord(id, includeEvents), isError: false);
        }
        catch (RecordingException ex)
        {
            return BuildToolResult(ErrorPayload(ex.Code, ex.Message), isError: true);
        }
        catch (ArgumentException ex)
        {
            return BuildToolResult(ErrorPayload("invalid_arguments", ex.Message), isError: true);
        }
        catch (Exception ex)
        {
            McpLog.Error("读取操作记录失败：" + ex);
            return BuildToolResult(ErrorPayload("internal_error", ex.Message), isError: true);
        }
    }

    private static JsonObject BuildToolResult(JsonObject payload, bool isError)
    {
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = payload.ToJsonString(JsonDefaults.Compact),
                },
            },
            ["isError"] = isError,
            ["structuredContent"] = payload.DeepClone(),
        };
    }

    private static JsonObject ErrorPayload(string code, string message)
    {
        return new JsonObject
        {
            ["ok"] = false,
            ["error"] = code,
            ["message"] = message,
        };
    }

    private static bool TryGetArgument(JsonElement args, string name, out JsonElement value)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out value) &&
            value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? GetOptionalString(JsonElement args, string name)
    {
        if (!TryGetArgument(args, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"参数 {name} 必须是字符串。");
        }

        return value.GetString();
    }

    private static int? GetOptionalInt(JsonElement args, string name)
    {
        if (!TryGetArgument(args, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
        {
            throw new ArgumentException($"参数 {name} 必须是整数。");
        }

        return result;
    }

    private static bool? GetOptionalBool(JsonElement args, string name)
    {
        if (!TryGetArgument(args, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        throw new ArgumentException($"参数 {name} 必须是布尔值。");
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

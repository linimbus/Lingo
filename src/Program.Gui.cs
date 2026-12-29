using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;

namespace LingoCli;

public static partial class Program
{
    private sealed record DelayRange(int MinMs, int MaxMs)
    {
        public int Next()
        {
            return MinMs >= MaxMs ? MinMs : Random.Shared.Next(MinMs, MaxMs + 1);
        }
    }

    private sealed class StepArgs
    {
        private static readonly HashSet<string> RootOnlyKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "steps", "stopOnError", "dryRun", "compact", "output", "outputPath", "dataDir", "data-dir",
            "allowActions", "denyActions", "blockDangerousKeys", "timeoutMs",
            "delayBetweenMs", "defaultDelayMs", "delayMs",
        };

        private readonly JsonElement _element;
        private readonly string _context;
        private readonly Dictionary<string, JsonElement>? _properties;
        private readonly Dictionary<string, JsonElement>? _fallbackProperties;

        public StepArgs(JsonElement element, string context, JsonElement fallback = default)
        {
            _element = element;
            _context = context;
            _properties = BuildPropertyIndex(element);
            _fallbackProperties = BuildPropertyIndex(fallback);
        }

        public JsonElement Raw => _element;
        public string Context => _context;

        public bool TryGetValue(out JsonElement value, params string[] names)
        {
            if (_properties is not null)
            {
                foreach (string name in names)
                {
                    if (_properties.TryGetValue(name, out value))
                    {
                        return true;
                    }
                }
            }

            if (_fallbackProperties is not null && !names.Any(RootOnlyKeys.Contains))
            {
                foreach (string name in names)
                {
                    if (_fallbackProperties.TryGetValue(name, out value))
                    {
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private static Dictionary<string, JsonElement>? BuildPropertyIndex(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var index = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                index.TryAdd(property.Name, property.Value);
            }

            // Nested "vision" options are exposed as flattened lookup keys so step/root
            // vision overrides work without duplicating every visual field on each action.
            if (index.TryGetValue("vision", out JsonElement vision) && vision.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in vision.EnumerateObject())
                {
                    index.TryAdd(property.Name, property.Value);
                }
            }

            return index;
        }

        public bool Has(params string[] names)
        {
            return TryGetValue(out _, names);
        }

        public string? GetString(params string[] names)
        {
            if (!TryGetValue(out JsonElement value, names) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw new CliUsageException($"{_context}: 参数 {names[0]} 必须是字符串。");
            }

            return value.GetString();
        }

        public string RequireString(string name)
        {
            string? value = GetString(name);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new CliUsageException($"{_context}: 缺少字符串参数 {name}。");
            }

            return value;
        }

        public bool GetBool(string name, bool defaultValue = false)
        {
            if (!TryGetValue(out JsonElement value, name) || value.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new CliUsageException($"{_context}: 参数 {name} 必须是 true 或 false。");
            }

            return value.GetBoolean();
        }

        public int? GetInt(string name, int min, int max)
        {
            if (!TryGetValue(out JsonElement value, name) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            int parsed = ReadIntElement(value, $"{_context}.{name}");
            if (parsed < min || parsed > max)
            {
                throw new CliUsageException($"{_context}: 参数 {name} 必须在 {min}-{max} 之间。");
            }

            return parsed;
        }

        public int RequireInt(string name, int min, int max)
        {
            return GetInt(name, min, max) ?? throw new CliUsageException($"{_context}: 缺少整数参数 {name}。");
        }

        public double? GetDouble(string name, double min, double max)
        {
            if (!TryGetValue(out JsonElement value, name) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double parsed) ||
                double.IsNaN(parsed) || double.IsInfinity(parsed))
            {
                throw new CliUsageException($"{_context}: 参数 {name} 必须是数值。");
            }

            if (parsed < min || parsed > max)
            {
                throw new CliUsageException($"{_context}: 参数 {name} 必须在 {min}-{max} 之间。");
            }

            return parsed;
        }

        public List<string> GetStringArray(string name)
        {
            if (!TryGetValue(out JsonElement value, name) || value.ValueKind == JsonValueKind.Null)
            {
                return new List<string>();
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new CliUsageException($"{_context}: 参数 {name} 必须是字符串数组。");
            }

            var result = new List<string>();
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new CliUsageException($"{_context}: 参数 {name} 的元素必须是字符串。");
                }

                string? text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }
            }

            return result;
        }

        public string? GetModifiers()
        {
            if (!TryGetValue(out JsonElement value, "modifiers") || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }

            if (value.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        throw new CliUsageException($"{_context}: modifiers 数组元素必须是字符串。");
                    }

                    parts.Add(item.GetString() ?? string.Empty);
                }

                return string.Join(",", parts);
            }

            throw new CliUsageException($"{_context}: modifiers 必须是字符串或字符串数组。");
        }

        public long? GetHwnd(string name)
        {
            if (!TryGetValue(out JsonElement value, name) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long numeric))
            {
                return numeric;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return ParseOptionalHwnd(value.GetString());
            }

            throw new CliUsageException($"{_context}: 参数 {name} 必须是窗口句柄。");
        }

        public DelayRange? GetDelay(params string[] names)
        {
            if (!TryGetValue(out JsonElement value, names) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return ParseDelayRange(value, $"{_context}.{names[0]}");
        }
    }

    private static int ReadIntElement(JsonElement value, string context)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int parsed))
        {
            throw new CliUsageException($"{context} 必须是整数。");
        }

        return parsed;
    }

    private static DelayRange ParseDelayRange(JsonElement value, string context)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            int ms = ReadIntElement(value, context);
            if (ms < 0 || ms > 120000)
            {
                throw new CliUsageException($"{context} 必须在 0-120000 毫秒之间。");
            }

            return new DelayRange(ms, ms);
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var delayArgs = new StepArgs(value, context);
            int min = delayArgs.RequireInt("min", 0, 120000);
            int max = delayArgs.RequireInt("max", 0, 120000);
            if (max < min)
            {
                throw new CliUsageException($"{context}: max 不能小于 min。");
            }

            return new DelayRange(min, max);
        }

        throw new CliUsageException($"{context} 必须是毫秒整数或 {{\"min\":..,\"max\":..}} 对象。");
    }

    private static JsonObject WindowToNode(WindowMatchInfo info)
    {
        return new JsonObject
        {
            ["hwnd"] = info.Hwnd,
            ["processId"] = info.ProcessId,
            ["processName"] = info.ProcessName,
            ["title"] = info.Title,
            ["className"] = info.ClassName,
            ["visible"] = info.Visible,
            ["foreground"] = info.Foreground,
            ["x"] = info.X,
            ["y"] = info.Y,
            ["width"] = info.Width,
            ["height"] = info.Height,
        };
    }

    private static long? ParseOptionalHwnd(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string value = raw.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
            {
                throw new CliUsageException($"窗口句柄无效：{raw}");
            }

            return hex;
        }

        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dec))
        {
            throw new CliUsageException($"窗口句柄无效：{raw}");
        }

        return dec;
    }

    private sealed class GuiChainContext : IDisposable
    {
        private readonly ElementDetectionService? _sharedElementService;
        private ElementDetectionService? _elementService;
        private AppSettings? _baseSettings;

        public GuiChainContext(ElementDetectionService? sharedElementService = null)
        {
            _sharedElementService = sharedElementService;
        }

        public AppSettings GetBaseSettings()
        {
            if (_baseSettings is null)
            {
                _baseSettings = LoadSettings();
                OnnxInferenceRuntime.Configure(_baseSettings);
            }

            return _baseSettings;
        }

        public ElementDetectionService GetElementService()
        {
            return _sharedElementService ?? (_elementService ??= new ElementDetectionService());
        }

        public void Dispose()
        {
            if (_sharedElementService is null)
            {
                _elementService?.Dispose();
            }

            _elementService = null;
        }
    }

    private static readonly HashSet<string> RootAllowedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "steps", "vision", "window", "delayMs", "stopOnError", "timeoutMs",
        "dataDir", "dryRun", "output", "compact",
        "delayBetweenMs", "defaultDelayMs",
        "allowActions", "denyActions", "blockDangerousKeys",
        "language", "languageTag", "model", "elementModel", "cacheDir", "noCache", "cache",
        "backend", "inputSize", "confidence", "iou", "maxDetections",
        "ocrModelTier", "ocrTier", "ocrModelDirectory", "inferenceCacheIdleMinutes",
    };

    private static void ValidateRootKeys(JsonElement root)
    {
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!RootAllowedKeys.Contains(property.Name))
            {
                throw new CliUsageException($"未知顶层字段：{property.Name}");
            }
        }
    }

    private static HashSet<string>? ParseActionSet(StepArgs root, params string[] names)
    {
        if (!root.TryGetValue(out JsonElement value, names) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var parts = new List<string>();
        if (value.ValueKind == JsonValueKind.String)
        {
            parts.AddRange((value.GetString() ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new CliUsageException($"{names[0]} 数组元素必须是字符串。");
                }

                string? text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text.Trim());
                }
            }
        }
        else
        {
            throw new CliUsageException($"{names[0]} 必须是字符串数组或逗号分隔字符串。");
        }

        if (parts.Count == 0)
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in parts)
        {
            set.Add(part.ToLowerInvariant().Replace('_', '-'));
        }

        return set;
    }

    private static bool IsDangerousKeyCombo(string keys)
    {
        string[] parts = keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToArray();
        if (parts.Contains("win") || parts.Contains("windows") || parts.Contains("meta"))
        {
            return true;
        }

        if (parts.Contains("alt") && parts.Contains("f4"))
        {
            return true;
        }

        return false;
    }

    private static void ValidateStepForeground(StepArgs step)
    {
        if (!step.Has("expectProcess", "expectTitle", "expectClass", "expectHwnd"))
        {
            return;
        }

        WindowMatchInfo fg = InputAutomationService.GetForegroundWindowInfo()
            ?? throw new LingoException("无法获取当前前台窗口。");
        string? expectedProcess = step.GetString("expectProcess");
        string? expectedTitle = step.GetString("expectTitle");
        string? expectedClass = step.GetString("expectClass");
        long? expectedHwnd = step.GetHwnd("expectHwnd");

        bool ok = true;
        if (!string.IsNullOrWhiteSpace(expectedProcess))
        {
            string expected = expectedProcess.Trim();
            if (expected.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                expected = expected[..^4];
            }

            ok &= string.Equals(fg.ProcessName, expected, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(expectedTitle))
        {
            ok &= fg.Title.IndexOf(expectedTitle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        if (!string.IsNullOrWhiteSpace(expectedClass))
        {
            ok &= fg.ClassName.IndexOf(expectedClass, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        if (expectedHwnd.HasValue)
        {
            ok &= fg.Hwnd == expectedHwnd.Value;
        }

        if (!ok)
        {
            throw new LingoException(
                $"前台窗口不满足预期（当前 foreground: {fg.ProcessName} | {fg.Title} | {fg.ClassName} | hwnd={fg.Hwnd}）。");
        }
    }

    private static void ValidatePointInVirtualScreen(int x, int y, string context)
    {
        OcrRegionInfo bounds = ScreenCaptureService.GetVirtualScreenBounds();
        if (x < bounds.X || x >= bounds.X + bounds.Width || y < bounds.Y || y >= bounds.Y + bounds.Height)
        {
            throw new LingoException(
                $"{context}: 坐标 ({x},{y}) 超出虚拟屏幕范围 {bounds.Width}x{bounds.Height}（原点 {bounds.X},{bounds.Y}）。");
        }
    }

    private sealed record ChainExecution(JsonObject Result, bool Compact, string? OutputPath);

    private static async Task<int> RunChainAsync(string jsonText)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // chain already finished
            }
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            ChainExecution execution = await ExecuteChainAsync(jsonText, cts.Token).ConfigureAwait(false);
            WriteJsonNode(execution.Result, execution.Compact, execution.OutputPath);
            bool ok = execution.Result["ok"]?.GetValue<bool>() == true;
            return ok ? 0 : 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<ChainExecution> ExecuteChainAsync(
        string jsonText, CancellationToken externalToken, ElementDetectionService? sharedElementService = null)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new CliUsageException("JSON 输入不能为空。");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(jsonText, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            throw new CliUsageException($"JSON 解析失败：{ex.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new CliUsageException("JSON 顶层必须是对象。");
            }

            ValidateRootKeys(root);
            var rootArgs = new StepArgs(root, "JSON");
            string? dataDir = rootArgs.GetString("dataDir");
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                try
                {
                    AppPaths.Configure(dataDir);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or
                                               PathTooLongException or System.Security.SecurityException or IOException)
                {
                    throw new CliUsageException($"dataDir 无效：{ex.Message}");
                }
            }

            if (!rootArgs.TryGetValue(out JsonElement stepsElement, "steps"))
            {
                throw new CliUsageException("JSON 缺少 steps 动作数组。");
            }

            if (stepsElement.ValueKind != JsonValueKind.Array)
            {
                throw new CliUsageException("JSON 的 steps 必须是数组。");
            }

            int totalSteps = stepsElement.GetArrayLength();
            if (totalSteps == 0)
            {
                throw new CliUsageException("JSON 的 steps 不能为空数组。");
            }

            if (totalSteps > 1000)
            {
                throw new CliUsageException("JSON 动作链最多支持 1000 步。");
            }

            bool stopOnError = rootArgs.GetBool("stopOnError", true);
            DelayRange? defaultDelayBetween = rootArgs.GetDelay("delayBetweenMs", "defaultDelayMs", "delayMs");
            bool globalDryRun = rootArgs.GetBool("dryRun");
            bool compact = rootArgs.GetBool("compact");
            string? outputPath = rootArgs.GetString("output");
            HashSet<string>? allowActions = ParseActionSet(rootArgs, "allowActions");
            HashSet<string>? denyActions = ParseActionSet(rootArgs, "denyActions");
            bool blockDangerousKeys = rootArgs.GetBool("blockDangerousKeys");
            int? chainTimeoutMs = rootArgs.GetInt("timeoutMs", 1, 3600000);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            bool cancellationRequested = false;
            bool timedOut = false;
            using CancellationTokenRegistration externalRegistration = externalToken.Register(() =>
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // chain already finished
                }
            });
            System.Threading.Timer? timeoutTimer = null;
            if (chainTimeoutMs.HasValue)
            {
                timeoutTimer = new System.Threading.Timer(_ =>
                {
                    timedOut = true;
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // chain already finished
                    }
                }, null, chainTimeoutMs.Value, Timeout.Infinite);
            }

            try
            {
                var stepResults = new JsonArray();
                using var context = new GuiChainContext(sharedElementService);
                bool allOk = true;
                int completed = 0;
                int index = 0;
                int failed = 0;
                string? chainError = null;
                long chainStarted = Environment.TickCount64;
                CancellationToken token = cts.Token;

                foreach (JsonElement stepElement in stepsElement.EnumerateArray())
                {
                    index++;
                    string contextLabel = $"steps[{index - 1}]";
                    if (stepElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new CliUsageException($"{contextLabel} 必须是对象。");
                    }

                    if (token.IsCancellationRequested)
                    {
                        allOk = false;
                        chainError = timedOut ? "动作链执行超时" : "操作已取消";
                        cancellationRequested |= !timedOut;
                        break;
                    }

                    var step = new StepArgs(stepElement, contextLabel, root);
                    string action = step.RequireString("action").Trim().ToLowerInvariant().Replace('_', '-');
                    if (action == "waitfor")
                    {
                        action = "wait-for";
                    }

                    DelayRange? beforeRange = step.GetDelay("delayBeforeMs");
                    DelayRange? afterRange = step.GetDelay("delayAfterMs", "delayMs");
                    if (afterRange is null && index < totalSteps)
                    {
                        afterRange = defaultDelayBetween;
                    }

                    bool stepDryRun = globalDryRun || step.GetBool("dryRun", false);
                    int delayBefore = beforeRange?.Next() ?? 0;
                    int delayAfter = afterRange?.Next() ?? 0;
                    long stepStarted = Environment.TickCount64;
                    bool ok = true;
                    string? error = null;
                    JsonObject detail = new();
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (allowActions is not null && !allowActions.Contains(action))
                        {
                            throw new LingoException($"动作 '{action}' 不在 allowActions 白名单中。");
                        }

                        if (denyActions is not null && denyActions.Contains(action))
                        {
                            throw new LingoException($"动作 '{action}' 被 denyActions 禁止。");
                        }

                        if (blockDangerousKeys && action is "key" or "keydown" or "keyup")
                        {
                            string keys = step.GetString("keys") ?? string.Empty;
                            if (IsDangerousKeyCombo(keys))
                            {
                                throw new LingoException($"安全策略禁止危险按键组合：{keys}");
                            }
                        }

                        if (!stepDryRun)
                        {
                            if (delayBefore > 0)
                            {
                                await Task.Delay(delayBefore, token).ConfigureAwait(false);
                            }

                            ValidateStepForeground(step);
                        }

                        detail = await ExecuteGuiStepAsync(action, step, stepDryRun, token, context).ConfigureAwait(false);

                        if (!stepDryRun && delayAfter > 0)
                        {
                            await Task.Delay(delayAfter, token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        ok = false;
                        allOk = false;
                        error = timedOut ? "动作链执行超时" : "操作已取消";
                        chainError ??= error;
                        cancellationRequested |= !timedOut;
                    }
                    catch (Exception ex) when (ex is CliUsageException or LingoException or OcrException or
                                                   ElementDetectionException or IOException or UnauthorizedAccessException or
                                                   ArgumentException or NotSupportedException or
                                                   System.Security.SecurityException)
                    {
                        ok = false;
                        error = ex.Message;
                    }

                    long elapsedMs = Environment.TickCount64 - stepStarted;
                    var resultNode = new JsonObject
                    {
                        ["index"] = index,
                        ["action"] = action,
                        ["ok"] = ok,
                        ["dryRun"] = stepDryRun,
                        ["delayBeforeMs"] = delayBefore,
                        ["delayAfterMs"] = delayAfter,
                        ["elapsedMs"] = elapsedMs,
                    };
                    foreach (KeyValuePair<string, JsonNode?> pair in detail)
                    {
                        if (pair.Key is not ("ok" or "action"))
                        {
                            resultNode[pair.Key] = pair.Value?.DeepClone();
                        }
                    }

                    if (!ok)
                    {
                        resultNode["error"] = error ?? "未知错误";
                        allOk = false;
                        failed++;
                    }
                    else
                    {
                        completed++;
                    }

                    stepResults.Add(resultNode);
                    if (!ok && (stopOnError || token.IsCancellationRequested))
                    {
                        break;
                    }
                }

                var final = new JsonObject
                {
                    ["ok"] = allOk && chainError is null,
                    ["action"] = "chain",
                    ["dryRun"] = globalDryRun,
                    ["stepCount"] = totalSteps,
                    ["completed"] = completed,
                    ["failed"] = failed,
                    ["stoppedEarly"] = stepResults.Count < totalSteps,
                    ["cancelled"] = cancellationRequested,
                    ["timedOut"] = timedOut,
                    ["elapsedMs"] = Environment.TickCount64 - chainStarted,
                };
                if (chainError is not null)
                {
                    final["error"] = chainError;
                }

                final["steps"] = stepResults;
                return new ChainExecution(final, compact, outputPath);
            }
            finally
            {
                timeoutTimer?.Dispose();
            }
        }
    }

    private static async Task<JsonObject> ExecuteGuiStepAsync(
        string action, StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        switch (action)
        {
            case "observe":
                return await GuiStepObserveAsync(step, dryRun, token, context).ConfigureAwait(false);
            case "windows":
                return GuiStepWindows(step);
            case "focus":
                return GuiStepFocus(step, dryRun, token);
            case "launch":
                return await GuiStepLaunchAsync(step, dryRun, token).ConfigureAwait(false);
            case "close":
            case "minimize":
            case "maximize":
            case "restore":
                return GuiStepWindowOp(step, action, dryRun, token);
            case "window-move":
                return GuiStepWindowMove(step, dryRun, token);
            case "window-resize":
                return GuiStepWindowResize(step, dryRun, token);
            case "window":
                return GuiStepWindowCommand(step, dryRun, token);
            case "cursor":
                return GuiStepCursor(step, dryRun);
            case "move":
                return step.Has("durationMs") ? GuiStepHover(step, dryRun) : GuiStepMove(step, dryRun);
            case "hover":
                return GuiStepHover(step, dryRun);
            case "click":
                return GuiStepClick(step, "click", null, null, dryRun);
            case "dblclick":
                return GuiStepClick(step, "dblclick", 2, null, dryRun);
            case "rightclick":
                return GuiStepClick(step, "rightclick", null, "right", dryRun);
            case "mousedown":
                return GuiStepMouseButton(step, true, dryRun);
            case "mouseup":
                return GuiStepMouseButton(step, false, dryRun);
            case "drag":
                return GuiStepDrag(step, dryRun);
            case "scroll":
                return GuiStepScroll(step, dryRun);
            case "type":
                return GuiStepType(step, dryRun);
            case "key":
                return GuiStepKey(step, dryRun);
            case "keydown":
            case "keyup":
                return GuiStepKeyDownUp(step, action == "keydown", dryRun);
            case "clipboard":
                if (string.Equals(step.GetString("operation"), "paste", StringComparison.OrdinalIgnoreCase))
                {
                    return GuiStepPaste(step, dryRun);
                }

                return GuiStepClipboard(step, dryRun);
            case "paste":
                return GuiStepPaste(step, dryRun);
            case "wait":
                return await GuiStepWaitAsync(step, dryRun, token).ConfigureAwait(false);
            case "wait-for":
                return await GuiStepWaitForAsync(step, dryRun, token, context).ConfigureAwait(false);
            case "screenshot":
                return GuiStepScreenshot(step, dryRun, token);
            case "ocr":
                return await GuiStepOcrAsync(step, dryRun, token, context).ConfigureAwait(false);
            case "find-text":
                return await GuiStepFindTextAsync(step, dryRun, token, context).ConfigureAwait(false);
            case "elements":
                return await GuiStepElementsAsync(step, dryRun, token, context, requireFilter: false).ConfigureAwait(false);
            case "find-element":
                return await GuiStepElementsAsync(step, dryRun, token, context, requireFilter: true).ConfigureAwait(false);
            case "analyze":
                return await GuiStepAnalyzeAsync(step, dryRun, token, context).ConfigureAwait(false);
            case "info":
                return GuiStepInfo(step, context);
            case "file":
                return await GuiStepFileAsync(step, dryRun, token, context).ConfigureAwait(false);
            default:
                throw new CliUsageException($"{step.Context}: 未知动作 '{action}'。");
        }
    }

    private static (string? Process, string? Title, string? Class, long? Hwnd) GetWindowSelector(StepArgs step)
    {
        if (step.TryGetValue(out JsonElement windowElement, "window") &&
            windowElement.ValueKind == JsonValueKind.Object)
        {
            var windowArgs = new StepArgs(windowElement, $"{step.Context}.window");
            return (
                windowArgs.GetString("process"),
                windowArgs.GetString("title"),
                windowArgs.GetString("class", "className"),
                windowArgs.GetHwnd("hwnd"));
        }

        return (
            step.GetString("process"),
            step.GetString("title"),
            step.GetString("class", "className"),
            step.GetHwnd("hwnd"));
    }

    private static bool HasWindowSelector(StepArgs step, out string? process, out string? title, out string? cls, out long? hwnd)
    {
        (process, title, cls, hwnd) = GetWindowSelector(step);
        return !string.IsNullOrWhiteSpace(process) || !string.IsNullOrWhiteSpace(title) ||
            !string.IsNullOrWhiteSpace(cls) || hwnd.HasValue;
    }

    private static void WaitWithToken(int ms, CancellationToken token)
    {
        if (ms <= 0)
        {
            token.ThrowIfCancellationRequested();
            return;
        }

        if (token.WaitHandle.WaitOne(ms))
        {
            token.ThrowIfCancellationRequested();
        }
    }

    private static WindowMatchInfo WaitForWindowInfo(StepArgs step, int defaultTimeoutMs, CancellationToken token = default)
    {
        HasWindowSelector(step, out string? process, out string? title, out string? cls, out long? hwnd);
        if (string.IsNullOrWhiteSpace(process) && string.IsNullOrWhiteSpace(title) &&
            string.IsNullOrWhiteSpace(cls) && !hwnd.HasValue)
        {
            throw new CliUsageException($"{step.Context}: 需要 process、title、class 或 hwnd 指定窗口。");
        }

        int timeout = step.GetInt("timeout", 0, 600000) ?? defaultTimeoutMs;
        int poll = step.GetInt("poll", 10, 5000) ?? 100;
        long started = Environment.TickCount64;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            WindowMatchInfo? match = InputAutomationService.FindWindow(process, title, cls, hwnd);
            if (match is not null)
            {
                return match;
            }

            long elapsed = Environment.TickCount64 - started;
            if (elapsed >= timeout)
            {
                break;
            }

            WaitWithToken((int)Math.Min(poll, Math.Max(1, timeout - elapsed)), token);
        }

        throw new LingoException("未找到匹配的窗口。");
    }

    private static JsonObject GuiStepWindows(StepArgs step)
    {
        (string? process, string? title, string? cls, _) = GetWindowSelector(step);
        IReadOnlyList<WindowMatchInfo> rows = InputAutomationService.ListWindows(
            process,
            title,
            cls,
            step.GetBool("all") || step.GetBool("includeAll"));
        return new JsonObject
        {
            ["count"] = rows.Count,
            ["windows"] = new JsonArray(rows.Select(row => (JsonNode?)WindowToNode(row)).ToArray()),
        };
    }

    private static JsonObject GuiStepWindowCommand(StepArgs step, bool dryRun, CancellationToken token)
    {
        string operation = (step.GetString("operation") ?? "focus").Trim().ToLowerInvariant().Replace('_', '-');
        return operation switch
        {
            "focus" => GuiStepFocus(step, dryRun, token),
            "close" or "minimize" or "maximize" or "restore" =>
                GuiStepWindowOp(step, operation, dryRun, token),
            "move" => GuiStepWindowMove(step, dryRun, token),
            "resize" => GuiStepWindowResize(step, dryRun, token),
            _ => throw new CliUsageException(
                $"{step.Context}: window operation 只能是 focus、close、minimize、maximize、restore、move 或 resize。"),
        };
    }

    private static JsonObject GuiStepFocus(StepArgs step, bool dryRun, CancellationToken token)
    {
        WindowMatchInfo found = WaitForWindowInfo(step, 0, token);
        WindowMatchInfo info = dryRun ? found : InputAutomationService.FocusWindow(null, null, null, found.Hwnd);
        if (!dryRun && !info.Foreground)
        {
            throw new LingoException("已找到窗口，但未能成功切换为前台窗口。");
        }

        return new JsonObject { ["window"] = WindowToNode(info) };
    }

    private static async Task<JsonObject> GuiStepLaunchAsync(StepArgs step, bool dryRun, CancellationToken token)
    {
        string target = step.RequireString("target");
        string? extraArgs = null;
        if (step.TryGetValue(out JsonElement argsElement, "args") && argsElement.ValueKind != JsonValueKind.Null)
        {
            if (argsElement.ValueKind == JsonValueKind.String)
            {
                extraArgs = argsElement.GetString();
            }
            else if (argsElement.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (JsonElement item in argsElement.EnumerateArray())
                {
                    parts.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.ToString());
                }

                extraArgs = string.Join(" ", parts);
            }
            else
            {
                throw new CliUsageException($"{step.Context}: args 必须是字符串或数组。");
            }
        }

        string? waitProcess = step.GetString("waitProcess");
        string? waitTitle = step.GetString("waitTitle");
        if (step.TryGetValue(out JsonElement waitElement, "wait") &&
            waitElement.ValueKind == JsonValueKind.Object)
        {
            var waitArgs = new StepArgs(waitElement, $"{step.Context}.wait");
            waitProcess = waitArgs.GetString("process") ?? waitProcess;
            waitTitle = waitArgs.GetString("title") ?? waitTitle;
        }

        bool autoFocus = step.GetBool("focus", true);
        if (dryRun)
        {
            return new JsonObject
            {
                ["evaluated"] = false,
                ["target"] = target,
                ["args"] = extraArgs,
                ["cwd"] = step.GetString("cwd"),
                ["waitProcess"] = waitProcess,
                ["waitTitle"] = waitTitle,
                ["focus"] = autoFocus,
                ["pid"] = null,
                ["window"] = null,
            };
        }

        int? pid = InputAutomationService.Launch(target, extraArgs, step.GetString("cwd"));
        WindowMatchInfo? window = null;
        if (!string.IsNullOrWhiteSpace(waitProcess) || !string.IsNullOrWhiteSpace(waitTitle))
        {
            int timeout = step.GetInt("timeout", 0, 600000) ?? 5000;
            int poll = step.GetInt("poll", 10, 5000) ?? 100;
            long started = Environment.TickCount64;
            while (true)
            {
                window = InputAutomationService.FindWindow(waitProcess, waitTitle, null, null);
                if (window is not null)
                {
                    break;
                }

                long elapsed = Environment.TickCount64 - started;
                if (elapsed >= timeout)
                {
                    throw new LingoException($"已启动目标，但等待窗口超时（{timeout}ms）。");
                }

                await Task.Delay((int)Math.Min(poll, Math.Max(1, timeout - elapsed)), token).ConfigureAwait(false);
            }
        }

        if (window is not null && autoFocus)
        {
            window = InputAutomationService.FocusWindow(null, null, null, window.Hwnd);
            if (!window.Foreground)
            {
                throw new LingoException("已启动目标，但未能将窗口切换为前台窗口。");
            }
        }

        return new JsonObject
        {
            ["evaluated"] = true,
            ["target"] = target,
            ["pid"] = pid,
            ["focus"] = autoFocus,
            ["window"] = window is null ? null : WindowToNode(window),
        };
    }

    private static JsonObject GuiStepWindowOp(StepArgs step, string operation, bool dryRun, CancellationToken token)
    {
        WindowMatchInfo info = WaitForWindowInfo(step, 0, token);
        if (!dryRun)
        {
            if (operation == "close")
            {
                InputAutomationService.CloseWindow(info.Hwnd);
            }
            else
            {
                InputAutomationService.SetWindowState(info.Hwnd, operation);
            }
        }

        return new JsonObject { ["window"] = WindowToNode(info) };
    }

    private static JsonObject GuiStepWindowMove(StepArgs step, bool dryRun, CancellationToken token)
    {
        WindowMatchInfo info = WaitForWindowInfo(step, 0, token);
        int x = step.RequireInt("x", -100000, 100000);
        int y = step.RequireInt("y", -100000, 100000);
        if (!dryRun)
        {
            InputAutomationService.MoveWindow(info.Hwnd, x, y);
            info = InputAutomationService.FindWindow(null, null, null, info.Hwnd) ?? info;
        }

        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["window"] = WindowToNode(info),
        };
    }

    private static JsonObject GuiStepWindowResize(StepArgs step, bool dryRun, CancellationToken token)
    {
        WindowMatchInfo info = WaitForWindowInfo(step, 0, token);
        int width = step.RequireInt("width", 1, 20000);
        int height = step.RequireInt("height", 1, 20000);
        if (!dryRun)
        {
            InputAutomationService.ResizeWindow(info.Hwnd, width, height);
            info = InputAutomationService.FindWindow(null, null, null, info.Hwnd) ?? info;
        }

        return new JsonObject
        {
            ["width"] = width,
            ["height"] = height,
            ["window"] = WindowToNode(info),
        };
    }

    private static JsonObject GuiStepCursor(StepArgs step, bool dryRun)
    {
        int? x = step.GetInt("x", -100000, 100000);
        int? y = step.GetInt("y", -100000, 100000);
        if (x.HasValue != y.HasValue)
        {
            throw new CliUsageException($"{step.Context}: x 和 y 必须同时提供。");
        }

        if (x.HasValue)
        {
            ValidatePointInVirtualScreen(x.Value, y!.Value, step.Context);
        }

        if (x.HasValue && !dryRun)
        {
            InputAutomationService.MoveMouse(x.Value, y!.Value);
        }

        if (x.HasValue && dryRun)
        {
            return new JsonObject { ["x"] = x.Value, ["y"] = y!.Value };
        }

        var point = InputAutomationService.GetCursorPosition();
        return new JsonObject { ["x"] = point.X, ["y"] = point.Y };
    }

    private static JsonObject GuiStepMove(StepArgs step, bool dryRun)
    {
        int x = step.RequireInt("x", -100000, 100000);
        int y = step.RequireInt("y", -100000, 100000);
        ValidatePointInVirtualScreen(x, y, step.Context);
        if (!dryRun)
        {
            InputAutomationService.MoveMouse(x, y);
        }

        return new JsonObject { ["x"] = x, ["y"] = y };
    }

    private static JsonObject GuiStepHover(StepArgs step, bool dryRun)
    {
        int x = step.RequireInt("x", -100000, 100000);
        int y = step.RequireInt("y", -100000, 100000);
        ValidatePointInVirtualScreen(x, y, step.Context);
        int duration = step.GetInt("durationMs", 0, 60000) ?? 500;
        if (!dryRun)
        {
            InputAutomationService.Hover(x, y, duration);
        }

        return new JsonObject { ["x"] = x, ["y"] = y, ["durationMs"] = duration };
    }

    private static JsonObject GuiStepClick(StepArgs step, string actionName, int? forcedCount, string? forcedButton, bool dryRun)
    {
        int? x = step.GetInt("x", -100000, 100000);
        int? y = step.GetInt("y", -100000, 100000);
        if (x.HasValue != y.HasValue)
        {
            throw new CliUsageException($"{step.Context}: x 和 y 必须同时提供。");
        }

        bool fromCursor = !x.HasValue;
        if (!x.HasValue)
        {
            var point = InputAutomationService.GetCursorPosition();
            x = point.X;
            y = point.Y;
        }
        else
        {
            ValidatePointInVirtualScreen(x.Value, y!.Value, step.Context);
        }

        string button = (forcedButton ?? step.GetString("button") ?? "left").Trim().ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
        {
            throw new CliUsageException($"{step.Context}: button 只能是 left、right 或 middle。");
        }

        int count = forcedCount ?? step.GetInt("count", 1, 20) ?? 1;
        int holdMs = step.GetInt("holdMs", 10, 5000) ?? 50;
        string? modifiers = step.GetModifiers();
        if (!dryRun)
        {
            InputAutomationService.Click(x!.Value, y!.Value, button, count, modifiers, holdMs);
        }

        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["button"] = button,
            ["count"] = count,
            ["modifiers"] = modifiers,
            ["holdMs"] = holdMs,
            ["fromCursor"] = fromCursor,
        };
    }

    private static JsonObject GuiStepMouseButton(StepArgs step, bool down, bool dryRun)
    {
        int? x = step.GetInt("x", -100000, 100000);
        int? y = step.GetInt("y", -100000, 100000);
        if (x.HasValue != y.HasValue)
        {
            throw new CliUsageException($"{step.Context}: x 和 y 必须同时提供。");
        }

        if (x.HasValue)
        {
            ValidatePointInVirtualScreen(x.Value, y!.Value, step.Context);
        }

        string button = (step.GetString("button") ?? "left").Trim().ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
        {
            throw new CliUsageException($"{step.Context}: button 只能是 left、right 或 middle。");
        }

        if (!dryRun)
        {
            if (down) InputAutomationService.MouseDown(x, y, button);
            else InputAutomationService.MouseUp(x, y, button);
        }

        return new JsonObject { ["x"] = x, ["y"] = y, ["button"] = button };
    }

    private static (int X, int Y) ParsePointElement(JsonElement element, string context)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var pointArgs = new StepArgs(element, context);
            return (pointArgs.RequireInt("x", -100000, 100000), pointArgs.RequireInt("y", -100000, 100000));
        }

        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 2)
        {
            return (
                ReadIntElement(element[0], context),
                ReadIntElement(element[1], context));
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            string[] parts = (element.GetString() ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
            {
                return (ParseIntText(parts[0], context), ParseIntText(parts[1], context));
            }
        }

        throw new CliUsageException($"{context} 必须是 {{x,y}} 对象、[x,y] 数组或 \"x,y\" 字符串。");
    }

    private static JsonObject GuiStepDrag(StepArgs step, bool dryRun)
    {
        int fromX;
        int fromY;
        int toX;
        int toY;
        bool hasFrom = step.TryGetValue(out JsonElement fromElement, "from");
        bool hasTo = step.TryGetValue(out JsonElement toElement, "to");
        if (hasFrom || hasTo)
        {
            if (!hasFrom || !hasTo)
            {
                throw new CliUsageException($"{step.Context}: from 和 to 必须同时提供。");
            }

            (fromX, fromY) = ParsePointElement(fromElement, $"{step.Context}.from");
            (toX, toY) = ParsePointElement(toElement, $"{step.Context}.to");
        }
        else if (step.Has("x1") || step.Has("y1") || step.Has("x2") || step.Has("y2"))
        {
            fromX = step.RequireInt("x1", -100000, 100000);
            fromY = step.RequireInt("y1", -100000, 100000);
            toX = step.RequireInt("x2", -100000, 100000);
            toY = step.RequireInt("y2", -100000, 100000);
        }
        else
        {
            throw new CliUsageException($"{step.Context}: drag 需要 from/to 或 x1/y1/x2/y2。");
        }

        ValidatePointInVirtualScreen(fromX, fromY, $"{step.Context}.from");
        ValidatePointInVirtualScreen(toX, toY, $"{step.Context}.to");

        string button = (step.GetString("button") ?? "left").Trim().ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
        {
            throw new CliUsageException($"{step.Context}: button 只能是 left、right 或 middle。");
        }

        int duration = step.GetInt("durationMs", 0, 60000) ?? 400;
        int hold = step.GetInt("holdMs", 20, 5000) ?? 100;
        string? modifiers = step.GetModifiers();
        if (!dryRun)
        {
            InputAutomationService.Drag(fromX, fromY, toX, toY, button, modifiers, duration, hold);
        }

        return new JsonObject
        {
            ["from"] = new JsonObject { ["x"] = fromX, ["y"] = fromY },
            ["to"] = new JsonObject { ["x"] = toX, ["y"] = toY },
            ["button"] = button,
            ["modifiers"] = modifiers,
            ["durationMs"] = duration,
            ["holdMs"] = hold,
        };
    }

    private static JsonObject GuiStepScroll(StepArgs step, bool dryRun)
    {
        int delta = step.RequireInt("delta", -100, 100);
        int? x = step.GetInt("x", -100000, 100000);
        int? y = step.GetInt("y", -100000, 100000);
        if (x.HasValue != y.HasValue)
        {
            throw new CliUsageException($"{step.Context}: x 和 y 必须同时提供。");
        }

        if (x.HasValue)
        {
            ValidatePointInVirtualScreen(x.Value, y!.Value, step.Context);
        }

        bool horizontal = step.GetBool("horizontal");
        if (!dryRun)
        {
            InputAutomationService.Scroll(x, y, delta, horizontal);
        }

        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["delta"] = delta,
            ["horizontal"] = horizontal,
        };
    }

    private static string ReadStepTextSource(StepArgs step, bool allowTextProperty = true)
    {
        string? text = allowTextProperty ? step.GetString("text", "setText") : null;
        string? file = step.GetString("textFile", "file");
        string? base64 = step.GetString("base64");
        int sources = (text is null ? 0 : 1) + (file is null ? 0 : 1) + (base64 is null ? 0 : 1);
        if (sources != 1)
        {
            throw new CliUsageException($"{step.Context}: text、textFile/file、base64 必须且只能提供一个。");
        }

        if (text is not null)
        {
            return text;
        }

        if (file is not null)
        {
            string fullPath = Path.GetFullPath(file.Trim().Trim('"'));
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"文本文件不存在：{fullPath}", fullPath);
            }

            return File.ReadAllText(fullPath, Encoding.UTF8).TrimEnd('\r', '\n');
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64!));
        }
        catch (FormatException ex)
        {
            throw new CliUsageException($"{step.Context}: base64 无效：{ex.Message}");
        }
    }

    private static JsonObject GuiStepType(StepArgs step, bool dryRun)
    {
        string text = ReadStepTextSource(step);
        if (text.Length == 0)
        {
            throw new CliUsageException($"{step.Context}: 文本内容不能为空。");
        }

        int interval = step.GetInt("intervalMs", 0, 2000) ?? 8;
        string? submit = step.GetString("submit");
        if (!dryRun)
        {
            InputAutomationService.TypeText(text, interval);
            if (!string.IsNullOrWhiteSpace(submit))
            {
                InputAutomationService.PressKey(submit.Trim());
            }
        }

        var result = new JsonObject { ["textLength"] = text.Length, ["intervalMs"] = interval };
        if (!string.IsNullOrWhiteSpace(submit))
        {
            result["submit"] = submit.Trim();
        }

        return result;
    }

    private static JsonObject GuiStepKey(StepArgs step, bool dryRun)
    {
        string keys = step.RequireString("keys");
        int repeat = step.GetInt("repeat", 1, 50) ?? 1;
        int holdMs = step.GetInt("holdMs", 0, 5000) ?? 0;
        if (!dryRun)
        {
            InputAutomationService.PressKey(keys, repeat, holdMs);
        }

        return new JsonObject { ["keys"] = keys, ["repeat"] = repeat, ["holdMs"] = holdMs };
    }

    private static JsonObject GuiStepKeyDownUp(StepArgs step, bool down, bool dryRun)
    {
        string keys = step.RequireString("keys");
        if (!dryRun)
        {
            if (down) InputAutomationService.KeyDown(keys);
            else InputAutomationService.KeyUp(keys);
        }

        return new JsonObject { ["keys"] = keys };
    }

    private static JsonObject GuiStepClipboard(StepArgs step, bool dryRun)
    {
        string? operation = step.GetString("operation")?.Trim().ToLowerInvariant();
        if (step.GetBool("clear") || operation == "clear")
        {
            if (!dryRun)
            {
                InputAutomationService.ClearClipboard();
            }

            return new JsonObject { ["operation"] = "clear" };
        }

        bool hasSetText = step.Has("setText", "text", "textFile", "file", "base64");
        if (operation == "settext" || (operation is null && hasSetText))
        {
            string text = ReadStepTextSource(step);
            if (!dryRun)
            {
                InputAutomationService.SetClipboardText(text);
            }

            return new JsonObject { ["operation"] = "setText", ["textLength"] = text.Length };
        }

        bool hasSetFiles = step.Has("setFile", "setFiles", "files");
        if (operation == "setfiles" || (operation is null && hasSetFiles))
        {
            var paths = new List<string>();
            string? single = step.GetString("setFile");
            if (single is not null)
            {
                paths.Add(single);
            }

            if (step.Has("setFiles"))
            {
                paths.AddRange(step.GetStringArray("setFiles"));
            }

            if (step.Has("files"))
            {
                paths.AddRange(step.GetStringArray("files"));
            }

            if (paths.Count == 0)
            {
                throw new CliUsageException($"{step.Context}: setFile 或 setFiles 至少需要一个文件路径。");
            }

            if (!dryRun)
            {
                InputAutomationService.SetClipboardFiles(paths);
            }

            return new JsonObject
            {
                ["operation"] = "setFiles",
                ["files"] = new JsonArray(paths.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            };
        }

        if (operation is not null && operation != "get")
        {
            throw new CliUsageException($"{step.Context}: 未知 clipboard operation：{operation}");
        }

        if (dryRun)
        {
            return new JsonObject
            {
                ["operation"] = "get",
                ["evaluated"] = false,
            };
        }

        ClipboardContent content = InputAutomationService.GetClipboardContent();
        return new JsonObject
        {
            ["operation"] = "get",
            ["text"] = content.Text,
            ["textLength"] = content.Text.Length,
            ["files"] = new JsonArray(content.Files.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
        };
    }

    private static JsonObject GuiStepPaste(StepArgs step, bool dryRun)
    {
        var files = step.GetStringArray("files");
        bool hasTextSource = step.Has("text", "textFile", "file", "base64");
        if (files.Count > 0 && hasTextSource)
        {
            throw new CliUsageException($"{step.Context}: files 不能与文本来源同时使用。");
        }

        bool textSet = false;
        if (files.Count > 0)
        {
            if (!dryRun)
            {
                InputAutomationService.SetClipboardFiles(files);
            }
        }
        else if (hasTextSource)
        {
            string text = ReadStepTextSource(step);
            if (text.Length == 0)
            {
                throw new CliUsageException($"{step.Context}: 文本内容不能为空。");
            }

            textSet = true;
            if (!dryRun)
            {
                InputAutomationService.SetClipboardText(text);
            }
        }

        if (!dryRun)
        {
            InputAutomationService.PressKey("Ctrl+V");
        }

        return new JsonObject
        {
            ["textSet"] = textSet,
            ["fileCount"] = files.Count,
        };
    }

    private static async Task<JsonObject> GuiStepWaitAsync(StepArgs step, bool dryRun, CancellationToken token)
    {
        int ms = step.RequireInt("ms", 0, 120000);
        if (!dryRun && ms > 0)
        {
            await Task.Delay(ms, token).ConfigureAwait(false);
        }

        return new JsonObject { ["ms"] = ms };
    }

    private static string ResolveScreenSelection(StepArgs step)
    {
        if (!step.TryGetValue(out JsonElement screenEl, "screen") || screenEl.ValueKind == JsonValueKind.Null)
        {
            return "primary";
        }

        string value;
        if (screenEl.ValueKind == JsonValueKind.Number)
        {
            value = ReadIntElement(screenEl, $"{step.Context}.screen").ToString(CultureInfo.InvariantCulture);
        }
        else if (screenEl.ValueKind == JsonValueKind.String)
        {
            value = (screenEl.GetString() ?? "primary").Trim().ToLowerInvariant();
        }
        else
        {
            throw new CliUsageException($"{step.Context}: screen 必须是 primary、all、索引数字或字符串。");
        }

        if (value is "primary" or "all")
        {
            return value;
        }

        int screenCount = ScreenCaptureService.GetScreens().Count;
        if (screenCount == 0)
        {
            throw new LingoException("未检测到可用显示器，无法截屏。");
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) ||
            index < 0 || index >= screenCount)
        {
            throw new CliUsageException($"{step.Context}: screen 取值无效（可用 0-{screenCount - 1}、primary 或 all）。");
        }

        return index.ToString(CultureInfo.InvariantCulture);
    }

    private static ImageRegion? ParseRegionElement(StepArgs step)
    {
        if (!step.TryGetValue(out JsonElement regionEl, "region") || regionEl.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (regionEl.ValueKind == JsonValueKind.String)
        {
            return ParseRegionOption(regionEl.GetString());
        }

        if (regionEl.ValueKind == JsonValueKind.Object)
        {
            var regionArgs = new StepArgs(regionEl, $"{step.Context}.region");
            int x = regionArgs.RequireInt("x", 0, 1000000);
            int y = regionArgs.RequireInt("y", 0, 1000000);
            int width = regionArgs.RequireInt("width", 1, 1000000);
            int height = regionArgs.RequireInt("height", 1, 1000000);
            return new ImageRegion(x, y, width, height);
        }

        throw new CliUsageException($"{step.Context}: region 必须是 \"x,y,w,h\" 字符串或 {{x,y,width,height}} 对象。");
    }

    private static ElementDetectionOptions BuildElementOptionsFromStep(StepArgs step, AppSettings settings)
    {
        string? backend = step.GetString("backend");
        if (!string.IsNullOrWhiteSpace(backend))
        {
            backend = backend.Trim().ToLowerInvariant();
            if (backend is not ("auto" or "cpu" or "directml"))
            {
                throw new CliUsageException($"{step.Context}: backend 只能是 auto、cpu 或 directml。");
            }
        }

        double? confidence = step.GetDouble("confidence", 0.01, 0.99);
        double? iou = step.GetDouble("iou", 0.05, 0.95);
        int? maxDetections = step.GetInt("maxDetections", 1, 300);
        int? inputSize = step.GetInt("inputSize", 320, 1280);
        if (inputSize.HasValue && inputSize.Value % 32 != 0)
        {
            throw new CliUsageException($"{step.Context}: inputSize 必须是 32 的倍数。");
        }

        return new ElementDetectionOptions
        {
            Backend = string.IsNullOrWhiteSpace(backend) ? null : backend,
            ConfidenceThreshold = confidence,
            NmsIouThreshold = iou,
            MaxDetections = maxDetections,
            InputSize = inputSize,
        };
    }

    private static string NormalizeMatchText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (char ch in value)
        {
            if (!char.IsWhiteSpace(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static async Task<JsonObject> GuiStepWaitForAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        bool hasWindow = HasWindowSelector(step, out string? process, out string? title, out string? cls, out long? hwnd);
        string? textNeedle = step.GetString("text");
        string? elementNeedle = step.GetString("elementLabel", "element-label", "element");
        bool hasText = !string.IsNullOrWhiteSpace(textNeedle);
        bool hasElement = !string.IsNullOrWhiteSpace(elementNeedle);
        if (!hasWindow && !hasText && !hasElement)
        {
            throw new CliUsageException($"{step.Context}: wait-for 至少需要窗口选择器、text 或 elementLabel 之一。");
        }

        int timeout = step.GetInt("timeout", 0, 600000) ?? 10000;
        int poll = step.GetInt("poll", 10, 10000) ?? 500;
        bool gone = step.GetBool("gone");
        string screenSelection = ResolveScreenSelection(step);
        ImageRegion? region = ParseRegionElement(step);
        AppSettings settings = PrepareVisualSettings(step, context);
        settings.ElementCacheEnabled = false;
        settings.OcrCacheEnabled = false;
        string? language = ResolveLanguage(step.GetString("language", "languageTag"), settings);

        ElementDetectionOptions? elementOptions = hasElement ? BuildElementOptionsFromStep(step, settings) : null;
        if (dryRun)
        {
            return new JsonObject
            {
                ["matched"] = true,
                ["evaluated"] = false,
                ["gone"] = gone,
                ["timeout"] = timeout,
                ["poll"] = poll,
            };
        }

        ElementDetectionService? elementService = hasElement ? context.GetElementService() : null;
        long started = Environment.TickCount64;
        WindowMatchInfo? lastWindow = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool windowPresent = false;
            if (hasWindow)
            {
                lastWindow = InputAutomationService.FindWindow(process, title, cls, hwnd);
                windowPresent = lastWindow is not null;
            }

            bool textPresent = false;
            bool elementPresent = false;
            if (hasText || hasElement)
            {
                LoadedImage image = CaptureScreenshot(screenSelection, region);
                FrameSnapshot frame = BuildFrame(image);
                if (hasElement)
                {
                    (ElementDetectionData elements, OcrResultData ocr) = await elementService!.DetectWithOcrAsync(
                        "cli", frame, settings,
                        ct => OcrService.RecognizeAsync("cli", frame, language, settings, ct),
                        elementOptions, token).ConfigureAwait(false);
                    if (hasText)
                    {
                        textPresent = NormalizeMatchText(ocr.Text).Contains(NormalizeMatchText(textNeedle));
                    }

                    if (hasElement)
                    {
                        string normalizedNeedle = NormalizeMatchText(elementNeedle);
                        elementPresent = elements.Elements.Any(e =>
                            NormalizeMatchText(e.Label).Contains(normalizedNeedle) ||
                            NormalizeMatchText(e.Text).Contains(normalizedNeedle));
                    }
                }
                else
                {
                    OcrResultData ocr = await OcrService.RecognizeAsync(
                        "cli", frame, language, settings, token).ConfigureAwait(false);
                    textPresent = NormalizeMatchText(ocr.Text).Contains(NormalizeMatchText(textNeedle));
                }
            }

            bool allPresent = true;
            if (hasWindow) allPresent &= windowPresent;
            if (hasText) allPresent &= textPresent;
            if (hasElement) allPresent &= elementPresent;
            bool matched = gone ? !allPresent : allPresent;
            if (matched)
            {
                return new JsonObject
                {
                    ["matched"] = true,
                    ["gone"] = gone,
                    ["elapsedMs"] = Environment.TickCount64 - started,
                    ["textFound"] = hasText ? textPresent : null,
                    ["elementFound"] = hasElement ? elementPresent : null,
                    ["window"] = lastWindow is null ? null : WindowToNode(lastWindow),
                };
            }

            long elapsed = Environment.TickCount64 - started;
            if (elapsed >= timeout)
            {
                break;
            }

            await Task.Delay((int)Math.Min(poll, Math.Max(1, timeout - elapsed)), token).ConfigureAwait(false);
        }

        throw new LingoException($"等待条件超时（{timeout}ms）。");
    }

    private sealed record VisualOptions(
        bool HasWindow,
        string? Process,
        string? Title,
        string? ClassName,
        long? Hwnd,
        string ScreenSelection,
        string WindowCapture,
        ImageRegion? Region,
        string? SavePath,
        bool Fullscreen,
        string? ImagePath);

    private sealed record VisualFrame(LoadedImage Image, FrameSnapshot Frame, WindowMatchInfo? Window);

    private static string? GetStepSavePath(StepArgs step)
    {
        string? raw = step.GetString("savePath", "saveImage", "save-image");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(raw.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or
                                       System.Security.SecurityException)
        {
            throw new CliUsageException($"{step.Context}: savePath 无效：{ex.Message}");
        }
    }

    private static AppSettings PrepareVisualSettings(StepArgs step, GuiChainContext context)
    {
        AppSettings settings = context.GetBaseSettings().Clone();
        string? model = step.GetString("model", "elementModel");
        if (!string.IsNullOrWhiteSpace(model))
        {
            string modelPath = model.Trim().Trim('"');
            try
            {
                settings.ElementModelPath = Path.GetFullPath(modelPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or
                                           PathTooLongException or System.Security.SecurityException)
            {
                throw new CliUsageException($"{step.Context}: model 路径无效：{ex.Message}");
            }
        }

        string? cacheDir = step.GetString("cacheDir", "cache-dir");
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            settings.ElementCacheDirectory = cacheDir.Trim().Trim('"');
        }

        string? ocrTier = step.GetString("ocrModelTier", "ocrTier");
        if (!string.IsNullOrWhiteSpace(ocrTier))
        {
            string normalizedTier = ocrTier.Trim().ToLowerInvariant();
            if (normalizedTier is not (
                    "small" or "mobile" or "server" or "auto" or "default" or "fast" or "high" or "accurate"
                    or "v5" or "v6" or "pp-ocrv5" or "pp-ocrv6" or "ppocrv5" or "ppocrv6"
                    or "v5-mobile" or "v5-server" or "v6-small"
                    or "pp-ocrv5-mobile" or "pp-ocrv5-server" or "pp-ocrv6-small"))
            {
                throw new CliUsageException(
                    $"{step.Context}: ocrModelTier 只能是 small（PP-OCRv6 small）、mobile（PP-OCRv5 mobile）或 server（PP-OCRv5 server）。");
            }

            settings.OcrModelTier = OcrService.NormalizeModelTier(normalizedTier);
        }

        string? ocrModelDirectory = step.GetString("ocrModelDirectory", "ocrModelDir");
        if (!string.IsNullOrWhiteSpace(ocrModelDirectory))
        {
            settings.OcrModelDirectory = ocrModelDirectory.Trim().Trim('"');
        }

        int? idleMinutes = step.GetInt("inferenceCacheIdleMinutes", 0, OnnxInferenceRuntime.MaxIdleMinutes);
        if (idleMinutes.HasValue)
        {
            settings.InferenceCacheIdleMinutes = idleMinutes.Value;
            OnnxInferenceRuntime.ConfigureIdleMinutes(idleMinutes.Value);
        }

        if (step.GetBool("noCache") || !step.GetBool("cache", true))
        {
            settings.ElementCacheEnabled = false;
            settings.OcrCacheEnabled = false;
        }

        string? backend = step.GetString("backend");
        if (!string.IsNullOrWhiteSpace(backend))
        {
            backend = backend.Trim().ToLowerInvariant();
            if (backend is not ("auto" or "cpu" or "directml"))
            {
                throw new CliUsageException($"{step.Context}: backend 只能是 auto、cpu 或 directml。");
            }

            settings.ElementDetectionBackend = backend;
            if (backend == "directml")
            {
                settings.UseDirectML = true;
            }
        }

        int? inputSize = step.GetInt("inputSize", 320, 1280);
        if (inputSize.HasValue)
        {
            if (inputSize.Value % 32 != 0)
            {
                throw new CliUsageException($"{step.Context}: inputSize 必须是 32 的倍数。");
            }

            settings.ElementInputSize = inputSize.Value;
        }

        double? confidence = step.GetDouble("confidence", 0.01, 0.99);
        if (confidence.HasValue)
        {
            settings.ElementConfidenceThreshold = confidence.Value;
        }

        double? iou = step.GetDouble("iou", 0.05, 0.95);
        if (iou.HasValue)
        {
            settings.ElementNmsIouThreshold = iou.Value;
        }

        int? maxDetections = step.GetInt("maxDetections", 1, 300);
        if (maxDetections.HasValue)
        {
            settings.ElementMaxDetections = maxDetections.Value;
        }

        return settings;
    }

    private static VisualOptions ParseVisualOptions(StepArgs step)
    {
        bool fullscreen = step.GetBool("fullscreen");
        ImageRegion? region = ParseRegionElement(step);
        if (fullscreen && region is not null)
        {
            throw new CliUsageException($"{step.Context}: fullscreen 不能与 region 同时使用。");
        }

        if (fullscreen)
        {
            region = null;
        }

        (string? process, string? title, string? cls, long? hwnd) = GetWindowSelector(step);
        bool hasWindow = !string.IsNullOrWhiteSpace(process) || !string.IsNullOrWhiteSpace(title) ||
            !string.IsNullOrWhiteSpace(cls) || hwnd.HasValue;
        string? imageRaw = step.GetString("image", "imagePath");
        string? imagePath = null;
        if (!string.IsNullOrWhiteSpace(imageRaw))
        {
            if (hasWindow)
            {
                throw new CliUsageException($"{step.Context}: image 不能与窗口选择器同时使用。");
            }

            if (fullscreen)
            {
                throw new CliUsageException($"{step.Context}: image 不能与 fullscreen 同时使用。");
            }

            try
            {
                imagePath = Path.GetFullPath(imageRaw.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or
                                           PathTooLongException or System.Security.SecurityException)
            {
                throw new CliUsageException($"{step.Context}: image 路径无效：{ex.Message}");
            }
        }

        string windowCapture = (step.GetString("windowCapture", "window-capture") ?? "screen").Trim().ToLowerInvariant();
        if (windowCapture is not ("screen" or "print"))
        {
            throw new CliUsageException($"{step.Context}: windowCapture 只能是 screen 或 print。");
        }

        string screenSelection = hasWindow || imagePath is not null ? "primary" : ResolveScreenSelection(step);
        string? savePath = GetStepSavePath(step);
        return new VisualOptions(
            hasWindow, process, title, cls, hwnd, screenSelection, windowCapture, region, savePath, fullscreen, imagePath);
    }

    private static JsonObject VisualPlanToNode(VisualOptions options)
    {
        JsonNode? regionNode = null;
        if (options.Region is ImageRegion r)
        {
            regionNode = new JsonObject
            {
                ["x"] = r.X,
                ["y"] = r.Y,
                ["width"] = r.Width,
                ["height"] = r.Height,
            };
        }

        return new JsonObject
        {
            ["evaluated"] = false,
            ["image"] = options.ImagePath,
            ["screen"] = options.HasWindow || options.ImagePath is not null ? null : options.ScreenSelection,
            ["windowCapture"] = options.HasWindow ? options.WindowCapture : null,
            ["fullscreen"] = options.Fullscreen,
            ["region"] = regionNode,
            ["savePath"] = options.SavePath,
        };
    }

    private static VisualFrame CaptureVisualFrame(VisualOptions options, StepArgs step, CancellationToken token)
    {
        WindowMatchInfo? window = null;
        LoadedImage image;
        if (options.ImagePath is not null)
        {
            image = LoadImage(options.ImagePath, options.Region);
        }
        else if (options.HasWindow)
        {
            window = WaitForWindowInfo(step, 0, token);
            image = CaptureWindowScreenshot(window, options.Region, options.WindowCapture);
        }
        else
        {
            image = CaptureScreenshot(options.ScreenSelection, options.Region);
        }

        return new VisualFrame(image, BuildFrame(image), window);
    }

    private static string? SaveVisualIfRequested(VisualFrame frame, VisualOptions options)
    {
        if (options.SavePath is null)
        {
            return null;
        }

        try
        {
            SaveImagePng(frame.Image, options.SavePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                       NotSupportedException or System.Security.SecurityException or LingoException)
        {
            throw new LingoException($"保存截图失败：{ex.Message}");
        }

        return options.SavePath;
    }

    private static JsonObject SerializeToJsonObject<T>(T value)
    {
        return JsonSerializer.SerializeToNode(value, JsonDefaults.Options) as JsonObject
            ?? throw new LingoException("结果序列化失败。");
    }

    private static JsonNode? ScreenshotToNode(ScreenshotInfo? screenshot)
    {
        return screenshot is null ? null : JsonSerializer.SerializeToNode(screenshot, JsonDefaults.Options);
    }

    private static JsonObject RegionToNode(OcrRegionInfo region)
    {
        return new JsonObject
        {
            ["x"] = region.X,
            ["y"] = region.Y,
            ["width"] = region.Width,
            ["height"] = region.Height,
        };
    }

    private static JsonObject MatchToNode(OcrTextMatch match, int originX, int originY)
    {
        return new JsonObject
        {
            ["text"] = match.Text,
            ["lineText"] = match.LineText,
            ["x"] = match.X,
            ["y"] = match.Y,
            ["width"] = match.Width,
            ["height"] = match.Height,
            ["right"] = match.Right,
            ["bottom"] = match.Bottom,
            ["centerX"] = match.CenterX,
            ["centerY"] = match.CenterY,
            ["screenX"] = match.X + originX,
            ["screenY"] = match.Y + originY,
            ["screenRight"] = match.Right + originX,
            ["screenBottom"] = match.Bottom + originY,
            ["screenCenterX"] = match.CenterX + originX,
            ["screenCenterY"] = match.CenterY + originY,
        };
    }

    private static JsonObject ElementToNode(DetectedElement element, int originX, int originY)
    {
        JsonObject node = SerializeToJsonObject(element);
        node["screenX"] = element.X + originX;
        node["screenY"] = element.Y + originY;
        node["screenRight"] = element.Right + originX;
        node["screenBottom"] = element.Bottom + originY;
        node["screenCenterX"] = element.CenterX + originX;
        node["screenCenterY"] = element.CenterY + originY;
        return node;
    }

    private static bool MatchesElementFilter(DetectedElement element, string? label, string? text, string? type)
    {
        if (!string.IsNullOrWhiteSpace(label))
        {
            string needle = NormalizeMatchText(label);
            if (!NormalizeMatchText(element.Label).Contains(needle) &&
                !NormalizeMatchText(element.Text).Contains(needle))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            string needle = NormalizeMatchText(text);
            if (!NormalizeMatchText(element.Text).Contains(needle) &&
                !NormalizeMatchText(element.Label).Contains(needle))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            string needle = NormalizeMatchText(type);
            if (!NormalizeMatchText(element.Type).Contains(needle) &&
                !NormalizeMatchText(element.ClassName).Contains(needle))
            {
                return false;
            }
        }

        return true;
    }

    private static JsonObject GuiStepScreenshot(StepArgs step, bool dryRun, CancellationToken token)
    {
        VisualOptions options = ParseVisualOptions(step);
        if (options.ImagePath is not null)
        {
            throw new CliUsageException($"{step.Context}: screenshot 不支持 image；请使用 ocr/elements/find-text/find-element/analyze。");
        }

        if (dryRun)
        {
            JsonObject plan = VisualPlanToNode(options);
            plan["saved"] = false;
            plan["savedImagePath"] = options.SavePath;
            return plan;
        }

        VisualFrame frame = CaptureVisualFrame(options, step, token);
        string? savedPath = SaveVisualIfRequested(frame, options);
        var result = new JsonObject
        {
            ["evaluated"] = true,
            ["saved"] = savedPath is not null,
            ["savedImagePath"] = savedPath,
            ["width"] = frame.Image.Width,
            ["height"] = frame.Image.Height,
            ["fullWidth"] = frame.Image.FullWidth,
            ["fullHeight"] = frame.Image.FullHeight,
            ["x"] = frame.Image.OffsetX,
            ["y"] = frame.Image.OffsetY,
            ["screen"] = options.HasWindow ? null : options.ScreenSelection,
            ["windowCapture"] = options.HasWindow ? options.WindowCapture : null,
            ["screenshot"] = ScreenshotToNode(frame.Image.Screenshot),
        };
        if (frame.Window is not null)
        {
            result["window"] = WindowToNode(frame.Window);
        }

        return result;
    }

    private static async Task<JsonObject> GuiStepOcrAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        VisualOptions options = ParseVisualOptions(step);
        AppSettings settings = PrepareVisualSettings(step, context);
        string? language = ResolveLanguage(step.GetString("language", "languageTag"), settings);
        if (dryRun)
        {
            JsonObject plan = VisualPlanToNode(options);
            plan["language"] = language ?? "auto";
            return plan;
        }

        VisualFrame frame = CaptureVisualFrame(options, step, token);
        string? savedPath = SaveVisualIfRequested(frame, options);
        OcrResultData ocr = await OcrService.RecognizeAsync("gui", frame.Frame, language, settings, token)
            .ConfigureAwait(false);
        JsonObject result = SerializeToJsonObject(ocr);
        result["evaluated"] = true;
        if (frame.Window is not null)
        {
            result["window"] = WindowToNode(frame.Window);
        }

        if (savedPath is not null)
        {
            result["savedImagePath"] = savedPath;
        }

        return result;
    }

    private static async Task<JsonObject> GuiStepFindTextAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        VisualOptions options = ParseVisualOptions(step);
        AppSettings settings = PrepareVisualSettings(step, context);
        string? language = ResolveLanguage(step.GetString("language", "languageTag"), settings);
        string query = step.RequireString("query");
        string matchMode = (step.GetString("matchMode", "match-mode") ?? "contains").Trim().ToLowerInvariant();
        if (matchMode is not ("contains" or "exact" or "regex"))
        {
            throw new CliUsageException($"{step.Context}: matchMode 只能是 contains、exact 或 regex。");
        }

        bool ignoreCase = step.GetBool("ignoreCase", true);
        int maxResults = step.GetInt("maxResults", 1, 500) ?? 20;
        if (dryRun)
        {
            JsonObject plan = VisualPlanToNode(options);
            plan["query"] = query;
            plan["matchMode"] = matchMode;
            plan["ignoreCase"] = ignoreCase;
            plan["maxResults"] = maxResults;
            plan["language"] = language ?? "auto";
            plan["count"] = 0;
            plan["truncated"] = false;
            plan["matches"] = new JsonArray();
            return plan;
        }

        VisualFrame frame = CaptureVisualFrame(options, step, token);
        string? savedPath = SaveVisualIfRequested(frame, options);
        OcrResultData ocr = await OcrService.RecognizeAsync("gui", frame.Frame, language, settings, token)
            .ConfigureAwait(false);
        (List<OcrTextMatch> matches, bool truncated) = OcrTextSearch.Find(
            ocr, query, matchMode, ignoreCase, maxResults);
        int originX = frame.Image.Screenshot?.X ?? 0;
        int originY = frame.Image.Screenshot?.Y ?? 0;
        var result = new JsonObject
        {
            ["evaluated"] = true,
            ["query"] = query,
            ["matchMode"] = matchMode,
            ["ignoreCase"] = ignoreCase,
            ["maxResults"] = maxResults,
            ["count"] = matches.Count,
            ["truncated"] = truncated,
            ["matches"] = new JsonArray(matches.Select(m => (JsonNode?)MatchToNode(m, originX, originY)).ToArray()),
            ["language"] = ocr.Language,
            ["region"] = RegionToNode(ocr.Region),
            ["fullWidth"] = ocr.FullWidth,
            ["fullHeight"] = ocr.FullHeight,
            ["cacheHit"] = ocr.CacheHit,
            ["originX"] = originX,
            ["originY"] = originY,
            ["screenshot"] = ScreenshotToNode(frame.Image.Screenshot),
        };
        if (frame.Window is not null)
        {
            result["window"] = WindowToNode(frame.Window);
        }

        if (savedPath is not null)
        {
            result["savedImagePath"] = savedPath;
        }

        return result;
    }

    private static async Task<JsonObject> GuiStepElementsAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context, bool requireFilter)
    {
        VisualOptions options = ParseVisualOptions(step);
        AppSettings settings = PrepareVisualSettings(step, context);
        string? language = ResolveLanguage(step.GetString("language", "languageTag"), settings);
        bool fusion = step.GetBool("fusion", true) && !step.GetBool("noFusion");
        string? label = step.GetString("label");
        string? text = step.GetString("text");
        string? type = step.GetString("type", "elementType");
        bool hasFilter = !string.IsNullOrWhiteSpace(label) || !string.IsNullOrWhiteSpace(text) ||
            !string.IsNullOrWhiteSpace(type);
        if (requireFilter && !hasFilter)
        {
            throw new CliUsageException($"{step.Context}: find-element 至少需要 label、text 或 type 之一。");
        }

        ElementDetectionOptions elementOptions = BuildElementOptionsFromStep(step, settings);
        if (dryRun)
        {
            JsonObject plan = VisualPlanToNode(options);
            plan["language"] = language ?? "auto";
            plan["fusion"] = fusion;
            plan["label"] = label;
            plan["text"] = text;
            plan["type"] = type;
            plan["evaluated"] = false;
            if (requireFilter)
            {
                plan["count"] = 0;
                plan["matches"] = new JsonArray();
            }
            else
            {
                plan["elementCount"] = 0;
                plan["elements"] = new JsonArray();
            }

            return plan;
        }

        VisualFrame frame = CaptureVisualFrame(options, step, token);
        string? savedPath = SaveVisualIfRequested(frame, options);
        ElementDetectionService service = context.GetElementService();
        ElementDetectionData elements;
        OcrResultData? ocr = null;
        if (fusion)
        {
            (elements, ocr) = await service.DetectWithOcrAsync(
                "gui", frame.Frame, settings,
                ct => OcrService.RecognizeAsync("gui", frame.Frame, language, settings, ct),
                elementOptions, token).ConfigureAwait(false);
        }
        else
        {
            elements = await service.DetectAsync(
                "gui", frame.Frame, settings, null, elementOptions, token).ConfigureAwait(false);
        }

        List<DetectedElement> selected = elements.Elements
            .Where(element => MatchesElementFilter(element, label, text, type))
            .ToList();
        int originX = frame.Image.Screenshot?.X ?? 0;
        int originY = frame.Image.Screenshot?.Y ?? 0;

        if (!requireFilter)
        {
            JsonObject result = SerializeToJsonObject(elements);
            result["evaluated"] = true;
            result["elements"] = new JsonArray(selected.Select(e => (JsonNode?)ElementToNode(e, originX, originY)).ToArray());
            result["elementCount"] = selected.Count;
            if (hasFilter)
            {
                result["totalElementCount"] = elements.ElementCount;
            }

            result["originX"] = originX;
            result["originY"] = originY;
            if (frame.Window is not null)
            {
                result["window"] = WindowToNode(frame.Window);
            }

            if (savedPath is not null)
            {
                result["savedImagePath"] = savedPath;
            }

            return result;
        }

        var found = new JsonObject
        {
            ["evaluated"] = true,
            ["label"] = label,
            ["text"] = text,
            ["type"] = type,
            ["fusion"] = fusion,
            ["count"] = selected.Count,
            ["elementCount"] = elements.ElementCount,
            ["matches"] = new JsonArray(selected.Select(e => (JsonNode?)ElementToNode(e, originX, originY)).ToArray()),
            ["region"] = RegionToNode(elements.Region),
            ["fullWidth"] = elements.FullWidth,
            ["fullHeight"] = elements.FullHeight,
            ["modelName"] = elements.ModelName,
            ["modelVersion"] = elements.ModelVersion,
            ["cacheHit"] = elements.CacheHit,
            ["originX"] = originX,
            ["originY"] = originY,
            ["screenshot"] = ScreenshotToNode(frame.Image.Screenshot),
        };
        if (ocr is not null)
        {
            found["language"] = ocr.Language;
        }

        if (frame.Window is not null)
        {
            found["window"] = WindowToNode(frame.Window);
        }

        if (savedPath is not null)
        {
            found["savedImagePath"] = savedPath;
        }

        return found;
    }

    private static async Task<JsonObject> GuiStepAnalyzeAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        VisualOptions options = ParseVisualOptions(step);
        AppSettings settings = PrepareVisualSettings(step, context);
        string? language = ResolveLanguage(step.GetString("language", "languageTag"), settings);
        bool ocrFlag = step.GetBool("ocr");
        bool elementsFlag = step.GetBool("elements");
        bool noFusion = step.GetBool("noFusion") ||
            (step.Has("fusion") && !step.GetBool("fusion", true));
        if (!ocrFlag && !elementsFlag)
        {
            if (noFusion)
            {
                elementsFlag = true;
            }
            else
            {
                ocrFlag = true;
                elementsFlag = true;
            }
        }

        if (noFusion && ocrFlag)
        {
            throw new CliUsageException($"{step.Context}: fusion:false/noFusion 不能与 ocr:true 同时使用。");
        }

        ElementDetectionOptions elementOptions = BuildElementOptionsFromStep(step, settings);
        if (dryRun)
        {
            JsonObject plan = VisualPlanToNode(options);
            plan["language"] = language ?? "auto";
            plan["wantOcr"] = ocrFlag;
            plan["wantElements"] = elementsFlag;
            plan["fusion"] = !noFusion;
            return plan;
        }

        VisualFrame frame = CaptureVisualFrame(options, step, token);
        string? savedPath = SaveVisualIfRequested(frame, options);
        JsonObject result;
        if (ocrFlag && elementsFlag)
        {
            ElementDetectionService service = context.GetElementService();
            (ElementDetectionData elements, OcrResultData ocr) = await service.DetectWithOcrAsync(
                "gui", frame.Frame, settings,
                ct => OcrService.RecognizeAsync("gui", frame.Frame, language, settings, ct),
                elementOptions, token).ConfigureAwait(false);
            result = SerializeToJsonObject(ocr with { Elements = elements });
        }
        else if (elementsFlag)
        {
            ElementDetectionService service = context.GetElementService();
            ElementDetectionData elements;
            if (noFusion)
            {
                elements = await service.DetectAsync(
                    "gui", frame.Frame, settings, null, elementOptions, token).ConfigureAwait(false);
            }
            else
            {
                (elements, _) = await service.DetectWithOcrAsync(
                    "gui", frame.Frame, settings,
                    ct => OcrService.RecognizeAsync("gui", frame.Frame, language, settings, ct),
                    elementOptions, token).ConfigureAwait(false);
            }

            result = SerializeToJsonObject(elements);
        }
        else
        {
            OcrResultData ocr = await OcrService.RecognizeAsync("gui", frame.Frame, language, settings, token)
                .ConfigureAwait(false);
            result = SerializeToJsonObject(ocr);
        }

        result["evaluated"] = true;
        if (frame.Window is not null)
        {
            result["window"] = WindowToNode(frame.Window);
        }

        if (savedPath is not null)
        {
            result["savedImagePath"] = savedPath;
        }

        return result;
    }

    private static async Task<JsonObject> GuiStepObserveAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        string mode = (step.GetString("mode") ?? "all").Trim().ToLowerInvariant();
        if (mode is "text" or "element")
        {
            // OCR is always fused into element observation now; keep legacy mode names as aliases.
            mode = "all";
        }

        if (mode is not ("all" or "windows" or "env"))
        {
            throw new CliUsageException($"{step.Context}: observe mode 只能是 all、windows 或 env。");
        }

        if (mode == "env")
        {
            JsonObject env = GuiStepInfo(step, context);
            env["mode"] = mode;
            return env;
        }

        if (mode == "windows")
        {
            JsonObject info = GuiStepInfo(step, context);
            JsonObject windows = GuiStepWindows(step);
            info["mode"] = mode;
            info["windowCount"] = windows["count"]?.DeepClone();
            info["windows"] = windows["windows"]?.DeepClone();
            return info;
        }

        JsonObject combined = await GuiStepAnalyzeAsync(step, dryRun, token, context).ConfigureAwait(false);
        if (dryRun)
        {
            return combined;
        }

        JsonObject environment = GuiStepInfo(step, context);
        JsonObject allWindows = GuiStepWindows(step);
        foreach (KeyValuePair<string, JsonNode?> pair in environment)
        {
            if (!combined.ContainsKey(pair.Key))
            {
                combined[pair.Key] = pair.Value?.DeepClone();
            }
        }

        combined["mode"] = mode;
        combined["windowCount"] = allWindows["count"]?.DeepClone();
        combined["windows"] = allWindows["windows"]?.DeepClone();

        string? query = step.GetString("query");
        if (!string.IsNullOrWhiteSpace(query))
        {
            FilterObserveResultByQuery(combined, query.Trim());
        }

        return combined;
    }

    private static void FilterObserveResultByQuery(JsonObject result, string query)
    {
        string needle = NormalizeMatchText(query);
        result["query"] = query;

        JsonArray? elements = null;
        if (result["elements"] is JsonObject elementsObject &&
            elementsObject["elements"] is JsonArray nestedElements)
        {
            elements = nestedElements;
        }
        else if (result["elements"] is JsonArray directElements)
        {
            elements = directElements;
        }

        if (elements is not null)
        {
            int total = elements.Count;
            var filtered = new JsonArray();
            foreach (JsonNode? node in elements)
            {
                if (node is JsonObject elementObj && ElementMatchesQuery(elementObj, needle))
                {
                    filtered.Add(elementObj.DeepClone());
                }
            }

            if (result["elements"] is JsonObject elementsObjectResult)
            {
                elementsObjectResult["elements"] = filtered;
                elementsObjectResult["elementCount"] = filtered.Count;
                elementsObjectResult["totalElementCount"] = total;
            }
            else
            {
                result["elements"] = filtered;
                result["elementCount"] = filtered.Count;
                result["totalElementCount"] = total;
            }
        }

        if (result["lines"] is JsonArray lines)
        {
            var matchedLines = new JsonArray();
            var matchedText = new List<string>();
            foreach (JsonNode? node in lines)
            {
                if (node is not JsonObject line)
                {
                    continue;
                }

                string lineText = ReadNodeString(line, "text") ?? ReadNodeString(line, "lineText") ?? string.Empty;
                if (NormalizeMatchText(lineText).Contains(needle, StringComparison.Ordinal))
                {
                    matchedLines.Add(line.DeepClone());
                    matchedText.Add(lineText);
                }
            }

            string text = string.Join("\n", matchedText);
            result["lines"] = matchedLines;
            result["lineCount"] = matchedLines.Count;
            result["text"] = text;
            result["hasText"] = matchedLines.Count > 0;
            result["charCount"] = text.Length;
            result.Remove("words");
            result["wordCount"] = 0;
        }
        else if (result["text"] is JsonValue textValue && textValue.TryGetValue(out string? fullText) &&
                 fullText is not null)
        {
            string[] matchedLines = fullText
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => NormalizeMatchText(line).Contains(needle, StringComparison.Ordinal))
                .ToArray();
            string text = string.Join("\n", matchedLines);
            result["text"] = text;
            result["hasText"] = matchedLines.Length > 0;
            result["charCount"] = text.Length;
        }
    }

    private static string? ReadNodeString(JsonObject obj, string name)
    {
        return obj[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }

    private static bool ElementMatchesQuery(JsonObject element, string normalizedQuery)
    {
        foreach (string name in new[] { "label", "text", "type", "className" })
        {
            string value = ReadNodeString(element, name) ?? string.Empty;
            if (NormalizeMatchText(value).Contains(normalizedQuery, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<JsonObject> GuiStepFileAsync(
        StepArgs step, bool dryRun, CancellationToken token, GuiChainContext context)
    {
        token.ThrowIfCancellationRequested();
        await Task.CompletedTask.ConfigureAwait(false);
        string operation = (step.GetString("operation") ?? string.Empty).Trim().ToLowerInvariant();
        if (operation is not ("write" or "mkdir" or "rename" or "delete"))
        {
            throw new CliUsageException(
                $"{step.Context}: file operation 只能是 write、mkdir、rename 或 delete。");
        }

        AppSettings settings = context.GetBaseSettings();
        string path = ResolveManagedFilePath(step.RequireString("path"), step.Context, settings, operation);

        if (operation == "write")
        {
            return FileWrite(step, path, dryRun);
        }

        if (operation == "mkdir")
        {
            bool parents = step.GetBool("parents", true);
            bool existed = Directory.Exists(path);
            if (File.Exists(path))
            {
                throw new LingoException($"路径已存在且不是目录：{path}");
            }

            if (!dryRun)
            {
                if (!parents && !Directory.Exists(Path.GetDirectoryName(path)))
                {
                    throw new LingoException($"父目录不存在：{Path.GetDirectoryName(path)}（可设置 parents:true）");
                }

                Directory.CreateDirectory(path);
            }

            return new JsonObject
            {
                ["operation"] = "mkdir",
                ["path"] = path,
                ["created"] = !existed,
                ["existedBefore"] = existed,
                ["parents"] = parents,
            };
        }

        if (operation == "rename")
        {
            string toRaw = step.RequireString("to");
            string to = ResolveManagedFilePath(toRaw, $"{step.Context}.to", settings, operation);
            bool overwrite = step.GetBool("overwrite");
            bool parents = step.GetBool("parents");
            bool sourceIsFile = File.Exists(path);
            bool sourceIsDir = Directory.Exists(path);
            if (!sourceIsFile && !sourceIsDir)
            {
                throw new LingoException($"源路径不存在：{path}");
            }

            bool targetExists = File.Exists(to) || Directory.Exists(to);
            if (targetExists && !overwrite)
            {
                throw new LingoException($"目标路径已存在：{to}（可设置 overwrite:true）");
            }

            if (targetExists && overwrite && !sourceIsFile)
            {
                throw new LingoException($"目录重命名不支持覆盖已有目标：{to}");
            }

            string? targetParent = Path.GetDirectoryName(to);
            if (!dryRun)
            {
                if (!string.IsNullOrEmpty(targetParent) && !Directory.Exists(targetParent))
                {
                    if (!parents)
                    {
                        throw new LingoException($"目标父目录不存在：{targetParent}（可设置 parents:true）");
                    }

                    Directory.CreateDirectory(targetParent);
                }

                if (sourceIsFile)
                {
                    File.Move(path, to, overwrite);
                }
                else
                {
                    Directory.Move(path, to);
                }
            }

            return new JsonObject
            {
                ["operation"] = "rename",
                ["from"] = path,
                ["to"] = to,
                ["moved"] = !dryRun,
                ["overwritten"] = targetExists && overwrite,
                ["kind"] = sourceIsFile ? "file" : "directory",
            };
        }

        // delete
        bool recursive = step.GetBool("recursive");
        bool fileExists = File.Exists(path);
        bool dirExists = Directory.Exists(path);
        if (!fileExists && !dirExists)
        {
            throw new LingoException($"路径不存在：{path}");
        }

        if (dirExists && !recursive &&
            Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new LingoException($"目录非空，删除需要设置 recursive:true：{path}");
        }

        if (!dryRun)
        {
            if (fileExists)
            {
                File.Delete(path);
            }
            else
            {
                Directory.Delete(path, recursive);
            }
        }

        return new JsonObject
        {
            ["operation"] = "delete",
            ["path"] = path,
            ["deleted"] = !dryRun,
            ["recursive"] = recursive,
            ["kind"] = fileExists ? "file" : "directory",
        };
    }

    private static JsonObject FileWrite(StepArgs step, string path, bool dryRun)
    {
        string mode = (step.GetString("mode") ?? "create").Trim().ToLowerInvariant();
        if (mode is not ("create" or "overwrite" or "append"))
        {
            throw new CliUsageException($"{step.Context}: file write mode 只能是 create、overwrite 或 append。");
        }

        if (Directory.Exists(path))
        {
            throw new LingoException($"路径是目录，不能写入文件：{path}");
        }

        bool exists = File.Exists(path);
        if (mode == "create" && exists)
        {
            throw new LingoException($"文件已存在：{path}（可改用 overwrite 或 append）");
        }

        bool parents = step.GetBool("parents");
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
        {
            if (!parents)
            {
                throw new LingoException($"父目录不存在：{parent}（可设置 parents:true）");
            }

            if (!dryRun)
            {
                Directory.CreateDirectory(parent);
            }
        }

        string content = step.GetString("content") ?? string.Empty;
        Encoding encoding = ResolveFileEncoding(step.GetString("encoding"));
        byte[] bytes = encoding.GetBytes(content);
        if (!dryRun)
        {
            WriteFileAtomic(path, content, encoding, mode);
        }

        return new JsonObject
        {
            ["operation"] = "write",
            ["mode"] = mode,
            ["path"] = path,
            ["bytes"] = bytes.Length,
            ["created"] = mode != "append" ? !exists : false,
            ["overwritten"] = mode == "overwrite" && exists,
            ["appended"] = mode == "append",
            ["encoding"] = NormalizeEncodingName(step.GetString("encoding")),
        };
    }

    private static void WriteFileAtomic(string path, string content, Encoding encoding, string mode)
    {
        if (mode == "append")
        {
            using var appendStream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var appendWriter = new StreamWriter(appendStream, encoding);
            appendWriter.Write(content);
            appendWriter.Flush();
            return;
        }

        if (mode == "create")
        {
            using var createStream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var createWriter = new StreamWriter(createStream, encoding);
            createWriter.Write(content);
            createWriter.Flush();
            return;
        }

        string directory = Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory();
        string tempPath = Path.Combine(
            directory, "." + Path.GetFileName(path) + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, encoding))
            {
                writer.Write(content);
                writer.Flush();
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // best effort cleanup
            }

            throw;
        }
    }

    private static string ResolveManagedFilePath(string rawPath, string context, AppSettings settings, string operation)
    {
        string trimmed = (rawPath ?? string.Empty).Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            throw new CliUsageException($"{context}: 文件路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or
                                       System.Security.SecurityException)
        {
            throw new CliUsageException($"{context}: 路径无效：{ex.Message}");
        }

        string root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (string.Equals(fullPath.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            throw new LingoException($"{context}: 不允许直接操作磁盘根目录：{fullPath}");
        }

        if (IsProtectedSystemPath(fullPath))
        {
            throw new LingoException($"{context}: 不允许操作系统目录：{fullPath}");
        }

        List<string> allowedRoots = GetAllowedFileRoots(settings);
        if (allowedRoots.Count > 0 && !allowedRoots.Any(r => IsPathWithinRoot(fullPath, r)))
        {
            throw new LingoException(
                $"{context}: 路径不在允许的 fileRoots 范围内：{fullPath}。允许目录：{string.Join(", ", allowedRoots)}");
        }

        return fullPath;
    }

    private static List<string> GetAllowedFileRoots(AppSettings settings)
    {
        var values = new List<string>();
        if (settings.FileRoots is not null)
        {
            values.AddRange(settings.FileRoots);
        }

        string? env = Environment.GetEnvironmentVariable("LINGO_FILE_ROOTS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            values.AddRange(env.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var roots = new List<string>();
        foreach (string value in values)
        {
            string trimmed = (value ?? string.Empty).Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                continue;
            }

            try
            {
                string full = Path.GetFullPath(trimmed);
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    roots.Add(full);
                }
            }
            catch
            {
                // Ignore invalid configured roots.
            }
        }

        return roots;
    }

    private static bool IsPathWithinRoot(string path, string root)
    {
        string normalizedRoot = root.TrimEnd('\\', '/');
        if (string.Equals(path, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProtectedSystemPath(string fullPath)
    {
        string[] protectedDirs =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        };
        foreach (string dir in protectedDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            string normalized = Path.GetFullPath(dir).TrimEnd('\\', '/');
            if (string.Equals(fullPath, normalized, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Encoding ResolveFileEncoding(string? value)
    {
        string name = NormalizeEncodingName(value);
        return name switch
        {
            "utf-8-bom" => new UTF8Encoding(true),
            "utf-16le" => new UnicodeEncoding(false, false),
            "utf-16be" => new UnicodeEncoding(true, false),
            "ascii" => Encoding.ASCII,
            _ => new UTF8Encoding(false),
        };
    }

    private static string NormalizeEncodingName(string? value)
    {
        string name = (value ?? "utf-8").Trim().ToLowerInvariant();
        return name switch
        {
            "utf8" or "utf-8" => "utf-8",
            "utf8-bom" or "utf-8-bom" or "utf-8-sig" => "utf-8-bom",
            "utf16" or "utf-16" or "utf16le" or "utf-16le" or "unicode" => "utf-16le",
            "utf16be" or "utf-16be" => "utf-16be",
            "ascii" => "ascii",
            _ => throw new CliUsageException($"不支持的文本编码：{value}（可选 utf-8、utf-8-bom、utf-16le、utf-16be、ascii）。"),
        };
    }

    private static JsonObject GuiStepInfo(StepArgs step, GuiChainContext context)
    {
        AppSettings settings = PrepareVisualSettings(step, context);
        string? modelPath = null;
        string? modelError = null;
        try
        {
            modelPath = ElementDetectionService.ResolveModelPath(settings.ElementModelPath);
        }
        catch (ElementDetectionException ex)
        {
            modelError = ex.Message;
        }

        OcrModelFiles? ocrModels = null;
        string? ocrModelError = null;
        try
        {
            ocrModels = OcrService.ResolveModelFiles(settings);
        }
        catch (OcrException ex)
        {
            ocrModelError = ex.Message;
        }

        string? cacheDirectory = null;
        string? cacheError = null;
        try
        {
            cacheDirectory = ElementDetectionService.ResolveElementCacheDirectory(settings);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or
                                       System.Security.SecurityException)
        {
            cacheError = ex.Message;
        }

        string resolvedBackend = !settings.UseDirectML
            ? "cpu"
            : string.Equals(settings.ElementDetectionBackend, "cpu", StringComparison.OrdinalIgnoreCase)
                ? "cpu"
                : "directml";
        IReadOnlyList<ScreenInfo> screens = ScreenCaptureService.GetScreens();
        OcrRegionInfo virtualScreen = ScreenCaptureService.GetVirtualScreenBounds();
        WindowMatchInfo? foreground = InputAutomationService.GetForegroundWindowInfo();
        var info = new JsonObject
        {
            ["evaluated"] = true,
            ["version"] = CliVersion(),
            ["secureDesktop"] = InputAutomationService.IsSecureDesktopActive(),
            ["foregroundWindow"] = foreground is null ? null : WindowToNode(foreground),
            ["ocrLanguages"] = new JsonArray(OcrService.GetAvailableLanguages()
                .Select(lang => (JsonNode?)JsonValue.Create(lang)).ToArray()),
            ["ocrDefaultLanguage"] = string.IsNullOrWhiteSpace(settings.OcrDefaultLanguage)
                ? "auto"
                : settings.OcrDefaultLanguage,
            ["useDirectML"] = settings.UseDirectML,
            ["configuredBackend"] = resolvedBackend,
            ["directMlAvailable"] = ElementDetectionService.IsDirectMlAvailable(),
            ["modelAvailable"] = modelPath is not null,
            ["modelPath"] = modelPath,
            ["modelError"] = modelError,
            ["modelSearchDirectory"] = Path.Combine(AppContext.BaseDirectory, "Models"),
            ["dataDirectory"] = AppPaths.DataDirectory,
            ["screens"] = new JsonArray(screens.Select(screen => (JsonNode?)new JsonObject
            {
                ["index"] = screen.Index,
                ["deviceName"] = screen.DeviceName,
                ["primary"] = screen.Primary,
                ["x"] = screen.X,
                ["y"] = screen.Y,
                ["width"] = screen.Width,
                ["height"] = screen.Height,
            }).ToArray()),
            ["virtualScreen"] = new JsonObject
            {
                ["x"] = virtualScreen.X,
                ["y"] = virtualScreen.Y,
                ["width"] = virtualScreen.Width,
                ["height"] = virtualScreen.Height,
            },
            ["elementInputSize"] = settings.ElementInputSize,
            ["elementConfidenceThreshold"] = settings.ElementConfidenceThreshold,
            ["elementNmsIouThreshold"] = settings.ElementNmsIouThreshold,
            ["elementMaxDetections"] = settings.ElementMaxDetections,
            ["elementCacheEnabled"] = settings.ElementCacheEnabled,
            ["elementCacheDirectory"] = cacheDirectory,
            ["elementCacheDefaultDirectory"] = ElementDetectionService.DefaultElementCacheDirectory,
            ["elementCacheMaxFiles"] = settings.ElementCacheMaxFiles,
            ["ocrEngine"] = ocrModels?.Version ?? OcrService.GetModelVersionForTier(settings.OcrModelTier),
            ["ocrModelVersion"] = ocrModels?.Version ?? OcrService.GetModelVersionForTier(settings.OcrModelTier),
            ["ocrModelTier"] = ocrModels?.Tier ?? OcrService.NormalizeModelTier(settings.OcrModelTier),
            ["ocrModelTiers"] = new JsonArray("small", "mobile", "server"),
            ["ocrModelAvailable"] = ocrModels is not null,
            ["ocrModelDirectory"] = ocrModels?.Directory,
            ["ocrModelError"] = ocrModelError,
            ["ocrDetModelPath"] = ocrModels?.DetModelPath,
            ["ocrRecModelPath"] = ocrModels?.RecModelPath,
            ["ocrClsModelPath"] = ocrModels?.ClsModelPath,
            ["ocrDictionaryPath"] = ocrModels?.DictionaryPath,
            ["inferenceCacheIdleMinutes"] = settings.InferenceCacheIdleMinutes,
            ["inferenceCachedSessionCount"] = OnnxInferenceRuntime.CachedSessionCount,
            ["ocrCacheEnabled"] = settings.OcrCacheEnabled,
            ["ocrCacheMaxFiles"] = settings.OcrCacheMaxFiles,
            ["ocrCacheDirectory"] = cacheDirectory is null ? null : OcrService.GetOcrCacheDirectory(settings),
        };
        if (cacheError is not null)
        {
            info["elementCacheError"] = cacheError;
        }

        return info;
    }

    private static int ParseIntText(string raw, string name)
    {
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            throw new CliUsageException($"参数 {name} 必须是整数。");
        }

        return value;
    }

}

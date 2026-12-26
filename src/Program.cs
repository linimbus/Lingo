using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;

namespace LingoCli;

internal static class Program
{
    private sealed class CliUsageException : Exception
    {
        public CliUsageException(string message) : base(message)
        {
        }
    }

    private sealed class ParsedArgs
    {
        private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
        {
            "--help", "-h", "--version", "-V", "--compact", "--ocr", "--elements", "--no-fusion", "--no-cache", "--fullscreen",
            "--dry-run", "--stdin",
        };

        public Dictionary<string, string?> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Positionals { get; } = new();

        public static ParsedArgs Parse(IEnumerable<string> args)
        {
            var parsed = new ParsedArgs();
            var items = args.ToList();
            bool endOfOptions = false;
            for (int i = 0; i < items.Count; i++)
            {
                string arg = items[i];
                if (!endOfOptions && arg == "--")
                {
                    endOfOptions = true;
                    continue;
                }

                if (endOfOptions || !arg.StartsWith("-", StringComparison.Ordinal) || arg == "-")
                {
                    parsed.Positionals.Add(arg);
                    continue;
                }

                string name = arg;
                string? inlineValue = null;
                int equals = arg.IndexOf('=');
                if (equals > 0)
                {
                    name = arg[..equals];
                    inlineValue = arg[(equals + 1)..];
                }

                if (Flags.Contains(name))
                {
                    parsed.Options[name] = inlineValue ?? "true";
                    continue;
                }

                string? value = inlineValue;
                if (value is null)
                {
                    if (i + 1 >= items.Count)
                    {
                        throw new CliUsageException($"参数 {name} 缺少值。");
                    }

                    value = items[++i];
                }

                parsed.Options[name] = value;
            }

            return parsed;
        }

        public bool Has(string name)
        {
            return Options.ContainsKey(name);
        }

        public string? Get(string name)
        {
            return Options.TryGetValue(name, out string? value) ? value : null;
        }

        public string? GetAny(params string[] names)
        {
            foreach (string name in names)
            {
                if (Options.TryGetValue(name, out string? value))
                {
                    return value;
                }
            }

            return null;
        }

        public bool Flag(string name)
        {
            if (!Options.TryGetValue(name, out string? value) || value is null)
            {
                return false;
            }

            return !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(value, "0", StringComparison.OrdinalIgnoreCase);
        }

        public void EnsureOnly(params string[] allowed)
        {
            var set = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
            foreach (string key in Options.Keys)
            {
                if (!set.Contains(key))
                {
                    throw new CliUsageException($"未知参数：{key}");
                }
            }
        }
    }

    private readonly record struct ImageRegion(int X, int Y, int Width, int Height);

    private sealed record LoadedImage(
        int Width,
        int Height,
        int FullWidth,
        int FullHeight,
        int OffsetX,
        int OffsetY,
        byte[] Bgra,
        ScreenshotInfo? Screenshot);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var list = args.ToList();
            string? dataDir = ExtractDataDir(list);
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                AppPaths.Configure(dataDir);
            }

            if (list.Count == 0 || IsHelp(list[0]))
            {
                PrintHelp();
                return 0;
            }

            if (IsVersion(list[0]))
            {
                Console.WriteLine($"lingo-cli {CliVersion()}");
                return 0;
            }

            string command = list[0].Trim().ToLowerInvariant();
            ParsedArgs parsed = ParsedArgs.Parse(list.Skip(1));
            if (parsed.Flag("--help") || parsed.Flag("-h"))
            {
                PrintHelp();
                return 0;
            }

            switch (command)
            {
                case "analyze":
                    return await RunRecognitionAsync(parsed, "analyze").ConfigureAwait(false);
                case "screenshot":
                    return await RunRecognitionAsync(parsed, "screenshot").ConfigureAwait(false);
                case "info":
                    return RunInfo(parsed);
                case "gui":
                    return await RunGuiAsync(parsed).ConfigureAwait(false);
                default:
                    throw new CliUsageException($"未知命令：{list[0]}");
            }
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            Console.Error.WriteLine("运行 'lingo-cli --help' 查看用法。");
            return 2;
        }
        catch (Exception ex) when (ex is OcrException or ElementDetectionException or LingoException)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or
                                       DirectoryNotFoundException or ArgumentException or ExternalException)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
    }

    private static string? ExtractDataDir(List<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--data-dir", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                {
                    throw new CliUsageException("参数 --data-dir 缺少值。");
                }

                string value = args[i + 1];
                args.RemoveRange(i, 2);
                return value;
            }

            if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
            {
                string value = arg["--data-dir=".Length..];
                args.RemoveAt(i);
                return value;
            }
        }

        return null;
    }

    private static bool IsHelp(string value)
    {
        return value is "--help" or "-h" or "help" or "/?";
    }

    private static bool IsVersion(string value)
    {
        return value is "--version" or "-V" or "version";
    }

    private static string CliVersion()
    {
        try
        {
            Assembly assembly = typeof(Program).Assembly;
            string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                int plus = informational.IndexOf('+');
                return (plus > 0 ? informational[..plus] : informational).Trim();
            }

            Version? version = assembly.GetName().Version;
            if (version is not null)
            {
                return version.Revision > 0
                    ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                    : $"{version.Major}.{version.Minor}.{version.Build}";
            }
        }
        catch
        {
            // fall through
        }

        return "0.0.0";
    }

    private static async Task<int> RunRecognitionAsync(ParsedArgs args, string command)
    {
        bool isScreenshotCommand = command == "screenshot";
        var allowed = new List<string>
        {
            "--language", "-l", "--region", "--model", "--backend",
            "--confidence", "--iou", "--max-detections", "--input-size",
            "--cache-dir", "--no-cache", "--output", "-o", "--compact",
            "--ocr", "--elements", "--no-fusion",
        };
        if (isScreenshotCommand)
        {
            allowed.Add("--screen");
            allowed.Add("--fullscreen");
            allowed.Add("--save-image");
            allowed.Add("--window-process");
            allowed.Add("--window-title");
            allowed.Add("--window-class");
            allowed.Add("--window-hwnd");
        }

        args.EnsureOnly(allowed.ToArray());
        string? imagePath;
        if (isScreenshotCommand)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"screenshot 命令不接受位置参数：{args.Positionals[0]}");
            }

            imagePath = null;
        }
        else
        {
            imagePath = ResolveImagePath(args);
        }

        string screenSelection = isScreenshotCommand ? ParseScreenOption(args) : "primary";
        (bool wantOcr, bool wantElements, bool skipOcrFusion) = ResolveSelection(args);

        AppSettings settings = LoadSettings();
        ApplyModelOverride(args, settings);
        ApplyCacheOverride(args, settings);
        ImageRegion? region = ResolveCaptureRegion(args, isScreenshotCommand);
        LoadedImage image;
        if (isScreenshotCommand)
        {
            if (HasScreenshotWindowSelector(args, out string? wProcess, out string? wTitle, out string? wClass, out long? wHwnd))
            {
                WindowMatchInfo? window = InputAutomationService.FindWindow(wProcess, wTitle, wClass, wHwnd);
                if (window is null)
                {
                    throw new LingoException("未找到用于截图的匹配窗口。");
                }

                image = CaptureWindowScreenshot(window, region);
            }
            else
            {
                image = CaptureScreenshot(screenSelection, region);
            }

            string? saveImage = args.Get("--save-image");
            if (!string.IsNullOrWhiteSpace(saveImage))
            {
                SaveImagePng(image, saveImage);
            }
        }
        else
        {
            image = LoadImage(imagePath!, region);
        }

        FrameSnapshot frame = BuildFrame(image);
        string? language = ResolveLanguage(args.GetAny("--language", "-l"), settings);
        ElementDetectionOptions options = BuildElementOptions(args, settings);

        object result = await ExecuteRecognitionAsync(
            frame, settings, language, options, wantOcr, wantElements, skipOcrFusion).ConfigureAwait(false);
        WriteJson(result, args, imagePath);
        return 0;
    }

    private static (bool WantOcr, bool WantElements, bool SkipOcrFusion) ResolveSelection(ParsedArgs args)
    {
        bool ocrFlag = args.Flag("--ocr");
        bool elementsFlag = args.Flag("--elements");
        bool noFusion = args.Flag("--no-fusion");
        if (noFusion)
        {
            if (ocrFlag)
            {
                throw new CliUsageException("参数 --no-fusion 不能与 --ocr 同时使用。");
            }

            if (!elementsFlag)
            {
                throw new CliUsageException("参数 --no-fusion 需要与 --elements 一起使用。");
            }

            return (false, true, true);
        }

        if (!ocrFlag && !elementsFlag)
        {
            return (true, true, false);
        }

        return (ocrFlag, elementsFlag, false);
    }

    private static async Task<object> ExecuteRecognitionAsync(
        FrameSnapshot frame, AppSettings settings, string? language,
        ElementDetectionOptions options, bool wantOcr, bool wantElements, bool skipOcrFusion)
    {
        if (wantOcr && wantElements)
        {
            using var service = new ElementDetectionService();
            (ElementDetectionData elements, OcrResultData ocr) = await service.DetectWithOcrAsync(
                "cli", frame, settings,
                token => OcrService.RecognizeAsync("cli", frame, language, settings, token),
                options, CancellationToken.None).ConfigureAwait(false);
            return ocr with { Elements = elements };
        }

        if (wantElements)
        {
            using var service = new ElementDetectionService();
            if (skipOcrFusion)
            {
                return await service.DetectAsync(
                    "cli", frame, settings, null, options, CancellationToken.None).ConfigureAwait(false);
            }

            (ElementDetectionData elements, _) = await service.DetectWithOcrAsync(
                "cli", frame, settings,
                token => OcrService.RecognizeAsync("cli", frame, language, settings, token),
                options, CancellationToken.None).ConfigureAwait(false);
            return elements;
        }

        return await OcrService.RecognizeAsync("cli", frame, language, settings, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private sealed record DelayRange(int MinMs, int MaxMs)
    {
        public int Next()
        {
            return MinMs >= MaxMs ? MinMs : Random.Shared.Next(MinMs, MaxMs + 1);
        }
    }

    private readonly struct StepArgs
    {
        private readonly JsonElement _element;
        private readonly string _context;

        public StepArgs(JsonElement element, string context)
        {
            _element = element;
            _context = context;
        }

        public JsonElement Raw => _element;
        public string Context => _context;

        public bool TryGetValue(out JsonElement value, params string[] names)
        {
            if (_element.ValueKind == JsonValueKind.Object)
            {
                foreach (string name in names)
                {
                    if (_element.TryGetProperty(name, out value))
                    {
                        return true;
                    }

                    foreach (JsonProperty property in _element.EnumerateObject())
                    {
                        if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            value = property.Value;
                            return true;
                        }
                    }
                }
            }

            value = default;
            return false;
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

    private static async Task<int> RunGuiAsync(ParsedArgs args)
    {
        args.EnsureOnly("--file", "-f", "--json", "--stdin", "--dry-run", "--compact", "-o", "--output");
        string? jsonArgument = args.Get("--json");
        string? fileOption = args.GetAny("--file", "-f");
        bool stdin = args.Flag("--stdin");
        if (args.Positionals.Count > 0)
        {
            if (args.Positionals.Count == 1 && jsonArgument is null && fileOption is null && !stdin)
            {
                fileOption = args.Positionals[0];
            }
            else
            {
                throw new CliUsageException($"gui 只接受一个 JSON 输入源（--json、--file 或 --stdin）：{args.Positionals[0]}");
            }
        }

        int sourceCount = (jsonArgument is null ? 0 : 1) + (fileOption is null ? 0 : 1) + (stdin ? 1 : 0);
        if (sourceCount != 1)
        {
            throw new CliUsageException("gui 需要且只能指定一种 JSON 输入方式：--json <JSON>、--file/-f <文件> 或 --stdin。");
        }

        string jsonText;
        if (stdin)
        {
            jsonText = Console.In.ReadToEnd();
        }
        else if (fileOption is not null)
        {
            string fullPath = Path.GetFullPath(fileOption.Trim().Trim('"'));
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"JSON 文件不存在：{fullPath}", fullPath);
            }

            jsonText = File.ReadAllText(fullPath, Encoding.UTF8);
        }
        else
        {
            jsonText = jsonArgument ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new CliUsageException("GUI JSON 内容不能为空。");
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
            throw new CliUsageException($"GUI JSON 解析失败：{ex.Message}");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new CliUsageException("GUI JSON 顶层必须是对象。");
            }

            var rootArgs = new StepArgs(root, "GUI JSON");
            if (!rootArgs.TryGetValue(out JsonElement stepsElement, "steps"))
            {
                throw new CliUsageException("GUI JSON 缺少 steps 动作数组。");
            }

            if (stepsElement.ValueKind != JsonValueKind.Array)
            {
                throw new CliUsageException("GUI JSON 的 steps 必须是数组。");
            }

            int totalSteps = stepsElement.GetArrayLength();
            if (totalSteps == 0)
            {
                throw new CliUsageException("GUI JSON 的 steps 不能为空数组。");
            }

            if (totalSteps > 1000)
            {
                throw new CliUsageException("GUI JSON 的动作链最多支持 1000 步。");
            }

            bool stopOnError = rootArgs.GetBool("stopOnError", true);
            DelayRange? defaultDelayBetween = rootArgs.GetDelay("delayBetweenMs", "defaultDelayMs");
            bool globalDryRun = args.Flag("--dry-run");
            var stepResults = new JsonArray();
            bool allOk = true;
            int completed = 0;
            int index = 0;
            long chainStarted = Environment.TickCount64;

            foreach (JsonElement stepElement in stepsElement.EnumerateArray())
            {
                index++;
                string context = $"steps[{index - 1}]";
                if (stepElement.ValueKind != JsonValueKind.Object)
                {
                    throw new CliUsageException($"{context} 必须是对象。");
                }

                var step = new StepArgs(stepElement, context);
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
                    if (!stepDryRun && delayBefore > 0)
                    {
                        Thread.Sleep(delayBefore);
                    }

                    detail = await ExecuteGuiStepAsync(action, step, stepDryRun).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is CliUsageException or LingoException or OcrException or ElementDetectionException)
                {
                    ok = false;
                    error = ex.Message;
                }

                if (ok && !stepDryRun && delayAfter > 0)
                {
                    Thread.Sleep(delayAfter);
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
                }
                else
                {
                    completed++;
                }

                stepResults.Add(resultNode);
                if (!ok && stopOnError)
                {
                    break;
                }
            }

            var final = new JsonObject
            {
                ["ok"] = allOk,
                ["action"] = "chain",
                ["dryRun"] = globalDryRun,
                ["stepCount"] = totalSteps,
                ["completed"] = completed,
                ["failed"] = stepResults.Count - completed,
                ["stoppedEarly"] = stepResults.Count < totalSteps,
                ["elapsedMs"] = Environment.TickCount64 - chainStarted,
                ["steps"] = stepResults,
            };
            WriteNode(final, args, null);
            return allOk ? 0 : 1;
        }
    }

    private static async Task<JsonObject> ExecuteGuiStepAsync(string action, StepArgs step, bool dryRun)
    {
        switch (action)
        {
            case "windows":
                return GuiStepWindows(step);
            case "focus":
                return GuiStepFocus(step, dryRun);
            case "launch":
                return GuiStepLaunch(step);
            case "close":
            case "minimize":
            case "maximize":
            case "restore":
                return GuiStepWindowOp(step, action, dryRun);
            case "window-move":
                return GuiStepWindowMove(step, dryRun);
            case "window-resize":
                return GuiStepWindowResize(step, dryRun);
            case "cursor":
                return GuiStepCursor(step, dryRun);
            case "move":
                return GuiStepMove(step, dryRun);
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
                return GuiStepClipboard(step, dryRun);
            case "paste":
                return GuiStepPaste(step, dryRun);
            case "wait":
                return GuiStepWait(step, dryRun);
            case "wait-for":
                return await GuiStepWaitForAsync(step, dryRun).ConfigureAwait(false);
            default:
                throw new CliUsageException($"{step.Context}: 未知动作 '{action}'。");
        }
    }

    private static (string? Process, string? Title, string? Class, long? Hwnd) GetWindowSelector(StepArgs step)
    {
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

    private static WindowMatchInfo WaitForWindowInfo(StepArgs step, int defaultTimeoutMs)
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

            Thread.Sleep((int)Math.Min(poll, Math.Max(1, timeout - elapsed)));
        }

        throw new LingoException("未找到匹配的窗口。");
    }

    private static JsonObject GuiStepWindows(StepArgs step)
    {
        IReadOnlyList<WindowMatchInfo> rows = InputAutomationService.ListWindows(
            step.GetString("process"),
            step.GetString("title"),
            step.GetString("class", "className"),
            step.GetBool("all") || step.GetBool("includeAll"));
        return new JsonObject
        {
            ["count"] = rows.Count,
            ["windows"] = new JsonArray(rows.Select(row => (JsonNode?)WindowToNode(row)).ToArray()),
        };
    }

    private static JsonObject GuiStepFocus(StepArgs step, bool dryRun)
    {
        WindowMatchInfo found = WaitForWindowInfo(step, 0);
        WindowMatchInfo info = dryRun ? found : InputAutomationService.FocusWindow(null, null, null, found.Hwnd);
        if (!dryRun && !info.Foreground)
        {
            throw new LingoException("已找到窗口，但未能成功切换为前台窗口。");
        }

        return new JsonObject { ["window"] = WindowToNode(info) };
    }

    private static JsonObject GuiStepLaunch(StepArgs step)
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

        int? pid = InputAutomationService.Launch(target, extraArgs, step.GetString("cwd"));
        WindowMatchInfo? window = null;
        string? waitProcess = step.GetString("waitProcess");
        string? waitTitle = step.GetString("waitTitle");
        if (!string.IsNullOrWhiteSpace(waitProcess) || !string.IsNullOrWhiteSpace(waitTitle))
        {
            var waitArgs = new StepArgs(step.Raw, step.Context);
            _ = waitArgs;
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

                Thread.Sleep((int)Math.Min(poll, Math.Max(1, timeout - elapsed)));
            }
        }

        return new JsonObject
        {
            ["target"] = target,
            ["pid"] = pid,
            ["window"] = window is null ? null : WindowToNode(window),
        };
    }

    private static JsonObject GuiStepWindowOp(StepArgs step, string operation, bool dryRun)
    {
        WindowMatchInfo info = WaitForWindowInfo(step, 0);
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

    private static JsonObject GuiStepWindowMove(StepArgs step, bool dryRun)
    {
        WindowMatchInfo info = WaitForWindowInfo(step, 0);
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

    private static JsonObject GuiStepWindowResize(StepArgs step, bool dryRun)
    {
        WindowMatchInfo info = WaitForWindowInfo(step, 0);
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
        if (!dryRun)
        {
            InputAutomationService.TypeText(text, interval);
        }

        return new JsonObject { ["textLength"] = text.Length, ["intervalMs"] = interval };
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

    private static JsonObject GuiStepWait(StepArgs step, bool dryRun)
    {
        int ms = step.RequireInt("ms", 0, 120000);
        if (!dryRun)
        {
            Thread.Sleep(ms);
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

    private static async Task<JsonObject> GuiStepWaitForAsync(StepArgs step, bool dryRun)
    {
        bool hasWindow = HasWindowSelector(step, out string? process, out string? title, out string? cls, out long? hwnd);
        string? textNeedle = step.GetString("text");
        string? elementNeedle = step.GetString("elementLabel", "element-label");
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
        AppSettings settings = LoadSettings();
        string? model = step.GetString("model");
        if (!string.IsNullOrWhiteSpace(model))
        {
            settings.ElementModelPath = Path.GetFullPath(model.Trim().Trim('"'));
        }

        settings.ElementCacheEnabled = false;
        settings.OcrCacheEnabled = false;
        string? language = step.GetString("language", "languageTag");
        if (string.IsNullOrWhiteSpace(language))
        {
            language = ResolveLanguage(null, settings);
        }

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

        long started = Environment.TickCount64;
        WindowMatchInfo? lastWindow = null;
        while (true)
        {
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
                    using var service = new ElementDetectionService();
                    (ElementDetectionData elements, OcrResultData ocr) = await service.DetectWithOcrAsync(
                        "cli", frame, settings,
                        token => OcrService.RecognizeAsync("cli", frame, language, settings, token),
                        elementOptions, CancellationToken.None).ConfigureAwait(false);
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
                        "cli", frame, language, settings, CancellationToken.None).ConfigureAwait(false);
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

            Thread.Sleep((int)Math.Min(poll, Math.Max(1, timeout - elapsed)));
        }

        throw new LingoException($"等待条件超时（{timeout}ms）。");
    }

    private static int ParseIntText(string raw, string name)
    {
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            throw new CliUsageException($"参数 {name} 必须是整数。");
        }

        return value;
    }

    private static int RunInfo(ParsedArgs args)
    {
        args.EnsureOnly("--model", "--cache-dir", "--no-cache", "--compact");
        if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"info 命令不接受位置参数：{args.Positionals[0]}");
        }

        AppSettings settings = LoadSettings();
        ApplyModelOverride(args, settings);
        ApplyCacheOverride(args, settings);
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
        var info = new JsonObject
        {
            ["version"] = CliVersion(),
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
            ["ocrCacheEnabled"] = settings.OcrCacheEnabled,
            ["ocrCacheMaxFiles"] = settings.OcrCacheMaxFiles,
            ["ocrCacheDirectory"] = cacheDirectory is null ? null : OcrService.GetOcrCacheDirectory(settings),
        };
        if (cacheError is not null)
        {
            info["elementCacheError"] = cacheError;
        }

        WriteNode(info, args, null);
        return 0;
    }

    private static string ResolveImagePath(ParsedArgs args)
    {
        if (args.Positionals.Count == 0)
        {
            throw new CliUsageException("缺少图片文件路径；直接截屏请使用 screenshot 命令。");
        }

        if (args.Positionals.Count > 1)
        {
            throw new CliUsageException($"只能提供一个图片路径：{args.Positionals[1]}");
        }

        return args.Positionals[0];
    }

    private static string ParseScreenOption(ParsedArgs args)
    {
        string? raw = args.Get("--screen");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "primary";
        }

        string value = raw.Trim().ToLowerInvariant();
        if (value is "primary" or "all")
        {
            return value;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            int screenCount = ScreenCaptureService.GetScreens().Count;
            if (screenCount == 0)
            {
                throw new CliUsageException("未检测到可用显示器，无法截屏。");
            }

            if (index < 0 || index >= screenCount)
            {
                throw new CliUsageException(
                    $"参数 --screen 的显示器索引 {index} 超出范围（0-{screenCount - 1}）。");
            }

            return index.ToString(CultureInfo.InvariantCulture);
        }

        throw new CliUsageException("参数 --screen 只能是 primary、all 或显示器索引（如 0、1）。");
    }

    private static ImageRegion? ResolveCaptureRegion(ParsedArgs args, bool screenshot)
    {
        string? raw = args.Get("--region");
        bool fullscreen = args.Flag("--fullscreen");
        if (!screenshot)
        {
            if (fullscreen)
            {
                throw new CliUsageException("参数 --fullscreen 只能与 screenshot 命令一起使用。");
            }

            return ParseRegionOption(raw);
        }

        if (fullscreen && raw is not null)
        {
            throw new CliUsageException("参数 --fullscreen 不能与 --region 同时使用。");
        }

        return ParseRegionOption(raw);
    }

    private static string? ResolveLanguage(string? optionValue, AppSettings settings)
    {
        string value = optionValue ?? settings.OcrDefaultLanguage ?? string.Empty;
        value = value.Trim();
        if (value.Length == 0 || string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value;
    }

    private static void ApplyModelOverride(ParsedArgs args, AppSettings settings)
    {
        string? model = args.Get("--model");
        if (!string.IsNullOrWhiteSpace(model))
        {
            settings.ElementModelPath = Path.GetFullPath(model.Trim().Trim('"'));
        }
    }

    private static void ApplyCacheOverride(ParsedArgs args, AppSettings settings)
    {
        string? directory = args.Get("--cache-dir");
        if (!string.IsNullOrWhiteSpace(directory))
        {
            settings.ElementCacheDirectory = directory.Trim().Trim('"');
        }

        if (args.Flag("--no-cache"))
        {
            settings.ElementCacheEnabled = false;
            settings.OcrCacheEnabled = false;
        }
    }

    private static ElementDetectionOptions BuildElementOptions(ParsedArgs args, AppSettings settings)
    {
        string? backend = args.Get("--backend");
        if (!string.IsNullOrWhiteSpace(backend))
        {
            backend = backend.Trim().ToLowerInvariant();
            if (backend is not ("auto" or "cpu" or "directml"))
            {
                throw new CliUsageException("参数 --backend 只能是 auto、cpu 或 directml。");
            }
        }

        double? confidence = ParseOptionalDouble(args, "--confidence", 0.01, 0.99);
        double? iou = ParseOptionalDouble(args, "--iou", 0.05, 0.95);
        int? maxDetections = ParseOptionalInt(args, "--max-detections", 1, 300);
        int? inputSize = ParseOptionalInt(args, "--input-size", 320, 1280);
        if (inputSize.HasValue && inputSize.Value % 32 != 0)
        {
            throw new CliUsageException("参数 --input-size 必须是 32 的倍数（例如 640、960、1280）。");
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

    private static double? ParseOptionalDouble(ParsedArgs args, string name, double min, double max)
    {
        string? raw = args.Get(name);
        if (raw is null)
        {
            return null;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            double.IsNaN(value) || double.IsInfinity(value) || value < min || value > max)
        {
            throw new CliUsageException($"参数 {name} 必须是 {min.ToString(CultureInfo.InvariantCulture)}-{max.ToString(CultureInfo.InvariantCulture)} 之间的数值。");
        }

        return value;
    }

    private static int? ParseOptionalInt(ParsedArgs args, string name, int min, int max)
    {
        string? raw = args.Get(name);
        if (raw is null)
        {
            return null;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
            value < min || value > max)
        {
            throw new CliUsageException($"参数 {name} 必须是 {min}-{max} 之间的整数。");
        }

        return value;
    }

    private static ImageRegion? ParseRegionOption(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) ||
            x < 0 || y < 0 || width <= 0 || height <= 0)
        {
            throw new CliUsageException("参数 --region 需要 4 个非负整数（x,y,width,height），且 width/height 必须大于 0。");
        }

        return new ImageRegion(x, y, width, height);
    }

    private static AppSettings LoadSettings()
    {
        AppSettings settings = new();
        try
        {
            string settingsPath = AppPaths.SettingsFile;
            if (File.Exists(settingsPath))
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(settingsPath, Encoding.UTF8), JsonDefaults.Options);
                if (loaded is not null)
                {
                    settings = loaded;
                }
            }
        }
        catch
        {
            // Invalid or unreadable settings: use defaults, same as the console app.
        }

        settings.ElementDetectionBackend = (settings.ElementDetectionBackend ?? "auto").Trim().ToLowerInvariant() switch
        {
            "cpu" => "cpu",
            "directml" => "directml",
            _ => "auto",
        };
        settings.ElementConfidenceThreshold = Math.Clamp(settings.ElementConfidenceThreshold, 0.01, 0.99);
        settings.ElementNmsIouThreshold = Math.Clamp(settings.ElementNmsIouThreshold, 0.05, 0.95);
        settings.ElementMaxDetections = Math.Clamp(settings.ElementMaxDetections, 1, 300);
        settings.ElementInputSize = ElementDetectionService.NormalizeInputSize(settings.ElementInputSize);
        settings.ElementCacheDirectory = (settings.ElementCacheDirectory ?? string.Empty).Trim();
        settings.ElementCacheMaxFiles = ElementDetectionService.NormalizeElementCacheMaxFiles(settings.ElementCacheMaxFiles);
        settings.OcrCacheMaxFiles = OcrService.NormalizeOcrCacheMaxFiles(settings.OcrCacheMaxFiles);
        settings.OcrDefaultLanguage = (settings.OcrDefaultLanguage ?? string.Empty).Trim();
        if (string.Equals(settings.OcrDefaultLanguage, "auto", StringComparison.OrdinalIgnoreCase))
        {
            settings.OcrDefaultLanguage = string.Empty;
        }

        return settings;
    }

    private static LoadedImage LoadImage(string path, ImageRegion? region)
    {
        string fullPath = Path.GetFullPath(path.Trim().Trim('"'));
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"图片文件不存在：{fullPath}", fullPath);
        }

        using var source = new Bitmap(fullPath);
        int fullWidth = source.Width;
        int fullHeight = source.Height;
        if (fullWidth <= 0 || fullHeight <= 0)
        {
            throw new CliUsageException("图片尺寸无效。");
        }

        double pixels = (double)fullWidth * fullHeight;
        if (pixels > 200_000_000)
        {
            throw new CliUsageException($"图片尺寸过大（{fullWidth}×{fullHeight}），最大支持 2 亿像素。");
        }

        int offsetX = 0;
        int offsetY = 0;
        int width = fullWidth;
        int height = fullHeight;
        if (region is ImageRegion r)
        {
            if ((long)r.X + r.Width > fullWidth || (long)r.Y + r.Height > fullHeight)
            {
                throw new CliUsageException(
                    $"区域 ({r.X},{r.Y},{r.Width},{r.Height}) 超出图片范围（{fullWidth}×{fullHeight}）。");
            }

            offsetX = r.X;
            offsetY = r.Y;
            width = r.Width;
            height = r.Height;
        }

        using var normalized = new Bitmap(fullWidth, fullHeight, PixelFormat.Format32bppRgb);
        using (Graphics graphics = Graphics.FromImage(normalized))
        {
            graphics.Clear(Color.White);
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.DrawImage(
                source, new Rectangle(0, 0, fullWidth, fullHeight), 0, 0, fullWidth, fullHeight, GraphicsUnit.Pixel);
        }

        byte[] bgra = new byte[width * height * 4];
        BitmapData data = normalized.LockBits(
            new Rectangle(0, 0, fullWidth, fullHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int sourceRowBytes = fullWidth * 4;
            int targetRowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                int sourceY = offsetY + y;
                IntPtr row = data.Stride >= 0
                    ? IntPtr.Add(data.Scan0, sourceY * data.Stride)
                    : IntPtr.Add(data.Scan0, (fullHeight - 1 - sourceY) * -data.Stride);
                Marshal.Copy(
                    IntPtr.Add(row, offsetX * 4),
                    bgra,
                    y * targetRowBytes,
                    targetRowBytes);
            }
        }
        finally
        {
            normalized.UnlockBits(data);
        }

        for (int i = 3; i < bgra.Length; i += 4)
        {
            bgra[i] = 255;
        }

        return new LoadedImage(width, height, fullWidth, fullHeight, offsetX, offsetY, bgra, null);
    }

    private static bool HasScreenshotWindowSelector(
        ParsedArgs args, out string? process, out string? title, out string? className, out long? hwnd)
    {
        process = args.Get("--window-process");
        title = args.Get("--window-title");
        className = args.Get("--window-class");
        string? hwndRaw = args.Get("--window-hwnd");
        hwnd = ParseOptionalHwnd(hwndRaw);
        return !string.IsNullOrWhiteSpace(process) || !string.IsNullOrWhiteSpace(title) ||
            !string.IsNullOrWhiteSpace(className) || !string.IsNullOrWhiteSpace(hwndRaw);
    }

    private static LoadedImage CaptureScreenshot(string screenSelection, ImageRegion? region)
    {
        return CropCapturedScreen(ScreenCaptureService.Capture(screenSelection), region);
    }

    private static LoadedImage CaptureWindowScreenshot(WindowMatchInfo window, ImageRegion? region)
    {
        string device = string.IsNullOrWhiteSpace(window.Title) ? window.ProcessName : window.Title;
        CapturedScreen captured = ScreenCaptureService.CaptureBounds(
            window.X, window.Y, window.Width, window.Height, "window", -1, device);
        return CropCapturedScreen(captured, region);
    }

    private static LoadedImage CropCapturedScreen(CapturedScreen captured, ImageRegion? region)
    {
        int fullWidth = captured.Width;
        int fullHeight = captured.Height;
        int offsetX = 0;
        int offsetY = 0;
        int width = fullWidth;
        int height = fullHeight;
        if (region is ImageRegion r)
        {
            if ((long)r.X + r.Width > fullWidth || (long)r.Y + r.Height > fullHeight)
            {
                throw new CliUsageException(
                    $"区域 ({r.X},{r.Y},{r.Width},{r.Height}) 超出截图范围（{fullWidth}×{fullHeight}）。");
            }

            offsetX = r.X;
            offsetY = r.Y;
            width = r.Width;
            height = r.Height;
        }

        byte[] bgra;
        if (offsetX == 0 && offsetY == 0 && width == fullWidth && height == fullHeight)
        {
            bgra = captured.Bgra;
        }
        else
        {
            int sourceRowBytes = fullWidth * 4;
            int targetRowBytes = width * 4;
            bgra = new byte[targetRowBytes * height];
            for (int y = 0; y < height; y++)
            {
                int sourceOffset = ((offsetY + y) * fullWidth + offsetX) * 4;
                Buffer.BlockCopy(captured.Bgra, sourceOffset, bgra, y * targetRowBytes, targetRowBytes);
            }
        }

        return new LoadedImage(width, height, fullWidth, fullHeight, offsetX, offsetY, bgra, captured.Screenshot);
    }

    private static void SaveImagePng(LoadedImage image, string path)
    {
        string fullPath = Path.GetFullPath(path.Trim().Trim('"'));
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppRgb);
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = image.Width * 4;
            for (int y = 0; y < image.Height; y++)
            {
                Marshal.Copy(image.Bgra, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        bitmap.Save(fullPath, ImageFormat.Png);
    }

    private static FrameSnapshot BuildFrame(LoadedImage image)
    {
        return new FrameSnapshot
        {
            Png = Array.Empty<byte>(),
            Bgra = image.Bgra,
            Width = image.Width,
            Height = image.Height,
            FullWidth = image.FullWidth,
            FullHeight = image.FullHeight,
            X = image.OffsetX,
            Y = image.OffsetY,
            FrameSequence = 1,
            Fresh = true,
            CapturedAt = DateTime.Now,
            Screenshot = image.Screenshot,
        };
    }

    private static void WriteJson(object value, ParsedArgs args, string? imagePath)
    {
        bool compact = args.Flag("--compact");
        string json = JsonSerializer.Serialize(value, value.GetType(), compact ? JsonDefaults.Compact : JsonDefaults.Options);
        WriteOutput(json, args.GetAny("--output", "-o"));
    }

    private static void WriteNode(JsonNode node, ParsedArgs args, string? _)
    {
        bool compact = args.Flag("--compact");
        string json = node.ToJsonString(compact ? JsonDefaults.Compact : JsonDefaults.Options);
        WriteOutput(json, args.GetAny("--output", "-o"));
    }

    private static void WriteOutput(string json, string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.WriteLine(json);
            return;
        }

        string fullPath = Path.GetFullPath(outputPath.Trim().Trim('"'));
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, json + Environment.NewLine, new UTF8Encoding(false));
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            lingo-cli — 本地图片与实时截屏 OCR / UI 元素识别命令行工具

            用法:
              lingo-cli [--data-dir <目录>] <命令> [选项]

            命令:
              analyze <图片>   OCR + 元素识别（默认输出全部内容，用 --ocr / --elements 选择）
              screenshot       直接截屏识别（默认输出全部内容，用 --ocr / --elements 选择）
              gui             JSON 动作链 GUI 控制：窗口/鼠标/键盘/剪贴板/等待条件
              info             查看 OCR 语言、模型、DirectML、显示器与缓存状态

            输出选择:
              --ocr                 只输出 OCR 结果（analyze / screenshot；省略时与 --elements 一起默认全选）
              --elements            只输出元素结果（analyze / screenshot）
              --no-fusion           元素结果不融合 OCR 标签（需与 --elements 单独使用，更快）

            识别选项:
              -l, --language <标签>  OCR 语言，如 zh-Hans-CN、en-US；省略使用设置或系统语言
              --region x,y,w,h       只处理指定区域（图片或截屏；返回坐标仍为原图/截屏绝对坐标）
              --model <路径>         指定 icon_detect_v3.onnx 路径
              --backend <模式>       auto | cpu | directml（默认遵循 settings.json）
              --confidence <值>      元素置信度阈值 0.01-0.99
              --iou <值>             NMS IoU 阈值 0.05-0.95
              --max-detections <n>   最大元素数量 1-300
              --input-size <px>      元素检测输入尺寸 320-1280（32 的倍数，推荐 960）

            截屏选项（screenshot）:
              --screen <目标>        primary | all | <索引>（默认 primary；索引见 info 的 screens[]）
              --fullscreen           截取所选屏幕目标的全屏（与 --region 互斥）
              --save-image <文件>    将本次捕获的截图保存为 PNG
              --window-process <名> / --window-title <标题> / --window-class <类> / --window-hwnd <句柄>
                                     捕获指定窗口区域（返回坐标相对该窗口截图）
              说明: 都不指定时默认主显示器全屏；--screen all 表示全部显示器虚拟桌面。

            GUI 动作链（全部控制参数改为 JSON 输入一次执行）:
              lingo-cli gui --file <actions.json> [--dry-run] [--compact] [-o <结果.json>]
              lingo-cli gui --json '<JSON>' [--dry-run] ...
              lingo-cli gui --stdin [--dry-run] ...               # 从标准输入读取 JSON
              输入选项（三选一）: --file/-f <文件> | --json <JSON 字符串> | --stdin
                也可以使用单个位置参数作为 JSON 文件路径。
              顶层 JSON:
                { "stopOnError": true, "delayBetweenMs": {"min":100,"max":300}, "steps": [ {...} ] }
              steps[] 每步: action（必填），可选 delayBeforeMs / delayAfterMs（数值或 {min,max} 随机范围）
              支持 action:
                windows / focus / launch / close / minimize / maximize / restore /
                window-move / window-resize / cursor / move / hover / click / dblclick /
                rightclick / mousedown / mouseup / drag / scroll / type / key / keydown /
                keyup / clipboard / paste / wait / wait-for
              常用字段:
                窗口: process/title/class/hwnd/timeout/poll/all
                点击: x/y/button/count/modifiers/holdMs；拖拽: from/to 或 x1/y1/x2/y2/durationMs；
                滚动: delta/horizontal/x/y；输入: text/textFile/base64/intervalMs；
                剪贴板: operation/clear/setText/setFile/setFiles；粘贴: text/textFile/base64/files；
                等待条件: text/elementLabel/gone/timeout/poll/screen/region/language/model/backend/inputSize
              --dry-run 只解析并返回各步骤计划，不执行实际点击/输入/等待；输出包含每一步结果与耗时。

            缓存与输出:
              --cache-dir <目录>     元素与 OCR 缓存共用根目录（覆盖 settings.json）
              --no-cache             本次运行同时禁用元素与 OCR 磁盘缓存
              -o, --output <文件>    将 JSON 结果写入文件（UTF-8），默认输出到标准输出
              --compact              输出紧凑 JSON（默认缩进格式）
              --data-dir <目录>      指定数据目录（settings.json、Models、日志与默认缓存）
              -h, --help             显示帮助
              -V, --version          显示版本

            示例:
              lingo-cli info
              lingo-cli analyze screenshot.png
              lingo-cli analyze screenshot.png --ocr
              lingo-cli analyze screenshot.png --elements --no-fusion
              lingo-cli analyze screenshot.png --ocr --elements -o result.json
              lingo-cli screenshot
              lingo-cli screenshot --ocr --language zh-Hans-CN
              lingo-cli screenshot --elements --no-fusion
              lingo-cli screenshot --fullscreen --screen primary
              lingo-cli screenshot --region 0,0,1280,720 --screen primary
              lingo-cli screenshot --screen all --fullscreen --backend cpu
              lingo-cli screenshot --window-process Weixin --ocr --save-image wechat.png
              lingo-cli gui --file actions.json
              lingo-cli gui --file actions.json --dry-run --compact
              lingo-cli gui --json '{"steps":[{"action":"cursor"}]}'
              Get-Content actions.json -Raw | lingo-cli gui --stdin

            缓存说明:
              元素结果按像素内容、模型和检测参数生成 SHA-256 指纹持久化；OCR 结果按区域
              像素、几何与语言持久化到同一缓存根目录的 ocr 子目录。重复输入命中缓存时
              直接返回（cacheHit=true）。可用 --cache-dir、settings.json 的
              elementCacheDirectory 或环境变量 LINGO_ELEMENT_CACHE_DIR 配置缓存目录。

            模型说明:
              本工具不内置 icon_detect_v3.onnx。请将模型放到 lingo-cli.exe 同级
              Models\icon_detect_v3.onnx，或使用 --model、settings.json 的 elementModelPath、
              环境变量 LINGO_ICON_MODEL 指定。仅 --ocr 模式不需要模型。
            """);
    }
}

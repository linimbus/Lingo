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
            "--help", "-h", "--version", "-V", "--compact", "--ocr", "--elements", "--no-ocr", "--no-cache", "--screenshot",
            "--screenshot-fullscreen", "--screenshot-full", "--fullscreen",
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
                case "ocr":
                    return await RunRecognitionAsync(parsed, "ocr").ConfigureAwait(false);
                case "elements":
                case "detect-elements":
                    return await RunRecognitionAsync(parsed, "elements").ConfigureAwait(false);
                case "screenshot":
                case "capture":
                    return await RunRecognitionAsync(parsed, "screenshot").ConfigureAwait(false);
                case "analyze":
                case "recognize":
                    return await RunRecognitionAsync(parsed, "analyze").ConfigureAwait(false);
                case "info":
                    return RunInfo(parsed);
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
            "--language", "-l", "--region", "-r", "--model", "-m", "--backend",
            "--confidence", "--iou", "--max-detections", "--input-size",
            "--cache-dir", "--no-cache", "--output", "-o", "--compact",
            "--screen", "--screenshot-fullscreen", "--screenshot-full", "--fullscreen",
            "--screenshot-region", "--capture-region",
        };
        if (!isScreenshotCommand)
        {
            allowed.Add("--screenshot");
        }

        allowed.Add("--ocr");
        allowed.Add("--elements");
        if (command != "ocr")
        {
            allowed.Add("--no-ocr");
        }

        args.EnsureOnly(allowed.ToArray());
        bool screenshot = isScreenshotCommand || args.Flag("--screenshot");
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
            imagePath = ResolveImagePath(args, screenshot);
        }

        string screenSelection = ParseScreenOption(args, screenshot);
        (bool wantOcr, bool wantElements, bool skipOcrFusion) = ResolveSelection(args, command);

        AppSettings settings = LoadSettings();
        ApplyModelOverride(args, settings);
        ApplyCacheOverride(args, settings);
        ImageRegion? region = ResolveCaptureRegion(args, screenshot);
        LoadedImage image = screenshot
            ? CaptureScreenshot(screenSelection, region)
            : LoadImage(imagePath!, region);
        FrameSnapshot frame = BuildFrame(image);
        string? language = ResolveLanguage(args.GetAny("--language", "-l"), settings);
        ElementDetectionOptions options = BuildElementOptions(args, settings);

        object result = await ExecuteRecognitionAsync(
            frame, settings, language, options, wantOcr, wantElements, skipOcrFusion).ConfigureAwait(false);
        WriteJson(result, args, imagePath);
        return 0;
    }

    private static (bool WantOcr, bool WantElements, bool SkipOcrFusion) ResolveSelection(
        ParsedArgs args, string command)
    {
        bool ocrFlag = args.Flag("--ocr");
        bool elementsFlag = args.Flag("--elements");
        bool noOcr = args.Flag("--no-ocr");
        if (command == "ocr")
        {
            return (true, elementsFlag, false);
        }

        if (command == "elements")
        {
            if (noOcr && ocrFlag)
            {
                throw new CliUsageException("参数 --ocr 与 --no-ocr 不能同时使用。");
            }

            return (ocrFlag, true, noOcr);
        }

        // screenshot / analyze: default to both; explicit --ocr / --elements select the output.
        if (noOcr)
        {
            if (ocrFlag)
            {
                throw new CliUsageException("参数 --no-ocr 不能与 --ocr 同时使用。");
            }

            if (!elementsFlag)
            {
                throw new CliUsageException("参数 --no-ocr 需要与 --elements 一起使用。");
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

    private static int RunInfo(ParsedArgs args)
    {
        args.EnsureOnly("--model", "-m", "--cache-dir", "--no-cache", "--compact");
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

    private static string? ResolveImagePath(ParsedArgs args, bool screenshot)
    {
        if (screenshot)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --screenshot 时不能再指定图片路径：{args.Positionals[0]}");
            }

            return null;
        }

        if (args.Positionals.Count == 0)
        {
            throw new CliUsageException("缺少图片文件路径（或使用 --screenshot 直接截屏）。");
        }

        if (args.Positionals.Count > 1)
        {
            throw new CliUsageException($"只能提供一个图片路径：{args.Positionals[1]}");
        }

        return args.Positionals[0];
    }

    private static string ParseScreenOption(ParsedArgs args, bool capturing)
    {
        string? raw = args.Get("--screen");
        if (!capturing)
        {
            if (raw is not null)
            {
                throw new CliUsageException("参数 --screen 只能与 screenshot 命令或 --screenshot 一起使用。");
            }

            return "primary";
        }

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
        string? dedicated = args.GetAny("--screenshot-region", "--capture-region");
        string? generic = args.GetAny("--region", "-r");
        bool fullscreen = args.Flag("--screenshot-fullscreen") ||
            args.Flag("--screenshot-full") ||
            args.Flag("--fullscreen");
        if (!screenshot)
        {
            if (dedicated is not null)
            {
                throw new CliUsageException("参数 --screenshot-region 只能与 screenshot 命令或 --screenshot 一起使用。");
            }

            if (fullscreen)
            {
                throw new CliUsageException("参数 --screenshot-fullscreen 只能与 screenshot 命令或 --screenshot 一起使用。");
            }

            return ParseRegionOption(generic);
        }

        if (dedicated is not null && generic is not null)
        {
            throw new CliUsageException("参数 --screenshot-region 不能与 --region 同时使用。");
        }

        string? raw = dedicated ?? generic;
        if (fullscreen)
        {
            if (raw is not null)
            {
                throw new CliUsageException("参数 --screenshot-fullscreen 不能与区域参数同时使用。");
            }

            return null;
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
        string? model = args.GetAny("--model", "-m");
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

    private static LoadedImage CaptureScreenshot(string screenSelection, ImageRegion? region)
    {
        CapturedScreen captured = ScreenCaptureService.Capture(screenSelection);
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
            lingo-cli — 本地图片 OCR 与图标/UI 元素识别命令行工具

            用法:
              lingo-cli [--data-dir <目录>] <命令> [图片] [选项]

            命令:
              analyze <图片>   统一识别命令：用 --ocr / --elements 选择输出，省略时输出全部内容
                               （别名 recognize；配合 --screenshot 可直接截屏）
              ocr <图片>       OCR 识别（等价于 analyze --ocr；加 --elements 输出全部内容）
              elements <图片>  元素识别（等价于 analyze --elements；加 --ocr 输出全部内容）
              screenshot       直接截取当前屏幕；默认输出 OCR + 元素全部内容，
                               可用 --ocr / --elements 只输出指定部分
              info             查看 OCR 语言、模型、DirectML 与显示器状态

            通用选项:
              --ocr                 输出 OCR 结果（screenshot / analyze 选择项）
              --elements            输出元素结果（screenshot / analyze 选择项）
              --no-ocr              跳过 OCR 标签融合（elements 命令，或分析/截屏 --elements 单独输出时）
              -o, --output <文件>   将 JSON 结果写入文件（UTF-8），默认输出到标准输出
              --compact             输出紧凑 JSON（默认缩进格式）
              -h, --help            显示帮助（可放在命令后查看命令用法）
              -V, --version         显示版本

            截屏选项:
              --screenshot              ocr / elements 不读取图片，直接截取当前屏幕
              --screen <目标>           primary | all | <索引>（默认 primary）
              --screenshot-fullscreen   截取所选屏幕目标的全屏（别名 --screenshot-full / --fullscreen）
              --screenshot-region x,y,w,h 仅截取所选屏幕目标中的指定区域（别名 --capture-region；--region 兼容）
              说明: 两者互斥；都不指定时默认截取主显示器全屏。--screen all 表示全部显示器虚拟桌面。

            OCR 选项:
              -l, --language <标签>  OCR 语言标签，如 zh-Hans-CN、en-US；省略使用设置或系统语言
              -r, --region x,y,w,h   只识别图片指定区域；输出坐标仍为原图绝对像素坐标
              --elements             同时执行元素检测，并在 OCR 结果中附带 elements
              --model <路径>         指定 icon_detect_v3.onnx 路径
              --backend <模式>       auto | cpu | directml（默认使用设置 UseDirectML）
              --confidence <值>      元素置信度阈值 0.01-0.99
              --iou <值>             NMS IoU 阈值 0.05-0.95
              --max-detections <n>   最大元素数量 1-300
              --input-size <px>      元素检测输入尺寸 320-1280（32 的倍数，推荐 960）
              --cache-dir <目录>     元素与 OCR 缓存共用根目录（默认 settings.json 配置或数据目录 element-cache）
              --no-cache             本次运行同时禁用元素与 OCR 磁盘缓存

            元素识别选项:
              与 OCR 选项相同（--elements 除外），另支持 --no-ocr 跳过 OCR 标签融合。

            示例:
              lingo-cli info
              lingo-cli analyze screenshot.png --ocr --elements
              lingo-cli analyze screenshot.png --ocr --elements --output result.json
              lingo-cli analyze --screenshot --ocr --elements
              lingo-cli screenshot --ocr --elements --input-size 960
              lingo-cli screenshot --ocr
              lingo-cli screenshot --elements --no-ocr
              lingo-cli screenshot --fullscreen --screen primary
              lingo-cli screenshot --screenshot-region 0,0,1280,720 --screen primary
              lingo-cli screenshot --screen all --screenshot-fullscreen
              lingo-cli ocr --screenshot --language zh-Hans-CN
              lingo-cli ocr --screenshot --elements --input-size 960
              lingo-cli elements --screenshot --no-ocr --screen all
              lingo-cli ocr screenshot.png --language zh-Hans-CN -o ocr.json
              lingo-cli ocr screenshot.png --region 100,100,800,600
              lingo-cli ocr screenshot.png --elements --input-size 960 --backend auto
              lingo-cli elements screenshot.png --input-size 960 --confidence 0.25 --iou 0.45 -o elements.json
              lingo-cli elements screenshot.png --no-ocr --backend cpu
              lingo-cli elements screenshot.png --cache-dir D:\cache\elements

            缓存说明:
              元素识别结果按图片像素内容、模型和检测参数生成 SHA-256 指纹并持久化到
              缓存根目录；OCR 结果按区域像素内容、几何与语言持久化到同一根目录的 ocr 子目录。
              相同输入重复识别时命中缓存直接返回（cacheHit=true），可用 --cache-dir、
              settings.json 的 elementCacheDirectory 或环境变量 LINGO_ELEMENT_CACHE_DIR 配置目录。

            模型说明:
              本工具不内置 icon_detect_v3.onnx。请将模型放到 lingo-cli.exe 同级
              Models\icon_detect_v3.onnx，或使用 --model、settings.json 的 elementModelPath、
              环境变量 LINGO_ICON_MODEL 指定。仅使用 ocr 命令时不需要模型；截屏元素识别需要模型。
            """);
    }
}

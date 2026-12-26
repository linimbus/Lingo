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

internal static partial class Program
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
            "--dry-run", "--stdin", "--block-dangerous-keys",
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
            allowed.Add("--window-capture");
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

                string windowCapture = (args.Get("--window-capture") ?? "screen").Trim().ToLowerInvariant();
                if (windowCapture is not ("screen" or "print"))
                {
                    throw new CliUsageException("参数 --window-capture 只能是 screen 或 print。");
                }

                image = CaptureWindowScreenshot(window, region, windowCapture);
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

    private static LoadedImage CaptureWindowScreenshot(WindowMatchInfo window, ImageRegion? region, string captureMethod)
    {
        CapturedScreen captured = ScreenCaptureService.CaptureWindow(window, captureMethod);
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
}


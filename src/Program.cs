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
            "--dry-run", "--stdin", "--files", "--horizontal", "--gone", "--get", "--clear", "--all", "--set-files",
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

    private static async Task<int> RunGuiAsync(ParsedArgs args)
    {
        string? action = args.Get("--action");
        if (action is not null)
        {
            args.Options.Remove("--action");
        }
        else if (args.Positionals.Count > 0)
        {
            action = args.Positionals[0];
            args.Positionals.RemoveAt(0);
        }
        else
        {
            throw new CliUsageException("gui 需要动作参数，例如 lingo-cli gui windows 或 gui click --x 100 --y 200。");
        }

        action = action.Trim().ToLowerInvariant();
        switch (action)
        {
            case "windows":
                return GuiWindows(args);
            case "focus":
                return GuiFocus(args);
            case "launch":
                return GuiLaunch(args);
            case "close":
            case "minimize":
            case "maximize":
            case "restore":
                return GuiWindowOp(args, action);
            case "window-move":
                return GuiWindowMove(args);
            case "window-resize":
                return GuiWindowResize(args);
            case "cursor":
                return GuiCursor(args);
            case "move":
                return GuiMove(args);
            case "hover":
                return GuiHover(args);
            case "click":
                return GuiClick(args, "click", null, null);
            case "dblclick":
                return GuiClick(args, "dblclick", 2, null);
            case "rightclick":
                return GuiClick(args, "rightclick", 1, "right");
            case "mousedown":
                return GuiMouseButton(args, down: true);
            case "mouseup":
                return GuiMouseButton(args, down: false);
            case "drag":
                return GuiDrag(args);
            case "scroll":
                return GuiScroll(args);
            case "type":
                return GuiType(args);
            case "key":
                return GuiKey(args);
            case "keydown":
                return GuiKeyDownUp(args, down: true);
            case "keyup":
                return GuiKeyDownUp(args, down: false);
            case "clipboard":
                return GuiClipboard(args);
            case "paste":
                return GuiPaste(args);
            case "wait":
                return GuiWait(args);
            case "wait-for":
                return await GuiWaitForAsync(args).ConfigureAwait(false);
            default:
                throw new CliUsageException($"未知 gui 动作：{action}");
        }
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
                throw new CliUsageException("参数 --hwnd 必须是窗口句柄。");
            }

            return hex;
        }

        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dec))
        {
            throw new CliUsageException("参数 --hwnd 必须是窗口句柄。");
        }

        return dec;
    }

    private static bool HasWindowSelector(ParsedArgs args, out string? process, out string? title, out string? cls, out long? hwnd)
    {
        process = args.Get("--process");
        title = args.Get("--title");
        cls = args.Get("--class");
        hwnd = ParseOptionalHwnd(args.Get("--hwnd"));
        return !string.IsNullOrWhiteSpace(process) || !string.IsNullOrWhiteSpace(title) ||
            !string.IsNullOrWhiteSpace(cls) || hwnd.HasValue;
    }

    private static WindowMatchInfo WaitForWindowInfo(ParsedArgs args, int defaultTimeoutMs)
    {
        HasWindowSelector(args, out string? process, out string? title, out string? cls, out long? hwnd);
        if (string.IsNullOrWhiteSpace(process) && string.IsNullOrWhiteSpace(title) &&
            string.IsNullOrWhiteSpace(cls) && !hwnd.HasValue)
        {
            throw new CliUsageException("需要 --process、--title、--class 或 --hwnd 指定窗口。");
        }

        int timeout = ParseOptionalInt(args, "--timeout", 0, 600000) ?? defaultTimeoutMs;
        int poll = ParseOptionalInt(args, "--poll", 10, 5000) ?? 100;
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

    private static (int X, int Y) ParsePairOption(string raw, string name)
    {
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            throw new CliUsageException($"参数 {name} 需要 x,y 两个整数。");
        }

        return (ParseIntText(parts[0], name), ParseIntText(parts[1], name));
    }

    private static (int X, int Y) ParsePointArgs(ParsedArgs args, bool allowCurrent, out bool fromCursor)
    {
        fromCursor = false;
        string? xRaw = args.Get("--x");
        string? yRaw = args.Get("--y");
        if (xRaw is not null || yRaw is not null)
        {
            if (xRaw is null || yRaw is null)
            {
                throw new CliUsageException("需要同时提供 --x 和 --y。");
            }

            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --x/--y 时不能再指定位置参数：{args.Positionals[0]}");
            }

            return (ParseIntText(xRaw, "--x"), ParseIntText(yRaw, "--y"));
        }

        if (args.Positionals.Count == 2)
        {
            return (ParseIntText(args.Positionals[0], "x"), ParseIntText(args.Positionals[1], "y"));
        }

        if (args.Positionals.Count == 0 && allowCurrent)
        {
            var point = InputAutomationService.GetCursorPosition();
            fromCursor = true;
            return (point.X, point.Y);
        }

        throw new CliUsageException("需要坐标 --x <x> --y <y>，或两个位置参数 <x> <y>。");
    }

    private static int GuiWindows(ParsedArgs args)
    {
        args.EnsureOnly("--process", "--title", "--class", "--all", "--compact", "-o", "--output");
        if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"windows 不接受位置参数：{args.Positionals[0]}");
        }

        IReadOnlyList<WindowMatchInfo> rows = InputAutomationService.ListWindows(
            args.Get("--process"), args.Get("--title"), args.Get("--class"), args.Flag("--all"));
        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "windows",
            ["count"] = rows.Count,
            ["windows"] = new JsonArray(rows.Select(row => (JsonNode?)WindowToNode(row)).ToArray()),
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiFocus(ParsedArgs args)
    {
        args.EnsureOnly("--process", "--title", "--class", "--hwnd", "--timeout", "--poll", "--compact", "-o", "--output");
        if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"focus 不接受位置参数：{args.Positionals[0]}");
        }

        WindowMatchInfo found = WaitForWindowInfo(args, 0);
        WindowMatchInfo info = InputAutomationService.FocusWindow(null, null, null, found.Hwnd);
        if (!info.Foreground)
        {
            throw new LingoException("已找到窗口，但未能成功切换为前台窗口。");
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "focus",
            ["window"] = WindowToNode(info),
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiLaunch(ParsedArgs args)
    {
        args.EnsureOnly("--target", "--args", "--cwd", "--wait-process", "--wait-title", "--timeout", "--poll", "--compact", "-o", "--output");
        string? target = args.Get("--target");
        string? extraArgs = args.Get("--args");
        if (target is null)
        {
            if (args.Positionals.Count == 0)
            {
                throw new CliUsageException("launch 需要目标程序、文件或 URL。");
            }

            target = args.Positionals[0];
            if (args.Positionals.Count > 1 && extraArgs is null)
            {
                extraArgs = string.Join(" ", args.Positionals.Skip(1));
            }
        }
        else if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"使用 --target 时不能再指定位置参数：{args.Positionals[0]}");
        }

        int? pid = InputAutomationService.Launch(target, extraArgs, args.Get("--cwd"));
        WindowMatchInfo? window = null;
        string? waitProcess = args.Get("--wait-process");
        string? waitTitle = args.Get("--wait-title");
        if (!string.IsNullOrWhiteSpace(waitProcess) || !string.IsNullOrWhiteSpace(waitTitle))
        {
            int timeout = ParseOptionalInt(args, "--timeout", 0, 600000) ?? 5000;
            int poll = ParseOptionalInt(args, "--poll", 10, 5000) ?? 100;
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

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "launch",
            ["target"] = target,
            ["pid"] = pid,
            ["window"] = window is null ? null : WindowToNode(window),
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiWindowOp(ParsedArgs args, string operation)
    {
        args.EnsureOnly("--process", "--title", "--class", "--hwnd", "--timeout", "--poll", "--dry-run", "--compact", "-o", "--output");
        if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"{operation} 不接受位置参数：{args.Positionals[0]}");
        }

        WindowMatchInfo info = WaitForWindowInfo(args, 0);
        bool dryRun = args.Flag("--dry-run");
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

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = operation,
            ["dryRun"] = dryRun,
            ["window"] = WindowToNode(info),
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiWindowMove(ParsedArgs args)
    {
        args.EnsureOnly("--process", "--title", "--class", "--hwnd", "--timeout", "--poll", "--x", "--y", "--dry-run", "--compact", "-o", "--output");
        WindowMatchInfo info = WaitForWindowInfo(args, 0);
        int x = ParseOptionalInt(args, "--x", -100000, 100000) ?? throw new CliUsageException("window-move 需要 --x。");
        int y = ParseOptionalInt(args, "--y", -100000, 100000) ?? throw new CliUsageException("window-move 需要 --y。");
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.MoveWindow(info.Hwnd, x, y);
            info = InputAutomationService.FindWindow(null, null, null, info.Hwnd) ?? info;
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "window-move",
            ["dryRun"] = dryRun,
            ["x"] = x,
            ["y"] = y,
            ["window"] = WindowToNode(info),
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiWindowResize(ParsedArgs args)
    {
        args.EnsureOnly("--process", "--title", "--class", "--hwnd", "--timeout", "--poll", "--width", "--height", "--dry-run", "--compact", "-o", "--output");
        WindowMatchInfo info = WaitForWindowInfo(args, 0);
        int width = ParseOptionalInt(args, "--width", 1, 20000) ?? throw new CliUsageException("window-resize 需要 --width。");
        int height = ParseOptionalInt(args, "--height", 1, 20000) ?? throw new CliUsageException("window-resize 需要 --height。");
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.ResizeWindow(info.Hwnd, width, height);
            info = InputAutomationService.FindWindow(null, null, null, info.Hwnd) ?? info;
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "window-resize",
            ["dryRun"] = dryRun,
            ["width"] = width,
            ["height"] = height,
            ["window"] = WindowToNode(info),
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiCursor(ParsedArgs args)
    {
        args.EnsureOnly("--x", "--y", "--compact", "-o", "--output");
        string? xRaw = args.Get("--x");
        string? yRaw = args.Get("--y");
        if (xRaw is not null || yRaw is not null)
        {
            if (xRaw is null || yRaw is null)
            {
                throw new CliUsageException("cursor 需要同时提供 --x 和 --y。");
            }

            InputAutomationService.MoveMouse(ParseIntText(xRaw, "--x"), ParseIntText(yRaw, "--y"));
        }

        var point = InputAutomationService.GetCursorPosition();
        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "cursor",
            ["x"] = point.X,
            ["y"] = point.Y,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiMove(ParsedArgs args)
    {
        args.EnsureOnly("--x", "--y", "--dry-run", "--compact", "-o", "--output");
        (int x, int y) = ParsePointArgs(args, allowCurrent: false, out _);
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.MoveMouse(x, y);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "move",
            ["x"] = x,
            ["y"] = y,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiHover(ParsedArgs args)
    {
        args.EnsureOnly("--x", "--y", "--duration-ms", "--dry-run", "--compact", "-o", "--output");
        (int x, int y) = ParsePointArgs(args, allowCurrent: false, out _);
        int duration = ParseOptionalInt(args, "--duration-ms", 0, 60000) ?? 500;
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.Hover(x, y, duration);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "hover",
            ["x"] = x,
            ["y"] = y,
            ["durationMs"] = duration,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiClick(ParsedArgs args, string actionName, int? forcedCount, string? forcedButton)
    {
        args.EnsureOnly("--x", "--y", "--button", "--count", "--modifiers", "--hold-ms", "--dry-run", "--compact", "-o", "--output");
        (int x, int y) = ParsePointArgs(args, allowCurrent: true, out bool fromCursor);
        string button = (forcedButton ?? args.Get("--button") ?? "left").Trim().ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
        {
            throw new CliUsageException("参数 --button 只能是 left、right 或 middle。");
        }

        int count = forcedCount ?? ParseOptionalInt(args, "--count", 1, 20) ?? 1;
        int holdMs = ParseOptionalInt(args, "--hold-ms", 10, 5000) ?? 50;
        string? modifiers = args.Get("--modifiers");
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.Click(x, y, button, count, modifiers, holdMs);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = actionName,
            ["x"] = x,
            ["y"] = y,
            ["button"] = button,
            ["count"] = count,
            ["modifiers"] = modifiers,
            ["holdMs"] = holdMs,
            ["fromCursor"] = fromCursor,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiMouseButton(ParsedArgs args, bool down)
    {
        args.EnsureOnly("--x", "--y", "--button", "--dry-run", "--compact", "-o", "--output");
        string? xRaw = args.Get("--x");
        string? yRaw = args.Get("--y");
        int? x = null;
        int? y = null;
        if (xRaw is not null || yRaw is not null)
        {
            if (xRaw is null || yRaw is null)
            {
                throw new CliUsageException("需要同时提供 --x 和 --y。");
            }

            x = ParseIntText(xRaw, "--x");
            y = ParseIntText(yRaw, "--y");
        }
        else if (args.Positionals.Count == 2)
        {
            x = ParseIntText(args.Positionals[0], "x");
            y = ParseIntText(args.Positionals[1], "y");
        }
        else if (args.Positionals.Count > 0)
        {
            throw new CliUsageException("需要坐标 --x <x> --y <y>，或两个位置参数 <x> <y>。");
        }

        string button = (args.Get("--button") ?? "left").Trim().ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
        {
            throw new CliUsageException("参数 --button 只能是 left、right 或 middle。");
        }

        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            if (down) InputAutomationService.MouseDown(x, y, button);
            else InputAutomationService.MouseUp(x, y, button);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = down ? "mousedown" : "mouseup",
            ["x"] = x,
            ["y"] = y,
            ["button"] = button,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiDrag(ParsedArgs args)
    {
        args.EnsureOnly("--from", "--to", "--x1", "--y1", "--x2", "--y2", "--button", "--modifiers", "--duration-ms", "--hold-ms", "--dry-run", "--compact", "-o", "--output");
        int fromX;
        int fromY;
        int toX;
        int toY;
        string? fromRaw = args.Get("--from");
        string? toRaw = args.Get("--to");
        if (fromRaw is not null || toRaw is not null)
        {
            if (fromRaw is null || toRaw is null)
            {
                throw new CliUsageException("drag 需要同时提供 --from x,y 和 --to x,y。");
            }

            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --from/--to 时不能再指定位置参数：{args.Positionals[0]}");
            }

            (fromX, fromY) = ParsePairOption(fromRaw, "--from");
            (toX, toY) = ParsePairOption(toRaw, "--to");
        }
        else if (args.Get("--x1") is not null || args.Get("--y1") is not null || args.Get("--x2") is not null || args.Get("--y2") is not null)
        {
            fromX = ParseOptionalInt(args, "--x1", -100000, 100000) ?? throw new CliUsageException("drag 需要 --x1。");
            fromY = ParseOptionalInt(args, "--y1", -100000, 100000) ?? throw new CliUsageException("drag 需要 --y1。");
            toX = ParseOptionalInt(args, "--x2", -100000, 100000) ?? throw new CliUsageException("drag 需要 --x2。");
            toY = ParseOptionalInt(args, "--y2", -100000, 100000) ?? throw new CliUsageException("drag 需要 --y2。");
        }
        else if (args.Positionals.Count == 4)
        {
            fromX = ParseIntText(args.Positionals[0], "x1");
            fromY = ParseIntText(args.Positionals[1], "y1");
            toX = ParseIntText(args.Positionals[2], "x2");
            toY = ParseIntText(args.Positionals[3], "y2");
        }
        else
        {
            throw new CliUsageException("drag 需要 --from x,y --to x,y、--x1/--y1/--x2/--y2，或四个位置参数。");
        }

        string button = (args.Get("--button") ?? "left").Trim().ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
        {
            throw new CliUsageException("参数 --button 只能是 left、right 或 middle。");
        }

        int duration = ParseOptionalInt(args, "--duration-ms", 0, 60000) ?? 400;
        int hold = ParseOptionalInt(args, "--hold-ms", 20, 5000) ?? 100;
        string? modifiers = args.Get("--modifiers");
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.Drag(fromX, fromY, toX, toY, button, modifiers, duration, hold);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "drag",
            ["fromX"] = fromX,
            ["fromY"] = fromY,
            ["toX"] = toX,
            ["toY"] = toY,
            ["button"] = button,
            ["modifiers"] = modifiers,
            ["durationMs"] = duration,
            ["holdMs"] = hold,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiScroll(ParsedArgs args)
    {
        args.EnsureOnly("--x", "--y", "--delta", "--horizontal", "--dry-run", "--compact", "-o", "--output");
        int? x = null;
        int? y = null;
        int? delta = null;
        string? xRaw = args.Get("--x");
        string? yRaw = args.Get("--y");
        string? deltaRaw = args.Get("--delta");
        if (xRaw is not null || yRaw is not null)
        {
            if (xRaw is null || yRaw is null)
            {
                throw new CliUsageException("scroll 需要同时提供 --x 和 --y。");
            }

            x = ParseIntText(xRaw, "--x");
            y = ParseIntText(yRaw, "--y");
            if (deltaRaw is null && args.Positionals.Count == 1)
            {
                deltaRaw = args.Positionals[0];
            }
            else if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --x/--y 时不能再指定多余位置参数：{args.Positionals[0]}");
            }
        }
        else if (args.Positionals.Count == 3)
        {
            x = ParseIntText(args.Positionals[0], "x");
            y = ParseIntText(args.Positionals[1], "y");
            delta = ParseIntText(args.Positionals[2], "delta");
        }
        else if (args.Positionals.Count == 1)
        {
            delta = ParseIntText(args.Positionals[0], "delta");
        }
        else if (args.Positionals.Count > 0)
        {
            throw new CliUsageException("scroll 需要 --delta，或位置参数 <delta> / <x> <y> <delta>。");
        }

        if (deltaRaw is not null)
        {
            delta = ParseIntText(deltaRaw, "--delta");
        }

        if (!delta.HasValue)
        {
            throw new CliUsageException("scroll 需要 --delta <刻度>。");
        }

        if (delta.Value < -100 || delta.Value > 100)
        {
            throw new CliUsageException("参数 --delta 必须在 -100 到 100 之间（正数向上/向右滚动，负数向下/向左滚动）。");
        }

        bool horizontal = args.Flag("--horizontal");
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.Scroll(x, y, delta.Value, horizontal);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "scroll",
            ["x"] = x,
            ["y"] = y,
            ["delta"] = delta.Value,
            ["horizontal"] = horizontal,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static string ReadTextSource(ParsedArgs args, bool allowPositionals)
    {
        string? textOption = args.Get("--text") ?? args.Get("--set-text");
        string? fileOption = args.Get("--file") ?? args.Get("--text-file");
        string? base64Option = args.Get("--base64");
        bool stdin = args.Flag("--stdin");
        int explicitSources = 0;
        if (textOption is not null) explicitSources++;
        if (fileOption is not null) explicitSources++;
        if (base64Option is not null) explicitSources++;
        if (stdin) explicitSources++;
        if (explicitSources > 1)
        {
            throw new CliUsageException("--text、--file、--base64、--stdin 只能选择一种。");
        }

        if (textOption is not null)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --text 时不能再指定位置参数：{args.Positionals[0]}");
            }

            return textOption;
        }

        if (fileOption is not null)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --file 时不能再指定位置参数：{args.Positionals[0]}");
            }

            string path = Path.GetFullPath(fileOption.Trim().Trim('"'));
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"文本文件不存在：{path}", path);
            }

            return File.ReadAllText(path, Encoding.UTF8).TrimEnd('\r', '\n');
        }

        if (base64Option is not null)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --base64 时不能再指定位置参数：{args.Positionals[0]}");
            }

            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(base64Option));
            }
            catch (FormatException ex)
            {
                throw new CliUsageException($"--base64 不是有效的 Base64 文本：{ex.Message}");
            }
        }

        if (stdin)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --stdin 时不能再指定位置参数：{args.Positionals[0]}");
            }

            return Console.In.ReadToEnd().TrimEnd('\r', '\n');
        }

        if (allowPositionals && args.Positionals.Count > 0)
        {
            return string.Join(" ", args.Positionals);
        }

        throw new CliUsageException("缺少文本内容（位置参数、--text、--file、--base64 或 --stdin）。");
    }

    private static int GuiType(ParsedArgs args)
    {
        args.EnsureOnly("--text", "--file", "--base64", "--stdin", "--interval-ms", "--dry-run", "--compact", "-o", "--output");
        string text = ReadTextSource(args, allowPositionals: true);
        if (text.Length == 0)
        {
            throw new CliUsageException("type 的文本内容不能为空。");
        }

        int interval = ParseOptionalInt(args, "--interval-ms", 0, 2000) ?? 8;
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.TypeText(text, interval);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "type",
            ["textLength"] = text.Length,
            ["intervalMs"] = interval,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiKey(ParsedArgs args)
    {
        args.EnsureOnly("--keys", "--repeat", "--hold-ms", "--dry-run", "--compact", "-o", "--output");
        string? keys = args.Get("--keys");
        if (keys is null)
        {
            if (args.Positionals.Count == 0)
            {
                throw new CliUsageException("key 需要按键名称，如 Enter、Tab、Ctrl+V。");
            }

            keys = string.Concat(args.Positionals);
        }
        else if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"使用 --keys 时不能再指定位置参数：{args.Positionals[0]}");
        }

        if (string.IsNullOrWhiteSpace(keys))
        {
            throw new CliUsageException("key 的按键名称不能为空。");
        }

        int repeat = ParseOptionalInt(args, "--repeat", 1, 50) ?? 1;
        int holdMs = ParseOptionalInt(args, "--hold-ms", 0, 5000) ?? 0;
        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            InputAutomationService.PressKey(keys, repeat, holdMs);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "key",
            ["keys"] = keys,
            ["repeat"] = repeat,
            ["holdMs"] = holdMs,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiKeyDownUp(ParsedArgs args, bool down)
    {
        args.EnsureOnly("--keys", "--dry-run", "--compact", "-o", "--output");
        string? keys = args.Get("--keys");
        if (keys is null)
        {
            if (args.Positionals.Count == 0)
            {
                throw new CliUsageException("keydown/keyup 需要按键名称。");
            }

            keys = string.Concat(args.Positionals);
        }
        else if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"使用 --keys 时不能再指定位置参数：{args.Positionals[0]}");
        }

        if (string.IsNullOrWhiteSpace(keys))
        {
            throw new CliUsageException("keydown/keyup 的按键名称不能为空。");
        }

        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            if (down) InputAutomationService.KeyDown(keys);
            else InputAutomationService.KeyUp(keys);
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = down ? "keydown" : "keyup",
            ["keys"] = keys,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiClipboard(ParsedArgs args)
    {
        args.EnsureOnly("--get", "--clear", "--set-text", "--text-file", "--stdin", "--base64", "--set-file", "--set-files", "--compact", "-o", "--output");
        if (args.Flag("--clear"))
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --clear 时不能再指定位置参数：{args.Positionals[0]}");
            }

            InputAutomationService.ClearClipboard();
            WriteNode(new JsonObject { ["ok"] = true, ["action"] = "clipboard", ["operation"] = "clear" }, args, null);
            return 0;
        }

        string? setText = args.Get("--set-text");
        string? textFile = args.Get("--text-file");
        string? base64 = args.Get("--base64");
        bool stdin = args.Flag("--stdin");
        string? setFile = args.Get("--set-file");
        bool setFiles = args.Flag("--set-files");
        if (setText is not null || textFile is not null || base64 is not null || stdin)
        {
            string text = ReadTextSource(args, allowPositionals: false);
            InputAutomationService.SetClipboardText(text);
            WriteNode(new JsonObject
            {
                ["ok"] = true,
                ["action"] = "clipboard",
                ["operation"] = "setText",
                ["textLength"] = text.Length,
            }, args, null);
            return 0;
        }

        if (setFile is not null || setFiles)
        {
            var paths = new List<string>();
            if (setFile is not null)
            {
                if (args.Positionals.Count > 0)
                {
                    throw new CliUsageException($"使用 --set-file 时不能再指定位置参数：{args.Positionals[0]}");
                }

                paths.Add(setFile);
            }
            else
            {
                if (args.Positionals.Count == 0)
                {
                    throw new CliUsageException("clipboard --set-files 需要至少一个文件路径（位置参数）。");
                }

                paths.AddRange(args.Positionals);
            }

            InputAutomationService.SetClipboardFiles(paths);
            WriteNode(new JsonObject
            {
                ["ok"] = true,
                ["action"] = "clipboard",
                ["operation"] = "setFiles",
                ["files"] = new JsonArray(paths.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            }, args, null);
            return 0;
        }

        ClipboardContent content = InputAutomationService.GetClipboardContent();
        WriteNode(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "clipboard",
            ["operation"] = "get",
            ["text"] = content.Text,
            ["textLength"] = content.Text.Length,
            ["files"] = new JsonArray(content.Files.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
        }, args, null);
        return 0;
    }

    private static int GuiPaste(ParsedArgs args)
    {
        args.EnsureOnly("--text", "--file", "--base64", "--stdin", "--files", "--dry-run", "--compact", "-o", "--output");
        bool files = args.Flag("--files");
        string? textOption = args.Get("--text");
        string? fileOption = args.Get("--file");
        string? base64Option = args.Get("--base64");
        bool stdin = args.Flag("--stdin");
        bool hasTextSource = textOption is not null || fileOption is not null || base64Option is not null || stdin;
        if (files && hasTextSource)
        {
            throw new CliUsageException("paste 的 --files 不能与文本来源参数同时使用。");
        }

        bool textSet = false;
        int fileCount = 0;
        bool dryRun = args.Flag("--dry-run");
        if (files)
        {
            if (args.Positionals.Count == 0)
            {
                throw new CliUsageException("paste --files 需要至少一个文件路径（位置参数）。");
            }

            fileCount = args.Positionals.Count;
            if (!dryRun)
            {
                InputAutomationService.SetClipboardFiles(args.Positionals);
            }
        }
        else if (hasTextSource)
        {
            string text = ReadTextSource(args, allowPositionals: false);
            if (text.Length == 0)
            {
                throw new CliUsageException("paste 的文本内容不能为空。");
            }

            textSet = true;
            if (!dryRun)
            {
                InputAutomationService.SetClipboardText(text);
            }
        }
        else if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"使用 paste 粘贴文件时请加 --files：{args.Positionals[0]}");
        }

        if (!dryRun)
        {
            InputAutomationService.PressKey("Ctrl+V");
        }

        var node = new JsonObject
        {
            ["ok"] = true,
            ["action"] = "paste",
            ["textSet"] = textSet,
            ["fileCount"] = fileCount,
            ["dryRun"] = dryRun,
        };
        WriteNode(node, args, null);
        return 0;
    }

    private static int GuiWait(ParsedArgs args)
    {
        args.EnsureOnly("--ms", "--dry-run", "--compact", "-o", "--output");
        int ms;
        string? msRaw = args.Get("--ms");
        if (msRaw is not null)
        {
            if (args.Positionals.Count > 0)
            {
                throw new CliUsageException($"使用 --ms 时不能再指定位置参数：{args.Positionals[0]}");
            }

            ms = ParseIntText(msRaw, "--ms");
        }
        else
        {
            if (args.Positionals.Count != 1)
            {
                throw new CliUsageException("wait 需要毫秒数，如 wait 500 或 wait --ms 500。");
            }

            ms = ParseIntText(args.Positionals[0], "ms");
        }

        if (ms < 0 || ms > 120000)
        {
            throw new CliUsageException("wait 毫秒数必须在 0-120000 之间。");
        }

        bool dryRun = args.Flag("--dry-run");
        if (!dryRun)
        {
            Thread.Sleep(ms);
        }

        WriteNode(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "wait",
            ["ms"] = ms,
            ["dryRun"] = dryRun,
        }, args, null);
        return 0;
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

    private static async Task<int> GuiWaitForAsync(ParsedArgs args)
    {
        args.EnsureOnly(
            "--process", "--title", "--class", "--hwnd", "--text", "--element-label", "--gone",
            "--timeout", "--poll", "--screen", "--region", "--language", "-l", "--model",
            "--backend", "--confidence", "--iou", "--max-detections", "--input-size",
            "--compact", "-o", "--output");
        if (args.Positionals.Count > 0)
        {
            throw new CliUsageException($"wait-for 不接受位置参数：{args.Positionals[0]}");
        }

        bool hasWindow = HasWindowSelector(args, out string? process, out string? title, out string? cls, out long? hwnd);
        string? textNeedle = args.Get("--text");
        string? elementNeedle = args.Get("--element-label");
        bool hasText = !string.IsNullOrWhiteSpace(textNeedle);
        bool hasElement = !string.IsNullOrWhiteSpace(elementNeedle);
        if (!hasWindow && !hasText && !hasElement)
        {
            throw new CliUsageException("wait-for 至少需要窗口选择器、--text 或 --element-label 之一。");
        }

        int timeout = ParseOptionalInt(args, "--timeout", 0, 600000) ?? 10000;
        int poll = ParseOptionalInt(args, "--poll", 10, 10000) ?? 500;
        bool gone = args.Flag("--gone");
        string screenSelection = args.Get("--screen") is null ? "primary" : ParseScreenOption(args);
        ImageRegion? region = ParseRegionOption(args.Get("--region"));
        AppSettings settings = LoadSettings();
        ApplyModelOverride(args, settings);
        settings.ElementCacheEnabled = false;
        settings.OcrCacheEnabled = false;
        string? language = ResolveLanguage(args.GetAny("--language", "-l"), settings);
        ElementDetectionOptions? elementOptions = hasElement ? BuildElementOptions(args, settings) : null;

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
                var node = new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "wait-for",
                    ["matched"] = true,
                    ["gone"] = gone,
                    ["elapsedMs"] = Environment.TickCount64 - started,
                    ["textFound"] = hasText ? textPresent : null,
                    ["elementFound"] = hasElement ? elementPresent : null,
                    ["window"] = lastWindow is null ? null : WindowToNode(lastWindow),
                };
                WriteNode(node, args, null);
                return 0;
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
              gui <动作>       GUI 控制：窗口/鼠标/键盘/剪贴板/等待条件，统一入口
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

            GUI 控制（lingo-cli gui <动作> [选项]）:
              windows        列出窗口（--process / --title / --class / --all）
              focus          激活窗口（--process / --title / --class / --hwnd，--timeout 等待，--poll）
              launch         启动程序/打开文件或 URL（目标、--args、--cwd、--wait-process/--wait-title）
              close | minimize | maximize | restore | window-move | window-resize
                             窗口操作（选择器同上；window-move 需 --x/--y；window-resize 需 --width/--height）
              cursor         获取光标位置，或 --x/--y 移动光标；move 强制移动；hover 悬停 --duration-ms
              click | dblclick | rightclick
                             点击（--x/--y 或省略用当前光标；--button left|right|middle；--count；
                             --modifiers Ctrl,Shift,Alt；--hold-ms）
              mousedown | mouseup  单独按下/释放鼠标键（可选 --x/--y、--button）
              drag           拖拽（--from x,y --to x,y 或 --x1/--y1/--x2/--y2 或四个位置参数；
                             --button；--modifiers；--duration-ms；--hold-ms）
              scroll         滚轮滚动（--delta 正数向上/右、负数向下/左；--horizontal；可选 --x/--y）
              type           输入文本（--text / --file / --stdin / --base64；--interval-ms）
              key            组合键（--keys 或位置参数，如 Ctrl+V；--repeat；--hold-ms）
              keydown | keyup 单独按住/释放按键或组合键
              clipboard      读取/设置剪贴板（默认读取；--set-text/--text-file/--stdin/--base64；
                             --set-file <路径>；--set-files <路径...>；--clear）
              paste          发送 Ctrl+V（可选 --text/--file/--stdin/--base64 先设置文本，
                             或 --files <路径...> 设置文件后粘贴）
              wait           固定等待毫秒数（--ms 或位置参数）
              wait-for       等待条件（窗口选择器、--text 或 --element-label；--gone 等待消失；
                             --timeout 默认 10000；--poll 默认 500；支持 --screen、--region、--language）
              通用:           各修改类动作支持 --dry-run 预演；支持 --compact 与 -o/--output 输出 JSON。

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
              lingo-cli gui windows --process Weixin
              lingo-cli gui focus --process Weixin --timeout 5000
              lingo-cli gui click --x 920 --y 1307 --modifiers Ctrl
              lingo-cli gui clipboard --set-files D:\file.txt
              lingo-cli gui paste --files D:\file.txt
              lingo-cli gui wait-for --process Weixin --title 选择文件 --timeout 5000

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

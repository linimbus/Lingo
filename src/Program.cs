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

public static partial class Program
{
    private sealed class CliUsageException : Exception
    {
        public CliUsageException(string message) : base(message)
        {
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
            if (args.Length == 1 && IsHelp(args[0]))
            {
                PrintHelp();
                return 0;
            }

            if (args.Length == 1 && IsVersion(args[0]))
            {
                Console.WriteLine($"lingo-cli {CliVersion()}");
                return 0;
            }

            if (args.Length > 1)
            {
                throw new CliUsageException("只接受单个 JSON 文件路径，或通过标准输入传入 JSON；不再支持子命令和命令行选项。");
            }

            string jsonText;
            if (args.Length == 1)
            {
                string argument = args[0];
                if (argument.StartsWith("-", StringComparison.Ordinal) && argument != "-")
                {
                    throw new CliUsageException($"未知参数：{argument}");
                }

                if (argument == "-")
                {
                    jsonText = Console.In.ReadToEnd();
                }
                else
                {
                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(argument.Trim().Trim('"'));
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or
                                                   PathTooLongException or System.Security.SecurityException)
                    {
                        throw new CliUsageException($"JSON 文件路径无效：{ex.Message}");
                    }

                    if (!File.Exists(fullPath))
                    {
                        throw new FileNotFoundException($"JSON 文件不存在：{fullPath}", fullPath);
                    }

                    jsonText = File.ReadAllText(fullPath, Encoding.UTF8);
                }
            }
            else
            {
                jsonText = Console.In.ReadToEnd();
            }

            if (string.IsNullOrWhiteSpace(jsonText))
            {
                throw new CliUsageException("JSON 输入不能为空。");
            }

            return await RunChainAsync(jsonText).ConfigureAwait(false);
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

    private static bool IsHelp(string value)
    {
        return value is "--help" or "-h";
    }

    private static bool IsVersion(string value)
    {
        return value is "--version" or "-V";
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
            throw new CliUsageException("region 需要 4 个非负整数（x,y,width,height），且 width/height 必须大于 0。");
        }

        return new ImageRegion(x, y, width, height);
    }

    private static readonly object SettingsCacheSync = new();
    private static string _settingsCachePath = string.Empty;
    private static DateTime _settingsCacheWriteUtc = DateTime.MinValue;
    private static AppSettings? _settingsCache;

    private static AppSettings LoadSettings()
    {
        string settingsPath = AppPaths.SettingsFile;
        DateTime writeUtc = DateTime.MinValue;
        try
        {
            if (File.Exists(settingsPath))
            {
                writeUtc = File.GetLastWriteTimeUtc(settingsPath);
            }
        }
        catch
        {
            writeUtc = DateTime.MinValue;
        }

        lock (SettingsCacheSync)
        {
            if (_settingsCache is not null &&
                string.Equals(_settingsCachePath, settingsPath, StringComparison.OrdinalIgnoreCase) &&
                _settingsCacheWriteUtc == writeUtc)
            {
                return _settingsCache.Clone();
            }
        }

        AppSettings settings = new();
        try
        {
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
            // Invalid or unreadable settings: use defaults.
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
        settings.OcrModelTier = OcrService.NormalizeModelTier(settings.OcrModelTier);
        settings.OcrModelDirectory = (settings.OcrModelDirectory ?? string.Empty).Trim();
        settings.InferenceCacheIdleMinutes =
            OnnxInferenceRuntime.NormalizeIdleMinutes(settings.InferenceCacheIdleMinutes);
        settings.OcrDefaultLanguage = (settings.OcrDefaultLanguage ?? string.Empty).Trim();
        if (string.Equals(settings.OcrDefaultLanguage, "auto", StringComparison.OrdinalIgnoreCase))
        {
            settings.OcrDefaultLanguage = string.Empty;
        }

        lock (SettingsCacheSync)
        {
            _settingsCachePath = settingsPath;
            _settingsCacheWriteUtc = writeUtc;
            _settingsCache = settings.Clone();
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

    private static void WriteJsonNode(JsonNode node, bool compact, string? outputPath)
    {
        string json = node.ToJsonString(compact ? JsonDefaults.Compact : JsonDefaults.Options);
        WriteOutput(json, outputPath);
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

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;

namespace LingoMcp;

public static partial class ActionChainRuntime
{
    private sealed class ChainUsageException : Exception
    {
        public ChainUsageException(string message) : base(message)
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
            throw new ChainUsageException("region 需要 4 个非负整数（x,y,width,height），且 width/height 必须大于 0。");
        }

        return new ImageRegion(x, y, width, height);
    }

    private static AppSettings LoadSettings()
    {
        AppSettings settings = AppSettingsStore.Load();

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
            throw new ChainUsageException("图片尺寸无效。");
        }

        double pixels = (double)fullWidth * fullHeight;
        if (pixels > 200_000_000)
        {
            throw new ChainUsageException($"图片尺寸过大（{fullWidth}×{fullHeight}），最大支持 2 亿像素。");
        }

        int offsetX = 0;
        int offsetY = 0;
        int width = fullWidth;
        int height = fullHeight;
        if (region is ImageRegion r)
        {
            if ((long)r.X + r.Width > fullWidth || (long)r.Y + r.Height > fullHeight)
            {
                throw new ChainUsageException(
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
                throw new ChainUsageException(
                    $"区域 ({r.X},{r.Y},{r.Width},{r.Height}) 超出画面范围（{fullWidth}×{fullHeight}）。");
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
}

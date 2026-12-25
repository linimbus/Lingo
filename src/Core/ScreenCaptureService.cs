using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LingoControl.Core;

public sealed record ScreenInfo
{
    public required int Index { get; init; }
    public required string DeviceName { get; init; }
    public required bool Primary { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
}

public sealed record CapturedScreen
{
    public required byte[] Bgra { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required ScreenshotInfo Screenshot { get; init; }
}

/// <summary>Captures the live Windows desktop into a BGRA frame for OCR and element detection.</summary>
public static class ScreenCaptureService
{
    private static readonly object DpiSync = new();
    private static bool _dpiConfigured;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    private static void EnsureDpiAwareness()
    {
        lock (DpiSync)
        {
            if (_dpiConfigured)
            {
                return;
            }

            _dpiConfigured = true;
            try
            {
                // PER_MONITOR_AWARE_V2 (-4) so Screen bounds and CopyFromScreen use physical pixels.
                if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                {
                    SetProcessDPIAware();
                }
            }
            catch
            {
                try
                {
                    SetProcessDPIAware();
                }
                catch
                {
                    // best effort; capture still works on the default awareness
                }
            }
        }
    }

    public static IReadOnlyList<ScreenInfo> GetScreens()
    {
        EnsureDpiAwareness();
        var result = new List<ScreenInfo>();
        Screen[] screens;
        try
        {
            screens = Screen.AllScreens;
        }
        catch
        {
            return result;
        }

        for (int i = 0; i < screens.Length; i++)
        {
            Screen screen = screens[i];
            result.Add(new ScreenInfo
            {
                Index = i,
                DeviceName = screen.DeviceName,
                Primary = screen.Primary,
                X = screen.Bounds.X,
                Y = screen.Bounds.Y,
                Width = screen.Bounds.Width,
                Height = screen.Bounds.Height,
            });
        }

        return result;
    }

    public static OcrRegionInfo GetVirtualScreenBounds()
    {
        EnsureDpiAwareness();
        Rectangle bounds = SystemInformation.VirtualScreen;
        return new OcrRegionInfo
        {
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height,
        };
    }

    public static CapturedScreen Capture(string? selection)
    {
        EnsureDpiAwareness();
        string normalized = string.IsNullOrWhiteSpace(selection) ? "primary" : selection.Trim().ToLowerInvariant();
        Screen[] screens;
        try
        {
            screens = Screen.AllScreens;
        }
        catch (Exception ex)
        {
            throw new LingoException($"无法枚举显示器：{ex.Message}");
        }

        if (screens.Length == 0)
        {
            throw new LingoException("未检测到可用显示器，无法截屏。");
        }

        Rectangle bounds;
        string deviceName;
        int screenIndex;
        string selectionLabel;
        if (normalized == "all")
        {
            bounds = SystemInformation.VirtualScreen;
            deviceName = "all";
            screenIndex = -1;
            selectionLabel = "all";
        }
        else if (normalized == "primary" || !int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out screenIndex))
        {
            Screen primary = screens.FirstOrDefault(s => s.Primary) ?? screens[0];
            bounds = primary.Bounds;
            deviceName = primary.DeviceName;
            screenIndex = Array.IndexOf(screens, primary);
            selectionLabel = "primary";
        }
        else
        {
            if (screenIndex < 0 || screenIndex >= screens.Length)
            {
                throw new LingoException(
                    $"显示器索引 {screenIndex} 超出范围（可用范围 0-{screens.Length - 1}）；请使用 --screen primary|all|<索引>。");
            }

            Screen screen = screens[screenIndex];
            bounds = screen.Bounds;
            deviceName = screen.DeviceName;
            selectionLabel = screenIndex.ToString(CultureInfo.InvariantCulture);
        }

        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new LingoException("截屏区域尺寸无效。");
        }

        if ((long)bounds.Width * bounds.Height > 200_000_000)
        {
            throw new LingoException($"截屏尺寸过大（{bounds.Width}×{bounds.Height}），最大支持 2 亿像素。");
        }

        long started = Stopwatch.GetTimestamp();
        try
        {
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.CopyFromScreen(
                    bounds.Left, bounds.Top, 0, 0, new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
            }

            byte[] bgra = new byte[bounds.Width * bounds.Height * 4];
            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, bounds.Width, bounds.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int rowBytes = bounds.Width * 4;
                if (data.Stride == rowBytes)
                {
                    Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                }
                else
                {
                    for (int y = 0; y < bounds.Height; y++)
                    {
                        Marshal.Copy(
                            IntPtr.Add(data.Scan0, y * data.Stride),
                            bgra,
                            y * rowBytes,
                            rowBytes);
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            for (int i = 3; i < bgra.Length; i += 4)
            {
                bgra[i] = 255;
            }

            long captureMs = Math.Max(0, (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            return new CapturedScreen
            {
                Bgra = bgra,
                Width = bounds.Width,
                Height = bounds.Height,
                Screenshot = new ScreenshotInfo
                {
                    Selection = selectionLabel,
                    ScreenIndex = screenIndex,
                    DeviceName = deviceName,
                    X = bounds.X,
                    Y = bounds.Y,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    CaptureMs = captureMs,
                },
            };
        }
        catch (Exception ex) when (ex is not LingoException)
        {
            throw new LingoException($"截屏失败：{ex.Message}");
        }
    }
}

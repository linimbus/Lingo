using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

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
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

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
        IReadOnlyList<ScreenDescriptor> screens;
        try
        {
            screens = ScreenInventory.AllScreens();
        }
        catch
        {
            return result;
        }

        for (int i = 0; i < screens.Count; i++)
        {
            ScreenDescriptor screen = screens[i];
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
        Rectangle bounds = ScreenInventory.VirtualScreen();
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
        IReadOnlyList<ScreenDescriptor> screens;
        try
        {
            screens = ScreenInventory.AllScreens();
        }
        catch (Exception ex)
        {
            throw new LingoException($"无法枚举显示器：{ex.Message}");
        }

        if (screens.Count == 0)
        {
            throw new LingoException("未检测到可用显示器，无法截屏。");
        }

        Rectangle bounds;
        string deviceName;
        int screenIndex;
        string selectionLabel;
        if (normalized == "all")
        {
            bounds = ScreenInventory.VirtualScreen();
            deviceName = "all";
            screenIndex = -1;
            selectionLabel = "all";
        }
        else if (normalized == "primary" || !int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out screenIndex))
        {
            ScreenDescriptor primary = screens.FirstOrDefault(s => s.Primary) ?? screens[0];
            bounds = primary.Bounds;
            deviceName = primary.DeviceName;
            screenIndex = primary.Index;
            selectionLabel = "primary";
        }
        else
        {
            if (screenIndex < 0 || screenIndex >= screens.Count)
            {
                throw new LingoException(
                    $"显示器索引 {screenIndex} 超出范围（可用范围 0-{screens.Count - 1}）；screen 字段可用 primary、all 或显示器索引。");
            }

            ScreenDescriptor screen = screens[screenIndex];
            bounds = screen.Bounds;
            deviceName = screen.DeviceName;
            selectionLabel = screenIndex.ToString(CultureInfo.InvariantCulture);
        }

        return CaptureBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height, selectionLabel, screenIndex, deviceName);
    }

    /// <summary>Captures a window using screen-region copy or PrintWindow (which can work when occluded).</summary>
    public static CapturedScreen CaptureWindow(WindowMatchInfo window, string? method)
    {
        EnsureDpiAwareness();
        string normalized = string.IsNullOrWhiteSpace(method) ? "screen" : method.Trim().ToLowerInvariant();
        string device = string.IsNullOrWhiteSpace(window.Title) ? window.ProcessName : window.Title;
        if (normalized == "screen")
        {
            return CaptureBounds(window.X, window.Y, window.Width, window.Height, "window", -1, device);
        }

        if (normalized != "print")
        {
            throw new LingoException("窗口画面捕获方式只能是 screen 或 print。");
        }

        int width = window.Width;
        int height = window.Height;
        if (width <= 0 || height <= 0)
        {
            throw new LingoException("窗口尺寸无效，无法截屏。");
        }

        if ((long)width * height > 200_000_000)
        {
            throw new LingoException($"截屏尺寸过大（{width}×{height}），最大支持 2 亿像素。");
        }

        long started = Stopwatch.GetTimestamp();
        try
        {
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Black);
                IntPtr hdc = graphics.GetHdc();
                bool success;
                try
                {
                    // PW_RENDERFULLCONTENT (2) works for many modern windows and DWM-composited apps.
                    success = PrintWindow(new IntPtr(window.Hwnd), hdc, 2);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }

                if (!success)
                {
                    throw new LingoException("PrintWindow 调用失败，请尝试将 windowCapture 设置为 screen。");
                }
            }

            byte[] bgra = new byte[width * height * 4];
            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int rowBytes = width * 4;
                if (data.Stride == rowBytes)
                {
                    Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                }
                else
                {
                    for (int row = 0; row < height; row++)
                    {
                        Marshal.Copy(
                            IntPtr.Add(data.Scan0, row * data.Stride),
                            bgra,
                            row * rowBytes,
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
                Width = width,
                Height = height,
                Screenshot = new ScreenshotInfo
                {
                    Selection = "window",
                    ScreenIndex = -1,
                    DeviceName = device,
                    X = window.X,
                    Y = window.Y,
                    Width = width,
                    Height = height,
                    CaptureMs = captureMs,
                },
            };
        }
        catch (Exception ex) when (ex is not LingoException)
        {
            throw new LingoException($"窗口画面捕获失败：{ex.Message}");
        }
    }

    /// <summary>Captures an arbitrary desktop rectangle (used for window capture and screen targets).</summary>
    public static CapturedScreen CaptureBounds(
        int x, int y, int width, int height, string selection, int screenIndex, string deviceName)
    {
        EnsureDpiAwareness();
        if (width <= 0 || height <= 0)
        {
            throw new LingoException("截屏区域尺寸无效。");
        }

        if ((long)width * height > 200_000_000)
        {
            throw new LingoException($"截屏尺寸过大（{width}×{height}），最大支持 2 亿像素。");
        }

        long started = Stopwatch.GetTimestamp();
        try
        {
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.CopyFromScreen(
                    x, y, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
            }

            byte[] bgra = new byte[width * height * 4];
            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int rowBytes = width * 4;
                if (data.Stride == rowBytes)
                {
                    Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                }
                else
                {
                    for (int row = 0; row < height; row++)
                    {
                        Marshal.Copy(
                            IntPtr.Add(data.Scan0, row * data.Stride),
                            bgra,
                            row * rowBytes,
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
                Width = width,
                Height = height,
                Screenshot = new ScreenshotInfo
                {
                    Selection = selection,
                    ScreenIndex = screenIndex,
                    DeviceName = deviceName,
                    X = x,
                    Y = y,
                    Width = width,
                    Height = height,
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

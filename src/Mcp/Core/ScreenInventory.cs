using System.Drawing;
using System.Runtime.InteropServices;

namespace LingoControl.Core;

/// <summary>Describes a physical display without depending on WinForms.</summary>
public sealed record ScreenDescriptor(int Index, string DeviceName, bool Primary, Rectangle Bounds);

/// <summary>Enumerates displays and the virtual desktop through Win32 APIs.</summary>
public static class ScreenInventory
{
    private const int MONITORINFOF_PRIMARY = 0x00000001;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    public static IReadOnlyList<ScreenDescriptor> AllScreens()
    {
        var screens = new List<ScreenDescriptor>();
        try
        {
            MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var info = new MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<MONITORINFOEX>(),
                    szDevice = string.Empty,
                };
                if (GetMonitorInfoW(hMonitor, ref info))
                {
                    RECT monitorRect = info.rcMonitor;
                    screens.Add(new ScreenDescriptor(
                        screens.Count,
                        info.szDevice,
                        (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        Rectangle.FromLTRB(monitorRect.Left, monitorRect.Top, monitorRect.Right, monitorRect.Bottom)));
                }

                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
        }
        catch
        {
            // fall through with whatever was enumerated
        }

        return screens;
    }

    public static Rectangle VirtualScreen()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
        {
            return Rectangle.Empty;
        }

        return new Rectangle(x, y, width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(
        IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}

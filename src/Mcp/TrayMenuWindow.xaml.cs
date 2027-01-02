using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LingoMcp;

/// <summary>Pure WPF tray context menu shown near the notification area icon.</summary>
public partial class TrayMenuWindow : Window
{
    private bool _ready;

    private const int HWND_TOPMOST = -1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;

    public TrayMenuWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            if (_ready)
            {
                Close();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                Close();
            }
        };
    }

    public event Action? OpenSettingsRequested;

    public event Action? ToggleServerRequested;

    public event Action? ExitRequested;

    public void SetServerRunning(bool running)
    {
        ToggleServerButton.Content = running ? "停止服务" : "启动服务";
    }

    /// <summary>Shows the menu anchored to the current cursor position, clamped inside the monitor work area.</summary>
    public void ShowAtCursor()
    {
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
        {
            cursor = new NativeMethods.POINT();
        }

        IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        bool hasWorkArea = monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info);
        NativeMethods.RECT work = hasWorkArea ? info.rcWork : new NativeMethods.RECT
        {
            Left = (int)SystemParameters.WorkArea.Left,
            Top = (int)SystemParameters.WorkArea.Top,
            Right = (int)SystemParameters.WorkArea.Right,
            Bottom = (int)SystemParameters.WorkArea.Bottom,
        };

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = cursor.X;
        Top = cursor.Y;
        Opacity = 0;
        Show();
        UpdateLayout();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT windowRect))
        {
            Opacity = 1;
            _ready = true;
            Activate();
            return;
        }

        int width = windowRect.Right - windowRect.Left;
        int height = windowRect.Bottom - windowRect.Top;
        int x = cursor.X - width;
        int y = cursor.Y - height;
        if (x < work.Left)
        {
            x = work.Left;
        }

        if (y < work.Top)
        {
            y = work.Top;
        }

        if (x + width > work.Right)
        {
            x = Math.Max(work.Left, work.Right - width);
        }

        if (y + height > work.Bottom)
        {
            y = Math.Max(work.Top, work.Bottom - height);
        }

        NativeMethods.SetWindowPos(hwnd, (IntPtr)HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        Opacity = 1;
        _ready = true;
        Activate();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        Close();
        OpenSettingsRequested?.Invoke();
    }

    private void ToggleServer_Click(object sender, RoutedEventArgs e)
    {
        Close();
        ToggleServerRequested?.Invoke();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        Close();
        ExitRequested?.Invoke();
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    }
}

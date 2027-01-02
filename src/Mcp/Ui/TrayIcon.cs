using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LingoMcp.Ui;

/// <summary>
/// Minimal pure-WPF notification area (system tray) icon built on Shell_NotifyIcon.
/// Uses a hidden message-only WPF HWND source to receive shell callbacks.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int NIM_ADD = 0x00000000;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;
    private const int WM_TRAYICON = 0x8000 + 0x0011;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private readonly HwndSource _source;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMessage;
    private readonly uint _iconId = 1;
    private Icon? _icon;
    private string _tooltip = string.Empty;
    private bool _visible;
    private bool _disposed;

    public TrayIcon()
    {
        _taskbarCreatedMessage = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
        var parameters = new HwndSourceParameters("lingo-mcp-tray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = IntPtr.Zero,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
        _hwnd = _source.Handle;
    }

    public event Action? DoubleClicked;

    public event Action? ContextMenuRequested;

    public Icon? Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            if (_visible)
            {
                Modify(NIF_ICON | NIF_TIP);
            }
        }
    }

    public string Text
    {
        get => _tooltip;
        set
        {
            _tooltip = value ?? string.Empty;
            if (_visible)
            {
                Modify(NIF_TIP);
            }
        }
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_disposed || _visible == value)
            {
                return;
            }

            _visible = value;
            if (value)
            {
                NativeMethods.Shell_NotifyIconW(NIM_ADD, BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP));
            }
            else
            {
                NativeMethods.Shell_NotifyIconW(NIM_DELETE, BuildData(0));
            }
        }
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed || !_visible)
        {
            return;
        }

        NOTIFYICONDATA data = BuildData(NIF_INFO);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = NIIF_INFO;
        NativeMethods.Shell_NotifyIconW(NIM_MODIFY, data);
    }

    private void Modify(uint flags)
    {
        if (_disposed)
        {
            return;
        }

        NativeMethods.Shell_NotifyIconW(NIM_MODIFY, BuildData(flags));
    }

    private NOTIFYICONDATA BuildData(uint flags)
    {
        return new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = _iconId,
            uFlags = flags,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _icon?.Handle ?? IntPtr.Zero,
            szTip = Truncate(_tooltip, 127),
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            int code = (int)(lParam.ToInt64() & 0xFFFF);
            if (code == WM_LBUTTONDBLCLK)
            {
                DoubleClicked?.Invoke();
                handled = true;
            }
            else if (code == WM_RBUTTONUP || code == WM_CONTEXTMENU)
            {
                ContextMenuRequested?.Invoke();
                handled = true;
            }
            else
            {
                handled = true;
            }

            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            // Explorer restarted; re-register the icon.
            if (_visible)
            {
                NativeMethods.Shell_NotifyIconW(NIM_ADD, BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP));
            }

            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_visible)
            {
                _visible = false;
                NativeMethods.Shell_NotifyIconW(NIM_DELETE, BuildData(0));
            }

            _source.RemoveHook(WndProc);
            _source.Dispose();
        }
        catch
        {
            // ignore shell teardown failures
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        /// <summary>Union of uTimeout (pre-Vista) and uVersion (Vista+).</summary>
        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    private static class NativeMethods
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Shell_NotifyIconW(int message, NOTIFYICONDATA data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessageW(string message);
    }
}

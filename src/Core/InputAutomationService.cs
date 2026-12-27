using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace LingoControl.Core;

public sealed record WindowMatchInfo
{
    public required long Hwnd { get; init; }
    public required int ProcessId { get; init; }
    public required string ProcessName { get; init; }
    public required string Title { get; init; }
    public required string ClassName { get; init; }
    public required bool Visible { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required bool Foreground { get; init; }
}

public sealed record ClipboardContent
{
    public required string Text { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
}

/// <summary>Low-level Windows mouse/keyboard/window/clipboard input used by the CLI GUI automation commands.</summary>
public static class InputAutomationService
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;

    private const uint MouseEventFMove = 0x0001;
    private const uint MouseEventFLeftDown = 0x0002;
    private const uint MouseEventFLeftUp = 0x0004;
    private const uint MouseEventFRightDown = 0x0008;
    private const uint MouseEventFRightUp = 0x0010;
    private const uint MouseEventFMiddleDown = 0x0020;
    private const uint MouseEventFMiddleUp = 0x0040;
    private const uint MouseEventFWheel = 0x0800;
    private const uint MouseEventFHWheel = 0x01000;

    private const int SwRestore = 9;
    private const int SwShow = 5;
    private const int SwMaximize = 3;
    private const int SwMinimize = 6;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNotTopMost = new(-2);

    private const uint CfUnicodeText = 13;
    private const uint CfHDrop = 15;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private const uint WmClose = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool altTab);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage msg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mi;
        [FieldOffset(0)] public KeyboardInput Ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DropFilesHeader
    {
        public uint pFiles;
        public int ptX;
        public int ptY;
        public int fNC;
        public int fWide;
    }

    public static void EnsureDpiAwareness()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4)))
            {
                return;
            }
        }
        catch
        {
            // fall through
        }

        try
        {
            SetProcessDPIAware();
        }
        catch
        {
            // best effort
        }
    }

    // ---------------------------------------------------------------------
    // Mouse
    // ---------------------------------------------------------------------

    public static Point GetCursorPosition()
    {
        EnsureDpiAwareness();
        if (!GetCursorPos(out Point point))
        {
            throw new LingoException("无法获取当前鼠标位置。");
        }

        return point;
    }

    public static bool IsSecureDesktopActive()
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(foreground, out uint processId);
        try
        {
            string name = Process.GetProcessById((int)processId).ProcessName;
            return string.Equals(name, "LockApp", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "LogonUI", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureInteractiveDesktop()
    {
        if (IsSecureDesktopActive())
        {
            throw new LingoException(
                "当前桌面处于锁屏/安全桌面（LockApp/LogonUI），Windows 会阻止模拟鼠标键盘输入；请先解锁并保持交互式桌面会话，再重试动作链。");
        }
    }

    private static string InputError(string message)
    {
        int code = Marshal.GetLastWin32Error();
        return code == 0 ? message + "。" : message + "：" + new Win32Exception(code).Message + "。";
    }

    public static void MoveMouse(int x, int y)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        if (!SetCursorPos(x, y))
        {
            throw new LingoException($"无法移动鼠标到 ({x},{y})。");
        }

        // Send an absolute move as well so DPI-aware/Qt windows receive a fresh mouse-move event.
        int vx = GetSystemMetrics(76);
        int vy = GetSystemMetrics(77);
        int vw = GetSystemMetrics(78);
        int vh = GetSystemMetrics(79);
        if (vw > 1 && vh > 1)
        {
            int ax = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
            int ay = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
            var input = new Input
            {
                Type = InputMouse,
                U = new InputUnion
                {
                    Mi = new MouseInput
                    {
                        Dx = ax,
                        Dy = ay,
                        DwFlags = MouseEventFMove | 0x8000 | 0x4000,
                    },
                },
            };
            SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
        }

        Thread.Sleep(60);
    }

    public static void Hover(int x, int y, int durationMs)
    {
        MoveMouse(x, y);
        Thread.Sleep(Math.Max(0, durationMs));
    }

    public static void Click(int x, int y, string button, int count, string? modifiers = null, int holdMs = 50)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        (uint down, uint up) = MouseButtonFlags(button);
        var modKeys = ParseModifiers(modifiers);
        MoveMouse(x, y);
        PressModifiers(modKeys);
        try
        {
            for (int i = 0; i < count; i++)
            {
                SendMouse(down);
                Thread.Sleep(Math.Max(10, holdMs));
                SendMouse(up);
                if (i + 1 < count)
                {
                    Thread.Sleep(80);
                }
            }
        }
        finally
        {
            ReleaseModifiers(modKeys);
        }

        Thread.Sleep(80);
    }

    public static void MouseDown(int? x, int? y, string button)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        if (x.HasValue && y.HasValue)
        {
            MoveMouse(x.Value, y.Value);
        }

        (uint down, _) = MouseButtonFlags(button);
        SendMouse(down);
        Thread.Sleep(60);
    }

    public static void MouseUp(int? x, int? y, string button)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        if (x.HasValue && y.HasValue)
        {
            MoveMouse(x.Value, y.Value);
        }

        (_, uint up) = MouseButtonFlags(button);
        SendMouse(up);
        Thread.Sleep(60);
    }

    public static void Drag(
        int fromX, int fromY, int toX, int toY, string button,
        string? modifiers, int durationMs, int holdMs)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        (uint down, uint up) = MouseButtonFlags(button);
        var modKeys = ParseModifiers(modifiers);
        MoveMouse(fromX, fromY);
        PressModifiers(modKeys);
        try
        {
            SendMouse(down);
            Thread.Sleep(Math.Max(20, holdMs));
            int duration = Math.Max(0, durationMs);
            if (duration == 0)
            {
                MoveMouse(toX, toY);
            }
            else
            {
                int steps = Math.Clamp(duration / 15, 4, 80);
                for (int i = 1; i <= steps; i++)
                {
                    double t = (double)i / steps;
                    int x = (int)Math.Round(fromX + (toX - fromX) * t);
                    int y = (int)Math.Round(fromY + (toY - fromY) * t);
                    SetCursorPos(x, y);
                    Thread.Sleep(Math.Max(1, duration / steps));
                }
            }
        }
        finally
        {
            SendMouse(up);
            Thread.Sleep(60);
            ReleaseModifiers(modKeys);
        }

        Thread.Sleep(80);
    }

    public static void Scroll(int? x, int? y, int notches, bool horizontal)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        if (x.HasValue && y.HasValue)
        {
            MoveMouse(x.Value, y.Value);
        }

        int direction = notches >= 0 ? 1 : -1;
        int count = Math.Abs(notches);
        uint flag = horizontal ? MouseEventFHWheel : MouseEventFWheel;
        for (int i = 0; i < count; i++)
        {
            SendMouse(flag, unchecked((uint)(direction * 120)));
            Thread.Sleep(25);
        }

        Thread.Sleep(100);
    }

    private static (uint Down, uint Up) MouseButtonFlags(string button)
    {
        return (button ?? "left").Trim().ToLowerInvariant() switch
        {
            "left" => (MouseEventFLeftDown, MouseEventFLeftUp),
            "right" => (MouseEventFRightDown, MouseEventFRightUp),
            "middle" => (MouseEventFMiddleDown, MouseEventFMiddleUp),
            _ => throw new LingoException("按钮只能是 left、right 或 middle。"),
        };
    }

    private static void SendMouse(uint flags, uint data = 0)
    {
        var input = new Input
        {
            Type = InputMouse,
            U = new InputUnion { Mi = new MouseInput { DwFlags = flags, MouseData = data } },
        };
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
        if (sent == 0)
        {
            throw new LingoException(InputError("发送鼠标输入失败"));
        }
    }

    // ---------------------------------------------------------------------
    // Keyboard
    // ---------------------------------------------------------------------

    public static void TypeText(string text, int intervalMs = 8)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (char ch in text)
        {
            if (ch == '\r')
            {
                continue;
            }

            if (ch == '\n')
            {
                PressKey("Enter");
                continue;
            }

            SendUnicodeChar(ch);
            Thread.Sleep(Math.Max(0, intervalMs));
        }
    }

    private static void SendUnicodeChar(char ch)
    {
        var down = new Input
        {
            Type = InputKeyboard,
            U = new InputUnion { Ki = new KeyboardInput { WVk = 0, WScan = ch, DwFlags = KeyEventFUnicode } },
        };
        var up = down;
        up.U.Ki.DwFlags = KeyEventFUnicode | KeyEventFKeyUp;
        uint sent = SendInput(2, new[] { down, up }, Marshal.SizeOf<Input>());
        if (sent == 0)
        {
            throw new LingoException(InputError("发送键盘输入失败"));
        }
    }

    public static void PressKey(string combo, int repeat = 1, int holdMs = 0)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        (List<ushort> modifiers, ushort key) = ParseCombo(combo);
        int times = Math.Clamp(repeat, 1, 50);
        for (int r = 0; r < times; r++)
        {
            PressModifiers(modifiers);
            try
            {
                SendVirtualKey(key, up: false);
                Thread.Sleep(Math.Max(30, holdMs > 0 ? holdMs : 45));
                SendVirtualKey(key, up: true);
            }
            finally
            {
                ReleaseModifiers(modifiers);
            }

            if (r + 1 < times)
            {
                Thread.Sleep(60);
            }
        }

        Thread.Sleep(50);
    }

    public static void KeyDown(string combo)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        (List<ushort> modifiers, ushort key) = ParseCombo(combo);
        PressModifiers(modifiers);
        SendVirtualKey(key, up: false);
        Thread.Sleep(40);
    }

    public static void KeyUp(string combo)
    {
        EnsureDpiAwareness();
        EnsureInteractiveDesktop();
        (List<ushort> modifiers, ushort key) = ParseCombo(combo);
        SendVirtualKey(key, up: true);
        ReleaseModifiers(modifiers);
        Thread.Sleep(40);
    }

    private static void PressModifiers(List<ushort> modifiers)
    {
        foreach (ushort mod in modifiers)
        {
            SendVirtualKey(mod, up: false);
            Thread.Sleep(20);
        }
    }

    private static void ReleaseModifiers(List<ushort> modifiers)
    {
        for (int i = modifiers.Count - 1; i >= 0; i--)
        {
            Thread.Sleep(20);
            SendVirtualKey(modifiers[i], up: true);
        }
    }

    private static (List<ushort> Modifiers, ushort Key) ParseCombo(string combo)
    {
        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new LingoException("按键不能为空。");
        }

        var modifiers = new List<ushort>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            modifiers.Add(ParseModifier(parts[i]));
        }

        return (modifiers, ParseKey(parts[^1]));
    }

    private static List<ushort> ParseModifiers(string? modifiers)
    {
        var result = new List<ushort>();
        if (string.IsNullOrWhiteSpace(modifiers))
        {
            return result;
        }

        foreach (string part in modifiers.Split(new[] { ',', '+', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            result.Add(ParseModifier(part));
        }

        return result;
    }

    private static void SendVirtualKey(ushort vk, bool up)
    {
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        var input = new Input
        {
            Type = InputKeyboard,
            U = new InputUnion { Ki = new KeyboardInput { WVk = vk, WScan = scan, DwFlags = up ? KeyEventFKeyUp : 0 } },
        };
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
        if (sent == 0)
        {
            throw new LingoException(InputError("发送键盘输入失败"));
        }
    }

    private static ushort ParseModifier(string name)
    {
        return name.Trim().ToLowerInvariant() switch
        {
            "ctrl" or "control" => 0x11,
            "alt" => 0x12,
            "shift" => 0x10,
            "win" or "windows" or "meta" => 0x5B,
            _ => throw new LingoException($"未知修饰键：{name}"),
        };
    }

    private static ushort ParseKey(string name)
    {
        string value = name.Trim();
        string lower = value.ToLowerInvariant();
        ushort? named = lower switch
        {
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "esc" or "escape" => 0x1B,
            "space" => 0x20,
            "backspace" or "back" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "up" or "arrowup" => 0x26,
            "down" or "arrowdown" => 0x28,
            "left" or "arrowleft" => 0x25,
            "right" or "arrowright" => 0x27,
            "capslock" => 0x14,
            "printscreen" or "prtsc" => 0x2C,
            "shift" => 0x10,
            "ctrl" or "control" => 0x11,
            "alt" => 0x12,
            "win" or "windows" or "meta" => 0x5B,
            "f1" => 0x70,
            "f2" => 0x71,
            "f3" => 0x72,
            "f4" => 0x73,
            "f5" => 0x74,
            "f6" => 0x75,
            "f7" => 0x76,
            "f8" => 0x77,
            "f9" => 0x78,
            "f10" => 0x79,
            "f11" => 0x7A,
            "f12" => 0x7B,
            _ => null,
        };
        if (named.HasValue)
        {
            return named.Value;
        }

        if (value.Length == 1 && char.IsLetterOrDigit(value[0]))
        {
            return (ushort)char.ToUpperInvariant(value[0]);
        }

        throw new LingoException($"未知按键：{name}");
    }

    // ---------------------------------------------------------------------
    // Windows
    // ---------------------------------------------------------------------

    public static IReadOnlyList<WindowMatchInfo> ListWindows(
        string? process, string? title, string? className, bool includeAll)
    {
        EnsureDpiAwareness();
        string? wantedProcess = NormalizeProcess(process);
        var rows = new List<WindowMatchInfo>();
        IntPtr foreground = GetForegroundWindow();
        EnumWindows((h, _) =>
        {
            if (h == IntPtr.Zero)
            {
                return true;
            }

            GetWindowThreadProcessId(h, out uint procId);
            string procName = string.Empty;
            try
            {
                procName = Process.GetProcessById((int)procId).ProcessName;
            }
            catch
            {
                return true;
            }

            var titleBuilder = new StringBuilder(512);
            GetWindowText(h, titleBuilder, titleBuilder.Capacity);
            string windowTitle = titleBuilder.ToString();
            var classBuilder = new StringBuilder(256);
            GetClassName(h, classBuilder, classBuilder.Capacity);
            string windowClass = classBuilder.ToString();

            if (!includeAll && IsHelperWindowClass(windowClass))
            {
                return true;
            }

            GetWindowRect(h, out Rect rect);
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0)
            {
                return true;
            }

            if (!includeAll && !IsWindowVisible(h))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(wantedProcess) &&
                !string.Equals(procName, wantedProcess, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(title) &&
                windowTitle.IndexOf(title, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(className) &&
                windowClass.IndexOf(className, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return true;
            }

            rows.Add(new WindowMatchInfo
            {
                Hwnd = h.ToInt64(),
                ProcessId = (int)procId,
                ProcessName = procName,
                Title = windowTitle,
                ClassName = windowClass,
                Visible = IsWindowVisible(h),
                X = rect.Left,
                Y = rect.Top,
                Width = width,
                Height = height,
                Foreground = foreground == h,
            });
            return true;
        }, IntPtr.Zero);

        return rows
            .OrderByDescending(w => w.Foreground)
            .ThenByDescending(w => w.Visible)
            .ThenByDescending(w => (long)w.Width * w.Height)
            .ToList();
    }

    public static WindowMatchInfo? FindWindow(
        string? process, string? title, string? className, long? hwnd, bool includeAll = false)
    {
        EnsureDpiAwareness();
        if (hwnd.HasValue)
        {
            var direct = new IntPtr(hwnd.Value);
            return direct == IntPtr.Zero ? null : DescribeWindow(direct, GetForegroundWindow() == direct);
        }

        IReadOnlyList<WindowMatchInfo> matches = ListWindows(process, title, className, includeAll);
        // Prefer the real app window over hidden helper windows.
        return matches
            .OrderByDescending(w => w.Foreground)
            .ThenByDescending(w => w.Visible)
            .ThenByDescending(w => (long)w.Width * w.Height)
            .FirstOrDefault();
    }

    public static WindowMatchInfo FocusWindow(string? process, string? title, string? className, long? hwnd)
    {
        WindowMatchInfo? match = FindWindow(process, title, className, hwnd);
        if (match is null)
        {
            throw new LingoException("未找到匹配的窗口。");
        }

        EnsureInteractiveDesktop();
        var handle = new IntPtr(match.Hwnd);
        if (IsIconic(handle))
        {
            ShowWindow(handle, SwRestore);
        }
        else if (!IsWindowVisible(handle))
        {
            ShowWindow(handle, SwShow);
        }

        // Make sure this thread has a message queue before AttachThreadInput.
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        uint ignored;
        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out ignored);
        uint targetThread = GetWindowThreadProcessId(handle, out ignored);
        uint currentThread = GetCurrentThreadId();
        bool attachedForeground = foregroundThread != 0 && foregroundThread != currentThread &&
            AttachThreadInput(currentThread, foregroundThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != currentThread &&
            AttachThreadInput(currentThread, targetThread, true);
        try
        {
            SetWindowPos(handle, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, KeyEventFKeyUp, UIntPtr.Zero);
            BringWindowToTop(handle);
            SetForegroundWindow(handle);
            SetActiveWindow(handle);
            SetFocus(handle);
            if (GetForegroundWindow() != handle)
            {
                SwitchToThisWindow(handle, true);
            }
        }
        finally
        {
            if (attachedTarget)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }

            if (attachedForeground)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }

            SetWindowPos(handle, HwndNotTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        }

        Thread.Sleep(180);
        return DescribeWindow(handle, GetForegroundWindow() == handle);
    }

    public static WindowMatchInfo? GetForegroundWindowInfo()
    {
        EnsureDpiAwareness();
        IntPtr handle = GetForegroundWindow();
        return handle == IntPtr.Zero ? null : DescribeWindow(handle, true);
    }

    public static void CloseWindow(long hwnd)
    {
        var handle = new IntPtr(hwnd);
        if (!PostMessage(handle, WmClose, IntPtr.Zero, IntPtr.Zero))
        {
            throw new LingoException("发送关闭窗口消息失败。");
        }
    }

    public static void SetWindowState(long hwnd, string state)
    {
        var handle = new IntPtr(hwnd);
        int cmd = state switch
        {
            "minimize" => SwMinimize,
            "maximize" => SwMaximize,
            "restore" => SwRestore,
            _ => throw new LingoException("窗口状态只能是 minimize、maximize 或 restore。"),
        };
        ShowWindow(handle, cmd);
        Thread.Sleep(120);
    }

    public static void MoveWindow(long hwnd, int x, int y)
    {
        if (!SetWindowPos(new IntPtr(hwnd), IntPtr.Zero, x, y, 0, 0, SwpNoSize))
        {
            throw new LingoException("移动窗口失败。");
        }
    }

    public static void ResizeWindow(long hwnd, int width, int height)
    {
        if (!SetWindowPos(new IntPtr(hwnd), IntPtr.Zero, 0, 0, width, height, SwpNoMove))
        {
            throw new LingoException("调整窗口大小失败。");
        }
    }

    public static int? Launch(string target, string? arguments, string? workingDirectory)
    {
        string resolvedTarget = ResolveLaunchTarget(target);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = resolvedTarget,
                Arguments = arguments ?? string.Empty,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? string.Empty : workingDirectory,
                UseShellExecute = true,
            };
            using Process? process = Process.Start(psi);
            Thread.Sleep(250);
            return process?.Id;
        }
        catch (Win32Exception ex)
        {
            string hint = string.Equals(resolvedTarget, target, StringComparison.Ordinal) &&
                          !Path.IsPathRooted(resolvedTarget) && !resolvedTarget.Contains('\\') &&
                          !resolvedTarget.Contains('/')
                ? "。请确认程序已安装并已加入 PATH，或在 target 中使用完整路径（例如从开始菜单快捷方式属性查看）"
                : string.Empty;
            throw new LingoException($"启动失败：{ex.Message}{hint}");
        }
        catch (Exception ex)
        {
            throw new LingoException($"启动失败：{ex.Message}");
        }
    }

    /// <summary>
    /// Resolves bare executable names such as <c>winword.exe</c> through Windows App Paths,
    /// PATH and the Windows directory before falling back to ShellExecute.
    /// </summary>
    public static string ResolveLaunchTarget(string target)
    {
        string trimmed = (target ?? string.Empty).Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            return trimmed;
        }

        if (Path.IsPathRooted(trimmed) ||
            trimmed.Contains('\\') ||
            trimmed.Contains('/') ||
            trimmed.Contains(':'))
        {
            return trimmed;
        }

        string? appPath = TryResolveAppPath(trimmed);
        if (!string.IsNullOrWhiteSpace(appPath) && File.Exists(appPath))
        {
            return appPath;
        }

        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            appPath = TryResolveAppPath(trimmed + ".exe");
            if (!string.IsNullOrWhiteSpace(appPath) && File.Exists(appPath))
            {
                return appPath;
            }
        }

        string? pathMatch = TryResolveFromPath(trimmed);
        if (pathMatch is not null)
        {
            return pathMatch;
        }

        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            pathMatch = TryResolveFromPath(trimmed + ".exe");
            if (pathMatch is not null)
            {
                return pathMatch;
            }
        }

        return trimmed;
    }

    private static string? TryResolveAppPath(string fileName)
    {
        string[] subKeys =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + fileName,
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\" + fileName,
        };
        RegistryKey[] roots = { Registry.LocalMachine, Registry.CurrentUser };
        foreach (RegistryKey root in roots)
        {
            foreach (string subKey in subKeys)
            {
                try
                {
                    using RegistryKey? key = root.OpenSubKey(subKey);
                    if (key is null)
                    {
                        continue;
                    }

                    string? value = key.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        string candidate = value.Trim().Trim('"');
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }

                    string? directory = key.GetValue("Path") as string;
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        string candidate = Path.Combine(directory.Trim().Trim('"'), fileName);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
                catch
                {
                    // Registry lookup is best-effort.
                }
            }
        }

        return null;
    }

    private static string? TryResolveFromPath(string fileName)
    {
        var directories = new List<string>();
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            directories.AddRange(pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        string systemDirectory = Environment.SystemDirectory;
        if (!string.IsNullOrWhiteSpace(systemDirectory))
        {
            directories.Add(systemDirectory);
        }

        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windowsDirectory))
        {
            directories.Add(windowsDirectory);
        }

        foreach (string directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }

    private static WindowMatchInfo DescribeWindow(IntPtr hwnd, bool foreground)
    {
        GetWindowThreadProcessId(hwnd, out uint procId);
        string procName = string.Empty;
        try
        {
            procName = Process.GetProcessById((int)procId).ProcessName;
        }
        catch
        {
            // ignore
        }

        var titleBuilder = new StringBuilder(512);
        GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity);
        var classBuilder = new StringBuilder(256);
        GetClassName(hwnd, classBuilder, classBuilder.Capacity);
        GetWindowRect(hwnd, out Rect rect);
        return new WindowMatchInfo
        {
            Hwnd = hwnd.ToInt64(),
            ProcessId = (int)procId,
            ProcessName = procName,
            Title = titleBuilder.ToString(),
            ClassName = classBuilder.ToString(),
            Visible = IsWindowVisible(hwnd),
            X = rect.Left,
            Y = rect.Top,
            Width = rect.Right - rect.Left,
            Height = rect.Bottom - rect.Top,
            Foreground = foreground,
        };
    }

    private static bool IsHelperWindowClass(string className)
    {
        return className.IndexOf("MessageWindow", StringComparison.OrdinalIgnoreCase) >= 0 ||
            className.IndexOf("TrayIcon", StringComparison.OrdinalIgnoreCase) >= 0 ||
            className.IndexOf("IME", StringComparison.OrdinalIgnoreCase) >= 0 ||
            className.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
            className.IndexOf("Chrome_WidgetWin_0", StringComparison.OrdinalIgnoreCase) >= 0 ||
            className.Equals("DisplayICC_SystemMessageWindow", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeProcess(string? process)
    {
        if (string.IsNullOrWhiteSpace(process))
        {
            return null;
        }

        string value = process.Trim();
        if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^4];
        }

        return value;
    }

    // ---------------------------------------------------------------------
    // Clipboard
    // ---------------------------------------------------------------------

    public static void SetClipboardText(string text)
    {
        WithClipboardOpen(() =>
        {
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            IntPtr hGlobal = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)bytes.Length);
            if (hGlobal == IntPtr.Zero)
            {
                throw new LingoException("分配剪贴板内存失败。");
            }

            try
            {
                IntPtr ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    throw new LingoException("锁定剪贴板内存失败。");
                }

                try
                {
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                EmptyClipboard();
                if (SetClipboardData(CfUnicodeText, hGlobal) == IntPtr.Zero)
                {
                    throw new LingoException("设置剪贴板文本失败。");
                }

                hGlobal = IntPtr.Zero;
            }
            finally
            {
                if (hGlobal != IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                }
            }
        });
    }

    public static void SetClipboardFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            throw new LingoException("剪贴板文件列表不能为空。");
        }

        var normalized = new List<string>();
        foreach (string path in paths)
        {
            string full = Path.GetFullPath(path.Trim().Trim('"'));
            if (!File.Exists(full) && !Directory.Exists(full))
            {
                throw new LingoException($"文件不存在：{full}");
            }

            normalized.Add(full);
        }

        EnsureDpiAwareness();
        WithClipboardOpen(() =>
        {
            var sb = new StringBuilder();
            foreach (string path in normalized)
            {
                sb.Append(path);
                sb.Append('\0');
            }

            sb.Append('\0');
            byte[] pathBytes = Encoding.Unicode.GetBytes(sb.ToString());
            int headerSize = Marshal.SizeOf(typeof(DropFilesHeader));
            int totalSize = headerSize + pathBytes.Length;
            IntPtr hGlobal = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)totalSize);
            if (hGlobal == IntPtr.Zero)
            {
                throw new LingoException("分配剪贴板内存失败。");
            }

            try
            {
                IntPtr ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    throw new LingoException("锁定剪贴板内存失败。");
                }

                try
                {
                    var header = new DropFilesHeader
                    {
                        pFiles = (uint)headerSize,
                        ptX = 0,
                        ptY = 0,
                        fNC = 0,
                        fWide = 1,
                    };
                    Marshal.StructureToPtr(header, ptr, false);
                    Marshal.Copy(pathBytes, 0, IntPtr.Add(ptr, headerSize), pathBytes.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                EmptyClipboard();
                if (SetClipboardData(CfHDrop, hGlobal) == IntPtr.Zero)
                {
                    throw new LingoException("设置剪贴板文件列表失败。");
                }

                hGlobal = IntPtr.Zero;
            }
            finally
            {
                if (hGlobal != IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                }
            }
        });
    }

    public static ClipboardContent GetClipboardContent()
    {
        string text = string.Empty;
        var files = new List<string>();
        WithClipboardOpen(() =>
        {
            if (IsClipboardFormatAvailable(CfUnicodeText))
            {
                IntPtr handle = GetClipboardData(CfUnicodeText);
                if (handle != IntPtr.Zero)
                {
                    IntPtr ptr = GlobalLock(handle);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            text = Marshal.PtrToStringUni(ptr) ?? string.Empty;
                        }
                        finally
                        {
                            GlobalUnlock(handle);
                        }
                    }
                }
            }

            if (IsClipboardFormatAvailable(CfHDrop))
            {
                IntPtr handle = GetClipboardData(CfHDrop);
                if (handle != IntPtr.Zero)
                {
                    uint count = DragQueryFileW(handle, 0xFFFFFFFF, null, 0);
                    for (uint i = 0; i < count; i++)
                    {
                        uint len = DragQueryFileW(handle, i, null, 0);
                        var sb = new StringBuilder((int)len + 2);
                        if (DragQueryFileW(handle, i, sb, (uint)sb.Capacity) > 0)
                        {
                            files.Add(sb.ToString());
                        }
                    }
                }
            }
        });
        return new ClipboardContent { Text = text, Files = files };
    }

    public static void ClearClipboard()
    {
        WithClipboardOpen(() => EmptyClipboard());
    }

    private static void WithClipboardOpen(Action action)
    {
        EnsureDpiAwareness();
        bool opened = false;
        for (int i = 0; i < 8; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                opened = true;
                break;
            }

            Thread.Sleep(40);
        }

        if (!opened)
        {
            throw new LingoException("无法打开剪贴板（可能被其他程序占用）。");
        }

        try
        {
            action();
        }
        finally
        {
            CloseClipboard();
        }
    }
}

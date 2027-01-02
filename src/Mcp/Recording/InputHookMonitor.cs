using System.Runtime.InteropServices;
using System.Text;

namespace LingoMcp;

/// <summary>Input event raised by the low-level hook thread; the callback must be fast and non-blocking.</summary>
internal sealed class HookInputEvent
{
    public long TickMs { get; init; }
    public string Kind { get; init; } = string.Empty;
    public int X { get; init; }
    public int Y { get; init; }
    public string? Button { get; init; }
    public int? WheelDelta { get; init; }
    public bool? Horizontal { get; init; }
    public string? Key { get; init; }
    public int? VirtualKey { get; init; }
    public int? ScanCode { get; init; }
    public string? Text { get; init; }
    public string[]? Modifiers { get; init; }
    public bool IsModifier { get; init; }
}

/// <summary>
/// Installs WH_MOUSE_LL / WH_KEYBOARD_LL hooks on a dedicated message-loop thread and
/// forwards normalized input events to a callback. Injected input is skipped unless requested.
/// </summary>
internal sealed class InputHookMonitor : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_QUIT = 0x0012;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;

    private readonly Action<HookInputEvent> _callback;
    private readonly bool _captureInjected;
    private readonly bool _captureMouseMoves;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly LowLevelHookProc _mouseProc;
    private readonly LowLevelHookProc _keyboardProc;
    private readonly object _sync = new();

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private string? _startError;
    private bool _started;
    private bool _disposed;

    private bool _leftShift;
    private bool _rightShift;
    private bool _leftCtrl;
    private bool _rightCtrl;
    private bool _leftAlt;
    private bool _rightAlt;
    private bool _leftWin;
    private bool _rightWin;

    public InputHookMonitor(Action<HookInputEvent> callback, bool captureInjected, bool captureMouseMoves)
    {
        _callback = callback;
        _captureInjected = captureInjected;
        _captureMouseMoves = captureMouseMoves;
        _mouseProc = MouseHookProc;
        _keyboardProc = KeyboardHookProc;
    }

    /// <summary>Starts the hook thread and returns null on success or an error message on failure.</summary>
    public string? Start()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return "输入监听已释放。";
            }

            if (_started)
            {
                return "输入监听已启动。";
            }

            _started = true;
            _thread = new Thread(HookThreadProc)
            {
                IsBackground = true,
                Name = "LingoInputHooks",
            };
            _thread.Start();
        }

        if (!_ready.Wait(5000))
        {
            return "启动输入监听超时。";
        }

        return _startError;
    }

    public void Dispose()
    {
        Thread? thread;
        uint threadId;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            thread = _thread;
            threadId = _threadId;
        }

        try
        {
            if (threadId != 0)
            {
                PostThreadMessage(threadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            }
        }
        catch
        {
            // ignore shutdown races
        }

        try
        {
            if (thread is not null && thread.IsAlive && !thread.Join(3000))
            {
                // The hook thread normally exits immediately after WM_QUIT.
            }
        }
        catch
        {
            // ignore join failures during exit
        }

        _ready.Dispose();
    }

    private void HookThreadProc()
    {
        try
        {
            _threadId = GetCurrentThreadId();
            IntPtr module = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
            if (_mouseHook == IntPtr.Zero)
            {
                _startError = "安装鼠标钩子失败（Win32 错误 " + Marshal.GetLastWin32Error() + "）。";
                return;
            }

            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
            if (_keyboardHook == IntPtr.Zero)
            {
                _startError = "安装键盘钩子失败（Win32 错误 " + Marshal.GetLastWin32Error() + "）。";
                return;
            }

            _ready.Set();
            while (GetMessage(out MSG message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex)
        {
            _startError ??= "输入钩子线程异常：" + ex.Message;
            try
            {
                _ready.Set();
            }
            catch
            {
                // ignore
            }
        }
        finally
        {
            IntPtr mouseHook = Interlocked.Exchange(ref _mouseHook, IntPtr.Zero);
            if (mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(mouseHook);
            }

            IntPtr keyboardHook = Interlocked.Exchange(ref _keyboardHook, IntPtr.Zero);
            if (keyboardHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(keyboardHook);
            }

            _threadId = 0;
            try
            {
                _ready.Set();
            }
            catch
            {
                // ignore disposal races
            }
        }
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                MSLLHOOKSTRUCT info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                uint flags = info.flags;
                bool injected = (flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;
                if (!injected || _captureInjected)
                {
                    HandleMouse((int)wParam.ToInt64(), info);
                }
            }
            catch
            {
                // Never let callback exceptions propagate through the native hook chain.
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void HandleMouse(int message, MSLLHOOKSTRUCT info)
    {
        string? kind = null;
        string? button = null;
        int? wheelDelta = null;
        bool? horizontal = null;
        switch (message)
        {
            case WM_MOUSEMOVE:
                if (!_captureMouseMoves)
                {
                    return;
                }

                kind = "mouse.move";
                break;
            case WM_LBUTTONDOWN:
                kind = "mouse.down";
                button = "left";
                break;
            case WM_LBUTTONUP:
                kind = "mouse.up";
                button = "left";
                break;
            case WM_RBUTTONDOWN:
                kind = "mouse.down";
                button = "right";
                break;
            case WM_RBUTTONUP:
                kind = "mouse.up";
                button = "right";
                break;
            case WM_MBUTTONDOWN:
                kind = "mouse.down";
                button = "middle";
                break;
            case WM_MBUTTONUP:
                kind = "mouse.up";
                button = "middle";
                break;
            case WM_XBUTTONDOWN:
                kind = "mouse.down";
                button = ((info.mouseData >> 16) & 0xFFFF) == 1 ? "x1" : "x2";
                break;
            case WM_XBUTTONUP:
                kind = "mouse.up";
                button = ((info.mouseData >> 16) & 0xFFFF) == 1 ? "x1" : "x2";
                break;
            case WM_MOUSEWHEEL:
                kind = "mouse.wheel";
                wheelDelta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                horizontal = false;
                break;
            case WM_MOUSEHWHEEL:
                kind = "mouse.wheel";
                wheelDelta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                horizontal = true;
                break;
            default:
                return;
        }

        _callback(new HookInputEvent
        {
            TickMs = Environment.TickCount64,
            Kind = kind,
            X = info.pt.X,
            Y = info.pt.Y,
            Button = button,
            WheelDelta = wheelDelta,
            Horizontal = horizontal,
            Modifiers = CurrentModifiers(),
        });
    }

    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                KBDLLHOOKSTRUCT info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                uint flags = info.flags;
                bool injected = (flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
                if (!injected || _captureInjected)
                {
                    int message = (int)wParam.ToInt64();
                    bool isDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                    bool isUp = message is WM_KEYUP or WM_SYSKEYUP;
                    if (isDown || isUp)
                    {
                        HandleKeyboard((int)info.vkCode, (int)info.scanCode, isDown);
                    }
                }
            }
            catch
            {
                // Never let callback exceptions propagate through the native hook chain.
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void HandleKeyboard(int vk, int scanCode, bool isDown)
    {
        bool isModifier = IsModifierKey(vk);
        if (isModifier)
        {
            UpdateModifierState(vk, isDown);
        }

        string[] modifiers = CurrentModifiers();
        string? text = null;
        if (isDown && !isModifier && !CtrlDown && !AltDown)
        {
            text = TranslateToText(vk, scanCode);
        }

        GetCursorPos(out POINT point);
        _callback(new HookInputEvent
        {
            TickMs = Environment.TickCount64,
            Kind = isDown ? "key.down" : "key.up",
            X = point.X,
            Y = point.Y,
            Key = KeyName(vk),
            VirtualKey = vk,
            ScanCode = scanCode,
            Text = text,
            Modifiers = modifiers,
            IsModifier = isModifier,
        });
    }

    private bool ShiftDown => _leftShift || _rightShift;
    private bool CtrlDown => _leftCtrl || _rightCtrl;
    private bool AltDown => _leftAlt || _rightAlt;
    private bool WinDown => _leftWin || _rightWin;

    private void UpdateModifierState(int vk, bool down)
    {
        switch (vk)
        {
            case 0xA0:
                _leftShift = down;
                break;
            case 0xA1:
                _rightShift = down;
                break;
            case 0x10:
                _leftShift = down;
                _rightShift = down;
                break;
            case 0xA2:
                _leftCtrl = down;
                break;
            case 0xA3:
                _rightCtrl = down;
                break;
            case 0x11:
                _leftCtrl = down;
                _rightCtrl = down;
                break;
            case 0xA4:
                _leftAlt = down;
                break;
            case 0xA5:
                _rightAlt = down;
                break;
            case 0x12:
                _leftAlt = down;
                _rightAlt = down;
                break;
            case 0x5B:
                _leftWin = down;
                break;
            case 0x5C:
                _rightWin = down;
                break;
        }
    }

    private string[] CurrentModifiers()
    {
        var list = new List<string>(4);
        if (CtrlDown) list.Add("ctrl");
        if (ShiftDown) list.Add("shift");
        if (AltDown) list.Add("alt");
        if (WinDown) list.Add("win");
        return list.ToArray();
    }

    private string? TranslateToText(int vk, int scanCode)
    {
        byte[] state = new byte[256];
        GetKeyboardState(state);
        ApplyKeyState(state, 0x10, ShiftDown);
        ApplyKeyState(state, 0xA0, _leftShift);
        ApplyKeyState(state, 0xA1, _rightShift);
        ApplyKeyState(state, 0x11, CtrlDown);
        ApplyKeyState(state, 0xA2, _leftCtrl);
        ApplyKeyState(state, 0xA3, _rightCtrl);
        ApplyKeyState(state, 0x12, AltDown);
        ApplyKeyState(state, 0xA4, _leftAlt);
        ApplyKeyState(state, 0xA5, _rightAlt);

        IntPtr foreground = GetForegroundWindow();
        uint threadId = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        IntPtr layout = GetKeyboardLayout(threadId);
        if (layout == IntPtr.Zero)
        {
            layout = GetKeyboardLayout(0);
        }

        var buffer = new StringBuilder(8);
        int count = ToUnicodeEx((uint)vk, (uint)scanCode, state, buffer, buffer.Capacity, 0, layout);
        if (count <= 0)
        {
            return null;
        }

        var printable = new StringBuilder(count);
        foreach (char ch in buffer.ToString())
        {
            if (!char.IsControl(ch))
            {
                printable.Append(ch);
            }
        }

        return printable.Length > 0 ? printable.ToString() : null;
    }

    private static void ApplyKeyState(byte[] state, int index, bool down)
    {
        if (index < 0 || index >= state.Length)
        {
            return;
        }

        state[index] = down ? (byte)(state[index] | 0x80) : (byte)(state[index] & 0x7F);
    }

    private static bool IsModifierKey(int vk)
    {
        return vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;
    }

    private static string KeyName(int vk)
    {
        if (vk is >= 0x30 and <= 0x39)
        {
            return ((char)vk).ToString();
        }

        if (vk is >= 0x41 and <= 0x5A)
        {
            return ((char)vk).ToString();
        }

        if (vk is >= 0x60 and <= 0x69)
        {
            return "NumPad" + (vk - 0x60);
        }

        if (vk is >= 0x70 and <= 0x87)
        {
            return "F" + (vk - 0x6F);
        }

        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x1B => "Escape",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "PrintScreen",
            0x2D => "Insert",
            0x2E => "Delete",
            0x5B => "Win",
            0x5C => "Win",
            0x5D => "Apps",
            0x90 => "NumLock",
            0x91 => "ScrollLock",
            0x10 or 0xA0 or 0xA1 => "Shift",
            0x11 or 0xA2 or 0xA3 => "Ctrl",
            0x12 or 0xA4 or 0xA5 => "Alt",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            0x6A => "NumPad*",
            0x6B => "NumPad+",
            0x6D => "NumPad-",
            0x6E => "NumPad.",
            0x6F => "NumPad/",
            _ => "VK_0x" + vk.ToString("X2"),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] lpKeyState);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(
        uint wVirtKey, uint wScanCode, byte[] lpKeyState, StringBuilder pwszBuff,
        int cchBuff, uint wFlags, IntPtr dwhkl);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}

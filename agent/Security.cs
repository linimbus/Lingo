using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace LingoAgent;

/// <summary>Windows DPAPI current-user encryption for API keys and MCP tokens at rest.</summary>
public static class SecretProtector
{
    private const string Prefix = "enc:";
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, IntPtr optionalEntropy, IntPtr reserved,
        IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, IntPtr optionalEntropy, IntPtr reserved,
        IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static string Protect(string? plainText)
    {
        string value = plainText ?? string.Empty;
        if (value.Length == 0 || value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return value;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(value);
        IntPtr inputPtr = IntPtr.Zero;
        DataBlob output = default;
        try
        {
            inputPtr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, inputPtr, bytes.Length);
            var input = new DataBlob { Size = bytes.Length, Data = inputPtr };
            if (!CryptProtectData(ref input, "LingoAgent.Secret", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                throw new InvalidOperationException("DPAPI 加密失败：Win32 错误 " + Marshal.GetLastWin32Error());
            }

            byte[] encrypted = new byte[output.Size];
            Marshal.Copy(output.Data, encrypted, 0, output.Size);
            return Prefix + Convert.ToBase64String(encrypted);
        }
        catch
        {
            // Never fall back to writing plaintext; keep empty string on protection failure.
            return string.Empty;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }
        }
    }

    public static string Unprotect(string? storedValue)
    {
        string value = storedValue ?? string.Empty;
        if (value.Length == 0 || !value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return value; // plaintext legacy value
        }

        DataBlob output = default;
        try
        {
            byte[] encrypted = Convert.FromBase64String(value[Prefix.Length..]);
            IntPtr inputPtr = Marshal.AllocHGlobal(encrypted.Length);
            try
            {
                Marshal.Copy(encrypted, 0, inputPtr, encrypted.Length);
                var input = new DataBlob { Size = encrypted.Length, Data = inputPtr };
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        0, out output))
                {
                    return string.Empty;
                }

                byte[] plain = new byte[output.Size];
                Marshal.Copy(output.Data, plain, 0, output.Size);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Marshal.FreeHGlobal(inputPtr);
            }
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }
        }
    }

    public static bool IsProtected(string? value)
    {
        return !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);
    }
}

/// <summary>Detects lock screen / secure desktop more reliably than foreground process alone.</summary>
public static class DesktopLockDetector
{
    private const uint DesktopSwitchDesktop = 0x0100;
    private const uint DesktopReadObjects = 0x0001;
    private const int UoiName = 2;
    private const int WtsSessionInfoEx = 25;
    private const int WtsSessionStateLock = 0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(
        IntPtr handle, int index, StringBuilder info, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    public static bool IsLocked()
    {
        bool? wtsLocked = QueryWtsLocked();
        if (wtsLocked.HasValue)
        {
            return wtsLocked.Value;
        }

        try
        {
            IntPtr desktop = OpenInputDesktop(0, false, DesktopReadObjects | DesktopSwitchDesktop);
            if (desktop != IntPtr.Zero)
            {
                try
                {
                    var buffer = new StringBuilder(256);
                    if (GetUserObjectInformation(desktop, UoiName, buffer, buffer.Capacity * 2, out _))
                    {
                        string name = buffer.ToString();
                        if (name.Equals("Winlogon", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("LockApp", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                finally
                {
                    CloseDesktop(desktop);
                }
            }
        }
        catch
        {
            // continue with fallback
        }

        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fg, out uint pid);
                using Process process = Process.GetProcessById((int)pid);
                if (process.ProcessName.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                    process.ProcessName.Equals("LogonUI", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // ignore process lookup failures
        }

        return false;
    }

    private static bool? QueryWtsLocked()
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, -1, WtsSessionInfoEx, out buffer, out int bytes) ||
                buffer == IntPtr.Zero ||
                bytes < 16)
            {
                return null;
            }

            int level = Marshal.ReadInt32(buffer, 0);
            if (level != 1)
            {
                return null;
            }

            int flags = Marshal.ReadInt32(buffer, 12);
            // WTS_SESSIONSTATE_LOCK = 0, WTS_SESSIONSTATE_UNLOCK = 1
            return flags == WtsSessionStateLock;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WTSFreeMemory(buffer);
            }
        }
    }
}

/// <summary>Heuristic policy that flags destructive or sensitive actions for explicit user confirmation.</summary>
public static class SensitiveActionPolicy
{
    private static readonly Regex KeywordPattern = new(
        @"删除|清空|格式化|卸载|提交|支付|付款|购买|下单|关闭窗口|关闭程序|退出程序|退出应用|清空回收站|重置|delete|remove|submit|pay\b|purchase|close\s+(?:window|app|application)|uninstall|format\b|shutdown",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? Detect(AgentDecision decision, string chainJson)
    {
        var parts = new List<string>
        {
            decision.Thought,
            decision.Expected,
            decision.Message,
            chainJson,
        };
        string combined = string.Join("\n", parts);
        Match match = KeywordPattern.Match(combined);
        if (match.Success)
        {
            return $"检测到敏感关键词“{match.Value}”";
        }

        if (chainContainsCloseAction(chainJson))
        {
            return "包含关闭窗口动作 close";
        }

        string? fileRisk = DetectSensitiveFileAction(chainJson);
        if (fileRisk is not null)
        {
            return fileRisk;
        }

        return null;
    }

    private static string? DetectSensitiveFileAction(string chainJson)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(chainJson)?["steps"] is not
                System.Text.Json.Nodes.JsonArray steps)
            {
                return null;
            }

            foreach (System.Text.Json.Nodes.JsonNode? node in steps)
            {
                if (node is not System.Text.Json.Nodes.JsonObject step ||
                    !string.Equals(step["action"]?.GetValue<string>(), "file", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string operation = (step["operation"]?.GetValue<string>() ?? string.Empty)
                    .Trim().ToLowerInvariant();
                if (operation == "delete")
                {
                    return "包含删除文件/目录动作 file.delete";
                }

                if (operation == "rename")
                {
                    return "包含重命名/移动文件动作 file.rename";
                }

                if (operation == "write")
                {
                    string mode = (step["mode"]?.GetValue<string>() ?? "create").Trim().ToLowerInvariant();
                    if (mode is "overwrite" or "append")
                    {
                        return $"包含修改文件动作 file.write({mode})";
                    }
                }
            }
        }
        catch
        {
            // ignore parse failures (validator handles malformed JSON separately)
        }

        return null;
    }

    private static bool chainContainsCloseAction(string chainJson)
    {
        try
        {
            System.Text.Json.Nodes.JsonNode? node = System.Text.Json.Nodes.JsonNode.Parse(chainJson);
            if (node?["steps"] is System.Text.Json.Nodes.JsonArray steps)
            {
                foreach (System.Text.Json.Nodes.JsonNode? step in steps)
                {
                    if (step is System.Text.Json.Nodes.JsonObject obj &&
                        string.Equals(obj["action"]?.GetValue<string>(), "close", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // ignore parse failures (validator handles malformed JSON separately)
        }

        return false;
    }
}

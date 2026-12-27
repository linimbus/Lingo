using System.IO;
using System.Text;
using LingoControl.App;

namespace LingoMcp;

/// <summary>Minimal thread-safe daily file logger for long-running MCP service diagnostics.</summary>
public static class McpLog
{
    private static readonly object Sync = new();

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(AppPaths.LogsDirectory);
                string file = Path.Combine(AppPaths.LogsDirectory, $"mcp-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(
                    file,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
        }
        catch
        {
            // Logging must never break the server.
        }
    }
}

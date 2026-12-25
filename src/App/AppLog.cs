using System.Text;

namespace LingoControl.App;

public sealed record LogEntry(DateTime Timestamp, string Level, string Category, string Message)
{
    public string FormatLine()
    {
        return $"{Timestamp:HH:mm:ss.fff} [{Level}] [{Category}] {Message}";
    }
}

/// <summary>Small thread-safe in-memory + daily-file logger. Never log tokens or passwords.</summary>
public sealed class AppLog
{
    private const int MaxRecent = 600;
    private readonly object _sync = new();
    private readonly LinkedList<LogEntry> _recent = new();
    private long _version;
    private bool _fileErrorReported;

    public long Version => Interlocked.Read(ref _version);

    public event Action<LogEntry>? Added;

    public void Info(string category, string message) => Write("INFO", category, message);

    public void Warn(string category, string message) => Write("WARN", category, message);

    public void Error(string category, string message) => Write("ERROR", category, message);

    private void Write(string level, string category, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, category, message ?? string.Empty);
        lock (_sync)
        {
            _recent.AddLast(entry);
            while (_recent.Count > MaxRecent)
            {
                _recent.RemoveFirst();
            }

            Interlocked.Increment(ref _version);

            try
            {
                Directory.CreateDirectory(AppPaths.LogsDirectory);
                string file = Path.Combine(AppPaths.LogsDirectory, $"app-{entry.Timestamp:yyyyMMdd}.log");
                File.AppendAllText(
                    file,
                    $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{entry.Level}] [{entry.Category}] {entry.Message}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch
            {
                _fileErrorReported = true;
                // Logging must never throw into callers.
            }
        }

        try
        {
            Added?.Invoke(entry);
        }
        catch
        {
            // ignore subscriber failures
        }
    }

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_sync)
        {
            return _recent.ToArray();
        }
    }

    public string CopyAllText()
    {
        IReadOnlyList<LogEntry> entries = Snapshot();
        var sb = new StringBuilder();
        foreach (LogEntry e in entries)
        {
            sb.AppendLine($"{e.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{e.Level}] [{e.Category}] {e.Message}");
        }

        return sb.ToString();
    }

    public bool HadFileError => _fileErrorReported;
}

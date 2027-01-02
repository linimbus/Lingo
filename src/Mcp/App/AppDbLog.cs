using System.Globalization;
using LingoControl.App;
using Microsoft.Data.Sqlite;

namespace LingoMcp;

internal sealed record DbLogRow(long Id, DateTime LoggedAt, string Level, string Category, string Message, string? Detail);

/// <summary>
/// Persisted application history log (lingo.db table app_logs). Never throws into callers.
/// Categories: chain (动作链执行), task (定时任务), recording (操作记录), system (系统).
/// Records older than the retention window (default 30 days) are removed by <see cref="CleanupExpired"/>.
/// </summary>
internal static class AppDbLog
{
    private const int MaxMessageLength = 4000;
    private static Func<string>? _databasePathProvider;

    public static void Configure(Func<string> databasePathProvider)
    {
        _databasePathProvider = databasePathProvider;
    }

    public static void Info(string category, string message, string? detail = null) =>
        Write("INFO", category, message, detail);

    public static void Warn(string category, string message, string? detail = null) =>
        Write("WARN", category, message, detail);

    public static void Error(string category, string message, string? detail = null) =>
        Write("ERROR", category, message, detail);

    public static void Write(string level, string category, string message, string? detail = null)
    {
        try
        {
            string? databasePath = ResolveDatabasePath();
            if (string.IsNullOrWhiteSpace(databasePath))
            {
                return;
            }

            DateTime now = DateTime.Now;
            using SqliteConnection connection = LingoDatabase.Open(databasePath);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO app_logs (logged_at, timestamp_ms, level, category, message, detail)
                VALUES ($logged_at, $timestamp_ms, $level, $category, $message, $detail);
                """;
            command.Parameters.AddWithValue("$logged_at", now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$timestamp_ms", ToUnixMs(now));
            command.Parameters.AddWithValue("$level", level);
            command.Parameters.AddWithValue("$category", category);
            command.Parameters.AddWithValue("$message", Truncate(message));
            command.Parameters.AddWithValue("$detail", detail is null ? DBNull.Value : Truncate(detail));
            command.ExecuteNonQuery();
        }
        catch
        {
            // History logging must never break the caller.
        }
    }

    public static (int Total, List<DbLogRow> Rows) Query(
        string databasePath,
        long? fromMs,
        long? toMs,
        string? keyword,
        string? level,
        string? category,
        int limit,
        int offset)
    {
        var conditions = new List<string>();
        var parameters = new List<(string Name, object Value)>();
        if (fromMs is long from)
        {
            conditions.Add("timestamp_ms >= $from_ms");
            parameters.Add(("$from_ms", from));
        }

        if (toMs is long to)
        {
            conditions.Add("timestamp_ms <= $to_ms");
            parameters.Add(("$to_ms", to));
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            conditions.Add("(message LIKE $keyword OR detail LIKE $keyword OR category LIKE $keyword)");
            parameters.Add(("$keyword", "%" + keyword.Trim() + "%"));
        }

        if (!string.IsNullOrWhiteSpace(level) && !level.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            conditions.Add("level = $level");
            parameters.Add(("$level", level.ToUpperInvariant()));
        }

        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            conditions.Add("category = $category");
            parameters.Add(("$category", category.ToLowerInvariant()));
        }

        string where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : string.Empty;
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        int total;
        using (SqliteCommand totalCommand = connection.CreateCommand())
        {
            totalCommand.CommandText = "SELECT COUNT(*) FROM app_logs " + where + ";";
            foreach ((string name, object value) in parameters)
            {
                totalCommand.Parameters.AddWithValue(name, value);
            }

            total = Convert.ToInt32(totalCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var rows = new List<DbLogRow>();
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT log_id, logged_at, level, category, message, detail FROM app_logs " +
                where + " ORDER BY timestamp_ms DESC, log_id DESC LIMIT $limit OFFSET $offset;";
            foreach ((string name, object value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                DateTime loggedAt = DateTime.TryParseExact(
                    reader.GetString(1), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime parsed)
                    ? parsed
                    : DateTime.MinValue;
                rows.Add(new DbLogRow(
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    loggedAt,
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }

        return (total, rows);
    }

    /// <summary>Deletes logs older than the retention window and returns the number of removed rows.</summary>
    public static int CleanupExpired(string databasePath, int retentionDays)
    {
        if (retentionDays <= 0)
        {
            return 0;
        }

        long cutoffMs = ToUnixMs(DateTime.Now.AddDays(-retentionDays));
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM app_logs WHERE timestamp_ms < $cutoff_ms;";
        command.Parameters.AddWithValue("$cutoff_ms", cutoffMs);
        return command.ExecuteNonQuery();
    }

    private static string? ResolveDatabasePath()
    {
        Func<string>? provider = _databasePathProvider;
        if (provider is null)
        {
            return null;
        }

        try
        {
            string directory = provider();
            return string.IsNullOrWhiteSpace(directory)
                ? null
                : LingoDatabase.GetDatabasePath(directory);
        }
        catch
        {
            return null;
        }
    }

    private static long ToUnixMs(DateTime time)
    {
        return (long)(time - new DateTime(1970, 1, 1)).TotalMilliseconds;
    }

    private static string Truncate(string? text)
    {
        string value = text ?? string.Empty;
        return value.Length <= MaxMessageLength ? value : value[..MaxMessageLength];
    }
}

using System.Globalization;
using System.Security.Cryptography;
using LingoControl.App;
using Microsoft.Data.Sqlite;

namespace LingoMcp;

internal sealed record ScheduledTaskRow
{
    public required string TaskId { get; init; }
    public required string Name { get; init; }
    public required string ChainId { get; init; }
    public string? ChainName { get; init; }
    public required string ScheduleType { get; init; }
    public int? DayOfWeek { get; init; }
    public int? DayOfMonth { get; init; }
    public required string TimeOfDay { get; init; }
    public bool Enabled { get; init; }
    public string? LastRunAt { get; init; }
    public string? LastRunStatus { get; init; }
    public string? NextRunAt { get; init; }
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
}

/// <summary>SQLite persistence for scheduled action-chain tasks (lingo.db table scheduled_tasks).</summary>
internal static class ScheduledTaskStore
{
    public static ScheduledTaskRow Create(
        string databasePath, string name, string chainId, string? chainName,
        string scheduleType, int? dayOfWeek, int? dayOfMonth, string timeOfDay, string? nextRunAt)
    {
        string id = "task_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" +
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO scheduled_tasks
                (task_id, name, chain_id, chain_name, schedule_type, day_of_week, day_of_month,
                 time_of_day, enabled, last_run_at, last_run_status, next_run_at, created_at, updated_at)
            VALUES
                ($task_id, $name, $chain_id, $chain_name, $schedule_type, $day_of_week, $day_of_month,
                 $time_of_day, 1, NULL, NULL, $next_run_at, $created_at, $updated_at);
            """;
        command.Parameters.AddWithValue("$task_id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$chain_id", chainId);
        command.Parameters.AddWithValue("$chain_name", (object?)chainName ?? DBNull.Value);
        command.Parameters.AddWithValue("$schedule_type", scheduleType);
        command.Parameters.AddWithValue("$day_of_week", (object?)dayOfWeek ?? DBNull.Value);
        command.Parameters.AddWithValue("$day_of_month", (object?)dayOfMonth ?? DBNull.Value);
        command.Parameters.AddWithValue("$time_of_day", timeOfDay);
        command.Parameters.AddWithValue("$next_run_at", (object?)nextRunAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$created_at", now);
        command.Parameters.AddWithValue("$updated_at", now);
        command.ExecuteNonQuery();
        return ReadRow(connection, id)!;
    }

    public static void Update(
        string databasePath, string taskId, string name, string chainId, string? chainName,
        string scheduleType, int? dayOfWeek, int? dayOfMonth, string timeOfDay, string? nextRunAt)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE scheduled_tasks
            SET name = $name, chain_id = $chain_id, chain_name = $chain_name, schedule_type = $schedule_type,
                day_of_week = $day_of_week, day_of_month = $day_of_month, time_of_day = $time_of_day,
                next_run_at = $next_run_at, updated_at = $updated_at
            WHERE task_id = $task_id;
            """;
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$chain_id", chainId);
        command.Parameters.AddWithValue("$chain_name", (object?)chainName ?? DBNull.Value);
        command.Parameters.AddWithValue("$schedule_type", scheduleType);
        command.Parameters.AddWithValue("$day_of_week", (object?)dayOfWeek ?? DBNull.Value);
        command.Parameters.AddWithValue("$day_of_month", (object?)dayOfMonth ?? DBNull.Value);
        command.Parameters.AddWithValue("$time_of_day", timeOfDay);
        command.Parameters.AddWithValue("$next_run_at", (object?)nextRunAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public static bool Delete(string databasePath, string taskId)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM scheduled_tasks WHERE task_id = $task_id;";
        command.Parameters.AddWithValue("$task_id", taskId);
        return command.ExecuteNonQuery() > 0;
    }

    public static void SetEnabled(string databasePath, string taskId, bool enabled, string? nextRunAt)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE scheduled_tasks
            SET enabled = $enabled, next_run_at = $next_run_at, updated_at = $updated_at
            WHERE task_id = $task_id;
            """;
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$next_run_at", (object?)nextRunAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public static void MarkRun(string databasePath, string taskId, string status, string? nextRunAt)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE scheduled_tasks
            SET last_run_at = $last_run_at, last_run_status = $last_run_status,
                next_run_at = $next_run_at, updated_at = $updated_at
            WHERE task_id = $task_id;
            """;
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$last_run_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$last_run_status", status);
        command.Parameters.AddWithValue("$next_run_at", (object?)nextRunAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public static List<ScheduledTaskRow> List(string databasePath)
    {
        var rows = new List<ScheduledTaskRow>();
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT task_id, name, chain_id, chain_name, schedule_type, day_of_week, day_of_month,
                   time_of_day, enabled, last_run_at, last_run_status, next_run_at, created_at, updated_at
            FROM scheduled_tasks
            ORDER BY created_at DESC, task_id DESC;
            """;
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(MapRow(reader));
        }

        return rows;
    }

    public static ScheduledTaskRow? Get(string databasePath, string taskId)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        return ReadRow(connection, taskId);
    }

    /// <summary>
    /// Computes the next run time in local time after <paramref name="from"/>.
    /// Monthly schedules whose day does not exist in a month are skipped to the next month that has it.
    /// Returns null when no future occurrence exists (invalid configuration).
    /// </summary>
    public static DateTime? ComputeNextRun(string scheduleType, int? dayOfWeek, int? dayOfMonth, string timeOfDay, DateTime from)
    {
        if (!TimeSpan.TryParseExact(timeOfDay, @"hh\:mm", CultureInfo.InvariantCulture, out TimeSpan time) ||
            time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))
        {
            return null;
        }

        DateTime candidate = from.Date + time;
        if (candidate <= from)
        {
            candidate = candidate.AddDays(1);
        }

        switch (scheduleType)
        {
            case "daily":
                return candidate;
            case "weekly":
                if (dayOfWeek is not int target || target < 0 || target > 6)
                {
                    return null;
                }

                int offset = ((target - (int)candidate.DayOfWeek) + 7) % 7;
                return candidate.AddDays(offset);
            case "monthly":
                if (dayOfMonth is not int day || day < 1 || day > 31)
                {
                    return null;
                }

                for (int monthOffset = 0; monthOffset < 48; monthOffset++)
                {
                    DateTime month = candidate.AddMonths(monthOffset);
                    int firstDayOffset = (day - 1) - (month.Day - 1);
                    DateTime attempt = new(month.Year, month.Month, 1, time.Hours, time.Minutes, 0, month.Kind);
                    if (day <= DateTime.DaysInMonth(attempt.Year, attempt.Month))
                    {
                        DateTime result = attempt.AddDays(day - 1);
                        if (result > from)
                        {
                            return result;
                        }
                    }
                }

                return null;
            default:
                return null;
        }
    }

    private static ScheduledTaskRow? ReadRow(SqliteConnection connection, string taskId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT task_id, name, chain_id, chain_name, schedule_type, day_of_week, day_of_month,
                   time_of_day, enabled, last_run_at, last_run_status, next_run_at, created_at, updated_at
            FROM scheduled_tasks
            WHERE task_id = $task_id;
            """;
        command.Parameters.AddWithValue("$task_id", taskId);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? MapRow(reader) : null;
    }

    private static ScheduledTaskRow MapRow(SqliteDataReader reader)
    {
        return new ScheduledTaskRow
        {
            TaskId = reader.GetString(0),
            Name = reader.GetString(1),
            ChainId = reader.GetString(2),
            ChainName = reader.IsDBNull(3) ? null : reader.GetString(3),
            ScheduleType = reader.GetString(4),
            DayOfWeek = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
            DayOfMonth = reader.IsDBNull(6) ? null : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
            TimeOfDay = reader.GetString(7),
            Enabled = Convert.ToInt64(reader.GetValue(8), CultureInfo.InvariantCulture) != 0,
            LastRunAt = reader.IsDBNull(9) ? null : reader.GetString(9),
            LastRunStatus = reader.IsDBNull(10) ? null : reader.GetString(10),
            NextRunAt = reader.IsDBNull(11) ? null : reader.GetString(11),
            CreatedAt = reader.GetString(12),
            UpdatedAt = reader.GetString(13),
        };
    }
}

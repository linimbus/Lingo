using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LingoControl.App;

/// <summary>Which recognition cache table an operation targets.</summary>
public enum LingoCacheKind
{
    Element,
    Ocr,
}

/// <summary>
/// Shared SQLite storage for Lingo MCP data: application settings, MCP configuration and
/// OCR/element detection caches. Legacy JSON files are imported once when their row is missing
/// and are no longer written.
/// </summary>
public static class LingoDatabase
{
    public const string DatabaseFileName = "lingo.db";

    public const string SettingsTable = "app_settings";

    public const string McpConfigTable = "mcp_config";

    private static readonly ConcurrentDictionary<string, byte> Initialized = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object InitSync = new();

    public static string GetDatabasePath(string directory)
    {
        return Path.Combine(Path.GetFullPath(directory), DatabaseFileName);
    }

    /// <summary>Opens (and creates when needed) a SQLite connection with schema initialisation.</summary>
    public static SqliteConnection Open(string databasePath)
    {
        string fullPath = Path.GetFullPath(databasePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        try
        {
            using (SqliteCommand pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
                pragma.ExecuteNonQuery();
            }

            EnsureInitialized(connection, fullPath);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void EnsureInitialized(SqliteConnection connection, string fullPath)
    {
        if (Initialized.ContainsKey(fullPath))
        {
            return;
        }

        lock (InitSync)
        {
            if (Initialized.ContainsKey(fullPath))
            {
                return;
            }

            using (SqliteCommand wal = connection.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode = WAL;";
                wal.ExecuteScalar();
            }

            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS app_settings (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS mcp_config (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS element_cache (
                    cache_key TEXT PRIMARY KEY,
                    created_utc TEXT NOT NULL,
                    payload TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_element_cache_created ON element_cache (created_utc);
                CREATE TABLE IF NOT EXISTS ocr_cache (
                    cache_key TEXT PRIMARY KEY,
                    created_utc TEXT NOT NULL,
                    payload TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_ocr_cache_created ON ocr_cache (created_utc);
                CREATE TABLE IF NOT EXISTS scheduled_tasks (
                    task_id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    chain_id TEXT NOT NULL,
                    chain_name TEXT,
                    schedule_type TEXT NOT NULL,
                    day_of_week INTEGER,
                    day_of_month INTEGER,
                    time_of_day TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    last_run_at TEXT,
                    last_run_status TEXT,
                    next_run_at TEXT,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_scheduled_tasks_next ON scheduled_tasks (next_run_at);
                CREATE TABLE IF NOT EXISTS app_logs (
                    log_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    logged_at TEXT NOT NULL,
                    timestamp_ms INTEGER NOT NULL,
                    level TEXT NOT NULL,
                    category TEXT NOT NULL,
                    message TEXT NOT NULL,
                    detail TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_app_logs_time ON app_logs (timestamp_ms);
                CREATE INDEX IF NOT EXISTS ix_app_logs_category ON app_logs (category, timestamp_ms);
                CREATE TABLE IF NOT EXISTS recording_sessions (
                    session_id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    status TEXT NOT NULL,
                    started_at TEXT NOT NULL,
                    stopped_at TEXT,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    event_count INTEGER NOT NULL DEFAULT 0,
                    action_count INTEGER NOT NULL DEFAULT 0,
                    frame_count INTEGER NOT NULL DEFAULT 0,
                    stop_reason TEXT,
                    summary_json TEXT,
                    record_json TEXT,
                    error TEXT,
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_recording_sessions_started ON recording_sessions (started_at DESC);
                CREATE TABLE IF NOT EXISTS recording_events (
                    session_id TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    data_json TEXT NOT NULL,
                    PRIMARY KEY (session_id, seq)
                );
                CREATE TABLE IF NOT EXISTS recording_frames (
                    session_id TEXT NOT NULL,
                    frame_id TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    time_ms INTEGER NOT NULL,
                    captured_at TEXT NOT NULL,
                    trigger TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    width INTEGER NOT NULL,
                    height INTEGER NOT NULL,
                    origin_x INTEGER NOT NULL,
                    origin_y INTEGER NOT NULL,
                    PRIMARY KEY (session_id, frame_id)
                );
                CREATE TABLE IF NOT EXISTS action_chains (
                    chain_id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    chain_json TEXT NOT NULL,
                    step_count INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_action_chains_created ON action_chains (created_at DESC);
                """;
            command.ExecuteNonQuery();
            Initialized[fullPath] = 0;
        }
    }

    private static void EnsureTableName(string table)
    {
        if (!string.Equals(table, SettingsTable, StringComparison.Ordinal) &&
            !string.Equals(table, McpConfigTable, StringComparison.Ordinal))
        {
            throw new ArgumentException("未知的数据表：" + table, nameof(table));
        }
    }

    /// <summary>Reads the JSON document of a singleton table (id = 1), or null when absent.</summary>
    public static string? ReadSingletonJson(string databasePath, string table)
    {
        EnsureTableName(table);
        using SqliteConnection connection = Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT json FROM {table} WHERE id = 1";
        object? result = command.ExecuteScalar();
        return result is string value ? value : null;
    }

    /// <summary>Inserts or updates the JSON document of a singleton table (id = 1).</summary>
    public static void WriteSingletonJson(string databasePath, string table, string json)
    {
        EnsureTableName(table);
        using SqliteConnection connection = Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            $"INSERT INTO {table} (id, json, updated_at) VALUES (1, $json, $updated) " +
            $"ON CONFLICT(id) DO UPDATE SET json = excluded.json, updated_at = excluded.updated_at";
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static string CacheTable(LingoCacheKind kind)
    {
        return kind == LingoCacheKind.Ocr ? "ocr_cache" : "element_cache";
    }

    public static string? TryReadCache(string databasePath, LingoCacheKind kind, string key)
    {
        using SqliteConnection connection = Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT payload FROM {CacheTable(kind)} WHERE cache_key = $key";
        command.Parameters.AddWithValue("$key", key);
        object? result = command.ExecuteScalar();
        return result is string payload ? payload : null;
    }

    public static void WriteCache(string databasePath, LingoCacheKind kind, string key, string payload)
    {
        using SqliteConnection connection = Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        string table = CacheTable(kind);
        command.CommandText =
            $"INSERT INTO {table} (cache_key, created_utc, payload) VALUES ($key, $created, $payload) " +
            "ON CONFLICT(cache_key) DO UPDATE SET created_utc = excluded.created_utc, payload = excluded.payload";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$payload", payload);
        command.ExecuteNonQuery();
    }

    public static void DeleteCache(string databasePath, LingoCacheKind kind, string key)
    {
        using SqliteConnection connection = Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {CacheTable(kind)} WHERE cache_key = $key";
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    /// <summary>Keeps the most recently written entries up to maxEntries and deletes the rest.</summary>
    public static void PruneCache(string databasePath, LingoCacheKind kind, int maxEntries)
    {
        int limit = Math.Max(1, maxEntries);
        using SqliteConnection connection = Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        string table = CacheTable(kind);
        command.CommandText =
            $"DELETE FROM {table} WHERE cache_key NOT IN (" +
            $"SELECT cache_key FROM {table} ORDER BY created_utc DESC, rowid DESC LIMIT $limit)";
        command.Parameters.AddWithValue("$limit", limit);
        command.ExecuteNonQuery();
    }
}

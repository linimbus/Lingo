using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LingoAgent;

/// <summary>Central SQLite database bootstrap, connection pragmas and schema migrations.</summary>
public static class AgentDatabase
{
    public const int CurrentSchemaVersion = 3;

    private static readonly ConcurrentDictionary<string, object> InitLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public static string DefaultPath => AgentPaths.DatabaseFile;

    public static string ResolvePath(string? databasePath)
    {
        return string.IsNullOrWhiteSpace(databasePath)
            ? DefaultPath
            : Path.GetFullPath(databasePath);
    }

    public static void EnsureInitialized(string databasePath)
    {
        string fullPath = Path.GetFullPath(databasePath);
        object gate = InitLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            using SqliteConnection connection = Open(fullPath);
            Migrate(connection);
        }
    }

    public static SqliteConnection Open(string databasePath)
    {
        string fullPath = Path.GetFullPath(databasePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();

        using SqliteCommand pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA journal_mode = WAL;
            """;
        pragma.ExecuteNonQuery();
        return connection;
    }

    public static string FormatDateTime(DateTime value)
    {
        return value.ToString("o", CultureInfo.InvariantCulture);
    }

    public static DateTime ParseDateTime(string? value, DateTime fallback)
    {
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
            ? parsed
            : fallback;
    }

    public static DateTime? ParseNullableDateTime(string? value)
    {
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
            ? parsed
            : null;
    }

    private static void Migrate(SqliteConnection connection)
    {
        using SqliteCommand versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        int version = Convert.ToInt32(versionCommand.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"数据库版本 {version} 高于当前应用支持的版本 {CurrentSchemaVersion}。");
        }

        if (version >= CurrentSchemaVersion)
        {
            return;
        }

        using SqliteTransaction transaction = connection.BeginTransaction();
        if (version < 1)
        {
            Execute(connection, transaction, """
                CREATE TABLE IF NOT EXISTS action_chains (
                    id TEXT PRIMARY KEY NOT NULL,
                    name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    summary TEXT NOT NULL DEFAULT '',
                    chain_json TEXT NOT NULL,
                    verified INTEGER NOT NULL DEFAULT 1,
                    usage_count INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """);
            version = 1;
        }

        if (version < 2)
        {
            Execute(connection, transaction, """
                CREATE TABLE IF NOT EXISTS app_meta (
                    key TEXT PRIMARY KEY NOT NULL,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_config (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    config_json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS llm_profiles (
                    id TEXT PRIMARY KEY NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    name TEXT NOT NULL,
                    base_url TEXT NOT NULL,
                    api_key TEXT NOT NULL,
                    model TEXT NOT NULL,
                    context_window INTEGER NOT NULL,
                    temperature REAL NOT NULL,
                    max_tokens INTEGER NOT NULL,
                    timeout_ms INTEGER NOT NULL,
                    json_mode INTEGER NOT NULL,
                    fallback_profile_id TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS mcp_servers (
                    id TEXT PRIMARY KEY NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    name TEXT NOT NULL,
                    url TEXT NOT NULL,
                    auth_mode TEXT NOT NULL,
                    username TEXT NOT NULL,
                    token TEXT NOT NULL,
                    timeout_ms INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS sessions (
                    id TEXT PRIMARY KEY NOT NULL,
                    title TEXT NOT NULL,
                    llm_profile_id TEXT NOT NULL,
                    mcp_server_id TEXT NOT NULL,
                    archived INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    context_summary TEXT NOT NULL DEFAULT '',
                    checkpoint_goal TEXT NOT NULL DEFAULT '',
                    checkpoint_task_id TEXT NOT NULL DEFAULT '',
                    checkpoint_step INTEGER NOT NULL DEFAULT 0,
                    checkpoint_updated_at TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS session_messages (
                    id TEXT PRIMARY KEY NOT NULL,
                    session_id TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    timestamp TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    screenshot_path TEXT NULL,
                    FOREIGN KEY (session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_session_messages_session
                    ON session_messages(session_id, seq);
                CREATE INDEX IF NOT EXISTS idx_sessions_updated
                    ON sessions(updated_at);
                """);
            version = 2;
        }

        if (version < 3)
        {
            Execute(connection, transaction, """
                ALTER TABLE sessions ADD COLUMN context_compressed_count INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE sessions ADD COLUMN last_trajectory_json TEXT NOT NULL DEFAULT '';
                """);
            version = 3;
        }

        Execute(connection, transaction, $"PRAGMA user_version = {version};");
        transaction.Commit();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

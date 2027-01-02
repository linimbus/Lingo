using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LingoAgent;

public static class AgentPaths
{
    private static readonly object Sync = new();
    private static string? _dataDirectory;

    public static string DataDirectory
    {
        get
        {
            lock (Sync)
            {
                if (_dataDirectory is null)
                {
                    string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    _dataDirectory = Path.Combine(appData, "LingoAgent");
                    Directory.CreateDirectory(_dataDirectory);
                    Directory.CreateDirectory(ArtifactsDirectory);
                }

                return _dataDirectory;
            }
        }
    }

    public static string DatabaseFile => Path.Combine(DataDirectory, "agent.db");

    public static string ArtifactsDirectory => Path.Combine(DataDirectory, "artifacts");

    public static string SessionArtifactDirectory(string sessionId)
    {
        string dir = Path.Combine(ArtifactsDirectory, sessionId);
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>Stores agent configuration and profiles in SQLite; API keys and tokens are DPAPI-encrypted at rest.</summary>
public sealed class ConfigStore
{
    private readonly object _sync = new();
    private readonly string _databasePath;

    public ConfigStore(string? databasePath = null)
    {
        _databasePath = AgentDatabase.ResolvePath(databasePath);
        AgentDatabase.EnsureInitialized(_databasePath);
    }

    public string DatabasePath => _databasePath;

    public AgentConfig Load()
    {
        lock (_sync)
        {
            AgentConfig config = LoadFromDatabase() ?? CreateDefaultConfig();
            Normalize(config);
            Save(config);
            return config;
        }
    }

    public void Save(AgentConfig config)
    {
        lock (_sync)
        {
            Normalize(config);
            AgentConfig baseConfig = config.Clone();
            baseConfig.LlmProfiles.Clear();
            baseConfig.McpServers.Clear();
            string configJson = JsonSerializer.Serialize(baseConfig, AgentJson.Options);

            using SqliteConnection connection = AgentDatabase.Open(_databasePath);
            using SqliteTransaction transaction = connection.BeginTransaction();

            using (SqliteCommand upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO app_config (id, config_json, updated_at)
                    VALUES (1, @config_json, @updated_at)
                    ON CONFLICT(id) DO UPDATE SET
                        config_json = excluded.config_json,
                        updated_at = excluded.updated_at;
                    """;
                upsert.Parameters.AddWithValue("@config_json", configJson);
                upsert.Parameters.AddWithValue("@updated_at", AgentDatabase.FormatDateTime(DateTime.Now));
                upsert.ExecuteNonQuery();
            }

            using (SqliteCommand clearLlm = connection.CreateCommand())
            {
                clearLlm.Transaction = transaction;
                clearLlm.CommandText = "DELETE FROM llm_profiles;";
                clearLlm.ExecuteNonQuery();
            }

            using (SqliteCommand clearMcp = connection.CreateCommand())
            {
                clearMcp.Transaction = transaction;
                clearMcp.CommandText = "DELETE FROM mcp_servers;";
                clearMcp.ExecuteNonQuery();
            }

            for (int i = 0; i < config.LlmProfiles.Count; i++)
            {
                LlmProfile profile = config.LlmProfiles[i];
                using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO llm_profiles (
                        id, sort_order, name, base_url, api_key, model, context_window,
                        temperature, max_tokens, timeout_ms, json_mode, fallback_profile_id)
                    VALUES (
                        @id, @sort_order, @name, @base_url, @api_key, @model, @context_window,
                        @temperature, @max_tokens, @timeout_ms, @json_mode, @fallback_profile_id);
                    """;
                insert.Parameters.AddWithValue("@id", profile.Id);
                insert.Parameters.AddWithValue("@sort_order", i);
                insert.Parameters.AddWithValue("@name", profile.Name);
                insert.Parameters.AddWithValue("@base_url", profile.BaseUrl);
                insert.Parameters.AddWithValue("@api_key", SecretProtector.Protect(profile.ApiKey));
                insert.Parameters.AddWithValue("@model", profile.Model);
                insert.Parameters.AddWithValue("@context_window", profile.ContextWindow);
                insert.Parameters.AddWithValue("@temperature", profile.Temperature);
                insert.Parameters.AddWithValue("@max_tokens", profile.MaxTokens);
                insert.Parameters.AddWithValue("@timeout_ms", profile.TimeoutMs);
                insert.Parameters.AddWithValue("@json_mode", profile.JsonMode ? 1 : 0);
                insert.Parameters.AddWithValue("@fallback_profile_id", profile.FallbackProfileId);
                insert.ExecuteNonQuery();
            }

            for (int i = 0; i < config.McpServers.Count; i++)
            {
                McpServerProfile profile = config.McpServers[i];
                using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO mcp_servers (
                        id, sort_order, name, url, auth_mode, username, token, timeout_ms)
                    VALUES (
                        @id, @sort_order, @name, @url, @auth_mode, @username, @token, @timeout_ms);
                    """;
                insert.Parameters.AddWithValue("@id", profile.Id);
                insert.Parameters.AddWithValue("@sort_order", i);
                insert.Parameters.AddWithValue("@name", profile.Name);
                insert.Parameters.AddWithValue("@url", profile.Url);
                insert.Parameters.AddWithValue("@auth_mode", profile.AuthMode);
                insert.Parameters.AddWithValue("@username", profile.Username);
                insert.Parameters.AddWithValue("@token", SecretProtector.Protect(profile.Token));
                insert.Parameters.AddWithValue("@timeout_ms", profile.TimeoutMs);
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    private AgentConfig? LoadFromDatabase()
    {
        using SqliteConnection connection = AgentDatabase.Open(_databasePath);
        string? configJson;
        using (SqliteCommand configCommand = connection.CreateCommand())
        {
            configCommand.CommandText = "SELECT config_json FROM app_config WHERE id = 1;";
            object? value = configCommand.ExecuteScalar();
            if (value is null or DBNull)
            {
                return null;
            }

            configJson = Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        try
        {
            AgentConfig config = JsonSerializer.Deserialize<AgentConfig>(
                configJson ?? "{}", AgentJson.Options) ?? new AgentConfig();

            config.LlmProfiles = new List<LlmProfile>();
            using (SqliteCommand llmCommand = connection.CreateCommand())
            {
                llmCommand.CommandText = """
                    SELECT id, name, base_url, api_key, model, context_window,
                           temperature, max_tokens, timeout_ms, json_mode, fallback_profile_id
                    FROM llm_profiles
                    ORDER BY sort_order ASC;
                    """;
                using SqliteDataReader reader = llmCommand.ExecuteReader();
                while (reader.Read())
                {
                    config.LlmProfiles.Add(new LlmProfile
                    {
                        Id = reader.GetString(0),
                        Name = reader.GetString(1),
                        BaseUrl = reader.GetString(2),
                        ApiKey = SecretProtector.Unprotect(reader.GetString(3)),
                        Model = reader.GetString(4),
                        ContextWindow = reader.GetInt32(5),
                        Temperature = reader.GetDouble(6),
                        MaxTokens = reader.GetInt32(7),
                        TimeoutMs = reader.GetInt32(8),
                        JsonMode = reader.GetInt64(9) != 0,
                        FallbackProfileId = reader.GetString(10),
                    });
                }
            }

            config.McpServers = new List<McpServerProfile>();
            using (SqliteCommand mcpCommand = connection.CreateCommand())
            {
                mcpCommand.CommandText = """
                    SELECT id, name, url, auth_mode, username, token, timeout_ms
                    FROM mcp_servers
                    ORDER BY sort_order ASC;
                    """;
                using SqliteDataReader reader = mcpCommand.ExecuteReader();
                while (reader.Read())
                {
                    config.McpServers.Add(new McpServerProfile
                    {
                        Id = reader.GetString(0),
                        Name = reader.GetString(1),
                        Url = reader.GetString(2),
                        AuthMode = reader.GetString(3),
                        Username = reader.GetString(4),
                        Token = SecretProtector.Unprotect(reader.GetString(5)),
                        TimeoutMs = reader.GetInt32(6),
                    });
                }
            }

            return config;
        }
        catch
        {
            return null;
        }
    }

    public static void Normalize(AgentConfig config)
    {
        config.LlmProfiles ??= new List<LlmProfile>();
        config.McpServers ??= new List<McpServerProfile>();
        config.MaxSteps = Math.Clamp(config.MaxSteps, 1, 200);
        config.MaxRetriesPerAction = Math.Clamp(config.MaxRetriesPerAction, 0, 10);
        config.ArtifactRetentionDays = Math.Clamp(config.ArtifactRetentionDays, 1, 3650);
        config.VoiceLanguage = (config.VoiceLanguage ?? string.Empty).Trim();
        string proxy = (config.Proxy ?? string.Empty).Trim();
        config.Proxy = ProxyConfig.TryNormalize(proxy, out string normalizedProxy, out _) ? normalizedProxy : string.Empty;

        foreach (LlmProfile profile in config.LlmProfiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                profile.Id = AgentIds.NewId();
            }

            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? "未命名模型" : profile.Name.Trim();
            profile.BaseUrl = (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            profile.ApiKey = (profile.ApiKey ?? string.Empty).Trim();
            profile.Model = (profile.Model ?? string.Empty).Trim();
            profile.ContextWindow = Math.Clamp(profile.ContextWindow, 1024, 1024 * 1024);
            profile.Temperature = Math.Clamp(profile.Temperature, 0, 2);
            profile.MaxTokens = Math.Clamp(profile.MaxTokens, 16, 32768);
            profile.TimeoutMs = Math.Clamp(profile.TimeoutMs, 1000, 3600000);
            profile.FallbackProfileId = (profile.FallbackProfileId ?? string.Empty).Trim();
        }

        foreach (McpServerProfile profile in config.McpServers)
        {
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                profile.Id = AgentIds.NewId();
            }

            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? "未命名 MCP" : profile.Name.Trim();
            profile.Url = (profile.Url ?? string.Empty).Trim().TrimEnd('/');
            profile.AuthMode = (profile.AuthMode ?? "none").Trim().ToLowerInvariant() switch
            {
                "basic" => "basic",
                "bearer" => "bearer",
                _ => "none",
            };
            profile.Username = string.IsNullOrWhiteSpace(profile.Username) ? "lingo" : profile.Username.Trim();
            profile.Token = (profile.Token ?? string.Empty).Trim();
            profile.TimeoutMs = Math.Clamp(profile.TimeoutMs, 1000, 3600000);
        }

        if (config.LlmProfiles.Count == 0)
        {
            config.LlmProfiles.Add(new LlmProfile());
        }

        if (config.McpServers.Count == 0)
        {
            config.McpServers.Add(new McpServerProfile());
        }

        if (config.LlmProfiles.All(p => p.Id != config.DefaultLlmId))
        {
            config.DefaultLlmId = config.LlmProfiles[0].Id;
        }

        if (config.McpServers.All(p => p.Id != config.DefaultMcpServerId))
        {
            config.DefaultMcpServerId = config.McpServers[0].Id;
        }
    }

    private static AgentConfig CreateDefaultConfig()
    {
        var config = new AgentConfig();
        var llm = new LlmProfile
        {
            Name = "本地 9B 模型",
            BaseUrl = "http://127.0.0.1:11434/v1",
            Model = string.Empty,
            ContextWindow = 8192,
        };
        config.LlmProfiles.Add(llm);
        config.DefaultLlmId = llm.Id;

        var mcp = new McpServerProfile
        {
            Name = "本地 lingo-mcp",
            Url = "http://127.0.0.1:8765/mcp",
            AuthMode = "none",
            Username = "lingo",
        };

        // Best-effort import of the current machine's lingo-mcp settings (SQLite database first,
        // then the legacy mcp.json file).
        try
        {
            string controlDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LingoControl");
            var imported = TryImportMcpDatabase(Path.Combine(controlDir, "lingo.db"))
                ?? TryImportMcpConfig(Path.Combine(controlDir, "mcp.json"));
            if (imported is not null)
            {
                mcp = imported;
            }
        }
        catch
        {
            // keep default MCP profile
        }

        config.McpServers.Add(mcp);
        config.DefaultMcpServerId = mcp.Id;
        return config;
    }

    private static McpServerProfile? TryImportMcpDatabase(string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            return null;
        }

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2,
            }.ToString());
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT json FROM mcp_config WHERE id = 1";
            string? json = command.ExecuteScalar() as string;
            return string.IsNullOrWhiteSpace(json) ? null : ParseMcpConfig(json);
        }
        catch
        {
            return null;
        }
    }

    private static McpServerProfile? TryImportMcpConfig(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return ParseMcpConfig(File.ReadAllText(path, Encoding.UTF8));
    }

    private static McpServerProfile? ParseMcpConfig(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string bind = ReadString(root, "bindAddress") ?? "127.0.0.1";
        int port = root.TryGetProperty("port", out JsonElement portEl) && portEl.TryGetInt32(out int parsed)
            ? parsed
            : 8765;
        bool authEnabled = !root.TryGetProperty("authEnabled", out JsonElement authEl) ||
                           authEl.ValueKind != JsonValueKind.False;
        string username = ReadString(root, "authUsername") ?? "lingo";
        string token = ReadString(root, "authToken") ?? string.Empty;

        if (bind is "0.0.0.0" or "*" or "::")
        {
            bind = "127.0.0.1";
        }

        string host = bind.Contains(':', StringComparison.Ordinal) && !bind.StartsWith('[')
            ? $"[{bind}]"
            : bind;
        var profile = new McpServerProfile
        {
            Name = "本地 lingo-mcp",
            Url = $"http://{host}:{port}/mcp",
            AuthMode = authEnabled ? (string.IsNullOrWhiteSpace(token) ? "none" : "basic") : "none",
            Username = username,
            Token = token,
        };
        return profile;
    }

    private static string? ReadString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}

/// <summary>Stores sessions, messages and task checkpoints in SQLite.</summary>
public sealed class SessionStore
{
    private readonly object _sync = new();
    private readonly string _databasePath;
    private readonly Dictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);
    private bool _loaded;

    public SessionStore(string? databasePath = null)
    {
        _databasePath = AgentDatabase.ResolvePath(databasePath);
        AgentDatabase.EnsureInitialized(_databasePath);
    }

    public string DatabasePath => _databasePath;

    public IReadOnlyList<SessionRecord> LoadAll()
    {
        lock (_sync)
        {
            if (!_loaded)
            {
                _loaded = true;
                _sessions.Clear();
                using SqliteConnection connection = AgentDatabase.Open(_databasePath);
                LoadSessionsFromDatabase(connection);
            }

            return _sessions.Values.OrderByDescending(s => s.UpdatedAt).ToList();
        }
    }

    /// <summary>Drops the in-memory cache and reloads sessions from the database (e.g. after JSON import).</summary>
    public void Reload()
    {
        lock (_sync)
        {
            _loaded = false;
            _sessions.Clear();
            LoadAll();
        }
    }

    public SessionRecord? Get(string id)
    {
        lock (_sync)
        {
            LoadAll();
            return _sessions.TryGetValue(id, out SessionRecord? session) ? session : null;
        }
    }

    public SessionRecord Create(AgentConfig config, string title = "新会话")
    {
        var session = new SessionRecord
        {
            Title = string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            LlmProfileId = config.DefaultLlmId,
            McpServerId = config.DefaultMcpServerId,
        };
        Save(session);
        return session;
    }

    public void Save(SessionRecord session)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(session.Id))
            {
                session.Id = AgentIds.NewId();
            }

            session.Messages ??= new List<ChatMessage>();
            session.ContextCompressedCount = Math.Clamp(session.ContextCompressedCount, 0, session.Messages.Count);
            session.LastTrajectoryJson ??= string.Empty;
            session.UpdatedAt = DateTime.Now;
            using (SqliteConnection connection = AgentDatabase.Open(_databasePath))
            {
                SaveSessionToDatabase(connection, session);
            }

            _sessions[session.Id] = session;
        }
    }

    public void Delete(string id)
    {
        lock (_sync)
        {
            LoadAll();
            _sessions.Remove(id);
            using (SqliteConnection connection = AgentDatabase.Open(_databasePath))
            using (SqliteCommand command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM sessions WHERE id = @id;";
                command.Parameters.AddWithValue("@id", id);
                command.ExecuteNonQuery();
            }

            try
            {
                string artifacts = Path.Combine(AgentPaths.ArtifactsDirectory, id);
                if (Directory.Exists(artifacts))
                {
                    Directory.Delete(artifacts, true);
                }
            }
            catch
            {
                // artifact cleanup is best-effort
            }
        }
    }

    public void AddMessage(string sessionId, string role, string content, string? screenshotPath = null)
    {
        SessionRecord? session;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(sessionId, out session) && !string.IsNullOrWhiteSpace(sessionId))
            {
                LoadAll();
                _sessions.TryGetValue(sessionId, out session);
            }

            if (session is null)
            {
                return;
            }

            session.Messages.Add(new ChatMessage
            {
                Role = role,
                Content = content ?? string.Empty,
                ScreenshotPath = screenshotPath,
            });
            Save(session);
        }
    }

    private void LoadSessionsFromDatabase(SqliteConnection connection)
    {
        var messagesBySession = new Dictionary<string, List<ChatMessage>>(StringComparer.Ordinal);
        using (SqliteCommand messageCommand = connection.CreateCommand())
        {
            messageCommand.CommandText = """
                SELECT session_id, id, timestamp, role, content, screenshot_path
                FROM session_messages
                ORDER BY session_id ASC, seq ASC;
                """;
            using SqliteDataReader reader = messageCommand.ExecuteReader();
            while (reader.Read())
            {
                string sessionId = reader.GetString(0);
                if (!messagesBySession.TryGetValue(sessionId, out List<ChatMessage>? list))
                {
                    list = new List<ChatMessage>();
                    messagesBySession[sessionId] = list;
                }

                list.Add(new ChatMessage
                {
                    Id = reader.GetString(1),
                    Timestamp = AgentDatabase.ParseDateTime(reader.GetString(2), DateTime.Now),
                    Role = reader.GetString(3),
                    Content = reader.GetString(4),
                    ScreenshotPath = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }
        }

        using SqliteCommand sessionCommand = connection.CreateCommand();
        sessionCommand.CommandText = """
            SELECT id, title, llm_profile_id, mcp_server_id, archived,
                   created_at, updated_at, context_summary,
                   checkpoint_goal, checkpoint_task_id, checkpoint_step, checkpoint_updated_at,
                   context_compressed_count, last_trajectory_json
            FROM sessions;
            """;
        using SqliteDataReader sessionReader = sessionCommand.ExecuteReader();
        while (sessionReader.Read())
        {
            DateTime now = DateTime.Now;
            string id = sessionReader.GetString(0);
            var session = new SessionRecord
            {
                Id = id,
                Title = sessionReader.GetString(1),
                LlmProfileId = sessionReader.GetString(2),
                McpServerId = sessionReader.GetString(3),
                Archived = sessionReader.GetInt64(4) != 0,
                CreatedAt = AgentDatabase.ParseDateTime(sessionReader.GetString(5), now),
                UpdatedAt = AgentDatabase.ParseDateTime(sessionReader.GetString(6), now),
                ContextSummary = sessionReader.GetString(7),
                ContextCompressedCount = sessionReader.GetInt32(12),
                LastTrajectoryJson = sessionReader.GetString(13),
                CheckpointGoal = sessionReader.GetString(8),
                CheckpointTaskId = sessionReader.GetString(9),
                CheckpointStep = sessionReader.GetInt32(10),
                CheckpointUpdatedAt = sessionReader.IsDBNull(11)
                    ? null
                    : AgentDatabase.ParseNullableDateTime(sessionReader.GetString(11)),
                Messages = messagesBySession.TryGetValue(id, out List<ChatMessage>? messages)
                    ? messages
                    : new List<ChatMessage>(),
            };
            _sessions[id] = session;
        }
    }

    private static void SaveSessionToDatabase(SqliteConnection connection, SessionRecord session)
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        using (SqliteCommand upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO sessions (
                    id, title, llm_profile_id, mcp_server_id, archived,
                    created_at, updated_at, context_summary,
                    checkpoint_goal, checkpoint_task_id, checkpoint_step, checkpoint_updated_at,
                    context_compressed_count, last_trajectory_json)
                VALUES (
                    @id, @title, @llm_profile_id, @mcp_server_id, @archived,
                    @created_at, @updated_at, @context_summary,
                    @checkpoint_goal, @checkpoint_task_id, @checkpoint_step, @checkpoint_updated_at,
                    @context_compressed_count, @last_trajectory_json)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    llm_profile_id = excluded.llm_profile_id,
                    mcp_server_id = excluded.mcp_server_id,
                    archived = excluded.archived,
                    updated_at = excluded.updated_at,
                    context_summary = excluded.context_summary,
                    checkpoint_goal = excluded.checkpoint_goal,
                    checkpoint_task_id = excluded.checkpoint_task_id,
                    checkpoint_step = excluded.checkpoint_step,
                    checkpoint_updated_at = excluded.checkpoint_updated_at,
                    context_compressed_count = excluded.context_compressed_count,
                    last_trajectory_json = excluded.last_trajectory_json;
                """;
            upsert.Parameters.AddWithValue("@id", session.Id);
            upsert.Parameters.AddWithValue("@title", session.Title ?? "新会话");
            upsert.Parameters.AddWithValue("@llm_profile_id", session.LlmProfileId ?? string.Empty);
            upsert.Parameters.AddWithValue("@mcp_server_id", session.McpServerId ?? string.Empty);
            upsert.Parameters.AddWithValue("@archived", session.Archived ? 1 : 0);
            upsert.Parameters.AddWithValue("@created_at", AgentDatabase.FormatDateTime(session.CreatedAt));
            upsert.Parameters.AddWithValue("@updated_at", AgentDatabase.FormatDateTime(session.UpdatedAt));
            upsert.Parameters.AddWithValue("@context_summary", session.ContextSummary ?? string.Empty);
            upsert.Parameters.AddWithValue("@checkpoint_goal", session.CheckpointGoal ?? string.Empty);
            upsert.Parameters.AddWithValue("@checkpoint_task_id", session.CheckpointTaskId ?? string.Empty);
            upsert.Parameters.AddWithValue("@checkpoint_step", session.CheckpointStep);
            upsert.Parameters.AddWithValue("@checkpoint_updated_at",
                session.CheckpointUpdatedAt.HasValue
                    ? AgentDatabase.FormatDateTime(session.CheckpointUpdatedAt.Value)
                    : DBNull.Value);
            upsert.Parameters.AddWithValue("@context_compressed_count", session.ContextCompressedCount);
            upsert.Parameters.AddWithValue("@last_trajectory_json", session.LastTrajectoryJson ?? string.Empty);
            upsert.ExecuteNonQuery();
        }

        using (SqliteCommand clearMessages = connection.CreateCommand())
        {
            clearMessages.Transaction = transaction;
            clearMessages.CommandText = "DELETE FROM session_messages WHERE session_id = @session_id;";
            clearMessages.Parameters.AddWithValue("@session_id", session.Id);
            clearMessages.ExecuteNonQuery();
        }

        for (int i = 0; i < session.Messages.Count; i++)
        {
            ChatMessage message = session.Messages[i];
            if (string.IsNullOrWhiteSpace(message.Id))
            {
                message.Id = AgentIds.NewId();
            }

            using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO session_messages (
                    id, session_id, seq, timestamp, role, content, screenshot_path)
                VALUES (
                    @id, @session_id, @seq, @timestamp, @role, @content, @screenshot_path);
                """;
            insert.Parameters.AddWithValue("@id", message.Id);
            insert.Parameters.AddWithValue("@session_id", session.Id);
            insert.Parameters.AddWithValue("@seq", i);
            insert.Parameters.AddWithValue("@timestamp", AgentDatabase.FormatDateTime(message.Timestamp));
            insert.Parameters.AddWithValue("@role", message.Role ?? "assistant");
            insert.Parameters.AddWithValue("@content", message.Content ?? string.Empty);
            insert.Parameters.AddWithValue("@screenshot_path",
                string.IsNullOrWhiteSpace(message.ScreenshotPath) ? DBNull.Value : message.ScreenshotPath);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}

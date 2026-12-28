using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace LingoAgent;

public sealed class ActionChainMemory
{
    public string Id { get; set; } = AgentIds.NewId();

    public string Name { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public string ChainJson { get; set; } = string.Empty;

    public bool Verified { get; set; } = true;

    public int UsageCount { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>SQLite-backed long-term memory of verified Lingo action chains shared across MCP servers/sessions.</summary>
public sealed class ActionChainMemoryStore
{
    private readonly string _databasePath;
    private readonly object _sync = new();

    public ActionChainMemoryStore(string? databasePath = null)
    {
        _databasePath = AgentDatabase.ResolvePath(databasePath);
        AgentDatabase.EnsureInitialized(_databasePath);
        EnsureSeeded();
    }

    public string DatabasePath => _databasePath;

    private SqliteConnection Open()
    {
        return AgentDatabase.Open(_databasePath);
    }

    private void EnsureSeeded()
    {
        lock (_sync)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand countCommand = connection.CreateCommand();
            countCommand.CommandText = "SELECT COUNT(*) FROM action_chains;";
            long count = (long)(countCommand.ExecuteScalar() ?? 0L);
            if (count == 0)
            {
                SeedDefaults(connection);
            }
        }
    }

    private void SeedDefaults(SqliteConnection connection)
    {
        InsertSeed(connection, "读取当前环境信息",
            "读取当前屏幕、前台窗口、模型与缓存状态等环境信息（只读）",
            "{\n  \"compact\": true,\n  \"steps\": [\n    { \"action\": \"observe\", \"mode\": \"env\" }\n  ]\n}");
        InsertSeed(connection, "等待界面稳定",
            "等待 800 毫秒，适用于界面加载、动画或弹窗出现后的稳定等待",
            "{\n  \"compact\": true,\n  \"steps\": [\n    { \"action\": \"wait\", \"ms\": 800 }\n  ]\n}");
        InsertSeed(connection, "查看可见窗口列表",
            "列出当前可见窗口及其进程、标题和位置（只读）",
            "{\n  \"compact\": true,\n  \"steps\": [\n    { \"action\": \"observe\", \"mode\": \"windows\" }\n  ]\n}");
    }

    private static void InsertSeed(SqliteConnection connection, string name, string summary, string chainJson)
    {
        var memory = new ActionChainMemory
        {
            Id = AgentIds.NewId(),
            Name = name,
            Summary = summary,
            ChainJson = chainJson,
            Verified = true,
            UsageCount = 0,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
        };
        using SqliteCommand command = BuildSaveCommand(connection, memory, insert: true);
        command.ExecuteNonQuery();
    }

    public List<ActionChainMemory> GetAll()
    {
        lock (_sync)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, summary, chain_json, verified, usage_count, created_at, updated_at
                FROM action_chains
                ORDER BY updated_at DESC, name COLLATE NOCASE ASC;
                """;
            var list = new List<ActionChainMemory>();
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadMemory(reader));
            }

            return list;
        }
    }

    public ActionChainMemory? Get(string id)
    {
        lock (_sync)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, summary, chain_json, verified, usage_count, created_at, updated_at
                FROM action_chains WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@id", id);
            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read() ? ReadMemory(reader) : null;
        }
    }

    public ActionChainMemory? GetByName(string name)
    {
        lock (_sync)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, summary, chain_json, verified, usage_count, created_at, updated_at
                FROM action_chains WHERE name = @name COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("@name", (name ?? string.Empty).Trim());
            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read() ? ReadMemory(reader) : null;
        }
    }

    public void Save(ActionChainMemory memory)
    {
        if (string.IsNullOrWhiteSpace(memory.Name))
        {
            throw new InvalidOperationException("动作链名称不能为空。");
        }

        if (!ValidateChainJson(memory.ChainJson, out string normalizedJson, out _, out string error))
        {
            throw new InvalidOperationException(error);
        }

        memory.Name = memory.Name.Trim();
        memory.Summary = (memory.Summary ?? string.Empty).Trim();
        memory.ChainJson = normalizedJson;
        memory.UpdatedAt = DateTime.Now;
        if (string.IsNullOrWhiteSpace(memory.Id))
        {
            memory.Id = AgentIds.NewId();
        }

        lock (_sync)
        {
            using SqliteConnection connection = Open();
            ActionChainMemory? existing = null;
            using (SqliteCommand findCommand = connection.CreateCommand())
            {
                findCommand.CommandText = "SELECT id FROM action_chains WHERE id = @id;";
                findCommand.Parameters.AddWithValue("@id", memory.Id);
                existing = findCommand.ExecuteScalar() as string is not null ? memory : null;
            }

            using SqliteCommand command = BuildSaveCommand(connection, memory, insert: existing is null);
            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"已存在同名动作链：{memory.Name}");
            }
        }
    }

    public bool Delete(string id)
    {
        lock (_sync)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM action_chains WHERE id = @id;";
            command.Parameters.AddWithValue("@id", id);
            return command.ExecuteNonQuery() > 0;
        }
    }

    public void RecordUsage(string id)
    {
        lock (_sync)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE action_chains SET usage_count = usage_count + 1 WHERE id = @id;";
            command.Parameters.AddWithValue("@id", id);
            command.ExecuteNonQuery();
        }
    }

    private static SqliteCommand BuildSaveCommand(SqliteConnection connection, ActionChainMemory memory, bool insert)
    {
        SqliteCommand command = connection.CreateCommand();
        if (insert)
        {
            command.CommandText = """
                INSERT INTO action_chains (id, name, summary, chain_json, verified, usage_count, created_at, updated_at)
                VALUES (@id, @name, @summary, @chain_json, @verified, @usage_count, @created_at, @updated_at);
                """;
        }
        else
        {
            command.CommandText = """
                UPDATE action_chains SET
                    name = @name,
                    summary = @summary,
                    chain_json = @chain_json,
                    verified = @verified,
                    usage_count = @usage_count,
                    updated_at = @updated_at
                WHERE id = @id;
                """;
        }

        command.Parameters.AddWithValue("@id", memory.Id);
        command.Parameters.AddWithValue("@name", memory.Name);
        command.Parameters.AddWithValue("@summary", memory.Summary ?? string.Empty);
        command.Parameters.AddWithValue("@chain_json", memory.ChainJson);
        command.Parameters.AddWithValue("@verified", memory.Verified ? 1 : 0);
        command.Parameters.AddWithValue("@usage_count", memory.UsageCount);
        command.Parameters.AddWithValue("@created_at", memory.CreatedAt.ToString("o", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@updated_at", memory.UpdatedAt.ToString("o", CultureInfo.InvariantCulture));
        return command;
    }

    private static ActionChainMemory ReadMemory(SqliteDataReader reader)
    {
        DateTime created = DateTime.TryParse(reader.GetString(6), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out DateTime parsedCreated) ? parsedCreated : DateTime.Now;
        DateTime updated = DateTime.TryParse(reader.GetString(7), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out DateTime parsedUpdated) ? parsedUpdated : DateTime.Now;
        return new ActionChainMemory
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Summary = reader.GetString(2),
            ChainJson = reader.GetString(3),
            Verified = reader.GetInt64(4) != 0,
            UsageCount = reader.GetInt32(5),
            CreatedAt = created,
            UpdatedAt = updated,
        };
    }

    public static bool ValidateChainJson(string? raw, out string normalizedJson, out JsonObject? chain, out string error)
    {
        normalizedJson = string.Empty;
        chain = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "动作链 JSON 不能为空。";
            return false;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            error = "动作链 JSON 解析失败：" + ex.Message;
            return false;
        }

        JsonObject chainObject;
        if (root is JsonArray array)
        {
            chainObject = new JsonObject
            {
                ["compact"] = true,
                ["steps"] = array.DeepClone(),
            };
        }
        else if (root is JsonObject obj)
        {
            chainObject = obj.DeepClone().AsObject();
        }
        else
        {
            error = "动作链顶层必须是 JSON 对象（包含 steps）或动作步骤数组。";
            return false;
        }

        if (chainObject["steps"] is not JsonArray steps || steps.Count == 0)
        {
            error = "动作链必须包含非空的 steps 数组。";
            return false;
        }

        if (steps.Count > 1000)
        {
            error = "动作链最多允许 1000 个步骤。";
            return false;
        }

        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step ||
                string.IsNullOrWhiteSpace(JsonText.GetString(step, "action")))
            {
                error = $"steps[{i}] 必须是对象并包含 action 字段。";
                return false;
            }
        }

        chain = chainObject;
        normalizedJson = chainObject.ToJsonString(AgentJson.Options);
        return true;
    }
}

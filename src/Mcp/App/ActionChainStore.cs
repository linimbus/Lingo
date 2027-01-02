using System.Globalization;
using System.Security.Cryptography;
using LingoControl.App;
using Microsoft.Data.Sqlite;

namespace LingoMcp;

internal sealed record ActionChainRow
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string ChainJson { get; init; }
    public required int StepCount { get; init; }
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
}

/// <summary>SQLite persistence for the MCP action chain library (lingo_chain_save / lingo_chain_list).</summary>
internal static class ActionChainStore
{
    public static ActionChainRow SaveChain(
        string databasePath, string chainJson, string name, string description, int stepCount)
    {
        string id = CreateChainId();
        string now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO action_chains (chain_id, name, description, chain_json, step_count, created_at, updated_at)
            VALUES ($chain_id, $name, $description, $chain_json, $step_count, $created_at, $updated_at);
            """;
        command.Parameters.AddWithValue("$chain_id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$description", description);
        command.Parameters.AddWithValue("$chain_json", chainJson);
        command.Parameters.AddWithValue("$step_count", stepCount);
        command.Parameters.AddWithValue("$created_at", now);
        command.Parameters.AddWithValue("$updated_at", now);
        command.ExecuteNonQuery();
        return new ActionChainRow
        {
            Id = id,
            Name = name,
            Description = description,
            ChainJson = chainJson,
            StepCount = stepCount,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public static (int Total, List<ActionChainRow> Rows) ListChains(string databasePath, int limit, int offset)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand totalCommand = connection.CreateCommand();
        totalCommand.CommandText = "SELECT COUNT(*) FROM action_chains;";
        int total = Convert.ToInt32(totalCommand.ExecuteScalar(), CultureInfo.InvariantCulture);

        var rows = new List<ActionChainRow>();
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT chain_id, name, description, chain_json, step_count, created_at, updated_at
                FROM action_chains
                ORDER BY created_at DESC, chain_id DESC
                LIMIT $limit OFFSET $offset;
                """;
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new ActionChainRow
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    Description = reader.GetString(2),
                    ChainJson = reader.GetString(3),
                    StepCount = Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                    CreatedAt = reader.GetString(5),
                    UpdatedAt = reader.GetString(6),
                });
            }
        }

        return (total, rows);
    }

    public static ActionChainRow? GetChain(string databasePath, string chainId)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT chain_id, name, description, chain_json, step_count, created_at, updated_at
            FROM action_chains
            WHERE chain_id = $chain_id;
            """;
        command.Parameters.AddWithValue("$chain_id", chainId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new ActionChainRow
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Description = reader.GetString(2),
            ChainJson = reader.GetString(3),
            StepCount = Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
            CreatedAt = reader.GetString(5),
            UpdatedAt = reader.GetString(6),
        };
    }

    /// <summary>Overwrites an existing chain (same id). Returns false when the id does not exist.</summary>
    public static bool UpdateChain(
        string databasePath, string chainId, string chainJson, string name, string description, int stepCount)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE action_chains
            SET chain_json = $chain_json, name = $name, description = $description,
                step_count = $step_count, updated_at = $updated_at
            WHERE chain_id = $chain_id;
            """;
        command.Parameters.AddWithValue("$chain_id", chainId);
        command.Parameters.AddWithValue("$chain_json", chainJson);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$description", description);
        command.Parameters.AddWithValue("$step_count", stepCount);
        command.Parameters.AddWithValue("$updated_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        return command.ExecuteNonQuery() > 0;
    }

    public static bool DeleteChain(string databasePath, string chainId)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM action_chains WHERE chain_id = $chain_id;";
        command.Parameters.AddWithValue("$chain_id", chainId);
        return command.ExecuteNonQuery() > 0;
    }

    private static string CreateChainId()
    {
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
        return "chain_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + suffix;
    }
}

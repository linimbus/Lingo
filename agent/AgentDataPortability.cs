using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LingoAgent;

public sealed class AgentBackupPackage
{
    public int FormatVersion { get; set; } = 1;

    public DateTime ExportedAt { get; set; } = DateTime.Now;

    public AgentConfig Config { get; set; } = new();

    public List<SessionRecord> Sessions { get; set; } = new();

    public List<ActionChainMemory> ActionChains { get; set; } = new();
}

public sealed class AgentImportResult
{
    public int LlmProfiles { get; set; }

    public int McpServers { get; set; }

    public int Sessions { get; set; }

    public int Messages { get; set; }

    public int ActionChains { get; set; }

    public List<string> Warnings { get; set; } = new();
}

/// <summary>Database backup and portable JSON export/import for configuration, sessions and action-chain memories.</summary>
public static class AgentDataPortability
{
    public static void BackupDatabase(string targetPath, string? databasePath = null)
    {
        string sourcePath = AgentDatabase.ResolvePath(databasePath);
        string fullTarget = Path.GetFullPath(targetPath);
        if (string.Equals(sourcePath, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("备份路径不能与当前数据库路径相同。");
        }

        string? directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(fullTarget))
        {
            File.Delete(fullTarget);
        }

        using SqliteConnection source = AgentDatabase.Open(sourcePath);
        var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullTarget,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        destination.Open();
        try
        {
            source.BackupDatabase(destination);
        }
        finally
        {
            destination.Dispose();
        }
    }

    public static void ExportJson(string targetPath, string? databasePath = null, AgentConfig? configOverride = null)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string dbPath = AgentDatabase.ResolvePath(databasePath);
        var configStore = new ConfigStore(dbPath);
        AgentConfig config = (configOverride ?? configStore.Load()).Clone();
        foreach (LlmProfile profile in config.LlmProfiles)
        {
            profile.ApiKey = string.Empty;
        }

        foreach (McpServerProfile profile in config.McpServers)
        {
            profile.Token = string.Empty;
        }

        var sessionStore = new SessionStore(dbPath);
        var memoryStore = new ActionChainMemoryStore(dbPath);
        var package = new AgentBackupPackage
        {
            FormatVersion = 1,
            ExportedAt = DateTime.Now,
            Config = config,
            Sessions = sessionStore.LoadAll().ToList(),
            ActionChains = memoryStore.GetAll(),
        };

        string json = JsonSerializer.Serialize(package, AgentJson.Options);
        string temp = fullTarget + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, json + Environment.NewLine, new UTF8Encoding(false));
        File.Move(temp, fullTarget, true);
    }

    public static AgentImportResult ImportJson(string sourcePath, string? databasePath = null)
    {
        string fullSource = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException("找不到导入文件。", fullSource);
        }

        AgentBackupPackage? package = JsonSerializer.Deserialize<AgentBackupPackage>(
            File.ReadAllText(fullSource, Encoding.UTF8), AgentJson.Options);
        if (package is null)
        {
            throw new InvalidOperationException("导入文件内容为空或格式无效。");
        }

        if (package.FormatVersion < 1 || package.FormatVersion > 1)
        {
            throw new InvalidOperationException($"不支持的导入文件版本：{package.FormatVersion}。");
        }

        var result = new AgentImportResult();
        string dbPath = AgentDatabase.ResolvePath(databasePath);
        ConfigStore configStore = new(dbPath);
        AgentConfig existingConfig = configStore.Load();
        AgentConfig importedConfig = MergeConfig(existingConfig, package.Config ?? new AgentConfig(), result);
        ConfigStore.Normalize(importedConfig);
        configStore.Save(importedConfig);

        var sessionStore = new SessionStore(dbPath);
        foreach (SessionRecord session in package.Sessions ?? new List<SessionRecord>())
        {
            if (string.IsNullOrWhiteSpace(session.Id))
            {
                session.Id = AgentIds.NewId();
            }

            session.Messages ??= new List<ChatMessage>();
            try
            {
                sessionStore.Save(session);
                result.Sessions++;
                result.Messages += session.Messages.Count;
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"会话“{session.Title}”导入失败：{ex.Message}");
            }
        }

        var memoryStore = new ActionChainMemoryStore(dbPath);
        foreach (ActionChainMemory memory in package.ActionChains ?? new List<ActionChainMemory>())
        {
            try
            {
                ActionChainMemory? existingByName = memoryStore.GetByName(memory.Name);
                if (existingByName is not null)
                {
                    memory.Id = existingByName.Id;
                    memory.CreatedAt = existingByName.CreatedAt;
                    memory.UsageCount = Math.Max(memory.UsageCount, existingByName.UsageCount);
                }

                memoryStore.Save(memory);
                result.ActionChains++;
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"动作链“{memory.Name}”导入失败：{ex.Message}");
            }
        }

        return result;
    }

    private static AgentConfig MergeConfig(AgentConfig existing, AgentConfig imported, AgentImportResult result)
    {
        AgentConfig merged = imported.Clone();

        foreach (LlmProfile profile in merged.LlmProfiles)
        {
            LlmProfile? match = existing.LlmProfiles.FirstOrDefault(p => p.Id == profile.Id) ??
                                existing.LlmProfiles.FirstOrDefault(p =>
                                    string.Equals(p.BaseUrl, profile.BaseUrl, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(p.Model, profile.Model, StringComparison.OrdinalIgnoreCase));
            if (match is not null && string.IsNullOrWhiteSpace(profile.ApiKey))
            {
                profile.ApiKey = match.ApiKey;
            }
        }

        foreach (McpServerProfile profile in merged.McpServers)
        {
            McpServerProfile? match = existing.McpServers.FirstOrDefault(p => p.Id == profile.Id) ??
                                      existing.McpServers.FirstOrDefault(p =>
                                          string.Equals(p.Url, profile.Url, StringComparison.OrdinalIgnoreCase) &&
                                          string.Equals(p.Username, profile.Username, StringComparison.OrdinalIgnoreCase));
            if (match is not null && string.IsNullOrWhiteSpace(profile.Token))
            {
                profile.Token = match.Token;
            }
        }

        // Keep local profiles that are not present in the imported package.
        foreach (LlmProfile local in existing.LlmProfiles)
        {
            bool exists = merged.LlmProfiles.Any(p =>
                p.Id == local.Id ||
                (string.Equals(p.BaseUrl, local.BaseUrl, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(p.Name, local.Name, StringComparison.OrdinalIgnoreCase)));
            if (!exists)
            {
                merged.LlmProfiles.Add(local.Clone());
            }
        }

        foreach (McpServerProfile local in existing.McpServers)
        {
            bool exists = merged.McpServers.Any(p =>
                p.Id == local.Id ||
                (string.Equals(p.Url, local.Url, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(p.Name, local.Name, StringComparison.OrdinalIgnoreCase)));
            if (!exists)
            {
                merged.McpServers.Add(local.Clone());
            }
        }

        result.LlmProfiles = merged.LlmProfiles.Count;
        result.McpServers = merged.McpServers.Count;
        return merged;
    }
}

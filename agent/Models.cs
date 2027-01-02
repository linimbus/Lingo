using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LingoAgent;

public sealed class AgentConfig
{
    public List<LlmProfile> LlmProfiles { get; set; } = new();

    public List<McpServerProfile> McpServers { get; set; } = new();

    public string DefaultLlmId { get; set; } = string.Empty;

    public string DefaultMcpServerId { get; set; } = string.Empty;

    public string VoiceLanguage { get; set; } = string.Empty;

    public bool VoiceAutoSend { get; set; } = false;

    public int MaxSteps { get; set; } = 30;

    public int MaxRetriesPerAction { get; set; } = 2;

    public bool SaveScreenshots { get; set; } = true;

    public bool LoopGuardEnabled { get; set; } = true;

    public bool ConfirmSensitiveActions { get; set; } = true;

    public int ArtifactRetentionDays { get; set; } = 30;

    public string Proxy { get; set; } = string.Empty;

    public AgentConfig Clone()
    {
        return new AgentConfig
        {
            LlmProfiles = LlmProfiles.Select(p => p.Clone()).ToList(),
            McpServers = McpServers.Select(p => p.Clone()).ToList(),
            DefaultLlmId = DefaultLlmId,
            DefaultMcpServerId = DefaultMcpServerId,
            VoiceLanguage = VoiceLanguage,
            VoiceAutoSend = VoiceAutoSend,
            MaxSteps = MaxSteps,
            MaxRetriesPerAction = MaxRetriesPerAction,
            SaveScreenshots = SaveScreenshots,
            LoopGuardEnabled = LoopGuardEnabled,
            ConfirmSensitiveActions = ConfirmSensitiveActions,
            ArtifactRetentionDays = ArtifactRetentionDays,
            Proxy = Proxy,
        };
    }
}

public sealed class LlmProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "本地 9B 模型";

    public string BaseUrl { get; set; } = "http://127.0.0.1:11434/v1";

    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public int ContextWindow { get; set; } = 8192;

    public double Temperature { get; set; } = 0.2;

    public int MaxTokens { get; set; } = 1024;

    public int TimeoutMs { get; set; } = 120000;

    public bool JsonMode { get; set; } = false;

    public string FallbackProfileId { get; set; } = string.Empty;

    public LlmProfile Clone()
    {
        return new LlmProfile
        {
            Id = Id,
            Name = Name,
            BaseUrl = BaseUrl,
            ApiKey = ApiKey,
            Model = Model,
            ContextWindow = ContextWindow,
            Temperature = Temperature,
            MaxTokens = MaxTokens,
            TimeoutMs = TimeoutMs,
            JsonMode = JsonMode,
            FallbackProfileId = FallbackProfileId,
        };
    }
}

public sealed class McpServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "本地 lingo-mcp";

    public string Url { get; set; } = "http://127.0.0.1:8765/mcp";

    public string AuthMode { get; set; } = "none";

    public string Username { get; set; } = "lingo";

    public string Token { get; set; } = string.Empty;

    public int TimeoutMs { get; set; } = 120000;

    public McpServerProfile Clone()
    {
        return new McpServerProfile
        {
            Id = Id,
            Name = Name,
            Url = Url,
            AuthMode = AuthMode,
            Username = Username,
            Token = Token,
            TimeoutMs = TimeoutMs,
        };
    }
}

public sealed class ChatMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime Timestamp { get; set; } = DateTime.Now;

    public string Role { get; set; } = "assistant";

    public string Content { get; set; } = string.Empty;

    public string? ScreenshotPath { get; set; }
}

public sealed class SessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Title { get; set; } = "新会话";

    public string LlmProfileId { get; set; } = string.Empty;

    public string McpServerId { get; set; } = string.Empty;

    public bool Archived { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public string ContextSummary { get; set; } = string.Empty;

    /// <summary>Number of leading session messages already folded into ContextSummary.</summary>
    public int ContextCompressedCount { get; set; }

    /// <summary>Serialized successful trajectory of the latest task for user-triggered action-chain creation.</summary>
    public string LastTrajectoryJson { get; set; } = string.Empty;

    public string CheckpointGoal { get; set; } = string.Empty;

    public string CheckpointTaskId { get; set; } = string.Empty;

    public int CheckpointStep { get; set; }

    public DateTime? CheckpointUpdatedAt { get; set; }

    [JsonIgnore]
    public bool HasCheckpoint => !string.IsNullOrWhiteSpace(CheckpointGoal);

    public List<ChatMessage> Messages { get; set; } = new();
}

public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public static class AgentIds
{
    public static string NewId()
    {
        return Guid.NewGuid().ToString("N");
    }
}

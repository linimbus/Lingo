using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LingoAgent;

public enum AgentTaskStatus
{
    Idle,
    Queued,
    Running,
    WaitingHuman,
    Completed,
    Failed,
    Cancelled,
}

public enum AgentEventKind
{
    User,
    Assistant,
    Thought,
    Action,
    ActionResult,
    Observation,
    Verification,
    Retry,
    StrategySwitch,
    LoopGuard,
    WaitingHuman,
    TaskState,
    Error,
    Info,
    ContextUsage,
}

public sealed record ContextUsageInfo(
    int UsedTokens,
    int ContextWindow,
    int Percent,
    int ActiveMessages,
    int CompressedMessages);

public sealed record ContextCompressionResult(
    bool Success,
    string Message,
    ContextUsageInfo Usage);

public sealed record AgentEvent(
    string SessionId,
    AgentEventKind Kind,
    string Text,
    bool IsError = false,
    string? ScreenshotPath = null,
    AgentTaskStatus? Status = null);

public sealed record ScreenBounds(int X, int Y, int Width, int Height);

public sealed class Observation
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public bool SecureDesktop { get; init; }

    public string ForegroundProcess { get; init; } = string.Empty;

    public string ForegroundTitle { get; init; } = string.Empty;

    public ScreenBounds VirtualScreen { get; init; } = new(0, 0, 0, 0);

    public string OcrText { get; init; } = string.Empty;

    public string ElementsSummary { get; init; } = string.Empty;

    public string WindowsSummary { get; init; } = string.Empty;

    public string PopupSummary { get; init; } = string.Empty;

    public string StateHash { get; init; } = string.Empty;

    public string? ScreenshotPath { get; init; }

    public string? ModelError { get; init; }

    public string ToPromptText(int maxChars = 4200)
    {
        var sb = new StringBuilder();
        sb.AppendLine("当前环境：");
        sb.AppendLine($"- 时间：{Timestamp:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 前台进程：{ForegroundProcess}");
        sb.AppendLine($"- 前台窗口标题：{ForegroundTitle}");
        sb.AppendLine($"- 安全桌面/锁屏：{(SecureDesktop ? "是（键鼠输入会被 Windows 阻止，需要人工接管）" : "否")}");
        sb.AppendLine($"- 虚拟屏幕：x={VirtualScreen.X}, y={VirtualScreen.Y}, width={VirtualScreen.Width}, height={VirtualScreen.Height}");
        if (!string.IsNullOrWhiteSpace(ModelError))
        {
            sb.AppendLine($"- 元素识别模型状态：{ModelError}");
        }

        if (!string.IsNullOrWhiteSpace(PopupSummary))
        {
            sb.AppendLine();
            sb.AppendLine("检测到的弹窗/通知候选：");
            sb.AppendLine(PopupSummary);
        }

        if (!string.IsNullOrWhiteSpace(WindowsSummary))
        {
            sb.AppendLine();
            sb.AppendLine("可见窗口（部分）：");
            sb.AppendLine(WindowsSummary);
        }

        if (!string.IsNullOrWhiteSpace(OcrText))
        {
            sb.AppendLine();
            sb.AppendLine("界面 OCR 文本：");
            sb.AppendLine(OcrText);
        }

        if (!string.IsNullOrWhiteSpace(ElementsSummary))
        {
            sb.AppendLine();
            sb.AppendLine("可交互 UI 元素：");
            sb.AppendLine(ElementsSummary);
        }

        string text = sb.ToString();
        if (text.Length > maxChars)
        {
            text = text[..maxChars] + "\n…（观察内容已截断）";
        }

        return text;
    }
}

public sealed class AgentDecision
{
    public string Decision { get; init; } = "act";

    public string Thought { get; init; } = string.Empty;

    public string Expected { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public string MemoryName { get; init; } = string.Empty;

    public string MemorySummary { get; init; } = string.Empty;

    public List<JsonObject> Actions { get; init; } = new();
}

public sealed record HumanTakeoverResult(string Action, string? Instruction);

public sealed class AgentValidationException : Exception
{
    public AgentValidationException(string message) : base(message)
    {
    }
}

public static class JsonText
{
    public static string? ExtractJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewLine = trimmed.IndexOf('\n');
            if (firstNewLine >= 0)
            {
                trimmed = trimmed[(firstNewLine + 1)..];
            }

            int fence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0)
            {
                trimmed = trimmed[..fence];
            }

            trimmed = trimmed.Trim();
        }

        int start = trimmed.IndexOf('{');
        int end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        return trimmed[start..(end + 1)];
    }

    public static bool TryParseObject(string? json, out JsonObject? result, out string? error)
    {
        result = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "内容为空";
            return false;
        }

        try
        {
            JsonNode? node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (node is not JsonObject obj)
            {
                error = "必须是 JSON 对象";
                return false;
            }

            result = obj;
            return true;
        }
        catch (JsonException ex)
        {
            error = "JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    public static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue(out int intValue))
            {
                value = intValue;
                return true;
            }

            if (jsonValue.TryGetValue(out double doubleValue) &&
                doubleValue >= int.MinValue && doubleValue <= int.MaxValue)
            {
                value = (int)Math.Round(doubleValue);
                return true;
            }
        }

        return false;
    }

    public static string? GetString(JsonObject obj, string name)
    {
        return obj[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }

    public static void SetString(JsonObject obj, string name, string value)
    {
        obj[name] = value;
    }
}

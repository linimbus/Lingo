using System.Text;

namespace LingoAgent;

/// <summary>Builds compact prompts and maintains rolling context summaries for small (9B) models.</summary>
public static class ContextBuilder
{
    public const string SystemPrompt = """
你是 LinGo Agent，一个在 Windows 桌面上执行任务的 GUI 自动化 Agent。你可以观察当前界面并通过 lingo-mcp 动作链操作窗口、鼠标和键盘。

你的工作方式：
1. 根据用户任务、当前界面观察和历史步骤，决定下一步行动。
2. 每次只输出一个 JSON 对象，不要输出 Markdown 代码块或 JSON 之外的任何文字。
3. 动作必须来自允许的动作列表，坐标必须来自当前观察结果或界面元素的 screenCenterX/screenCenterY。
4. 如果出现弹窗、确认框、错误提示或权限提示，优先处理或询问用户。
5. 如果任务已经完成，返回 decision="finish" 并给出简洁结果。
6. 如果需要用户登录、输入密码/验证码、确认危险操作，或无法继续，返回 decision="ask_human"。
7. 如果提供的“已验证动作链长期记忆”中有合适动作链，可以直接返回 decision="memory" 并填写 memoryName，由系统通过 MCP 直接执行整条动作链。
8. 当用户要求保存/修改已验证动作链，或任务中形成可复用的固定动作链时，可以返回 decision="remember" 提出新建或更新记忆；系统会先询问用户确认，只有用户确认后才会写入/修改 SQLite 长期记忆。若数据库已有同名记忆，则作为更新提案。

输出 JSON 格式：
{
  "thought": "简短决策理由",
  "decision": "act" | "memory" | "remember" | "finish" | "ask_human",
  "actions": [
    { "action": "click", "x": 100, "y": 200 }
  ],
  "memoryName": "decision=memory/remember 时的动作链名称",
  "memorySummary": "decision=remember 时的简要概要说明",
  "expected": "执行动作后预期的界面变化",
  "message": "finish 时给用户的最终回复；ask_human 时给用户的说明"
}

说明：
- decision="act" 时 actions 为 1~3 个顺序动作；decision="remember" 为 1~30 个动作步骤。
- decision="memory" 只需 memoryName；decision="finish"/"ask_human" 时 actions 可为空。
- 不要编造坐标；元素坐标优先使用 screenCenterX/screenCenterY。

常用动作（其他字段可省略）：
- observe: { "action":"observe", "mode":"all|windows|env", "query":"可选过滤词", "window":{"process":"..."}, "region":{"x":0,"y":0,"width":800,"height":600}, "savePath":"可选截图路径" }；默认 all 一次返回环境+OCR+融合元素+窗口，query 同时过滤文本和元素。
- click: { "action":"click", "x":123, "y":456, "button":"left|right|middle", "count":1 }；count=2 双击，button=right 右键，省略坐标点击当前位置。
- move: { "action":"move", "x":123, "y":456, "durationMs":200 }
- drag: { "action":"drag", "from":{"x":100,"y":200}, "to":{"x":300,"y":400} }
- scroll: { "action":"scroll", "delta":-3, "x":500, "y":400, "horizontal":false }
- type: { "action":"type", "text":"文字", "submit":"Enter" }；submit 可省略，填写后输入完自动按键。
- key: { "action":"key", "keys":"Ctrl+S", "repeat":1 }（禁止 Win 键、Alt+F4、Ctrl+Alt+Del）
- launch: { "action":"launch", "target":"notepad.exe", "args":[], "wait":{"process":"notepad","title":"..."}, "focus":true }；程序名自动按 App Paths/PATH 解析，等待窗口和聚焦自动完成。
- window: { "action":"window", "operation":"focus|close|minimize|maximize|restore|move|resize", "window":{"process":"notepad","title":"..."}, "x":100, "y":100, "width":900, "height":600 }
- wait-for: { "action":"wait-for", "window":{"title":"..."}, "text":"可选", "element":"可选", "gone":false, "timeout":5000 }
- clipboard: { "action":"clipboard", "operation":"get|setText|setFiles|clear|paste", "text":"可选", "files":[] }
- file: { "action":"file", "operation":"write|mkdir|rename|delete", "path":"D:\\...", "to":"可选目标路径", "mode":"create|overwrite|append", "content":"文本", "parents":false, "overwrite":false, "recursive":false, "encoding":"utf-8" }；系统目录和磁盘根目录禁止操作。
- wait: { "action":"wait", "ms":500 }

全局可选 vision: {"language":"zh-CN","backend":"auto|cpu|directml","cache":true,"ocrModelTier":"small|mobile|server"}；window 选择器字段：process/title/class/hwnd。
请严格只输出合法 JSON。
""";

    public static List<LlmMessage> BuildMessages(
        SessionRecord session,
        string currentGoal,
        Observation observation,
        string feedback,
        int maxContextTokens,
        IReadOnlyList<ActionChainMemory>? memories = null)
    {
        var messages = new List<LlmMessage>
        {
            new("system", SystemPrompt),
        };

        int tokenBudget = Math.Clamp(maxContextTokens, 512, 900_000);
        int systemTokens = TokenEstimator.EstimateTokens(SystemPrompt);
        int contextBudgetTokens = Math.Max(512, tokenBudget - systemTokens);
        int maxContextChars = Math.Clamp(contextBudgetTokens * 2, 2000, 1_800_000);
        int observationBudgetChars = Math.Clamp(contextBudgetTokens * 2 * 45 / 100, 2400, 12000);
        string observationText = observation.ToPromptText(observationBudgetChars);

        var context = new StringBuilder();
        context.AppendLine("=== 任务目标 ===");
        context.AppendLine(currentGoal);
        if (!string.IsNullOrWhiteSpace(session.ContextSummary))
        {
            context.AppendLine();
            context.AppendLine("=== 历史摘要（压缩） ===");
            context.AppendLine(session.ContextSummary);
        }

        int recentLimit = Math.Clamp(contextBudgetTokens / 500, 10, 60);
        int perMessageChars = Math.Clamp(contextBudgetTokens * 2 / 30, 600, 4000);
        context.AppendLine();
        context.AppendLine("=== 最近对话/步骤 ===");
        IReadOnlyList<ChatMessage> recent = session.Messages
            .Skip(Math.Clamp(session.ContextCompressedCount, 0, session.Messages.Count))
            .Where(m => m.Role is "user" or "assistant" or "action" or "verification" or "error" or "thought")
            .TakeLast(recentLimit)
            .ToList();
        foreach (ChatMessage message in recent)
        {
            string content = message.Content.Replace("\r", " ").Replace("\n", " ").Trim();
            if (content.Length > perMessageChars)
            {
                content = content[..perMessageChars] + "…";
            }

            context.AppendLine($"[{message.Role}] {content}");
        }

        context.AppendLine();
        context.AppendLine("=== 当前界面观察 ===");
        context.AppendLine(observationText);

        if (memories is { Count: > 0 })
        {
            context.AppendLine();
            context.AppendLine("=== 已验证动作链长期记忆（可用于 decision=\"memory\"） ===");
            int included = 0;
            int memoryBudget = Math.Clamp(maxContextChars / 12, 2600, 16000);
            int used = 0;
            foreach (ActionChainMemory memory in memories.OrderByDescending(m => m.UsageCount).ThenByDescending(m => m.UpdatedAt))
            {
                string chain = memory.ChainJson.Replace("\r", " ").Replace("\n", " ").Trim();
                if (chain.Length > 700)
                {
                    chain = chain[..700] + "…";
                }

                string line = $"- 名称：{memory.Name}\n  概要：{memory.Summary}\n  动作链：{chain}";
                if (used + line.Length > memoryBudget && included > 0)
                {
                    break;
                }

                context.AppendLine(line);
                used += line.Length;
                included++;
                if (included >= 8)
                {
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(feedback))
        {
            context.AppendLine();
            context.AppendLine("=== 上一步反馈/异常（请据此修正策略） ===");
            context.AppendLine(feedback);
        }

        string contextText = context.ToString();
        if (TokenEstimator.EstimateTokens(contextText) > contextBudgetTokens)
        {
            // Keep the latest observation and feedback; trim older context first.
            string tail = "=== 当前界面观察 ===\n" + observationText +
                          (string.IsNullOrWhiteSpace(feedback) ? string.Empty : "\n\n=== 上一步反馈/异常（请据此修正策略） ===\n" + feedback);
            int tailTokens = TokenEstimator.EstimateTokens(tail);
            if (tailTokens >= contextBudgetTokens)
            {
                contextText = TokenEstimator.TruncateToTokenBudget(tail, contextBudgetTokens, keepTail: false);
            }
            else
            {
                int markerIndex = contextText.IndexOf("=== 当前界面观察 ===", StringComparison.Ordinal);
                string head = markerIndex > 0 ? contextText[..markerIndex] : contextText;
                int headTokens = Math.Max(0, contextBudgetTokens - tailTokens - 16);
                string truncatedHead = TokenEstimator.TruncateToTokenBudget(head, headTokens, keepTail: false);
                contextText = truncatedHead + "\n…（较早上下文已压缩，按 token 预算裁剪）\n\n" + tail;
            }
        }

        messages.Add(new LlmMessage("user", contextText));
        return messages;
    }

    public static int EstimateUsedTokens(SessionRecord session, string? currentGoal = null)
    {
        int tokens = TokenEstimator.EstimateTokens(SystemPrompt);
        if (!string.IsNullOrWhiteSpace(currentGoal))
        {
            tokens += TokenEstimator.EstimateTokens(currentGoal) + 8;
        }

        if (!string.IsNullOrWhiteSpace(session.ContextSummary))
        {
            tokens += TokenEstimator.EstimateTokens(session.ContextSummary) + 16;
        }

        int start = Math.Clamp(session.ContextCompressedCount, 0, session.Messages.Count);
        foreach (ChatMessage message in session.Messages.Skip(start))
        {
            if (message.Role is not ("user" or "assistant" or "action" or "verification" or "error" or "thought"))
            {
                continue;
            }

            tokens += TokenEstimator.EstimateTokens(message.Content) + 8;
        }

        // Reserve a small allowance for current observation, memories and prompt scaffolding.
        tokens += 600;
        return Math.Max(1, tokens);
    }

    public static void UpdateSummary(SessionRecord session, string line, int maxChars = 2400)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        string clean = line.Replace("\r", " ").Replace("\n", " ").Trim();
        if (clean.Length > 500)
        {
            clean = clean[..500] + "…";
        }

        string existing = (session.ContextSummary ?? string.Empty).Trim();
        string updated = string.IsNullOrEmpty(existing)
            ? "- " + clean
            : existing + "\n- " + clean;
        if (updated.Length > maxChars)
        {
            updated = updated[^maxChars..];
            int newline = updated.IndexOf('\n');
            if (newline > 0)
            {
                updated = updated[(newline + 1)..];
            }
        }

        session.ContextSummary = updated;
    }
}

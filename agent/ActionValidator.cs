using System.Text.Json;
using System.Text.Json.Nodes;

namespace LingoAgent;

/// <summary>Validates and sanitizes LLM decisions before they are sent to lingo-mcp.</summary>
public sealed class ActionValidator
{
    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "observe", "click", "move", "drag", "scroll", "type", "key", "launch", "window",
        "wait-for", "clipboard", "file", "wait",
        // Legacy action aliases remain accepted for stored memories/older prompts.
        "dblclick", "rightclick", "mousedown", "mouseup", "hover", "cursor",
        "keydown", "keyup", "focus", "close", "minimize", "maximize", "restore",
        "window-move", "window-resize", "paste", "info", "windows", "ocr", "elements",
        "find-text", "find-element", "analyze", "screenshot",
    };

    private static readonly HashSet<string> ForbiddenStepKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "steps", "dataDir", "output", "outputPath", "dryRun", "allowActions", "denyActions",
        "blockDangerousKeys", "timeoutMs", "delayBetweenMs", "defaultDelayMs",
    };

    public AgentDecision ParseAndValidate(string llmContent, ScreenBounds screen)
    {
        string? extracted = JsonText.ExtractJsonObject(llmContent);
        if (extracted is null)
        {
            throw new AgentValidationException("模型未返回 JSON 对象。");
        }

        if (!JsonText.TryParseObject(extracted, out JsonObject? root, out string? error) || root is null)
        {
            throw new AgentValidationException(error ?? "模型返回的 JSON 无效。");
        }

        string decision = (JsonText.GetString(root, "decision") ?? "act").Trim().ToLowerInvariant();
        if (decision is not ("act" or "memory" or "remember" or "finish" or "ask_human"))
        {
            throw new AgentValidationException($"未知 decision：{decision}（只允许 act / memory / remember / finish / ask_human）。");
        }

        string thought = (JsonText.GetString(root, "thought") ?? string.Empty).Trim();
        string expected = (JsonText.GetString(root, "expected") ?? string.Empty).Trim();
        string message = (JsonText.GetString(root, "message") ?? string.Empty).Trim();
        string memoryName = (JsonText.GetString(root, "memoryName") ?? string.Empty).Trim();
        string memorySummary = (JsonText.GetString(root, "memorySummary") ?? string.Empty).Trim();
        if (thought.Length > 2000)
        {
            thought = thought[..2000];
        }

        if (expected.Length > 1000)
        {
            expected = expected[..1000];
        }

        if (message.Length > 8000)
        {
            message = message[..8000];
        }

        var actions = new List<JsonObject>();
        if (decision is "act" or "remember")
        {
            JsonArray? actionArray = root["actions"] as JsonArray;
            if (actionArray is null && JsonText.GetString(root, "action") is not null)
            {
                JsonObject single = root.DeepClone().AsObject();
                single.Remove("decision");
                single.Remove("thought");
                single.Remove("expected");
                single.Remove("message");
                single.Remove("memoryName");
                single.Remove("memorySummary");
                actionArray = new JsonArray(single);
            }

            int maxActions = decision == "remember" ? 30 : 3;
            if (actionArray is null || actionArray.Count == 0)
            {
                throw new AgentValidationException(
                    decision == "remember"
                        ? "decision=remember 时必须在 actions 中给出至少 1 个动作步骤。"
                        : "decision=act 时必须在 actions 中给出至少 1 个动作。");
            }

            if (actionArray.Count > maxActions)
            {
                throw new AgentValidationException(
                    decision == "remember"
                        ? $"保存动作链最多允许 {maxActions} 个步骤。"
                        : "单次最多允许 3 个连续动作，请拆分为更小的步骤。");
            }

            foreach (JsonNode? node in actionArray)
            {
                if (node is not JsonObject actionObject)
                {
                    throw new AgentValidationException("actions 数组元素必须是对象。");
                }

                actions.Add(ValidateAction(actionObject, screen));
            }
        }

        if (decision == "memory" && string.IsNullOrWhiteSpace(memoryName))
        {
            throw new AgentValidationException("decision=memory 时必须提供 memoryName（已验证动作链名称）。");
        }

        if (decision == "remember")
        {
            if (string.IsNullOrWhiteSpace(memoryName))
            {
                throw new AgentValidationException("decision=remember 时必须提供 memoryName。");
            }

            if (string.IsNullOrWhiteSpace(memorySummary))
            {
                throw new AgentValidationException("decision=remember 时必须提供 memorySummary（简要概要说明）。");
            }

            if (memoryName.Length > 120)
            {
                throw new AgentValidationException("memoryName 不能超过 120 个字符。");
            }

            if (memorySummary.Length > 1000)
            {
                throw new AgentValidationException("memorySummary 不能超过 1000 个字符。");
            }
        }
        else if (decision == "finish" && string.IsNullOrWhiteSpace(message))
        {
            message = "任务已完成。";
        }
        else if (decision == "ask_human" && string.IsNullOrWhiteSpace(message))
        {
            message = "当前步骤需要人工确认或接管。";
        }

        return new AgentDecision
        {
            Decision = decision,
            Thought = thought,
            Expected = expected,
            Message = message,
            MemoryName = memoryName,
            MemorySummary = memorySummary,
            Actions = actions,
        };
    }

    private static JsonObject ValidateAction(JsonObject source, ScreenBounds screen)
    {
        string action = (JsonText.GetString(source, "action") ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        if (action.Length == 0)
        {
            throw new AgentValidationException("动作缺少 action 字段。");
        }

        if (!AllowedActions.Contains(action))
        {
            throw new AgentValidationException($"动作 '{action}' 不在 Agent 允许的动作列表中。");
        }

        foreach (KeyValuePair<string, JsonNode?> property in source)
        {
            if (ForbiddenStepKeys.Contains(property.Key))
            {
                throw new AgentValidationException($"动作中包含禁止字段：{property.Key}");
            }
        }

        var step = source.DeepClone().AsObject();
        step["action"] = action;

        switch (action)
        {
            case "click":
            case "dblclick":
            case "rightclick":
            case "mousedown":
            case "mouseup":
            case "move":
            case "hover":
                RequirePoint(step, screen, action);
                break;
            case "cursor":
                if (step.ContainsKey("x") || step.ContainsKey("y"))
                {
                    RequirePoint(step, screen, action);
                }

                break;
            case "drag":
                ValidateDrag(step, screen);
                break;
            case "scroll":
                if (!JsonText.TryGetInt(step["delta"], out int delta) || delta < -100 || delta > 100)
                {
                    throw new AgentValidationException("scroll 需要 delta 整数（-100 到 100）。");
                }

                if (step.ContainsKey("x") || step.ContainsKey("y"))
                {
                    RequirePoint(step, screen, action);
                }

                break;
            case "type":
                string? text = JsonText.GetString(step, "text");
                if (string.IsNullOrEmpty(text))
                {
                    throw new AgentValidationException("type 动作需要非空的 text 字段。");
                }

                if (text.Length > 10000)
                {
                    throw new AgentValidationException("type 文本长度不能超过 10000 字符。");
                }

                if (step.ContainsKey("textFile") || step.ContainsKey("file") || step.ContainsKey("base64"))
                {
                    throw new AgentValidationException("Agent 模式禁止 type 使用文件或 base64 输入。");
                }

                break;
            case "key":
            case "keydown":
            case "keyup":
                string? keys = JsonText.GetString(step, "keys");
                if (string.IsNullOrWhiteSpace(keys))
                {
                    throw new AgentValidationException($"{action} 需要 keys 字段。");
                }

                if (IsDangerousKeyCombo(keys))
                {
                    throw new AgentValidationException($"安全策略禁止危险按键组合：{keys}");
                }

                break;
            case "wait":
                if (!JsonText.TryGetInt(step["ms"], out int ms) || ms < 0 || ms > 120000)
                {
                    throw new AgentValidationException("wait 需要 ms（0 到 120000）。");
                }

                break;
            case "launch":
                if (string.IsNullOrWhiteSpace(JsonText.GetString(step, "target")))
                {
                    throw new AgentValidationException("launch 需要 target。");
                }

                break;
            case "observe":
                string? mode = (JsonText.GetString(step, "mode") ?? "all").Trim().ToLowerInvariant();
                if (mode is not ("all" or "windows" or "env"))
                {
                    throw new AgentValidationException("observe mode 只能是 all、windows 或 env。");
                }

                break;
            case "window":
                string operation = (JsonText.GetString(step, "operation") ?? "focus")
                    .Trim().ToLowerInvariant().Replace('_', '-');
                if (operation is not ("focus" or "close" or "minimize" or "maximize" or "restore" or "move" or "resize"))
                {
                    throw new AgentValidationException(
                        "window 需要 operation：focus/close/minimize/maximize/restore/move/resize。");
                }

                if (!HasAnyWindowSelector(step))
                {
                    throw new AgentValidationException("window 需要 window 对象（process/title/class/hwnd）。");
                }

                if (operation == "move")
                {
                    RequireInt(step, "x");
                    RequireInt(step, "y");
                }
                else if (operation == "resize")
                {
                    if (!JsonText.TryGetInt(step["width"], out int width) || width <= 0 ||
                        !JsonText.TryGetInt(step["height"], out int height) || height <= 0)
                    {
                        throw new AgentValidationException("window resize 需要正的 width 和 height。");
                    }
                }

                break;
            case "clipboard":
                string clipOp = (JsonText.GetString(step, "operation") ?? "get").Trim().ToLowerInvariant();
                if (clipOp is not ("get" or "clear" or "settext" or "setfiles" or "paste"))
                {
                    throw new AgentValidationException(
                        "clipboard operation 只能是 get/setText/setFiles/clear/paste。");
                }

                break;
            case "file":
                string fileOp = (JsonText.GetString(step, "operation") ?? string.Empty).Trim().ToLowerInvariant();
                if (fileOp is not ("write" or "mkdir" or "rename" or "delete"))
                {
                    throw new AgentValidationException(
                        "file operation 只能是 write、mkdir、rename 或 delete。");
                }

                if (string.IsNullOrWhiteSpace(JsonText.GetString(step, "path")))
                {
                    throw new AgentValidationException("file 需要 path。");
                }

                if (fileOp == "rename" && string.IsNullOrWhiteSpace(JsonText.GetString(step, "to")))
                {
                    throw new AgentValidationException("file rename 需要 to。");
                }

                if (fileOp == "write")
                {
                    string writeMode = (JsonText.GetString(step, "mode") ?? "create").Trim().ToLowerInvariant();
                    if (writeMode is not ("create" or "overwrite" or "append"))
                    {
                        throw new AgentValidationException("file write mode 只能是 create、overwrite 或 append。");
                    }
                }

                break;
            case "wait-for":
                if (!HasAnyWindowSelector(step) &&
                    string.IsNullOrWhiteSpace(JsonText.GetString(step, "text")) &&
                    string.IsNullOrWhiteSpace(JsonText.GetString(step, "element")) &&
                    string.IsNullOrWhiteSpace(JsonText.GetString(step, "elementLabel")))
                {
                    throw new AgentValidationException("wait-for 需要 window、text 或 element。");
                }

                break;
            case "window-move":
                RequireInt(step, "x");
                RequireInt(step, "y");
                break;
            case "window-resize":
                if (!JsonText.TryGetInt(step["width"], out int w) || w <= 0 ||
                    !JsonText.TryGetInt(step["height"], out int h) || h <= 0)
                {
                    throw new AgentValidationException("window-resize 需要正的 width 和 height。");
                }

                break;
            case "focus":
            case "close":
            case "minimize":
            case "maximize":
            case "restore":
                if (!HasAnyWindowSelector(step))
                {
                    throw new AgentValidationException($"{action} 需要 process/title/class/hwnd 指定窗口。");
                }

                break;
        }

        return step;
    }

    private static void RequirePoint(JsonObject step, ScreenBounds screen, string action)
    {
        if (!JsonText.TryGetInt(step["x"], out int x) || !JsonText.TryGetInt(step["y"], out int y))
        {
            throw new AgentValidationException($"{action} 需要整数坐标 x 和 y。");
        }

        ValidatePoint(x, y, screen, action);
    }

    private static void ValidateDrag(JsonObject step, ScreenBounds screen)
    {
        if (step["from"] is JsonObject from && step["to"] is JsonObject to)
        {
            ValidatePointObject(from, screen, "drag.from");
            ValidatePointObject(to, screen, "drag.to");
            return;
        }

        if (JsonText.TryGetInt(step["x1"], out int x1) && JsonText.TryGetInt(step["y1"], out int y1) &&
            JsonText.TryGetInt(step["x2"], out int x2) && JsonText.TryGetInt(step["y2"], out int y2))
        {
            ValidatePoint(x1, y1, screen, "drag start");
            ValidatePoint(x2, y2, screen, "drag end");
            return;
        }

        throw new AgentValidationException("drag 需要 from/to 或 x1/y1/x2/y2 坐标。");
    }

    private static void ValidatePointObject(JsonObject point, ScreenBounds screen, string context)
    {
        if (!JsonText.TryGetInt(point["x"], out int x) || !JsonText.TryGetInt(point["y"], out int y))
        {
            throw new AgentValidationException($"{context} 需要整数 x 和 y。");
        }

        ValidatePoint(x, y, screen, context);
    }

    private static void ValidatePoint(int x, int y, ScreenBounds screen, string context)
    {
        if (screen.Width <= 0 || screen.Height <= 0)
        {
            throw new AgentValidationException($"{context}: 当前没有有效的屏幕范围，无法校验坐标。");
        }

        if (x < screen.X || x >= screen.X + screen.Width || y < screen.Y || y >= screen.Y + screen.Height)
        {
            throw new AgentValidationException(
                $"{context}: 坐标 ({x},{y}) 超出屏幕范围 x={screen.X}, y={screen.Y}, width={screen.Width}, height={screen.Height}。");
        }
    }

    private static void RequireInt(JsonObject step, string name)
    {
        if (!JsonText.TryGetInt(step[name], out _))
        {
            throw new AgentValidationException($"动作缺少整数参数 {name}。");
        }
    }

    private static bool HasAnyWindowSelector(JsonObject step)
    {
        if (step["window"] is JsonObject window)
        {
            return !string.IsNullOrWhiteSpace(JsonText.GetString(window, "process")) ||
                   !string.IsNullOrWhiteSpace(JsonText.GetString(window, "title")) ||
                   !string.IsNullOrWhiteSpace(JsonText.GetString(window, "class")) ||
                   !string.IsNullOrWhiteSpace(JsonText.GetString(window, "className")) ||
                   window.ContainsKey("hwnd");
        }

        return !string.IsNullOrWhiteSpace(JsonText.GetString(step, "process")) ||
               !string.IsNullOrWhiteSpace(JsonText.GetString(step, "title")) ||
               !string.IsNullOrWhiteSpace(JsonText.GetString(step, "class")) ||
               !string.IsNullOrWhiteSpace(JsonText.GetString(step, "className")) ||
               step.ContainsKey("hwnd");
    }

    private static bool IsDangerousKeyCombo(string keys)
    {
        string[] parts = keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToArray();
        if (parts.Any(p => p is "win" or "windows" or "meta" or "lwin" or "rwin"))
        {
            return true;
        }

        if (parts.Contains("alt") && parts.Contains("f4"))
        {
            return true;
        }

        if (parts.Contains("ctrl") && parts.Contains("alt") && parts.Contains("del"))
        {
            return true;
        }

        return false;
    }

    public static string Signature(IReadOnlyList<JsonObject> actions)
    {
        return string.Join("|", actions.Select(a => a.ToJsonString(AgentJson.Compact)));
    }
}

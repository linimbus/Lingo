using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LingoAgent;

/// <summary>Semantic post-action verification using expected text evidence, popup detection and UI state deltas.</summary>
public static class VerificationService
{
    private static readonly Regex QuotedTextPattern = new(
        "[\"“「『']([^\"”」』']{1,80})[\"”」』']",
        RegexOptions.Compiled);

    private static readonly HashSet<string> ReadOnlyActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "observe", "info", "windows", "ocr", "elements", "find-text", "find-element", "analyze",
        "screenshot", "wait", "wait-for", "cursor",
    };

    public static bool IsReadOnlyChain(JsonObject chain)
    {
        if (chain["steps"] is not JsonArray steps || steps.Count == 0)
        {
            return false;
        }

        foreach (JsonNode? node in steps)
        {
            if (node is not JsonObject step)
            {
                return false;
            }

            string action = JsonText.GetString(step, "action") ?? string.Empty;
            if (!ReadOnlyActions.Contains(action))
            {
                return false;
            }
        }

        return true;
    }

    public static (bool Passed, string Text) Verify(
        AgentDecision decision, JsonObject chain, Observation before, Observation after)
    {
        if (after.SecureDesktop)
        {
            return (false, "校验未通过：桌面进入锁屏/安全桌面，无法确认动作结果。");
        }

        if (IsReadOnlyChain(chain))
        {
            return (true, "校验通过：只读或等待动作链已执行完成。");
        }

        string expected = decision.Expected ?? string.Empty;
        List<string> expectedTokens = QuotedTextPattern.Matches(expected)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (expectedTokens.Count > 0)
        {
            string corpus = string.Join("\n", after.ForegroundTitle, after.OcrText, after.ElementsSummary);
            string? matched = expectedTokens.FirstOrDefault(t => corpus.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                return (false,
                    $"校验未通过：预期文本 {string.Join("、", expectedTokens.Select(t => $"“{t}”"))} 未在界面 OCR/元素/窗口标题中出现。");
            }

            return (true, $"校验通过：界面中出现预期文本“{matched}”。");
        }

        bool newPopup = !string.IsNullOrWhiteSpace(after.PopupSummary) &&
                        !string.Equals(before.PopupSummary, after.PopupSummary, StringComparison.Ordinal);
        if (newPopup)
        {
            string firstLine = after.PopupSummary.Split('\n')[0].Trim();
            return (false, $"校验未通过：动作后出现新的弹窗/提示：{firstLine}");
        }

        if (string.Equals(before.StateHash, after.StateHash, StringComparison.Ordinal))
        {
            return (false, "校验未通过：动作后界面状态没有变化。");
        }

        return (true, "校验通过：界面状态已发生变化。");
    }
}

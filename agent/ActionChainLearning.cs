using System.Text;
using System.Text.Json.Nodes;

namespace LingoAgent;

/// <summary>A complete action chain compressed from verified steps of a finished task.</summary>
public sealed class LearnedChainCandidate
{
    public string Name { get; init; } = string.Empty;

    public string Summary { get; init; } = string.Empty;

    public string ChainJson { get; init; } = string.Empty;

    public int StepCount { get; init; }

    public int FailedAttempts { get; init; }

    public IReadOnlyList<string> Lessons { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Records task attempts and compresses the verified successful path into a reusable action chain.
/// Failed branches and retry noise are excluded, while concise lessons are kept in the summary.
/// </summary>
public sealed class TaskTrajectory
{
    private const int MaxSteps = 100;
    private const int MaxLessons = 8;

    private readonly string _goal;
    private readonly List<List<JsonObject>> _successfulSegments = new();
    private readonly List<string> _lessons = new();
    private int _failedAttempts;
    private bool _usedExistingMemory;
    private bool _memorySavedDirectly;

    public TaskTrajectory(string goal)
    {
        _goal = goal ?? string.Empty;
    }

    public int FailedAttempts => _failedAttempts;

    public int SuccessfulStepCount => _successfulSegments.Sum(segment => segment.Count);

    public bool UsedExistingMemory => _usedExistingMemory;

    public bool MemorySavedDirectly => _memorySavedDirectly;

    public void MarkUsedExistingMemory()
    {
        _usedExistingMemory = true;
    }

    public void MarkMemorySaved()
    {
        _memorySavedDirectly = true;
    }

    public void RecordSuccess(IEnumerable<JsonObject> actions)
    {
        List<JsonObject> segment = actions
            .Where(action => action is not null)
            .Select(action => action.DeepClone().AsObject())
            .ToList();
        if (segment.Count > 0)
        {
            _successfulSegments.Add(segment);
        }
    }

    public void RecordFailedAttempt(IEnumerable<JsonObject>? actions, string? error, string? context = null)
    {
        _failedAttempts++;
        AddLesson(error, context);
    }

    public void RecordFailure(string? error, string? context = null)
    {
        _failedAttempts++;
        AddLesson(error, context);
    }

    public string ToJson()
    {
        var state = new JsonObject
        {
            ["goal"] = _goal,
            ["failedAttempts"] = _failedAttempts,
            ["lessons"] = new JsonArray(_lessons.Select(lesson => (JsonNode?)JsonValue.Create(lesson)).ToArray()),
            ["successfulSegments"] = new JsonArray(
                _successfulSegments
                    .Select(segment => (JsonNode?)new JsonArray(
                        segment.Select(action => (JsonNode?)action.DeepClone()).ToArray()))
                    .ToArray()),
        };
        return state.ToJsonString(AgentJson.Compact);
    }

    public static TaskTrajectory FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new TaskTrajectory(string.Empty);
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject state)
            {
                return new TaskTrajectory(string.Empty);
            }

            var trajectory = new TaskTrajectory(JsonText.GetString(state, "goal") ?? string.Empty);
            if (state["failedAttempts"] is not null && JsonText.TryGetInt(state["failedAttempts"], out int failed))
            {
                trajectory._failedAttempts = Math.Max(0, failed);
            }

            if (state["lessons"] is JsonArray lessons)
            {
                foreach (JsonNode? lesson in lessons)
                {
                    if (lesson is JsonValue value && value.TryGetValue(out string? text) &&
                        !string.IsNullOrWhiteSpace(text))
                    {
                        trajectory.AddLesson(text, null);
                    }
                }
            }

            if (state["successfulSegments"] is JsonArray segments)
            {
                foreach (JsonNode? segmentNode in segments)
                {
                    if (segmentNode is not JsonArray segment)
                    {
                        continue;
                    }

                    var actions = new List<JsonObject>();
                    foreach (JsonNode? actionNode in segment)
                    {
                        if (actionNode is JsonObject action)
                        {
                            actions.Add(action.DeepClone().AsObject());
                        }
                    }

                    if (actions.Count > 0)
                    {
                        trajectory._successfulSegments.Add(actions);
                    }
                }
            }

            return trajectory;
        }
        catch
        {
            return new TaskTrajectory(string.Empty);
        }
    }

    public bool TryBuildCandidate(out LearnedChainCandidate? candidate, bool allowSingleStep = false)
    {
        candidate = null;
        if (_usedExistingMemory || _memorySavedDirectly)
        {
            return false;
        }

        List<JsonObject> steps = BuildCompressedSteps();
        if (steps.Count == 0)
        {
            return false;
        }

        // A single action with no retry is only offered when the user explicitly asks for a chain.
        if (!allowSingleStep && _failedAttempts == 0 && steps.Count < 2)
        {
            return false;
        }

        var chain = new JsonObject
        {
            ["compact"] = true,
            ["stopOnError"] = true,
            ["steps"] = new JsonArray(steps.Select(step => (JsonNode?)step).ToArray()),
        };
        string chainJson = chain.ToJsonString(AgentJson.Options);
        if (!ActionChainMemoryStore.ValidateChainJson(chainJson, out string normalizedJson, out _, out _))
        {
            return false;
        }

        string goalText = NormalizeWhitespace(_goal);
        if (goalText.Length > 100)
        {
            goalText = goalText[..100] + "…";
        }

        string name = "学习：" + (goalText.Length == 0 ? "任务动作链" : goalText);
        if (name.Length > 120)
        {
            name = name[..120];
        }

        var summary = new StringBuilder();
        summary.Append($"自动整理自任务“{Truncate(goalText, 100)}”：保留 {steps.Count} 个验证成功的动作步骤");
        if (_failedAttempts > 0)
        {
            summary.Append($"，已剔除 {_failedAttempts} 次失败/重试");
        }

        summary.Append('。');
        if (_lessons.Count > 0)
        {
            summary.Append(" 纠错要点：");
            summary.Append(string.Join("；", _lessons.Take(3)));
            summary.Append('。');
        }

        string summaryText = summary.ToString();
        if (summaryText.Length > 1000)
        {
            summaryText = summaryText[..1000];
        }

        candidate = new LearnedChainCandidate
        {
            Name = name,
            Summary = summaryText,
            ChainJson = normalizedJson,
            StepCount = steps.Count,
            FailedAttempts = _failedAttempts,
            Lessons = _lessons.ToList(),
        };
        return true;
    }

    private List<JsonObject> BuildCompressedSteps()
    {
        var compressed = new List<JsonObject>();
        foreach (JsonObject step in _successfulSegments.SelectMany(segment => segment))
        {
            if (compressed.Count > 0 &&
                IsWait(compressed[^1]) &&
                IsWait(step))
            {
                int previousMs = WaitMs(compressed[^1]);
                int currentMs = WaitMs(step);
                JsonObject merged = compressed[^1].DeepClone().AsObject();
                merged["ms"] = Math.Clamp(previousMs + currentMs, 1, 60000);
                compressed[^1] = merged;
                continue;
            }

            compressed.Add(step.DeepClone().AsObject());
        }

        if (compressed.Count > MaxSteps)
        {
            compressed = compressed.Take(MaxSteps).ToList();
        }

        return compressed;
    }

    private static bool IsWait(JsonObject step)
    {
        return string.Equals(JsonText.GetString(step, "action"), "wait", StringComparison.OrdinalIgnoreCase);
    }

    private static int WaitMs(JsonObject step)
    {
        return step["ms"] is not null && JsonText.TryGetInt(step["ms"], out int ms)
            ? Math.Max(0, ms)
            : 0;
    }

    private void AddLesson(string? error, string? context)
    {
        string cleaned = NormalizeWhitespace(error);
        if (cleaned.Length == 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(context))
        {
            cleaned = NormalizeWhitespace(context) + "：" + cleaned;
        }

        if (cleaned.Length > 160)
        {
            cleaned = cleaned[..160] + "…";
        }

        if (_lessons.Count < MaxLessons &&
            !_lessons.Contains(cleaned, StringComparer.Ordinal))
        {
            _lessons.Add(cleaned);
        }
    }

    private static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Truncate(string text, int max)
    {
        return text.Length <= max ? text : text[..max] + "…";
    }
}

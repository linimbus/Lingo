using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LingoAgent;

/// <summary>Owns the observe -> plan -> validate -> act -> verify agent loop for all sessions.</summary>
public sealed class AgentEngine
{
    private readonly ConfigStore _configStore;
    private readonly SessionStore _sessionStore;
    private readonly ActionChainMemoryStore _memoryStore;
    private readonly LlmClient _llmClient = new();
    private readonly ActionValidator _validator = new();
    private readonly SemaphoreSlim _desktopGate = new(1, 1);
    private readonly object _runtimeSync = new();
    private readonly Dictionary<string, SessionRuntime> _runtime = new(StringComparer.Ordinal);
    private AgentConfig _config;

    public AgentEngine(
        ConfigStore configStore, SessionStore sessionStore, AgentConfig config,
        ActionChainMemoryStore? memoryStore = null)
    {
        _configStore = configStore;
        _sessionStore = sessionStore;
        _memoryStore = memoryStore ?? new ActionChainMemoryStore();
        _config = config.Clone();
        ConfigStore.Normalize(_config);
    }

    public ActionChainMemoryStore MemoryStore => _memoryStore;

    public event Action<AgentEvent>? EventRaised;

    public AgentConfig Config => _config;

    public void UpdateConfig(AgentConfig config)
    {
        AgentConfig clone = config.Clone();
        ConfigStore.Normalize(clone);
        _config = clone;
    }

    public AgentTaskStatus GetStatus(string sessionId)
    {
        lock (_runtimeSync)
        {
            return _runtime.TryGetValue(sessionId, out SessionRuntime? runtime)
                ? runtime.Status
                : AgentTaskStatus.Idle;
        }
    }

    public bool IsWaitingHuman(string sessionId)
    {
        lock (_runtimeSync)
        {
            return _runtime.TryGetValue(sessionId, out SessionRuntime? runtime) && runtime.HumanTcs is not null;
        }
    }

    public bool IsBusy(string sessionId)
    {
        lock (_runtimeSync)
        {
            return _runtime.TryGetValue(sessionId, out SessionRuntime? runtime) &&
                   runtime.Status is AgentTaskStatus.Running or AgentTaskStatus.Queued or AgentTaskStatus.WaitingHuman;
        }
    }

    public async Task SendUserMessageAsync(string sessionId, string text)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return;
        }

        SessionRuntime runtime;
        TaskCompletionSource<HumanTakeoverResult>? humanTcs = null;
        lock (_runtimeSync)
        {
            runtime = GetRuntime(sessionId);
            if (runtime.HumanTcs is not null)
            {
                humanTcs = runtime.HumanTcs;
            }
            else if (runtime.Status is AgentTaskStatus.Running or AgentTaskStatus.Queued)
            {
                throw new InvalidOperationException("当前会话正在执行任务，请等待完成或先停止。");
            }
        }

        if (humanTcs is not null)
        {
            Append(sessionId, "user", text, AgentEventKind.User);
            humanTcs.TrySetResult(new HumanTakeoverResult("continue", text));
            return;
        }

        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null)
        {
            throw new InvalidOperationException("会话不存在。");
        }

        Append(sessionId, "user", text, AgentEventKind.User);
        var cts = new CancellationTokenSource();
        lock (_runtimeSync)
        {
            runtime = GetRuntime(sessionId);
            runtime.Cts = cts;
            runtime.Status = AgentTaskStatus.Queued;
            runtime.CurrentGoal = text;
            runtime.LastPromptTokens = null;
            runtime.Task = Task.Run(() => RunTaskAsync(sessionId, text, cts.Token));
        }
    }

    public async Task<bool> ResumeCheckpointAsync(string sessionId)
    {
        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null || string.IsNullOrWhiteSpace(session.CheckpointGoal))
        {
            return false;
        }

        SessionRuntime runtime;
        lock (_runtimeSync)
        {
            runtime = GetRuntime(sessionId);
            if (runtime.Status is AgentTaskStatus.Running or AgentTaskStatus.Queued or AgentTaskStatus.WaitingHuman)
            {
                return false;
            }

            var cts = new CancellationTokenSource();
            runtime.Cts = cts;
            runtime.Status = AgentTaskStatus.Queued;
            runtime.CurrentGoal = session.CheckpointGoal;
            string taskId = string.IsNullOrWhiteSpace(session.CheckpointTaskId)
                ? DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + AgentIds.NewId()[..6]
                : session.CheckpointTaskId;
            int startStep = Math.Max(1, session.CheckpointStep);
            runtime.Task = Task.Run(() => RunTaskAsync(sessionId, session.CheckpointGoal, cts.Token, startStep, taskId));
        }

        await Task.CompletedTask;
        return true;
    }

    public bool ResumeHuman(string sessionId, string? instruction = null)
    {
        TaskCompletionSource<HumanTakeoverResult>? tcs;
        lock (_runtimeSync)
        {
            if (!_runtime.TryGetValue(sessionId, out SessionRuntime? runtime) || runtime.HumanTcs is null)
            {
                return false;
            }

            tcs = runtime.HumanTcs;
        }

        tcs.TrySetResult(new HumanTakeoverResult("continue", instruction));
        return true;
    }

    public void CancelTask(string sessionId)
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<HumanTakeoverResult>? tcs;
        lock (_runtimeSync)
        {
            if (!_runtime.TryGetValue(sessionId, out SessionRuntime? runtime))
            {
                return;
            }

            cts = runtime.Cts;
            tcs = runtime.HumanTcs;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignore cancellation race
        }

        tcs?.TrySetResult(new HumanTakeoverResult("cancel", null));
    }

    private SessionRuntime GetRuntime(string sessionId)
    {
        if (!_runtime.TryGetValue(sessionId, out SessionRuntime? runtime))
        {
            runtime = new SessionRuntime();
            _runtime[sessionId] = runtime;
        }

        return runtime;
    }

    private async Task RunTaskAsync(
        string sessionId, string goal, CancellationToken cancellationToken, int startStep = 1, string? existingTaskId = null)
    {
        SessionRuntime runtime = GetRuntime(sessionId);
        AgentConfig config = _config;
        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null)
        {
            SetStatus(sessionId, AgentTaskStatus.Failed, "任务失败：会话不存在。");
            return;
        }

        LlmProfile? llm = config.LlmProfiles.FirstOrDefault(p => p.Id == session.LlmProfileId)
                         ?? config.LlmProfiles.FirstOrDefault(p => p.Id == config.DefaultLlmId)
                         ?? config.LlmProfiles.FirstOrDefault();
        McpServerProfile? mcpProfile = config.McpServers.FirstOrDefault(p => p.Id == session.McpServerId)
                                       ?? config.McpServers.FirstOrDefault(p => p.Id == config.DefaultMcpServerId)
                                       ?? config.McpServers.FirstOrDefault();
        if (llm is null || mcpProfile is null)
        {
            Append(sessionId, "error", "尚未配置 LLM 模型或 MCP 服务器，请先在设置中完成配置。", AgentEventKind.Error, isError: true);
            SetStatus(sessionId, AgentTaskStatus.Failed, "任务失败：缺少模型或 MCP 配置。");
            return;
        }

        McpClient mcp = McpClientPool.Get(mcpProfile);
        string taskId = string.IsNullOrWhiteSpace(existingTaskId)
            ? DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + AgentIds.NewId()[..6]
            : existingTaskId;
        bool gateAcquired = false;
        var trajectory = new TaskTrajectory(goal);
        if (string.IsNullOrWhiteSpace(existingTaskId))
        {
            session.CheckpointGoal = goal;
            session.CheckpointTaskId = taskId;
            session.CheckpointStep = Math.Max(0, startStep - 1);
            session.CheckpointUpdatedAt = DateTime.Now;
            session.LastTrajectoryJson = string.Empty;
            _sessionStore.Save(session);
        }

        try
        {
            if (!await mcp.HealthCheckAsync(cancellationToken).ConfigureAwait(false))
            {
                Append(sessionId, "error",
                    $"无法连接 MCP 服务：{mcp.McpUrl}。请确认 lingo-mcp 已启动，并检查地址、端口和认证配置。",
                    AgentEventKind.Error, isError: true);
                SetStatus(sessionId, AgentTaskStatus.Failed, "任务失败：MCP 服务不可用。");
                return;
            }

            if (_desktopGate.Wait(0))
            {
                gateAcquired = true;
            }
            else
            {
                SetStatus(sessionId, AgentTaskStatus.Queued, "等待桌面资源（其他会话正在控制桌面）…");
                await _desktopGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                gateAcquired = true;
            }

            SetStatus(sessionId, AgentTaskStatus.Running, "开始执行任务…");

            string feedback = string.Empty;
            string lastActionSignature = string.Empty;
            int repeatedActionCount = 0;
            int consecutiveNoProgress = 0;
            int failureCount = 0;
            string lastStateHash = string.Empty;
            string effectiveLlmId = llm.Id;
            bool usedFallbackModel = false;
            bool strategyHintActive = false;

            int firstStep = Math.Clamp(startStep, 1, config.MaxSteps);
            for (int step = firstStep; step <= config.MaxSteps; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.CheckpointGoal = goal;
                session.CheckpointTaskId = taskId;
                session.CheckpointStep = step;
                session.CheckpointUpdatedAt = DateTime.Now;
                _sessionStore.Save(session);
                lock (_runtimeSync)
                {
                    GetRuntime(sessionId).Step = step;
                }

                Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.TaskState,
                    $"正在执行第 {step} 步…", false, null, AgentTaskStatus.Running));

                LlmProfile activeLlm = ResolveLlm(config, effectiveLlmId) ?? llm;
                Observation observation;
                try
                {
                    observation = await ObserveAsync(sessionId, taskId, $"step{step}", mcp, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failureCount++;
                    feedback = "界面观察失败：" + ex.Message;
                    trajectory.RecordFailure(feedback);
                    Append(sessionId, "error", feedback, AgentEventKind.Error, isError: true);
                    HumanTakeoverResult? observationHuman = await HandleFailureLimitAsync(
                        sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                    if (observationHuman is not null)
                    {
                        failureCount = 0;
                        feedback = HumanFeedback(observationHuman);
                    }

                    continue;
                }

                Append(sessionId, "observation", observation.ToPromptText(1800), AgentEventKind.Observation,
                    screenshotPath: observation.ScreenshotPath);
                ContextBuilder.UpdateSummary(session,
                    $"步骤{step} 观察：前台={observation.ForegroundProcess}/{observation.ForegroundTitle}；弹窗={(string.IsNullOrWhiteSpace(observation.PopupSummary) ? "无" : "有")}");

                if (observation.SecureDesktop)
                {
                    HumanTakeoverResult human = await WaitForHumanAsync(sessionId, runtime,
                        "当前桌面处于锁屏/安全桌面，Windows 会阻止鼠标键盘输入。请人工解锁或处理后继续。",
                        cancellationToken).ConfigureAwait(false);
                    if (human.Action == "cancel")
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    feedback = string.IsNullOrWhiteSpace(human.Instruction)
                        ? "用户已接管处理，请重新观察界面并继续。"
                        : "用户补充说明：" + human.Instruction;
                    continue;
                }

                if (!string.IsNullOrEmpty(lastStateHash) && observation.StateHash == lastStateHash)
                {
                    consecutiveNoProgress++;
                }
                else
                {
                    consecutiveNoProgress = 0;
                }

                lastStateHash = observation.StateHash;

                int maxContextTokens = Math.Max(1024, activeLlm.ContextWindow - activeLlm.MaxTokens - 512);
                string llmFeedback = feedback;
                if (strategyHintActive && !string.IsNullOrWhiteSpace(llmFeedback))
                {
                    llmFeedback += "\n换策略要求：请降低动作粒度，优先使用 OCR 文本或元素中心的 screenCenterX/screenCenterY，避免重复相同动作。";
                }

                string memoryQuery = goal + "\n" + observation.ForegroundTitle + "\n" +
                                     Truncate(observation.OcrText, 400);
                List<ActionChainMemory> rankedMemories =
                    ActionChainMemorySearch.RankForContext(_memoryStore.GetAll(), memoryQuery);
                List<LlmMessage> prompt = ContextBuilder.BuildMessages(
                    session, goal, observation, llmFeedback, maxContextTokens, rankedMemories);
                LlmResponse llmResponse;
                try
                {
                    llmResponse = await _llmClient.ChatAsync(activeLlm, prompt, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failureCount++;
                    feedback = "LLM 调用失败：" + ex.Message;
                    trajectory.RecordFailure(feedback);
                    Append(sessionId, "error", feedback, AgentEventKind.Error, isError: true);
                    if (failureCount == 1 && TrySwitchFallbackModel(config, ref effectiveLlmId, ref usedFallbackModel, sessionId))
                    {
                        feedback += "\n已切换到备用 LLM 模型。";
                    }

                    HumanTakeoverResult? llmHuman = await HandleFailureLimitAsync(
                        sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                    if (llmHuman is not null)
                    {
                        failureCount = 0;
                        feedback = HumanFeedback(llmHuman);
                    }

                    continue;
                }

                lock (_runtimeSync)
                {
                    GetRuntime(sessionId).LastPromptTokens = llmResponse.PromptTokens;
                }
                Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.ContextUsage, "上下文使用已更新。"));

                AgentDecision decision;
                try
                {
                    decision = _validator.ParseAndValidate(llmResponse.Content, observation.VirtualScreen);
                }
                catch (AgentValidationException ex)
                {
                    failureCount++;
                    feedback = "上次模型输出未通过 JSON/安全校验：" + ex.Message + "。请严格只输出规定格式的 JSON，并修正问题。";
                    trajectory.RecordFailure("模型输出 JSON/安全校验失败：" + ex.Message);
                    Append(sessionId, "error",
                        "决策校验失败：" + ex.Message + "\n模型原始输出：" + Truncate(llmResponse.Content, 1200),
                        AgentEventKind.Error, isError: true);
                    ContextBuilder.UpdateSummary(session, "模型输出校验失败：" + ex.Message);
                    if (failureCount == 1)
                    {
                        strategyHintActive = true;
                        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.StrategySwitch,
                            "换策略：使用更严格、更小的动作输出重新决策。"));
                    }

                    HumanTakeoverResult? validationHuman = await HandleFailureLimitAsync(
                        sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                    if (validationHuman is not null)
                    {
                        failureCount = 0;
                        feedback = HumanFeedback(validationHuman);
                    }

                    continue;
                }

                if (!string.IsNullOrWhiteSpace(decision.Thought))
                {
                    Append(sessionId, "thought", "思考：" + decision.Thought, AgentEventKind.Thought);
                }

                if (decision.Decision == "finish")
                {
                    Append(sessionId, "assistant", decision.Message, AgentEventKind.Assistant);
                    ContextBuilder.UpdateSummary(session, "任务完成：" + decision.Message);
                    _sessionStore.Save(session);
                    SetStatus(sessionId, AgentTaskStatus.Completed, "任务已完成");
                    return;
                }

                if (decision.Decision == "ask_human")
                {
                    HumanTakeoverResult human = await WaitForHumanAsync(sessionId, runtime, decision.Message, cancellationToken)
                        .ConfigureAwait(false);
                    if (human.Action == "cancel")
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    feedback = string.IsNullOrWhiteSpace(human.Instruction)
                        ? "用户已接管处理，请重新观察界面并继续。"
                        : "用户补充说明：" + human.Instruction;
                    continue;
                }

                if (decision.Decision == "remember")
                {
                    var proposedChain = new JsonObject
                    {
                        ["compact"] = true,
                        ["stopOnError"] = true,
                        ["steps"] = new JsonArray(decision.Actions.Select(a => (JsonNode?)a.DeepClone()).ToArray()),
                    };
                    string proposedChainJson = proposedChain.ToJsonString(AgentJson.Options);
                    ActionChainMemory? existingMemory = _memoryStore.GetByName(decision.MemoryName);
                    string actionName = existingMemory is null ? "新建" : "更新";
                    string confirmationMessage =
                        $"模型建议{actionName}动作链记忆：\n" +
                        $"名称：{decision.MemoryName}\n" +
                        $"概要：{decision.MemorySummary}\n" +
                        $"步骤数：{decision.Actions.Count}\n" +
                        $"动作链：{Truncate(proposedChainJson, 1200)}\n\n" +
                        $"请回复“确认”以{actionName}该动作链记忆；回复“取消”放弃；如需修改，请直接输入修改要求。";

                    HumanTakeoverResult review = await WaitForHumanAsync(
                        sessionId, runtime, confirmationMessage, cancellationToken,
                        "点击“确认保存”或回复“确认”保存；点击“不保存”或回复“取消”放弃；也可输入修改要求。")
                        .ConfigureAwait(false);
                    string instruction = (review.Instruction ?? string.Empty).Trim();
                    if (LooksLikeCancel(instruction))
                    {
                        Append(sessionId, "assistant", "已取消保存动作链记忆，继续执行当前任务。", AgentEventKind.Info);
                        feedback = "用户取消了动作链记忆保存，请继续当前任务。";
                    }
                    else if (LooksLikeConfirm(instruction))
                    {
                        try
                        {
                            ActionChainMemory memory = existingMemory ?? new ActionChainMemory();
                            memory.Name = decision.MemoryName;
                            memory.Summary = decision.MemorySummary;
                            memory.ChainJson = proposedChainJson;
                            memory.Verified = true;
                            _memoryStore.Save(memory);
                            trajectory.MarkMemorySaved();
                            Append(sessionId, "assistant",
                                $"已{actionName}并保存动作链记忆：“{memory.Name}”（{decision.Actions.Count} 个步骤）。",
                                AgentEventKind.Info);
                            ContextBuilder.UpdateSummary(session, $"已{actionName}动作链记忆：{memory.Name}；概要：{Truncate(memory.Summary, 160)}");
                            feedback = $"动作链记忆“{memory.Name}”已{actionName}并保存，请继续当前任务。";
                        }
                        catch (Exception ex)
                        {
                            Append(sessionId, "error", "保存动作链记忆失败：" + ex.Message, AgentEventKind.Error, isError: true);
                            feedback = "保存动作链记忆失败：" + ex.Message + "。请告知用户或重新提出提案。";
                        }
                    }
                    else
                    {
                        Append(sessionId, "assistant",
                            string.IsNullOrWhiteSpace(instruction)
                                ? "未收到明确确认，动作链记忆未保存。"
                                : "未保存动作链记忆，等待修改后的提案。",
                            AgentEventKind.Info);
                        feedback = string.IsNullOrWhiteSpace(instruction)
                            ? "用户未明确确认，动作链记忆未保存。请继续任务，或再次返回 decision=\"remember\" 提出更清晰的提案。"
                            : $"用户未确认保存并提出修改要求：{instruction}。请根据要求重新返回 decision=\"remember\" 提出修改后的动作链记忆提案，或继续任务。";
                    }

                    continue;
                }

                ActionChainMemory? usedMemory = null;
                JsonObject chain;
                string actionSignature;
                string actionsJson;
                string actionLog;
                if (decision.Decision == "memory")
                {
                    ActionChainMemory? memory = _memoryStore.GetByName(decision.MemoryName);
                    if (memory is null)
                    {
                        failureCount++;
                        feedback = $"未找到名为“{decision.MemoryName}”的已验证动作链记忆，请使用提供的记忆名称或改用 act 输出动作。";
                        Append(sessionId, "error", feedback, AgentEventKind.Error, isError: true);
                        HumanTakeoverResult? memoryMissingHuman = await HandleFailureLimitAsync(
                            sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                        if (memoryMissingHuman is not null)
                        {
                            failureCount = 0;
                            feedback = HumanFeedback(memoryMissingHuman);
                        }

                        continue;
                    }

                    if (!ActionChainMemoryStore.ValidateChainJson(
                            memory.ChainJson, out string normalizedChainJson, out JsonObject? memoryChain, out string chainError) ||
                        memoryChain is null)
                    {
                        failureCount++;
                        feedback = $"动作链记忆“{memory.Name}”的 JSON 无效：{chainError}";
                        Append(sessionId, "error", feedback, AgentEventKind.Error, isError: true);
                        HumanTakeoverResult? invalidMemoryHuman = await HandleFailureLimitAsync(
                            sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                        if (invalidMemoryHuman is not null)
                        {
                            failureCount = 0;
                            feedback = HumanFeedback(invalidMemoryHuman);
                        }

                        continue;
                    }

                    usedMemory = memory;
                    trajectory.MarkUsedExistingMemory();
                    chain = memoryChain;
                    actionsJson = normalizedChainJson;
                    actionSignature = "memory:" + memory.Id + ":" + normalizedChainJson;
                    actionLog = $"执行已记忆动作链：{memory.Name}\n概要：{memory.Summary}\n动作链：{actionsJson}" +
                                (string.IsNullOrWhiteSpace(decision.Expected) ? string.Empty : "\n预期：" + decision.Expected);
                }
                else
                {
                    actionSignature = ActionValidator.Signature(decision.Actions);
                    actionsJson = new JsonArray(decision.Actions.Select(a => (JsonNode?)a.DeepClone()).ToArray())
                        .ToJsonString(AgentJson.Compact);
                    actionLog = "执行动作：" + actionsJson +
                                (string.IsNullOrWhiteSpace(decision.Expected) ? string.Empty : "\n预期：" + decision.Expected);
                    chain = new JsonObject
                    {
                        ["compact"] = true,
                        ["stopOnError"] = true,
                        ["steps"] = new JsonArray(decision.Actions.Select(a => (JsonNode?)a.DeepClone()).ToArray()),
                    };
                }

                if (actionSignature == lastActionSignature)
                {
                    repeatedActionCount++;
                }
                else
                {
                    repeatedActionCount = 0;
                    lastActionSignature = actionSignature;
                }

                if (config.LoopGuardEnabled && (repeatedActionCount >= 2 || consecutiveNoProgress >= 3))
                {
                    trajectory.RecordFailure("检测到重复动作或界面连续无变化的循环，需要换策略");
                    Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.LoopGuard,
                        "检测到可能的循环：重复动作或界面连续无变化。", true));
                    HumanTakeoverResult human = await WaitForHumanAsync(sessionId, runtime,
                        "循环保护已触发：模型重复相同动作或界面连续无变化。请人工接管/确认后继续，或取消任务。",
                        cancellationToken).ConfigureAwait(false);
                    if (human.Action == "cancel")
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    repeatedActionCount = 0;
                    consecutiveNoProgress = 0;
                    lastActionSignature = string.Empty;
                    failureCount = 0;
                    feedback = string.IsNullOrWhiteSpace(human.Instruction)
                        ? "循环保护已人工确认。请重新观察并换一种策略，不要重复相同动作。"
                        : "用户补充说明：" + human.Instruction;
                    strategyHintActive = true;
                    continue;
                }

                if (config.ConfirmSensitiveActions)
                {
                    string chainText = chain.ToJsonString(AgentJson.Compact);
                    string? risk = SensitiveActionPolicy.Detect(decision, chainText);
                    if (risk is not null)
                    {
                        string approvalMessage =
                            $"检测到敏感操作：{risk}。\n动作内容：{Truncate(actionsJson, 1000)}\n" +
                            "请回复“确认”允许执行，或回复“取消”放弃该动作；如需修改请直接输入修改要求。";
                        HumanTakeoverResult approval = await WaitForHumanAsync(
                            sessionId, runtime, approvalMessage, cancellationToken).ConfigureAwait(false);
                        string approvalText = (approval.Instruction ?? string.Empty).Trim();
                        if (!LooksLikeConfirm(approvalText))
                        {
                            Append(sessionId, "assistant", "未确认敏感操作，动作已取消。", AgentEventKind.Info);
                            feedback = string.IsNullOrWhiteSpace(approvalText)
                                ? "用户未确认敏感操作，动作未执行。请继续任务或改用安全方案。"
                                : LooksLikeCancel(approvalText)
                                    ? "用户取消了敏感操作，动作未执行。请继续任务或改用安全方案。"
                                    : $"用户未确认敏感操作并提出修改要求：{approvalText}。请调整方案后再执行。";
                            continue;
                        }

                        Append(sessionId, "assistant", "用户已确认执行敏感操作。", AgentEventKind.Info);
                    }
                }

                Append(sessionId, "action", actionLog, AgentEventKind.Action);
                ContextBuilder.UpdateSummary(session,
                    usedMemory is not null
                        ? $"步骤{step} 执行记忆[{usedMemory.Name}]：{Truncate(usedMemory.Summary, 180)}；预期：{Truncate(decision.Expected, 120)}"
                        : $"步骤{step} 执行：{Truncate(actionsJson, 260)}；预期：{Truncate(decision.Expected, 120)}");

                McpToolResult result;
                bool actionOutcomeUncertain = false;
                try
                {
                    result = await mcp.RunChainAsync(chain, cancellationToken).ConfigureAwait(false);
                }
                catch (McpException ex) when (ex.IsUncertain)
                {
                    actionOutcomeUncertain = true;
                    result = new McpToolResult(true, null, string.Empty, ex.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = new McpToolResult(true, null, string.Empty, ex.Message);
                }

                if (result.IsError)
                {
                    failureCount++;
                    string error = result.ErrorMessage ?? "动作执行失败";
                    trajectory.RecordFailedAttempt(
                        usedMemory is null ? decision.Actions : null,
                        error,
                        actionOutcomeUncertain ? "动作结果不确定" : "动作执行失败");
                    if (actionOutcomeUncertain)
                    {
                        feedback = $"动作请求结果不确定（{error}）。为避免重复执行，请先重新观察界面确认动作是否已经生效，再决定下一步；不要直接盲目重试相同动作。";
                        Append(sessionId, "error",
                            "动作请求超时/连接异常，结果未知：" + error + "。将重新观察界面后再决策，不自动重复执行。",
                            AgentEventKind.Error, isError: true);
                        ContextBuilder.UpdateSummary(session, $"步骤{step} 动作结果不确定：{Truncate(error, 200)}");
                    }
                    else
                    {
                        feedback = "动作执行失败：" + error + "。请重新观察并更换策略。";
                        Append(sessionId, "error",
                            "动作执行失败：" + error + (string.IsNullOrWhiteSpace(result.RawJson) ? string.Empty : "\n" + Truncate(result.RawJson, 1200)),
                            AgentEventKind.Error, isError: true);
                        ContextBuilder.UpdateSummary(session, $"步骤{step} 动作失败：{Truncate(error, 200)}");
                    }

                    if (failureCount == 1)
                    {
                        if (TrySwitchFallbackModel(config, ref effectiveLlmId, ref usedFallbackModel, sessionId))
                        {
                            feedback += "\n已切换到备用 LLM 模型。";
                        }
                        else
                        {
                            strategyHintActive = true;
                            Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.StrategySwitch,
                                "重试策略：重新观察并换用更小的动作粒度。"));
                        }
                    }

                    HumanTakeoverResult? actionHuman = await HandleFailureLimitAsync(
                        sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                    if (actionHuman is not null)
                    {
                        failureCount = 0;
                        repeatedActionCount = 0;
                        lastActionSignature = string.Empty;
                        feedback = HumanFeedback(actionHuman);
                    }

                    continue;
                }

                if (usedMemory is not null)
                {
                    try
                    {
                        _memoryStore.RecordUsage(usedMemory.Id);
                    }
                    catch
                    {
                        // usage statistics are best-effort
                    }
                }

                string resultSummary = SummarizeChainResult(result);
                Append(sessionId, "action", "动作结果：" + resultSummary, AgentEventKind.ActionResult);
                ContextBuilder.UpdateSummary(session, $"步骤{step} 动作结果：{Truncate(resultSummary, 240)}");

                Observation after;
                try
                {
                    after = await ObserveAsync(sessionId, taskId, $"step{step}_after", mcp, cancellationToken, saveScreenshot: true)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    after = new Observation
                    {
                        ForegroundProcess = observation.ForegroundProcess,
                        ForegroundTitle = observation.ForegroundTitle,
                        VirtualScreen = observation.VirtualScreen,
                        StateHash = observation.StateHash + "_unknown",
                        ModelError = "动作后观察失败：" + ex.Message,
                    };
                }

                (bool passed, string verificationText) = VerificationService.Verify(decision, chain, observation, after);
                Append(sessionId, "verification",
                    verificationText + (string.IsNullOrWhiteSpace(after.ScreenshotPath) ? string.Empty : "\n截图：" + after.ScreenshotPath),
                    AgentEventKind.Verification, isError: !passed, screenshotPath: after.ScreenshotPath);
                ContextBuilder.UpdateSummary(session, $"步骤{step} 校验：{Truncate(verificationText, 240)}");

                if (passed)
                {
                    if (usedMemory is null)
                    {
                        trajectory.RecordSuccess(decision.Actions);
                    }

                    failureCount = 0;
                    repeatedActionCount = 0;
                    consecutiveNoProgress = 0;
                    lastActionSignature = string.Empty;
                    strategyHintActive = false;
                    feedback = string.Empty;
                    lastStateHash = after.StateHash;
                }
                else
                {
                    failureCount++;
                    consecutiveNoProgress++;
                    trajectory.RecordFailedAttempt(
                        usedMemory is null ? decision.Actions : null,
                        verificationText,
                        "动作后校验未通过");
                    if (after.StateHash == observation.StateHash)
                    {
                        // no UI progress after action
                    }
                    else
                    {
                        lastStateHash = after.StateHash;
                    }

                    feedback = verificationText + " 请重新观察界面并更换策略。";
                    if (failureCount == 1)
                    {
                        if (TrySwitchFallbackModel(config, ref effectiveLlmId, ref usedFallbackModel, sessionId))
                        {
                            feedback += "\n已切换到备用 LLM 模型。";
                        }
                        else
                        {
                            strategyHintActive = true;
                            Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.StrategySwitch,
                                "重试策略：动作后校验未通过，下一次决策将要求换用其他定位方式或动作。"));
                        }
                    }

                    HumanTakeoverResult? verifyHuman = await HandleFailureLimitAsync(
                        sessionId, runtime, config, failureCount, cancellationToken).ConfigureAwait(false);
                    if (verifyHuman is not null)
                    {
                        failureCount = 0;
                        repeatedActionCount = 0;
                        lastActionSignature = string.Empty;
                        feedback = HumanFeedback(verifyHuman);
                    }
                }

                if (step >= config.MaxSteps)
                {
                    Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.LoopGuard,
                        $"已达到最大步数 {config.MaxSteps}，停止执行。", true));
                    SetStatus(sessionId, AgentTaskStatus.Failed, "任务失败：达到最大步数限制。");
                    return;
                }
            }

            SetStatus(sessionId, AgentTaskStatus.Failed, "任务失败：达到最大步数限制。");
        }
        catch (OperationCanceledException)
        {
            Append(sessionId, "assistant", "任务已取消。", AgentEventKind.Info);
            SetStatus(sessionId, AgentTaskStatus.Cancelled, "任务已取消");
            _sessionStore.Save(session);
        }
        catch (Exception ex)
        {
            Append(sessionId, "error", "任务异常终止：" + ex.Message, AgentEventKind.Error, isError: true);
            SetStatus(sessionId, AgentTaskStatus.Failed, "任务异常终止：" + ex.Message);
            _sessionStore.Save(session);
        }
        finally
        {
            if (gateAcquired)
            {
                _desktopGate.Release();
            }

            AgentTaskStatus finalStatus;
            lock (_runtimeSync)
            {
                runtime.HumanTcs = null;
                runtime.Cts = null;
                if (runtime.Status is not (AgentTaskStatus.Completed or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled))
                {
                    runtime.Status = AgentTaskStatus.Idle;
                }

                finalStatus = runtime.Status;
            }

            if (finalStatus is AgentTaskStatus.Completed or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled)
            {
                session.CheckpointGoal = string.Empty;
                session.CheckpointTaskId = string.Empty;
                session.CheckpointStep = 0;
                session.CheckpointUpdatedAt = null;
                session.LastTrajectoryJson = trajectory.SuccessfulStepCount > 0
                    ? trajectory.ToJson()
                    : string.Empty;
                _sessionStore.Save(session);
                string finalText = finalStatus switch
                {
                    AgentTaskStatus.Completed => "任务已完成",
                    AgentTaskStatus.Cancelled => "任务已取消",
                    _ => "任务失败",
                };
                Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.TaskState, finalText, false, null, finalStatus));
            }
        }
    }

    private static LlmProfile? ResolveLlm(AgentConfig config, string id)
    {
        return config.LlmProfiles.FirstOrDefault(p => p.Id == id);
    }

    private bool TrySwitchFallbackModel(AgentConfig config, ref string effectiveLlmId, ref bool usedFallback, string sessionId)
    {
        if (usedFallback)
        {
            return false;
        }

        string currentId = effectiveLlmId;
        LlmProfile? current = config.LlmProfiles.FirstOrDefault(p => p.Id == currentId);
        if (current is null || string.IsNullOrWhiteSpace(current.FallbackProfileId))
        {
            return false;
        }

        LlmProfile? fallback = config.LlmProfiles.FirstOrDefault(p => p.Id == current.FallbackProfileId);
        if (fallback is null || fallback.Id == currentId)
        {
            return false;
        }

        usedFallback = true;
        effectiveLlmId = fallback.Id;
        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.StrategySwitch,
            $"模型换策略：切换到备用模型 {fallback.Name}（{fallback.Model}）。"));
        return true;
    }

    private async Task<HumanTakeoverResult?> HandleFailureLimitAsync(
        string sessionId, SessionRuntime runtime, AgentConfig config, int failureCount,
        CancellationToken cancellationToken)
    {
        int limit = config.MaxRetriesPerAction + 1;
        if (failureCount < limit)
        {
            Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.Retry,
                $"第 {failureCount} 次尝试未成功，准备重试/换策略。"));
            return null;
        }

        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.Retry,
            $"连续失败达到上限（{limit} 次），升级为人工接管。", true));
        return await WaitForHumanAsync(sessionId, runtime,
            "连续失败次数达到上限，需要人工接管或补充指令。", cancellationToken).ConfigureAwait(false);
    }

    public ContextUsageInfo GetContextUsage(string sessionId)
    {
        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null)
        {
            return new ContextUsageInfo(0, 8192, 0, 0, 0);
        }

        LlmProfile? llm = ResolveLlmForSession(_config, session);
        int window = Math.Max(1024, llm?.ContextWindow ?? 8192);
        int? actualTokens = null;
        string currentGoal = string.Empty;
        lock (_runtimeSync)
        {
            if (_runtime.TryGetValue(sessionId, out SessionRuntime? runtime))
            {
                actualTokens = runtime.LastPromptTokens;
                currentGoal = runtime.CurrentGoal;
            }
        }

        int used = actualTokens.HasValue && actualTokens.Value > 0
            ? actualTokens.Value
            : ContextBuilder.EstimateUsedTokens(session, currentGoal);
        int percent = Math.Clamp((int)Math.Round(used * 100.0 / window), 0, 100);
        int compressed = Math.Clamp(session.ContextCompressedCount, 0, session.Messages.Count);
        return new ContextUsageInfo(used, window, percent, session.Messages.Count - compressed, compressed);
    }

    public bool TryCreateActionChainCandidate(string sessionId, out LearnedChainCandidate? candidate)
    {
        candidate = null;
        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null || string.IsNullOrWhiteSpace(session.LastTrajectoryJson))
        {
            return false;
        }

        TaskTrajectory trajectory = TaskTrajectory.FromJson(session.LastTrajectoryJson);
        return trajectory.TryBuildCandidate(out candidate, allowSingleStep: true);
    }

    public async Task<ContextCompressionResult> CompressContextAsync(
        string sessionId, CancellationToken cancellationToken = default)
    {
        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null)
        {
            return new ContextCompressionResult(false, "会话不存在。", GetContextUsage(sessionId));
        }

        if (IsBusy(sessionId))
        {
            return new ContextCompressionResult(
                false, "任务正在执行，请等待任务结束后再压缩上下文。", GetContextUsage(sessionId));
        }

        int total = session.Messages.Count;
        int start = Math.Clamp(session.ContextCompressedCount, 0, total);
        const int keepTail = 4;
        int cutoff = Math.Max(start, total - keepTail);
        if (cutoff <= start)
        {
            return new ContextCompressionResult(
                false, "当前没有可压缩的较早上下文。", GetContextUsage(sessionId));
        }

        List<ChatMessage> toCompress = session.Messages
            .Skip(start)
            .Take(cutoff - start)
            .Where(m => m.Role is "user" or "assistant" or "action" or "verification" or "error" or "thought")
            .ToList();
        if (toCompress.Count == 0)
        {
            toCompress = session.Messages.Skip(start).Take(cutoff - start).ToList();
        }

        string transcript = BuildCompressionTranscript(toCompress, 12000);
        string? summary = await TrySummarizeContextAsync(session, transcript, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = BuildFallbackCompressedSummary(session, toCompress);
        }

        session.ContextSummary = Truncate(summary, 4000);
        session.ContextCompressedCount = cutoff;
        _sessionStore.Save(session);
        lock (_runtimeSync)
        {
            GetRuntime(sessionId).LastPromptTokens = null;
        }
        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.ContextUsage, "上下文使用已更新。"));

        ContextUsageInfo usage = GetContextUsage(sessionId);
        return new ContextCompressionResult(
            true,
            $"上下文已压缩：折叠 {toCompress.Count} 条较早消息，当前占用约 {usage.Percent}%（{usage.UsedTokens}/{usage.ContextWindow} tokens）。",
            usage);
    }

    private static LlmProfile? ResolveLlmForSession(AgentConfig config, SessionRecord session)
    {
        return config.LlmProfiles.FirstOrDefault(p => p.Id == session.LlmProfileId) ??
               config.LlmProfiles.FirstOrDefault(p => p.Id == config.DefaultLlmId) ??
               config.LlmProfiles.FirstOrDefault();
    }

    private async Task<string?> TrySummarizeContextAsync(
        SessionRecord session, string transcript, CancellationToken cancellationToken)
    {
        LlmProfile? llm = ResolveLlmForSession(_config, session);
        if (llm is null)
        {
            return null;
        }

        LlmProfile summaryProfile = llm.Clone();
        summaryProfile.MaxTokens = Math.Clamp(summaryProfile.MaxTokens, 256, 1024);
        summaryProfile.JsonMode = false;
        summaryProfile.TimeoutMs = Math.Min(summaryProfile.TimeoutMs, 120000);
        var messages = new List<LlmMessage>
        {
            new("system",
                "你是上下文压缩助手。请将给定对话和执行步骤压缩为简洁的中文要点，保留用户目标、关键操作、结果、未完成事项和重要约束；不要输出 JSON，不要添加未出现的信息。"),
            new("user",
                $"已有摘要：\n{(string.IsNullOrWhiteSpace(session.ContextSummary) ? "（无）" : session.ContextSummary)}\n\n" +
                $"待压缩记录：\n{transcript}\n\n请输出更新后的简洁摘要。"),
        };

        try
        {
            LlmResponse response = await _llmClient.ChatAsync(summaryProfile, messages, cancellationToken)
                .ConfigureAwait(false);
            string text = response.Content.Trim();
            return text.Length == 0 ? null : text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildCompressionTranscript(IEnumerable<ChatMessage> messages, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (ChatMessage message in messages)
        {
            string content = (message.Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (content.Length > 800)
            {
                content = content[..800] + "…";
            }

            sb.AppendLine($"[{message.Role}] {content}");
        }

        string text = sb.ToString().Trim();
        if (text.Length > maxChars)
        {
            text = "…（较早内容已省略）\n" + text[^maxChars..];
        }

        return text;
    }

    private static string BuildFallbackCompressedSummary(SessionRecord session, IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        string existing = (session.ContextSummary ?? string.Empty).Trim();
        if (existing.Length > 0)
        {
            sb.AppendLine(existing);
        }

        foreach (ChatMessage message in messages.TakeLast(20))
        {
            string content = (message.Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (content.Length > 240)
            {
                content = content[..240] + "…";
            }

            sb.AppendLine($"- [{message.Role}] {content}");
        }

        string result = sb.ToString().Trim();
        if (result.Length > 4000)
        {
            result = result[^4000..];
        }

        return result;
    }

    private static string HumanFeedback(HumanTakeoverResult human)
    {
        return string.IsNullOrWhiteSpace(human.Instruction)
            ? "用户已接管处理，请重新观察界面并继续。"
            : "用户补充说明：" + human.Instruction;
    }

    private static bool LooksLikeCancel(string instruction)
    {
        string text = instruction.Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return false;
        }

        return text.Contains("取消") || text.Contains("不保存") || text.Contains("不要保存") ||
               text.Contains("不要") || text.Contains("放弃") || text.Contains("不用") ||
               text.Contains("算了") || text == "否" || text.Contains("cancel") || text == "no" ||
               text.StartsWith("no ", StringComparison.Ordinal);
    }

    private static bool LooksLikeConfirm(string instruction)
    {
        string text = instruction.Trim().ToLowerInvariant();
        if (text.Length == 0 || LooksLikeCancel(text))
        {
            return false;
        }

        bool asksModification = text.Contains("改成") || text.Contains("改为") ||
                                text.Contains("修改成") || text.Contains("修改为") || text.Contains("替换");
        if (asksModification)
        {
            return false;
        }

        return text.Contains("确认") || text.Contains("确定") || text.Contains("保存") ||
               text.Contains("同意") || text.Contains("可以") || text == "是" ||
               text.Contains("更新") || text.Contains("ok") || text.Contains("yes") ||
               text.Contains("save") || text.Contains("confirm") || text.Contains("update");
    }

    private async Task<HumanTakeoverResult> WaitForHumanAsync(
        string sessionId, SessionRuntime runtime, string message, CancellationToken cancellationToken,
        string? waitingHint = null)
    {
        var tcs = new TaskCompletionSource<HumanTakeoverResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_runtimeSync)
        {
            runtime.HumanTcs = tcs;
            runtime.Status = AgentTaskStatus.WaitingHuman;
        }

        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.TaskState,
            "等待人工接管…", false, null, AgentTaskStatus.WaitingHuman));
        Append(sessionId, "assistant",
            message + "\n\n[等待人工接管：" +
            (waitingHint ?? "可直接操作桌面，完成后点击“继续执行”；也可在输入框输入补充说明后发送；或取消任务。") + "]",
            AgentEventKind.WaitingHuman);

        using CancellationTokenRegistration reg = cancellationToken.Register(() =>
            tcs.TrySetResult(new HumanTakeoverResult("cancel", null)));
        HumanTakeoverResult result = await tcs.Task.ConfigureAwait(false);
        lock (_runtimeSync)
        {
            runtime.HumanTcs = null;
            if (result.Action != "cancel" && !cancellationToken.IsCancellationRequested)
            {
                runtime.Status = AgentTaskStatus.Running;
            }
        }

        if (result.Action == "cancel")
        {
            throw new OperationCanceledException(cancellationToken);
        }

        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.TaskState,
            "继续执行任务…", false, null, AgentTaskStatus.Running));
        if (!string.IsNullOrWhiteSpace(result.Instruction))
        {
            Append(sessionId, "assistant", "已收到用户补充说明，继续执行。", AgentEventKind.Info);
        }

        return result;
    }

    private async Task<Observation> ObserveAsync(
        string sessionId, string taskId, string label, McpClient mcp, CancellationToken cancellationToken,
        bool saveScreenshot = true)
    {
        string? savePath = null;
        if (_config.SaveScreenshots && saveScreenshot)
        {
            string dir = AgentPaths.SessionArtifactDirectory(sessionId);
            savePath = Path.Combine(dir, $"{taskId}_{label}_{DateTime.Now:HHmmss_fff}.png");
        }

        JsonObject MakeStep(string action, Action<JsonObject>? configure = null)
        {
            var step = new JsonObject { ["action"] = action };
            configure?.Invoke(step);
            return step;
        }

        var chain = new JsonObject
        {
            ["compact"] = true,
            ["stopOnError"] = false,
            ["steps"] = new JsonArray(
                MakeStep("observe", s =>
                {
                    s["mode"] = "all";
                    if (savePath is not null)
                    {
                        s["savePath"] = savePath;
                    }
                })),
        };

        McpToolResult result = await mcp.RunChainAsync(chain, cancellationToken).ConfigureAwait(false);
        JsonObject? infoStep = null;
        JsonObject? analyzeStep = null;
        JsonObject? windowsStep = null;
        if (result.Result is JsonObject observeRoot && observeRoot["steps"] is JsonArray observeSteps)
        {
            JsonObject? observeStep = FindStep(observeSteps, "observe");
            if (observeStep is not null && GetBool(observeStep, "ok", false))
            {
                infoStep = observeStep;
                analyzeStep = observeStep;
                windowsStep = observeStep;
            }
        }

        if (infoStep is null)
        {
            // Fallback for older MCP servers or model-unavailable observations.
            var legacyChain = new JsonObject
            {
                ["compact"] = true,
                ["stopOnError"] = false,
                ["steps"] = new JsonArray(
                    MakeStep("info"),
                    MakeStep("analyze", s =>
                    {
                        s["ocr"] = true;
                        s["elements"] = true;
                        if (savePath is not null)
                        {
                            s["savePath"] = savePath;
                        }
                    }),
                    MakeStep("windows", s => s["all"] = true)),
            };
            result = await mcp.RunChainAsync(legacyChain, cancellationToken).ConfigureAwait(false);
            if (result.Result is not JsonObject root || root["steps"] is not JsonArray steps)
            {
                throw new InvalidOperationException(result.ErrorMessage ?? "MCP 观察动作链没有返回 steps。");
            }

            infoStep = FindStep(steps, "info");
            analyzeStep = FindStep(steps, "analyze");
            windowsStep = FindStep(steps, "windows");
        }

        JsonObject? ocrSource = analyzeStep;
        string? modelError = null;
        if (analyzeStep is null || !GetBool(analyzeStep, "ok", false))
        {
            modelError = analyzeStep?["error"]?.GetValue<string>() ?? "元素识别步骤失败";
            // Fallback to OCR-only observation so the agent can still work without the model.
            var ocrChain = new JsonObject
            {
                ["compact"] = true,
                ["steps"] = new JsonArray(MakeStep("ocr", s =>
                {
                    if (savePath is not null)
                    {
                        s["savePath"] = savePath;
                    }
                })),
            };

            try
            {
                McpToolResult ocrResult = await mcp.RunChainAsync(ocrChain, cancellationToken).ConfigureAwait(false);
                if (ocrResult.Result is JsonObject ocrRoot && ocrRoot["steps"] is JsonArray ocrSteps)
                {
                    ocrSource = FindStep(ocrSteps, "ocr");
                }
            }
            catch
            {
                // keep failed analyze step; observation still contains info/windows
            }
        }

        string ocrText = ExtractOcrText(ocrSource, 2400);
        string elementsSummary = ExtractElementsSummary(ocrSource, 45);
        string windowsSummary = ExtractWindowsSummary(windowsStep, 12);
        string foregroundProcess = string.Empty;
        string foregroundTitle = string.Empty;
        bool secureDesktop = false;
        ScreenBounds virtualScreen = new(0, 0, 0, 0);
        if (infoStep is not null)
        {
            secureDesktop = GetBool(infoStep, "secureDesktop", false);
            if (infoStep["foregroundWindow"] is JsonObject foreground)
            {
                foregroundProcess = JsonText.GetString(foreground, "processName") ?? string.Empty;
                foregroundTitle = JsonText.GetString(foreground, "title") ?? string.Empty;
            }

            if (infoStep["virtualScreen"] is JsonObject vs)
            {
                virtualScreen = new ScreenBounds(
                    ReadInt(vs, "x", 0), ReadInt(vs, "y", 0),
                    ReadInt(vs, "width", 0), ReadInt(vs, "height", 0));
            }
            else if (infoStep["screens"] is JsonArray screens && screens.Count > 0 && screens[0] is JsonObject screen)
            {
                virtualScreen = new ScreenBounds(
                    ReadInt(screen, "x", 0), ReadInt(screen, "y", 0),
                    ReadInt(screen, "width", 0), ReadInt(screen, "height", 0));
            }

            if (infoStep["modelError"] is JsonValue modelErr && modelErr.TryGetValue(out string? infoModelError) &&
                !string.IsNullOrWhiteSpace(infoModelError))
            {
                modelError ??= infoModelError;
            }
        }

        // Remote MCP servers run on their own interactive desktop; only the local server shares
        // this machine's lock state, so do not let a locked local session override remote results.
        if (!secureDesktop && mcp.IsLocalEndpoint && DesktopLockDetector.IsLocked())
        {
            secureDesktop = true;
        }

        string popupSummary = DetectPopups(foregroundProcess, foregroundTitle, windowsStep, ocrText);
        string? screenshotPath = savePath;
        if (ocrSource?["savedImagePath"] is JsonValue savedValue &&
            savedValue.TryGetValue(out string? savedPath) &&
            !string.IsNullOrWhiteSpace(savedPath))
        {
            screenshotPath = savedPath;
        }

        string stateSource = string.Join("|",
            foregroundProcess, foregroundTitle, ocrText, elementsSummary, popupSummary);
        string stateHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stateSource)))
            .ToLowerInvariant()[..16];

        return new Observation
        {
            ForegroundProcess = foregroundProcess,
            ForegroundTitle = foregroundTitle,
            SecureDesktop = secureDesktop,
            VirtualScreen = virtualScreen,
            OcrText = ocrText,
            ElementsSummary = elementsSummary,
            WindowsSummary = windowsSummary,
            PopupSummary = popupSummary,
            StateHash = stateHash,
            ScreenshotPath = screenshotPath is not null && File.Exists(screenshotPath) ? screenshotPath : null,
            ModelError = modelError,
        };
    }

    private static JsonObject? FindStep(JsonArray steps, string action)
    {
        foreach (JsonNode? node in steps)
        {
            if (node is JsonObject step &&
                string.Equals(JsonText.GetString(step, "action"), action, StringComparison.OrdinalIgnoreCase))
            {
                return step;
            }
        }

        return null;
    }

    private static bool GetBool(JsonObject? obj, string name, bool defaultValue)
    {
        if (obj?[name] is JsonValue value && value.TryGetValue(out bool parsed))
        {
            return parsed;
        }

        return defaultValue;
    }

    private static int ReadInt(JsonObject obj, string name, int defaultValue)
    {
        return JsonText.TryGetInt(obj[name], out int value) ? value : defaultValue;
    }

    private static string ExtractOcrText(JsonObject? step, int maxChars)
    {
        if (step is null)
        {
            return string.Empty;
        }

        string? text = JsonText.GetString(step, "text");
        if (string.IsNullOrWhiteSpace(text) && step["lines"] is JsonArray lines)
        {
            var sb = new StringBuilder();
            foreach (JsonNode? line in lines)
            {
                if (line is JsonObject lineObject)
                {
                    string? lineText = JsonText.GetString(lineObject, "text") ?? JsonText.GetString(lineObject, "lineText");
                    if (!string.IsNullOrWhiteSpace(lineText))
                    {
                        sb.AppendLine(lineText.Trim());
                    }
                }
            }

            text = sb.ToString();
        }

        text = (text ?? string.Empty).Trim();
        if (text.Length > maxChars)
        {
            text = text[..maxChars] + "\n…（OCR 文本已截断）";
        }

        return text;
    }

    private static JsonArray? ExtractElementsArray(JsonObject? step)
    {
        if (step?["elements"] is JsonArray direct)
        {
            return direct;
        }

        if (step?["elements"] is JsonObject elementsObject)
        {
            if (elementsObject["elements"] is JsonArray nested)
            {
                return nested;
            }

            if (elementsObject["matches"] is JsonArray nestedMatches)
            {
                return nestedMatches;
            }
        }

        if (step?["matches"] is JsonArray matches)
        {
            return matches;
        }

        return null;
    }

    private static string ExtractElementsSummary(JsonObject? step, int maxCount)
    {
        JsonArray? elements = ExtractElementsArray(step);
        if (elements is null || elements.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        int count = 0;
        foreach (JsonNode? node in elements)
        {
            if (node is not JsonObject element)
            {
                continue;
            }

            string type = JsonText.GetString(element, "type") ?? "element";
            string label = (JsonText.GetString(element, "label") ?? JsonText.GetString(element, "text") ?? string.Empty).Trim();
            if (label.Length > 80)
            {
                label = label[..80] + "…";
            }

            int x = ReadInt(element, "screenCenterX", ReadInt(element, "centerX", 0));
            int y = ReadInt(element, "screenCenterY", ReadInt(element, "centerY", 0));
            if (label.Length == 0 && string.Equals(type, "icon", StringComparison.OrdinalIgnoreCase))
            {
                // Unlabeled icons are still useful when few elements exist; keep them but compactly.
                label = "(icon)";
            }

            sb.AppendLine($"- [{type}] {label} @ ({x},{y})");
            count++;
            if (count >= maxCount)
            {
                break;
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string ExtractWindowsSummary(JsonObject? step, int maxCount)
    {
        if (step?["windows"] is not JsonArray windows)
        {
            return string.Empty;
        }

        var items = new List<(bool Foreground, bool HasTitle, long Area, string Line)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonNode? node in windows)
        {
            if (node is not JsonObject window)
            {
                continue;
            }

            bool visible = GetBool(window, "visible", true);
            if (!visible)
            {
                continue;
            }

            bool foreground = GetBool(window, "foreground", false);
            string process = JsonText.GetString(window, "processName") ?? string.Empty;
            string title = (JsonText.GetString(window, "title") ?? string.Empty).Trim();
            string cls = JsonText.GetString(window, "className") ?? string.Empty;
            int x = ReadInt(window, "x", 0);
            int y = ReadInt(window, "y", 0);
            int w = ReadInt(window, "width", 0);
            int h = ReadInt(window, "height", 0);

            // Skip off-screen, tiny and system/helper windows that only add prompt noise.
            if (!foreground &&
                (x + w <= 0 || y + h <= 0 || x > 20000 || y > 20000 || w < 60 || h < 40))
            {
                continue;
            }

            if (process.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                process.Equals("AutoUnlock", StringComparison.OrdinalIgnoreCase) ||
                process.Equals("iRecord", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("EdgeUiInputTopWndClass", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("RTC Simple Window Class", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (title.Length == 0 &&
                (process.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                 cls.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string line = $"- {(foreground ? "[前台] " : string.Empty)}{process} | {title} | class={cls} | ({x},{y},{w},{h})";
            if (!seen.Add(line))
            {
                continue;
            }

            items.Add((foreground, title.Length > 0, (long)Math.Max(0, w) * Math.Max(0, h), line));
        }

        return string.Join("\n", items
            .OrderByDescending(i => i.Foreground)
            .ThenByDescending(i => i.HasTitle)
            .ThenByDescending(i => i.Area)
            .Take(maxCount)
            .Select(i => i.Line));
    }

    private static string DetectPopups(string foregroundProcess, string foregroundTitle, JsonObject? windowsStep, string ocrText)
    {
        string pattern = @"提示|错误|警告|确认|是否|确定|取消|登录|验证码|密码|通知|保存|打开|选择|失败|error|alert|confirm|warning|login|sign in|captcha|password|failed|notification";
        var popups = new List<string>();
        void AddIfMatch(string text)
        {
            if (!string.IsNullOrWhiteSpace(text) && System.Text.RegularExpressions.Regex.IsMatch(text, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
                if (clean.Length > 160)
                {
                    clean = clean[..160] + "…";
                }

                if (!popups.Contains(clean))
                {
                    popups.Add(clean);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(foregroundTitle))
        {
            AddIfMatch($"[前台] {foregroundProcess}: {foregroundTitle}");
        }

        if (windowsStep?["windows"] is JsonArray windows)
        {
            foreach (JsonNode? node in windows)
            {
                if (node is not JsonObject window || !GetBool(window, "visible", true))
                {
                    continue;
                }

                int x = ReadInt(window, "x", 0);
                int y = ReadInt(window, "y", 0);
                int w = ReadInt(window, "width", 0);
                int h = ReadInt(window, "height", 0);
                if (x + w <= 0 || y + h <= 0 || w < 60 || h < 40)
                {
                    continue;
                }

                string process = JsonText.GetString(window, "processName") ?? string.Empty;
                if (process.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                    process.Equals("AutoUnlock", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string title = JsonText.GetString(window, "title") ?? string.Empty;
                string cls = JsonText.GetString(window, "className") ?? string.Empty;
                if (cls.Contains("#32770", StringComparison.OrdinalIgnoreCase) || cls.Contains("Dialog", StringComparison.OrdinalIgnoreCase))
                {
                    AddIfMatch($"{process}: {title}");
                }
                else
                {
                    AddIfMatch(title);
                }
            }
        }

        foreach (string line in ocrText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddIfMatch("OCR: " + line);
            if (popups.Count >= 8)
            {
                break;
            }
        }

        return string.Join("\n", popups.Take(8));
    }

    private static bool IsReadOnlyChain(JsonObject chain)
    {
        if (chain["steps"] is not JsonArray steps || steps.Count == 0)
        {
            return false;
        }

        var readOnlyActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "observe", "info", "windows", "ocr", "elements", "find-text", "find-element", "analyze",
            "screenshot", "wait", "wait-for", "cursor", "move",
        };
        foreach (JsonNode? node in steps)
        {
            if (node is not JsonObject step)
            {
                return false;
            }

            string action = JsonText.GetString(step, "action") ?? string.Empty;
            if (!readOnlyActions.Contains(action))
            {
                return false;
            }
        }

        return true;
    }

    private static (bool Passed, string Text) VerifyObservation(
        AgentDecision decision, Observation before, Observation after, bool readOnlyChain = false)
    {
        if (after.SecureDesktop)
        {
            return (false, "校验未通过：桌面进入锁屏/安全桌面，无法确认动作结果。");
        }

        bool onlyWait = decision.Actions.Count > 0 &&
                        decision.Actions.All(a => string.Equals(JsonText.GetString(a, "action"), "wait",
                            StringComparison.OrdinalIgnoreCase));
        if (onlyWait || readOnlyChain)
        {
            return (true, "校验通过：只读或等待动作链已执行完成。");
        }

        if (string.Equals(before.StateHash, after.StateHash, StringComparison.Ordinal))
        {
            return (false, "校验未通过：动作后界面状态没有变化。");
        }

        string popup = string.IsNullOrWhiteSpace(after.PopupSummary)
            ? string.Empty
            : "；检测到弹窗/提示：" + after.PopupSummary.Split('\n')[0];
        return (true, "校验通过：界面状态已发生变化" + popup + "。");
    }

    private static string SummarizeChainResult(McpToolResult result)
    {
        if (result.Result is JsonObject root && root["steps"] is JsonArray steps)
        {
            var parts = new List<string>();
            foreach (JsonNode? node in steps)
            {
                if (node is not JsonObject step)
                {
                    continue;
                }

                string action = JsonText.GetString(step, "action") ?? "?";
                bool ok = GetBool(step, "ok", false);
                string? error = JsonText.GetString(step, "error");
                parts.Add(ok ? $"{action}=ok" : $"{action}=失败({error})");
            }

            if (parts.Count > 0)
            {
                return string.Join("; ", parts);
            }
        }

        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            return result.ErrorMessage;
        }

        return string.IsNullOrWhiteSpace(result.RawJson) ? "动作链已完成" : Truncate(result.RawJson, 300);
    }

    private void Append(
        string sessionId, string role, string content, AgentEventKind kind, bool isError = false,
        string? screenshotPath = null)
    {
        _sessionStore.AddMessage(sessionId, role, content, screenshotPath);
        Emit(sessionId, new AgentEvent(sessionId, kind, content, isError, screenshotPath));
    }

    private void SetStatus(string sessionId, AgentTaskStatus status, string text)
    {
        lock (_runtimeSync)
        {
            GetRuntime(sessionId).Status = status;
        }

        Emit(sessionId, new AgentEvent(sessionId, AgentEventKind.TaskState, text, false, null, status));
    }

    private void Emit(string sessionId, AgentEvent evt)
    {
        try
        {
            EventRaised?.Invoke(evt);
        }
        catch
        {
            // UI subscriber failures must not break the agent loop.
        }
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
        {
            return text ?? string.Empty;
        }

        return text[..max] + "…";
    }

    private sealed class SessionRuntime
    {
        public AgentTaskStatus Status = AgentTaskStatus.Idle;

        public CancellationTokenSource? Cts;

        public Task? Task;

        public TaskCompletionSource<HumanTakeoverResult>? HumanTcs;

        public string CurrentGoal = string.Empty;

        public int? LastPromptTokens;

        public int Step;
    }
}

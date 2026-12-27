using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace LingoAgent;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly ConfigStore _configStore = new();
    private readonly SessionStore _sessionStore = new();
    private readonly ActionChainMemoryStore _memoryStore = new();
    private readonly AgentEngine _engine;
    private readonly ObservableCollection<SessionItem> _sessionItems = new();
    private AgentConfig _config;
    private List<SessionRecord> _displayedSessions = new();
    private string? _currentSessionId;
    private bool _loadingSession;
    private bool _memoryConfirmationPending;
    private bool _showDebug;
    private bool _updatingDebug;

    public MainWindow()
    {
        InitializeComponent();
        _config = _configStore.Load();
        _engine = new AgentEngine(_configStore, _sessionStore, _config, _memoryStore);
        _engine.EventRaised += OnAgentEvent;
        SessionList.ItemsSource = _sessionItems;

        Loaded += (_, _) =>
        {
            ReloadProfiles();
            ReloadSessions();
            SetFooterStatus("就绪：请选择会话、模型和 MCP 服务器，然后输入任务。");
            int retentionDays = _config.ArtifactRetentionDays;
            Task.Run(() => ArtifactCleanupService.Cleanup(retentionDays));
        };
        Closing += (_, _) =>
        {
            if (_currentSessionId is not null)
            {
                _engine.CancelTask(_currentSessionId);
            }
        };
    }

    private void SetFooterStatus(string text, bool error = false)
    {
        FooterStatusText.Text = text;
        FooterStatusText.Foreground = error
            ? new SolidColorBrush(Color.FromRgb(185, 28, 28))
            : new SolidColorBrush(Color.FromRgb(100, 116, 139));
    }

    private void ReloadProfiles()
    {
        _loadingSession = true;
        try
        {
            object? llmSelected = LlmCombo.SelectedItem;
            string? llmId = (llmSelected as ComboOption)?.Id;
            LlmCombo.ItemsSource = _config.LlmProfiles
                .Select(p => new ComboOption(p.Id, $"{p.Name} ({p.Model})"))
                .ToList();
            if (llmId is not null)
            {
                LlmCombo.SelectedItem = ((List<ComboOption>)LlmCombo.ItemsSource).FirstOrDefault(o => o.Id == llmId);
            }

            object? mcpSelected = McpCombo.SelectedItem;
            string? mcpId = (mcpSelected as ComboOption)?.Id;
            McpCombo.ItemsSource = _config.McpServers
                .Select(p => new ComboOption(p.Id, $"{p.Name} ({p.Url})"))
                .ToList();
            if (mcpId is not null)
            {
                McpCombo.SelectedItem = ((List<ComboOption>)McpCombo.ItemsSource).FirstOrDefault(o => o.Id == mcpId);
            }
        }
        finally
        {
            _loadingSession = false;
        }
    }

    private void ReloadSessions(string? selectId = null)
    {
        selectId ??= _currentSessionId;
        _displayedSessions = _sessionStore.LoadAll()
            .Where(s => !s.Archived)
            .OrderByDescending(s => s.UpdatedAt)
            .ToList();
        if (_displayedSessions.Count == 0)
        {
            SessionRecord created = _sessionStore.Create(_config, "新会话");
            _displayedSessions.Add(created);
        }

        _loadingSession = true;
        try
        {
            _sessionItems.Clear();
            foreach (SessionRecord session in _displayedSessions)
            {
                _sessionItems.Add(CreateSessionItem(session));
            }

            SessionItem? selected = _sessionItems.FirstOrDefault(i => i.Id == selectId) ?? _sessionItems.FirstOrDefault();
            if (selected is not null)
            {
                SessionList.SelectedItem = selected;
            }
        }
        finally
        {
            _loadingSession = false;
        }

        SessionItem? selectedItem = SessionList.SelectedItem as SessionItem ?? _sessionItems.FirstOrDefault();
        if (selectedItem is not null)
        {
            SelectSession(selectedItem.Id);
        }
    }

    private SessionItem CreateSessionItem(SessionRecord session)
    {
        AgentTaskStatus status = _engine.GetStatus(session.Id);
        return new SessionItem
        {
            Id = session.Id,
            Title = session.Title,
            StatusText = StatusText(status),
            StatusBrush = new SolidColorBrush(StatusColor(status)),
        };
    }

    private void UpdateSessionItem(string sessionId)
    {
        SessionRecord? session = _sessionStore.Get(sessionId);
        SessionItem? item = _sessionItems.FirstOrDefault(i => i.Id == sessionId);
        if (item is null || session is null)
        {
            return;
        }

        AgentTaskStatus status = _engine.GetStatus(sessionId);
        item.Title = session.Title;
        item.StatusText = StatusText(status);
        item.StatusBrush = new SolidColorBrush(StatusColor(status));
    }

    private static string StatusText(AgentTaskStatus status)
    {
        return status switch
        {
            AgentTaskStatus.Running => "执行中",
            AgentTaskStatus.Queued => "排队中",
            AgentTaskStatus.WaitingHuman => "等待人工",
            AgentTaskStatus.Completed => "已完成",
            AgentTaskStatus.Failed => "失败",
            AgentTaskStatus.Cancelled => "已取消",
            _ => "空闲",
        };
    }

    private static Color StatusColor(AgentTaskStatus status)
    {
        return status switch
        {
            AgentTaskStatus.Running or AgentTaskStatus.Queued => Color.FromRgb(129, 140, 248),
            AgentTaskStatus.WaitingHuman => Color.FromRgb(251, 146, 60),
            AgentTaskStatus.Completed => Color.FromRgb(74, 222, 128),
            AgentTaskStatus.Failed => Color.FromRgb(248, 113, 113),
            AgentTaskStatus.Cancelled => Color.FromRgb(148, 163, 184),
            _ => Color.FromRgb(100, 116, 139),
        };
    }

    private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSession)
        {
            return;
        }

        if (SessionList.SelectedItem is SessionItem item)
        {
            SelectSession(item.Id);
        }
    }

    private void SelectSession(string sessionId)
    {
        SessionRecord? session = _sessionStore.Get(sessionId);
        if (session is null)
        {
            return;
        }

        _currentSessionId = sessionId;
        SessionTitleText.Text = session.Title;

        _loadingSession = true;
        try
        {
            var llmItems = LlmCombo.ItemsSource as List<ComboOption> ?? new List<ComboOption>();
            ComboOption? llm = llmItems.FirstOrDefault(o => o.Id == session.LlmProfileId)
                               ?? llmItems.FirstOrDefault(o => o.Id == _config.DefaultLlmId)
                               ?? llmItems.FirstOrDefault();
            LlmCombo.SelectedItem = llm;

            var mcpItems = McpCombo.ItemsSource as List<ComboOption> ?? new List<ComboOption>();
            ComboOption? mcp = mcpItems.FirstOrDefault(o => o.Id == session.McpServerId)
                               ?? mcpItems.FirstOrDefault(o => o.Id == _config.DefaultMcpServerId)
                               ?? mcpItems.FirstOrDefault();
            McpCombo.SelectedItem = mcp;
        }
        finally
        {
            _loadingSession = false;
        }

        RenderTimeline(session);
        UpdateTaskUi(sessionId);
        if (session.Messages.Count > 0)
        {
            TimelineBox.ScrollToEnd();
        }
    }

    private void RenderTimeline(SessionRecord session)
    {
        TimelineBox.Document.Blocks.Clear();
        foreach (ChatMessage message in session.Messages)
        {
            if (!_showDebug && IsDebugRole(message.Role))
            {
                continue;
            }

            AppendTimeline(message.Role, message.Timestamp, message.Content, message.ScreenshotPath,
                message.Role == "error");
        }
    }

    private static bool IsDebugRole(string role)
    {
        return role is "thought" or "observation" or "action" or "verification" or "system";
    }

    private static bool IsDebugEvent(AgentEventKind kind)
    {
        return kind is AgentEventKind.Thought or AgentEventKind.Action or AgentEventKind.ActionResult
            or AgentEventKind.Observation or AgentEventKind.Verification or AgentEventKind.Retry
            or AgentEventKind.StrategySwitch or AgentEventKind.LoopGuard;
    }

    private void SessionProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSession || _currentSessionId is null)
        {
            return;
        }

        SessionRecord? session = _sessionStore.Get(_currentSessionId);
        if (session is null)
        {
            return;
        }

        if (LlmCombo.SelectedItem is ComboOption llm)
        {
            session.LlmProfileId = llm.Id;
        }

        if (McpCombo.SelectedItem is ComboOption mcp)
        {
            session.McpServerId = mcp.Id;
        }

        _sessionStore.Save(session);
        UpdateContextButton(session.Id);
        SetFooterStatus("已更新当前会话的模型 / MCP 选择。");
    }

    private void UpdateTaskUi(string sessionId, string? detail = null)
    {
        AgentTaskStatus status = _engine.GetStatus(sessionId);
        TaskStatusText.Text = detail ?? StatusText(status);
        Color color = status switch
        {
            AgentTaskStatus.WaitingHuman => Color.FromRgb(194, 65, 12),
            AgentTaskStatus.Failed => Color.FromRgb(185, 28, 28),
            AgentTaskStatus.Running or AgentTaskStatus.Queued => Color.FromRgb(91, 92, 240),
            AgentTaskStatus.Completed => Color.FromRgb(22, 128, 61),
            _ => Color.FromRgb(100, 116, 139),
        };
        StatusDot.Fill = new SolidColorBrush(StatusColor(status));
        TaskStatusText.Foreground = new SolidColorBrush(color);
        bool waitingHuman = _engine.IsWaitingHuman(sessionId);
        HumanPanel.Visibility = waitingHuman ? Visibility.Visible : Visibility.Collapsed;
        if (!waitingHuman)
        {
            _memoryConfirmationPending = false;
            MemoryDeclineButton.Visibility = Visibility.Collapsed;
            ContinueHumanButton.Content = "继续执行";
        }

        bool busy = _engine.IsBusy(sessionId);
        StopButton.IsEnabled = busy;
        TaskProgressBar.Visibility = busy && !waitingHuman ? Visibility.Visible : Visibility.Collapsed;
        SessionRecord? session = _sessionStore.Get(sessionId);
        ResumeCheckpointButton.Visibility = session is not null && session.HasCheckpoint && !busy
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateContextButton(sessionId);
    }

    private void UpdateContextButton(string? sessionId = null)
    {
        sessionId ??= _currentSessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            ContextButton.Content = "上下文 0%";
            return;
        }

        ContextUsageInfo usage = _engine.GetContextUsage(sessionId);
        ContextButton.Content = $"上下文 {usage.Percent}%";
        ContextButton.ToolTip =
            $"上下文占用：{usage.UsedTokens:N0} / {usage.ContextWindow:N0} tokens（{usage.Percent}%）\n" +
            $"活动消息 {usage.ActiveMessages} 条 · 已压缩 {usage.CompressedMessages} 条\n" +
            "点击打开上下文管理";
    }

    private void OnAgentEvent(AgentEvent evt)
    {
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() => HandleAgentEventOnUi(evt)));
        }
        catch
        {
            // Window may be closing.
        }
    }

    private void HandleAgentEventOnUi(AgentEvent evt)
    {
        if (evt.Kind == AgentEventKind.TaskState)
        {
            UpdateSessionItem(evt.SessionId);
            if (evt.SessionId == _currentSessionId)
            {
                UpdateTaskUi(evt.SessionId, evt.Status is not null ? evt.Text : null);
            }

            return;
        }

        if (evt.Kind == AgentEventKind.ContextUsage)
        {
            if (evt.SessionId == _currentSessionId)
            {
                UpdateContextButton(evt.SessionId);
            }

            return;
        }

        if (evt.SessionId != _currentSessionId)
        {
            UpdateSessionItem(evt.SessionId);
            return;
        }

        if (IsDebugEvent(evt.Kind) && !_showDebug)
        {
            return;
        }

        string role = evt.Kind switch
        {
            AgentEventKind.User => "user",
            AgentEventKind.Assistant or AgentEventKind.Info => "assistant",
            AgentEventKind.Thought => "thought",
            AgentEventKind.Action or AgentEventKind.ActionResult => "action",
            AgentEventKind.Observation => "observation",
            AgentEventKind.Verification => "verification",
            AgentEventKind.Error => "error",
            AgentEventKind.WaitingHuman => "assistant",
            _ => "system",
        };
        AppendTimeline(role, DateTime.Now, evt.Text, evt.ScreenshotPath, evt.IsError);
        if (evt.Kind == AgentEventKind.WaitingHuman)
        {
            HumanPanel.Visibility = Visibility.Visible;
            _memoryConfirmationPending = evt.Text.Contains("模型建议", StringComparison.Ordinal) ||
                                         evt.Text.Contains("动作链学习", StringComparison.Ordinal);
            MemoryDeclineButton.Visibility = _memoryConfirmationPending ? Visibility.Visible : Visibility.Collapsed;
            ContinueHumanButton.Content = _memoryConfirmationPending ? "确认保存" : "继续执行";
            HumanLabel.Text = _memoryConfirmationPending
                ? "动作链记忆确认：可点击“确认保存”或“不保存”，也可在输入框回复“确认”或“取消”。"
                : "任务正在等待人工接管：处理后点击右侧按钮，或在输入框补充说明后发送。";
        }

        UpdateTaskUi(evt.SessionId);
        UpdateSessionItem(evt.SessionId);
    }

    private static readonly SolidColorBrush TimestampBrush = Freeze(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush BodyBrush = Freeze(Color.FromRgb(15, 23, 42));
    private static readonly SolidColorBrush MutedBodyBrush = Freeze(Color.FromRgb(71, 85, 105));
    private static readonly SolidColorBrush ErrorBodyBrush = Freeze(Color.FromRgb(153, 27, 27));
    private static readonly SolidColorBrush ScreenshotBrush = Freeze(Color.FromRgb(120, 113, 108));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color AccentForRole(string role, bool isError)
    {
        if (isError)
        {
            return Color.FromRgb(185, 28, 28);
        }

        return role switch
        {
            "user" => Color.FromRgb(91, 92, 240),
            "assistant" => Color.FromRgb(22, 128, 61),
            "thought" => Color.FromRgb(109, 40, 217),
            "action" => Color.FromRgb(180, 83, 9),
            "verification" => Color.FromRgb(3, 105, 161),
            "error" => Color.FromRgb(185, 28, 28),
            "observation" => Color.FromRgb(100, 116, 139),
            _ => Color.FromRgb(71, 85, 105),
        };
    }

    private static string LabelForRole(string role)
    {
        return role switch
        {
            "user" => "用户",
            "assistant" => "Agent",
            "thought" => "思考",
            "action" => "动作",
            "observation" => "观察",
            "verification" => "校验",
            "error" => "错误",
            _ => "系统",
        };
    }

    private void AppendTimeline(string role, DateTime timestamp, string content, string? screenshotPath, bool isError)
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 10),
            LineHeight = 20,
        };
        paragraph.Inlines.Add(new Run($"[{timestamp:HH:mm:ss}]  ")
        {
            Foreground = TimestampBrush,
            FontSize = 11,
        });
        paragraph.Inlines.Add(new Run(LabelForRole(role) + "  ")
        {
            Foreground = new SolidColorBrush(AccentForRole(role, isError)),
            FontWeight = FontWeights.SemiBold,
        });
        SolidColorBrush bodyBrush = isError
            ? ErrorBodyBrush
            : role == "observation" ? MutedBodyBrush : BodyBrush;
        paragraph.Inlines.Add(new Run(content.Replace("\r\n", "\n"))
        {
            Foreground = bodyBrush,
        });
        if (!string.IsNullOrWhiteSpace(screenshotPath))
        {
            paragraph.Inlines.Add(new LineBreak());
            paragraph.Inlines.Add(new Run("截图：" + screenshotPath)
            {
                Foreground = ScreenshotBrush,
                FontSize = 11,
            });
        }

        TimelineBox.Document.Blocks.Add(paragraph);
        TimelineBox.ScrollToEnd();
    }

    private void NewSession_Click(object sender, RoutedEventArgs e)
    {
        string? title = PromptWindow.Show(this, "新建会话", "请输入会话标题：", "新会话");
        if (title is null)
        {
            return;
        }

        SessionRecord session = _sessionStore.Create(_config, string.IsNullOrWhiteSpace(title) ? "新会话" : title);
        _currentSessionId = session.Id;
        ReloadSessions(session.Id);
        SetFooterStatus("已创建新会话，请选择模型和 MCP 服务器。");
    }

    private void RenameSession_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        SessionRecord? session = _sessionStore.Get(_currentSessionId);
        if (session is null)
        {
            return;
        }

        string? title = PromptWindow.Show(this, "重命名会话", "请输入新的会话标题：", session.Title);
        if (title is null || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        session.Title = title.Trim();
        _sessionStore.Save(session);
        SessionTitleText.Text = session.Title;
        UpdateSessionItem(session.Id);
        SetFooterStatus("会话已重命名。");
    }

    private void DeleteSession_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        SessionRecord? session = _sessionStore.Get(_currentSessionId);
        if (session is null)
        {
            return;
        }

        if (MessageBox.Show(this, $"确定删除会话“{session.Title}”及其记录？", "LinGo Agent",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _engine.CancelTask(session.Id);
        _sessionStore.Delete(session.Id);
        _currentSessionId = null;
        ReloadSessions();
        SetFooterStatus("会话已删除。");
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_configStore, _config) { Owner = this };
        if (window.ShowDialog() == true)
        {
            _config = window.ResultConfig;
            _engine.UpdateConfig(_config);
            _sessionStore.Reload();
            string? current = _currentSessionId;
            ReloadProfiles();
            ReloadSessions(current);
            SetFooterStatus("设置已保存。");
        }
    }

    private void Memory_Click(object sender, RoutedEventArgs e)
    {
        new ActionChainWindow(_memoryStore, _config) { Owner = this }.ShowDialog();
    }

    private void DebugSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingDebug)
        {
            return;
        }

        _showDebug = DebugSwitch.IsChecked == true;
        SyncDebugControls();
    }

    private void DebugFold_Click(object sender, RoutedEventArgs e)
    {
        _showDebug = !_showDebug;
        _updatingDebug = true;
        try
        {
            DebugSwitch.IsChecked = _showDebug;
        }
        finally
        {
            _updatingDebug = false;
        }

        SyncDebugControls();
    }

    private void SyncDebugControls()
    {
        if (DebugFoldButton is null)
        {
            return;
        }

        DebugFoldButton.Content = _showDebug ? "折叠调试" : "展开调试";
        if (_currentSessionId is not null)
        {
            SessionRecord? session = _sessionStore.Get(_currentSessionId);
            if (session is not null)
            {
                RenderTimeline(session);
            }
        }
    }

    private async void ContextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        if (_engine.IsBusy(_currentSessionId))
        {
            MessageBox.Show(this, "任务正在执行，请等待任务结束后再压缩上下文。", "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SessionRecord? session = _sessionStore.Get(_currentSessionId);
        if (session is null)
        {
            return;
        }

        ContextUsageInfo usage = _engine.GetContextUsage(_currentSessionId);
        if (!ContextManagementWindow.Show(this, usage, session))
        {
            return;
        }

        SetFooterStatus("正在压缩上下文…");
        try
        {
            ContextCompressionResult result = await _engine.CompressContextAsync(_currentSessionId);
            UpdateContextButton(_currentSessionId);
            SetFooterStatus(result.Message, error: !result.Success);
            if (!result.Success)
            {
                MessageBox.Show(this, result.Message, "LinGo Agent",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            SetFooterStatus("压缩上下文失败：" + ex.Message, error: true);
            MessageBox.Show(this, "压缩上下文失败：" + ex.Message, "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CreateActionChain_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        if (_engine.IsBusy(_currentSessionId))
        {
            MessageBox.Show(this, "任务正在执行，请等待任务结束后再创建动作链。", "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!_engine.TryCreateActionChainCandidate(_currentSessionId, out LearnedChainCandidate? candidate) ||
            candidate is null)
        {
            MessageBox.Show(this, "当前会话还没有可整理的成功执行轨迹，请先执行一次任务再创建动作链。",
                "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool willUpdate = _memoryStore.GetByName(candidate.Name) is not null;
        var window = new ActionChainProposalWindow(candidate, willUpdate) { Owner = this };
        if (window.ShowDialog() != true)
        {
            return;
        }

        try
        {
            ActionChainMemory? existing = _memoryStore.GetByName(window.ResultName);
            bool update = existing is not null;
            ActionChainMemory memory = existing ?? new ActionChainMemory();
            memory.Name = window.ResultName;
            memory.Summary = window.ResultSummary;
            memory.ChainJson = window.ResultChainJson;
            memory.Verified = true;
            _memoryStore.Save(memory);
            SetFooterStatus(update
                ? $"已更新动作链记忆：“{memory.Name}”。"
                : $"已创建动作链记忆：“{memory.Name}”。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存动作链失败：" + ex.Message, "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ResumeCheckpoint_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        try
        {
            bool resumed = await _engine.ResumeCheckpointAsync(_currentSessionId);
            if (resumed)
            {
                ResumeCheckpointButton.Visibility = Visibility.Collapsed;
                SetFooterStatus("正在恢复未完成任务…");
                UpdateTaskUi(_currentSessionId);
            }
            else
            {
                SetFooterStatus("当前没有可恢复的任务检查点。", error: true);
            }
        }
        catch (Exception ex)
        {
            SetFooterStatus("恢复任务失败：" + ex.Message, error: true);
        }
    }

    private void Replay_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        SessionRecord? session = _sessionStore.Get(_currentSessionId);
        if (session is null)
        {
            return;
        }

        new ReplayWindow(session) { Owner = this }.ShowDialog();
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        await SendCurrentInputAsync();
    }

    private async Task SendCurrentInputAsync()
    {
        string text = InputBox.Text.Trim();
        if (text.Length == 0 || _currentSessionId is null)
        {
            return;
        }

        InputBox.Text = string.Empty;
        try
        {
            await _engine.SendUserMessageAsync(_currentSessionId, text);
            if (!_engine.IsWaitingHuman(_currentSessionId))
            {
                HumanPanel.Visibility = Visibility.Collapsed;
            }

            UpdateTaskUi(_currentSessionId);
            StopButton.IsEnabled = true;
            SetFooterStatus("已发送任务。");
        }
        catch (Exception ex)
        {
            SetFooterStatus(ex.Message, error: true);
            MessageBox.Show(this, ex.Message, "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Do not send while Chinese/Japanese IME is still composing a candidate.
        if (e.Key == Key.ImeProcessed || e.ImeProcessedKey == Key.Enter)
        {
            return;
        }

        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            _ = SendCurrentInputAsync();
        }
    }

    private async void ContinueHuman_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        if (_memoryConfirmationPending)
        {
            try
            {
                await _engine.SendUserMessageAsync(_currentSessionId, "确认");
                HumanPanel.Visibility = Visibility.Collapsed;
                SetFooterStatus("已确认保存动作链记忆。");
            }
            catch (Exception ex)
            {
                SetFooterStatus(ex.Message, error: true);
            }

            return;
        }

        if (_engine.ResumeHuman(_currentSessionId))
        {
            HumanPanel.Visibility = Visibility.Collapsed;
            SetFooterStatus("已确认人工接管完成，继续执行。");
        }
    }

    private async void DeclineMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null || !_memoryConfirmationPending)
        {
            return;
        }

        try
        {
            await _engine.SendUserMessageAsync(_currentSessionId, "取消");
            HumanPanel.Visibility = Visibility.Collapsed;
            SetFooterStatus("已选择不保存动作链记忆。");
        }
        catch (Exception ex)
        {
            SetFooterStatus(ex.Message, error: true);
        }
    }

    private void StopCurrentTask_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId is null)
        {
            return;
        }

        _engine.CancelTask(_currentSessionId);
        HumanPanel.Visibility = Visibility.Collapsed;
        SetFooterStatus("正在停止任务…");
    }

    private async void Voice_Click(object sender, RoutedEventArgs e)
    {
        VoiceButton.IsEnabled = false;
        SetFooterStatus("正在使用 Windows 系统语音识别听取语音…");
        try
        {
            SpeechRecognitionOutcome outcome = await SpeechInputService.RecognizeOnceAsync(_config.VoiceLanguage);
            if (!outcome.Success)
            {
                SetFooterStatus("语音识别失败：" + outcome.Error, error: true);
                MessageBox.Show(this, "语音识别失败：" + outcome.Error, "LinGo Agent",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            InputBox.Text = outcome.Text;
            SetFooterStatus("语音识别完成，可编辑后发送。");
            if (_config.VoiceAutoSend && _currentSessionId is not null)
            {
                await SendCurrentInputAsync();
            }
            else
            {
                InputBox.Focus();
                InputBox.CaretIndex = InputBox.Text.Length;
            }
        }
        catch (Exception ex)
        {
            SetFooterStatus("语音识别异常：" + ex.Message, error: true);
        }
        finally
        {
            VoiceButton.IsEnabled = true;
        }
    }
}

public sealed class SessionItem : INotifyPropertyChanged
{
    private string _title = string.Empty;
    private string _statusText = string.Empty;
    private Brush _statusBrush = Brushes.Gray;

    public string Id { get; init; } = string.Empty;

    public string Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = value;
                OnPropertyChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged();
            }
        }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        set
        {
            if (!Equals(_statusBrush, value))
            {
                _statusBrush = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed record ComboOption(string Id, string Label)
{
    public override string ToString() => Label;
}

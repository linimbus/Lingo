using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LingoControl.Core;
using LingoControl.App;
using Microsoft.Win32;
using Color = System.Windows.Media.Color;
using Clipboard = System.Windows.Clipboard;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace LingoMcp;

/// <summary>WPF UI settings window for binding, Basic auth, data directory/cache, autostart and updates.</summary>
public partial class SettingsWindow : Window
{
    private readonly McpApplicationContext _context;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _taskTimer;
    private bool _loading;
    private bool _busy;
    private bool _recordingBusy;
    private bool _tasksBusy;
    private string? _editingTaskId;
    private Dictionary<string, ScheduledTaskRow> _taskRows = new(StringComparer.Ordinal);
    private List<ActionChainRow> _chains = new();
    private string? _editingChainId;
    private Dictionary<string, ActionChainRow> _chainRows = new(StringComparer.Ordinal);
    private static readonly SolidColorBrush NavActiveBrush = new(Color.FromRgb(47, 124, 246));
    private static readonly SolidColorBrush NavIdleBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush NavActiveTextBrush = new(Colors.White);
    private static readonly SolidColorBrush NavIdleTextBrush = new(Color.FromRgb(143, 162, 190));

    public SettingsWindow(McpApplicationContext context)
    {
        _context = context;
        InitializeComponent();

        Loaded += OnLoaded;
        Closing += OnClosing;
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(600),
        };
        _refreshTimer.Tick += (_, _) => RefreshStatus();
        _refreshTimer.Start();
        _taskTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _taskTimer.Tick += async (_, _) => await RefreshTasksAsync(preserveSelection: true);
        _taskTimer.Start();
        SelectPage("service");
    }

    private void SelectPage(string page)
    {
        PageService.Visibility = page == "service" ? Visibility.Visible : Visibility.Collapsed;
        PageVision.Visibility = page == "vision" ? Visibility.Visible : Visibility.Collapsed;
        PageRecord.Visibility = page == "record" ? Visibility.Visible : Visibility.Collapsed;
        PageTasks.Visibility = page == "tasks" ? Visibility.Visible : Visibility.Collapsed;
        PageChains.Visibility = page == "chains" ? Visibility.Visible : Visibility.Collapsed;
        PageLogs.Visibility = page == "logs" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        SetNavActive(NavServiceButton, page == "service");
        SetNavActive(NavVisionButton, page == "vision");
        SetNavActive(NavRecordButton, page == "record");
        SetNavActive(NavTasksButton, page == "tasks");
        SetNavActive(NavChainsButton, page == "chains");
        SetNavActive(NavLogsButton, page == "logs");
        SetNavActive(NavSettingsButton, page == "settings");
    }

    private static void SetNavActive(System.Windows.Controls.Button button, bool active)
    {
        button.Tag = active ? "active" : "idle";
        button.Background = active ? NavActiveBrush : NavIdleBrush;
        button.Foreground = active ? NavActiveTextBrush : NavIdleTextBrush;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void MinimizeWindowButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeWindowButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e) => Close();

    private void NavService_Click(object sender, RoutedEventArgs e) => SelectPage("service");
    private void NavVision_Click(object sender, RoutedEventArgs e) => SelectPage("vision");
    private void NavRecord_Click(object sender, RoutedEventArgs e) => SelectPage("record");
    private void NavTasks_Click(object sender, RoutedEventArgs e) => SelectPage("tasks");
    private void NavChains_Click(object sender, RoutedEventArgs e) => SelectPage("chains");
    private void NavLogs_Click(object sender, RoutedEventArgs e) => SelectPage("logs");
    private void NavSettings_Click(object sender, RoutedEventArgs e) => SelectPage("settings");

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        ReloadFromSettings();
        RefreshStatus();
        _ = RefreshChainsAsync();
        _ = RefreshTasksAsync(preserveSelection: false);
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_context.IsExiting)
        {
            e.Cancel = true;
            Hide();
            _context.NotifyMinimizedToTray();
        }
    }

    public void CloseForExit()
    {
        _refreshTimer.Stop();
        _taskTimer.Stop();
        Close();
    }

    public void ReloadFromSettings()
    {
        _loading = true;
        try
        {
            McpSettings settings = _context.Settings;
            List<BindAddressOption> options = _context.BindOptions.ToList();
            if (!options.Any(o => string.Equals(o.Address, settings.BindAddress, StringComparison.OrdinalIgnoreCase)))
            {
                options.Insert(0, new BindAddressOption(settings.BindAddress, "当前设置"));
            }

            BindCombo.ItemsSource = options;
            BindCombo.DisplayMemberPath = nameof(BindAddressOption.Display);
            BindCombo.SelectedItem = options.FirstOrDefault(
                o => string.Equals(o.Address, settings.BindAddress, StringComparison.OrdinalIgnoreCase)) ?? options[0];
            PortBox.Text = settings.Port.ToString(CultureInfo.InvariantCulture);
            AuthCheck.IsChecked = settings.AuthEnabled;
            UsernameBox.Text = settings.AuthUsername;
            TokenBox.Text = settings.AuthToken;
            DataDirBox.Text = settings.DataDirectory;
            OcrCacheCheck.IsChecked = settings.OcrCacheEnabled;
            ElementCacheCheck.IsChecked = settings.ElementCacheEnabled;
            SelectComboTag(OcrTierCombo, settings.OcrModelTier);
            SelectComboTag(InferenceBackendCombo, settings.InferenceBackend);
            OcrModelDirBox.Text = settings.OcrModelDirectory;
            ElementModelPathBox.Text = settings.ElementModelPath;
            InferenceIdleBox.Text = settings.InferenceCacheIdleMinutes.ToString(CultureInfo.InvariantCulture);
            AutoStartCheck.IsChecked = settings.AutoStart;
            AutoUpdateCheck.IsChecked = settings.AutoUpdate;
            (string proxyScheme, string proxyAddress) = ProxyConfig.Split(settings.Proxy);
            SelectComboTag(ProxyProtocolCombo, proxyScheme);
            ProxyAddressBox.Text = proxyAddress;
        }
        finally
        {
            _loading = false;
        }

        UpdateAuthControls();
        UpdateEndpointPreview();
    }

    public void RefreshStatus()
    {
        bool running = _context.IsRunning;
        ServiceStatusText.Text = "服务状态：" + _context.ServiceStatusText;
        string status = _context.ServiceStatusText;
        Color color = running
            ? Color.FromRgb(22, 128, 61)
            : string.IsNullOrWhiteSpace(status) || status == "已停止"
                ? Color.FromRgb(95, 105, 125)
                : Color.FromRgb(185, 28, 28);
        ServiceStatusText.Foreground = new SolidColorBrush(color);
        StartButton.IsEnabled = !running && !_busy;
        StopButton.IsEnabled = running && !_busy;
        SaveButton.IsEnabled = !_busy;
        CheckUpdateButton.IsEnabled = !_busy;
        DownloadModelsButton.IsEnabled = !_busy;
        if (!_busy)
        {
            EndpointText.Text = "MCP 地址：" + _context.Endpoint;
        }

        UpdateStatusText.Text = "更新状态：" + _context.Updates.Status;
        RefreshRecordingStatus();
    }

    private void RefreshRecordingStatus()
    {
        RecorderStatusSnapshot status = _context.Recorder.GetStatusSnapshot();
        Color color;
        string text;
        if (status.Phase == "recording")
        {
            text = "状态：录制中 · " + status.EventCount.ToString(CultureInfo.InvariantCulture) + " 事件 · " +
                   status.FrameCount.ToString(CultureInfo.InvariantCulture) + " 截图 · " +
                   FormatElapsed(status.ElapsedMs);
            color = Color.FromRgb(22, 128, 61);
        }
        else if (status.Phase == "analyzing")
        {
            string progress = status.AnalysisTotal > 0
                ? "（" + status.AnalysisCompleted.ToString(CultureInfo.InvariantCulture) + "/" +
                  status.AnalysisTotal.ToString(CultureInfo.InvariantCulture) + "）"
                : string.Empty;
            text = "状态：分析中" + progress + " · " + (status.AnalysisStage ?? "preparing");
            color = Color.FromRgb(79, 70, 229);
        }
        else
        {
            text = "状态：未录制";
            if (!string.IsNullOrWhiteSpace(status.LastSessionId))
            {
                text = "状态：空闲 · 最近记录 " + status.LastSessionId + "（" + (status.LastStatus ?? "unknown") + "）";
            }

            color = Color.FromRgb(95, 105, 125);
        }

        RecordStatusText.Text = text;
        RecordStatusText.Foreground = new SolidColorBrush(color);
        RecordStartButton.IsEnabled = !_busy && !_recordingBusy && status.CanStart;
        RecordStopButton.IsEnabled = !_recordingBusy && status.CanStop;
    }

    private static string FormatElapsed(long milliseconds)
    {
        TimeSpan span = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return span.TotalHours >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", (int)span.TotalHours, span.Minutes, span.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", span.Minutes, span.Seconds);
    }

    private async void RecordStart_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingBusy)
        {
            return;
        }

        _recordingBusy = true;
        RefreshStatus();
        try
        {
            var result = await _context.Recorder.StartAsync(new RecordingStartOptions());
            string id = result["id"]?.GetValue<string>() ?? string.Empty;
            SetMessage("操作记录已开始：" + id);
        }
        catch (Exception ex)
        {
            SetMessage("开始记录失败：" + ex.Message, error: true);
        }
        finally
        {
            _recordingBusy = false;
            RefreshStatus();
        }
    }

    private async void RecordStop_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingBusy)
        {
            return;
        }

        _recordingBusy = true;
        RefreshStatus();
        try
        {
            var result = await _context.Recorder.StopAsync(waitMs: 0);
            string status = result["status"]?.GetValue<string>() ?? "analyzing";
            SetMessage(status == "analyzing"
                ? "已停止录制，正在后台分析关键区域并生成结构化操作记录…"
                : "操作记录已生成。");
        }
        catch (Exception ex)
        {
            SetMessage("停止记录失败：" + ex.Message, error: true);
        }
        finally
        {
            _recordingBusy = false;
            RefreshStatus();
        }
    }

    private string? GetDatabasePath()
    {
        try
        {
            string directory = McpSettingsStore.EffectiveDataDirectory(_context.Settings);
            return string.IsNullOrWhiteSpace(directory) ? null : LingoDatabase.GetDatabasePath(directory);
        }
        catch
        {
            return null;
        }
    }

    private sealed record TaskListItem(string TaskId, string Name, string Schedule, string Chain, string NextRun, string LastRun, string Status);

    private sealed record LogListItem(string Time, string Level, string Category, string Message);

    private sealed record ChainListItem(string Id, string Name, string Description, string StepCount, string UpdatedAt);

    private static string PrettyTime(string isoText)
    {
        return DateTime.TryParse(isoText, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime value)
            ? value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : isoText;
    }

    private async Task RefreshChainsAsync()
    {
        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            return;
        }

        try
        {
            (_, List<ActionChainRow> rows) = await Task.Run(
                () => ActionChainStore.ListChains(databasePath, 100, 0)).ConfigureAwait(true);
            _chains = rows;
            _chainRows = rows.ToDictionary(c => c.Id, StringComparer.Ordinal);
            List<string> display = rows
                .Select(c => c.Name + "（" + c.Id + "）")
                .ToList();
            TaskChainCombo.ItemsSource = display;
            if (display.Count > 0 && TaskChainCombo.SelectedIndex < 0)
            {
                TaskChainCombo.SelectedIndex = 0;
            }

            string? selectedId = ChainList.SelectedItem is ChainListItem selected
                ? selected.Id
                : _editingChainId;
            var chainItems = rows.Select(c => new ChainListItem(
                c.Id, c.Name, c.Description,
                c.StepCount.ToString(CultureInfo.InvariantCulture),
                PrettyTime(c.UpdatedAt))).ToList();
            ChainList.ItemsSource = chainItems;
            if (selectedId is not null)
            {
                ChainList.SelectedItem = chainItems.FirstOrDefault(i => i.Id == selectedId);
            }

            UpdateChainActionButtons();
        }
        catch (Exception ex)
        {
            SetMessage("读取动作链列表失败：" + ex.Message, error: true);
        }
    }

    private void UpdateChainActionButtons()
    {
        bool hasSelection = ChainList.SelectedItem is ChainListItem;
        ChainDeleteButton.IsEnabled = hasSelection;
        ChainSaveButton.IsEnabled = hasSelection;
        ChainSaveAsNewButton.IsEnabled = ChainJsonBox.Text.Trim().Length > 0;
    }

    private void ChainList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateChainActionButtons();
        if (ChainList.SelectedItem is not ChainListItem item ||
            !_chainRows.TryGetValue(item.Id, out ActionChainRow? row))
        {
            return;
        }

        _editingChainId = row.Id;
        ChainNameBox.Text = row.Name;
        ChainDescBox.Text = row.Description;
        ChainJsonBox.Text = FormatChainJson(row.ChainJson, out _);
        SetChainJsonError(string.Empty);
    }

    private static string FormatChainJson(string text, out string error)
    {
        error = string.Empty;
        try
        {
            JsonNode? node = JsonNode.Parse(text);
            return node?.ToJsonString(JsonDefaults.Indented) ?? text;
        }
        catch (JsonException ex)
        {
            error = DescribeJsonError(ex);
            return text;
        }
    }

    private static string DescribeJsonError(JsonException ex)
    {
        return "JSON 解析失败：" + ex.Message;
    }

    private void SetChainJsonError(string message)
    {
        ChainJsonErrorText.Text = message;
    }

    /// <summary>Parses and validates the editor JSON; on success returns the chain node with merged metadata.</summary>
    private JsonObject? TryReadChainEditorJson(ActionChainRow? existing)
    {
        string text = ChainJsonBox.Text.Trim();
        if (text.Length == 0)
        {
            SetChainJsonError("动作链 JSON 不能为空。");
            return null;
        }

        JsonObject? node;
        try
        {
            node = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException ex)
        {
            SetChainJsonError(DescribeJsonError(ex));
            return null;
        }

        if (node is null)
        {
            SetChainJsonError("动作链 JSON 必须是一个对象。");
            return null;
        }

        if (node["steps"] is not JsonArray steps || steps.Count < 1 || steps.Count > 1000)
        {
            SetChainJsonError("动作链必须包含 steps 数组（1 到 1000 个步骤）。");
            return null;
        }

        string name = ChainNameBox.Text.Trim();
        string description = ChainDescBox.Text.Trim();
        if (name.Length == 0)
        {
            name = existing?.Name ?? ("动作链 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }

        node["name"] = name;
        node["description"] = description;
        SetChainJsonError(string.Empty);
        return node;
    }

    private void ChainFormat_Click(object sender, RoutedEventArgs e)
    {
        string formatted = FormatChainJson(ChainJsonBox.Text, out string error);
        if (!string.IsNullOrEmpty(error))
        {
            SetChainJsonError(error);
            return;
        }

        ChainJsonBox.Text = formatted;
        SetChainJsonError(string.Empty);
    }

    private void ChainNew_Click(object sender, RoutedEventArgs e)
    {
        _editingChainId = null;
        ChainList.SelectedItem = null;
        ChainNameBox.Text = string.Empty;
        ChainDescBox.Text = string.Empty;
        ChainJsonBox.Text = "{\n  \"name\": \"\",\n  \"description\": \"\",\n  \"steps\": [\n    { \"action\": \"info\" }\n  ]\n}";
        SetChainJsonError(string.Empty);
        ChainNameBox.Focus();
    }

    private async void ChainSave_Click(object sender, RoutedEventArgs e)
    {
        await SaveChainAsync(saveAsNew: false);
    }

    private async void ChainSaveAsNew_Click(object sender, RoutedEventArgs e)
    {
        await SaveChainAsync(saveAsNew: true);
    }

    private async Task SaveChainAsync(bool saveAsNew)
    {
        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            SetMessage("数据目录不可用，无法保存动作链。", error: true);
            return;
        }

        ActionChainRow? existing = null;
        string? targetId = saveAsNew ? null : _editingChainId;
        if (targetId is not null)
        {
            _chainRows.TryGetValue(targetId, out existing);
            if (existing is null)
            {
                SetMessage("请先在列表中选择要修改的动作链，或使用「另存为新链」。", error: true);
                return;
            }
        }

        JsonObject? node = TryReadChainEditorJson(existing);
        if (node is null)
        {
            return;
        }

        string name = (string?)node["name"] ?? string.Empty;
        string description = (string?)node["description"] ?? string.Empty;
        int stepCount = ((JsonArray)node["steps"]!).Count;
        string chainJson = node.ToJsonString(JsonDefaults.Compact);

        try
        {
            if (targetId is null)
            {
                ActionChainRow row = ActionChainStore.SaveChain(
                    databasePath, chainJson, name, description, stepCount);
                _editingChainId = row.Id;
                AppDbLog.Info("chain", "动作链已保存：" + row.Id + "（" + row.Name + "，" +
                                      stepCount.ToString(CultureInfo.InvariantCulture) + " 个步骤）。");
                SetMessage("动作链已保存：" + row.Id);
            }
            else
            {
                ActionChainStore.UpdateChain(databasePath, targetId, chainJson, name, description, stepCount);
                AppDbLog.Info("chain", "动作链已覆盖更新：" + targetId + "（" + name + "，" +
                                      stepCount.ToString(CultureInfo.InvariantCulture) + " 个步骤）。");
                SetMessage("动作链已覆盖更新：" + targetId);
            }
        }
        catch (Exception ex)
        {
            SetMessage("保存动作链失败：" + ex.Message, error: true);
            return;
        }

        await RefreshChainsAsync();
        await RefreshTasksAsync(preserveSelection: true);
    }

    private async void ChainDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ChainList.SelectedItem is not ChainListItem item)
        {
            return;
        }

        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            return;
        }

        try
        {
            List<ScheduledTaskRow> tasks = ScheduledTaskStore.List(databasePath);
            List<string> referencing = tasks
                .Where(t => t.ChainId == item.Id)
                .Select(t => t.Name)
                .ToList();
            if (referencing.Count > 0)
            {
                SetMessage("动作链被定时任务引用，无法删除：" + string.Join("、", referencing), error: true);
                return;
            }
        }
        catch (Exception ex)
        {
            SetMessage("检查定时任务引用失败：" + ex.Message, error: true);
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this, "确定删除动作链「" + item.Name + "」（" + item.Id + "）吗？", "删除动作链",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            ActionChainStore.DeleteChain(databasePath, item.Id);
            AppDbLog.Info("chain", "动作链已删除：" + item.Id + "（" + item.Name + "）。");
            SetMessage("动作链已删除：" + item.Id);
        }
        catch (Exception ex)
        {
            SetMessage("删除动作链失败：" + ex.Message, error: true);
            return;
        }

        if (_editingChainId == item.Id)
        {
            _editingChainId = null;
        }

        await RefreshChainsAsync();
        await RefreshTasksAsync(preserveSelection: true);
    }

    private async void ChainRefresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshChainsAsync();
    }

    private async Task RefreshTasksAsync(bool preserveSelection)
    {
        if (_tasksBusy || !IsLoaded)
        {
            return;
        }

        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            return;
        }

        _tasksBusy = true;
        try
        {
            List<ScheduledTaskRow> rows = await Task.Run(
                () => ScheduledTaskStore.List(databasePath)).ConfigureAwait(true);
            _taskRows = rows.ToDictionary(r => r.TaskId, StringComparer.Ordinal);
            string? selectedId = preserveSelection && TaskList.SelectedItem is TaskListItem selected
                ? selected.TaskId
                : null;

            var items = rows.Select(r =>
            {
                string chainName = string.IsNullOrWhiteSpace(r.ChainName) ? r.ChainId : r.ChainName!;
                return new TaskListItem(
                    r.TaskId,
                    r.Name,
                    DescribeSchedule(r),
                    chainName,
                    r.NextRunAt is null ? "-" : r.NextRunAt,
                    r.LastRunStatus is null
                        ? "未运行"
                        : r.LastRunStatus switch
                        {
                            "success" => "成功",
                            "failure" => "失败",
                            "skipped_invalid_schedule" => "计划无效",
                            _ => r.LastRunStatus,
                        },
                    r.Enabled ? "已启用" : "已停用");
            }).ToList();
            TaskList.ItemsSource = items;
            if (selectedId is not null)
            {
                TaskList.SelectedItem = items.FirstOrDefault(i => i.TaskId == selectedId);
            }

            UpdateTaskActionButtons();
        }
        catch (Exception ex)
        {
            McpLog.Warn("刷新定时任务列表失败：" + ex.Message);
        }
        finally
        {
            _tasksBusy = false;
        }
    }

    private static string DescribeSchedule(ScheduledTaskRow row)
    {
        string time = row.TimeOfDay;
        return row.ScheduleType switch
        {
            "daily" => "每天 " + time,
            "weekly" => "每周" + DayName(row.DayOfWeek) + " " + time,
            "monthly" => "每月 " + (row.DayOfMonth?.ToString(CultureInfo.InvariantCulture) ?? "?") + " 日 " + time,
            _ => row.ScheduleType + " " + time,
        };
    }

    private static string DayName(int? day) => day switch
    {
        1 => "一",
        2 => "二",
        3 => "三",
        4 => "四",
        5 => "五",
        6 => "六",
        0 => "日",
        _ => "?",
    };

    private void UpdateTaskActionButtons()
    {
        bool hasSelection = TaskList.SelectedItem is TaskListItem;
        TaskDeleteButton.IsEnabled = hasSelection;
        TaskToggleButton.IsEnabled = hasSelection;
        TaskRunNowButton.IsEnabled = hasSelection && !_tasksBusy;
    }

    private void TaskList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateTaskActionButtons();
        if (TaskList.SelectedItem is not TaskListItem item ||
            !_taskRows.TryGetValue(item.TaskId, out ScheduledTaskRow? row))
        {
            return;
        }

        _editingTaskId = row.TaskId;
        TaskNameBox.Text = row.Name;
        SelectComboTag(TaskScheduleCombo, row.ScheduleType);
        if (row.ScheduleType == "weekly" && row.DayOfWeek is int dow)
        {
            TaskDayOfWeekCombo.SelectedIndex = dow switch
            {
                0 => 6,
                1 => 0,
                2 => 1,
                3 => 2,
                4 => 3,
                5 => 4,
                6 => 5,
                _ => 0,
            };
        }
        else
        {
            TaskDayOfWeekCombo.SelectedIndex = 0;
        }

        TaskDayOfMonthBox.Text = (row.DayOfMonth ?? 1).ToString(CultureInfo.InvariantCulture);
        TaskTimeBox.Text = row.TimeOfDay;
        int chainIndex = _chains.FindIndex(c => c.Id == row.ChainId);
        TaskChainCombo.SelectedIndex = chainIndex >= 0 ? chainIndex : -1;
        UpdateScheduleEditorVisibility();
    }

    private void TaskScheduleCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateScheduleEditorVisibility();
    }

    private void UpdateScheduleEditorVisibility()
    {
        string type = SelectedComboTag(TaskScheduleCombo, "daily");
        TaskDayOfWeekCombo.Visibility = type == "weekly" ? Visibility.Visible : Visibility.Collapsed;
        TaskDayOfMonthBox.Visibility = type == "monthly" ? Visibility.Visible : Visibility.Collapsed;
        TaskDayOfMonthLabel.Visibility = type == "monthly" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TaskNew_Click(object sender, RoutedEventArgs e)
    {
        _editingTaskId = null;
        TaskList.SelectedItem = null;
        TaskNameBox.Text = string.Empty;
        TaskScheduleCombo.SelectedIndex = 0;
        TaskDayOfWeekCombo.SelectedIndex = 0;
        TaskDayOfMonthBox.Text = "1";
        TaskTimeBox.Text = "08:00";
        if (TaskChainCombo.Items.Count > 0)
        {
            TaskChainCombo.SelectedIndex = 0;
        }

        UpdateScheduleEditorVisibility();
        TaskNameBox.Focus();
    }

    private async void TaskSave_Click(object sender, RoutedEventArgs e)
    {
        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            SetMessage("数据目录不可用，无法保存任务。", error: true);
            return;
        }

        string name = TaskNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SetMessage("请填写任务名称。", error: true);
            return;
        }

        if (TaskChainCombo.SelectedIndex < 0 || TaskChainCombo.SelectedIndex >= _chains.Count)
        {
            SetMessage("请选择要执行的动作链（可先通过 MCP 工具 lingo_chain_save 上传）。", error: true);
            return;
        }

        string type = SelectedComboTag(TaskScheduleCombo, "daily");
        int? dayOfWeek = null;
        int? dayOfMonth = null;
        if (type == "weekly")
        {
            string tag = SelectedComboTag(TaskDayOfWeekCombo, "1");
            dayOfWeek = int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) ? d : 1;
        }
        else if (type == "monthly")
        {
            if (!int.TryParse(TaskDayOfMonthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dom) ||
                dom < 1 || dom > 31)
            {
                SetMessage("每月第几天必须是 1 到 31 之间的整数。", error: true);
                return;
            }

            dayOfMonth = dom;
        }

        string time = TaskTimeBox.Text.Trim();
        if (!TimeSpan.TryParseExact(time, @"hh\:mm", CultureInfo.InvariantCulture, out _) ||
            !DateTime.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            SetMessage("时间格式必须是 HH:mm（例如 08:30）。", error: true);
            return;
        }

        if (!time.Contains(':'))
        {
            SetMessage("时间格式必须是 HH:mm（例如 08:30）。", error: true);
            return;
        }

        ActionChainRow chain = _chains[TaskChainCombo.SelectedIndex];
        DateTime? next = ScheduledTaskStore.ComputeNextRun(type, dayOfWeek, dayOfMonth, time, DateTime.Now);
        if (next is null)
        {
            SetMessage("无法计算下次运行时间，请检查计划设置。", error: true);
            return;
        }

        try
        {
            if (_editingTaskId is string editingId)
            {
                ScheduledTaskStore.Update(
                    databasePath, editingId, name, chain.Id, chain.Name, type, dayOfWeek, dayOfMonth,
                    time, ScheduledTaskService.FormatLocal(next));
                AppDbLog.Info("task", "定时任务已更新：「" + name + "」，计划 " + DescribeScheduleType(type, dayOfWeek, dayOfMonth, time) + "。");
                SetMessage("任务已更新：" + name);
            }
            else
            {
                ScheduledTaskStore.Create(
                    databasePath, name, chain.Id, chain.Name, type, dayOfWeek, dayOfMonth,
                    time, ScheduledTaskService.FormatLocal(next));
                AppDbLog.Info("task", "定时任务已创建：「" + name + "」，计划 " + DescribeScheduleType(type, dayOfWeek, dayOfMonth, time) + "。");
                SetMessage("任务已创建：" + name);
            }
        }
        catch (Exception ex)
        {
            SetMessage("保存任务失败：" + ex.Message, error: true);
            return;
        }

        _editingTaskId = null;
        await RefreshTasksAsync(preserveSelection: false);
    }

    private static string DescribeScheduleType(string type, int? dayOfWeek, int? dayOfMonth, string time)
    {
        return type switch
        {
            "daily" => "每天 " + time,
            "weekly" => "每周" + DayName(dayOfWeek) + " " + time,
            "monthly" => "每月 " + (dayOfWeek is null ? dayOfMonth?.ToString(CultureInfo.InvariantCulture) ?? "?" : "?") + " 日 " + time,
            _ => type + " " + time,
        };
    }

    private async void TaskDelete_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item ||
            !_taskRows.TryGetValue(item.TaskId, out ScheduledTaskRow? row))
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this, "确定删除任务「" + row.Name + "」吗？", "删除定时任务",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            return;
        }

        try
        {
            ScheduledTaskStore.Delete(databasePath, row.TaskId);
            AppDbLog.Info("task", "定时任务已删除：「" + row.Name + "」。");
            SetMessage("任务已删除：" + row.Name);
        }
        catch (Exception ex)
        {
            SetMessage("删除任务失败：" + ex.Message, error: true);
            return;
        }

        if (_editingTaskId == row.TaskId)
        {
            _editingTaskId = null;
        }

        await RefreshTasksAsync(preserveSelection: false);
    }

    private async void TaskToggle_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item ||
            !_taskRows.TryGetValue(item.TaskId, out ScheduledTaskRow? row))
        {
            return;
        }

        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            return;
        }

        bool enable = !row.Enabled;
        DateTime? next = enable
            ? ScheduledTaskStore.ComputeNextRun(row.ScheduleType, row.DayOfWeek, row.DayOfMonth, row.TimeOfDay, DateTime.Now)
            : null;
        try
        {
            ScheduledTaskStore.SetEnabled(databasePath, row.TaskId, enable, ScheduledTaskService.FormatLocal(next));
            AppDbLog.Info("task", "定时任务已" + (enable ? "启用" : "停用") + "：「" + row.Name + "」。");
            SetMessage((enable ? "任务已启用：" : "任务已停用：") + row.Name);
        }
        catch (Exception ex)
        {
            SetMessage((enable ? "启用" : "停用") + "任务失败：" + ex.Message, error: true);
            return;
        }

        await RefreshTasksAsync(preserveSelection: true);
    }

    private async void TaskRunNow_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item || _tasksBusy)
        {
            return;
        }

        TaskRunNowButton.IsEnabled = false;
        SetMessage("正在执行任务「" + item.Name + "」…");
        try
        {
            string? error = await _context.Tasks.RunNowAsync(item.TaskId);
            if (error is null)
            {
                SetMessage("任务「" + item.Name + "」执行完成。");
            }
            else
            {
                SetMessage("任务「" + item.Name + "」执行失败：" + error, error: true);
            }
        }
        catch (Exception ex)
        {
            SetMessage("执行任务失败：" + ex.Message, error: true);
        }
        finally
        {
            await RefreshTasksAsync(preserveSelection: true);
        }
    }

    private async void TaskRefresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshChainsAsync();
        await RefreshTasksAsync(preserveSelection: true);
    }

    private async void LogQuery_Click(object sender, RoutedEventArgs e)
    {
        await RefreshLogsAsync();
    }

    private async void LogReset_Click(object sender, RoutedEventArgs e)
    {
        LogCategoryCombo.SelectedIndex = 0;
        LogLevelCombo.SelectedIndex = 0;
        LogStartDatePicker.SelectedDate = null;
        LogEndDatePicker.SelectedDate = null;
        LogKeywordBox.Text = string.Empty;
        await RefreshLogsAsync();
    }

    private async Task RefreshLogsAsync()
    {
        string? databasePath = GetDatabasePath();
        if (databasePath is null)
        {
            SetMessage("数据目录不可用，无法查询日志。", error: true);
            return;
        }

        long? fromMs = LogStartDatePicker.SelectedDate is DateTime from
            ? (long)(new DateTime(from.Year, from.Month, from.Day, 0, 0, 0) - new DateTime(1970, 1, 1)).TotalMilliseconds
            : null;
        long? toMs = LogEndDatePicker.SelectedDate is DateTime to
            ? (long)(new DateTime(to.Year, to.Month, to.Day, 23, 59, 59, 999) - new DateTime(1970, 1, 1)).TotalMilliseconds
            : null;
        string level = SelectedComboTag(LogLevelCombo, "all");
        string category = SelectedComboTag(LogCategoryCombo, "all");

        try
        {
            (int total, List<DbLogRow> rows) = await Task.Run(
                () => AppDbLog.Query(databasePath, fromMs, toMs, LogKeywordBox.Text, level, category, 200, 0))
                .ConfigureAwait(true);
            LogList.ItemsSource = rows.Select(r => new LogListItem(
                r.LoggedAt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                r.Level,
                r.Category switch
                {
                    "chain" => "动作链",
                    "task" => "定时任务",
                    "recording" => "操作记录",
                    "system" => "系统",
                    _ => r.Category,
                },
                r.Message)).ToList();
            LogSummaryText.Text = "共 " + total.ToString(CultureInfo.InvariantCulture) + " 条，显示最近 " +
                                  rows.Count.ToString(CultureInfo.InvariantCulture) + " 条。";
        }
        catch (Exception ex)
        {
            SetMessage("查询日志失败：" + ex.Message, error: true);
        }
    }

    private void SetMessage(string message, bool error = false)
    {
        MessageText.Text = message;
        MessageText.Foreground = new SolidColorBrush(error
            ? Color.FromRgb(185, 28, 28)
            : Color.FromRgb(71, 85, 105));
    }

    private void UpdateAuthControls()
    {
        bool enabled = AuthCheck.IsChecked == true;
        UsernameBox.IsEnabled = enabled;
        TokenBox.IsEnabled = enabled;
        GenerateTokenButton.IsEnabled = enabled;
        CopyTokenButton.IsEnabled = enabled;
    }

    private void UpdateEndpointPreview()
    {
        if (_loading)
        {
            return;
        }

        string address = (BindCombo.SelectedItem as BindAddressOption)?.Address ?? "127.0.0.1";
        if (string.IsNullOrWhiteSpace(address))
        {
            address = "127.0.0.1";
        }

        int port = int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 1, 65535)
            : _context.Settings.Port;
        EndpointText.Text = "MCP 地址：" + McpNetwork.BuildEndpoint(address, port);
    }

    private void BindCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateEndpointPreview();
    }

    private void PortBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(c => !char.IsDigit(c));
    }

    private void AuthCheck_Changed(object sender, RoutedEventArgs e)
    {
        UpdateAuthControls();
    }

    private void GenerateToken_Click(object sender, RoutedEventArgs e)
    {
        TokenBox.Text = McpSettingsStore.GenerateToken();
        SetMessage("已生成新的随机 Token，保存设置后生效。");
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(TokenBox.Text))
            {
                Clipboard.SetText(TokenBox.Text.Trim());
                SetMessage("Token 已复制到剪贴板。");
            }
        }
        catch (Exception ex)
        {
            SetMessage("复制失败：" + ex.Message, error: true);
        }
    }

    private static void SelectComboTag(System.Windows.Controls.ComboBox combo, string? tag)
    {
        string value = (tag ?? string.Empty).Trim();
        foreach (object item in combo.Items)
        {
            if (item is System.Windows.Controls.ComboBoxItem comboItem &&
                string.Equals(Convert.ToString(comboItem.Tag), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = comboItem;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private static string SelectedComboTag(System.Windows.Controls.ComboBox combo, string fallback)
    {
        return combo.SelectedItem is System.Windows.Controls.ComboBoxItem item && item.Tag is not null
            ? Convert.ToString(item.Tag) ?? fallback
            : fallback;
    }

    private void BrowseOcrModelDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 PP-OCR 模型目录（包含 det/rec/cls onnx 文件）",
        };
        string current = OcrModelDirBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }
        else
        {
            string candidate = Path.Combine(AppContext.BaseDirectory, "Models", "ocr");
            if (Directory.Exists(candidate))
            {
                dialog.InitialDirectory = candidate;
            }
        }

        if (dialog.ShowDialog(this) == true)
        {
            OcrModelDirBox.Text = dialog.FolderName;
        }
    }

    private void BrowseElementModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择元素识别 ONNX 模型",
            Filter = "ONNX 模型 (*.onnx)|*.onnx|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        string current = ElementModelPathBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(current))
        {
            string? dir = Path.GetDirectoryName(current);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                dialog.InitialDirectory = dir;
            }
        }
        else
        {
            string candidate = Path.Combine(AppContext.BaseDirectory, "Models");
            if (Directory.Exists(candidate))
            {
                dialog.InitialDirectory = candidate;
            }
        }

        if (dialog.ShowDialog(this) == true)
        {
            ElementModelPathBox.Text = dialog.FileName;
        }
    }

    private void BrowseDataDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 lingo-mcp 数据目录（SQLite 数据库、模型、缓存与日志）",
        };
        string current = DataDirBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string defaultDir = Path.Combine(appData, "LingoControl");
            Directory.CreateDirectory(defaultDir);
            dialog.InitialDirectory = defaultDir;
        }

        if (dialog.ShowDialog(this) == true)
        {
            DataDirBox.Text = dialog.FolderName;
        }
    }

    private bool TryReadSettingsFromControls(out McpSettings settings, out string error)
    {
        settings = _context.Settings.Clone();
        error = string.Empty;
        settings.BindAddress = (BindCombo.SelectedItem as BindAddressOption)?.Address ?? "127.0.0.1";
        if (string.IsNullOrWhiteSpace(settings.BindAddress))
        {
            settings.BindAddress = "127.0.0.1";
        }

        if (!int.TryParse(PortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) ||
            port < 1 || port > 65535)
        {
            error = "端口必须是 1 到 65535 之间的整数。";
            return false;
        }

        settings.Port = port;
        settings.AuthEnabled = AuthCheck.IsChecked == true;
        settings.AuthUsername = string.IsNullOrWhiteSpace(UsernameBox.Text) ? "lingo" : UsernameBox.Text.Trim();
        settings.AuthToken = TokenBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(settings.AuthToken))
        {
            settings.AuthToken = McpSettingsStore.GenerateToken();
            TokenBox.Text = settings.AuthToken;
        }

        if (!int.TryParse(InferenceIdleBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idleMinutes) ||
            idleMinutes < OnnxInferenceRuntime.MinIdleMinutes || idleMinutes > OnnxInferenceRuntime.MaxIdleMinutes)
        {
            error = "推理缓存空闲回收必须是 0 到 " + OnnxInferenceRuntime.MaxIdleMinutes.ToString(CultureInfo.InvariantCulture) + " 之间的整数（0 表示不清理）。";
            return false;
        }

        settings.DataDirectory = DataDirBox.Text.Trim();
        settings.OcrCacheEnabled = OcrCacheCheck.IsChecked == true;
        settings.ElementCacheEnabled = ElementCacheCheck.IsChecked == true;
        settings.OcrModelTier = SelectedComboTag(OcrTierCombo, OcrService.DefaultModelTier);
        settings.InferenceBackend = SelectedComboTag(InferenceBackendCombo, "auto");
        settings.OcrModelDirectory = OcrModelDirBox.Text.Trim();
        settings.ElementModelPath = ElementModelPathBox.Text.Trim();
        settings.InferenceCacheIdleMinutes = idleMinutes;
        settings.AutoStart = AutoStartCheck.IsChecked == true;
        settings.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        if (!ProxyConfig.TryCompose(
                SelectedComboTag(ProxyProtocolCombo, string.Empty),
                ProxyAddressBox.Text,
                out string proxy,
                out string proxyError))
        {
            error = proxyError;
            return false;
        }

        settings.Proxy = proxy;
        return true;
    }

    private void ProxyProtocolCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        string scheme = SelectedComboTag(ProxyProtocolCombo, string.Empty);
        if (string.IsNullOrEmpty(scheme))
        {
            return;
        }

        string address = ProxyAddressBox.Text.Trim();
        int separator = address.IndexOf("://", StringComparison.Ordinal);
        if (separator > 0)
        {
            ProxyAddressBox.Text = scheme + address[separator..];
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplyAsync(startNow: true, successMessage: "服务已启动。");
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplyAsync(startNow: false, successMessage: "设置已保存并应用。");
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await _context.StopServerAsync();
        SetMessage("服务已停止。");
        RefreshStatus();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        _context.ExitApplication();
    }

    private async Task ApplyAsync(bool startNow, string successMessage)
    {
        if (_busy)
        {
            return;
        }

        if (!TryReadSettingsFromControls(out McpSettings settings, out string inputError))
        {
            SetMessage(inputError, error: true);
            return;
        }

        _busy = true;
        RefreshStatus();
        try
        {
            string? error = await _context.ApplySettingsAsync(settings, startNow);
            if (!string.IsNullOrWhiteSpace(error))
            {
                SetMessage(error, error: true);
                MessageBox.Show(this, error, "lingo-mcp", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetMessage(successMessage);
            }
        }
        catch (Exception ex)
        {
            SetMessage("操作失败：" + ex.Message, error: true);
            MessageBox.Show(this, "操作失败：" + ex.Message, "lingo-mcp", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (!TryReadSettingsFromControls(out McpSettings settings, out string inputError))
        {
            SetMessage(inputError, error: true);
            return;
        }

        _busy = true;
        RefreshStatus();
        SetMessage("正在检查更新…");
        try
        {
            UpdateCheckResult check = await _context.Updates.CheckAsync(settings);
            if (!check.HasUpdates)
            {
                SetMessage(check.Describe());
                MessageBox.Show(this, check.Describe(), "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            MessageBoxResult confirm = MessageBox.Show(
                this,
                check.Describe() + Environment.NewLine + Environment.NewLine + "是否立即下载并应用更新？",
                "发现更新",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                SetMessage("已发现更新，已取消本次应用。");
                return;
            }

            UpdateApplyResult result = await _context.Updates.ApplyAsync(
                check, settings, _context.RequestExitForUpdate);
            SetMessage(result.Message);
            if (!result.RestartRequired)
            {
                MessageBox.Show(this, result.Message, "更新完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            SetMessage("检查更新失败：" + ex.Message, error: true);
            MessageBox.Show(this, "检查更新失败：" + ex.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private async void DownloadModels_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (!TryReadSettingsFromControls(out McpSettings settings, out string inputError))
        {
            SetMessage(inputError, error: true);
            return;
        }

        _busy = true;
        RefreshStatus();
        SetMessage($"正在从 {McpVersion.Current} 版本 Release 下载模型文件…");
        try
        {
            string message = await _context.Updates.DownloadModelsForVersionAsync(settings);
            SetMessage(message);
            MessageBox.Show(this, message, "下载模型", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            string message = "下载同版本模型失败：" + ex.Message;
            SetMessage(message, error: true);
            MessageBox.Show(this, message, "下载模型", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }
}

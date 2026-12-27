using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LingoAgent;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace LingoAgent;

public partial class ActionChainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly ActionChainMemoryStore _store;
    private readonly AgentConfig _config;
    private List<ActionChainMemory> _memories = new();
    private ActionChainMemory? _editing;
    private bool _loading;

    public ActionChainWindow(ActionChainMemoryStore store, AgentConfig config)
    {
        _store = store;
        _config = config.Clone();
        InitializeComponent();
        ExecuteMcpCombo.ItemsSource = _config.McpServers
            .Select(p => $"{p.Name} ({p.Url})")
            .ToList();
        if (_config.McpServers.Count > 0)
        {
            int defaultIndex = _config.McpServers.FindIndex(p => p.Id == _config.DefaultMcpServerId);
            ExecuteMcpCombo.SelectedIndex = defaultIndex >= 0 ? defaultIndex : 0;
        }

        Loaded += (_, _) => RefreshList();
    }

    private void RefreshList(string? selectId = null)
    {
        string query = (SearchBox?.Text ?? string.Empty).Trim();
        _memories = _store.GetAll()
            .Where(m => string.IsNullOrWhiteSpace(query) ||
                        m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.Summary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.ChainJson.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _loading = true;
        try
        {
            var items = _memories.Select(m => new ChainListItem
            {
                Id = m.Id,
                Name = m.Name,
                Summary = string.IsNullOrWhiteSpace(m.Summary) ? "（无概要说明）" : m.Summary,
                UsageText = $"使用 {m.UsageCount} 次 · 更新 {m.UpdatedAt:MM-dd HH:mm}",
            }).ToList();
            MemoryList.ItemsSource = items;
            ChainListItem? selected = items.FirstOrDefault(i => i.Id == selectId) ?? items.FirstOrDefault();
            MemoryList.SelectedItem = selected;
        }
        finally
        {
            _loading = false;
        }

        if (MemoryList.SelectedItem is ChainListItem item)
        {
            LoadMemory(_memories.FirstOrDefault(m => m.Id == item.Id));
        }
        else
        {
            NewMemory();
        }
    }

    private void LoadMemory(ActionChainMemory? memory)
    {
        _editing = memory;
        if (memory is null)
        {
            NameBox.Text = string.Empty;
            SummaryBox.Text = string.Empty;
            ChainJsonBox.Text = string.Empty;
            MetaText.Text = string.Empty;
            return;
        }

        NameBox.Text = memory.Name;
        SummaryBox.Text = memory.Summary;
        ChainJsonBox.Text = memory.ChainJson;
        MetaText.Text = $"ID：{memory.Id} · 已验证：{(memory.Verified ? "是" : "否")} · 创建：{memory.CreatedAt:yyyy-MM-dd HH:mm} · 更新：{memory.UpdatedAt:yyyy-MM-dd HH:mm} · 使用次数：{memory.UsageCount}";
        SetStatus(string.Empty, false);
    }

    private void NewMemory()
    {
        _editing = new ActionChainMemory
        {
            Name = "新动作链",
            Summary = string.Empty,
            ChainJson = "{\n  \"compact\": true,\n  \"steps\": [\n    { \"action\": \"wait\", \"ms\": 500 }\n  ]\n}",
            Verified = true,
        };
        NameBox.Text = _editing.Name;
        SummaryBox.Text = _editing.Summary;
        ChainJsonBox.Text = _editing.ChainJson;
        MetaText.Text = "新动作链（尚未保存）";
        SetStatus(string.Empty, false);
    }

    private void SetStatus(string text, bool error)
    {
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(
            error ? Color.FromRgb(185, 28, 28) : Color.FromRgb(22, 128, 61));
    }

    private void MemoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (MemoryList.SelectedItem is ChainListItem item)
        {
            LoadMemory(_memories.FirstOrDefault(m => m.Id == item.Id));
        }
    }

    private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            RefreshList(_editing?.Id);
            e.Handled = true;
        }
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        MemoryList.SelectedItem = null;
        NewMemory();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshList(_editing?.Id);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_editing is null)
        {
            NewMemory();
        }

        if (_editing is null)
        {
            return;
        }

        if (!ActionChainMemoryStore.ValidateChainJson(
                ChainJsonBox.Text, out string normalizedJson, out _, out string validationError))
        {
            SetStatus(validationError, true);
            MessageBox.Show(this, validationError, "动作链记忆", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _editing.Name = NameBox.Text.Trim();
            _editing.Summary = SummaryBox.Text.Trim();
            _editing.ChainJson = normalizedJson;
            _editing.Verified = true;
            _store.Save(_editing);
            ChainJsonBox.Text = normalizedJson;
            SetStatus("已保存。", false);
            RefreshList(_editing.Id);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
            MessageBox.Show(this, ex.Message, "动作链记忆", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_editing is null || string.IsNullOrWhiteSpace(_editing.Name) || MetaText.Text.Contains("尚未保存"))
        {
            SetStatus("当前没有可删除的已保存动作链。", true);
            return;
        }

        if (MessageBox.Show(this, $"确定删除动作链记忆“{_editing.Name}”？", "动作链记忆",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _store.Delete(_editing.Id);
            SetStatus("已删除。", false);
            RefreshList();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
    }

    private void FormatJson_Click(object sender, RoutedEventArgs e)
    {
        if (!ActionChainMemoryStore.ValidateChainJson(
                ChainJsonBox.Text, out string normalizedJson, out _, out string error))
        {
            SetStatus(error, true);
            return;
        }

        ChainJsonBox.Text = normalizedJson;
        SetStatus("JSON 格式有效。", false);
    }

    private async void Execute_Click(object sender, RoutedEventArgs e)
    {
        if (!ActionChainMemoryStore.ValidateChainJson(
                ChainJsonBox.Text, out _, out JsonObject? chain, out string error) || chain is null)
        {
            SetStatus(error, true);
            MessageBox.Show(this, error, "动作链记忆", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int mcpIndex = ExecuteMcpCombo.SelectedIndex;
        if (mcpIndex < 0 || mcpIndex >= _config.McpServers.Count)
        {
            SetStatus("请先配置并选择 MCP 服务器。", true);
            return;
        }

        ExecuteButton.IsEnabled = false;
        SetStatus("正在通过 MCP 执行动作链…", false);
        try
        {
            var client = new McpClient(_config.McpServers[mcpIndex]);
            McpToolResult result = await client.RunChainAsync(chain);
            if (result.IsError)
            {
                SetStatus("执行失败：" + (result.ErrorMessage ?? "未知错误"), true);
                MessageBox.Show(this, "动作链执行失败：" + (result.ErrorMessage ?? "未知错误"),
                    "动作链记忆", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_editing is not null && !MetaText.Text.Contains("尚未保存"))
            {
                try
                {
                    _store.RecordUsage(_editing.Id);
                }
                catch
                {
                    // best-effort usage counter
                }
            }

            SetStatus("执行成功：" + SummarizeResult(result), false);
        }
        catch (Exception ex)
        {
            SetStatus("执行失败：" + ex.Message, true);
            MessageBox.Show(this, "动作链执行失败：" + ex.Message, "动作链记忆",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ExecuteButton.IsEnabled = true;
        }
    }

    private static string SummarizeResult(McpToolResult result)
    {
        if (result.Result is JsonObject root && root["steps"] is JsonArray steps)
        {
            return $"{steps.Count} 个步骤已完成";
        }

        return "动作链已完成";
    }

    private sealed class ChainListItem
    {
        public string Id { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        public string Summary { get; init; } = string.Empty;

        public string UsageText { get; init; } = string.Empty;
    }
}

using System.Globalization;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Media;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace LingoAgent;

public partial class SettingsWindow : Window
{
    private readonly ConfigStore _store;
    private readonly LlmClient _llmClient = new();
    private AgentConfig _config;
    private bool _loading;
    private int _currentPage;

    private static readonly ContextOption[] ContextOptions =
    {
        new(4 * 1024, "4K"),
        new(8 * 1024, "8K"),
        new(16 * 1024, "16K"),
        new(32 * 1024, "32K"),
        new(64 * 1024, "64K"),
        new(128 * 1024, "128K"),
        new(256 * 1024, "256K"),
        new(512 * 1024, "512K"),
        new(1024 * 1024, "1M"),
    };

    public SettingsWindow(ConfigStore store, AgentConfig config)
    {
        _store = store;
        _config = config.Clone();
        ConfigStore.Normalize(_config);
        InitializeComponent();
        LlmContext.ItemsSource = ContextOptions;
        LlmContext.DisplayMemberPath = nameof(ContextOption.Label);
        DataDirText.Text = $"{AgentPaths.DataDirectory}\n数据库：{AgentPaths.DatabaseFile}";
        Loaded += (_, _) =>
        {
            RefreshLlmList();
            RefreshMcpList();
            LoadGeneralFields();
            SwitchPage(0);
        };
    }

    public AgentConfig ResultConfig { get; private set; } = new();

    private void SwitchPage(int index)
    {
        _currentPage = Math.Clamp(index, 0, 2);
        LlmPage.Visibility = _currentPage == 0 ? Visibility.Visible : Visibility.Collapsed;
        McpPage.Visibility = _currentPage == 1 ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = _currentPage == 2 ? Visibility.Visible : Visibility.Collapsed;
        NavLlm.Tag = _currentPage == 0 ? "active" : "idle";
        NavMcp.Tag = _currentPage == 1 ? "active" : "idle";
        NavGeneral.Tag = _currentPage == 2 ? "active" : "idle";
    }

    private void NavLlm_Click(object sender, RoutedEventArgs e) => SwitchPage(0);

    private void NavMcp_Click(object sender, RoutedEventArgs e) => SwitchPage(1);

    private void NavGeneral_Click(object sender, RoutedEventArgs e) => SwitchPage(2);

    private void RefreshLlmList(int? selectIndex = null)
    {
        int wanted = selectIndex ?? Math.Max(0, LlmList.SelectedIndex);
        _loading = true;
        try
        {
            var items = new List<string>();
            for (int i = 0; i < _config.LlmProfiles.Count; i++)
            {
                LlmProfile p = _config.LlmProfiles[i];
                string suffix = p.Id == _config.DefaultLlmId ? " [默认]" : string.Empty;
                items.Add($"{p.Name} ({p.Model}){suffix}");
            }

            LlmList.ItemsSource = items;
            if (items.Count > 0)
            {
                LlmList.SelectedIndex = Math.Clamp(wanted, 0, items.Count - 1);
            }
        }
        finally
        {
            _loading = false;
        }

        LoadLlmFields(LlmList.SelectedIndex);
    }

    private void RefreshMcpList(int? selectIndex = null)
    {
        int wanted = selectIndex ?? Math.Max(0, McpList.SelectedIndex);
        _loading = true;
        try
        {
            var items = new List<string>();
            for (int i = 0; i < _config.McpServers.Count; i++)
            {
                McpServerProfile p = _config.McpServers[i];
                string suffix = p.Id == _config.DefaultMcpServerId ? " [默认]" : string.Empty;
                items.Add($"{p.Name} ({p.Url}){suffix}");
            }

            McpList.ItemsSource = items;
            if (items.Count > 0)
            {
                McpList.SelectedIndex = Math.Clamp(wanted, 0, items.Count - 1);
            }
        }
        finally
        {
            _loading = false;
        }

        LoadMcpFields(McpList.SelectedIndex);
    }

    private void LlmList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SaveCurrentLlmFields();
        LoadLlmFields(LlmList.SelectedIndex);
    }

    private void McpList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SaveCurrentMcpFields();
        LoadMcpFields(McpList.SelectedIndex);
    }

    private void LoadLlmFields(int index)
    {
        if (index < 0 || index >= _config.LlmProfiles.Count)
        {
            return;
        }

        LlmProfile p = _config.LlmProfiles[index];
        LlmName.Text = p.Name;
        LlmBaseUrl.Text = p.BaseUrl;
        LlmApiKey.Password = p.ApiKey;
        var modelItems = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.Model))
        {
            modelItems.Add(p.Model);
        }

        LlmModel.ItemsSource = modelItems;
        LlmModel.SelectedItem = string.IsNullOrWhiteSpace(p.Model) ? null : p.Model;
        ContextOption contextOption = ContextOptions.FirstOrDefault(o => o.Value == p.ContextWindow)
                                      ?? ContextOptions.FirstOrDefault(o => o.Value >= p.ContextWindow)
                                      ?? ContextOptions[^1];
        LlmContext.SelectedItem = contextOption;
        LlmTemperature.Text = p.Temperature.ToString("0.##", CultureInfo.InvariantCulture);
        LlmMaxTokens.Text = p.MaxTokens.ToString(CultureInfo.InvariantCulture);
        LlmTimeout.Text = p.TimeoutMs.ToString(CultureInfo.InvariantCulture);
        LlmJsonMode.IsChecked = p.JsonMode;
        LlmTestStatus.Text = string.Empty;

        var options = new List<FallbackOption> { new(string.Empty, "（无）") };
        for (int i = 0; i < _config.LlmProfiles.Count; i++)
        {
            if (i == index)
            {
                continue;
            }

            options.Add(new FallbackOption(_config.LlmProfiles[i].Id, _config.LlmProfiles[i].Name));
        }

        LlmFallback.ItemsSource = options;
        LlmFallback.DisplayMemberPath = nameof(FallbackOption.Label);
        LlmFallback.SelectedItem = options.FirstOrDefault(o => o.Id == p.FallbackProfileId) ?? options[0];
    }

    private void SaveCurrentLlmFields()
    {
        int index = LlmList.SelectedIndex;
        if (index < 0 || index >= _config.LlmProfiles.Count)
        {
            return;
        }

        LlmProfile p = _config.LlmProfiles[index];
        p.Name = LlmName.Text.Trim();
        p.BaseUrl = LlmBaseUrl.Text.Trim();
        p.ApiKey = LlmApiKey.Password.Trim();
        p.Model = (LlmModel.SelectedItem as string ?? LlmModel.Text).Trim();
        if (LlmContext.SelectedItem is ContextOption contextOption)
        {
            p.ContextWindow = contextOption.Value;
        }

        p.Temperature = ClampDouble(LlmTemperature.Text, p.Temperature, 0, 2);
        p.MaxTokens = ClampInt(LlmMaxTokens.Text, p.MaxTokens, 16, 32768);
        p.TimeoutMs = ClampInt(LlmTimeout.Text, p.TimeoutMs, 1000, 3600000);
        p.JsonMode = LlmJsonMode.IsChecked == true;
        p.FallbackProfileId = (LlmFallback.SelectedItem as FallbackOption)?.Id ?? string.Empty;
    }

    private void SaveCurrentMcpFields()
    {
        int index = McpList.SelectedIndex;
        if (index < 0 || index >= _config.McpServers.Count)
        {
            return;
        }

        McpServerProfile p = _config.McpServers[index];
        p.Name = McpName.Text.Trim();
        p.Url = McpUrl.Text.Trim();
        p.AuthMode = (McpAuth.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "none";
        p.Username = McpUser.Text.Trim();
        p.Token = McpToken.Password.Trim();
        p.TimeoutMs = ClampInt(McpTimeout.Text, p.TimeoutMs, 1000, 3600000);
    }

    private void LoadMcpFields(int index)
    {
        if (index < 0 || index >= _config.McpServers.Count)
        {
            return;
        }

        McpServerProfile p = _config.McpServers[index];
        McpName.Text = p.Name;
        McpUrl.Text = p.Url;
        foreach (ComboBoxItem item in McpAuth.Items)
        {
            if (string.Equals(item.Content?.ToString(), p.AuthMode, StringComparison.OrdinalIgnoreCase))
            {
                McpAuth.SelectedItem = item;
                break;
            }
        }

        if (McpAuth.SelectedItem is null && McpAuth.Items.Count > 0)
        {
            McpAuth.SelectedIndex = 0;
        }

        McpUser.Text = p.Username;
        McpToken.Password = p.Token;
        McpTimeout.Text = p.TimeoutMs.ToString(CultureInfo.InvariantCulture);
        McpTestStatus.Text = string.Empty;
    }

    private static int ClampInt(string text, int fallback, int min, int max)
    {
        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? Math.Clamp(value, min, max)
            : fallback;
    }

    private static double ClampDouble(string text, double fallback, double min, double max)
    {
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? Math.Clamp(value, min, max)
            : fallback;
    }

    private void AddLlm_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentLlmFields();
        _config.LlmProfiles.Add(new LlmProfile { Name = "新模型", BaseUrl = "http://127.0.0.1:11434/v1" });
        RefreshLlmList(_config.LlmProfiles.Count - 1);
    }

    private void SaveLlm_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentLlmFields();
        RefreshLlmList(LlmList.SelectedIndex);
    }

    private void DeleteLlm_Click(object sender, RoutedEventArgs e)
    {
        int index = LlmList.SelectedIndex;
        if (index < 0 || _config.LlmProfiles.Count <= 1)
        {
            MessageBox.Show(this, "至少需要保留一个 LLM 模型配置。", "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(this, "确定删除该 LLM 模型配置？", "LinGo Agent",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        string id = _config.LlmProfiles[index].Id;
        _config.LlmProfiles.RemoveAt(index);
        foreach (LlmProfile p in _config.LlmProfiles.Where(p => p.FallbackProfileId == id))
        {
            p.FallbackProfileId = string.Empty;
        }

        if (_config.DefaultLlmId == id)
        {
            _config.DefaultLlmId = _config.LlmProfiles[0].Id;
        }

        RefreshLlmList(Math.Min(index, _config.LlmProfiles.Count - 1));
    }

    private void DefaultLlm_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentLlmFields();
        int index = LlmList.SelectedIndex;
        if (index >= 0 && index < _config.LlmProfiles.Count)
        {
            _config.DefaultLlmId = _config.LlmProfiles[index].Id;
            RefreshLlmList(index);
        }
    }

    private void AddMcp_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentMcpFields();
        _config.McpServers.Add(new McpServerProfile
        {
            Name = "新 MCP 服务器",
            Url = "http://127.0.0.1:8765/mcp",
            AuthMode = "none",
        });
        RefreshMcpList(_config.McpServers.Count - 1);
    }

    private void SaveMcp_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentMcpFields();
        RefreshMcpList(McpList.SelectedIndex);
    }

    private void DeleteMcp_Click(object sender, RoutedEventArgs e)
    {
        int index = McpList.SelectedIndex;
        if (index < 0 || _config.McpServers.Count <= 1)
        {
            MessageBox.Show(this, "至少需要保留一个 MCP 服务器配置。", "LinGo Agent", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(this, "确定删除该 MCP 服务器配置？", "LinGo Agent",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        string id = _config.McpServers[index].Id;
        _config.McpServers.RemoveAt(index);
        if (_config.DefaultMcpServerId == id)
        {
            _config.DefaultMcpServerId = _config.McpServers[0].Id;
        }

        RefreshMcpList(Math.Min(index, _config.McpServers.Count - 1));
    }

    private void DefaultMcp_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentMcpFields();
        int index = McpList.SelectedIndex;
        if (index >= 0 && index < _config.McpServers.Count)
        {
            _config.DefaultMcpServerId = _config.McpServers[index].Id;
            RefreshMcpList(index);
        }
    }

    private async void LoadLlmModels_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentLlmFields();
        int index = LlmList.SelectedIndex;
        if (index < 0 || index >= _config.LlmProfiles.Count)
        {
            return;
        }

        string currentModel = _config.LlmProfiles[index].Model;
        LlmLoadModelsButton.IsEnabled = false;
        LlmTestStatus.Text = "正在从服务加载模型列表…";
        LlmTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        try
        {
            List<string> models = await _llmClient.ListModelsAsync(_config.LlmProfiles[index]);
            LlmModel.ItemsSource = models;
            if (!string.IsNullOrWhiteSpace(currentModel) && models.Contains(currentModel, StringComparer.OrdinalIgnoreCase))
            {
                LlmModel.SelectedItem = models.First(m => string.Equals(m, currentModel, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                LlmModel.SelectedIndex = 0;
            }

            LlmTestStatus.Text = $"已加载 {models.Count} 个模型，请在下拉框中选择。";
            LlmTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(22, 128, 61));
        }
        catch (Exception ex)
        {
            LlmTestStatus.Text = "加载模型失败：" + ex.Message;
            LlmTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
        }
        finally
        {
            LlmLoadModelsButton.IsEnabled = true;
        }
    }

    private async void LlmTest_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentLlmFields();
        int index = LlmList.SelectedIndex;
        if (index < 0 || index >= _config.LlmProfiles.Count)
        {
            return;
        }

        LlmTestButton.IsEnabled = false;
        LlmTestStatus.Text = "测试中…";
        try
        {
            string message = await _llmClient.TestConnectionAsync(_config.LlmProfiles[index]);
            LlmTestStatus.Text = message;
            LlmTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(22, 128, 61));
        }
        catch (Exception ex)
        {
            LlmTestStatus.Text = "测试失败：" + ex.Message;
            LlmTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
        }
        finally
        {
            LlmTestButton.IsEnabled = true;
        }
    }

    private async void McpTest_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentMcpFields();
        int index = McpList.SelectedIndex;
        if (index < 0 || index >= _config.McpServers.Count)
        {
            return;
        }

        McpTestButton.IsEnabled = false;
        McpTestStatus.Text = "测试中…";
        try
        {
            var client = new McpClient(_config.McpServers[index]);
            McpTestResult result = await client.TestConnectionAsync();
            McpTestStatus.Text = result.Message;
            McpTestStatus.Foreground = new SolidColorBrush(
                result.Ok ? Color.FromRgb(22, 128, 61) : Color.FromRgb(185, 28, 28));
        }
        catch (Exception ex)
        {
            McpTestStatus.Text = "测试失败：" + ex.Message;
            McpTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
        }
        finally
        {
            McpTestButton.IsEnabled = true;
        }
    }

    private void LoadGeneralFields()
    {
        MaxStepsBox.Text = _config.MaxSteps.ToString(CultureInfo.InvariantCulture);
        MaxRetriesBox.Text = _config.MaxRetriesPerAction.ToString(CultureInfo.InvariantCulture);
        SaveScreenshotsBox.IsChecked = _config.SaveScreenshots;
        LoopGuardBox.IsChecked = _config.LoopGuardEnabled;
        VoiceLanguageBox.Text = _config.VoiceLanguage;
        VoiceAutoSendBox.IsChecked = _config.VoiceAutoSend;
        ConfirmSensitiveBox.IsChecked = _config.ConfirmSensitiveActions;
        ArtifactRetentionBox.Text = _config.ArtifactRetentionDays.ToString(CultureInfo.InvariantCulture);
        _loading = true;
        try
        {
            (string proxyScheme, string proxyAddress) = ProxyConfig.Split(_config.Proxy);
            SelectComboTag(ProxyProtocolCombo, proxyScheme);
            ProxyAddressBox.Text = proxyAddress;
        }
        finally
        {
            _loading = false;
        }
    }

    private bool SaveGeneralFields()
    {
        _config.MaxSteps = ClampInt(MaxStepsBox.Text, _config.MaxSteps, 1, 200);
        _config.MaxRetriesPerAction = ClampInt(MaxRetriesBox.Text, _config.MaxRetriesPerAction, 0, 10);
        _config.SaveScreenshots = SaveScreenshotsBox.IsChecked == true;
        _config.LoopGuardEnabled = LoopGuardBox.IsChecked == true;
        _config.VoiceLanguage = VoiceLanguageBox.Text.Trim();
        _config.VoiceAutoSend = VoiceAutoSendBox.IsChecked == true;
        _config.ConfirmSensitiveActions = ConfirmSensitiveBox.IsChecked == true;
        _config.ArtifactRetentionDays = ClampInt(ArtifactRetentionBox.Text, _config.ArtifactRetentionDays, 1, 3650);

        if (!ProxyConfig.TryCompose(
                SelectedComboTag(ProxyProtocolCombo, string.Empty),
                ProxyAddressBox.Text,
                out string proxy,
                out string error))
        {
            MessageBox.Show(this, error, "更新代理设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        _config.Proxy = proxy;
        return true;
    }

    private static void SelectComboTag(ComboBox combo, string? tag)
    {
        string value = (tag ?? string.Empty).Trim();
        foreach (object item in combo.Items)
        {
            if (item is ComboBoxItem comboItem &&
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

    private static string SelectedComboTag(ComboBox combo, string fallback)
    {
        return combo.SelectedItem is ComboBoxItem item && item.Tag is not null
            ? Convert.ToString(item.Tag) ?? fallback
            : fallback;
    }

    private void ProxyProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProxyAddressBox is null)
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

    private void BackupDatabase_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "备份 LinGo Agent 数据库",
            Filter = "SQLite 数据库 (*.db)|*.db",
            FileName = $"lingo-agent-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            AgentDataPortability.BackupDatabase(dialog.FileName, _store.DatabasePath);
            DataToolsStatus.Text = "数据库已备份到：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "备份数据库失败：" + ex.Message, "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 LinGo Agent 数据",
            Filter = "JSON 文件 (*.json)|*.json",
            FileName = $"lingo-agent-export-{DateTime.Now:yyyyMMdd-HHmmss}.json",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            SaveCurrentLlmFields();
            SaveCurrentMcpFields();
            SaveGeneralFields();
            AgentDataPortability.ExportJson(dialog.FileName, _store.DatabasePath, _config);
            DataToolsStatus.Text = $"已导出到：{dialog.FileName}（不包含 API Key / Token）";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出数据失败：" + ex.Message, "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入 LinGo Agent 数据",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (MessageBox.Show(this,
                "导入会合并会话与动作链、更新配置（导出文件不含 API Key / Token，本机同名配置的密钥会保留），是否继续？",
                "LinGo Agent 导入", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            AgentImportResult result = AgentDataPortability.ImportJson(dialog.FileName, _store.DatabasePath);
            _config = _store.Load();
            LoadGeneralFields();
            ProxyConfig.SyncToMcpConfig(_config.Proxy);
            ResultConfig = _config.Clone();
            string summary =
                $"导入完成：\n模型 {result.LlmProfiles} 个，MCP {result.McpServers} 个\n" +
                $"会话 {result.Sessions} 个（{result.Messages} 条消息），动作链 {result.ActionChains} 条";
            if (result.Warnings.Count > 0)
            {
                summary += "\n\n警告：\n" + string.Join("\n", result.Warnings.Take(5));
            }

            MessageBox.Show(this, summary, "LinGo Agent 导入",
                MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入数据失败：" + ex.Message, "LinGo Agent",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void SaveAndClose_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentLlmFields();
        SaveCurrentMcpFields();
        if (!SaveGeneralFields())
        {
            return;
        }

        ConfigStore.Normalize(_config);
        _store.Save(_config);
        ProxyConfig.SyncToMcpConfig(_config.Proxy);
        ResultConfig = _config.Clone();
        DialogResult = true;
        Close();
    }

    private sealed record FallbackOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ContextOption(int Value, string Label)
    {
        public override string ToString() => Label;
    }
}

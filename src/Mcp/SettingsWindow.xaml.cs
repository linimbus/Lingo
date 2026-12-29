using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LingoControl.Core;
using Microsoft.Win32;
using Color = System.Windows.Media.Color;
using Clipboard = System.Windows.Clipboard;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace LingoMcp;

/// <summary>WPF UI settings window for binding, Basic auth, data directory/cache, autostart and updates.</summary>
public partial class SettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly McpApplicationContext _context;
    private readonly DispatcherTimer _refreshTimer;
    private bool _loading;
    private bool _busy;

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
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        ReloadFromSettings();
        RefreshStatus();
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
        if (!_busy)
        {
            EndpointText.Text = "MCP 地址：" + _context.Endpoint;
        }

        UpdateStatusText.Text = "更新状态：" + _context.Updates.Status;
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
            Title = "选择 lingo-mcp 数据目录（settings.json、模型、缓存与日志）",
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
        return true;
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
}

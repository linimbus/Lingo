using System.Drawing;
using System.Windows.Forms;

namespace LingoMcp;

/// <summary>Simple settings UI for binding, Basic auth, data directory/cache, autostart and updates.</summary>
public sealed class SettingsForm : Form
{
    private readonly McpApplicationContext _context;
    private readonly ComboBox _bindCombo = new();
    private readonly NumericUpDown _portBox = new();
    private readonly CheckBox _authCheck = new();
    private readonly TextBox _usernameBox = new();
    private readonly TextBox _tokenBox = new();
    private readonly Button _generateTokenButton = new();
    private readonly Button _copyTokenButton = new();
    private readonly Label _endpointLabel = new();
    private readonly TextBox _dataDirBox = new();
    private readonly Button _browseButton = new();
    private readonly CheckBox _ocrCacheCheck = new();
    private readonly CheckBox _elementCacheCheck = new();
    private readonly CheckBox _autoStartCheck = new();
    private readonly CheckBox _autoUpdateCheck = new();
    private readonly Label _updateStatusLabel = new();
    private readonly Button _checkUpdateButton = new();
    private readonly Label _serviceStatusLabel = new();
    private readonly Label _messageLabel = new();
    private readonly Button _startButton = new();
    private readonly Button _stopButton = new();
    private readonly Button _saveButton = new();
    private readonly Button _exitButton = new();
    private readonly System.Windows.Forms.Timer _refreshTimer = new();
    private int _dpi;
    private bool _loaded;
    private bool _loading;
    private bool _busy;

    public SettingsForm(McpApplicationContext context)
    {
        _context = context;
        _dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        Text = "lingo-mcp 设置";
        Icon = LoadFormIcon();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        ShowInTaskbar = false;
        MaximizeBox = false;
        MinimizeBox = true;
        // Manual DPI scaling keeps every fixed width/padding proportional and avoids
        // WinForms auto-scale units disagreeing with point-sized fonts across monitors.
        AutoScaleMode = AutoScaleMode.None;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(S(760), 0);
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        BackColor = Color.FromArgb(247, 248, 251);
        BuildLayout();

        FormClosing += OnFormClosing;
        _refreshTimer.Interval = 600;
        _refreshTimer.Tick += (_, _) => RefreshStatus();
        _refreshTimer.Start();

        _authCheck.CheckedChanged += (_, _) => UpdateAuthControls();
        _bindCombo.SelectedIndexChanged += (_, _) => UpdateEndpointPreview();
        _portBox.ValueChanged += (_, _) => UpdateEndpointPreview();
        _generateTokenButton.Click += (_, _) =>
        {
            _tokenBox.Text = McpSettingsStore.GenerateToken();
            SetMessage("已生成新的随机 Token，保存设置后生效。");
        };
        _copyTokenButton.Click += (_, _) =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_tokenBox.Text))
                {
                    Clipboard.SetText(_tokenBox.Text.Trim());
                    SetMessage("Token 已复制到剪贴板。");
                }
            }
            catch (Exception ex)
            {
                SetMessage("复制失败：" + ex.Message, error: true);
            }
        };
        _browseButton.Click += (_, _) => BrowseDataDirectory();
        _checkUpdateButton.Click += async (_, _) => await CheckUpdatesAsync();
        _startButton.Click += async (_, _) => await ApplyAsync(startNow: true, successMessage: "服务已启动。");
        _stopButton.Click += async (_, _) =>
        {
            await _context.StopServerAsync();
            SetMessage("服务已停止。");
            RefreshStatus();
        };
        _saveButton.Click += async (_, _) => await ApplyAsync(startNow: false, successMessage: "设置已保存并应用。");
        _exitButton.Click += (_, _) => _context.ExitApplication();
    }

    private Icon LoadFormIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(iconPath))
            {
                return new Icon(iconPath);
            }
        }
        catch
        {
            // fall back below
        }

        try
        {
            Icon? extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (extracted is not null)
            {
                return extracted;
            }
        }
        catch
        {
            // fall back below
        }

        return SystemIcons.Application;
    }

    private int S(int logicalPixels)
    {
        return Math.Max(1, (int)Math.Round(logicalPixels * (_dpi / 96.0)));
    }

    protected override void OnLoad(EventArgs e)
    {
        if (DeviceDpi > 0 && DeviceDpi != _dpi)
        {
            RebuildForDpi(DeviceDpi, null);
        }

        base.OnLoad(e);
        ReloadFromSettings();
        _loaded = true;
        RefreshStatus();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (e.DeviceDpiNew > 0 && e.DeviceDpiNew != _dpi)
        {
            McpSettings? snapshot = _loaded ? ReadSettingsFromControls() : null;
            RebuildForDpi(e.DeviceDpiNew, snapshot);
        }
    }

    private void RebuildForDpi(int newDpi, McpSettings? snapshot)
    {
        _dpi = newDpi;
        SuspendLayout();
        Control? oldRoot = Controls.Count > 0 ? Controls[0] : null;
        Controls.Clear();
        BuildLayout();
        MinimumSize = new Size(S(760), 0);
        if (oldRoot is not null)
        {
            oldRoot.Dispose();
        }

        ResumeLayout(true);
        PerformLayout();
        if (snapshot is not null)
        {
            _loading = true;
            try
            {
                PopulateControls(snapshot);
            }
            finally
            {
                _loading = false;
            }

            UpdateAuthControls();
            UpdateEndpointPreview();
        }

        RefreshStatus();
    }

    public void CloseForExit()
    {
        _refreshTimer.Stop();
        _refreshTimer.Dispose();
        Close();
    }

    public void ReloadFromSettings()
    {
        _loading = true;
        try
        {
            PopulateControls(_context.Settings);
        }
        finally
        {
            _loading = false;
        }

        UpdateAuthControls();
        UpdateEndpointPreview();
    }

    private void PopulateControls(McpSettings settings)
    {
        _bindCombo.Items.Clear();
        List<BindAddressOption> options = _context.BindOptions.ToList();
        if (!options.Any(o => string.Equals(o.Address, settings.BindAddress, StringComparison.OrdinalIgnoreCase)))
        {
            options.Insert(0, new BindAddressOption(settings.BindAddress, "当前设置"));
        }

        foreach (BindAddressOption option in options)
        {
            _bindCombo.Items.Add(option);
        }

        int selectedIndex = -1;
        for (int i = 0; i < _bindCombo.Items.Count; i++)
        {
            if (_bindCombo.Items[i] is BindAddressOption option &&
                string.Equals(option.Address, settings.BindAddress, StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = i;
                break;
            }
        }

        _bindCombo.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;
        _portBox.Value = Math.Clamp(settings.Port, (int)_portBox.Minimum, (int)_portBox.Maximum);
        _authCheck.Checked = settings.AuthEnabled;
        _usernameBox.Text = settings.AuthUsername;
        _tokenBox.Text = settings.AuthToken;
        _dataDirBox.Text = settings.DataDirectory;
        _ocrCacheCheck.Checked = settings.OcrCacheEnabled;
        _elementCacheCheck.Checked = settings.ElementCacheEnabled;
        _autoStartCheck.Checked = settings.AutoStart;
        _autoUpdateCheck.Checked = settings.AutoUpdate;
    }

    public void RefreshStatus()
    {
        if (IsDisposed)
        {
            return;
        }

        bool running = _context.IsRunning;
        _serviceStatusLabel.Text = "服务状态：" + _context.ServiceStatusText;
        _serviceStatusLabel.ForeColor = running
            ? Color.FromArgb(22, 128, 61)
            : string.IsNullOrWhiteSpace(_context.ServiceStatusText) || _context.ServiceStatusText == "已停止"
                ? Color.FromArgb(95, 105, 125)
                : Color.FromArgb(185, 28, 28);
        _startButton.Enabled = !running && !_busy;
        _stopButton.Enabled = running && !_busy;
        _saveButton.Enabled = !_busy;
        _checkUpdateButton.Enabled = !_busy;
        if (!_busy)
        {
            string endpoint = _context.Endpoint;
            _endpointLabel.Text = "MCP 地址：" + endpoint;
        }

        string updateStatus = _context.Updates.Status;
        _updateStatusLabel.Text = "更新状态：" + updateStatus;
    }

    private void SetMessage(string message, bool error = false)
    {
        _messageLabel.Text = message;
        _messageLabel.ForeColor = error ? Color.FromArgb(185, 28, 28) : Color.FromArgb(71, 85, 105);
    }

    private void UpdateAuthControls()
    {
        bool enabled = _authCheck.Checked;
        _usernameBox.Enabled = enabled;
        _tokenBox.Enabled = enabled;
        _generateTokenButton.Enabled = enabled;
        _copyTokenButton.Enabled = enabled;
    }

    private void UpdateEndpointPreview()
    {
        if (_loading)
        {
            return;
        }

        string address = (_bindCombo.SelectedItem as BindAddressOption)?.Address ?? _bindCombo.Text.Trim();
        if (string.IsNullOrWhiteSpace(address))
        {
            address = "127.0.0.1";
        }

        _endpointLabel.Text = "MCP 地址：" + McpNetwork.BuildEndpoint(address, (int)_portBox.Value);
    }

    private void BrowseDataDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择 lingo-mcp 数据目录（settings.json、模型、缓存与日志）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        string current = _dataDirBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
        {
            dialog.SelectedPath = current;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string defaultDir = Path.Combine(appData, "LingoControl");
            Directory.CreateDirectory(defaultDir);
            dialog.SelectedPath = defaultDir;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _dataDirBox.Text = dialog.SelectedPath;
        }
    }

    private McpSettings ReadSettingsFromControls()
    {
        McpSettings settings = _context.Settings.Clone();
        settings.BindAddress = (_bindCombo.SelectedItem as BindAddressOption)?.Address ?? _bindCombo.Text.Trim();
        if (string.IsNullOrWhiteSpace(settings.BindAddress))
        {
            settings.BindAddress = "127.0.0.1";
        }

        settings.Port = (int)_portBox.Value;
        settings.AuthEnabled = _authCheck.Checked;
        settings.AuthUsername = string.IsNullOrWhiteSpace(_usernameBox.Text) ? "lingo" : _usernameBox.Text.Trim();
        settings.AuthToken = _tokenBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(settings.AuthToken))
        {
            settings.AuthToken = McpSettingsStore.GenerateToken();
            _tokenBox.Text = settings.AuthToken;
        }

        settings.DataDirectory = _dataDirBox.Text.Trim();
        settings.OcrCacheEnabled = _ocrCacheCheck.Checked;
        settings.ElementCacheEnabled = _elementCacheCheck.Checked;
        settings.AutoStart = _autoStartCheck.Checked;
        settings.AutoUpdate = _autoUpdateCheck.Checked;
        return settings;
    }

    private async Task ApplyAsync(bool startNow, string successMessage)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        RefreshStatus();
        try
        {
            McpSettings settings = ReadSettingsFromControls();
            string? error = await _context.ApplySettingsAsync(settings, startNow);
            if (!string.IsNullOrWhiteSpace(error))
            {
                SetMessage(error, error: true);
                MessageBox.Show(this, error, "lingo-mcp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                SetMessage(successMessage);
            }
        }
        catch (Exception ex)
        {
            SetMessage("操作失败：" + ex.Message, error: true);
            MessageBox.Show(this, "操作失败：" + ex.Message, "lingo-mcp", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private async Task CheckUpdatesAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        RefreshStatus();
        SetMessage("正在检查更新…");
        try
        {
            McpSettings settings = ReadSettingsFromControls();
            UpdateCheckResult check = await _context.Updates.CheckAsync(settings);
            if (!check.HasUpdates)
            {
                SetMessage(check.Describe());
                MessageBox.Show(this, check.Describe(), "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            DialogResult confirm = MessageBox.Show(
                this,
                check.Describe() + Environment.NewLine + Environment.NewLine + "是否立即下载并应用更新？",
                "发现更新",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes)
            {
                SetMessage("已发现更新，已取消本次应用。");
                return;
            }

            UpdateApplyResult result = await _context.Updates.ApplyAsync(
                check, settings, _context.RequestExitForUpdate);
            SetMessage(result.Message);
            if (!result.RestartRequired)
            {
                MessageBox.Show(this, result.Message, "更新完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            SetMessage("检查更新失败：" + ex.Message, error: true);
            MessageBox.Show(this, "检查更新失败：" + ex.Message, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_context.IsExiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            _context.NotifyMinimizedToTray();
        }
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(S(16), S(12), S(16), S(12)),
            BackColor = BackColor,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 5; i++)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        Controls.Add(root);

        // Header: auto-sized icon + title/subtitle stack (no fixed pixel positions).
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, S(4)),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var iconBox = new PictureBox
        {
            Size = new Size(S(42), S(42)),
            SizeMode = PictureBoxSizeMode.Zoom,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, S(10), 0),
            Image = LoadHeaderImage(),
        };
        var headerText = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0),
        };
        var titleLabel = new Label
        {
            Text = "lingo-mcp",
            Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold, GraphicsUnit.Point),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true,
            Margin = new Padding(0),
        };
        var subtitleLabel = new Label
        {
            Text = "Windows 本地视觉 GUI 自动化 MCP 服务",
            ForeColor = Color.FromArgb(100, 116, 139),
            AutoSize = true,
            Margin = new Padding(0, S(2), 0, 0),
        };
        headerText.Controls.Add(titleLabel);
        headerText.Controls.Add(subtitleLabel);
        header.Controls.Add(iconBox, 0, 0);
        header.Controls.Add(headerText, 1, 0);
        root.Controls.Add(header, 0, 0);

        // Server group
        GroupBox serverGroup = CreateGroup("MCP 服务与 Basic 认证");
        var serverGrid = CreateGrid(4);

        var bindPanel = CreateFlowRow();
        bindPanel.Controls.Add(CreateFieldLabel("绑定地址", 82));
        _bindCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        _bindCombo.Width = S(330);
        _bindCombo.Margin = new Padding(0, S(4), S(18), 0);
        bindPanel.Controls.Add(_bindCombo);
        bindPanel.Controls.Add(CreateFieldLabel("端口", 42));
        _portBox.Minimum = 1;
        _portBox.Maximum = 65535;
        _portBox.Value = 8765;
        _portBox.Width = S(96);
        _portBox.Margin = new Padding(0, S(4), 0, 0);
        bindPanel.Controls.Add(_portBox);
        serverGrid.Controls.Add(bindPanel, 0, 0);

        _authCheck.Text = "启用 Basic 认证（用户名 + Token；也支持 Authorization: Bearer <token>）";
        _authCheck.AutoSize = true;
        _authCheck.Margin = new Padding(0, S(4), 0, 0);
        serverGrid.Controls.Add(_authCheck, 0, 1);

        var authRow = CreateFlowRow();
        authRow.Controls.Add(CreateFieldLabel("用户名", 64));
        _usernameBox.Width = S(130);
        _usernameBox.Margin = new Padding(0, S(4), 0, 0);
        authRow.Controls.Add(_usernameBox);
        authRow.Controls.Add(CreateFieldLabel("Token", 62));
        _tokenBox.Width = S(240);
        _tokenBox.Font = new Font("Consolas", 9F, FontStyle.Regular, GraphicsUnit.Point);
        _tokenBox.Margin = new Padding(0, S(4), S(8), 0);
        authRow.Controls.Add(_tokenBox);
        ConfigureSmallButton(_generateTokenButton, "随机生成", 96);
        authRow.Controls.Add(_generateTokenButton);
        ConfigureSmallButton(_copyTokenButton, "复制", 62);
        authRow.Controls.Add(_copyTokenButton);
        serverGrid.Controls.Add(authRow, 0, 2);

        _endpointLabel.AutoSize = true;
        _endpointLabel.ForeColor = Color.FromArgb(79, 70, 229);
        _endpointLabel.Margin = new Padding(0, S(8), 0, 0);
        serverGrid.Controls.Add(_endpointLabel, 0, 3);
        serverGroup.Controls.Add(serverGrid);
        root.Controls.Add(serverGroup, 0, 1);

        // Data group
        GroupBox dataGroup = CreateGroup("数据目录与缓存");
        var dataGrid = CreateGrid(2);
        var dataDirRow = CreateFlowRow();
        dataDirRow.Controls.Add(CreateFieldLabel("数据目录", 72));
        _dataDirBox.Width = S(480);
        _dataDirBox.Margin = new Padding(0, S(4), S(8), 0);
        dataDirRow.Controls.Add(_dataDirBox);
        ConfigureSmallButton(_browseButton, "浏览…", 76);
        dataDirRow.Controls.Add(_browseButton);
        dataGrid.Controls.Add(dataDirRow, 0, 0);

        var cacheRow = CreateFlowRow();
        cacheRow.Controls.Add(CreateFieldLabel("缓存", 72));
        _ocrCacheCheck.Text = "启用 OCR 缓存";
        _ocrCacheCheck.AutoSize = true;
        _ocrCacheCheck.Checked = true;
        _ocrCacheCheck.Margin = new Padding(0, S(5), S(24), 0);
        _elementCacheCheck.Text = "启用元素识别缓存";
        _elementCacheCheck.AutoSize = true;
        _elementCacheCheck.Checked = true;
        _elementCacheCheck.Margin = new Padding(0, S(5), 0, 0);
        cacheRow.Controls.Add(_ocrCacheCheck);
        cacheRow.Controls.Add(_elementCacheCheck);
        dataGrid.Controls.Add(cacheRow, 0, 1);
        dataGroup.Controls.Add(dataGrid);
        root.Controls.Add(dataGroup, 0, 2);

        // Startup & update group
        GroupBox updateGroup = CreateGroup("启动与更新");
        var updateGrid = CreateGrid(3);
        _autoStartCheck.Text = "开机自启（当前用户登录后自动在托盘运行）";
        _autoStartCheck.AutoSize = true;
        _autoStartCheck.Margin = new Padding(0, S(4), 0, 0);
        updateGrid.Controls.Add(_autoStartCheck, 0, 0);

        var updateRow = CreateFlowRow();
        _autoUpdateCheck.Text = "自动检查并安装更新（GitHub Release，模型按 SHA256 比对）";
        _autoUpdateCheck.AutoSize = true;
        _autoUpdateCheck.Checked = true;
        _autoUpdateCheck.Margin = new Padding(0, S(7), S(22), 0);
        updateRow.Controls.Add(_autoUpdateCheck);
        ConfigureSmallButton(_checkUpdateButton, "检查更新", 96);
        updateRow.Controls.Add(_checkUpdateButton);
        updateGrid.Controls.Add(updateRow, 0, 1);

        ConfigureStatusLabel(_updateStatusLabel);
        _updateStatusLabel.Text = "更新状态：尚未检查更新";
        updateGrid.Controls.Add(_updateStatusLabel, 0, 2);
        updateGroup.Controls.Add(updateGrid);
        root.Controls.Add(updateGroup, 0, 3);

        // Footer / actions
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            Margin = new Padding(0, S(10), 0, 0),
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        ConfigureStatusLabel(_serviceStatusLabel);
        _serviceStatusLabel.Text = "服务状态：已停止";
        footer.Controls.Add(_serviceStatusLabel, 0, 0);

        var buttons = CreateFlowRow();
        buttons.FlowDirection = FlowDirection.LeftToRight;
        ConfigureActionButton(_startButton, "启动服务", 96, Color.FromArgb(79, 70, 229), Color.White);
        ConfigureActionButton(_stopButton, "停止服务", 96, Color.FromArgb(226, 232, 240), Color.FromArgb(15, 23, 42));
        ConfigureActionButton(_saveButton, "保存设置", 96, Color.FromArgb(226, 232, 240), Color.FromArgb(15, 23, 42));
        ConfigureActionButton(_exitButton, "退出", 80, Color.FromArgb(254, 226, 226), Color.FromArgb(153, 27, 27));
        buttons.Controls.Add(_startButton);
        buttons.Controls.Add(_stopButton);
        buttons.Controls.Add(_saveButton);
        buttons.Controls.Add(_exitButton);
        footer.Controls.Add(buttons, 0, 1);

        ConfigureStatusLabel(_messageLabel);
        _messageLabel.ForeColor = Color.FromArgb(71, 85, 105);
        _messageLabel.Text = "关闭窗口会最小化到托盘，服务继续在后台运行。";
        footer.Controls.Add(_messageLabel, 0, 2);

        root.Controls.Add(footer, 0, 4);
    }

    private Image? LoadHeaderImage()
    {
        try
        {
            string png = Path.Combine(AppContext.BaseDirectory, "app.png");
            if (File.Exists(png))
            {
                using var image = Image.FromFile(png);
                return new Bitmap(image);
            }
        }
        catch
        {
            // fall back below
        }

        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath)?.ToBitmap();
        }
        catch
        {
            return null;
        }
    }

    private GroupBox CreateGroup(string title)
    {
        return new GroupBox
        {
            Text = title,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ForeColor = Color.FromArgb(30, 41, 59),
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold, GraphicsUnit.Point),
            Padding = new Padding(S(10), S(6), S(10), S(6)),
            Margin = new Padding(0, 0, 0, S(8)),
        };
    }

    private TableLayoutPanel CreateGrid(int rows)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = rows,
            BackColor = Color.Transparent,
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
            Margin = new Padding(0),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < rows; i++)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        return grid;
    }

    private static FlowLayoutPanel CreateFlowRow()
    {
        return new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0),
        };
    }

    private Label CreateFieldLabel(string text, int minWidth)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(S(minWidth), 0),
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(0, S(4), S(4), 0),
        };
    }

    private void ConfigureStatusLabel(Label label)
    {
        label.AutoSize = false;
        label.AutoEllipsis = true;
        label.Height = S(24);
        label.Dock = DockStyle.Fill;
        label.TextAlign = ContentAlignment.MiddleLeft;
        label.ForeColor = Color.FromArgb(100, 116, 139);
        label.Margin = new Padding(0, S(4), 0, S(2));
    }

    private void ConfigureSmallButton(Button button, string text, int minWidth)
    {
        button.Text = text;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(S(minWidth), 0);
        button.Padding = new Padding(S(8), S(2), S(8), S(2));
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        button.BackColor = Color.White;
        button.ForeColor = Color.FromArgb(30, 41, 59);
        button.Margin = new Padding(0, S(3), S(6), 0);
    }

    private void ConfigureActionButton(Button button, string text, int minWidth, Color backColor, Color foreColor)
    {
        button.Text = text;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(S(minWidth), 0);
        button.Padding = new Padding(S(8), S(4), S(8), S(4));
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.BackColor = backColor;
        button.ForeColor = foreColor;
        button.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold, GraphicsUnit.Point);
        button.Margin = new Padding(0, S(2), S(8), S(2));
        button.Cursor = Cursors.Hand;
    }
}

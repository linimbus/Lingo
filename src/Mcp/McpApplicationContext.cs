using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Threading;
using LingoMcp.Ui;

namespace LingoMcp;

/// <summary>Tray context that owns the long-running MCP server and WPF settings window.</summary>
public sealed class McpApplicationContext
{
    private readonly McpSettingsStore _store;
    private readonly McpChainBridge _bridge;
    private readonly McpServerHost _server;
    private readonly McpUpdateService _updates;
    private readonly ScheduledTaskService _tasks;
    private readonly TrayIcon _tray;
    private TrayMenuWindow? _trayMenu;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dispatcher _uiDispatcher;
    private readonly Icon _appIcon;
    private readonly Icon _updateIcon;
    private McpSettings _settings;
    private SettingsWindow? _form;
    private bool _exiting;
    private bool _trayBalloonShown;
    private string? _lastServerError;

    public McpApplicationContext(McpSettingsStore store, McpSettings settings, bool startHidden)
    {
        _store = store;
        _settings = settings.Clone();
        _uiDispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _bridge = new McpChainBridge(_store, _settings);
        _server = new McpServerHost(_store, _bridge);
        _updates = new McpUpdateService(_bridge);
        AppDbLog.Configure(() => McpSettingsStore.EffectiveDataDirectory(_settings));
        _tasks = new ScheduledTaskService(_bridge, () => _settings);
        _tasks.Start();
        BindOptions = McpNetwork.GetBindOptions();

        _appIcon = LoadIconFile("app.ico", fallback: null);
        _updateIcon = LoadIconFile("app-update.ico", _appIcon);
        _updates.UpdateAvailableChanged += OnUpdateAvailableChanged;

        _tray = new TrayIcon
        {
            Icon = _appIcon,
            Text = "lingo-mcp",
        };
        _tray.DoubleClicked += ShowSettings;
        _tray.ContextMenuRequested += ShowTrayMenu;
        _tray.Visible = true;
        UpdateTrayText();

        if (!startHidden)
        {
            ShowSettings();
        }

        if (_settings.StartServerOnLaunch)
        {
            _ = StartServerSafeAsync();
        }

        if (_settings.AutoUpdate)
        {
            _ = _updates.RunBackgroundLoopAsync(() => _settings, RequestExitForUpdate, _lifetimeCts.Token);
        }
    }

    public McpSettings Settings => _settings;

    public McpSettingsStore Store => _store;

    public McpServerHost Server => _server;

    public McpUpdateService Updates => _updates;

    public OperationRecorder Recorder => _server.Recorder;

    public ScheduledTaskService Tasks => _tasks;

    public IReadOnlyList<BindAddressOption> BindOptions { get; }

    public bool IsRunning => _server.IsRunning;

    public bool IsExiting => _exiting;

    public string Endpoint => _server.Endpoint ?? McpNetwork.BuildEndpoint(_settings.BindAddress, _settings.Port);

    public string ServiceStatusText
    {
        get
        {
            if (_server.IsRunning)
            {
                return "运行中 · " + Endpoint;
            }

            return string.IsNullOrWhiteSpace(_lastServerError)
                ? "已停止"
                : "已停止（" + _lastServerError + "）";
        }
    }

    public void ShowSettings()
    {
        if (_exiting)
        {
            return;
        }

        if (_form is null)
        {
            _form = new SettingsWindow(this);
        }

        if (!_form.IsVisible)
        {
            _form.ReloadFromSettings();
            _form.Show();
        }

        if (_form.WindowState == System.Windows.WindowState.Minimized)
        {
            _form.WindowState = System.Windows.WindowState.Normal;
        }

        _form.Activate();
        _form.Topmost = true;
        _form.Topmost = false;
        _form.Focus();
    }

    public void NotifyMinimizedToTray()
    {
        if (_trayBalloonShown)
        {
            return;
        }

        _trayBalloonShown = true;
        try
        {
            _tray.ShowBalloon("lingo-mcp", "服务继续在后台运行，可从托盘图标重新打开设置。");
        }
        catch
        {
            // tray balloons are optional
        }
    }

    private void ShowTrayMenu()
    {
        if (_exiting)
        {
            return;
        }

        try
        {
            _trayMenu?.Close();
            var menu = new TrayMenuWindow();
            _trayMenu = menu;
            menu.SetServerRunning(_server.IsRunning);
            menu.OpenSettingsRequested += ShowSettings;
            menu.ToggleServerRequested += () => _ = ToggleServerAsync();
            menu.ExitRequested += ExitApplication;
            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(_trayMenu, menu))
                {
                    _trayMenu = null;
                }
            };
            menu.ShowAtCursor();
        }
        catch (Exception ex)
        {
            McpLog.Warn("打开托盘菜单失败：" + ex.Message);
        }
    }

    private static Icon LoadIconFile(string fileName, Icon? fallback)
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(iconPath))
            {
                return new Icon(iconPath);
            }
        }
        catch
        {
            // fall back to the embedded icon below
        }

        try
        {
            using Stream? resource = typeof(McpApplicationContext).Assembly
                .GetManifestResourceStream("LingoMcp." + fileName);
            if (resource is not null)
            {
                var buffer = new MemoryStream();
                resource.CopyTo(buffer);
                buffer.Position = 0;
                return new Icon(buffer);
            }
        }
        catch
        {
            // embedded icon unavailable; continue with fallbacks
        }

        if (fallback is not null)
        {
            return new Icon(fallback, fallback.Size);
        }

        try
        {
            string? executable = Environment.ProcessPath;
            Icon? extracted = string.IsNullOrEmpty(executable) ? null : Icon.ExtractAssociatedIcon(executable);
            if (extracted is not null)
            {
                return extracted;
            }
        }
        catch
        {
            // fall back below
        }

        return new Icon(SystemIcons.Application, SystemIcons.Application.Size);
    }

    private void OnUpdateAvailableChanged(bool available)
    {
        try
        {
            if (_uiDispatcher.HasShutdownStarted)
            {
                return;
            }

            if (_uiDispatcher.CheckAccess())
            {
                ApplyTrayUpdateIndicator(available);
            }
            else
            {
                _uiDispatcher.BeginInvoke(new Action(() => ApplyTrayUpdateIndicator(available)));
            }
        }
        catch
        {
            // ignore marshaling failures during shutdown
        }
    }

    private void ApplyTrayUpdateIndicator(bool available)
    {
        if (_exiting)
        {
            return;
        }

        try
        {
            _tray.Icon = available ? _updateIcon : _appIcon;
        }
        catch
        {
            // ignore shell notification failures
        }

        UpdateTrayText();
    }

    private void UpdateTrayText()
    {
        string text = _server.IsRunning ? "lingo-mcp · 运行中" : "lingo-mcp · 已停止";
        if (_updates.UpdateAvailable)
        {
            text += " · 有更新";
        }

        if (text.Length > 63)
        {
            text = text[..63];
        }

        try
        {
            _tray.Text = text;
        }
        catch
        {
            // ignore shell notification failures
        }
    }

    private async Task ToggleServerAsync()
    {
        if (_server.IsRunning)
        {
            await StopServerAsync();
        }
        else
        {
            await StartServerSafeAsync();
        }
    }

    public async Task<string?> StartServerSafeAsync()
    {
        try
        {
            _lastServerError = null;
            await _server.StartAsync(_settings);
            UpdateTrayText();
            _form?.RefreshStatus();
            AppDbLog.Info("system", "MCP 服务已启动：" + Endpoint);
            return null;
        }
        catch (Exception ex)
        {
            _lastServerError = ex.Message;
            McpLog.Error("启动服务失败：" + ex);
            UpdateTrayText();
            _form?.RefreshStatus();
            return ex.Message;
        }
    }

    public async Task StopServerAsync()
    {
        await _server.StopAsync();
        UpdateTrayText();
        _form?.RefreshStatus();
        AppDbLog.Info("system", "MCP 服务已停止。");
    }

    /// <summary>Saves settings, applies cache/data-directory changes and optionally starts/restarts the server.</summary>
    public async Task<string?> ApplySettingsAsync(McpSettings newSettings, bool startNow)
    {
        bool wasRunning = _server.IsRunning;
        if (wasRunning)
        {
            await _server.StopAsync();
        }

        try
        {
            _store.Save(newSettings);
        }
        catch (Exception ex)
        {
            if (wasRunning)
            {
                await StartServerSafeAsync();
            }

            return "保存设置失败：" + ex.Message;
        }

        McpSettings clone = newSettings.Clone();
        try
        {
            McpAutoStart.SetEnabled(clone.AutoStart);
        }
        catch (Exception ex)
        {
            McpLog.Warn("设置开机自启失败：" + ex.Message);
        }

        _settings = clone;
        try
        {
            McpSettingsStore.ApplySettings(_settings);
        }
        catch (Exception ex)
        {
            _lastServerError = "应用数据目录失败：" + ex.Message;
            _bridge.UpdateSettings(_settings);
            UpdateTrayText();
            _form?.RefreshStatus();
            return _lastServerError;
        }

        _bridge.UpdateSettings(_settings);
        _lastServerError = null;
        UpdateTrayText();
        _form?.RefreshStatus();

        if (wasRunning || startNow)
        {
            string? error = await StartServerSafeAsync();
            if (error is not null)
            {
                return "启动服务失败：" + error;
            }
        }
        else if (!_settings.StartServerOnLaunch && _server.IsRunning)
        {
            await StopServerAsync();
        }

        _form?.RefreshStatus();
        return null;
    }

    public void RequestExitForUpdate()
    {
        try
        {
            if (_uiDispatcher.HasShutdownStarted)
            {
                return;
            }

            if (_uiDispatcher.CheckAccess())
            {
                ExitApplication();
            }
            else
            {
                _uiDispatcher.BeginInvoke(new Action(ExitApplication));
            }
        }
        catch
        {
            // ignore marshaling failures during shutdown
        }
    }

    public void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            _lifetimeCts.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            _tasks.Dispose();
        }
        catch
        {
            // ignore scheduler teardown failures
        }

        try
        {
            _trayMenu?.Close();
            _trayMenu = null;
        }
        catch
        {
            // ignore
        }

        try
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        catch
        {
            // ignore tray disposal failures
        }

        try
        {
            Task.Run(() => _server.StopAsync()).GetAwaiter().GetResult();
        }
        catch
        {
            // ignore stop failures during exit
        }

        try
        {
            _bridge.Dispose();
        }
        catch
        {
            // ignore bridge disposal failures during exit
        }

        try
        {
            if (_form is not null)
            {
                _form.CloseForExit();
                _form = null;
            }
        }
        catch
        {
            // ignore window disposal failures
        }

        try
        {
            _appIcon.Dispose();
            _updateIcon.Dispose();
        }
        catch
        {
            // ignore icon disposal failures
        }

        try
        {
            System.Windows.Application.Current?.Shutdown();
        }
        catch
        {
            // ignore shutdown failures
        }
    }
}

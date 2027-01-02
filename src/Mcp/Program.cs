using System.IO;
using LingoControl.App;

namespace LingoMcp;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode =
            System.Windows.Interop.RenderMode.SoftwareOnly;
        string? configPath = GetOption(args, "--config");
        string? dataDirOverride = GetOption(args, "--data-dir");
        bool headless = HasFlag(args, "--headless");
        bool tray = HasFlag(args, "--tray") || HasFlag(args, "--minimized");

        McpSettingsStore store;
        McpSettings settings;
        try
        {
            store = new McpSettingsStore(configPath);
            settings = store.Load();
            if (!string.IsNullOrWhiteSpace(dataDirOverride))
            {
                settings.DataDirectory = Path.GetFullPath(dataDirOverride.Trim().Trim('"'));
                store.Save(settings);
            }
        }
        catch (Exception ex)
        {
            if (headless)
            {
                return 1;
            }

            System.Windows.MessageBox.Show(
                "无法读取或保存 lingo-mcp 设置：" + ex.Message,
                "lingo-mcp",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            return 1;
        }

        if (headless)
        {
            try
            {
                RunHeadlessAsync(store, settings).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception ex)
            {
                McpLog.Error("headless 启动失败：" + ex);
                return 1;
            }
        }

        var app = new System.Windows.Application
        {
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown,
        };
        McpApplicationContext? context = null;
        app.Startup += (_, _) =>
        {
            context = new McpApplicationContext(store, settings, startHidden: tray);
            app.Properties["McpApplicationContext"] = context;
        };
        app.Run();
        return 0;
    }

    private static async Task RunHeadlessAsync(McpSettingsStore store, McpSettings settings)
    {
        McpSettingsStore.ApplySettings(settings);
        var bridge = new McpChainBridge(store, settings);
        AppDbLog.Configure(() => McpSettingsStore.EffectiveDataDirectory(settings));
        var tasks = new ScheduledTaskService(bridge, () => settings);
        tasks.Start();
        await using var host = new McpServerHost(store, bridge);
        await host.StartAsync(settings).ConfigureAwait(false);
        McpLog.Info($"lingo-mcp {McpVersion.Current} headless 已启动：{host.Endpoint}");
        AppDbLog.Info("system", "lingo-mcp " + McpVersion.Current + " headless 服务已启动：" + host.Endpoint);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            try
            {
                cts.Cancel();
            }
            catch
            {
                // ignore
            }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // ignore
            }
        };

        Task? updateTask = null;
        if (settings.AutoUpdate)
        {
            var updates = new McpUpdateService(bridge);
            updateTask = updates.RunBackgroundLoopAsync(() => settings, () => Environment.Exit(0), cts.Token);
        }

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }

        await host.StopAsync().ConfigureAwait(false);
        try
        {
            tasks.Dispose();
        }
        catch
        {
            // ignore scheduler teardown failures
        }
        if (updateTask is not null)
        {
            try
            {
                await Task.WhenAny(updateTask, Task.Delay(1000)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static bool HasFlag(string[] args, string name)
    {
        return args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Length ? args[i + 1] : null;
            }

            if (arg.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return arg[(name.Length + 1)..];
            }
        }

        return null;
    }
}

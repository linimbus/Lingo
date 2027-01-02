using LingoControl.App;
using LingoControl.Core;

namespace LingoMcp;

/// <summary>Serializes MCP action-chain calls and keeps reusable vision services alive across chains.</summary>
public sealed class McpChainBridge : IDisposable
{
    private readonly McpSettingsStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ElementDetectionService _elementService = new();
    private McpSettings _settings;

    public McpChainBridge(McpSettingsStore store, McpSettings settings)
    {
        _store = store;
        _settings = settings.Clone();
    }

    public void UpdateSettings(McpSettings settings)
    {
        _gate.Wait();
        try
        {
            _settings = settings.Clone();
            McpSettingsStore.ApplySettings(_settings);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Background preload for the MCP service: pre-creates the fixed-shape DirectML OCR
    /// sessions so the first user request does not pay the model compile cold start.
    /// </summary>
    public async Task WarmupAsync(CancellationToken cancellationToken = default)
    {
        McpSettings snapshot;
        AppSettings effective;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = _settings.Clone();
            McpSettingsStore.ConfigureDataDirectory(snapshot);
            effective = McpSettingsStore.BuildEffectiveSettings(snapshot);
        }
        finally
        {
            _gate.Release();
        }

        await OcrService.WarmupAsync(effective, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChainJsonResult> RunAsync(string jsonText, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = DateTime.Now;
        try
        {
            McpSettingsStore.ConfigureDataDirectory(_settings);
            ChainJsonResult result;
            try
            {
                result = await ActionChainRuntime.RunChainJsonAsync(
                    jsonText, cancellationToken, _elementService).ConfigureAwait(false);
            }
            finally
            {
                McpSettingsStore.ConfigureDataDirectory(_settings);
            }

            LogChainResult(started, result.Ok, null);
            return result;
        }
        catch (OperationCanceledException)
        {
            LogChainResult(started, ok: false, "已取消");
            throw;
        }
        catch (Exception ex)
        {
            LogChainResult(started, ok: false, ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void LogChainResult(DateTime started, bool ok, string? error)
    {
        try
        {
            double seconds = (DateTime.Now - started).TotalSeconds;
            string duration = seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            if (ok)
            {
                AppDbLog.Info("chain", "动作链执行成功，耗时 " + duration + " 秒。");
            }
            else
            {
                AppDbLog.Error("chain", "动作链执行失败（耗时 " + duration + " 秒）：" + (error ?? "未知错误"));
            }
        }
        catch
        {
            // logging must never break execution
        }
    }

    public void Dispose()
    {
        _elementService.Dispose();
        _gate.Dispose();
    }

    /// <summary>Acquires exclusive access so updates never overwrite files during a chain.</summary>
    public async Task<IDisposable> AcquireExclusiveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(_gate);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _gate;

        public Releaser(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }
}

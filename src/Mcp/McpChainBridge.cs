using LingoCli;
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
            McpSettingsStore.ApplyCliSettings(_settings);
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
        AppSettings cli;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = _settings.Clone();
            McpSettingsStore.ConfigureDataDirectory(snapshot);
            cli = McpSettingsStore.BuildEffectiveCliSettings(snapshot);
        }
        finally
        {
            _gate.Release();
        }

        await OcrService.WarmupAsync(cli, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChainJsonResult> RunAsync(string jsonText, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            McpSettingsStore.ConfigureDataDirectory(_settings);
            try
            {
                return await LingoCli.Program.RunChainJsonAsync(
                    jsonText, cancellationToken, _elementService).ConfigureAwait(false);
            }
            finally
            {
                McpSettingsStore.ConfigureDataDirectory(_settings);
            }
        }
        finally
        {
            _gate.Release();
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

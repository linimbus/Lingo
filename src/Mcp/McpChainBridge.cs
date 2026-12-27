using LingoCli;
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

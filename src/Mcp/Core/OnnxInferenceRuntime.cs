using System.Runtime.InteropServices;
using LingoControl.App;
using Microsoft.ML.OnnxRuntime;

namespace LingoControl.Core;

/// <summary>An actionable ONNX model/runtime error (missing model, invalid input, inference failure).</summary>
public sealed class OnnxInferenceException : Exception
{
    public OnnxInferenceException(string message) : base(message)
    {
    }
}

/// <summary>
/// Shared ONNX Runtime backend cache used by both PP-OCR and icon/UI element detection.
/// Sessions are keyed by model file + requested backend, prefer DirectML (GPU) by default and
/// fall back to CPU automatically. Idle sessions are released after the configured timeout
/// (default 60 minutes after the last inference call; 0 disables idle eviction).
/// </summary>
public static class OnnxInferenceRuntime
{
    public const int DefaultIdleMinutes = 60;
    public const int MinIdleMinutes = 0;
    public const int MaxIdleMinutes = 7 * 24 * 60;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Threading.Timer EvictionTimer;
    private static int _idleMinutes = DefaultIdleMinutes;
    private static bool _timerStarted;

    static OnnxInferenceRuntime()
    {
        EvictionTimer = new System.Threading.Timer(_ => EvictIdleSessions(), null, Timeout.Infinite, Timeout.Infinite);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                ClearCache();
            }
            catch
            {
                // best effort process shutdown cleanup
            }
        };
    }

    public static int IdleMinutes
    {
        get
        {
            lock (Sync)
            {
                return _idleMinutes;
            }
        }
    }

    public static int CachedSessionCount
    {
        get
        {
            lock (Sync)
            {
                return Cache.Count;
            }
        }
    }

    public static int NormalizeIdleMinutes(int value)
    {
        return Math.Clamp(value, MinIdleMinutes, MaxIdleMinutes);
    }

    /// <summary>Applies the idle timeout from shared settings and arms the background reaper.</summary>
    public static void Configure(AppSettings? settings)
    {
        ConfigureIdleMinutes(settings?.InferenceCacheIdleMinutes ?? DefaultIdleMinutes);
    }

    /// <summary>Sets the idle timeout in minutes (0 means never evict cached model sessions).</summary>
    public static void ConfigureIdleMinutes(int minutes)
    {
        int normalized = NormalizeIdleMinutes(minutes);
        bool changed;
        lock (Sync)
        {
            changed = _idleMinutes != normalized;
            _idleMinutes = normalized;
            EnsureTimerLocked();
        }

        if (changed)
        {
            EvictIdleSessions();
        }
    }

    public static string NormalizeBackend(string? backend)
    {
        string value = (backend ?? "auto").Trim().ToLowerInvariant();
        return value is "cpu" or "directml" ? value : "auto";
    }

    public static string ResolveRequestedBackend(AppSettings? settings, string? explicitBackend = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitBackend))
        {
            return NormalizeBackend(explicitBackend);
        }

        if (settings is null)
        {
            return "directml";
        }

        if (!settings.UseDirectML)
        {
            return "cpu";
        }

        string configured = NormalizeBackend(settings.ElementDetectionBackend);
        if (string.Equals(configured, "cpu", StringComparison.Ordinal))
        {
            return "cpu";
        }

        // UseDirectML is enabled by default: prefer DirectML for auto and directml.
        return "directml";
    }

    /// <summary>True when the loaded onnxruntime native library exports the DirectML provider entry point.</summary>
    public static bool IsDirectMlAvailable()
    {
        try
        {
            IntPtr handle;
            if (!NativeLibrary.TryLoad(
                    "onnxruntime.dll", typeof(OnnxInferenceRuntime).Assembly,
                    DllImportSearchPath.AssemblyDirectory, out handle))
            {
                if (!NativeLibrary.TryLoad("onnxruntime", out handle))
                {
                    return false;
                }
            }

            try
            {
                return NativeLibrary.TryGetExport(handle, "OrtSessionOptionsAppendExecutionProvider_DML", out _);
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Acquires a shared ONNX Runtime session. Keep the returned lease for the duration of one
    /// inference call and dispose it promptly so the idle reaper can release the native session.
    /// </summary>
    public static OnnxModelLease Acquire(
        string modelPath, string requestedBackend, AppLog? log = null, string category = "Inference",
        IReadOnlyDictionary<string, long>? freeDimensionOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new OnnxInferenceException("ONNX 模型路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(modelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or
                                       System.Security.SecurityException)
        {
            throw new OnnxInferenceException($"ONNX 模型路径无效：{modelPath}（{ex.Message}）");
        }

        if (!File.Exists(fullPath))
        {
            throw new OnnxInferenceException($"ONNX 模型不存在：{fullPath}");
        }

        FileInfo info = new(fullPath);
        string backendRequest = NormalizeBackend(requestedBackend);
        if (backendRequest == "auto")
        {
            backendRequest = "directml";
        }

        Dictionary<string, long>? overrides = null;
        string overrideKey = string.Empty;
        if (freeDimensionOverrides is { Count: > 0 })
        {
            overrides = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach ((string name, long value) in freeDimensionOverrides)
            {
                overrides[name] = value;
            }

            overrideKey = "|shape:" + string.Join(
                ",", overrides.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
        }

        string key = string.Join("|", fullPath, info.Length, info.LastWriteTimeUtc.Ticks, backendRequest) + overrideKey;
        CacheEntry entry;
        bool createdNow = false;
        lock (Sync)
        {
            EnsureTimerLocked();
            if (!Cache.TryGetValue(key, out entry!))
            {
                entry = new CacheEntry(key, fullPath, backendRequest, overrides);
                Cache[key] = entry;
                createdNow = true;
            }

            entry.RefCount++;
            entry.LastUsedMs = Environment.TickCount64;
        }

        if (!entry.Ready)
        {
            lock (entry.Sync)
            {
                if (!entry.Ready)
                {
                    try
                    {
                        CreateSession(entry, log, category);
                        entry.Ready = true;
                    }
                    catch (Exception ex)
                    {
                        if (entry.FreeDimensionOverrides is { Count: > 0 } && ex is OnnxInferenceException)
                        {
                            log?.Warn(category, $"固定输入形状初始化失败，回退动态形状：{ex.Message}");
                            entry.FreeDimensionOverrides = null;
                            try
                            {
                                CreateSession(entry, log, category);
                                entry.Ready = true;
                            }
                            catch
                            {
                                RemoveFailedEntry(key, entry);
                                throw;
                            }
                        }
                        else
                        {
                            RemoveFailedEntry(key, entry);
                            throw;
                        }
                    }
                }
            }
        }

        InferenceSession session = entry.Session
            ?? throw new OnnxInferenceException("ONNX 模型会话尚未初始化。");
        string backend = entry.Backend;
        bool fallback = entry.BackendFallback;
        return new OnnxModelLease(
            session,
            backend,
            entry.RequestedBackend,
            fallback,
            createdNow,
            () => Release(key, entry));
    }

    private static void RemoveFailedEntry(string key, CacheEntry entry)
    {
        lock (Sync)
        {
            if (Cache.TryGetValue(key, out CacheEntry? current) && ReferenceEquals(current, entry))
            {
                Cache.Remove(key);
            }

            entry.RefCount = Math.Max(0, entry.RefCount - 1);
        }
    }

    private static void Release(string key, CacheEntry entry)
    {
        bool disposeNow = false;
        InferenceSession? session = null;
        lock (Sync)
        {
            entry.RefCount = Math.Max(0, entry.RefCount - 1);
            entry.LastUsedMs = Environment.TickCount64;
            if (!entry.DisposeWhenReleased || entry.RefCount != 0)
            {
                return;
            }

            if (Cache.TryGetValue(key, out CacheEntry? current) && ReferenceEquals(current, entry))
            {
                Cache.Remove(key);
            }

            disposeNow = true;
            session = entry.Session;
            entry.Session = null;
            entry.Ready = false;
        }

        if (disposeNow)
        {
            try
            {
                session?.Dispose();
            }
            catch
            {
                // ignore native cleanup failures
            }
        }
    }

    private static void CreateSession(CacheEntry entry, AppLog? log, string category)
    {
        string requested = entry.RequestedBackend;
        string? actualBackend = null;
        bool fallback = false;
        InferenceSession? session = null;

        if (requested is "auto" or "directml")
        {
            if (!IsDirectMlAvailable())
            {
                fallback = requested == "directml";
                log?.Warn(category, "当前 ONNX Runtime 为 CPU 版，未包含 DirectML 执行提供程序，回退 CPU。");
            }
            else
            {
                try
                {
                    using var dmlOptions = CreateSessionOptions(entry.FreeDimensionOverrides);
                    dmlOptions.AppendExecutionProvider_DML(0);
                    session = new InferenceSession(entry.ModelPath, dmlOptions);
                    actualBackend = "directml";
                }
                catch (Exception ex)
                {
                    fallback = true;
                    log?.Warn(category, $"DirectML 初始化失败，回退 CPU：{ex.Message}");
                }
            }
        }

        if (session is null)
        {
            try
            {
                using var cpuOptions = CreateSessionOptions(entry.FreeDimensionOverrides);
                session = new InferenceSession(entry.ModelPath, cpuOptions);
                actualBackend = "cpu";
            }
            catch (Exception ex)
            {
                throw new OnnxInferenceException(
                    $"加载 ONNX 模型失败（{Path.GetFileName(entry.ModelPath)}）：{ex.Message}");
            }
        }

        if (session.InputMetadata.Count == 0 || session.OutputMetadata.Count == 0)
        {
            session.Dispose();
            throw new OnnxInferenceException("ONNX 模型缺少输入或输出节点。");
        }

        entry.Session = session;
        entry.Backend = actualBackend ?? "cpu";
        entry.BackendFallback = fallback;
    }

    private static SessionOptions CreateSessionOptions(IReadOnlyDictionary<string, long>? freeDimensionOverrides = null)
    {
        // Keep CPU/GPU arena memory bounded: large YOLO/OCR models can otherwise reserve
        // well over 2 GB and fail on machines with limited free commit budget.
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableCpuMemArena = false,
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        if (freeDimensionOverrides is not null)
        {
            foreach ((string name, long value) in freeDimensionOverrides)
            {
                options.AddFreeDimensionOverrideByName(name, value);
            }
        }

        return options;
    }

    private static void EnsureTimerLocked()
    {
        if (_timerStarted)
        {
            return;
        }

        _timerStarted = true;
        EvictionTimer.Change(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>Evicts model sessions whose idle timeout has elapsed. Returns the evicted count.</summary>
    public static int EvictIdleSessions()
    {
        int idleMinutes = IdleMinutes;
        if (idleMinutes <= 0)
        {
            return 0;
        }

        long now = Environment.TickCount64;
        long timeoutMs = (long)idleMinutes * 60_000L;
        var toDispose = new List<(string Key, CacheEntry Entry)>();
        lock (Sync)
        {
            foreach (KeyValuePair<string, CacheEntry> pair in Cache.ToList())
            {
                CacheEntry entry = pair.Value;
                if (entry.RefCount == 0 && now - entry.LastUsedMs >= timeoutMs)
                {
                    Cache.Remove(pair.Key);
                    toDispose.Add((pair.Key, entry));
                }
            }
        }

        foreach ((string key, CacheEntry entry) in toDispose)
        {
            lock (entry.Sync)
            {
                try
                {
                    entry.Session?.Dispose();
                }
                catch
                {
                    // ignore native cleanup failures
                }

                lock (Sync)
                {
                    entry.Session = null;
                    entry.Ready = false;
                    if (entry.RefCount > 0)
                    {
                        entry.DisposeWhenReleased = true;
                    }
                }
            }
        }

        return toDispose.Count;
    }

    /// <summary>Releases all cached model sessions; active calls finish safely and dispose on release.</summary>
    public static void ClearCache()
    {
        var toDispose = new List<CacheEntry>();
        lock (Sync)
        {
            toDispose.AddRange(Cache.Values);
            Cache.Clear();
            foreach (CacheEntry entry in toDispose)
            {
                if (entry.RefCount > 0)
                {
                    entry.DisposeWhenReleased = true;
                }
            }
        }

        foreach (CacheEntry entry in toDispose)
        {
            DisposeIfIdle(entry);
        }
    }

    private static void DisposeIfIdle(CacheEntry entry)
    {
        InferenceSession? session = null;
        lock (Sync)
        {
            if (entry.RefCount > 0)
            {
                return;
            }

            session = entry.Session;
            entry.Session = null;
            entry.Ready = false;
            entry.DisposeWhenReleased = false;
        }

        try
        {
            session?.Dispose();
        }
        catch
        {
            // ignore native cleanup failures
        }
    }

    private sealed class CacheEntry
    {
        public CacheEntry(
            string key, string modelPath, string requestedBackend, Dictionary<string, long>? freeDimensionOverrides)
        {
            Key = key;
            ModelPath = modelPath;
            RequestedBackend = requestedBackend;
            FreeDimensionOverrides = freeDimensionOverrides;
        }

        public string Key { get; }
        public string ModelPath { get; }
        public string RequestedBackend { get; }
        public Dictionary<string, long>? FreeDimensionOverrides { get; set; }
        public object Sync { get; } = new();
        public InferenceSession? Session { get; set; }
        public bool Ready { get; set; }
        public string Backend { get; set; } = "cpu";
        public bool BackendFallback { get; set; }
        public int RefCount { get; set; }
        public long LastUsedMs { get; set; }
        public bool DisposeWhenReleased { get; set; }
    }
}

/// <summary>A short-lived reference to an ONNX Runtime session owned by <see cref="OnnxInferenceRuntime"/>.</summary>
public sealed class OnnxModelLease : IDisposable
{
    private readonly Action _release;
    private bool _disposed;

    internal OnnxModelLease(
        InferenceSession session, string backend, string requestedBackend, bool fallback,
        bool isNewSession, Action release)
    {
        Session = session;
        Backend = backend;
        RequestedBackend = requestedBackend;
        BackendFallback = fallback;
        IsNewSession = isNewSession;
        _release = release;
    }

    public InferenceSession Session { get; }
    public string Backend { get; }
    public string RequestedBackend { get; }
    public bool BackendFallback { get; }
    public bool IsNewSession { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _release();
    }
}

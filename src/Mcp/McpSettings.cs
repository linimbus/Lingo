using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LingoControl.App;
using LingoControl.Core;

namespace LingoMcp;

/// <summary>Persisted settings for the standalone lingo-mcp service.</summary>
public sealed class McpSettings
{
    public string BindAddress { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 8765;

    public bool AuthEnabled { get; set; } = true;

    public string AuthUsername { get; set; } = "lingo";

    public string AuthToken { get; set; } = string.Empty;

    /// <summary>Empty means the default %APPDATA%\LingoControl directory.</summary>
    public string DataDirectory { get; set; } = string.Empty;

    public bool OcrCacheEnabled { get; set; } = true;

    public bool ElementCacheEnabled { get; set; } = true;

    /// <summary>PP-OCR model tier: small (PP-OCRv6 small, default), mobile (PP-OCRv5 mobile) or server (PP-OCRv5 server).</summary>
    public string OcrModelTier { get; set; } = OcrService.DefaultModelTier;

    /// <summary>Optional custom PP-OCR model directory; empty searches Models\ocr.</summary>
    public string OcrModelDirectory { get; set; } = string.Empty;

    /// <summary>Optional custom icon/element ONNX model path; empty searches icon_detect_v3.onnx.</summary>
    public string ElementModelPath { get; set; } = string.Empty;

    /// <summary>Shared ONNX Runtime backend preference: auto (DirectML with CPU fallback), cpu, or directml.</summary>
    public string InferenceBackend { get; set; } = "auto";

    /// <summary>Idle minutes before cached inference sessions are released; 0 keeps them cached.</summary>
    public int InferenceCacheIdleMinutes { get; set; } = OnnxInferenceRuntime.DefaultIdleMinutes;

    public bool AutoStart { get; set; } = false;

    public bool AutoUpdate { get; set; } = true;

    /// <summary>Optional http/https/socks5 proxy for software updates; empty means direct connection.</summary>
    public string Proxy { get; set; } = string.Empty;

    public bool StartServerOnLaunch { get; set; } = true;

    public bool MinimizeToTray { get; set; } = true;

    public McpSettings Clone()
    {
        return new McpSettings
        {
            BindAddress = BindAddress,
            Port = Port,
            AuthEnabled = AuthEnabled,
            AuthUsername = AuthUsername,
            AuthToken = AuthToken,
            DataDirectory = DataDirectory,
            OcrCacheEnabled = OcrCacheEnabled,
            ElementCacheEnabled = ElementCacheEnabled,
            OcrModelTier = OcrModelTier,
            OcrModelDirectory = OcrModelDirectory,
            ElementModelPath = ElementModelPath,
            InferenceBackend = InferenceBackend,
            InferenceCacheIdleMinutes = InferenceCacheIdleMinutes,
            AutoStart = AutoStart,
            AutoUpdate = AutoUpdate,
            Proxy = Proxy,
            StartServerOnLaunch = StartServerOnLaunch,
            MinimizeToTray = MinimizeToTray,
        };
    }
}

/// <summary>Loads/saves the lingo-mcp configuration in SQLite and applies the shared data-directory and cache settings.</summary>
public sealed class McpSettingsStore
{
    private readonly object _sync = new();

    public McpSettingsStore(string? configPath = null)
    {
        string resolved = ResolveConfigPath(configPath);
        if (IsDatabasePath(resolved))
        {
            DatabasePath = Path.GetFullPath(resolved);
            ConfigPath = Path.ChangeExtension(DatabasePath, ".json");
        }
        else
        {
            ConfigPath = resolved;
            string directory = Path.GetDirectoryName(ConfigPath) ?? AppContext.BaseDirectory;
            string stem = Path.GetFileNameWithoutExtension(ConfigPath);
            string dbName = string.Equals(stem, "mcp", StringComparison.OrdinalIgnoreCase)
                ? LingoDatabase.DatabaseFileName
                : stem + ".db";
            DatabasePath = Path.Combine(directory, dbName);
        }
    }

    /// <summary>Legacy JSON configuration path (imported once into the database, never written anymore).</summary>
    public string ConfigPath { get; }

    /// <summary>SQLite database path holding the MCP configuration row.</summary>
    public string DatabasePath { get; }

    public static string ResolveConfigPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath.Trim().Trim('"'));
        }

        string? env = Environment.GetEnvironmentVariable("LINGO_MCP_CONFIG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim().Trim('"'));
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "LingoControl", "mcp.json");
    }

    private static bool IsDatabasePath(string path)
    {
        string extension = Path.GetExtension(path);
        return string.Equals(extension, ".db", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(extension, ".sqlite", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(extension, ".sqlite3", StringComparison.OrdinalIgnoreCase);
    }

    public static string GenerateToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public McpSettings Load()
    {
        lock (_sync)
        {
            McpSettings settings = new();
            bool needsSave = false;
            string? storedJson = LingoDatabase.ReadSingletonJson(DatabasePath, LingoDatabase.McpConfigTable);

            if (storedJson is not null)
            {
                try
                {
                    McpSettings? loaded = JsonSerializer.Deserialize<McpSettings>(storedJson, JsonDefaults.Options);
                    if (loaded is not null)
                    {
                        settings = loaded;
                    }
                    else
                    {
                        needsSave = true;
                    }
                }
                catch
                {
                    // Invalid stored config: fall back to defaults.
                    needsSave = true;
                }
            }
            else
            {
                needsSave = true;
                // One-time import of a legacy mcp.json configuration file.
                if (File.Exists(ConfigPath))
                {
                    try
                    {
                        McpSettings? loaded = JsonSerializer.Deserialize<McpSettings>(
                            File.ReadAllText(ConfigPath, Encoding.UTF8), JsonDefaults.Options);
                        if (loaded is not null)
                        {
                            settings = loaded;
                        }
                    }
                    catch
                    {
                        // Invalid or unreadable legacy config: fall back to defaults.
                    }
                }
            }

            bool normalized = Normalize(settings);
            if (needsSave || normalized)
            {
                Save(settings);
            }

            return settings;
        }
    }

    public void Save(McpSettings settings)
    {
        lock (_sync)
        {
            Normalize(settings);
            string json = JsonSerializer.Serialize(settings, JsonDefaults.Options);
            LingoDatabase.WriteSingletonJson(DatabasePath, LingoDatabase.McpConfigTable, json);
        }
    }

    private static bool Normalize(McpSettings settings)
    {
        bool changed = false;
        string bind = (settings.BindAddress ?? string.Empty).Trim();
        if (bind.Length == 0)
        {
            bind = "127.0.0.1";
            changed = true;
        }

        if (string.Equals(bind, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            bind = "127.0.0.1";
            changed = true;
        }
        else if (bind is "*" or "any")
        {
            bind = "0.0.0.0";
            changed = true;
        }

        if (!IPAddress.TryParse(bind, out _))
        {
            bind = "127.0.0.1";
            changed = true;
        }

        if (!string.Equals(settings.BindAddress, bind, StringComparison.Ordinal))
        {
            settings.BindAddress = bind;
            changed = true;
        }

        int port = Math.Clamp(settings.Port, 1, 65535);
        if (settings.Port != port)
        {
            settings.Port = port;
            changed = true;
        }

        string username = (settings.AuthUsername ?? string.Empty).Trim();
        if (username.Length == 0)
        {
            username = "lingo";
            changed = true;
        }

        if (!string.Equals(settings.AuthUsername, username, StringComparison.Ordinal))
        {
            settings.AuthUsername = username;
            changed = true;
        }

        string token = (settings.AuthToken ?? string.Empty).Trim();
        if (token.Length == 0)
        {
            token = GenerateToken();
            changed = true;
        }

        if (!string.Equals(settings.AuthToken, token, StringComparison.Ordinal))
        {
            settings.AuthToken = token;
            changed = true;
        }

        string dataDirectory = (settings.DataDirectory ?? string.Empty).Trim().Trim('"');
        if (!string.Equals(settings.DataDirectory, dataDirectory, StringComparison.Ordinal))
        {
            settings.DataDirectory = dataDirectory;
            changed = true;
        }

        string ocrTier = OcrService.NormalizeModelTier(settings.OcrModelTier);
        if (!string.Equals(settings.OcrModelTier, ocrTier, StringComparison.Ordinal))
        {
            settings.OcrModelTier = ocrTier;
            changed = true;
        }

        string ocrDir = (settings.OcrModelDirectory ?? string.Empty).Trim().Trim('"');
        if (!string.Equals(settings.OcrModelDirectory, ocrDir, StringComparison.Ordinal))
        {
            settings.OcrModelDirectory = ocrDir;
            changed = true;
        }

        string elementModel = (settings.ElementModelPath ?? string.Empty).Trim().Trim('"');
        if (!string.Equals(settings.ElementModelPath, elementModel, StringComparison.Ordinal))
        {
            settings.ElementModelPath = elementModel;
            changed = true;
        }

        string backend = OnnxInferenceRuntime.NormalizeBackend(settings.InferenceBackend);
        if (!string.Equals(settings.InferenceBackend, backend, StringComparison.Ordinal))
        {
            settings.InferenceBackend = backend;
            changed = true;
        }

        int idle = OnnxInferenceRuntime.NormalizeIdleMinutes(settings.InferenceCacheIdleMinutes);
        if (settings.InferenceCacheIdleMinutes != idle)
        {
            settings.InferenceCacheIdleMinutes = idle;
            changed = true;
        }

        string proxy = (settings.Proxy ?? string.Empty).Trim();
        if (!ProxyConfig.TryNormalize(proxy, out string normalized, out _))
        {
            normalized = string.Empty;
        }

        if (!string.Equals(settings.Proxy, normalized, StringComparison.Ordinal))
        {
            settings.Proxy = normalized;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Configures the shared AppPaths data directory and merges the MCP cache switches into
    /// settings in the data-directory SQLite database while preserving other recognition settings.
    /// </summary>
    public static void ApplySettings(McpSettings settings)
    {
        AppPaths.Configure(string.IsNullOrWhiteSpace(settings.DataDirectory) ? null : settings.DataDirectory);
        ApplySettingsAtCurrentDataDirectory(settings);
    }

    public static void ConfigureDataDirectory(McpSettings settings)
    {
        AppPaths.Configure(string.IsNullOrWhiteSpace(settings.DataDirectory) ? null : settings.DataDirectory);
    }

    /// <summary>Builds the effective recognition/OCR settings for the current data directory from the SQLite data store.</summary>
    public static AppSettings BuildEffectiveSettings(McpSettings settings)
    {
        return BuildEffectiveSettings(settings, null);
    }

    /// <summary>
    /// Builds the effective recognition/OCR settings for an explicit data directory without
    /// depending on the process-wide data-directory override.
    /// </summary>
    public static AppSettings BuildEffectiveSettings(McpSettings settings, string? dataDirectory)
    {
        string directory = string.IsNullOrWhiteSpace(dataDirectory)
            ? AppPaths.DataDirectory
            : Path.GetFullPath(dataDirectory.Trim().Trim('"'));
        AppSettings effective = AppSettingsStore.LoadAt(
            LingoDatabase.GetDatabasePath(directory),
            Path.Combine(directory, "settings.json"),
            importLegacy: true);

        effective.ElementCacheEnabled = settings.ElementCacheEnabled;
        effective.OcrCacheEnabled = settings.OcrCacheEnabled;
        effective.ElementCacheDirectory ??= string.Empty;
        effective.OcrDefaultLanguage ??= string.Empty;
        effective.ElementModelPath = (settings.ElementModelPath ?? string.Empty).Trim();
        effective.OcrModelTier = OcrService.NormalizeModelTier(settings.OcrModelTier);
        effective.OcrModelDirectory = (settings.OcrModelDirectory ?? string.Empty).Trim();
        effective.InferenceCacheIdleMinutes = OnnxInferenceRuntime.NormalizeIdleMinutes(settings.InferenceCacheIdleMinutes);
        string backend = OnnxInferenceRuntime.NormalizeBackend(settings.InferenceBackend);
        effective.ElementDetectionBackend = backend;
        effective.UseDirectML = backend != "cpu";
        effective.ElementMaxDetections = Math.Clamp(effective.ElementMaxDetections, 1, 300);
        effective.ElementInputSize = ElementDetectionService.NormalizeInputSize(effective.ElementInputSize);
        effective.ElementConfidenceThreshold = Math.Clamp(effective.ElementConfidenceThreshold, 0.01, 0.99);
        effective.ElementNmsIouThreshold = Math.Clamp(effective.ElementNmsIouThreshold, 0.05, 0.95);
        effective.ElementCacheMaxFiles = ElementDetectionService.NormalizeElementCacheMaxFiles(effective.ElementCacheMaxFiles);
        effective.OcrCacheMaxFiles = OcrService.NormalizeOcrCacheMaxFiles(effective.OcrCacheMaxFiles);
        return effective;
    }

    public static void ApplySettingsAtCurrentDataDirectory(McpSettings settings)
    {
        AppSettings effective = BuildEffectiveSettings(settings);
        OnnxInferenceRuntime.ConfigureIdleMinutes(effective.InferenceCacheIdleMinutes);
        AppSettingsStore.Save(effective);
    }

    public static string EffectiveDataDirectory(McpSettings settings)
    {
        string trimmed = (settings.DataDirectory ?? string.Empty).Trim().Trim('"');
        if (trimmed.Length > 0)
        {
            return Path.GetFullPath(trimmed);
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "LingoControl");
    }
}

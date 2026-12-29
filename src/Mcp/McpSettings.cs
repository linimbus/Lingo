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
            StartServerOnLaunch = StartServerOnLaunch,
            MinimizeToTray = MinimizeToTray,
        };
    }
}

/// <summary>Loads/saves mcp.json and applies the shared data-directory and cache settings.</summary>
public sealed class McpSettingsStore
{
    private readonly object _sync = new();

    public McpSettingsStore(string? configPath = null)
    {
        ConfigPath = ResolveConfigPath(configPath);
    }

    public string ConfigPath { get; }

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
            bool needsSave = !File.Exists(ConfigPath);
            if (!needsSave)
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
                    // Invalid or unreadable config: fall back to defaults.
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
            string? directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(settings, JsonDefaults.Options);
            string temp = ConfigPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, json + Environment.NewLine, new UTF8Encoding(false));
            File.Move(temp, ConfigPath, true);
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

        return changed;
    }

    /// <summary>
    /// Configures the shared AppPaths data directory and merges the MCP cache switches into
    /// settings.json while preserving other CLI recognition settings.
    /// </summary>
    public static void ApplyCliSettings(McpSettings settings)
    {
        AppPaths.Configure(string.IsNullOrWhiteSpace(settings.DataDirectory) ? null : settings.DataDirectory);
        ApplyCliSettingsAtCurrentDataDirectory(settings);
    }

    public static void ConfigureDataDirectory(McpSettings settings)
    {
        AppPaths.Configure(string.IsNullOrWhiteSpace(settings.DataDirectory) ? null : settings.DataDirectory);
    }

    /// <summary>Builds the effective CLI/OCR settings for the current data directory without writing.</summary>
    public static AppSettings BuildEffectiveCliSettings(McpSettings settings)
    {
        AppSettings cli = new();
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8), JsonDefaults.Options);
                if (loaded is not null)
                {
                    cli = loaded;
                }
            }
        }
        catch
        {
            cli = new AppSettings();
        }

        cli.ElementCacheEnabled = settings.ElementCacheEnabled;
        cli.OcrCacheEnabled = settings.OcrCacheEnabled;
        cli.ElementCacheDirectory ??= string.Empty;
        cli.OcrDefaultLanguage ??= string.Empty;
        cli.ElementModelPath = (settings.ElementModelPath ?? string.Empty).Trim();
        cli.OcrModelTier = OcrService.NormalizeModelTier(settings.OcrModelTier);
        cli.OcrModelDirectory = (settings.OcrModelDirectory ?? string.Empty).Trim();
        cli.InferenceCacheIdleMinutes = OnnxInferenceRuntime.NormalizeIdleMinutes(settings.InferenceCacheIdleMinutes);
        string backend = OnnxInferenceRuntime.NormalizeBackend(settings.InferenceBackend);
        cli.ElementDetectionBackend = backend;
        cli.UseDirectML = backend != "cpu";
        cli.ElementMaxDetections = Math.Clamp(cli.ElementMaxDetections, 1, 300);
        cli.ElementInputSize = ElementDetectionService.NormalizeInputSize(cli.ElementInputSize);
        cli.ElementConfidenceThreshold = Math.Clamp(cli.ElementConfidenceThreshold, 0.01, 0.99);
        cli.ElementNmsIouThreshold = Math.Clamp(cli.ElementNmsIouThreshold, 0.05, 0.95);
        cli.ElementCacheMaxFiles = ElementDetectionService.NormalizeElementCacheMaxFiles(cli.ElementCacheMaxFiles);
        cli.OcrCacheMaxFiles = OcrService.NormalizeOcrCacheMaxFiles(cli.OcrCacheMaxFiles);
        return cli;
    }

    public static void ApplyCliSettingsAtCurrentDataDirectory(McpSettings settings)
    {
        AppSettings cli = BuildEffectiveCliSettings(settings);
        OnnxInferenceRuntime.ConfigureIdleMinutes(cli.InferenceCacheIdleMinutes);

        string json = JsonSerializer.Serialize(cli, JsonDefaults.Options);
        string settingsPath = AppPaths.SettingsFile;
        string temp = settingsPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, json + Environment.NewLine, new UTF8Encoding(false));
        File.Move(temp, settingsPath, true);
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

namespace LingoControl.App;

/// <summary>Resolves the writable data directory (portable mode via JSON dataDir is supported).</summary>
public static class AppPaths
{
    private static readonly object Sync = new();
    private static string? _dataDirectory;

    public static string DataDirectory
    {
        get
        {
            lock (Sync)
            {
                if (_dataDirectory is null)
                {
                    Configure(null);
                }

                return _dataDirectory!;
            }
        }
    }

    /// <summary>SQLite database holding shared settings and recognition caches.</summary>
    public static string DatabaseFile => Path.Combine(DataDirectory, "lingo.db");

    /// <summary>Legacy JSON settings file; imported once into the database and no longer written.</summary>
    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>MP4 screen recordings are saved directly in the application data directory.</summary>
    public static string RecordingsDirectory => DataDirectory;

    public static void Configure(string? overrideDirectory)
    {
        string dir;
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            dir = Path.GetFullPath(overrideDirectory.Trim().Trim('"'));
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            dir = Path.Combine(appData, "LingoControl");
        }

        lock (Sync)
        {
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.Combine(dir, "logs"));
            _dataDirectory = dir;
        }
    }
}

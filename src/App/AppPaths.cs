namespace LingoControl.App;

/// <summary>Resolves the writable data directory (portable mode via JSON dataDir is supported).</summary>
public static class AppPaths
{
    private static string? _dataDirectory;

    public static string DataDirectory
    {
        get
        {
            if (_dataDirectory is null)
            {
                Configure(null);
            }

            return _dataDirectory!;
        }
    }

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

        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        _dataDirectory = dir;
    }
}

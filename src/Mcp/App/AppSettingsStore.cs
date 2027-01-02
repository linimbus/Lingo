using System.Text;
using System.Text.Json;

namespace LingoControl.App;

/// <summary>
/// Loads and saves the shared Lingo settings in the SQLite data database.
/// A legacy settings.json file is imported once when the database has no settings row.
/// </summary>
public static class AppSettingsStore
{
    public static AppSettings Load()
    {
        return LoadAt(AppPaths.DatabaseFile, AppPaths.SettingsFile, importLegacy: true);
    }

    /// <summary>
    /// Reads settings from the given database. When the row is missing and importLegacy is true,
    /// a legacy settings.json file is parsed, imported into the database and returned.
    /// </summary>
    public static AppSettings LoadAt(string databasePath, string? legacySettingsFile, bool importLegacy)
    {
        try
        {
            string? json = LingoDatabase.ReadSingletonJson(databasePath, LingoDatabase.SettingsTable);
            if (json is null && importLegacy)
            {
                string legacyPath = legacySettingsFile ?? AppPaths.SettingsFile;
                if (File.Exists(legacyPath))
                {
                    AppSettings? imported = JsonSerializer.Deserialize<AppSettings>(
                        File.ReadAllText(legacyPath, Encoding.UTF8), JsonDefaults.Options);
                    if (imported is not null)
                    {
                        SaveTo(databasePath, imported);
                        return imported;
                    }
                }
            }

            if (json is not null)
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Options);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Invalid or unreadable settings: fall back to defaults.
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        SaveTo(AppPaths.DatabaseFile, settings);
    }

    public static void SaveTo(string databasePath, AppSettings settings)
    {
        string json = JsonSerializer.Serialize(settings, JsonDefaults.Options);
        LingoDatabase.WriteSingletonJson(databasePath, LingoDatabase.SettingsTable, json);
    }
}

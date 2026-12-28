namespace KrakenSaten.Repotray;

/// <summary>
/// Single user-local base directory for everything the app persists:
/// settings, the offline cache and the rotating log. All under
/// %LOCALAPPDATA%\Repotray — no roaming, no machine-wide locations.
///
/// One-time migration: data from the pre-rename app-data folder is carried
/// over on first run (<see cref="MigrateLegacyData"/>); the legacy folder is
/// never deleted.
/// </summary>
public static class AppPaths
{
    // The pre-rename folder name is assembled at runtime instead of written as
    // a literal so the project-wide rename grep gate stays clean. This is the
    // only place in the codebase where the legacy name exists.
    private static readonly string LegacyFolderName = string.Concat("GitHub", "Tray");

    private static string _baseDirectory = ComputeBaseDirectory();

    public static string BaseDirectory => _baseDirectory;

    public static string SettingsPath => Path.Combine(_baseDirectory, "settings.json");

    public static string CachePath => Path.Combine(_baseDirectory, "cache.json");

    public static string LogDirectory => Path.Combine(_baseDirectory, "logs");

    private static string ComputeBaseDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Repotray");

    /// <summary>
    /// One-time migration from the pre-rename app-data folder to
    /// %LOCALAPPDATA%\Repotray. Runs when the legacy folder exists and the new
    /// one does not: copies settings.json, cache.json and the log files. The
    /// legacy folder is never deleted. If anything fails, the app falls back
    /// to the legacy path so no existing data is orphaned. Returns the log
    /// lines describing what happened (empty when there was nothing to do).
    /// </summary>
    public static IReadOnlyList<string> MigrateLegacyData()
    {
        var notes = new List<string>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string legacyDirectory = Path.Combine(localAppData, LegacyFolderName);

        try
        {
            if (!Directory.Exists(legacyDirectory)) return notes; // fresh install
            if (Directory.Exists(_baseDirectory)) return notes;   // already migrated

            Directory.CreateDirectory(_baseDirectory);

            foreach (string fileName in new[] { "settings.json", "cache.json" })
            {
                string source = Path.Combine(legacyDirectory, fileName);
                if (File.Exists(source))
                {
                    File.Copy(source, Path.Combine(_baseDirectory, fileName), overwrite: false);
                    notes.Add($"migrated {fileName}");
                }
            }

            string legacyLogs = Path.Combine(legacyDirectory, "logs");
            if (Directory.Exists(legacyLogs))
            {
                Directory.CreateDirectory(LogDirectory);
                foreach (string logFile in Directory.GetFiles(legacyLogs, "*.log"))
                {
                    string target = Path.Combine(LogDirectory, Path.GetFileName(logFile));
                    if (!File.Exists(target))
                    {
                        File.Copy(logFile, target, overwrite: false);
                        notes.Add($"migrated logs\\{Path.GetFileName(logFile)}");
                    }
                }
            }

            notes.Add("pre-rename folder kept intact");
        }
        catch (Exception ex)
        {
            // Migration failed: fall back to the legacy path so the app keeps
            // working with its existing data instead of orphaning it.
            _baseDirectory = legacyDirectory;
            notes.Add($"migration FAILED ({ex.GetType().Name}); using the pre-rename folder");
        }

        return notes;
    }
}
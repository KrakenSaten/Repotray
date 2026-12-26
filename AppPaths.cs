namespace KrakenSaten.GitHubTray;

/// <summary>
/// Single user-local base directory for everything the app persists:
/// settings, the offline cache and the rotating log. All under
/// %LOCALAPPDATA%\GitHubTray — no roaming, no machine-wide locations.
/// </summary>
public static class AppPaths
{
    public static string BaseDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GitHubTray");

    public static string SettingsPath => Path.Combine(BaseDirectory, "settings.json");

    public static string CachePath => Path.Combine(BaseDirectory, "cache.json");

    public static string LogDirectory => Path.Combine(BaseDirectory, "logs");
}
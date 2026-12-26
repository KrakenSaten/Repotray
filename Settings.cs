using System.Text.Json;

namespace KrakenSaten.GitHubTray;

/// <summary>Persisted user settings (JSON, %LOCALAPPDATA%\GitHubTray\settings.json).</summary>
public sealed class AppSettings
{
    public const int MinIntervalSeconds = 60;
    public const int MaxIntervalSeconds = 900;

    /// <summary>Polling interval in seconds (60–900). Default 180 s.</summary>
    public int PollIntervalSeconds { get; set; } = 180;

    /// <summary>Start the app with Windows (registry HKCU Run key). Off by default.</summary>
    public bool StartWithWindows { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsPath))
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(AppPaths.SettingsPath), JsonOptions);
                if (loaded is not null)
                {
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch
        {
            // corrupted or unreadable settings: fall back to defaults
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Clamp();
            Directory.CreateDirectory(AppPaths.BaseDirectory);
            File.WriteAllText(AppPaths.SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // settings persistence is best-effort
        }
    }

    public void Clamp()
    {
        PollIntervalSeconds = Math.Clamp(PollIntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds);
    }
}
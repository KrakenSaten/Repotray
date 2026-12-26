using System.Text.Json;

namespace KrakenSaten.GitHubTray;

/// <summary>
/// Persists the last good snapshot to %LOCALAPPDATA%\GitHubTray\cache.json so the
/// panel keeps working offline. Best-effort: a corrupted or unwritable cache is
/// treated as "no cache", never as a crash.
/// </summary>
public static class CacheStore
{
    private static readonly JsonSerializerOptions JsonOptions = new();

    public static PollSnapshot? Load(string? path = null)
    {
        string target = path ?? AppPaths.CachePath;
        try
        {
            if (File.Exists(target))
            {
                PollSnapshot? snapshot = JsonSerializer.Deserialize<PollSnapshot>(
                    File.ReadAllText(target), JsonOptions);
                if (snapshot is not null) return snapshot;
            }
        }
        catch
        {
            // corrupted or unreadable cache: treat as no cache
        }

        return null;
    }

    public static void Save(PollSnapshot snapshot, string? path = null)
    {
        string target = path ?? AppPaths.CachePath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch
        {
            // cache persistence is best-effort
        }
    }
}
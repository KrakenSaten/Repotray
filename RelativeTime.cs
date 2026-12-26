namespace KrakenSaten.GitHubTray;

/// <summary>Human-friendly relative age ("3 h ago", "2 d ago", ...).</summary>
public static class RelativeTime
{
    public static string Format(DateTimeOffset timestamp, DateTimeOffset now)
    {
        if (timestamp == default) return string.Empty;

        TimeSpan age = now - timestamp;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;

        if (age.TotalSeconds < 60) return "just now";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes} min ago";
        if (age.TotalHours < 24) return $"{(int)age.TotalHours} h ago";
        if (age.TotalDays < 30) return $"{(int)age.TotalDays} d ago";
        if (age.TotalDays < 365) return $"{(int)(age.TotalDays / 30.0)} mo ago";
        return $"{(int)(age.TotalDays / 365.0)} y ago";
    }
}
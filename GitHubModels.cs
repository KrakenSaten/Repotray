namespace KrakenSaten.GitHubTray;

/// <summary>A repository owned by the authenticated user.</summary>
public sealed class RepoInfo
{
    public string Owner { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    public string FullName => $"{Owner}/{Name}";
}

/// <summary>One listable item shown in the panel (PR, issue, notification, alert).</summary>
public sealed class TrayItem
{
    public string Title { get; set; } = string.Empty;

    /// <summary>"owner/repo"; empty for items that belong to no single repository.</summary>
    public string Repo { get; set; } = string.Empty;

    /// <summary>https URL opened in the default browser when the row is clicked.</summary>
    public string Url { get; set; } = string.Empty;

    public DateTimeOffset Timestamp { get; set; }

    /// <summary>PR / issue / alert number; 0 when unknown (e.g. most notifications).</summary>
    public int Number { get; set; }
}

/// <summary>
/// One poll cycle's shaped result. Doubles as the on-disk offline cache payload
/// so the panel keeps working when the network or the API is unavailable.
/// </summary>
public sealed class PollSnapshot
{
    public DateTimeOffset FetchedAt { get; set; }

    public List<RepoInfo> Repos { get; set; } = new();
    public List<TrayItem> PullRequests { get; set; } = new();
    public List<TrayItem> Issues { get; set; } = new();
    public List<TrayItem> Notifications { get; set; } = new();
    public List<TrayItem> DependabotAlerts { get; set; } = new();

    /// <summary>Masked, user-facing error of the latest cycle; null when healthy.</summary>
    public string? Error { get; set; }

    public bool TokenProblem { get; set; }
    public bool RateLimitWarning { get; set; }
    public int? RateLimitRemaining { get; set; }

    /// <summary>HTTP requests issued during the cycle (304s included).</summary>
    public int RequestCount { get; set; }

    /// <summary>Requests answered 304 Not Modified (conditional, rate-limit-free).</summary>
    public int NotModifiedCount { get; set; }

    public int TotalCount =>
        PullRequests.Count + Issues.Count + Notifications.Count + DependabotAlerts.Count;
}
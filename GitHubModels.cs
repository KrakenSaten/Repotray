using System.Globalization;

namespace KrakenSaten.Repotray;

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

/// <summary>Money formatting shared by the panel, the client log and the self-test.</summary>
public static class Money
{
    /// <summary>Dashboard convention: 2 decimals, invariant culture, $ prefix.</summary>
    public static string Format(decimal amount) =>
        "$" + amount.ToString("0.00", CultureInfo.InvariantCulture);
}

/// <summary>One repository's aggregated billing usage for a month.</summary>
public sealed class UsageRepo
{
    /// <summary>Bare repository name as returned by the usage endpoint.</summary>
    public string Name { get; set; } = string.Empty;

    public decimal GrossAmount { get; set; }
}

/// <summary>
/// Billing usage for one calendar month, aggregated in-app from the detailed
/// usage endpoint (monthly totals + per-repository gross totals). Doubles as
/// part of the offline cache payload so the panel keeps showing it offline.
/// </summary>
public sealed class UsageData
{
    public int Year { get; set; }
    public int Month { get; set; }

    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal NetAmount { get; set; }

    /// <summary>Number of usage line items behind the totals.</summary>
    public int ItemCount { get; set; }

    /// <summary>Per-repository gross totals, sorted by gross amount descending.</summary>
    public List<UsageRepo> Repos { get; set; } = new();

    /// <summary>
    /// True when the endpoint refused the request (403/404/scope) or the
    /// payload could not be parsed. A usage failure never sets the snapshot's
    /// global Error flag (fault isolation).
    /// </summary>
    public bool Unavailable { get; set; }

    public DateTimeOffset FetchedAt { get; set; }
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

    /// <summary>
    /// Billing usage for the current month; null until the first fetch (or when
    /// loading a cache written before this feature existed). Never counted in
    /// <see cref="TotalCount"/> — the tray badge counts actionable items only.
    /// </summary>
    public UsageData? Usage { get; set; }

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
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace KrakenSaten.Repotray;

/// <summary>
/// Read-only GitHub REST client.
///
/// Guarantees enforced here:
/// - Every request is a GET; <see cref="ReadOnlyGuardHandler"/> rejects anything
///   else at runtime, so a non-GET can never leave the process.
/// - The token is obtained via <c>gh auth token</c>, held in memory only, never
///   logged and never persisted; error paths carry no token material.
/// - Conditional requests (stored ETag / If-Modified-Since) handle 304 so
///   unchanged data costs no rate limit.
/// - Dependabot 403/404 (feature disabled per repo) is "no data", not a failure.
/// - Billing usage is fault-isolated: every usage failure lands in the Usage
///   section's own "unavailable" state and never sets the global error flag.
/// </summary>
public sealed class GitHubClient : IDisposable
{
    public const string DefaultApiBase = "https://api.github.com";

    private const int RateLimitWarningThreshold = 200;

    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly AppLogger _log;

    /// <summary>Test-only override of the usage-endpoint username (--usage-user).</summary>
    private readonly string? _usageUserOverride;

    private string? _token;
    private string _lastTokenFailure = "not attempted";

    // Billing usage (hourly) state: the last outcome is reused between fetches;
    // a fetch is due when an hour has passed or the calendar month changed.
    private string? _userLogin;
    private UsageData? _lastUsage;
    private DateTimeOffset _lastUsageAttempt = DateTimeOffset.MinValue;
    private int _usageYear;
    private int _usageMonth;

    // Conditional-request cache: request URL -> last good body + ETag.
    private readonly Dictionary<string, CachedBody> _cache = new();
    private string? _cachedNotifications;
    private DateTimeOffset _lastNotificationsFetch = DateTimeOffset.MinValue;
    private int _notificationsPollIntervalSeconds; // X-Poll-Interval from GitHub

    private int _requestCount;
    private int _notModifiedCount;

    public int? RateLimitRemaining { get; private set; }
    public DateTimeOffset? RateLimitReset { get; private set; }
    public bool TokenProblem { get; private set; }
    public bool RateLimitWarning { get; private set; }
    public string ApiBase => _apiBase;

    public GitHubClient(AppLogger log, string apiBase = DefaultApiBase, string? usageUserOverride = null)
    {
        _log = log;
        _apiBase = apiBase.TrimEnd('/');
        _usageUserOverride = usageUserOverride;
        _http = new HttpClient(new ReadOnlyGuardHandler(new SocketsHttpHandler()))
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>
    /// Obtains the token by running <c>gh auth token</c> once. Returns true when a
    /// token is available. The token value is never logged or stored outside this
    /// instance; only the failure reason (exit code / exception type) is logged.
    /// </summary>
    public bool AcquireToken()
    {
        if (!string.IsNullOrEmpty(_token)) return true;

        try
        {
            var psi = new ProcessStartInfo("gh", "auth token")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return FailToken("gh could not be started");

            // Read both pipes asynchronously: a full stderr buffer must not be able
            // to deadlock the stdout read.
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return FailToken("gh auth token timed out");
            }

            string stdout = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult(); // drained; content never logged

            if (proc.ExitCode != 0)
                return FailToken($"gh auth token exited with code {proc.ExitCode}");

            string token = stdout.Trim();
            if (token.Length == 0)
                return FailToken("gh auth token returned an empty token");

            _token = token;
            TokenProblem = false;
            _log.AppLog("token acquired via 'gh auth token' (value not logged)");
            return true;
        }
        catch (Exception ex)
        {
            return FailToken(ex.GetType().Name);
        }
    }

    private bool FailToken(string reason)
    {
        _lastTokenFailure = reason;
        TokenProblem = true;
        _log.AppLog($"token acquisition failed: {reason}");
        return false;
    }

    /// <summary>Runs one full poll cycle and returns the shaped snapshot.</summary>
    public async Task<PollSnapshot> PollAsync(CancellationToken ct)
    {
        var snapshot = new PollSnapshot { FetchedAt = DateTimeOffset.Now };
        _requestCount = 0;
        _notModifiedCount = 0;
        var errors = new List<string>();

        // Token: acquired once on success; retried only while still missing.
        if (string.IsNullOrEmpty(_token) && !AcquireToken())
        {
            snapshot.TokenProblem = true;
            snapshot.Error = "GitHub CLI is not available or not authenticated. " +
                             "Install the gh CLI and run 'gh auth login', then refresh.";
            snapshot.RequestCount = _requestCount;
            snapshot.NotModifiedCount = _notModifiedCount;
            return snapshot;
        }

        // 1. Repositories owned by the user (re-fetched every cycle; never hardcoded).
        ApiResult reposResult = await GetAsync($"{_apiBase}/user/repos?affiliation=owner&per_page=100", ct);
        if (!reposResult.Success)
        {
            snapshot.Error = reposResult.Error;
            return Finalize(snapshot, errors);
        }

        snapshot.Repos = ParseRepos(reposResult.Body);
        _log.AppLog($"poll cycle: {snapshot.Repos.Count} repos discovered");

        // 2. Per-repo pull requests, issues and Dependabot alerts.
        foreach (RepoInfo repo in snapshot.Repos)
        {
            ct.ThrowIfCancellationRequested();
            await PollRepoAsync(repo, snapshot, errors, ct);
        }

        // 3. Inbox (first page only).
        await PollNotificationsAsync(snapshot, errors, ct);

        // 4. Billing usage (hourly). Fault-isolated by design: a usage failure
        //    never touches the shared error list or the global Error flag.
        await PollUsageAsync(snapshot, ct);

        // Newest first within each section.
        snapshot.PullRequests.Sort((a, b) => b.Timestamp.CompareTo(a.Timestamp));
        snapshot.Issues.Sort((a, b) => b.Timestamp.CompareTo(a.Timestamp));
        snapshot.DependabotAlerts.Sort((a, b) => b.Timestamp.CompareTo(a.Timestamp));

        return Finalize(snapshot, errors);
    }

    private PollSnapshot Finalize(PollSnapshot snapshot, List<string> errors)
    {
        snapshot.RequestCount = _requestCount;
        snapshot.NotModifiedCount = _notModifiedCount;
        snapshot.RateLimitRemaining = RateLimitRemaining;
        snapshot.TokenProblem = TokenProblem;
        snapshot.RateLimitWarning = RateLimitWarning;

        if (errors.Count > 0)
            snapshot.Error = string.Join(" ", errors.Distinct());
        else if (TokenProblem)
            snapshot.Error = "GitHub rejected the token. Run 'gh auth login' and refresh.";
        else if (RateLimitWarning)
            snapshot.Error = RateLimitRemaining is int r
                ? $"GitHub rate limit low ({r} requests remaining); polling is backing off."
                : "GitHub rate limit low; polling is backing off.";

        _log.AppLog($"cycle done: PR {snapshot.PullRequests.Count}, issues {snapshot.Issues.Count}, " +
                    $"inbox {snapshot.Notifications.Count}, alerts {snapshot.DependabotAlerts.Count} " +
                    $"({_requestCount} requests, {_notModifiedCount} not-modified)" +
                    (snapshot.Error is null ? string.Empty : $" | error: {snapshot.Error}"));
        return snapshot;
    }

    private async Task PollRepoAsync(RepoInfo repo, PollSnapshot snapshot, List<string> errors, CancellationToken ct)
    {
        string repoBase = $"{_apiBase}/repos/{Uri.EscapeDataString(repo.Owner)}/{Uri.EscapeDataString(repo.Name)}";

        // Pull requests (open).
        ApiResult prs = await GetAsync($"{repoBase}/pulls?state=open&per_page=100", ct);
        if (prs.Success)
        {
            foreach (TrayItem item in ParsePullRequests(prs.Body, repo.FullName))
                snapshot.PullRequests.Add(item);
        }
        else if (prs.Status == 404)
        {
            _log.AppLog($"repo {repo.FullName}: pulls 404 (repo gone or no access — skipped)");
        }
        else
        {
            errors.Add($"pull requests unavailable for {repo.FullName} ({prs.Error})");
        }

        // Issues (open). The REST issues endpoint INCLUDES pull requests; every
        // item carrying a "pull_request" key is filtered out here.
        ApiResult issues = await GetAsync($"{repoBase}/issues?state=open&per_page=100", ct);
        if (issues.Success)
        {
            foreach (TrayItem item in ParseIssues(issues.Body, repo.FullName))
                snapshot.Issues.Add(item);
        }
        else if (issues.Status == 404)
        {
            _log.AppLog($"repo {repo.FullName}: issues 404 (repo gone or no access — skipped)");
        }
        else
        {
            errors.Add($"issues unavailable for {repo.FullName} ({issues.Error})");
        }

        // Dependabot alerts. 403/404 means the feature is not enabled on this
        // repo: "no data", never surfaced as a failure.
        ApiResult alerts = await GetAsync($"{repoBase}/dependabot/alerts?state=open", ct);
        if (alerts.Success)
        {
            foreach (TrayItem item in ParseAlerts(alerts.Body, repo.FullName))
                snapshot.DependabotAlerts.Add(item);
        }
        else if (alerts.Status is 403 or 404)
        {
            _log.AppLog($"repo {repo.FullName}: dependabot {alerts.Status} (feature not enabled — no data)");
        }
        else
        {
            errors.Add($"dependabot alerts unavailable for {repo.FullName} ({alerts.Error})");
        }
    }

    private async Task PollNotificationsAsync(PollSnapshot snapshot, List<string> errors, CancellationToken ct)
    {
        // Respect X-Poll-Interval: while the last fetch is younger than the
        // interval GitHub reported, reuse the cached body instead of requesting.
        if (_notificationsPollIntervalSeconds > 0 && _cachedNotifications is not null
            && DateTimeOffset.Now - _lastNotificationsFetch
               < TimeSpan.FromSeconds(_notificationsPollIntervalSeconds))
        {
            snapshot.Notifications = ParseNotifications(_cachedNotifications);
            return;
        }

        ApiResult result = await GetAsync($"{_apiBase}/notifications?per_page=50", ct, useIfModifiedSince: true);
        if (result.Success)
        {
            if (result.Status == 200) _cachedNotifications = result.Body;
            _lastNotificationsFetch = DateTimeOffset.Now;
            snapshot.Notifications = ParseNotifications(_cachedNotifications ?? "[]");
        }
        else if (result.Status == 401 || result.Status == 403)
        {
            // Notifications require an authenticated user; a rejection is a token problem.
            errors.Add($"inbox unavailable ({result.Error})");
        }
        else
        {
            errors.Add($"inbox unavailable ({result.Error})");
        }
    }

    // --- billing usage (hourly, fault-isolated) --------------------------------

    /// <summary>
    /// Fetches the current month's billing usage. Owner decision: at most one
    /// request per hour — an elapsed-time gate inside the existing cycle
    /// (following the notifications X-Poll-Interval pattern) — and always a
    /// re-fetch when the calendar month changes. Between fetches the last
    /// outcome is reused so the panel keeps showing it. Fault-isolated: every
    /// failure path lands in the Usage section's own "unavailable" state and
    /// never sets the snapshot's global Error flag.
    /// </summary>
    private async Task PollUsageAsync(PollSnapshot snapshot, CancellationToken ct)
    {
        DateTime localNow = DateTime.Now;
        int year = localNow.Year;
        int month = localNow.Month;

        bool due = _lastUsage is null
            || year != _usageYear || month != _usageMonth
            || DateTimeOffset.Now - _lastUsageAttempt >= TimeSpan.FromHours(1);

        if (!due)
        {
            snapshot.Usage = _lastUsage;
            return;
        }

        _lastUsageAttempt = DateTimeOffset.Now;
        _usageYear = year;
        _usageMonth = month;

        string? username = await GetUsernameAsync(ct);
        if (string.IsNullOrEmpty(username))
        {
            _lastUsage = MarkUsageUnavailable(year, month);
            snapshot.Usage = _lastUsage;
            _log.AppLog("usage: unavailable (authenticated username could not be determined)");
            return;
        }

        string url = $"{_apiBase}/users/{Uri.EscapeDataString(username)}" +
                     $"/settings/billing/usage?year={year}&month={month:00}";
        ApiResult result = await GetAsync(url, ct);

        if (result.Success && result.Status == 200)
        {
            UsageData? usage = ParseUsage(result.Body, year, month);
            if (usage is not null)
            {
                _lastUsage = usage;
                snapshot.Usage = usage;
                _log.AppLog($"usage: {year}-{month:00}, {usage.ItemCount} items, {usage.Repos.Count} repos, " +
                            $"gross {Money.Format(usage.GrossAmount)}, discount {Money.Format(usage.DiscountAmount)}, " +
                            $"net {Money.Format(usage.NetAmount)} " +
                            $"(next fetch due after {_lastUsageAttempt.AddHours(1):HH:mm})");
                return;
            }

            _lastUsage = MarkUsageUnavailable(year, month);
            _log.AppLog("usage: unavailable (payload could not be parsed)");
        }
        else if (result.Status is 403 or 404)
        {
            // Requires the 'user' token scope + billing access: "unavailable",
            // never a global failure (Dependabot philosophy).
            _lastUsage = MarkUsageUnavailable(year, month);
            _log.AppLog($"usage: unavailable (endpoint refused {result.Status}; " +
                        "the usage endpoint requires the 'user' token scope)");
        }
        else
        {
            _lastUsage = MarkUsageUnavailable(year, month);
            _log.AppLog($"usage: unavailable ({result.Error})");
        }

        snapshot.Usage = _lastUsage;
    }

    private static UsageData MarkUsageUnavailable(int year, int month) => new()
    {
        Year = year,
        Month = month,
        Unavailable = true,
        FetchedAt = DateTimeOffset.Now,
    };

    /// <summary>
    /// The authenticated user's login, fetched once per app run via GET /user
    /// and cached. The billing usage endpoint is user-scoped, so the login must
    /// be the authenticated account's own; repository owner names are not a
    /// safe substitute (an owned org repository would report the org). A
    /// test-only override (--usage-user, mirroring --api-base) replaces the
    /// lookup so the fault-isolation path can be exercised deliberately.
    /// </summary>
    private async Task<string?> GetUsernameAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_usageUserOverride)) return _usageUserOverride;
        if (!string.IsNullOrEmpty(_userLogin)) return _userLogin;

        ApiResult result = await GetAsync($"{_apiBase}/user", ct);
        if (result.Success && result.Status == 200)
        {
            using JsonDocument? doc = SafeParse(result.Body);
            string login = doc is not null ? GetStr(doc.RootElement, "login") : string.Empty;
            if (login.Length > 0)
            {
                _userLogin = login;
                return login;
            }
        }

        return null;
    }

    // --- HTTP -----------------------------------------------------------------

    private readonly record struct ApiResult(int Status, string Body, string? Error)
    {
        public bool Success => Status is 200 or 304;

        public static ApiResult Ok(int status, string body) => new(status, body, null);
        public static ApiResult Fail(int status, string error) => new(status, string.Empty, error);
    }

    private sealed record CachedBody(string Body, string ETag);

    private async Task<ApiResult> GetAsync(string url, CancellationToken ct, bool useIfModifiedSince = false)
    {
        _requestCount++;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.TryAddWithoutValidation("User-Agent", "Repotray/1.1");
        if (!string.IsNullOrEmpty(_token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        bool isNotifications = url.Contains("/notifications", StringComparison.OrdinalIgnoreCase);

        // Conditional requests: stored ETag (any endpoint) + If-Modified-Since
        // (inbox). A 304 costs no rate limit.
        if (_cache.TryGetValue(url, out CachedBody? cached))
            request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
        if (useIfModifiedSince && _lastNotificationsFetch != DateTimeOffset.MinValue)
            request.Headers.TryAddWithoutValidation(
                "If-Modified-Since",
                _lastNotificationsFetch.UtcDateTime.ToString("R", CultureInfo.InvariantCulture));

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult.Fail(0, $"network error ({ex.GetType().Name})");
        }

        using (response)
        {
            ReadRateLimitHeaders(response);

            int status = (int)response.StatusCode;

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                _notModifiedCount++;
                if (isNotifications) _lastNotificationsFetch = DateTimeOffset.Now;
                return cached is not null
                    ? ApiResult.Ok(304, cached.Body)
                    : ApiResult.Fail(304, "not modified without a cached body");
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                string body = await response.Content.ReadAsStringAsync(ct);
                string? etag = GetHeader(response, "ETag");
                if (etag is not null) _cache[url] = new CachedBody(body, etag);
                if (isNotifications)
                {
                    _lastNotificationsFetch = DateTimeOffset.Now;
                    if (int.TryParse(GetHeader(response, "X-Poll-Interval"), out int pollInterval)
                        && pollInterval > 0)
                    {
                        _notificationsPollIntervalSeconds = pollInterval;
                    }
                }

                return ApiResult.Ok(200, body);
            }

            if (status == 401)
            {
                TokenProblem = true;
                return ApiResult.Fail(401, "GitHub rejected the token (401)");
            }

            if (status == 403)
            {
                // Distinguish rate limiting (remaining == 0) from a genuine refusal.
                if (RateLimitRemaining == 0)
                    return ApiResult.Fail(403, "rate limit exceeded (403)");
                return ApiResult.Fail(403, "forbidden (403)");
            }

            if (status == 404)
                return ApiResult.Fail(404, "not found (404)");

            return ApiResult.Fail(status, $"HTTP {status}");
        }
    }

    private void ReadRateLimitHeaders(HttpResponseMessage response)
    {
        string? remaining = GetHeader(response, "X-RateLimit-Remaining");
        if (int.TryParse(remaining, out int rem))
        {
            RateLimitRemaining = rem;
            if (rem < RateLimitWarningThreshold) RateLimitWarning = true;
        }

        string? reset = GetHeader(response, "X-RateLimit-Reset");
        if (long.TryParse(reset, out long resetUnix) && resetUnix > 0)
        {
            try { RateLimitReset = DateTimeOffset.FromUnixTimeSeconds(resetUnix); }
            catch (ArgumentOutOfRangeException) { }
            catch (InvalidOperationException) { }
        }
    }

    private static string? GetHeader(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            foreach (string value in values) return value;
        }

        // Some headers (e.g. rate limit) can surface on the content headers too.
        if (response.Content.Headers.TryGetValues(name, out values))
        {
            foreach (string value in values) return value;
        }

        return null;
    }

    // --- JSON shaping (metadata only: titles, numbers, counts, timestamps, URLs) ---

    private static List<RepoInfo> ParseRepos(string body)
    {
        var repos = new List<RepoInfo>();
        using JsonDocument? doc = SafeParse(body);
        if (doc is null) return repos;

        foreach (JsonElement repo in EnumerateArray(doc.RootElement))
        {
            string name = GetStr(repo, "name");
            string owner = GetStr(repo, "owner", "login");
            if (name.Length == 0 || owner.Length == 0) continue;
            repos.Add(new RepoInfo { Owner = owner, Name = name });
        }

        return repos;
    }

    private static List<TrayItem> ParsePullRequests(string body, string repoFullName)
    {
        var items = new List<TrayItem>();
        using JsonDocument? doc = SafeParse(body);
        if (doc is null) return items;

        foreach (JsonElement pr in EnumerateArray(doc.RootElement))
        {
            items.Add(new TrayItem
            {
                Title = GetStr(pr, "title"),
                Repo = repoFullName,
                Url = GetStr(pr, "html_url"),
                Timestamp = GetDate(pr, "updated_at", "created_at"),
                Number = GetInt(pr, "number"),
            });
        }

        return items;
    }

    private static List<TrayItem> ParseIssues(string body, string repoFullName)
    {
        var items = new List<TrayItem>();
        using JsonDocument? doc = SafeParse(body);
        if (doc is null) return items;

        foreach (JsonElement issue in EnumerateArray(doc.RootElement))
        {
            // The issues endpoint includes pull requests: skip every item that
            // carries a "pull_request" key.
            if (issue.TryGetProperty("pull_request", out _)) continue;

            items.Add(new TrayItem
            {
                Title = GetStr(issue, "title"),
                Repo = repoFullName,
                Url = GetStr(issue, "html_url"),
                Timestamp = GetDate(issue, "updated_at", "created_at"),
                Number = GetInt(issue, "number"),
            });
        }

        return items;
    }

    private static List<TrayItem> ParseAlerts(string body, string repoFullName)
    {
        var items = new List<TrayItem>();
        using JsonDocument? doc = SafeParse(body);
        if (doc is null) return items;

        foreach (JsonElement alert in EnumerateArray(doc.RootElement))
        {
            int number = GetInt(alert, "number");
            string title = GetStr(alert, "security_advisory", "summary");
            if (title.Length == 0) title = number > 0 ? $"Dependabot alert #{number}" : "Dependabot alert";

            items.Add(new TrayItem
            {
                Title = title,
                Repo = repoFullName,
                Url = GetStr(alert, "html_url"),
                Timestamp = GetDate(alert, "created_at", "updated_at"),
                Number = number,
            });
        }

        return items;
    }

    private static List<TrayItem> ParseNotifications(string body)
    {
        var items = new List<TrayItem>();
        using JsonDocument? doc = SafeParse(body);
        if (doc is null) return items;

        foreach (JsonElement notification in EnumerateArray(doc.RootElement))
        {
            string repoFullName = GetStr(notification, "repository", "name");
            string title = GetStr(notification, "subject", "title");
            if (title.Length == 0) title = "Notification";

            items.Add(new TrayItem
            {
                Title = title,
                Repo = repoFullName,
                Url = ResolveNotificationUrl(notification, repoFullName),
                Timestamp = GetDate(notification, "updated_at", "last_read_at"),
                Number = 0,
            });
        }

        return items;
    }

    /// <summary>
    /// Shapes the detailed usage payload into monthly totals (sum over all
    /// items) + per-repository gross totals (grouped by repositoryName, sorted
    /// descending, ties by name). Items without a repository name still count
    /// toward the totals but form no repo row. Returns null when the payload
    /// cannot be parsed (treated as "unavailable", never as a global error);
    /// a valid payload with zero items yields ItemCount = 0.
    /// </summary>
    private static UsageData? ParseUsage(string body, int year, int month)
    {
        using JsonDocument? doc = SafeParse(body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;

        var usage = new UsageData
        {
            Year = year,
            Month = month,
            FetchedAt = DateTimeOffset.Now,
        };

        decimal gross = 0m, discount = 0m, net = 0m;
        var perRepo = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        int itemCount = 0;

        if (doc.RootElement.TryGetProperty("usageItems", out JsonElement items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                decimal itemGross = GetDecimal(item, "grossAmount");
                gross += itemGross;
                discount += GetDecimal(item, "discountAmount");
                net += GetDecimal(item, "netAmount");
                itemCount++;

                string repoName = GetStr(item, "repositoryName");
                if (repoName.Length > 0)
                    perRepo[repoName] = perRepo.GetValueOrDefault(repoName) + itemGross;
            }
        }

        usage.GrossAmount = gross;
        usage.DiscountAmount = discount;
        usage.NetAmount = net;
        usage.ItemCount = itemCount;
        usage.Repos = perRepo
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new UsageRepo { Name = pair.Key, GrossAmount = pair.Value })
            .ToList();

        return usage;
    }

    /// <summary>
    /// Maps a notification's API subject URL to a github.com page. The notification
    /// payload carries no html_url, so the known subject types are translated and
    /// everything else falls back to the repository page (or the notifications inbox).
    /// </summary>
    private static string ResolveNotificationUrl(JsonElement notification, string repoFullName)
    {
        string fallback = repoFullName.Length > 0
            ? $"https://github.com/{repoFullName}"
            : "https://github.com/notifications";

        string type = GetStr(notification, "subject", "type");
        string apiUrl = GetStr(notification, "subject", "url");
        if (apiUrl.Length == 0) return fallback;

        // Expected shape: https://api.github.com/repos/{owner}/{repo}/{resource}/{id}
        const string reposMarker = "/repos/";
        int marker = apiUrl.IndexOf(reposMarker, StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return fallback;

        string[] parts = apiUrl[(marker + reposMarker.Length)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return fallback;

        string owner = parts[0];
        string repo = parts[1];
        string repoPage = $"https://github.com/{owner}/{repo}";
        string resource = parts[2];

        return type switch
        {
            "PullRequest" when parts.Length >= 4 => $"{repoPage}/pull/{parts[3]}",
            "Issue" when parts.Length >= 4 => $"{repoPage}/issues/{parts[3]}",
            "Commit" when parts.Length >= 4 => $"{repoPage}/commit/{parts[3]}",
            "Release" => $"{repoPage}/releases",
            _ => repoPage,
        };
    }

    // --- small JSON helpers ---------------------------------------------------

    private static JsonDocument? SafeParse(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<JsonElement> EnumerateArray(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
                yield return item;
        }
    }

    private static string GetStr(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

    private static string GetStr(JsonElement element, string name, string nestedName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement nested)
            ? GetStr(nested, nestedName)
            : string.Empty;

    private static int GetInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result)
                ? result
                : 0;

    private static decimal GetDecimal(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal result)
                ? result
                : 0m;

    private static DateTimeOffset GetDate(JsonElement element, params string[] names)
    {
        foreach (string name in names)
        {
            if (element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(name, out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                       DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed))
            {
                return parsed.ToLocalTime();
            }
        }

        return DateTimeOffset.MinValue;
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
using System.Runtime.InteropServices;
using System.Text;

namespace KrakenSaten.Repotray;

/// <summary>
/// Headless verification of the full API client and data shaping. It exercises
/// the token path, one live poll cycle, the read-only guard, the issues/pull-request
/// filter, the billing-usage shaping and the offline cache round-trip. It prints
/// per-section counts and exits 0 on success / non-zero on failure. No UI is created.
///
/// Run:  Repotray.exe --self-test [--api-base &lt;url&gt;] [--usage-user &lt;login&gt;]
///
/// A WinExe has no console: output is attached/allocated for interactive runs and
/// ALWAYS written to a temp file, which is the reliable channel.
/// </summary>
public static class SelfTest
{
    private static int _failures;
    private static readonly StringBuilder Report = new();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    public static int Run(string[] args)
    {
        bool allocated = !AttachConsole(-1);
        if (allocated) AllocConsole();

        string apiBase = CliOptions.GetApiBase(args);

        Report.AppendLine("Repotray self-test");
        Report.AppendLine($"api base:  {apiBase}");
        Report.AppendLine($"time:      {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Report.AppendLine();

        // --- read-only guard -------------------------------------------------

        Check("read-only guard rejects a non-GET request", () =>
        {
            using var handler = new ReadOnlyGuardHandler(new HttpClientHandler());
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
            Exception? caught = null;
            try
            {
                client.SendAsync(request).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            bool blocked = caught is InvalidOperationException
                || caught?.InnerException is InvalidOperationException;
            Assert(blocked, $"POST was blocked by the guard ({caught?.GetType().Name ?? "no exception"})");
        });

        // --- token + live poll cycle ------------------------------------------

        using var logger = new AppLogger();
        using var client = new GitHubClient(logger, apiBase, CliOptions.GetUsageUser(args));

        Check("token path: 'gh auth token' succeeds", () =>
        {
            Assert(client.AcquireToken(), "token acquired (value never logged)");
        });

        PollSnapshot snapshot = new();
        Report.AppendLine("[check] poll cycle completes and discovers repositories");
        try
        {
            snapshot = client.PollAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(snapshot.Repos.Count > 0, $"repos discovered: {snapshot.Repos.Count}");
        }
        catch (Exception ex)
        {
            _failures++;
            Report.AppendLine($"    EXCEPTION: {ex.GetType().Name}: {ex.Message}");
        }

        Report.AppendLine("Per-section counts:");
        Report.AppendLine($"  repos discovered   : {snapshot.Repos.Count}");
        Report.AppendLine($"  open pull requests : {snapshot.PullRequests.Count}");
        Report.AppendLine($"  open issues        : {snapshot.Issues.Count}");
        Report.AppendLine($"  notifications      : {snapshot.Notifications.Count}");
        Report.AppendLine($"  dependabot alerts  : {snapshot.DependabotAlerts.Count}");
        Report.AppendLine($"  usage items        : {UsageSummaryLine(snapshot.Usage)}");
        Report.AppendLine($"  rate limit left    : {snapshot.RateLimitRemaining?.ToString() ?? "n/a"}");
        Report.AppendLine($"  requests / 304s    : {snapshot.RequestCount} / {snapshot.NotModifiedCount}");
        if (!string.IsNullOrEmpty(snapshot.Error))
            Report.AppendLine($"  error              : {snapshot.Error}");
        Report.AppendLine();

        // --- data shaping ------------------------------------------------------

        Check("issues exclude pull requests (no PR/issue number collision)", () =>
        {
            var prNumbers = new HashSet<(string Repo, int Number)>();
            foreach (TrayItem pr in snapshot.PullRequests)
                if (pr.Number > 0) prNumbers.Add((pr.Repo, pr.Number));

            int collisions = 0;
            foreach (TrayItem issue in snapshot.Issues)
                if (issue.Number > 0 && prNumbers.Contains((issue.Repo, issue.Number)))
                    collisions++;

            Assert(collisions == 0, $"no pull_request items leaked into issues (collisions: {collisions})");
        });

        Check("every item has a title and an http(s) URL", () =>
        {
            List<TrayItem> all = new();
            all.AddRange(snapshot.PullRequests);
            all.AddRange(snapshot.Issues);
            all.AddRange(snapshot.Notifications);
            all.AddRange(snapshot.DependabotAlerts);

            int badTitle = all.Count(i => string.IsNullOrEmpty(i.Title));
            int badUrl = all.Count(i => !i.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase));
            Assert(badTitle == 0, $"all items have titles (missing: {badTitle})");
            Assert(badUrl == 0, $"all items have http(s) URLs (missing: {badUrl})");
        });

        Check("dependabot 403/404 are treated as 'no data', not failures", () =>
        {
            // A handled 403/404 never reaches snapshot.Error; a genuine token
            // problem or unhandled failure would.
            bool dependabotAsError = snapshot.Error?.Contains("dependabot", StringComparison.OrdinalIgnoreCase) == true;
            Assert(!dependabotAsError, "no dependabot 403/404 surfaced as an error");
        });

        // --- billing usage ------------------------------------------------------

        Check("billing usage: fetched, or gracefully unavailable", () =>
        {
            UsageData? usage = snapshot.Usage;
            if (usage is null)
            {
                Assert(false, "usage data present after the poll cycle");
                return;
            }

            if (usage.Unavailable)
            {
                // Dependabot philosophy: a refused/unparseable usage endpoint is
                // "unavailable", never a failure — the exit code stays 0.
                Report.AppendLine("    usage unavailable (endpoint refused or payload unparseable) — not a failure");
                return;
            }

            Report.AppendLine($"    month:        {usage.Year}-{usage.Month:00}");
            Report.AppendLine($"    usage items:  {usage.ItemCount}");
            Report.AppendLine($"    repos:        {usage.Repos.Count}");
            Report.AppendLine($"    gross:        {Money.Format(usage.GrossAmount)}");
            Report.AppendLine($"    discount:     {Money.Format(usage.DiscountAmount)}");
            Report.AppendLine($"    net:          {Money.Format(usage.NetAmount)}");
            if (usage.Repos.Count > 0)
            {
                UsageRepo top = usage.Repos[0];
                Report.AppendLine($"    top repo:     {top.Name} ({Money.Format(top.GrossAmount)})");
            }

            // Shape assertions: sorted descending; positive gross when items exist.
            bool sorted = true;
            for (int i = 1; i < usage.Repos.Count; i++)
            {
                if (usage.Repos[i].GrossAmount > usage.Repos[i - 1].GrossAmount)
                {
                    sorted = false;
                    break;
                }
            }
            Assert(sorted, "per-repo list sorted by gross amount descending");

            if (usage.ItemCount > 0)
                Assert(usage.GrossAmount > 0m, "monthly gross total is positive when usage items exist");
        });

        // --- offline cache round-trip ------------------------------------------

        Check("offline cache round-trip preserves counts", () =>
        {
            string tempPath = Path.Combine(Path.GetTempPath(), $"repotray-selftest-{Guid.NewGuid():N}.json");
            try
            {
                CacheStore.Save(snapshot, tempPath);
                PollSnapshot? loaded = CacheStore.Load(tempPath);
                Assert(loaded is not null, "cache reloaded");
                if (loaded is null) return;
                Assert(loaded.PullRequests.Count == snapshot.PullRequests.Count, "PR count preserved");
                Assert(loaded.Issues.Count == snapshot.Issues.Count, "issue count preserved");
                Assert(loaded.Notifications.Count == snapshot.Notifications.Count, "notification count preserved");
                Assert(loaded.DependabotAlerts.Count == snapshot.DependabotAlerts.Count, "alert count preserved");
            }
            finally
            {
                try { File.Delete(tempPath); } catch { }
            }
        });

        // --- summary -----------------------------------------------------------

        Report.AppendLine(new string('-', 60));
        Report.AppendLine(_failures == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({_failures} failure(s))");

        string output = Report.ToString();
        try { Console.Write(output); } catch { /* no console available */ }
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "repotray-selftest.log"), output);
        }
        catch
        {
            // best-effort
        }

        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string name, Action action)
    {
        Report.AppendLine($"[check] {name}");
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _failures++;
            Report.AppendLine($"    EXCEPTION: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (condition)
        {
            Report.AppendLine($"    ok: {message}");
        }
        else
        {
            _failures++;
            Report.AppendLine($"    FAIL: {message}");
        }
    }

    /// <summary>One-line usage status for the per-section counts block.</summary>
    private static string UsageSummaryLine(UsageData? usage) => usage switch
    {
        null => "not fetched",
        { Unavailable: true } => "unavailable",
        _ => $"{usage.ItemCount} items / {usage.Repos.Count} repos / gross {Money.Format(usage.GrossAmount)}",
    };
}
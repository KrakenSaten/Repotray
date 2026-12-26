using System.Runtime.InteropServices;
using System.Text;

namespace KrakenSaten.GitHubTray;

/// <summary>
/// Headless verification of the full API client and data shaping. It exercises
/// the token path, one live poll cycle, the read-only guard, the issues/pull-request
/// filter and the offline cache round-trip. It prints per-section counts and exits
/// 0 on success / non-zero on failure. No UI is created.
///
/// Run:  GitHubTray.exe --self-test [--api-base &lt;url&gt;]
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

        Report.AppendLine("GitHub Tray self-test");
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
        using var client = new GitHubClient(logger, apiBase);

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

        // --- offline cache round-trip ------------------------------------------

        Check("offline cache round-trip preserves counts", () =>
        {
            string tempPath = Path.Combine(Path.GetTempPath(), $"github-tray-selftest-{Guid.NewGuid():N}.json");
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
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "github-tray-selftest.log"), output);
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
}
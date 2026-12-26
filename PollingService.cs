namespace KrakenSaten.GitHubTray;

/// <summary>
/// Background polling loop. Runs <see cref="GitHubClient.PollAsync"/> on a task
/// at the configured interval (never blocks the UI thread), raises
/// <see cref="SnapshotReady"/> on the thread pool for the controller to marshal,
/// and supports an immediate "Refresh now" that interrupts the current wait.
/// Cycles never overlap: a refresh requested mid-poll simply triggers the next
/// cycle once the current one finishes.
/// </summary>
public sealed class PollingService : IDisposable
{
    private readonly GitHubClient _client;
    private readonly AppLogger _log;
    private readonly SemaphoreSlim _refreshSignal = new(0, int.MaxValue);

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _intervalSeconds = 180;
    private bool _disposed;

    /// <summary>Raised on a thread-pool thread after each completed cycle.</summary>
    public event Action<PollSnapshot>? SnapshotReady;

    public int IntervalSeconds
    {
        get => _intervalSeconds;
        set => _intervalSeconds = Math.Clamp(value, AppSettings.MinIntervalSeconds, AppSettings.MaxIntervalSeconds);
    }

    public PollingService(GitHubClient client, AppLogger log)
    {
        _client = client;
        _log = log;
    }

    public void Start()
    {
        if (_disposed || _cts is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _loop?.Wait(2000); } catch { }
    }

    /// <summary>Requests an immediate poll cycle (interrupts the current wait).</summary>
    public void RefreshNow()
    {
        try { _refreshSignal.Release(); }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Applies a new interval and re-waits with it right away.</summary>
    public void SetInterval(int seconds)
    {
        IntervalSeconds = seconds;
        RefreshNow();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Poll immediately on start so the panel is never empty for a whole
            // interval, then wait for the next cycle or a RefreshNow signal.
            await PollOnceAsync(ct);
            if (ct.IsCancellationRequested) break;

            TimeSpan wait = TimeSpan.FromSeconds(IntervalSeconds);

            // Rate-limit backoff: when very few requests remain, wait until the
            // reset instead of hammering the API.
            if (_client.RateLimitRemaining is int remaining && remaining < 100
                && _client.RateLimitReset is DateTimeOffset reset)
            {
                TimeSpan untilReset = reset - DateTimeOffset.Now;
                if (untilReset > TimeSpan.Zero && untilReset < TimeSpan.FromMinutes(20))
                {
                    _log.AppLog($"rate limit low ({remaining} remaining); backing off until {reset:HH:mm:ss}");
                    wait = untilReset;
                }
            }

            try
            {
                bool signaled = await _refreshSignal.WaitAsync(wait, ct);
                if (signaled) DrainSignals(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void DrainSignals(CancellationToken ct)
    {
        // Consume any extra refresh signals so a burst of clicks does not queue
        // repeated polls.
        while (_refreshSignal.CurrentCount > 0)
        {
            try
            {
                if (! _refreshSignal.Wait(0, ct)) break;
            }
            catch
            {
                break;
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        try
        {
            PollSnapshot snapshot = await _client.PollAsync(ct);
            SnapshotReady?.Invoke(snapshot);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _log.AppLog($"poll cycle failed: {ex.GetType().Name}: {ex.Message}");
            // Surface an error snapshot so the panel shows cached data + indicator.
            SnapshotReady?.Invoke(new PollSnapshot
            {
                FetchedAt = DateTimeOffset.Now,
                Error = $"Polling failed ({ex.GetType().Name}). Showing last known data.",
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _refreshSignal.Dispose();
    }
}
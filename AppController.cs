using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace KrakenSaten.Repotray;

/// <summary>
/// Wires everything together: tray icon, right-click menu, flyout panel, polling
/// loop, settings, autostart and logging. Polling runs on a background task; every
/// UI update is marshalled onto the UI thread via the hidden <see cref="UiMarshalWindow"/>.
/// </summary>
public sealed class AppController : IDisposable
{
    private readonly AppSettings _settings;
    private readonly AppLogger _logger;
    private readonly GitHubClient _client;
    private readonly PollingService _polling;
    private readonly UiMarshalWindow _marshalWindow;

    private NotifyIcon? _tray;
    private PanelForm? _panel;
    private SettingsForm? _settingsForm;
    private ContextMenuStrip? _menu;
    private ToolStripMenuItem? _startWithWindowsItem;
    private System.Windows.Forms.Timer? _hideTimer;

    private PollSnapshot _snapshot = new();
    private (int Total, bool TokenProblem, bool RateLimitWarning)? _iconKey;
    private bool _disposed;

    public AppController(string apiBase, string? usageUserOverride = null)
    {
        // Both migrations must run before anything reads the app-data paths
        // (settings, logger) or the autostart state (tray checkmark).
        IReadOnlyList<string> migrationNotes = AppPaths.MigrateLegacyData();
        bool autostartMigrated = StartupManager.MigrateLegacyValue();

        _settings = AppSettings.Load();
        _logger = new AppLogger();

        foreach (string note in migrationNotes)
            _logger.AppLog($"app-data migration: {note}");
        if (autostartMigrated)
            _logger.AppLog("autostart: Run value migrated from the pre-rename name (state preserved)");

        _client = new GitHubClient(_logger, apiBase, usageUserOverride);
        _polling = new PollingService(_client, _logger);
        _polling.IntervalSeconds = _settings.PollIntervalSeconds;
        _marshalWindow = new UiMarshalWindow();
    }

    public void Run()
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
        _logger.AppLog($"Repotray {version} starting (pid {Environment.ProcessId}, " +
                       $"arch {RuntimeInformation.OSArchitecture}, .NET {Environment.Version}, " +
                       $"api {_client.ApiBase})");

        // Exception mode is already CatchException (set in Program.Main before any
        // Control existed); attach the handlers here.
        Application.ThreadException += (_, e) => _logger.AppLog($"UI thread exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => _logger.AppLog($"fatal exception: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _logger.AppLog($"unobserved task exception: {e.Exception}");
            e.SetObserved();
        };

        _polling.SnapshotReady += OnSnapshotReady;

        BuildTray();

        _panel = new PanelForm();
        _panel.ItemClicked += OpenUrl;
        _panel.Deactivate += (_, _) => SchedulePanelHide(); // click-away (and browser focus) closes the flyout

        // Show the cached snapshot immediately so the panel is never empty on a
        // cold start; the first poll cycle refreshes it seconds later.
        PollSnapshot? cached = CacheStore.Load();
        if (cached is not null)
        {
            _snapshot = cached;
            _logger.AppLog($"loaded cached snapshot from {_snapshot.FetchedAt:yyyy-MM-dd HH:mm:ss}");
        }

        _hideTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (_panel is { Visible: true } && !_panel.Focused) _panel.Hide();
        };

        UpdateTrayIcon();
        UpdateTrayTooltip();

        Application.ApplicationExit += (_, _) => Dispose();
        _polling.Start();

        Application.Run(); // message loop; the tray icon keeps the app alive
    }

    // --- tray ---------------------------------------------------------------

    private void BuildTray()
    {
        _menu = new ContextMenuStrip { BackColor = Theme.Panel, ForeColor = Theme.Text };

        var refreshItem = new ToolStripMenuItem("Refresh now");
        var settingsItem = new ToolStripMenuItem("Settings…");
        _startWithWindowsItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = StartupManager.IsEnabled(),
        };
        var exitItem = new ToolStripMenuItem("Exit");

        refreshItem.Click += (_, _) => RefreshNow();
        settingsItem.Click += (_, _) => ShowSettings();
        _startWithWindowsItem.Click += (_, _) => ToggleStartWithWindows();
        exitItem.Click += (_, _) => ExitApp();

        _menu.Items.AddRange(new ToolStripItem[]
        {
            refreshItem, settingsItem, _startWithWindowsItem, new ToolStripSeparator(), exitItem,
        });

        _tray = new NotifyIcon
        {
            Icon = TrayIconFactory.Create(0, false, false),
            Text = "Repotray",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) TogglePanel();
        };
    }

    private void TogglePanel()
    {
        if (_panel is null) return;

        if (_panel.Visible)
        {
            _hideTimer?.Stop();
            _panel.Hide();
        }
        else
        {
            ShowPanel();
        }
    }

    private void ShowPanel()
    {
        if (_panel is null) return;
        _hideTimer?.Stop();
        _panel.PrepareForShow();
        if (!_panel.Visible) _panel.Show();
        _panel.Activate();
    }

    private void SchedulePanelHide()
    {
        _hideTimer?.Start();
    }

    private void UpdateTrayIcon()
    {
        if (_tray is null) return;
        var key = (_snapshot.TotalCount, _snapshot.TokenProblem, _snapshot.RateLimitWarning);
        if (_iconKey == key) return; // redraw only when the badge state changes
        _iconKey = key;
        _tray.Icon = TrayIconFactory.Create(key.TotalCount, key.TokenProblem, key.RateLimitWarning);
    }

    private void UpdateTrayTooltip()
    {
        if (_tray is null) return;

        string line1 = $"PR {_snapshot.PullRequests.Count} · Issues {_snapshot.Issues.Count} · " +
                       $"Inbox {_snapshot.Notifications.Count} · Alerts {_snapshot.DependabotAlerts.Count}";
        string tip = $"Repotray\n{line1}";

        if (_snapshot.TokenProblem)
            tip += "\nToken problem — run 'gh auth login'";
        else if (!string.IsNullOrEmpty(_snapshot.Error))
            tip += "\nOffline or error — showing last known data";
        else if (_snapshot.RateLimitWarning)
            tip += "\nRate limit low — backing off";

        _tray.Text = Truncate(tip, 127);
    }

    // --- polling pipeline (background task -> UI thread) ----------------------

    private void OnSnapshotReady(PollSnapshot snapshot)
    {
        SafeUiInvoke(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(PollSnapshot snapshot)
    {
        // Keep last-good data: a failed cycle (empty lists + error) must not wipe
        // the cached items the panel is showing.
        if (snapshot.TotalCount == 0 && !string.IsNullOrEmpty(snapshot.Error)
            && _snapshot.TotalCount > 0)
        {
            // Preserve the previous items, but surface the new error/state.
            snapshot.PullRequests = _snapshot.PullRequests;
            snapshot.Issues = _snapshot.Issues;
            snapshot.Notifications = _snapshot.Notifications;
            snapshot.DependabotAlerts = _snapshot.DependabotAlerts;
            snapshot.Repos = _snapshot.Repos.Count > 0 ? _snapshot.Repos : snapshot.Repos;
            snapshot.Usage ??= _snapshot.Usage; // keep last-good usage across a failed cycle
        }

        _snapshot = snapshot;
        CacheStore.Save(snapshot); // keep the offline cache current

        _panel?.UpdateSnapshot(snapshot);
        UpdateTrayIcon();
        UpdateTrayTooltip();
    }

    // --- user actions ----------------------------------------------------------

    private void RefreshNow()
    {
        _logger.AppLog("refresh requested from the tray menu");
        _polling.RefreshNow();
    }

    private void OpenUrl(string url)
    {
        _logger.AppLog($"opening item in the default browser: {url}");
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.AppLog($"open URL failed: {ex.Message}");
        }
    }

    private void ToggleStartWithWindows()
    {
        bool enabled = _startWithWindowsItem?.Checked ?? false;
        bool ok = StartupManager.SetEnabled(enabled);
        _settings.StartWithWindows = enabled;
        _settings.Save();
        _logger.AppLog($"start-with-Windows { (enabled ? "enabled" : "disabled") } ({(ok ? "ok" : "FAILED")})");
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }

        _settingsForm = new SettingsForm(CloneSettings(_settings), OpenLogs)
        {
            StartPosition = FormStartPosition.CenterScreen,
        };
        _settingsForm.SettingsSaved += ApplySettings;
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
    }

    private void ApplySettings(AppSettings newSettings)
    {
        bool startupChanged = newSettings.StartWithWindows != _settings.StartWithWindows;
        bool intervalChanged = newSettings.PollIntervalSeconds != _settings.PollIntervalSeconds;

        _settings.PollIntervalSeconds = newSettings.PollIntervalSeconds;
        _settings.StartWithWindows = newSettings.StartWithWindows;
        _settings.Save();

        if (intervalChanged)
        {
            _polling.SetInterval(_settings.PollIntervalSeconds);
            _logger.AppLog($"polling interval set to {_settings.PollIntervalSeconds} s");
        }

        if (startupChanged)
        {
            bool ok = StartupManager.SetEnabled(_settings.StartWithWindows);
            _logger.AppLog($"start-with-Windows { (_settings.StartWithWindows ? "enabled" : "disabled") } " +
                           $"({(ok ? "ok" : "FAILED")})");
        }

        if (_startWithWindowsItem is not null)
            _startWithWindowsItem.Checked = StartupManager.IsEnabled();
    }

    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(_logger.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_logger.LogDirectory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.AppLog($"open logs failed: {ex.Message}");
        }
    }

    private void ExitApp()
    {
        _logger.AppLog("exit requested");
        Application.Exit();
    }

    // --- marshalling / shutdown ---------------------------------------------------

    private void SafeUiInvoke(Action action)
    {
        try
        {
            if (_marshalWindow.IsHandleCreated && !_marshalWindow.IsDisposed)
                _marshalWindow.BeginInvoke(action);
            else
                action(); // UI window not ready yet (early startup): run inline
        }
        catch
        {
            // UI thread is shutting down
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        PollIntervalSeconds = s.PollIntervalSeconds,
        StartWithWindows = s.StartWithWindows,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _hideTimer?.Stop(); } catch { }
        _polling.Dispose();
        _tray?.Dispose();
        TrayIconFactory.DestroyCurrent();
        try { _marshalWindow.DisposeWindow(); } catch { }
        _panel?.Dispose();
        _client.Dispose();
        _logger.AppLog("shutdown complete");
        _logger.Dispose();
    }
}
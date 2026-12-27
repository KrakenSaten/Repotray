# GitHub Tray

A lightweight Windows system-tray widget for GitHub. It watches every repository
you own and surfaces, in one small flyout panel:

- **Pull requests** — all open PRs across your repos
- **Issues** — all open issues (pull requests filtered out)
- **Inbox** — your GitHub notifications
- **Dependabot** — open security alerts

Click any item to open it on github.com in your default browser.

![GitHub Tray panel](docs/screenshots/panel.png)

*The panel shows four sections (Pull requests, Issues, Inbox, Dependabot), each
with a count and a scrollable list of items. The tray icon carries a badge with
the total open-item count. Item text is blurred in this screenshot.*

## Features

- **One icon, four sections.** A tray icon with a badge count and a tooltip
  breakdown (`PR 3 · Issues 5 · Inbox 2 · Alerts 0`). Left-click opens the
  flyout; right-click offers *Refresh now*, *Settings…*, *Start with Windows*
  and *Exit*.
- **Live across all your repos.** Repositories are discovered from the API on
  every poll cycle — nothing is hardcoded.
- **Click to open.** Clicking a row opens the pull request, issue, notification
  or Dependabot alert on github.com.
- **Works offline.** The last good data is cached on disk, so the panel keeps
  working when the network or the API is unavailable, with a subtle
  "last updated" / error indicator.
- **Rate-limit friendly.** Conditional requests (ETag / `If-Modified-Since`)
  mean unchanged data costs no API rate limit, and the app backs off when the
  remaining quota gets low.
- **Read-only by design.** Every HTTP call is a `GET`; the app never writes to
  GitHub (no marking notifications read, no commenting, no closing).

## Requirements

- **Windows** (built and tested on Windows 11 ARM64; any supported Windows
  architecture works with the matching .NET runtime).
- **.NET 10 SDK** — only to build from source. The published build is
  self-contained and needs no separate runtime.
- **[GitHub CLI (`gh`)](https://cli.github.com), authenticated** — the app
  obtains its API token by running `gh auth token` once at startup. Sign in with
  `gh auth login`. The token is never stored or logged by this app.

## Build and run

From the repository root:

```powershell
# Development build
dotnet build -c Release

# Self-contained win-arm64 Release publish (output in publish/)
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Run the published executable:

```powershell
.\publish\GitHubTray.exe
```

On first launch the tray icon appears; the panel fills in after the first poll
cycle (a few seconds). Use the right-click menu → *Settings…* to change the
polling interval (60–900 seconds) and to enable *Start with Windows*.

## Self-test

The executable includes a headless verification mode that exercises the full API
client and data shaping against the live GitHub API:

```powershell
.\publish\GitHubTray.exe --self-test
```

It prints per-section counts (repositories, pull requests, issues, notifications,
Dependabot alerts), validates the token path, asserts the read-only guard and the
issues/pull-request filter, and exits `0` on success / non-zero on failure.

## Development notes

- `--api-base <url>` overrides the API endpoint (default
  `https://api.github.com`). It exists **only** for offline/simulation testing
  (for example pointing at an unreachable address to verify the cached-data
  fallback). Do not use it in normal operation.
- The app is a single-project WinForms application targeting `net10.0-windows`
  with **zero external NuGet packages** — only in-box `System.Net.Http` and
  `System.Text.Json`.
- Logs (`app.log`), settings (`settings.json`) and the offline cache
  (`cache.json`) live under `%LOCALAPPDATA%\GitHubTray`.

## Privacy

- **Read-only API access.** The app issues only `GET` requests to the GitHub
  REST API. It never modifies anything on GitHub.
- **No repository content.** Only item metadata is read: titles, numbers,
  counts, timestamps and URLs. No code, no diffs, no file contents.
- **Token never stored.** The token is obtained in memory via `gh auth token`
  at startup. It is never written to disk, never logged, and masked in error
  output. The app keeps no token file of its own.
- **No telemetry.** No analytics, no external services, no AI services. The only
  network endpoint contacted is the GitHub API.

## Support

Questions or problems? Open an [issue](https://github.com/KrakenSaten/github-tray/issues)
or email a26667116@gmail.com

This project is not affiliated with or endorsed by GitHub.

## License

MIT License — see [LICENSE](LICENSE).

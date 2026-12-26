using System.Text;

namespace KrakenSaten.GitHubTray;

/// <summary>
/// Local-only diagnostics log: a rotating <c>app.log</c> under
/// %LOCALAPPDATA%\GitHubTray\logs. No uploads, no analytics, no network —
/// everything stays on this machine. The log never contains the GitHub token.
/// </summary>
public sealed class AppLogger : IDisposable
{
    public string LogDirectory { get; }

    private const long MaxAppLogBytes = 512 * 1024;

    private readonly object _lock = new();
    private bool _disposed;

    public AppLogger(string subdirectory = "logs")
    {
        LogDirectory = Path.Combine(AppPaths.BaseDirectory, subdirectory);
        Directory.CreateDirectory(LogDirectory);
    }

    /// <summary>Diagnostics line (lifecycle, poll cycles, errors, user actions).</summary>
    public void AppLog(string message)
    {
        lock (_lock)
        {
            if (_disposed) return;
            string path = Path.Combine(LogDirectory, "app.log");
            try
            {
                if (SafeLength(path) > MaxAppLogBytes)
                {
                    string rotated = Path.Combine(LogDirectory, "app-001.log");
                    try
                    {
                        if (File.Exists(rotated)) File.Delete(rotated);
                        if (File.Exists(path)) File.Move(path, rotated, overwrite: true);
                    }
                    catch
                    {
                        // continue without rotation
                    }
                }

                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // best-effort logging
            }
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
        }
    }
}
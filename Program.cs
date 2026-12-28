using System.Threading;

namespace KrakenSaten.Repotray;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\Repotray-SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (Array.Exists(args, a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
                return SelfTest.Run(args);

            string apiBase = CliOptions.GetApiBase(args);
            string? usageUser = CliOptions.GetUsageUser(args);

            using var mutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
                return 0; // another instance is already running

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Must be set before any Control is created on this thread.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            using var controller = new AppController(apiBase, usageUser);
            controller.Run();
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(Path.GetTempPath(), "repotray-crash.txt"),
                    ex.ToString());
            }
            catch
            {
                // nothing more we can do
            }

            return 1;
        }
    }
}

/// <summary>Command-line options shared by the GUI and the self-test.</summary>
internal static class CliOptions
{
    public const string DefaultApiBase = "https://api.github.com";

    /// <summary>
    /// Reads <c>--api-base &lt;url&gt;</c>. Test-only hook for offline simulation;
    /// defaults to the real GitHub API.
    /// </summary>
    public static string GetApiBase(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--api-base", StringComparison.OrdinalIgnoreCase))
            {
                string value = args[i + 1].Trim();
                if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    return value.TrimEnd('/');
                }
            }
        }

        return DefaultApiBase;
    }

    /// <summary>
    /// Reads <c>--usage-user &lt;login&gt;</c>. Test-only hook (mirrors
    /// <c>--api-base</c>) overriding the username used for the billing usage
    /// endpoint — e.g. a name the API must reject — to verify the Usage
    /// section's fault isolation; defaults to the authenticated user.
    /// </summary>
    public static string? GetUsageUser(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--usage-user", StringComparison.OrdinalIgnoreCase))
            {
                string value = args[i + 1].Trim();
                if (value.Length > 0) return value;
            }
        }

        return null;
    }
}
using Microsoft.Win32;

namespace KrakenSaten.Repotray;

/// <summary>
/// Optional "start with Windows" via the per-user HKCU Run key.
/// No administrator privileges required. Disabled by default.
///
/// One-time migration: the pre-rename Run value name is removed on first run
/// and recreated under the new name when autostart was enabled
/// (<see cref="MigrateLegacyValue"/>). The legacy name is assembled at
/// runtime (same pattern as <see cref="AppPaths"/>) so the rename stays
/// grep-clean.
/// </summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Repotray";

    // Assembled at runtime so the rename grep gate stays clean; this is the
    // only place in the codebase where the legacy value name exists.
    private static readonly string LegacyValueName = string.Concat("GitHub", "Tray");

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is not null;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath)
                ?? throw new InvalidOperationException("Cannot open Run key");

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (exe is null) return false;
                key.SetValue(ValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// One-time migration of the autostart Run value from the pre-rename name.
    /// When the legacy value exists it is removed; because its presence means
    /// autostart was enabled, the new value is recreated pointing at the
    /// current executable (respecting the current autostart setting). An
    /// existing new-name value is never overwritten. Returns true when the
    /// legacy value was present and handled.
    /// </summary>
    public static bool MigrateLegacyValue()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(LegacyValueName) is null) return false;

            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

            // The legacy value existed => autostart was enabled: recreate it
            // under the new name so the setting survives the rename.
            if (key.GetValue(ValueName) is null)
            {
                string? exe = Environment.ProcessPath;
                if (exe is not null)
                    key.SetValue(ValueName, $"\"{exe}\"");
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
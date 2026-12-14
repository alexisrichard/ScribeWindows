using Microsoft.Win32;
using Scribe.Core;

namespace Scribe.Capture;

/// <summary>
/// Start at login, through the per-user Run key. No administrator right is necessary.
/// Registration happens once, on the first run, and a marker file records it. If the user
/// turns it off later (menu, or Settings > Apps > Startup), the app never turns it on again.
/// An autostart that the user cannot see or turn off is a consent problem (D-22).
/// </summary>
internal static class LoginItem
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Scribe";
    // Settings > Apps > Startup does not delete the Run value. It writes a flag here instead:
    // the first byte is even when the entry is on, odd when the user turned it off.
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private static string Command => $"\"{Environment.ProcessPath}\"";

    public static void RegisterOnce(ScribeConfig config)
    {
        var marker = Path.Combine(config.StateDir, "login-item.registered");
        if (File.Exists(marker)) return;
        try
        {
            SetEnabled(true);
            Directory.CreateDirectory(config.StateDir);
            File.WriteAllText(marker, Time.Iso8601(DateTimeOffset.UtcNow) + "\n");
            Log.Info("registered to start at login");
        }
        catch (Exception ex)
        {
            Log.Warn($"could not register to start at login: {ex.GetType().Name}");
        }
    }

    /// <summary>True only if Windows really starts the app at login: the Run value is ours AND Settings has not turned it off.</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) is not string value
            || !value.Equals(Command, StringComparison.OrdinalIgnoreCase)) return false;
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return approved?.GetValue(ValueName) is not byte[] { Length: > 0 } flag || flag[0] % 2 == 0;
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            key.SetValue(ValueName, Command);
            // The user turns it on in the menu: remove an "off" flag that Settings left.
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

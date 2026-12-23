using System.Security;
using Microsoft.Win32;

namespace Norn.App.Services;

/// <summary>
/// Starting Norn when the user signs in (design: "Background, reminders and Windows
/// integration"): a "Norn" entry under the user's Run key that starts it in the background. The
/// registry is the record, not Norn's settings, since Windows' own Startup apps page can turn the
/// entry off too.
/// </summary>
internal sealed class StartupRegistration : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Where Settings > Apps > Startup records an entry it turned off (first byte odd: off).
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Name = "Norn";

    private static string Command => $"\"{Environment.ProcessPath}\" {Program.Background}";

    /// <summary>Whether Windows starts this copy of Norn at sign-in.</summary>
    public bool IsEnabled
    {
        get
        {
            try
            {
                using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKey);
                if (run?.GetValue(Name) is not string command || !string.Equals(command, Command, StringComparison.OrdinalIgnoreCase))
                    return false;
                using RegistryKey? approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
                return approved?.GetValue(Name) is not byte[] { Length: > 0 } state || (state[0] & 1) == 0;
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Removes the entry if it starts this copy of Norn (uninstalling one copy leaves another's alone).</summary>
    public void RemoveIfThisCopy()
    {
        try
        {
            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(Name) is string command && string.Equals(command, Command, StringComparison.OrdinalIgnoreCase)) TurnOn(false);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Left behind: Windows skips an entry whose program is gone.
        }
    }

    /// <summary>Turns starting at sign-in on or off; false if the registry refused.</summary>
    public bool TurnOn(bool enabled)
    {
        try
        {
            using RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) run.SetValue(Name, Command);
            else run.DeleteValue(Name, throwOnMissingValue: false);
            // Turning it on here overrides an earlier "off" on Windows' Startup apps page.
            using RegistryKey? approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(Name, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            AppLog.For("Norn").StartupRegistrationFailed(enabled ? "on" : "off", ex.Message);
            return false;
        }
    }
}

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Norn.App.Services;

namespace Norn.App;

/// <summary>
/// Norn's entry point (design: "Background, reminders and Windows integration"): one Norn per
/// database. Launching it again hands the launch to the running Norn (which shows its window, or
/// quits for <c>--quit</c>) and exits. Replaces WinUI's generated Main (DISABLE_XAML_GENERATED_MAIN).
/// </summary>
internal static partial class Program
{
    /// <summary>Start without showing the window (how Windows starts Norn at sign-in).</summary>
    public const string Background = "--background";

    /// <summary>Quit the running Norn (for scripts and tests); starts nothing if none is running.</summary>
    public const string Quit = "--quit";

    [STAThread]
    private static void Main()
    {
        AppInstance running = AppInstance.FindOrRegisterForKey(InstanceKey(AppPaths.Database));
        if (HasArgument(Environment.CommandLine, Uninstaller.Uninstall))
        {
            // The installer's cleanup: never shows anything, and never hands off to a running Norn.
            Uninstaller.Run(Unregister, HasArgument(Environment.CommandLine, Uninstaller.DeleteData), inUse: !running.IsCurrent,
                AppPaths.Database, () => new WindowsCredentialStore());
            return;
        }
        if (!running.IsCurrent)
        {
            Redirect(running);
            return;
        }
        if (HasArgument(Environment.CommandLine, Quit)) return; // nothing running to quit
        XamlGeneratedProgram.XamlGeneratedMain();
    }

    /// <summary>Uninstalling: Norn's notifications, and starting it at sign-in.</summary>
    private static void Unregister()
    {
        try
        {
            AppNotificationManager.Default.UnregisterAll();
        }
        catch (COMException)
        {
            // Never registered, or already gone.
        }
        new StartupRegistration().RemoveIfThisCopy();
    }

    /// <summary>
    /// Whether a command line holds <paramref name="argument"/>. Used for this process's own and
    /// for a redirected launch's, which arrives as one string.
    /// </summary>
    public static bool HasArgument(string? commandLine, string argument) =>
        commandLine is not null
        && commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(a => string.Equals(a.Trim('"'), argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>One key per database file, so a test database (NORN_DB) runs beside the real one.</summary>
    private static string InstanceKey(string database) =>
        "Norn-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(database).ToUpperInvariant())))[..32];

    private static void Redirect(AppInstance running)
    {
        Exception? failure = null;
        AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        // This launch came from the user, so it may bring a window forward; pass that on.
        _ = AllowSetForegroundWindow(running.ProcessId);
        // Waiting on the redirect here would block this STA thread's COM calls; wait on another.
        Thread thread = new(() =>
        {
            try
            {
                running.RedirectActivationToAsync(activation).AsTask().Wait();
            }
            catch (Exception ex) when (ex is COMException or AggregateException)
            {
                failure = ex;
            }
        });
        thread.Start();
        thread.Join();
        if (failure is not null) AppPaths.WriteCrashLog(failure); // the running Norn never heard of this launch
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}

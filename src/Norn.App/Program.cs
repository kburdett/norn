using System.Runtime.InteropServices;
using Microsoft.Windows.AppNotifications;
using Norn.App.Services;

namespace Norn.App;

/// <summary>
/// Norn's entry point (design: "Background, reminders and Windows integration"): one Norn per
/// database, whichever folder it's in (see <see cref="SingleInstance"/>). Launching it again hands
/// the launch to the running Norn (which shows its window, or quits for <c>--quit</c>) and exits.
/// Replaces WinUI's generated Main (DISABLE_XAML_GENERATED_MAIN).
/// </summary>
internal static partial class Program
{
    /// <summary>Start without showing the window (how Windows starts Norn at sign-in).</summary>
    public const string Background = "--background";

    /// <summary>Quit the running Norn (for scripts and tests); starts nothing if none is running.</summary>
    public const string Quit = "--quit";

    /// <summary>How long a launch waits for a running Norn that's still starting, or on its way out.</summary>
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(15);

    [STAThread]
    private static void Main()
    {
        using SingleInstance instance = new(AppPaths.Database); // held until Norn ends
        if (HasArgument(Environment.CommandLine, Uninstaller.Uninstall))
        {
            // The installer's cleanup: never shows anything, and never hands off to a running Norn.
            Uninstaller.Run(Unregister, HasArgument(Environment.CommandLine, Uninstaller.DeleteData), inUse: !instance.TryHold(),
                AppPaths.Database, () => new WindowsCredentialStore());
            return;
        }
        LaunchRequest request = HasArgument(Environment.CommandLine, Quit) ? LaunchRequest.Quit
            : HasArgument(Environment.CommandLine, Background) ? LaunchRequest.Background
            : LaunchRequest.Show;
        // This launch came from the user, so it may bring a window forward; pass that on.
        if (!instance.TryHold() && request == LaunchRequest.Show) _ = AllowSetForegroundWindow(AnyProcess);
        switch (instance.Claim(request, s_patience))
        {
            case LaunchResult.First when request != LaunchRequest.Quit: // else there's nothing running to quit
                XamlGeneratedProgram.XamlGeneratedMain();
                break;
            case LaunchResult.Unreachable:
                Environment.ExitCode = 1;
                if (request == LaunchRequest.Show) SayUnreachable();
                break;
        }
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
    /// Whether a command line, given as one string, holds <paramref name="argument"/>.
    /// </summary>
    public static bool HasArgument(string? commandLine, string argument) =>
        commandLine is not null
        && commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(a => string.Equals(a.Trim('"'), argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>Another Norn has the database and doesn't answer. Opening it here too isn't safe, so say so.</summary>
    private static void SayUnreachable()
    {
        if (Environment.GetEnvironmentVariable("NORN_SMOKE_TEST") == "1") return; // no one to click OK
        _ = MessageBoxW(0,
            $"Another copy of Norn is using the same tasks ({AppPaths.Database}), but it isn't answering.\n\n"
            + "It may be running as administrator, or in another Windows session. Quit it there, then open Norn again.",
            "Norn is already running", MessageBoxIconInformation | MessageBoxSetForeground);
    }

    private const uint AnyProcess = uint.MaxValue; // ASFW_ANY
    private const uint MessageBoxIconInformation = 0x40;
    private const uint MessageBoxSetForeground = 0x10000;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}

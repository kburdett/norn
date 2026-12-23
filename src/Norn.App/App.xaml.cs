using System.Data.Common;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Norn.App.Services;

namespace Norn.App;

public partial class App : Application
{
    /// <summary>Everything that's running, once it is: kept here, so it lives as long as the app.</summary>
    private AppHost? _host;

    public App()
    {
        InitializeComponent();

        // Unexpected exceptions (design: "Errors"; see UiErrors): reported, and Norn keeps running.
        // WinUI's own context is set just before this; the guarded one also catches what await
        // continuations and async void handlers throw, which would otherwise end the app unlogged.
        SynchronizationContext.SetSynchronizationContext(
            new GuardedSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
        UnhandledException += (_, e) =>
        {
            UiErrors.Report(e.Exception); // from a XAML event handler
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            UiErrors.Report(e.Exception); // a task nobody awaited, found when collected
            e.SetObserved();
        };
        // A background thread's exception can't be survived, but it can be logged on the way out.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            UiErrors.ReportFatal(e.ExceptionObject as Exception ?? new InvalidOperationException("Unknown unhandled exception"));
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        (AppSettings settings, string? problem) = AppSettings.Load(AppPaths.SettingsFile);
        AppLog.Start(settings.VerboseLogging);
        string? version = typeof(App).Assembly.GetName().Version?.ToString();
        AppLog.For("Norn").Starting(version);
        if (problem is not null) AppLog.For("Norn").FileUnreadable(AppPaths.SettingsName, problem);
        try
        {
            _host = new AppHost(settings);
            _host.Start();
        }
#pragma warning disable CA1031 // Anything that stops Norn starting is reported, then Norn exits (see FailStartup).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FailStartup(ex);
        }
    }

    /// <summary>
    /// Norn couldn't start (a database from a newer version of Norn, a damaged or locked database,
    /// no tray icon). Carrying on would leave it running with no window and no icon, holding the
    /// single-instance key so every later launch went to it; so it says why, and exits.
    /// </summary>
    private static void FailStartup(Exception exception)
    {
        AppLog.For("Norn").StartupFailed(exception);
        AppPaths.WriteCrashLog(exception);
        // The CI smoke test has no one to click OK: just exit non-zero.
        if (Environment.GetEnvironmentVariable("NORN_SMOKE_TEST") != "1")
        {
            string reason = exception is DbException
                ? $"Norn couldn't open its database ({AppPaths.Database}): {exception.Message}"
                : exception.Message;
            string details = AppPaths.CrashLog;
            _ = MessageBoxW(0, $"{reason}\n\nThe details are in {details}.", "Norn couldn't start", MessageBoxIconError | MessageBoxSetForeground);
        }
        AppLog.Stop();
        Environment.Exit(1);
    }

    private const uint MessageBoxIconError = 0x10;
    private const uint MessageBoxSetForeground = 0x10000;

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}

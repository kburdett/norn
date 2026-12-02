using System.Net.NetworkInformation;
using Microsoft.UI.Xaml;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync;

namespace Norn.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            AppLog.For("Norn").Unhandled(e.Exception);
            AppPaths.WriteCrashLog(e.Exception);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var settings = AppSettings.Current;
        AppLog.Start(settings.VerboseLogging);
        var version = typeof(App).Assembly.GetName().Version?.ToString();
        AppLog.For("Norn").Starting(version);

        // Two connections: this one for the UI's reads, and the accounts service's for writes
        // (syncing runs off the UI thread). Both live as long as the window.
        var store = PimStore.Open(AppPaths.Database);
        var accounts = new AccountsService(AppPaths.Database, new WindowsCredentialStore());

        // Muninn: every sync, background or manual, goes through the scheduler.
        var scheduler = new SyncScheduler<SyncSummary>(
            accounts.SyncAllAsync,
            succeeded: summary => summary.Succeeded,
            isOnline: NetworkInterface.GetIsNetworkAvailable,
            TimeProvider.System,
            Norn.Sync.SyncSchedule.Default with { Interval = AppPaths.SyncInterval(settings.SyncIntervalMinutes) });
        NetworkAvailabilityChangedEventHandler onNetwork = (_, e) =>
        {
            if (e.IsAvailable) scheduler.Request(SyncTrigger.NetworkRestored);
        };
        NetworkChange.NetworkAvailabilityChanged += onNetwork;

        var viewModel = new MainViewModel(store, accounts, scheduler, TimeProvider.System);
        _window = new MainWindow(viewModel);
        _window.Closed += (_, _) =>
        {
            // Order matters: stop UI updates first, then the scheduler, then the connections.
            viewModel.Detach();
            NetworkChange.NetworkAvailabilityChanged -= onNetwork;
            // Cancel a sync in progress and wait (briefly) for it to stop before closing the
            // database it writes to.
            scheduler.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            accounts.Dispose();
            store.Dispose();
            AppLog.For("Norn").Closing();
            AppLog.Stop();
        };
        _window.Activate();
        scheduler.Start();

        // CI smoke test (NORN_SMOKE_TEST=1): render, then exit 0. A crash on the way exits
        // non-zero, which is what catches Native AOT problems a clean build doesn't.
        if (Environment.GetEnvironmentVariable("NORN_SMOKE_TEST") == "1")
        {
            var timer = _window.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _window.Close();
            };
            timer.Start();
        }
    }
}

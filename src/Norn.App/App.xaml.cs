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

        // Reminders (design: "Reminders"): register for notifications before anything else reads
        // how Norn was launched, since clicking a reminder can be what launched it.
        var notifier = new ReminderNotifier();
        notifier.Register();
        var launchedBy = ReminderNotifier.FromLaunch();

        var viewModel = new MainViewModel(store, accounts, scheduler, TimeProvider.System);
        _window = new MainWindow(viewModel);
        var window = _window;
        var reminders = new ReminderService(store, window.DispatcherQueue, TimeProvider.System, notifier);
        viewModel.ListsChanged += (_, _) => reminders.Refresh(); // tasks changed: reschedule
        // Work queued on the UI thread can run after the window closed (a sync finishing as Norn
        // closes, a notification clicked then): it checks this first, as the store is gone.
        var closed = false;
        notifier.Invoked += (_, action) => window.DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed) _ = HandleReminderAsync(action, window, viewModel, reminders, notifier);
        });
        var fallback = window.DispatcherQueue.CreateTimer();
        _window.Closed += (_, _) =>
        {
            // Order matters: stop UI updates first, then the scheduler, then the connections.
            closed = true;
            fallback.Stop();
            viewModel.Detach();
            reminders.Dispose();
            notifier.Dispose();
            NetworkChange.NetworkAvailabilityChanged -= onNetwork;
            // Cancel a sync in progress and wait (briefly) for it to stop before closing the
            // database it writes to.
            scheduler.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            accounts.Dispose();
            store.Dispose();
            AppLog.For("Norn").Closing();
            AppLog.Stop();
        };
        // The first reminder check waits for the startup sync (or a minute, offline): a reminder
        // set on another device while Norn was closed only arrives with it, and checking first
        // would mark its time as already checked.
        var remindersStarted = false;
        void StartReminders()
        {
            if (remindersStarted || closed) return;
            remindersStarted = true;
            fallback.Stop();
            reminders.Start();
        }
        scheduler.Completed += (_, _) => window.DispatcherQueue.TryEnqueue(StartReminders);
        fallback.Interval = TimeSpan.FromMinutes(1);
        fallback.IsRepeating = false;
        fallback.Tick += (_, _) => StartReminders();
        fallback.Start();

        _window.Activate();
        scheduler.Start();
        if (launchedBy is not null) _ = HandleReminderAsync(launchedBy, window, viewModel, reminders, notifier);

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

    /// <summary>A reminder's body or button was clicked (on the UI thread).</summary>
    private static async Task HandleReminderAsync(
        ReminderAction action, MainWindow window, MainViewModel viewModel, ReminderService reminders, ReminderNotifier notifier)
    {
        switch (action.Action)
        {
            case "open" when action.Uid is { } uid:
                window.ShowTask(uid);
                break;
            case "today":
                window.ShowToday();
                break;
            case "complete" when action.Uid is { } uid:
                if (await viewModel.CompleteFromReminderAsync(uid)) await notifier.RemoveAsync(uid);
                break;
            case "snooze" when action.Uid is { } uid:
                reminders.Snooze(uid, action.SnoozeMinutes);
                break;
            // "dismiss": nothing to do; the reminder has fired and won't again.
        }
    }
}

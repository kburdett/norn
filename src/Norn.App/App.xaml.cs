using System.Data.Common;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Norn.Agent;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync;
using ILaunchActivatedEventArgs = Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Norn.App;

public partial class App : Application
{
    private MainWindow? _window;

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
            UiErrors.Report(e.ExceptionObject as Exception ?? new InvalidOperationException("Unknown unhandled exception"));
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppSettings settings = AppSettings.Current;
        AppLog.Start(settings.VerboseLogging);
        string? version = typeof(App).Assembly.GetName().Version?.ToString();
        AppLog.For("Norn").Starting(version);
        if (AppSettings.LoadProblem is { } problem) AppLog.For("Norn").FileUnreadable(AppPaths.SettingsFile, problem);
        try
        {
            Launch(settings);
        }
#pragma warning disable CA1031 // Anything that stops Norn starting is reported, then Norn exits (see FailStartup).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FailStartup(ex);
        }
    }

    /// <summary>Builds and starts everything: the stores, sync, reminders, Huginn, the window and the tray.</summary>
    private void Launch(AppSettings settings)
    {
        TimeProvider clock = TimeProvider.System;

        // Two connections: this one for the UI's reads, and the accounts service's for writes
        // (syncing runs off the UI thread). Both live as long as the window.
        PimStore store = PimStore.Open(AppPaths.Database, clock);
        if (store.UpgradedFrom == 0) AppLog.For("Norn").DatabaseCreated(PimStore.LatestSchemaVersion);
        else if (store.UpgradedFrom is { } from) AppLog.For("Norn").DatabaseUpgraded(from, PimStore.LatestSchemaVersion);
        AccountsService accounts = new(AppPaths.Database, new WindowsCredentialStore(), clock);

        // Muninn: every sync, background or manual, goes through the scheduler.
        SyncScheduler<SyncSummary> scheduler = new(
            accounts.SyncAllAsync,
            succeeded: summary => summary.Succeeded,
            isOnline: NetworkInterface.GetIsNetworkAvailable,
            clock,
            SyncSchedule.Default with { Interval = AppPaths.SyncInterval(settings.SyncIntervalMinutes) },
            handlerFailed: UiErrors.Report);
        ILogger syncLog = AppLog.For("Norn.Sync");
        scheduler.Started += (_, trigger) => syncLog.SyncStarting(trigger);
        scheduler.WaitingForNetwork += (_, _) => syncLog.WaitingForNetwork();
        // A sync that failed outright (not an account's reported error) is logged with its stack;
        // the status bar shows its message.
        scheduler.Completed += (_, run) =>
        {
            if (run.Error is { } error) AppLog.For("Norn.Sync").SyncFailed(run.Trigger, error);
        };
        NetworkAvailabilityChangedEventHandler onNetwork = (_, e) =>
        {
            if (e.IsAvailable) scheduler.Request(SyncTrigger.NetworkRestored);
        };
        NetworkChange.NetworkAvailabilityChanged += onNetwork;

        // Reminders (design: "Reminders"): register for notifications before anything else reads
        // how Norn was launched, since clicking a reminder can be what launched it.
        ReminderNotifier notifier = new();
        notifier.Register();
        ReminderAction? launchedBy = ReminderNotifier.FromLaunch();

        // Huginn (design: "Huginn"): the MCP server agents reach through norn-mcp. Its own
        // connection, so agents never wait on the UI thread. Off until the user turns it on. Its
        // changes go through the accounts' writer, then show as a sync's would.
        MainViewModel? shown = null;
        bool closed = false;
        AgentWriter agentWriter = new(accounts, DispatcherQueue.GetForCurrentThread(), () =>
        {
            if (!closed) shown?.OnAgentChanged();
        });
        // Deletes and bulk changes ask first, in the window's dialog.
        AgentConfirmer agentConfirmer = new(DispatcherQueue.GetForCurrentThread(), () => closed ? null : _window);
        Huginn huginn = new(AppPaths.Database, HuginnPipe.NameFor(AppPaths.Database), clock, agentWriter, agentConfirmer, AppLog.For("Huginn"));
        if (settings.AgentAccess) huginn.Start();

        MainViewModel viewModel = new(store, accounts, scheduler, clock, huginn);
        shown = viewModel;
        _window = new MainWindow(viewModel);
        MainWindow window = _window;
        ReminderService reminders = new(window.DispatcherQueue, clock, notifier);
        viewModel.ListsChanged += (_, _) => reminders.Refresh(); // tasks changed: reschedule
        // Work queued on the UI thread can run after the window closed (a sync finishing as Norn
        // closes, a notification clicked then): it checks this first, as the store is gone.
        notifier.Invoked += (_, action) => window.DispatcherQueue.Run(() =>
        {
            if (!closed) HandleReminderAsync(action, window, viewModel, reminders, notifier).Forget();
        });
        DispatcherQueueTimer fallback = window.DispatcherQueue.CreateTimer();

        // The tray (design: "Background, reminders and Windows integration"): closing the window
        // hides it, and Norn carries on until quit from the icon's menu (or --quit).
        TrayIcon tray = new(window.DispatcherQueue, AppPaths.Icon, "Norn");
        // Quitting, in two parts. First, on the UI thread: nothing new starts, and Norn is gone
        // from the screen.
        void StopUi()
        {
            closed = true;
            fallback.Stop();
            tray.Dispose();
            viewModel.Detach();
            reminders.Dispose();
            notifier.Dispose();
            NetworkChange.NetworkAvailabilityChanged -= onNetwork;
            window.SavePlacement();
            window.AppWindow.Hide();
        }
        // Then, without the UI thread: agents' sessions and a sync in progress stop (both write
        // through the accounts service, so it closes after them), each within a few seconds.
        async Task StopWorkAsync()
        {
            await huginn.DisposeAsync().ConfigureAwait(false);
            try
            {
                await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                syncLog.SyncOutlivedShutdown(); // it can't harm the database: see AccountsService.DisposeAsync
            }
            await accounts.DisposeAsync().ConfigureAwait(false);
            // Both stopped in StopUi; this waits for their last read, and for reminders to be saved.
            await viewModel.DisposeAsync().ConfigureAwait(false);
            await reminders.DisposeAsync().ConfigureAwait(false);
        }
        async Task QuitAsync()
        {
            try
            {
                await StopWorkAsync();
            }
            finally
            {
                window.Close(); // the last window: ends the app
            }
        }
        void Quit()
        {
            if (closed) return;
            StopUi();
            QuitAsync().Forget();
        }
        _window.Closed += (_, _) =>
        {
            store.Dispose(); // the UI thread's own connection, so no read can be using it now
            AppLog.For("Norn").Closing();
            AppLog.Stop();
        };
        window.AppWindow.Closing += (_, e) =>
        {
            // The window goes once everything has stopped (see QuitAsync), not before.
            e.Cancel = true;
            if (!settings.CloseToTray)
            {
                Quit();
                return;
            }
            window.SavePlacement();
            window.AppWindow.Hide();
            if (settings.TrayTipShown) return;
            settings.TrayTipShown = true;
            settings.Save();
            tray.ShowTip("Norn is still running", "Reminders and sync carry on. To quit, right-click Norn's icon here.");
        };
        tray.Invoked += (_, command) =>
        {
            switch (command)
            {
                case TrayCommand.Open: window.BringToFront(); break;
                case TrayCommand.AddTask: window.ShowQuickAddFromTray(); break;
                case TrayCommand.Sync: scheduler.SyncNowAsync().Forget(); break;
                case TrayCommand.Quit: Quit(); break;
            }
        };
        tray.SessionEnding += (_, _) =>
        {
            // Windows ends the process as soon as this returns, so here the UI thread does wait.
            if (closed) return;
            StopUi();
            Task.Run(StopWorkAsync).Wait(TimeSpan.FromSeconds(5));
            window.Close();
        };
        // Launching Norn again lands here (see Program): show the window, or quit.
        AppInstance.GetCurrent().Activated += (_, e) => window.DispatcherQueue.Run(() =>
        {
            if (closed) return;
            string? arguments = e.Data is ILaunchActivatedEventArgs launch ? launch.Arguments : null;
            if (Program.HasArgument(arguments, Program.Quit)) Quit();
            else if (!Program.HasArgument(arguments, Program.Background)) window.BringToFront();
        });

        // The first reminder check waits for the startup sync (or a minute, offline): a reminder
        // set on another device while Norn was closed only arrives with it, and checking first
        // would mark its time as already checked.
        bool remindersStarted = false;
        void StartReminders()
        {
            if (remindersStarted || closed) return;
            remindersStarted = true;
            fallback.Stop();
            reminders.Start();
        }
        scheduler.Completed += (_, _) => window.DispatcherQueue.Run(StartReminders);
        fallback.Interval = TimeSpan.FromMinutes(1);
        fallback.IsRepeating = false;
        fallback.OnTick(StartReminders);
        fallback.Start();

        // Started at sign-in (--background): just the tray icon, unless a reminder launched Norn.
        if (!Program.HasArgument(Environment.CommandLine, Program.Background) || launchedBy is not null) _window.Activate();
        scheduler.Start();
        if (launchedBy is not null) HandleReminderAsync(launchedBy, window, viewModel, reminders, notifier).Forget();

        // CI smoke test (NORN_SMOKE_TEST=1): render, then exit 0. A crash on the way exits
        // non-zero, which is what catches Native AOT problems a clean build doesn't; so does an
        // error Norn survived (exit 3), since surviving it would otherwise hide it.
        if (Environment.GetEnvironmentVariable("NORN_SMOKE_TEST") == "1")
        {
            UiErrors.Reported += (_, _) => Environment.ExitCode = 3;
            DispatcherQueueTimer timer = _window.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.OnTick(() =>
            {
                timer.Stop();
                Quit(); // closing would only hide it to the tray
            });
            timer.Start();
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

    /// <summary>A reminder's body or button was clicked (on the UI thread).</summary>
    private static async Task HandleReminderAsync(
        ReminderAction action, MainWindow window, MainViewModel viewModel, ReminderService reminders, ReminderNotifier notifier)
    {
        switch (action.Action)
        {
            case ReminderActions.Open when action.Uid is { } uid:
                window.ShowTask(uid);
                break;
            case ReminderActions.Today:
                window.ShowToday();
                break;
            case ReminderActions.Complete when action.Uid is { } uid:
                if (await viewModel.CompleteFromReminderAsync(uid)) await notifier.RemoveAsync(uid);
                break;
            case ReminderActions.Snooze when action.Uid is { } uid:
                reminders.Snooze(uid, action.SnoozeMinutes);
                break;
                // ReminderActions.Dismiss: nothing to do; the reminder has fired and won't again.
        }
    }
}

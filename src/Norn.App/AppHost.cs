using System.Diagnostics.CodeAnalysis;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.Windows.AppLifecycle;
using Norn.Agent;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Diagnostics;
using Norn.Sync;
using ILaunchActivatedEventArgs = Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs;

namespace Norn.App;

/// <summary>
/// Norn while it runs: the constructor builds everything (the stores, sync, reminders, Huginn, the
/// window and the tray) and connects it, <see cref="Start"/> sets it going, and <see cref="Quit"/>
/// stops it all, in order, and ends the app. Everything here is on the UI thread, except
/// <see cref="ShutdownAsync"/>.
/// </summary>
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Quit disposes them, in the order they need.")]
internal sealed class AppHost
{
    /// <summary>How long quitting waits for a sync in progress, and Windows for Norn when the session ends.</summary>
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(5);

    private readonly AppSettings _settings;
    private readonly PimStore _store;
    private readonly AccountsService _accounts;
    private readonly SyncScheduler<SyncSummary> _scheduler;
    private readonly ILogger _syncLog = AppLog.For("Norn.Sync");
    private readonly ReminderNotifier _notifier;
    private readonly ReminderService _reminders;
    private readonly ReminderAction? _launchedBy;
    private readonly Huginn _huginn;
    private readonly MainViewModel _viewModel;
    private readonly UpdateViewModel _updates;
    private readonly MainWindow _window;
    private readonly TrayIcon _tray;

    /// <summary>Starts reminders if the startup sync hasn't, after a while.</summary>
    private readonly IUiTimer _remindersFallback;

    private bool _remindersStarted;

    /// <summary>
    /// Norn is quitting. Work queued on the UI thread can still run after this (a sync finishing as
    /// Norn closes, a notification clicked then): it checks this first, as the store may be gone.
    /// </summary>
    private bool _closed;

    public AppHost(AppSettings settings)
    {
        _settings = settings;
        TimeProvider clock = TimeProvider.System;
        DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
        DispatcherUiThread ui = new(queue);

        // Two connections: this one for the UI's reads, and the accounts service's for writes
        // (syncing runs off the UI thread). Both live as long as the window.
        _store = PimStore.Open(AppPaths.Database, clock);
        if (_store.UpgradedFrom == 0) AppLog.For("Norn").DatabaseCreated(PimStore.LatestSchemaVersion);
        else if (_store.UpgradedFrom is { } from) AppLog.For("Norn").DatabaseUpgraded(from, PimStore.LatestSchemaVersion);
        _accounts = new AccountsService(AppPaths.Database, new WindowsCredentialStore(), clock);

        // Muninn: every sync, background or manual, goes through the scheduler.
        _scheduler = new SyncScheduler<SyncSummary>(
            _accounts.SyncAllAsync,
            succeeded: summary => summary.Succeeded,
            isOnline: NetworkInterface.GetIsNetworkAvailable,
            clock,
            SyncSchedule.Default with { Interval = AppPaths.SyncInterval(settings.SyncIntervalMinutes) },
            handlerFailed: UiErrors.Report);
        _scheduler.Started += (_, trigger) => _syncLog.SyncStarting(trigger);
        _scheduler.WaitingForNetwork += (_, _) => _syncLog.WaitingForNetwork();
        // A sync that failed outright (not an account's reported error) is logged with its stack;
        // the status bar shows its message.
        _scheduler.Completed += (_, run) =>
        {
            if (run.Error is { } error) _syncLog.SyncFailed(run.Trigger, error);
        };
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;

        // Reminders (design: "Reminders"): register for notifications before anything else reads
        // how Norn was launched, since clicking a reminder can be what launched it.
        _notifier = new ReminderNotifier();
        _notifier.Register();
        _launchedBy = ReminderNotifier.FromLaunch();

        // Huginn (design: "Huginn"): the MCP server agents reach through norn-mcp. Its own
        // connection, so agents never wait on the UI thread. Its changes go through the accounts'
        // writer, then show as a sync's would; deletes and bulk changes ask first, in the window's
        // dialog.
        AgentWriter agentWriter = new(_accounts, ui, () =>
        {
            if (!_closed) _viewModel?.OnAgentChanged();
        });
        AgentConfirmer agentConfirmer = new(ui, () => _closed ? null : _window);
        _huginn = new Huginn(AppPaths.Database, HuginnPipe.NameFor(AppPaths.Database), clock, agentWriter, agentConfirmer, AppLog.For("Huginn"));

        StartupRegistration startup = new();
        _viewModel = new MainViewModel(_store, new StoreReader(AppPaths.Database, clock), _accounts, _scheduler, settings, ui, clock,
            openSettings: () => new SettingsViewModel(_store, _scheduler, settings, _huginn, startup, TimeProvider.System));
        // Updates (design: "Updating"): Settings' About section, a check a few seconds after starting, and one a day.
        _updates = new UpdateViewModel(new InstalledCopy(),
            new HttpLoggingHandler(AppLog.For("Norn.Http")) { InnerHandler = new SocketsHttpHandler() }, UpdateViewModel.CurrentVersion, clock);
        _window = new MainWindow(_viewModel, _updates, settings);
        _window.Closed += (_, _) =>
        {
            _store.Dispose(); // the UI thread's own connection, so no read can be using it now
            AppLog.For("Norn").Closing();
            AppLog.Stop();
        };
        _window.AppWindow.Closing += OnWindowClosing;

        _reminders = new ReminderService(ui, new StoreReader(AppPaths.Database, clock), ReminderState.Load(AppPaths.RemindersFile), _notifier, clock);
        _viewModel.ListsChanged += (_, _) => _reminders.Refresh(); // tasks changed: reschedule
        _notifier.Invoked += (_, action) => queue.Run(() =>
        {
            if (!_closed) HandleReminderAsync(action).Forget();
        });
        _remindersFallback = ui.CreateTimer(StartReminders);
        _scheduler.Completed += (_, _) => queue.Run(StartReminders);

        // The tray (design: "Background, reminders and Windows integration"): closing the window
        // hides it, and Norn carries on until quit from the icon's menu (or --quit).
        _tray = new TrayIcon(queue, AppPaths.Icon, "Norn");
        _tray.Invoked += OnTrayCommand;
        _tray.SessionEnding += OnSessionEnding;

        // Launching Norn again lands here (see Program): show the window, or quit.
        AppInstance.GetCurrent().Activated += (_, e) => queue.Run(() =>
        {
            if (_closed) return;
            string? arguments = e.Data is ILaunchActivatedEventArgs launch ? launch.Arguments : null;
            if (Program.HasArgument(arguments, Program.Quit)) Quit();
            else if (!Program.HasArgument(arguments, Program.Background)) _window.BringToFront();
        });
    }

    public void Start()
    {
        if (_settings.AgentAccess) _huginn.Start(); // off until the user turns it on
        _remindersFallback.Start(TimeSpan.FromMinutes(1));

        // Started at sign-in (--background): just the tray icon, unless a reminder launched Norn.
        if (!Program.HasArgument(Environment.CommandLine, Program.Background) || _launchedBy is not null) _window.Activate();
        _scheduler.Start();
        if (_launchedBy is not null) HandleReminderAsync(_launchedBy).Forget();
        if (_updates.IsInstalledCopy || AppPaths.AlwaysCheckForUpdates) NotifyOfUpdatesAsync().Forget();
        if (Environment.GetEnvironmentVariable("NORN_SMOKE_TEST") == "1") QuitSoon();
    }

    /// <summary>Stops everything and ends the app. The window is gone at once; the rest within a few seconds.</summary>
    private void Quit()
    {
        if (_closed) return;
        StopUi();
        QuitAsync().Forget();
    }

    private async Task QuitAsync()
    {
        try
        {
            await ShutdownAsync();
        }
        finally
        {
            _window.Close(); // the last window: ends the app
        }
    }

    /// <summary>Quitting's first part, on the UI thread: nothing new starts, and Norn is gone from the screen.</summary>
    private void StopUi()
    {
        _closed = true;
        _remindersFallback.Cancel();
        _tray.Dispose();
        _viewModel.Detach();
        _updates.Dispose();
        _reminders.Dispose();
        _notifier.Dispose();
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _window.SavePlacement();
        _window.AppWindow.Hide();
    }

    /// <summary>
    /// Quitting's second part, which doesn't need the UI thread: agents' sessions and a sync in
    /// progress stop (both write through the accounts service, so it closes after them), each
    /// within a few seconds. One that fails is reported, and the rest still stop.
    /// </summary>
    private async Task ShutdownAsync()
    {
        await UiErrors.GuardAsync(_settings.WhenSavedAsync).ConfigureAwait(false); // the window's place, saved in StopUi
        await UiErrors.GuardAsync(() => _huginn.DisposeAsync().AsTask()).ConfigureAwait(false);
        await UiErrors.GuardAsync(StopSyncingAsync).ConfigureAwait(false);
        await UiErrors.GuardAsync(() => _accounts.DisposeAsync().AsTask()).ConfigureAwait(false);
        // Both stopped in StopUi; this waits for their last read, and for reminders to be saved.
        await UiErrors.GuardAsync(() => _viewModel.DisposeAsync().AsTask()).ConfigureAwait(false);
        await UiErrors.GuardAsync(() => _reminders.DisposeAsync().AsTask()).ConfigureAwait(false);
    }

    private async Task StopSyncingAsync()
    {
        try
        {
            await _scheduler.DisposeAsync().AsTask().WaitAsync(s_patience).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _syncLog.SyncOutlivedShutdown(); // it can't harm the database: see AccountsService.DisposeAsync
        }
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        // The window goes once everything has stopped (see QuitAsync), not before.
        e.Cancel = true;
        if (!_settings.CloseToTray)
        {
            Quit();
            return;
        }
        _window.SavePlacement();
        _window.AppWindow.Hide();
        if (_settings.TrayTipShown) return;
        _settings.TrayTipShown = true;
        _settings.Save();
        _tray.ShowTip("Norn is still running", "Reminders and sync carry on. To quit, right-click Norn's icon here.");
    }

    private void OnTrayCommand(object? sender, TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.Open: _window.BringToFront(); break;
            case TrayCommand.AddTask: _window.ShowQuickAddFromTray(); break;
            case TrayCommand.Sync: _scheduler.SyncNowAsync().Forget(); break;
            case TrayCommand.Quit: Quit(); break;
        }
    }

    private void OnSessionEnding(object? sender, EventArgs e)
    {
        // Windows ends the process as soon as this returns, so here the UI thread does wait.
        if (_closed) return;
        StopUi();
        Task.Run(ShutdownAsync).Wait(s_patience);
        _window.Close();
    }

    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) _scheduler.Request(SyncTrigger.NetworkRestored);
    }

    /// <summary>
    /// The first reminder check waits for the startup sync (or a minute, offline): a reminder set on
    /// another device while Norn was closed only arrives with it, and checking first would mark its
    /// time as already checked.
    /// </summary>
    private void StartReminders()
    {
        if (_remindersStarted || _closed) return;
        _remindersStarted = true;
        _remindersFallback.Cancel();
        _reminders.Start();
    }

    /// <summary>
    /// Checks for an update once Norn has settled, then daily while it's open, and shows a Windows
    /// notification for each one found.
    /// </summary>
    private async Task NotifyOfUpdatesAsync()
    {
        if (await _updates.CheckAfterStartupAsync() is { } update) _notifier.ShowUpdate(update.Version);
        else if (_updates.Stage == UpdateStage.UpToDate) await _notifier.RemoveUpdateAsync(); // one from before it was installed
        while (await _updates.CheckDailyAsync() is { } later) _notifier.ShowUpdate(later.Version);
    }

    /// <summary>A notification's body or button was clicked.</summary>
    private async Task HandleReminderAsync(ReminderAction action)
    {
        switch (action.Action)
        {
            case ReminderActions.Open when action.Uid is { } uid:
                _window.ShowTask(uid);
                break;
            case ReminderActions.Today:
                _window.ShowToday();
                break;
            case ReminderActions.Complete when action.Uid is { } uid:
                if (await _viewModel.CompleteFromReminderAsync(uid)) await _notifier.RemoveAsync(uid);
                break;
            case ReminderActions.Snooze when action.Uid is { } uid:
                _reminders.Snooze(uid, action.SnoozeMinutes);
                break;
            case ReminderActions.ShowUpdate:
            case ReminderActions.InstallUpdate:
                await _window.ShowUpdateAsync(install: action.Action == ReminderActions.InstallUpdate);
                break;
                // ReminderActions.Dismiss: nothing to do; the reminder has fired and won't again.
        }
    }

    /// <summary>
    /// CI's smoke test (NORN_SMOKE_TEST=1): render, then exit 0. A crash on the way exits non-zero,
    /// which is what catches Native AOT problems a clean build doesn't; so does an error Norn
    /// survived (exit 3), since surviving it would otherwise hide it.
    /// </summary>
    private void QuitSoon()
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

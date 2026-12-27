using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.App.Tests;

/// <summary>How a sync's outcome is shown: the status bar, toasts, and bars for accounts that need the user.</summary>
public sealed class SyncReportingTests : AppTestBase
{
    private static SyncSummary Failed(params string[] errors) => new([], errors);

    private static SyncSummary Pushed(PushReport push) => new([new AccountSyncReport([new ListSyncReport(1, "Inbox", push, null, null)])], []);

    /// <summary>Syncs, as the button does, and waits until the result is shown.</summary>
    private async Task SyncAsync(MainViewModel main, SyncSummary summary)
    {
        Sync = _ => Task.FromResult(summary);
        bool shown = false;
        void OnShown(object? sender, EventArgs e) => shown = true;
        main.ListsChanged += OnShown; // a manual sync always reloads, last
        await main.SyncCommand.ExecuteAsync(null);
        await UntilAsync(() => shown, "the lists reloaded after the sync");
        main.ListsChanged -= OnShown;
    }

    private Task WithSyncAsync(Func<MainViewModel, Task> test) => WithMainAsync(main =>
    {
        Scheduler.Start();
        return test(main);
    });

    [Fact]
    public Task SaysItsSyncingThenWhen() => WithSyncAsync(async main =>
    {
        TaskCompletionSource<SyncSummary> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Sync = _ => result.Task;
        Task sync = main.SyncCommand.ExecuteAsync(null);
        await UntilAsync(() => main.IsSyncing, "syncing");
        Assert.Equal("Syncing…", main.SyncStatusText);

        AddTask(Inbox, "From the server");
        result.SetResult(new SyncSummary([], []));
        await sync;
        await UntilAsync(() => main.Lists.Any(l => l.OpenTasks == 1), "the new task counted");
        Assert.False(main.IsSyncing);
        Assert.False(main.HasSyncError);
        Assert.Equal($"Synced at {Phrases.Time(Clock.GetUtcNow())}", main.SyncStatusText);
        Assert.Empty(main.Toasts);
    });

    [Fact]
    public Task OldCompletedTasksGoAfterASyncAndStayOnceBroughtBack()
    {
        AddTask(Inbox, "Old", "STATUS:COMPLETED", "COMPLETED:20261101T120000Z");
        AddTask(Inbox, "Recent", "STATUS:COMPLETED", "COMPLETED:20261130T120000Z");
        return WithSyncAsync(async main =>
        {
            SyncSummary ok = new([], []);
            await SyncAsync(main, ok);
            Assert.False(main.CanUndo); // off until it's asked for

            main.OpenSettings();
            SettingsViewModel settings = main.Settings!;
            Assert.Equal(0, settings.DeleteCompletedIndex);
            Assert.Equal((0, 1, 1, 0),
                (settings.CountOldCompleted(0), settings.CountOldCompleted(1), settings.CountOldCompleted(2), settings.CountOldCompleted(3)));
            settings.DeleteCompletedAfter(1);
            Assert.Equal(7, Settings.DeleteCompletedAfterDays);

            await SyncAsync(main, Failed("no route to host"));
            Assert.Equal(2, Store.GetTasks().Count); // what the server has now isn't known

            await SyncAsync(main, ok);
            await UntilAsync(() => main.CanUndo, "it deleted");
            Assert.Equal("Undo: Deleted 1 task completed over 7 days ago", main.UndoLabel);
            Assert.Equal(["Recent"], Store.GetTasks().Select(t => t.Summary));

            await main.UndoAsync();
            Assert.Equal(["Old"], Settings.KeptCompleted);
            await SyncAsync(main, ok);
            await Accounts.DeleteOldCompletedAsync(7, Settings.KeptCompleted); // as that sync did
            Assert.Equal(2, Store.GetTasks().Count);
        });
    }

    [Fact]
    public Task AFailureIsInTheStatusBarUntilASyncWorks() => WithSyncAsync(async main =>
    {
        await SyncAsync(main, new SyncSummary([], []));
        string synced = Phrases.Time(Clock.GetUtcNow());
        await SyncAsync(main, Failed("Home: no route to host"));
        Assert.True(main.HasSyncError);
        Assert.Equal($"Sync didn't finish · last synced {synced}", main.SyncStatusText);
        Assert.Equal(["Home: no route to host"], main.SyncErrors);
        Assert.Empty(main.Toasts);

        await SyncAsync(main, new SyncSummary([], []));
        Assert.False(main.HasSyncError);
        Assert.Empty(main.SyncErrors);
    });

    [Fact]
    public Task ASyncThatThrowsShowsItsMessage() => WithSyncAsync(async main =>
    {
        Sync = _ => throw new InvalidOperationException("The database is locked.");
        await main.SyncCommand.ExecuteAsync(null);
        await UntilAsync(() => main.HasSyncError, "the error shown");
        Assert.Equal(["The database is locked."], main.SyncErrors);
    });

    [Fact]
    public Task UploadsThatFailedAreSaidToBeRetried() => WithSyncAsync(async main =>
    {
        await SyncAsync(main, Pushed(new PushReport(Pushed: 0, Conflicts: 0, Failed: 2)));
        Assert.Equal(["Some changes didn't upload. They'll be retried on the next sync."], main.SyncErrors);
    });

    [Fact]
    public Task ConflictsGetAToastThatStays() => WithSyncAsync(async main =>
    {
        await SyncAsync(main, Pushed(new PushReport(Pushed: 1, Conflicts: 1, Failed: 0) { Merged = 1, KeptAside = 1 }));
        Assert.Equal(["Conflicts need a decision", "Changed here and on the server"], main.Toasts.Select(t => t.Title));
        Assert.All(main.Toasts, t => Assert.True(t.StaysUntilClosed));
        Assert.Equal(2, main.UnreadCount);
        main.MarkNotificationsRead();
        Assert.False(main.HasUnread);
    });

    [Fact]
    public Task OfflineItSaysItWillSyncLater() => WithSyncAsync(async main =>
    {
        IsOnline = false;
        Clock.Advance(TimeSpan.FromSeconds(2)); // the startup sync
        await UntilAsync(() => main.SyncStatusText.StartsWith("Offline", StringComparison.Ordinal), "offline shown");
        Assert.False(main.HasSyncError);
    });

    [Fact]
    public Task ASignInProblemStaysUntilThatAccountSyncs() => WithSyncAsync(async main =>
    {
        SignInProblem problem = new(AccountId, "Home", MissingPassword: true);
        await SyncAsync(main, Failed("Home: no password") with { AccountIds = [AccountId], SignIn = [problem] });
        Assert.Equal([problem], main.SignInProblems);
        await SyncAsync(main, new SyncSummary([], []) { AccountIds = [AccountId + 1] }); // another account's
        Assert.Equal([problem], main.SignInProblems);
        await SyncAsync(main, new SyncSummary([], []) { AccountIds = [AccountId] });
        Assert.Empty(main.SignInProblems);
    });

    [Fact]
    public Task AnAccountWithNoPasswordIsReportedByARealSync() => WithSyncAsync(async main =>
    {
        SyncSummary summary = await Accounts.SyncAllAsync(Norn.Sync.SyncTrigger.Manual, TestContext.Current.CancellationToken);
        await SyncAsync(main, summary);
        Assert.True(Assert.Single(main.SignInProblems).MissingPassword);
        Assert.True(main.HasSyncError);
    });

    [Fact]
    public Task AnEditIsSentSoonAndCountedUntilThen() => WithSyncAsync(async main =>
    {
        int syncs = 0;
        Sync = _ =>
        {
            Interlocked.Increment(ref syncs);
            return Task.FromResult(new SyncSummary([], []));
        };
        Clock.Advance(TimeSpan.FromSeconds(2));
        await UntilAsync(() => main.SyncStatusText.StartsWith("Synced", StringComparison.Ordinal), "the startup sync shown");

        main.QuickAddText = "New";
        await main.QuickAddAsync();
        Assert.Equal(("1 change not synced", ""), (main.SyncStatusText, main.PendingChangesText)); // once, not twice
        Assert.StartsWith("Synced at", main.SyncStatusTip, StringComparison.Ordinal);
        await main.ShowAsync(new TaskView.List(Inbox.Id));
        Assert.DoesNotContain("synced", Row(main, "New").ToString(), StringComparison.OrdinalIgnoreCase);
        Clock.Advance(TimeSpan.FromSeconds(3));
        await UntilAsync(() => Volatile.Read(ref syncs) == 2, "the edit's sync");
    });

    [Fact]
    public Task AfterAFailureTheChangesWaitingAreCountedBesideIt() => WithSyncAsync(async main =>
    {
        await SyncAsync(main, Failed("Home: no route to host"));
        main.QuickAddText = "New";
        await main.QuickAddAsync();
        Assert.Equal(("Sync didn't finish", "1 change not synced"), (main.SyncStatusText, main.PendingChangesText));
    });

    [Fact]
    public Task AChangeFromAnotherDeviceRefreshesTheOpenPane()
    {
        long id = AddTask(Inbox, "Report");
        return WithSyncAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            main.OpenDetail(id);
            TaskDetailViewModel before = main.Detail!;
            await SyncAsync(main, new SyncSummary([], []));
            Assert.Same(before, main.Detail); // nothing changed: what's being typed isn't disturbed

            Store.ApplyPull(Inbox.Id,
                [new ItemFromServer($"{Inbox.Href}Report.ics", "\"2\"", TestIcs.Todo("Report", "Report v2"))],
                [], new CollectionSyncState("t2", null));
            await SyncAsync(main, new SyncSummary([], []));
            await UntilAsync(() => main.Detail?.Title == "Report v2", "the pane shows the new title");
        });
    }

    [Fact]
    public Task AChangeFromElsewhereWaitsForTheTypingToEnd()
    {
        long id = AddTask(Inbox, "Report");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            main.OpenDetail(id);
            TaskDetailViewModel pane = main.Detail!;
            bool typing = true;
            main.IsTypingInDetail = () => typing;
            main.ListsChanged += (_, _) => RefreshAsync(main).Forget(); // as the window does

            Store.ApplyPull(Inbox.Id,
                [new ItemFromServer($"{Inbox.Href}Report.ics", "\"2\"", TestIcs.Todo("Report", "Report v2", "PRIORITY:1"))],
                [], new CollectionSyncState("t2", null));
            main.OnAgentChanged();
            await UntilAsync(() => Titles(main).Contains("Report v2"), "the list shows the new title");
            await main.LoadAsync();
            Assert.Same(pane, main.Detail);

            // The box loses the focus: what was typed is saved, then the rest is shown.
            typing = false;
            await pane.CommitDescriptionAsync("Half a sentence");
            Assert.NotSame(pane, main.Detail);
            Assert.Equal(("Report v2", "Half a sentence", 4), (main.Detail!.Title, main.Detail.Description, main.Detail.PriorityLevel));
        });
    }

    [Fact]
    public Task AChangeFromElsewhereIsShownWhenNothingWasTypedAfterAll()
    {
        long id = AddTask(Inbox, "Report");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            main.OpenDetail(id);
            bool typing = true;
            main.IsTypingInDetail = () => typing;
            main.ListsChanged += (_, _) => RefreshAsync(main).Forget(); // as the window does
            main.SubtaskText = "Half a subta";
            AddTask(Inbox, "Report", "PRIORITY:1");
            main.OnAgentChanged();
            await UntilAsync(() => Row(main, "Report").PriorityLevel == 4, "the list shows the priority");
            await main.LoadAsync();
            Assert.Equal(1, main.Detail!.PriorityLevel);

            typing = false;
            main.ShowStaleDetail();
            Assert.Equal(4, main.Detail.PriorityLevel);
            Assert.Equal("Half a subta", main.SubtaskText);
        });
    }

    [Fact]
    public Task AfterTheWindowClosesASyncChangesNothing() => WithSyncAsync(async main =>
    {
        TaskCompletionSource<SyncSummary> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Sync = _ => result.Task;
        Task<Norn.Sync.SyncRun<SyncSummary>> sync = Scheduler.SyncNowAsync(TestContext.Current.CancellationToken);
        await UntilAsync(() => main.IsSyncing, "syncing");
        main.Detach();
        // Listens after the view model did, so by the time this has run on the UI thread, anything
        // the view model still did about the sync has too.
        TaskCompletionSource told = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Scheduler.Completed += (_, _) => Ui.Run(told.SetResult);
        result.SetResult(Failed("Too late"));
        await sync;
        await told.Task;
        Assert.Equal("Syncing…", main.SyncStatusText);
        Assert.Empty(main.SyncErrors);
    });
}

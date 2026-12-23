using Norn.App.Services;

namespace Norn.App.Tests;

/// <summary>When reminders show, and that each shows once, across snoozes and restarts.</summary>
public sealed class ReminderServiceTests : AppTestBase
{
    private readonly RecordingNotifier _notifier = new();

    private string StateFile => Path.Combine(Path.GetDirectoryName(Database)!, "reminders.json");

    /// <summary>A task due at this time today (UTC), with a reminder then.</summary>
    private void AddReminder(string title, string time, params string[] extra) =>
        AddTask(Inbox, title, [$"DUE:20261202T{time}00Z", .. extra, "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER;RELATED=END:PT0S", "END:VALARM"]);

    /// <summary>Runs Norn's reminders, from start to quit.</summary>
    private Task WithRemindersAsync(Func<ReminderService, Task> test) => OnUiAsync(async () =>
    {
        await using ReminderService reminders = new(Ui, NewReader(), ReminderState.Load(StateFile), _notifier, Clock);
        await test(reminders);
    });

    /// <summary>Waits for a check to finish: each ends by taking away stale reminders, then showing new ones.</summary>
    private async Task CheckedAsync(Action act)
    {
        int before = _notifier.Checks;
        act();
        await UntilAsync(() => _notifier.Checks > before, "reminders checked");
    }

    /// <summary>A first start and quit, so that what comes due after this counts as missed.</summary>
    private Task RunOnceAsync() => WithRemindersAsync(reminders => CheckedAsync(reminders.Start));

    [Fact]
    public async Task TheFirstRunDoesntReplayOldReminders()
    {
        AddReminder("Old", "1100");
        await RunOnceAsync();
        Assert.Empty(_notifier.Shown);
    }

    [Fact]
    public async Task ShowsOnceWhenItsTimeComes()
    {
        AddReminder("Call bank", "1203");
        await WithRemindersAsync(async reminders =>
        {
            await CheckedAsync(reminders.Start);
            Assert.Empty(_notifier.Shown);
            await CheckedAsync(() => Clock.Advance(TimeSpan.FromMinutes(3)));
            Assert.Equal(["Call bank"], _notifier.Shown.Select(n => n.Title));
            Assert.EndsWith("· Inbox", _notifier.Shown[0].Detail, StringComparison.Ordinal);
            await CheckedAsync(() => Clock.Advance(TimeSpan.FromMinutes(5)));
            await CheckedAsync(reminders.Refresh);
        });
        await RunOnceAsync();
        Assert.Single(_notifier.Shown);
    }

    [Fact]
    public async Task ShowsWhatWasMissedWhileClosed()
    {
        await RunOnceAsync();
        AddReminder("Missed", "1210");
        Clock.Advance(TimeSpan.FromHours(1));
        await RunOnceAsync();
        Assert.Equal(["Missed"], _notifier.Shown.Select(n => n.Title));
        Assert.Empty(_notifier.Groups);
    }

    [Fact]
    public async Task GroupsMoreThanThreeMissed()
    {
        await RunOnceAsync();
        for (int i = 0; i < 4; i++) AddReminder($"Missed {i}", $"121{i}");
        Clock.Advance(TimeSpan.FromHours(1));
        await RunOnceAsync();
        Assert.Empty(_notifier.Shown);
        Assert.Equal(4, Assert.Single(_notifier.Groups).Count);
    }

    [Fact]
    public async Task ASnoozedReminderComesBackEvenAfterARestart()
    {
        AddReminder("Call bank", "1201");
        await WithRemindersAsync(async reminders =>
        {
            await CheckedAsync(reminders.Start);
            await CheckedAsync(() => Clock.Advance(TimeSpan.FromMinutes(1)));
            await CheckedAsync(() => reminders.Snooze("Call-bank", 15));
        });
        Assert.Single(_notifier.Shown);
        Clock.Advance(TimeSpan.FromMinutes(14));
        await RunOnceAsync();
        Assert.Single(_notifier.Shown);
        Clock.Advance(TimeSpan.FromMinutes(1));
        await RunOnceAsync();
        Assert.Equal(["Call bank", "Call bank"], _notifier.Shown.Select(n => n.Title));
        await RunOnceAsync();
        Assert.Equal(2, _notifier.Shown.Count);
    }

    [Fact]
    public async Task ASnoozedReminderIsDroppedOnceItsTaskIsDone()
    {
        AddReminder("Call bank", "1201");
        await WithRemindersAsync(async reminders =>
        {
            await CheckedAsync(reminders.Start);
            await CheckedAsync(() => Clock.Advance(TimeSpan.FromMinutes(1)));
            await CheckedAsync(() => reminders.Snooze("Call-bank", 5));
            Store.CompleteTask(Stored("Call bank").ItemId, Clock.GetLocalNow());
            await CheckedAsync(() => Clock.Advance(TimeSpan.FromMinutes(5)));
        });
        Assert.Single(_notifier.Shown);
        Assert.DoesNotContain("Call-bank", _notifier.StillOpen);
    }

    [Fact]
    public async Task NothingShowsBeforeItsStartedOrAfterItsStopped()
    {
        await RunOnceAsync();
        AddReminder("Call bank", "1201");
        int checks = _notifier.Checks;
        await WithRemindersAsync(async reminders =>
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            reminders.Refresh(); // the lists were read, but the startup sync isn't done
            reminders.Dispose();
            reminders.Start();
            await reminders.DisposeAsync();
        });
        Assert.Equal(checks, _notifier.Checks);
        Assert.Empty(_notifier.Shown);
    }

    [Fact]
    public Task CompleteOnAReminderCompletesTheTaskWithUndo()
    {
        AddReminder("Call bank", "1201");
        return WithMainAsync(async main =>
        {
            Assert.True(await main.CompleteFromReminderAsync("Call-bank"));
            Assert.False(Stored("Call bank").IsOpen);
            Assert.Equal("Completed “Call bank” from its reminder", main.History[0].Description);
            Assert.True(await main.CompleteFromReminderAsync("Call-bank")); // already done: still goes from the screen
            Assert.Single(main.History);
            Assert.False(await main.CompleteFromReminderAsync("no-such-task"));
        });
    }

    private sealed class RecordingNotifier : IReminderNotifier
    {
        public List<ReminderNotice> Shown { get; } = [];

        public List<IReadOnlyList<ReminderNotice>> Groups { get; } = [];

        public int Checks { get; private set; }

        public IReadOnlySet<string> StillOpen { get; private set; } = new HashSet<string>();

        public void Show(ReminderNotice notice) => Shown.Add(notice);

        public void ShowGroup(IReadOnlyList<ReminderNotice> notices) => Groups.Add(notices);

        public Task RemoveStaleAsync(IReadOnlySet<string> openUids)
        {
            StillOpen = openUids;
            Checks++;
            return Task.CompletedTask;
        }
    }
}

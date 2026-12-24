using System.Globalization;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Tests;

/// <summary>What AI agents changed: shown at once, counted until it's seen, and undone from the feed.</summary>
public sealed class AgentActivityTests : AppTestBase
{
    /// <summary>Renames a task as Huginn's tools do, through the app's writer, which then tells the window; and waits until it shows.</summary>
    private async Task RenameAsync(MainViewModel main, string from, string to)
    {
        AgentWriter writer = new AgentWriter(Accounts, Ui, main.OnAgentChanged);
        DateTimeOffset now = Clock.GetUtcNow();
        long id = Stored(from).ItemId;
        await writer.WriteAsync(store =>
        {
            IReadOnlyList<ItemSnapshot> before = store.Snapshot(id, withSubtasks: false);
            store.EditTask(id, raw => TaskEdits.Rename(raw, to, now));
            return store.RecordAgentActivity("Claude Code", "update_task", "{}", $"Renamed “{from}” to “{to}”", AgentUndo.RestoreEdits,
                before, store.Snapshot(id, withSubtasks: false), now);
        });
        await UntilAsync(() => Titles(main).Contains(to), "the list shows the change");
    }

    private Task WithInboxAsync(Func<MainViewModel, Task> test) => WithMainAsync(async main =>
    {
        main.ListsChanged += (_, _) => RefreshAsync(main).Forget(); // as the window does
        await main.ShowAsync(new TaskView.List(Inbox.Id));
        await test(main);
    });

    [Fact]
    public Task AChangeIsShownAndCountedUntilTheFeedOpens()
    {
        long id = AddTask(Inbox, "Report");
        return WithInboxAsync(async main =>
        {
            Assert.False(main.HasAgentActivity);
            main.OpenDetail(id);

            await RenameAsync(main, "Report", "Report v2");
            await UntilAsync(() => main.Detail?.Title == "Report v2", "the pane shows it too");
            Assert.True(main.HasAgentActivity);
            Assert.Equal((1, true), (main.UnseenAgentActivity, main.HasUnseenAgentActivity));
            Assert.Empty(main.AgentActivity); // read when the feed opens

            await main.OpenAgentActivityAsync();
            Assert.Equal("Renamed “Report” to “Report v2”", Assert.Single(main.AgentActivity).Description);
            Assert.False(main.HasUnseenAgentActivity);
            await main.LoadAsync();
            Assert.False(main.HasUnseenAgentActivity); // seen in the store too
        });
    }

    [Fact]
    public Task WhatArrivesWhileTheFeedIsOpenIsSeen()
    {
        AddTask(Inbox, "One");
        AddTask(Inbox, "Two");
        return WithInboxAsync(async main =>
        {
            await main.OpenAgentActivityAsync();
            await RenameAsync(main, "One", "First");
            await UntilAsync(() => main.AgentActivity.Count == 1 && Store.CountUnseenAgentActivity() == 0, "the change in the open feed, seen");

            main.CloseAgentActivity();
            await RenameAsync(main, "Two", "Second");
            await UntilAsync(() => main.UnseenAgentActivity == 1, "the change counted");
            Assert.Single(main.AgentActivity);

            await main.OpenAgentActivityAsync();
            Assert.Equal(["Renamed “Two” to “Second”", "Renamed “One” to “First”"], main.AgentActivity.Select(r => r.Description));
        });
    }

    [Fact]
    public Task AChangeIsUndoneFromTheFeedOnce()
    {
        long id = AddTask(Inbox, "Report");
        return WithInboxAsync(async main =>
        {
            await RenameAsync(main, "Report", "Report v2");
            await main.OpenAgentActivityAsync();
            AgentActivityRowViewModel row = Assert.Single(main.AgentActivity);
            Assert.True(row.CanUndo);
            Assert.Equal("Undo: Renamed “Report” to “Report v2”", row.UndoName);
            main.OpenDetail(id);

            await main.UndoAgentActivityAsync(row);
            Assert.Equal("Report", Stored("Report").Summary);
            Assert.Equal("Report", main.Detail!.Title);
            Assert.False(row.CanUndo);
            Assert.EndsWith(", undone", row.AutomationName, StringComparison.Ordinal);
            Assert.Empty(main.Toasts);

            await main.OpenAgentActivityAsync();
            Assert.False(Assert.Single(main.AgentActivity).CanUndo); // and after it's read again
        });
    }

    [Fact]
    public Task AnUndoThatWouldLoseALaterChangeIsRefused()
    {
        long id = AddTask(Inbox, "Report");
        return WithInboxAsync(async main =>
        {
            await RenameAsync(main, "Report", "Report v2");
            await main.OpenAgentActivityAsync();
            await main.SetPriorityAsync(Row(main, "Report v2"), Priority.High);

            await main.UndoAgentActivityAsync(main.AgentActivity.Single());
            NotificationViewModel notice = Assert.Single(main.Toasts);
            Assert.Equal((NoticeSeverity.Warning, "Couldn't undo that"), (notice.Severity, notice.Title));
            Assert.Contains("has changed since", notice.Message, StringComparison.Ordinal);
            Assert.True(main.AgentActivity.Single().CanUndo);
            Assert.Equal("Report v2", Store.GetTaskDetail(id)!.Task!.Summary);
        });
    }

    [Theory] // It's 1:30 AM on January 2, 2027 in Paris.
    [InlineData("2027-01-02T00:05:00Z", "1:05 AM")]
    [InlineData("2027-01-01T23:10:00Z", "12:10 AM")]
    [InlineData("2027-01-01T22:10:00Z", "Yesterday 11:10 PM")]
    [InlineData("2026-12-31T23:10:00Z", "Yesterday 12:10 AM")]
    [InlineData("2026-12-31T22:10:00Z", "Dec 31 2026, 11:10 PM")]
    [InlineData("2027-01-02T00:05:00Z", "Jan 2, 1:05 AM", 9)]
    public void AnEntrySaysWhenInTheUsersTimeZone(string at, string expected, int daysLater = 0)
    {
        Clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris"));
        Clock.SetUtcNow(new DateTimeOffset(2027, 1, 2 + daysLater, 0, 30, 0, TimeSpan.Zero));
        AgentActivity entry = new(1, DateTimeOffset.Parse(at, CultureInfo.InvariantCulture),
            "Claude Code", "update_task", "{}", "Renamed it", AgentUndo.RestoreEdits, null, Seen: false);

        AgentActivityRowViewModel row = new(entry, Clock, CultureInfo.GetCultureInfo("en-US"));

        // Some systems put a narrow no-break space before AM and PM.
        Assert.Equal($"Claude Code · {expected}", row.Header.Replace('\u202F', ' '));
        Assert.Equal($"{row.Header}: Renamed it", row.AutomationName);
    }
}

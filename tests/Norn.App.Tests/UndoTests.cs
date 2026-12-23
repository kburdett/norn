using Norn.App.ViewModels;
using Norn.Core.Tasks;

namespace Norn.App.Tests;

/// <summary>The session's undo history: what goes in it, and what undoing puts back.</summary>
public sealed class UndoTests : AppTestBase
{
    [Fact]
    public Task CompletingCanBeUndone()
    {
        AddTask(Inbox, "Pay bill");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            Assert.False(main.CanUndo);
            Assert.Equal("Nothing to undo", main.UndoLabel);

            await main.ToggleCompletedAsync(Row(main, "Pay bill"));
            Assert.False(Stored("Pay bill").IsOpen);
            Assert.Equal("Undo: Completed “Pay bill”", main.UndoLabel);
            Assert.Equal("Completed “Pay bill”", main.CompletedNotice);

            await main.UndoAsync();
            Assert.True(Stored("Pay bill").IsOpen);
            Assert.False(main.CanUndo);
            Assert.True(Assert.Single(main.History).IsUndone);
            Assert.Equal("", main.CompletedNotice);
            await RefreshAsync(main);
            Assert.False(Row(main, "Pay bill").IsCompleted);
        });
    }

    [Fact]
    public Task TheCompletedNoticeGoesAfterEightSeconds()
    {
        AddTask(Inbox, "Pay bill");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.ToggleCompletedAsync(Row(main, "Pay bill"));
            Clock.Advance(TimeSpan.FromSeconds(7));
            await Task.Yield();
            Assert.NotEqual("", main.CompletedNotice);
            Clock.Advance(TimeSpan.FromSeconds(1));
            await UntilAsync(() => main.CompletedNotice.Length == 0, "the notice gone");
            Assert.True(main.CanUndo); // from the history
        });
    }

    [Fact]
    public Task UndoTwiceInARowUndoesTwoChanges()
    {
        AddTask(Inbox, "One");
        AddTask(Inbox, "Two");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.ToggleCompletedAsync(Row(main, "One"));
            await main.ToggleCompletedAsync(Row(main, "Two"));
            await Task.WhenAll(main.UndoAsync(), main.UndoAsync());
            Assert.True(Stored("One").IsOpen);
            Assert.True(Stored("Two").IsOpen);
            Assert.False(main.CanUndo);
        });
    }

    [Fact]
    public Task CompletingAgainBeforeItsSavedDoesNothing()
    {
        AddTask(Inbox, "Take out bins", "DTSTART;VALUE=DATE:20261202", "DUE;VALUE=DATE:20261202", "RRULE:FREQ=WEEKLY");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            TaskRowViewModel row = Row(main, "Take out bins");
            await Task.WhenAll(main.ToggleCompletedAsync(row), main.ToggleCompletedAsync(row), main.ToggleCompletedAsync(row));
            Assert.Equal("2026-12-09", Stored("Take out bins").Due);
            Assert.Single(main.History);

            await RefreshAsync(main);
            await main.ToggleCompletedAsync(Row(main, "Take out bins")); // once it's shown, it can be again
            Assert.Equal("2026-12-16", Stored("Take out bins").Due);
        });
    }

    [Fact]
    public Task ARepeatingTaskSaysWhereItWent()
    {
        AddTask(Inbox, "Take out bins", "DUE;VALUE=DATE:20261202", "RRULE:FREQ=WEEKLY");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.ToggleCompletedAsync(Row(main, "Take out bins"));
            Assert.Equal("2026-12-09", Stored("Take out bins").Due);
            Assert.Matches(@"^Completed “Take out bins” \(next due .*Dec 9\)$", main.History[0].Description);
            await main.UndoAsync();
            Assert.Equal("2026-12-02", Stored("Take out bins").Due);
        });
    }

    [Fact]
    public Task UndoGoesBackThroughTheChangesNewestFirst()
    {
        AddTask(Inbox, "One");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.SetPriorityAsync(Row(main, "One"), Priority.High);
            await main.RescheduleAsync(Row(main, "One"), new DateOnly(2026, 12, 3));
            Assert.Equal(["Changed when “One” is due", "Changed the priority of “One”"], main.History.Select(e => e.Description));

            await main.UndoAsync();
            Assert.Null(Stored("One").Due);
            await RefreshAsync(main);
            Assert.Equal(Priority.High, Row(main, "One").PriorityLevel);
            await main.UndoAsync();
            await RefreshAsync(main);
            Assert.Equal(Priority.None, Row(main, "One").PriorityLevel);
            await main.UndoAsync(); // nothing left
            Assert.All(main.History, e => Assert.True(e.IsUndone));
        });
    }

    [Fact]
    public Task DeletingATaskTakesItsSubtasksAndUndoBringsAllBack()
    {
        long parent = AddTask(Inbox, "Trip");
        AddTask(Inbox, "Book hotel", "RELATED-TO:Trip");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            main.OpenDetail(parent);
            await main.DeleteTaskAsync(parent, "Trip");
            await RefreshAsync(main);
            Assert.Empty(main.Tasks);
            Assert.Null(main.Detail);
            Assert.Equal("Deleted “Trip” and 1 subtask(s)", main.History[0].Description);
            await main.UndoAsync();
            await RefreshAsync(main);
            Assert.Equal(["Trip", "Book hotel"], Titles(main));
        });
    }

    [Fact]
    public Task DeletingTheCompletedTasksIsOneUndo()
    {
        AddTask(Inbox, "Done 1", "STATUS:COMPLETED", "COMPLETED:20261201T080000Z");
        AddTask(Inbox, "Done 2", "STATUS:COMPLETED", "COMPLETED:20261201T090000Z");
        AddTask(Inbox, "Open");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.DeleteCompletedAsync();
            Assert.Equal(["Open"], Store.GetTasks().Select(t => t.Summary));
            Assert.Equal("Deleted 2 completed tasks from “Inbox”", Assert.Single(main.History).Description);
            await main.UndoAsync();
            Assert.Equal(3, Store.GetTasks().Count);
        });
    }

    [Fact]
    public Task MovingAndAddingCanBeUndone()
    {
        long id = AddTask(Inbox, "Report");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.MoveTaskAsync(id, "Report", Work.Id);
            Assert.Equal("Moved “Report” to Work", main.History[0].Description);
            Assert.Equal(Work.Id, Stored("Report").CalendarId);
            await main.UndoAsync();
            Assert.Equal(Inbox.Id, Stored("Report").CalendarId);

            main.QuickAddText = "New one";
            await main.QuickAddAsync();
            Assert.Equal("Added “New one” to Inbox", main.History[0].Description);
            await main.UndoAsync();
            await RefreshAsync(main);
            Assert.Equal(["Report"], Titles(main));
        });
    }

    [Fact]
    public Task AnUndoThatFailsSaysSoAndCanBeTriedAgain()
    {
        AddTask(Inbox, "Report");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.SetPriorityAsync(Row(main, "Report"), Priority.Low);
            Store.UpsertCollection(AccountId, Inbox.Href, "Inbox", null, true, false, isReadOnly: true);
            await main.UndoAsync();
            Assert.Equal("Couldn't undo that", Assert.Single(main.Toasts).Title);
            Assert.True(main.CanUndo);
        });
    }

    [Fact]
    public Task OnlyTheLastFiftyChangesAreKept()
    {
        AddTask(Inbox, "Report");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            for (int i = 0; i < 51; i++) await main.SetPriorityAsync(Row(main, "Report"), i % 2 == 0 ? Priority.High : Priority.Low);
            Assert.Equal(50, main.History.Count);
        });
    }
}

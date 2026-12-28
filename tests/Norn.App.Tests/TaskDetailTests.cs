using System.Globalization;
using Norn.App.ViewModels;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Tests;

/// <summary>The detail pane's fields: what they show, and what they save. It's Wednesday, December 2, 2026.</summary>
public sealed class TaskDetailTests : AppTestBase
{
    private const string Due = "DUE;VALUE=DATE:20261204";

    /// <summary>Opens the pane on a new task, "Report", in the inbox.</summary>
    private Task WithPaneAsync(string[] extra, Func<MainViewModel, TaskDetailViewModel, Task> test)
    {
        long id = AddTask(Inbox, "Report", extra);
        return WithMainAsync(main =>
        {
            main.OpenDetail(id);
            return test(main, main.Detail!);
        });
    }

    /// <summary>The pane's task as the store has it now.</summary>
    private TaskFields Saved(TaskDetailViewModel pane) => Store.GetTaskDetail(pane.ItemId)!.Task!;

    private static DateTimeOffset Day(int year, int month, int day) => new(new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local));

    // ---- Reminders ----

    [Fact]
    public Task RemindersAreAddedAndRemovedOneAtATime() => WithPaneAsync([Due], async (main, pane) =>
    {
        Assert.Equal("None", pane.RemindersText);
        Assert.Equal(ReminderText.PresetOffsets.Count, pane.Presets.Count);

        TaskAlarm quarter = pane.Presets.Single(p => p.OffsetSeconds == -15 * 60);
        await pane.AddReminderAsync(quarter);
        await pane.AddReminderAsync(quarter); // set already
        Assert.Equal("15 minutes before due", pane.RemindersText);
        Assert.DoesNotContain(quarter, pane.Presets);
        Assert.Equal([quarter], Saved(pane).Alarms);
        Assert.Single(main.History);

        await pane.AddReminderAsync(pane.Presets[0]);
        Assert.Equal("15 minutes before due and 1 more", pane.RemindersText);
        await pane.RemoveReminderAsync(quarter);
        await pane.RemoveReminderAsync(quarter); // gone already
        Assert.Equal("At due time", pane.RemindersText);
        Assert.Equal(0, Assert.Single(Saved(pane).Alarms).OffsetSeconds);
        Assert.Equal(3, main.History.Count);
    });

    [Fact]
    public Task AReminderAtASetTimeIsInTheUsersTimeZone()
    {
        Clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
        return WithPaneAsync([], async (_, pane) =>
        {
            await pane.AddReminderAtAsync(new DateOnly(2026, 12, 9), new TimeOnly(9, 0));
            Assert.Equal("2026-12-09T14:00:00Z", Assert.Single(Saved(pane).Alarms).AbsoluteUtc);
            Assert.Contains("Dec 9, 9:00", pane.RemindersText, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("DTSTART;VALUE=DATE:20261204", "END", "START", "15 minutes before due (no due date)")]
    [InlineData(Due, "START", "END", "15 minutes before start (no start date)")]
    [InlineData(Due, "END", "END", "15 minutes before due")]
    public Task AReminderWhoseDateIsMissingSaysSo(string date, string related, string presetsFollow, string expected) =>
        WithPaneAsync([date, "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Report", $"TRIGGER;RELATED={related}:-PT15M", "END:VALARM"], (_, pane) =>
        {
            Assert.Equal(expected, pane.DescribeReminder(Assert.Single(pane.Reminders)));
            Assert.All(pane.Presets, p => Assert.Equal(presetsFollow, p.Related));
            return Task.CompletedTask;
        });

    [Fact]
    public Task WithoutADateThereAreNoQuickReminders() => WithPaneAsync([], (_, pane) =>
    {
        Assert.Null(pane.PresetAnchor);
        Assert.Empty(pane.Presets);
        return Task.CompletedTask;
    });

    // ---- Location ----

    [Fact]
    public Task ALocationIsSavedOnceAndCanBeRemoved()
    {
        Settings.MapProvider = MapProvider.OpenStreetMap;
        return WithPaneAsync([], async (main, pane) =>
        {
            Assert.Equal(("None", false, "Open in OpenStreetMap"), (pane.LocationText, pane.HasMapLink, pane.MapLinkTip));
            Assert.False(await pane.CommitLocationAsync("the café on the corner"));
            Assert.Empty(main.History);

            Assert.True(await pane.CommitLocationAsync("38.8976841, -77.0365739"));
            Assert.Equal("38.897684, -77.036574", pane.LocationText);
            Assert.Equal("www.openstreetmap.org", pane.MapLink!.Host);
            Assert.Equal(new GeoPoint(38.897684, -77.036574), Saved(pane).Geo);
            Assert.True(await pane.CommitLocationAsync("38.8976841, -77.0365739")); // the same place, to six decimals
            Assert.Single(main.History);

            await pane.RemoveLocationAsync();
            Assert.Equal(("None", false), (pane.LocationText, pane.HasGeo));
            Assert.Null(Saved(pane).Geo);
        });
    }

    [Fact]
    public Task APlaceNameIsSearchedForUnlessThereAreCoordinates() => WithPaneAsync(["LOCATION:City Hall"], async (_, pane) =>
    {
        Assert.Equal("City Hall", pane.LocationText);
        Assert.EndsWith("query=City%20Hall", pane.MapLink!.AbsoluteUri, StringComparison.Ordinal);
        await pane.CommitLocationAsync("1.5, 2.5");
        Assert.Equal("1.5, 2.5", pane.LocationText);
        Assert.Equal("City Hall", Saved(pane).Location);
    });

    [Theory]
    [InlineData("38.8977, -77.0365", "38.8977, -77.0365")]
    [InlineData("", "Paste coordinates")]
    [InlineData("https://maps.app.goo.gl/abc123", "Short links need Google")]
    [InlineData("City Hall", "Couldn't find coordinates")]
    public void TheLocationBoxSaysWhatItUnderstood(string text, string expected)
    {
        (GeoPoint? point, string message) = TaskDetailViewModel.ReadLocation(text);
        Assert.StartsWith(expected, message, StringComparison.Ordinal);
        Assert.Equal(message == expected, point is not null);
    }

    // ---- The start picker's quick choices ----

    [Theory]
    [InlineData("DUE:20261204T170000Z", "Due time", "Fri, Dec 4, 5:00 PM", "Thu, Dec 3, 5:00 PM")]
    [InlineData(Due, "Due date", "Fri, Dec 4", "Thu, Dec 3")]
    public Task TheStartCanFollowTheDueDate(string due, string label, string whenDue, string dayBefore) => WithPaneAsync([due], async (_, pane) =>
    {
        Assert.Equal(label, pane.StartAtDueLabel);
        await pane.StartWhenDueAsync();
        Assert.Equal(whenDue, pane.StartText.Replace('\u202F', ' '));
        await pane.StartDayBeforeAsync();
        Assert.Equal(dayBefore, pane.StartText.Replace('\u202F', ' '));
        Assert.StartsWith("2026-12-03", Saved(pane).Start!.Value, StringComparison.Ordinal);
        await pane.PickStartTimeAsync(TimeSpan.FromHours(9));
        await pane.StartTodayAsync(); // keeps its time
        Assert.Equal("Wed, Dec 2, 9:00 AM", pane.StartText.Replace('\u202F', ' '));
    });

    [Fact]
    public Task WithoutADueDateOnlyTodayIsAChoice() => WithPaneAsync([], async (main, pane) =>
    {
        await pane.StartWhenDueAsync();
        await pane.StartDayBeforeAsync();
        Assert.Empty(main.History);
        await pane.StartTodayAsync();
        Assert.Equal("Wed, Dec 2", pane.StartText);
    });

    [Fact]
    public Task AnOverdueTaskCantStartToday() => WithPaneAsync(["DUE;VALUE=DATE:20261130"], async (main, pane) =>
    {
        await pane.StartTodayAsync();
        Assert.Equal(("None", "The start date can't be after the due date."), (pane.StartText, pane.Problem));
        Assert.Empty(main.History);
    });

    // ---- Title, notes, categories, priority ----

    [Fact]
    public Task ATitleIsTrimmedAndCantBeEmptied() => WithPaneAsync([], async (main, pane) =>
    {
        Assert.False(pane.IsNewTitle(" Report "));
        await pane.CommitTitleAsync("  ");
        Assert.Equal("Report", pane.Title);
        await pane.CommitTitleAsync(" Report ");
        Assert.Empty(main.History);

        Assert.True(pane.IsNewTitle("Final report"));
        await pane.CommitTitleAsync(" Final report ");
        Assert.Equal("Final report", Saved(pane).Summary);
        Assert.Single(main.History);
    });

    [Fact]
    public Task NotesAreShownFormattedOnceTheBoxIsLeft() => WithPaneAsync([], async (main, pane) =>
    {
        Assert.True(pane.IsEditingNotes); // empty: somewhere to type
        await pane.CommitDescriptionAsync("One\rTwo", keepEditing: true); // WinUI's line ends
        Assert.Equal((true, false), (pane.IsEditingNotes, pane.CanStartEditingNotes));
        Assert.Equal("One\nTwo", Saved(pane).Description);

        await pane.CommitDescriptionAsync("One\r\nTwo");
        Assert.Equal((false, true), (pane.IsEditingNotes, pane.CanStartEditingNotes));
        Assert.NotEmpty(pane.NoteBlocks);
        Assert.Single(main.History);

        await pane.CommitDescriptionAsync("");
        Assert.True(pane.IsEditingNotes);
        Assert.True(string.IsNullOrEmpty(Saved(pane).Description));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WhatsTypedIsSavedToItsOwnTaskWhenThePaneLeavesIt(bool toAnotherTask) => WithPaneAsync([], async (main, pane) =>
    {
        long other = AddTask(Work, "Other");
        main.SaveTypedAsync = async leaving =>
        {
            await leaving.CommitTitleAsync("Final report");
            await leaving.CommitDescriptionAsync("Page one\rPage two");
        };

        if (toAnotherTask) main.OpenDetail(other);
        else main.CloseDetail();

        await UntilAsync(() => Saved(pane) is { Summary: "Final report", Description: "Page one\nPage two" }, "the typing was saved");
        Assert.Equal(toAnotherTask ? other : null, main.Detail?.ItemId);
        Assert.Equal("Other", Store.GetTaskDetail(other)!.Task!.Summary);
    });

    [Fact]
    public Task TypingInATaskThatsGoneIsntSaved() => WithPaneAsync([], async (main, pane) =>
    {
        bool asked = false;
        main.SaveTypedAsync = _ =>
        {
            asked = true;
            return Task.CompletedTask;
        };
        await main.DeleteTaskAsync(pane.ItemId, pane.Title);
        Assert.Null(main.Detail);
        Assert.False(asked);
    });

    [Theory]
    [InlineData("One\rTwo", false)]
    [InlineData("One\r\nTwo", false)]
    [InlineData("One\rTwo ", true)]
    public Task OnlyChangedNotesAreNew(string typed, bool isNew) => WithPaneAsync(["DESCRIPTION:One\\nTwo"], (_, pane) =>
    {
        Assert.Equal(isNew, pane.IsNewDescription(typed));
        return Task.CompletedTask;
    });

    [Fact]
    public Task CategoriesAreSavedWithoutRepeats() => WithPaneAsync(["CATEGORIES:Home"], async (main, pane) =>
    {
        Assert.Equal("Home", pane.CategoriesText);
        await pane.CommitCategoryListAsync(["Home"]);
        Assert.Empty(main.History);

        await pane.CommitCategoriesAsync("Home, Errands,, errands ");
        Assert.Equal("Home, Errands", pane.CategoriesText);
        Assert.Equal(["Home", "Errands"], pane.CategoryList);
        Assert.Equal(["Home", "Errands"], Saved(pane).Categories);

        await pane.CommitCategoryListAsync([]);
        Assert.Equal("None", pane.CategoriesText);
        Assert.Empty(Saved(pane).Categories);
    });

    [Fact]
    public Task AnotherAppsPriorityIsKeptUntilTheLevelChanges() => WithPaneAsync(["PRIORITY:2"], async (_, pane) =>
    {
        Assert.Equal(Priority.High, pane.PriorityLevel);
        await pane.CommitPriorityAsync(Priority.High);
        await pane.CommitPriorityAsync(Priority.High + 1); // not a level
        Assert.Equal(2, Saved(pane).Priority);
        await pane.CommitPriorityAsync(Priority.Low);
        Assert.Equal(Priority.ToRfc(Priority.Low), Saved(pane).Priority);
    });

    // ---- Dates ----

    [Fact]
    public Task DatesAndTimesArePickedAndCleared() => WithPaneAsync([Due], async (_, pane) =>
    {
        Assert.Equal(("Fri, Dec 4", "None"), (pane.DueText, pane.StartText));
        await pane.PickDueTimeAsync(new TimeSpan(17, 0, 0));
        Assert.Equal("Fri, Dec 4, 5:00 PM", pane.DueText.Replace('\u202F', ' '));
        await pane.PickDueDateAsync(null); // the calendar deselecting the old day
        await pane.PickDueDateAsync(Day(2027, 1, 5));
        Assert.Equal("Tue, Jan 5, 2027, 5:00 PM", pane.DueText.Replace('\u202F', ' '));
        Assert.StartsWith("2027-01-05T17:00", Stored("Report").Due, StringComparison.Ordinal);

        await pane.PickStartTimeAsync(new TimeSpan(8, 0, 0)); // no day to go with it
        Assert.False(pane.HasStartTime);
        await pane.PickStartDateAsync(Day(2027, 1, 4));
        await pane.PickStartTimeAsync(new TimeSpan(8, 0, 0));
        Assert.True(pane.HasStartTime);
        await pane.ClearStartTimeCommand.ExecuteAsync(null);
        Assert.Equal(("Mon, Jan 4, 2027", "2027-01-04"), (pane.StartText, Stored("Report").Start));
        Assert.False(pane.HasProblem);
    });

    [Fact]
    public Task DatesInTheWrongOrderAreRefusedAndPutBack() => WithPaneAsync(["DTSTART;VALUE=DATE:20261203", Due], async (main, pane) =>
    {
        await pane.PickDueDateAsync(Day(2026, 12, 2));
        Assert.Equal(("The due date can't be before the start date.", "Fri, Dec 4"), (pane.Problem, pane.DueText));
        await pane.PickStartDateAsync(Day(2026, 12, 5));
        Assert.Equal(("The start date can't be after the due date.", "Thu, Dec 3"), (pane.Problem, pane.StartText));
        Assert.Empty(main.History);

        await pane.PickStartDateAsync(Day(2026, 12, 4));
        Assert.False(pane.HasProblem);
        Assert.Equal("2026-12-04", Stored("Report").Start);
    });

    [Fact]
    public Task QuickDatesKeepTheTimeAndMoveTheStartIfTheyMust() =>
        WithPaneAsync(["DTSTART;VALUE=DATE:20261204", "DUE:20261204T170000Z"], async (main, pane) =>
        {
            await pane.MoveDueToAsync(pane.NextWeek);
            Assert.Equal(("Mon, Dec 7, 5:00 PM", "Fri, Dec 4"), (pane.DueText.Replace('\u202F', ' '), pane.StartText));
            await pane.MoveDueToAsync(pane.NextWeek); // there already
            Assert.Single(main.History);

            await pane.MoveDueToAsync(pane.Tomorrow);
            Assert.Equal(("Thu, Dec 3, 5:00 PM", false), (pane.DueText.Replace('\u202F', ' '), pane.HasProblem));
            Assert.StartsWith("2026-12-03T17:00", Stored("Report").Due, StringComparison.Ordinal);
            Assert.True(string.CompareOrdinal(Stored("Report").Start, "2026-12-03") <= 0);
        });

    [Fact]
    public Task ARepeatingTaskKeepsADate() => WithPaneAsync([Due, "RRULE:FREQ=DAILY"], async (main, pane) =>
    {
        await pane.ClearDueCommand.ExecuteAsync(null);
        Assert.StartsWith("A repeating task needs a date.", pane.Problem, StringComparison.Ordinal);
        Assert.Equal("Fri, Dec 4", pane.DueText);
        Assert.Empty(main.History);
    });

    // ---- What can't be changed ----

    [Fact]
    public Task AReadOnlyListsTaskSaysWhyItCantBeChanged()
    {
        StoredCalendar shared = AddList("Shared", isReadOnly: true);
        long id = AddTask(shared, "Theirs");
        return WithMainAsync(main =>
        {
            main.OpenDetail(id);
            TaskDetailViewModel pane = main.Detail!;
            Assert.Equal((false, false, false), (pane.IsEditable, pane.CanStartEditingNotes, pane.CanEditRepeat));
            Assert.Equal("“Shared” is read-only, so this task can't be changed.", pane.ReadOnlyReason);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ATaskThatCantBeReadSaysSo()
    {
        TaskDetailViewModel pane = Pane(new TaskDetail(1, null, "Inbox", IsReadOnly: false, LocalStates.Clean, "there's no UID"));
        Assert.Equal((false, "Norn couldn't read this task: there's no UID", ""), (pane.IsEditable, pane.ReadOnlyReason, pane.Title));
    }

    [Fact]
    public Task ATaskCanMoveToTheAccountsOtherWritableLists()
    {
        AddList("Shared", isReadOnly: true);
        long other = Store.UpsertAccount(new Uri("https://other.example.com/"), "norn", null, null).Id;
        Store.UpsertCollection(other, "/cal/elsewhere/", "Elsewhere", null, true, false, false);
        return WithPaneAsync([], (main, _) =>
        {
            Assert.Equal(["Work"], main.MoveTargets(main.PaneRow()!).Select(l => l.Name));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task ThePaneNamesItsTasksList() => WithPaneAsync([], async (main, pane) =>
    {
        Assert.Equal(("Inbox", ""), (pane.ListName, pane.ListColor));

        await main.MoveTaskAsync(pane.ItemId, pane.Title, Work.Id, fromList: false);
        Assert.Equal("Work", main.Detail!.ListName);

        StoredCalendar work = Work;
        Store.UpsertCollection(work.AccountId, work.Href, "Office", "#FF0000", true, false, false);
        await main.OnListEditedAsync();
        Assert.Equal(("Office", "#FF0000"), (main.Detail!.ListName, main.Detail.ListColor));
    });

    // ---- Conflicts ----

    private TaskDetailViewModel Pane(TaskDetail detail) =>
        new(detail, (_, _) => throw new InvalidOperationException("Nothing should be saved."), CultureInfo.GetCultureInfo("en-US"), Clock, MapProvider.Google);

    [Theory]
    [InlineData("update", true, false, "Deleted on the server", "Restore mine", "Let it go", true)]
    [InlineData("create", true, false, "Deleted on the server", "Restore mine", "Let it go", true)]
    [InlineData("create", false, false, "Already on the server", "Replace it with mine", "Use the server's", true)]
    [InlineData("delete", false, false, "Changed on the server", "Delete anyway", "Keep the server's", true)]
    [InlineData("move", false, true, "Already in this list on the server", "Finish the move", "", false)]
    [InlineData("move", false, false, "Changed in its old list", "Finish the move", "", false)]
    [InlineData("update", false, false, "Changed here and on the server", "Keep mine", "Use the server's", true)]
    public void AConflictSaysWhatHappenedAndWhatCanBeDone(
        string operation, bool isGone, bool addressTaken, string title, string mine, string server, bool canUseServer)
    {
        string ics = TestIcs.Todo("report", "Report");
        TaskDetailViewModel pane = Pane(new TaskDetail(1, IcsItemParser.Parse(ics).Task, "Inbox", IsReadOnly: false, LocalStates.Conflict, null));

        pane.SetConflicts(null,
            new ConflictVersions(ics, isGone ? null : ics) { Operation = operation, AddressTaken = addressTaken },
            ics, CultureInfo.InvariantCulture);

        Assert.True(pane.HasBlockedConflict);
        Assert.NotEmpty(pane.BlockedMessage);
        Assert.Equal((title, mine, server, canUseServer), (pane.BlockedTitle, pane.KeepMineLabel, pane.UseServerLabel, pane.CanUseServer));
    }

    /// <summary>The task is renamed here, and the server turns out to have deleted it.</summary>
    private async Task WithDeletedOnTheServerAsync(Func<MainViewModel, Task> test)
    {
        long id = AddTask(Inbox, "Report");
        Store.EditTask(id, raw => TaskEdits.Rename(raw, "Report, mine", Clock.GetUtcNow()));
        Assert.True(Store.MarkConflict(Assert.Single(Store.GetPendingChanges(Inbox.Id, Clock.GetUtcNow())), null, null, "It was deleted on the server."));
        await WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            Assert.Equal((true, false), (main.Detail!.HasBlockedConflict, main.Detail.IsEditable));
            await test(main);
        });
    }

    [Fact]
    public Task KeepingMineMakesTheTaskEditableAgain() => WithDeletedOnTheServerAsync(async main =>
    {
        await main.KeepMineCommand.ExecuteAsync(null);
        Assert.Equal((false, true, "Report, mine"), (main.Detail!.HasBlockedConflict, main.Detail.IsEditable, main.Detail.Title));
        Assert.Equal("create", Assert.Single(Store.GetOutbox()).Operation);
    });

    [Fact]
    public Task TakingTheServersDeletionClosesThePane() => WithDeletedOnTheServerAsync(async main =>
    {
        await main.UseServersCommand.ExecuteAsync(null);
        Assert.Null(main.Detail);
        Assert.Empty(Store.GetTasks());
        Assert.Empty(Store.GetOutbox());
    });

    [Theory]
    [InlineData(true, "Mine")]
    [InlineData(false, "Theirs")]
    public Task AValueKeptAsideIsUsedOrDropped(bool useMine, string expected)
    {
        long id = AddTask(Inbox, "Report");
        Store.EditTask(id, raw => TaskEdits.Rename(raw, "Mine", Clock.GetUtcNow()));
        OutboxEntry sent = Assert.Single(Store.GetPendingChanges(Inbox.Id, Clock.GetUtcNow()));
        string theirs = TestIcs.Todo("Report", "Theirs");
        Store.ApplyMerge(sent, "\"2\"", theirs, TaskMerge.Merge(sent.BaseIcs, sent.RawIcs, theirs, Clock.GetUtcNow()));
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            Assert.Equal((true, "Theirs"), (main.Detail!.HasConflictCopy, main.Detail.Title));
            Assert.Equal("Title: yours “Mine” · server “Theirs”", main.Detail.ConflictCopyText);

            await (useMine ? main.ApplyConflictCopyCommand : main.DiscardConflictCopyCommand).ExecuteAsync(null);
            Assert.Equal((false, expected), (main.Detail!.HasConflictCopy, main.Detail.Title));
            Assert.Null(Store.GetConflictCopy(id));
        });
    }
}

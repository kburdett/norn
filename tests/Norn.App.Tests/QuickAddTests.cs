using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Tests;

/// <summary>Where quick add puts a task, and what it fills in from the view.</summary>
public sealed class QuickAddTests : AppTestBase
{
    private async Task<StoredTask> AddAsync(MainViewModel main, TaskView view, string text, string title)
    {
        await main.ShowAsync(view);
        main.QuickAddText = text;
        await main.QuickAddAsync();
        Assert.Equal("", main.QuickAddText);
        return Stored(title);
    }

    [Fact]
    public Task GoesToTheListBeingViewed() => WithMainAsync(async main =>
    {
        StoredTask added = await AddAsync(main, new TaskView.List(Work.Id), "Write report", "Write report");
        Assert.Equal(Work.Id, added.CalendarId);
        Assert.Null(added.Due);
        await RefreshAsync(main);
        Assert.Equal(["Write report"], Titles(main));
    });

    [Fact]
    public Task GoesToTheNamedListWhateverIsViewed() => WithMainAsync(async main =>
        Assert.Equal(Inbox.Id, (await AddAsync(main, new TaskView.List(Work.Id), "Call mom #Inbox", "Call mom")).CalendarId));

    [Fact]
    public Task GoesToTheDefaultListFromAViewThatMixesLists() => WithMainAsync(async main =>
    {
        Settings.DefaultListId = Work.Id;
        Assert.Equal(Work.Id, (await AddAsync(main, new TaskView.Smart(SmartList.All), "Plan", "Plan")).CalendarId);
    });

    [Fact]
    public Task GoesToTheFirstListThatCanBeWrittenToWithNoDefault()
    {
        StoredCalendar shared = AddList("Archive", isReadOnly: true);
        Settings.DefaultListId = shared.Id; // it was writable when it was chosen
        return WithMainAsync(async main =>
        {
            Assert.Equal("Archive", main.Lists[0].Name);
            Assert.Equal(Inbox.Id, (await AddAsync(main, new TaskView.List(shared.Id), "Plan", "Plan")).CalendarId);
        });
    }

    [Fact]
    public Task InTodayATaskIsDueToday() => WithMainAsync(async main =>
    {
        Assert.Equal("2026-12-02", (await AddAsync(main, new TaskView.Smart(SmartList.Today), "Water plants", "Water plants")).Due);
        Assert.Equal("2026-12-04", (await AddAsync(main, new TaskView.Smart(SmartList.Today), "Pay rent fri", "Pay rent")).Due);
        await RefreshAsync(main);
        Assert.Equal(["Water plants"], Titles(main));
    });

    [Fact]
    public Task InFocusATaskGoesInFocus() => WithMainAsync(async main =>
    {
        Assert.Equal("Focus", (await AddAsync(main, new TaskView.Smart(SmartList.Focus), "Buy milk", "Buy milk")).Categories);
        await RefreshAsync(main);
        Assert.Equal(["Buy milk"], Titles(main));
    });

    [Fact]
    public Task InACategoryATaskGetsIt() => WithMainAsync(async main =>
    {
        TaskView errands = new TaskView.Category("Errands");
        Assert.Equal("Errands", (await AddAsync(main, errands, "Buy milk", "Buy milk")).Categories);
        Assert.Equal("errands", (await AddAsync(main, errands, "Buy tea %errands", "Buy tea")).Categories);
    });

    [Fact]
    public Task ThePreviewSaysWhatWasUnderstoodAndWhereItGoes() => WithMainAsync(async main =>
    {
        await main.ShowAsync(new TaskView.List(Work.Id));
        main.QuickAddText = "Pay rent fri";
        Assert.StartsWith("Due Fri", main.QuickAddPreview, StringComparison.Ordinal);
        Assert.EndsWith("→ Work", main.QuickAddPreview, StringComparison.Ordinal);
        await main.ShowAsync(new TaskView.List(Inbox.Id)); // the view decides the list
        Assert.EndsWith("→ Inbox", main.QuickAddPreview, StringComparison.Ordinal);
        main.QuickAddText = "";
        Assert.Equal("", main.QuickAddPreview);
    });

    [Fact]
    public Task NeedsATitle() => WithMainAsync(async main =>
    {
        main.QuickAddText = "tomorrow";
        await main.QuickAddAsync();
        Assert.Equal("Add a title as well", main.QuickAddPreview);
        Assert.Equal("tomorrow", main.QuickAddText);
        Assert.Empty(Store.GetTasks());
    });

    [Fact]
    public Task WhatWasTypedStaysWhenItCantBeSaved() => WithMainAsync(async main =>
    {
        await main.ShowAsync(new TaskView.List(Work.Id));
        Store.UpsertCollection(AccountId, Work.Href, "Work", null, true, false, isReadOnly: true); // a sync just found this
        main.QuickAddText = "Write report";
        await main.QuickAddAsync();
        Assert.Equal("Write report", main.QuickAddText);
        NotificationViewModel notice = Assert.Single(main.Toasts);
        Assert.Equal((NoticeSeverity.Error, "Couldn't add the task"), (notice.Severity, notice.Title));
        Assert.False(main.CanUndo);
    });

    [Fact]
    public Task EnterTwiceAddsTheTaskOnce() => WithMainAsync(async main =>
    {
        await main.ShowAsync(new TaskView.List(Work.Id));
        main.QuickAddText = "Buy milk";
        Task first = main.QuickAddAsync(), again = main.QuickAddAsync();
        main.QuickAddText = "Call mom"; // the next one, typed while the first is saved
        await Task.WhenAll(first, again);
        Assert.Equal("Buy milk", Assert.Single(Store.GetTasks()).Summary);
        Assert.Equal("Call mom", main.QuickAddText);
        Assert.Single(main.History);
    });

    [Fact]
    public Task WhatWasTypedNextIsKeptOverWhatCouldntBeSaved() => WithMainAsync(async main =>
    {
        await main.ShowAsync(new TaskView.List(Work.Id));
        Store.UpsertCollection(AccountId, Work.Href, "Work", null, true, false, isReadOnly: true);
        main.QuickAddText = "Write report";
        Task adding = main.QuickAddAsync();
        main.QuickAddText = "Call mom";
        await adding;
        Assert.Equal("Call mom", main.QuickAddText);
    });

    [Fact]
    public Task EnterTwiceAddsTheSubtaskOnce()
    {
        long parent = AddTask(Work, "Trip");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            main.OpenDetail(parent);
            main.SubtaskText = "Book hotel";
            Task first = main.AddSubtaskAsync(), again = main.AddSubtaskAsync();
            main.SubtaskText = "Pack";
            await Task.WhenAll(first, again);
            Assert.Equal(["Book hotel"], main.PaneSubtasks.Select(r => r.Title));
            Assert.Equal("Pack", main.SubtaskText);
        });
    }

    [Fact]
    public Task ASubtaskThatCantBeSavedComesBack()
    {
        long parent = AddTask(Work, "Trip");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            main.OpenDetail(parent);
            Store.UpsertCollection(AccountId, Work.Href, "Work", null, true, false, isReadOnly: true);
            main.SubtaskText = "Book hotel";
            await main.AddSubtaskAsync();
            Assert.Equal("Book hotel", main.SubtaskText);
        });
    }

    [Fact]
    public Task ASubtaskGoesUnderThePanesTask()
    {
        long parent = AddTask(Work, "Trip");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            main.OpenDetail(parent);
            main.SubtaskText = "Book hotel fri #Inbox";
            await main.AddSubtaskAsync();
            StoredTask added = Stored("Book hotel #Inbox"); // a subtask stays in its parent's list
            Assert.Equal((Work.Id, "Trip", "2026-12-04"), (added.CalendarId, added.ParentUid, added.Due));
            Assert.Equal("", main.SubtaskText);
            Assert.Equal(["Book hotel #Inbox"], main.PaneSubtasks.Select(r => r.Title));
            await RefreshAsync(main);
            Assert.Equal(1, Row(main, "Book hotel #Inbox").Depth);
        });
    }

    [Fact]
    public Task ASubtaskTakesQuickAddsSyntax()
    {
        long parent = AddTask(Work, "Trip");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            main.OpenDetail(parent);
            main.SubtaskText = "Water plants fri 5pm every week {today} %Home p4 !30m";
            Assert.Contains("%Home", main.SubtaskPreview, StringComparison.Ordinal);
            await main.AddSubtaskAsync();
            StoredTask added = Stored("Water plants");
            Assert.Equal(("Trip", "Home", 1), (added.ParentUid, added.Categories, added.Priority));
            Assert.StartsWith("2026-12-04T17:00", added.Due, StringComparison.Ordinal);
            Assert.StartsWith("2026-12-02", added.Start, StringComparison.Ordinal);
            Assert.Contains("FREQ=WEEKLY", added.RecurrenceRule, StringComparison.Ordinal);
            Assert.Single(Store.GetTaskDetail(added.ItemId)!.Task!.Alarms);
        });
    }
}

using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.Tests;

/// <summary>What the window shows: views, the completed section, toasts, the pane and settings.</summary>
public sealed class MainViewModelTests : AppTestBase
{
    [Fact]
    public Task AFirstRunAsksForAnAccount()
    {
        Store.DeleteAccount(AccountId);
        return WithMainAsync(main =>
        {
            Assert.True(main.IsFirstRun);
            Assert.False(main.CanQuickAdd);
            Assert.Equal("Welcome to Norn", main.Heading);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task AnEmptyListOffersToAddATaskUnlessItsReadOnly()
    {
        StoredCalendar shared = AddList("Shared", isReadOnly: true);
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            Assert.Equal(("Inbox", "No tasks in this list.", true), (main.Heading, main.EmptyMessage, main.CanFillList));
            await main.ShowAsync(new TaskView.List(shared.Id));
            Assert.False(main.CanFillList);
            Assert.EndsWith("read-only", main.Subheading, StringComparison.Ordinal);
        });
    }

    [Fact]
    public Task ARowSaysWhatNeedsAttention()
    {
        AddTask(Inbox, "Late", "DUE;VALUE=DATE:20261201", "PRIORITY:1", "CATEGORIES:Errands,Home");
        AddTask(Inbox, "Late but done", "DUE;VALUE=DATE:20261201", "STATUS:COMPLETED");
        AddTask(Inbox, "Later", "DUE;VALUE=DATE:20261210", "DTSTART;VALUE=DATE:20261208");
        Settings.ExpandedCompletedLists.Add(Inbox.Id);
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            TaskRowViewModel late = Row(main, "Late"), done = Row(main, "Late but done"), later = Row(main, "Later");
            Assert.Equal([true, false, false], new[] { late, done, later }.Select(r => r.IsOverdue));
            Assert.Equal((Priority.High, "\uE74A"), (late.PriorityLevel, late.PriorityGlyph));
            Assert.Equal(("Errands, Home", true, false), (late.Categories, late.HasCategories, later.HasCategories));
            Assert.True(later.IsNotStarted);
            Assert.Equal([1.0, 0.65, 0.65], new[] { late, done, later }.Select(r => r.TitleOpacity));
            Assert.Contains("overdue", late.ToString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public Task ARowsMarkdownIsntReadOut()
    {
        AddTask(Inbox, "Fix `Add`");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            TaskRowViewModel row = Row(main, "Fix `Add`");
            Assert.Equal(("Fix Add", "Complete Fix Add"), (row.ToString(), row.CheckBoxName));
        });
    }

    [Theory]
    [InlineData("errands", "E")]
    [InlineData(" Home", "H")]
    [InlineData("élan", "É")]
    [InlineData("🏠 House", "🏠")]
    [InlineData("👩‍🌾 Farm", "👩‍🌾")] // several code points, one picture
    [InlineData("", "")]
    public void AListsDotHasItsNamesFirstLetter(string name, string expected) => Assert.Equal(expected, Phrases.Initial(name));

    [Fact]
    public Task EditsFromThePanesMenuLeaveTheFocusInThePane()
    {
        long id = AddTask(Inbox, "Water plants", "DUE;VALUE=DATE:20261201", "RRULE:FREQ=DAILY");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id)); // the pane's task needn't be in the list shown
            Assert.Null(main.PaneRow());
            main.OpenDetail(id);
            List<long> edited = [];
            main.Edited += (_, item) => edited.Add(item); // the window moves the focus to the list on this

            await main.SetPriorityAsync(main.PaneRow()!, Priority.High, fromList: false);
            await main.RescheduleAsync(main.PaneRow()!, new DateOnly(2026, 12, 9), fromList: false);
            Assert.Equal((Priority.High, "2026-12-09"), (main.PaneRow()!.PriorityLevel, Stored("Water plants").Due));
            await main.CompleteForeverAsync(main.PaneRow()!, fromList: false);
            Assert.True(main.PaneRow()!.IsCompleted);
            Assert.Empty(edited);

            await main.ToggleCompletedAsync(main.PaneRow()!);
            Assert.Equal([id], edited);
        });
    }

    [Fact]
    public Task TheCompletedSectionOpensPerListAndIsRemembered()
    {
        AddTask(Inbox, "Done", "STATUS:COMPLETED", "COMPLETED:20261201T080000Z");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            Assert.Empty(Titles(main));
            await main.ToggleCompletedSectionAsync();
            Assert.Equal(["Done"], Titles(main));
            Assert.Equal([Inbox.Id], Settings.ExpandedCompletedLists);
            await main.ToggleCompletedSectionAsync();
            Assert.Empty(Titles(main));
        });
    }

    [Fact]
    public Task ClearingASearchGoesBack()
    {
        AddTask(Work, "Write report");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.SearchAsync("report");
            Assert.Equal(["Write report"], Titles(main));
            await main.SearchAsync("");
            Assert.Equal(new TaskView.List(Inbox.Id), main.CurrentView);
        });
    }

    [Fact]
    public Task ARefreshKeepsRowsThatLookTheSame()
    {
        AddTask(Inbox, "One");
        AddTask(Inbox, "Two");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            TaskRowViewModel one = Row(main, "One"), two = Row(main, "Two");
            main.ListsChanged += (_, _) => RefreshAsync(main).Forget(); // as the window does
            await main.SetPriorityAsync(two, Priority.High);
            Assert.Same(one, Row(main, "One"));
            Assert.NotSame(two, Row(main, "Two"));
        });
    }

    [Fact]
    public Task FocusHasTheTasksPickedForItAndKeepsTheirDates()
    {
        AddTask(Work, "Water plants", "DUE;VALUE=DATE:20261220", "RRULE:FREQ=WEEKLY", "CATEGORIES:Garden");
        AddTask(Inbox, "Buy milk");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            Assert.False(main.IsInFocus(Row(main, "Water plants")));
            await main.SetFocusAsync(Row(main, "Water plants"), true);
            Assert.Equal("Added “Water plants” to Focus", main.History[0].Description);

            await main.ShowAsync(new TaskView.Smart(SmartList.Focus));
            Assert.Equal(["Water plants"], Titles(main));
            Assert.True(main.IsInFocus(Row(main, "Water plants")));
            Assert.Equal(("2026-12-20", "Garden\nFocus"), (Stored("Water plants").Due, Stored("Water plants").Categories));

            await main.SetFocusAsync(Row(main, "Water plants"), false);
            await RefreshAsync(main);
            Assert.Empty(Titles(main));
            Assert.Equal("Garden", Stored("Water plants").Categories);
        });
    }

    [Fact]
    public Task ATaskBecomesOverdueAsItsTimePasses()
    {
        AddTask(Inbox, "Call", "DUE:20261202T120130Z");
        return WithMainAsync(async main =>
        {
            main.ListsChanged += (_, _) => RefreshAsync(main).Forget(); // as the window does
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            Assert.False(Row(main, "Call").IsOverdue);
            Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Yield(); // the first minute's tick, which sets the next
            Clock.Advance(TimeSpan.FromMinutes(1));
            await UntilAsync(() => Row(main, "Call").IsOverdue, "the row overdue");
        });
    }

    [Fact]
    public Task InformationFadesAndErrorsStay() => WithMainAsync(async main =>
    {
        main.OnAccountEdited("Home");
        await main.RebuildAccountAsync(AccountId, "Home"); // fails: there's no password
        await main.RemoveAccountAsync(AccountId, "Home");
        Assert.Equal(["Account updated", "Account removed"], main.Toasts.Select(t => t.Title));
        Assert.All(main.Toasts, t => Assert.False(t.StaysUntilClosed));
        Clock.Advance(TimeSpan.FromSeconds(6));
        await UntilAsync(() => main.Toasts.Count == 0, "the toasts gone");
        Assert.Equal(["Account removed", "Account updated"], main.Notifications.Select(n => n.Title));
        main.ClearNotifications();
        Assert.False(main.HasNotifications);
    });

    [Fact]
    public async Task AnAccountGoesEvenIfItsPasswordCant()
    {
        SavePassword();
        Credentials.Fails = true;
        await WithMainAsync(async main =>
        {
            await main.RemoveAccountAsync(AccountId, "Home");
            Assert.Empty(Store.GetAccounts());
            Assert.False(main.HasAccounts);
            NotificationViewModel notice = Assert.Single(main.Toasts);
            Assert.Equal((NoticeSeverity.Warning, "Account removed, but not its password"), (notice.Severity, notice.Title));
        });
    }

    private void SavePassword()
    {
        Store.SetCredentialReference(AccountId, "kept-here");
        Credentials.Save("kept-here", "norn", "test");
    }

    [Fact]
    public Task AListThatsGoneGivesWayToToday()
    {
        AddTask(Work, "Report");
        AddTask(Inbox, "Call", "DUE;VALUE=DATE:20261202");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            main.OpenDetail(Stored("Report").ItemId);
            await main.ShowAsync(new TaskView.Search("Report"));
            Assert.True(Store.RemoveGoneList(Work.Id)); // as a sync does
            await main.LoadAsync();
            Assert.Null(main.Detail);
            Assert.Equal(new TaskView.Search("Report"), main.CurrentView);

            await main.ShowAsync(new TaskView.List(Work.Id));
            await main.LoadAsync();
            Assert.Equal(new TaskView.Smart(SmartList.Today), main.CurrentView);
            await RefreshAsync(main);
            Assert.Equal(["Call"], Titles(main));
        });
    }

    [Fact]
    public Task AtMostFiveToastsShow() => WithMainAsync(async main =>
    {
        for (int i = 0; i < 7; i++) main.OnAccountEdited($"Home {i}");
        Assert.Equal(5, main.Toasts.Count);
        Assert.Equal("Home 6 was saved.", main.Toasts[^1].Message);
        Assert.Equal(7, main.Notifications.Count);
        await main.LoadAsync();
    });

    [Fact]
    public Task ThePanesCommandsSaveAndCanBeUndone()
    {
        long id = AddTask(Inbox, "Report", "DTSTART;VALUE=DATE:20261201", "DUE:20261204T170000Z");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            await main.Detail!.ClearDueTimeCommand.ExecuteAsync(null);
            Assert.Equal("2026-12-04", Stored("Report").Due);
            await main.Detail!.ClearDueCommand.ExecuteAsync(null);
            Assert.Null(Stored("Report").Due);
            await main.Detail!.ClearStartCommand.ExecuteAsync(null);
            Assert.Null(Stored("Report").Start);
            Assert.Equal(3, main.History.Count);
            await main.UndoCommand.ExecuteAsync(null);
            Assert.Equal("2026-12-01", Stored("Report").Start);
            Assert.True(main.Detail!.HasStartDate); // the pane shows it too
        });
    }

    [Fact]
    public Task SettingsCloseThePaneAndChangeTheSidebar()
    {
        long id = AddTask(Inbox, "Report");
        return WithMainAsync(async main =>
        {
            main.OpenDetail(id);
            main.OpenSettings();
            Assert.Null(main.Detail);
            SettingsViewModel settings = main.Settings!;
            int changed = 0;
            main.ListsChanged += (_, _) => changed++;
            settings.SmartListChoices.Single(c => c.Name == "Started").IsShown = false;
            Assert.Equal([SmartList.Started], Settings.HiddenSmartLists);
            Assert.Equal(1, changed);
            settings.DefaultListIndex = 1;
            Assert.Equal(Work.Id, Settings.DefaultListId);

            AddList("New");
            await main.LoadAsync(); // the open page is refreshed too
            Assert.Equal(["Inbox", "New", "Work"], settings.DefaultLists.Select(l => l.Name));
            Assert.Equal("Work", settings.DefaultLists[settings.DefaultListIndex].Name);
        });
    }

    [Fact]
    public async Task SettingsAreSavedWhereTheyWereLoadedFrom()
    {
        string file = Path.Combine(Path.GetDirectoryName(Database)!, "settings.json");
        (AppSettings settings, string? problem) = AppSettings.Load(file);
        Assert.Null(problem);
        settings.SyncIntervalMinutes = 30;
        settings.HiddenSmartLists.Add(SmartList.Started);
        settings.Save();
        for (int minutes = 31; minutes <= 60; minutes++)
        {
            settings.SyncIntervalMinutes = minutes;
            settings.Save(); // written in the background, in this order
        }
        await settings.WhenSavedAsync();
        (AppSettings again, _) = AppSettings.Load(file);
        Assert.Equal(60, again.SyncIntervalMinutes);
        Assert.Equal([SmartList.Started], again.HiddenSmartLists);

        File.WriteAllText(file, "{ not json");
        (AppSettings defaults, problem) = AppSettings.Load(file);
        Assert.NotNull(problem);
        Assert.Equal(15, defaults.SyncIntervalMinutes);
    }

    /// <summary>"Trip", due, with the subtasks "Pack" (itself with "Socks") and "Book"; and "Other".</summary>
    private (long Trip, long Pack, long Socks) AddTrip()
    {
        long trip = AddTask(Inbox, "Trip", "DUE;VALUE=DATE:20261203");
        long pack = AddTask(Inbox, "Pack", "RELATED-TO:Trip");
        long socks = AddTask(Inbox, "Socks", "RELATED-TO:Pack", "DUE;VALUE=DATE:20261202");
        AddTask(Inbox, "Other");
        return (trip, pack, socks);
    }

    [Fact]
    public Task CollapsingATaskHidesItsSubtasksAndIsRemembered()
    {
        AddTrip();
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            string heading = main.Subheading;
            Assert.Equal((2, false, "Hide 2 subtasks", ""), Look(main, "Trip"));
            Assert.False(Row(main, "Other").HasSubtasks);

            await main.SetCollapsedAsync(Row(main, "Trip"), true);
            Assert.Equal(["Other", "Trip"], Titles(main).Order());
            Assert.Equal((2, true, "Show 2 subtasks", "2"), Look(main, "Trip"));
            Assert.True(Row(main, "Trip").HasDue); // its own details stay
            Assert.EndsWith("2 subtasks hidden", Row(main, "Trip").ToString(), StringComparison.Ordinal);
            Assert.Equal(heading, main.Subheading); // hidden tasks still count
            Assert.Equal(["Trip"], Settings.CollapsedTasks);

            await main.ShowAsync(new TaskView.Smart(SmartList.Today)); // these don't nest, so nothing is hidden
            Assert.Equal(["Socks"], Titles(main));
            Assert.False(Row(main, "Socks").HasSubtasks);
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            Assert.True(Row(main, "Trip").IsCollapsed);

            await main.SetCollapsedAsync(Row(main, "Trip"), false);
            Assert.Equal(4, Titles(main).Count());
            Assert.Empty(Settings.CollapsedTasks);
        });

        static (int, bool, string, string) Look(MainViewModel main, string title)
        {
            TaskRowViewModel row = Row(main, title);
            return (row.Subtasks, row.IsCollapsed, row.CollapseTip, row.HiddenCount);
        }
    }

    [Fact]
    public Task EachViewRemembersItsSort()
    {
        long trip = AddTask(Inbox, "Trip", "DUE;VALUE=DATE:20261203", "CATEGORIES:Fun");
        AddTask(Inbox, "Done", "RELATED-TO:Trip", "STATUS:COMPLETED", "PRIORITY:1");
        AddTask(Inbox, "Pack", "RELATED-TO:Trip", "DUE;VALUE=DATE:20261202");
        AddTask(Inbox, "Book", "RELATED-TO:Trip", "PRIORITY:1");
        AddTask(Inbox, "Call", "DUE;VALUE=DATE:20261210", "PRIORITY:5", "CATEGORIES:Fun");
        return WithMainAsync(async main =>
        {
            TaskView list = new TaskView.List(Inbox.Id), started = new TaskView.Smart(SmartList.Started), fun = new TaskView.Category("Fun");
            await main.ShowAsync(list);
            Assert.Equal((TaskSort.Priority, true), (main.Sort, main.CanSort));
            Assert.Equal(["Call", "Trip", "Book", "Pack", "Done"], Titles(main));

            main.OpenDetail(trip);
            await main.SortAsync(TaskSort.DueDate);
            Assert.Equal(["Trip", "Pack", "Book", "Done", "Call"], Titles(main));
            Assert.Equal(trip, main.Detail?.ItemId);

            // The others keep their own; one with date headings sorts within each.
            await main.ShowAsync(fun);
            Assert.Equal(["Call", "Trip"], Titles(main));
            await main.SortAsync(TaskSort.DueDate);
            Assert.Equal(["Trip", "Call"], Titles(main));
            await main.ShowAsync(started);
            Assert.Equal(TaskSort.Priority, main.Sort);
            Assert.Equal(["Today", "Pack", "Tomorrow", "Trip", "Later", "Call", "No date", "Book"],
                main.Tasks.Select(r => r is DateHeaderRow h ? h.Title : ((TaskRowViewModel)r).Title), StringComparer.Ordinal);

            await main.ShowAsync(list);
            Assert.Equal(TaskSort.DueDate, main.Sort);
            await main.SortAsync(TaskSort.Priority);
            Assert.Equal(["category:Fun"], Settings.SortedByDueDate);
            await main.ShowAsync(new TaskView.Search("Call"));
            Assert.False(main.CanSort); // by best match
        });
    }

    [Fact]
    public Task ThePanesSubtasksHaveTheirOwnSort()
    {
        long trip = AddTask(Inbox, "Trip");
        AddTask(Inbox, "Done", "RELATED-TO:Trip", "STATUS:COMPLETED", "PRIORITY:1");
        AddTask(Inbox, "Pack", "RELATED-TO:Trip", "DUE;VALUE=DATE:20261202");
        AddTask(Inbox, "Book", "RELATED-TO:Trip", "PRIORITY:1");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            main.OpenDetail(trip);
            Assert.True(main.CanSortSubtasks);
            Assert.Equal(["Book", "Pack", "Done"], main.PaneSubtasks.Select(r => r.Title));
            main.SortSubtasks(TaskSort.DueDate);
            Assert.Equal(["Pack", "Book", "Done"], main.PaneSubtasks.Select(r => r.Title));
            Assert.Equal(TaskSort.DueDate, main.SubtaskSort);
            Assert.Equal(["Trip", "Book", "Pack", "Done"], Titles(main)); // the list has its own
        });
    }

    [Fact]
    public Task AllShowsEveryListsTasksWithTheirSubtasksUnderThem()
    {
        AddTrip();
        StoredCalendar other = AddList("Other list");
        AddTask(other, "Plan", "DUE;VALUE=DATE:20261201");
        AddTask(other, "Tickets", "RELATED-TO:Trip"); // a UID names a parent in the same list only
        AddTask(Inbox, "Done", "STATUS:COMPLETED");
        AddTask(Inbox, "Left over", "RELATED-TO:Done");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.Smart(SmartList.All));
            Assert.DoesNotContain(main.Tasks, r => r is DateHeaderRow);
            Assert.Equal(
                [("Plan", 0), ("Trip", 0), ("Pack", 1), ("Socks", 2), ("Left over", 0), ("Other", 0), ("Tickets", 0)],
                main.Tasks.Cast<TaskRowViewModel>().Select(r => (r.Title, r.Depth)));
            Assert.Equal(("Other list", "Done", ""), (Row(main, "Plan").ListName, Row(main, "Left over").ParentTitle, Row(main, "Pack").ParentTitle));

            await main.SetCollapsedAsync(Row(main, "Trip"), true);
            Assert.Equal(["Plan", "Trip", "Left over", "Other", "Tickets"], Titles(main));
            Assert.Equal("7 open tasks in all lists", main.Subheading); // hidden ones still count
        });
    }

    [Fact]
    public Task ATaskCanBeMadeASubtaskAndTakenOut()
    {
        (long trip, long pack, _) = AddTrip();
        AddTask(Inbox, "Done", "STATUS:COMPLETED");
        AddTask(Work, "Elsewhere");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            IReadOnlyList<MainViewModel.ParentChoice> choices = main.ParentChoices(Row(main, "Other"));
            Assert.Equal(["Pack (part of “Trip”)", "Socks (part of “Pack”)", "Trip"], choices.Select(c => c.Text));
            Assert.Equal(["Pack"], MainViewModel.Matching(choices, " tri PACK").Select(c => c.Title));
            Assert.Equal(["Other"], main.ParentChoices(Row(main, "Trip")).Select(c => c.Text)); // not what's under it
            Assert.Equal(["Other"], main.ParentChoices(Row(main, "Pack")).Select(c => c.Text)); // nor the one it's under

            await main.SetParentAsync(Row(main, "Other"), choices.Single(c => c.ItemId == trip));
            await RefreshAsync(main);
            Assert.Equal((1, "Trip"), (Row(main, "Other").Depth, main.ParentTitleOf(Row(main, "Other"))));
            Assert.Equal("Undo: Put “Other” under “Trip”", main.UndoLabel);

            main.OpenDetail(pack);
            await main.SetParentAsync(Row(main, "Pack"), null, fromList: false);
            await RefreshAsync(main);
            Assert.Equal((0, 1, false), (Row(main, "Pack").Depth, Row(main, "Socks").Depth, main.HasPaneParent));
            Assert.Equal("Undo: Took “Pack” out of “Trip”", main.UndoLabel);
            await main.UndoAsync();
            await main.UndoAsync();
            await RefreshAsync(main);
            Assert.Equal((1, 0), (Row(main, "Pack").Depth, Row(main, "Other").Depth));
        });
    }

    [Fact]
    public Task CollapsingOverThePanesTaskOpensItsParent()
    {
        (long trip, long pack, long socks) = AddTrip();
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            main.OpenDetail(socks);
            await main.SetCollapsedAsync(Row(main, "Pack"), true);
            Assert.Equal(pack, main.Detail?.ItemId);

            main.OpenDetail(socks); // from the pane's subtasks: it stays open, though it isn't in the list
            await main.LoadAsync();
            await main.SetCollapsedAsync(Row(main, "Trip"), true);
            Assert.Equal(socks, main.Detail?.ItemId);
            Assert.NotEqual(trip, main.Detail?.ItemId);
        });
    }

    [Fact]
    public Task TasksThatAreGoneAreForgotten()
    {
        AddTrip();
        Settings.CollapsedTasks.Add("deleted long ago");
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Inbox.Id));
            await main.SetCollapsedAsync(Row(main, "Pack"), true);
            Assert.Equal(["Pack"], Settings.CollapsedTasks);
        });
    }
}

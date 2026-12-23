using Norn.App.ViewModels;
using Norn.Core.Tasks;

namespace Norn.App.Tests;

/// <summary>What the sidebar shows, and how it tells a changed count from a changed set of entries.</summary>
public sealed class SidebarEntryTests : AppTestBase
{
    [Fact]
    public Task HasSmartListsThenListsByAccountThenCategories()
    {
        AddList("Shared", isReadOnly: true);
        AddTask(Work, "Report", "CATEGORIES:Office");
        return WithMainAsync(main =>
        {
            IReadOnlyList<SidebarEntry> entries = SidebarEntry.All(main, [SmartList.Upcoming, SmartList.Overdue, SmartList.Started, SmartList.Today]);
            Assert.Equal(
                [
                    new SidebarEntry.View(new TaskView.Smart(SmartList.All), "All", 1),
                    new SidebarEntry.Header("norn@cloud.example.com"),
                    new SidebarEntry.View(new TaskView.List(Inbox.Id), "Inbox", 0),
                    new SidebarEntry.View(new TaskView.List(main.Lists.Single(l => l.Name == "Shared").Id), "Shared", 0) { IsReadOnly = true },
                    new SidebarEntry.View(new TaskView.List(Work.Id), "Work", 1),
                    new SidebarEntry.AllCategories(),
                    new SidebarEntry.Header("Categories"),
                    new SidebarEntry.View(new TaskView.Category("Office"), "Office", 1),
                ],
                entries);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task ARefreshThatChangesNothingGivesTheSameEntries() => WithMainAsync(async main =>
    {
        IReadOnlyList<SidebarEntry> before = SidebarEntry.All(main, []);
        await main.LoadAsync();
        Assert.Equal(before, SidebarEntry.All(main, []));
    });

    [Fact]
    public Task ANewCountOrNameChangesOnlyItsEntry() => WithMainAsync(async main =>
    {
        IReadOnlyList<SidebarEntry> before = SidebarEntry.All(main, [.. Enum.GetValues<SmartList>()]);
        AddTask(Work, "Report");
        Store.UpsertCollection(AccountId, Inbox.Href, "Inbox", "#FF0000", true, false, false);
        await main.LoadAsync();
        IReadOnlyList<SidebarEntry> after = SidebarEntry.All(main, [.. Enum.GetValues<SmartList>()]);

        Assert.True(SidebarEntry.AreSameEntries(before, after));
        Assert.Equal(
            [
                new SidebarEntry.View(new TaskView.List(Inbox.Id), "Inbox", 0) { Color = "#FF0000" },
                new SidebarEntry.View(new TaskView.List(Work.Id), "Work", 1),
            ],
            after.Except(before));
    });

    [Fact]
    public Task AnAddedOrRemovedEntryIsNotTheSameEntries() => WithMainAsync(async main =>
    {
        IReadOnlyList<SidebarEntry> before = SidebarEntry.All(main, []);
        AddList("New");
        await main.LoadAsync();
        IReadOnlyList<SidebarEntry> after = SidebarEntry.All(main, []);
        Assert.False(SidebarEntry.AreSameEntries(before, after));
        Assert.False(SidebarEntry.AreSameEntries(after, before));
        Assert.False(SidebarEntry.AreSameEntries(after, SidebarEntry.All(main, [SmartList.Today])));
    });
}

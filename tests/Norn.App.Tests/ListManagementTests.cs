using System.Net;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Core.Tasks;
using Norn.Sync;
using Norn.Sync.CalDav;
using Norn.Sync.Tests.CalDav;

namespace Norn.App.Tests;

/// <summary>Making, changing and deleting lists, on a simulated server that has "Tasks" and "Other".</summary>
public sealed class ListManagementTests : AppTestBase
{
    private readonly FakeCalendar _server = new();

    public ListManagementTests()
    {
        Server = _server;
        Store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, FakeCalendar.HomeUrl);
        Store.SetCredentialReference(AccountId, "test");
        Credentials.Saved[("test", "norn")] = "a-secret";
        _server.Put("a", "Milk", FakeCalendar.OtherPath);
        _server.Put("b", "Bread", FakeCalendar.OtherPath);
    }

    /// <summary>With the server's lists, once synced.</summary>
    private Task WithSyncedAsync(Func<MainViewModel, Task> test) => WithMainAsync(async main =>
    {
        SyncSummary synced = await Accounts.SyncAllAsync(SyncTrigger.Manual, TestContext.Current.CancellationToken);
        Assert.Empty(synced.Errors);
        await main.LoadAsync();
        await test(main);
    });

    private static TaskListViewModel List(MainViewModel main, string name) => main.Lists.Single(l => l.Name == name);

    [Fact]
    public Task ANewListIsShown() => WithSyncedAsync(async main =>
    {
        long? id = await Accounts.CreateListAsync(AccountId, "Garden", "#43A047");
        Assert.True(await main.OnListCreatedAsync(id, "Garden"));
        Assert.Equal((id, "#43A047"), ((long?)List(main, "Garden").Id, List(main, "Garden").Color));
        Assert.Equal("List added", main.Notifications.FirstOrDefault()?.Title);
    });

    [Fact]
    public Task AListIsRenamedAndRecolored() => WithSyncedAsync(async main =>
    {
        TaskListViewModel list = List(main, "Other");
        await main.ShowAsync(new TaskView.List(list.Id));
        await Accounts.UpdateListAsync(AccountId, list.Id, "Groceries", "#E53935");
        await main.OnListEditedAsync();
        await RefreshAsync(main);
        Assert.Equal("Groceries", main.Heading);
        Assert.Equal("#E53935", main.ManagedList?.Color);
    });

    [Fact]
    public Task ADeletedListGoesAndTodayIsShown() => WithSyncedAsync(async main =>
    {
        TaskListViewModel list = List(main, "Other");
        await main.ShowAsync(new TaskView.List(list.Id));
        Assert.Equal(2, main.CountTasksIn(list.Id));
        await main.DeleteListAsync(list, knownTasks: 2);
        Assert.Equal("List deleted", main.Notifications.FirstOrDefault()?.Title);
        Assert.Equal(new TaskView.Smart(SmartList.Today), main.CurrentView);
        Assert.Equal(["Tasks"], main.Lists.Select(l => l.Name));
        Assert.False(main.IsSyncing);
    });

    [Fact]
    public Task AListThatCantBeDeletedStaysAndSaysWhy() => WithSyncedAsync(async main =>
    {
        _server.FailNext("DELETE", HttpStatusCode.Forbidden);
        await main.DeleteListAsync(List(main, "Other"), knownTasks: 2);
        Assert.Equal("Couldn't delete Other", main.Notifications.FirstOrDefault()?.Title);
        Assert.Contains("403", main.Notifications.FirstOrDefault()?.Message, StringComparison.Ordinal);
        Assert.Contains(main.Lists, l => l.Name == "Other");
        Assert.False(main.IsSyncing);
    });

    [Fact]
    public Task WithoutTheSavedPasswordNothingIsSent() => WithSyncedAsync(async main =>
    {
        Credentials.Saved.Clear();
        _server.Requests.Clear();
        await Assert.ThrowsAsync<CalDavException>(() => Accounts.CreateListAsync(AccountId, "Garden", "#43A047"));
        await main.DeleteListAsync(List(main, "Other"), knownTasks: 2);
        Assert.Contains(main.Lists, l => l.Name == "Other");
        Assert.Empty(_server.Requests);
    });

    [Fact]
    public Task OnlyAListThatCanBeChangedHasAMenu()
    {
        long shared = AddList("Shared", isReadOnly: true).Id;
        return WithMainAsync(async main =>
        {
            await main.ShowAsync(new TaskView.List(Work.Id));
            Assert.Equal(Work.Id, main.ManagedList?.Id);
            await main.ShowAsync(new TaskView.List(shared));
            Assert.Null(main.ManagedList);
            await main.ShowAsync(new TaskView.Smart(SmartList.All));
            Assert.Null(main.ManagedList);
        });
    }

    [Theory]
    [InlineData("", -1, 10)]
    [InlineData("#43a047", 2, 10)]
    [InlineData("#43A047FF", 2, 10)]
    [InlineData("#123456", 0, 11)] // its own, offered first
    public void AListsColorIsAmongTheChoices(string color, int selected, int count)
    {
        (IReadOnlyList<ListColorChoice> choices, int index) = ListColors.For(color);
        Assert.Equal((selected, count), (index, choices.Count));
    }

    [Fact]
    public void ANewListGetsAColorOfItsOwn()
    {
        Assert.Equal(0, ListColors.Suggest(["", "#123456"]));
        Assert.Equal(2, ListColors.Suggest(["#1E88E5", "#00897B", "#FB8C00"]));
        Assert.Equal(0, ListColors.Suggest(ListColors.All.Select(c => c.Value)));
    }
}

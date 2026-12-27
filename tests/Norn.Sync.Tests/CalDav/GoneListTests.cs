using System.Net;
using Microsoft.Extensions.Time.Testing;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>A list deleted on the server goes from Norn too, but never with changes the server doesn't have.</summary>
public sealed class GoneListTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly PimStore _store;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly StoredAccount _account;

    public GoneListTests()
    {
        _store = PimStore.Open(_db.Path, _clock);
        _account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, FakeCalendar.HomeUrl);
        _client = new CalDavClient(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), _server);
        _server.Put("stays", "Stays");
        _server.Put("goes", "Goes", FakeCalendar.OtherPath);
    }

    public void Dispose()
    {
        _client.Dispose();
        _store.Dispose();
        _db.Dispose();
    }

    private Task<AccountSyncReport> SyncAsync() => CalDavAccounts.SyncAsync(
        _client, new StoreWriter(_store), _account, new SyncOptions { RetryFailedNow = true }, _clock, TestContext.Current.CancellationToken);

    private IEnumerable<string?> ListNames => _store.GetCalendars(_account.Id).Select(l => l.DisplayName).Order();

    private long ListId(string name) => _store.GetCalendars(_account.Id).Single(l => l.DisplayName == name).Id;

    private long ItemId(string uid) => _store.FindItemsByUid(uid).Single().Id;

    [Fact]
    public async Task ItsTasksGoWithIt()
    {
        await SyncAsync();
        Assert.Equal(["Other", "Tasks"], ListNames);
        _server.DeleteList(FakeCalendar.OtherPath);

        AccountSyncReport report = await SyncAsync();

        Assert.Equal((1, 0), (report.ListsRemoved, report.Failures));
        Assert.Equal(["Tasks"], report.Lists.Select(l => l.Name));
        Assert.Equal(["Tasks"], ListNames);
        Assert.Equal(["Stays"], _store.GetTasks().Select(t => t.Summary));
        Assert.Empty(_store.SearchTasks("Goes"));
        Assert.Equal(0, (await SyncAsync()).ListsRemoved);
    }

    [Fact]
    public async Task AListTheHomeOnlyLeavesOutStays()
    {
        await SyncAsync();
        _server.Unlisted.Add(FakeCalendar.OtherPath);

        AccountSyncReport report = await SyncAsync();

        Assert.Equal((0, 0), (report.ListsRemoved, report.Failures));
        Assert.Equal(["Other", "Tasks"], ListNames);
    }

    [Fact]
    public async Task AListStaysWhenTheHomeCantBeListed()
    {
        await SyncAsync();
        _server.DeleteList(FakeCalendar.OtherPath);
        _server.HomeFailure = HttpStatusCode.ServiceUnavailable;

        AccountSyncReport report = await SyncAsync();

        Assert.Equal((0, 1), (report.ListsRemoved, report.Failures));
        Assert.Equal(["Other", "Tasks"], ListNames);
    }

    [Fact]
    public async Task ChangesNeverSentKeepIt()
    {
        await SyncAsync();
        _server.DeleteList(FakeCalendar.OtherPath);
        _store.EditTask(ItemId("goes"), raw => TaskEdits.Rename(raw, "Goes, edited", _clock.GetUtcNow()));
        _store.RecordLocalCreate(ListId("Other"), "new", TaskEdits.NewTask("new", "Added", _clock.GetUtcNow()));

        AccountSyncReport report = await SyncAsync();

        Assert.Equal(0, report.ListsRemoved);
        Assert.Contains("no longer on the server", report.Lists.Single(l => l.Name == "Other").Error, StringComparison.Ordinal);
        Assert.Equal(["Added", "Goes, edited", "Stays"], _store.GetTasks().Select(t => t.Summary).Order());

        // As the message says: moved or deleted, they let it go.
        _store.MoveTask(ItemId("goes"), ListId("Tasks"));
        _store.DeleteTask(ItemId("new"));
        report = await SyncAsync();

        Assert.Equal((1, 0), (report.ListsRemoved, report.Failures));
        Assert.Equal(["Tasks"], ListNames);
        Assert.True(_server.Has("goes"));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task AListInTheServersTrashIsGoneToo()
    {
        await SyncAsync();
        _server.Trashed.Add(FakeCalendar.OtherPath);

        AccountSyncReport report = await SyncAsync();
        Assert.Equal((1, 0), (report.ListsRemoved, report.Failures));
        Assert.Equal(["Tasks"], ListNames);
        Assert.Equal(0, (await SyncAsync()).ListsRemoved); // and doesn't come back
        Assert.Equal(["Tasks"], ListNames);
    }

    /// <summary>The server would take them, and lose them when it empties the trash.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesArentSentToAListInTheServersTrash(bool startup)
    {
        await SyncAsync();
        _server.Trashed.Add(FakeCalendar.OtherPath);
        _store.RecordLocalCreate(ListId("Other"), "new", TaskEdits.NewTask("new", "Added", _clock.GetUtcNow()));

        AccountSyncReport report = await CalDavAccounts.SyncAsync(
            _client, new StoreWriter(_store), _account, new SyncOptions(Rediscover: startup), _clock, TestContext.Current.CancellationToken);

        Assert.False(_server.Has("new", FakeCalendar.OtherPath));
        Assert.Contains("no longer on the server", report.Lists.Single(l => l.Name == "Other").Error, StringComparison.Ordinal);
        Assert.Contains("Added", _store.GetTasks().Select(t => t.Summary));

        _store.MoveTask(ItemId("new"), ListId("Tasks"));
        Assert.Equal(1, (await SyncAsync()).ListsRemoved);
        Assert.True(_server.Has("new"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeleteInItIsAlreadyDone(bool inTrash)
    {
        await SyncAsync();
        if (inTrash) _server.Trashed.Add(FakeCalendar.OtherPath);
        else _server.DeleteList(FakeCalendar.OtherPath);
        _store.DeleteTask(ItemId("goes"));

        Assert.Equal(1, (await SyncAsync()).ListsRemoved);
        Assert.Empty(_store.GetOutbox());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATaskMovedIntoItGoesBack(bool inTrash)
    {
        await SyncAsync();
        if (inTrash) _server.Trashed.Add(FakeCalendar.OtherPath);
        else _server.DeleteList(FakeCalendar.OtherPath);
        _store.MoveTask(ItemId("stays"), ListId("Other"));

        Assert.Equal(1, (await SyncAsync()).ListsRemoved);

        Assert.Equal(ListId("Tasks"), _store.FindItemsByUid("stays").Single().CalendarId);
        await SyncAsync();
        Assert.True(_server.Has("stays"));
        Assert.Empty(_store.GetOutbox());
    }
}

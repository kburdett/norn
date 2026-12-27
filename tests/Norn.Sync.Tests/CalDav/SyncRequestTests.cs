using System.Net;
using Microsoft.Extensions.Time.Testing;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>
/// How many requests a sync makes: a budget, so a change that makes syncing slower fails here. Most
/// syncs find nothing, so those must cost one request however many lists there are.
/// </summary>
public sealed class SyncRequestTests : IAsyncDisposable
{
    private static readonly SyncOptions s_interval = new();
    private static readonly SyncOptions s_startup = new(Rediscover: true);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoreWriter _writer;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly StoredAccount _account;

    public SyncRequestTests()
    {
        _store = PimStore.Open(_db.Path, _clock);
        _writer = new StoreWriter(_store);
        _client = new CalDavClient(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), _server);
        _account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, FakeCalendar.HomeUrl);
        _server.Put("a", "A");
        _server.Put("b", "B", FakeCalendar.OtherPath);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _writer.DisposeAsync();
        _db.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IEnumerable<string?> Summaries => _store.GetTasks().Select(t => t.Summary).Order();

    private StoredCalendar List(string path = FakeCalendar.Path) => _store.GetCollection(_account.Id, path)!;

    /// <summary>Syncs, and returns the requests that took.</summary>
    private async Task<IReadOnlyList<string>> Sync(SyncOptions options)
    {
        _server.Requests.Clear();
        AccountSyncReport report = await CalDavAccounts.SyncAsync(_client, _writer, _account, options, _clock, Token);
        Assert.Equal(0, report.Failures);
        return [.. _server.Requests];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASyncOfTenListsWithNoChangesTakesOneRequest(bool startup)
    {
        for (int i = 3; i <= 10; i++) _server.Lists[$"{FakeCalendar.HomePath}list{i}/"] = $"List {i}";
        await Sync(s_startup);
        Assert.Equal(10, _store.GetCalendars(_account.Id).Count);

        Assert.Equal(["home"], await Sync(startup ? s_startup : s_interval));

        Assert.Equal(["A", "B"], Summaries);
    }

    [Fact]
    public async Task OnlyTheListThatChangedIsAskedWhatChanged()
    {
        await Sync(s_startup);
        _server.Put("a", "A edited");

        Assert.Equal(["home", "sync-collection", "multiget 1"], await Sync(s_interval));

        Assert.Equal(["A edited", "B"], Summaries);
        Assert.Equal(["home"], await Sync(s_interval));
    }

    /// <summary>
    /// Before the push too: a server may take tasks for a deleted list, and at startup a refused
    /// sign-in then stops before it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAnEditTheListsAreAskedForBeforeAndAfterThePush(bool startup)
    {
        await Sync(s_startup);
        _store.RecordLocalCreate(List().Id, "new", TaskEdits.NewTask("new", "New", _clock.GetUtcNow()));

        Assert.Equal(["home", "PUT new.ics", "home", "sync-collection"], (await Sync(startup ? s_startup : s_interval)).Where(r => r != "multiget 0"));

        Assert.Equal(["home"], await Sync(s_interval)); // its own change isn't news
    }

    [Fact]
    public async Task AMoveLeavesNothingForTheNextSync()
    {
        await Sync(s_startup);
        _store.MoveTask(Assert.Single(_store.FindItemsByUid("a")).Id, List(FakeCalendar.OtherPath).Id);

        await Sync(s_interval);

        Assert.True(_server.Has("a", FakeCalendar.OtherPath));
        Assert.False(_server.Has("a"));
        Assert.Equal(["home"], await Sync(s_interval));
        Assert.Equal(["A", "B"], Summaries);
    }

    [Fact]
    public async Task AnUnchangedListIsStillRecordedAsChecked()
    {
        await Sync(s_startup);
        string? before = _server.CurrentToken;
        int logged = _store.GetSyncLog().Count;

        await Sync(s_interval);

        Assert.Equal(logged + 2, _store.GetSyncLog().Count);
        Assert.All(_store.GetSyncLog(2), e => Assert.Equal("No changes (TokenUnchanged)", e.Detail));
        Assert.Equal(before, List(FakeCalendar.OtherPath).SyncToken);
    }

    [Fact]
    public async Task TheHistoryCountsWhatWasSentAndReceived()
    {
        string History() => _store.GetSyncLog().First(e => e.ListName == List().DisplayName).Detail!;
        await Sync(s_startup);
        Assert.Equal("1 added (FullSync)", History());

        _store.RecordLocalCreate(List().Id, "new", TaskEdits.NewTask("new", "New", _clock.GetUtcNow()));
        await Sync(s_interval);
        Assert.Equal("1 sent (Incremental)", History());

        _store.RecordLocalCreate(List().Id, "newer", TaskEdits.NewTask("newer", "Newer", _clock.GetUtcNow()));
        _server.Put("a", "A edited");
        await Sync(s_interval);
        Assert.Equal("1 sent, 1 updated (Incremental)", History());
    }

    [Fact]
    public async Task AFullSyncListsEverythingThoughNothingChanged()
    {
        await Sync(s_startup);

        IReadOnlyList<string> requests = await Sync(new SyncOptions(Full: true));

        Assert.Contains("sync-collection", requests);
        Assert.Contains("other:sync-collection", requests);
    }

    [Fact]
    public async Task NewAndRenamedListsAreFoundByAnyPull()
    {
        await Sync(s_startup);
        _server.Lists[FakeCalendar.Path] = "Renamed";
        _server.Lists[FakeCalendar.HomePath + "new/"] = "New list";
        _server.Put("c", "C", FakeCalendar.HomePath + "new/");

        await Sync(s_interval);

        Assert.Equal(["New list", "Other", "Renamed"], _store.GetCalendars(_account.Id).Select(c => c.DisplayName).Order());
        Assert.Equal(["A", "B", "C"], Summaries);
    }

    [Fact]
    public async Task AListDeletedOnTheServerIsRemovedAndTheOthersCarryOn()
    {
        await Sync(s_startup);
        _server.DeleteList(FakeCalendar.OtherPath);
        _server.Put("a", "A edited");

        AccountSyncReport report = await CalDavAccounts.SyncAsync(_client, _writer, _account, s_interval, _clock, Token);

        Assert.Equal((1, 0), (report.ListsRemoved, report.Failures));
        Assert.Equal(["Tasks"], report.Lists.Select(l => l.Name));
        Assert.Contains("A edited", Summaries);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task WhenTheHomeCannotBeListedEachListIsAskedItself(HttpStatusCode status)
    {
        await Sync(s_startup);
        _server.HomeFailure = status;
        _server.Put("a", "A edited");

        Assert.Equal(["PROPFIND", "home", "multiget 1", "other:PROPFIND", "sync-collection"], (await Sync(s_interval)).Order(StringComparer.Ordinal));

        Assert.Equal(["A edited", "B"], Summaries);
    }

    [Fact]
    public async Task AHomeListingWithoutTokensDoesNotMeanTheServerHasNone()
    {
        await Sync(s_startup);
        _server.HomeHidesTokens = true;
        _server.Put("a", "A edited");

        IReadOnlyList<string> requests = await Sync(s_interval);

        Assert.DoesNotContain("calendar-query", requests); // would list every task
        Assert.Contains("sync-collection", requests);
        Assert.Equal(["A edited", "B"], Summaries);
        Assert.Equal(_server.CurrentToken, List().SyncToken);
    }

    [Fact]
    public async Task WithoutSyncCollectionTheCTagsAreComparedInOneRequestToo()
    {
        _server.SupportsSyncCollection = false;
        await Sync(s_startup);

        Assert.Equal(["home"], await Sync(s_interval));

        _server.Put("a", "A edited");
        Assert.Equal(["home", "calendar-query", "multiget 1"], await Sync(s_interval));
        Assert.Equal(["A edited", "B"], Summaries);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task AtStartupARefusedOrFailedListingStopsBeforeThePush(HttpStatusCode status, bool needsSignIn)
    {
        await Sync(s_startup);
        _store.RecordLocalCreate(List().Id, "new", TaskEdits.NewTask("new", "New", _clock.GetUtcNow()));
        _server.HomeFailure = status;
        _server.Requests.Clear();

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() =>
            CalDavAccounts.SyncAsync(_client, _writer, _account, s_startup, _clock, Token));

        Assert.Equal(needsSignIn, ex.NeedsSignIn);
        Assert.Equal(["home"], _server.Requests);
        Assert.Single(_store.GetPendingChanges(List().Id, _clock.GetUtcNow())); // not held back as a failed upload
    }
}

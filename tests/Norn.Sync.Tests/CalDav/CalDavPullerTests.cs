using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

public sealed class CalDavPullerTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly long _accountId;

    public CalDavPullerTests()
    {
        _store = PimStore.Open(_db.Path);
        _client = new CalDavClient(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), _server);
        _accountId = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null).Id;
        _store.UpsertCollection(_accountId, FakeCalendar.Path, "Tasks", null, true, false, false);
    }

    public void Dispose()
    {
        _client.Dispose();
        _store.Dispose();
        _db.Dispose();
    }

    private StoredCalendar List => _store.GetCollection(_accountId, FakeCalendar.Path)!;

    private Task<PullReport> Pull() =>
        CalDavPuller.PullAsync(_client, new StoreWriter(_store), List, FakeCalendar.Url, cancellationToken: TestContext.Current.CancellationToken);

    private IEnumerable<string?> Summaries => _store.GetTasks().Select(t => t.Summary).Order();

    [Fact]
    public async Task FirstPullIsAFullSyncThatDownloadsEverything()
    {
        _server.Put("a", "A");
        _server.Put("b", "B");

        PullReport report = await Pull();

        Assert.Equal(PullMethod.FullSync, report.Method);
        Assert.Equal((2, 2, 2), (report.Listed, report.Downloaded, report.Applied.Added));
        Assert.Equal(["A", "B"], Summaries);
        Assert.Equal(_server.CurrentToken, List.SyncToken);
    }

    [Fact]
    public async Task UnreadableResponseFailsThePullAndLogsAnError()
    {
        _server.Garbled.Add(FakeCalendar.Path);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(Pull);

        Assert.Contains("couldn't read", ex.Message, StringComparison.Ordinal);
        Assert.IsType<FormatException>(ex.InnerException, exactMatch: false);
        SyncLogEntry entry = Assert.Single(_store.GetSyncLog());
        Assert.Equal("error", entry.Result);
        Assert.Equal(ex.Message, entry.Detail);
    }

    [Fact]
    public async Task StoresTextWithCrlfLineEndingsDespiteTheXmlTransport()
    {
        _server.Put("a", "A");

        await Pull();

        string raw = Assert.Single(_store.FindItemsByUid("a")).RawIcs;
        Assert.Contains("SUMMARY:A\r\n", raw, StringComparison.Ordinal);
        Assert.DoesNotMatch("[^\r]\n", raw);
    }

    [Fact]
    public async Task NextPullFetchesOnlyWhatChanged()
    {
        _server.Put("a", "A");
        _server.Put("b", "B");
        _server.Put("c", "C");
        await Pull();
        _server.Requests.Clear();

        _server.Put("a", "A edited");
        _server.Delete("b");
        _server.Put("d", "D");
        PullReport report = await Pull();

        Assert.Equal(PullMethod.Incremental, report.Method);
        Assert.Equal((1, 1, 1), (report.Applied.Added, report.Applied.Updated, report.Applied.Deleted));
        Assert.Equal(["A edited", "C", "D"], Summaries);
        Assert.Equal(["PROPFIND", "sync-collection", "multiget 2"], _server.Requests);
    }

    [Fact]
    public async Task PullWithNoChangesDownloadsNothing()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Requests.Clear();

        PullReport report = await Pull();

        Assert.Equal((PullMethod.TokenUnchanged, 0, 0), (report.Method, report.Listed, report.Downloaded));
        Assert.Equal(["PROPFIND"], _server.Requests);
        Assert.Equal(["A"], Summaries);
        Assert.Equal(_server.CurrentToken, List.SyncToken);
    }

    [Fact]
    public async Task ExpiredTokenRestartsAsAFullSyncAndDropsVanishedItems()
    {
        _server.Put("a", "A");
        _server.Put("b", "B");
        await Pull();
        string oldToken = List.SyncToken!;

        // The server forgets our token, and "b" disappears without us seeing a deletion.
        _server.ExpiredTokens.Add(oldToken);
        _server.Delete("b");
        _server.Put("c", "C");
        PullReport report = await Pull();

        Assert.Equal(PullMethod.FullSync, report.Method);
        Assert.Equal(["A", "C"], Summaries);
        Assert.Equal(1, report.Applied.Deleted);
        Assert.Equal(1, report.Downloaded); // "a" is unchanged, so not downloaded again
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServerRestoredFromABackupIsListedInFull(bool answersWithItsOwnToken)
    {
        _server.AnswersWithItsOwnToken = answersWithItsOwnToken;
        _server.TrustsTokensAhead = true;
        _server.Put("a", "Before");
        _server.Put("b", "B");
        await Pull();
        _store.ApplyPull(List.Id, [], [], new CollectionSyncState(FakeCalendar.Token(99), null)); // from before the restore

        _server.Put("a", "After");
        _server.Delete("b");
        PullReport report = await Pull();

        Assert.Equal(PullMethod.FullSync, report.Method);
        Assert.Equal(["After"], Summaries);
        Assert.Equal(_server.CurrentToken, List.SyncToken); // so the next pull is an ordinary one
    }

    [Fact]
    public async Task FollowsTruncatedChangeLists()
    {
        foreach (string? name in new[] { "a", "b", "c", "d", "e" }) _server.Put(name, name.ToUpperInvariant());
        _server.TruncateAfter = 2;

        PullReport report = await Pull();

        Assert.Equal(5, report.Applied.Added);
        Assert.Equal(3, _server.Requests.Count(r => r == "sync-collection"));
        Assert.Equal(_server.CurrentToken, List.SyncToken);
    }

    [Fact]
    public async Task DownloadsInBatches()
    {
        for (int i = 0; i < CalDavCalendarSync.MultigetBatchSize + 5; i++) _server.Put($"t{i}", $"Task {i}");

        await Pull();

        Assert.Equal([$"multiget {CalDavCalendarSync.MultigetBatchSize}", "multiget 5"],
            _server.Requests.Where(r => r.StartsWith("multiget", StringComparison.Ordinal)));
        Assert.Equal(CalDavCalendarSync.MultigetBatchSize + 5, _store.GetTasks().Count);
    }

    [Fact]
    public async Task ItemDeletedBetweenListingAndDownloadIsTreatedAsDeleted()
    {
        _server.Put("a", "A");
        _server.Put("b", "B");
        _server.HideFromMultiget.Add(FakeCalendar.Href("b"));

        await Pull();

        Assert.Equal(["A"], Summaries);
    }

    [Fact]
    public async Task KeepsLocalChangesWhenTheServerChangesTheSameItem()
    {
        _server.Put("a", "A");
        await Pull();
        StoredItem item = _store.FindItemsByUid("a").Single();
        _store.RecordLocalEdit(item.Id, TaskEdits.SetPriority(item.RawIcs, 1, DateTimeOffset.UtcNow));

        _server.Put("a", "Server edit");
        PullReport report = await Pull();

        Assert.Equal(1, report.Applied.SkippedLocalChanges);
        Assert.Equal(["A"], Summaries);
    }

    [Fact]
    public async Task WithoutSyncCollectionComparesETagsThenUsesTheCTag()
    {
        _server.SupportsSyncCollection = false;
        _server.Put("a", "A");
        _server.Put("b", "B");

        PullReport first = await Pull();
        Assert.Equal(PullMethod.ETagListing, first.Method);
        Assert.Equal(["A", "B"], Summaries);

        _server.Requests.Clear();
        PullReport unchanged = await Pull();
        Assert.Equal(PullMethod.CTagUnchanged, unchanged.Method);
        Assert.Equal(["PROPFIND"], _server.Requests);

        _server.Put("a", "A edited");
        _server.Delete("b");
        PullReport changed = await Pull();
        Assert.Equal(PullMethod.ETagListing, changed.Method);
        Assert.Equal(1, changed.Downloaded);
        Assert.Equal(["A edited"], Summaries);
    }
}

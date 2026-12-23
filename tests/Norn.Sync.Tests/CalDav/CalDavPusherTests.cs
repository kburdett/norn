using System.Net;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>Push against a simulated server that enforces If-Match / If-None-Match.</summary>
public sealed class CalDavPusherTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoreWriter _writer;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly ManualClock _clock = new(s_now);
    private readonly long _accountId;

    public CalDavPusherTests()
    {
        _store = PimStore.Open(_db.Path);
        _writer = new StoreWriter(_store);
        _client = new CalDavClient(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), _server);
        _accountId = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null).Id;
        _store.UpsertCollection(_accountId, FakeCalendar.Path, "Tasks", null, true, false, false);
        _store.UpsertCollection(_accountId, FakeCalendar.OtherPath, "Other", null, true, false, false);
    }

    public void Dispose()
    {
        _client.Dispose();
        _store.Dispose();
        _db.Dispose();
    }

    private StoredCalendar Tasks => _store.GetCollection(_accountId, FakeCalendar.Path)!;

    private StoredCalendar Other => _store.GetCollection(_accountId, FakeCalendar.OtherPath)!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<PushReport> Push(StoredCalendar? list = null) =>
        CalDavPusher.PushAsync(_client, _writer, list ?? Tasks, list == Other ? FakeCalendar.OtherUrl : FakeCalendar.Url, _clock, Token);

    private Task<PullReport> Pull(StoredCalendar? list = null) =>
        CalDavPuller.PullAsync(_client, _writer, list ?? Tasks, list == Other ? FakeCalendar.OtherUrl : FakeCalendar.Url, _clock, Token);

    private StoredItem Item(string uid) => Assert.Single(_store.FindItemsByUid(uid));

    private void Rename(string uid, string summary)
    {
        StoredItem item = Item(uid);
        _store.RecordLocalEdit(item.Id, TaskEdits.Rename(item.RawIcs, summary, s_now));
    }

    private string? LocalSummary(string uid) => _store.GetTasks().SingleOrDefault(t => t.Uid == uid)?.Summary;

    private List<string> Writes => _server.Requests.Where(r => r.StartsWith("PUT", StringComparison.Ordinal) || r.StartsWith("DELETE", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task CreatesANewTaskOnlyIfNothingIsThere()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));

        PushReport report = await Push();

        Assert.Equal(new PushReport(1, 0, 0), report);
        Assert.True(_server.Has("new"));
        StoredItem item = Item("new");
        Assert.Equal("clean", item.LocalState);
        Assert.Equal(_server.ETagOf("new"), item.ETag);
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task PulledAfterPushingDownloadsNothing()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));
        await Push();

        PullReport pull = await Pull();

        Assert.Equal(0, pull.Downloaded);
        Assert.Equal("Pay water bill", LocalSummary("new"));
    }

    [Fact]
    public async Task UpdatesOnlyTheVersionItWasBasedOn()
    {
        _server.Put("a", "A");
        await Pull();
        Rename("a", "A renamed");

        PushReport report = await Push();

        Assert.Equal(1, report.Pushed);
        Assert.Contains("SUMMARY:A renamed", _server.Data("a"), StringComparison.Ordinal);
        Assert.Equal("clean", Item("a").LocalState);
    }

    [Fact]
    public async Task ServerChangeToAnotherFieldIsMergedAndBothSurvive()
    {
        _server.Put("a", "A");
        await Pull();
        _server.PutWith("a", "A", "PRIORITY:1"); // the phone set a priority
        Rename("a", "Changed in Norn");

        PushReport report = await Push();

        Assert.Equal(new PushReport(1, 0, 0) { Merged = 1 }, report);
        Assert.Contains("SUMMARY:Changed in Norn", _server.Data("a"), StringComparison.Ordinal);
        Assert.Contains("PRIORITY:1", _server.Data("a"), StringComparison.Ordinal);
        Assert.Equal("clean", Item("a").LocalState);
        Assert.Null(_store.GetConflictCopy(Item("a").Id));
    }

    [Fact]
    public async Task ServerChangeToTheSameFieldWinsAndTheLocalVersionIsKeptAside()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Changed on the phone");
        Rename("a", "Changed in Norn");

        PushReport report = await Push();

        Assert.Equal(new PushReport(1, 0, 0) { Merged = 1, KeptAside = 1 }, report);
        Assert.Contains("SUMMARY:Changed on the phone", _server.Data("a"), StringComparison.Ordinal);
        Assert.Equal("Changed on the phone", LocalSummary("a"));
        ConflictCopy copy = _store.GetConflictCopy(Item("a").Id)!;
        Assert.Equal(["Title"], copy.Fields);
        Assert.Contains("SUMMARY:Changed in Norn", copy.LocalIcs, StringComparison.Ordinal);
        Assert.True(_store.GetTasks().Single(t => t.Uid == "a").HasConflictCopy);

        // "Use mine": the kept title goes back on and is pushed.
        _store.ApplyConflictCopy(Item("a").Id, _clock.GetUtcNow());
        Assert.Null(_store.GetConflictCopy(Item("a").Id));
        Assert.Equal(new PushReport(1, 0, 0), await Push());
        Assert.Contains("SUMMARY:Changed in Norn", _server.Data("a"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscardingAConflictCopyKeepsTheMergedVersion()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Changed on the phone");
        Rename("a", "Changed in Norn");
        await Push();

        _store.DiscardConflictCopy(Item("a").Id);

        Assert.Null(_store.GetConflictCopy(Item("a").Id));
        Assert.Equal("Changed on the phone", LocalSummary("a"));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task AConflictIsNeitherPushedAgainNorOverwrittenByAPull()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Delete("a");
        Rename("a", "Changed in Norn");
        await Push(); // deleted on the server: can't be merged, so it waits for a decision
        _server.Requests.Clear();

        PushReport again = await Push();
        PullReport pull = await Pull();

        Assert.Equal(new PushReport(0, 0, 0), again);
        Assert.Empty(Writes);
        Assert.Equal("Changed in Norn", LocalSummary("a"));
        Assert.Equal("conflict", Item("a").LocalState);
        Assert.Equal(0, pull.Applied.Deleted);
    }

    [Fact]
    public async Task KeepMineRecreatesATaskDeletedOnTheServer()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Delete("a");
        Rename("a", "Changed in Norn");
        await Push();

        _store.ResolveConflict(Item("a").Id, keepMine: true);

        Assert.Equal(new PushReport(1, 0, 0), await Push());
        Assert.Contains("SUMMARY:Changed in Norn", _server.Data("a"), StringComparison.Ordinal);
        Assert.Equal("clean", Item("a").LocalState);
    }

    [Fact]
    public async Task UseTheServersAcceptsADeletionOnTheServer()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Delete("a");
        Rename("a", "Changed in Norn");
        await Push();

        _store.ResolveConflict(Item("a").Id, keepMine: false);

        Assert.Empty(_store.FindItemsByUid("a"));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task AChangeOnTheServerToATaskDeletedHereCanBeKeptOrDeletedAnyway()
    {
        _server.Put("a", "A");
        _server.Put("b", "B");
        await Pull();
        _server.Put("a", "A changed on the phone");
        _server.Put("b", "B changed on the phone");
        _store.RecordLocalDelete(Item("a").Id);
        _store.RecordLocalDelete(Item("b").Id);
        Assert.Equal(2, (await Push()).Conflicts);

        _store.ResolveConflict(Item("a").Id, keepMine: false); // keep the server's version
        _store.ResolveConflict(Item("b").Id, keepMine: true);  // delete it anyway
        await Push();

        Assert.Equal("A changed on the phone", LocalSummary("a"));
        Assert.True(_server.Has("a"));
        Assert.False(_server.Has("b"));
        Assert.Empty(_store.FindItemsByUid("b"));
    }

    [Fact]
    public async Task EditOfATaskDeletedOnTheServerIsAConflict()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Delete("a");
        Rename("a", "Changed in Norn");

        PushReport report = await Push();

        Assert.Equal(1, report.Conflicts);
        Assert.False(_server.Has("a"));
        Assert.Contains("deleted on the server", Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);
        ConflictVersions versions = _store.GetConflict(Item("a").Id)!;
        Assert.Null(versions.ServerIcs);
        Assert.NotNull(versions.BaseIcs);
    }

    [Fact]
    public async Task DeletesOnlyTheVersionItWasBasedOn()
    {
        _server.Put("a", "A");
        _server.Put("b", "B");
        await Pull();
        _store.RecordLocalDelete(Item("a").Id);
        Assert.DoesNotContain(_store.GetTasks(), t => t.Uid == "a"); // hidden at once

        PushReport report = await Push();

        Assert.Equal(1, report.Pushed);
        Assert.False(_server.Has("a"));
        Assert.Empty(_store.FindItemsByUid("a"));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task DeletingWhatTheServerAlreadyDeletedIsFine()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Delete("a");
        _store.RecordLocalDelete(Item("a").Id);

        Assert.Equal(new PushReport(1, 0, 0), await Push());
    }

    [Fact]
    public async Task DeletingATaskChangedOnTheServerIsAConflict()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Changed on the phone");
        _store.RecordLocalDelete(Item("a").Id);

        Assert.Equal(1, (await Push()).Conflicts);
        Assert.True(_server.Has("a"));
    }

    [Fact]
    public async Task EditsToANewTaskFoldIntoOneUpload()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "First title", s_now));
        Rename("new", "Second title");

        Assert.Equal("create", Assert.Single(_store.GetOutbox()).Operation);
        await Push();

        Assert.Equal(["PUT new.ics"], Writes);
        Assert.Contains("SUMMARY:Second title", _server.Data("new"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewTaskDeletedBeforePushingNeverReachesTheServer()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Oops", s_now));
        _store.RecordLocalDelete(Item("new").Id);

        await Push();

        Assert.Empty(Writes);
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task MoveUploadsToTheNewListThenDeletesTheOldCopy()
    {
        _server.Put("a", "A");
        await Pull();
        await Pull(Other);
        _store.RecordLocalMove(Item("a").Id, Other.Id);

        PushReport report = await Push(Other);

        Assert.Equal(1, report.Pushed);
        Assert.Equal(["PUT a.ics", "DELETE a.ics"], Writes);
        Assert.True(_server.Has("a", FakeCalendar.OtherPath));
        Assert.False(_server.Has("a"));
        StoredItem item = Item("a");
        Assert.Equal(("Other", "clean"), (item.ListName, item.LocalState));
    }

    [Fact]
    public async Task PullingTheOldListBeforeAMoveIsPushedDoesNotBringTheTaskBack()
    {
        _server.Put("a", "A");
        await Pull();
        _store.RecordLocalMove(Item("a").Id, Other.Id);
        _store.ResetSyncState(Tasks.Id); // force a full listing of the old list

        await Pull();

        Assert.Equal("Other", Item("a").ListName);
    }

    [Fact]
    public async Task AHalfFinishedMoveResumesWithoutUploadingAgain()
    {
        _server.Put("a", "A");
        await Pull();
        _store.RecordLocalMove(Item("a").Id, Other.Id);
        _server.FailNext("DELETE", HttpStatusCode.ServiceUnavailable);

        PushReport first = await Push(Other);
        Assert.Equal(new PushReport(0, 0, 1), first);
        Assert.True(_server.Has("a", FakeCalendar.OtherPath)); // the upload stuck

        _server.Requests.Clear();
        _clock.Advance(TimeSpan.FromMinutes(5));
        PushReport second = await Push(Other);

        Assert.Equal(1, second.Pushed);
        Assert.Equal(["DELETE a.ics"], Writes);
        Assert.False(_server.Has("a"));
    }

    [Fact]
    public async Task FailuresRetryAfterAGrowingDelay()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));
        _server.FailNext("PUT", HttpStatusCode.ServiceUnavailable);
        _server.FailNext("PUT", HttpStatusCode.ServiceUnavailable);

        Assert.Equal(1, (await Push()).Failed);
        Assert.Equal(new PushReport(0, 0, 0), await Push()); // waiting out the 1-minute delay

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, (await Push()).Failed); // second failure: now waits 2 minutes
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new PushReport(0, 0, 0), await Push());

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, (await Push()).Pushed);
        Assert.True(_server.Has("new"));
    }

    [Fact]
    public async Task AServerThatRewritesUploadsIsReadBack()
    {
        _server.RewritesUploads = true;
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));

        await Push();

        StoredItem item = Item("new");
        Assert.Contains("X-SERVER-ADDED:yes", item.RawIcs, StringComparison.Ordinal);
        Assert.Equal(_server.ETagOf("new"), item.ETag);
    }

    [Fact]
    public void AReadOnlyListRefusesLocalChanges()
    {
        StoredCalendar readOnly = _store.UpsertCollection(_accountId, "/remote.php/dav/calendars/norn/shared/", "Shared", null, true, false, true);

        Assert.Throws<StoreRefusalException>(() =>
            _store.RecordLocalCreate(readOnly.Id, "new", TaskEdits.NewTask("new", "Nope", s_now)));
    }
}

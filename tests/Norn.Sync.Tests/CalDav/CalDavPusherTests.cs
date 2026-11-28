using System.Net;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>Push against a simulated server that enforces If-Match / If-None-Match.</summary>
public sealed class CalDavPusherTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly ManualClock _clock = new(Now);
    private readonly long _accountId;

    public CalDavPusherTests()
    {
        _store = PimStore.Open(_db.Path);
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
        CalDavPusher.PushAsync(_client, _store, list ?? Tasks, list == Other ? FakeCalendar.OtherUrl : FakeCalendar.Url, _clock, Token);

    private Task<PullReport> Pull(StoredCalendar? list = null) =>
        CalDavPuller.PullAsync(_client, _store, list ?? Tasks, list == Other ? FakeCalendar.OtherUrl : FakeCalendar.Url, Token);

    private StoredItem Item(string uid) => Assert.Single(_store.FindItemsByUid(uid));

    private void Rename(string uid, string summary)
    {
        var item = Item(uid);
        _store.RecordLocalEdit(item.Id, TaskEdits.Rename(item.RawIcs, summary, Now));
    }

    private string? LocalSummary(string uid) => _store.GetTasks().SingleOrDefault(t => t.Uid == uid)?.Summary;

    private List<string> Writes => _server.Requests.Where(r => r.StartsWith("PUT", StringComparison.Ordinal) || r.StartsWith("DELETE", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task CreatesANewTaskOnlyIfNothingIsThere()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", Now));

        var report = await Push();

        Assert.Equal(new PushReport(1, 0, 0), report);
        Assert.True(_server.Has("new"));
        var item = Item("new");
        Assert.Equal("clean", item.LocalState);
        Assert.Equal(_server.ETagOf("new"), item.ETag);
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task PulledAfterPushingDownloadsNothing()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", Now));
        await Push();

        var pull = await Pull();

        Assert.Equal(0, pull.Downloaded);
        Assert.Equal("Pay water bill", LocalSummary("new"));
    }

    [Fact]
    public async Task UpdatesOnlyTheVersionItWasBasedOn()
    {
        _server.Put("a", "A");
        await Pull();
        Rename("a", "A renamed");

        var report = await Push();

        Assert.Equal(1, report.Pushed);
        Assert.Contains("SUMMARY:A renamed", _server.Data("a"), StringComparison.Ordinal);
        Assert.Equal("clean", Item("a").LocalState);
    }

    [Fact]
    public async Task ServerChangeSinceTheEditIsAConflictNotAnOverwrite()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Changed on the phone");
        Rename("a", "Changed in Norn");

        var report = await Push();

        Assert.Equal(new PushReport(0, 1, 0), report);
        Assert.Contains("SUMMARY:Changed on the phone", _server.Data("a"), StringComparison.Ordinal);
        Assert.Equal("conflict", Item("a").LocalState);
        Assert.Equal("Changed in Norn", LocalSummary("a"));
        Assert.Contains("changed on the server", Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);

        // All three versions are kept for the merge.
        var versions = _store.GetConflict(Item("a").Id)!;
        Assert.Contains("SUMMARY:A\r\n", versions.BaseIcs, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Changed in Norn", versions.LocalIcs, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Changed on the phone", versions.ServerIcs, StringComparison.Ordinal);
        Assert.Equal(_server.ETagOf("a"), versions.ServerETag);
    }

    [Fact]
    public async Task AConflictIsNeitherPushedAgainNorOverwrittenByAPull()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Changed on the phone");
        Rename("a", "Changed in Norn");
        await Push();
        _server.Requests.Clear();

        var again = await Push();
        var pull = await Pull();

        Assert.Equal(new PushReport(0, 0, 0), again);
        Assert.Empty(Writes);
        Assert.Equal("Changed in Norn", LocalSummary("a"));
        Assert.Equal(1, pull.Applied.SkippedLocalChanges);
    }

    [Fact]
    public async Task EditOfATaskDeletedOnTheServerIsAConflict()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Delete("a");
        Rename("a", "Changed in Norn");

        var report = await Push();

        Assert.Equal(1, report.Conflicts);
        Assert.False(_server.Has("a"));
        Assert.Contains("deleted on the server", Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);
        var versions = _store.GetConflict(Item("a").Id)!;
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

        var report = await Push();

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
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "First title", Now));
        Rename("new", "Second title");

        Assert.Equal("create", Assert.Single(_store.GetOutbox()).Operation);
        await Push();

        Assert.Equal(["PUT new.ics"], Writes);
        Assert.Contains("SUMMARY:Second title", _server.Data("new"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewTaskDeletedBeforePushingNeverReachesTheServer()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Oops", Now));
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

        var report = await Push(Other);

        Assert.Equal(1, report.Pushed);
        Assert.Equal(["PUT a.ics", "DELETE a.ics"], Writes);
        Assert.True(_server.Has("a", FakeCalendar.OtherPath));
        Assert.False(_server.Has("a"));
        var item = Item("a");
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

        var first = await Push(Other);
        Assert.Equal(new PushReport(0, 0, 1), first);
        Assert.True(_server.Has("a", FakeCalendar.OtherPath)); // the upload stuck

        _server.Requests.Clear();
        _clock.Advance(TimeSpan.FromMinutes(5));
        var second = await Push(Other);

        Assert.Equal(1, second.Pushed);
        Assert.Equal(["DELETE a.ics"], Writes);
        Assert.False(_server.Has("a"));
    }

    [Fact]
    public async Task FailuresRetryAfterAGrowingDelay()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", Now));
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
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", Now));

        await Push();

        var item = Item("new");
        Assert.Contains("X-SERVER-ADDED:yes", item.RawIcs, StringComparison.Ordinal);
        Assert.Equal(_server.ETagOf("new"), item.ETag);
    }

    [Fact]
    public void AReadOnlyListRefusesLocalChanges()
    {
        var readOnly = _store.UpsertCollection(_accountId, "/remote.php/dav/calendars/norn/shared/", "Shared", null, true, false, true);

        Assert.Throws<InvalidOperationException>(() =>
            _store.RecordLocalCreate(readOnly.Id, "new", TaskEdits.NewTask("new", "Nope", Now)));
    }
}

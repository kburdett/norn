using System.Net;
using Microsoft.Extensions.Time.Testing;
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
    private readonly FakeTimeProvider _clock = new(s_now);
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
        CalDavPuller.PullAsync(_client, _writer, list ?? Tasks, list == Other ? FakeCalendar.OtherUrl : FakeCalendar.Url, _clock, cancellationToken: Token);

    private StoredItem Item(string uid) => Assert.Single(_store.FindItemsByUid(uid));

    private void Rename(string uid, string summary)
    {
        StoredItem item = Item(uid);
        _store.RecordLocalEdit(item.Id, TaskEdits.Rename(item.RawIcs, summary, s_now));
    }

    private string? LocalSummary(string uid) => _store.GetTasks().SingleOrDefault(t => t.Uid == uid)?.Summary;

    private List<string> Writes => _server.Requests
        .Where(r => r.StartsWith("PUT", StringComparison.Ordinal) || r.StartsWith("DELETE", StringComparison.Ordinal)).ToList();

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
    public async Task TheDelayBetweenRetriesNeverPassesAnHour()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));
        for (int i = 0; i < 10; i++)
        {
            _server.FailNext("PUT", HttpStatusCode.ServiceUnavailable);
            Assert.Equal(1, (await Push()).Failed);
            _clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal(1, (await Push()).Pushed);
    }

    [Fact]
    public async Task RetryNowDoesntWaitOutTheDelay()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));
        _server.FailNext("PUT", HttpStatusCode.ServiceUnavailable);
        await Push();
        Assert.Equal(new PushReport(0, 0, 0), await Push());

        _store.RetryNow();

        Assert.Equal(new PushReport(1, 0, 0), await Push());
    }

    [Fact]
    public async Task AnUnreachableServerFailsEachChangeAndKeepsItForLater()
    {
        _server.Put("a", "A");
        await Pull();
        Rename("a", "A renamed");
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));
        _server.During("PUT a.ics", () => throw new HttpRequestException("No such host is known."));
        _server.During("PUT new.ics", () => throw new TaskCanceledException("The request timed out."));

        Assert.Equal(new PushReport(0, 0, 2), await Push());

        Assert.Equal(["dirty", "new"], new[] { Item("a"), Item("new") }.Select(i => i.LocalState));
        Assert.Collection(_store.GetOutbox(),
            a => Assert.StartsWith($"Couldn't reach {FakeCalendar.Origin}", a.LastError, StringComparison.Ordinal),
            b => Assert.Contains("didn't respond", b.LastError, StringComparison.Ordinal));

        _store.RetryNow();
        Assert.Equal(new PushReport(2, 0, 0), await Push());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "is the list read-only?")]
    [InlineData(HttpStatusCode.InsufficientStorage, "507")]
    public async Task ARefusedDeleteSaysWhyAndTriesAgain(HttpStatusCode status, string expected)
    {
        _server.Put("a", "A");
        await Pull();
        _store.RecordLocalDelete(Item("a").Id);
        _server.FailNext("DELETE", status);

        Assert.Equal(1, (await Push()).Failed);
        Assert.Contains(expected, Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);

        _store.RetryNow();
        Assert.Equal(1, (await Push()).Pushed);
        Assert.False(_server.Has("a"));
    }

    [Fact]
    public async Task AServerThatChangesTheTaskAgainDuringAMergeIsMergedNextTime()
    {
        _server.Put("a", "A");
        await Pull();
        _server.PutWith("a", "A", "PRIORITY:1");
        Rename("a", "Changed in Norn");
        // The first upload is refused, so Norn reads the server's version; before the merge arrives, it changes again.
        _server.During("multiget", () => _server.During("PUT a.ics", () => _server.PutWith("a", "A", "PRIORITY:1", "DESCRIPTION:From the phone")));

        Assert.Equal(new PushReport(0, 0, 1), await Push());
        Assert.Contains("merged again on the next sync", Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);

        _store.RetryNow();
        Assert.Equal(new PushReport(1, 0, 0) { Merged = 1 }, await Push());
        foreach (string line in new[] { "SUMMARY:Changed in Norn", "PRIORITY:1", "DESCRIPTION:From the phone" })
            Assert.Contains(line, _server.Data("a"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerVersionThatCantBeReadWaitsAsAConflictAndMineCanReplaceIt()
    {
        _server.Put("a", "A");
        await Pull();
        _server.PutRaw("a", "not a calendar");
        Rename("a", "Changed in Norn");

        Assert.Equal(new PushReport(0, 1, 0), await Push());
        Assert.Equal("not a calendar", _server.Data("a")); // never overwritten without asking
        Assert.Equal("not a calendar", _store.GetConflict(Item("a").Id)!.ServerIcs);

        _store.ResolveConflict(Item("a").Id, keepMine: true);
        Assert.Equal(new PushReport(1, 0, 0), await Push());
        Assert.Contains("SUMMARY:Changed in Norn", _server.Data("a"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TakingAServerVersionThatCantBeReadKeepsItWithItsError()
    {
        _server.Put("a", "A");
        await Pull();
        _server.PutRaw("a", "not a calendar");
        Rename("a", "Changed in Norn");
        await Push();
        long id = Item("a").Id;

        _store.ResolveConflict(id, keepMine: false);

        TaskDetail detail = _store.GetTaskDetail(id)!;
        Assert.Equal(("not a calendar", "clean"), (detail.RawIcs, detail.LocalState));
        Assert.NotNull(detail.ParseError);
        Assert.False(detail.IsEditable);
        Assert.Empty(_store.GetOutbox());

        // Once another app repairs it, a sync brings the task back.
        _server.Put("a", "Repaired");
        await Pull();
        Assert.Equal("Repaired", LocalSummary("a"));
    }

    [Theory]
    [InlineData(true, "Mine")]
    [InlineData(false, "Theirs")]
    public async Task ANewTaskWhoseAddressIsTakenIsAConflictToDecide(bool keepMine, string expected)
    {
        _server.Put("same", "Theirs");
        _store.RecordLocalCreate(Tasks.Id, "same", TaskEdits.NewTask("same", "Mine", s_now));

        Assert.Equal(new PushReport(0, 1, 0), await Push());
        Assert.Contains("already exists", Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);
        Assert.Equal("create", _store.GetConflict(Item("same").Id)!.Operation);
        Assert.Contains("SUMMARY:Theirs", _server.Data("same"), StringComparison.Ordinal);

        _store.ResolveConflict(Item("same").Id, keepMine);
        Assert.Equal(new PushReport(keepMine ? 1 : 0, 0, 0), await Push());

        Assert.Equal(expected, LocalSummary("same"));
        Assert.Contains($"SUMMARY:{expected}", _server.Data("same"), StringComparison.Ordinal);
        Assert.Equal(("clean", _server.ETagOf("same")), (Item("same").LocalState, Item("same").ETag));
    }

    [Fact]
    public async Task AMoveOntoATakenAddressIsAConflictAndTheOldCopyStays()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Someone else's", FakeCalendar.OtherPath);
        _store.RecordLocalMove(Item("a").Id, Other.Id);

        Assert.Equal(new PushReport(0, 1, 0), await Push(Other));

        Assert.Contains("already exists at the new address", Assert.Single(_store.GetOutbox()).LastError, StringComparison.Ordinal);
        Assert.True(_server.Has("a"));
        Assert.Contains("SUMMARY:Someone else's", _server.Data("a", FakeCalendar.OtherPath), StringComparison.Ordinal);
        Assert.True(_store.GetConflict(Item("a").Id)!.AddressTaken);
    }

    [Fact]
    public async Task FinishingAMoveOntoATakenAddressReplacesWhatsThere()
    {
        await MoveOntoATakenAddress();

        _store.ResolveConflict(Item("a").Id, keepMine: true); // "Finish the move"
        Assert.Equal(new PushReport(1, 0, 0), await Push(Other));

        Assert.Contains("SUMMARY:A", _server.Data("a", FakeCalendar.OtherPath), StringComparison.Ordinal);
        Assert.False(_server.Has("a"));
        Assert.Equal(("Other", "clean", _server.ETagOf("a", FakeCalendar.OtherPath)), (Item("a").ListName, Item("a").LocalState, Item("a").ETag));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task FinishingAMoveOnlyReplacesTheVersionTheUserWasAskedAbout()
    {
        await MoveOntoATakenAddress();
        _store.ResolveConflict(Item("a").Id, keepMine: true);
        _server.Put("a", "Changed again", FakeCalendar.OtherPath);

        Assert.Equal(new PushReport(0, 1, 0), await Push(Other));

        Assert.Contains("SUMMARY:Changed again", _server.Data("a", FakeCalendar.OtherPath), StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Changed again", _store.GetConflict(Item("a").Id)!.ServerIcs, StringComparison.Ordinal);
        Assert.True(_server.Has("a"));
    }

    [Fact]
    public async Task UndoingAMoveOntoATakenAddressSettlesTheConflict()
    {
        IReadOnlyList<ItemSnapshot> before = await MoveOntoATakenAddress();

        _store.UndoMove(before);

        Assert.Equal(("Tasks", "dirty"), (Item("a").ListName, Item("a").LocalState));
        Assert.Equal(new PushReport(1, 0, 0), await Push());
        Assert.Contains("SUMMARY:Someone else's", _server.Data("a", FakeCalendar.OtherPath), StringComparison.Ordinal);

        // Moving it again asks again, rather than replacing what's there on the strength of the last time.
        _store.RecordLocalMove(Item("a").Id, Other.Id);
        Assert.Equal(new PushReport(0, 1, 0), await Push(Other));
    }

    /// <summary>Moves a pulled task to a list that has another version of it: a conflict. Returns it as it was before.</summary>
    private async Task<IReadOnlyList<ItemSnapshot>> MoveOntoATakenAddress()
    {
        _server.Put("a", "A");
        await Pull();
        _server.Put("a", "Someone else's", FakeCalendar.OtherPath);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Item("a").Id, withSubtasks: false);
        _store.RecordLocalMove(Item("a").Id, Other.Id);
        Assert.Equal(new PushReport(0, 1, 0), await Push(Other));
        return before;
    }

    [Fact]
    public async Task AnOldCopyChangedAfterTheMoveIsOnlyDeletedOnceTheUserSaysTo()
    {
        _server.Put("a", "A");
        await Pull();
        _store.RecordLocalMove(Item("a").Id, Other.Id);
        _server.During("DELETE a.ics", () => _server.Put("a", "Changed on the phone"));

        Assert.Equal(new PushReport(0, 1, 0), await Push(Other));
        long id = Item("a").Id;
        Assert.Equal(("move", false), (_store.GetConflict(id)!.Operation, _store.GetConflict(id)!.AddressTaken));
        Assert.Contains("SUMMARY:Changed on the phone", _server.Data("a"), StringComparison.Ordinal);
        Assert.Contains("can only be finished",
            Assert.Throws<StoreRefusalException>(() => _store.ResolveConflict(id, keepMine: false)).Message, StringComparison.Ordinal);

        _store.ResolveConflict(id, keepMine: true); // "Finish the move"
        _server.Requests.Clear();
        Assert.Equal(new PushReport(1, 0, 0), await Push(Other));

        Assert.Equal(["DELETE a.ics"], Writes); // the new copy was there already
        Assert.Equal((false, true), (_server.Has("a"), _server.Has("a", FakeCalendar.OtherPath)));
        Assert.Equal(("Other", "clean"), (Item("a").ListName, Item("a").LocalState));
    }

    [Fact]
    public async Task AnEditedTaskThatIsMovedTakesTheEditAlong()
    {
        _server.Put("a", "A");
        await Pull();
        Rename("a", "Edited and moved");
        _store.RecordLocalMove(Item("a").Id, Other.Id);

        Assert.Equal("move", Assert.Single(_store.GetOutbox()).Operation);
        Assert.Equal(1, (await Push(Other)).Pushed);
        Assert.Contains("SUMMARY:Edited and moved", _server.Data("a", FakeCalendar.OtherPath), StringComparison.Ordinal);
        Assert.False(_server.Has("a"));
    }

    [Fact]
    public async Task AnEditedTaskThatIsDeletedIsOnlyDeleted()
    {
        _server.Put("a", "A");
        await Pull();
        Rename("a", "Edited and deleted");
        _store.RecordLocalDelete(Item("a").Id);

        Assert.Equal("delete", Assert.Single(_store.GetOutbox()).Operation);
        Assert.Equal(1, (await Push()).Pushed);
        Assert.Equal(["DELETE a.ics"], Writes);
        Assert.False(_server.Has("a"));
    }

    [Fact]
    public async Task ANewTaskMovedBeforePushingIsOnlyCreatedInTheNewList()
    {
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", s_now));
        _store.RecordLocalMove(Item("new").Id, Other.Id);

        Assert.Equal(new PushReport(0, 0, 0), await Push());
        Assert.Equal(new PushReport(1, 0, 0), await Push(Other));
        Assert.Equal(["PUT new.ics"], Writes);
        Assert.True(_server.Has("new", FakeCalendar.OtherPath));
    }

    /// <summary>Stalwart refuses with 412, which for a smaller task would mean a conflict.</summary>
    [Fact]
    public async Task ATaskTooBigForTheServerIsAFailureNotAConflict()
    {
        _server.Put("edited", "Small");
        _server.Put("moved", new string('x', 2000)); // from before the limit
        await Pull();
        _server.MaxBytes = 1000;
        StoredItem edited = Item("edited");
        _store.RecordLocalEdit(edited.Id, TaskEdits.SetDescription(edited.RawIcs, new string('x', 2000), s_now));
        _store.RecordLocalCreate(Tasks.Id, "new", TaskEdits.NewTask("new", new string('x', 2000), s_now));
        _store.MoveTask(Item("moved").Id, Other.Id);

        Assert.Equal(new PushReport(0, 0, 2), await Push());
        Assert.Equal(new PushReport(0, 0, 1), await Push(Other));

        Assert.All(_store.GetOutbox(), o => Assert.StartsWith("The task is too big for the server", o.LastError, StringComparison.Ordinal));
        Assert.Equal(TestIcs.Todo("edited", "Small"), _server.Data("edited"));
        Assert.True(_server.Has("moved"));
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

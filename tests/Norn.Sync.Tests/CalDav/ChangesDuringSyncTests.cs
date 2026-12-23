using Microsoft.Extensions.Time.Testing;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>
/// Changes the user or an agent makes while a sync has a request on its way. Each must survive,
/// and the next sync must leave both sides the same.
/// </summary>
public sealed class ChangesDuringSyncTests : IAsyncDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoreWriter _writer;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly FakeTimeProvider _clock = new(s_now);
    private readonly StoredAccount _account;
    private readonly long _tasks;
    private readonly long _other;

    public ChangesDuringSyncTests()
    {
        _store = PimStore.Open(_db.Path);
        _writer = new StoreWriter(_store);
        _client = new CalDavClient(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), _server);
        _account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null);
        _store.UpsertCollection(_account.Id, FakeCalendar.Path, "Tasks", null, true, false, false);
        _store.UpsertCollection(_account.Id, FakeCalendar.OtherPath, "Other", null, true, false, false);
        _tasks = _store.GetCollection(_account.Id, FakeCalendar.Path)!.Id;
        _other = _store.GetCollection(_account.Id, FakeCalendar.OtherPath)!.Id;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _writer.DisposeAsync();
        _db.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<AccountSyncReport> Sync() => CalDavAccounts.SyncAsync(_client, _writer, _account, new SyncOptions(RetryFailedNow: true), _clock, Token);

    private StoredItem Item(string uid = "a") => Assert.Single(_store.FindItemsByUid(uid));

    private void Rename(string summary, string uid = "a") => _store.EditTask(Item(uid).Id, raw => TaskEdits.Rename(raw, summary, s_now));

    private long Create(string uid = "a", string summary = "A") => _store.RecordLocalCreate(_tasks, uid, TaskEdits.NewTask(uid, summary, s_now)).Id;

    /// <summary>A task on both sides, with a rename waiting to be pushed.</summary>
    private async Task SyncedThenRenamed()
    {
        _server.Put("a", "A");
        await Sync();
        Rename("First edit");
    }

    /// <summary>Syncs again, then expects the task in one list on both sides, with nothing left to do.</summary>
    private async Task EndsWith(string summary, string collection = FakeCalendar.Path)
    {
        AccountSyncReport report = await Sync();

        Assert.Equal(0, report.Conflicts);
        Assert.Equal(0, report.Failures);
        Assert.Contains($"SUMMARY:{summary}", _server.Data("a", collection), StringComparison.Ordinal);
        Assert.False(_server.Has("a", collection == FakeCalendar.Path ? FakeCalendar.OtherPath : FakeCalendar.Path));
        StoredTask task = Assert.Single(_store.GetTasks());
        Assert.Equal(summary, task.Summary);
        Assert.Equal("clean", Item().LocalState);
        Assert.Equal(collection == FakeCalendar.Path ? _tasks : _other, Item().CalendarId);
        Assert.Empty(_store.GetOutbox());
    }

    private async Task EndsDeleted()
    {
        await Sync();
        Assert.False(_server.Has("a"));
        Assert.False(_server.Has("a", FakeCalendar.OtherPath));
        Assert.Empty(_store.FindItemsByUid("a"));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task AnEditDoesntWaitForTheRequest()
    {
        await SyncedThenRenamed();
        bool edited = false;
        // The upload is answered only once this returns, so a sync that held the store would hang here.
        _server.During("PUT a.ics", async () =>
        {
            await _writer.RunAsync(_ => Rename("Second edit"), Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            edited = true;
        });

        await Sync();

        Assert.True(edited);
        await EndsWith("Second edit");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the server returns no ETag and its own version of the text
    public async Task EditedWhileItsEditUploads(bool rewrites)
    {
        await SyncedThenRenamed();
        _server.RewritesUploads = rewrites;
        _server.During("PUT a.ics", () => Rename("Second edit"));

        await Sync();

        Assert.Equal("Second edit", Assert.Single(_store.GetTasks()).Summary);
        Assert.Equal("dirty", Item().LocalState);
        _server.RewritesUploads = false;
        await EndsWith("Second edit");
        if (rewrites) Assert.Contains("X-SERVER-ADDED", _server.Data("a"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditedWhileItsMergeIsUploading()
    {
        await SyncedThenRenamed();
        _server.PutWith("a", "A", "PRIORITY:1");
        _server.During("multiget", () => Rename("Second edit")); // the push fetches the server's version

        await Sync();
        await EndsWith("Second edit");

        Assert.Contains("PRIORITY:1", _server.Data("a"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletedWhileItsEditUploads()
    {
        await SyncedThenRenamed();
        _server.During("PUT a.ics", () => _store.DeleteTask(Item().Id));

        await Sync();

        Assert.Empty(_store.GetTasks());
        await EndsDeleted();
    }

    [Fact]
    public async Task MovedWhileItsEditUploads()
    {
        await SyncedThenRenamed();
        _server.During("PUT a.ics", () => _store.MoveTask(Item().Id, _other));

        await Sync();
        await EndsWith("First edit", FakeCalendar.OtherPath);
    }

    [Fact]
    public async Task ANewTaskEditedWhileItUploads()
    {
        Create();
        _server.During("PUT a.ics", () => Rename("Second edit"));

        await Sync();
        await EndsWith("Second edit");
    }

    [Fact]
    public async Task ANewTaskDeletedWhileItUploadsDoesntComeBack()
    {
        long id = Create();
        _server.During("PUT a.ics", () => _store.DeleteTask(id));

        await Sync();

        Assert.Empty(_store.GetTasks());
        await EndsDeleted();
    }

    [Fact]
    public async Task ANewTaskDeletedWhileItUploadsCanStillBeUndone()
    {
        long id = Create();
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(id, withSubtasks: true);
        _server.During("PUT a.ics", () =>
        {
            _store.DeleteTask(id);
            Create("b", "B"); // SQLite gives it the deleted task's id
        });
        await Sync();
        Assert.Equal(id, Item("b").Id);

        _store.RestoreDeleted(before, s_now);
        await Sync();

        Assert.True(_server.Has("a"));
        Assert.True(_server.Has("b"));
        Assert.Contains("SUMMARY:B", _server.Data("b"), StringComparison.Ordinal);
        Assert.Equal(["A", "B"], _store.GetTasks().Select(t => t.Summary).Order(StringComparer.Ordinal));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task ANewTaskDeletedAndBroughtBackWhileItUploads()
    {
        long id = Create();
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(id, withSubtasks: true);
        _server.During("PUT a.ics", () =>
        {
            _store.DeleteTask(id);
            _store.RestoreDeleted(before, s_now);
        });

        await Sync();
        await EndsWith("A");
    }

    [Fact]
    public async Task ANewTaskMovedWhileItUploadsIsntDuplicated()
    {
        long id = Create();
        _server.During("PUT a.ics", () => _store.MoveTask(id, _other));

        await Sync();
        await EndsWith("A", FakeCalendar.OtherPath);
    }

    [Fact]
    public async Task ADeleteUndoneWhileItsSentKeepsTheTask()
    {
        _server.Put("a", "A");
        await Sync();
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Item().Id, withSubtasks: true);
        _store.DeleteTask(Item().Id);
        _server.During("DELETE a.ics", () => _store.RestoreDeleted(before, s_now));

        await Sync();

        Assert.Equal("A", Assert.Single(_store.GetTasks()).Summary);
        await EndsWith("A");
    }

    [Theory]
    [InlineData("PUT a.ics")]
    [InlineData("DELETE a.ics")]
    public async Task EditedWhileItsMoveIsSent(string request)
    {
        _server.Put("a", "A");
        await Sync();
        _store.MoveTask(Item().Id, _other);
        _server.During(request, () => Rename("Second edit"));

        await Sync();
        await EndsWith("Second edit", FakeCalendar.OtherPath);
    }

    [Fact]
    public async Task EditedBetweenTheTwoHalvesOfAMove()
    {
        _server.Put("a", "A");
        await Sync();
        _store.MoveTask(Item().Id, _other);
        _server.FailNext("DELETE", System.Net.HttpStatusCode.ServiceUnavailable);
        await Sync();
        Rename("Second edit");

        await Sync();
        await EndsWith("Second edit", FakeCalendar.OtherPath);
    }

    [Fact]
    public async Task AMoveUndoneWhileItUploadsLeavesOneCopy()
    {
        _server.Put("a", "A");
        await Sync();
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Item().Id, withSubtasks: true);
        _store.MoveTask(Item().Id, _other);
        _server.During("PUT a.ics", () => _store.UndoMove(before));

        await Sync();
        await EndsWith("A");
    }

    [Fact]
    public async Task ALaterChangeIsSentAsItIsByThen()
    {
        Create();
        Create("b", "B");
        _server.During("PUT a.ics", () => Rename("B, edited", "b"));

        await Sync();

        Assert.Contains("SUMMARY:B\\, edited", _server.Data("b"), StringComparison.Ordinal);
        Assert.Single(_server.Requests, "PUT b.ics");
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public async Task EditedWhileAServerChangeDownloads()
    {
        _server.Put("a", "A");
        await Sync();
        _server.PutWith("a", "A", "PRIORITY:1");
        _server.During("multiget", () => Rename("Edited here"));

        await Sync();

        Assert.Equal("Edited here", Assert.Single(_store.GetTasks()).Summary);
        await EndsWith("Edited here");
        Assert.Contains("PRIORITY:1", _server.Data("a"), StringComparison.Ordinal);
    }
}

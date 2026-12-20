using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Rebuilding an account from the server, removing one, and the sync history.</summary>
public sealed class PimStoreAccountsTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredAccount _account;
    private readonly StoredAccount _other;
    private readonly StoredCalendar _list;
    private readonly StoredCalendar _otherList;

    public PimStoreAccountsTests()
    {
        _store = PimStore.Open(_db.Path);
        _account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _other = _store.UpsertAccount(new Uri("https://other.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(_account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _otherList = _store.UpsertCollection(_other.Id, "/cal/mine/", "Mine", null, true, false, false);
        _store.ApplyPull(_list.Id, [Item("/cal/tasks/", "a", "Pay water bill"), Item("/cal/tasks/", "b", "B")], [], new CollectionSyncState("t1", "c1"));
        _store.ApplyPull(_otherList.Id, [Item("/cal/mine/", "c", "C")], [], new CollectionSyncState("t9", null));
        _store.RecordLocalEdit(_store.FindItemsByUid("b").Single().Id, TestIcs.Todo("b", "B edited"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string list, string uid, string summary) => new($"{list}{uid}.ics", "\"1\"", TestIcs.Todo(uid, summary));

    [Fact]
    public void AnAccountCanBeRenamedAndSignInWithAnotherUserName()
    {
        _store.UpdateAccount(_account.Id, " Home ", "norn@example.com");

        StoredAccount updated = _store.GetAccounts().Single(a => a.Id == _account.Id);
        Assert.Equal("Home", updated.DisplayName);
        Assert.Equal("norn@example.com", updated.UserName);
        Assert.Single(_store.GetTasks(_list.Id), t => t.Uid == "a"); // its tasks stay

        // Rediscovery finds the same row by server and the new user name, and keeps the chosen name.
        StoredAccount again = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn@example.com", new Uri("https://cloud.example.com/p/norn/"), null);
        Assert.Equal(_account.Id, again.Id);
        Assert.Equal("Home", again.DisplayName);
        Assert.Equal(new Uri("https://cloud.example.com/p/norn/"), _store.GetPrincipalUrl(_account.Id));
    }

    [Fact]
    public void AUserNameAnotherAccountUsesOnTheSameServerIsRefused()
    {
        StoredAccount second = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "other", null, null);
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => _store.UpdateAccount(second.Id, "Other", "norn"));
        Assert.Contains("already signs in", ex.Message, StringComparison.Ordinal);
        Assert.Equal("other", _store.GetAccounts().Single(a => a.Id == second.Id).UserName);
    }

    [Fact]
    public void CountsAnAccountsPendingChanges()
    {
        Assert.Equal(1, _store.CountPendingChanges(_account.Id));
        Assert.Equal(0, _store.CountPendingChanges(_other.Id));
    }

    [Fact]
    public void RebuildForgetsTheAccountsTasksAndSyncStateButKeepsItsLists()
    {
        _store.RebuildAccount(_account.Id);

        Assert.Empty(_store.GetTasks(_list.Id));
        Assert.Empty(_store.GetOutbox());
        StoredCalendar list = _store.GetCollection(_account.Id, "/cal/tasks/")!;
        Assert.Null(list.SyncToken);
        Assert.Null(list.CTag);
        Assert.Empty(_store.SearchTasks("water")); // the full-text index forgot them too

        Assert.Single(_store.GetTasks(_otherList.Id)); // other accounts are untouched
        Assert.Equal("t9", _store.GetCollection(_other.Id, "/cal/mine/")!.SyncToken);
    }

    [Fact]
    public void DeletingAnAccountRemovesEverythingOfIts()
    {
        _store.SetCredentialReference(_account.Id, "Norn CalDAV https://cloud.example.com/");

        string? reference = _store.DeleteAccount(_account.Id);

        Assert.Equal("Norn CalDAV https://cloud.example.com/", reference);
        Assert.DoesNotContain(_store.GetAccounts(), a => a.Id == _account.Id);
        Assert.Null(_store.GetCollection(_account.Id, "/cal/tasks/"));
        Assert.Empty(_store.SearchTasks("water"));
        Assert.Single(_store.GetTasks(_otherList.Id));
    }

    [Fact]
    public void TheSyncHistoryIsNewestFirst()
    {
        _store.LogSync(_list.Id, DateTimeOffset.UtcNow, "ok", "first");
        _store.LogSync(_list.Id, DateTimeOffset.UtcNow, "error", "second");

        IReadOnlyList<SyncLogEntry> log = _store.GetSyncLog();

        Assert.Equal(["second", "first"], log.Take(2).Select(e => e.Detail));
        Assert.Equal("Tasks", log[0].ListName);
    }
}

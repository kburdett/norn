using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Rebuilding an account from the server, removing one, and the sync history.</summary>
public sealed class PimStoreAccountsTests : PimStoreTestBase
{
    private readonly StoredAccount _other;
    private readonly StoredCalendar _otherList;

    public PimStoreAccountsTests()
    {
        _other = Store.UpsertAccount(new Uri("https://other.example.com/"), "norn", null, null);
        _otherList = AddList("Mine", _other);
        Store.ApplyPull(List.Id, [Item("/cal/tasks/", "a", "Pay water bill"), Item("/cal/tasks/", "b", "B")], [], new CollectionSyncState("t1", "c1"));
        Store.ApplyPull(_otherList.Id, [Item("/cal/mine/", "c", "C")], [], new CollectionSyncState("t9", null));
        Store.RecordLocalEdit(Store.FindItemsByUid("b").Single().Id, TestIcs.Todo("b", "B edited"));
    }

    private static ItemFromServer Item(string list, string uid, string summary) => new($"{list}{uid}.ics", "\"1\"", TestIcs.Todo(uid, summary));

    [Fact]
    public void AnAccountCanBeRenamedAndSignInWithAnotherUserName()
    {
        Store.UpdateAccount(Account.Id, " Home ", "norn@example.com");

        StoredAccount updated = Store.GetAccounts().Single(a => a.Id == Account.Id);
        Assert.Equal("Home", updated.DisplayName);
        Assert.Equal("norn@example.com", updated.UserName);
        Assert.Single(Store.GetTasks(List.Id), t => t.Uid == "a"); // its tasks stay

        // Rediscovery finds the same row by server and the new user name, and keeps the chosen name.
        StoredAccount again = Store.UpsertAccount(
            new Uri("https://cloud.example.com/"), "norn@example.com", new Uri("https://cloud.example.com/p/norn/"), null);
        Assert.Equal(Account.Id, again.Id);
        Assert.Equal("Home", again.DisplayName);
        Assert.Equal(new Uri("https://cloud.example.com/p/norn/"), Store.GetPrincipalUrl(Account.Id));
    }

    [Fact]
    public void AUserNameAnotherAccountUsesOnTheSameServerIsRefused()
    {
        StoredAccount second = Store.UpsertAccount(new Uri("https://cloud.example.com/"), "other", null, null);
        InvalidOperationException ex = Assert.Throws<StoreRefusalException>(() => Store.UpdateAccount(second.Id, "Other", "norn"));
        Assert.Contains("already signs in", ex.Message, StringComparison.Ordinal);
        Assert.Equal("other", Store.GetAccounts().Single(a => a.Id == second.Id).UserName);
    }

    [Fact]
    public void CountsAnAccountsPendingChanges()
    {
        Assert.Equal(1, Store.CountPendingChanges(Account.Id));
        Assert.Equal(0, Store.CountPendingChanges(_other.Id));
    }

    [Fact]
    public void RebuildForgetsTheAccountsTasksAndSyncStateButKeepsItsLists()
    {
        Store.RebuildAccount(Account.Id);

        Assert.Empty(Store.GetTasks(List.Id));
        Assert.Empty(Store.GetOutbox());
        StoredCalendar list = Store.GetCollection(Account.Id, "/cal/tasks/")!;
        Assert.Null(list.SyncToken);
        Assert.Null(list.CTag);
        Assert.Empty(Store.SearchTasks("water")); // the full-text index forgot them too

        Assert.Single(Store.GetTasks(_otherList.Id)); // other accounts are untouched
        Assert.Equal("t9", Store.GetCollection(_other.Id, "/cal/mine/")!.SyncToken);
    }

    [Fact]
    public void DeletingAnAccountRemovesEverythingOfIts()
    {
        Store.SetCredentialReference(Account.Id, "Norn CalDAV https://cloud.example.com/");

        string? reference = Store.DeleteAccount(Account.Id);

        Assert.Equal("Norn CalDAV https://cloud.example.com/", reference);
        Assert.DoesNotContain(Store.GetAccounts(), a => a.Id == Account.Id);
        Assert.Null(Store.GetCollection(Account.Id, "/cal/tasks/"));
        Assert.Empty(Store.SearchTasks("water"));
        Assert.Single(Store.GetTasks(_otherList.Id));
    }

    [Fact]
    public void TheSyncHistoryKeepsOnlyTheNewest()
    {
        for (int i = 1; i <= PimStore.SyncLogKept + 3; i++) Store.LogSync(List.Id, Clock.GetUtcNow(), "ok", $"sync {i}");

        IReadOnlyList<SyncLogEntry> log = Store.GetSyncLog(limit: int.MaxValue);

        Assert.Equal(PimStore.SyncLogKept, log.Count);
        Assert.Equal(($"sync {PimStore.SyncLogKept + 3}", "sync 4"), (log[0].Detail, log[^1].Detail));
    }

    [Fact]
    public void UpgradingClearsSyncsThatChangedNothing()
    {
        const string Old = "Incremental: listed 0, downloaded 0, added 0, updated {0}, deleted 0, kept local changes 0, parse errors 0";
        string[] kept = ["1 sent (Incremental)", Old.Replace("{0}", "10", StringComparison.Ordinal)];
        foreach (string detail in (string[])["No changes (TokenUnchanged)", Old.Replace("{0}", "0", StringComparison.Ordinal), .. kept])
            Store.LogSync(List.Id, Clock.GetUtcNow(), "ok", detail);
        Store.LogSync(List.Id, Clock.GetUtcNow(), "error", "No changes (made up)");

        Reopen("PRAGMA user_version = 10;");

        Assert.Equal(["No changes (made up)", .. kept.Reverse()], Store.GetSyncLog().Select(e => e.Detail));
    }

    [Fact]
    public void TheSyncHistoryIsNewestFirst()
    {
        Store.LogSync(List.Id, Clock.GetUtcNow(), "ok", "first");
        Store.LogSync(List.Id, Clock.GetUtcNow(), "error", "second");

        IReadOnlyList<SyncLogEntry> log = Store.GetSyncLog();

        Assert.Equal(["second", "first"], log.Take(2).Select(e => e.Detail));
        Assert.Equal("Tasks", log[0].ListName);
    }
}

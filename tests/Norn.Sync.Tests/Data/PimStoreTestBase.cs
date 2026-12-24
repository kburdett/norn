using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>A store in a temporary database, on a fake clock, with one account and one task list, "Tasks".</summary>
public abstract class PimStoreTestBase : IDisposable
{
    private readonly TempDatabase _db = new();

    protected PimStoreTestBase()
    {
        Store = PimStore.Open(_db.Path, Clock);
        Account = Store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        List = AddList("Tasks");
    }

    /// <summary>The store's clock, in UTC unless a test sets a time zone.</summary>
    protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    protected PimStore Store { get; private set; }

    protected StoredAccount Account { get; }

    protected StoredCalendar List { get; }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;
        Store.Dispose();
        _db.Dispose();
    }

    /// <summary>Adds a task list at "/cal/{name}/" (lowercase).</summary>
    protected StoredCalendar AddList(string name, StoredAccount? account = null, bool isReadOnly = false) =>
        Store.UpsertCollection((account ?? Account).Id, $"/cal/{name.ToLowerInvariant()}/", name, null, true, false, isReadOnly);

    /// <summary>A task for "Tasks", as the server has it, titled with its UID.</summary>
    protected static ItemFromServer Item(string uid, params string[] extra) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, uid, extra));

    /// <summary>Pulls items into "Tasks".</summary>
    protected void Pull(params ItemFromServer[] items) => Store.ApplyPull(List.Id, items, [], new CollectionSyncState("t1", null));

    protected StoredItem Get(string uid) => Store.FindItemsByUid(uid).Single();

    /// <summary>Puts a task of "Tasks" in a state directly, without the change that leads to it.</summary>
    protected void SetLocalState(string uid, string state)
    {
        Execute($"UPDATE items SET local_state = '{state}' WHERE collection_id = {List.Id} AND uid = '{uid}'");
        Assert.Equal(state, Store.GetItemStates(List.Id)[$"/cal/tasks/{uid}.ics"].LocalState);
    }

    /// <summary>Runs SQL on the database behind the store's back.</summary>
    protected void Execute(string sql)
    {
        using SqliteConnection connection = new($"Data Source={_db.Path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Closes the store and opens it again, after running this SQL (to make the database an older Norn's, say).</summary>
    protected void Reopen(string? sql = null)
    {
        Store.Dispose();
        if (sql is not null) Execute(sql);
        Store = PimStore.Open(_db.Path, Clock);
    }
}

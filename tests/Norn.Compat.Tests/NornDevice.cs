using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Compat.Tests;

/// <summary>One installation of Norn, signed in to a server: its own database, and the sync the app runs.</summary>
internal sealed class NornDevice : IAsyncDisposable
{
    private readonly TempDatabase _db;
    private readonly StoreWriter _writer;
    private readonly CalDavClient _client;
    private readonly StoredAccount _account;

    private NornDevice(TempDatabase db, PimStore store, StoreWriter writer, CalDavClient client, StoredAccount account)
    {
        (_db, Store, _writer, _client, _account) = (db, store, writer, client, account);
        _client.Log = line =>
        {
            if (!line.StartsWith(' ')) Requests.Add(line);
        };
    }

    public PimStore Store { get; }

    /// <summary>The requests made since this was last cleared, redirects included.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Adds the account the way the app does: from the address and sign-in alone.</summary>
    public static async Task<NornDevice> AddAccountAsync(CompatServer server, string password = CompatServer.Password)
    {
        TempDatabase db = new();
        PimStore store = PimStore.Open(db.Path);
        StoreWriter writer = new(store);
        try
        {
            Credentials credentials = new();
            StoredAccount account = await CalDavAccounts.AddAsync(writer, credentials, server.Url, server.UserName, password, cancellationToken: Token);
            return new NornDevice(db, store, writer, CalDavAccounts.Connect(account, credentials), account);
        }
        catch
        {
            await writer.DisposeAsync();
            db.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _writer.DisposeAsync(); // and the store
        _db.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Syncs like the app does on its interval. Returns the reports of the lists that changed, or were asked to.</summary>
    public async Task<AccountSyncReport> SyncAsync(SyncOptions? options = null, bool allowErrors = false)
    {
        Requests.Clear();
        AccountSyncReport report = await CalDavAccounts.SyncAsync(_client, _writer, _account, options ?? new SyncOptions(), cancellationToken: Token);
        if (!allowErrors) Assert.All(report.Lists, l => Assert.Null(l.Error));
        return report;
    }

    /// <summary>Syncs, and expects everything to have been accepted without a conflict.</summary>
    public async Task<AccountSyncReport> SyncCleanlyAsync(SyncOptions? options = null)
    {
        AccountSyncReport report = await SyncAsync(options);
        Assert.Equal([], Store.GetOutbox().Select(o => o.LastError)); // first: it says why
        Assert.Equal((0, 0), (report.Failures, report.Conflicts));
        return report;
    }

    public StoredCalendar List(string path) =>
        Store.GetCalendars(_account.Id).Single(
            c => c.Href.EndsWith("/" + path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..] + "/", StringComparison.Ordinal));

    /// <returns>Its path.</returns>
    public async Task<string> CreateListAsync(string name, string color)
    {
        long? id = await CalDavLists.CreateAsync(_client, _writer, _account, name, color, Token);
        return Store.GetCalendars(_account.Id).Single(c => c.Id == id).Href;
    }

    public Task UpdateListAsync(string path, string name, string color) =>
        CalDavLists.UpdateAsync(_client, _writer, List(path), name, color, Token);

    public Task DeleteListAsync(string path, int knownTasks) =>
        CalDavLists.DeleteAsync(_client, _writer, _account, List(path).Id, knownTasks, cancellationToken: Token);

    public IReadOnlyList<StoredTask> Tasks(string listPath) => Store.GetTasks(List(listPath).Id);

    public IEnumerable<string?> Titles(string listPath) => Tasks(listPath).Select(t => t.Summary).Order(StringComparer.Ordinal);

    public StoredItem Item(string uid) => Assert.Single(Store.FindItemsByUid(uid));

    public string? TitleOf(string uid) => Assert.Single(Store.GetTasks(), t => t.ItemId == Item(uid).Id).Summary;

    public void Add(string listPath, string uid, string title) =>
        Store.RecordLocalCreate(List(listPath).Id, uid, TaskEdits.NewTask(uid, title, DateTimeOffset.UtcNow));

    public void Edit(string uid, Func<string, DateTimeOffset, string> edit)
    {
        StoredItem item = Item(uid);
        Store.RecordLocalEdit(item.Id, edit(item.RawIcs, DateTimeOffset.UtcNow));
    }

    public void Rename(string uid, string title) => Edit(uid, (ics, now) => TaskEdits.Rename(ics, title, now));

    private sealed class Credentials : ICredentialStore
    {
        private string? _password;

        public void Save(string reference, string userName, string password) => _password = password;

        public string? GetPassword(string reference, string userName) => _password;

        public void Delete(string reference, string userName) => _password = null;
    }
}

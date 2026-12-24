using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

public sealed class CalDavAccountsTests : IDisposable
{
    private const string Server = "https://cloud.example.com";
    private const string Password = "a-very-secret-app-password";

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly InMemoryCredentialStore _credentials = new();

    public CalDavAccountsTests() => _store = PimStore.Open(_db.Path);

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class InMemoryCredentialStore : ICredentialStore
    {
        public Dictionary<(string Reference, string User), string> Saved { get; } = [];

        public void Save(string reference, string userName, string password) => Saved[(reference, userName)] = password;

        public string? GetPassword(string reference, string userName) => Saved.GetValueOrDefault((reference, userName));

        public void Delete(string reference, string userName) => Saved.Remove((reference, userName));
    }

    private static FakeDavServer Nextcloud() => new FakeDavServer()
        .Redirect("PROPFIND", $"{Server}/.well-known/caldav", "/remote.php/dav/")
        .MultiStatus($"{Server}/remote.php/dav/", """
            <d:multistatus xmlns:d="DAV:"><d:response><d:href>/remote.php/dav/</d:href><d:propstat>
            <d:prop><d:current-user-principal><d:href>/remote.php/dav/principals/users/norn/</d:href></d:current-user-principal></d:prop>
            <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
            """)
        .MultiStatus($"{Server}/remote.php/dav/principals/users/norn/", """
            <d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav"><d:response><d:href>/remote.php/dav/principals/users/norn/</d:href>
            <d:propstat><d:prop><cal:calendar-home-set><d:href>/remote.php/dav/calendars/norn/</d:href></cal:calendar-home-set></d:prop>
            <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
            """)
        .MultiStatus($"{Server}/remote.php/dav/calendars/norn/", """
            <d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
             <d:response><d:href>/remote.php/dav/calendars/norn/tasks/</d:href><d:propstat><d:prop>
              <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype><d:displayname>Tasks</d:displayname>
              <cal:supported-calendar-component-set><cal:comp name="VTODO"/></cal:supported-calendar-component-set>
             </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
             <d:response><d:href>/remote.php/dav/calendars/norn/personal/</d:href><d:propstat><d:prop>
              <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype><d:displayname>Personal</d:displayname>
              <cal:supported-calendar-component-set><cal:comp name="VEVENT"/></cal:supported-calendar-component-set>
             </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
            </d:multistatus>
            """);

    [Fact]
    public async Task AddingAnAccountStoresItsListsAndKeepsThePasswordOutOfTheDatabase()
    {
        StoredAccount account = await CalDavAccounts.AddAsync(new StoreWriter(_store), _credentials, new Uri(Server), "norn", Password, Nextcloud(), Token);

        Assert.Equal("norn@cloud.example.com", account.DisplayName);
        Assert.Equal(["Personal", "Tasks"], _store.GetCalendars(account.Id).Select(c => c.DisplayName).Order());
        Assert.Equal(Password, _credentials.GetPassword(account.CredentialReference!, "norn"));
        Assert.Equal(account.CredentialReference, Assert.Single(_store.GetAccounts()).CredentialReference);

        // The password must not be anywhere in the SQLite files: the database and its WAL, read
        // while still open (shared the way SQLite shares them).
        string[] files = Directory.GetFiles(Path.GetDirectoryName(_db.Path)!, Path.GetFileName(_db.Path) + "*");
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            await using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream, Encoding.UTF8);
            Assert.DoesNotContain(Password, await reader.ReadToEndAsync(Token), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AFailedLoginLeavesNothingBehind()
    {
        FakeDavServer server = new FakeDavServer().Status("PROPFIND", $"{Server}/.well-known/caldav", HttpStatusCode.Unauthorized);

        await Assert.ThrowsAsync<CalDavException>(() =>
            CalDavAccounts.AddAsync(new StoreWriter(_store), _credentials, new Uri(Server), "norn", "wrong", server, Token));

        Assert.Empty(_store.GetAccounts());
        Assert.Empty(_credentials.Saved);
    }

    [Fact]
    public async Task TestingAConnectionFindsTheListsAndStoresNothing()
    {
        CalDavDiscoveryResult found = await CalDavAccounts.TestAsync(new Uri(Server), "norn", Password, Nextcloud(), Token);

        Assert.Equal(["Personal", "Tasks"], found.Calendars.Select(c => c.DisplayName).Order());
        Assert.Empty(_store.GetAccounts());
        Assert.Empty(_credentials.Saved);
    }

    [Fact]
    public async Task TestingWithAWrongPasswordFails()
    {
        FakeDavServer server = new FakeDavServer().Status("PROPFIND", $"{Server}/.well-known/caldav", HttpStatusCode.Unauthorized);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => CalDavAccounts.TestAsync(new Uri(Server), "norn", Password, server, Token));

        Assert.DoesNotContain(Password, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectingUsesTheSavedPassword()
    {
        StoredAccount account = await CalDavAccounts.AddAsync(new StoreWriter(_store), _credentials, new Uri(Server), "norn", Password, Nextcloud(), Token);

        string? sent = null;
        FakeDavServer server = new FakeDavServer().On("PROPFIND", Server + "/", request =>
        {
            sent = request.Headers.Authorization?.Parameter;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using CalDavClient client = CalDavAccounts.Connect(account, _credentials, server);
        await Assert.ThrowsAsync<CalDavException>(() => CalDavCalendarSync.GetStateAsync(client, new Uri(Server), Token)); // the 404

        Assert.Equal($"norn:{Password}", Encoding.UTF8.GetString(Convert.FromBase64String(sent!)));
    }

    [Fact]
    public async Task RediscoveringPicksUpNewListsAndNewNames()
    {
        StoredAccount account = _store.UpsertAccount(new Uri(Server), "norn", null, null);
        _store.UpsertCollection(account.Id, "/remote.php/dav/calendars/norn/tasks/", "Old name", null, true, false, false);
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "pw"), Nextcloud());

        await CalDavAccounts.SyncAsync(client, new StoreWriter(_store), account,
            new SyncOptions(Push: false, Pull: false, Rediscover: true), cancellationToken: Token);

        Assert.Equal(["Personal", "Tasks"], _store.GetCalendars(account.Id).Select(c => c.DisplayName).Order());
    }

    [Theory]
    [InlineData("/remote.php/dav/calendars/norn/", 1)] // still there: no need to look the account up
    [InlineData("/old/calendars/norn/", 5)] // moved: the old address, then a full discovery (one redirect)
    public async Task RediscoveringLooksTheAccountUpAgainOnlyIfItsListsHaveMoved(string storedHome, int requests)
    {
        StoredAccount account = _store.UpsertAccount(new Uri(Server), "norn", null, new Uri(Server + storedHome));
        FakeDavServer server = Nextcloud();
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "pw"), server);

        await CalDavAccounts.SyncAsync(client, new StoreWriter(_store), account,
            new SyncOptions(Push: false, Pull: false, Rediscover: true), cancellationToken: Token);

        Assert.Equal(["Personal", "Tasks"], _store.GetCalendars(account.Id).Select(l => l.DisplayName).Order());
        Assert.Equal(new Uri($"{Server}/remote.php/dav/calendars/norn/"), _store.GetCalendarHomeUrl(account.Id));
        Assert.Equal(requests, server.Requests.Count);
    }

    [Fact]
    public async Task AFullSyncListsEverythingAgainAndRetriesWhatFailed()
    {
        FakeCalendar server = new();
        server.Put("a", "A");
        StoredAccount account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null);
        StoredCalendar tasks = _store.UpsertCollection(account.Id, FakeCalendar.Path, "Tasks", null, true, false, false);
        using CalDavClient client = new(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), server);
        StoreWriter writer = new(_store);
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        _store.RecordLocalCreate(tasks.Id, "new", TaskEdits.NewTask("new", "Pay water bill", clock.GetUtcNow()));
        server.FailNext("PUT", HttpStatusCode.ServiceUnavailable);
        AccountSyncReport first = await CalDavAccounts.SyncAsync(client, writer, account, new SyncOptions(), clock, Token);
        Assert.Equal(1, first.Lists.Single().Push!.Failed);

        // Moments later: an ordinary sync still waits, and only asks what changed.
        AccountSyncReport waiting = await CalDavAccounts.SyncAsync(client, writer, account, new SyncOptions(), clock, Token);
        Assert.Equal((0, 0), (waiting.Lists.Single().Push!.Pushed, waiting.Lists.Single().Pull!.Listed));

        AccountSyncReport full = await CalDavAccounts.SyncAsync(client, writer, account, new SyncOptions { Full = true, RetryFailedNow = true }, clock, Token);
        Assert.Equal((1, 2), (full.Lists.Single().Push!.Pushed, full.Lists.Single().Pull!.Listed));
        Assert.True(server.Has("new"));
        Assert.Equal(["A", "Pay water bill"], _store.GetTasks().Select(t => t.Summary).Order());
    }

    [Fact]
    public void ConnectingWithoutASavedPasswordSaysSo()
    {
        StoredAccount account = _store.UpsertAccount(new Uri(Server), "norn", null, null);

        CalDavException ex = Assert.Throws<CalDavException>(() => CalDavAccounts.Connect(account, _credentials));
        Assert.Contains("No password is saved", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("norn@", ex.Message, StringComparison.Ordinal); // the account's name holds the user's
        Assert.True(ex.MissingPassword);
        Assert.True(ex.NeedsSignIn);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)] // a password changed since: only the user can fix it
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task ARefusedSignInIsToldApartFromOtherFailures(HttpStatusCode status, bool needsSignIn)
    {
        FakeDavServer server = new FakeDavServer().Status("PROPFIND", $"{Server}/cal/tasks/", status);
        StoredAccount account = _store.UpsertAccount(new Uri(Server), "norn", null, null);
        _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "old"), server);

        AccountSyncReport report = await CalDavAccounts.SyncAsync(client, new StoreWriter(_store), account, new SyncOptions(), cancellationToken: Token);

        Assert.NotNull(Assert.Single(report.Lists).Error);
        Assert.Equal(needsSignIn, report.NeedsSignIn);
    }

    [Fact]
    public async Task SyncPushesThenPullsEveryTaskListAndReportsEachOne()
    {
        FakeCalendar server = new();
        server.Put("a", "From the server");
        StoredAccount account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null);
        StoredCalendar tasks = _store.UpsertCollection(account.Id, FakeCalendar.Path, "Tasks", null, true, false, false);
        _store.UpsertCollection(account.Id, FakeCalendar.OtherPath, "Other", null, true, false, false);
        _store.UpsertCollection(account.Id, "/remote.php/dav/calendars/norn/personal/", "Personal", null, false, true, false);
        _store.RecordLocalCreate(tasks.Id, "local", TaskEdits.NewTask("local", "Made in Norn", new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)));
        using CalDavClient client = new(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), server);

        AccountSyncReport report = await CalDavAccounts.SyncAsync(client, new StoreWriter(_store), account, new SyncOptions(), cancellationToken: Token);

        Assert.Equal(["Other", "Tasks"], report.Lists.Select(l => l.Name).Order()); // no event calendars
        Assert.Equal(1, report.Lists.Single(l => l.Name == "Tasks").Push!.Pushed);
        Assert.True(server.Has("local"));
        Assert.Contains(_store.GetTasks(), t => t.Summary == "From the server");
        Assert.Equal(0, report.Failures);
    }

    [Fact]
    public async Task OneFailingListDoesNotStopTheOthers()
    {
        FakeCalendar server = new();
        server.Put("a", "A");
        StoredAccount account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null);
        _store.UpsertCollection(account.Id, FakeCalendar.Path, "Tasks", null, true, false, false);
        _store.UpsertCollection(account.Id, "/remote.php/dav/calendars/norn/gone/", "Gone", null, true, false, false);
        using CalDavClient client = new(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), server);

        AccountSyncReport report = await CalDavAccounts.SyncAsync(client, new StoreWriter(_store), account, new SyncOptions(), cancellationToken: Token);

        Assert.NotNull(report.Lists.Single(l => l.Name == "Gone").Error);
        Assert.Null(report.Lists.Single(l => l.Name == "Tasks").Error);
        Assert.Contains(_store.GetTasks(), t => t.Summary == "A");
        Assert.Equal(1, report.Failures);
    }

    [Fact]
    public async Task AnUnreadableResponseFailsOnlyThatList()
    {
        FakeCalendar server = new();
        server.Put("a", "A");
        server.Garbled.Add(FakeCalendar.OtherPath);
        StoredAccount account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, null);
        _store.UpsertCollection(account.Id, FakeCalendar.OtherPath, "Other", null, true, false, false);
        _store.UpsertCollection(account.Id, FakeCalendar.Path, "Tasks", null, true, false, false);
        using CalDavClient client = new(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), server);

        AccountSyncReport report = await CalDavAccounts.SyncAsync(client, new StoreWriter(_store), account, new SyncOptions(), cancellationToken: Token);

        Assert.Contains("couldn't read", report.Lists.Single(l => l.Name == "Other").Error, StringComparison.Ordinal);
        Assert.Null(report.Lists.Single(l => l.Name == "Tasks").Error);
        Assert.Contains(_store.GetTasks(), t => t.Summary == "A");
        Assert.Equal(1, report.Failures);
    }

    [Theory]
    [InlineData("cloud.example.com", "https://cloud.example.com/")]
    [InlineData("  https://cloud.example.com/nextcloud  ", "https://cloud.example.com/nextcloud")]
    [InlineData("http://localhost:8089", "http://localhost:8089/")]
    public void ParsesServerAddressesAsTyped(string input, string expected)
    {
        Assert.Equal(new Uri(expected), CalDavAccounts.ParseServerUrl(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://cloud.example.com")]
    [InlineData("https://")]
    public void RejectsWhatIsNotAServerAddress(string input)
    {
        Assert.Throws<ArgumentException>(() => CalDavAccounts.ParseServerUrl(input));
    }
}

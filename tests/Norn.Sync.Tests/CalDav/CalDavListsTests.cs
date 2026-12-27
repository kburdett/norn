using System.Net;
using Microsoft.Extensions.Time.Testing;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>Lists made, changed and deleted in Norn: on the server first, or not at all.</summary>
public sealed class CalDavListsTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly PimStore _store;
    private readonly StoreWriter _writer;
    private readonly FakeCalendar _server = new();
    private readonly CalDavClient _client;
    private readonly StoredAccount _account;

    public CalDavListsTests()
    {
        _store = PimStore.Open(_db.Path, _clock);
        _writer = new StoreWriter(_store);
        _account = _store.UpsertAccount(new Uri(FakeCalendar.Origin), "norn", null, FakeCalendar.HomeUrl);
        _client = new CalDavClient(new Uri(FakeCalendar.Origin), new CalDavCredentials("norn", "pw"), _server);
        _server.Put("stays", "Stays");
        _server.Put("goes", "Goes", FakeCalendar.OtherPath);
    }

    public void Dispose()
    {
        _client.Dispose();
        _store.Dispose();
        _db.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<AccountSyncReport> SyncAsync() => CalDavAccounts.SyncAsync(_client, _writer, _account, new SyncOptions(), _clock, Token);

    private IEnumerable<string?> ListNames => _store.GetCalendars(_account.Id).Select(l => l.DisplayName).Order();

    private StoredCalendar List(string name) => _store.GetCalendars(_account.Id).Single(l => l.DisplayName == name);

    private long ItemId(string uid) => _store.FindItemsByUid(uid).Single().Id;

    private Task DeleteAsync(string name, int knownTasks) =>
        CalDavLists.DeleteAsync(_client, _writer, _account, List(name).Id, knownTasks, _clock, Token);

    private async Task<string> DeleteErrorAsync(int knownTasks = 1) =>
        (await Assert.ThrowsAsync<CalDavException>(() => DeleteAsync("Other", knownTasks))).Message;

    private void AssertStillThere()
    {
        Assert.DoesNotContain("DELETE", _server.Requests);
        Assert.Contains("Other", ListNames);
        Assert.True(_server.Has("goes", FakeCalendar.OtherPath));
    }

    [Fact]
    public async Task ANewListIsMadeOnTheServerForTasks()
    {
        await SyncAsync();
        long? id = await CalDavLists.CreateAsync(_client, _writer, _account, " Garden & home ", "#43A047", Token);

        StoredCalendar list = List("Garden & home");
        Assert.Equal(id, list.Id);
        Assert.Equal(("#43A047", true, false), (list.Color, list.SupportsTasks, list.SupportsEvents));
        Assert.Equal("Garden & home", _server.Lists[list.Href]);

        _store.RecordLocalCreate(list.Id, "new", TaskEdits.NewTask("new", "Rake", _clock.GetUtcNow()));
        Assert.Equal(0, (await SyncAsync()).Failures);
        Assert.True(_server.Has("new", list.Href));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    [InlineData(HttpStatusCode.Unauthorized, "Login failed")]
    public async Task AListTheServerWontMakeIsNotInNornEither(HttpStatusCode status, string expected)
    {
        await SyncAsync();
        _server.FailNext("MKCALENDAR", status);
        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavLists.CreateAsync(_client, _writer, _account, "Garden", "#43A047", Token));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Equal(["Other", "Tasks"], ListNames);
    }

    [Fact]
    public async Task ANewListWhosePropertiesAreRefusedIsAnError()
    {
        _server.Protected = "calendar-color"; // answered with a 207, which isn't a success here
        await Assert.ThrowsAsync<CalDavException>(() => CalDavLists.CreateAsync(_client, _writer, _account, "Garden", "#43A047", Token));
    }

    [Fact]
    public async Task ANewListThatCantBeReadBackArrivesWithTheNextSync()
    {
        await SyncAsync();
        _server.HomeFailure = HttpStatusCode.ServiceUnavailable;
        Assert.Null(await CalDavLists.CreateAsync(_client, _writer, _account, "Garden", "#43A047", Token));
        _server.HomeFailure = null;
        await SyncAsync();
        Assert.Equal(["Garden", "Other", "Tasks"], ListNames);
    }

    [Fact]
    public async Task ARenameAndAColorGoToTheServerThenHere()
    {
        await SyncAsync();
        await CalDavLists.UpdateAsync(_client, _writer, List("Other"), "Errands", "#1E88E5", Token);

        Assert.Equal(("Errands", "#1E88E5"), (_server.Lists[FakeCalendar.OtherPath], _server.Colors[FakeCalendar.OtherPath]));
        Assert.Equal("#1E88E5", List("Errands").Color);
        Assert.Equal(["Goes"], _store.GetTasks(List("Errands").Id).Select(t => t.Summary));

        _server.Requests.Clear();
        await CalDavLists.UpdateAsync(_client, _writer, List("Errands"), "Errands", "#1E88E5", Token);
        Assert.Empty(_server.Requests); // nothing to change
    }

    [Theory]
    [InlineData("calendar-color", "didn't take the new")]
    [InlineData("displayname", "didn't take the new name")]
    public async Task AChangeTheServerRefusesIsntMadeHere(string property, string expected)
    {
        await SyncAsync();
        _server.Protected = property;
        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavLists.UpdateAsync(_client, _writer, List("Other"), "Errands", "#1E88E5", Token));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Null(List("Other").Color);
    }

    [Fact]
    public async Task ADeletedListGoesWithItsTasks()
    {
        await SyncAsync();
        await DeleteAsync("Other", knownTasks: 1);

        Assert.DoesNotContain(FakeCalendar.OtherPath, _server.Lists.Keys);
        Assert.Equal(["Tasks"], ListNames);
        Assert.Equal(["Stays"], _store.GetTasks().Select(t => t.Summary));
        Assert.Equal(0, (await SyncAsync()).Failures);
    }

    [Fact]
    public async Task ChangesAreSentBeforeItGoes()
    {
        await SyncAsync();
        _store.MoveTask(ItemId("goes"), List("Tasks").Id); // saved from it, but the server doesn't know yet
        await DeleteAsync("Other", knownTasks: 0);
        Assert.True(_server.Has("goes"));
        Assert.Equal(["Goes", "Stays"], _store.GetTasks().Select(t => t.Summary).Order());
    }

    [Fact]
    public async Task ItStaysIfItHasMoreTasksThanTheUserWasTold()
    {
        await SyncAsync();
        _server.Put("extra", "Added on the phone", FakeCalendar.OtherPath);
        Assert.Contains("new tasks", await DeleteErrorAsync(), StringComparison.Ordinal);
        AssertStillThere();
        Assert.Equal(2, _store.GetTasks(List("Other").Id).Count); // to look at
    }

    [Fact]
    public async Task ItStaysIfItHasEvents()
    {
        await SyncAsync();
        _server.Put("event", "Lunch", FakeCalendar.OtherPath);
        _server.MakeEvent("event", FakeCalendar.OtherPath);
        Assert.Contains("also a calendar", await DeleteErrorAsync(knownTasks: 5), StringComparison.Ordinal);
        AssertStillThere();
    }

    [Fact]
    public async Task ItStaysIfAChangeInItCantBeSent()
    {
        await SyncAsync();
        _store.EditTask(ItemId("goes"), raw => TaskEdits.Rename(raw, "Goes, edited", _clock.GetUtcNow()));
        _server.FailNext("PUT", HttpStatusCode.InternalServerError);
        Assert.Contains("aren't on the server", await DeleteErrorAsync(), StringComparison.Ordinal);
        AssertStillThere();
    }

    [Fact]
    public async Task ItStaysIfTheServerWontDeleteIt()
    {
        await SyncAsync();
        _server.FailNext("DELETE", HttpStatusCode.Forbidden);
        Assert.Contains("403", await DeleteErrorAsync(), StringComparison.Ordinal);
        Assert.Contains("Other", ListNames);
        Assert.Equal(["Goes"], _store.GetTasks(List("Other").Id).Select(t => t.Summary));
    }

    [Fact]
    public async Task ANewListNeverGetsADeletedOnesId()
    {
        await SyncAsync();
        long last = _store.GetCalendars(_account.Id).Max(l => l.Id);
        IReadOnlyList<ItemSnapshot> old = _store.Snapshot(ItemId("goes"), withSubtasks: false);
        await DeleteAsync("Other", knownTasks: 1);
        await DeleteAsync("Tasks", knownTasks: 1);

        long? id = await CalDavLists.CreateAsync(_client, _writer, _account, "Garden", "#43A047", Token);

        Assert.True(id > last);
        Assert.Throws<StoreRefusalException>(() => _store.RestoreDeleted(old, _clock.GetUtcNow())); // not into the new one
    }
}

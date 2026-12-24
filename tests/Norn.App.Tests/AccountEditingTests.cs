using System.Net;
using System.Text;
using Norn.App.Services;
using Norn.App.ViewModels;
using Norn.Data;
using Norn.Sync.CalDav;
using Norn.Sync.Tests.CalDav;

namespace Norn.App.Tests;

/// <summary>
/// Adding, testing and editing an account, with a server that knows "norn" (also by an email
/// address) and "alex".
/// </summary>
public sealed class AccountEditingTests : AppTestBase
{
    private const string Origin = "https://cloud.example.com";
    private const string Password = "a-secret";
    private const string Reference = "kept-here";

    private readonly FakeDavServer _server = new();
    private readonly AccountsService _accounts;

    public AccountEditingTests()
    {
        _server
            .Redirect("PROPFIND", $"{Origin}/.well-known/caldav", "/dav/")
            .On("PROPFIND", $"{Origin}/dav/", request => SignedInAs(request) is { } user
                ? Answer("/dav/", $"<d:current-user-principal><d:href>/dav/principals/{user}/</d:href></d:current-user-principal>")
                : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        foreach (string user in new[] { "norn", "alex" })
        {
            _server
                .MultiStatus($"{Origin}/dav/principals/{user}/",
                    Body(Response($"/dav/principals/{user}/", $"<c:calendar-home-set><d:href>/dav/calendars/{user}/</d:href></c:calendar-home-set>")))
                .MultiStatus($"{Origin}/dav/calendars/{user}/", Body(
                    List($"/dav/calendars/{user}/home/", "Home", "VTODO"),
                    List($"/dav/calendars/{user}/errands/", "Errands", "VTODO"),
                    List($"/dav/calendars/{user}/birthdays/", "Birthdays", "VEVENT")));
            foreach (string list in new[] { $"/dav/calendars/{user}/home/", $"/dav/calendars/{user}/errands/" })
            {
                // Without tasks, or a way to ask what changed.
                _server.MultiStatus(Origin + list, Body(Response(list, "<d:resourcetype><d:collection/><c:calendar/></d:resourcetype>")))
                    .On("REPORT", Origin + list, _ => MultiStatus(Body()));
            }
        }

        Store.UpsertAccount(new Uri($"{Origin}/"), "norn", new Uri($"{Origin}/dav/principals/norn/"), new Uri($"{Origin}/dav/calendars/norn/"));
        Store.SetCredentialReference(AccountId, Reference);
        Credentials.Save(Reference, "norn", Password);
        _accounts = new AccountsService(Database, Credentials, Clock, () => _server);
    }

    protected override async ValueTask DisposeCoreAsync()
    {
        await _accounts.DisposeAsync();
        _server.Dispose();
        await base.DisposeCoreAsync();
    }

    /// <summary>Whose account the request's user name and password open, if anyone's.</summary>
    private static string? SignedInAs(HttpRequestMessage request) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)) switch
        {
            $"norn:{Password}" or $"norn@example.com:{Password}" or "norn:a-new-secret" => "norn",
            $"alex:{Password}" => "alex",
            _ => null,
        };

    private static string List(string href, string name, string component) => Response(href,
        $"<d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>{name}</d:displayname>"
        + $"""<c:supported-calendar-component-set><c:comp name="{component}"/></c:supported-calendar-component-set>""");

    private static string Response(string href, string prop) =>
        $"<d:response><d:href>{href}</d:href><d:propstat><d:prop>{prop}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>";

    private static string Body(params string[] responses) =>
        $"""<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">{string.Concat(responses)}</d:multistatus>""";

    private static HttpResponseMessage MultiStatus(string body) =>
        new(HttpStatusCode.MultiStatus) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };

    private static HttpResponseMessage Answer(string href, string prop) => MultiStatus(Body(Response(href, prop)));

    private StoredAccount Account => Store.GetAccounts().Single(a => a.Id == AccountId);

    /// <summary>The account and its password are as they were.</summary>
    private void AssertUnchanged()
    {
        Assert.Equal(("norn", "norn@cloud.example.com"), (Account.UserName, Account.DisplayName));
        Assert.Equal([KeyValuePair.Create((Reference, "norn"), Password)], Credentials.Saved);
    }

    // ---- Test connection ----

    [Theory]
    [InlineData("norn", "", true)] // blank: the saved password
    [InlineData(" norn ", Password, true)]
    [InlineData("norn@example.com", null, true)] // another name for the same account
    [InlineData("alex", Password, false)]
    public async Task TestingSaysWhatItFoundAndSavesNothing(string userName, string? password, bool sameAccount)
    {
        ConnectionCheck check = await _accounts.TestConnectionAsync(AccountId, userName, password);
        Assert.Equal(new ConnectionCheck(TaskLists: 2, sameAccount), check);
        AssertUnchanged();
        Assert.Equal(["Inbox", "Work"], Store.GetTaskLists().Select(l => l.Name).Order());
    }

    [Fact]
    public async Task TestingSaysWhyItFailed()
    {
        CalDavException refused = await Assert.ThrowsAsync<CalDavException>(() => _accounts.TestConnectionAsync(AccountId, "norn", "wrong"));
        Assert.True(refused.NeedsSignIn);

        Credentials.Saved.Clear();
        CalDavException missing = await Assert.ThrowsAsync<CalDavException>(() => _accounts.TestConnectionAsync(AccountId, "norn", ""));
        Assert.StartsWith("No password is saved", missing.Message, StringComparison.Ordinal);

        Store.DeleteAccount(AccountId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _accounts.TestConnectionAsync(AccountId, "norn", Password));
    }

    // ---- Editing ----

    [Fact]
    public async Task ANewNameNeedsNoServer()
    {
        await _accounts.UpdateAccountAsync(AccountId, "Home", "norn", "");
        Assert.Equal(("Home", "norn"), (Account.DisplayName, Account.UserName));
        Assert.Empty(_server.Requests);
        Assert.Equal(Password, Credentials.GetPassword(Reference, "norn"));
    }

    [Fact]
    public async Task ANewPasswordIsSavedOnceTheServerTakesIt()
    {
        CalDavException refused = await Assert.ThrowsAsync<CalDavException>(() => _accounts.UpdateAccountAsync(AccountId, "Home", "norn", "wrong"));
        Assert.True(refused.NeedsSignIn);
        AssertUnchanged();

        await _accounts.UpdateAccountAsync(AccountId, "Home", "norn", "a-new-secret");
        Assert.Equal([KeyValuePair.Create((Reference, "norn"), "a-new-secret")], Credentials.Saved);
        Assert.Equal("Home", Account.DisplayName);
    }

    [Fact]
    public async Task ANewUserNameTakesThePasswordAlong()
    {
        await _accounts.UpdateAccountAsync(AccountId, "Home", " norn@example.com ", null);
        Assert.Equal("norn@example.com", Account.UserName);
        Assert.Equal([KeyValuePair.Create((Reference, "norn@example.com"), Password)], Credentials.Saved);
    }

    [Fact]
    public async Task ADifferentAccountsUserNameIsRefused()
    {
        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _accounts.UpdateAccountAsync(AccountId, "Home", "alex", Password));
        Assert.StartsWith("alex is a different account on this server.", refused.Message, StringComparison.Ordinal);
        AssertUnchanged();
    }

    [Fact]
    public async Task IfThePasswordCantBeSavedTheAccountStaysAsItWas()
    {
        Credentials.Fails = true;
        await Assert.ThrowsAsync<CredentialStoreException>(() => _accounts.UpdateAccountAsync(AccountId, "Home", "norn@example.com", null));
        AssertUnchanged();
    }

    // ---- Adding and rebuilding ----

    [Fact]
    public async Task AnAddedAccountIsSyncedAndItsPasswordSaved()
    {
        Uri server = new($"{Origin}/");
        SyncSummary summary = await _accounts.AddAccountAsync(server, "alex", Password, TestContext.Current.CancellationToken);
        Assert.True(summary.Succeeded, string.Join("; ", summary.Errors));
        StoredAccount added = Store.GetAccounts().Single(a => a.UserName == "alex");
        Assert.Equal([added.Id], summary.AccountIds);
        Assert.Equal(["Errands", "Home"], Store.GetTaskLists().Where(l => l.AccountId == added.Id).Select(l => l.Name).Order());
        Assert.Equal(Password, Credentials.GetPassword(CalDavAccounts.CredentialReference(server), "alex"));

        await WithMainAsync(async main =>
        {
            main.OnAccountAdded(summary);
            await UntilAsync(() => main.Toasts.Count > 0, "the account announced");
            NotificationViewModel notice = Assert.Single(main.Toasts);
            Assert.Equal((NoticeSeverity.Success, "Account added"), (notice.Severity, notice.Title));
        });
    }

    [Fact]
    public async Task AnAccountThatCantSignInIsntAdded()
    {
        await Assert.ThrowsAsync<CalDavException>(
            () => _accounts.AddAccountAsync(new Uri($"{Origin}/"), "alex", "wrong", TestContext.Current.CancellationToken));
        Assert.Single(Store.GetAccounts());
        AssertUnchanged();
    }

    [Fact]
    public async Task RebuildingDownloadsTheAccountAfresh()
    {
        AddTask(Inbox, "Only here");
        SyncSummary summary = await _accounts.RebuildAccountAsync(AccountId);
        Assert.True(summary.Succeeded, string.Join("; ", summary.Errors));
        Assert.Empty(Store.GetTasks());
        Assert.Equal(["Errands", "Home"], Store.GetTaskLists().Select(l => l.Name).Order());
    }
}

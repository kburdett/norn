using System.Net;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

public class CalDavDiscoveryTests
{
    private const string Server = "https://cloud.example.com";
    private static readonly CalDavCredentials s_login = new("norn", "secret-app-password");

    // Responses shaped like Nextcloud's (SabreDAV): its prefixes, relative hrefs, and the
    // non-calendar collections it lists in the calendar home.
    private const string PrincipalResponse = """
        <?xml version="1.0"?>
        <d:multistatus xmlns:d="DAV:" xmlns:s="http://sabredav.org/ns" xmlns:cal="urn:ietf:params:xml:ns:caldav"
            xmlns:cs="http://calendarserver.org/ns/" xmlns:oc="http://owncloud.org/ns" xmlns:nc="http://nextcloud.org/ns">
         <d:response>
          <d:href>/remote.php/dav/</d:href>
          <d:propstat>
           <d:prop><d:current-user-principal><d:href>/remote.php/dav/principals/users/norn/</d:href></d:current-user-principal></d:prop>
           <d:status>HTTP/1.1 200 OK</d:status>
          </d:propstat>
         </d:response>
        </d:multistatus>
        """;

    private const string HomeResponse = """
        <?xml version="1.0"?>
        <d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
         <d:response>
          <d:href>/remote.php/dav/principals/users/norn/</d:href>
          <d:propstat>
           <d:prop><cal:calendar-home-set><d:href>/remote.php/dav/calendars/norn/</d:href></cal:calendar-home-set></d:prop>
           <d:status>HTTP/1.1 200 OK</d:status>
          </d:propstat>
         </d:response>
        </d:multistatus>
        """;

    private const string CalendarsResponse = """
        <?xml version="1.0"?>
        <d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav" xmlns:cs="http://calendarserver.org/ns/"
            xmlns:x1="http://apple.com/ns/ical/" xmlns:nc="http://nextcloud.org/ns">
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/</d:href>
          <d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
         </d:response>
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/personal/</d:href>
          <d:propstat>
           <d:prop>
            <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
            <d:displayname>Personal</d:displayname>
            <cal:supported-calendar-component-set><cal:comp name="VEVENT"/></cal:supported-calendar-component-set>
            <d:current-user-privilege-set><d:privilege><d:write/></d:privilege><d:privilege><d:read/></d:privilege></d:current-user-privilege-set>
            <d:sync-token>http://sabre.io/ns/sync/7</d:sync-token>
            <cs:getctag>http://sabre.io/ns/sync/7</cs:getctag>
            <x1:calendar-color>#0082C9</x1:calendar-color>
           </d:prop>
           <d:status>HTTP/1.1 200 OK</d:status>
          </d:propstat>
         </d:response>
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/norn-test/</d:href>
          <d:propstat>
           <d:prop>
            <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
            <d:displayname>norn-test</d:displayname>
            <cal:supported-calendar-component-set><cal:comp name="VTODO"/></cal:supported-calendar-component-set>
            <d:current-user-privilege-set><d:privilege><d:all/></d:privilege></d:current-user-privilege-set>
            <d:sync-token>http://sabre.io/ns/sync/42</d:sync-token>
            <x1:calendar-color>#4D7071FF</x1:calendar-color>
           </d:prop>
           <d:status>HTTP/1.1 200 OK</d:status>
          </d:propstat>
          <d:propstat>
           <d:prop><cs:getctag/></d:prop>
           <d:status>HTTP/1.1 404 Not Found</d:status>
          </d:propstat>
         </d:response>
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/shared%20groceries_shared_by_alex/</d:href>
          <d:propstat>
           <d:prop>
            <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
            <d:displayname>Groceries (Alex)</d:displayname>
            <d:current-user-privilege-set><d:privilege><d:read/></d:privilege></d:current-user-privilege-set>
            <cs:getctag>3</cs:getctag>
           </d:prop>
           <d:status>HTTP/1.1 200 OK</d:status>
          </d:propstat>
         </d:response>
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/inbox/</d:href>
          <d:propstat><d:prop><d:resourcetype><d:collection/><cal:schedule-inbox/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
         </d:response>
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/outbox/</d:href>
          <d:propstat><d:prop><d:resourcetype><d:collection/><cal:schedule-outbox/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
         </d:response>
         <d:response>
          <d:href>/remote.php/dav/calendars/norn/trashbin/</d:href>
          <d:propstat><d:prop><d:resourcetype><d:collection/><nc:trash-bin/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
         </d:response>
        </d:multistatus>
        """;

    private static FakeDavServer NextcloudLike() => new FakeDavServer()
        .Redirect("PROPFIND", $"{Server}/.well-known/caldav", "/remote.php/dav/")
        .MultiStatus($"{Server}/remote.php/dav/", PrincipalResponse)
        .MultiStatus($"{Server}/remote.php/dav/principals/users/norn/", HomeResponse)
        .MultiStatus($"{Server}/remote.php/dav/calendars/norn/", CalendarsResponse);

    private static async Task<CalDavDiscoveryResult> Discover(FakeDavServer server, string serverUrl = Server)
    {
        using CalDavClient client = new(new Uri(serverUrl), s_login, server);
        return await CalDavDiscovery.DiscoverAsync(client, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DiscoversNextcloudLayoutThroughWellKnownRedirect()
    {
        FakeDavServer server = NextcloudLike();
        CalDavDiscoveryResult result = await Discover(server);

        Assert.Equal(new Uri($"{Server}/remote.php/dav/principals/users/norn/"), result.PrincipalUrl);
        Assert.Equal(new Uri($"{Server}/remote.php/dav/calendars/norn/"), result.CalendarHomeUrl);
        Assert.Equal(["Groceries (Alex)", "norn-test", "Personal"], result.Calendars.Select(c => c.DisplayName));
        Assert.All(server.Requests, r => Assert.True(r.HadCredentials, $"{r.Method} {r.Url} had no credentials"));
        Assert.Equal(["0", "0", "0", "1"], server.Requests.Select(r => r.Depth));
    }

    [Fact]
    public async Task ExcludesSchedulingInboxOutboxAndTrashBin()
    {
        CalDavDiscoveryResult result = await Discover(NextcloudLike());
        Assert.DoesNotContain(result.Calendars, c => c.Url.AbsolutePath.EndsWith("inbox/", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Calendars, c => c.Url.AbsolutePath.EndsWith("outbox/", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Calendars, c => c.Url.AbsolutePath.EndsWith("trashbin/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadsCalendarProperties()
    {
        Dictionary<string, CalDavCalendar> calendars = (await Discover(NextcloudLike())).Calendars.ToDictionary(c => c.DisplayName!);

        CalDavCalendar tasks = calendars["norn-test"];
        Assert.True(tasks.SupportsTasks);
        Assert.False(tasks.SupportsEvents);
        Assert.False(tasks.IsReadOnly);
        Assert.Equal("#4D7071FF", tasks.Color);
        Assert.Equal("http://sabre.io/ns/sync/42", tasks.SyncToken);
        Assert.Null(tasks.CTag); // Returned with a 404 propstat: absent, not empty.

        CalDavCalendar personal = calendars["Personal"];
        Assert.False(personal.SupportsTasks);
        Assert.True(personal.SupportsEvents);
        Assert.Equal("http://sabre.io/ns/sync/7", personal.CTag);
    }

    [Fact]
    public async Task NoComponentSetMeansTasksAndEventsAndReadPrivilegeOnlyMeansReadOnly()
    {
        CalDavCalendar shared = (await Discover(NextcloudLike())).Calendars.Single(c => c.DisplayName == "Groceries (Alex)");
        Assert.True(shared.SupportsTasks);
        Assert.True(shared.SupportsEvents);
        Assert.True(shared.IsReadOnly);
        Assert.Null(shared.SyncToken);
        Assert.Equal("3", shared.CTag);
    }

    [Fact]
    public async Task ResolvesPercentEncodedHrefs()
    {
        CalDavCalendar shared = (await Discover(NextcloudLike())).Calendars.Single(c => c.DisplayName == "Groceries (Alex)");
        Assert.Equal("/remote.php/dav/calendars/norn/shared%20groceries_shared_by_alex/", shared.Url.AbsolutePath);
    }

    [Fact]
    public async Task FallsBackToServerUrlWhenWellKnownIsMissing()
    {
        FakeDavServer server = new FakeDavServer()
            .MultiStatus($"{Server}/remote.php/dav/", PrincipalResponse)
            .MultiStatus($"{Server}/remote.php/dav/principals/users/norn/", HomeResponse)
            .MultiStatus($"{Server}/remote.php/dav/calendars/norn/", CalendarsResponse);

        CalDavDiscoveryResult result = await Discover(server, $"{Server}/remote.php/dav/");

        Assert.Equal(3, result.Calendars.Count);
        Assert.Equal(new Uri($"{Server}/.well-known/caldav"), server.Requests[0].Url);
    }

    [Fact]
    public async Task ReportsLoginFailure()
    {
        FakeDavServer server = new FakeDavServer().Status("PROPFIND", $"{Server}/.well-known/caldav", HttpStatusCode.Unauthorized);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Discover(server));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.StartsWith($"Login failed at {Server}.", ex.Message, StringComparison.Ordinal); // not whose: it's logged
        Assert.DoesNotContain("secret-app-password", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NeverSendsCredentialsToAnotherHost()
    {
        FakeDavServer server = new FakeDavServer()
            .Redirect("PROPFIND", $"{Server}/.well-known/caldav", "https://elsewhere.example.net/dav/")
            .Status("PROPFIND", "https://elsewhere.example.net/dav/", HttpStatusCode.Unauthorized);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Discover(server));

        (string Method, Uri Url, bool HadCredentials, string? Depth) elsewhere = server.Requests.Single(r => r.Url.Host == "elsewhere.example.net");
        Assert.False(elsewhere.HadCredentials);
        Assert.Contains("elsewhere.example.net", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesRedirectFromHttpsToHttp()
    {
        FakeDavServer server = new FakeDavServer()
            .Redirect("PROPFIND", $"{Server}/.well-known/caldav", "http://cloud.example.com/remote.php/dav/");

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Discover(server));

        Assert.Contains("HTTPS to HTTP", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Requests, r => r.Url.Scheme == "http");
    }

    [Fact]
    public async Task ErrorsLeaveTheUserNameOut()
    {
        FakeDavServer server = new FakeDavServer().Redirect("PROPFIND", $"{Server}/.well-known/caldav", "/dav/principals/norn/");

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Discover(server, $"{Server}/dav/norn/"));

        Assert.StartsWith("Couldn't find a CalDAV account at cloud.example.com/dav/~user/.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("norn", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivesUpAfterTooManyRedirects()
    {
        FakeDavServer server = new FakeDavServer()
            .Redirect("PROPFIND", $"{Server}/.well-known/caldav", "/a")
            .Redirect("PROPFIND", $"{Server}/a", "/.well-known/caldav");

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Discover(server));
        Assert.Contains("Too many redirects", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://cloud.example.com/")]
    [InlineData("ftp://cloud.example.com/")]
    public void RejectsNonHttpsServer(string url)
    {
        Assert.Throws<ArgumentException>(() => new CalDavClient(new Uri(url), s_login));
    }

    [Theory]
    [InlineData("http://localhost:8089/")]
    [InlineData("http://127.0.0.1/")]
    public void AllowsPlainHttpToLoopback(string url)
    {
        using CalDavClient client = new(new Uri(url), s_login);
        Assert.Equal(new Uri(url), client.ServerUrl);
    }

    [Fact]
    public void CredentialsNeverPrintThePassword()
    {
        Assert.DoesNotContain("secret-app-password", s_login.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsXmlWithADoctype()
    {
        const string Hostile = """
            <?xml version="1.0"?>
            <!DOCTYPE d:multistatus [<!ENTITY x "boom">]>
            <d:multistatus xmlns:d="DAV:"><d:response><d:href>&x;</d:href></d:response></d:multistatus>
            """;
        FakeDavServer server = new FakeDavServer().MultiStatus($"{Server}/.well-known/caldav", Hostile);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Discover(server));
        Assert.Contains("couldn't read", ex.Message, StringComparison.Ordinal);
    }
}

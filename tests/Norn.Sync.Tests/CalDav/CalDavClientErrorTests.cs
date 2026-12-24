using System.Net;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

public sealed class CalDavClientErrorTests
{
    private const string Server = "https://cloud.example.com";
    private const string ListUrl = Server + "/remote.php/dav/calendars/norn/tasks/";

    /// <summary>A body that fails while it is being read, as when the connection drops mid-response.</summary>
    private sealed class FailingContent(Func<CancellationToken, Exception> fail) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            Task.FromException(fail(cancellationToken));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static CalDavClient ClientFailingWith(Func<CancellationToken, Exception> fail)
    {
        FakeDavServer server = new FakeDavServer().On("PROPFIND", ListUrl, _ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new FailingContent(fail),
        });
        return new CalDavClient(new Uri(Server), new CalDavCredentials("norn", "pw"), server);
    }

    [Fact]
    public async Task ConnectionDroppedWhileReadingTheBodyIsACalDavException()
    {
        using CalDavClient client = ClientFailingWith(_ => new IOException("The connection was reset."));

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), TestContext.Current.CancellationToken));

        Assert.StartsWith($"Couldn't reach {Server}", ex.Message, StringComparison.Ordinal);
        // HttpClient may wrap the IOException in an HttpRequestException.
        Assert.IsType<IOException>(ex.GetBaseException());
    }

    [Fact]
    public async Task TimeoutWhileReadingTheBodyIsACalDavException()
    {
        using CalDavClient client = ClientFailingWith(_ => new TaskCanceledException("Timed out."));

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), TestContext.Current.CancellationToken));

        Assert.Contains("didn't respond", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerThatCantBeReachedIsNamedWithTheReason()
    {
        HttpRequestException cause = new("No such host is known.");
        FakeDavServer server = new FakeDavServer().On("PROPFIND", ListUrl, _ => throw cause);
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "a-secret"), server);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), TestContext.Current.CancellationToken));

        Assert.Equal($"Couldn't reach {Server}: No such host is known.", ex.Message); // not the path, which names the user
        Assert.Same(cause, ex.InnerException);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "The server returned 500 InternalServerError")]
    [InlineData(HttpStatusCode.MultiStatus, "sent a response Norn couldn't read")]
    public async Task AnUnexpectedAnswerIsExplainedWithoutTheUserName(HttpStatusCode status, string expected)
    {
        FakeDavServer server = new FakeDavServer().On("PROPFIND", ListUrl, _ => new HttpResponseMessage(status) { Content = new StringContent("<oops") });
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "a-secret"), server);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), TestContext.Current.CancellationToken));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Contains("(cloud.example.com/remote.php/dav/calendars/~user/tasks/)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedLoginDuringASyncSaysWhatToCheck()
    {
        FakeDavServer server = new FakeDavServer().Status("PROPFIND", ListUrl, HttpStatusCode.Unauthorized);
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "a-secret"), server);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), TestContext.Current.CancellationToken));

        Assert.StartsWith($"Login failed at {Server}. Check the user name and password.", ex.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode); // so the app offers to edit the account
    }

    [Fact]
    public async Task AUserNameInTheServersAddressIsLeftOutToo()
    {
        string url = ListUrl.Replace("https://", "https://norn@", StringComparison.Ordinal);
        FakeDavServer server = new FakeDavServer().On("PROPFIND", url, _ => throw new HttpRequestException("No such host is known."));
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "a-secret"), server);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(url), TestContext.Current.CancellationToken));

        Assert.Equal($"Couldn't reach {Server}: No such host is known.", ex.Message);
    }

    [Fact]
    public async Task AServerThatNeverAnswersTimesOut()
    {
        FakeDavServer server = new FakeDavServer().On("PROPFIND", ListUrl, _ => throw new TaskCanceledException("Timed out."));
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials("norn", "a-secret"), server);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), TestContext.Current.CancellationToken));

        Assert.Equal($"{Server} didn't respond within 60 seconds.", ex.Message);
    }

    [Fact]
    public async Task CancellingWhileReadingTheBodyStillCancels()
    {
        using CancellationTokenSource cancel = new();
        using CalDavClient client = ClientFailingWith(_ =>
        {
            cancel.Cancel();
            return new TaskCanceledException("Cancelled.", null, cancel.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CalDavCalendarSync.GetStateAsync(client, new Uri(ListUrl), cancel.Token));
    }
}

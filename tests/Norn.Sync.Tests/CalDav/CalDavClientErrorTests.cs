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

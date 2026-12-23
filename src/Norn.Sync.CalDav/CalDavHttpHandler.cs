using System.Net;

namespace Norn.Sync.CalDav;

/// <summary>
/// The connection to a CalDAV server: no automatic redirects (<see cref="CalDavClient"/> checks
/// each), decompression, HTTP/2, and connections kept open between requests if the server does.
/// </summary>
/// <remarks>
/// An HTTP/1.0 server closes the connection after each response unless it says otherwise (RFC 9112
/// 9.3). .NET keeps it for the next request anyway, which fails if it's sent before the close
/// arrives: every other request, over a network. Radicale's own server is one. So once a server has
/// answered in HTTP/1.0, each request gets a new connection.
/// </remarks>
internal sealed class CalDavHttpHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker _keepsConnections = new(Create(TimeSpan.FromMinutes(5)));
    private readonly HttpMessageInvoker _newConnections = new(Create(TimeSpan.Zero));
    private volatile bool _isHttp10;

    private static SocketsHttpHandler Create(TimeSpan connectionLifetime) => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = connectionLifetime,
        UseCookies = false,
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await (_isHttp10 ? _newConnections : _keepsConnections).SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Version < HttpVersion.Version11) _isHttp10 = true;
        return response;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _keepsConnections.Dispose();
            _newConnections.Dispose();
        }
        base.Dispose(disposing);
    }
}

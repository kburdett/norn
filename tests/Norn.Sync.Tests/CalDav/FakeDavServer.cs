using System.Net;
using System.Text;

namespace Norn.Sync.Tests.CalDav;

/// <summary>
/// An in-memory HTTP handler: canned responses keyed by method and URL, and a record of every
/// request (including whether it carried credentials). Anything not configured returns 404.
/// </summary>
internal sealed class FakeDavServer : HttpMessageHandler
{
    private readonly Dictionary<(string Method, string Url), Func<HttpRequestMessage, HttpResponseMessage>> _routes = [];

    public List<(string Method, Uri Url, bool HadCredentials, string? Depth)> Requests { get; } = [];

    public FakeDavServer MultiStatus(string url, string body) =>
        On("PROPFIND", url, _ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/xml"),
        });

    public FakeDavServer Redirect(string method, string url, string location, HttpStatusCode status = HttpStatusCode.MovedPermanently) =>
        On(method, url, _ =>
        {
            HttpResponseMessage response = new(status);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return response;
        });

    public FakeDavServer Status(string method, string url, HttpStatusCode status) =>
        On(method, url, _ => new HttpResponseMessage(status));

    public FakeDavServer On(string method, string url, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes[(method, new Uri(url).AbsoluteUri)] = respond;
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri url = request.RequestUri!;
        Requests.Add((
            request.Method.Method,
            url,
            request.Headers.Authorization is not null,
            request.Headers.TryGetValues("Depth", out IEnumerable<string>? depth) ? depth.Single() : null));
        HttpResponseMessage response = _routes.TryGetValue((request.Method.Method, url.AbsoluteUri), out Func<HttpRequestMessage, HttpResponseMessage>? respond)
            ? respond(request)
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }
}

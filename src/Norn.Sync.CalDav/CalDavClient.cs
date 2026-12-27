using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Norn.Diagnostics;
using Norn.Sync.CalDav.Dav;

namespace Norn.Sync.CalDav;

/// <summary>The result of one WebDAV request, after following redirects.</summary>
/// <param name="StatusCode">The final status.</param>
/// <param name="Url">The URL that produced the final response (relative hrefs resolve against it).</param>
/// <param name="Body">The response body.</param>
/// <param name="SentCredentials">Whether credentials were sent with the final request.</param>
/// <param name="Address"><paramref name="Url"/> as error messages show it (see <see cref="CalDavClient.Redacted"/>).</param>
/// <param name="ETag">The response's ETag header, if any (e.g. after a PUT).</param>
internal sealed record DavResult(HttpStatusCode StatusCode, Uri Url, string Body, bool SentCredentials, string Address, string? ETag = null)
{
    /// <summary>The server did what was asked (2xx).</summary>
    public bool IsSuccess => (int)StatusCode is >= 200 and < 300;

    /// <summary>The body of a 207 Multi-Status response: what every PROPFIND and REPORT is answered with.</summary>
    /// <param name="action">What Norn was doing, e.g. "listing calendars".</param>
    /// <exception cref="CalDavException">The server answered something else, or Norn can't read the body.</exception>
    public DavMultiStatus ReadMultiStatus(string action)
    {
        if (StatusCode == HttpStatusCode.Unauthorized && SentCredentials) throw LoginFailed();
        if (StatusCode != HttpStatusCode.MultiStatus) throw new CalDavException($"{Describe(action)} ({Address}).", StatusCode);
        try
        {
            return DavXml.ParseMultiStatus(Body, Url);
        }
        catch (FormatException ex)
        {
            throw new CalDavException($"{CalDavClient.Origin(Url)} sent a response Norn couldn't read ({Address}).", ex);
        }
    }

    /// <summary>
    /// Fails unless the server did it all. A 207 isn't that, for a request that isn't answered with
    /// one when it works: it lists what went wrong.
    /// </summary>
    /// <exception cref="CalDavException">It didn't; the message says why.</exception>
    public void EnsureDone(string action)
    {
        if (StatusCode == HttpStatusCode.Unauthorized && SentCredentials) throw LoginFailed();
        if (!IsSuccess || StatusCode == HttpStatusCode.MultiStatus) throw new CalDavException($"{Describe(action)} ({Address}).", StatusCode);
    }

    /// <summary>The error when the server refused the user name and password it was sent.</summary>
    public CalDavException LoginFailed() =>
        new($"Login failed at {CalDavClient.Origin(Url)}. "
            + "Check the user name and password. For Nextcloud with two-factor login, use an app password.", StatusCode);

    /// <summary>"The server returned 403 Forbidden while uploading", for an error: the caller ends the sentence.</summary>
    public string Describe(string action) => $"The server returned {(int)StatusCode} {StatusCode} while {action}";
}

/// <summary>
/// HTTP client for one CalDAV account. It follows redirects itself so it can enforce Norn's
/// rules: credentials go only to the configured origin, HTTPS is never downgraded to HTTP, and
/// plain HTTP is allowed only to loopback addresses (for local test servers).
/// </summary>
public sealed class CalDavClient : IDisposable
{
    private const int MaxRedirects = 5;
    private static readonly HttpMethod s_propfindMethod = new("PROPFIND");
    private static readonly HttpMethod s_reportMethod = new("REPORT");
    private static readonly HttpMethod s_proppatchMethod = new("PROPPATCH");
    private static readonly HttpMethod s_mkcalendarMethod = new("MKCALENDAR");

    private readonly HttpClient _http;
    private readonly AuthenticationHeaderValue _basic;
    private DigestAuthentication? _digest;

    /// <param name="serverUrl">The server URL the user entered.</param>
    /// <param name="credentials">The account login.</param>
    /// <param name="handler">Optional HTTP handler (tests); the client takes ownership of it.</param>
    /// <exception cref="ArgumentException">The URL is not HTTPS (or HTTP to a loopback address).</exception>
    public CalDavClient(Uri serverUrl, CalDavCredentials credentials, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        ArgumentNullException.ThrowIfNull(credentials);
        if (!serverUrl.IsAbsoluteUri)
            throw new ArgumentException("The server URL must be absolute, e.g. https://cloud.example.com.", nameof(serverUrl));
        if (!IsAllowedScheme(serverUrl))
            throw new ArgumentException($"The server URL must use HTTPS ({serverUrl}). Plain HTTP is only allowed to localhost.", nameof(serverUrl));

        ServerUrl = serverUrl;
        Credentials = credentials;
        _basic = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.UserName}:{credentials.Password}")));
        _http = new HttpClient(handler ?? CreateDefaultHandler(), disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public Uri ServerUrl { get; }

    public CalDavCredentials Credentials { get; }

    /// <summary>Receives one line per request and redirect. Never includes headers or credentials.</summary>
    public Action<string>? Log { get; set; }

    internal Task<DavResult> PropfindAsync(Uri url, int depth, string body, CancellationToken cancellationToken) =>
        SendAsync(s_propfindMethod, url, body, depth, cancellationToken);

    internal Task<DavResult> ReportAsync(Uri url, int depth, string body, CancellationToken cancellationToken) =>
        SendAsync(s_reportMethod, url, body, depth, cancellationToken);

    internal Task<DavResult> ProppatchAsync(Uri url, string body, CancellationToken cancellationToken) =>
        SendAsync(s_proppatchMethod, url, body, depth: null, cancellationToken);

    internal Task<DavResult> MakeCalendarAsync(Uri url, string body, CancellationToken cancellationToken) =>
        SendAsync(s_mkcalendarMethod, url, body, depth: null, cancellationToken);

    /// <summary>Deletes a collection, with everything in it.</summary>
    internal Task<DavResult> DeleteCollectionAsync(Uri url, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, url, body: null, depth: null, cancellationToken);

    /// <summary>
    /// Uploads a calendar object. With <paramref name="ifMatch"/> only if the server still has
    /// that version; otherwise only if nothing exists there yet (If-None-Match: *).
    /// </summary>
    internal Task<DavResult> PutAsync(Uri url, string calendarData, string? ifMatch, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Put, url, calendarData, depth: null, cancellationToken, "text/calendar",
            ifMatch is null ? ("If-None-Match", "*") : ("If-Match", ifMatch));

    /// <summary>Deletes a calendar object, only if the server still has version <paramref name="ifMatch"/>.</summary>
    internal Task<DavResult> DeleteAsync(Uri url, string ifMatch, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, url, body: null, depth: null, cancellationToken, "application/xml", ("If-Match", ifMatch));

    internal async Task<DavResult> SendAsync(
        HttpMethod method, Uri url, string? body, int? depth, CancellationToken cancellationToken,
        string contentType = "application/xml", (string Name, string Value)? condition = null)
    {
        int redirects = 0;
        while (true)
        {
            bool sendCredentials = IsSameOrigin(url, ServerUrl);
            using HttpRequestMessage request = new(method, url);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
            if (depth is { } d) request.Headers.Add("Depth", d.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // ETags are sent back exactly as the server gave them (they're opaque quoted strings).
            if (condition is { } c) request.Headers.TryAddWithoutValidation(c.Name, c.Value);
            DigestAuthentication? digest = _digest;
            if (sendCredentials) request.Headers.Authorization = digest?.Authorize(method, url) ?? _basic;

            Log?.Invoke($"{method} {url}{(depth is null ? "" : $" (Depth {depth})")}{(sendCredentials ? "" : " [no credentials: other origin]")}");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new CalDavException($"Couldn't reach {Origin(url)}: {ex.Message}", ex);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new CalDavException($"{Origin(url)} didn't respond within {_http.Timeout.TotalSeconds:0} seconds.", ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && sendCredentials && IsNewChallenge(response, digest))
                {
                    Log?.Invoke("  401, signing in with Digest");
                    continue;
                }

                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    if (redirects++ >= MaxRedirects)
                        throw new CalDavException($"Too many redirects, last from {Redacted(url)}.");
                    Uri next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (url.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                        throw new CalDavException($"Refused a redirect from HTTPS to {next.Scheme.ToUpperInvariant()} ({Redacted(url)} to {Redacted(next)}).");
                    if (!IsAllowedScheme(next))
                        throw new CalDavException($"Refused a redirect to a non-HTTPS URL ({Redacted(next)}).");
                    Log?.Invoke($"  {(int)response.StatusCode} redirect to {next}");
                    url = next;
                    continue;
                }

                string content;
                try
                {
                    content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    throw new CalDavException($"Couldn't reach {Origin(url)}: {ex.Message}", ex);
                }
                catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new CalDavException($"{Origin(url)} didn't respond within {_http.Timeout.TotalSeconds:0} seconds.", ex);
                }
                Log?.Invoke($"  {(int)response.StatusCode} {response.ReasonPhrase}");
                string? etag = response.Headers.TryGetValues("ETag", out IEnumerable<string>? etags) ? etags.FirstOrDefault() : null;
                return new DavResult(response.StatusCode, url, content, sendCredentials, Redacted(url), etag);
            }
        }
    }

    /// <summary>
    /// Whether a refused request is worth repeating: the server wants Digest, and this request had
    /// Basic or answered an earlier challenge, which may have expired (RFC 7616 3.3, <c>stale</c>).
    /// </summary>
    private bool IsNewChallenge(HttpResponseMessage response, DigestAuthentication? used)
    {
        if (DigestAuthentication.Answer(response.Headers.WwwAuthenticate, Credentials) is not { } answer) return false;
        if (used is { IsFirstUse: true }) return false; // a fresh challenge, answered: the password is wrong
        _digest = answer;
        return true;
    }

    /// <summary>
    /// An address for an error message, without the user name: messages are logged, kept in the
    /// sync history and copied into bug reports.
    /// </summary>
    internal string Redacted(Uri url) => LogRedaction.Target(url, Credentials.UserName);

    /// <summary>Only the scheme, host and port: not a user name before the host either (<c>https://me@host</c>).</summary>
    internal static string Origin(Uri url) => url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    public void Dispose() => _http.Dispose();

    /// <summary>The handler Norn uses for CalDAV. Public so a caller can wrap it (e.g. to log requests).</summary>
    public static HttpMessageHandler CreateDefaultHandler() => new CalDavHttpHandler();

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
        HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsAllowedScheme(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback);

    private static bool IsSameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;
}

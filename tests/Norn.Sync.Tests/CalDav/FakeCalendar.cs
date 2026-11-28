using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Norn.Sync.Tests.CalDav;

/// <summary>
/// A simulated CalDAV calendar collection with a real change log, so sync tokens behave like a
/// server's (SabreDAV-style <c>http://sabre.io/ns/sync/N</c>). Answers the PROPFIND and REPORTs
/// a pull uses, and can expire tokens, truncate change lists, or lack sync-collection.
/// </summary>
internal sealed partial class FakeCalendar : HttpMessageHandler
{
    public const string Origin = "https://cloud.example.com";
    public const string Path = "/remote.php/dav/calendars/norn/tasks/";
    public static readonly Uri Url = new(Origin + Path);

    private static readonly XNamespace D = "DAV:";
    private static readonly XNamespace C = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace CS = "http://calendarserver.org/ns/";

    private readonly Dictionary<string, (string ETag, string Data)> _items = new(StringComparer.Ordinal);
    private readonly List<(int Version, string Href)> _log = [];
    private int _version;

    public bool SupportsSyncCollection { get; set; } = true;

    /// <summary>Tokens the server no longer recognises (RFC 6578 valid-sync-token).</summary>
    public HashSet<string> ExpiredTokens { get; } = [];

    /// <summary>Most members per sync-collection response; more means a 507 and a follow-up.</summary>
    public int? TruncateAfter { get; set; }

    /// <summary>Members to leave out of multiget responses (as if deleted mid-pull).</summary>
    public HashSet<string> HideFromMultiget { get; } = [];

    /// <summary>One entry per request: "PROPFIND", "sync-collection", "calendar-query" or "multiget N".</summary>
    public List<string> Requests { get; } = [];

    public static string Token(int version) => $"http://sabre.io/ns/sync/{version}";

    public string CurrentToken => Token(_version);

    public static string Href(string name) => $"{Path}{name}.ics";

    public void Put(string name, string summary)
    {
        _version++;
        _items[Href(name)] = ($"\"{_version}\"", TestIcs.Todo(name, summary));
        _log.Add((_version, Href(name)));
    }

    public void Delete(string name)
    {
        _version++;
        _items.Remove(Href(name));
        _log.Add((_version, Href(name)));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        if (request.RequestUri!.AbsolutePath != Path) return new HttpResponseMessage(HttpStatusCode.NotFound);

        return request.Method.Method switch
        {
            "PROPFIND" => Record("PROPFIND", State()),
            "REPORT" when body.Contains("sync-collection", StringComparison.Ordinal) => Record("sync-collection", SyncCollection(body)),
            "REPORT" when body.Contains("calendar-query", StringComparison.Ordinal) => Record("calendar-query", CalendarQuery()),
            "REPORT" when body.Contains("calendar-multiget", StringComparison.Ordinal) => Multiget(body),
            _ => new HttpResponseMessage(HttpStatusCode.MethodNotAllowed),
        };
    }

    private HttpResponseMessage Record(string kind, HttpResponseMessage response)
    {
        Requests.Add(kind);
        return response;
    }

    private HttpResponseMessage State()
    {
        var prop = new XElement(D + "prop", new XElement(CS + "getctag", _version.ToString(CultureInfo.InvariantCulture)));
        if (SupportsSyncCollection) prop.Add(new XElement(D + "sync-token", CurrentToken));
        return MultiStatus(Response(Path, prop));
    }

    private HttpResponseMessage SyncCollection(string body)
    {
        if (!SupportsSyncCollection) return new HttpResponseMessage(HttpStatusCode.Forbidden);

        var token = SyncTokenElement().Match(body).Groups[1].Value;
        var since = 0;
        if (token.Length > 0 && (ExpiredTokens.Contains(token) || !TryParseToken(token, out since)))
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""<?xml version="1.0"?><d:error xmlns:d="DAV:"><d:valid-sync-token/></d:error>""", Encoding.UTF8, "application/xml"),
            };
        }

        // Latest change per member, in version order.
        var changes = _log.Where(e => e.Version > since)
            .GroupBy(e => e.Href)
            .Select(g => g.Last())
            .OrderBy(e => e.Version)
            .ToList();
        // Initial sync (no token) lists only what exists.
        if (token.Length == 0) changes = changes.Where(e => _items.ContainsKey(e.Href)).ToList();

        var truncated = TruncateAfter is { } limit && changes.Count > limit;
        if (truncated) changes = changes.Take(TruncateAfter!.Value).ToList();
        var newVersion = truncated ? changes[^1].Version : _version;

        var responses = changes.Select(e => _items.TryGetValue(e.Href, out var item)
            ? Response(e.Href, new XElement(D + "prop", new XElement(D + "getetag", item.ETag)))
            : new XElement(D + "response", new XElement(D + "href", e.Href), new XElement(D + "status", "HTTP/1.1 404 Not Found"))).ToList();
        if (truncated)
            responses.Add(new XElement(D + "response", new XElement(D + "href", Path), new XElement(D + "status", "HTTP/1.1 507 Insufficient Storage")));
        return MultiStatus([.. responses, new XElement(D + "sync-token", Token(newVersion))]);
    }

    private HttpResponseMessage CalendarQuery() =>
        MultiStatus(_items.Select(i => Response(i.Key, new XElement(D + "prop", new XElement(D + "getetag", i.Value.ETag)))).ToArray());

    private HttpResponseMessage Multiget(string body)
    {
        var hrefs = HrefElement().Matches(body).Select(m => m.Groups[1].Value).ToList();
        Requests.Add($"multiget {hrefs.Count}");
        return MultiStatus(hrefs
            .Where(h => !HideFromMultiget.Contains(h))
            .Select(h => _items.TryGetValue(h, out var item)
                ? Response(h, new XElement(D + "prop", new XElement(D + "getetag", item.ETag), new XElement(C + "calendar-data", item.Data)))
                : new XElement(D + "response", new XElement(D + "href", h), new XElement(D + "status", "HTTP/1.1 404 Not Found")))
            .ToArray());
    }

    private bool TryParseToken(string token, out int version)
    {
        version = 0;
        return token.StartsWith("http://sabre.io/ns/sync/", StringComparison.Ordinal)
            && int.TryParse(token["http://sabre.io/ns/sync/".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out version)
            && version <= _version;
    }

    private static XElement Response(string href, XElement prop) =>
        new(D + "response", new XElement(D + "href", href),
            new XElement(D + "propstat", prop, new XElement(D + "status", "HTTP/1.1 200 OK")));

    private static HttpResponseMessage MultiStatus(params XElement[] content) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent(
            new XElement(D + "multistatus",
                new XAttribute(XNamespace.Xmlns + "d", D.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "cal", C.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "cs", CS.NamespaceName),
                content).ToString(),
            Encoding.UTF8, "application/xml"),
    };

    [GeneratedRegex("<d:sync-token>([^<]*)</d:sync-token>")]
    private static partial Regex SyncTokenElement();

    [GeneratedRegex("<d:href>([^<]*)</d:href>")]
    private static partial Regex HrefElement();
}

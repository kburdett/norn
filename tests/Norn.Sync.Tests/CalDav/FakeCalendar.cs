using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Norn.Sync.Tests.CalDav;

/// <summary>
/// A simulated CalDAV server with two task lists (<see cref="Path"/> and <see cref="OtherPath"/>),
/// in a calendar home that can hold more (<see cref="Lists"/>),
/// and a real change log, so sync tokens behave like a server's (SabreDAV-style
/// <c>http://sabre.io/ns/sync/N</c>). Answers the PROPFIND and REPORTs a pull uses, and PUT and
/// DELETE with If-Match / If-None-Match enforced as RFC 7232 says. It can expire tokens, truncate
/// change lists, lack sync-collection, fail requests, or rewrite uploads.
/// </summary>
internal sealed partial class FakeCalendar : HttpMessageHandler
{
    public const string Origin = "https://cloud.example.com";
    public const string Path = "/remote.php/dav/calendars/norn/tasks/";
    public const string OtherPath = "/remote.php/dav/calendars/norn/other/";
    public const string HomePath = "/remote.php/dav/calendars/norn/";
    public static readonly Uri HomeUrl = new(Origin + HomePath);
    public static readonly Uri Url = new(Origin + Path);
    public static readonly Uri OtherUrl = new(Origin + OtherPath);

    private static readonly XNamespace s_d = "DAV:";
    private static readonly XNamespace s_c = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace s_apple = "http://apple.com/ns/ical/";
    private static readonly XNamespace s_nc = "http://nextcloud.com/ns";
    private static readonly XNamespace s_cs = "http://calendarserver.org/ns/";

    private readonly Dictionary<string, (string ETag, string Data)> _items = new(StringComparer.Ordinal);
    private readonly List<(int Version, string Href)> _log = [];
    private readonly Dictionary<string, Queue<HttpStatusCode>> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<Task>> _during = new(StringComparer.Ordinal);
    private int _version;

    public bool SupportsSyncCollection { get; set; } = true;

    /// <summary>The task lists in the calendar home, by path, with their names.</summary>
    public Dictionary<string, string> Lists { get; } = new(StringComparer.Ordinal) { [Path] = "Tasks", [OtherPath] = "Other" };

    /// <summary>The colors of the lists that have one, by path.</summary>
    public Dictionary<string, string> Colors { get; } = new(StringComparer.Ordinal);

    /// <summary>A property the server won't change ("displayname" or "calendar-color"): then it changes none, as RFC 4918 says.</summary>
    public string? Protected { get; set; }

    /// <summary>Lists the calendar home's listing leaves out, though they're there.</summary>
    public HashSet<string> Unlisted { get; } = [];

    /// <summary>
    /// Deleted lists the server keeps for a while, as Nextcloud does: still in the home's listing and
    /// at their own address, and it even takes tasks for them. It says they aren't calendars only if
    /// also asked for "deleted-at".
    /// </summary>
    public HashSet<string> Trashed { get; } = [];

    /// <summary>What the calendar home answers instead of its listing, if anything.</summary>
    public HttpStatusCode? HomeFailure { get; set; }

    /// <summary>The calendar home's listing leaves out sync tokens, though the lists have them.</summary>
    public bool HomeHidesTokens { get; set; }

    /// <summary>Tokens the server no longer recognises (RFC 6578 valid-sync-token).</summary>
    public HashSet<string> ExpiredTokens { get; } = [];

    /// <summary>
    /// Answers a token it hasn't reached yet with "nothing changed" and the same token, as SabreDAV
    /// and Stalwart do after being restored from a backup, instead of refusing it.
    /// </summary>
    public bool TrustsTokensAhead { get; set; }

    /// <summary>With <see cref="TrustsTokensAhead"/>, answers with its own token instead of the one it was asked about, as Nextcloud does.</summary>
    public bool AnswersWithItsOwnToken { get; set; }

    /// <summary>The largest upload it takes. For more it sends 412, as Stalwart does, not 403 or 413.</summary>
    public int? MaxBytes { get; set; }

    /// <summary>Most members per sync-collection response; more means a 507 and a follow-up.</summary>
    public int? TruncateAfter { get; set; }

    /// <summary>Members to leave out of multiget responses (as if deleted mid-pull).</summary>
    public HashSet<string> HideFromMultiget { get; } = [];

    /// <summary>
    /// Store uploads with an extra property and return no ETag, as a server that changes what it
    /// stores must (RFC 4791 5.3.4).
    /// </summary>
    public bool RewritesUploads { get; set; }

    /// <summary>Collection paths whose requests get a 207 with a body that isn't XML (e.g. a proxy's error page).</summary>
    public HashSet<string> Garbled { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// One entry per request: "home" (listing the calendar home), "PROPFIND", "sync-collection", "calendar-query", "multiget N",
    /// "PUT name", "DELETE name". Collection requests to <see cref="OtherPath"/> are prefixed "other:".
    /// </summary>
    public List<string> Requests { get; } = [];

    public static string Token(int version) => $"http://sabre.io/ns/sync/{version}";

    public string CurrentToken => Token(_version);

    /// <summary>A list's own token: it moves only when something in that list changes, as on a real server.</summary>
    private int VersionOf(string collection) =>
        _log.Where(e => e.Href.StartsWith(collection, StringComparison.Ordinal)).Select(e => e.Version).DefaultIfEmpty(0).Max();

    public static string Href(string name, string collection = Path) => $"{collection}{name}.ics";

    public bool Has(string name, string collection = Path) => _items.ContainsKey(Href(name, collection));

    public string Data(string name, string collection = Path) => _items[Href(name, collection)].Data;

    public string ETagOf(string name, string collection = Path) => _items[Href(name, collection)].ETag;

    /// <summary>Makes the next <paramref name="method"/> request (PUT or DELETE) fail with <paramref name="status"/>.</summary>
    public void FailNext(string method, HttpStatusCode status)
    {
        if (!_failures.TryGetValue(method, out Queue<HttpStatusCode>? queue)) _failures[method] = queue = new Queue<HttpStatusCode>();
        queue.Enqueue(status);
    }

    /// <summary>Runs <paramref name="action"/> while the next <paramref name="request"/> ("PUT name", "DELETE name" or "multiget") is on its way.</summary>
    public void During(string request, Func<Task> action) => _during[request] = action;

    /// <inheritdoc cref="During(string, Func{Task})"/>
    public void During(string request, Action action) => During(request, () =>
    {
        action();
        return Task.CompletedTask;
    });

    /// <summary>A change made on the server by another client.</summary>
    public void Put(string name, string summary, string collection = Path) => Store(Href(name, collection), TestIcs.Todo(name, summary));

    /// <summary>Another client's edit: the task with these extra properties (e.g. "PRIORITY:1").</summary>
    public void PutWith(string name, string summary, params string[] extra) => Store(Href(name, Path), TestIcs.Todo(name, summary, extra));

    /// <summary>Another client's upload, as it is (e.g. text that isn't iCalendar).</summary>
    public void PutRaw(string name, string data) => Store(Href(name, Path), data);

    /// <summary>Makes what's there a calendar event instead of a task.</summary>
    public void MakeEvent(string name, string collection) => Store(Href(name, collection),
        Data(name, collection).Replace("VTODO", "VEVENT", StringComparison.Ordinal).Replace("STATUS:NEEDS-ACTION\r\n", "", StringComparison.Ordinal));

    public void Delete(string name, string collection = Path)
    {
        _version++;
        _items.Remove(Href(name, collection));
        _log.Add((_version, Href(name, collection)));
    }

    /// <summary>Another client deletes a whole list.</summary>
    public void DeleteList(string collection)
    {
        Lists.Remove(collection);
        foreach (string href in _items.Keys.Where(h => h.StartsWith(collection, StringComparison.Ordinal)).ToList()) _items.Remove(href);
    }

    private string Store(string href, string data)
    {
        _version++;
        string etag = $"\"{_version}\"";
        _items[href] = (etag, data);
        _log.Add((_version, href));
        return etag;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        string path = request.RequestUri!.AbsolutePath;
        string? collection = Lists.ContainsKey(path) ? path : null;
        if (path == HomePath && request.Method.Method == "PROPFIND")
            return Record("home", HomeFailure is { } failure ? new HttpResponseMessage(failure) : Home(body));

        string prefix = collection is null or Path ? "" : collection == OtherPath ? "other:" : Lists[collection] + ":";
        string kind = collection is null ? $"{request.Method.Method} {path[(path.LastIndexOf('/') + 1)..]}"
            : body.Contains("multiget", StringComparison.Ordinal) ? prefix + "multiget" : prefix + request.Method.Method;
        if (_during.Remove(kind, out Func<Task>? during)) await during();

        if (request.Method.Method is "MKCALENDAR" or "PROPPATCH" || (collection is not null && request.Method.Method == "DELETE"))
            return ManageList(request.Method.Method, path, body);

        if (!Lists.Keys.Any(l => path.StartsWith(l, StringComparison.Ordinal)))
        {
            // The list isn't there. As SabreDAV does, If-Match is checked first.
            Requests.Add("missing " + kind);
            return new HttpResponseMessage(Header(request, "If-Match") is null ? HttpStatusCode.NotFound : HttpStatusCode.PreconditionFailed);
        }

        if (collection is not null && Garbled.Contains(collection))
        {
            Requests.Add(prefix + "garbled");
            return new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent("<html><body>Bad gateway", Encoding.UTF8, "text/html"),
            };
        }

        if (collection is not null)
        {
            return request.Method.Method switch
            {
                "PROPFIND" => Record(prefix + "PROPFIND", State(collection, body)),
                "REPORT" when body.Contains("sync-collection", StringComparison.Ordinal) =>
                    Record(prefix + "sync-collection", SyncCollection(collection, body)),
                "REPORT" when body.Contains("calendar-query", StringComparison.Ordinal) => Record(prefix + "calendar-query", CalendarQuery(collection)),
                "REPORT" when body.Contains("calendar-multiget", StringComparison.Ordinal) => Multiget(prefix, body),
                _ => new HttpResponseMessage(HttpStatusCode.MethodNotAllowed),
            };
        }

        string name = path[(path.LastIndexOf('/') + 1)..];
        Requests.Add($"{request.Method.Method} {name}");
        if (_failures.TryGetValue(request.Method.Method, out Queue<HttpStatusCode>? failures) && failures.Count > 0)
            return new HttpResponseMessage(failures.Dequeue());

        bool exists = _items.TryGetValue(path, out (string ETag, string Data) current);
        string? ifMatch = Header(request, "If-Match");
        string? ifNoneMatch = Header(request, "If-None-Match");
        // RFC 7232 3.1-3.2: If-Match fails if the resource is missing or has another ETag;
        // If-None-Match: * fails if it exists.
        if ((ifMatch is not null && (!exists || ifMatch != current.ETag)) || (ifNoneMatch == "*" && exists))
            return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);

        if (request.Method.Method == "PUT" && Encoding.UTF8.GetByteCount(body) > MaxBytes)
        {
            return new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
            {
                Content = new StringContent(
                    $"""<D:error xmlns:D="DAV:" xmlns:A="urn:ietf:params:xml:ns:caldav"><A:max-resource-size>{MaxBytes}</A:max-resource-size></D:error>""",
                    Encoding.UTF8, "application/xml"),
            };
        }

        switch (request.Method.Method)
        {
            case "PUT":
            {
                string data = RewritesUploads ? body.Replace("END:VTODO", "X-SERVER-ADDED:yes\r\nEND:VTODO", StringComparison.Ordinal) : body;
                string etag = Store(path, data);
                HttpResponseMessage response = new(exists ? HttpStatusCode.NoContent : HttpStatusCode.Created);
                if (!RewritesUploads) response.Headers.TryAddWithoutValidation("ETag", etag);
                return response;
            }
            case "DELETE":
                if (!exists) return new HttpResponseMessage(HttpStatusCode.NotFound);
                _version++;
                _items.Remove(path);
                _log.Add((_version, path));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            default:
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }

    private HttpResponseMessage ManageList(string method, string path, string body)
    {
        Requests.Add(method);
        if (_failures.TryGetValue(method, out Queue<HttpStatusCode>? failures) && failures.Count > 0) return new HttpResponseMessage(failures.Dequeue());
        if (method == "DELETE")
        {
            DeleteList(path);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (method == "PROPPATCH" && !Lists.ContainsKey(path)) return new HttpResponseMessage(HttpStatusCode.NotFound);

        List<XElement> set = XDocument.Parse(body).Descendants(s_d + "prop").Single().Elements().ToList();
        bool refused = set.Any(p => p.Name.LocalName == Protected);
        if (!refused)
        {
            if (set.FirstOrDefault(p => p.Name == s_d + "displayname") is { } name) Lists[path] = name.Value;
            if (set.FirstOrDefault(p => p.Name == s_apple + "calendar-color") is { } color) Colors[path] = color.Value;
        }
        if (method == "MKCALENDAR" && !refused) return new HttpResponseMessage(HttpStatusCode.Created);
        return MultiStatus(new XElement(s_d + "response", new XElement(s_d + "href", path), set.Select(p => new XElement(s_d + "propstat",
            new XElement(s_d + "prop", new XElement(p.Name)),
            new XElement(s_d + "status", !refused ? "HTTP/1.1 200 OK"
                : p.Name.LocalName == Protected ? "HTTP/1.1 403 Forbidden" : "HTTP/1.1 424 Failed Dependency")))));
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out IEnumerable<string>? values) ? values.Single() : null;

    private HttpResponseMessage Record(string kind, HttpResponseMessage response)
    {
        Requests.Add(kind);
        return response;
    }

    private HttpResponseMessage Home(string body) => MultiStatus([
        Response(HomePath, new XElement(s_d + "prop", new XElement(s_d + "resourcetype", new XElement(s_d + "collection")))),
        .. Lists.Where(l => !Unlisted.Contains(l.Key)).Select(list =>
        {
            XElement prop = StateOf(list.Key, body, withToken: !HomeHidesTokens);
            prop.Add(
                new XElement(s_d + "displayname", list.Value),
                new XElement(s_c + "supported-calendar-component-set", new XElement(s_c + "comp", new XAttribute("name", "VTODO"))));
            if (Colors.TryGetValue(list.Key, out string? color)) prop.Add(new XElement(s_apple + "calendar-color", color));
            return Response(list.Key, prop);
        }),
    ]);

    private HttpResponseMessage State(string collection, string body) => MultiStatus(Response(collection, StateOf(collection, body, withToken: true)));

    private XElement StateOf(string collection, string body, bool withToken)
    {
        int version = VersionOf(collection);
        XElement prop = new(s_d + "prop", new XElement(s_cs + "getctag", version.ToString(CultureInfo.InvariantCulture)));
        bool saysDeleted = Trashed.Contains(collection) && body.Contains("deleted-at", StringComparison.Ordinal);
        prop.Add(new XElement(s_d + "resourcetype", new XElement(s_d + "collection"),
            new XElement(saysDeleted ? s_nc + "deleted-calendar" : s_c + "calendar")));
        if (SupportsSyncCollection && withToken) prop.Add(new XElement(s_d + "sync-token", Token(version)));
        return prop;
    }

    private HttpResponseMessage SyncCollection(string collection, string body)
    {
        if (!SupportsSyncCollection) return new HttpResponseMessage(HttpStatusCode.Forbidden);

        string token = SyncTokenElement().Match(body).Groups["token"].Value;
        if (TrustsTokensAhead && token.StartsWith("http://sabre.io/ns/sync/", StringComparison.Ordinal) && !TryParseToken(token, out _))
            return MultiStatus(new XElement(s_d + "sync-token", AnswersWithItsOwnToken ? Token(VersionOf(collection)) : token));
        int since = 0;
        if (token.Length > 0 && (ExpiredTokens.Contains(token) || !TryParseToken(token, out since)))
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    """<?xml version="1.0"?><d:error xmlns:d="DAV:"><d:valid-sync-token/></d:error>""",
                    Encoding.UTF8, "application/xml"),
            };
        }

        // Latest change per member of this collection, in version order.
        List<(int Version, string Href)> changes = _log.Where(e => e.Version > since && e.Href.StartsWith(collection, StringComparison.Ordinal))
            .GroupBy(e => e.Href)
            .Select(g => g.Last())
            .OrderBy(e => e.Version)
            .ToList();
        // Initial sync (no token) lists only what exists.
        if (token.Length == 0) changes = changes.Where(e => _items.ContainsKey(e.Href)).ToList();

        bool truncated = TruncateAfter is { } limit && changes.Count > limit;
        if (truncated) changes = changes.Take(TruncateAfter!.Value).ToList();
        int newVersion = truncated ? changes[^1].Version : VersionOf(collection);

        List<XElement> responses = changes.Select(e => _items.TryGetValue(e.Href, out (string ETag, string Data) item)
            ? Response(e.Href, new XElement(s_d + "prop", new XElement(s_d + "getetag", item.ETag)))
            : new XElement(s_d + "response", new XElement(s_d + "href", e.Href), new XElement(s_d + "status", "HTTP/1.1 404 Not Found"))).ToList();
        if (truncated)
            responses.Add(new XElement(s_d + "response",
                new XElement(s_d + "href", collection),
                new XElement(s_d + "status", "HTTP/1.1 507 Insufficient Storage")));
        return MultiStatus([.. responses, new XElement(s_d + "sync-token", Token(newVersion))]);
    }

    private HttpResponseMessage CalendarQuery(string collection) =>
        MultiStatus(_items.Where(i => i.Key.StartsWith(collection, StringComparison.Ordinal))
            .Select(i => Response(i.Key, new XElement(s_d + "prop", new XElement(s_d + "getetag", i.Value.ETag)))).ToArray());

    private HttpResponseMessage Multiget(string prefix, string body)
    {
        List<string> hrefs = HrefElement().Matches(body).Select(m => m.Groups["href"].Value).ToList();
        Requests.Add($"{prefix}multiget {hrefs.Count}");
        return MultiStatus(hrefs
            .Where(h => !HideFromMultiget.Contains(h))
            .Select(h => _items.TryGetValue(h, out (string ETag, string Data) item)
                ? Response(h, new XElement(s_d + "prop", new XElement(s_d + "getetag", item.ETag), new XElement(s_c + "calendar-data", item.Data)))
                : new XElement(s_d + "response", new XElement(s_d + "href", h), new XElement(s_d + "status", "HTTP/1.1 404 Not Found")))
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
        new(s_d + "response", new XElement(s_d + "href", href),
            new XElement(s_d + "propstat", prop, new XElement(s_d + "status", "HTTP/1.1 200 OK")));

    private static HttpResponseMessage MultiStatus(params XElement[] content) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent(
            new XElement(s_d + "multistatus",
                new XAttribute(XNamespace.Xmlns + "d", s_d.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "cal", s_c.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "cs", s_cs.NamespaceName),
                content).ToString(),
            Encoding.UTF8, "application/xml"),
    };

    [GeneratedRegex("<d:sync-token>(?<token>[^<]*)</d:sync-token>", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex SyncTokenElement();

    [GeneratedRegex("<d:href>(?<href>[^<]*)</d:href>", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex HrefElement();

    private const int RegexTimeoutMs = 1000;
}

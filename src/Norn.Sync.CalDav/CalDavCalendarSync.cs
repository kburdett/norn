using System.Net;
using System.Xml.Linq;
using Norn.Sync.CalDav.Dav;

namespace Norn.Sync.CalDav;

/// <summary>A calendar object resource and its ETag.</summary>
public sealed record CalDavMember(Uri Url, string ETag);

/// <summary>A calendar object resource's content.</summary>
public sealed record CalDavObject(Uri Url, string ETag, string CalendarData);

/// <summary>What changed in a collection since a sync token (RFC 6578).</summary>
/// <param name="SyncToken">The token to store for next time.</param>
/// <param name="Changed">Members added or changed, with their current ETags.</param>
/// <param name="Deleted">Members removed.</param>
/// <param name="IsFullSync">True if this lists every member (no token, or the old one had expired).</param>
public sealed record CalDavChanges(string SyncToken, IReadOnlyList<CalDavMember> Changed, IReadOnlyList<Uri> Deleted, bool IsFullSync);

/// <summary>A collection's change markers, read cheaply before deciding how much to fetch.</summary>
public sealed record CalDavCollectionState(string? SyncToken, string? CTag);

/// <summary>The CalDAV reports a pull needs (design: "Muninn: sync engine", Pull).</summary>
public static class CalDavCalendarSync
{
    /// <summary>calendar-multiget batch size: large enough to be quick, small enough for any server.</summary>
    public const int MultigetBatchSize = 50;

    private const int MaxTruncatedRounds = 100;

    private static readonly string s_stateQuery = DavXml.Propfind(DavNames.SyncToken, DavNames.GetCTag);

    /// <summary>
    /// Changes since <paramref name="syncToken"/>, or every member if it is null. An expired
    /// token (RFC 6578 3.2, <c>valid-sync-token</c>) restarts as a full sync, and truncated
    /// results (507 on the collection) are followed up until complete.
    /// </summary>
    public static async Task<CalDavChanges> SyncCollectionAsync(
        CalDavClient client, Uri collectionUrl, string? syncToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(collectionUrl);

        bool isFullSync = syncToken is null;
        string? token = syncToken;
        Dictionary<string, CalDavMember> changed = new(StringComparer.Ordinal);
        Dictionary<string, Uri> deleted = new(StringComparer.Ordinal);

        for (int round = 0; round < MaxTruncatedRounds; round++)
        {
            DavResult result = await client.ReportAsync(collectionUrl, depth: 0, SyncCollectionBody(token), cancellationToken).ConfigureAwait(false);

            if (token is not null && result.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict
                && DavXml.IsErrorCondition(result.Body, DavNames.ValidSyncToken))
            {
                // The server no longer recognises our token: start again from nothing.
                token = null;
                isFullSync = true;
                changed.Clear();
                deleted.Clear();
                continue;
            }
            EnsureMultiStatus(result, "asking for changes");

            DavMultiStatus multiStatus = DavXml.ParseMultiStatus(result.Body, result.Url);
            bool truncated = false;
            foreach (DavResponse response in multiStatus.Responses)
            {
                if (SamePath(response.Url, collectionUrl))
                {
                    truncated |= response.Status == 507;
                    continue;
                }

                string key = response.Url.AbsolutePath;
                if (response.Status == 404)
                {
                    changed.Remove(key);
                    deleted[key] = response.Url;
                }
                else if (ETagOf(response) is { } etag)
                {
                    deleted.Remove(key);
                    changed[key] = new CalDavMember(response.Url, etag);
                }
            }

            token = multiStatus.SyncToken
                ?? throw new CalDavException($"The server's change list had no sync token ({collectionUrl}).");
            if (!truncated) return new CalDavChanges(token, [.. changed.Values], [.. deleted.Values], isFullSync);
        }

        throw new CalDavException($"The server kept truncating the change list for {collectionUrl}; gave up after {MaxTruncatedRounds} rounds.");
    }

    /// <summary>The collection's current sync token and ctag, without listing its members.</summary>
    public static async Task<CalDavCollectionState> GetStateAsync(
        CalDavClient client, Uri collectionUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        DavResult result = await client.PropfindAsync(collectionUrl, depth: 0, s_stateQuery, cancellationToken).ConfigureAwait(false);
        EnsureMultiStatus(result, "reading the list's state");
        IReadOnlyList<DavResponse> responses = DavXml.ParseMultiStatus(result.Body, result.Url).Responses;
        DavResponse? response = responses.Count > 0 ? responses[0] : null;
        return new CalDavCollectionState(
            NonEmpty(response?[DavNames.SyncToken]?.Value),
            NonEmpty(response?[DavNames.GetCTag]?.Value));
    }

    /// <summary>Every member and its ETag (calendar-query), for servers without sync-collection.</summary>
    public static async Task<IReadOnlyList<CalDavMember>> ListMembersAsync(
        CalDavClient client, Uri collectionUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        DavResult result = await client.ReportAsync(collectionUrl, depth: 1, s_calendarQueryBody, cancellationToken).ConfigureAwait(false);
        EnsureMultiStatus(result, "listing the tasks");
        return DavXml.ParseMultiStatus(result.Body, result.Url).Responses
            .Where(r => !SamePath(r.Url, collectionUrl))
            .Select(r => ETagOf(r) is { } etag ? new CalDavMember(r.Url, etag) : null)
            .OfType<CalDavMember>()
            .ToList();
    }

    /// <summary>
    /// Fetches members in batches (calendar-multiget). Members the server no longer has are
    /// returned in <c>Missing</c>: they were deleted after being listed.
    /// </summary>
    public static async Task<(IReadOnlyList<CalDavObject> Found, IReadOnlyList<Uri> Missing)> MultigetAsync(
        CalDavClient client, Uri collectionUrl, IReadOnlyCollection<Uri> members, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(members);
        List<CalDavObject> found = new();
        List<Uri> missing = new();

        foreach (Uri[] batch in members.Chunk(MultigetBatchSize))
        {
            DavResult result = await client.ReportAsync(collectionUrl, depth: 1, MultigetBody(batch), cancellationToken).ConfigureAwait(false);
            EnsureMultiStatus(result, "downloading tasks");

            HashSet<string> returned = new(StringComparer.Ordinal);
            foreach (DavResponse response in DavXml.ParseMultiStatus(result.Body, result.Url).Responses)
            {
                returned.Add(response.Url.AbsolutePath);
                string? data = RestoreCrlf(response[DavNames.CalendarData]?.Value);
                if (response.Status == 404 || data is null || ETagOf(response) is not { } etag)
                {
                    missing.Add(response.Url);
                    continue;
                }
                found.Add(new CalDavObject(response.Url, etag, data));
            }
            // A server may leave out members it no longer has instead of returning 404.
            missing.AddRange(batch.Where(m => !returned.Contains(m.AbsolutePath)));
        }
        return (found, missing);
    }

    private static string SyncCollectionBody(string? token) =>
        """<?xml version="1.0" encoding="utf-8"?>"""
        + new XElement(DavNames.Dav + "sync-collection",
                new XAttribute(XNamespace.Xmlns + "d", DavNames.Dav.NamespaceName),
                new XElement(DavNames.SyncToken, token ?? ""),
                new XElement(DavNames.Dav + "sync-level", "1"),
                new XElement(DavNames.Dav + "prop", new XElement(DavNames.GetETag)))
            .ToString(SaveOptions.DisableFormatting);

    private static readonly string s_calendarQueryBody =
        """<?xml version="1.0" encoding="utf-8"?>"""
        + new XElement(DavNames.CalDav + "calendar-query",
                new XAttribute(XNamespace.Xmlns + "d", DavNames.Dav.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "c", DavNames.CalDav.NamespaceName),
                new XElement(DavNames.Dav + "prop", new XElement(DavNames.GetETag)),
                new XElement(DavNames.CalDav + "filter",
                    new XElement(DavNames.CalDav + "comp-filter", new XAttribute("name", "VCALENDAR"))))
            .ToString(SaveOptions.DisableFormatting);

    private static string MultigetBody(IEnumerable<Uri> members) =>
        """<?xml version="1.0" encoding="utf-8"?>"""
        + new XElement(DavNames.CalDav + "calendar-multiget",
                new XAttribute(XNamespace.Xmlns + "d", DavNames.Dav.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "c", DavNames.CalDav.NamespaceName),
                new XElement(DavNames.Dav + "prop", new XElement(DavNames.GetETag), new XElement(DavNames.CalendarData)),
                members.Select(m => new XElement(DavNames.Href, m.AbsolutePath)))
            .ToString(SaveOptions.DisableFormatting);

    /// <summary>
    /// iCalendar lines end in CRLF (RFC 5545 3.1), but XML parsers turn CRLF into LF (XML 1.0
    /// 2.11), so calendar-data loses its CRs in transit. Put them back, so the stored text is
    /// what the server holds.
    /// </summary>
    private static string? RestoreCrlf(string? data) =>
        data?.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

    private static string? ETagOf(DavResponse response) => NonEmpty(response[DavNames.GetETag]?.Value);

    private static bool SamePath(Uri a, Uri b) =>
        string.Equals(a.AbsolutePath.TrimEnd('/'), b.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);

    private static void EnsureMultiStatus(DavResult result, string action)
    {
        if (result.StatusCode == HttpStatusCode.MultiStatus) return;
        string hint = result.StatusCode == HttpStatusCode.Unauthorized ? " Check the user name and password." : "";
        throw new CalDavException($"The server returned {(int)result.StatusCode} {result.StatusCode} while {action} ({result.Url}).{hint}", result.StatusCode);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

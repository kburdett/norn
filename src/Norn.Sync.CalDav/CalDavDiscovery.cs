using System.Net;
using System.Xml.Linq;
using Norn.Sync.CalDav.Dav;

namespace Norn.Sync.CalDav;

/// <summary>A CalDAV collection (a task list or calendar) in the user's calendar home.</summary>
/// <param name="Url">The collection URL.</param>
/// <param name="DisplayName">The name shown to the user, if the server provides one.</param>
/// <param name="Color">The Apple <c>calendar-color</c> (e.g. <c>#0082C9FF</c>), if set.</param>
/// <param name="SupportsTasks">The collection accepts VTODO.</param>
/// <param name="SupportsEvents">The collection accepts VEVENT.</param>
/// <param name="SyncToken">The RFC 6578 sync token, if the server supports sync-collection.</param>
/// <param name="CTag">The calendarserver.org ctag, if provided.</param>
/// <param name="IsReadOnly">The user can't write to the collection (e.g. a read-only share).</param>
public sealed record CalDavCalendar(
    Uri Url,
    string? DisplayName,
    string? Color,
    bool SupportsTasks,
    bool SupportsEvents,
    string? SyncToken,
    string? CTag,
    bool IsReadOnly);

/// <summary>What discovery found for an account.</summary>
public sealed record CalDavDiscoveryResult(Uri PrincipalUrl, Uri CalendarHomeUrl, IReadOnlyList<CalDavCalendar> Calendars);

/// <summary>
/// Finds the user's principal, calendar home and collections (RFC 6764, RFC 4791 section 6.2).
/// </summary>
public static class CalDavDiscovery
{
    private static readonly string s_principalQuery = DavXml.Propfind(DavNames.CurrentUserPrincipal);
    private static readonly string s_homeQuery = DavXml.Propfind(DavNames.CalendarHomeSet);
    private static readonly string s_calendarsQuery = DavXml.Propfind(
        DavNames.ResourceType,
        DavNames.DisplayName,
        DavNames.SupportedCalendarComponentSet,
        DavNames.CurrentUserPrivilegeSet,
        DavNames.SyncToken,
        DavNames.GetCTag,
        DavNames.CalendarColor);

    /// <exception cref="CalDavException">Discovery failed; the message says why.</exception>
    public static async Task<CalDavDiscoveryResult> DiscoverAsync(CalDavClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        Uri principal = await FindPrincipalAsync(client, cancellationToken).ConfigureAwait(false);
        Uri home = await FindCalendarHomeAsync(client, principal, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CalDavCalendar> calendars = await ListCalendarsAsync(client, home, cancellationToken).ConfigureAwait(false);
        return new CalDavDiscoveryResult(principal, home, calendars);
    }

    /// <summary>
    /// Asks for <c>current-user-principal</c>, first at <c>/.well-known/caldav</c> (RFC 6764),
    /// then at the URL as given.
    /// </summary>
    private static async Task<Uri> FindPrincipalAsync(CalDavClient client, CancellationToken cancellationToken)
    {
        IEnumerable<Uri> candidates = new[] { new Uri(client.ServerUrl, "/.well-known/caldav"), client.ServerUrl }.Distinct();
        List<string> tried = new();
        foreach (Uri candidate in candidates)
        {
            DavResult result = await client.PropfindAsync(candidate, depth: 0, s_principalQuery, cancellationToken).ConfigureAwait(false);
            if (result.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (result.SentCredentials) throw AuthenticationFailed(client, result.StatusCode);
                tried.Add($"{client.Redacted(candidate)}: redirected to another server ({CalDavClient.Origin(result.Url)}), which asked to log in. "
                    + "Norn only sends your password to the server you entered; if that server is right, enter it as the server URL.");
                continue;
            }
            if (result.StatusCode != HttpStatusCode.MultiStatus)
            {
                tried.Add($"{client.Redacted(candidate)}: {(int)result.StatusCode} {result.StatusCode}");
                continue;
            }

            Uri? principal;
            try
            {
                principal = DavXml.ParseMultiStatus(result.Body, result.Url).Responses
                    .Select(r => DavXml.HrefIn(r[DavNames.CurrentUserPrincipal], result.Url))
                    .FirstOrDefault(u => u is not null);
            }
            catch (FormatException)
            {
                tried.Add($"{client.Redacted(candidate)}: a response Norn couldn't read");
                continue;
            }
            if (principal is not null) return principal;
            tried.Add($"{client.Redacted(candidate)}: no current-user-principal in the response");
        }

        throw new CalDavException(
            $"Couldn't find a CalDAV account at {client.Redacted(client.ServerUrl)}. Tried:{Environment.NewLine}  "
            + string.Join(Environment.NewLine + "  ", tried));
    }

    private static async Task<Uri> FindCalendarHomeAsync(CalDavClient client, Uri principal, CancellationToken cancellationToken)
    {
        DavResult result = await client.PropfindAsync(principal, depth: 0, s_homeQuery, cancellationToken).ConfigureAwait(false);
        EnsureMultiStatus(client, result, "reading the calendar home");
        return result.ParseMultiStatus().Responses
            .Select(r => DavXml.HrefIn(r[DavNames.CalendarHomeSet], result.Url))
            .FirstOrDefault(u => u is not null)
            ?? throw new CalDavException($"The server didn't say where the calendars are (no calendar-home-set on {client.Redacted(principal)}).");
    }

    /// <summary>
    /// Every collection in a calendar home already known from discovery, each with its sync token
    /// and ctag: one request that says which lists have changed.
    /// </summary>
    /// <exception cref="CalDavException">The home couldn't be listed; the message says why.</exception>
    public static async Task<IReadOnlyList<CalDavCalendar>> ListCalendarsAsync(CalDavClient client, Uri home, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(home);
        DavResult result = await client.PropfindAsync(home, depth: 1, s_calendarsQuery, cancellationToken).ConfigureAwait(false);
        EnsureMultiStatus(client, result, "listing calendars");

        return result.ParseMultiStatus().Responses
            .Where(r => r[DavNames.ResourceType]?.Element(DavNames.Calendar) is not null)
            .Select(ToCalendar)
            .OrderBy(c => c.DisplayName ?? c.Url.AbsolutePath, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static CalDavCalendar ToCalendar(DavResponse response)
    {
        // No supported-calendar-component-set means the collection accepts any component (RFC 4791 5.2.3).
        HashSet<string>? components = response[DavNames.SupportedCalendarComponentSet]?
            .Elements(DavNames.Comp)
            .Select(c => (string?)c.Attribute("name"))
            .OfType<string>()
            .Select(n => n.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

        return new CalDavCalendar(
            Url: response.Url,
            DisplayName: NonEmpty(response[DavNames.DisplayName]?.Value),
            Color: NonEmpty(response[DavNames.CalendarColor]?.Value),
            SupportsTasks: components?.Contains("VTODO") ?? true,
            SupportsEvents: components?.Contains("VEVENT") ?? true,
            SyncToken: NonEmpty(response[DavNames.SyncToken]?.Value),
            CTag: NonEmpty(response[DavNames.GetCTag]?.Value),
            IsReadOnly: IsReadOnly(response[DavNames.CurrentUserPrivilegeSet]));
    }

    /// <summary>Read-only if the server lists the user's privileges and none of them allows writing.</summary>
    private static bool IsReadOnly(XElement? privilegeSet)
    {
        if (privilegeSet is null) return false;
        XName[] writePrivileges = new[] { DavNames.Dav + "write", DavNames.Dav + "write-content", DavNames.Dav + "all" };
        return !privilegeSet.Elements(DavNames.Privilege)
            .SelectMany(p => p.Elements())
            .Any(p => writePrivileges.Contains(p.Name));
    }

    private static void EnsureMultiStatus(CalDavClient client, DavResult result, string action)
    {
        if (result.StatusCode == HttpStatusCode.Unauthorized && result.SentCredentials)
            throw AuthenticationFailed(client, result.StatusCode);
        if (result.StatusCode != HttpStatusCode.MultiStatus)
            throw result.UnexpectedStatus(action);
    }

    private static CalDavException AuthenticationFailed(CalDavClient client, HttpStatusCode status) =>
        new($"Login failed at {CalDavClient.Origin(client.ServerUrl)}. "
            + "Check the user name and password. For Nextcloud with two-factor login, use an app password.", status);

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

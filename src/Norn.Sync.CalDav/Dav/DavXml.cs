using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Norn.Sync.CalDav.Dav;

/// <summary>XML names used by WebDAV (RFC 4918), CalDAV (RFC 4791) and common extensions.</summary>
internal static class DavNames
{
    public static readonly XNamespace Dav = "DAV:";
    public static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    public static readonly XNamespace CalendarServer = "http://calendarserver.org/ns/";
    public static readonly XNamespace AppleIcal = "http://apple.com/ns/ical/";

    public static readonly XName Href = Dav + "href";
    public static readonly XName CurrentUserPrincipal = Dav + "current-user-principal";
    public static readonly XName ResourceType = Dav + "resourcetype";
    public static readonly XName DisplayName = Dav + "displayname";
    public static readonly XName SyncToken = Dav + "sync-token";
    public static readonly XName CurrentUserPrivilegeSet = Dav + "current-user-privilege-set";
    public static readonly XName Privilege = Dav + "privilege";
    public static readonly XName CalendarHomeSet = CalDav + "calendar-home-set";
    public static readonly XName Calendar = CalDav + "calendar";
    public static readonly XName SupportedCalendarComponentSet = CalDav + "supported-calendar-component-set";
    public static readonly XName Comp = CalDav + "comp";
    public static readonly XName GetCTag = CalendarServer + "getctag";
    public static readonly XName CalendarColor = AppleIcal + "calendar-color";
    public static readonly XName GetETag = Dav + "getetag";
    public static readonly XName CalendarData = CalDav + "calendar-data";
    public static readonly XName ValidSyncToken = Dav + "valid-sync-token";

    /// <summary>
    /// When a list was put in Nextcloud's trash. Asked for along with <see cref="ResourceType"/>,
    /// because only then does Nextcloud say there that the list isn't a calendar anymore. Norn
    /// doesn't read it, and other servers answer that they don't have it.
    /// </summary>
    public static readonly XName DeletedAt = XNamespace.Get("http://nextcloud.com/ns") + "deleted-at";

    public static readonly XName MaxResourceSize = CalDav + "max-resource-size";
}

/// <summary>A parsed 207 Multi-Status body.</summary>
/// <param name="Responses">One entry per <c>DAV:response</c>.</param>
/// <param name="SyncToken">The new token, for a sync-collection report (RFC 6578).</param>
internal sealed record DavMultiStatus(IReadOnlyList<DavResponse> Responses, string? SyncToken);

/// <summary>One <c>DAV:response</c> from a multistatus: the resource and its found properties.</summary>
/// <param name="Url">The resource, resolved against the request URL.</param>
/// <param name="Properties">Properties returned with a 2xx propstat status.</param>
/// <param name="Status">The response-level status, if any (e.g. 404 for a deleted resource).</param>
internal sealed record DavResponse(Uri Url, IReadOnlyDictionary<XName, XElement> Properties, int? Status)
{
    public XElement? this[XName name] => Properties.GetValueOrDefault(name);
}

internal static class DavXml
{
    /// <summary>A PROPFIND request body asking for <paramref name="properties"/>.</summary>
    public static string Propfind(params XName[] properties) =>
        """<?xml version="1.0" encoding="utf-8"?>"""
        + new XElement(DavNames.Dav + "propfind",
                new XAttribute(XNamespace.Xmlns + "d", DavNames.Dav.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "c", DavNames.CalDav.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "cs", DavNames.CalendarServer.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "ic", DavNames.AppleIcal.NamespaceName),
                new XElement(DavNames.Dav + "prop", properties.Select(p => new XElement(p))))
            .ToString(SaveOptions.DisableFormatting);

    /// <summary>A PROPPATCH request body setting <paramref name="properties"/>.</summary>
    public static string Proppatch(IEnumerable<XElement> properties) => Set(DavNames.Dav + "propertyupdate", properties);

    /// <summary>A MKCALENDAR request body making a collection with <paramref name="properties"/>.</summary>
    public static string MakeCalendar(IEnumerable<XElement> properties) => Set(DavNames.CalDav + "mkcalendar", properties);

    private static string Set(XName root, IEnumerable<XElement> properties) =>
        """<?xml version="1.0" encoding="utf-8"?>"""
        + new XElement(root,
                new XAttribute(XNamespace.Xmlns + "d", DavNames.Dav.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "c", DavNames.CalDav.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "ic", DavNames.AppleIcal.NamespaceName),
                new XElement(DavNames.Dav + "set", new XElement(DavNames.Dav + "prop", properties)))
            .ToString(SaveOptions.DisableFormatting);

    /// <summary>Parses a 207 Multi-Status body. DTDs are refused (no entity expansion).</summary>
    /// <exception cref="FormatException">The body is not a WebDAV multistatus document.</exception>
    public static DavMultiStatus ParseMultiStatus(string xml, Uri requestUrl)
    {
        XDocument document = Load(xml);
        if (document.Root?.Name != DavNames.Dav + "multistatus")
            throw new FormatException("The server's response is not a WebDAV multistatus document.");

        List<DavResponse> responses = new();
        foreach (XElement response in document.Root.Elements(DavNames.Dav + "response"))
        {
            string? href = response.Element(DavNames.Href)?.Value.Trim();
            if (string.IsNullOrEmpty(href)) continue;

            Dictionary<XName, XElement> properties = new();
            foreach (XElement propstat in response.Elements(DavNames.Dav + "propstat"))
            {
                if (ParseStatus(propstat.Element(DavNames.Dav + "status")?.Value) is not (>= 200 and < 300)) continue;
                foreach (XElement prop in propstat.Element(DavNames.Dav + "prop")?.Elements() ?? [])
                    properties[prop.Name] = prop;
            }
            responses.Add(new DavResponse(
                new Uri(requestUrl, href),
                properties,
                ParseStatus(response.Element(DavNames.Dav + "status")?.Value)));
        }
        string? syncToken = document.Root.Element(DavNames.SyncToken)?.Value.Trim();
        return new DavMultiStatus(responses, string.IsNullOrEmpty(syncToken) ? null : syncToken);
    }

    /// <summary>True if <paramref name="xml"/> is a <c>DAV:error</c> body containing <paramref name="condition"/>.</summary>
    public static bool IsErrorCondition(string xml, XName condition)
    {
        if (string.IsNullOrWhiteSpace(xml)) return false;
        try
        {
            XElement? root = Load(xml).Root;
            return root?.Name == DavNames.Dav + "error" && root.Element(condition) is not null;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static XDocument Load(string xml)
    {
        try
        {
            XmlReaderSettings settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using XmlReader reader = XmlReader.Create(new StringReader(xml), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FormatException("The server's response is not valid XML.", ex);
        }
    }

    /// <summary>The first <c>DAV:href</c> inside <paramref name="property"/>, resolved against <paramref name="baseUrl"/>.</summary>
    public static Uri? HrefIn(XElement? property, Uri baseUrl)
    {
        string? href = property?.Element(DavNames.Href)?.Value.Trim();
        return string.IsNullOrEmpty(href) ? null : new Uri(baseUrl, href);
    }

    /// <summary>Parses an HTTP status line such as <c>HTTP/1.1 200 OK</c>.</summary>
    private static int? ParseStatus(string? statusLine)
    {
        string[]? parts = statusLine?.Trim().Split(' ', 3);
        return parts is { Length: >= 2 } && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int code)
            ? code
            : null;
    }
}

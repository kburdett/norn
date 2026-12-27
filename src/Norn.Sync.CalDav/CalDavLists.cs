using System.Net;
using System.Xml.Linq;
using Norn.Data;
using Norn.Sync.CalDav.Dav;

namespace Norn.Sync.CalDav;

/// <summary>
/// Making, changing and deleting task lists on the server (design: "Managing lists"). Unlike changes
/// to tasks these aren't kept for later: they work now, or fail with a message, and Norn's own copy
/// changes only once the server's has.
/// </summary>
public static class CalDavLists
{
    /// <summary>Makes a list for tasks in the account's calendar home (MKCALENDAR, RFC 4791 5.3.1).</summary>
    /// <param name="color">Such as <c>#1E88E5</c>.</param>
    /// <returns>Its ID; null if the server made it but couldn't be asked about it, so it arrives with the next sync.</returns>
    /// <exception cref="CalDavException">The server didn't make it.</exception>
    public static async Task<long?> CreateAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, string name, string color, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Uri home = await store.RunAsync(s => s.GetCalendarHomeUrl(account.Id), cancellationToken).ConfigureAwait(false)
            ?? (await CalDavDiscovery.DiscoverAsync(client, cancellationToken).ConfigureAwait(false)).CalendarHomeUrl;
        string folder = Guid.NewGuid().ToString("D"); // not the name: that can change, and every server takes this
        Uri url = new(home.AbsoluteUri.EndsWith('/') ? home : new Uri(home.AbsoluteUri + "/"), folder + "/");
        string body = DavXml.MakeCalendar([
            new XElement(DavNames.DisplayName, name.Trim()),
            new XElement(DavNames.CalendarColor, color),
            new XElement(DavNames.SupportedCalendarComponentSet, new XElement(DavNames.Comp, new XAttribute("name", "VTODO"))),
        ]);
        DavResult made = await client.MakeCalendarAsync(url, body, cancellationToken).ConfigureAwait(false);
        made.EnsureDone("making the list");

        // Stored as the server lists it: it may write the address differently.
        try
        {
            IReadOnlyList<CalDavCalendar> lists = await CalDavDiscovery.ListCalendarsAsync(client, home, cancellationToken).ConfigureAwait(false);
            return await store.RunAsync(s =>
            {
                CalDavAccounts.RememberLists(s, account.Id, lists);
                return s.GetCalendars(account.Id).FirstOrDefault(l => l.Href.TrimEnd('/').EndsWith("/" + folder, StringComparison.Ordinal))?.Id;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (CalDavException)
        {
            return null;
        }
    }

    /// <summary>Changes a list's name and color (PROPPATCH, RFC 4918 9.2). What stays the same isn't sent.</summary>
    /// <param name="color">The new color; null to leave it.</param>
    /// <exception cref="CalDavException">The server didn't take the change.</exception>
    public static async Task UpdateAsync(
        CalDavClient client, StoreWriter store, StoredCalendar list, string name, string? color, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(list);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();

        List<XElement> properties = [];
        if (name != list.DisplayName) properties.Add(new XElement(DavNames.DisplayName, name));
        if (color is not null && color != list.Color) properties.Add(new XElement(DavNames.CalendarColor, color));
        if (properties.Count == 0) return;

        DavResult result = await client.ProppatchAsync(
            CalDavAccounts.UrlOf(client, list), DavXml.Proppatch(properties), cancellationToken).ConfigureAwait(false);
        DavMultiStatus answer = result.ReadMultiStatus("changing the list");
        foreach (XElement property in properties)
        {
            if (!answer.Responses.Any(r => r[property.Name] is not null))
                throw new CalDavException($"The server didn't take the new {(property.Name == DavNames.DisplayName ? "name" : "color")}.");
        }
        await store.RunAsync(s => s.UpsertCollection(list.AccountId, list.Href, name, color ?? list.Color,
            list.SupportsTasks, list.SupportsEvents, list.IsReadOnly), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a list and its tasks, for good. The account is synced first, so that nothing goes that
    /// the user didn't know of: the list stays if it turns out to have more tasks than they were
    /// told, calendar events (which Norn doesn't show), or changes the server doesn't have.
    /// </summary>
    /// <param name="knownTasks">How many tasks the user agreed to delete.</param>
    /// <exception cref="CalDavException">It wasn't deleted; the message says why.</exception>
    public static async Task DeleteAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, long listId, int knownTasks,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(account);

        AccountSyncReport synced = await CalDavAccounts.SyncAsync(
            client, store, account, new SyncOptions(Rediscover: true, RetryFailedNow: true), clock, cancellationToken).ConfigureAwait(false);
        (StoredCalendar? list, ListContents contents) = await store.RunAsync(
            s => (s.GetCalendars(account.Id).FirstOrDefault(l => l.Id == listId), s.GetListContents(listId)), cancellationToken).ConfigureAwait(false);
        if (list is null) return; // the sync found it gone
        if (synced.Lists.FirstOrDefault(l => l.Id == listId)?.Error is { } error)
            throw new CalDavException($"Norn couldn't sync it first, to be sure nothing is lost. {error}");
        if (contents.Unsent > 0)
            throw new CalDavException("It has changes that aren't on the server, such as a conflict. Resolve those first, or move the tasks to another list.");
        if (contents.Others > 0)
        {
            throw new CalDavException("It's also a calendar, with events that Norn doesn't show and that would be deleted too. "
                + "Delete it in your calendar app if that's what you want.");
        }
        if (contents.Tasks > knownTasks)
            throw new CalDavException("It has new tasks from another device. Look at them, then delete it again.");

        DavResult result = await client.DeleteCollectionAsync(CalDavAccounts.UrlOf(client, list), cancellationToken).ConfigureAwait(false);
        if (result.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone)) result.EnsureDone("deleting the list");
        // A task added here in the meantime keeps it, and the next sync says so.
        await store.RunAsync(s => s.RemoveGoneList(listId), cancellationToken).ConfigureAwait(false);
    }
}

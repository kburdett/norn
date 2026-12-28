using System.Globalization;
using Norn.Data;

namespace Norn.Sync.CalDav;

/// <summary>How a pull found out what changed.</summary>
public enum PullMethod
{
    /// <summary>sync-collection from a stored token: only what changed was listed.</summary>
    Incremental,

    /// <summary>sync-collection without a usable token: every member was listed.</summary>
    FullSync,

    /// <summary>The sync token hadn't changed, so nothing was listed.</summary>
    TokenUnchanged,

    /// <summary>No sync-collection support, and the ctag hadn't changed, so nothing was listed.</summary>
    CTagUnchanged,

    /// <summary>No sync-collection support: every ETag was listed and compared.</summary>
    ETagListing,
}

/// <summary>The outcome of pulling one collection.</summary>
public sealed record PullReport(PullMethod Method, int Listed, int Downloaded, PullApplied Applied)
{
    /// <summary>
    /// The sync in words, for the history: "1 sent, 2 updated (Incremental)". Null if nothing
    /// happened: the history leaves those out, or the rare sync that did something would be lost.
    /// </summary>
    /// <param name="sent">What was pushed just before; null if nothing was.</param>
    internal string? Describe(PushReport? sent)
    {
        List<string> parts = [];
        Add(sent?.Pushed, "sent");
        Add(sent?.Merged, "merged");
        Add(sent?.Conflicts, "in conflict");
        Add(sent?.Failed, "not sent");
        Add(Applied.Added, "added");
        Add(Applied.Updated, "updated");
        Add(Applied.Deleted, "deleted");
        Add(Applied.SkippedLocalChanges, "kept as changed here");
        Add(Applied.ParseErrors, "unreadable");
        return parts.Count == 0 ? null : $"{string.Join(", ", parts)} ({Method})";

        void Add(int? count, string what)
        {
            if (count > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{count} {what}"));
        }
    }
}

/// <summary>
/// Pulls one CalDAV collection into the local store (design: "Muninn: sync engine", Pull):
/// find what changed (sync-collection, else ctag and ETag listing), download it in batches,
/// and store it with the new sync state in one transaction.
/// </summary>
public static class CalDavPuller
{
    /// <param name="fromHome">
    /// The collection's state as the calendar home listed it, if it did: saves asking the
    /// collection itself. It may be older than a change made since; the next pull finds that.
    /// </param>
    /// <param name="sent">What this sync pushed to the collection first, for the history.</param>
    /// <exception cref="CalDavException">The pull failed; the message says why.</exception>
    public static async Task<PullReport> PullAsync(
        CalDavClient client, StoreWriter store, StoredCalendar calendar, Uri calendarUrl,
        TimeProvider? clock = null, CalDavCollectionState? fromHome = null, PushReport? sent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(calendarUrl);

        DateTimeOffset started = (clock ?? TimeProvider.System).GetUtcNow();
        try
        {
            PullReport report = await PullCoreAsync(client, store, calendar, calendarUrl, fromHome, cancellationToken).ConfigureAwait(false);
            if (report.Describe(sent) is { } detail)
                await store.RunAsync(s => s.LogSync(calendar.Id, started, "ok", detail), cancellationToken).ConfigureAwait(false);
            return report;
        }
        catch (CalDavException ex)
        {
            await store.RunAsync(s => s.LogSync(calendar.Id, started, "error", ex.Message), cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<PullReport> PullCoreAsync(
        CalDavClient client, StoreWriter store, StoredCalendar calendar, Uri calendarUrl, CalDavCollectionState? fromHome, CancellationToken cancellationToken)
    {
        CalDavCollectionState state = fromHome is not null && CanRelyOn(fromHome, calendar)
            ? fromHome
            : await CalDavCalendarSync.GetStateAsync(client, calendarUrl, cancellationToken).ConfigureAwait(false);

        // The property is the token sync-collection would return now (RFC 6578 section 4), so if
        // it's the one Norn has, there's nothing to ask for.
        if (state.SyncToken is not null && state.SyncToken == calendar.SyncToken)
            return await UnchangedAsync(store, calendar, state, PullMethod.TokenUnchanged, cancellationToken).ConfigureAwait(false);
        if (state.SyncToken is null && state.CTag is not null && state.CTag == calendar.CTag)
            return await UnchangedAsync(store, calendar, state, PullMethod.CTagUnchanged, cancellationToken).ConfigureAwait(false);

        IReadOnlyDictionary<string, ItemState> known = await store.RunAsync(s => s.GetItemStates(calendar.Id), cancellationToken).ConfigureAwait(false);
        if (state.SyncToken is not null)
        {
            CalDavChanges changes = await CalDavCalendarSync.SyncCollectionAsync(
                client, calendarUrl, calendar.SyncToken, cancellationToken).ConfigureAwait(false);

            // "Nothing since your token", though the list's token isn't that one: the server may be
            // behind Norn, having been restored from a backup. SabreDAV and Stalwart say so until
            // they've caught up, with Norn's token or (Nextcloud) their own, and what happened
            // meanwhile would be missed. List everything.
            if (changes is { IsFullSync: false, Changed.Count: 0, Deleted.Count: 0 })
                changes = await CalDavCalendarSync.SyncCollectionAsync(client, calendarUrl, syncToken: null, cancellationToken).ConfigureAwait(false);

            // A full sync lists every member: anything Norn has that isn't listed was deleted.
            List<string> deleted = changes.Deleted.Select(u => u.AbsolutePath).ToList();
            if (changes.IsFullSync)
            {
                HashSet<string> listed = changes.Changed.Select(m => m.Url.AbsolutePath).ToHashSet(StringComparer.Ordinal);
                deleted.AddRange(known.Keys.Where(href => !listed.Contains(href)));
            }

            return await DownloadAndApplyAsync(
                client, store, calendar, calendarUrl, known, changes.Changed, deleted,
                new CollectionSyncState(changes.SyncToken, state.CTag),
                changes.IsFullSync ? PullMethod.FullSync : PullMethod.Incremental,
                cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<CalDavMember> members = await CalDavCalendarSync.ListMembersAsync(client, calendarUrl, cancellationToken).ConfigureAwait(false);
        HashSet<string> memberPaths = members.Select(m => m.Url.AbsolutePath).ToHashSet(StringComparer.Ordinal);
        List<string> gone = known.Keys.Where(href => !memberPaths.Contains(href)).ToList();
        return await DownloadAndApplyAsync(
            client, store, calendar, calendarUrl, known, members, gone,
            new CollectionSyncState(null, state.CTag), PullMethod.ETagListing, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A server may leave the sync token out of the home's listing though the collection has one.
    /// Taking that for "no sync-collection support" would list every task, so ask the collection.
    /// </summary>
    private static bool CanRelyOn(CalDavCollectionState fromHome, StoredCalendar calendar) =>
        fromHome.SyncToken is not null || (fromHome.CTag is not null && calendar is { SyncToken: null, CTag: not null });

    /// <summary>Nothing to download: records that the list was checked.</summary>
    private static async Task<PullReport> UnchangedAsync(
        StoreWriter store, StoredCalendar calendar, CalDavCollectionState state, PullMethod method, CancellationToken cancellationToken)
    {
        PullApplied nothing = await store.RunAsync(
            s => s.ApplyPull(calendar.Id, [], [], new CollectionSyncState(state.SyncToken, state.CTag)), cancellationToken).ConfigureAwait(false);
        return new PullReport(method, 0, 0, nothing);
    }

    private static async Task<PullReport> DownloadAndApplyAsync(
        CalDavClient client, StoreWriter store, StoredCalendar calendar, Uri calendarUrl,
        IReadOnlyDictionary<string, ItemState> known, IReadOnlyList<CalDavMember> listed, List<string> deleted,
        CollectionSyncState newState, PullMethod method, CancellationToken cancellationToken)
    {
        // Only download what Norn doesn't already have at that ETag.
        List<Uri> toFetch = listed
            .Where(m => !known.TryGetValue(m.Url.AbsolutePath, out ItemState? item) || item.ETag != m.ETag)
            .Select(m => m.Url)
            .ToList();

        (IReadOnlyList<CalDavObject> found, IReadOnlyList<Uri> missing) =
            await CalDavCalendarSync.MultigetAsync(client, calendarUrl, toFetch, cancellationToken).ConfigureAwait(false);
        deleted.AddRange(missing.Select(u => u.AbsolutePath));

        // Made (so parsed) before the store's turn, which edits wait for.
        List<ItemFromServer> changed = found.Select(o => new ItemFromServer(o.Url.AbsolutePath, o.ETag, o.CalendarData)).ToList();
        List<string> gone = deleted.Distinct(StringComparer.Ordinal).ToList();
        // Items changed here since `known` was read keep their local change: ApplyPull looks again.
        PullApplied applied = await store.RunAsync(s => s.ApplyPull(calendar.Id, changed, gone, newState), cancellationToken).ConfigureAwait(false);
        return new PullReport(method, listed.Count, found.Count, applied);
    }
}

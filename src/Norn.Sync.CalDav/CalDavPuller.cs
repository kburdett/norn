using Norn.Data;

namespace Norn.Sync.CalDav;

/// <summary>How a pull found out what changed.</summary>
public enum PullMethod
{
    /// <summary>sync-collection from a stored token: only what changed was listed.</summary>
    Incremental,

    /// <summary>sync-collection without a usable token: every member was listed.</summary>
    FullSync,

    /// <summary>The ctag hadn't changed, so nothing was listed.</summary>
    CTagUnchanged,

    /// <summary>No sync-collection support: every ETag was listed and compared.</summary>
    ETagListing,
}

/// <summary>The outcome of pulling one collection.</summary>
public sealed record PullReport(PullMethod Method, int Listed, int Downloaded, PullApplied Applied);

/// <summary>
/// Pulls one CalDAV collection into the local store (design: "Muninn: sync engine", Pull):
/// find what changed (sync-collection, else ctag and ETag listing), download it in batches,
/// and store it with the new sync state in one transaction.
/// </summary>
public static class CalDavPuller
{
    public static async Task<PullReport> PullAsync(
        CalDavClient client, StoreWriter store, StoredCalendar calendar, Uri calendarUrl,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(calendarUrl);

        DateTimeOffset started = (clock ?? TimeProvider.System).GetUtcNow();
        try
        {
            PullReport report = await PullCoreAsync(client, store, calendar, calendarUrl, cancellationToken).ConfigureAwait(false);
            await store.RunAsync(s => s.LogSync(calendar.Id, started, "ok",
                $"{report.Method}: listed {report.Listed}, downloaded {report.Downloaded}, "
                + $"added {report.Applied.Added}, updated {report.Applied.Updated}, deleted {report.Applied.Deleted}, "
                + $"kept local changes {report.Applied.SkippedLocalChanges}, parse errors {report.Applied.ParseErrors}"), cancellationToken).ConfigureAwait(false);
            return report;
        }
        catch (CalDavException ex)
        {
            await store.RunAsync(s => s.LogSync(calendar.Id, started, "error", ex.Message), cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<PullReport> PullCoreAsync(
        CalDavClient client, StoreWriter store, StoredCalendar calendar, Uri calendarUrl, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, ItemState> known = await store.RunAsync(s => s.GetItemStates(calendar.Id), cancellationToken).ConfigureAwait(false);

        CalDavCollectionState state = await CalDavCalendarSync.GetStateAsync(client, calendarUrl, cancellationToken).ConfigureAwait(false);
        if (state.SyncToken is not null)
        {
            CalDavChanges changes = await CalDavCalendarSync.SyncCollectionAsync(client, calendarUrl, calendar.SyncToken, cancellationToken).ConfigureAwait(false);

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

        if (state.CTag is not null && state.CTag == calendar.CTag)
        {
            PullApplied unchanged = await store.RunAsync(s => s.ApplyPull(calendar.Id, [], [], new CollectionSyncState(null, state.CTag)), cancellationToken).ConfigureAwait(false);
            return new PullReport(PullMethod.CTagUnchanged, 0, 0, unchanged);
        }

        IReadOnlyList<CalDavMember> members = await CalDavCalendarSync.ListMembersAsync(client, calendarUrl, cancellationToken).ConfigureAwait(false);
        HashSet<string> memberPaths = members.Select(m => m.Url.AbsolutePath).ToHashSet(StringComparer.Ordinal);
        List<string> gone = known.Keys.Where(href => !memberPaths.Contains(href)).ToList();
        return await DownloadAndApplyAsync(
            client, store, calendar, calendarUrl, known, members, gone,
            new CollectionSyncState(null, state.CTag), PullMethod.ETagListing, cancellationToken).ConfigureAwait(false);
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

        (IReadOnlyList<CalDavObject> found, IReadOnlyList<Uri> missing) = await CalDavCalendarSync.MultigetAsync(client, calendarUrl, toFetch, cancellationToken).ConfigureAwait(false);
        deleted.AddRange(missing.Select(u => u.AbsolutePath));

        // Items changed here since `known` was read keep their local change: ApplyPull looks again.
        PullApplied applied = await store.RunAsync(s => s.ApplyPull(
            calendar.Id,
            found.Select(o => new ItemFromServer(o.Url.AbsolutePath, o.ETag, o.CalendarData)).ToList(),
            deleted.Distinct(StringComparer.Ordinal).ToList(),
            newState), cancellationToken).ConfigureAwait(false);
        return new PullReport(method, listed.Count, found.Count, applied);
    }
}

using System.Net;
using Norn.Core.Ics;
using Norn.Data;
using Norn.Sync.CalDav.Dav;

namespace Norn.Sync.CalDav;

/// <summary>What pushing one collection's pending changes did.</summary>
/// <param name="Pushed">Changes the server accepted.</param>
/// <param name="Conflicts">Changes the server refused because its version had changed (or was gone).</param>
/// <param name="Failed">Changes that failed for another reason; they retry later.</param>
public sealed record PushReport(int Pushed, int Conflicts, int Failed)
{
    /// <summary>Of <see cref="Pushed"/>: edits the server had also changed, merged and then accepted.</summary>
    public int Merged { get; init; }

    /// <summary>Of <see cref="Merged"/>: merges where both sides changed a field, so a local version was kept aside.</summary>
    public int KeptAside { get; init; }
}

/// <summary>
/// Pushes a collection's outbox to the server (design: "Muninn: sync engine", Push). Every write
/// is conditional, so Norn never overwrites a version it hasn't seen: a new task is uploaded only
/// if nothing is there (If-None-Match: *), and an edit, delete or move only if the server still
/// has the version the change was based on (If-Match). When it doesn't, the item is marked as a
/// conflict with the server's copy kept beside the local one, for the three-way merge.
/// The store is only held between requests, so an item can change while it's being sent; what the
/// server has is then recorded, and the newer change stays pending for the next sync.
/// </summary>
public static class CalDavPusher
{
    public static async Task<PushReport> PushAsync(
        CalDavClient client, StoreWriter store, StoredCalendar calendar, Uri calendarUrl,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(calendar);
        ArgumentNullException.ThrowIfNull(calendarUrl);
        clock ??= TimeProvider.System;

        int pushed = 0, conflicts = 0, failed = 0, merged = 0, keptAside = 0;
        IReadOnlyList<OutboxEntry> pending = await store.RunAsync(s => s.GetPendingChanges(calendar.Id, clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);
        foreach (long id in pending.Select(e => e.Id))
        {
            // As it is now: it may have been edited, or undone, while the ones before it were sent.
            if (await store.RunAsync(s => s.GetPendingChange(calendar.Id, id, clock.GetUtcNow()), cancellationToken).ConfigureAwait(false) is not { } entry) continue;

            Outcome outcome;
            try
            {
                outcome = await PushOneAsync(client, store, calendarUrl, entry, clock, cancellationToken).ConfigureAwait(false);
            }
            catch (CalDavException ex)
            {
                outcome = Outcome.Failed(ex.Message);
            }

            switch (outcome.Kind)
            {
                case OutcomeKind.Pushed:
                    pushed++;
                    break;
                case OutcomeKind.Merged:
                    pushed++;
                    merged++;
                    break;
                case OutcomeKind.MergedKeptAside:
                    pushed++;
                    merged++;
                    keptAside++;
                    break;
                case OutcomeKind.Conflict:
                    conflicts++;
                    break;
                case OutcomeKind.Failed:
                    failed++;
                    await store.RunAsync(s => s.RecordPushFailure(entry, outcome.Error!, clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
                    break;
                case OutcomeKind.Superseded:
                    break; // the change that replaced it is pending, for the next sync
            }
        }
        return new PushReport(pushed, conflicts, failed) { Merged = merged, KeptAside = keptAside };
    }

    private static Task<Outcome> PushOneAsync(
        CalDavClient client, StoreWriter store, Uri calendarUrl, OutboxEntry entry, TimeProvider clock, CancellationToken cancellationToken) =>
        entry.Operation switch
        {
            OutboxOperation.Create => UploadAsync(client, store, calendarUrl, entry, ifMatch: null, clock, cancellationToken),
            OutboxOperation.Update update => UploadAsync(client, store, calendarUrl, entry, update.BaseETag, clock, cancellationToken),
            OutboxOperation.Delete delete => DeleteAsync(client, store, calendarUrl, entry, delete, cancellationToken),
            OutboxOperation.Move move => MoveAsync(client, store, calendarUrl, entry, move, cancellationToken),
        };

    private static async Task<Outcome> UploadAsync(
        CalDavClient client, StoreWriter store, Uri calendarUrl, OutboxEntry entry, string? ifMatch, TimeProvider clock,
        CancellationToken cancellationToken, bool merged = false)
    {
        Uri url = new(calendarUrl, entry.Href);
        DavResult result = await client.PutAsync(url, entry.RawIcs, ifMatch, cancellationToken).ConfigureAwait(false);
        if (IsSuccess(result.StatusCode))
        {
            await CompleteUploadAsync(client, store, calendarUrl, entry, url, result, cancellationToken).ConfigureAwait(false);
            return Outcome.Pushed;
        }
        if (IsTooBig(result)) return Outcome.Failed(TooBig);
        // Nothing there yet is what a new task expects: not found means the list itself.
        if (ifMatch is null && result.StatusCode == HttpStatusCode.NotFound) return Outcome.Failed("The list is no longer on the server.");
        if (result.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            // If-Match fails with 412 both when the task changed and when it's gone (RFC 7232
            // 3.1), so the server's current version decides what to report.
            (string? etag, string? serverIcs) = await CurrentVersionAsync(client, calendarUrl, url, cancellationToken).ConfigureAwait(false);

            // An edit the server also changed: merge the two (design: "Conflicts") and push the
            // result, once. If the server changes it yet again in between, the next sync merges again.
            if (ifMatch is not null && serverIcs is not null && etag is not null && !merged
                && Merge(entry, serverIcs, clock) is { } merge)
            {
                if (await store.RunAsync(s => s.ApplyMerge(entry, etag, serverIcs, merge), cancellationToken).ConfigureAwait(false) is not { } rebased)
                    return Outcome.Superseded;
                Outcome retried = await UploadAsync(client, store, calendarUrl, rebased, etag, clock, cancellationToken, merged: true).ConfigureAwait(false);
                return retried.Kind != OutcomeKind.Pushed ? retried
                    : merge.Conflicts.Count > 0 ? Outcome.MergedKeptAside : Outcome.Merged;
            }
            if (merged) return Outcome.Failed("The task changed on the server again while its edit was being merged; it will be merged again on the next sync.");

            string why = ifMatch is null
                ? "a task already exists at this address on the server"
                : serverIcs is null ? "the task was deleted on the server" : "the task was changed on the server";
            return await MarkConflictAsync(store, entry, etag, serverIcs, why).ConfigureAwait(false);
        }
        return Outcome.Failed(Describe(result, "uploading"));
    }

    private static async Task<Outcome> DeleteAsync(
        CalDavClient client, StoreWriter store, Uri calendarUrl, OutboxEntry entry, OutboxOperation.Delete delete, CancellationToken cancellationToken)
    {
        Uri url = new(calendarUrl, entry.Href);
        DavResult result = await client.DeleteAsync(url, delete.BaseETag, cancellationToken).ConfigureAwait(false);
        if (IsSuccess(result.StatusCode) || result.StatusCode == HttpStatusCode.NotFound)
        {
            await store.RunAsync(s => s.CompleteDelete(entry), CancellationToken.None).ConfigureAwait(false); // 404: already gone, which is what we wanted.
            return Outcome.Pushed;
        }
        if (result.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            // 412 also means "already gone" (RFC 7232 3.1), which is what a delete wants.
            (string? etag, string? serverIcs) = await CurrentVersionAsync(client, calendarUrl, url, cancellationToken).ConfigureAwait(false);
            if (serverIcs is null)
            {
                await store.RunAsync(s => s.CompleteDelete(entry), CancellationToken.None).ConfigureAwait(false);
                return Outcome.Pushed;
            }
            return await MarkConflictAsync(store, entry, etag, serverIcs, "the task was changed on the server").ConfigureAwait(false);
        }
        return Outcome.Failed(Describe(result, "deleting"));
    }

    private static async Task<Outcome> MoveAsync(
        CalDavClient client, StoreWriter store, Uri calendarUrl, OutboxEntry entry, OutboxOperation.Move move, CancellationToken cancellationToken)
    {
        Uri target = new(calendarUrl, entry.Href);
        if (!move.Uploaded)
        {
            DavResult put = await client.PutAsync(target, entry.RawIcs, move.ReplaceETag, cancellationToken).ConfigureAwait(false);
            if (IsTooBig(put)) return Outcome.Failed(TooBig);
            if (put.StatusCode == HttpStatusCode.PreconditionFailed)
                return await ConflictAsync(client, store, calendarUrl, entry, target, "a task already exists at the new address", cancellationToken).ConfigureAwait(false);
            if (!IsSuccess(put.StatusCode)) return Outcome.Failed(Describe(put, "uploading to the new list"));
            if (!await store.RunAsync(s => s.CompleteMoveUpload(entry, put.ETag ?? ""), CancellationToken.None).ConfigureAwait(false))
                return await RemoveUndoneCopyAsync(client, calendarUrl, target, put.ETag, cancellationToken).ConfigureAwait(false);
        }

        // The copy in the new list exists; now remove the old one, if it's still the version we moved.
        Uri source = new(calendarUrl, move.SourceHref);
        DavResult delete = await client.DeleteAsync(source, move.BaseETag, cancellationToken).ConfigureAwait(false);
        bool sourceGone = delete.StatusCode == HttpStatusCode.PreconditionFailed
            && (await CurrentVersionAsync(client, calendarUrl, source, cancellationToken).ConfigureAwait(false)).CalendarData is null;
        if (IsSuccess(delete.StatusCode) || delete.StatusCode == HttpStatusCode.NotFound || sourceGone)
        {
            (string? etag, string? serverIcs) = await CurrentVersionAsync(client, calendarUrl, target, cancellationToken).ConfigureAwait(false);
            await CompletePushAsync(store, entry, etag, serverIcs).ConfigureAwait(false);
            return Outcome.Pushed;
        }
        if (delete.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return await ConflictAsync(client, store, calendarUrl, entry, source,
                "the task was changed in its old list on the server after it was moved here", cancellationToken).ConfigureAwait(false);
        }
        return Outcome.Failed(Describe(delete, "removing the task from its old list"));
    }

    /// <summary>
    /// Records the upload. A server that returned an ETag stored the text unchanged; one that
    /// didn't may have changed it (RFC 4791 5.3.4), so fetch what it stored.
    /// </summary>
    private static async Task CompleteUploadAsync(
        CalDavClient client, StoreWriter store, Uri calendarUrl, OutboxEntry entry, Uri url, DavResult result, CancellationToken cancellationToken)
    {
        if (result.ETag is not null)
        {
            await CompletePushAsync(store, entry, result.ETag, serverIcs: null).ConfigureAwait(false);
            return;
        }
        (string? etag, string? serverIcs) = await CurrentVersionAsync(client, calendarUrl, url, cancellationToken).ConfigureAwait(false);
        await CompletePushAsync(store, entry, etag, serverIcs).ConfigureAwait(false);
    }

    /// <summary>
    /// Records that the server took the change. Not cancellable, like everything recorded after a
    /// request succeeded: forgetting it would push the change again, as a conflict with itself.
    /// </summary>
    private static Task CompletePushAsync(StoreWriter store, OutboxEntry entry, string? etag, string? serverIcs) =>
        store.RunAsync(s => s.CompletePush(entry, etag ?? "", serverIcs), CancellationToken.None);

    private static async Task<Outcome> MarkConflictAsync(StoreWriter store, OutboxEntry entry, string? etag, string? serverIcs, string why) =>
        await store.RunAsync(s => s.MarkConflict(entry, etag, serverIcs, $"Conflict: {why}."), CancellationToken.None).ConfigureAwait(false)
            ? Outcome.Conflict
            : Outcome.Superseded;

    /// <summary>A move was undone while its new copy was uploading: the old copy stays, so delete the new one.</summary>
    private static async Task<Outcome> RemoveUndoneCopyAsync(
        CalDavClient client, Uri calendarUrl, Uri copy, string? etag, CancellationToken cancellationToken)
    {
        etag ??= (await CurrentVersionAsync(client, calendarUrl, copy, cancellationToken).ConfigureAwait(false)).ETag;
        if (etag is null) return Outcome.Superseded; // already gone
        DavResult result = await client.DeleteAsync(copy, etag, cancellationToken).ConfigureAwait(false);
        // 412: another app has changed the copy since, so it isn't Norn's to delete.
        return IsSuccess(result.StatusCode) || result.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed
            ? Outcome.Superseded
            : Outcome.Failed(Describe(result, "removing the copy of a move that was undone"));
    }

    private static async Task<Outcome> ConflictAsync(
        CalDavClient client, StoreWriter store, Uri calendarUrl, OutboxEntry entry, Uri url, string why, CancellationToken cancellationToken)
    {
        (string? etag, string? serverIcs) = await CurrentVersionAsync(client, calendarUrl, url, cancellationToken).ConfigureAwait(false);
        return await MarkConflictAsync(store, entry, etag, serverIcs, why).ConfigureAwait(false);
    }

    /// <summary>The three-way merge of the entry with the server's version, or null if a version can't be read.</summary>
    private static MergeResult? Merge(OutboxEntry entry, string serverIcs, TimeProvider clock)
    {
        try
        {
            return TaskMerge.Merge(entry.BaseIcs, entry.RawIcs, serverIcs, clock.GetUtcNow());
        }
        catch (FormatException)
        {
            return null; // kept as a conflict to resolve by hand
        }
    }

    private static async Task<(string? ETag, string? CalendarData)> CurrentVersionAsync(
        CalDavClient client, Uri calendarUrl, Uri url, CancellationToken cancellationToken)
    {
        (IReadOnlyList<CalDavObject> found, IReadOnlyList<Uri> _) = await CalDavCalendarSync.MultigetAsync(client, calendarUrl, [url], cancellationToken).ConfigureAwait(false);
        return found.Count > 0 ? (found[0].ETag, found[0].CalendarData) : (null, null);
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    private const string TooBig = "The task is too big for the server. Shorten its notes or remove attachments.";

    /// <summary>
    /// The server doesn't take tasks this big (RFC 4791 5.3.2.1). Asked before what the status
    /// means, because Stalwart sends 412, which is otherwise a conflict.
    /// </summary>
    private static bool IsTooBig(DavResult result) =>
        result.StatusCode == HttpStatusCode.RequestEntityTooLarge
        || (!IsSuccess(result.StatusCode) && DavXml.IsErrorCondition(result.Body, DavNames.MaxResourceSize));

    private static string Describe(DavResult result, string action) =>
        $"The server returned {(int)result.StatusCode} {result.StatusCode} while {action}"
        + (result.StatusCode == HttpStatusCode.Forbidden ? " (is the list read-only?)" : "") + ".";

    private enum OutcomeKind
    {
        Pushed,
        Merged,
        MergedKeptAside,
        Conflict,
        Failed,

        /// <summary>The user or an agent replaced or undid the change while it was being sent.</summary>
        Superseded,
    }

    private readonly record struct Outcome(OutcomeKind Kind, string? Error)
    {
        public static Outcome Pushed => new(OutcomeKind.Pushed, null);

        public static Outcome Merged => new(OutcomeKind.Merged, null);

        public static Outcome MergedKeptAside => new(OutcomeKind.MergedKeptAside, null);

        public static Outcome Conflict => new(OutcomeKind.Conflict, null);

        public static Outcome Superseded => new(OutcomeKind.Superseded, null);

        public static Outcome Failed(string error) => new(OutcomeKind.Failed, error);
    }
}

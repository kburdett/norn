using Norn.Core.Ics;
using Norn.Data;
using Norn.Diagnostics;
using Norn.Sync;
using Norn.Sync.CalDav;

namespace Norn.App.Services;

/// <summary>The outcome of syncing every account.</summary>
public sealed record SyncSummary(IReadOnlyList<AccountSyncReport> Accounts, IReadOnlyList<string> Errors)
{
    public int Conflicts => Accounts.Sum(a => a.Conflicts);

    /// <summary>Edits merged with the server's changes where both changed a field: the local values were kept aside.</summary>
    public int KeptAside => Accounts.SelectMany(a => a.Lists).Sum(l => l.Push?.KeptAside ?? 0);

    /// <summary>Tasks added, updated, deleted or pushed: zero means the UI has nothing new to show.</summary>
    public int Changes => Accounts.SelectMany(a => a.Lists).Sum(l =>
        (l.Pull is { Applied: var p } ? p.Added + p.Updated + p.Deleted : 0) + (l.Push?.Pushed ?? 0) + (l.Push?.Conflicts ?? 0));

    public bool Succeeded => Errors.Count == 0 && Accounts.All(a => a.Failures == 0);
}

/// <summary>What "Test connection" found.</summary>
/// <param name="TaskLists">Task lists the account can see.</param>
/// <param name="SameAccount">The server identified the same account (principal) Norn has stored.</param>
public sealed record ConnectionCheck(int TaskLists, bool SameAccount);

/// <summary>
/// Adds and syncs accounts. Owns the app's writer connection to <c>pim.db</c>: everything that
/// writes goes through here, one operation at a time, off the UI thread. The UI keeps its own
/// connection for reading (SQLite's WAL mode lets them coexist).
/// </summary>
public sealed partial class AccountsService : IDisposable
{
    private readonly PimStore _writer;
    private readonly ICredentialStore _credentials;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Microsoft.Extensions.Logging.ILogger _log = AppLog.For("Norn.Sync");
    private readonly Microsoft.Extensions.Logging.ILogger _httpLog = AppLog.For("Norn.Http");

    public AccountsService(string databasePath, ICredentialStore credentials)
    {
        _writer = PimStore.Open(databasePath);
        _credentials = credentials;
    }

    /// <summary>The CalDAV HTTP handler, wrapped so requests are logged (verbose only; the user name is left out of paths).</summary>
    private HttpLoggingHandler Handler(string userName) => new(_httpLog, userName) { InnerHandler = CalDavClient.CreateDefaultHandler() };

    /// <summary>Connects, discovers and stores a new account, then runs its first sync.</summary>
    /// <exception cref="CalDavException">The server couldn't be reached, or the login failed.</exception>
    /// <exception cref="ArgumentException">The URL isn't usable (e.g. plain HTTP to a remote server).</exception>
    public Task<SyncSummary> AddAccountAsync(Uri serverUrl, string userName, string password, CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            StoredAccount account = await CalDavAccounts.AddAsync(_writer, _credentials, serverUrl, userName, password, Handler(userName), cancellationToken).ConfigureAwait(false);
            _log.AccountAdded(account.Id, serverUrl.Host);
            return await SyncCoreAsync(new[] { account }, new SyncOptions(), cancellationToken).ConfigureAwait(false);
        });

    /// <summary>
    /// Syncs every account: push, then pull. At startup and on a manual sync it also refreshes
    /// each account's lists (new lists, renames, colors); a manual sync also retries failed
    /// uploads at once. Regular background syncs skip both, to stay light.
    /// </summary>
    public Task<SyncSummary> SyncAllAsync(SyncTrigger trigger, CancellationToken cancellationToken = default)
    {
        SyncOptions options = new(
            Rediscover: trigger is SyncTrigger.Startup or SyncTrigger.Manual,
            RetryFailedNow: trigger == SyncTrigger.Manual);
        return RunAsync(() => SyncCoreAsync(_writer.GetAccounts(), options, cancellationToken));
    }

    /// <summary>Adds a task from quick add to a list (saved locally; the next sync uploads it).</summary>
    /// <returns>The new task's UID (for undo).</returns>
    public Task<string> AddTaskAsync(long listId, Norn.Core.Tasks.QuickAddResult fields, string localTimeZone) =>
        RunAsync(() =>
        {
            string uid = Guid.NewGuid().ToString("D");
            _writer.RecordLocalCreate(listId, uid, TaskEdits.NewTask(uid, fields, localTimeZone, DateTimeOffset.Now));
            return Task.FromResult(uid);
        });

    // ---- Undo (design: "Undo") ----

    /// <summary>Writes earlier versions back, as normal edits.</summary>
    public Task RestoreEditsAsync(IReadOnlyList<ItemSnapshot> snapshots) =>
        RunAsync(() => Edit(() => _writer.RestoreEdits(snapshots, DateTimeOffset.Now)));

    /// <summary>Brings deleted tasks back (cancelling unpushed deletes, re-creating pushed ones).</summary>
    public Task RestoreDeletedAsync(IReadOnlyList<ItemSnapshot> snapshots) =>
        RunAsync(() => Edit(() => _writer.RestoreDeleted(snapshots, DateTimeOffset.Now)));

    /// <summary>Moves tasks back to the lists they were in.</summary>
    public Task UndoMoveAsync(IReadOnlyList<ItemSnapshot> snapshots) =>
        RunAsync(() => Edit(() => _writer.UndoMove(snapshots)));

    /// <summary>Deletes a task by UID (undoing a quick add).</summary>
    public Task DeleteByUidAsync(string uid) =>
        RunAsync(() => Edit(() =>
        {
            foreach (StoredItem item in _writer.FindItemsByUid(uid)) _writer.DeleteTask(item.Id);
        }));

    /// <summary>Completes a task: a repeating one moves on to its next date (saved locally; the next sync sends it).</summary>
    public Task<CompletionOutcome> CompleteTaskAsync(long itemId) =>
        RunAsync(() => Task.FromResult(_writer.CompleteTask(itemId, DateTimeOffset.Now)));

    /// <summary>Changes one field of a task (a <c>TaskEdits</c> method; saved locally, the next sync sends it).</summary>
    public Task EditTaskAsync(long itemId, Func<string, DateTimeOffset, string> edit) =>
        RunAsync(() => Edit(() =>
        {
            DateTimeOffset now = DateTimeOffset.Now;
            _writer.EditTask(itemId, raw => edit(raw, now));
        }));

    /// <summary>Deletes a task and its subtasks (saved locally; the next sync deletes them on the server).</summary>
    public Task DeleteTaskAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.DeleteTask(itemId)));

    /// <summary>Deletes several tasks (each with its subtasks), as "Delete completed" does.</summary>
    public Task DeleteTasksAsync(IReadOnlyList<long> itemIds) =>
        RunAsync(() => Edit(() =>
        {
            foreach (long itemId in itemIds) _writer.DeleteTask(itemId);
        }));

    /// <summary>Moves a task and its subtasks to another list of the same account.</summary>
    public Task MoveTaskAsync(long itemId, long targetListId) =>
        RunAsync(() => Edit(() => _writer.MoveTask(itemId, targetListId)));

    /// <summary>"Use mine" for a conflict copy: the kept local values go back on (and sync).</summary>
    public Task ApplyConflictCopyAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.ApplyConflictCopy(itemId, DateTimeOffset.Now)));

    /// <summary>"Keep the server's" for a conflict copy: forget the kept local values.</summary>
    public Task DiscardConflictCopyAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.DiscardConflictCopy(itemId)));

    /// <summary>Resolves a conflict that couldn't be merged (see <c>PimStore.ResolveConflict</c>).</summary>
    public Task ResolveConflictAsync(long itemId, bool keepMine) =>
        RunAsync(() => Edit(() => _writer.ResolveConflict(itemId, keepMine)));

    /// <summary>Unchecks a completed task, on the same date (saved locally; the next sync sends it).</summary>
    public Task ReopenTaskAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.ReopenTask(itemId, DateTimeOffset.Now)));

    /// <summary>Reopens a series another app completed early at its next date (saved locally; the next sync sends it).</summary>
    public Task RepairEarlyCompletionAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.RepairEarlyCompletion(itemId, DateTimeOffset.Now)));

    /// <summary>Keeps a series completed early as ended on purpose (saved locally; the next sync sends it).</summary>
    public Task ConfirmSeriesEndedAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.ConfirmSeriesEnded(itemId, DateTimeOffset.Now)));

    // ---- Agents (design: "Huginn") ----

    /// <summary>An agent's change (Huginn's write tools), in turn with every other write.</summary>
    public Task<T> AgentWriteAsync<T>(Func<PimStore, T> write) => RunAsync(() => Task.FromResult(write(_writer)));

    /// <summary>Undoes an agent's change from the activity feed (refused if a task changed since).</summary>
    public Task UndoAgentActivityAsync(long activityId) =>
        RunAsync(() => Edit(() => _writer.UndoAgentActivity(activityId, DateTimeOffset.Now)));

    /// <summary>The activity feed was opened.</summary>
    public Task MarkAgentActivitySeenAsync() => RunAsync(() => Edit(_writer.MarkAgentActivitySeen));

    /// <summary>Local changes an account has that aren't on the server yet.</summary>
    public Task<int> CountPendingChangesAsync(long accountId) =>
        RunAsync(() => Task.FromResult(_writer.CountPendingChanges(accountId)));

    /// <summary>"Rebuild from server": forgets the account's local copy, then syncs it afresh.</summary>
    public Task<SyncSummary> RebuildAccountAsync(long accountId) =>
        RunAsync(async () =>
        {
            _log.Rebuilding(accountId);
            _writer.RebuildAccount(accountId);
            List<StoredAccount> account = _writer.GetAccounts().Where(a => a.Id == accountId).ToList();
            return await SyncCoreAsync(account, new SyncOptions(Rediscover: true), CancellationToken.None).ConfigureAwait(false);
        });

    /// <summary>Removes an account, everything Norn holds for it, and its saved password.</summary>
    public Task RemoveAccountAsync(long accountId) =>
        RunAsync(() => Edit(() =>
        {
            StoredAccount? account = _writer.GetAccounts().FirstOrDefault(a => a.Id == accountId);
            string? reference = _writer.DeleteAccount(accountId);
            if (reference is not null && account is not null) _credentials.Delete(reference, account.UserName);
            _log.AccountRemoved(accountId);
        }));

    /// <summary>
    /// "Test connection": signs in with the details as typed (a blank password means the saved one)
    /// and counts the task lists found. Nothing is saved.
    /// </summary>
    /// <exception cref="CalDavException">The server couldn't be reached, or the sign-in failed.</exception>
    public Task<ConnectionCheck> TestConnectionAsync(long accountId, string userName, string? password) =>
        RunAsync(() => CheckAsync(accountId, userName, password));

    /// <summary>
    /// Saves an account's display name, user name and password (blank: keep the saved one). A new
    /// user name or password is checked with the server first, and a user name is only accepted
    /// if the server says it's the same account (a login alias), not a different user.
    /// </summary>
    /// <exception cref="CalDavException">The sign-in failed.</exception>
    /// <exception cref="InvalidOperationException">The user name belongs to a different account.</exception>
    public Task UpdateAccountAsync(long accountId, string displayName, string userName, string? password) =>
        RunAsync(async () =>
        {
            StoredAccount account = _writer.GetAccounts().FirstOrDefault(a => a.Id == accountId)
                ?? throw new InvalidOperationException("That account no longer exists.");
            userName = userName.Trim();
            bool userChanged = userName != account.UserName;
            bool passwordChanged = !string.IsNullOrEmpty(password);
            if (userChanged || passwordChanged)
            {
                ConnectionCheck check = await CheckAsync(accountId, userName, password).ConfigureAwait(false);
                if (!check.SameAccount)
                    throw new InvalidOperationException($"{userName} is a different account on this server. To use it, add it as a new account.");
            }

            string? newPassword = passwordChanged ? password! : _credentials.GetPassword(account.CredentialReference ?? "", account.UserName);
            _writer.UpdateAccount(accountId, displayName, userName);
            if ((userChanged || passwordChanged) && newPassword is not null)
            {
                string reference = account.CredentialReference ?? CalDavAccounts.CredentialReference(account.ServerUrl);
                _credentials.Save(reference, userName, newPassword);
                if (userChanged && account.CredentialReference is not null) _credentials.Delete(account.CredentialReference, account.UserName);
                _writer.SetCredentialReference(accountId, reference);
            }
            _log.AccountUpdated(accountId, userChanged, passwordChanged);
            return true;
        });

    private async Task<ConnectionCheck> CheckAsync(long accountId, string userName, string? password)
    {
        StoredAccount account = _writer.GetAccounts().FirstOrDefault(a => a.Id == accountId)
            ?? throw new InvalidOperationException("That account no longer exists.");
        string? secret = !string.IsNullOrEmpty(password) ? password
            : account.CredentialReference is { } reference ? _credentials.GetPassword(reference, account.UserName) : null;
        if (secret is null) throw new CalDavException("No password is saved for this account. Enter it to test the connection.");

        CalDavDiscoveryResult discovery = await CalDavAccounts.TestAsync(account.ServerUrl, userName.Trim(), secret, Handler(userName.Trim())).ConfigureAwait(false);
        Uri? known = _writer.GetPrincipalUrl(accountId);
        bool same = known is null || string.Equals(known.AbsolutePath.TrimEnd('/'), discovery.PrincipalUrl.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
        return new ConnectionCheck(discovery.Calendars.Count(c => c.SupportsTasks), same);
    }

    private static Task<bool> Edit(Action edit)
    {
        edit();
        return Task.FromResult(true);
    }

    public void Dispose()
    {
        _writer.Dispose();
        _gate.Dispose();
    }

    private async Task<SyncSummary> SyncCoreAsync(IReadOnlyList<StoredAccount> accounts, SyncOptions options, CancellationToken cancellationToken)
    {
        List<AccountSyncReport> reports = new();
        List<string> errors = new();
        foreach (StoredAccount account in accounts)
        {
            try
            {
                using CalDavClient client = CalDavAccounts.Connect(account, _credentials, Handler(account.UserName));
                reports.Add(await CalDavAccounts.SyncAsync(client, _writer, account, options, cancellationToken: cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is CalDavException or CredentialStoreException)
            {
                errors.Add($"{account.DisplayName}: {ex.Message}");
                _log.AccountSyncFailed(account.Id, ex.Message);
            }
#pragma warning disable CA1031 // One account's unexpected failure mustn't stop the others; it's logged with its stack and reported.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                errors.Add($"{account.DisplayName}: something went wrong while syncing ({ex.Message}). The details are in the log.");
                _log.AccountSyncFailedUnexpectedly(account.Id, ex);
            }
        }
        foreach (ListSyncReport? failed in reports.SelectMany(r => r.Lists.Where(l => l.Error is not null)))
        {
            errors.Add($"{failed.Name}: {failed.Error}");
            _log.ListSyncFailed(failed.Error);
        }
        SyncSummary summary = new(reports, errors);
        _log.Synced(reports.Count, summary.Changes, summary.Conflicts, summary.KeptAside, errors.Count);
        return summary;
    }

    /// <summary>One operation at a time, on the thread pool so the UI stays responsive.</summary>
    private async Task<T> RunAsync<T>(Func<Task<T>> operation)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(operation).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

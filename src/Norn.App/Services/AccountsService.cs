using Microsoft.Extensions.Logging;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Diagnostics;
using Norn.Sync;
using Norn.Sync.CalDav;

namespace Norn.App.Services;

/// <summary>An account that can't sync until the user fixes its sign-in.</summary>
/// <param name="MissingPassword">No password is saved; otherwise the server refused the sign-in.</param>
public sealed record SignInProblem(long AccountId, string AccountName, bool MissingPassword)
{
    public string Title => $"{AccountName} can't sync";

    public string Message => MissingPassword
        ? "No password is saved for this account. Edit the account to enter it."
        : "The server didn't accept the user name or password. Edit the account to correct them.";
}

/// <summary>The outcome of syncing every account.</summary>
public sealed record SyncSummary(IReadOnlyList<AccountSyncReport> Accounts, IReadOnlyList<string> Errors)
{
    /// <summary>The accounts this sync was for: what it found replaces only their <see cref="SignIn"/> problems.</summary>
    public IReadOnlyList<long> AccountIds { get; init; } = [];

    public IReadOnlyList<SignInProblem> SignIn { get; init; } = [];

    public int Conflicts => Accounts.Sum(a => a.Conflicts);

    /// <summary>Edits merged with the server's changes where both changed a field: the local values were kept aside.</summary>
    public int KeptAside => Accounts.SelectMany(a => a.Lists).Sum(l => l.Push?.KeptAside ?? 0);

    /// <summary>Tasks added, updated, deleted or pushed, and lists removed: zero means the UI has nothing new to show.</summary>
    public int Changes => Accounts.Sum(a => a.ListsRemoved) + Accounts.SelectMany(a => a.Lists).Sum(l =>
        (l.Pull is { Applied: var p } ? p.Added + p.Updated + p.Deleted : 0) + (l.Push?.Pushed ?? 0) + (l.Push?.Conflicts ?? 0));

    public bool Succeeded => Errors.Count == 0 && Accounts.All(a => a.Failures == 0);
}

/// <summary>What "Test connection" found.</summary>
/// <param name="TaskLists">Task lists the account can see.</param>
/// <param name="SameAccount">The server identified the same account (principal) Norn has stored.</param>
public sealed record ConnectionCheck(int TaskLists, bool SameAccount);

/// <summary>
/// Adds and syncs accounts. Owns the app's writer connection to <c>pim.db</c>: everything that
/// writes goes through here, off the UI thread. Edits wait only for other database work
/// (<see cref="StoreWriter"/>), never for a sync's requests; syncs and account changes run one at
/// a time. The UI keeps its own connection for reading (SQLite's WAL mode lets them coexist).
/// </summary>
public sealed partial class AccountsService : IAsyncDisposable
{
    private readonly StoreWriter _writer;
    private readonly ICredentialStore _credentials;
    private readonly TimeProvider _clock;
    private readonly Func<HttpMessageHandler> _connect;
    // Held for a whole sync or account change, requests included. Edits never take it. Not
    // disposed: a sync that outlives the shutdown's patience still releases it.
    private readonly SemaphoreSlim _accountTurn = new(1, 1);
    private readonly ILogger _log = AppLog.For("Norn.Sync");
    private readonly ILogger _httpLog = AppLog.For("Norn.Http");

    /// <param name="connect">Makes what sends an account's requests; Norn's own handler if not given (tests give one).</param>
    public AccountsService(string databasePath, ICredentialStore credentials, TimeProvider clock, Func<HttpMessageHandler>? connect = null)
    {
        _writer = new StoreWriter(PimStore.Open(databasePath, clock));
        _credentials = credentials;
        _clock = clock;
        _connect = connect ?? CalDavClient.CreateDefaultHandler;
    }

    /// <summary>The CalDAV HTTP handler, wrapped so requests are logged (verbose only; the user name is left out of paths).</summary>
    private HttpLoggingHandler Handler(string userName) => new(_httpLog, userName) { InnerHandler = _connect() };

    /// <summary>Connects, discovers and stores a new account, then runs its first sync.</summary>
    /// <exception cref="CalDavException">The server couldn't be reached, or the login failed.</exception>
    /// <exception cref="ArgumentException">The URL isn't usable (e.g. plain HTTP to a remote server).</exception>
    public Task<SyncSummary> AddAccountAsync(Uri serverUrl, string userName, string password, CancellationToken cancellationToken = default) =>
        RunForAccountsAsync(async () =>
        {
            StoredAccount account = await CalDavAccounts.AddAsync(
                _writer, _credentials, serverUrl, userName, password, Handler(userName), cancellationToken).ConfigureAwait(false);
            _log.AccountAdded(account.Id, serverUrl.Host);
            return await SyncCoreAsync(new[] { account }, new SyncOptions(), cancellationToken).ConfigureAwait(false);
        });

    /// <summary>
    /// Syncs every account: push, then pull. At startup and on a manual sync it also looks an
    /// account up again if its lists have moved on the server; a manual sync also retries failed
    /// uploads at once. Regular background syncs do neither.
    /// </summary>
    public Task<SyncSummary> SyncAllAsync(SyncTrigger trigger, CancellationToken cancellationToken = default)
    {
        SyncOptions options = new(
            Rediscover: trigger is SyncTrigger.Startup or SyncTrigger.Manual,
            RetryFailedNow: trigger == SyncTrigger.Manual);
        return RunForAccountsAsync(async () =>
            {
                IReadOnlyList<StoredAccount> accounts = await _writer.RunAsync(s => s.GetAccounts(), cancellationToken).ConfigureAwait(false);
                return await SyncCoreAsync(accounts, options, cancellationToken).ConfigureAwait(false);
            });
    }

    /// <summary>Adds a task from quick add to a list (saved locally; the next sync uploads it).</summary>
    /// <returns>The new task's UID (for undo).</returns>
    public Task<string> AddTaskAsync(long listId, QuickAddResult fields, string localTimeZone) =>
        _writer.RunAsync(s =>
        {
            string uid = Guid.NewGuid().ToString("D");
            s.RecordLocalCreate(listId, uid, TaskEdits.NewTask(uid, fields, localTimeZone, _clock.GetLocalNow()));
            return uid;
        });

    /// <summary>Adds a task under another, in its list (saved locally; the next sync uploads it).</summary>
    /// <returns>The new task's UID (for undo).</returns>
    public Task<string> AddSubtaskAsync(long parentItemId, QuickAddResult fields, string localTimeZone) =>
        _writer.RunAsync(s =>
        {
            string uid = Guid.NewGuid().ToString("D");
            s.CreateSubtask(parentItemId, uid, fields, localTimeZone, _clock.GetLocalNow());
            return uid;
        });

    // ---- Undo (design: "Undo") ----

    /// <summary>Writes earlier versions back, as normal edits.</summary>
    public Task RestoreEditsAsync(IReadOnlyList<ItemSnapshot> snapshots) =>
        _writer.RunAsync(s => s.RestoreEdits(snapshots, _clock.GetLocalNow()));

    /// <summary>Brings deleted tasks back (cancelling unpushed deletes, re-creating pushed ones).</summary>
    public Task RestoreDeletedAsync(IReadOnlyList<ItemSnapshot> snapshots) =>
        _writer.RunAsync(s => s.RestoreDeleted(snapshots, _clock.GetLocalNow()));

    /// <summary>Moves tasks back to the lists they were in.</summary>
    public Task UndoMoveAsync(IReadOnlyList<ItemSnapshot> snapshots) =>
        _writer.RunAsync(s => s.UndoMove(snapshots));

    /// <summary>Deletes a task by UID (undoing a quick add).</summary>
    public Task DeleteByUidAsync(string uid) =>
        _writer.RunAsync(s =>
        {
            foreach (StoredItem item in s.FindItemsByUid(uid)) s.DeleteTask(item.Id);
        });

    /// <summary>Completes a task: a repeating one moves on to its next date (saved locally; the next sync sends it).</summary>
    public Task<CompletionOutcome> CompleteTaskAsync(long itemId) =>
        _writer.RunAsync(s => s.CompleteTask(itemId, _clock.GetLocalNow()));

    /// <summary>Completes a repeating task for good, with no next date (saved locally; the next sync sends it).</summary>
    public Task CompleteForeverAsync(long itemId) =>
        _writer.RunAsync(s => s.CompleteForever(itemId, _clock.GetLocalNow()));

    /// <summary>Changes one field of a task (a <c>TaskEdits</c> method; saved locally, the next sync sends it).</summary>
    public Task EditTaskAsync(long itemId, Func<string, DateTimeOffset, string> edit) =>
        _writer.RunAsync(s =>
        {
            DateTimeOffset now = _clock.GetLocalNow();
            s.EditTask(itemId, raw => edit(raw, now));
        });

    /// <summary>Makes a task a subtask of another in its list, or of none (saved locally; the next sync sends it).</summary>
    public Task SetParentAsync(long itemId, long? parentItemId) =>
        _writer.RunAsync(s => s.SetParent(itemId, parentItemId, _clock.GetLocalNow()));

    /// <summary>Deletes a task and its subtasks (saved locally; the next sync deletes them on the server).</summary>
    public Task DeleteTaskAsync(long itemId) =>
        _writer.RunAsync(s => s.DeleteTask(itemId));

    /// <summary>Deletes tasks completed more than <paramref name="days"/> days ago (see <c>PimStore.GetOldCompleted</c>).</summary>
    /// <returns>What was deleted, to put it back.</returns>
    public Task<IReadOnlyList<ItemSnapshot>> DeleteOldCompletedAsync(int days, IReadOnlyCollection<string> keep) =>
        _writer.RunAsync(s => s.DeleteOldCompleted(_clock.GetUtcNow().AddDays(-days), keep));

    /// <summary>Deletes several tasks (each with its subtasks), as "Delete completed" does.</summary>
    public Task DeleteTasksAsync(IReadOnlyList<long> itemIds) =>
        _writer.RunAsync(s =>
        {
            foreach (long itemId in itemIds) s.DeleteTask(itemId);
        });

    /// <summary>Moves a task and its subtasks to another list of the same account.</summary>
    public Task MoveTaskAsync(long itemId, long targetListId) =>
        _writer.RunAsync(s => s.MoveTask(itemId, targetListId));

    /// <summary>"Use mine" for a conflict copy: the kept local values go back on (and sync).</summary>
    public Task ApplyConflictCopyAsync(long itemId) =>
        _writer.RunAsync(s => s.ApplyConflictCopy(itemId, _clock.GetLocalNow()));

    /// <summary>"Keep the server's" for a conflict copy: forget the kept local values.</summary>
    public Task DiscardConflictCopyAsync(long itemId) =>
        _writer.RunAsync(s => s.DiscardConflictCopy(itemId));

    /// <summary>Resolves a conflict that couldn't be merged (see <c>PimStore.ResolveConflict</c>).</summary>
    public Task ResolveConflictAsync(long itemId, bool keepMine) =>
        _writer.RunAsync(s => s.ResolveConflict(itemId, keepMine));

    /// <summary>Unchecks a completed task, on the same date (saved locally; the next sync sends it).</summary>
    public Task ReopenTaskAsync(long itemId) =>
        _writer.RunAsync(s => s.ReopenTask(itemId, _clock.GetLocalNow()));

    /// <summary>Reopens a series another app completed early at its next date (saved locally; the next sync sends it).</summary>
    public Task RepairEarlyCompletionAsync(long itemId) =>
        _writer.RunAsync(s => s.RepairEarlyCompletion(itemId, _clock.GetLocalNow()));

    /// <summary>Keeps a series completed early as ended on purpose (saved locally; the next sync sends it).</summary>
    public Task ConfirmSeriesEndedAsync(long itemId) =>
        _writer.RunAsync(s => s.ConfirmSeriesEnded(itemId, _clock.GetLocalNow()));

    // ---- Agents (design: "Huginn") ----

    /// <summary>An agent's change (Huginn's write tools), in turn with every other write.</summary>
    public Task<T> AgentWriteAsync<T>(Func<PimStore, T> write) => _writer.RunAsync(write);

    /// <summary>Undoes an agent's change from the activity feed (refused if a task changed since).</summary>
    public Task UndoAgentActivityAsync(long activityId) =>
        _writer.RunAsync(s => s.UndoAgentActivity(activityId, _clock.GetLocalNow()));

    /// <summary>The activity feed was opened.</summary>
    public Task MarkAgentActivitySeenAsync() => _writer.RunAsync(s => s.MarkAgentActivitySeen());

    /// <summary>"Rebuild from server": forgets the account's local copy, then syncs it afresh.</summary>
    public Task<SyncSummary> RebuildAccountAsync(long accountId) =>
        RunForAccountsAsync(async () =>
        {
            _log.Rebuilding(accountId);
            List<StoredAccount> account = await _writer.RunAsync(s =>
            {
                s.RebuildAccount(accountId);
                return s.GetAccounts().Where(a => a.Id == accountId).ToList();
            }).ConfigureAwait(false);
            return await SyncCoreAsync(account, new SyncOptions(Rediscover: true), CancellationToken.None).ConfigureAwait(false);
        });

    // ---- Lists (design: "Managing lists") ----

    /// <summary>Makes a list on the server.</summary>
    /// <returns>Its ID; null if it's made but arrives with the next sync.</returns>
    /// <exception cref="CalDavException">The server couldn't be reached, or didn't make it.</exception>
    public Task<long?> CreateListAsync(long accountId, string name, string color) =>
        RunForAccountsAsync(async () =>
        {
            StoredAccount account = await GetAccountAsync(accountId).ConfigureAwait(false);
            using CalDavClient client = CalDavAccounts.Connect(account, _credentials, Handler(account.UserName));
            long? list = await CalDavLists.CreateAsync(client, _writer, account, name, color).ConfigureAwait(false);
            _log.ListManaged("Made", list, accountId);
            return list;
        });

    /// <summary>Changes a list's name, and its color unless that's null, on the server and here.</summary>
    /// <exception cref="CalDavException">The server couldn't be reached, or didn't take the change.</exception>
    public Task UpdateListAsync(long accountId, long listId, string name, string? color) =>
        RunForAccountsAsync(async () =>
        {
            StoredAccount account = await GetAccountAsync(accountId).ConfigureAwait(false);
            StoredCalendar list = await _writer.RunAsync(s => s.GetCalendars(accountId).FirstOrDefault(l => l.Id == listId)).ConfigureAwait(false)
                ?? throw new InvalidOperationException("That list no longer exists.");
            using CalDavClient client = CalDavAccounts.Connect(account, _credentials, Handler(account.UserName));
            await CalDavLists.UpdateAsync(client, _writer, list, name, color).ConfigureAwait(false);
            _log.ListManaged("Changed", listId, accountId);
        });

    /// <summary>Deletes a list and its tasks on the server and here, after a sync (see <see cref="CalDavLists.DeleteAsync"/>).</summary>
    /// <exception cref="CalDavException">It wasn't deleted.</exception>
    public Task DeleteListAsync(long accountId, long listId, int knownTasks) =>
        RunForAccountsAsync(async () =>
        {
            StoredAccount account = await GetAccountAsync(accountId).ConfigureAwait(false);
            using CalDavClient client = CalDavAccounts.Connect(account, _credentials, Handler(account.UserName));
            await CalDavLists.DeleteAsync(client, _writer, account, listId, knownTasks, _clock).ConfigureAwait(false);
            _log.ListManaged("Deleted", listId, accountId);
        });

    /// <summary>Removes an account, everything Norn holds for it, and its saved password.</summary>
    /// <returns>False if the account is gone but Credential Manager still has its password.</returns>
    public Task<bool> RemoveAccountAsync(long accountId) =>
        RunForAccountsAsync(async () =>
        {
            (string? reference, string? userName) = await _writer.RunAsync(s =>
            {
                string? user = s.GetAccounts().FirstOrDefault(a => a.Id == accountId)?.UserName;
                return (s.DeleteAccount(accountId), user);
            }).ConfigureAwait(false);
            _log.AccountRemoved(accountId);
            return reference is null || userName is null || TryDeletePassword(accountId, reference, userName);
        });

    /// <summary>Deletes a password that's no longer used. Failing is logged and no more: what it was for is already done.</summary>
    private bool TryDeletePassword(long accountId, string reference, string userName)
    {
        try
        {
            _credentials.Delete(reference, userName);
            return true;
        }
        catch (CredentialStoreException ex)
        {
            _log.PasswordLeftBehind(accountId, ex);
            return false;
        }
    }

    /// <summary>
    /// "Test connection": signs in with the details as typed (a blank password means the saved one)
    /// and counts the task lists found. Nothing is saved.
    /// </summary>
    /// <exception cref="CalDavException">The server couldn't be reached, or the sign-in failed.</exception>
    public Task<ConnectionCheck> TestConnectionAsync(long accountId, string userName, string? password) =>
        Task.Run(() => CheckAsync(accountId, userName, password));

    /// <summary>
    /// Saves an account's display name, user name and password (blank: keep the saved one). A new
    /// user name or password is checked with the server first, and a user name is only accepted
    /// if the server says it's the same account (a login alias), not a different user.
    /// </summary>
    /// <exception cref="CalDavException">The sign-in failed.</exception>
    /// <exception cref="InvalidOperationException">The user name belongs to a different account.</exception>
    public Task UpdateAccountAsync(long accountId, string displayName, string userName, string? password) =>
        RunForAccountsAsync(async () =>
        {
            StoredAccount account = await GetAccountAsync(accountId).ConfigureAwait(false);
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
            await _writer.RunAsync(s =>
            {
                s.UpdateAccount(accountId, displayName, userName);
                if ((userChanged || passwordChanged) && newPassword is not null)
                {
                    string reference = account.CredentialReference ?? CalDavAccounts.CredentialReference(account.ServerUrl);
                    s.SetCredentialReference(accountId, reference);
                    _credentials.Save(reference, userName, newPassword); // last: if it fails, the account stays as it was
                }
            }).ConfigureAwait(false);
            _log.AccountUpdated(accountId, userChanged, passwordChanged);
            if (userChanged && account.CredentialReference is { } old) TryDeletePassword(accountId, old, account.UserName);
        });

    private async Task<ConnectionCheck> CheckAsync(long accountId, string userName, string? password)
    {
        StoredAccount account = await GetAccountAsync(accountId).ConfigureAwait(false);
        string? secret = !string.IsNullOrEmpty(password) ? password
            : account.CredentialReference is { } reference ? _credentials.GetPassword(reference, account.UserName) : null;
        if (secret is null) throw new CalDavException("No password is saved for this account. Enter it to test the connection.");

        CalDavDiscoveryResult discovery = await CalDavAccounts.TestAsync(account.ServerUrl, userName.Trim(),
            secret, Handler(userName.Trim())).ConfigureAwait(false);
        Uri? known = await _writer.RunAsync(s => s.GetPrincipalUrl(accountId)).ConfigureAwait(false);
        bool same = known is null || string.Equals(known.AbsolutePath.TrimEnd('/'), discovery.PrincipalUrl.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
        return new ConnectionCheck(discovery.Calendars.Count(c => c.SupportsTasks), same);
    }

    private Task<StoredAccount> GetAccountAsync(long accountId) =>
        _writer.RunAsync(s => s.GetAccounts().FirstOrDefault(a => a.Id == accountId)
            ?? throw new InvalidOperationException("That account no longer exists."));

    /// <summary>
    /// Closes the database, once a write in progress has finished. A sync still running (stop the
    /// scheduler first) fails at its next step, and leaves nothing half-written.
    /// </summary>
    public ValueTask DisposeAsync() => _writer.DisposeAsync();

    /// <summary>
    /// Syncs accounts side by side, so a slow server holds up only its own. They take turns at the
    /// store a step at a time, as edits do. What's reported is in the accounts' order.
    /// </summary>
    private async Task<SyncSummary> SyncCoreAsync(IReadOnlyList<StoredAccount> accounts, SyncOptions options, CancellationToken cancellationToken)
    {
        AccountOutcome[] outcomes = await Task.WhenAll(accounts.Select(a => SyncAccountAsync(a, options, cancellationToken))).ConfigureAwait(false);

        List<AccountSyncReport> reports = outcomes.Select(o => o.Report).OfType<AccountSyncReport>().ToList();
        List<string> errors = outcomes.Select(o => o.Error).OfType<string>().ToList();
        List<SignInProblem> signIn = outcomes.Select(o => o.SignIn).OfType<SignInProblem>().ToList();
        foreach (ListSyncReport failed in reports.SelectMany(r => r.Lists.Where(l => l.Error is not null)))
        {
            errors.Add($"{failed.Name}: {failed.Error}");
            _log.ListSyncFailed(failed.Id, failed.Error);
        }
        SyncSummary summary = new(reports, errors) { AccountIds = accounts.Select(a => a.Id).ToList(), SignIn = signIn };
        _log.Synced(reports.Count, summary.Changes, summary.Conflicts, summary.KeptAside, errors.Count);
        return summary;
    }

    /// <summary>One account's part of a sync: a report, or an error if it failed as a whole.</summary>
    private sealed record AccountOutcome(AccountSyncReport? Report, string? Error, SignInProblem? SignIn);

    /// <summary>Fails only if cancelled: anything else is the account's own, and mustn't stop the others.</summary>
    private async Task<AccountOutcome> SyncAccountAsync(StoredAccount account, SyncOptions options, CancellationToken cancellationToken)
    {
        try
        {
            using CalDavClient client = CalDavAccounts.Connect(account, _credentials, Handler(account.UserName));
            AccountSyncReport report = await CalDavAccounts.SyncAsync(client, _writer, account, options, _clock, cancellationToken).ConfigureAwait(false);
            if (report.ListsRemoved > 0) _log.ListsRemoved(account.Id, report.ListsRemoved);
            return new AccountOutcome(report, null, report.NeedsSignIn ? new SignInProblem(account.Id, account.DisplayName, MissingPassword: false) : null);
        }
        catch (Exception ex) when (ex is CalDavException or CredentialStoreException)
        {
            _log.AccountSyncFailed(account.Id, ex.Message);
            return new AccountOutcome(null, $"{account.DisplayName}: {ex.Message}",
                ex is CalDavException { NeedsSignIn: true } refused ? new SignInProblem(account.Id, account.DisplayName, refused.MissingPassword) : null);
        }
#pragma warning disable CA1031 // Logged with its stack, and reported (see the summary).
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            _log.AccountSyncFailedUnexpectedly(account.Id, ex);
            return new AccountOutcome(null, $"{account.DisplayName}: something went wrong while syncing ({ex.Message}). The details are in the log.", null);
        }
    }

    /// <summary>One sync or account change at a time, on the thread pool so the UI stays responsive.</summary>
    private async Task<T> RunForAccountsAsync<T>(Func<Task<T>> operation)
    {
        await _accountTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(operation).ConfigureAwait(false);
        }
        finally
        {
            _accountTurn.Release();
        }
    }

    /// <inheritdoc cref="RunForAccountsAsync{T}"/>
    private async Task RunForAccountsAsync(Func<Task> operation) =>
        await RunForAccountsAsync(async () =>
        {
            await operation().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
}

using Norn.Core.Ics;
using Norn.Data;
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

    public AccountsService(string databasePath, ICredentialStore credentials)
    {
        _writer = PimStore.Open(databasePath);
        _credentials = credentials;
    }

    /// <summary>Connects, discovers and stores a new account, then runs its first sync.</summary>
    /// <exception cref="CalDavException">The server couldn't be reached, or the login failed.</exception>
    /// <exception cref="ArgumentException">The URL isn't usable (e.g. plain HTTP to a remote server).</exception>
    public Task<SyncSummary> AddAccountAsync(Uri serverUrl, string userName, string password, CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            var account = await CalDavAccounts.AddAsync(_writer, _credentials, serverUrl, userName, password, cancellationToken: cancellationToken).ConfigureAwait(false);
            return await SyncCoreAsync(new[] { account }, new SyncOptions(), cancellationToken).ConfigureAwait(false);
        });

    /// <summary>
    /// Syncs every account: push, then pull. At startup and on a manual sync it also refreshes
    /// each account's lists (new lists, renames, colors); a manual sync also retries failed
    /// uploads at once. Regular background syncs skip both, to stay light.
    /// </summary>
    public Task<SyncSummary> SyncAllAsync(SyncTrigger trigger, CancellationToken cancellationToken = default)
    {
        var options = new SyncOptions(
            Rediscover: trigger is SyncTrigger.Startup or SyncTrigger.Manual,
            RetryFailedNow: trigger == SyncTrigger.Manual);
        return RunAsync(() => SyncCoreAsync(_writer.GetAccounts(), options, cancellationToken));
    }

    /// <summary>Adds a task from quick add to a list (saved locally; the next sync uploads it).</summary>
    public Task AddTaskAsync(long listId, Norn.Core.Tasks.QuickAddResult fields, string localTimeZone) =>
        RunAsync(() => Edit(() =>
        {
            var uid = Guid.NewGuid().ToString("D");
            _writer.RecordLocalCreate(listId, uid, TaskEdits.NewTask(uid, fields, localTimeZone, DateTimeOffset.Now));
        }));

    /// <summary>Completes a task: a repeating one moves on to its next date (saved locally; the next sync sends it).</summary>
    public Task<CompletionOutcome> CompleteTaskAsync(long itemId) =>
        RunAsync(() => Task.FromResult(_writer.CompleteTask(itemId, DateTimeOffset.Now)));

    /// <summary>Changes one field of a task (a <c>TaskEdits</c> method; saved locally, the next sync sends it).</summary>
    public Task EditTaskAsync(long itemId, Func<string, DateTimeOffset, string> edit) =>
        RunAsync(() => Edit(() =>
        {
            var now = DateTimeOffset.Now;
            _writer.EditTask(itemId, raw => edit(raw, now));
        }));

    /// <summary>Deletes a task and its subtasks (saved locally; the next sync deletes them on the server).</summary>
    public Task DeleteTaskAsync(long itemId) =>
        RunAsync(() => Edit(() => _writer.DeleteTask(itemId)));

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
        var reports = new List<AccountSyncReport>();
        var errors = new List<string>();
        foreach (var account in accounts)
        {
            try
            {
                using var client = CalDavAccounts.Connect(account, _credentials);
                reports.Add(await CalDavAccounts.SyncAsync(client, _writer, account, options, cancellationToken: cancellationToken).ConfigureAwait(false));
            }
            catch (CalDavException ex)
            {
                errors.Add($"{account.DisplayName}: {ex.Message}");
            }
        }
        foreach (var failed in reports.SelectMany(r => r.Lists.Where(l => l.Error is not null)))
            errors.Add($"{failed.Name}: {failed.Error}");
        return new SyncSummary(reports, errors);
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

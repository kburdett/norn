using System.Net;
using Norn.Data;

namespace Norn.Sync.CalDav;

/// <summary>What to do in one sync of an account.</summary>
/// <param name="Push">Upload local changes first.</param>
/// <param name="Pull">Then download what changed on the server.</param>
/// <param name="Rediscover">
/// Refresh the account's lists from the server first (new lists, renames, colors), looking the
/// account up again if they're no longer where they were, and fail if that doesn't work. Other
/// syncs refresh them too when they can, but carry on without.
/// </param>
/// <param name="Full">Forget the sync state and list everything again.</param>
/// <param name="RetryFailedNow">Retry failed pushes now instead of waiting out their delay (a manual sync).</param>
public sealed record SyncOptions(bool Push = true, bool Pull = true, bool Rediscover = false, bool Full = false, bool RetryFailedNow = false);

/// <summary>What one sync did to one list. <see cref="Error"/> is set if the list failed.</summary>
public sealed record ListSyncReport(long Id, string Name, PushReport? Push, PullReport? Pull, string? Error)
{
    /// <summary>The server refused the sign-in (see <see cref="CalDavException.NeedsSignIn"/>).</summary>
    public bool NeedsSignIn { get; init; }
}

/// <summary>What one sync of an account did.</summary>
public sealed record AccountSyncReport(IReadOnlyList<ListSyncReport> Lists)
{
    /// <summary>Lists removed from Norn because they're no longer on the server.</summary>
    public int ListsRemoved { get; init; }

    public int Failures => Lists.Count(l => l.Error is not null) + Lists.Sum(l => l.Push?.Failed ?? 0);

    public int Conflicts => Lists.Sum(l => l.Push?.Conflicts ?? 0);

    public bool NeedsSignIn => Lists.Any(l => l.NeedsSignIn);
}

/// <summary>
/// Adding and syncing CalDAV accounts: the same code for the app and the sync harness.
/// </summary>
public static class CalDavAccounts
{
    private const string GoneWithChanges = "This list is no longer on the server, but it has changes that were never sent. "
        + "Move those tasks to another list or delete them, and Norn removes this one.";

    /// <summary>
    /// A server address as typed: <c>cloud.example.com</c> means <c>https://cloud.example.com/</c>.
    /// </summary>
    /// <exception cref="ArgumentException">It isn't a usable address.</exception>
    public static Uri ParseServerUrl(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string text = input.Trim();
        if (text.Length == 0) throw new ArgumentException("Enter the server's address, for example cloud.example.com.", nameof(input));
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? url) || url.Host.Length == 0 || url.Scheme is not ("https" or "http"))
            throw new ArgumentException($"'{input.Trim()}' isn't a server address Norn can use.", nameof(input));
        return url;
    }

    /// <summary>The credential reference for an account (one per server URL and user name).</summary>
    public static string CredentialReference(Uri serverUrl)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        return $"Norn CalDAV {serverUrl.AbsoluteUri}";
    }

    /// <summary>
    /// Connects, discovers the account's lists, and stores the account, its lists and (only once
    /// all that worked) its password. A failure leaves nothing behind.
    /// </summary>
    /// <exception cref="CalDavException">Discovery failed (unreachable, wrong password, not CalDAV).</exception>
    /// <exception cref="ArgumentException">The URL isn't HTTPS (or HTTP to localhost).</exception>
    public static async Task<StoredAccount> AddAsync(
        StoreWriter store, ICredentialStore credentials, Uri serverUrl, string userName, string password,
        HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(credentials);
        using CalDavClient client = new(serverUrl, new CalDavCredentials(userName, password), handler);
        CalDavDiscoveryResult discovery = await CalDavDiscovery.DiscoverAsync(client, cancellationToken).ConfigureAwait(false);

        return await store.RunAsync(s =>
        {
            StoredAccount account = Remember(s, client, discovery);
            string reference = CredentialReference(serverUrl);
            credentials.Save(reference, userName, password);
            s.SetCredentialReference(account.Id, reference);
            return account with { CredentialReference = reference };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Signs in and discovers the account's lists without storing anything: "Test connection", and
    /// the check before an account's user name or password is changed.
    /// </summary>
    /// <exception cref="CalDavException">Discovery failed (unreachable, wrong password, not CalDAV).</exception>
    public static async Task<CalDavDiscoveryResult> TestAsync(
        Uri serverUrl, string userName, string password, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        using CalDavClient client = new(serverUrl, new CalDavCredentials(userName, password), handler);
        return await CalDavDiscovery.DiscoverAsync(client, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A client for a stored account, with its password from <paramref name="credentials"/>.</summary>
    /// <exception cref="CalDavException">No password is saved for the account.</exception>
    public static CalDavClient Connect(StoredAccount account, ICredentialStore credentials, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(credentials);
        string? password = account.CredentialReference is { } reference ? credentials.GetPassword(reference, account.UserName) : null;
        if (password is null)
            throw new CalDavException("No password is saved for this account. Edit the account to enter it.") { MissingPassword = true };
        return new CalDavClient(account.ServerUrl, new CalDavCredentials(account.UserName, password), handler);
    }

    /// <summary>
    /// Syncs every task list of <paramref name="account"/>, taking turns with other writes to
    /// <paramref name="store"/> (never run two syncs of one account at once): push (all lists first, so a moved
    /// task's new copy exists before its old list is pulled), then pull. One request finds which
    /// lists have changed, and only those are pulled. A list that fails is reported and the rest
    /// carry on. A list the server no longer has is removed, unless it holds changes never sent.
    /// </summary>
    /// <exception cref="CalDavException">The lists couldn't be refreshed (<see cref="SyncOptions.Rediscover"/>).</exception>
    public static async Task<AccountSyncReport> SyncAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, SyncOptions options,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(options);

        // Before the push, so a refused sign-in or an unreachable server isn't held against each change.
        Dictionary<string, CalDavCollectionState>? states = options.Rediscover
            ? await RefreshListsAsync(client, store, account, cancellationToken).ConfigureAwait(false)
            : null;

        List<StoredCalendar> lists = await GetTaskListsAsync(store, account, cancellationToken).ConfigureAwait(false);
        Dictionary<long, ListSyncReport> reports = lists.ToDictionary(l => l.Id, NewReport);
        int removed = 0;

        if (options.Push)
        {
            if (options.RetryFailedNow) await store.RunAsync(s => s.RetryNow(), cancellationToken).ConfigureAwait(false);
            // A server may still take tasks for a list deleted there, and lose them with it (Nextcloud
            // keeps one in its trash for a while). So look which lists there are before sending any.
            if (states is null && await store.RunAsync(s => s.CountPendingChanges(account.Id), cancellationToken).ConfigureAwait(false) > 0)
                states = await TryRefreshListsAsync(client, store, account, cancellationToken).ConfigureAwait(false);
            foreach (StoredCalendar list in lists)
            {
                if (states?.ContainsKey(list.Href) == false && await IsGoneAsync(client, UrlOf(client, list), cancellationToken).ConfigureAwait(false))
                    continue; // the pull below removes it, or says what wasn't sent
                PushReport push = await CalDavPusher.PushAsync(client, store, list, UrlOf(client, list), clock, cancellationToken).ConfigureAwait(false);
                reports[list.Id] = reports[list.Id] with { Push = push };
            }
        }

        if (options.Pull)
        {
            // Pushing changes the lists (a move changes two), so what they were before it won't do.
            if (states is null || reports.Values.Any(r => r.Push is { } push && push != new PushReport(0, 0, 0)))
            {
                states = await TryRefreshListsAsync(client, store, account, cancellationToken).ConfigureAwait(false);
                lists = await GetTaskListsAsync(store, account, cancellationToken).ConfigureAwait(false);
                foreach (StoredCalendar list in lists) reports.TryAdd(list.Id, NewReport(list));
            }

            foreach (StoredCalendar list in lists)
            {
                StoredCalendar current = await store.RunAsync(s =>
                {
                    if (options.Full) s.ResetSyncState(list.Id);
                    return s.GetCollection(list.AccountId, list.Href)!;
                }, cancellationToken).ConfigureAwait(false);
                try
                {
                    PullReport pull = await CalDavPuller.PullAsync(client, store, current, UrlOf(client, list), clock,
                        states?.GetValueOrDefault(list.Href), reports[list.Id].Push, cancellationToken).ConfigureAwait(false);
                    reports[list.Id] = reports[list.Id] with { Pull = pull };
                }
                // Missing from the home's listing, and not at its own address either.
                catch (CalDavException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone && states?.ContainsKey(list.Href) == false)
                {
                    if (await store.RunAsync(s => s.RemoveGoneList(list.Id), cancellationToken).ConfigureAwait(false))
                    {
                        reports.Remove(list.Id);
                        removed++;
                    }
                    else
                    {
                        reports[list.Id] = reports[list.Id] with { Error = GoneWithChanges };
                    }
                }
                catch (CalDavException ex)
                {
                    reports[list.Id] = reports[list.Id] with { Error = ex.Message, NeedsSignIn = ex.NeedsSignIn };
                }
            }
        }

        return new AccountSyncReport(lists.Where(l => reports.ContainsKey(l.Id)).Select(l => reports[l.Id]).ToList()) { ListsRemoved = removed };
    }

    /// <summary>The list isn't at its own address either, or not as a list.</summary>
    private static async Task<bool> IsGoneAsync(CalDavClient client, Uri list, CancellationToken cancellationToken)
    {
        try
        {
            await CalDavCalendarSync.GetStateAsync(client, list, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (CalDavException ex)
        {
            return ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
        }
    }

    private static ListSyncReport NewReport(StoredCalendar list) => new(list.Id, list.DisplayName ?? list.Href, null, null, null);

    private static Task<List<StoredCalendar>> GetTaskListsAsync(StoreWriter store, StoredAccount account, CancellationToken cancellationToken) =>
        store.RunAsync(s => s.GetCalendars(account.Id).Where(c => c.SupportsTasks).ToList(), cancellationToken);

    /// <summary>
    /// Stores the account's lists as the server has them now, and returns each one's state by href.
    /// Usually one request, to where the lists were last time; a full discovery if that's unknown
    /// or they've moved.
    /// </summary>
    private static async Task<Dictionary<string, CalDavCollectionState>> RefreshListsAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, CancellationToken cancellationToken)
    {
        if (await store.RunAsync(s => s.GetCalendarHomeUrl(account.Id), cancellationToken).ConfigureAwait(false) is { } home)
        {
            try
            {
                return await ListAndRememberAsync(client, store, account, home, cancellationToken).ConfigureAwait(false);
            }
            catch (CalDavException ex) when (ex.StatusCode is
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Gone)
            {
                // Not there any more: look the account up again.
            }
        }

        CalDavDiscoveryResult discovery = await CalDavDiscovery.DiscoverAsync(client, cancellationToken).ConfigureAwait(false);
        await store.RunAsync(s => Remember(s, client, discovery), cancellationToken).ConfigureAwait(false);
        return StatesOf(discovery.Calendars);
    }

    /// <summary>
    /// The same in one request, or null if that didn't work: then each list is asked itself, which
    /// also reports what's wrong per list.
    /// </summary>
    private static async Task<Dictionary<string, CalDavCollectionState>?> TryRefreshListsAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, CancellationToken cancellationToken)
    {
        if (await store.RunAsync(s => s.GetCalendarHomeUrl(account.Id), cancellationToken).ConfigureAwait(false) is not { } home) return null;
        try
        {
            return await ListAndRememberAsync(client, store, account, home, cancellationToken).ConfigureAwait(false);
        }
        catch (CalDavException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, CalDavCollectionState>> ListAndRememberAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, Uri home, CancellationToken cancellationToken)
    {
        IReadOnlyList<CalDavCalendar> calendars = await CalDavDiscovery.ListCalendarsAsync(client, home, cancellationToken).ConfigureAwait(false);
        await store.RunAsync(s => RememberLists(s, account.Id, calendars), cancellationToken).ConfigureAwait(false);
        return StatesOf(calendars);
    }

    private static Dictionary<string, CalDavCollectionState> StatesOf(IReadOnlyList<CalDavCalendar> calendars)
    {
        Dictionary<string, CalDavCollectionState> states = new(StringComparer.Ordinal);
        foreach (CalDavCalendar calendar in calendars) states[calendar.Url.AbsolutePath] = new CalDavCollectionState(calendar.SyncToken, calendar.CTag);
        return states;
    }

    internal static Uri UrlOf(CalDavClient client, StoredCalendar list) => new(client.ServerUrl, list.Href);

    private static StoredAccount Remember(PimStore store, CalDavClient client, CalDavDiscoveryResult discovery)
    {
        StoredAccount account = store.UpsertAccount(client.ServerUrl, client.Credentials.UserName, discovery.PrincipalUrl, discovery.CalendarHomeUrl);
        RememberLists(store, account.Id, discovery.Calendars);
        return account;
    }

    internal static void RememberLists(PimStore store, long accountId, IReadOnlyList<CalDavCalendar> calendars)
    {
        foreach (CalDavCalendar calendar in calendars)
        {
            store.UpsertCollection(accountId, calendar.Url.AbsolutePath, calendar.DisplayName, calendar.Color,
                calendar.SupportsTasks, calendar.SupportsEvents, calendar.IsReadOnly);
        }
    }
}

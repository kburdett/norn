using Norn.Data;

namespace Norn.Sync.CalDav;

/// <summary>What to do in one sync of an account.</summary>
/// <param name="Push">Upload local changes first.</param>
/// <param name="Pull">Then download what changed on the server.</param>
/// <param name="Rediscover">Refresh the account's lists from the server first (finds new lists, renames, colors).</param>
/// <param name="Full">Forget the sync state and list everything again.</param>
/// <param name="RetryFailedNow">Retry failed pushes now instead of waiting out their delay (a manual sync).</param>
public sealed record SyncOptions(bool Push = true, bool Pull = true, bool Rediscover = false, bool Full = false, bool RetryFailedNow = false);

/// <summary>What one sync did to one list. <see cref="Error"/> is set if the list failed.</summary>
public sealed record ListSyncReport(string Name, PushReport? Push, PullReport? Pull, string? Error)
{
    /// <summary>The server refused the sign-in (see <see cref="CalDavException.NeedsSignIn"/>).</summary>
    public bool NeedsSignIn { get; init; }
}

/// <summary>What one sync of an account did.</summary>
public sealed record AccountSyncReport(IReadOnlyList<ListSyncReport> Lists)
{
    public int Failures => Lists.Count(l => l.Error is not null) + Lists.Sum(l => l.Push?.Failed ?? 0);

    public int Conflicts => Lists.Sum(l => l.Push?.Conflicts ?? 0);

    public bool NeedsSignIn => Lists.Any(l => l.NeedsSignIn);
}

/// <summary>
/// Adding and syncing CalDAV accounts: the same code for the app and the sync harness.
/// </summary>
public static class CalDavAccounts
{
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
            throw new CalDavException($"No password is saved for {account.DisplayName}. Edit the account to enter it.") { MissingPassword = true };
        return new CalDavClient(account.ServerUrl, new CalDavCredentials(account.UserName, password), handler);
    }

    /// <summary>
    /// Syncs every task list of <paramref name="account"/>, taking turns with other writes to
    /// <paramref name="store"/> (never run two syncs of one account at once): push (all lists first, so a moved
    /// task's new copy exists before its old list is pulled), then pull. A list that fails is
    /// reported and the rest carry on.
    /// </summary>
    public static async Task<AccountSyncReport> SyncAsync(
        CalDavClient client, StoreWriter store, StoredAccount account, SyncOptions options,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Rediscover)
        {
            CalDavDiscoveryResult discovery = await CalDavDiscovery.DiscoverAsync(client, cancellationToken).ConfigureAwait(false);
            await store.RunAsync(s => Remember(s, client, discovery), cancellationToken).ConfigureAwait(false);
        }

        List<StoredCalendar> lists = await store.RunAsync(s => s.GetCalendars(account.Id).Where(c => c.SupportsTasks).ToList(), cancellationToken).ConfigureAwait(false);
        Dictionary<long, ListSyncReport> reports = lists.ToDictionary(l => l.Id, l => new ListSyncReport(l.DisplayName ?? l.Href, null, null, null));

        if (options.Push)
        {
            if (options.RetryFailedNow) await store.RunAsync(s => s.RetryNow(), cancellationToken).ConfigureAwait(false);
            foreach (StoredCalendar list in lists)
            {
                PushReport push = await CalDavPusher.PushAsync(client, store, list, UrlOf(client, list), clock, cancellationToken).ConfigureAwait(false);
                reports[list.Id] = reports[list.Id] with { Push = push };
            }
        }

        if (options.Pull)
        {
            foreach (StoredCalendar list in lists)
            {
                StoredCalendar current = await store.RunAsync(s =>
                {
                    if (options.Full) s.ResetSyncState(list.Id);
                    return s.GetCollection(list.AccountId, list.Href)!;
                }, cancellationToken).ConfigureAwait(false);
                try
                {
                    PullReport pull = await CalDavPuller.PullAsync(client, store, current, UrlOf(client, list), clock, cancellationToken).ConfigureAwait(false);
                    reports[list.Id] = reports[list.Id] with { Pull = pull };
                }
                catch (CalDavException ex)
                {
                    reports[list.Id] = reports[list.Id] with { Error = ex.Message, NeedsSignIn = ex.NeedsSignIn };
                }
            }
        }

        return new AccountSyncReport(lists.Select(l => reports[l.Id]).ToList());
    }

    private static Uri UrlOf(CalDavClient client, StoredCalendar list) => new(client.ServerUrl, list.Href);

    private static StoredAccount Remember(PimStore store, CalDavClient client, CalDavDiscoveryResult discovery)
    {
        StoredAccount account = store.UpsertAccount(client.ServerUrl, client.Credentials.UserName, discovery.PrincipalUrl, discovery.CalendarHomeUrl);
        foreach (CalDavCalendar calendar in discovery.Calendars)
        {
            store.UpsertCollection(account.Id, calendar.Url.AbsolutePath, calendar.DisplayName, calendar.Color,
                calendar.SupportsTasks, calendar.SupportsEvents, calendar.IsReadOnly);
        }
        return account;
    }
}

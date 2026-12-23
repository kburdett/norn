// Norn.Sync.Harness: console app for exercising Muninn against a real CalDAV server.
using System.Runtime.CompilerServices;
using System.Text;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Sync.CalDav;

string defaultDb = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Norn", "harness", "pim.db");

string usage = $"""
    Norn sync harness

    Usage:
      Norn.Sync.Harness discover <server-url> --user <name> [--verbose]
      Norn.Sync.Harness pull     <server-url> --user <name> [--full] [--verbose]
      Norn.Sync.Harness push     <server-url> --user <name> [--verbose]
      Norn.Sync.Harness sync     <server-url> --user <name> [--full] [--verbose]
      Norn.Sync.Harness tasks
      Norn.Sync.Harness outbox
      Norn.Sync.Harness add      --list <name> --summary <text>
      Norn.Sync.Harness edit     <uid> --summary <text>
      Norn.Sync.Harness complete <uid>
      Norn.Sync.Harness delete   <uid>
      Norn.Sync.Harness move     <uid> --list <name>
    Every command also takes --db <path>.

    Server commands:
      discover   Find the account's principal, calendar home and task lists.
      pull       Discover, then pull every task list into the local database. Repeat to pull
                 only what changed. --full forgets the sync state and lists everything again.
      push       Upload local changes. A change the server's version conflicts with is kept
                 and marked; it isn't pushed until resolved in Norn.
      sync       Push, then pull.

    Local commands (no server needed; push or sync to send them):
      tasks      Print the tasks in the local database (* unpushed change, ! conflict).
      outbox     Print the changes waiting to be pushed.
      add, edit, complete, delete, move
                 Change a task locally (delete and move take its subtasks
                 along). Tasks are named by UID (shown by 'tasks --uids').

    The database defaults to {defaultDb}
    (a harness-only file, separate from the app's).

    The password is read from the NORN_PASSWORD environment variable, or prompted for
    (not echoed). It is never accepted as an argument, so it stays out of shell history.
    For Nextcloud, use an app password (Settings > Security > Devices & sessions).
    """;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(usage);
    return args.Length == 0 ? 2 : 0;
}

string command = args[0];
string? target = null;
string? user = null;
string? list = null;
string? summary = null;
string dbPath = defaultDb;
bool verbose = false;
bool full = false;
bool showUids = false;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--user" or "-u" when i + 1 < args.Length:
            user = args[++i];
            break;
        case "--db" when i + 1 < args.Length:
            dbPath = args[++i];
            break;
        case "--list" or "-l" when i + 1 < args.Length:
            list = args[++i];
            break;
        case "--summary" or "-s" when i + 1 < args.Length:
            summary = args[++i];
            break;
        case "--verbose" or "-v":
            verbose = true;
            break;
        case "--full":
            full = true;
            break;
        case "--uids":
            showUids = true;
            break;
        case "--password" or "-p":
            Console.Error.WriteLine("Passwords aren't accepted as arguments. Set NORN_PASSWORD or enter it when prompted.");
            return 2;
        default:
            if (target is null && !args[i].StartsWith('-')) target = args[i];
            else return UsageError($"Unexpected argument: {args[i]}");
            break;
    }
}

try
{
    switch (command)
    {
        case "tasks": return PrintTasks(dbPath, showUids);
        case "outbox": return PrintOutbox(dbPath);
        case "add" or "edit" or "complete" or "delete" or "move": return LocalChange(command, dbPath, target, list, summary);
        case "discover" or "pull" or "push" or "sync": break;
        default: return UsageError($"Unknown command: {command}");
    }
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

if (target is null || user is null) return UsageError($"{command} needs <server-url> and --user.");
if (!Uri.TryCreate(target.Contains("://", StringComparison.Ordinal) ? target : "https://" + target, UriKind.Absolute, out Uri? serverUrl))
    return UsageError($"Not a valid URL: {target}");

string password = Environment.GetEnvironmentVariable("NORN_PASSWORD") ?? ReadPassword($"Password for {user}: ");

try
{
    using CalDavClient client = new(serverUrl, new CalDavCredentials(user, password));
    if (verbose) client.Log = line => Console.Error.WriteLine($"  > {line}");

    if (command == "discover") return PrintDiscovery(await CalDavDiscovery.DiscoverAsync(client).ConfigureAwait(false));
    return await Sync(client, dbPath, new SyncOptions(
        Push: command is "push" or "sync",
        Pull: command is "pull" or "sync",
        Rediscover: true,
        Full: full,
        RetryFailedNow: true)).ConfigureAwait(false);
}
catch (CalDavException ex)
{
    Console.Error.WriteLine($"{char.ToUpperInvariant(command[0])}{command[1..]} failed: {ex.Message}");
    return 1;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

// The same sync the app runs (CalDavAccounts.SyncAsync), with a line per list.
static async Task<int> Sync(CalDavClient client, string dbPath, SyncOptions options)
{
    PimStore store = PimStore.Open(dbPath);
    StoreWriter writer = new(store); // owns the store; nothing else uses it meanwhile
    await using ConfiguredAsyncDisposable closing = writer.ConfigureAwait(false);
    StoredAccount account = store.UpsertAccount(client.ServerUrl, client.Credentials.UserName, null, null);
    Console.WriteLine($"Account {account.DisplayName}, database {Path.GetFullPath(dbPath)}");

    AccountSyncReport report = await CalDavAccounts.SyncAsync(client, writer, account, options).ConfigureAwait(false);
    if (report.Lists.Count == 0) Console.WriteLine("No task lists found.");

    foreach (ListSyncReport list in report.Lists)
    {
        if (list.Push is { } push && push != new PushReport(0, 0, 0))
        {
            Console.WriteLine($"  {list.Name}: pushed {push.Pushed}"
                + (push.Merged > 0 ? $" ({push.Merged} merged with the server's changes"
                    + (push.KeptAside > 0 ? $", {push.KeptAside} with local values kept aside" : "") + ")" : "")
                + (push.Conflicts > 0 ? $", {push.Conflicts} conflict(s) waiting for a decision" : "")
                + (push.Failed > 0 ? $", {push.Failed} failed (will retry; see 'outbox')" : ""));
        }
    }
    if (options.Push && store.GetOutbox().Count == 0) Console.WriteLine("  Nothing left to push.");

    foreach (ListSyncReport list in report.Lists)
    {
        if (list.Error is not null)
        {
            Console.Error.WriteLine($"  {list.Name}: pull failed: {list.Error}");
        }
        else if (list.Pull is { } pull)
        {
            PullApplied a = pull.Applied;
            Console.WriteLine(
                $"  {list.Name}: {Describe(pull.Method)}, listed {pull.Listed}, downloaded {pull.Downloaded}: "
                + $"+{a.Added} added, ~{a.Updated} updated, -{a.Deleted} deleted"
                + (a.SkippedLocalChanges > 0 ? $", {a.SkippedLocalChanges} kept (local changes)" : "")
                + (a.ParseErrors > 0 ? $", {a.ParseErrors} couldn't be parsed" : ""));
        }
    }
    return report.Failures == 0 ? 0 : 1;
}

static string Describe(PullMethod method) => method switch
{
    PullMethod.Incremental => "changes since last pull",
    PullMethod.FullSync => "full sync",
    PullMethod.TokenUnchanged => "unchanged",
    PullMethod.CTagUnchanged => "unchanged (ctag)",
    PullMethod.ETagListing => "compared ETags",
    _ => method.ToString(),
};

static int LocalChange(string command, string dbPath, string? uid, string? listName, string? summary)
{
    if (!File.Exists(dbPath)) return Fail($"No database at {dbPath}. Run pull first.");
    using PimStore store = PimStore.Open(dbPath);
    DateTimeOffset now = DateTimeOffset.UtcNow;

    if (command == "add")
    {
        if (listName is null || summary is null) return UsageError("add needs --list and --summary.");
        StoredCalendar calendar = FindList(store, listName);
        string newUid = Guid.NewGuid().ToString("D");
        store.RecordLocalCreate(calendar.Id, newUid, TaskEdits.NewTask(newUid, summary, now));
        Console.WriteLine($"Added \"{summary}\" to {calendar.DisplayName} ({newUid}). Push or sync to send it.");
        return 0;
    }

    if (uid is null) return UsageError($"{command} needs a task UID (see 'tasks --uids').");
    IReadOnlyList<StoredItem> matches = store.FindItemsByUid(uid);
    if (matches.Count == 0) return Fail($"No task with UID {uid}.");
    if (matches.Count > 1) return Fail($"UID {uid} is in several lists: {string.Join(", ", matches.Select(m => m.ListName))}.");
    StoredItem item = matches[0];

    switch (command)
    {
        case "edit":
            if (summary is null) return UsageError("edit needs --summary.");
            store.RecordLocalEdit(item.Id, TaskEdits.Rename(item.RawIcs, summary, now));
            break;
        case "complete":
            // Local time decides the completion day (repeat after completion).
            CompletionOutcome outcome = store.CompleteTask(item.Id, now.ToLocalTime());
            Console.WriteLine(outcome switch
            {
                CompletionOutcome.Advanced => "Moved on to the next occurrence.",
                CompletionOutcome.SeriesCompleted => "That was the last occurrence: the series is completed.",
                _ => "Completed.",
            });
            break;
        case "delete":
            store.DeleteTask(item.Id);
            break;
        case "move":
            if (listName is null) return UsageError("move needs --list.");
            store.MoveTask(item.Id, FindList(store, listName).Id);
            break;
    }
    Console.WriteLine($"Done ({command}, locally). Push or sync to send it.");
    return 0;
}

static StoredCalendar FindList(PimStore store, string name)
{
    IReadOnlyList<StoredCalendar> found = store.FindCalendars(name);
    return found.Count switch
    {
        0 => throw new InvalidOperationException($"No list named {name}. Run pull first, or check the name with 'tasks'."),
        1 => found[0],
        _ => throw new InvalidOperationException($"Several lists are named {name}; use its href instead."),
    };
}

static int PrintTasks(string dbPath, bool showUids)
{
    if (!File.Exists(dbPath)) return Fail($"No database at {dbPath}. Run pull first.");
    using PimStore store = PimStore.Open(dbPath);
    IReadOnlyList<StoredTask> tasks = store.GetTasks();
    foreach (IGrouping<string, StoredTask> group in tasks.GroupBy(t => t.ListName, StringComparer.Ordinal))
    {
        Console.WriteLine($"{group.Key} ({group.Count()})");
        foreach (StoredTask t in group)
        {
            if (t.ParseError is not null)
            {
                Console.WriteLine($"  [!] {t.Uid ?? "(unknown)"}: couldn't parse: {t.ParseError}");
                continue;
            }
            string done = t.Status == TodoStatus.Completed ? "x" : " ";
            string marker = t.LocalState switch { LocalStates.Clean => " ", LocalStates.Conflict => "!", _ => "*" };
            List<string> details = new();
            if (t.Due is not null) details.Add($"due {t.Due}");
            if (t.Start is not null && t.Start != t.Due) details.Add($"start {t.Start}");
            if (t.Priority is { } p) details.Add($"priority {p}");
            if (t.RecurrenceRule is not null) details.Add($"repeats {t.RecurrenceRule}");
            if (t.ParentUid is not null) details.Add("subtask");
            if (t.Categories.Length > 0) details.Add("#" + t.Categories.Replace("\n", " #", StringComparison.Ordinal));
            if (showUids) details.Add($"uid {t.Uid}");
            Console.WriteLine($" {marker}[{done}] {t.Summary ?? "(no title)"}{(details.Count > 0 ? "  (" + string.Join(", ", details) + ")" : "")}");
        }
    }
    if (tasks.Count == 0) Console.WriteLine("No tasks stored.");
    return 0;
}

static int PrintOutbox(string dbPath)
{
    if (!File.Exists(dbPath)) return Fail($"No database at {dbPath}. Run pull first.");
    using PimStore store = PimStore.Open(dbPath);
    IReadOnlyList<OutboxSummary> outbox = store.GetOutbox();
    if (outbox.Count == 0)
    {
        Console.WriteLine("Nothing waiting to be pushed.");
        return 0;
    }
    foreach (OutboxSummary o in outbox)
    {
        string state = o.LocalState == LocalStates.Conflict ? "CONFLICT" : o.Attempts > 0 ? $"failed {o.Attempts}x, retry after {o.NextAttemptAt}" : "pending";
        Console.WriteLine($"  {o.Operation,-6} {o.ListName}: {o.Summary ?? o.Uid ?? "(unknown)"}  [{state}]");
        if (o.LastError is not null) Console.WriteLine($"         {o.LastError}");
    }
    return 0;
}

static int PrintDiscovery(CalDavDiscoveryResult result)
{
    Console.WriteLine($"Principal:      {result.PrincipalUrl}");
    Console.WriteLine($"Calendar home:  {result.CalendarHomeUrl}");
    Console.WriteLine();
    List<CalDavCalendar> tasks = result.Calendars.Where(c => c.SupportsTasks).ToList();
    List<CalDavCalendar> other = result.Calendars.Where(c => !c.SupportsTasks).ToList();
    Console.WriteLine($"Task lists ({tasks.Count}):");
    foreach (CalDavCalendar c in tasks) PrintCalendar(c);
    if (other.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"Calendars without tasks, hidden in Norn for now ({other.Count}):");
        foreach (CalDavCalendar c in other) PrintCalendar(c);
    }
    return 0;
}

static void PrintCalendar(CalDavCalendar c)
{
    string kinds = string.Join("+", new[] { c.SupportsTasks ? "tasks" : null, c.SupportsEvents ? "events" : null }.OfType<string>());
    Console.WriteLine($"  {c.DisplayName ?? "(no name)"}");
    Console.WriteLine($"      {c.Url}");
    Console.WriteLine($"      {kinds}, {(c.IsReadOnly ? "read-only" : "read-write")}"
        + $"{(c.Color is null ? "" : $", color {c.Color}")}"
        + $", sync: {(c.SyncToken is not null ? "sync-collection" : c.CTag is not null ? "ctag only" : "none")}");
}

static string ReadPassword(string prompt)
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    Console.Error.Write(prompt);
    StringBuilder password = new();
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
        else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return password.ToString();
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

static int UsageError(string message)
{
    Console.Error.WriteLine(message);
    Console.Error.WriteLine("Run with --help for usage.");
    return 2;
}

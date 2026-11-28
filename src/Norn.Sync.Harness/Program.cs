// Norn.Sync.Harness: console app for exercising Muninn against a real CalDAV server (milestone 1).
using System.Text;
using Norn.Data;
using Norn.Sync.CalDav;

var defaultDb = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Norn", "harness", "pim.db");

var usage = $"""
    Norn sync harness (milestone 1)

    Usage:
      Norn.Sync.Harness discover <server-url> --user <name> [--verbose]
      Norn.Sync.Harness pull     <server-url> --user <name> [--db <path>] [--full] [--verbose]
      Norn.Sync.Harness tasks    [--db <path>]

    Commands:
      discover   Find the account's principal, calendar home and task lists.
      pull       Discover, then pull every task list into the local database. Repeat to pull
                 only what changed. --full forgets the sync state and lists everything again.
      tasks      Print the tasks in the local database.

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

var command = args[0];
string? serverArg = null;
string? user = null;
var dbPath = defaultDb;
var verbose = false;
var full = false;
for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--user" or "-u" when i + 1 < args.Length:
            user = args[++i];
            break;
        case "--db" when i + 1 < args.Length:
            dbPath = args[++i];
            break;
        case "--verbose" or "-v":
            verbose = true;
            break;
        case "--full":
            full = true;
            break;
        case "--password" or "-p":
            Console.Error.WriteLine("Passwords aren't accepted as arguments. Set NORN_PASSWORD or enter it when prompted.");
            return 2;
        default:
            if (serverArg is null && !args[i].StartsWith('-')) serverArg = args[i];
            else return UsageError($"Unexpected argument: {args[i]}");
            break;
    }
}

if (command == "tasks") return PrintTasks(dbPath);
if (command is not ("discover" or "pull")) return UsageError($"Unknown command: {command}");
if (serverArg is null || user is null) return UsageError($"{command} needs <server-url> and --user.");
if (!Uri.TryCreate(serverArg.Contains("://", StringComparison.Ordinal) ? serverArg : "https://" + serverArg, UriKind.Absolute, out var serverUrl))
    return UsageError($"Not a valid URL: {serverArg}");

var password = Environment.GetEnvironmentVariable("NORN_PASSWORD") ?? ReadPassword($"Password for {user}: ");

try
{
    using var client = new CalDavClient(serverUrl, new CalDavCredentials(user, password));
    if (verbose) client.Log = line => Console.Error.WriteLine($"  > {line}");

    var discovery = await CalDavDiscovery.DiscoverAsync(client);
    return command == "discover"
        ? PrintDiscovery(discovery)
        : await Pull(client, discovery, dbPath, full);
}
catch (CalDavException ex)
{
    Console.Error.WriteLine($"{(command == "pull" ? "Pull" : "Discovery")} failed: {ex.Message}");
    return 1;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

static async Task<int> Pull(CalDavClient client, CalDavDiscoveryResult discovery, string dbPath, bool full)
{
    using var store = PimStore.Open(dbPath);
    var account = store.UpsertAccount(client.ServerUrl, client.Credentials.UserName, discovery.PrincipalUrl, discovery.CalendarHomeUrl);
    Console.WriteLine($"Account {account.DisplayName}, database {Path.GetFullPath(dbPath)}");

    var lists = discovery.Calendars.Where(c => c.SupportsTasks).ToList();
    if (lists.Count == 0)
    {
        Console.WriteLine("No task lists found.");
        return 0;
    }

    var failures = 0;
    foreach (var list in lists)
    {
        var stored = store.UpsertCollection(
            account.Id, list.Url.AbsolutePath, list.DisplayName, list.Color, list.SupportsTasks, list.SupportsEvents, list.IsReadOnly);
        if (full)
        {
            store.ResetSyncState(stored.Id);
            stored = stored with { SyncToken = null, CTag = null };
        }

        var name = list.DisplayName ?? list.Url.AbsolutePath;
        try
        {
            var report = await CalDavPuller.PullAsync(client, store, stored, list.Url);
            var a = report.Applied;
            Console.WriteLine(
                $"  {name}: {Describe(report.Method)}, listed {report.Listed}, downloaded {report.Downloaded}: "
                + $"+{a.Added} added, ~{a.Updated} updated, -{a.Deleted} deleted"
                + (a.SkippedLocalChanges > 0 ? $", {a.SkippedLocalChanges} kept (local changes)" : "")
                + (a.ParseErrors > 0 ? $", {a.ParseErrors} couldn't be parsed" : ""));
        }
        catch (CalDavException ex)
        {
            failures++;
            Console.Error.WriteLine($"  {name}: failed: {ex.Message}");
        }
    }
    return failures == 0 ? 0 : 1;
}

static string Describe(PullMethod method) => method switch
{
    PullMethod.Incremental => "changes since last pull",
    PullMethod.FullSync => "full sync",
    PullMethod.CTagUnchanged => "unchanged (ctag)",
    PullMethod.ETagListing => "compared ETags",
    _ => method.ToString(),
};

static int PrintTasks(string dbPath)
{
    if (!File.Exists(dbPath))
    {
        Console.Error.WriteLine($"No database at {dbPath}. Run pull first.");
        return 1;
    }
    using var store = PimStore.Open(dbPath);
    var tasks = store.GetTasks();
    foreach (var group in tasks.GroupBy(t => t.ListName))
    {
        Console.WriteLine($"{group.Key} ({group.Count()})");
        foreach (var t in group)
        {
            if (t.ParseError is not null)
            {
                Console.WriteLine($"  [!] {t.Uid ?? "(unknown)"}: couldn't parse: {t.ParseError}");
                continue;
            }
            var done = t.Status == "COMPLETED" ? "x" : " ";
            var details = new List<string>();
            if (t.Due is not null) details.Add($"due {t.Due}");
            if (t.Start is not null && t.Start != t.Due) details.Add($"start {t.Start}");
            if (t.Priority is { } p) details.Add($"priority {p}");
            if (t.RecurrenceRule is not null) details.Add($"repeats {t.RecurrenceRule}");
            if (t.ParentUid is not null) details.Add("subtask");
            if (t.Categories.Length > 0) details.Add("#" + t.Categories.Replace("\n", " #", StringComparison.Ordinal));
            Console.WriteLine($"  [{done}] {t.Summary ?? "(no title)"}{(details.Count > 0 ? "  (" + string.Join(", ", details) + ")" : "")}");
        }
    }
    if (tasks.Count == 0) Console.WriteLine("No tasks stored.");
    return 0;
}

static int PrintDiscovery(CalDavDiscoveryResult result)
{
    Console.WriteLine($"Principal:      {result.PrincipalUrl}");
    Console.WriteLine($"Calendar home:  {result.CalendarHomeUrl}");
    Console.WriteLine();
    var tasks = result.Calendars.Where(c => c.SupportsTasks).ToList();
    var other = result.Calendars.Where(c => !c.SupportsTasks).ToList();
    Console.WriteLine($"Task lists ({tasks.Count}):");
    foreach (var c in tasks) PrintCalendar(c);
    if (other.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"Calendars without tasks, hidden in Norn for now ({other.Count}):");
        foreach (var c in other) PrintCalendar(c);
    }
    return 0;
}

static void PrintCalendar(CalDavCalendar c)
{
    var kinds = string.Join("+", new[] { c.SupportsTasks ? "tasks" : null, c.SupportsEvents ? "events" : null }.OfType<string>());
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
    var password = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
        else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return password.ToString();
}

static int UsageError(string message)
{
    Console.Error.WriteLine(message);
    Console.Error.WriteLine("Run with --help for usage.");
    return 2;
}

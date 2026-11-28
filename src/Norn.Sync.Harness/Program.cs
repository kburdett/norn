// Norn.Sync.Harness: console app for exercising Muninn against a real CalDAV server (milestone 1).
using System.Text;
using Norn.Sync.CalDav;

const string Usage = """
    Norn sync harness (milestone 1)

    Usage:
      Norn.Sync.Harness discover <server-url> --user <name> [--verbose]

    Commands:
      discover   Find the account's principal, calendar home and task lists.

    The password is read from the NORN_PASSWORD environment variable, or prompted for
    (not echoed). It is never accepted as an argument, so it stays out of shell history.
    For Nextcloud, use an app password (Settings > Security > Devices & sessions).
    """;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return args.Length == 0 ? 2 : 0;
}

var command = args[0];
string? serverArg = null;
string? user = null;
var verbose = false;
for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--user" or "-u" when i + 1 < args.Length:
            user = args[++i];
            break;
        case "--verbose" or "-v":
            verbose = true;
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

if (command != "discover") return UsageError($"Unknown command: {command}");
if (serverArg is null || user is null) return UsageError("discover needs <server-url> and --user.");
if (!Uri.TryCreate(serverArg.Contains("://", StringComparison.Ordinal) ? serverArg : "https://" + serverArg, UriKind.Absolute, out var serverUrl))
    return UsageError($"Not a valid URL: {serverArg}");

var password = Environment.GetEnvironmentVariable("NORN_PASSWORD") ?? ReadPassword($"Password for {user}: ");

try
{
    using var client = new CalDavClient(serverUrl, new CalDavCredentials(user, password));
    if (verbose) client.Log = line => Console.Error.WriteLine($"  > {line}");

    var result = await CalDavDiscovery.DiscoverAsync(client);

    Console.WriteLine($"Principal:      {result.PrincipalUrl}");
    Console.WriteLine($"Calendar home:  {result.CalendarHomeUrl}");
    Console.WriteLine();
    var tasks = result.Calendars.Where(c => c.SupportsTasks).ToList();
    var other = result.Calendars.Where(c => !c.SupportsTasks).ToList();
    Console.WriteLine($"Task lists ({tasks.Count}):");
    foreach (var c in tasks) PrintCollection(c);
    if (other.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"Calendars without tasks, hidden in Norn for now ({other.Count}):");
        foreach (var c in other) PrintCollection(c);
    }
    return 0;
}
catch (CalDavException ex)
{
    Console.Error.WriteLine($"Discovery failed: {ex.Message}");
    return 1;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

static void PrintCollection(CalDavCalendar c)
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
